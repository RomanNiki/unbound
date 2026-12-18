//! The structures the managed engine hands the renderer; see docs/RENDER_PROTOCOL.md. The layouts
//! are shared with `managed/UnityEngine/Graphics/RenderProtocol.cs`.
#![allow(missing_docs)]

pub use crate::commands;
pub use unbound_shaders::materials::PropName;

/// TexturePacket.depth_bits tag for 32-bit floating depth with an 8-bit stencil.
/// Positive 32 means depth without stencil; 16 and 24 retain their existing meanings.
pub const DEPTH32_STENCIL_BITS: i32 = -32;

/// TexturePacket.depth_bits tag for 24-bit depth without stencil; positive 24 keeps stencil.
pub const DEPTH24_BITS: i32 = -24;

pub use unbound_audio::Vector3;

#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct Vector4 {
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub w: f32,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct Color {
    pub r: f32,
    pub g: f32,
    pub b: f32,
    pub a: f32,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct Color32 {
    pub r: u8,
    pub g: u8,
    pub b: u8,
    pub a: u8,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct Rect {
    pub x: f32,
    pub y: f32,
    pub width: f32,
    pub height: f32,
}

/// Unity's column-major matrix: `m[col * 4 + row]` (m00, m10, m20, m30, m01, ...).
#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Matrix4x4 {
    pub m: [f32; 16],
}

impl Default for Matrix4x4 {
    fn default() -> Self {
        let mut m = [0.0; 16];
        m[0] = 1.0;
        m[5] = 1.0;
        m[10] = 1.0;
        m[15] = 1.0;
        Self { m }
    }
}

#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct SubMeshPacket {
    pub index_start: i32,
    pub index_count: i32,
    pub topology: i32,
    pub base_vertex: i32,
}

/// Sentinel `MeshPacket::submesh_count` indicating a deformed-geometry-only update carrying only
/// `positions`, `normals`, and `tangents` for an already-uploaded mesh with identical vertex count.
pub const MESH_PACKET_DEFORMED_ONLY: i32 = -1;

/// Sentinel `MeshPacket::submesh_count` indicating a direct native deformed-geometry upload from
/// `unbound-world`'s retained skinning output store, with the 64-bit output ID packed into
/// `(vertex_count as u32) | ((index_count as u32 as u64) << 32)`.
pub const MESH_PACKET_DEFORMED_NATIVE: i32 = -2;

/// Sentinel `MeshPacket::submesh_count` indicating a direct native particle/trail mesh upload from
/// `unbound-world`'s retained particle mesh staging store, with the 64-bit buffer ID packed into
/// `(vertex_count as u32) | ((index_count as u32 as u64) << 32)`.
pub const MESH_PACKET_PARTICLE_NATIVE: i32 = -3;

#[repr(C)]
#[derive(Debug)]
pub struct MeshPacket {
    pub vertex_count: i32,
    pub positions: *const Vector3,
    pub normals: *const Vector3,
    pub tangents: *const Vector4,
    pub colors: *const Vector4,
    /// Texture coordinate channels 0..7 (`TEXCOORD0..7`); null when a channel is unset.
    pub uv: [*const Vector4; 8],
    pub index_count: i32,
    pub indices: *const u32,
    pub submesh_count: i32,
    pub submeshes: *const SubMeshPacket,
}

/// Texture handle bits (render protocol 6, `NativeApi` version 13). The handles the managed side
/// allocates never set bits 62 and 63. A sampled binding (a material's texture property, a draw's
/// per-draw texture property, a global texture) may set [`handle::DEPTH_ELEMENT`]; every other use
/// of a handle (uploads, releases, targets, copies, main textures, storage images, kernels' and
/// read backs) must be plain. Anything else is rejected with an error.
pub mod handle {
    /// The render texture's depth buffer, sampled as `(d, 0, 0, 1)` (`RenderTextureSubElement.Depth`).
    pub const DEPTH_ELEMENT: u64 = 1 << 62;
    /// The render texture's stencil buffer, sampled as unsigned integer (`RenderTextureSubElement.Stencil`).
    pub const STENCIL_ELEMENT: u64 = 1 << 63;
    /// The bits no allocated handle uses.
    pub const RESERVED: u64 = DEPTH_ELEMENT | STENCIL_ELEMENT;
    /// The largest plain handle. Textures the renderer makes itself (`GrabPass` textures) count
    /// down from it, clear of the element bits and of the "no texture" `u64::MAX`.
    pub const PLAIN_MAX: u64 = !RESERVED;

    /// Which sub-element of a render texture a sampled handle selects.
    #[derive(Debug, Clone, Copy, PartialEq, Eq)]
    pub enum Element {
        Default,
        Depth,
        Stencil,
    }

    /// A handle with no element bits (`what` names its use in the error).
    pub fn plain(h: u64, what: &str) -> Result<u64, String> {
        if h & RESERVED != 0 {
            Err(format!(
                "{what}: texture handle {h:#x} carries reserved bits"
            ))
        } else {
            Ok(h)
        }
    }

    /// A sampled binding's handle: plain, [`DEPTH_ELEMENT`], or [`STENCIL_ELEMENT`] (never both).
    pub fn sampled(h: u64, what: &str) -> Result<u64, String> {
        sampled_with(h, || what)
    }

    /// Like [`sampled`], formatting the context label lazily only when the handle is invalid.
    #[inline]
    pub fn sampled_with<D: std::fmt::Display>(
        h: u64,
        what: impl FnOnce() -> D,
    ) -> Result<u64, String> {
        let elem = h & RESERVED;
        if elem == RESERVED {
            Err(format!(
                "{}: texture handle {h:#x} carries conflicting element bits",
                what()
            ))
        } else if elem != 0 && (h & !RESERVED) == 0 {
            Err(format!("{}: a sub-element names no texture", what()))
        } else {
            Ok(h)
        }
    }

    /// A sampled binding's texture and whether it samples the depth element.
    pub fn split(h: u64) -> (u64, bool) {
        (h & !RESERVED, (h & RESERVED) == DEPTH_ELEMENT)
    }

    /// A sampled binding's texture handle and its selected sub-element.
    pub fn split_element(h: u64) -> (u64, Element) {
        let base = h & !RESERVED;
        let elem = match h & RESERVED {
            DEPTH_ELEMENT => Element::Depth,
            STENCIL_ELEMENT => Element::Stencil,
            _ => Element::Default,
        };
        (base, elem)
    }
}

/// The codes of [`TexturePacket::format`].
pub mod texture_format {
    /// sRGB RGBA8 (sampled through an sRGB view in linear projects).
    pub const SRGB_RGBA8: i32 = 0;
    /// Linear RGBA8: also the default color render target.
    pub const LINEAR_RGBA8: i32 = 1;
    /// RGBA floats, kept as half floats.
    pub const RGBA_HALF: i32 = 2;
    /// Alpha8, sampled as (0, 0, 0, a).
    pub const ALPHA8: i32 = 3;
    /// Packed 11/11/10 floats (render targets only, no data).
    pub const RG11B10_FLOAT: i32 = 4;
    /// A depth-only render target.
    pub const DEPTH_ONLY: i32 = 5;
    pub const R32_FLOAT: i32 = 6;
    /// BC7 color, from native producers only.
    pub const BC7_COLOR: i32 = 7;
    /// BC7 linear data, from native producers only.
    pub const BC7_DATA: i32 = 8;
    pub const RGBA32_FLOAT: i32 = 9;
    pub const RG32_FLOAT: i32 = 10;
    pub const R16_FLOAT: i32 = 11;
    pub const RG16_FLOAT: i32 = 12;
    /// Two normalized 16-bit channels (Unity's `R16G16_UNorm`: RenderTextureFormat.RG32,
    /// TextureFormat.RG32). Needs the device's 16-bit normalized formats; data: four f32 per
    /// texel, of which the first two are kept.
    pub const RG16_UNORM: i32 = 13;
    /// Four normalized 16-bit channels (Unity's `R16G16B16A16_UNorm`: RenderTextureFormat.ARGB64,
    /// TextureFormat.RGBA64). Needs the device's 16-bit normalized formats; data: four f32 per
    /// texel.
    pub const RGBA16_UNORM: i32 = 14;
    /// Normalized 10-bit RGB and 2-bit alpha packed in 32 bits, red in the low bits (Unity's
    /// `A2B10G10R10_UNormPack32`: RenderTextureFormat.ARGB2101010); data: four f32 per texel.
    pub const RGB10A2_UNORM: i32 = 15;
    /// One normalized 16-bit channel (Unity's `R16_UNorm`: RenderTextureFormat.R16,
    /// TextureFormat.R16). Needs the device's 16-bit normalized formats; data: four f32 per
    /// texel, of which the first is kept.
    pub const R16_UNORM: i32 = 16;
    /// The first integer code ([`integer`]): render targets only, no upload data.
    pub const INTEGER_FIRST: i32 = 17;
    pub const INTEGER_LAST: i32 = 34;
    /// One signed normalized 8-bit channel (Unity's `R8_SNorm`); data: four f32 per texel, of
    /// which the first is kept.
    pub const R8_SNORM: i32 = 35;
    /// Two signed normalized 8-bit channels (Unity's `R8G8_SNorm`); data: four f32 per texel,
    /// of which the first two are kept.
    pub const RG8_SNORM: i32 = 36;
    /// Four signed normalized 8-bit channels (Unity's `R8G8B8A8_SNorm`: what URP's depth-normals
    /// prepass draws into); data: four f32 per texel.
    pub const RGBA8_SNORM: i32 = 37;
    /// Block-compressed imports, from native producers only (data: the mip chain's blocks,
    /// levels below a block padded to a whole block). BC1 colour (sampled through an sRGB view
    /// in linear projects, like 0) and linear data; BC3 the same; BC4 (r, 0, 0, 1), BC5
    /// (r, g, 0, 1) and unsigned BC6H are linear.
    pub const BC1_COLOR: i32 = 38;
    pub const BC1_DATA: i32 = 39;
    pub const BC3_COLOR: i32 = 40;
    pub const BC3_DATA: i32 = 41;
    pub const BC4: i32 = 42;
    pub const BC5: i32 = 43;
    pub const BC6H: i32 = 44;
    /// One normalized 8-bit channel, sampled (r, 0, 0, 1) (Unity's R8 and Single Channel red
    /// textures sampled without sRGB decoding); data: one byte per texel.
    pub const R8_UNORM: i32 = 45;
    /// Two normalized 8-bit channels, sampled (r, g, 0, 1) (Unity's RG16 the same way); data:
    /// two bytes per texel.
    pub const RG8_UNORM: i32 = 46;

    /// Six ASTC footprints in order 4, 5, 6, 8, 10, 12, first colour, then linear, then HDR.
    pub const ASTC_COLOR_FIRST: i32 = 47;
    pub const ASTC_DATA_FIRST: i32 = 53;
    pub const ASTC_HDR_FIRST: i32 = 59;
    pub const ASTC_LAST: i32 = 64;

    /// ETC1/ETC2 RGB and ETC2 RGBA8, colour then linear. ETC1 blocks are valid ETC2 RGB.
    pub const ETC_RGB_COLOR: i32 = 65;
    pub const ETC_RGB_DATA: i32 = 66;
    pub const ETC_RGBA_COLOR: i32 = 67;
    pub const ETC_RGBA_DATA: i32 = 68;
    /// Imported ETC packets may append their retained BC7 mip chain after the ETC bytes.
    pub const ETC_BC7_FIRST: i32 = 69;
    pub const ETC_BC7_OFFSET: i32 = ETC_BC7_FIRST - ETC_RGB_COLOR;
    pub const ETC_LAST: i32 = 72;
    pub const RGB10A2_UINT: i32 = 73;
    pub const R16_SNORM: i32 = 74;
    pub const RG16_SNORM: i32 = 75;
    pub const RGBA16_SNORM: i32 = 76;
    /// Three signed channels, stored with an opaque padding channel.
    pub const RGB16_SNORM: i32 = 77;

