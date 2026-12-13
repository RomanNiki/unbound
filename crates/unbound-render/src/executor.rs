//! Executes the rendering command stream (render_commands) on the GPU, on the thread that submits
//! it: each submission is planned (targets, passes, pipelines, uniforms, bind groups), encoded and
//! queued at once, so later commands, `read_pixels` and the next frame see its results in order.
//! The screen is a ring of offscreen targets; a completed frame's target is handed to the window
//! (`Presented`), which the render world shows.
pub(super) mod compute;
mod mesh_buffers;
#[cfg(target_os = "macos")]
pub(crate) mod metal_timing;
#[path = "mipmaps.rs"]
mod mipmaps;
mod msaa;
mod plugins;
#[cfg(target_os = "macos")]
mod plugins_metal;
#[cfg(target_os = "macos")]
pub use plugins_metal::{provide_metal_plugin_interfaces, set_render_buffer_texture_resolver};
#[cfg(target_os = "linux")]
mod plugins_vulkan;
#[cfg(target_os = "linux")]
pub use plugins_vulkan::provide_interfaces as provide_vulkan_plugin_interfaces;
#[cfg(target_os = "linux")]
pub use plugins_vulkan::provide_interfaces_elsewhere as provide_vulkan_plugin_interfaces_elsewhere;
pub(crate) mod readback;
pub(super) mod staging;
pub(crate) mod vulkan_timing;
mod warmup;

use super::{
    compiled,
    device::{DeviceConventions, mirror_compare},
    pipelines::{ClearKey, DEPTH_FORMAT, DRAW_SLOT, PipelineKey, Pipelines},
    resources::{self, GpuMesh, GpuTexture, SamplerKey},
};

fn same_property_value(a: &owned::PropertyValue, b: &owned::PropertyValue) -> bool {
    use owned::PropertyValue::*;
    match (a, b) {
        (Float(x), Float(y)) => x.to_bits() == y.to_bits(),
        (Int(x), Int(y)) => x == y,
        (Buffer(x), Buffer(y)) => x == y,
        (Vector(x), Vector(y)) => x.iter().zip(y).all(|(p, q)| p.to_bits() == q.to_bits()),
        (Matrix(x), Matrix(y)) => x.iter().zip(y).all(|(p, q)| p.to_bits() == q.to_bits()),
        (Texture { handle: hx, st: sx }, Texture { handle: hy, st: sy }) => {
            hx == hy && sx.iter().zip(sy).all(|(p, q)| p.to_bits() == q.to_bits())
        }
        (
            Image {
                handle: hx,
                mip: mx,
            },
            Image {
                handle: hy,
                mip: my,
            },
        ) => hx == hy && mx == my,
        (
            Array {
                components: cx,
                data: dx,
            },
            Array {
                components: cy,
                data: dy,
            },
        ) => {
            cx == cy
                && (Arc::ptr_eq(dx, dy)
                    || (dx.len() == dy.len()
                        && dx
                            .iter()
                            .zip(dy.iter())
                            .all(|(p, q)| p.to_bits() == q.to_bits())))
        }
        _ => false,
    }
}
use crate::materials::{ResolvedMaterial, Resolver};
use crate::protocol::{
    PropName, TextureReadOptions,
    commands::{self, Command, CommandBatch},
    handle, owned, texture_format,
};
use bytemuck::{Pod, Zeroable};
use rustc_hash::{FxHashMap as HashMap, FxHashSet as HashSet};
use std::{
    collections::VecDeque,
    ops::Range,
    sync::{Arc, Mutex},
    time::Instant,
};
use unbound_shaders::SampleKind;

/// Resource changes, applied in order with the commands.
#[derive(Debug)]
pub enum Upload {
    UploadMesh(u64, owned::Mesh),
    UploadMeshDeformed {
        handle: u64,
        positions: Vec<crate::protocol::Vector3>,
        normals: Vec<crate::protocol::Vector3>,
        tangents: Vec<crate::protocol::Vector4>,
    },
    ReleaseMesh(u64),
    UploadTexture(u64, owned::Texture),
    TextureMipBias(u64, f32),
    TextureSampler(u64, [i32; 5]),
    /// The most top mips the mipmap limit may drop from a texture, or (true) the mips it dropped
    /// for good (`texture-mipmap-limit`).
    TextureMipLimit(u64, u32, bool),
    ReleaseTexture(u64),
    UpdateMaterial(u64, owned::Material),
    ReleaseMaterial(u64),
}

/// What multiplies a draw's vertex colors: its color, or for a renderer's color of the vertices
/// that color as vertex color bytes (each channel clamped to 0..1, times 255, rounded half up;
/// matches the Unity 6000.0.71f1 Editor, tests/projects/vertexcolors), or nothing for a
/// renderer's color of the constants alone.
fn vertex_tint(tint: commands::DrawTint, color: [f32; 4]) -> [f32; 4] {
    match tint {
        commands::DrawTint::None => color,
        // NaN gives byte 0, as the managed side's conversion does.
        commands::DrawTint::Vertices => color.map(|c| {
            if c.is_nan() {
                0.0
            } else {
                (c.clamp(0.0, 1.0) * 255.0 + 0.5).floor() / 255.0
            }
        }),
        commands::DrawTint::Constant => [1.0; 4],
    }
}

#[repr(C)]
#[derive(Clone, Copy, Pod, Zeroable)]
struct DrawUniform {
    model: [f32; 16],
    view: [f32; 16],
    proj: [f32; 16],
    color: [f32; 4],
    screen: [f32; 4],
    misc: [f32; 4],
    pad: [f32; 4],
}

/// Idle frame retention window for cached program texture and buffer bind groups.
const PROGRAM_BINDING_IDLE_FRAMES: u64 = 8;

/// Canonical tag for a ShaderLab texture default name, disambiguating unbound/fallback slots in
/// [`TextureGroupKey`].
fn default_texture_tag(default: &str) -> u8 {
    match default {
        "white" => 1,
        "black" => 2,
        "unbound-unassigned" => 3,
        "gray" | "grey" => 4,
        "linearGray" => 5,
        "bump" => 6,
        "red" => 7,
        "unity_NHxRoughness" => 8,
        _ => 0,
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
struct TextureSlotKey {
    /// Effective raw handle (depth-element bit included), or 0 when unbound or unreadable as float.
    raw: u64,
    /// Texture generation (0 when unbound/missing; `default_tag` disambiguates).
    generation: u64,
    /// Default texture tag used when unbound/missing or falling back.
    default_tag: u8,
}

#[derive(Clone, Debug, PartialEq, Eq, Hash)]
struct TextureGroupKey {
    program: u32,
    space: i32,
    slots: Vec<TextureSlotKey>,
}

struct TextureGroupLookup<'a> {
    program: u32,
    space: i32,
    slots: &'a [TextureSlotKey],
}

impl std::hash::Hash for TextureGroupLookup<'_> {
    fn hash<H: std::hash::Hasher>(&self, state: &mut H) {
        self.program.hash(state);
        self.space.hash(state);
        self.slots.hash(state);
    }
}

impl hashbrown::Equivalent<TextureGroupKey> for TextureGroupLookup<'_> {
    fn equivalent(&self, key: &TextureGroupKey) -> bool {
        key.program == self.program && key.space == self.space && key.slots.as_slice() == self.slots
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
struct BufferSlotKey {
    /// Buffer or storage-texture handle (0 when unbound -> `empty_storage`).
    handle: u64,
    /// Whether this slot binds the buffer's hidden counter instead of its data buffer.
    counter: bool,
    /// Whether this slot binds a storage texture view (`storage_views[0]`) rather than a buffer.
    texture: bool,
}

#[derive(Clone, Debug, PartialEq, Eq, Hash)]
struct BufferGroupKey {
    program: u32,
    slots: Vec<BufferSlotKey>,
}

struct BufferGroupLookup<'a> {
    program: u32,
    slots: &'a [BufferSlotKey],
}

impl std::hash::Hash for BufferGroupLookup<'_> {
    fn hash<H: std::hash::Hasher>(&self, state: &mut H) {
        self.program.hash(state);
        self.slots.hash(state);
    }
}

impl hashbrown::Equivalent<BufferGroupKey> for BufferGroupLookup<'_> {
    fn equivalent(&self, key: &BufferGroupKey) -> bool {
        key.program == self.program && key.slots.as_slice() == self.slots
    }
}

/// Cached position of a global texture property inside `UnityRenderer::globals`: globals are only
/// ever appended or updated in place, so a found slot keeps its name and an absence holds while
/// `globals.len()` stays unchanged. High 32 bits = last seen `globals.len()`, low 32 bits = `idx + 1`
/// or `0` when absent.
#[derive(Default)]
struct GlobalTexSlot(std::sync::atomic::AtomicU64);

impl GlobalTexSlot {
    #[inline]
    fn find_handle(
        &self,
        globals: &[(PropName, owned::PropertyValue)],
        index: &owned::NameIndex,
        name: PropName,
    ) -> u64 {
        use std::sync::atomic::Ordering::Relaxed;
        let packed = self.0.load(Relaxed);
        let (length, at) = ((packed >> 32) as usize, (packed & 0xffff_ffff) as usize);
        if at > 0 {
            if let Some((n, value)) = globals.get(at - 1)
                && *n == name
            {
                return match value {
                    owned::PropertyValue::Texture { handle, .. } => *handle,
                    _ => 0,
                };
            }
        } else if length == globals.len() {
            return 0;
        }
        let found = index.find_position(globals, name);
        let slot = found.map_or(0, |i| i as u64 + 1);
        self.0.store(
            ((globals.len() as u64) << 32) | (slot & 0xffff_ffff),
            Relaxed,
        );
        found.map_or(0, |i| match globals[i].1 {
            owned::PropertyValue::Texture { handle, .. } => handle,
            _ => 0,
        })
    }
}

/// Precomputed per-slot metadata for one `(GpuMaterial, program_id)` pair so steady-state
/// `program_bind_group` calls skip repeated `ResolvedMaterial` property/declaration lookups.
struct MaterialTextureSlot {
    name: PropName,
    material_handle: u64,
    default_tag: u8,
    default_name: Arc<str>,
    declares: bool,
    is_2d: bool,
    is_main_2d: bool,
    dim: unbound_shaders::TextureDim,
    slot: unbound_shaders::TextureSlot,
    global_slot: GlobalTexSlot,
}

struct MaterialTexturePlan {
    slots: Vec<MaterialTextureSlot>,
    any_uncacheable: bool,
    any_global_texture: bool,
}

impl MaterialTexturePlan {
    fn build(
        resolved: &ResolvedMaterial,
        program: &unbound_shaders::Compiled,
        texture_names: &[PropName],
    ) -> Self {
        let mut slots = Vec::with_capacity(program.textures.len());
        let mut any_uncacheable = false;
        for (k, name) in program.textures.iter().enumerate() {
            let (material_handle, default) = resolved.texture_ref(name);
            let dim = program
                .texture_dims
                .get(k)
                .copied()
                .unwrap_or(unbound_shaders::TextureDim::D2);
            let slot = program.texture_slots.get(k).copied().unwrap_or_default();
            if slot.multisampled || slot.integer() {
                any_uncacheable = true;
            }
            let is_2d = dim == unbound_shaders::TextureDim::D2;
            slots.push(MaterialTextureSlot {
                name: texture_names
                    .get(k)
                    .copied()
                    .unwrap_or_else(|| PropName::intern(name)),
                material_handle,
                default_tag: default_texture_tag(default),
                default_name: Arc::from(default),
                declares: resolved.declares(name),
                is_2d,
                is_main_2d: is_2d && name == "_MainTex",
                dim,
                slot,
                global_slot: GlobalTexSlot::default(),
            });
        }
        let any_global_texture = slots.iter().any(|s| s.material_handle == 0 && !s.declares);
        Self {
            slots,
            any_uncacheable,
            any_global_texture,
        }
    }
}

/// Summary extracted from a single scan of a draw's per-draw `properties` (`MaterialPropertyBlock`,
/// per-renderer overrides, or mesh-instancing limits).
#[derive(Clone, Copy)]
struct DrawPropertySummary {
    /// `Some(handle)` when `_MainTex` appeared in `properties` (last wins; `Some(0)` if the last
    /// entry was a non-texture or handle 0), `None` if `_MainTex` did not appear.
    main_tex_override: Option<u64>,
    has_texture_override: bool,
    has_buffer_override: bool,
    has_other_buffer_override: bool,
    dots_data_buffer: u64,
    dots_indirect_vis_buffer: u64,
    has_mesh_batch_limits: bool,
    mesh_batch_limits: Option<[f32; 4]>,
}

/// The texture a draw reads by `name`: its own property of that name (the last), else the
/// material's; 0 when that property is not a texture (whatever it is, a draw's own property of the
/// name hides the material's).
fn layered_texture(
    overrides: &[(PropName, owned::PropertyValue)],
    material: &owned::Material,
    name: PropName,
) -> u64 {
    let value = overrides
        .iter()
        .rev()
        .find(|(n, _)| *n == name)
        .map(|(_, v)| v)
        .or_else(|| material.get_prop(name));
    match value {
        Some(owned::PropertyValue::Texture { handle, .. }) => *handle,
        _ => 0,
    }
}

#[inline]
fn main_tex_prop() -> PropName {
    static PROP: std::sync::OnceLock<PropName> = std::sync::OnceLock::new();
    *PROP.get_or_init(|| PropName::intern("_MainTex"))
}

#[inline]
fn mesh_batch_limits_prop() -> PropName {
    static PROP: std::sync::OnceLock<PropName> = std::sync::OnceLock::new();
    *PROP.get_or_init(|| PropName::intern("<MeshInstanceBatchLimits>"))
}

#[inline]
fn dots_instance_data_prop() -> PropName {
    static PROP: std::sync::OnceLock<PropName> = std::sync::OnceLock::new();
    *PROP.get_or_init(|| PropName::intern(DOTS_INSTANCE_DATA))
}

#[inline]
fn dots_indirect_vis_prop() -> PropName {
    static PROP: std::sync::OnceLock<PropName> = std::sync::OnceLock::new();
    *PROP.get_or_init(|| PropName::intern(super::dots::INDIRECT_VISIBILITY_BUFFER))
}

fn scan_draw_properties(properties: &[(PropName, owned::PropertyValue)]) -> DrawPropertySummary {
    if properties.is_empty() {
        return DrawPropertySummary {
            main_tex_override: None,
            has_texture_override: false,
            has_buffer_override: false,
            has_other_buffer_override: false,
            dots_data_buffer: 0,
            dots_indirect_vis_buffer: 0,
            has_mesh_batch_limits: false,
            mesh_batch_limits: None,
        };
    }
    let main_tex = main_tex_prop();
    let batch_limits = mesh_batch_limits_prop();
    let dots_data = dots_instance_data_prop();
    let dots_ind_vis = dots_indirect_vis_prop();
    let mut main_tex_override = None;
    let mut has_texture_override = false;
    let mut has_buffer_override = false;
    let mut has_other_buffer_override = false;
    let mut dots_data_buffer = 0u64;
    let mut dots_indirect_vis_buffer = 0u64;
    let mut has_mesh_batch_limits = false;
    let mut mesh_batch_limits = None;
    for &(name, ref value) in properties {
        match value {
            owned::PropertyValue::Texture { handle, .. } => {
                has_texture_override = true;
                if name == main_tex {
                    main_tex_override = Some(*handle);
                }
            }
            owned::PropertyValue::Buffer(h) => {
                has_buffer_override = true;
                if name == dots_data {
                    dots_data_buffer = *h;
                } else if name == dots_ind_vis {
                    dots_indirect_vis_buffer = *h;
                } else {
                    has_other_buffer_override = true;
                }
                if name == main_tex {
                    main_tex_override = Some(0);
                }
            }
            owned::PropertyValue::Vector(v) if name == batch_limits => {
                has_mesh_batch_limits = true;
                if mesh_batch_limits.is_none() {
                    mesh_batch_limits = Some(*v);
                }
            }
            _ => {
                if name == main_tex {
                    main_tex_override = Some(0);
                } else if name == batch_limits {
                    has_mesh_batch_limits = true;
                } else if name == dots_data {
                    dots_data_buffer = 0;
                    has_other_buffer_override = true;
                } else if name == dots_ind_vis {
                    dots_indirect_vis_buffer = 0;
                    has_other_buffer_override = true;
                }
            }
        }
    }
    DrawPropertySummary {
        main_tex_override,
        has_texture_override,
        has_buffer_override,
        has_other_buffer_override,
        dots_data_buffer,
        dots_indirect_vis_buffer,
        has_mesh_batch_limits,
        mesh_batch_limits,
    }
}

fn zero_extra_parts(
    device: &wgpu::Device,
    slot: &mut Option<wgpu::Buffer>,
    size: u64,
) -> wgpu::Buffer {
    let size = size.max(size_of::<resources::ExtraVertex>() as u64);
    if let Some(b) = slot.as_ref()
        && b.size() >= size
    {
        return b.clone();
    }
    let buffer = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("unbound zero extra vertices"),
        size: size.next_power_of_two(),
        usage: wgpu::BufferUsages::VERTEX,
        mapped_at_creation: false,
    });
    *slot = Some(buffer.clone());
    buffer
}

fn push_draw_color_uniform_parts(
    uniforms: &mut Vec<DrawUniform>,
    white_draw_uniform: &mut Option<u32>,
    draw_color_uniforms: &mut HashMap<[u32; 4], u32>,
    color: [f32; 4],
) -> u32 {
    const WHITE_BITS: [u32; 4] = [
        1.0f32.to_bits(),
        1.0f32.to_bits(),
        1.0f32.to_bits(),
        1.0f32.to_bits(),
    ];
    let bits = color.map(f32::to_bits);
    if bits == WHITE_BITS {
        if let Some(offset) = *white_draw_uniform {
            return offset;
        }
        uniforms.push(DrawUniform {
            color,
            ..Zeroable::zeroed()
        });
        let offset = ((uniforms.len() - 1) as u64 * DRAW_SLOT) as u32;
        *white_draw_uniform = Some(offset);
        return offset;
    }
    if let Some(&offset) = draw_color_uniforms.get(&bits) {
        return offset;
    }
    uniforms.push(DrawUniform {
        color,
        ..Zeroable::zeroed()
    });
    let offset = ((uniforms.len() - 1) as u64 * DRAW_SLOT) as u32;
    draw_color_uniforms.insert(bits, offset);
    offset
}

/// Maximum cached override variants in [`GpuMaterial::fast_texture_bgs`] per material.
const MAX_FAST_TEXTURE_BGS_PER_MATERIAL: usize = 32;

#[inline]
fn texture_overrides_hash(
    overrides: &[(PropName, owned::PropertyValue)],
    has_texture_override: bool,
    main_override: u64,
) -> u64 {
    if !has_texture_override && main_override == 0 {
        return 0;
    }
    use std::hash::{Hash, Hasher};
    let mut h = rustc_hash::FxHasher::default();
    main_override.hash(&mut h);
    if has_texture_override {
        for (name, v) in overrides {
            if let owned::PropertyValue::Texture { handle, .. } = *v {
                name.hash(&mut h);
                handle.hash(&mut h);
            }
        }
    }
    h.finish()
}

#[inline]
fn texture_overrides_match(
    overrides: &[(PropName, owned::PropertyValue)],
    has_texture_override: bool,
    expected: &[(PropName, u64)],
) -> bool {
    if !has_texture_override {
        return expected.is_empty();
    }
    let mut i = 0usize;
    for (name, v) in overrides {
        if let owned::PropertyValue::Texture { handle, .. } = *v {
            if expected.get(i) != Some(&(*name, handle)) {
                return false;
            }
            i += 1;
        }
    }
    i == expected.len()
}

/// Fast-path cached group-1 texture bind group on [`GpuMaterial`] when every slot takes the pure
/// color path (supporting both unoverridden draws and repeated per-draw texture/main overrides).
struct FastTextureBindGroup {
    space: i32,
    main_override: u64,
    global_textures_revision: u64,
    texture_group_epoch: u64,
    target_generation: u64,
    /// True when at least one bound handle is a render target (may alias the active target).
    any_render_target: bool,
    pending_batch: u64,
    last_frame: u64,
    override_textures: Box<[(PropName, u64)]>,
    bound_handles: Vec<u64>,
    bg: wgpu::BindGroup,
}

/// Fast-path cached group-3 storage-buffer bind group for read-only programs without per-draw or
/// per-material buffer overrides or storage textures.
struct FastBufferBindGroup {
    global_buffers_revision: u64,
    buffer_group_epoch: u64,
    pending_batch: u64,
    last_frame: u64,
    /// True when no slot used `empty_storage`, or all missing slots have already emitted their
    /// `warn_once` diagnostic (not suppressed by `unread`).
    missing_warned: bool,
    bound_handles: Vec<u64>,
    bg: wgpu::BindGroup,
}

#[inline]
fn pack_variant_flags(linear: bool, mode: InstancingMode, multisampled: bool) -> u8 {
    let mode_bits = match mode {
        InstancingMode::None => 0u8,
        InstancingMode::MeshReplay => 1u8,
        InstancingMode::Dots => 2u8,
        InstancingMode::GpuBatch => 3u8,
    };
    u8::from(linear) | (mode_bits << 1) | (u8::from(multisampled) << 3)
}

/// Target attachment properties that affect a graphics pipeline key.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct TargetFormatKey {
    format: Option<wgpu::TextureFormat>,
    depth: Option<wgpu::TextureFormat>,
    samples: u32,
    extra: [Option<wgpu::TextureFormat>; 7],
    packed: [wgpu::MetalPackedFormat; 8],
    alpha_one_mask: u8,
}

/// Number of per-material SRP cache slots (covers shadow, depth/normals, forward, lightmap, and mirrored passes).
const SRP_CACHE_SLOTS: usize = 24;

#[inline]
fn pack_state_flags(overlay: bool, invert_culling: bool, wireframe: bool, point_mode: bool) -> u8 {
    u8::from(overlay)
        | (u8::from(invert_culling) << 1)
        | (u8::from(wireframe) << 2)
        | (u8::from(point_mode) << 3)
}

/// Outcome of [`UnityRenderer::try_plan_simple_srp_draw`].
enum SimpleSrpResult {
    Hit(PlannedDraw),
    Skip,
    Miss,
}

/// Immutable pipeline and bind-group bundle shared across all SRP draws hitting one cache entry.
struct SrpBindBundle {
    pipeline: wgpu::RenderPipeline,
    material: wgpu::BindGroup,
    texture: Option<wgpu::BindGroup>,
    buffers: Option<wgpu::BindGroup>,
}

/// Pipeline and bind groups attached to a [`PlannedDraw`].
enum DrawBindings {
    Srp(Arc<SrpBindBundle>),
    Owned {
        pipeline: wgpu::RenderPipeline,
        material: wgpu::BindGroup,
        texture: Option<wgpu::BindGroup>,
        buffers: Option<wgpu::BindGroup>,
    },
}

/// Cached resolved single-pass material/pipeline/bind-group state for SRP Batcher deduplication
/// across draws sharing the same material and pipeline state (including across same-format shadow
/// slices and frames when no render-target feedback is involved).
struct SrpMaterialCache {
    pass: i32,
    pass_tags_id: u32,
    keyword_set: u32,
    instancing_mode: InstancingMode,
    dots_data_buffer: u64,
    dots_indirect_vis_buffer: u64,
    dots_indirect: bool,
    state_flags: u8,
    depth_bias: [u32; 2],
    state_override: Option<commands::StateOverride>,
    texture_group_epoch: u64,
    buffer_group_epoch: u64,
    global_textures_revision: u64,
    global_buffers_revision: u64,
    target_format_key: TargetFormatKey,
    target_generation: u64,
    any_render_target: bool,
    any_global_texture: bool,
    has_exact_global_textures: bool,
    has_exact_global_buffers: bool,
    can_cross_batch: bool,
    pending_batch: u64,
    last_frame: u64,
    bound_texture_handles: Box<[u64]>,
    bound_buffer_handles: Box<[u64]>,
    global_texture_bindings: Box<[(PropName, u64)]>,
    global_buffer_bindings: Box<[(PropName, u64)]>,
    color_space: i32,
    main_texture: u64,
    texture_override_hash: u64,
    texture_overrides: Box<[(PropName, u64)]>,
    topology: resources::Topology,
    index16: bool,
    winding_flip: bool,
    resolved: Arc<ResolvedMaterial>,
    id: u32,
    bindings: Arc<SrpBindBundle>,
    block: Arc<compiled::MaterialBlock>,
    stencil_ref: u32,
    main_handle: u64,
    mat_has_buffer_props: bool,
    extra_vertex_inputs: bool,
    vertex_stream_mask: u8,
    patch_control_points: u32,
    declares_sprite_color: bool,
    use_explicit_lab: bool,
}

struct GpuMaterial {
    /// Shared: each draw holds it while it is planned (a copy per draw cost more than drawing).
    resolved: Arc<ResolvedMaterial>,
    /// Precomputed `_MainTex` lookup from `resolved` (avoids per-draw `String` clone + lookup).
    main_tex_handle: u64,
    main_tex_default: Arc<str>,
    declares_main_tex: bool,
    /// Whether `resolved.material` contains any `PropertyValue::Buffer` entry.
    has_buffer_props: bool,
    /// Cached `resolved.all` pass indices matching `UnityRenderer::pass_tags` at `pass_tags_id`.
    tagged_passes: Option<(u32, Vec<usize>)>,
    /// Precomputed per-slot texture plans per compiled program id.
    texture_plans: rustc_hash::FxHashMap<u32, Arc<MaterialTexturePlan>>,
    /// Per-(program, override signature hash) fast texture bind group cache avoiding per-slot
    /// texture/global lookups on repeated material draws with identical global/texture/target state.
    fast_texture_bgs: rustc_hash::FxHashMap<(u32, u64), FastTextureBindGroup>,
    /// Per-material multi-pass SRP fast-path cache (MRU ordered).
    srp_cache: [Option<Box<SrpMaterialCache>>; SRP_CACHE_SLOTS],
    /// 1-entry inline cache for the common no-UAV variant lookup `(pass_index, keyword_set, flags)`.
    last_variant: Option<((usize, u32, u8), (Option<u32>, bool))>,
    /// Compact variant map when no random-write UAV textures are bound (`uav_textures == [0; 8]`),
    /// avoiding hashing/comparing `[Option<TextureFormat>; 8]` on every draw.
    variants_no_uav: rustc_hash::FxHashMap<(usize, u32, u8), (Option<u32>, bool)>,
    /// Variant map when active random-write storage texture formats are bound at UAV registers `0..8`.
    variants: rustc_hash::FxHashMap<
        (
            usize,
            u32,
            bool,
            InstancingMode,
            bool,
            [Option<wgpu::TextureFormat>; 8],
        ),
        (Option<u32>, bool),
    >,
    /// Its uniform block per program variant (see `CompiledPrograms::material_block`).
    blocks: rustc_hash::FxHashMap<u32, Arc<compiled::MaterialBlock>>,
}

impl GpuMaterial {
    fn new(resolved: ResolvedMaterial) -> Self {
        let (main_tex_handle, main_default) = resolved.texture_ref("_MainTex");
        let main_tex_default = Arc::from(main_default);
        let declares_main_tex = resolved.declares("_MainTex");
        let has_buffer_props = resolved
            .material
            .properties
            .iter()
            .any(|(_, v)| matches!(v, owned::PropertyValue::Buffer(_)));
        Self {
            resolved: Arc::new(resolved),
            main_tex_handle,
            main_tex_default,
            declares_main_tex,
            has_buffer_props,
            tagged_passes: None,
            texture_plans: Default::default(),
            fast_texture_bgs: Default::default(),
            srp_cache: Default::default(),
            last_variant: None,
            variants_no_uav: Default::default(),
            variants: Default::default(),
            blocks: Default::default(),
        }
    }

    fn update_same_shader(&mut self, material: owned::Material) {
        self.srp_cache = Default::default();
        self.blocks.clear();
        let resolved = Arc::make_mut(&mut self.resolved);
        let (keywords_same, _state_same, textures_same) =
            resolved.update_same_shader_in_place(material);
        self.main_tex_handle = resolved.texture_ref("_MainTex").0;
        self.has_buffer_props = resolved
            .material
            .properties
            .iter()
            .any(|(_, v)| matches!(v, owned::PropertyValue::Buffer(_)));
        if !keywords_same {
            self.last_variant = None;
            self.variants_no_uav.clear();
            self.variants.clear();
        }
        if !textures_same {
            self.texture_plans.clear();
            self.fast_texture_bgs.clear();
        }
    }
}

/// How many [`UnityRenderer::repack_texture`] shapes are kept.
const REPACK_TEXTURES_KEPT: usize = 4;

#[derive(Clone)]
struct RepackTexture {
    texture: wgpu::Texture,
    native_packed: wgpu::MetalPackedFormat,
    target: wgpu::TextureView,
    alternate: Option<wgpu::TextureView>,
}

impl RepackTexture {
    fn sample(&self, srgb: bool) -> &wgpu::TextureView {
        if self.texture.format().is_srgb() == srgb {
            &self.target
        } else {
            self.alternate
                .as_ref()
                .expect("sampled display format has two views")
        }
    }
}

/// The screen: 8-bit color like the Editor's game view (RGBA, or BGRA where the device stores it
/// so: `DeviceConventions::screen_format`), sRGB-encoded in Linear color space (draws encode,
/// samples decode, readbacks and copies see the stored bytes: measured, tests/projects/rtdepth
/// `target.screen.*.final` and `ctl.*`).
struct ScreenTarget {
    width: u32,
    height: u32,
    texture: wgpu::Texture,
    /// The stored bytes (Gamma color space, GL.sRGBWrite off).
    color: wgpu::TextureView,
    /// The bytes as sRGB-encoded colors (Linear color space).
    srgb: wgpu::TextureView,
    /// Actual format of `srgb` (`format.add_srgb_suffix()` when `VIEW_FORMATS` is supported,
    /// otherwise `format` so render passes and pipelines agree on downlevel adapters).
    srgb_format: wgpu::TextureFormat,
    /// The screen's depth: one buffer for every slot of the ring, so it lasts from frame to frame
    /// as the color does.
    depth: wgpu::TextureView,
    /// That buffer's texture.
    depth_texture: wgpu::Texture,
    /// Its depth, as `CopyDepth` samples it.
    depth_sample: wgpu::TextureView,
}

impl ScreenTarget {
    fn view(&self, color_space: i32) -> (&wgpu::TextureView, wgpu::TextureFormat) {
        if color_space == 1 {
            (&self.srgb, self.srgb_format)
        } else {
            (&self.color, self.texture.format())
        }
    }
}

/// The global buffer or texture that holds the random write target at a UAV register (its number
/// follows; the managed `Graphics.SetRandomWriteTarget` sets it).
const RANDOM_WRITE_TARGET: &str = "<RandomWriteTarget>";

/// Static property names for UAV registers `0..8`, avoiding per-draw `format!` allocations.
const RANDOM_WRITE_TARGET_NAMES: [&str; 8] = [
    "<RandomWriteTarget>0",
    "<RandomWriteTarget>1",
    "<RandomWriteTarget>2",
    "<RandomWriteTarget>3",
    "<RandomWriteTarget>4",
    "<RandomWriteTarget>5",
    "<RandomWriteTarget>6",
    "<RandomWriteTarget>7",
];

fn random_write_target_register(name: &str) -> Option<usize> {
    let r: usize = name.strip_prefix(RANDOM_WRITE_TARGET)?.parse().ok()?;
    (r < RANDOM_WRITE_TARGET_NAMES.len()).then_some(r)
}

/// The latest complete frame, for the window.
#[derive(Clone)]
pub struct Presented {
    pub color: wgpu::TextureView,
    pub color_space: i32,
    pub size: (u32, u32),
    pub fixed_game_view: bool,
    /// The screen's rows are stored top-down (see `DeviceConventions::top_down`).
    pub top_down: bool,
    /// Changes with every frame (bind groups compare it).
    pub frame: u64,
    /// True when the frame was rendered by the Editor Scene View camera; false for Game View.
    pub is_scene_view: bool,
    /// Per-frame native renderer counters collected during command encoding.
    pub stats: crate::RenderStats,
    /// Which target of the ring it is.
    pub slot: usize,
}

/// Where draws go.
#[derive(Clone)]
struct Target {
    /// First color attachment (none for a depth-only render target).
    color: Option<wgpu::TextureView>,
    depth_slice: Option<u32>,
    /// A multisampled target's resolve: the texture's own view.
    resolve: Option<wgpu::TextureView>,
    samples: u32,
    depth: Option<wgpu::TextureView>,
    /// The depth buffer's format (with `depth`).
    depth_format: Option<wgpu::TextureFormat>,
    /// First color attachment's format (none for a depth-only render target).
    format: Option<wgpu::TextureFormat>,
    alpha_one: bool,
    width: u32,
    height: u32,
    /// Bound `(layer, mip)` subresource of the primary target (used by `same_target` even for
    /// depth-only targets without a color texture).
    subresource: (u32, u32),
    /// The screen of this frame (first use clears it).
    screen: bool,
    /// Stored as the screen is (the screen, or the render texture standing for it): drawn with
    /// the projection unflipped, its rows top-down where the device stores the screen so.
    screen_like: bool,
    /// Further colors (multiple render targets), at the outputs after the first.
    extra: Vec<ExtraColor>,
    /// The single-sample texture (and layer) holding what is drawn, which copies read.
    texture: Option<(wgpu::Texture, u32, u32)>,
    auto_mips: bool,
    defer_mips: Option<(wgpu::TextureFormat, wgpu::MetalPackedFormat)>,
    /// The channel bits its texture keeps of what is drawn (`owned::PACKED_*`; 0: none, the
    /// screen's case).
    packed: u8,
    /// Native Metal 16-bit packed pixel format when active on the primary color attachment.
    native_packed: wgpu::MetalPackedFormat,
    /// Precomputed pipeline-key attachment metadata (computed once per `SetTarget`).
    cached_extra_formats: [Option<wgpu::TextureFormat>; 7],
    cached_packed_formats: [wgpu::MetalPackedFormat; 8],
    any_alpha_one: bool,
    alpha_one_mask: u8,
}

/// A further color of a target.
#[derive(Clone)]
struct ExtraColor {
    color: wgpu::TextureView,
    depth_slice: Option<u32>,
    resolve: Option<wgpu::TextureView>,
    format: wgpu::TextureFormat,
    alpha_one: bool,
    texture: Option<(wgpu::Texture, u32, u32)>,
    auto_mips: bool,
    defer_mips: Option<(wgpu::TextureFormat, wgpu::MetalPackedFormat)>,
    packed: u8,
    native_packed: wgpu::MetalPackedFormat,
}

impl Target {
    fn refresh_cached_formats(&mut self) {
        let mut formats = [None; 7];
        for (slot, e) in formats.iter_mut().zip(&self.extra) {
            *slot = Some(e.format);
        }
        let mut packed = [wgpu::MetalPackedFormat::None; 8];
        packed[0] = self.native_packed;
        for (slot, e) in packed[1..].iter_mut().zip(&self.extra) {
            *slot = e.native_packed;
        }
        self.cached_extra_formats = formats;
        self.cached_packed_formats = packed;
        let mut alpha_one_mask = u8::from(self.alpha_one);
        for (i, e) in self.extra.iter().enumerate() {
            if e.alpha_one && i + 1 < 8 {
                alpha_one_mask |= 1u8 << (i + 1);
            }
        }
        self.alpha_one_mask = alpha_one_mask;
        self.any_alpha_one = alpha_one_mask != 0;
    }

    #[inline]
    fn format_key(&self) -> TargetFormatKey {
        TargetFormatKey {
            format: self.format,
            depth: self.depth_format,
            samples: self.samples,
            extra: self.cached_extra_formats,
            packed: self.cached_packed_formats,
            alpha_one_mask: self.alpha_one_mask,
        }
    }

    /// The further colors' formats, as pipeline keys carry them.
    #[inline]
    fn extra_formats(&self) -> [Option<wgpu::TextureFormat>; 7] {
        self.cached_extra_formats
    }

    /// Native Metal 16-bit packed pixel formats for color slots `0..8`.
    #[inline]
    pub(super) fn packed_formats(&self) -> [wgpu::MetalPackedFormat; 8] {
        self.cached_packed_formats
    }

    fn has_native_packed(&self) -> bool {
        self.native_packed != wgpu::MetalPackedFormat::None
            || self
                .extra
                .iter()
                .any(|e| e.native_packed != wgpu::MetalPackedFormat::None)
    }
}

struct PlannedDraw {
    bindings: DrawBindings,
    vertex: wgpu::Buffer,
    /// Section offsets of the 4 split SoA attribute streams inside `vertex`.
    vertex_sections: resources::VertexSections,
    /// 5-bit `VERTEX_STREAM_*` mask of streams declared by `pipeline`.
    vertex_stream_mask: u8,
    /// Channels 4..7, for programs that read them.
    extra: Option<wgpu::Buffer>,
    index: wgpu::Buffer,
    /// The mesh's 32-bit indices, or a buffer's 16-bit ones (`DrawIndices`).
    index_format: wgpu::IndexFormat,
    range: Range<u32>,
    base_vertex: i32,
    /// The vertex the vertex buffers are bound from, in place of a positive base vertex where
    /// `SV_VertexID` leaves the base vertex out (`DeviceConventions::vertex_id_from_draw_start`).
    first_bound_vertex: u32,
    offset: u32,
    stencil_ref: u32,
    viewport: [f32; 4],
    scissor: [u32; 4],
    /// The compiled program: its id and the frame-buffer offsets of its uniform bindings.
    program: (u32, compiled::DrawOffsets),
    /// Instances drawn (SV_InstanceID 0..n).
    instances: u32,
    first_instance: u32,
    /// Counts read on the GPU: the arguments buffer, its offset, whether indexed.
    indirect: Option<(wgpu::Buffer, u64, bool)>,
    /// A BatchRendererGroup draw's instance data window, copied into its uniform block before
    /// the draw (uniform buffer mode, [`super::dots::window`]).
    window: Option<WindowCopy>,
    /// Whether this draw's program binds a writable storage buffer (false on SRP cache hits).
    writes_buffers: bool,
}

/// What a draw plans, in its passes' order.
enum Planned {
    Draw(PlannedDraw),
    /// A `GrabPass`: the target copied into the texture, which the passes after it read.
    Grab(Copy),
    /// A texture's values converted for the pass after it (integer bits), after any grab
    /// before that pass.
    Convert(DepthCopy),
}

enum PassItem {
    /// A clear drawn over the viewport: pipeline, uniform offset, viewport.
    Clear(wgpu::RenderPipeline, u32, [f32; 4]),
    Draw(PlannedDraw),
}

/// A texture-to-texture copy.
struct Copy {
    source: wgpu::Texture,
    source_mip: u32,
    source_origin: wgpu::Origin3d,
    destination: wgpu::Texture,
    destination_mip: u32,
    destination_origin: wgpu::Origin3d,
    size: wgpu::Extent3d,
    /// Set when the color is drawn into the destination storage before copying it.
    channels: Option<ChannelCopy>,
}

impl Copy {
    /// Encodes the copy of texels from its source, which needs no repacking.
    fn encode(&self, encoder: &mut wgpu::CommandEncoder) {
        self.encode_from(encoder, (&self.source, self.source_mip, self.source_origin));
    }

    /// Encodes the copy of texels from `source` (its own, or its texels repacked), its level and
    /// origin.
    fn encode_from(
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
struct DepthCopy {
    depth: wgpu::TextureView,
    target: wgpu::TextureView,
    kind: CopyKind,
}

/// What a [`DepthCopy`] reads and writes.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum CopyKind {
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
const COPY_SAMPLE_CLASSES: usize = 4;

impl CopyKind {
    const COUNT: usize = 20;

    fn index(self) -> usize {
        self as usize
    }

    fn native_packed(self) -> wgpu::MetalPackedFormat {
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
struct ChannelCopy {
    /// The source's level (and slice), viewed as stored.
    source: wgpu::TextureView,
    size: wgpu::Extent3d,
    transfer: ChannelTransfer,
}

enum ChannelTransfer {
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
struct FramebufferDisplay {
    format: wgpu::TextureFormat,
    resize_uniform: Option<u32>,
}

#[derive(Clone, Copy, PartialEq, Eq, Hash)]
enum FramebufferTransfer {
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
enum PackedCopyPlan {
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
fn packed_copy_plan(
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

fn channel_copy_kind(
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

fn alpha_channel_copy_kind(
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
fn swapped_copy_kind(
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
fn same_storage(a: wgpu::TextureFormat, b: wgpu::TextureFormat) -> bool {
    a.remove_srgb_suffix() == b.remove_srgb_suffix()
}

/// The handles of `GrabPass` and framebuffer fetch textures: one per name, 8-bit channel order,
/// native Metal packed format and whether the source is multisampled, so a name grabbed from
/// different storages or sample counts keeps a texture for each instead of remaking one at every
/// switch. Handles count down from `handle::PLAIN_MAX`.
#[derive(Default)]
struct GrabSlots {
    by_name: HashMap<String, [Option<u64>; 10]>,
    count: u64,
}

impl GrabSlots {
    /// The handle of `name`'s texture for a source stored in `(format, packed)` with `samples` samples.
    fn handle(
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

    fn contains(&self, handle: u64) -> bool {
        handle <= handle::PLAIN_MAX && handle > handle::PLAIN_MAX - self.count
    }
}

/// Vulkan BGRA imports currently support identical physical storage. Cross-order and
/// cross-encoding copies need a conversion path; the other backends keep their existing
/// compatible-format rule.
fn raw_copy_compatible(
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
struct WindowCopy {
    source: wgpu::Buffer,
    source_offset: u64,
    /// The byte offset in the frame's uniform buffer ([`compiled::CompiledPrograms::uniform_buffer`]).
    offset: u64,
    size: u64,
}

impl WindowCopy {
    fn encode(&self, encoder: &mut wgpu::CommandEncoder, uniforms: Option<&wgpu::Buffer>) {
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

/// Maximum coalesced CPU-to-GPU staging payload accumulated in a single deferred batch before
/// forcing a submission, bounding transient upload memory on large loads or offscreen runs.
const MAX_STAGING_BATCH_BYTES: usize = 16 * 1024 * 1024;
/// Largest individual buffer upload coalesced through the shared staging buffer; larger single
/// uploads write directly via `wgpu::Queue::write_buffer` so the reusable staging buffer does not
/// grow to hold one-off giant assets.
const MAX_COALESCED_UPLOAD_BYTES: usize = 4 * 1024 * 1024;
/// Maximum queued operations in a deferred mid-frame batch before forcing a submission (bounds
/// memory for offscreen workloads that do not issue `Command::EndFrame`).
const MAX_DEFERRED_OPS: usize = 8192;
/// Maximum per-draw uniform slots in a deferred mid-frame batch before forcing a submission.
const MAX_DEFERRED_UNIFORMS: usize = 65_536;
/// Oversized reusable staging buffers above this threshold are released after idle frames.
const STAGING_HIGH_WATER_BYTES: u64 = 1024 * 1024;
/// Idle frames before an oversized reusable staging buffer is released.
const STAGING_HIGH_WATER_IDLE_FRAMES: u64 = 8;
/// Maximum pooled `Pass::items` vectors retained across frames for FIFO per-pass reuse.
const MAX_POOLED_PASS_ITEMS: usize = 32;
/// Maximum retained capacity of one pooled `Pass::items` vector (prevents one-off giant spikes).
const MAX_POOLED_PASS_ITEM_CAP: usize = 16_384;
/// Maximum retained capacity of `passes_scratch`.
const MAX_POOLED_PASSES_CAP: usize = 512;
/// Idle frames before transient feedback/repack/resolve helper GPU resources are released.
const TRANSIENT_GPU_CACHE_IDLE_FRAMES: u64 = 60;
/// Idle frames before unused GrabPass/framebuffer-fetch textures are released from VRAM.
const GRAB_TEXTURE_IDLE_FRAMES: u64 = 120;

/// A range of bytes uploaded once per submission via [`staging::StagingRing`] and copied
/// into `destination` in exact command-stream order inside the same `wgpu::CommandEncoder`.
/// A mapped `StagingRing` chunk written directly during pre-pass mesh uploads (eliminating the
/// CPU `pre_stage_uploads` -> mapped staging double-copy in `encode_frame`).
struct DirectPreStageChunk {
    chunk: staging::AcquiredChunk,
    written: u64,
}

/// A buffer copy sourced from [`UnityRenderer::pre_stage_direct_chunks`].
struct DirectPreStageCopy {
    chunk_idx: usize,
    src_offset: u64,
    destination: wgpu::Buffer,
    dst_offset: u64,
    size: u64,
}

pub(super) struct StageCopy {
    staging_offset: u64,
    destination: wgpu::Buffer,
    destination_offset: u64,
    size: u64,
}

impl StageCopy {
    pub(super) fn append(
        staging: &mut Vec<u8>,
        destination: &wgpu::Buffer,
        destination_offset: u64,
        data: &[u8],
        padded_len: usize,
    ) -> Self {
        let staging_offset = staging.len() as u64;
        staging.extend_from_slice(data);
        if padded_len > data.len() {
            staging.resize(staging.len() + (padded_len - data.len()), 0);
        }
        Self {
            staging_offset,
            destination: destination.clone(),
            destination_offset,
            size: padded_len as u64,
        }
    }

    fn encode(&self, encoder: &mut wgpu::CommandEncoder, staging: &wgpu::Buffer, base_offset: u64) {
        encoder.copy_buffer_to_buffer(
            staging,
            base_offset + self.staging_offset,
            &self.destination,
            self.destination_offset,
            self.size,
        );
    }
}

/// The work of a submission, in order.
enum Op {
    Pass(Pass),
    Copy(Copy),
    DepthCopy(DepthCopy),
    DepthBlit(DepthBlit),
    Dispatch(compute::DispatchOp),
    BufferCopy(compute::BufferCopyOp),
    /// A coalesced CPU-to-GPU buffer write copied from the submission's staging buffer in order.
    StageCopy(StageCopy),
    /// An indirect draw's arguments copied into the pooled arguments buffer before the draw,
    /// where nothing earlier in the open pass could have written them.
    IndirectArgs(ArgsCopy),
    /// A draw's instance data window, where it could not be hoisted before the draw's pass.
    Window(WindowCopy),
    Mips(
        wgpu::Texture,
        wgpu::TextureFormat,
        wgpu::MetalPackedFormat,
        u32,
    ),
    /// An asynchronous GPU buffer or texture readback copy encoded in strict command order.
    AsyncReadback(Option<readback::PendingReadback>),
}

/// An indirect draw's arguments copied on the GPU, after the work before the draw, into its
/// slot of [`IndirectArgsPool`], zeroing `startInstance` when the device's raw `SV_InstanceID`
/// starts at 0 (`!DeviceConventions::indirect_instance_id_from_start`: OpenGL Core and Metal;
/// `tests/projects/cmdbuffers` `render.indexed.startinstance.*`, `tests/projects/renderindirectwrapw`).
/// On Vulkan, raw `SV_InstanceID` includes `startInstance` (matching `UnityIndirect.cginc`'s
/// `SHADER_API_VULKAN` helpers), so the arguments are kept intact. The caller's buffer keeps its
/// arguments for the shader's `unity_IndirectDrawArgs` reads. Where `SV_VertexID` counts from the
/// draw's first vertex (`DeviceConventions::vertex_id_from_draw_start`), the base vertex (indexed)
/// or start vertex is zeroed too for programs that read no vertex inputs.
struct ArgsCopy {
    source: wgpu::Buffer,
    source_offset: u64,
    destination: wgpu::Buffer,
    destination_offset: u64,
    indexed: bool,
    zero_first_vertex: bool,
    zero_start_instance: bool,
}

impl ArgsCopy {
    fn encode(&self, encoder: &mut wgpu::CommandEncoder) {
        // Indexed: index count, instance count, first index, base vertex, start instance (20 B);
        // non-indexed: vertex count, instance count, first vertex, start instance (16 B).
        // `IndirectArgsPool::clear_used_ranges` zeroes every allocated slot once at the start of
        // the encoder, so trailing zeroed words (`start_instance` and, right before it,
        // `first_vertex` / `base_vertex`) only need to be omitted from the copy length.
        let size = if self.indexed { INDIRECT_ARGS_SLOT } else { 16 };
        let counts = size - INDIRECT_START_INSTANCE_SIZE;
        if self.zero_start_instance {
            let copy_len = if self.zero_first_vertex {
                counts - INDIRECT_FIRST_VERTEX_SIZE
            } else {
                counts
            };
            encoder.copy_buffer_to_buffer(
                &self.source,
                self.source_offset,
                &self.destination,
                self.destination_offset,
                copy_len,
            );
        } else if self.zero_first_vertex {
            let prefix = counts - INDIRECT_FIRST_VERTEX_SIZE;
            encoder.copy_buffer_to_buffer(
                &self.source,
                self.source_offset,
                &self.destination,
                self.destination_offset,
                prefix,
            );
            encoder.copy_buffer_to_buffer(
                &self.source,
                self.source_offset + counts,
                &self.destination,
                self.destination_offset + counts,
                INDIRECT_START_INSTANCE_SIZE,
            );
        } else {
            encoder.copy_buffer_to_buffer(
                &self.source,
                self.source_offset,
                &self.destination,
                self.destination_offset,
                size,
            );
        }
    }
}

/// The base vertex and first bound vertex of a direct draw whose `SV_VertexID` must read the
/// index alone (`DeviceConventions::vertex_id_from_draw_start`; a non-indexed draw's start vertex
/// is its shape's base vertex here): a program that reads no vertex inputs draws without the
/// base vertex, which moves nothing else for it; one that does binds its vertex buffers from a
/// positive base vertex inside them (`vertices`), the same vertices with ids from the index. A
/// negative base vertex, or one past the buffers, stays added to the id (unmeasured).
fn first_vertex_binding(base_vertex: i32, vertex_inputs: bool, vertices: u64) -> (i32, u32) {
    match base_vertex {
        0 => (0, 0),
        _ if !vertex_inputs => (0, 0),
        b if b > 0 && (b as u64) < vertices => (0, b as u32),
        b => (b, 0),
    }
}

/// The bytes of an indirect draw's base vertex (indexed) or start vertex argument.
const INDIRECT_FIRST_VERTEX_SIZE: u64 = 4;

/// The bytes of an indirect draw's start instance argument.
const INDIRECT_START_INSTANCE_SIZE: u64 = 4;
/// One slot of [`IndirectArgsPool`]: the indexed arguments' 20 bytes (the others use 16).
const INDIRECT_ARGS_SLOT: u64 = 20;

/// Key deduplicating sanitized indirect draw argument copies within a single submission.
type IndirectArgsCacheKey = (u64, u64, u64, bool, bool, bool);

/// The arguments buffer every indirect draw of a submission draws from, one slot each, grown by
/// doubling; slots are reused by the next submission, which the queue runs after this one.
#[derive(Default)]
struct IndirectArgsPool {
    buffer: Option<wgpu::Buffer>,
    used: u64,
    /// Smaller buffers outgrown earlier in the same submission whose used prefix still needs
    /// bulk zeroing before their `ArgsCopy`s run.
    retired_to_zero: Vec<(wgpu::Buffer, u64)>,
    /// Per-submission cache from `(args_handle, revision, offset, indexed, zero_first_vertex,
    /// zero_start_instance)` to the already-scheduled sanitized `(buffer, offset)`.
    cache: HashMap<IndirectArgsCacheKey, (wgpu::Buffer, u64)>,
}

impl IndirectArgsPool {
    /// The next slot: its buffer and byte offset.
    fn slot(&mut self, device: &wgpu::Device) -> (wgpu::Buffer, u64) {
        let offset = self.used * INDIRECT_ARGS_SLOT;
        if self
            .buffer
            .as_ref()
            .is_none_or(|b| b.size() < offset + INDIRECT_ARGS_SLOT)
        {
            if let Some(old) = self.buffer.take()
                && self.used > 0
            {
                self.retired_to_zero
                    .push((old, self.used * INDIRECT_ARGS_SLOT));
            }
            // Draws planned before keep the smaller buffer they copied into.
            let slots = (self.used + 1).next_power_of_two().max(64);
            self.buffer = Some(device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("unbound indirect args"),
                size: slots * INDIRECT_ARGS_SLOT,
                usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::INDIRECT,
                mapped_at_creation: false,
            }));
            self.used = 0;
        }
        let offset = self.used * INDIRECT_ARGS_SLOT;
        self.used += 1;
        (self.buffer.clone().unwrap(), offset)
    }

    /// Zeroes every slot allocated during this submission once at encoder start so individual
    /// `ArgsCopy`s never emit per-draw `clear_buffer` blits.
    fn clear_used_ranges(&mut self, encoder: &mut wgpu::CommandEncoder) {
        for (buf, bytes) in self.retired_to_zero.drain(..) {
            if bytes > 0 {
                encoder.clear_buffer(&buf, 0, Some(bytes));
            }
        }
        if self.used > 0
            && let Some(buf) = &self.buffer
        {
            encoder.clear_buffer(buf, 0, Some(self.used * INDIRECT_ARGS_SLOT));
        }
    }

    fn reset(&mut self) {
        self.used = 0;
        self.retired_to_zero.clear();
        self.cache.clear();
    }
}

/// A depth buffer drawn into another of its size (`CopyDepth`): each destination sample takes the
/// source's sample of its index (equal sample counts) or its only or first one.
struct DepthBlit {
    #[cfg(target_os = "linux")]
    native: Option<plugins_vulkan::DepthStencilResolve>,
    #[cfg(target_os = "linux")]
    native_after: Option<plugins_vulkan::DepthStencilResolve>,
    resolve_sample: u32,
    group: Option<wgpu::BindGroup>,
    source: wgpu::TextureView,
    /// The source's sample count (1: not multisampled).
    source_samples: u32,
    destination: wgpu::TextureView,
    /// The destination depth buffer's format.
    format: wgpu::TextureFormat,
    samples: u32,
    /// The rows are read mirrored: exactly one end is stored as the screen, whose rows a
    /// top-down device stores the other way, so the depth lands in the other end's row order
    /// (unlike `CopyTexture`, which copies the rows as stored and only counts a region's rows
    /// from the screen's top).
    flip: bool,
}

/// A render pass being built: consecutive commands on one target.
struct Pass {
    native_depth: Option<DepthBlit>,
    target: Arc<Target>,
    /// The previous frame's screen, copied into the frame's screen before the pass when it loads
    /// its color (the frame's first use of the screen).
    seed: Option<wgpu::Texture>,
    color_load: wgpu::LoadOp<wgpu::Color>,
    /// Per-attachment load ops for `target.extra` when a preceding clear-only pass was folded
    /// into one or more MRT attachments; empty means every extra attachment shares `color_load`.
    extra_color_loads: Vec<wgpu::LoadOp<wgpu::Color>>,
    /// Depth and stencil clear values; `None` loads them.
    depth_clear: Option<(f32, u32)>,
    items: Vec<PassItem>,
    /// Indirect arguments copied before the pass begins (see [`ArgsCopy`]).
    args: Vec<ArgsCopy>,
    /// Instance data windows copied before the pass begins (see [`WindowCopy`]).
    windows: Vec<WindowCopy>,
    /// A draw in the pass binds a buffer it can write: later indirect arguments may depend on
    /// it, so they are copied after the pass instead.
    writes_buffers: bool,
    /// Whether MSAA write tracking has already been marked for this pass's target.
    msaa_marked: bool,
    /// Whether the current target's depth attachment has already been marked dirty for this pass.
    depth_marked: bool,
}

/// The state commands set for those after them.
struct State {
    target: Option<Arc<Target>>,
    viewport: [f32; 4],
    /// Cached `(target_w, target_h, clamped_viewport, clamped_scissor)` for `viewport`.
    cached_viewport: Option<(u32, u32, [f32; 4], [u32; 4])>,
    view: [f32; 16],
    projection: [f32; 16],
    /// Cached `(flipped, gpu_projection)` for `projection` so consecutive draws skip recomputing
    /// `conventions.gpu_projection`.
    cached_gpu_projection: Option<(bool, [f32; 16])>,
    /// The matrices and optional explicit `[near, far]` clip planes of the last camera setup
    /// ([`commands::camera::PROPERTIES`]), for the camera built-ins; none yet: the current ones.
    camera: Option<([f32; 16], [f32; 16], Option<[f32; 2]>)>,
    overlay: bool,
    /// Front and back culling swap (`commands::camera::INVERT_CULLING`).
    invert_culling: bool,
    /// Triangles draw as lines (`commands::camera::WIREFRAME`).
    wireframe: bool,
    /// Triangles draw as points (`commands::camera::POINT_MODE`).
    point_mode: bool,
    /// sRGB targets bound from now on store colors unconverted (`NO_SRGB_WRITE`).
    no_srgb_write: bool,
    /// The OpenGL Core window framebuffer can be sRGB even in a Gamma project.
    gamma_framebuffer_srgb: bool,
    /// The global depth bias: units, slope factor (`CommandBuffer.SetGlobalDepthBias`).
    depth_bias: [f32; 2],
    gizmo_draw: bool,
    /// A renderer list's render state overrides (`RenderStateBlock`).
    state_override: Option<commands::StateOverride>,
    /// How the next draw runs (`DrawSetup`): instances, arguments buffer, offset, indexed.
    draw_setup: Option<(u32, u64, u32, bool)>,
    instance_multiplier: u32,
    /// The next draw is this instance of a mesh-instancing call (`MeshInstance`).
    mesh_instance: Option<MeshInstanceSlot>,
    /// The next draw is a BatchRendererGroup draw command's (`DotsDraw`).
    dots: Option<commands::DotsDraw>,
    /// Copied visible instance indices for `dots` so a `DotsDraw` followed by `Draw` in a later
    /// `CommandBatch` keeps its slice alive without per-draw allocation.
    dots_visible: Vec<u32>,
    /// The next draw's indices from a buffer (`DrawIndices`): buffer, index size, first, count.
    draw_indices: Option<(u64, u8, u32, u32)>,
    /// How the next draw reads its indices (`DrawShape`).
    draw_shape: Option<DrawShape>,
    /// The next draw is a hardware GPU instanced batch (`InstancedBatch`).
    instanced_batch: Option<commands::InstancedBatch>,
    /// Reusable float buffer for `instanced_batch` (keeps slice alive across batch boundaries).
    instanced_floats: Vec<f32>,
    /// Explicit index range `(first_index, index_count, base_vertex)` for the next draw (`DrawIndexRange`).
    draw_index_range: Option<(u32, u32, i32)>,
    /// Mirrors `GraphicsSettings.useScriptableRenderPipelineBatching`.
    srp_batching: bool,
}

/// A draw's place in a mesh-instancing call replayed as one draw per instance.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct MeshInstanceSlot {
    /// Its logical instance ID, and the element of the draw's arrays its scalar uniforms take.
    index: u32,
    /// The call's instance count.
    count: u32,
    /// The instances an instance multiplier adds past the call's count, IDs `index` to
    /// `index + added - 1`, drawn as one draw without instance data
    /// ([`UnityRenderer::multiplied_instances`]); 0: one of the call's own instances.
    added: u32,
    /// The added instances' winding: the call's last instance's (their matrix is zero).
    mirrored: bool,
}

/// How a draw's instances get their data, which selects its variant: none of their own, a
/// replayed mesh-instancing call's arrays, or a BatchRendererGroup draw's DOTS instancing data.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
enum InstancingMode {
    None,
    MeshReplay,
    Dots,
    GpuBatch,
}

/// The keyword a BatchRendererGroup draw compiles its material's variant with.
const DOTS_INSTANCING_KEYWORD: &str = "DOTS_INSTANCING_ON";
/// The keyword of the instancing variant (GPU instancing, mesh-instance replays).
const INSTANCING_KEYWORD: &str = "INSTANCING_ON";
/// The renderer constant a sprite shape's color reaches programs without `unity_SpriteColor` by.
const RENDERER_COLOR: &str = "_RendererColor";
/// The draw property (and byte address buffer) of a BatchRendererGroup batch's instance data.
const DOTS_INSTANCE_DATA: &str = "unity_DOTSInstanceData";

/// Pre-interned frequently checked shader property names.
struct KnownProps {
    main_tex: PropName,
    renderer_color: PropName,
    dots_instance_data: PropName,
    random_write_targets: [PropName; 8],
}

impl KnownProps {
    fn new() -> Self {
        Self {
            main_tex: main_tex_prop(),
            renderer_color: PropName::intern(RENDERER_COLOR),
            dots_instance_data: PropName::intern(DOTS_INSTANCE_DATA),
            random_write_targets: RANDOM_WRITE_TARGET_NAMES.map(PropName::intern),
        }
    }
}

/// A dynamically scaled render texture's full-size allocation, kept while it is scaled, with what
/// the renderer holds beside it: its pending automatic mips and its retained resolve.
struct FullResolution {
    gpu: GpuTexture,
    mips: Option<(wgpu::TextureFormat, wgpu::MetalPackedFormat)>,
    resolve: Option<msaa::ResolveHistory>,
}

pub(super) struct GpuContext {
    /// The adapter the device was opened on (its formats as the backend stores them).
    #[cfg_attr(not(target_os = "linux"), allow(dead_code))]
    pub(super) adapter: wgpu::Adapter,
    pub(super) device: wgpu::Device,
    pub(super) queue: wgpu::Queue,
    pub(super) pipeline_cache: Option<Arc<crate::vulkan_pipeline_cache::VulkanPipelineCache>>,
    /// The graphics device's projection, depth and target orientation (resolved at startup).
    pub(super) conventions: DeviceConventions,
    /// Whether a comparison binding may read a depth texture's stored depth where the texture's
    /// own state does not compare ([`resources::stored_depth_reads`]).
    pub(super) stored_depth_reads: bool,
    /// Whether comparing where texture state disables comparison should emit an unmeasured-device
    /// fallback warning ([`resources::warns_stored_depth_fallback`]).
    pub(super) warn_stored_depth_fallback: bool,
    /// True when the active backend is desktop OpenGL/EGL (enables scoped EGL context pinning).
    pub(super) is_gles: bool,
    /// True when the adapter supports `wgpu::DownlevelFlags::INDIRECT_EXECUTION` (draw/dispatch
    /// indirect buffers; false on downlevel adapters such as Apple2 iOS Simulator Metal).
    pub(super) indirect_execution: bool,
    /// True when the adapter supports `wgpu::DownlevelFlags::VIEW_FORMATS` (alternate sRGB views).
    pub(super) view_formats_supported: bool,
    /// Unity 6000.0 measured Vulkan comparison samplers use strict `Greater` rather than
    /// `GreaterEqual`; measured Metal (tests/projects/lighting `shadow_compare_eq`), OpenGL Core,
    /// and unmeasured release families keep `mirror_compare`.
    pub(super) vulkan_strict_shadow_compare: bool,
    /// Native plugins' shared textures and callbacks (`plugins`).
    pub(super) plugins: plugins::PluginState,
    /// The Vulkan device's plugin interface (None: plugins see OpenGL Core's, `plugins`).
    #[cfg(target_os = "linux")]
    pub(super) vulkan_plugins: Option<plugins_vulkan::VulkanPlugins>,
    /// The Metal device's plugin interface (`plugins_metal`).
    #[cfg(target_os = "macos")]
    pub(super) metal_plugins: Option<plugins_metal::MetalPlugins>,
    /// Metal hardware GPU frame timing (`metal_timing`).
    #[cfg(target_os = "macos")]
    pub(super) metal_timing: Option<metal_timing::MetalFrameTiming>,
    /// Metal command-queue handle for GPU graphics fence completion signaling.
    #[cfg(target_os = "macos")]
    pub(super) metal_fence_queue: Option<metal_timing::MetalFenceSignaler>,
    /// Non-blocking Vulkan `TIMESTAMP_QUERY` GPU frame timing (`vulkan_timing`).
    pub(super) vulkan_timing: Option<vulkan_timing::VulkanFrameTiming>,
    /// The Editor's Metal encoder over the current target exists: something was drawn into it
    /// since it was set, or a plugin's encoder was left begun, and no plugin ended it since
    /// (`plugins_metal`).
    #[cfg(target_os = "macos")]
    pub(super) plugin_target_drawn: bool,
    /// Where a Metal plugin's next encoder goes: the current target until a plugin ends the
    /// encoder, then the screen until another target is set or drawn into (`plugins_metal`).
    #[cfg(target_os = "macos")]
    pub(super) plugin_redirect: plugins_metal::Redirect,
    /// The last frame (counted from 1) whose GPU work is done: plugins' `safeFrameNumber`.
    #[cfg_attr(not(target_os = "linux"), allow(dead_code))]
    pub(super) frames_completed: Arc<std::sync::atomic::AtomicU64>,
    /// The current target's pass was drawing at a plugin event, or a plugin event ran inside it
    /// (until another command): where a Vulkan plugin event that does not care runs.
    pub(super) plugin_pass_open: bool,
    pub(super) fence_issued: u64,
    pub(super) fence_completed: Arc<std::sync::atomic::AtomicU64>,
    /// Total `submit_timed` queue submissions issued by this renderer.
    pub(super) submit_count: u64,
}

pub(super) struct ResourceTables {
    pub(super) meshes: HashMap<u64, GpuMesh>,
    pub(super) mesh_buffers: HashMap<(u64, u8), mesh_buffers::Binding>,
    pub(super) mesh_buffer_meshes: rustc_hash::FxHashSet<u64>,
    /// Reusable scratch buffer for packing mesh vertices into SoA sections without per-upload allocs.
    pub(super) mesh_build_scratch: Vec<u8>,
    /// Zeros standing in for channels 4..7 of meshes without them.
    pub(super) zero_extra: Option<wgpu::Buffer>,
    pub(super) textures: HashMap<u64, GpuTexture>,
    /// The full-size allocations of dynamically scaled render textures while they are scaled,
    /// taken again back at full size: the Manual (6000.0, Dynamic resolution) says render
    /// targets are not reallocated, a scaled one using a portion of the full-resolution one;
    /// measured: a full-size image is whole again (tests/projects/nativegfx `dynres.content.*`).
    /// Scaled images are textures of their own here.
    pub(super) full_resolution: HashMap<u64, FullResolution>,
    pub(super) texture_mip_biases: HashMap<u64, f32>,
    /// Per texture, the most top mips the quality level's mipmap limit may drop, or (true) the
    /// mips a texture without a CPU copy dropped for good (absent: none).
    pub(super) texture_mip_limits: HashMap<u64, (u32, bool)>,
    /// `QualitySettings.globalTextureMipmapLimit` ([`Command::MipmapLimit`]).
    pub(super) mipmap_limit: u32,
    pub(super) defaults: HashMap<&'static str, GpuTexture>,
    /// Default textures of other dimensions (cube, 3D, array): views by (dimension, default).
    pub(super) dim_defaults: HashMap<(unbound_shaders::TextureDim, String), wgpu::TextureView>,
    /// Far-plane depth textures (2D, cube) that unbound depth slots read.
    pub(super) depth_default: [Option<wgpu::TextureView>; 2],
    /// Integer-texel slots' defaults (zeros): signed, unsigned.
    pub(super) integer_defaults: [Option<wgpu::TextureView>; 2],
    /// [`Self::integer_array_default`]'s gray, bits and array view, by (signed, Linear color
    /// space).
    pub(super) integer_array_defaults:
        HashMap<(bool, bool), (wgpu::TextureView, wgpu::TextureView, wgpu::TextureView)>,
    pub(super) samplers: HashMap<SamplerKey, wgpu::Sampler>,
    pub(super) materials: HashMap<u64, GpuMaterial>,
    pub(super) buffers: HashMap<u64, compute::GpuBuffer>,
    /// Bound for a buffer a draw reads that nothing set: zeros.
    pub(super) empty_storage: Option<wgpu::Buffer>,
    /// QualitySettings.anisotropicFiltering: mode (0 off, 1 per texture, 2 forced), forced
    /// minimum, maximum level.
    pub(super) anisotropy: [i32; 3],
    pub(super) generation: u64,
    pub(super) readback: readback::Staging,
    pub(super) readback_hub: Arc<readback::AsyncReadbackHub>,
}

pub(super) struct ShaderAndBindingCache {
    pub(super) resolver: Resolver,
    pub(super) pipelines: Pipelines,
    pub(super) compiled: compiled::CompiledPrograms,
    /// The error shader's program, compiled on first need.
    pub(super) error_program: Option<unbound_shaders::Program>,
    pub(super) mipmaps: mipmaps::Mipmaps,
    pub(super) kernels: compute::KernelCache,
    pub(super) compute_bindings: compute::BindingCache,
    /// The pass writing a counter at a byte offset that is not a multiple of 4.
    pub(super) unaligned_count: Option<(wgpu::ComputePipeline, wgpu::BindGroupLayout)>,
    pub(super) framebuffer_resolve_layout: Option<wgpu::BindGroupLayout>,
    pub(super) framebuffer_resolve_pipelines: HashMap<
        (
            wgpu::TextureFormat,
            wgpu::MetalPackedFormat,
            FramebufferTransfer,
        ),
        wgpu::RenderPipeline,
    >,
    pub(super) framebuffer_resolve_groups: Vec<(wgpu::TextureView, bool, wgpu::BindGroup, u64)>,
    /// The pipelines (and their layouts) that copy a depth buffer into a float color texture:
    /// single-sample and multisampled.
    pub(super) depth_copy_pipelines: [Option<(wgpu::RenderPipeline, wgpu::BindGroupLayout)>;
        CopyKind::COUNT * COPY_SAMPLE_CLASSES * 2],
    /// Raw 16-bit packed word reinterpretation pipelines, by `(source_packed, destination_packed,
    /// target_format, target_native_packed)`.
    pub(super) packed_bits_pipelines: HashMap<
        (u8, u8, wgpu::TextureFormat, wgpu::MetalPackedFormat),
        (wgpu::RenderPipeline, wgpu::BindGroupLayout),
    >,
    /// The `CopyDepth` pipelines, by (source multisampled, destination samples, per sample,
    /// format, resolve sample, rows mirrored).
    pub(super) depth_blit_pipelines: HashMap<
        (bool, u32, bool, wgpu::TextureFormat, u32, bool),
        (wgpu::RenderPipeline, wgpu::BindGroupLayout),
    >,
    /// Integer copies of float textures that integer slots read, by texture and signedness.
    pub(super) bit_views: HashMap<(u64, bool), (u32, u32, wgpu::TextureView)>,
    /// Main-texture bind groups of render targets' depth elements, by texture and color space,
    /// with the texture's generation they were made at (apart from its color's).
    pub(super) depth_main_groups: HashMap<(u64, usize), (u64, wgpu::BindGroup)>,
    /// Cached program texture bind groups (group 1), keyed by program, color space, and resolved
    /// slot handles/generations/defaults; evicted on texture/sampler/anisotropy changes and
    /// retired after idle frames.
    pub(super) program_texture_groups: hashbrown::HashMap<TextureGroupKey, (u64, wgpu::BindGroup)>,
    /// Cached program storage-buffer bind groups (group 3), keyed by program and resolved buffer
    /// handles; value is `(last_frame, missing_warned, bind_group)`. Evicted on buffer
    /// release/recreation and retired after idle frames.
    pub(super) program_buffer_groups:
        hashbrown::HashMap<BufferGroupKey, (u64, bool, wgpu::BindGroup)>,
    /// Per-program fast storage-buffer bind group cache for read-only programs without overrides.
    pub(super) fast_buffer_bgs: rustc_hash::FxHashMap<u32, FastBufferBindGroup>,
    /// Monotonic epoch bumped on any texture/sampler/anisotropy/eviction change invalidating
    /// material fast-path texture bind groups.
    pub(super) texture_group_epoch: u64,
    /// Monotonic epoch bumped whenever any buffer is released or recreated.
    pub(super) buffer_group_epoch: u64,
}

pub(super) struct RenderTargetState {
    /// The screen's ring of targets and the one this frame draws into.
    pub(super) screens: [Option<ScreenTarget>; 4],
    pub(super) screen_slot: usize,
    pub(super) prev_screen_slot: Option<usize>,
    pub(super) last_scene_slot: Option<usize>,
    pub(super) last_game_slot: Option<usize>,
    pub(super) screen_size: (u32, u32),
    /// The screen has been drawn into this frame.
    pub(super) screen_touched: bool,
    /// The current unflushed pending batch contains a pass targeting the screen.
    pub(super) screen_in_pending_batch: bool,
    /// The render texture standing for the screen while a screen camera draws (0: none).
    pub(super) screen_stand_in: u64,
    /// The current target's color and depth handles (`SetTarget`).
    pub(super) target_handles: (u64, u64),
    /// Extra MRT color handles currently bound alongside `target_handles`.
    pub(super) target_extra_handles: Vec<u64>,
    /// Monotonic counter bumped whenever the active render target changes (`drawn_into` check).
    pub(super) target_generation: u64,
    /// Snapshot of state under which `self.state.target` was last resolved so redundant
    /// `SetTarget` commands to the same target skip re-resolution and `camera_revision` churn.
    pub(super) target_resolved_generation: u64,
    pub(super) target_resolved_color_space: i32,
    pub(super) target_resolved_no_srgb_write: bool,
    pub(super) target_resolved_gamma_framebuffer_srgb: bool,
    pub(super) target_resolved_screen_slot: usize,
    pub(super) target_resolved_screen_size: (u32, u32),
    pub(super) target_resolved_stand_in: u64,
    /// `(batch_id, target_generation)` already marked by [`Self::mark_active_target_textures`].
    pub(super) active_target_marked: (u64, u64),
    pub(super) pending_mips: HashMap<wgpu::Texture, (wgpu::TextureFormat, wgpu::MetalPackedFormat)>,
    /// Packed targets drawn into since their texels were last packed (`mark_packed`): by
    /// texture, mip and layer, their size and kind.
    pub(super) pending_packed: HashMap<(wgpu::Texture, u32, u32), (wgpu::Extent3d, CopyKind)>,
    pub(super) resolve_history: HashMap<wgpu::Texture, msaa::ResolveHistory>,
    pub(super) resolve_targets: msaa::ResolveTargets,
    pub(super) framebuffer_dirty: bool,
    /// The render target with a depth copy being drawn into (a depth-only one, or one whose depth
    /// element draws sample), tracked so plugins can flush its depth copy when needed.
    pub(super) depth_target: Option<u64>,
    /// [`Self::repack_texture`]'s textures and views, oldest first, with last-used frame.
    pub(super) repack_textures: Vec<(RepackTexture, u64)>,
    /// The copy each such texture is sampled through, by handle, with last-used frame.
    pub(super) feedback_copies: HashMap<u64, (wgpu::Texture, wgpu::MetalPackedFormat, u64)>,
    /// `GrabPass` textures by name and storage, and the named ones grabbed in this camera's
    /// render.
    pub(super) grabs: GrabSlots,
    /// Last frame each grab texture handle was touched (for idle VRAM eviction).
    pub(super) grab_last_frame: HashMap<u64, u64>,
    pub(super) grabbed: HashSet<String>,
    pub(super) color_space: i32,
    /// Pipeline-level default `unity_RenderingLayer.x` bitmask (`0` Built-in RP, `1` SRP).
    pub(super) default_rendering_layer: u32,
}

pub(super) struct DrawBatchAndStagingState {
    /// Unsubmitted GPU operations accumulated across mid-frame `execute` and resource `apply`
    /// calls until `Command::EndFrame` or a genuine synchronization/hazard boundary. Also keeps
    /// consecutive draws into native Metal 16-bit packed targets in one render pass encoder
    /// (`tests/projects/samplerstates`).
    pub(super) deferred_passes: Vec<Op>,
    /// Recycled `Vec<Op>` backing each submission to avoid per-frame reallocation.
    pub(super) passes_scratch: Vec<Op>,
    /// FIFO pool of cleared `Pass::items` vectors reused across frames so pass `i` keeps its capacity.
    pub(super) pass_item_pool: VecDeque<Vec<PassItem>>,
    pub(super) deferred_open: bool,
    /// Coalesced CPU-to-GPU buffer upload bytes uploaded once per `encode()` and copied into
    /// destination buffers via `Op::StageCopy` for in-batch buffer-write hazards.
    pub(super) staging_uploads: Vec<u8>,
    /// Coalesced pre-pass CPU-to-GPU buffer upload bytes (non-hazard buffer/counter writes and
    /// compute shader uniform blocks) copied at the top of `encode()`'s `CommandEncoder`.
    pub(super) pre_stage_uploads: Vec<u8>,
    /// Pre-pass copies referencing [`Self::pre_stage_uploads`].
    pub(super) pre_stage_copies: Vec<StageCopy>,
    /// Directly mapped staging chunks for zero-double-copy mesh uploads.
    pub(super) pre_stage_direct_chunks: Vec<DirectPreStageChunk>,
    /// Pre-pass copies referencing [`Self::pre_stage_direct_chunks`].
    pub(super) pre_stage_direct_copies: Vec<DirectPreStageCopy>,
    /// Total bytes written across [`Self::pre_stage_direct_chunks`] in the current batch.
    pub(super) pre_stage_direct_bytes: usize,
    /// Buffer handles written by pending [`Self::pre_stage_copies`] so oversized direct writes
    /// flush ahead of them to preserve exact command-stream order.
    pub(super) pre_stage_buffer_handles: rustc_hash::FxHashSet<u64>,
    /// Reusable `MAP_WRITE | COPY_SRC` staging ring backing all per-submission uploads.
    pub(super) staging_ring: staging::StagingRing,
    /// Last frame where staging upload scratch exceeded [`STAGING_HIGH_WATER_BYTES`].
    pub(super) staging_high_water_frame: u64,
    /// Mesh handles referenced by unsubmitted ops in `deferred_passes`.
    pub(super) pending_mesh_handles: rustc_hash::FxHashSet<u64>,
    pub(super) last_pending_mesh: u64,
    /// Texture handles referenced by unsubmitted ops in `deferred_passes`.
    pub(super) pending_texture_handles: rustc_hash::FxHashSet<u64>,
    /// Underlying GPU texture storages referenced by deferred `Op::Mips` / `Op::Copy` /
    /// `auto_mips` passes (covers cross-batch `pending_mips` and MSAA resolve drains).
    pub(super) pending_texture_storage: rustc_hash::FxHashSet<wgpu::Texture>,
    /// Buffer handles referenced by unsubmitted ops in `deferred_passes`.
    pub(super) pending_buffer_handles: rustc_hash::FxHashSet<u64>,
    /// Depth copies the dispatch being planned needs updated before it.
    pub(super) dispatch_fills: Vec<u64>,
    /// Copies the pass being planned needs before it (integer copies of its textures).
    pub(super) pre_draw: Vec<DepthCopy>,
    /// Copies of the textures the draw being planned samples while it draws into them
    /// ([`Self::feedback_view`]), made before it.
    pub(super) pre_copies: Vec<Copy>,
    /// Render targets whose depth element the draw being planned samples, and whether their depth
    /// copy must be brought up to date before it (made just now, or the current target's).
    pub(super) depth_reads: HashMap<u64, bool>,
    /// Reusable scratch buffers for zero-allocation bind group cache lookups and draw planning.
    pub(super) texture_slot_scratch: Vec<TextureSlotKey>,
    pub(super) texture_override_scratch: Vec<usize>,
    pub(super) buffer_slot_scratch: Vec<BufferSlotKey>,
    pub(super) planned_scratch: Vec<Planned>,
    /// Reusable per-draw scratch buffer of `(pass_index, source)` (0=forward, 1=all, 2=explicit_all).
    pub(super) pass_indices_scratch: Vec<(usize, u8)>,
    /// Reusable override scratch buffer for GPU instanced fallback replay with per-instance props.
    pub(super) instanced_fallback_overrides: Vec<(PropName, owned::PropertyValue)>,
    /// Per-batch 1-entry cache of `scan_draw_properties` keyed by `draw.properties` arena range
    /// `(start, len)`, invalidated at the start of each `execute()` call.
    pub(super) last_prop_summary: Option<((u32, u32), DrawPropertySummary)>,
    /// Monotonic counter bumped on each `reset_pending_batch` for once-per-batch texture marking.
    pub(super) batch_id: u64,
    pub(super) draw_buffer: Option<wgpu::Buffer>,
    /// Monotonic generation incremented whenever `draw_buffer` is allocated or resized.
    pub(super) draw_buffer_gen: u64,
    pub(super) indirect_args: IndirectArgsPool,
    pub(super) draw_bind_group: Option<wgpu::BindGroup>,
    pub(super) uniforms: Vec<DrawUniform>,
    /// Cached offset of the white `[1.0; 4]` per-draw color uniform slot for the current batch.
    pub(super) white_draw_uniform: Option<u32>,
    /// Deduplicated non-white per-draw color uniform slots for compiled draws in the current batch.
    pub(super) draw_color_uniforms: rustc_hash::FxHashMap<[u32; 4], u32>,
}

pub(super) struct ShaderGlobalState {
    /// Pre-interned frequently checked property names.
    pub(super) known_props: KnownProps,
    /// Global shader properties and keywords (`Shader.SetGlobal*`, `Shader.EnableKeyword`).
    pub(super) globals: Arc<Vec<(PropName, owned::PropertyValue)>>,
    /// Where each global property is (rebuilt when the list grows or shrinks).
    pub(super) globals_index: owned::NameIndex,
    /// Monotonic revision incremented whenever `globals` changes.
    pub(super) globals_revision: u64,
    /// `globals_revision` at which `globals_index` was last refreshed.
    pub(super) globals_index_revision: u64,
    /// Monotonic revision incremented only when a global `PropertyValue::Texture` changes.
    pub(super) global_textures_revision: u64,
    /// Global `PropertyValue::Buffer` entries mirrored from `globals` for O(1) constant/storage
    /// buffer lookups without scanning all globals.
    pub(super) global_buffers: rustc_hash::FxHashMap<PropName, u64>,
    /// Monotonic revision incremented only when a global `PropertyValue::Buffer` changes.
    pub(super) global_buffers_revision: u64,
    /// Number of live `GpuBuffer`s with CPU shadow storage (`buffer::CONSTANT`).
    pub(super) shadow_buffer_count: usize,
    /// True when at least one buffer currently bound in `global_buffers` has CPU shadow storage.
    pub(super) has_global_shadow_buffer: bool,
    /// Active random-write render texture handles bound at UAV registers `0..8` (0 when unbound
    /// or holding a buffer), mirrored from `globals` to keep per-draw checks allocation-free.
    pub(super) uav_textures: [u64; 8],
    pub(super) keywords: Vec<PropName>,
    /// Reusable scratch buffer for sorting active global keywords before cache lookup.
    pub(super) keyword_scratch: Vec<PropName>,
    /// An id of the global keyword set (equal sets, equal ids): what variants are cached by.
    pub(super) keyword_set: u32,
    pub(super) keyword_sets: rustc_hash::FxHashMap<Vec<PropName>, u32>,
    /// The `LightMode` tags of tagged-pass draws (renderer lists) and their interned set id.
    pub(super) pass_tags: Vec<PropName>,
    pub(super) pass_tags_id: u32,
    pub(super) pass_tags_sets: rustc_hash::FxHashMap<Vec<PropName>, u32>,
    /// Monotonic revision bumped whenever camera matrices, target size/flip, or frame time changes.
    pub(super) camera_revision: u64,
    /// Bit pattern of the last frame time observed by `execute()` for `camera_revision`.
    pub(super) last_camera_time_bits: u32,
}

pub(super) struct FramePresentationAndTelemetry {
    pub(super) frame_number: u64,
    pub(super) presented: Arc<Mutex<Option<Presented>>>,
    pub(super) presented_scene: Option<Arc<Mutex<Option<Presented>>>>,
    pub(super) presented_game: Option<Arc<Mutex<Option<Presented>>>>,
    pub(super) fixed_game_view: bool,
    pub(super) frame_is_scene_view: bool,
    pub(super) frame_stats: crate::RenderStats,
    pub(super) frame_started: Instant,
    pub(super) started: Instant,
    pub(super) warned: rustc_hash::FxHashSet<WarnKey>,
    /// Whether the instances an instance multiplier adds to mesh instancing were warned of
    /// (`multiplied_instances`), and those it does not add past a native batch.
    pub(super) multiplied_instances_warned: bool,
    pub(super) multiplied_past_batch_warned: bool,
    pub(super) traced_frames: u64,
}

pub struct UnityRenderer {
    pub(super) gpu: GpuContext,
    pub(super) resources: ResourceTables,
    pub(super) shaders: ShaderAndBindingCache,
    pub(super) targets: RenderTargetState,
    pub(super) batch: DrawBatchAndStagingState,
    pub(super) shader_state: ShaderGlobalState,
    pub(super) frame: FramePresentationAndTelemetry,
    pub(super) state: State,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub(super) enum WarnKind {
    ExternalIndices,
    Feedback,
    IntAsFloat,
    DrawCount,
    DrawUavTex,
    DrawBuf,
    DepthElementSlot,
    StoredDepthCompare,
    MultisampledSlot,
    IntegerSlot,
    IntSign,
    FeedbackDim,
    DepthElementMissing,
    DepthElementNone,
    DepthElementLayers,
    CopyDepth,
    StandInMixed,
    RtMissing,
    RtSub,
    RtDepthOnly,
    RtNoAttachment,
    PackedFormat,
    Mips,
    StandInExtra,
    MrtSize,
    DrawNoTarget,
    ArgsMissing,
    ArgsRange,
    IndirectUnsupported,
    MeshInstanceLayout,
    MeshInstanceCapacity,
    MeshMissing,
    SubmeshRange,
    MaterialMissing,
    ShaderPassError,
    ShaderPassMissing,
    DotsUnsupported,
    OutputsFormat,
    FetchLacks,
    FetchSlot,
    FramebufferResolve,
    CopyMissing,
    CopyDepthOnly,
    CopyPacked,
    CopyRgb16,
    CopyFormat,
    CopySlice,
    CopyBlocks,
    ReadDepthOnly,
    NoCounter,
    UnknownBuffer,
    CopyBufMissing,
    CopyBufSelf,
    CopyBufRange,
    CopyCountRange,
    BufAlign,
    KernelConstant,
    KernelCount,
    KernelBuf,
    KernelMultisampled,
    KernelDepthArray,
    KernelDepth,
    KernelInt,
    KernelIntDim,
    KernelTex,
    KernelUav,
    KernelUavDim,
    KernelArgs,
    PluginShare,
    PluginNull,
    PluginContext,
    PluginScreen,
    PluginTargetNone,
    PluginTarget,
    PluginUpdateFormat,
    PluginUpdateBpp,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub(super) enum WarnKey {
    Tag(WarnKind),
    One(WarnKind, u64),
    Two(WarnKind, u64, u64),
    Three(WarnKind, u64, u64, u64),
    Six(WarnKind, u64, u64, u64, u64, u64, u64),
    Format(WarnKind, wgpu::TextureFormat),
    Named(WarnKind, u64, PropName),
    NamedPair(WarnKind, u64, PropName, u64),
    NamedTwo(WarnKind, PropName, PropName),
    NamedTwoHandle(WarnKind, PropName, PropName, u64),
    NamedIdx(WarnKind, PropName, u64, u64),
    NamedFormat(WarnKind, PropName, u64, Option<wgpu::TextureFormat>),
}

impl UnityRenderer {
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        adapter: wgpu::Adapter,
        device: wgpu::Device,
        queue: wgpu::Queue,
        resolver: Resolver,
        mut compiled: compiled::CompiledPrograms,
        presented: Arc<Mutex<Option<Presented>>>,
        conventions: DeviceConventions,
        rendering_measured: bool,
        pipeline_cache: Option<Arc<crate::vulkan_pipeline_cache::VulkanPipelineCache>>,
    ) -> Self {
        let adapter_info = adapter.get_info();
        compiled.set_worker_gpu_create_allowed(adapter_info.backend != wgpu::Backend::Gl);
        let vulkan_timing = vulkan_timing::VulkanFrameTiming::new(&device, &queue, &adapter_info);
        let pipelines = Pipelines::new(&device, pipeline_cache.clone());
        let mipmaps = mipmaps::Mipmaps::with_pipeline_cache(pipeline_cache.clone());
        let defaults = resources::default_textures(&device, &queue);
        let readback_hub = readback::AsyncReadbackHub::new(device.clone());
        let downlevel = adapter.get_downlevel_capabilities().flags;
        let indirect_execution = downlevel.contains(wgpu::DownlevelFlags::INDIRECT_EXECUTION);
        let view_formats_supported = downlevel.contains(wgpu::DownlevelFlags::VIEW_FORMATS);
        #[cfg(target_os = "linux")]
        let vulkan_plugins = (unbound_graphics::current_device()
            == unbound_compat::GraphicsDevice::Vulkan)
            .then(|| plugins_vulkan::VulkanPlugins::new(&device, &queue))
            .flatten();
        #[cfg(target_os = "macos")]
        let metal_plugins = (unbound_graphics::current_device()
            == unbound_compat::GraphicsDevice::Metal)
            .then(|| plugins_metal::MetalPlugins::new(&device, &queue))
            .flatten();
        #[cfg(target_os = "macos")]
        let metal_timing = (unbound_graphics::current_device()
            == unbound_compat::GraphicsDevice::Metal)
            .then(|| metal_timing::MetalFrameTiming::new(&device, &queue))
            .flatten();
        #[cfg(target_os = "macos")]
        let metal_fence_queue = metal_timing::MetalFenceSignaler::new(&queue);
        UnityRenderer {
            gpu: GpuContext {
                adapter,
                device,
                queue,
                pipeline_cache,
                conventions,
                stored_depth_reads: resources::stored_depth_reads(&adapter_info),
                warn_stored_depth_fallback: resources::warns_stored_depth_fallback(&adapter_info),
                is_gles: adapter_info.backend == wgpu::Backend::Gl,
                indirect_execution,
                view_formats_supported,
                vulkan_strict_shadow_compare: rendering_measured
                    && unbound_graphics::current_device() == unbound_compat::GraphicsDevice::Vulkan,
                plugins: Default::default(),
                #[cfg(target_os = "linux")]
                vulkan_plugins,
                #[cfg(target_os = "macos")]
                metal_plugins,
                #[cfg(target_os = "macos")]
                metal_timing,
                #[cfg(target_os = "macos")]
                metal_fence_queue,
                vulkan_timing,
                #[cfg(target_os = "macos")]
                plugin_target_drawn: false,
                #[cfg(target_os = "macos")]
                plugin_redirect: Default::default(),
                frames_completed: Default::default(),
                plugin_pass_open: false,
                fence_issued: 0,
                fence_completed: Arc::new(std::sync::atomic::AtomicU64::new(0)),
                submit_count: 0,
            },
            resources: ResourceTables {
                meshes: HashMap::default(),
                mesh_buffers: HashMap::default(),
                mesh_buffer_meshes: Default::default(),
                mesh_build_scratch: Vec::new(),
                zero_extra: None,
                textures: HashMap::default(),
                full_resolution: HashMap::default(),
                texture_mip_biases: HashMap::default(),
                texture_mip_limits: HashMap::default(),
                mipmap_limit: 0,
                defaults: defaults.into_iter().collect(),
                dim_defaults: HashMap::default(),
                depth_default: [None, None],
                integer_defaults: [None, None],
                integer_array_defaults: HashMap::default(),
                samplers: HashMap::default(),
                materials: HashMap::default(),
                buffers: HashMap::default(),
                empty_storage: None,
                anisotropy: [1, 9, 16],
                generation: 1,
                readback: Default::default(),
                readback_hub,
            },
            shaders: ShaderAndBindingCache {
                resolver,
                pipelines,
                compiled,
                error_program: None,
                mipmaps,
                kernels: Default::default(),
                compute_bindings: Default::default(),
                unaligned_count: None,
                framebuffer_resolve_layout: None,
                framebuffer_resolve_pipelines: Default::default(),
                framebuffer_resolve_groups: Vec::new(),
                depth_copy_pipelines: std::array::from_fn(|_| None),
                packed_bits_pipelines: HashMap::default(),
                depth_blit_pipelines: HashMap::default(),
                bit_views: HashMap::default(),
                depth_main_groups: HashMap::default(),
                program_texture_groups: Default::default(),
                program_buffer_groups: Default::default(),
                fast_buffer_bgs: Default::default(),
                texture_group_epoch: 1,
                buffer_group_epoch: 1,
            },
            targets: RenderTargetState {
                screens: [None, None, None, None],
                screen_slot: 0,
                prev_screen_slot: None,
                last_scene_slot: None,
                last_game_slot: None,
                screen_size: (1, 1),
                screen_touched: false,
                screen_in_pending_batch: false,
                screen_stand_in: 0,
                target_handles: (0, 0),
                target_extra_handles: Vec::new(),
                target_generation: 1,
                target_resolved_generation: 0,
                target_resolved_color_space: -1,
                target_resolved_no_srgb_write: false,
                target_resolved_gamma_framebuffer_srgb: false,
                target_resolved_screen_slot: usize::MAX,
                target_resolved_screen_size: (0, 0),
                target_resolved_stand_in: u64::MAX,
                active_target_marked: (0, 0),
                pending_mips: Default::default(),
                pending_packed: Default::default(),
                resolve_history: Default::default(),
                resolve_targets: Default::default(),
                framebuffer_dirty: true,
                depth_target: None,
                repack_textures: Vec::new(),
                feedback_copies: HashMap::default(),
                grabs: GrabSlots::default(),
                grab_last_frame: HashMap::default(),
                grabbed: HashSet::default(),
                color_space: 0,
                default_rendering_layer: 1,
            },
            batch: DrawBatchAndStagingState {
                deferred_passes: Vec::new(),
                passes_scratch: Vec::new(),
                pass_item_pool: VecDeque::new(),
                deferred_open: false,
                staging_uploads: Vec::new(),
                pre_stage_uploads: Vec::new(),
                pre_stage_copies: Vec::new(),
                pre_stage_direct_chunks: Vec::new(),
                pre_stage_direct_copies: Vec::new(),
                pre_stage_direct_bytes: 0,
                pre_stage_buffer_handles: Default::default(),
                staging_ring: Default::default(),
                staging_high_water_frame: 0,
                pending_mesh_handles: Default::default(),
                last_pending_mesh: 0,
                pending_texture_handles: Default::default(),
                pending_texture_storage: Default::default(),
                pending_buffer_handles: Default::default(),
                dispatch_fills: Vec::new(),
                pre_draw: Vec::new(),
                pre_copies: Vec::new(),
                depth_reads: HashMap::default(),
                texture_slot_scratch: Vec::new(),
                texture_override_scratch: Vec::new(),
                buffer_slot_scratch: Vec::new(),
                planned_scratch: Vec::new(),
                pass_indices_scratch: Vec::new(),
                instanced_fallback_overrides: Vec::new(),
                last_prop_summary: None,
                batch_id: 1,
                draw_buffer: None,
                draw_buffer_gen: 0,
                indirect_args: IndirectArgsPool::default(),
                draw_bind_group: None,
                uniforms: Vec::new(),
                white_draw_uniform: None,
                draw_color_uniforms: Default::default(),
            },
            shader_state: ShaderGlobalState {
                known_props: KnownProps::new(),
                globals: Arc::new(Vec::new()),
                globals_index: Default::default(),
                globals_revision: 0,
                globals_index_revision: u64::MAX,
                global_textures_revision: 0,
                global_buffers: Default::default(),
                global_buffers_revision: 0,
                shadow_buffer_count: 0,
                has_global_shadow_buffer: false,
                uav_textures: [0; 8],
                keywords: Vec::new(),
                keyword_scratch: Vec::new(),
                keyword_set: 0,
                keyword_sets: Default::default(),
                pass_tags: Vec::new(),
                pass_tags_id: 0,
                pass_tags_sets: Default::default(),
                camera_revision: 1,
                last_camera_time_bits: u32::MAX,
            },
            frame: FramePresentationAndTelemetry {
                frame_number: 0,
                presented,
                presented_scene: None,
                presented_game: None,
                fixed_game_view: false,
                frame_is_scene_view: false,
                frame_stats: crate::RenderStats::default(),
                frame_started: Instant::now(),
                started: Instant::now(),
                warned: Default::default(),
                multiplied_instances_warned: false,
                multiplied_past_batch_warned: false,
                traced_frames: 0,
            },
            state: State {
                target: None,
                viewport: [0.0; 4],
                cached_viewport: None,
                view: IDENTITY,
                projection: IDENTITY,
                cached_gpu_projection: None,
                camera: None,
                overlay: false,
                invert_culling: false,
                wireframe: false,
                point_mode: false,
                no_srgb_write: false,
                gamma_framebuffer_srgb: false,
                depth_bias: [0.0; 2],
                gizmo_draw: false,
                state_override: None,
                draw_setup: None,
                instance_multiplier: 1,
                mesh_instance: None,
                dots: None,
                dots_visible: Vec::new(),
                draw_indices: None,
                draw_shape: None,
                instanced_batch: None,
                instanced_floats: Vec::new(),
                draw_index_range: None,
                srp_batching: false,
            },
        }
    }

    /// Attaches separate Scene View and Game View presented slots for multi-viewport editors.
    pub fn with_viewport_slots(
        mut self,
        presented_scene: Arc<Mutex<Option<Presented>>>,
        presented_game: Arc<Mutex<Option<Presented>>>,
    ) -> Self {
        self.frame.presented_scene = Some(presented_scene);
        self.frame.presented_game = Some(presented_game);
        self
    }

    /// A buffer of at least `size` zero bytes, for channels 4..7 of meshes without them.
    fn zero_extra(&mut self, size: u64) -> wgpu::Buffer {
        zero_extra_parts(&self.gpu.device, &mut self.resources.zero_extra, size)
    }

    /// Puts a texture's new storage in place of `previous` (its texture and sampler): what
    /// referred to the previous texture is released, the new one's mips and resolve history
    /// prepared. `packet` describes it.
    fn install_texture(
        &mut self,
        handle: u64,
        mut gpu: GpuTexture,
        previous: Option<(wgpu::Texture, SamplerKey)>,
        packet: &owned::Texture,
    ) {
        let device = self.gpu.device.clone();
        if let Some((previous, sampler)) = &previous {
            self.evict_texture_groups(handle);
            if *sampler != gpu.sampler_key {
                self.shaders.compute_bindings.release_sampler(&gpu.texture);
            }
            if *previous != gpu.texture {
                self.plugin_texture_replaced(handle, &gpu.texture);
                if !self.storage_held(previous) {
                    self.shaders.compute_bindings.release_texture(previous);
                    self.shaders.mipmaps.release(previous);
                    self.targets.pending_mips.remove(previous);
                    self.targets
                        .pending_packed
                        .retain(|(t, _, _), _| *t != *previous);
                    self.release_resolve_history(previous);
                }
                self.shaders.bit_views.retain(|(h, _), _| *h != handle);
                self.shaders
                    .depth_main_groups
                    .retain(|(h, _), _| *h != handle);
                self.targets.feedback_copies.remove(&handle);
            }
        }
        self.prepare_resolve_history(&gpu, packet.retain_resolve, packet.dimension);
        #[cfg(target_os = "linux")]
        if let Some(plugins) = self.gpu.vulkan_plugins.as_mut() {
            plugins.release_depth_resolve(handle);
        }
        #[cfg(target_os = "linux")]
        if let Some(plugins) = self.gpu.vulkan_plugins.as_mut()
            && let (Some(source), Some(destination)) = (&gpu.depth, &gpu.native_depth)
            && source.texture().format().has_stencil_aspect()
        {
            if plugins.prepare_depth_resolve(
                &self.gpu.adapter,
                &device,
                handle,
                source,
                &destination.view,
                self.frame.frame_number + 1,
            ) {
                // Establish wgpu's initialization state before raw publication or plugin writes.
                let mut encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
                    label: Some("unbound native depth initialization"),
                });
                for view in [source, &destination.view] {
                    drop(encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                        label: Some("unbound native depth initialization"),
                        color_attachments: &[],
                        depth_stencil_attachment: Some(wgpu::RenderPassDepthStencilAttachment {
                            view,
                            depth_ops: Some(wgpu::Operations {
                                load: wgpu::LoadOp::Load,
                                store: wgpu::StoreOp::Store,
                            }),
                            stencil_ops: Some(wgpu::Operations {
                                load: wgpu::LoadOp::Load,
                                store: wgpu::StoreOp::Store,
                            }),
                        }),
                        ..Default::default()
                    }));
                }
                self.gpu.queue.submit([encoder.finish()]);
            } else {
                tracing::warn!(
                    "Unbound: Vulkan depth/stencil publication requires matching 2D attachments and sample-zero depth/stencil resolve support; stencil publication is unsupported on this device"
                );
            }
        }
        if let Some(resolve) = &mut gpu.native_depth {
            if resolve.group.is_none() {
                let (_, layout) = self.depth_blit_pipeline(
                    true,
                    1,
                    false,
                    resolve.view.texture().format(),
                    self.gpu.conventions.depth_resolve_sample(gpu.samples),
                    false,
                );
                resolve.group = Some(device.create_bind_group(&wgpu::BindGroupDescriptor {
                    label: Some("unbound native depth resolve"),
                    layout: &layout,
                    entries: &[wgpu::BindGroupEntry {
                        binding: 0,
                        resource: wgpu::BindingResource::TextureView(
                            gpu.depth_msaa.as_ref().expect("multisampled depth"),
                        ),
                    }],
                }));
            }
        }
        gpu.set_mip_base(self.mip_base(handle));
        self.resources.textures.insert(handle, gpu);
    }

    fn warn_once(&mut self, key: WarnKey, message: impl FnOnce() -> String) {
        if self.frame.warned.insert(key) {
            tracing::warn!("{}", message());
        }
    }

    /// The buffer a draw's external indices are read from (`DrawIndices`, render protocols 8 and
    /// 10): `count` indices of `size` bytes from `first`, drawn with the base vertex of `shape` (a
    /// `DrawShape`'s, else 0; an indirect draw's arguments give their own). None, warned once,
    /// when the planned draws cannot read them safely ([`external_index_refusal`]): the draw is
    /// skipped.
    fn external_indices(
        &mut self,
        (handle, size, first, count): (u64, u8, u32, u32),
        shape: DrawShape,
        planned: &[Planned],
    ) -> Option<wgpu::Buffer> {
        let buffer = self
            .resources
            .buffers
            .get(&handle)
            .map(|b| (b.buffer.clone(), b.size));
        let draws: Vec<DrawInputs> = planned
            .iter()
            .filter_map(|p| match p {
                Planned::Draw(d) => Some(DrawInputs {
                    vertex_inputs: self.shaders.compiled.reads_vertex_inputs(d.program.0),
                    indirect: d.indirect.is_some(),
                    vertex_bytes: u64::from(d.vertex_sections.vertices)
                        * size_of::<resources::Vertex>() as u64,
                    extra_bytes: d.extra.as_ref().map(wgpu::Buffer::size),
                }),
                _ => None,
            })
            .collect();
        let source = buffer
            .as_ref()
            .map(|(b, size)| (*size, b.usage().contains(wgpu::BufferUsages::INDEX)));
        if let Some(why) =
            external_index_refusal(source, (size, first, count), shape.base_vertex, &draws)
        {
            self.warn_once(
                WarnKey::Named(WarnKind::ExternalIndices, handle, PropName::intern(why)),
                || {
                    format!(
                        "a draw's {}-bit indices from buffer {handle}: {why}; skipped",
                        size * 8
                    )
                },
            );
            return None;
        }
        buffer.map(|(b, _)| b)
    }

    fn mark_pending_texture(&mut self, raw: u64) {
        if raw == 0 || raw == commands::NO_TEXTURE {
            return;
        }
        let plain = handle::split(raw).0;
        if plain != 0 {
            self.batch.pending_texture_handles.insert(plain);
        }
    }

    fn mark_active_target_textures(&mut self) {
        let key = (self.batch.batch_id, self.targets.target_generation);
        if self.targets.active_target_marked == key {
            return;
        }
        self.targets.active_target_marked = key;
        let (c, d) = self.targets.target_handles;
        self.mark_pending_texture(c);
        self.mark_pending_texture(d);
        for i in 0..self.targets.target_extra_handles.len() {
            let h = self.targets.target_extra_handles[i];
            self.mark_pending_texture(h);
        }
    }

    #[inline]
    fn sync_msaa_targets(&mut self, target: Option<&Target>, passes: &mut Vec<Op>) {
        if self.targets.resolve_history.is_empty()
            && self.targets.resolve_targets.iter().all(Option::is_none)
        {
            return;
        }
        let next = self.msaa_targets(target);
        self.switch_msaa_targets(next, passes);
    }

    #[inline]
    fn mark_msaa_written_if_needed(&mut self, target: &Target) {
        if !self.targets.resolve_history.is_empty() {
            self.mark_msaa_written(target);
        }
    }

    fn has_pending_work(&self) -> bool {
        !self.batch.deferred_passes.is_empty()
            || !self.batch.pre_stage_copies.is_empty()
            || !self.batch.pre_stage_direct_copies.is_empty()
    }

    fn exceeds_pending_budget(&self, passes: &[Op]) -> bool {
        passes.len() >= MAX_DEFERRED_OPS
            || self.batch.uniforms.len() >= MAX_DEFERRED_UNIFORMS
            || self.batch.pre_stage_uploads.len()
                + self.batch.pre_stage_direct_bytes
                + self.batch.staging_uploads.len()
                >= MAX_STAGING_BATCH_BYTES
    }

    fn reset_pending_batch(&mut self) {
        self.batch.batch_id = self.batch.batch_id.wrapping_add(1).max(1);
        self.targets.screen_in_pending_batch = false;
        self.batch.uniforms.clear();
        self.batch.white_draw_uniform = None;
        self.batch.draw_color_uniforms.clear();
        self.shaders.compute_bindings.begin();
        self.shaders.compiled.begin_frame();
        self.batch.staging_uploads.clear();
        self.batch.pre_stage_uploads.clear();
        self.batch.pre_stage_copies.clear();
        for dc in self.batch.pre_stage_direct_chunks.drain(..) {
            self.batch.staging_ring.return_mapped_unused(dc.chunk);
        }
        self.batch.pre_stage_direct_copies.clear();
        self.batch.pre_stage_direct_bytes = 0;
        self.batch.pre_stage_buffer_handles.clear();
        self.batch.pending_mesh_handles.clear();
        self.batch.last_pending_mesh = 0;
        self.batch.pending_texture_handles.clear();
        self.batch.pending_texture_storage.clear();
        self.batch.pending_buffer_handles.clear();
    }

    fn texture_storage_pending(&self, handle: u64) -> bool {
        self.resources
            .textures
            .get(&handle)
            .is_some_and(|t| self.batch.pending_texture_storage.contains(&t.texture))
            || self
                .resources
                .full_resolution
                .get(&handle)
                .is_some_and(|f| self.batch.pending_texture_storage.contains(&f.gpu.texture))
    }

    fn texture_upload_needs_flush(&self, handle: u64) -> bool {
        #[cfg(target_os = "linux")]
        let vulkan_shared = self
            .gpu
            .vulkan_plugins
            .as_ref()
            .is_some_and(|p| p.has_shared(handle));
        #[cfg(not(target_os = "linux"))]
        let vulkan_shared = false;
        #[cfg(target_os = "macos")]
        let metal_shared = self
            .gpu
            .metal_plugins
            .as_ref()
            .is_some_and(|p| p.has_shared(handle));
        #[cfg(not(target_os = "macos"))]
        let metal_shared = false;
        self.batch.pending_texture_handles.contains(&handle)
            || self.texture_storage_pending(handle)
            || self.targets.target_handles.0 == handle
            || self.targets.target_handles.1 == handle
            || self.targets.target_extra_handles.contains(&handle)
            || self.targets.depth_target == Some(handle)
            || self.gpu.plugins.has_shared(handle)
            || vulkan_shared
            || metal_shared
    }

    /// Encodes and submits any unsubmitted deferred passes.
    pub fn flush_deferred(&mut self) {
        if !self.has_pending_work() {
            return;
        }
        let mut passes = std::mem::take(&mut self.batch.deferred_passes);
        self.batch.deferred_open = false;
        self.process_packed(&mut passes);
        self.encode(passes);
        self.reset_pending_batch();
    }

    fn last_pass_is_native_packed(passes: &[Op]) -> bool {
        matches!(passes.last(), Some(Op::Pass(pass)) if pass.target.has_native_packed())
    }

    fn upload_needs_flush(&self, upload: &Upload) -> bool {
        if !self.has_pending_work() {
            return false;
        }
        match upload {
            Upload::UpdateMaterial(_, _)
            | Upload::ReleaseMaterial(_)
            | Upload::ReleaseMesh(_)
            | Upload::TextureMipBias(_, _)
            | Upload::TextureMipLimit(_, _, _)
            | Upload::TextureSampler(_, _) => false,
            Upload::UploadMesh(handle, _) | Upload::UploadMeshDeformed { handle, .. } => {
                self.batch.pending_mesh_handles.contains(handle)
            }
            Upload::UploadTexture(handle, _) | Upload::ReleaseTexture(handle) => {
                self.texture_upload_needs_flush(*handle)
            }
        }
    }

    /// Applies a resource change.
    pub fn apply(&mut self, upload: Upload) {
        if self.upload_needs_flush(&upload) {
            self.flush_deferred();
        }
        if self.gpu.is_gles {
            let device = self.gpu.device.clone();
            crate::gl_interop::deferring_forgets(|| {
                device.with_gles_context_pinned(|| self.apply_inner(upload))
            });
        } else {
            self.apply_inner(upload);
        }
    }

    /// Uploads mesh buffer bytes without transient `wgpu` staging buffer allocations:
    /// - When creating/growing a buffer, maps it at creation and copies directly.
    /// - When updating an existing buffer up to `MAX_COALESCED_UPLOAD_BYTES` within the current
    ///   batch's `MAX_STAGING_BATCH_BYTES` budget, coalesces the upload into `pre_stage_uploads` /
    ///   `pre_stage_copies` so the reusable [`staging::StagingRing`] carries it on the next
    ///   submission (zero per-frame `MTLBuffer` / `IOGPUResourceCreate` syscalls for dynamic
    ///   skinned and particle meshes).
    /// - Falls back to [`resources::write_buffer`] only when an oversized reused buffer exceeds the
    ///   staging budget, discarding any earlier pending staged copy targeting the same buffer so
    ///   the direct write cannot be overwritten on submission.
    /// Streams `data` directly into a mapped [`staging::StagingRing`] chunk for `buffer` at
    /// `dst_offset`, eliminating the intermediate `pre_stage_uploads` copy in `encode_frame`.
    /// Returns `false` if the write exceeds staging budgets or cannot acquire a mapped chunk.
    fn stage_direct_write(&mut self, buffer: &wgpu::Buffer, dst_offset: u64, data: &[u8]) -> bool {
        let len = data.len();
        if len == 0 {
            return true;
        }
        let aligned = len.next_multiple_of(4);
        let staged_bytes = self.batch.pre_stage_uploads.len()
            + self.batch.pre_stage_direct_bytes
            + self.batch.staging_uploads.len();
        if aligned > MAX_COALESCED_UPLOAD_BYTES || staged_bytes + aligned > MAX_STAGING_BATCH_BYTES
        {
            return false;
        }
        let aligned_u64 = aligned as u64;
        let end_dst = dst_offset + aligned_u64;
        // Drop any earlier staged copy whose destination range is fully overwritten by this write.
        self.batch.pre_stage_direct_copies.retain(|c| {
            !(c.destination == *buffer
                && c.dst_offset >= dst_offset
                && c.dst_offset + c.size <= end_dst)
        });
        self.batch.pre_stage_copies.retain(|c| {
            !(c.destination == *buffer
                && c.destination_offset >= dst_offset
                && c.destination_offset + c.size <= end_dst)
        });
        let need_new_chunk = self
            .batch
            .pre_stage_direct_chunks
            .last()
            .is_none_or(|c| c.chunk.buffer.size().saturating_sub(c.written) < aligned_u64);
        if need_new_chunk {
            let req = aligned_u64.max(256 * 1024);
            let Some(chunk) =
                self.batch
                    .staging_ring
                    .acquire(&self.gpu.device, req, self.frame.frame_number)
            else {
                return false;
            };
            self.batch
                .pre_stage_direct_chunks
                .push(DirectPreStageChunk { chunk, written: 0 });
        }
        let chunk_idx = self.batch.pre_stage_direct_chunks.len() - 1;
        let dc = &mut self.batch.pre_stage_direct_chunks[chunk_idx];
        let src_offset = dc.written;
        let Ok(mut mapped) = dc
            .chunk
            .buffer
            .slice(src_offset..src_offset + aligned_u64)
            .get_mapped_range_mut()
        else {
            return false;
        };
        mapped.slice(..len).copy_from_slice(data);
        if aligned > len {
            mapped.slice(len..aligned).fill(0);
        }
        drop(mapped);
        dc.written += aligned_u64;
        self.batch.pre_stage_direct_bytes += aligned;
        self.batch.pre_stage_direct_copies.push(DirectPreStageCopy {
            chunk_idx,
            src_offset,
            destination: buffer.clone(),
            dst_offset,
            size: aligned_u64,
        });
        true
    }

    fn write_mesh_buffer(
        &mut self,
        existing: Option<wgpu::Buffer>,
        data: &[u8],
        usage: wgpu::BufferUsages,
        label: &str,
    ) -> wgpu::Buffer {
        let size = (data.len() as u64).max(16).next_multiple_of(4);
        match existing {
            Some(buffer) if buffer.size() >= size => {
                if !data.is_empty() {
                    if self.stage_direct_write(&buffer, 0, data) {
                        return buffer;
                    }
                    // Drop any superseded pre-stage copy targeting this exact mesh buffer so
                    // repeated uploads within one batch neither double-copy nor overwrite a
                    // fallback `queue.write_buffer`.
                    self.batch
                        .pre_stage_copies
                        .retain(|c| c.destination != buffer);
                    self.batch
                        .pre_stage_direct_copies
                        .retain(|c| c.destination != buffer);
                    return resources::write_buffer(
                        &self.gpu.device,
                        &self.gpu.queue,
                        Some(buffer),
                        data,
                        usage,
                        label,
                    );
                }
                buffer
            }
            _ => {
                let alloc_size = size.next_power_of_two();
                let buffer = self.gpu.device.create_buffer(&wgpu::BufferDescriptor {
                    label: Some(label),
                    size: alloc_size,
                    usage: usage | wgpu::BufferUsages::COPY_DST,
                    mapped_at_creation: !data.is_empty(),
                });
                if !data.is_empty() {
                    let copy_len = data.len();
                    let padded = copy_len.next_multiple_of(4);
                    {
                        let mut mapped = buffer
                            .slice(0..padded as u64)
                            .get_mapped_range_mut()
                            .expect("buffer created mapped_at_creation");
                        mapped.slice(..copy_len).copy_from_slice(data);
                        if padded > copy_len {
                            mapped.slice(copy_len..padded).fill(0);
                        }
                    }
                    buffer.unmap();
                }
                buffer
            }
        }
    }

    fn fallback_write_partial_mesh_buffer(&mut self, buf: &wgpu::Buffer, offset: u64, data: &[u8]) {
        let end = offset + data.len().next_multiple_of(4) as u64;
        let has_partial_overlap = self.batch.pre_stage_copies.iter().any(|c| {
            c.destination == *buf
                && c.destination_offset < end
                && c.destination_offset + c.size > offset
                && (c.destination_offset < offset || c.destination_offset + c.size > end)
        }) || self.batch.pre_stage_direct_copies.iter().any(|c| {
            c.destination == *buf
                && c.dst_offset < end
                && c.dst_offset + c.size > offset
                && (c.dst_offset < offset || c.dst_offset + c.size > end)
        });
        if has_partial_overlap {
            // An earlier staged copy extends outside `[offset, end)` (for example a full
            // `UploadMesh` covering UV/color streams); flush it before `queue.write_buffer`.
            self.flush_deferred();
        } else {
            self.batch.pre_stage_copies.retain(|c| {
                !(c.destination == *buf
                    && c.destination_offset >= offset
                    && c.destination_offset + c.size <= end)
            });
            self.batch.pre_stage_direct_copies.retain(|c| {
                !(c.destination == *buf && c.dst_offset >= offset && c.dst_offset + c.size <= end)
            });
        }
        self.gpu.queue.write_buffer(buf, offset, data);
    }

    fn apply_inner(&mut self, upload: Upload) {
        let device = self.gpu.device.clone();
        match upload {
            Upload::UploadMeshDeformed {
                handle,
                positions,
                normals,
                tangents,
            } => {
                let n = positions.len();
                let target = self.resources.meshes.get(&handle).and_then(|m| {
                    if m.sections.vertices == n as u32 && m.vertex.size() >= m.sections.total_bytes
                    {
                        Some((m.vertex.clone(), m.sections))
                    } else {
                        None
                    }
                });
                if let Some((vertex_buf, sections)) = target {
                    if n > 0 {
                        const _: () = assert!(
                            size_of::<crate::protocol::Vector3>()
                                == size_of::<resources::PositionVertex>()
                        );
                        let pos_bytes = n * size_of::<resources::PositionVertex>();
                        // SAFETY: `Vector3` is `#[repr(C)] { x: f32, y: f32, z: f32 }`, layout-identical
                        // to `PositionVertex { position: [f32; 3] }`.
                        let pos_slice: &[u8] = unsafe {
                            std::slice::from_raw_parts(positions.as_ptr().cast::<u8>(), pos_bytes)
                        };
                        if !self.stage_direct_write(&vertex_buf, 0, pos_slice) {
                            self.fallback_write_partial_mesh_buffer(&vertex_buf, 0, pos_slice);
                        }
                        let nt_bytes = n * size_of::<resources::NormalTangentVertex>();
                        let mut scratch = std::mem::take(&mut self.resources.mesh_build_scratch);
                        scratch.resize(nt_bytes, 0);
                        resources::write_normal_tangent_section(
                            n,
                            &normals,
                            &tangents,
                            &mut scratch[..nt_bytes],
                        );
                        if !self.stage_direct_write(
                            &vertex_buf,
                            sections.nt_offset,
                            &scratch[..nt_bytes],
                        ) {
                            self.fallback_write_partial_mesh_buffer(
                                &vertex_buf,
                                sections.nt_offset,
                                &scratch[..nt_bytes],
                            );
                        }
                        if scratch.capacity() > MAX_COALESCED_UPLOAD_BYTES {
                            scratch = Vec::new();
                        }
                        self.resources.mesh_build_scratch = scratch;
                    }
                    self.invalidate_mesh_buffers(handle, true);
                }
            }
            Upload::UploadMesh(handle, mesh) => {
                let mut scratch = std::mem::take(&mut self.resources.mesh_build_scratch);
                let (sections, indices, submeshes) = resources::build_mesh_soa(&mesh, &mut scratch);
                let extra_vertices = resources::build_extra(&mesh);
                let old = self.resources.meshes.remove(&handle);
                let (old_vertex, old_extra, old_index) = match old {
                    Some(m) => (Some(m.vertex), m.extra, Some(m.index)),
                    None => (None, None, None),
                };
                let extra = extra_vertices.map(|e| {
                    self.write_mesh_buffer(
                        old_extra,
                        bytemuck::cast_slice(&e),
                        wgpu::BufferUsages::VERTEX | wgpu::BufferUsages::STORAGE,
                        "unbound extra vertices",
                    )
                });
                let vertex = self.write_mesh_buffer(
                    old_vertex,
                    &scratch,
                    wgpu::BufferUsages::VERTEX | wgpu::BufferUsages::STORAGE,
                    "unbound vertices",
                );
                if scratch.capacity() > MAX_COALESCED_UPLOAD_BYTES {
                    scratch = Vec::new();
                }
                self.resources.mesh_build_scratch = scratch;
                let keep_gpu_indices = self.mesh_has_gpu_indices(handle)
                    && old_index
                        .as_ref()
                        .is_some_and(|buffer| buffer.size() >= (indices.len() as u64 * 4).max(16));
                self.invalidate_mesh_buffers(handle, keep_gpu_indices);
                let index = if keep_gpu_indices {
                    old_index.unwrap()
                } else {
                    self.write_mesh_buffer(
                        old_index,
                        bytemuck::cast_slice(&indices),
                        wgpu::BufferUsages::INDEX | wgpu::BufferUsages::STORAGE,
                        "unbound indices",
                    )
                };
                self.resources.meshes.insert(
                    handle,
                    GpuMesh {
                        vertex,
                        sections,
                        extra,
                        index,
                        submeshes,
                    },
                );
            }
            Upload::ReleaseMesh(handle) => {
                self.resources.meshes.remove(&handle);
                for slot in 0..4 {
                    self.resources.mesh_buffers.remove(&(handle, slot));
                }
                self.resources.mesh_buffer_meshes.remove(&handle);
            }
            Upload::UploadTexture(handle, mut texture) => {
                // Stored in the screen's channel order only where the screen is blue first.
                texture.screen_order &= self.gpu.conventions.screen_bgra;
                self.resources.generation += 1;
                let mut old = self.resources.textures.remove(&handle);
                let previous = old
                    .as_ref()
                    .map(|gpu| (gpu.texture.clone(), gpu.sampler_key));
                let size = (texture.width.max(1) as u32, texture.height.max(1) as u32);
                let mut restored = None;
                if let (Some(logical), Some(full)) = (texture.logical, &old)
                    && size != logical
                    && (full.width, full.height) == logical
                {
                    // Scaled from its full size: that allocation is kept, the scaled one new,
                    // its samples published first if it is still the bound target.
                    let gpu = old.take().expect("matched");
                    self.publish_resolve_now(&gpu.texture);
                    let kept = FullResolution {
                        mips: self.targets.pending_mips.get(&gpu.texture).copied(),
                        resolve: self.targets.resolve_history.remove(&gpu.texture),
                        gpu,
                    };
                    self.resources.full_resolution.insert(handle, kept);
                } else if let Some(full) = self.resources.full_resolution.remove(&handle) {
                    if (full.gpu.width, full.gpu.height) == size {
                        // At its full size again (the factors may still round up to it): the
                        // kept allocation, whose shape the upload checks.
                        restored = Some((full.gpu.texture.clone(), full.mips, full.resolve));
                        old = Some(full.gpu);
                    } else if texture.logical.is_some() {
                        // Scaled to another size: still kept.
                        self.resources.full_resolution.insert(handle, full);
                    }
                }
                let gpu = resources::upload_texture_with_packed(
                    &device,
                    &self.gpu.queue,
                    old,
                    &texture,
                    self.resources.generation,
                    self.gpu.conventions.native_metal_packed,
                    &mut |desc| device.create_texture(desc),
                );
                // What it had when it was scaled, if it is the one kept: its pending automatic
                // mips and its retained resolve (a multisampled texture's published image).
                if let Some((_, mips, resolve)) =
                    restored.filter(|(kept, _, _)| *kept == gpu.texture)
                {
                    if let Some(format) = mips {
                        self.targets
                            .pending_mips
                            .insert(gpu.texture.clone(), format);
                    }
                    if let Some(resolve) = resolve {
                        self.targets
                            .resolve_history
                            .insert(gpu.texture.clone(), resolve);
                    }
                }
                self.install_texture(handle, gpu, previous, &texture);
            }
            Upload::ReleaseTexture(handle) => {
                #[cfg(target_os = "linux")]
                self.restore_external_vulkan(handle);
                self.resources.generation += 1;
                // Before the plugins forget it: an external texture's storage stays its source's.
                if let Some(texture) = self.resources.textures.remove(&handle)
                    && !self.storage_held(&texture.texture)
                {
                    self.shaders
                        .compute_bindings
                        .release_texture(&texture.texture);
                    self.shaders.mipmaps.release(&texture.texture);
                    self.targets.pending_mips.remove(&texture.texture);
                    self.targets
                        .pending_packed
                        .retain(|(t, _, _), _| *t != texture.texture);
                    self.release_resolve_history(&texture.texture);
                }
                self.release_plugin_texture(handle);
                self.resources.texture_mip_biases.remove(&handle);
                self.resources.texture_mip_limits.remove(&handle);
                self.shaders.bit_views.retain(|(h, _), _| *h != handle);
                self.shaders
                    .depth_main_groups
                    .retain(|(h, _), _| *h != handle);
                self.targets.feedback_copies.remove(&handle);
                self.targets.grab_last_frame.remove(&handle);
                self.resources.full_resolution.remove(&handle);
                self.evict_texture_groups(handle);
            }
            Upload::TextureMipBias(handle, bias) => {
                self.resources.texture_mip_biases.insert(handle, bias);
                self.evict_texture_groups(handle);
                if let Some(texture) = self.resources.textures.get_mut(&handle) {
                    self.resources.generation += 1;
                    let bias = if bias == 0.0 || !self.gpu.conventions.mip_bias {
                        0
                    } else {
                        bias.to_bits()
                    };
                    if texture.sampler_key.lod_bias_bits != bias {
                        self.shaders
                            .compute_bindings
                            .release_sampler(&texture.texture);
                        texture.sampler_key.lod_bias_bits = bias;
                    }
                    texture.generation = self.resources.generation;
                    texture.bind_groups = [None, None];
                }
            }
            Upload::TextureMipLimit(handle, max_drop, fixed) => {
                if max_drop == 0 {
                    self.resources.texture_mip_limits.remove(&handle);
                } else {
                    self.resources
                        .texture_mip_limits
                        .insert(handle, (max_drop, fixed));
                }
                self.apply_mip_base(handle);
            }
            Upload::TextureSampler(handle, [filter, wrap_u, wrap_v, wrap_w, aniso]) => {
                self.evict_texture_groups(handle);
                if let Some(texture) = self.resources.textures.get_mut(&handle) {
                    self.resources.generation += 1;
                    if (
                        texture.sampler_key.filter,
                        texture.sampler_key.wrap_u,
                        texture.sampler_key.wrap_v,
                        texture.sampler_key.wrap_w,
                        texture.sampler_key.aniso,
                    ) != (filter, wrap_u, wrap_v, wrap_w, aniso)
                    {
                        self.shaders
                            .compute_bindings
                            .release_sampler(&texture.texture);
                    }
                    texture.sampler_key.filter = filter;
                    texture.sampler_key.wrap_u = wrap_u;
                    texture.sampler_key.wrap_v = wrap_v;
                    texture.sampler_key.wrap_w = wrap_w;
                    texture.sampler_key.aniso = aniso;
                    texture.generation = self.resources.generation;
                    texture.bind_groups = [None, None];
                }
            }
            Upload::UpdateMaterial(handle, material) => {
                if let Some(existing) = self.resources.materials.get_mut(&handle)
                    && existing.resolved.material.shader == material.shader
                {
                    existing.update_same_shader(material);
                } else {
                    let resolved = self.shaders.resolver.resolve(&material);
                    self.resources
                        .materials
                        .insert(handle, GpuMaterial::new(resolved));
                }
            }
            Upload::ReleaseMaterial(handle) => {
                self.resources.materials.remove(&handle);
            }
        }
    }

    /// The top mips a texture drops: the quality level's limit, at most the texture's own; a
    /// fixed count whatever the limit.
    fn mip_base(&self, handle: u64) -> u32 {
        self.resources
            .texture_mip_limits
            .get(&handle)
            .map_or(0, |&(max, fixed)| {
                if fixed {
                    max
                } else {
                    max.min(self.resources.mipmap_limit)
                }
            })
    }

    /// Makes a texture's sampled views start at its [`Self::mip_base`]; the bind groups holding
    /// its old views are dropped.
    fn apply_mip_base(&mut self, handle: u64) {
        let base = self.mip_base(handle);
        let Some(texture) = self.resources.textures.get_mut(&handle) else {
            return;
        };
        if texture.set_mip_base(base) {
            self.resources.generation += 1;
            texture.generation = self.resources.generation;
            let storage = texture.texture.clone();
            self.shaders.compute_bindings.release_texture(&storage);
            self.evict_texture_groups(handle);
        }
    }

    /// Drops cached program texture bind groups referencing `handle`.
    fn evict_texture_groups(&mut self, handle: u64) {
        self.shaders.texture_group_epoch = self.shaders.texture_group_epoch.wrapping_add(1).max(1);
        self.shaders.program_texture_groups.retain(|key, _| {
            !key.slots
                .iter()
                .any(|slot| handle::split(slot.raw).0 == handle)
        });
        for mat in self.resources.materials.values_mut() {
            mat.fast_texture_bgs
                .retain(|_, entry| !entry.bound_handles.contains(&handle));
            for slot in &mut mat.srp_cache {
                if slot.as_deref().is_some_and(|c| {
                    !c.can_cross_batch || c.bound_texture_handles.contains(&handle)
                }) {
                    *slot = None;
                }
            }
        }
        self.shaders.program_buffer_groups.retain(|key, _| {
            !key.slots
                .iter()
                .any(|slot| slot.texture && slot.handle == handle)
        });
    }

    /// Drops cached program storage-buffer bind groups referencing `handle`.
    pub(super) fn evict_buffer_groups(&mut self, handle: u64) {
        self.shaders.buffer_group_epoch = self.shaders.buffer_group_epoch.wrapping_add(1).max(1);
        self.shaders
            .fast_buffer_bgs
            .retain(|_, entry| !entry.bound_handles.contains(&handle));
        for mat in self.resources.materials.values_mut() {
            for slot in &mut mat.srp_cache {
                if slot.as_deref().is_some_and(|c| {
                    c.bindings.buffers.is_some()
                        && (!c.can_cross_batch || c.bound_buffer_handles.contains(&handle))
                }) {
                    *slot = None;
                }
            }
        }
        self.shaders.program_buffer_groups.retain(|key, _| {
            !key.slots
                .iter()
                .any(|slot| !slot.texture && slot.handle == handle)
        });
    }

    /// A texture's anisotropic level under the global setting.
    fn effective_aniso(&self, level: i32) -> i32 {
        effective_aniso(self.resources.anisotropy, level)
    }

    /// A texture's mip bias (`Texture.mipMapBias`) as the bits of its sampler key: the
    /// sampler's own LOD bias, which keeps implicit and explicit gradients. Each device's
    /// backend has its Editor's anisotropic transition as it is (tests/projects/samplerbias,
    /// both devices). None where the device ignores the bias (`DeviceConventions::mip_bias`).
    fn sampler_lod_bias(&self, handle: u64) -> u32 {
        let bias = self
            .resources
            .texture_mip_biases
            .get(&handle)
            .copied()
            .unwrap_or(0.0);
        if bias == 0.0 || !self.gpu.conventions.mip_bias {
            0
        } else {
            bias.to_bits()
        }
    }

    fn sampler(&mut self, key: SamplerKey) -> wgpu::Sampler {
        let device = &self.gpu.device;
        let reversed_z = self.gpu.conventions.reversed_z;
        let strict = self.gpu.vulkan_strict_shadow_compare;
        // Bias can change continuously. Bind groups own these samplers; keeping every bias
        // in this renderer cache would prevent their release. HAL deduplicates live samplers.
        if key.lod_bias_bits != 0 {
            return resources::create_sampler(device, key, reversed_z, strict);
        }
        self.resources
            .samplers
            .entry(key)
            .or_insert_with(|| resources::create_sampler(device, key, reversed_z, strict))
            .clone()
    }

    /// Whether the current target draws into the texture `t` (stored at `handle`): its color, a
    /// further color, or, a depth-only target, its depth.
    #[inline]
    fn drawn_into_entry(&self, handle: u64, t: &GpuTexture) -> bool {
        let Some(target) = &self.state.target else {
            return false;
        };
        // A depth-only target draws into its depth, with no color texture to compare.
        if t.depth_only && self.targets.target_handles.0 == handle {
            return true;
        }
        if target
            .texture
            .as_ref()
            .is_some_and(|(x, ..)| *x == t.texture)
        {
            return true;
        }
        target
            .extra
            .iter()
            .any(|e| e.texture.as_ref().is_some_and(|(x, ..)| *x == t.texture))
    }

    /// Whether the current target draws into a texture (its color or a further color).
    fn drawn_into(&self, handle: u64) -> bool {
        let Some(t) = self.resources.textures.get(&handle) else {
            return false;
        };
        self.drawn_into_entry(handle, t)
    }

    /// The view a draw samples a texture it draws into through: a copy made right before the
    /// draw (sampling the texture itself would read and write it in one pass, which the device
    /// refuses), so the draw reads what the texture held before it, as the Editor does
    /// (OpenGLCore, 6000.0.71f1: tests/projects/textureformats `feedback.*`). None, warned
    /// once, for a layered or depth-only texture, whose slot then reads its default.
    fn feedback_view(&mut self, handle: u64, space: i32) -> Option<wgpu::TextureView> {
        let t = self.resources.textures.get(&handle)?;
        if t.layers > 1 || t.volume || t.format == 5 {
            self.warn_once(WarnKey::One(WarnKind::Feedback, handle), || {
                format!("a draw samples the layered or depth-only render texture {handle} it draws into: the slot reads its default")
            });
            return None;
        }
        let (source, srgb, native_packed, alpha_only) = (
            t.texture.clone(),
            t.srgb_view.is_some(),
            t.native_packed,
            t.alpha_only,
        );
        // The copy's sRGB view takes the source's channel order (a screen camera's stand-in is
        // stored blue first where the screen is).
        let srgb_format = source.format().add_srgb_suffix();
        let fits = self
            .targets
            .feedback_copies
            .get(&handle)
            .is_some_and(|(c, p, _)| {
                c.size() == source.size()
                    && c.format() == source.format()
                    && c.mip_level_count() == source.mip_level_count()
                    && *p == native_packed
            });
        if !fits {
            let srgb_formats = [srgb_format];
            let allow_srgb = srgb && self.gpu.view_formats_supported;
            let desc = wgpu::TextureDescriptor {
                label: Some("unbound feedback copy"),
                size: source.size(),
                mip_level_count: source.mip_level_count(),
                sample_count: 1,
                dimension: wgpu::TextureDimension::D2,
                format: source.format(),
                usage: wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::COPY_DST,
                view_formats: if allow_srgb { &srgb_formats } else { &[] },
            };
            let copy = if native_packed != wgpu::MetalPackedFormat::None {
                self.gpu
                    .device
                    .create_texture_metal_packed(&desc, native_packed)
                    .unwrap_or_else(|| self.gpu.device.create_texture(&desc))
            } else {
                self.gpu.device.create_texture(&desc)
            };
            self.targets
                .feedback_copies
                .insert(handle, (copy, native_packed, self.frame.frame_number));
        } else if let Some(entry) = self.targets.feedback_copies.get_mut(&handle) {
            entry.2 = self.frame.frame_number;
        }
        let copy = self.targets.feedback_copies[&handle].0.clone();
        for mip in 0..source.mip_level_count() {
            self.batch.pre_copies.push(Copy {
                channels: None,
                source: source.clone(),
                source_mip: mip,
                source_origin: wgpu::Origin3d::ZERO,
                destination: copy.clone(),
                destination_mip: mip,
                destination_origin: wgpu::Origin3d::ZERO,
                size: source
                    .size()
                    .mip_level_size(mip, wgpu::TextureDimension::D2),
            });
        }
        Some(resources::create_sampled_view(
            &copy,
            wgpu::TextureViewDescriptor {
                format: (srgb && self.gpu.view_formats_supported && space == 1)
                    .then_some(srgb_format),
                ..Default::default()
            },
            alpha_only,
        ))
    }

    /// Whether a float slot cannot read a texture: an integer one, which it reads as its default
    /// (warned once; Unity leaves what it reads undefined).
    fn unreadable_as_float(&mut self, handle: u64, name: &str) -> bool {
        let integer = self
            .resources
            .textures
            .get(&handle)
            .is_some_and(|t| resources::is_integer(t.texture.format()));
        if integer {
            let name = name.to_string();
            self.warn_once(
                WarnKey::Named(WarnKind::IntAsFloat, handle, PropName::intern(&name)),
                || {
                format!("texture `{name}` samples floats from the integer render texture {handle}: it reads its default")
            });
        }
        integer
    }

    fn texture_or_default(&self, handle: u64, default: &str) -> &GpuTexture {
        self.resources.textures.get(&handle).unwrap_or_else(|| {
            self.resources
                .defaults
                .get(default)
                .unwrap_or_else(|| &self.resources.defaults["white"])
        })
    }

    /// The main-texture bind group of a texture handle (or default), cached on the texture; a
    /// depth element's (render protocol 6) reads the texture's depth copy.
    fn main_bind_group(
        &mut self,
        handle: u64,
        default: &str,
        space: i32,
    ) -> (wgpu::BindGroup, bool) {
        let slot = space.clamp(0, 1) as usize;
        let (base, depth_element) = handle::split(handle);
        if !depth_element
            && self
                .resources
                .textures
                .get(&base)
                .is_some_and(|t| t.format == 5 && t.native_depth.is_some())
        {
            self.depth_element_view(base);
        }
        if depth_element {
            self.fill_depth_copy(base);
            let Some(view) = self.depth_element_view(base) else {
                return self.main_bind_group(0, default, space);
            };
            let t = &self.resources.textures[&base];
            let generation = t.generation;
            if let Some((g, bg)) = self.shaders.depth_main_groups.get(&(base, slot))
                && *g == generation
            {
                return (bg.clone(), false);
            }
            let mut key = t.sampler_key;
            key.aniso = self.effective_aniso(key.aniso);
            key.lod_bias_bits = self.sampler_lod_bias(base);
            let sampler = self.sampler(key);
            let bg = self
                .gpu
                .device
                .create_bind_group(&wgpu::BindGroupDescriptor {
                    label: Some("unbound main texture depth element"),
                    layout: &self.shaders.pipelines.texture_layout,
                    entries: &[
                        wgpu::BindGroupEntry {
                            binding: 0,
                            resource: wgpu::BindingResource::TextureView(&view),
                        },
                        wgpu::BindGroupEntry {
                            binding: 1,
                            resource: wgpu::BindingResource::Sampler(&sampler),
                        },
                    ],
                });
            self.shaders
                .depth_main_groups
                .insert((base, slot), (generation, bg.clone()));
            return (bg, false);
        }
        // The legacy slot is a 2D texture: a cube `_MainTex` (Hidden/CubeBlur, Hidden/CubeCopy)
        // reaches its shader through the named binding only.
        if self
            .resources
            .textures
            .get(&handle)
            .is_some_and(|t| t.cube || t.cube_array)
            || self.unreadable_as_float(handle, "_MainTex")
        {
            return self.main_bind_group(0, default, space);
        }
        if self.drawn_into(handle) {
            let Some(view) = self.feedback_view(handle, space) else {
                return self.main_bind_group(0, default, space);
            };
            let t = &self.resources.textures[&handle];
            let (mut key, alpha_only) = (t.sampler_key, t.alpha_only);
            key.aniso = self.effective_aniso(key.aniso);
            key.lod_bias_bits = self.sampler_lod_bias(handle);
            let sampler = self.sampler(key);
            let bg = self
                .gpu
                .device
                .create_bind_group(&wgpu::BindGroupDescriptor {
                    label: Some("unbound main texture feedback copy"),
                    layout: &self.shaders.pipelines.texture_layout,
                    entries: &[
                        wgpu::BindGroupEntry {
                            binding: 0,
                            resource: wgpu::BindingResource::TextureView(&view),
                        },
                        wgpu::BindGroupEntry {
                            binding: 1,
                            resource: wgpu::BindingResource::Sampler(&sampler),
                        },
                    ],
                });
            return (bg, alpha_only);
        }
        self.fill_depth_copy(handle);
        let mut key = {
            let t = self.texture_or_default(handle, default);
            if let Some(bg) = &t.bind_groups[slot] {
                return (bg.clone(), t.alpha_only);
            }
            t.sampler_key
        };
        // The legacy main-texture binding follows the same global policy as a named 2D
        // texture binding.
        key.aniso = self.effective_aniso(key.aniso);
        key.lod_bias_bits = self.sampler_lod_bias(handle);
        let sampler = self.sampler(key);
        let layout = self.shaders.pipelines.texture_layout.clone();
        let device = self.gpu.device.clone();
        let use_default = !self.resources.textures.contains_key(&handle);
        let t = if use_default {
            let name = if self.resources.defaults.contains_key(default) {
                default
            } else {
                "white"
            };
            self.resources.defaults.get_mut(name).unwrap()
        } else {
            self.resources.textures.get_mut(&handle).unwrap()
        };
        let view = self
            .targets
            .resolve_history
            .get(&t.texture)
            .map_or(t.view_for(space), |history| history.view_for(space));
        let bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("unbound main texture"),
            layout: &layout,
            entries: &[
                wgpu::BindGroupEntry {
                    binding: 0,
                    resource: wgpu::BindingResource::TextureView(view),
                },
                wgpu::BindGroupEntry {
                    binding: 1,
                    resource: wgpu::BindingResource::Sampler(&sampler),
                },
            ],
        });
        t.bind_groups[slot] = Some(bg.clone());
        (bg, t.alpha_only)
    }

    /// A default texture of a dimension other than 2D (all texels the default's color).
    fn dim_default(
        &mut self,
        dim: unbound_shaders::TextureDim,
        default: &str,
    ) -> wgpu::TextureView {
        let key = (dim, default.to_string());
        if let Some(v) = self.resources.dim_defaults.get(&key) {
            return v.clone();
        }
        use unbound_shaders::TextureDim;
        let rgba: [u8; 4] = match default {
            "white" => [255, 255, 255, 255],
            "black" => [0, 0, 0, 0],
            "bump" => [127, 127, 255, 255],
            "red" => [255, 0, 0, 0],
            "unbound-unassigned" => [128, 128, 128, 128],
            _ => [127, 127, 127, 127],
        };
        let (layers, dimension) = match dim {
            TextureDim::Cube | TextureDim::CubeArray => (6, wgpu::TextureDimension::D2),
            TextureDim::D3 => (1, wgpu::TextureDimension::D3),
            _ => (1, wgpu::TextureDimension::D2),
        };
        let device = &self.gpu.device;
        let texture = device.create_texture(&wgpu::TextureDescriptor {
            label: Some("unbound default texture"),
            size: wgpu::Extent3d {
                width: 1,
                height: 1,
                depth_or_array_layers: layers,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension,
            format: wgpu::TextureFormat::Rgba8Unorm,
            usage: wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::COPY_DST,
            view_formats: &[],
        });
        let data: Vec<u8> = (0..layers).flat_map(|_| rgba).collect();
        self.gpu.queue.write_texture(
            texture.as_image_copy(),
            &data,
            wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(4),
                rows_per_image: Some(1),
            },
            wgpu::Extent3d {
                width: 1,
                height: 1,
                depth_or_array_layers: layers,
            },
        );
        let view = texture.create_view(&wgpu::TextureViewDescriptor {
            dimension: Some(compiled::view_dimension(dim)),
            ..Default::default()
        });
        self.resources.dim_defaults.insert(key, view.clone());
        view
    }

    /// The textures (group 1) of a material's pass drawn with program `id`, cached on the
    /// material. A texture property takes the material's texture, else the global one
    /// (`Shader.SetGlobalTexture`), else the property's default.
    /// A program's buffers: a random write target at a written buffer's register, else by name
    /// the draw's or material's (`material` has the draw's properties over the material's), else
    /// a global one; a hidden counter block its buffer's counter; zeros (with a warning) for one
    /// nothing set (`unread`, a buffer the draw does not read, without one). Err (warned once)
    /// when a hidden counter's buffer is not set or has no counter: the pass is not drawn, as
    /// such a dispatch is not run.
    #[allow(clippy::too_many_arguments)]
    fn buffer_bind_group(
        &mut self,
        id: u32,
        shader: &str,
        overrides: &[(PropName, owned::PropertyValue)],
        has_buf_override: bool,
        mat_has_buffer_props: bool,
        material: &owned::Material,
        unread: Option<&str>,
    ) -> Result<Option<wgpu::BindGroup>, ()> {
        if self.shaders.compiled.buffer_layout(id).is_none() {
            return Ok(None);
        }
        if !has_buf_override
            && !mat_has_buffer_props
            && let Some(fast) = self.shaders.fast_buffer_bgs.get_mut(&id)
            && fast.global_buffers_revision == self.shader_state.global_buffers_revision
            && fast.buffer_group_epoch == self.shaders.buffer_group_epoch
            && (fast.missing_warned || unread.is_some())
        {
            fast.last_frame = self.frame.frame_number;
            if fast.pending_batch != self.batch.batch_id {
                fast.pending_batch = self.batch.batch_id;
                for &h in &fast.bound_handles {
                    self.batch.pending_buffer_handles.insert(h);
                }
            }
            return Ok(Some(fast.bg.clone()));
        }
        let program = self.shaders.compiled.program(id).clone();
        let globals_index = &self.shader_state.globals_index;
        let global_buffers = &self.shader_state.global_buffers;
        let rwt = self.shader_state.known_props.random_write_targets;
        // The buffer bound to a slot: a random write target at its UAV register (a global the
        // managed Graphics.SetRandomWriteTarget sets; cleared to no buffer, 0) first, a released
        // one binding nothing; else one of its name.
        let handle_of = |b: &unbound_shaders::BufferSlot, prop_name: PropName| {
            let target = b.register.and_then(|r| {
                let key = match rwt.get(r as usize) {
                    Some(&k) => k,
                    None => {
                        let key = format!("{RANDOM_WRITE_TARGET}{r}");
                        PropName::try_get(&key)?
                    }
                };
                global_buffers.get(&key).copied().filter(|&h| h != 0)
            });
            target.or_else(|| {
                if has_buf_override
                    && let Some(h) = overrides.iter().rev().find_map(|(n, v)| match v {
                        owned::PropertyValue::Buffer(h) if *n == prop_name => Some(*h),
                        _ => None,
                    })
                {
                    return Some(h);
                }
                if mat_has_buffer_props
                    && let Some(owned::PropertyValue::Buffer(h)) = material.get_prop(prop_name)
                {
                    return Some(*h);
                }
                global_buffers.get(&prop_name).copied()
            })
        };

        self.batch.buffer_slot_scratch.clear();
        let mut any_missing = false;
        let mut any_writable = false;
        for (k, b) in program.buffers.iter().enumerate() {
            let prop_name = self.shaders.compiled.buffer_names(id)[k];
            let direct = handle_of(b, prop_name);
            if !b.read_only {
                any_writable = true;
                if let Some(buffer) = direct.and_then(|h| self.resources.buffers.get_mut(&h)) {
                    buffer.revision = buffer.revision.wrapping_add(1);
                }
            }
            // glslang's hidden counter of an Append or Counter buffer (`<name>@count`) binds
            // that buffer's counter.
            if let Some(owner) = b.name.strip_suffix(compute::COUNTER_SUFFIX) {
                let owner_handle = program
                    .buffers
                    .iter()
                    .enumerate()
                    .find(|(_, o)| o.name == owner)
                    .and_then(|(ok, o)| handle_of(o, self.shaders.compiled.buffer_names(id)[ok]));
                let has_counter = owner_handle
                    .and_then(|h| self.resources.buffers.get_mut(&h))
                    .is_some_and(|g| {
                        g.counter_used |= g.counter.is_some();
                        g.counter.is_some()
                    });
                if !has_counter {
                    self.warn_once(
                        WarnKey::NamedTwo(
                            WarnKind::DrawCount,
                            PropName::intern(shader),
                            PropName::intern(owner),
                        ),
                        || {
                        format!(
                            "shader `{shader}` uses the counter of buffer `{owner}`, which is not set or not an Append or Counter buffer: the draw is skipped"
                        )
                    });
                    return Err(());
                }
                self.batch.buffer_slot_scratch.push(BufferSlotKey {
                    handle: owner_handle.unwrap(),
                    counter: true,
                    texture: false,
                });
            } else if let Some(h) = direct.filter(|h| self.resources.buffers.contains_key(h)) {
                self.batch.buffer_slot_scratch.push(BufferSlotKey {
                    handle: h,
                    counter: false,
                    texture: false,
                });
            } else {
                any_missing = true;
                self.batch.buffer_slot_scratch.push(BufferSlotKey {
                    handle: 0,
                    counter: false,
                    texture: false,
                });
            }
        }
        for st in &program.storage_textures {
            let tex_handle = match self.shader_state.uav_textures.get(st.register as usize) {
                Some(&h) => (h != 0).then_some(h),
                None => {
                    let key = format!("{RANDOM_WRITE_TARGET}{}", st.register);
                    PropName::try_get(&key).and_then(|k| {
                        match globals_index.find(&self.shader_state.globals, k) {
                            Some(owned::PropertyValue::Texture { handle, .. }) if *handle != 0 => {
                                Some(*handle)
                            }
                            _ => None,
                        }
                    })
                }
            };
            let valid = tex_handle
                .and_then(|h| self.resources.textures.get(&h))
                .is_some_and(|t| {
                    let dim = if t.volume {
                        unbound_shaders::TextureDim::D3
                    } else if t.layers > 1 {
                        unbound_shaders::TextureDim::D2Array
                    } else {
                        unbound_shaders::TextureDim::D2
                    };
                    !t.storage_views.is_empty()
                        && dim == st.dim
                        && compute::storage_format_name(t.texture.format())
                            == Some(st.format.as_str())
                });
            if !valid {
                self.warn_once(
                    WarnKey::NamedTwo(
                        WarnKind::DrawUavTex,
                        PropName::intern(shader),
                        PropName::intern(&st.name),
                    ),
                    || {
                    format!(
                        "shader `{shader}` writes storage texture `{}` (u{}, format {}), which has no matching random-write render texture bound: the draw is skipped",
                        st.name, st.register, st.format
                    )
                });
                return Err(());
            }
            self.batch.buffer_slot_scratch.push(BufferSlotKey {
                handle: tex_handle.unwrap(),
                counter: false,
                texture: true,
            });
        }

        for slot in &self.batch.buffer_slot_scratch {
            if slot.handle != 0 {
                if slot.texture {
                    self.batch.pending_texture_handles.insert(slot.handle);
                } else {
                    self.batch.pending_buffer_handles.insert(slot.handle);
                }
            }
        }

        let can_fast_cache = !any_writable
            && !has_buf_override
            && !mat_has_buffer_props
            && program.storage_textures.is_empty();
        {
            let lookup = BufferGroupLookup {
                program: id,
                slots: &self.batch.buffer_slot_scratch,
            };
            if let Some((last_frame, missing_warned, group)) =
                self.shaders.program_buffer_groups.get_mut(&lookup)
            {
                *last_frame = self.frame.frame_number;
                let needs_warn = any_missing && !*missing_warned && unread.is_none();
                let group = group.clone();
                let mut now_warned = *missing_warned;
                if needs_warn {
                    *missing_warned = true;
                    now_warned = true;
                    for (k, b) in program.buffers.iter().enumerate() {
                        let slot = self.batch.buffer_slot_scratch[k];
                        if !slot.counter && slot.handle == 0 {
                            let name = &b.name;
                            self.warn_once(
                WarnKey::NamedTwo(
                    WarnKind::DrawBuf,
                    PropName::intern(shader),
                    PropName::intern(name),
                ),
                || {
                                format!(
                                    "shader `{shader}` reads buffer `{name}`, which nothing set: it reads zeros"
                                )
                            });
                        }
                    }
                }
                if can_fast_cache {
                    let mut bound_handles: Vec<u64> = self
                        .batch
                        .buffer_slot_scratch
                        .iter()
                        .filter_map(|s| (s.handle != 0 && !s.texture).then_some(s.handle))
                        .collect();
                    bound_handles.sort_unstable();
                    bound_handles.dedup();
                    self.shaders.fast_buffer_bgs.insert(
                        id,
                        FastBufferBindGroup {
                            global_buffers_revision: self.shader_state.global_buffers_revision,
                            buffer_group_epoch: self.shaders.buffer_group_epoch,
                            pending_batch: self.batch.batch_id,
                            last_frame: self.frame.frame_number,
                            missing_warned: now_warned,
                            bound_handles,
                            bg: group.clone(),
                        },
                    );
                }
                return Ok(Some(group));
            }
        }

        if any_missing && self.resources.empty_storage.is_none() {
            self.resources.empty_storage =
                Some(self.gpu.device.create_buffer(&wgpu::BufferDescriptor {
                    label: Some("unbound empty storage"),
                    size: 256,
                    usage: wgpu::BufferUsages::STORAGE,
                    mapped_at_creation: false,
                }));
        }
        let slot_keys = self.batch.buffer_slot_scratch.clone();
        let mut missing = Vec::new();
        let buf_count = program.buffers.len();
        let mut bound: Vec<wgpu::Buffer> = Vec::with_capacity(buf_count);
        for (slot, b) in slot_keys[..buf_count].iter().zip(&program.buffers) {
            let buffer = if slot.counter {
                self.resources.buffers[&slot.handle].counter.clone()
            } else if slot.handle != 0 {
                Some(self.resources.buffers[&slot.handle].buffer.clone())
            } else {
                None
            };
            bound.push(buffer.unwrap_or_else(|| {
                missing.push(b.name.clone());
                self.resources.empty_storage.clone().unwrap()
            }));
        }
        let mut entries: Vec<wgpu::BindGroupEntry<'_>> = bound
            .iter()
            .enumerate()
            .map(|(k, buffer)| wgpu::BindGroupEntry {
                binding: k as u32,
                resource: buffer.as_entire_binding(),
            })
            .collect();
        for (j, slot) in slot_keys[buf_count..].iter().enumerate() {
            entries.push(wgpu::BindGroupEntry {
                binding: (buf_count + j) as u32,
                resource: wgpu::BindingResource::TextureView(
                    &self.resources.textures[&slot.handle].storage_views[0],
                ),
            });
        }
        let group = self
            .gpu
            .device
            .create_bind_group(&wgpu::BindGroupDescriptor {
                label: Some("unbound draw buffers"),
                layout: self.shaders.compiled.buffer_layout(id).ok_or(())?,
                entries: &entries,
            });
        let mut suppressed_warning = false;
        for name in missing {
            if unread == Some(name.as_ref()) {
                suppressed_warning = true;
                continue;
            }
            self.warn_once(
                WarnKey::NamedTwo(
                    WarnKind::DrawBuf,
                    PropName::intern(shader),
                    PropName::intern(&name),
                ),
                || {
                    format!(
                        "shader `{shader}` reads buffer `{name}`, which nothing set: it reads zeros"
                    )
                },
            );
        }
        let missing_warned = !suppressed_warning;

        if can_fast_cache {
            let mut bound_handles: Vec<u64> = slot_keys
                .iter()
                .filter_map(|s| (s.handle != 0 && !s.texture).then_some(s.handle))
                .collect();
            bound_handles.sort_unstable();
            bound_handles.dedup();
            self.shaders.fast_buffer_bgs.insert(
                id,
                FastBufferBindGroup {
                    global_buffers_revision: self.shader_state.global_buffers_revision,
                    buffer_group_epoch: self.shaders.buffer_group_epoch,
                    pending_batch: self.batch.batch_id,
                    last_frame: self.frame.frame_number,
                    missing_warned,
                    bound_handles,
                    bg: group.clone(),
                },
            );
        }
        self.shaders.program_buffer_groups.insert(
            BufferGroupKey {
                program: id,
                slots: slot_keys,
            },
            (self.frame.frame_number, missing_warned, group.clone()),
        );
        Ok(Some(group))
    }

    #[allow(clippy::too_many_arguments)]
    fn cache_fast_texture_bg(
        &mut self,
        handle: u64,
        id: u32,
        override_hash: u64,
        main_override: u64,
        overrides: &[(PropName, owned::PropertyValue)],
        override_indices: &[usize],
        space: i32,
        slots: &[TextureSlotKey],
        bg: wgpu::BindGroup,
    ) {
        let key = (id, override_hash);
        if let Some(mat) = self.resources.materials.get(&handle)
            && mat.fast_texture_bgs.len() >= MAX_FAST_TEXTURE_BGS_PER_MATERIAL
            && !mat.fast_texture_bgs.contains_key(&key)
        {
            return;
        }
        let mut bound_handles: Vec<u64> = slots
            .iter()
            .filter_map(|s| {
                let plain = handle::split(s.raw).0;
                (plain != 0).then_some(plain)
            })
            .collect();
        bound_handles.sort_unstable();
        bound_handles.dedup();
        let any_render_target = bound_handles.iter().any(|h| {
            self.resources
                .textures
                .get(h)
                .is_some_and(|t| t.render_target || t.depth_only)
        });
        let override_textures: Box<[(PropName, u64)]> = if override_indices.is_empty() {
            Box::new([])
        } else {
            override_indices
                .iter()
                .filter_map(|&idx| {
                    let (name, v) = overrides.get(idx)?;
                    if let owned::PropertyValue::Texture { handle: h, .. } = *v {
                        Some((*name, h))
                    } else {
                        None
                    }
                })
                .collect()
        };
        let Some(mat) = self.resources.materials.get_mut(&handle) else {
            return;
        };
        mat.fast_texture_bgs.insert(
            key,
            FastTextureBindGroup {
                space,
                main_override,
                global_textures_revision: self.shader_state.global_textures_revision,
                texture_group_epoch: self.shaders.texture_group_epoch,
                target_generation: self.targets.target_generation,
                any_render_target,
                pending_batch: self.batch.batch_id,
                last_frame: self.frame.frame_number,
                override_textures,
                bound_handles,
                bg,
            },
        );
    }

    fn program_bind_group(
        &mut self,
        handle: u64,
        id: u32,
        space: i32,
        overrides: &[(PropName, owned::PropertyValue)],
        has_texture_override: bool,
        main_override: u64,
    ) -> Option<wgpu::BindGroup> {
        let override_hash = texture_overrides_hash(overrides, has_texture_override, main_override);
        if let Some(mat) = self.resources.materials.get_mut(&handle)
            && let Some(fast) = mat.fast_texture_bgs.get_mut(&(id, override_hash))
            && fast.space == space
            && fast.main_override == main_override
            && fast.global_textures_revision == self.shader_state.global_textures_revision
            && fast.texture_group_epoch == self.shaders.texture_group_epoch
            && (!fast.any_render_target || fast.target_generation == self.targets.target_generation)
            && texture_overrides_match(overrides, has_texture_override, &fast.override_textures)
        {
            fast.last_frame = self.frame.frame_number;
            if fast.pending_batch != self.batch.batch_id {
                fast.pending_batch = self.batch.batch_id;
                for &h in &fast.bound_handles {
                    self.batch.pending_texture_handles.insert(h);
                }
            }
            return Some(fast.bg.clone());
        }
        let program = self.shaders.compiled.program(id).clone();
        let plan = {
            let mat = self.resources.materials.get_mut(&handle)?;
            if let Some(p) = mat.texture_plans.get(&id) {
                p.clone()
            } else {
                let built = Arc::new(MaterialTexturePlan::build(
                    &mat.resolved,
                    &program,
                    self.shaders.compiled.texture_names(id),
                ));
                mat.texture_plans.insert(id, built.clone());
                built
            }
        };
        let is_2d = |dim: unbound_shaders::TextureDim| dim == unbound_shaders::TextureDim::D2;

        // Collect only the texture overrides once when the draw actually has any.
        self.batch.texture_override_scratch.clear();
        if has_texture_override {
            for (idx, (_, v)) in overrides.iter().enumerate() {
                if matches!(v, owned::PropertyValue::Texture { .. }) {
                    self.batch.texture_override_scratch.push(idx);
                }
            }
        }
        let has_overrides = !self.batch.texture_override_scratch.is_empty();

        self.batch.texture_slot_scratch.clear();
        let mut cached = !plan.any_uncacheable;
        let mut all_pure_fast = !plan.any_uncacheable;
        for (k, entry) in plan.slots.iter().enumerate() {
            let mut raw_h = entry.material_handle;
            if has_overrides {
                for &idx in &self.batch.texture_override_scratch {
                    if overrides[idx].0 == entry.name
                        && let owned::PropertyValue::Texture { handle: h, .. } = overrides[idx].1
                    {
                        raw_h = h;
                        break;
                    }
                }
            }
            if raw_h == 0 && !entry.declares {
                raw_h = entry.global_slot.find_handle(
                    &self.shader_state.globals,
                    &self.shader_state.globals_index,
                    entry.name,
                );
            }
            // Typed 2D _MainTex slots use the program layout, but still receive a
            // renderer's main texture (a sprite's, for example).
            if entry.is_main_2d && main_override != 0 {
                raw_h = main_override;
            }
            if raw_h == 0 {
                // Handle 0 is never a GPU texture; all built-in defaults have generation 0.
                debug_assert!(!self.resources.textures.contains_key(&0));
                self.batch.texture_slot_scratch.push(TextureSlotKey {
                    raw: 0,
                    generation: 0,
                    default_tag: entry.default_tag,
                });
                continue;
            }
            let (mut base, depth) = handle::split(raw_h);
            let slot = entry.slot;
            let dim = entry.dim;
            let needs_depth_copy_check =
                entry.is_2d && !slot.comparison && !slot.depth() && !slot.multisampled;

            // Fast path: single `self.textures` lookup for ordinary color textures (no depth
            // element, no native depth resolve, no depth-only format, no integer-in-float slot).
            if !depth
                && let Some(t) = self.resources.textures.get(&base)
                && t.native_depth.is_none()
                && !(needs_depth_copy_check && t.format == 5)
                && !(!slot.integer() && resources::is_integer(t.texture.format()))
            {
                if self.drawn_into_entry(base, t) {
                    cached = false;
                    all_pure_fast = false;
                }
                self.batch.texture_slot_scratch.push(TextureSlotKey {
                    raw: raw_h,
                    generation: t.generation,
                    default_tag: entry.default_tag,
                });
                continue;
            }
            all_pure_fast = false;

            let name = &program.textures[k];
            // A handle may name the texture's depth element (render protocol 6): its view comes
            // from the depth copy, brought up to date for this draw even when cached.
            if !slot.multisampled
                && self
                    .resources
                    .textures
                    .get(&base)
                    .is_some_and(|t| t.native_depth.is_some())
            {
                if !depth && self.resources.textures[&base].format == 5 {
                    self.depth_element_view(base);
                } else if depth || slot.depth() {
                    self.batch.depth_reads.entry(base).or_insert(false);
                }
            }
            if !slot.multisampled && depth {
                if slot.sample == SampleKind::Float && entry.is_2d {
                    self.depth_element_view(base);
                } else if !(slot.depth() && entry.is_2d) {
                    let name = name.clone();
                    self.warn_once(
                        WarnKey::Named(WarnKind::DepthElementSlot, id as u64, PropName::intern(&name)),
                        || {
                        format!(
                            "texture `{name}` samples a render texture's depth element, which its slot ({:?}, {dim:?}) cannot read; the slot reads its default",
                            slot.sample
                        )
                    });
                }
            }
            if !slot.integer() && !depth && self.unreadable_as_float(base, name) {
                base = 0;
                if !slot.multisampled {
                    raw_h = 0;
                }
            }
            // A depth-only texture a slot reads outside a comparison reads its filled copy.
            if needs_depth_copy_check {
                self.fill_depth_copy(base);
            }
            // A texture the target draws into is read through a copy made for this draw.
            if self.drawn_into(base) {
                cached = false;
            }
            let generation = if entry.is_2d {
                self.texture_or_default(base, &entry.default_name)
                    .generation
            } else {
                self.resources
                    .textures
                    .get(&base)
                    .map_or(0, |t| t.generation)
            };
            self.batch.texture_slot_scratch.push(TextureSlotKey {
                raw: raw_h,
                generation,
                default_tag: entry.default_tag,
            });
        }

        for slot in &self.batch.texture_slot_scratch {
            let plain = handle::split(slot.raw).0;
            if plain != 0 {
                self.batch.pending_texture_handles.insert(plain);
            }
        }

        if cached {
            let lookup = TextureGroupLookup {
                program: id,
                space,
                slots: &self.batch.texture_slot_scratch,
            };
            if let Some((last_frame, bg)) = self.shaders.program_texture_groups.get_mut(&lookup) {
                *last_frame = self.frame.frame_number;
                let bg = bg.clone();
                if all_pure_fast {
                    let slots = std::mem::take(&mut self.batch.texture_slot_scratch);
                    let ov_idx = std::mem::take(&mut self.batch.texture_override_scratch);
                    self.cache_fast_texture_bg(
                        handle,
                        id,
                        override_hash,
                        main_override,
                        overrides,
                        &ov_idx,
                        space,
                        &slots,
                        bg.clone(),
                    );
                    self.batch.texture_override_scratch = ov_idx;
                    self.batch.texture_slot_scratch = slots;
                }
                return Some(bg);
            }
        }

        let slot_keys = self.batch.texture_slot_scratch.clone();
        let count = slot_keys.len();
        let mut views = Vec::with_capacity(count);
        let mut samplers = Vec::with_capacity(count);
        for (k, slot_key) in slot_keys.iter().enumerate() {
            let raw_h = slot_key.raw;
            let (mut h, depth_element) = handle::split(raw_h);
            let name = &program.textures[k];
            let entry = &plan.slots[k];
            let default = &entry.default_name;
            let dim = entry.dim;
            let slot = entry.slot;
            if slot.multisampled && !slot.integer() && !depth_element {
                let is_int = self
                    .resources
                    .textures
                    .get(&h)
                    .is_some_and(|t| resources::is_integer(t.texture.format()));
                if is_int {
                    h = 0;
                }
            }

            // A sampler is the texture's, or the state its name spells where the program could
            // not pair it with one texture (samples through inline samplers use their texture's
            // own sampler: `unbound_shaders`' samplers module); comparison samplers compare
            // less-or-equal (Unity's shadow maps, without reversed depth).
            let mut key = match slot.inline {
                Some(inline) => resources::SamplerKey::inline(inline),
                None if is_2d(dim) => self.texture_or_default(h, default).sampler_key,
                None => self
                    .resources
                    .textures
                    .get(&h)
                    .map_or(resources::SamplerKey::LINEAR_CLAMP, |t| t.sampler_key),
            };
            // The global setting is every 2D and 2D array texture's, render textures included
            // (tests/projects/samplerbias `--target-control`; a render texture's own level is 0
            // where its depth buffer turns anisotropy off: managed
            // RenderTexture.SamplerAnisoLevel); shadow maps compare and cubemaps keep their own
            // level (measured, tests/projects/urp's reflection under ForceEnable).
            let planar = is_2d(dim) || dim == unbound_shaders::TextureDim::D2Array;
            if slot.inline.is_none() && !slot.comparison && planar {
                key.aniso = self.effective_aniso(key.aniso);
            }
            if slot.comparison {
                let state = self
                    .resources
                    .textures
                    .get(&h)
                    .filter(|t| t.depth_texture.is_some())
                    .and_then(|t| t.depth_compare);
                key.compare = resources::depth_comparison_mode(
                    state,
                    slot.inline.is_some(),
                    self.gpu.stored_depth_reads,
                );
                if state == Some(false)
                    && slot.inline.is_none()
                    && self.gpu.warn_stored_depth_fallback
                {
                    self.warn_once(
                        WarnKey::Tag(WarnKind::StoredDepthCompare),
                        resources::stored_depth_warning,
                    );
                }
            }
            if slot.inline.is_none() {
                key.lod_bias_bits = self.sampler_lod_bias(h);
            }

            if slot.multisampled {
                let Some(view) = self
                    .multisampled_view(raw_h, dim, slot.sample, space)
                    .filter(|_| !self.drawn_into(h))
                else {
                    let name = name.clone();
                    self.warn_once(
                        WarnKey::NamedPair(
                            WarnKind::MultisampledSlot,
                            id as u64,
                            PropName::intern(&name),
                            h,
                        ),
                        || format!(
                        "multisampled texture `{name}` requires a compatible 2D bindTextureMS render texture distinct from the draw target: the draw is skipped"));
                    return None;
                };
                samplers.push(self.sampler(resources::SamplerKey {
                    filter: 0,
                    aniso: 1,
                    compare: 0,
                    ..key
                }));
                views.push(view);
            } else if slot.integer() {
                // Integer slots read a float texture's values as their bits, within its size, and
                // zeros where nothing is bound (as Unity does on OpenGL Core: tests/projects/rtdepth
                // fmt.*.stencil.uint, fmt.*.globalStencil.uint). The bits are copied before every draw.
                let signed = slot.sample == SampleKind::Sint;
                let texture = self.resources.textures.get(&h);
                let integer_view = if dim == unbound_shaders::TextureDim::D2Array
                    && texture.is_none()
                    && !depth_element
                {
                    Some(self.integer_array_default(signed, space))
                } else if !is_2d(dim)
                    || depth_element
                    || texture.is_some_and(|t| t.layers > 1 || t.volume)
                {
                    let name = name.clone();
                    self.warn_once(
                        WarnKey::NamedPair(
                            WarnKind::IntegerSlot,
                            id as u64,
                            PropName::intern(&name),
                            h,
                        ),
                        || {
                        format!("integer texture `{name}` ({dim:?}) of a shader is bound to texture {h}, whose shape or element it cannot read: the draw is skipped")
                    });
                    return None;
                } else if let Some(t) = texture {
                    let format = t.texture.format();
                    if resources::is_integer(format) {
                        let same = format.sample_type(None, None)
                            == Some(if signed {
                                wgpu::TextureSampleType::Sint
                            } else {
                                wgpu::TextureSampleType::Uint
                            });
                        let view = (same && !self.drawn_into(h)).then(|| t.view.clone());
                        match view {
                            Some(view) => Some(view),
                            None if same => self.feedback_view(h, space),
                            None => {
                                let name = name.clone();
                                self.warn_once(
                                    WarnKey::NamedPair(
                                        WarnKind::IntSign,
                                        id as u64,
                                        PropName::intern(&name),
                                        h,
                                    ),
                                    || {
                                    format!("integer texture `{name}` reads the {format:?} render texture {h} of the other signedness: it reads zeros")
                                });
                                None
                            }
                        }
                    } else {
                        // The sampled view's size: the mips a mipmap limit keeps.
                        let (width, height, source) = (
                            (t.width >> t.mip_base).max(1),
                            (t.height >> t.mip_base).max(1),
                            self.sampled_texture_view(t, space),
                        );
                        let fits = self
                            .shaders
                            .bit_views
                            .get(&(h, signed))
                            .is_some_and(|(w, hh, _)| *w == width && *hh == height);
                        if !fits {
                            let view = self
                                .gpu
                                .device
                                .create_texture(&wgpu::TextureDescriptor {
                                    label: Some("unbound integer bits"),
                                    size: wgpu::Extent3d {
                                        width,
                                        height,
                                        depth_or_array_layers: 1,
                                    },
                                    mip_level_count: 1,
                                    sample_count: 1,
                                    dimension: wgpu::TextureDimension::D2,
                                    format: if signed {
                                        wgpu::TextureFormat::Rgba32Sint
                                    } else {
                                        wgpu::TextureFormat::Rgba32Uint
                                    },
                                    usage: wgpu::TextureUsages::RENDER_ATTACHMENT
                                        | wgpu::TextureUsages::TEXTURE_BINDING,
                                    view_formats: &[],
                                })
                                .create_view(&wgpu::TextureViewDescriptor::default());
                            self.shaders
                                .bit_views
                                .insert((h, signed), (width, height, view));
                        }
                        let target = self.shaders.bit_views[&(h, signed)].2.clone();
                        self.batch.pre_draw.push(DepthCopy {
                            depth: source,
                            target: target.clone(),
                            kind: if signed {
                                CopyKind::SintBits
                            } else {
                                CopyKind::UintBits
                            },
                        });
                        Some(target)
                    }
                } else {
                    None
                };
                // Integers are read unfiltered.
                samplers.push(self.sampler(resources::SamplerKey {
                    filter: 0,
                    wrap_u: 1,
                    wrap_v: 1,
                    wrap_w: 0,
                    aniso: 1,
                    compare: 0,
                    lod_bias_bits: 0,
                    base_level_only: false,
                }));
                let view = match integer_view {
                    Some(view) => view,
                    None => self.integer_default(signed),
                };
                views.push(view);
            } else if depth_element && slot.sample == SampleKind::Float && is_2d(dim) {
                samplers.push(self.sampler(key));
                let view = match self.depth_element_view(h) {
                    Some(view) => view,
                    None => self.texture_or_default(0, default).view_for(space).clone(),
                };
                views.push(view);
            } else if depth_element && !slot.depth() {
                // A depth element the slot or the texture cannot provide: the slot's default.
                samplers.push(self.sampler(key));
                views.push(match is_2d(dim) {
                    true => self.texture_or_default(0, default).view_for(space).clone(),
                    false => self.dim_default(dim, default),
                });
            } else if slot.depth() {
                samplers.push(self.sampler(key));
                // The texture's depth when its shape is the slot's, else a far-plane default.
                let cube_slot = dim == unbound_shaders::TextureDim::Cube;
                let view = self
                    .resources
                    .textures
                    .get(&h)
                    .filter(|t| t.cube == cube_slot)
                    .and_then(|t| {
                        t.depth_sample
                            .clone()
                            .or_else(|| t.native_depth.as_ref().map(|r| r.sample.clone()))
                    })
                    .unwrap_or_else(|| self.depth_default(cube_slot));
                views.push(view);
            } else if is_2d(dim) && self.drawn_into(h) {
                samplers.push(self.sampler(key));
                let view = match self.feedback_view(h, space) {
                    Some(view) => view,
                    None => self.texture_or_default(0, default).view_for(space).clone(),
                };
                views.push(view);
            } else if is_2d(dim) {
                samplers.push(self.sampler(key));
                views.push(self.sampled_texture_view(self.texture_or_default(h, default), space));
            } else if self.drawn_into(h) {
                samplers.push(self.sampler(key));
                let name = name.clone();
                self.warn_once(
                    WarnKey::NamedPair(
                        WarnKind::FeedbackDim,
                        id as u64,
                        PropName::intern(&name),
                        h,
                    ),
                    || {
                    format!("texture `{name}` ({dim:?}) samples render texture {h} while drawing into it: it reads its default")
                });
                views.push(self.dim_default(dim, default));
            } else {
                samplers.push(self.sampler(key));
                // A cubemap bound to a cube slot, a 3D texture to a 3D slot, a 2D texture (of
                // any layers) to an array slot; anything else reads the slot's default.
                use unbound_shaders::TextureDim;
                let bound = self.resources.textures.get(&h).and_then(|t| match dim {
                    TextureDim::Cube if t.cube => Some(self.sampled_texture_view(t, space)),
                    TextureDim::CubeArray if t.cube_array => {
                        Some(self.sampled_texture_view(t, space))
                    }
                    TextureDim::D3 if t.volume => Some(self.sampled_texture_view(t, space)),
                    TextureDim::D2Array if !t.cube && !t.volume => {
                        if let Some(view) = self.resolved_array_view(t, space) {
                            return Some(view);
                        }
                        if t.array && t.layers > 1 {
                            return Some(self.sampled_texture_view(t, space));
                        }
                        let srgb = space == 1 && t.srgb_view.is_some();
                        let format = srgb.then_some(t.texture.format().add_srgb_suffix());
                        Some(resources::create_sampled_view(
                            &t.texture,
                            wgpu::TextureViewDescriptor {
                                format,
                                dimension: Some(wgpu::TextureViewDimension::D2Array),
                                usage: resources::view_usage(&t.texture, format),
                                base_mip_level: t.mip_base,
                                ..Default::default()
                            },
                            t.alpha_only,
                        ))
                    }
                    _ => None,
                });
                match bound {
                    Some(view) => views.push(view),
                    None => views.push(self.dim_default(dim, default)),
                }
            }
        }
        let mut entries = Vec::with_capacity(2 * count + program.texture_aliases.len());
        for (k, (view, sampler)) in views.iter().zip(&samplers).enumerate() {
            entries.push(wgpu::BindGroupEntry {
                binding: 2 * k as u32,
                resource: wgpu::BindingResource::TextureView(view),
            });
            // Only the samplers the program samples through are bindings of its layout.
            let slot = program.texture_slots.get(k).copied().unwrap_or_default();
            if !slot.sampler {
                continue;
            }
            entries.push(wgpu::BindGroupEntry {
                binding: 2 * k as u32 + 1,
                resource: wgpu::BindingResource::Sampler(sampler),
            });
        }
        // A further variable of a texture shows what its slot does.
        for (j, &slot) in program.texture_aliases.iter().enumerate() {
            entries.push(wgpu::BindGroupEntry {
                binding: (2 * views.len() + j) as u32,
                resource: wgpu::BindingResource::TextureView(&views[slot as usize]),
            });
        }
        let bg = self
            .gpu
            .device
            .create_bind_group(&wgpu::BindGroupDescriptor {
                label: Some("unbound program textures"),
                layout: self.shaders.compiled.texture_layout(id),
                entries: &entries,
            });

        if cached {
            if all_pure_fast {
                let ov_idx = std::mem::take(&mut self.batch.texture_override_scratch);
                self.cache_fast_texture_bg(
                    handle,
                    id,
                    override_hash,
                    main_override,
                    overrides,
                    &ov_idx,
                    space,
                    &slot_keys,
                    bg.clone(),
                );
                self.batch.texture_override_scratch = ov_idx;
            }
            self.shaders.program_texture_groups.insert(
                TextureGroupKey {
                    program: id,
                    space,
                    slots: slot_keys,
                },
                (self.frame.frame_number, bg.clone()),
            );
        }
        Some(bg)
    }

    /// Marks texture `handle`'s float depth copy stale after its hardware depth buffer is written
    /// or cleared so the next float reader updates `depth_copy` lazily right before sampling.
    fn mark_depth_dirty(&mut self, handle: u64) {
        if let Some(t) = self.resources.textures.get_mut(&handle) {
            t.depth_copy_dirty = true;
        }
    }

    /// Marks the currently bound depth attachment's depth copy stale (when a non-screen render
    /// texture owns the current target's depth buffer).
    fn mark_current_depth_dirty(&mut self) {
        let (color, depth) = self.targets.target_handles;
        if let Some(handle) = depth_owner(color, depth) {
            self.mark_depth_dirty(handle);
        }
    }

    /// Emits an `Op::DepthCopy` for `handle` if its hardware depth buffer has changed since the
    /// last copy into `depth_copy`, then marks it clean.
    fn flush_depth_copy_if_dirty(&mut self, handle: u64, passes: &mut Vec<Op>) {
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

    /// A direct draw where `SV_VertexID` counts from the draw's first vertex
    /// ([`first_vertex_binding`]).
    fn draw_from_first_vertex(&self, d: &mut PlannedDraw) {
        if d.base_vertex == 0
            || !self.gpu.conventions.vertex_id_from_draw_start
            || d.indirect.is_some()
        {
            return;
        }
        let vertices = [
            Some(u64::from(d.vertex_sections.vertices)),
            d.extra
                .as_ref()
                .map(|e| e.size() / size_of::<resources::ExtraVertex>() as u64),
        ]
        .into_iter()
        .flatten()
        .min()
        .unwrap_or(0);
        let inputs = self.shaders.compiled.program(d.program.0).vertex_inputs;
        (d.base_vertex, d.first_bound_vertex) =
            first_vertex_binding(d.base_vertex, inputs, vertices);
    }

    /// The copy of a render target's depth into its filterable color copy.
    fn depth_copy_op(&self, handle: u64) -> Option<DepthCopy> {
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
    fn fill_depth_copy(&mut self, handle: u64) -> bool {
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
    fn depth_element_view(&mut self, handle: u64) -> Option<wgpu::TextureView> {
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

    /// What an integer-texel array slot with nothing bound reads: the bits of Unity's default
    /// array texture, one gray texel (8-bit 128, sampled through an sRGB view in a Linear color
    /// space project, as the default textures are), read as a float texture's bits are (by the
    /// same copy); zeros outside it (measured on OpenGL Core and Vulkan: tests/projects/rtdepth
    /// controls ctl.uintArray). Made once; the 1x1 copy runs before every draw that reads it,
    /// as the copies of bound textures do.
    fn integer_array_default(&mut self, signed: bool, space: i32) -> wgpu::TextureView {
        /// The default array texture's gray (measured: ctl.uintArray's alpha, 128/255).
        const GRAY: u8 = 128;
        let key = (signed, space == 1);
        let kind = if signed {
            CopyKind::SintBits
        } else {
            CopyKind::UintBits
        };
        if let Some((source, target, view)) = self.resources.integer_array_defaults.get(&key) {
            let (source, target, view) = (source.clone(), target.clone(), view.clone());
            self.batch.pre_draw.push(DepthCopy {
                depth: source,
                target,
                kind,
            });
            return view;
        }
        let one = wgpu::Extent3d {
            width: 1,
            height: 1,
            depth_or_array_layers: 1,
        };
        let gray_format = if !self.gpu.view_formats_supported && key.1 {
            wgpu::TextureFormat::Rgba8UnormSrgb
        } else {
            wgpu::TextureFormat::Rgba8Unorm
        };
        let gray = self.gpu.device.create_texture(&wgpu::TextureDescriptor {
            label: Some("unbound default array gray"),
            size: one,
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: gray_format,
            usage: wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::COPY_DST,
            view_formats: if self.gpu.view_formats_supported {
                &[wgpu::TextureFormat::Rgba8UnormSrgb]
            } else {
                &[]
            },
        });
        self.gpu.queue.write_texture(
            gray.as_image_copy(),
            &[GRAY; 4],
            wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(4),
                rows_per_image: Some(1),
            },
            one,
        );
        let source = gray.create_view(&wgpu::TextureViewDescriptor {
            format: (self.gpu.view_formats_supported && key.1)
                .then_some(wgpu::TextureFormat::Rgba8UnormSrgb),
            ..Default::default()
        });
        let bits = self.gpu.device.create_texture(&wgpu::TextureDescriptor {
            label: Some("unbound integer array default"),
            size: one,
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: if signed {
                wgpu::TextureFormat::Rgba32Sint
            } else {
                wgpu::TextureFormat::Rgba32Uint
            },
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::TEXTURE_BINDING,
            view_formats: &[],
        });
        let target = bits.create_view(&wgpu::TextureViewDescriptor::default());
        self.batch.pre_draw.push(DepthCopy {
            depth: source.clone(),
            target: target.clone(),
            kind,
        });
        let view = bits.create_view(&wgpu::TextureViewDescriptor {
            dimension: Some(wgpu::TextureViewDimension::D2Array),
            ..Default::default()
        });
        self.resources
            .integer_array_defaults
            .insert(key, (source, target, view.clone()));
        view
    }

    /// Zeros for an integer-texel slot (signed or unsigned).
    fn integer_default(&mut self, signed: bool) -> wgpu::TextureView {
        if let Some(view) = &self.resources.integer_defaults[signed as usize] {
            return view.clone();
        }
        let format = if signed {
            wgpu::TextureFormat::Rgba32Sint
        } else {
            wgpu::TextureFormat::Rgba32Uint
        };
        // New textures are zeroed.
        let view = self
            .gpu
            .device
            .create_texture(&wgpu::TextureDescriptor {
                label: Some("unbound integer default"),
                size: wgpu::Extent3d {
                    width: 1,
                    height: 1,
                    depth_or_array_layers: 1,
                },
                mip_level_count: 1,
                sample_count: 1,
                dimension: wgpu::TextureDimension::D2,
                format,
                usage: wgpu::TextureUsages::TEXTURE_BINDING,
                view_formats: &[],
            })
            .create_view(&wgpu::TextureViewDescriptor::default());
        self.resources.integer_defaults[signed as usize] = Some(view.clone());
        view
    }

    /// The texture a [`ChannelCopy`] draws its source level into, kept for later copies of that
    /// format and size (the copies of one submission follow each other on the GPU, so they can
    /// share it; a camera seeded from the screen copies it every frame).
    fn repack_texture(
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

    fn framebuffer_copy_resources(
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
            .shaders.framebuffer_resolve_pipelines
            .entry((format, native_packed, transfer))
            .or_insert_with(|| {
                let shader = match transfer {
                    FramebufferTransfer::LinearToDisplay => CHANNEL_COPY_WGSL.into(),
                    FramebufferTransfer::ResizeToDisplay => CHANNEL_COPY_WGSL.replace(
                        "textureLoad(source, vec2<i32>(p.xy), 0)", "resample_display(p.xy)",
                    ) + FRAMEBUFFER_RESIZE_WGSL,
                    FramebufferTransfer::SrgbToTexture => CHANNEL_COPY_WGSL
                        .replace("return texel;", "return vec4<f32>(texel.rgb, 1.0);"),
                    FramebufferTransfer::UnormToTexture => {
                        let output = match format {
                            wgpu::TextureFormat::R16Float
                            | wgpu::TextureFormat::Rg16Float
                            | wgpu::TextureFormat::Rgba16Float =>
                                "vec3<f32>(truncate_half(rgb.r), truncate_half(rgb.g), truncate_half(rgb.b))",
                            _ => "rgb",
                        };
                        CHANNEL_COPY_WGSL.replace(
                            "return texel;",
                            &format!("let bytes = vec3<u32>(round(clamp(texel.rgb, vec3<f32>(0.0), vec3<f32>(1.0)) * 255.0));
                                      let rgb = vec3<f32>(expand_byte(bytes.r), expand_byte(bytes.g), expand_byte(bytes.b));
                                      return vec4<f32>({output}, 1.0);"),
                        ) + FRAMEBUFFER_UNORM_COPY_WGSL
                    }
                };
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

    fn channel_copy_group(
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
    fn depth_copy_pipeline(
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
        let source = match kind {
            CopyKind::Depth | CopyKind::Depth16 => DEPTH_COPY_WGSL.to_string(),
            CopyKind::DepthMultisampled | CopyKind::Depth16Multisampled => DEPTH_COPY_WGSL
                .replace("texture_2d<f32>", "texture_multisampled_2d<f32>")
                .replace(
                    "vec2<i32>(p.xy), 0)",
                    &format!(
                        "vec2<i32>(p.xy), {})",
                        self.gpu.conventions.depth_resolve_sample(samples)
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
                        if self.gpu.conventions.packed_writes_round {
                            "true"
                        } else {
                            "false"
                        },
                    )
            }
        };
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
    fn packed_bits_shader_source(source_packed: u8, destination_packed: u8) -> String {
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
    fn packed_bits_pipeline(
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

    fn texture_copy_layout(device: &wgpu::Device, multisampled: bool) -> wgpu::BindGroupLayout {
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

    fn texture_copy_pipeline(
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
    fn plan_depth_blit(&mut self, source: u64, destination: u64) -> Option<DepthBlit> {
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

    fn native_depth_resolve(&mut self, handle: u64) -> Option<DepthBlit> {
        let publication = self.native_depth_publication(handle)?;
        // Vulkan already published both aspects at the preceding attachment-write boundary.
        // Resolving or sampling it again preserves later native edits (nativegfx forcedSelf).
        #[cfg(target_os = "linux")]
        if publication.native.is_some() {
            return None;
        }
        Some(publication)
    }

    fn native_depth_publication(&mut self, handle: u64) -> Option<DepthBlit> {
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
    fn depth_blit_pipeline(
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
        let source = match flip {
            true => source.replace(
                "vec2<i32>(p.xy)",
                "vec2<i32>(i32(p.x), i32(textureDimensions(depth).y) - 1 - i32(p.y))",
            ),
            false => source,
        };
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

    /// A 1x1 depth texture at the far plane (1): what an unbound depth texture reads, so that
    /// comparisons against it pass (an absent shadow map shadows nothing).
    fn depth_default(&mut self, cube: bool) -> wgpu::TextureView {
        if let Some(view) = &self.resources.depth_default[cube as usize] {
            return view.clone();
        }
        let layers = if cube { 6 } else { 1 };
        // Cleared to the far depth of the device.
        let far = self.gpu.conventions.depth(1.0);
        let texture = self.gpu.device.create_texture(&wgpu::TextureDescriptor {
            label: Some("unbound default depth"),
            size: wgpu::Extent3d {
                width: 1,
                height: 1,
                depth_or_array_layers: layers,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: wgpu::TextureFormat::Depth32Float,
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::TEXTURE_BINDING,
            view_formats: &[],
        });
        let mut encoder = self
            .gpu
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
        for layer in 0..layers {
            let face = texture.create_view(&wgpu::TextureViewDescriptor {
                dimension: Some(wgpu::TextureViewDimension::D2),
                base_array_layer: layer,
                array_layer_count: Some(1),
                ..Default::default()
            });
            encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("unbound default depth clear"),
                color_attachments: &[],
                depth_stencil_attachment: Some(wgpu::RenderPassDepthStencilAttachment {
                    view: &face,
                    depth_ops: Some(wgpu::Operations {
                        load: wgpu::LoadOp::Clear(far),
                        store: wgpu::StoreOp::Store,
                    }),
                    stencil_ops: None,
                }),
                timestamp_writes: None,
                occlusion_query_set: None,
                multiview_mask: None,
            });
        }
        self.gpu.queue.submit([encoder.finish()]);
        let view = texture.create_view(&wgpu::TextureViewDescriptor {
            dimension: Some(if cube {
                wgpu::TextureViewDimension::Cube
            } else {
                wgpu::TextureViewDimension::D2
            }),
            ..Default::default()
        });
        self.resources.depth_default[cube as usize] = Some(view.clone());
        view
    }

    /// The error shader's program.
    fn error_program(&mut self) -> unbound_shaders::Program {
        if let Some(p) = &self.shaders.error_program {
            return p.clone();
        }
        let lab = self.shaders.resolver.error_shader();
        let material = owned::Material {
            shader: lab.name.clone(),
            ..Default::default()
        };
        let program = self
            .shaders
            .resolver
            .resolve(&material)
            .passes
            .first()
            .map(|p| p.program.clone())
            .expect("the error shader has a pass");
        self.shaders.error_program = Some(program.clone());
        program
    }

    fn push_uniform(&mut self, u: DrawUniform) -> u32 {
        self.batch.uniforms.push(u);
        ((self.batch.uniforms.len() - 1) as u64 * DRAW_SLOT) as u32
    }

    /// Deduplicates the `@group(0) @binding(1)` per-draw uniform slot for compiled programs, which
    /// only read its `color` field (vertex tint). Cuts thousands of redundant 256-byte slots down
    /// to one slot per distinct vertex tint color per submission.
    fn push_draw_color_uniform(&mut self, color: [f32; 4]) -> u32 {
        push_draw_color_uniform_parts(
            &mut self.batch.uniforms,
            &mut self.batch.white_draw_uniform,
            &mut self.batch.draw_color_uniforms,
            color,
        )
    }

    /// The screen target of a ring slot, (re)created at the frame's size.
    fn ensure_screen(&mut self, slot: usize) -> &ScreenTarget {
        let (width, height) = self.targets.screen_size;
        let fits = self.targets.screens[slot]
            .as_ref()
            .is_some_and(|s| s.width == width && s.height == height);
        if !fits {
            let size = wgpu::Extent3d {
                width,
                height,
                depth_or_array_layers: 1,
            };
            let format = self.gpu.conventions.screen_format();
            let srgb_formats = [format.add_srgb_suffix()];
            let texture = self.gpu.device.create_texture(&wgpu::TextureDescriptor {
                label: Some("unbound screen"),
                size,
                mip_level_count: 1,
                sample_count: 1,
                dimension: wgpu::TextureDimension::D2,
                format,
                usage: wgpu::TextureUsages::RENDER_ATTACHMENT
                    | wgpu::TextureUsages::TEXTURE_BINDING
                    | wgpu::TextureUsages::COPY_SRC
                    | wgpu::TextureUsages::COPY_DST,
                view_formats: if self.gpu.view_formats_supported {
                    &srgb_formats
                } else {
                    &[]
                },
            });
            let color = texture.create_view(&Default::default());
            let (srgb, srgb_format) = if self.gpu.view_formats_supported {
                let srgb_fmt = format.add_srgb_suffix();
                (
                    texture.create_view(&wgpu::TextureViewDescriptor {
                        format: Some(srgb_fmt),
                        ..Default::default()
                    }),
                    srgb_fmt,
                )
            } else {
                (color.clone(), format)
            };
            // The other slots' depth when it has this size: the screen keeps its depth.
            let shared = self
                .targets
                .screens
                .iter()
                .flatten()
                .find(|s| s.width == width && s.height == height)
                .map(|s| {
                    (
                        s.depth.clone(),
                        s.depth_sample.clone(),
                        s.depth_texture.clone(),
                    )
                });
            let (depth, depth_sample, depth_texture) = shared.unwrap_or_else(|| {
                let texture = self.gpu.device.create_texture(&wgpu::TextureDescriptor {
                    label: Some("unbound screen depth"),
                    size,
                    mip_level_count: 1,
                    sample_count: 1,
                    dimension: wgpu::TextureDimension::D2,
                    format: DEPTH_FORMAT,
                    usage: wgpu::TextureUsages::RENDER_ATTACHMENT
                        | wgpu::TextureUsages::TEXTURE_BINDING,
                    view_formats: &[],
                });
                let sample = texture.create_view(&wgpu::TextureViewDescriptor {
                    aspect: wgpu::TextureAspect::DepthOnly,
                    ..Default::default()
                });
                (texture.create_view(&Default::default()), sample, texture)
            });
            self.targets.screens[slot] = Some(ScreenTarget {
                width,
                height,
                texture,
                color,
                srgb,
                srgb_format,
                depth,
                depth_sample,
                depth_texture,
            });
        }
        self.targets.screens[slot].as_ref().unwrap()
    }

    /// Whether a texture (0: the screen) is stored as the screen is: the screen and the render
    /// texture standing for it.
    fn stored_as_screen(&self, texture: u64) -> bool {
        texture == 0 || texture == self.targets.screen_stand_in
    }

    /// The screen as a target, its bytes written as `color_space` encodes them.
    fn screen_target(&mut self, color_space: i32) -> Arc<Target> {
        let s = self.ensure_screen(self.targets.screen_slot);
        let (color, format) = s.view(color_space);
        Arc::new(Target {
            color: Some(color.clone()),
            depth_slice: None,
            resolve: None,
            samples: 1,
            depth: Some(s.depth.clone()),
            depth_format: Some(DEPTH_FORMAT),
            format: Some(format),
            alpha_one: false,
            width: s.width,
            height: s.height,
            subresource: (0, 0),
            screen: true,
            screen_like: true,
            extra: Vec::new(),
            texture: Some((s.texture.clone(), 0, 0)),
            auto_mips: false,
            defer_mips: None,
            packed: 0,
            native_packed: wgpu::MetalPackedFormat::None,
            cached_extra_formats: [None; 7],
            cached_packed_formats: [wgpu::MetalPackedFormat::None; 8],
            any_alpha_one: false,
            alpha_one_mask: 0,
        })
    }

    /// The target `SetTarget` names: the screen or a render texture.
    pub(super) fn refresh_has_global_shadow_buffer(&mut self) {
        self.shader_state.has_global_shadow_buffer = self.shader_state.shadow_buffer_count > 0
            && self.shader_state.global_buffers.values().any(|h| {
                self.resources
                    .buffers
                    .get(h)
                    .is_some_and(|b| b.shadow.is_some())
            });
    }

    fn resolve_target(&mut self, color: u64, depth: u64, mip: i32, slice: i32) -> Option<Target> {
        // Stored as the screen is when its color or its depth is the screen's stand-in; a target
        // pairing the stand-in with another texture draws both as the stand-in is stored
        // (unmeasured: the Editor draws a screen camera into the screen itself).
        let stand_in = self.targets.screen_stand_in;
        let screen_like = stand_in != 0 && (color == stand_in || depth == stand_in);
        let other_depth = depth != 0 && depth != commands::NO_TEXTURE && depth != stand_in;
        if screen_like && (color != stand_in || other_depth) {
            self.warn_once(WarnKey::Tag(WarnKind::StandInMixed), || {
                "a target pairs the screen camera's target with another texture: both are drawn as the screen is stored (unmeasured)".into()
            });
        }
        // GL.sRGBWrite off: an sRGB target is bound as the plain format it is stored in.
        let space = if self.state.no_srgb_write {
            0
        } else {
            self.targets.color_space
        };
        let mut target = if color == commands::NO_TEXTURE {
            // A None target: draws and clears go nowhere.
            return None;
        } else if color == 0 {
            let screen_space = if self.state.gamma_framebuffer_srgb {
                1
            } else {
                space
            };
            (*self.screen_target(screen_space)).clone()
        } else {
            let Some(t) = self
                .resources
                .textures
                .get_mut(&color)
                .filter(|t| t.render_target)
            else {
                self.warn_once(WarnKey::One(WarnKind::RtMissing, color), || {
                    format!("rendering into texture {color}, which is not a render target: skipped")
                });
                return None;
            };
            let layers = if t.volume {
                t.layers.checked_shr(mip.max(0) as u32).unwrap_or(0).max(1)
            } else {
                t.layers
            };
            if mip < 0 || mip as u32 >= t.mip_count || slice < 0 || slice as u32 >= layers {
                self.warn_once(
                    WarnKey::Three(WarnKind::RtSub, color, mip as u64, slice as u64),
                    || {
                    format!("render target {color}: mip {mip} / slice {slice} is out of range; draw skipped")
                });
                return None;
            }
            let mip = mip as u32;
            let layer = slice as u32;
            let depth_view = if let Some(d) = t
                .depth_texture
                .as_ref()
                .filter(|d| mip < d.mip_level_count())
            {
                let view = t
                    .depth_target_views
                    .entry((mip, layer))
                    .or_insert_with(|| {
                        d.create_view(&wgpu::TextureViewDescriptor {
                            dimension: Some(wgpu::TextureViewDimension::D2),
                            base_mip_level: mip,
                            mip_level_count: Some(1),
                            base_array_layer: layer,
                            array_layer_count: Some(1),
                            ..Default::default()
                        })
                    })
                    .clone();
                Some(view)
            } else {
                None
            };
            if t.depth_only && depth_view.is_none() {
                self.warn_once(WarnKey::Two(WarnKind::RtDepthOnly, color, mip as u64), || {
                    format!("render target {color} is depth-only and has no depth at mip {mip}: draw skipped")
                });
                return None;
            }
            if t.depth_only {
                Target {
                    color: None,
                    depth_slice: None,
                    resolve: None,
                    samples: 1,
                    depth_format: t.depth_format(),
                    depth: depth_view,
                    format: None,
                    alpha_one: false,
                    width: (t.width >> mip).max(1),
                    height: (t.height >> mip).max(1),
                    subresource: (layer, mip),
                    screen: false,
                    screen_like,
                    extra: Vec::new(),
                    texture: None,
                    auto_mips: false,
                    defer_mips: None,
                    packed: 0,
                    native_packed: wgpu::MetalPackedFormat::None,
                    cached_extra_formats: [None; 7],
                    cached_packed_formats: [wgpu::MetalPackedFormat::None; 8],
                    any_alpha_one: false,
                    alpha_one_mask: 0,
                }
            } else {
                let target_fmt = t.target_format(space);
                let view = if t.volume {
                    let (raw, srgb) = &t.volume_targets[mip as usize];
                    if space == 1 {
                        srgb.as_ref().unwrap_or(raw)
                    } else {
                        raw
                    }
                    .clone()
                } else {
                    let tex = &t.texture;
                    t.color_target_views
                        .entry((mip, layer, space))
                        .or_insert_with(|| {
                            tex.create_view(&wgpu::TextureViewDescriptor {
                                format: Some(target_fmt),
                                usage: resources::view_usage(tex, Some(target_fmt)),
                                dimension: Some(wgpu::TextureViewDimension::D2),
                                base_mip_level: mip,
                                mip_level_count: Some(1),
                                base_array_layer: layer,
                                array_layer_count: Some(1),
                                ..Default::default()
                            })
                        })
                        .clone()
                };
                let (color_view, resolve, samples) = match &t.msaa {
                    Some((raw, srgb)) if mip == 0 => {
                        let samples = match (srgb, space) {
                            (Some(srgb), 1) => srgb.clone(),
                            _ => raw.clone(),
                        };
                        (samples, Some(view), t.samples)
                    }
                    _ => (view, None, 1),
                };
                let generate_mips = t.auto_generate_mips
                    && mip == 0
                    && t.mip_count > 1
                    && !resources::is_integer(t.texture.format());
                Target {
                    color: Some(color_view),
                    depth_slice: t.volume.then_some(layer),
                    resolve,
                    samples,
                    depth_format: depth_view.as_ref().and(t.depth_format()),
                    depth: depth_view,
                    format: Some(t.target_format(space)),
                    alpha_one: t.format == texture_format::RGB16_SNORM,
                    width: (t.width >> mip).max(1),
                    height: (t.height >> mip).max(1),
                    subresource: (layer, mip),
                    screen: false,
                    screen_like,
                    extra: Vec::new(),
                    texture: Some((t.texture.clone(), layer, mip)),
                    auto_mips: generate_mips && !t.defer_mips,
                    defer_mips: (generate_mips && t.defer_mips)
                        .then_some((t.target_format(self.targets.color_space), t.native_packed)),
                    packed: t.packed,
                    native_packed: t.native_packed,
                    cached_extra_formats: [None; 7],
                    cached_packed_formats: {
                        let mut p = [wgpu::MetalPackedFormat::None; 8];
                        p[0] = t.native_packed;
                        p
                    },
                    any_alpha_one: t.format == texture_format::RGB16_SNORM,
                    alpha_one_mask: u8::from(t.format == texture_format::RGB16_SNORM),
                }
            }
        };
        if depth == commands::NO_TEXTURE {
            target.depth = None;
            target.depth_format = None;
        } else if depth != 0 && depth != color {
            let separate = self
                .resources
                .textures
                .get(&depth)
                .and_then(|d| Some((d.depth.clone()?, d.depth_format()?)));
            target.depth_format = separate.as_ref().map(|(_, format)| *format);
            target.depth = separate.map(|(view, _)| view);
        }
        if target.color.is_none() && target.depth.is_none() {
            // A depth-only target paired with no depth (or a texture without one): nothing to
            // draw into (unmeasured).
            self.warn_once(WarnKey::Two(WarnKind::RtNoAttachment, color, depth), || {
                format!("depth-only render target {color} is bound without a depth buffer: draws and clears skipped")
            });
            return None;
        }
        Some(target)
    }

    /// Whether a target command keeps the same framebuffer attachments.
    fn same_target(&self, color: u64, depth: u64, mip: i32, slice: i32, extra: &[u64]) -> bool {
        self.targets.target_handles == (color, depth)
            && self.state.target.as_ref().is_some_and(|target| {
                target.subresource == (slice.max(0) as u32, mip.max(0) as u32)
                    && target.extra.len() == extra.len()
                    && target.extra.iter().zip(extra).all(|(bound, handle)| {
                        bound
                            .texture
                            .as_ref()
                            .zip(self.resources.textures.get(handle))
                            .is_some_and(|((texture, _, _), resource)| *texture == resource.texture)
                    })
            })
    }

    /// Pending automatic updates become visible when drawing prepares new attachments,
    /// including a new slice of a volume (renderapi volumeMore.* and volumeAuto.*).
    fn process_mips(&mut self, operations: &mut Vec<Op>) {
        for (texture, (format, packed)) in self.targets.pending_mips.drain() {
            self.batch.pending_texture_storage.insert(texture.clone());
            let layers = texture.depth_or_array_layers();
            operations.push(Op::Mips(texture, format, packed, layers));
        }
    }

    fn defer_target_mips(&mut self) {
        let Some(target) = self.state.target.as_ref() else {
            return;
        };
        for (format, image) in std::iter::once((target.defer_mips, &target.texture)).chain(
            target
                .extra
                .iter()
                .map(|extra| (extra.defer_mips, &extra.texture)),
        ) {
            if let (Some(format), Some((texture, _, _))) = (format, image) {
                self.targets.pending_mips.insert(texture.clone(), format);
            }
        }
    }

    /// A packed target's level drawn into is packed again before anything reads it: before
    /// other attachments are prepared, a copy, and the end of each submission's work.
    fn mark_packed(&mut self, target: &Target) {
        let size = wgpu::Extent3d {
            width: target.width,
            height: target.height,
            depth_or_array_layers: 1,
        };
        let colors = std::iter::once((target.packed, target.native_packed, &target.texture)).chain(
            target
                .extra
                .iter()
                .map(|e| (e.packed, e.native_packed, &e.texture)),
        );
        for (packed, native_packed, image) in colors {
            if native_packed != wgpu::MetalPackedFormat::None {
                continue;
            }
            let kind = match packed {
                owned::PACKED_565 => CopyKind::Packed565,
                owned::PACKED_5551 => CopyKind::Packed5551,
                owned::PACKED_4444 => CopyKind::Packed4444,
                _ => continue,
            };
            let Some((texture, layer, level)) = image else {
                continue;
            };
            if texture.format() != wgpu::TextureFormat::Rgba8Unorm {
                self.warn_once(WarnKey::Format(WarnKind::PackedFormat, texture.format()), || {
                    "a packed render target is not stored as linear RGBA8: its channel bits are not kept".into()
                });
                continue;
            }
            self.targets
                .pending_packed
                .insert((texture.clone(), *level, *layer), (size, kind));
        }
    }

    /// Each pending packed level drawn again in its channels' bits (`PACKED_TEXELS_WGSL`).
    fn process_packed(&mut self, operations: &mut Vec<Op>) {
        for ((texture, mip, layer), (size, kind)) in self.targets.pending_packed.drain() {
            let origin = wgpu::Origin3d {
                x: 0,
                y: 0,
                z: layer,
            };
            operations.push(Op::Copy(Copy {
                channels: Some(ChannelCopy {
                    source: texture.create_view(&wgpu::TextureViewDescriptor {
                        label: Some("unbound packed texels"),
                        dimension: Some(wgpu::TextureViewDimension::D2),
                        base_mip_level: mip,
                        mip_level_count: Some(1),
                        base_array_layer: layer,
                        array_layer_count: Some(1),
                        ..Default::default()
                    }),
                    size,
                    transfer: ChannelTransfer::Storage(kind),
                }),
                source: texture.clone(),
                source_mip: mip,
                source_origin: origin,
                destination: texture,
                destination_mip: mip,
                destination_origin: origin,
                size,
            }));
        }
    }

    fn prepare_framebuffer(&mut self, operations: &mut Vec<Op>) {
        if self.targets.framebuffer_dirty {
            self.process_packed(operations);
            self.process_mips(operations);
            self.defer_target_mips();
            self.targets.framebuffer_dirty = false;
        }
    }

    fn new_pass(&mut self, target: Arc<Target>) -> Pass {
        self.mark_packed(&target);
        if target.auto_mips
            && let Some((texture, _, _)) = &target.texture
        {
            self.batch.pending_texture_storage.insert(texture.clone());
        }
        for extra in &target.extra {
            if extra.auto_mips
                && let Some((texture, _, _)) = &extra.texture
            {
                self.batch.pending_texture_storage.insert(texture.clone());
            }
        }
        // Vulkan publishes both aspects after ordinary attachment writes. OpenGL retains its
        // published image until a clear, shader read or explicit self-resolve.
        #[cfg(target_os = "linux")]
        let native_depth = if self.gpu.vulkan_plugins.is_some() {
            let handle = if self.targets.target_handles.1 == 0 {
                self.targets.target_handles.0
            } else {
                self.targets.target_handles.1
            };
            self.native_depth_publication(handle).filter(|r| {
                r.native.is_some()
                    && target
                        .depth
                        .as_ref()
                        .is_some_and(|d| d.texture() == r.source.texture())
            })
        } else {
            None
        };
        #[cfg(not(target_os = "linux"))]
        let native_depth = None;
        let mut pass = Pass {
            native_depth,
            target,
            seed: None,
            color_load: wgpu::LoadOp::Load,
            extra_color_loads: Vec::new(),
            depth_clear: None,
            items: self.batch.pass_item_pool.pop_front().unwrap_or_default(),
            args: Vec::new(),
            windows: Vec::new(),
            writes_buffers: false,
            msaa_marked: false,
            depth_marked: false,
        };
        if pass.target.screen {
            if !self.targets.screen_touched {
                // The frame's screen starts as the previous frame left it, color and depth (the
                // depth buffer is the ring's): the Editor's Game view keeps them, so a first camera
                // that clears only depth, or nothing, draws over the last frame (Manual, Camera:
                // Don't Clear; measured: tests/projects/camerastack *.first.*). The first frame and
                // a new size start transparent black (tests/projects/screenread).
                pass.seed = self.previous_screen();
                if pass.seed.is_none() {
                    pass.color_load = wgpu::LoadOp::Clear(wgpu::Color::TRANSPARENT);
                    pass.depth_clear = Some((self.gpu.conventions.depth(1.0), 0));
                }
            }
            self.targets.screen_touched = true;
            self.targets.screen_in_pending_batch = true;
        }
        pass
    }

    /// The previous frame's screen texture, when it has the current screen's size.
    fn previous_screen(&self) -> Option<wgpu::Texture> {
        let previous = self.targets.prev_screen_slot.unwrap_or_else(|| {
            (self.targets.screen_slot + self.targets.screens.len() - 1) % self.targets.screens.len()
        });
        let (width, height) = self.targets.screen_size;
        self.targets.screens[previous]
            .as_ref()
            .filter(|s| s.width == width && s.height == height && self.frame.frame_number > 1)
            .map(|s| s.texture.clone())
    }

    /// Executes commands: plans them, then encodes and queues the work.
    pub fn execute(&mut self, batch: CommandBatch) {
        // Bound each GL context-pin burst so long warmup shader compiles still yield regularly
        // to the presenting thread well below wgpu-hal's context lock timeout.
        const GL_PIN_BURST: std::time::Duration = std::time::Duration::from_millis(50);

        if self.shaders.compiled.has_in_flight_async() {
            self.shaders.compiled.drain_async_completions();
        }
        let resuming = self.has_pending_work();
        self.batch.last_prop_summary = None;
        if !resuming {
            self.reset_pending_batch();
        }
        let time = self.frame.started.elapsed().as_secs_f32();
        let time_bits = time.to_bits();
        if time_bits != self.shader_state.last_camera_time_bits {
            self.shader_state.last_camera_time_bits = time_bits;
            self.shader_state.camera_revision =
                self.shader_state.camera_revision.wrapping_add(1).max(1);
        }
        let device = self.gpu.device.clone();
        let pin_gles = self.gpu.is_gles && !batch.iter().any(|c| matches!(c, Command::Plugin(_)));
        let mut passes: Vec<Op> = if !self.batch.deferred_passes.is_empty() {
            std::mem::take(&mut self.batch.deferred_passes)
        } else {
            let mut v = std::mem::take(&mut self.batch.passes_scratch);
            v.clear();
            v
        };
        // Whether the last pass is still open for the current target.
        let mut open = std::mem::take(&mut self.batch.deferred_open);
        let mut end_frame = false;
        let mut end_frames_seen = 0usize;
        let mut closed_in_encode = false;
        let mut draws = 0usize;
        // The instances an instance multiplier adds to a mesh-instancing call, drawn after its
        // last instance, from its draw, before the next command (`multiplied_instances`).
        let mut added: Option<(MeshInstanceSlot, commands::Draw)> = None;
        let mut cursor = 0usize;
        let command_len = batch.len();
        let mut run_burst = |deadline: Option<std::time::Instant>| -> bool {
            loop {
                if deadline.is_some_and(|until| std::time::Instant::now() >= until) {
                    return false;
                }
                let added_cmd;
                let command: &Command = match added.take() {
                    Some((slot, draw)) => {
                        self.state.mesh_instance = Some(slot);
                        added_cmd = Command::Draw(draw);
                        &added_cmd
                    }
                    None => {
                        if cursor >= command_len {
                            break;
                        }
                        let cmd = &batch[cursor];
                        cursor += 1;
                        cmd
                    }
                };
                if !matches!(command, Command::Plugin(_)) {
                    self.gpu.plugin_pass_open = false;
                }
                match command {
                    &Command::BeginFrame {
                        screen_width,
                        screen_height,
                        color_space,
                        fixed_game_view,
                    } => {
                        // Coalesce offscreen pre-BeginFrame work (compute dispatches, buffer
                        // writes, offscreen copies) into this frame's single CommandEncoder and
                        // queue submission. Only flush here if an unended prior frame already
                        // touched the screen in the pending batch or the batch budget was reached.
                        if self.targets.screen_in_pending_batch
                            || self.exceeds_pending_budget(&passes)
                        {
                            self.flush_ops(&mut passes, &mut open);
                        } else if !passes.is_empty() {
                            self.sync_msaa_targets(None, &mut passes);
                            self.process_packed(&mut passes);
                        }
                        if self.shaders.compiled.has_in_flight_async() {
                            self.shaders.compiled.drain_async_completions();
                        }
                        self.targets.screen_size =
                            (screen_width.max(1) as u32, screen_height.max(1) as u32);
                        self.targets.color_space = color_space.clamp(0, 1);
                        self.frame.fixed_game_view = fixed_game_view;
                        self.frame.frame_is_scene_view = false;
                        self.frame.frame_stats = crate::RenderStats::default();
                        self.frame.frame_started = Instant::now();
                        self.targets.prev_screen_slot = Some(self.targets.screen_slot);
                        let mut next_slot =
                            (self.targets.screen_slot + 1) % self.targets.screens.len();
                        for _ in 0..self.targets.screens.len() {
                            if Some(next_slot) != self.targets.last_scene_slot
                                && Some(next_slot) != self.targets.last_game_slot
                            {
                                break;
                            }
                            next_slot = (next_slot + 1) % self.targets.screens.len();
                        }
                        self.targets.screen_slot = next_slot;
                        self.targets.screen_touched = false;
                        self.frame.frame_number += 1;
                        self.resources.readback.frame(self.frame.frame_number);
                        self.resources
                            .readback_hub
                            .prune_idle(self.frame.frame_number);
                        self.shaders.compute_bindings.frame(self.frame.frame_number);
                        self.batch.staging_ring.prune_idle(self.frame.frame_number);
                        if self.batch.staging_uploads.is_empty()
                            && self.batch.pre_stage_uploads.is_empty()
                            && self
                                .frame
                                .frame_number
                                .saturating_sub(self.batch.staging_high_water_frame)
                                >= STAGING_HIGH_WATER_IDLE_FRAMES
                        {
                            if self.batch.staging_uploads.capacity()
                                > STAGING_HIGH_WATER_BYTES as usize
                            {
                                self.batch.staging_uploads.shrink_to(64 * 1024);
                            }
                            if self.batch.pre_stage_uploads.capacity()
                                > STAGING_HIGH_WATER_BYTES as usize
                            {
                                self.batch.pre_stage_uploads.shrink_to(64 * 1024);
                            }
                        }
                        let cutoff = self
                            .frame
                            .frame_number
                            .saturating_sub(PROGRAM_BINDING_IDLE_FRAMES - 1);
                        if self.frame.frame_number % 60 == 0 {
                            self.shaders
                                .program_texture_groups
                                .retain(|_, (last, _)| *last >= cutoff);
                            self.shaders
                                .program_buffer_groups
                                .retain(|_, (last, _, _)| *last >= cutoff);
                            self.shaders
                                .fast_buffer_bgs
                                .retain(|_, entry| entry.last_frame >= cutoff);
                            for mat in self.resources.materials.values_mut() {
                                mat.fast_texture_bgs
                                    .retain(|_, entry| entry.last_frame >= cutoff);
                                for slot in &mut mat.srp_cache {
                                    if slot.as_deref().is_some_and(|c| c.last_frame < cutoff) {
                                        *slot = None;
                                    }
                                }
                            }
                            let transient_cutoff = self
                                .frame
                                .frame_number
                                .saturating_sub(TRANSIENT_GPU_CACHE_IDLE_FRAMES);
                            self.targets
                                .feedback_copies
                                .retain(|_, (_, _, last)| *last >= transient_cutoff);
                            self.targets
                                .repack_textures
                                .retain(|(_, last)| *last >= transient_cutoff);
                            self.shaders
                                .framebuffer_resolve_groups
                                .retain(|(_, _, _, last)| *last >= transient_cutoff);
                            let grab_cutoff = self
                                .frame
                                .frame_number
                                .saturating_sub(GRAB_TEXTURE_IDLE_FRAMES);
                            let mut stale_grabs = Vec::new();
                            self.targets.grab_last_frame.retain(|&h, last| {
                                if *last < grab_cutoff
                                    && !self.shader_state.globals.iter().any(|(_, v)| {
                                        matches!(
                                            v,
                                            owned::PropertyValue::Texture { handle: th, .. }
                                                if *th == h
                                        )
                                    })
                                {
                                    stale_grabs.push(h);
                                    false
                                } else {
                                    true
                                }
                            });
                            for h in stale_grabs {
                                if let Some(texture) = self.resources.textures.remove(&h) {
                                    self.resources.generation += 1;
                                    self.shaders
                                        .compute_bindings
                                        .release_texture(&texture.texture);
                                    self.shaders.mipmaps.release(&texture.texture);
                                    self.targets.pending_mips.remove(&texture.texture);
                                    self.targets
                                        .pending_packed
                                        .retain(|(t, _, _), _| *t != texture.texture);
                                    self.release_resolve_history(&texture.texture);
                                    self.evict_texture_groups(h);
                                }
                            }
                        }
                        self.state.target = None;
                        self.targets.target_generation =
                            self.targets.target_generation.wrapping_add(1).max(1);
                        self.shader_state.camera_revision =
                            self.shader_state.camera_revision.wrapping_add(1).max(1);
                        self.targets.target_handles = (0, 0);
                        self.targets.target_extra_handles.clear();
                        #[cfg(target_os = "macos")]
                        {
                            // A frame begins its own encoder over the screen (unmeasured).
                            self.gpu.plugin_target_drawn = false;
                            self.gpu.plugin_redirect = Default::default();
                        }
                        self.targets.depth_target = None;
                        self.state.depth_bias = [0.0; 2];
                        self.state.state_override = None;
                        self.state.instanced_batch = None;
                        self.state.draw_index_range = None;
                        open = false;
                    }
                    &Command::ResolveTexture {
                        texture,
                        destination,
                    } => {
                        self.mark_pending_texture(texture);
                        self.mark_pending_texture(destination);
                        if texture == destination {
                            if let Some(depth) = self.native_depth_resolve(texture) {
                                passes.push(Op::DepthBlit(depth));
                                self.mark_depth_dirty(texture);
                            }
                            if let Some(copies) = self.resolve_msaa(texture) {
                                passes.extend(copies.map(Op::Copy));
                            }
                        } else if self
                            .resources
                            .textures
                            .get(&destination)
                            .is_none_or(|t| t.samples == 1)
                        {
                            self.prepare_screen_copy(texture, destination, &mut passes);
                            let source_view = self.bound_resolve_source(texture, destination);
                            if let Some(copy) = self.plan_copy(
                                texture,
                                source_view,
                                [0, 0, -1, -1],
                                destination,
                                [0, 0],
                                [0, 0],
                                false,
                                false,
                            ) {
                                passes.push(Op::Copy(copy));
                            }
                        }
                        open = false;
                    }
                    &Command::ResolveFramebuffer {
                        source,
                        destination,
                        retained,
                        screen_camera,
                        screen_rect,
                    } => {
                        self.mark_pending_texture(source);
                        self.mark_pending_texture(destination);
                        if screen_rect.is_some() {
                            // The camera's intermediate supplies only its rectangle. Outside it
                            // the resolve reads the display that the camera is drawn over.
                            self.prepare_screen_copy(0, destination, &mut passes);
                            if let Some(copy) = self.plan_framebuffer_resolve(
                                0,
                                destination,
                                retained,
                                screen_camera,
                                None,
                            ) {
                                passes.push(Op::Copy(copy));
                            }
                        } else {
                            self.prepare_screen_copy(source, destination, &mut passes);
                        }
                        if let Some(copy) = self.plan_framebuffer_resolve(
                            source,
                            destination,
                            retained,
                            screen_camera,
                            screen_rect,
                        ) {
                            passes.push(Op::Copy(copy));
                        }
                        open = false;
                    }
                    &Command::GenerateMips { texture } => {
                        self.mark_pending_texture(texture);
                        self.process_packed(&mut passes);
                        if let Some(t) = self.resources.textures.get(&texture) {
                            if resources::is_integer(t.texture.format()) {
                                self.warn_once(WarnKey::One(WarnKind::Mips, texture), || format!("GenerateMips cannot filter the integer render texture {texture}: skipped"));
                            } else if t.render_target {
                                self.batch.pending_texture_storage.insert(t.texture.clone());
                                passes.push(Op::Mips(
                                    t.texture.clone(),
                                    t.target_format(self.targets.color_space),
                                    t.native_packed,
                                    t.layers,
                                ));
                            } else {
                                self.warn_once(WarnKey::One(WarnKind::Mips, texture), || {
                                    format!(
                                        "GenerateMips requires a render target ({texture}); skipped"
                                    )
                                });
                            }
                        }
                        open = false;
                    }
                    Command::Plugin(call) => {
                        // The plugin sees everything before it drawn, and draws before what follows.
                        if let Some(h) = self.targets.depth_target {
                            self.flush_depth_copy_if_dirty(h, &mut passes);
                        }
                        // A Metal plugin's encoder over the screen is a use of it: the frame's screen
                        // starts there, as at a pass's first use.
                        #[cfg(target_os = "macos")]
                        if self.gpu.metal_plugins.is_some()
                            && !self.targets.screen_touched
                            && (self.targets.target_handles.0 == 0
                                || self.gpu.plugin_redirect != plugins_metal::Redirect::Target)
                        {
                            let target = self.screen_target(self.targets.color_space);
                            let pass = self.new_pass(target);
                            passes.push(Op::Pass(pass));
                        }
                        self.encode(std::mem::take(&mut passes));
                        self.reset_pending_batch();
                        // Whether the current target's pass was drawing: a plugin event that does not
                        // care where it runs runs inside it on the Vulkan device.
                        self.gpu.plugin_pass_open |= open;
                        self.run_plugin(call);
                        self.mark_current_depth_dirty();
                        open = false;
                        // What the callback drew into a multisampled target's samples reaches the
                        // resolved image through a pass that draws nothing.
                        if std::mem::take(&mut self.gpu.plugins.drew_into_samples)
                            && let Some(target) = self.state.target.clone()
                        {
                            self.sync_msaa_targets(Some(&target), &mut passes);
                            self.prepare_framebuffer(&mut passes);
                            self.mark_msaa_written_if_needed(&target);
                            passes.push(Op::Pass(self.new_pass(target)));
                            open = true;
                        }
                    }
                    Command::EndFrame => {
                        // A packed level is packed before its mips are made from it.
                        self.process_packed(&mut passes);
                        self.process_mips(&mut passes);
                        self.targets.depth_target = None;
                        if !self.targets.screen_touched {
                            // Nothing drew on the screen: keep the previous frame when one exists
                            // at this size, else transparent black (matches the Unity 6000.0.71f1
                            // Editor, tests/projects/onguiimmediate nocam.*, tests/projects/screenread).
                            self.sync_msaa_targets(None, &mut passes);
                            let target = self.screen_target(self.targets.color_space);
                            let pass = self.new_pass(target);
                            passes.push(Op::Pass(pass));
                        }
                        open = false;
                        end_frame = true;
                        end_frames_seen += 1;
                    }
                    &Command::SetTarget {
                        color,
                        depth,
                        mip,
                        slice,
                        extra,
                    } => {
                        let extra = batch.targets(extra);
                        let before_ops = passes.len();
                        #[cfg(target_os = "macos")]
                        {
                            self.gpu.plugin_target_drawn = false;
                            self.gpu.plugin_redirect = Default::default();
                        }
                        // The texture whose depth buffer is attached (the color's own, or another's:
                        // a G-buffer's) is tracked so plugins can flush its depth copy when needed.
                        self.targets.depth_target = depth_owner(color, depth).filter(|h| {
                            self.resources
                                .textures
                                .get(h)
                                .is_some_and(|t| t.depth_copy.is_some())
                        });
                        let changed = !self.same_target(color, depth, mip, slice, extra);
                        let keep_open = !changed
                            && open
                            && self.gpu.conventions.native_metal_packed
                            && passes.len() == before_ops
                            && Self::last_pass_is_native_packed(&passes);
                        self.targets.framebuffer_dirty |= changed;
                        let target_still_valid = !changed
                            && self.state.target.is_some()
                            && self.targets.target_resolved_generation == self.resources.generation
                            && self.targets.target_resolved_color_space == self.targets.color_space
                            && self.targets.target_resolved_no_srgb_write
                                == self.state.no_srgb_write
                            && self.targets.target_resolved_gamma_framebuffer_srgb
                                == self.state.gamma_framebuffer_srgb
                            && self.targets.target_resolved_screen_slot == self.targets.screen_slot
                            && self.targets.target_resolved_screen_size == self.targets.screen_size
                            && self.targets.target_resolved_stand_in
                                == self.targets.screen_stand_in;
                        if target_still_valid {
                            if !self.targets.resolve_history.is_empty()
                                || self.targets.resolve_targets.iter().any(Option::is_some)
                            {
                                let next = self.msaa_targets(self.state.target.as_deref());
                                self.switch_msaa_targets(next, &mut passes);
                            }
                            if let Some(t) = &self.state.target {
                                self.state.viewport = [0.0, 0.0, t.width as f32, t.height as f32];
                                self.state.cached_viewport = None;
                            }
                            open = keep_open && passes.len() == before_ops;
                            continue;
                        }
                        self.targets.target_handles = (color, depth);
                        self.targets.target_extra_handles.clear();
                        self.targets.target_extra_handles.extend_from_slice(extra);
                        self.targets.target_generation =
                            self.targets.target_generation.wrapping_add(1).max(1);
                        self.mark_active_target_textures();
                        self.gpu.plugins.target = (mip, slice);
                        let mut resolved_target = self.resolve_target(color, depth, mip, slice);
                        self.shader_state.camera_revision =
                            self.shader_state.camera_revision.wrapping_add(1).max(1);
                        // Further colors are drawn as the first is stored.
                        let stand_in = self.targets.screen_stand_in;
                        if stand_in != 0 && color != stand_in && extra.contains(&stand_in) {
                            self.warn_once(WarnKey::Tag(WarnKind::StandInExtra), || {
                                "the screen camera's target is a further color of a target: it is drawn as the first color is stored (unmeasured)".into()
                            });
                        }
                        let size = resolved_target
                            .as_ref()
                            .map(|t| (t.width, t.height, t.samples));
                        if let Some((width, height, samples)) = size.filter(|_| !extra.is_empty()) {
                            let limits = self.gpu.device.limits();
                            let max_attachments = limits.max_color_attachments as usize;
                            let max_bytes = limits.max_color_attachment_bytes_per_sample;
                            let mut used_bytes = resolved_target
                                .as_ref()
                                .and_then(|t| t.format)
                                .and_then(|f| f.target_pixel_byte_cost())
                                .unwrap_or(0);
                            let mut further = Vec::new();
                            for e in extra {
                                if 1 + further.len() >= max_attachments {
                                    self.warn_once(WarnKey::One(WarnKind::MrtSize, *e), || {
                                        format!("render target {e} exceeds device max_color_attachments ({max_attachments}): not bound")
                                    });
                                    break;
                                }
                                // Each further color as a target of its own, without depth.
                                let Some(t) =
                                    self.resolve_target(*e, commands::NO_TEXTURE, mip, slice)
                                else {
                                    continue;
                                };
                                if t.width != width || t.height != height || t.samples != samples {
                                    self.warn_once(WarnKey::One(WarnKind::MrtSize, *e), || {
                                        format!("render target {e} differs in size or samples from the first color: not bound")
                                    });
                                    continue;
                                }
                                let (Some(color_view), Some(format)) = (t.color, t.format) else {
                                    continue;
                                };
                                let align = format.target_component_alignment().unwrap_or(1).max(1);
                                let cost = format.target_pixel_byte_cost().unwrap_or(0);
                                let next_bytes =
                                    used_bytes.next_multiple_of(align).saturating_add(cost);
                                if next_bytes > max_bytes {
                                    self.warn_once(WarnKey::One(WarnKind::MrtSize, *e), || {
                                        format!("render target {e} ({format:?}) would use {next_bytes} bytes/sample exceeding device limit {max_bytes}: not bound")
                                    });
                                    // Stop binding further color targets rather than skipping this
                                    // slot, which would shift later attachments to lower @location indices.
                                    break;
                                }
                                used_bytes = next_bytes;
                                further.push(ExtraColor {
                                    color: color_view,
                                    depth_slice: t.depth_slice,
                                    resolve: t.resolve,
                                    format,
                                    alpha_one: t.alpha_one,
                                    texture: t.texture,
                                    auto_mips: t.auto_mips,
                                    defer_mips: t.defer_mips,
                                    packed: t.packed,
                                    native_packed: t.native_packed,
                                });
                            }
                            let target = resolved_target.as_mut().unwrap();
                            target.extra = further;
                            target.refresh_cached_formats();
                        }
                        self.state.target = resolved_target.map(Arc::new);
                        self.targets.target_resolved_generation = self.resources.generation;
                        self.targets.target_resolved_color_space = self.targets.color_space;
                        self.targets.target_resolved_no_srgb_write = self.state.no_srgb_write;
                        self.targets.target_resolved_gamma_framebuffer_srgb =
                            self.state.gamma_framebuffer_srgb;
                        self.targets.target_resolved_screen_slot = self.targets.screen_slot;
                        self.targets.target_resolved_screen_size = self.targets.screen_size;
                        self.targets.target_resolved_stand_in = self.targets.screen_stand_in;
                        if !self.targets.resolve_history.is_empty()
                            || self.targets.resolve_targets.iter().any(Option::is_some)
                        {
                            let next = self.msaa_targets(self.state.target.as_deref());
                            self.switch_msaa_targets(next, &mut passes);
                        }
                        if let Some(t) = &self.state.target {
                            self.state.viewport = [0.0, 0.0, t.width as f32, t.height as f32];
                            self.state.cached_viewport = None;
                        }
                        open = keep_open && passes.len() == before_ops;
                    }
                    &Command::Viewport(v) => {
                        self.state.viewport = v;
                        self.state.cached_viewport = None;
                    }
                    &Command::MeshInstance { index, count } => {
                        self.state.mesh_instance = Some(MeshInstanceSlot {
                            index,
                            count,
                            added: 0,
                            mirrored: false,
                        })
                    }
                    &Command::InstanceMultiplier(multiplier) => {
                        self.state.instance_multiplier = multiplier.max(1)
                    }
                    &Command::ScreenStandIn(texture) => self.targets.screen_stand_in = texture,
                    &Command::DotsDraw(dots) => {
                        self.state.dots_visible.clear();
                        self.state
                            .dots_visible
                            .extend_from_slice(batch.visible(dots.visible));
                        self.state.dots = Some(dots);
                    }
                    &Command::DrawSetup {
                        instances,
                        args,
                        offset,
                        indexed,
                    } => self.state.draw_setup = Some((instances, args, offset, indexed)),
                    &Command::DrawIndices {
                        buffer,
                        size,
                        first,
                        count,
                    } => self.state.draw_indices = Some((buffer, size, first, count)),
                    &Command::DrawShape {
                        topology,
                        base_vertex,
                        count,
                    } => {
                        self.state.draw_shape = Some(DrawShape {
                            topology: shape_topology(topology),
                            base_vertex,
                            count,
                            index16: false,
                        });
                    }
                    &Command::InstancedBatch(inst) => {
                        self.state.instanced_floats.clear();
                        self.state
                            .instanced_floats
                            .extend_from_slice(batch.floats(inst.floats));
                        self.state.instanced_batch = Some(inst);
                    }
                    &Command::DrawIndexRange {
                        first_index,
                        index_count,
                        base_vertex,
                    } => {
                        self.state.draw_index_range = Some((first_index, index_count, base_vertex));
                    }
                    &Command::SrpBatching(enabled) => {
                        self.state.srp_batching = enabled;
                    }
                    &Command::ViewportTag(is_scene_view) => {
                        self.frame.frame_is_scene_view = is_scene_view;
                    }
                    &Command::Camera {
                        view,
                        projection,
                        flags,
                        clip_planes,
                    } => {
                        self.state.view = view;
                        self.state.projection = projection;
                        self.state.cached_gpu_projection = None;
                        self.shader_state.camera_revision =
                            self.shader_state.camera_revision.wrapping_add(1).max(1);
                        // A scriptable pipeline sets the camera variables itself as it sets its
                        // matrices: there they follow every matrix change, as before.
                        if flags & commands::camera::PROPERTIES != 0
                            || !self.shaders.resolver.index.pipeline().is_empty()
                        {
                            self.state.camera = Some((view, projection, clip_planes));
                        }
                        let new_overlay = flags & commands::camera::OVERLAY != 0;
                        let new_invert_culling = flags & commands::camera::INVERT_CULLING != 0;
                        let new_wireframe = flags & commands::camera::WIREFRAME != 0;
                        let new_point_mode = flags & commands::camera::POINT_MODE != 0;
                        self.state.overlay = new_overlay;
                        self.state.invert_culling = new_invert_culling;
                        self.state.wireframe = new_wireframe;
                        self.state.point_mode = new_point_mode;
                        self.state.no_srgb_write = flags & commands::camera::NO_SRGB_WRITE != 0;
                        self.state.gamma_framebuffer_srgb =
                            flags & commands::camera::GAMMA_FRAMEBUFFER_SRGB != 0;
                        self.state.gizmo_draw = flags & commands::camera::GIZMO != 0;
                        if flags & commands::camera::BEGIN != 0 {
                            self.targets.grabbed.clear();
                        }
                    }
                    Command::Global(name, value) => {
                        let name = *name;
                        if let Some(r) = self
                            .shader_state
                            .known_props
                            .random_write_targets
                            .iter()
                            .position(|&k| k == name)
                        {
                            self.shader_state.uav_textures[r] = match value {
                                owned::PropertyValue::Texture { handle, .. } => *handle,
                                _ => 0,
                            };
                        }
                        let globals = Arc::make_mut(&mut self.shader_state.globals);
                        let new_is_tex = matches!(value, owned::PropertyValue::Texture { .. });
                        let new_buf = match value {
                            owned::PropertyValue::Buffer(h) => Some(*h),
                            _ => None,
                        };
                        match self.shader_state.globals_index.position(globals, name) {
                            Some(i) => {
                                if !same_property_value(&globals[i].1, value) {
                                    let old_is_tex = matches!(
                                        globals[i].1,
                                        owned::PropertyValue::Texture { .. }
                                    );
                                    let old_is_buf =
                                        matches!(globals[i].1, owned::PropertyValue::Buffer(_));
                                    globals[i].1 = value.clone();
                                    self.shader_state.globals_revision =
                                        self.shader_state.globals_revision.wrapping_add(1);
                                    if old_is_tex || new_is_tex {
                                        self.shader_state.global_textures_revision = self
                                            .shader_state
                                            .global_textures_revision
                                            .wrapping_add(1);
                                    }
                                    if old_is_buf || new_buf.is_some() {
                                        if let Some(h) = new_buf {
                                            self.shader_state.global_buffers.insert(name, h);
                                        } else {
                                            self.shader_state.global_buffers.remove(&name);
                                        }
                                        self.shader_state.global_buffers_revision = self
                                            .shader_state
                                            .global_buffers_revision
                                            .wrapping_add(1);
                                        self.refresh_has_global_shadow_buffer();
                                    }
                                }
                            }
                            None => {
                                globals.push((name, value.clone()));
                                self.shader_state.globals_revision =
                                    self.shader_state.globals_revision.wrapping_add(1);
                                if new_is_tex {
                                    self.shader_state.global_textures_revision =
                                        self.shader_state.global_textures_revision.wrapping_add(1);
                                }
                                if let Some(h) = new_buf {
                                    self.shader_state.global_buffers.insert(name, h);
                                    self.shader_state.global_buffers_revision =
                                        self.shader_state.global_buffers_revision.wrapping_add(1);
                                    self.refresh_has_global_shadow_buffer();
                                }
                            }
                        }
                    }
                    &Command::RenderPipeline(tag) => {
                        if self.shaders.resolver.set_pipeline(tag.as_str()) {
                            // Materials draw with the SubShader the new pipeline runs.
                            self.shaders.error_program = None;
                            let handles: Vec<u64> =
                                self.resources.materials.keys().copied().collect();
                            for handle in handles {
                                let material =
                                    self.resources.materials[&handle].resolved.material.clone();
                                let resolved = self.shaders.resolver.resolve(&material);
                                self.resources
                                    .materials
                                    .insert(handle, GpuMaterial::new(resolved));
                            }
                        }
                    }
                    &Command::PassTags(tags) => {
                        let tags = batch.names(tags);
                        if self.shader_state.pass_tags.as_slice() != tags {
                            self.shader_state.pass_tags.clear();
                            self.shader_state.pass_tags.extend_from_slice(tags);
                            self.shader_state.pass_tags_id =
                                if self.shader_state.pass_tags.is_empty() {
                                    0
                                } else if let Some(&id) = self
                                    .shader_state
                                    .pass_tags_sets
                                    .get(&self.shader_state.pass_tags)
                                {
                                    id
                                } else {
                                    let id = self.shader_state.pass_tags_sets.len() as u32 + 1;
                                    self.shader_state
                                        .pass_tags_sets
                                        .insert(self.shader_state.pass_tags.clone(), id);
                                    id
                                };
                        }
                    }
                    &Command::DepthBias { bias, slope } => {
                        // Toward the far plane in the device's depth direction.
                        let sign = if self.gpu.conventions.reversed_z {
                            -1.0
                        } else {
                            1.0
                        };
                        self.state.depth_bias = [bias * sign, slope * sign];
                    }
                    &Command::StateOverride(o) => {
                        self.state.state_override = o;
                    }
                    &Command::ColorSpace(space) => self.targets.color_space = space.clamp(0, 1),
                    &Command::DefaultRenderingLayer(bits) => {
                        self.targets.default_rendering_layer = bits
                    }
                    &Command::SignalFence(sequence) => {
                        if sequence > 0 {
                            let flushed = self.flush_ops(&mut passes, &mut open);
                            self.signal_graphics_fence(sequence, !flushed);
                        }
                    }
                    &Command::MipmapLimit(limit) => {
                        let limit = limit.max(0) as u32;
                        if limit != self.resources.mipmap_limit {
                            self.resources.mipmap_limit = limit;
                            let limited: Vec<u64> = self
                                .resources
                                .texture_mip_limits
                                .iter()
                                .filter(|(_, (_, fixed))| !fixed)
                                .map(|(&handle, _)| handle)
                                .collect();
                            for handle in limited {
                                self.apply_mip_base(handle);
                            }
                        }
                    }
                    &Command::SetShadowSamplingMode {
                        texture,
                        compare,
                        filter,
                    } => {
                        self.evict_texture_groups(texture);
                        if let Some(t) = self.resources.textures.get_mut(&texture)
                            && t.depth_texture.is_some()
                        {
                            let filter_changed = filter.is_some_and(|f| t.sampler_key.filter != f);
                            if t.depth_compare != Some(compare) || filter_changed {
                                self.shaders.compute_bindings.release_sampler(&t.texture);
                            }
                            self.resources.generation += 1;
                            t.depth_compare = Some(compare);
                            if let Some(f) = filter {
                                t.sampler_key.filter = f;
                            }
                            t.generation = self.resources.generation;
                            t.bind_groups = [None, None];
                        }
                    }
                    &Command::Anisotropy {
                        mode,
                        forced_min,
                        global_max,
                    } => {
                        let anisotropy = [mode, forced_min, global_max];
                        if anisotropy != self.resources.anisotropy {
                            self.resources.anisotropy = anisotropy;
                            // Cached bind groups hold samplers of the old anisotropy levels.
                            self.shaders.texture_group_epoch =
                                self.shaders.texture_group_epoch.wrapping_add(1).max(1);
                            self.shaders.program_texture_groups.clear();
                            for mat in self.resources.materials.values_mut() {
                                mat.fast_texture_bgs.clear();
                                mat.srp_cache = Default::default();
                            }
                            for texture in self
                                .resources
                                .textures
                                .values_mut()
                                .chain(self.resources.defaults.values_mut())
                            {
                                texture.bind_groups = [None, None];
                            }
                            self.shaders.depth_main_groups.clear();
                        }
                    }
                    &Command::Keyword(name, on) => {
                        let present = self.shader_state.keywords.iter().position(|k| *k == name);
                        let changed = match (present, on) {
                            (None, true) => {
                                self.shader_state.keywords.push(name);
                                true
                            }
                            (Some(i), false) => {
                                self.shader_state.keywords.remove(i);
                                true
                            }
                            _ => false,
                        };
                        if changed {
                            self.shader_state.keyword_scratch.clear();
                            self.shader_state
                                .keyword_scratch
                                .extend_from_slice(&self.shader_state.keywords);
                            self.shader_state.keyword_scratch.sort_unstable();
                            if let Some(&id) = self
                                .shader_state
                                .keyword_sets
                                .get(self.shader_state.keyword_scratch.as_slice())
                            {
                                self.shader_state.keyword_set = id;
                            } else {
                                let next = self.shader_state.keyword_sets.len() as u32 + 1;
                                self.shader_state
                                    .keyword_sets
                                    .insert(self.shader_state.keyword_scratch.clone(), next);
                                self.shader_state.keyword_set = next;
                            }
                        }
                    }
                    &Command::Clear {
                        flags,
                        color,
                        depth,
                        stencil,
                    } => {
                        let Some(target) = self.state.target.clone() else {
                            continue;
                        };
                        self.mark_active_target_textures();
                        self.sync_msaa_targets(Some(&target), &mut passes);
                        if self.targets.framebuffer_dirty {
                            self.prepare_framebuffer(&mut passes);
                        }
                        // Emulated packed 16-bit targets (`native_packed == None`) quantize drawn
                        // texels between draws inside the same encoder so additive/alpha blends
                        // read quantized channel precision (tests/projects/samplerstates).
                        if !self.targets.pending_packed.is_empty() {
                            self.process_packed(&mut passes);
                            open = false;
                        }
                        if !open {
                            let pass = self.new_pass(target.clone());
                            passes.push(Op::Pass(pass));
                            open = true;
                        }
                        let clear_color =
                            target.color.is_some() && flags & commands::clear::COLOR != 0;
                        if clear_color {
                            self.mark_msaa_written_if_needed(&target);
                        }
                        let color = match target.format {
                            Some(format)
                                if target.native_packed == wgpu::MetalPackedFormat::None =>
                            {
                                resources::unorm8_clear(format, color)
                            }
                            _ => color,
                        };
                        let clear_depth =
                            flags & (commands::clear::DEPTH | commands::clear::STENCIL) != 0;
                        if target.depth.is_some() && clear_depth {
                            self.mark_current_depth_dirty();
                        }
                        let viewport = self.state.viewport;
                        let full = viewport[0] <= 0.0
                            && viewport[1] <= 0.0
                            && viewport[0] + viewport[2] >= target.width as f32
                            && viewport[1] + viewport[3] >= target.height as f32;
                        // Integer targets are cleared by a pass's load (the clear pipeline writes
                        // floats): a whole-target clear after draws starts a pass of its own.
                        let integer = target.format.is_some_and(resources::is_integer);
                        if full
                            && integer
                            && (clear_color || clear_depth)
                            && !last_pass(&mut passes).items.is_empty()
                        {
                            let pass = self.new_pass(target.clone());
                            passes.push(Op::Pass(pass));
                        }
                        let conventions = self.gpu.conventions;
                        let pass = last_pass(&mut passes);
                        if full && pass.items.is_empty() {
                            // Each color's own packing rounds this when the pass begins.
                            if clear_color {
                                pass.color_load = wgpu::LoadOp::Clear(wgpu::Color {
                                    r: color[0] as f64,
                                    g: color[1] as f64,
                                    b: color[2] as f64,
                                    a: color[3] as f64,
                                });
                            }
                            if clear_depth {
                                pass.depth_clear =
                                    Some((self.gpu.conventions.depth(depth), stencil));
                            }
                        } else if clear_color || clear_depth {
                            let pipeline = self.shaders.pipelines.clear(
                                &device,
                                ClearKey {
                                    format: target.format,
                                    extra: target.extra_formats(),
                                    packed: target.packed_formats(),
                                    depth: target.depth_format,
                                    samples: target.samples,
                                    color: clear_color,
                                    clear_depth,
                                },
                            );
                            // The clear program writes one color: the first color's packing
                            // (native Metal packed targets quantize in hardware).
                            let mut color = if target.native_packed != wgpu::MetalPackedFormat::None
                            {
                                color
                            } else {
                                packed_clear(
                                    conventions,
                                    target.packed,
                                    level_of(&target.texture),
                                    color,
                                )
                            };
                            if target.alpha_one {
                                color[3] = 1.0;
                            }
                            let color = if let Some(format) = target.format.filter(|_| integer) {
                                let c = resources::integer_clear_with_mode(
                                    format,
                                    wgpu::Color {
                                        r: color[0] as f64,
                                        g: color[1] as f64,
                                        b: color[2] as f64,
                                        a: color[3] as f64,
                                    },
                                    conventions.integer_clear_truncates_float,
                                );
                                let signed = format.sample_type(None, None)
                                    == Some(wgpu::TextureSampleType::Sint);
                                [c.r, c.g, c.b, c.a].map(|v| {
                                    f32::from_bits(if signed { v as i32 as u32 } else { v as u32 })
                                })
                            } else {
                                color
                            };
                            let offset = self.push_uniform(DrawUniform {
                                color,
                                misc: [self.gpu.conventions.depth(depth), 0.0, 0.0, 0.0],
                                ..Zeroable::zeroed()
                            });
                            last_pass(&mut passes)
                                .items
                                .push(PassItem::Clear(pipeline, offset, viewport));
                        }
                        if clear_depth {
                            if let Some(resolve) =
                                self.native_depth_resolve(if self.targets.target_handles.1 == 0 {
                                    self.targets.target_handles.0
                                } else {
                                    self.targets.target_handles.1
                                })
                            {
                                passes.push(Op::DepthBlit(resolve));
                                open = false;
                            }
                        }
                    }
                    Command::Draw(draw) => {
                        let mut draw = *draw;
                        #[cfg(target_os = "macos")]
                        {
                            self.gpu.plugin_target_drawn = true;
                            self.gpu.plugin_redirect = Default::default();
                        }
                        if self.batch.last_pending_mesh != draw.mesh {
                            self.batch.pending_mesh_handles.insert(draw.mesh);
                            self.batch.last_pending_mesh = draw.mesh;
                        }
                        self.mark_active_target_textures();
                        if draw.main_texture != 0 {
                            self.mark_pending_texture(draw.main_texture);
                        }
                        if self.sync_mesh_buffers(draw.mesh, &mut passes) {
                            open = false;
                        }
                        let mesh_instance = self.state.mesh_instance.take();
                        let first_instance = mesh_instance.map_or(0, |m| m.index);
                        let dots = self.state.dots.take();
                        let dots_visible = if dots.is_some() {
                            std::mem::take(&mut self.state.dots_visible)
                        } else {
                            Vec::new()
                        };
                        let instanced_batch = self.state.instanced_batch.take();
                        let instanced_floats = if instanced_batch.is_some() {
                            std::mem::take(&mut self.state.instanced_floats)
                        } else {
                            Vec::new()
                        };
                        let index_range = self.state.draw_index_range.take();
                        // Taken first: a draw's indices and shape never pass to a later draw.
                        let indices = self.state.draw_indices.take();
                        let raw_shape = self.state.draw_shape.take();
                        // When the framebuffer only needs deferred mips (no pending packed/mips
                        // ops to flush), prepare it up front so pass-opening draws after an
                        // uncleared SetTarget still hit the zero-Vec SRP fast path.
                        if self.targets.framebuffer_dirty
                            && self.targets.pending_packed.is_empty()
                            && self.targets.pending_mips.is_empty()
                            && self.state.target.is_some()
                        {
                            self.defer_target_mips();
                            self.targets.framebuffer_dirty = false;
                        }
                        let mut tried_srp_cache = false;
                        // Direct zero-Vec fast path for simple, DOTS (including indirect GPU-culled
                        // draws), and GPU-instanced SRP draws (including the first draw of a pass
                        // when `!open`): avoids `planned_scratch` and falls back to `plan_draw` on
                        // cache miss.
                        let simple_draw_setup_ok = match self.state.draw_setup {
                            None => true,
                            Some((_, args, offset, indexed)) => {
                                args != 0
                                    && self.gpu.conventions.indirect_instance_id_from_start
                                    && self.resources.buffers.get(&args).is_some_and(|b| {
                                        let size = if indexed { INDIRECT_ARGS_SLOT } else { 16 };
                                        u64::from(offset) % 4 == 0
                                            && u64::from(offset) + size <= b.buffer.size()
                                    })
                            }
                        };
                        if !self.targets.framebuffer_dirty
                            && self.targets.pending_packed.is_empty()
                            && mesh_instance.is_none()
                            && indices.is_none()
                            && simple_draw_setup_ok
                            && self.state.instance_multiplier == 1
                            && self.state.srp_batching
                            && self.shader_state.uav_textures == [0; 8]
                            && !trace_render()
                            && trace_uniforms().is_none()
                        {
                            let overrides = batch.properties(draw.properties);
                            let dots_ref = dots.as_ref().map(|d| (d, dots_visible.as_slice()));
                            let inst_ref = instanced_batch
                                .as_ref()
                                .map(|b| (b, instanced_floats.as_slice()));
                            let simple_shape = raw_shape.unwrap_or_default();
                            let is_indirect_args = self.state.draw_setup.is_some();
                            if open
                                && let Some(Op::Pass(pass)) = passes.last_mut()
                                && self
                                    .state
                                    .target
                                    .as_ref()
                                    .is_some_and(|t| Arc::ptr_eq(t, &pass.target))
                            {
                                tried_srp_cache = true;
                                match self.try_plan_simple_srp_draw(
                                    &draw,
                                    overrides,
                                    &pass.target,
                                    time,
                                    dots_ref,
                                    inst_ref,
                                    index_range,
                                    simple_shape,
                                    is_indirect_args,
                                ) {
                                    SimpleSrpResult::Hit(mut d) => {
                                        if instanced_batch.is_some() {
                                            self.state.instanced_floats = instanced_floats;
                                        }
                                        if let Some(dots_val) = &dots {
                                            let vis_len = dots_visible.len();
                                            self.state.dots_visible = dots_visible;
                                            if dots_val.indirect == 0 {
                                                if vis_len == 0 {
                                                    self.state.draw_setup = None;
                                                    continue;
                                                }
                                                d.instances = vis_len as u32;
                                            }
                                        }
                                        let mut has_indirect = false;
                                        if let Some((_, args, offset, indexed)) =
                                            self.state.draw_setup.take()
                                        {
                                            self.batch.pending_buffer_handles.insert(args);
                                            let source = self
                                                .resources
                                                .buffers
                                                .get(&args)
                                                .expect("validated indirect args")
                                                .buffer
                                                .clone();
                                            d.indirect = Some((source, u64::from(offset), indexed));
                                            has_indirect = true;
                                        }
                                        let window_copy = d.window.take();
                                        let need_new_pass = pass.writes_buffers
                                            && (window_copy.is_some() || has_indirect);
                                        if need_new_pass {
                                            let target = pass.target.clone();
                                            let mut next_pass = self.new_pass(target);
                                            if let Some(copy) = window_copy {
                                                next_pass.windows.push(copy);
                                            }
                                            self.draw_from_first_vertex(&mut d);
                                            draws += 1;
                                            let need_depth = next_pass.target.depth.is_some();
                                            next_pass.msaa_marked = true;
                                            next_pass.depth_marked = need_depth;
                                            next_pass.items.push(PassItem::Draw(d));
                                            self.mark_msaa_written_if_needed(&next_pass.target);
                                            if need_depth {
                                                self.mark_current_depth_dirty();
                                            }
                                            passes.push(Op::Pass(next_pass));
                                            continue;
                                        }
                                        if let Some(copy) = window_copy {
                                            pass.windows.push(copy);
                                        }
                                        self.draw_from_first_vertex(&mut d);
                                        draws += 1;
                                        let need_msaa = !pass.msaa_marked;
                                        let need_depth =
                                            pass.target.depth.is_some() && !pass.depth_marked;
                                        if need_msaa {
                                            pass.msaa_marked = true;
                                        }
                                        if need_depth {
                                            pass.depth_marked = true;
                                        }
                                        pass.items.push(PassItem::Draw(d));
                                        if need_msaa {
                                            self.mark_msaa_written_if_needed(&pass.target);
                                        }
                                        if need_depth {
                                            self.mark_current_depth_dirty();
                                        }
                                        continue;
                                    }
                                    SimpleSrpResult::Skip => {
                                        if instanced_batch.is_some() {
                                            self.state.instanced_floats = instanced_floats;
                                        }
                                        if dots.is_some() {
                                            self.state.dots_visible = dots_visible;
                                        }
                                        self.state.draw_setup = None;
                                        continue;
                                    }
                                    SimpleSrpResult::Miss => {}
                                }
                            } else if !open && let Some(target) = self.state.target.clone() {
                                tried_srp_cache = true;
                                match self.try_plan_simple_srp_draw(
                                    &draw,
                                    overrides,
                                    &target,
                                    time,
                                    dots_ref,
                                    inst_ref,
                                    index_range,
                                    simple_shape,
                                    is_indirect_args,
                                ) {
                                    SimpleSrpResult::Hit(mut d) => {
                                        if instanced_batch.is_some() {
                                            self.state.instanced_floats = instanced_floats;
                                        }
                                        if let Some(dots_val) = &dots {
                                            let vis_len = dots_visible.len();
                                            self.state.dots_visible = dots_visible;
                                            if dots_val.indirect == 0 {
                                                if vis_len == 0 {
                                                    self.state.draw_setup = None;
                                                    continue;
                                                }
                                                d.instances = vis_len as u32;
                                            }
                                        }
                                        if let Some((_, args, offset, indexed)) =
                                            self.state.draw_setup.take()
                                        {
                                            self.batch.pending_buffer_handles.insert(args);
                                            let source = self
                                                .resources
                                                .buffers
                                                .get(&args)
                                                .expect("validated indirect args")
                                                .buffer
                                                .clone();
                                            d.indirect = Some((source, u64::from(offset), indexed));
                                        }
                                        self.sync_msaa_targets(Some(&target), &mut passes);
                                        let mut pass = self.new_pass(target);
                                        if let Some(copy) = d.window.take() {
                                            pass.windows.push(copy);
                                        }
                                        self.draw_from_first_vertex(&mut d);
                                        draws += 1;
                                        let need_depth = pass.target.depth.is_some();
                                        pass.msaa_marked = true;
                                        pass.depth_marked = need_depth;
                                        pass.items.push(PassItem::Draw(d));
                                        self.mark_msaa_written_if_needed(&pass.target);
                                        if need_depth {
                                            self.mark_current_depth_dirty();
                                        }
                                        passes.push(Op::Pass(pass));
                                        open = true;
                                        continue;
                                    }
                                    SimpleSrpResult::Skip => {
                                        if instanced_batch.is_some() {
                                            self.state.instanced_floats = instanced_floats;
                                        }
                                        if dots.is_some() {
                                            self.state.dots_visible = dots_visible;
                                        }
                                        self.state.draw_setup = None;
                                        continue;
                                    }
                                    SimpleSrpResult::Miss => {}
                                }
                            }
                        }
                        let shape = DrawShape {
                            index16: indices.is_some_and(|i| i.1 != commands::DRAW_INDEX32_SIZE),
                            ..raw_shape.unwrap_or_default()
                        };
                        let Some(target) = self.state.target.clone() else {
                            if dots.is_some() {
                                self.state.dots_visible = dots_visible;
                            }
                            if instanced_batch.is_some() {
                                self.state.instanced_floats = instanced_floats;
                            }
                            if self.targets.target_handles.0 != commands::NO_TEXTURE {
                                self.warn_once(WarnKey::Tag(WarnKind::DrawNoTarget), || {
                                    "a draw came before any render target was set: skipped".into()
                                });
                            }
                            continue;
                        };
                        if !open {
                            self.sync_msaa_targets(Some(&target), &mut passes);
                        }
                        if self.targets.framebuffer_dirty {
                            self.prepare_framebuffer(&mut passes);
                        }
                        // Emulated packed 16-bit targets (`native_packed == None`) quantize drawn
                        // texels between draws inside the same encoder so additive/alpha blends
                        // read quantized channel precision (tests/projects/samplerstates).
                        if !self.targets.pending_packed.is_empty() {
                            self.process_packed(&mut passes);
                            open = false;
                        }
                        if !open {
                            let pass = self.new_pass(target.clone());
                            passes.push(Op::Pass(pass));
                            open = true;
                        }
                        if !self.batch.depth_reads.is_empty() {
                            self.batch.depth_reads.clear();
                        }
                        if !self.batch.pre_draw.is_empty() {
                            self.batch.pre_draw.clear();
                        }
                        if !self.batch.pre_copies.is_empty() {
                            self.batch.pre_copies.clear();
                        }
                        let mut planned = std::mem::take(&mut self.batch.planned_scratch);
                        planned.clear();
                        let overrides = batch.properties(draw.properties);
                        let mut gpu_batch_fallback =
                            instanced_batch.is_some() && self.state.instance_multiplier > 1;
                        let mesh_batch_limits = if gpu_batch_fallback {
                            None
                        } else {
                            self.plan_draw(
                                &draw,
                                overrides,
                                &target,
                                time,
                                mesh_instance,
                                dots.as_ref().map(|d| (d, dots_visible.as_slice())),
                                instanced_batch
                                    .as_ref()
                                    .map(|b| (b, instanced_floats.as_slice())),
                                index_range,
                                shape,
                                !tried_srp_cache,
                                &mut planned,
                                &mut gpu_batch_fallback,
                            )
                        };
                        if gpu_batch_fallback && let Some(inst) = instanced_batch {
                            self.batch.last_prop_summary = None;
                            planned.clear();
                            self.batch.depth_reads.clear();
                            self.batch.pre_draw.clear();
                            self.batch.pre_copies.clear();
                            let count = inst.count as usize;
                            let has_lm =
                                inst.flags & commands::INSTANCED_BATCH_HAS_LIGHTMAP_ST != 0;
                            let has_lod = inst.flags & commands::INSTANCED_BATCH_HAS_LOD_FADE != 0;
                            let has_tp =
                                inst.flags & commands::INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA != 0;
                            let lm_start = count * 16;
                            let lod_start = lm_start + if has_lm { count * 4 } else { 0 };
                            let tp_start = lod_start + if has_lod { count * 2 } else { 0 };
                            let lm_prop = has_lm.then(|| PropName::intern("unity_LightmapST"));
                            let lod_prop = has_lod.then(|| PropName::intern("unity_LODFade"));
                            let tp_prop =
                                has_tp.then(|| PropName::intern("_TerrainPatchInstanceData"));
                            let still_motion =
                                inst.flags & commands::INSTANCED_BATCH_STILL_MOTION != 0;
                            let prev_m_prop =
                                still_motion.then(|| PropName::intern("unity_MatrixPreviousM"));
                            let prev_mi_prop =
                                still_motion.then(|| PropName::intern("unity_MatrixPreviousMI"));
                            let mut fb_overrides =
                                std::mem::take(&mut self.batch.instanced_fallback_overrides);
                            for i in 0..count {
                                if (i + 1) * 16 > instanced_floats.len() {
                                    break;
                                }
                                draw.model
                                    .copy_from_slice(&instanced_floats[i * 16..(i + 1) * 16]);
                                let inst_overrides = if has_lm || has_lod || has_tp || still_motion
                                {
                                    fb_overrides.clear();
                                    fb_overrides.extend_from_slice(overrides);
                                    if let (Some(pm), Some(pmi)) = (prev_m_prop, prev_mi_prop) {
                                        fb_overrides
                                            .push((pm, owned::PropertyValue::Matrix(draw.model)));
                                        fb_overrides.push((
                                            pmi,
                                            owned::PropertyValue::Matrix(compiled::inverse(
                                                &draw.model,
                                            )),
                                        ));
                                    }
                                    if let Some(p) = lm_prop
                                        && lm_start + (i + 1) * 4 <= instanced_floats.len()
                                    {
                                        let v = [
                                            instanced_floats[lm_start + i * 4],
                                            instanced_floats[lm_start + i * 4 + 1],
                                            instanced_floats[lm_start + i * 4 + 2],
                                            instanced_floats[lm_start + i * 4 + 3],
                                        ];
                                        fb_overrides.push((p, owned::PropertyValue::Vector(v)));
                                    }
                                    if let Some(p) = lod_prop
                                        && lod_start + (i + 1) * 2 <= instanced_floats.len()
                                    {
                                        let v = [
                                            instanced_floats[lod_start + i * 2],
                                            instanced_floats[lod_start + i * 2 + 1],
                                            0.0,
                                            0.0,
                                        ];
                                        fb_overrides.push((p, owned::PropertyValue::Vector(v)));
                                    }
                                    if let Some(p) = tp_prop
                                        && tp_start + (i + 1) * 4 <= instanced_floats.len()
                                    {
                                        let v = [
                                            instanced_floats[tp_start + i * 4],
                                            instanced_floats[tp_start + i * 4 + 1],
                                            instanced_floats[tp_start + i * 4 + 2],
                                            instanced_floats[tp_start + i * 4 + 3],
                                        ];
                                        fb_overrides.push((p, owned::PropertyValue::Vector(v)));
                                    }
                                    fb_overrides.as_slice()
                                } else {
                                    overrides
                                };
                                let mut ignored = false;
                                let fb_mesh_inst = has_tp.then_some(MeshInstanceSlot {
                                    index: 0,
                                    count: 1,
                                    added: 0,
                                    mirrored: false,
                                });
                                self.batch.last_prop_summary = None;
                                self.plan_draw(
                                    &draw,
                                    inst_overrides,
                                    &target,
                                    time,
                                    fb_mesh_inst,
                                    None,
                                    None,
                                    index_range,
                                    shape,
                                    true,
                                    &mut planned,
                                    &mut ignored,
                                );
                            }
                            self.batch.last_prop_summary = None;
                            self.batch.instanced_fallback_overrides = fb_overrides;
                        }
                        if instanced_batch.is_some() {
                            self.state.instanced_floats = instanced_floats;
                        }
                        if let Some(dots) = &dots {
                            // One instance per visible instance (an empty command draws nothing); an
                            // indirect command's count comes from its arguments buffer (DrawSetup).
                            let visible_len = dots_visible.len();
                            self.state.dots_visible = dots_visible;
                            if dots.indirect == 0 {
                                if visible_len == 0 {
                                    planned.clear();
                                    self.batch.planned_scratch = planned;
                                    continue;
                                }
                                for p in &mut planned {
                                    if let Planned::Draw(p) = p {
                                        p.instances = visible_len as u32;
                                    }
                                }
                            }
                        }
                        // Depth elements the draw samples whose copies lag (made just now or
                        // written since the last copy): copied here, right before this draw.
                        if !self.batch.depth_reads.is_empty() {
                            let mut reads = std::mem::take(&mut self.batch.depth_reads);
                            for (texture, now) in reads.drain() {
                                if let Some(resolve) = self.native_depth_resolve(texture) {
                                    open = false;
                                    passes.push(Op::DepthBlit(resolve));
                                    self.mark_depth_dirty(texture);
                                }
                                if now
                                    || self
                                        .resources
                                        .textures
                                        .get(&texture)
                                        .is_some_and(|t| t.depth_copy_dirty)
                                {
                                    if let Some(copy) = self.depth_copy_op(texture) {
                                        open = false;
                                        passes.push(Op::DepthCopy(copy));
                                        if let Some(t) = self.resources.textures.get_mut(&texture) {
                                            t.depth_copy_dirty = false;
                                        }
                                    }
                                }
                            }
                            self.batch.depth_reads = reads;
                        }
                        if let Some((instances, args, offset, indexed)) =
                            self.state.draw_setup.take()
                        {
                            let mut buffer = (args != 0)
                                .then(|| {
                                    self.batch.pending_buffer_handles.insert(args);
                                    self.resources.buffers.get(&args).map(|b| b.buffer.clone())
                                })
                                .flatten();
                            if args != 0 && buffer.is_none() {
                                self.warn_once(WarnKey::One(WarnKind::ArgsMissing, args), || {
                                    format!("an indirect draw's arguments buffer {args} does not exist: skipped")
                                });
                                self.batch.planned_scratch = planned;
                                continue;
                            }
                            let mut draw_offset = u64::from(offset);
                            if let Some(source) = buffer.take() {
                                let size = if indexed { INDIRECT_ARGS_SLOT } else { 16 };
                                if draw_offset % 4 != 0 || draw_offset + size > source.size() {
                                    self.warn_once(WarnKey::Two(WarnKind::ArgsRange, args, offset as u64), || {
                                        format!("an indirect draw's arguments at byte {offset} of buffer {args} are not 4-byte aligned or lie past its end: skipped")
                                    });
                                    self.batch.planned_scratch = planned;
                                    continue;
                                }
                                let zero_start_instance =
                                    !self.gpu.conventions.indirect_instance_id_from_start;
                                // One copy serves the call's passes: zeroed only when none reads
                                // vertex inputs (whose vertices the first vertex moves).
                                let zero_first_vertex =
                                    self.gpu.conventions.vertex_id_from_draw_start
                                        && planned.iter().all(|p| match p {
                                            Planned::Draw(d) => {
                                                !self
                                                    .shaders
                                                    .compiled
                                                    .program(d.program.0)
                                                    .vertex_inputs
                                            }
                                            _ => true,
                                        });
                                if !self.gpu.indirect_execution {
                                    self.warn_once(
                                        WarnKey::One(WarnKind::IndirectUnsupported, 0),
                                        || {
                                            "indirect draw skipped: adapter lacks INDIRECT_EXECUTION support"
                                                .to_string()
                                        },
                                    );
                                    continue;
                                }
                                if !zero_start_instance && !zero_first_vertex {
                                    // End the open pass if an earlier draw wrote buffers, so the
                                    // indirect read gets a pass boundary after any UAV writes.
                                    if open
                                        && matches!(passes.last(), Some(Op::Pass(pass)) if pass.writes_buffers)
                                    {
                                        open = false;
                                    }
                                    // When neither field needs rewriting, draw straight from the
                                    // caller's buffer (every GPU buffer carries INDIRECT usage).
                                    buffer = Some(source);
                                } else {
                                    let args_rev =
                                        self.resources.buffers.get(&args).map_or(0, |b| b.revision);
                                    let cache_key = (
                                        args,
                                        args_rev,
                                        draw_offset,
                                        indexed,
                                        zero_first_vertex,
                                        zero_start_instance,
                                    );
                                    if let Some((cached_buf, cached_off)) =
                                        self.batch.indirect_args.cache.get(&cache_key).cloned()
                                    {
                                        buffer = Some(cached_buf);
                                        draw_offset = cached_off;
                                    } else {
                                        let (destination, at) =
                                            self.batch.indirect_args.slot(&self.gpu.device);
                                        self.batch
                                            .indirect_args
                                            .cache
                                            .insert(cache_key, (destination.clone(), at));
                                        let copy = ArgsCopy {
                                            source,
                                            source_offset: draw_offset,
                                            destination: destination.clone(),
                                            destination_offset: at,
                                            indexed,
                                            zero_first_vertex,
                                            zero_start_instance,
                                        };
                                        // Hoisted before the open pass unless a draw in it could
                                        // have written the arguments; then the pass ends here.
                                        match passes.last_mut() {
                                            Some(Op::Pass(pass))
                                                if open && !pass.writes_buffers =>
                                            {
                                                pass.args.push(copy)
                                            }
                                            _ => {
                                                open = false;
                                                passes.push(Op::IndirectArgs(copy));
                                            }
                                        }
                                        buffer = Some(destination);
                                        draw_offset = at;
                                    }
                                }
                            }
                            for p in &mut planned {
                                if let Planned::Draw(p) = p {
                                    p.instances = if buffer.is_some() {
                                        instances.max(1)
                                    } else {
                                        instances
                                    };
                                    p.indirect = buffer.clone().map(|b| (b, draw_offset, indexed));
                                }
                            }
                        }
                        if let Some((handle, size, first, count)) = indices {
                            self.batch.pending_buffer_handles.insert(handle);
                            let Some(index) = self.external_indices(
                                (handle, size, first, count),
                                shape,
                                &planned,
                            ) else {
                                self.batch.planned_scratch = planned;
                                continue;
                            };
                            for p in &mut planned {
                                if let Planned::Draw(p) = p {
                                    p.index = index.clone();
                                    p.index_format = if size == commands::DRAW_INDEX32_SIZE {
                                        wgpu::IndexFormat::Uint32
                                    } else {
                                        wgpu::IndexFormat::Uint16
                                    };
                                    p.range = first..first + count;
                                    p.base_vertex = shape.base_vertex;
                                }
                            }
                        }
                        // Standalone instancing whose multiplied IDs pass a native batch.
                        let mut past_batch = false;
                        for item in planned.drain(..) {
                            match item {
                                Planned::Draw(mut d) => {
                                    d.first_instance = first_instance;
                                    self.draw_from_first_vertex(&mut d);
                                    if let Some(slot) = mesh_instance
                                        && slot.added > 0
                                    {
                                        d.instances = slot.added;
                                    }
                                    // A mesh-instancing call's instances are drawn one by one, the
                                    // multiplier's are added after them (`multiplied_instances`).
                                    // `d.instances == 0` encodes an unmultiplied single-instance
                                    // draw (OpenGL Core zero-count procedural draws,
                                    // tests/projects/instancemultiplier).
                                    if d.indirect.is_none() && mesh_instance.is_none() {
                                        d.instances = effective_direct_instances(
                                            d.instances,
                                            self.state.instance_multiplier,
                                        );
                                        d.first_instance = d
                                            .first_instance
                                            .wrapping_mul(self.state.instance_multiplier);
                                    }
                                    if let Some(limits) = mesh_batch_limits
                                        && limits[0] > 0.0
                                    {
                                        let program = self.shaders.compiled.program(d.program.0);
                                        let Some(stride) = program.mesh_instance_stride else {
                                            self.warn_once(WarnKey::One(WarnKind::MeshInstanceLayout, d.program.0 as u64), ||
                                                "standalone mesh instancing has an unsupported property type: draw skipped".into());
                                            continue;
                                        };
                                        let mut capacity = limits
                                            [usize::from(program.mesh_instance_uniform_scaling)]
                                            as u32;
                                        if stride > 0 {
                                            capacity = capacity.min(limits[2] as u32 / stride);
                                        }
                                        if let Some(max) = program.mesh_instance_max_count {
                                            capacity = capacity.min(max);
                                        }
                                        if capacity == 0 {
                                            self.warn_once(WarnKey::One(WarnKind::MeshInstanceCapacity, d.program.0 as u64), ||
                                                "standalone mesh instancing property data exceeds a native batch: draw skipped".into());
                                            continue;
                                        }
                                        if mesh_instance.is_some_and(|slot| {
                                            slot.count
                                                .saturating_mul(self.state.instance_multiplier)
                                                > capacity
                                        }) {
                                            // Checked before any is added (`multiplied_instances`).
                                            past_batch = true;
                                        }
                                        d.first_instance %= capacity;
                                    }
                                    if !open {
                                        let pass = self.new_pass(target.clone());
                                        passes.push(Op::Pass(pass));
                                        open = true;
                                    }
                                    // The window is copied after what came before the draw: before
                                    // its pass unless a draw in it could have written the buffer;
                                    // then the pass ends here.
                                    if let Some(copy) = d.window.take() {
                                        match passes.last_mut() {
                                            Some(Op::Pass(pass)) if !pass.writes_buffers => {
                                                pass.windows.push(copy)
                                            }
                                            _ => {
                                                passes.push(Op::Window(copy));
                                                passes
                                                    .push(Op::Pass(self.new_pass(target.clone())));
                                            }
                                        }
                                    }
                                    draws += 1;
                                    let pass = last_pass(&mut passes);
                                    let need_msaa = !pass.msaa_marked;
                                    let need_depth = target.depth.is_some() && !pass.depth_marked;
                                    if need_msaa {
                                        pass.msaa_marked = true;
                                    }
                                    if need_depth {
                                        pass.depth_marked = true;
                                    }
                                    pass.writes_buffers |= d.writes_buffers;
                                    pass.items.push(PassItem::Draw(d));
                                    if need_msaa {
                                        self.mark_msaa_written_if_needed(&target);
                                    }
                                    if need_depth {
                                        self.mark_current_depth_dirty();
                                    }
                                }
                                // A grab ends the pass: the copy reads what is drawn so far, the
                                // passes after it draw in a pass of their own.
                                Planned::Grab(copy) => {
                                    open = false;
                                    passes.push(Op::Copy(copy));
                                }
                                Planned::Convert(copy) => {
                                    open = false;
                                    passes.push(Op::DepthCopy(copy));
                                }
                            }
                        }
                        self.batch.planned_scratch = planned;
                        if let Some(slot) = mesh_instance
                            && slot.added == 0
                            && slot.index + 1 == slot.count
                            && self.state.instance_multiplier > 1
                        {
                            added = self
                                .multiplied_instances(&mut draw, slot, past_batch)
                                .map(|slot| (slot, draw));
                        }
                    }
                    Command::MeshBuffers(binding) => self.bind_mesh_buffers((**binding).clone()),
                    &Command::CreateBuffer {
                        handle,
                        size,
                        usage,
                    } => {
                        // Allocates a fresh `wgpu::Buffer`; unsubmitted ops keep their cloned
                        // references to any earlier buffer of this handle.
                        self.create_buffer(handle, size, usage);
                    }
                    &Command::BufferData {
                        handle,
                        offset,
                        data,
                    } => {
                        self.write_buffer_staged(
                            handle,
                            offset,
                            batch.bytes(data),
                            &mut passes,
                            &mut open,
                        );
                    }
                    &Command::ReleaseBuffer(handle) => {
                        // Unsubmitted ops hold cloned `wgpu::Buffer` references until `encode()`.
                        self.release_buffer(handle);
                    }
                    Command::Dispatch(d) => {
                        self.process_packed(&mut passes);
                        open = false;
                        let planned = self.plan_dispatch(
                            d,
                            batch.names(d.keywords),
                            batch.properties(d.properties),
                        );
                        for texture in std::mem::take(&mut self.batch.dispatch_fills) {
                            self.flush_depth_copy_if_dirty(texture, &mut passes);
                        }
                        if let Some(op) = planned {
                            passes.push(op);
                        }
                    }
                    &Command::CopyBuffer {
                        source,
                        source_offset,
                        destination,
                        destination_offset,
                        size,
                    } => {
                        open = false;
                        if let Some(copy) = self.plan_buffer_copy(
                            source,
                            source_offset,
                            destination,
                            destination_offset,
                            size,
                        ) {
                            self.batch.pending_buffer_handles.insert(source);
                            self.batch.pending_buffer_handles.insert(destination);
                            if let Some(buffer) = self.resources.buffers.get_mut(&destination) {
                                buffer.revision = buffer.revision.wrapping_add(1);
                            }
                            passes.push(Op::BufferCopy(copy));
                            if self
                                .resources
                                .buffers
                                .get(&destination)
                                .is_some_and(|b| b.shadow.is_some())
                            {
                                // Draw constants are packed from a CPU shadow. Read the completed
                                // destination so preceding dispatches and copies are reflected too.
                                self.flush_ops(&mut passes, &mut open);
                                if let Some(bytes) =
                                    self.read_buffer(destination, destination_offset, size)
                                {
                                    if let Some(shadow) = self
                                        .resources
                                        .buffers
                                        .get_mut(&destination)
                                        .and_then(|b| b.shadow.as_mut())
                                    {
                                        if !copy_into_shadow_checked(
                                            shadow,
                                            destination_offset,
                                            &bytes,
                                        ) {
                                            tracing::warn!(
                                                "CopyBuffer shadow synchronization out of bounds for buffer {destination}: offset={destination_offset}, bytes={}, shadow_len={}; skipped",
                                                bytes.len(),
                                                shadow.len()
                                            );
                                        }
                                    } else {
                                        tracing::warn!(
                                            "CopyBuffer destination buffer {destination} lost its CPU shadow during synchronization; skipped"
                                        );
                                    }
                                } else {
                                    tracing::warn!(
                                        "CopyBuffer could not synchronize constant buffer {destination} (offset={destination_offset}, size={size}); skipped"
                                    );
                                }
                            }
                        }
                    }
                    &Command::SetCounter { buffer, value } => {
                        self.set_counter_staged(buffer, value, &mut passes, &mut open);
                    }
                    &Command::CopyCounter {
                        source,
                        destination,
                        offset,
                    } => {
                        open = false;
                        if let Some(op) = self.plan_counter_copy(source, destination, offset) {
                            self.batch.pending_buffer_handles.insert(source);
                            self.batch.pending_buffer_handles.insert(destination);
                            if let Some(buffer) = self.resources.buffers.get_mut(&destination) {
                                buffer.revision = buffer.revision.wrapping_add(1);
                            }
                            passes.push(op);
                        }
                    }
                    &Command::CopyTexture {
                        source,
                        source_slice,
                        source_mip,
                        source_rect,
                        destination,
                        destination_slice,
                        destination_mip,
                        destination_x,
                        destination_y,
                    } => {
                        self.mark_pending_texture(source);
                        self.mark_pending_texture(destination);
                        open = false;
                        self.process_packed(&mut passes);
                        self.prepare_screen_copy(source, destination, &mut passes);
                        if let Some(copy) = self.plan_copy(
                            source,
                            [source_slice, source_mip],
                            source_rect,
                            destination,
                            [destination_slice, destination_mip],
                            [destination_x, destination_y],
                            true,
                            false,
                        ) {
                            let copied_depth = self
                                .resources
                                .textures
                                .get(&destination)
                                .is_some_and(|t| t.depth_only);
                            passes.push(Op::Copy(copy));
                            if copied_depth {
                                self.mark_depth_dirty(destination);
                            }
                        }
                    }
                    &Command::CopyTextureAlpha {
                        source,
                        destination,
                        destination_slice,
                    } => {
                        self.mark_pending_texture(source);
                        self.mark_pending_texture(destination);
                        open = false;
                        self.process_packed(&mut passes);
                        self.prepare_screen_copy(source, destination, &mut passes);
                        if let Some(copy) = self.plan_copy(
                            source,
                            [0, 0],
                            [0, 0, -1, -1],
                            destination,
                            [destination_slice, 0],
                            [0, 0],
                            true,
                            true,
                        ) {
                            passes.push(Op::Copy(copy));
                        }
                    }
                    &Command::CopyDepth {
                        source,
                        destination,
                    } => {
                        self.mark_pending_texture(source);
                        self.mark_pending_texture(destination);
                        open = false;
                        self.prepare_screen_copy(source, destination, &mut passes);
                        if let Some(blit) = self.plan_depth_blit(source, destination) {
                            passes.push(Op::DepthBlit(blit));
                            // What sampling the destination's depth element reads follows lazily.
                            self.mark_depth_dirty(destination);
                        }
                    }
                }
            }
            if end_frame && trace_render() {
                self.frame.traced_frames += 1;
                if self.frame.traced_frames % 60 == 1 {
                    tracing::info!(
                        "[trace] renderer: frame {} in {} passes, {draws} draws, screen {}x{}",
                        self.frame.frame_number,
                        passes.len(),
                        self.targets.screen_size.0,
                        self.targets.screen_size.1,
                    );
                }
            }
            // Batch mid-frame command submissions into a single `CommandEncoder` / `queue.submit`
            // until `Command::EndFrame` or a synchronization/hazard boundary (bounded by the
            // pending budget so offscreen workloads without `EndFrame` stay memory-bounded).
            if !end_frame && !self.exceeds_pending_budget(&passes) {
                if passes.is_empty() {
                    self.recycle_passes_scratch(std::mem::take(&mut passes));
                } else {
                    self.batch.deferred_passes = std::mem::take(&mut passes);
                }
                self.batch.deferred_open = open;
                return true;
            }
            self.process_packed(&mut passes);
            closed_in_encode = self.encode_frame(std::mem::take(&mut passes), end_frames_seen > 0);
            self.reset_pending_batch();
            true
        };
        if pin_gles {
            crate::gl_interop::deferring_forgets(|| {
                loop {
                    let deadline = Some(std::time::Instant::now() + GL_PIN_BURST);
                    if device.with_gles_context_pinned(|| run_burst(deadline)) {
                        break;
                    }
                    std::thread::yield_now();
                }
            });
        } else {
            run_burst(None);
        }
        drop(run_burst);
        // What plugins encoded from scripts this frame runs after its work.
        #[cfg(target_os = "macos")]
        if end_frame && self.gpu.metal_plugins.is_some() {
            plugins_metal::commit_outside();
            // Scripts' encoders are over the screen of the latest frame or callback.
            self.publish_metal_screen();
        }
        #[cfg(target_os = "macos")]
        if end_frames_seen > 0
            && let Some(timing) = self.gpu.metal_timing.as_mut()
        {
            for _ in 0..end_frames_seen {
                timing.end_frame();
            }
        }
        let remaining_end_frames = end_frames_seen.saturating_sub(usize::from(closed_in_encode));
        if remaining_end_frames > 0
            && let Some(timing) = self.gpu.vulkan_timing.as_mut()
        {
            for _ in 0..remaining_end_frames {
                timing.end_frame(&self.gpu.device, &self.gpu.queue);
            }
        }
        #[cfg(target_os = "linux")]
        if end_frame && let Some(plugins) = self.gpu.vulkan_plugins.as_mut() {
            // What plugins used in frames the GPU finished is freed; when it finishes this one,
            // what they used in it may be.
            plugins.free_retired(
                self.gpu
                    .frames_completed
                    .load(std::sync::atomic::Ordering::Acquire),
            );
            let completed = self.gpu.frames_completed.clone();
            let frame = self.frame.frame_number;
            self.gpu.queue.on_submitted_work_done(move || {
                completed.fetch_max(frame, std::sync::atomic::Ordering::AcqRel);
            });
        }
        if end_frame {
            let _ = self.gpu.device.poll(wgpu::PollType::Poll);
            if let Some(timing) = self.gpu.vulkan_timing.as_mut() {
                timing.poll_completed();
            }
            if let Some(cache) = self.gpu.pipeline_cache.as_ref() {
                cache.maybe_periodic_flush();
            }
            let slot = self.targets.screen_slot;
            let space = self.targets.color_space;
            let screen = self.ensure_screen(slot).view(space).0.clone();
            self.frame.frame_stats.render_thread_ms =
                self.frame.frame_started.elapsed().as_secs_f32() * 1000.0;
            let entry = Presented {
                color: screen,
                size: self.targets.screen_size,
                fixed_game_view: self.frame.fixed_game_view,
                color_space: self.targets.color_space,
                top_down: self.gpu.conventions.top_down(true),
                frame: self.frame.frame_number,
                is_scene_view: self.frame.frame_is_scene_view,
                stats: self.frame.frame_stats,
                slot,
            };
            if self.frame.frame_is_scene_view {
                self.targets.last_scene_slot = Some(slot);
                if let Some(scene_slot) = self.frame.presented_scene.as_ref() {
                    *scene_slot.lock().unwrap() = Some(entry.clone());
                }
            } else {
                self.targets.last_game_slot = Some(slot);
                if let Some(game_slot) = self.frame.presented_game.as_ref() {
                    *game_slot.lock().unwrap() = Some(entry.clone());
                }
            }
            *self.frame.presented.lock().unwrap() = Some(entry);
        }
    }

    /// Active random-write render texture formats bound at UAV registers `0..8`.
    fn active_uav_format_key(&self) -> [Option<wgpu::TextureFormat>; 8] {
        if self.shader_state.uav_textures == [0; 8] {
            return [None; 8];
        }
        std::array::from_fn(|r| {
            let h = self.shader_state.uav_textures[r];
            (h != 0)
                .then(|| {
                    self.resources
                        .textures
                        .get(&h)
                        .filter(|t| !t.storage_views.is_empty())
                        .map(|t| t.texture.format())
                })
                .flatten()
        })
    }

    /// Compile exactly the program a draw would use, including its existing error fallback.
    /// Whether a graphics draw is eligible for asynchronous background shader/pipeline
    /// compilation with a cyan (`#00FFFF`) placeholder while compiling.
    ///
    /// Always returns `false` (strictly synchronous) for compute shaders (handled elsewhere),
    /// explicit shader warmup, `Graphics.Blit` / `CommandBuffer.Blit`, procedural draws without
    /// vertex position streams (`DrawProcedural` / URP `Blitter`), and offscreen unit-quad blits
    /// so game logic, procedural RTs, and immediate readbacks never observe cyan placeholders.
    #[inline]
    fn draw_allows_async_shader(
        &self,
        draw: &commands::Draw,
        target: &Target,
        vertex_sections: resources::VertexSections,
    ) -> bool {
        if !self.shaders.compiled.async_compilation_enabled() {
            return false;
        }
        if draw.pass == -4 || draw.pass == -2 {
            return false;
        }
        // Explicit-pass procedural or offscreen unit-quad blits (URP Blitter, SSAO, Bloom,
        // CopyColor, Graphics.Blit with explicit pass) stay synchronous so offscreen RTs and
        // immediate readbacks never observe cyan placeholders.
        if draw.pass >= 0
            && (vertex_sections.vertices == 0
                || (!target.screen_like
                    && vertex_sections.vertices == 4
                    && self.state.view == IDENTITY
                    && draw.model == IDENTITY))
        {
            return false;
        }
        true
    }

    fn cyan_placeholder_pipeline_key(mut key: PipelineKey, target: &Target) -> PipelineKey {
        key.state.blend = None;
        key.state.targets = None;
        key.state.color_mask = 15;
        key.state.stencil = None;
        key.state.alpha_to_mask = false;
        if target.any_alpha_one {
            let mut targets = [crate::materials::TargetState {
                blend: None,
                color_mask: 15,
            }; crate::shaderlab::MAX_TARGETS];
            if target.alpha_one {
                targets[0].color_mask &= !1;
            }
            for (i, e) in target.extra.iter().enumerate() {
                if e.alpha_one {
                    targets[i + 1].color_mask &= !1;
                }
            }
            key.state.targets = Some(targets);
        }
        key
    }

    fn variant_or_error(
        &mut self,
        shader: &str,
        source: &unbound_shaders::Program,
        keywords: &[String],
        linear: bool,
        layout: &wgpu::BindGroupLayout,
        uav_key: &[Option<wgpu::TextureFormat>; 8],
    ) -> (Option<u32>, bool) {
        let device = self.gpu.device.clone();
        let uav_formats: Vec<(u32, String)> = if uav_key.iter().any(Option::is_some) {
            uav_key
                .iter()
                .enumerate()
                .filter_map(|(r, fmt)| {
                    fmt.and_then(compute::storage_format_name)
                        .map(|name| (r as u32, name.to_string()))
                })
                .collect()
        } else {
            Vec::new()
        };
        let id = self.shaders.compiled.variant_with_uav_formats(
            &device,
            shader,
            source,
            keywords,
            linear,
            layout,
            &uav_formats,
        );
        if id.is_some() {
            return (id, false);
        }
        let error = self.error_program();
        (
            self.shaders.compiled.variant(
                &device,
                crate::materials::ERROR_SHADER_NAME,
                &error,
                &[],
                linear,
                layout,
            ),
            true,
        )
    }

    /// The instances an instance multiplier adds to a mesh-instancing call of `slot.count`
    /// instances drawn one by one: IDs `count..count * multiplier` (as `SetInstanceMultiplier`
    /// multiplies a draw's instance count), drawn after its last instance as one draw of that
    /// instance's (`draw`, its matrix zeroed), whose slot this returns. They
    /// have no instance data: their matrices and instanced properties read zero, what the Unity
    /// 6000.0.71f1 Editor's added instances read where no earlier instanced draw wrote
    /// (tests/projects/cmdbuffers `device.multiplier.*`). Where earlier draws wrote more
    /// instances the Editor's read what they left (`device.multiplier.stale.*`, not reproduced:
    /// warned of). They keep the last instance's winding (Unbound's choice; the Editor draws the
    /// call as one). None past a native batch of standalone instancing (unmeasured, warned of).
    fn multiplied_instances(
        &mut self,
        draw: &mut commands::Draw,
        slot: MeshInstanceSlot,
        past_batch: bool,
    ) -> Option<MeshInstanceSlot> {
        if past_batch {
            if !self.frame.multiplied_past_batch_warned {
                self.frame.multiplied_past_batch_warned = true;
                tracing::warn!(
                    "an instance multiplier on standalone mesh instancing past a native batch's instances is unmeasured: the instances it adds are not drawn"
                );
            }
            return None;
        }
        if !self.frame.multiplied_instances_warned {
            self.frame.multiplied_instances_warned = true;
            tracing::warn!(
                "an instance multiplier's added mesh instances read zero instance data; Unity's read what earlier instanced draws left in its instance buffer"
            );
        }
        let mirrored = determinant3(&draw.model) < 0.0;
        draw.model = [0.0; 16];
        Some(MeshInstanceSlot {
            index: slot.count,
            count: slot.count,
            added: slot
                .count
                .saturating_mul(self.state.instance_multiplier - 1),
            mirrored,
        })
    }

    #[inline]
    fn clamped_viewport_and_scissor(&mut self, tw: u32, th: u32) -> ([f32; 4], [u32; 4]) {
        if let Some((cw, ch, vp, sc)) = self.state.cached_viewport
            && cw == tw
            && ch == th
        {
            return (vp, sc);
        }
        let vp = clamp_viewport(self.state.viewport, tw, th);
        let sc = clamp_rect(vp, tw, th);
        self.state.cached_viewport = Some((tw, th, vp, sc));
        (vp, sc)
    }

    /// Shared SRP cache-hit matcher and uniform emitter used by both
    /// [`Self::try_plan_simple_srp_draw`] and [`Self::plan_draw`].
    #[allow(clippy::too_many_arguments)]
    fn try_plan_srp_cache_hit(
        &mut self,
        draw: &commands::Draw,
        overrides: &[(PropName, owned::PropertyValue)],
        target: &Target,
        time: f32,
        sub: &resources::SubMesh,
        viewport: [f32; 4],
        scissor: [u32; 4],
        draw_instancing_mode: InstancingMode,
        dots: Option<(&commands::DotsDraw, &[u32])>,
        instanced_batch: Option<(&commands::InstancedBatch, &[f32])>,
        dots_data_buf: u64,
        dots_ind_vis_buf: u64,
        dots_indirect: bool,
        shape: DrawShape,
        state_flags: u8,
        depth_bias_bits: [u32; 2],
        target_format_key: TargetFormatKey,
        has_texture_override: bool,
        gpu_batch_fallback: &mut bool,
    ) -> Option<PlannedDraw> {
        let space = self.targets.color_space;
        let (tw, th) = (target.width, target.height);
        let top_down = self.gpu.conventions.top_down(target.screen_like);
        let dots_flip = dots.is_some_and(|(d, _)| {
            d.header[commands::DOTS_HEADER_FLAGS] & commands::DOTS_FLAG_FLIP_WINDING != 0
        });
        let mirrored = !draw.raw_winding && determinant3(&draw.model) < 0.0;
        let winding_flip = ((mirrored != draw.flip_winding) != top_down) != dots_flip;
        let tex_override_hash = if has_texture_override {
            texture_overrides_hash(overrides, true, draw.main_texture)
        } else {
            0
        };

        if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
            self.shader_state
                .globals_index
                .refresh(&self.shader_state.globals);
            self.shader_state.globals_index_revision = self.shader_state.globals_revision;
        }
        let globals = &self.shader_state.globals;
        let globals_index = &self.shader_state.globals_index;
        let global_buffers = &self.shader_state.global_buffers;
        let textures = &self.resources.textures;
        let target_handles = self.targets.target_handles;
        let global_textures_revision = self.shader_state.global_textures_revision;
        let global_buffers_revision = self.shader_state.global_buffers_revision;
        let target_generation = self.targets.target_generation;

        let mat = self.resources.materials.get_mut(&draw.material)?;
        let mut found = None;
        for (i, slot) in mat.srp_cache.iter().enumerate() {
            let Some(cached) = slot.as_deref() else {
                continue;
            };
            if !(cached.pass == draw.pass
                && (draw.pass != -3 || cached.pass_tags_id == self.shader_state.pass_tags_id)
                && cached.keyword_set == self.shader_state.keyword_set
                && cached.instancing_mode == draw_instancing_mode
                && cached.dots_data_buffer == dots_data_buf
                && cached.dots_indirect_vis_buffer == dots_ind_vis_buf
                && cached.dots_indirect == dots_indirect
                && cached.state_flags == state_flags
                && cached.depth_bias == depth_bias_bits
                && cached.state_override == self.state.state_override
                && cached.texture_group_epoch == self.shaders.texture_group_epoch
                && cached.buffer_group_epoch == self.shaders.buffer_group_epoch
                && cached.target_format_key == target_format_key
                && (cached.can_cross_batch || cached.pending_batch == self.batch.batch_id)
                && cached.color_space == space
                && cached.main_texture == draw.main_texture
                && cached.texture_override_hash == tex_override_hash
                && (!has_texture_override
                    || texture_overrides_match(overrides, true, &cached.texture_overrides))
                && (has_texture_override || cached.texture_overrides.is_empty())
                && cached.topology == sub.topology
                && cached.index16 == shape.index16
                && cached.winding_flip == winding_flip)
            {
                continue;
            }
            if cached.any_global_texture
                && cached.global_textures_revision != global_textures_revision
            {
                if !cached.has_exact_global_textures {
                    continue;
                }
                let ok = cached
                    .global_texture_bindings
                    .iter()
                    .all(|&(prop, expected)| {
                        let cur = match globals_index.find(globals, prop) {
                            Some(owned::PropertyValue::Texture { handle, .. }) => *handle,
                            _ => 0,
                        };
                        cur == expected
                    });
                if !ok {
                    continue;
                }
            }
            if cached.bindings.buffers.is_some()
                && cached.global_buffers_revision != global_buffers_revision
            {
                if !cached.has_exact_global_buffers {
                    continue;
                }
                let ok = cached
                    .global_buffer_bindings
                    .iter()
                    .all(|&(prop, expected)| {
                        global_buffers.get(&prop).copied().unwrap_or(0) == expected
                    });
                if !ok {
                    continue;
                }
            }
            if cached.any_render_target && cached.target_generation != target_generation {
                if !cached.can_cross_batch {
                    continue;
                }
                let ok = cached.bound_texture_handles.iter().all(|&h| {
                    let Some(t) = textures.get(&h) else {
                        return false;
                    };
                    if (t.depth_copy.is_some() && t.depth_copy_dirty) || t.native_depth.is_some() {
                        return false;
                    }
                    if t.depth_only && target_handles.0 == h {
                        return false;
                    }
                    if target
                        .texture
                        .as_ref()
                        .is_some_and(|(x, ..)| *x == t.texture)
                    {
                        return false;
                    }
                    !target
                        .extra
                        .iter()
                        .any(|e| e.texture.as_ref().is_some_and(|(x, ..)| *x == t.texture))
                });
                if !ok {
                    continue;
                }
            }
            found = Some(i);
            break;
        }
        let idx = found?;
        if idx > 0 {
            mat.srp_cache[0..=idx].rotate_right(1);
        }
        let cached = mat.srp_cache[0].as_deref_mut().expect("srp cache hit");
        cached.global_textures_revision = global_textures_revision;
        cached.global_buffers_revision = global_buffers_revision;
        cached.target_generation = target_generation;
        let id = cached.id;
        if let Some((inst, _)) = instanced_batch
            && !self
                .shaders
                .compiled
                .gpu_instanced(id, inst.flags, inst.count)
        {
            *gpu_batch_fallback = true;
            return None;
        }
        let mesh = self.resources.meshes.get(&draw.mesh)?;
        let vertex = mesh.vertex.clone();
        let vertex_sections = mesh.sections;
        let index = mesh.index.clone();
        let extra_size =
            u64::from(vertex_sections.vertices) * size_of::<resources::ExtraVertex>() as u64;
        let extra = if cached.extra_vertex_inputs {
            Some(mesh.extra.clone().unwrap_or_else(|| {
                zero_extra_parts(&self.gpu.device, &mut self.resources.zero_extra, extra_size)
            }))
        } else {
            None
        };
        cached.last_frame = self.frame.frame_number;
        if cached.pending_batch != self.batch.batch_id {
            cached.pending_batch = self.batch.batch_id;
            for &h in &cached.bound_texture_handles {
                self.batch.pending_texture_handles.insert(h);
            }
            for &h in &cached.bound_buffer_handles {
                self.batch.pending_buffer_handles.insert(h);
            }
        }
        let resolved = &*cached.resolved;
        let block = &*cached.block;
        let draw_lab = if cached.use_explicit_lab {
            &resolved.explicit_all.as_ref().expect("explicit_all").0
        } else {
            &resolved.lab
        };
        let (view, projection) = (self.state.view, self.state.projection);
        let flipped = self.gpu.conventions.flips(target.screen_like);
        let gpu_projection = match self.state.cached_gpu_projection {
            Some((cached_flipped, cached_proj)) if cached_flipped == flipped => cached_proj,
            _ => {
                let proj = self.gpu.conventions.gpu_projection(&projection, flipped);
                self.state.cached_gpu_projection = Some((flipped, proj));
                proj
            }
        };
        let offset = push_draw_color_uniform_parts(
            &mut self.batch.uniforms,
            &mut self.batch.white_draw_uniform,
            &mut self.batch.draw_color_uniforms,
            if draw.tint == commands::DrawTint::Vertices && cached.declares_sprite_color {
                [1.0; 4]
            } else {
                vertex_tint(draw.tint, draw.color)
            },
        );
        let material_props: &owned::Material = &resolved.material;
        let globals: &[(PropName, owned::PropertyValue)] = &self.shader_state.globals;
        let textures = &self.resources.textures;
        let globals_index = &self.shader_state.globals_index;
        let main_tex_prop = self.shader_state.known_props.main_tex;
        let main_handle = cached.main_handle;
        let size = |name: PropName| {
            let mut handle = if name == main_tex_prop {
                main_handle
            } else {
                layered_texture(overrides, material_props, name)
            };
            if handle == 0
                && !resolved.declares(name.as_str())
                && let Some(owned::PropertyValue::Texture { handle: h, .. }) =
                    globals_index.find(globals, name)
            {
                handle = *h;
            }
            textures
                .get(&handle::split(handle).0)
                .map(|t| t.logical.unwrap_or((t.width, t.height)))
        };
        let buffers = &self.resources.buffers;
        let global_buffers = &self.shader_state.global_buffers;
        let mat_has_buffer_props = cached.mat_has_buffer_props;
        let has_any_cb = self.shader_state.shadow_buffer_count > 0
            && (mat_has_buffer_props
                || self.shader_state.has_global_shadow_buffer
                || dots_data_buf != 0
                || dots_ind_vis_buf != 0);
        let dots_data_prop = self.shader_state.known_props.dots_instance_data;
        let dots_ind_vis_prop = dots_indirect_vis_prop();
        let constant_buffer = |name: PropName| -> Option<compiled::ConstantBufferRef<'_>> {
            if !has_any_cb {
                return None;
            }
            let handle = if dots_data_buf != 0 && name == dots_data_prop {
                Some(dots_data_buf)
            } else if dots_ind_vis_buf != 0 && name == dots_ind_vis_prop {
                Some(dots_ind_vis_buf)
            } else if mat_has_buffer_props
                && let Some(owned::PropertyValue::Buffer(h)) = material_props.get_prop(name)
            {
                Some(*h)
            } else {
                global_buffers.get(&name).copied()
            }?;
            let b = buffers.get(&handle)?;
            let bytes = b.shadow.as_deref()?;
            Some(compiled::ConstantBufferRef {
                handle,
                revision: b.revision,
                bytes,
            })
        };
        let (camera_view, camera_proj, camera_clip_planes) =
            self.state.camera.unwrap_or((view, projection, None));
        let values = compiled::DrawValues {
            gizmo_draw: self.state.gizmo_draw,
            default_rendering_layer: self.targets.default_rendering_layer,
            color: draw.color,
            sprite_color: match draw.tint {
                commands::DrawTint::None => [1.0; 4],
                _ => draw.color,
            },
            model: draw.model,
            view,
            proj: projection,
            gpu_proj: gpu_projection,
            flipped,
            reversed_z: self.gpu.conventions.reversed_z,
            camera_view,
            camera_proj,
            camera_clip_planes,
            screen: [tw as f32, th as f32],
            time,
            linear: space == 1,
            material: material_props,
            overrides,
            hidden: (draw.tint == commands::DrawTint::Constant && cached.declares_sprite_color)
                .then_some(self.shader_state.known_props.renderer_color),
            lab: draw_lab,
            globals,
            globals_index,
            globals_revision: self.shader_state.globals_revision,
            textures_generation: self.resources.generation,
            main_texture_handle: main_handle,
            texture_size: &size,
            constant_buffer: &constant_buffer,
            instance: None,
            instance_empty: false,
            element: None,
        };
        let device = &self.gpu.device;
        let staging_ring = &mut self.batch.staging_ring;
        let frame_number = self.frame.frame_number;
        self.shaders.compiled.ensure_mapped_chunk(id, |bytes| {
            staging_ring
                .acquire(device, bytes, frame_number)
                .map(staging::AcquiredChunk::into_parts)
        });
        let allow_identity = draw_instancing_mode != InstancingMode::GpuBatch
            && draw_instancing_mode != InstancingMode::MeshReplay;
        let dots_hint = dots.map(|(d, vis)| compiled::DotsPushHint {
            vis_elements: if d.indirect != 0 { 4 } else { vis.len().max(4) },
            props_range: Some((draw.properties.start, draw.properties.len)),
        });
        let (program_offsets, metadata_prewritten) = self.shaders.compiled.push_with_hints(
            id,
            &values,
            Some(block),
            self.shader_state.camera_revision,
            has_any_cb,
            allow_identity,
            dots_hint,
        );
        if let Some((inst, inst_floats)) = instanced_batch {
            self.shaders.compiled.write_instanced_batch(
                id,
                &program_offsets,
                inst,
                inst_floats,
                &values,
            );
        }
        let mut window = None;
        if let Some((dots_draw, visible)) = dots {
            if dots_data_buf != 0 {
                self.batch.pending_buffer_handles.insert(dots_data_buf);
            }
            let data = (dots_data_buf != 0)
                .then(|| self.resources.buffers.get(&dots_data_buf))
                .flatten();
            let data_size = data.map_or(0, |b| b.size);
            window = self
                .shaders
                .compiled
                .write_dots(
                    id,
                    &program_offsets,
                    dots_draw,
                    visible,
                    overrides,
                    data_size,
                    metadata_prewritten,
                )
                .zip(data)
                .map(|((offset, source_offset, size), b)| WindowCopy {
                    source: b.buffer.clone(),
                    source_offset,
                    offset,
                    size,
                });
        }
        let range = if cached.patch_control_points == 4 && sub.quad_count > 0 {
            let count = if shape.count > 0 {
                sub.quad_count.min(shape.count)
            } else {
                sub.quad_count
            };
            sub.quad_start..sub.quad_start + count
        } else {
            sub.start..sub.start + sub.count
        };
        let instances = instanced_batch.map_or(1, |(inst, _)| inst.count);
        Some(PlannedDraw {
            bindings: DrawBindings::Srp(Arc::clone(&cached.bindings)),
            vertex,
            vertex_sections,
            vertex_stream_mask: cached.vertex_stream_mask,
            extra,
            index,
            index_format: wgpu::IndexFormat::Uint32,
            range,
            base_vertex: sub.base_vertex,
            offset,
            stencil_ref: cached.stencil_ref,
            viewport,
            scissor,
            program: (id, program_offsets),
            instances,
            first_instance: 0,
            first_bound_vertex: 0,
            indirect: None,
            window,
            writes_buffers: false,
        })
    }

    /// Direct SRP cache-hit planner for simple, DOTS (including indirect GPU-culled), and
    /// GPU-instanced draws (no custom index buffer, mesh-instance replay, or UAVs). Borrows
    /// `&Target` without cloning `Arc<Target>` (on open passes) or touching `planned_scratch`.
    #[allow(clippy::too_many_arguments)]
    fn try_plan_simple_srp_draw(
        &mut self,
        draw: &commands::Draw,
        overrides: &[(PropName, owned::PropertyValue)],
        target: &Target,
        time: f32,
        dots: Option<(&commands::DotsDraw, &[u32])>,
        instanced_batch: Option<(&commands::InstancedBatch, &[f32])>,
        index_range: Option<(u32, u32, i32)>,
        shape: DrawShape,
        is_indirect_args: bool,
    ) -> SimpleSrpResult {
        let (tw, th) = (target.width, target.height);
        let (viewport, viewport_scissor) = self.clamped_viewport_and_scissor(tw, th);
        if viewport[2] <= 0.0 || viewport[3] <= 0.0 {
            return SimpleSrpResult::Skip;
        }
        let scissor = match draw.clip {
            Some(clip) => intersect(clamp_rect(clip, tw, th), viewport_scissor),
            None => viewport_scissor,
        };
        if scissor[2] == 0 || scissor[3] == 0 {
            return SimpleSrpResult::Skip;
        }
        let prop_key = (draw.properties.start, draw.properties.len);
        let prop_summary = if let Some((k, summary)) = self.batch.last_prop_summary
            && k == prop_key
        {
            summary
        } else {
            let summary = scan_draw_properties(overrides);
            if prop_key.1 > 0 {
                self.batch.last_prop_summary = Some((prop_key, summary));
            }
            summary
        };
        let draw_instancing_mode = if dots.is_some() {
            InstancingMode::Dots
        } else if instanced_batch.is_some() {
            InstancingMode::GpuBatch
        } else {
            InstancingMode::None
        };
        let buffers_ok = if draw_instancing_mode == InstancingMode::Dots {
            !prop_summary.has_other_buffer_override
        } else {
            !prop_summary.has_buffer_override
        };
        if !buffers_ok || prop_summary.has_mesh_batch_limits {
            return SimpleSrpResult::Miss;
        }
        let dots_indirect = dots.is_some_and(|(d, _)| d.indirect != 0);
        let dots_data_buf = if draw_instancing_mode == InstancingMode::Dots {
            prop_summary.dots_data_buffer
        } else {
            0
        };
        let dots_ind_vis_buf = if dots_indirect {
            prop_summary.dots_indirect_vis_buffer
        } else {
            0
        };
        let Some(mesh) = self.resources.meshes.get(&draw.mesh) else {
            return SimpleSrpResult::Miss;
        };
        let mut sub = if let Some((first_index, index_count, base_vertex)) = index_range {
            let max_indices = (mesh.index.size() / 4) as u32;
            let clamped_start = first_index.min(max_indices);
            let clamped_count = index_count.min(max_indices.saturating_sub(clamped_start));
            if clamped_count == 0 {
                return SimpleSrpResult::Skip;
            }
            let topology = mesh
                .submeshes
                .get(draw.submesh.max(0) as usize)
                .map_or(resources::Topology::Triangles, |s| s.topology);
            resources::SubMesh {
                start: clamped_start,
                count: clamped_count,
                topology,
                base_vertex,
                quad_start: 0,
                quad_count: 0,
            }
        } else {
            let Some(sub) = mesh.submeshes.get(draw.submesh.max(0) as usize) else {
                return SimpleSrpResult::Skip;
            };
            if sub.count == 0 {
                return SimpleSrpResult::Skip;
            }
            sub.clone()
        };
        if let Some(topology) = shape.topology {
            sub.topology = topology;
        }
        if shape.count > 0 {
            sub.count = sub.count.min(shape.count);
        }
        let state_flags = pack_state_flags(
            self.state.overlay,
            self.state.invert_culling,
            self.state.wireframe,
            self.state.point_mode,
        );
        let depth_bias_bits = self.state.depth_bias.map(f32::to_bits);
        let target_format_key = target.format_key();
        let mut ignored = false;
        match self.try_plan_srp_cache_hit(
            draw,
            overrides,
            target,
            time,
            &sub,
            viewport,
            scissor,
            draw_instancing_mode,
            dots,
            instanced_batch,
            dots_data_buf,
            dots_ind_vis_buf,
            dots_indirect,
            shape,
            state_flags,
            depth_bias_bits,
            target_format_key,
            prop_summary.has_texture_override,
            &mut ignored,
        ) {
            Some(d) => {
                if is_indirect_args
                    && self.gpu.conventions.vertex_id_from_draw_start
                    && !self.shaders.compiled.program(d.program.0).vertex_inputs
                {
                    SimpleSrpResult::Miss
                } else {
                    SimpleSrpResult::Hit(d)
                }
            }
            None => SimpleSrpResult::Miss,
        }
    }

    /// The pipelines, bind groups and uniforms of a draw: one per pass it draws, appended to
    /// `planned`. Returns any `<MeshInstanceBatchLimits>` vector carried in `draw.properties`.
    #[allow(clippy::too_many_arguments)]
    fn plan_draw(
        &mut self,
        draw: &commands::Draw,
        overrides: &[(PropName, owned::PropertyValue)],
        target: &Target,
        time: f32,
        mesh_instance: Option<MeshInstanceSlot>,
        dots: Option<(&commands::DotsDraw, &[u32])>,
        instanced_batch: Option<(&commands::InstancedBatch, &[f32])>,
        index_range: Option<(u32, u32, i32)>,
        shape: DrawShape,
        allow_srp_cache: bool,
        planned: &mut Vec<Planned>,
        gpu_batch_fallback: &mut bool,
    ) -> Option<[f32; 4]> {
        let space = self.targets.color_space;
        let (tw, th) = (target.width, target.height);
        let Some(mesh) = self.resources.meshes.get(&draw.mesh) else {
            self.warn_once(WarnKey::One(WarnKind::MeshMissing, draw.mesh), || {
                format!("a draw uses unknown mesh {}; skipped", draw.mesh)
            });
            return None;
        };
        let mut sub = if let Some((first_index, index_count, base_vertex)) = index_range {
            let max_indices = (mesh.index.size() / 4) as u32;
            let clamped_start = first_index.min(max_indices);
            let clamped_count = index_count.min(max_indices.saturating_sub(clamped_start));
            if clamped_count == 0 {
                return None;
            }
            let topology = mesh
                .submeshes
                .get(draw.submesh.max(0) as usize)
                .map_or(resources::Topology::Triangles, |s| s.topology);
            resources::SubMesh {
                start: clamped_start,
                count: clamped_count,
                topology,
                base_vertex,
                quad_start: 0,
                quad_count: 0,
            }
        } else {
            let Some(sub) = mesh.submeshes.get(draw.submesh.max(0) as usize).cloned() else {
                self.warn_once(
                    WarnKey::Two(WarnKind::SubmeshRange, draw.mesh, draw.submesh as u64),
                    || {
                        format!(
                            "a draw uses missing submesh {} of mesh {}; skipped",
                            draw.submesh, draw.mesh
                        )
                    },
                );
                return None;
            };
            if sub.count == 0 {
                return None;
            }
            sub
        };
        // The indices read as another topology, and only the first ones (`DrawShape`).
        if let Some(topology) = shape.topology {
            sub.topology = topology;
        }
        if shape.count > 0 {
            sub.count = sub.count.min(shape.count);
        }
        let (vertex, vertex_sections, index) =
            (mesh.vertex.clone(), mesh.sections, mesh.index.clone());
        let has_mesh_extra = mesh.extra.is_some();
        let extra_size =
            u64::from(vertex_sections.vertices) * size_of::<resources::ExtraVertex>() as u64;
        let (viewport, viewport_scissor) = self.clamped_viewport_and_scissor(tw, th);
        if viewport[2] <= 0.0 || viewport[3] <= 0.0 {
            return None;
        }
        let scissor = match draw.clip {
            Some(clip) => intersect(clamp_rect(clip, tw, th), viewport_scissor),
            None => viewport_scissor,
        };
        if scissor[2] == 0 || scissor[3] == 0 {
            if trace_render() {
                tracing::info!(
                    "[trace] draw of mesh {} clipped away (scissor {scissor:?})",
                    draw.mesh
                );
            }
            return None;
        }
        let (view, projection) = (self.state.view, self.state.projection);
        let flipped = self.gpu.conventions.flips(target.screen_like);
        let gpu_projection = match self.state.cached_gpu_projection {
            Some((cached_flipped, cached_proj)) if cached_flipped == flipped => cached_proj,
            _ => {
                let proj = self.gpu.conventions.gpu_projection(&projection, flipped);
                self.state.cached_gpu_projection = Some((flipped, proj));
                proj
            }
        };
        let top_down = self.gpu.conventions.top_down(target.screen_like);
        // Single scan of the draw's per-draw properties.
        let prop_key = (draw.properties.start, draw.properties.len);
        let prop_summary = if let Some((k, summary)) = self.batch.last_prop_summary
            && k == prop_key
        {
            summary
        } else {
            let summary = scan_draw_properties(overrides);
            if prop_key.1 > 0 {
                self.batch.last_prop_summary = Some((prop_key, summary));
            }
            summary
        };
        let no_uav = self.shader_state.uav_textures == [0; 8];
        let draw_instancing_mode = if dots.is_some() {
            InstancingMode::Dots
        } else if instanced_batch.is_some() {
            InstancingMode::GpuBatch
        } else if mesh_instance.is_some() {
            InstancingMode::MeshReplay
        } else {
            InstancingMode::None
        };
        let dots_indirect = dots.is_some_and(|(d, _)| d.indirect != 0);
        let srp_buffers_ok = if draw_instancing_mode == InstancingMode::Dots {
            !prop_summary.has_other_buffer_override
        } else {
            !prop_summary.has_buffer_override
        };
        let srp_eligible = self.state.srp_batching
            && no_uav
            && draw_instancing_mode != InstancingMode::MeshReplay
            && srp_buffers_ok
            && !prop_summary.has_mesh_batch_limits
            && !trace_render()
            && trace_uniforms().is_none();
        let state_flags = pack_state_flags(
            self.state.overlay,
            self.state.invert_culling,
            self.state.wireframe,
            self.state.point_mode,
        );
        let depth_bias_bits = self.state.depth_bias.map(f32::to_bits);
        let target_format_key = target.format_key();
        if allow_srp_cache && srp_eligible {
            let dots_data_buf = if draw_instancing_mode == InstancingMode::Dots {
                prop_summary.dots_data_buffer
            } else {
                0
            };
            let dots_ind_vis_buf = if dots_indirect {
                prop_summary.dots_indirect_vis_buffer
            } else {
                0
            };
            if let Some(d) = self.try_plan_srp_cache_hit(
                draw,
                overrides,
                target,
                time,
                &sub,
                viewport,
                scissor,
                draw_instancing_mode,
                dots,
                instanced_batch,
                dots_data_buf,
                dots_ind_vis_buf,
                dots_indirect,
                shape,
                state_flags,
                depth_bias_bits,
                target_format_key,
                prop_summary.has_texture_override,
                gpu_batch_fallback,
            ) {
                planned.push(Planned::Draw(d));
                return None;
            }
            if *gpu_batch_fallback {
                return None;
            }
        }
        let Some(material) = self.resources.materials.get(&draw.material) else {
            self.warn_once(
                WarnKey::One(WarnKind::MaterialMissing, draw.material),
                || format!("a draw uses unknown material {}; skipped", draw.material),
            );
            return None;
        };
        let resolved = material.resolved.clone();
        let mat_main_tex_handle = material.main_tex_handle;
        let mat_declares_main_tex = material.declares_main_tex;
        let mat_has_buffer_props = material.has_buffer_props;
        let mut pass_indices = std::mem::take(&mut self.batch.pass_indices_scratch);
        pass_indices.clear();
        let mut tagged_passes_hit = false;
        if draw.pass == -3
            && let Some((cached_id, cached_indices)) = material.tagged_passes.as_ref()
            && *cached_id == self.shader_state.pass_tags_id
        {
            for &i in cached_indices {
                pass_indices.push((i, 1));
            }
            tagged_passes_hit = true;
        }
        // The passes drawn: the forward ones (a renderer's), every one, or one by index.
        // Stored into a reusable scratch vector of `(index, source)` (0=forward, 1=all,
        // 2=explicit_all) to avoid per-draw heap allocations and `pass_tags` cloning.
        let forward = resolved.passes.len();
        let (explicit_all, explicit_source) = match &resolved.explicit_all {
            Some((_, all)) => (all.as_slice(), 2u8),
            None => (resolved.all.as_slice(), 1u8),
        };
        match draw.pass {
            -1 => {
                for i in 0..resolved.passes.len() {
                    pass_indices.push((i, 0));
                }
            }
            // A renderer list's: per tag in order, the first pass with that LightMode.
            -3 => {
                if !tagged_passes_hit {
                    let tags_id = self.shader_state.pass_tags_id;
                    let mut chosen_all = Vec::new();
                    let mut errors: Vec<(usize, String)> = Vec::new();
                    for tag in &self.shader_state.pass_tags {
                        let Some(i) = resolved.lab.tagged_pass(tag.as_str()) else {
                            continue;
                        };
                        if chosen_all.contains(&i) {
                            continue;
                        }
                        match &resolved.all[i] {
                            Ok(_) => chosen_all.push(i),
                            Err(reason) => errors.push((i, reason.clone())),
                        }
                    }
                    for (i, reason) in errors {
                        self.warn_once(
                            WarnKey::Named(
                                WarnKind::ShaderPassError,
                                i as u64,
                                PropName::intern(&resolved.shader),
                            ),
                            || {
                                format!(
                                    "shader `{}`: pass {i} is not drawn: {reason}",
                                    resolved.shader
                                )
                            },
                        );
                    }
                    for &i in &chosen_all {
                        pass_indices.push((i, 1));
                    }
                    if let Some(m) = self.resources.materials.get_mut(&draw.material) {
                        m.tagged_passes = Some((tags_id, chosen_all));
                    }
                }
            }
            // A blit executes shader passes without capturing framebuffer grabs.
            -4 => {
                for (i, p) in explicit_all.iter().enumerate() {
                    if p.as_ref().is_ok_and(|p| p.grab.is_none()) {
                        pass_indices.push((i, explicit_source));
                    }
                }
            }
            -2 => {
                for (i, p) in explicit_all.iter().enumerate() {
                    if p.is_ok() {
                        pass_indices.push((i, explicit_source));
                    }
                }
            }
            n => match explicit_all.get(n as usize) {
                Some(Ok(_)) => pass_indices.push((n as usize, explicit_source)),
                Some(Err(reason)) => {
                    let reason = reason.clone();
                    self.warn_once(
                        WarnKey::Named(
                            WarnKind::ShaderPassError,
                            n as u64,
                            PropName::intern(&resolved.shader),
                        ),
                        || {
                            format!(
                                "shader `{}`: pass {n} is not drawn: {reason}",
                                resolved.shader
                            )
                        },
                    );
                    self.batch.pass_indices_scratch = pass_indices;
                    return None;
                }
                None => {
                    self.warn_once(
                        WarnKey::Named(
                            WarnKind::ShaderPassMissing,
                            n as u64,
                            PropName::intern(&resolved.shader),
                        ),
                        || {
                            format!(
                                "shader `{}` has no pass {n} ({} passes): nothing drawn",
                                resolved.shader,
                                explicit_all.len()
                            )
                        },
                    );
                    self.batch.pass_indices_scratch = pass_indices;
                    return None;
                }
            },
        }
        if pass_indices.is_empty() {
            self.batch.pass_indices_scratch = pass_indices;
            return None;
        }
        let material_props: &owned::Material = &resolved.material;
        let texture_of = |name: PropName| layered_texture(overrides, material_props, name);
        // `_MainTex`: the renderer's (a sprite's texture), else the draw override's, else the
        // material's, else a global one when the shader does not declare it.
        let layered_main = prop_summary
            .main_tex_override
            .unwrap_or(mat_main_tex_handle);
        let main_handle = match (draw.main_texture, layered_main) {
            (0, 0) if !mat_declares_main_tex => {
                match self.shader_state.globals_index.find(
                    &self.shader_state.globals,
                    self.shader_state.known_props.main_tex,
                ) {
                    Some(owned::PropertyValue::Texture { handle, .. }) => *handle,
                    _ => 0,
                }
            }
            (0, material) => material,
            (renderer, _) => renderer,
        };
        let mut main_texture_bg: Option<wgpu::BindGroup> = None;
        let offset = self.push_draw_color_uniform(vertex_tint(draw.tint, draw.color));
        // A renderer's color for the vertices goes to a program declaring `unity_SpriteColor`
        // there instead (read or not): its vertex colors are left alone (the draw's uniform with a white color,
        // made for the first such pass).
        let mut untinted_offset = None;
        let linear = space == 1;
        let allow_async = self.draw_allows_async_shader(draw, target, vertex_sections);
        let mesh_replay = mesh_instance.is_some() || prop_summary.has_mesh_batch_limits;
        if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
            self.shader_state
                .globals_index
                .refresh(&self.shader_state.globals);
            self.shader_state.globals_index_revision = self.shader_state.globals_revision;
        }
        for &(raw_index, source) in &pass_indices {
            let (pass_index, pass, draw_lab) = match source {
                0 => (raw_index, &resolved.passes[raw_index], &resolved.lab),
                1 => (
                    forward + raw_index,
                    resolved.all[raw_index].as_ref().expect("checked ok"),
                    &resolved.lab,
                ),
                _ => {
                    let (lab, passes) = resolved.explicit_all.as_ref().expect("explicit_all");
                    (
                        forward + resolved.all.len() + raw_index,
                        passes[raw_index].as_ref().expect("checked ok"),
                        lab,
                    )
                }
            };
            if let Some(name) = &pass.grab {
                if let Some(copy) = self.grab(
                    name,
                    target.texture.clone(),
                    (target.width, target.height),
                    target.alpha_one,
                    target.native_packed,
                ) {
                    planned.push(Planned::Grab(copy));
                }
                if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
                    self.shader_state
                        .globals_index
                        .refresh(&self.shader_state.globals);
                    self.shader_state.globals_index_revision = self.shader_state.globals_revision;
                }
                continue;
            }
            // The pass's variant for the material's and the global keywords, chosen once per
            // keyword set (the material's cache goes with it when it changes).
            let mode = if dots.is_some() {
                InstancingMode::Dots
            } else if instanced_batch.is_some() {
                InstancingMode::GpuBatch
            } else if mesh_replay {
                InstancingMode::MeshReplay
            } else {
                InstancingMode::None
            };
            let multisampled = target.samples > 1;
            let fast_key = (
                pass_index,
                self.shader_state.keyword_set,
                pack_variant_flags(linear, mode, multisampled),
            );
            let cached = if no_uav {
                self.resources
                    .materials
                    .get_mut(&draw.material)
                    .and_then(|m| {
                        if let Some((k, v)) = m.last_variant
                            && k == fast_key
                        {
                            return Some(v);
                        }
                        let v = m.variants_no_uav.get(&fast_key).copied()?;
                        m.last_variant = Some((fast_key, v));
                        Some(v)
                    })
            } else {
                let uav_key = self.active_uav_format_key();
                if uav_key == [None; 8] {
                    self.resources
                        .materials
                        .get(&draw.material)
                        .and_then(|m| m.variants_no_uav.get(&fast_key).copied())
                } else {
                    let key = (
                        pass_index,
                        self.shader_state.keyword_set,
                        linear,
                        mode,
                        multisampled,
                        uav_key,
                    );
                    self.resources.materials.get(&draw.material).and_then(|m| {
                        m.variants.get(&key).copied().or_else(|| {
                            let v @ (Some(id), false) =
                                m.variants_no_uav.get(&fast_key).copied()?
                            else {
                                return None;
                            };
                            self.shaders
                                .compiled
                                .program(id)
                                .storage_textures
                                .is_empty()
                                .then_some(v)
                        })
                    })
                }
            };
            let flip = dots.is_some_and(|(d, _)| {
                d.header[commands::DOTS_HEADER_FLAGS] & commands::DOTS_FLAG_FLIP_WINDING != 0
            });
            // An added mesh instance keeps its call's winding (`multiplied_instances`).
            let mirrored = match mesh_instance {
                Some(slot) if slot.added > 0 => slot.mirrored,
                _ => determinant3(&draw.model) < 0.0,
            };
            let winding_turned =
                (((!draw.raw_winding && mirrored) != draw.flip_winding) != top_down) != flip;
            let build_pipeline_key =
                |renderer: &Self, base_state: crate::materials::RenderState, base_stencil: u32| {
                    let (mut state, stencil_ref) =
                        renderer.draw_state(base_state, base_stencil, winding_turned);
                    if target.any_alpha_one {
                        let mut targets = state.targets.unwrap_or(
                            [crate::materials::TargetState {
                                blend: state.blend,
                                color_mask: state.color_mask,
                            }; crate::shaderlab::MAX_TARGETS],
                        );
                        if target.alpha_one {
                            targets[0].color_mask &= !1;
                        }
                        for (i, e) in target.extra.iter().enumerate() {
                            if e.alpha_one {
                                targets[i + 1].color_mask &= !1;
                            }
                        }
                        state.targets = Some(targets);
                    }
                    (
                        PipelineKey {
                            state,
                            topology: sub.topology,
                            strip_index: strip_index(sub.topology, shape.index16),
                            format: target.format,
                            depth: target.depth_format,
                            samples: target.samples,
                            depth_bias: renderer.state.depth_bias.map(f32::to_bits),
                            extra: target.extra_formats(),
                            packed: target.packed_formats(),
                        },
                        stencil_ref,
                    )
                };
            let mut is_async_placeholder = false;
            let (id, errored) = match cached {
                Some(v) => v,
                None => {
                    let uav_key = if no_uav {
                        [None; 8]
                    } else {
                        self.active_uav_format_key()
                    };
                    let layout = self.shaders.pipelines.texture_layout.clone();
                    let mut keywords = resolved.material.keywords.clone();
                    keywords.extend(
                        self.shader_state
                            .keywords
                            .iter()
                            .map(|k| k.as_str().to_owned()),
                    );
                    // The draw decides the instancing variant: a material's INSTANCING_ON
                    // selects nothing (tests/projects/shadertargets `BuiltinKeywords`; a global
                    // one is taken alike, unmeasured).
                    keywords.retain(|k| k != INSTANCING_KEYWORD);
                    match mode {
                        InstancingMode::MeshReplay => {
                            keywords.push(INSTANCING_KEYWORD.into());
                            keywords.push(unbound_shaders::MESH_INSTANCE_REPLAY.into());
                        }
                        InstancingMode::GpuBatch => {
                            keywords.push(INSTANCING_KEYWORD.into());
                            keywords.push(unbound_shaders::GPU_INSTANCING_BATCH.into());
                        }
                        InstancingMode::Dots => keywords.push(DOTS_INSTANCING_KEYWORD.into()),
                        InstancingMode::None => {}
                    }
                    let uav_formats: Vec<(u32, String)> = if uav_key.iter().any(Option::is_some) {
                        uav_key
                            .iter()
                            .enumerate()
                            .filter_map(|(r, fmt)| {
                                fmt.and_then(compute::storage_format_name)
                                    .map(|name| (r as u32, name.to_string()))
                            })
                            .collect()
                    } else {
                        Vec::new()
                    };
                    let (mut id, mut errored) = if allow_async {
                        let (initial_pk, _) =
                            build_pipeline_key(self, pass.state, pass.stencil_ref);
                        let device = self.gpu.device.clone();
                        match self.shaders.compiled.variant_async_hashed(
                            &device,
                            &resolved.shader,
                            &pass.program,
                            pass.program_hash,
                            &keywords,
                            linear,
                            &layout,
                            &uav_formats,
                            Some(initial_pk),
                        ) {
                            crate::async_shader::VariantLookup::Ready(ready_id) => {
                                (Some(ready_id), false)
                            }
                            crate::async_shader::VariantLookup::Pending => {
                                is_async_placeholder = true;
                                (None, false)
                            }
                            crate::async_shader::VariantLookup::Failed => {
                                let error = self.error_program();
                                (
                                    self.shaders.compiled.variant(
                                        &device,
                                        crate::materials::ERROR_SHADER_NAME,
                                        &error,
                                        &[],
                                        linear,
                                        &layout,
                                    ),
                                    true,
                                )
                            }
                        }
                    } else {
                        self.variant_or_error(
                            &resolved.shader,
                            &pass.program,
                            &keywords,
                            linear,
                            &layout,
                            &uav_key,
                        )
                    };
                    // A program reading its color targets draws into a multisampled one with
                    // its variant that reads each fragment's own sample.
                    if !is_async_placeholder
                        && multisampled
                        && !errored
                        && id.is_some_and(|id| {
                            self.shaders.compiled.program(id).framebuffer_fetch != 0
                        })
                    {
                        keywords.push(unbound_shaders::FETCH_MULTISAMPLED.into());
                        if allow_async {
                            let (initial_pk, _) =
                                build_pipeline_key(self, pass.state, pass.stencil_ref);
                            let device = self.gpu.device.clone();
                            match self.shaders.compiled.variant_async_hashed(
                                &device,
                                &resolved.shader,
                                &pass.program,
                                pass.program_hash,
                                &keywords,
                                linear,
                                &layout,
                                &uav_formats,
                                Some(initial_pk),
                            ) {
                                crate::async_shader::VariantLookup::Ready(ready_id) => {
                                    id = Some(ready_id);
                                    errored = false;
                                }
                                crate::async_shader::VariantLookup::Pending => {
                                    is_async_placeholder = true;
                                    id = None;
                                    errored = false;
                                }
                                crate::async_shader::VariantLookup::Failed => {
                                    let error = self.error_program();
                                    id = self.shaders.compiled.variant(
                                        &device,
                                        crate::materials::ERROR_SHADER_NAME,
                                        &error,
                                        &[],
                                        linear,
                                        &layout,
                                    );
                                    errored = true;
                                }
                            }
                        } else {
                            (id, errored) = self.variant_or_error(
                                &resolved.shader,
                                &pass.program,
                                &keywords,
                                linear,
                                &layout,
                                &uav_key,
                            );
                        }
                    }
                    // Never cache a pending placeholder result in the material variant cache so
                    // the next frame seamlessly picks up the compiled variant once ready.
                    if !is_async_placeholder {
                        // A BatchRendererGroup draw of a pass without DOTS instancing (or that does
                        // not compile) is skipped, decided once: its instances would all draw at the
                        // draw's own place.
                        if mode == InstancingMode::Dots
                            && id.is_some_and(|id| {
                                errored || !self.shaders.compiled.dots_instanced(id)
                            })
                        {
                            id = None;
                            let shader = resolved.shader.clone();
                            self.warn_once(
                                WarnKey::Named(
                                    WarnKind::DotsUnsupported,
                                    pass_index as u64,
                                    PropName::intern(&shader),
                                ),
                                || {
                                    format!(
                                        "shader `{shader}` pass {pass_index} has no DOTS instancing variant: its BatchRendererGroup draws are skipped"
                                    )
                                },
                            );
                        }
                        let no_uav_tex = !errored
                            && id.is_some_and(|id| {
                                self.shaders
                                    .compiled
                                    .program(id)
                                    .storage_textures
                                    .is_empty()
                            });
                        if let Some(m) = self.resources.materials.get_mut(&draw.material) {
                            if uav_key == [None; 8] {
                                m.variants_no_uav.insert(fast_key, (id, errored));
                                m.last_variant = Some((fast_key, (id, errored)));
                            } else {
                                let key = (
                                    pass_index,
                                    self.shader_state.keyword_set,
                                    linear,
                                    mode,
                                    multisampled,
                                    uav_key,
                                );
                                m.variants.insert(key, (id, errored));
                                if no_uav_tex {
                                    m.variants_no_uav.insert(fast_key, (id, errored));
                                    m.last_variant = Some((fast_key, (id, errored)));
                                }
                            }
                        }
                    }
                    (id, errored)
                }
            };
            if trace_render() {
                tracing::info!(
                    "[trace] draw mesh {} sub {}: `{}` pass {} ({}){}",
                    draw.mesh,
                    draw.submesh,
                    resolved.shader,
                    pass_index,
                    pass.program.light_mode.as_deref().unwrap_or("-"),
                    if is_async_placeholder {
                        " -> async compiling (cyan placeholder)"
                    } else if !errored && id.is_some() {
                        ""
                    } else {
                        " -> error shader"
                    }
                );
            }
            let (id, pipeline, stencil_ref) = if is_async_placeholder {
                if self.state.draw_setup.is_some()
                    || vertex_sections.vertices == 0
                    || matches!(mode, InstancingMode::Dots | InstancingMode::GpuBatch)
                {
                    continue;
                }
                let (key, stencil_ref) = build_pipeline_key(self, pass.state, pass.stencil_ref);
                let layout = self.shaders.pipelines.texture_layout.clone();
                let placeholder_id = self.shaders.compiled.cyan_placeholder(
                    &self.gpu.device,
                    &layout,
                    self.gpu.conventions.clip_depth_zero_to_one,
                );
                let placeholder_key = Self::cyan_placeholder_pipeline_key(key, target);
                let Ok(pipeline) = self.shaders.compiled.pipeline(
                    &self.gpu.device,
                    placeholder_id,
                    placeholder_key,
                ) else {
                    continue;
                };
                (placeholder_id, pipeline, stencil_ref)
            } else {
                let Some(id) = id else {
                    if mode == InstancingMode::GpuBatch {
                        *gpu_batch_fallback = true;
                        self.batch.pass_indices_scratch = pass_indices;
                        return None;
                    }
                    continue;
                };
                // A hardware GPU instanced batch of a pass without a compatible `INSTANCING_ON`
                // variant (or with unsupported instancing fields / insufficient array length) falls
                // back to per-instance replay.
                if mode == InstancingMode::GpuBatch {
                    let (inst_flags, inst_count) =
                        instanced_batch.map_or((0, 0), |(inst, _)| (inst.flags, inst.count));
                    if errored
                        || !self
                            .shaders
                            .compiled
                            .gpu_instanced(id, inst_flags, inst_count)
                    {
                        *gpu_batch_fallback = true;
                        self.batch.pass_indices_scratch = pass_indices;
                        return None;
                    }
                }
                let (base_state, base_stencil) = if errored {
                    (Default::default(), 0)
                } else {
                    (pass.state, pass.stencil_ref)
                };
                let (key, stencil_ref) = build_pipeline_key(self, base_state, base_stencil);
                if trace_render() {
                    tracing::info!(
                        "[trace]   state cull {} zwrite {} ztest {} blend {:?} mirrored {}",
                        key.state.cull,
                        key.state.zwrite,
                        key.state.ztest,
                        key.state.blend,
                        determinant3(&draw.model) < 0.0
                    );
                }
                if allow_async && !errored {
                    match self
                        .shaders
                        .compiled
                        .pipeline_async(&self.gpu.device, id, key)
                    {
                        crate::async_shader::PipelineLookup::Ready(pipeline) => {
                            (id, pipeline, stencil_ref)
                        }
                        crate::async_shader::PipelineLookup::Pending => {
                            is_async_placeholder = true;
                            if self.state.draw_setup.is_some()
                                || vertex_sections.vertices == 0
                                || matches!(mode, InstancingMode::Dots | InstancingMode::GpuBatch)
                            {
                                continue;
                            }
                            let layout = self.shaders.pipelines.texture_layout.clone();
                            let placeholder_id = self.shaders.compiled.cyan_placeholder(
                                &self.gpu.device,
                                &layout,
                                self.gpu.conventions.clip_depth_zero_to_one,
                            );
                            let placeholder_key = Self::cyan_placeholder_pipeline_key(key, target);
                            let Ok(pipeline) = self.shaders.compiled.pipeline(
                                &self.gpu.device,
                                placeholder_id,
                                placeholder_key,
                            ) else {
                                continue;
                            };
                            (placeholder_id, pipeline, stencil_ref)
                        }
                        crate::async_shader::PipelineLookup::Failed(why) => {
                            let shader = resolved.shader.clone();
                            self.warn_once(
                                WarnKey::NamedFormat(
                                    WarnKind::OutputsFormat,
                                    PropName::intern(&shader),
                                    pass_index as u64,
                                    key.format,
                                ),
                                || {
                                    format!(
                                        "shader `{shader}` pass {pass_index} is not drawn: {why}"
                                    )
                                },
                            );
                            continue;
                        }
                    }
                } else {
                    match self.shaders.compiled.pipeline(&self.gpu.device, id, key) {
                        Ok(pipeline) => (id, pipeline, stencil_ref),
                        Err(why) => {
                            let shader = resolved.shader.clone();
                            self.warn_once(
                                WarnKey::NamedFormat(
                                    WarnKind::OutputsFormat,
                                    PropName::intern(&shader),
                                    pass_index as u64,
                                    key.format,
                                ),
                                || {
                                    format!(
                                        "shader `{shader}` pass {pass_index} is not drawn: {why}"
                                    )
                                },
                            );
                            continue;
                        }
                    }
                }
            };
            let extra = if self.shaders.compiled.program(id).extra_vertex_inputs {
                Some(if has_mesh_extra {
                    self.resources
                        .meshes
                        .get(&draw.mesh)
                        .and_then(|m| m.extra.clone())
                        .unwrap_or_else(|| self.zero_extra(extra_size))
                } else {
                    self.zero_extra(extra_size)
                })
            } else {
                None
            };
            // A program reading its color targets (framebuffer fetch, Metal) reads a copy of each
            // made right before the draw (`unbound_shaders::fetch`).
            let reads = self.shaders.compiled.program(id).framebuffer_fetch;
            if !errored && !is_async_placeholder && reads != 0 {
                // A color target the draw lacks: the macOS Editor does not draw (shadertargets
                // `fetch.Second.missing`, `fetch.SecondHalf.missing`).
                let lacking = (1..unbound_shaders::fetch::TARGETS)
                    .find(|&i| reads & 1 << i != 0 && target.extra.len() < i as usize);
                if let Some(index) = lacking {
                    let shader = resolved.shader.clone();
                    self.warn_once(
                        WarnKey::NamedIdx(
                            WarnKind::FetchLacks,
                            PropName::intern(&shader),
                            pass_index as u64,
                            index as u64,
                        ),
                        || {
                        format!(
                            "shader `{shader}` pass {pass_index} reads color target {index} (framebuffer fetch), which the draw does not have: not drawn"
                        )
                    });
                    continue;
                }
                for index in (0..unbound_shaders::fetch::TARGETS).filter(|i| reads & 1 << i != 0) {
                    // A multisampled target's samples themselves (its color view's texture).
                    let (texture, alpha_one, native_packed) = match index {
                        0 if target.samples > 1 => (
                            target.color.as_ref().map(|c| (c.texture().clone(), 0, 0)),
                            target.alpha_one,
                            target.native_packed,
                        ),
                        0 => (
                            target.texture.clone(),
                            target.alpha_one,
                            target.native_packed,
                        ),
                        _ => {
                            let e = &target.extra[index as usize - 1];
                            let texture = if target.samples > 1 {
                                Some((e.color.texture().clone(), 0, 0))
                            } else {
                                e.texture.clone()
                            };
                            (texture, e.alpha_one, e.native_packed)
                        }
                    };
                    let name = unbound_shaders::fetch::texture(index);
                    match self.grab(
                        name,
                        texture,
                        (target.width, target.height),
                        alpha_one,
                        native_packed,
                    ) {
                        Some(copy) => planned.push(Planned::Grab(copy)),
                        None => {
                            // Not an earlier draw's copy: nothing.
                            self.set_global_texture(name, 0);
                            let shader = resolved.shader.clone();
                            self.warn_once(
                                WarnKey::NamedIdx(
                                    WarnKind::FetchSlot,
                                    PropName::intern(&shader),
                                    pass_index as u64,
                                    index as u64,
                                ),
                                || {
                                format!(
                                    "shader `{shader}` pass {pass_index} reads color target {index} (framebuffer fetch), which has no texture to copy: it reads the default texture"
                                )
                            });
                        }
                    }
                }
                if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
                    self.shader_state
                        .globals_index
                        .refresh(&self.shader_state.globals);
                    self.shader_state.globals_index_revision = self.shader_state.globals_revision;
                }
            }
            let Some(material_bg) = self.program_bind_group(
                draw.material,
                id,
                space,
                overrides,
                prop_summary.has_texture_override,
                draw.main_texture,
            ) else {
                self.batch.pre_draw.clear();
                continue;
            };
            // Legacy group-2 `_MainTex` bind group is only created/bound when the program reads it.
            let texture_bg = if self.shaders.compiled.program(id).main_texture {
                self.mark_pending_texture(main_handle);
                Some(
                    main_texture_bg
                        .get_or_insert_with(|| {
                            let default_name = self
                                .resources
                                .materials
                                .get(&draw.material)
                                .map(|m| m.main_tex_default.clone())
                                .unwrap_or_default();
                            self.main_bind_group(main_handle, &default_name, space).0
                        })
                        .clone(),
                )
            } else {
                None
            };
            // The copies of textures it draws into and the conversions this pass reads run right
            // before it, after the grabs before it. Record whether any pre-work was queued before
            // draining so `srp_cache` never skips feedback copies or conversions on later draws.
            let had_pre_work = !self.batch.pre_copies.is_empty() || !self.batch.pre_draw.is_empty();
            for copy in self.batch.pre_copies.drain(..) {
                planned.push(Planned::Grab(copy));
            }
            for copy in self.batch.pre_draw.drain(..) {
                planned.push(Planned::Convert(copy));
            }
            // A direct DOTS draw does not read the indirect visible instances.
            let unread = dots
                .filter(|(d, _)| d.indirect == 0)
                .map(|_| super::dots::INDIRECT_VISIBILITY_BUFFER);
            let Ok(buffers_bg) = self.buffer_bind_group(
                id,
                &resolved.shader,
                overrides,
                prop_summary.has_buffer_override,
                mat_has_buffer_props,
                material_props,
                unread,
            ) else {
                continue;
            };
            if !is_async_placeholder
                && self
                    .resources
                    .materials
                    .get(&draw.material)
                    .is_none_or(|m| !m.blocks.contains_key(&id))
            {
                let b = Arc::new(self.shaders.compiled.material_block(
                    id,
                    material_props,
                    draw_lab,
                    linear,
                ));
                if let Some(m) = self.resources.materials.get_mut(&draw.material) {
                    m.blocks.insert(id, b);
                }
            }
            let globals: &[(PropName, owned::PropertyValue)] = &self.shader_state.globals;
            let textures = &self.resources.textures;
            let globals_index = &self.shader_state.globals_index;
            let main_tex_prop = self.shader_state.known_props.main_tex;
            let size = |name: PropName| {
                let mut handle = if name == main_tex_prop {
                    main_handle
                } else {
                    texture_of(name)
                };
                // `<name>_TexelSize` of a global texture too, as Unity provides it (of the
                // texture the slot reads: a declared property never reads a global one).
                if handle == 0
                    && !resolved.declares(name.as_str())
                    && let Some(owned::PropertyValue::Texture { handle: h, .. }) =
                        globals_index.find(globals, name)
                {
                    handle = *h;
                }
                // A depth element is the size of its texture; a dynamically scaled one gives
                // its size before scaling (tests/projects/nativegfx `dynres.*.texelsize`).
                textures
                    .get(&handle::split(handle).0)
                    .map(|t| t.logical.unwrap_or((t.width, t.height)))
            };
            // A buffer bound by a cbuffer's name: the draw's, the material's, else a global one.
            let draw_has_buffer = prop_summary.has_buffer_override;
            let buffers = &self.resources.buffers;
            let global_buffers = &self.shader_state.global_buffers;
            let has_any_cb = self.shader_state.shadow_buffer_count > 0
                && (draw_has_buffer
                    || mat_has_buffer_props
                    || self.shader_state.has_global_shadow_buffer);
            let constant_buffer = |name: PropName| -> Option<compiled::ConstantBufferRef<'_>> {
                if !has_any_cb {
                    return None;
                }
                let handle = if draw_has_buffer {
                    overrides.iter().rev().find_map(|(n, v)| match v {
                        owned::PropertyValue::Buffer(h) if *n == name => Some(*h),
                        _ => None,
                    })
                } else {
                    None
                }
                .or_else(|| {
                    if mat_has_buffer_props
                        && let Some(owned::PropertyValue::Buffer(h)) = material_props.get_prop(name)
                    {
                        return Some(*h);
                    }
                    global_buffers.get(&name).copied()
                })?;
                let b = buffers.get(&handle)?;
                let bytes = b.shadow.as_deref()?;
                Some(compiled::ConstantBufferRef {
                    handle,
                    revision: b.revision,
                    bytes,
                })
            };
            let (camera_view, camera_proj, camera_clip_planes) =
                self.state.camera.unwrap_or((view, projection, None));
            let values = compiled::DrawValues {
                gizmo_draw: self.state.gizmo_draw,
                default_rendering_layer: self.targets.default_rendering_layer,
                color: draw.color,
                sprite_color: match draw.tint {
                    commands::DrawTint::None => [1.0; 4],
                    _ => draw.color,
                },
                model: draw.model,
                view,
                proj: projection,
                gpu_proj: gpu_projection,
                flipped,
                reversed_z: self.gpu.conventions.reversed_z,
                camera_view,
                camera_proj,
                camera_clip_planes,
                screen: [tw as f32, th as f32],
                time,
                linear: space == 1,
                material: material_props,
                overrides,
                // A renderer's color of the constants alone reaches a program declaring
                // `unity_SpriteColor` there only: the renderer's `_RendererColor` is not set for
                // it (matches the Unity 6000.0.71f1 Editor, tests/projects/vertexcolors
                // spriteshape.urprenderercolor); the draw's other properties are.
                hidden: (draw.tint == commands::DrawTint::Constant
                    && self.shaders.compiled.declares_sprite_color(id))
                .then_some(self.shader_state.known_props.renderer_color),
                lab: draw_lab,
                globals,
                globals_index,
                globals_revision: self.shader_state.globals_revision,
                textures_generation: self.resources.generation,
                main_texture_handle: main_handle,
                texture_size: &size,
                constant_buffer: &constant_buffer,
                instance: mesh_instance.map(|m| m.index),
                instance_empty: mesh_instance.is_some_and(|m| m.added > 0),
                element: None,
            };
            if let Some(filter) = trace_uniforms()
                && resolved.shader.contains(filter)
            {
                tracing::info!(
                    "[uniforms] `{}` pass {} target {}x{}: {}",
                    resolved.shader,
                    pass_index,
                    tw,
                    th,
                    self.shaders.compiled.describe(id, &values)
                );
            }
            let device = &self.gpu.device;
            let staging_ring = &mut self.batch.staging_ring;
            let frame_number = self.frame.frame_number;
            self.shaders.compiled.ensure_mapped_chunk(id, |bytes| {
                staging_ring
                    .acquire(device, bytes, frame_number)
                    .map(staging::AcquiredChunk::into_parts)
            });
            let block = if is_async_placeholder {
                None
            } else {
                self.resources
                    .materials
                    .get(&draw.material)
                    .and_then(|m| m.blocks.get(&id))
                    .map(|b| &**b)
            };
            let allow_identity = draw_instancing_mode != InstancingMode::GpuBatch
                && draw_instancing_mode != InstancingMode::MeshReplay;
            let dots_hint = dots.map(|(d, vis)| compiled::DotsPushHint {
                vis_elements: if d.indirect != 0 { 4 } else { vis.len().max(4) },
                props_range: Some((draw.properties.start, draw.properties.len)),
            });
            let (program_offsets, metadata_prewritten) = self.shaders.compiled.push_with_hints(
                id,
                &values,
                block,
                self.shader_state.camera_revision,
                has_any_cb,
                allow_identity,
                dots_hint,
            );
            if let Some((inst, inst_floats)) = instanced_batch {
                self.shaders.compiled.write_instanced_batch(
                    id,
                    &program_offsets,
                    inst,
                    inst_floats,
                    &values,
                );
            }
            let mut window = None;
            if let Some((dots, visible)) = dots {
                let dots_data_prop = self.shader_state.known_props.dots_instance_data;
                let data_handle = overrides.iter().rev().find_map(|(n, v)| match v {
                    owned::PropertyValue::Buffer(h) if *n == dots_data_prop => Some(*h),
                    _ => None,
                });
                if let Some(h) = data_handle {
                    self.batch.pending_buffer_handles.insert(h);
                }
                let data = data_handle.and_then(|h| self.resources.buffers.get(&h));
                let size = data.map_or(0, |b| b.size);
                window = self
                    .shaders
                    .compiled
                    .write_dots(
                        id,
                        &program_offsets,
                        dots,
                        visible,
                        overrides,
                        size,
                        metadata_prewritten,
                    )
                    .zip(data)
                    .map(|((offset, source_offset, size), b)| WindowCopy {
                        source: b.buffer.clone(),
                        source_offset,
                        offset,
                        size,
                    });
            }
            let range = if self.shaders.compiled.patch_control_points(id) == 4 && sub.quad_count > 0
            {
                let count = if shape.count > 0 {
                    sub.quad_count.min(shape.count)
                } else {
                    sub.quad_count
                };
                sub.quad_start..sub.quad_start + count
            } else {
                sub.start..sub.start + sub.count
            };
            let instances = instanced_batch.map_or(1, |(inst, _)| inst.count);
            let program_ref = self.shaders.compiled.program(id);
            let writes_buffers = program_ref.buffers.iter().any(|b| !b.read_only);
            let srp_cacheable_program = program_ref.storage_textures.is_empty() && !writes_buffers;
            if srp_eligible
                && srp_cacheable_program
                && pass_indices.len() == 1
                && !errored
                && !is_async_placeholder
                && reads == 0
                && !had_pre_work
                && self.batch.depth_reads.is_empty()
                && let Some(cached_block) = self
                    .resources
                    .materials
                    .get(&draw.material)
                    .and_then(|m| m.blocks.get(&id))
                    .cloned()
            {
                let winding_flip =
                    (((!draw.raw_winding && mirrored) != draw.flip_winding) != top_down) != flip;
                let dots_data_buf = if draw_instancing_mode == InstancingMode::Dots {
                    prop_summary.dots_data_buffer
                } else {
                    0
                };
                let dots_ind_vis_buf = if dots_indirect {
                    prop_summary.dots_indirect_vis_buffer
                } else {
                    0
                };
                let has_tex_ov = prop_summary.has_texture_override;
                let override_hash =
                    texture_overrides_hash(overrides, has_tex_ov, draw.main_texture);
                let main_tex_prop = self.shader_state.known_props.main_tex;
                let override_has_main_tex = has_tex_ov && overrides.iter().any(|(n, v)| {
                    *n == main_tex_prop
                        && matches!(v, owned::PropertyValue::Texture { handle, .. } if *handle != 0)
                });
                let main_reads_global = draw.main_texture == 0
                    && mat_main_tex_handle == 0
                    && !mat_declares_main_tex
                    && !override_has_main_tex;
                if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
                    self.shader_state
                        .globals_index
                        .refresh(&self.shader_state.globals);
                    self.shader_state.globals_index_revision = self.shader_state.globals_revision;
                }
                let (plan_any_global, fast_tex_info, tex_plan_arc) = self
                    .resources
                    .materials
                    .get(&draw.material)
                    .map(|m| {
                        let plan = m.texture_plans.get(&id).cloned();
                        let any_global = plan.as_ref().map_or(true, |p| p.any_global_texture);
                        let fast = m
                            .fast_texture_bgs
                            .get(&(id, override_hash))
                            .filter(|f| {
                                f.space == space
                                    && f.main_override == draw.main_texture
                                    && f.global_textures_revision
                                        == self.shader_state.global_textures_revision
                                    && f.texture_group_epoch == self.shaders.texture_group_epoch
                                    && (!f.any_render_target
                                        || f.target_generation == self.targets.target_generation)
                                    && texture_overrides_match(
                                        overrides,
                                        has_tex_ov,
                                        &f.override_textures,
                                    )
                                    && f.pending_batch == self.batch.batch_id
                            })
                            .map(|f| (f.any_render_target, f.bound_handles.clone()));
                        (any_global, fast, plan)
                    })
                    .unwrap_or((true, None, None));
                let tex_override_hash = if has_tex_ov { override_hash } else { 0 };
                let texture_overrides: Box<[(PropName, u64)]> = if has_tex_ov {
                    overrides
                        .iter()
                        .filter_map(|(name, v)| match *v {
                            owned::PropertyValue::Texture { handle, .. } => Some((*name, handle)),
                            _ => None,
                        })
                        .collect::<Vec<_>>()
                        .into_boxed_slice()
                } else {
                    Box::new([])
                };
                let any_global_texture = plan_any_global || main_reads_global;
                let (has_exact_global_textures, global_texture_bindings) = if !any_global_texture {
                    (true, Box::new([]) as Box<[(PropName, u64)]>)
                } else if let Some(plan) = tex_plan_arc.as_ref() {
                    let mut gtex: Vec<(PropName, u64)> = Vec::new();
                    for slot in &plan.slots {
                        if slot.material_handle == 0
                            && !slot.declares
                            && !(slot.is_main_2d && draw.main_texture != 0)
                            && !texture_overrides.iter().any(|(n, _)| *n == slot.name)
                            && !gtex.iter().any(|(n, _)| *n == slot.name)
                        {
                            let h = match self
                                .shader_state
                                .globals_index
                                .find(&self.shader_state.globals, slot.name)
                            {
                                Some(owned::PropertyValue::Texture { handle, .. }) => *handle,
                                _ => 0,
                            };
                            gtex.push((slot.name, h));
                        }
                    }
                    if main_reads_global && !gtex.iter().any(|(n, _)| *n == main_tex_prop) {
                        let h = match self
                            .shader_state
                            .globals_index
                            .find(&self.shader_state.globals, main_tex_prop)
                        {
                            Some(owned::PropertyValue::Texture { handle, .. }) => *handle,
                            _ => 0,
                        };
                        gtex.push((main_tex_prop, h));
                    }
                    (true, gtex.into_boxed_slice())
                } else {
                    (false, Box::new([]) as Box<[(PropName, u64)]>)
                };
                let (has_exact_global_buffers, global_buffer_bindings) = if buffers_bg.is_none() {
                    (true, Box::new([]) as Box<[(PropName, u64)]>)
                } else if !mat_has_buffer_props {
                    let dots_data_prop = self.shader_state.known_props.dots_instance_data;
                    let dots_ind_vis_prop = dots_indirect_vis_prop();
                    let mut gbuf: Vec<(PropName, u64)> = Vec::new();
                    for &name in self.shaders.compiled.buffer_names(id) {
                        if draw_instancing_mode == InstancingMode::Dots
                            && (name == dots_data_prop || name == dots_ind_vis_prop)
                        {
                            continue;
                        }
                        if !gbuf.iter().any(|(n, _)| *n == name) {
                            let h = self
                                .shader_state
                                .global_buffers
                                .get(&name)
                                .copied()
                                .unwrap_or(0);
                            gbuf.push((name, h));
                        }
                    }
                    (true, gbuf.into_boxed_slice())
                } else {
                    (false, Box::new([]) as Box<[(PropName, u64)]>)
                };
                let main_plain = if texture_bg.is_some() {
                    handle::split(main_handle).0
                } else {
                    0
                };
                let main_is_rt = main_plain != 0
                    && self
                        .resources
                        .textures
                        .get(&main_plain)
                        .is_some_and(|t| t.render_target || t.depth_only);
                let any_render_target =
                    main_is_rt || fast_tex_info.as_ref().map_or(true, |(is_rt, _)| *is_rt);
                let fast_buf_handles = if buffers_bg.is_some() {
                    if !mat_has_buffer_props {
                        if draw_instancing_mode == InstancingMode::Dots {
                            let dots_data_prop = self.shader_state.known_props.dots_instance_data;
                            let dots_ind_vis_prop = dots_indirect_vis_prop();
                            let mut handles = Vec::with_capacity(program_ref.buffers.len());
                            for &name in self.shaders.compiled.buffer_names(id) {
                                let h = if name == dots_data_prop {
                                    dots_data_buf
                                } else if dots_indirect && name == dots_ind_vis_prop {
                                    dots_ind_vis_buf
                                } else if !dots_indirect && name == dots_ind_vis_prop {
                                    0
                                } else {
                                    self.shader_state
                                        .global_buffers
                                        .get(&name)
                                        .copied()
                                        .unwrap_or(0)
                                };
                                if h != 0 && !handles.contains(&h) {
                                    handles.push(h);
                                }
                            }
                            Some(handles)
                        } else {
                            self.shaders
                                .fast_buffer_bgs
                                .get(&id)
                                .filter(|f| {
                                    f.global_buffers_revision
                                        == self.shader_state.global_buffers_revision
                                        && f.buffer_group_epoch == self.shaders.buffer_group_epoch
                                        && f.pending_batch == self.batch.batch_id
                                })
                                .map(|f| f.bound_handles.clone())
                        }
                    } else {
                        None
                    }
                } else {
                    Some(Vec::new())
                };
                let can_cross_batch =
                    fast_tex_info.is_some() && fast_buf_handles.is_some() && !main_is_rt;
                let bound_texture_handles: Box<[u64]> = match fast_tex_info {
                    Some((_, mut handles)) => {
                        if main_plain != 0 && !handles.contains(&main_plain) {
                            handles.push(main_plain);
                        }
                        handles.into_boxed_slice()
                    }
                    None => Box::new([]),
                };
                let bound_buffer_handles: Box<[u64]> =
                    fast_buf_handles.unwrap_or_default().into_boxed_slice();
                let entry = Box::new(SrpMaterialCache {
                    pass: draw.pass,
                    pass_tags_id: if draw.pass == -3 {
                        self.shader_state.pass_tags_id
                    } else {
                        0
                    },
                    keyword_set: self.shader_state.keyword_set,
                    instancing_mode: draw_instancing_mode,
                    dots_data_buffer: dots_data_buf,
                    dots_indirect_vis_buffer: dots_ind_vis_buf,
                    dots_indirect,
                    state_flags,
                    depth_bias: depth_bias_bits,
                    state_override: self.state.state_override,
                    texture_group_epoch: self.shaders.texture_group_epoch,
                    buffer_group_epoch: self.shaders.buffer_group_epoch,
                    global_textures_revision: self.shader_state.global_textures_revision,
                    global_buffers_revision: self.shader_state.global_buffers_revision,
                    target_format_key,
                    target_generation: self.targets.target_generation,
                    any_render_target,
                    any_global_texture,
                    has_exact_global_textures,
                    has_exact_global_buffers,
                    can_cross_batch,
                    pending_batch: self.batch.batch_id,
                    last_frame: self.frame.frame_number,
                    bound_texture_handles,
                    bound_buffer_handles,
                    global_texture_bindings,
                    global_buffer_bindings,
                    color_space: space,
                    main_texture: draw.main_texture,
                    texture_override_hash: tex_override_hash,
                    texture_overrides,
                    topology: sub.topology,
                    index16: shape.index16,
                    winding_flip,
                    resolved: resolved.clone(),
                    id,
                    bindings: Arc::new(SrpBindBundle {
                        pipeline: pipeline.clone(),
                        material: material_bg.clone(),
                        texture: texture_bg.clone(),
                        buffers: buffers_bg.clone(),
                    }),
                    block: cached_block,
                    stencil_ref,
                    main_handle,
                    mat_has_buffer_props,
                    extra_vertex_inputs: self.shaders.compiled.program(id).extra_vertex_inputs,
                    vertex_stream_mask: self.shaders.compiled.vertex_stream_mask(id),
                    patch_control_points: self.shaders.compiled.patch_control_points(id),
                    declares_sprite_color: self.shaders.compiled.declares_sprite_color(id),
                    use_explicit_lab: source == 2,
                });
                if let Some(mat) = self.resources.materials.get_mut(&draw.material) {
                    let target_slot = mat
                        .srp_cache
                        .iter()
                        .position(|s| {
                            s.as_deref().is_some_and(|c| {
                                c.pass == entry.pass
                                    && c.pass_tags_id == entry.pass_tags_id
                                    && c.keyword_set == entry.keyword_set
                                    && c.target_format_key == entry.target_format_key
                                    && c.instancing_mode == entry.instancing_mode
                                    && c.dots_data_buffer == entry.dots_data_buffer
                                    && c.dots_indirect_vis_buffer == entry.dots_indirect_vis_buffer
                                    && c.dots_indirect == entry.dots_indirect
                                    && c.texture_override_hash == entry.texture_override_hash
                                    && c.texture_overrides == entry.texture_overrides
                                    && c.winding_flip == entry.winding_flip
                            })
                        })
                        .or_else(|| mat.srp_cache.iter().position(Option::is_none))
                        .unwrap_or(SRP_CACHE_SLOTS - 1);
                    mat.srp_cache[target_slot] = Some(entry);
                    if target_slot > 0 {
                        mat.srp_cache[0..=target_slot].rotate_right(1);
                    }
                }
            }
            planned.push(Planned::Draw(PlannedDraw {
                bindings: DrawBindings::Owned {
                    pipeline,
                    material: material_bg,
                    texture: texture_bg,
                    buffers: buffers_bg,
                },
                vertex: vertex.clone(),
                vertex_sections,
                vertex_stream_mask: self.shaders.compiled.vertex_stream_mask(id),
                extra,
                index: index.clone(),
                index_format: wgpu::IndexFormat::Uint32,
                range,
                base_vertex: sub.base_vertex,
                offset: if draw.tint == commands::DrawTint::Vertices
                    && self.shaders.compiled.declares_sprite_color(id)
                {
                    *untinted_offset.get_or_insert_with(|| self.push_draw_color_uniform([1.0; 4]))
                } else {
                    offset
                },
                stencil_ref,
                viewport,
                scissor,
                program: (id, program_offsets),
                instances,
                first_instance: 0,
                first_bound_vertex: 0,
                indirect: None,
                window,
                writes_buffers,
            }));
        }
        self.batch.pass_indices_scratch = pass_indices;
        prop_summary.mesh_batch_limits
    }

    /// Sets the global texture `name` (0: none, the slots read their defaults).
    fn set_global_texture(&mut self, name: &str, handle: u64) {
        let key = PropName::intern(name);
        if let Some(r) = random_write_target_register(name) {
            self.shader_state.uav_textures[r] = handle;
        }
        let value = owned::PropertyValue::Texture {
            handle,
            st: [1.0, 1.0, 0.0, 0.0],
        };
        let globals = Arc::make_mut(&mut self.shader_state.globals);
        match self.shader_state.globals_index.position(globals, key) {
            Some(i) => {
                if !same_property_value(&globals[i].1, &value) {
                    let old_is_buf = matches!(globals[i].1, owned::PropertyValue::Buffer(_));
                    globals[i].1 = value;
                    self.shader_state.globals_revision =
                        self.shader_state.globals_revision.wrapping_add(1);
                    self.shader_state.global_textures_revision =
                        self.shader_state.global_textures_revision.wrapping_add(1);
                    if old_is_buf {
                        self.shader_state.global_buffers.remove(&key);
                        self.shader_state.global_buffers_revision =
                            self.shader_state.global_buffers_revision.wrapping_add(1);
                        self.refresh_has_global_shadow_buffer();
                    }
                }
            }
            None => {
                globals.push((key, value));
                self.shader_state.globals_revision =
                    self.shader_state.globals_revision.wrapping_add(1);
                self.shader_state.global_textures_revision =
                    self.shader_state.global_textures_revision.wrapping_add(1);
            }
        }
    }

    /// A `GrabPass` into `name`: the texture (the target's size and format, made or remade as
    /// needed) and its `_TexelSize` set as globals, and the copy of the target into it; none
    /// when a named texture was grabbed in this camera's render already (measured: Unity grabs
    /// those once per camera render, `_GrabTexture` for every object). Framebuffer fetch's copy
    /// is one too, made before each draw that reads it.
    fn grab(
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

    /// Encodes and queues the work planned so far (before a GPU fence, readback, or budget overflow).
    /// Returns `true` if a GPU submission was issued.
    fn flush_ops(&mut self, ops: &mut Vec<Op>, open: &mut bool) -> bool {
        if ops.is_empty()
            && self.batch.pre_stage_copies.is_empty()
            && self.batch.pre_stage_direct_copies.is_empty()
        {
            return false;
        }
        self.process_packed(ops);
        self.encode(std::mem::take(ops));
        self.reset_pending_batch();
        *open = false;
        true
    }

    /// An OpenGL resolve into a 2D target or cubemap reads the bound image of the
    /// source. The destination is its first image. See tests/projects/textureformats.
    fn bound_resolve_source(&self, source: u64, destination: u64) -> [i32; 2] {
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

    fn prepare_screen_copy(&mut self, source: u64, destination: u64, passes: &mut Vec<Op>) {
        if (source == 0 || destination == 0) && !self.targets.screen_touched {
            // The screen slot still holds an earlier image until its first use.
            let target = self.screen_target(self.targets.color_space);
            passes.push(Op::Pass(self.new_pass(target)));
        }
    }

    /// Copy the active framebuffer's opaque display color into the requested resolve image.
    fn plan_framebuffer_resolve(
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
    fn plan_copy(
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

    fn recycle_passes_scratch(&mut self, mut passes: Vec<Op>) {
        debug_assert!(passes.is_empty());
        if passes.capacity() > self.batch.passes_scratch.capacity() {
            if passes.capacity() > MAX_POOLED_PASSES_CAP {
                passes.shrink_to(MAX_POOLED_PASSES_CAP);
            }
            self.batch.passes_scratch = passes;
        }
    }

    /// Folds consecutive empty clear-only render passes into the immediately following draw pass
    /// when that pass binds the same color/depth attachments (avoiding standalone clear-store +
    /// reload DRAM round-trips on tile-based GPUs, including multi-RT G-buffer clear runs).
    /// Never reorders a clear past any draw pass, non-pass op, or kept clear targeting the same
    /// attachment.
    fn coalesce_empty_clear_passes(passes: &mut Vec<Op>) {
        let len = passes.len();
        if len < 2 {
            return;
        }
        let is_foldable_clear = |op: &Op| match op {
            Op::Pass(p) => {
                p.items.is_empty()
                    && p.args.is_empty()
                    && p.windows.is_empty()
                    && p.seed.is_none()
                    && p.native_depth.is_none()
                    && p.target.extra.is_empty()
                    && p.target.resolve.is_none()
                    && p.target.native_packed == wgpu::MetalPackedFormat::None
                    && (matches!(p.color_load, wgpu::LoadOp::Clear(_)) || p.depth_clear.is_some())
            }
            _ => false,
        };
        let mut drop_mask = vec![false; len];
        let mut i = 0;
        while i < len {
            if !is_foldable_clear(&passes[i]) {
                i += 1;
                continue;
            }
            let run_start = i;
            let mut j = i + 1;
            while j < len && is_foldable_clear(&passes[j]) {
                j += 1;
            }
            if j < len
                && matches!(
                    &passes[j],
                    Op::Pass(next)
                        if next.seed.is_none()
                            && next.target.native_packed == wgpu::MetalPackedFormat::None
                            && next
                                .target
                                .extra
                                .iter()
                                .all(|e| e.native_packed == wgpu::MetalPackedFormat::None)
                )
            {
                let (prefix, tail) = passes.split_at_mut(j);
                let Op::Pass(next) = &mut tail[0] else {
                    unreachable!();
                };
                let mut blocked_colors: Vec<(&wgpu::TextureView, Option<u32>)> = Vec::new();
                let mut blocked_depths: Vec<&wgpu::TextureView> = Vec::new();
                for idx in (run_start..j).rev() {
                    let Op::Pass(p) = &prefix[idx] else {
                        continue;
                    };
                    let clears_color = matches!(p.color_load, wgpu::LoadOp::Clear(_));
                    let clears_depth = p.depth_clear.is_some();

                    let color_blocked = clears_color
                        && p.target
                            .color
                            .as_ref()
                            .is_some_and(|pv| blocked_colors.contains(&(pv, p.target.depth_slice)));
                    let depth_blocked = clears_depth
                        && p.target
                            .depth
                            .as_ref()
                            .is_some_and(|dv| blocked_depths.contains(&dv));

                    let color_slot = if clears_color && !color_blocked {
                        p.target.color.as_ref().and_then(|pv| {
                            if next.target.color.as_ref() == Some(pv)
                                && next.target.depth_slice == p.target.depth_slice
                            {
                                Some(0usize)
                            } else {
                                next.target
                                    .extra
                                    .iter()
                                    .position(|e| {
                                        &e.color == pv && e.depth_slice == p.target.depth_slice
                                    })
                                    .map(|k| k + 1)
                            }
                        })
                    } else {
                        None
                    };
                    let can_fold_color = !clears_color || color_slot.is_some();
                    let can_fold_depth = !clears_depth
                        || (!depth_blocked
                            && p.target.depth.is_some()
                            && next.target.depth == p.target.depth);

                    if can_fold_color && can_fold_depth {
                        if let Some(slot) = color_slot {
                            if slot == 0 {
                                if !next.target.extra.is_empty()
                                    && next.extra_color_loads.is_empty()
                                {
                                    next.extra_color_loads =
                                        vec![next.color_load; next.target.extra.len()];
                                }
                                if matches!(next.color_load, wgpu::LoadOp::Load) {
                                    next.color_load = p.color_load;
                                }
                            } else {
                                let extra_idx = slot - 1;
                                if next.extra_color_loads.is_empty() {
                                    next.extra_color_loads =
                                        vec![next.color_load; next.target.extra.len()];
                                }
                                if matches!(next.extra_color_loads[extra_idx], wgpu::LoadOp::Load) {
                                    next.extra_color_loads[extra_idx] = p.color_load;
                                }
                            }
                        }
                        if clears_depth && next.depth_clear.is_none() {
                            next.depth_clear = p.depth_clear;
                        }
                        drop_mask[idx] = true;
                    } else {
                        if clears_color && let Some(pv) = p.target.color.as_ref() {
                            blocked_colors.push((pv, p.target.depth_slice));
                        }
                        if clears_depth && let Some(dv) = p.target.depth.as_ref() {
                            blocked_depths.push(dv);
                        }
                    }
                }
            }
            i = j;
        }
        if drop_mask.iter().any(|&d| d) {
            let mut idx = 0;
            passes.retain(|_| {
                let keep = !drop_mask[idx];
                idx += 1;
                keep
            });
        }
    }

    /// Uploads the planned uniforms and staged writes through [`StagingRing`], encodes the passes
    /// into a single `CommandEncoder`, and submits once.
    fn encode(&mut self, passes: Vec<Op>) {
        self.encode_frame(passes, false);
    }

    /// Encodes `passes` into a single `CommandEncoder` and submits once. When `closing_frame` is
    /// true and Vulkan timestamp timing is active, brackets the closing timestamp and resolve
    /// inside the same encoder and returns `true`.
    fn encode_frame(&mut self, mut passes: Vec<Op>, closing_frame: bool) -> bool {
        if passes.is_empty()
            && self.batch.pre_stage_copies.is_empty()
            && self.batch.pre_stage_direct_copies.is_empty()
        {
            for dc in self.batch.pre_stage_direct_chunks.drain(..) {
                self.batch.staging_ring.return_mapped_unused(dc.chunk);
            }
            self.batch.pre_stage_direct_bytes = 0;
            let mut upload = self.shaders.compiled.take_mapped_upload();
            for (buf, sz, frame) in upload.unused_mapped.drain(..) {
                self.batch
                    .staging_ring
                    .return_mapped_unused(staging::AcquiredChunk::from_parts(buf, sz, frame));
            }
            for chunk in upload.chunks {
                self.batch
                    .staging_ring
                    .recycle(staging::AcquiredChunk::from_parts(
                        chunk.buffer,
                        chunk.size,
                        chunk.last_used_frame,
                    ));
            }
            self.recycle_passes_scratch(passes);
            return false;
        }
        Self::coalesce_empty_clear_passes(&mut passes);
        let device = self.gpu.device.clone();
        const _: () = assert!(size_of::<DrawUniform>() == DRAW_SLOT as usize);
        let draw_bytes_len = self.batch.uniforms.len() * size_of::<DrawUniform>();
        let compiled_has_used = self.shaders.compiled.has_used();
        if draw_bytes_len > 0 || compiled_has_used {
            let bytes = self.batch.uniforms.len().max(1) as u64 * DRAW_SLOT;
            if self
                .batch
                .draw_buffer
                .as_ref()
                .is_none_or(|b| b.size() < bytes)
            {
                let buffer = device.create_buffer(&wgpu::BufferDescriptor {
                    label: Some("unbound draws"),
                    size: staging::rounded_buffer_size(
                        bytes,
                        DRAW_SLOT * 64,
                        device.limits().max_buffer_size,
                    ),
                    usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
                    mapped_at_creation: false,
                });
                self.batch.draw_bind_group =
                    Some(device.create_bind_group(&wgpu::BindGroupDescriptor {
                        label: Some("unbound draws"),
                        layout: &self.shaders.pipelines.draw_layout,
                        entries: &[wgpu::BindGroupEntry {
                            binding: 0,
                            resource: wgpu::BindingResource::Buffer(wgpu::BufferBinding {
                                buffer: &buffer,
                                offset: 0,
                                size: wgpu::BufferSize::new(size_of::<DrawUniform>() as u64),
                            }),
                        }],
                    }));
                self.batch.draw_buffer = Some(buffer);
                self.batch.draw_buffer_gen = self.batch.draw_buffer_gen.wrapping_add(1).max(1);
            }
        }
        let compiled_buffer = if compiled_has_used {
            self.shaders
                .compiled
                .prepare_buffers_and_groups(
                    &device,
                    self.batch.draw_buffer.as_ref().unwrap(),
                    self.batch.draw_buffer_gen,
                    size_of::<DrawUniform>() as u64,
                )
                .cloned()
        } else {
            None
        };
        let mut compiled_upload = if compiled_buffer.is_some() {
            let mut upload = self.shaders.compiled.take_mapped_upload();
            for (buf, sz, frame) in upload.unused_mapped.drain(..) {
                self.batch
                    .staging_ring
                    .return_mapped_unused(staging::AcquiredChunk::from_parts(buf, sz, frame));
            }
            Some(upload)
        } else {
            None
        };

        let pre_len = self.batch.pre_stage_uploads.len();
        let pre_aligned = pre_len.next_multiple_of(4);
        let in_batch_len = self.batch.staging_uploads.len();
        let in_batch_aligned = in_batch_len.next_multiple_of(4);
        let draw_aligned = draw_bytes_len.next_multiple_of(4);
        let compiled_fallback_len = if compiled_upload.as_ref().is_some_and(|u| u.has_fallback) {
            self.shaders.compiled.data_bytes().len()
        } else {
            0
        };
        let compiled_fallback_aligned = compiled_fallback_len.next_multiple_of(4);
        let compiled_fallback_dst = compiled_upload
            .as_ref()
            .map_or(0, |u| u.fallback_dst_offset);

        let pre_off = 0u64;
        let in_batch_off = pre_aligned as u64;
        let draw_off = in_batch_off + in_batch_aligned as u64;
        let compiled_off = draw_off + draw_aligned as u64;
        let total_upload_bytes = compiled_off + compiled_fallback_aligned as u64;

        if pre_len + in_batch_len > STAGING_HIGH_WATER_BYTES as usize {
            self.batch.staging_high_water_frame = self.frame.frame_number;
        }

        let mut ring_chunk =
            self.batch
                .staging_ring
                .acquire(&device, total_upload_bytes, self.frame.frame_number);
        let mut fallback_pre_buf: Option<wgpu::Buffer> = None;
        let mut fallback_in_batch_buf: Option<wgpu::Buffer> = None;

        let mut mapped_ok = false;
        if let Some(chunk) = ring_chunk.as_ref() {
            if let Ok(mut mapped) = chunk
                .buffer
                .slice(0..total_upload_bytes)
                .get_mapped_range_mut()
            {
                if pre_len > 0 {
                    mapped
                        .slice(..pre_len)
                        .copy_from_slice(&self.batch.pre_stage_uploads);
                    if pre_aligned > pre_len {
                        mapped.slice(pre_len..pre_aligned).fill(0);
                    }
                }
                if in_batch_len > 0 {
                    let s = in_batch_off as usize;
                    mapped
                        .slice(s..s + in_batch_len)
                        .copy_from_slice(&self.batch.staging_uploads);
                    if in_batch_aligned > in_batch_len {
                        mapped.slice(s + in_batch_len..s + in_batch_aligned).fill(0);
                    }
                }
                if draw_bytes_len > 0 {
                    let s = draw_off as usize;
                    mapped
                        .slice(s..s + draw_bytes_len)
                        .copy_from_slice(bytemuck::cast_slice(&self.batch.uniforms));
                }
                if compiled_fallback_len > 0 {
                    let s = compiled_off as usize;
                    mapped
                        .slice(s..s + compiled_fallback_len)
                        .copy_from_slice(self.shaders.compiled.data_bytes());
                    if compiled_fallback_aligned > compiled_fallback_len {
                        mapped
                            .slice(s + compiled_fallback_len..s + compiled_fallback_aligned)
                            .fill(0);
                    }
                }
                drop(mapped);
                chunk.buffer.unmap();
                mapped_ok = true;
            }
        }
        if !mapped_ok {
            ring_chunk = None;
        }
        if ring_chunk.is_none() && total_upload_bytes > 0 {
            // Fallback when total upload exceeds `device.limits().max_buffer_size`.
            if pre_len > 0 {
                let buf = device.create_buffer(&wgpu::BufferDescriptor {
                    label: Some("unbound fallback pre-staging"),
                    size: pre_aligned as u64,
                    usage: wgpu::BufferUsages::COPY_SRC | wgpu::BufferUsages::COPY_DST,
                    mapped_at_creation: false,
                });
                self.gpu
                    .queue
                    .write_buffer(&buf, 0, &self.batch.pre_stage_uploads);
                fallback_pre_buf = Some(buf);
            }
            if in_batch_len > 0 {
                let buf = device.create_buffer(&wgpu::BufferDescriptor {
                    label: Some("unbound fallback staging"),
                    size: in_batch_aligned as u64,
                    usage: wgpu::BufferUsages::COPY_SRC | wgpu::BufferUsages::COPY_DST,
                    mapped_at_creation: false,
                });
                self.gpu
                    .queue
                    .write_buffer(&buf, 0, &self.batch.staging_uploads);
                fallback_in_batch_buf = Some(buf);
            }
            if draw_bytes_len > 0 {
                self.gpu.queue.write_buffer(
                    self.batch.draw_buffer.as_ref().unwrap(),
                    0,
                    bytemuck::cast_slice(&self.batch.uniforms),
                );
            }
            if compiled_fallback_len > 0 {
                self.gpu.queue.write_buffer(
                    compiled_buffer.as_ref().unwrap(),
                    compiled_fallback_dst,
                    self.shaders.compiled.data_bytes(),
                );
            }
        }

        let draw_bg = self.batch.draw_bind_group.clone();
        let mut encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
            label: Some("unbound commands"),
        });
        if let Some(timing) = self.gpu.vulkan_timing.as_mut() {
            timing.begin_encoder(&mut encoder);
        }
        self.batch.indirect_args.clear_used_ranges(&mut encoder);
        if let Some(upload) = compiled_upload.as_ref()
            && let Some(dst_buf) = compiled_buffer.as_ref()
        {
            for c in &upload.chunks {
                encoder.copy_buffer_to_buffer(&c.buffer, 0, dst_buf, c.dst_offset, c.written);
            }
        }
        let mut direct_pre_chunks = std::mem::take(&mut self.batch.pre_stage_direct_chunks);
        let direct_pre_copies = std::mem::take(&mut self.batch.pre_stage_direct_copies);
        self.batch.pre_stage_direct_bytes = 0;
        for dc in &direct_pre_chunks {
            dc.chunk.buffer.unmap();
        }
        if !direct_pre_copies.is_empty() {
            for copy in &direct_pre_copies {
                encoder.copy_buffer_to_buffer(
                    &direct_pre_chunks[copy.chunk_idx].chunk.buffer,
                    copy.src_offset,
                    &copy.destination,
                    copy.dst_offset,
                    copy.size,
                );
            }
        }
        if let Some(chunk) = ring_chunk.as_ref() {
            for copy in &self.batch.pre_stage_copies {
                copy.encode(&mut encoder, &chunk.buffer, pre_off);
            }
            if draw_bytes_len > 0 {
                encoder.copy_buffer_to_buffer(
                    &chunk.buffer,
                    draw_off,
                    self.batch.draw_buffer.as_ref().unwrap(),
                    0,
                    draw_aligned as u64,
                );
            }
            if compiled_fallback_len > 0 {
                encoder.copy_buffer_to_buffer(
                    &chunk.buffer,
                    compiled_off,
                    compiled_buffer.as_ref().unwrap(),
                    compiled_fallback_dst,
                    compiled_fallback_aligned as u64,
                );
            }
        } else if let Some(buf) = fallback_pre_buf.as_ref() {
            for copy in &self.batch.pre_stage_copies {
                copy.encode(&mut encoder, buf, 0);
            }
        }
        let mut submitted_readbacks = Vec::new();
        let mut op_idx = 0usize;
        while op_idx < passes.len() {
            if matches!(passes[op_idx], Op::Dispatch(_)) {
                let start = op_idx;
                while op_idx < passes.len() && matches!(passes[op_idx], Op::Dispatch(_)) {
                    op_idx += 1;
                }
                let timestamp_writes = self
                    .gpu
                    .vulkan_timing
                    .as_mut()
                    .and_then(|t| t.compute_pass_timestamp_writes());
                compute::encode_batch(
                    &mut encoder,
                    passes[start..op_idx].iter().filter_map(|op| match op {
                        Op::Dispatch(d) => Some(d),
                        _ => None,
                    }),
                    timestamp_writes,
                );
                continue;
            }
            let op = &mut passes[op_idx];
            op_idx += 1;
            let pass = match op {
                Op::Pass(pass) => pass,
                Op::StageCopy(copy) => {
                    if let Some(chunk) = ring_chunk.as_ref() {
                        copy.encode(&mut encoder, &chunk.buffer, in_batch_off);
                    } else if let Some(buf) = fallback_in_batch_buf.as_ref() {
                        copy.encode(&mut encoder, buf, 0);
                    }
                    continue;
                }
                Op::Mips(texture, format, packed, layers) => {
                    self.shaders
                        .mipmaps
                        .prepare(&device, texture, *format, *packed);
                    self.shaders.mipmaps.encode(
                        &mut encoder,
                        texture,
                        *format,
                        *packed,
                        0,
                        *layers,
                    );
                    continue;
                }
                Op::AsyncReadback(slot) => {
                    if let Some(req) = slot.take() {
                        req.encode(&mut encoder);
                        submitted_readbacks.push(req);
                    }
                    continue;
                }
                Op::Dispatch(_) => unreachable!(),
                Op::IndirectArgs(copy) => {
                    copy.encode(&mut encoder);
                    continue;
                }
                Op::Window(copy) => {
                    copy.encode(&mut encoder, self.shaders.compiled.uniform_buffer());
                    continue;
                }
                Op::BufferCopy(c) => {
                    compute::encode_copy(&mut encoder, c);
                    continue;
                }
                Op::DepthBlit(b) => {
                    #[cfg(target_os = "linux")]
                    if let Some(native) = &b.native {
                        native.encode(&mut encoder);
                        continue;
                    }
                    let (pipeline, layout) = self.depth_blit_pipeline(
                        b.source_samples > 1,
                        b.samples,
                        b.samples > 1 && b.samples == b.source_samples,
                        b.format,
                        b.resolve_sample,
                        b.flip,
                    );
                    let group = b.group.clone().unwrap_or_else(|| {
                        device.create_bind_group(&wgpu::BindGroupDescriptor {
                            label: Some("unbound depth blit"),
                            layout: &layout,
                            entries: &[wgpu::BindGroupEntry {
                                binding: 0,
                                resource: wgpu::BindingResource::TextureView(&b.source),
                            }],
                        })
                    });
                    let mut rp = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                        label: Some("unbound depth blit"),
                        color_attachments: &[],
                        depth_stencil_attachment: Some(wgpu::RenderPassDepthStencilAttachment {
                            view: &b.destination,
                            depth_ops: Some(wgpu::Operations {
                                load: wgpu::LoadOp::Load,
                                store: wgpu::StoreOp::Store,
                            }),
                            stencil_ops: b.format.has_stencil_aspect().then_some(
                                wgpu::Operations {
                                    load: wgpu::LoadOp::Load,
                                    store: wgpu::StoreOp::Store,
                                },
                            ),
                        }),
                        timestamp_writes: self
                            .gpu
                            .vulkan_timing
                            .as_mut()
                            .and_then(|t| t.render_pass_timestamp_writes()),
                        occlusion_query_set: None,
                        multiview_mask: None,
                    });
                    rp.set_pipeline(&pipeline);
                    rp.set_bind_group(0, &group, &[]);
                    rp.draw(0..3, 0..1);
                    drop(rp);
                    #[cfg(target_os = "linux")]
                    if let Some(native) = &b.native_after {
                        native.encode(&mut encoder);
                    }
                    continue;
                }
                Op::DepthCopy(c) => {
                    let filled = resources::filled_depth_copy(c.target.texture().format());
                    let (pipeline, layout) =
                        self.depth_copy_pipeline(c.kind, c.depth.texture().sample_count(), filled);
                    let group = device.create_bind_group(&wgpu::BindGroupDescriptor {
                        label: Some("unbound depth copy"),
                        layout: &layout,
                        entries: &[wgpu::BindGroupEntry {
                            binding: 0,
                            resource: wgpu::BindingResource::TextureView(&c.depth),
                        }],
                    });
                    let mut rp = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                        label: Some("unbound depth copy"),
                        color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                            view: &c.target,
                            depth_slice: None,
                            resolve_target: None,
                            ops: wgpu::Operations {
                                load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                                store: wgpu::StoreOp::Store,
                            },
                        })],
                        depth_stencil_attachment: None,
                        timestamp_writes: self
                            .gpu
                            .vulkan_timing
                            .as_mut()
                            .and_then(|t| t.render_pass_timestamp_writes()),
                        occlusion_query_set: None,
                        multiview_mask: None,
                    });
                    rp.set_pipeline(&pipeline);
                    rp.set_bind_group(0, &group, &[]);
                    rp.draw(0..3, 0..1);
                    continue;
                }
                Op::Copy(c) => {
                    // Texels in another storage are drawn into a level of the destination's first.
                    let repacked = c.channels.as_ref().map(|channels| {
                        let (pipeline, group, format, target_packed) = match channels.transfer {
                            ChannelTransfer::Storage(kind) => {
                                let (pipeline, layout) =
                                    self.depth_copy_pipeline(kind, c.source.sample_count(), false);
                                let group =
                                    Self::channel_copy_group(&device, &layout, &channels.source);
                                let target_format = match kind {
                                    CopyKind::Rg8ToRgba8Srgb => wgpu::TextureFormat::Rgba8UnormSrgb,
                                    CopyKind::Rgba8SrgbToRg8 => wgpu::TextureFormat::Rg8Unorm,
                                    _ => c.destination.format().remove_srgb_suffix(),
                                };
                                (pipeline, group, target_format, kind.native_packed())
                            }
                            ChannelTransfer::PackedBits {
                                source,
                                destination,
                                destination_format,
                                destination_packed,
                            } => {
                                let (pipeline, layout) = self.packed_bits_pipeline(
                                    source,
                                    destination,
                                    destination_format,
                                    destination_packed,
                                );
                                let group =
                                    Self::channel_copy_group(&device, &layout, &channels.source);
                                (pipeline, group, destination_format, destination_packed)
                            }
                            ChannelTransfer::Framebuffer {
                                srgb,
                                display,
                                destination_format,
                                destination_packed,
                            } => {
                                let repack;
                                let view = if let Some(FramebufferDisplay {
                                    format,
                                    resize_uniform,
                                }) = display
                                {
                                    repack = self.repack_texture(
                                        format,
                                        wgpu::MetalPackedFormat::None,
                                        channels.size,
                                        true,
                                    );
                                    let transfer = if resize_uniform.is_some() {
                                        FramebufferTransfer::ResizeToDisplay
                                    } else {
                                        FramebufferTransfer::LinearToDisplay
                                    };
                                    let (pipeline, group) = self.framebuffer_copy_resources(
                                        &channels.source,
                                        format,
                                        wgpu::MetalPackedFormat::None,
                                        transfer,
                                    );
                                    draw_channel_copy(
                                        &mut encoder,
                                        &repack.target,
                                        &pipeline,
                                        &group,
                                        resize_uniform
                                            .map(|offset| (draw_bg.as_ref().unwrap(), offset)),
                                    );
                                    repack.sample(srgb)
                                } else {
                                    &channels.source
                                };
                                let transfer = if srgb {
                                    FramebufferTransfer::SrgbToTexture
                                } else {
                                    FramebufferTransfer::UnormToTexture
                                };
                                let (pipeline, group) = self.framebuffer_copy_resources(
                                    view,
                                    destination_format,
                                    destination_packed,
                                    transfer,
                                );
                                (pipeline, group, destination_format, destination_packed)
                            }
                        };
                        let repacked =
                            self.repack_texture(format, target_packed, channels.size, false);
                        draw_channel_copy(&mut encoder, &repacked.target, &pipeline, &group, None);
                        repacked.texture
                    });
                    let (source, source_mip, source_origin) = match &repacked {
                        Some(texture) => (
                            texture,
                            0,
                            wgpu::Origin3d {
                                z: 0,
                                ..c.source_origin
                            },
                        ),
                        None => (&c.source, c.source_mip, c.source_origin),
                    };
                    c.encode_from(&mut encoder, (source, source_mip, source_origin));
                    continue;
                }
            };
            for copy in &pass.args {
                copy.encode(&mut encoder);
            }
            for copy in &pass.windows {
                copy.encode(&mut encoder, self.shaders.compiled.uniform_buffer());
            }
            if let (Some(seed), wgpu::LoadOp::Load) = (&pass.seed, pass.color_load)
                && let Some((texture, ..)) = &pass.target.texture
                && seed.size() == texture.size()
            {
                encoder.copy_texture_to_texture(
                    seed.as_image_copy(),
                    texture.as_image_copy(),
                    texture.size(),
                );
            }
            // The first color, then the further ones (cleared or loaded alike; integer ones
            // store the clear color's bits or truncate floats as their device does, packed ones
            // round it as their device does).
            let conventions = self.gpu.conventions;
            let load =
                |op: wgpu::LoadOp<wgpu::Color>, format, alpha_one, packed, native_packed, level| {
                    match op {
                        wgpu::LoadOp::Clear(mut c) => {
                            if alpha_one {
                                c.a = 1.0;
                            }
                            let c = if native_packed != wgpu::MetalPackedFormat::None {
                                c
                            } else {
                                let c = resources::unorm8_clear_color(format, c);
                                let [r, g, b, a] = packed_clear(
                                    conventions,
                                    packed,
                                    level,
                                    [c.r as f32, c.g as f32, c.b as f32, c.a as f32],
                                );
                                if packed == 0 {
                                    c
                                } else {
                                    wgpu::Color {
                                        r: r as f64,
                                        g: g as f64,
                                        b: b as f64,
                                        a: a as f64,
                                    }
                                }
                            };
                            wgpu::LoadOp::Clear(resources::integer_clear_with_mode(
                                format,
                                c,
                                conventions.integer_clear_truncates_float,
                            ))
                        }
                        load => load,
                    }
                };
            let mut colors_stack: [Option<wgpu::RenderPassColorAttachment<'_>>; 8] =
                [const { None }; 8];
            let mut colors_len = 0usize;
            let mut colors_overflow: Vec<Option<wgpu::RenderPassColorAttachment<'_>>> = Vec::new();
            let total_colors =
                usize::from(pass.target.color.is_some() && pass.target.format.is_some())
                    + pass.target.extra.len();
            if let Some((view, format)) = pass.target.color.as_ref().zip(pass.target.format) {
                let att = Some(wgpu::RenderPassColorAttachment {
                    view,
                    depth_slice: pass.target.depth_slice,
                    resolve_target: pass.target.resolve.as_ref(),
                    ops: wgpu::Operations {
                        load: load(
                            pass.color_load,
                            format,
                            pass.target.alpha_one,
                            pass.target.packed,
                            pass.target.native_packed,
                            level_of(&pass.target.texture),
                        ),
                        store: wgpu::StoreOp::Store,
                    },
                });
                if total_colors <= colors_stack.len() {
                    colors_stack[colors_len] = att;
                    colors_len += 1;
                } else {
                    colors_overflow.push(att);
                }
            }
            for (idx, e) in pass.target.extra.iter().enumerate() {
                let op = pass
                    .extra_color_loads
                    .get(idx)
                    .copied()
                    .unwrap_or(pass.color_load);
                let att = Some(wgpu::RenderPassColorAttachment {
                    view: &e.color,
                    depth_slice: e.depth_slice,
                    resolve_target: e.resolve.as_ref(),
                    ops: wgpu::Operations {
                        load: load(
                            op,
                            e.format,
                            e.alpha_one,
                            e.packed,
                            e.native_packed,
                            level_of(&e.texture),
                        ),
                        store: wgpu::StoreOp::Store,
                    },
                });
                if total_colors <= colors_stack.len() {
                    colors_stack[colors_len] = att;
                    colors_len += 1;
                } else {
                    colors_overflow.push(att);
                }
            }
            let colors: &[Option<wgpu::RenderPassColorAttachment<'_>>] =
                if total_colors <= colors_stack.len() {
                    &colors_stack[..colors_len]
                } else {
                    &colors_overflow
                };
            let is_shadow_pass = pass.target.format.is_none() && pass.target.depth.is_some();
            self.frame.frame_stats.render_passes =
                self.frame.frame_stats.render_passes.saturating_add(1);
            if is_shadow_pass {
                self.frame.frame_stats.shadow_passes =
                    self.frame.frame_stats.shadow_passes.saturating_add(1);
            }
            let mut rp = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("unbound pass"),
                color_attachments: colors,
                depth_stencil_attachment: pass.target.depth.as_ref().map(|depth| {
                    wgpu::RenderPassDepthStencilAttachment {
                        view: depth,
                        depth_ops: Some(wgpu::Operations {
                            load: match pass.depth_clear {
                                Some((d, _)) => wgpu::LoadOp::Clear(d),
                                None => wgpu::LoadOp::Load,
                            },
                            store: wgpu::StoreOp::Store,
                        }),
                        // A buffer without stencil (16 bits) has no stencil to load or clear.
                        stencil_ops: pass
                            .target
                            .depth_format
                            .is_some_and(|f| f.has_stencil_aspect())
                            .then_some(wgpu::Operations {
                                load: match pass.depth_clear {
                                    Some((_, s)) => wgpu::LoadOp::Clear(s),
                                    None => wgpu::LoadOp::Load,
                                },
                                store: wgpu::StoreOp::Store,
                            }),
                    }
                }),
                timestamp_writes: self
                    .gpu
                    .vulkan_timing
                    .as_mut()
                    .and_then(|t| t.render_pass_timestamp_writes()),
                occlusion_query_set: None,
                multiview_mask: None,
            });
            let mut current_viewport = None;
            let mut current_srp_bundle: Option<*const SrpBindBundle> = None;
            let mut current_pipeline: Option<&wgpu::RenderPipeline> = None;
            let mut current_group1: Option<&wgpu::BindGroup> = None;
            let mut current_group2: Option<&wgpu::BindGroup> = None;
            let mut current_group3: Option<&wgpu::BindGroup> = None;
            let mut current_vb: [Option<(&wgpu::Buffer, u64)>; 5] = [None; 5];
            let mut current_ib: Option<(&wgpu::Buffer, wgpu::IndexFormat)> = None;
            let mut current_stencil: Option<u32> = None;
            let mut current_scissor: Option<[u32; 4]> = None;
            // Viewports and scissors are bottom-up (Unity's); a target stored top-down counts its
            // rows from the top.
            let target_height = pass.target.height;
            let top_down = self.gpu.conventions.top_down(pass.target.screen_like);
            let stored = |[x, y, w, h]: [f32; 4]| {
                [
                    x,
                    if top_down {
                        target_height as f32 - y - h
                    } else {
                        y
                    },
                    w,
                    h,
                ]
            };
            let stored_rect = |[x, y, w, h]: [u32; 4]| {
                [
                    x,
                    if top_down {
                        target_height.saturating_sub(y + h)
                    } else {
                        y
                    },
                    w,
                    h,
                ]
            };
            for item in &pass.items {
                let viewport = match item {
                    PassItem::Clear(_, _, v) => {
                        clamp_viewport(*v, pass.target.width, pass.target.height)
                    }
                    PassItem::Draw(d) => d.viewport,
                };
                if viewport[2] <= 0.0 || viewport[3] <= 0.0 {
                    continue;
                }
                if current_viewport != Some(viewport) {
                    let [x, y, w, h] = stored(viewport);
                    rp.set_viewport(x, y, w, h, 0.0, 1.0);
                    current_viewport = Some(viewport);
                }
                match item {
                    PassItem::Clear(pipeline, offset, _) => {
                        let s = stored_rect(clamp_rect(
                            viewport,
                            pass.target.width,
                            pass.target.height,
                        ));
                        if current_pipeline != Some(pipeline) {
                            rp.set_pipeline(pipeline);
                            current_pipeline = Some(pipeline);
                        }
                        rp.set_bind_group(0, draw_bg.as_ref().unwrap(), &[*offset]);
                        current_srp_bundle = None;
                        current_group1 = None;
                        current_group2 = None;
                        current_group3 = None;
                        if current_stencil != Some(0) {
                            rp.set_stencil_reference(0);
                            current_stencil = Some(0);
                        }
                        if current_scissor != Some(s) {
                            rp.set_scissor_rect(s[0], s[1], s[2], s[3]);
                            current_scissor = Some(s);
                        }
                        rp.draw(0..3, 0..1);
                    }
                    PassItem::Draw(d) => {
                        let (id, ref program_offsets) = d.program;
                        let Some(uniform_group) = self.shaders.compiled.uniform_group(id) else {
                            continue;
                        };
                        let (offsets, count) = program_offsets.dynamic_offsets(d.offset);
                        match &d.bindings {
                            DrawBindings::Srp(bundle)
                                if current_srp_bundle == Some(Arc::as_ptr(bundle)) =>
                            {
                                rp.set_bind_group(0, uniform_group, &offsets[..count]);
                            }
                            DrawBindings::Srp(bundle) => {
                                if current_pipeline != Some(&bundle.pipeline) {
                                    rp.set_pipeline(&bundle.pipeline);
                                    current_pipeline = Some(&bundle.pipeline);
                                    self.frame.frame_stats.set_pass_calls =
                                        self.frame.frame_stats.set_pass_calls.saturating_add(1);
                                }
                                rp.set_bind_group(0, uniform_group, &offsets[..count]);
                                if current_group1 != Some(&bundle.material) {
                                    rp.set_bind_group(1, &bundle.material, &[]);
                                    current_group1 = Some(&bundle.material);
                                }
                                if let Some(texture) = &bundle.texture
                                    && current_group2 != Some(texture)
                                {
                                    rp.set_bind_group(2, texture, &[]);
                                    current_group2 = Some(texture);
                                }
                                if let Some(buffers) = &bundle.buffers
                                    && current_group3 != Some(buffers)
                                {
                                    rp.set_bind_group(3, buffers, &[]);
                                    current_group3 = Some(buffers);
                                }
                                current_srp_bundle = Some(Arc::as_ptr(bundle));
                            }
                            DrawBindings::Owned {
                                pipeline,
                                material,
                                texture,
                                buffers,
                            } => {
                                current_srp_bundle = None;
                                if current_pipeline != Some(pipeline) {
                                    rp.set_pipeline(pipeline);
                                    current_pipeline = Some(pipeline);
                                    self.frame.frame_stats.set_pass_calls =
                                        self.frame.frame_stats.set_pass_calls.saturating_add(1);
                                }
                                rp.set_bind_group(0, uniform_group, &offsets[..count]);
                                if current_group1 != Some(material) {
                                    rp.set_bind_group(1, material, &[]);
                                    current_group1 = Some(material);
                                }
                                if let Some(texture) = texture
                                    && current_group2 != Some(texture)
                                {
                                    rp.set_bind_group(2, texture, &[]);
                                    current_group2 = Some(texture);
                                }
                                if let Some(buffers) = buffers
                                    && current_group3 != Some(buffers)
                                {
                                    rp.set_bind_group(3, buffers, &[]);
                                    current_group3 = Some(buffers);
                                }
                            }
                        }
                        let mask = d.vertex_stream_mask;
                        if mask != 0 {
                            let first = u64::from(d.first_bound_vertex);
                            if mask & resources::VERTEX_STREAM_POS != 0 {
                                let off = first * size_of::<resources::PositionVertex>() as u64;
                                if current_vb[0] != Some((&d.vertex, off)) {
                                    rp.set_vertex_buffer(0, d.vertex.slice(off..));
                                    current_vb[0] = Some((&d.vertex, off));
                                }
                            }
                            if mask & resources::VERTEX_STREAM_UV0 != 0 {
                                let off = d.vertex_sections.uv0_offset
                                    + first * size_of::<resources::Uv0Vertex>() as u64;
                                if current_vb[1] != Some((&d.vertex, off)) {
                                    rp.set_vertex_buffer(1, d.vertex.slice(off..));
                                    current_vb[1] = Some((&d.vertex, off));
                                }
                            }
                            if mask & resources::VERTEX_STREAM_NT != 0 {
                                let off = d.vertex_sections.nt_offset
                                    + first * size_of::<resources::NormalTangentVertex>() as u64;
                                if current_vb[2] != Some((&d.vertex, off)) {
                                    rp.set_vertex_buffer(2, d.vertex.slice(off..));
                                    current_vb[2] = Some((&d.vertex, off));
                                }
                            }
                            if mask & resources::VERTEX_STREAM_CUV != 0 {
                                let off = d.vertex_sections.cuv_offset
                                    + first * size_of::<resources::ColorUv123Vertex>() as u64;
                                if current_vb[3] != Some((&d.vertex, off)) {
                                    rp.set_vertex_buffer(3, d.vertex.slice(off..));
                                    current_vb[3] = Some((&d.vertex, off));
                                }
                            }
                            if mask & resources::VERTEX_STREAM_EXTRA != 0
                                && let Some(extra) = &d.extra
                            {
                                let off = first * size_of::<resources::ExtraVertex>() as u64;
                                if current_vb[4] != Some((extra, off)) {
                                    rp.set_vertex_buffer(4, extra.slice(off..));
                                    current_vb[4] = Some((extra, off));
                                }
                            }
                        }
                        if current_ib != Some((&d.index, d.index_format)) {
                            rp.set_index_buffer(d.index.slice(..), d.index_format);
                            current_ib = Some((&d.index, d.index_format));
                        }
                        if current_stencil != Some(d.stencil_ref) {
                            rp.set_stencil_reference(d.stencil_ref);
                            current_stencil = Some(d.stencil_ref);
                        }
                        let s = stored_rect(d.scissor);
                        if current_scissor != Some(s) {
                            rp.set_scissor_rect(s[0], s[1], s[2], s[3]);
                            current_scissor = Some(s);
                        }
                        match &d.indirect {
                            Some((args, offset, true)) => rp.draw_indexed_indirect(args, *offset),
                            Some((args, offset, false)) => rp.draw_indirect(args, *offset),
                            None => rp.draw_indexed(
                                d.range.clone(),
                                d.base_vertex,
                                d.first_instance..d.first_instance.saturating_add(d.instances),
                            ),
                        }
                        self.frame.frame_stats.draw_calls =
                            self.frame.frame_stats.draw_calls.saturating_add(1);
                        self.frame.frame_stats.batches =
                            self.frame.frame_stats.batches.saturating_add(1);
                        let instances = u64::from(d.instances.max(1));
                        let idx_count = d.range.len() as u64;
                        self.frame.frame_stats.triangles = self
                            .frame
                            .frame_stats
                            .triangles
                            .saturating_add((idx_count / 3).saturating_mul(instances));
                        let vtx_count = if d.vertex_sections.vertices > 0 {
                            u64::from(d.vertex_sections.vertices)
                        } else {
                            idx_count
                        };
                        self.frame.frame_stats.vertices = self
                            .frame
                            .frame_stats
                            .vertices
                            .saturating_add(vtx_count.saturating_mul(instances));
                        if is_shadow_pass {
                            self.frame.frame_stats.shadow_caster_draws =
                                self.frame.frame_stats.shadow_caster_draws.saturating_add(1);
                        }
                    }
                }
            }
            drop(rp);
            #[cfg(target_os = "linux")]
            if let Some(native) = pass.native_depth.as_ref().and_then(|d| d.native.as_ref()) {
                native.encode(&mut encoder);
            }
            if pass.target.auto_mips {
                if let (Some((texture, layer, _)), Some(format)) =
                    (&pass.target.texture, pass.target.format)
                {
                    self.shaders.mipmaps.prepare(
                        &device,
                        texture,
                        format,
                        pass.target.native_packed,
                    );
                    self.shaders.mipmaps.encode(
                        &mut encoder,
                        texture,
                        format,
                        pass.target.native_packed,
                        *layer,
                        1,
                    );
                }
            }
            for extra in &pass.target.extra {
                if extra.auto_mips {
                    if let Some((texture, layer, _)) = &extra.texture {
                        self.shaders.mipmaps.prepare(
                            &device,
                            texture,
                            extra.format,
                            extra.native_packed,
                        );
                        self.shaders.mipmaps.encode(
                            &mut encoder,
                            texture,
                            extra.format,
                            extra.native_packed,
                            *layer,
                            1,
                        );
                    }
                }
            }
        }
        let closed_vulkan_frame =
            if closing_frame && let Some(timing) = self.gpu.vulkan_timing.as_mut() {
                timing.finish_encoder(&mut encoder);
                true
            } else {
                false
            };
        let submission_index = self.submit_timed([encoder.finish()]);
        if closed_vulkan_frame && let Some(timing) = self.gpu.vulkan_timing.as_mut() {
            timing.arm_submitted();
        }
        if let Some(chunk) = ring_chunk.take() {
            self.batch.staging_ring.recycle(chunk);
        }
        for dc in direct_pre_chunks.drain(..) {
            self.batch.staging_ring.recycle(dc.chunk);
        }
        if let Some(mut upload) = compiled_upload.take() {
            for c in upload.chunks.drain(..) {
                self.batch
                    .staging_ring
                    .recycle(staging::AcquiredChunk::from_parts(
                        c.buffer,
                        c.size,
                        c.last_used_frame,
                    ));
            }
        }
        if !submitted_readbacks.is_empty() {
            self.resources
                .readback_hub
                .arm_submitted(submitted_readbacks, &submission_index);
        }
        // The next submission's argument copies run after this one's draws.
        self.batch.indirect_args.reset();
        for op in passes.drain(..) {
            if let Op::Pass(mut pass) = op
                && pass.items.capacity() > 0
                && self.batch.pass_item_pool.len() < MAX_POOLED_PASS_ITEMS
            {
                pass.items.clear();
                if pass.items.capacity() > MAX_POOLED_PASS_ITEM_CAP {
                    pass.items.shrink_to(MAX_POOLED_PASS_ITEM_CAP);
                }
                self.batch.pass_item_pool.push_back(pass.items);
            }
        }
        self.recycle_passes_scratch(passes);
        closed_vulkan_frame
    }

    pub(crate) fn readback_hub(&self) -> Arc<readback::AsyncReadbackHub> {
        Arc::clone(&self.resources.readback_hub)
    }

    pub(crate) fn vulkan_timing_ring(&self) -> Option<Arc<vulkan_timing::VulkanGpuTimingRing>> {
        self.gpu.vulkan_timing.as_ref().map(|t| t.ring())
    }

    #[cfg(target_os = "macos")]
    pub(crate) fn metal_timing_ring(&self) -> Option<Arc<metal_timing::MetalGpuTimingRing>> {
        self.gpu.metal_timing.as_ref().map(|t| t.ring())
    }

    pub(crate) fn graphics_fence_completed_atomic(&self) -> Arc<std::sync::atomic::AtomicU64> {
        Arc::clone(&self.gpu.fence_completed)
    }

    /// Signals a GPU graphics fence sequence after all prior submitted queue work (including
    /// pending `wgpu` staging buffer/texture writes) completes.
    /// On macOS Metal, commits a marker command buffer on the same `MTLCommandQueue` whose
    /// completion handler advances `fence_completed` atomically on Metal's completion thread.
    /// On OpenGL Core and Vulkan, registers a `wgpu::Queue::on_submitted_work_done` callback
    /// polled on `EndFrame` and explicit fence polls.
    pub(super) fn signal_graphics_fence(&mut self, sequence: u64, flush_queue_writes: bool) {
        use std::sync::atomic::Ordering;
        self.gpu.fence_issued = self.gpu.fence_issued.max(sequence);
        if flush_queue_writes {
            // Commit any staged wgpu queue writes (write_buffer / write_texture) to the GPU queue
            // strictly ahead of the fence marker on all backends including Metal.
            self.gpu.queue.submit([]);
        }
        #[cfg(target_os = "macos")]
        if let Some(signaler) = self.gpu.metal_fence_queue.as_ref()
            && signaler.signal(sequence, &self.gpu.fence_completed)
        {
            return;
        }
        let completed = Arc::clone(&self.gpu.fence_completed);
        self.gpu.queue.on_submitted_work_done(move || {
            completed.fetch_max(sequence, Ordering::Release);
        });
    }

    #[cfg(test)]
    pub(crate) fn submit_count(&self) -> u64 {
        self.gpu.submit_count
    }

    /// Submits GPU work to `self.queue`, bracketing it with hardware Metal GPU timing markers on
    /// macOS when `metal_timing` is active.
    pub(super) fn submit_timed<I>(&mut self, commands: I) -> wgpu::SubmissionIndex
    where
        I: IntoIterator<Item = wgpu::CommandBuffer>,
    {
        self.gpu.submit_count += 1;
        #[cfg(target_os = "macos")]
        if let Some(timing) = self.gpu.metal_timing.as_mut() {
            return timing.submit_timed(&self.gpu.queue, commands);
        }
        self.gpu.queue.submit(commands)
    }

    /// The pixels of a rectangle of a texture (0: this frame's screen) after everything queued:
    /// RGBA rows bottom first, 4 bytes per pixel, or 4 `f32`s when `float`.
    pub fn read_pixels(&mut self, texture: u64, rect: [i32; 4], float: bool) -> Option<Vec<u8>> {
        let options = TextureReadOptions {
            float,
            current_attachment: true,
            ..Default::default()
        };
        self.read_texture(texture, 0, 0, rect, options)
    }

    /// A read of the part of `rect` inside a screen of `size` that no pass has started:
    /// transparent black, four bytes or floats per pixel.
    fn unstarted_screen(size: (u32, u32), rect: [i32; 4], float: bool) -> Vec<u8> {
        let (tw, th) = (size.0 as i32, size.1 as i32);
        let w = ((rect[0] + rect[2]).clamp(0, tw) - rect[0].clamp(0, tw)) as usize;
        let h = ((rect[1] + rect[3]).clamp(0, th) - rect[1].clamp(0, th)) as usize;
        vec![0; w * h * if float { 16 } else { 4 }]
    }

    /// Resolves texture readback parameters shared between synchronous and asynchronous reads.
    fn resolve_texture_read_plan(
        &mut self,
        texture: u64,
        mip: u32,
        layer: u32,
        rect: [i32; 4],
        options: TextureReadOptions,
    ) -> TextureReadPlan {
        let TextureReadOptions {
            float,
            current_attachment,
            unorm16_reciprocal,
        } = options;
        let (native_packed, alpha_only) = if texture == 0 {
            (wgpu::MetalPackedFormat::None, false)
        } else {
            self.resources
                .textures
                .get(&texture)
                .map_or((wgpu::MetalPackedFormat::None, false), |g| {
                    (g.native_packed, g.alpha_only)
                })
        };
        let source = if texture == 0 {
            if self.targets.screen_touched {
                let Some(screen) = self.targets.screens[self.targets.screen_slot].as_ref() else {
                    return TextureReadPlan::Immediate(None);
                };
                screen.texture.clone()
            } else {
                // Before this frame's first screen pass the screen still shows the last frame:
                // its own slot holds an older one until that pass carries the screen forward. On
                // the first frame and after a resize it is transparent black, as that pass
                // starts it (tests/projects/screenread).
                match self.previous_screen() {
                    Some(previous) => previous,
                    // Before any frame has begun there is no screen to read.
                    None if self.frame.frame_number == 0 => {
                        return TextureReadPlan::Immediate(None);
                    }
                    None if mip != 0 || layer != 0 => return TextureReadPlan::Immediate(None),
                    None => {
                        return TextureReadPlan::Immediate(Some(Self::unstarted_screen(
                            self.targets.screen_size,
                            rect,
                            float,
                        )));
                    }
                }
            }
        } else {
            let Some(gpu) = self.resources.textures.get(&texture) else {
                return TextureReadPlan::Immediate(None);
            };
            if gpu.depth_only {
                self.warn_once(WarnKey::One(WarnKind::ReadDepthOnly, texture), || {
                    format!("reading the pixels of depth-only render texture {texture}, which has no color image (unmeasured): nothing read")
                });
                return TextureReadPlan::Immediate(None);
            }
            let current = &self.resources.textures.get(&texture).unwrap().texture;
            if !current_attachment {
                self.targets
                    .resolve_history
                    .get(current)
                    .map_or(current, |history| &history.texture)
                    .clone()
            } else {
                current.clone()
            }
        };
        if mip >= source.mip_level_count() {
            return TextureReadPlan::Immediate(None);
        }
        let level = source.size().mip_level_size(mip, source.dimension());
        if layer >= level.depth_or_array_layers {
            return TextureReadPlan::Immediate(None);
        }
        let format = source.format();
        // Integer texels have no colors to read (ReadPixels refuses those targets); blocks are
        // no texels.
        if resources::is_integer(format) || format.is_compressed() {
            return TextureReadPlan::Immediate(None);
        }
        let (tw, th) = (level.width as i32, level.height as i32);
        let x0 = rect[0].clamp(0, tw);
        let y0 = rect[1].clamp(0, th);
        let x1 = (rect[0] + rect[2]).clamp(0, tw);
        let y1 = (rect[1] + rect[3]).clamp(0, th);
        let (w, h) = ((x1 - x0) as u32, (y1 - y0) as u32);
        if w == 0 || h == 0 {
            return TextureReadPlan::Immediate(Some(Vec::new()));
        }
        // A screen stored top-down (or its stand-in) is read from its last rows up, so rows
        // still come bottom first.
        let top_down = self.stored_as_screen(texture) && self.gpu.conventions.top_down(true);
        let y0 = if top_down { th - y1 } else { y0 };
        let Some(texel) = format.block_copy_size(None) else {
            return TextureReadPlan::Immediate(None);
        };
        let row = (w * texel).next_multiple_of(wgpu::COPY_BYTES_PER_ROW_ALIGNMENT);
        TextureReadPlan::Copy {
            source,
            mip,
            layer,
            x0: x0 as u32,
            y0: y0 as u32,
            w,
            h,
            row,
            copy_len: row as u64 * h as u64,
            decode: readback::TextureDecodeParams {
                w,
                h,
                row,
                texel,
                format,
                native_packed,
                alpha_only,
                top_down,
                float,
                unorm16_reciprocal,
            },
        }
    }

    /// As [`Self::read_pixels`], from a mip level of a layer (an array slice, a cube face or a
    /// volume's depth slice at that level); `None` when the texture has no such level or layer.
    pub fn read_texture(
        &mut self,
        texture: u64,
        mip: u32,
        layer: u32,
        rect: [i32; 4],
        options: TextureReadOptions,
    ) -> Option<Vec<u8>> {
        self.flush_deferred();
        match self.resolve_texture_read_plan(texture, mip, layer, rect, options) {
            TextureReadPlan::Immediate(result) => result,
            TextureReadPlan::Copy {
                source,
                mip,
                layer,
                x0,
                y0,
                w,
                h,
                row,
                copy_len,
                decode,
            } => self.read_gpu_data(
                copy_len,
                "unbound read pixels",
                |encoder, staging| {
                    encoder.copy_texture_to_buffer(
                        wgpu::TexelCopyTextureInfo {
                            texture: &source,
                            mip_level: mip,
                            origin: wgpu::Origin3d {
                                x: x0,
                                y: y0,
                                z: layer,
                            },
                            aspect: wgpu::TextureAspect::All,
                        },
                        wgpu::TexelCopyBufferInfo {
                            buffer: staging,
                            layout: wgpu::TexelCopyBufferLayout {
                                offset: 0,
                                bytes_per_row: Some(row),
                                rows_per_image: Some(h),
                            },
                        },
                        wgpu::Extent3d {
                            width: w,
                            height: h,
                            depth_or_array_layers: 1,
                        },
                    );
                },
                |data| readback::decode_texture_readback(data, &decode),
            ),
        }
    }

    /// Enqueues an asynchronous GPU texture copy in strict command-stream order without blocking.
    pub(super) fn enqueue_texture_readback(
        &mut self,
        id: u64,
        texture: u64,
        mip: u32,
        layer: u32,
        rect: [i32; 4],
        options: TextureReadOptions,
    ) {
        if !self.batch.deferred_passes.is_empty() {
            let mut passes = std::mem::take(&mut self.batch.deferred_passes);
            self.batch.deferred_open = false;
            self.process_packed(&mut passes);
            self.batch.deferred_passes = passes;
        }
        match self.resolve_texture_read_plan(texture, mip, layer, rect, options) {
            TextureReadPlan::Immediate(result) => {
                self.resources.readback_hub.finish_immediate(id, result);
            }
            TextureReadPlan::Copy {
                source,
                mip,
                layer,
                x0,
                y0,
                w,
                h,
                row,
                copy_len,
                decode,
            } => {
                let Some(staging) = self
                    .resources
                    .readback_hub
                    .acquire_staging(copy_len, self.frame.frame_number)
                else {
                    self.resources.readback_hub.finish_immediate(id, None);
                    return;
                };
                if texture != 0 {
                    self.batch.pending_texture_handles.insert(texture);
                }
                self.batch.pending_texture_storage.insert(source.clone());
                self.batch.deferred_open = false;
                self.batch.deferred_passes.push(Op::AsyncReadback(Some(
                    readback::PendingReadback {
                        id,
                        copy: readback::PendingCopy::Texture {
                            source,
                            mip,
                            layer,
                            x0,
                            y0,
                            w,
                            h,
                            row,
                        },
                        staging,
                        copy_len,
                        decode: readback::ReadbackDecode::Texture(decode),
                    },
                )));
                if self.exceeds_pending_budget(&self.batch.deferred_passes) {
                    self.flush_deferred();
                }
            }
        }
    }
}

enum TextureReadPlan {
    Immediate(Option<Vec<u8>>),
    Copy {
        source: wgpu::Texture,
        mip: u32,
        layer: u32,
        x0: u32,
        y0: u32,
        w: u32,
        h: u32,
        row: u32,
        copy_len: u64,
        decode: readback::TextureDecodeParams,
    },
}

impl Drop for UnityRenderer {
    fn drop(&mut self) {
        for dc in self.batch.pre_stage_direct_chunks.drain(..) {
            self.batch.staging_ring.return_mapped_unused(dc.chunk);
        }
        self.batch.pre_stage_direct_copies.clear();
        self.batch.pre_stage_direct_bytes = 0;
        self.batch.staging_ring.clear();
        self.resources.readback_hub.clear();
        if let Some(cache) = self.gpu.pipeline_cache.as_ref() {
            cache.flush_and_log();
        }
    }
}

/// The texture whose depth buffer a target binds (`SetTarget`'s color and depth handles, as
/// `resolve_target` attaches them): none for [`commands::NO_TEXTURE`] or the screen, the color's
/// own for 0 or the color itself, else the depth handle's.
fn depth_owner(color: u64, depth: u64) -> Option<u64> {
    match depth {
        commands::NO_TEXTURE => None,
        0 => (color != 0).then_some(color),
        d => Some(d),
    }
}

/// Copies a float texture's values into an integer texture of its size as their bits, texel for
/// texel (`SCALAR`: `u32` or `i32`).
/// Copies 8-bit normalized texels into a texture of their level's size in another channel count
/// ([`ChannelCopy`]).
const CHANNEL_COPY_WGSL: &str = r#"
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

const PACKED_BITS_COPY_WGSL: &str = r#"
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
const FRAMEBUFFER_RESIZE_WGSL: &str = r#"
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
const FRAMEBUFFER_UNORM_COPY_WGSL: &str = r#"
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
fn shifted_copy_axis(origin: i32, source: u32, destination: u32) -> Option<(u32, u32, u32)> {
    let from = origin.saturating_neg().max(0) as u32;
    let to = origin.max(0) as u32;
    let size = source
        .saturating_sub(from)
        .min(destination.saturating_sub(to));
    (size > 0).then_some((from, to, size))
}

fn draw_channel_copy(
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
fn level_of(texture: &Option<(wgpu::Texture, u32, u32)>) -> u32 {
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
fn packed_clear(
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
const PACKED_TEXELS_WGSL: &str = r#"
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

const BITS_COPY_WGSL: &str = r#"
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
const DEPTH_COPY_WGSL: &str = r#"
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
const DEPTH_BLIT_WGSL: &str = r#"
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
const DEPTH_BLIT_PER_SAMPLE_WGSL: &str = r#"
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

fn last_pass(ops: &mut [Op]) -> &mut Pass {
    match ops.last_mut() {
        Some(Op::Pass(pass)) => pass,
        _ => unreachable!("a pass is open"),
    }
}

const IDENTITY: [f32; 16] = [
    1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
];

/// A viewport (x, y, w, h; bottom-up rows) cut to a target: wgpu's must lie inside it.
fn clamp_viewport(v: [f32; 4], w: u32, h: u32) -> [f32; 4] {
    let x0 = v[0].clamp(0.0, w as f32);
    let y0 = v[1].clamp(0.0, h as f32);
    let x1 = (v[0] + v[2]).clamp(0.0, w as f32);
    let y1 = (v[1] + v[3]).clamp(0.0, h as f32);
    [x0, y0, (x1 - x0).max(0.0), (y1 - y0).max(0.0)]
}

/// A pixel rect (x, y, w, h; bottom-up rows) clamped to a target.
fn clamp_rect(r: [f32; 4], w: u32, h: u32) -> [u32; 4] {
    let x0 = r[0].max(0.0).min(w as f32);
    let y0 = r[1].max(0.0).min(h as f32);
    let x1 = (r[0] + r[2]).max(0.0).min(w as f32);
    let y1 = (r[1] + r[3]).max(0.0).min(h as f32);
    let (x0, y0) = (x0.round() as u32, y0.round() as u32);
    let (x1, y1) = (x1.round() as u32, y1.round() as u32);
    [x0, y0, x1.saturating_sub(x0), y1.saturating_sub(y0)]
}

fn intersect(a: [u32; 4], b: [u32; 4]) -> [u32; 4] {
    let x0 = a[0].max(b[0]);
    let y0 = a[1].max(b[1]);
    let x1 = (a[0] + a[2]).min(b[0] + b[2]);
    let y1 = (a[1] + a[3]).min(b[1] + b[3]);
    [x0, y0, x1.saturating_sub(x0), y1.saturating_sub(y0)]
}

/// `UNBOUND_TRACE` includes `render`: the renderer reports what it skips.
/// `UNBOUND_TRACE_UNIFORMS`: the shaders (by a part of the name) whose draws log their uniforms.
fn trace_uniforms() -> Option<&'static str> {
    static FILTER: std::sync::OnceLock<Option<String>> = std::sync::OnceLock::new();
    FILTER
        .get_or_init(|| std::env::var("UNBOUND_TRACE_UNIFORMS").ok())
        .as_deref()
}

pub fn trace_render() -> bool {
    static ON: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *ON.get_or_init(|| {
        std::env::var("UNBOUND_TRACE")
            .map(|v| v == "all" || v.split(',').any(|c| c == "render" || c == "render-detail"))
            .unwrap_or(false)
    })
}

/// A `RenderStateBlock`'s overrides over a pass's render state; the stencil reference drawn with.
fn apply_override(
    state: &mut crate::materials::RenderState,
    stencil_ref: u32,
    o: &commands::StateOverride,
) -> u32 {
    use commands::state_mask;
    if o.mask & state_mask::BLEND != 0 {
        let [write_mask, src, dst, src_alpha, dst_alpha, op, op_alpha] = o.blend;
        // One Zero for color and alpha is Blend Off.
        state.blend = if [src, dst, src_alpha, dst_alpha] == [1, 0, 1, 0] {
            None
        } else {
            Some([src, dst, src_alpha, dst_alpha])
        };
        state.blend_op = [op, op_alpha];
        state.color_mask = write_mask;
        // A render state block's blend state is every target's.
        state.targets = None;
    }
    if o.mask & state_mask::RASTER != 0 {
        state.cull = o.cull;
        state.offset = [o.offset_factor.round() as i32, o.offset_units];
        state.conservative = o.conservative;
    }
    if o.mask & state_mask::CULL != 0 {
        state.cull = o.cull;
    }
    if o.mask & state_mask::DEPTH != 0 {
        state.zwrite = o.zwrite;
        state.ztest = o.ztest;
        state.gui_ztest = false;
    }
    if o.mask & state_mask::ENGINE_STENCIL != 0 {
        // Compare Always (8), pass Replace (2), keep (0) on failures, every bit written: the
        // engine's bits with the kept bits of the pass's own reference, whatever its test,
        // operation and write mask (tests/projects/builtinfx `deferredStencil.*`).
        let bits = o.stencil_ref as u32;
        let kept = o.stencil_read_mask as u32;
        state.stencil = Some(crate::materials::StencilState {
            comp: 8,
            pass: 2,
            fail: 0,
            zfail: 0,
            read_mask: 0xff,
            write_mask: 0xff,
            back: [8, 2, 0, 0],
        });
        return (stencil_ref & kept) | bits;
    }
    if o.mask & state_mask::STENCIL == 0 {
        return stencil_ref;
    }
    // Front faces, then back faces (the block's own).
    state.stencil = o.stencil_enabled.then(|| crate::materials::StencilState {
        comp: o.stencil[0],
        pass: o.stencil[1],
        fail: o.stencil[2],
        zfail: o.stencil[3],
        read_mask: o.stencil_read_mask,
        write_mask: o.stencil_write_mask,
        back: [o.stencil[4], o.stencil[5], o.stencil[6], o.stencil[7]],
    });
    o.stencil_ref as u32
}

/// A texture's anisotropic level under QualitySettings.anisotropicFiltering (`[mode, forced
/// minimum, maximum]`, mode 0 off, 1 per texture, 2 forced on): forced on, every texture filters
/// at least at the forced minimum, except one whose anisoLevel is 0, which opts out (the 6000.0
/// Texture.anisoLevel contract; the Cookie importer writes 0: tests/projects/urp
/// cookie_directional); never above the maximum.
fn effective_aniso([mode, forced_min, global_max]: [i32; 3], level: i32) -> i32 {
    match mode {
        0 => 1,
        2 if level == 0 => 1,
        2 => level.max(forced_min).min(global_max),
        _ => level.min(global_max),
    }
}

/// The determinant of a column-major 4x4 matrix's upper 3x3 (the sign of its handedness).
fn determinant3(m: &[f32; 16]) -> f32 {
    m[0] * (m[5] * m[10] - m[9] * m[6]) - m[4] * (m[1] * m[10] - m[9] * m[2])
        + m[8] * (m[1] * m[6] - m[5] * m[2])
}

/// What a planned draw binds, for [`external_index_refusal`]: whether its program reads vertex
/// inputs, whether its counts are read on the GPU, and the sizes of its vertex buffers (channels
/// 0..3, and 4..7 when bound).
struct DrawInputs {
    vertex_inputs: bool,
    indirect: bool,
    vertex_bytes: u64,
    extra_bytes: Option<u64>,
}

/// How a draw reads its indices (`DrawShape`; the default: as its submesh says).
#[derive(Debug, Clone, Copy, Default, PartialEq)]
struct DrawShape {
    /// The topology they are read as (none: the submesh's).
    topology: Option<resources::Topology>,
    /// Added to external indices (`DrawIndices`).
    base_vertex: i32,
    /// At most this many of the submesh's indices (0: all).
    count: u32,
    /// The indices are a buffer's 16-bit ones (`DrawIndices`), not the mesh's 32-bit ones.
    index16: bool,
}

/// The index format a draw of `topology` names in its pipeline: a strip's (16-bit for a buffer's
/// 16-bit indices, else 32-bit, as a mesh's are), none for a list.
pub(crate) fn strip_index(
    topology: resources::Topology,
    index16: bool,
) -> Option<wgpu::IndexFormat> {
    (topology == resources::Topology::LineStrip).then_some(if index16 {
        wgpu::IndexFormat::Uint16
    } else {
        wgpu::IndexFormat::Uint32
    })
}

/// The topology a `DrawShape` reads a draw's indices as (none: its submesh's own; the decoder
/// admits only these and that).
fn shape_topology(topology: u8) -> Option<resources::Topology> {
    match topology {
        commands::DRAW_SHAPE_TRIANGLES => Some(resources::Topology::Triangles),
        commands::DRAW_SHAPE_LINES => Some(resources::Topology::Lines),
        commands::DRAW_SHAPE_LINE_STRIP => Some(resources::Topology::LineStrip),
        commands::DRAW_SHAPE_POINTS => Some(resources::Topology::Points),
        _ => None,
    }
}

/// The vertices a draw of 16-bit indices with base vertex 0 can fetch: one per index value,
/// 0..=0xFFFF.
const INDEXED_VERTICES: u64 = 1 << 16;

/// Why draws cannot read `count` indices of `size` bytes from index `first` of a buffer (its size
/// in bytes and whether it can be read as indices; none: it does not exist), if they cannot. They
/// can when the buffer holds the range (a strip's pipeline names its index format, so any
/// topology a draw reads indices as is drawn), and each draw either reads no vertex inputs
/// (its pipeline binds no vertex buffer: "a draw call on the GPU, without a vertex buffer", the
/// indexed DrawProcedural 6000.0, so any index, base vertex or indirect count is safe) or is a
/// direct draw of 16-bit indices whose every vertex buffer holds a vertex for each of the 2^16
/// index values (the procedural stand-in's 65536): with base vertex 0, no index fetches past
/// vertex 0xFFFF (another base vertex could, so such a draw is refused).
fn external_index_refusal(
    buffer: Option<(u64, bool)>,
    (size, first, count): (u8, u32, u32),
    base_vertex: i32,
    draws: &[DrawInputs],
) -> Option<&'static str> {
    let Some((bytes, index_usage)) = buffer else {
        return Some("the buffer does not exist");
    };
    if !index_usage {
        return Some("the buffer cannot be read as indices");
    }
    if (u64::from(first) + u64::from(count)) * u64::from(size) > bytes {
        return Some("the indices pass the end of the buffer");
    }
    let vertex = size_of::<resources::Vertex>() as u64;
    let extra = size_of::<resources::ExtraVertex>() as u64;
    for d in draws.iter().filter(|d| d.vertex_inputs) {
        if size != commands::DRAW_INDEX_SIZE {
            return Some("the program reads vertex inputs, which 32-bit indices can pass");
        }
        if d.indirect {
            return Some("an indirect draw's base vertex is read on the GPU");
        }
        if base_vertex != 0 {
            return Some("the program reads vertex inputs, which a base vertex can pass");
        }
        if d.vertex_bytes / vertex < INDEXED_VERTICES
            || d.extra_bytes.is_some_and(|e| e / extra < INDEXED_VERTICES)
        {
            return Some("the draw's vertex buffers do not hold a vertex for every 16-bit index");
        }
    }
    None
}

/// Direct draw instance count after applying `CommandBuffer.SetInstanceMultiplier`.
/// `instances == 0` encodes an unmultiplied single-instance draw (OpenGL Core zero-count
/// procedural draws in Unity 6000.0, tests/projects/instancemultiplier).
fn effective_direct_instances(instances: u32, multiplier: u32) -> u32 {
    if instances == 0 {
        1
    } else {
        instances.wrapping_mul(multiplier)
    }
}

/// Copies `bytes` into `shadow` at `destination_offset`, returning `false` without panicking
/// if the offset overflows or the target range exceeds `shadow.len()`.
fn copy_into_shadow_checked(shadow: &mut [u8], destination_offset: u64, bytes: &[u8]) -> bool {
    let Some(start) = usize::try_from(destination_offset).ok() else {
        return false;
    };
    let Some(end) = start.checked_add(bytes.len()) else {
        return false;
    };
    let Some(target) = shadow.get_mut(start..end) else {
        return false;
    };
    target.copy_from_slice(bytes);
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn copy_into_shadow_checked_guards_bounds_and_overflow() {
        let mut shadow = [0u8; 16];
        assert!(copy_into_shadow_checked(&mut shadow, 4, &[1, 2, 3, 4]));
        assert_eq!(&shadow[4..8], &[1, 2, 3, 4]);

        // Out-of-bounds end leaves shadow untouched and does not panic.
        assert!(!copy_into_shadow_checked(&mut shadow, 14, &[9, 9, 9, 9]));
        assert_eq!(&shadow[14..16], &[0, 0]);

        // Offset past end and arithmetic overflow do not panic.
        assert!(!copy_into_shadow_checked(&mut shadow, 64, &[7, 7]));
        assert!(!copy_into_shadow_checked(&mut shadow, u64::MAX, &[7, 7]));
        assert!(!copy_into_shadow_checked(
            &mut shadow,
            usize::MAX as u64,
            &[7, 7]
        ));
    }

    /// The engine's stencil bits (a deferred G-buffer pass's) are set with no test beside the
    /// kept bits of the pass's own reference, whatever its test, operation and write mask
    /// (tests/projects/builtinfx `deferredStencil.*`: 0xC0 over a Standard object; 0xC2 for
    /// Ref 2, 0xC1 for Ref 1 Equal Keep and Ref 1 IncrSat, 0xC8 for Ref 8 WriteMask 0, 0xC0 for
    /// Ref 16 and Ref 32).
    #[test]
    fn engine_stencil_bits_join_the_passes_own() {
        let engine = commands::StateOverride {
            mask: commands::state_mask::ENGINE_STENCIL,
            blend: [0; 7],
            cull: 0,
            offset_units: 0,
            offset_factor: 0.0,
            conservative: false,
            zwrite: false,
            ztest: 0,
            stencil_enabled: false,
            stencil_ref: 0xC0,
            stencil_read_mask: 0x0F,
            stencil_write_mask: 0,
            stencil: [0; 8],
        };
        let mut plain = crate::materials::RenderState::default();
        assert_eq!(apply_override(&mut plain, 0, &engine), 0xC0);
        let s = plain.stencil.expect("the engine's stencil");
        assert_eq!(
            (s.comp, s.pass, s.fail, s.zfail, s.write_mask),
            (8, 2, 0, 0, 0xff)
        );
        let declared = |comp, pass, write_mask| crate::materials::RenderState {
            stencil: Some(crate::materials::StencilState {
                comp,
                pass,
                fail: 0,
                zfail: 0,
                read_mask: 0xff,
                write_mask,
                back: [comp, pass, 0, 0],
            }),
            ..Default::default()
        };
        // Equal with Keep, IncrSat, a zero write mask: the reference's kept bits all the same.
        for (state, reference, drawn) in [
            (declared(3, 0, 0xff), 1, 0xC1),
            (declared(8, 3, 0xff), 1, 0xC1),
            (declared(8, 2, 0), 8, 0xC8),
            (declared(8, 2, 0xff), 16, 0xC0),
            (declared(8, 2, 0xff), 32, 0xC0),
            // An idle block (Always, Keep: no stencil state) keeps its reference too.
            (crate::materials::RenderState::default(), 8, 0xC8),
        ] {
            let mut state = state;
            assert_eq!(apply_override(&mut state, reference, &engine), drawn);
            let s = state.stencil.expect("the engine's stencil");
            assert_eq!((s.comp, s.pass, s.write_mask, s.back[0]), (8, 2, 0xff, 8));
        }
    }

    /// A packed clear rounds to the channels' bits on a device whose clears round, on Vulkan at a
    /// texture's first level only, on Metal at every level (each color by its own packing);
    /// elsewhere it stays for the packing to truncate (tests/projects/samplerstates
    /// `Packed.*.clear`, `.mip.clear`,
    /// `.mrt.clear`, Vulkan and OpenGL Core Editors).
    #[test]
    fn packed_clears_round_at_the_levels_where_the_device_rounds() {
        use unbound_compat::GraphicsDevice;
        let vulkan = DeviceConventions::of(GraphicsDevice::Vulkan);
        let gl = DeviceConventions::of(GraphicsDevice::OpenGLCore);
        let color = [0.25, 0.5, 0.3, 0.7];
        // 0.5 of 31 rounds to 16 (132/255), of 63 to 32 (130/255); alpha 1 of 1555 rounds to 1.
        assert_eq!(
            packed_clear(vulkan, owned::PACKED_5551, 0, color),
            [66.0 / 255.0, 132.0 / 255.0, 74.0 / 255.0, 1.0]
        );
        assert_eq!(
            packed_clear(vulkan, owned::PACKED_565, 0, color)[1],
            130.0 / 255.0
        );
        assert_eq!(packed_clear(vulkan, owned::PACKED_565, 1, color), color);
        assert_eq!(packed_clear(gl, owned::PACKED_565, 0, color), color);
        assert_eq!(packed_clear(vulkan, 0, 0, color), color);
        // Metal rounds each channel to its nearest level, 4-4-4-4 included (0.7 at half
        // precision is 11 of 15), kept as that level's nearest byte (`metal.jsonl` Packed.*.clear).
        let metal = DeviceConventions::of(GraphicsDevice::Metal);
        let rounded = [68.0 / 255.0, 136.0 / 255.0, 85.0 / 255.0, 187.0 / 255.0];
        assert_eq!(packed_clear(metal, owned::PACKED_4444, 0, color), rounded);
        // A further level rounds there too (`Packed.*.mip.clear`), unlike Vulkan's: 0.25, 0.5,
        // 0.3 read 8/31, 16/31, 9/31 in a 1-5-5-5 target (66, 132, 74 as bytes).
        assert_eq!(packed_clear(metal, owned::PACKED_4444, 1, color), rounded);
        assert_eq!(
            packed_clear(metal, owned::PACKED_5551, 1, color),
            [66.0 / 255.0, 132.0 / 255.0, 74.0 / 255.0, 1.0]
        );
    }

    #[test]
    fn a_renderers_color_of_the_vertices_multiplies_them_as_bytes() {
        let color = [0.657, -0.1, 1.25, 0.5];
        assert_eq!(
            vertex_tint(commands::DrawTint::Vertices, color),
            [168.0 / 255.0, 0.0, 1.0, 128.0 / 255.0]
        );
        // 0.7 * 255 is 178.5 in single precision: rounded up.
        assert_eq!(
            vertex_tint(commands::DrawTint::Vertices, [0.7, f32::NAN, 0.0, 1.0]),
            [179.0 / 255.0, 0.0, 0.0, 1.0]
        );
        assert_eq!(vertex_tint(commands::DrawTint::None, color), color);
        assert_eq!(vertex_tint(commands::DrawTint::Constant, color), [1.0; 4]);
    }

    #[test]
    fn raw_copies_keep_borrowed_storage_boundaries() {
        use wgpu::TextureFormat as F;
        assert!(raw_copy_compatible(F::Bgra8Unorm, F::Bgra8Unorm, true));
        assert!(raw_copy_compatible(
            F::Bgra8UnormSrgb,
            F::Bgra8UnormSrgb,
            true
        ));
        assert!(raw_copy_compatible(F::Rgb9e5Ufloat, F::Rgb9e5Ufloat, true));
        assert!(!raw_copy_compatible(F::Bgra8Unorm, F::Rgba8Unorm, true));
        assert!(!raw_copy_compatible(F::Rgba8Unorm, F::Bgra8Unorm, true));
        assert!(!raw_copy_compatible(F::Bgra8Unorm, F::Bgra8UnormSrgb, true));
        assert!(!raw_copy_compatible(F::Bgra8UnormSrgb, F::Bgra8Unorm, true));
        assert!(!raw_copy_compatible(F::Rgb9e5Ufloat, F::Rgba32Float, true));
        assert!(raw_copy_compatible(F::Rgba8Unorm, F::Rgba8UnormSrgb, true));
        assert!(raw_copy_compatible(F::Rg16Unorm, F::Rg16Unorm, true));
        assert!(raw_copy_compatible(F::Bgra8Unorm, F::Bgra8UnormSrgb, false));
        assert!(raw_copy_compatible(F::Bgra8UnormSrgb, F::Bgra8Unorm, false));
    }

    /// A read of a screen no pass has started is transparent black over the part of the rect
    /// inside the screen, four bytes or floats per pixel.
    #[test]
    fn unstarted_screen_reads_transparent_black_within_the_screen() {
        let read = UnityRenderer::unstarted_screen((64, 32), [0, 0, 64, 32], false);
        assert_eq!(read.len(), 64 * 32 * 4);
        assert!(read.iter().all(|&b| b == 0));
        assert_eq!(
            UnityRenderer::unstarted_screen((64, 32), [60, 30, 10, 10], true).len(),
            4 * 2 * 16
        );
        assert!(UnityRenderer::unstarted_screen((64, 32), [70, 0, 4, 4], false).is_empty());
    }

    /// Copies between R8 storages repack their texels; others (RG8 with RGBA8) do not. The
    /// screen's blue-first storage and RGBA8 swap channels only where one end is that screen.
    #[test]
    fn channel_copies_join_r8_and_rgba8_storages() {
        use wgpu::TextureFormat as F;
        for screen in [false, true] {
            assert_eq!(
                channel_copy_kind(F::Rgba8Unorm, F::R8Unorm, screen),
                Some(CopyKind::ToR8)
            );
            assert_eq!(
                channel_copy_kind(F::R8Unorm, F::Rgba8Unorm, screen),
                Some(CopyKind::ToRgba8)
            );
            assert_eq!(
                channel_copy_kind(F::Rgba8UnormSrgb, F::R8Unorm, screen),
                None
            );
            assert_eq!(
                channel_copy_kind(F::R8Unorm, F::Rgba8UnormSrgb, screen),
                None
            );
            assert_eq!(channel_copy_kind(F::Rg8Unorm, F::Rgba8Unorm, screen), None);
            assert_eq!(channel_copy_kind(F::Rgba8Unorm, F::Rg8Unorm, screen), None);
            assert_eq!(channel_copy_kind(F::R8Unorm, F::Rg8Unorm, screen), None);
            assert_eq!(channel_copy_kind(F::Rgba16Float, F::R8Unorm, screen), None);
            assert_eq!(
                channel_copy_kind(F::Bgra8Unorm, F::R8Unorm, screen),
                screen.then_some(CopyKind::ToR8)
            );
            assert_eq!(
                channel_copy_kind(F::Bgra8UnormSrgb, F::Rgba8Unorm, screen),
                None
            );
        }
        assert_eq!(
            channel_copy_kind(F::Bgra8Unorm, F::Rgba8Unorm, true),
            Some(CopyKind::ToRgba8)
        );
        assert_eq!(
            channel_copy_kind(F::Rgba8Unorm, F::Bgra8Unorm, true),
            Some(CopyKind::ToBgra8)
        );
        assert_eq!(channel_copy_kind(F::Bgra8Unorm, F::Rgba8Unorm, false), None);
        assert_eq!(channel_copy_kind(F::Rgba8Unorm, F::Bgra8Unorm, false), None);
    }

    #[test]
    fn alpha_channel_copies_extract_alpha_into_r8_or_fallback_rgba8() {
        use wgpu::TextureFormat as F;
        assert_eq!(
            alpha_channel_copy_kind(F::Rgba8Unorm, F::R8Unorm),
            Some(CopyKind::AlphaToR8)
        );
        assert_eq!(
            alpha_channel_copy_kind(F::Rgba8UnormSrgb, F::R8Unorm),
            Some(CopyKind::AlphaToR8)
        );
        assert_eq!(
            alpha_channel_copy_kind(F::Rgba8Unorm, F::Rgba8Unorm),
            Some(CopyKind::AlphaToRgba8)
        );
        assert_eq!(alpha_channel_copy_kind(F::R8Unorm, F::R8Unorm), None);
        assert_eq!(alpha_channel_copy_kind(F::Rgba8Unorm, F::Rg8Unorm), None);
    }

    #[test]
    fn packed_copies_preserve_same_format_and_reinterpret_cross_packed_bits() {
        use wgpu::MetalPackedFormat as P;
        use wgpu::TextureFormat as F;
        // Matching declared format between expanded Texture2D and native Metal packed target.
        assert_eq!(
            packed_copy_plan(
                true,
                owned::PACKED_565,
                P::None,
                F::Rgba8Unorm,
                owned::PACKED_565,
                P::B5g6r5Unorm,
                F::Rg8Unorm,
            ),
            Some(PackedCopyPlan::Storage(CopyKind::ToMetalB5g6r5))
        );
        assert_eq!(
            packed_copy_plan(
                true,
                owned::PACKED_565,
                P::B5g6r5Unorm,
                F::Rg8Unorm,
                owned::PACKED_565,
                P::None,
                F::Rgba8Unorm,
            ),
            Some(PackedCopyPlan::Storage(CopyKind::ToRgba8))
        );
        assert_eq!(
            packed_copy_plan(
                true,
                owned::PACKED_4444,
                P::None,
                F::Rgba8Unorm,
                owned::PACKED_4444,
                P::Abgr4Unorm,
                F::Rg8Unorm,
            ),
            Some(PackedCopyPlan::Storage(CopyKind::ToMetalAbgr4))
        );
        assert_eq!(
            packed_copy_plan(
                true,
                owned::PACKED_5551,
                P::None,
                F::Rgba8Unorm,
                owned::PACKED_5551,
                P::A1bgr5Unorm,
                F::Rg8Unorm,
            ),
            Some(PackedCopyPlan::Storage(CopyKind::ToMetalA1bgr5))
        );
        // Differing 16-bit packed formats on Metal copy raw 16-bit packed words without color
        // conversion (e.g. RGBA4444 -> RGB565, ARGB4444 RT -> RGB565 RT, Texture2D -> Texture2D).
        assert_eq!(
            packed_copy_plan(
                true,
                owned::PACKED_4444,
                P::None,
                F::Rgba8Unorm,
                owned::PACKED_565,
                P::B5g6r5Unorm,
                F::Rg8Unorm,
            ),
            Some(PackedCopyPlan::Bits {
                source: owned::PACKED_4444,
                destination: owned::PACKED_565,
                destination_format: F::Rg8Unorm,
                destination_packed: P::B5g6r5Unorm,
            })
        );
        assert_eq!(
            packed_copy_plan(
                true,
                owned::PACKED_4444,
                P::Abgr4Unorm,
                F::Rg8Unorm,
                owned::PACKED_565,
                P::B5g6r5Unorm,
                F::Rg8Unorm,
            ),
            Some(PackedCopyPlan::Bits {
                source: owned::PACKED_4444,
                destination: owned::PACKED_565,
                destination_format: F::Rg8Unorm,
                destination_packed: P::B5g6r5Unorm,
            })
        );
        assert_eq!(
            packed_copy_plan(
                true,
                owned::PACKED_565,
                P::B5g6r5Unorm,
                F::Rg8Unorm,
                owned::PACKED_4444,
                P::None,
                F::Rgba8Unorm,
            ),
            Some(PackedCopyPlan::Bits {
                source: owned::PACKED_565,
                destination: owned::PACKED_4444,
                destination_format: F::Rgba8Unorm,
                destination_packed: P::None,
            })
        );
        // Non-packed 8-bit formats (RGBA32 -> RGB565, RGB565 -> RGBA32) are not silently
        // color-converted.
        assert_eq!(
            packed_copy_plan(
                true,
                0,
                P::None,
                F::Rgba8Unorm,
                owned::PACKED_565,
                P::B5g6r5Unorm,
                F::Rg8Unorm,
            ),
            None
        );
        assert_eq!(
            packed_copy_plan(
                true,
                owned::PACKED_565,
                P::B5g6r5Unorm,
                F::Rg8Unorm,
                0,
                P::None,
                F::Rgba8Unorm,
            ),
            None
        );
        // Non-Metal devices do not run Metal raw-word packed reinterpretation.
        assert_eq!(
            packed_copy_plan(
                false,
                owned::PACKED_4444,
                P::None,
                F::Rgba8Unorm,
                owned::PACKED_565,
                P::None,
                F::Rgba8Unorm,
            ),
            None
        );

        // Every cross-packed pair generates valid WGSL with all placeholders substituted.
        for src in [owned::PACKED_565, owned::PACKED_5551, owned::PACKED_4444] {
            for dst in [owned::PACKED_565, owned::PACKED_5551, owned::PACKED_4444] {
                if src == dst {
                    continue;
                }
                let wgsl = UnityRenderer::packed_bits_shader_source(src, dst);
                assert!(
                    !wgsl.contains("PACK_EXPR"),
                    "unsubstituted placeholder in {wgsl}"
                );
                assert!(wgsl.contains("let word: u32 = "));
                assert!(wgsl.contains("return vec4<f32>("));
            }
        }
    }

    /// A copy between a B8G8R8A8 texture and a red-first one, where the device stores the first
    /// blue first (Metal), trades red and blue between RGBA8 storages, sRGB or not
    /// (tests/projects/cmdbuffers metal.jsonl `metal.copy.*`, `tarray.slices`); other storages
    /// keep their own rule.
    #[test]
    fn blue_first_copies_trade_red_and_blue_between_rgba8_storages() {
        use wgpu::TextureFormat as F;
        for (a, b) in [
            (F::Rgba8Unorm, F::Rgba8Unorm),
            (F::Rgba8UnormSrgb, F::Rgba8Unorm),
            (F::Rgba8Unorm, F::Rgba8UnormSrgb),
        ] {
            assert_eq!(swapped_copy_kind(a, b), Some(CopyKind::SwapRedBlue));
        }
        assert_eq!(swapped_copy_kind(F::Rgba8Unorm, F::R8Unorm), None);
        assert_eq!(swapped_copy_kind(F::Rgba16Float, F::Rgba8Unorm), None);
        assert_eq!(swapped_copy_kind(F::Bgra8Unorm, F::Rgba8Unorm), None);
    }

    /// Where `SV_VertexID` reads the index without the base vertex (Metal, tests/projects/
    /// cmdbuffers metal.jsonl `metal.vertexid.*`): a program without vertex inputs drops the
    /// base vertex; one with them binds its buffers from it, the same vertices; a negative base
    /// vertex or one past the buffers stays.
    #[test]
    fn direct_draws_bind_from_the_base_vertex_where_ids_leave_it_out() {
        assert_eq!(first_vertex_binding(0, true, 90), (0, 0));
        assert_eq!(first_vertex_binding(9, false, 90), (0, 0));
        assert_eq!(first_vertex_binding(-2, false, 90), (0, 0));
        assert_eq!(first_vertex_binding(9, true, 90), (0, 9));
        assert_eq!(first_vertex_binding(89, true, 90), (0, 89));
        assert_eq!(first_vertex_binding(90, true, 90), (90, 0));
        assert_eq!(first_vertex_binding(-2, true, 90), (-2, 0));
    }

    /// A grab of the blue-first screen, an RGBA8 target, and each native 16-bit packed target of
    /// the same size do not share a texture (copies between differing storages are invalid);
    /// alternating between them keeps each. A multisampled target's fetch copy has its own as well.
    #[test]
    fn grabs_keep_their_source_storage() {
        use wgpu::MetalPackedFormat as P;
        use wgpu::TextureFormat as F;
        let mut slots = GrabSlots::default();
        assert!(!slots.contains(handle::PLAIN_MAX));
        let rgba = slots.handle("_GrabTexture", F::Rgba8Unorm, P::None, 1);
        let bgra = slots.handle("_GrabTexture", F::Bgra8Unorm, P::None, 1);
        let samples = slots.handle("_GrabTexture", F::Rgba8Unorm, P::None, 4);
        let p565 = slots.handle("_GrabTexture", F::Rg8Unorm, P::B5g6r5Unorm, 1);
        let p5551 = slots.handle("_GrabTexture", F::Rg8Unorm, P::A1bgr5Unorm, 1);
        let p4444 = slots.handle("_GrabTexture", F::Rg8Unorm, P::Abgr4Unorm, 1);
        let p565_ms = slots.handle("_GrabTexture", F::Rg8Unorm, P::B5g6r5Unorm, 4);
        let p5551_ms = slots.handle("_GrabTexture", F::Rg8Unorm, P::A1bgr5Unorm, 4);
        let p4444_ms = slots.handle("_GrabTexture", F::Rg8Unorm, P::Abgr4Unorm, 4);
        let all = [
            rgba, bgra, samples, p565, p5551, p4444, p565_ms, p5551_ms, p4444_ms,
        ];
        assert_eq!(
            all.iter()
                .copied()
                .collect::<std::collections::HashSet<_>>()
                .len(),
            all.len()
        );
        for _ in 0..3 {
            assert_eq!(
                slots.handle("_GrabTexture", F::Rgba8UnormSrgb, P::None, 1),
                rgba
            );
            assert_eq!(
                slots.handle("_GrabTexture", F::Bgra8UnormSrgb, P::None, 1),
                bgra
            );
            assert_eq!(
                slots.handle("_GrabTexture", F::Rgba8UnormSrgb, P::None, 4),
                samples
            );
            assert_eq!(
                slots.handle("_GrabTexture", F::Rg8Unorm, P::B5g6r5Unorm, 1),
                p565
            );
            assert_eq!(
                slots.handle("_GrabTexture", F::Rg8Unorm, P::A1bgr5Unorm, 1),
                p5551
            );
            assert_eq!(
                slots.handle("_GrabTexture", F::Rg8Unorm, P::Abgr4Unorm, 1),
                p4444
            );
            assert_eq!(
                slots.handle("_GrabTexture", F::Rg8Unorm, P::B5g6r5Unorm, 4),
                p565_ms
            );
        }
        // Other storages share the red-first slot (`grab` remakes its texture: `same_storage`).
        assert_eq!(
            slots.handle("_GrabTexture", F::Rgba16Float, P::None, 1),
            rgba
        );
        assert_eq!(
            slots.handle("_GrabTexture", F::Rgba16Float, P::None, 2),
            samples
        );
        let named = slots.handle("_Named", F::Rgba8Unorm, P::None, 1);
        assert!(!all.contains(&named));
        assert!(
            slots.contains(rgba)
                && slots.contains(bgra)
                && slots.contains(p4444)
                && slots.contains(named)
        );
        assert!(!slots.contains(named - 1) && !slots.contains(0));
        assert!(same_storage(F::Bgra8Unorm, F::Bgra8UnormSrgb));
        assert!(same_storage(F::Rgba8UnormSrgb, F::Rgba8Unorm));
        assert!(!same_storage(F::Bgra8Unorm, F::Rgba8Unorm));
        assert!(!same_storage(F::Rgba8Unorm, F::Bgra8UnormSrgb));
        assert!(!same_storage(F::Rgba16Float, F::Rgba8Unorm));
    }

    #[test]
    fn forced_anisotropy_spares_level_zero() {
        // Forced on with the default limits (9..16): 1..9 become 9, above 9 stay, 0 opts out.
        let forced = [2, 9, 16];
        assert_eq!(effective_aniso(forced, 0), 1);
        assert_eq!(effective_aniso(forced, 1), 9);
        assert_eq!(effective_aniso(forced, 12), 12);
        assert_eq!(effective_aniso([2, 9, 10], 16), 10);
        // Per texture: as set, up to the maximum; off: none.
        assert_eq!(effective_aniso([1, 9, 16], 4), 4);
        assert_eq!(effective_aniso([1, 9, 2], 4), 2);
        assert_eq!(effective_aniso([0, 9, 16], 16), 1);
    }

    fn stand_in(extra: bool) -> DrawInputs {
        DrawInputs {
            vertex_inputs: true,
            indirect: false,
            vertex_bytes: INDEXED_VERTICES * size_of::<resources::Vertex>() as u64,
            extra_bytes: extra
                .then(|| INDEXED_VERTICES * size_of::<resources::ExtraVertex>() as u64),
        }
    }

    /// A direct list draw of the 65536-vertex stand-in reads a buffer's 16-bit indices: every
    /// index value has its vertex, in both vertex buffers.
    #[test]
    fn the_stand_in_covers_every_16_bit_index() {
        let index = Some((12, true));
        assert_eq!(INDEXED_VERTICES, u64::from(u16::MAX) + 1);
        assert_eq!(
            external_index_refusal(index, (2, 0, 6), 0, &[stand_in(false)]),
            None
        );
        assert_eq!(
            external_index_refusal(index, (2, 3, 3), 0, &[stand_in(true)]),
            None
        );
        assert_eq!(
            external_index_refusal(index, (2, 0, 6), 0, &[stand_in(false), stand_in(true)]),
            None
        );
    }

    /// Anything else is refused: a vertex short in either buffer, an indirect draw, a missing
    /// buffer or one without index usage, a range past its end.
    #[test]
    fn uncovered_or_unsafe_index_draws_are_refused() {
        let index = Some((12, true));
        let mut short = stand_in(false);
        short.vertex_bytes -= size_of::<resources::Vertex>() as u64;
        let mut short_extra = stand_in(true);
        short_extra.extra_bytes = short_extra
            .extra_bytes
            .map(|e| e - size_of::<resources::ExtraVertex>() as u64);
        let mut indirect = stand_in(false);
        indirect.indirect = true;
        for draws in [
            vec![short],
            vec![short_extra],
            vec![stand_in(false), indirect],
        ] {
            assert!(external_index_refusal(index, (2, 0, 6), 0, &draws).is_some());
        }
        let covered = [stand_in(false)];
        assert!(external_index_refusal(None, (2, 0, 6), 0, &covered).is_some());
        assert!(external_index_refusal(Some((12, false)), (2, 0, 6), 0, &covered).is_some());
        assert!(external_index_refusal(index, (2, 4, 3), 0, &covered).is_some());
        assert!(external_index_refusal(index, (2, 0, 7), 0, &covered).is_some());
        // A base vertex can move a 16-bit index past the stand-in's vertices.
        assert!(external_index_refusal(index, (2, 0, 6), 1, &covered).is_some());
    }

    /// A strip's pipeline names the index format of what it reads: a buffer's 16-bit indices, or
    /// 32-bit ones (a mesh's, or a buffer's); lists name none.
    #[test]
    fn strip_pipelines_name_the_index_format_they_read() {
        use resources::Topology;
        assert_eq!(
            strip_index(Topology::LineStrip, true),
            Some(wgpu::IndexFormat::Uint16)
        );
        assert_eq!(
            strip_index(Topology::LineStrip, false),
            Some(wgpu::IndexFormat::Uint32)
        );
        for list in [Topology::Triangles, Topology::Lines, Topology::Points] {
            assert_eq!(strip_index(list, true), None);
            assert_eq!(strip_index(list, false), None);
        }
    }

    /// A draw whose program reads no vertex inputs binds no vertex buffer: it reads 32-bit
    /// indices, indirect counts and base vertices whatever its stand-in holds. 32-bit indices
    /// still need the buffer to hold them, and a program reading inputs refuses them.
    #[test]
    fn draws_without_vertex_inputs_read_any_indices() {
        let index = Some((24, true));
        let mut procedural = stand_in(false);
        procedural.vertex_inputs = false;
        procedural.vertex_bytes = 4;
        let mut indirect = DrawInputs { ..procedural };
        indirect.indirect = true;
        for draws in [vec![procedural], vec![indirect]] {
            for size in [2, 4] {
                for base_vertex in [0, 4, -2] {
                    assert_eq!(
                        external_index_refusal(index, (size, 0, 6), base_vertex, &draws),
                        None
                    );
                }
            }
        }
        let mut procedural = stand_in(false);
        procedural.vertex_inputs = false;
        assert!(external_index_refusal(index, (4, 1, 6), 0, &[procedural]).is_some());
        assert!(external_index_refusal(index, (4, 0, 6), 0, &[stand_in(false)]).is_some());
    }

    #[test]
    fn texture_and_buffer_group_lookups_match_owned_keys_and_disambiguate_defaults() {
        let mut tex_map: hashbrown::HashMap<TextureGroupKey, u32> = Default::default();
        let slots_white = vec![
            TextureSlotKey {
                raw: 42,
                generation: 7,
                default_tag: default_texture_tag("white"),
            },
            TextureSlotKey {
                raw: 0,
                generation: 0,
                default_tag: default_texture_tag("white"),
            },
        ];
        let slots_bump = vec![
            TextureSlotKey {
                raw: 42,
                generation: 7,
                default_tag: default_texture_tag("white"),
            },
            TextureSlotKey {
                raw: 0,
                generation: 0,
                default_tag: default_texture_tag("bump"),
            },
        ];
        tex_map.insert(
            TextureGroupKey {
                program: 3,
                space: 1,
                slots: slots_white.clone(),
            },
            100,
        );
        tex_map.insert(
            TextureGroupKey {
                program: 3,
                space: 1,
                slots: slots_bump.clone(),
            },
            200,
        );
        assert_eq!(
            tex_map.get(&TextureGroupLookup {
                program: 3,
                space: 1,
                slots: &slots_white,
            }),
            Some(&100)
        );
        assert_eq!(
            tex_map.get(&TextureGroupLookup {
                program: 3,
                space: 1,
                slots: &slots_bump,
            }),
            Some(&200)
        );
        assert_eq!(
            tex_map.get(&TextureGroupLookup {
                program: 3,
                space: 0,
                slots: &slots_white,
            }),
            None
        );
        // Different generation invalidates lookup even for the same raw handle.
        let mut stale = slots_white.clone();
        stale[0].generation = 8;
        assert_eq!(
            tex_map.get(&TextureGroupLookup {
                program: 3,
                space: 1,
                slots: &stale,
            }),
            None
        );

        let mut buf_map: hashbrown::HashMap<BufferGroupKey, u32> = Default::default();
        let buf_slots = vec![
            BufferSlotKey {
                handle: 11,
                counter: false,
                texture: false,
            },
            BufferSlotKey {
                handle: 11,
                counter: true,
                texture: false,
            },
        ];
        buf_map.insert(
            BufferGroupKey {
                program: 9,
                slots: buf_slots.clone(),
            },
            300,
        );
        assert_eq!(
            buf_map.get(&BufferGroupLookup {
                program: 9,
                slots: &buf_slots,
            }),
            Some(&300)
        );
        let mut non_counter = buf_slots.clone();
        non_counter[1].counter = false;
        assert_eq!(
            buf_map.get(&BufferGroupLookup {
                program: 9,
                slots: &non_counter,
            }),
            None
        );

        // Every built-in default texture name maps to a distinct non-zero tag (gray/grey share).
        let distinct = [
            "white",
            "black",
            "unbound-unassigned",
            "gray",
            "linearGray",
            "bump",
            "red",
            "unity_NHxRoughness",
        ];
        let mut tags = std::collections::HashSet::new();
        for name in distinct {
            let tag = default_texture_tag(name);
            assert_ne!(tag, 0);
            assert!(tags.insert(tag), "duplicate tag for {name}");
        }
        assert_eq!(default_texture_tag("gray"), default_texture_tag("grey"));
    }

    #[test]
    fn global_tex_slot_tracks_additions_and_in_place_updates() {
        let slot = GlobalTexSlot::default();
        let cam_depth = PropName::intern("_CameraDepthTexture");
        let mut globals: Vec<(PropName, owned::PropertyValue)> = Vec::new();
        let mut index = owned::NameIndex::default();
        index.refresh(&globals);
        assert_eq!(slot.find_handle(&globals, &index, cam_depth), 0);

        globals.push((
            "_Other".into(),
            owned::PropertyValue::Texture {
                handle: 11,
                st: [1.0, 1.0, 0.0, 0.0],
            },
        ));
        index.refresh(&globals);
        assert_eq!(slot.find_handle(&globals, &index, cam_depth), 0);

        globals.push((
            cam_depth,
            owned::PropertyValue::Texture {
                handle: 42,
                st: [1.0, 1.0, 0.0, 0.0],
            },
        ));
        index.refresh(&globals);
        assert_eq!(slot.find_handle(&globals, &index, cam_depth), 42);

        // In-place update is observed immediately via the cached position.
        globals[1].1 = owned::PropertyValue::Texture {
            handle: 99,
            st: [1.0, 1.0, 0.0, 0.0],
        };
        assert_eq!(slot.find_handle(&globals, &index, cam_depth), 99);

        // Overwriting with a non-texture returns 0.
        globals[1].1 = owned::PropertyValue::Float(1.0);
        assert_eq!(slot.find_handle(&globals, &index, cam_depth), 0);
    }

    #[test]
    fn a_draw_property_of_a_texture_name_hides_the_material_texture_whatever_its_type() {
        let detail = PropName::intern("_DetailTex");
        let other = PropName::intern("_OtherTex");
        let texture = |handle| owned::PropertyValue::Texture {
            handle,
            st: [1.0, 1.0, 0.0, 0.0],
        };
        let material = owned::Material {
            properties: vec![("_DetailTex".into(), texture(5))],
            ..Default::default()
        };
        assert_eq!(layered_texture(&[], &material, detail), 5);
        let float = [(detail, owned::PropertyValue::Float(1.0))];
        assert_eq!(layered_texture(&float, &material, detail), 0);
        let last = [(detail, texture(7)), (detail, texture(9))];
        assert_eq!(layered_texture(&last, &material, detail), 9);
        assert_eq!(layered_texture(&float, &material, other), 0);
    }

    #[test]
    fn scan_draw_properties_summarizes_last_wins_main_tex_and_flags() {
        let empty = scan_draw_properties(&[]);
        assert_eq!(empty.main_tex_override, None);
        assert!(!empty.has_texture_override);
        assert!(!empty.has_buffer_override);
        assert!(!empty.has_mesh_batch_limits);
        assert_eq!(empty.mesh_batch_limits, None);

        let props: Vec<(PropName, owned::PropertyValue)> = vec![
            (
                "_MainTex".into(),
                owned::PropertyValue::Texture {
                    handle: 10,
                    st: [1.0, 1.0, 0.0, 0.0],
                },
            ),
            (
                "_MainTex".into(),
                owned::PropertyValue::Texture {
                    handle: 20,
                    st: [1.0, 1.0, 0.0, 0.0],
                },
            ),
            (
                "unity_DOTSInstanceData".into(),
                owned::PropertyValue::Buffer(7),
            ),
            (
                "<MeshInstanceBatchLimits>".into(),
                owned::PropertyValue::Vector([511.0, 1023.0, 16384.0, 0.0]),
            ),
        ];
        let s = scan_draw_properties(&props);
        assert_eq!(s.main_tex_override, Some(20));
        assert!(s.has_texture_override);
        assert!(s.has_buffer_override);
        assert!(!s.has_other_buffer_override);
        assert_eq!(s.dots_data_buffer, 7);
        assert_eq!(s.dots_indirect_vis_buffer, 0);
        assert!(s.has_mesh_batch_limits);
        assert_eq!(s.mesh_batch_limits, Some([511.0, 1023.0, 16384.0, 0.0]));

        // DOTS indirect visibility buffer is recognized alongside `unity_DOTSInstanceData`, while
        // any non-DOTS buffer override or non-buffer shadowing sets `has_other_buffer_override`.
        let dots_both: Vec<(PropName, owned::PropertyValue)> = vec![
            (
                "unity_DOTSInstanceData".into(),
                owned::PropertyValue::Buffer(7),
            ),
            (
                crate::dots::INDIRECT_VISIBILITY_BUFFER.into(),
                owned::PropertyValue::Buffer(9),
            ),
        ];
        let sd = scan_draw_properties(&dots_both);
        assert!(sd.has_buffer_override);
        assert!(!sd.has_other_buffer_override);
        assert_eq!(sd.dots_data_buffer, 7);
        assert_eq!(sd.dots_indirect_vis_buffer, 9);

        let extra_buf: Vec<(PropName, owned::PropertyValue)> = vec![
            (
                "unity_DOTSInstanceData".into(),
                owned::PropertyValue::Buffer(7),
            ),
            ("_CustomBuf".into(), owned::PropertyValue::Buffer(11)),
        ];
        assert!(scan_draw_properties(&extra_buf).has_other_buffer_override);

        let shadowed_dots: Vec<(PropName, owned::PropertyValue)> = vec![
            (
                "unity_DOTSInstanceData".into(),
                owned::PropertyValue::Buffer(7),
            ),
            (
                "unity_DOTSInstanceData".into(),
                owned::PropertyValue::Float(1.0),
            ),
        ];
        let ss = scan_draw_properties(&shadowed_dots);
        assert!(ss.has_other_buffer_override);
        assert_eq!(ss.dots_data_buffer, 0);

        // Trailing non-texture `_MainTex` masks an earlier texture override.
        let masked: Vec<(PropName, owned::PropertyValue)> = vec![
            (
                "_MainTex".into(),
                owned::PropertyValue::Texture {
                    handle: 10,
                    st: [1.0, 1.0, 0.0, 0.0],
                },
            ),
            ("_MainTex".into(), owned::PropertyValue::Float(1.0)),
        ];
        let sm = scan_draw_properties(&masked);
        assert_eq!(sm.main_tex_override, Some(0));
        assert!(sm.has_texture_override);
    }

    #[test]
    fn effective_direct_instances_keeps_zero_marker_unmultiplied() {
        for mult in [1u32, 2, 3, 5] {
            assert_eq!(effective_direct_instances(0, mult), 1);
            assert_eq!(effective_direct_instances(1, mult), mult);
            assert_eq!(effective_direct_instances(2, mult), 2 * mult);
        }
    }

    #[test]
    fn depth_texture_usage_enables_copies_for_single_sample_only() {
        let single = resources::depth_texture_usage(1);
        assert!(single.contains(wgpu::TextureUsages::COPY_SRC));
        assert!(single.contains(wgpu::TextureUsages::COPY_DST));
        assert!(single.contains(wgpu::TextureUsages::RENDER_ATTACHMENT));
        assert!(single.contains(wgpu::TextureUsages::TEXTURE_BINDING));

        let msaa = resources::depth_texture_usage(4);
        assert!(!msaa.contains(wgpu::TextureUsages::COPY_SRC));
        assert!(!msaa.contains(wgpu::TextureUsages::COPY_DST));
        assert!(msaa.contains(wgpu::TextureUsages::RENDER_ATTACHMENT));
    }

    fn test_renderer() -> Option<(UnityRenderer, std::sync::MutexGuard<'static, ()>)> {
        let guard = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::PRIMARY,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let adapter =
            crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::HighPerformance,
                ..Default::default()
            }))
            .ok()?;
        let (device, queue) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
                .ok()?;
        let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[]));
        let compiled = compiled::CompiledPrograms::new(None);
        let presented = Arc::new(Mutex::new(None));
        let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
        Some((
            UnityRenderer::new(
                adapter,
                device,
                queue,
                resolver,
                compiled,
                presented,
                conventions,
                true,
                None,
            ),
            guard,
        ))
    }

    #[test]
    fn batched_mid_frame_executes_and_buffer_writes_submit_once_per_frame() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let initial_submits = renderer.submit_count();

        // Interleave multiple execute() batches, CPU material/sampler updates, buffer creates,
        // repeated WAR/WAW BufferData writes, CopyBuffer, and ReleaseBuffer within one frame.
        let mut b1 = CommandBatch::new();
        b1.push(Command::BeginFrame {
            screen_width: 32,
            screen_height: 32,
            color_space: 1,
            fixed_game_view: false,
        });
        b1.push(Command::CreateBuffer {
            handle: 1,
            size: 16,
            usage: 0,
        });
        b1.push(Command::CreateBuffer {
            handle: 2,
            size: 16,
            usage: 0,
        });
        b1.push(Command::CreateBuffer {
            handle: 3,
            size: 16,
            usage: 0,
        });
        let data1 = b1.push_bytes(&[1, 2, 3, 4, 5, 6, 7, 8]);
        b1.push(Command::BufferData {
            handle: 1,
            offset: 0,
            data: data1,
        });
        b1.push(Command::CopyBuffer {
            source: 1,
            source_offset: 0,
            destination: 2,
            destination_offset: 0,
            size: 8,
        });
        renderer.execute(b1);
        // Mid-frame material and sampler mutations must not trigger a GPU submission.
        renderer.apply(Upload::UpdateMaterial(10, owned::Material::default()));
        renderer.apply(Upload::TextureSampler(99, [1, 0, 0, 0, 1]));
        assert_eq!(
            renderer.submit_count(),
            initial_submits,
            "mid-frame batches and CPU-only uploads should stay deferred until EndFrame"
        );

        // Overwrite buffer 1 AFTER CopyBuffer(1 -> 2), then copy updated buffer 1 into buffer 3.
        let mut b2 = CommandBatch::new();
        let data2 = b2.push_bytes(&[10, 20, 30, 40, 50, 60, 70, 80]);
        b2.push(Command::BufferData {
            handle: 1,
            offset: 0,
            data: data2,
        });
        b2.push(Command::CopyBuffer {
            source: 1,
            source_offset: 0,
            destination: 3,
            destination_offset: 0,
            size: 8,
        });
        b2.push(Command::ReleaseBuffer(1));
        b2.push(Command::EndFrame);
        renderer.execute(b2);

        assert_eq!(
            renderer.submit_count(),
            initial_submits + 1,
            "entire frame with interleaved executes and WAR/WAW BufferData must submit once"
        );

        // Verify strict GPU command ordering: buffer 2 got first write, buffer 3 got second write.
        assert_eq!(
            renderer.read_buffer(2, 0, 8).as_deref(),
            Some(&[1u8, 2, 3, 4, 5, 6, 7, 8][..])
        );
        assert_eq!(
            renderer.read_buffer(3, 0, 8).as_deref(),
            Some(&[10u8, 20, 30, 40, 50, 60, 70, 80][..])
        );
    }

    #[test]
    fn read_buffer_and_signal_fence_flush_deferred_work_automatically() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };

        // Direct non-hazard buffer write with no EndFrame requires zero extra submissions and
        // is visible to synchronous read_buffer.
        let before_write = renderer.submit_count();
        let mut b1 = CommandBatch::new();
        b1.push(Command::CreateBuffer {
            handle: 11,
            size: 16,
            usage: 0,
        });
        b1.push(Command::CreateBuffer {
            handle: 12,
            size: 16,
            usage: 0,
        });
        let data1 = b1.push_bytes(&[0xAA, 0xBB, 0xCC, 0xDD]);
        b1.push(Command::BufferData {
            handle: 11,
            offset: 0,
            data: data1,
        });
        renderer.execute(b1);
        assert_eq!(
            renderer.submit_count(),
            before_write,
            "non-hazard BufferData must go straight through queue.write_buffer without submitting"
        );
        assert_eq!(
            renderer.read_buffer(11, 0, 4).as_deref(),
            Some(&[0xAAu8, 0xBB, 0xCC, 0xDD][..])
        );

        // SignalFence must flush queued ops and in-batch StageCopy hazards ahead of the fence.
        let before_fence = renderer.submit_count();
        let mut b2 = CommandBatch::new();
        b2.push(Command::CopyBuffer {
            source: 11,
            source_offset: 0,
            destination: 12,
            destination_offset: 0,
            size: 4,
        });
        let data2 = b2.push_bytes(&[9, 8, 7, 6]);
        b2.push(Command::BufferData {
            handle: 11,
            offset: 0,
            data: data2,
        });
        b2.push(Command::SignalFence(1));
        renderer.execute(b2);
        assert_eq!(
            renderer.submit_count(),
            before_fence + 1,
            "SignalFence must flush pending ops and in-batch StageCopy ahead of the fence marker"
        );
        assert_eq!(
            renderer.read_buffer(12, 0, 4).as_deref(),
            Some(&[0xAAu8, 0xBB, 0xCC, 0xDD][..]),
            "CopyBuffer must observe pre-hazard buffer contents"
        );
        assert_eq!(
            renderer.read_buffer(11, 0, 4).as_deref(),
            Some(&[9u8, 8, 7, 6][..]),
            "in-batch StageCopy hazard must apply after CopyBuffer"
        );
    }

    #[test]
    fn mesh_upload_hazard_flushes_only_when_referenced() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        use crate::protocol::{SubMeshPacket, Vector3};
        let quad = owned::Mesh {
            positions: vec![
                Vector3 {
                    x: 0.0,
                    y: 0.0,
                    z: 0.0,
                },
                Vector3 {
                    x: 1.0,
                    y: 0.0,
                    z: 0.0,
                },
                Vector3 {
                    x: 0.0,
                    y: 1.0,
                    z: 0.0,
                },
            ],
            normals: vec![],
            tangents: vec![],
            colors: vec![],
            uv: Default::default(),
            indices: vec![0, 1, 2],
            submeshes: vec![SubMeshPacket {
                index_start: 0,
                index_count: 3,
                base_vertex: 0,
                topology: 0,
            }],
        };
        renderer.apply(Upload::UploadMesh(1, quad.clone()));
        renderer.apply(Upload::UploadMesh(2, quad.clone()));
        renderer.apply(Upload::UpdateMaterial(1, owned::Material::default()));
        renderer.flush_deferred();

        let before = renderer.submit_count();
        renderer.execute(
            vec![
                Command::BeginFrame {
                    screen_width: 16,
                    screen_height: 16,
                    color_space: 1,
                    fixed_game_view: false,
                },
                Command::SetTarget {
                    color: 0,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Draw(commands::Draw {
                    mesh: 1,
                    submesh: 0,
                    material: 1,
                    pass: 0,
                    model: IDENTITY,
                    color: [1.0; 4],
                    main_texture: 0,
                    clip: None,
                    raw_winding: false,
                    flip_winding: false,
                    tint: commands::DrawTint::None,
                    properties: commands::ArenaRange::EMPTY,
                }),
            ]
            .into(),
        );
        assert_eq!(renderer.submit_count(), before);

        // Uploading unreferenced mesh 2 must NOT flush the deferred draw of mesh 1.
        renderer.apply(Upload::UploadMesh(2, quad.clone()));
        assert_eq!(renderer.submit_count(), before);

        // Uploading referenced mesh 1 MUST flush before overwriting its vertex/index buffers.
        renderer.apply(Upload::UploadMesh(1, quad));
        assert_eq!(renderer.submit_count(), before + 1);
    }

    #[test]
    fn release_texture_flushes_pending_mips_without_panicking() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let rt_mip = |defer_mips| owned::Texture {
            width: 8,
            height: 8,
            layers: 1,
            mip_count: 4,
            render_target: true,
            auto_generate_mips: true,
            defer_mips,
            samples: 1,
            ..Default::default()
        };
        renderer.apply(Upload::UploadTexture(10, rt_mip(false)));
        renderer.apply(Upload::UploadTexture(11, rt_mip(false)));

        // Draw/clear into mipmapped target 10, switch away to 11, then release 10 mid-frame.
        // ReleaseTexture must flush before tearing down `self.mipmaps` levels for target 10.
        let before = renderer.submit_count();
        renderer.execute(
            vec![
                Command::BeginFrame {
                    screen_width: 16,
                    screen_height: 16,
                    color_space: 1,
                    fixed_game_view: false,
                },
                Command::SetTarget {
                    color: 10,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Clear {
                    flags: commands::clear::COLOR,
                    color: [1.0, 0.0, 0.0, 1.0],
                    depth: 1.0,
                    stencil: 0,
                },
                Command::GenerateMips { texture: 10 },
                Command::SetTarget {
                    color: 11,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
            ]
            .into(),
        );
        assert_eq!(renderer.submit_count(), before);

        renderer.apply(Upload::ReleaseTexture(10));
        assert_eq!(
            renderer.submit_count(),
            before + 1,
            "ReleaseTexture must flush pending Op::Mips / auto_mips referencing handle 10"
        );
        renderer.execute(vec![Command::EndFrame].into());
    }

    #[test]
    fn cross_batch_deferred_mips_flushes_on_upload_or_release() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let rt_deferred = owned::Texture {
            width: 8,
            height: 8,
            layers: 1,
            mip_count: 4,
            render_target: true,
            auto_generate_mips: true,
            defer_mips: true,
            samples: 1,
            ..Default::default()
        };
        renderer.apply(Upload::UploadTexture(20, rt_deferred.clone()));
        renderer.apply(Upload::UploadTexture(21, rt_deferred.clone()));

        // Batch 1 renders into deferred-mip target 20 and flushes via SignalFence, clearing
        // `pending_texture_handles` while `pending_mips` still retains target 20's storage.
        renderer.execute(
            vec![
                Command::BeginFrame {
                    screen_width: 16,
                    screen_height: 16,
                    color_space: 1,
                    fixed_game_view: false,
                },
                Command::SetTarget {
                    color: 20,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Clear {
                    flags: commands::clear::COLOR,
                    color: [0.0, 1.0, 0.0, 1.0],
                    depth: 1.0,
                    stencil: 0,
                },
                Command::SignalFence(1),
            ]
            .into(),
        );

        // Batch 2 switches to 21 and clears it, draining 20's `Op::Mips` into `deferred_passes`.
        let before = renderer.submit_count();
        renderer.execute(
            vec![
                Command::SetTarget {
                    color: 21,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Clear {
                    flags: commands::clear::COLOR,
                    color: [0.0, 0.0, 1.0, 1.0],
                    depth: 1.0,
                    stencil: 0,
                },
            ]
            .into(),
        );
        assert_eq!(renderer.submit_count(), before);

        // Releasing 20 must see its storage in `pending_texture_storage` and flush first.
        renderer.apply(Upload::ReleaseTexture(20));
        assert_eq!(
            renderer.submit_count(),
            before + 1,
            "ReleaseTexture must flush cross-batch Op::Mips drained from pending_mips"
        );
        renderer.execute(vec![Command::EndFrame].into());
    }

    #[test]
    fn begin_frame_coalesces_deferred_offscreen_work_and_preserves_depth_copy() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let depth_rt = owned::Texture {
            width: 8,
            height: 8,
            layers: 1,
            mip_count: 1,
            format: 5,
            render_target: true,
            depth_bits: 24,
            samples: 1,
            ..Default::default()
        };
        renderer.apply(Upload::UploadTexture(30, depth_rt));
        assert!(renderer.fill_depth_copy(30));

        let before = renderer.submit_count();
        // Offscreen batch without EndFrame writes into depth-only target 30.
        renderer.execute(
            vec![
                Command::SetTarget {
                    color: 30,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Clear {
                    flags: commands::clear::DEPTH,
                    color: [0.0; 4],
                    depth: 0.5,
                    stencil: 0,
                },
            ]
            .into(),
        );
        assert_eq!(renderer.submit_count(), before);

        // Next frame's BeginFrame coalesces the prior offscreen batch and its depth copy into the
        // new frame's single CommandEncoder/submission instead of splitting the queue.
        renderer.execute(
            vec![Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 1,
                fixed_game_view: false,
            }]
            .into(),
        );
        assert_eq!(
            renderer.submit_count(),
            before,
            "BeginFrame must keep prior offscreen work deferred for the new frame's submission"
        );
        assert!(renderer.targets.depth_target.is_none());
        assert!(
            renderer
                .resources
                .textures
                .get(&30)
                .is_some_and(|t| t.depth_copy_dirty),
            "BeginFrame must preserve depth_copy_dirty across frames until a reader samples texture 30"
        );
        assert!(
            !renderer
                .batch
                .deferred_passes
                .iter()
                .any(|op| matches!(op, Op::DepthCopy(_))),
            "BeginFrame must not eagerly enqueue an unused DepthCopy when nothing has read texture 30"
        );

        renderer.execute(vec![Command::EndFrame].into());
        assert_eq!(
            renderer.submit_count(),
            before + 1,
            "EndFrame must submit the coalesced offscreen work and new frame in one submission"
        );

        // Control: when an unended prior frame already touched the screen, BeginFrame MUST flush
        // it so two screen frames are never merged into one submission.
        let before_screen_flush = renderer.submit_count();
        renderer.execute(
            vec![
                Command::BeginFrame {
                    screen_width: 16,
                    screen_height: 16,
                    color_space: 1,
                    fixed_game_view: false,
                },
                Command::SetTarget {
                    color: 0,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Clear {
                    flags: commands::clear::COLOR,
                    color: [1.0, 0.0, 0.0, 1.0],
                    depth: 1.0,
                    stencil: 0,
                },
            ]
            .into(),
        );
        assert_eq!(renderer.submit_count(), before_screen_flush);
        renderer.execute(
            vec![
                Command::BeginFrame {
                    screen_width: 16,
                    screen_height: 16,
                    color_space: 1,
                    fixed_game_view: false,
                },
                Command::EndFrame,
            ]
            .into(),
        );
        assert_eq!(
            renderer.submit_count(),
            before_screen_flush + 2,
            "an unended screen frame must still flush on the next BeginFrame"
        );
    }

    #[test]
    fn async_buffer_readback_preserves_order_wait_and_buffer_reuse() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let hub = renderer.readback_hub();
        let before = renderer.submit_count();
        let mut b1 = CommandBatch::new();
        b1.push(Command::CreateBuffer {
            handle: 101,
            size: 16,
            usage: 0,
        });
        let init_data: Vec<u8> = (1u8..=16).collect();
        let data1 = b1.push_bytes(&init_data);
        b1.push(Command::BufferData {
            handle: 101,
            offset: 0,
            data: data1,
        });
        renderer.execute(b1);

        // Enqueue readback 1 before overwriting and releasing buffer 101.
        let id1 = hub.allocate_queued();
        renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
            id: id1,
            handle: 101,
            offset: 4,
            size: 8,
        });
        assert_eq!(
            renderer.submit_count(),
            before,
            "async buffer readback must batch into deferred_passes without forcing a submit"
        );
        assert!(matches!(
            hub.try_take(id1),
            crate::protocol::AsyncReadbackPoll::Pending
        ));

        // Overwrite buffer 101 (must stage-copy AFTER readback 1), enqueue readback 2, then release.
        let mut b2 = CommandBatch::new();
        let overwrite_data: Vec<u8> = (100u8..=115).collect();
        let data2 = b2.push_bytes(&overwrite_data);
        b2.push(Command::BufferData {
            handle: 101,
            offset: 0,
            data: data2,
        });
        renderer.execute(b2);
        let id2 = hub.allocate_queued();
        renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
            id: id2,
            handle: 101,
            offset: 0,
            size: 4,
        });
        renderer.execute(vec![Command::ReleaseBuffer(101), Command::EndFrame].into());
        assert_eq!(
            renderer.submit_count(),
            before + 1,
            "both async readbacks and the intervening overwrite must submit in one frame encoder"
        );

        let data1 = hub.wait(id1, || renderer.flush_deferred());
        let data2 = hub.wait(id2, || renderer.flush_deferred());
        assert_eq!(data1.as_deref(), Some(&[5u8, 6, 7, 8, 9, 10, 11, 12][..]));
        assert_eq!(data2.as_deref(), Some(&[100u8, 101, 102, 103][..]));
        let pooled_after_first_wave = hub.pooled_count();
        assert!(
            pooled_after_first_wave >= 1,
            "completed async readback staging buffers must be recycled into the pool"
        );

        // Reuse a pooled staging buffer via non-blocking poll + try_take.
        let mut b3 = CommandBatch::new();
        b3.push(Command::CreateBuffer {
            handle: 102,
            size: 16,
            usage: 0,
        });
        let data3 = b3.push_bytes(&[0xDE, 0xAD, 0xBE, 0xEF]);
        b3.push(Command::BufferData {
            handle: 102,
            offset: 0,
            data: data3,
        });
        renderer.execute(b3);
        let id3 = hub.allocate_queued();
        renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
            id: id3,
            handle: 102,
            offset: 0,
            size: 4,
        });
        renderer.execute(vec![Command::EndFrame].into());
        let mut polled = None;
        for _ in 0..2000 {
            hub.poll_nonblocking();
            match hub.try_take(id3) {
                crate::protocol::AsyncReadbackPoll::Ready(bytes) => {
                    polled = Some(bytes);
                    break;
                }
                crate::protocol::AsyncReadbackPoll::Pending => {
                    std::thread::sleep(std::time::Duration::from_millis(1));
                }
                crate::protocol::AsyncReadbackPoll::Error => {
                    panic!("unexpected async readback error");
                }
            }
        }
        assert_eq!(polled.as_deref(), Some(&[0xDEu8, 0xAD, 0xBE, 0xEF][..]));
        assert_eq!(
            hub.pooled_count(),
            pooled_after_first_wave,
            "third readback must reuse a pooled staging buffer without growing the pool"
        );
        assert_eq!(hub.in_flight_count(), 0);
    }

    #[test]
    fn async_readback_handles_invalid_handles_same_frame_wait_and_cancel() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let hub = renderer.readback_hub();

        // Invalid buffer & texture handles resolve to Error cleanly without hanging.
        let bad_buf = hub.allocate_queued();
        renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
            id: bad_buf,
            handle: 9999,
            offset: 0,
            size: 4,
        });
        assert!(matches!(
            hub.try_take(bad_buf),
            crate::protocol::AsyncReadbackPoll::Error
        ));

        let bad_tex = hub.allocate_queued();
        renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Texture {
            id: bad_tex,
            texture: 9999,
            mip: 0,
            layer: 0,
            rect: [0, 0, 2, 2],
            options: TextureReadOptions::default(),
        });
        assert!(matches!(
            hub.try_take(bad_tex),
            crate::protocol::AsyncReadbackPoll::Error
        ));

        // Same-frame WaitForCompletion (before EndFrame) must flush deferred_passes and return data.
        let mut b = CommandBatch::new();
        b.push(Command::CreateBuffer {
            handle: 103,
            size: 8,
            usage: 0,
        });
        let data = b.push_bytes(&[7, 8, 9, 10]);
        b.push(Command::BufferData {
            handle: 103,
            offset: 0,
            data,
        });
        renderer.execute(b);
        let same_frame = hub.allocate_queued();
        renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
            id: same_frame,
            handle: 103,
            offset: 0,
            size: 4,
        });
        assert_eq!(
            hub.wait(same_frame, || renderer.flush_deferred())
                .as_deref(),
            Some(&[7u8, 8, 9, 10][..])
        );

        // Cancelling while Queued and while Mapped leaves zero leaked entries.
        let cancel_queued = hub.allocate_queued();
        renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
            id: cancel_queued,
            handle: 103,
            offset: 0,
            size: 4,
        });
        hub.cancel(cancel_queued);
        renderer.execute(vec![Command::EndFrame].into());
        assert!(matches!(
            hub.try_take(cancel_queued),
            crate::protocol::AsyncReadbackPoll::Error
        ));

        let cancel_mapped = hub.allocate_queued();
        renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
            id: cancel_mapped,
            handle: 103,
            offset: 0,
            size: 4,
        });
        renderer.execute(vec![Command::EndFrame].into());
        hub.cancel(cancel_mapped);
        assert_eq!(hub.in_flight_count(), 0);
    }

    #[test]
    fn async_texture_readback_matches_synchronous_decode_across_release() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let hub = renderer.readback_hub();
        let tex = owned::Texture {
            width: 2,
            height: 2,
            layers: 1,
            mip_count: 1,
            format: 0,
            data: vec![
                10, 20, 30, 255, 40, 50, 60, 255, 70, 80, 90, 255, 100, 110, 120, 255,
            ],
            ..Default::default()
        };
        renderer.apply(Upload::UploadTexture(201, tex));
        let expected = renderer
            .read_texture(201, 0, 0, [0, 0, 2, 2], TextureReadOptions::default())
            .expect("sync texture readback");

        let id = hub.allocate_queued();
        renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Texture {
            id,
            texture: 201,
            mip: 0,
            layer: 0,
            rect: [0, 0, 2, 2],
            options: TextureReadOptions::default(),
        });
        // Release the texture immediately after enqueueing; the queued copy must still succeed.
        renderer.apply(Upload::ReleaseTexture(201));
        renderer.execute(vec![Command::EndFrame].into());
        let actual = hub
            .wait(id, || renderer.flush_deferred())
            .expect("async texture readback");
        assert_eq!(actual, expected);
        assert_eq!(hub.in_flight_count(), 0);
    }

    #[test]
    fn gpu_backend_async_readback_orders_with_commands_and_waits_without_deadlock() {
        use crate::protocol::{AsyncReadbackPoll, RenderBackend};
        let Some((renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let backend = crate::backend::GpuBackend::new();
        backend.install(renderer);
        let mut b1 = CommandBatch::new();
        b1.push(Command::CreateBuffer {
            handle: 301,
            size: 16,
            usage: 0,
        });
        let data1 = b1.push_bytes(&[11, 22, 33, 44, 55, 66, 77, 88]);
        b1.push(Command::BufferData {
            handle: 301,
            offset: 0,
            data: data1,
        });
        backend.submit_commands(b1);
        let id1 = backend.read_buffer_async(301, 0, 4);
        assert_ne!(id1, 0);
        // Overwrite buffer immediately on game thread before waiting on id1.
        let mut b2 = CommandBatch::new();
        let data2 = b2.push_bytes(&[99, 98, 97, 96]);
        b2.push(Command::BufferData {
            handle: 301,
            offset: 0,
            data: data2,
        });
        backend.submit_commands(b2);
        let id2 = backend.read_buffer_async(301, 0, 4);
        assert_ne!(id2, 0);
        // Waiting on id1 before any EndFrame must flush in FIFO order without deadlocking.
        assert_eq!(
            backend.wait_async_readback(id1).as_deref(),
            Some(&[11u8, 22, 33, 44][..])
        );
        // Poll non-blockingly for id2 until ready.
        let mut got2 = None;
        for _ in 0..2000 {
            backend.poll_async_readbacks();
            match backend.try_take_async_readback(id2) {
                AsyncReadbackPoll::Ready(bytes) => {
                    got2 = Some(bytes);
                    break;
                }
                AsyncReadbackPoll::Pending => {
                    std::thread::sleep(std::time::Duration::from_millis(1));
                }
                AsyncReadbackPoll::Error => panic!("unexpected async readback error for id2"),
            }
        }
        assert_eq!(got2.as_deref(), Some(&[99u8, 98, 97, 96][..]));
    }

    #[test]
    fn gpu_backend_deterministic_readback_poll_completes_on_first_poll() {
        use crate::protocol::{AsyncReadbackPoll, RenderBackend};
        let Some((renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let backend = crate::backend::GpuBackend::new();
        backend.set_deterministic_readback_poll(true);
        backend.install(renderer);

        let mut batch = CommandBatch::new();
        batch.push(Command::CreateBuffer {
            handle: 311,
            size: 16,
            usage: 0,
        });
        let payload = batch.push_bytes(&[7, 0, 0, 0, 12, 0, 0, 0]);
        batch.push(Command::BufferData {
            handle: 311,
            offset: 0,
            data: payload,
        });
        backend.submit_commands(batch);
        let id = backend.read_buffer_async(311, 0, 8);
        assert_ne!(id, 0);

        // In deterministic (headless) mode, a single poll flushes queued copies and waits for
        // mapped staging buffers without needing retries or swapchain pacing.
        backend.poll_async_readbacks();
        match backend.try_take_async_readback(id) {
            AsyncReadbackPoll::Ready(bytes) => {
                assert_eq!(bytes, vec![7, 0, 0, 0, 12, 0, 0, 0]);
            }
            AsyncReadbackPoll::Pending => {
                panic!("expected immediate Ready in deterministic poll mode, got Pending")
            }
            AsyncReadbackPoll::Error => {
                panic!("expected immediate Ready in deterministic poll mode, got Error")
            }
        }
    }

    #[test]
    fn set_target_fast_path_re_resolves_when_srgb_write_flags_change() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let set_screen = Command::SetTarget {
            color: 0,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: commands::ArenaRange::EMPTY,
        };
        let camera_with_flags = |flags: u32| Command::Camera {
            view: IDENTITY,
            projection: IDENTITY,
            clip_planes: Some([0.1, 100.0]),
            flags,
        };

        // Linear project: screen target starts sRGB; NO_SRGB_WRITE + RebindTarget must switch
        // to non-sRGB even though the target handle (0) did not change.
        renderer.execute(
            vec![
                Command::BeginFrame {
                    screen_width: 16,
                    screen_height: 16,
                    color_space: 1,
                    fixed_game_view: false,
                },
                camera_with_flags(0),
                set_screen.clone(),
            ]
            .into(),
        );
        let srgb_fmt = renderer
            .state
            .target
            .as_ref()
            .and_then(|t| t.format)
            .expect("linear screen target format");
        assert!(
            srgb_fmt.is_srgb(),
            "expected sRGB screen format in linear mode, got {srgb_fmt:?}"
        );

        renderer.execute(
            vec![
                camera_with_flags(commands::camera::NO_SRGB_WRITE),
                set_screen.clone(),
            ]
            .into(),
        );
        let non_srgb_fmt = renderer
            .state
            .target
            .as_ref()
            .and_then(|t| t.format)
            .expect("no_srgb_write target format");
        assert!(
            !non_srgb_fmt.is_srgb(),
            "expected non-sRGB screen format after NO_SRGB_WRITE + SetTarget, got {non_srgb_fmt:?}"
        );

        // Control: Gamma project with GAMMA_FRAMEBUFFER_SRGB toggled on must re-resolve to sRGB.
        renderer.execute(
            vec![
                Command::EndFrame,
                Command::BeginFrame {
                    screen_width: 16,
                    screen_height: 16,
                    color_space: 0,
                    fixed_game_view: false,
                },
                camera_with_flags(0),
                set_screen.clone(),
            ]
            .into(),
        );
        let gamma_fmt = renderer
            .state
            .target
            .as_ref()
            .and_then(|t| t.format)
            .expect("gamma screen target format");
        assert!(
            !gamma_fmt.is_srgb(),
            "expected non-sRGB screen format in gamma mode, got {gamma_fmt:?}"
        );

        renderer.execute(
            vec![
                camera_with_flags(commands::camera::GAMMA_FRAMEBUFFER_SRGB),
                set_screen,
            ]
            .into(),
        );
        let gamma_srgb_fmt = renderer
            .state
            .target
            .as_ref()
            .and_then(|t| t.format)
            .expect("gamma_framebuffer_srgb target format");
        assert!(
            gamma_srgb_fmt.is_srgb(),
            "expected sRGB screen format after GAMMA_FRAMEBUFFER_SRGB + SetTarget, got {gamma_srgb_fmt:?}"
        );
    }

    #[test]
    fn multi_layer_async_texture_readback_emits_no_redundant_depth_copies() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let hub = renderer.readback_hub();
        let depth_rt = owned::Texture {
            width: 8,
            height: 8,
            layers: 1,
            mip_count: 1,
            format: 5,
            render_target: true,
            depth_bits: 24,
            samples: 1,
            ..Default::default()
        };
        let array_tex = owned::Texture {
            width: 2,
            height: 2,
            layers: 3,
            mip_count: 1,
            format: 0,
            dimension: 5,
            data: vec![0x80; 2 * 2 * 4 * 3],
            ..Default::default()
        };
        renderer.apply(Upload::UploadTexture(401, depth_rt));
        renderer.apply(Upload::UploadTexture(402, array_tex));
        // Materialize `depth_copy` so `SetTarget(401)` tracks it as `depth_target`.
        assert!(renderer.fill_depth_copy(401));

        // Draw into depth-only target 401 so `depth_target` is active and dirty.
        renderer.execute(
            vec![
                Command::SetTarget {
                    color: 401,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Clear {
                    flags: commands::clear::DEPTH,
                    color: [0.0; 4],
                    depth: 0.5,
                    stencil: 0,
                },
            ]
            .into(),
        );
        assert_eq!(renderer.targets.depth_target, Some(401));

        let ids: Vec<u64> = (0..3)
            .map(|layer| {
                let id = hub.allocate_queued();
                renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Texture {
                    id,
                    texture: 402,
                    mip: 0,
                    layer,
                    rect: [0, 0, 2, 2],
                    options: TextureReadOptions::default(),
                });
                id
            })
            .collect();
        let depth_copies = renderer
            .batch
            .deferred_passes
            .iter()
            .filter(|op| matches!(op, Op::DepthCopy(_)))
            .count();
        assert_eq!(
            depth_copies, 0,
            "multi-layer async readback of unrelated texture 402 must not emit a DepthCopy for depth target 401"
        );
        assert!(
            renderer
                .resources
                .textures
                .get(&401)
                .is_some_and(|t| t.depth_copy_dirty),
            "depth target 401 remains dirty until a float reader actually samples its depth copy"
        );
        renderer.execute(vec![Command::EndFrame].into());
        for id in ids {
            assert!(hub.wait(id, || renderer.flush_deferred()).is_some());
        }
    }

    #[test]
    fn staging_ring_reuses_chunks_and_preserves_data_across_frames() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        const BYTES: usize = 16 * 1024;
        renderer.execute(
            vec![
                Command::CreateBuffer {
                    handle: 501,
                    size: BYTES as u64,
                    usage: 0,
                },
                Command::CreateBuffer {
                    handle: 502,
                    size: BYTES as u64,
                    usage: 0,
                },
            ]
            .into(),
        );

        for frame in 1u32..=12 {
            let payload: Vec<u8> = (0..BYTES / 4)
                .flat_map(|i| (frame * 10_000 + i as u32).to_le_bytes())
                .collect();
            let mut b = CommandBatch::new();
            b.push(Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 0,
                fixed_game_view: false,
            });
            let data = b.push_bytes(&payload);
            b.push(Command::BufferData {
                handle: 501,
                offset: 0,
                data,
            });
            b.push(Command::CopyBuffer {
                source: 501,
                source_offset: 0,
                destination: 502,
                destination_offset: 0,
                size: BYTES as u64,
            });
            b.push(Command::EndFrame);
            renderer.execute(b);
            let readback = renderer
                .read_buffer(502, 0, BYTES as u64)
                .expect("readback destination buffer");
            assert_eq!(
                readback, payload,
                "staging ring corruption on frame {frame}"
            );
        }
        assert!(
            renderer.batch.staging_ring.allocations() <= 4,
            "StagingRing should reuse chunks across frames, got {} allocations for 12 frames",
            renderer.batch.staging_ring.allocations()
        );
    }

    #[test]
    fn post_end_frame_offscreen_work_coalesces_across_begin_frame_with_readback_order() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let hub = renderer.readback_hub();
        renderer.execute(
            vec![
                Command::CreateBuffer {
                    handle: 601,
                    size: 16,
                    usage: 0,
                },
                Command::CreateBuffer {
                    handle: 602,
                    size: 16,
                    usage: 0,
                },
                Command::CreateBuffer {
                    handle: 603,
                    size: 16,
                    usage: 0,
                },
            ]
            .into(),
        );

        // Complete frame 1 touching the screen so `screen_touched == true`, while
        // `screen_in_pending_batch` resets to `false` on flush.
        renderer.execute(
            vec![
                Command::BeginFrame {
                    screen_width: 16,
                    screen_height: 16,
                    color_space: 0,
                    fixed_game_view: false,
                },
                Command::SetTarget {
                    color: 0,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Clear {
                    flags: commands::clear::COLOR,
                    color: [0.25, 0.5, 0.75, 1.0],
                    depth: 1.0,
                    stencil: 0,
                },
                Command::EndFrame,
            ]
            .into(),
        );
        assert!(renderer.targets.screen_touched);
        assert!(!renderer.targets.screen_in_pending_batch);
        let submits_after_f1 = renderer.submit_count();

        // Offscreen work queued after Frame 1's EndFrame and before Frame 2's BeginFrame.
        let pattern: Vec<u8> = [111u32, 222, 333, 444]
            .into_iter()
            .flat_map(u32::to_le_bytes)
            .collect();
        let mut b_off = CommandBatch::new();
        let data = b_off.push_bytes(&pattern);
        b_off.push(Command::BufferData {
            handle: 601,
            offset: 0,
            data,
        });
        b_off.push(Command::CopyBuffer {
            source: 601,
            source_offset: 0,
            destination: 602,
            destination_offset: 0,
            size: 16,
        });
        renderer.execute(b_off);
        assert_eq!(renderer.submit_count(), submits_after_f1);

        // Frame 2 begins, chains a copy from 602 -> 603, enqueues async readback, and ends.
        renderer.execute(
            vec![
                Command::BeginFrame {
                    screen_width: 16,
                    screen_height: 16,
                    color_space: 0,
                    fixed_game_view: false,
                },
                Command::CopyBuffer {
                    source: 602,
                    source_offset: 0,
                    destination: 603,
                    destination_offset: 0,
                    size: 16,
                },
            ]
            .into(),
        );
        assert_eq!(
            renderer.submit_count(),
            submits_after_f1,
            "post-EndFrame offscreen work must coalesce into Frame 2 instead of flushing at BeginFrame"
        );
        let rb_id = hub.allocate_queued();
        renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
            id: rb_id,
            handle: 603,
            offset: 0,
            size: 16,
        });
        renderer.execute(vec![Command::EndFrame].into());
        assert_eq!(
            renderer.submit_count(),
            submits_after_f1 + 1,
            "coalesced pre-BeginFrame work + Frame 2 + async readback must submit in one batch"
        );
        let got = hub
            .wait(rb_id, || renderer.flush_deferred())
            .expect("async readback must complete");
        assert_eq!(got, pattern);
    }

    #[test]
    fn draw_color_uniform_deduplicates_identical_tints_and_separates_distinct_tints() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        renderer.reset_pending_batch();
        let w1 = renderer.push_draw_color_uniform([1.0, 1.0, 1.0, 1.0]);
        let w2 = renderer.push_draw_color_uniform([1.0, 1.0, 1.0, 1.0]);
        assert_eq!(w1, w2);

        let a1 = renderer.push_draw_color_uniform([0.5, 0.25, 0.75, 1.0]);
        let a2 = renderer.push_draw_color_uniform([0.5, 0.25, 0.75, 1.0]);
        let b = renderer.push_draw_color_uniform([0.1, 0.2, 0.3, 0.4]);
        assert_eq!(a1, a2);
        assert_ne!(w1, a1);
        assert_ne!(a1, b);
        assert_eq!(renderer.batch.uniforms.len(), 3);
        assert_eq!(renderer.batch.uniforms[0].color, [1.0, 1.0, 1.0, 1.0]);
        assert_eq!(renderer.batch.uniforms[1].color, [0.5, 0.25, 0.75, 1.0]);
        assert_eq!(renderer.batch.uniforms[2].color, [0.1, 0.2, 0.3, 0.4]);

        renderer.reset_pending_batch();
        assert!(renderer.batch.uniforms.is_empty());
        assert!(renderer.batch.white_draw_uniform.is_none());
        assert!(renderer.batch.draw_color_uniforms.is_empty());
    }

    #[test]
    fn staging_ring_rounded_size_class_guard_and_unused_return() {
        let Some((renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let mb = 1024 * 1024u64;
        assert_eq!(
            staging::rounded_buffer_size(100, 256 * 1024, 256 * mb),
            256 * 1024
        );
        assert_eq!(
            staging::rounded_buffer_size(512 * 1024, 256 * 1024, 256 * mb),
            512 * 1024
        );
        // Above 1 MiB, uses 1 MiB steps + ~6.25% headroom rather than doubling to 32 MiB.
        assert_eq!(
            staging::rounded_buffer_size(21 * mb, 256 * 1024, 256 * mb),
            23 * mb
        );

        let mut ring = staging::StagingRing::default();
        // Acquire a 4 MiB chunk and return it unused; verify it returns directly to the free pool.
        let big = ring
            .acquire(&renderer.gpu.device, 4 * mb, 1)
            .expect("acquire 4 MiB chunk");
        let (buf, size, last_used) = big.into_parts();
        assert!(size >= 4 * mb && size < 8 * mb);
        ring.return_mapped_unused(staging::AcquiredChunk::from_parts(buf, size, last_used));
        let allocs_after_big = ring.allocations();

        // A small 16 KiB upload must NOT steal the 4 MiB chunk (4x size-class guard).
        let small = ring
            .acquire(&renderer.gpu.device, 16 * 1024, 2)
            .expect("acquire small chunk");
        assert!(
            small.buffer.size() <= 1024 * 1024,
            "small acquire stole oversized chunk of {} bytes",
            small.buffer.size()
        );
        assert_eq!(ring.allocations(), allocs_after_big + 1);
        ring.return_mapped_unused(small);

        // Next 4 MiB acquire reuses the returned 4 MiB chunk with zero new allocations.
        let big2 = ring
            .acquire(&renderer.gpu.device, 4 * mb, 3)
            .expect("reuse 4 MiB chunk");
        assert_eq!(ring.allocations(), allocs_after_big + 1);
        ring.return_mapped_unused(big2);
    }

    #[test]
    fn mapped_uniform_streaming_rollover_readback_and_idle_shrink() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let program = unbound_shaders::Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 256,
            uniform_bindings: vec![unbound_shaders::UniformBinding {
                offset: 0,
                size: 256,
            }],
            uniforms: vec![unbound_shaders::Uniform {
                name: "_Val".into(),
                offset: 0,
                rows: 4,
                columns: 1,
                count: 1,
                stride: 0,
                scalar: unbound_shaders::Scalar::Float,
                unread: false,
            }],
            textures: Vec::new(),
            texture_dims: Vec::new(),
            main_texture: false,
            keywords: Vec::new(),
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            blocks: Vec::new(),
            extra_vertex_inputs: false,
            vertex_inputs: false,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };
        let pid = renderer
            .shaders
            .compiled
            .register_compiled_for_test(&renderer.gpu.device, program);
        let material = owned::Material::default();
        let lab = crate::shaderlab::ShaderLab::default();
        let block = renderer
            .shaders
            .compiled
            .material_block(pid, &material, &lab, false);
        let globals = Vec::new();
        let globals_index = owned::NameIndex::default();
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let ident = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];

        // Force rollover across >256 KiB staging chunk: 1200 draws * 256 B = 307,200 B.
        renderer.shaders.compiled.begin_frame();
        let mut expected_samples = Vec::new();
        for i in 0..1200u32 {
            let ov = vec![(
                PropName::from("_Val"),
                owned::PropertyValue::Vector([i as f32, (i * 2) as f32, 3.5, 4.25]),
            )];
            let values = compiled::DrawValues {
                gizmo_draw: false,
                default_rendering_layer: 1,
                color: [1.0; 4],
                sprite_color: [1.0; 4],
                model: ident,
                view: ident,
                proj: ident,
                gpu_proj: ident,
                flipped: false,
                reversed_z: true,
                camera_view: ident,
                camera_proj: ident,
                camera_clip_planes: None,
                screen: [64.0, 64.0],
                time: 1.0,
                linear: false,
                material: &material,
                overrides: &ov,
                hidden: None,
                lab: &lab,
                globals: &globals,
                globals_index: &globals_index,
                globals_revision: 1,
                textures_generation: 1,
                main_texture_handle: 0,
                texture_size: &size,
                constant_buffer: &cb,
                instance: None,
                instance_empty: false,
                element: None,
            };
            renderer.shaders.compiled.ensure_mapped_chunk(pid, |bytes| {
                renderer
                    .batch
                    .staging_ring
                    .acquire(&renderer.gpu.device, bytes, 1)
                    .map(|c| c.into_parts())
            });
            let (offs, _) = renderer.shaders.compiled.push_with_hints(
                pid,
                &values,
                Some(&block),
                1,
                false,
                false,
                None,
            );
            if i == 0 || i == 1023 || i == 1024 || i == 1199 {
                expected_samples.push((
                    offs.offsets[0] as u64,
                    [i as f32, (i * 2) as f32, 3.5, 4.25],
                ));
            }
        }
        let draws_buf = renderer.gpu.device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("test draws"),
            size: 256,
            usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });
        let uniform_buf = renderer
            .shaders
            .compiled
            .prepare_buffers_and_groups(&renderer.gpu.device, &draws_buf, 1, 256)
            .expect("uniform buffer created")
            .clone();
        let upload = renderer.shaders.compiled.take_mapped_upload();
        assert!(
            upload.chunks.len() >= 2,
            "expected multi-chunk rollover, got {} chunk(s)",
            upload.chunks.len()
        );
        assert!(!upload.has_fallback);
        assert!(renderer.shaders.compiled.data_bytes().is_empty());
        let readback = renderer.gpu.device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("test uniform readback"),
            size: uniform_buf.size(),
            usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
            mapped_at_creation: false,
        });
        let mut encoder = renderer
            .gpu
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
        for c in &upload.chunks {
            encoder.copy_buffer_to_buffer(&c.buffer, 0, &uniform_buf, c.dst_offset, c.written);
            encoder.copy_buffer_to_buffer(&c.buffer, 0, &readback, c.dst_offset, c.written);
        }
        renderer.gpu.queue.submit([encoder.finish()]);
        for c in upload.chunks {
            renderer
                .batch
                .staging_ring
                .recycle(staging::AcquiredChunk::from_parts(
                    c.buffer,
                    c.size,
                    c.last_used_frame,
                ));
        }
        for (buf, sz, last) in upload.unused_mapped {
            renderer
                .batch
                .staging_ring
                .return_mapped_unused(staging::AcquiredChunk::from_parts(buf, sz, last));
        }

        let slice = readback.slice(..);
        let (tx, rx) = std::sync::mpsc::channel();
        slice.map_async(wgpu::MapMode::Read, move |r| {
            let _ = tx.send(r);
        });
        let _ = renderer
            .gpu
            .device
            .poll(wgpu::PollType::wait_indefinitely());
        rx.recv().unwrap().unwrap();
        let view = slice.get_mapped_range().unwrap();
        for (off, want) in expected_samples {
            let got: [f32; 4] = *bytemuck::from_bytes(&view[off as usize..off as usize + 16]);
            assert_eq!(got, want, "uniform readback mismatch at offset {off}");
        }
        drop(view);
        readback.unmap();

        // Inflate buffer > 4 MiB, then run 65 tiny batches and verify idle shrink triggers.
        renderer.shaders.compiled.begin_frame();
        let big_draws = 18_000u32; // ~4.6 MiB
        for i in 0..big_draws {
            let ov = vec![(
                PropName::from("_Val"),
                owned::PropertyValue::Vector([i as f32, 0.0, 0.0, 1.0]),
            )];
            let values = compiled::DrawValues {
                gizmo_draw: false,
                default_rendering_layer: 1,
                color: [1.0; 4],
                sprite_color: [1.0; 4],
                model: ident,
                view: ident,
                proj: ident,
                gpu_proj: ident,
                flipped: false,
                reversed_z: true,
                camera_view: ident,
                camera_proj: ident,
                camera_clip_planes: None,
                screen: [64.0, 64.0],
                time: 1.0,
                linear: false,
                material: &material,
                overrides: &ov,
                hidden: None,
                lab: &lab,
                globals: &globals,
                globals_index: &globals_index,
                globals_revision: 1,
                textures_generation: 1,
                main_texture_handle: 0,
                texture_size: &size,
                constant_buffer: &cb,
                instance: None,
                instance_empty: false,
                element: None,
            };
            renderer.shaders.compiled.push_with_hints(
                pid,
                &values,
                Some(&block),
                1,
                false,
                false,
                None,
            );
        }
        let peak_size = renderer
            .shaders
            .compiled
            .prepare_buffers_and_groups(&renderer.gpu.device, &draws_buf, 1, 256)
            .expect("big uniform buffer")
            .size();
        assert!(peak_size >= 4 * 1024 * 1024);

        let mut shrunk_size = peak_size;
        for batch in 0..65u64 {
            renderer.shaders.compiled.begin_frame();
            let values = compiled::DrawValues {
                gizmo_draw: false,
                default_rendering_layer: 1,
                color: [1.0; 4],
                sprite_color: [1.0; 4],
                model: ident,
                view: ident,
                proj: ident,
                gpu_proj: ident,
                flipped: false,
                reversed_z: true,
                camera_view: ident,
                camera_proj: ident,
                camera_clip_planes: None,
                screen: [64.0, 64.0],
                time: batch as f32,
                linear: false,
                material: &material,
                overrides: &[],
                hidden: None,
                lab: &lab,
                globals: &globals,
                globals_index: &globals_index,
                globals_revision: 1,
                textures_generation: 1,
                main_texture_handle: 0,
                texture_size: &size,
                constant_buffer: &cb,
                instance: None,
                instance_empty: false,
                element: None,
            };
            renderer.shaders.compiled.push_with_hints(
                pid,
                &values,
                Some(&block),
                1,
                false,
                false,
                None,
            );
            shrunk_size = renderer
                .shaders
                .compiled
                .prepare_buffers_and_groups(&renderer.gpu.device, &draws_buf, 1, 256)
                .expect("shrunk uniform buffer")
                .size();
        }
        assert!(
            shrunk_size < peak_size / 2,
            "expected idle shrink from {peak_size}, got {shrunk_size}"
        );
    }

    #[test]
    fn pass_item_pool_reuses_and_caps_across_frames() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        // Seed one allocated Vec<PassItem> and verify open_pass pops it and encode() recycles it
        // back into pass_item_pool across multiple frames without losing capacity.
        renderer
            .batch
            .pass_item_pool
            .push_back(Vec::with_capacity(32));
        for _ in 0..3 {
            let mut b = CommandBatch::new();
            b.push(Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 0,
                fixed_game_view: false,
            });
            b.push(Command::Clear {
                flags: 3,
                color: [0.1, 0.2, 0.3, 1.0],
                depth: 1.0,
                stencil: 0,
            });
            b.push(Command::EndFrame);
            renderer.execute(b);
            assert_eq!(renderer.batch.pass_item_pool.len(), 1);
            assert!(
                renderer.batch.pass_item_pool[0].capacity() >= 32,
                "expected pooled Vec<PassItem> capacity to survive frame reuse"
            );
            assert!(renderer.batch.passes_scratch.is_empty());
        }
        assert!(renderer.batch.pass_item_pool.len() <= MAX_POOLED_PASS_ITEMS);
    }

    #[test]
    fn fast_texture_bind_group_overrides_and_invalidation() {
        let ov_a = vec![
            (PropName::from("_Float"), owned::PropertyValue::Float(1.0)),
            (
                PropName::from("_Lightmap"),
                owned::PropertyValue::Texture {
                    handle: 101,
                    st: [1.0, 1.0, 0.0, 0.0],
                },
            ),
        ];
        let ov_b = vec![
            (PropName::from("_Float"), owned::PropertyValue::Float(2.0)),
            (
                PropName::from("_Lightmap"),
                owned::PropertyValue::Texture {
                    handle: 101,
                    st: [2.0, 2.0, 0.0, 0.0],
                },
            ),
        ];
        let ov_c = vec![(
            PropName::from("_Lightmap"),
            owned::PropertyValue::Texture {
                handle: 202,
                st: [1.0, 1.0, 0.0, 0.0],
            },
        )];
        assert_eq!(texture_overrides_hash(&[], false, 0), 0);
        assert_eq!(
            texture_overrides_hash(&ov_a, true, 0),
            texture_overrides_hash(&ov_b, true, 0),
            "non-texture overrides and st must not split texture bind group hash"
        );
        assert_ne!(
            texture_overrides_hash(&ov_a, true, 0),
            texture_overrides_hash(&ov_c, true, 0)
        );
        assert_ne!(
            texture_overrides_hash(&ov_a, true, 0),
            texture_overrides_hash(&ov_a, true, 55)
        );
        let expected = [(PropName::from("_Lightmap"), 101u64)];
        assert!(texture_overrides_match(&ov_a, true, &expected));
        assert!(texture_overrides_match(&ov_b, true, &expected));
        assert!(!texture_overrides_match(&ov_c, true, &expected));
        assert!(!texture_overrides_match(&[], false, &expected));
        assert!(texture_overrides_match(&[], false, &[]));
    }

    #[test]
    fn transient_gpu_caches_evict_idle_and_preserve_bound_grabs() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let dummy_tex = |label: &'static str| {
            renderer
                .gpu
                .device
                .create_texture(&wgpu::TextureDescriptor {
                    label: Some(label),
                    size: wgpu::Extent3d {
                        width: 4,
                        height: 4,
                        depth_or_array_layers: 1,
                    },
                    mip_level_count: 1,
                    sample_count: 1,
                    dimension: wgpu::TextureDimension::D2,
                    format: wgpu::TextureFormat::Rgba8Unorm,
                    usage: wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::COPY_DST,
                    view_formats: &[],
                })
        };
        renderer
            .targets
            .feedback_copies
            .insert(9001, (dummy_tex("fb"), wgpu::MetalPackedFormat::None, 1));
        let repack = dummy_tex("repack");
        let repack_view = repack.create_view(&wgpu::TextureViewDescriptor::default());
        renderer.targets.repack_textures.push((
            RepackTexture {
                texture: repack,
                native_packed: wgpu::MetalPackedFormat::None,
                target: repack_view,
                alternate: None,
            },
            1,
        ));
        let grab_idle = 9002u64;
        let grab_bound = 9003u64;
        for h in [grab_idle, grab_bound] {
            renderer.apply(Upload::UploadTexture(
                h,
                owned::Texture {
                    width: 4,
                    height: 4,
                    format: 0,
                    mip_count: 1,
                    data: vec![0u8; 4 * 4 * 4],
                    filter_mode: 1,
                    wrap_u: 1,
                    wrap_v: 1,
                    wrap_w: 0,
                    aniso_level: 0,
                    render_target: false,
                    random_write: false,
                    auto_generate_mips: false,
                    defer_mips: false,
                    retain_resolve: false,
                    bind_ms: false,
                    depth_compare: None,
                    samples: 1,
                    depth_bits: 0,
                    layers: 1,
                    dimension: 2,
                    logical: None,
                    screen_order: false,
                    blue_first: false,
                    packed: 0,
                },
            ));
            renderer.targets.grab_last_frame.insert(h, 1);
        }
        Arc::make_mut(&mut renderer.shader_state.globals).push((
            PropName::from("_BoundGrab"),
            owned::PropertyValue::Texture {
                handle: grab_bound,
                st: [1.0, 1.0, 0.0, 0.0],
            },
        ));
        // Advance to frame 180 (multiple of 60, past both TRANSIENT_GPU_CACHE_IDLE_FRAMES and GRAB_TEXTURE_IDLE_FRAMES).
        renderer.frame.frame_number = 179;
        renderer.execute(
            vec![
                Command::BeginFrame {
                    screen_width: 16,
                    screen_height: 16,
                    color_space: 0,
                    fixed_game_view: false,
                },
                Command::EndFrame,
            ]
            .into(),
        );
        assert!(renderer.targets.feedback_copies.is_empty());
        assert!(renderer.targets.repack_textures.is_empty());
        assert!(
            !renderer.resources.textures.contains_key(&grab_idle),
            "idle unbound grab texture must be evicted"
        );
        assert!(
            renderer.resources.textures.contains_key(&grab_bound),
            "grab texture still bound in globals must be preserved"
        );
    }

    #[test]
    fn set_target_marks_pending_handles_across_multiple_switches_in_one_batch() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let rt_a = 9101u64;
        let rt_b = 9102u64;
        for h in [rt_a, rt_b] {
            renderer.apply(Upload::UploadTexture(
                h,
                owned::Texture {
                    width: 8,
                    height: 8,
                    format: 0,
                    mip_count: 1,
                    data: Vec::new(),
                    filter_mode: 1,
                    wrap_u: 1,
                    wrap_v: 1,
                    wrap_w: 0,
                    aniso_level: 0,
                    render_target: true,
                    random_write: false,
                    auto_generate_mips: false,
                    defer_mips: false,
                    retain_resolve: false,
                    bind_ms: false,
                    depth_compare: None,
                    samples: 1,
                    depth_bits: 0,
                    layers: 1,
                    dimension: 2,
                    logical: None,
                    screen_order: false,
                    blue_first: false,
                    packed: 0,
                },
            ));
        }
        // Switch from rt_a -> Clear -> rt_b within a single deferred batch (no EndFrame) and verify
        // both targets are recorded in `pending_texture_handles` so neither can be released early.
        let mut b = CommandBatch::new();
        b.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 0,
            fixed_game_view: false,
        });
        let extra = commands::ArenaRange::EMPTY;
        b.push(Command::SetTarget {
            color: rt_a,
            depth: 0,
            mip: 0,
            slice: 0,
            extra,
        });
        b.push(Command::Clear {
            flags: 1,
            color: [0.0, 0.0, 0.0, 1.0],
            depth: 1.0,
            stencil: 0,
        });
        b.push(Command::SetTarget {
            color: rt_b,
            depth: 0,
            mip: 0,
            slice: 0,
            extra,
        });
        renderer.execute(b);
        assert!(
            renderer.batch.pending_texture_handles.contains(&rt_a),
            "first SetTarget handle must be marked pending"
        );
        assert!(
            renderer.batch.pending_texture_handles.contains(&rt_b),
            "second SetTarget handle in the same batch must be marked pending"
        );
    }

    #[test]
    fn vulkan_renderer_end_to_end_records_gpu_frame_time_and_populates_pipeline_cache() {
        let _gpu_lock = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::VULKAN,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Ok(adapter) =
            crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::HighPerformance,
                ..Default::default()
            }))
        else {
            return;
        };
        let info = adapter.get_info();
        let wanted = wgpu::Features::PIPELINE_CACHE
            | wgpu::Features::TIMESTAMP_QUERY
            | wgpu::Features::TIMESTAMP_QUERY_INSIDE_ENCODERS;
        if !adapter.features().contains(wanted) {
            return;
        }
        let Ok((device, queue)) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                label: Some("vulkan-e2e-timing-cache-test"),
                required_features: wanted,
                required_limits: adapter.limits(),
                experimental_features: wgpu::ExperimentalFeatures::disabled(),
                memory_hints: wgpu::MemoryHints::MemoryUsage,
                trace: wgpu::Trace::Off,
            }))
        else {
            return;
        };

        struct TempDirGuard(std::path::PathBuf);
        impl Drop for TempDirGuard {
            fn drop(&mut self) {
                let _ = std::fs::remove_dir_all(&self.0);
            }
        }
        let tmp_dir = TempDirGuard(
            std::env::temp_dir().join(format!("unbound-vk-e2e-test-{}", std::process::id())),
        );
        let _ = std::fs::remove_dir_all(&tmp_dir.0);
        let cache_path = tmp_dir.0.join("vk-e2e.bin");
        let pipeline_cache = Some(crate::vulkan_pipeline_cache::VulkanPipelineCache::open_at(
            &device,
            &info,
            cache_path.clone(),
        ));
        let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[]));
        let compiled =
            compiled::CompiledPrograms::new(None).with_pipeline_cache(pipeline_cache.clone());
        let presented = Arc::new(Mutex::new(None));
        let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
        let mut renderer = UnityRenderer::new(
            adapter,
            device.clone(),
            queue,
            resolver,
            compiled,
            presented,
            conventions,
            true,
            pipeline_cache.clone(),
        );
        let ring = renderer
            .vulkan_timing_ring()
            .expect("Vulkan renderer should expose non-blocking GPU timing ring");

        // Run 3 frames with a viewport clear (which compiles the viewport clear pipeline through
        // `Pipelines::clear` using the shared `VulkanPipelineCache` and executes timed GPU work).
        for _ in 0..3 {
            let mut b = CommandBatch::new();
            b.push(Command::BeginFrame {
                screen_width: 64,
                screen_height: 64,
                color_space: 0,
                fixed_game_view: false,
            });
            b.push(Command::SetTarget {
                color: 0,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            });
            b.push(Command::Viewport([0.0, 0.0, 0.5, 0.5]));
            b.push(Command::Clear {
                flags: 1,
                color: [0.2, 0.4, 0.6, 1.0],
                depth: 1.0,
                stencil: 0,
            });
            b.push(Command::EndFrame);
            renderer.execute(b);
        }

        // Non-blocking poll loop until all 3 frames complete on the GPU.
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(3);
        while (1..=3).any(|id| ring.gpu_frame_time_ns(id) == 0)
            && std::time::Instant::now() < deadline
        {
            let _ = device.poll(wgpu::PollType::Poll);
            if let Some(timing) = renderer.gpu.vulkan_timing.as_mut() {
                timing.poll_completed();
            }
            std::thread::sleep(std::time::Duration::from_millis(2));
        }
        for id in 1..=3 {
            assert!(
                ring.gpu_frame_time_ns(id) > 0,
                "Vulkan renderer frame {id} should report > 0 ns GPU time"
            );
        }

        let cache = pipeline_cache.unwrap();
        assert!(
            cache.stats().pipelines_created > 0,
            "viewport clear should compile at least one pipeline through VulkanPipelineCache"
        );
        drop(renderer);
        assert!(
            cache_path.exists(),
            "UnityRenderer::drop should persist VulkanPipelineCache to disk"
        );
    }

    #[test]
    fn srp_cache_per_material_persists_across_interleaved_draws_and_same_format_targets() {
        let _gpu = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::PRIMARY,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Ok(adapter) =
            crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::HighPerformance,
                ..Default::default()
            }))
        else {
            return;
        };
        let Ok((device, queue)) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
        else {
            return;
        };
        let tmp_dir =
            std::env::temp_dir().join(format!("unbound-srp-cache-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp_dir);
        std::fs::create_dir_all(&tmp_dir).unwrap();
        struct DirGuard(std::path::PathBuf);
        impl Drop for DirGuard {
            fn drop(&mut self) {
                let _ = std::fs::remove_dir_all(&self.0);
            }
        }
        let _guard = DirGuard(tmp_dir.clone());
        std::fs::write(
            tmp_dir.join("SrpCacheTest.shader"),
            r#"
Shader "Tests/SrpCacheSolid" {
    Properties { _Color ("Color", Color) = (1,1,1,1) }
    SubShader {
        Pass {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 _Color;
            struct appdata { float4 vertex : POSITION; };
            struct v2f { float4 pos : SV_POSITION; };
            v2f vert(appdata v) { v2f o; o.pos = v.vertex; return o; }
            float4 frag(v2f i) : SV_Target { return _Color; }
            ENDHLSL
        }
    }
}
"#,
        )
        .unwrap();
        let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[tmp_dir]));
        let compiled = compiled::CompiledPrograms::new(Some(unbound_shaders::Settings {
            unity_version: 600000,
            device: unbound_compat::GraphicsDevice::Vulkan,
            ..Default::default()
        }));
        let presented = Arc::new(Mutex::new(None));
        let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
        let mut renderer = UnityRenderer::new(
            adapter,
            device,
            queue,
            resolver,
            compiled,
            presented,
            conventions,
            false,
            None,
        );
        // Upload a simple triangle mesh and two materials using the test shader,
        // plus two identical-format offscreen render targets (simulating multi-slice passes).
        let mesh_h = 9101u64;
        let mat_a = 9201u64;
        let mat_b = 9202u64;
        let rt_1 = 9301u64;
        let rt_2 = 9302u64;

        let v3 = |x, y, z| crate::protocol::Vector3 { x, y, z };
        renderer.apply(Upload::UploadMesh(
            mesh_h,
            owned::Mesh {
                positions: vec![v3(0.0, 0.0, 0.0), v3(1.0, 0.0, 0.0), v3(0.0, 1.0, 0.0)],
                normals: vec![v3(0.0, 0.0, 1.0); 3],
                tangents: Vec::new(),
                colors: Vec::new(),
                uv: Default::default(),
                indices: vec![0, 1, 2],
                submeshes: vec![crate::protocol::SubMeshPacket {
                    index_start: 0,
                    index_count: 3,
                    topology: 0,
                    base_vertex: 0,
                }],
            },
        ));
        for mat_h in [mat_a, mat_b] {
            renderer.apply(Upload::UpdateMaterial(
                mat_h,
                owned::Material {
                    shader: "Tests/SrpCacheSolid".into(),
                    ..Default::default()
                },
            ));
        }
        for rt_h in [rt_1, rt_2] {
            renderer.apply(Upload::UploadTexture(
                rt_h,
                owned::Texture {
                    width: 32,
                    height: 32,
                    format: 0,
                    mip_count: 1,
                    data: Vec::new(),
                    filter_mode: 1,
                    wrap_u: 1,
                    wrap_v: 1,
                    wrap_w: 1,
                    aniso_level: 1,
                    render_target: true,
                    random_write: false,
                    auto_generate_mips: false,
                    defer_mips: false,
                    retain_resolve: false,
                    bind_ms: false,
                    depth_compare: None,
                    samples: 1,
                    depth_bits: 24,
                    layers: 1,
                    dimension: 2,
                    logical: None,
                    screen_order: false,
                    blue_first: false,
                    packed: 0,
                },
            ));
        }
        let mut setup = CommandBatch::new();
        setup.push(Command::BeginFrame {
            screen_width: 32,
            screen_height: 32,
            color_space: 0,
            fixed_game_view: false,
        });
        setup.push(Command::SrpBatching(true));
        setup.push(Command::SetTarget {
            color: rt_1,
            depth: rt_1,
            mip: 0,
            slice: 0,
            extra: commands::ArenaRange::EMPTY,
        });
        setup.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
        setup.push(Command::Clear {
            flags: 3,
            color: [0.0, 0.0, 0.0, 1.0],
            depth: 1.0,
            stencil: 0,
        });
        // Interleave mat_a, mat_b, mat_a on rt_1, then switch to same-format rt_2 and draw mat_a again.
        let make_draw = |mat_h: u64| {
            Command::Draw(commands::Draw {
                mesh: mesh_h,
                submesh: 0,
                material: mat_h,
                pass: 0,
                model: IDENTITY,
                color: [1.0; 4],
                main_texture: 0,
                clip: None,
                raw_winding: false,
                flip_winding: false,
                tint: commands::DrawTint::None,
                properties: commands::ArenaRange::EMPTY,
            })
        };
        setup.push(make_draw(mat_a));
        setup.push(make_draw(mat_b));
        setup.push(make_draw(mat_a));
        setup.push(Command::SetTarget {
            color: rt_2,
            depth: rt_2,
            mip: 0,
            slice: 0,
            extra: commands::ArenaRange::EMPTY,
        });
        setup.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
        setup.push(make_draw(mat_a));
        setup.push(Command::EndFrame);
        renderer.execute(setup);

        // Both materials must retain populated per-material SRP cache entries without evicting each other,
        // and mat_a's entry must have `any_render_target == false` so switching rt_1 -> rt_2 reuses it.
        let cache_a = renderer
            .resources
            .materials
            .get(&mat_a)
            .and_then(|m| m.srp_cache[0].as_deref())
            .expect("mat_a should retain its per-material SRP cache entry after mat_b drew");
        let cache_b = renderer
            .resources
            .materials
            .get(&mat_b)
            .and_then(|m| m.srp_cache[0].as_deref())
            .expect("mat_b should retain its own per-material SRP cache entry");
        assert!(!cache_a.any_render_target);
        assert!(!cache_b.any_render_target);
        assert_eq!(cache_a.target_format_key, cache_b.target_format_key);
        // Control: PassTags interning assigns stable IDs for repeated tag sets.
        let mut tags_batch = CommandBatch::new();
        let shd_tags = tags_batch.push_names([PropName::from("ShadowCaster")]);
        tags_batch.push(Command::PassTags(shd_tags));
        renderer.execute(tags_batch);
        let id_shd_1 = renderer.shader_state.pass_tags_id;
        let mut tags_batch2 = CommandBatch::new();
        let fwd_tags2 = tags_batch2.push_names([PropName::from("UniversalForward")]);
        tags_batch2.push(Command::PassTags(fwd_tags2));
        renderer.execute(tags_batch2);
        let id_fwd = renderer.shader_state.pass_tags_id;
        assert_ne!(id_shd_1, id_fwd);
        let mut tags_batch3 = CommandBatch::new();
        let shd_tags3 = tags_batch3.push_names([PropName::from("ShadowCaster")]);
        tags_batch3.push(Command::PassTags(shd_tags3));
        renderer.execute(tags_batch3);
        assert_eq!(renderer.shader_state.pass_tags_id, id_shd_1);
    }

    #[test]
    fn srp_cache_invalidates_rt_and_ignores_stale_fast_texture_and_buffer_metadata() {
        let _gpu = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::PRIMARY,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Ok(adapter) =
            crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::HighPerformance,
                ..Default::default()
            }))
        else {
            return;
        };
        let Ok((device, queue)) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
        else {
            return;
        };
        let tmp_dir = std::env::temp_dir().join(format!(
            "unbound-srp-cache-rt-buf-test-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&tmp_dir);
        std::fs::create_dir_all(&tmp_dir).unwrap();
        struct DirGuard(std::path::PathBuf);
        impl Drop for DirGuard {
            fn drop(&mut self) {
                let _ = std::fs::remove_dir_all(&self.0);
            }
        }
        let _guard = DirGuard(tmp_dir.clone());
        std::fs::write(
            tmp_dir.join("SrpCacheGlobalTex.shader"),
            r#"
Shader "Tests/SrpCacheGlobalTex" {
    Properties { _Color ("Color", Color) = (1,1,1,1) }
    SubShader {
        Pass {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            Texture2D _TestGlobalTex;
            SamplerState sampler_TestGlobalTex;
            float4 _Color;
            struct appdata { float4 vertex : POSITION; float2 uv : TEXCOORD0; };
            struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
            v2f vert(appdata v) { v2f o; o.pos = v.vertex; o.uv = v.uv; return o; }
            float4 frag(v2f i) : SV_Target { return _TestGlobalTex.Sample(sampler_TestGlobalTex, i.uv) * _Color; }
            ENDHLSL
        }
    }
}
"#,
        )
        .unwrap();
        std::fs::write(
            tmp_dir.join("SrpCacheBuf.shader"),
            r#"
Shader "Tests/SrpCacheBuf" {
    Properties { _Color ("Color", Color) = (1,1,1,1) }
    SubShader {
        Pass {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            StructuredBuffer<float4> _TestBuf;
            float4 _Color;
            struct appdata { float4 vertex : POSITION; };
            struct v2f { float4 pos : SV_POSITION; };
            v2f vert(appdata v) { v2f o; o.pos = v.vertex; return o; }
            float4 frag(v2f i) : SV_Target { return _TestBuf[0] * _Color; }
            ENDHLSL
        }
    }
}
"#,
        )
        .unwrap();
        let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[tmp_dir]));
        let compiled = compiled::CompiledPrograms::new(Some(unbound_shaders::Settings {
            unity_version: 600000,
            device: unbound_compat::GraphicsDevice::Vulkan,
            ..Default::default()
        }));
        let presented = Arc::new(Mutex::new(None));
        let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
        let mut renderer = UnityRenderer::new(
            adapter,
            device,
            queue,
            resolver,
            compiled,
            presented,
            conventions,
            false,
            None,
        );

        let mesh_h = 9401u64;
        let mat_tex = 9501u64;
        let mat_buf_global = 9502u64;
        let mat_buf_local = 9503u64;
        let rt_1 = 9601u64;
        let rt_2 = 9602u64;
        let buf_1 = 9701u64;
        let buf_2 = 9702u64;

        let v3 = |x, y, z| crate::protocol::Vector3 { x, y, z };
        let v4 = |x, y| crate::protocol::Vector4 {
            x,
            y,
            z: 0.0,
            w: 0.0,
        };
        renderer.apply(Upload::UploadMesh(
            mesh_h,
            owned::Mesh {
                positions: vec![v3(0.0, 0.0, 0.0), v3(1.0, 0.0, 0.0), v3(0.0, 1.0, 0.0)],
                normals: vec![v3(0.0, 0.0, 1.0); 3],
                tangents: Vec::new(),
                colors: Vec::new(),
                uv: [
                    vec![v4(0.0, 0.0), v4(1.0, 0.0), v4(0.0, 1.0)],
                    Vec::new(),
                    Vec::new(),
                    Vec::new(),
                    Vec::new(),
                    Vec::new(),
                    Vec::new(),
                    Vec::new(),
                ],
                indices: vec![0, 1, 2],
                submeshes: vec![crate::protocol::SubMeshPacket {
                    index_start: 0,
                    index_count: 3,
                    topology: 0,
                    base_vertex: 0,
                }],
            },
        ));
        renderer.apply(Upload::UpdateMaterial(
            mat_tex,
            owned::Material {
                shader: "Tests/SrpCacheGlobalTex".into(),
                ..Default::default()
            },
        ));
        renderer.apply(Upload::UpdateMaterial(
            mat_buf_global,
            owned::Material {
                shader: "Tests/SrpCacheBuf".into(),
                ..Default::default()
            },
        ));
        renderer.apply(Upload::UpdateMaterial(
            mat_buf_local,
            owned::Material {
                shader: "Tests/SrpCacheBuf".into(),
                properties: vec![("_TestBuf".into(), owned::PropertyValue::Buffer(buf_2))],
                ..Default::default()
            },
        ));
        for rt_h in [rt_1, rt_2] {
            renderer.apply(Upload::UploadTexture(
                rt_h,
                owned::Texture {
                    width: 16,
                    height: 16,
                    format: 0,
                    mip_count: 1,
                    data: Vec::new(),
                    filter_mode: 1,
                    wrap_u: 1,
                    wrap_v: 1,
                    wrap_w: 1,
                    aniso_level: 1,
                    render_target: true,
                    random_write: false,
                    auto_generate_mips: false,
                    defer_mips: false,
                    retain_resolve: false,
                    bind_ms: false,
                    depth_compare: None,
                    samples: 1,
                    depth_bits: 0,
                    layers: 1,
                    dimension: 2,
                    logical: None,
                    screen_order: false,
                    blue_first: false,
                    packed: 0,
                },
            ));
        }

        let make_draw = |mat_h: u64| {
            Command::Draw(commands::Draw {
                mesh: mesh_h,
                submesh: 0,
                material: mat_h,
                pass: 0,
                model: IDENTITY,
                color: [1.0; 4],
                main_texture: 0,
                clip: None,
                raw_winding: false,
                flip_winding: false,
                tint: commands::DrawTint::None,
                properties: commands::ArenaRange::EMPTY,
            })
        };

        // 1. Create buffers and draw mat_tex while _TestGlobalTex is unbound (handle 0).
        //    This seeds fast_texture_bgs with any_render_target = false.
        let mut b1 = CommandBatch::new();
        b1.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 0,
            fixed_game_view: false,
        });
        b1.push(Command::SrpBatching(true));
        for buf_h in [buf_1, buf_2] {
            b1.push(Command::CreateBuffer {
                handle: buf_h,
                size: 16,
                usage: commands::buffer::STRUCTURED,
            });
            let data = b1.push_bytes(&[0u8; 16]);
            b1.push(Command::BufferData {
                handle: buf_h,
                offset: 0,
                data,
            });
        }
        b1.push(Command::SetTarget {
            color: rt_2,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: commands::ArenaRange::EMPTY,
        });
        b1.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
        b1.push(make_draw(mat_tex));
        b1.push(Command::EndFrame);
        renderer.execute(b1);

        let c1 = renderer
            .resources
            .materials
            .get(&mat_tex)
            .and_then(|m| m.srp_cache[0].as_deref())
            .expect("mat_tex should populate srp_cache on default texture");
        assert!(!c1.any_render_target);
        assert!(c1.can_cross_batch);

        // 2. Bind render target rt_1 to _TestGlobalTex and draw mat_tex again into rt_2.
        //    SrpMaterialCache must NOT inherit stale any_render_target=false from fast_texture_bgs.
        let mut b2 = CommandBatch::new();
        b2.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 0,
            fixed_game_view: false,
        });
        b2.push(Command::SrpBatching(true));
        b2.push(Command::Global(
            PropName::from("_TestGlobalTex"),
            owned::PropertyValue::Texture {
                handle: rt_1,
                st: [1.0, 1.0, 0.0, 0.0],
            },
        ));
        b2.push(Command::SetTarget {
            color: rt_2,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: commands::ArenaRange::EMPTY,
        });
        b2.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
        b2.push(make_draw(mat_tex));
        b2.push(Command::EndFrame);
        renderer.execute(b2);

        let c2 = renderer
            .resources
            .materials
            .get(&mat_tex)
            .and_then(|m| m.srp_cache[0].as_deref())
            .expect("mat_tex should update srp_cache when sampling rt_1");
        assert!(
            c2.any_render_target,
            "sampling a render target must mark srp_cache.any_render_target = true"
        );
        let gen_before = c2.target_generation;

        // 3. Render into rt_1 (bumping target_generation), then redraw mat_tex into rt_2.
        //    The cache entry must miss on target_generation mismatch and refresh its target_generation.
        let mut b3 = CommandBatch::new();
        b3.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 0,
            fixed_game_view: false,
        });
        b3.push(Command::SrpBatching(true));
        b3.push(Command::SetTarget {
            color: rt_1,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: commands::ArenaRange::EMPTY,
        });
        b3.push(Command::Clear {
            flags: 1,
            color: [0.2, 0.4, 0.6, 1.0],
            depth: 1.0,
            stencil: 0,
        });
        b3.push(Command::SetTarget {
            color: rt_2,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: commands::ArenaRange::EMPTY,
        });
        b3.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
        b3.push(make_draw(mat_tex));
        b3.push(Command::EndFrame);
        renderer.execute(b3);

        let c3 = renderer
            .resources
            .materials
            .get(&mat_tex)
            .and_then(|m| m.srp_cache[0].as_deref())
            .expect("mat_tex should retain srp_cache after rt_1 update");
        assert!(c3.any_render_target);
        assert!(
            c3.target_generation > gen_before,
            "target_generation must advance and invalidate/refresh the RT-sampling srp_cache entry"
        );

        // 4. Buffer metadata control: mat_buf_global seeds fast_buffer_bgs with [buf_1].
        //    mat_buf_local has its own material buffer property (buf_2) and must NOT inherit
        //    mat_buf_global's fast_buffer_bgs entry or set can_cross_batch = true.
        let mut b4 = CommandBatch::new();
        b4.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 0,
            fixed_game_view: false,
        });
        b4.push(Command::SrpBatching(true));
        b4.push(Command::Global(
            PropName::from("_TestBuf"),
            owned::PropertyValue::Buffer(buf_1),
        ));
        b4.push(Command::SetTarget {
            color: rt_2,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: commands::ArenaRange::EMPTY,
        });
        b4.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
        b4.push(make_draw(mat_buf_global));
        b4.push(make_draw(mat_buf_local));
        b4.push(Command::EndFrame);
        renderer.execute(b4);

        let cg = renderer
            .resources
            .materials
            .get(&mat_buf_global)
            .and_then(|m| m.srp_cache[0].as_deref())
            .expect("mat_buf_global should cache");
        assert!(cg.can_cross_batch);
        assert_eq!(&*cg.bound_buffer_handles, &[buf_1]);

        let cl = renderer
            .resources
            .materials
            .get(&mat_buf_local)
            .and_then(|m| m.srp_cache[0].as_deref())
            .expect("mat_buf_local should cache");
        assert!(
            !cl.can_cross_batch,
            "material with its own buffer property must not inherit global fast_buffer_bgs for cross-batch reuse"
        );
        assert!(cl.bound_buffer_handles.is_empty());
    }

    #[test]
    fn coalesce_empty_clear_passes_folds_mrt_clears_and_respects_order() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let make_rt = |handle: u64, renderer: &mut UnityRenderer| {
            renderer.apply(Upload::UploadTexture(
                handle,
                owned::Texture {
                    width: 8,
                    height: 8,
                    layers: 1,
                    mip_count: 1,
                    format: 0,
                    render_target: true,
                    depth_bits: 24,
                    samples: 1,
                    ..Default::default()
                },
            ));
        };
        make_rt(501, &mut renderer);
        make_rt(502, &mut renderer);
        make_rt(503, &mut renderer);

        let t0 = Arc::new(renderer.resolve_target(501, 0, 0, 0).unwrap());
        let t1 = Arc::new(renderer.resolve_target(502, 0, 0, 0).unwrap());
        let t2 = Arc::new(renderer.resolve_target(503, 0, 0, 0).unwrap());

        let mut mrt = (*t0).clone();
        mrt.extra = vec![
            ExtraColor {
                color: t1.color.clone().unwrap(),
                depth_slice: None,
                resolve: None,
                format: t1.format.unwrap(),
                alpha_one: false,
                texture: t1.texture.clone(),
                auto_mips: false,
                defer_mips: None,
                packed: 0,
                native_packed: wgpu::MetalPackedFormat::None,
            },
            ExtraColor {
                color: t2.color.clone().unwrap(),
                depth_slice: None,
                resolve: None,
                format: t2.format.unwrap(),
                alpha_one: false,
                texture: t2.texture.clone(),
                auto_mips: false,
                defer_mips: None,
                packed: 0,
                native_packed: wgpu::MetalPackedFormat::None,
            },
        ];
        mrt.refresh_cached_formats();
        let mrt = Arc::new(mrt);

        let mut clear0 = renderer.new_pass(t0.clone());
        clear0.color_load = wgpu::LoadOp::Clear(wgpu::Color {
            r: 0.1,
            g: 0.2,
            b: 0.3,
            a: 1.0,
        });
        let mut clear1 = renderer.new_pass(t1.clone());
        clear1.color_load = wgpu::LoadOp::Clear(wgpu::Color {
            r: 0.4,
            g: 0.5,
            b: 0.6,
            a: 1.0,
        });
        let mut clear2 = renderer.new_pass(t2.clone());
        clear2.color_load = wgpu::LoadOp::Clear(wgpu::Color {
            r: 0.7,
            g: 0.8,
            b: 0.9,
            a: 1.0,
        });
        let draw_pass = renderer.new_pass(mrt.clone());

        // 1. All 3 empty single-RT clear passes fold into the immediately following 3-MRT pass.
        let mut ops = vec![
            Op::Pass(clear0),
            Op::Pass(clear1),
            Op::Pass(clear2),
            Op::Pass(draw_pass),
        ];
        UnityRenderer::coalesce_empty_clear_passes(&mut ops);
        assert_eq!(
            ops.len(),
            1,
            "all 3 empty clear passes should fold into the MRT pass"
        );
        let Op::Pass(folded) = &ops[0] else {
            panic!("expected Op::Pass");
        };
        assert_eq!(
            folded.color_load,
            wgpu::LoadOp::Clear(wgpu::Color {
                r: 0.1,
                g: 0.2,
                b: 0.3,
                a: 1.0,
            })
        );
        assert_eq!(folded.extra_color_loads.len(), 2);
        assert_eq!(
            folded.extra_color_loads[0],
            wgpu::LoadOp::Clear(wgpu::Color {
                r: 0.4,
                g: 0.5,
                b: 0.6,
                a: 1.0,
            })
        );
        assert_eq!(
            folded.extra_color_loads[1],
            wgpu::LoadOp::Clear(wgpu::Color {
                r: 0.7,
                g: 0.8,
                b: 0.9,
                a: 1.0,
            })
        );

        // 2. Ordering control: an earlier clear of `t0` (red) must NOT leapfrog a kept clear of
        //    `t0` + mismatched depth `t1.depth` (blue) into a following pass on `t0` + `t0.depth`.
        let mut first_red = renderer.new_pass(t0.clone());
        first_red.color_load = wgpu::LoadOp::Clear(wgpu::Color::RED);
        let mut t0_with_t1_depth = (*t0).clone();
        t0_with_t1_depth.depth = t1.depth.clone();
        let mut mid_blue = renderer.new_pass(Arc::new(t0_with_t1_depth));
        mid_blue.color_load = wgpu::LoadOp::Clear(wgpu::Color::BLUE);
        mid_blue.depth_clear = Some((1.0, 0));
        let final_pass = renderer.new_pass(t0.clone());

        let mut ops2 = vec![
            Op::Pass(first_red),
            Op::Pass(mid_blue),
            Op::Pass(final_pass),
        ];
        UnityRenderer::coalesce_empty_clear_passes(&mut ops2);
        assert_eq!(
            ops2.len(),
            3,
            "red clear must not leapfrog kept blue clear on the same color attachment"
        );
        let Op::Pass(final_p) = &ops2[2] else {
            panic!("expected Op::Pass");
        };
        assert_eq!(final_p.color_load, wgpu::LoadOp::Load);
    }

    #[test]
    fn stencil_only_clear_marks_depth_copy_dirty() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        renderer.apply(Upload::UploadTexture(
            601,
            owned::Texture {
                width: 8,
                height: 8,
                layers: 1,
                mip_count: 1,
                format: 0,
                render_target: true,
                depth_bits: 24,
                samples: 1,
                ..Default::default()
            },
        ));
        assert!(renderer.depth_element_view(601).is_some());
        renderer
            .resources
            .textures
            .get_mut(&601)
            .unwrap()
            .depth_copy_dirty = false;

        renderer.execute(
            vec![
                Command::SetTarget {
                    color: 601,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Clear {
                    flags: commands::clear::STENCIL,
                    color: [0.0; 4],
                    depth: 0.25,
                    stencil: 1,
                },
            ]
            .into(),
        );
        assert!(
            renderer
                .resources
                .textures
                .get(&601)
                .is_some_and(|t| t.depth_copy_dirty),
            "stencil-only clear also clears depth in encode_frame and must mark depth_copy_dirty"
        );
    }

    #[test]
    fn indirect_args_cache_evicts_on_buffer_release_and_recreate() {
        let Some((mut renderer, _gpu_lock)) = test_renderer() else {
            return;
        };
        let handle = 777u64;
        renderer.create_buffer(handle, 64, 0);
        let (slot_a, off_a) = renderer.batch.indirect_args.slot(&renderer.gpu.device);
        let key = (handle, 0, 0, true, false, true);
        renderer
            .batch
            .indirect_args
            .cache
            .insert(key, (slot_a, off_a));
        assert!(renderer.batch.indirect_args.cache.contains_key(&key));

        // Releasing and recreating the same handle within a single deferred submission must evict
        // the old cache entry so the recreated buffer (which restarts at revision 0) never reuses
        // stale sanitized arguments.
        renderer.release_buffer(handle);
        assert!(
            !renderer.batch.indirect_args.cache.contains_key(&key),
            "release_buffer must evict cached indirect args slots for the released handle"
        );
        renderer.create_buffer(handle, 64, 0);
        assert!(
            !renderer.batch.indirect_args.cache.contains_key(&key),
            "recreating a buffer at the same handle must not hit a prior indirect args slot"
        );
    }

    #[test]
    fn warn_key_deduplicates_typed_keys_without_collisions() {
        let mut warned: rustc_hash::FxHashSet<WarnKey> = Default::default();
        let mut count = 0usize;
        let mut record = |key: WarnKey| -> usize {
            if warned.insert(key) {
                count += 1;
            }
            count
        };

        assert_eq!(record(WarnKey::One(WarnKind::MeshMissing, 42)), 1);
        assert_eq!(record(WarnKey::One(WarnKind::MeshMissing, 42)), 1);

        // Distinct kind with same handle must not collide.
        assert_eq!(record(WarnKey::One(WarnKind::MaterialMissing, 42)), 2);

        // Distinct submesh with same mesh handle must not collide.
        assert_eq!(record(WarnKey::Two(WarnKind::SubmeshRange, 42, 1)), 3);
        assert_eq!(record(WarnKey::Two(WarnKind::SubmeshRange, 42, 2)), 4);
        assert_eq!(record(WarnKey::Two(WarnKind::SubmeshRange, 42, 1)), 4);

        // Named keys deduplicate by interned PropName.
        let shader = PropName::intern("Test/WarnShader");
        assert_eq!(
            record(WarnKey::Named(WarnKind::ShaderPassError, 0, shader)),
            5
        );
        assert_eq!(
            record(WarnKey::Named(WarnKind::ShaderPassError, 0, shader)),
            5
        );
        assert_eq!(
            record(WarnKey::Named(WarnKind::ShaderPassMissing, 0, shader)),
            6
        );
    }

    #[test]
    fn keyword_set_scratch_lookup_is_order_independent_and_reuses_ids() {
        let mut keywords: Vec<PropName> = Vec::new();
        let mut scratch: Vec<PropName> = Vec::new();
        let mut sets: rustc_hash::FxHashMap<Vec<PropName>, u32> = Default::default();
        let mut apply = |name: PropName, on: bool| -> u32 {
            let present = keywords.iter().position(|k| *k == name);
            match (present, on) {
                (None, true) => keywords.push(name),
                (Some(i), false) => {
                    keywords.remove(i);
                }
                _ => {}
            }
            scratch.clear();
            scratch.extend_from_slice(&keywords);
            scratch.sort_unstable();
            if let Some(&id) = sets.get(scratch.as_slice()) {
                id
            } else {
                let next = sets.len() as u32 + 1;
                sets.insert(scratch.clone(), next);
                next
            }
        };

        let a = PropName::intern("_KW_A");
        let b = PropName::intern("_KW_B");
        let id_a = apply(a, true);
        let id_ab = apply(b, true);
        let id_b = apply(a, false);
        let id_ba = apply(a, true);
        assert_eq!(id_ab, id_ba, "A+B and B+A must resolve to the same set id");
        assert_ne!(id_a, id_b);
        assert_ne!(id_a, id_ab);
        assert_eq!(sets.len(), 3);
    }

    #[test]
    fn async_shader_queue_dedup_placeholder_ready_swap_blit_sync_and_shutdown() {
        let _gpu_lock = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::PRIMARY,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Ok(adapter) =
            crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::HighPerformance,
                ..Default::default()
            }))
        else {
            return;
        };
        let Ok((device, queue)) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
        else {
            return;
        };
        let tmp_dir =
            std::env::temp_dir().join(format!("unbound-async-shader-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp_dir);
        std::fs::create_dir_all(&tmp_dir).unwrap();
        let write_solid_shader = |file: &str, name: &str, rgba: &str| {
            std::fs::write(
                tmp_dir.join(file),
                format!(
                    r#"Shader "{name}" {{
    SubShader {{
        Pass {{
            Cull Off
            ZTest Always
            ZWrite Off
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            struct appdata {{ float4 vertex : POSITION; }};
            struct v2f {{ float4 pos : SV_POSITION; }};
            v2f vert(appdata v) {{ v2f o; o.pos = v.vertex; return o; }}
            float4 frag(v2f i) : SV_Target {{ return float4({rgba}); }}
            ENDHLSL
        }}
    }}
}}"#
                ),
            )
            .unwrap();
        };
        write_solid_shader("Red.shader", "Tests/AsyncRed", "1, 0, 0, 1");
        write_solid_shader("Green.shader", "Tests/AsyncGreen", "0, 1, 0, 1");
        write_solid_shader("Blue.shader", "Tests/AsyncBlue", "0, 0, 1, 1");

        let shader_settings = unbound_shaders::Settings {
            unity_version: 6000071,
            device: unbound_compat::GraphicsDevice::Vulkan,
            ..Default::default()
        };
        let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[tmp_dir.clone()]));
        let async_toggle = Arc::new(std::sync::atomic::AtomicBool::new(false));
        let mut compiled = compiled::CompiledPrograms::new(Some(shader_settings.clone()));
        compiled.set_async_enabled_override(Some(Arc::clone(&async_toggle)));
        compiled.set_async_test_delay_ms(80);
        let presented = Arc::new(Mutex::new(None));
        let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
        let mut renderer = UnityRenderer::new(
            adapter,
            device.clone(),
            queue,
            resolver,
            compiled,
            presented,
            conventions,
            false,
            None,
        );

        let mesh_h = 9501u64;
        let mat_red = 9511u64;
        let mat_green = 9512u64;
        let mat_blue = 9513u64;
        let v3 = |x, y, z| crate::protocol::Vector3 { x, y, z };
        // Fullscreen clip-space triangle covering [-1, 1] x [-1, 1].
        renderer.apply(Upload::UploadMesh(
            mesh_h,
            owned::Mesh {
                positions: vec![v3(-1.0, -1.0, 0.0), v3(3.0, -1.0, 0.0), v3(-1.0, 3.0, 0.0)],
                normals: Vec::new(),
                tangents: Vec::new(),
                colors: Vec::new(),
                uv: Default::default(),
                indices: vec![0, 1, 2],
                submeshes: vec![crate::protocol::SubMeshPacket {
                    index_start: 0,
                    index_count: 3,
                    topology: 0,
                    base_vertex: 0,
                }],
            },
        ));
        for (h, name) in [
            (mat_red, "Tests/AsyncRed"),
            (mat_green, "Tests/AsyncGreen"),
            (mat_blue, "Tests/AsyncBlue"),
        ] {
            renderer.apply(Upload::UpdateMaterial(
                h,
                owned::Material {
                    shader: name.into(),
                    ..Default::default()
                },
            ));
        }

        let draw_cmd = |material: u64, pass: i32| {
            Command::Draw(commands::Draw {
                mesh: mesh_h,
                submesh: 0,
                material,
                pass,
                model: IDENTITY,
                color: [1.0; 4],
                tint: commands::DrawTint::None,
                main_texture: 0,
                clip: None,
                flip_winding: false,
                raw_winding: false,
                properties: commands::ArenaRange::EMPTY,
            })
        };
        let render_frame = |r: &mut UnityRenderer, cmds: Vec<Command>| -> [u8; 4] {
            let mut batch = Vec::with_capacity(cmds.len() + 5);
            batch.push(Command::BeginFrame {
                screen_width: 8,
                screen_height: 8,
                color_space: 0,
                fixed_game_view: false,
            });
            batch.push(Command::SetTarget {
                color: 0,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            });
            batch.push(Command::Clear {
                flags: 1 | 2,
                color: [0.0, 0.0, 0.0, 1.0],
                depth: 1.0,
                stencil: 0,
            });
            batch.push(Command::Camera {
                view: IDENTITY,
                projection: IDENTITY,
                clip_planes: Some([0.1, 100.0]),
                flags: 0,
            });
            batch.extend(cmds);
            batch.push(Command::EndFrame);
            r.execute(batch.into());
            let px = r
                .read_pixels(0, [4, 4, 1, 1], false)
                .expect("read back center pixel");
            [px[0], px[1], px[2], px[3]]
        };

        // Control 1: Synchronous mode (`async_enabled == false`) compiles and renders real red
        // immediately on Frame 1 with zero in-flight background jobs.
        let red_px = render_frame(&mut renderer, vec![draw_cmd(mat_red, -1)]);
        assert_eq!(
            red_px,
            [255, 0, 0, 255],
            "sync mode must render real red on frame 1"
        );
        assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);

        // Test 2: Async mode (`async_enabled == true`) deduplicates repeated draws of an
        // uncompiled shader and renders the solid cyan (#00FFFF) placeholder on Frame 1.
        async_toggle.store(true, std::sync::atomic::Ordering::Release);
        let cyan_px = render_frame(
            &mut renderer,
            vec![draw_cmd(mat_green, -1), draw_cmd(mat_green, -1)],
        );
        assert_eq!(
            cyan_px,
            [0, 255, 255, 255],
            "async mode must render cyan placeholder while compiling"
        );
        assert_eq!(
            renderer.shaders.compiled.in_flight_async_count(),
            1,
            "identical variant draws must deduplicate to a single background job"
        );

        // Wait for the background worker to complete, then verify Frame 2 seamlessly swaps
        // from cyan placeholder to the real compiled green shader.
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
        while renderer.shaders.compiled.in_flight_async_count() > 0
            && std::time::Instant::now() < deadline
        {
            renderer.shaders.compiled.drain_async_completions();
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);
        let green_px = render_frame(&mut renderer, vec![draw_cmd(mat_green, -1)]);
        assert_eq!(
            green_px,
            [0, 255, 0, 255],
            "frame after completion must swap seamlessly to real green shader"
        );
        assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);

        // Test 2b: Worker-thread PSO path (`PipelineLookup::Pending -> PipelineReady`) on an
        // already-compiled variant with a new target format, plus canonical-variant deduplication
        // merging prebuilt pipelines when a different raw keyword set resolves to the same variant.
        let green_program = renderer
            .resources
            .materials
            .get(&mat_green)
            .unwrap()
            .resolved
            .passes[0]
            .program
            .clone();
        let main_layout = renderer.shaders.pipelines.texture_layout.clone();
        let green_id = match renderer.shaders.compiled.variant_async(
            &device,
            "Tests/AsyncGreen",
            &green_program,
            &[],
            false,
            &main_layout,
            &[],
            None,
        ) {
            crate::async_shader::VariantLookup::Ready(id) => id,
            other => panic!("expected Tests/AsyncGreen to be ready, got {other:?}"),
        };
        if !renderer.gpu.is_gles {
            let alt_pk = PipelineKey {
                state: Default::default(),
                topology: resources::Topology::Triangles,
                strip_index: None,
                format: Some(wgpu::TextureFormat::Rgba16Float),
                depth: None,
                samples: 1,
                depth_bias: [0, 0],
                extra: [None; 7],
                packed: [wgpu::MetalPackedFormat::None; 8],
            };
            assert!(
                matches!(
                    renderer
                        .shaders
                        .compiled
                        .pipeline_async(&device, green_id, alt_pk),
                    crate::async_shader::PipelineLookup::Pending
                ),
                "new PipelineKey on non-GL backend must compile asynchronously on worker thread"
            );
            assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 1);
            let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
            while renderer.shaders.compiled.in_flight_async_count() > 0
                && std::time::Instant::now() < deadline
            {
                renderer.shaders.compiled.drain_async_completions();
                std::thread::sleep(std::time::Duration::from_millis(5));
            }
            assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);
            assert!(
                matches!(
                    renderer
                        .shaders
                        .compiled
                        .pipeline_async(&device, green_id, alt_pk),
                    crate::async_shader::PipelineLookup::Ready(_)
                ),
                "drained async pipeline must hit cache immediately"
            );

            // Canonical variant collision: an unused global keyword resolves to the same canonical
            // variant ID and must merge its worker-prebuilt pipeline into the existing ProgramGpu.
            let mut canonical_pk = alt_pk;
            canonical_pk.format = Some(wgpu::TextureFormat::Bgra8Unorm);
            let extra_kw = vec!["UNUSED_GLOBAL_KW".to_string()];
            assert_eq!(
                renderer.shaders.compiled.variant_async(
                    &device,
                    "Tests/AsyncGreen",
                    &green_program,
                    &extra_kw,
                    false,
                    &main_layout,
                    &[],
                    Some(canonical_pk),
                ),
                crate::async_shader::VariantLookup::Pending
            );
            let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
            while renderer.shaders.compiled.in_flight_async_count() > 0
                && std::time::Instant::now() < deadline
            {
                renderer.shaders.compiled.drain_async_completions();
                std::thread::sleep(std::time::Duration::from_millis(5));
            }
            assert_eq!(
                renderer.shaders.compiled.variant_async(
                    &device,
                    "Tests/AsyncGreen",
                    &green_program,
                    &extra_kw,
                    false,
                    &main_layout,
                    &[],
                    None,
                ),
                crate::async_shader::VariantLookup::Ready(green_id),
                "canonical variant hit must reuse existing program ID"
            );
            assert!(
                matches!(
                    renderer
                        .shaders
                        .compiled
                        .pipeline_async(&device, green_id, canonical_pk),
                    crate::async_shader::PipelineLookup::Ready(_)
                ),
                "prebuilt pipeline from canonical collision must be merged into existing ProgramGpu"
            );
            assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);
        }

        // Test 2c: OpenGL Core cyan placeholder clip-space transform control.
        let gl_placeholder = crate::async_shader::cyan_placeholder_compiled(false);
        let z01_placeholder = crate::async_shader::cyan_placeholder_compiled(true);
        assert!(
            gl_placeholder.vertex.contains("-clip.y")
                && gl_placeholder
                    .vertex
                    .contains("clip.z * 0.5 + clip.w * 0.5"),
            "OpenGL Core cyan placeholder must apply OpenGL-to-wgpu clip-space transform"
        );
        assert!(
            !z01_placeholder.vertex.contains("-clip.y"),
            "0..1 clip-space cyan placeholder must not apply OpenGL Y-flip"
        );
        let gl_placeholder_id =
            renderer
                .shaders
                .compiled
                .cyan_placeholder(&device, &main_layout, false);
        assert_ne!(
            gl_placeholder_id,
            renderer
                .shaders
                .compiled
                .cyan_placeholder(&device, &main_layout, true)
        );

        // Test 3: Synchronous boundary control — Graphics.Blit (`pass == -4`) compiles
        // synchronously even while async mode is ON so offscreen/blit targets never capture cyan.
        let blue_px = render_frame(&mut renderer, vec![draw_cmd(mat_blue, -4)]);
        assert_eq!(
            blue_px,
            [0, 0, 255, 255],
            "blit draws (pass == -4) must compile synchronously even when async mode is enabled"
        );
        assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);

        // Test 4: Graceful shutdown — dropping a `CompiledPrograms` with an active background
        // compile job cleanly cancels, joins workers, and releases global pending telemetry.
        let pending_before = crate::async_shader_config::pending_count();
        {
            let shutdown_toggle = Arc::new(std::sync::atomic::AtomicBool::new(true));
            let mut drop_compiled = compiled::CompiledPrograms::new(Some(shader_settings));
            drop_compiled.set_async_enabled_override(Some(shutdown_toggle));
            drop_compiled.set_async_test_delay_ms(120);
            let program = renderer.error_program();
            let main_layout = renderer.shaders.pipelines.texture_layout.clone();
            let res = drop_compiled.variant_async(
                &device,
                "Tests/ShutdownDrop",
                &program,
                &[],
                false,
                &main_layout,
                &[],
                None,
            );
            assert_eq!(res, crate::async_shader::VariantLookup::Pending);
            assert!(crate::async_shader_config::pending_count() >= pending_before + 1);
        }
        assert_eq!(
            crate::async_shader_config::pending_count(),
            pending_before,
            "dropping CompiledPrograms must cleanly release pending telemetry count"
        );

        let _ = std::fs::remove_dir_all(&tmp_dir);
    }
}
