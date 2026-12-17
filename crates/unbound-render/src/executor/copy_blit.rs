//! Texture/depth/channel/packed copies, framebuffer resolves, GrabPass, and helper WGSL pipelines.

use super::*;

/// How many [`UnityRenderer::repack_texture`] shapes are kept.
pub(super) const REPACK_TEXTURES_KEPT: usize = 4;

#[derive(Clone)]
pub(super) struct RepackTexture {
    pub(super) texture: wgpu::Texture,
    pub(super) native_packed: wgpu::MetalPackedFormat,
    pub(super) target: wgpu::TextureView,
    pub(super) alternate: Option<wgpu::TextureView>,
}

impl RepackTexture {
    pub(super) fn sample(&self, srgb: bool) -> &wgpu::TextureView {
        if self.texture.format().is_srgb() == srgb {
            &self.target
        } else {
            self.alternate
                .as_ref()
                .expect("sampled display format has two views")
        }
    }
}

/// A texture-to-texture copy.
pub(super) struct Copy {
    pub(super) source: wgpu::Texture,
    pub(super) source_mip: u32,
    pub(super) source_origin: wgpu::Origin3d,
    pub(super) destination: wgpu::Texture,
    pub(super) destination_mip: u32,
    pub(super) destination_origin: wgpu::Origin3d,
    pub(super) size: wgpu::Extent3d,
    /// Set when the color is drawn into the destination storage before copying it.
    pub(super) channels: Option<ChannelCopy>,
}

impl Copy {
    /// Encodes the copy of texels from its source, which needs no repacking.
    pub(super) fn encode(&self, encoder: &mut wgpu::CommandEncoder) {
        self.encode_from(encoder, (&self.source, self.source_mip, self.source_origin));
    }

    /// Encodes the copy of texels from `source` (its own, or its texels repacked), its level and
    /// origin.
    pub(super) fn encode_from(
        &self,
        encoder: &mut wgpu::CommandEncoder,
        (source, mip_level, origin): (&wgpu::Texture, u32, wgpu::Origin3d),
    ) {
        encoder.copy_texture_to_texture(
            wgpu::TexelCopyTextureInfo {
                texture: source,
                mip_level,
                origin,
                aspect: wgpu::TextureAspect::All,
            },
            wgpu::TexelCopyTextureInfo {
                texture: &self.destination,
                mip_level: self.destination_mip,
                origin: self.destination_origin,
                aspect: wgpu::TextureAspect::All,
            },
            self.size,
        );
    }
}

/// A texture copied texel for texel into another of its size by a draw: a render target's depth
/// into its float color copy (what sampling it reads), or a float texture's values as integer
/// bits (what an integer slot reads of it).
pub(super) struct DepthCopy {
    pub(super) depth: wgpu::TextureView,
    pub(super) target: wgpu::TextureView,
    pub(super) kind: CopyKind,
}

/// What a [`DepthCopy`] reads and writes.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum CopyKind {
    /// A depth buffer into floats.
    Depth,
    /// A multisampled depth buffer's sample `DeviceConventions::depth_resolve_sample` into
    /// floats.
    DepthMultisampled,
    /// Depth into normalized 16-bit storage, preserving D16 interpolation precision.
    Depth16,
    Depth16Multisampled,
    /// Floats as unsigned integer bits.
    UintBits,
    /// Floats as signed integer bits.
    SintBits,
    /// 8-bit normalized texels into one channel and into four ([`ChannelCopy`]); four
    /// channels stored blue first ([`ChannelCopy`] between the screen and a texture).
    ToR8,
    ToRgba8,
    ToBgra8,
    /// Alpha channel extracted from an RGBA8 temporary into `Alpha8` storage (`R8Unorm`, or
    /// `Rgba8Unorm` when falling back without swizzle) for `Graphics.ConvertTexture` on Metal
    /// (Unity 6000.0.71f1, tests/projects/alpha8storage `convert.rgbaToA8`).
    AlphaToR8,
    AlphaToRgba8,
    /// Two-channel `Rg8Unorm` <-> fallback `Rgba8UnormSrgb` (`R8G8_SRGB`) sRGB-converting copies
    /// on Vulkan (`DeviceConventions::rg8_srgb_copies_convert`, tests/projects/textureformats
    /// `vulkan-r8-srgb.jsonl` `tex.r8srgb.copy.RG16.*`).
    Rg8ToRgba8Srgb,
    Rgba8SrgbToRg8,
    /// RGBA8 texels with red and blue traded: the stored bytes of a texture stored blue first
    /// copied into one stored red first, or back (`DeviceConventions::bgra_copies_bytes`).
    SwapRedBlue,
    /// An RGBA8 target's texels as a 5-6-5, 5-5-5-1 or 4-4-4-4 target keeps them
    /// (`PACKED_TEXELS_WGSL`: the Editor's devices keep a value drawn into such a target at its
    /// channels' bits, measured by tests/projects/samplerstates Packed.*; Unbound stores RGBA8
    /// and packs a level drawn into before anything reads it, `mark_packed`).
    Packed565,
    Packed5551,
    Packed4444,
    /// Native Metal 16-bit packed conversion when copying between a packed `RenderTexture` and
    /// an 8-bit `Texture2D` of the same declared format (or vice versa).
    ToMetalB5g6r5,
    ToMetalA1bgr5,
    ToMetalAbgr4,
}

// The texture protocol supports 1, 2, 4 and 8 samples.
pub(super) const COPY_SAMPLE_CLASSES: usize = 4;

impl CopyKind {
    pub(super) const COUNT: usize = 20;

    pub(super) fn index(self) -> usize {
        self as usize
    }

    pub(super) fn native_packed(self) -> wgpu::MetalPackedFormat {
        match self {
            Self::ToMetalB5g6r5 => wgpu::MetalPackedFormat::B5g6r5Unorm,
            Self::ToMetalA1bgr5 => wgpu::MetalPackedFormat::A1bgr5Unorm,
            Self::ToMetalAbgr4 => wgpu::MetalPackedFormat::Abgr4Unorm,
            _ => wgpu::MetalPackedFormat::None,
        }
    }
}

/// How a [`Copy`] between R8 textures kept in different 8-bit storages repacks the texels:
/// R8_UNorm is kept in one channel, R8_SRGB (sRGB in a linear project) as RGBA8. The source level
/// is drawn into a texture of the destination's storage, which is then copied. The Unity
/// 6000.0.71f1 Editor copies between R8_UNorm and R8_SRGB on the GPU, but leaves the GPU texels of
/// R8G8_UNorm and R8G8_SRGB copies as they were (tests/projects/texturecompression
/// channels.copy.*), so RG8 and RGBA8 storages are not joined.
pub(super) struct ChannelCopy {
    /// The source's level (and slice), viewed as stored.
    pub(super) source: wgpu::TextureView,
    pub(super) size: wgpu::Extent3d,
    pub(super) transfer: ChannelTransfer,
}

pub(super) enum ChannelTransfer {
    Storage(CopyKind),
    PackedBits {
        source: u8,
        destination: u8,
        destination_format: wgpu::TextureFormat,
        destination_packed: wgpu::MetalPackedFormat,
    },
    Framebuffer {
        srgb: bool,
        display: Option<FramebufferDisplay>,
        destination_format: wgpu::TextureFormat,
        destination_packed: wgpu::MetalPackedFormat,
    },
}

#[derive(Clone, Copy)]
pub(super) struct FramebufferDisplay {
    pub(super) format: wgpu::TextureFormat,
    pub(super) resize_uniform: Option<u32>,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash)]
pub(super) enum FramebufferTransfer {
    LinearToDisplay,
    ResizeToDisplay,
    SrgbToTexture,
    UnormToTexture,
}

/// The [`ChannelCopy`] kind from `source` storage into `destination` storage: between R8 and
/// RGBA8, and (`screen_order`: one end is the screen stored blue first, or a grab of it) between
/// BGRA8 and RGBA8, keeping each channel's stored value as copies between the screen and render
/// textures did where both were RGBA8 (a camera seeded from the screen,
/// `CaptureScreenshotIntoRenderTexture`, a script's `CopyTexture` of `CameraTarget`; the batch-mode
/// macOS Editor copies nothing there, tests/projects/nativegfx `residuals-metal.json`). Textures
/// stored blue first elsewhere (a plugin's) keep their exact-storage rule (`raw_copy_compatible`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum PackedCopyPlan {
    /// Same declared 16-bit packed format across expanded 8-bit and native Metal packed storage.
    Storage(CopyKind),
    /// Two differing 16-bit packed formats on Metal: copy raw 16-bit packed words without color
    /// conversion (matches Unity 6000.0.71f1 macOS Metal `Graphics.CopyTexture`).
    Bits {
        source: u8,
        destination: u8,
        destination_format: wgpu::TextureFormat,
        destination_packed: wgpu::MetalPackedFormat,
    },
}

/// Plans a copy involving 16-bit packed formats (`owned::PACKED_*` or native Metal packed
/// storage). Same declared format between expanded 8-bit and native packed storage preserves
/// color values; differing 16-bit packed formats on Metal reinterpret the raw 16-bit word
/// without color conversion; non-packed 8-bit formats (such as RGBA32) into a native packed
/// target return `None` so `CopyTexture` never silently converts unrelated formats.
pub(super) fn packed_copy_plan(
    native_metal_packed_device: bool,
    src_declared: u8,
    src_packed: wgpu::MetalPackedFormat,
    src_format: wgpu::TextureFormat,
    dst_declared: u8,
    dst_packed: wgpu::MetalPackedFormat,
    dst_format: wgpu::TextureFormat,
) -> Option<PackedCopyPlan> {
    let valid_storage = |packed: wgpu::MetalPackedFormat, format: wgpu::TextureFormat| {
        packed != wgpu::MetalPackedFormat::None
            || matches!(
                format.remove_srgb_suffix(),
                wgpu::TextureFormat::Rgba8Unorm | wgpu::TextureFormat::Bgra8Unorm
            )
    };
    if src_declared != 0
        && dst_declared != 0
        && src_declared != dst_declared
        && (native_metal_packed_device
            || src_packed != wgpu::MetalPackedFormat::None
            || dst_packed != wgpu::MetalPackedFormat::None)
    {
        if !valid_storage(src_packed, src_format) || !valid_storage(dst_packed, dst_format) {
            return None;
        }
        return Some(PackedCopyPlan::Bits {
            source: src_declared,
            destination: dst_declared,
            destination_format: dst_format.remove_srgb_suffix(),
            destination_packed: dst_packed,
        });
    }
    if src_packed == dst_packed || src_declared == 0 || src_declared != dst_declared {
        return None;
    }
    let kind = match (
        src_packed,
        src_format.remove_srgb_suffix(),
        dst_packed,
        dst_format.remove_srgb_suffix(),
    ) {
        (
            wgpu::MetalPackedFormat::None,
            wgpu::TextureFormat::Rgba8Unorm | wgpu::TextureFormat::Bgra8Unorm,
            wgpu::MetalPackedFormat::B5g6r5Unorm,
            _,
        ) => Some(CopyKind::ToMetalB5g6r5),
        (
            wgpu::MetalPackedFormat::None,
            wgpu::TextureFormat::Rgba8Unorm | wgpu::TextureFormat::Bgra8Unorm,
            wgpu::MetalPackedFormat::A1bgr5Unorm,
            _,
        ) => Some(CopyKind::ToMetalA1bgr5),
        (
            wgpu::MetalPackedFormat::None,
            wgpu::TextureFormat::Rgba8Unorm | wgpu::TextureFormat::Bgra8Unorm,
            wgpu::MetalPackedFormat::Abgr4Unorm,
            _,
        ) => Some(CopyKind::ToMetalAbgr4),
        (_, _, wgpu::MetalPackedFormat::None, wgpu::TextureFormat::Rgba8Unorm)
            if src_packed != wgpu::MetalPackedFormat::None =>
        {
            Some(CopyKind::ToRgba8)
        }
        (_, _, wgpu::MetalPackedFormat::None, wgpu::TextureFormat::Bgra8Unorm)
            if src_packed != wgpu::MetalPackedFormat::None =>
        {
            Some(CopyKind::ToBgra8)
        }
        _ => None,
    };
    kind.map(PackedCopyPlan::Storage)
}

pub(super) fn channel_copy_kind(
    source: wgpu::TextureFormat,
    destination: wgpu::TextureFormat,
    screen_order: bool,
) -> Option<CopyKind> {
    use wgpu::TextureFormat as F;
    // Repacking reads and writes raw channel values. Physical sRGB storage need not permit
    // a linear view, and unlike equal-format copies a shader pass would convert its bytes.
    match (source, destination) {
        (F::Rgba8Unorm, F::R8Unorm) => Some(CopyKind::ToR8),
        (F::R8Unorm, F::Rgba8Unorm) => Some(CopyKind::ToRgba8),
        (F::Bgra8Unorm, F::Rgba8Unorm) if screen_order => Some(CopyKind::ToRgba8),
        (F::Bgra8Unorm, F::R8Unorm) if screen_order => Some(CopyKind::ToR8),
        (F::Rgba8Unorm, F::Bgra8Unorm) if screen_order => Some(CopyKind::ToBgra8),
        _ => None,
    }
}

pub(super) fn alpha_channel_copy_kind(
    source: wgpu::TextureFormat,
    destination: wgpu::TextureFormat,
) -> Option<CopyKind> {
    use wgpu::TextureFormat as F;
    match (source.remove_srgb_suffix(), destination) {
        (F::Rgba8Unorm, F::R8Unorm) => Some(CopyKind::AlphaToR8),
        (F::Rgba8Unorm, F::Rgba8Unorm) => Some(CopyKind::AlphaToRgba8),
        _ => None,
    }
}

/// The [`ChannelCopy`] kind of a copy that trades red and blue (one end stored blue first, the
/// other red first): between two RGBA8 storages, sRGB or not, the bytes copied as they are.
pub(super) fn swapped_copy_kind(
    source: wgpu::TextureFormat,
    destination: wgpu::TextureFormat,
) -> Option<CopyKind> {
    use wgpu::TextureFormat as F;
    (source.remove_srgb_suffix() == F::Rgba8Unorm
        && destination.remove_srgb_suffix() == F::Rgba8Unorm)
        .then_some(CopyKind::SwapRedBlue)
}

/// Whether two formats keep their texels alike (they may differ in sRGB decoding): a grab
/// texture is kept for a source of the same storage only, BGRA8 and RGBA8 being two.
pub(super) fn same_storage(a: wgpu::TextureFormat, b: wgpu::TextureFormat) -> bool {
    a.remove_srgb_suffix() == b.remove_srgb_suffix()
}

/// The handles of `GrabPass` and framebuffer fetch textures: one per name, 8-bit channel order,
/// native Metal packed format and whether the source is multisampled, so a name grabbed from
/// different storages or sample counts keeps a texture for each instead of remaking one at every
/// switch. Handles count down from `handle::PLAIN_MAX`.
#[derive(Default)]
pub(super) struct GrabSlots {
    pub(super) by_name: HashMap<String, [Option<u64>; 10]>,
    pub(super) count: u64,
}