    pub const fn etc_bc7_fallback(code: i32) -> bool {
        code >= ETC_BC7_FIRST && code <= ETC_LAST
    }

    pub const fn etc_unity(code: i32) -> Option<i32> {
        match code {
            ETC_RGB_COLOR..=ETC_LAST => Some(if (code - ETC_RGB_COLOR) % ETC_BC7_OFFSET < 2 {
                45
            } else {
                47
            }),
            _ => None,
        }
    }

    /// The corresponding public Unity ASTC format number.
    pub const fn astc_unity(code: i32) -> Option<i32> {
        match code {
            ASTC_COLOR_FIRST..=58 => Some(48 + (code - ASTC_COLOR_FIRST) % 6),
            ASTC_HDR_FIRST..=ASTC_LAST => Some(66 + code - ASTC_HDR_FIRST),
            _ => None,
        }
    }

    /// Whether a code is block-compressed.
    pub const fn block_compressed(code: i32) -> bool {
        matches!(code, BC7_COLOR | BC7_DATA | BC1_COLOR..=BC6H | ASTC_COLOR_FIRST..=ETC_LAST)
    }

    /// Whether a block-compressed code is sampled through an sRGB view in linear projects.
    pub const fn block_color(code: i32) -> bool {
        matches!(
            code,
            BC7_COLOR | BC1_COLOR | BC3_COLOR | ASTC_COLOR_FIRST
                ..=52 | ETC_RGB_COLOR | ETC_RGBA_COLOR
        ) || (etc_bc7_fallback(code) && code % 2 == 1)
    }

    /// The integer code of `channels` (1, 2 or 4) channels of `bits` (8, 16 or 32) each, signed
    /// or unsigned (Unity's R/RG/RGBA 8/16/32 SInt/UInt): 17 + (channel index × 3 + bit index)
    /// × 2 + signed.
    pub const fn integer(channels: u32, bits: u32, signed: bool) -> i32 {
        let c = match channels {
            1 => 0,
            2 => 1,
            _ => 2,
        };
        let b = match bits {
            8 => 0,
            16 => 1,
            _ => 2,
        };
        INTEGER_FIRST + (c * 3 + b) * 2 + signed as i32
    }

    /// The packet's code, or why the renderer cannot take it: codes outside the table are
    /// rejected rather than drawn as some other format.
    pub fn validate(code: i32) -> Result<i32, String> {
        if (SRGB_RGBA8..=RGB16_SNORM).contains(&code) {
            Ok(code)
        } else {
            Err(format!(
                "texture packet format {code} is not a known format code"
            ))
        }
    }

    /// The bytes per texel of the upload data of an 8-bit code (Alpha8 and [`R8_UNORM`] one,
    /// [`RG8_UNORM`] two, RGBA8 four).
    pub const fn byte_texel(code: i32) -> usize {
        match code {
            ALPHA8 | R8_UNORM => 1,
            RG8_UNORM => 2,
            _ => 4,
        }
    }

    /// Codes whose upload data is four f32 per texel.
    pub fn float_data(code: i32) -> bool {
        matches!(
            code,
            RGBA_HALF
                | R32_FLOAT
                | RGBA32_FLOAT..=RG16_FLOAT
                | RG16_UNORM..=R16_UNORM
                | R8_SNORM..=RGBA8_SNORM
                | R16_SNORM..=RGB16_SNORM
        )
    }
}

#[repr(C)]
#[derive(Debug)]
pub struct TexturePacket {
    pub width: i32,
    pub height: i32,
    /// 0 sRGB RGBA8, 1 linear RGBA8, 2 RGBA floats (kept as half floats), 3 Alpha8, 4 packed
    /// 11/11/10 floats (render targets only, no data), 5 none: a depth-only render target, which
    /// reads as its depth when sampled; 6 R32F, 9 RGBA32F, 10 RG32F, 11 R16F, 12 RG16F,
    /// 13 RG16 unorm, 14 RGBA16 unorm, 15 RGB10A2 unorm, 16 R16 unorm, 17..=34 integer render
    /// targets, 35 R8 snorm, 36 RG8 snorm, 37 RGBA8 snorm (see [`texture_format`]).
    /// Float upload data is always four f32 channels (13..=16 and 35..=37 included). 7/8 are BC7 color/data
    /// imported textures, passed only by native producers.
    pub format: i32,
    pub mip_count: i32,
    pub data: *const u8,
    pub data_length: i64,
    pub filter_mode: i32,
    pub wrap_u: i32,
    pub wrap_v: i32,
    pub aniso_level: i32,
    /// Flags: 1 drawn into, 2 kernels write it, 4 automatic mips, 8 deferred mip updates,
    /// 16 retained MSAA resolve, 32 multisampled images bound, 64/128 depth comparison, bits
    /// 8..15 the MSAA sample count, 1 << 16 stored in the screen's channel order (NativeApi 82),
    /// bits 17..18 the channel bits drawn values keep: 1 5-6-5, 2 5-5-5-1 (NativeApi 87), 1 << 19
    /// Unity's B8G8R8A8 color (NativeApi 91).
    pub render_target: i32,
    pub depth_bits: i32,
    /// Images (6 for a cubemap); the data holds each image's mip chain in turn.
    pub layers: i32,
    /// Unity's TextureDimension (2 2D, 3 3D, 4 cube, 5 2D array).
    pub dimension: i32,
    /// Unity's TextureWrapMode along W, the depth of a Texture3D (`NativeApi` 14).
    pub wrap_w: i32,
    /// A dynamically scaled render texture's size before scaling, which its `_TexelSize` gives
    /// (0: `width` and `height`, which hold the scaled size).
    pub logical_width: i32,
    pub logical_height: i32,
}

/// Metadata accompanying an externally owned native texture. Native storage must match it.
#[repr(C)]
#[derive(Debug, Clone, Copy)]
pub struct ExternalTextureInfo {
    pub width: i32,
    pub height: i32,
    pub depth: i32,
    pub format: i32,
    pub mip_count: i32,
    /// Unity TextureDimension: 2 for 2D, 3 for volume, 4 for cube.
    pub dimension: i32,
    pub linear: i32,
    pub flags: i32,
}

impl ExternalTextureInfo {
    /// The measured device layout is selected by the managed compatibility profile.
    pub const MEASURED_LAYOUT: i32 = 1;
    pub fn validate(&self) -> Result<(), String> {
        if self.flags & !Self::MEASURED_LAYOUT != 0 {
            return Err("unknown external texture layout flags".into());
        }
        if self.width <= 0 || self.height <= 0 || self.depth <= 0 || self.mip_count <= 0 {
            return Err("external texture dimensions and mip count must be positive".into());
        }
        match self.dimension {
            2 if self.depth == 1 => (),
            3 => (),
            4 if self.width == self.height && self.depth == 1 => (),
            _ => {
                return Err(
                    "external textures require matching 2D, cube or volume metadata".into(),
                );
            }
        }
        let max_dimension = self.width.max(self.height).max(self.depth) as u32;
        if self.mip_count as u32 > u32::BITS - max_dimension.leading_zeros() {
            return Err("external texture mip count exceeds its dimensions".into());
        }
        Ok(())
    }
}

#[repr(C)]
#[derive(Debug, Default, Clone, Copy)]
pub struct ImportedTextureInfo {
    pub width: i32,
    pub height: i32,
    pub mip_count: i32,
    pub srgb: i32,
    pub filter_mode: i32,
    pub wrap_u: i32,
    pub wrap_v: i32,
    pub aniso_level: i32,
    pub readable: i32,
    pub sprite_count: i32,
    /// TexturePacket format: 0 sRGB RGBA8, 1 linear RGBA8, 2 RGBAHalf, 9 RGBAFloat.
    pub format: i32,
    /// TextureDimension: 2 a 2D texture, 3 a Texture3D, 4 a cubemap, 5 a Texture2DArray (an
    /// array's slices and a volume's depth come from the `texture-layers` JSON call).
    pub dimension: i32,
    /// The importer's `wrapW` (`NativeApi` 14).
    pub wrap_w: i32,
    /// Unity's `TextureFormat` the Editor reports for the import (`Texture2D.format`), 0 when
    /// it is the one `format`'s data gives (`NativeApi` 31).
    pub texture_format: i32,
    /// Unity's `TextureUsageMode`: HDR radiance stored as bytes (lightmaps, HDR cubemaps), a
    /// normal map's encoding; 0 otherwise (`NativeApi` 79).
    pub usage_mode: i32,
    /// The importer's `ignoreMipmapLimit` (`NativeApi` 97).
    pub ignore_mipmap_limit: i32,
}

#[repr(C)]
#[derive(Debug)]
pub struct MaterialProperty {
    pub name: *const u8,
    pub name_length: i32,
    pub kind: i32,
    pub value: Vector4,
    pub texture: u64,
    pub texture_st: Vector4,
    /// A matrix's (16) or an array's floats; `components` floats per array element.
    pub data: *const f32,
    pub data_length: i32,
    pub components: i32,
}

#[repr(C)]
#[derive(Debug)]
pub struct MaterialPacket {
    pub shader_name: *const u8,
    pub shader_name_length: i32,
    pub render_queue: i32,
    pub keywords: *const u8,
    pub keywords_length: i32,
    pub property_count: i32,
    pub properties: *const MaterialProperty,
}

/// A slice from a pointer and a count the managed side gave (empty when null).
///
/// # Safety
/// The pointer must be valid for `count` elements for the duration of the call.
pub unsafe fn slice<'a, T>(ptr: *const T, count: i32) -> &'a [T] {
    if ptr.is_null() || count <= 0 {
        &[]
    } else {
        unsafe { std::slice::from_raw_parts(ptr, count as usize) }
    }
}

/// A UTF-8 string from a pointer and a length.
///
/// # Safety
/// As [`slice`].
pub unsafe fn string<'a>(ptr: *const u8, length: i32) -> &'a str {
    std::str::from_utf8(unsafe { slice(ptr, length) }).unwrap_or("")
}

/// Owned copies of the packets, for renderers that keep them past the call.
pub mod owned {
    use super::*;

    #[derive(Debug, Clone, Default)]
    pub struct Mesh {
        pub positions: Vec<Vector3>,
        pub normals: Vec<Vector3>,
        pub tangents: Vec<Vector4>,
        pub colors: Vec<Vector4>,
        pub uv: [Vec<Vector4>; 8],
        pub indices: Vec<u32>,
        pub submeshes: Vec<SubMeshPacket>,
    }

    impl Mesh {
        /// # Safety
        /// The packet's pointers must be valid as the protocol describes.
        pub unsafe fn from_packet(p: &MeshPacket) -> Self {
            let n = p.vertex_count;
            unsafe {
                Self {
                    positions: slice(p.positions, n).to_vec(),
                    normals: slice(p.normals, n).to_vec(),
                    tangents: slice(p.tangents, n).to_vec(),
                    colors: slice(p.colors, n).to_vec(),
                    uv: std::array::from_fn(|c| slice(p.uv[c], n).to_vec()),
                    indices: slice(p.indices, p.index_count).to_vec(),
                    submeshes: slice(p.submeshes, p.submesh_count).to_vec(),
                }
            }
        }
    }

