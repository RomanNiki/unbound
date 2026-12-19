//! Pure-Rust Apple `.icns` icon encoder and parser.
//!
//! Encodes modern PNG-based macOS `.icns` containers (`icp4`..`ic14`) on Linux, Windows, and
//! macOS without requiring macOS `iconutil` so cross-OS `.app` bundle builds emit valid
//! `AppIcon.icns` resources.

use anyhow::{Context, Result, anyhow, bail};
use image::{DynamicImage, ImageEncoder, imageops::FilterType};
use std::collections::BTreeMap;
use std::fs;
use std::io::Cursor;
use std::path::Path;

const ICNS_MAGIC: [u8; 4] = *b"icns";
const PNG_SIGNATURE: [u8; 8] = [0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A];

/// Descriptor for a PNG-encoded `.icns` icon representation (OSType FourCC + pixel dimension).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct IcnsIconSpec {
    /// 4-byte ASCII Apple OSType chunk identifier (e.g. `b"ic07"`).
    pub fourcc: [u8; 4],
    /// Square pixel width and height of the PNG payload.
    pub pixels: u32,
}

/// Complete modern macOS `.icns` PNG icon set covering 16..1024 px including `@2x` Retina slots.
pub const STANDARD_ICNS_SPECS: &[IcnsIconSpec] = &[
    IcnsIconSpec {
        fourcc: *b"icp4",
        pixels: 16, // 16x16 @1x
    },
    IcnsIconSpec {
        fourcc: *b"ic11",
        pixels: 32, // 16x16 @2x Retina
    },
    IcnsIconSpec {
        fourcc: *b"icp5",
        pixels: 32, // 32x32 @1x
    },
    IcnsIconSpec {
        fourcc: *b"ic12",
        pixels: 64, // 32x32 @2x Retina
    },
    IcnsIconSpec {
        fourcc: *b"icp6",
        pixels: 64, // 64x64 @1x
    },
    IcnsIconSpec {
        fourcc: *b"ic07",
        pixels: 128, // 128x128 @1x
    },
    IcnsIconSpec {
        fourcc: *b"ic13",
        pixels: 256, // 128x128 @2x Retina
    },
    IcnsIconSpec {
        fourcc: *b"ic08",
        pixels: 256, // 256x256 @1x
    },
    IcnsIconSpec {
        fourcc: *b"ic14",
        pixels: 512, // 256x256 @2x Retina
    },
    IcnsIconSpec {
        fourcc: *b"ic09",
        pixels: 512, // 512x512 @1x
    },
    IcnsIconSpec {
        fourcc: *b"ic10",
        pixels: 1024, // 512x512 @2x Retina
    },
];

/// A single raw chunk inside an `.icns` container.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct IcnsChunk {
    pub fourcc: [u8; 4],
    pub data: Vec<u8>,
}

fn encode_rgba8_png(width: u32, height: u32, rgba: &[u8]) -> Result<Vec<u8>> {
    let expected = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4))
        .ok_or_else(|| anyhow!("icon dimensions {width}x{height} overflow"))?;
    if rgba.len() != expected {
        bail!(
            "RGBA8 buffer length {} does not match {width}x{height} ({expected} bytes)",
            rgba.len()
        );
    }
    let mut out = Vec::new();
    let encoder = image::codecs::png::PngEncoder::new(Cursor::new(&mut out));
    encoder
        .write_image(rgba, width, height, image::ExtendedColorType::Rgba8)
        .context("encoding PNG chunk for .icns")?;
    Ok(out)
}

/// Builds an `.icns` binary container from a [`DynamicImage`] using the given [`IcnsIconSpec`]
/// entries (encoding each distinct pixel dimension once and reusing PNG payloads across matching
/// `@1x` / `@2x` Retina slots).
pub fn build_icns_from_image(image: &DynamicImage, specs: &[IcnsIconSpec]) -> Result<Vec<u8>> {
    if specs.is_empty() {
        bail!("cannot build .icns with zero icon specs");
    }

    let mut png_by_size: BTreeMap<u32, Vec<u8>> = BTreeMap::new();
    for spec in specs {
        if spec.pixels == 0 {
            bail!(
                "invalid .icns pixel size 0 for chunk {:?}",
                std::str::from_utf8(&spec.fourcc)
            );
        }
        if !png_by_size.contains_key(&spec.pixels) {
            let resized = image
                .resize_exact(spec.pixels, spec.pixels, FilterType::Lanczos3)
                .to_rgba8();
            let png = encode_rgba8_png(spec.pixels, spec.pixels, resized.as_raw())?;
            png_by_size.insert(spec.pixels, png);
        }
    }

    let chunks: Vec<IcnsChunk> = specs
        .iter()
        .map(|spec| IcnsChunk {
            fourcc: spec.fourcc,
            data: png_by_size[&spec.pixels].clone(),
        })
        .collect();
    build_icns_from_chunks(&chunks)
}

