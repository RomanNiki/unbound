//! Pure-Rust ASTC HDR (and LDR-to-float) 2D block decoder conforming to the Khronos ASTC
//! specification (all square/rectangular 2D footprints 4×4 through 12×12, void-extent HDR & LDR
//! blocks, 1–4 partitions, single & dual-plane weights, BISE trit/quint/bit decoding, and all 16
//! LDR/HDR color endpoint modes with LNS-to-IEEE-754-binary16 conversion).
//!
//! Shared by mobile `unbound-render` block fallbacks, `unbound-bundle::utex` HDR decoding, and
//! Android/iOS `texture-decode-blocks` FFI so no C++ `astcenc` dependency is needed on mobile.

use anyhow::{Result, bail};

/// Converts an IEEE-754 binary16 bit pattern to `f32`.
#[inline]
pub fn f16_to_f32(h: u16) -> f32 {
    let sign = u32::from(h & 0x8000) << 16;
    let exp = u32::from((h >> 10) & 0x1F);
    let mant = u32::from(h & 0x03FF);
    let bits = if exp == 0 {
        if mant == 0 {
            sign
        } else {
            let mut m = mant;
            let mut e = 127i32 - 14;
            while (m & 0x0400) == 0 {
                m <<= 1;
                e -= 1;
            }
            m &= 0x03FF;
            sign | ((e as u32) << 23) | (m << 13)
        }
    } else if exp == 0x1F {
        sign | 0x7F80_0000 | (mant << 13)
    } else {
        sign | ((exp + (127 - 15)) << 23) | (mant << 13)
    };
    f32::from_bits(bits)
}

/// Converts an `f32` to IEEE-754 binary16 (round-to-nearest-even).
#[inline]
pub fn f32_to_f16(v: f32) -> u16 {
    let bits = v.to_bits();
    let sign = ((bits >> 16) & 0x8000) as u16;
    let exp = ((bits >> 23) & 0xFF) as i32;
    let mant = bits & 0x007F_FFFF;
    if exp == 0xFF {
        if mant == 0 {
            return sign | 0x7C00;
        }
        let payload = ((mant >> 13) as u16).max(1);
        return sign | 0x7C00 | payload;
    }
    let e = exp - 127 + 15;
    if e >= 31 {
        return sign | 0x7C00;
    }
    if e <= 0 {
        if e < -10 {
            return sign;
        }
        let full = mant | 0x0080_0000;
        let shift = (14 - e) as u32;
        let half_lsb = 1u32 << (shift - 1);
        let rounded = (full + half_lsb - 1 + ((full >> shift) & 1)) >> shift;
        return sign | (rounded as u16);
    }
    let half_lsb = 0x1000u32;
    let rounded = mant + half_lsb - 1 + ((mant >> 13) & 1);
    if (rounded & 0x0080_0000) != 0 {
        let new_e = e + 1;
        if new_e >= 31 {
            return sign | 0x7C00;
        }
        return sign | ((new_e as u16) << 10);
    }
    sign | ((e as u16) << 10) | ((rounded >> 13) as u16)
}

/// Decodes a 2D ASTC HDR (or mixed HDR/LDR) texture level into tightly packed RGBA32F
/// little-endian bytes (`width * height * 16` bytes, 4 × `f32` per texel).
pub fn decode_astc_hdr_to_rgba_f32(
    blocks: &[u8],
    width: usize,
    height: usize,
    bw: usize,
    bh: usize,
) -> Result<Vec<u8>> {
    if width == 0 || height == 0 {
        bail!("ASTC HDR decode: empty dimensions {width}x{height}");
    }
    if !(4..=12).contains(&bw) || !(4..=12).contains(&bh) {
        bail!("ASTC HDR decode: unsupported block footprint {bw}x{bh}");
    }
    let bx = width.div_ceil(bw);
    let by = height.div_ceil(bh);
    let expected = bx
        .checked_mul(by)
        .and_then(|n| n.checked_mul(16))
        .ok_or_else(|| anyhow::anyhow!("ASTC HDR decode: block count overflow"))?;
    if blocks.len() < expected {
        bail!(
            "ASTC HDR decode: truncated input ({} bytes, need {expected} for {width}x{height} {bw}x{bh})",
            blocks.len()
        );
    }
    let pixel_count = width
        .checked_mul(height)
        .ok_or_else(|| anyhow::anyhow!("ASTC HDR decode: pixel count overflow"))?;
    let out_bytes = pixel_count
        .checked_mul(16)
        .ok_or_else(|| anyhow::anyhow!("ASTC HDR decode: output size overflow"))?;
    let mut out = vec![0u8; out_bytes];
    let mut texels = [[0.0f32; 4]; 144]; // max 12x12

    for ty in 0..by {
        for tx in 0..bx {
            let block_idx = ty * bx + tx;
            let block: &[u8; 16] = blocks[block_idx * 16..(block_idx + 1) * 16]
                .try_into()
                .unwrap();
            decode_block_f32(block, bw, bh, &mut texels[..bw * bh])?;
            let max_y = bh.min(height - ty * bh);
            let max_x = bw.min(width - tx * bw);
            for y in 0..max_y {
                let dst_row = ((ty * bh + y) * width + tx * bw) * 16;
                for x in 0..max_x {
                    let px = texels[y * bw + x];
                    let off = dst_row + x * 16;
                    out[off..off + 4].copy_from_slice(&px[0].to_le_bytes());
                    out[off + 4..off + 8].copy_from_slice(&px[1].to_le_bytes());
                    out[off + 8..off + 12].copy_from_slice(&px[2].to_le_bytes());
                    out[off + 12..off + 16].copy_from_slice(&px[3].to_le_bytes());
                }
            }
        }
    }
    Ok(out)
}