impl GrabSlots {
    /// The handle of `name`'s texture for a source stored in `(format, packed)` with `samples` samples.
    pub(super) fn handle(
        &mut self,
        name: &str,
        format: wgpu::TextureFormat,
        packed: wgpu::MetalPackedFormat,
        samples: u32,
    ) -> u64 {
        let storage = match packed {
            wgpu::MetalPackedFormat::None => {
                (format.remove_srgb_suffix() == wgpu::TextureFormat::Bgra8Unorm) as usize
            }
            wgpu::MetalPackedFormat::B5g6r5Unorm => 2,
            wgpu::MetalPackedFormat::A1bgr5Unorm => 3,
            wgpu::MetalPackedFormat::Abgr4Unorm => 4,
        };
        let slot = storage + 5 * (samples > 1) as usize;
        if let Some(handle) = self.by_name.get(name).and_then(|slots| slots[slot]) {
            return handle;
        }
        let handle = handle::PLAIN_MAX - self.count;
        self.count += 1;
        self.by_name.entry(name.to_string()).or_default()[slot] = Some(handle);
        handle
    }

    pub(super) fn contains(&self, handle: u64) -> bool {
        handle <= handle::PLAIN_MAX && handle > handle::PLAIN_MAX - self.count
    }
}

/// Vulkan BGRA imports currently support identical physical storage. Cross-order and
/// cross-encoding copies need a conversion path; the other backends keep their existing
/// compatible-format rule.
pub(super) fn raw_copy_compatible(
    source: wgpu::TextureFormat,
    destination: wgpu::TextureFormat,
    exact_bgra: bool,
) -> bool {
    use wgpu::TextureFormat as F;
    if exact_bgra
        && (matches!(source, F::Bgra8Unorm | F::Bgra8UnormSrgb)
            || matches!(destination, F::Bgra8Unorm | F::Bgra8UnormSrgb))
    {
        source == destination
    } else {
        source.remove_srgb_suffix() == destination.remove_srgb_suffix()
    }
}

/// A batch buffer's window copied on the GPU into a draw's uniform block, after the work before
/// the draw: the instance data a BatchRendererGroup draw reads in uniform buffer mode, whoever
/// wrote it (SetData, a compute kernel, a copy).
pub(super) struct WindowCopy {
    pub(super) source: wgpu::Buffer,
    pub(super) source_offset: u64,
    /// The byte offset in the frame's uniform buffer ([`compiled::CompiledPrograms::uniform_buffer`]).
    pub(super) offset: u64,
    pub(super) size: u64,
}

impl WindowCopy {
    pub(super) fn encode(
        &self,
        encoder: &mut wgpu::CommandEncoder,
        uniforms: Option<&wgpu::Buffer>,
    ) {
        if let Some(uniforms) = uniforms {
            encoder.copy_buffer_to_buffer(
                &self.source,
                self.source_offset,
                uniforms,
                self.offset,
                self.size,
            );
        }
    }
}

pub(super) struct DesaturateOp {
    pub(super) src_texture: wgpu::Texture,
    pub(super) scratch_texture: wgpu::Texture,
    pub(super) scratch_view: wgpu::TextureView,
    pub(super) scratch_id: u64,
    pub(super) dst_view: wgpu::TextureView,
    pub(super) format: wgpu::TextureFormat,
    pub(super) size: wgpu::Extent3d,
    pub(super) params: [f32; 8],
}

const DESATURATE_WGSL: &str = r#"
struct DesaturateParams {
    sat_bright: vec4<f32>,
    tint: vec4<f32>,
};

@group(0) @binding(0) var src_tex: texture_2d<f32>;
@group(0) @binding(1) var<uniform> params: DesaturateParams;

@vertex
fn vs(@builtin(vertex_index) vid: u32) -> @builtin(position) vec4<f32> {
    let x = f32((vid & 1u) << 2u) - 1.0;
    let y = f32((vid & 2u) << 1u) - 1.0;
    return vec4<f32>(x, y, 0.0, 1.0);
}

@fragment
fn fs(@builtin(position) pos: vec4<f32>) -> @location(0) vec4<f32> {
    let c = textureLoad(src_tex, vec2<i32>(pos.xy), 0);
    let luma = dot(c.rgb, vec3<f32>(0.2126, 0.7152, 0.0722));
    let desat = mix(vec3<f32>(luma), c.rgb, params.sat_bright.x);
    let dimmed = desat * params.sat_bright.y;
    let out_rgb = mix(dimmed, params.tint.rgb, params.tint.a);
    return vec4<f32>(out_rgb, c.a);
}
"#;

pub(super) struct SelectionOutlineOp {
    pub(super) mask_handle: u64,
    pub(super) mask_generation: u64,
    pub(super) mask_view: wgpu::TextureView,
    pub(super) dst_view: wgpu::TextureView,
    pub(super) resolve_view: Option<wgpu::TextureView>,
    pub(super) target_texture: Option<wgpu::Texture>,
    pub(super) format: wgpu::TextureFormat,
    pub(super) samples: u32,
    pub(super) params: [f32; 16],
}

const SELECTION_OUTLINE_WGSL: &str = r#"
struct SelectionOutlineParams {
    primary_color: vec4<f32>,
    child_color: vec4<f32>,
    outline_info: vec4<f32>,
    dst_size: vec4<f32>,
};

@group(0) @binding(0) var mask_tex: texture_2d<f32>;
@group(0) @binding(1) var<uniform> params: SelectionOutlineParams;

@vertex
fn vs(@builtin(vertex_index) vid: u32) -> @builtin(position) vec4<f32> {
    let x = f32((vid & 1u) << 2u) - 1.0;
    let y = f32((vid & 2u) << 1u) - 1.0;
    return vec4<f32>(x, y, 0.0, 1.0);
}

fn sample_mask(coord: vec2<i32>, dims: vec2<i32>) -> vec2<f32> {
    let c = clamp(coord, vec2<i32>(0, 0), dims - vec2<i32>(1, 1));
    return textureLoad(mask_tex, c, 0).rg;
}

@fragment
fn fs(@builtin(position) pos: vec4<f32>) -> @location(0) vec4<f32> {
    let dims = vec2<i32>(max(1, i32(params.outline_info.z)), max(1, i32(params.outline_info.w)));
    let dst = vec2<f32>(max(1.0, params.dst_size.x), max(1.0, params.dst_size.y));
    let uv = pos.xy / dst;
    let sample_v = select(uv.y, 1.0 - uv.y, params.outline_info.y > 0.5);
    let center_coord = vec2<i32>(
        clamp(i32(uv.x * f32(dims.x)), 0, dims.x - 1),
        clamp(i32(sample_v * f32(dims.y)), 0, dims.y - 1),
    );
    let center = sample_mask(center_coord, dims);
    if (center.r > 0.5) {
        discard;
    }

    let radius = clamp(i32(round(params.outline_info.x)), 1, 4);
    let max_dist = max(1.0, params.outline_info.x);
    var min_primary = 100.0;
    var min_child = 100.0;

    for (var dy = -radius; dy <= radius; dy = dy + 1) {
        for (var dx = -radius; dx <= radius; dx = dx + 1) {
            if (dx == 0 && dy == 0) {
                continue;
            }
            let d = length(vec2<f32>(f32(dx), f32(dy)));
            if (d > max_dist + 0.5) {
                continue;
            }
            let m = sample_mask(center_coord + vec2<i32>(dx, dy), dims);
            if (m.r > 0.5) {
                min_primary = min(min_primary, d);
            } else if (m.g > 0.5) {
                min_child = min(min_child, d);
            }
        }
    }

    if (min_primary <= max_dist + 0.5) {
        let aa = clamp(max_dist + 0.5 - min_primary, 0.0, 1.0);
        return vec4<f32>(params.primary_color.rgb, params.primary_color.a * aa);
    }
    if (center.g <= 0.5 && min_child <= max_dist + 0.5) {
        let aa = clamp(max_dist + 0.5 - min_child, 0.0, 1.0);
        return vec4<f32>(params.child_color.rgb, params.child_color.a * aa);
    }
    discard;
}
"#;

/// A depth buffer drawn into another of its size (`CopyDepth`): each destination sample takes the
/// source's sample of its index (equal sample counts) or its only or first one.
pub(super) struct DepthBlit {
    #[cfg(target_os = "linux")]
    pub(super) native: Option<plugins_vulkan::DepthStencilResolve>,
    #[cfg(target_os = "linux")]
    pub(super) native_after: Option<plugins_vulkan::DepthStencilResolve>,
    pub(super) resolve_sample: u32,
    pub(super) group: Option<wgpu::BindGroup>,
    pub(super) source: wgpu::TextureView,
    /// The source's sample count (1: not multisampled).
    pub(super) source_samples: u32,
    pub(super) destination: wgpu::TextureView,
    /// The destination depth buffer's format.
    pub(super) format: wgpu::TextureFormat,
    pub(super) samples: u32,
    /// The rows are read mirrored: exactly one end is stored as the screen, whose rows a
    /// top-down device stores the other way, so the depth lands in the other end's row order
    /// (unlike `CopyTexture`, which copies the rows as stored and only counts a region's rows
    /// from the screen's top).
    pub(super) flip: bool,
}

/// Copies a float texture's values into an integer texture of its size as their bits, texel for
/// texel (`SCALAR`: `u32` or `i32`).
/// Copies 8-bit normalized texels into a texture of their level's size in another channel count
/// ([`ChannelCopy`]).
pub(super) const CHANNEL_COPY_WGSL: &str = r#"
@group(0) @binding(0) var source: texture_2d<f32>;

@vertex
fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4<f32> {
    let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
    return vec4<f32>(uv * 2.0 - 1.0, 0.0, 1.0);
}

@fragment
fn fs(@builtin(position) p: vec4<f32>) -> @location(0) vec4<f32> {
    let texel = textureLoad(source, vec2<i32>(p.xy), 0);
    return texel;
}
"#;

pub(super) const PACKED_BITS_COPY_WGSL: &str = r#"
@group(0) @binding(0) var source: texture_2d<f32>;

@vertex
fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4<f32> {
    let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
    return vec4<f32>(uv * 2.0 - 1.0, 0.0, 1.0);
}

fn q(v: f32, max_val: f32) -> u32 {
    return u32(floor(clamp(v, 0.0, 1.0) * max_val + 0.5));
}

@fragment
fn fs(@builtin(position) p: vec4<f32>) -> @location(0) vec4<f32> {
    let t = textureLoad(source, vec2<i32>(p.xy), 0);
    let word: u32 = SRC_PACK_EXPR;
    return DST_UNPACK_EXPR;
}
"#;

// Resampling uses the same frame uniform buffer as draws. The screen field holds the
// visible region's offset in the presentation rectangle and its reciprocal extent.
pub(super) const FRAMEBUFFER_RESIZE_WGSL: &str = r#"
struct DisplayUniform {
    model: mat4x4<f32>,
    view: mat4x4<f32>,
    projection: mat4x4<f32>,
    color: vec4<f32>,
    viewport: vec4<f32>,
}
@group(0) @binding(1) var source_sampler: sampler;
@group(1) @binding(0) var<uniform> display: DisplayUniform;

fn resample_display(pixel: vec2<f32>) -> vec4<f32> {
    let uv = (pixel + display.viewport.xy) * display.viewport.zw;
    return textureSampleLevel(source, source_sampler, uv, 0.0);
}
"#;

// The OpenGL Core framebuffer copy expands its normalized colors and truncates them when the
// destination is half precision (Unity 6000.0.71f1, tests/projects/textureformats screenColor).
pub(super) const FRAMEBUFFER_UNORM_COPY_WGSL: &str = r#"
fn expand_byte(byte: u32) -> f32 {
    if (byte == 0u) {
        return 0.0;
    }
    // Round the integer quotient to a 24-bit significand. GPU reciprocals introduce an extra
    // rounding step for some of the bytes.
    let shift = countLeadingZeros(byte);
    let significand = ((byte << shift) + 127u) / 255u;
    let exponent = 150u - shift;
    return bitcast<f32>((exponent << 23u) + significand - (1u << 23u));
}

fn truncate_half(value: f32) -> f32 {
    let bits = pack2x16float(vec2<f32>(value, 0.0));
    let nearest = unpack2x16float(bits).x;
    return select(nearest, unpack2x16float(bits - 1u).x, nearest > value);
}
"#;

/// The visible part of an image placed at a display coordinate, on one axis.
pub(super) fn shifted_copy_axis(
    origin: i32,
    source: u32,
    destination: u32,
) -> Option<(u32, u32, u32)> {
    let from = origin.saturating_neg().max(0) as u32;
    let to = origin.max(0) as u32;
    let size = source
        .saturating_sub(from)
        .min(destination.saturating_sub(to));
    (size > 0).then_some((from, to, size))
}

pub(super) fn draw_channel_copy(
    encoder: &mut wgpu::CommandEncoder,
    target: &wgpu::TextureView,
    pipeline: &wgpu::RenderPipeline,
    group: &wgpu::BindGroup,
    resize: Option<(&wgpu::BindGroup, u32)>,
) {
    let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
        label: Some("unbound channel copy"),
        color_attachments: &[Some(wgpu::RenderPassColorAttachment {
            view: target,
            depth_slice: None,
            resolve_target: None,
            ops: wgpu::Operations {
                load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                store: wgpu::StoreOp::Store,
            },
        })],
        depth_stencil_attachment: None,
        timestamp_writes: None,
        occlusion_query_set: None,
        multiview_mask: None,
    });
    pass.set_pipeline(pipeline);
    pass.set_bind_group(0, group, &[]);
    if let Some((group, offset)) = resize {
        pass.set_bind_group(1, group, &[offset]);
    }
    pass.draw(0..3, 0..1);
}

/// The mip level of a target's single-sample texture (texture, layer, level); 0 without one.
pub(super) fn level_of(texture: &Option<(wgpu::Texture, u32, u32)>) -> u32 {
    texture.as_ref().map_or(0, |(_, _, level)| *level)
}

/// A clear color as a packed color keeps it: rounded to its channels' bits where the device's
/// clears round (`DeviceConventions::packed_clears_round`), else as given (its packing then
/// truncates it as a draw's). On Vulkan only a texture's first level rounds so (the Vulkan
/// Editor's clear of mip level 1 and a further color's clear at level 0 differ, Unity
/// 6000.0.71f1, tests/projects/samplerstates `Packed.*.mip.clear`, `Packed.*.mrt.clear`); where
/// the device's writes round too (Metal) a clear rounds at every level, to the nearest level's
/// byte (`resources::packed_clear`; `metal.jsonl` `Packed.*.mip.clear`: 0.7 clears mip 1 of a
/// 4-4-4-4 target to 11/15).
pub(super) fn packed_clear(
    conventions: DeviceConventions,
    packed: u8,
    level: u32,
    color: [f32; 4],
) -> [f32; 4] {
    // Where writes round (Metal) every level's clear rounds; on Vulkan only the first level's.
    if !conventions.packed_clears_round || (level != 0 && !conventions.packed_writes_round) {
        return color;
    }
    match resources::packed_bits(packed) {
        Some(bits) => resources::packed_clear(color, bits, conventions.packed_writes_round),
        None => color,
    }
}

