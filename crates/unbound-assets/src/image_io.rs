//! Image bytes in and out at runtime (`ImageConversion.LoadImage`, `EncodeToPNG`, ...): decoding
//! to 8-bit RGBA and encoding RGBA pixels. Rows are bottom first, as textures store them.
use anyhow::{Context, Result, bail};
use image::{DynamicImage, ImageFormat, Rgba32FImage, RgbaImage};
use std::io::Cursor;
use std::path::Path;

/// A decoded image: size, RGBA8 rows bottom first, and whether it came from a JPEG (which Unity
/// loads as RGB24; everything else as a 32-bit format).
pub struct Decoded {
    pub width: u32,
    pub height: u32,
    pub rgba: Vec<u8>,
    pub jpeg: bool,
}

fn flip_rows_rgba8(rgba: &mut [u8], width: u32, height: u32) {
    let row_bytes = (width as usize) * 4;
    let h = height as usize;
    if row_bytes == 0 || h < 2 {
        return;
    }
    for y in 0..(h / 2) {
        let top = y * row_bytes;
        let bot = (h - 1 - y) * row_bytes;
        let (first, second) = rgba.split_at_mut(bot);
        first[top..top + row_bytes].swap_with_slice(&mut second[..row_bytes]);
    }
}

fn decode_with_format(bytes: &[u8], format: ImageFormat) -> Result<Decoded> {
    if format == ImageFormat::Tiff
        && let Some((width, height, mut rgba)) = crate::texture::tiff_samples::decode(bytes)?
    {
        flip_rows_rgba8(&mut rgba, width, height);
        return Ok(Decoded {
            width,
            height,
            rgba,
            jpeg: false,
        });
    }
    let image = image::load_from_memory_with_format(bytes, format).context("decoding the image")?;
    let mut rgba = image.to_rgba8();
    image::imageops::flip_vertical_in_place(&mut rgba);
    Ok(Decoded {
        width: rgba.width(),
        height: rgba.height(),
        rgba: rgba.into_raw(),
        jpeg: format == ImageFormat::Jpeg,
    })
}

pub fn decode(bytes: &[u8]) -> Result<Decoded> {
    let format = image::guess_format(bytes).context("not a known image format")?;
    decode_with_format(bytes, format)
}

/// Decodes image bytes using magic-byte detection first and falling back to the path extension
/// for headerless formats such as TGA (and Photoshop PSD via our own decoder).
pub fn decode_for_path(path: &Path, bytes: &[u8]) -> Result<Decoded> {
    if bytes.starts_with(b"8BPS")
        || path
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("psd"))
    {
        let (width, height, mut rgba) = crate::texture::psd::decode(bytes, false)?;
        // `psd::decode` returns top-down RGBA; flip to bottom-up to match `Decoded`.
        flip_rows_rgba8(&mut rgba, width, height);
        return Ok(Decoded {
            width,
            height,
            rgba,
            jpeg: false,
        });
    }
    let format = image::guess_format(bytes)
        .or_else(|_| ImageFormat::from_path(path))
        .context("not a known image format")?;
    decode_with_format(bytes, format)
}

/// What to encode to.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Encoding {
    Png,
    /// With a quality from 1 to 100.
    Jpg(u8),
    Tga,
    /// 32-bit float channels.
    Exr,
}

/// Encodes RGBA8 pixels (bottom row first).
pub fn encode_rgba8(encoding: Encoding, width: u32, height: u32, rgba: &[u8]) -> Result<Vec<u8>> {
    let mut image = RgbaImage::from_raw(width, height, rgba.to_vec())
        .context("pixel data does not match the size")?;
    image::imageops::flip_vertical_in_place(&mut image);
    let image = DynamicImage::ImageRgba8(image);
    let mut out = Cursor::new(Vec::new());
    match encoding {
        Encoding::Png => image.write_to(&mut out, ImageFormat::Png)?,
        Encoding::Tga => image.write_to(&mut out, ImageFormat::Tga)?,
        Encoding::Jpg(quality) => {
            // JPEG has no alpha: Unity drops it.
            let rgb = image.to_rgb8();
            let encoder =
                image::codecs::jpeg::JpegEncoder::new_with_quality(&mut out, quality.clamp(1, 100));
            rgb.write_with_encoder(encoder)?;
        }
        Encoding::Exr => {
            return encode_rgba_f32(width, height, &image.to_rgba32f().into_raw(), true);
        }
    }
    Ok(out.into_inner())
}

