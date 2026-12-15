//! ETC1 and ETC2 blocks of imports for targets that store them (Android).
//!
//! ETC1 blocks use [`encode_etc1`] (Individual / Differential modes); ETC2 RGB blocks
//! ([`encode_etc2_rgb`]) additionally evaluate ETC2 Planar, T, and H modes and pick the lowest
//! squared-error representation. ETC2 RGBA8 adds an EAC block for the alpha ([`encode_alpha`]).
//! The formats, sizes and layout match the Unity 6000.0.71f1 Editor
//! (`tests/projects/texturecompression` Android profiles).

use super::BlockFormat;
use rayon::prelude::*;

/// EAC modifier tables, each the negative half of its eight modifiers (the positive half is
/// `-m - 1` of each), as the ETC2 specification lists them.
const EAC_TABLES: [[i32; 4]; 16] = [
    [-3, -6, -9, -15],
    [-3, -7, -10, -13],
    [-2, -5, -8, -13],
    [-2, -4, -6, -13],
    [-3, -6, -8, -12],
    [-3, -7, -9, -11],
    [-4, -7, -8, -11],
    [-3, -5, -8, -11],
    [-2, -6, -8, -10],
    [-2, -5, -8, -10],
    [-2, -4, -8, -10],
    [-2, -5, -7, -10],
    [-3, -4, -7, -10],
    [-1, -2, -3, -10],
    [-4, -6, -8, -9],
    [-3, -5, -7, -9],
];

/// The eight modifiers of an EAC table in index order: the negative ones, then the positive.
pub(super) fn eac_modifiers(table: usize) -> [i32; 8] {
    let n = EAC_TABLES[table];
    [
        n[0],
        n[1],
        n[2],
        n[3],
        -n[0] - 1,
        -n[1] - 1,
        -n[2] - 1,
        -n[3] - 1,
    ]
}

/// An EAC block of 8-bit alpha (texels row by row): the table, multiplier and base value that
/// reproduce the texels with the least squared error, searched around the multiplier and base
/// that make each table span the block's alpha range.
pub fn encode_alpha(alpha: &[u8; 16]) -> [u8; 8] {
    let (lo, hi) = alpha.iter().fold((255i32, 0i32), |(lo, hi), &a| {
        (lo.min(a.into()), hi.max(a.into()))
    });
    let error = |base: i32, mods: &[i32; 8], mul: i32, bound: i64| -> i64 {
        let pal = mods.map(|m| (base + m * mul).clamp(0, 255));
        let mut sum = 0i64;
        for &a in alpha {
            let a = i32::from(a);
            let mut best = i32::MAX;
            for p in pal {
                let d = p - a;
                best = best.min(d * d);
            }
            sum += i64::from(best);
            if sum >= bound {
                break;
            }
        }
        sum
    };
    let mut best = (i64::MAX, 0usize, 1i32, lo);
    'search: for table in 0..16 {
        let mods = eac_modifiers(table);
        let (low, high) = (mods[3], mods[7]);
        let span = high - low;
        let fit = ((hi - lo + span - 1) / span).clamp(1, 15);
        for mul in (fit - 1).max(1)..=(fit + 1).min(15) {
            let centre = ((lo - low * mul) + (hi - high * mul)) / 2;
            for base in centre - 1..=centre + 1 {
                let base = base.clamp(0, 255);
                let e = error(base, &mods, mul, best.0);
                if e < best.0 {
                    best = (e, table, mul, base);
                    if e == 0 {
                        break 'search;
                    }
                }
            }
        }
    }
    let (_, table, mul, base) = best;
    let mods = eac_modifiers(table);
    let pal = mods.map(|m| (base + m * mul).clamp(0, 255));
    // Indices of the texels column by column, three bits each, the first texel highest.
    let mut bits = 0u64;
    for x in 0..4 {
        for y in 0..4 {
            let a = i32::from(alpha[y * 4 + x]);
            let mut best_err = i32::MAX;
            let mut index = 0u64;
            for (i, &p) in pal.iter().enumerate() {
                let d = p - a;
                let err = d * d;
                if err < best_err {
                    best_err = err;
                    index = i as u64;
                }
            }
            bits = (bits << 3) | index;
        }
    }
    let mut out = [0u8; 8];
    out[0] = base as u8;
    out[1] = ((mul as u8) << 4) | table as u8;
    out[2..].copy_from_slice(&bits.to_be_bytes()[2..]);
    out
}

/// ETC1 luminance modifiers per table, for pixel indices 0..3 (the specification's order:
/// +a, +b, -a, -b).
const ETC1_MODIFIERS: [[i32; 4]; 8] = [
    [2, 8, -2, -8],
    [5, 17, -5, -17],
    [9, 29, -9, -29],
    [13, 42, -13, -42],
    [18, 60, -18, -60],
    [24, 80, -24, -80],
    [33, 106, -33, -106],
    [47, 183, -47, -183],
];

/// The texels (x, y) of one half of a block: columns 0-1 or 2-3, or rows 0-1 or 2-3 (`flip`).
fn half(flip: bool, second: bool) -> impl Iterator<Item = (usize, usize)> {
    let o = if second { 2 } else { 0 };
    (0..8).map(move |i| {
        if flip {
            (i % 4, o + i / 4)
        } else {
            (o + i % 2, i / 2)
        }
    })
}

/// The best table of a half around `base` (expanded 8-bit colour): (squared error, table,
/// per-texel indices in [`half`] order).
fn fit_half(
    block: &[[u8; 4]; 16],
    flip: bool,
    second: bool,
    base: [i32; 3],
) -> (i64, u32, [u32; 8]) {
    let mut texels = [[0i32; 3]; 8];
    for (i, (x, y)) in half(flip, second).enumerate() {
        let t = block[y * 4 + x];
        texels[i] = [i32::from(t[0]), i32::from(t[1]), i32::from(t[2])];
    }
    let mut best = (i64::MAX, 0, [0; 8]);
    for (table, mods) in ETC1_MODIFIERS.iter().enumerate() {
        let pal = mods.map(|m| {
            [
                (base[0] + m).clamp(0, 255),
                (base[1] + m).clamp(0, 255),
                (base[2] + m).clamp(0, 255),
            ]
        });
        let mut sum = 0i64;
        let mut indices = [0u32; 8];
        for (i, t) in texels.iter().enumerate() {
            let (mut e, mut pick) = (i32::MAX, 0u32);
            for (k, p) in pal.iter().enumerate() {
                let d0 = p[0] - t[0];
                let d1 = p[1] - t[1];
                let d2 = p[2] - t[2];
                let err = d0 * d0 + d1 * d1 + d2 * d2;
                if err < e {
                    (e, pick) = (err, k as u32);
                }
            }
            indices[i] = pick;
            sum += i64::from(e);
            if sum >= best.0 {
                break;
            }
        }
        if sum < best.0 {
            best = (sum, table as u32, indices);
        }
    }
    best
}

