//! Shared mobile JSON RPC and binary FFI helpers used by both `unbound-android` and
//! `unbound-ios`.

use anyhow::{Context, Result, bail};
use serde::Deserialize;
use serde_json::{Value, json};
use std::borrow::Cow;
use std::sync::atomic::{AtomicI32, Ordering};
use std::sync::{Mutex, OnceLock};

static CLIPBOARD: OnceLock<Mutex<String>> = OnceLock::new();
static VSYNC_COUNT: AtomicI32 = AtomicI32::new(1);

fn clipboard_slot() -> &'static Mutex<String> {
    CLIPBOARD.get_or_init(|| Mutex::new(String::new()))
}

/// Returns the current mobile clipboard text as `{"text":"..."}` matching desktop `clipboard-get`.
pub fn clipboard_get() -> String {
    let text = clipboard_slot()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .clone();
    json!({ "text": text }).to_string()
}

/// Updates the mobile clipboard text from `{"text":"..."}` and returns `"{}"`.
pub fn clipboard_set(request: &str) -> Result<String> {
    #[derive(Deserialize)]
    struct Req {
        #[serde(default)]
        text: String,
    }
    let req: Req = serde_json::from_str(request).context("invalid clipboard-set request")?;
    *clipboard_slot().lock().unwrap_or_else(|e| e.into_inner()) = req.text;
    Ok("{}".to_string())
}

/// Stores the requested vSync count (`{"count": N}` or integer JSON) and returns `"{}"`.
pub fn vsync_set(request: &str) -> Result<String> {
    let val: Value = serde_json::from_str(request).unwrap_or(Value::Null);
    if let Some(count) = val
        .as_i64()
        .or_else(|| val.get("count").and_then(Value::as_i64))
        .or_else(|| val.get("vSyncCount").and_then(Value::as_i64))
    {
        VSYNC_COUNT.store(count.clamp(0, 4) as i32, Ordering::Relaxed);
    }
    Ok("{}".to_string())
}

/// Returns the most recently configured vSync count (`0..=4`).
pub fn vsync_count() -> i32 {
    VSYNC_COUNT.load(Ordering::Relaxed)
}

/// Emits desktop-compatible `memory-stats` JSON combining shared audio clip usage with
/// platform-reported texture and cached model counts.
pub fn memory_stats_json(
    sprite_textures: usize,
    cached_prefabs: usize,
    cached_prefab_bytes: usize,
    cached_models: usize,
    cached_model_bytes: usize,
) -> String {
    let (audio_clips, audio_bytes) = crate::audio::engine().clip_memory();
    json!({
        "audioClips": audio_clips,
        "audioBytes": audio_bytes,
        "spriteTextures": sprite_textures,
        "cachedPrefabs": cached_prefabs,
        "cachedPrefabBytes": cached_prefab_bytes,
        "cachedModels": cached_models,
        "cachedModelBytes": cached_model_bytes,
    })
    .to_string()
}