/// Decodes a single 16-byte ASTC HDR/LDR block into `bw * bh` RGBA `f32` texels.
pub fn decode_block_f32(
    block: &[u8; 16],
    bw: usize,
    bh: usize,
    out: &mut [[f32; 4]],
) -> Result<()> {
    let raw = u128::from_le_bytes(*block);
    let get_bits = |offset: u32, count: u32| -> u32 {
        if count == 0 {
            return 0;
        }
        ((raw >> offset) & ((1u128 << count) - 1)) as u32
    };

    // Void-extent block: bits[0..9] == 0x1FC.
    if get_bits(0, 9) == 0x1FC {
        let is_hdr = get_bits(9, 1) != 0;
        if get_bits(10, 2) != 0b11 {
            bail!("invalid ASTC void-extent reserved bits");
        }
        let min_s = get_bits(12, 13);
        let max_s = get_bits(25, 13);
        let min_t = get_bits(38, 13);
        let max_t = get_bits(51, 13);
        let all_ones = min_s == 0x1FFF && max_s == 0x1FFF && min_t == 0x1FFF && max_t == 0x1FFF;
        if !all_ones && (min_s >= max_s || min_t >= max_t) {
            bail!("invalid ASTC void-extent coordinates");
        }
        let r_raw = u16::from_le_bytes([block[8], block[9]]);
        let g_raw = u16::from_le_bytes([block[10], block[11]]);
        let b_raw = u16::from_le_bytes([block[12], block[13]]);
        let a_raw = u16::from_le_bytes([block[14], block[15]]);
        let color = if is_hdr {
            [
                f16_to_f32(r_raw),
                f16_to_f32(g_raw),
                f16_to_f32(b_raw),
                f16_to_f32(a_raw),
            ]
        } else {
            [
                f32::from(r_raw) / 65535.0,
                f32::from(g_raw) / 65535.0,
                f32::from(b_raw) / 65535.0,
                f32::from(a_raw) / 65535.0,
            ]
        };
        for px in out.iter_mut().take(bw * bh) {
            *px = color;
        }
        return Ok(());
    }

    // Parse 11-bit block mode.
    let mode = get_bits(0, 11);
    let (grid_w, grid_h, weight_range_idx, dual_plane) = decode_block_mode(mode)?;
    if grid_w > bw || grid_h > bh {
        bail!("ASTC weight grid {grid_w}x{grid_h} exceeds block {bw}x{bh}");
    }
    let plane_count = if dual_plane { 2 } else { 1 };
    let weight_count = grid_w * grid_h * plane_count;
    if weight_count > 64 {
        bail!("ASTC weight count {weight_count} exceeds 64");
    }
    let weight_max_val = WEIGHT_MAX_VAL[weight_range_idx];
    let weight_bits = bise_bit_count(weight_count, weight_max_val);
    if !(24..=96).contains(&weight_bits) {
        bail!("ASTC weight bit count {weight_bits} out of range 24..=96");
    }

    let part_count = (get_bits(11, 2) + 1) as usize;
    if dual_plane && part_count == 4 {
        bail!("ASTC dual-plane is illegal with 4 partitions");
    }

    let mut cems = [0u32; 4];
    let (part_seed, color_bit_start, extra_cem_bits) = if part_count == 1 {
        cems[0] = get_bits(13, 4);
        (0u32, 17usize, 0usize)
    } else {
        let seed = get_bits(13, 10);
        let cem_field = get_bits(23, 6);
        let cem_class = cem_field & 0x3;
        if cem_class == 0 {
            let shared = cem_field >> 2;
            for c in cems.iter_mut().take(part_count) {
                *c = shared;
            }
            (seed, 29usize, 0usize)
        } else {
            let base_class = cem_class - 1;
            let extra_bits = 3 * part_count - 4;
            let config_base = 128 - weight_bits - extra_bits - if dual_plane { 2 } else { 0 };
            let mut combined = (cem_field >> 2) as u64;
            let extra = get_bits(config_base as u32, extra_bits as u32) as u64;
            combined |= extra << 4;
            let mut classes = [0u32; 4];
            for c in classes.iter_mut().take(part_count) {
                *c = base_class + (combined & 1) as u32;
                combined >>= 1;
            }
            for i in 0..part_count {
                let low = (combined & 3) as u32;
                combined >>= 2;
                cems[i] = (classes[i] << 2) | low;
            }
            (seed, 29usize, extra_bits)
        }
    };

    let ccs = if dual_plane {
        let ccs_pos = 128 - weight_bits - extra_cem_bits - 2;
        get_bits(ccs_pos as u32, 2) as usize
    } else {
        0
    };

    let total_color_ints: usize = cems[..part_count]
        .iter()
        .map(|&cem| ((cem >> 2) as usize + 1) * 2)
        .sum();
    if total_color_ints > 18 {
        bail!("ASTC color endpoint integer count {total_color_ints} exceeds 18");
    }

    let config_bits = weight_bits + extra_cem_bits + if dual_plane { 2 } else { 0 };
    if color_bit_start + config_bits > 128 {
        bail!("ASTC block bit budget overflow");
    }
    let avail_color_bits = 128 - color_bit_start - config_bits;
    let Some(color_max_val) = find_color_max_val(total_color_ints, avail_color_bits) else {
        bail!(
            "ASTC insufficient color endpoint bits ({avail_color_bits} for {total_color_ints} ints)"
        );
    };

    // Decode color endpoint integers from `color_bit_start`.
    let mut color_ints = [0u8; 18];
    let color_stream = raw >> color_bit_start;
    decode_bise(
        color_stream,
        total_color_ints,
        color_max_val,
        &mut color_ints,
    );
    for v in color_ints.iter_mut().take(total_color_ints) {
        *v = unquantize_color(*v, color_max_val);
    }

    // Decode endpoints for each partition.
    let mut endpoints = [([0i32; 4], [0i32; 4], false, false); 4];
    let mut cursor = 0usize;
    for p in 0..part_count {
        let cem = cems[p];
        let count = ((cem >> 2) as usize + 1) * 2;
        endpoints[p] = decode_endpoints(cem, &color_ints[cursor..cursor + count]);
        cursor += count;
    }

    // Decode weights from MSB (bit 127) downward (bit-reversed).
    let weight_stream = raw.reverse_bits();
    let mut raw_weights = [0u8; 64];
    decode_bise(
        weight_stream,
        weight_count,
        weight_max_val,
        &mut raw_weights,
    );
    for w in raw_weights.iter_mut().take(weight_count) {
        *w = unquantize_weight(*w, weight_max_val);
    }

    // Infill weight grid to `(bw, bh)`.
    let mut w_plane0 = [0u8; 144];
    let mut w_plane1 = [0u8; 144];
    infill_weights(
        &raw_weights,
        grid_w,
        grid_h,
        bw,
        bh,
        plane_count,
        0,
        &mut w_plane0,
    );
    if dual_plane {
        infill_weights(
            &raw_weights,
            grid_w,
            grid_h,
            bw,
            bh,
            plane_count,
            1,
            &mut w_plane1,
        );
    }

    let small_block = bw * bh < 31;
    for y in 0..bh {
        for x in 0..bw {
            let idx = y * bw + x;
            let part = if part_count == 1 {
                0
            } else {
                select_partition(
                    part_seed,
                    x as u32,
                    y as u32,
                    part_count as u32,
                    small_block,
                )
            };
            let (e0, e1, rgb_hdr, alpha_hdr) = endpoints[part];
            let mut rgba = [0.0f32; 4];
            for ch in 0..4 {
                let w = if dual_plane && ch == ccs {
                    w_plane1[idx] as i32
                } else {
                    w_plane0[idx] as i32
                };
                let is_hdr_ch = if ch < 3 { rgb_hdr } else { alpha_hdr };
                if is_hdr_ch {
                    // Interpolate 16-bit LNS values and convert to binary16 -> f32.
                    let c0 = e0[ch];
                    let c1 = e1[ch];
                    let interp = ((c0 * (64 - w) + c1 * w + 32) >> 6).clamp(0, 0xFFFF) as u16;
                    rgba[ch] = f16_to_f32(lns_to_f16(interp));
                } else {
                    // Interpolate 16-bit UNORM endpoints (0..=65535).
                    let c0 = e0[ch] * 257;
                    let c1 = e1[ch] * 257;
                    let interp = (c0 * (64 - w) + c1 * w + 32) >> 6;
                    rgba[ch] = (interp.clamp(0, 65535) as f32) / 65535.0;
                }
            }
            out[idx] = rgba;
        }
    }
    Ok(())
}

/// Maps `weight_range_idx` (0..12) to maximum BISE value (`range - 1`).
const WEIGHT_MAX_VAL: [u32; 12] = [1, 2, 3, 4, 5, 7, 9, 11, 15, 19, 23, 31];

fn decode_block_mode(mode: u32) -> Result<(usize, usize, usize, bool)> {
    let dual_plane = ((mode >> 10) & 1) != 0;
    let h = (mode >> 9) & 1;
    let (r, a, b, layout);
    if (mode & 3) != 0 {
        let r0 = (mode >> 4) & 1;
        let r1 = mode & 1;
        let r2 = (mode >> 1) & 1;
        r = (r2 << 2) | (r1 << 1) | r0;
        a = (mode >> 5) & 3;
        b = (mode >> 7) & 3;
        layout = (mode >> 2) & 3;
    } else {
        let r0 = (mode >> 4) & 1;
        let r1 = (mode >> 2) & 1;
        let r2 = (mode >> 3) & 1;
        r = (r2 << 2) | (r1 << 1) | r0;
        if ((mode >> 2) & 3) == 0 {
            bail!("reserved ASTC block mode 0x{mode:03x}");
        }
        a = (mode >> 5) & 3;
        b = (mode >> 9) & 3;
        layout = 4 + ((mode >> 7) & 3);
    }
    if r == 0 {
        bail!("reserved ASTC block mode R=0 (0x{mode:03x})");
    }
    let (gw, gh) = match layout {
        0 => (b + 4, a + 2),
        1 => (b + 8, a + 2),
        2 => (a + 2, b + 8),
        3 => {
            if (b & 2) == 0 {
                (a + 2, (b & 1) + 6)
            } else {
                ((b & 1) + 2, a + 2)
            }
        }
        4 => (12, a + 2),
        5 => (a + 2, 12),
        6 => {
            // Layout 6 (`A+6 x B+6`) uses bits 9..10 for B, with D = 0 and H = 0 implicitly.
            let w = a + 6;
            let hh = b + 6;
            if r < 2 {
                bail!("reserved ASTC low-precision range R={r}");
            }
            return Ok((w as usize, hh as usize, (r - 2) as usize, false));
        }
        7 => match a {
            0 => (6, 10),
            1 => (10, 6),
            _ => bail!("reserved ASTC block mode 0x{mode:03x}"),
        },
        _ => unreachable!(),
    };
    let range_idx = if h == 0 {
        // R in 2..=7 -> indices 0..=5
        if r < 2 {
            bail!("reserved ASTC low-precision range R={r}");
        }
        (r - 2) as usize
    } else {
        // R in 2..=7 -> indices 6..=11
        if r < 2 {
            bail!("reserved ASTC high-precision range R={r}");
        }
        (r - 2 + 6) as usize
    };
    Ok((gw as usize, gh as usize, range_idx, dual_plane))
}

