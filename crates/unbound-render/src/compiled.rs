//! Compiled programs (by `unbound-shaders`): their modules and pipelines, and each draw's uniform
//! block, filled by name with Unity's built-in variables, the material's properties and global
//! shader properties.
mod bindings;
mod pipeline;
#[cfg(test)]
mod tests;
#[cfg(test)]
mod tests_instancing;
mod uniform_eval;
mod uniform_push;

use bindings::*;
#[cfg(feature = "runtime-shader-compile")]
pub(crate) use pipeline::build_program_gpu;
use pipeline::*;
pub(crate) use pipeline::{PsoBuildInputs, build_render_pipeline_for_program};
pub use uniform_eval::MaterialBlock;
pub(crate) use uniform_eval::inverse;
use uniform_eval::*;
use uniform_push::*;

use crate::dots::ByteWriter;
use crate::pipelines::{
    DRAW_SLOT, OutputKind, PipelineKey, create_pipeline, create_pipeline_native_stages,
};
use crate::protocol::{
    PropName,
    owned::{Material, PropertyValue},
};
use crate::shaderlab::{PropertyDefault, ShaderLab};
use rustc_hash::{FxHashMap as HashMap, FxHashSet as HashSet};
use std::sync::Arc;
#[cfg(feature = "runtime-shader-compile")]
use unbound_shaders::ShaderCompiler;
use unbound_shaders::bundle::PrecompiledShaderIndex;
use unbound_shaders::{Compiled, Program, Scalar, Settings, TextureDim};

#[inline]
#[cfg(not(feature = "desktop"))]
fn gamma_to_linear(c: f32) -> f32 {
    if c <= 0.04045 {
        c / 12.92
    } else if c < 1.0 {
        ((c + 0.055) / 1.055).powf(2.4)
    } else {
        c.powf(2.2)
    }
}

#[cfg(feature = "desktop")]
use unbound_assets::color::gamma_to_linear;

pub(crate) struct ProgramGpu {
    pub(crate) shader: String,
    pub(crate) program: Arc<Compiled>,
    /// Where each of the program's uniforms comes from, decided once (see [`Source`]).
    plan: Vec<Source>,
    /// Precomputed per-binding layout for packing and sharing constant buffers.
    bindings: ProgramBindings,
    /// Interned names for `Compiled::buffers` so draw-time bind group lookups compare `u32` IDs.
    buffer_names: Vec<PropName>,
    pub(crate) vertex: wgpu::ShaderModule,
    pub(crate) fragment: wgpu::ShaderModule,
    /// Native SPIR-V graphics stages for geometry/tessellation shaders (`None` for WGSL passes).
    pub(crate) native_stages: Option<wgpu::NativeGraphicsStages>,
    /// The fragment program without its depth output ([`Depthless`]), made the first time a
    /// target without a depth buffer is drawn with a program that writes the depth.
    pub(crate) depthless: Option<Result<Depthless, String>>,
    uniform_layout: wgpu::BindGroupLayout,
    /// Cached group-0 bind group keyed by `(self.buffer_gen, draws_gen)` so steady-state frames
    /// reuse the bind group without recreating it every submission.
    uniform_group: Option<(u64, u64, wgpu::BindGroup)>,
    pub texture_layout: wgpu::BindGroupLayout,
    /// Group 3: the program's buffers (none without any).
    buffer_layout: Option<wgpu::BindGroupLayout>,
    pub(crate) layout: wgpu::PipelineLayout,
    pub(crate) pipelines: HashMap<PipelineKey, wgpu::RenderPipeline>,
    /// Two-slot MRU cache covering normal and mirrored winding of the active pass without hashing
    /// `PipelineKey` on consecutive draws.
    pub(crate) last_pipelines: [Option<(PipelineKey, wgpu::RenderPipeline)>; 2],
    /// Whether the vertex program reads vertex inputs: one that reads none (built from its
    /// vertex and instance ids) draws without vertex buffers.
    vertex_inputs: bool,
    /// 5-bit `VERTEX_STREAM_*` mask of split vertex streams actually read by the vertex shader.
    pub(crate) vertex_stream_mask: u8,
    /// Whether the program declares `unity_SpriteColor` (a renderer's own color reaches it there,
    /// read or not: URP's shader library declares it for every program).
    sprite_color: bool,
    /// Where it takes a BatchRendererGroup draw's DOTS instancing data.
    dots: super::dots::DotsLayout,
    /// Where it takes hardware GPU instancing arrays (`UnityInstancing_*`, `UnityDrawCallInfo`).
    gpu_instancing: GpuInstancingLayout,
    /// Whether `program.keywords` contains `DOTS_INSTANCING_ON` or `INSTANCING_ON`.
    has_instancing_keyword: bool,
}

/// A fragment program without its depth output: its module, entry point and WGSL.
#[derive(Clone)]
pub(crate) struct Depthless {
    module: wgpu::ShaderModule,
    entry: String,
    wgsl: String,
}

/// The most uniform bindings of a program's cbuffers the renderer binds ([`Compiled::uniform_bindings`]):
/// eight bindings of 64 KB, more than any device's per-stage count leaves room for beside the
/// per-draw uniform on the measured drivers (14 per stage on OpenGL Core, 15 dynamic ones on
/// Vulkan, NVIDIA).
pub const MAX_UNIFORM_BINDINGS: usize = 8;

/// Where each uniform binding of a draw lies in [`CompiledPrograms`]'s frame buffer.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct DrawOffsets {
    pub offsets: [u32; MAX_UNIFORM_BINDINGS],
    pub count: u8,
}

/// A constant buffer bound to a cbuffer's name: its handle, mutation revision, byte offset, and
/// CPU shadow slice.
#[derive(Clone, Copy)]
pub struct ConstantBufferRef<'a> {
    pub handle: u64,
    pub revision: u64,
    pub offset: u32,
    pub bytes: &'a [u8],
}

impl DrawOffsets {
    /// The dynamic offsets of a draw whose uniform bindings lie at `self` and per-draw
    /// uniform at `draw`, in binding order (the first uniform binding, the per-draw uniform,
    /// the others), and how many there are.
    pub fn dynamic_offsets(&self, draw: u32) -> ([u32; MAX_UNIFORM_BINDINGS + 1], usize) {
        dynamic_offsets(&self.offsets[..self.count as usize], draw)
    }
}

/// Cache key for a non-per-draw uniform binding shared across draws within a frame.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
struct SharedBindingKey {
    program_id: u32,
    binding: u8,
    camera_id: u64,
    globals_revision: u64,
    textures_generation: u64,
    main_texture_handle: u64,
    material_key: u64,
    cbuffers_hash: u64,
}

/// An active mapped staging chunk that [`CompiledPrograms`] streams uniform bytes directly into,
/// eliminating the intermediate CPU uniform `Vec<u8>` and second per-frame copy in `encode()`.
struct ActiveMappedChunk {
    // Field drop order matters: `view` is explicitly dropped before `buffer` is unmapped/dropped.
    view: Option<wgpu::BufferViewMut>,
    buffer: wgpu::Buffer,
    size: u64,
    last_used_frame: u64,
    dst_offset: u64,
    written: usize,
}