/// Dispatches platform-neutral mobile player RPCs that behave identically on Android and iOS.
/// Returns `None` if `method` belongs to platform-specific asset/render/bundle/font/audio dispatch
/// or is unknown (callers MUST reject unknown methods with an error rather than returning `"{}"`).
pub fn handle_common_mobile_call(method: &str, request: &str) -> Option<Result<String>> {
    match method {
        "clipboard-get" => Some(Ok(clipboard_get())),
        "clipboard-set" => Some(clipboard_set(request)),
        "vsync" => Some(vsync_set(request)),
        "cursor" | "keyboard-configuration" | "realtime-gi-release" => Some(Ok("{}".to_string())),
        "gamepads-poll"
        | "shader-messages"
        | "compute-messages"
        | "sprite-atlases-index"
        | "audio-mic-devices"
        | "audio-spatializer-names"
        | "audio-mixer-effect-names" => Some(Ok("[]".to_string())),
        "audio-spatializer-name" => Some(Ok("\"\"".to_string())),
        "sprite-atlases-ensure" | "sprite-atlases-pack" => Some(Ok("{}".to_string())),
        "model-messages" => Some(Ok(r#"{"errors":[],"warnings":[]}"#.to_string())),
        "realtime-gi-load" => Some(Ok("null".to_string())),
        "baked-gi-default-reflection" => Some(default_reflection_json(request)),
        _ => None,
    }
}

/// Dispatches platform-neutral mobile binary RPCs (`Native.CallBinary`) shared by Android and iOS.
/// Returns `None` if `method` belongs to platform-specific dispatch or is unknown.
pub fn handle_common_mobile_call_binary(
    method: &str,
    request: &str,
    blob: &[u8],
) -> Option<Result<(String, Vec<u8>)>> {
    match method {
        "baked-gi-default-reflection" => Some(default_reflection_binary(request, blob)),
        _ => None,
    }
}

#[derive(Deserialize)]
#[serde(untagged)]
enum MobileBlobField {
    Base64(String),
    Slice { offset: usize, len: usize },
}

impl MobileBlobField {
    fn resolve<'a>(&self, blob: &'a [u8]) -> Result<Cow<'a, [u8]>> {
        match self {
            Self::Base64(encoded) => Ok(Cow::Owned(crate::bundles::decode_base64(encoded)?)),
            Self::Slice { offset, len } => {
                let end = offset
                    .checked_add(*len)
                    .ok_or_else(|| anyhow::anyhow!("default reflection blob slice overflow"))?;
                if end > blob.len() {
                    bail!(
                        "default reflection blob slice {offset}..{end} exceeds blob length {}",
                        blob.len()
                    );
                }
                Ok(Cow::Borrowed(&blob[*offset..end]))
            }
        }
    }
}

#[derive(Deserialize)]
struct DefaultReflectionReq {
    size: u32,
    faces: MobileBlobField,
    #[serde(default)]
    gamma: bool,
}

fn convolve_default_reflection_req(request: &str, blob: &[u8]) -> Result<(u32, usize, Vec<u8>)> {
    let req: DefaultReflectionReq =
        serde_json::from_str(request).context("invalid baked-gi-default-reflection request")?;
    let raw = req.faces.resolve(blob)?;
    if raw.len() % 4 != 0 {
        bail!("default reflection faces have {} bytes", raw.len());
    }
    let floats: Vec<f32> = raw
        .chunks_exact(4)
        .map(|b| f32::from_le_bytes([b[0], b[1], b[2], b[3]]))
        .collect();
    let (levels, bytes) = unbound_bundle::specular::convolve_default_reflection_rgba16f(
        req.size, &floats, req.gamma,
    )?;
    Ok((req.size, levels, bytes))
}

/// Shared JSON RPC handler for `"baked-gi-default-reflection"` on Android and iOS.
pub fn default_reflection_json(request: &str) -> Result<String> {
    let (size, levels, bytes) = convolve_default_reflection_req(request, &[])?;
    Ok(json!({
        "size": size,
        "levels": levels,
        "texels": crate::bundles::base64_encode(&bytes),
    })
    .to_string())
}

/// Shared binary RPC handler for `"baked-gi-default-reflection"` on Android and iOS.
pub fn default_reflection_binary(request: &str, blob: &[u8]) -> Result<(String, Vec<u8>)> {
    let (size, levels, bytes) = convolve_default_reflection_req(request, blob)?;
    let len = bytes.len();
    let reply = json!({
        "size": size,
        "levels": levels,
        "texels": { "offset": 0, "len": len },
    })
    .to_string();
    Ok((reply, bytes))
}

/// Decodes one compressed Unity texture level via direct binary FFI (`NativeApi.TextureDecodeBlocks`).
///
/// `flags`:
/// - `0`: RGBA8 (`width * height * 4` bytes)
/// - `1`: HDR RGBA32F (`width * height * 16` bytes, BC6H and ASTC HDR)
/// - `2`: unsigned EAC16 normalized RGBA32F (`width * height * 16` bytes)
pub fn decode_blocks_binary(
    format: i32,
    width: u32,
    height: u32,
    flags: u32,
    blocks: &[u8],
    measured_eac16: bool,
) -> Result<Vec<u8>> {
    if blocks.is_empty() || width == 0 || height == 0 {
        bail!("invalid block texture decode arguments ({width}x{height})");
    }
    match flags {
        0 => unbound_bundle::bundle::decode_unity_blocks_to_rgba8(
            format,
            blocks,
            width as usize,
            height as usize,
        )
        .ok_or_else(|| anyhow::anyhow!("failed decoding block format {format} ({width}x{height})")),
        1 => unbound_bundle::bundle::decode_unity_blocks_to_rgba_f32(
            format,
            blocks,
            width as usize,
            height as usize,
        ),
        2 => unbound_bundle::bundle::decode_eac_norm_rgba_f32(
            format,
            blocks,
            width as usize,
            height as usize,
            measured_eac16,
        )
        .ok_or_else(|| {
            anyhow::anyhow!("failed decoding eac16 block format {format} ({width}x{height})")
        }),
        _ => bail!(
            "unsupported mobile block texture decode flags 0x{flags:x} for format {format} ({width}x{height})"
        ),
    }
}