/// A packed target's texels (`CopyKind::Packed565`): each 8-bit channel keeps its top `BITS` bits,
/// repeated below them to fill the byte, or (`ROUNDS`, `DeviceConventions::packed_writes_round`)
/// rounds to the nearest of its `BITS` bits' levels, kept as the nearest 8-bit value
/// (`resources::level_byte`); 0 bits: no channel, read as 1.
pub(super) const PACKED_TEXELS_WGSL: &str = r#"
@group(0) @binding(0) var source: texture_2d<f32>;

@vertex
fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4<f32> {
    let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
    return vec4<f32>(uv * 2.0 - 1.0, 0.0, 1.0);
}

fn keep(value: f32, bits: u32) -> f32 {
    if (bits == 0u) {
        return 1.0;
    }
    if (ROUNDS) {
        let levels = f32((1u << bits) - 1u);
        let level = floor(clamp(value, 0.0, 1.0) * levels + 0.5);
        return floor(level * 255.0 / levels + 0.5) / 255.0;
    }
    let byte = u32(round(clamp(value, 0.0, 1.0) * 255.0));
    var widened = (byte >> (8u - bits)) << (8u - bits);
    var filled = bits;
    loop {
        if (filled >= 8u) {
            break;
        }
        widened = widened | (widened >> filled);
        filled = filled * 2u;
    }
    return f32(widened & 255u) / 255.0;
}

@fragment
fn fs(@builtin(position) p: vec4<f32>) -> @location(0) vec4<f32> {
    let texel = textureLoad(source, vec2<i32>(p.xy), 0);
    let bits = BITS;
    return vec4<f32>(keep(texel.r, bits.x), keep(texel.g, bits.y), keep(texel.b, bits.z), keep(texel.w, bits.w));
}
"#;

pub(super) const BITS_COPY_WGSL: &str = r#"
@group(0) @binding(0) var source: texture_2d<f32>;

@vertex
fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4<f32> {
    let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
    return vec4<f32>(uv * 2.0 - 1.0, 0.0, 1.0);
}

@fragment
fn fs(@builtin(position) p: vec4<f32>) -> @location(0) vec4<SCALAR> {
    return bitcast<vec4<SCALAR>>(textureLoad(source, vec2<i32>(p.xy), 0));
}
"#;

// The depth shaders read depth through a float texture binding (an unfilterable-float view of a
// depth texture, its depth in x): every backend can load from it, OpenGL's GLSL included.

/// Copies a depth buffer into a float color texture of its size, texel for texel.
pub(super) const DEPTH_COPY_WGSL: &str = r#"
@group(0) @binding(0) var depth: texture_2d<f32>;

@vertex
fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4<f32> {
    let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
    return vec4<f32>(uv * 2.0 - 1.0, 0.0, 1.0);
}

@fragment
fn fs(@builtin(position) p: vec4<f32>) -> @location(0) vec4<f32> {
    // The depth in red, green and blue: a one-channel copy keeps red alone.
    return vec4<f32>(textureLoad(depth, vec2<i32>(p.xy), 0).xxx, 1.0);
}
"#;

/// `CopyDepth` from one sample: the source's only (or first) one into every destination sample.
pub(super) const DEPTH_BLIT_WGSL: &str = r#"
@group(0) @binding(0) var depth: texture_2d<f32>;

@vertex
fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4<f32> {
    let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
    return vec4<f32>(uv * 2.0 - 1.0, 0.0, 1.0);
}

@fragment
fn fs(@builtin(position) p: vec4<f32>) -> @builtin(frag_depth) f32 {
    return textureLoad(depth, vec2<i32>(p.xy), 0).x;
}
"#;

/// `CopyDepth` between equal sample counts: each sample from the source's of its index.
pub(super) const DEPTH_BLIT_PER_SAMPLE_WGSL: &str = r#"
@group(0) @binding(0) var depth: texture_multisampled_2d<f32>;

@vertex
fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4<f32> {
    let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
    return vec4<f32>(uv * 2.0 - 1.0, 0.0, 1.0);
}

@fragment
fn fs(@builtin(position) p: vec4<f32>, @builtin(sample_index) s: u32) -> @builtin(frag_depth) f32 {
    return textureLoad(depth, vec2<i32>(p.xy), i32(s)).x;
}
"#;

impl UnityRenderer {
    /// Marks texture `handle`'s float depth copy stale after its hardware depth buffer is written
    /// or cleared so the next float reader updates `depth_copy` lazily right before sampling.
    pub(super) fn mark_depth_dirty(&mut self, handle: u64) {
        if let Some(t) = self.resources.textures.get_mut(&handle) {
            t.depth_copy_dirty = true;
        }
    }

    /// Marks the currently bound depth attachment's depth copy stale (when a non-screen render
    /// texture owns the current target's depth buffer).
    pub(super) fn mark_current_depth_dirty(&mut self) {
        let (color, depth) = self.targets.target_handles;
        if let Some(handle) = depth_owner(color, depth) {
            self.mark_depth_dirty(handle);
        }
    }

    /// Emits an `Op::DepthCopy` for `handle` if its hardware depth buffer has changed since the
    /// last copy into `depth_copy`, then marks it clean.
    pub(super) fn flush_depth_copy_if_dirty(&mut self, handle: u64, passes: &mut Vec<Op>) {
        if self
            .resources
            .textures
            .get(&handle)
            .is_some_and(|t| t.depth_copy_dirty)
            && let Some(copy) = self.depth_copy_op(handle)
        {
            passes.push(Op::DepthCopy(copy));
            if let Some(t) = self.resources.textures.get_mut(&handle) {
                t.depth_copy_dirty = false;
            }
        }
    }

    /// The copy of a render target's depth into its filterable color copy.
    pub(super) fn depth_copy_op(&self, handle: u64) -> Option<DepthCopy> {
        let t = self.resources.textures.get(&handle)?;
        let target = t.depth_copy.clone()?;
        let (depth, multisampled) = match (&t.depth_sample, &t.depth_msaa) {
            (Some(depth), _) => (depth, false),
            (None, Some(depth)) => (depth, true),
            _ => return None,
        };
        let normalized = matches!(
            target.texture().format(),
            wgpu::TextureFormat::R16Unorm | wgpu::TextureFormat::Rgba16Unorm
        );
        let kind = match (multisampled, normalized) {
            (false, false) => CopyKind::Depth,
            (true, false) => CopyKind::DepthMultisampled,
            (false, true) => CopyKind::Depth16,
            (true, true) => CopyKind::Depth16Multisampled,
        };
        Some(DepthCopy {
            depth: depth.clone(),
            target,
            kind,
        })
    }

    /// Ensures a depth-only render texture (`format == 5`) has its filterable color copy when a
    /// draw or dispatch samples it outside a depth/comparison slot: created lazily (one channel,
    /// or four where the device's depth samples fill the color channels) and brought up to date
    /// before that read. Shadow maps sampled only through depth/comparison slots never allocate or
    /// copy this texture.
    /// Returns whether it made or upgraded the copy now (a draw brings it up to date before itself
    /// through `depth_reads`; a dispatch through `dispatch_fills`).
    pub(super) fn fill_depth_copy(&mut self, handle: u64) -> bool {
        let Some(t) = self.resources.textures.get(&handle) else {
            return false;
        };
        if t.format != 5 || t.layers != 1 || t.depth_sample.is_none() {
            return false;
        }
        let filled = resources::depth_copy_fills_color();
        if let Some(copy) = &t.depth_copy
            && (!filled || resources::filled_depth_copy(copy.texture().format()))
        {
            let dirty = t.depth_copy_dirty;
            self.batch
                .depth_reads
                .entry(handle)
                .and_modify(|needed| *needed |= dirty)
                .or_insert(dirty);
            return false;
        }
        let Some(depth_format) = t.depth_format() else {
            return false;
        };
        let view =
            resources::depth_copy_view(&self.gpu.device, t.width, t.height, depth_format, filled);
        self.resources.generation += 1;
        let generation = self.resources.generation;
        let current = {
            let (color, depth) = self.targets.target_handles;
            depth_owner(color, depth) == Some(handle)
        };
        let t = self.resources.textures.get_mut(&handle).unwrap();
        t.depth_copy = Some(view);
        t.depth_copy_dirty = true;
        t.generation = generation;
        t.bind_groups = [None, None];
        self.evict_texture_groups(handle);
        if current && self.targets.depth_target.is_none() {
            self.targets.depth_target = Some(handle);
        }
        self.batch.depth_reads.insert(handle, true);
        true
    }

    /// A render target's depth element for a float slot: its depth copy, made the first time
    /// (then brought up to date before the draw that samples it), and kept up to date after the
    /// passes that draw into it. None (with an error) for a texture without a depth buffer.
    pub(super) fn depth_element_view(&mut self, handle: u64) -> Option<wgpu::TextureView> {
        let Some(t) = self.resources.textures.get(&handle) else {
            self.warn_once(WarnKey::One(WarnKind::DepthElementMissing, handle), || {
                format!("a draw samples the depth of texture {handle}, which does not exist; the slot reads its default")
            });
            return None;
        };
        if t.depth_sample.is_none() && t.depth_msaa.is_none() {
            self.warn_once(WarnKey::One(WarnKind::DepthElementNone, handle), || {
                format!("a draw samples the depth of texture {handle}, which has no depth buffer; the slot reads its default")
            });
            return None;
        }
        if t.layers > 1 || t.volume {
            self.warn_once(WarnKey::One(WarnKind::DepthElementLayers, handle), || {
                format!("a draw samples the depth of layered render texture {handle}, which is not supported; the slot reads its default")
            });
            return None;
        }
        let current = {
            let (color, depth) = self.targets.target_handles;
            depth_owner(color, depth) == Some(handle)
        };
        if let Some(view) = &t.depth_copy {
            let view = view.clone();
            let needed = t.depth_copy_dirty;
            self.batch
                .depth_reads
                .entry(handle)
                .and_modify(|flag| *flag |= needed)
                .or_insert(needed);
            return Some(view);
        }
        let (width, height) = (t.width, t.height);
        let depth_format = t.depth_format()?;
        // Sampled through a float slot: four channels where the device's depth samples fill them.
        let view = resources::depth_copy_view(
            &self.gpu.device,
            width,
            height,
            depth_format,
            resources::depth_copy_fills_color(),
        );
        self.resources.generation += 1;
        let generation = self.resources.generation;
        let t = self.resources.textures.get_mut(&handle).unwrap();
        t.depth_copy = Some(view.clone());
        t.depth_copy_dirty = true;
        t.generation = generation;
        t.bind_groups = [None, None];
        self.evict_texture_groups(handle);
        if current && self.targets.depth_target.is_none() {
            self.targets.depth_target = Some(handle);
        }
        self.batch.depth_reads.insert(handle, true);
        Some(view)
    }

    /// Cached stencil-aspect view (`TextureAspect::StencilOnly`) of a depth-stencil render target
    /// (`RenderTextureSubElement.Stencil`), created lazily and reused until texture generation
    /// changes.
    pub(super) fn stencil_element_view(&mut self, handle: u64) -> Option<wgpu::TextureView> {
        let t = self.resources.textures.get(&handle)?;
        let generation = t.generation;
        if let Some((cached_gen, view)) = self.shaders.stencil_views.get(&handle)
            && *cached_gen == generation
        {
            return Some(view.clone());
        }
        let depth_tex = t.depth_texture.as_ref()?;
        if !matches!(
            depth_tex.format(),
            wgpu::TextureFormat::Depth24PlusStencil8 | wgpu::TextureFormat::Depth32FloatStencil8
        ) || !depth_tex
            .usage()
            .contains(wgpu::TextureUsages::TEXTURE_BINDING)
        {
            return None;
        }
        let view = if t.samples > 1 {
            if !t.bind_ms || t.layers != 1 || t.volume {
                return None;
            }
            depth_tex.create_view(&wgpu::TextureViewDescriptor {
                aspect: wgpu::TextureAspect::StencilOnly,
                dimension: Some(wgpu::TextureViewDimension::D2),
                mip_level_count: Some(1),
                array_layer_count: Some(1),
                ..Default::default()
            })
        } else {
            let dim = if t.cube {
                Some(wgpu::TextureViewDimension::Cube)
            } else if t.cube_array {
                Some(wgpu::TextureViewDimension::CubeArray)
            } else {
                None
            };
            depth_tex.create_view(&wgpu::TextureViewDescriptor {
                aspect: wgpu::TextureAspect::StencilOnly,
                dimension: dim,
                ..Default::default()
            })
        };
        self.shaders
            .stencil_views
            .insert(handle, (generation, view.clone()));
        Some(view)
    }

    /// The texture a [`ChannelCopy`] draws its source level into, kept for later copies of that
    /// format and size (the copies of one submission follow each other on the GPU, so they can
    /// share it; a camera seeded from the screen copies it every frame).
    pub(super) fn repack_texture(
        &mut self,
        format: wgpu::TextureFormat,
        native_packed: wgpu::MetalPackedFormat,
        size: wgpu::Extent3d,
        sampled: bool,
    ) -> RepackTexture {
        if let Some((entry, last_frame)) =
            self.targets.repack_textures.iter_mut().find(|(entry, _)| {
                entry.texture.format() == format
                    && entry.native_packed == native_packed
                    && entry.texture.size() == size
                    && entry.alternate.is_some() == sampled
            })
        {
            *last_frame = self.frame.frame_number;
            return entry.clone();
        }
        let alternate = (sampled && native_packed == wgpu::MetalPackedFormat::None).then(|| {
            if format.is_srgb() {
                format.remove_srgb_suffix()
            } else {
                format.add_srgb_suffix()
            }
        });
        let alternate = if self.gpu.view_formats_supported {
            alternate
        } else {
            None
        };
        let desc = wgpu::TextureDescriptor {
            label: Some("unbound channel copy"),
            size,
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format,
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT
                | wgpu::TextureUsages::COPY_SRC
                | if sampled {
                    wgpu::TextureUsages::TEXTURE_BINDING
                } else {
                    wgpu::TextureUsages::empty()
                },
            view_formats: alternate.as_slice(),
        };
        let texture = if native_packed != wgpu::MetalPackedFormat::None {
            self.gpu
                .device
                .create_texture_metal_packed(&desc, native_packed)
                .unwrap_or_else(|| self.gpu.device.create_texture(&desc))
        } else {
            self.gpu.device.create_texture(&desc)
        };
        // A few shapes at a time (a resized screen leaves its old size behind).
        if self.targets.repack_textures.len() >= REPACK_TEXTURES_KEPT {
            self.targets.repack_textures.remove(0);
        }
        let entry = RepackTexture {
            target: texture.create_view(&Default::default()),
            alternate: alternate.map(|format| {
                texture.create_view(&wgpu::TextureViewDescriptor {
                    format: Some(format),
                    ..Default::default()
                })
            }),
            texture,
            native_packed,
        };
        self.targets
            .repack_textures
            .push((entry.clone(), self.frame.frame_number));
        entry
    }