/// Builds a full modern macOS `.icns` (including `@2x` Retina chunks) from raw RGBA8 pixels.
pub fn build_icns_from_rgba(width: u32, height: u32, rgba: &[u8]) -> Result<Vec<u8>> {
    let buf = image::RgbaImage::from_raw(width, height, rgba.to_vec())
        .ok_or_else(|| anyhow!("invalid RGBA8 image buffer for {width}x{height}"))?;
    build_icns_from_image(&DynamicImage::ImageRgba8(buf), STANDARD_ICNS_SPECS)
}

/// Loads an image file and encodes a full modern macOS `.icns` byte buffer.
pub fn build_icns_from_path(src: &Path) -> Result<Vec<u8>> {
    let img = image::open(src).with_context(|| format!("opening icon image {}", src.display()))?;
    build_icns_from_image(&img, STANDARD_ICNS_SPECS)
}

/// Loads `src` and writes a macOS `.icns` file directly to `dst` (creating parent directories).
pub fn write_icns_from_path(src: &Path, dst: &Path) -> Result<()> {
    let bytes = build_icns_from_path(src)?;
    if let Some(parent) = dst.parent() {
        fs::create_dir_all(parent)?;
    }
    fs::write(dst, bytes).with_context(|| format!("writing {}", dst.display()))?;
    Ok(())
}

/// Serializes raw [`IcnsChunk`] records into an Apple `.icns` container.
pub fn build_icns_from_chunks(chunks: &[IcnsChunk]) -> Result<Vec<u8>> {
    if chunks.is_empty() {
        bail!("cannot build empty .icns container");
    }
    let mut total_size: usize = 8;
    for chunk in chunks {
        if chunk.data.is_empty() {
            bail!(
                "empty payload for .icns chunk {:?}",
                std::str::from_utf8(&chunk.fourcc)
            );
        }
        let chunk_len = 8usize
            .checked_add(chunk.data.len())
            .context(".icns chunk length overflow")?;
        let _ = u32::try_from(chunk_len).context(".icns chunk length exceeds u32")?;
        total_size = total_size
            .checked_add(chunk_len)
            .context(".icns total file length overflow")?;
    }
    let total_u32 = u32::try_from(total_size).context(".icns total length exceeds u32")?;

    let mut out = Vec::with_capacity(total_size);
    out.extend_from_slice(&ICNS_MAGIC);
    out.extend_from_slice(&total_u32.to_be_bytes());
    for chunk in chunks {
        let chunk_len = (8 + chunk.data.len()) as u32;
        out.extend_from_slice(&chunk.fourcc);
        out.extend_from_slice(&chunk_len.to_be_bytes());
        out.extend_from_slice(&chunk.data);
    }
    debug_assert_eq!(out.len(), total_size);
    Ok(out)
}

/// Parses and validates an `.icns` byte buffer, verifying header magic, big-endian total length,
/// and all chunk headers/boundaries.
pub fn parse_icns(bytes: &[u8]) -> Result<Vec<IcnsChunk>> {
    if bytes.len() < 8 {
        bail!(".icns file is truncated ({} bytes)", bytes.len());
    }
    if bytes[0..4] != ICNS_MAGIC {
        bail!("invalid .icns magic header (expected 'icns')");
    }
    let declared_len = u32::from_be_bytes([bytes[4], bytes[5], bytes[6], bytes[7]]) as usize;
    if declared_len != bytes.len() {
        bail!(
            ".icns declared length ({declared_len}) does not match actual byte length ({})",
            bytes.len()
        );
    }
    let mut chunks = Vec::new();
    let mut cursor = 8usize;
    while cursor < bytes.len() {
        if cursor + 8 > bytes.len() {
            bail!(".icns chunk header truncated at offset {cursor}");
        }
        let mut fourcc = [0u8; 4];
        fourcc.copy_from_slice(&bytes[cursor..cursor + 4]);
        let chunk_len = u32::from_be_bytes([
            bytes[cursor + 4],
            bytes[cursor + 5],
            bytes[cursor + 6],
            bytes[cursor + 7],
        ]) as usize;
        if chunk_len < 8 {
            bail!(
                ".icns chunk {:?} has invalid length {chunk_len} (< 8)",
                std::str::from_utf8(&fourcc)
            );
        }
        let end = cursor
            .checked_add(chunk_len)
            .ok_or_else(|| anyhow!(".icns chunk end overflow"))?;
        if end > bytes.len() {
            bail!(
                ".icns chunk {:?} extends beyond EOF ({end} > {})",
                std::str::from_utf8(&fourcc),
                bytes.len()
            );
        }
        chunks.push(IcnsChunk {
            fourcc,
            data: bytes[cursor + 8..end].to_vec(),
        });
        cursor = end;
    }
    Ok(chunks)
}