/// Shared JSON RPC handler for `"texture-decode-blocks"` on Android and iOS.
pub fn decode_blocks_json(request: &str, measured_eac16: bool) -> Result<String> {
    #[derive(Deserialize)]
    struct DecodeBlocksReq {
        format: i32,
        width: u32,
        height: u32,
        data: String,
        #[serde(default)]
        floats: bool,
        #[serde(default)]
        eac16: bool,
    }
    let req: DecodeBlocksReq =
        serde_json::from_str(request).context("invalid texture-decode-blocks request")?;
    let blocks = crate::bundles::decode_base64(&req.data)?;
    let flags = if req.floats {
        1
    } else if req.eac16 {
        2
    } else {
        0
    };
    let rgba = decode_blocks_binary(
        req.format,
        req.width,
        req.height,
        flags,
        &blocks,
        measured_eac16,
    )?;
    Ok(json!({
        "rgba": crate::bundles::base64_encode(&rgba),
    })
    .to_string())
}

/// Returns `(block_width, block_height, block_bytes)` for a supported Unity `TextureFormat`.
pub fn unity_block_geometry(format: i32) -> Option<(usize, usize, usize)> {
    match format {
        10 | 26 | 34 | 41 | 45 | 46 => Some((4, 4, 8)),
        12 | 24 | 25 | 27 | 43 | 47 | 48 | 54 | 66 => Some((4, 4, 16)),
        49 | 55 | 67 => Some((5, 5, 16)),
        50 | 56 | 68 => Some((6, 6, 16)),
        51 | 57 | 69 => Some((8, 8, 16)),
        52 | 58 | 70 => Some((10, 10, 16)),
        53 | 59 | 71 => Some((12, 12, 16)),
        _ => None,
    }
}

/// Pure-Rust single-block texel decoder for `NativeApi.DecodeBlockTexel` on mobile.
/// Accepts BC, ETC, unsigned EAC, ASTC LDR, and ASTC HDR / BC6H blocks.
pub fn decode_block_texel(format: i32, block: &[u8], index: usize) -> Option<[f32; 4]> {
    let (bw, bh, block_bytes) = unity_block_geometry(format)?;
    if block.len() < block_bytes || index >= bw * bh {
        return None;
    }
    let block = &block[..block_bytes];
    if matches!(format, 24 | 66..=71) {
        let bytes =
            unbound_bundle::bundle::decode_unity_blocks_to_rgba_f32(format, block, bw, bh).ok()?;
        let base = index * 16;
        let px = bytes.get(base..base + 16)?;
        return Some([
            f32::from_le_bytes(px[0..4].try_into().ok()?),
            f32::from_le_bytes(px[4..8].try_into().ok()?),
            f32::from_le_bytes(px[8..12].try_into().ok()?),
            f32::from_le_bytes(px[12..16].try_into().ok()?),
        ]);
    }
    if matches!(format, 41 | 43) {
        let bytes = unbound_bundle::bundle::decode_eac_norm_rgba_f32(format, block, bw, bh, true)?;
        let base = index * 16;
        let px = bytes.get(base..base + 16)?;
        return Some([
            f32::from_le_bytes(px[0..4].try_into().ok()?),
            f32::from_le_bytes(px[4..8].try_into().ok()?),
            f32::from_le_bytes(px[8..12].try_into().ok()?),
            f32::from_le_bytes(px[12..16].try_into().ok()?),
        ]);
    }
    let bytes = unbound_bundle::bundle::decode_unity_blocks_to_rgba8(format, block, bw, bh)?;
    let base = index * 4;
    let px = bytes.get(base..base + 4)?;
    Some([
        f32::from(px[0]) / 255.0,
        f32::from(px[1]) / 255.0,
        f32::from(px[2]) / 255.0,
        f32::from(px[3]) / 255.0,
    ])
}