    pub(super) fn framebuffer_copy_resources(
        &mut self,
        source: &wgpu::TextureView,
        format: wgpu::TextureFormat,
        native_packed: wgpu::MetalPackedFormat,
        transfer: FramebufferTransfer,
    ) -> (wgpu::RenderPipeline, wgpu::BindGroup) {
        let resize = transfer == FramebufferTransfer::ResizeToDisplay;
        let layout = if resize {
            self.shaders.pipelines.texture_layout.clone()
        } else {
            self.shaders
                .framebuffer_resolve_layout
                .get_or_insert_with(|| Self::texture_copy_layout(&self.gpu.device, false))
                .clone()
        };
        let pipeline = self
            .shaders
            .framebuffer_resolve_pipelines
            .entry((format, native_packed, transfer))
            .or_insert_with(|| {
                let shader = Self::framebuffer_transfer_shader_source(transfer, format);
                let layouts = [Some(&layout), Some(&self.shaders.pipelines.draw_layout)];
                let count = if resize { 2 } else { 1 };
                Self::texture_copy_pipeline(
                    &self.gpu.device,
                    shader,
                    format,
                    native_packed,
                    &layouts[..count],
                    self.gpu.pipeline_cache.as_deref(),
                )
            })
            .clone();
        if let Some((_, _, group, last_frame)) = self
            .shaders
            .framebuffer_resolve_groups
            .iter_mut()
            .find(|(view, filtered, _, _)| view == source && *filtered == resize)
        {
            *last_frame = self.frame.frame_number;
            return (pipeline, group.clone());
        }
        let group = if resize {
            let sampler = self.sampler(SamplerKey::LINEAR_CLAMP);
            self.gpu
                .device
                .create_bind_group(&wgpu::BindGroupDescriptor {
                    label: Some("unbound display resize"),
                    layout: &layout,
                    entries: &[
                        wgpu::BindGroupEntry {
                            binding: 0,
                            resource: wgpu::BindingResource::TextureView(source),
                        },
                        wgpu::BindGroupEntry {
                            binding: 1,
                            resource: wgpu::BindingResource::Sampler(&sampler),
                        },
                    ],
                })
        } else {
            Self::channel_copy_group(&self.gpu.device, &layout, source)
        };
        if self.shaders.framebuffer_resolve_groups.len() >= REPACK_TEXTURES_KEPT {
            self.shaders.framebuffer_resolve_groups.remove(0);
        }
        self.shaders.framebuffer_resolve_groups.push((
            source.clone(),
            resize,
            group.clone(),
            self.frame.frame_number,
        ));
        (pipeline, group)
    }

    pub(super) fn framebuffer_transfer_shader_source(
        transfer: FramebufferTransfer,
        format: wgpu::TextureFormat,
    ) -> String {
        match transfer {
            FramebufferTransfer::LinearToDisplay => CHANNEL_COPY_WGSL.into(),
            FramebufferTransfer::ResizeToDisplay => {
                CHANNEL_COPY_WGSL.replace(
                    "textureLoad(source, vec2<i32>(p.xy), 0)",
                    "resample_display(p.xy)",
                ) + FRAMEBUFFER_RESIZE_WGSL
            }
            FramebufferTransfer::SrgbToTexture => {
                CHANNEL_COPY_WGSL.replace("return texel;", "return vec4<f32>(texel.rgb, 1.0);")
            }
            FramebufferTransfer::UnormToTexture => {
                let output = match format {
                    wgpu::TextureFormat::R16Float
                    | wgpu::TextureFormat::Rg16Float
                    | wgpu::TextureFormat::Rgba16Float => {
                        "vec3<f32>(truncate_half(rgb.r), truncate_half(rgb.g), truncate_half(rgb.b))"
                    }
                    _ => "rgb",
                };
                CHANNEL_COPY_WGSL.replace(
                    "return texel;",
                    &format!(
                        "let bytes = vec3<u32>(round(clamp(texel.rgb, vec3<f32>(0.0), vec3<f32>(1.0)) * 255.0));
                                      let rgb = vec3<f32>(expand_byte(bytes.r), expand_byte(bytes.g), expand_byte(bytes.b));
                                      return vec4<f32>({output}, 1.0);"
                    ),
                ) + FRAMEBUFFER_UNORM_COPY_WGSL
            }
        }
    }

    pub(super) fn depth_copy_shader_source(
        kind: CopyKind,
        samples: u32,
        conventions: DeviceConventions,
    ) -> String {
        match kind {
            CopyKind::Depth | CopyKind::Depth16 => DEPTH_COPY_WGSL.to_string(),
            CopyKind::DepthMultisampled | CopyKind::Depth16Multisampled => DEPTH_COPY_WGSL
                .replace("texture_2d<f32>", "texture_multisampled_2d<f32>")
                .replace(
                    "vec2<i32>(p.xy), 0)",
                    &format!(
                        "vec2<i32>(p.xy), {})",
                        conventions.depth_resolve_sample(samples)
                    ),
                ),
            CopyKind::UintBits => BITS_COPY_WGSL.replace("SCALAR", "u32"),
            CopyKind::SintBits => BITS_COPY_WGSL.replace("SCALAR", "i32"),
            CopyKind::ToR8
            | CopyKind::ToRgba8
            | CopyKind::ToBgra8
            | CopyKind::ToMetalB5g6r5
            | CopyKind::ToMetalA1bgr5
            | CopyKind::ToMetalAbgr4 => CHANNEL_COPY_WGSL.into(),
            CopyKind::AlphaToR8 => CHANNEL_COPY_WGSL
                .replace("return texel;", "return vec4<f32>(texel.a, 0.0, 0.0, 1.0);"),
            CopyKind::AlphaToRgba8 => CHANNEL_COPY_WGSL
                .replace("return texel;", "return vec4<f32>(0.0, 0.0, 0.0, texel.a);"),
            CopyKind::Rg8ToRgba8Srgb => {
                CHANNEL_COPY_WGSL.replace("return texel;", "return vec4<f32>(texel.rg, 0.0, 1.0);")
            }
            CopyKind::Rgba8SrgbToRg8 => CHANNEL_COPY_WGSL.into(),
            CopyKind::SwapRedBlue => {
                CHANNEL_COPY_WGSL.replace("return texel;", "return texel.bgra;")
            }
            CopyKind::Packed565 | CopyKind::Packed5551 | CopyKind::Packed4444 => {
                let bits = match kind {
                    CopyKind::Packed565 => resources::PACKED_565_BITS,
                    CopyKind::Packed5551 => resources::PACKED_5551_BITS,
                    _ => resources::PACKED_4444_BITS,
                };
                PACKED_TEXELS_WGSL
                    .replace(
                        "BITS",
                        &format!(
                            "vec4<u32>({}u, {}u, {}u, {}u)",
                            bits[0], bits[1], bits[2], bits[3]
                        ),
                    )
                    .replace(
                        "ROUNDS",
                        if conventions.packed_writes_round {
                            "true"
                        } else {
                            "false"
                        },
                    )
            }
        }
    }

    pub(super) fn depth_blit_shader_source(
        multisampled: bool,
        per_sample: bool,
        resolve_sample: u32,
        flip: bool,
    ) -> String {
        let source = if per_sample {
            DEPTH_BLIT_PER_SAMPLE_WGSL.to_string()
        } else if multisampled {
            DEPTH_BLIT_WGSL
                .replace("texture_2d<f32>", "texture_multisampled_2d<f32>")
                .replace(
                    "vec2<i32>(p.xy), 0)",
                    &format!("vec2<i32>(p.xy), {resolve_sample})"),
                )
        } else {
            DEPTH_BLIT_WGSL.to_string()
        };
        match flip {
            true => source.replace(
                "vec2<i32>(p.xy)",
                "vec2<i32>(i32(p.x), i32(textureDimensions(depth).y) - 1 - i32(p.y))",
            ),
            false => source,
        }
    }

