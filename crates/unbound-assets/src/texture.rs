//! The texture importer: decodes an image and applies `TextureImporter` settings the way Unity's
//! importer does, producing the mip chain the GPU texture is created from.
//!
//! Processing order (as in Unity): decode → alpha source → alpha-is-transparency dilation →
//! non-power-of-two scaling → max-size clamp → vertical flip → mipmaps.
//!
//! **Row order.** Unity stores textures bottom-up: row 0 of every mip level is the *bottom* row of
//! the image, so `GetPixel(0, 0)` and UV `(0, 0)` are the bottom-left corner, and sprite rects are
//! measured from the bottom-left. [`ImportedTexture`] keeps that order; a renderer that expects
//! top-down rows either flips the data or samples with `v' = 1 - v`.
//!
//! Block compression ([`bcn`]): on the Standalone target a 2D texture of power-of-two size is
//! stored in the format the Editor picks ([`ImportedTexture::blocks`]), and its pixels are what
//! those blocks decode to. Unmeasured ASTC profiles, crunch and other unmeasured cases keep
//! their pixels uncompressed. Cubemaps are imported as their six faces ([`ImportedTexture::layers`]);
//! Texture2DArray and Texture3D shapes as the cells of their flipbook (`flipbookColumns` x
//! `flipbookRows`), each slice processed like a 2D texture of the cell's size.
use crate::{
    Importer, asset_name,
    meta::{boolean, float, importer, int},
    sprite::{self, SpriteDef, SpriteSettings},
};
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use std::{path::Path, sync::OnceLock};
use unbound_yaml::Value;

/// The TextureImporter's serialized version in the 6000.0 Editor's .meta files
/// (`crate::new_meta`).
pub(crate) const CURRENT_SERIALIZED_VERSION: i64 = 13;
/// `TextureImporter.serializedVersion` from which per-platform `platformSettings` replaced the
/// top-level legacy format, max-size, and compression fields.
const PLATFORM_SETTINGS_SERIALIZED_VERSION: i64 = 4;

/// File extensions Unity's TextureImporter handles that this importer decodes.
pub const EXTENSIONS: &[&str] = &[
    "png", "jpg", "jpeg", "tga", "bmp", "gif", "psd", "tif", "tiff", "hdr", "exr",
];

/// Prefix of every Git LFS v1 pointer file (`https://github.com/git-lfs/git-lfs/blob/main/docs/spec.md`).
pub const GIT_LFS_POINTER_PREFIX: &[u8] = b"version https://git-lfs.github.com/spec/v1";

/// Maximum byte length of a Git LFS v1 pointer file per the Git LFS specification.
const GIT_LFS_POINTER_MAX_BYTES: u64 = 1024;

/// Header read size covering [`GIT_LFS_POINTER_PREFIX`] plus `\r\n` (44 bytes) and the 18-byte TGA
/// header check.
const IMAGE_HEADER_PROBE_BYTES: usize = 44;

/// Classification of an image file's header without decoding pixels.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ImageHeaderKind {
    /// Recognized image container magic (or valid-length TGA / IFF / PICT header).
    Valid,
    /// Unpulled Git LFS v1 pointer stub (`version https://git-lfs.github.com/spec/v1`).
    GitLfsPointer,
    /// Empty, unreadable, or unrecognized image header.
    Invalid,
}

/// Typed error returned when a texture source file is an unpulled Git LFS v1 pointer stub.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct GitLfsPointerError;

impl std::fmt::Display for GitLfsPointerError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("file is an unpulled Git LFS pointer (run `git lfs pull`)")
    }
}

impl std::error::Error for GitLfsPointerError {}

fn has_git_lfs_pointer_header(head: &[u8], file_len: u64) -> bool {
    if file_len > GIT_LFS_POINTER_MAX_BYTES {
        return false;
    }
    let Some(rest) = head.strip_prefix(GIT_LFS_POINTER_PREFIX) else {
        return false;
    };
    rest.starts_with(b"\n") || rest.starts_with(b"\r\n")
}

/// Returns `true` when `bytes` is a Git LFS v1 pointer stub rather than image data.
pub fn is_git_lfs_pointer(bytes: &[u8]) -> bool {
    has_git_lfs_pointer_header(bytes, bytes.len() as u64)
}

/// Returns `true` when `err` (or any source in its chain) is [`GitLfsPointerError`].
pub fn is_git_lfs_pointer_error(err: &anyhow::Error) -> bool {
    err.chain().any(|cause| cause.is::<GitLfsPointerError>())
}

/// Lightweight header inspection for image files imported by `TextureImporter`: opens `path` once,
/// reads at most 44 bytes, and classifies valid image headers, unpulled Git LFS v1 pointer stubs,
/// and empty/unrecognized headers without decoding pixels. Invalid source images import as
/// `DefaultAsset` in Unity 6000.0.71f1 (`tests/projects/maintypeunloaded` `Corrupt.png`). Any
/// recognized image container magic is accepted regardless of file extension (matching `decode`,
/// which sniffs content first for e.g. JPEGs saved with a `.png` extension).
pub fn inspect_image_header(path: &Path) -> ImageHeaderKind {
    use std::io::Read;
    let Ok(mut file) = std::fs::File::open(path) else {
        return ImageHeaderKind::Invalid;
    };
    let file_len = file.metadata().map_or(u64::MAX, |m| m.len());
    let mut buf = [0u8; IMAGE_HEADER_PROBE_BYTES];
    let mut n = 0;
    while n < buf.len() {
        let Ok(read) = file.read(&mut buf[n..]) else {
            return ImageHeaderKind::Invalid;
        };
        if read == 0 {
            break;
        }
        n += read;
    }
    if n == 0 {
        return ImageHeaderKind::Invalid;
    }
    let head = &buf[..n];
    if has_git_lfs_pointer_header(head, file_len) {
        return ImageHeaderKind::GitLfsPointer;
    }
    if has_recognized_image_magic(head) {
        return ImageHeaderKind::Valid;
    }
    let ext = path
        .extension()
        .and_then(|e| e.to_str())
        .map(str::to_ascii_lowercase)
        .unwrap_or_default();
    match ext.as_str() {
        "tga" if n >= 18 => ImageHeaderKind::Valid,
        "iff" | "pict" => ImageHeaderKind::Valid,
        _ => ImageHeaderKind::Invalid,
    }
}

/// Lightweight header check for image files imported by `TextureImporter`: returns `true` when
/// [`inspect_image_header`] classifies `path` as [`ImageHeaderKind::Valid`].
pub fn has_valid_image_header(path: &Path) -> bool {
    inspect_image_header(path) == ImageHeaderKind::Valid
}

fn has_recognized_image_magic(head: &[u8]) -> bool {
    head.starts_with(b"\x89PNG\r\n\x1a\n")
        || head.starts_with(&[0xFF, 0xD8, 0xFF])
        || head.starts_with(b"GIF87a")
        || head.starts_with(b"GIF89a")
        || head.starts_with(b"BM")
        || head.starts_with(b"II*\0")
        || head.starts_with(b"MM\0*")
        || head.starts_with(b"8BPS")
        || head.starts_with(&[0x76, 0x2F, 0x31, 0x01])
        || head.starts_with(b"#?RADIANCE")
        || head.starts_with(b"#?RGBE")
        || head.starts_with(b"FORM")
}

/// The fileID of the Texture2D object of an imported texture.
pub const TEXTURE_FILE_ID: i64 = 2_800_000;

/// `textureType`. Pre-5.5 types without a modern equivalent (Advanced, Reflection, `-1`) read as
/// [`TextureType::Default`].
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum TextureType {
    Default,
    NormalMap,
    /// "Editor GUI and Legacy GUI".
    Gui,
    Sprite,
    Cursor,
    Cookie,
    Lightmap,
    SingleChannel,
    Shadowmask,
    DirectionalLightmap,
}

impl TextureType {
    pub fn from_meta(value: i64) -> Self {
        match value {
            1 => Self::NormalMap,
            2 => Self::Gui,
            4 => Self::Cookie,
            6 => Self::Lightmap,
            7 => Self::Cursor,
            8 => Self::Sprite,
            10 => Self::SingleChannel,
            11 => Self::Shadowmask,
            12 => Self::DirectionalLightmap,
            _ => Self::Default,
        }
    }

    /// Types whose sampler defaults to clamping and that are never rescaled to a power of two.
    fn is_ui(self) -> bool {
        matches!(self, Self::Sprite | Self::Gui | Self::Cursor)
    }
}

/// `textureShape`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum TextureShape {
    Texture2D,
    Cube,
    Texture2DArray,
    Texture3D,
}

/// `alphaUsage` (`TextureImporter.alphaSource`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum AlphaSource {
    None,
    FromInput,
    FromGrayScale,
}

/// `nPOTScale`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum NpotScale {
    None,
    ToNearest,
    ToLarger,
    ToSmaller,
}

/// `resizeAlgorithm` of a platform setting: the filter used to fit `maxTextureSize`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum ResizeAlgorithm {
    Mitchell,
    Bilinear,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum WrapMode {
    Repeat,
    Clamp,
    Mirror,
    MirrorOnce,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum FilterMode {
    Point,
    Bilinear,
    Trilinear,
}

/// The pixel format of the imported data.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum TextureFormat {
    /// 8-bit RGBA; colour channels are sRGB-encoded when [`ImportedTexture::srgb`].
    Rgba8,
    /// 32-bit float RGBA, little-endian (HDR/EXR sources); always linear.
    Rgba32F,
}

impl TextureFormat {
    pub fn bytes_per_pixel(self) -> usize {
        match self {
            Self::Rgba8 => 4,
            Self::Rgba32F => 16,
        }
    }
}

/// The `TextureImporter` settings that affect the imported data, read from a `.meta`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct TextureSettings {
    pub texture_type: TextureType,
    pub shape: TextureShape,
    /// For [`TextureType::SingleChannel`]: 0 alpha (Unity makes an Alpha8 texture), 1 red (R8,
    /// or BC4 compressed). The imported data stays RGBA ([`ImportedTexture::reported_format`]
    /// names the format, [`ImportedTexture::gpu_channel`] what the GPU samples).
    pub single_channel_component: i32,
    /// Colour data is sRGB (`sRGBTexture`, formerly `!linearTexture`). Normal maps never are.
    pub srgb: bool,
    /// The `.meta`'s own sRGB flag, which normal maps keep (on) too.
    #[serde(default)]
    pub srgb_flag: bool,
    /// In the measured import profile, compressed automatic Single Channel red mips use the authored
    /// colour-space flag while their GPU format stays linear.
    #[serde(default)]
    pub single_channel_mip_srgb: bool,
    /// Byte fallback for an ineligible compressed size: Some(true) keeps RGBA32, Some(false)
    /// keeps RGB24. None keeps the selected compressed or float representation.
    #[serde(default)]
    pub compressed_fallback_alpha: Option<bool>,
    /// Set by the importer in a gamma-space project: HDR colour is stored gamma-encoded.
    #[serde(default)]
    pub gamma_hdr: bool,
    /// The measured Android 2D colour compression path stores HDR radiance as RGBM bytes.
    #[serde(default)]
    pub rgbm_encoding: bool,
    /// Set by the importer: how the build target stores this texture's HDR radiance when it is
    /// a lightmap or an HDR cubemap ([`unbound_compat::LightingEncodings`]).
    #[serde(default)]
    pub hdr_encoding: unbound_compat::HdrEncoding,
    /// Set by the importer for a build target whose normal maps are encoded XYZ (what
    /// `UNITY_NO_DXT5nm` shaders read) instead of DXT5nm (1, y, y, x).
    #[serde(default)]
    pub normal_maps_xyz: bool,
    pub alpha_source: AlphaSource,
    pub alpha_is_transparency: bool,
    /// The effective maximum size for the build target.
    pub max_size: u32,
    pub resize_algorithm: ResizeAlgorithm,
    /// Effective NPOT scaling: always `None` for sprites and GUI textures.
    pub npot_scale: NpotScale,
    pub mipmaps: bool,
    /// `mipMapMode`: 0 box, 1 Kaiser.
    pub mip_filter: i32,
    /// `borderMipMap`.
    #[serde(default)]
    pub border_mipmap: bool,
    /// `fadeOut`: the mip levels where fading to gray starts and ends.
    #[serde(default)]
    pub mip_fade: Option<(i32, i32)>,
    /// `mipMapsPreserveCoverage`: the `alphaTestReferenceValue` whose coverage the mips keep.
    #[serde(default)]
    pub preserve_coverage: Option<f32>,
    /// A normal map made from the image's height ("Create from Grayscale"): `heightScale` and
    /// `normalMapFilter` (0 standard, 1 Sobel).
    #[serde(default)]
    pub normal_from_height: Option<(f32, i32)>,
    /// `flipGreenChannel` of a normal map.
    #[serde(default)]
    pub flip_green: bool,
    /// Whether the chosen target format stores alpha (`None`: automatic). A negotiated RGBA
    /// fallback also sets this flag. With an alpha-less "Alpha Source: None", only an automatic
    /// format drops the input alpha.
    #[serde(default)]
    pub format_alpha: Option<bool>,
    pub is_readable: bool,
    pub wrap_u: WrapMode,
    pub wrap_v: WrapMode,
    pub wrap_w: WrapMode,
    pub filter: FilterMode,
    pub aniso: i32,
    pub mip_bias: f32,
    pub sprite: SpriteSettings,
    /// `generateCubemap` (a Cube shape's layout): 6 auto, 5 full cubemap, 2 cylindrical, 1 sphere.
    pub cubemap_layout: i32,
    /// `cubemapConvolution`: 0 none, 1 specular (glossy reflection), 2 diffuse.
    pub cubemap_convolution: i32,
    /// `flipbookColumns`, `flipbookRows`: the cells of a Texture2DArray or Texture3D shape.
    #[serde(default = "one_by_one")]
    pub flipbook: (u32, u32),
    /// The build target keeps the pixels as they are: an uncompressed format (RGBA32, ...), or
    /// compression off. Such a texture is never block-compressed.
    #[serde(default)]
    pub uncompressed: bool,
    /// The build target's explicit TextureImporterFormat (`None`: automatic).
    #[serde(default)]
    pub explicit_format: Option<i64>,
    /// The build target's `textureCompression` for an automatic format: 0 none, 1 normal, 2 high,
    /// 3 low quality.
    #[serde(default)]
    pub compression: i32,
    /// The selected platform's `compressionQuality`, clamped to Unity's 0..100 range.
    #[serde(default = "default_compression_quality")]
    pub compression_quality: i32,
    /// `crunchedCompression` of the build target.
    #[serde(default)]
    pub crunched: bool,
    /// Android's "Split Alpha Channel" (`allowsAlphaSplitting`) of the build target.
    #[serde(default)]
    pub split_alpha: bool,
    /// `pSDRemoveMatte`: take Photoshop's white matte out of a flattened image with transparency.
    #[serde(default)]
    pub remove_matte: bool,
    /// `ignorePngGamma`: a PNG's gamma (its gAMA chunk) is left out ([`png_gamma_exponent`]).
    #[serde(default)]
    pub ignore_png_gamma: bool,
    /// `ignoreMipmapLimit`: the quality level's texture mipmap limit leaves the texture whole.
    #[serde(default)]
    pub ignore_mipmap_limit: bool,
}

fn default_compression_quality() -> i32 {
    50
}

fn one_by_one() -> (u32, u32) {
    (1, 1)
}

impl Default for TextureSettings {
    fn default() -> Self {
        Self::read(&Value::Null, "Standalone")
    }
}

impl TextureSettings {
    /// Resolves the target's HDR radiance encoding for this texture: lightmaps follow
    /// `lighting.lightmap`, non-normal cubemaps follow `lighting.cubemap`, and explicit formats
    /// or other texture types remain `HdrEncoding::Native`.
    pub fn resolve_hdr_encoding(
        &self,
        lighting: unbound_compat::LightingEncodings,
    ) -> unbound_compat::HdrEncoding {
        match self.texture_type {
            _ if self.explicit_format.is_some() => unbound_compat::HdrEncoding::Native,
            TextureType::Lightmap => lighting.lightmap,
            TextureType::NormalMap => unbound_compat::HdrEncoding::Native,
            _ if self.shape == TextureShape::Cube => lighting.cubemap,
            _ => unbound_compat::HdrEncoding::Native,
        }
    }

    /// Reads the settings of a `.meta` (any layout from Unity 5.x on), with Unity's defaults for
    /// missing fields. `build_target` selects the platform override (`Standalone`, `Android`,
    /// `iPhone`, ...) applied when that platform is `overridden`.
    /// The settings a `.meta` gives the import, as a release outside the measured families reads
    /// them ([`Self::read_measured`]).
    pub fn read(meta: &Value, build_target: &str) -> Self {
        Self::read_measured(meta, build_target, false)
    }

    /// The settings a `.meta` gives the import; `oldest_measured`: the release reads a section of
    /// no serialized version as its measured family does ([`platform_compression`]).
    pub fn read_measured(meta: &Value, build_target: &str, oldest_measured: bool) -> Self {
        let imp = importer(meta, "TextureImporter");
        let texture_type = TextureType::from_meta(int(imp, "textureType").unwrap_or(0));
        let shape = match int(imp, "textureShape").unwrap_or(1) {
            2 => TextureShape::Cube,
            4 => TextureShape::Texture2DArray,
            8 => TextureShape::Texture3D,
            _ => TextureShape::Texture2D,
        };
        let alpha_source = alpha_source_of(imp);
        let platform = resolve_platform_settings(imp, build_target, alpha_source, oldest_measured);
        let srgb_flag = match boolean(imp, "mipmaps.sRGBTexture") {
            Some(srgb) => srgb,
            None => !boolean(imp, "mipmaps.linearTexture").unwrap_or(false),
        };
        let srgb = srgb_flag && texture_type != TextureType::NormalMap
            // A cookie is one (alpha) channel, which no sRGB decode applies to; a Single Channel
            // texture of an automatic format stays linear even when marked sRGB (R8_UNorm in the
            // Unity 6000.0.71f1 Editor, tests/projects/urp texture-samples.jsonl SingleRedSrgb;
            // explicit formats are unmeasured and keep the setting).
            && texture_type != TextureType::Cookie
            && !(texture_type == TextureType::SingleChannel
                && platform.explicit_format.is_none());
        let npot_scale = if texture_type.is_ui() {
            NpotScale::None
        } else {
            match int(imp, "nPOTScale").unwrap_or(1) {
                0 => NpotScale::None,
                2 => NpotScale::ToLarger,
                3 => NpotScale::ToSmaller,
                _ => NpotScale::ToNearest,
            }
        };
        let max_size = platform.max_size;
        let resize_algorithm = platform.resize_algorithm;
        let uncompressed = platform.uncompressed;
        let compression = platform.compression;
        let crunched = platform.crunched;
        let compression_quality = platform.compression_quality;
        let split_alpha = platform.split_alpha;
        let format_alpha = platform.explicit_format.map(format_has_alpha);
        let normal_map = texture_type == TextureType::NormalMap;

        // Sampler state. `-1` (and `-100` for the mip bias) mean "the type's default". Settings of
        // their own serialized version (2 and later) hold a wrap key per axis; settings without one
        // are of version 1, whose `wrapMode` is every axis's and whose per-axis keys are not read.
        // A wrap neither holds reads Repeat whatever the type in a section of the release's
        // serialized version or of none (matches the Unity 6000.0.71f1 Editor,
        // tests/projects/importermeta change.GuiNoWrap, tests/projects/spritemeta texture/KeepWrap*,
        // Bare, CurrentWrap*), the type's default in a section of an older version (not measured).
        let versioned = matches!(imp.get("textureSettings"), Some(map) if map.get("serializedVersion").is_some());
        let wrap = |key: &str| -> WrapMode {
            let value = if versioned {
                int(imp, &format!("textureSettings.{key}"))
                    .or_else(|| int(imp, "textureSettings.wrapMode"))
            } else {
                int(imp, "textureSettings.wrapMode")
            };
            let older =
                int(imp, "serializedVersion").is_some_and(|v| v < CURRENT_SERIALIZED_VERSION);
            match value.unwrap_or(if older { -1 } else { 0 }) {
                0 => WrapMode::Repeat,
                1 => WrapMode::Clamp,
                2 => WrapMode::Mirror,
                3 => WrapMode::MirrorOnce,
                _ if texture_type.is_ui() => WrapMode::Clamp,
                _ => WrapMode::Repeat,
            }
        };
        // A Cube shape clamps on every axis, whatever its wrap settings say (a Repeat meta
        // imports as Clamp, Clamp, Clamp in the 6000.0 Editor: tests/projects/texturearrays).
        let wrap = |key: &str| {
            if shape == TextureShape::Cube {
                WrapMode::Clamp
            } else {
                wrap(key)
            }
        };
        let filter = match int(imp, "textureSettings.filterMode").unwrap_or(-1) {
            0 => FilterMode::Point,
            2 => FilterMode::Trilinear,
            _ => FilterMode::Bilinear,
        };
        let aniso = match int(imp, "textureSettings.aniso").unwrap_or(-1) {
            a if a < 0 => 1,
            a => a.min(16) as i32,
        };
        let mip_bias = match float(imp, "textureSettings.mipBias") {
            Some(b) if b != -1.0 && b != -100.0 => b,
            _ => 0.0,
        };

        TextureSettings {
            texture_type,
            shape,
            single_channel_component: int(imp, "singleChannelComponent").unwrap_or(0) as i32,
            srgb,
            srgb_flag,
            single_channel_mip_srgb: false,
            compressed_fallback_alpha: None,
            gamma_hdr: false,
            rgbm_encoding: false,
            hdr_encoding: unbound_compat::HdrEncoding::Native,
            normal_maps_xyz: false,
            alpha_source,
            alpha_is_transparency: boolean(imp, "alphaIsTransparency").unwrap_or(false),
            max_size,
            resize_algorithm,
            npot_scale,
            mipmaps: boolean(imp, "mipmaps.enableMipMap").unwrap_or(true),
            mip_filter: int(imp, "mipmaps.mipMapMode").unwrap_or(0) as i32,
            border_mipmap: boolean(imp, "mipmaps.borderMipMap").unwrap_or(false),
            mip_fade: boolean(imp, "mipmaps.fadeOut").unwrap_or(false).then(|| {
                (
                    int(imp, "mipmaps.mipMapFadeDistanceStart").unwrap_or(1) as i32,
                    int(imp, "mipmaps.mipMapFadeDistanceEnd").unwrap_or(3) as i32,
                )
            }),
            preserve_coverage: boolean(imp, "mipmaps.mipMapsPreserveCoverage")
                .unwrap_or(false)
                .then(|| float(imp, "mipmaps.alphaTestReferenceValue").unwrap_or(0.5)),
            normal_from_height: (normal_map
                && boolean(imp, "bumpmap.convertToNormalMap").unwrap_or(false))
            .then(|| {
                (
                    float(imp, "bumpmap.heightScale").unwrap_or(0.25),
                    int(imp, "bumpmap.normalMapFilter").unwrap_or(0) as i32,
                )
            }),
            flip_green: normal_map && boolean(imp, "bumpmap.flipGreenChannel").unwrap_or(false),
            format_alpha,
            is_readable: boolean(imp, "isReadable").unwrap_or(false),
            // A .meta written before the setting's rename keeps its former name.
            ignore_mipmap_limit: boolean(imp, "ignoreMipmapLimit")
                .or_else(|| boolean(imp, "ignoreMasterTextureLimit"))
                .unwrap_or(false),
            wrap_u: wrap("wrapU"),
            wrap_v: wrap("wrapV"),
            wrap_w: wrap("wrapW"),
            filter,
            aniso,
            mip_bias,
            sprite: SpriteSettings::read(imp, texture_type == TextureType::Sprite),
            cubemap_layout: int(imp, "generateCubemap").unwrap_or(6) as i32,
            cubemap_convolution: int(imp, "cubemapConvolution").unwrap_or(0) as i32,
            flipbook: (
                int(imp, "flipbookColumns").unwrap_or(1).max(1) as u32,
                int(imp, "flipbookRows").unwrap_or(1).max(1) as u32,
            ),
            uncompressed,
            explicit_format: platform.explicit_format,
            compression,
            compression_quality,
            crunched,
            split_alpha,
            remove_matte: boolean(imp, "pSDRemoveMatte").unwrap_or(false),
            ignore_png_gamma: boolean(imp, "ignorePngGamma").unwrap_or(false),
        }
    }