    #[derive(Debug, Clone, Default)]
    pub struct Texture {
        pub width: i32,
        pub height: i32,
        pub format: i32,
        pub mip_count: i32,
        pub data: Vec<u8>,
        pub filter_mode: i32,
        pub wrap_u: i32,
        pub wrap_v: i32,
        /// TextureWrapMode along W: only a Texture3D's samples use it.
        pub wrap_w: i32,
        pub aniso_level: i32,
        pub render_target: bool,
        /// A render target kernels write (RenderTexture.enableRandomWrite).
        pub random_write: bool,
        /// Automatically filter render-target mips after rendering.
        pub auto_generate_mips: bool,
        /// Automatic mip visibility follows attachment transitions.
        pub defer_mips: bool,
        /// Readback and compute retain the preceding published MSAA resolve.
        pub retain_resolve: bool,
        /// Native pointers expose the MSAA images.
        pub bind_ms: bool,
        /// The render texture's own depth sampler compares (`ShadowSamplingMode.CompareDepths`).
        pub depth_compare: Option<bool>,
        /// A render target's MSAA samples (1: none).
        pub samples: u32,
        pub depth_bits: i32,
        /// Images, each with its mip chain (6 for a cubemap).
        pub layers: i32,
        /// Unity's TextureDimension (2 2D, 4 cube).
        pub dimension: i32,
        /// A dynamically scaled render texture's size before scaling (its `_TexelSize`); none:
        /// the texture's own.
        pub logical: Option<(u32, u32)>,
        /// An 8-bit color stored in the screen's channel order (blue first where the device's
        /// screen is): the texture a screen camera draws into in its place.
        pub screen_order: bool,
        /// Unity's B8G8R8A8 color (kept red first here): where the device stores it blue first, a
        /// copy between it and a texture stored red first copies the stored bytes, red and blue
        /// traded (flag bit 19).
        pub blue_first: bool,
        /// The channel bits a render target keeps of what is drawn into it: 0 its 8-bit store,
        /// [`PACKED_565`], [`PACKED_5551`], [`PACKED_4444`].
        pub packed: u8,
    }

    /// A 5-6-5 target: red and blue keep 5 bits, green 6, alpha reads 1.
    pub const PACKED_565: u8 = 1;
    /// A 1-5-5-5 target: color channels keep 5 bits, alpha 1.
    pub const PACKED_5551: u8 = 2;
    /// A 4-4-4-4 target: every channel keeps 4 bits.
    pub const PACKED_4444: u8 = 3;

    impl Texture {
        /// # Safety
        /// As [`Mesh::from_packet`].
        pub unsafe fn from_packet(p: &TexturePacket) -> Self {
            Self {
                width: p.width,
                height: p.height,
                format: p.format,
                mip_count: p.mip_count,
                data: unsafe { slice(p.data, p.data_length as i32) }.to_vec(),
                filter_mode: p.filter_mode,
                wrap_u: p.wrap_u,
                wrap_v: p.wrap_v,
                wrap_w: p.wrap_w,
                aniso_level: p.aniso_level,
                render_target: p.render_target & 1 != 0,
                random_write: p.render_target & 2 != 0,
                auto_generate_mips: p.render_target & 4 != 0,
                defer_mips: p.render_target & 8 != 0,
                retain_resolve: p.render_target & 16 != 0,
                bind_ms: p.render_target & 32 != 0,
                depth_compare: (p.render_target & 128 != 0).then_some(p.render_target & 64 != 0),
                // Bits 8..15: the MSAA sample count.
                samples: ((p.render_target >> 8) & 0xff).max(1) as u32,
                depth_bits: p.depth_bits,
                layers: p.layers.max(1),
                dimension: if p.dimension == 0 { 2 } else { p.dimension },
                screen_order: p.render_target & (1 << 16) != 0,
                blue_first: p.render_target & (1 << 19) != 0,
                packed: ((p.render_target >> 17) & 3) as u8,
                logical: (p.logical_width > 0 && p.logical_height > 0)
                    .then_some((p.logical_width as u32, p.logical_height as u32)),
            }
        }
    }

    pub use unbound_shaders::materials::{Material, PropertyIndex, PropertyValue};

    /// A material (or global) property's name and value.
    ///
    /// # Safety
    /// As [`Mesh::from_packet`].
    unsafe fn property(prop: &MaterialProperty) -> (super::PropName, PropertyValue) {
        let name = super::PropName::intern(unsafe { string(prop.name, prop.name_length) });
        let v = prop.value;
        let value = match prop.kind {
            0 => PropertyValue::Float(v.x),
            2 => PropertyValue::Texture {
                handle: prop.texture,
                st: [
                    prop.texture_st.x,
                    prop.texture_st.y,
                    prop.texture_st.z,
                    prop.texture_st.w,
                ],
            },
            3 => PropertyValue::Int(v.x as i32),
            // A buffer's handle travels in the texture field.
            5 => PropertyValue::Buffer(prop.texture),
            4 | 6 => {
                let data = if prop.data.is_null() || prop.data_length <= 0 {
                    &[][..]
                } else {
                    unsafe { std::slice::from_raw_parts(prop.data, prop.data_length as usize) }
                };
                if prop.kind == 4 {
                    let mut m = [0.0; 16];
                    for (o, v) in m.iter_mut().zip(data) {
                        *o = *v;
                    }
                    PropertyValue::Matrix(m)
                } else {
                    PropertyValue::Array {
                        components: prop.components.max(1) as u32,
                        data: data.into(),
                    }
                }
            }
            _ => PropertyValue::Vector([v.x, v.y, v.z, v.w]),
        };
        (name, value)
    }

    /// Positions of properties by interned [`PropName`] for a list that changes (global
    /// properties): `refresh` rebuilds it when the list's length changed; lookups check the name
    /// they find.
    #[derive(Default, Debug)]
    pub struct NameIndex {
        len: usize,
        map: rustc_hash::FxHashMap<super::PropName, u32>,
    }

    impl NameIndex {
        pub fn refresh(&mut self, properties: &[(super::PropName, PropertyValue)]) {
            if self.len == properties.len() && !(self.len > 0 && self.map.is_empty()) {
                return;
            }
            self.map.clear();
            for (i, &(n, _)) in properties.iter().enumerate() {
                self.map.entry(n).or_insert(i as u32);
            }
            self.len = properties.len();
        }

        /// Where `name` is in `properties`, the index refreshed first.
        pub fn position(
            &mut self,
            properties: &[(super::PropName, PropertyValue)],
            name: super::PropName,
        ) -> Option<usize> {
            self.refresh(properties);
            match self.map.get(&name) {
                Some(&i) if properties.get(i as usize).is_some_and(|(n, _)| *n == name) => {
                    Some(i as usize)
                }
                Some(_) => properties.iter().position(|(n, _)| *n == name),
                None => None,
            }
        }

