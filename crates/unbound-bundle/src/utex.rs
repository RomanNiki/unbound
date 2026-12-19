//! Unified mobile texture container (`.utex` v3) shared by Android and iOS builds.
//!
//! Stores host-packed GPU-compressed blocks (ETC2 RGB8/RGBA8, ASTC LDR 4×4/6×6/8×8, ASTC HDR
//! 4×4/6×6/8×8) or uncompressed pixels (`RGBA8`, `RGBA16F`, `RGBA32F`, `R11G11B10F`) with full
//! mip chains, real texture dimensions (`Tex2D`, `Cube` with 6 distinct faces, `Tex2DArray`,
//! `Tex3D`), and per-axis sampler metadata (`wrap_u`/`wrap_v`/`wrap_w`, `filter_mode`, `srgb`)
//! in Unity's bottom-up row orientation.

use anyhow::{Context, Result, bail};

pub const UTEX_MAGIC: &[u8; 4] = b"UTEX";
/// LZ4-compressed envelope magic wrapping a raw `UTEX` v3 payload:
/// `[b"UTZ1", u32_le uncompressed_len, lz4_block]`.
pub const UTEX_LZ4_MAGIC: &[u8; 4] = b"UTZ1";
pub const UTEX_FORMAT_VERSION: u16 = 3;
const HEADER_LEN: usize = 32;
const LZ4_HEADER_LEN: usize = 8;
const MAX_DECOMPRESSED_UTEX_BYTES: usize = 512 * 1024 * 1024;
const MIP_HEADER_LEN: usize = 12;
const MAX_MIP_COUNT: usize = 16;
const MAX_LAYER_COUNT: u32 = 2048;

pub use crate::astc_hdr::{f16_to_f32, f32_to_f16};

/// Texture dimension stored in a `.utex` v3 header, matching Unity `TextureDimension` wire codes.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
#[repr(u8)]
pub enum UtexDimension {
    #[default]
    Tex2D = 2,
    Tex3D = 3,
    Cube = 4,
    Tex2DArray = 5,
}

impl UtexDimension {
    pub fn from_u8(v: u8) -> Result<Self> {
        match v {
            2 => Ok(Self::Tex2D),
            3 => Ok(Self::Tex3D),
            4 => Ok(Self::Cube),
            5 => Ok(Self::Tex2DArray),
            other => bail!("unsupported .utex dimension code {other}"),
        }
    }