impl ActiveMappedChunk {
    fn new(buffer: wgpu::Buffer, size: u64, last_used_frame: u64, dst_offset: u64) -> Option<Self> {
        let view = buffer.slice(0..size).get_mapped_range_mut().ok()?;
        Some(Self {
            view: Some(view),
            buffer,
            size,
            last_used_frame,
            dst_offset,
            written: 0,
        })
    }

    #[inline]
    fn remaining(&self) -> usize {
        self.view
            .as_ref()
            .map_or(0, |v| v.len().saturating_sub(self.written))
    }

    fn finish(mut self) -> FinishedMappedChunk {
        let _ = self.view.take();
        self.buffer.unmap();
        FinishedMappedChunk {
            buffer: self.buffer,
            size: self.size,
            last_used_frame: self.last_used_frame,
            dst_offset: self.dst_offset,
            written: self.written as u64,
        }
    }

    fn into_unused(mut self) -> (wgpu::Buffer, u64, u64) {
        let _ = self.view.take();
        (self.buffer, self.size, self.last_used_frame)
    }
}

/// An unmapped staging chunk ready for `copy_buffer_to_buffer` into the frame's uniform buffer.
pub struct FinishedMappedChunk {
    pub buffer: wgpu::Buffer,
    pub size: u64,
    pub last_used_frame: u64,
    pub dst_offset: u64,
    pub written: u64,
}

/// Upload payload produced by [`CompiledPrograms::take_mapped_upload`] for `encode()`.
pub struct CompiledUpload {
    pub chunks: Vec<FinishedMappedChunk>,
    pub unused_mapped: Vec<(wgpu::Buffer, u64, u64)>,
    pub fallback_dst_offset: u64,
    pub has_fallback: bool,
}

/// Write cursor over a per-draw L1-cached staging buffer (flushed once via a single sequential
/// copy into mapped write-combined GPU staging memory on drop) or directly over the fallback CPU
/// `Vec<u8>`.
struct UniformSink<'a> {
    mapped: Option<&'a mut ActiveMappedChunk>,
    scratch: &'a mut Vec<u8>,
    scratch_base: u64,
    data: &'a mut Vec<u8>,
    fallback_dst_offset: u64,
}

impl<'a> UniformSink<'a> {
    #[inline]
    fn new(
        mapped: Option<&'a mut ActiveMappedChunk>,
        scratch: &'a mut Vec<u8>,
        data: &'a mut Vec<u8>,
        fallback_dst_offset: u64,
    ) -> Self {
        scratch.clear();
        let scratch_base = mapped
            .as_ref()
            .map_or(0, |active| active.dst_offset + active.written as u64);
        Self {
            mapped,
            scratch,
            scratch_base,
            data,
            fallback_dst_offset,
        }
    }

    #[inline]
    fn append_zeroes(&mut self, alloc: usize) -> u32 {
        if self.mapped.is_some() {
            let at = self.scratch_base + self.scratch.len() as u64;
            self.scratch.resize(self.scratch.len() + alloc, 0);
            return at as u32;
        }
        let at = self.fallback_dst_offset + self.data.len() as u64;
        self.data.resize(self.data.len() + alloc, 0);
        at as u32
    }

    #[inline]
    fn append_slice(&mut self, src: &[u8]) -> u32 {
        if self.mapped.is_some() {
            let at = self.scratch_base + self.scratch.len() as u64;
            self.scratch.extend_from_slice(src);
            return at as u32;
        }
        let at = self.fallback_dst_offset + self.data.len() as u64;
        self.data.extend_from_slice(src);
        at as u32
    }

    #[inline]
    fn append_slice_padded(&mut self, src: &[u8], alloc: usize) -> u32 {
        if self.mapped.is_some() {
            let at = self.scratch_base + self.scratch.len() as u64;
            let start = self.scratch.len();
            self.scratch.extend_from_slice(src);
            if alloc > src.len() {
                self.scratch.resize(start + alloc, 0);
            }
            return at as u32;
        }
        let at = self.fallback_dst_offset + self.data.len() as u64;
        let start = self.data.len();
        self.data.extend_from_slice(src);
        if alloc > src.len() {
            self.data.resize(start + alloc, 0);
        }
        at as u32
    }

    #[inline]
    fn binding_mut(&mut self, global_offset: u32, len: usize) -> &mut [u8] {
        if self.mapped.is_some() {
            let local = (u64::from(global_offset) - self.scratch_base) as usize;
            &mut self.scratch[local..local + len]
        } else {
            let local = (u64::from(global_offset) - self.fallback_dst_offset) as usize;
            &mut self.data[local..local + len]
        }
    }
}

impl Drop for UniformSink<'_> {
    #[inline]
    fn drop(&mut self) {
        if let Some(active) = self.mapped.as_mut()
            && !self.scratch.is_empty()
        {
            let start = active.written;
            let len = self.scratch.len();
            active
                .view
                .as_mut()
                .expect("active mapped view")
                .slice(start..start + len)
                .copy_from_slice(self.scratch);
            active.written += len;
        }
    }
}

/// Consecutive batches where the GPU uniform buffer must remain over 2x the recent high-water mark
/// before being shrunk back down to the active working set.
const UNIFORM_BUFFER_SHRINK_BATCHES: u64 = 60;
/// Minimum uniform buffer size above which idle shrinking applies (2 MiB).
const UNIFORM_BUFFER_SHRINK_MIN_BYTES: u64 = 2 * 1024 * 1024;
/// Fallback CPU uniform `Vec` capacity threshold above which it is released when mapped streaming
/// is active.
const FALLBACK_DATA_SHRINK_CAP: usize = 256 * 1024;
/// CPU template/override arena capacity threshold above which idle excess capacity is trimmed.
const TEMPLATE_ARENA_SHRINK_CAP: usize = 1024 * 1024;