/// Encodes float RGBA pixels as EXR (bottom row first unless `flipped` says they are already top first).
pub fn encode_rgba_f32(width: u32, height: u32, rgba: &[f32], flipped: bool) -> Result<Vec<u8>> {
    let mut image = Rgba32FImage::from_raw(width, height, rgba.to_vec())
        .context("pixel data does not match the size")?;
    if !flipped {
        image::imageops::flip_vertical_in_place(&mut image);
    }
    if width == 0 || height == 0 {
        bail!("an empty image cannot be encoded");
    }
    let mut out = Cursor::new(Vec::new());
    DynamicImage::ImageRgba32F(image).write_to(&mut out, ImageFormat::OpenExr)?;
    Ok(out.into_inner())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn png_round_trips_with_rows_bottom_first() {
        // 1x2: a red bottom row, a blue top row.
        let pixels = [255, 0, 0, 255, 0, 0, 255, 128];
        let png = encode_rgba8(Encoding::Png, 1, 2, &pixels).unwrap();
        let decoded = decode(&png).unwrap();
        assert_eq!((decoded.width, decoded.height, decoded.jpeg), (1, 2, false));
        assert_eq!(decoded.rgba, pixels);
        // The file stores the top row first.
        let file = image::load_from_memory(&png).unwrap().to_rgba8();
        assert_eq!(file.get_pixel(0, 0).0, [0, 0, 255, 128]);
    }

    #[test]
    fn jpegs_are_marked_and_exr_encodes() {
        let pixels = vec![200u8; 4 * 8 * 8];
        let jpg = encode_rgba8(Encoding::Jpg(90), 8, 8, &pixels).unwrap();
        assert!(decode(&jpg).unwrap().jpeg);
        let exr = encode_rgba_f32(2, 2, &[0.5; 16], false).unwrap();
        assert!(exr.starts_with(&[0x76, 0x2f, 0x31, 0x01]));
    }

    #[test]
    fn decode_for_path_decodes_headerless_tga_using_extension_fallback() {
        // 1x2: red bottom row, green top row.
        let pixels = [255, 0, 0, 255, 0, 255, 0, 200];
        let tga = encode_rgba8(Encoding::Tga, 1, 2, &pixels).unwrap();
        // Control: magic-byte-only `decode` cannot guess headerless TGA.
        assert!(decode(&tga).is_err());
        let decoded = decode_for_path(Path::new("Assets/Textures/albedo.TGA"), &tga).unwrap();
        assert_eq!((decoded.width, decoded.height, decoded.jpeg), (1, 2, false));
        assert_eq!(decoded.rgba, pixels);
    }

    #[test]
    fn decode_for_path_decodes_psd_bottom_up() {
        // Minimal 1x2 8-bit RGB uncompressed PSD: top row = blue (0,0,255), bottom row = red (255,0,0).
        let mut psd = Vec::new();
        psd.extend_from_slice(b"8BPS");
        psd.extend_from_slice(&1u16.to_be_bytes()); // version 1
        psd.extend_from_slice(&[0u8; 6]); // reserved
        psd.extend_from_slice(&3u16.to_be_bytes()); // 3 channels (RGB)
        psd.extend_from_slice(&2u32.to_be_bytes()); // height = 2
        psd.extend_from_slice(&1u32.to_be_bytes()); // width = 1
        psd.extend_from_slice(&8u16.to_be_bytes()); // 8-bit depth
        psd.extend_from_slice(&3u16.to_be_bytes()); // RGB mode
        psd.extend_from_slice(&0u32.to_be_bytes()); // color mode data len
        psd.extend_from_slice(&0u32.to_be_bytes()); // image resources len
        psd.extend_from_slice(&0u32.to_be_bytes()); // layer/mask len
        psd.extend_from_slice(&0u16.to_be_bytes()); // compression = raw
        // Planar channels (top row then bottom row): R=[0,255], G=[0,0], B=[255,0]
        psd.extend_from_slice(&[0, 255, 0, 0, 255, 0]);

        let decoded = decode_for_path(Path::new("Assets/Textures/sample.psd"), &psd).unwrap();
        assert_eq!((decoded.width, decoded.height, decoded.jpeg), (1, 2, false));
        // Bottom row (red) first, top row (blue) second.
        assert_eq!(decoded.rgba, [255, 0, 0, 255, 0, 0, 255, 255]);
    }

    fn build_uncompressed_tiff(
        width: u16,
        height: u16,
        samples: u16,
        extra_sample: Option<u16>,
        strip: &[u8],
    ) -> Vec<u8> {
        let mut out = b"II*\0".to_vec();
        out.extend_from_slice(&[0; 4]);
        let strip_off = out.len() as u32;
        out.extend_from_slice(strip);
        if out.len() & 1 != 0 {
            out.push(0);
        }
        let mut tags: Vec<(u16, u16, Vec<u32>)> = vec![
            (256, 3, vec![u32::from(width)]),
            (257, 3, vec![u32::from(height)]),
            (258, 3, vec![8; usize::from(samples)]),
            (259, 3, vec![1]), // uncompressed
            (262, 3, vec![2]), // RGB
            (273, 4, vec![strip_off]),
            (277, 3, vec![u32::from(samples)]),
            (278, 3, vec![u32::from(height)]),
            (279, 4, vec![strip.len() as u32]),
            (284, 3, vec![1]), // chunky
        ];
        if let Some(extra) = extra_sample {
            tags.push((338, 3, vec![u32::from(extra)]));
        }
        tags.sort_by_key(|t| t.0);
        let ifd = out.len() as u32;
        let blob_base = ifd as usize + 2 + 12 * tags.len() + 4;
        let mut blobs = Vec::new();
        out.extend_from_slice(&(tags.len() as u16).to_le_bytes());
        for (tag, kind, values) in &tags {
            let packed: Vec<u8> = values
                .iter()
                .flat_map(|&v| {
                    if *kind == 3 {
                        (v as u16).to_le_bytes().to_vec()
                    } else {
                        v.to_le_bytes().to_vec()
                    }
                })
                .collect();
            out.extend_from_slice(&tag.to_le_bytes());
            out.extend_from_slice(&kind.to_le_bytes());
            out.extend_from_slice(&(values.len() as u32).to_le_bytes());
            if packed.len() <= 4 {
                let mut inline = packed;
                inline.resize(4, 0);
                out.extend_from_slice(&inline);
            } else {
                out.extend_from_slice(&((blob_base + blobs.len()) as u32).to_le_bytes());
                blobs.extend_from_slice(&packed);
            }
        }
        out.extend_from_slice(&[0; 4]);
        out.extend_from_slice(&blobs);
        out[4..8].copy_from_slice(&ifd.to_le_bytes());
        out
    }

    #[test]
    fn decode_handles_tiff_with_unspecified_extra_sample_without_shearing() {
        // 2x2 RGBA TIFF with ExtraSamples=0 (unspecified, as Photoshop writes RGBA TIFFs):
        // top row = (10,20,30,40), (50,60,70,80); bottom row = (90,100,110,120), (130,140,150,160).
        let top_down = [
            10, 20, 30, 40, 50, 60, 70, 80, // top row
            90, 100, 110, 120, 130, 140, 150, 160, // bottom row
        ];
        let tiff = build_uncompressed_tiff(2, 2, 4, Some(0), &top_down);
        let expected_bottom_up = [
            90, 100, 110, 120, 130, 140, 150, 160, // bottom row first
            10, 20, 30, 40, 50, 60, 70, 80, // top row second
        ];

        for decoded in [
            decode(&tiff).unwrap(),
            decode_for_path(Path::new("Assets/Textures/road.tif"), &tiff).unwrap(),
        ] {
            assert_eq!((decoded.width, decoded.height, decoded.jpeg), (2, 2, false));
            assert_eq!(decoded.rgba, expected_bottom_up);
        }

        // Control: plain 3-channel RGB TIFF falls back to the image crate cleanly.
        let rgb_top_down = [
            10, 20, 30, 50, 60, 70, // top row
            90, 100, 110, 130, 140, 150, // bottom row
        ];
        let plain_tiff = build_uncompressed_tiff(2, 2, 3, None, &rgb_top_down);
        let plain = decode_for_path(Path::new("Assets/Textures/plain.tif"), &plain_tiff).unwrap();
        assert_eq!((plain.width, plain.height, plain.jpeg), (2, 2, false));
        assert_eq!(
            plain.rgba,
            [
                90, 100, 110, 255, 130, 140, 150, 255, // bottom row
                10, 20, 30, 255, 50, 60, 70, 255, // top row
            ]
        );
    }
}