        pub fn find<'p>(
            &self,
            properties: &'p [(super::PropName, PropertyValue)],
            name: super::PropName,
        ) -> Option<&'p PropertyValue> {
            self.find_position(properties, name)
                .map(|i| &properties[i].1)
        }

        /// Where `name` is in `properties` (as [`NameIndex::find`] finds it).
        pub fn find_position(
            &self,
            properties: &[(super::PropName, PropertyValue)],
            name: super::PropName,
        ) -> Option<usize> {
            if self.len == properties.len() {
                match self.map.get(&name) {
                    Some(&i) => {
                        if properties.get(i as usize).is_some_and(|(n, _)| *n == name) {
                            return Some(i as usize);
                        }
                    }
                    None => return None,
                }
            }
            properties.iter().position(|(n, _)| *n == name)
        }
    }

    /// SoA-prepacked vertex/index payload produced directly from native particle/trail buffers
    /// without intermediate per-attribute `Vec` allocations or a second render-thread SoA pass.
    #[derive(Debug)]
    pub struct PrepackedMesh {
        pub vertex_bytes: Vec<u8>,
        pub sections: super::VertexSections,
        pub extra_vertices: Option<Vec<super::ExtraVertex>>,
        pub indices: Vec<u32>,
        pub index_count: u32,
        pub all_positions_zero: bool,
    }

    const PREPACKED_POOL_BUCKETS: usize = 16;
    const PREPACKED_VERTEX_MIN_SHIFT: u32 = 12; // bucket 0 covers <= 4 KiB; bucket 15 covers <= 128 MiB
    const PREPACKED_INDEX_MIN_SHIFT: u32 = 10; // bucket 0 covers <= 1024 indices
    const PREPACKED_POOL_MAX_VERTEX_BYTES: usize = 4 * 1024 * 1024;
    const PREPACKED_POOL_MAX_INDICES: usize = 512 * 1024;

    /// Tapered per-bucket pool limit: keep up to 64 small/medium particle buffers per bucket while
    /// bounding static retention for large (>= 256 KiB / >= 1 MiB) buffers.
    #[inline(always)]
    const fn prepacked_pool_max_per_bucket(bucket: usize) -> usize {
        if bucket >= 8 {
            // >= 1 MiB vertex or >= 256K indices
            4
        } else if bucket >= 6 {
            // >= 256 KiB vertex or >= 64K indices
            16
        } else {
            64
        }
    }

    static PREPACKED_VERTEX_BUCKETS: [std::sync::Mutex<Vec<Vec<u8>>>; PREPACKED_POOL_BUCKETS] =
        [const { std::sync::Mutex::new(Vec::new()) }; PREPACKED_POOL_BUCKETS];
    static PREPACKED_INDEX_BUCKETS: [std::sync::Mutex<Vec<Vec<u32>>>; PREPACKED_POOL_BUCKETS] =
        [const { std::sync::Mutex::new(Vec::new()) }; PREPACKED_POOL_BUCKETS];

    #[inline(always)]
    fn size_bucket(needed: usize, min_shift: u32) -> usize {
        if needed <= (1usize << min_shift) {
            return 0;
        }
        let bits = usize::BITS - (needed - 1).leading_zeros();
        (bits.saturating_sub(min_shift) as usize).min(PREPACKED_POOL_BUCKETS - 1)
    }

    #[inline(always)]
    fn cap_bucket(cap: usize, min_shift: u32) -> usize {
        if cap < (1usize << min_shift) {
            return 0;
        }
        // Place a buffer of capacity `cap` in the highest bucket whose minimum size <= `cap`
        // so any pop from that bucket is guaranteed to have capacity >= needed without realloc.
        let floor_log2 = usize::BITS - 1 - cap.leading_zeros();
        (floor_log2.saturating_sub(min_shift) as usize).min(PREPACKED_POOL_BUCKETS - 1)
    }

    fn take_prepacked_vertex_buf(total: usize) -> Vec<u8> {
        let b = size_bucket(total, PREPACKED_VERTEX_MIN_SHIFT);
        let mut buf = {
            let mut popped = PREPACKED_VERTEX_BUCKETS[b]
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .pop();
            if popped.is_none() && b + 1 < PREPACKED_POOL_BUCKETS {
                popped = PREPACKED_VERTEX_BUCKETS[b + 1]
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .pop();
            }
            popped.unwrap_or_else(|| {
                let target_cap = if total <= PREPACKED_POOL_MAX_VERTEX_BYTES {
                    total
                        .next_power_of_two()
                        .max(1usize << PREPACKED_VERTEX_MIN_SHIFT)
                } else {
                    total
                };
                Vec::with_capacity(target_cap)
            })
        };
        if buf.len() < total {
            buf.resize(total, 0);
        } else {
            buf.truncate(total);
        }
        buf
    }

    fn take_prepacked_index_buf(count: usize) -> Vec<u32> {
        let b = size_bucket(count, PREPACKED_INDEX_MIN_SHIFT);
        let mut buf = {
            let mut popped = PREPACKED_INDEX_BUCKETS[b]
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .pop();
            if popped.is_none() && b + 1 < PREPACKED_POOL_BUCKETS {
                popped = PREPACKED_INDEX_BUCKETS[b + 1]
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .pop();
            }
            popped.unwrap_or_else(|| {
                let target_cap = if count <= PREPACKED_POOL_MAX_INDICES {
                    count
                        .next_power_of_two()
                        .max(1usize << PREPACKED_INDEX_MIN_SHIFT)
                } else {
                    count
                };
                Vec::with_capacity(target_cap)
            })
        };
        buf.clear();
        if buf.capacity() < count {
            buf.reserve(count);
        }
        buf
    }

    /// Returns consumed [`PrepackedMesh`] buffers to power-of-two sharded pools after GPU staging
    /// copy, eliminating both per-frame `malloc`/`madvise` churn and cross-core mutex contention.
    pub fn recycle_prepacked_mesh(mesh: PrepackedMesh) {
        let vcap = mesh.vertex_bytes.capacity();
        if vcap >= (1usize << PREPACKED_VERTEX_MIN_SHIFT) && vcap <= PREPACKED_POOL_MAX_VERTEX_BYTES
        {
            let b = cap_bucket(vcap, PREPACKED_VERTEX_MIN_SHIFT);
            if let Ok(mut pool) = PREPACKED_VERTEX_BUCKETS[b].lock()
                && pool.len() < prepacked_pool_max_per_bucket(b)
            {
                pool.push(mesh.vertex_bytes);
            }
        }
        let icap = mesh.indices.capacity();
        if icap >= (1usize << PREPACKED_INDEX_MIN_SHIFT) && icap <= PREPACKED_POOL_MAX_INDICES {
            let b = cap_bucket(icap, PREPACKED_INDEX_MIN_SHIFT);
            if let Ok(mut pool) = PREPACKED_INDEX_BUCKETS[b].lock()
                && pool.len() < prepacked_pool_max_per_bucket(b)
            {
                pool.push(mesh.indices);
            }
        }
    }

    /// Allocates a [`PrepackedMesh`] backed by pooled power-of-two vertex and index buffers
    /// sized for `vertices` and `index_count`. Callers populate `vertex_bytes` (in 4-section SoA
    /// layout matching [`super::VertexSections::of`]) and `indices`, then set
    /// `all_positions_zero` before passing to `RenderBackend::upload_mesh_prepacked`.
    pub fn alloc_prepacked_mesh(vertices: u32, index_count: u32) -> PrepackedMesh {
        let sections = super::VertexSections::of(vertices);
        let vertex_bytes = take_prepacked_vertex_buf(sections.total_bytes as usize);
        let indices = take_prepacked_index_buf(index_count as usize);
        PrepackedMesh {
            vertex_bytes,
            sections,
            extra_vertices: None,
            indices,
            index_count,
            all_positions_zero: true,
        }
    }

    /// Packs raw native particle/trail mesh slices straight into the renderer's 4-section SoA
    /// vertex layout (`Position`, `Uv0`, `NormalTangent`, `ColorUv123`), matching
    /// `resources::build_mesh_soa` byte-for-byte.
    pub fn pack_particle_mesh_soa(
        positions: &[[f32; 3]],
        normals: &[[f32; 3]],
        tangents: &[[f32; 4]],
        colors_rgba8: &[[u8; 4]],
        uvs: [&[[f32; 4]]; 8],
        indices: &[i32],
        index_count: usize,
    ) -> PrepackedMesh {
        use bytemuck::Zeroable;
        const INV_255: f32 = 1.0 / 255.0;

        let n = positions.len();
        let sections = super::VertexSections::of(n as u32);
        let total = sections.total_bytes as usize;
        let mut vertex_bytes = take_prepacked_vertex_buf(total);
        let sources: [Option<usize>; 4] =
            std::array::from_fn(|channel| (0..=channel).rev().find(|&c| !uvs[c].is_empty()));

        let mut all_positions_zero = true;
        if n == 0 {
            vertex_bytes.fill(0);
        } else {
            for p in positions {
                if p[0] != 0.0 || p[1] != 0.0 || p[2] != 0.0 {
                    all_positions_zero = false;
                    break;
                }
            }

            // Section 0: Position (12 B/vert) — identical layout to `[f32; 3]`.
            let pos_bytes = n * size_of::<super::PositionVertex>();
            vertex_bytes[..pos_bytes].copy_from_slice(bytemuck::cast_slice(positions));
            let uv0_start = sections.uv0_offset as usize;
            vertex_bytes[pos_bytes..uv0_start].fill(0);

            // Section 1: UV0 (16 B/vert) — identical layout to `[f32; 4]`.
            let nt_start = sections.nt_offset as usize;
            if let Some(src_ch) = sources[0] {
                let src = uvs[src_ch];
                let copy_n = src.len().min(n);
                let uv0_copy_end = uv0_start + copy_n * size_of::<super::Uv0Vertex>();
                vertex_bytes[uv0_start..uv0_copy_end]
                    .copy_from_slice(bytemuck::cast_slice(&src[..copy_n]));
                vertex_bytes[uv0_copy_end..nt_start].fill(0);
            } else {
                vertex_bytes[uv0_start..nt_start].fill(0);
            }

            // Section 2: Normal + Tangent (28 B/vert).
            let nt_end = nt_start + n * size_of::<super::NormalTangentVertex>();
            let nt_dst: &mut [super::NormalTangentVertex] =
                bytemuck::cast_slice_mut(&mut vertex_bytes[nt_start..nt_end]);
            if normals.len() >= n && tangents.len() >= n {
                for ((dst, &nm), &tg) in nt_dst.iter_mut().zip(normals).zip(tangents) {
                    dst.normal = nm;
                    dst.tangent = tg;
                }
            } else if normals.len() >= n && tangents.is_empty() {
                for (dst, &nm) in nt_dst.iter_mut().zip(normals) {
                    dst.normal = nm;
                    dst.tangent = [1.0, 0.0, 0.0, 1.0];
                }
            } else if normals.is_empty() && tangents.is_empty() {
                nt_dst.fill(super::NormalTangentVertex {
                    normal: [0.0, 0.0, -1.0],
                    tangent: [1.0, 0.0, 0.0, 1.0],
                });
            } else {
                for (i, dst) in nt_dst.iter_mut().enumerate() {
                    dst.normal = normals.get(i).copied().unwrap_or([0.0, 0.0, -1.0]);
                    dst.tangent = tangents.get(i).copied().unwrap_or([1.0, 0.0, 0.0, 1.0]);
                }
            }
            let cuv_start = sections.cuv_offset as usize;
            vertex_bytes[nt_end..cuv_start].fill(0);

            // Section 3: Color + UV1..3 (64 B/vert).
            let cuv_end = cuv_start + n * size_of::<super::ColorUv123Vertex>();
            let cuv_dst: &mut [super::ColorUv123Vertex] =
                bytemuck::cast_slice_mut(&mut vertex_bytes[cuv_start..cuv_end]);
            let has_colors = !colors_rgba8.is_empty();
            let any_uv123 = sources[1].is_some() || sources[2].is_some() || sources[3].is_some();
            if !has_colors && !any_uv123 {
                cuv_dst.fill(super::ColorUv123Vertex {
                    color: [1.0; 4],
                    uv123: [[0.0; 4]; 3],
                });
            } else if has_colors && colors_rgba8.len() >= n && !any_uv123 {
                for (dst, &c) in cuv_dst.iter_mut().zip(colors_rgba8) {
                    dst.color = [
                        c[0] as f32 * INV_255,
                        c[1] as f32 * INV_255,
                        c[2] as f32 * INV_255,
                        c[3] as f32 * INV_255,
                    ];
                    dst.uv123 = [[0.0; 4]; 3];
                }
            } else if has_colors
                && colors_rgba8.len() >= n
                && sources[1] == sources[2]
                && sources[1] == sources[3]
                && let Some(src_ch) = sources[1]
                && uvs[src_ch].len() >= n
            {
                // Very common case: only UV0 is present (aliased to UV1..3) with per-vertex colors.
                let src_uv = uvs[src_ch];
                for ((dst, &c), &u) in cuv_dst.iter_mut().zip(colors_rgba8).zip(src_uv) {
                    dst.color = [
                        c[0] as f32 * INV_255,
                        c[1] as f32 * INV_255,
                        c[2] as f32 * INV_255,
                        c[3] as f32 * INV_255,
                    ];
                    dst.uv123 = [u, u, u];
                }
            } else {
                for (i, dst) in cuv_dst.iter_mut().enumerate() {
                    dst.color = colors_rgba8.get(i).map_or([1.0; 4], |&c| {
                        [
                            c[0] as f32 * INV_255,
                            c[1] as f32 * INV_255,
                            c[2] as f32 * INV_255,
                            c[3] as f32 * INV_255,
                        ]
                    });
                    for (k, out) in dst.uv123.iter_mut().enumerate() {
                        *out = sources[k + 1]
                            .and_then(|source| uvs[source].get(i).copied())
                            .unwrap_or([0.0; 4]);
                    }
                }
            }
            vertex_bytes[cuv_end..total].fill(0);
        }

        let extra_vertices = if uvs[4..].iter().all(|u| u.is_empty()) {
            None
        } else {
            let mut extra = vec![super::ExtraVertex::zeroed(); n];
            for (i, v) in extra.iter_mut().enumerate() {
                for (k, out) in v.uv.iter_mut().enumerate() {
                    if let Some(&u) = uvs[4 + k].get(i) {
                        *out = u;
                    }
                }
            }
            Some(extra)
        };

        let ic = index_count.min(indices.len());
        let mut out_indices = take_prepacked_index_buf(ic);
        out_indices.extend_from_slice(bytemuck::cast_slice::<i32, u32>(&indices[..ic]));

        PrepackedMesh {
            vertex_bytes,
            sections,
            extra_vertices,
            indices: out_indices,
            index_count: ic as u32,
            all_positions_zero,
        }
    }

    /// Copies an FFI [`MaterialPacket`] into an owned [`Material`].
    ///
    /// # Safety
    /// As [`Mesh::from_packet`].
    pub unsafe fn material_from_packet(p: &MaterialPacket) -> Material {
        unsafe {
            let properties = slice(p.properties, p.property_count)
                .iter()
                .map(|prop| property(prop))
                .collect();
            Material {
                shader: string(p.shader_name, p.shader_name_length).to_string(),
                render_queue: p.render_queue,
                keywords: string(p.keywords, p.keywords_length)
                    .split_whitespace()
                    .map(String::from)
                    .collect(),
                properties,
                index: Default::default(),
            }
        }
    }
}

/// One explicit shader warm-up request, shared by immediate and queued startup execution.
#[derive(Clone, Debug, Default, serde::Deserialize)]
pub struct ShaderWarmupRequest {
    /// Enumerate every available source variant, using the same preparation as explicit sets.
    #[serde(default)]
    pub all_variants: bool,
    #[serde(default)]
    pub stats: bool,
    #[serde(default)]
    pub shader: String,
    #[serde(default)]
    pub passes: Vec<usize>,
    #[serde(default)]
    pub keywords: Vec<String>,
}