/// Reusable per-submission uniform data slab, sharing caches, and pass-wide base templates.
#[derive(Default)]
struct UniformCaches {
    /// Fallback/test CPU uniform bytes for the current submission.
    data: Vec<u8>,
    /// Reusable L1-cached staging buffer for one draw's uniforms before a single sequential copy
    /// into write-combined mapped GPU staging memory.
    draw_scratch: Vec<u8>,
    /// Active mapped GPU staging chunk when streaming uniforms directly to staging memory.
    mapped_active: Option<ActiveMappedChunk>,
    /// Completed mapped staging chunks from rollovers in the current submission.
    mapped_finished: Vec<FinishedMappedChunk>,
    /// Unused mapped chunks retained briefly if rollover occurred with zero bytes written.
    mapped_unused: Vec<(wgpu::Buffer, u64, u64)>,
    /// Destination byte offset where `data` starts when spilling past mapped chunks.
    fallback_dst_offset: u64,
    /// Standalone constant buffers already copied into `data` this submission:
    /// `(buffer handle, buffer revision, byte offset, binding size) -> byte offset in data`.
    shared_constants: HashMap<(u64, u64, u32, u32), u32>,
    /// Shared non-per-draw bindings without draw overrides already packed into `data`.
    shared_bindings: HashMap<SharedBindingKey, u32>,
    /// Shared per-draw bindings for identity-model draws without overrides already packed into `data`.
    shared_identity_bindings: HashMap<SharedBindingKey, u32>,
    /// Collision-free cache of non-per-draw bindings with simple scalar/vector/matrix draw
    /// overrides: `(key, arena_start, arena_len, data_offset)`.
    shared_override_bindings: hashbrown::HashTable<(SharedBindingKey, u32, u32, u32)>,
    /// Exact override signature words backing `shared_override_bindings`.
    override_key_arena: Vec<u32>,
    /// Reusable scratch buffer for building one binding's override signature.
    override_sig_scratch: Vec<u32>,
    /// Pass-wide base templates for non-shared bindings (`(start, alloc_len)` in `template_data`).
    binding_templates: HashMap<SharedBindingKey, (u32, u32)>,
    /// Per-binding inline MRU caches avoiding `HashMap` lookups across consecutive draws with
    /// multiple uniform bindings (e.g., camera + material + per-draw cbuffers).
    last_shared_binding: [Option<(SharedBindingKey, u32)>; MAX_UNIFORM_BINDINGS],
    last_identity_binding: [Option<(SharedBindingKey, u32)>; MAX_UNIFORM_BINDINGS],
    last_binding_template: [Option<(SharedBindingKey, u32, u32)>; MAX_UNIFORM_BINDINGS],
    /// CPU-only backing storage for pass-wide base templates (not uploaded to GPU).
    template_data: Vec<u8>,
    /// Shared zeroed `DRAW_SLOT` in `data` for programs without uniform bindings.
    empty_slot: Option<u32>,
    /// Reusable per-draw scratch of `(override_index, OverrideTarget)` populated in one pass.
    override_scratch: Vec<(u32, OverrideTarget)>,
    /// Extra tail bytes required on the GPU uniform buffer so compactly packed standalone DOTS
    /// visibility bindings at the end of the buffer still satisfy `offset + binding_size <= size`.
    max_tail_pad: u64,
    /// Submission-scoped deduplication for standalone `UnityDOTSInstancing_*` metadata bindings
    /// keyed by `(program_id, binding_index, props_start, props_len) -> byte offset`.
    shared_dots_metadata: HashMap<(u32, u8, u32, u32), u32>,
    last_dots_metadata: Option<((u32, u8, u32, u32), u32)>,
    /// Submission-scoped deduplication for mixed identity-model per-draw + DOTS metadata bindings
    /// keyed by `(SharedBindingKey, props_start, props_len) -> byte offset`.
    shared_dots_identity_bindings: HashMap<(SharedBindingKey, u32, u32), u32>,
    last_dots_identity_binding: [Option<((SharedBindingKey, u32, u32), u32)>; MAX_UNIFORM_BINDINGS],
    /// 1-entry cache remembering `(program_id, props_start, props_len, override_mask,
    /// array_override_mask, simple_overrides, any_non_tex_derived)` alongside `override_scratch`
    /// so consecutive draws sharing an immutable `draw.properties` slice skip rescanning.
    last_override_scan: Option<(u32, u32, u32, u8, u8, bool, bool)>,
    /// Per-binding 1-entry MRU cache mapping `(SharedBindingKey, props_start, props_len) -> offset`
    /// for Fast Path 3 shared override bindings, avoiding signature building and hashing on repeats.
    last_override_props: [Option<(SharedBindingKey, u32, u32, u32)>; MAX_UNIFORM_BINDINGS],
}

/// Optional per-draw hints for DOTS instancing uniform packing.
#[derive(Clone, Copy, Debug)]
pub struct DotsPushHint {
    /// Active visibility prefix (`uint4` elements) read by this draw (`4` for indirect draws,
    /// `visible.len().max(4)` for direct draws).
    pub vis_elements: usize,
    /// Submission-scoped `draw.properties` arena range `(start, len)` when the overrides slice
    /// directly aliases that range, enabling standalone DOTS metadata binding deduplication.
    pub props_range: Option<(u32, u32)>,
}

impl UniformCaches {
    #[inline]
    fn total_len(&self) -> u64 {
        if let Some(active) = &self.mapped_active {
            active.dst_offset + active.written as u64
        } else {
            self.fallback_dst_offset + self.data.len() as u64
        }
    }

    /// Clears caches keyed by `CommandBatch::properties` arena ranges (`(start, len)`) when a
    /// new `CommandBatch` resumes into an existing deferred submission whose property arena
    /// restarted at offset 0.
    pub(super) fn clear_batch_props_caches(&mut self) {
        self.shared_dots_metadata.clear();
        self.last_dots_metadata = None;
        self.shared_dots_identity_bindings.clear();
        self.last_dots_identity_binding = [None; MAX_UNIFORM_BINDINGS];
        self.override_scratch.clear();
        self.last_override_scan = None;
        self.last_override_props = [None; MAX_UNIFORM_BINDINGS];
    }

    fn clear(&mut self) {
        self.data.clear();
        if let Some(active) = self.mapped_active.take() {
            let _ = active.into_unused();
        }
        self.mapped_finished.clear();
        self.mapped_unused.clear();
        self.fallback_dst_offset = 0;
        self.shared_constants.clear();
        self.shared_bindings.clear();
        self.shared_identity_bindings.clear();
        self.shared_override_bindings.clear();
        self.override_key_arena.clear();
        self.override_sig_scratch.clear();
        self.binding_templates.clear();
        self.last_shared_binding = [None; MAX_UNIFORM_BINDINGS];
        self.last_identity_binding = [None; MAX_UNIFORM_BINDINGS];
        self.last_binding_template = [None; MAX_UNIFORM_BINDINGS];
        self.template_data.clear();
        self.empty_slot = None;
        self.max_tail_pad = 0;
        self.shared_dots_metadata.clear();
        self.last_dots_metadata = None;
        self.shared_dots_identity_bindings.clear();
        self.last_dots_identity_binding = [None; MAX_UNIFORM_BINDINGS];
        self.override_scratch.clear();
        self.last_override_scan = None;
        self.last_override_props = [None; MAX_UNIFORM_BINDINGS];
    }
}

/// Runtime checks for shaders compiled from trusted project HLSL/ShaderLab sources.
///
/// Disables artificial 64-bit loop-bound counters, guarded integer div/mod wrappers, and unused
/// ray/task/mesh tracking while keeping `bounds_checks: true` so each backend applies its own
/// adapter-verified policy (e.g. Vulkan `wgpu-hal` omits software buffer/image bounds checks only
/// when `robustBufferAccess2`/`robustImageAccess` are enabled, while preserving fixed-array index
/// bounds checks).
pub(crate) fn shader_runtime_checks() -> wgpu::ShaderRuntimeChecks {
    wgpu::ShaderRuntimeChecks {
        bounds_checks: true,
        force_loop_bounding: false,
        ray_query_initialization_tracking: false,
        task_shader_dispatch_tracking: false,
        mesh_shader_primitive_indices_clamp: false,
        int_div_checks: false,
    }
}