    fn output_format(&self, source: TextureFormat) -> TextureFormat {
        if self.compressed_fallback_alpha.is_some() {
            TextureFormat::Rgba8
        } else {
            source
        }
    }

    /// A stable hash of the settings, for callers that key derived data on them.
    pub fn hash(&self) -> u64 {
        let bytes = postcard::to_allocvec(self).expect("settings serialize");
        let hash = blake3::hash(&bytes);
        u64::from_le_bytes(hash.as_bytes()[..8].try_into().unwrap())
    }
}

fn alpha_source_of(imp: &Value) -> AlphaSource {
    match int(imp, "alphaUsage") {
        Some(0) => AlphaSource::None,
        Some(2) => AlphaSource::FromGrayScale,
        Some(_) => AlphaSource::FromInput,
        None if boolean(imp, "grayScaleToAlpha") == Some(true) => AlphaSource::FromGrayScale,
        None => AlphaSource::FromInput,
    }
}

/// Resolved per-target platform import parameters.
struct ResolvedPlatformSettings {
    max_size: u32,
    resize_algorithm: ResizeAlgorithm,
    explicit_format: Option<i64>,
    compression: i32,
    compression_quality: i32,
    crunched: bool,
    split_alpha: bool,
    uncompressed: bool,
}

/// Looks up the overridden `build_target` entry and the `DefaultTexturePlatform` entry in
/// `platformSettings` (or legacy `buildTargetSettings`).
fn find_platform_entries<'a>(
    imp: &'a Value,
    build_target: &str,
) -> (Option<&'a Value>, Option<&'a Value>) {
    let entries = imp
        .get("platformSettings")
        .or_else(|| imp.get("buildTargetSettings"))
        .and_then(Value::as_seq)
        .unwrap_or_default();
    let entry = |target: &str, require_override: bool| {
        entries.iter().find(|e| {
            e.get("buildTarget").and_then(Value::as_str) == Some(target)
                // `buildTargetSettings` (pre-5.5) lists only overridden targets.
                && (!require_override || boolean(e, "overridden").unwrap_or(true))
        })
    };
    (
        entry(build_target, true),
        entry("DefaultTexturePlatform", false),
    )
}

/// Whether the importer section uses `platformSettings` (`serializedVersion >= 4`) rather than the
/// pre-5.5 top-level format/size/compression fields.
fn uses_platform_settings(imp: &Value) -> bool {
    int(imp, "serializedVersion").is_some_and(|v| v >= PLATFORM_SETTINGS_SERIALIZED_VERSION)
}

/// Whether a `TextureImporterFormat` value represents a block-compressed format (DXT, BC4-7,
/// PVRTC, ETC/EAC, ATC, ASTC, and their crunched forms).
fn is_compressed_format(format: i64) -> bool {
    matches!(format, 10 | 12 | 24..=61 | 64..=71)
}

/// Whether a legacy `TextureImporterFormat` value enables crunch compression.
fn is_crunched_legacy_format(format: i64) -> bool {
    matches!(format, -5 | 28 | 29 | 64 | 65)
}

/// Resolves the platform settings for `build_target`.
///
/// For `serializedVersion >= 4`, an overridden entry for `build_target` takes precedence; otherwise
/// `DefaultTexturePlatform` is used (synthesized at Unity's defaults: `maxTextureSize = 2048`,
/// `resizeAlgorithm = Mitchell`, `textureFormat = Automatic`, `textureCompression = Compressed`,
/// `compressionQuality = 50`, `crunchedCompression = false` when absent from `platformSettings`).
/// Top-level legacy fields (`maxTextureSize`, `compressionQuality`, `textureFormat`) are only
/// applied to the default platform when their corresponding `*Set` flag is nonzero (matching the
/// Unity 6000.0.71f1 Editor, `tests/projects/textureemptyplatform`).
///
/// For older or unversioned sections, missing platform entries fall back to the top-level keys; a
/// section of no serialized version without a matching platform entry reads uncompressed in
/// measured families (`oldest_measured`, `tests/projects/spritemeta`).
fn resolve_platform_settings(
    imp: &Value,
    build_target: &str,
    alpha_source: AlphaSource,
    oldest_measured: bool,
) -> ResolvedPlatformSettings {
    let (overridden, default_entry) = find_platform_entries(imp, build_target);
    let modern = uses_platform_settings(imp);

    let (
        mut max_size,
        resize_algorithm,
        mut explicit_format,
        mut compression,
        mut compression_quality,
        mut crunched,
        split_alpha,
    ) = if modern {
        let chosen = overridden.or(default_entry);
        let mut max_size = chosen
            .and_then(|e| int(e, "maxTextureSize"))
            .unwrap_or(2048);
        let resize_algorithm = match chosen.and_then(|e| int(e, "resizeAlgorithm")) {
            Some(1) => ResizeAlgorithm::Bilinear,
            _ => ResizeAlgorithm::Mitchell,
        };
        let mut explicit_format = chosen
            .and_then(|e| int(e, "textureFormat"))
            .filter(|&f| f >= 0);
        let mut compression = chosen
            .and_then(|e| int(e, "textureCompression"))
            .unwrap_or(1);
        let mut compression_quality = chosen
            .and_then(|e| int(e, "compressionQuality"))
            .unwrap_or(50);
        let mut crunched = chosen
            .and_then(|e| boolean(e, "crunchedCompression"))
            .unwrap_or(false);
        let split_alpha = chosen
            .and_then(|e| boolean(e, "allowsAlphaSplitting"))
            .unwrap_or(false);

        // Legacy top-level setters apply to the default platform only when flagged.
        if overridden.is_none() {
            if boolean(imp, "maxTextureSizeSet") == Some(true)
                && let Some(size) = int(imp, "maxTextureSize")
            {
                max_size = size;
            }
            if boolean(imp, "compressionQualitySet") == Some(true)
                && let Some(quality) = int(imp, "compressionQuality")
            {
                compression_quality = quality;
            }
            if boolean(imp, "textureFormatSet") == Some(true)
                && let Some(old_fmt) = int(imp, "textureFormat")
            {
                explicit_format = None;
                crunched = false;
                match old_fmt {
                    -2 => {
                        explicit_format = Some(if alpha_source == AlphaSource::None {
                            7
                        } else {
                            2
                        });
                    }
                    -1 | -7 => compression = 1,
                    -5 => {
                        compression = 1;
                        crunched = true;
                    }
                    f if is_compressed_format(f) => {
                        compression = if f == 25 { 2 } else { 1 };
                        if is_crunched_legacy_format(f) {
                            crunched = true;
                        }
                    }
                    _ => compression = 0,
                }
            }
        }
        (
            max_size,
            resize_algorithm,
            explicit_format,
            compression,
            compression_quality,
            crunched,
            split_alpha,
        )
    } else {
        let chosen = overridden.or(default_entry);
        let global_max = int(imp, "maxTextureSize").unwrap_or(2048);
        let max_size = chosen
            .and_then(|e| int(e, "maxTextureSize"))
            .unwrap_or(global_max);
        let resize_algorithm = match chosen.and_then(|e| int(e, "resizeAlgorithm")) {
            Some(1) => ResizeAlgorithm::Bilinear,
            _ => ResizeAlgorithm::Mitchell,
        };
        let explicit_format = chosen
            .and_then(|e| int(e, "textureFormat"))
            .or_else(|| int(imp, "textureFormat"))
            .filter(|&f| f >= 0);
        let compression = match chosen {
            Some(entry) => int(entry, "textureCompression")
                .or_else(|| int(imp, "textureCompression"))
                .unwrap_or(1),
            None if oldest_measured && is_oldest_section(imp) => 0,
            None => int(imp, "textureCompression").unwrap_or(1),
        };
        let compression_quality = chosen
            .and_then(|e| int(e, "compressionQuality"))
            .or_else(|| int(imp, "compressionQuality"))
            .unwrap_or(50);
        let crunched = chosen
            .and_then(|e| boolean(e, "crunchedCompression"))
            .or_else(|| boolean(imp, "crunchedCompression"))
            .unwrap_or(false);
        let split_alpha = chosen
            .and_then(|e| boolean(e, "allowsAlphaSplitting"))
            .unwrap_or(false);
        (
            max_size,
            resize_algorithm,
            explicit_format,
            compression,
            compression_quality,
            crunched,
            split_alpha,
        )
    };

    max_size = max_size.clamp(1, 16384);
    compression_quality = compression_quality.clamp(0, 100);
    let uncompressed = match explicit_format {
        Some(format) => !is_compressed_format(format),
        None => compression == 0,
    };

    ResolvedPlatformSettings {
        max_size: max_size as u32,
        resize_algorithm,
        explicit_format,
        compression: compression as i32,
        compression_quality: compression_quality as i32,
        crunched,
        split_alpha,
        uncompressed,
    }
}

/// The build target's explicit TextureImporterFormat; `None` for `Automatic`.
pub fn platform_format(imp: &Value, build_target: &str) -> Option<i64> {
    resolve_platform_settings(imp, build_target, alpha_source_of(imp), false).explicit_format
}

/// Whether a TextureImporterFormat has an alpha channel.
fn format_has_alpha(format: i64) -> bool {
    // Alpha8, ARGB16, RGBA32, ARGB32, DXT5, RGBA16, RGBAHalf, RGBAFloat, BC7, DXT5 crunched,
    // PVRTC RGBA, ETC2 with alpha, ASTC (LDR and HDR), ETC2 RGBA crunched, RGBA64.
    matches!(
        format,
        1 | 2 | 4 | 5 | 12 | 13 | 17 | 20 | 25 | 29 | 31 | 33 | 46 | 47 | 48..=53 | 65..=71 | 74
    )
}

/// Whether a texture section is of the oldest layout: one of no serialized version.
fn is_oldest_section(imp: &Value) -> bool {
    imp.as_map().is_some() && imp.get("serializedVersion").is_none()
}

/// One mip level, rows bottom-up.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct MipLevel {
    pub width: u32,
    pub height: u32,
    #[serde(with = "serde_bytes")]
    pub data: Vec<u8>,
}

/// An imported texture: its mip chain, sampler state and the sprites defined on it.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ImportedTexture {
    /// The Texture2D's name: the file name without extension.
    pub name: String,
    /// Size of the imported texture (mip 0).
    pub width: u32,
    pub height: u32,
    /// Size of the source image, before NPOT scaling and the max-size clamp. Sprite rects in the
    /// `.meta` are in this space.
    pub original_width: u32,
    pub original_height: u32,
    pub format: TextureFormat,
    /// Sample with an sRGB view (only meaningful in a linear-colour-space project).
    pub srgb: bool,
    /// Mip 0 first; a single level when mipmaps are disabled. Rows are bottom-up (see the module
    /// documentation). A cubemap holds each face's chain in turn (+X, -X, +Y, -Y, +Z, -Z), a
    /// Texture2DArray each slice's chain in turn, a Texture3D one level after another, each level
    /// all its depth slices (which halve with the level, at least 1).
    pub mips: Vec<MipLevel>,
    /// Images: 6 for a cubemap, the slices of a Texture2DArray, the depth of a Texture3D, else 1.
    pub layers: u32,
    pub wrap_u: WrapMode,
    pub wrap_v: WrapMode,
    pub wrap_w: WrapMode,
    pub filter: FilterMode,
    pub aniso: i32,
    pub mip_bias: f32,
    /// `Texture2D.isReadable`: CPU access (`GetPixels`) is allowed.
    pub is_readable: bool,
    /// Some pixel is not fully opaque.
    pub has_alpha: bool,
    /// Sprite sub-assets (empty unless the texture type is Sprite).
    pub sprites: Vec<SpriteDef>,
    pub settings: TextureSettings,
    /// [`TextureSettings::hash`].
    pub import_settings_hash: u64,
    /// The texture as the build target stores it, block-compressed ([`storage`]); then
    /// [`ImportedTexture::mips`] holds what the blocks decode to (BC6H and ASTC HDR: floats).
    pub blocks: Option<Blocks>,
    /// Encoded Crunch data; `blocks` contains its transcoded GPU blocks.
    #[serde(default)]
    pub crunched: Option<Crunched>,
    /// The build target stores the pixels uncompressed ([`Storage::Uncompressed`]).
    #[serde(default)]
    pub uncompressed: bool,
    /// Unity's `TextureUsageMode`, which says how shaders decode the texture: 1 a double LDR
    /// lightmap, 2 an RGBM lightmap, 5 RGBM, 7 double LDR (HDR radiance stored as bytes), 3 a
    /// DXT5nm and 4 a plain normal map; 0 otherwise.
    #[serde(default)]
    pub usage_mode: i32,
    /// Why the texture is not stored the way the build target stores it (a compressed format
    /// Unbound does not produce, [`Storage::Unsupported`]; blocks of Unbound's own encoder), for
    /// the warning given when it is loaded.
    #[serde(default)]
    pub approximation: Option<String>,
    /// The mips block-compressed to BC7 for the GPU alone (4x smaller than RGBA8), where the
    /// build target compresses in a format Unbound does not produce (crunch,
    /// unmeasured cases) and the GPU samples BC7; a 2D RGBA8 texture of a size divisible by 4.
    /// Scripts see the uncompressed [`ImportedTexture::mips`].
    pub bc7: Option<Vec<serde_bytes::ByteBuf>>,
    /// The format of a DDS, KTX or ASTC source taken as it is ([`ihv`]) where no block format
    /// says it (ARGB32 texels).
    #[serde(default)]
    pub source_format: Option<i32>,
    /// Auxiliary cache blob key holding CPU-readable `mips` when block-compressed data is stored
    /// in the main entry and `mips` are omitted on disk for fast GPU-only warm loads.
    #[serde(default)]
    pub mips_blob: Option<String>,
    /// Cached mip count per layer when `mips` are offloaded to [`Self::mips_blob`] or decoded
    /// lazily from [`Self::blocks`].
    #[serde(default)]
    pub stored_mip_count: u32,
    /// Whether [`Self::blocks`] stores rows top-down (imported cubemap faces) so on-demand CPU
    /// mip decoding flips rows back to Unity's bottom-up order.
    #[serde(default)]
    pub blocks_top_down: bool,
    /// Target mobile block format whose CPU software encoding was skipped for desktop rendering
    /// (`blocks` is `None` and `mips` holds uncompressed pixels directly). Reported by
    /// [`Self::reported_format`] and lazily encoded on demand if raw blocks are requested.
    #[serde(default)]
    pub deferred_block_format: Option<BlockFormat>,
    /// Target mobile Crunch format whose CPU software encoding was skipped for desktop rendering
    /// (`crunched` and `blocks` are `None` and `mips` holds uncompressed pixels directly).
    #[serde(default)]
    pub deferred_crunch_format: Option<crunch::CrunchFormat>,
}

/// Cache blob kind and format version for offloaded CPU texture mip chains.
pub const TEXTURE_MIPS_BLOB_KIND: &str = "texture-mips";
pub const TEXTURE_MIPS_BLOB_VERSION: u32 = 1;

/// Compact source/import summary stored in the uncompressed cache entry header so
/// `texture-source` queries avoid reading or decompressing the full texture entry.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct TextureSourceHeader {
    pub width: u32,
    pub height: u32,
    pub original_width: u32,
    pub original_height: u32,
    pub has_alpha: bool,
    pub compressed_format: Option<i32>,
}

impl TextureSourceHeader {
    pub fn from_texture(texture: &ImportedTexture) -> Self {
        Self {
            width: texture.width,
            height: texture.height,
            original_width: texture.original_width,
            original_height: texture.original_height,
            has_alpha: texture.has_alpha,
            compressed_format: texture
                .effective_block_format()
                .map(BlockFormat::unity_format),
        }
    }
}

/// An import's block-compressed mip chain.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Blocks {
    pub format: BlockFormat,
    /// Mip 0 first, each level whole 4x4 blocks.
    pub mips: Vec<serde_bytes::ByteBuf>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Crunched {
    pub format: crunch::CrunchFormat,
    pub data: serde_bytes::ByteBuf,
}

/// How the build target stores a texture's data.
#[derive(Debug, Clone, PartialEq)]
pub enum Storage {
    /// Uncompressed: its pixels as they are.
    Uncompressed,
    /// Uncompressed RGBA8, retaining four channels even when every texel is opaque.
    UncompressedRgba,
    /// Block-compressed in this format.
    Blocks(BlockFormat),
    /// A Crunch archive, also retained as ordinary GPU blocks after transcoding.
    Crunched(crunch::CrunchFormat),
    /// A compressed format Unbound does not produce (the reason): the pixels stay uncompressed.
    Unsupported(String),
}

/// The project settings that choose a build target's compressed formats.
#[derive(Debug, Clone, Default, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub struct ProjectCompression {
    /// Each build target's default texture compression format (`TextureCompressionFormat`:
    /// 1 ETC, 2 ETC2, 3 ASTC, 5 DXTC, ...): the first of ProjectSettings'
    /// `m_BuildTargetDefaultTextureCompressionFormat` entry for it.
    pub default_formats: Vec<(String, i32)>,
    #[serde(default)]
    pub encoders: unbound_compat::TextureCompressionRules,
    /// EditorSettings.bc7TextureCompressor: 1 selects ISPC, 0 or 2 selects bc7e.
    #[serde(default)]
    pub bc7_compressor: i32,
}

/// `TextureCompressionFormat.ETC`.
const COMPRESSION_ETC: i32 = 1;
/// `TextureCompressionFormat.ETC2`.
const COMPRESSION_ETC2: i32 = 2;
/// `TextureCompressionFormat.ASTC`.
const COMPRESSION_ASTC: i32 = 3;

impl ProjectCompression {
    /// Reads `ProjectSettings/ProjectSettings.asset` of a project (no entries when missing).
    pub fn read(project: &Path) -> Self {
        let mut out = Self::default();
        out.encoders = std::fs::read_to_string(project.join("ProjectSettings/ProjectVersion.txt"))
            .ok()
            .and_then(|text| {
                text.lines().find_map(|line| {
                    line.strip_prefix("m_EditorVersion: ")
                        .and_then(|v| v.trim().parse().ok())
                })
            })
            .map(unbound_compat::TextureCompressionRules::for_version)
            .unwrap_or_default();
        out.bc7_compressor =
            std::fs::read_to_string(project.join("ProjectSettings/EditorSettings.asset"))
                .ok()
                .and_then(|text| {
                    text.lines().find_map(|line| {
                        line.trim()
                            .strip_prefix("m_Bc7TextureCompressor: ")
                            .and_then(|v| v.parse().ok())
                    })
                })
                .unwrap_or(0);
        let player = std::fs::read_to_string(project.join("ProjectSettings/ProjectSettings.asset"))
            .ok()
            .and_then(|text| unbound_yaml::parse_documents(&text).ok())
            .and_then(|docs| docs.into_iter().next().map(|d| d.body));
        for entry in player
            .as_ref()
            .and_then(|p| p.get("m_BuildTargetDefaultTextureCompressionFormat"))
            .and_then(Value::as_seq)
            .unwrap_or_default()
        {
            let target = entry.get("m_BuildTarget").and_then(Value::as_str);
            // `m_Formats`: little-endian 32-bit values in hex, the first the default; older
            // projects keep one `m_Format`.
            let first = entry
                .get("m_Formats")
                .and_then(Value::as_str)
                .and_then(|hex| hex.get(..8))
                .and_then(|hex| u32::from_str_radix(hex, 16).ok())
                .map(|v| v.swap_bytes() as i32)
                .or_else(|| {
                    entry
                        .get("m_Format")
                        .and_then(Value::as_i64)
                        .map(|v| v as i32)
                });
            if let (Some(target), Some(first)) = (target, first) {
                out.default_formats.push((target.to_string(), first));
            }
        }
        out
    }

    /// The build target's default compression format (Android: ETC when unset, as an empty
    /// list imports in the Unity 6000.0.71f1 Editor).
    fn default_format(&self, build_target: &str) -> Option<i32> {
        self.default_formats
            .iter()
            .find(|(t, _)| t == build_target)
            .map(|(_, f)| *f)
            .or((build_target == "Android").then_some(COMPRESSION_ETC))
    }

    /// What of the settings imports for `build_target` depend on (part of the cache key).
    fn key(&self, build_target: &str) -> String {
        format!(
            "compression{:?}/{:?}/bc7{}",
            self.default_format(build_target),
            self.encoders,
            self.bc7_compressor
        )
    }
}

