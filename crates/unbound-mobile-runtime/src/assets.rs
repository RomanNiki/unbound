//! Shared mobile path resolution and RGBA8 image helpers (`flip_rows_rgba8`,
//! `dilate_transparent_edges_rgba8`).
//!
//! Binary `.utex` and `.umesh` container encoding/decoding lives exclusively in
//! `crates/unbound-bundle` (`unbound_bundle::utex` and `unbound_bundle::umesh`).

use std::path::{Path, PathBuf};

/// Resolves a packed relative asset path under `<data_dir>/unbound/<rel_path>` with fallback to
/// `<data_dir>/<rel_path>`.
pub fn resolve_unbound_path(data_dir: &Path, rel_path: &str) -> PathBuf {
    let clean = rel_path.trim_start_matches('/');
    let under_unbound = data_dir.join("unbound").join(clean);
    if under_unbound.is_file() {
        under_unbound
    } else {
        data_dir.join(clean)
    }
}

/// Flips RGBA8 pixel rows vertically in place (converting top-down image rows to Unity bottom-up
/// texture coordinates).
pub fn flip_rows_rgba8(data: &mut [u8], width: usize, height: usize) {
    let row_bytes = width * 4;
    if row_bytes == 0 || height < 2 || data.len() < row_bytes * height {
        return;
    }
    for y in 0..(height / 2) {
        let top = y * row_bytes;
        let bot = (height - 1 - y) * row_bytes;
        let (left, right) = data.split_at_mut(bot);
        left[top..top + row_bytes].swap_with_slice(&mut right[..row_bytes]);
    }
}

/// Dilates opaque RGB colors into adjacent `alpha == 0` pixels (2-pass 8-neighbor bleed) for
/// uncompressed straight-alpha sprites so GPU bilinear filtering does not bleed black halos.
pub fn dilate_transparent_edges_rgba8(rgba: &mut [u8], width: u32, height: u32) {
    let w = width as usize;
    let h = height as usize;
    if w == 0 || h == 0 || rgba.len() < w * h * 4 {
        return;
    }
    let mut has_transparent = false;
    let mut has_opaque = false;
    for px in rgba.chunks_exact(4) {
        if px[3] == 0 {
            has_transparent = true;
        } else {
            has_opaque = true;
        }
        if has_transparent && has_opaque {
            break;
        }
    }
    if !has_transparent || !has_opaque {
        return;
    }
    let mut filled = vec![false; w * h];
    for i in 0..(w * h) {
        filled[i] = rgba[i * 4 + 3] != 0;
    }
    let mut next_filled = filled.clone();
    let mut src_rgb = vec![0u8; w * h * 3];
    for _pass in 0..2 {
        for i in 0..(w * h) {
            src_rgb[i * 3] = rgba[i * 4];
            src_rgb[i * 3 + 1] = rgba[i * 4 + 1];
            src_rgb[i * 3 + 2] = rgba[i * 4 + 2];
        }
        let mut changed = false;
        for y in 0..h {
            let y0 = y.saturating_sub(1);
            let y1 = (y + 1).min(h - 1);
            for x in 0..w {
                let idx = y * w + x;
                if filled[idx] {
                    continue;
                }
                let x0 = x.saturating_sub(1);
                let x1 = (x + 1).min(w - 1);
                let (mut sr, mut sg, mut sb, mut count) = (0u32, 0u32, 0u32, 0u32);
                for ny in y0..=y1 {
                    for nx in x0..=x1 {
                        let nidx = ny * w + nx;
                        if filled[nidx] {
                            sr += u32::from(src_rgb[nidx * 3]);
                            sg += u32::from(src_rgb[nidx * 3 + 1]);
                            sb += u32::from(src_rgb[nidx * 3 + 2]);
                            count += 1;
                        }
                    }
                }
                if count > 0 {
                    rgba[idx * 4] = (sr / count) as u8;
                    rgba[idx * 4 + 1] = (sg / count) as u8;
                    rgba[idx * 4 + 2] = (sb / count) as u8;
                    next_filled[idx] = true;
                    changed = true;
                }
            }
        }
        if !changed {
            break;
        }
        filled.copy_from_slice(&next_filled);
    }
}

/// Maps a packed `.utex` pixel format and color space to the `unbound_render::protocol::texture_format`
/// wire code shared by iOS and Android unified renderers.
pub fn utex_to_protocol_format(fmt: unbound_bundle::utex::UtexFormat, srgb: bool) -> i32 {
    use unbound_bundle::utex::UtexFormat as U;
    match (fmt, srgb) {
        (U::Rgba8, true) => 0,   // texture_format::SRGB_RGBA8
        (U::Rgba8, false) => 1,  // texture_format::LINEAR_RGBA8
        (U::Rgba16F, _) => 2,    // texture_format::RGBA_HALF (uploaded as f32x4 -> Rgba16Float)
        (U::R11G11B10F, _) => 2, // texture_format::RGBA_HALF (expanded to f32x4 -> Rgba16Float)
        (U::Rgba32F, _) => 9,    // texture_format::RGBA32_FLOAT
        (U::Etc2Rgb8, true) => 65,
        (U::Etc2Rgb8, false) => 66,
        (U::Etc2Rgba8, true) => 67,
        (U::Etc2Rgba8, false) => 68,
        (U::Astc4x4, true) => 47,
        (U::Astc4x4, false) => 53,
        (U::Astc6x6, true) => 49,
        (U::Astc6x6, false) => 55,
        (U::Astc8x8, true) => 50,
        (U::Astc8x8, false) => 56,
        (U::AstcHdr4x4, _) => 59, // texture_format::ASTC_HDR_FIRST + 0
        (U::AstcHdr6x6, _) => 61, // texture_format::ASTC_HDR_FIRST + 2
        (U::AstcHdr8x8, _) => 62, // texture_format::ASTC_HDR_FIRST + 3
        (U::Bc1, true) => 38,     // texture_format::BC1_COLOR
        (U::Bc1, false) => 39,    // texture_format::BC1_DATA
        (U::Bc3, true) => 40,     // texture_format::BC3_COLOR
        (U::Bc3, false) => 41,    // texture_format::BC3_DATA
        (U::Bc7, true) => 7,      // texture_format::BC7_COLOR
        (U::Bc7, false) => 8,     // texture_format::BC7_DATA
        (U::Bc4, _) => 42,        // texture_format::BC4
        (U::Bc5, _) => 43,        // texture_format::BC5
    }
}