/// How the native renderer reads a texture's color image.
#[derive(Clone, Copy, Default)]
pub struct TextureReadOptions {
    pub float: bool,
    /// ReadPixels reads the current attachment. Async readback uses retained resolves.
    pub current_attachment: bool,
    /// Expand unsigned normalized 16-bit channels by multiplying by a rounded reciprocal.
    pub unorm16_reciprocal: bool,
}

/// Non-blocking poll result for an asynchronous GPU readback request.
pub enum AsyncReadbackPoll {
    /// Still queued or executing on the GPU.
    Pending,
    /// Completed with the decoded payload bytes.
    Ready(Vec<u8>),
    /// Failed or cancelled.
    Error,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, bytemuck::Pod, bytemuck::Zeroable)]
pub struct PositionVertex {
    pub position: [f32; 3],
}

#[repr(C)]
#[derive(Debug, Clone, Copy, bytemuck::Pod, bytemuck::Zeroable)]
pub struct Uv0Vertex {
    pub uv0: [f32; 4],
}

#[repr(C)]
#[derive(Debug, Clone, Copy, bytemuck::Pod, bytemuck::Zeroable)]
pub struct NormalTangentVertex {
    pub normal: [f32; 3],
    pub tangent: [f32; 4],
}

#[repr(C)]
#[derive(Debug, Clone, Copy, bytemuck::Pod, bytemuck::Zeroable)]
pub struct ColorUv123Vertex {
    pub color: [f32; 4],
    pub uv123: [[f32; 4]; 3],
}

/// Byte offsets of the 4 SoA attribute sections inside one mesh vertex buffer.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct VertexSections {
    pub vertices: u32,
    pub uv0_offset: u64,
    pub nt_offset: u64,
    pub cuv_offset: u64,
    pub total_bytes: u64,
}

impl VertexSections {
    pub fn of(vertices: u32) -> Self {
        let n = u64::from(vertices);
        let uv0_offset = (n * size_of::<PositionVertex>() as u64).next_multiple_of(16);
        let nt_offset = (uv0_offset + n * size_of::<Uv0Vertex>() as u64).next_multiple_of(16);
        let cuv_offset =
            (nt_offset + n * size_of::<NormalTangentVertex>() as u64).next_multiple_of(16);
        let total_bytes = (cuv_offset + n * size_of::<ColorUv123Vertex>() as u64).max(16);
        Self {
            vertices,
            uv0_offset,
            nt_offset,
            cuv_offset,
            total_bytes,
        }
    }
}

/// The texture coordinate channels 4..7 (`TEXCOORD4..7`), in a second vertex buffer that only
/// meshes with them have (UI Toolkit's vertices use all eight channels).
#[repr(C)]
#[derive(Debug, Clone, Copy, bytemuck::Pod, bytemuck::Zeroable)]
pub struct ExtraVertex {
    pub uv: [[f32; 4]; 4],
}

/// What executes the protocol. The windowed app installs a GPU renderer; headless runs keep the
/// default, which only records what it was given.
pub trait RenderBackend: Send + Sync {
    fn upload_mesh(&self, handle: u64, mesh: owned::Mesh);
    /// Whether this backend accepts [`Self::upload_mesh_prepacked`] directly.
    fn supports_prepacked_mesh(&self) -> bool {
        false
    }
    /// Uploads an already-SoA-packed mesh (e.g. from native particle builders) directly to the GPU.
    fn upload_mesh_prepacked(&self, _handle: u64, _mesh: owned::PrepackedMesh) {}
    /// Uploads a batch of already-SoA-packed meshes under a single render-queue submission.
    fn upload_meshes_prepacked_batch(&self, meshes: Vec<(u64, owned::PrepackedMesh)>) {
        for (handle, mesh) in meshes {
            self.upload_mesh_prepacked(handle, mesh);
        }
    }
    fn upload_mesh_deformed(
        &self,
        _handle: u64,
        _positions: Vec<Vector3>,
        _normals: Vec<Vector3>,
        _tangents: Vec<Vector4>,
    ) {
    }
    /// Directly uploads native skinning output without intermediate heap `Vec` copies when the
    /// backend can consume it synchronously. Returns `true` when handled directly.
    fn upload_mesh_deformed_native(&self, _handle: u64, _skin_output_id: u64) -> bool {
        false
    }
    fn release_mesh(&self, handle: u64);
    fn upload_texture(&self, handle: u64, texture: owned::Texture);
    /// Sampler metadata delivered separately from the ABI-stable texture packet.
    fn texture_mip_bias(&self, _handle: u64, _bias: f32) {}
    fn texture_sampler(&self, _handle: u64, _properties: [i32; 5]) {}
    /// How many top mips of a texture the quality level's mipmap limit may drop at most (0: it
    /// keeps them all), or, `fixed`, how many it dropped for good (a texture without a CPU copy).
    fn texture_mip_limit(&self, _handle: u64, _max_drop: u32, _fixed: bool) {}
    fn release_texture(&self, handle: u64);
    fn update_material(&self, handle: u64, material: owned::Material);
    fn release_material(&self, handle: u64);
    /// Executes rendering commands in order (see [`commands`]).
    fn submit_commands(&self, commands: commands::CommandBatch);
    /// Submits an encoded command stream with its pre-counted `Command::EndFrame` count when the
    /// stream contains neither a `RenderPipeline` change nor a `Plugin` callback. Multithreaded
    /// backends may move binary parsing onto the render thread and return `true`; returning
    /// `false` falls back to synchronous parsing on the caller thread.
    fn submit_raw_commands(&self, _bytes: &[u8], _end_frames: usize) -> bool {
        false
    }
    /// Waits for all queued command batches / raw command streams to finish decoding and executing.
    fn flush_commands(&self) {}
    /// The pixels of a rectangle of a texture (0: the screen), after every command submitted so
    /// far: RGBA rows bottom first, 4 bytes per pixel, or 16 (f32) when `float`.
    fn read_pixels(&self, _texture: u64, _rect: [i32; 4], _float: bool) -> Option<Vec<u8>> {
        None
    }
    /// A rectangle of a mip level of a texture's layer (an array slice, a cube face, a volume's
    /// depth slice). `current_attachment` distinguishes ReadPixels from retained async resolves.
    fn read_texture(
        &self,
        _texture: u64,
        _mip: u32,
        _layer: u32,
        _rect: [i32; 4],
        _options: TextureReadOptions,
    ) -> Option<Vec<u8>> {
        None
    }
    /// Bytes of a buffer after every command submitted so far.
    fn read_buffer(&self, _buffer: u64, _offset: u64, _size: u64) -> Option<Vec<u8>> {
        None
    }
    /// Enqueues a non-blocking GPU buffer readback in strict command order; returns a non-zero
    /// request id, or 0 when no GPU renderer is active.
    fn read_buffer_async(&self, _buffer: u64, _offset: u64, _size: u64) -> u64 {
        0
    }
    /// Enqueues a non-blocking GPU texture readback in strict command order; returns a non-zero
    /// request id, or 0 when no GPU renderer is active.
    fn read_texture_async(
        &self,
        _texture: u64,
        _mip: u32,
        _layer: u32,
        _rect: [i32; 4],
        _options: TextureReadOptions,
    ) -> u64 {
        0
    }
    /// Advances pending asynchronous GPU readbacks without blocking the caller.
    fn poll_async_readbacks(&self) {}
    /// Checks and takes a completed asynchronous GPU readback without blocking.
    fn try_take_async_readback(&self, _id: u64) -> AsyncReadbackPoll {
        AsyncReadbackPoll::Error
    }
    /// Blocks until the asynchronous GPU readback `id` completes and returns its decoded bytes.
    fn wait_async_readback(&self, _id: u64) -> Option<Vec<u8>> {
        None
    }
    /// Cancels and releases an unconsumed asynchronous GPU readback request.
    fn cancel_async_readback(&self, _id: u64) {}
    /// Insert a marker after submitted GPU work, or poll the completed marker sequence.
    fn graphics_fence(&self, _insert: bool) -> Result<u64, String> {
        Err("no renderer".into())
    }
    /// A shader's SubShader for the active render pipeline (after its fallbacks) as JSON:
    /// `{ shader, tags, passes: [{ name, tags }] }`.
    fn shader_passes(&self, _shader: &str) -> Result<String, String> {
        Err("no renderer".into())
    }
    /// Prepare shader programs and pipelines, or query their prepared counts (JSON).
    fn shader_warmup(&self, _request: ShaderWarmupRequest) -> Result<String, String> {
        Err("no renderer".into())
    }
    /// Rescans shader roots and invalidates compiled shader/material caches after live `.shader`,
    /// `.cginc`, `.hlsl`, or `.compute` asset changes.
    fn invalidate_shaders(&self) {}
    /// Runs `work` (a plugin's load or device events) with the native plugins' OpenGL context
    /// current on this thread, without it when there is none.
    fn with_plugin_context(&self, work: &mut dyn FnMut()) {
        work()
    }
    /// The OpenGL texture name native plugins see for a texture (`depth`: its depth buffer),
    /// sharing its memory with the renderer; 0 when it cannot be shared.
    fn native_texture(&self, _texture: u64, _depth: bool) -> u64 {
        0
    }
    /// The native texture of a render texture's render buffer image (0 its color, 1 its depth,
    /// 2 a multisampled color's resolved texture) on devices whose plugin interface names them
    /// (Metal); 0 elsewhere or when it has none.
    fn render_buffer_texture(&self, _texture: u64, _image: u8) -> u64 {
        0
    }
    /// Makes `texture` borrow the native 2D, cube or volume storage described by `info`.
    fn external_texture(
        &self,
        _texture: u64,
        _native: u64,
        _info: &ExternalTextureInfo,
    ) -> Result<(), String> {
        Err("native textures need the renderer".into())
    }
    /// Monotonic 1-based count of `Command::EndFrame` submissions accepted by the render backend.
    fn gpu_submitted_frame_id(&self) -> u64 {
        0
    }
    /// Completed GPU execution duration in nanoseconds for the rendered frame with 1-based
    /// `gpu_frame_id`, or `0` when unavailable or not yet completed on the GPU.
    fn gpu_frame_time_ns(&self, _gpu_frame_id: u64) -> u64 {
        0
    }
    /// Highest 1-based `Command::SignalFence` sequence confirmed completed by the GPU (`0` when
    /// none has completed yet or no GPU backend is active).
    fn graphics_fence_completed(&self) -> u64 {
        0
    }
    /// Whether this backend is a no-op placeholder without a renderer ([`NullBackend`]).
    fn is_null(&self) -> bool {
        false
    }
    /// A compute kernel's thread group size: (file, kernel, keywords).
    fn kernel_threads(
        &self,
        _file: &str,
        _kernel: &str,
        _keywords: &[String],
    ) -> Result<[u32; 3], String> {
        Err("no renderer".into())
    }
}

/// Accepts everything and draws nothing.
#[derive(Default)]
pub struct NullBackend;

impl RenderBackend for NullBackend {
    fn is_null(&self) -> bool {
        true
    }
    fn upload_mesh(&self, _: u64, _: owned::Mesh) {}
    fn release_mesh(&self, _: u64) {}
    fn upload_texture(&self, _: u64, _: owned::Texture) {}
    fn release_texture(&self, _: u64) {}
    fn update_material(&self, _: u64, _: owned::Material) {}
    fn release_material(&self, _: u64) {}
    fn submit_commands(&self, _: commands::CommandBatch) {}
}

