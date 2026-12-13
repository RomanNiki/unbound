//! Compiled programs (by `unbound-shaders`): their modules and pipelines, and each draw's uniform
//! block, filled by name with Unity's built-in variables, the material's properties and global
//! shader properties.
use super::dots::ByteWriter;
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

/// Per-binding metadata precomputed once per compiled program for packing draw uniforms and
/// sharing both standalone bound constant buffers and pass-wide/global bindings across draws.
struct BindingPlan {
    /// Byte offset of this binding in the program's logical uniform layout.
    offset: u32,
    /// Byte size of this binding.
    size: u32,
    /// If this binding holds exactly one cbuffer starting at `offset` and is not written per draw
    /// by DOTS instancing, its interned name so a constant buffer bound to it can be shared across
    /// draws.
    standalone_block: Option<PropName>,
    /// Indices into `Compiled::blocks` lying in this binding.
    blocks: Vec<u32>,
    /// Indices into `Compiled::uniforms` that are arrays (`stride > 0`) lying in this binding.
    arrays: Vec<u32>,
    /// True if any uniform in this binding varies per draw (per-draw builtins, instanced
    /// properties, per-draw derived values, or DOTS instancing blocks).
    has_per_draw_builtin: bool,
    /// True if this binding holds per-draw DOTS data (`UnityInstancingDOTS_InstanceVisibility` or
    /// `unity_DOTSInstanceData`) that varies per draw and must never be shared across draws.
    has_per_draw_dots: bool,
    /// True if this binding contains any `UnityDOTSInstancing_*` metadata block or metadata
    /// uniform (shareable across draws sharing identical `(SharedBindingKey, props_range)`).
    has_dots_metadata: bool,
    /// True if this binding holds solely `UnityInstancingDOTS_InstanceVisibility` and no other
    /// uniforms, allowing compact per-draw allocation sized to the active visibility prefix.
    is_standalone_dots_visibility: bool,
    /// True if this binding holds solely a `UnityDOTSInstancing_*` metadata cbuffer and only
    /// scalar DOTS metadata uniforms, allowing submission-scoped deduplication by property range.
    is_standalone_dots_metadata: bool,
    /// True if any uniform in this binding depends on camera/projection/screen/time state.
    has_camera_builtin: bool,
    /// True if any uniform in this binding derives `_TexelSize` (depends on texture sizes).
    has_texel_size: bool,
    /// True if any uniform in this binding derives `_MainTex_ST` or `_MainTex_TexelSize`.
    has_main_tex_derived: bool,
    /// Unique stripped texture names for `_ST` / `_TexelSize` uniforms in this binding.
    tex_derived_bases: Vec<Box<str>>,
}

/// Per-property override metadata precomputed once per compiled program so each draw override
/// resolves its affected binding mask, direct uniform target, and `_ST`/`_TexelSize` derived
/// uniform indices in a single integer-ID hash lookup without string formatting.
#[derive(Clone, Copy, Debug)]
struct OverrideTarget {
    /// Bitmask of uniform bindings affected by an override of this property name.
    binding_mask: u8,
    /// Bitmask of uniform bindings where this property name targets an array uniform (`stride > 0`).
    array_binding_mask: u8,
    /// Index into `Compiled::uniforms` for a direct read non-array uniform (`u32::MAX` if none).
    direct_uniform: u32,
    /// Index into `Compiled::uniforms` for a read `<name>_ST` uniform (`u32::MAX` if none).
    tex_st_uniform: u32,
    /// Index into `Compiled::uniforms` for a read `<name>_TexelSize` uniform (`u32::MAX` if none).
    tex_size_uniform: u32,
}

impl OverrideTarget {
    #[inline]
    fn is_tex_derived_base(self) -> bool {
        self.tex_st_uniform != u32::MAX || self.tex_size_uniform != u32::MAX
    }
}

/// How a program's uniforms and cbuffers map onto its uniform bindings.
struct ProgramBindings {
    bindings: Vec<BindingPlan>,
    /// Interned name for each entry of `Compiled::uniforms`.
    uniform_names: Vec<PropName>,
    /// Interned stripped texture base name for `_ST` / `_TexelSize` uniforms (`PropName::EMPTY` otherwise).
    uniform_tex_base: Vec<PropName>,
    /// Interned name for each entry of `Compiled::blocks`.
    block_names: Vec<PropName>,
    /// Interned name for each entry of `Compiled::textures`.
    texture_names: Vec<PropName>,
    /// By uniform index: which binding it lies in.
    uniform_binding: Vec<u8>,
    /// By uniform index: byte offset relative to its binding's start.
    uniform_local_offset: Vec<u32>,
    /// Single-lookup override resolution table keyed by interned read uniform name and by stripped
    /// `_ST`/`_TexelSize` texture base name.
    override_targets: rustc_hash::FxHashMap<PropName, OverrideTarget>,
    /// Dense `PropName::id()` lookup into `override_list` (`u16::MAX` = absent) for O(1) non-hashed
    /// lookup on the hot draw path; falls back to `override_targets` only if an ID exceeds the table.
    override_dense: Box<[u16]>,
    override_list: Box<[OverrideTarget]>,
    /// 512-bit prefilter over `override_targets` keys (`PropName::id() & 511`) so per-draw
    /// overrides not declared by this program are rejected without touching the hash table.
    override_bits: [u64; 8],
    /// Upper-bound byte allocation for one draw of this program (sum of aligned binding sizes).
    max_draw_bytes: usize,
    /// True when every DOTS metadata uniform in this program resides in a binding with
    /// `is_standalone_dots_metadata == true`.
    all_dots_metadata_standalone: bool,
    /// True when every DOTS metadata uniform in this program resides in a binding `<
    /// MAX_UNIFORM_BINDINGS` without `has_per_draw_dots`, so all metadata can be prewritten and
    /// cached during `push_program_uniforms_with_hints`.
    all_dots_metadata_cacheable: bool,
    /// Bitmask of uniform bindings (`< MAX_UNIFORM_BINDINGS`) containing DOTS metadata uniforms.
    dots_metadata_mask: u8,
}

impl ProgramBindings {
    fn of(program: &Compiled, plan: &[Source]) -> ProgramBindings {
        let mut bindings: Vec<BindingPlan> = if !program.uniform_bindings.is_empty() {
            program
                .uniform_bindings
                .iter()
                .map(|b| BindingPlan {
                    offset: b.offset,
                    size: b.size,
                    standalone_block: None,
                    blocks: Vec::new(),
                    arrays: Vec::new(),
                    has_per_draw_builtin: false,
                    has_per_draw_dots: false,
                    has_dots_metadata: false,
                    is_standalone_dots_visibility: false,
                    is_standalone_dots_metadata: false,
                    has_camera_builtin: false,
                    has_texel_size: false,
                    has_main_tex_derived: false,
                    tex_derived_bases: Vec::new(),
                })
                .collect()
        } else if program.uniform_size > 0 {
            vec![BindingPlan {
                offset: 0,
                size: program.uniform_size,
                standalone_block: None,
                blocks: Vec::new(),
                arrays: Vec::new(),
                has_per_draw_builtin: false,
                has_per_draw_dots: false,
                has_dots_metadata: false,
                is_standalone_dots_visibility: false,
                is_standalone_dots_metadata: false,
                has_camera_builtin: false,
                has_texel_size: false,
                has_main_tex_derived: false,
                tex_derived_bases: Vec::new(),
            }]
        } else {
            Vec::new()
        };

        let binding_for = |bindings: &[BindingPlan], offset: u32| -> Option<usize> {
            bindings
                .iter()
                .position(|b| offset >= b.offset && offset < b.offset + b.size)
        };

        let block_names: Vec<PropName> = program
            .blocks
            .iter()
            .map(|b| PropName::intern(&b.name))
            .collect();
        for (i, block) in program.blocks.iter().enumerate() {
            if let Some(k) = binding_for(&bindings, block.offset) {
                bindings[k].blocks.push(i as u32);
                if super::dots::DotsLayout::is_metadata_block(&block.name) {
                    bindings[k].has_per_draw_builtin = true;
                    bindings[k].has_dots_metadata = true;
                } else if super::dots::DotsLayout::uses_block(&block.name) {
                    bindings[k].has_per_draw_builtin = true;
                    bindings[k].has_per_draw_dots = true;
                } else if GpuInstancingLayout::uses_block(&block.name) {
                    bindings[k].has_per_draw_builtin = true;
                }
            }
        }
        for b in &mut bindings {
            if b.blocks.len() == 1 {
                let bi = b.blocks[0] as usize;
                let block = &program.blocks[bi];
                if block.offset == b.offset
                    && !super::dots::DotsLayout::uses_block(&block.name)
                    && !GpuInstancingLayout::uses_block(&block.name)
                {
                    b.standalone_block = Some(block_names[bi]);
                }
            }
        }

        let uniform_names: Vec<PropName> = program
            .uniforms
            .iter()
            .map(|u| PropName::intern(&u.name))
            .collect();
        let uniform_tex_base: Vec<PropName> = program
            .uniforms
            .iter()
            .map(|u| {
                u.name
                    .strip_suffix("_ST")
                    .or_else(|| u.name.strip_suffix("_TexelSize"))
                    .map(PropName::intern)
                    .unwrap_or(PropName::EMPTY)
            })
            .collect();
        let texture_names: Vec<PropName> = program
            .textures
            .iter()
            .map(|t| PropName::intern(t))
            .collect();
        let mut uniform_binding = Vec::with_capacity(program.uniforms.len());
        let mut uniform_local_offset = Vec::with_capacity(program.uniforms.len());
        let mut override_targets: rustc_hash::FxHashMap<PropName, OverrideTarget> =
            Default::default();
        for (i, u) in program.uniforms.iter().enumerate() {
            let prop = uniform_names[i];
            let k = binding_for(&bindings, u.offset).unwrap_or(0);
            let local = bindings
                .get(k)
                .map_or(u.offset, |b| u.offset.saturating_sub(b.offset));
            uniform_binding.push(k as u8);
            uniform_local_offset.push(local);
            if u.unread {
                if let Some(entry) = override_targets.get_mut(&prop) {
                    entry.direct_uniform = u32::MAX;
                }
                let base_prop = uniform_tex_base[i];
                if base_prop != PropName::EMPTY
                    && let Some(entry) = override_targets.get_mut(&base_prop)
                {
                    if u.name.ends_with("_ST") {
                        entry.tex_st_uniform = u32::MAX;
                    } else {
                        entry.tex_size_uniform = u32::MAX;
                    }
                }
                continue;
            }
            let bit = if k < MAX_UNIFORM_BINDINGS {
                1u8 << k
            } else {
                0
            };
            let direct = if u.count == 1 && u.stride == 0 {
                i as u32
            } else {
                u32::MAX
            };
            let entry = override_targets.entry(prop).or_insert(OverrideTarget {
                binding_mask: 0,
                array_binding_mask: 0,
                direct_uniform: u32::MAX,
                tex_st_uniform: u32::MAX,
                tex_size_uniform: u32::MAX,
            });
            entry.binding_mask |= bit;
            if u.stride > 0 {
                entry.array_binding_mask |= bit;
            }
            entry.direct_uniform = direct;
            if let Some(b) = bindings.get_mut(k) {
                if u.stride > 0 {
                    b.arrays.push(i as u32);
                }
                if let Some(source) = plan.get(i) {
                    match source {
                        Source::Builtin { which, .. } => {
                            if which.is_per_draw() {
                                b.has_per_draw_builtin = true;
                            } else {
                                b.has_camera_builtin = true;
                            }
                        }
                        Source::Named => {}
                    }
                }
                if u.name == SPRITE_COLOR || program.instanced_properties.contains(&u.name) {
                    b.has_per_draw_builtin = true;
                }
                if super::dots::DotsLayout::is_metadata_uniform(&u.name) {
                    b.has_per_draw_builtin = true;
                    b.has_dots_metadata = true;
                }
                if let Some(base) = u
                    .name
                    .strip_suffix("_ST")
                    .or_else(|| u.name.strip_suffix("_TexelSize"))
                {
                    let is_texel_size = u.name.ends_with("_TexelSize");
                    if is_texel_size {
                        b.has_texel_size = true;
                    }
                    if base == "_MainTex" {
                        b.has_main_tex_derived = true;
                    }
                    if !b
                        .tex_derived_bases
                        .iter()
                        .any(|existing| &**existing == base)
                    {
                        b.tex_derived_bases.push(base.into());
                    }
                    let base_entry =
                        override_targets
                            .entry(uniform_tex_base[i])
                            .or_insert(OverrideTarget {
                                binding_mask: 0,
                                array_binding_mask: 0,
                                direct_uniform: u32::MAX,
                                tex_st_uniform: u32::MAX,
                                tex_size_uniform: u32::MAX,
                            });
                    base_entry.binding_mask |= bit;
                    if is_texel_size {
                        base_entry.tex_size_uniform = i as u32;
                    } else {
                        base_entry.tex_st_uniform = i as u32;
                    }
                }
            }
        }

        let mut override_bits = [0u64; 8];
        let mut max_dense_id = 0usize;
        for &prop in override_targets.keys() {
            let id = prop.id() as usize;
            let bidx = id & 511;
            override_bits[bidx >> 6] |= 1u64 << (bidx & 63);
            if id < 8192 {
                max_dense_id = max_dense_id.max(id + 1);
            }
        }
        let mut override_list = Vec::with_capacity(override_targets.len());
        let mut override_dense = vec![u16::MAX; max_dense_id];
        if override_targets.len() < u16::MAX as usize {
            for (&prop, &target) in &override_targets {
                let id = prop.id() as usize;
                if id < override_dense.len() {
                    let idx = override_list.len() as u16;
                    override_list.push(target);
                    override_dense[id] = idx;
                }
            }
        } else {
            override_dense.clear();
        }

        for (k, b) in bindings.iter_mut().enumerate() {
            if b.blocks.len() == 1 {
                let bi = b.blocks[0] as usize;
                let block = &program.blocks[bi];
                if block.offset == b.offset && block.size == b.size {
                    if super::dots::DotsLayout::is_visibility_block(&block.name)
                        && program.uniforms.iter().enumerate().all(|(i, u)| {
                            uniform_binding[i] as usize != k
                                || u.name == "unity_DOTSVisibleInstances"
                        })
                    {
                        b.is_standalone_dots_visibility = true;
                    } else if super::dots::DotsLayout::is_metadata_block(&block.name)
                        && program.uniforms.iter().enumerate().all(|(i, u)| {
                            uniform_binding[i] as usize != k
                                || (u.count == 1
                                    && u.rows * u.columns == 1
                                    && super::dots::DotsLayout::is_metadata_uniform(&u.name))
                        })
                    {
                        b.is_standalone_dots_metadata = true;
                    }
                }
            }
        }
        let all_dots_metadata_standalone = program.uniforms.iter().enumerate().all(|(i, u)| {
            if u.count == 1
                && u.rows * u.columns == 1
                && super::dots::DotsLayout::is_metadata_uniform(&u.name)
            {
                bindings
                    .get(uniform_binding[i] as usize)
                    .is_some_and(|b| b.is_standalone_dots_metadata)
            } else {
                true
            }
        });
        let mut dots_metadata_mask = 0u8;
        for (k, b) in bindings.iter().enumerate() {
            if b.has_dots_metadata && k < MAX_UNIFORM_BINDINGS {
                dots_metadata_mask |= 1u8 << k;
            }
        }
        let all_dots_metadata_cacheable = program.uniforms.iter().enumerate().all(|(i, u)| {
            if u.count == 1
                && u.rows * u.columns == 1
                && super::dots::DotsLayout::is_metadata_uniform(&u.name)
            {
                let k = uniform_binding[i] as usize;
                k < MAX_UNIFORM_BINDINGS && bindings.get(k).is_some_and(|b| !b.has_per_draw_dots)
            } else {
                true
            }
        });

        let max_draw_bytes = bindings
            .iter()
            .map(|b| binding_alloc_size(b.size))
            .sum::<usize>()
            .max(DRAW_SLOT as usize);

        ProgramBindings {
            bindings,
            uniform_names,
            uniform_tex_base,
            block_names,
            texture_names,
            uniform_binding,
            uniform_local_offset,
            override_targets,
            override_dense: override_dense.into_boxed_slice(),
            override_list: override_list.into_boxed_slice(),
            override_bits,
            max_draw_bytes,
            all_dots_metadata_standalone,
            all_dots_metadata_cacheable,
            dots_metadata_mask,
        }
    }

    #[inline]
    fn find_override(&self, prop: PropName) -> Option<OverrideTarget> {
        let id = prop.id() as usize;
        if let Some(&slot) = self.override_dense.get(id) {
            if slot != u16::MAX {
                return Some(self.override_list[slot as usize]);
            }
            return None;
        }
        self.override_targets.get(&prop).copied()
    }

    fn map_offset(&self, offsets: &DrawOffsets, logical: u32) -> Option<usize> {
        let (k, b) = self
            .bindings
            .iter()
            .enumerate()
            .find(|(_, b)| logical >= b.offset && logical < b.offset + b.size)?;
        Some(offsets.offsets[k] as usize + (logical - b.offset) as usize)
    }
}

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

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum GpuInstancingFieldKind {
    ObjectToWorld,
    WorldToObject,
    LightmapST,
    LightmapIndex,
    DynamicLightmapST,
    LodFade,
    RenderingLayer,
    ShAr,
    ShAg,
    ShAb,
    ShBr,
    ShBg,
    ShBb,
    ShC,
    ProbesOcclusion,
    PrevObjectToWorld,
    PrevWorldToObject,
    TerrainPatchInstanceData,
    /// User/material `UNITY_DEFINE_INSTANCED_PROP` inside `UnityInstancing_*`: uniform index in `Compiled::uniforms`.
    CustomProp(usize),
}

#[derive(Debug, Clone, Copy)]
struct GpuInstancingField {
    offset: u32,
    stride: u32,
    count: u32,
    kind: GpuInstancingFieldKind,
}

/// Precomputed layout of hardware GPU instancing arrays (`INSTANCING_ON` + `GPU_INSTANCING_BATCH`).
#[derive(Debug, Default)]
struct GpuInstancingLayout {
    base_instance_id_offset: Option<u32>,
    instance_count_offset: Option<u32>,
    fields: Vec<GpuInstancingField>,
    max_count: u32,
    has_object_to_world: bool,
    has_terrain_patch_data: bool,
    has_unsupported_field: bool,
}

impl GpuInstancingLayout {
    fn uses_block(name: &str) -> bool {
        name == "UnityDrawCallInfo" || name.starts_with("UnityInstancing_")
    }

    fn supported_for(&self, flags: u8, count: u32) -> bool {
        if self.has_unsupported_field || count == 0 || count > self.max_count {
            return false;
        }
        if flags & crate::commands::INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA != 0 {
            self.has_terrain_patch_data
        } else {
            self.has_object_to_world
        }
    }

    fn of(program: &Compiled) -> Self {
        let mut layout = Self {
            max_count: u32::MAX,
            ..Self::default()
        };
        let inst_blocks: Vec<(u32, u32)> = program
            .blocks
            .iter()
            .filter(|b| b.name.starts_with("UnityInstancing_"))
            .map(|b| (b.offset, b.offset.saturating_add(b.size)))
            .collect();
        for (idx, u) in program.uniforms.iter().enumerate() {
            if u.unread {
                continue;
            }
            if u.name == "unity_BaseInstanceID" {
                layout.base_instance_id_offset = Some(u.offset);
                continue;
            }
            if u.name == "unity_InstanceCount" {
                layout.instance_count_offset = Some(u.offset);
                continue;
            }
            // A motion-vector shader that reads scalar `unity_MatrixPreviousM(I)` instead of
            // instanced `unity_PrevObjectToWorldArray` cannot safely share a GPU-instanced batch.
            if (u.name == "unity_MatrixPreviousM" || u.name == "unity_MatrixPreviousMI")
                && (u.count <= 1 || u.stride == 0)
            {
                layout.has_unsupported_field = true;
                continue;
            }
            if u.count <= 1 || u.stride == 0 {
                continue;
            }
            let in_inst = inst_blocks
                .iter()
                .any(|&(s, e)| u.offset >= s && u.offset < e);
            if !in_inst {
                continue;
            }
            if u.rows == 0 || u.columns == 0 {
                layout.has_unsupported_field = true;
                continue;
            }
            let (kind, expected_dims): (GpuInstancingFieldKind, Option<(u32, u32)>) = match u
                .name
                .as_str()
            {
                "unity_ObjectToWorldArray" => {
                    layout.has_object_to_world = true;
                    (GpuInstancingFieldKind::ObjectToWorld, Some((4, 4)))
                }
                "unity_WorldToObjectArray" => (GpuInstancingFieldKind::WorldToObject, Some((4, 4))),
                "unity_LightmapSTArray" => (GpuInstancingFieldKind::LightmapST, Some((4, 1))),
                "unity_LightmapIndexArray" => (GpuInstancingFieldKind::LightmapIndex, Some((4, 1))),
                "unity_DynamicLightmapSTArray" => {
                    (GpuInstancingFieldKind::DynamicLightmapST, Some((4, 1)))
                }
                "unity_LODFadeArray" => (GpuInstancingFieldKind::LodFade, Some((2, 1))),
                "unity_RenderingLayerArray" => {
                    (GpuInstancingFieldKind::RenderingLayer, Some((1, 1)))
                }
                "unity_SHArArray" => (GpuInstancingFieldKind::ShAr, Some((4, 1))),
                "unity_SHAgArray" => (GpuInstancingFieldKind::ShAg, Some((4, 1))),
                "unity_SHAbArray" => (GpuInstancingFieldKind::ShAb, Some((4, 1))),
                "unity_SHBrArray" => (GpuInstancingFieldKind::ShBr, Some((4, 1))),
                "unity_SHBgArray" => (GpuInstancingFieldKind::ShBg, Some((4, 1))),
                "unity_SHBbArray" => (GpuInstancingFieldKind::ShBb, Some((4, 1))),
                "unity_SHCArray" => (GpuInstancingFieldKind::ShC, Some((4, 1))),
                "unity_ProbesOcclusionArray" => {
                    (GpuInstancingFieldKind::ProbesOcclusion, Some((4, 1)))
                }
                "unity_PrevObjectToWorldArray" => {
                    (GpuInstancingFieldKind::PrevObjectToWorld, Some((4, 4)))
                }
                "unity_PrevWorldToObjectArray" => {
                    (GpuInstancingFieldKind::PrevWorldToObject, Some((4, 4)))
                }
                "_TerrainPatchInstanceData" => {
                    layout.has_terrain_patch_data = true;
                    (
                        GpuInstancingFieldKind::TerrainPatchInstanceData,
                        Some((4, 1)),
                    )
                }
                "unity_RendererBounds_MinArray" | "unity_RendererBounds_MaxArray" => {
                    layout.has_unsupported_field = true;
                    continue;
                }
                _ => (GpuInstancingFieldKind::CustomProp(idx), None),
            };
            if let Some((er, ec)) = expected_dims
                && (u.rows != er || u.columns != ec)
            {
                layout.has_unsupported_field = true;
                continue;
            }
            layout.max_count = layout.max_count.min(u.count);
            layout.fields.push(GpuInstancingField {
                offset: u.offset,
                stride: u.stride,
                count: u.count,
                kind,
            });
        }
        if layout.fields.is_empty() {
            layout.max_count = 0;
        }
        layout
    }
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

/// A constant buffer bound to a cbuffer's name: its handle, mutation revision and CPU shadow bytes.
#[derive(Clone, Copy)]
pub struct ConstantBufferRef<'a> {
    pub handle: u64,
    pub revision: u64,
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

/// [`ProgramUniforms::offsets`] of uniform bindings at `bindings` (none: one at 0).
fn dynamic_offsets(bindings: &[u32], draw: u32) -> ([u32; MAX_UNIFORM_BINDINGS + 1], usize) {
    let mut out = [0; MAX_UNIFORM_BINDINGS + 1];
    out[0] = bindings.first().copied().unwrap_or(0);
    out[1] = draw;
    for (k, &base) in bindings.iter().enumerate().skip(1) {
        out[k + 1] = base;
    }
    (out, bindings.len().max(1) + 1)
}

/// Why a device cannot bind a program's uniform bindings: one is larger than a uniform binding
/// may be (naming its cbuffers), or there are more than the device binds beside the per-draw
/// uniform.
fn uniform_bindings_refused(program: &Compiled, limits: &wgpu::Limits) -> Option<String> {
    let max_size = limits.max_uniform_buffer_binding_size;
    for binding in &program.uniform_bindings {
        if u64::from(binding.size) > u64::from(max_size) {
            let end = binding.offset + binding.size;
            let names: Vec<&str> = program
                .blocks
                .iter()
                .filter(|b| b.offset >= binding.offset && b.offset < end)
                .map(|b| b.name.as_str())
                .collect();
            return Some(format!(
                "its cbuffer{} `{}` take{} {} bytes in one uniform buffer, over the device's {max_size}",
                if names.len() == 1 { "" } else { "s" },
                names.join("`, `"),
                if names.len() == 1 { "s" } else { "" },
                binding.size,
            ));
        }
    }
    let count = program.uniform_bindings.len().max(1) as u32 + 1;
    let room = limits
        .max_uniform_buffers_per_shader_stage
        .min(limits.max_dynamic_uniform_buffers_per_pipeline_layout)
        .min(MAX_UNIFORM_BINDINGS as u32 + 1);
    (count > room).then(|| {
        format!(
            "its cbuffers take {} uniform buffers of up to {} bytes with the renderer's per-draw one, over the {room} the device binds",
            count,
            unbound_shaders::UNIFORM_BINDING_BYTES
        )
    })
}

/// The textures (and samplers) of the renderer's main texture group (`main_texture_layout`: one
/// of each, both stages), which the pipeline layout of a program that reads the main texture
/// there (`Compiled::main_texture`) carries beside its own; another program's leaves it out.
const MAIN_TEXTURE_BINDINGS: u32 = 1;
/// The uniform a renderer's own color reaches URP's sprite shaders by (see `DrawValues::sprite_color`).
const SPRITE_COLOR: &str = "unity_SpriteColor";

/// The bindings of each kind the main texture group adds to a program's layout.
fn main_texture_bindings(program: &Compiled) -> u32 {
    match program.main_texture {
        true => MAIN_TEXTURE_BINDINGS,
        false => 0,
    }
}

/// Why a device cannot bind a program's textures: each texture slot, each further variable of a
/// texture (`texture_aliases`), each sampler the program samples through (one per sampler state
/// it uses, however many textures share it: `TextureSlot::sampler`) and the main texture group
/// of a program that reads it are bindings of both stages, over the device's sampled textures
/// or samplers of a stage. A program reads the main group only where it samples the main
/// texture through its own sampler (else the main texture is a slot of its own).
fn texture_bindings_refused(program: &Compiled, limits: &wgpu::Limits) -> Option<String> {
    let textures = (program.textures.len() + program.texture_aliases.len()) as u32
        + main_texture_bindings(program);
    let samplers = program.texture_slots.iter().filter(|s| s.sampler).count() as u32
        + main_texture_bindings(program);
    if textures > limits.max_sampled_textures_per_shader_stage {
        return Some(format!(
            "it binds {textures} textures, over the {} the device binds in a stage",
            limits.max_sampled_textures_per_shader_stage
        ));
    }
    let storage_textures = program.storage_textures.len() as u32;
    if storage_textures > limits.max_storage_textures_per_shader_stage {
        return Some(format!(
            "it binds {storage_textures} storage textures, over the {} the device binds in a stage",
            limits.max_storage_textures_per_shader_stage
        ));
    }
    (samplers > limits.max_samplers_per_shader_stage).then(|| {
        format!(
            "it binds {samplers} samplers, over the {} the device binds in a stage",
            limits.max_samplers_per_shader_stage
        )
    })
}

/// Bitwise camera/target/time inputs for caching derived camera built-ins across draws.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct CameraInput {
    view: [u32; 16],
    proj: [u32; 16],
    gpu_proj: [u32; 16],
    camera_view: [u32; 16],
    camera_proj: [u32; 16],
    camera_clip_planes: Option<[u32; 2]>,
    screen: [u32; 2],
    time: u32,
    flipped: bool,
    reversed_z: bool,
}

impl CameraInput {
    fn from_values(v: &DrawValues) -> Self {
        Self {
            view: v.view.map(f32::to_bits),
            proj: v.proj.map(f32::to_bits),
            gpu_proj: v.gpu_proj.map(f32::to_bits),
            camera_view: v.camera_view.map(f32::to_bits),
            camera_proj: v.camera_proj.map(f32::to_bits),
            camera_clip_planes: v
                .camera_clip_planes
                .map(|[n, f]| [n.to_bits(), f.to_bits()]),
            screen: v.screen.map(f32::to_bits),
            time: v.time.to_bits(),
            flipped: v.flipped,
            reversed_z: v.reversed_z,
        }
    }
}

/// Camera/time/screen derived built-ins computed once per camera state change rather than per draw.
#[derive(Clone, Copy)]
struct CachedCamera {
    input: CameraInput,
    /// Non-zero revision tag from the caller when camera/target/time state hasn't changed.
    revision: u64,
    id: u64,
    view_inv: Mat,
    view_inv_t: Mat,
    matrix_vp: Mat,
    proj_inv: Mat,
    world_to_camera: Mat,
    camera_to_world: Mat,
    camera_pos: [f32; 4],
    projection_params: [f32; 4],
    screen_params: [f32; 4],
    zbuffer_params: [f32; 4],
    ortho_params: [f32; 4],
    time_vec: [f32; 4],
    sin_time: [f32; 4],
    cos_time: [f32; 4],
}

/// `_Time`, `_SinTime` and `_CosTime` of the time `t`. These functions serve the cached camera and
/// the uncached builtin path alike, so both give the same bits: the four sines written out in each
/// place were compiled differently on arm64 macOS and differed in the last bit.
#[inline(never)]
fn time_vector(t: f32) -> [f32; 4] {
    [t / 20.0, t, t * 2.0, t * 3.0]
}

#[inline(never)]
fn sin_time_vector(t: f32) -> [f32; 4] {
    [(t / 8.0).sin(), (t / 4.0).sin(), (t / 2.0).sin(), t.sin()]
}

#[inline(never)]
fn cos_time_vector(t: f32) -> [f32; 4] {
    [(t / 8.0).cos(), (t / 4.0).cos(), (t / 2.0).cos(), t.cos()]
}

impl CachedCamera {
    fn compute(id: u64, input: CameraInput, v: &DrawValues) -> Self {
        let flip_z = [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, -1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let view_inv = inverse(&v.view);
        let view_inv_t = transpose(&view_inv);
        let matrix_vp = mul(&v.gpu_proj, &v.view);
        let proj_inv = inverse(&v.proj);
        let world_to_camera = mul(&flip_z, &v.camera_view);
        let camera_to_world = inverse(&world_to_camera);
        let cam_inv = inverse(&v.camera_view);
        let camera_pos = [cam_inv[12], cam_inv[13], cam_inv[14], 1.0];
        let (near, far, ortho) = effective_clip_planes(&v.camera_proj, v.camera_clip_planes);
        let projection_params = [if v.flipped { -1.0 } else { 1.0 }, near, far, 1.0 / far];
        let [w, h] = v.screen;
        let screen_params = [w, h, 1.0 + 1.0 / w, 1.0 + 1.0 / h];
        let (zx, zy) = if v.reversed_z {
            (far / near - 1.0, 1.0)
        } else {
            (1.0 - far / near, far / near)
        };
        let zbuffer_params = [zx, zy, zx / far, zy / far];
        let ortho_params = [
            1.0 / v.camera_proj[0],
            1.0 / v.camera_proj[5],
            0.0,
            if ortho { 1.0 } else { 0.0 },
        ];
        let (time_vec, sin_time, cos_time) = (
            time_vector(v.time),
            sin_time_vector(v.time),
            cos_time_vector(v.time),
        );
        Self {
            input,
            revision: 0,
            id,
            view_inv,
            view_inv_t,
            matrix_vp,
            proj_inv,
            world_to_camera,
            camera_to_world,
            camera_pos,
            projection_params,
            screen_params,
            zbuffer_params,
            ortho_params,
            time_vec,
            sin_time,
            cos_time,
        }
    }
}

/// Returns a reference to the cached camera built-ins, avoiding 344-byte `CameraInput`
/// construction/comparison and 880-byte `CachedCamera` copies when `camera_revision` matches.
#[inline]
fn update_camera_cache<'a>(
    cache: &'a mut Option<CachedCamera>,
    next_id: &mut u64,
    values: &DrawValues,
    camera_revision: u64,
) -> &'a CachedCamera {
    if camera_revision != 0
        && cache
            .as_ref()
            .is_some_and(|cam| cam.revision == camera_revision)
    {
        return cache.as_ref().unwrap();
    }
    let input = CameraInput::from_values(values);
    if let Some(cam) = cache.as_mut()
        && cam.input == input
    {
        cam.revision = camera_revision;
        return cache.as_ref().unwrap();
    }
    let id = *next_id;
    *next_id = next_id.wrapping_add(1).max(1);
    let mut cam = CachedCamera::compute(id, input, values);
    cam.revision = camera_revision;
    cache.insert(cam)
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
    /// `(buffer handle, buffer revision, binding size) -> byte offset in data`.
    shared_constants: HashMap<(u64, u64, u32), u32>,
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
    /// 1-entry cache remembering `(program_id, props_start, props_len)` when scanning `overrides`
    /// matched zero declared uniform overrides (typical of DOTS batches with metadata-only props).
    last_empty_override: Option<(u32, u32, u32)>,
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
        self.last_empty_override = None;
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

