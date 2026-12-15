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

fn decode_with_format(bytes: &[u8], format: ImageFormat) -> Result<Decoded> {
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
        let row_bytes = (width as usize) * 4;
        let h = height as usize;
        for y in 0..(h / 2) {
            let top = y * row_bytes;
            let bot = (h - 1 - y) * row_bytes;
            let (first, second) = rgba.split_at_mut(bot);
            first[top..top + row_bytes].swap_with_slice(&mut second[..row_bytes]);
        }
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
}