/// Checks whether a chunk payload begins with the 8-byte PNG signature.
pub fn is_png_payload(bytes: &[u8]) -> bool {
    bytes.len() >= 8 && bytes[..8] == PNG_SIGNATURE
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_image(size: u32) -> DynamicImage {
        let mut img = image::RgbaImage::new(size, size);
        for (x, y, px) in img.enumerate_pixels_mut() {
            *px = image::Rgba([
                ((x * 255) / size.max(1)) as u8,
                ((y * 255) / size.max(1)) as u8,
                96,
                255,
            ]);
        }
        DynamicImage::ImageRgba8(img)
    }

    #[test]
    fn icns_encodes_exact_binary_layout_fourccs_and_valid_pngs() {
        let src = sample_image(256);
        let bytes = build_icns_from_image(&src, STANDARD_ICNS_SPECS).unwrap();

        // Exact 8-byte header check: 'icns' + big-endian total byte length.
        assert_eq!(&bytes[0..4], b"icns");
        let be_len = u32::from_be_bytes([bytes[4], bytes[5], bytes[6], bytes[7]]) as usize;
        assert_eq!(be_len, bytes.len());

        let chunks = parse_icns(&bytes).unwrap();
        assert_eq!(chunks.len(), STANDARD_ICNS_SPECS.len());

        for (chunk, spec) in chunks.iter().zip(STANDARD_ICNS_SPECS.iter()) {
            assert_eq!(chunk.fourcc, spec.fourcc);
            assert!(
                is_png_payload(&chunk.data),
                "chunk {:?} must contain a PNG payload",
                std::str::from_utf8(&chunk.fourcc)
            );
            let decoded = image::load_from_memory(&chunk.data).unwrap();
            assert_eq!(decoded.width(), spec.pixels);
            assert_eq!(decoded.height(), spec.pixels);
        }

        // Retina @2x chunks share exact encoded bytes with their matching @1x pixel dimension.
        let by_fourcc = |cc: &[u8; 4]| &chunks.iter().find(|c| &c.fourcc == cc).unwrap().data;
        assert_eq!(by_fourcc(b"icp5"), by_fourcc(b"ic11")); // 32px
        assert_eq!(by_fourcc(b"icp6"), by_fourcc(b"ic12")); // 64px
        assert_eq!(by_fourcc(b"ic08"), by_fourcc(b"ic13")); // 256px
        assert_eq!(by_fourcc(b"ic09"), by_fourcc(b"ic14")); // 512px
    }

    #[test]
    fn icns_from_rgba_handles_non_square_source() {
        let mut rgba = vec![0u8; 64 * 32 * 4];
        for px in rgba.chunks_exact_mut(4) {
            px.copy_from_slice(&[20, 140, 220, 255]);
        }
        let bytes = build_icns_from_rgba(64, 32, &rgba).unwrap();
        let chunks = parse_icns(&bytes).unwrap();
        assert_eq!(chunks.len(), STANDARD_ICNS_SPECS.len());
    }

    #[test]
    fn icns_parser_rejects_bad_magic_and_truncated_or_mismatched_lengths() {
        assert!(parse_icns(b"nope\x00\x00\x00\x08").is_err());
        assert!(parse_icns(b"icns\x00\x00\x00\x20").is_err());

        // Chunk length < 8
        let mut bad_chunk = Vec::new();
        bad_chunk.extend_from_slice(b"icns");
        bad_chunk.extend_from_slice(&16u32.to_be_bytes());
        bad_chunk.extend_from_slice(b"icp4");
        bad_chunk.extend_from_slice(&4u32.to_be_bytes());
        assert!(parse_icns(&bad_chunk).is_err());
    }
}