fn layout_entry(binding: u32, ty: wgpu::BindingType) -> wgpu::BindGroupLayoutEntry {
    wgpu::BindGroupLayoutEntry {
        binding,
        visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
        ty,
        count: None,
    }
}

fn program_output_kinds(program: &Compiled, wgsl: &str) -> [Option<OutputKind>; 8] {
    if program.native_stages.is_some() {
        let mut kinds = [None; 8];
        for &(loc, scalar) in &program.native_fragment_output_kinds {
            if (loc as usize) < kinds.len() {
                kinds[loc as usize] = Some(match scalar {
                    Scalar::Int => OutputKind::Sint,
                    Scalar::Uint => OutputKind::Uint,
                    Scalar::Float => OutputKind::Float,
                });
            }
        }
        return kinds;
    }
    crate::pipelines::fragment_output_kinds(wgsl)
}

fn dynamic_uniform() -> wgpu::BindingType {
    wgpu::BindingType::Buffer {
        ty: wgpu::BufferBindingType::Uniform,
        has_dynamic_offset: true,
        min_binding_size: None,
    }
}

/// Builds a [`ProgramGpu`] (bind group layouts, pipeline layout, WGSL/native shader modules, and
/// uniform/instancing metadata) from a compiled shader variant. Shared by synchronous compilation
/// and background async shader worker threads.
pub(crate) fn build_program_gpu(
    device: &wgpu::Device,
    shader: &str,
    program: Arc<Compiled>,
    linear: bool,
    main_texture_layout: &wgpu::BindGroupLayout,
    native_placeholder: &mut Option<wgpu::ShaderModule>,
) -> Result<ProgramGpu, String> {
    let limits = device.limits();
    if let Some(why) = uniform_bindings_refused(&program, &limits)
        .or_else(|| texture_bindings_refused(&program, &limits))
    {
        return Err(why);
    }
    tracing::info!(
        "shader `{shader}`: compiled its program ({}{})",
        if program.keywords.is_empty() {
            "no keywords".to_string()
        } else {
            program.keywords.join(" ")
        },
        if linear { ", linear" } else { "" }
    );
    let runtime_checks = shader_runtime_checks();
    let module = |label: &str, wgsl: &str| {
        // SAFETY: Shaders are compiled from trusted project HLSL/ShaderLab sources by
        // `unbound-shaders`; see `shader_runtime_checks()` for per-backend bounds semantics.
        unsafe {
            device.create_shader_module_trusted(
                wgpu::ShaderModuleDescriptor {
                    label: Some(label),
                    source: wgpu::ShaderSource::Wgsl(wgsl.into()),
                },
                runtime_checks,
            )
        }
    };
    let further = program.uniform_bindings.len().saturating_sub(1);
    let uniform_entries: Vec<_> = (0..2 + further as u32)
        .map(|binding| layout_entry(binding, dynamic_uniform()))
        .collect();
    let uniform_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: Some("unbound program uniforms"),
        entries: &uniform_entries,
    });
    let mut texture_entries = Vec::new();
    let mut slot_textures = Vec::with_capacity(program.textures.len());
    for k in 0..program.textures.len() as u32 {
        let dim = program
            .texture_dims
            .get(k as usize)
            .copied()
            .unwrap_or(TextureDim::D2);
        let slot = program
            .texture_slots
            .get(k as usize)
            .copied()
            .unwrap_or_default();
        let texture = layout_entry(
            2 * k,
            wgpu::BindingType::Texture {
                sample_type: if slot.multisampled
                    && slot.sample == unbound_shaders::SampleKind::Float
                {
                    wgpu::TextureSampleType::Float { filterable: false }
                } else {
                    sample_type(slot.sample)
                },
                view_dimension: view_dimension(dim),
                multisampled: slot.multisampled,
            },
        );
        texture_entries.push(texture);
        slot_textures.push(texture);
        if !slot.sampler {
            continue;
        }
        texture_entries.push(layout_entry(
            2 * k + 1,
            wgpu::BindingType::Sampler(if slot.comparison {
                wgpu::SamplerBindingType::Comparison
            } else if slot.integer() || slot.multisampled {
                wgpu::SamplerBindingType::NonFiltering
            } else {
                wgpu::SamplerBindingType::Filtering
            }),
        ));
    }
    let slots = program.textures.len() as u32;
    for (j, &slot) in program.texture_aliases.iter().enumerate() {
        texture_entries.push(wgpu::BindGroupLayoutEntry {
            binding: 2 * slots + j as u32,
            ..slot_textures[slot as usize]
        });
    }
    let texture_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: Some("unbound program textures"),
        entries: &texture_entries,
    });
    let buffer_layout =
        (!program.buffers.is_empty() || !program.storage_textures.is_empty()).then(|| {
            let mut entries: Vec<_> = program
                .buffers
                .iter()
                .enumerate()
                .map(|(k, b)| wgpu::BindGroupLayoutEntry {
                    binding: k as u32,
                    visibility: if b.read_only {
                        wgpu::ShaderStages::VERTEX_FRAGMENT
                    } else {
                        wgpu::ShaderStages::FRAGMENT
                    },
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Storage {
                            read_only: b.read_only,
                        },
                        has_dynamic_offset: false,
                        min_binding_size: None,
                    },
                    count: None,
                })
                .collect();
            let base = program.buffers.len() as u32;
            for (j, st) in program.storage_textures.iter().enumerate() {
                entries.push(wgpu::BindGroupLayoutEntry {
                    binding: base + j as u32,
                    visibility: wgpu::ShaderStages::FRAGMENT,
                    ty: wgpu::BindingType::StorageTexture {
                        access: if st.write_only {
                            wgpu::StorageTextureAccess::WriteOnly
                        } else {
                            wgpu::StorageTextureAccess::ReadWrite
                        },
                        format: super::executor::compute::wgpu_storage_format(&st.format),
                        view_dimension: view_dimension(st.dim),
                    },
                    count: None,
                });
            }
            device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
                label: Some("unbound program buffers"),
                entries: &entries,
            })
        });
    let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
        label: Some("unbound program"),
        bind_group_layouts: &[
            Some(&uniform_layout),
            Some(&texture_layout),
            program.main_texture.then_some(main_texture_layout),
            buffer_layout.as_ref(),
        ],
        immediate_size: 0,
    });
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let bindings = ProgramBindings::of(&program, &plan);
    let (vertex, fragment, native_stages) = if let Some(ns) = &program.native_stages {
        let placeholder = native_placeholder
            .get_or_insert_with(|| {
                device.create_shader_module(wgpu::ShaderModuleDescriptor {
                    label: Some("unbound native stages placeholder"),
                    source: wgpu::ShaderSource::Wgsl(
                        "@vertex fn vs() -> @builtin(position) vec4<f32> { return vec4<f32>(0.0); }\n\
                         @fragment fn fs() -> @location(0) vec4<f32> { return vec4<f32>(0.0); }\n"
                            .into(),
                    ),
                })
            })
            .clone();
        let to_stage = |s: &unbound_shaders::stages::NativeSpirv| wgpu::NativeSpirvStage {
            words: s.words.clone(),
            entry_point: s.entry_point.clone(),
            gl_binding_remaps: s.gl_binding_remaps.clone(),
        };
        let native = wgpu::NativeGraphicsStages {
            vertex: to_stage(&ns.vertex),
            hull: ns.hull.as_ref().map(to_stage),
            domain: ns.domain.as_ref().map(to_stage),
            geometry: ns.geometry.as_ref().map(to_stage),
            fragment: Some(to_stage(&ns.fragment)),
            patch_control_points: ns.patch_control_points,
            gl_sampler_pairs: ns.gl_sampler_pairs.clone(),
        };
        (placeholder.clone(), placeholder, Some(native))
    } else {
        (
            module(&format!("{shader} (vertex)"), &program.vertex),
            module(&format!("{shader} (fragment)"), &program.fragment),
            None,
        )
    };
    let vertex_stream_mask = crate::pipelines::vertex_stream_mask(
        &program.vertex,
        program.vertex_inputs,
        program.extra_vertex_inputs,
    );
    let has_instancing_keyword = program.keywords.iter().any(|k| k == "INSTANCING_ON");
    Ok(ProgramGpu {
        shader: shader.into(),
        plan,
        bindings,
        buffer_names: program
            .buffers
            .iter()
            .map(|b| PropName::intern(&b.name))
            .collect(),
        vertex_inputs: program.vertex_inputs,
        vertex_stream_mask,
        sprite_color: program.uniforms.iter().any(|u| u.name == SPRITE_COLOR),
        dots: super::dots::DotsLayout::of(&program),
        gpu_instancing: GpuInstancingLayout::of(&program),
        has_instancing_keyword,
        vertex,
        fragment,
        native_stages,
        depthless: None,
        program,
        uniform_layout,
        uniform_group: None,
        texture_layout,
        buffer_layout,
        layout,
        pipelines: HashMap::default(),
        last_pipelines: [None, None],
    })
}

/// Builds a `wgpu::RenderPipeline` for a compiled program and `PipelineKey`, optionally creating
/// a depth-stripped fragment module when drawing into a target without a depth buffer. Shared by
/// synchronous pipeline creation and background async shader workers.
#[allow(clippy::too_many_arguments)]
pub(crate) fn build_render_pipeline_for_program(
    device: &wgpu::Device,
    shader: &str,
    layout: &wgpu::PipelineLayout,
    vertex: &wgpu::ShaderModule,
    fragment_module: &wgpu::ShaderModule,
    program: &Compiled,
    vertex_stream_mask: u8,
    native_stages: Option<&wgpu::NativeGraphicsStages>,
    existing_depthless: Option<&Result<Depthless, String>>,
    key: PipelineKey,
    pipeline_cache: Option<&crate::vulkan_pipeline_cache::VulkanPipelineCache>,
) -> Result<
    (wgpu::RenderPipeline, Option<Result<Depthless, String>>),
    (String, Option<Result<Depthless, String>>),
> {
    if let Some(native) = native_stages {
        let kinds = program_output_kinds(program, &program.fragment);
        if let Some((location, kind, format)) =
            crate::pipelines::output_mismatch(key.format, &key.extra, kinds)
        {
            return Err((
                format!(
                    "its output {location} ({kind:?}) cannot be written into a {format:?} target"
                ),
                None,
            ));
        }
        let pipeline = create_pipeline_native_stages(
            device,
            layout,
            (vertex, "vs"),
            (fragment_module, "fs"),
            key,
            vertex_stream_mask,
            program.native_fragment_outputs,
            native,
            pipeline_cache,
        )
        .ok_or_else(|| {
            (
                "the active graphics backend does not support native geometry/tessellation pipelines"
                    .to_string(),
                None,
            )
        })?;
        return Ok((pipeline, None));
    }
    let mut new_depthless: Option<Result<Depthless, String>> = None;
    if key.depth.is_none()
        && existing_depthless.is_none()
        && crate::pipelines::writes_depth(&program.fragment)
    {
        let device_type = unbound_graphics::current_device();
        new_depthless = Some(if device_type.draws_depth_output_without_depth_buffer() {
            let stripped = if let Some((wgsl, entry)) = &program.fragment_without_depth {
                Ok((wgsl.clone(), entry.clone()))
            } else {
                #[cfg(feature = "runtime-shader-compile")]
                {
                    unbound_shaders::without_depth_output(&program.fragment)
                        .map_err(|e| format!("its depth output cannot be left out: {e:#}"))
                        .and_then(|found| found.ok_or_else(|| "it has no depth output".to_string()))
                }
                #[cfg(not(feature = "runtime-shader-compile"))]
                {
                    Err("depth-stripped fragment variant was not precompiled".to_string())
                }
            };
            stripped.map(|(wgsl, entry)| Depthless {
                // SAFETY: `wgsl` is derived from the program's trusted compiled fragment
                // shader; see `shader_runtime_checks()` for per-backend bounds semantics.
                module: unsafe {
                    device.create_shader_module_trusted(
                        wgpu::ShaderModuleDescriptor {
                            label: Some(&format!("{shader} (fragment, no depth)")),
                            source: wgpu::ShaderSource::Wgsl(wgsl.as_str().into()),
                        },
                        shader_runtime_checks(),
                    )
                },
                entry,
                wgsl,
            })
        } else {
            Err(format!(
                "it writes depth into a target without a depth buffer, for which the {device_type} device makes no pipeline"
            ))
        });
    }
    let active_depthless = existing_depthless.or(new_depthless.as_ref());
    let (fragment, entry, wgsl) = match (active_depthless, key.depth) {
        (Some(depthless), None) => match depthless {
            Ok(d) => (&d.module, d.entry.as_str(), d.wgsl.as_str()),
            Err(why) => return Err((why.clone(), new_depthless)),
        },
        _ => (
            fragment_module,
            program.fragment_entry.as_str(),
            program.fragment.as_str(),
        ),
    };
    let kinds = crate::pipelines::fragment_output_kinds(wgsl);
    if let Some((location, kind, format)) =
        crate::pipelines::output_mismatch(key.format, &key.extra, kinds)
    {
        return Err((
            format!("its output {location} ({kind:?}) cannot be written into a {format:?} target"),
            new_depthless,
        ));
    }
    let pipeline = create_pipeline(
        device,
        layout,
        (vertex, &program.vertex_entry),
        (fragment, entry),
        key,
        vertex_stream_mask,
        crate::pipelines::fragment_outputs(wgsl),
        crate::pipelines::can_omit_fragment_for_depth_only(wgsl),
        pipeline_cache,
    );
    Ok((pipeline, new_depthless))
}