/// How the Unity 6000.0.71f1 Editor stores an import on the Standalone and Android targets
/// (tests/projects/texturecompression): only 2D textures whose sides are multiples of 4 are
/// compressed, and with mipmaps only when they are also powers of two (20x12 and 30x18 with
/// mips and 2x2 stay uncompressed, automatic or explicit; 64x16, and 20x12 without mips, are
/// compressed). An explicit DXT1, DXT5, BC4, BC5, BC6H or BC7 (Standalone) or ETC_RGB4,
/// ETC2_RGB or ETC2_RGBA8 (Android) is taken as it is.
///
/// Standalone's automatic format with compression on is BC6H for HDR data, BC4 for a Single
/// Channel texture's red (its alpha stays Alpha8), BC7 at High Quality and otherwise DXT1, or
/// DXT5 when a texel is not opaque (a normal map: DXT5 at Normal and Low Quality, BC7 at High;
/// Sprite and GUI textures as Default ones). Compressor quality does not change the DXT and
/// BC4 blocks.
///
/// Android's automatic format follows the project's default compression format at every
/// compression level: ETC gives ETC_RGB4, or ETC2_RGBA8 when a texel is not opaque; ETC2 gives
/// ETC2_RGB or ETC2_RGBA8; normal maps (stored XYZ) are opaque; a Single Channel texture's
/// alpha stays Alpha8 and its red is EAC_R under ETC/ETC2 defaults (or automatic ASTC under ASTC).
/// Explicit EAC_R, EAC_RG and ETC2_RGBA1 overrides compress to those formats with Unbound's own
/// encoders. ETC_RGB4, automatic or explicit, is ETC2_RGB in a linear project when
/// the `.meta`'s sRGB flag is on (normal maps too, whose flag stays on); an explicit one stays
/// uncompressed unless both sides are powers of two (20x12 without mips: RGB24 in Gamma,
/// ETC2_RGB in Linear). Other targets and default formats, automatic ETC_RGB4 at sizes that are
/// not powers of two, arrays, volumes, Crunch-compressed cubemaps and the other texture types are
/// unmeasured. A cubemap's faces are stored as 2D textures of the face size (a float cubemap on
/// Android as a float lightmap). The 6000.0.71f1 profile
/// supports all six square LDR/HDR ASTC footprints and importer quality settings. Android
/// ASTC defaults use 4x4 at High, 8x8 at Low and 6x6 at Normal, including Single Channel
/// textures. ASTC sub-block mips clamp their edges; other releases keep uncompressed storage.
pub fn storage(
    texture: &ImportedTexture,
    build_target: &str,
    project: &ProjectCompression,
    gamma: bool,
) -> Storage {
    let s = &texture.settings;
    let unsupported = |why: &str| Storage::Unsupported(why.to_string());
    let hdr = texture.format == TextureFormat::Rgba32F;
    if let Some(alpha) = s.compressed_fallback_alpha {
        return if alpha {
            Storage::UncompressedRgba
        } else {
            Storage::Uncompressed
        };
    }
    let automatic_astc = || match s.compression {
        2 => BlockFormat::Astc4x4,
        3 => BlockFormat::Astc8x8,
        _ => BlockFormat::Astc6x6,
    };
    if s.uncompressed && s.explicit_format.is_none() {
        return Storage::Uncompressed;
    }
    let android = build_target == "Android";
    let explicit_crunch = s
        .explicit_format
        .and_then(|f| crunch::CrunchFormat::from_unity(f as i32))
        .is_some();
    if (s.crunched || explicit_crunch) && !project.encoders.measured_import_encoders {
        return unsupported("Crunch format selection of this release");
    }
    let format = match s.explicit_format {
        Some(10) => BlockFormat::Bc1,
        Some(12) => BlockFormat::Bc3,
        Some(26) => BlockFormat::Bc4,
        Some(27) => BlockFormat::Bc5,
        Some(24) => BlockFormat::Bc6h,
        Some(25) => BlockFormat::Bc7,
        Some(34) => BlockFormat::Etc1,
        Some(41) => BlockFormat::EacR,
        Some(43) => BlockFormat::EacRg,
        Some(45) => BlockFormat::Etc2Rgb,
        Some(46) => BlockFormat::Etc2Rgba1,
        Some(47) => BlockFormat::Etc2Rgba8,
        Some(48) => BlockFormat::Astc4x4,
        Some(49) => BlockFormat::Astc5x5,
        Some(50) => BlockFormat::Astc6x6,
        Some(51) => BlockFormat::Astc8x8,
        Some(52) => BlockFormat::Astc10x10,
        Some(53) => BlockFormat::Astc12x12,
        Some(f @ 66..=71) => BlockFormat::from_unity_format(f as i32).unwrap(),
        Some(f @ (28 | 29 | 64 | 65)) => {
            crunch::CrunchFormat::from_unity(f as i32).unwrap().blocks()
        }
        Some(_) if s.uncompressed => return Storage::Uncompressed,
        Some(f) => return unsupported(&format!("TextureImporterFormat {f}")),
        None if android && hdr && s.rgbm_encoding => BlockFormat::Etc2Rgba8,
        // A float lightmap or cubemap (High quality encoding) is ASTC HDR whatever the default
        // format: measured at 6x6 for Normal compression (tests/projects/lightmapencoding,
        // Lightmap- and ReflectionCompressed); the other qualities take the block sizes of
        // automatic LDR ASTC (unmeasured).
        None if android
            && hdr
            && (s.texture_type == TextureType::Lightmap || s.shape == TextureShape::Cube) =>
        {
            match s.compression {
                2 => BlockFormat::AstcHdr4x4,
                3 => BlockFormat::AstcHdr8x8,
                _ => BlockFormat::AstcHdr6x6,
            }
        }
        None if android && hdr => return unsupported("HDR textures of the Android target"),
        None if hdr => BlockFormat::Bc6h,
        None => match s.texture_type {
            TextureType::SingleChannel
                if android && project.default_format(build_target) == Some(COMPRESSION_ASTC) =>
            {
                automatic_astc()
            }
            TextureType::SingleChannel if s.single_channel_component == 0 => {
                return Storage::Uncompressed;
            }
            TextureType::SingleChannel if android => match project.default_format(build_target) {
                Some(COMPRESSION_ETC | COMPRESSION_ETC2) => BlockFormat::EacR,
                f => {
                    return unsupported(&format!(
                        "the Android target's default compression format {f:?}"
                    ));
                }
            },
            TextureType::SingleChannel => BlockFormat::Bc4,
            // Lightmaps compress as colour (measured for their double LDR and RGBM bytes,
            // tests/projects/lightmapencoding).
            TextureType::Default
            | TextureType::NormalMap
            | TextureType::Sprite
            | TextureType::Gui
            | TextureType::Lightmap
                if android =>
            {
                let alpha = texture.has_alpha && s.texture_type != TextureType::NormalMap;
                match project.default_format(build_target) {
                    Some(COMPRESSION_ETC) if alpha => BlockFormat::Etc2Rgba8,
                    Some(COMPRESSION_ETC) => BlockFormat::Etc1,
                    Some(COMPRESSION_ETC2) if alpha => BlockFormat::Etc2Rgba8,
                    Some(COMPRESSION_ETC2) => BlockFormat::Etc2Rgb,
                    Some(COMPRESSION_ASTC) => automatic_astc(),
                    f => {
                        return unsupported(&format!(
                            "the Android target's default compression format {f:?}"
                        ));
                    }
                }
            }
            TextureType::Default
            | TextureType::NormalMap
            | TextureType::Sprite
            | TextureType::Gui
            | TextureType::Lightmap => {
                if s.compression == 2 {
                    BlockFormat::Bc7
                } else if texture.has_alpha || s.texture_type == TextureType::NormalMap {
                    BlockFormat::Bc3
                } else {
                    BlockFormat::Bc1
                }
            }
            other => return unsupported(&format!("automatic compression of {other:?} textures")),
        },
    };
    let measured = match build_target {
        "Standalone" => format.is_bc(),
        "Android" => format.is_etc() || format.is_astc(),
        _ => false,
    };
    if !measured {
        return unsupported(&format!("{format:?} textures of the {build_target} target"));
    }
    // A cubemap's faces are compressed as 2D textures of the face size are (Unity 6000.0.71f1,
    // tests/projects/cubecompression and lightmapencoding ReflectionCompressed); arrays and
    // volumes are unmeasured.
    let faces = s.shape == TextureShape::Cube && texture.layers == 6;
    if !faces && (s.shape != TextureShape::Texture2D || texture.layers != 1) {
        return unsupported(&format!("compressed {:?} textures", s.shape));
    }
    // Faces of the sizes a 2D texture would keep uncompressed are unmeasured for cubemaps: their
    // pixels stay uncompressed, with the warning.
    let unmeasured_faces = || {
        unsupported(
            "compressed cubemaps whose faces are not a multiple of 4 texels (or, with mips, not a \
             power of two)",
        )
    };
    if format.is_astc() {
        if !project.encoders.measured_astc_encoders {
            return unsupported("ASTC encoders of this release");
        }
        // ASTC accepts sub-block levels, but an odd source with mips stays uncompressed.
        // texturecompression: TinyASTC6Q0, NpotASTC6Q0 and OddASTC6Q0.
        if texture.mip_count() > 1
            && (!texture.width.is_power_of_two() || !texture.height.is_power_of_two())
        {
            return if faces {
                unmeasured_faces()
            } else {
                Storage::UncompressedRgba
            };
        }
        if format.is_astc_hdr() != hdr {
            return unsupported(&format!("{format:?} from {:?} data", texture.format));
        }
        return Storage::Blocks(format);
    }
    let wants_crunch = explicit_crunch
        || (s.explicit_format.is_none()
            && s.crunched
            && matches!(
                format,
                BlockFormat::Bc1 | BlockFormat::Bc3 | BlockFormat::Etc1 | BlockFormat::Etc2Rgba8
            ));
    if faces && wants_crunch {
        return unsupported("Crunch-compressed cubemaps");
    }
    let rgbm_encoding = hdr && s.rgbm_encoding && format == BlockFormat::Etc2Rgba8;
    if (format == BlockFormat::Bc6h) != hdr && !rgbm_encoding {
        return unsupported(&format!("{format:?} from {:?} data", texture.format));
    }
    // ETC1 has no sRGB variant: a linear project stores sRGB-flagged textures as ETC2. Split
    // Alpha Channel splits nothing in the Editor (a sprite has no associated alpha texture): an
    // ETC_RGB4 texture drops its alpha as ETC1 does, and one promoted to ETC2 keeps it as
    // ETC2_RGBA8 (matches the Unity 6000.0.71f1 Editor, tests/projects/uialphaborders).
    let format = if format == BlockFormat::Etc1 && !gamma && s.srgb_flag {
        if s.split_alpha && texture.has_alpha {
            BlockFormat::Etc2Rgba8
        } else {
            BlockFormat::Etc2Rgb
        }
    } else {
        format
    };

    let format = if wants_crunch && format == BlockFormat::Etc2Rgb {
        BlockFormat::Etc2Rgba8
    } else {
        format
    };
    let mipmapped = texture.mip_count() > 1;
    let pot = format == BlockFormat::Etc1 || mipmapped;
    let compressible = |side: u32| side % 4 == 0 && (side.is_power_of_two() || !pot);
    if faces && (!compressible(texture.width) || !compressible(texture.height)) {
        return unmeasured_faces();
    }
    if !compressible(texture.width) || !compressible(texture.height) {
        // An automatic ETC_RGB4 at mipless multiple-of-4 sizes that are not powers of two is
        // unmeasured (only the explicit one is).
        if format == BlockFormat::Etc1
            && s.explicit_format.is_none()
            && !mipmapped
            && texture.width % 4 == 0
            && texture.height % 4 == 0
        {
            return unsupported("automatic ETC_RGB4 textures whose sides are not powers of two");
        }
        // Uncompressible-size fallback formats for EAC_R, EAC_RG and ETC2_RGBA1 (automatic or
        // explicit) are unmeasured in Unity 6000.0.71f1; stay loudly unsupported instead of
        // guessing R8/RGB24/RGBA32.
        if format.is_eac() || format == BlockFormat::Etc2Rgba1 {
            return unsupported(&format!(
                "uncompressible size {}x{} for {format:?}",
                texture.width, texture.height
            ));
        }
        return Storage::Uncompressed;
    }
    if wants_crunch {
        if texture.width > crunch::MAX_RESOLUTION || texture.height > crunch::MAX_RESOLUTION {
            return unsupported("Crunch dimensions above the library's 4096 limit");
        }
        let format = match format {
            BlockFormat::Bc1 => crunch::CrunchFormat::Dxt1,
            BlockFormat::Bc3 => crunch::CrunchFormat::Dxt5,
            BlockFormat::Etc1 => crunch::CrunchFormat::Etc1,
            BlockFormat::Etc2Rgba8 => crunch::CrunchFormat::Etc2Rgba8,
            _ => unreachable!(),
        };
        Storage::Crunched(format)
    } else {
        Storage::Blocks(format)
    }
}

/// Compresses `texture` to `format` and replaces its pixels by what the blocks decode to (BC6H
/// and ASTC HDR to floats, BC6H with alpha 1).
fn decode_block_level(
    format: BlockFormat,
    blocks: &[u8],
    width: u32,
    height: u32,
    flip_top_down: bool,
) -> Vec<u8> {
    let mut data = if format == BlockFormat::Bc6h {
        bcn::decode_bc6h_f32(blocks, width, height)
            .into_iter()
            .flat_map(f32::to_le_bytes)
            .collect()
    } else if format.is_astc_hdr() {
        astc::decode_f32(blocks, width, height, format)
            .into_iter()
            .flat_map(f32::to_le_bytes)
            .collect()
    } else {
        bcn::decode_level(format, blocks, width, height)
    };
    if flip_top_down {
        let row = data.len() / height.max(1) as usize;
        flip_rows(&mut data, row);
    }
    data
}

fn decode_block_mips(
    blocks: &Blocks,
    width: u32,
    height: u32,
    layers: u32,
    mip_count: usize,
    flip_top_down: bool,
) -> Vec<MipLevel> {
    let layers = layers.max(1) as usize;
    let mut mips = Vec::with_capacity(blocks.mips.len());
    let mut idx = 0;
    for _ in 0..layers {
        let mut w = width.max(1);
        let mut h = height.max(1);
        for _ in 0..mip_count {
            let Some(level_blocks) = blocks.mips.get(idx) else {
                break;
            };
            idx += 1;
            let data = decode_block_level(blocks.format, level_blocks, w, h, flip_top_down);
            mips.push(MipLevel {
                width: w,
                height: h,
                data,
            });
            w = (w / 2).max(1);
            h = (h / 2).max(1);
        }
    }
    mips
}

fn encode_crunch(
    texture: &ImportedTexture,
    format: crunch::CrunchFormat,
) -> Result<(Vec<u8>, crunch::Transcoded)> {
    let archive = crunch::encode(
        &texture.mips,
        format,
        texture.settings.compression_quality,
        texture.settings.texture_type != TextureType::NormalMap,
    )?;
    let transcoded = crunch::transcode(&archive)?;
    anyhow::ensure!(
        transcoded.width == texture.width
            && transcoded.height == texture.height
            && transcoded.format == format
            && transcoded.blocks.mips.len() == texture.mips.len(),
        "Crunch output does not match the source texture"
    );
    Ok((archive, transcoded))
}

fn compress_blocks(
    texture: &mut ImportedTexture,
    format: BlockFormat,
    project: &ProjectCompression,
    decode_mips: bool,
) {
    let astc = format.is_astc().then(|| {
        let channel = if texture.settings.texture_type == TextureType::SingleChannel {
            if texture.settings.single_channel_component == 1 {
                1
            } else {
                2
            }
        } else {
            0
        };
        astc::Encoder::new(format, texture.settings.compression_quality, channel)
    });
    // A cubemap's faces are stored, compressed and uploaded with their rows top-down, as the GPU
    // addresses a face (the import keeps them bottom-up: they are turned for the blocks and
    // back for the decoded pixels).
    let cube = texture.settings.shape == TextureShape::Cube;
    let row_bytes = |m: &MipLevel| m.data.len() / m.height.max(1) as usize;
    let mips: Vec<serde_bytes::ByteBuf> = texture
        .mips
        .iter()
        .map(|m| {
            let turned;
            let data: &[u8] = if cube {
                let mut rows = m.data.clone();
                flip_rows(&mut rows, row_bytes(m));
                turned = rows;
                &turned
            } else {
                &m.data
            };
            serde_bytes::ByteBuf::from(if let Some(encoder) = &astc {
                encoder.compress(data, m.width, m.height)
            } else if project.encoders.measured_import_encoders {
                bcn::compress_import_level(
                    format,
                    data,
                    m.width,
                    m.height,
                    texture.settings.compression_quality,
                    texture.srgb,
                    project.bc7_compressor,
                )
            } else if format == BlockFormat::Bc6h {
                bcn::compress_level_f32(data, m.width, m.height)
            } else {
                bcn::compress_level(format, data, m.width, m.height)
            })
        })
        .collect();
    texture.blocks_top_down = cube;
    if decode_mips {
        for (mip, blocks) in texture.mips.iter_mut().zip(&mips) {
            mip.data = decode_block_level(format, blocks, mip.width, mip.height, cube);
        }
    } else {
        texture.stored_mip_count = texture.mip_count() as u32;
        texture.mips.clear();
        texture.mips.shrink_to_fit();
    }
    if format.approximates_editor() {
        texture.approximation = Some(format!(
            "{format:?} textures are compressed by Unbound's own encoder: their format and sizes \
             are the Editor's; exact blocks are not guaranteed for every input"
        ));
    }
    texture.blocks = Some(Blocks { format, mips });
}

/// Unity's `TextureFormat` values an import reports ([`ImportedTexture::reported_format`]).
pub mod unity_format {
    pub const ALPHA8: i32 = 1;
    pub const RGB24: i32 = 3;
    pub const RGBA32: i32 = 4;
    pub const RG16: i32 = 62;
    pub const R8: i32 = 63;
}

/// The channel a one-channel GPU format carries ([`ImportedTexture::gpu_channel`]).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum GpuChannel {
    /// Alpha8: samples (0, 0, 0, a).
    Alpha,
    /// R8 or BC4: samples (r, 0, 0, 1).
    Red,
    /// RG16: samples (r, g, 0, 1); (r, g, 1, 1) through an sRGB view.
    RedGreen,
    /// RGB24: samples (r, g, b, 1).
    Opaque,
}

impl ImportedTexture {
    /// The Texture2D's fileID within the asset.
    pub const FILE_ID: i64 = TEXTURE_FILE_ID;

    /// The `format` the Editor reports for this import: its block format when block-compressed
    /// ([`storage`]); for an 8-bit import the target stores uncompressed with an automatic
    /// format (Unity 6000.0.71f1 Editor, tests/projects/urp texture-formats.jsonl, and
    /// tests/projects/texturecompression NpotOpaqueNormal, NpotNormal: a compressed setting on a
    /// size that is not compressed) a Cookie keeps its alpha alone (Alpha8), a Single Channel
    /// texture its channel (Alpha8 or R8), other textures RGB24 without transparent texels and
    /// RGBA32 with them (an 8-bit lightmap too: tests/projects/lightmapencoding LightmapLdr;
    /// double LDR bytes RGB24, RGBM bytes RGBA32). A Single Channel Alpha texture is Alpha8
    /// compressed too (texture-samples.jsonl SingleAlphaCompressed). None where Unbound keeps its
    /// RGBA32 or float answer: explicit uncompressed formats other than Alpha8, RGB24, RGBA32,
    /// RG16 and R8, compressed formats Unbound does not produce, HDR, normal maps, directional
    /// lightmaps and shadowmasks stored uncompressed (unmeasured).
    pub fn reported_format(&self) -> Option<i32> {
        if let Some(format) = self.source_format {
            return Some(format);
        }
        if let Some(archive) = &self.crunched {
            return Some(archive.format.unity_format());
        }
        if let Some(format) = self.deferred_crunch_format {
            return Some(format.unity_format());
        }
        if let Some(blocks) = &self.blocks {
            return Some(blocks.format.unity_format());
        }
        if let Some(format) = self.deferred_block_format {
            return Some(format.unity_format());
        }
        let s = &self.settings;
        if let Some(format) = self.explicit_byte_format() {
            return Some(format);
        }
        if self.uncompressed && self.format == TextureFormat::Rgba8 {
            if s.compressed_fallback_alpha == Some(false) {
                return Some(unity_format::RGB24);
            }
            match self.usage_mode {
                usage_mode::LIGHTMAP_DOUBLE_LDR | usage_mode::DOUBLE_LDR => {
                    return Some(unity_format::RGB24);
                }
                usage_mode::LIGHTMAP_RGBM | usage_mode::RGBM => {
                    return Some(unity_format::RGBA32);
                }
                _ => {}
            }
            if s.rgbm_encoding {
                return Some(unity_format::RGBA32);
            }
        }
        if self.opaque_fallback() {
            return Some(unity_format::RGB24);
        }
        if self.format != TextureFormat::Rgba8 || s.format_alpha.is_some() {
            return None;
        }
        if s.texture_type == TextureType::SingleChannel && s.single_channel_component == 0 {
            return Some(unity_format::ALPHA8);
        }
        if !self.uncompressed {
            return None;
        }
        match s.texture_type {
            TextureType::Cookie => Some(unity_format::ALPHA8),
            TextureType::SingleChannel => Some(unity_format::R8),
            TextureType::NormalMap | TextureType::Shadowmask | TextureType::DirectionalLightmap => {
                None
            }
            _ if self.has_alpha => Some(unity_format::RGBA32),
            _ => Some(unity_format::RGB24),
        }
    }

    /// The target block format of this import, whether already encoded in [`Self::blocks`] or
    /// deferred on the desktop rendering bypass ([`Self::deferred_block_format`]).
    pub fn effective_block_format(&self) -> Option<BlockFormat> {
        self.blocks
            .as_ref()
            .map(|b| b.format)
            .or(self.deferred_block_format)
    }

    /// Whether the target stores this texture in a block- or Crunch-compressed format (either
    /// encoded into [`Self::blocks`]/[`Self::crunched`] or deferred for desktop rendering).
    pub fn is_compressed(&self) -> bool {
        self.blocks.is_some()
            || self.crunched.is_some()
            || self.deferred_block_format.is_some()
            || self.deferred_crunch_format.is_some()
    }

    /// Materializes real block- or Crunch-compressed payloads for a texture whose mobile block
    /// encoding was deferred by the desktop rendering bypass. Expects [`Self::mips`] to be
    /// hydrated; no-op when [`Self::blocks`] is already populated or no deferred format is set.
    pub fn materialize_deferred_blocks(&mut self, project: &ProjectCompression) -> Result<()> {
        if self.blocks.is_some() {
            return Ok(());
        }
        if let Some(format) = self.deferred_crunch_format {
            let (archive, transcoded) = encode_crunch(self, format)?;
            self.blocks_top_down = false;
            self.blocks = Some(transcoded.blocks);
            self.crunched = Some(Crunched {
                format,
                data: serde_bytes::ByteBuf::from(archive),
            });
            self.deferred_crunch_format = None;
            self.deferred_block_format = None;
            return Ok(());
        }
        if let Some(format) = self.deferred_block_format {
            compress_blocks(self, format, project, false);
            self.deferred_block_format = None;
        }
        Ok(())
    }