/// Compiled programs and this frame's uniform blocks.
pub struct CompiledPrograms {
    #[cfg(feature = "runtime-shader-compile")]
    compiler: Option<ShaderCompiler>,
    /// Un-keyed compiler settings preserved for scoped parallel batch pre-compilation workers.
    #[cfg(feature = "runtime-shader-compile")]
    worker_settings: Option<Settings>,
    precompiled: Option<Arc<PrecompiledShaderIndex>>,
    programs: Vec<ProgramGpu>,
    ids: HashMap<usize, u32>,
    /// Variant cache shared between synchronous and asynchronous compilation paths (raw sorted keywords).
    variant_cache: HashMap<crate::async_shader::VariantKey, u32>,
    /// Canonical variant cache keyed by post-pragma selected keywords so different raw keyword sets
    /// that resolve to the same compiled variant share one `ProgramGpu` and its pipelines.
    canonical_variants: HashMap<crate::async_shader::VariantKey, u32>,
    /// Variants that failed (program, keywords, linear, uav texture formats).
    failed: HashSet<crate::async_shader::VariantKey>,
    /// Pipelines that failed asynchronously for `(program_id, key)` (e.g. output scalar mismatch).
    failed_pipelines: HashMap<(u32, PipelineKey), String>,
    /// Lazily-created built-in cyan placeholder program ID (`(clip_depth_zero_to_one, id)`).
    cyan_placeholder: Option<(bool, u32)>,
    /// Whether the underlying `wgpu::Device` allows creating shader modules and pipelines on
    /// background worker threads (`adapter.get_info().backend != wgpu::Backend::Gl`).
    worker_gpu_create_allowed: bool,
    /// Bounded background worker pool for asynchronous shader and pipeline compilation.
    async_pool: crate::async_shader::AsyncShaderPool,
    caches: UniformCaches,
    /// Dense per-program used flags and list for O(1) push tracking without hashing.
    used_mask: Vec<bool>,
    used_list: Vec<u32>,
    buffer: Option<wgpu::Buffer>,
    /// Monotonic generation incremented whenever `buffer` is allocated, grown, or shrunk.
    buffer_gen: u64,
    /// Last non-zero batch uniform byte length, used to size the next batch's mapped chunk.
    last_batch_bytes: u64,
    /// Recent maximum uniform byte length across the current idle-shrink window.
    recent_max_bytes: u64,
    /// Consecutive submissions where `buffer` exceeded 2x `recent_max_bytes`.
    oversized_batches: u64,
    /// Last `draws_gen` seen by [`Self::prepare_buffers_and_groups`]; when it changes, cached
    /// group-0 bind groups are cleared so no program keeps a stale reference to a replaced
    /// per-draw uniform buffer.
    last_draws_gen: u64,
    /// Cached derived built-ins for the most recent camera/target/time state.
    camera_cache: Option<CachedCamera>,
    next_camera_id: u64,
    /// Tiny placeholder WGSL shader module reused by native SPIR-V geometry/tessellation passes
    /// when calling `create_render_pipeline_native_stages`.
    native_placeholder: Option<wgpu::ShaderModule>,
    /// Persistent Vulkan pipeline cache shared with the active device.
    pipeline_cache: Option<Arc<crate::vulkan_pipeline_cache::VulkanPipelineCache>>,
}

/// What a draw's uniform block is filled from.
#[derive(Clone, Copy)]
pub struct DrawValues<'a, 'buffers> {
    pub model: [f32; 16],
    pub gizmo_draw: bool,
    /// Pipeline-level default `unity_RenderingLayer.x` bitmask (`0` Built-in RP, `1` SRP).
    pub default_rendering_layer: u32,
    pub color: [f32; 4],
    /// `unity_SpriteColor`: a renderer's own color (white for other draws).
    pub sprite_color: [f32; 4],
    pub view: [f32; 16],
    /// The projection as Unity's API has it (OpenGL's convention).
    pub proj: [f32; 16],
    /// The projection the device draws with (`GL.GetGPUProjectionMatrix` for the target):
    /// `UNITY_MATRIX_P` and `UNITY_MATRIX_VP`.
    pub gpu_proj: [f32; 16],
    /// The projection is flipped for the target (`_ProjectionParams.x` -1).
    pub flipped: bool,
    /// The device's depth is reversed (`_ZBufferParams`).
    pub reversed_z: bool,
    /// The camera's matrices (its last setup): the camera built-ins read them, not the current
    /// ones a blit or command buffer set.
    pub camera_view: [f32; 16],
    pub camera_proj: [f32; 16],
    /// Exact `[near, far]` clip planes from the camera when its projection is not custom, avoiding
    /// float32 matrix-inversion cancellation in `_ProjectionParams` and `_ZBufferParams`.
    pub camera_clip_planes: Option<[f32; 2]>,
    /// The target's size in pixels.
    pub screen: [f32; 2],
    pub time: f32,
    pub linear: bool,
    pub material: &'a Material,
    /// The draw's own properties (a MaterialPropertyBlock, per-renderer lights and probes), over
    /// the material's: the last of a name wins.
    pub overrides: &'a [(PropName, PropertyValue)],
    /// A property of the draw's own the program does not take (a renderer's constant it reads
    /// elsewhere): left out wherever `overrides` are read.
    pub hidden: Option<PropName>,
    pub lab: &'a ShaderLab,
    /// Global shader properties (`Shader.SetGlobal*`, lights, ambient).
    pub globals: &'a [(PropName, PropertyValue)],
    /// Where each global property is in `globals`.
    pub globals_index: &'a crate::protocol::owned::NameIndex,
    /// Monotonic revision incremented whenever `globals` changes.
    pub globals_revision: u64,
    /// Monotonic revision incremented whenever any GPU texture is created, resized or removed.
    pub textures_generation: u64,
    /// The draw's resolved `_MainTex` handle (for caching bindings with `_MainTex_ST`/`_TexelSize`).
    pub main_texture_handle: u64,
    /// A texture property's texture size (width, height), when one is bound.
    pub texture_size: &'a dyn Fn(PropName) -> Option<(u32, u32)>,
    /// The constant buffer bound to a cbuffer's name, when one is.
    pub constant_buffer: &'buffers dyn Fn(PropName) -> Option<ConstantBufferRef<'buffers>>,
    /// The draw is this instance of a mesh-instancing call (`MeshInstance`): its scalar
    /// uniforms take this element of the draw's arrays of their name.
    pub instance: Option<u32>,
    /// The instance is one an instance multiplier adds past its call's count: its matrices
    /// and instanced properties read zero (no instance data was written for it).
    pub instance_empty: bool,
    /// One uniform's selected element, over the draw's other values (see [`write_uniform`]).
    pub element: Option<(PropName, &'a PropertyValue)>,
}

impl DrawValues<'_, '_> {
    /// A property of the draw, else of its material.
    pub fn get(&self, name: &str) -> Option<&PropertyValue> {
        if let Some(prop) = PropName::try_get(name) {
            return self.get_prop(prop);
        }
        self.material.get(name)
    }

    /// A property of the draw, else of its material, keyed by interned [`PropName`].
    #[inline]
    pub fn get_prop(&self, name: PropName) -> Option<&PropertyValue> {
        if let Some((n, value)) = self.element
            && n == name
        {
            return Some(value);
        }
        self.override_of_prop(name)
            .or_else(|| self.material.get_prop(name))
    }