#[derive(Clone, Copy)]
struct BiseSpec {
    max_val: u32,
    trits: u32,
    quints: u32,
    bits: u32,
}

const BISE_SPECS: &[BiseSpec] = &[
    BiseSpec {
        max_val: 1,
        trits: 0,
        quints: 0,
        bits: 1,
    },
    BiseSpec {
        max_val: 2,
        trits: 1,
        quints: 0,
        bits: 0,
    },
    BiseSpec {
        max_val: 3,
        trits: 0,
        quints: 0,
        bits: 2,
    },
    BiseSpec {
        max_val: 4,
        trits: 0,
        quints: 1,
        bits: 0,
    },
    BiseSpec {
        max_val: 5,
        trits: 1,
        quints: 0,
        bits: 1,
    },
    BiseSpec {
        max_val: 7,
        trits: 0,
        quints: 0,
        bits: 3,
    },
    BiseSpec {
        max_val: 9,
        trits: 0,
        quints: 1,
        bits: 1,
    },
    BiseSpec {
        max_val: 11,
        trits: 1,
        quints: 0,
        bits: 2,
    },
    BiseSpec {
        max_val: 15,
        trits: 0,
        quints: 0,
        bits: 4,
    },
    BiseSpec {
        max_val: 19,
        trits: 0,
        quints: 1,
        bits: 2,
    },
    BiseSpec {
        max_val: 23,
        trits: 1,
        quints: 0,
        bits: 3,
    },
    BiseSpec {
        max_val: 31,
        trits: 0,
        quints: 0,
        bits: 5,
    },
    BiseSpec {
        max_val: 39,
        trits: 0,
        quints: 1,
        bits: 3,
    },
    BiseSpec {
        max_val: 47,
        trits: 1,
        quints: 0,
        bits: 4,
    },
    BiseSpec {
        max_val: 63,
        trits: 0,
        quints: 0,
        bits: 6,
    },
    BiseSpec {
        max_val: 79,
        trits: 0,
        quints: 1,
        bits: 4,
    },
    BiseSpec {
        max_val: 95,
        trits: 1,
        quints: 0,
        bits: 5,
    },
    BiseSpec {
        max_val: 127,
        trits: 0,
        quints: 0,
        bits: 7,
    },
    BiseSpec {
        max_val: 159,
        trits: 0,
        quints: 1,
        bits: 5,
    },
    BiseSpec {
        max_val: 191,
        trits: 1,
        quints: 0,
        bits: 6,
    },
    BiseSpec {
        max_val: 255,
        trits: 0,
        quints: 0,
        bits: 8,
    },
];

fn bise_spec(max_val: u32) -> BiseSpec {
    for &s in BISE_SPECS {
        if s.max_val == max_val {
            return s;
        }
    }
    unreachable!("invalid BISE max_val {max_val}")
}

fn bise_bit_count(count: usize, max_val: u32) -> usize {
    let s = bise_spec(max_val);
    let trit_bits = if s.trits != 0 {
        (count * 8).div_ceil(5)
    } else {
        0
    };
    let quint_bits = if s.quints != 0 {
        (count * 7).div_ceil(3)
    } else {
        0
    };
    count * (s.bits as usize) + trit_bits + quint_bits
}

fn find_color_max_val(count: usize, avail_bits: usize) -> Option<u32> {
    let mut best = None;
    for &s in BISE_SPECS {
        if s.max_val < 5 {
            continue;
        }
        if bise_bit_count(count, s.max_val) <= avail_bits {
            best = Some(s.max_val);
        }
    }
    best
}

fn decode_bise(mut stream: u128, count: usize, max_val: u32, out: &mut [u8]) {
    let s = bise_spec(max_val);
    let b = s.bits;

    let mut read = |n: u32| -> u32 {
        if n == 0 {
            return 0;
        }
        let v = (stream & ((1u128 << n) - 1)) as u32;
        stream >>= n;
        v
    };

    if s.trits != 0 {
        let mut i = 0;
        while i < count {
            let mut m = [0u32; 5];
            m[0] = read(b);
            let t0 = read(2);
            m[1] = read(b);
            let t1 = read(2);
            m[2] = read(b);
            let t2 = read(1);
            m[3] = read(b);
            let t3 = read(2);
            m[4] = read(b);
            let t4 = read(1);
            let t_bits = t0 | (t1 << 2) | (t2 << 4) | (t3 << 5) | (t4 << 7);
            let trits = decode_trit_block(t_bits);
            for k in 0..5 {
                if i + k < count {
                    out[i + k] = ((trits[k] << b) | m[k]) as u8;
                }
            }
            i += 5;
        }
    } else if s.quints != 0 {
        let mut i = 0;
        while i < count {
            let mut m = [0u32; 3];
            m[0] = read(b);
            let q0 = read(3);
            m[1] = read(b);
            let q1 = read(2);
            m[2] = read(b);
            let q2 = read(2);
            let q_bits = q0 | (q1 << 3) | (q2 << 5);
            let quints = decode_quint_block(q_bits);
            for k in 0..3 {
                if i + k < count {
                    out[i + k] = ((quints[k] << b) | m[k]) as u8;
                }
            }
            i += 3;
        }
    } else {
        for slot in out.iter_mut().take(count) {
            *slot = read(b) as u8;
        }
    }
}

/// Khronos ASTC BISE unpacked quint triplets `[q0, q1, q2]` for each 7-bit packed value `0..128`.
#[rustfmt::skip]
const QUINTS_OF_INTEGER: [[u8; 3]; 128] = [
    [0,0,0],[1,0,0],[2,0,0],[3,0,0],[4,0,0],[0,4,0],[4,4,0],[4,4,4],
    [0,1,0],[1,1,0],[2,1,0],[3,1,0],[4,1,0],[1,4,0],[4,4,1],[4,4,4],
    [0,2,0],[1,2,0],[2,2,0],[3,2,0],[4,2,0],[2,4,0],[4,4,2],[4,4,4],
    [0,3,0],[1,3,0],[2,3,0],[3,3,0],[4,3,0],[3,4,0],[4,4,3],[4,4,4],
    [0,0,1],[1,0,1],[2,0,1],[3,0,1],[4,0,1],[0,4,1],[4,0,4],[0,4,4],
    [0,1,1],[1,1,1],[2,1,1],[3,1,1],[4,1,1],[1,4,1],[4,1,4],[1,4,4],
    [0,2,1],[1,2,1],[2,2,1],[3,2,1],[4,2,1],[2,4,1],[4,2,4],[2,4,4],
    [0,3,1],[1,3,1],[2,3,1],[3,3,1],[4,3,1],[3,4,1],[4,3,4],[3,4,4],
    [0,0,2],[1,0,2],[2,0,2],[3,0,2],[4,0,2],[0,4,2],[2,0,4],[3,0,4],
    [0,1,2],[1,1,2],[2,1,2],[3,1,2],[4,1,2],[1,4,2],[2,1,4],[3,1,4],
    [0,2,2],[1,2,2],[2,2,2],[3,2,2],[4,2,2],[2,4,2],[2,2,4],[3,2,4],
    [0,3,2],[1,3,2],[2,3,2],[3,3,2],[4,3,2],[3,4,2],[2,3,4],[3,3,4],
    [0,0,3],[1,0,3],[2,0,3],[3,0,3],[4,0,3],[0,4,3],[0,0,4],[1,0,4],
    [0,1,3],[1,1,3],[2,1,3],[3,1,3],[4,1,3],[1,4,3],[0,1,4],[1,1,4],
    [0,2,3],[1,2,3],[2,2,3],[3,2,3],[4,2,3],[2,4,3],[0,2,4],[1,2,4],
    [0,3,3],[1,3,3],[2,3,3],[3,3,3],[4,3,3],[3,4,3],[0,3,4],[1,3,4],
];