/// An ETC1 block (also a valid ETC2 RGB block) of RGBA8 texels row by row: each half takes its
/// average colour, differential when the two 5-bit averages are close enough, else individual
/// 4-bit, and the modifier table that fits its texels best; the split (columns or rows) with
/// the smaller error wins.
pub fn encode_etc1(block: &[[u8; 4]; 16]) -> [u8; 8] {
    encode_etc1_with_error(block).1
}

fn encode_etc1_with_error(block: &[[u8; 4]; 16]) -> (i64, [u8; 8]) {
    let mut best = (i64::MAX, 0u64);
    for flip in [false, true] {
        let average = |second: bool| {
            let mut sum = [0u32; 3];
            for (x, y) in half(flip, second) {
                for c in 0..3 {
                    sum[c] += u32::from(block[y * 4 + x][c]);
                }
            }
            sum.map(|v| v as f32 / 8.0)
        };
        let (a1, a2) = (average(false), average(true));
        let quantize = |a: [f32; 3], max: f32| a.map(|v| (v * max / 255.0).round() as i32);
        let (c1, c2) = (quantize(a1, 31.0), quantize(a2, 31.0));
        let diff = [0, 1, 2].map(|c| c2[c] - c1[c]);
        let mut word = 0u64;
        let (b1, b2) = if diff.iter().all(|d| (-4..=3).contains(d)) {
            word |= 1 << 33;
            for c in 0..3 {
                word |= (c1[c] as u64) << (59 - 8 * c);
                word |= ((diff[c] & 7) as u64) << (56 - 8 * c);
            }
            let e = |v: i32| (v << 3) | (v >> 2);
            (c1.map(e), c2.map(e))
        } else {
            let (c1, c2) = (quantize(a1, 15.0), quantize(a2, 15.0));
            for c in 0..3 {
                word |= (c1[c] as u64) << (60 - 8 * c);
                word |= (c2[c] as u64) << (56 - 8 * c);
            }
            let e = |v: i32| (v << 4) | v;
            (c1.map(e), c2.map(e))
        };
        let (e1, t1, i1) = fit_half(block, flip, false, b1);
        let (e2, t2, i2) = fit_half(block, flip, true, b2);
        word |= u64::from(t1) << 37 | u64::from(t2) << 34 | u64::from(flip) << 32;
        for (second, indices) in [(false, i1), (true, i2)] {
            for ((x, y), index) in half(flip, second).zip(indices) {
                let bit = x * 4 + y;
                word |= u64::from(index >> 1) << (16 + bit);
                word |= u64::from(index & 1) << bit;
            }
        }
        if e1 + e2 < best.0 {
            best = (e1 + e2, word);
        }
    }
    (best.0, best.1.to_be_bytes())
}

/// ETC2 T-mode and H-mode distance table from the OpenGL ES 3.0 ETC2 specification.
const ETC2_DISTANCES: [i32; 8] = [3, 6, 11, 16, 23, 32, 41, 64];

#[inline]
fn expand4(v: u8) -> i32 {
    let v = i32::from(v & 0x0f);
    (v << 4) | v
}

#[inline]
fn expand6(v: u8) -> i32 {
    let v = i32::from(v & 0x3f);
    (v << 2) | (v >> 4)
}

#[inline]
fn expand7(v: u8) -> i32 {
    let v = i32::from(v & 0x7f);
    (v << 1) | (v >> 6)
}

#[inline]
fn quant_u8(v: f32, max: i32) -> u8 {
    ((v * max as f32 / 255.0).round() as i32).clamp(0, max) as u8
}

/// Packs 4-bit-per-channel ETC2 T/H pixel indices (row-major `block` order) into the big-endian
/// 32-bit MSB/LSB index words (column-major bit `x * 4 + y`).
fn pack_etc2_indices(indices: &[u32; 16]) -> [u8; 4] {
    let mut msb = 0u16;
    let mut lsb = 0u16;
    for y in 0..4 {
        for x in 0..4 {
            let idx = indices[y * 4 + x];
            let bit = x * 4 + y;
            msb |= (((idx >> 1) & 1) as u16) << bit;
            lsb |= ((idx & 1) as u16) << bit;
        }
    }
    let m = msb.to_be_bytes();
    let l = lsb.to_be_bytes();
    [m[0], m[1], l[0], l[1]]
}

/// Fits a 4-entry RGB palette to all 16 texels, returning `(squared_error, indices)`.
fn fit_palette4(block: &[[u8; 4]; 16], pal: &[[i32; 3]; 4], bound: i64) -> (i64, [u32; 16]) {
    let mut sum = 0i64;
    let mut indices = [0u32; 16];
    for (i, t) in block.iter().enumerate() {
        let (r, g, b) = (i32::from(t[0]), i32::from(t[1]), i32::from(t[2]));
        let (mut best_e, mut pick) = (i32::MAX, 0u32);
        for (k, p) in pal.iter().enumerate() {
            let d0 = p[0] - r;
            let d1 = p[1] - g;
            let d2 = p[2] - b;
            let err = d0 * d0 + d1 * d1 + d2 * d2;
            if err < best_e {
                best_e = err;
                pick = k as u32;
            }
        }
        indices[i] = pick;
        sum += i64::from(best_e);
        if sum >= bound {
            return (sum, indices);
        }
    }
    (sum, indices)
}