    /// The one channel the GPU samples of an 8-bit import that keeps a single channel, as the
    /// Unity 6000.0.71f1 Editor samples it (tests/projects/urp texture-samples.jsonl): a Single
    /// Channel texture its alpha (Alpha8, compressed or not) or its red (R8, or BC4 compressed),
    /// a Cookie its alpha where it imports as Alpha8 (uncompressed; compressed cookies are
    /// unmeasured and keep their alpha in every channel); explicit Alpha8, R8, RG16 and RGB24
    /// imports their channels (RGB24 opaque). None for other textures and explicit formats.
    pub fn gpu_channel(&self) -> Option<GpuChannel> {
        if self
            .blocks
            .as_ref()
            .is_some_and(|b| b.format.is_astc() || b.format.is_eac())
            || self.deferred_block_format.is_some()
        {
            return None;
        }
        match self.explicit_byte_format() {
            Some(unity_format::ALPHA8) => return Some(GpuChannel::Alpha),
            Some(unity_format::R8) => return Some(GpuChannel::Red),
            Some(unity_format::RG16) => return Some(GpuChannel::RedGreen),
            Some(unity_format::RGB24) => return Some(GpuChannel::Opaque),
            Some(unity_format::RGBA32) => return None,
            _ => {}
        }
        let s = &self.settings;
        if self.format != TextureFormat::Rgba8 || s.format_alpha.is_some() {
            return None;
        }
        match s.texture_type {
            TextureType::SingleChannel if s.single_channel_component == 0 => {
                Some(GpuChannel::Alpha)
            }
            TextureType::SingleChannel => Some(GpuChannel::Red),
            TextureType::Cookie if self.reported_format() == Some(unity_format::ALPHA8) => {
                Some(GpuChannel::Alpha)
            }
            _ => None,
        }
    }

    /// An RGB block format's uncompressed byte fallback has opaque alpha too.
    fn opaque_fallback(&self) -> bool {
        self.uncompressed
            && self.format == TextureFormat::Rgba8
            && (self.settings.compressed_fallback_alpha == Some(false)
                || (self.settings.format_alpha == Some(false)
                    && self.settings.explicit_format.is_some_and(|f| {
                        BlockFormat::from_unity_format(f as i32)
                            .is_some_and(|b| b.is_etc() && !b.is_eac())
                            || matches!(
                                crunch::CrunchFormat::from_unity(f as i32),
                                Some(crunch::CrunchFormat::Dxt1 | crunch::CrunchFormat::Etc1)
                            )
                    })))
    }

    /// The format of an 8-bit import whose build target names an uncompressed byte format
    /// explicitly (TextureImporterFormat Alpha8, RGB24, RGBA32, RG16 and R8 are the TextureFormat
    /// of the same value: tests/projects/texturecompression HeightR8, NormalsRG16, SmoothRGB24,
    /// NoiseRGBA32).
    fn explicit_byte_format(&self) -> Option<i32> {
        let format = self.settings.explicit_format? as i32;
        (self.format == TextureFormat::Rgba8
            && self.uncompressed
            && matches!(
                format,
                unity_format::ALPHA8
                    | unity_format::RGB24
                    | unity_format::RGBA32
                    | unity_format::RG16
                    | unity_format::R8
            ))
        .then_some(format)
    }

    /// The sprite with `file_id`.
    pub fn sprite(&self, file_id: i64) -> Option<&SpriteDef> {
        self.sprites.iter().find(|s| s.file_id == file_id)
    }

    /// Unity's TextureDimension: 2 a 2D texture, 3 a Texture3D, 4 a cubemap, 5 a Texture2DArray.
    pub fn dimension(&self) -> i32 {
        match self.settings.shape {
            TextureShape::Texture2D => 2,
            TextureShape::Texture3D => 3,
            TextureShape::Cube => 4,
            TextureShape::Texture2DArray => 5,
        }
    }

    /// Mip levels of each image (of the volume, for a Texture3D).
    pub fn mip_count(&self) -> usize {
        if !self.mips.is_empty() {
            if self.settings.shape == TextureShape::Texture3D {
                self.mips.len()
            } else {
                self.mips.len() / self.layers.max(1) as usize
            }
        } else {
            self.stored_mip_count as usize
        }
    }

    /// Whether this texture carries GPU-uploadable block data (`blocks` or `bc7`) so its decoded
    /// CPU `mips` can be offloaded into a separate lazy cache blob.
    pub fn can_offload_mips(&self) -> bool {
        let gpu_blocks = self.blocks.as_ref().is_some_and(|b| {
            b.format.is_bc()
                || b.format.is_astc()
                || (b.format.is_etc() && !b.format.is_eac() && b.format != BlockFormat::Etc2Rgba1)
        });
        gpu_blocks || (self.blocks.is_none() && self.bc7.is_some())
    }

    /// Whether CPU `mips` can be reconstructed deterministically from [`Self::blocks`] on demand,
    /// avoiding eager CPU decode and redundant `texture-mips` disk blobs during shallow imports.
    pub fn can_decode_mips_from_blocks(&self) -> bool {
        let Some(blocks) = &self.blocks else {
            return false;
        };
        if !self.can_offload_mips() {
            return false;
        }
        matches!(
            self.settings.shape,
            TextureShape::Texture2D | TextureShape::Cube
        ) && self.layers.max(1) as usize * self.mip_count() == blocks.mips.len()
    }

    /// Loads CPU `mips` from [`Self::mips_blob`] or decodes them on demand from [`Self::blocks`]
    /// if they were omitted for shallow GPU loading.
    pub fn ensure_mips(&mut self, cache: &crate::AssetCache) -> Result<()> {
        if !self.mips.is_empty() {
            return Ok(());
        }
        if let Some(key) = self.mips_blob.as_deref() {
            self.mips = cache.get_blob(TEXTURE_MIPS_BLOB_KIND, key)?;
        } else if self.can_decode_mips_from_blocks()
            && let Some(blocks) = &self.blocks
        {
            self.mips = decode_block_mips(
                blocks,
                self.width,
                self.height,
                self.layers,
                self.mip_count(),
                self.blocks_top_down,
            );
        }
        Ok(())
    }

    /// Returns layer 0, mip 0 RGBA8 bytes without mutating `self.mips`, decoding only mip 0 from
    /// stored GPU blocks when `self.mips` is empty and no separate `mips_blob` is required.
    pub fn decode_mip0(
        &self,
        cache: &crate::AssetCache,
    ) -> Result<Option<std::borrow::Cow<'_, [u8]>>> {
        if let Some(level0) = self.mips.first() {
            return Ok(Some(std::borrow::Cow::Borrowed(&level0.data)));
        }
        if self.mips_blob.is_none()
            && self.can_decode_mips_from_blocks()
            && let Some(blocks) = &self.blocks
            && let Some(level0) = blocks.mips.first()
        {
            let w = self.width.max(1);
            let h = self.height.max(1);
            return Ok(Some(std::borrow::Cow::Owned(decode_block_level(
                blocks.format,
                level0,
                w,
                h,
                self.blocks_top_down,
            ))));
        }
        if let Some(key) = self.mips_blob.as_deref() {
            let mips: Vec<MipLevel> = cache.get_blob(TEXTURE_MIPS_BLOB_KIND, key)?;
            return Ok(mips
                .into_iter()
                .next()
                .map(|m| std::borrow::Cow::Owned(m.data)));
        }
        Ok(None)
    }

    /// The mip `mip` of image `layer` (a Texture3D's level holds every depth slice; its only
    /// image is 0).
    pub fn level(&self, layer: usize, mip: usize) -> Option<&MipLevel> {
        let count = self.mip_count();
        if mip >= count || layer >= self.layers.max(1) as usize {
            return None;
        }
        if self.settings.shape == TextureShape::Texture3D {
            return (layer == 0).then(|| self.mips.get(mip)).flatten();
        }
        self.mips.get(layer * count + mip)
    }
}

/// Controls whether desktop Editor/Play rendering skips CPU software encoding of mobile block
/// formats (ASTC LDR/HDR, ETC1/ETC2/EAC, and ETC Crunch) that the host GPU does not natively
/// sample and would immediately software-decode back to RGBA8/RGBA32F on upload.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct MobileCompressionBypass {
    /// Skip CPU software LDR ASTC encoding (`Astc4x4`..`Astc12x12`).
    pub skip_astc: bool,
    /// Skip CPU software HDR ASTC encoding (`AstcHdr4x4`..`AstcHdr12x12`).
    pub skip_astc_hdr: bool,
    /// Skip CPU software ETC1/ETC2/EAC (and ETC Crunch) encoding.
    pub skip_etc: bool,
}

impl MobileCompressionBypass {
    pub const NONE: Self = Self {
        skip_astc: false,
        skip_astc_hdr: false,
        skip_etc: false,
    };

    pub const ALL: Self = Self {
        skip_astc: true,
        skip_astc_hdr: true,
        skip_etc: true,
    };

    pub const fn any(self) -> bool {
        self.skip_astc || self.skip_astc_hdr || self.skip_etc
    }

    pub fn should_skip_blocks(self, format: BlockFormat) -> bool {
        if format.is_astc_hdr() {
            self.skip_astc_hdr
        } else if format.is_astc() {
            self.skip_astc
        } else if format.is_etc() {
            self.skip_etc
        } else {
            false
        }
    }

    pub fn should_skip_crunch(self, format: crunch::CrunchFormat) -> bool {
        self.skip_etc
            && matches!(
                format,
                crunch::CrunchFormat::Etc1 | crunch::CrunchFormat::Etc2Rgba8
            )
    }

    fn to_bits(self) -> u8 {
        (u8::from(self.skip_astc))
            | (u8::from(self.skip_astc_hdr) << 1)
            | (u8::from(self.skip_etc) << 2)
    }

    fn from_bits(bits: u8) -> Self {
        Self {
            skip_astc: (bits & 1) != 0,
            skip_astc_hdr: (bits & 2) != 0,
            skip_etc: (bits & 4) != 0,
        }
    }

    fn key_suffix(self) -> String {
        let mut out = String::new();
        if self.skip_astc {
            out.push_str("+bypass-astc");
        }
        if self.skip_astc_hdr {
            out.push_str("+bypass-astc-hdr");
        }
        if self.skip_etc {
            out.push_str("+bypass-etc");
        }
        out
    }
}

static DESKTOP_MOBILE_BYPASS: std::sync::atomic::AtomicU8 = std::sync::atomic::AtomicU8::new(0);

thread_local! {
    static FORCE_EXACT_MOBILE_DEPTH: std::cell::Cell<usize> = const { std::cell::Cell::new(0) };
}

/// Sets the process-wide desktop mobile-texture compression bypass policy (disabled by default).
pub fn set_desktop_mobile_compression_bypass(bypass: MobileCompressionBypass) {
    DESKTOP_MOBILE_BYPASS.store(bypass.to_bits(), std::sync::atomic::Ordering::Relaxed);
}

/// Returns the active process-wide desktop mobile-texture compression bypass policy.
pub fn desktop_mobile_compression_bypass() -> MobileCompressionBypass {
    MobileCompressionBypass::from_bits(
        DESKTOP_MOBILE_BYPASS.load(std::sync::atomic::Ordering::Relaxed),
    )
}

/// RAII guard that temporarily disables the process-wide desktop mobile compression bypass on the
/// current thread so lazy raw-block requests (`GetRawTextureData`) encode exact ASTC/ETC2 blocks
/// under their distinct exact cache key.
pub struct ForceExactMobileCompressionGuard {
    _not_send: std::marker::PhantomData<*const ()>,
}

impl ForceExactMobileCompressionGuard {
    pub fn enter() -> Self {
        FORCE_EXACT_MOBILE_DEPTH.with(|depth| depth.set(depth.get().saturating_add(1)));
        Self {
            _not_send: std::marker::PhantomData,
        }
    }
}

impl Drop for ForceExactMobileCompressionGuard {
    fn drop(&mut self) {
        FORCE_EXACT_MOBILE_DEPTH.with(|depth| depth.set(depth.get().saturating_sub(1)));
    }
}

fn force_exact_mobile_active() -> bool {
    FORCE_EXACT_MOBILE_DEPTH.with(|depth| depth.get() > 0)
}

/// Applies the lightweight channel semantics that the bypassed mobile block format would produce
/// upon decode (without running lossy block compression), so desktop RGBA8/R8/RG8 rendering and
/// CPU pixel reads match channel swizzles and alpha treatment.
fn normalize_bypassed_mips(texture: &mut ImportedTexture, format: BlockFormat) {
    if texture.format != TextureFormat::Rgba8 {
        return;
    }
    if format.is_astc() {
        if texture.settings.texture_type == TextureType::SingleChannel {
            let red = texture.settings.single_channel_component == 1;
            for mip in &mut texture.mips {
                for texel in mip.data.chunks_exact_mut(4) {
                    if red {
                        let r = texel[0];
                        texel[0] = r;
                        texel[1] = r;
                        texel[2] = r;
                        texel[3] = 255;
                    } else {
                        texel[0] = 0;
                        texel[1] = 0;
                        texel[2] = 0;
                    }
                }
            }
        } else if !texture.has_alpha {
            for mip in &mut texture.mips {
                for texel in mip.data.chunks_exact_mut(4) {
                    texel[3] = 255;
                }
            }
        }
        return;
    }
    match format {
        BlockFormat::Etc1 | BlockFormat::Etc2Rgb => {
            for mip in &mut texture.mips {
                for texel in mip.data.chunks_exact_mut(4) {
                    texel[3] = 255;
                }
            }
        }
        BlockFormat::Etc2Rgba1 => {
            for mip in &mut texture.mips {
                for texel in mip.data.chunks_exact_mut(4) {
                    if texel[3] < 128 {
                        texel.copy_from_slice(&[0, 0, 0, 0]);
                    } else {
                        texel[3] = 255;
                    }
                }
            }
        }
        BlockFormat::EacR => {
            for mip in &mut texture.mips {
                for texel in mip.data.chunks_exact_mut(4) {
                    texel[1] = 0;
                    texel[2] = 0;
                    texel[3] = 255;
                }
            }
        }
        BlockFormat::EacRg => {
            for mip in &mut texture.mips {
                for texel in mip.data.chunks_exact_mut(4) {
                    texel[2] = 0;
                    texel[3] = 255;
                }
            }
        }
        _ => {}
    }
}

/// The texture importer. Its option is the build target whose platform overrides apply.
#[derive(Debug, Clone)]
pub struct TextureImporter {
    pub build_target: String,
    /// Also compress textures whose target format Unbound does not produce to BC7 for the GPU
    /// ([`ImportedTexture::bc7`]).
    pub compress: bool,
    /// The project works in gamma color space: HDR colour textures are stored gamma-encoded.
    pub gamma: bool,
    /// The build target encodes normal maps XYZ (its shaders define `UNITY_NO_DXT5nm`), not
    /// DXT5nm.
    pub normal_maps_xyz: bool,
    /// The project's settings for the target's compressed formats.
    pub project: ProjectCompression,
    /// How the build target stores lightmaps and HDR cubemaps.
    pub lighting: unbound_compat::LightingEncodings,
    /// The textures the project's SpeedTree 9 trees use, which import with the settings the
    /// trees give them.
    pub tree_textures: std::sync::Arc<crate::speedtree9_textures::TreeTextures>,
    /// Import as `OnPostprocessTexture` gets the texture: its pixels before any compression
    /// (stored RGB24 or RGBA32, matches the Unity 6000.0.71f1 Editor,
    /// tests/projects/assetpostprocessors Plain.png and Sprite.png), the rest as imported.
    pub before_compression: bool,
    /// The release families where the oldest settings are measured: a `.meta` that names no
    /// importer imports with them ([`crate::new_meta::guid_only_section`]), and a section of no
    /// serialized version reads its importer's added default entry ([`TextureSettings::read_measured`]).
    pub oldest_settings_measured: bool,
    /// Optional explicit override for desktop mobile block compression bypass. `None` inherits
    /// [`desktop_mobile_compression_bypass`] (unless [`ForceExactMobileCompressionGuard`] is
    /// active on the current thread).
    pub mobile_compression_bypass: Option<MobileCompressionBypass>,
}

impl Default for TextureImporter {
    fn default() -> Self {
        Self {
            build_target: "Standalone".into(),
            compress: false,
            gamma: false,
            normal_maps_xyz: false,
            project: ProjectCompression::default(),
            lighting: unbound_compat::LightingEncodings::default(),
            tree_textures: Default::default(),
            before_compression: false,
            oldest_settings_measured: false,
            mobile_compression_bypass: None,
        }
    }
}

impl TextureImporter {
    /// The settings a `.meta` imports with for this importer's build target and project.
    /// `meta` with the oldest settings where it holds its GUID alone
    /// ([`crate::new_meta::with_guid_only_section`]) and the cube map they make has a measured
    /// layout for the image ([`guid_only_cube_measured`]), where that is measured; `None` otherwise.
    fn oldest(&self, source: &Path, bytes: &[u8], meta: &Value) -> Option<Value> {
        if !self.oldest_settings_measured {
            return None;
        }
        let oldest = crate::new_meta::with_guid_only_section(
            meta,
            crate::new_meta::NewImporter::Texture,
            "TextureImporter",
        )?;
        guid_only_cube_measured(source, bytes).then_some(oldest)
    }

    pub fn settings(&self, meta: &Value) -> TextureSettings {
        let mut settings =
            TextureSettings::read_measured(meta, &self.build_target, self.oldest_settings_measured);
        if self.before_compression {
            settings.uncompressed = true;
            settings.explicit_format = None;
            settings.compression = 0;
            settings.crunched = false;
        }
        // A linear project's sRGB ETC Crunch selection needs the alpha-capable ETC2 archive.
        if self.project.encoders.measured_import_encoders
            && self.build_target == "Android"
            && !self.gamma
            && settings.srgb_flag
            && settings.explicit_format == Some(64)
        {
            settings.explicit_format = Some(65);
            settings.format_alpha = Some(true);
        }
        // A Standalone RGB24 override of a normal map falls back to DXT5 in the measured
        // profile (texturecompression NormalsASTC6Q0); Default textures keep RGB24.
        if self.project.encoders.measured_import_encoders
            && self.build_target == "Standalone"
            && settings.texture_type == TextureType::NormalMap
            && settings.explicit_format == Some(3)
        {
            settings.explicit_format = Some(12);
            settings.uncompressed = false;
            settings.format_alpha = Some(true);
        }
        settings.single_channel_mip_srgb = self.project.encoders.measured_import_encoders
            && settings.shape == TextureShape::Texture2D
            && settings.texture_type == TextureType::SingleChannel
            && settings.single_channel_component == 1
            && settings.explicit_format.is_none()
            && settings.compression != 0
            && settings.srgb_flag;
        // Measured 2D HDR colour follows the project's colour space independently of the
        // authored sRGB flag. Other contexts retain their previous selection.
        settings.gamma_hdr = self.gamma
            && (settings.srgb
                || (self.project.encoders.measured_import_encoders
                    && settings.shape == TextureShape::Texture2D
                    && settings.texture_type == TextureType::Default));
        let astc_fallback = self.project.encoders.measured_astc_encoders
            && settings.shape == TextureShape::Texture2D
            && match settings.explicit_format {
                Some(format) => {
                    BlockFormat::from_unity_format(format as i32).is_some_and(BlockFormat::is_astc)
                }
                None => {
                    !settings.uncompressed
                        && self.build_target == "Android"
                        && self.project.default_format(&self.build_target) == Some(COMPRESSION_ASTC)
                }
            };
        let bc6h_fallback = self.project.encoders.measured_import_encoders
            && settings.shape == TextureShape::Texture2D
            && settings.texture_type == TextureType::Default
            && (settings.explicit_format == Some(24)
                || (self.build_target == "Standalone"
                    && settings.explicit_format.is_none()
                    && !settings.uncompressed));
        settings.compressed_fallback_alpha = if astc_fallback {
            Some(true)
        } else if bc6h_fallback {
            Some(false)
        } else {
            None
        };
        settings.rgbm_encoding = self.project.encoders.measured_import_encoders
            && !self.before_compression
            && self.build_target == "Android"
            && settings.shape == TextureShape::Texture2D
            && settings.texture_type == TextureType::Default
            && (settings.explicit_format == Some(65) || settings.explicit_format.is_none());
        settings.normal_maps_xyz = self.normal_maps_xyz;
        // A lightmap follows the target's lightmap encoding, any other HDR cubemap but a normal
        // map its HDR cubemap encoding (applied to float sources alone, import_texture). An
        // explicit format keeps half floats (unmeasured).
        settings.hdr_encoding = settings.resolve_hdr_encoding(self.lighting);
        settings
    }

    /// Effective mobile compression bypass policy for this importer invocation.
    pub fn effective_mobile_bypass(&self) -> MobileCompressionBypass {
        self.effective_mobile_bypass_with(desktop_mobile_compression_bypass())
    }

    fn effective_mobile_bypass_with(
        &self,
        process_policy: MobileCompressionBypass,
    ) -> MobileCompressionBypass {
        if self.before_compression {
            return MobileCompressionBypass::NONE;
        }
        if let Some(explicit) = self.mobile_compression_bypass {
            return explicit;
        }
        if force_exact_mobile_active() {
            return MobileCompressionBypass::NONE;
        }
        process_policy
    }

    /// Stores an imported texture as the build target stores it: compressed to the target's
    /// format (its mips then hold the decoded blocks), or kept uncompressed.
    pub fn store(&self, texture: &mut ImportedTexture) -> Result<()> {
        self.store_with_hydrate(texture, true)
    }