impl CompiledPrograms {
    pub fn new(settings: Option<Settings>) -> CompiledPrograms {
        #[cfg(feature = "runtime-shader-compile")]
        let async_settings = settings.clone();
        #[cfg(feature = "runtime-shader-compile")]
        let compiler = settings.and_then(|s| match ShaderCompiler::new(s) {
            Ok(c) => Some(c),
            Err(e) => {
                tracing::warn!("project shaders cannot be compiled: {e:#}");
                None
            }
        });
        #[cfg(not(feature = "runtime-shader-compile"))]
        let _ = settings;
        CompiledPrograms {
            #[cfg(feature = "runtime-shader-compile")]
            compiler,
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

    /// The variant of a pass's program a material with `keywords` draws with (compiled on first
    /// use), or `None` when it does not compile (the reason is logged once).
    pub fn variant(
        &mut self,
        device: &wgpu::Device,
        shader: &str,
        source: &Program,
        keywords: &[String],
        linear: bool,
        main_texture_layout: &wgpu::BindGroupLayout,
    ) -> Option<u32> {
        self.variant_with_uav_formats(
            device,
            shader,
            source,
            keywords,
            linear,
            main_texture_layout,
            &[],
        )
    }

    /// Like [`variant`], specializing fragment `RWTexture*` storage textures bound to UAV
    /// registers (`register(uN)`) to the bound render texture formats.
    pub fn variant_with_uav_formats(
        &mut self,
        device: &wgpu::Device,
        shader: &str,
        source: &Program,
        keywords: &[String],
        linear: bool,
        main_texture_layout: &wgpu::BindGroupLayout,
        uav_texture_formats: &[(u32, String)],
    ) -> Option<u32> {
        let variant_key =
            crate::async_shader::VariantKey::new(source, keywords, linear, uav_texture_formats);
        if let Some(&id) = self.variant_cache.get(&variant_key) {
            return Some(id);
        }
        if self.failed.contains(&variant_key) {
            return None;
        }
        let program = if let Some(bundle) = self.precompiled.as_ref() {
            match bundle.lookup_graphics(shader, source, keywords, linear, &variant_key.uav_formats)
            {
                Some(p) => p,
                None => {
                    #[cfg(feature = "runtime-shader-compile")]
                    {
                        let compiler = self.compiler.as_mut()?;
                        match compiler.compile_with_uav_formats(
                            source,
                            keywords,
                            linear,
                            &variant_key.uav_formats,
                        ) {
                            Ok(p) => p,
                            Err(e) => {
                                tracing::warn!(
                                    "shader `{shader}` (keywords: {}): a pass does not compile for Unbound, so it draws with the error shader: {e:#}",
                                    if keywords.is_empty() {
                                        "none".to_string()
                                    } else {
                                        keywords.join(" ")
                                    }
                                );
                                self.failed.insert(variant_key);
                                return None;
                            }
                        }
                    }
                    #[cfg(not(feature = "runtime-shader-compile"))]
                    {
                        tracing::warn!(
                            "shader `{shader}` (keywords: {}): no precompiled variant in bundle, so it draws with the error shader",
                            if keywords.is_empty() {
                                "none".to_string()
                            } else {
                                keywords.join(" ")
                            }
                        );
                        self.failed.insert(variant_key);
                        return None;
                    }
                }
            }
        } else {
            #[cfg(feature = "runtime-shader-compile")]
            {
                let compiler = self.compiler.as_mut()?;
                match compiler.compile_with_uav_formats(
                    source,
                    keywords,
                    linear,
                    &variant_key.uav_formats,
                ) {
                    Ok(p) => p,
                    Err(e) => {
                        tracing::warn!(
                            "shader `{shader}` (keywords: {}): a pass does not compile for Unbound, so it draws with the error shader: {e:#}",
                            if keywords.is_empty() {
                                "none".to_string()
                            } else {
                                keywords.join(" ")
                            }
                        );
                        self.failed.insert(variant_key);
                        return None;
                    }
                }
            }
            #[cfg(not(feature = "runtime-shader-compile"))]
            {
                return None;
            }
        };
        let ptr_key = Arc::as_ptr(&program) as usize;
        if let Some(&id) = self.ids.get(&ptr_key) {
            self.variant_cache.insert(variant_key, id);
            return Some(id);
        }
        let canonical_key = crate::async_shader::VariantKey::from_hash(
            variant_key.program_hash,
            &program.keywords,
            linear,
            &variant_key.uav_formats,
        );
        if let Some(&id) = self.canonical_variants.get(&canonical_key) {
            self.ids.insert(ptr_key, id);
            self.variant_cache.insert(variant_key, id);
            return Some(id);
        }
        let gpu = match build_program_gpu(
            device,
            shader,
            program,
            linear,
            main_texture_layout,
            &mut self.native_placeholder,
        ) {
            Ok(gpu) => gpu,
            Err(why) => {
                tracing::warn!(
                    "shader `{shader}` (keywords: {}): a pass cannot be bound on this device, so it draws with the error shader: {why}",
                    if keywords.is_empty() {
                        "none".to_string()
                    } else {
                        keywords.join(" ")
                    }
                );
                self.failed.insert(variant_key);
                return None;
            }
        };
        let id =
            self.install_program_gpu(Some(ptr_key), Some(variant_key), Some(canonical_key), gpu);
        Some(id)
    }

    /// Non-blocking variant lookup when asynchronous shader compilation is enabled.
    ///
    /// Returns [`VariantLookup::Ready`] on cache hit, [`VariantLookup::Failed`] if compilation
    /// previously failed, or enqueues a deduplicated background compile job (including optional
    /// initial [`PipelineKey`] PSO creation on Vulkan/Metal/DX12) and returns
    /// [`VariantLookup::Pending`]. When async compilation is disabled, falls back to synchronous
    /// [`Self::variant_with_uav_formats`].
    #[allow(clippy::too_many_arguments)]
    pub fn variant_async(
        &mut self,
        device: &wgpu::Device,
        shader: &str,
        source: &Program,
        keywords: &[String],
        linear: bool,
        main_texture_layout: &wgpu::BindGroupLayout,
        uav_texture_formats: &[(u32, String)],
        initial_pipeline_key: Option<PipelineKey>,
    ) -> crate::async_shader::VariantLookup {
        self.variant_async_hashed(
            device,
            shader,
            source,
            source.content_hash(),
            keywords,
            linear,
            main_texture_layout,
            uav_texture_formats,
            initial_pipeline_key,
        )
    }

    /// Like [`Self::variant_async`], using a precomputed `program_hash` so repeated pending draws
    /// never clone or re-hash multi-kilobyte HLSL source text on the render thread.
    #[allow(clippy::too_many_arguments)]
    pub fn variant_async_hashed(
        &mut self,
        device: &wgpu::Device,
        shader: &str,
        source: &Program,
        program_hash: [u8; 16],
        keywords: &[String],
        linear: bool,
        main_texture_layout: &wgpu::BindGroupLayout,
        uav_texture_formats: &[(u32, String)],
        initial_pipeline_key: Option<PipelineKey>,
    ) -> crate::async_shader::VariantLookup {
        #[cfg(feature = "runtime-shader-compile")]
        use crate::async_shader::VariantJob;
        use crate::async_shader::{VariantKey, VariantLookup};
        if !self.async_pool.is_enabled() || self.precompiled.is_some() {
            return match self.variant_with_uav_formats(
                device,
                shader,
                source,
                keywords,
                linear,
                main_texture_layout,
                uav_texture_formats,
            ) {
                Some(id) => VariantLookup::Ready(id),
                None => VariantLookup::Failed,
            };
        }
        let variant_key =
            VariantKey::from_hash(program_hash, keywords, linear, uav_texture_formats);
        if let Some(&id) = self.variant_cache.get(&variant_key) {
            return VariantLookup::Ready(id);
        }
        if self.failed.contains(&variant_key) {
            return VariantLookup::Failed;
        }
        if self.async_pool.is_variant_in_flight(&variant_key) {
            return VariantLookup::Pending;
        }
        #[cfg(not(feature = "runtime-shader-compile"))]
        {
            let _ = initial_pipeline_key;
            return VariantLookup::Failed;
        }
        #[cfg(feature = "runtime-shader-compile")]
        {
            if self.compiler.is_none() {
                return VariantLookup::Failed;
            }
            let create_gpu_on_worker = self.worker_gpu_create_allowed;
            self.async_pool.enqueue_variant(VariantJob {
                key: variant_key,
                source: source.clone(),
                shader: shader.to_string(),
                device: device.clone(),
                main_texture_layout: main_texture_layout.clone(),
                initial_pipeline_key: create_gpu_on_worker
                    .then_some(initial_pipeline_key)
                    .flatten(),
                pipeline_cache: self.pipeline_cache.clone(),
                create_gpu_on_worker,
            });
            VariantLookup::Pending
        }
    }

    /// Returns whether asynchronous shader compilation is currently active on this renderer.
    #[inline]
    pub fn async_compilation_enabled(&self) -> bool {
        self.async_pool.is_enabled() && self.precompiled.is_none()
    }

    /// Returns whether any background shader or pipeline compilations are currently in flight.
    #[inline]
    pub fn has_in_flight_async(&self) -> bool {
        self.async_pool.has_in_flight()
    }

    /// Number of background shader/pipeline jobs currently in flight on this renderer.
    #[inline]
    pub fn in_flight_async_count(&self) -> u32 {
        self.async_pool.in_flight_count()
    }

    /// Sets an isolated per-instance async compilation toggle (used by unit tests).
    pub fn set_async_enabled_override(
        &mut self,
        toggle: Option<Arc<std::sync::atomic::AtomicBool>>,
    ) {
        self.async_pool.set_enabled_override(toggle);
    }

    #[cfg(test)]
    pub(crate) fn set_async_test_delay_ms(&self, ms: u64) {
        self.async_pool.set_test_delay_ms(ms);
    }

    /// Drains all completed background shader variant and graphics pipeline jobs non-blockingly,
    /// installing them into the ready maps for immediate use on the current frame.
    pub fn drain_async_completions(&mut self) -> usize {
        if !self.async_pool.has_in_flight() {
            return 0;
        }
        let mut completed = Vec::new();
        let count = self.async_pool.drain(|res| completed.push(res));
        for res in completed {
            match res {
                #[cfg(feature = "runtime-shader-compile")]
                crate::async_shader::AsyncResult::VariantGpuReady { key, gpu } => {
                    if let Some(&existing_id) = self.variant_cache.get(&key) {
                        if let Some(existing_gpu) = self.programs.get_mut(existing_id as usize) {
                            if existing_gpu.depthless.is_none() && gpu.depthless.is_some() {
                                existing_gpu.depthless = gpu.depthless;
                            }
                            for (pk, pipeline) in gpu.pipelines {
                                existing_gpu.pipelines.entry(pk).or_insert(pipeline);
                            }
                        }
                        continue;
                    }
                    let canonical_key = crate::async_shader::VariantKey::from_hash(
                        key.program_hash,
                        &gpu.program.keywords,
                        key.linear,
                        &key.uav_formats,
                    );
                    if let Some(&existing_id) = self.canonical_variants.get(&canonical_key) {
                        self.variant_cache.insert(key, existing_id);
                        if let Some(existing_gpu) = self.programs.get_mut(existing_id as usize) {
                            if existing_gpu.depthless.is_none() && gpu.depthless.is_some() {
                                existing_gpu.depthless = gpu.depthless;
                            }
                            for (pk, pipeline) in gpu.pipelines {
                                existing_gpu.pipelines.entry(pk).or_insert(pipeline);
                            }
                        }
                        continue;
                    }
                    let ptr_key = Arc::as_ptr(&gpu.program) as usize;
                    self.install_program_gpu(Some(ptr_key), Some(key), Some(canonical_key), *gpu);
                }
                #[cfg(feature = "runtime-shader-compile")]
                crate::async_shader::AsyncResult::VariantCompiled {
                    key,
                    shader,
                    program,
                    device,
                    main_texture_layout,
                } => {
                    if self.variant_cache.contains_key(&key) {
                        continue;
                    }
                    let canonical_key = crate::async_shader::VariantKey::from_hash(
                        key.program_hash,
                        &program.keywords,
                        key.linear,
                        &key.uav_formats,
                    );
                    if let Some(&existing_id) = self.canonical_variants.get(&canonical_key) {
                        self.variant_cache.insert(key, existing_id);
                        continue;
                    }
                    let ptr_key = Arc::as_ptr(&program) as usize;
                    if let Some(&id) = self.ids.get(&ptr_key) {
                        self.variant_cache.insert(key, id);
                        self.canonical_variants.insert(canonical_key, id);
                        continue;
                    }
                    match build_program_gpu(
                        &device,
                        &shader,
                        program,
                        key.linear,
                        &main_texture_layout,
                        &mut self.native_placeholder,
                    ) {
                        Ok(gpu) => {
                            self.install_program_gpu(
                                Some(ptr_key),
                                Some(key),
                                Some(canonical_key),
                                gpu,
                            );
                        }
                        Err(why) => {
                            tracing::warn!(
                                "shader `{shader}` (keywords: {}): a pass cannot be bound on this device, so it draws with the error shader: {why}",
                                if key.keywords.is_empty() {
                                    "none".to_string()
                                } else {
                                    key.keywords.join(" ")
                                }
                            );
                            self.failed.insert(key);
                        }
                    }
                }
                #[cfg(feature = "runtime-shader-compile")]
                crate::async_shader::AsyncResult::VariantFailed {
                    key,
                    shader,
                    reason,
                } => {
                    if !self.failed.contains(&key) {
                        tracing::warn!(
                            "shader `{shader}` (keywords: {}): a pass does not compile for Unbound, so it draws with the error shader: {reason}",
                            if key.keywords.is_empty() {
                                "none".to_string()
                            } else {
                                key.keywords.join(" ")
                            }
                        );
                        self.failed.insert(key);
                    }
                }
                crate::async_shader::AsyncResult::PipelineReady {
                    id,
                    key,
                    pipeline,
                    depthless,
                } => {
                    if let Some(gpu) = self.programs.get_mut(id as usize) {
                        if let Some(d) = depthless {
                            gpu.depthless = Some(d);
                        }
                        gpu.pipelines.entry(key).or_insert_with(|| pipeline.clone());
                        gpu.last_pipelines[1] = gpu.last_pipelines[0].take();
                        gpu.last_pipelines[0] = Some((key, pipeline));
                    }
                }
                crate::async_shader::AsyncResult::PipelineFailed {
                    id,
                    key,
                    reason,
                    depthless,
                } => {
                    if let Some(gpu) = self.programs.get_mut(id as usize)
                        && let Some(d) = depthless
                    {
                        gpu.depthless = Some(d);
                    }
                    self.failed_pipelines.insert((id, key), reason);
                }
                crate::async_shader::AsyncResult::Cancelled => {}
            }
        }
        count
    }

    fn install_program_gpu(
        &mut self,
        ptr_key: Option<usize>,
        variant_key: Option<crate::async_shader::VariantKey>,
        canonical_key: Option<crate::async_shader::VariantKey>,
        gpu: ProgramGpu,
    ) -> u32 {
        let id = self.programs.len() as u32;
        self.programs.push(gpu);
        self.used_mask.push(false);
        if let Some(ptr) = ptr_key {
            self.ids.insert(ptr, id);
        }
        if let Some(vk) = variant_key {
            self.variant_cache.insert(vk, id);
        }
        if let Some(ck) = canonical_key {
            self.canonical_variants.insert(ck, id);
        }
        id
    }

    /// Returns (lazily creating once) the built-in solid cyan (`#00FFFF`) placeholder program ID
    /// used while real shader variants or graphics pipelines compile asynchronously.
    pub fn cyan_placeholder(
        &mut self,
        device: &wgpu::Device,
        main_texture_layout: &wgpu::BindGroupLayout,
        clip_depth_zero_to_one: bool,
    ) -> u32 {
        if let Some((cached_z01, id)) = self.cyan_placeholder
            && cached_z01 == clip_depth_zero_to_one
        {
            return id;
        }
        let program = Arc::new(crate::async_shader::cyan_placeholder_compiled(
            clip_depth_zero_to_one,
        ));
        let gpu = build_program_gpu(
            device,
            crate::async_shader::CYAN_PLACEHOLDER_SHADER_NAME,
            program,
            false,
            main_texture_layout,
            &mut self.native_placeholder,
        )
        .expect("built-in cyan async placeholder shader must always build");
        let id = self.install_program_gpu(None, None, None, gpu);
        self.cyan_placeholder = Some((clip_depth_zero_to_one, id));
        id
    }

    #[cfg(test)]
    pub fn register_compiled_for_test(&mut self, device: &wgpu::Device, program: Compiled) -> u32 {
        let program = Arc::new(program);
        let entry = |binding: u32, size: u64| wgpu::BindGroupLayoutEntry {
            binding,
            visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
            ty: wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Uniform,
                has_dynamic_offset: true,
                min_binding_size: std::num::NonZeroU64::new(size.max(16)),
            },
            count: None,
        };
        let mut uniform_entries = Vec::new();
        uniform_entries.push(entry(
            0,
            program
                .uniform_bindings
                .first()
                .map_or(program.uniform_size.max(16) as u64, |b| b.size as u64),
        ));
        uniform_entries.push(entry(1, 16));
        for (i, b) in program.uniform_bindings.iter().enumerate().skip(1) {
            uniform_entries.push(entry(i as u32 + 1, b.size as u64));
        }
        let uniform_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("test uniforms"),
            entries: &uniform_entries,
        });
        let texture_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("test textures"),
            entries: &[],
        });
        let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("test layout"),
            bind_group_layouts: &[Some(&uniform_layout), Some(&texture_layout)],
            immediate_size: 0,
        });
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let bindings = ProgramBindings::of(&program, &plan);
        let shader_src = "@vertex fn vs() -> @builtin(position) vec4<f32> { return vec4<f32>(0.0); } @fragment fn fs() -> @location(0) vec4<f32> { return vec4<f32>(1.0); }";
        let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("test module"),
            source: wgpu::ShaderSource::Wgsl(shader_src.into()),
        });
        let has_instancing_keyword = program.keywords.iter().any(|k| k == "INSTANCING_ON");
        let gpu = ProgramGpu {
            shader: "Test/Dummy".into(),
            plan,
            bindings,
            buffer_names: Vec::new(),
            vertex_inputs: false,
            vertex_stream_mask: 0,
            sprite_color: false,
            dots: super::dots::DotsLayout::of(&program),
            gpu_instancing: GpuInstancingLayout::of(&program),
            has_instancing_keyword,
            vertex: module.clone(),
            fragment: module,
            native_stages: None,
            depthless: None,
            program,
            uniform_layout,
            uniform_group: None,
            texture_layout,
            buffer_layout: None,
            layout,
            pipelines: HashMap::default(),
            last_pipelines: [None, None],
        };
        let id = self.programs.len() as u32;
        self.programs.push(gpu);
        self.used_mask.push(false);
        id
    }

    /// The shader compiler (compute kernels compile through it too); none when shaders cannot
    /// compile on this machine.
    #[cfg(feature = "runtime-shader-compile")]
    pub fn compiler(&mut self) -> Option<&mut ShaderCompiler> {
        self.compiler.as_mut()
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

    pub fn pipeline(
        &mut self,
        device: &wgpu::Device,
        id: u32,
        key: PipelineKey,
    ) -> Result<wgpu::RenderPipeline, String> {
        let gpu = &mut self.programs[id as usize];
        if let Some((cached_key, p)) = &gpu.last_pipelines[0]
            && *cached_key == key
        {
            return Ok(p.clone());
        }
        if let Some((cached_key, p)) = &gpu.last_pipelines[1]
            && *cached_key == key
        {
            let p = p.clone();
            gpu.last_pipelines.swap(0, 1);
            return Ok(p);
        }
        if let Some(p) = gpu.pipelines.get(&key) {
            let p = p.clone();
            gpu.last_pipelines[1] = gpu.last_pipelines[0].take();
            gpu.last_pipelines[0] = Some((key, p.clone()));
            return Ok(p);
        }
        match build_render_pipeline_for_program(
            device,
            &gpu.shader,
            &gpu.layout,
            &gpu.vertex,
            &gpu.fragment,
            &gpu.program,
            gpu.vertex_stream_mask,
            gpu.native_stages.as_ref(),
            gpu.depthless.as_ref(),
            key,
            self.pipeline_cache.as_deref(),
        ) {
            Ok((pipeline, depthless)) => {
                if let Some(d) = depthless {
                    gpu.depthless = Some(d);
                }
                gpu.pipelines.insert(key, pipeline.clone());
                gpu.last_pipelines[1] = gpu.last_pipelines[0].take();
                gpu.last_pipelines[0] = Some((key, pipeline.clone()));
                Ok(pipeline)
            }
            Err((reason, depthless)) => {
                if let Some(d) = depthless {
                    gpu.depthless = Some(d);
                }
                Err(reason)
            }
        }
    }

    /// Non-blocking pipeline lookup when asynchronous compilation is enabled.
    ///
    /// Hits the zero-allocation MRU / HashMap cache on steady-state draws; on a miss on backends
    /// supporting thread-safe pipeline creation (Vulkan/Metal/DX12), enqueues a deduplicated
    /// background pipeline creation job and returns [`PipelineLookup::Pending`].
    pub fn pipeline_async(
        &mut self,
        device: &wgpu::Device,
        id: u32,
        key: PipelineKey,
    ) -> crate::async_shader::PipelineLookup {
        use crate::async_shader::{PipelineJob, PipelineLookup};
        let gpu = &mut self.programs[id as usize];
        if let Some((cached_key, p)) = &gpu.last_pipelines[0]
            && *cached_key == key
        {
            return PipelineLookup::Ready(p.clone());
        }
        if let Some((cached_key, p)) = &gpu.last_pipelines[1]
            && *cached_key == key
        {
            let p = p.clone();
            gpu.last_pipelines.swap(0, 1);
            return PipelineLookup::Ready(p);
        }
        if let Some(p) = gpu.pipelines.get(&key) {
            let p = p.clone();
            gpu.last_pipelines[1] = gpu.last_pipelines[0].take();
            gpu.last_pipelines[0] = Some((key, p.clone()));
            return PipelineLookup::Ready(p);
        }
        if let Some(reason) = self.failed_pipelines.get(&(id, key)) {
            return PipelineLookup::Failed(reason.clone());
        }
        if !self.async_pool.is_enabled() || !self.worker_gpu_create_allowed {
            return match self.pipeline(device, id, key) {
                Ok(p) => PipelineLookup::Ready(p),
                Err(why) => PipelineLookup::Failed(why),
            };
        }
        if self.async_pool.is_pipeline_in_flight(id, &key) {
            return PipelineLookup::Pending;
        }
        let gpu = &self.programs[id as usize];
        self.async_pool.enqueue_pipeline(PipelineJob {
            id,
            key,
            shader: gpu.shader.clone(),
            device: device.clone(),
            layout: gpu.layout.clone(),
            vertex: gpu.vertex.clone(),
            fragment: gpu.fragment.clone(),
            program: Arc::clone(&gpu.program),
            vertex_stream_mask: gpu.vertex_stream_mask,
            native_stages: gpu.native_stages.clone(),
            existing_depthless: gpu.depthless.clone(),
            pipeline_cache: self.pipeline_cache.clone(),
        });
        PipelineLookup::Pending
    }

    pub fn begin_frame(&mut self) {
        self.caches.clear();
        for &id in &self.used_list {
            self.used_mask[id as usize] = false;
        }
        self.used_list.clear();
    }

    /// A draw's uniform bindings; returns each binding's offset in this frame's buffer.
    pub fn push(
        &mut self,
        id: u32,
        values: &DrawValues,
        block: Option<&MaterialBlock>,
    ) -> DrawOffsets {
        self.push_with_hints(id, values, block, 0, true, false, None)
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

// ------------------------------------------------------------------ the uniform block

type Mat = [f32; 16];

fn mul(a: &Mat, b: &Mat) -> Mat {
    let mut c = [0.0; 16];
    for col in 0..4 {
        for row in 0..4 {
            c[col * 4 + row] = (0..4).map(|k| a[k * 4 + row] * b[col * 4 + k]).sum();
        }
    }
    c
}

fn transpose(m: &Mat) -> Mat {
    let mut t = [0.0; 16];
    for col in 0..4 {
        for row in 0..4 {
            t[row * 4 + col] = m[col * 4 + row];
        }
    }
    t
}

pub(crate) fn inverse(m: &Mat) -> Mat {
    // Fast exact 3D affine inverse for standard transform matrices whose bottom row is [0, 0, 0, 1].
    if m[3] == 0.0 && m[7] == 0.0 && m[11] == 0.0 && m[15] == 1.0 {
        let c0 = m[5] * m[10] - m[9] * m[6];
        let c4 = m[8] * m[6] - m[4] * m[10];
        let c8 = m[4] * m[9] - m[8] * m[5];
        let det = m[0] * c0 + m[1] * c4 + m[2] * c8;
        if det.abs() < 1e-20 {
            return [
                1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
            ];
        }
        // Divided by the determinant as the general inverse does, so the 3x3 part is the same.
        let i0 = c0 / det;
        let i4 = c4 / det;
        let i8 = c8 / det;
        let i1 = (m[9] * m[2] - m[1] * m[10]) / det;
        let i5 = (m[0] * m[10] - m[8] * m[2]) / det;
        let i9 = (m[8] * m[1] - m[0] * m[9]) / det;
        let i2 = (m[1] * m[6] - m[5] * m[2]) / det;
        let i6 = (m[4] * m[2] - m[0] * m[6]) / det;
        let i10 = (m[0] * m[5] - m[4] * m[1]) / det;
        let (tx, ty, tz) = (m[12], m[13], m[14]);
        return [
            i0,
            i1,
            i2,
            0.0,
            i4,
            i5,
            i6,
            0.0,
            i8,
            i9,
            i10,
            0.0,
            -(i0 * tx + i4 * ty + i8 * tz),
            -(i1 * tx + i5 * ty + i9 * tz),
            -(i2 * tx + i6 * ty + i10 * tz),
            1.0,
        ];
    }
    inverse_general(m)
}

fn inverse_general(m: &Mat) -> Mat {
    let mut inv = [0.0f32; 16];
    inv[0] = m[5] * m[10] * m[15] - m[5] * m[11] * m[14] - m[9] * m[6] * m[15]
        + m[9] * m[7] * m[14]
        + m[13] * m[6] * m[11]
        - m[13] * m[7] * m[10];
    inv[4] = -m[4] * m[10] * m[15] + m[4] * m[11] * m[14] + m[8] * m[6] * m[15]
        - m[8] * m[7] * m[14]
        - m[12] * m[6] * m[11]
        + m[12] * m[7] * m[10];
    inv[8] = m[4] * m[9] * m[15] - m[4] * m[11] * m[13] - m[8] * m[5] * m[15]
        + m[8] * m[7] * m[13]
        + m[12] * m[5] * m[11]
        - m[12] * m[7] * m[9];
    inv[12] = -m[4] * m[9] * m[14] + m[4] * m[10] * m[13] + m[8] * m[5] * m[14]
        - m[8] * m[6] * m[13]
        - m[12] * m[5] * m[10]
        + m[12] * m[6] * m[9];
    inv[1] = -m[1] * m[10] * m[15] + m[1] * m[11] * m[14] + m[9] * m[2] * m[15]
        - m[9] * m[3] * m[14]
        - m[13] * m[2] * m[11]
        + m[13] * m[3] * m[10];
    inv[5] = m[0] * m[10] * m[15] - m[0] * m[11] * m[14] - m[8] * m[2] * m[15]
        + m[8] * m[3] * m[14]
        + m[12] * m[2] * m[11]
        - m[12] * m[3] * m[10];
    inv[9] = -m[0] * m[9] * m[15] + m[0] * m[11] * m[13] + m[8] * m[1] * m[15]
        - m[8] * m[3] * m[13]
        - m[12] * m[1] * m[11]
        + m[12] * m[3] * m[9];
    inv[13] = m[0] * m[9] * m[14] - m[0] * m[10] * m[13] - m[8] * m[1] * m[14]
        + m[8] * m[2] * m[13]
        + m[12] * m[1] * m[10]
        - m[12] * m[2] * m[9];
    inv[2] = m[1] * m[6] * m[15] - m[1] * m[7] * m[14] - m[5] * m[2] * m[15]
        + m[5] * m[3] * m[14]
        + m[13] * m[2] * m[7]
        - m[13] * m[3] * m[6];
    inv[6] = -m[0] * m[6] * m[15] + m[0] * m[7] * m[14] + m[4] * m[2] * m[15]
        - m[4] * m[3] * m[14]
        - m[12] * m[2] * m[7]
        + m[12] * m[3] * m[6];
    inv[10] = m[0] * m[5] * m[15] - m[0] * m[7] * m[13] - m[4] * m[1] * m[15]
        + m[4] * m[3] * m[13]
        + m[12] * m[1] * m[7]
        - m[12] * m[3] * m[5];
    inv[14] = -m[0] * m[5] * m[14] + m[0] * m[6] * m[13] + m[4] * m[1] * m[14]
        - m[4] * m[2] * m[13]
        - m[12] * m[1] * m[6]
        + m[12] * m[2] * m[5];
    inv[3] = -m[1] * m[6] * m[11] + m[1] * m[7] * m[10] + m[5] * m[2] * m[11]
        - m[5] * m[3] * m[10]
        - m[9] * m[2] * m[7]
        + m[9] * m[3] * m[6];
    inv[7] = m[0] * m[6] * m[11] - m[0] * m[7] * m[10] - m[4] * m[2] * m[11]
        + m[4] * m[3] * m[10]
        + m[8] * m[2] * m[7]
        - m[8] * m[3] * m[6];
    inv[11] = -m[0] * m[5] * m[11] + m[0] * m[7] * m[9] + m[4] * m[1] * m[11]
        - m[4] * m[3] * m[9]
        - m[8] * m[1] * m[7]
        + m[8] * m[3] * m[5];
    inv[15] = m[0] * m[5] * m[10] - m[0] * m[6] * m[9] - m[4] * m[1] * m[10]
        + m[4] * m[2] * m[9]
        + m[8] * m[1] * m[6]
        - m[8] * m[2] * m[5];
    let det = m[0] * inv[0] + m[1] * inv[4] + m[2] * inv[8] + m[3] * inv[12];
    if det.abs() < 1e-20 {
        return [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
    }
    inv.map(|v| v / det)
}

/// Assigned material/override values already use working space. Only shader defaults
/// need conversion here. Unity clamps their negative RGB before making the default linear.
fn property_of(
    found: Option<&PropertyValue>,
    lab: &ShaderLab,
    name: &str,
    linear: bool,
) -> Option<[f32; 4]> {
    let value = match found {
        Some(PropertyValue::Float(v)) => Some([*v, *v, *v, *v]),
        Some(PropertyValue::Int(v)) => Some([*v as f32; 4]),
        Some(PropertyValue::Vector(v)) => Some(*v),
        Some(
            PropertyValue::Texture { .. }
            | PropertyValue::Matrix(_)
            | PropertyValue::Buffer(_)
            | PropertyValue::Array { .. }
            | PropertyValue::Image { .. },
        ) => None,
        None => match lab.property(name) {
            Some(PropertyDefault::Float(v)) => Some([*v; 4]),
            Some(PropertyDefault::Vector(v)) => Some(*v),
            _ => None,
        },
    }?;
    if found.is_none() && linear && lab.colors.contains(name) {
        return Some([
            gamma_to_linear(value[0].max(0.0)),
            gamma_to_linear(value[1].max(0.0)),
            gamma_to_linear(value[2].max(0.0)),
            value[3],
        ]);
    }
    Some(value)
}

/// A texture property's scale and offset (`_X_ST`).
fn texture_st(v: &DrawValues, name: PropName) -> [f32; 4] {
    match v.get_prop(name) {
        Some(PropertyValue::Texture { st, .. }) if *st != [0.0; 4] => *st,
        _ => [1.0, 1.0, 0.0, 0.0],
    }
}

/// The near and far planes of an OpenGL projection, and whether it is orthographic.
fn clip_planes(p: &Mat) -> (f32, f32, bool) {
    let (m22, m23) = (p[10], p[14]);
    if p[15] == 1.0 {
        // Orthographic: m22 = -2/(f-n), m23 = -(f+n)/(f-n).
        ((m23 + 1.0) / m22, (m23 - 1.0) / m22, true)
    } else {
        (m23 / (m22 - 1.0), m23 / (m22 + 1.0), false)
    }
}

/// Exact camera `[near, far]` clip planes when supplied, else derived from `p`, plus whether `p`
/// is orthographic.
fn effective_clip_planes(p: &Mat, explicit: Option<[f32; 2]>) -> (f32, f32, bool) {
    let ortho = p[15] == 1.0;
    match explicit {
        Some([near, far]) => (near, far, ortho),
        None => clip_planes(p),
    }
}

/// The value of a built-in variable or a material property, as floats (matrices column by column).
/// Where a uniform's value comes from: one of Unity's built-in variables (which a draw's or
/// material's property of the name overrides for the `unity_` ones), or properties by name.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Source {
    Builtin {
        which: Builtin,
        properties_first: bool,
    },
    Named,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Builtin {
    GizmoColor,
    ObjectToWorld,
    WorldToObject,
    MatrixV,
    MatrixInvV,
    MatrixVP,
    Projection,
    CameraProjection,
    InvProjection,
    WorldToCamera,
    CameraToWorld,
    TransposeModelView,
    InvTransModelView,
    ModelView,
    Time,
    SinTime,
    CosTime,
    DeltaTime,
    CameraPos,
    ProjectionParams,
    ScreenParams,
    ZBufferParams,
    OrthoParams,
    WorldTransformParams,
    LodFade,
    LightData,
    ProbesOcclusion,
    RenderingLayer,
}

impl Builtin {
    /// Whether this built-in varies per draw (object matrix, gizmo color, per-renderer flags)
    /// rather than per camera/target/frame.
    fn is_per_draw(self) -> bool {
        use Builtin::*;
        matches!(
            self,
            GizmoColor
                | ObjectToWorld
                | WorldToObject
                | TransposeModelView
                | InvTransModelView
                | ModelView
                | WorldTransformParams
                | LodFade
                | LightData
                | ProbesOcclusion
                | RenderingLayer
        )
    }

    /// Whether this built-in's un-overridden value varies across draws within the same pass
    /// (excluding built-ins whose un-overridden default is a constant vector).
    fn varies_without_override(self) -> bool {
        use Builtin::*;
        matches!(
            self,
            GizmoColor
                | ObjectToWorld
                | WorldToObject
                | TransposeModelView
                | InvTransModelView
                | ModelView
                | RenderingLayer
        )
    }
}

impl Source {
    fn of(name: &str) -> Source {
        use Builtin::*;
        let which = match name {
            "_GizmoBatchColor" => GizmoColor,
            "unity_ObjectToWorld" => ObjectToWorld,
            "unity_WorldToObject" => WorldToObject,
            "unity_MatrixV" => MatrixV,
            "unity_MatrixInvV" => MatrixInvV,
            "unity_MatrixVP" => MatrixVP,
            "glstate_matrix_projection" => Projection,
            "unity_CameraProjection" => CameraProjection,
            "unity_CameraInvProjection" => InvProjection,
            "unity_WorldToCamera" => WorldToCamera,
            "unity_CameraToWorld" => CameraToWorld,
            // The legacy tree shaders' camera-to-world (UnityBuiltin2xTreeLibrary.cginc).
            "_CameraToWorld" => CameraToWorld,
            "glstate_matrix_transpose_modelview0" => TransposeModelView,
            "glstate_matrix_invtrans_modelview0" => InvTransModelView,
            "glstate_matrix_modelview0" => ModelView,
            "_Time" => Time,
            "_SinTime" => SinTime,
            "_CosTime" => CosTime,
            "unity_DeltaTime" => DeltaTime,
            "_WorldSpaceCameraPos" => CameraPos,
            "_ProjectionParams" => ProjectionParams,
            "_ScreenParams" => ScreenParams,
            "_ZBufferParams" => ZBufferParams,
            "unity_OrthoParams" => OrthoParams,
            "unity_WorldTransformParams" => WorldTransformParams,
            "unity_LODFade" => LodFade,
            "unity_LightData" => LightData,
            "unity_ProbesOcclusion" => ProbesOcclusion,
            "unity_RenderingLayer" => RenderingLayer,
            _ => return Source::Named,
        };
        Source::Builtin {
            which,
            // A value set under the legacy trees' name wins over the camera's, as unity_ ones do.
            properties_first: name.starts_with("unity_") || name == "_CameraToWorld",
        }
    }
}

/// A uniform's value: a vector or a 4x4 matrix (column-major).
#[derive(Debug, Clone, Copy)]
enum Value {
    Vector([f32; 4]),
    Matrix([f32; 16]),
}

impl Value {
    fn as_slice(&self) -> &[f32] {
        match self {
            Value::Vector(v) => v,
            Value::Matrix(m) => m,
        }
    }
}

fn value(
    name: PropName,
    tex_base: PropName,
    source: Source,
    v: &DrawValues,
    textures: &[PropName],
) -> Option<Value> {
    let vec = |a: [f32; 4]| Some(Value::Vector(a));
    let mat = |m: Mat| Some(Value::Matrix(m));
    let which = match source {
        Source::Named => return named_value(name, tex_base, v, textures),
        Source::Builtin {
            which,
            properties_first,
        } => {
            // Per-renderer values the engine computed for this draw (lights, probes) come with
            // the draw's own properties and win over the defaults below.
            if properties_first {
                match v.get_prop(name) {
                    Some(PropertyValue::Vector(x)) => return vec(*x),
                    Some(PropertyValue::Float(f)) => return vec([*f; 4]),
                    Some(PropertyValue::Matrix(m)) => return mat(*m),
                    _ => {}
                }
            }
            which
        }
    };
    builtin_value(which, name, tex_base, v, textures, None)
}

/// A built-in variable's value (past the draw's and material's properties of its name).
fn builtin_value(
    which: Builtin,
    name: PropName,
    tex_base: PropName,
    v: &DrawValues,
    textures: &[PropName],
    cam: Option<&CachedCamera>,
) -> Option<Value> {
    let vec = |a: [f32; 4]| Some(Value::Vector(a));
    let mat = |m: Mat| Some(Value::Matrix(m));
    let t = v.time;
    let view_inverse = || cam.map_or_else(|| inverse(&v.view), |c| c.view_inv);
    let camera_view_inverse = || inverse(&v.camera_view);
    // Unity's camera matrices: worldToCameraMatrix has OpenGL's negated z; the transform's
    // world-to-local does not.
    let flip_z = [
        1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, -1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    use Builtin::*;
    match which {
        GizmoColor => {
            if v.gizmo_draw {
                vec(v.color)
            } else {
                named_value(name, tex_base, v, textures)
            }
        }
        ObjectToWorld => mat(v.model),
        WorldToObject => mat(if v.instance_empty {
            [0.0; 16]
        } else if v.gizmo_draw {
            // Gizmos transform normals as directions. Unity's shader sources factor their
            // normal matrix through this uniform and the inverse view matrix.
            transpose(&v.model)
        } else {
            inverse(&v.model)
        }),
        MatrixV => mat(v.view),
        MatrixInvV => mat(view_inverse()),
        MatrixVP => mat(cam.map_or_else(|| mul(&v.gpu_proj, &v.view), |c| c.matrix_vp)),
        Projection => mat(v.gpu_proj),
        // The camera's own projection and its inverse stay in the API's convention.
        CameraProjection => mat(v.proj),
        InvProjection => mat(cam.map_or_else(|| inverse(&v.proj), |c| c.proj_inv)),
        WorldToCamera => {
            mat(cam.map_or_else(|| mul(&flip_z, &v.camera_view), |c| c.world_to_camera))
        }
        CameraToWorld => mat(cam.map_or_else(
            || inverse(&mul(&flip_z, &v.camera_view)),
            |c| c.camera_to_world,
        )),
        TransposeModelView => mat(transpose(&mul(&v.view, &v.model))),
        InvTransModelView => mat(if v.gizmo_draw {
            let vit = cam.map_or_else(|| transpose(&inverse(&v.view)), |c| c.view_inv_t);
            mul(&vit, &v.model)
        } else {
            transpose(&inverse(&mul(&v.view, &v.model)))
        }),
        ModelView => mat(mul(&v.view, &v.model)),
        Time => vec(cam.map_or_else(|| time_vector(t), |c| c.time_vec)),
        SinTime => vec(cam.map_or_else(|| sin_time_vector(t), |c| c.sin_time)),
        CosTime => vec(cam.map_or_else(|| cos_time_vector(t), |c| c.cos_time)),
        DeltaTime => vec([1.0 / 60.0, 60.0, 1.0 / 60.0, 60.0]),
        CameraPos => vec(cam.map_or_else(
            || {
                let i = camera_view_inverse();
                [i[12], i[13], i[14], 1.0]
            },
            |c| c.camera_pos,
        )),
        ProjectionParams => vec(cam.map_or_else(
            || {
                let (near, far, _) = effective_clip_planes(&v.camera_proj, v.camera_clip_planes);
                [if v.flipped { -1.0 } else { 1.0 }, near, far, 1.0 / far]
            },
            |c| c.projection_params,
        )),
        ScreenParams => vec(cam.map_or_else(
            || {
                let [w, h] = v.screen;
                [w, h, 1.0 + 1.0 / w, 1.0 + 1.0 / h]
            },
            |c| c.screen_params,
        )),
        ZBufferParams => vec(cam.map_or_else(
            || {
                let (near, far, _) = effective_clip_planes(&v.camera_proj, v.camera_clip_planes);
                // Reversed depth: x = -1 + far/near, y = 1 (Unity's built-in shader variables).
                let (x, y) = if v.reversed_z {
                    (far / near - 1.0, 1.0)
                } else {
                    (1.0 - far / near, far / near)
                };
                [x, y, x / far, y / far]
            },
            |c| c.zbuffer_params,
        )),
        OrthoParams => vec(cam.map_or_else(
            || {
                let (_, _, ortho) = clip_planes(&v.camera_proj);
                [
                    1.0 / v.camera_proj[0],
                    1.0 / v.camera_proj[5],
                    0.0,
                    if ortho { 1.0 } else { 0.0 },
                ]
            },
            |c| c.ortho_params,
        )),
        WorldTransformParams => vec([0.0, 0.0, 0.0, 1.0]),
        LodFade => vec([1.0, 1.0, 0.0, 0.0]),
        // Per renderer, as Unity fills it for scriptable pipelines: no per-object additional
        // lights listed, the main light applies (z), no baked occlusion, rendering layer 1.
        LightData => vec([0.0, 0.0, 1.0, 0.0]),
        ProbesOcclusion => vec([1.0, 1.0, 1.0, 1.0]),
        RenderingLayer => vec([f32::from_bits(v.default_rendering_layer), 0.0, 0.0, 0.0]),
    }
}

/// A uniform no built-in variable fills: the draw's or material's property, the shader's default,
/// a global property, or what Unity derives from a texture's name.
fn named_value(
    name: PropName,
    tex_base: PropName,
    v: &DrawValues,
    textures: &[PropName],
) -> Option<Value> {
    let vec = |a: [f32; 4]| Some(Value::Vector(a));
    let mat = |m: Mat| Some(Value::Matrix(m));
    let found = v.get_prop(name);
    if let Some(PropertyValue::Matrix(m)) = found {
        return mat(*m);
    }
    if let Some(value) = property_of(found, v.lab, name.as_str(), v.linear) {
        return vec(value);
    }
    global_value(v.globals_index.find(v.globals, name))
        .or_else(|| derived_value(name.as_str(), tex_base, v, textures))
}

/// A global property's value as a uniform's: a number, vector or matrix.
fn global_value(found: Option<&PropertyValue>) -> Option<Value> {
    match found? {
        PropertyValue::Float(f) => Some(Value::Vector([*f; 4])),
        PropertyValue::Int(i) => Some(Value::Vector([*i as f32; 4])),
        PropertyValue::Vector(x) => Some(Value::Vector(*x)),
        PropertyValue::Matrix(m) => Some(Value::Matrix(*m)),
        PropertyValue::Texture { .. }
        | PropertyValue::Buffer(_)
        | PropertyValue::Array { .. }
        | PropertyValue::Image { .. } => None,
    }
}

/// What a uniform no property gives takes from its name: a texture's scale and offset or size,
/// or Unity's neutral values.
fn derived_value(
    name: &str,
    tex_base: PropName,
    v: &DrawValues,
    textures: &[PropName],
) -> Option<Value> {
    let vec = |a: [f32; 4]| Some(Value::Vector(a));
    if name.ends_with("_ST") {
        return vec(texture_st(v, tex_base));
    }
    if name.ends_with("_TexelSize") {
        // A texture nothing binds and the program doesn't sample has no size: Unity
        // leaves the vector zero (URP's UberPost reads `_BloomTexture_TexelSize`, which
        // nothing sets, to clamp nothing).
        let size = (v.texture_size)(tex_base).or_else(|| {
            (textures.contains(&tex_base) || v.get_prop(tex_base).is_some()).then_some((4, 4))
        })?;
        let (w, h) = size;
        let (w, h) = (w.max(1) as f32, h.max(1) as f32);
        return vec([1.0 / w, 1.0 / h, w, h]);
    }
    if name.ends_with("_HDR") {
        return vec([1.0, 1.0, 0.0, 0.0]);
    }
    match name {
        // No RectMask2D clip: everything inside (clipping is the draw's scissor). Unity's
        // rect is unbounded (its UI shaders clamp it to ±2e10): shaders that clip
        // unconditionally (Spine's SkeletonGraphic) test object-space positions, which
        // can lie far past ±32767.
        "_ClipRect" => vec([-2e10, -2e10, 2e10, 2e10]),
        // A sprite's renderer color, which URP's sprite shaders apply in the vertex program
        // (the draw's own renderer color, white for other draws).
        SPRITE_COLOR => vec(v.sprite_color),
        // A sprite's flips, which URP's sprite shaders apply in the vertex program (positions
        // scaled by them): Unbound's sprite meshes carry them already, so they are neutral (no
        // skinning offset: z -1).
        "unity_SpriteProps" => vec([1.0, 1.0, -1.0, 0.0]),
        _ => None,
    }
}

static NEXT_MATERIAL_BLOCK_ID: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(1);

/// One dynamic uniform entry within a binding of a [`MaterialBlock`].
struct DynamicUniform {
    index: u32,
    local_offset: u32,
    shared: Shared,
    global_slot: GlobalSlot,
}

/// A program's uniform block as a material fills it (see [`CompiledPrograms::material_block`]).
pub struct MaterialBlock {
    /// Monotonic unique identifier for cache keying material-dependent bindings without ABA reuse.
    id: u64,
    /// Static material/default bytes per uniform binding; empty when that binding has no static
    /// values (avoids keeping large zeroed copies of Forward+ constant-buffer bindings per
    /// material).
    binding_bytes: Vec<Vec<u8>>,
    /// Per-binding list of pass-wide dynamic uniforms (camera built-ins, global properties,
    /// derived values, constant per-renderer defaults) baked once into pass-wide base templates.
    binding_shared_dynamic: Vec<Vec<DynamicUniform>>,
    /// Per-binding list of truly per-draw dynamic uniforms (object transforms, gizmo/sprite
    /// color, instanced properties) written on every draw after copying the base template.
    binding_per_draw_dynamic: Vec<Vec<DynamicUniform>>,
    /// By uniform index: whether it is dynamic (filled at draw time).
    is_dynamic: Vec<bool>,
    /// Per binding: true if this material contributes static values, material arrays, or declared
    /// material texture `_ST`/`_TexelSize` properties to the binding (requires keying by `id`).
    binding_material_dependent: Vec<bool>,
    /// Per binding: true if any dynamic uniform or array in this binding can read global shader
    /// properties (false for pure `UnityPerMaterial` or pure camera-builtin bindings).
    binding_globals_dependent: Vec<bool>,
}

/// Where a uniform the draw fills takes its value from, its own properties left out.
#[derive(Clone, Copy, Debug)]
enum Shared {
    /// A built-in variable (the material has no number, vector or matrix of its name).
    Builtin(Builtin),
    /// The global property of its name, else what the name derives (the material and the
    /// shader give it nothing).
    Global,
    /// The global property of its name only (name cannot match [`derived_value`]).
    GlobalOnly,
    /// Decided per draw (`_GizmoBatchColor`: the gizmo's colour or a property).
    Draw,
}

/// Whether [`derived_value`] can ever produce a value for `name`.
fn may_derive(name: &str) -> bool {
    name.ends_with("_ST")
        || name.ends_with("_TexelSize")
        || name.ends_with("_HDR")
        || matches!(name, "_ClipRect" | SPRITE_COLOR | "unity_SpriteProps")
}

/// Where a global property is among the globals, learnt once per uniform: global properties are
/// only ever added or set in place, so a found position keeps the property (checked by name);
/// an absence holds while the list keeps its length. Packed as the list's length at the last
/// lookup (high half) and the position plus one, or zero when absent (low half).
#[derive(Default)]
struct GlobalSlot(std::sync::atomic::AtomicU64);

impl GlobalSlot {
    fn find<'g>(
        &self,
        globals: &'g [(PropName, PropertyValue)],
        index: &crate::protocol::owned::NameIndex,
        name: PropName,
    ) -> Option<&'g PropertyValue> {
        use std::sync::atomic::Ordering::Relaxed;
        let packed = self.0.load(Relaxed);
        let (length, at) = ((packed >> 32) as usize, (packed & 0xffff_ffff) as usize);
        if at > 0 {
            if let Some((n, value)) = globals.get(at - 1)
                && *n == name
            {
                return Some(value);
            }
        } else if length == globals.len() {
            return None;
        }
        let found = index.find_position(globals, name);
        let at = found.map_or(0, |i| i as u64 + 1);
        self.0
            .store(((globals.len() as u64) << 32) | (at & 0xffff_ffff), Relaxed);
        found.map(|i| &globals[i].1)
    }
}

/// A uniform's value when the material alone decides it (the same answer `value` gives for a draw
/// without properties of its own); `None` when the draw does.
fn static_value(
    name: &str,
    source: Source,
    material: &Material,
    lab: &ShaderLab,
    linear: bool,
) -> Option<Value> {
    let found = material.get(name);
    match source {
        Source::Builtin {
            properties_first: true,
            ..
        } => match found {
            Some(PropertyValue::Vector(x)) => Some(Value::Vector(*x)),
            Some(PropertyValue::Float(f)) => Some(Value::Vector([*f; 4])),
            Some(PropertyValue::Matrix(m)) => Some(Value::Matrix(*m)),
            _ => None,
        },
        Source::Builtin { .. } => None,
        Source::Named => match found {
            Some(PropertyValue::Matrix(m)) => Some(Value::Matrix(*m)),
            Some(PropertyValue::Float(_) | PropertyValue::Int(_) | PropertyValue::Vector(_))
            | None => property_of(found, lab, name, linear).map(Value::Vector),
            Some(_) => None,
        },
    }
}

/// Writes one uniform (not an array) for a draw. In a mesh instance (`DrawValues::instance`),
/// a scalar uniform whose draw property is an array takes the instance's element of it, or the
/// material's value past the array's end; a declared instanced property's single value reaches
/// instance zero only, the others keep the material's. Outside one, a declared instanced
/// property's array keeps the material's value.
#[cfg(test)]
fn write_uniform(program: &Compiled, plan: &[Source], i: usize, v: &DrawValues, out: &mut [u8]) {
    let name = &program.uniforms[i].name;
    let tex_base = name
        .strip_suffix("_ST")
        .or_else(|| name.strip_suffix("_TexelSize"))
        .map(PropName::intern)
        .unwrap_or(PropName::EMPTY);
    let texture_names: Vec<PropName> = program
        .textures
        .iter()
        .map(|t| PropName::intern(t))
        .collect();
    write_uniform_at(
        program,
        plan,
        PropName::intern(name),
        tex_base,
        &texture_names,
        i,
        program.uniforms[i].offset as usize,
        v,
        out,
    );
}

#[allow(clippy::too_many_arguments)]
fn write_uniform_at<W: ByteWriter + ?Sized>(
    program: &Compiled,
    plan: &[Source],
    u_name: PropName,
    tex_base: PropName,
    texture_names: &[PropName],
    i: usize,
    offset: usize,
    v: &DrawValues,
    out: &mut W,
) {
    let u = &program.uniforms[i];
    if u.count != 1 || u.stride > 0 {
        return;
    }
    let instanced = || program.instanced_properties.contains(&u.name);
    if v.instance_empty
        && (instanced()
            || matches!(
                v.override_of_prop(u_name),
                Some(PropertyValue::Array { .. })
            ))
    {
        write_value_at(u, offset, &Value::Matrix([0.0; 16]), out);
        return;
    }
    let element;
    let material_only = match (v.instance, v.override_of_prop(u_name)) {
        (Some(index), Some(PropertyValue::Array { components, data })) => {
            element = array_element(*components, data, index);
            true
        }
        (Some(index), Some(_)) => {
            element = None;
            index > 0 && instanced()
        }
        (None, Some(PropertyValue::Array { .. })) => {
            element = None;
            instanced()
        }
        _ => {
            element = None;
            false
        }
    };
    // The material's values with the selected element, made only for the uniforms that take
    // them: a copy of the draw's values per uniform would cost more than the uniform itself.
    let value = if material_only {
        let selected = DrawValues {
            overrides: &[],
            element: element.as_ref().map(|e| (u_name, e)),
            ..*v
        };
        value(u_name, tex_base, plan[i], &selected, texture_names)
    } else {
        value(u_name, tex_base, plan[i], v, texture_names)
    };
    if let Some(value) = value {
        write_value_at(u, offset, &value, out);
    }
}

/// A value's components at `offset`: a matrix's columns are 8 bytes apart with 2 rows, 16
/// otherwise; values are 4x4.
fn write_value_at<W: ByteWriter + ?Sized>(
    u: &unbound_shaders::Uniform,
    offset: usize,
    value: &Value,
    out: &mut W,
) {
    let out_len = out.byte_len();
    if u.scalar == Scalar::Float {
        match (value, u.rows, u.columns) {
            (Value::Vector(v), 1..=4, 1) => {
                let n = u.rows as usize;
                let end = offset + n * 4;
                if end <= out_len {
                    out.write_at(offset, bytemuck::cast_slice(&v[..n]));
                    return;
                }
            }
            (Value::Matrix(m), 4, 4) => {
                let end = offset + 64;
                if end <= out_len {
                    out.write_at(offset, bytemuck::cast_slice(m));
                    return;
                }
            }
            (Value::Matrix(m), 3, 3) => {
                if offset + 44 <= out_len {
                    out.write_at(offset, bytemuck::cast_slice(&m[0..3]));
                    out.write_at(offset + 16, bytemuck::cast_slice(&m[4..7]));
                    out.write_at(offset + 32, bytemuck::cast_slice(&m[8..11]));
                    return;
                }
            }
            _ => {}
        }
    }
    let values = value.as_slice();
    let column_stride = if u.rows == 2 { 8 } else { 16 };
    for c in 0..u.columns as usize {
        for r in 0..u.rows as usize {
            let x = values.get(c * 4 + r).copied().unwrap_or(0.0);
            let at = offset + c * column_stride + r * 4;
            if at + 4 > out_len {
                continue;
            }
            let bytes = match u.scalar {
                Scalar::Float => x.to_le_bytes(),
                Scalar::Int => (x as i32).to_le_bytes(),
                Scalar::Uint => (x as u32).to_le_bytes(),
            };
            out.write_at(at, &bytes);
        }
    }
}

struct InstancedBuiltinNames {
    lightmap_st: PropName,
    dynamic_lightmap_st: PropName,
    lod_fade: PropName,
    rendering_layer: PropName,
    sh_ar: PropName,
    sh_ag: PropName,
    sh_ab: PropName,
    sh_br: PropName,
    sh_bg: PropName,
    sh_bb: PropName,
    sh_c: PropName,
    probes_occlusion: PropName,
}

fn instanced_builtin_names() -> &'static InstancedBuiltinNames {
    static NAMES: std::sync::OnceLock<InstancedBuiltinNames> = std::sync::OnceLock::new();
    NAMES.get_or_init(|| InstancedBuiltinNames {
        lightmap_st: PropName::intern("unity_LightmapST"),
        dynamic_lightmap_st: PropName::intern("unity_DynamicLightmapST"),
        lod_fade: PropName::intern("unity_LODFade"),
        rendering_layer: PropName::intern("unity_RenderingLayer"),
        sh_ar: PropName::intern("unity_SHAr"),
        sh_ag: PropName::intern("unity_SHAg"),
        sh_ab: PropName::intern("unity_SHAb"),
        sh_br: PropName::intern("unity_SHBr"),
        sh_bg: PropName::intern("unity_SHBg"),
        sh_bb: PropName::intern("unity_SHBb"),
        sh_c: PropName::intern("unity_SHC"),
        probes_occlusion: PropName::intern("unity_ProbesOcclusion"),
    })
}

fn draw_vec4_or(values: &DrawValues, name: PropName, default: [f32; 4]) -> [f32; 4] {
    match values
        .get_prop(name)
        .or_else(|| values.globals_index.find(values.globals, name))
    {
        Some(PropertyValue::Vector(v)) => *v,
        Some(PropertyValue::Float(f)) => [*f, *f, *f, *f],
        _ => default,
    }
}

#[allow(clippy::too_many_arguments)]
#[inline]
fn write_checked<W: ByteWriter + ?Sized>(out: &mut W, dst: usize, bytes: &[u8]) {
    if dst
        .checked_add(bytes.len())
        .is_some_and(|end| end <= out.byte_len())
    {
        out.write_at(dst, bytes);
    }
}

fn write_instanced_batch_to<W: ByteWriter + ?Sized>(
    program: &Compiled,
    plan: &[Source],
    bindings: &ProgramBindings,
    layout: &GpuInstancingLayout,
    batch: &crate::commands::InstancedBatch,
    floats: &[f32],
    values: &DrawValues,
    out: &mut W,
    map: impl Fn(u32) -> Option<usize>,
) {
    use crate::commands::{
        INSTANCED_BATCH_HAS_LIGHTMAP_ST, INSTANCED_BATCH_HAS_LOD_FADE,
        INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA,
    };

    if let Some(off) = layout.base_instance_id_offset
        && let Some(dst) = map(off)
    {
        write_checked(out, dst, &0i32.to_le_bytes());
    }
    if let Some(off) = layout.instance_count_offset
        && let Some(dst) = map(off)
    {
        write_checked(out, dst, &(batch.count as i32).to_le_bytes());
    }
    let count = batch.count as usize;
    let models_end = count.saturating_mul(16);
    if floats.len() < models_end {
        return;
    }
    let has_lm = batch.flags & INSTANCED_BATCH_HAS_LIGHTMAP_ST != 0;
    let has_lod = batch.flags & INSTANCED_BATCH_HAS_LOD_FADE != 0;
    let has_tp = batch.flags & INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA != 0;
    let lm_start = models_end;
    let lod_start = lm_start + if has_lm { count * 4 } else { 0 };
    let tp_start = lod_start + if has_lod { count * 2 } else { 0 };
    let names = instanced_builtin_names();

    const MAX_STACK_INV: usize = 64;
    let cache_inv = count <= MAX_STACK_INV
        && layout
            .fields
            .iter()
            .any(|f| matches!(f.kind, GpuInstancingFieldKind::WorldToObject))
        && layout
            .fields
            .iter()
            .any(|f| matches!(f.kind, GpuInstancingFieldKind::PrevWorldToObject));
    let mut cached_inv = [[0.0f32; 16]; MAX_STACK_INV];
    if cache_inv {
        for (i, slot) in cached_inv.iter_mut().take(count).enumerate() {
            let mut m = [0.0f32; 16];
            m.copy_from_slice(&floats[i * 16..(i + 1) * 16]);
            *slot = inverse(&m);
        }
    }

    for field in &layout.fields {
        let n = count.min(field.count as usize);
        if n == 0 {
            continue;
        }
        let Some(base_dst) = map(field.offset) else {
            continue;
        };
        let stride = field.stride as usize;
        match field.kind {
            GpuInstancingFieldKind::ObjectToWorld | GpuInstancingFieldKind::PrevObjectToWorld => {
                for i in 0..n {
                    let m = &floats[i * 16..(i + 1) * 16];
                    write_checked(out, base_dst + i * stride, bytemuck::cast_slice(m));
                }
            }
            GpuInstancingFieldKind::WorldToObject | GpuInstancingFieldKind::PrevWorldToObject => {
                if cache_inv {
                    for (i, inv) in cached_inv.iter().take(n).enumerate() {
                        write_checked(out, base_dst + i * stride, bytemuck::cast_slice(inv));
                    }
                } else {
                    for i in 0..n {
                        let mut m = [0.0f32; 16];
                        m.copy_from_slice(&floats[i * 16..(i + 1) * 16]);
                        let inv = inverse(&m);
                        write_checked(out, base_dst + i * stride, bytemuck::cast_slice(&inv));
                    }
                }
            }
            GpuInstancingFieldKind::LightmapST => {
                if has_lm && floats.len() >= lm_start + n * 4 {
                    for i in 0..n {
                        let st = &floats[lm_start + i * 4..lm_start + (i + 1) * 4];
                        write_checked(out, base_dst + i * stride, bytemuck::cast_slice(st));
                    }
                } else {
                    let st = draw_vec4_or(values, names.lightmap_st, [1.0, 1.0, 0.0, 0.0]);
                    let bytes = bytemuck::cast_slice(&st);
                    for i in 0..n {
                        write_checked(out, base_dst + i * stride, bytes);
                    }
                }
            }
            GpuInstancingFieldKind::LightmapIndex => {
                let zero = [0.0f32; 4];
                let bytes = bytemuck::cast_slice(&zero);
                for i in 0..n {
                    write_checked(out, base_dst + i * stride, bytes);
                }
            }
            GpuInstancingFieldKind::DynamicLightmapST => {
                let st = draw_vec4_or(values, names.dynamic_lightmap_st, [1.0, 1.0, 0.0, 0.0]);
                let bytes = bytemuck::cast_slice(&st);
                for i in 0..n {
                    write_checked(out, base_dst + i * stride, bytes);
                }
            }
            GpuInstancingFieldKind::LodFade => {
                if has_lod && floats.len() >= lod_start + n * 2 {
                    for i in 0..n {
                        let fade = &floats[lod_start + i * 2..lod_start + (i + 1) * 2];
                        write_checked(out, base_dst + i * stride, bytemuck::cast_slice(fade));
                    }
                } else {
                    let fade = draw_vec4_or(values, names.lod_fade, [1.0, 1.0, 0.0, 0.0]);
                    let bytes = bytemuck::cast_slice(&fade[..2]);
                    for i in 0..n {
                        write_checked(out, base_dst + i * stride, bytes);
                    }
                }
            }
            GpuInstancingFieldKind::RenderingLayer => {
                let rl = match values.get_prop(names.rendering_layer) {
                    Some(PropertyValue::Vector(v)) => v[0],
                    Some(PropertyValue::Float(f)) => *f,
                    _ => f32::from_bits(values.default_rendering_layer),
                };
                let bytes = rl.to_le_bytes();
                for i in 0..n {
                    write_checked(out, base_dst + i * stride, &bytes);
                }
            }
            GpuInstancingFieldKind::ShAr
            | GpuInstancingFieldKind::ShAg
            | GpuInstancingFieldKind::ShAb
            | GpuInstancingFieldKind::ShBr
            | GpuInstancingFieldKind::ShBg
            | GpuInstancingFieldKind::ShBb
            | GpuInstancingFieldKind::ShC
            | GpuInstancingFieldKind::ProbesOcclusion => {
                let (prop, def) = match field.kind {
                    GpuInstancingFieldKind::ShAr => (names.sh_ar, [0.0; 4]),
                    GpuInstancingFieldKind::ShAg => (names.sh_ag, [0.0; 4]),
                    GpuInstancingFieldKind::ShAb => (names.sh_ab, [0.0; 4]),
                    GpuInstancingFieldKind::ShBr => (names.sh_br, [0.0; 4]),
                    GpuInstancingFieldKind::ShBg => (names.sh_bg, [0.0; 4]),
                    GpuInstancingFieldKind::ShBb => (names.sh_bb, [0.0; 4]),
                    GpuInstancingFieldKind::ShC => (names.sh_c, [0.0; 4]),
                    GpuInstancingFieldKind::ProbesOcclusion => (names.probes_occlusion, [1.0; 4]),
                    _ => unreachable!(),
                };
                let v = draw_vec4_or(values, prop, def);
                let bytes = bytemuck::cast_slice(&v);
                for i in 0..n {
                    write_checked(out, base_dst + i * stride, bytes);
                }
            }
            GpuInstancingFieldKind::TerrainPatchInstanceData => {
                if has_tp && floats.len() >= tp_start + n * 4 {
                    for i in 0..n {
                        let tp = &floats[tp_start + i * 4..tp_start + (i + 1) * 4];
                        write_checked(out, base_dst + i * stride, bytemuck::cast_slice(tp));
                    }
                }
            }
            GpuInstancingFieldKind::CustomProp(u_idx) => {
                let u = &program.uniforms[u_idx];
                let u_name = bindings.uniform_names[u_idx];
                let tex_base = bindings.uniform_tex_base[u_idx];
                if let Some(val) = value(
                    u_name,
                    tex_base,
                    plan[u_idx],
                    values,
                    &bindings.texture_names,
                ) {
                    for i in 0..n {
                        write_value_at(u, base_dst + i * stride, &val, out);
                    }
                }
            }
        }
    }
}

/// Byte size of one uniform binding's `DRAW_SLOT`-aligned allocation in `CompiledPrograms::data`.
#[inline]
fn binding_alloc_size(size: u32) -> usize {
    ((size.max(16) as u64).div_ceil(DRAW_SLOT) * DRAW_SLOT) as usize
}

/// A program's uniform block as a material fills it (see [`CompiledPrograms::material_block`]).
fn material_block(
    program: &Compiled,
    plan: &[Source],
    layout: &ProgramBindings,
    material: &Material,
    lab: &ShaderLab,
    linear: bool,
) -> MaterialBlock {
    let n_bindings = layout.bindings.len();
    let mut binding_bytes: Vec<Vec<u8>> = vec![Vec::new(); n_bindings];
    let mut binding_shared_dynamic: Vec<Vec<DynamicUniform>> =
        (0..n_bindings).map(|_| Vec::new()).collect();
    let mut binding_per_draw_dynamic: Vec<Vec<DynamicUniform>> =
        (0..n_bindings).map(|_| Vec::new()).collect();
    let mut is_dynamic = vec![false; program.uniforms.len()];
    for (i, (u, source)) in program.uniforms.iter().zip(plan).enumerate() {
        if u.unread || u.count != 1 || u.stride > 0 {
            continue;
        }
        let k = layout.uniform_binding[i] as usize;
        let local = layout.uniform_local_offset[i];
        match static_value(&u.name, *source, material, lab, linear) {
            Some(value) => {
                if let Some(bytes) = binding_bytes.get_mut(k) {
                    if bytes.is_empty() {
                        // Pre-pad to `DRAW_SLOT` so draw-time packing copies with one
                        // `extend_from_slice` instead of zero-filling then overwriting.
                        bytes.resize(binding_alloc_size(layout.bindings[k].size), 0);
                    }
                    let size = layout.bindings[k].size as usize;
                    write_value_at(u, local as usize, &value, &mut bytes[..size]);
                }
            }
            None => {
                is_dynamic[i] = true;
                // Without a value of the material's (`static_value` found none), what `value`
                // goes on to.
                let shared = match *source {
                    Source::Builtin {
                        which: Builtin::GizmoColor,
                        ..
                    } => Shared::Draw,
                    Source::Builtin { which, .. } => Shared::Builtin(which),
                    Source::Named => {
                        if may_derive(&u.name) {
                            Shared::Global
                        } else {
                            Shared::GlobalOnly
                        }
                    }
                };
                let is_per_draw = match shared {
                    Shared::Draw => true,
                    Shared::Builtin(which) => which.varies_without_override(),
                    Shared::Global | Shared::GlobalOnly => {
                        u.name == SPRITE_COLOR || program.instanced_properties.contains(&u.name)
                    }
                };
                let target_list = if is_per_draw {
                    binding_per_draw_dynamic.get_mut(k)
                } else {
                    binding_shared_dynamic.get_mut(k)
                };
                if let Some(list) = target_list {
                    list.push(DynamicUniform {
                        index: i as u32,
                        local_offset: local,
                        shared,
                        global_slot: GlobalSlot::default(),
                    });
                }
            }
        }
    }
    let mut binding_material_dependent = Vec::with_capacity(n_bindings);
    let mut binding_globals_dependent = Vec::with_capacity(n_bindings);
    for (k, bp) in layout.bindings.iter().enumerate() {
        let has_static = !binding_bytes[k].is_empty();
        let has_material_array = bp.arrays.iter().any(|&i| {
            matches!(
                material.get(&program.uniforms[i as usize].name),
                Some(PropertyValue::Array { .. })
            )
        });
        let has_material_tex = bp
            .tex_derived_bases
            .iter()
            .any(|tex| lab.property(tex).is_some() || material.get(tex).is_some());
        binding_material_dependent.push(has_static || has_material_array || has_material_tex);
        let reads_globals = !bp.arrays.is_empty()
            || binding_shared_dynamic[k]
                .iter()
                .chain(binding_per_draw_dynamic[k].iter())
                .any(|d| matches!(d.shared, Shared::Global | Shared::GlobalOnly | Shared::Draw));
        binding_globals_dependent.push(reads_globals);
    }
    MaterialBlock {
        id: NEXT_MATERIAL_BLOCK_ID.fetch_add(1, std::sync::atomic::Ordering::Relaxed),
        binding_bytes,
        binding_shared_dynamic,
        binding_per_draw_dynamic,
        is_dynamic,
        binding_material_dependent,
        binding_globals_dependent,
    }
}

/// Evaluates and writes one list of [`DynamicUniform`] entries into `out` using `values`.
/// When `strip_overrides` is true and `values.overrides` is non-empty, only the rare
/// `Shared::Global` derived fallback and `Shared::Draw` paths clear `overrides` lazily, avoiding
/// copying the 560-byte `DrawValues` struct on every draw.
#[allow(clippy::too_many_arguments)]
fn write_dynamic_list<W: ByteWriter + ?Sized>(
    program: &Compiled,
    plan: &[Source],
    layout: &ProgramBindings,
    dynamics: &[DynamicUniform],
    values: &DrawValues,
    strip_overrides: bool,
    cam: &CachedCamera,
    out: &mut W,
) {
    let needs_strip = strip_overrides && !values.overrides.is_empty();
    for entry in dynamics {
        let i = entry.index as usize;
        let u = &program.uniforms[i];
        let u_name = layout.uniform_names[i];
        let tex_base = layout.uniform_tex_base[i];
        let local = entry.local_offset as usize;
        let val = match entry.shared {
            Shared::Builtin(which) => builtin_value(
                which,
                u_name,
                tex_base,
                values,
                &layout.texture_names,
                Some(cam),
            ),
            Shared::Global => global_value(entry.global_slot.find(
                values.globals,
                values.globals_index,
                u_name,
            ))
            .or_else(|| {
                if needs_strip {
                    let shared = DrawValues {
                        overrides: &[],
                        ..*values
                    };
                    derived_value(u_name.as_str(), tex_base, &shared, &layout.texture_names)
                } else {
                    derived_value(u_name.as_str(), tex_base, values, &layout.texture_names)
                }
            }),
            Shared::GlobalOnly => global_value(entry.global_slot.find(
                values.globals,
                values.globals_index,
                u_name,
            )),
            Shared::Draw => {
                if needs_strip {
                    let shared = DrawValues {
                        overrides: &[],
                        ..*values
                    };
                    write_uniform_at(
                        program,
                        plan,
                        u_name,
                        tex_base,
                        &layout.texture_names,
                        i,
                        local,
                        &shared,
                        out,
                    );
                } else {
                    write_uniform_at(
                        program,
                        plan,
                        u_name,
                        tex_base,
                        &layout.texture_names,
                        i,
                        local,
                        values,
                        out,
                    );
                }
                continue;
            }
        };
        if let Some(val) = val {
            write_value_at(u, local, &val, out);
        }
    }
}

/// Copies any bound constant buffers belonging to binding `bp` into `out`.
fn write_binding_blocks<W: ByteWriter + ?Sized>(
    program: &Compiled,
    block_names: &[PropName],
    bp: &BindingPlan,
    values: &DrawValues,
    out: &mut W,
) {
    let out_len = out.byte_len();
    for &bi in &bp.blocks {
        let b = &program.blocks[bi as usize];
        let Some(cb) = (values.constant_buffer)(block_names[bi as usize]) else {
            continue;
        };
        let start = b.offset.saturating_sub(bp.offset) as usize;
        let end = (start + b.size as usize).min(out_len);
        if end > start {
            let n = (end - start).min(cb.bytes.len());
            out.write_at(start, &cb.bytes[..n]);
        }
    }
}

/// Computes the [`SharedBindingKey`] (and `cbuffers_hash`) for binding `k` of `program_id`.
#[allow(clippy::too_many_arguments)]
fn binding_cache_key(
    program_id: u32,
    block_names: &[PropName],
    k: usize,
    bp: &BindingPlan,
    block: &MaterialBlock,
    values: &DrawValues,
    cam: &CachedCamera,
    has_constant_buffers: bool,
) -> (SharedBindingKey, u64) {
    use std::hash::{Hash, Hasher};
    let mut cbuffers_hash = 0u64;
    if has_constant_buffers && !bp.blocks.is_empty() {
        let mut hasher: Option<rustc_hash::FxHasher> = None;
        for &bi in &bp.blocks {
            if let Some(cb) = (values.constant_buffer)(block_names[bi as usize]) {
                let h = hasher.get_or_insert_with(Default::default);
                bi.hash(h);
                cb.handle.hash(h);
                cb.revision.hash(h);
                cb.bytes.len().hash(h);
            }
        }
        if let Some(h) = hasher {
            cbuffers_hash = h.finish() | 1;
        }
    }
    let key = SharedBindingKey {
        program_id,
        binding: k as u8,
        camera_id: if bp.has_camera_builtin { cam.id } else { 0 },
        globals_revision: if block.binding_globals_dependent[k] {
            values.globals_revision
        } else {
            0
        },
        textures_generation: if bp.has_texel_size {
            values.textures_generation
        } else {
            0
        },
        main_texture_handle: if bp.has_main_tex_derived {
            values.main_texture_handle
        } else {
            0
        },
        material_key: if block.binding_material_dependent[k] {
            block.id
        } else {
            0
        },
        cbuffers_hash,
    };
    (key, cbuffers_hash)
}

/// Allocates and fills one draw's uniform bindings in `caches.data`.
/// - Standalone bound constant buffers are shared across all programs by `(handle, revision, size)`.
/// - Non-per-draw bindings without draw overrides are shared by [`SharedBindingKey`] (including
///   for instanced replay draws, since neither instanced properties nor draw overrides touch them).
/// - Non-per-draw bindings with simple scalar/vector/matrix draw overrides are deduplicated
///   collision-free by `(SharedBindingKey, exact override words)` so identical property blocks
///   (e.g. shared wind parameters across foliage draws) reuse one GPU uniform slab.
/// - Per-draw and uncached bindings copy a pass-wide base template (static bytes + material/global
///   arrays + shared dynamics + bound constant buffers) in one `memcpy` and write only truly
///   per-draw uniforms and draw overrides.
#[cfg(test)]
#[allow(clippy::too_many_arguments)]
fn push_program_uniforms(
    program_id: u32,
    program: &Compiled,
    plan: &[Source],
    layout: &ProgramBindings,
    block: Option<&MaterialBlock>,
    values: &DrawValues,
    cam: &CachedCamera,
    caches: &mut UniformCaches,
) -> DrawOffsets {
    let allow_identity = !program.keywords.iter().any(|k| k == "INSTANCING_ON");
    let dots = super::dots::DotsLayout::of(program);
    push_program_uniforms_with_hints(
        program_id,
        program,
        plan,
        layout,
        &dots,
        block,
        values,
        cam,
        true,
        allow_identity,
        None,
        caches,
    )
    .0
}

#[inline]
fn is_identity_matrix(m: &[f32; 16]) -> bool {
    const ID: [u32; 16] = [
        1.0f32.to_bits(),
        0,
        0,
        0,
        0,
        1.0f32.to_bits(),
        0,
        0,
        0,
        0,
        1.0f32.to_bits(),
        0,
        0,
        0,
        0,
        1.0f32.to_bits(),
    ];
    let mut i = 0;
    while i < 16 {
        if m[i].to_bits() != ID[i] {
            return false;
        }
        i += 1;
    }
    true
}

#[inline]
fn is_white_color(c: &[f32; 4]) -> bool {
    const ONE: u32 = 1.0f32.to_bits();
    c[0].to_bits() == ONE && c[1].to_bits() == ONE && c[2].to_bits() == ONE && c[3].to_bits() == ONE
}

#[allow(clippy::too_many_arguments)]
fn push_program_uniforms_with_hints(
    program_id: u32,
    program: &Compiled,
    plan: &[Source],
    layout: &ProgramBindings,
    dots: &super::dots::DotsLayout,
    block: Option<&MaterialBlock>,
    values: &DrawValues,
    cam: &CachedCamera,
    has_constant_buffers: bool,
    allow_identity_cache: bool,
    dots_hint: Option<DotsPushHint>,
    caches: &mut UniformCaches,
) -> (DrawOffsets, bool) {
    use std::hash::{Hash, Hasher};

    let mut offsets = [0u32; MAX_UNIFORM_BINDINGS];
    let mut sink = UniformSink::new(
        caches.mapped_active.as_mut(),
        &mut caches.draw_scratch,
        &mut caches.data,
        caches.fallback_dst_offset,
    );
    if layout.bindings.is_empty() {
        let slot = *caches
            .empty_slot
            .get_or_insert_with(|| sink.append_zeroes(DRAW_SLOT as usize));
        offsets[0] = slot;
        return (DrawOffsets { offsets, count: 0 }, false);
    }

    // Resolve all taken draw overrides against `layout.override_targets` in one pass using integer
    // `PropName` IDs so later stages avoid re-hashing every override name.
    caches.override_scratch.clear();
    let mut override_mask = 0u8;
    let mut array_override_mask = 0u8;
    let mut simple_overrides =
        values.instance.is_none() && !values.instance_empty && values.element.is_none();
    let mut any_non_tex_derived = false;
    if block.is_some() && !values.overrides.is_empty() {
        let empty_key = if values.hidden.is_none()
            && let Some(hint) = dots_hint
            && let Some((p_start, p_len)) = hint.props_range
        {
            Some((program_id, p_start, p_len))
        } else {
            None
        };
        if empty_key.is_none() || caches.last_empty_override != empty_key {
            let hidden = values.hidden;
            for (idx, (property, value)) in values.overrides.iter().enumerate() {
                if hidden == Some(*property) {
                    continue;
                }
                let bidx = (property.id() as usize) & 511;
                if (layout.override_bits[bidx >> 6] >> (bidx & 63)) & 1 == 0 {
                    continue;
                }
                if let Some(target) = layout.find_override(*property) {
                    override_mask |= target.binding_mask;
                    array_override_mask |= target.array_binding_mask;
                    if !matches!(
                        value,
                        PropertyValue::Float(_)
                            | PropertyValue::Int(_)
                            | PropertyValue::Vector(_)
                            | PropertyValue::Matrix(_)
                    ) {
                        simple_overrides = false;
                    }
                    if target.is_tex_derived_base()
                        && !matches!(value, PropertyValue::Texture { .. })
                    {
                        any_non_tex_derived = true;
                    }
                    caches.override_scratch.push((idx as u32, target));
                }
            }
            if let Some(k) = empty_key
                && caches.override_scratch.is_empty()
            {
                caches.last_empty_override = Some(k);
            }
        }
    }

    let can_cache_draw = block.is_some() && values.element.is_none();
    let is_identity_plain = allow_identity_cache
        && can_cache_draw
        && values.instance.is_none()
        && !values.instance_empty
        && !values.gizmo_draw
        && values.hidden.is_none()
        && values.default_rendering_layer == 1
        && is_identity_matrix(&values.model)
        && is_white_color(&values.color)
        && is_white_color(&values.sprite_color);

    let can_cache_all_dots_metadata = layout.all_dots_metadata_cacheable
        && dots_hint.and_then(|h| h.props_range).is_some()
        && (layout.all_dots_metadata_standalone
            || (is_identity_plain && (override_mask & layout.dots_metadata_mask) == 0));

    let mut shared_mask = 0u8;
    let mut templated_mask = 0u8;
    let mut cb_present_mask = 0u8;
    let mut dots_metadata_handled_mask = 0u8;
    let mut pending_cache: [std::mem::MaybeUninit<(SharedBindingKey, u32)>; MAX_UNIFORM_BINDINGS] =
        [const { std::mem::MaybeUninit::uninit() }; MAX_UNIFORM_BINDINGS];
    let mut pending_count = 0usize;
    let mut pending_identity_cache: [std::mem::MaybeUninit<(SharedBindingKey, u32)>;
        MAX_UNIFORM_BINDINGS] = [const { std::mem::MaybeUninit::uninit() }; MAX_UNIFORM_BINDINGS];
    let mut pending_identity_count = 0usize;
    let mut pending_dots_identity_cache: [std::mem::MaybeUninit<(SharedBindingKey, u32, u32, u32)>;
        MAX_UNIFORM_BINDINGS] = [const { std::mem::MaybeUninit::uninit() }; MAX_UNIFORM_BINDINGS];
    let mut pending_dots_identity_count = 0usize;
    let mut pending_override_cache: [std::mem::MaybeUninit<(u64, SharedBindingKey, u32, u32, u32)>;
        MAX_UNIFORM_BINDINGS] = [const { std::mem::MaybeUninit::uninit() }; MAX_UNIFORM_BINDINGS];
    let mut pending_override_count = 0usize;

    for (k, bp) in layout.bindings.iter().enumerate() {
        let bit = if k < MAX_UNIFORM_BINDINGS {
            1u8 << k
        } else {
            0
        };
        let alloc = binding_alloc_size(bp.size);

        // Fast path 0a: standalone DOTS visibility array — allocate only the active prefix
        // (`max(4, visible.len()) * 16` rounded to `DRAW_SLOT`) instead of zero-copying all 16 KB.
        // The GPU uniform buffer reserves `max_tail_pad` bytes at the end so every binding's
        // `dynamic_offset + bp.size <= buffer.size()` remains valid.
        if bp.is_standalone_dots_visibility
            && let Some(hint) = dots_hint
        {
            let used_bytes = hint.vis_elements.saturating_mul(16).min(bp.size as usize);
            let compact_alloc = binding_alloc_size(used_bytes as u32).min(alloc);
            offsets[k] = sink.append_zeroes(compact_alloc);
            shared_mask |= bit;
            caches.max_tail_pad = caches.max_tail_pad.max((alloc - compact_alloc) as u64);
            continue;
        }

        // Fast path 0b: standalone DOTS metadata cbuffer — deduplicate per `(program, binding,
        // draw.properties range)` across draws sharing immutable batch properties.
        if bp.is_standalone_dots_metadata
            && can_cache_all_dots_metadata
            && let Some(hint) = dots_hint
            && let Some((p_start, p_len)) = hint.props_range
        {
            let mkey = (program_id, k as u8, p_start, p_len);
            if let Some((last_k, cached_at)) = caches.last_dots_metadata
                && last_k == mkey
            {
                offsets[k] = cached_at;
                shared_mask |= bit;
                dots_metadata_handled_mask |= bit;
                continue;
            }
            if let Some(&cached_at) = caches.shared_dots_metadata.get(&mkey) {
                caches.last_dots_metadata = Some((mkey, cached_at));
                offsets[k] = cached_at;
                shared_mask |= bit;
                dots_metadata_handled_mask |= bit;
                continue;
            }
            let at = sink.append_zeroes(alloc);
            {
                let out = sink.binding_mut(at, bp.size as usize);
                dots.write_metadata_in_binding(bp.offset, bp.size, values.overrides, out);
            }
            caches.shared_dots_metadata.insert(mkey, at);
            caches.last_dots_metadata = Some((mkey, at));
            offsets[k] = at;
            shared_mask |= bit;
            dots_metadata_handled_mask |= bit;
            continue;
        }

        // Fast path 1: standalone bound constant buffer (shared across programs by buffer revision).
        if has_constant_buffers
            && (override_mask & bit) == 0
            && let Some(block_name) = bp.standalone_block
            && let Some(cb) = (values.constant_buffer)(block_name)
            && cb.bytes.len() >= bp.size as usize
        {
            shared_mask |= bit;
            let key = (cb.handle, cb.revision, bp.size);
            offsets[k] = *caches.shared_constants.entry(key).or_insert_with(|| {
                let n = bp.size as usize;
                sink.append_slice_padded(&cb.bytes[..n], alloc)
            });
            continue;
        }

        if let Some(block) = block
            && can_cache_draw
        {
            let (key, cbuffers_hash) = binding_cache_key(
                program_id,
                &layout.block_names,
                k,
                bp,
                block,
                values,
                cam,
                has_constant_buffers,
            );
            if cbuffers_hash != 0 {
                cb_present_mask |= bit;
            }

            // Fast path 2: general non-per-draw binding cache (pass-wide globals, light/probe
            // arrays). Also applies to instanced replay draws since `!bp.has_per_draw_builtin`
            // and `(override_mask & bit) == 0` guarantee no instanced/override uniform lies here.
            if !bp.has_per_draw_builtin && (override_mask & bit) == 0 {
                if k < MAX_UNIFORM_BINDINGS
                    && let Some((last_key, cached_at)) = caches.last_shared_binding[k]
                    && last_key == key
                {
                    offsets[k] = cached_at;
                    shared_mask |= bit;
                    continue;
                }
                if let Some(&cached_at) = caches.shared_bindings.get(&key) {
                    if k < MAX_UNIFORM_BINDINGS {
                        caches.last_shared_binding[k] = Some((key, cached_at));
                    }
                    offsets[k] = cached_at;
                    shared_mask |= bit;
                    continue;
                }
                let at = if let Some(src) = block.binding_bytes.get(k)
                    && !src.is_empty()
                {
                    debug_assert_eq!(src.len(), alloc);
                    sink.append_slice(src)
                } else {
                    sink.append_zeroes(alloc)
                };
                offsets[k] = at;
                if pending_count < MAX_UNIFORM_BINDINGS {
                    pending_cache[pending_count].write((key, at));
                    pending_count += 1;
                }
                continue;
            }

            // Fast path 2b: identity-model per-draw binding dedup (rootless static batches and
            // DOTS draws sharing identical camera, globals, material, and DOTS metadata range).
            let mut identity_cache_key: Option<SharedBindingKey> = None;
            let mut dots_identity_cache_key: Option<(SharedBindingKey, u32, u32)> = None;
            if bp.has_per_draw_builtin
                && !bp.has_per_draw_dots
                && (override_mask & bit) == 0
                && is_identity_plain
            {
                let id_key = SharedBindingKey {
                    camera_id: cam.id,
                    ..key
                };
                if !bp.has_dots_metadata {
                    if k < MAX_UNIFORM_BINDINGS
                        && let Some((last_key, cached_at)) = caches.last_identity_binding[k]
                        && last_key == id_key
                    {
                        offsets[k] = cached_at;
                        shared_mask |= bit;
                        continue;
                    }
                    if let Some(&cached_at) = caches.shared_identity_bindings.get(&id_key) {
                        if k < MAX_UNIFORM_BINDINGS {
                            caches.last_identity_binding[k] = Some((id_key, cached_at));
                        }
                        offsets[k] = cached_at;
                        shared_mask |= bit;
                        continue;
                    }
                    identity_cache_key = Some(id_key);
                } else if can_cache_all_dots_metadata
                    && let Some((p_start, p_len)) = dots_hint.and_then(|h| h.props_range)
                {
                    let dkey = (id_key, p_start, p_len);
                    if k < MAX_UNIFORM_BINDINGS
                        && let Some((last_key, cached_at)) = caches.last_dots_identity_binding[k]
                        && last_key == dkey
                    {
                        offsets[k] = cached_at;
                        shared_mask |= bit;
                        dots_metadata_handled_mask |= bit;
                        continue;
                    }
                    if let Some(&cached_at) = caches.shared_dots_identity_bindings.get(&dkey) {
                        if k < MAX_UNIFORM_BINDINGS {
                            caches.last_dots_identity_binding[k] = Some((dkey, cached_at));
                        }
                        offsets[k] = cached_at;
                        shared_mask |= bit;
                        dots_metadata_handled_mask |= bit;
                        continue;
                    }
                    dots_identity_cache_key = Some(dkey);
                }
            }

            // Fast path 3: collision-free override-keyed dedup for non-per-draw bindings with
            // simple scalar/vector/matrix draw overrides (e.g. shared wind parameters).
            let mut override_cache_entry: Option<(u64, u32, u32)> = None;
            if !bp.has_per_draw_builtin
                && (override_mask & bit) != 0
                && simple_overrides
                && !any_non_tex_derived
            {
                caches.override_sig_scratch.clear();
                let mut valid = true;
                for &(idx, target) in caches.override_scratch.iter() {
                    if (target.binding_mask & bit) == 0 {
                        continue;
                    }
                    if target.direct_uniform == u32::MAX {
                        valid = false;
                        break;
                    }
                    caches.override_sig_scratch.push(target.direct_uniform);
                    match &values.overrides[idx as usize].1 {
                        PropertyValue::Float(f) => {
                            caches.override_sig_scratch.push(1);
                            caches.override_sig_scratch.push(f.to_bits());
                        }
                        PropertyValue::Int(v) => {
                            caches.override_sig_scratch.push(2);
                            caches.override_sig_scratch.push(*v as u32);
                        }
                        PropertyValue::Vector(v) => {
                            caches.override_sig_scratch.push(3);
                            for x in v {
                                caches.override_sig_scratch.push(x.to_bits());
                            }
                        }
                        PropertyValue::Matrix(m) => {
                            caches.override_sig_scratch.push(4);
                            for x in m {
                                caches.override_sig_scratch.push(x.to_bits());
                            }
                        }
                        _ => {
                            valid = false;
                            break;
                        }
                    }
                }
                if valid && !caches.override_sig_scratch.is_empty() {
                    let mut hasher = rustc_hash::FxHasher::default();
                    key.hash(&mut hasher);
                    caches.override_sig_scratch.as_slice().hash(&mut hasher);
                    let sig_hash = hasher.finish();
                    if let Some(&(_, _, _, cached_at)) =
                        caches
                            .shared_override_bindings
                            .find(sig_hash, |&(k2, start, len, _)| {
                                k2 == key
                                    && caches.override_key_arena
                                        [start as usize..(start + len) as usize]
                                        == *caches.override_sig_scratch.as_slice()
                            })
                    {
                        offsets[k] = cached_at;
                        shared_mask |= bit;
                        continue;
                    }
                    let arena_start = caches.override_key_arena.len() as u32;
                    let arena_len = caches.override_sig_scratch.len() as u32;
                    caches
                        .override_key_arena
                        .extend_from_slice(&caches.override_sig_scratch);
                    override_cache_entry = Some((sig_hash, arena_start, arena_len));
                }
            }

            // Fast path 4: pass-wide base template for per-draw or override-miss bindings.
            // Material bytes + material/global arrays + shared dynamic uniforms + bound constant
            // buffers are packed once per pass into `template_data`, then copied in one `memcpy`.
            // Skip templating when a draw overrides an array uniform in this binding so shorter
            // array overrides or non-Array overrides never inherit stale tail elements from the
            // baked material/global array template.
            let has_array_override = (array_override_mask & bit) != 0;
            if !has_array_override {
                let (tpl_start, tpl_len) = if k < MAX_UNIFORM_BINDINGS
                    && let Some((last_key, s, l)) = caches.last_binding_template[k]
                    && last_key == key
                {
                    (s, l)
                } else {
                    let entry = *caches.binding_templates.entry(key).or_insert_with(|| {
                        let start = caches.template_data.len();
                        if let Some(src) = block.binding_bytes.get(k)
                            && !src.is_empty()
                        {
                            debug_assert_eq!(src.len(), alloc);
                            caches.template_data.extend_from_slice(src);
                        } else {
                            caches.template_data.resize(start + alloc, 0);
                        }
                        let out = &mut caches.template_data[start..start + bp.size as usize];
                        for &i in &bp.arrays {
                            let u = &program.uniforms[i as usize];
                            let u_name = layout.uniform_names[i as usize];
                            let val = match values.material.get_prop(u_name) {
                                Some(v @ PropertyValue::Array { .. }) => Some(v),
                                _ => values
                                    .globals_index
                                    .find(values.globals, u_name)
                                    .filter(|v| matches!(v, PropertyValue::Array { .. })),
                            };
                            if let Some(PropertyValue::Array { components, data }) = val {
                                write_array_at(
                                    u,
                                    layout.uniform_local_offset[i as usize] as usize,
                                    *components,
                                    data,
                                    out,
                                );
                            }
                        }
                        if let Some(dynamics) = block.binding_shared_dynamic.get(k)
                            && !dynamics.is_empty()
                        {
                            write_dynamic_list(
                                program, plan, layout, dynamics, values, true, cam, out,
                            );
                        }
                        if cbuffers_hash != 0 {
                            write_binding_blocks(program, &layout.block_names, bp, values, out);
                        }
                        (start as u32, alloc as u32)
                    });
                    if k < MAX_UNIFORM_BINDINGS {
                        caches.last_binding_template[k] = Some((key, entry.0, entry.1));
                    }
                    entry
                };
                let at = sink.append_slice(
                    &caches.template_data[tpl_start as usize..(tpl_start + tpl_len) as usize],
                );
                offsets[k] = at;
                templated_mask |= bit;
                if let Some(id_key) = identity_cache_key
                    && pending_identity_count < MAX_UNIFORM_BINDINGS
                {
                    pending_identity_cache[pending_identity_count].write((id_key, at));
                    pending_identity_count += 1;
                }
                if let Some((id_key, p_start, p_len)) = dots_identity_cache_key
                    && pending_dots_identity_count < MAX_UNIFORM_BINDINGS
                {
                    pending_dots_identity_cache[pending_dots_identity_count]
                        .write((id_key, p_start, p_len, at));
                    pending_dots_identity_count += 1;
                }
                if let Some((sig_hash, arena_start, arena_len)) = override_cache_entry
                    && pending_override_count < MAX_UNIFORM_BINDINGS
                {
                    pending_override_cache[pending_override_count].write((
                        sig_hash,
                        key,
                        arena_start,
                        arena_len,
                        at,
                    ));
                    pending_override_count += 1;
                }
                continue;
            }
        }

        let at = if let Some(block) = block
            && let Some(src) = block.binding_bytes.get(k)
            && !src.is_empty()
        {
            debug_assert_eq!(src.len(), alloc);
            sink.append_slice(src)
        } else {
            sink.append_zeroes(alloc)
        };
        offsets[k] = at;
    }

    // Arrays in non-shared, non-templated bindings (templated bindings have no draw array
    // overrides and already contain material/global arrays).
    for (k, bp) in layout.bindings.iter().enumerate() {
        let bit = if k < MAX_UNIFORM_BINDINGS {
            1u8 << k
        } else {
            0
        };
        if (shared_mask | templated_mask) & bit != 0 || bp.arrays.is_empty() {
            continue;
        }
        let out = sink.binding_mut(offsets[k], bp.size as usize);
        for &i in &bp.arrays {
            let u = &program.uniforms[i as usize];
            let u_name = layout.uniform_names[i as usize];
            let value = match values.get_prop(u_name) {
                Some(value @ PropertyValue::Array { .. }) => Some(value),
                _ => values
                    .globals_index
                    .find(values.globals, u_name)
                    .filter(|value| matches!(value, PropertyValue::Array { .. })),
            };
            if let Some(PropertyValue::Array { components, data }) = value {
                write_array_at(
                    u,
                    layout.uniform_local_offset[i as usize] as usize,
                    *components,
                    data,
                    out,
                );
            }
        }
    }

    match block {
        Some(block) => {
            // Dynamic uniforms for non-shared bindings: templated bindings already hold
            // `binding_shared_dynamic`, so only `binding_per_draw_dynamic` runs per draw.
            let mut templated_cb_dirty = 0u8;
            for k in 0..layout.bindings.len() {
                let bit = if k < MAX_UNIFORM_BINDINGS {
                    1u8 << k
                } else {
                    0
                };
                if shared_mask & bit != 0 {
                    continue;
                }
                let out = sink.binding_mut(offsets[k], layout.bindings[k].size as usize);
                if templated_mask & bit == 0 {
                    let shared_dyn = &block.binding_shared_dynamic[k];
                    if !shared_dyn.is_empty() {
                        write_dynamic_list(
                            program, plan, layout, shared_dyn, values, true, cam, out,
                        );
                    }
                }
                let per_draw_dyn = &block.binding_per_draw_dynamic[k];
                if !per_draw_dyn.is_empty() {
                    write_dynamic_list(program, plan, layout, per_draw_dyn, values, true, cam, out);
                    if templated_mask & bit != 0 && cb_present_mask & bit != 0 {
                        templated_cb_dirty |= bit;
                    }
                }
            }
            // The draw's own properties over the material's, written when a full fill writes them:
            // the `_ST` / `_TexelSize` the draw fills of an override that is no texture (they
            // derive from the texture property's name) before the bound constant buffers; each
            // uniform of an override's name, and the `_ST` / `_TexelSize` of a texture override,
            // after them.
            let redo_derived = |sink: &mut UniformSink<'_>, i: u32, texture: bool| -> u8 {
                if i != u32::MAX && (texture || block.is_dynamic[i as usize]) {
                    let k = layout.uniform_binding[i as usize] as usize;
                    let bit = if k < MAX_UNIFORM_BINDINGS {
                        1u8 << k
                    } else {
                        0
                    };
                    if shared_mask & bit == 0 {
                        let local = layout.uniform_local_offset[i as usize] as usize;
                        let out = sink.binding_mut(offsets[k], layout.bindings[k].size as usize);
                        write_uniform_at(
                            program,
                            plan,
                            layout.uniform_names[i as usize],
                            layout.uniform_tex_base[i as usize],
                            &layout.texture_names,
                            i as usize,
                            local,
                            values,
                            out,
                        );
                        return bit;
                    }
                }
                0
            };
            if any_non_tex_derived {
                for &(idx, target) in caches.override_scratch.iter() {
                    if target.is_tex_derived_base()
                        && !matches!(
                            values.overrides[idx as usize].1,
                            PropertyValue::Texture { .. }
                        )
                    {
                        templated_cb_dirty |= redo_derived(&mut sink, target.tex_st_uniform, false);
                        templated_cb_dirty |=
                            redo_derived(&mut sink, target.tex_size_uniform, false);
                    }
                }
            }
            if has_constant_buffers {
                for (k, bp) in layout.bindings.iter().enumerate() {
                    let bit = if k < MAX_UNIFORM_BINDINGS {
                        1u8 << k
                    } else {
                        0
                    };
                    if shared_mask & bit != 0 {
                        continue;
                    }
                    // Templated bindings already copied their bound constant buffers unless a
                    // per-draw dynamic uniform, array override, or non-tex derived suffix ran after.
                    if templated_mask & bit != 0
                        && (cb_present_mask & bit == 0 || templated_cb_dirty & bit == 0)
                    {
                        continue;
                    }
                    let out = sink.binding_mut(offsets[k], bp.size as usize);
                    write_binding_blocks(program, &layout.block_names, bp, values, out);
                }
            }
            if !caches.override_scratch.is_empty() {
                if simple_overrides {
                    // Every matching taken override is a plain scalar/vector/matrix and this draw
                    // is not instanced: forward writes overwrite earlier duplicates identically to
                    // `override_of` without O(N^2) reverse scans or duplicate hash lookups.
                    for &(idx, target) in caches.override_scratch.iter() {
                        if target.direct_uniform == u32::MAX {
                            continue;
                        }
                        let i = target.direct_uniform as usize;
                        let k = layout.uniform_binding[i] as usize;
                        if shared_mask & (1 << k) != 0 {
                            continue;
                        }
                        let u = &program.uniforms[i];
                        let local = layout.uniform_local_offset[i] as usize;
                        let out = sink.binding_mut(offsets[k], layout.bindings[k].size as usize);
                        let value = &values.overrides[idx as usize].1;
                        let direct = match (plan[i], value) {
                            (Source::Named, PropertyValue::Float(f)) => {
                                Some(Value::Vector([*f; 4]))
                            }
                            (Source::Named, PropertyValue::Int(v)) => {
                                Some(Value::Vector([*v as f32; 4]))
                            }
                            (Source::Named, PropertyValue::Vector(v)) => Some(Value::Vector(*v)),
                            (Source::Named, PropertyValue::Matrix(m)) => Some(Value::Matrix(*m)),
                            (
                                Source::Builtin {
                                    properties_first: true,
                                    ..
                                },
                                PropertyValue::Float(f),
                            ) => Some(Value::Vector([*f; 4])),
                            (
                                Source::Builtin {
                                    properties_first: true,
                                    ..
                                },
                                PropertyValue::Vector(v),
                            ) => Some(Value::Vector(*v)),
                            (
                                Source::Builtin {
                                    properties_first: true,
                                    ..
                                },
                                PropertyValue::Matrix(m),
                            ) => Some(Value::Matrix(*m)),
                            _ => None,
                        };
                        if let Some(val) = direct {
                            write_value_at(u, local, &val, out);
                        } else {
                            write_uniform_at(
                                program,
                                plan,
                                layout.uniform_names[i],
                                layout.uniform_tex_base[i],
                                &layout.texture_names,
                                i,
                                local,
                                values,
                                out,
                            );
                        }
                    }
                } else {
                    for &(idx, target) in caches.override_scratch.iter() {
                        if target.direct_uniform != u32::MAX {
                            let i = target.direct_uniform as usize;
                            let k = layout.uniform_binding[i] as usize;
                            if shared_mask & (1 << k) == 0 {
                                let local = layout.uniform_local_offset[i] as usize;
                                let out =
                                    sink.binding_mut(offsets[k], layout.bindings[k].size as usize);
                                write_uniform_at(
                                    program,
                                    plan,
                                    layout.uniform_names[i],
                                    layout.uniform_tex_base[i],
                                    &layout.texture_names,
                                    i,
                                    local,
                                    values,
                                    out,
                                );
                            }
                        }
                        if target.is_tex_derived_base()
                            && matches!(
                                values.overrides[idx as usize].1,
                                PropertyValue::Texture { .. }
                            )
                        {
                            redo_derived(&mut sink, target.tex_st_uniform, true);
                            redo_derived(&mut sink, target.tex_size_uniform, true);
                        }
                    }
                }
            }
        }
        None => {
            for i in 0..program.uniforms.len() {
                let k = layout.uniform_binding[i] as usize;
                if shared_mask & (1 << k) != 0 {
                    continue;
                }
                let local = layout.uniform_local_offset[i] as usize;
                let out = sink.binding_mut(offsets[k], layout.bindings[k].size as usize);
                write_uniform_at(
                    program,
                    plan,
                    layout.uniform_names[i],
                    layout.uniform_tex_base[i],
                    &layout.texture_names,
                    i,
                    local,
                    values,
                    out,
                );
            }
            if has_constant_buffers {
                for (k, bp) in layout.bindings.iter().enumerate() {
                    if shared_mask & (1 << k) != 0 {
                        continue;
                    }
                    let out = sink.binding_mut(offsets[k], bp.size as usize);
                    write_binding_blocks(program, &layout.block_names, bp, values, out);
                }
            }
        }
    }

    for item in &pending_cache[..pending_count] {
        // SAFETY: slots `0..pending_count` were initialized above.
        let (key, at) = unsafe { item.assume_init() };
        caches.shared_bindings.insert(key, at);
        let bk = key.binding as usize;
        if bk < MAX_UNIFORM_BINDINGS {
            caches.last_shared_binding[bk] = Some((key, at));
        }
    }
    for item in &pending_identity_cache[..pending_identity_count] {
        // SAFETY: slots `0..pending_identity_count` were initialized above.
        let (key, at) = unsafe { item.assume_init() };
        caches.shared_identity_bindings.insert(key, at);
        let bk = key.binding as usize;
        if bk < MAX_UNIFORM_BINDINGS {
            caches.last_identity_binding[bk] = Some((key, at));
        }
    }
    for item in &pending_dots_identity_cache[..pending_dots_identity_count] {
        // SAFETY: slots `0..pending_dots_identity_count` were initialized above.
        let (key, p_start, p_len, at) = unsafe { item.assume_init() };
        let bk = key.binding as usize;
        let bp = &layout.bindings[bk];
        {
            let out = sink.binding_mut(at, bp.size as usize);
            dots.write_metadata_in_binding(bp.offset, bp.size, values.overrides, out);
        }
        let dkey = (key, p_start, p_len);
        caches.shared_dots_identity_bindings.insert(dkey, at);
        if bk < MAX_UNIFORM_BINDINGS {
            caches.last_dots_identity_binding[bk] = Some((dkey, at));
            dots_metadata_handled_mask |= 1u8 << bk;
        }
    }
    for item in &pending_override_cache[..pending_override_count] {
        // SAFETY: slots `0..pending_override_count` were initialized above.
        let (sig_hash, key, arena_start, arena_len, at) = unsafe { item.assume_init() };
        let arena = &caches.override_key_arena;
        caches.shared_override_bindings.insert_unique(
            sig_hash,
            (key, arena_start, arena_len, at),
            |&(k2, s2, l2, _)| {
                let mut h = rustc_hash::FxHasher::default();
                k2.hash(&mut h);
                arena[s2 as usize..(s2 + l2) as usize].hash(&mut h);
                h.finish()
            },
        );
    }

    let metadata_prewritten = layout.all_dots_metadata_cacheable
        && (dots_metadata_handled_mask & layout.dots_metadata_mask) == layout.dots_metadata_mask;
    (
        DrawOffsets {
            offsets,
            count: layout.bindings.len() as u8,
        },
        metadata_prewritten,
    )
}