/// Fits an ETC2 Planar block via least-squares RGB plane regression across the 4×4 texels.
fn fit_etc2_planar(block: &[[u8; 4]; 16]) -> (i64, [u8; 8]) {
    let mut mean = [0.0f32; 3];
    let mut sx = [0.0f32; 3];
    let mut sy = [0.0f32; 3];
    for y in 0..4 {
        let dy = y as f32 - 1.5;
        for x in 0..4 {
            let dx = x as f32 - 1.5;
            let t = block[y * 4 + x];
            for c in 0..3 {
                let v = f32::from(t[c]);
                mean[c] += v;
                sx[c] += dx * v;
                sy[c] += dy * v;
            }
        }
    }
    let mut o_q = [0u8; 3];
    let mut h_q = [0u8; 3];
    let mut v_q = [0u8; 3];
    let max_bits = [63, 127, 63];
    for c in 0..3 {
        let m = mean[c] / 16.0;
        let gx = sx[c] / 20.0;
        let gy = sy[c] / 20.0;
        let o = m - 1.5 * gx - 1.5 * gy;
        let h = o + 4.0 * gx;
        let v = o + 4.0 * gy;
        o_q[c] = quant_u8(o, max_bits[c]);
        h_q[c] = quant_u8(h, max_bits[c]);
        v_q[c] = quant_u8(v, max_bits[c]);
    }

    let o_exp = [expand6(o_q[0]), expand7(o_q[1]), expand6(o_q[2])];
    let h_exp = [expand6(h_q[0]), expand7(h_q[1]), expand6(h_q[2])];
    let v_exp = [expand6(v_q[0]), expand7(v_q[1]), expand6(v_q[2])];

    let mut err = 0i64;
    for y in 0..4i32 {
        for x in 0..4i32 {
            let t = block[(y * 4 + x) as usize];
            for c in 0..3 {
                let pred =
                    ((x * (h_exp[c] - o_exp[c]) + y * (v_exp[c] - o_exp[c]) + 4 * o_exp[c] + 2)
                        >> 2)
                        .clamp(0, 255);
                let d = pred - i32::from(t[c]);
                err += i64::from(d * d);
            }
        }
    }

    let (ro, go, bo) = (o_q[0], o_q[1], o_q[2]);
    let (rh, gh, bh) = (h_q[0], h_q[1], h_q[2]);
    let (rv, gv, bv) = (v_q[0], v_q[1], v_q[2]);

    // Ensure R does not overflow: bit 7 is free, bits 6..1 = ro[5..0], bit 0 = go[6].
    let d0_lo = ((ro & 0x3f) << 1) | ((go >> 6) & 1);
    let r_pad = if (d0_lo & 4) != 0 { 0x80u8 } else { 0x00u8 };
    let d0 = r_pad | d0_lo;

    // Ensure G does not overflow: bit 7 is free, bits 6..1 = go[5..0], bit 0 = bo[5].
    let d1_lo = ((go & 0x3f) << 1) | ((bo >> 5) & 1);
    let g_pad = if (d1_lo & 4) != 0 { 0x80u8 } else { 0x00u8 };
    let d1 = g_pad | d1_lo;

    // Force B overflow: bits 4..3 = bo[4..3], bits 1..0 = bo[2..1]; bits 7..5 and bit 2 are free.
    let bo_hi = (bo >> 3) & 3;
    let bo_mid = (bo >> 1) & 3;
    let d2 = if bo_hi + bo_mid < 4 {
        (bo_hi << 3) | 4 | bo_mid
    } else {
        0xe0 | (bo_hi << 3) | bo_mid
    };

    let d3 = ((bo & 1) << 7) | ((rh & 0x3e) << 1) | 2 | (rh & 1);
    let d4 = ((gh & 0x7f) << 1) | ((bh >> 5) & 1);
    let d5 = ((bh & 0x1f) << 3) | ((rv >> 3) & 7);
    let d6 = ((rv & 7) << 5) | ((gv >> 2) & 0x1f);
    let d7 = ((gv & 3) << 6) | (bv & 0x3f);

    (err, [d0, d1, d2, d3, d4, d5, d6, d7])
}

/// Finds two 4-bit representative RGB endpoints for a 4×4 block via max-variance channel split
/// followed by two iterations of 2-means clustering.
fn cluster_two_colors_4bit(block: &[[u8; 4]; 16]) -> ([u8; 3], [u8; 3]) {
    let mut min_c = [255u8; 3];
    let mut max_c = [0u8; 3];
    for t in block {
        for c in 0..3 {
            min_c[c] = min_c[c].min(t[c]);
            max_c[c] = max_c[c].max(t[c]);
        }
    }
    let span = [
        max_c[0] - min_c[0],
        max_c[1] - min_c[1],
        max_c[2] - min_c[2],
    ];
    let axis = if span[0] >= span[1] && span[0] >= span[2] {
        0
    } else if span[1] >= span[2] {
        1
    } else {
        2
    };
    let mid = (i32::from(min_c[axis]) + i32::from(max_c[axis])) / 2;
    let mut c0 = [0.0f32; 3];
    let mut c1 = [0.0f32; 3];
    let mut n0 = 0u32;
    let mut n1 = 0u32;
    for t in block {
        if i32::from(t[axis]) <= mid {
            for c in 0..3 {
                c0[c] += f32::from(t[c]);
            }
            n0 += 1;
        } else {
            for c in 0..3 {
                c1[c] += f32::from(t[c]);
            }
            n1 += 1;
        }
    }
    if n0 > 0 {
        for c in &mut c0 {
            *c /= n0 as f32;
        }
    }
    if n1 > 0 {
        for c in &mut c1 {
            *c /= n1 as f32;
        }
    } else {
        c1 = c0;
    }

    for _ in 0..2 {
        let mut s0 = [0.0f32; 3];
        let mut s1 = [0.0f32; 3];
        let mut k0 = 0u32;
        let mut k1 = 0u32;
        for t in block {
            let mut d0 = 0.0f32;
            let mut d1 = 0.0f32;
            for c in 0..3 {
                let v = f32::from(t[c]);
                let e0 = v - c0[c];
                let e1 = v - c1[c];
                d0 += e0 * e0;
                d1 += e1 * e1;
            }
            if d0 <= d1 {
                for c in 0..3 {
                    s0[c] += f32::from(t[c]);
                }
                k0 += 1;
            } else {
                for c in 0..3 {
                    s1[c] += f32::from(t[c]);
                }
                k1 += 1;
            }
        }
        if k0 > 0 && k1 > 0 {
            for c in 0..3 {
                c0[c] = s0[c] / k0 as f32;
                c1[c] = s1[c] / k1 as f32;
            }
        } else {
            break;
        }
    }

    (
        [
            quant_u8(c0[0], 15),
            quant_u8(c0[1], 15),
            quant_u8(c0[2], 15),
        ],
        [
            quant_u8(c1[0], 15),
            quant_u8(c1[1], 15),
            quant_u8(c1[2], 15),
        ],
    )
}

fn pack_etc2_t(c0: [u8; 3], c1: [u8; 3], dist_idx: usize, indices: &[u32; 16]) -> [u8; 8] {
    let r0_hi = (c0[0] >> 2) & 3;
    let r0_lo = c0[0] & 3;
    // Force R overflow: bits 4..3 = r0[3..2], bits 1..0 = r0[1..0]; bits 7..5 and bit 2 are free.
    let d0 = if r0_hi + r0_lo < 4 {
        (r0_hi << 3) | 4 | r0_lo
    } else {
        0xe0 | (r0_hi << 3) | r0_lo
    };
    let d1 = ((c0[1] & 0x0f) << 4) | (c0[2] & 0x0f);
    let d2 = ((c1[0] & 0x0f) << 4) | (c1[1] & 0x0f);
    let d3 = ((c1[2] & 0x0f) << 4) | (((dist_idx as u8) & 6) << 1) | 2 | ((dist_idx as u8) & 1);
    let idx = pack_etc2_indices(indices);
    [d0, d1, d2, d3, idx[0], idx[1], idx[2], idx[3]]
}