    /// Texture property of the draw (a non-texture draw override still hides the material's
    /// texture), else the material's texture property of that name.
    #[inline]
    pub fn get_texture_prop(&self, name: PropName) -> Option<&PropertyValue> {
        if let Some((n, value)) = self.element
            && n == name
        {
            return Some(value);
        }
        self.override_of_prop(name)
            .or_else(|| self.material.get_texture_prop(name))
    }

    /// Uniform value property of the draw, else the material's non-texture/non-buffer property of
    /// that name.
    #[inline]
    pub fn get_value_prop(&self, name: PropName) -> Option<&PropertyValue> {
        if let Some((n, value)) = self.element
            && n == name
        {
            return Some(value);
        }
        self.override_of_prop(name)
            .or_else(|| self.material.get_value_prop(name))
    }

    /// Array property of the draw, else the material's array property of that name.
    #[inline]
    pub fn get_array_prop(&self, name: PropName) -> Option<&PropertyValue> {
        if let Some((n, value)) = self.element
            && n == name
        {
            return Some(value);
        }
        self.override_of_prop(name)
            .or_else(|| self.material.get_array_prop(name))
    }

    /// The draw's own property of a name (the last one).
    #[inline]
    fn override_of_prop(&self, name: PropName) -> Option<&PropertyValue> {
        if self.hidden == Some(name) {
            return None;
        }
        self.overrides
            .iter()
            .rev()
            .find(|(n, _)| *n == name)
            .map(|(_, v)| v)
    }

    /// The draw's own properties the program takes (all but [`DrawValues::hidden`]).
    #[cfg(test)]
    fn taken_overrides(&self) -> impl Iterator<Item = &(PropName, PropertyValue)> {
        let hidden = self.hidden;
        self.overrides
            .iter()
            .filter(move |(n, _)| hidden != Some(*n))
    }
}

/// Element `index` of an array property as the value of one element: a float, vector or matrix
/// (1, 4 or 16 components); none past the array's end.
fn array_element(components: u32, data: &[f32], index: u32) -> Option<PropertyValue> {
    let n = components as usize;
    let start = (index as usize).checked_mul(n)?;
    let e = data.get(start..start.checked_add(n)?)?;
    match n {
        1 => Some(PropertyValue::Float(e[0])),
        4 => Some(PropertyValue::Vector(e.try_into().ok()?)),
        16 => Some(PropertyValue::Matrix(e.try_into().ok()?)),
        _ => None,
    }
}

pub fn view_dimension(dim: TextureDim) -> wgpu::TextureViewDimension {
    match dim {
        TextureDim::D2 => wgpu::TextureViewDimension::D2,
        TextureDim::D2Array => wgpu::TextureViewDimension::D2Array,
        TextureDim::Cube => wgpu::TextureViewDimension::Cube,
        TextureDim::D3 => wgpu::TextureViewDimension::D3,
        TextureDim::CubeArray => wgpu::TextureViewDimension::CubeArray,
    }
}

/// The bind group layout's texel type of a slot's texture.
pub fn sample_type(kind: unbound_shaders::SampleKind) -> wgpu::TextureSampleType {
    use unbound_shaders::SampleKind;
    match kind {
        SampleKind::Float => wgpu::TextureSampleType::Float { filterable: true },
        SampleKind::Sint => wgpu::TextureSampleType::Sint,
        SampleKind::Uint => wgpu::TextureSampleType::Uint,
        SampleKind::Depth => wgpu::TextureSampleType::Depth,
    }
}

impl CompiledPrograms {
    pub fn new(settings: Option<Settings>) -> CompiledPrograms {
        #[cfg(feature = "runtime-shader-compile")]
        let async_settings = settings.clone();
        #[cfg(feature = "runtime-shader-compile")]
        let worker_settings_candidate = settings.clone();
        #[cfg(feature = "runtime-shader-compile")]
        let compiler = settings.and_then(|s| match ShaderCompiler::new(s) {
            Ok(c) => Some(c),
            Err(e) => {
                tracing::warn!("project shaders cannot be compiled: {e:#}");
                None
            }
        });
        #[cfg(feature = "runtime-shader-compile")]
        let worker_settings = compiler.as_ref().and(worker_settings_candidate);
        #[cfg(not(feature = "runtime-shader-compile"))]
        let _ = settings;
        CompiledPrograms {
            #[cfg(feature = "runtime-shader-compile")]
            compiler,
            #[cfg(feature = "runtime-shader-compile")]
            worker_settings,
            precompiled: None,
            programs: Vec::new(),
            ids: HashMap::default(),
            variant_cache: HashMap::default(),
            canonical_variants: HashMap::default(),
            failed: HashSet::default(),
            failed_pipelines: HashMap::default(),
            cyan_placeholder: None,
            worker_gpu_create_allowed: unbound_graphics::current_device()
                != unbound_graphics::GraphicsDevice::OpenGLCore,
            async_pool: crate::async_shader::AsyncShaderPool::new(
                #[cfg(feature = "runtime-shader-compile")]
                async_settings,
            ),
            caches: UniformCaches::default(),
            used_mask: Vec::new(),
            used_list: Vec::new(),
            buffer: None,
            buffer_gen: 0,
            last_batch_bytes: 0,
            recent_max_bytes: 0,
            oversized_batches: 0,
            last_draws_gen: 0,
            camera_cache: None,
            next_camera_id: 1,
            native_placeholder: None,
            pipeline_cache: None,
        }
    }

    pub fn with_pipeline_cache(
        mut self,
        pipeline_cache: Option<Arc<crate::vulkan_pipeline_cache::VulkanPipelineCache>>,
    ) -> Self {
        self.pipeline_cache = pipeline_cache;
        self
    }

    /// Configures whether worker threads may create `wgpu::ShaderModule` / `wgpu::RenderPipeline`
    /// objects directly (`adapter.get_info().backend != wgpu::Backend::Gl`).
    pub fn with_worker_gpu_create(mut self, allowed: bool) -> Self {
        self.worker_gpu_create_allowed = allowed;
        self
    }

    pub fn set_worker_gpu_create_allowed(&mut self, allowed: bool) {
        self.worker_gpu_create_allowed = allowed;
    }

    #[inline]
    pub(crate) fn worker_gpu_create_allowed(&self) -> bool {
        self.worker_gpu_create_allowed
    }

    #[cfg(feature = "runtime-shader-compile")]
    #[inline]
    pub(crate) fn worker_settings(&self) -> Option<&Settings> {
        self.worker_settings.as_ref()
    }

    /// Looks up whether a variant is already compiled (`Some(Ok(id))`), already known to have
    /// failed (`Some(Err(()))`), or cold (`None`).
    #[inline]
    pub(crate) fn variant_lookup_cached(
        &self,
        key: &crate::async_shader::VariantKey,
    ) -> Option<Result<u32, ()>> {
        if let Some(&id) = self.variant_cache.get(key) {
            return Some(Ok(id));
        }
        if self.failed.contains(key) {
            return Some(Err(()));
        }
        None
    }