/// Pure-Rust mobile image encoder for `NativeApi.ImageEncode`.
///
/// `encoding`: `0` PNG, `1` JPG, `2` uncompressed 32-bit TGA (`pixels` are Unity bottom-up RGBA8
/// or float RGBA32F). Unsupported mobile encodings (`3` EXR) log a warning and return `None`.
pub fn image_encode(
    encoding: i32,
    quality: i32,
    pixels: &[u8],
    width: u32,
    height: u32,
    is_float: bool,
) -> Option<Vec<u8>> {
    let pixel_count = (width as usize).checked_mul(height as usize)?;
    if pixel_count == 0 {
        return None;
    }
    let rgba8_owned: Vec<u8>;
    let rgba8: &[u8] = if is_float {
        let expected = pixel_count.checked_mul(16)?;
        if pixels.len() < expected {
            return None;
        }
        rgba8_owned = pixels[..expected]
            .chunks_exact(4)
            .map(|c| {
                let v = f32::from_le_bytes(c.try_into().unwrap());
                (v.clamp(0.0, 1.0) * 255.0 + 0.5) as u8
            })
            .collect();
        &rgba8_owned
    } else {
        let expected = pixel_count.checked_mul(4)?;
        if pixels.len() < expected {
            return None;
        }
        &pixels[..expected]
    };

    match encoding {
        0 => {
            // PNG expects top-row-first; Unity supplies bottom-row-first.
            let stride = (width as usize) * 4;
            let mut top_down = Vec::with_capacity(rgba8.len());
            for row in (0..height as usize).rev() {
                top_down.extend_from_slice(&rgba8[row * stride..(row + 1) * stride]);
            }
            let mut out = Vec::new();
            {
                let mut encoder = png::Encoder::new(&mut out, width, height);
                encoder.set_color(png::ColorType::Rgba);
                encoder.set_depth(png::BitDepth::Eight);
                let mut writer = encoder.write_header().ok()?;
                writer.write_image_data(&top_down).ok()?;
            }
            Some(out)
        }
        1 => {
            // JPEG expects top-row-first RGB8; Unity supplies bottom-row-first RGBA8.
            let stride = (width as usize) * 4;
            let mut rgb = Vec::with_capacity(pixel_count.checked_mul(3)?);
            for row in (0..height as usize).rev() {
                for px in rgba8[row * stride..(row + 1) * stride].chunks_exact(4) {
                    rgb.extend_from_slice(&px[..3]);
                }
            }
            let mut out = Vec::new();
            let mut encoder = image::codecs::jpeg::JpegEncoder::new_with_quality(
                &mut out,
                quality.clamp(1, 100) as u8,
            );
            encoder
                .encode(&rgb, width, height, image::ExtendedColorType::Rgb8)
                .ok()?;
            Some(out)
        }
        2 => {
            // Uncompressed 32-bit BGRA TGA (origin bottom-left = matches Unity row order directly).
            if width > u16::MAX as u32 || height > u16::MAX as u32 {
                return None;
            }
            let mut out = Vec::with_capacity(18 + rgba8.len());
            let mut header = [0u8; 18];
            header[2] = 2; // uncompressed true-color
            header[12..14].copy_from_slice(&(width as u16).to_le_bytes());
            header[14..16].copy_from_slice(&(height as u16).to_le_bytes());
            header[16] = 32; // 32 bpp BGRA
            header[17] = 8; // 8 alpha bits, bottom-left origin
            out.extend_from_slice(&header);
            for px in rgba8.chunks_exact(4) {
                out.extend_from_slice(&[px[2], px[1], px[0], px[3]]);
            }
            Some(out)
        }
        other => {
            tracing::warn!("mobile image_encode: encoding {other} is not supported on mobile");
            None
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn clipboard_vsync_and_memory_stats_round_trip() {
        clipboard_set(r#"{"text":"hello mobile"}"#).unwrap();
        let got: Value = serde_json::from_str(&clipboard_get()).unwrap();
        assert_eq!(got["text"], "hello mobile");

        vsync_set(r#"{"count":2}"#).unwrap();
        assert_eq!(vsync_count(), 2);
        vsync_set("0").unwrap();
        assert_eq!(vsync_count(), 0);

        let stats: Value = serde_json::from_str(&memory_stats_json(7, 3, 4096, 2, 8192)).unwrap();
        assert_eq!(stats["spriteTextures"], 7);
        assert_eq!(stats["cachedPrefabs"], 3);
        assert_eq!(stats["cachedPrefabBytes"], 4096);
        assert_eq!(stats["cachedModels"], 2);
        assert_eq!(stats["cachedModelBytes"], 8192);
        assert!(stats["audioClips"].is_u64());
        assert!(stats["audioBytes"].is_u64());
    }

    #[test]
    fn common_mobile_rpc_handles_known_methods_and_rejects_unknown() {
        assert!(handle_common_mobile_call("clipboard-get", "{}").is_some());
        assert_eq!(
            handle_common_mobile_call("gamepads-poll", "{}")
                .unwrap()
                .unwrap(),
            "[]"
        );
        assert_eq!(
            handle_common_mobile_call("shader-messages", "{}")
                .unwrap()
                .unwrap(),
            "[]"
        );
        assert_eq!(
            handle_common_mobile_call("compute-messages", "{}")
                .unwrap()
                .unwrap(),
            "[]"
        );
        let mm: Value = serde_json::from_str(
            &handle_common_mobile_call("model-messages", "{}")
                .unwrap()
                .unwrap(),
        )
        .unwrap();
        assert_eq!(mm["errors"], json!([]));
        assert_eq!(mm["warnings"], json!([]));
        assert!(handle_common_mobile_call("totally-unknown-rpc", "{}").is_none());
    }

    #[test]
    fn decode_block_texel_and_binary_decode_handle_astc_hdr_and_ldr() {
        // ASTC 4x4 HDR void-extent encoding constant RGBA=(4.0, 2.0, 0.5, 1.0).
        let mut block = [0u8; 16];
        block[0] = 0xFC;
        block[1] = 0xFF;
        block[2..8].fill(0xFF);
        let vals = [4.0f32, 2.0, 0.5, 1.0];
        for (i, v) in vals.iter().enumerate() {
            block[8 + i * 2..10 + i * 2]
                .copy_from_slice(&unbound_bundle::utex::f32_to_f16(*v).to_le_bytes());
        }
        let px = decode_block_texel(66, &block, 5).expect("ASTC 4x4 HDR texel");
        assert!((px[0] - 4.0).abs() < 1e-3);
        assert!((px[1] - 2.0).abs() < 1e-3);
        assert!((px[2] - 0.5).abs() < 1e-3);
        assert!((px[3] - 1.0).abs() < 1e-3);

        // Out-of-range texel index must fail cleanly.
        assert!(decode_block_texel(66, &block, 16).is_none());

        // Binary flags == 1 decodes float HDR bytes.
        let hdr_bytes = decode_blocks_binary(66, 4, 4, 1, &block, true).unwrap();
        assert_eq!(hdr_bytes.len(), 4 * 4 * 16);
        assert!((f32::from_le_bytes(hdr_bytes[0..4].try_into().unwrap()) - 4.0).abs() < 1e-3);
    }

    #[test]
    fn image_encode_produces_valid_png_and_tga() {
        // 2x2 RGBA8 (bottom row red, top row blue)
        let pixels: Vec<u8> = vec![
            255, 0, 0, 255, 255, 0, 0, 255, // bottom row
            0, 0, 255, 255, 0, 0, 255, 255, // top row
        ];
        let png_bytes = image_encode(0, 75, &pixels, 2, 2, false).expect("PNG encode");
        assert_eq!(&png_bytes[..8], b"\x89PNG\r\n\x1a\n");
        let decoder = png::Decoder::new(std::io::Cursor::new(&png_bytes));
        let mut reader = decoder.read_info().unwrap();
        let mut decoded = vec![0u8; reader.output_buffer_size().unwrap()];
        let info = reader.next_frame(&mut decoded).unwrap();
        assert_eq!((info.width, info.height), (2, 2));
        // Top row of PNG must be blue (flipped from Unity bottom-up order).
        assert_eq!(&decoded[0..4], &[0, 0, 255, 255]);
        assert_eq!(&decoded[8..12], &[255, 0, 0, 255]);

        let tga_bytes = image_encode(2, 75, &pixels, 2, 2, false).expect("TGA encode");
        assert_eq!(tga_bytes.len(), 18 + 16);
        assert_eq!(tga_bytes[2], 2);
        assert_eq!(tga_bytes[16], 32);
        // Bottom-left pixel BGRA for red = [0, 0, 255, 255].
        assert_eq!(&tga_bytes[18..22], &[0, 0, 255, 255]);

        let jpg_lo = image_encode(1, 0, &pixels, 2, 2, false).expect("JPG quality clamp low");
        assert_eq!(&jpg_lo[..2], &[0xFF, 0xD8]);
        assert_eq!(&jpg_lo[jpg_lo.len() - 2..], &[0xFF, 0xD9]);
        let jpg_hi = image_encode(1, 150, &pixels, 2, 2, false).expect("JPG quality clamp high");
        assert_eq!(&jpg_hi[..2], &[0xFF, 0xD8]);
        assert_eq!(&jpg_hi[jpg_hi.len() - 2..], &[0xFF, 0xD9]);
        let decoded_jpg = image::load_from_memory_with_format(&jpg_hi, image::ImageFormat::Jpeg)
            .expect("decode JPG")
            .to_rgb8();
        assert_eq!(decoded_jpg.dimensions(), (2, 2));
        // Top row must be blue-dominant (flipped from Unity bottom-up order), bottom row red-dominant.
        let top = decoded_jpg.get_pixel(0, 0);
        let bot = decoded_jpg.get_pixel(0, 1);
        assert!(top[2] > 180 && top[0] < 80, "top pixel={top:?}");
        assert!(bot[0] > 180 && bot[2] < 80, "bottom pixel={bot:?}");

        // Unaligned float RGBA32F buffer (offset by 1 byte) must decode safely without UB.
        let mut raw_float = vec![0u8; 1 + 16];
        for (i, v) in [1.5f32, -0.5, 0.5, 1.0].iter().enumerate() {
            raw_float[1 + i * 4..1 + (i + 1) * 4].copy_from_slice(&v.to_le_bytes());
        }
        let jpg_f = image_encode(1, 90, &raw_float[1..], 1, 1, true).expect("float JPG");
        assert_eq!(&jpg_f[..2], &[0xFF, 0xD8]);

        assert!(image_encode(1, 75, &pixels, 0, 2, false).is_none());
        assert!(image_encode(1, 75, &pixels[..8], 2, 2, false).is_none());
        assert!(image_encode(3, 75, &pixels, 2, 2, false).is_none());
    }

    #[test]
    fn baked_gi_default_reflection_mobile_json_and_binary_match() {
        let size = 4u32;
        let texels = (size * size) as usize;
        let faces = vec![0.25f32; 6 * texels * 3];
        let raw: Vec<u8> = faces.iter().flat_map(|v| v.to_le_bytes()).collect();
        let json_req = json!({
            "size": size,
            "gamma": true,
            "faces": crate::bundles::base64_encode(&raw),
        })
        .to_string();
        let json_reply: Value = serde_json::from_str(
            &handle_common_mobile_call("baked-gi-default-reflection", &json_req)
                .unwrap()
                .unwrap(),
        )
        .unwrap();
        let bin_req = json!({
            "size": size,
            "gamma": true,
            "faces": { "offset": 0, "len": raw.len() },
        })
        .to_string();
        let (bin_reply_str, bin_blob) =
            handle_common_mobile_call_binary("baked-gi-default-reflection", &bin_req, &raw)
                .unwrap()
                .unwrap();
        let bin_reply: Value = serde_json::from_str(&bin_reply_str).unwrap();
        assert_eq!(json_reply["size"], 4);
        assert_eq!(json_reply["levels"], 3);
        assert_eq!(bin_reply["size"], 4);
        assert_eq!(bin_reply["levels"], 3);
        assert_eq!(bin_reply["texels"]["offset"], 0);
        assert_eq!(bin_reply["texels"]["len"], bin_blob.len());
        let json_bytes =
            crate::bundles::decode_base64(json_reply["texels"].as_str().unwrap()).unwrap();
        assert_eq!(bin_blob, json_bytes);
        assert!(handle_common_mobile_call_binary("unknown-binary", "{}", &[]).is_none());
    }
}