fn pack_etc2_h(c0: [u8; 3], c1: [u8; 3], dist_idx: usize, indices: &[u32; 16]) -> [u8; 8] {
    // Prevent R overflow: bit 7 is free, bits 6..3 = r0[3..0], bits 2..0 = g0[3..1].
    let d0_lo = ((c0[0] & 0x0f) << 3) | ((c0[1] >> 1) & 7);
    let r_pad = if (d0_lo & 4) != 0 { 0x80u8 } else { 0x00u8 };
    let d0 = r_pad | d0_lo;

    // Force G overflow: bit 4 = g0[0], bit 3 = b0[3], bits 1..0 = b0[2..1]; bits 7..5 and bit 2 free.
    let g_lo = ((c0[1] & 1) << 1) | ((c0[2] >> 3) & 1);
    let b_mid = (c0[2] >> 1) & 3;
    let d1 = if g_lo + b_mid < 4 {
        (g_lo << 3) | 4 | b_mid
    } else {
        0xe0 | (g_lo << 3) | b_mid
    };

    let d2 = ((c0[2] & 1) << 7) | ((c1[0] & 0x0f) << 3) | ((c1[1] >> 1) & 7);
    let d3 = ((c1[1] & 1) << 7)
        | ((c1[2] & 0x0f) << 3)
        | ((dist_idx as u8) & 4)
        | 2
        | (((dist_idx as u8) >> 1) & 1);
    let idx = pack_etc2_indices(indices);
    [d0, d1, d2, d3, idx[0], idx[1], idx[2], idx[3]]
}

fn fit_etc2_t(
    block: &[[u8; 4]; 16],
    ca: [u8; 3],
    cb: [u8; 3],
    mut bound: i64,
) -> Option<(i64, [u8; 8])> {
    let mut best: Option<(i64, [u8; 3], [u8; 3], usize, [u32; 16])> = None;
    for (c0, c1) in [(ca, cb), (cb, ca)] {
        let p0 = [expand4(c0[0]), expand4(c0[1]), expand4(c0[2])];
        let p1 = [expand4(c1[0]), expand4(c1[1]), expand4(c1[2])];
        for (dist_idx, &d) in ETC2_DISTANCES.iter().enumerate() {
            let pal = [
                p0,
                [
                    (p1[0] + d).clamp(0, 255),
                    (p1[1] + d).clamp(0, 255),
                    (p1[2] + d).clamp(0, 255),
                ],
                p1,
                [
                    (p1[0] - d).clamp(0, 255),
                    (p1[1] - d).clamp(0, 255),
                    (p1[2] - d).clamp(0, 255),
                ],
            ];
            let (err, indices) = fit_palette4(block, &pal, bound);
            if err < bound {
                bound = err;
                best = Some((err, c0, c1, dist_idx, indices));
            }
        }
    }
    best.map(|(err, c0, c1, dist_idx, indices)| (err, pack_etc2_t(c0, c1, dist_idx, &indices)))
}

fn fit_etc2_h(
    block: &[[u8; 4]; 16],
    ca: [u8; 3],
    cb: [u8; 3],
    mut bound: i64,
) -> Option<(i64, [u8; 8])> {
    let mut best: Option<(i64, [u8; 3], [u8; 3], usize, [u32; 16])> = None;
    let (hi, lo) = if ca >= cb { (ca, cb) } else { (cb, ca) };
    let same = hi == lo;
    for (dist_idx, &d) in ETC2_DISTANCES.iter().enumerate() {
        let need_ge = (dist_idx & 1) == 1;
        if same && !need_ge {
            continue;
        }
        let (c0, c1) = if need_ge { (hi, lo) } else { (lo, hi) };
        let p0 = [expand4(c0[0]), expand4(c0[1]), expand4(c0[2])];
        let p1 = [expand4(c1[0]), expand4(c1[1]), expand4(c1[2])];
        let pal = [
            [
                (p0[0] + d).clamp(0, 255),
                (p0[1] + d).clamp(0, 255),
                (p0[2] + d).clamp(0, 255),
            ],
            [
                (p0[0] - d).clamp(0, 255),
                (p0[1] - d).clamp(0, 255),
                (p0[2] - d).clamp(0, 255),
            ],
            [
                (p1[0] + d).clamp(0, 255),
                (p1[1] + d).clamp(0, 255),
                (p1[2] + d).clamp(0, 255),
            ],
            [
                (p1[0] - d).clamp(0, 255),
                (p1[1] - d).clamp(0, 255),
                (p1[2] - d).clamp(0, 255),
            ],
        ];
        let (err, indices) = fit_palette4(block, &pal, bound);
        if err < bound {
            bound = err;
            best = Some((err, c0, c1, dist_idx, indices));
        }
    }
    best.map(|(err, c0, c1, dist_idx, indices)| (err, pack_etc2_h(c0, c1, dist_idx, &indices)))
}

/// An ETC2 RGB8 colour block of RGBA8 texels row by row: evaluates ETC1 Individual/Differential,
/// ETC2 Planar (smooth gradients), ETC2 T-mode, and ETC2 H-mode (sharp two-hue edges) and selects
/// the lowest squared-error mode.
pub fn encode_etc2_rgb(block: &[[u8; 4]; 16]) -> [u8; 8] {
    let (mut best_err, mut best_bytes) = encode_etc1_with_error(block);
    if best_err == 0 {
        return best_bytes;
    }
    let (planar_err, planar_bytes) = fit_etc2_planar(block);
    if planar_err < best_err {
        best_err = planar_err;
        best_bytes = planar_bytes;
        if best_err == 0 {
            return best_bytes;
        }
    }
    let (ca, cb) = cluster_two_colors_4bit(block);
    if let Some((t_err, t_bytes)) = fit_etc2_t(block, ca, cb, best_err) {
        best_err = t_err;
        best_bytes = t_bytes;
        if best_err == 0 {
            return best_bytes;
        }
    }
    if let Some((_, h_bytes)) = fit_etc2_h(block, ca, cb, best_err) {
        best_bytes = h_bytes;
    }
    best_bytes
}

/// Fits two 5-bit differential base values (`0..=31`, `c2 - c1 in -4..=3`) close to the two
/// halves' channel averages so an ETC2 punch-through block never overflows into T/H/Planar modes.
fn fit_diff5(a1: f32, a2: f32) -> (i32, i32) {
    let c1 = (a1 * 31.0 / 255.0).round() as i32;
    let c2 = (a2 * 31.0 / 255.0).round() as i32;
    let diff = c2 - c1;
    if (-4..=3).contains(&diff) {
        (c1.clamp(0, 31), c2.clamp(0, 31))
    } else {
        let span = if diff > 3 { 3 } else { -4 };
        let mid = ((a1 + a2) * 0.5 * 31.0 / 255.0).round() as i32;
        let b1 = (mid - span / 2).clamp(0, 31);
        let b2 = (b1 + span).clamp(0, 31);
        let b1 = (b2 - span).clamp(0, 31);
        (b1, b2)
    }
}