/// The uniforms a texture property's name gives: its scale and offset, and its size.
#[cfg(test)]
const TEXTURE_SUFFIXES: [&str; 2] = ["_ST", "_TexelSize"];

/// Writes a program's uniform block for a draw into one contiguous buffer (tests).
#[cfg(test)]
fn fill(program: &Compiled, plan: &[Source], v: &DrawValues, out: &mut [u8]) {
    fill_arrays(program, v, out);
    for i in 0..program.uniforms.len() {
        write_uniform(program, plan, i, v, out);
    }
    fill_constant_buffers(program, v, out);
}

/// Arrays: the draw's or material's array property, else the global one.
#[cfg(test)]
fn fill_arrays(program: &Compiled, v: &DrawValues, out: &mut [u8]) {
    for u in program.uniforms.iter().filter(|u| u.stride > 0) {
        let u_name = PropName::intern(&u.name);
        let value = match v.get_prop(u_name) {
            Some(value @ PropertyValue::Array { .. }) => Some(value),
            _ => v
                .globals_index
                .find(v.globals, u_name)
                .filter(|value| matches!(value, PropertyValue::Array { .. })),
        };
        if let Some(PropertyValue::Array { components, data }) = value {
            write_array_at(u, u.offset as usize, *components, data, out);
        }
    }
}