/// Dispatches a `MeshPacket` upload to `backend`, handling all fast-path sentinel modes shared
/// across desktop, iOS, and Android hosts:
/// - [`MESH_PACKET_DEFORMED_ONLY`] (`-1`): inline deformed positions/normals/tangents
/// - [`MESH_PACKET_DEFORMED_NATIVE`] (`-2`): zero-copy native skinning output from `unbound-world`
/// - [`MESH_PACKET_PARTICLE_NATIVE`] (`-3`): zero-copy native particle/trail staging mesh from
///   `unbound-world` (uses `owned::pack_particle_mesh_soa` + `upload_mesh_prepacked` when the
///   backend supports prepacked SoA uploads)
/// - Normal `MeshPacket`: full mesh upload via `owned::Mesh::from_packet`.
///
/// # Safety
/// `mesh`, if non-null, must point to a valid [`MeshPacket`].
pub unsafe fn upload_mesh_packet<B: RenderBackend + ?Sized>(
    backend: &B,
    handle: u64,
    mesh: *const MeshPacket,
) {
    if mesh.is_null() {
        return;
    }
    let packet = unsafe { &*mesh };
    if packet.submesh_count == MESH_PACKET_DEFORMED_ONLY {
        let n = packet.vertex_count.max(0) as usize;
        let positions = if packet.positions.is_null() || n == 0 {
            Vec::new()
        } else {
            unsafe { std::slice::from_raw_parts(packet.positions, n) }.to_vec()
        };
        let normals = if packet.normals.is_null() || n == 0 {
            Vec::new()
        } else {
            unsafe { std::slice::from_raw_parts(packet.normals, n) }.to_vec()
        };
        let tangents = if packet.tangents.is_null() || n == 0 {
            Vec::new()
        } else {
            unsafe { std::slice::from_raw_parts(packet.tangents, n) }.to_vec()
        };
        update_sprite_cache_deformed(handle, &positions, &normals, &tangents);
        backend.upload_mesh_deformed(handle, positions, normals, tangents);
        return;
    }
    if packet.submesh_count == MESH_PACKET_DEFORMED_NATIVE {
        let output_id =
            (packet.vertex_count as u32 as u64) | ((packet.index_count as u32 as u64) << 32);
        upload_mesh_deformed_native(backend, handle, output_id);
        return;
    }
    if packet.submesh_count == MESH_PACKET_PARTICLE_NATIVE {
        let buffer_id =
            (packet.vertex_count as u32 as u64) | ((packet.index_count as u32 as u64) << 32);
        if let Ok(mut cache) = unbound_world::sprite_batch::global_cache().write() {
            cache.remove_mesh(handle);
        }
        upload_particle_mesh_native(backend, handle, buffer_id);
        return;
    }
    let owned_mesh = unsafe { owned::Mesh::from_packet(packet) };
    cache_owned_mesh_for_sprite_batch(handle, &owned_mesh);
    backend.upload_mesh(handle, owned_mesh);
}

/// Releases a GPU mesh handle from `backend` and removes its CPU sprite-batch cache entry.
pub fn release_mesh_packet<B: RenderBackend + ?Sized>(backend: &B, handle: u64) {
    if let Ok(mut cache) = unbound_world::sprite_batch::global_cache().write() {
        cache.remove_mesh(handle);
    }
    backend.release_mesh(handle);
}

#[inline]
fn as_vec3_slice(src: &[Vector3]) -> &[[f32; 3]] {
    const _: () = assert!(std::mem::size_of::<Vector3>() == std::mem::size_of::<[f32; 3]>());
    const _: () = assert!(std::mem::align_of::<Vector3>() == std::mem::align_of::<[f32; 3]>());
    // SAFETY: `Vector3` is `#[repr(C)] { x: f32, y: f32, z: f32 }`, layout-identical to `[f32; 3]`.
    unsafe { std::slice::from_raw_parts(src.as_ptr().cast::<[f32; 3]>(), src.len()) }
}

#[inline]
fn as_vec4_slice(src: &[Vector4]) -> &[[f32; 4]] {
    const _: () = assert!(std::mem::size_of::<Vector4>() == std::mem::size_of::<[f32; 4]>());
    const _: () = assert!(std::mem::align_of::<Vector4>() == std::mem::align_of::<[f32; 4]>());
    // SAFETY: `Vector4` is `#[repr(C)] { x: f32, y: f32, z: f32, w: f32 }`, layout-identical to `[f32; 4]`.
    unsafe { std::slice::from_raw_parts(src.as_ptr().cast::<[f32; 4]>(), src.len()) }
}

fn cache_owned_mesh_for_sprite_batch(handle: u64, mesh: &owned::Mesh) {
    let Ok(mut cache) = unbound_world::sprite_batch::global_cache().write() else {
        return;
    };
    let (single_tri, indices_slice) = if mesh.submeshes.is_empty() {
        (true, mesh.indices.as_slice())
    } else if mesh.submeshes.len() == 1 {
        let sm = &mesh.submeshes[0];
        let start = sm.index_start.max(0) as usize;
        let end = start
            .saturating_add(sm.index_count.max(0) as usize)
            .min(mesh.indices.len());
        let ok = sm.topology == 0 && sm.base_vertex == 0 && start < end;
        (ok, if ok { &mesh.indices[start..end] } else { &[] })
    } else {
        (false, &[][..])
    };
    let has_extra_uvs = mesh.uv[4..].iter().any(|u| !u.is_empty());
    cache.cache_mesh(
        handle,
        as_vec3_slice(&mesh.positions),
        as_vec3_slice(&mesh.normals),
        as_vec4_slice(&mesh.tangents),
        as_vec4_slice(&mesh.colors),
        as_vec4_slice(&mesh.uv[0]),
        as_vec4_slice(&mesh.uv[1]),
        as_vec4_slice(&mesh.uv[2]),
        as_vec4_slice(&mesh.uv[3]),
        has_extra_uvs,
        indices_slice,
        single_tri,
    );
}

fn update_sprite_cache_deformed(
    handle: u64,
    positions: &[Vector3],
    normals: &[Vector3],
    tangents: &[Vector4],
) {
    let Ok(mut cache) = unbound_world::sprite_batch::global_cache().write() else {
        return;
    };
    cache.update_mesh_deformed(
        handle,
        as_vec3_slice(positions),
        as_vec3_slice(normals),
        as_vec4_slice(tangents),
    );
}

fn update_sprite_cache_deformed_raw(
    handle: u64,
    positions: &[[f32; 3]],
    normals: &[[f32; 3]],
    tangents: &[[f32; 4]],
) {
    let Ok(mut cache) = unbound_world::sprite_batch::global_cache().write() else {
        return;
    };
    cache.update_mesh_deformed(handle, positions, normals, tangents);
}

fn copy_vec3_slice(src: &[[f32; 3]]) -> Vec<Vector3> {
    const _: () = assert!(size_of::<Vector3>() == size_of::<[f32; 3]>());
    const _: () = assert!(align_of::<Vector3>() == align_of::<[f32; 3]>());
    // SAFETY: `Vector3` is `#[repr(C)] { x: f32, y: f32, z: f32 }`, layout-identical to `[f32; 3]`.
    let view: &[Vector3] =
        unsafe { std::slice::from_raw_parts(src.as_ptr().cast::<Vector3>(), src.len()) };
    view.to_vec()
}

fn copy_vec4_slice(src: &[[f32; 4]]) -> Vec<Vector4> {
    const _: () = assert!(size_of::<Vector4>() == size_of::<[f32; 4]>());
    const _: () = assert!(align_of::<Vector4>() == align_of::<[f32; 4]>());
    // SAFETY: `Vector4` is `#[repr(C)] { x: f32, y: f32, z: f32, w: f32 }`, layout-identical to `[f32; 4]`.
    let view: &[Vector4] =
        unsafe { std::slice::from_raw_parts(src.as_ptr().cast::<Vector4>(), src.len()) };
    view.to_vec()
}

fn upload_mesh_deformed_native<B: RenderBackend + ?Sized>(
    backend: &B,
    handle: u64,
    skin_output_id: u64,
) {
    if handle == 0 || skin_output_id == 0 || backend.is_null() {
        return;
    }
    if backend.upload_mesh_deformed_native(handle, skin_output_id) {
        return;
    }
    let payload =
        unbound_world::skinning::with_deformed_output(skin_output_id, |pos, norm, tan| {
            update_sprite_cache_deformed_raw(handle, pos, norm, tan);
            (
                copy_vec3_slice(pos),
                copy_vec3_slice(norm),
                copy_vec4_slice(tan),
            )
        });
    if let Some((positions, normals, tangents)) = payload {
        backend.upload_mesh_deformed(handle, positions, normals, tangents);
    }
}

fn snapshot_to_owned_mesh(
    snap: &unbound_world::particle_mesh::NativeParticleMeshSnapshot<'_>,
) -> owned::Mesh {
    const INV_255: f32 = 1.0 / 255.0;
    let positions: Vec<Vector3> = snap
        .positions
        .iter()
        .map(|p| Vector3 {
            x: p[0],
            y: p[1],
            z: p[2],
        })
        .collect();
    let normals: Vec<Vector3> = snap
        .normals
        .iter()
        .map(|n| Vector3 {
            x: n[0],
            y: n[1],
            z: n[2],
        })
        .collect();
    let tangents: Vec<Vector4> = snap
        .tangents
        .iter()
        .map(|t| Vector4 {
            x: t[0],
            y: t[1],
            z: t[2],
            w: t[3],
        })
        .collect();
    let colors: Vec<Vector4> = snap
        .colors
        .iter()
        .map(|c| Vector4 {
            x: c[0] as f32 * INV_255,
            y: c[1] as f32 * INV_255,
            z: c[2] as f32 * INV_255,
            w: c[3] as f32 * INV_255,
        })
        .collect();
    let uv: [Vec<Vector4>; 8] = std::array::from_fn(|ch| {
        snap.uvs[ch]
            .iter()
            .map(|u| Vector4 {
                x: u[0],
                y: u[1],
                z: u[2],
                w: u[3],
            })
            .collect()
    });
    let indices: Vec<u32> = snap.indices.iter().map(|&i| i as u32).collect();
    let submeshes = vec![SubMeshPacket {
        index_start: 0,
        index_count: snap.index_count as i32,
        topology: 0,
        base_vertex: 0,
    }];
    owned::Mesh {
        positions,
        normals,
        tangents,
        colors,
        uv,
        indices,
        submeshes,
    }
}

fn upload_particle_mesh_native<B: RenderBackend + ?Sized>(
    backend: &B,
    handle: u64,
    buffer_id: u64,
) {
    if handle == 0 || buffer_id == 0 || backend.is_null() {
        return;
    }
    if backend.supports_prepacked_mesh() {
        let prepacked = unbound_world::particle_mesh::with_native_mesh(buffer_id, |snap| {
            owned::pack_particle_mesh_soa(
                snap.positions,
                snap.normals,
                snap.tangents,
                snap.colors,
                snap.uvs,
                snap.indices,
                snap.index_count,
            )
        });
        if let Some(prepacked) = prepacked {
            backend.upload_mesh_prepacked(handle, prepacked);
        }
        return;
    }
    let mesh = unbound_world::particle_mesh::with_native_mesh(buffer_id, snapshot_to_owned_mesh);
    if let Some(mesh) = mesh {
        backend.upload_mesh(handle, mesh);
    }
}