/// Best punch-through modifier table for one half when `opaque == 0`: texels with `alpha < 128`
/// take index 2 (`[0, 0, 0, 0]`), opaque texels choose among index 0 (`0`), 1 (`+b`), and 3 (`-b`).
fn fit_punchthrough_half(
    block: &[[u8; 4]; 16],
    flip: bool,
    second: bool,
    base: [i32; 3],
) -> (i64, u32, [u32; 8]) {
    let mut texels = [[0u8; 4]; 8];
    for (i, (x, y)) in half(flip, second).enumerate() {
        texels[i] = block[y * 4 + x];
    }
    let mut best = (i64::MAX, 0, [0; 8]);
    for (table, mods) in ETC1_MODIFIERS.iter().enumerate() {
        let choices = [
            (
                0u32,
                [
                    base[0].clamp(0, 255),
                    base[1].clamp(0, 255),
                    base[2].clamp(0, 255),
                ],
            ),
            (
                1u32,
                [
                    (base[0] + mods[1]).clamp(0, 255),
                    (base[1] + mods[1]).clamp(0, 255),
                    (base[2] + mods[1]).clamp(0, 255),
                ],
            ),
            (
                3u32,
                [
                    (base[0] + mods[3]).clamp(0, 255),
                    (base[1] + mods[3]).clamp(0, 255),
                    (base[2] + mods[3]).clamp(0, 255),
                ],
            ),
        ];
        let mut sum = 0i64;
        let mut indices = [0u32; 8];
        for (i, t) in texels.iter().enumerate() {
            if t[3] < 128 {
                indices[i] = 2;
                continue;
            }
            let (r, g, b) = (i32::from(t[0]), i32::from(t[1]), i32::from(t[2]));
            let (mut e, mut pick) = (i32::MAX, 0u32);
            for (idx, p) in choices {
                let d0 = p[0] - r;
                let d1 = p[1] - g;
                let d2 = p[2] - b;
                let err = d0 * d0 + d1 * d1 + d2 * d2;
                if err < e {
                    (e, pick) = (err, idx);
                }
            }
            indices[i] = pick;
            sum += i64::from(e);
            if sum >= best.0 {
                break;
            }
        }
        if sum < best.0 {
            best = (sum, table as u32, indices);
        }
    }
    best
}

/// An ETC2 RGB8 punch-through alpha1 block of RGBA8 texels row by row: always uses 5+3-bit
/// differential colour without mode overflow; sets the opaque bit when every texel has
/// `alpha >= 128`, else clears it so index 2 encodes transparent black.
pub fn encode_etc2_rgba1(block: &[[u8; 4]; 16]) -> [u8; 8] {
    let all_opaque = block.iter().all(|t| t[3] >= 128);
    let mut best = (i64::MAX, 0u64);
    for flip in [false, true] {
        let average = |second: bool| -> Option<[f32; 3]> {
            let mut sum = [0u32; 3];
            let mut count = 0u32;
            for (x, y) in half(flip, second) {
                let t = block[y * 4 + x];
                if all_opaque || t[3] >= 128 {
                    for c in 0..3 {
                        sum[c] += u32::from(t[c]);
                    }
                    count += 1;
                }
            }
            (count > 0).then(|| sum.map(|v| v as f32 / count as f32))
        };
        let (a1, a2) = match (average(false), average(true)) {
            (Some(a), Some(b)) => (a, b),
            (Some(a), None) => (a, a),
            (None, Some(b)) => (b, b),
            (None, None) => ([0.0; 3], [0.0; 3]),
        };
        let mut c1 = [0i32; 3];
        let mut c2 = [0i32; 3];
        for c in 0..3 {
            (c1[c], c2[c]) = fit_diff5(a1[c], a2[c]);
        }
        let diff = [0, 1, 2].map(|c| c2[c] - c1[c]);
        let mut word = if all_opaque { 1u64 << 33 } else { 0u64 };
        for c in 0..3 {
            word |= (c1[c] as u64) << (59 - 8 * c);
            word |= ((diff[c] & 7) as u64) << (56 - 8 * c);
        }
        let expand = |v: i32| (v << 3) | (v >> 2);
        let (b1, b2) = (c1.map(expand), c2.map(expand));
        let (e1, t1, i1) = if all_opaque {
            fit_half(block, flip, false, b1)
        } else {
            fit_punchthrough_half(block, flip, false, b1)
        };
        let (e2, t2, i2) = if all_opaque {
            fit_half(block, flip, true, b2)
        } else {
            fit_punchthrough_half(block, flip, true, b2)
        };
        word |= u64::from(t1) << 37 | u64::from(t2) << 34 | u64::from(flip) << 32;
        for (second, indices) in [(false, i1), (true, i2)] {
            for ((x, y), index) in half(flip, second).zip(indices) {
                let bit = x * 4 + y;
                word |= u64::from(index >> 1) << (16 + bit);
                word |= u64::from(index & 1) << bit;
            }
        }
        if e1 + e2 < best.0 {
            best = (e1 + e2, word);
        }
    }
    best.1.to_be_bytes()
}

/// Compresses one RGBA8 level (rows as stored; a level smaller than a block repeats as tiles in
/// it, as the Editor's blocks do) to ETC1/ETC2/EAC blocks.
pub fn compress_level(rgba: &[u8], width: u32, height: u32, format: BlockFormat) -> Vec<u8> {
    compress(rgba, width, height, format, false)
}

pub(super) fn compress_runtime_eac(
    rgba: &[u8],
    width: u32,
    height: u32,
    format: BlockFormat,
) -> Vec<u8> {
    assert!(format.is_eac());
    compress(rgba, width, height, format, true)
}

fn compress(rgba: &[u8], width: u32, height: u32, format: BlockFormat, runtime: bool) -> Vec<u8> {
    let (w, h) = (width.max(1) as usize, height.max(1) as usize);
    let (bw, bh) = (w.div_ceil(4), h.div_ceil(4));
    let size = format.block_bytes();
    let mut out = vec![0u8; bw * bh * size];
    out.par_chunks_mut(bw * size)
        .enumerate()
        .for_each(|(by, row)| {
            for bx in 0..bw {
                let mut block = [[0u8; 4]; 16];
                for (i, texel) in block.iter_mut().enumerate() {
                    let (x, y) = if runtime {
                        (
                            bx * 4 + (i % 4) % (w - bx * 4).min(4),
                            by * 4 + (i / 4) % (h - by * 4).min(4),
                        )
                    } else {
                        ((bx * 4 + i % 4) % w, (by * 4 + i / 4) % h)
                    };
                    texel.copy_from_slice(&rgba[(y * w + x) * 4..][..4]);
                }
                let dst = &mut row[bx * size..][..size];
                if format.is_eac() {
                    // The independent eight-bit source fit is shared with EAC alpha. Its
                    // output is also a valid unsigned R11/RG11 block; fitting remains an
                    // approximation, with exact block counts in texturecompression.
                    for channel in 0..if format == BlockFormat::EacR { 1 } else { 2 } {
                        dst[channel * 8..channel * 8 + 8]
                            .copy_from_slice(&encode_alpha(&block.map(|t| t[channel])));
                    }
                } else if format == BlockFormat::Etc2Rgba1 {
                    dst.copy_from_slice(&encode_etc2_rgba1(&block));
                } else if format == BlockFormat::Etc1 {
                    dst.copy_from_slice(&encode_etc1(&block));
                } else {
                    if format == BlockFormat::Etc2Rgba8 {
                        dst[..8].copy_from_slice(&encode_alpha(&block.map(|t| t[3])));
                    }
                    dst[size - 8..].copy_from_slice(&encode_etc2_rgb(&block));
                }
            }
        });
    out
}