    /// Returns whether a graphics pipeline for `(id, key)` is already cached or already known
    /// incompatible with the target.
    #[inline]
    pub(crate) fn has_pipeline(&self, id: u32, key: &PipelineKey) -> bool {
        self.programs
            .get(id as usize)
            .is_some_and(|p| p.pipelines.contains_key(key))
            || self.failed_pipelines.contains_key(&(id, *key))
    }

    /// Attaches a host-precompiled shader bundle (`shaders.ushader`) for zero-compiler mobile
    /// lookups (checked before any runtime compiler).
    pub fn with_precompiled(mut self, precompiled: Arc<PrecompiledShaderIndex>) -> Self {
        self.precompiled = Some(precompiled);
        self
    }

    pub fn precompiled(&self) -> Option<&Arc<PrecompiledShaderIndex>> {
        self.precompiled.as_ref()
    }

    /// Enumerate source keyword choices through the same compiler used for ordinary draws.
    pub fn warmup_variants(
        &mut self,
        program: &Program,
        linear: bool,
    ) -> Result<unbound_shaders::KeywordVariants, String> {
        #[cfg(feature = "runtime-shader-compile")]
        {
            let compiler = self
                .compiler
                .as_mut()
                .ok_or("shader compiler is unavailable")?;
            compiler
                .pragmas(program, linear)
                .map(|p| p.variants())
                .map_err(|e| format!("{e:#}"))
        }
        #[cfg(not(feature = "runtime-shader-compile"))]
        {
            let _ = (program, linear);
            Err("shader compiler is unavailable in precompiled-only builds".to_string())
        }
    }

    /// Diagnostic counts, queried explicitly by the cold shader warm-up probe.
    pub fn prepared_counts(&self, shader: &str) -> (usize, usize) {
        let programs = self
            .programs
            .iter()
            .filter(|p| counted_for(&p.shader, shader));
        programs.fold((0, 0), |(count, pipelines), p| {
            (count + 1, pipelines + p.pipelines.len())
        })
    }

    /// The shader compiler (compute kernels compile through it too); none when shaders cannot
    /// compile on this machine.
    #[cfg(feature = "runtime-shader-compile")]
    pub fn compiler(&mut self) -> Option<&mut ShaderCompiler> {
        self.compiler.as_mut()
    }

    /// Drops compiled shader variants, pipelines, failure caches, and compiler/worker caches so
    /// newly imported or edited `.shader`/`.cginc`/`.hlsl` files recompile cleanly on next draw.
    pub fn invalidate_shaders(&mut self) {
        #[cfg(feature = "runtime-shader-compile")]
        if let Some(compiler) = self.compiler.as_mut() {
            compiler.clear_caches();
        }
        self.async_pool.reset_for_shader_reload();
        self.programs.clear();
        self.ids.clear();
        self.variant_cache.clear();
        self.canonical_variants.clear();
        self.failed.clear();
        self.failed_pipelines.clear();
        self.cyan_placeholder = None;
        self.caches.clear();
        self.used_mask.clear();
        self.used_list.clear();
    }

    pub fn program(&self, id: u32) -> &Arc<Compiled> {
        &self.programs[id as usize].program
    }

    pub fn texture_names(&self, id: u32) -> &[PropName] {
        &self.programs[id as usize].bindings.texture_names
    }

    pub fn buffer_names(&self, id: u32) -> &[PropName] {
        &self.programs[id as usize].buffer_names
    }

    /// Whether program `id`'s vertex program reads vertex inputs (its pipelines bind vertex
    /// buffers).
    pub fn reads_vertex_inputs(&self, id: u32) -> bool {
        self.programs[id as usize].vertex_inputs
    }

    /// 5-bit `VERTEX_STREAM_*` mask of split vertex streams actually read by program `id`.
    pub fn vertex_stream_mask(&self, id: u32) -> u8 {
        self.programs[id as usize].vertex_stream_mask
    }

    /// Whether program `id` declares `unity_SpriteColor`.
    pub fn declares_sprite_color(&self, id: u32) -> bool {
        self.programs[id as usize].sprite_color
    }

    pub fn texture_layout(&self, id: u32) -> &wgpu::BindGroupLayout {
        &self.programs[id as usize].texture_layout
    }

    /// The layout of a program's buffers (group 3), when it has any.
    pub fn buffer_layout(&self, id: u32) -> Option<&wgpu::BindGroupLayout> {
        self.programs[id as usize].buffer_layout.as_ref()
    }

    /// Patch control point count for a tessellation program (`0` for non-tessellated programs).
    pub fn patch_control_points(&self, id: u32) -> u32 {
        self.programs[id as usize]
            .native_stages
            .as_ref()
            .map_or(0, |s| s.patch_control_points)
    }

    /// Input primitive class declared by a geometry-shader program (`None` without a geometry stage).
    pub fn geometry_input(&self, id: u32) -> Option<unbound_shaders::stages::GeometryInput> {
        self.programs[id as usize]
            .program
            .native_stages
            .as_ref()
            .and_then(|s| s.geometry_input)
    }

    /// Programs can prepare before their typed render targets are bound. Target-specific
    /// pipelines wait until a compatible attachment configuration is available.
    pub fn accepts_target(
        &self,
        id: u32,
        first: Option<wgpu::TextureFormat>,
        extra: &[Option<wgpu::TextureFormat>; 7],
    ) -> bool {
        let program = &self.programs[id as usize].program;
        crate::pipelines::output_mismatch(
            first,
            extra,
            program_output_kinds(program, &program.fragment),
        )
        .is_none()
    }
    pub fn begin_frame(&mut self) {
        self.caches.clear();
        for &id in &self.used_list {
            self.used_mask[id as usize] = false;
        }
        self.used_list.clear();
    }

    /// Clears `CommandBatch::properties`-range caches when another `CommandBatch` resumes into an
    /// already-open deferred submission without calling [`Self::begin_frame`].
    pub fn clear_batch_props_caches(&mut self) {
        self.caches.clear_batch_props_caches();
    }

    /// A draw's uniform bindings; returns each binding's offset in this frame's buffer.
    pub fn push(
        &mut self,
        id: u32,
        values: &DrawValues,
        block: Option<&MaterialBlock>,
    ) -> DrawOffsets {
        self.push_with_hints(id, values, block, 0, true, false, None, None)
            .0
    }

    /// Like [`Self::push`], using a non-zero `camera_revision` to skip redundant `CameraInput`
    /// comparisons, `has_constant_buffers` to skip cbuffer lookup callbacks when none are bound,
    /// `allow_identity_cache` to enable identity-model per-draw uniform deduplication on bindings
    /// that are not written post-push, and `dots_hint` for compact visibility allocation and DOTS
    /// metadata binding deduplication. Returns `(offsets, dots_metadata_prewritten)`.
    #[allow(clippy::too_many_arguments)]
    pub fn push_with_hints(
        &mut self,
        id: u32,
        values: &DrawValues,
        block: Option<&MaterialBlock>,
        camera_revision: u64,
        has_constant_buffers: bool,
        allow_identity_cache: bool,
        dots_hint: Option<DotsPushHint>,
        props_range: Option<(u32, u32)>,
    ) -> (DrawOffsets, bool) {
        let idx = id as usize;
        if !self.used_mask[idx] {
            self.used_mask[idx] = true;
            self.used_list.push(id);
        }
        let cam = update_camera_cache(
            &mut self.camera_cache,
            &mut self.next_camera_id,
            values,
            camera_revision,
        );
        let gpu = &self.programs[idx];
        let allow_identity = allow_identity_cache && !gpu.has_instancing_keyword;
        push_program_uniforms_with_hints(
            id,
            &gpu.program,
            &gpu.plan,
            &gpu.bindings,
            &gpu.dots,
            block,
            values,
            cam,
            has_constant_buffers,
            allow_identity,
            dots_hint,
            props_range,
            &mut self.caches,
        )
    }