    pub const fn unity_dimension(self) -> i32 {
        self as i32
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum UtexFormat {
    /// ETC2 RGB8 (4×4 block, 8 bytes/block = 4 bpp, Unity `TextureFormat.ETC2_RGB` = 45).
    Etc2Rgb8 = 1,
    /// ETC2 RGBA8 (4×4 block, 16 bytes/block = 8 bpp, Unity `TextureFormat.ETC2_RGBA8` = 47).
    Etc2Rgba8 = 2,
    /// ASTC 4×4 LDR (4×4 block, 16 bytes/block = 8 bpp, Unity `TextureFormat.ASTC_4x4` = 48).
    Astc4x4 = 3,
    /// ASTC 6×6 LDR (6×6 block, 16 bytes/block = 3.56 bpp, Unity `TextureFormat.ASTC_6x6` = 50).
    Astc6x6 = 4,
    /// ASTC 8×8 LDR (8×8 block, 16 bytes/block = 2 bpp, Unity `TextureFormat.ASTC_8x8` = 52).
    Astc8x8 = 5,
    /// Uncompressed RGBA8 (1×1 pixel, 4 bytes/pixel = 32 bpp, Unity `TextureFormat.RGBA32` = 4).
    Rgba8 = 6,
    /// Uncompressed IEEE-754 half-float RGBA (1×1 pixel, 8 bytes/pixel, Unity `TextureFormat.RGBAHalf` = 17).
    Rgba16F = 7,
    /// Uncompressed 32-bit float RGBA (1×1 pixel, 16 bytes/pixel, Unity `TextureFormat.RGBAFloat` = 20).
    Rgba32F = 8,
    /// ASTC 4×4 HDR (4×4 block, 16 bytes/block, Unity `TextureFormat.ASTC_HDR_4x4` = 66).
    AstcHdr4x4 = 9,
    /// ASTC 6×6 HDR (6×6 block, 16 bytes/block, Unity `TextureFormat.ASTC_HDR_6x6` = 68).
    AstcHdr6x6 = 10,
    /// ASTC 8×8 HDR (8×8 block, 16 bytes/block, Unity `TextureFormat.ASTC_HDR_8x8` = 69).
    AstcHdr8x8 = 11,
    /// Packed unsigned 11/11/10 float RGB (1×1 pixel, 4 bytes/pixel; expands to `RGBAHalf` on upload).
    R11G11B10F = 12,
    /// Desktop BC1 / DXT1 (4×4 block, 8 bytes/block = 4 bpp, Unity `TextureFormat.DXT1` = 10).
    Bc1 = 13,
    /// Desktop BC3 / DXT5 (4×4 block, 16 bytes/block = 8 bpp, Unity `TextureFormat.DXT5` = 12).
    Bc3 = 14,
    /// Desktop BC7 (4×4 block, 16 bytes/block = 8 bpp, Unity `TextureFormat.BC7` = 25).
    Bc7 = 15,
    /// Desktop BC4 single-channel (4×4 block, 8 bytes/block = 4 bpp, Unity `TextureFormat.BC4` = 26).
    Bc4 = 16,
    /// Desktop BC5 dual-channel (4×4 block, 16 bytes/block = 8 bpp, Unity `TextureFormat.BC5` = 27).
    Bc5 = 17,
}

impl UtexFormat {
    pub fn from_u8(v: u8) -> Result<Self> {
        match v {
            1 => Ok(Self::Etc2Rgb8),
            2 => Ok(Self::Etc2Rgba8),
            3 => Ok(Self::Astc4x4),
            4 => Ok(Self::Astc6x6),
            5 => Ok(Self::Astc8x8),
            6 => Ok(Self::Rgba8),
            7 => Ok(Self::Rgba16F),
            8 => Ok(Self::Rgba32F),
            9 => Ok(Self::AstcHdr4x4),
            10 => Ok(Self::AstcHdr6x6),
            11 => Ok(Self::AstcHdr8x8),
            12 => Ok(Self::R11G11B10F),
            13 => Ok(Self::Bc1),
            14 => Ok(Self::Bc3),
            15 => Ok(Self::Bc7),
            16 => Ok(Self::Bc4),
            17 => Ok(Self::Bc5),
            other => bail!("unsupported .utex format code {other}"),
        }
    }

    pub const fn block_dim(self) -> u32 {
        match self {
            Self::Etc2Rgb8
            | Self::Etc2Rgba8
            | Self::Astc4x4
            | Self::AstcHdr4x4
            | Self::Bc1
            | Self::Bc3
            | Self::Bc7
            | Self::Bc4
            | Self::Bc5 => 4,
            Self::Astc6x6 | Self::AstcHdr6x6 => 6,
            Self::Astc8x8 | Self::AstcHdr8x8 => 8,
            Self::Rgba8 | Self::Rgba16F | Self::Rgba32F | Self::R11G11B10F => 1,
        }
    }

    pub const fn bytes_per_block(self) -> u32 {
        match self {
            Self::Etc2Rgb8 | Self::Rgba16F | Self::Bc1 | Self::Bc4 => 8,
            Self::Etc2Rgba8
            | Self::Astc4x4
            | Self::Astc6x6
            | Self::Astc8x8
            | Self::Rgba32F
            | Self::AstcHdr4x4
            | Self::AstcHdr6x6
            | Self::AstcHdr8x8
            | Self::Bc3
            | Self::Bc7
            | Self::Bc5 => 16,
            Self::Rgba8 | Self::R11G11B10F => 4,
        }
    }

    pub const fn is_compressed(self) -> bool {
        !matches!(
            self,
            Self::Rgba8 | Self::Rgba16F | Self::Rgba32F | Self::R11G11B10F
        )
    }

    pub const fn is_hdr(self) -> bool {
        matches!(
            self,
            Self::Rgba16F
                | Self::Rgba32F
                | Self::AstcHdr4x4
                | Self::AstcHdr6x6
                | Self::AstcHdr8x8
                | Self::R11G11B10F
        )
    }

    /// Matching Unity `TextureFormat` enum integer value.
    pub const fn unity_texture_format(self) -> i32 {
        match self {
            Self::Etc2Rgb8 => 45,
            Self::Etc2Rgba8 => 47,
            Self::Astc4x4 => 48,
            Self::Astc6x6 => 50,
            Self::Astc8x8 => 51,
            Self::Rgba8 => 4,
            Self::Rgba16F | Self::R11G11B10F => 17, // TextureFormat.RGBAHalf
            Self::Rgba32F => 20,                    // TextureFormat.RGBAFloat
            Self::AstcHdr4x4 => 66,
            Self::AstcHdr6x6 => 68,
            Self::AstcHdr8x8 => 69,
            Self::Bc1 => 10, // TextureFormat.DXT1
            Self::Bc3 => 12, // TextureFormat.DXT5
            Self::Bc7 => 25, // TextureFormat.BC7
            Self::Bc4 => 26, // TextureFormat.BC4
            Self::Bc5 => 27, // TextureFormat.BC5
        }
    }

    /// Maps a Unity `TextureFormat` enum integer value to a `.utex` format, if supported.
    pub const fn from_unity_texture_format(format: i32) -> Option<Self> {
        match format {
            4 => Some(Self::Rgba8),          // RGBA32
            10 => Some(Self::Bc1),           // DXT1
            12 => Some(Self::Bc3),           // DXT5
            17 => Some(Self::Rgba16F),       // RGBAHalf
            20 => Some(Self::Rgba32F),       // RGBAFloat
            25 => Some(Self::Bc7),           // BC7
            26 => Some(Self::Bc4),           // BC4
            27 => Some(Self::Bc5),           // BC5
            34 | 45 => Some(Self::Etc2Rgb8), // ETC_RGB4 | ETC2_RGB
            47 => Some(Self::Etc2Rgba8),     // ETC2_RGBA8
            48 | 54 => Some(Self::Astc4x4),  // ASTC_4x4 | ASTC_RGBA_4x4
            50 | 56 => Some(Self::Astc6x6),  // ASTC_6x6 | ASTC_RGBA_6x6
            51 | 57 => Some(Self::Astc8x8),  // ASTC_8x8 | ASTC_RGBA_8x8
            66 => Some(Self::AstcHdr4x4),    // ASTC_HDR_4x4
            68 => Some(Self::AstcHdr6x6),    // ASTC_HDR_6x6
            69 => Some(Self::AstcHdr8x8),    // ASTC_HDR_8x8
            _ => None,
        }
    }

    /// Maps a renderer `TexturePacket.format` code (from `BlockFormats.GpuCode`) to `(format, srgb)`.
    pub const fn from_gpu_packet_format(code: i32) -> Option<(Self, bool)> {
        match code {
            7 => Some((Self::Bc7, true)),
            8 => Some((Self::Bc7, false)),
            38 => Some((Self::Bc1, true)),
            39 => Some((Self::Bc1, false)),
            40 => Some((Self::Bc3, true)),
            41 => Some((Self::Bc3, false)),
            42 => Some((Self::Bc4, false)),
            43 => Some((Self::Bc5, false)),
            65 => Some((Self::Etc2Rgb8, true)),
            66 => Some((Self::Etc2Rgb8, false)),
            67 => Some((Self::Etc2Rgba8, true)),
            68 => Some((Self::Etc2Rgba8, false)),
            47 => Some((Self::Astc4x4, true)),
            53 => Some((Self::Astc4x4, false)),
            49 => Some((Self::Astc6x6, true)),
            55 => Some((Self::Astc6x6, false)),
            50 => Some((Self::Astc8x8, true)),
            56 => Some((Self::Astc8x8, false)),
            59 => Some((Self::AstcHdr4x4, false)),
            61 => Some((Self::AstcHdr6x6, false)),
            62 => Some((Self::AstcHdr8x8, false)),
            2 => Some((Self::Rgba16F, false)),
            9 => Some((Self::Rgba32F, false)),
            _ => None,
        }
    }

    /// Maps this packed `.utex` format and color space to the `unbound_render::protocol::texture_format`
    /// wire code shared across desktop and mobile players.
    pub const fn to_gpu_packet_format(self, srgb: bool) -> i32 {
        match (self, srgb) {
            (Self::Rgba8, true) => 0,                   // SRGB_RGBA8
            (Self::Rgba8, false) => 1,                  // LINEAR_RGBA8
            (Self::Rgba16F | Self::R11G11B10F, _) => 2, // RGBA_HALF
            (Self::Rgba32F, _) => 9,                    // RGBA32_FLOAT
            (Self::Etc2Rgb8, true) => 65,
            (Self::Etc2Rgb8, false) => 66,
            (Self::Etc2Rgba8, true) => 67,
            (Self::Etc2Rgba8, false) => 68,
            (Self::Astc4x4, true) => 47,
            (Self::Astc4x4, false) => 53,
            (Self::Astc6x6, true) => 49,
            (Self::Astc6x6, false) => 55,
            (Self::Astc8x8, true) => 50,
            (Self::Astc8x8, false) => 56,
            (Self::AstcHdr4x4, _) => 59,
            (Self::AstcHdr6x6, _) => 61,
            (Self::AstcHdr8x8, _) => 62,
            (Self::Bc1, true) => 38,  // BC1_COLOR
            (Self::Bc1, false) => 39, // BC1_DATA
            (Self::Bc3, true) => 40,  // BC3_COLOR
            (Self::Bc3, false) => 41, // BC3_DATA
            (Self::Bc7, true) => 7,   // BC7_COLOR
            (Self::Bc7, false) => 8,  // BC7_DATA
            (Self::Bc4, _) => 42,     // BC4
            (Self::Bc5, _) => 43,     // BC5
        }
    }

    /// Computes the exact expected payload length in bytes for a single 2D slice of `(width, height)`,
    /// returning `None` on arithmetic overflow.
    pub fn checked_expected_byte_len(self, width: u32, height: u32) -> Option<usize> {
        let bd = u64::from(self.block_dim());
        let bx = u64::from(width.max(1)).div_ceil(bd);
        let by = u64::from(height.max(1)).div_ceil(bd);
        let bytes = bx
            .checked_mul(by)?
            .checked_mul(u64::from(self.bytes_per_block()))?;
        usize::try_from(bytes).ok()
    }

    pub fn expected_byte_len(self, width: u32, height: u32) -> usize {
        self.checked_expected_byte_len(width, height)
            .unwrap_or(usize::MAX)
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UtexMip {
    pub width: u32,
    pub height: u32,
    pub data: Vec<u8>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UtexImage {
    pub format: UtexFormat,
    pub srgb: bool,
    pub dimension: UtexDimension,
    pub width: u32,
    pub height: u32,
    /// `1` for `Tex2D`, `6` for `Cube`, slice count for `Tex2DArray`, base depth for `Tex3D`.
    pub layer_count: u32,
    /// Per-layer mip count (`1..=16`).
    pub mip_count: u16,
    /// Unity wrap mode along U: `0` = Repeat, `1` = Clamp, `2` = Mirror, `3` = MirrorOnce.
    pub wrap_mode: u32,
    /// Unity wrap mode along V.
    pub wrap_v: u32,
    /// Unity wrap mode along W.
    pub wrap_w: u32,
    /// Unity filter mode: `0` = Point, `1` = Bilinear, `2` = Trilinear.
    pub filter_mode: u32,
    /// Non-empty subresource list:
    /// - `Tex2D`, `Cube`, `Tex2DArray`: layer-major, mip-minor (`layer_count * mip_count` entries).
    /// - `Tex3D`: mip-major, depth-slice-minor (`sum_{l=0..mip_count} (layer_count >> l).max(1)` entries).
    pub mips: Vec<UtexMip>,
}

impl UtexImage {
    /// Returns the base mip (layer 0, level 0) block/pixel data.
    pub fn blocks(&self) -> &[u8] {
        self.mips.first().map(|m| m.data.as_slice()).unwrap_or(&[])
    }

    /// Consumes the image and returns the base mip (layer 0, level 0) block/pixel buffer.
    pub fn into_base_blocks(mut self) -> Vec<u8> {
        if self.mips.is_empty() {
            Vec::new()
        } else {
            self.mips.swap_remove(0).data
        }
    }

    /// Returns a specific `(layer, mip)` subresource for `Tex2D`, `Cube`, or `Tex2DArray`.
    pub fn subresource(&self, layer: u32, mip: u16) -> Option<&UtexMip> {
        if self.dimension == UtexDimension::Tex3D {
            let mut offset = 0usize;
            for level in 0..self.mip_count {
                let depth = (self.layer_count >> level).max(1);
                if level == mip {
                    if layer >= depth {
                        return None;
                    }
                    return self.mips.get(offset + layer as usize);
                }
                offset += depth as usize;
            }
            return None;
        }
        if layer >= self.layer_count || mip >= self.mip_count {
            return None;
        }
        let idx = (layer as usize)
            .checked_mul(self.mip_count as usize)?
            .checked_add(mip as usize)?;
        self.mips.get(idx)
    }
}

/// Computes the expected total subresource entry count for `(dimension, layer_count, mip_count)`.
pub fn expected_subresource_count(
    dimension: UtexDimension,
    layer_count: u32,
    mip_count: u16,
) -> Result<usize> {
    let mips = usize::from(mip_count);
    if mips == 0 || mips > MAX_MIP_COUNT {
        bail!("invalid .utex mip count {mips} (must be 1..={MAX_MIP_COUNT})");
    }
    if layer_count == 0 || layer_count > MAX_LAYER_COUNT {
        bail!("invalid .utex layer count {layer_count} (must be 1..={MAX_LAYER_COUNT})");
    }
    match dimension {
        UtexDimension::Tex2D => {
            if layer_count != 1 {
                bail!("Tex2D .utex must have layer_count == 1 (got {layer_count})");
            }
            Ok(mips)
        }
        UtexDimension::Cube => {
            if layer_count != 6 {
                bail!("Cube .utex must have layer_count == 6 (got {layer_count})");
            }
            Ok(6 * mips)
        }
        UtexDimension::Tex2DArray => (layer_count as usize)
            .checked_mul(mips)
            .context(".utex subresource count overflow"),
        UtexDimension::Tex3D => {
            let mut total = 0usize;
            for level in 0..mip_count {
                let d = (layer_count >> level).max(1) as usize;
                total = total
                    .checked_add(d)
                    .context(".utex 3D slice count overflow")?;
            }
            Ok(total)
        }
    }
}

/// Encodes a single-mip 2D texture payload into a `.utex` v3 buffer (default Repeat + Bilinear).
pub fn encode(
    format: UtexFormat,
    srgb: bool,
    width: u32,
    height: u32,
    blocks: &[u8],
) -> Result<Vec<u8>> {
    encode_mips(
        format,
        srgb,
        width,
        height,
        0,
        1,
        &[(width, height, blocks)],
    )
}

/// Encodes a 2D mip chain with sampler metadata into a `.utex` v3 buffer.
pub fn encode_mips<T: AsRef<[u8]>>(
    format: UtexFormat,
    srgb: bool,
    width: u32,
    height: u32,
    wrap_mode: u32,
    filter_mode: u32,
    mips: &[(u32, u32, T)],
) -> Result<Vec<u8>> {
    if mips.is_empty() || mips.len() > MAX_MIP_COUNT {
        bail!(
            "invalid .utex mip count {} (must be 1..={MAX_MIP_COUNT})",
            mips.len()
        );
    }
    encode_layered(
        format,
        srgb,
        UtexDimension::Tex2D,
        width,
        height,
        1,
        mips.len() as u16,
        wrap_mode,
        wrap_mode,
        wrap_mode,
        filter_mode,
        mips,
    )
}

/// Encodes a 2D, Cubemap (6 faces), 2DArray, or 3D texture with full mip chains and per-axis
/// sampler metadata into a `.utex` v3 buffer.
#[allow(clippy::too_many_arguments)]
pub fn encode_layered<T: AsRef<[u8]>>(
    format: UtexFormat,
    srgb: bool,
    dimension: UtexDimension,
    width: u32,
    height: u32,
    layer_count: u32,
    mip_count: u16,
    wrap_u: u32,
    wrap_v: u32,
    wrap_w: u32,
    filter_mode: u32,
    subresources: &[(u32, u32, T)],
) -> Result<Vec<u8>> {
    if width == 0 || height == 0 {
        bail!("cannot encode empty .utex ({width}x{height})");
    }
    let expected_entries = expected_subresource_count(dimension, layer_count, mip_count)?;
    if subresources.len() != expected_entries {
        bail!(
            ".utex {dimension:?} subresource count mismatch: got {}, expected {expected_entries} (layers={layer_count}, mips={mip_count})",
            subresources.len()
        );
    }

    let srgb_effective = srgb && !format.is_hdr();
    let mut total_size = HEADER_LEN;
    for (idx, (mw, mh, data)) in subresources.iter().enumerate() {
        if *mw == 0 || *mh == 0 {
            bail!("cannot encode empty .utex subresource {idx} ({mw}x{mh})");
        }
        let is_base_level = match dimension {
            UtexDimension::Tex3D => idx < layer_count as usize,
            _ => idx % usize::from(mip_count) == 0,
        };
        if is_base_level && (*mw != width || *mh != height) {
            bail!(
                ".utex base subresource {idx} dimensions {mw}x{mh} do not match header {width}x{height}"
            );
        }
        let bytes = data.as_ref();
        let expected = format
            .checked_expected_byte_len(*mw, *mh)
            .with_context(|| {
                format!(".utex subresource {idx} byte length overflow for {format:?} {mw}x{mh}")
            })?;
        if bytes.len() != expected {
            bail!(
                ".utex subresource {idx} length mismatch for {format:?} {mw}x{mh}: got {}, expected {expected}",
                bytes.len()
            );
        }
        let _: u32 = bytes
            .len()
            .try_into()
            .context(".utex subresource payload exceeds 4 GiB")?;
        total_size = total_size
            .checked_add(MIP_HEADER_LEN)
            .and_then(|n| n.checked_add(bytes.len()))
            .context(".utex total size overflow")?;
    }

    let mut out = Vec::with_capacity(total_size);
    out.extend_from_slice(UTEX_MAGIC);
    out.extend_from_slice(&UTEX_FORMAT_VERSION.to_le_bytes());
    out.push(format as u8);
    out.push(u8::from(srgb_effective));
    out.extend_from_slice(&width.to_le_bytes());
    out.extend_from_slice(&height.to_le_bytes());
    out.push(wrap_u.min(u8::MAX as u32) as u8);
    out.push(filter_mode.min(u8::MAX as u32) as u8);
    out.extend_from_slice(&mip_count.to_le_bytes());
    out.push(dimension as u8);
    out.push(wrap_v.min(u8::MAX as u32) as u8);
    out.push(wrap_w.min(u8::MAX as u32) as u8);
    out.push(0u8); // reserved flags
    out.extend_from_slice(&layer_count.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    debug_assert_eq!(out.len(), HEADER_LEN);

    for (mw, mh, data) in subresources {
        let bytes = data.as_ref();
        out.extend_from_slice(&mw.to_le_bytes());
        out.extend_from_slice(&mh.to_le_bytes());
        out.extend_from_slice(&(bytes.len() as u32).to_le_bytes());
        out.extend_from_slice(bytes);
    }
    Ok(out)
}

/// Wraps an already-encoded raw `UTEX` payload in an LZ4-compressed `UTZ1` envelope whenever
/// compression strictly shrinks the file; otherwise returns `raw_utex` unchanged.
pub fn compress_envelope(raw_utex: Vec<u8>) -> Vec<u8> {
    if raw_utex.len() < HEADER_LEN || &raw_utex[..4] != UTEX_MAGIC {
        return raw_utex;
    }
    let Ok(uncompressed_len) = u32::try_from(raw_utex.len()) else {
        return raw_utex;
    };
    let compressed = lz4_flex::block::compress(&raw_utex);
    if LZ4_HEADER_LEN.saturating_add(compressed.len()) < raw_utex.len() {
        let mut out = Vec::with_capacity(LZ4_HEADER_LEN + compressed.len());
        out.extend_from_slice(UTEX_LZ4_MAGIC);
        out.extend_from_slice(&uncompressed_len.to_le_bytes());
        out.extend_from_slice(&compressed);
        out
    } else {
        raw_utex
    }
}

/// Returns true when `bytes` starts with either a raw `UTEX` or LZ4-compressed `UTZ1` header.
pub fn is_utex(bytes: &[u8]) -> bool {
    bytes.len() >= 4 && (&bytes[..4] == UTEX_MAGIC || &bytes[..4] == UTEX_LZ4_MAGIC)
}

/// Parses a `.utex` v3 byte buffer (raw `UTEX` or LZ4-compressed `UTZ1`) into its header and
/// validated subresource list.
pub fn decode(bytes: &[u8]) -> Result<UtexImage> {
    if bytes.len() >= 4 && &bytes[..4] == UTEX_LZ4_MAGIC {
        if bytes.len() < LZ4_HEADER_LEN {
            bail!("truncated UTZ1 .utex header ({} bytes)", bytes.len());
        }
        let uncompressed_len = u32::from_le_bytes(bytes[4..8].try_into()?) as usize;
        if uncompressed_len < HEADER_LEN {
            bail!("invalid UTZ1 .utex uncompressed size {uncompressed_len}");
        }
        if uncompressed_len > MAX_DECOMPRESSED_UTEX_BYTES {
            bail!(
                "UTZ1 .utex uncompressed size {uncompressed_len} exceeds limit {MAX_DECOMPRESSED_UTEX_BYTES}"
            );
        }
        let raw = lz4_flex::block::decompress(&bytes[LZ4_HEADER_LEN..], uncompressed_len)
            .map_err(|e| anyhow::anyhow!("decompressing UTZ1 .utex payload: {e}"))?;
        if raw.len() < HEADER_LEN || &raw[..4] != UTEX_MAGIC {
            bail!("decompressed UTZ1 .utex payload does not start with UTEX magic");
        }
        return decode_raw(&raw);
    }
    decode_raw(bytes)
}

fn decode_raw(bytes: &[u8]) -> Result<UtexImage> {
    if bytes.len() < HEADER_LEN {
        bail!("truncated .utex header ({} bytes)", bytes.len());
    }
    if &bytes[..4] != UTEX_MAGIC {
        bail!("invalid .utex magic");
    }
    let version = u16::from_le_bytes([bytes[4], bytes[5]]);
    if version != UTEX_FORMAT_VERSION {
        bail!("unsupported .utex format version {version} (expected {UTEX_FORMAT_VERSION})");
    }
    let format = UtexFormat::from_u8(bytes[6])?;
    let srgb = bytes[7] != 0 && !format.is_hdr();
    let width = u32::from_le_bytes(bytes[8..12].try_into()?);
    let height = u32::from_le_bytes(bytes[12..16].try_into()?);
    let wrap_mode = u32::from(bytes[16]);
    let filter_mode = u32::from(bytes[17]);
    let mip_count = u16::from_le_bytes([bytes[18], bytes[19]]);
    let dimension = UtexDimension::from_u8(bytes[20])?;
    let wrap_v = u32::from(bytes[21]);
    let wrap_w = u32::from(bytes[22]);
    let layer_count = u32::from_le_bytes(bytes[24..28].try_into()?);
    if width == 0 || height == 0 {
        bail!("invalid .utex dimensions {width}x{height}");
    }
    let entry_count = expected_subresource_count(dimension, layer_count, mip_count)?;

    let mut offset = HEADER_LEN;
    let mut mips = Vec::with_capacity(entry_count);
    for idx in 0..entry_count {
        let header_end = offset
            .checked_add(MIP_HEADER_LEN)
            .context(".utex subresource header overflow")?;
        if header_end > bytes.len() {
            bail!("truncated .utex subresource {idx} header");
        }
        let mw = u32::from_le_bytes(bytes[offset..offset + 4].try_into()?);
        let mh = u32::from_le_bytes(bytes[offset + 4..offset + 8].try_into()?);
        let data_len = u32::from_le_bytes(bytes[offset + 8..offset + 12].try_into()?) as usize;
        offset = header_end;
        if mw == 0 || mh == 0 {
            bail!("invalid .utex subresource {idx} dimensions {mw}x{mh}");
        }
        let is_base_level = match dimension {
            UtexDimension::Tex3D => idx < layer_count as usize,
            _ => idx % usize::from(mip_count) == 0,
        };
        if is_base_level && (mw != width || mh != height) {
            bail!(
                ".utex base subresource {idx} dimensions {mw}x{mh} do not match header {width}x{height}"
            );
        }
        let expected = format.checked_expected_byte_len(mw, mh).with_context(|| {
            format!(".utex subresource {idx} byte length overflow for {format:?} {mw}x{mh}")
        })?;
        if data_len != expected {
            bail!(
                ".utex subresource {idx} payload length {data_len} does not match {format:?} {mw}x{mh} (expected {expected})"
            );
        }
        let end = offset
            .checked_add(data_len)
            .context(".utex subresource payload overflow")?;
        let data = bytes
            .get(offset..end)
            .context("truncated .utex subresource payload")?;
        mips.push(UtexMip {
            width: mw,
            height: mh,
            data: data.to_vec(),
        });
        offset = end;
    }

    Ok(UtexImage {
        format,
        srgb,
        dimension,
        width,
        height,
        layer_count,
        mip_count,
        wrap_mode,
        wrap_v,
        wrap_w,
        filter_mode,
        mips,
    })
}

/// Converts tightly packed RGBA32F (16 bytes/pixel) to RGBA16F (8 bytes/pixel).
pub fn rgba32f_to_rgba16f(rgba32f: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(rgba32f.len() / 2);
    for ch in rgba32f.chunks_exact(4) {
        let f = f32::from_le_bytes([ch[0], ch[1], ch[2], ch[3]]);
        out.extend_from_slice(&f32_to_f16(f).to_le_bytes());
    }
    out
}

/// Appends RGBA16F (8 bytes/pixel) expanded to RGBA32F (16 bytes/pixel) directly into `out`.
pub fn extend_rgba16f_as_rgba32f(rgba16f: &[u8], out: &mut Vec<u8>) {
    out.reserve(rgba16f.len() * 2);
    for ch in rgba16f.chunks_exact(2) {
        let h = u16::from_le_bytes([ch[0], ch[1]]);
        out.extend_from_slice(&f16_to_f32(h).to_le_bytes());
    }
}

/// Expands tightly packed RGBA16F (8 bytes/pixel) to RGBA32F (16 bytes/pixel).
pub fn rgba16f_to_rgba32f(rgba16f: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(rgba16f.len() * 2);
    extend_rgba16f_as_rgba32f(rgba16f, &mut out);
    out
}

/// Packs linear non-negative RGB `f32` into unsigned 11/11/10-bit floating-point `u32`.
pub fn pack_r11g11b10f(r: f32, g: f32, b: f32) -> u32 {
    fn pack_ufloat(v: f32, mant_bits: u32) -> u32 {
        if v.is_nan() {
            return (0x1Fu32 << mant_bits) | (1u32 << (mant_bits - 1));
        }
        if v <= 0.0 {
            return 0;
        }
        let h = u32::from(f32_to_f16(v));
        let exp = (h >> 10) & 0x1F;
        if exp == 0x1F {
            return 0x1Fu32 << mant_bits; // +Inf
        }
        let shift = 10 - mant_bits;
        let rounded = ((h & 0x7FFF) + (1u32 << (shift - 1))) >> shift;
        let max_inf = 0x1Fu32 << mant_bits;
        rounded.min(max_inf)
    }
    pack_ufloat(r, 6) | (pack_ufloat(g, 6) << 11) | (pack_ufloat(b, 5) << 22)
}

/// Unpacks unsigned 11/11/10-bit floating-point `u32` into `[r, g, b]` floats.
pub fn unpack_r11g11b10f(packed: u32) -> [f32; 3] {
    fn unpack_ufloat(bits: u32, mant_bits: u32) -> f32 {
        let exp = (bits >> mant_bits) & 0x1F;
        let mant = bits & ((1u32 << mant_bits) - 1);
        let h = ((exp << 10) | (mant << (10 - mant_bits))) as u16;
        f16_to_f32(h)
    }
    [
        unpack_ufloat(packed & 0x7FF, 6),
        unpack_ufloat((packed >> 11) & 0x7FF, 6),
        unpack_ufloat((packed >> 22) & 0x3FF, 5),
    ]
}

/// Appends packed R11G11B10F (4 bytes/pixel) expanded to RGBA32F (16 bytes/pixel, alpha = 1.0)
/// directly into `out`.
pub fn extend_r11g11b10f_as_rgba32f(packed: &[u8], out: &mut Vec<u8>) {
    out.reserve(packed.len() * 4);
    for px in packed.chunks_exact(4) {
        let u = u32::from_le_bytes([px[0], px[1], px[2], px[3]]);
        let [r, g, b] = unpack_r11g11b10f(u);
        out.extend_from_slice(&r.to_le_bytes());
        out.extend_from_slice(&g.to_le_bytes());
        out.extend_from_slice(&b.to_le_bytes());
        out.extend_from_slice(&1.0f32.to_le_bytes());
    }
}

/// Expands packed R11G11B10F (4 bytes/pixel) to RGBA32F (16 bytes/pixel, alpha = 1.0).
pub fn r11g11b10f_to_rgba32f(packed: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(packed.len() * 4);
    extend_r11g11b10f_as_rgba32f(packed, &mut out);
    out
}

/// Decodes `.utex` blocks or float pixels into tightly packed RGBA32F little-endian bytes
/// (`width * height * 16` bytes), preserving HDR values `> 1.0`.
pub fn decode_to_rgba32f(
    format: UtexFormat,
    width: u32,
    height: u32,
    blocks: &[u8],
) -> Result<Vec<u8>> {
    let w = width as usize;
    let h = height as usize;
    if w == 0 || h == 0 {
        bail!("empty texture dimensions {w}x{h}");
    }
    let expected = format
        .checked_expected_byte_len(width, height)
        .with_context(|| format!("{format:?} byte length overflow for {w}x{h}"))?;
    if blocks.len() < expected {
        bail!(
            "truncated {format:?} payload for {w}x{h}: got {} bytes, need {expected}",
            blocks.len()
        );
    }
    let slice = &blocks[..expected];
    match format {
        UtexFormat::Rgba32F => Ok(slice.to_vec()),
        UtexFormat::Rgba16F => Ok(rgba16f_to_rgba32f(slice)),
        UtexFormat::R11G11B10F => Ok(r11g11b10f_to_rgba32f(slice)),
        UtexFormat::AstcHdr4x4 => crate::astc_hdr::decode_astc_hdr_to_rgba_f32(slice, w, h, 4, 4),
        UtexFormat::AstcHdr6x6 => crate::astc_hdr::decode_astc_hdr_to_rgba_f32(slice, w, h, 6, 6),
        UtexFormat::AstcHdr8x8 => crate::astc_hdr::decode_astc_hdr_to_rgba_f32(slice, w, h, 8, 8),
        UtexFormat::Rgba8
        | UtexFormat::Etc2Rgb8
        | UtexFormat::Etc2Rgba8
        | UtexFormat::Astc4x4
        | UtexFormat::Astc6x6
        | UtexFormat::Astc8x8
        | UtexFormat::Bc1
        | UtexFormat::Bc3
        | UtexFormat::Bc7
        | UtexFormat::Bc4
        | UtexFormat::Bc5 => {
            let rgba8 = decode_to_rgba8(format, width, height, slice)?;
            let mut out = Vec::with_capacity(rgba8.len() * 4);
            for b in rgba8 {
                out.extend_from_slice(&(f32::from(b) / 255.0).to_le_bytes());
            }
            Ok(out)
        }
    }
}

/// Decodes `.utex` blocks or pixels into tightly packed RGBA8 pixels (same bottom-up row
/// orientation as stored in the `.utex`) for CPU `GetPixels` or non-compressed LDR fallback.
pub fn decode_to_rgba8(
    format: UtexFormat,
    width: u32,
    height: u32,
    blocks: &[u8],
) -> Result<Vec<u8>> {
    use texture2ddecoder as t;
    let w = width as usize;
    let h = height as usize;
    if w == 0 || h == 0 {
        bail!("empty texture dimensions {w}x{h}");
    }
    let expected = format
        .checked_expected_byte_len(width, height)
        .with_context(|| format!("{format:?} byte length overflow for {w}x{h}"))?;
    if blocks.len() < expected {
        bail!(
            "truncated {format:?} blocks for {w}x{h}: got {} bytes, need {expected}",
            blocks.len()
        );
    }
    if format == UtexFormat::Rgba8 {
        return Ok(blocks[..expected].to_vec());
    }
    if format.is_hdr() {
        let f32_bytes = decode_to_rgba32f(format, width, height, &blocks[..expected])?;
        let mut out = Vec::with_capacity(w * h * 4);
        for ch in f32_bytes.chunks_exact(4) {
            let f = f32::from_le_bytes([ch[0], ch[1], ch[2], ch[3]]);
            let byte = if f.is_nan() {
                0u8
            } else {
                (f.clamp(0.0, 1.0) * 255.0).round() as u8
            };
            out.push(byte);
        }
        return Ok(out);
    }
    let pixel_count = w.checked_mul(h).context("texture pixel count overflow")?;
    let rgba_len = pixel_count
        .checked_mul(4)
        .context("texture RGBA8 byte length overflow")?;
    let mut bgra = vec![0u32; pixel_count];
    let res = match format {
        UtexFormat::Etc2Rgb8 => t::decode_etc2_rgb(blocks, w, h, &mut bgra),
        UtexFormat::Etc2Rgba8 => t::decode_etc2_rgba8(blocks, w, h, &mut bgra),
        UtexFormat::Astc4x4 => t::decode_astc_4_4(blocks, w, h, &mut bgra),
        UtexFormat::Astc6x6 => t::decode_astc_6_6(blocks, w, h, &mut bgra),
        UtexFormat::Astc8x8 => t::decode_astc_8_8(blocks, w, h, &mut bgra),
        UtexFormat::Bc1 => t::decode_bc1(blocks, w, h, &mut bgra),
        UtexFormat::Bc3 => t::decode_bc3(blocks, w, h, &mut bgra),
        UtexFormat::Bc7 => t::decode_bc7(blocks, w, h, &mut bgra),
        UtexFormat::Bc4 => t::decode_bc4(blocks, w, h, &mut bgra),
        UtexFormat::Bc5 => t::decode_bc5(blocks, w, h, &mut bgra),
        UtexFormat::Rgba8
        | UtexFormat::Rgba16F
        | UtexFormat::Rgba32F
        | UtexFormat::AstcHdr4x4
        | UtexFormat::AstcHdr6x6
        | UtexFormat::AstcHdr8x8
        | UtexFormat::R11G11B10F => unreachable!(),
    };
    res.map_err(|e| anyhow::anyhow!("decoding {format:?} {w}x{h}: {e}"))?;
    let mut out = Vec::with_capacity(rgba_len);
    for p in bgra {
        let [b, g, r, a] = p.to_le_bytes();
        out.extend_from_slice(&[r, g, b, a]);
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn utex_round_trips_and_decodes_etc2_astc_and_rgba8() {
        // Valid 16-byte ASTC 2D LDR void-extent block encoding constant RGBA=(0xFF, 0x80, 0x40, 0xFF).
        let astc_void_block: [u8; 16] = [
            0xFC, 0xFD, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x80, 0x80, 0x40, 0x40,
            0xFF, 0xFF,
        ];
        for (fmt, srgb, w, h) in [
            (UtexFormat::Etc2Rgb8, true, 8u32, 8u32),
            (UtexFormat::Etc2Rgba8, false, 4, 4),
            (UtexFormat::Astc4x4, true, 8, 8),
            (UtexFormat::Astc6x6, true, 12, 12),
            (UtexFormat::Astc8x8, false, 16, 16),
            (UtexFormat::Rgba8, true, 4, 4),
        ] {
            let expected_len = fmt.expected_byte_len(w, h);
            let blocks: Vec<u8> = match fmt {
                UtexFormat::Astc4x4 | UtexFormat::Astc6x6 | UtexFormat::Astc8x8 => astc_void_block
                    .iter()
                    .copied()
                    .cycle()
                    .take(expected_len)
                    .collect(),
                UtexFormat::Rgba8 => vec![0x5Au8; expected_len],
                UtexFormat::Etc2Rgb8 | UtexFormat::Etc2Rgba8 => vec![0u8; expected_len],
                _ => unreachable!(),
            };
            let raw = encode(fmt, srgb, w, h, &blocks).unwrap();
            assert!(is_utex(&raw));
            let parsed = decode(&raw).unwrap();
            assert_eq!(parsed.format, fmt);
            assert_eq!(parsed.srgb, srgb);
            assert_eq!(parsed.dimension, UtexDimension::Tex2D);
            assert_eq!(parsed.layer_count, 1);
            assert_eq!(parsed.mip_count, 1);
            assert_eq!((parsed.width, parsed.height), (w, h));
            assert_eq!(parsed.mips.len(), 1);
            assert_eq!(parsed.blocks(), blocks.as_slice());
            let rgba = decode_to_rgba8(parsed.format, parsed.width, parsed.height, parsed.blocks())
                .unwrap();
            assert_eq!(rgba.len(), (w as usize) * (h as usize) * 4);
            match fmt {
                UtexFormat::Rgba8 => assert_eq!(rgba, blocks),
                UtexFormat::Astc4x4 | UtexFormat::Astc6x6 | UtexFormat::Astc8x8 => {
                    assert_eq!(&rgba[..4], &[0xFF, 0x80, 0x40, 0xFF]);
                }
                _ => {}
            }
        }
    }

    #[test]
    fn utex_v3_round_trips_six_distinct_cubemap_faces_2darray_3d_and_hdr() {
        // 1. 6-face HDR Cubemap with 2 mips per face and values > 1.0 distinct per face.
        let mut cube_subs = Vec::new();
        for face in 0u32..6 {
            let intensity = 1.5 + face as f32 * 2.0; // 1.5, 3.5, 5.5, 7.5, 9.5, 11.5
            let mut m0 = Vec::with_capacity(4 * 4 * 8);
            for _ in 0..16 {
                for c in [intensity, 0.25 * (face as f32 + 1.0), 4.0, 1.0] {
                    m0.extend_from_slice(&f32_to_f16(c).to_le_bytes());
                }
            }
            let mut m1 = Vec::with_capacity(2 * 2 * 8);
            for _ in 0..4 {
                for c in [intensity, 0.5, 2.0, 1.0] {
                    m1.extend_from_slice(&f32_to_f16(c).to_le_bytes());
                }
            }
            cube_subs.push((4u32, 4u32, m0));
            cube_subs.push((2u32, 2u32, m1));
        }
        let encoded_cube = encode_layered(
            UtexFormat::Rgba16F,
            true, // HDR forces linear (srgb == false)
            UtexDimension::Cube,
            4,
            4,
            6,
            2,
            1,
            1,
            1,
            2,
            &cube_subs,
        )
        .unwrap();
        let parsed_cube = decode(&encoded_cube).unwrap();
        assert_eq!(parsed_cube.dimension, UtexDimension::Cube);
        assert_eq!(parsed_cube.format, UtexFormat::Rgba16F);
        assert!(!parsed_cube.srgb);
        assert_eq!(parsed_cube.layer_count, 6);
        assert_eq!(parsed_cube.mip_count, 2);
        assert_eq!(parsed_cube.mips.len(), 12);
        for face in 0u32..6 {
            let expected_r = 1.5 + face as f32 * 2.0;
            let mip0 = parsed_cube.subresource(face, 0).unwrap();
            let f32s =
                decode_to_rgba32f(parsed_cube.format, mip0.width, mip0.height, &mip0.data).unwrap();
            let r = f32::from_le_bytes(f32s[0..4].try_into().unwrap());
            assert!(
                (r - expected_r).abs() < 1e-3,
                "face {face} r={r} != {expected_r}"
            );
            assert!(r > 1.0, "HDR intensity > 1.0 must survive round-trip");
        }

        // 2. Tex2DArray with 3 distinct slices (R11G11B10F HDR).
        let mut arr_subs = Vec::new();
        for slice in 0u32..3 {
            let p = pack_r11g11b10f(2.0 + slice as f32, 0.5, 8.0).to_le_bytes();
            let mut data = Vec::with_capacity(4 * 4 * 4);
            for _ in 0..16 {
                data.extend_from_slice(&p);
            }
            arr_subs.push((4u32, 4u32, data));
        }
        let encoded_arr = encode_layered(
            UtexFormat::R11G11B10F,
            false,
            UtexDimension::Tex2DArray,
            4,
            4,
            3,
            1,
            0,
            1,
            2,
            1,
            &arr_subs,
        )
        .unwrap();
        let parsed_arr = decode(&encoded_arr).unwrap();
        assert_eq!(parsed_arr.dimension, UtexDimension::Tex2DArray);
        assert_eq!(parsed_arr.layer_count, 3);
        assert_eq!(
            (parsed_arr.wrap_mode, parsed_arr.wrap_v, parsed_arr.wrap_w),
            (0, 1, 2)
        );
        for slice in 0u32..3 {
            let sub = parsed_arr.subresource(slice, 0).unwrap();
            let f32s =
                decode_to_rgba32f(parsed_arr.format, sub.width, sub.height, &sub.data).unwrap();
            let r = f32::from_le_bytes(f32s[0..4].try_into().unwrap());
            let b = f32::from_le_bytes(f32s[8..12].try_into().unwrap());
            assert!((r - (2.0 + slice as f32)).abs() < 0.05);
            assert!((b - 8.0).abs() < 0.1);
        }

        // 3. Tex3D with depth 4 and 2 mips (mip0 has 4 slices, mip1 has 2 slices -> 6 total).
        let mut vol_subs = Vec::new();
        for z in 0u8..4 {
            vol_subs.push((4u32, 4u32, vec![z + 10; 4 * 4 * 4]));
        }
        for z in 0u8..2 {
            vol_subs.push((2u32, 2u32, vec![z + 100; 2 * 2 * 4]));
        }
        let encoded_vol = encode_layered(
            UtexFormat::Rgba8,
            false,
            UtexDimension::Tex3D,
            4,
            4,
            4,
            2,
            1,
            1,
            1,
            1,
            &vol_subs,
        )
        .unwrap();
        let parsed_vol = decode(&encoded_vol).unwrap();
        assert_eq!(parsed_vol.dimension, UtexDimension::Tex3D);
        assert_eq!(parsed_vol.layer_count, 4);
        assert_eq!(parsed_vol.mip_count, 2);
        assert_eq!(parsed_vol.mips.len(), 6);
        assert_eq!(parsed_vol.subresource(3, 0).unwrap().data[0], 13);
        assert_eq!(parsed_vol.subresource(1, 1).unwrap().data[0], 101);
        assert!(parsed_vol.subresource(2, 1).is_none());
    }

    #[test]
    fn utex_round_trips_mip_chain_and_sampler_metadata() {
        let m0 = vec![0xAAu8; UtexFormat::Astc4x4.expected_byte_len(16, 16)];
        let m1 = vec![0xBBu8; UtexFormat::Astc4x4.expected_byte_len(8, 8)];
        let m2 = vec![0xCCu8; UtexFormat::Astc4x4.expected_byte_len(4, 4)];
        let raw = encode_mips(
            UtexFormat::Astc4x4,
            false,
            16,
            16,
            1,
            2,
            &[(16, 16, &m0[..]), (8, 8, &m1[..]), (4, 4, &m2[..])],
        )
        .unwrap();

        let parsed = decode(&raw).unwrap();
        assert_eq!(parsed.format, UtexFormat::Astc4x4);
        assert!(!parsed.srgb);
        assert_eq!((parsed.width, parsed.height), (16, 16));
        assert_eq!(parsed.wrap_mode, 1);
        assert_eq!(parsed.filter_mode, 2);
        assert_eq!(parsed.mips.len(), 3);
        assert_eq!((parsed.mips[0].width, parsed.mips[0].height), (16, 16));
        assert_eq!(parsed.mips[0].data, m0);
        assert_eq!((parsed.mips[1].width, parsed.mips[1].height), (8, 8));
        assert_eq!(parsed.mips[1].data, m1);
        assert_eq!((parsed.mips[2].width, parsed.mips[2].height), (4, 4));
        assert_eq!(parsed.mips[2].data, m2);
    }

    #[test]
    fn utex_rejects_v2_header_mismatched_length_or_bad_mips() {
        assert!(encode(UtexFormat::Etc2Rgb8, true, 8, 8, &[0u8; 4]).is_err());
        assert!(encode_mips::<&[u8]>(UtexFormat::Rgba8, true, 4, 4, 0, 1, &[]).is_err());
        let mut raw = encode(
            UtexFormat::Etc2Rgb8,
            true,
            4,
            4,
            &vec![0u8; UtexFormat::Etc2Rgb8.expected_byte_len(4, 4)],
        )
        .unwrap();
        // Stale v2 must be rejected cleanly.
        raw[4] = 2;
        raw[5] = 0;
        let err = decode(&raw).unwrap_err().to_string();
        assert!(err.contains("version 2"), "unexpected error: {err}");
        assert!(decode_to_rgba8(UtexFormat::Etc2Rgb8, 8, 8, &[0u8; 4]).is_err());
        assert!(decode_to_rgba8(UtexFormat::Etc2Rgba8, u32::MAX, u32::MAX, &[]).is_err());
        assert!(encode(UtexFormat::Rgba8, true, u32::MAX, u32::MAX, &[]).is_err());
    }

    #[test]
    fn utex_v3_round_trips_and_decodes_desktop_bcn_formats() {
        for (fmt, srgb) in [
            (UtexFormat::Bc1, true),
            (UtexFormat::Bc3, true),
            (UtexFormat::Bc7, false),
            (UtexFormat::Bc4, false),
            (UtexFormat::Bc5, false),
        ] {
            let block_len = fmt.expected_byte_len(4, 4);
            let mut block = vec![0u8; block_len];
            if fmt == UtexFormat::Bc7 {
                block[0] = 0x40; // valid mode 6 BC7 block
            }
            let encoded = encode_layered(
                fmt,
                srgb,
                UtexDimension::Tex2D,
                4,
                4,
                1,
                1,
                0,
                0,
                0,
                1,
                &[(4, 4, block.clone())],
            )
            .expect("encode BCn utex");
            let decoded = decode(&encoded).expect("decode BCn utex");
            assert_eq!(decoded.format, fmt);
            assert_eq!(decoded.srgb, srgb);
            assert_eq!(decoded.blocks(), block.as_slice());
            let rgba = decode_to_rgba8(fmt, 4, 4, decoded.blocks()).expect("decode BCn to rgba8");
            assert_eq!(rgba.len(), 4 * 4 * 4);
        }
    }

    #[test]
    fn gpu_packet_format_round_trips_compressed_and_float_formats() {
        for (fmt, srgb) in [
            (UtexFormat::Bc1, true),
            (UtexFormat::Bc1, false),
            (UtexFormat::Bc3, true),
            (UtexFormat::Bc3, false),
            (UtexFormat::Bc4, false),
            (UtexFormat::Bc5, false),
            (UtexFormat::Bc7, true),
            (UtexFormat::Bc7, false),
            (UtexFormat::Etc2Rgb8, true),
            (UtexFormat::Etc2Rgb8, false),
            (UtexFormat::Etc2Rgba8, true),
            (UtexFormat::Etc2Rgba8, false),
            (UtexFormat::Astc4x4, true),
            (UtexFormat::Astc4x4, false),
            (UtexFormat::Astc6x6, true),
            (UtexFormat::Astc6x6, false),
            (UtexFormat::Astc8x8, true),
            (UtexFormat::Astc8x8, false),
            (UtexFormat::AstcHdr4x4, false),
            (UtexFormat::AstcHdr6x6, false),
            (UtexFormat::AstcHdr8x8, false),
            (UtexFormat::Rgba16F, false),
            (UtexFormat::Rgba32F, false),
        ] {
            let code = fmt.to_gpu_packet_format(srgb);
            assert_eq!(UtexFormat::from_gpu_packet_format(code), Some((fmt, srgb)));
        }
        assert_eq!(UtexFormat::Rgba8.to_gpu_packet_format(true), 0);
        assert_eq!(UtexFormat::Rgba8.to_gpu_packet_format(false), 1);
    }

    #[test]
    fn utz1_compress_envelope_round_trips_and_rejects_corrupt_header() {
        let pixels = vec![0xABu8; 64 * 64 * 4];
        let raw = encode_layered(
            UtexFormat::Rgba8,
            true,
            UtexDimension::Tex2D,
            64,
            64,
            1,
            1,
            1,
            1,
            1,
            1,
            &[(64, 64, pixels.as_slice())],
        )
        .unwrap();
        let compressed = compress_envelope(raw.clone());
        assert_eq!(&compressed[..4], UTEX_LZ4_MAGIC);
        assert!(compressed.len() < raw.len() / 10);
        assert!(is_utex(&compressed));

        let decoded = decode(&compressed).unwrap();
        assert_eq!(decoded.width, 64);
        assert_eq!(decoded.height, 64);
        assert_eq!(decoded.format, UtexFormat::Rgba8);
        assert_eq!(decoded.mips.len(), 1);
        assert_eq!(decoded.mips[0].data, pixels);

        // Corrupt uncompressed size smaller than header is rejected.
        let mut bad = Vec::new();
        bad.extend_from_slice(UTEX_LZ4_MAGIC);
        bad.extend_from_slice(&4u32.to_le_bytes());
        assert!(decode(&bad).is_err());

        // Non-UTEX inner payload is rejected even if LZ4 decompresses.
        let garbage = lz4_flex::block::compress(&vec![0u8; 64]);
        let mut bad_magic = Vec::new();
        bad_magic.extend_from_slice(UTEX_LZ4_MAGIC);
        bad_magic.extend_from_slice(&64u32.to_le_bytes());
        bad_magic.extend_from_slice(&garbage);
        assert!(decode(&bad_magic).is_err());
    }
}