    pub(super) fn channel_copy_group(
        device: &wgpu::Device,
        layout: &wgpu::BindGroupLayout,
        source: &wgpu::TextureView,
    ) -> wgpu::BindGroup {
        device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("unbound channel copy"),
            layout,
            entries: &[wgpu::BindGroupEntry {
                binding: 0,
                resource: wgpu::BindingResource::TextureView(source),
            }],
        })
    }

    /// The pipeline that writes a depth buffer's depth into a float color texture (of four
    /// channels when `filled`: [`resources::filled_depth_copy`]).
    pub(super) fn depth_copy_pipeline(
        &mut self,
        kind: CopyKind,
        samples: u32,
        filled: bool,
    ) -> (wgpu::RenderPipeline, wgpu::BindGroupLayout) {
        let index = (kind.index() * COPY_SAMPLE_CLASSES
            + samples.max(1).min(8).trailing_zeros() as usize)
            * 2
            + filled as usize;
        if let Some(p) = &self.shaders.depth_copy_pipelines[index] {
            return p.clone();
        }
        let device = &self.gpu.device;
        let source = Self::depth_copy_shader_source(kind, samples, self.gpu.conventions);
        let target_format = match kind {
            CopyKind::Depth | CopyKind::DepthMultisampled => {
                resources::float_depth_copy_format(device, filled)
            }
            CopyKind::Depth16 | CopyKind::Depth16Multisampled => {
                resources::normalized_depth_copy_format(filled).0
            }
            CopyKind::UintBits => wgpu::TextureFormat::Rgba32Uint,
            CopyKind::SintBits => wgpu::TextureFormat::Rgba32Sint,
            CopyKind::ToR8 | CopyKind::AlphaToR8 => wgpu::TextureFormat::R8Unorm,
            CopyKind::Rgba8SrgbToRg8
            | CopyKind::ToMetalB5g6r5
            | CopyKind::ToMetalA1bgr5
            | CopyKind::ToMetalAbgr4 => wgpu::TextureFormat::Rg8Unorm,
            CopyKind::Rg8ToRgba8Srgb => wgpu::TextureFormat::Rgba8UnormSrgb,
            CopyKind::ToRgba8
            | CopyKind::AlphaToRgba8
            | CopyKind::SwapRedBlue
            | CopyKind::Packed565
            | CopyKind::Packed5551
            | CopyKind::Packed4444 => wgpu::TextureFormat::Rgba8Unorm,
            CopyKind::ToBgra8 => wgpu::TextureFormat::Bgra8Unorm,
        };
        let multisampled = matches!(
            kind,
            CopyKind::DepthMultisampled | CopyKind::Depth16Multisampled
        );
        let layout = Self::texture_copy_layout(device, multisampled);
        let pipeline = Self::texture_copy_pipeline(
            device,
            source,
            target_format,
            kind.native_packed(),
            &[Some(&layout)],
            self.gpu.pipeline_cache.as_deref(),
        );
        let result = (pipeline, layout);
        self.shaders.depth_copy_pipelines[index] = Some(result.clone());
        result
    }

    /// Builds the WGSL source that copies raw 16-bit packed Metal words between two differing
    /// 16-bit packed formats (`owned::PACKED_*`).
    pub(super) fn packed_bits_shader_source(source_packed: u8, destination_packed: u8) -> String {
        let pack = match source_packed {
            owned::PACKED_565 => "(q(t.r, 31.0) << 11u) | (q(t.g, 63.0) << 5u) | q(t.b, 31.0)",
            owned::PACKED_5551 => {
                "(q(t.r, 31.0) << 11u) | (q(t.g, 31.0) << 6u) | (q(t.b, 31.0) << 1u) | q(t.a, 1.0)"
            }
            _ => {
                "(q(t.r, 15.0) << 12u) | (q(t.g, 15.0) << 8u) | (q(t.b, 15.0) << 4u) | q(t.a, 15.0)"
            }
        };
        let unpack = match destination_packed {
            owned::PACKED_565 => {
                "vec4<f32>(f32((word >> 11u) & 31u) / 31.0, f32((word >> 5u) & 63u) / 63.0, f32(word & 31u) / 31.0, 1.0)"
            }
            owned::PACKED_5551 => {
                "vec4<f32>(f32((word >> 11u) & 31u) / 31.0, f32((word >> 6u) & 31u) / 31.0, f32((word >> 1u) & 31u) / 31.0, f32(word & 1u))"
            }
            _ => {
                "vec4<f32>(f32((word >> 12u) & 15u) / 15.0, f32((word >> 8u) & 15u) / 15.0, f32((word >> 4u) & 15u) / 15.0, f32(word & 15u) / 15.0)"
            }
        };
        PACKED_BITS_COPY_WGSL
            .replace("SRC_PACK_EXPR", pack)
            .replace("DST_UNPACK_EXPR", unpack)
    }

    /// The pipeline (and layout) that copies raw 16-bit packed words between differing 16-bit
    /// packed formats (`owned::PACKED_*`) on Metal without converting colors.
    pub(super) fn packed_bits_pipeline(
        &mut self,
        source_packed: u8,
        destination_packed: u8,
        target_format: wgpu::TextureFormat,
        native_packed: wgpu::MetalPackedFormat,
    ) -> (wgpu::RenderPipeline, wgpu::BindGroupLayout) {
        let key = (
            source_packed,
            destination_packed,
            target_format,
            native_packed,
        );
        if let Some(p) = self.shaders.packed_bits_pipelines.get(&key) {
            return p.clone();
        }
        let source = Self::packed_bits_shader_source(source_packed, destination_packed);
        let layout = Self::texture_copy_layout(&self.gpu.device, false);
        let pipeline = Self::texture_copy_pipeline(
            &self.gpu.device,
            source,
            target_format,
            native_packed,
            &[Some(&layout)],
            self.gpu.pipeline_cache.as_deref(),
        );
        let result = (pipeline, layout);
        self.shaders
            .packed_bits_pipelines
            .insert(key, result.clone());
        result
    }

    pub(super) fn texture_copy_layout(
        device: &wgpu::Device,
        multisampled: bool,
    ) -> wgpu::BindGroupLayout {
        device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("unbound texture copy"),
            entries: &[wgpu::BindGroupLayoutEntry {
                binding: 0,
                visibility: wgpu::ShaderStages::FRAGMENT,
                ty: wgpu::BindingType::Texture {
                    sample_type: wgpu::TextureSampleType::Float { filterable: false },
                    view_dimension: wgpu::TextureViewDimension::D2,
                    multisampled,
                },
                count: None,
            }],
        })
    }

    pub(super) fn texture_copy_pipeline(
        device: &wgpu::Device,
        source: String,
        target_format: wgpu::TextureFormat,
        native_packed: wgpu::MetalPackedFormat,
        layouts: &[Option<&wgpu::BindGroupLayout>],
        pipeline_cache: Option<&crate::vulkan_pipeline_cache::VulkanPipelineCache>,
    ) -> wgpu::RenderPipeline {
        let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("unbound texture copy"),
            source: wgpu::ShaderSource::Wgsl(source.into()),
        });
        let pipeline_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("unbound texture copy"),
            bind_group_layouts: layouts,
            immediate_size: 0,
        });
        let desc = wgpu::RenderPipelineDescriptor {
            label: Some("unbound texture copy"),
            layout: Some(&pipeline_layout),
            vertex: wgpu::VertexState {
                module: &module,
                entry_point: Some("vs"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            fragment: Some(wgpu::FragmentState {
                module: &module,
                entry_point: Some("fs"),
                compilation_options: Default::default(),
                targets: &[Some(wgpu::ColorTargetState {
                    format: target_format,
                    blend: None,
                    write_mask: wgpu::ColorWrites::ALL,
                })],
            }),
            primitive: wgpu::PrimitiveState::default(),
            depth_stencil: None,
            multisample: wgpu::MultisampleState::default(),
            multiview_mask: None,
            cache: pipeline_cache
                .map(crate::vulkan_pipeline_cache::VulkanPipelineCache::wgpu_cache_for_create),
        };
        if native_packed != wgpu::MetalPackedFormat::None {
            device
                .create_render_pipeline_metal_packed(&desc, &[native_packed])
                .unwrap_or_else(|| device.create_render_pipeline(&desc))
        } else {
            device.create_render_pipeline(&desc)
        }
    }

    /// A `CopyDepth`: the source's sampled depth and the destination's depth attachment (0: the
    /// screen's), of one size. None, with a message, when either has no depth or the sizes differ.
    pub(super) fn plan_depth_blit(&mut self, source: u64, destination: u64) -> Option<DepthBlit> {
        let end = |this: &mut Self, handle: u64| -> Option<(wgpu::TextureView, u32, (u32, u32))> {
            if handle == 0 {
                let s = this.ensure_screen(this.targets.screen_slot);
                return Some((s.depth_sample.clone(), 1, (s.width, s.height)));
            }
            let t = this.resources.textures.get(&handle)?;
            let view = t.depth_sample.clone().or_else(|| t.depth_msaa.clone())?;
            Some((view, t.samples.max(1), (t.width, t.height)))
        };
        let from = end(self, source);
        let to_view = if destination == 0 {
            Some((
                self.ensure_screen(self.targets.screen_slot).depth.clone(),
                DEPTH_FORMAT,
            ))
        } else {
            self.resources
                .textures
                .get(&destination)
                .and_then(|t| Some((t.depth.clone()?, t.depth_format()?)))
        };
        let to = end(self, destination);
        #[cfg(target_os = "linux")]
        let native_after = self
            .gpu
            .vulkan_plugins
            .as_mut()
            .and_then(|p| p.depth_resolve(destination, self.frame.frame_number + 1));
        // A depth copy between a top-down screen and a texture mirrors the rows (measured on
        // Metal and Vulkan: tests/projects/camerastack `metal/*` and `vulkan/*`
        // *.full.bH.def.persp).
        let flip = self.gpu.conventions.top_down(true)
            && self.stored_as_screen(source) != self.stored_as_screen(destination);
        match (from, to, to_view) {
            (
                Some((source, source_samples, size)),
                Some((_, samples, to_size)),
                Some((destination, format)),
            ) if size == to_size => Some(DepthBlit {
                #[cfg(target_os = "linux")]
                native: None,
                #[cfg(target_os = "linux")]
                native_after,
                resolve_sample: 0,
                group: None,
                source,
                source_samples,
                destination,
                format,
                samples,
                flip,
            }),
            _ => {
                self.warn_once(WarnKey::Two(WarnKind::CopyDepth, source, destination), || {
                    format!("CopyDepth from {source} to {destination}: both need a depth buffer of one size; skipped")
                });
                None
            }
        }
    }

    pub(super) fn native_depth_resolve(&mut self, handle: u64) -> Option<DepthBlit> {
        let publication = self.native_depth_publication(handle)?;
        // Vulkan already published both aspects at the preceding attachment-write boundary.
        // Resolving or sampling it again preserves later native edits (nativegfx forcedSelf).
        #[cfg(target_os = "linux")]
        if publication.native.is_some() {
            return None;
        }
        Some(publication)
    }

    pub(super) fn native_depth_publication(&mut self, handle: u64) -> Option<DepthBlit> {
        let gpu = self.resources.textures.get(&handle)?;
        let resolve = gpu.native_depth.as_ref()?;
        Some(DepthBlit {
            #[cfg(target_os = "linux")]
            native: self
                .gpu
                .vulkan_plugins
                .as_mut()
                .and_then(|p| p.depth_resolve(handle, self.frame.frame_number + 1)),
            #[cfg(target_os = "linux")]
            native_after: None,
            resolve_sample: self.gpu.conventions.depth_resolve_sample(gpu.samples),
            group: resolve.group.clone(),
            source: gpu.depth_msaa.clone()?,
            source_samples: gpu.samples,
            destination: resolve.view.clone(),
            samples: 1,
            format: resolve.view.texture().format(),
            flip: false,
        })
    }

    /// The pipeline that draws a depth buffer into another (`CopyDepth`).
    pub(super) fn depth_blit_pipeline(
        &mut self,
        multisampled: bool,
        samples: u32,
        per_sample: bool,
        format: wgpu::TextureFormat,
        resolve_sample: u32,
        flip: bool,
    ) -> (wgpu::RenderPipeline, wgpu::BindGroupLayout) {
        let key = (
            multisampled,
            samples,
            per_sample,
            format,
            resolve_sample,
            flip,
        );
        if let Some(p) = self.shaders.depth_blit_pipelines.get(&key) {
            return p.clone();
        }
        let source = Self::depth_blit_shader_source(multisampled, per_sample, resolve_sample, flip);
        let device = &self.gpu.device;
        let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("unbound depth blit"),
            source: wgpu::ShaderSource::Wgsl(source.into()),
        });
        let layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("unbound depth blit"),
            entries: &[wgpu::BindGroupLayoutEntry {
                binding: 0,
                visibility: wgpu::ShaderStages::FRAGMENT,
                ty: wgpu::BindingType::Texture {
                    sample_type: wgpu::TextureSampleType::Float { filterable: false },
                    view_dimension: wgpu::TextureViewDimension::D2,
                    multisampled,
                },
                count: None,
            }],
        });
        let pipeline_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("unbound depth blit"),
            bind_group_layouts: &[Some(&layout)],
            immediate_size: 0,
        });
        let pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("unbound depth blit"),
            layout: Some(&pipeline_layout),
            vertex: wgpu::VertexState {
                module: &module,
                entry_point: Some("vs"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            fragment: Some(wgpu::FragmentState {
                module: &module,
                entry_point: Some("fs"),
                compilation_options: Default::default(),
                targets: &[],
            }),
            primitive: wgpu::PrimitiveState::default(),
            depth_stencil: Some(wgpu::DepthStencilState {
                format,
                depth_write_enabled: Some(true),
                depth_compare: Some(wgpu::CompareFunction::Always),
                stencil: wgpu::StencilState::default(),
                bias: wgpu::DepthBiasState::default(),
            }),
            multisample: wgpu::MultisampleState {
                count: samples,
                ..Default::default()
            },
            multiview_mask: None,
            cache: self
                .gpu
                .pipeline_cache
                .as_deref()
                .map(crate::vulkan_pipeline_cache::VulkanPipelineCache::wgpu_cache_for_create),
        });
        self.shaders
            .depth_blit_pipelines
            .insert(key, (pipeline, layout));
        self.shaders.depth_blit_pipelines[&key].clone()
    }

    pub(super) fn plan_desaturate(
        &mut self,
        target: u64,
        saturation: f32,
        brightness: f32,
        tint: [f32; 4],
    ) -> Option<DesaturateOp> {
        let color_space = self.targets.color_space;
        let (src_texture, dst_view, dst_format, width, height) = if target == 0 {
            let s = self.ensure_screen(self.targets.screen_slot);
            let (view, fmt) = s.view(color_space);
            (s.texture.clone(), view.clone(), fmt, s.width, s.height)
        } else {
            let t = self.resources.textures.get(&target)?;
            if t.width == 0 || t.height == 0 {
                return None;
            }
            if t.samples > 1 {
                tracing::warn!(
                    target,
                    samples = t.samples,
                    "DesaturateTarget skipped: MSAA targets are not supported for in-place desaturation"
                );
                return None;
            }
            let required = wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC;
            if !t.texture.usage().contains(required) {
                tracing::warn!(
                    target,
                    usage = ?t.texture.usage(),
                    "DesaturateTarget skipped: target texture missing RENDER_ATTACHMENT | COPY_SRC usage"
                );
                return None;
            }
            let raw_fmt = t.texture.format();
            let (view, fmt) = if color_space == 1 {
                if let Some(sv) = &t.srgb_view {
                    (sv.clone(), raw_fmt.add_srgb_suffix())
                } else {
                    (t.view.clone(), raw_fmt)
                }
            } else {
                (t.view.clone(), raw_fmt)
            };
            (t.texture.clone(), view, fmt, t.width, t.height)
        };
        if width == 0 || height == 0 {
            return None;
        }
        let tex_fmt = src_texture.format();
        let reuse =
            self.shaders
                .desaturate_scratch
                .as_ref()
                .is_some_and(|(w, h, tf, vf, _, _, _)| {
                    *w == width && *h == height && *tf == tex_fmt && *vf == dst_format
                });
        if !reuse {
            let view_formats_arr = [dst_format];
            let view_formats: &[wgpu::TextureFormat] =
                if dst_format != tex_fmt && self.gpu.view_formats_supported {
                    &view_formats_arr
                } else {
                    &[]
                };
            let scratch = self.gpu.device.create_texture(&wgpu::TextureDescriptor {
                label: Some("unbound desaturate scratch"),
                size: wgpu::Extent3d {
                    width,
                    height,
                    depth_or_array_layers: 1,
                },
                mip_level_count: 1,
                sample_count: 1,
                dimension: wgpu::TextureDimension::D2,
                format: tex_fmt,
                usage: wgpu::TextureUsages::COPY_DST | wgpu::TextureUsages::TEXTURE_BINDING,
                view_formats,
            });
            let scratch_view = scratch.create_view(&wgpu::TextureViewDescriptor {
                format: Some(if view_formats.is_empty() {
                    tex_fmt
                } else {
                    dst_format
                }),
                ..Default::default()
            });
            self.shaders.desaturate_scratch_gen =
                self.shaders.desaturate_scratch_gen.wrapping_add(1).max(1);
            let scratch_id = self.shaders.desaturate_scratch_gen;
            self.shaders.desaturate_scratch = Some((
                width,
                height,
                tex_fmt,
                dst_format,
                scratch_id,
                scratch,
                scratch_view,
            ));
            self.shaders.desaturate_bind_group = None;
        }
        let (_, _, _, _, scratch_id, scratch_texture, scratch_view) =
            self.shaders.desaturate_scratch.as_ref()?;
        Some(DesaturateOp {
            src_texture,
            scratch_texture: scratch_texture.clone(),
            scratch_view: scratch_view.clone(),
            scratch_id: *scratch_id,
            dst_view,
            format: dst_format,
            size: wgpu::Extent3d {
                width,
                height,
                depth_or_array_layers: 1,
            },
            params: [
                saturation.clamp(0.0, 2.0),
                brightness.clamp(0.0, 4.0),
                0.0,
                0.0,
                tint[0],
                tint[1],
                tint[2],
                tint[3].clamp(0.0, 1.0),
            ],
        })
    }

    pub(super) fn ensure_desaturate_uniform(&mut self, min_slots: u32) -> (wgpu::Buffer, u32, u32) {
        let needed = min_slots.max(1);
        let align = self
            .gpu
            .device
            .limits()
            .min_uniform_buffer_offset_alignment
            .max(32);
        let stride = 32u32.div_ceil(align) * align;
        let recreate = self
            .shaders
            .desaturate_uniform
            .as_ref()
            .is_none_or(|(_, s, cap)| *s != stride || *cap < needed);
        if recreate {
            let cap = needed.next_power_of_two().max(16);
            let buf = self.gpu.device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("unbound desaturate params"),
                size: u64::from(stride) * u64::from(cap),
                usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
                mapped_at_creation: false,
            });
            self.shaders.desaturate_uniform = Some((buf, stride, cap));
            self.shaders.desaturate_bind_group = None;
        }
        let (buf, stride, cap) = self.shaders.desaturate_uniform.as_ref().unwrap();
        (buf.clone(), *stride, *cap)
    }

    pub(super) fn desaturate_pipeline(
        &mut self,
        format: wgpu::TextureFormat,
    ) -> (wgpu::RenderPipeline, wgpu::BindGroupLayout) {
        if let Some((p, l)) = self.shaders.desaturate_pipelines.get(&format) {
            return (p.clone(), l.clone());
        }
        let device = &self.gpu.device;
        let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("unbound desaturate"),
            source: wgpu::ShaderSource::Wgsl(DESATURATE_WGSL.into()),
        });
        let layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("unbound desaturate"),
            entries: &[
                wgpu::BindGroupLayoutEntry {
                    binding: 0,
                    visibility: wgpu::ShaderStages::FRAGMENT,
                    ty: wgpu::BindingType::Texture {
                        sample_type: wgpu::TextureSampleType::Float { filterable: false },
                        view_dimension: wgpu::TextureViewDimension::D2,
                        multisampled: false,
                    },
                    count: None,
                },
                wgpu::BindGroupLayoutEntry {
                    binding: 1,
                    visibility: wgpu::ShaderStages::FRAGMENT,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Uniform,
                        has_dynamic_offset: true,
                        min_binding_size: std::num::NonZeroU64::new(32),
                    },
                    count: None,
                },
            ],
        });
        let pipeline_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("unbound desaturate"),
            bind_group_layouts: &[Some(&layout)],
            immediate_size: 0,
        });
        let pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("unbound desaturate"),
            layout: Some(&pipeline_layout),
            vertex: wgpu::VertexState {
                module: &module,
                entry_point: Some("vs"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            fragment: Some(wgpu::FragmentState {
                module: &module,
                entry_point: Some("fs"),
                compilation_options: Default::default(),
                targets: &[Some(wgpu::ColorTargetState {
                    format,
                    blend: None,
                    write_mask: wgpu::ColorWrites::ALL,
                })],
            }),
            primitive: wgpu::PrimitiveState::default(),
            depth_stencil: None,
            multisample: wgpu::MultisampleState::default(),
            multiview_mask: None,
            cache: self
                .gpu
                .pipeline_cache
                .as_deref()
                .map(crate::vulkan_pipeline_cache::VulkanPipelineCache::wgpu_cache_for_create),
        });
        self.shaders
            .desaturate_pipelines
            .insert(format, (pipeline.clone(), layout.clone()));
        (pipeline, layout)
    }

    pub(super) fn desaturate_bind_group(
        &mut self,
        scratch_id: u64,
        scratch_view: &wgpu::TextureView,
        format: wgpu::TextureFormat,
        layout: &wgpu::BindGroupLayout,
        uniform: &wgpu::Buffer,
        uniform_cap: u32,
    ) -> wgpu::BindGroup {
        if let Some((sid, fmt, cap, bg)) = self.shaders.desaturate_bind_group.as_ref()
            && *sid == scratch_id
            && *fmt == format
            && *cap == uniform_cap
        {
            return bg.clone();
        }
        let bg = self
            .gpu
            .device
            .create_bind_group(&wgpu::BindGroupDescriptor {
                label: Some("unbound desaturate"),
                layout,
                entries: &[
                    wgpu::BindGroupEntry {
                        binding: 0,
                        resource: wgpu::BindingResource::TextureView(scratch_view),
                    },
                    wgpu::BindGroupEntry {
                        binding: 1,
                        resource: wgpu::BindingResource::Buffer(wgpu::BufferBinding {
                            buffer: uniform,
                            offset: 0,
                            size: std::num::NonZeroU64::new(32),
                        }),
                    },
                ],
            });
        let matches_current_scratch = self
            .shaders
            .desaturate_scratch
            .as_ref()
            .is_some_and(|(_, _, _, _, sid, _, _)| *sid == scratch_id);
        if matches_current_scratch {
            self.shaders.desaturate_bind_group =
                Some((scratch_id, format, uniform_cap, bg.clone()));
        }
        bg
    }

    pub(super) fn plan_selection_outline(
        &mut self,
        target: u64,
        mask: u64,
        primary_color: [f32; 4],
        child_color: [f32; 4],
        thickness: f32,
    ) -> Option<SelectionOutlineOp> {
        if mask == 0 {
            return None;
        }
        let color_space = self.targets.color_space;
        let (mask_view, mask_gen, mask_w, mask_h) = {
            let m = self.resources.textures.get(&mask)?;
            let mask_fmt = m.texture.format();
            if m.width == 0
                || m.height == 0
                || m.samples > 1
                || !m
                    .texture
                    .usage()
                    .contains(wgpu::TextureUsages::TEXTURE_BINDING)
                || mask_fmt.has_depth_aspect()
                || mask_fmt.has_stencil_aspect()
            {
                tracing::warn!(
                    mask,
                    samples = m.samples,
                    format = ?mask_fmt,
                    usage = ?m.texture.usage(),
                    "SelectionOutline skipped: mask must be a single-sample color texture with TEXTURE_BINDING"
                );
                return None;
            }
            (m.view.clone(), m.generation, m.width, m.height)
        };
        let (dst_view, resolve_view, target_texture, dst_format, dst_samples, dst_w, dst_h) =
            if target == 0 {
                let s = self.ensure_screen(self.targets.screen_slot);
                let (view, fmt) = s.view(color_space);
                (view.clone(), None, None, fmt, 1u32, s.width, s.height)
            } else {
                let t = self.resources.textures.get(&target)?;
                let raw_fmt = t.texture.format();
                if t.width == 0
                    || t.height == 0
                    || !t
                        .texture
                        .usage()
                        .contains(wgpu::TextureUsages::RENDER_ATTACHMENT)
                    || raw_fmt.has_depth_aspect()
                    || raw_fmt.has_stencil_aspect()
                {
                    tracing::warn!(
                        target,
                        format = ?raw_fmt,
                        usage = ?t.texture.usage(),
                        "SelectionOutline skipped: target must be a color texture with RENDER_ATTACHMENT"
                    );
                    return None;
                }
                let samples = t.samples.max(1);
                let (view, resolve, tex, fmt) = if samples > 1 {
                    let (lin_v, srgb_v) = t.msaa.as_ref()?;
                    if color_space == 1 {
                        if let (Some(sv), Some(rv)) = (srgb_v, &t.srgb_view) {
                            (
                                sv.clone(),
                                Some(rv.clone()),
                                Some(t.texture.clone()),
                                raw_fmt.add_srgb_suffix(),
                            )
                        } else {
                            (
                                lin_v.clone(),
                                Some(t.view.clone()),
                                Some(t.texture.clone()),
                                raw_fmt,
                            )
                        }
                    } else {
                        (
                            lin_v.clone(),
                            Some(t.view.clone()),
                            Some(t.texture.clone()),
                            raw_fmt,
                        )
                    }
                } else if color_space == 1 {
                    if let Some(sv) = &t.srgb_view {
                        (sv.clone(), None, None, raw_fmt.add_srgb_suffix())
                    } else {
                        (t.view.clone(), None, None, raw_fmt)
                    }
                } else {
                    (t.view.clone(), None, None, raw_fmt)
                };
                (view, resolve, tex, fmt, samples, t.width, t.height)
            };
        if dst_w == 0 || dst_h == 0 {
            return None;
        }
        let flip_y = self.gpu.conventions.top_down(true)
            && self.stored_as_screen(mask) != self.stored_as_screen(target);
        let to_target_space = |c: [f32; 4]| -> [f32; 4] {
            if dst_format.is_srgb() {
                let s2l = |v: f32| {
                    let x = v.clamp(0.0, 1.0);
                    if x <= 0.04045 {
                        x / 12.92
                    } else {
                        ((x + 0.055) / 1.055).powf(2.4)
                    }
                };
                [s2l(c[0]), s2l(c[1]), s2l(c[2]), c[3].clamp(0.0, 1.0)]
            } else {
                [
                    c[0].clamp(0.0, 1.0),
                    c[1].clamp(0.0, 1.0),
                    c[2].clamp(0.0, 1.0),
                    c[3].clamp(0.0, 1.0),
                ]
            }
        };
        let p_col = to_target_space(primary_color);
        let c_col = to_target_space(child_color);
        let thick = if thickness.is_finite() {
            thickness.clamp(1.0, 4.0)
        } else {
            2.0
        };
        Some(SelectionOutlineOp {
            mask_handle: mask,
            mask_generation: mask_gen,
            mask_view,
            dst_view,
            resolve_view,
            target_texture,
            format: dst_format,
            samples: dst_samples,
            params: [
                p_col[0],
                p_col[1],
                p_col[2],
                p_col[3],
                c_col[0],
                c_col[1],
                c_col[2],
                c_col[3],
                thick,
                if flip_y { 1.0 } else { 0.0 },
                mask_w as f32,
                mask_h as f32,
                dst_w as f32,
                dst_h as f32,
                0.0,
                0.0,
            ],
        })
    }

    pub(super) fn ensure_selection_outline_uniform(
        &mut self,
        min_slots: u32,
    ) -> (wgpu::Buffer, u32, u32) {
        let needed = min_slots.max(1);
        let align = self
            .gpu
            .device
            .limits()
            .min_uniform_buffer_offset_alignment
            .max(64);
        let stride = 64u32.div_ceil(align) * align;
        let recreate = self
            .shaders
            .selection_outline_uniform
            .as_ref()
            .is_none_or(|(_, s, cap)| *s != stride || *cap < needed);
        if recreate {
            let cap = needed.next_power_of_two().max(16);
            let buf = self.gpu.device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("unbound selection outline params"),
                size: u64::from(stride) * u64::from(cap),
                usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
                mapped_at_creation: false,
            });
            self.shaders.selection_outline_uniform = Some((buf, stride, cap));
            self.shaders.selection_outline_bind_group = None;
        }
        let (buf, stride, cap) = self.shaders.selection_outline_uniform.as_ref().unwrap();
        (buf.clone(), *stride, *cap)
    }

    pub(super) fn selection_outline_pipeline(
        &mut self,
        format: wgpu::TextureFormat,
        samples: u32,
    ) -> (wgpu::RenderPipeline, wgpu::BindGroupLayout) {
        let key = (format, samples.max(1));
        if let Some((p, l)) = self.shaders.selection_outline_pipelines.get(&key) {
            return (p.clone(), l.clone());
        }
        let device = &self.gpu.device;
        let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("unbound selection outline"),
            source: wgpu::ShaderSource::Wgsl(SELECTION_OUTLINE_WGSL.into()),
        });
        let layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("unbound selection outline"),
            entries: &[
                wgpu::BindGroupLayoutEntry {
                    binding: 0,
                    visibility: wgpu::ShaderStages::FRAGMENT,
                    ty: wgpu::BindingType::Texture {
                        sample_type: wgpu::TextureSampleType::Float { filterable: false },
                        view_dimension: wgpu::TextureViewDimension::D2,
                        multisampled: false,
                    },
                    count: None,
                },
                wgpu::BindGroupLayoutEntry {
                    binding: 1,
                    visibility: wgpu::ShaderStages::FRAGMENT,
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Uniform,
                        has_dynamic_offset: true,
                        min_binding_size: std::num::NonZeroU64::new(64),
                    },
                    count: None,
                },
            ],
        });
        let pipeline_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("unbound selection outline"),
            bind_group_layouts: &[Some(&layout)],
            immediate_size: 0,
        });
        let pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("unbound selection outline"),
            layout: Some(&pipeline_layout),
            vertex: wgpu::VertexState {
                module: &module,
                entry_point: Some("vs"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            fragment: Some(wgpu::FragmentState {
                module: &module,
                entry_point: Some("fs"),
                compilation_options: Default::default(),
                targets: &[Some(wgpu::ColorTargetState {
                    format,
                    blend: Some(wgpu::BlendState::ALPHA_BLENDING),
                    write_mask: wgpu::ColorWrites::ALL,
                })],
            }),
            primitive: wgpu::PrimitiveState::default(),
            depth_stencil: None,
            multisample: wgpu::MultisampleState {
                count: samples.max(1),
                ..Default::default()
            },
            multiview_mask: None,
            cache: self
                .gpu
                .pipeline_cache
                .as_deref()
                .map(crate::vulkan_pipeline_cache::VulkanPipelineCache::wgpu_cache_for_create),
        });
        self.shaders
            .selection_outline_pipelines
            .insert(key, (pipeline.clone(), layout.clone()));
        (pipeline, layout)
    }

    #[allow(clippy::too_many_arguments)]
    pub(super) fn selection_outline_bind_group(
        &mut self,
        mask_handle: u64,
        mask_generation: u64,
        mask_view: &wgpu::TextureView,
        format: wgpu::TextureFormat,
        samples: u32,
        layout: &wgpu::BindGroupLayout,
        uniform: &wgpu::Buffer,
        uniform_cap: u32,
    ) -> wgpu::BindGroup {
        if let Some((mh, mg, fmt, s, cap, bg)) = self.shaders.selection_outline_bind_group.as_ref()
            && *mh == mask_handle
            && *mg == mask_generation
            && *fmt == format
            && *s == samples
            && *cap == uniform_cap
        {
            return bg.clone();
        }
        let bg = self
            .gpu
            .device
            .create_bind_group(&wgpu::BindGroupDescriptor {
                label: Some("unbound selection outline"),
                layout,
                entries: &[
                    wgpu::BindGroupEntry {
                        binding: 0,
                        resource: wgpu::BindingResource::TextureView(mask_view),
                    },
                    wgpu::BindGroupEntry {
                        binding: 1,
                        resource: wgpu::BindingResource::Buffer(wgpu::BufferBinding {
                            buffer: uniform,
                            offset: 0,
                            size: std::num::NonZeroU64::new(64),
                        }),
                    },
                ],
            });
        self.shaders.selection_outline_bind_group = Some((
            mask_handle,
            mask_generation,
            format,
            samples,
            uniform_cap,
            bg.clone(),
        ));
        bg
    }

    /// A `GrabPass` into `name`: the texture (the target's size and format, made or remade as
    /// needed) and its `_TexelSize` set as globals, and the copy of the target into it; none
    /// when a named texture was grabbed in this camera's render already (measured: Unity grabs
    /// those once per camera render, `_GrabTexture` for every object). Framebuffer fetch's copy
    /// is one too, made before each draw that reads it.
    pub(super) fn grab(
        &mut self,
        name: &str,
        texture: Option<(wgpu::Texture, u32, u32)>,
        (width, height): (u32, u32),
        alpha_one: bool,
        native_packed: wgpu::MetalPackedFormat,
    ) -> Option<Copy> {
        // `_GrabTexture` and the framebuffer fetch copies are made for every draw.
        if name != "_GrabTexture"
            && !name.starts_with(unbound_shaders::fetch::TEXTURE_PREFIX)
            && !self.targets.grabbed.insert(name.to_string())
        {
            return None;
        }
        let (source, layer, mip) = texture?;
        // A multisampled source (a framebuffer fetch's target) is copied whole, samples kept.
        let samples = source.sample_count();
        let format = match source.format().remove_srgb_suffix() {
            wgpu::TextureFormat::Rgba16Float => 2,
            wgpu::TextureFormat::R32Float => 6,
            wgpu::TextureFormat::Rgba32Float => 9,
            wgpu::TextureFormat::Rg32Float => 10,
            wgpu::TextureFormat::R16Float => 11,
            wgpu::TextureFormat::Rg16Float => 12,
            wgpu::TextureFormat::Rg11b10Ufloat => 4,
            wgpu::TextureFormat::Rg16Unorm => texture_format::RG16_UNORM,
            wgpu::TextureFormat::Rgba16Unorm => texture_format::RGBA16_UNORM,
            wgpu::TextureFormat::Rgb10a2Unorm => texture_format::RGB10A2_UNORM,
            wgpu::TextureFormat::R16Unorm => texture_format::R16_UNORM,
            wgpu::TextureFormat::R16Snorm => texture_format::R16_SNORM,
            wgpu::TextureFormat::Rg16Snorm => texture_format::RG16_SNORM,
            wgpu::TextureFormat::Rgba16Snorm => {
                if alpha_one {
                    texture_format::RGB16_SNORM
                } else {
                    texture_format::RGBA16_SNORM
                }
            }
            wgpu::TextureFormat::R8Snorm => texture_format::R8_SNORM,
            wgpu::TextureFormat::Rg8Snorm => texture_format::RG8_SNORM,
            wgpu::TextureFormat::Rgba8Snorm => texture_format::RGBA8_SNORM,
            wgpu::TextureFormat::R8Unorm => texture_format::R8_UNORM,
            wgpu::TextureFormat::Rg8Unorm => texture_format::RG8_UNORM,
            f => resources::integer_code(f).unwrap_or(0),
        };
        let handle = self
            .targets
            .grabs
            .handle(name, source.format(), native_packed, samples);
        self.targets
            .grab_last_frame
            .insert(handle, self.frame.frame_number);
        let fits = self.resources.textures.get(&handle).is_some_and(|t| {
            t.width == width
                && t.height == height
                && same_storage(t.texture.format(), source.format())
                && t.samples == samples
                && t.native_packed == native_packed
        });
        if !fits {
            self.resources.generation += 1;
            let packed = match native_packed {
                wgpu::MetalPackedFormat::B5g6r5Unorm => owned::PACKED_565,
                wgpu::MetalPackedFormat::A1bgr5Unorm => owned::PACKED_5551,
                wgpu::MetalPackedFormat::Abgr4Unorm => owned::PACKED_4444,
                wgpu::MetalPackedFormat::None => 0,
            };
            let texture = owned::Texture {
                width: width as i32,
                height: height as i32,
                format,
                mip_count: 1,
                data: Vec::new(),
                // Bilinear, clamped (Unity's grab texture).
                filter_mode: 1,
                wrap_u: 1,
                wrap_v: 1,
                wrap_w: 0,
                aniso_level: 0,
                render_target: samples > 1 || packed != 0,
                random_write: false,
                auto_generate_mips: false,
                defer_mips: false,
                retain_resolve: false,
                bind_ms: samples > 1,
                depth_compare: None,
                samples,
                depth_bits: 0,
                layers: 1,
                dimension: 2,
                logical: None,
                screen_order: false,
                blue_first: false,
                packed,
            };
            // A blue-first source (the screen on such a device) is grabbed into the same storage,
            // so the copy stays a copy of its texels. The texture is rewritten in place only in
            // the source's storage: the packet's format code is the same for both orders.
            let stored = source.format().remove_srgb_suffix();
            let old = self.resources.textures.remove(&handle).filter(|t| {
                same_storage(t.texture.format(), stored) && t.native_packed == native_packed
            });
            let device = self.gpu.device.clone();
            let view_formats_supported = self.gpu.view_formats_supported;
            let gpu = resources::upload_texture_with_packed(
                &self.gpu.device,
                &self.gpu.queue,
                old,
                &texture,
                self.resources.generation,
                packed != 0,
                &mut |desc| {
                    if stored == wgpu::TextureFormat::Bgra8Unorm
                        && desc.format == wgpu::TextureFormat::Rgba8Unorm
                    {
                        let stored_srgb = [stored.add_srgb_suffix()];
                        device.create_texture(&wgpu::TextureDescriptor {
                            format: stored,
                            view_formats: if view_formats_supported {
                                &stored_srgb
                            } else {
                                &[]
                            },
                            ..desc.clone()
                        })
                    } else {
                        device.create_texture(desc)
                    }
                },
            );
            self.resources.textures.insert(handle, gpu);
            self.evict_texture_groups(handle);
        }
        let destination = match (samples > 1, &self.resources.textures[&handle].msaa) {
            (true, Some((samples_view, _))) => samples_view.texture().clone(),
            _ => self.resources.textures[&handle].texture.clone(),
        };
        self.set_global_texture(name, handle);
        let texel = [
            1.0 / width as f32,
            1.0 / height as f32,
            width as f32,
            height as f32,
        ];
        let texel_size = |n: PropName| n.as_str().strip_prefix(name) == Some("_TexelSize");
        let value = owned::PropertyValue::Vector(texel);
        let globals = Arc::make_mut(&mut self.shader_state.globals);
        match globals.iter_mut().find(|(n, _)| texel_size(*n)) {
            Some(slot) => {
                if !same_property_value(&slot.1, &value) {
                    let old_is_tex = matches!(slot.1, owned::PropertyValue::Texture { .. });
                    let old_is_buf = matches!(slot.1, owned::PropertyValue::Buffer(_));
                    let slot_name = slot.0;
                    slot.1 = value;
                    self.shader_state.globals_revision =
                        self.shader_state.globals_revision.wrapping_add(1);
                    if old_is_tex {
                        self.shader_state.global_textures_revision =
                            self.shader_state.global_textures_revision.wrapping_add(1);
                    }
                    if old_is_buf {
                        self.shader_state.global_buffers.remove(&slot_name);
                        self.shader_state.global_buffers_revision =
                            self.shader_state.global_buffers_revision.wrapping_add(1);
                        self.refresh_has_global_shadow_buffer();
                    }
                }
            }
            None => {
                globals.push((PropName::intern(&format!("{name}_TexelSize")), value));
                self.shader_state.globals_revision =
                    self.shader_state.globals_revision.wrapping_add(1);
            }
        }
        Some(Copy {
            channels: None,
            source,
            source_mip: mip,
            source_origin: wgpu::Origin3d {
                x: 0,
                y: 0,
                z: layer,
            },
            destination,
            destination_mip: 0,
            destination_origin: wgpu::Origin3d::ZERO,
            size: wgpu::Extent3d {
                width,
                height,
                depth_or_array_layers: 1,
            },
        })
    }

    /// An OpenGL resolve into a 2D target or cubemap reads the bound image of the
    /// source. The destination is its first image. See tests/projects/textureformats.
    pub(super) fn bound_resolve_source(&self, source: u64, destination: u64) -> [i32; 2] {
        let image = || {
            let destination = self.resources.textures.get(&destination)?;
            if !self.gpu.is_gles
                || destination.array
                || destination.cube_array
                || destination.volume
            {
                return None;
            }
            let source = &self.resources.textures.get(&source)?.texture;
            let target = self.state.target.as_ref()?;
            std::iter::once(&target.texture)
                .chain(target.extra.iter().map(|attachment| &attachment.texture))
                .filter_map(Option::as_ref)
                .find_map(|(texture, layer, mip)| {
                    (source == texture).then_some([*layer as i32, *mip as i32])
                })
        };
        image().unwrap_or([0, 0])
    }

    pub(super) fn prepare_screen_copy(
        &mut self,
        source: u64,
        destination: u64,
        passes: &mut Vec<Op>,
    ) {
        if (source == 0 || destination == 0) && !self.targets.screen_touched {
            // The screen slot still holds an earlier image until its first use.
            let target = self.screen_target(self.targets.color_space);
            passes.push(Op::Pass(self.new_pass(target)));
        }
    }

    /// Copy the active framebuffer's opaque display color into the requested resolve image.
    pub(super) fn plan_framebuffer_resolve(
        &mut self,
        source: u64,
        destination: u64,
        retained: bool,
        screen_camera: bool,
        screen_rect: Option<[i32; 4]>,
    ) -> Option<Copy> {
        let linear = self.targets.color_space == 1;
        let write_srgb = !self.state.no_srgb_write && (linear || self.state.gamma_framebuffer_srgb);
        // The screen camera resolves the display encoding for the project's color space.
        // A late GL.sRGBWrite change only affects presentation of the camera intermediate
        // (tests/projects/textureformats displayEdges).
        let srgb = if screen_camera {
            linear
        } else {
            write_srgb || self.state.gamma_framebuffer_srgb
        };
        let use_srgb_view = if screen_camera { linear } else { write_srgb };
        let camera_intermediate =
            screen_camera && source != 0 && source != self.targets.screen_stand_in;
        let (src, raw, encoded_view) = if source == 0 {
            let screen = self.ensure_screen(self.targets.screen_slot);
            (&screen.texture, &screen.color, Some(&screen.srgb))
        } else {
            let texture = self.resources.textures.get(&source)?;
            (&texture.texture, &texture.view, texture.srgb_view.as_ref())
        };
        let encoded_view = encoded_view.filter(|_| use_srgb_view);
        let stored_display_color = matches!(
            src.format().remove_srgb_suffix(),
            wgpu::TextureFormat::Rgba8Unorm | wgpu::TextureFormat::Bgra8Unorm
        );
        let convert_display = if screen_camera {
            camera_intermediate
                && (!stored_display_color || write_srgb != srgb || (srgb && encoded_view.is_none()))
        } else {
            srgb && encoded_view.is_none()
        };
        let display_srgb = if screen_camera { write_srgb } else { srgb };
        let view = encoded_view.unwrap_or(raw).clone();
        let src = src.clone();
        let target = self.resources.textures.get(&destination)?;
        let destination_packed = target.native_packed;
        let dst = if retained {
            self.targets
                .resolve_history
                .get(&target.texture)?
                .texture
                .clone()
        } else if target.samples == 1 {
            target.texture.clone()
        } else {
            return None;
        };
        let format = dst.format().remove_srgb_suffix();
        if target.depth_only
            || !target
                .texture
                .usage()
                .contains(wgpu::TextureUsages::RENDER_ATTACHMENT)
            || !matches!(
                format.sample_type(None, None),
                Some(wgpu::TextureSampleType::Float { .. })
            )
        {
            self.warn_once(WarnKey::One(WarnKind::FramebufferResolve, destination), || {
                format!("ResolveAntiAliasedSurface cannot copy framebuffer color into {format:?}: skipped")
            });
            return None;
        }
        let destination_srgb = if screen_camera { linear } else { write_srgb };
        let destination_format = if destination_srgb && target.srgb_view.is_some() {
            format.add_srgb_suffix()
        } else {
            format
        };
        let (mut source_origin, destination_origin, size, resized) = match screen_rect {
            Some([x, y, width, height]) => {
                let source_width = width.max(0) as u32;
                let source_height = height.max(0) as u32;
                let (sx, dx, width) = shifted_copy_axis(
                    x,
                    source_width,
                    dst.width().min(self.targets.screen_size.0),
                )?;
                let (sy, dy, height) = shifted_copy_axis(
                    y,
                    source_height,
                    dst.height().min(self.targets.screen_size.1),
                )?;
                (
                    wgpu::Origin3d { x: sx, y: sy, z: 0 },
                    wgpu::Origin3d { x: dx, y: dy, z: 0 },
                    wgpu::Extent3d {
                        width,
                        height,
                        depth_or_array_layers: 1,
                    },
                    (source_width != src.width() || source_height != src.height())
                        .then_some([source_width, source_height]),
                )
            }
            None => (
                wgpu::Origin3d::ZERO,
                wgpu::Origin3d::ZERO,
                wgpu::Extent3d {
                    width: src.width().min(dst.width()),
                    height: src.height().min(dst.height()),
                    depth_or_array_layers: 1,
                },
                None,
            ),
        };
        // A resized intermediate is sampled over the late viewport. The scratch image only
        // needs the visible pixels, including when the new viewport extends past the display.
        let resize_uniform = resized.map(|[width, height]| {
            let screen = [
                source_origin.x as f32,
                source_origin.y as f32,
                1.0 / width as f32,
                1.0 / height as f32,
            ];
            source_origin = wgpu::Origin3d::ZERO;
            self.push_uniform(DrawUniform {
                screen,
                ..DrawUniform::zeroed()
            })
        });
        let display = (convert_display || resize_uniform.is_some()).then_some(FramebufferDisplay {
            format: if display_srgb {
                wgpu::TextureFormat::Rgba8UnormSrgb
            } else {
                wgpu::TextureFormat::Rgba8Unorm
            },
            resize_uniform,
        });
        Some(Copy {
            source: src,
            source_mip: 0,
            source_origin,
            destination: dst,
            destination_mip: 0,
            destination_origin,
            size,
            channels: Some(ChannelCopy {
                source: view,
                size: wgpu::Extent3d {
                    width: source_origin.x + size.width,
                    height: source_origin.y + size.height,
                    depth_or_array_layers: 1,
                },
                transfer: ChannelTransfer::Framebuffer {
                    srgb,
                    display,
                    destination_format,
                    destination_packed,
                },
            }),
        })
    }

    /// A copy between two textures (0: the screen), clipped to both; formats must match.
    pub(super) fn plan_copy(
        &mut self,
        source: u64,
        [source_slice, source_mip]: [i32; 2],
        rect: [i32; 4],
        destination: u64,
        [destination_slice, destination_mip]: [i32; 2],
        [dx, dy]: [i32; 2],
        resolved_images: bool,
        alpha_extract: bool,
    ) -> Option<Copy> {
        let texture = |this: &mut Self, handle: u64| -> Option<wgpu::Texture> {
            if handle == 0 {
                Some(this.ensure_screen(this.targets.screen_slot).texture.clone())
            } else {
                this.resources
                    .textures
                    .get(&handle)
                    .map(|t| t.texture.clone())
            }
        };
        let (Some(src), Some(dst)) = (texture(self, source), texture(self, destination)) else {
            self.warn_once(
                WarnKey::Two(WarnKind::CopyMissing, source, destination),
                || {
                    format!(
                        "CopyTexture between unknown textures {source} and {destination}: skipped"
                    )
                },
            );
            return None;
        };
        let depth_only = |handle| {
            self.resources
                .textures
                .get(&handle)
                .is_some_and(|t| t.depth_only)
        };
        if depth_only(source) || depth_only(destination) {
            if depth_only(source) && depth_only(destination) {
                let Some(src_depth) = self
                    .resources
                    .textures
                    .get(&source)
                    .and_then(|t| t.depth_texture.clone())
                else {
                    return None;
                };
                let Some(dst_depth) = self
                    .resources
                    .textures
                    .get(&destination)
                    .and_then(|t| t.depth_texture.clone())
                else {
                    return None;
                };
                if src_depth.format() != dst_depth.format()
                    || src_depth.sample_count() != 1
                    || dst_depth.sample_count() != 1
                {
                    return None;
                }
                let (smip, dmip) = (source_mip.max(0) as u32, destination_mip.max(0) as u32);
                if smip >= src_depth.mip_level_count() || dmip >= dst_depth.mip_level_count() {
                    return None;
                }
                let src_layers = src_depth
                    .size()
                    .mip_level_size(smip, src_depth.dimension())
                    .depth_or_array_layers;
                let dst_layers = dst_depth
                    .size()
                    .mip_level_size(dmip, dst_depth.dimension())
                    .depth_or_array_layers;
                if source_slice < 0
                    || source_slice as u32 >= src_layers
                    || destination_slice < 0
                    || destination_slice as u32 >= dst_layers
                {
                    return None;
                }
                let sw = (src_depth.width() >> smip).max(1) as i32;
                let sh = (src_depth.height() >> smip).max(1) as i32;
                let dw = (dst_depth.width() >> dmip).max(1) as i32;
                let dh = (dst_depth.height() >> dmip).max(1) as i32;
                let [x, y, w, h] = rect;
                let whole_mip = w < 0;
                if sw != dw
                    || sh != dh
                    || (!whole_mip
                        && (x != 0 || y != 0 || dx != 0 || dy != 0 || w != sw || h != sh))
                {
                    return None;
                }
                return Some(Copy {
                    channels: None,
                    source: src_depth,
                    source_mip: smip,
                    source_origin: wgpu::Origin3d {
                        x: 0,
                        y: 0,
                        z: source_slice as u32,
                    },
                    destination: dst_depth,
                    destination_mip: dmip,
                    destination_origin: wgpu::Origin3d {
                        x: 0,
                        y: 0,
                        z: destination_slice as u32,
                    },
                    size: wgpu::Extent3d {
                        width: sw as u32,
                        height: sh as u32,
                        depth_or_array_layers: 1,
                    },
                });
            }
            // Mixed depth-only and color copy (unmeasured release families): skip loudly.
            self.warn_once(WarnKey::Two(WarnKind::CopyDepthOnly, source, destination), || {
                format!("CopyTexture from {source} to {destination} involves a depth-only render texture, which has no color image: skipped")
            });
            return None;
        }
        let declared_packed = |handle| self.resources.textures.get(&handle).map_or(0, |t| t.packed);
        let native_packed = |handle| {
            self.resources
                .textures
                .get(&handle)
                .map_or(wgpu::MetalPackedFormat::None, |t| t.native_packed)
        };
        let src_declared = declared_packed(source);
        let dst_declared = declared_packed(destination);
        let src_packed = native_packed(source);
        let dst_packed = native_packed(destination);
        let packed_needed = src_packed != dst_packed
            || (self.gpu.conventions.native_metal_packed
                && src_declared != 0
                && dst_declared != 0
                && src_declared != dst_declared);
        let packed_plan = if packed_needed {
            let plan = (src.dimension() == wgpu::TextureDimension::D2
                && dst.dimension() == wgpu::TextureDimension::D2
                && src.sample_count() == 1
                && dst.sample_count() == 1)
                .then(|| {
                    packed_copy_plan(
                        self.gpu.conventions.native_metal_packed,
                        src_declared,
                        src_packed,
                        src.format(),
                        dst_declared,
                        dst_packed,
                        dst.format(),
                    )
                })
                .flatten();
            let Some(plan) = plan else {
                self.warn_once(
                    WarnKey::Two(WarnKind::CopyPacked, source, destination),
                    || "CopyTexture between differing packed formats: skipped".into(),
                );
                return None;
            };
            Some(plan)
        } else {
            None
        };
        let opaque = |handle| {
            self.resources
                .textures
                .get(&handle)
                .is_some_and(|t| t.format == texture_format::RGB16_SNORM)
        };
        if opaque(source) != opaque(destination) {
            self.warn_once(
                WarnKey::Two(WarnKind::CopyRgb16, source, destination),
                || "CopyTexture requires matching three-channel signed formats: skipped".into(),
            );
            return None;
        }
        // The screen, a grab of it and its stand-in are stored in the screen's channel order.
        let screen_end = |handle: u64| {
            handle == 0
                || self.targets.grabs.contains(handle)
                || self
                    .resources
                    .textures
                    .get(&handle)
                    .is_some_and(|t| t.screen_order)
        };
        let screen_order =
            self.gpu.conventions.screen_bgra && (screen_end(source) || screen_end(destination));
        // Unity's B8G8R8A8 textures are kept red first; where the device stores them blue first
        // a CopyTexture (`resolved_images`) into or out of one stored red first moves the stored
        // bytes. A resolve (ResolveAntiAliasedSurface) keeps the channels (unmeasured).
        let blue_first = |handle: u64| {
            self.resources
                .textures
                .get(&handle)
                .is_some_and(|t| t.blue_first)
        };
        let bytes_swap = resolved_images
            && self.gpu.conventions.bgra_copies_bytes
            && !screen_end(source)
            && !screen_end(destination)
            && blue_first(source) != blue_first(destination);
        let rg8_srgb_kind = if self.gpu.conventions.rg8_srgb_copies_convert
            && self.targets.color_space == 1
            && src_packed == wgpu::MetalPackedFormat::None
            && dst_packed == wgpu::MetalPackedFormat::None
        {
            let src_srgb = self
                .resources
                .textures
                .get(&source)
                .is_some_and(|t| t.srgb_view.is_some());
            let dst_srgb = self
                .resources
                .textures
                .get(&destination)
                .is_some_and(|t| t.srgb_view.is_some());
            match (src.format(), src_srgb, dst.format(), dst_srgb) {
                (wgpu::TextureFormat::Rg8Unorm, false, wgpu::TextureFormat::Rgba8Unorm, true) => {
                    Some(CopyKind::Rg8ToRgba8Srgb)
                }
                (wgpu::TextureFormat::Rgba8Unorm, true, wgpu::TextureFormat::Rg8Unorm, false) => {
                    Some(CopyKind::Rgba8SrgbToRg8)
                }
                _ => None,
            }
        } else {
            None
        };
        let alpha_only = |handle: u64| {
            self.resources
                .textures
                .get(&handle)
                .is_some_and(|t| t.alpha_only)
        };
        let channel_transfer = if alpha_extract {
            alpha_channel_copy_kind(src.format(), dst.format())
                .filter(|_| {
                    src.dimension() == wgpu::TextureDimension::D2
                        && dst.dimension() == wgpu::TextureDimension::D2
                })
                .map(ChannelTransfer::Storage)
        } else {
            match packed_plan {
                Some(PackedCopyPlan::Storage(kind)) => Some(ChannelTransfer::Storage(kind)),
                Some(PackedCopyPlan::Bits {
                    source,
                    destination,
                    destination_format,
                    destination_packed,
                }) => Some(ChannelTransfer::PackedBits {
                    source,
                    destination,
                    destination_format,
                    destination_packed,
                }),
                None => bytes_swap
                    .then(|| swapped_copy_kind(src.format(), dst.format()))
                    .flatten()
                    .or(rg8_srgb_kind)
                    .or_else(|| {
                        (!alpha_only(source) && !alpha_only(destination))
                            .then(|| channel_copy_kind(src.format(), dst.format(), screen_order))
                            .flatten()
                    })
                    .filter(|_| {
                        src.dimension() == wgpu::TextureDimension::D2
                            && dst.dimension() == wgpu::TextureDimension::D2
                    })
                    .map(ChannelTransfer::Storage),
            }
        };
        #[cfg(target_os = "linux")]
        let exact_bgra = self.gpu.vulkan_plugins.is_some();
        #[cfg(not(target_os = "linux"))]
        let exact_bgra = false;
        if (alpha_extract || !raw_copy_compatible(src.format(), dst.format(), exact_bgra))
            && channel_transfer.is_none()
        {
            self.warn_once(WarnKey::Two(WarnKind::CopyFormat, source, destination), || {
                format!(
                    "CopyTexture from {:?} to {:?}: the formats differ (Unity needs them compatible): skipped",
                    src.format(),
                    dst.format()
                )
            });
            return None;
        }
        // Texture copies access the resolved image and leave the multisampled attachment intact.
        let src = if resolved_images {
            self.targets
                .resolve_history
                .get(&src)
                .map_or(src.clone(), |history| history.texture.clone())
        } else {
            src
        };
        let destination_attachment = dst.clone();
        let dst = if let Some(history) = self.targets.resolve_history.get(&dst) {
            history.texture.clone()
        } else {
            dst
        };
        let (smip, dmip) = (source_mip.max(0) as u32, destination_mip.max(0) as u32);
        if smip >= src.mip_level_count() || dmip >= dst.mip_level_count() {
            return None;
        }
        let source_depth = src
            .size()
            .mip_level_size(smip, src.dimension())
            .depth_or_array_layers;
        let destination_depth = dst
            .size()
            .mip_level_size(dmip, dst.dimension())
            .depth_or_array_layers;
        if source_slice < 0
            || source_slice as u32 >= source_depth
            || destination_slice < 0
            || destination_slice as u32 >= destination_depth
        {
            self.warn_once(
                WarnKey::Six(
                    WarnKind::CopySlice,
                    source,
                    smip as u64,
                    source_slice as u64,
                    destination,
                    dmip as u64,
                    destination_slice as u64,
                ),
                || "CopyTexture element is outside the source or destination mip: skipped".into(),
            );
            return None;
        }
        let sw = (src.width() >> smip).max(1) as i32;
        let sh = (src.height() >> smip).max(1) as i32;
        let dw = (dst.width() >> dmip).max(1) as i32;
        let dh = (dst.height() >> dmip).max(1) as i32;
        let [mut x, mut y, mut w, mut h] = rect;
        let whole_mip = w < 0;
        if whole_mip {
            let extent = if self.gpu.plugins.external_copy_layouts.contains(&source) {
                [1, 1]
            } else {
                [sw, sh]
            };
            [x, y, w, h] = [0, 0, extent[0], extent[1]];
        }
        let w = w.min(sw - x).min(dw - dx);
        let h = h.min(sh - y).min(dh - dy);
        if w <= 0 || h <= 0 || x < 0 || y < 0 || dx < 0 || dy < 0 {
            return None;
        }
        // Regions are bottom-up (Unity's); a screen stored top-down (or its stand-in) counts its
        // rows from the top. The texels are copied as stored, as the device copies its screen.
        let top_down = self.gpu.conventions.top_down(true);
        let y = if top_down && self.stored_as_screen(source) {
            sh - y - h
        } else {
            y
        };
        let dy = if top_down && self.stored_as_screen(destination) {
            dh - dy - h
        } else {
            dy
        };
        let Some(size) = resources::copy_extent(
            src.format(),
            whole_mip,
            [x as u32, y as u32],
            [dx as u32, dy as u32],
            [w as u32, h as u32],
        ) else {
            self.warn_once(WarnKey::Two(WarnKind::CopyBlocks, source, destination), || {
                "CopyTexture region origins and dimensions must align to the texture's block footprint: skipped".into()
            });
            return None;
        };
        self.mark_resolve_copied(&destination_attachment);
        let channels = channel_transfer.map(|transfer| {
            let source_view_format = match transfer {
                ChannelTransfer::Storage(CopyKind::Rgba8SrgbToRg8) => {
                    src.format().add_srgb_suffix()
                }
                _ => src.format().remove_srgb_suffix(),
            };
            ChannelCopy {
                source: src.create_view(&wgpu::TextureViewDescriptor {
                    label: Some("unbound channel copy source"),
                    format: Some(source_view_format),
                    dimension: Some(wgpu::TextureViewDimension::D2),
                    base_mip_level: smip,
                    mip_level_count: Some(1),
                    base_array_layer: source_slice.max(0) as u32,
                    array_layer_count: Some(1),
                    ..Default::default()
                }),
                size: wgpu::Extent3d {
                    width: sw as u32,
                    height: sh as u32,
                    depth_or_array_layers: 1,
                },
                transfer,
            }
        });
        Some(Copy {
            channels,
            source: src,
            source_mip: smip,
            source_origin: wgpu::Origin3d {
                x: x as u32,
                y: y as u32,
                z: source_slice.max(0) as u32,
            },
            destination: dst,
            destination_mip: dmip,
            destination_origin: wgpu::Origin3d {
                x: dx as u32,
                y: dy as u32,
                z: destination_slice.max(0) as u32,
            },
            size,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn validate_wgsl(label: &str, source: &str) {
        let module = naga::front::wgsl::parse_str(source).unwrap_or_else(|e| {
            panic!("{label}: WGSL parse failed:\n{}", e.emit_to_string(source))
        });
        naga::valid::Validator::new(
            naga::valid::ValidationFlags::all(),
            naga::valid::Capabilities::all(),
        )
        .validate(&module)
        .unwrap_or_else(|e| {
            panic!(
                "{label}: WGSL validation failed:\n{}",
                e.emit_to_string(source)
            )
        });
    }

    #[test]
    fn copy_blit_embedded_wgsl_shaders_parse_and_validate() {
        // Standalone embedded WGSL constants.
        validate_wgsl("CHANNEL_COPY_WGSL", CHANNEL_COPY_WGSL);
        validate_wgsl("DEPTH_COPY_WGSL", DEPTH_COPY_WGSL);
        validate_wgsl("DEPTH_BLIT_WGSL", DEPTH_BLIT_WGSL);
        validate_wgsl("DEPTH_BLIT_PER_SAMPLE_WGSL", DEPTH_BLIT_PER_SAMPLE_WGSL);

        // Framebuffer transfer variants (covers CHANNEL_COPY_WGSL, FRAMEBUFFER_RESIZE_WGSL,
        // and FRAMEBUFFER_UNORM_COPY_WGSL for both float16-truncating and full-precision targets).
        for (transfer, format) in [
            (
                FramebufferTransfer::LinearToDisplay,
                wgpu::TextureFormat::Rgba8Unorm,
            ),
            (
                FramebufferTransfer::ResizeToDisplay,
                wgpu::TextureFormat::Bgra8Unorm,
            ),
            (
                FramebufferTransfer::SrgbToTexture,
                wgpu::TextureFormat::Rgba8Unorm,
            ),
            (
                FramebufferTransfer::UnormToTexture,
                wgpu::TextureFormat::Rgba8Unorm,
            ),
            (
                FramebufferTransfer::UnormToTexture,
                wgpu::TextureFormat::Rgba16Float,
            ),
        ] {
            let source = UnityRenderer::framebuffer_transfer_shader_source(transfer, format);
            validate_wgsl(&format!("framebuffer_transfer({format:?})"), &source);
        }

        // Depth/channel/bits/packed copy variants (covers DEPTH_COPY_WGSL, BITS_COPY_WGSL,
        // CHANNEL_COPY_WGSL, and PACKED_TEXELS_WGSL under both rounding and truncating devices).
        let kinds = [
            CopyKind::Depth,
            CopyKind::DepthMultisampled,
            CopyKind::Depth16,
            CopyKind::Depth16Multisampled,
            CopyKind::UintBits,
            CopyKind::SintBits,
            CopyKind::ToR8,
            CopyKind::ToRgba8,
            CopyKind::ToBgra8,
            CopyKind::AlphaToR8,
            CopyKind::AlphaToRgba8,
            CopyKind::Rg8ToRgba8Srgb,
            CopyKind::Rgba8SrgbToRg8,
            CopyKind::SwapRedBlue,
            CopyKind::Packed565,
            CopyKind::Packed5551,
            CopyKind::Packed4444,
            CopyKind::ToMetalB5g6r5,
            CopyKind::ToMetalA1bgr5,
            CopyKind::ToMetalAbgr4,
        ];
        assert_eq!(kinds.len(), CopyKind::COUNT);
        for device in [
            unbound_compat::GraphicsDevice::Vulkan,
            unbound_compat::GraphicsDevice::Metal,
            unbound_compat::GraphicsDevice::OpenGLCore,
        ] {
            let conventions = DeviceConventions::of(device);
            for kind in kinds {
                let source = UnityRenderer::depth_copy_shader_source(kind, 4, conventions);
                validate_wgsl(&format!("depth_copy({device:?}, {kind:?})"), &source);
            }
        }

        // Raw 16-bit packed word copy variants (covers PACKED_BITS_COPY_WGSL).
        let packed_formats = [owned::PACKED_565, owned::PACKED_5551, owned::PACKED_4444];
        for src in packed_formats {
            for dst in packed_formats {
                let source = UnityRenderer::packed_bits_shader_source(src, dst);
                validate_wgsl(&format!("packed_bits({src}->{dst})"), &source);
            }
        }

        // Depth blit variants (covers DEPTH_BLIT_WGSL and DEPTH_BLIT_PER_SAMPLE_WGSL,
        // single-sample, multisampled, per-sample, and vertically flipped).
        for (multisampled, per_sample, resolve_sample, flip) in [
            (false, false, 0, false),
            (false, false, 0, true),
            (true, false, 0, false),
            (true, false, 1, true),
            (true, true, 0, false),
            (true, true, 0, true),
        ] {
            let source = UnityRenderer::depth_blit_shader_source(
                multisampled,
                per_sample,
                resolve_sample,
                flip,
            );
            validate_wgsl(
                &format!("depth_blit(ms={multisampled}, ps={per_sample}, flip={flip})"),
                &source,
            );
        }

        // Also validate async placeholder WGSL constants.
        validate_wgsl(
            "CYAN_PLACEHOLDER_WGSL_ZERO_TO_ONE",
            crate::async_shader::CYAN_PLACEHOLDER_WGSL_ZERO_TO_ONE,
        );
        validate_wgsl(
            "CYAN_PLACEHOLDER_WGSL_OPENGL",
            crate::async_shader::CYAN_PLACEHOLDER_WGSL_OPENGL,
        );
    }
}