/// Khronos ASTC BISE unpacked trit quintuplets `[t0..t4]` for each 8-bit packed value `0..256`.
#[rustfmt::skip]
const TRITS_OF_INTEGER: [[u8; 5]; 256] = [
    [0,0,0,0,0],[1,0,0,0,0],[2,0,0,0,0],[0,0,2,0,0],[0,1,0,0,0],[1,1,0,0,0],[2,1,0,0,0],[1,0,2,0,0],
    [0,2,0,0,0],[1,2,0,0,0],[2,2,0,0,0],[2,0,2,0,0],[0,2,2,0,0],[1,2,2,0,0],[2,2,2,0,0],[2,0,2,0,0],
    [0,0,1,0,0],[1,0,1,0,0],[2,0,1,0,0],[0,1,2,0,0],[0,1,1,0,0],[1,1,1,0,0],[2,1,1,0,0],[1,1,2,0,0],
    [0,2,1,0,0],[1,2,1,0,0],[2,2,1,0,0],[2,1,2,0,0],[0,0,0,2,2],[1,0,0,2,2],[2,0,0,2,2],[0,0,2,2,2],
    [0,0,0,1,0],[1,0,0,1,0],[2,0,0,1,0],[0,0,2,1,0],[0,1,0,1,0],[1,1,0,1,0],[2,1,0,1,0],[1,0,2,1,0],
    [0,2,0,1,0],[1,2,0,1,0],[2,2,0,1,0],[2,0,2,1,0],[0,2,2,1,0],[1,2,2,1,0],[2,2,2,1,0],[2,0,2,1,0],
    [0,0,1,1,0],[1,0,1,1,0],[2,0,1,1,0],[0,1,2,1,0],[0,1,1,1,0],[1,1,1,1,0],[2,1,1,1,0],[1,1,2,1,0],
    [0,2,1,1,0],[1,2,1,1,0],[2,2,1,1,0],[2,1,2,1,0],[0,1,0,2,2],[1,1,0,2,2],[2,1,0,2,2],[1,0,2,2,2],
    [0,0,0,2,0],[1,0,0,2,0],[2,0,0,2,0],[0,0,2,2,0],[0,1,0,2,0],[1,1,0,2,0],[2,1,0,2,0],[1,0,2,2,0],
    [0,2,0,2,0],[1,2,0,2,0],[2,2,0,2,0],[2,0,2,2,0],[0,2,2,2,0],[1,2,2,2,0],[2,2,2,2,0],[2,0,2,2,0],
    [0,0,1,2,0],[1,0,1,2,0],[2,0,1,2,0],[0,1,2,2,0],[0,1,1,2,0],[1,1,1,2,0],[2,1,1,2,0],[1,1,2,2,0],
    [0,2,1,2,0],[1,2,1,2,0],[2,2,1,2,0],[2,1,2,2,0],[0,2,0,2,2],[1,2,0,2,2],[2,2,0,2,2],[2,0,2,2,2],
    [0,0,0,0,2],[1,0,0,0,2],[2,0,0,0,2],[0,0,2,0,2],[0,1,0,0,2],[1,1,0,0,2],[2,1,0,0,2],[1,0,2,0,2],
    [0,2,0,0,2],[1,2,0,0,2],[2,2,0,0,2],[2,0,2,0,2],[0,2,2,0,2],[1,2,2,0,2],[2,2,2,0,2],[2,0,2,0,2],
    [0,0,1,0,2],[1,0,1,0,2],[2,0,1,0,2],[0,1,2,0,2],[0,1,1,0,2],[1,1,1,0,2],[2,1,1,0,2],[1,1,2,0,2],
    [0,2,1,0,2],[1,2,1,0,2],[2,2,1,0,2],[2,1,2,0,2],[0,2,2,2,2],[1,2,2,2,2],[2,2,2,2,2],[2,0,2,2,2],
    [0,0,0,0,1],[1,0,0,0,1],[2,0,0,0,1],[0,0,2,0,1],[0,1,0,0,1],[1,1,0,0,1],[2,1,0,0,1],[1,0,2,0,1],
    [0,2,0,0,1],[1,2,0,0,1],[2,2,0,0,1],[2,0,2,0,1],[0,2,2,0,1],[1,2,2,0,1],[2,2,2,0,1],[2,0,2,0,1],
    [0,0,1,0,1],[1,0,1,0,1],[2,0,1,0,1],[0,1,2,0,1],[0,1,1,0,1],[1,1,1,0,1],[2,1,1,0,1],[1,1,2,0,1],
    [0,2,1,0,1],[1,2,1,0,1],[2,2,1,0,1],[2,1,2,0,1],[0,0,1,2,2],[1,0,1,2,2],[2,0,1,2,2],[0,1,2,2,2],
    [0,0,0,1,1],[1,0,0,1,1],[2,0,0,1,1],[0,0,2,1,1],[0,1,0,1,1],[1,1,0,1,1],[2,1,0,1,1],[1,0,2,1,1],
    [0,2,0,1,1],[1,2,0,1,1],[2,2,0,1,1],[2,0,2,1,1],[0,2,2,1,1],[1,2,2,1,1],[2,2,2,1,1],[2,0,2,1,1],
    [0,0,1,1,1],[1,0,1,1,1],[2,0,1,1,1],[0,1,2,1,1],[0,1,1,1,1],[1,1,1,1,1],[2,1,1,1,1],[1,1,2,1,1],
    [0,2,1,1,1],[1,2,1,1,1],[2,2,1,1,1],[2,1,2,1,1],[0,1,1,2,2],[1,1,1,2,2],[2,1,1,2,2],[1,1,2,2,2],
    [0,0,0,2,1],[1,0,0,2,1],[2,0,0,2,1],[0,0,2,2,1],[0,1,0,2,1],[1,1,0,2,1],[2,1,0,2,1],[1,0,2,2,1],
    [0,2,0,2,1],[1,2,0,2,1],[2,2,0,2,1],[2,0,2,2,1],[0,2,2,2,1],[1,2,2,2,1],[2,2,2,2,1],[2,0,2,2,1],
    [0,0,1,2,1],[1,0,1,2,1],[2,0,1,2,1],[0,1,2,2,1],[0,1,1,2,1],[1,1,1,2,1],[2,1,1,2,1],[1,1,2,2,1],
    [0,2,1,2,1],[1,2,1,2,1],[2,2,1,2,1],[2,1,2,2,1],[0,2,1,2,2],[1,2,1,2,2],[2,2,1,2,2],[2,1,2,2,2],
    [0,0,0,1,2],[1,0,0,1,2],[2,0,0,1,2],[0,0,2,1,2],[0,1,0,1,2],[1,1,0,1,2],[2,1,0,1,2],[1,0,2,1,2],
    [0,2,0,1,2],[1,2,0,1,2],[2,2,0,1,2],[2,0,2,1,2],[0,2,2,1,2],[1,2,2,1,2],[2,2,2,1,2],[2,0,2,1,2],
    [0,0,1,1,2],[1,0,1,1,2],[2,0,1,1,2],[0,1,2,1,2],[0,1,1,1,2],[1,1,1,1,2],[2,1,1,1,2],[1,1,2,1,2],
    [0,2,1,1,2],[1,2,1,1,2],[2,2,1,1,2],[2,1,2,1,2],[0,2,2,2,2],[1,2,2,2,2],[2,2,2,2,2],[2,1,2,2,2],
];