/// CPU reads use the eight-bit EAC interpretation measured in texturecompression. GPU
/// sampling uses the unsigned eleven-bit definition, including its multiplier-zero case.
pub(super) fn eac_texel(block: &[u8], x: usize, y: usize, eleven: bool) -> u16 {
    let table = (block[1] & 15) as usize;
    let multiplier = i32::from(block[1] >> 4);
    let bits = u64::from_be_bytes([
        0, 0, block[2], block[3], block[4], block[5], block[6], block[7],
    ]);
    let index = ((bits >> ((15 - (x * 4 + y)) * 3)) & 7) as usize;
    let modifier = eac_modifiers(table)[index];
    let base = i32::from(block[0]);
    if eleven {
        (base * 8 + 4 + modifier * if multiplier == 0 { 1 } else { multiplier * 8 }).clamp(0, 2047)
            as u16
    } else {
        (base + modifier * multiplier).clamp(0, 255) as u16
    }
}

pub(super) fn decode_eac_texel(format: BlockFormat, block: &[u8], index: usize) -> [u8; 4] {
    let (x, y) = (index % 4, index / 4);
    let mut output = [0, 0, 0, 255];
    output[0] = eac_texel(block, x, y, false) as u8;
    if format == BlockFormat::EacRg {
        output[1] = eac_texel(&block[8..], x, y, false) as u8;
    }
    output
}

/// Fixed-point approximation of the measured OpenGL channel conversion. The complete
/// eac.values control retains one-UNorm16-step residuals for multiplier-zero blocks;
/// other profiles use ideal UNorm11. No byte-precision reduction is applied to GPU data.
fn eac_gpu_value(value: u16, measured: bool) -> u16 {
    if measured {
        const SCALE_NUMERATOR: u32 = 65567;
        const SCALE_DENOMINATOR: u32 = 2048;
        let expanded =
            (u32::from(value) * SCALE_NUMERATOR + SCALE_DENOMINATOR / 2) / SCALE_DENOMINATOR;
        expanded as u16
    } else {
        ((u32::from(value) * 65535 + 1023) / 2047) as u16
    }
}