    fn store_with_hydrate(&self, texture: &mut ImportedTexture, hydrate: bool) -> Result<()> {
        encode_lighting(texture);
        let selected = storage(texture, &self.build_target, &self.project, self.gamma);
        let bypass = self.effective_mobile_bypass();
        if texture.format == TextureFormat::Rgba32F
            && texture.settings.rgbm_encoding
            && matches!(
                selected,
                Storage::Uncompressed
                    | Storage::Crunched(crunch::CrunchFormat::Etc2Rgba8)
                    | Storage::Blocks(BlockFormat::Etc2Rgba8)
            )
        {
            for mip in &mut texture.mips {
                mip.data = rgbm::encode(&mip.data, !texture.settings.srgb_flag);
            }
            stored_as_bytes(texture, usage_mode::RGBM, true);
        }
        match selected {
            fallback @ (Storage::Uncompressed | Storage::UncompressedRgba) => {
                if fallback == Storage::UncompressedRgba {
                    // ASTC's non-power-of-two mip fallback retains RGBA32, including opaque
                    // sources (texturecompression NpotOpaqueNormal in the ASTC-default profile).
                    texture.settings.format_alpha = Some(true);
                    texture.import_settings_hash = texture.settings.hash();
                }
                texture.uncompressed = true;
                // An explicit compressed format without alpha that the size keeps uncompressed
                // stores RGB24: opaque texels (Unity 6000.0.71f1, tests/projects/
                // texturecompression NpotNoMips, ETC_RGB4 at 20x12 on Android in Gamma).
                if texture.opaque_fallback() {
                    for mip in &mut texture.mips {
                        for texel in mip.data.chunks_exact_mut(4) {
                            texel[3] = 255;
                        }
                    }
                    texture.has_alpha = false;
                }
            }
            Storage::Crunched(format) if bypass.should_skip_crunch(format) => {
                let block_format = format.blocks();
                normalize_bypassed_mips(texture, block_format);
                texture.deferred_crunch_format = Some(format);
                texture.deferred_block_format = Some(block_format);
                texture.stored_mip_count = texture.mip_count() as u32;
                texture.blocks = None;
                texture.crunched = None;
                texture.bc7 = None;
            }
            Storage::Crunched(format) => {
                let (archive, transcoded) = encode_crunch(texture, format)?;
                let defer_decode = !hydrate
                    && matches!(
                        texture.settings.shape,
                        TextureShape::Texture2D | TextureShape::Cube
                    )
                    && (transcoded.blocks.format.is_bc()
                        || transcoded.blocks.format.is_astc()
                        || (transcoded.blocks.format.is_etc()
                            && !transcoded.blocks.format.is_eac()
                            && transcoded.blocks.format != BlockFormat::Etc2Rgba1));
                if defer_decode {
                    texture.stored_mip_count = texture.mip_count() as u32;
                    texture.mips.clear();
                    texture.mips.shrink_to_fit();
                } else {
                    for (mip, bytes) in texture.mips.iter_mut().zip(&transcoded.blocks.mips) {
                        mip.data = bcn::decode_level(
                            transcoded.blocks.format,
                            bytes,
                            mip.width,
                            mip.height,
                        );
                    }
                }
                texture.blocks_top_down = false;
                texture.blocks = Some(transcoded.blocks);
                texture.crunched = Some(Crunched {
                    format,
                    data: serde_bytes::ByteBuf::from(archive),
                });
            }
            Storage::Blocks(format) if bypass.should_skip_blocks(format) => {
                normalize_bypassed_mips(texture, format);
                texture.deferred_block_format = Some(format);
                texture.stored_mip_count = texture.mip_count() as u32;
                texture.blocks = None;
                texture.bc7 = None;
            }
            Storage::Blocks(format) => {
                let needs_bc7 = format.is_etc()
                    && !format.is_eac()
                    && format != BlockFormat::Etc2Rgba1
                    && self.compress;
                let defer_decode = !hydrate
                    && !needs_bc7
                    && matches!(
                        texture.settings.shape,
                        TextureShape::Texture2D | TextureShape::Cube
                    )
                    && (format.is_bc()
                        || format.is_astc()
                        || (format.is_etc()
                            && !format.is_eac()
                            && format != BlockFormat::Etc2Rgba1));
                compress_blocks(texture, format, &self.project, !defer_decode);
                // ETC1/ETC2_RGB/ETC2_RGBA8 use the existing BC7 fallback. EAC uploads normalized
                // 16-bit channels; ETC2_RGBA1 uploads decoded RGBA8; ASTC retains blocks for
                // capable devices and decodes unsupported footprints without another lossy encoding.
                if needs_bc7 {
                    texture.bc7 = compress_bc7(texture);
                    if !hydrate && texture.can_decode_mips_from_blocks() {
                        texture.stored_mip_count = texture.mip_count() as u32;
                        texture.mips.clear();
                        texture.mips.shrink_to_fit();
                    }
                }
            }
            Storage::Unsupported(why) => {
                texture.approximation = Some(format!(
                    "{why} are not produced: such textures keep their pixels uncompressed (their \
                     format reads RGBA32 or RGB24)"
                ));
                let skip_mobile_bc7 =
                    bypass.any() && matches!(self.build_target.as_str(), "Android" | "iOS");
                if self.compress && !skip_mobile_bc7 {
                    texture.bc7 = compress_bc7(texture);
                }
            }
        }
        Ok(())
    }
}

impl Importer for TextureImporter {
    type Output = ImportedTexture;
    const KIND: &'static str = "textures";
    // 12: Texture2DArray and Texture3D shapes import their flipbook cells (were a 2D texture).
    // 13: single-cell arrays and volumes are no longer BC7-compressed.
    // 14: Cookie textures keep their alpha in every channel and are not sRGB.
    // 15: Lightmap and Shadowmask textures keep their input alpha under "Alpha Source: None".
    // 16: Single Channel textures are linear and, as one-channel imports, not BC7-compressed.
    // 17: a Single Channel texture of an explicit format keeps its sRGB setting.
    // 18: glossy-convolved cubemaps follow the Editor's specular convolution; byte faces stay
    //     gamma-encoded bytes.
    // 19: Standalone imports are block-compressed in the Editor's format (`blocks`); BC7 for the
    //     GPU only where the target's format is not produced.
    // 20: mipless textures of multiple-of-4 sizes are compressed; Cursor textures keep their
    //     pixels; the import records why it is not stored as the target stores it.
    // 21: Photoshop files are read by Unbound's own reader (16-bit channels round to bytes).
    // 22: Photoshop gray reads opaque, Remove Matte applies.
    // 23: Android imports are ETC1/ETC2-compressed in the Editor's formats (`blocks`).
    // 25: measured BC import encoders and per-platform compressor quality.
    // 26: the compression cache key also records the runtime encoder profile.
    // 27: Fast LDR ASTC storage, clamped edges and the normal-map RGB24 fallback.
    // 28: malformed ASTC mode budgets decode to the format's error colour.
    // 29: BC4/BC5 compare continuous ramp fits and preserve channel-fit rounding.
    // 30: compressed automatic Single Channel red mips retain their source colour-space filtering.
    // 36: release-scoped Crunch archives and transcoded blocks, runtime EAC and compressed GPU uploads.
    // 37: Polygon-mode sprites are always Tight and get their mesh's boundary as the default
    //     physics shape.
    // 38: runtime three-column block padding repeats the middle texel.
    // 39: Android HDR colour sources and their uncompressed fallbacks retain RGBM bytes.
    // 40: RGBM retains high/nonfinite radiance and the authored colour-flag transform.
    // 41: RGBM multiplier normalization preserves division rounding.
    // 42: gray and RGB TIFFs with extra samples read their first extra sample as alpha.
    // 43: TIFF tags stored once per sample (SampleFormat) are read (such files failed to import).
    // 44: float lightmaps and HDR cubemaps take the build target's double LDR or RGBM encoding;
    //     8-bit lightmap mips are filtered as stored.
    // 45: cubemaps are block-compressed as the build target stores them, faces top-down.
    // 46: BC6H imports' pixels are what their blocks decode to (floats).
    // 47: the maps of SpeedTree 9 trees import with the settings the trees give them.
    // 49: a SpeedTree 9 tree's normal map is also marked linear (its import settings' hash).
    // 50: cubemaps from images: faces the next power of two up, panoramas half the image's
    //     width, sphere maps and the corner square; AutoCubemap by measured aspect bands.
    // 51: a wrap key a serializedVersion 13 .meta lacks reads Repeat for the UI types too (was Clamp).
    // 52: a PNG's gamma (gAMA) applies unless ignorePngGamma.
    // 53: a .meta that names no importer imports with the oldest settings (a cube map).
    // 54: that .meta's image size is read for the format the decoder takes it as.
    // 55: the settings keep the importer's ignoreMipmapLimit.
    // 56: a normal map carries its usage mode (DXT5nm or plain).
    // 57: textureSettings without their own serialized version wrap by their wrapMode alone, and a
    //     wrap no settings hold reads Repeat in the oldest layout too (a sprite's was Clamp); an
    //     oldest section without a default entry is uncompressed.
    // 58: a DDS, KTX or ASTC source file keeps its own data (the IHVImageFormatImporter's).
    // 59: Android imports produce EAC_R, EAC_RG, ETC2_RGBA1 blocks and uncompressed Automatic 2D
    //     Default HDR RGBM bytes.
    // 60: BC1/BC3 blocks whose projected endpoints collapse to one RGB565 value encode the
    //     truncated block mean via the solid-colour table.
    // 61: 24-bit truecolor TGAs with nonzero attribute bits decode as opaque RGB.
    // 63: Android HDR RGBM uses ties-to-even byte rounding, BC6H byte reads decode through
    //     bcdec_rs, and invalid LDR ASTC blocks decode to opaque white.
    // 64: block-compressed texture cache entries carry a fast TextureSourceHeader and offload CPU
    //     mips into a lazy auxiliary blob.
    // 65: block-compressed texture entries reconstruct CPU mips on demand from stored GPU blocks
    //     instead of writing redundant `texture-mips` blobs; `blocks_top_down` records cube orientation.
    // 66: serializedVersion >= 4 TextureImporter metas without a DefaultTexturePlatform entry use
    //     Unity's default platform settings (Automatic, Compressed, 2048) rather than falling back
    //     to legacy top-level textureFormat/maxTextureSize/compressionQuality unless their *Set
    //     flag is nonzero.
    // 68: ImportedTexture carries optional deferred mobile block/Crunch format metadata for
    //     desktop rendering bypasses that skip CPU ASTC/ETC2 encode->decode round-trips.
    // 69: desktop mobile compression bypass also skips CPU BC7 encoding on unsupported mobile
    //     storage fallbacks (such as automatic NPOT ETC_RGB4).
    // 71: downscaled LatLong/SphereMap cubemaps project at natural face size before resizing to
    //     maxTextureSize so sub-texel HDR peaks (such as solar disks) are filtered instead of missed.
    // 72: clamp downscaled sprite texture_rect to imported texture bounds in f64 to avoid float32
    //     overshoot (e.g. 990 * (512f/990f) = 512.00003 > 512).
    // 73: downscaled sprite texture_pixels_per_unit uses min(scale_x, scale_y) matching Unity 6000.0
    //     so rounding a narrow odd axis at maxTextureSize does not skew sprite world dimensions.
    // 74: linear_to_gamma_channel sanitizes NaN HDR channels to 0.0 during Gamma-space HDR texture
    //     and reflection cubemap encoding.
    const VERSION: u32 = 74;

    fn cache_header(&self, output: &ImportedTexture) -> Option<Vec<u8>> {
        postcard::to_allocvec(&TextureSourceHeader::from_texture(output)).ok()
    }

    fn encode_for_cache(
        &self,
        output: &mut ImportedTexture,
        cache: &crate::AssetCache,
        keep_in_memory: bool,
    ) -> Result<Vec<u8>> {
        if output.can_decode_mips_from_blocks() {
            output.stored_mip_count = output.mip_count() as u32;
            output.mips_blob = None;
            let saved = if keep_in_memory {
                std::mem::take(&mut output.mips)
            } else {
                output.mips.clear();
                output.mips.shrink_to_fit();
                Vec::new()
            };
            let encoded = postcard::to_allocvec(output);
            if keep_in_memory {
                output.mips = saved;
            }
            return Ok(encoded?);
        }
        if !output.mips.is_empty() && output.can_offload_mips() {
            let key = cache.put_blob(
                TEXTURE_MIPS_BLOB_KIND,
                TEXTURE_MIPS_BLOB_VERSION,
                &output.mips,
            )?;
            output.stored_mip_count = output.mip_count() as u32;
            output.mips_blob = Some(key);
            let saved = if keep_in_memory {
                std::mem::take(&mut output.mips)
            } else {
                output.mips.clear();
                output.mips.shrink_to_fit();
                Vec::new()
            };
            let encoded = postcard::to_allocvec(output);
            if keep_in_memory {
                output.mips = saved;
            }
            return Ok(encoded?);
        }
        Ok(postcard::to_allocvec(output)?)
    }

    fn hydrate(&self, output: &mut ImportedTexture, cache: &crate::AssetCache) -> Result<()> {
        output.ensure_mips(cache)
    }

    fn is_cache_valid_in(&self, output: &ImportedTexture, cache: &crate::AssetCache) -> bool {
        output
            .mips_blob
            .as_deref()
            .is_none_or(|key| cache.has_blob(TEXTURE_MIPS_BLOB_KIND, key))
    }

    fn import(&self, source: &Path, bytes: &[u8], meta: &Value) -> Result<ImportedTexture> {
        self.import_with_hydrate(source, bytes, meta, true)
    }

    fn import_with_hydrate(
        &self,
        source: &Path,
        bytes: &[u8],
        meta: &Value,
        hydrate: bool,
    ) -> Result<ImportedTexture> {
        if is_git_lfs_pointer(bytes) {
            return Err(GitLfsPointerError.into());
        }
        // A DDS, KTX or ASTC file keeps its own data (the IHVImageFormatImporter's).
        if ihv::is_source(source) {
            return ihv::import(source, bytes, meta);
        }
        // A GUID-only .meta reads its oldest settings before the trees' settings apply.
        let oldest = self.oldest(source, bytes, meta);
        let meta = oldest.as_ref().unwrap_or(meta);
        let tree_meta = self.tree_textures.apply(source, meta);
        let meta = tree_meta.as_ref().unwrap_or(meta);
        let settings = self.settings(meta);
        let mut texture = import_texture(source, bytes, meta, settings)?;
        self.store_with_hydrate(&mut texture, hydrate)?;
        Ok(texture)
    }

    /// The trees that use the texture: their maps decide some of its settings.
    fn dependencies(&self, source: &Path) -> Result<Vec<std::path::PathBuf>> {
        Ok(self.tree_textures.trees(source).to_vec())
    }

    fn options_key(&self) -> String {
        // Resized textures depend on the Editor's job worker count, which follows the machine.
        format!(
            "{}{}{}{}{}{}{}+workers{}+{}+{:?}",
            self.build_target,
            if self.oldest_settings_measured {
                "+guid-only-section"
            } else {
                ""
            },
            if self.before_compression {
                "+before-compression"
            } else {
                ""
            },
            if self.compress { "+bc7" } else { "" },
            if self.gamma { "+gamma" } else { "" },
            if self.normal_maps_xyz { "+xyz" } else { "" },
            self.effective_mobile_bypass().key_suffix(),
            resize::job_workers(),
            self.project.key(&self.build_target),
            self.lighting
        )
    }
}

/// Encodes an RGBA8 2D image into LDR ASTC blocks (`block_side` in `{4, 5, 6, 8, 10, 12}`),
/// clamping partial edge blocks when dimensions are not multiples of `block_side`.
/// Used by standalone mobile player packers (`unbound build ios`) on the host.
pub fn compress_astc_rgba(
    rgba: &[u8],
    width: u32,
    height: u32,
    block_side: u32,
    quality: i32,
) -> Option<Vec<u8>> {
    let format = match block_side {
        4 => BlockFormat::Astc4x4,
        5 => BlockFormat::Astc5x5,
        6 => BlockFormat::Astc6x6,
        8 => BlockFormat::Astc8x8,
        10 => BlockFormat::Astc10x10,
        12 => BlockFormat::Astc12x12,
        _ => return None,
    };
    let expected = (width.max(1) as usize)
        .checked_mul(height.max(1) as usize)
        .and_then(|px| px.checked_mul(4))?;
    if rgba.len() < expected {
        return None;
    }
    Some(astc::Encoder::new(format, quality.clamp(0, 100), 0).compress(rgba, width, height))
}

/// The mips of a 2D RGBA8 texture whose size is divisible by 4, compressed to BC7 (levels below 4
/// pixels padded with their edge, as the GPU's 4x4 blocks need); `None` for any other texture.
/// Arrays and volumes stay RGBA8 even with a single slice: the renderer binds them through
/// RGBA8 array and volume views. One-channel imports ([`ImportedTexture::gpu_channel`]) upload
/// that channel alone instead.
pub fn compress_bc7(texture: &ImportedTexture) -> Option<Vec<serde_bytes::ByteBuf>> {
    use rayon::prelude::*;
    if texture.format != TextureFormat::Rgba8
        || texture.settings.shape != TextureShape::Texture2D
        || texture.layers != 1
        || texture.width % 4 != 0
        || texture.height % 4 != 0
        || texture.gpu_channel().is_some()
    {
        return None;
    }
    let settings = if texture.has_alpha {
        intel_tex_2::bc7::alpha_fast_settings()
    } else {
        intel_tex_2::bc7::opaque_fast_settings()
    };
    Some(
        texture
            .mips
            .iter()
            .map(|mip| {
                let (w, h) = (mip.width.max(1) as usize, mip.height.max(1) as usize);
                let (pw, ph) = (w.next_multiple_of(4), h.next_multiple_of(4));
                let padded;
                let data: &[u8] = if (pw, ph) == (w, h) {
                    &mip.data
                } else {
                    let mut out = vec![0u8; pw * ph * 4];
                    for y in 0..ph {
                        for x in 0..pw {
                            let from = (y.min(h - 1) * w + x.min(w - 1)) * 4;
                            out[(y * pw + x) * 4..][..4].copy_from_slice(&mip.data[from..from + 4]);
                        }
                    }
                    padded = out;
                    &padded
                };
                // Strips of 16 block rows compress in parallel; their blocks follow each other.
                let strip = 64.min(ph);
                let blocks: Vec<Vec<u8>> = data
                    .par_chunks(pw * 4 * strip)
                    .map(|rows| {
                        let surface = intel_tex_2::RgbaSurface {
                            data: rows,
                            width: pw as u32,
                            height: (rows.len() / (pw * 4)) as u32,
                            stride: (pw * 4) as u32,
                        };
                        intel_tex_2::bc7::compress_blocks(&settings, &surface)
                    })
                    .collect();
                serde_bytes::ByteBuf::from(blocks.concat())
            })
            .collect(),
    )
}

/// Stores a lightmap or a float HDR cubemap as the build target's encoding gives
/// ([`TextureSettings::hdr_encoding`]), each level from its filtered linear radiance: RGBM bytes
/// ([`rgbm::encode`]) or double LDR bytes ([`rgbm::encode_double_ldr`]), with the usage mode
/// that tells shaders how to decode them (an 8-bit lightmap was read as floats, import_texture).
/// Matches the Unity 6000.0.71f1 Editor, tests/projects/lightmapencoding. The target's
/// compression then applies to the bytes.
pub fn encode_lighting(texture: &mut ImportedTexture) {
    use unbound_compat::HdrEncoding;
    let encoding = texture.settings.hdr_encoding;
    if encoding == HdrEncoding::Native || texture.format != TextureFormat::Rgba32F {
        return;
    }
    let lightmap = texture.settings.texture_type == TextureType::Lightmap;
    // A linear-flagged source is gamma-decoded first, as the 2D RGBM path measured
    // (texturecompression); lightmaps and HDR cubemaps were measured sRGB-flagged alone.
    let decode_gamma = !texture.settings.srgb_flag;
    for mip in &mut texture.mips {
        mip.data = match encoding {
            HdrEncoding::Rgbm => rgbm::encode(&mip.data, decode_gamma),
            HdrEncoding::DoubleLdr => rgbm::encode_double_ldr(&mip.data, decode_gamma),
            HdrEncoding::Native => unreachable!(),
        };
    }
    let usage = match (encoding, lightmap) {
        (HdrEncoding::DoubleLdr, true) => usage_mode::LIGHTMAP_DOUBLE_LDR,
        (HdrEncoding::Rgbm, true) => usage_mode::LIGHTMAP_RGBM,
        (HdrEncoding::Rgbm, false) => usage_mode::RGBM,
        _ => usage_mode::DOUBLE_LDR,
    };
    stored_as_bytes(texture, usage, encoding == HdrEncoding::Rgbm);
}

/// Marks float radiance just encoded into the mips' bytes: their usage mode, sRGB data as the
/// source's colour flag says, with alpha (RGBM's multiplier) or without.
fn stored_as_bytes(texture: &mut ImportedTexture, usage: i32, alpha: bool) {
    texture.usage_mode = usage;
    texture.format = TextureFormat::Rgba8;
    texture.srgb = texture.settings.srgb_flag;
    texture.has_alpha = alpha;
    texture.settings.format_alpha = Some(alpha);
    texture.import_settings_hash = texture.settings.hash();
}

/// Unity's `TextureUsageMode` values of HDR radiance stored as bytes.
pub mod usage_mode {
    pub const LIGHTMAP_DOUBLE_LDR: i32 = 1;
    pub const LIGHTMAP_RGBM: i32 = 2;
    pub const NORMALMAP_DXT5NM: i32 = 3;
    pub const NORMALMAP_PLAIN: i32 = 4;
    pub const RGBM: i32 = 5;
    pub const DOUBLE_LDR: i32 = 7;
}

/// Imports a texture with already-read `settings` (`meta` supplies the sprite sheet).
pub fn import_texture(
    source: &Path,
    bytes: &[u8],
    meta: &Value,
    settings: TextureSettings,
) -> Result<ImportedTexture> {
    let image = decode(
        source,
        bytes,
        settings.remove_matte,
        !settings.ignore_png_gamma,
    )
    .context("decoding")?;
    import_image(source, image, meta, settings)
}

/// The texels of a script-made texture, rows bottom-up as Unity's colour buffers are.
pub enum GeneratedTexels {
    /// RGBA8 colour (TextureGenerator's `Color32` buffer).
    Rgba8(Vec<u8>),
    /// Linear RGBA float colour (its `Color` buffer) of a gamma-space project.
    LinearColor(Vec<[f32; 4]>),
}