/// Builds and uploads a batch of native particle meshes in parallel using `backend`'s preferred
/// upload path (prepacked SoA batch or owned mesh).
///
/// # Safety
/// `request` must be null or point to a valid [`unbound_world::particle_mesh::NativeParticleMeshBatchRequest`]
/// whose nested pointers remain valid for the duration of the call.
pub unsafe fn build_and_upload_particle_meshes_batch<B: RenderBackend + ?Sized>(
    backend: &B,
    request: *const std::ffi::c_void,
) -> u32 {
    if request.is_null() {
        return 0;
    }
    let req = unsafe {
        &*(request as *const unbound_world::particle_mesh::NativeParticleMeshBatchRequest)
    };
    if backend.is_null() {
        let ok = unsafe {
            unbound_world::particle_mesh::build_batch_parallel(req, |_, _, _| None::<()>)
        };
        return u32::from(ok.is_some());
    }
    if backend.supports_prepacked_mesh() {
        let uploads = unsafe {
            unbound_world::particle_mesh::build_batch_parallel(req, |_, _, snap| {
                Some(owned::pack_particle_mesh_soa(
                    snap.positions,
                    snap.normals,
                    snap.tangents,
                    snap.colors,
                    snap.uvs,
                    snap.indices,
                    snap.index_count,
                ))
            })
        };
        let Some(uploads) = uploads else {
            return 0;
        };
        if !uploads.is_empty() {
            backend.upload_meshes_prepacked_batch(uploads);
        }
        return 1;
    }
    let uploads = unsafe {
        unbound_world::particle_mesh::build_batch_parallel(req, |_, _, snap| {
            Some(snapshot_to_owned_mesh(snap))
        })
    };
    let Some(uploads) = uploads else {
        return 0;
    };
    for (handle, mesh) in uploads {
        backend.upload_mesh(handle, mesh);
    }
    1
}