    /// Whether a program reads DOTS instancing data ([`super::dots::DotsLayout::instanced`]).
    pub fn dots_instanced(&self, id: u32) -> bool {
        self.programs[id as usize].dots.instanced()
    }

    /// Whether a program reads hardware GPU instancing arrays compatible with `flags` and
    /// `count`, and has all used instancing fields supported by [`Self::write_instanced_batch`].
    pub fn gpu_instanced(&self, id: u32, flags: u8, count: u32) -> bool {
        self.programs[id as usize]
            .gpu_instancing
            .supported_for(flags, count)
    }

    /// Writes a hardware GPU instanced batch's per-instance matrices, optional per-instance
    /// lightmap ST / LOD fade, draw-shared instanced builtins, and replicated custom instanced
    /// properties directly into the uniform bindings pushed at `offsets`.
    pub fn write_instanced_batch(
        &mut self,
        id: u32,
        offsets: &DrawOffsets,
        batch: &crate::commands::InstancedBatch,
        floats: &[f32],
        values: &DrawValues,
    ) {
        let gpu = &self.programs[id as usize];
        if let Some(active) = self.caches.mapped_active.as_mut() {
            let base = active.dst_offset as usize;
            let mut slice = active.view.as_mut().expect("active mapped view").slice(..);
            write_instanced_batch_to(
                &gpu.program,
                &gpu.plan,
                &gpu.bindings,
                &gpu.gpu_instancing,
                batch,
                floats,
                values,
                &mut slice,
                |logical| {
                    gpu.bindings
                        .map_offset(offsets, logical)
                        .and_then(|g| g.checked_sub(base))
                },
            );
        } else {
            let base = self.caches.fallback_dst_offset as usize;
            write_instanced_batch_to(
                &gpu.program,
                &gpu.plan,
                &gpu.bindings,
                &gpu.gpu_instancing,
                batch,
                floats,
                values,
                &mut self.caches.data[..],
                |logical| {
                    gpu.bindings
                        .map_offset(offsets, logical)
                        .and_then(|g| g.checked_sub(base))
                },
            );
        }
    }

    /// Ensures an active mapped staging chunk has room for one draw of `id`, acquiring or rolling
    /// over through `acquire` as needed. Falls back cleanly to CPU `caches.data` if `acquire`
    /// returns `None` or mapping fails.
    pub fn ensure_mapped_chunk(
        &mut self,
        id: u32,
        mut acquire: impl FnMut(u64) -> Option<(wgpu::Buffer, u64, u64)>,
    ) {
        if !self.caches.data.is_empty() {
            return;
        }
        let need = self.programs[id as usize].bindings.max_draw_bytes;
        if let Some(active) = &self.caches.mapped_active
            && active.remaining() >= need
        {
            return;
        }
        let next_dst = if let Some(active) = self.caches.mapped_active.take() {
            if active.written > 0 {
                let end = active.dst_offset + active.written as u64;
                self.caches.mapped_finished.push(active.finish());
                end
            } else {
                let dst = active.dst_offset;
                self.caches.mapped_unused.push(active.into_unused());
                dst
            }
        } else {
            self.caches.fallback_dst_offset
        };
        let want = if next_dst == 0 {
            let with_headroom = self
                .last_batch_bytes
                .saturating_add(self.last_batch_bytes >> 3);
            (need as u64).max(with_headroom)
        } else {
            (need as u64).saturating_mul(8).max(256 * 1024)
        };
        if let Some((buf, size, frame)) = acquire(want) {
            if let Some(active) = ActiveMappedChunk::new(buf, size, frame, next_dst) {
                self.caches.mapped_active = Some(active);
                return;
            }
        }
        // Fallback: spill remaining bytes of this batch to CPU `caches.data`.
        self.caches.fallback_dst_offset = next_dst;
    }

    /// Finalizes any active mapped staging chunks for `encode()` and returns them along with any
    /// unused mapped chunks and fallback CPU slice metadata.
    pub fn take_mapped_upload(&mut self) -> CompiledUpload {
        let total = self.caches.total_len();
        if total > 0 {
            self.last_batch_bytes = total;
        }
        let mut chunks = std::mem::take(&mut self.caches.mapped_finished);
        let mut unused_mapped = std::mem::take(&mut self.caches.mapped_unused);
        if let Some(active) = self.caches.mapped_active.take() {
            if active.written > 0 {
                chunks.push(active.finish());
            } else {
                unused_mapped.push(active.into_unused());
            }
        }
        let has_fallback = !self.caches.data.is_empty();
        if !has_fallback && self.caches.data.capacity() > FALLBACK_DATA_SHRINK_CAP {
            self.caches.data = Vec::new();
        }
        if self.caches.template_data.capacity() > TEMPLATE_ARENA_SHRINK_CAP
            && self.caches.template_data.len() * 4 < self.caches.template_data.capacity()
        {
            self.caches
                .template_data
                .shrink_to(self.caches.template_data.len().max(64 * 1024));
        }
        if self.caches.override_key_arena.capacity() > TEMPLATE_ARENA_SHRINK_CAP / 4
            && self.caches.override_key_arena.len() * 4 < self.caches.override_key_arena.capacity()
        {
            self.caches
                .override_key_arena
                .shrink_to(self.caches.override_key_arena.len().max(16 * 1024));
        }
        CompiledUpload {
            chunks,
            unused_mapped,
            fallback_dst_offset: self.caches.fallback_dst_offset,
            has_fallback,
        }
    }

    /// Writes a BatchRendererGroup draw's DOTS instancing data into the uniform bindings pushed at
    /// `offsets` ([`super::dots::write_mapped`]). Returns the batch buffer's window to copy into
    /// the frame's uniform buffer, in uniform buffer mode ([`super::dots::window_mapped`]): the
    /// destination byte offset, the buffer's byte offset and the bytes.
    #[allow(clippy::too_many_arguments)]
    pub fn write_dots(
        &mut self,
        id: u32,
        offsets: &DrawOffsets,
        draw: &crate::commands::DotsDraw,
        visible: &[u32],
        overrides: &[(PropName, PropertyValue)],
        buffer_size: u64,
        metadata_prewritten: bool,
    ) -> Option<(u64, u64, u64)> {
        let gpu = &self.programs[id as usize];
        let skip_metadata = metadata_prewritten;
        if let Some(active) = self.caches.mapped_active.as_mut() {
            let base = active.dst_offset as usize;
            let mut slice = active.view.as_mut().expect("active mapped view").slice(..);
            super::dots::write_mapped_to(
                &gpu.dots,
                draw,
                visible,
                overrides,
                skip_metadata,
                &mut slice,
                |logical| {
                    gpu.bindings
                        .map_offset(offsets, logical)
                        .and_then(|g| g.checked_sub(base))
                },
            );
        } else {
            let base = self.caches.fallback_dst_offset as usize;
            super::dots::write_mapped_to(
                &gpu.dots,
                draw,
                visible,
                overrides,
                skip_metadata,
                &mut self.caches.data[..],
                |logical| {
                    gpu.bindings
                        .map_offset(offsets, logical)
                        .and_then(|g| g.checked_sub(base))
                },
            );
        }
        super::dots::window_mapped(&gpu.dots, draw, buffer_size, |logical| {
            gpu.bindings.map_offset(offsets, logical)
        })
    }