/// A constant buffer bound to a cbuffer's name fills the cbuffer's range.
#[cfg(test)]
fn fill_constant_buffers(program: &Compiled, v: &DrawValues, out: &mut [u8]) {
    for block in &program.blocks {
        let Some(cb) = (v.constant_buffer)(PropName::intern(&block.name)) else {
            continue;
        };
        let start = block.offset as usize;
        let end = (start + block.size as usize).min(out.len());
        if end > start {
            let n = (end - start).min(cb.bytes.len());
            out[start..start + n].copy_from_slice(&cb.bytes[..n]);
        }
    }
}

/// An array uniform's elements: `components` floats each (0: consecutive values from `offset`),
/// as many as the array holds.
fn write_array_at<W: ByteWriter + ?Sized>(
    u: &unbound_shaders::Uniform,
    offset: usize,
    components: u32,
    data: &[f32],
    out: &mut W,
) {
    let out_len = out.byte_len();
    if offset >= out_len {
        return;
    }
    if cfg!(target_endian = "little") && u.scalar == Scalar::Float {
        if components == 0 {
            let take = data.len().min((out_len - offset) / 4);
            if take > 0 {
                out.write_at(offset, bytemuck::cast_slice(&data[..take]));
            }
            return;
        }
        let n = components as usize;
        let (rows, columns) = (u.rows.max(1) as usize, u.columns.max(1) as usize);
        let count = (u.count as usize).min(data.len() / n);
        let stride = u.stride as usize;
        // Contiguous std140 array layouts match `data: &[f32]` bit-for-bit on little-endian.
        let packed_elems = match (n, rows, columns, stride) {
            (4, 4, 1, 16) => Some(4),
            (16, 4, 4, 64) => Some(16),
            (1, 1, 1, 4) => Some(1),
            _ => None,
        };
        if let Some(pe) = packed_elems {
            let full = count.min((out_len - offset) / (pe * 4));
            if full > 0 {
                out.write_at(offset, bytemuck::cast_slice(&data[..full * pe]));
            }
            if full < count {
                let base = offset + full * stride;
                let element = &data[full * n..(full + 1) * n];
                for c in 0..columns {
                    for r in 0..rows {
                        let at = base + c * 16 + r * 4;
                        if at + 4 <= out_len
                            && let Some(x) = element.get(c * 4 + r)
                        {
                            out.write_at(at, &x.to_le_bytes());
                        }
                    }
                }
            }
            return;
        }
        if rows <= 4 {
            for i in 0..count {
                let base = offset + i * stride;
                if base >= out_len {
                    break;
                }
                let element = &data[i * n..(i + 1) * n];
                for c in 0..columns {
                    let col_start = c * 4;
                    let avail = element.len().saturating_sub(col_start).min(rows);
                    let col_at = base + c * 16;
                    let fit = (out_len.saturating_sub(col_at) / 4).min(avail);
                    if fit > 0 {
                        out.write_at(
                            col_at,
                            bytemuck::cast_slice(&element[col_start..col_start + fit]),
                        );
                    }
                }
            }
            return;
        }
    }
    let mut put = |at: usize, x: f32| {
        if at + 4 > out_len {
            return;
        }
        let bytes = match u.scalar {
            Scalar::Float => x.to_le_bytes(),
            Scalar::Int => (x as i32).to_le_bytes(),
            Scalar::Uint => (x as u32).to_le_bytes(),
        };
        out.write_at(at, &bytes);
    };
    if components == 0 {
        for (i, x) in data.iter().enumerate() {
            put(offset + i * 4, *x);
        }
        return;
    }
    let n = components as usize;
    let (rows, columns) = (u.rows.max(1) as usize, u.columns.max(1) as usize);
    let count = (u.count as usize).min(data.len() / n);
    for i in 0..count {
        let element = &data[i * n..(i + 1) * n];
        let base = offset + i * u.stride as usize;
        for c in 0..columns {
            for r in 0..rows {
                if let Some(x) = element.get(c * 4 + r) {
                    put(base + c * 16 + r * 4, *x);
                }
            }
        }
    }
}

/// Whether a program compiled for the shader `compiled` counts for the shader a diagnostic
/// query names: every shader for an empty query, else that shader, by the name it was compiled
/// under or, for a project file known by its content key, by the name the file declares (which
/// is what a script's `Shader.name` gives).
fn counted_for(compiled: &str, queried: &str) -> bool {
    queried.is_empty()
        || compiled == queried
        || crate::shaderlab::generated_base(compiled) == Some(queried)
}

#[cfg(test)]
mod tests {
    use super::*;
    use unbound_shaders::Uniform;

    #[test]
    fn prepared_counts_answer_to_a_shader_file_by_its_declared_name() {
        let keyed = "Probe/Warmup#0123456789abcdef";
        assert!(counted_for(keyed, "Probe/Warmup"));
        assert!(counted_for(keyed, keyed));
        assert!(counted_for("Probe/Warmup", "Probe/Warmup"));
        assert!(counted_for(keyed, ""));
        // Another shader, another file of the name asked by its own key, or a name that only
        // starts alike, is not counted.
        assert!(!counted_for("Probe/Other#0123456789abcdef", "Probe/Warmup"));
        assert!(!counted_for(keyed, "Probe/Warmup#fedcba9876543210"));
        assert!(!counted_for(
            "Probe/WarmupFallback#0123456789abcdef",
            "Probe/Warmup"
        ));
    }

    /// The per-draw dynamic offsets in binding order: the first uniform binding, the per-draw
    /// uniform, then the further ones, each at its start in the draw's uniform data.
    #[test]
    fn dynamic_offsets_follow_the_binding_order() {
        assert_eq!(
            dynamic_offsets(&[], 768),
            ([0, 768, 0, 0, 0, 0, 0, 0, 0], 2)
        );
        let (offsets, count) = dynamic_offsets(&[4096, 5120, 70656], 256);
        assert_eq!(&offsets[..count], &[4096, 256, 5120, 70656]);
    }

    /// A program the device cannot bind is refused with its cbuffers named: one binding over the
    /// device's uniform buffer size, or more bindings than it binds beside the per-draw one.
    #[test]
    fn uniform_bindings_over_the_device_limits_are_refused_by_name() {
        let block = |name: &str, offset, size| unbound_shaders::BlockRange {
            name: name.into(),
            offset,
            size,
        };
        let binding = |offset, size| unbound_shaders::UniformBinding { offset, size };
        let mut program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            uniforms: Vec::new(),
            instanced_properties: Vec::new(),
            mesh_instance_stride: Some(0),
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 1024 + 65536 + 16384,
            uniform_bindings: vec![
                binding(0, 1024),
                binding(1024, 65536),
                binding(66560, 16384),
            ],
            textures: Vec::new(),
            texture_dims: Vec::new(),
            main_texture: false,
            keywords: Vec::new(),
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            blocks: vec![
                block("UnityPerDraw", 0, 1024),
                block("urp_TileBuffer", 1024, 65536),
                block("urp_ZBinBuffer", 66560, 8192),
                block("AdditionalLights", 74752, 8192),
            ],
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            extra_vertex_inputs: false,
            vertex_inputs: true,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };
        let desktop = wgpu::Limits {
            max_uniform_buffer_binding_size: 65536,
            max_uniform_buffers_per_shader_stage: 14,
            max_dynamic_uniform_buffers_per_pipeline_layout: 15,
            ..wgpu::Limits::default()
        };
        assert_eq!(uniform_bindings_refused(&program, &desktop), None);
        let small = wgpu::Limits {
            max_uniform_buffer_binding_size: 16384,
            ..desktop.clone()
        };
        let why = uniform_bindings_refused(&program, &small).unwrap();
        assert!(why.contains("`urp_TileBuffer` takes 65536 bytes"), "{why}");
        assert!(why.contains("16384"), "{why}");
        let few = wgpu::Limits {
            max_dynamic_uniform_buffers_per_pipeline_layout: 3,
            ..desktop.clone()
        };
        let why = uniform_bindings_refused(&program, &few).unwrap();
        assert!(why.contains("4 uniform buffers"), "{why}");
        // Past the renderer's own count, whatever the device takes.
        program.uniform_bindings = (0..MAX_UNIFORM_BINDINGS as u32 + 1)
            .map(|k| binding(k * 256, 16))
            .collect();
        assert!(uniform_bindings_refused(&program, &desktop).is_some());
        program.uniform_bindings.pop();
        assert_eq!(uniform_bindings_refused(&program, &desktop), None);