/// Forwards a native `unbound-world` draw-table binary command stream directly to `backend`,
/// preferring the zero-copy raw command fast path when supported.
pub fn submit_direct_world_stream<B: RenderBackend + ?Sized>(backend: &B, slice: &[u8]) -> u32 {
    if slice.is_empty() {
        return 1;
    }
    if backend.submit_raw_commands(slice, 0) {
        return 1;
    }
    match commands::parse_session(slice, false) {
        Ok(batch) => {
            if !batch.is_empty() {
                backend.submit_commands(batch);
            }
            1
        }
        Err(e) => {
            tracing::error!("cannot parse direct world render commands: {e:#}");
            0
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::mem::{offset_of, size_of};

    /// The managed side's layouts (checked by a matching test there).
    #[test]
    fn texture_depth_sampler_state_is_independent_of_samples_and_legacy_packets() {
        // A zero-data packet needs no pointer; sample count occupies the following byte.
        let mut packet: TexturePacket = unsafe { std::mem::zeroed() };
        packet.render_target = 1 | 128 | 64 | (4 << 8);
        let read = |p: &TexturePacket| unsafe { owned::Texture::from_packet(p) };
        let texture = read(&packet);
        assert_eq!(texture.depth_compare, Some(true));
        assert_eq!(texture.samples, 4);
        packet.render_target &= !64;
        assert_eq!(read(&packet).depth_compare, Some(false));
        packet.render_target &= !128;
        assert_eq!(read(&packet).depth_compare, None);
        assert_eq!(read(&packet).samples, 4);
    }

    #[test]
    fn layouts() {
        assert_eq!(size_of::<Matrix4x4>(), 64);
        assert_eq!(size_of::<MaterialProperty>(), 72);
        assert_eq!(size_of::<MeshPacket>(), 136);
        assert_eq!(offset_of!(MeshPacket, uv), 40);
    }

    /// The normalized 16-bit, 10-10-10-2, integer and signed normalized 8-bit codes extend the
    /// table by value: the packet keeps its layout, and codes past the table are rejected.
    #[test]
    fn texture_format_codes() {
        use texture_format::*;
        assert_eq!(
            (RG16_UNORM, RGBA16_UNORM, RGB10A2_UNORM, R16_UNORM),
            (13, 14, 15, 16)
        );
        assert_eq!((R8_SNORM, RG8_SNORM, RGBA8_SNORM), (35, 36, 37));
        assert_eq!((R8_UNORM, RG8_UNORM), (45, 46));
        for code in 0..=RGB16_SNORM {
            assert_eq!(validate(code), Ok(code));
        }
        assert!(!float_data(R8_UNORM) && !float_data(RG8_UNORM) && !block_compressed(R8_UNORM));
        assert!((BC1_COLOR..=BC6H).all(block_compressed) && block_compressed(BC7_DATA));
        assert!(!block_compressed(RGBA8_SNORM) && !block_compressed(SRGB_RGBA8));
        // The integer codes follow the normalized ones, without upload data.
        assert_eq!((integer(1, 8, false), integer(4, 32, true)), (17, 34));
        assert!((INTEGER_FIRST..=INTEGER_LAST).all(|c| !float_data(c)));
        for code in [-1, RGB16_SNORM + 1, i32::MAX, i32::MIN] {
            assert!(validate(code).is_err(), "{code} is accepted");
        }
        for code in [
            RG16_UNORM,
            RGBA16_UNORM,
            RGB10A2_UNORM,
            R16_UNORM,
            R8_SNORM,
            RG8_SNORM,
            RGBA8_SNORM,
        ] {
            assert!(float_data(code), "{code} data is not four floats");
        }
        let floats: Vec<i32> = (0..=16).filter(|&c| float_data(c)).collect();
        assert_eq!(floats, [2, 6, 9, 10, 11, 12, 13, 14, 15, 16]);
        // The packet itself does not change (NativeApi layout).
        assert_eq!(offset_of!(TexturePacket, format), 8);
        assert_eq!(offset_of!(TexturePacket, wrap_w), 64);
        assert_eq!(offset_of!(TexturePacket, logical_width), 68);
        assert_eq!(offset_of!(TexturePacket, logical_height), 72);
        assert_eq!(size_of::<TexturePacket>(), 80);
        // Flag 1 << 16 (screen channel order) sits above the sample count's bits 8..15.
        let packet = |render_target| TexturePacket {
            width: 4,
            height: 4,
            format: 0,
            mip_count: 1,
            data: std::ptr::null(),
            data_length: 0,
            filter_mode: 1,
            wrap_u: 1,
            wrap_v: 1,
            aniso_level: 1,
            render_target,
            depth_bits: 24,
            layers: 1,
            dimension: 0,
            wrap_w: 1,
            logical_width: 0,
            logical_height: 0,
        };
        let stand_in = unsafe { owned::Texture::from_packet(&packet(1 | (8 << 8) | (1 << 16))) };
        assert!(stand_in.screen_order && stand_in.render_target);
        assert_eq!(stand_in.samples, 8);
        let plain = unsafe { owned::Texture::from_packet(&packet(1 | (8 << 8))) };
        assert!(!plain.screen_order);
    }

    #[test]
    fn prepacked_pool_reuses_dirty_buffers_with_exact_zero_padding() {
        let pos = [[1.0_f32, 2.0, 3.0], [4.0, 5.0, 6.0], [7.0, 8.0, 9.0]];
        let nrm = [[0.0_f32, 1.0, 0.0]; 3];
        let col = [[255u8, 128, 64, 255]; 3];
        let uv0 = [[0.25_f32, 0.75, 0.0, 0.0]; 3];
        let idx = [0i32, 1, 2];
        let empty_uv: &[[f32; 4]] = &[];

        let first = owned::pack_particle_mesh_soa(
            &pos,
            &nrm,
            &[],
            &col,
            [
                &uv0, empty_uv, empty_uv, empty_uv, empty_uv, empty_uv, empty_uv, empty_uv,
            ],
            &idx,
            3,
        );
        let expected_bytes = first.vertex_bytes.clone();
        let expected_indices = first.indices.clone();

        // Poison the entire buffer with 0xAA before recycling to prove `pack_particle_mesh_soa`
        // overwrites every byte including inter-section alignment padding (no stale garbage).
        let mut dirty = first;
        dirty.vertex_bytes.fill(0xAA);
        dirty.indices.fill(0xDEAD_BEEF);
        owned::recycle_prepacked_mesh(dirty);

        let second = owned::pack_particle_mesh_soa(
            &pos,
            &nrm,
            &[],
            &col,
            [
                &uv0, empty_uv, empty_uv, empty_uv, empty_uv, empty_uv, empty_uv, empty_uv,
            ],
            &idx,
            3,
        );
        assert_eq!(second.vertex_bytes, expected_bytes);
        assert_eq!(second.indices, expected_indices);
        assert!(!second.all_positions_zero);
        owned::recycle_prepacked_mesh(second);

        // Empty mesh case (n == 0) must also produce all-zero bytes from a dirty recycled buffer.
        let empty = owned::pack_particle_mesh_soa(&[], &[], &[], &[], [empty_uv; 8], &[], 0);
        assert!(empty.vertex_bytes.iter().all(|&b| b == 0));
        assert!(empty.all_positions_zero);
        owned::recycle_prepacked_mesh(empty);
    }
}

#[cfg(test)]
mod external_texture_info_tests {
    use super::ExternalTextureInfo;

    #[test]
    fn external_texture_metadata_keeps_its_wire_layout_and_shape() {
        assert_eq!(std::mem::size_of::<ExternalTextureInfo>(), 32);
        assert_eq!(std::mem::offset_of!(ExternalTextureInfo, dimension), 20);
        assert_eq!(std::mem::offset_of!(ExternalTextureInfo, linear), 24);
        let mut info = ExternalTextureInfo {
            width: 7,
            height: 3,
            depth: 2,
            format: 4,
            mip_count: 3,
            dimension: 3,
            linear: 1,
            flags: 1,
        };
        assert!(info.validate().is_ok());
        info.dimension = 2;
        assert!(info.validate().is_err());
        info.depth = 1;
        assert!(info.validate().is_ok());
        info.dimension = 4;
        assert!(info.validate().is_err());
        info.width = 8;
        info.height = 8;
        info.mip_count = 4;
        assert!(info.validate().is_ok());
        info.mip_count = 5;
        assert!(info.validate().is_err());
        info.mip_count = 1;
        info.width = 0;
        assert!(info.validate().is_err());
        info.width = -1;
        assert!(info.validate().is_err());
    }
}

#[cfg(test)]
mod upload_mesh_packet_tests {
    use super::*;
    use std::sync::Mutex;

    struct RecordingBackend {
        prepacked_supported: bool,
        raw_supported: bool,
        native_deformed_supported: bool,
        meshes: Mutex<Vec<(u64, owned::Mesh)>>,
        prepacked: Mutex<Vec<(u64, owned::PrepackedMesh)>>,
        deformed: Mutex<Vec<(u64, Vec<Vector3>, Vec<Vector3>, Vec<Vector4>)>>,
        native_deformed: Mutex<Vec<(u64, u64)>>,
        raw_streams: Mutex<Vec<Vec<u8>>>,
        batches: Mutex<Vec<usize>>,
    }

    impl RecordingBackend {
        fn new(prepacked_supported: bool, raw_supported: bool) -> Self {
            Self {
                prepacked_supported,
                raw_supported,
                native_deformed_supported: false,
                meshes: Mutex::new(Vec::new()),
                prepacked: Mutex::new(Vec::new()),
                deformed: Mutex::new(Vec::new()),
                native_deformed: Mutex::new(Vec::new()),
                raw_streams: Mutex::new(Vec::new()),
                batches: Mutex::new(Vec::new()),
            }
        }
    }

    impl RenderBackend for RecordingBackend {
        fn upload_mesh(&self, handle: u64, mesh: owned::Mesh) {
            self.meshes.lock().unwrap().push((handle, mesh));
        }
        fn supports_prepacked_mesh(&self) -> bool {
            self.prepacked_supported
        }
        fn upload_mesh_prepacked(&self, handle: u64, mesh: owned::PrepackedMesh) {
            self.prepacked.lock().unwrap().push((handle, mesh));
        }
        fn upload_mesh_deformed(
            &self,
            handle: u64,
            positions: Vec<Vector3>,
            normals: Vec<Vector3>,
            tangents: Vec<Vector4>,
        ) {
            self.deformed
                .lock()
                .unwrap()
                .push((handle, positions, normals, tangents));
        }
        fn upload_mesh_deformed_native(&self, handle: u64, skin_output_id: u64) -> bool {
            if !self.native_deformed_supported {
                return false;
            }
            self.native_deformed
                .lock()
                .unwrap()
                .push((handle, skin_output_id));
            true
        }
        fn release_mesh(&self, _: u64) {}
        fn upload_texture(&self, _: u64, _: owned::Texture) {}
        fn release_texture(&self, _: u64) {}
        fn update_material(&self, _: u64, _: owned::Material) {}
        fn release_material(&self, _: u64) {}
        fn submit_commands(&self, commands: commands::CommandBatch) {
            self.batches.lock().unwrap().push(commands.len());
        }
        fn submit_raw_commands(&self, bytes: &[u8], _end_frames: usize) -> bool {
            if !self.raw_supported {
                return false;
            }
            self.raw_streams.lock().unwrap().push(bytes.to_vec());
            true
        }
    }

    #[test]
    fn upload_mesh_packet_handles_native_particle_and_deformed_sentinels() {
        // 1. Build a real 1-particle quad in unbound-world's native particle staging store.
        let pm = unbound_world::particle_mesh::api();
        let buffer_id = (pm.buffer_create)();
        assert_ne!(buffer_id, 0);

        let mut particle: unbound_world::particles::NativeParticle = unsafe { std::mem::zeroed() };
        particle.position = [1.0, 2.0, 3.0];
        particle.lifetime = 1.0;
        particle.start_lifetime = 1.0;
        particle.inv_start_lifetime = 1.0;
        particle.start_size = [1.0, 1.0, 1.0];
        particle.start_color = [255, 128, 64, 255];

        let identity = [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let mut cfg: unbound_world::particle_mesh::NativeParticleBuildConfig =
            unsafe { std::mem::zeroed() };
        cfg.render_mode = 0; // Billboard
        cfg.flags = unbound_world::particle_mesh::BUILD_FLAG_STREAM_COLORS
            | unbound_world::particle_mesh::BUILD_FLAG_FAST_DEFAULT_UV;
        cfg.uv_channel_count = 1;
        cfg.to_world = identity;
        cfg.local_frame = identity;
        cfg.emitter_scale = [1.0, 1.0, 1.0];
        cfg.system_rotation = [0.0, 0.0, 0.0, 1.0];
        cfg.output_rotation = [0.0, 0.0, 0.0, 1.0];
        cfg.min_particle_size = 0.0;
        cfg.max_particle_size = 0.5;
        cfg.normal_direction = 1.0;
        cfg.view.right = [1.0, 0.0, 0.0];
        cfg.view.up = [0.0, 1.0, 0.0];
        cfg.view.forward = [0.0, 0.0, 1.0];
        cfg.view.tan_half_fov = 0.577;
        cfg.view.aspect = 1.0;

        let curves = [unbound_world::particles::NativeCurve::default();
            unbound_world::particle_mesh::MESH_CURVE_SLOTS];
        let gradients = [unbound_world::particle_mesh::NativeGradient::default();
            unbound_world::particle_mesh::MESH_GRADIENT_SLOTS];
        let mut out_res: unbound_world::particle_mesh::NativeParticleMeshResult =
            unsafe { std::mem::zeroed() };
        let built = (pm.build_quads_native)(
            buffer_id,
            4,
            6,
            1,
            &particle,
            1,
            &cfg,
            curves.as_ptr(),
            curves.len() as u32,
            std::ptr::null(),
            0,
            gradients.as_ptr(),
            gradients.len() as u32,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            std::ptr::null(),
            std::ptr::null(),
            0,
            std::ptr::null(),
            0,
            &mut out_res,
        );
        assert_eq!(built, 1);
        assert_eq!(out_res.vertex_count, 4);
        assert_eq!(out_res.index_count, 6);

        let mut packet: MeshPacket = unsafe { std::mem::zeroed() };
        packet.submesh_count = MESH_PACKET_PARTICLE_NATIVE;
        packet.vertex_count = buffer_id as u32 as i32;
        packet.index_count = (buffer_id >> 32) as u32 as i32;

        // Prepacked backend (GpuBackend on desktop, iOS, Android) receives SoA prepacked vertices.
        let prepacked_backend = RecordingBackend::new(true, true);
        unsafe { upload_mesh_packet(&prepacked_backend, 77, &packet) };
        {
            let uploaded = prepacked_backend.prepacked.lock().unwrap();
            assert_eq!(uploaded.len(), 1);
            assert_eq!(uploaded[0].0, 77);
            assert_eq!(uploaded[0].1.sections.vertices, 4);
            assert_eq!(uploaded[0].1.indices.len(), 6);
            assert!(!uploaded[0].1.all_positions_zero);
            assert!(prepacked_backend.meshes.lock().unwrap().is_empty());
        }

        // Non-prepacked backend receives owned::Mesh with 4 vertices and 6 indices.
        let plain_backend = RecordingBackend::new(false, false);
        unsafe { upload_mesh_packet(&plain_backend, 88, &packet) };
        {
            let uploaded = plain_backend.meshes.lock().unwrap();
            assert_eq!(uploaded.len(), 1);
            assert_eq!(uploaded[0].0, 88);
            assert_eq!(uploaded[0].1.positions.len(), 4);
            assert_eq!(uploaded[0].1.indices.len(), 6);
            assert_eq!(uploaded[0].1.submeshes[0].index_count, 6);
        }

        // Zero handle or null packet is a safe no-op.
        unsafe { upload_mesh_packet(&prepacked_backend, 0, &packet) };
        unsafe { upload_mesh_packet(&prepacked_backend, 77, std::ptr::null()) };
        assert_eq!(prepacked_backend.prepacked.lock().unwrap().len(), 1);

        (pm.buffer_destroy)(buffer_id);

        // 2. Native skinning output (MESH_PACKET_DEFORMED_NATIVE) forwards to upload_mesh_deformed.
        let sk = unbound_world::skinning::api();
        let out_id = (sk.output_create)();
        assert_ne!(out_id, 0);
        let src_pos = [[1.0_f32, 0.0, 0.0], [0.0, 2.0, 0.0]];
        let src_norm = [[0.0_f32, 1.0, 0.0], [0.0, 0.0, 1.0]];
        let src_tan = [[1.0_f32, 0.0, 0.0, 1.0], [0.0, 1.0, 0.0, 1.0]];
        let weights = [
            unbound_world::skinning::NativeBoneWeight {
                weight0: 1.0,
                weight1: 0.0,
                weight2: 0.0,
                weight3: 0.0,
                bone_index0: 0,
                bone_index1: 0,
                bone_index2: 0,
                bone_index3: 0,
            },
            unbound_world::skinning::NativeBoneWeight {
                weight0: 1.0,
                weight1: 0.0,
                weight2: 0.0,
                weight3: 0.0,
                bone_index0: 0,
                bone_index1: 0,
                bone_index2: 0,
                bone_index3: 0,
            },
        ];
        let src_desc = unbound_world::skinning::NativeSkinSourceDesc {
            vertex_count: 2,
            flags: 0,
            positions: src_pos.as_ptr(),
            normals: src_norm.as_ptr(),
            tangents: src_tan.as_ptr(),
            fixed_weights: weights.as_ptr(),
            fixed_weights_len: 2,
            var_counts_len: 0,
            var_counts: std::ptr::null(),
            var_offsets: std::ptr::null(),
            var_offsets_len: 0,
            var_influences_len: 0,
            var_influences: std::ptr::null(),
            blend_shape_frame_counts: std::ptr::null(),
            blend_shape_count: 0,
            blend_frame_total: 0,
            blend_frames: std::ptr::null(),
        };
        let src_id = (sk.source_upsert)(0, &src_desc);
        assert_ne!(src_id, 0);
        let bone_mat: [f32; 16] = [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 5.0, 0.0, 0.0, 1.0,
        ];
        let mut bounds: unbound_world::skinning::NativeSkinBounds = unsafe { std::mem::zeroed() };
        let job = unbound_world::skinning::NativeRetainedSkinJob {
            source_id: src_id,
            output_id: out_id,
            flags: unbound_world::skinning::SKIN_FLAG_IS_SKINNED
                | unbound_world::skinning::SKIN_FLAG_SAME_NORMAL_MAT,
            max_bones: 4,
            bone_count: 1,
            blend_weight_count: 0,
            matrices: &bone_mat,
            normal_matrices: &bone_mat,
            blend_weights: std::ptr::null(),
            fallback: identity,
            normal_fallback: identity,
            out_bounds: &mut bounds,
        };
        assert_eq!((sk.skin_mesh_retained)(&job), 1);

        let mut skin_pkt: MeshPacket = unsafe { std::mem::zeroed() };
        skin_pkt.submesh_count = MESH_PACKET_DEFORMED_NATIVE;
        skin_pkt.vertex_count = out_id as u32 as i32;
        skin_pkt.index_count = (out_id >> 32) as u32 as i32;
        // Fallback path (upload_mesh_deformed_native returns false) copies slices & updates sprite cache.
        unsafe { upload_mesh_packet(&prepacked_backend, 99, &skin_pkt) };
        {
            let defs = prepacked_backend.deformed.lock().unwrap();
            assert_eq!(defs.len(), 1);
            assert_eq!(defs[0].0, 99);
            assert_eq!(defs[0].1.len(), 2);
            assert!((defs[0].1[0].x - 6.0).abs() < 1e-4);
            assert!((defs[0].1[1].y - 2.0).abs() < 1e-4);
        }
        // Direct native path (upload_mesh_deformed_native returns true) bypasses Vec copies.
        let mut direct_backend = RecordingBackend::new(true, true);
        direct_backend.native_deformed_supported = true;
        unsafe { upload_mesh_packet(&direct_backend, 99, &skin_pkt) };
        {
            assert!(direct_backend.deformed.lock().unwrap().is_empty());
            assert_eq!(
                direct_backend.native_deformed.lock().unwrap().as_slice(),
                &[(99, out_id)]
            );
        }
        (sk.output_destroy)(out_id);
        (sk.source_destroy)(src_id);

        // 3. Direct world stream forwarding uses raw fast path when supported and parses otherwise.
        let mut draw_bytes = vec![0u8; 134];
        draw_bytes[0] = 9; // op::DRAW
        draw_bytes[1..9].copy_from_slice(&42u64.to_le_bytes());
        draw_bytes[13..21].copy_from_slice(&99u64.to_le_bytes());
        draw_bytes[21..25].copy_from_slice(&(-3i32).to_le_bytes());
        assert_eq!(submit_direct_world_stream(&prepacked_backend, &[]), 1);
        assert_eq!(
            submit_direct_world_stream(&prepacked_backend, &draw_bytes),
            1
        );
        assert_eq!(prepacked_backend.raw_streams.lock().unwrap().len(), 1);
        assert_eq!(submit_direct_world_stream(&plain_backend, &draw_bytes), 1);
        assert_eq!(plain_backend.batches.lock().unwrap().as_slice(), &[1]);
    }
}