    /// The frame's uniform buffer, once [`Self::upload`] has made it.
    pub fn uniform_buffer(&self) -> Option<&wgpu::Buffer> {
        self.buffer.as_ref()
    }

    /// The part of a program's uniform block a material decides, made once per material: the
    /// material's values and the shader's defaults; the rest is filled per draw.
    pub fn material_block(
        &self,
        id: u32,
        material: &Material,
        lab: &ShaderLab,
        linear: bool,
    ) -> MaterialBlock {
        let gpu = &self.programs[id as usize];
        material_block(
            &gpu.program,
            &gpu.plan,
            &gpu.bindings,
            material,
            lab,
            linear,
        )
    }

    /// The uniform values a draw gets, by name (`UNBOUND_TRACE_UNIFORMS` tracing).
    pub fn describe(&self, id: u32, values: &DrawValues) -> String {
        let gpu = &self.programs[id as usize];
        let program = &gpu.program;
        program
            .uniforms
            .iter()
            .enumerate()
            .zip(&gpu.plan)
            .map(|((i, u), source)| {
                match value(
                    gpu.bindings.uniform_names[i],
                    gpu.bindings.uniform_tex_base[i],
                    *source,
                    values,
                    &gpu.bindings.texture_names,
                ) {
                    Some(v) if u.count == 1 => format!(
                        "{}={:?}",
                        u.name,
                        &v.as_slice()[..(u.rows * u.columns).min(16) as usize]
                    ),
                    Some(_) => format!("{}=[array]", u.name),
                    None => format!("{}=-", u.name),
                }
            })
            .collect::<Vec<_>>()
            .join(" ")
    }

    /// Whether any program was pushed into the current batch.
    pub fn has_used(&self) -> bool {
        !self.used_list.is_empty()
    }

    /// Packed fallback CPU uniform bytes accumulated for the current batch.
    pub fn data_bytes(&self) -> &[u8] {
        &self.caches.data
    }

    /// Total packed uniform bytes accumulated for the current batch (mapped + fallback).
    pub fn total_data_len(&self) -> u64 {
        self.caches.total_len()
    }

    /// Ensures the uniform buffer is large enough for the current batch and every used program
    /// has a cached group-0 bind group bound to the current uniform and per-draw buffers.
    /// Returns the uniform buffer to upload [`Self::data_bytes`] into.
    pub fn prepare_buffers_and_groups(
        &mut self,
        device: &wgpu::Device,
        draws: &wgpu::Buffer,
        draws_gen: u64,
        draw_size: u64,
    ) -> Option<&wgpu::Buffer> {
        if self.used_list.is_empty() {
            return None;
        }
        let bytes = self
            .caches
            .total_len()
            .saturating_add(self.caches.max_tail_pad)
            .max(DRAW_SLOT);
        let max_size = device.limits().max_buffer_size;
        let mut invalidated = draws_gen != self.last_draws_gen;
        let should_shrink = self.buffer.as_ref().is_some_and(|b| {
            let sz = b.size();
            if sz > UNIFORM_BUFFER_SHRINK_MIN_BYTES && sz > bytes.saturating_mul(2) {
                self.recent_max_bytes = self.recent_max_bytes.max(bytes);
                self.oversized_batches += 1;
                if self.oversized_batches >= UNIFORM_BUFFER_SHRINK_BATCHES {
                    self.oversized_batches = 0;
                    return true;
                }
            } else {
                self.oversized_batches = 0;
                self.recent_max_bytes = 0;
            }
            false
        });
        if self.buffer.as_ref().is_none_or(|b| b.size() < bytes) || should_shrink {
            let target_bytes = if should_shrink {
                self.recent_max_bytes.max(bytes)
            } else {
                bytes
            };
            let alloc_size = super::executor::staging::rounded_buffer_size(
                target_bytes,
                DRAW_SLOT * 64,
                max_size,
            );
            self.buffer = Some(device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("unbound program uniforms"),
                size: alloc_size,
                usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
                mapped_at_creation: false,
            }));
            self.buffer_gen = self.buffer_gen.wrapping_add(1).max(1);
            self.oversized_batches = 0;
            self.recent_max_bytes = 0;
            invalidated = true;
        }
        if invalidated {
            self.last_draws_gen = draws_gen;
            for gpu in &mut self.programs {
                gpu.uniform_group = None;
            }
        }
        let buffer = self.buffer.as_ref().unwrap();
        let range = |size: u64| {
            wgpu::BindingResource::Buffer(wgpu::BufferBinding {
                buffer,
                offset: 0,
                size: wgpu::BufferSize::new(size),
            })
        };
        let buffer_gen = self.buffer_gen;
        let mut entries = Vec::with_capacity(MAX_UNIFORM_BINDINGS + 1);
        for &id in &self.used_list {
            let gpu = &mut self.programs[id as usize];
            if matches!(
                &gpu.uniform_group,
                Some((bg_gen, d_gen, _)) if *bg_gen == buffer_gen && *d_gen == draws_gen
            ) {
                continue;
            }
            let bindings = &gpu.program.uniform_bindings;
            // A program without cbuffers binds a minimal range.
            let first = bindings.first().map_or(16, |b| b.size.max(16));
            entries.clear();
            entries.push(wgpu::BindGroupEntry {
                binding: 0,
                resource: range(first as u64),
            });
            entries.push(wgpu::BindGroupEntry {
                binding: 1,
                resource: wgpu::BindingResource::Buffer(wgpu::BufferBinding {
                    buffer: draws,
                    offset: 0,
                    size: wgpu::BufferSize::new(draw_size),
                }),
            });
            for (k, b) in bindings.iter().enumerate().skip(1) {
                entries.push(wgpu::BindGroupEntry {
                    binding: k as u32 + 1,
                    resource: range(b.size as u64),
                });
            }
            let group = device.create_bind_group(&wgpu::BindGroupDescriptor {
                label: Some("unbound program uniforms"),
                layout: &gpu.uniform_layout,
                entries: &entries,
            });
            gpu.uniform_group = Some((buffer_gen, draws_gen, group));
        }
        self.buffer.as_ref()
    }

    /// The cached group-0 uniform bind group of program `id` prepared by [`Self::upload`].
    pub fn uniform_group(&self, id: u32) -> Option<&wgpu::BindGroup> {
        self.programs
            .get(id as usize)
            .and_then(|gpu| gpu.uniform_group.as_ref())
            .map(|(_, _, group)| group)
    }
}