/// A texture made from the caller's texels (`width` x `height`) instead of a file, imported as a
/// file with the `.meta`-shaped `meta` and its `settings` would be: TextureGenerator.GenerateTexture
/// (matches the Unity 6000.0.71f1 Editor, tests/projects/toolapis). `name` names the texture and
/// its messages.
///
/// Linear float colour (`GeneratedTexels::LinearColor`) is gamma-encoded and rounded to bytes for
/// the top level, whatever the texture's sRGB setting, and its mips are filtered from the floats:
/// an sRGB texture's from the linear colour, encoded per level; a linear texture's from the
/// gamma-encoded colour (tests/projects/toolapis g.colorOverload, g.colorOverloadLinear). Where
/// the import changes the top level's texels (resizing, dilation, alpha from gray or none, a
/// cookie, a normal map) the floats no longer describe it: those mips come from the bytes, which
/// is unmeasured, and a warning says so.
pub fn import_generated(
    name: &str,
    width: u32,
    height: u32,
    texels: GeneratedTexels,
    meta: &Value,
    settings: TextureSettings,
) -> Result<ImportedTexture> {
    let count = width as usize * height as usize;
    let (bytes, colors) = match texels {
        GeneratedTexels::Rgba8(bytes) => (bytes, None),
        GeneratedTexels::LinearColor(colors) => {
            anyhow::ensure!(
                colors.len() == count,
                "{} colours for a {width}x{height} image",
                colors.len()
            );
            let gamma: Vec<[f32; 4]> = colors.iter().map(|&c| gamma_color(c)).collect();
            let bytes = gamma
                .iter()
                .flat_map(|c| c.map(|v| mipmaps::quantize((v * 255.0) as f64)))
                .collect();
            (bytes, Some((colors, gamma)))
        }
    };
    anyhow::ensure!(
        bytes.len() == count * 4,
        "{} texel bytes for a {width}x{height} RGBA8 image",
        bytes.len()
    );
    let top = colors.is_some().then(|| bytes.clone());
    let mut image = Image {
        width,
        height,
        format: TextureFormat::Rgba8,
        data: bytes,
    };
    // The import works on rows top-down, as files decode.
    image.flip_rows();
    let mut texture = import_image(Path::new(name), image, meta, settings)?;
    if let (Some((linear, gamma)), Some(top)) = (colors, top)
        && texture.mips.len() > 1
    {
        let settings = &texture.settings;
        let plain = texture.format == TextureFormat::Rgba8
            && settings.shape == TextureShape::Texture2D
            && settings.normal_from_height.is_none()
            && settings.texture_type != TextureType::NormalMap
            && texture.mips[0].data == top;
        if plain {
            let srgb = (settings.srgb || settings.single_channel_mip_srgb)
                && settings.texture_type != TextureType::Lightmap;
            let floats = if srgb { linear } else { gamma };
            let data: Vec<u8> = floats
                .iter()
                .flat_map(|c| c.iter().flat_map(|v| v.to_le_bytes()))
                .collect();
            let top = mipmaps::Level::from_bytes(
                width,
                height,
                data,
                TextureFormat::Rgba32F,
                mipmaps::Top::Bytes,
            );
            let options = mip_options(settings);
            let encoding = mip_encoding(settings, None, srgb);
            let mut level = mipmaps::next_level(&top, &options, None);
            drop(top);
            for i in 1..texture.mips.len() {
                let next = (i + 1 < texture.mips.len())
                    .then(|| mipmaps::next_level(&level, &options, None));
                texture.mips[i].data = level.into_encode(i, TextureFormat::Rgba8, &encoding);
                if let Some(next) = next {
                    level = next;
                } else {
                    break;
                }
            }
        } else {
            tracing::warn!(
                "{name}: the mips of a texture generated from Color texels whose import changes them \
                 (resizing, dilation, alpha, a cookie or a normal map) are filtered from bytes; \
                 the Editor's filtering there is unmeasured"
            );
        }
    }
    Ok(texture)
}

/// A linear colour gamma-encoded (alpha as it is).
fn gamma_color(c: [f32; 4]) -> [f32; 4] {
    [
        mipmaps::linear_to_gamma(c[0]),
        mipmaps::linear_to_gamma(c[1]),
        mipmaps::linear_to_gamma(c[2]),
        c[3],
    ]
}

/// Imports a decoded image (rows top-down) of `source`.
fn import_image(
    source: &Path,
    mut image: Image,
    meta: &Value,
    mut settings: TextureSettings,
) -> Result<ImportedTexture> {
    settings.rgbm_encoding &= image.format == TextureFormat::Rgba32F;
    // An 8-bit lightmap is encoded as well (encode_lighting); other 8-bit textures keep their
    // bytes.
    if image.format != TextureFormat::Rgba32F && settings.texture_type != TextureType::Lightmap {
        settings.hdr_encoding = unbound_compat::HdrEncoding::Native;
    }
    if settings.rgbm_encoding || settings.hdr_encoding != unbound_compat::HdrEncoding::Native {
        // RGBM and double LDR conversion consume filtered linear radiance in either project
        // colour space (encode_lighting).
        settings.gamma_hdr = false;
    }
    if settings.hdr_encoding != unbound_compat::HdrEncoding::Native
        && image.format == TextureFormat::Rgba8
    {
        // An encoded 8-bit lightmap's radiance is its stored value (byte / 255, whatever its sRGB
        // setting), filtered into mips and encoded as floats are (tests/projects/
        // lightmapencoding LightmapLdr, mips/ldrLevel1).
        image.data = image
            .data
            .iter()
            .flat_map(|&b| (f32::from(b) / 255.0).to_le_bytes())
            .collect();
        image.format = TextureFormat::Rgba32F;
    }
    let (original_width, original_height) = (image.width, image.height);
    let (w, h) = imported_2d_dimensions(image.width, image.height, &settings);
    resolve_size_fallback(&mut settings, w, h, image.format);
    // HDR colour in a gamma project is gamma-encoded: a 2D texture's per level after resizing and
    // filtering (measured with tests/projects/textureimport), a cubemap's here before its faces
    // are cut (unmeasured order), a glossy-convolved cubemap's mips after the convolution
    // (import_cubemap; unmeasured).
    if settings.gamma_hdr
        && image.format == TextureFormat::Rgba32F
        && settings.shape == TextureShape::Cube
        && !cube_convolves(&image, &settings)?
    {
        image.linear_to_gamma();
    }

    match settings.alpha_source {
        // Only an automatic format leaves the alpha out; an explicit one with alpha keeps it.
        // Baked lightmaps and shadowmasks keep theirs under "None" (the Editor's lightmap alpha
        // is 0 in unused texels, a shadowmask's unused fourth channel 0: Unity 6000.0.71f1,
        // tests/projects/urp texture-formats.jsonl).
        AlphaSource::None
            if settings.format_alpha != Some(true)
                && !matches!(
                    settings.texture_type,
                    TextureType::Lightmap | TextureType::Shadowmask
                ) =>
        {
            image.set_opaque()
        }
        AlphaSource::FromGrayScale => image.alpha_from_gray(),
        AlphaSource::None | AlphaSource::FromInput => {}
    }
    if settings.texture_type == TextureType::Cookie {
        image.alpha_to_all_channels();
    }
    // The Editor dilates whenever the texture's format stores alpha (an automatic one does
    // whenever the image has transparent texels to fill).
    let dilate = settings.alpha_is_transparency && settings.format_alpha != Some(false);
    if matches!(
        settings.shape,
        TextureShape::Texture2DArray | TextureShape::Texture3D
    ) {
        return import_flipbook(source, image, settings, dilate);
    }
    if dilate {
        image.dilate_transparent();
    }

    if settings.shape == TextureShape::Cube {
        return import_cubemap(source, image, settings, (original_width, original_height));
    }

    if (w, h) != (image.width, image.height) {
        image = image.resize(w, h, settings.resize_algorithm)?;
    }
    image.flip_rows();
    let format = settings.output_format(image.format);
    let mips = mip_chain(image, &settings);
    let has_alpha = match format {
        TextureFormat::Rgba8 => mips[0].data.as_chunks::<4>().0.iter().any(|p| p[3] < 255),
        TextureFormat::Rgba32F => mips[0]
            .data
            .as_chunks::<16>()
            .0
            .iter()
            .any(|p| read_f32(&p[12..]) < 1.0),
    };

    let name = asset_name(source);
    let mut sprites = sprite::read_sprites(
        importer(meta, "TextureImporter"),
        &settings.sprite,
        &name,
        (original_width, original_height),
        (mips[0].width, mips[0].height),
    );
    if !sprites.is_empty() {
        let rgba = (format == TextureFormat::Rgba8).then_some(&mips[0].data[..]);
        if rgba.is_none() {
            tracing::warn!(
                "{}: the alpha of a floating-point texture is not traced: its sprites get no \
                 traced Tight mesh or physics shape from it (Unbound traces 8-bit alpha only)",
                source.display()
            );
        }
        let polygon = settings.sprite.mode == sprite::SpriteMode::Polygon;
        for s in &mut sprites {
            sprite::build_geometry(s, mips[0].width, mips[0].height, rgba, polygon);
        }
    }
    let usage_mode = normal_map_usage(&settings);
    Ok(ImportedTexture {
        name,
        width: mips[0].width,
        height: mips[0].height,
        original_width,
        original_height,
        format,
        srgb: settings.srgb,
        mips,
        wrap_u: settings.wrap_u,
        wrap_v: settings.wrap_v,
        wrap_w: settings.wrap_w,
        filter: settings.filter,
        aniso: settings.aniso,
        mip_bias: settings.mip_bias,
        is_readable: settings.is_readable,
        has_alpha,
        sprites,
        import_settings_hash: settings.hash(),
        settings,
        layers: 1,
        blocks: None,
        crunched: None,
        uncompressed: false,
        usage_mode,
        approximation: None,
        bc7: None,
        source_format: None,
        mips_blob: None,
        stored_mip_count: 0,
        blocks_top_down: false,
        deferred_block_format: None,
        deferred_crunch_format: None,
    })
}

/// A normal map's usage mode: DXT5nm-encoded (x in alpha, y in green) on targets whose shaders
/// unpack that, plain XYZ on the others; 0 for other textures. Editor previews pick their
/// material by it (tests/projects/editorpreviewtexture pixels/7,1).
fn normal_map_usage(settings: &TextureSettings) -> i32 {
    match settings.texture_type {
        TextureType::NormalMap if settings.normal_maps_xyz => usage_mode::NORMALMAP_PLAIN,
        TextureType::NormalMap => usage_mode::NORMALMAP_DXT5NM,
        _ => 0,
    }
}

/// Keeps the compressed-size byte fallback only where the final size and format need it (an
/// image of `w` x `h` in `format`).
fn resolve_size_fallback(settings: &mut TextureSettings, w: u32, h: u32, format: TextureFormat) {
    settings.compressed_fallback_alpha = settings.compressed_fallback_alpha.filter(|alpha| {
        let invalid_mips = settings.mipmaps && (!w.is_power_of_two() || !h.is_power_of_two());
        if *alpha {
            // Automatic HDR remains ETC2 rather than following an ASTC project default.
            invalid_mips && (format == TextureFormat::Rgba8 || settings.explicit_format.is_some())
        } else {
            format == TextureFormat::Rgba32F && (invalid_mips || w % 4 != 0 || h % 4 != 0)
        }
    });
    if let Some(alpha) = settings.compressed_fallback_alpha {
        // Filter full radiance before narrowing each level; compressed HDR size fallbacks
        // do not apply HDR gamma conversion. ASTC keeps alpha; BC6H's RGB fallback drops it.
        settings.gamma_hdr = false;
        if format == TextureFormat::Rgba32F {
            settings.srgb = false;
        }
        settings.format_alpha = Some(alpha);
    }
}

/// A 2D texture made of RGBA8 texels (rows bottom-up) instead of a file, such as a sprite atlas
/// page: its mip chain and sampler state from `settings` (no resizing, dilation or sprites).
/// [`TextureImporter::store`] then stores it as the build target does.
pub fn import_pixels(
    name: &str,
    width: u32,
    height: u32,
    texels: Vec<u8>,
    mut settings: TextureSettings,
) -> ImportedTexture {
    resolve_size_fallback(&mut settings, width, height, TextureFormat::Rgba8);
    let image = Image {
        width,
        height,
        format: TextureFormat::Rgba8,
        data: texels,
    };
    let mips = mip_chain(image, &settings);
    let has_alpha = mips[0].data.as_chunks::<4>().0.iter().any(|p| p[3] < 255);
    ImportedTexture {
        name: name.to_string(),
        width,
        height,
        original_width: width,
        original_height: height,
        format: TextureFormat::Rgba8,
        srgb: settings.srgb,
        mips,
        wrap_u: settings.wrap_u,
        wrap_v: settings.wrap_v,
        wrap_w: settings.wrap_w,
        filter: settings.filter,
        aniso: settings.aniso,
        mip_bias: settings.mip_bias,
        is_readable: settings.is_readable,
        has_alpha,
        sprites: Vec::new(),
        import_settings_hash: settings.hash(),
        settings,
        layers: 1,
        blocks: None,
        crunched: None,
        uncompressed: false,
        usage_mode: 0,
        approximation: None,
        bc7: None,
        source_format: None,
        mips_blob: None,
        stored_mip_count: 0,
        blocks_top_down: false,
        deferred_block_format: None,
        deferred_crunch_format: None,
    }
}

/// RGBA8 texels (rows bottom-up) resized with the importer's Mitchell filter, as the Editor
/// scales a variant sprite atlas's pages from its master's (matches the Unity 6000.0.71f1
/// Editor, tests/projects/spriteatlas).
pub fn resize_pixels(
    width: u32,
    height: u32,
    texels: &[u8],
    to_width: u32,
    to_height: u32,
) -> Vec<u8> {
    let mut image = Image {
        width,
        height,
        format: TextureFormat::Rgba8,
        data: texels.to_vec(),
    };
    // The filter runs on the image as decoded (rows top-down).
    image.flip_rows();
    let mut resized = resize::mitchell(&image, to_width, to_height);
    resized.flip_rows();
    resized.data
}

/// The imported mip chain of a 2D texture (just its top level without mipmaps).
fn mip_chain(image: Image, settings: &TextureSettings) -> Vec<MipLevel> {
    mip_chain_with_columns(image, settings, None)
}

/// [`mip_chain`] whose first border mip reads its edge columns from `first_columns` (bottom-up
/// texels of the image's size and format).
fn mip_chain_with_columns(
    image: Image,
    settings: &TextureSettings,
    first_columns: Option<&[u8]>,
) -> Vec<MipLevel> {
    let format = image.format;
    let height = settings
        .normal_from_height
        .filter(|_| format == TextureFormat::Rgba8)
        .map(|(scale, filter)| (scale, filter == 1));
    let levels = settings.mipmaps && (image.width > 1 || image.height > 1);
    // The Editor filters sRGB colour in linear light (only when there are mips to make) and
    // makes normals from float heights; other 8-bit textures keep their top level in bytes. A
    // lightmap's stored values are its radiance: filtered as stored, whatever its sRGB setting
    // (tests/projects/lightmapencoding mips/ldrLevel1).
    let srgb = (settings.srgb || settings.single_channel_mip_srgb)
        && settings.texture_type != TextureType::Lightmap
        && format == TextureFormat::Rgba8
        && levels
        && height.is_none();
    let top = if height.is_some() {
        mipmaps::Top::Unorm
    } else if srgb {
        mipmaps::Top::Srgb
    } else {
        mipmaps::Top::Bytes
    };
    let mut columns = first_columns
        .map(|data| mipmaps::Level::decode(image.width, image.height, data, format, top));
    let mut current =
        mipmaps::Level::from_bytes(image.width, image.height, image.data, format, top);
    let options = mip_options(settings);
    let hdr_gamma = settings.gamma_hdr && format == TextureFormat::Rgba32F;
    let encoding = mip_encoding(settings, height, srgb || hdr_gamma);
    let output_format = settings.output_format(format);
    let mut out = Vec::new();
    let mut i = 0;
    loop {
        let first_cols = columns.take();
        let next = (levels && (current.width > 1 || current.height > 1))
            .then(|| mipmaps::next_level(&current, &options, first_cols.as_ref()));
        drop(first_cols);
        let (width, height) = (current.width, current.height);
        out.push(MipLevel {
            width,
            height,
            data: current.into_encode(i, output_format, &encoding),
        });
        match next {
            Some(next) => {
                current = next;
                i += 1;
            }
            None => break,
        }
    }
    out
}

/// The chain's filtering settings.
fn mip_options(settings: &TextureSettings) -> mipmaps::Options {
    mipmaps::Options {
        filter: if settings.mip_filter == 1 {
            mipmaps::Filter::Kaiser
        } else {
            mipmaps::Filter::Box
        },
        border: settings.border_mipmap,
        coverage: settings.preserve_coverage,
    }
}

/// How the chain's levels are encoded: `height` a normal map made from height, `srgb` linear
/// colour back to gamma.
fn mip_encoding(
    settings: &TextureSettings,
    height: Option<(f32, bool)>,
    srgb: bool,
) -> mipmaps::Encoding {
    mipmaps::Encoding {
        height,
        normal_map: settings.texture_type == TextureType::NormalMap,
        dxt5nm: !settings.normal_maps_xyz,
        flip_green: settings.flip_green,
        srgb,
        fade: settings.mip_fade,
    }
}

/// A Texture2DArray or Texture3D: the image cut into `flipbookColumns` x `flipbookRows` cells of
/// floor(width / columns) x floor(height / rows) texels, the top-left cell first, then left to
/// right and top to bottom (measured with tests/projects/texturearrays). Each cell is processed
/// like a 2D texture of its size: alpha-is-transparency dilation, NPOT scaling, the max size and,
/// for an array, the 2D mip chain with every mip setting. A volume's mips are its own (see
/// [`volume_chain`]).
fn import_flipbook(
    source: &Path,
    mut image: Image,
    settings: TextureSettings,
    dilate: bool,
) -> Result<ImportedTexture> {
    let (columns, rows) = settings.flipbook;
    let (cell_w, cell_h) = (image.width / columns.max(1), image.height / rows.max(1));
    if cell_w == 0 || cell_h == 0 {
        bail!(
            "a {columns}x{rows} flipbook does not fit the {}x{} image",
            image.width,
            image.height
        );
    }
    if dilate {
        image.dilate_flipbook_prefix(cell_w, cell_h);
    }
    let (original_width, original_height, format) = (image.width, image.height, image.format);
    let mut cells = Vec::with_capacity((columns * rows) as usize);
    for row in 0..rows {
        for column in 0..columns {
            let mut cell = image.crop(column * cell_w, row * cell_h, cell_w, cell_h);
            let (w, h) = npot_size(cell_w, cell_h, settings.npot_scale);
            let (w, h) = fit_max_size(w, h, settings.max_size);
            if (w, h) != (cell_w, cell_h) {
                cell = cell.resize(w, h, settings.resize_algorithm)?;
            }
            // An array's HDR colour is gamma-encoded per level by its 2D chain; a volume's here.
            if settings.shape == TextureShape::Texture3D
                && settings.gamma_hdr
                && cell.format == TextureFormat::Rgba32F
            {
                cell.linear_to_gamma();
            }
            cell.flip_rows();
            cells.push(cell);
        }
    }
    drop(image);
    let has_alpha = cells.iter().any(Image::has_alpha);
    let (width, height) = (cells[0].width, cells[0].height);
    let layers = cells.len() as u32;
    let mips = if settings.shape == TextureShape::Texture3D {
        if format == TextureFormat::Rgba32F && settings.mipmaps {
            tracing::warn!(
                "{}: the mips of a floating-point Texture3D are not measured; Unbound halves it \
                 like an 8-bit volume without the byte truncation",
                source.display()
            );
        }
        volume_chain(cells, settings.mipmaps)
    } else {
        let views = (settings.border_mipmap && settings.mipmaps)
            .then(|| flipbook_views(&cells, columns, rows));
        cells
            .into_iter()
            .enumerate()
            .flat_map(|(i, cell)| {
                mip_chain_with_columns(cell, &settings, views.as_ref().map(|v| &v[i][..]))
            })
            .collect()
    };
    Ok(ImportedTexture {
        name: asset_name(source),
        width,
        height,
        original_width,
        original_height,
        format,
        srgb: settings.srgb,
        mips,
        wrap_u: settings.wrap_u,
        wrap_v: settings.wrap_v,
        wrap_w: settings.wrap_w,
        filter: settings.filter,
        aniso: settings.aniso,
        mip_bias: settings.mip_bias,
        is_readable: settings.is_readable,
        has_alpha,
        sprites: Vec::new(),
        import_settings_hash: settings.hash(),
        settings,
        layers,
        blocks: None,
        crunched: None,
        uncompressed: false,
        usage_mode: 0,
        approximation: None,
        bc7: None,
        source_format: None,
        mips_blob: None,
        stored_mip_count: 0,
        blocks_top_down: false,
        deferred_block_format: None,
        deferred_crunch_format: None,
    })
}

/// What each slice's first border mip reads its edge columns from, as the 6000.0 Editor does
/// it: the whole flipbook image (bottom-up rows), read from the slice's bottom-left texel on as
/// if its rows were a cell wide, so a column steps by the cell's width instead of the image's.
/// Measured texel for texel at the first level of tests/projects/texturearrays's border case;
/// lower levels read their own slice. The cells here are the processed (possibly resized) ones
/// put back in their grid; with resized cells this is unmeasured. Texels past the image's end
/// (only the top row's cells can reach there) repeat its last texel.
fn flipbook_views(cells: &[Image], columns: u32, rows: u32) -> Vec<Vec<u8>> {
    let (cw, ch) = (cells[0].width as usize, cells[0].height as usize);
    let bpp = cells[0].format.bytes_per_pixel();
    let (columns, rows) = (columns as usize, rows as usize);
    let width = cw * columns;
    let mut whole = vec![0u8; width * ch * rows * bpp];
    for (i, cell) in cells.iter().enumerate() {
        // Slice i is column i % columns of row i / columns from the top; rows are bottom-up.
        let (cx, cy) = (i % columns, rows - 1 - i / columns);
        for y in 0..ch {
            let to = ((cy * ch + y) * width + cx * cw) * bpp;
            whole[to..to + cw * bpp].copy_from_slice(&cell.data[y * cw * bpp..(y + 1) * cw * bpp]);
        }
    }
    let texels = whole.len() / bpp;
    (0..cells.len())
        .map(|i| {
            let (cx, cy) = (i % columns, rows - 1 - i / columns);
            let origin = cy * ch * width + cx * cw;
            (0..cw * ch)
                .flat_map(|t| {
                    let at = (origin + t).min(texels - 1) * bpp;
                    whole[at..at + bpp].to_vec()
                })
                .collect()
        })
        .collect()
}

/// A Texture3D's mip chain from its (bottom-up) depth slices: each level is the one above halved
/// along x, then y, then z, every pass the truncating mean `(a + b) >> 1` of a pair of bytes (an
/// axis of size 1 is kept; an odd last texel is dropped). The colour space and the mip filter do
/// not change it. Measured exactly at every level of tests/projects/texturearrays's volumes.
fn volume_chain(slices: Vec<Image>, mipmaps: bool) -> Vec<MipLevel> {
    let (mut w, mut h, mut d) = (slices[0].width, slices[0].height, slices.len() as u32);
    let format = slices[0].format;
    let data: Vec<u8> = slices.into_iter().flat_map(|s| s.data).collect();
    let count = if mipmaps {
        32 - w.max(h).max(d).leading_zeros()
    } else {
        1
    };
    let mut levels = vec![MipLevel {
        width: w,
        height: h,
        data,
    }];
    for _ in 1..count {
        let mut level = levels.last().unwrap().data.clone();
        for axis in 0..3 {
            (level, w, h, d) = halve_axis(&level, (w, h, d), axis, format);
        }
        levels.push(MipLevel {
            width: w,
            height: h,
            data: level,
        });
    }
    levels
}