        // Textures: each with its sampler, aliases as further textures, and the main texture
        // group's one for a program that reads it (WebGPU's defaults bind 16 of each).
        program.main_texture = true;
        let sampled = unbound_shaders::TextureSlot {
            sampler: true,
            ..Default::default()
        };
        program.textures = (0..20).map(|k| format!("_T{k}")).collect();
        program.texture_slots = vec![sampled; 20];
        program.texture_aliases = vec![0];
        let gl = wgpu::Limits {
            max_sampled_textures_per_shader_stage: 32,
            max_samplers_per_shader_stage: 32,
            ..desktop.clone()
        };
        assert_eq!(texture_bindings_refused(&program, &gl), None);
        let webgpu = wgpu::Limits::default();
        let why = texture_bindings_refused(&program, &webgpu).unwrap();
        assert!(why.contains("22 textures, over the 16"), "{why}");
        let few_samplers = wgpu::Limits {
            max_sampled_textures_per_shader_stage: 32,
            ..webgpu.clone()
        };
        let why = texture_bindings_refused(&program, &few_samplers).unwrap();
        assert!(why.contains("21 samplers, over the 16"), "{why}");
        // Samplers are those the program samples through, however many textures share one:
        // 20 textures through 3 samplers bind 4 with the main one.
        let shared = unbound_shaders::TextureSlot::default();
        program.texture_slots = vec![shared; 20];
        for k in [0, 7, 19] {
            program.texture_slots[k] = sampled;
        }
        assert_eq!(texture_bindings_refused(&program, &few_samplers), None);
        // 15 samplers and the main one bind; one more does not.
        program.texture_slots = (0..20)
            .map(|k| if k < 15 { sampled } else { shared })
            .collect();
        assert_eq!(texture_bindings_refused(&program, &few_samplers), None);
        program.texture_slots[15] = sampled;
        let why = texture_bindings_refused(&program, &few_samplers).unwrap();
        assert!(why.contains("17 samplers, over the 16"), "{why}");
        // A program that does not read the main texture group binds 16 samplers of its own.
        program.main_texture = false;
        assert_eq!(texture_bindings_refused(&program, &few_samplers), None);
        program.texture_slots[16] = sampled;
        let why = texture_bindings_refused(&program, &few_samplers).unwrap();
        assert!(why.contains("17 samplers, over the 16"), "{why}");
        program.main_texture = true;
        // At the limit: 15 textures and the main one bind; one more does not.
        program.textures = (0..15).map(|k| format!("_T{k}")).collect();
        program.texture_slots = vec![sampled; 15];
        program.texture_aliases.clear();
        assert_eq!(texture_bindings_refused(&program, &webgpu), None);
        program.texture_aliases = vec![3];
        assert!(texture_bindings_refused(&program, &webgpu).is_some());
        program.texture_aliases.clear();
        program.textures.push("_T15".into());
        program.texture_slots.push(shared);
        assert!(texture_bindings_refused(&program, &webgpu).is_some());
        // Fragment storage textures count against max_storage_textures_per_shader_stage.
        program.textures.clear();
        program.texture_slots.clear();
        program.main_texture = false;
        let storage_slot = |r: u32| unbound_shaders::StorageTextureSlot {
            name: format!("_U{r}"),
            register: r,
            dim: TextureDim::D3,
            format: "Rgba16Float".into(),
            write_only: true,
        };
        let few_storage = wgpu::Limits {
            max_storage_textures_per_shader_stage: 1,
            ..webgpu.clone()
        };
        program.storage_textures = vec![storage_slot(4)];
        assert_eq!(texture_bindings_refused(&program, &few_storage), None);
        program.storage_textures.push(storage_slot(5));
        let why = texture_bindings_refused(&program, &few_storage).unwrap();
        assert!(why.contains("2 storage textures, over the 1"), "{why}");
    }

    fn uniform(name: &str, offset: u32, rows: u32, columns: u32) -> Uniform {
        Uniform {
            name: name.into(),
            offset,
            scalar: Scalar::Float,
            rows,
            columns,
            count: 1,
            stride: 0,
            unread: false,
        }
    }

    #[test]
    fn defaults_convert_but_assigned_packets_and_overrides_are_already_working_space() {
        let lab = ShaderLab::parse(
            r#"Shader "S" { Properties {
            _C("C",Color)=(2,0.5,-0.25,3)
            [HDR] _H("H",Color)=(2,0.5,-0.25,3)
            [Gamma] _F("F",Float)=2
        } SubShader { Pass {} } }"#,
        )
        .unwrap();
        let c = property_of(None, &lab, "_C", true).unwrap();
        assert!((c[0] - 4.594794).abs() < 0.00002);
        assert!((c[1] - 0.21404114).abs() < 0.00002);
        assert_eq!([c[2], c[3]], [0.0, 3.0]);
        assert_eq!(
            property_of(None, &lab, "_H", true),
            Some([2.0, 0.5, -0.25, 3.0])
        );
        assert!((property_of(None, &lab, "_F", true).unwrap()[0] - 4.594794).abs() < 0.00002);
        let value = PropertyValue::Vector([-0.5, 4.0, 8.0, -3.0]);
        assert_eq!(
            property_of(Some(&value), &lab, "_C", true),
            Some([-0.5, 4.0, 8.0, -3.0])
        );
        assert_eq!(
            property_of(None, &lab, "_C", false),
            Some([2.0, 0.5, -0.25, 3.0])
        );
    }

    /// The block path as it was before the draw's own properties were left out of the uniforms
    /// it fills: those from all of the draw's values, then the overrides by name.
    fn fill_over_block_reference(
        program: &Compiled,
        plan: &[Source],
        by_name: &rustc_hash::FxHashMap<String, u32>,
        layout: &ProgramBindings,
        block: &MaterialBlock,
        values: &DrawValues,
        out: &mut [u8],
    ) {
        for (k, bp) in layout.bindings.iter().enumerate() {
            let src = &block.binding_bytes[k];
            if !src.is_empty() {
                let start = bp.offset as usize;
                let end = (start + src.len()).min(out.len());
                if end > start {
                    out[start..end].copy_from_slice(&src[..end - start]);
                }
            }
        }
        fill_arrays(program, values, out);
        for dynamics in &block.binding_shared_dynamic {
            for entry in dynamics {
                write_uniform(program, plan, entry.index as usize, values, out);
            }
        }
        for dynamics in &block.binding_per_draw_dynamic {
            for entry in dynamics {
                write_uniform(program, plan, entry.index as usize, values, out);
            }
        }
        fill_constant_buffers(program, values, out);
        for (name, value) in values.taken_overrides() {
            let mut redo = |uniform: &str| {
                if let Some(&i) = by_name.get(uniform) {
                    write_uniform(program, plan, i as usize, values, out);
                }
            };
            redo(name.as_str());
            if matches!(value, PropertyValue::Texture { .. }) {
                redo(&format!("{name}_ST"));
                redo(&format!("{name}_TexelSize"));
            }
        }
    }

    /// The block path (the material's part once, the draw's properties where they apply) writes
    /// what it wrote when every uniform the draw fills searched the draw's properties, and what a
    /// full fill writes for draws without array or texture properties (an array under a plain
    /// uniform's name outside instancing leaves a full fill's uniform unwritten, the block's the
    /// material's; a texture's `_ST` inside a bound constant buffer is the buffer's in a full
    /// fill, the texture's over a block).
    #[test]
    fn a_draw_over_its_material_block_fills_what_it_did() {
        let names = [
            ("unity_ObjectToWorld", 4),
            ("_Color", 1),
            ("_Cut", 1),
            ("_MainTex_ST", 1),
            ("_MainTex_TexelSize", 1),
            ("_Detail_ST", 1),
            ("_Mask_ST", 1),
            ("_Global", 1),
            ("unity_SHAr", 1),
            ("_ClipRect", 1),
        ];
        let mut uniforms = Vec::new();
        let mut offset = 0;
        for (name, columns) in names {
            uniforms.push(uniform(name, offset, 4, columns));
            offset += 16 * columns;
        }
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            instanced_properties: vec!["_Cut".into()],
            mesh_instance_stride: Some(0),
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniforms,
            uniform_size: offset,
            uniform_bindings: vec![unbound_shaders::UniformBinding {
                offset: 0,
                size: offset,
            }],
            textures: Vec::new(),
            texture_dims: Vec::new(),
            main_texture: true,
            keywords: Vec::new(),
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            // A buffer bound over `_MainTex_ST` (offset 96).
            blocks: vec![unbound_shaders::BlockRange {
                name: "Bound".into(),
                offset: 96,
                size: 16,
            }],
            extra_vertex_inputs: false,
            vertex_inputs: true,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };
        fill_over_block_matches(&program, "Bound", &BOUND);
    }

    /// The same over a program of three bindings: a bound constant buffer that fills binding 1
    /// (shared across draws unless an override targets a uniform in it: a texture's `_ST` there),
    /// and the material's, global and instanced values in binding 2, at their offsets in it.
    #[test]
    fn a_draw_over_its_material_block_fills_what_it_did_across_bindings() {
        let at = |name: &str, offset| uniform(name, offset, 4, 1);
        let mut uniforms = vec![uniform("unity_ObjectToWorld", 0, 4, 4)];
        uniforms.extend([
            at("_Cut", 64),
            at("_ClipRect", 80),
            at("_MainTex_ST", 256),
            at("_MainTex_TexelSize", 272),
            at("_Detail_ST", 288),
            at("_Mask_ST", 304),
            at("_Color", 512),
            at("_Global", 528),
            at("unity_SHAr", 544),
        ]);
        // Arrays: one inside the bound block, one in binding 2.
        let array = |name: &str, offset| Uniform {
            count: 2,
            stride: 16,
            ..uniform(name, offset, 4, 1)
        };
        uniforms.extend([array("_TileArr", 320), array("_Palette", 560)]);
        let binding = |offset, size| unbound_shaders::UniformBinding { offset, size };
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            instanced_properties: vec!["_Cut".into()],
            mesh_instance_stride: Some(0),
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniforms,
            uniform_size: 592,
            uniform_bindings: vec![binding(0, 96), binding(256, 96), binding(512, 80)],
            textures: Vec::new(),
            texture_dims: Vec::new(),
            main_texture: true,
            keywords: Vec::new(),
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            blocks: vec![unbound_shaders::BlockRange {
                name: "Tiles".into(),
                offset: 256,
                size: 96,
            }],
            extra_vertex_inputs: false,
            vertex_inputs: true,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };
        let tiles: Vec<u8> = (0..24)
            .flat_map(|i| (i as f32 + 0.5).to_le_bytes())
            .collect();
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        assert_eq!(
            layout.bindings[1].standalone_block.map(PropName::as_str),
            Some("Tiles")
        );
        assert_eq!(layout.bindings[2].arrays.len(), 1);
        fill_over_block_matches(&program, "Tiles", &tiles);
        // A bound buffer shorter than its binding is copied per draw over the material's values.
        fill_over_block_matches(&program, "Tiles", &tiles[..32]);
    }

    /// Runs draws with and without overrides, hidden overrides and instances over `program`'s
    /// material block, with `bound` bound to the cbuffer `bound_name`, and checks the per-binding
    /// fill against the reference and the full fill.
    fn fill_over_block_matches(program: &Compiled, bound_name: &str, bound: &[u8]) {
        let size_of_program = program.uniform_size as usize;
        let lab = ShaderLab::parse(r#"Shader "S" { Properties { _Color ("C", Color) = (0.5, 1, 1, 1) _Cut ("Cut", Range(0,1)) = 0.25 } SubShader { Pass { } } }"#).unwrap();
        let material = Material {
            shader: "S".into(),
            properties: vec![
                (
                    "_MainTex".into(),
                    PropertyValue::Texture {
                        handle: 7,
                        st: [2.0, 3.0, 0.5, 0.0],
                    },
                ),
                (
                    "_Detail_ST".into(),
                    PropertyValue::Vector([5.0, 6.0, 7.0, 8.0]),
                ),
            ],
            ..Default::default()
        };
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let by_name: rustc_hash::FxHashMap<String, u32> = program
            .uniforms
            .iter()
            .enumerate()
            .map(|(i, u)| (u.name.clone(), i as u32))
            .collect();
        let layout = ProgramBindings::of(program, &plan);
        let block = material_block(program, &plan, &layout, &material, &lab, true);
        let index = |name: &str| by_name[name] as usize;
        assert!(
            block.is_dynamic[index("_MainTex_ST")] && !block.is_dynamic[index("_Detail_ST")],
            "_MainTex_ST per draw, _Detail_ST the material's"
        );
        let mut model = [0.0; 16];
        for i in 0..4 {
            model[i * 5] = 1.0;
        }
        model[12] = 5.0;
        let size = |name: PropName| (name == "_MainTex").then_some((64, 32));
        let globals_index = Default::default();
        let globals = [
            (
                PropName::from("_Palette"),
                PropertyValue::Array {
                    components: 4,
                    data: vec![0.5; 8].into(),
                },
            ),
            (PropName::from("_Global"), PropertyValue::Float(3.0)),
            (
                PropName::from("unity_SHAr"),
                PropertyValue::Vector([0.1, 0.2, 0.3, 0.4]),
            ),
        ];
        let texture = |handle, st| PropertyValue::Texture { handle, st };
        let pair = |a: f32| PropertyValue::Array {
            components: 4,
            data: (0..8).map(|i| a + i as f32).collect::<Vec<_>>().into(),
        };
        let cases: Vec<Vec<(PropName, PropertyValue)>> = vec![
            vec![],
            // Arrays by override, in a bound block and in a binding of its own.
            vec![
                ("_TileArr".into(), pair(10.0)),
                ("_Palette".into(), pair(20.0)),
            ],
            vec![
                (
                    "_Color".into(),
                    PropertyValue::Vector([0.25, 0.5, 0.75, 1.0]),
                ),
                ("_Global".into(), PropertyValue::Float(9.0)),
                (
                    "unity_SHAr".into(),
                    PropertyValue::Vector([1.0, 2.0, 3.0, 4.0]),
                ),
            ],
            // A value of another kind under a texture's name hides the material's texture.
            vec![("_MainTex".into(), PropertyValue::Float(1.0))],
            vec![("_Detail".into(), PropertyValue::Float(1.0))],
            vec![
                ("_MainTex".into(), texture(9, [4.0, 4.0, 1.0, 1.0])),
                ("_Mask".into(), texture(3, [0.5, 0.5, 0.0, 0.0])),
                ("_Cut".into(), PropertyValue::Float(0.75)),
                ("_Cut".into(), PropertyValue::Float(0.5)),
            ],
            // Mesh instancing: per-instance arrays and an instanced property's single value.
            vec![
                (
                    "_Global".into(),
                    PropertyValue::Array {
                        components: 1,
                        data: vec![4.0, 5.0].into(),
                    },
                ),
                (
                    "_Color".into(),
                    PropertyValue::Array {
                        components: 4,
                        data: vec![0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8].into(),
                    },
                ),
                ("_Cut".into(), PropertyValue::Float(0.5)),
            ],
        ];
        let instances = [None, Some(0), Some(1), Some(2)];
        // A hidden override (a renderer constant the program reads elsewhere): every path fills
        // what it fills without that override, and the others still apply.
        let hiddens = [
            None,
            Some(PropName::from("_Color")),
            Some(PropName::from("_Cut")),
        ];
        for ((overrides, instance), hidden) in cases
            .iter()
            .flat_map(|o| instances.iter().map(move |i| (o, *i)))
            .flat_map(|c| hiddens.iter().map(move |h| (c, *h)))
        {
            let kept: Vec<(PropName, PropertyValue)> = overrides
                .iter()
                .filter(|(n, _)| Some(*n) != hidden)
                .cloned()
                .collect();
            let values = DrawValues {
                gizmo_draw: false,
                default_rendering_layer: 1,
                color: [1.0; 4],
                sprite_color: [1.0; 4],
                globals_index: &globals_index,
                overrides,
                hidden,
                model,
                view: model,
                proj: model,
                gpu_proj: model,
                flipped: false,
                reversed_z: false,
                camera_view: model,
                camera_proj: model,
                camera_clip_planes: None,
                screen: [960.0, 540.0],
                time: 1.0,
                linear: true,
                material: &material,
                lab: &lab,
                globals: &globals,
                globals_revision: 0,
                textures_generation: 0,
                main_texture_handle: 0,
                texture_size: &size,
                constant_buffer: &|name| {
                    (name == bound_name).then_some(ConstantBufferRef {
                        handle: 1,
                        revision: 1,
                        bytes: bound,
                    })
                },
                instance,
                instance_empty: false,
                element: None,
            };
            let mut full = vec![0u8; size_of_program];
            fill(program, &plan, &values, &mut full);
            let mut without = vec![0u8; size_of_program];
            let unhidden = DrawValues {
                overrides: &kept,
                hidden: None,
                ..values
            };
            fill(program, &plan, &unhidden, &mut without);
            assert_eq!(full, without, "hidden {hidden:?}, overrides {overrides:?}");
            let mut caches = UniformCaches::default();
            let cam = CachedCamera::compute(1, CameraInput::from_values(&values), &values);
            let draw_offsets = push_program_uniforms(
                0,
                program,
                &plan,
                &layout,
                Some(&block),
                &values,
                &cam,
                &mut caches,
            );
            // Each binding's bytes at its place in the program's uniform block.
            let mut over = vec![0u8; size_of_program];
            for (k, bp) in layout.bindings.iter().enumerate() {
                let at = draw_offsets.offsets[k] as usize;
                let (start, len) = (bp.offset as usize, bp.size as usize);
                over[start..start + len].copy_from_slice(&caches.data[at..at + len]);
            }
            // A bound buffer that fills its binding is shared unless an override targets a
            // uniform in it.
            let targets_bound = values.taken_overrides().any(|(n, v)| {
                let in_bound = |name: &str| {
                    by_name.get(name).is_some_and(|&i| {
                        layout.bindings[layout.uniform_binding[i as usize] as usize]
                            .standalone_block
                            .map(PropName::as_str)
                            == Some(bound_name)
                    })
                };
                in_bound(n.as_str())
                    || matches!(v, PropertyValue::Texture { .. })
                        && TEXTURE_SUFFIXES
                            .iter()
                            .any(|s| in_bound(&format!("{n}{s}")))
            });
            let shares = bound.len() as u32
                >= layout
                    .bindings
                    .iter()
                    .find(|b| b.standalone_block.map(PropName::as_str) == Some(bound_name))
                    .map_or(u32::MAX, |b| b.size);
            // Never shared under an override that reaches it; always without overrides (other
            // overrides may keep a per-draw copy: that costs a copy, not a value).
            let bound_bit = layout
                .bindings
                .iter()
                .position(|b| b.standalone_block.map(PropName::as_str) == Some(bound_name))
                .map_or(0, |k| 1u8 << k);
            let reached = values.taken_overrides().any(|(n, _)| {
                layout
                    .override_targets
                    .get(n)
                    .is_some_and(|target| target.binding_mask & bound_bit != 0)
            });
            if targets_bound || !shares {
                assert_eq!(caches.shared_constants.len(), 0, "overrides {overrides:?}");
            } else if !reached {
                assert_eq!(caches.shared_constants.len(), 1, "overrides {overrides:?}");
            }
            let mut reference = vec![0u8; size_of_program];
            fill_over_block_reference(
                program,
                &plan,
                &by_name,
                &layout,
                &block,
                &values,
                &mut reference,
            );
            assert_eq!(
                reference, over,
                "overrides {overrides:?}, instance {instance:?}, hidden {hidden:?}"
            );
            if !overrides.iter().any(|(_, v)| {
                matches!(
                    v,
                    PropertyValue::Array { .. } | PropertyValue::Texture { .. }
                )
            }) {
                assert_eq!(full, over, "overrides {overrides:?}, instance {instance:?}");
            }
        }
    }

    /// A uniform's global property, looked up once: missing until it is added, then followed
    /// where it is as it is set again (and as other globals are added).
    #[test]
    fn a_global_slot_follows_the_globals_as_they_are_added_and_set() {
        use crate::protocol::owned::NameIndex;
        let slot = GlobalSlot::default();
        let mut globals: Vec<(PropName, PropertyValue)> = Vec::new();
        let mut index = NameIndex::default();
        let float = |v: Option<&PropertyValue>| match v {
            Some(PropertyValue::Float(f)) => Some(*f),
            _ => None,
        };
        let g = PropName::from("_G");
        assert_eq!(float(slot.find(&globals, &index, g)), None);
        globals.push(("_Other".into(), PropertyValue::Float(1.0)));
        index.refresh(&globals);
        assert_eq!(float(slot.find(&globals, &index, g)), None);
        globals.push((g, PropertyValue::Float(2.0)));
        index.refresh(&globals);
        assert_eq!(float(slot.find(&globals, &index, g)), Some(2.0));
        globals[1].1 = PropertyValue::Float(3.0);
        globals.push(("_More".into(), PropertyValue::Float(4.0)));
        index.refresh(&globals);
        assert_eq!(float(slot.find(&globals, &index, g)), Some(3.0));
        assert_eq!(float(slot.find(&globals, &index, g)), Some(3.0));
    }

    #[test]
    fn uniforms_are_filled_by_name() {
        let lab = ShaderLab::parse(r#"Shader "S" { Properties { _Color ("C", Color) = (0.5, 1, 1, 1) _Cut ("Cut", Range(0,1)) = 0.25 } SubShader { Pass { } } }"#).unwrap();
        let material = Material {
            shader: "S".into(),
            properties: vec![(
                "_MainTex".into(),
                PropertyValue::Texture {
                    handle: 7,
                    st: [2.0, 3.0, 0.5, 0.0],
                },
            )],
            ..Default::default()
        };
        let mut model = [0.0; 16];
        for i in 0..4 {
            model[i * 5] = 1.0;
        }
        model[12] = 5.0;
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            instanced_properties: Vec::new(),
            mesh_instance_stride: Some(0),
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniforms: vec![
                uniform("unity_ObjectToWorld", 0, 4, 4),
                uniform("_Color", 64, 4, 1),
                uniform("_Cut", 80, 1, 1),
                uniform("_MainTex_ST", 96, 4, 1),
                uniform("_MainTex_TexelSize", 112, 4, 1),
                uniform("_ClipRect", 128, 4, 1),
                uniform("_Global", 144, 1, 1),
            ],
            uniform_size: 176,
            uniform_bindings: vec![unbound_shaders::UniformBinding {
                offset: 0,
                size: 176,
            }],
            textures: Vec::new(),
            texture_dims: Vec::new(),
            main_texture: true,
            keywords: Vec::new(),
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            blocks: vec![unbound_shaders::BlockRange {
                name: "Bound".into(),
                offset: 160,
                size: 16,
            }],
            extra_vertex_inputs: false,
            vertex_inputs: true,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };
        let size = |name: PropName| (name == "_MainTex").then_some((64, 32));
        let globals_index = Default::default();
        let values = DrawValues {
            gizmo_draw: false,
            default_rendering_layer: 1,
            color: [1.0; 4],
            sprite_color: [1.0; 4],
            globals_index: &globals_index,
            overrides: &[],
            hidden: None,
            model,
            view: model,
            proj: model,
            gpu_proj: model,
            flipped: false,
            reversed_z: false,
            camera_view: model,
            camera_proj: model,
            camera_clip_planes: None,
            screen: [960.0, 540.0],
            time: 1.0,
            linear: true,
            material: &material,
            lab: &lab,
            globals: &[(PropName::from("_Global"), PropertyValue::Float(3.0))],
            globals_revision: 0,
            textures_generation: 0,
            main_texture_handle: 0,
            texture_size: &size,
            constant_buffer: &|name| {
                (name == "Bound").then_some(ConstantBufferRef {
                    handle: 1,
                    revision: 1,
                    bytes: &BOUND[..],
                })
            },
            instance: None,
            instance_empty: false,
            element: None,
        };
        let mut out = vec![0u8; 176];
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        fill(&program, &plan, &values, &mut out);
        let f = |at: usize| f32::from_le_bytes(out[at..at + 4].try_into().unwrap());
        assert_eq!(f(48), 5.0, "the model's translation");
        // A Color property in linear space: converted (0.5 → 0.214); alpha is not.
        assert!((f(64) - 0.214).abs() < 0.001 && f(76) == 1.0);
        assert_eq!(f(80), 0.25);
        assert_eq!([f(96), f(100), f(104)], [2.0, 3.0, 0.5]);
        assert_eq!([f(112), f(120), f(124)], [1.0 / 64.0, 64.0, 32.0]);
        assert_eq!(f(128), -2e10);
        assert_eq!(f(144), 3.0, "a global property");
        assert_eq!([f(160), f(172)], [7.0, 8.0], "a bound constant buffer");

        let mut instanced = program.clone();
        instanced.instanced_properties.push("_Color".into());
        let overrides = [
            ("_Color".into(), PropertyValue::Vector([1.0; 4])),
            ("_Cut".into(), PropertyValue::Float(0.75)),
        ];
        let later_instance = DrawValues {
            overrides: &overrides,
            instance: Some(1),
            ..values
        };
        fill(&instanced, &plan, &later_instance, &mut out);
        assert!(
            (f32::from_le_bytes(out[64..68].try_into().unwrap()) - 0.214).abs() < 0.001,
            "a scalar instanced property falls back to the material after instance zero"
        );
        assert_eq!(
            f32::from_le_bytes(out[80..84].try_into().unwrap()),
            0.75,
            "ordinary scalar uniforms apply to every instance"
        );
        let first_instance = DrawValues {
            instance: Some(0),
            ..later_instance
        };
        fill(&instanced, &plan, &first_instance, &mut out);
        assert_eq!(
            f32::from_le_bytes(out[64..68].try_into().unwrap()),
            1.0,
            "instance zero takes the scalar"
        );
        instanced.uniforms.push(Uniform {
            count: 2,
            stride: 16,
            ..uniform("_Palette", 176, 4, 1)
        });
        instanced.uniform_size = 208;
        let shared: std::sync::Arc<[f32]> = [0.25, 0.25, 0.25, 0.25, 0.75, 0.75, 0.75, 0.75].into();
        let array = PropertyValue::Array {
            components: 4,
            data: shared.clone(),
        };
        let overrides = [
            ("_Palette".into(), array.clone()),
            ("_Color".into(), array.clone()),
            (
                "_Cut".into(),
                PropertyValue::Array {
                    components: 1,
                    data: [0.125, 0.5].into(),
                },
            ),
        ];
        let instance = DrawValues {
            overrides: &overrides,
            instance: Some(1),
            ..values
        };
        let mut plan = plan.clone();
        plan.push(Source::Named);
        out.resize(208, 0);
        fill(&instanced, &plan, &instance, &mut out);
        let f = |out: &[u8], at: usize| f32::from_le_bytes(out[at..at + 4].try_into().unwrap());
        assert_eq!(
            f(&out, 64),
            0.75,
            "declared instanced arrays select their element"
        );
        assert_eq!(
            f(&out, 80),
            0.5,
            "so do ordinary scalar uniforms of an array"
        );
        assert_eq!(
            [f(&out, 176), f(&out, 192)],
            [0.25, 0.75],
            "ordinary uniform arrays retain every element"
        );
        let past = DrawValues {
            instance: Some(2),
            ..instance
        };
        fill(&instanced, &plan, &past, &mut out);
        assert!(
            (f(&out, 64) - 0.214).abs() < 0.001 && f(&out, 80) == 0.25,
            "past an array's end the material's value applies"
        );
        // An instance an instance multiplier adds past the call's count has no instance data.
        let added = DrawValues {
            model: [0.0; 16],
            instance: Some(2),
            instance_empty: true,
            ..instance
        };
        out.fill(0xff);
        fill(&instanced, &plan, &added, &mut out);
        assert_eq!(
            [f(&out, 64), f(&out, 76), f(&out, 80)],
            [0.0; 3],
            "its instanced properties and the call's arrays read zero"
        );
        assert_eq!(
            [f(&out, 96), f(&out, 144), f(&out, 176), f(&out, 192)],
            [2.0, 3.0, 0.25, 0.75],
            "ordinary uniforms, globals and uniform arrays keep their values"
        );
        // Its inverse matrix is zero too, where a zero matrix's inverse would be the identity.
        let mut inverted = instanced.clone();
        inverted
            .uniforms
            .push(uniform("unity_WorldToObject", 208, 4, 4));
        inverted.uniform_size = 272;
        let mut inverted_plan = plan.clone();
        inverted_plan.push(Source::of("unity_WorldToObject"));
        let mut block = vec![0xffu8; 272];
        let world_to_object =
            |block: &[u8]| -> Vec<f32> { (0..16).map(|k| f(block, 208 + 4 * k)).collect() };
        fill(&inverted, &inverted_plan, &past, &mut block);
        assert_eq!(
            world_to_object(&block),
            inverse(&model).to_vec(),
            "an instance's own inverse"
        );
        fill(&inverted, &inverted_plan, &added, &mut block);
        assert_eq!(
            world_to_object(&block),
            vec![0.0; 16],
            "an added instance's is zero"
        );
        let not_instance = DrawValues {
            instance: None,
            ..instance
        };
        fill(&instanced, &plan, &not_instance, &mut out);
        assert!(
            (f(&out, 64) - 0.214).abs() < 0.001,
            "outside mesh instancing an instanced property's array keeps the material's value"
        );
        instanced.uniforms.push(Uniform {
            count: 1,
            stride: 16,
            ..uniform("_Single", 208, 4, 1)
        });
        instanced.uniform_size = 224;
        plan.push(Source::Named);
        let overrides = [(
            "_Single".into(),
            PropertyValue::Array {
                components: 4,
                data: vec![0.5; 4].into(),
            },
        )];
        let instance = DrawValues {
            overrides: &overrides,
            instance: Some(0),
            ..values
        };
        out.resize(224, 0);
        fill(&instanced, &plan, &instance, &mut out);
        assert_eq!(
            f(&out, 208),
            0.5,
            "a one-element uniform array is still an array"
        );
    }

    /// Typed slots: only float slots are filterable; integer and depth slots bind their types.
    #[test]
    fn slot_texel_types_select_the_layout_sample_type() {
        use unbound_shaders::SampleKind;
        assert_eq!(
            sample_type(SampleKind::Float),
            wgpu::TextureSampleType::Float { filterable: true }
        );
        assert_eq!(sample_type(SampleKind::Sint), wgpu::TextureSampleType::Sint);
        assert_eq!(sample_type(SampleKind::Uint), wgpu::TextureSampleType::Uint);
        assert_eq!(
            sample_type(SampleKind::Depth),
            wgpu::TextureSampleType::Depth
        );
    }

    /// A standalone cbuffer bound by name (such as Forward+ tile/z-bin tables) is copied once per
    /// `(handle, revision, binding_size)` and shared across draws by offset; revision changes,
    /// short buffers and overrides inside the cbuffer stay isolated and byte-exact.
    #[test]
    fn standalone_constant_buffers_are_shared_across_draws() {
        let lab =
            ShaderLab::parse(r#"Shader "S" { Properties {} SubShader { Pass { } } }"#).unwrap();
        let material = Material {
            shader: "S".into(),
            ..Default::default()
        };
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            uniforms: vec![
                uniform("unity_ObjectToWorld", 0, 4, 4),
                uniform("urp_Tiles", 256, 4, 1),
            ],
            instanced_properties: Vec::new(),
            mesh_instance_stride: Some(0),
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 256 + 16384,
            uniform_bindings: vec![
                unbound_shaders::UniformBinding {
                    offset: 0,
                    size: 64,
                },
                unbound_shaders::UniformBinding {
                    offset: 256,
                    size: 16384,
                },
            ],
            textures: Vec::new(),
            texture_dims: Vec::new(),
            main_texture: false,
            keywords: Vec::new(),
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            blocks: vec![
                unbound_shaders::BlockRange {
                    name: "UnityPerDraw".into(),
                    offset: 0,
                    size: 64,
                },
                unbound_shaders::BlockRange {
                    name: "urp_TileBuffer".into(),
                    offset: 256,
                    size: 16384,
                },
            ],
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            extra_vertex_inputs: false,
            vertex_inputs: true,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        assert_eq!(
            layout.bindings[0].standalone_block.map(PropName::as_str),
            Some("UnityPerDraw")
        );
        assert_eq!(
            layout.bindings[1].standalone_block.map(PropName::as_str),
            Some("urp_TileBuffer")
        );
        let block = material_block(&program, &plan, &layout, &material, &lab, true);
        assert!(
            block.binding_bytes[1].is_empty(),
            "no static bytes in tile binding"
        );

        let tiles_v1 = vec![0x3Cu8; 16384];
        let tiles_v2 = vec![0x5Au8; 16384];
        let short_tiles = vec![0x77u8; 64];
        let mut model1 = [0.0f32; 16];
        model1[12] = 1.0;
        let mut model2 = [0.0f32; 16];
        model2[12] = 2.0;
        let globals_index = Default::default();
        let size = |_: PropName| None;
        let none_cb = |_: PropName| None;
        let base = DrawValues {
            gizmo_draw: false,
            default_rendering_layer: 1,
            color: [1.0; 4],
            sprite_color: [1.0; 4],
            model: model1,
            view: model1,
            proj: model1,
            gpu_proj: model1,
            flipped: false,
            reversed_z: false,
            camera_view: model1,
            camera_proj: model1,
            camera_clip_planes: None,
            screen: [1280.0, 720.0],
            time: 0.0,
            linear: true,
            material: &material,
            overrides: &[],
            hidden: None,
            lab: &lab,
            globals: &[],
            globals_index: &globals_index,
            globals_revision: 0,
            textures_generation: 0,
            main_texture_handle: 0,
            texture_size: &size,
            constant_buffer: &none_cb,
            instance: None,
            instance_empty: false,
            element: None,
        };

        let mut caches = UniformCaches::default();
        let cam = CachedCamera::compute(1, CameraInput::from_values(&base), &base);

        let cb1 = |name: PropName| {
            (name == "urp_TileBuffer").then_some(ConstantBufferRef {
                handle: 42,
                revision: 1,
                bytes: &tiles_v1,
            })
        };
        let v1 = DrawValues {
            model: model1,
            constant_buffer: &cb1,
            ..base
        };
        let d1 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v1,
            &cam,
            &mut caches,
        );
        let len_after_d1 = caches.data.len();
        let v2 = DrawValues {
            model: model2,
            constant_buffer: &cb1,
            ..base
        };
        let d2 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v2,
            &cam,
            &mut caches,
        );
        assert_eq!(
            d1.offsets[1], d2.offsets[1],
            "second draw reuses shared tile buffer"
        );
        assert_ne!(
            d1.offsets[0], d2.offsets[0],
            "per-draw binding stays distinct"
        );
        assert_eq!(
            caches.data.len() - len_after_d1,
            DRAW_SLOT as usize,
            "second draw only allocates its 256-byte per-draw binding"
        );
        assert_eq!(
            &caches.data[d1.offsets[1] as usize..d1.offsets[1] as usize + 16384],
            &tiles_v1[..]
        );

        // Updated revision allocates a new shared copy without mutating d1/d2's bytes.
        let cb2 = |name: PropName| {
            (name == "urp_TileBuffer").then_some(ConstantBufferRef {
                handle: 42,
                revision: 2,
                bytes: &tiles_v2,
            })
        };
        let v3 = DrawValues {
            model: model1,
            constant_buffer: &cb2,
            ..base
        };
        let d3 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v3,
            &cam,
            &mut caches,
        );
        assert_ne!(d3.offsets[1], d1.offsets[1]);
        assert_eq!(
            &caches.data[d1.offsets[1] as usize..d1.offsets[1] as usize + 16384],
            &tiles_v1[..]
        );
        assert_eq!(
            &caches.data[d3.offsets[1] as usize..d3.offsets[1] as usize + 16384],
            &tiles_v2[..]
        );

        // Draw override targeting a uniform inside the standalone cbuffer falls back to per-draw
        // so the override applies without mutating the shared copy.
        let overrides = [(
            PropName::from("urp_Tiles"),
            PropertyValue::Vector([9.0, 8.0, 7.0, 6.0]),
        )];
        let v4 = DrawValues {
            model: model1,
            constant_buffer: &cb1,
            overrides: &overrides,
            ..base
        };
        let d4 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v4,
            &cam,
            &mut caches,
        );
        assert_ne!(d4.offsets[1], d1.offsets[1]);
        assert_eq!(
            f32::from_le_bytes(
                caches.data[d4.offsets[1] as usize..d4.offsets[1] as usize + 4]
                    .try_into()
                    .unwrap()
            ),
            9.0
        );
        assert_eq!(
            &caches.data[d1.offsets[1] as usize..d1.offsets[1] as usize + 16384],
            &tiles_v1[..]
        );

        // A buffer shorter than the binding falls back to per-draw so trailing bytes match.
        let cb_short = |name: PropName| {
            (name == "urp_TileBuffer").then_some(ConstantBufferRef {
                handle: 99,
                revision: 1,
                bytes: &short_tiles,
            })
        };
        let v5 = DrawValues {
            model: model1,
            constant_buffer: &cb_short,
            ..base
        };
        let d5 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v5,
            &cam,
            &mut caches,
        );
        assert_eq!(
            &caches.data[d5.offsets[1] as usize..d5.offsets[1] as usize + 64],
            &short_tiles[..]
        );
        assert!(
            caches.data[d5.offsets[1] as usize + 64..d5.offsets[1] as usize + 16384]
                .iter()
                .all(|&b| b == 0)
        );
    }

    /// The cached binding of a draw is reused only while what its values come from is the same:
    /// a material texture's `_ST` (another material), a `_TexelSize` (a texture resized), the
    /// main texture's (another main texture) and a bound constant buffer's bytes (a new revision).
    /// Each draw's binding is what a full fill of it writes.
    #[test]
    fn a_cached_binding_follows_materials_textures_and_bound_buffers() {
        let lab =
            ShaderLab::parse(r#"Shader "S" { Properties {} SubShader { Pass { } } }"#).unwrap();
        let material = |st: [f32; 4]| Material {
            shader: "S".into(),
            properties: vec![
                ("_Detail".into(), PropertyValue::Texture { handle: 5, st }),
                (
                    "_MainTex".into(),
                    PropertyValue::Texture {
                        handle: 6,
                        st: [1.0, 1.0, 0.0, 0.0],
                    },
                ),
            ],
            ..Default::default()
        };
        let (mat_a, mat_b) = (
            material([2.0, 2.0, 0.5, 0.0]),
            material([3.0, 1.0, 0.0, 0.25]),
        );
        // Binding 0: per draw. Binding 1: texture-derived values, no static bytes. Binding 2: a
        // bound cbuffer beside a global (two blocks: not a standalone binding).
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            uniforms: vec![
                uniform("unity_ObjectToWorld", 0, 4, 4),
                uniform("_Detail_ST", 256, 4, 1),
                uniform("_Detail_TexelSize", 272, 4, 1),
                uniform("_MainTex_TexelSize", 288, 4, 1),
                uniform("_Bound", 512, 4, 1),
                uniform("_G", 528, 4, 1),
            ],
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 544,
            uniform_bindings: vec![
                unbound_shaders::UniformBinding {
                    offset: 0,
                    size: 64,
                },
                unbound_shaders::UniformBinding {
                    offset: 256,
                    size: 48,
                },
                unbound_shaders::UniformBinding {
                    offset: 512,
                    size: 32,
                },
            ],
            textures: vec!["_Detail".into(), "_MainTex".into()],
            texture_dims: Vec::new(),
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            main_texture: true,
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            keywords: Vec::new(),
            blocks: vec![
                unbound_shaders::BlockRange {
                    name: "Params".into(),
                    offset: 512,
                    size: 16,
                },
                unbound_shaders::BlockRange {
                    name: "$Global".into(),
                    offset: 528,
                    size: 16,
                },
            ],
            extra_vertex_inputs: false,
            vertex_inputs: true,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        assert!(
            !layout.bindings[1].has_per_draw_builtin && !layout.bindings[2].has_per_draw_builtin
        );
        assert!(layout.bindings[2].standalone_block.is_none());
        let block_a = material_block(&program, &plan, &layout, &mat_a, &lab, true);
        let block_b = material_block(&program, &plan, &layout, &mat_b, &lab, true);

        let globals = vec![(
            PropName::from("_G"),
            PropertyValue::Vector([4.0, 3.0, 2.0, 1.0]),
        )];
        let mut globals_index = crate::protocol::owned::NameIndex::default();
        globals_index.refresh(&globals);
        let small = |name: PropName| match name.as_str() {
            "_Detail" => Some((64, 32)),
            "_MainTex" => Some((128, 128)),
            _ => None,
        };
        let resized = |name: PropName| match name.as_str() {
            "_Detail" => Some((256, 16)),
            "_MainTex" => Some((128, 128)),
            _ => None,
        };
        let other_main = |name: PropName| match name.as_str() {
            "_Detail" => Some((64, 32)),
            "_MainTex" => Some((32, 8)),
            _ => None,
        };
        let params_1 = 1.0f32.to_le_bytes().repeat(4);
        let params_2 = 7.0f32.to_le_bytes().repeat(4);
        let bound_1 = |name: PropName| {
            (name == "Params").then_some(ConstantBufferRef {
                handle: 3,
                revision: 1,
                bytes: &params_1,
            })
        };
        let bound_2 = |name: PropName| {
            (name == "Params").then_some(ConstantBufferRef {
                handle: 3,
                revision: 2,
                bytes: &params_2,
            })
        };
        let ident = {
            let mut m = [0.0f32; 16];
            for i in 0..4 {
                m[i * 5] = 1.0;
            }
            m
        };
        let base = DrawValues {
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
            screen: [1280.0, 720.0],
            time: 1.0,
            linear: true,
            material: &mat_a,
            overrides: &[],
            hidden: None,
            lab: &lab,
            globals: &globals,
            globals_index: &globals_index,
            globals_revision: 1,
            textures_generation: 1,
            main_texture_handle: 6,
            texture_size: &small,
            constant_buffer: &bound_1,
            instance: None,
            instance_empty: false,
            element: None,
        };
        let cam = CachedCamera::compute(1, CameraInput::from_values(&base), &base);
        let mut caches = UniformCaches::default();
        // Pushes a draw; returns its binding offsets after checking each binding's bytes.
        let mut draw = |values: &DrawValues, block: &MaterialBlock| {
            let offsets = push_program_uniforms(
                7,
                &program,
                &plan,
                &layout,
                Some(block),
                values,
                &cam,
                &mut caches,
            );
            let mut full = vec![0u8; program.uniform_size as usize];
            fill(&program, &plan, values, &mut full);
            for k in 1..3 {
                let b = &layout.bindings[k];
                let at = offsets.offsets[k] as usize;
                assert_eq!(
                    &caches.data[at..at + b.size as usize],
                    &full[b.offset as usize..(b.offset + b.size) as usize],
                    "binding {k}"
                );
            }
            [offsets.offsets[1], offsets.offsets[2]]
        };
        let first = draw(&base, &block_a);
        // The same draw again: both bindings reused.
        assert_eq!(draw(&base, &block_a), first);
        // Another material: its texture's `_ST` differs.
        let other_material = draw(
            &DrawValues {
                material: &mat_b,
                ..base
            },
            &block_b,
        );
        assert_ne!(other_material[0], first[0]);
        // A texture resized (a new generation): its `_TexelSize` differs.
        let resized_texture = draw(
            &DrawValues {
                textures_generation: 2,
                texture_size: &resized,
                ..base
            },
            &block_a,
        );
        assert_ne!(resized_texture[0], first[0]);
        // Another main texture: `_MainTex_TexelSize` differs.
        let main = draw(
            &DrawValues {
                main_texture_handle: 9,
                texture_size: &other_main,
                ..base
            },
            &block_a,
        );
        assert_ne!(main[0], first[0]);
        // The bound buffer's next revision: binding 2's bytes differ.
        let rewritten = draw(
            &DrawValues {
                constant_buffer: &bound_2,
                ..base
            },
            &block_a,
        );
        assert_ne!(rewritten[1], first[1]);
    }

    #[test]
    fn shared_global_binding_and_camera_cache_reuse_and_invalidate() {
        use unbound_shaders::{BlockRange, Uniform, UniformBinding};

        let lab = ShaderLab::parse(
            r#"Shader "S" { Properties { _Color ("C", Color) = (1, 1, 1, 1) } SubShader { Pass { } } }"#,
        )
        .unwrap();
        let mat_a = Material {
            shader: "S".into(),
            properties: vec![("_Color".into(), PropertyValue::Vector([0.2, 0.4, 0.6, 1.0]))],
            ..Default::default()
        };
        let mat_b = Material {
            shader: "S".into(),
            properties: vec![("_Color".into(), PropertyValue::Vector([0.8, 0.1, 0.2, 1.0]))],
            ..Default::default()
        };
        let scalar = |name: &str, offset: u32, rows: u32, columns: u32| Uniform {
            name: name.into(),
            offset,
            rows,
            columns,
            count: 1,
            stride: 0,
            scalar: Scalar::Float,
            unread: false,
        };
        // Binding 0: UnityPerDraw + UnityPerMaterial (per-draw + per-material).
        // Binding 1: $Global (camera built-in + global scalar + unread per-draw built-in).
        // Binding 2: AdditionalLights (camera-free global array).
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            uniforms: vec![
                scalar("unity_ObjectToWorld", 0, 4, 4),
                scalar("_Color", 64, 4, 1),
                scalar("unity_MatrixVP", 256, 4, 4),
                scalar("_WorldSpaceCameraPos", 320, 4, 1),
                scalar("_MainLightIntensity", 336, 1, 1),
                Uniform {
                    name: "glstate_matrix_transpose_modelview0".into(),
                    offset: 352,
                    rows: 4,
                    columns: 4,
                    count: 1,
                    stride: 0,
                    scalar: Scalar::Float,
                    unread: true,
                },
                Uniform {
                    name: "_AdditionalLightsColor".into(),
                    offset: 512,
                    rows: 4,
                    columns: 1,
                    count: 4,
                    stride: 16,
                    scalar: Scalar::Float,
                    unread: false,
                },
            ],
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 576,
            uniform_bindings: vec![
                UniformBinding {
                    offset: 0,
                    size: 80,
                },
                UniformBinding {
                    offset: 256,
                    size: 160,
                },
                UniformBinding {
                    offset: 512,
                    size: 64,
                },
            ],
            textures: Vec::new(),
            texture_dims: Vec::new(),
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            main_texture: false,
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            keywords: Vec::new(),
            blocks: vec![
                BlockRange {
                    name: "UnityPerDraw".into(),
                    offset: 0,
                    size: 64,
                },
                BlockRange {
                    name: "UnityPerMaterial".into(),
                    offset: 64,
                    size: 16,
                },
                BlockRange {
                    name: "$Global".into(),
                    offset: 256,
                    size: 160,
                },
                BlockRange {
                    name: "AdditionalLights".into(),
                    offset: 512,
                    size: 64,
                },
            ],
            extra_vertex_inputs: false,
            vertex_inputs: true,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };

        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        assert!(layout.bindings[0].has_per_draw_builtin);
        assert!(!layout.bindings[1].has_per_draw_builtin && layout.bindings[1].has_camera_builtin);
        assert!(!layout.bindings[2].has_per_draw_builtin && !layout.bindings[2].has_camera_builtin);

        let block_a = material_block(&program, &plan, &layout, &mat_a, &lab, true);
        let block_b = material_block(&program, &plan, &layout, &mat_b, &lab, true);
        assert!(block_a.binding_material_dependent[0]);
        assert!(!block_a.binding_material_dependent[1]);
        assert!(!block_a.binding_material_dependent[2]);

        let ident = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let mut view1 = ident;
        view1[12] = 3.0;
        view1[13] = 4.0;
        view1[14] = -5.0;
        let mut view2 = ident;
        view2[12] = -9.0;
        let mut proj = ident;
        proj[0] = 1.5;
        proj[5] = 2.0;
        proj[10] = -1.02;
        proj[11] = -1.0;
        proj[14] = -0.2;
        proj[15] = 0.0;

        let mut model1 = ident;
        model1[12] = 10.0;
        let mut model2 = ident;
        model2[12] = 20.0;

        let globals1 = vec![
            (
                PropName::from("_MainLightIntensity"),
                PropertyValue::Float(2.5),
            ),
            (
                PropName::from("_AdditionalLightsColor"),
                PropertyValue::Array {
                    components: 4,
                    data: vec![1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0].into(),
                },
            ),
        ];
        let mut globals_index1 = crate::protocol::owned::NameIndex::default();
        globals_index1.refresh(&globals1);
        let size = |_: PropName| None;
        let none_cb = |_: PropName| None;

        let base = DrawValues {
            gizmo_draw: false,
            default_rendering_layer: 1,
            color: [1.0; 4],
            sprite_color: [1.0; 4],
            model: model1,
            view: view1,
            proj,
            gpu_proj: proj,
            flipped: false,
            reversed_z: true,
            camera_view: view1,
            camera_proj: proj,
            camera_clip_planes: None,
            screen: [1280.0, 720.0],
            time: 1.5,
            linear: true,
            material: &mat_a,
            overrides: &[],
            hidden: None,
            lab: &lab,
            globals: &globals1,
            globals_index: &globals_index1,
            globals_revision: 1,
            textures_generation: 1,
            main_texture_handle: 0,
            texture_size: &size,
            constant_buffer: &none_cb,
            instance: None,
            instance_empty: false,
            element: None,
        };

        // CachedCamera must match uncached builtin_value bit-for-bit.
        let cam1 = CachedCamera::compute(1, CameraInput::from_values(&base), &base);
        for which in [
            Builtin::MatrixInvV,
            Builtin::MatrixVP,
            Builtin::InvProjection,
            Builtin::WorldToCamera,
            Builtin::CameraToWorld,
            Builtin::CameraPos,
            Builtin::ProjectionParams,
            Builtin::ScreenParams,
            Builtin::ZBufferParams,
            Builtin::OrthoParams,
            Builtin::Time,
            Builtin::SinTime,
            Builtin::CosTime,
        ] {
            let a =
                builtin_value(which, PropName::EMPTY, PropName::EMPTY, &base, &[], None).unwrap();
            let b = builtin_value(
                which,
                PropName::EMPTY,
                PropName::EMPTY,
                &base,
                &[],
                Some(&cam1),
            )
            .unwrap();
            assert_eq!(
                a.as_slice().iter().map(|x| x.to_bits()).collect::<Vec<_>>(),
                b.as_slice().iter().map(|x| x.to_bits()).collect::<Vec<_>>(),
                "CachedCamera mismatch for {which:?}"
            );
        }

        let mut caches = UniformCaches::default();

        // Draw 1 (mat_a, model1) populates bindings 0, 1, 2.
        let d1 = push_program_uniforms(
            7,
            &program,
            &plan,
            &layout,
            Some(&block_a),
            &base,
            &cam1,
            &mut caches,
        );
        let len_after_d1 = caches.data.len();

        // Draw 2 (mat_b, model2, same camera & globals) MUST reuse BOTH binding 1 and binding 2!
        let v2 = DrawValues {
            model: model2,
            material: &mat_b,
            ..base
        };
        let d2 = push_program_uniforms(
            7,
            &program,
            &plan,
            &layout,
            Some(&block_b),
            &v2,
            &cam1,
            &mut caches,
        );
        assert_ne!(
            d1.offsets[0], d2.offsets[0],
            "per-draw binding stays distinct"
        );
        assert_eq!(
            d1.offsets[1], d2.offsets[1],
            "shared $Global reused across materials"
        );
        assert_eq!(
            d1.offsets[2], d2.offsets[2],
            "shared AdditionalLights reused across materials"
        );
        assert_eq!(
            caches.data.len() - len_after_d1,
            DRAW_SLOT as usize,
            "second draw only allocates per-draw binding 0"
        );

        // Verify bit-exact parity with uncached full fill for all read uniforms of draw 2.
        let mut full2 = vec![0u8; program.uniform_size as usize];
        fill(&program, &plan, &v2, &mut full2);
        for (k, bp) in layout.bindings.iter().enumerate() {
            let at = d2.offsets[k] as usize;
            let lo = bp.offset as usize;
            let len = if k == 1 { 96 } else { bp.size as usize };
            assert_eq!(
                &caches.data[at..at + len],
                &full2[lo..lo + len],
                "binding {k} read bytes must match uncached fill"
            );
        }

        // Camera change invalidates binding 1 (has_camera_builtin) while binding 2 stays shared!
        let v3 = DrawValues {
            view: view2,
            camera_view: view2,
            ..base
        };
        let cam2 = CachedCamera::compute(2, CameraInput::from_values(&v3), &v3);
        let d3 = push_program_uniforms(
            7,
            &program,
            &plan,
            &layout,
            Some(&block_a),
            &v3,
            &cam2,
            &mut caches,
        );
        assert_ne!(
            d3.offsets[1], d1.offsets[1],
            "camera change invalidates $Global"
        );
        assert_eq!(
            d3.offsets[2], d1.offsets[2],
            "camera-free AdditionalLights stays shared"
        );

        // Globals revision change invalidates both binding 1 and binding 2.
        let globals2 = vec![
            (
                PropName::from("_MainLightIntensity"),
                PropertyValue::Float(9.0),
            ),
            (
                PropName::from("_AdditionalLightsColor"),
                PropertyValue::Array {
                    components: 4,
                    data: vec![9.0, 8.0, 7.0, 6.0].into(),
                },
            ),
        ];
        let mut globals_index2 = crate::protocol::owned::NameIndex::default();
        globals_index2.refresh(&globals2);
        let v4 = DrawValues {
            globals: &globals2,
            globals_index: &globals_index2,
            globals_revision: 2,
            ..base
        };
        let d4 = push_program_uniforms(
            7,
            &program,
            &plan,
            &layout,
            Some(&block_a),
            &v4,
            &cam1,
            &mut caches,
        );
        assert_ne!(d4.offsets[1], d1.offsets[1]);
        assert_ne!(d4.offsets[2], d1.offsets[2]);

        // Draw override targeting a uniform in binding 1 bypasses cache without poisoning d1.
        let overrides = [(
            PropName::from("_MainLightIntensity"),
            PropertyValue::Float(42.0),
        )];
        let v5 = DrawValues {
            overrides: &overrides,
            ..base
        };
        let d5 = push_program_uniforms(
            7,
            &program,
            &plan,
            &layout,
            Some(&block_a),
            &v5,
            &cam1,
            &mut caches,
        );
        assert_ne!(
            d5.offsets[1], d1.offsets[1],
            "override bypasses shared binding 1"
        );
        assert_eq!(
            d5.offsets[2], d1.offsets[2],
            "unaffected binding 2 stays shared"
        );
        assert_eq!(
            f32::from_le_bytes(
                caches.data[d5.offsets[1] as usize + 80..d5.offsets[1] as usize + 84]
                    .try_into()
                    .unwrap()
            ),
            42.0
        );
        assert_eq!(
            f32::from_le_bytes(
                caches.data[d1.offsets[1] as usize + 80..d1.offsets[1] as usize + 84]
                    .try_into()
                    .unwrap()
            ),
            2.5
        );
    }

    #[test]
    fn affine_inverse_matches_general_inverse_and_edge_cases() {
        let cases: [Mat; 6] = [
            // Identity
            [
                1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
            ],
            // Non-uniform scale + translation
            [
                2.5, 0.0, 0.0, 0.0, 0.0, -0.5, 0.0, 0.0, 0.0, 0.0, 4.0, 0.0, 12.25, -7.5, 3.125,
                1.0,
            ],
            // Rotation + shear + mirrored scale + large translation
            [
                0.8, 0.6, -0.1, 0.0, -0.5, 0.7, 0.4, 0.0, 0.25, -0.35, -1.2, 0.0, 1024.5, -512.25,
                256.75, 1.0,
            ],
            // Singular affine matrix (zero scale axis) -> identity
            [
                1.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 5.0, 6.0, 7.0, 1.0,
            ],
            // Perspective projection (non-affine bottom row) -> general fallback
            [
                1.5, 0.0, 0.0, 0.0, 0.0, 2.0, 0.0, 0.0, 0.0, 0.0, -1.02, -1.0, 0.0, 0.0, -0.2, 0.0,
            ],
            // General non-affine matrix with non-zero m[3]/m[7]/m[11]
            [
                1.2, 0.1, 0.0, 0.05, -0.2, 0.9, 0.3, -0.02, 0.0, -0.1, 1.1, 0.04, 3.0, -2.0, 1.5,
                1.3,
            ],
        ];
        for (idx, m) in cases.iter().enumerate() {
            let fast = inverse(m);
            let general = inverse_general(m);
            // The rotation and scale part of an affine matrix's inverse is the general one's,
            // bit for bit (the translation is computed differently).
            for k in [0, 1, 2, 4, 5, 6, 8, 9, 10] {
                assert_eq!(
                    fast[k].to_bits(),
                    general[k].to_bits(),
                    "case {idx} elem {k}"
                );
            }
            for (k, (&a, &b)) in fast.iter().zip(general.iter()).enumerate() {
                let tol = 1e-5 * b.abs().max(1.0);
                assert!(
                    (a - b).abs() <= tol,
                    "case {idx} elem {k}: fast={a} vs general={b}"
                );
            }
        }
    }

    #[test]
    fn prepadded_material_block_and_single_pass_overrides_match_full_fill() {
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            uniforms: vec![
                uniform("_Color", 0, 4, 1),
                uniform("_Spec", 16, 4, 1),
                uniform("_MainTex_ST", 32, 4, 1),
            ],
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 48,
            uniform_bindings: vec![unbound_shaders::UniformBinding {
                offset: 0,
                size: 48,
            }],
            textures: Vec::new(),
            texture_dims: Vec::new(),
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            main_texture: false,
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            keywords: Vec::new(),
            blocks: Vec::new(),
            extra_vertex_inputs: false,
            vertex_inputs: true,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        let lab = ShaderLab::default();
        let mat = Material {
            shader: String::new(),
            render_queue: 2000,
            keywords: Vec::new(),
            properties: vec![("_Color".into(), PropertyValue::Vector([0.2, 0.3, 0.4, 1.0]))],
            index: Default::default(),
        };
        let block = material_block(&program, &plan, &layout, &mat, &lab, false);
        assert_eq!(
            block.binding_bytes[0].len(),
            DRAW_SLOT as usize,
            "non-empty static binding bytes are pre-padded to DRAW_SLOT"
        );
        assert!(
            block.binding_bytes[0][48..].iter().all(|&b| b == 0),
            "padding past binding size stays zero"
        );

        let overrides = vec![
            (PropName::from("_Unused"), PropertyValue::Buffer(99)),
            (
                PropName::from("_Color"),
                PropertyValue::Vector([1.0, 0.0, 0.0, 1.0]),
            ),
            (
                PropName::from("_Color"),
                PropertyValue::Vector([0.0, 1.0, 0.0, 1.0]),
            ),
            (
                PropName::from("_Spec"),
                PropertyValue::Vector([9.0, 9.0, 9.0, 9.0]),
            ),
            (
                PropName::from("_MainTex"),
                PropertyValue::Texture {
                    handle: 5,
                    st: [2.0, 3.0, 0.5, 0.25],
                },
            ),
        ];
        let globals: Vec<(PropName, PropertyValue)> = Vec::new();
        let globals_index = crate::protocol::owned::NameIndex::default();
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let values = DrawValues {
            model: [
                1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
            ],
            gizmo_draw: false,
            default_rendering_layer: 1,
            color: [1.0; 4],
            sprite_color: [1.0; 4],
            view: [
                1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
            ],
            proj: [
                1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
            ],
            gpu_proj: [
                1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
            ],
            flipped: false,
            reversed_z: false,
            camera_view: [
                1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
            ],
            camera_proj: [
                1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
            ],
            camera_clip_planes: None,
            screen: [640.0, 480.0],
            time: 1.0,
            linear: false,
            material: &mat,
            overrides: &overrides,
            hidden: Some(PropName::from("_Spec")),
            lab: &lab,
            globals: &globals,
            globals_index: &globals_index,
            globals_revision: 1,
            textures_generation: 1,
            main_texture_handle: 5,
            texture_size: &size,
            constant_buffer: &cb,
            instance: None,
            instance_empty: false,
            element: None,
        };
        let cam = CachedCamera::compute(1, CameraInput::from_values(&values), &values);
        let mut caches = UniformCaches::default();
        let d = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &values,
            &cam,
            &mut caches,
        );
        let mut full = vec![0u8; 48];
        fill(&program, &plan, &values, &mut full);
        let at = d.offsets[0] as usize;
        assert_eq!(&caches.data[at..at + 48], &full[..]);
        assert!(
            caches.data[at + 48..at + DRAW_SLOT as usize]
                .iter()
                .all(|&b| b == 0)
        );
    }

    #[test]
    fn default_rendering_layer_follows_pipeline_state_and_material_override_wins() {
        let identity = [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let mat = Material {
            shader: String::new(),
            render_queue: 2000,
            keywords: Vec::new(),
            properties: Vec::new(),
            index: Default::default(),
        };
        let lab = ShaderLab::default();
        let globals = Vec::new();
        let globals_index = crate::protocol::owned::NameIndex::default();
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let base = DrawValues {
            model: identity,
            gizmo_draw: false,
            default_rendering_layer: 0,
            color: [1.0; 4],
            sprite_color: [1.0; 4],
            view: identity,
            proj: identity,
            gpu_proj: identity,
            flipped: false,
            reversed_z: false,
            camera_view: identity,
            camera_proj: identity,
            camera_clip_planes: None,
            screen: [64.0, 64.0],
            time: 0.0,
            linear: false,
            material: &mat,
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
        let src = Source::of("unity_RenderingLayer");
        let layer_prop = PropName::from("unity_RenderingLayer");
        let Some(Value::Vector(v0)) = value(layer_prop, PropName::EMPTY, src, &base, &[]) else {
            panic!("expected vector for unity_RenderingLayer");
        };
        assert_eq!(v0[0].to_bits(), 0);

        let srp = DrawValues {
            default_rendering_layer: 1,
            ..base
        };
        let Some(Value::Vector(v1)) = value(layer_prop, PropName::EMPTY, src, &srp, &[]) else {
            panic!("expected vector for unity_RenderingLayer");
        };
        assert_eq!(v1[0].to_bits(), 1);

        let mat_override = Material {
            shader: String::new(),
            render_queue: 2000,
            keywords: Vec::new(),
            properties: vec![(
                "unity_RenderingLayer".into(),
                PropertyValue::Vector([f32::from_bits(7), 0.0, 0.0, 0.0]),
            )],
            index: Default::default(),
        };
        let with_mat = DrawValues {
            material: &mat_override,
            ..base
        };
        let Some(Value::Vector(vm)) = value(layer_prop, PropName::EMPTY, src, &with_mat, &[])
        else {
            panic!("expected vector for unity_RenderingLayer");
        };
        assert_eq!(vm[0].to_bits(), 7);
    }

    #[test]
    fn explicit_clip_planes_avoid_float32_projection_cancellation() {
        // Perspective projection for near=0.3, far=1000.0 (m22 = -(f+n)/(f-n), m23 = -2*f*n/(f-n)).
        let near = 0.3f32;
        let far = 1000.0f32;
        let mut proj = [0.0f32; 16];
        proj[0] = 1.0;
        proj[5] = 1.0;
        proj[10] = -(far + near) / (far - near);
        proj[11] = -1.0;
        proj[14] = -2.0 * far * near / (far - near);

        // Matrix recovery suffers float32 cancellation on m22 + 1.0, shifting far away from 1000.0.
        let (_, recovered_far, ortho) = effective_clip_planes(&proj, None);
        assert!(!ortho);
        assert!((recovered_far - far).abs() > 0.05);

        // Explicit clip planes keep exact near/far in both _ProjectionParams and _ZBufferParams,
        // and CachedCamera keys on them so changing clip planes invalidates the cache.
        let identity = [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let mat = Material {
            shader: String::new(),
            render_queue: 2000,
            keywords: Vec::new(),
            properties: Vec::new(),
            index: Default::default(),
        };
        let lab = ShaderLab::default();
        let globals = Vec::new();
        let globals_index = Default::default();
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let v_exact = DrawValues {
            model: identity,
            gizmo_draw: false,
            default_rendering_layer: 0,
            color: [1.0; 4],
            sprite_color: [1.0; 4],
            view: identity,
            proj,
            gpu_proj: proj,
            flipped: false,
            reversed_z: false,
            camera_view: identity,
            camera_proj: proj,
            camera_clip_planes: Some([near, far]),
            screen: [200.0, 150.0],
            time: 0.0,
            linear: true,
            material: &mat,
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
        let v_fallback = DrawValues {
            camera_clip_planes: None,
            ..v_exact
        };
        assert_ne!(
            CameraInput::from_values(&v_exact),
            CameraInput::from_values(&v_fallback)
        );
        let cached = CachedCamera::compute(1, CameraInput::from_values(&v_exact), &v_exact);
        assert_eq!(cached.projection_params, [1.0, near, far, 1.0 / far]);
        let expected_zx = 1.0 - far / near;
        let expected_zy = far / near;
        assert_eq!(
            cached.zbuffer_params,
            [
                expected_zx,
                expected_zy,
                expected_zx / far,
                expected_zy / far
            ]
        );
        let Some(Value::Vector(uncached_pp)) = value(
            PropName::from("_ProjectionParams"),
            PropName::EMPTY,
            Source::of("_ProjectionParams"),
            &v_exact,
            &[],
        ) else {
            panic!("expected vector");
        };
        assert_eq!(uncached_pp, cached.projection_params);
        let Some(Value::Vector(uncached_zb)) = value(
            PropName::from("_ZBufferParams"),
            PropName::EMPTY,
            Source::of("_ZBufferParams"),
            &v_exact,
            &[],
        ) else {
            panic!("expected vector");
        };
        assert_eq!(uncached_zb, cached.zbuffer_params);
    }

    #[test]
    fn override_dedup_and_instanced_sharing_and_templates_match_fill() {
        let binding = |offset, size| unbound_shaders::UniformBinding { offset, size };
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            instanced_properties: vec!["_Cut".into()],
            mesh_instance_stride: Some(0),
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniforms: vec![
                uniform("unity_ObjectToWorld", 0, 4, 4),
                uniform("_Cut", 64, 1, 1),
                uniform("unity_MatrixVP", 256, 4, 4),
                uniform("_Glob", 320, 1, 1),
                uniform("_Mat", 512, 1, 1),
            ],
            uniform_size: 528,
            uniform_bindings: vec![binding(0, 80), binding(256, 80), binding(512, 16)],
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
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        let mut material = Material::default();
        material
            .properties
            .push(("_Mat".into(), PropertyValue::Float(4.0)));
        material
            .properties
            .push(("_Cut".into(), PropertyValue::Float(0.25)));
        let lab = ShaderLab::default();
        let block = material_block(&program, &plan, &layout, &material, &lab, false);
        let globals = vec![(PropName::from("_Glob"), PropertyValue::Float(7.5))];
        let mut globals_index = crate::protocol::owned::NameIndex::default();
        globals_index.refresh(&globals);
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let ident = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let base_values = DrawValues {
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
            screen: [640.0, 480.0],
            time: 1.0,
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
        let cam = CachedCamera::compute(1, CameraInput::from_values(&base_values), &base_values);
        let mut caches = UniformCaches::default();

        // Non-instanced draw and MeshInstance replay draws share non-per-draw binding 1.
        let mut model_b = ident;
        model_b[12] = 5.0;
        let inst0 = DrawValues {
            model: model_b,
            instance: Some(0),
            ..base_values
        };
        let inst1 = DrawValues {
            model: model_b,
            instance: Some(1),
            ..base_values
        };
        let d_base = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &base_values,
            &cam,
            &mut caches,
        );
        let d_i0 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &inst0,
            &cam,
            &mut caches,
        );
        let d_i1 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &inst1,
            &cam,
            &mut caches,
        );
        assert_eq!(
            d_base.offsets[1], d_i0.offsets[1],
            "MeshInstance replay draw must share non-per-draw binding 1"
        );
        assert_eq!(d_base.offsets[1], d_i1.offsets[1]);
        assert_ne!(
            d_base.offsets[0], d_i0.offsets[0],
            "per-draw model binding 0 must stay distinct"
        );

        // Simple override dedup (Fast Path 3): identical `_Glob` overrides share binding 1,
        // while a distinct override value gets its own binding 1 offset.
        let ov_a = vec![(PropName::from("_Glob"), PropertyValue::Float(12.25))];
        let ov_b = vec![(PropName::from("_Glob"), PropertyValue::Float(99.5))];
        let v_ov_a1 = DrawValues {
            overrides: &ov_a,
            ..base_values
        };
        let v_ov_a2 = DrawValues {
            model: model_b,
            overrides: &ov_a,
            ..base_values
        };
        let v_ov_b = DrawValues {
            overrides: &ov_b,
            ..base_values
        };
        let d_a1 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v_ov_a1,
            &cam,
            &mut caches,
        );
        let d_a2 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v_ov_a2,
            &cam,
            &mut caches,
        );
        let d_b = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v_ov_b,
            &cam,
            &mut caches,
        );
        assert_ne!(d_a1.offsets[1], d_base.offsets[1]);
        assert_eq!(
            d_a1.offsets[1], d_a2.offsets[1],
            "identical simple draw overrides on non-per-draw binding must deduplicate"
        );
        assert_ne!(
            d_a1.offsets[1], d_b.offsets[1],
            "distinct draw overrides must not collide"
        );
        assert!(
            caches.binding_templates.len() <= 3,
            "expected bounded pass-wide templates, got {}",
            caches.binding_templates.len()
        );

        // Every draw's packed bindings must match `fill()` bit-for-bit.
        for (label, vals, offs) in [
            ("base", &base_values, d_base),
            ("inst0", &inst0, d_i0),
            ("inst1", &inst1, d_i1),
            ("ov_a1", &v_ov_a1, d_a1),
            ("ov_a2", &v_ov_a2, d_a2),
            ("ov_b", &v_ov_b, d_b),
        ] {
            let mut expected = vec![0u8; program.uniform_size as usize];
            fill(&program, &plan, vals, &mut expected);
            let mut actual = vec![0u8; program.uniform_size as usize];
            for (k, bp) in layout.bindings.iter().enumerate() {
                let src_start = offs.offsets[k] as usize;
                let dst_start = bp.offset as usize;
                let len = bp.size as usize;
                actual[dst_start..dst_start + len]
                    .copy_from_slice(&caches.data[src_start..src_start + len]);
            }
            assert_eq!(actual, expected, "bit mismatch for {label}");
        }
    }

    #[test]
    fn huge_draw_batch_grows_uniform_slab_without_overflow_or_corruption() {
        const DRAWS: usize = 12_000;
        let binding = |offset, size| unbound_shaders::UniformBinding { offset, size };
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniforms: vec![
                uniform("unity_ObjectToWorld", 0, 4, 4),
                uniform("_Glob", 256, 1, 1),
            ],
            uniform_size: 272,
            uniform_bindings: vec![binding(0, 64), binding(256, 16)],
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
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        let material = Material::default();
        let lab = ShaderLab::default();
        let block = material_block(&program, &plan, &layout, &material, &lab, false);
        let globals = vec![(PropName::from("_Glob"), PropertyValue::Float(3.25))];
        let mut globals_index = crate::protocol::owned::NameIndex::default();
        globals_index.refresh(&globals);
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let ident = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let mut values = DrawValues {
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
            screen: [1280.0, 720.0],
            time: 0.5,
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
        let cam = CachedCamera::compute(1, CameraInput::from_values(&values), &values);
        let mut caches = UniformCaches::default();
        let mut recorded = Vec::with_capacity(DRAWS);
        for i in 0..DRAWS {
            values.model[12] = i as f32;
            let offs = push_program_uniforms(
                0,
                &program,
                &plan,
                &layout,
                Some(&block),
                &values,
                &cam,
                &mut caches,
            );
            for k in 0..offs.count as usize {
                assert_eq!(offs.offsets[k] as u64 % DRAW_SLOT, 0);
            }
            recorded.push(offs);
        }
        // Shared binding 1 must reuse one slot across all 12,000 draws.
        let shared_b1 = recorded[0].offsets[1];
        for (i, offs) in recorded.iter().enumerate() {
            assert_eq!(offs.offsets[1], shared_b1);
            let tx_off = offs.offsets[0] as usize + 12 * 4;
            let tx = f32::from_le_bytes(caches.data[tx_off..tx_off + 4].try_into().unwrap());
            assert_eq!(tx, i as f32, "corrupted model translation at draw {i}");
        }
    }

    #[test]
    fn templated_binding_array_overrides_match_fill_for_shorter_and_non_array_overrides() {
        let binding = |offset, size| unbound_shaders::UniformBinding { offset, size };
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniforms: vec![
                uniform("unity_ObjectToWorld", 0, 4, 4),
                Uniform {
                    count: 3,
                    stride: 16,
                    ..uniform("_Weights", 64, 4, 1)
                },
            ],
            uniform_size: 112,
            uniform_bindings: vec![binding(0, 112)],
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
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        let mut material = Material::default();
        material.properties.push((
            "_Weights".into(),
            PropertyValue::Array {
                components: 4,
                data: vec![
                    1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0, 9.0, 10.0, 11.0, 12.0,
                ]
                .into(),
            },
        ));
        let lab = ShaderLab::default();
        let block = material_block(&program, &plan, &layout, &material, &lab, false);
        let globals = vec![(
            PropName::from("_Weights"),
            PropertyValue::Array {
                components: 4,
                data: vec![20.0, 21.0, 22.0, 23.0, 24.0, 25.0, 26.0, 27.0].into(),
            },
        )];
        let mut globals_index = crate::protocol::owned::NameIndex::default();
        globals_index.refresh(&globals);
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let ident = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let base_values = DrawValues {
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
            screen: [640.0, 480.0],
            time: 1.0,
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
        let cam = CachedCamera::compute(1, CameraInput::from_values(&base_values), &base_values);
        let mut caches = UniformCaches::default();

        // Warm binding template with the full 3-element material array.
        let d_base = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &base_values,
            &cam,
            &mut caches,
        );
        // Shorter array override: elements 1..3 must be zero, not stale template bytes.
        let short_ov = vec![(
            PropName::from("_Weights"),
            PropertyValue::Array {
                components: 4,
                data: vec![99.0, 98.0, 97.0, 96.0].into(),
            },
        )];
        let v_short = DrawValues {
            overrides: &short_ov,
            ..base_values
        };
        let d_short = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v_short,
            &cam,
            &mut caches,
        );
        // Non-Array override (Float): must fall back to globals (2 elements + 0 tail), not
        // retain the 3-element material array baked into the template.
        let scalar_ov = vec![(PropName::from("_Weights"), PropertyValue::Float(42.0))];
        let v_scalar = DrawValues {
            overrides: &scalar_ov,
            ..base_values
        };
        let d_scalar = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v_scalar,
            &cam,
            &mut caches,
        );

        for (label, vals, offs) in [
            ("base", &base_values, d_base),
            ("shorter_array_override", &v_short, d_short),
            ("non_array_override", &v_scalar, d_scalar),
        ] {
            let mut expected = vec![0u8; program.uniform_size as usize];
            fill(&program, &plan, vals, &mut expected);
            let start = offs.offsets[0] as usize;
            let actual = &caches.data[start..start + program.uniform_size as usize];
            assert_eq!(actual, expected.as_slice(), "mismatch for {label}");
        }
    }

    const BOUND: [u8; 16] = {
        let (a, b) = (7.0f32.to_le_bytes(), 8.0f32.to_le_bytes());
        [
            a[0], a[1], a[2], a[3], 0, 0, 0, 0, 0, 0, 0, 0, b[0], b[1], b[2], b[3],
        ]
    };

    #[test]
    fn write_array_at_bulk_matches_scalar_oracle_across_shapes() {
        fn oracle(u: &Uniform, offset: usize, components: u32, data: &[f32], out: &mut [u8]) {
            let mut put = |at: usize, x: f32| {
                if at + 4 > out.len() {
                    return;
                }
                let bytes = match u.scalar {
                    Scalar::Float => x.to_le_bytes(),
                    Scalar::Int => (x as i32).to_le_bytes(),
                    Scalar::Uint => (x as u32).to_le_bytes(),
                };
                out[at..at + 4].copy_from_slice(&bytes);
            };
            if components == 0 {
                for (i, x) in data.iter().enumerate() {
                    put(offset + i * 4, *x);
                }
                return;
            }
            let n = components as usize;
            let (rows, columns) = (u.rows.max(1) as usize, u.columns.max(1) as usize);
            let count = (u.count as usize).min(data.len() / n);
            for i in 0..count {
                let element = &data[i * n..(i + 1) * n];
                let base = offset + i * u.stride as usize;
                for c in 0..columns {
                    for r in 0..rows {
                        if let Some(x) = element.get(c * 4 + r) {
                            put(base + c * 16 + r * 4, *x);
                        }
                    }
                }
            }
        }

        let data: Vec<f32> = (0..128).map(|i| i as f32 * 1.25 - 10.5).collect();
        let cases: &[(u32, u32, u32, u32, u32, Scalar, usize, usize)] = &[
            // (components, rows, cols, count, stride, scalar, offset, out_len)
            (0, 1, 1, 16, 4, Scalar::Float, 8, 96),
            (0, 1, 1, 16, 4, Scalar::Float, 8, 22),
            (4, 4, 1, 6, 16, Scalar::Float, 16, 128),
            (4, 4, 1, 6, 16, Scalar::Float, 16, 52),
            (16, 4, 4, 4, 64, Scalar::Float, 0, 256),
            (16, 4, 4, 4, 64, Scalar::Float, 0, 108),
            (1, 1, 1, 8, 4, Scalar::Float, 4, 64),
            (4, 3, 1, 5, 16, Scalar::Float, 0, 96),
            (16, 3, 4, 3, 64, Scalar::Float, 0, 180),
            (4, 4, 1, 4, 32, Scalar::Float, 0, 128),
            (4, 4, 1, 4, 16, Scalar::Int, 0, 64),
            (4, 4, 1, 4, 16, Scalar::Uint, 0, 64),
        ];
        for &(components, rows, columns, count, stride, scalar, offset, out_len) in cases {
            let u = Uniform {
                name: "_Arr".into(),
                offset: offset as u32,
                rows,
                columns,
                count,
                stride,
                scalar,
                unread: false,
            };
            let mut got = vec![0xAAu8; out_len];
            let mut expected = vec![0xAAu8; out_len];
            write_array_at(&u, offset, components, &data, got.as_mut_slice());
            oracle(&u, offset, components, &data, expected.as_mut_slice());
            assert_eq!(
                got, expected,
                "write_array_at mismatch for comp={components} {rows}x{columns} count={count} stride={stride} {scalar:?} off={offset} len={out_len}"
            );
        }
    }

    #[test]
    fn override_bits_prefilter_matches_fill_including_shadowing_buffer() {
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 64,
            uniform_bindings: vec![unbound_shaders::UniformBinding {
                offset: 0,
                size: 64,
            }],
            uniforms: vec![uniform("_Gain", 0, 1, 1), uniform("_MainTex_ST", 16, 4, 1)],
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
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        for &prop in layout.override_targets.keys() {
            let bidx = (prop.id() as usize) & 511;
            assert_ne!(
                (layout.override_bits[bidx >> 6] >> (bidx & 63)) & 1,
                0,
                "override_bits missing bit for {}",
                prop.as_str()
            );
        }
        let mut material = Material::default();
        material
            .properties
            .push(("_Gain".into(), PropertyValue::Float(9.0)));
        material.properties.push((
            "_MainTex".into(),
            PropertyValue::Texture {
                handle: 5,
                st: [4.0, 5.0, 0.5, 0.5],
            },
        ));
        let lab = ShaderLab::default();
        let block = material_block(&program, &plan, &layout, &material, &lab, false);
        let globals = vec![(PropName::from("_Gain"), PropertyValue::Float(2.0))];
        let mut globals_index = crate::protocol::owned::NameIndex::default();
        globals_index.refresh(&globals);
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let ident = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        // Case 1: unrelated buffer + matching scalar and texture overrides.
        let overrides_normal = vec![
            (PropName::from("_UnusedBuffer"), PropertyValue::Buffer(77)),
            (PropName::from("_UnusedScalar"), PropertyValue::Float(99.0)),
            (PropName::from("_Gain"), PropertyValue::Float(3.5)),
            (
                PropName::from("_MainTex"),
                PropertyValue::Texture {
                    handle: 1,
                    st: [2.0, 3.0, 0.25, 0.75],
                },
            ),
        ];
        // Case 2: buffer overrides shadowing declared uniform `_Gain` and texture base `_MainTex`
        // must match `fill()` semantics (shadowing material values instead of preserving them).
        let overrides_shadow = vec![
            (PropName::from("_Gain"), PropertyValue::Buffer(88)),
            (PropName::from("_MainTex"), PropertyValue::Buffer(89)),
        ];
        let mut caches = UniformCaches::default();
        for (label, overrides) in [
            ("unrelated_buffer", overrides_normal.as_slice()),
            ("shadowing_buffer", overrides_shadow.as_slice()),
        ] {
            let values = DrawValues {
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
                screen: [640.0, 480.0],
                time: 1.0,
                linear: false,
                material: &material,
                overrides,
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
            let cam = CachedCamera::compute(1, CameraInput::from_values(&values), &values);
            let offs = push_program_uniforms(
                0,
                &program,
                &plan,
                &layout,
                Some(&block),
                &values,
                &cam,
                &mut caches,
            );
            let mut expected = vec![0u8; 64];
            fill(&program, &plan, &values, &mut expected);
            let start = offs.offsets[0] as usize;
            assert_eq!(
                &caches.data[start..start + 64],
                expected.as_slice(),
                "mismatch for {label}"
            );
        }
    }

    #[test]
    fn camera_revision_cache_reuses_and_invalidates() {
        let material = Material::default();
        let lab = ShaderLab::default();
        let globals = Vec::new();
        let globals_index = crate::protocol::owned::NameIndex::default();
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let ident = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let mut values = DrawValues {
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
            screen: [800.0, 600.0],
            time: 2.0,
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
        let mut cache = None;
        let mut next_id = 1u64;
        let id1 = update_camera_cache(&mut cache, &mut next_id, &values, 10).id;
        assert_eq!(
            update_camera_cache(&mut cache, &mut next_id, &values, 10).id,
            id1
        );
        values.screen = [1280.0, 720.0];
        let cam2 = update_camera_cache(&mut cache, &mut next_id, &values, 11);
        assert_ne!(cam2.id, id1);
        assert_eq!(cam2.screen_params[0], 1280.0);
        assert_eq!(cam2.screen_params[1], 720.0);
    }

    #[test]
    fn gpu_instancing_layout_writes_matrices_lightmaps_terrain_and_custom_props() {
        use crate::commands::{
            ArenaRange, INSTANCED_BATCH_HAS_LIGHTMAP_ST, INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA,
            InstancedBatch,
        };
        use unbound_shaders::{BlockRange, Compiled, Scalar, Uniform, UniformBinding};

        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 720,
            uniform_bindings: vec![UniformBinding {
                offset: 0,
                size: 720,
            }],
            uniforms: vec![
                Uniform {
                    name: "unity_BaseInstanceID".into(),
                    offset: 0,
                    scalar: Scalar::Int,
                    rows: 1,
                    columns: 1,
                    count: 1,
                    stride: 0,
                    unread: false,
                },
                Uniform {
                    name: "unity_InstanceCount".into(),
                    offset: 4,
                    scalar: Scalar::Int,
                    rows: 1,
                    columns: 1,
                    count: 1,
                    stride: 0,
                    unread: false,
                },
                Uniform {
                    name: "unity_ObjectToWorldArray".into(),
                    offset: 16,
                    scalar: Scalar::Float,
                    rows: 4,
                    columns: 4,
                    count: 4,
                    stride: 128,
                    unread: false,
                },
                Uniform {
                    name: "unity_WorldToObjectArray".into(),
                    offset: 80,
                    scalar: Scalar::Float,
                    rows: 4,
                    columns: 4,
                    count: 4,
                    stride: 128,
                    unread: false,
                },
                Uniform {
                    name: "unity_LightmapSTArray".into(),
                    offset: 528,
                    scalar: Scalar::Float,
                    rows: 4,
                    columns: 1,
                    count: 4,
                    stride: 16,
                    unread: false,
                },
                Uniform {
                    name: "_TerrainPatchInstanceData".into(),
                    offset: 592,
                    scalar: Scalar::Float,
                    rows: 4,
                    columns: 1,
                    count: 4,
                    stride: 16,
                    unread: false,
                },
                Uniform {
                    name: "_TintColor".into(),
                    offset: 656,
                    scalar: Scalar::Float,
                    rows: 4,
                    columns: 1,
                    count: 4,
                    stride: 16,
                    unread: false,
                },
            ],
            textures: Vec::new(),
            texture_dims: Vec::new(),
            main_texture: false,
            keywords: vec!["INSTANCING_ON".into()],
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            blocks: vec![
                BlockRange {
                    name: "UnityDrawCallInfo".into(),
                    offset: 0,
                    size: 16,
                },
                BlockRange {
                    name: "UnityInstancing_PerDraw0".into(),
                    offset: 16,
                    size: 512,
                },
                BlockRange {
                    name: "UnityInstancing_PerDraw2".into(),
                    offset: 528,
                    size: 64,
                },
                BlockRange {
                    name: "UnityInstancing_Terrain".into(),
                    offset: 592,
                    size: 64,
                },
                BlockRange {
                    name: "UnityInstancing_Props".into(),
                    offset: 656,
                    size: 64,
                },
            ],
            extra_vertex_inputs: false,
            vertex_inputs: false,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };

        let layout = GpuInstancingLayout::of(&program);
        assert!(layout.supported_for(0, 4));
        assert!(!layout.supported_for(0, 5));
        assert!(!layout.supported_for(0, 0));
        assert!(layout.supported_for(INSTANCED_BATCH_HAS_LIGHTMAP_ST, 4));
        assert!(layout.supported_for(INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA, 4));

        // Dimension mismatch on a builtin instancing array must reject hardware batching.
        let mut bad_dim_program = program.clone();
        bad_dim_program.uniforms[4].rows = 1;
        assert!(!GpuInstancingLayout::of(&bad_dim_program).supported_for(0, 2));

        // 0x0 unsupported field sentinel from fit.rs must reject hardware batching.
        let mut unsupported_sentinel = program.clone();
        unsupported_sentinel.uniforms.push(Uniform {
            name: "_NestedStructProp".into(),
            offset: 672,
            scalar: Scalar::Float,
            rows: 0,
            columns: 0,
            count: 4,
            stride: 16,
            unread: false,
        });
        assert!(!GpuInstancingLayout::of(&unsupported_sentinel).supported_for(0, 2));

        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let bindings = ProgramBindings::of(&program, &plan);
        let mut material = Material::default();
        material.properties.push((
            "_TintColor".into(),
            PropertyValue::Vector([0.25, 0.5, 0.75, 1.0]),
        ));
        let lab = ShaderLab::default();
        let globals = Vec::new();
        let globals_index = crate::protocol::owned::NameIndex::default();
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let ident = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let values = DrawValues {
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
            screen: [640.0, 480.0],
            time: 0.0,
            linear: true,
            material: &material,
            overrides: &[],
            hidden: None,
            lab: &lab,
            globals: &globals,
            globals_index: &globals_index,
            globals_revision: 0,
            textures_generation: 0,
            main_texture_handle: 0,
            texture_size: &size,
            constant_buffer: &cb,
            instance: None,
            instance_empty: false,
            element: None,
        };

        let m0 = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 3.0, -4.0, 5.0, 1.0,
        ];
        let m1 = [
            2.0f32, 0.0, 0.0, 0.0, 0.0, 2.0, 0.0, 0.0, 0.0, 0.0, 2.0, 0.0, 10.0, 0.0, 0.0, 1.0,
        ];
        let mut floats = Vec::new();
        floats.extend_from_slice(&m0);
        floats.extend_from_slice(&m1);
        floats.extend_from_slice(&[0.5, 0.5, 0.0, 0.0, 0.25, 0.25, 0.5, 0.5]); // lightmap ST
        floats.extend_from_slice(&[16.0, 32.0, 1.0, 0.0, 48.0, 64.0, 2.0, 0.0]); // terrain patch
        let batch = InstancedBatch {
            count: 2,
            flags: INSTANCED_BATCH_HAS_LIGHTMAP_ST | INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA,
            floats: ArenaRange::EMPTY,
        };
        let mut buf = vec![0u8; 720];
        write_instanced_batch_to(
            &program,
            &plan,
            &bindings,
            &layout,
            &batch,
            &floats,
            &values,
            &mut buf[..],
            |off| Some(off as usize),
        );

        let read_i32 = |off: usize| i32::from_le_bytes(buf[off..off + 4].try_into().unwrap());
        let read_f32 = |off: usize| f32::from_le_bytes(buf[off..off + 4].try_into().unwrap());
        assert_eq!(read_i32(0), 0); // unity_BaseInstanceID
        assert_eq!(read_i32(4), 2); // unity_InstanceCount
        // Instance 0 translation & inverse translation
        assert!((read_f32(16 + 12 * 4) - 3.0).abs() < 1e-5);
        assert!((read_f32(80 + 12 * 4) - (-3.0)).abs() < 1e-5);
        // Instance 1 scale=2 & inverse scale=0.5, inverse tx = -5.0
        assert!((read_f32(16 + 128) - 2.0).abs() < 1e-5);
        assert!((read_f32(80 + 128) - 0.5).abs() < 1e-5);
        assert!((read_f32(80 + 128 + 12 * 4) - (-5.0)).abs() < 1e-5);
        // Lightmap ST per instance
        assert!((read_f32(528) - 0.5).abs() < 1e-5);
        assert!((read_f32(528 + 16 + 8) - 0.5).abs() < 1e-5);
        // Terrain patch data per instance
        assert!((read_f32(592) - 16.0).abs() < 1e-5);
        assert!((read_f32(592 + 16 + 8) - 2.0).abs() < 1e-5);
        // Custom instanced prop replicated to both instances
        assert!((read_f32(656 + 4) - 0.5).abs() < 1e-5);
        assert!((read_f32(656 + 16 + 8) - 0.75).abs() < 1e-5);
    }

    #[test]
    fn shared_identity_bindings_deduplicates_identity_and_separates_controls() {
        use unbound_shaders::{Compiled, Scalar, Uniform};
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 128,
            uniform_bindings: vec![unbound_shaders::UniformBinding {
                offset: 0,
                size: 128,
            }],
            uniforms: vec![
                Uniform {
                    name: "unity_ObjectToWorld".into(),
                    offset: 0,
                    scalar: Scalar::Float,
                    rows: 4,
                    columns: 4,
                    count: 1,
                    stride: 0,
                    unread: false,
                },
                Uniform {
                    name: "unity_MatrixVP".into(),
                    offset: 64,
                    scalar: Scalar::Float,
                    rows: 4,
                    columns: 4,
                    count: 1,
                    stride: 0,
                    unread: false,
                },
            ],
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
            vertex_inputs: true,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        assert!(layout.bindings[0].has_per_draw_builtin);
        let material = Material::default();
        let lab = ShaderLab::default();
        let block = material_block(&program, &plan, &layout, &material, &lab, true);
        let globals = Vec::new();
        let globals_index = crate::protocol::owned::NameIndex::default();
        let size = |_: PropName| None;
        let cb = |_: PropName| None;
        let ident = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let mut translated = ident;
        translated[12] = 7.0;

        let make_values = |model: [f32; 16], view: [f32; 16], color: [f32; 4]| DrawValues {
            gizmo_draw: false,
            default_rendering_layer: 1,
            color,
            sprite_color: color,
            model,
            view,
            proj: ident,
            gpu_proj: ident,
            flipped: false,
            reversed_z: true,
            camera_view: view,
            camera_proj: ident,
            camera_clip_planes: None,
            screen: [640.0, 480.0],
            time: 0.0,
            linear: true,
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

        let mut caches = UniformCaches::default();
        let v1 = make_values(ident, ident, [1.0; 4]);
        let cam1 = CachedCamera::compute(1, CameraInput::from_values(&v1), &v1);
        let o1 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v1,
            &cam1,
            &mut caches,
        );
        let bytes_after_first = caches.data.len();

        // Second identical identity-model draw must reuse the exact same dynamic offset without growing data.
        let o2 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v1,
            &cam1,
            &mut caches,
        );
        assert_eq!(o1.offsets[0], o2.offsets[0]);
        assert_eq!(caches.data.len(), bytes_after_first);

        // Control 1: non-identity model must allocate a fresh slot with the translated matrix.
        let v_moved = make_values(translated, ident, [1.0; 4]);
        let o_moved = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v_moved,
            &cam1,
            &mut caches,
        );
        assert_ne!(o_moved.offsets[0], o1.offsets[0]);
        let start = o_moved.offsets[0] as usize;
        let tx = f32::from_le_bytes(
            caches.data[start + 12 * 4..start + 13 * 4]
                .try_into()
                .unwrap(),
        );
        assert!((tx - 7.0).abs() < 1e-5);

        // Control 2: different camera_id (e.g. next shadow slice) must allocate a fresh slot even for identity model.
        let v_cam2 = make_values(ident, translated, [1.0; 4]);
        let cam2 = CachedCamera::compute(2, CameraInput::from_values(&v_cam2), &v_cam2);
        let o_cam2 = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v_cam2,
            &cam2,
            &mut caches,
        );
        assert_ne!(o_cam2.offsets[0], o1.offsets[0]);
        let mvp_start = o_cam2.offsets[0] as usize + 64;
        let mvp_tx = f32::from_le_bytes(
            caches.data[mvp_start + 12 * 4..mvp_start + 13 * 4]
                .try_into()
                .unwrap(),
        );
        assert!((mvp_tx - 7.0).abs() < 1e-5);

        // Control 3: non-white color must not alias the cached white identity slot.
        let v_tinted = make_values(ident, ident, [0.5, 0.5, 0.5, 1.0]);
        let o_tinted = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &v_tinted,
            &cam1,
            &mut caches,
        );
        assert_ne!(o_tinted.offsets[0], o1.offsets[0]);

        // Control 4: allow_identity_cache=false (used by GPU-instanced draws that mutate
        // uniform slots in place after push) must allocate distinct slots even for identical inputs.
        let empty_dots = crate::dots::DotsLayout::default();
        let (o_no_id_1, _) = push_program_uniforms_with_hints(
            0,
            &program,
            &plan,
            &layout,
            &empty_dots,
            Some(&block),
            &v1,
            &cam1,
            true,
            false,
            None,
            &mut caches,
        );
        let (o_no_id_2, _) = push_program_uniforms_with_hints(
            0,
            &program,
            &plan,
            &layout,
            &empty_dots,
            Some(&block),
            &v1,
            &cam1,
            true,
            false,
            None,
            &mut caches,
        );
        assert_ne!(o_no_id_1.offsets[0], o1.offsets[0]);
        assert_ne!(o_no_id_2.offsets[0], o_no_id_1.offsets[0]);
    }

    #[test]
    fn mixed_dots_metadata_identity_binding_dedups_and_isolates_props_ranges() {
        let program = Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            uniforms: vec![
                Uniform {
                    name: "unity_ObjectToWorld".into(),
                    offset: 0,
                    scalar: Scalar::Float,
                    rows: 4,
                    columns: 4,
                    count: 1,
                    stride: 0,
                    unread: false,
                },
                Uniform {
                    name: "unity_DOTSInstancingF16_Metadata_BaseColor".into(),
                    offset: 64,
                    scalar: Scalar::Uint,
                    rows: 1,
                    columns: 1,
                    count: 1,
                    stride: 0,
                    unread: false,
                },
                Uniform {
                    name: "unity_DOTSVisibleInstances".into(),
                    offset: 256,
                    scalar: Scalar::Uint,
                    rows: 4,
                    columns: 1,
                    count: 1024,
                    stride: 16,
                    unread: false,
                },
            ],
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 256 + 16384,
            uniform_bindings: vec![
                unbound_shaders::UniformBinding {
                    offset: 0,
                    size: 128,
                },
                unbound_shaders::UniformBinding {
                    offset: 256,
                    size: 16384,
                },
            ],
            textures: Vec::new(),
            texture_dims: Vec::new(),
            main_texture: false,
            keywords: vec!["DOTS_INSTANCING_ON".into()],
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            blocks: vec![
                unbound_shaders::BlockRange {
                    name: "UnityPerDraw".into(),
                    offset: 0,
                    size: 64,
                },
                unbound_shaders::BlockRange {
                    name: "UnityDOTSInstancing_Test".into(),
                    offset: 64,
                    size: 64,
                },
                unbound_shaders::BlockRange {
                    name: "UnityInstancingDOTS_InstanceVisibility".into(),
                    offset: 256,
                    size: 16384,
                },
            ],
            vertex_inputs: true,
            extra_vertex_inputs: false,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let layout = ProgramBindings::of(&program, &plan);
        let dots = crate::dots::DotsLayout::of(&program);
        assert!(layout.bindings[0].has_dots_metadata);
        assert!(!layout.bindings[0].has_per_draw_dots);
        assert!(layout.bindings[1].is_standalone_dots_visibility);
        assert!(layout.all_dots_metadata_cacheable);

        let material = Material::default();
        let lab = ShaderLab::default();
        let block = material_block(&program, &plan, &layout, &material, &lab, true);
        let globals = Vec::new();
        let globals_index = crate::protocol::owned::NameIndex::default();
        let tex_size = |_: PropName| None;
        let cb = |_: PropName| None;
        let ident = [
            1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let meta_key = PropName::intern("<DOTS>_BaseColor");
        let ov_a = vec![(meta_key, PropertyValue::Int(0x1234_5678))];
        let ov_b = vec![(meta_key, PropertyValue::Int(0x00AB_CDEF))];
        let mut caches = UniformCaches::default();
        let v_a = DrawValues {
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
            screen: [1280.0, 720.0],
            time: 0.0,
            linear: true,
            material: &material,
            overrides: &ov_a,
            hidden: None,
            lab: &lab,
            globals: &globals,
            globals_index: &globals_index,
            globals_revision: 1,
            textures_generation: 1,
            main_texture_handle: 0,
            texture_size: &tex_size,
            constant_buffer: &cb,
            instance: None,
            instance_empty: false,
            element: None,
        };
        let cam = CachedCamera::compute(1, CameraInput::from_values(&v_a), &v_a);
        let hint_a = Some(DotsPushHint {
            vis_elements: 4,
            props_range: Some((10, 1)),
        });
        let (o1, pre1) = push_program_uniforms_with_hints(
            0,
            &program,
            &plan,
            &layout,
            &dots,
            Some(&block),
            &v_a,
            &cam,
            false,
            true,
            hint_a,
            &mut caches,
        );
        let (o2, pre2) = push_program_uniforms_with_hints(
            0,
            &program,
            &plan,
            &layout,
            &dots,
            Some(&block),
            &v_a,
            &cam,
            false,
            true,
            hint_a,
            &mut caches,
        );
        assert!(pre1 && pre2);
        // Mixed UnityPerDraw + DOTS metadata binding deduplicates; visibility binding stays per-draw and compact.
        assert_eq!(o1.offsets[0], o2.offsets[0]);
        assert_ne!(o1.offsets[1], o2.offsets[1]);
        assert!(caches.max_tail_pad >= 16384 - 256);
        let m1 = u32::from_le_bytes(
            caches.data[o1.offsets[0] as usize + 64..o1.offsets[0] as usize + 68]
                .try_into()
                .unwrap(),
        );
        assert_eq!(m1, 0x1234_5678);

        // Control: distinct props_range allocates a distinct binding with its own metadata value.
        let v_b = DrawValues {
            overrides: &ov_b,
            ..v_a
        };
        let hint_b = Some(DotsPushHint {
            vis_elements: 4,
            props_range: Some((20, 1)),
        });
        let (o3, pre3) = push_program_uniforms_with_hints(
            0,
            &program,
            &plan,
            &layout,
            &dots,
            Some(&block),
            &v_b,
            &cam,
            false,
            true,
            hint_b,
            &mut caches,
        );
        assert!(pre3);
        assert_ne!(o3.offsets[0], o1.offsets[0]);
        let m3 = u32::from_le_bytes(
            caches.data[o3.offsets[0] as usize + 64..o3.offsets[0] as usize + 68]
                .try_into()
                .unwrap(),
        );
        assert_eq!(m3, 0x00AB_CDEF);
    }

    #[test]
    fn gpu_instancing_layout_rejects_scalar_previous_matrix_and_accepts_instanced_array() {
        let inst_block = unbound_shaders::BlockRange {
            name: "UnityInstancing_PerDraw0".into(),
            offset: 0,
            size: 4096,
        };
        let o2w = Uniform {
            name: "unity_ObjectToWorldArray".into(),
            offset: 0,
            scalar: Scalar::Float,
            rows: 4,
            columns: 4,
            count: 2,
            stride: 64,
            unread: false,
        };
        let prev_array = Uniform {
            name: "unity_PrevObjectToWorldArray".into(),
            offset: 128,
            scalar: Scalar::Float,
            rows: 4,
            columns: 4,
            count: 2,
            stride: 64,
            unread: false,
        };
        let prev_scalar = Uniform {
            name: "unity_MatrixPreviousM".into(),
            offset: 4096,
            scalar: Scalar::Float,
            rows: 4,
            columns: 4,
            count: 1,
            stride: 0,
            unread: false,
        };
        let make = |uniforms: Vec<Uniform>| Compiled {
            vertex: String::new(),
            fragment: String::new(),
            vertex_entry: String::new(),
            fragment_entry: String::new(),
            uniforms,
            instanced_properties: Vec::new(),
            mesh_instance_stride: None,
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 4224,
            uniform_bindings: Vec::new(),
            textures: Vec::new(),
            texture_dims: Vec::new(),
            main_texture: false,
            keywords: vec!["INSTANCING_ON".into()],
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            blocks: vec![inst_block.clone()],
            vertex_inputs: true,
            extra_vertex_inputs: false,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        };

        let instanced = GpuInstancingLayout::of(&make(vec![o2w.clone(), prev_array]));
        assert!(instanced.supported_for(0, 2));
        assert!(!instanced.supported_for(0, 3));

        let scalar_prev = GpuInstancingLayout::of(&make(vec![o2w, prev_scalar]));
        assert!(!scalar_prev.supported_for(0, 2));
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