fn decode_trit_block(t: u32) -> [u32; 5] {
    let row = TRITS_OF_INTEGER[(t & 0xFF) as usize];
    [
        u32::from(row[0]),
        u32::from(row[1]),
        u32::from(row[2]),
        u32::from(row[3]),
        u32::from(row[4]),
    ]
}

fn decode_quint_block(q: u32) -> [u32; 3] {
    let row = QUINTS_OF_INTEGER[(q & 0x7F) as usize];
    [u32::from(row[0]), u32::from(row[1]), u32::from(row[2])]
}

/// Khronos ASTC spec weight unquantization tables (`0..=64`) indexed by encoded BISE symbol.
fn unquantize_weight(v: u8, max_val: u32) -> u8 {
    const Q2: [u8; 2] = [0, 64];
    const Q3: [u8; 3] = [0, 32, 64];
    const Q4: [u8; 4] = [0, 21, 43, 64];
    const Q5: [u8; 5] = [0, 16, 32, 48, 64];
    const Q6: [u8; 6] = [0, 64, 12, 52, 25, 39];
    const Q8: [u8; 8] = [0, 9, 18, 27, 37, 46, 55, 64];
    const Q10: [u8; 10] = [0, 64, 7, 57, 14, 50, 21, 43, 28, 36];
    const Q12: [u8; 12] = [0, 64, 17, 47, 5, 59, 23, 41, 11, 53, 28, 36];
    const Q16: [u8; 16] = [0, 4, 8, 12, 17, 21, 25, 29, 35, 39, 43, 47, 52, 56, 60, 64];
    const Q20: [u8; 20] = [
        0, 64, 16, 48, 3, 61, 19, 45, 6, 58, 23, 41, 9, 55, 26, 38, 13, 51, 29, 35,
    ];
    const Q24: [u8; 24] = [
        0, 64, 8, 56, 16, 48, 24, 40, 2, 62, 11, 53, 19, 45, 27, 37, 5, 59, 13, 51, 22, 42, 30, 34,
    ];
    const Q32: [u8; 32] = [
        0, 2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30, 34, 36, 38, 40, 42, 44, 46, 48,
        50, 52, 54, 56, 58, 60, 62, 64,
    ];
    let table: &[u8] = match max_val {
        1 => &Q2,
        2 => &Q3,
        3 => &Q4,
        4 => &Q5,
        5 => &Q6,
        7 => &Q8,
        9 => &Q10,
        11 => &Q12,
        15 => &Q16,
        19 => &Q20,
        23 => &Q24,
        31 => &Q32,
        _ => unreachable!("invalid ASTC weight max_val {max_val}"),
    };
    table[usize::from(v).min(table.len() - 1)]
}

fn unquantize_color(v: u8, max_val: u32) -> u8 {
    let v = u32::from(v);
    match max_val {
        5 => unquantize_color_trit_quint(v, 5),
        7 => ((v << 5) | (v << 2) | (v >> 1)) as u8,
        15 => ((v << 4) | v) as u8,
        31 => ((v << 3) | (v >> 2)) as u8,
        63 => ((v << 2) | (v >> 4)) as u8,
        127 => ((v << 1) | (v >> 6)) as u8,
        255 => v as u8,
        9 | 11 | 19 | 23 | 39 | 47 | 79 | 95 | 159 | 191 => unquantize_color_trit_quint(v, max_val),
        _ => v as u8,
    }
}

fn unquantize_color_trit_quint(v: u32, max_val: u32) -> u8 {
    let a = if (v & 1) != 0 { 0x1FF } else { 0 };
    let (b, c, d) = match max_val {
        5 => (0, 204, v >> 1),
        9 => (0, 113, v >> 1),
        11 => {
            let b1 = (v >> 1) & 1;
            ((b1 << 8) | (b1 << 4) | (b1 << 2) | (b1 << 1), 93, v >> 2)
        }
        19 => {
            let b1 = (v >> 1) & 1;
            ((b1 << 8) | (b1 << 3) | (b1 << 2), 54, v >> 2)
        }
        23 => {
            let b1 = (v >> 1) & 1;
            let b2 = (v >> 2) & 1;
            (
                (b2 << 8) | (b1 << 7) | (b2 << 3) | (b1 << 2) | (b2 << 1),
                44,
                v >> 3,
            )
        }
        39 => {
            let b1 = (v >> 1) & 1;
            let b2 = (v >> 2) & 1;
            ((b2 << 8) | (b1 << 7) | (b2 << 2) | (b1 << 1), 26, v >> 3)
        }
        47 => {
            let b1 = (v >> 1) & 1;
            let b2 = (v >> 2) & 1;
            let b3 = (v >> 3) & 1;
            (
                (b3 << 8) | (b2 << 7) | (b1 << 6) | (b3 << 2) | (b2 << 1) | b1,
                22,
                v >> 4,
            )
        }
        79 => {
            let b1 = (v >> 1) & 1;
            let b2 = (v >> 2) & 1;
            let b3 = (v >> 3) & 1;
            (
                (b3 << 8) | (b2 << 7) | (b1 << 6) | (b3 << 1) | b2,
                13,
                v >> 4,
            )
        }
        95 => {
            let b1 = (v >> 1) & 1;
            let b2 = (v >> 2) & 1;
            let b3 = (v >> 3) & 1;
            let b4 = (v >> 4) & 1;
            (
                (b4 << 8) | (b3 << 7) | (b2 << 6) | (b1 << 5) | (b4 << 1) | b3,
                11,
                v >> 5,
            )
        }
        159 => {
            let b1 = (v >> 1) & 1;
            let b2 = (v >> 2) & 1;
            let b3 = (v >> 3) & 1;
            let b4 = (v >> 4) & 1;
            (
                (b4 << 8) | (b3 << 7) | (b2 << 6) | (b1 << 5) | b4,
                6,
                v >> 5,
            )
        }
        191 => {
            let b1 = (v >> 1) & 1;
            let b2 = (v >> 2) & 1;
            let b3 = (v >> 3) & 1;
            let b4 = (v >> 4) & 1;
            let b5 = (v >> 5) & 1;
            (
                (b5 << 8) | (b4 << 7) | (b3 << 6) | (b2 << 5) | (b1 << 4) | b5,
                5,
                v >> 6,
            )
        }
        _ => (0, 1, v),
    };
    let t = (d * c + b) ^ a;
    (((a & 0x80) | (t >> 2)) & 0xFF) as u8
}

#[allow(clippy::too_many_arguments)]
fn infill_weights(
    raw: &[u8; 64],
    gw: usize,
    gh: usize,
    bw: usize,
    bh: usize,
    stride: usize,
    plane: usize,
    out: &mut [u8; 144],
) {
    if gw == bw && gh == bh {
        for i in 0..(bw * bh) {
            out[i] = raw[i * stride + plane];
        }
        return;
    }
    let ds = (1024 + bw / 2) / (bw - 1);
    let dt = (1024 + bh / 2) / (bh - 1);
    for y in 0..bh {
        let ct = dt * y;
        let gt = (ct * (gh - 1) + 32) >> 6;
        let jt = gt >> 4;
        let ft = gt & 0xF;
        let jt1 = (jt + 1).min(gh - 1);
        for x in 0..bw {
            let cs = ds * x;
            let gs = (cs * (gw - 1) + 32) >> 6;
            let js = gs >> 4;
            let fs = gs & 0xF;
            let js1 = (js + 1).min(gw - 1);
            let w11 = (fs * ft + 8) >> 4;
            let w10 = ft - w11;
            let w01 = fs - w11;
            let w00 = (16 + w11) - fs - ft;
            let p00 = u32::from(raw[(jt * gw + js) * stride + plane]);
            let p01 = u32::from(raw[(jt * gw + js1) * stride + plane]);
            let p10 = u32::from(raw[(jt1 * gw + js) * stride + plane]);
            let p11 = u32::from(raw[(jt1 * gw + js1) * stride + plane]);
            let val =
                (p00 * w00 as u32 + p01 * w01 as u32 + p10 * w10 as u32 + p11 * w11 as u32 + 8)
                    >> 4;
            out[y * bw + x] = val.min(64) as u8;
        }
    }
}