/// One pass of [`volume_chain`]: `data` (w x h x d texels) halved along `axis` (0 x, 1 y, 2 z).
fn halve_axis(
    data: &[u8],
    (w, h, d): (u32, u32, u32),
    axis: usize,
    format: TextureFormat,
) -> (Vec<u8>, u32, u32, u32) {
    let size = [w, h, d];
    if size[axis] == 1 {
        return (data.to_vec(), w, h, d);
    }
    let mut out_size = size;
    out_size[axis] = size[axis] / 2;
    let [ow, oh, od] = out_size;
    let bpp = format.bytes_per_pixel();
    let index = |x: u32, y: u32, z: u32| ((z * h + y) * w + x) as usize * bpp;
    let mut out = Vec::with_capacity((ow * oh * od) as usize * bpp);
    for z in 0..od {
        for y in 0..oh {
            for x in 0..ow {
                let mut first = [x, y, z];
                first[axis] *= 2;
                let mut second = first;
                second[axis] += 1;
                let a = &data[index(first[0], first[1], first[2])..][..bpp];
                let b = &data[index(second[0], second[1], second[2])..][..bpp];
                match format {
                    TextureFormat::Rgba8 => out.extend(
                        a.iter()
                            .zip(b)
                            .map(|(&a, &b)| ((a as u16 + b as u16) >> 1) as u8),
                    ),
                    TextureFormat::Rgba32F => {
                        for c in 0..4 {
                            let at = c * 4..c * 4 + 4;
                            let v = (read_f32(&a[at.clone()]) + read_f32(&b[at])) * 0.5;
                            out.extend_from_slice(&v.to_le_bytes());
                        }
                    }
                }
            }
        }
    }
    (out, ow, oh, od)
}

/// Whether a cubemap's mips are glossy-convolved ("Convolution Type: Specular").
fn convolves(settings: &TextureSettings) -> bool {
    settings.shape == TextureShape::Cube && settings.cubemap_convolution == 1 && settings.mipmaps
}

/// A cubemap image's face size as cut, its size after scaling, and its mip count.
fn cube_size(
    image: &Image,
    settings: &TextureSettings,
    layout: cubemap::Layout,
) -> (u32, u32, u32) {
    let face = cubemap::face_size(image.width, image.height, layout);
    // A cube's faces are the next power of two up from the layout's face, whatever nPOTScale
    // says (Unity 6000.0.71f1, tests/projects/cubemapimport: 40 -> 64, 80 -> 128, 108 -> 128).
    let size = face.max(1).next_power_of_two();
    let (size, _) = fit_max_size(size, size, settings.max_size);
    let levels = if settings.mipmaps {
        32 - size.leading_zeros()
    } else {
        1
    };
    (face, size, levels)
}

/// Whether a cubemap image will be glossy-convolved (it has mips to convolve).
fn cube_convolves(image: &Image, settings: &TextureSettings) -> Result<bool> {
    if !convolves(settings) {
        return Ok(false);
    }
    let layout = cubemap::layout(image.width, image.height, settings.cubemap_layout)?;
    Ok(cube_size(image, settings, layout).2 > 1)
}

/// Upper bound on the intermediate face size when projecting a LatLong or SphereMap cubemap prior
/// to downscaling to `maxTextureSize`, bounding peak single-face RAM (256 MiB for RGBA32F) on
/// extreme panoramas while covering 4K/8K HDRIs at full native face resolution.
const MAX_PROJECTED_CUBEMAP_FACE: u32 = 4096;

/// A cubemap: its faces cut from (or projected out of) the image, scaled as a texture of the
/// face size would be, each with its mips (glossy-convolved when `cubemapConvolution` says so).
fn import_cubemap(
    source: &Path,
    image: Image,
    settings: TextureSettings,
    original: (u32, u32),
) -> Result<ImportedTexture> {
    let layout = cubemap::layout(image.width, image.height, settings.cubemap_layout)?;
    let (face, size, levels) = cube_size(&image, &settings, layout);
    let convolve = convolves(&settings) && levels > 1;
    // A gamma project's convolved HDR cube is gamma-encoded after the convolution (the others
    // were before their faces were cut, import_texture).
    let gamma = settings.gamma_hdr && image.format == TextureFormat::Rgba32F;
    let natural = face.max(1).next_power_of_two();
    let faces = if matches!(
        layout,
        cubemap::Layout::LatLong | cubemap::Layout::SphereMap
    ) && size < natural
    {
        // Project at the natural face size one face at a time and resize down to `size` so
        // sub-texel HDR features (e.g. a bright sun disk in a 4K panorama downscaled to 32x32)
        // are filtered into the cubemap instead of skipped by sparse point sampling (matches the
        // Unity 6000.0.71f1 Editor).
        let proj_size = natural.min(MAX_PROJECTED_CUBEMAP_FACE).max(size);
        (0..6)
            .map(|fi| {
                let projected = cubemap::project_face(&image, layout, fi, proj_size);
                projected.resize(size, size, settings.resize_algorithm)
            })
            .collect::<Result<Vec<_>>>()?
    } else {
        let mut faces = cubemap::faces(&image, layout, size);
        if faces[0].width != size {
            faces = faces
                .into_iter()
                .map(|f| f.resize(size, size, settings.resize_algorithm))
                .collect::<Result<_>>()?;
        }
        faces
    };
    drop(image);
    let has_alpha = faces.iter().any(Image::has_alpha);
    let srgb = settings.srgb;
    let chains: Vec<Vec<Image>> = if convolve {
        // Byte faces are convolved as linear light whatever their sRGB setting and stored
        // gamma-encoded again; float faces stay linear (measured: tests/projects/reflectionprobes
        // import.*).
        let bytes = faces[0].format == TextureFormat::Rgba8;
        let linear: Vec<Image> = faces.into_iter().map(Image::into_linear_float).collect();
        let mut chains = specular::convolve(&linear);
        if bytes || gamma {
            chains.iter_mut().flatten().for_each(Image::linear_to_gamma);
        }
        if bytes {
            chains = chains
                .into_iter()
                .map(|chain| chain.into_iter().map(Image::into_bytes).collect())
                .collect();
        }
        chains
    } else {
        faces
            .into_iter()
            .map(|f| {
                let face_srgb = srgb && f.format == TextureFormat::Rgba8 && levels > 1;
                let top = if face_srgb {
                    mipmaps::Top::Srgb
                } else {
                    mipmaps::Top::Bytes
                };
                let encoding = mipmaps::Encoding {
                    srgb: face_srgb,
                    ..Default::default()
                };
                let options = mipmaps::Options {
                    filter: mipmaps::Filter::Box,
                    border: false,
                    coverage: None,
                };
                let format = f.format;
                let mut chain = vec![f];
                if levels > 1 {
                    let top = mipmaps::Level::decode(
                        chain[0].width,
                        chain[0].height,
                        &chain[0].data,
                        format,
                        top,
                    );
                    let mut level = mipmaps::next_level(&top, &options, None);
                    drop(top);
                    for i in 1..levels as usize {
                        let next = (i + 1 < levels as usize)
                            .then(|| mipmaps::next_level(&level, &options, None));
                        let (w, h) = (level.width, level.height);
                        chain.push(Image {
                            width: w,
                            height: h,
                            format,
                            data: level.into_encode(i, format, &encoding),
                        });
                        if let Some(next) = next {
                            level = next;
                        } else {
                            break;
                        }
                    }
                }
                chain
            })
            .collect()
    };
    let format = chains[0][0].format;
    let mips = chains
        .into_iter()
        .flatten()
        .map(|mut level| {
            level.flip_rows();
            MipLevel {
                width: level.width,
                height: level.height,
                data: level.data,
            }
        })
        .collect();
    Ok(ImportedTexture {
        name: asset_name(source),
        width: size,
        height: size,
        original_width: original.0,
        original_height: original.1,
        format,
        srgb: srgb && format == TextureFormat::Rgba8,
        mips,
        wrap_u: settings.wrap_u,
        wrap_v: settings.wrap_v,
        wrap_w: settings.wrap_w,
        filter: settings.filter,
        aniso: settings.aniso,
        mip_bias: settings.mip_bias,
        is_readable: settings.is_readable,
        has_alpha,
        sprites: Vec::new(),
        import_settings_hash: settings.hash(),
        settings,
        layers: 6,
        blocks: None,
        crunched: None,
        uncompressed: false,
        usage_mode: 0,
        approximation: None,
        bc7: None,
        source_format: None,
        mips_blob: None,
        stored_mip_count: 0,
        blocks_top_down: false,
        deferred_block_format: None,
        deferred_crunch_format: None,
    })
}

/// The size after non-power-of-two scaling. Power-of-two sizes are kept.
pub fn npot_size(width: u32, height: u32, mode: NpotScale) -> (u32, u32) {
    if mode == NpotScale::None || (width.is_power_of_two() && height.is_power_of_two()) {
        return (width, height);
    }
    let scale = |v: u32| match mode {
        NpotScale::None => v,
        NpotScale::ToLarger => v.next_power_of_two(),
        NpotScale::ToSmaller => prev_power_of_two(v),
        // Mathf.ClosestPowerOfTwo: ties go to the larger.
        NpotScale::ToNearest => {
            let (lo, hi) = (prev_power_of_two(v), v.next_power_of_two());
            if v - lo < hi - v { lo } else { hi }
        }
    };
    (scale(width), scale(height))
}

fn prev_power_of_two(v: u32) -> u32 {
    if v == 0 {
        1
    } else {
        1 << (31 - v.leading_zeros())
    }
}

/// Computes the final imported 2D texture dimensions after NPOT scaling and `maxTextureSize`
/// clamping, matching [`import_texture`].
pub fn imported_2d_dimensions(width: u32, height: u32, settings: &TextureSettings) -> (u32, u32) {
    let (w, h) = npot_size(width, height, settings.npot_scale);
    fit_max_size(w, h, settings.max_size)
}

/// The size after the max-size clamp: when the larger side exceeds `max`, the image is scaled so
/// that side is exactly `max`, keeping the aspect ratio (each side at least 1).
pub fn fit_max_size(width: u32, height: u32, max: u32) -> (u32, u32) {
    let largest = width.max(height);
    if largest <= max {
        return (width, height);
    }
    let scale = max as f64 / largest as f64;
    let fit = |v: u32| ((v as f64 * scale).round() as u32).clamp(1, max);
    (fit(width), fit(height))
}

/// A decoded image: RGBA rows, top-down until [`Image::flip_rows`].
#[derive(Clone)]
struct Image {
    width: u32,
    height: u32,
    format: TextureFormat,
    data: Vec<u8>,
}

/// A 16-bit sample as the byte nearest v / 257, as the Editor narrows deep channels
/// (tests/projects/textureimport Psd16*, TiffDeepExtra).
fn narrow_u16(v: u16) -> u8 {
    ((u32::from(v) + 128) / 257) as u8
}

/// How much of an image [`guid_only_image_size`] reads: its first MiB, a TIFF whole (its directory
/// may follow the image data); `None` for the whole file.
pub fn guid_only_header_len(source: &Path) -> Option<usize> {
    let tiff = source
        .extension()
        .and_then(|e| e.to_str())
        .is_some_and(|e| e.eq_ignore_ascii_case("tif") || e.eq_ignore_ascii_case("tiff"));
    (!tiff).then_some(1 << 20)
}

/// An image's size from the start of its file ([`guid_only_header_len`]), read for the format
/// [`decode`] takes it as (its content, else its extension); `None` where the header does not
/// give it.
pub fn guid_only_image_size(source: &Path, bytes: &[u8]) -> Option<(u32, u32)> {
    let bytes = &bytes[..bytes
        .len()
        .min(guid_only_header_len(source).unwrap_or(usize::MAX))];
    if bytes.starts_with(b"8BPS")
        || source
            .extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("psd"))
    {
        // A Photoshop file's header: height, then width, big-endian at 14.
        let at = |i: usize| Some(u32::from_be_bytes(bytes.get(i..i + 4)?.try_into().ok()?));
        return Some((at(18)?, at(14)?));
    }
    let format = image::guess_format(bytes)
        .ok()
        .or_else(|| image::ImageFormat::from_path(source).ok())?;
    if format == image::ImageFormat::OpenExr {
        // The rectangle the decoder reads: an RGB(A) image's display window (the image crate's),
        // else the first layer's data window (decode_exr_channels).
        let meta =
            exr::meta::MetaData::read_from_buffered(std::io::Cursor::new(bytes), false).ok()?;
        let first = meta.headers.first()?;
        let rgb = meta.headers.iter().any(|header| {
            ["R", "G", "B"].iter().all(|name| {
                header
                    .channels
                    .list
                    .iter()
                    .any(|c| c.name.eq_case_insensitive(name))
            })
        });
        let size = if rgb {
            first.shared_attributes.display_window.size
        } else {
            first.layer_size
        };
        return Some((size.width() as u32, size.height() as u32));
    }
    if format == image::ImageFormat::Tiff
        && let Ok(Some((width, height, _))) = tiff_samples::decode(bytes)
    {
        return Some((width, height));
    }
    match image::ImageReader::with_format(std::io::Cursor::new(bytes), format).into_dimensions() {
        Ok(dims) => Some(dims),
        Err(_) if format == image::ImageFormat::Tga => {
            let patched = patch_24bit_tga_alpha_bits(bytes)?;
            image::ImageReader::with_format(std::io::Cursor::new(&patched), format)
                .into_dimensions()
                .ok()
        }
        Err(_) => None,
    }
}

/// Returns a copy of a 24-bit truecolor TGA with nonzero attribute bits in byte 17 cleared
/// (SpeedTree Modeler writes `0x08` on opaque 24-bit TGAs; Unity ignores those bits when pixel
/// depth is 24, whereas `image` rejects the header).
fn patch_24bit_tga_alpha_bits(bytes: &[u8]) -> Option<Vec<u8>> {
    if bytes.len() >= 18 && matches!(bytes[2], 2 | 10) && bytes[16] == 24 && (bytes[17] & 0x0f) != 0
    {
        let mut patched = bytes.to_vec();
        patched[17] &= !0x0f;
        Some(patched)
    } else {
        None
    }
}

/// Whether an image whose `.meta` holds its GUID alone takes the texture importer's oldest
/// settings, which make it a cube map laid out automatically: only where that layout is measured
/// for its size ([`cubemap::UnmeasuredAutoCubemap`]); one whose size its header does not give, or
/// of another aspect, keeps the new-asset settings, as before (the runtime warns). One rule for the
/// import, the importer's settings and the sections written (tests/projects/guidonlymetas aspect.*).
pub fn guid_only_cube_measured(source: &Path, bytes: &[u8]) -> bool {
    guid_only_image_size(source, bytes).is_some_and(|(w, h)| cubemap::layout(w, h, 6).is_ok())
}

/// The screen gamma a PNG's gamma is corrected for, 2.2 in the PNG fixed point (gamma x 100000).
const PNG_SCREEN_GAMMA: f64 = 220_000.0;
/// The PNG fixed point's one.
const PNG_FP_1: f64 = 100_000.0;
/// How far from one (in the fixed point) the product of the file's and the screen's gamma must be
/// for a correction to apply: 5%.
const PNG_GAMMA_THRESHOLD: f64 = 5_000.0;
/// The gAMA values libpng accepts (x 100000); others are ignored (gamma.Gamma0, gamma.Gamma10).
const PNG_GAMMA_RANGE: std::ops::RangeInclusive<u32> = 16..=625_000_000;

/// The exponent a PNG's samples are raised to for its gamma `file_gamma` (the gAMA value x 100000;
/// an sRGB chunk stands for 45455), or `None` where none applies: a gamma libpng rejects
/// ([`PNG_GAMMA_RANGE`]), or one whose correction for the 2.2 screen gamma is within 5% of none.
/// The exponent is 1 / (file x screen), rounded in the PNG fixed point, as libpng computes it
/// (matches the Unity 6000.0.71f1 Editor for every 8-bit value at the gammas 1.0, 0.5, 2.2, 0.43,
/// 0.47, 0.45455, 0, 0.0001, and with an sRGB chunk, tests/projects/textureplatforms gamma.*; the
/// range's upper end is libpng's, unmeasured).
fn png_gamma_exponent(file_gamma: u32) -> Option<f64> {
    if !PNG_GAMMA_RANGE.contains(&file_gamma) {
        return None;
    }
    let product = (PNG_SCREEN_GAMMA * f64::from(file_gamma) / PNG_FP_1 + 0.5).floor();
    if (product - PNG_FP_1).abs() <= PNG_GAMMA_THRESHOLD {
        return None;
    }
    let fixed = (1e15 / f64::from(file_gamma) / PNG_SCREEN_GAMMA + 0.5).floor();
    Some(fixed / PNG_FP_1)
}

/// The gamma an sRGB chunk stands for (1 / 2.2 in the PNG fixed point).
const PNG_SRGB_GAMMA: u32 = 45_455;

/// The gamma a PNG file declares before its palette and image data (x 100000): an sRGB chunk's,
/// which wins over a gAMA chunk on either side of it, else the first gAMA chunk's value. A chunk
/// after the palette is out of place and ignored, as libpng ignores it (gamma.Gamma100000Late;
/// an sRGB chunk there unmeasured).
fn png_file_gamma(bytes: &[u8]) -> Option<u32> {
    const SIGNATURE: usize = 8;
    let mut at = SIGNATURE;
    let mut gama = None;
    while let Some(header) = bytes.get(at..at + 8) {
        let len = u32::from_be_bytes(header[..4].try_into().unwrap()) as usize;
        let kind = &header[4..8];
        if kind == b"PLTE" || kind == b"IDAT" || kind == b"IEND" {
            break;
        }
        let data = bytes.get(at + 8..(at + 8).checked_add(len)?)?;
        match kind {
            b"sRGB" => return Some(PNG_SRGB_GAMMA),
            b"gAMA" if gama.is_none() && len == 4 => {
                gama = Some(u32::from_be_bytes(data.try_into().unwrap()))
            }
            _ => {}
        }
        at += 12 + len;
    }
    gama
}

/// `sample` of `max` (255 or 65535) raised to `exponent`, as the nearest byte; 0 and `max` stay.
fn gamma_corrected(sample: u16, max: u16, exponent: f64) -> u8 {
    if sample == 0 {
        return 0;
    }
    if sample >= max {
        return 255;
    }
    (255.0 * (f64::from(sample) / f64::from(max)).powf(exponent) + 0.5).floor() as u8
}

/// A PNG's pixels as RGBA bytes with its gamma applied to the colour (not the alpha): an 8-bit
/// image through a table of its 256 values, a 16-bit one at 16 bits before narrowing (matches the
/// Unity 6000.0.71f1 Editor, tests/projects/textureplatforms gamma.Gamma100000Deep; the 256 values
/// it holds are measured, the rounding of the others between them is not).
fn png_with_gamma(image: image::DynamicImage, exponent: f64) -> Vec<u8> {
    use image::DynamicImage::{ImageLuma16, ImageLumaA16, ImageRgb16, ImageRgba16};
    if matches!(
        image,
        ImageLuma16(_) | ImageLumaA16(_) | ImageRgb16(_) | ImageRgba16(_)
    ) {
        let table: Vec<u8> = (0..=u16::MAX)
            .map(|v| gamma_corrected(v, u16::MAX, exponent))
            .collect();
        let deep = image.into_rgba16().into_raw();
        let mut data = Vec::with_capacity(deep.len());
        for pixel in deep.chunks_exact(4) {
            for &c in &pixel[..3] {
                data.push(table[usize::from(c)]);
            }
            data.push(narrow_u16(pixel[3]));
        }
        return data;
    }
    let table: Vec<u8> = (0..=255u16)
        .map(|v| gamma_corrected(v, 255, exponent))
        .collect();
    let mut data = image.into_rgba8().into_raw();
    for pixel in data.chunks_exact_mut(4) {
        for c in &mut pixel[..3] {
            *c = table[usize::from(*c)];
        }
    }
    data
}

/// Decodes an image file; `remove_matte` applies to Photoshop files ([`psd::decode`]),
/// `png_gamma` to PNG files ([`png_gamma_exponent`]).
fn decode(source: &Path, bytes: &[u8], remove_matte: bool, png_gamma: bool) -> Result<Image> {
    if is_git_lfs_pointer(bytes) {
        return Err(GitLfsPointerError.into());
    }
    let ext = source
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    if bytes.starts_with(b"8BPS") || (ext == "psd" && !bytes.is_empty()) {
        // Photoshop: Unity imports the flattened image.
        let (width, height, data) = psd::decode(bytes, remove_matte)?;
        return Ok(Image {
            width,
            height,
            format: TextureFormat::Rgba8,
            data,
        });
    }
    // The content decides (some projects have JPEGs named `.png`), the extension is the fallback.
    let format = match image::guess_format(bytes) {
        Ok(format) => format,
        Err(_) => match image::ImageFormat::from_extension(&ext) {
            Some(format) => format,
            None => bail!("unrecognized image format"),
        },
    };
    if format == image::ImageFormat::Tiff
        && let Some((width, height, data)) = tiff_samples::decode(bytes)?
    {
        return Ok(Image {
            width,
            height,
            format: TextureFormat::Rgba8,
            data,
        });
    }
    let exponent = if png_gamma && format == image::ImageFormat::Png {
        png_file_gamma(bytes).and_then(png_gamma_exponent)
    } else {
        None
    };
    let image = match image::load_from_memory_with_format(bytes, format) {
        Ok(image) => image,
        // The image crate reads only RGB(A) EXR layers; Unity also imports single-channel and
        // luminance ones.
        Err(_) if format == image::ImageFormat::OpenExr => return decode_exr_channels(bytes),
        // Nor colour-mapped TGA, nor 24-bit truecolor TGA with nonzero attribute bits.
        Err(e) if format == image::ImageFormat::Tga => {
            if let Some(patched) = patch_24bit_tga_alpha_bits(bytes) {
                image::load_from_memory_with_format(&patched, format)?
            } else {
                return decode_color_mapped_tga(bytes).ok_or(e).map_err(Into::into);
            }
        }
        Err(e) => return Err(e.into()),
    };
    let (width, height) = (image.width(), image.height());
    Ok(match image {
        image::DynamicImage::ImageRgb32F(_) | image::DynamicImage::ImageRgba32F(_) => {
            let rgba = image.into_rgba32f();
            let mut data = Vec::with_capacity(rgba.len() * 4);
            for v in rgba.into_raw() {
                data.extend_from_slice(&v.to_le_bytes());
            }
            Image {
                width,
                height,
                format: TextureFormat::Rgba32F,
                data,
            }
        }
        _ => Image {
            width,
            height,
            format: TextureFormat::Rgba8,
            data: match exponent {
                Some(exponent) => png_with_gamma(image, exponent),
                None => image.into_rgba8().into_raw(),
            },
        },
    })
}