/// Tightly packed unsigned normalized 16-bit red or red/green channels for GPU upload.
pub fn decode_eac_gpu(
    format: BlockFormat,
    blocks: &[u8],
    width: u32,
    height: u32,
    measured: bool,
) -> Vec<u8> {
    assert!(format.is_eac());
    let (w, h) = (width.max(1) as usize, height.max(1) as usize);
    let channels = if format == BlockFormat::EacR { 1 } else { 2 };
    let mut output = vec![0; w * h * channels * 2];
    let columns = w.div_ceil(4);
    for (i, block) in blocks.chunks_exact(format.block_bytes()).enumerate() {
        let (bx, by) = (i % columns * 4, i / columns * 4);
        if by >= h {
            break;
        }
        for y in 0..4.min(h - by) {
            for x in 0..4.min(w - bx) {
                for channel in 0..channels {
                    let value = eac_texel(&block[channel * 8..], x, y, true);
                    let at = (((by + y) * w + bx + x) * channels + channel) * 2;
                    output[at..at + 2]
                        .copy_from_slice(&eac_gpu_value(value, measured).to_le_bytes());
                }
            }
        }
    }
    output
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn eac_cpu_bytes_and_gpu_channels_use_distinct_precision() {
        let red = [128, 13, 255, 255, 255, 255, 255, 255];
        let green = [64, 48, 0, 0, 0, 0, 0, 0];
        let block: Vec<_> = red.into_iter().chain(green).collect();
        for format in [BlockFormat::EacR, BlockFormat::EacRg] {
            let bytes = &block[..format.block_bytes()];
            for index in 0..16 {
                assert_eq!(
                    decode_eac_texel(format, bytes, index),
                    [
                        128,
                        if format == BlockFormat::EacRg { 55 } else { 0 },
                        0,
                        255
                    ]
                );
            }
            let blocks = bytes.repeat(format.level_size(3, 7) / format.block_bytes());
            let gpu = decode_eac_gpu(format, &blocks, 3, 7, true);
            let channels = if format == BlockFormat::EacR { 1 } else { 2 };
            assert_eq!(gpu.len(), 3 * 7 * channels * 2);
            for pixel in gpu.chunks_exact(channels * 2) {
                // Unity 6000.0.71f1, texturecompression eac.manual controls.
                assert_eq!(u16::from_le_bytes(pixel[..2].try_into().unwrap()), 33200);
                if channels == 2 {
                    assert_eq!(u16::from_le_bytes(pixel[2..].try_into().unwrap()), 14215);
                }
            }
            assert_eq!(
                super::super::decode_block_texel(format, bytes, 0).unwrap()[0],
                128.0 / 255.0
            );
            assert!(super::super::decode_block_texel(format, bytes, 16).is_none());
            assert!(
                super::super::decode_block_texel(format, &bytes[..bytes.len() - 1], 0).is_none()
            );
        }
    }
    #[test]
    fn runtime_eac_partial_blocks_repeat_the_remaining_rows_and_columns() {
        let rgba: Vec<_> = (0..5)
            .flat_map(|y| (0..6).flat_map(move |x| [(x * 39) as u8, (y * 51) as u8, 0, 255]))
            .collect();
        let encoded = compress_runtime_eac(&rgba, 6, 5, BlockFormat::EacRg);
        let mut edge = [[0; 4]; 16];
        for (i, pixel) in edge.iter_mut().enumerate() {
            let x = 4 + (i % 4) % 2;
            pixel.copy_from_slice(&rgba[(4 * 6 + x) * 4..][..4]);
        }
        assert_eq!(&encoded[48..56], &encode_alpha(&edge.map(|p| p[0])));
        assert_eq!(&encoded[56..64], &encode_alpha(&edge.map(|p| p[1])));
    }

    #[test]
    fn etc2_rgba1_round_trips_opaque_transparent_and_mixed_blocks() {
        let opaque = [[180, 90, 40, 255]; 16];
        let encoded_opaque = encode_etc2_rgba1(&opaque);
        assert_ne!(encoded_opaque[3] & 2, 0, "opaque bit set");
        let mut decoded = [0u32; 16];
        texture2ddecoder::decode_etc2_rgba1_block(&encoded_opaque, &mut decoded);
        for p in decoded {
            let [b, g, r, a] = p.to_le_bytes();
            assert_eq!(a, 255);
            assert!((i32::from(r) - 180).abs() <= 8);
            assert!((i32::from(g) - 90).abs() <= 8);
            assert!((i32::from(b) - 40).abs() <= 8);
        }

        let mut mixed = [[200, 100, 50, 255]; 16];
        for i in [0, 3, 5, 10, 15] {
            mixed[i] = [12, 34, 56, 0];
        }
        mixed[1] = [240, 140, 90, 255];
        mixed[2] = [160, 60, 10, 255];
        let encoded_mixed = encode_etc2_rgba1(&mixed);
        assert_eq!(encoded_mixed[3] & 2, 0, "opaque bit clear");
        texture2ddecoder::decode_etc2_rgba1_block(&encoded_mixed, &mut decoded);
        for (i, p) in decoded.into_iter().enumerate() {
            let [b, g, r, a] = p.to_le_bytes();
            if mixed[i][3] < 128 {
                assert_eq!(a, 0, "texel {i} transparent");
            } else {
                assert_eq!(a, 255, "texel {i} opaque");
                assert!(
                    (i32::from(r) - i32::from(mixed[i][0])).abs() <= 16,
                    "texel {i} r"
                );
                assert!(
                    (i32::from(g) - i32::from(mixed[i][1])).abs() <= 16,
                    "texel {i} g"
                );
                assert!(
                    (i32::from(b) - i32::from(mixed[i][2])).abs() <= 16,
                    "texel {i} b"
                );
            }
        }

        // Extreme contrast halves must stay in differential range without T/H/Planar overflow.
        let mut extreme = [[0, 0, 0, 255]; 16];
        for y in 0..4 {
            for x in 2..4 {
                extreme[y * 4 + x] = [255, 255, 255, 255];
            }
        }
        let encoded_extreme = encode_etc2_rgba1(&extreme);
        texture2ddecoder::decode_etc2_rgba1_block(&encoded_extreme, &mut decoded);
        for p in decoded {
            assert_eq!(p.to_le_bytes()[3], 255);
        }
    }

    #[test]
    fn etc_and_eac_encoders_match_reference_search_bit_for_bit() {
        let mut block = [[0u8; 4]; 16];
        for (i, px) in block.iter_mut().enumerate() {
            *px = [
                ((i * 19 + 11) & 0xff) as u8,
                ((i * 37 + 5) & 0xff) as u8,
                ((i * 53 + 29) & 0xff) as u8,
                ((i * 17) & 0xff) as u8,
            ];
        }
        // Verify optimized fit_half matches unoptimized table/modifier scan bit-for-bit.
        for flip in [false, true] {
            for second in [false, true] {
                let base = [120, 95, 160];
                let got = fit_half(&block, flip, second, base);
                let mut ref_best = (i64::MAX, 0u32, [0u32; 8]);
                for (table, mods) in ETC1_MODIFIERS.iter().enumerate() {
                    let mut sum = 0i64;
                    let mut indices = [0u32; 8];
                    for (i, (x, y)) in half(flip, second).enumerate() {
                        let t = block[y * 4 + x];
                        let (mut e, mut pick) = (i64::MAX, 0u32);
                        for (k, m) in mods.iter().enumerate() {
                            let err: i64 = (0..3)
                                .map(|c| {
                                    let d =
                                        i64::from((base[c] + m).clamp(0, 255)) - i64::from(t[c]);
                                    d * d
                                })
                                .sum();
                            if err < e {
                                (e, pick) = (err, k as u32);
                            }
                        }
                        indices[i] = pick;
                        sum += e;
                    }
                    if sum < ref_best.0 {
                        ref_best = (sum, table as u32, indices);
                    }
                }
                assert_eq!(got, ref_best);
            }
        }
        // Verify encode_alpha matches unoptimized search bit-for-bit on a full-range ramp.
        let alpha_in = block.map(|p| p[3]);
        let alpha = encode_alpha(&alpha_in);
        let (lo, hi) = alpha_in.iter().fold((255i32, 0i32), |(lo, hi), &a| {
            (lo.min(a.into()), hi.max(a.into()))
        });
        let mut ref_best = (i64::MAX, 0usize, 1i32, lo);
        'ref_search: for table in 0..16 {
            let mods = eac_modifiers(table);
            let (low, high) = (mods[3], mods[7]);
            let span = high - low;
            let fit = ((hi - lo + span - 1) / span).clamp(1, 15);
            for mul in (fit - 1).max(1)..=(fit + 1).min(15) {
                let centre = ((lo - low * mul) + (hi - high * mul)) / 2;
                for base in centre - 1..=centre + 1 {
                    let base = base.clamp(0, 255);
                    let mut sum = 0i64;
                    for &a in &alpha_in {
                        let a = i32::from(a);
                        let best_d = mods
                            .iter()
                            .map(|m| {
                                let d = (base + m * mul).clamp(0, 255) - a;
                                d * d
                            })
                            .min()
                            .unwrap();
                        sum += i64::from(best_d);
                    }
                    if sum < ref_best.0 {
                        ref_best = (sum, table, mul, base);
                        if sum == 0 {
                            break 'ref_search;
                        }
                    }
                }
            }
        }
        assert_eq!(alpha[0], ref_best.3 as u8);
        assert_eq!(alpha[1], ((ref_best.2 as u8) << 4) | ref_best.1 as u8);
        for y in 0..4 {
            for x in 0..4 {
                let decoded = eac_texel(&alpha, x, y, false) as i32;
                assert!((decoded - i32::from(alpha_in[y * 4 + x])).abs() <= 24);
            }
        }
    }

    fn decode_etc2_block_rgb(bytes: &[u8; 8]) -> [[u8; 3]; 16] {
        let mut out = [0u32; 16];
        texture2ddecoder::decode_etc2_rgb_block(bytes, &mut out);
        std::array::from_fn(|i| {
            let [b, g, r, _] = out[i].to_le_bytes();
            [r, g, b]
        })
    }

    fn block_mse(src: &[[u8; 4]; 16], decoded: &[[u8; 3]; 16]) -> i64 {
        src.iter()
            .zip(decoded.iter())
            .map(|(a, b)| {
                let dr = i64::from(a[0]) - i64::from(b[0]);
                let dg = i64::from(a[1]) - i64::from(b[1]);
                let db = i64::from(a[2]) - i64::from(b[2]);
                dr * dr + dg * dg + db * db
            })
            .sum()
    }

    #[test]
    fn etc2_planar_packs_and_decodes_across_all_blue_overflow_cases() {
        // Test every 6-bit blue origin value (0..64) so both underflow and overflow B-trigger
        // branches and R/G non-overflow padding are verified against the ETC2 spec decoder.
        for bo in 0u8..64 {
            let mut block = [[0u8; 4]; 16];
            let o = [expand6(19), expand7(73), expand6(bo)];
            let h = [expand6(45), expand7(101), expand6(bo.wrapping_add(17) & 63)];
            let v = [expand6(9), expand7(31), expand6(bo.wrapping_add(39) & 63)];
            for y in 0..4i32 {
                for x in 0..4i32 {
                    let r = ((x * (h[0] - o[0]) + y * (v[0] - o[0]) + 4 * o[0] + 2) >> 2)
                        .clamp(0, 255) as u8;
                    let g = ((x * (h[1] - o[1]) + y * (v[1] - o[1]) + 4 * o[1] + 2) >> 2)
                        .clamp(0, 255) as u8;
                    let b = ((x * (h[2] - o[2]) + y * (v[2] - o[2]) + 4 * o[2] + 2) >> 2)
                        .clamp(0, 255) as u8;
                    block[(y * 4 + x) as usize] = [r, g, b, 255];
                }
            }
            let (err, packed) = fit_etc2_planar(&block);
            let decoded = decode_etc2_block_rgb(&packed);
            assert_eq!(
                block_mse(&block, &decoded),
                err,
                "planar bit-packing mismatch for bo={bo}"
            );
            assert!(
                err <= 16 * 3 * 16,
                "planar gradient error too high for bo={bo}: {err}"
            );
        }
    }

    #[test]
    fn etc2_t_mode_packs_and_decodes_exact_palette() {
        for r0 in 0u8..16 {
            for dist_idx in 0usize..8 {
                let c0 = [r0, (r0 * 5 + 3) & 15, (r0 * 7 + 1) & 15];
                let c1 = [(r0 + 7) & 15, (r0 + 11) & 15, (r0 + 3) & 15];
                let p0 = [expand4(c0[0]), expand4(c0[1]), expand4(c0[2])];
                let p1 = [expand4(c1[0]), expand4(c1[1]), expand4(c1[2])];
                let d = ETC2_DISTANCES[dist_idx];
                let pal = [
                    p0,
                    [
                        (p1[0] + d).clamp(0, 255),
                        (p1[1] + d).clamp(0, 255),
                        (p1[2] + d).clamp(0, 255),
                    ],
                    p1,
                    [
                        (p1[0] - d).clamp(0, 255),
                        (p1[1] - d).clamp(0, 255),
                        (p1[2] - d).clamp(0, 255),
                    ],
                ];
                let indices: [u32; 16] = std::array::from_fn(|i| ((i + dist_idx) & 3) as u32);
                let packed = pack_etc2_t(c0, c1, dist_idx, &indices);
                let decoded = decode_etc2_block_rgb(&packed);
                for (i, (&idx, &px)) in indices.iter().zip(decoded.iter()).enumerate() {
                    let expected = pal[idx as usize].map(|v| v as u8);
                    assert_eq!(
                        px, expected,
                        "T-mode mismatch r0={r0} d={dist_idx} pixel={i}"
                    );
                }
            }
        }
    }

    #[test]
    fn etc2_h_mode_packs_and_decodes_exact_palette() {
        for seed in 0u8..16 {
            let ca = [seed, (seed * 3 + 5) & 15, (seed * 11 + 2) & 15];
            let cb = [(seed + 9) & 15, (seed + 4) & 15, (seed + 13) & 15];
            let (hi, lo) = if ca >= cb { (ca, cb) } else { (cb, ca) };
            for dist_idx in 0usize..8 {
                let (c0, c1) = if (dist_idx & 1) == 1 {
                    (hi, lo)
                } else {
                    (lo, hi)
                };
                let p0 = [expand4(c0[0]), expand4(c0[1]), expand4(c0[2])];
                let p1 = [expand4(c1[0]), expand4(c1[1]), expand4(c1[2])];
                let d = ETC2_DISTANCES[dist_idx];
                let pal = [
                    [
                        (p0[0] + d).clamp(0, 255),
                        (p0[1] + d).clamp(0, 255),
                        (p0[2] + d).clamp(0, 255),
                    ],
                    [
                        (p0[0] - d).clamp(0, 255),
                        (p0[1] - d).clamp(0, 255),
                        (p0[2] - d).clamp(0, 255),
                    ],
                    [
                        (p1[0] + d).clamp(0, 255),
                        (p1[1] + d).clamp(0, 255),
                        (p1[2] + d).clamp(0, 255),
                    ],
                    [
                        (p1[0] - d).clamp(0, 255),
                        (p1[1] - d).clamp(0, 255),
                        (p1[2] - d).clamp(0, 255),
                    ],
                ];
                let indices: [u32; 16] = std::array::from_fn(|i| ((i * 3 + dist_idx) & 3) as u32);
                let packed = pack_etc2_h(c0, c1, dist_idx, &indices);
                let decoded = decode_etc2_block_rgb(&packed);
                for (i, (&idx, &px)) in indices.iter().zip(decoded.iter()).enumerate() {
                    let expected = pal[idx as usize].map(|v| v as u8);
                    assert_eq!(
                        px, expected,
                        "H-mode mismatch seed={seed} d={dist_idx} pixel={i}"
                    );
                }
            }
        }
    }

    #[test]
    fn etc2_rgb_sharply_outperforms_etc1_on_diagonal_two_hue_edges_and_gradients() {
        // Diagonal bright-white line across a saturated pink UI band: ETC1 subblocks mix hues,
        // while ETC2 T/H modes represent both exact hues cleanly.
        let pink = [238u8, 51, 136, 255];
        let white = [255u8, 255, 255, 255];
        let mut diag = [pink; 16];
        for i in 0..4 {
            diag[i * 4 + i] = white;
        }
        let etc1_mse = block_mse(&diag, &decode_etc2_block_rgb(&encode_etc1(&diag)));
        let etc2_mse = block_mse(&diag, &decode_etc2_block_rgb(&encode_etc2_rgb(&diag)));
        assert!(
            etc2_mse * 10 < etc1_mse,
            "expected ETC2 T/H mode to cut diagonal edge MSE by >10x: etc1={etc1_mse}, etc2={etc2_mse}"
        );

        // Smooth 2D RGB gradient: ETC2 Planar mode eliminates subblock staircasing.
        let mut grad = [[0u8; 4]; 16];
        for y in 0..4 {
            for x in 0..4 {
                grad[y * 4 + x] = [
                    (40 + x * 48 + y * 12) as u8,
                    (200 - x * 16 - y * 36) as u8,
                    (60 + x * 20 + y * 40) as u8,
                    255,
                ];
            }
        }
        let g_etc1 = block_mse(&grad, &decode_etc2_block_rgb(&encode_etc1(&grad)));
        let g_etc2 = block_mse(&grad, &decode_etc2_block_rgb(&encode_etc2_rgb(&grad)));
        assert!(
            g_etc2 * 20 < g_etc1,
            "expected ETC2 Planar mode to cut smooth gradient MSE by >20x: etc1={g_etc1}, etc2={g_etc2}"
        );
    }
}