/// Khronos ASTC partition selection hash (`hash52`).
fn hash52(mut p: u32) -> u32 {
    p ^= p >> 15;
    p = p.wrapping_sub(p << 17);
    p = p.wrapping_add(p << 7);
    p = p.wrapping_add(p << 4);
    p ^= p >> 5;
    p = p.wrapping_add(p << 16);
    p ^= p >> 7;
    p ^= p >> 3;
    p ^= p << 6;
    p ^= p >> 17;
    p
}

fn select_partition(seed: u32, mut x: u32, mut y: u32, parts: u32, small_block: bool) -> usize {
    if small_block {
        x <<= 1;
        y <<= 1;
    }
    let mut s = seed.wrapping_add((parts - 1) * 1024);
    let rnum = hash52(s);
    let mut seed1 = rnum & 0xF;
    let mut seed2 = (rnum >> 4) & 0xF;
    let mut seed3 = (rnum >> 8) & 0xF;
    let mut seed4 = (rnum >> 12) & 0xF;
    let mut seed5 = (rnum >> 16) & 0xF;
    let mut seed6 = (rnum >> 20) & 0xF;
    let mut seed7 = (rnum >> 24) & 0xF;
    let mut seed8 = (rnum >> 28) & 0xF;
    let mut seed9 = (rnum >> 18) & 0xF;
    let mut seed10 = (rnum >> 22) & 0xF;
    let mut seed11 = (rnum >> 26) & 0xF;
    let mut seed12 = ((rnum >> 30) | (rnum << 2)) & 0xF;
    seed1 = seed1 * seed1;
    seed2 = seed2 * seed2;
    seed3 = seed3 * seed3;
    seed4 = seed4 * seed4;
    seed5 = seed5 * seed5;
    seed6 = seed6 * seed6;
    seed7 = seed7 * seed7;
    seed8 = seed8 * seed8;
    seed9 = seed9 * seed9;
    seed10 = seed10 * seed10;
    seed11 = seed11 * seed11;
    seed12 = seed12 * seed12;

    let (sh1, sh2) = if (s & 1) != 0 {
        (
            if (s & 2) != 0 { 4 } else { 5 },
            if parts == 3 { 6 } else { 5 },
        )
    } else {
        (
            if parts == 3 { 6 } else { 5 },
            if (s & 2) != 0 { 4 } else { 5 },
        )
    };
    let sh3 = if (s & 0x10) != 0 { sh1 } else { sh2 };
    seed1 >>= sh1;
    seed2 >>= sh2;
    seed3 >>= sh1;
    seed4 >>= sh2;
    seed5 >>= sh1;
    seed6 >>= sh2;
    seed7 >>= sh1;
    seed8 >>= sh2;
    seed9 >>= sh3;
    seed10 >>= sh3;
    seed11 >>= sh3;
    seed12 >>= sh3;
    let _ = (seed9, seed10, seed11, seed12);
    s = 0;
    let _ = s;
    let a = (seed1 * x + seed2 * y + (rnum >> 14)) & 0x3F;
    let b = (seed3 * x + seed4 * y + (rnum >> 10)) & 0x3F;
    let c = if parts >= 3 {
        (seed5 * x + seed6 * y + (rnum >> 6)) & 0x3F
    } else {
        0
    };
    let d = if parts >= 4 {
        (seed7 * x + seed8 * y + (rnum >> 2)) & 0x3F
    } else {
        0
    };
    if a >= b && a >= c && a >= d {
        0
    } else if b >= c && b >= d {
        1
    } else if c >= d {
        2
    } else {
        3
    }
}

/// Converts a 16-bit ASTC LNS (Logarithmic Number System) value to IEEE-754 binary16.
/// Spec Khronos Data Format Specification Section 23.19 (LNS decoding).
fn lns_to_f16(v: u16) -> u16 {
    let e = (v >> 11) & 0x1F;
    let m = v & 0x07FF;
    let mt = if m < 512 {
        3 * m
    } else if m < 1536 {
        4 * m - 512
    } else {
        5 * m - 2048
    };
    let out = (e << 10) | (mt >> 3);
    if out >= 0x7BFF { 0x7BFF } else { out }
}

fn bit_transfer_signed(a: &mut i32, b: &mut i32) {
    *b >>= 1;
    *b |= *a & 0x80;
    *a >>= 1;
    *a &= 0x3F;
    if (*a & 0x20) != 0 {
        *a -= 0x40;
    }
}

fn blue_contract(r: i32, g: i32, b: i32, a: i32) -> [i32; 4] {
    [(r + b) >> 1, (g + b) >> 1, b, a]
}

fn clamp_u8(v: i32) -> i32 {
    v.clamp(0, 255)
}

fn clamp_lns(v: i32) -> i32 {
    v.clamp(0, 0xFFF)
}

/// Exact Khronos ASTC CEM 7 (`HDR RGB + offset/scale`) decoder.
fn decode_hdr_mode7(v: &[i32]) -> ([i32; 4], [i32; 4]) {
    let (v0, v1, v2, v3) = (v[0], v[1], v[2], v[3]);
    let modeval = ((v0 & 0xC0) >> 6) | (((v1 & 0x80) >> 7) << 2) | (((v2 & 0x80) >> 7) << 3);
    let (majcomp, mode) = if (modeval & 0xC) != 0xC {
        (modeval >> 2, modeval & 3)
    } else if modeval != 0xF {
        (modeval & 3, 4)
    } else {
        (0, 5)
    };
    let mut red = v0 & 0x3F;
    let mut green = v1 & 0x1F;
    let mut blue = v2 & 0x1F;
    let mut scale = v3 & 0x1F;

    let bit0 = (v1 >> 6) & 1;
    let bit1 = (v1 >> 5) & 1;
    let bit2 = (v2 >> 6) & 1;
    let bit3 = (v2 >> 5) & 1;
    let bit4 = (v3 >> 7) & 1;
    let bit5 = (v3 >> 6) & 1;
    let bit6 = (v3 >> 5) & 1;

    let ohcomp = 1 << mode;
    if (ohcomp & 0x30) != 0 {
        green |= bit0 << 6;
    }
    if (ohcomp & 0x3A) != 0 {
        green |= bit1 << 5;
    }
    if (ohcomp & 0x30) != 0 {
        blue |= bit2 << 6;
    }
    if (ohcomp & 0x3A) != 0 {
        blue |= bit3 << 5;
    }
    if (ohcomp & 0x3D) != 0 {
        scale |= bit6 << 5;
    }
    if (ohcomp & 0x2D) != 0 {
        scale |= bit5 << 6;
    }
    if (ohcomp & 0x04) != 0 {
        scale |= bit4 << 7;
    }
    if (ohcomp & 0x3B) != 0 {
        red |= bit4 << 6;
    }
    if (ohcomp & 0x04) != 0 {
        red |= bit3 << 6;
    }
    if (ohcomp & 0x10) != 0 {
        red |= bit5 << 7;
    }
    if (ohcomp & 0x0F) != 0 {
        red |= bit2 << 7;
    }
    if (ohcomp & 0x05) != 0 {
        red |= bit1 << 8;
    }
    if (ohcomp & 0x0A) != 0 {
        red |= bit0 << 8;
    }
    if (ohcomp & 0x05) != 0 {
        red |= bit0 << 9;
    }
    if (ohcomp & 0x02) != 0 {
        red |= bit6 << 9;
    }
    if (ohcomp & 0x01) != 0 {
        red |= bit3 << 10;
    }
    if (ohcomp & 0x02) != 0 {
        red |= bit5 << 10;
    }

    const SHAMTS: [i32; 6] = [1, 1, 2, 3, 4, 5];
    let shamt = SHAMTS[mode as usize];
    red <<= shamt;
    green <<= shamt;
    blue <<= shamt;
    scale <<= shamt;
    if mode != 5 {
        green = red - green;
        blue = red - blue;
    }
    match majcomp {
        1 => std::mem::swap(&mut red, &mut green),
        2 => std::mem::swap(&mut red, &mut blue),
        _ => {}
    }
    let red0 = (red - scale).max(0);
    let green0 = (green - scale).max(0);
    let blue0 = (blue - scale).max(0);
    let red1 = red.max(0);
    let green1 = green.max(0);
    let blue1 = blue.max(0);
    (
        [red0 << 4, green0 << 4, blue0 << 4, 0x7800],
        [red1 << 4, green1 << 4, blue1 << 4, 0x7800],
    )
}