/// An EXR of any channel layout: R, G, B, A by name (`Y` for luminance, else the first channel
/// stands for red); missing colour channels are 0 (grey when only `Y`), missing alpha is 1.
fn decode_exr_channels(bytes: &[u8]) -> Result<Image> {
    use exr::prelude::{ReadChannels, ReadLayers};
    let image = exr::prelude::read()
        .no_deep_data()
        .largest_resolution_level()
        .all_channels()
        .first_valid_layer()
        .all_attributes()
        .from_buffered(std::io::Cursor::new(bytes))?;
    let layer = &image.layer_data;
    let (width, height) = (layer.size.width(), layer.size.height());
    let channels = &layer.channel_data.list;
    let find = |name: &str| channels.iter().find(|c| c.name.eq_case_insensitive(name));
    let luma = find("Y");
    let red = find("R").or(luma).or(channels.first());
    let (green, blue) = match (find("G"), find("B")) {
        (None, None) if luma.is_some() => (luma, luma),
        found => found,
    };
    let alpha = find("A");
    let mut data = Vec::with_capacity(width * height * 16);
    for i in 0..width * height {
        let sample = |c: Option<&exr::prelude::AnyChannel<exr::prelude::FlatSamples>>, default| {
            c.map_or(default, |c| c.sample_data.value_by_flat_index(i).to_f32())
        };
        for v in [
            sample(red, 0.0),
            sample(green, 0.0),
            sample(blue, 0.0),
            sample(alpha, 1.0),
        ] {
            data.extend_from_slice(&v.to_le_bytes());
        }
    }
    Ok(Image {
        width: width as u32,
        height: height as u32,
        format: TextureFormat::Rgba32F,
        data,
    })
}

/// A colour-mapped TGA (image type 1, or 9 when RLE-compressed) with 8- or 16-bit indices into a
/// 15/16/24/32-bit palette. `None` when the file is not one (or is truncated).
fn decode_color_mapped_tga(bytes: &[u8]) -> Option<Image> {
    let header = bytes.get(..18)?;
    let u16_at = |i: usize| u16::from_le_bytes([header[i], header[i + 1]]) as usize;
    let (id_len, map_type, image_type) = (header[0] as usize, header[1], header[2]);
    let (map_first, map_len, entry_bits) = (u16_at(3), u16_at(5), header[7] as usize);
    let (width, height, index_bits, descriptor) = (u16_at(12), u16_at(14), header[16], header[17]);
    if map_type != 1
        || !matches!(image_type, 1 | 9)
        || !matches!(index_bits, 8 | 16)
        || width == 0
        || height == 0
    {
        return None;
    }
    let entry_bytes = entry_bits.div_ceil(8);
    let palette_bytes = bytes.get(18 + id_len..18 + id_len + map_len * entry_bytes)?;
    let palette: Vec<[u8; 4]> = palette_bytes
        .chunks_exact(entry_bytes)
        .map(|e| match entry_bytes {
            4 => [e[2], e[1], e[0], e[3]],
            3 => [e[2], e[1], e[0], 255],
            _ => {
                // ARRRRRGG GGGBBBBB, little-endian.
                let v = u16::from_le_bytes([e[0], e[1]]);
                let c = |shift: u16| (((v >> shift) & 31) * 255 / 31) as u8;
                [c(10), c(5), c(0), 255]
            }
        })
        .collect();
    let mut data = &bytes[18 + id_len + map_len * entry_bytes..];
    let index_bytes = index_bits as usize / 8;
    let read_index = |data: &mut &[u8]| -> Option<usize> {
        let (index, rest) = data.split_at_checked(index_bytes)?;
        *data = rest;
        let index = if index_bytes == 1 {
            index[0] as usize
        } else {
            u16::from_le_bytes([index[0], index[1]]) as usize
        };
        index.checked_sub(map_first)
    };
    let mut pixels: Vec<[u8; 4]> = Vec::with_capacity(width * height);
    while pixels.len() < width * height {
        let (count, repeat) = if image_type == 9 {
            let (&packet, rest) = data.split_first()?;
            data = rest;
            ((packet & 0x7f) as usize + 1, packet & 0x80 != 0)
        } else {
            (width * height, false)
        };
        if repeat {
            let color = *palette.get(read_index(&mut data)?)?;
            pixels.extend(std::iter::repeat_n(color, count));
        } else {
            for _ in 0..count {
                pixels.push(*palette.get(read_index(&mut data)?)?);
            }
        }
    }
    pixels.truncate(width * height);
    // Rows are bottom-up unless descriptor bit 5 says top-down.
    if descriptor & 0x20 == 0 {
        pixels = pixels.chunks(width).rev().flatten().copied().collect();
    }
    Some(Image {
        width: width as u32,
        height: height as u32,
        format: TextureFormat::Rgba8,
        data: pixels.into_iter().flatten().collect(),
    })
}

fn read_f32(bytes: &[u8]) -> f32 {
    f32::from_le_bytes(bytes.try_into().unwrap())
}

impl Image {
    /// HDR colour in a gamma-space project: each colour channel through Unity's
    /// LinearToGammaSpace (the sRGB curve, values above 1 raised to 1/2.2). Measured on the
    /// 6000.0 Editor: an EXR cubemap's 0.18, 0.10 and 1.19 import as 0.46, 0.35 and 1.08.
    fn linear_to_gamma(&mut self) {
        for texel in self.data.chunks_exact_mut(16) {
            for c in 0..3 {
                let at = c * 4;
                let v = f32::from_le_bytes(texel[at..at + 4].try_into().unwrap());
                let encoded = unbound_bundle::specular::linear_to_gamma_channel(v);
                texel[at..at + 4].copy_from_slice(&encoded.to_le_bytes());
            }
        }
    }

    /// Float texels as bytes (each channel clamped to 0..1 and rounded).
    fn into_bytes(self) -> Image {
        if self.format != TextureFormat::Rgba32F {
            return self;
        }
        let data = self
            .data
            .as_chunks::<4>()
            .0
            .iter()
            .map(|c| (f32::from_le_bytes(*c).clamp(0.0, 1.0) * 255.0 + 0.5) as u8)
            .collect();
        Image {
            format: TextureFormat::Rgba8,
            data,
            ..self
        }
    }

    fn set_opaque(&mut self) {
        match self.format {
            TextureFormat::Rgba8 => self
                .data
                .as_chunks_mut::<4>()
                .0
                .iter_mut()
                .for_each(|p| p[3] = 255),
            TextureFormat::Rgba32F => self
                .data
                .as_chunks_mut::<16>()
                .0
                .iter_mut()
                .for_each(|p| p[12..].copy_from_slice(&1f32.to_le_bytes())),
        }
    }

    /// Alpha from the mean of the colour channels, rounded down (measured on the 6000.0 Editor).
    fn alpha_from_gray(&mut self) {
        match self.format {
            TextureFormat::Rgba8 => self.data.as_chunks_mut::<4>().0.iter_mut().for_each(|p| {
                p[3] = ((p[0] as u32 + p[1] as u32 + p[2] as u32) / 3) as u8;
            }),
            TextureFormat::Rgba32F => self.data.as_chunks_mut::<16>().0.iter_mut().for_each(|p| {
                let c = |i: usize| read_f32(&p[i * 4..i * 4 + 4]);
                let mean = (c(0) + c(1) + c(2)) / 3.0;
                p[12..].copy_from_slice(&mean.to_le_bytes());
            }),
        }
    }

    /// A Cookie texture: the Editor keeps only its alpha (an Alpha8 texture: what the alpha
    /// source gives, so an opaque image's cookie is white; measured with the URP probe's
    /// cookie_directional scenario, tests/projects/urp). Every channel holds it here, so a
    /// shader reading the colour (as URP does from an RGBA texture) or the alpha sees the same
    /// value.
    fn alpha_to_all_channels(&mut self) {
        match self.format {
            TextureFormat::Rgba8 => self.data.as_chunks_mut::<4>().0.iter_mut().for_each(|p| {
                *p = [p[3]; 4];
            }),
            TextureFormat::Rgba32F => self.data.as_chunks_mut::<16>().0.iter_mut().for_each(|p| {
                let alpha: [u8; 4] = p[12..].try_into().unwrap();
                for c in 0..3 {
                    p[c * 4..c * 4 + 4].copy_from_slice(&alpha);
                }
            }),
        }
    }

    fn has_alpha(&self) -> bool {
        match self.format {
            TextureFormat::Rgba8 => self.data.as_chunks::<4>().0.iter().any(|p| p[3] < 255),
            TextureFormat::Rgba32F => self
                .data
                .as_chunks::<16>()
                .0
                .iter()
                .any(|p| read_f32(&p[12..]) < 1.0),
        }
    }

    /// "Alpha is transparency" (matching the Unity 6000.0.71f1 Editor's output in
    /// tests/projects/textureimport byte for byte): every fully transparent texel takes
    /// the colour of one visible texel (alpha > 0) and keeps alpha 0, so filtering does not
    /// bleed the colour hidden under transparent areas into the edges. The visible texel is
    /// found by jump flooding on the bottom-up image: each texel starts with itself if visible,
    /// then for steps k = min(max(w, h) / 2, 16), k / 2, ..., 1 looks at its own candidate and
    /// those of the texels k left, right, below and above (in that order), keeping the first
    /// one nearest in Manhattan distance. Texels the flood never reaches keep their colour.
    fn dilate_transparent(&mut self) {
        if self.format != TextureFormat::Rgba8 {
            return;
        }
        let (w, h) = (self.width as usize, self.height as usize);
        // Rows are stored top-down here; the Editor floods bottom-up (y = 0 is the last row).
        dilate_rgba8(&mut self.data, w, h, true);
    }

    fn resize(self, width: u32, height: u32, algorithm: ResizeAlgorithm) -> Result<Image> {
        Ok(match algorithm {
            ResizeAlgorithm::Mitchell => resize::mitchell(&self, width, height),
            ResizeAlgorithm::Bilinear => self.resample_bilinear(width, height),
        })
    }

    /// The Bilinear resize algorithm, measured on the 6000.0 Editor: each axis apart, x first,
    /// interpolating the two texels around each texel centre, bytes rounded down after each pass.
    fn resample_bilinear(&self, width: u32, height: u32) -> Image {
        let taps = |n: u32, dn: u32| -> Vec<(usize, usize, f64)> {
            (0..dn)
                .map(|x| {
                    let u = (x as f64 + 0.5) * n as f64 / dn as f64 - 0.5;
                    let i = u.floor();
                    let clamp = |v: f64| v.clamp(0.0, n as f64 - 1.0) as usize;
                    (clamp(i), clamp(i + 1.0), u - i)
                })
                .collect()
        };
        let bpp = self.format.bytes_per_pixel();
        let lerp = |a: &[u8], b: &[u8], t: f64, out: &mut Vec<u8>| match self.format {
            TextureFormat::Rgba8 => (0..4)
                .for_each(|c| out.push((a[c] as f64 * (1.0 - t) + b[c] as f64 * t).floor() as u8)),
            TextureFormat::Rgba32F => (0..4).for_each(|c| {
                let (a, b) = (
                    read_f32(&a[c * 4..c * 4 + 4]),
                    read_f32(&b[c * 4..c * 4 + 4]),
                );
                out.extend_from_slice(&(a * (1.0 - t as f32) + b * t as f32).to_le_bytes());
            }),
        };
        let w = self.width as usize;
        let dw = width as usize;
        let x_taps = taps(self.width, width);
        let y_taps = taps(self.height, height);
        let resample_row = |y: usize, dst: &mut Vec<u8>| {
            dst.clear();
            let row_base = y * w;
            for &(a, b, t) in &x_taps {
                let at = |x: usize| &self.data[(row_base + x) * bpp..(row_base + x + 1) * bpp];
                lerp(at(a), at(b), t, dst);
            }
        };
        let mut cache: [(Option<usize>, Vec<u8>); 2] = [
            (None, Vec::with_capacity(dw * bpp)),
            (None, Vec::with_capacity(dw * bpp)),
        ];
        let mut data = Vec::with_capacity(dw * height as usize * bpp);
        for &(ya, yb, t) in &y_taps {
            let ia = if cache[0].0 == Some(ya) {
                0
            } else if cache[1].0 == Some(ya) {
                1
            } else {
                let slot = if cache[0].0 == Some(yb) { 1 } else { 0 };
                resample_row(ya, &mut cache[slot].1);
                cache[slot].0 = Some(ya);
                slot
            };
            let ib = if ya == yb {
                ia
            } else if cache[0].0 == Some(yb) {
                0
            } else if cache[1].0 == Some(yb) {
                1
            } else {
                let slot = 1 - ia;
                resample_row(yb, &mut cache[slot].1);
                cache[slot].0 = Some(yb);
                slot
            };
            let (row_a, row_b) = (&cache[ia].1, &cache[ib].1);
            for x in 0..dw {
                let start = x * bpp;
                lerp(
                    &row_a[start..start + bpp],
                    &row_b[start..start + bpp],
                    t,
                    &mut data,
                );
            }
        }
        Image {
            width,
            height,
            format: self.format,
            data,
        }
    }

    /// sRGB bytes as linear float.
    fn into_linear_float(self) -> Image {
        if self.format != TextureFormat::Rgba8 {
            return self;
        }
        let table = srgb_to_linear_table();
        let data = self
            .data
            .as_chunks::<4>()
            .0
            .iter()
            .flat_map(|p| {
                [
                    table[p[0] as usize],
                    table[p[1] as usize],
                    table[p[2] as usize],
                    p[3] as f32 / 255.0,
                ]
            })
            .flat_map(f32::to_le_bytes)
            .collect();
        Image {
            width: self.width,
            height: self.height,
            format: TextureFormat::Rgba32F,
            data,
        }
    }

    /// Alpha-is-transparency of a flipbook as the 6000.0 Editor applies it: the jump flood of
    /// [`Image::dilate_transparent`] runs over the first `cell_w` x `cell_h` texels of the whole
    /// image in bottom-up row order, read as one cell-sized image; the texels after them keep
    /// their colour. (Each 64x64 cell of a 128x64 two-column flipbook is filled in its bottom 32
    /// rows only; measured texel for texel in tests/projects/texturearrays.)
    fn dilate_flipbook_prefix(&mut self, cell_w: u32, cell_h: u32) {
        if self.format != TextureFormat::Rgba8 {
            return;
        }
        let len = (cell_w * cell_h) as usize * 4;
        self.flip_rows();
        dilate_rgba8(
            &mut self.data[..len],
            cell_w as usize,
            cell_h as usize,
            false,
        );
        self.flip_rows();
    }

    /// The `width` x `height` texels at (`x`, `y`) (top-down rows, as the image).
    fn crop(&self, x: u32, y: u32, width: u32, height: u32) -> Image {
        let bpp = self.format.bytes_per_pixel();
        let mut data = Vec::with_capacity((width * height) as usize * bpp);
        for row in y..y + height {
            let start = ((row * self.width + x) as usize) * bpp;
            data.extend_from_slice(&self.data[start..start + width as usize * bpp]);
        }
        Image {
            width,
            height,
            format: self.format,
            data,
        }
    }

    /// Top-down to Unity's bottom-up row order.
    fn flip_rows(&mut self) {
        flip_rows(
            &mut self.data,
            self.width as usize * self.format.bytes_per_pixel(),
        );
    }
}

/// Dilates transparent (alpha == 0) RGBA8 texels in place using the importer's jump flood
/// (`MAX_STEP = 16`). `top_down` selects whether `data` stores rows top-down (converted to Unity's
/// bottom-up order for the flood) or already bottom-up.
pub fn dilate_rgba8(data: &mut [u8], w: usize, h: usize, top_down: bool) {
    /// The importer's longest jump.
    const MAX_STEP: usize = 16;
    let index = |x: usize, y: usize| {
        let row = if top_down { h - 1 - y } else { y };
        row * w + x
    };
    crate::dilate::jump_flood_with(
        w,
        h,
        MAX_STEP,
        data,
        |data, x, y| data[index(x, y) * 4 + 3] != 0,
        |data, x, y, (sx, sy)| {
            let i = index(x, y) * 4;
            let s = index(sx as usize, sy as usize) * 4;
            let color: [u8; 3] = data[s..s + 3].try_into().unwrap();
            data[i..i + 3].copy_from_slice(&color);
            data[i + 3] = 0;
        },
    );
}

/// Reverses the order of the rows (each `row_bytes` long) of an image in place: bottom-up to
/// top-down and back.
pub fn flip_rows(data: &mut [u8], row_bytes: usize) {
    if row_bytes == 0 {
        return;
    }
    let rows = data.len() / row_bytes;
    for y in 0..rows / 2 {
        let (top, bottom) = data.split_at_mut((rows - 1 - y) * row_bytes);
        top[y * row_bytes..(y + 1) * row_bytes].swap_with_slice(&mut bottom[..row_bytes]);
    }
}

/// Compresses an RGBA8 image into ETC2 RGB8 blocks (4×4, 8 bytes/block).
pub fn compress_etc2_rgb8(rgba: &[u8], width: u32, height: u32) -> Vec<u8> {
    etc::compress_level(rgba, width, height, bcn::BlockFormat::Etc2Rgb)
}

/// Compresses an RGBA8 image into ETC2 RGBA8 blocks (4×4, 16 bytes/block).
pub fn compress_etc2_rgba8(rgba: &[u8], width: u32, height: u32) -> Vec<u8> {
    etc::compress_level(rgba, width, height, bcn::BlockFormat::Etc2Rgba8)
}

/// Compresses an RGBA8 image into ASTC 4×4 LDR blocks (4×4, 16 bytes/block).
pub fn compress_astc_4x4(rgba: &[u8], width: u32, height: u32) -> Vec<u8> {
    astc::compress(rgba, width, height, bcn::BlockFormat::Astc4x4)
}

/// Compresses one RGBA8 2D mip level into the requested LDR mobile block format
/// (LDR ASTC 4×4..12×12, ETC1, ETC2 RGB/RGBA1/RGBA8, or EAC R/RG).
/// Returns `None` for non-LDR or desktop BC formats or if `rgba` is too short.
pub fn compress_ldr_block_level(
    rgba: &[u8],
    width: u32,
    height: u32,
    format: BlockFormat,
    quality: i32,
) -> Option<Vec<u8>> {
    let expected = (width.max(1) as usize)
        .checked_mul(height.max(1) as usize)
        .and_then(|px| px.checked_mul(4))?;
    if rgba.len() < expected {
        return None;
    }
    if format.is_astc() && !format.is_astc_hdr() {
        return Some(
            astc::Encoder::new(format, quality.clamp(0, 100), 0).compress(rgba, width, height),
        );
    }
    if format.is_etc() {
        return Some(etc::compress_level(rgba, width, height, format));
    }
    None
}

/// Compresses one RGBA8 2D mip level into a desktop LDR BCn block format (`Bc1`, `Bc3`, `Bc4`,
/// `Bc5`, or `Bc7`). Returns `None` for non-LDR-BC formats or if `rgba` is too short.
pub fn compress_bcn_level(
    rgba: &[u8],
    width: u32,
    height: u32,
    format: BlockFormat,
) -> Option<Vec<u8>> {
    let expected = (width.max(1) as usize)
        .checked_mul(height.max(1) as usize)
        .and_then(|px| px.checked_mul(4))?;
    if rgba.len() < expected {
        return None;
    }
    if matches!(
        format,
        BlockFormat::Bc1
            | BlockFormat::Bc3
            | BlockFormat::Bc4
            | BlockFormat::Bc5
            | BlockFormat::Bc7
    ) {
        return Some(bcn::compress_level(format, rgba, width, height));
    }
    None
}

/// sRGB-encoded byte to linear float.
fn srgb_to_linear_table() -> &'static [f32; 256] {
    static TABLE: OnceLock<[f32; 256]> = OnceLock::new();
    TABLE.get_or_init(|| {
        std::array::from_fn(|i| {
            let c = i as f32 / 255.0;
            if c <= 0.04045 {
                c / 12.92
            } else {
                ((c + 0.055) / 1.055).powf(2.4)
            }
        })
    })
}

mod astc;
mod bcn;
pub mod crunch;
pub mod etc;
pub mod ihv;
pub mod layered;
/// One compressed texel, with caller-owned input and no per-read allocation.
pub fn decode_block_texel(format: BlockFormat, block: &[u8], index: usize) -> Option<[f32; 4]> {
    if block.len() < format.block_bytes()
        || index >= (format.footprint() * format.footprint()) as usize
    {
        return None;
    }
    if format.is_eac() {
        return Some(etc::decode_eac_texel(format, block, index).map(|v| f32::from(v) / 255.0));
    }
    if format.is_astc_hdr() {
        const MAX_ASTC_COMPONENTS: usize = 12 * 12 * 4;
        let mut texels = [0.0; MAX_ASTC_COMPONENTS];
        let count = (format.footprint() * format.footprint() * 4) as usize;
        if astc::decode_hdr_block(
            format,
            block[..16].try_into().unwrap(),
            &mut texels[..count],
        ) {
            return Some(texels[index * 4..index * 4 + 4].try_into().unwrap());
        }
    }
    if format.is_astc() {
        let mut texels = [0u8; 12 * 12 * 4];
        let count = (format.footprint() * format.footprint() * 4) as usize;
        if !astc::decode_byte_block(
            format,
            block[..16].try_into().unwrap(),
            &mut texels[..count],
        ) {
            return None;
        }
        return Some(std::array::from_fn(|c| {
            f32::from(texels[index * 4 + c]) / 255.0
        }));
    }
    if format == BlockFormat::Bc6h {
        // Floats (RGB; alpha 1), unclamped.
        let mut texels = [0.0f32; 16 * 3];
        bcn::bc6h_block_f32(block, &mut texels);
        let [r, g, b] = texels[index * 3..index * 3 + 3].try_into().unwrap();
        return Some([r, g, b, 1.0]);
    }
    let mut texels = [[0; 4]; 16];
    bcn::decode_block_into(format, block, false, &mut texels);
    Some(texels[index].map(|v| f32::from(v) / 255.0))
}
pub use astc::{decode_f32 as decode_blocks_f32, decode_hdr_block};
pub use bcn::{
    BlockFormat, compress_editor_level, compress_level, compress_runtime_level, decode_bc6h_f32,
    decode_level as decode_blocks, decode_level_as_gpu,
};
pub use unbound_bundle::specular::convolve_default_reflection_rgba16f;

/// A cube's mip chain as the texture importer convolves a cubemap for glossy reflection
/// (Convolution Type: Specular): `faces` are six square faces of `size` texels a side, linear
/// RGBA floats in Unity's order (+x, -x, +y, -y, +z, -z), rows from the top. Every level down
/// to one texel, level by level, each face's texels in the same layout.
pub fn convolve_cube(size: u32, faces: &[Vec<f32>; 6]) -> Vec<[Vec<f32>; 6]> {
    let images: Vec<Image> = faces
        .iter()
        .map(|face| Image {
            width: size,
            height: size,
            format: TextureFormat::Rgba32F,
            data: face.iter().flat_map(|v| v.to_le_bytes()).collect(),
        })
        .collect();
    let chains = specular::convolve(&images);
    let levels = chains.first().map_or(0, Vec::len);
    (0..levels)
        .map(|level| {
            std::array::from_fn(|face| {
                chains[face][level]
                    .data
                    .chunks_exact(4)
                    .map(|b| f32::from_le_bytes([b[0], b[1], b[2], b[3]]))
                    .collect()
            })
        })
        .collect()
}

mod cubemap;
mod mipmaps;
pub(crate) mod psd;
mod resize;
mod rgbm;
mod specular;
#[cfg(test)]
mod tests;
pub(crate) mod tiff_samples;