/// Flattens a decoded `.utex` v3 image into `(dimension, layers, mip_count, payload_bytes)` in
/// the exact layout expected by `unbound_render::resources::upload_texture_with_packed`:
///
/// - `Tex2D`, `Cube` (6 distinct faces), and `Tex2DArray`: layer-major, mip-minor.
/// - `Tex3D`: mip-major, depth-slice-minor.
/// - `Rgba16F` and `R11G11B10F` expand to tightly packed `f32` RGBA (`16` bytes/texel) for
///   `texture_format::RGBA_HALF`, preserving unclamped HDR values `> 1.0`.
pub fn pack_utex_for_gpu(utex: &unbound_bundle::utex::UtexImage) -> (i32, i32, i32, Vec<u8>) {
    use unbound_bundle::utex::UtexFormat as U;
    let dimension = utex.dimension.unity_dimension();
    let layers = utex.layer_count.max(1) as i32;
    let mip_count = i32::from(utex.mip_count.max(1));

    let total_bytes: usize = match utex.format {
        U::Rgba16F => utex
            .mips
            .iter()
            .map(|m| m.data.len().saturating_mul(2))
            .sum(),
        U::R11G11B10F => utex
            .mips
            .iter()
            .map(|m| m.data.len().saturating_mul(4))
            .sum(),
        _ => utex.mips.iter().map(|m| m.data.len()).sum(),
    };
    let mut buf = Vec::with_capacity(total_bytes);
    for mip in &utex.mips {
        match utex.format {
            U::Rgba16F => unbound_bundle::utex::extend_rgba16f_as_rgba32f(&mip.data, &mut buf),
            U::R11G11B10F => {
                unbound_bundle::utex::extend_r11g11b10f_as_rgba32f(&mip.data, &mut buf)
            }
            _ => buf.extend_from_slice(&mip.data),
        }
    }
    (dimension, layers, mip_count, buf)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn flip_rows_swaps_top_and_bottom_rows() {
        let mut img = vec![
            1, 2, 3, 4, // row 0
            5, 6, 7, 8, // row 1
        ];
        flip_rows_rgba8(&mut img, 1, 2);
        assert_eq!(img, vec![5, 6, 7, 8, 1, 2, 3, 4]);
    }

    #[test]
    fn dilate_transparent_edges_bleeds_adjacent_opaque_rgb() {
        // 2x1: pixel 0 is opaque red, pixel 1 is transparent black.
        let mut rgba = vec![200, 100, 50, 255, 0, 0, 0, 0];
        dilate_transparent_edges_rgba8(&mut rgba, 2, 1);
        assert_eq!(&rgba[4..8], &[200, 100, 50, 0]);
    }

    #[test]
    fn pack_utex_for_gpu_preserves_six_distinct_cubemap_faces_and_hdr_values() {
        use unbound_bundle::utex::{UtexDimension, UtexFormat, encode_layered, f32_to_f16};
        let mut subs = Vec::new();
        for face in 0u32..6 {
            let val = 1.5 + face as f32 * 3.0;
            let mut m0 = Vec::with_capacity(4 * 4 * 8);
            for _ in 0..16 {
                for c in [val, 0.5, 2.0, 1.0] {
                    m0.extend_from_slice(&f32_to_f16(c).to_le_bytes());
                }
            }
            subs.push((4u32, 4u32, m0));
        }
        let encoded = encode_layered(
            UtexFormat::Rgba16F,
            false,
            UtexDimension::Cube,
            4,
            4,
            6,
            1,
            1,
            1,
            1,
            1,
            &subs,
        )
        .unwrap();
        let decoded = unbound_bundle::utex::decode(&encoded).unwrap();
        let (dim, layers, mips, gpu_bytes) = pack_utex_for_gpu(&decoded);
        assert_eq!((dim, layers, mips), (4, 6, 1));
        assert_eq!(utex_to_protocol_format(decoded.format, decoded.srgb), 2);
        let face_stride = 4 * 4 * 16;
        assert_eq!(gpu_bytes.len(), 6 * face_stride);
        for face in 0..6 {
            let off = face * face_stride;
            let r = f32::from_le_bytes(gpu_bytes[off..off + 4].try_into().unwrap());
            let expected = 1.5 + face as f32 * 3.0;
            assert!(
                (r - expected).abs() < 1e-3,
                "face {face} r={r} != {expected}"
            );
        }
    }
}