/// Exact Khronos ASTC CEM 11 (`HDR RGB direct`) decoder.
fn decode_hdr_mode11(v: &[i32]) -> ([i32; 4], [i32; 4]) {
    let (v0, v1, v2, v3, v4, v5) = (v[0], v[1], v[2], v[3], v[4], v[5]);
    let modeval = ((v1 & 0x80) >> 7) | (((v2 & 0x80) >> 7) << 1) | (((v3 & 0x80) >> 7) << 2);
    let majcomp = ((v4 & 0x80) >> 7) | (((v5 & 0x80) >> 7) << 1);
    if majcomp == 3 {
        return (
            [v0 << 8, v2 << 8, (v4 & 0x7F) << 9, 0x7800],
            [v1 << 8, v3 << 8, (v5 & 0x7F) << 9, 0x7800],
        );
    }

    let mut a = v0 | ((v1 & 0x40) << 2);
    let mut b0 = v2 & 0x3F;
    let mut b1 = v3 & 0x3F;
    let mut c = v1 & 0x3F;
    let mut d0 = v4 & 0x7F;
    let mut d1 = v5 & 0x7F;

    const DBITS_TAB: [u32; 8] = [7, 6, 7, 6, 5, 6, 5, 6];
    let dbits = DBITS_TAB[modeval as usize];

    let bit0 = (v2 >> 6) & 1;
    let bit1 = (v3 >> 6) & 1;
    let bit2 = (v4 >> 6) & 1;
    let bit3 = (v5 >> 6) & 1;
    let bit4 = (v4 >> 5) & 1;
    let bit5 = (v5 >> 5) & 1;

    let ohmod = 1 << modeval;
    if (ohmod & 0xA4) != 0 {
        a |= bit0 << 9;
    }
    if (ohmod & 0x08) != 0 {
        a |= bit2 << 9;
    }
    if (ohmod & 0x50) != 0 {
        a |= bit4 << 9;
    }
    if (ohmod & 0x50) != 0 {
        a |= bit5 << 10;
    }
    if (ohmod & 0xA0) != 0 {
        a |= bit1 << 10;
    }
    if (ohmod & 0xC0) != 0 {
        a |= bit2 << 11;
    }
    if (ohmod & 0x04) != 0 {
        c |= bit1 << 6;
    }
    if (ohmod & 0xE8) != 0 {
        c |= bit3 << 6;
    }
    if (ohmod & 0x20) != 0 {
        c |= bit2 << 7;
    }
    if (ohmod & 0x5B) != 0 {
        b0 |= bit0 << 6;
        b1 |= bit1 << 6;
    }
    if (ohmod & 0x12) != 0 {
        b0 |= bit2 << 7;
        b1 |= bit3 << 7;
    }
    if (ohmod & 0xAF) != 0 {
        d0 |= bit4 << 5;
        d1 |= bit5 << 5;
    }
    if (ohmod & 0x05) != 0 {
        d0 |= bit2 << 6;
        d1 |= bit3 << 6;
    }

    let sx_shamt = 32 - dbits;
    d0 = (d0 << sx_shamt) >> sx_shamt;
    d1 = (d1 << sx_shamt) >> sx_shamt;

    let val_shamt = (modeval >> 1) ^ 3;
    a <<= val_shamt;
    b0 <<= val_shamt;
    b1 <<= val_shamt;
    c <<= val_shamt;
    d0 <<= val_shamt;
    d1 <<= val_shamt;

    let mut rgb0 = [
        clamp_lns(a - c),
        clamp_lns(a - b0 - c - d0),
        clamp_lns(a - b1 - c - d1),
    ];
    let mut rgb1 = [clamp_lns(a), clamp_lns(a - b0), clamp_lns(a - b1)];
    if majcomp == 1 {
        rgb0.swap(0, 1);
        rgb1.swap(0, 1);
    } else if majcomp == 2 {
        rgb0.swap(0, 2);
        rgb1.swap(0, 2);
    }
    (
        [rgb0[0] << 4, rgb0[1] << 4, rgb0[2] << 4, 0x7800],
        [rgb1[0] << 4, rgb1[1] << 4, rgb1[2] << 4, 0x7800],
    )
}

/// Decodes one partition's `(e0, e1, rgb_is_hdr, alpha_is_hdr)`.
/// For HDR channels, endpoints are 16-bit LNS (`0..=0xFFF0`); for LDR channels, `0..=255`.
fn decode_endpoints(cem: u32, raw: &[u8]) -> ([i32; 4], [i32; 4], bool, bool) {
    let mut v = [0i32; 8];
    for (i, &b) in raw.iter().enumerate().take(8) {
        v[i] = i32::from(b);
    }
    match cem {
        // 0: LDR Luminance direct
        0 => (
            [v[0], v[0], v[0], 255],
            [v[1], v[1], v[1], 255],
            false,
            false,
        ),
        // 1: LDR Luminance base+offset
        1 => {
            let l0 = (v[0] >> 2) | (v[1] & 0xC0);
            let l1 = (l0 + (v[1] & 0x3F)).min(255);
            ([l0, l0, l0, 255], [l1, l1, l1, 255], false, false)
        }
        // 2: HDR Luminance large range
        2 => {
            let (y0, y1) = if v[1] >= v[0] {
                let y0 = v[0] << 4;
                let y1 = v[1] << 4;
                (y0, y1)
            } else {
                let y0 = (v[1] << 4) + 8;
                let y1 = (v[0] << 4) - 8;
                (y0, y1)
            };
            let y0 = clamp_lns(y0) << 4;
            let y1 = clamp_lns(y1) << 4;
            ([y0, y0, y0, 0x7800], [y1, y1, y1, 0x7800], true, true)
        }
        // 3: HDR Luminance small range
        3 => {
            let (y0, d) = if (v[0] & 0x80) != 0 {
                let y0 = ((v[1] & 0xE0) << 4) | ((v[0] & 0x7F) << 2);
                let d = (v[1] & 0x1F) << 2;
                (y0, d)
            } else {
                let y0 = ((v[1] & 0xF0) << 4) | ((v[0] & 0x7F) << 1);
                let d = (v[1] & 0x0F) << 1;
                (y0, d)
            };
            let y1 = (y0 + d).min(0xFFF);
            let y0 = clamp_lns(y0) << 4;
            let y1 = clamp_lns(y1) << 4;
            ([y0, y0, y0, 0x7800], [y1, y1, y1, 0x7800], true, true)
        }
        // 4: LDR Luminance+Alpha direct
        4 => (
            [v[0], v[0], v[0], v[2]],
            [v[1], v[1], v[1], v[3]],
            false,
            false,
        ),
        // 5: LDR Luminance+Alpha base+offset
        5 => {
            let (mut a, mut b, mut c, mut d) = (v[0], v[1], v[2], v[3]);
            bit_transfer_signed(&mut b, &mut a);
            bit_transfer_signed(&mut d, &mut c);
            (
                [clamp_u8(a), clamp_u8(a), clamp_u8(a), clamp_u8(c)],
                [
                    clamp_u8(a + b),
                    clamp_u8(a + b),
                    clamp_u8(a + b),
                    clamp_u8(c + d),
                ],
                false,
                false,
            )
        }
        // 6: LDR RGB base+scale
        6 => (
            [
                (v[0] * v[3]) >> 8,
                (v[1] * v[3]) >> 8,
                (v[2] * v[3]) >> 8,
                255,
            ],
            [v[0], v[1], v[2], 255],
            false,
            false,
        ),
        // 7: HDR RGB base+scale
        7 => {
            let (e0, e1) = decode_hdr_mode7(&v);
            (e0, e1, true, true)
        }
        // 8: LDR RGB direct
        8 => {
            let s0 = v[0] + v[2] + v[4];
            let s1 = v[1] + v[3] + v[5];
            if s1 >= s0 {
                (
                    [v[0], v[2], v[4], 255],
                    [v[1], v[3], v[5], 255],
                    false,
                    false,
                )
            } else {
                (
                    blue_contract(v[1], v[3], v[5], 255),
                    blue_contract(v[0], v[2], v[4], 255),
                    false,
                    false,
                )
            }
        }
        // 9: LDR RGB base+offset
        9 => {
            let (mut v0, mut v1, mut v2, mut v3, mut v4, mut v5) =
                (v[0], v[1], v[2], v[3], v[4], v[5]);
            bit_transfer_signed(&mut v1, &mut v0);
            bit_transfer_signed(&mut v3, &mut v2);
            bit_transfer_signed(&mut v5, &mut v4);
            if v1 + v3 + v5 >= 0 {
                (
                    [clamp_u8(v0), clamp_u8(v2), clamp_u8(v4), 255],
                    [clamp_u8(v0 + v1), clamp_u8(v2 + v3), clamp_u8(v4 + v5), 255],
                    false,
                    false,
                )
            } else {
                let e0 = blue_contract(v0 + v1, v2 + v3, v4 + v5, 255);
                let e1 = blue_contract(v0, v2, v4, 255);
                (
                    [clamp_u8(e0[0]), clamp_u8(e0[1]), clamp_u8(e0[2]), 255],
                    [clamp_u8(e1[0]), clamp_u8(e1[1]), clamp_u8(e1[2]), 255],
                    false,
                    false,
                )
            }
        }
        // 10: LDR RGB base+scale plus two A
        10 => (
            [
                (v[0] * v[3]) >> 8,
                (v[1] * v[3]) >> 8,
                (v[2] * v[3]) >> 8,
                v[4],
            ],
            [v[0], v[1], v[2], v[5]],
            false,
            false,
        ),
        // 11: HDR RGB direct
        11 => {
            let (e0, e1) = decode_hdr_mode11(&v);
            (e0, e1, true, true)
        }
        // 12: LDR RGBA direct
        12 => {
            let s0 = v[0] + v[2] + v[4];
            let s1 = v[1] + v[3] + v[5];
            if s1 >= s0 {
                (
                    [v[0], v[2], v[4], v[6]],
                    [v[1], v[3], v[5], v[7]],
                    false,
                    false,
                )
            } else {
                (
                    blue_contract(v[1], v[3], v[5], v[7]),
                    blue_contract(v[0], v[2], v[4], v[6]),
                    false,
                    false,
                )
            }
        }
        // 13: LDR RGBA base+offset
        13 => {
            let (mut v0, mut v1, mut v2, mut v3, mut v4, mut v5, mut v6, mut v7) =
                (v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7]);
            bit_transfer_signed(&mut v1, &mut v0);
            bit_transfer_signed(&mut v3, &mut v2);
            bit_transfer_signed(&mut v5, &mut v4);
            bit_transfer_signed(&mut v7, &mut v6);
            if v1 + v3 + v5 >= 0 {
                (
                    [clamp_u8(v0), clamp_u8(v2), clamp_u8(v4), clamp_u8(v6)],
                    [
                        clamp_u8(v0 + v1),
                        clamp_u8(v2 + v3),
                        clamp_u8(v4 + v5),
                        clamp_u8(v6 + v7),
                    ],
                    false,
                    false,
                )
            } else {
                let e0 = blue_contract(v0 + v1, v2 + v3, v4 + v5, v6 + v7);
                let e1 = blue_contract(v0, v2, v4, v6);
                (
                    [
                        clamp_u8(e0[0]),
                        clamp_u8(e0[1]),
                        clamp_u8(e0[2]),
                        clamp_u8(e0[3]),
                    ],
                    [
                        clamp_u8(e1[0]),
                        clamp_u8(e1[1]),
                        clamp_u8(e1[2]),
                        clamp_u8(e1[3]),
                    ],
                    false,
                    false,
                )
            }
        }
        // 14: HDR RGB direct + LDR Alpha
        14 => {
            let (mut e0, mut e1) = decode_hdr_mode11(&v);
            e0[3] = v[6];
            e1[3] = v[7];
            (e0, e1, true, false)
        }
        // 15: HDR RGB direct + HDR Alpha
        _ => {
            let (mut e0, mut e1) = decode_hdr_mode11(&v);
            let selector = ((v[6] >> 7) & 1) | ((v[7] >> 6) & 2);
            let mut m6 = v[6] & 0x7F;
            let mut m7 = v[7] & 0x7F;
            let (a0, a1) = if selector == 3 {
                (m6 << 5, m7 << 5)
            } else {
                m6 |= (m7 << (selector + 1)) & 0x780;
                m7 &= 0x3F >> selector;
                m7 ^= 32 >> selector;
                m7 -= 32 >> selector;
                m6 <<= 4 - selector;
                m7 <<= 4 - selector;
                let a1 = (m6 + m7).clamp(0, 0xFFF);
                (m6, a1)
            };
            e0[3] = a0 << 4;
            e1[3] = a1 << 4;
            (e0, e1, true, true)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn f16_round_trips_hdr_values_above_one() {
        for v in [0.0f32, 0.5, 1.0, 1.5, 2.25, 3.5, 16.0, 128.5, 1024.0, -4.5] {
            let h = f32_to_f16(v);
            assert!(
                (f16_to_f32(h) - v).abs() <= 1e-3,
                "round-trip failed for {v}"
            );
        }
    }

    #[test]
    fn astc_hdr_void_extent_preserves_hdr_radiance_and_partial_extent() {
        // Constant HDR void-extent block encoding RGBA = (1.5, 2.25, 3.5, 0.5).
        let block = [
            0xfc, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x00, 0x3e, 0x80, 0x40, 0x00, 0x43,
            0x00, 0x38,
        ];
        let decoded = decode_astc_hdr_to_rgba_f32(&block, 3, 2, 6, 6).unwrap();
        let floats: Vec<f32> = decoded
            .chunks_exact(4)
            .map(|b| f32::from_le_bytes(b.try_into().unwrap()))
            .collect();
        assert_eq!(floats, [1.5, 2.25, 3.5, 0.5].repeat(6));
    }

    #[test]
    fn astc_hdr_rejects_truncated_and_malformed_blocks() {
        assert!(decode_astc_hdr_to_rgba_f32(&[0u8; 8], 4, 4, 4, 4).is_err());
        // Reserved block mode R=0 (all zeros) must return Err, not silent black.
        assert!(decode_astc_hdr_to_rgba_f32(&[0u8; 16], 4, 4, 4, 4).is_err());
        // Invalid void-extent reserved bits (bits 10..12 == 0).
        let mut bad_void = [0u8; 16];
        bad_void[0] = 0xFC;
        bad_void[1] = 0x03;
        assert!(decode_astc_hdr_to_rgba_f32(&bad_void, 4, 4, 4, 4).is_err());
    }
}
