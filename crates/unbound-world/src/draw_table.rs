//! Native SoA 3D draw table (`DrawTable`) and direct binary `GfxStream` shadow/3D/Built-in RP
//! batch emitter with direct Rust-to-Rust submission.
//!
//! Mirrors eligible `MeshRenderer` / `SkinnedMeshRenderer` draw descriptors per `RendererTable`
//! slot inside `RenderWorld`, refreshes moving world matrices straight from
//! `TransformHierarchyHeader::local_to_world` with zero managed calls, evaluates `SortingGroup`
//! hierarchies, sorts draw keys under full Unity `SortingCriteria` (`BackToFront`,
//! `QuantizedFrontToBack`, `OptimizeStateChanges`, `SortingLayer`, `RenderQueue`,
//! `RendererPriority`, `CanvasOrder`, `TransparencySortMode`, and Built-in camera order), computes
//! `PerObjectData` (per-object light indices/data, lightmaps, light probes, reflection probes)
//! and Built-in `ForwardBase`/`ForwardAdd` lights natively, coalesces contiguous static-batched
//! submeshes (`DrawIndexRange`) and auto-GPU-instanced runs (`InstancedBatch`), and hands
//! pre-encoded `GfxStream` binary command bytes straight to `unbound-runtime` via a registered
//! direct stream sink (zero managed byte-array round-trip).

use crate::culling::{self, ShadowSplitCullParams};
use crate::hierarchy::{
    self, HIERARCHY_FLAG_HAS_RECT, HIERARCHY_FLAG_HAS_RENDER_LINK, HIERARCHY_FLAG_RELEASED,
    NODE_FLAG_ALIVE, NODE_FLAG_WORLD_DIRTY, TransformHierarchyHeader,
};
use crate::light_indexing::{
    self, LightCandidate, NativeObjectIndexRange, NativePreparedLight, cmp_f32_csharp,
};
use crate::render_world::{
    NativeSortLevel, RENDERER_FLAG_ALIVE, RENDERER_FLAG_BOUNDS_DIRTY, RENDERER_FLAG_LIGHTMAPPED,
    RENDERER_FLAG_MOTION_OBJECT, RenderWorld, RendererTable, SHADOW_CASTING_SHADOWS_ONLY,
};
use std::cell::RefCell;
use std::cmp::Ordering;
use std::ptr;
use std::sync::atomic::{AtomicPtr, Ordering as AtomicOrdering};

pub const MAX_DRAW_TABLES: usize = 12;

pub const DRAW_SLOT_UNCACHED: u8 = 0;
pub const DRAW_SLOT_SKIP: u8 = 1;
pub const DRAW_SLOT_NATIVE: u8 = 2;
pub const DRAW_SLOT_FALLBACK: u8 = 3;

pub const ENTRY_FLAG_HAS_MODEL: u32 = 1 << 0;
pub const ENTRY_FLAG_IS_STATIC_BATCHED: u32 = 1 << 1;
pub const ENTRY_FLAG_ROOTLESS_STATIC: u32 = 1 << 2;
pub const ENTRY_FLAG_AUTO_INSTANCING: u32 = 1 << 3;
pub const ENTRY_FLAG_RECEIVES_SHADOWS: u32 = 1 << 4;
pub const ENTRY_FLAG_IS_LIT: u32 = 1 << 5;
pub const ENTRY_FLAG_HAS_GRAB_PASS: u32 = 1 << 6;

/// `NativeSortKey::sort_flags` bit: draw's shader declares a `GrabPass`.
pub const SORT_KEY_FLAG_GRAB_PASS: u16 = 1 << 0;

// Unity `SortingCriteria` bitflags + Built-in camera sort mode.
pub const SORT_CRITERIA_NONE: u32 = 0;
pub const SORT_CRITERIA_SORTING_LAYER: u32 = 1;
pub const SORT_CRITERIA_RENDER_QUEUE: u32 = 2;
pub const SORT_CRITERIA_BACK_TO_FRONT: u32 = 4;
pub const SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK: u32 = 8;
pub const SORT_CRITERIA_OPTIMIZE_STATE_CHANGES: u32 = 16;
pub const SORT_CRITERIA_CANVAS_ORDER: u32 = 32;
pub const SORT_CRITERIA_RENDERER_PRIORITY: u32 = 64;
pub const SORT_MODE_BUILTIN_CAMERA: u32 = 1 << 16;
pub const SORT_MODE_BUILTIN_NO_DISTANCE_SORT: u32 = 1 << 17;
/// Skips re-sorting `dt.sort_keys` when re-encoding after a mid-replay stream epoch change.
pub const SORT_FLAG_SKIP_SORT: u32 = 1 << 30;

// Pass emission modes.
pub const PASS_MODE_SRP_TAGGED: u8 = 0;
pub const PASS_MODE_BUILTIN_FORWARD: u8 = 1;
pub const PASS_MODE_EXPLICIT: u8 = 2;

// Unity `PerObjectData` bitflags.
pub const PER_OBJECT_LIGHT_PROBE: u32 = 1 << 0;
pub const PER_OBJECT_REFLECTION_PROBES: u32 = 1 << 1;
pub const PER_OBJECT_LIGHT_PROBE_PROXY_VOLUME: u32 = 1 << 2;
pub const PER_OBJECT_LIGHTMAPS: u32 = 1 << 3;
pub const PER_OBJECT_LIGHT_DATA: u32 = 1 << 4;
pub const PER_OBJECT_MOTION_VECTORS: u32 = 1 << 5;
pub const PER_OBJECT_LIGHT_INDICES: u32 = 1 << 6;
pub const PER_OBJECT_REFLECTION_PROBE_DATA: u32 = 1 << 7;
pub const PER_OBJECT_OCCLUSION_PROBE: u32 = 1 << 8;
pub const PER_OBJECT_SHADOW_MASK: u32 = 1 << 10;

// Per-slot lighting flags (`NativeSlotLighting::flags`).
pub const SLOT_LIGHT_HAS_LIGHTMAP: u32 = 1 << 0;
pub const SLOT_LIGHT_BAKED_STATIC_ST: u32 = 1 << 1;
pub const SLOT_LIGHT_DIRECTIONAL: u32 = 1 << 2;
pub const SLOT_LIGHT_HAS_SHADOWMASK: u32 = 1 << 3;
pub const SLOT_LIGHT_ZERO_SH: u32 = 1 << 4;
pub const SLOT_LIGHT_HAS_SH: u32 = 1 << 5;
pub const SLOT_LIGHT_HAS_OCCLUSION: u32 = 1 << 6;
pub const SLOT_LIGHT_HAS_REFLECTION: u32 = 1 << 7;
pub const SLOT_LIGHT_USES_PROBE_BLENDING: u32 = 1 << 8;

// Draw-scoped keyword bit indices (0..=8 matching `NativeDrawStringIds::kw_ids`).
pub const KW_BIT_DYNAMIC_LIGHTMAP_ON: u32 = 1 << 0;
pub const KW_BIT_LIGHTMAP_ON: u32 = 1 << 1;
pub const KW_BIT_DIR_LIGHTMAP_COMBINED: u32 = 1 << 2;
pub const KW_BIT_SHADOWS_SHADOWMASK: u32 = 1 << 3;
pub const KW_BIT_LIGHTMAP_SHADOW_MIXING: u32 = 1 << 4;
pub const KW_BIT_LOD_FADE_CROSSFADE: u32 = 1 << 5;
pub const KW_BIT_UI_CLIP_RECT: u32 = 1 << 6;
pub const KW_BIT_SHADOWS_SCREEN: u32 = 1 << 7;
pub const KW_BIT_VERTEXLIGHT_ON: u32 = 1 << 8;

const GFX_OP_KEYWORD: u8 = 8;
const GFX_OP_DRAW: u8 = 9;
const GFX_OP_INSTANCED_BATCH: u8 = 45;
const GFX_OP_DRAW_INDEX_RANGE: u8 = 46;
/// `op::DRAW` flag bit matching `unbound_render::commands::DRAW_FLAG_REUSE_PROPERTIES`.
const GFX_DRAW_FLAG_REUSE_PROPERTIES: u8 = 32;
const GFX_PROP_VECTOR_KIND: u8 = 1;
const GFX_PROP_TEXTURE_KIND: u8 = 2;
const GFX_PROP_MATRIX_KIND: u8 = 4;
const GFX_PROP_ARRAY_KIND: u8 = 6;
const GFX_FORWARD_PASSES: i32 = -1;
const GFX_TAGGED_PASSES: i32 = -3;
const INSTANCED_BATCH_HAS_LIGHTMAP_ST: u8 = 1;
const MAX_GPU_INSTANCES_PER_BATCH: usize = 64;
const MAX_PER_OBJECT_LIGHTS: usize = 8;
const BUILTIN_SLOT_MASK: u32 = 0x7FFF_FFFF;
const LIGHT_TYPE_DIRECTIONAL: i32 = 1;
const RENDER_MODE_FORCE_PIXEL: i32 = 1;
const RENDER_MODE_FORCE_VERTEX: i32 = 2;
const FADE_GAP_LIMIT: f32 = 1000.0;
const FADE_GAP_EPSILON: f32 = 0.001;

const IDENTITY_MATRIX: [f32; 16] = [
    1.0, 0.0, 0.0, 0.0, // col 0
    0.0, 1.0, 0.0, 0.0, // col 1
    0.0, 0.0, 1.0, 0.0, // col 2
    0.0, 0.0, 0.0, 1.0, // col 3
];

const DEFAULT_TEX_ST: [f32; 4] = [1.0, 1.0, 0.0, 0.0];
const ZERO_VEC4: [f32; 4] = [0.0, 0.0, 0.0, 0.0];
const ZERO_SH_C: [f32; 4] = [0.0, 0.0, 0.0, 1.0];

// ---------------------------------------------------------------------------
// Direct Rust-to-Rust stream submission sink (decoupled from `unbound-runtime`)
// ---------------------------------------------------------------------------

/// Direct Rust-to-Rust `GfxStream` command submission callback registered by `unbound-runtime`.
///
/// Receives pre-encoded `GfxStream` draw commands referencing only persistent `SESSION_STRINGS`
/// IDs (zero `DEFINE_STRING`, `RenderPipeline`, `Plugin`, or `EndFrame` opcodes).
/// Returns `1` if accepted, `0` otherwise.
pub type DirectStreamSink = extern "C" fn(bytes: *const u8, len: usize) -> u32;

static DIRECT_STREAM_SINK: AtomicPtr<()> = AtomicPtr::new(ptr::null_mut());

/// Registers (or clears when `None`) the direct Rust-to-Rust `GfxStream` submission sink.
pub fn set_direct_stream_sink(sink: Option<DirectStreamSink>) {
    let ptr = match sink {
        Some(f) => f as *mut (),
        None => ptr::null_mut(),
    };
    DIRECT_STREAM_SINK.store(ptr, AtomicOrdering::Release);
}

/// Returns `true` when a direct Rust-to-Rust `GfxStream` submission sink is registered.
#[inline]
pub fn has_direct_stream_sink() -> bool {
    !DIRECT_STREAM_SINK.load(AtomicOrdering::Acquire).is_null()
}

/// Submits pre-encoded `GfxStream` bytes directly to the registered runtime sink.
#[inline]
pub(crate) fn try_submit_direct_stream(bytes: &[u8]) -> bool {
    if bytes.is_empty() {
        return true;
    }
    let raw = DIRECT_STREAM_SINK.load(AtomicOrdering::Acquire);
    if raw.is_null() {
        return false;
    }
    // SAFETY: `raw` was stored by `set_direct_stream_sink` from a valid `DirectStreamSink`.
    let sink: DirectStreamSink = unsafe { std::mem::transmute(raw) };
    sink(bytes.as_ptr(), bytes.len()) != 0
}

// ---------------------------------------------------------------------------
// FFI structs (`#[repr(C)]`, 8-byte aligned, zero implicit padding)
// ---------------------------------------------------------------------------

/// Interned persistent `GfxStream` string IDs for all properties & keywords emitted by `DrawTable`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeDrawStringIds {
    pub rendering_layer: u32,
    pub light_data: u32,
    pub light_indices: u32,
    pub lightmap: u32,
    pub lightmap_ind: u32,
    pub shadow_mask: u32,
    pub lightmap_st: u32,
    pub lightmap_hdr: u32,
    pub sh: [u32; 7],
    pub probes_occlusion: u32,
    pub spec_cube0: u32,
    pub spec_cube1: u32,
    pub spec_hdr0: u32,
    pub spec_hdr1: u32,
    pub spec_min0: u32,
    pub spec_min1: u32,
    pub spec_max0: u32,
    pub spec_max1: u32,
    pub spec_pos0: u32,
    pub spec_pos1: u32,
    /// Keyword string IDs indexed by `KW_BIT_*` bit position (`0..=8`).
    pub kw_ids: [u32; 9],
    // Built-in ForwardAdd & VertexLight property & keyword IDs.
    pub world_space_light_pos0: u32,
    pub light_color0: u32,
    pub world_to_light: u32,
    pub light_texture0: u32,
    pub light_texture_b0: u32,
    pub occlusion_mask_selector: u32,
    pub four_light_pos_x0: u32,
    pub four_light_pos_y0: u32,
    pub four_light_pos_z0: u32,
    pub four_light_atten0: u32,
    pub unity_light_color: u32,
    /// Built-in ForwardAdd light keywords: `[POINT, SPOT, DIRECTIONAL, POINT_COOKIE, DIRECTIONAL_COOKIE]`.
    pub kw_add_light: [u32; 5],
}

/// Per-slot baked lightmap / light probe / reflection probe lighting sidecar stored in `DrawTable`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeSlotLighting {
    pub lightmap_color: u64,
    pub lightmap_dir: u64,
    pub shadow_mask: u64,
    pub spec_cube0: u64,
    pub spec_cube1: u64,
    pub flags: u32,
    pub lightmap_index: i32,
    pub keyword_bits: u32,
    /// Optional 1-based index into `RenderWorld::wind_profiles` (`0` = no SpeedTree wind).
    pub wind_profile_id: u32,
    pub lightmap_st: [f32; 4],
    pub lightmap_hdr: [f32; 4],
    pub sh: [[f32; 4]; 7],
    pub probes_occlusion: [f32; 4],
    pub spec_hdr0: [f32; 4],
    pub spec_min0: [f32; 4],
    pub spec_max0: [f32; 4],
    pub spec_pos0: [f32; 4],
    pub spec_hdr1: [f32; 4],
    pub spec_min1: [f32; 4],
    pub spec_max1: [f32; 4],
    pub spec_pos1: [f32; 4],
}

impl NativeSlotLighting {
    #[inline]
    fn same_vec4(a: &[f32; 4], b: &[f32; 4]) -> bool {
        a[0].to_bits() == b[0].to_bits()
            && a[1].to_bits() == b[1].to_bits()
            && a[2].to_bits() == b[2].to_bits()
            && a[3].to_bits() == b[3].to_bits()
    }

    #[inline]
    fn same_reflection(&self, other: &Self) -> bool {
        let ha = (self.flags & SLOT_LIGHT_HAS_REFLECTION) != 0;
        let hb = (other.flags & SLOT_LIGHT_HAS_REFLECTION) != 0;
        if !ha && !hb {
            return true;
        }
        if ha != hb {
            return false;
        }
        self.spec_cube0 == other.spec_cube0
            && self.spec_cube1 == other.spec_cube1
            && Self::same_vec4(&self.spec_hdr0, &other.spec_hdr0)
            && Self::same_vec4(&self.spec_min0, &other.spec_min0)
            && Self::same_vec4(&self.spec_max0, &other.spec_max0)
            && Self::same_vec4(&self.spec_pos0, &other.spec_pos0)
            && Self::same_vec4(&self.spec_hdr1, &other.spec_hdr1)
            && Self::same_vec4(&self.spec_min1, &other.spec_min1)
            && Self::same_vec4(&self.spec_max1, &other.spec_max1)
            && Self::same_vec4(&self.spec_pos1, &other.spec_pos1)
    }

    #[inline]
    fn same_sh_and_occlusion(&self, other: &Self) -> bool {
        let sa = (self.flags & (SLOT_LIGHT_HAS_SH | SLOT_LIGHT_ZERO_SH)) != 0;
        let sb = (other.flags & (SLOT_LIGHT_HAS_SH | SLOT_LIGHT_ZERO_SH)) != 0;
        if sa != sb {
            return false;
        }
        if sa {
            let za = (self.flags & SLOT_LIGHT_ZERO_SH) != 0;
            let zb = (other.flags & SLOT_LIGHT_ZERO_SH) != 0;
            if za != zb {
                return false;
            }
            if !za {
                for k in 0..7 {
                    if !Self::same_vec4(&self.sh[k], &other.sh[k]) {
                        return false;
                    }
                }
            }
        }
        let oa = (self.flags & SLOT_LIGHT_HAS_OCCLUSION) != 0;
        let ob = (other.flags & SLOT_LIGHT_HAS_OCCLUSION) != 0;
        if oa != ob {
            return false;
        }
        if oa && !Self::same_vec4(&self.probes_occlusion, &other.probes_occlusion) {
            return false;
        }
        true
    }
}

/// One `(GfxStream string ID, float4)` wind shader property inside [`NativeWindProfileStore`].
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct NativeWindProp {
    pub str_id: u32,
    pub value: [f32; 4],
}

/// Slice range inside [`NativeWindProfileStore::props`] for one wind profile ID.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct NativeWindProfileRange {
    pub offset: u32,
    pub len: u32,
}

/// Per-frame table of shared SpeedTree wind uniform sets synced once per frame from managed
/// `SpeedTreeWindSystem` so eligible wind trees stay on the zero-C#-replay native `DrawTable` path.
#[derive(Default)]
pub struct NativeWindProfileStore {
    pub ranges: Vec<NativeWindProfileRange>,
    pub props: Vec<NativeWindProp>,
}

impl NativeWindProfileStore {
    pub fn clear(&mut self) {
        self.ranges.clear();
        self.props.clear();
    }

    pub fn set(&mut self, ranges: &[NativeWindProfileRange], props: &[NativeWindProp]) {
        self.ranges.clear();
        self.ranges.extend_from_slice(ranges);
        self.props.clear();
        self.props.extend_from_slice(props);
    }

    #[inline]
    pub fn props_for(&self, profile_id: u32) -> &[NativeWindProp] {
        if profile_id == 0 {
            return &[];
        }
        let Some(range) = self.ranges.get(profile_id as usize) else {
            return &[];
        };
        let start = range.offset as usize;
        let end = start.saturating_add(range.len as usize);
        if end <= self.props.len() {
            &self.props[start..end]
        } else {
            &[]
        }
    }
}

/// Built-in forward additional light descriptor synced once per camera.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeBuiltinLight {
    pub tex0: u64,
    pub tex_b0: u64,
    pub prepared: NativePreparedLight,
    pub world_to_light: [f32; 16],
    pub color: [f32; 4],
    pub occlusion_selector: [f32; 4],
    pub forward: [f32; 3],
    pub range: f32,
    pub render_mode: i32,
    pub kw_kind: u8,
    pub is_main: u8,
    pub _pad0: [u8; 2],
}

/// Per-camera SRP per-object light store reused across passes with zero allocations.
#[derive(Default)]
pub struct PerObjectLightStore {
    pub enabled: bool,
    pub lightmaps_enabled: bool,
    pub has_subtractive_light: bool,
    pub main_light_in_lightmap: bool,
    pub main_light_culling_mask: i32,
    pub lights: Vec<NativePreparedLight>,
    pub culling_indices: Vec<i32>,
    pub culling_in_lightmap: Vec<u8>,
    pub slot_ranges: Vec<NativeObjectIndexRange>,
    candidates: Vec<LightCandidate>,
}

/// Resolved per-object light payload for a single renderer.
#[derive(Clone, Copy, Debug, Default, PartialEq)]
struct ResolvedObjectLights {
    offset: f32,
    count: f32,
    main_lit: f32,
    indices: [f32; MAX_PER_OBJECT_LIGHTS],
}

impl ResolvedObjectLights {
    #[inline]
    fn same_bits(&self, other: &Self) -> bool {
        self.offset.to_bits() == other.offset.to_bits()
            && self.count.to_bits() == other.count.to_bits()
            && self.main_lit.to_bits() == other.main_lit.to_bits()
            && self
                .indices
                .iter()
                .zip(other.indices.iter())
                .all(|(a, b)| a.to_bits() == b.to_bits())
    }
}

impl PerObjectLightStore {
    pub fn clear(&mut self) {
        self.enabled = false;
        self.lightmaps_enabled = false;
        self.has_subtractive_light = false;
        self.main_light_in_lightmap = false;
        self.main_light_culling_mask = 0;
        self.lights.clear();
        self.culling_indices.clear();
        self.culling_in_lightmap.clear();
        self.slot_ranges.clear();
        self.candidates.clear();
    }

    #[allow(clippy::too_many_arguments)]
    pub fn set(
        &mut self,
        enabled: bool,
        lightmaps_enabled: bool,
        has_subtractive_light: bool,
        main_light_culling_mask: i32,
        main_light_in_lightmap: bool,
        lights: &[NativePreparedLight],
        culling_indices: &[i32],
        culling_in_lightmap: &[u8],
        slot_ranges: &[NativeObjectIndexRange],
    ) {
        self.enabled = enabled;
        self.lightmaps_enabled = lightmaps_enabled;
        self.has_subtractive_light = has_subtractive_light;
        self.main_light_culling_mask = main_light_culling_mask;
        self.main_light_in_lightmap = main_light_in_lightmap;
        self.lights.clear();
        self.lights.extend_from_slice(lights);
        self.culling_indices.clear();
        self.culling_indices.extend_from_slice(culling_indices);
        self.culling_in_lightmap.clear();
        self.culling_in_lightmap
            .extend_from_slice(culling_in_lightmap);
        self.slot_ranges.clear();
        self.slot_ranges.extend_from_slice(slot_ranges);
    }

    #[inline]
    fn resolve_for_slot(
        &mut self,
        renderers: &RendererTable,
        slot: usize,
        lightmaps_flag: bool,
    ) -> ResolvedObjectLights {
        let mut out = ResolvedObjectLights::default();
        if slot >= renderers.flags.len() {
            return out;
        }
        let layer = renderers.layers[slot] as i32;
        let layer_bit = 1i32 << (layer & 31);
        let lightmapped =
            lightmaps_flag && (renderers.flags[slot] & RENDERER_FLAG_LIGHTMAPPED) != 0;
        let main_lit = if self.main_light_culling_mask != 0
            && (self.main_light_culling_mask & layer_bit) != 0
            && !(lightmapped && self.main_light_in_lightmap)
        {
            1.0
        } else {
            0.0
        };
        out.main_lit = main_lit;

        // Fast path: precomputed per-slot culling index slice (matches `CullingResults` offsets).
        if slot < self.slot_ranges.len() {
            let rg = self.slot_ranges[slot];
            let offset = rg.offset as usize;
            let count = rg.count as usize;
            out.offset = rg.offset as f32;
            if count == 0 || offset >= self.culling_indices.len() {
                out.count = 0.0;
                return out;
            }
            let avail = (self.culling_indices.len() - offset).min(count);
            if lightmapped
                && self.has_subtractive_light
                && offset + avail <= self.culling_in_lightmap.len()
            {
                let mut kept = 0usize;
                for k in 0..avail {
                    if self.culling_in_lightmap[offset + k] != 0 {
                        continue;
                    }
                    if kept < MAX_PER_OBJECT_LIGHTS {
                        out.indices[kept] = self.culling_indices[offset + k] as f32;
                    }
                    kept += 1;
                }
                out.count = kept as f32;
            } else {
                let copy = avail.min(MAX_PER_OBJECT_LIGHTS);
                for k in 0..copy {
                    out.indices[k] = self.culling_indices[offset + k] as f32;
                }
                out.count = avail as f32;
            }
            return out;
        }

        // Direct native evaluation using `light_indexing` (zero allocations).
        if self.lights.is_empty() {
            return out;
        }
        let c = [
            renderers.world_cx[slot],
            renderers.world_cy[slot],
            renderers.world_cz[slot],
        ];
        let e = [
            renderers.world_ex[slot],
            renderers.world_ey[slot],
            renderers.world_ez[slot],
        ];
        self.candidates.clear();
        for (l_idx, light) in self.lights.iter().enumerate() {
            if (light.culling_mask & layer_bit) == 0 {
                continue;
            }
            if lightmapped && light.in_lightmap != 0 {
                continue;
            }
            if !light_indexing::reaches_prepared(light, c, e) {
                continue;
            }
            let imp = light_indexing::importance_prepared(light, c);
            self.candidates.push(LightCandidate {
                mapped_index: light.mapped_index,
                in_lightmap: if light.in_lightmap != 0 { 1 } else { 0 },
                importance: imp,
                order: l_idx as u32,
            });
        }
        light_indexing::sort_candidates(&mut self.candidates);
        let total = self.candidates.len();
        let copy = total.min(MAX_PER_OBJECT_LIGHTS);
        for k in 0..copy {
            out.indices[k] = self.candidates[k].mapped_index as f32;
        }
        out.count = total as f32;
        out
    }
}

/// Built-in forward camera light store reused across passes with zero allocations.
#[derive(Default)]
pub struct BuiltinLightStore {
    pub pixel_light_count: i32,
    pub screen_shadows: bool,
    pub ambient_sh: [[f32; 4]; 7],
    pub lights: Vec<NativeBuiltinLight>,
    candidates: Vec<LightCandidate>,
    pixel_indices: Vec<usize>,
    vertex_indices: Vec<usize>,
    spherical_indices: Vec<(usize, f32)>,
}

impl BuiltinLightStore {
    pub fn clear(&mut self) {
        self.pixel_light_count = 4;
        self.screen_shadows = false;
        self.ambient_sh = [[0.0; 4]; 7];
        self.lights.clear();
        self.candidates.clear();
        self.pixel_indices.clear();
        self.vertex_indices.clear();
        self.spherical_indices.clear();
    }

    pub fn set(
        &mut self,
        pixel_light_count: i32,
        screen_shadows: bool,
        ambient_sh: [[f32; 4]; 7],
        lights: &[NativeBuiltinLight],
    ) {
        self.pixel_light_count = pixel_light_count.max(0);
        self.screen_shadows = screen_shadows;
        self.ambient_sh = ambient_sh;
        self.lights.clear();
        self.lights.extend_from_slice(lights);
    }

    #[inline]
    fn fade(&self, k: usize) -> Option<f32> {
        if k == 0 || k + 1 >= self.candidates.len() {
            return None;
        }
        let prev = self.candidates[k - 1].importance;
        let next = self.candidates[k + 1].importance;
        let gap = prev - next;
        if !(gap < FADE_GAP_LIMIT) {
            return None;
        }
        let f = (self.candidates[k].importance - next) / (gap + FADE_GAP_EPSILON);
        if !f.is_finite() {
            return None;
        }
        Some(f.clamp(0.0, 1.0))
    }

    /// Classifies Built-in forward additional lights into pixel, vertex (<= 4), and SH buckets
    /// matching `ForwardLights.Classify` bit-for-bit. Returns `(pixel_fade, vertex_fade)`.
    fn classify_for_slot(&mut self, renderers: &RendererTable, slot: usize) -> (f32, f32) {
        self.pixel_indices.clear();
        self.vertex_indices.clear();
        self.spherical_indices.clear();
        if self.lights.is_empty() || slot >= renderers.flags.len() {
            return (1.0, 1.0);
        }
        let layer_bit = 1i32 << (renderers.layers[slot] & 31);
        let c = [
            renderers.world_cx[slot],
            renderers.world_cy[slot],
            renderers.world_cz[slot],
        ];
        let e = [
            renderers.world_ex[slot],
            renderers.world_ey[slot],
            renderers.world_ez[slot],
        ];
        self.candidates.clear();
        for (idx, bl) in self.lights.iter().enumerate() {
            if (bl.prepared.culling_mask & layer_bit) == 0 {
                continue;
            }
            if !light_indexing::reaches_prepared(&bl.prepared, c, e) {
                continue;
            }
            let imp = light_indexing::importance_prepared(&bl.prepared, c);
            self.candidates.push(LightCandidate {
                mapped_index: idx as i32,
                in_lightmap: 0,
                importance: imp,
                order: idx as u32,
            });
        }
        light_indexing::sort_candidates(&mut self.candidates);
        let limit = self.pixel_light_count as usize;
        let mut filling: Option<usize> = None;
        for k in 0..self.candidates.len() {
            let l_idx = self.candidates[k].mapped_index as usize;
            let bl = &self.lights[l_idx];
            if bl.is_main != 0 {
                continue;
            }
            if bl.render_mode == RENDER_MODE_FORCE_PIXEL
                || (bl.render_mode != RENDER_MODE_FORCE_VERTEX && self.pixel_indices.len() < limit)
            {
                self.pixel_indices.push(l_idx);
                if bl.render_mode != RENDER_MODE_FORCE_PIXEL && self.pixel_indices.len() == limit {
                    filling = Some(k);
                }
            } else if bl.prepared.light_type != LIGHT_TYPE_DIRECTIONAL
                && self.vertex_indices.len() < 4
            {
                self.vertex_indices.push(l_idx);
            } else {
                self.spherical_indices.push((l_idx, 1.0));
            }
        }
        let mut last_vertex = (self.vertex_indices.len() + self.pixel_indices.len()) as isize - 1;
        let mut pixel_fade = 1.0f32;
        if let Some(fill_k) = filling
            && fill_k > 0
            && let Some(fade) = self.fade(fill_k)
        {
            pixel_fade = fade;
            let l_idx = self.candidates[fill_k].mapped_index as usize;
            if self.lights[l_idx].prepared.light_type == LIGHT_TYPE_DIRECTIONAL {
                self.spherical_indices.push((l_idx, 1.0 - fade));
            } else {
                if self.vertex_indices.len() >= 4 {
                    self.vertex_indices.remove(3);
                    last_vertex -= 1;
                }
                self.vertex_indices.insert(0, l_idx);
            }
        }
        let mut vertex_fade = 1.0f32;
        if last_vertex > 2
            && let Some(vf) = self.fade(last_vertex as usize)
        {
            vertex_fade = vf;
        }
        (pixel_fade, vertex_fade)
    }
}

/// Per-renderer-slot cached draw descriptor metadata parallel to `RendererTable`.
#[derive(Clone, Copy)]
pub struct DrawSlotMeta {
    pub stamp: u32,
    pub kind: u8,
    pub entry_count: u16,
    pub first_entry: u32,
    pub lighting_index: i32,
    pub model_header: *mut TransformHierarchyHeader,
    pub model_slot: u32,
    pub model_version: i32,
}

impl Default for DrawSlotMeta {
    fn default() -> Self {
        Self {
            stamp: 0,
            kind: DRAW_SLOT_UNCACHED,
            entry_count: 0,
            first_entry: 0,
            lighting_index: -1,
            model_header: ptr::null_mut(),
            model_slot: 0,
            model_version: 0,
        }
    }
}

/// One resolved submesh draw descriptor stored in `DrawTable::entries`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeDrawEntry {
    pub mesh_handle: u64,
    pub material_handle: u64,
    pub variant_key: u64,
    pub high_key: u64,
    pub state_mat: u64,
    pub triangles: i64,
    pub vertices: i64,
    pub queue_key: u32,
    pub shader_id_key: u32,
    pub submesh_or_index_start: u32,
    pub submesh: i32,
    pub sb_index_start: u32,
    pub sb_index_count: u32,
    pub static_batch_root_id: i32,
    pub rendering_layer_mask: u32,
    pub queue: i32,
    pub pass_count: i32,
    pub flags: u32,
    pub material_slot: u32,
    pub renderer_slot: u32,
    pub explicit_pass: i32,
    pub forward_add_pass: i32,
    pub sorting_layer: i32,
    pub sorting_order: i32,
    pub renderer_priority: i32,
    pub model: [f32; 16],
}

/// Unified sort key supporting all Unity `SortingCriteria` (`CommonOpaque`, `CommonTransparent`,
/// `BackToFront`, `QuantizedFrontToBack`, `OptimizeStateChanges`, `SortingLayer`, `RenderQueue`,
/// `RendererPriority`, `CanvasOrder`), `SortingGroup` hierarchies, and Built-in camera ordering.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeSortKey {
    pub high_key: u64,
    pub queue_dist: u64,
    pub variant_key: u64,
    pub state_mat: u64,
    pub mesh: u64,
    pub sequence: i64,
    pub shader_id: u32,
    pub submesh_or_index_start: u32,
    /// `>= 0`: index into `DrawTable::entries`; `< 0`: `~fallback_item_index`.
    pub index: i32,
    pub renderer_priority: i32,
    pub distance: f32,
    pub group_level_start: u32,
    pub queue: i32,
    pub sorting_layer: i32,
    pub sorting_order: i32,
    pub group_level_count: u16,
    pub sort_flags: u16,
}

impl NativeSortKey {
    /// Fast opaque state-optimized key comparison (used when `!back_to_front && optimize_state
    /// && !use_priority && !any_groups`).
    #[inline(always)]
    fn cmp_opaque_state(&self, other: &Self) -> Ordering {
        self.high_key
            .cmp(&other.high_key)
            .then_with(|| self.queue_dist.cmp(&other.queue_dist))
            .then_with(|| self.shader_id.cmp(&other.shader_id))
            .then_with(|| self.variant_key.cmp(&other.variant_key))
            .then_with(|| self.state_mat.cmp(&other.state_mat))
            .then_with(|| self.mesh.cmp(&other.mesh))
            .then_with(|| {
                self.submesh_or_index_start
                    .cmp(&other.submesh_or_index_start)
            })
            .then_with(|| self.sequence.cmp(&other.sequence))
    }
}

/// Parameters controlling native non-shadow visible 3D/Built-in draw collection, sorting, batching,
/// and direct binary `GfxStream` emission.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeVisibleEmitParams {
    pub sequence_start: i64,
    pub stamp: u32,
    pub layer_mask: u32,
    pub rendering_layer_mask: u32,
    pub range_low: i32,
    pub range_high: i32,
    pub sorting_criteria: u32,
    pub per_object_data: u32,
    pub global_keyword_bits: u32,
    pub default_rendering_layer_mask: u32,
    pub rendering_layer_str_id: u32,
    pub cam_pos: [f32; 3],
    pub cam_axis: [f32; 3],
    pub sorting_layer_min: i16,
    pub sorting_layer_max: i16,
    pub all_sorting_layers: u8,
    pub exclude_motion_object: u8,
    pub use_queue: u8,
    pub use_front_to_back: u8,
    pub optimize_state: u8,
    pub allow_auto_instancing: u8,
    pub srp_batcher_set_pass: u8,
    pub can_direct_emit: u8,
    /// `0` = Perspective (`sqrMagnitude`), `1` = Orthographic or CustomAxis (`dot(p - pos, axis)`).
    pub distance_axis_mode: u8,
    pub transform_measured: u8,
    pub bounds_measured: u8,
    pub pass_mode: u8,
    pub direct_submit: u8,
    /// When non-zero, masks incoming `visible_slots` with `0x7FFF_FFFF` (for `cull_camera_builtin`).
    pub strip_slot_bits: u8,
    pub _pad0: [u8; 6],
}

/// Parameters controlling native shadow/mixed key collection, sorting, batching, and binary emission.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeShadowEmitParams {
    pub sequence_start: i64,
    pub stamp: u32,
    pub range_low: i32,
    pub range_high: i32,
    pub sorting_criteria: u32,
    pub per_object_data: u32,
    pub global_keyword_bits: u32,
    pub default_rendering_layer_mask: u32,
    /// Interned `GfxStream` string ID for `"unity_RenderingLayer"` (0 if not interned yet).
    pub rendering_layer_str_id: u32,
    pub use_queue: u8,
    pub optimize_state: u8,
    pub allow_auto_instancing: u8,
    pub srp_batcher_set_pass: u8,
    pub can_direct_emit: u8,
    pub pass_mode: u8,
    pub direct_submit: u8,
    pub all_sorting_layers: u8,
    pub sorting_layer_min: i16,
    pub sorting_layer_max: i16,
    pub is_shadows: u8,
    pub _pad0: [u8; 3],
}

/// One output segment of a sorted draw list: either a contiguous slice of pre-encoded `GfxStream`
/// bytes for native draws (`fallback_index < 0`) with exact `RenderStats` summary, or a single
/// managed fallback draw item index (`fallback_index >= 0`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeEmitSegment {
    pub byte_offset: u32,
    pub byte_len: u32,
    pub fallback_index: i32,
    pub draw_commands: u32,
    pub draws: i64,
    pub internal_set_passes: i64,
    pub triangles: i64,
    pub vertices: i64,
    pub first_material: u64,
    pub first_pass_count: i32,
    pub last_pass_count: i32,
    pub first_srp_key: u64,
    pub last_material: u64,
    pub last_srp_key: u64,
}

/// Result returned to managed callers from native cull/collect/sort/emit calls.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeShadowEmitResult {
    pub next_sequence: i64,
    pub stream_bytes_ptr: *const u8,
    pub segments_ptr: *const NativeEmitSegment,
    pub used_materials_ptr: *const u64,
    pub used_meshes_ptr: *const u64,
    pub used_mat_slots_ptr: *const u32,
    pub vis_ptr: *const u32,
    pub newly_visible_ptr: *const u32,
    pub uncached_ptr: *const u32,
    pub fallback_ptr: *const u32,
    pub vis_count: u32,
    pub newly_visible_count: u32,
    pub uncached_count: u32,
    pub fallback_count: u32,
    pub native_key_count: u32,
    pub emitted_direct: u32,
    pub submitted_direct: u32,
    pub needs_rlm_string_id: u32,
    pub stream_bytes_len: u32,
    pub segment_count: u32,
    pub used_materials_count: u32,
    pub used_meshes_count: u32,
    pub used_mat_slots_count: u32,
    pub _pad0: u32,
}

impl Default for NativeShadowEmitResult {
    fn default() -> Self {
        Self {
            next_sequence: 0,
            stream_bytes_ptr: ptr::null(),
            segments_ptr: ptr::null(),
            used_materials_ptr: ptr::null(),
            used_meshes_ptr: ptr::null(),
            used_mat_slots_ptr: ptr::null(),
            vis_ptr: ptr::null(),
            newly_visible_ptr: ptr::null(),
            uncached_ptr: ptr::null(),
            fallback_ptr: ptr::null(),
            vis_count: 0,
            newly_visible_count: 0,
            uncached_count: 0,
            fallback_count: 0,
            native_key_count: 0,
            emitted_direct: 0,
            submitted_direct: 0,
            needs_rlm_string_id: 0,
            stream_bytes_len: 0,
            segment_count: 0,
            used_materials_count: 0,
            used_meshes_count: 0,
            used_mat_slots_count: 0,
            _pad0: 0,
        }
    }
}

// ---------------------------------------------------------------------------
// Unified Rust sorter (replaces duplicated C# IntroSort / Key structs)
// ---------------------------------------------------------------------------

/// Transparent order matching `FrameBuilder.CompareTransparent`:
/// `SortingGroup` hierarchy outermost-first -> `SortingLayer` -> `SortingOrder` ->
/// (`Queue` when neither side is grouped at this level) -> `Distance` descending ->
/// (`Group.Id` when both sides are grouped) / `Sequence` ascending.
#[inline]
pub(crate) fn compare_transparent(
    a: &NativeSortKey,
    b: &NativeSortKey,
    group_levels: &[NativeSortLevel],
) -> Ordering {
    let depth_a = a.group_level_count as usize;
    let depth_b = b.group_level_count as usize;
    let base_a = a.group_level_start as usize;
    let base_b = b.group_level_start as usize;
    let mut level = 0usize;
    loop {
        let group_a = level < depth_a && base_a + level < group_levels.len();
        let group_b = level < depth_b && base_b + level < group_levels.len();
        if group_a && group_b {
            let la = &group_levels[base_a + level];
            let lb = &group_levels[base_b + level];
            if la.id == lb.id {
                level += 1;
                continue;
            }
            let c = la.sorting_layer.cmp(&lb.sorting_layer);
            if c != Ordering::Equal {
                return c;
            }
            let c = la.sorting_order.cmp(&lb.sorting_order);
            if c != Ordering::Equal {
                return c;
            }
            let c = cmp_f32_csharp(lb.distance, la.distance);
            if c != Ordering::Equal {
                return c;
            }
            return la.id.cmp(&lb.id);
        }
        let layer_a = if group_a {
            group_levels[base_a + level].sorting_layer
        } else {
            a.sorting_layer
        };
        let layer_b = if group_b {
            group_levels[base_b + level].sorting_layer
        } else {
            b.sorting_layer
        };
        let c = layer_a.cmp(&layer_b);
        if c != Ordering::Equal {
            return c;
        }
        let order_a = if group_a {
            group_levels[base_a + level].sorting_order
        } else {
            a.sorting_order
        };
        let order_b = if group_b {
            group_levels[base_b + level].sorting_order
        } else {
            b.sorting_order
        };
        let c = order_a.cmp(&order_b);
        if c != Ordering::Equal {
            return c;
        }
        if !group_a && !group_b {
            let c = a.queue.cmp(&b.queue);
            if c != Ordering::Equal {
                return c;
            }
        }
        let dist_a = if group_a {
            group_levels[base_a + level].distance
        } else {
            a.distance
        };
        let dist_b = if group_b {
            group_levels[base_b + level].distance
        } else {
            b.distance
        };
        let c = cmp_f32_csharp(dist_b, dist_a);
        if c != Ordering::Equal {
            return c;
        }
        return a.sequence.cmp(&b.sequence);
    }
}

/// Full Unity `SortingCriteria` comparator matching `FrameBuilder.CompareForList` bit-for-bit.
#[inline]
pub(crate) fn compare_for_list(
    a: &NativeSortKey,
    b: &NativeSortKey,
    criteria: u32,
    group_levels: &[NativeSortLevel],
) -> Ordering {
    let layer = (criteria & SORT_CRITERIA_SORTING_LAYER) != 0;
    let queue = (criteria & SORT_CRITERIA_RENDER_QUEUE) != 0;
    let back_to_front = (criteria & SORT_CRITERIA_BACK_TO_FRONT) != 0;
    let priority = (criteria & SORT_CRITERIA_RENDERER_PRIORITY) != 0;
    if back_to_front && layer && queue && !priority {
        return compare_transparent(a, b, group_levels);
    }
    if layer {
        let c = a.sorting_layer.cmp(&b.sorting_layer);
        if c != Ordering::Equal {
            return c;
        }
        let c = a.sorting_order.cmp(&b.sorting_order);
        if c != Ordering::Equal {
            return c;
        }
    }
    if priority {
        let c = a.renderer_priority.cmp(&b.renderer_priority);
        if c != Ordering::Equal {
            return c;
        }
    }
    if queue {
        let c = a.queue.cmp(&b.queue);
        if c != Ordering::Equal {
            return c;
        }
    }
    if back_to_front {
        let c = cmp_f32_csharp(b.distance, a.distance);
        if c != Ordering::Equal {
            return c;
        }
    } else if (criteria & SORT_CRITERIA_OPTIMIZE_STATE_CHANGES) != 0 {
        if (criteria & SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK) != 0 {
            let c = (a.queue_dist as u32).cmp(&(b.queue_dist as u32));
            if c != Ordering::Equal {
                return c;
            }
        }
        let c = a
            .shader_id
            .cmp(&b.shader_id)
            .then_with(|| a.variant_key.cmp(&b.variant_key))
            .then_with(|| a.state_mat.cmp(&b.state_mat))
            .then_with(|| a.mesh.cmp(&b.mesh))
            .then_with(|| a.submesh_or_index_start.cmp(&b.submesh_or_index_start));
        if c != Ordering::Equal {
            return c;
        }
    } else if (criteria & SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK) != 0 {
        let c = cmp_f32_csharp(a.distance, b.distance);
        if c != Ordering::Equal {
            return c;
        }
    }
    a.sequence.cmp(&b.sequence)
}

/// Built-in opaque comparator matching Unity's `Camera.opaqueSortMode` (`FrontToBack` uses
/// quantized distance buckets followed by shader/material/mesh state; `NoDistanceSort` skips
/// distance sorting). Within the same render queue, draws whose shader declares a `GrabPass`
/// render after non-grab draws of that queue so `_GrabTexture` captures all opaque geometry
/// at that queue (measured on Unity 6000.0.71f1 Metal under both `FrontToBack` and
/// `NoDistanceSort`).
#[inline]
fn compare_builtin_camera_opaque(a: &NativeSortKey, b: &NativeSortKey, no_dist: bool) -> Ordering {
    let c = a.queue.cmp(&b.queue);
    if c != Ordering::Equal {
        return c;
    }
    let a_grab = (a.sort_flags & SORT_KEY_FLAG_GRAB_PASS) != 0;
    let b_grab = (b.sort_flags & SORT_KEY_FLAG_GRAB_PASS) != 0;
    if a_grab != b_grab {
        return if a_grab {
            Ordering::Greater
        } else {
            Ordering::Less
        };
    }
    if !no_dist {
        let c = quantize_opaque_distance(a.distance).cmp(&quantize_opaque_distance(b.distance));
        if c != Ordering::Equal {
            return c;
        }
    }
    let c = a
        .shader_id
        .cmp(&b.shader_id)
        .then_with(|| (a.state_mat as u32).cmp(&(b.state_mat as u32)))
        .then_with(|| a.mesh.cmp(&b.mesh))
        .then_with(|| a.submesh_or_index_start.cmp(&b.submesh_or_index_start));
    if c != Ordering::Equal {
        return c;
    }
    if !no_dist {
        let c = cmp_f32_csharp(a.distance, b.distance);
        if c != Ordering::Equal {
            return c;
        }
    }
    a.sequence.cmp(&b.sequence)
}

/// Built-in camera comparator matching `FrameBuilder.SortForCamera`:
/// opaque (`queue <= 2500`) before transparent (`queue > 2500`);
/// opaque by `queue asc -> grab-pass asc -> [quantized distance asc unless SORT_MODE_BUILTIN_NO_DISTANCE_SORT] ->
/// shader/material/mesh state asc -> [exact distance asc unless SORT_MODE_BUILTIN_NO_DISTANCE_SORT] -> sequence asc`;
/// transparent by `compare_transparent`.
#[inline]
pub(crate) fn compare_builtin_camera(
    a: &NativeSortKey,
    b: &NativeSortKey,
    criteria: u32,
    group_levels: &[NativeSortLevel],
) -> Ordering {
    let a_trans = a.queue > 2500;
    let b_trans = b.queue > 2500;
    if a_trans != b_trans {
        return if a_trans {
            Ordering::Greater
        } else {
            Ordering::Less
        };
    }
    if !a_trans {
        let no_dist = (criteria & SORT_MODE_BUILTIN_NO_DISTANCE_SORT) != 0;
        return compare_builtin_camera_opaque(a, b, no_dist);
    }
    compare_transparent(a, b, group_levels)
}

/// Deterministic zero-allocation introsort matching .NET's `Array.Sort` (`IntrospectiveSort`)
/// tie-breaking and staying strictly in-bounds even on non-transitive comparators.
fn introsort_by<T: Copy, F: Fn(&T, &T) -> Ordering>(slice: &mut [T], cmp: &F) {
    let n = slice.len();
    if n <= 1 {
        return;
    }
    let depth_limit = 2 * ((usize::BITS - n.leading_zeros()) as usize);
    introsort_core(slice, cmp, depth_limit);
}

fn introsort_core<T: Copy, F: Fn(&T, &T) -> Ordering>(
    mut slice: &mut [T],
    cmp: &F,
    mut depth_limit: usize,
) {
    while slice.len() > 16 {
        if depth_limit == 0 {
            heapsort_by(slice, cmp);
            return;
        }
        depth_limit -= 1;
        let p = partition_by(slice, cmp);
        let right_len = slice.len() - p - 1;
        if p < right_len {
            let (left, rest) = slice.split_at_mut(p);
            introsort_core(left, cmp, depth_limit);
            slice = &mut rest[1..];
        } else {
            let (left, rest) = slice.split_at_mut(p);
            introsort_core(&mut rest[1..], cmp, depth_limit);
            slice = left;
        }
    }
    insertion_sort_by(slice, cmp);
}

fn partition_by<T: Copy, F: Fn(&T, &T) -> Ordering>(slice: &mut [T], cmp: &F) -> usize {
    let hi = slice.len() - 1;
    let mid = hi >> 1;
    if cmp(&slice[mid], &slice[0]) == Ordering::Less {
        slice.swap(0, mid);
    }
    if cmp(&slice[hi], &slice[0]) == Ordering::Less {
        slice.swap(0, hi);
    }
    if cmp(&slice[hi], &slice[mid]) == Ordering::Less {
        slice.swap(mid, hi);
    }
    let pivot = slice[mid];
    let mut right = hi - 1;
    slice.swap(mid, right);
    let mut left = 0usize;
    while left < right {
        while {
            left += 1;
            left < hi - 1 && cmp(&slice[left], &pivot) == Ordering::Less
        } {}
        while {
            right -= 1;
            right > 0 && cmp(&pivot, &slice[right]) == Ordering::Less
        } {}
        if left >= right {
            break;
        }
        slice.swap(left, right);
    }
    if left != hi - 1 {
        slice.swap(left, hi - 1);
    }
    left
}

fn insertion_sort_by<T: Copy, F: Fn(&T, &T) -> Ordering>(slice: &mut [T], cmp: &F) {
    for i in 1..slice.len() {
        let t = slice[i];
        let mut j = i;
        while j > 0 && cmp(&t, &slice[j - 1]) == Ordering::Less {
            slice[j] = slice[j - 1];
            j -= 1;
        }
        slice[j] = t;
    }
}

fn heapsort_by<T: Copy, F: Fn(&T, &T) -> Ordering>(slice: &mut [T], cmp: &F) {
    let n = slice.len();
    for i in (0..(n >> 1)).rev() {
        down_heap_by(slice, cmp, i, n);
    }
    for i in (1..n).rev() {
        slice.swap(0, i);
        down_heap_by(slice, cmp, 0, i);
    }
}

fn down_heap_by<T: Copy, F: Fn(&T, &T) -> Ordering>(
    slice: &mut [T],
    cmp: &F,
    mut i: usize,
    n: usize,
) {
    let d = slice[i];
    let half = n >> 1;
    while i < half {
        let mut child = (i << 1) + 1;
        if child + 1 < n && cmp(&slice[child], &slice[child + 1]) == Ordering::Less {
            child += 1;
        }
        if cmp(&d, &slice[child]) != Ordering::Less {
            break;
        }
        slice[i] = slice[child];
        i = child;
    }
    slice[i] = d;
}

// ---------------------------------------------------------------------------
// Zero-allocation radix + MSD draw-key sorter
// ---------------------------------------------------------------------------

/// Small-slice cutoff below which direct insertion/introsort avoids radix histogram setup.
const RADIX_SMALL_THRESHOLD: usize = 32;

/// MSD sub-bucket cutoff below which stable insertion sort on remaining fields finishes in L1.
const MSD_INSERTION_CUTOFF: usize = 32;

/// Open-addressed hash table capacity for order-preserving `variant_key` rank compression
/// (load factor <= 0.5 for up to `VARIANT_RANK_MAX_DISTINCT` unique shader variants per pass).
const VARIANT_RANK_TABLE_SIZE: usize = 512;
const VARIANT_RANK_MAX_DISTINCT: usize = 256;

/// Maps signed `i32` to unsigned `u32` preserving ascending order.
#[inline(always)]
fn i32_to_u32_asc(v: i32) -> u32 {
    (v as u32) ^ 0x8000_0000
}

/// Maps signed `i64` to unsigned `u64` preserving ascending order.
#[inline(always)]
fn i64_to_u64_asc(v: i64) -> u64 {
    (v as u64) ^ 0x8000_0000_0000_0000
}

/// Maps `f32` to `u32` whose unsigned ordering matches `cmp_f32_csharp(a, b)` bit-for-bit:
/// all NaNs map to `0` (`< -inf`), and `-0.0` normalizes to `+0.0` (`0x8000_0000`).
#[inline(always)]
fn f32_to_u32_asc(v: f32) -> u32 {
    if v.is_nan() {
        return 0;
    }
    let mut bits = v.to_bits();
    if bits == 0x8000_0000 {
        bits = 0;
    }
    let mask = ((bits as i32) >> 31) as u32 | 0x8000_0000;
    bits ^ mask
}

/// Maps `f32` to `u32` whose unsigned ordering matches `cmp_f32_csharp(b, a)` (descending).
#[inline(always)]
fn f32_to_u32_desc(v: f32) -> u32 {
    !f32_to_u32_asc(v)
}

#[derive(Clone, Copy, Default)]
struct Key32Idx {
    key: u32,
    idx: u32,
}

#[derive(Clone, Copy, Default)]
struct Key64Idx {
    key: u64,
    idx: u32,
}

#[derive(Clone, Copy, Default)]
struct Key128Idx {
    lo: u64,
    hi: u64,
    idx: u32,
}

#[derive(Clone, Copy)]
enum MsdField {
    HighKey,
    LayerOrder,
    Priority,
    QueueDist,
    QueueOnly,
    QuantizedDist,
    ShaderId,
    VariantKey,
    StateMat,
    Mesh,
    SubmeshOrStart,
}

#[derive(Clone, Copy)]
struct MsdTask {
    start: u32,
    end: u32,
    field: u8,
    max_byte: u8,
    from_b: bool,
}

/// Reusable scratch buffers for zero-allocation steady-state draw-key radix sorting.
#[derive(Default)]
pub(crate) struct SortScratch {
    idx_a: Vec<u32>,
    idx_b: Vec<u32>,
    trans_idx: Vec<u32>,
    word_scratch: Vec<u64>,
    key32_a: Vec<Key32Idx>,
    key32_b: Vec<Key32Idx>,
    key64_a: Vec<Key64Idx>,
    key64_b: Vec<Key64Idx>,
    key128_a: Vec<Key128Idx>,
    key128_b: Vec<Key128Idx>,
    msd_stack: Vec<MsdTask>,
    keys_out: Vec<NativeSortKey>,
}

impl SortScratch {
    pub(crate) fn clear(&mut self) {
        self.idx_a.clear();
        self.idx_b.clear();
        self.trans_idx.clear();
        self.word_scratch.clear();
        self.key32_a.clear();
        self.key32_b.clear();
        self.key64_a.clear();
        self.key64_b.clear();
        self.key128_a.clear();
        self.key128_b.clear();
        self.msd_stack.clear();
        self.keys_out.clear();
    }
}

thread_local! {
    static TLS_SORT_SCRATCH: RefCell<SortScratch> = RefCell::new(SortScratch::default());
}

#[inline(always)]
fn prefix_sum_in_place(hist: &mut [u32]) {
    let mut sum = 0u32;
    for h in hist.iter_mut() {
        let c = *h;
        *h = sum;
        sum += c;
    }
}

/// Fused-histogram 11-11-10 LSD radix sort over `scratch.key32_a[..n]`.
/// Returns `true` if the sorted result resides in `scratch.key32_b`, else `scratch.key32_a`.
fn radix_sort_key32(
    scratch: &mut SortScratch,
    n: usize,
    mut h0: [u32; 2048],
    mut h1: [u32; 2048],
    mut h2: [u32; 1024],
) -> bool {
    let first = scratch.key32_a[0].key;
    let n32 = n as u32;
    let do0 = h0[(first & 0x7FF) as usize] != n32;
    let do1 = h1[((first >> 11) & 0x7FF) as usize] != n32;
    let do2 = h2[(first >> 22) as usize] != n32;
    if !(do0 || do1 || do2) {
        return false;
    }
    scratch.key32_b.resize(n, Key32Idx::default());
    let mut in_b = false;

    if do0 {
        prefix_sum_in_place(&mut h0);
        let src = &scratch.key32_a[..n];
        let dst = &mut scratch.key32_b[..n];
        for &item in src {
            let b = (item.key & 0x7FF) as usize;
            let pos = h0[b] as usize;
            h0[b] = (pos + 1) as u32;
            dst[pos] = item;
        }
        in_b = true;
    }
    if do1 {
        prefix_sum_in_place(&mut h1);
        let (src, dst) = if in_b {
            (&scratch.key32_b[..n], &mut scratch.key32_a[..n])
        } else {
            (&scratch.key32_a[..n], &mut scratch.key32_b[..n])
        };
        for &item in src {
            let b = ((item.key >> 11) & 0x7FF) as usize;
            let pos = h1[b] as usize;
            h1[b] = (pos + 1) as u32;
            dst[pos] = item;
        }
        in_b = !in_b;
    }
    if do2 {
        prefix_sum_in_place(&mut h2);
        let (src, dst) = if in_b {
            (&scratch.key32_b[..n], &mut scratch.key32_a[..n])
        } else {
            (&scratch.key32_a[..n], &mut scratch.key32_b[..n])
        };
        for &item in src {
            let b = (item.key >> 22) as usize;
            let pos = h2[b] as usize;
            h2[b] = (pos + 1) as u32;
            dst[pos] = item;
        }
        in_b = !in_b;
    }
    in_b
}

/// Fused-histogram 64-bit LSD radix sort over `scratch.key64_a[..n]`:
/// 11-11-10 passes on the low 32 bits (ideal for 32-bit float distances / sequence offsets)
/// followed by 4x 8-bit passes on the high 32 bits, skipping every constant digit.
/// Returns `true` if the sorted result resides in `scratch.key64_b`, else `scratch.key64_a`.
fn radix_sort_key64(
    scratch: &mut SortScratch,
    n: usize,
    mut h0: [u32; 2048],
    mut h1: [u32; 2048],
    mut h2: [u32; 1024],
    mut hi: [[u32; 256]; 4],
) -> bool {
    let first = scratch.key64_a[0].key;
    let n32 = n as u32;
    let do0 = h0[(first & 0x7FF) as usize] != n32;
    let do1 = h1[((first >> 11) & 0x7FF) as usize] != n32;
    let do2 = h2[((first >> 22) & 0x3FF) as usize] != n32;
    let do_hi = [
        hi[0][((first >> 32) & 0xFF) as usize] != n32,
        hi[1][((first >> 40) & 0xFF) as usize] != n32,
        hi[2][((first >> 48) & 0xFF) as usize] != n32,
        hi[3][((first >> 56) & 0xFF) as usize] != n32,
    ];
    if !(do0 || do1 || do2 || do_hi[0] || do_hi[1] || do_hi[2] || do_hi[3]) {
        return false;
    }
    scratch.key64_b.resize(n, Key64Idx::default());
    let mut in_b = false;

    if do0 {
        prefix_sum_in_place(&mut h0);
        let src = &scratch.key64_a[..n];
        let dst = &mut scratch.key64_b[..n];
        for &item in src {
            let b = (item.key & 0x7FF) as usize;
            let pos = h0[b] as usize;
            h0[b] = (pos + 1) as u32;
            dst[pos] = item;
        }
        in_b = true;
    }
    if do1 {
        prefix_sum_in_place(&mut h1);
        let (src, dst) = if in_b {
            (&scratch.key64_b[..n], &mut scratch.key64_a[..n])
        } else {
            (&scratch.key64_a[..n], &mut scratch.key64_b[..n])
        };
        for &item in src {
            let b = ((item.key >> 11) & 0x7FF) as usize;
            let pos = h1[b] as usize;
            h1[b] = (pos + 1) as u32;
            dst[pos] = item;
        }
        in_b = !in_b;
    }
    if do2 {
        prefix_sum_in_place(&mut h2);
        let (src, dst) = if in_b {
            (&scratch.key64_b[..n], &mut scratch.key64_a[..n])
        } else {
            (&scratch.key64_a[..n], &mut scratch.key64_b[..n])
        };
        for &item in src {
            let b = ((item.key >> 22) & 0x3FF) as usize;
            let pos = h2[b] as usize;
            h2[b] = (pos + 1) as u32;
            dst[pos] = item;
        }
        in_b = !in_b;
    }
    for byte in 0..4usize {
        if !do_hi[byte] {
            continue;
        }
        let shift = 32 + (byte * 8);
        let hist = &mut hi[byte];
        prefix_sum_in_place(hist);
        let (src, dst) = if in_b {
            (&scratch.key64_b[..n], &mut scratch.key64_a[..n])
        } else {
            (&scratch.key64_a[..n], &mut scratch.key64_b[..n])
        };
        for &item in src {
            let b = ((item.key >> shift) & 0xFF) as usize;
            let pos = hist[b] as usize;
            hist[b] = (pos + 1) as u32;
            dst[pos] = item;
        }
        in_b = !in_b;
    }
    in_b
}

/// Fused-histogram 128-bit 8-bit LSD radix sort over `scratch.key128_a[..n]`, skipping constant bytes.
/// Returns `true` if the sorted result resides in `scratch.key128_b`, else `scratch.key128_a`.
fn radix_sort_key128(
    scratch: &mut SortScratch,
    n: usize,
    mut h_lo: [[u32; 256]; 8],
    mut h_hi: [[u32; 256]; 8],
) -> bool {
    let first = scratch.key128_a[0];
    let n32 = n as u32;
    let mut any = false;
    let mut do_lo = [false; 8];
    let mut do_hi = [false; 8];
    for b in 0..8usize {
        let s = b * 8;
        do_lo[b] = h_lo[b][((first.lo >> s) & 0xFF) as usize] != n32;
        do_hi[b] = h_hi[b][((first.hi >> s) & 0xFF) as usize] != n32;
        any |= do_lo[b] || do_hi[b];
    }
    if !any {
        return false;
    }
    scratch.key128_b.resize(n, Key128Idx::default());
    let mut in_b = false;

    for byte in 0..8usize {
        if !do_lo[byte] {
            continue;
        }
        let shift = byte * 8;
        let hist = &mut h_lo[byte];
        prefix_sum_in_place(hist);
        let (src, dst) = if in_b {
            (&scratch.key128_b[..n], &mut scratch.key128_a[..n])
        } else {
            (&scratch.key128_a[..n], &mut scratch.key128_b[..n])
        };
        for &item in src {
            let b = ((item.lo >> shift) & 0xFF) as usize;
            let pos = hist[b] as usize;
            hist[b] = (pos + 1) as u32;
            dst[pos] = item;
        }
        in_b = !in_b;
    }
    for byte in 0..8usize {
        if !do_hi[byte] {
            continue;
        }
        let shift = byte * 8;
        let hist = &mut h_hi[byte];
        prefix_sum_in_place(hist);
        let (src, dst) = if in_b {
            (&scratch.key128_b[..n], &mut scratch.key128_a[..n])
        } else {
            (&scratch.key128_a[..n], &mut scratch.key128_b[..n])
        };
        for &item in src {
            let b = ((item.hi >> shift) & 0xFF) as usize;
            let pos = hist[b] as usize;
            hist[b] = (pos + 1) as u32;
            dst[pos] = item;
        }
        in_b = !in_b;
    }
    in_b
}

/// Fills `scratch.key32_a` via `key_fn`, builds fused 11-11-10 histograms in one pass, and
/// radix-sorts. Returns `true` if the sorted result resides in `scratch.key32_b`, else `key32_a`.
#[inline]
fn build_and_radix_sort_key32<F: FnMut(u32) -> u32>(
    indices: &[u32],
    scratch: &mut SortScratch,
    mut key_fn: F,
) -> bool {
    let n = indices.len();
    scratch.key32_a.clear();
    scratch.key32_a.reserve(n);
    let mut h0 = [0u32; 2048];
    let mut h1 = [0u32; 2048];
    let mut h2 = [0u32; 1024];
    for &idx in indices {
        let k = key_fn(idx);
        h0[(k & 0x7FF) as usize] += 1;
        h1[((k >> 11) & 0x7FF) as usize] += 1;
        h2[(k >> 22) as usize] += 1;
        scratch.key32_a.push(Key32Idx { key: k, idx });
    }
    radix_sort_key32(scratch, n, h0, h1, h2)
}

/// Fills `scratch.key64_a` via `key_fn`, builds fused 11-11-10 + 4x8-bit histograms in one pass,
/// and radix-sorts. Returns `true` if sorted output resides in `scratch.key64_b`, else `key64_a`.
#[inline]
fn build_and_radix_sort_key64<F: FnMut(u32) -> u64>(
    indices: &[u32],
    scratch: &mut SortScratch,
    mut key_fn: F,
) -> bool {
    let n = indices.len();
    scratch.key64_a.clear();
    scratch.key64_a.reserve(n);
    let mut h0 = [0u32; 2048];
    let mut h1 = [0u32; 2048];
    let mut h2 = [0u32; 1024];
    let mut hi = [[0u32; 256]; 4];
    for &idx in indices {
        let k = key_fn(idx);
        h0[(k & 0x7FF) as usize] += 1;
        h1[((k >> 11) & 0x7FF) as usize] += 1;
        h2[((k >> 22) & 0x3FF) as usize] += 1;
        hi[0][((k >> 32) & 0xFF) as usize] += 1;
        hi[1][((k >> 40) & 0xFF) as usize] += 1;
        hi[2][((k >> 48) & 0xFF) as usize] += 1;
        hi[3][((k >> 56) & 0xFF) as usize] += 1;
        scratch.key64_a.push(Key64Idx { key: k, idx });
    }
    radix_sort_key64(scratch, n, h0, h1, h2, hi)
}

/// Fills `scratch.key128_a` via `key_fn`, builds fused 16x8-bit histograms in one pass, and
/// radix-sorts. Returns `true` if sorted output resides in `scratch.key128_b`, else `key128_a`.
#[inline]
fn build_and_radix_sort_key128<F: FnMut(u32) -> (u64, u64)>(
    indices: &[u32],
    scratch: &mut SortScratch,
    mut key_fn: F,
) -> bool {
    let n = indices.len();
    scratch.key128_a.clear();
    scratch.key128_a.reserve(n);
    let mut h_lo = [[0u32; 256]; 8];
    let mut h_hi = [[0u32; 256]; 8];
    for &idx in indices {
        let (lo, hi) = key_fn(idx);
        for b in 0..8usize {
            let s = b * 8;
            h_lo[b][((lo >> s) & 0xFF) as usize] += 1;
            h_hi[b][((hi >> s) & 0xFF) as usize] += 1;
        }
        scratch.key128_a.push(Key128Idx { lo, hi, idx });
    }
    radix_sort_key128(scratch, n, h_lo, h_hi)
}

/// Fills `scratch.key32_a` directly from `0..n`, builds fused 11-11-10 histograms in one pass,
/// and radix-sorts. Returns `true` if the sorted result resides in `scratch.key32_b`, else `key32_a`.
#[inline]
fn build_and_radix_sort_key32_direct<F: FnMut(usize) -> u32>(
    n: usize,
    scratch: &mut SortScratch,
    mut key_fn: F,
) -> bool {
    scratch.key32_a.clear();
    scratch.key32_a.reserve(n);
    let mut h0 = [0u32; 2048];
    let mut h1 = [0u32; 2048];
    let mut h2 = [0u32; 1024];
    for i in 0..n {
        let k = key_fn(i);
        h0[(k & 0x7FF) as usize] += 1;
        h1[((k >> 11) & 0x7FF) as usize] += 1;
        h2[(k >> 22) as usize] += 1;
        scratch.key32_a.push(Key32Idx {
            key: k,
            idx: i as u32,
        });
    }
    radix_sort_key32(scratch, n, h0, h1, h2)
}

/// Fills `scratch.key64_a` directly from `0..n`, builds fused 11-11-10 + 4x8-bit histograms in
/// one pass, and radix-sorts. Returns `true` if sorted output resides in `scratch.key64_b`, else `key64_a`.
#[inline]
fn build_and_radix_sort_key64_direct<F: FnMut(usize) -> u64>(
    n: usize,
    scratch: &mut SortScratch,
    mut key_fn: F,
) -> bool {
    scratch.key64_a.clear();
    scratch.key64_a.reserve(n);
    let mut h0 = [0u32; 2048];
    let mut h1 = [0u32; 2048];
    let mut h2 = [0u32; 1024];
    let mut hi = [[0u32; 256]; 4];
    for i in 0..n {
        let k = key_fn(i);
        h0[(k & 0x7FF) as usize] += 1;
        h1[((k >> 11) & 0x7FF) as usize] += 1;
        h2[((k >> 22) & 0x3FF) as usize] += 1;
        hi[0][((k >> 32) & 0xFF) as usize] += 1;
        hi[1][((k >> 40) & 0xFF) as usize] += 1;
        hi[2][((k >> 48) & 0xFF) as usize] += 1;
        hi[3][((k >> 56) & 0xFF) as usize] += 1;
        scratch.key64_a.push(Key64Idx {
            key: k,
            idx: i as u32,
        });
    }
    radix_sort_key64(scratch, n, h0, h1, h2, hi)
}

/// Fills `scratch.key128_a` directly from `0..n`, builds fused 16x8-bit histograms in one pass,
/// and radix-sorts. Returns `true` if sorted output resides in `scratch.key128_b`, else `key128_a`.
#[inline]
fn build_and_radix_sort_key128_direct<F: FnMut(usize) -> (u64, u64)>(
    n: usize,
    scratch: &mut SortScratch,
    mut key_fn: F,
) -> bool {
    scratch.key128_a.clear();
    scratch.key128_a.reserve(n);
    let mut h_lo = [[0u32; 256]; 8];
    let mut h_hi = [[0u32; 256]; 8];
    for i in 0..n {
        let (lo, hi) = key_fn(i);
        for b in 0..8usize {
            let s = b * 8;
            h_lo[b][((lo >> s) & 0xFF) as usize] += 1;
            h_hi[b][((hi >> s) & 0xFF) as usize] += 1;
        }
        scratch.key128_a.push(Key128Idx {
            lo,
            hi,
            idx: i as u32,
        });
    }
    radix_sort_key128(scratch, n, h_lo, h_hi)
}

#[inline]
fn append_key32_to_out(keys: &[NativeSortKey], scratch: &mut SortScratch, n: usize, in_b: bool) {
    let res = if in_b {
        &scratch.key32_b[..n]
    } else {
        &scratch.key32_a[..n]
    };
    scratch.keys_out.reserve(n);
    for item in res {
        scratch.keys_out.push(keys[item.idx as usize]);
    }
}

#[inline]
fn append_key64_to_out(keys: &[NativeSortKey], scratch: &mut SortScratch, n: usize, in_b: bool) {
    let res = if in_b {
        &scratch.key64_b[..n]
    } else {
        &scratch.key64_a[..n]
    };
    scratch.keys_out.reserve(n);
    for item in res {
        scratch.keys_out.push(keys[item.idx as usize]);
    }
}

#[inline]
fn append_key128_to_out(keys: &[NativeSortKey], scratch: &mut SortScratch, n: usize, in_b: bool) {
    let res = if in_b {
        &scratch.key128_b[..n]
    } else {
        &scratch.key128_a[..n]
    };
    scratch.keys_out.reserve(n);
    for item in res {
        scratch.keys_out.push(keys[item.idx as usize]);
    }
}

/// Result of attempting a zero-allocation radix/MSD sort into `scratch.keys_out`.
#[derive(Clone, Copy, PartialEq, Eq)]
enum SortOutcome {
    /// `keys` is already in exact sorted order; no copy or swap needed.
    AlreadySorted,
    /// Sorted result was written into `scratch.keys_out[..keys.len()]`.
    WrittenToOut,
    /// Input contains duplicate `sequence` ties; caller falls back to `sort_keys_introsort`
    /// to preserve exact `.NET Array.Sort` (`IntrospectiveSort`) tie-breaking.
    FallbackIntrosort,
}

/// Populates `scratch.idx_a[..n]` sorted ascending by `sequence` (using `Key64Idx` radix sort).
/// Returns `true` if any two keys share the same `sequence` value.
/// Caller only invokes this when `keys` is not already strictly increasing in `sequence`.
fn presort_indices_by_sequence(keys: &[NativeSortKey], scratch: &mut SortScratch) -> bool {
    let n = keys.len();
    let in_b = build_and_radix_sort_key64_direct(n, scratch, |i| i64_to_u64_asc(keys[i].sequence));
    let sorted = if in_b {
        &scratch.key64_b[..n]
    } else {
        &scratch.key64_a[..n]
    };
    scratch.idx_a.clear();
    scratch.idx_a.reserve(n);
    let mut has_dup = false;
    let mut prev_key = sorted[0].key;
    scratch.idx_a.push(sorted[0].idx);
    for item in &sorted[1..] {
        if item.key == prev_key {
            has_dup = true;
        }
        prev_key = item.key;
        scratch.idx_a.push(item.idx);
    }
    has_dup
}

/// Sorts `subset` of indices ascending by `keys[idx].sequence` in place.
/// Returns `true` if any two entries in `subset` share the same `sequence` value.
fn presort_subset_by_sequence(
    keys: &[NativeSortKey],
    subset: &mut [u32],
    scratch: &mut SortScratch,
) -> bool {
    let n = subset.len();
    if n <= 1 {
        return false;
    }
    let mut strictly_increasing = true;
    let mut prev = keys[subset[0] as usize].sequence;
    for &idx in &subset[1..] {
        let s = keys[idx as usize].sequence;
        if s <= prev {
            strictly_increasing = false;
            break;
        }
        prev = s;
    }
    if strictly_increasing {
        return false;
    }
    if n <= RADIX_SMALL_THRESHOLD {
        introsort_by(subset, &|&a, &b| {
            keys[a as usize].sequence.cmp(&keys[b as usize].sequence)
        });
        let mut prev_s = keys[subset[0] as usize].sequence;
        for &idx in &subset[1..] {
            let s = keys[idx as usize].sequence;
            if s == prev_s {
                return true;
            }
            prev_s = s;
        }
        return false;
    }
    let in_b = build_and_radix_sort_key64(subset, scratch, |idx| {
        i64_to_u64_asc(keys[idx as usize].sequence)
    });
    let res = if in_b {
        &scratch.key64_b[..n]
    } else {
        &scratch.key64_a[..n]
    };
    let mut has_dup = false;
    let mut prev_key = res[0].key;
    subset[0] = res[0].idx;
    for (dst, item) in subset[1..].iter_mut().zip(res[1..].iter()) {
        if item.key == prev_key {
            has_dup = true;
        }
        prev_key = item.key;
        *dst = item.idx;
    }
    has_dup
}

#[inline(always)]
fn msd_field_value(k: &NativeSortKey, field: MsdField) -> u64 {
    match field {
        MsdField::HighKey => k.high_key,
        MsdField::LayerOrder => {
            ((i32_to_u32_asc(k.sorting_layer) as u64) << 32)
                | (i32_to_u32_asc(k.sorting_order) as u64)
        }
        MsdField::Priority => i32_to_u32_asc(k.renderer_priority) as u64,
        MsdField::QueueDist => k.queue_dist,
        MsdField::QueueOnly => i32_to_u32_asc(k.queue) as u64,
        MsdField::QuantizedDist => (k.queue_dist as u32) as u64,
        MsdField::ShaderId => k.shader_id as u64,
        MsdField::VariantKey => k.variant_key,
        MsdField::StateMat => k.state_mat,
        MsdField::Mesh => k.mesh,
        MsdField::SubmeshOrStart => k.submesh_or_index_start as u64,
    }
}

#[inline]
fn extract_msd_field(
    keys: &[NativeSortKey],
    indices: &[u32],
    field: MsdField,
    out: &mut [u64],
) -> u64 {
    let mut diff = 0u64;
    match field {
        MsdField::HighKey => {
            let first = keys[indices[0] as usize].high_key;
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let v = keys[idx as usize].high_key;
                diff |= v ^ first;
                *dst = v;
            }
        }
        MsdField::LayerOrder => {
            let k0 = &keys[indices[0] as usize];
            let first = ((i32_to_u32_asc(k0.sorting_layer) as u64) << 32)
                | (i32_to_u32_asc(k0.sorting_order) as u64);
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let k = &keys[idx as usize];
                let v = ((i32_to_u32_asc(k.sorting_layer) as u64) << 32)
                    | (i32_to_u32_asc(k.sorting_order) as u64);
                diff |= v ^ first;
                *dst = v;
            }
        }
        MsdField::Priority => {
            let first = i32_to_u32_asc(keys[indices[0] as usize].renderer_priority) as u64;
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let v = i32_to_u32_asc(keys[idx as usize].renderer_priority) as u64;
                diff |= v ^ first;
                *dst = v;
            }
        }
        MsdField::QueueDist => {
            let first = keys[indices[0] as usize].queue_dist;
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let v = keys[idx as usize].queue_dist;
                diff |= v ^ first;
                *dst = v;
            }
        }
        MsdField::QueueOnly => {
            let first = i32_to_u32_asc(keys[indices[0] as usize].queue) as u64;
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let v = i32_to_u32_asc(keys[idx as usize].queue) as u64;
                diff |= v ^ first;
                *dst = v;
            }
        }
        MsdField::QuantizedDist => {
            let first = (keys[indices[0] as usize].queue_dist as u32) as u64;
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let v = (keys[idx as usize].queue_dist as u32) as u64;
                diff |= v ^ first;
                *dst = v;
            }
        }
        MsdField::ShaderId => {
            let first = keys[indices[0] as usize].shader_id as u64;
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let v = keys[idx as usize].shader_id as u64;
                diff |= v ^ first;
                *dst = v;
            }
        }
        MsdField::VariantKey => {
            let first = keys[indices[0] as usize].variant_key;
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let v = keys[idx as usize].variant_key;
                diff |= v ^ first;
                *dst = v;
            }
        }
        MsdField::StateMat => {
            let first = keys[indices[0] as usize].state_mat;
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let v = keys[idx as usize].state_mat;
                diff |= v ^ first;
                *dst = v;
            }
        }
        MsdField::Mesh => {
            let first = keys[indices[0] as usize].mesh;
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let v = keys[idx as usize].mesh;
                diff |= v ^ first;
                *dst = v;
            }
        }
        MsdField::SubmeshOrStart => {
            let first = keys[indices[0] as usize].submesh_or_index_start as u64;
            for (dst, &idx) in out.iter_mut().zip(indices.iter()) {
                let v = keys[idx as usize].submesh_or_index_start as u64;
                diff |= v ^ first;
                *dst = v;
            }
        }
    }
    diff
}

#[inline(always)]
fn cmp_msd_fields_after(
    a: &NativeSortKey,
    b: &NativeSortKey,
    fields: &[MsdField],
    start_field: usize,
    field_mask: u32,
) -> Ordering {
    let mut mask = field_mask >> start_field;
    let mut f_idx = start_field;
    while mask != 0 {
        let tz = mask.trailing_zeros() as usize;
        f_idx += tz;
        mask = (mask >> tz) >> 1;
        let f = fields[f_idx];
        let va = msd_field_value(a, f);
        let vb = msd_field_value(b, f);
        if va != vb {
            return va.cmp(&vb);
        }
        f_idx += 1;
    }
    Ordering::Equal
}

#[inline]
fn insertion_sort_indices_msd(
    keys: &[NativeSortKey],
    indices: &mut [u32],
    fields: &[MsdField],
    start_field: usize,
    field_mask: u32,
) {
    if (field_mask >> start_field) == 0 {
        return;
    }
    for i in 1..indices.len() {
        let idx_t = indices[i];
        let kt = &keys[idx_t as usize];
        let mut j = i;
        while j > 0
            && cmp_msd_fields_after(
                kt,
                &keys[indices[j - 1] as usize],
                fields,
                start_field,
                field_mask,
            ) == Ordering::Less
        {
            indices[j] = indices[j - 1];
            j -= 1;
        }
        indices[j] = idx_t;
    }
}

/// Iterative zero-allocation MSD radix sort on `u32` indices for wide multi-field state-optimized
/// keys (`cmp_opaque_state` and `compare_for_list` with `OptimizeStateChanges`).
///
/// Precondition: `scratch.idx_a[..n]` is already initialized in ascending `sequence` order, and
/// `global_field_mask` has bit `i` set only for fields that vary across `keys`.
/// Postcondition: `scratch.idx_a[..n]` holds the exact sorted permutation (preserving ascending
/// `sequence` on all ties via stable counting scatter and stable insertion sort).
fn run_msd_indices(
    keys: &[NativeSortKey],
    fields: &[MsdField],
    global_field_mask: u32,
    scratch: &mut SortScratch,
) {
    let n = keys.len();
    if global_field_mask == 0 || n <= 1 {
        return;
    }
    let first_field = global_field_mask.trailing_zeros() as u8;
    if (first_field as usize) >= fields.len() {
        return;
    }
    scratch.idx_b.resize(n, 0);
    scratch.word_scratch.resize(n, 0);
    scratch.msd_stack.clear();
    scratch.msd_stack.push(MsdTask {
        start: 0,
        end: n as u32,
        field: first_field,
        max_byte: 8,
        from_b: false,
    });

    while let Some(task) = scratch.msd_stack.pop() {
        let start = task.start as usize;
        let end = task.end as usize;
        let len = end - start;
        let mut field = task.field as usize;
        let mut max_byte = task.max_byte;
        let from_b = task.from_b;

        if len <= 1 {
            if from_b && len == 1 {
                scratch.idx_a[start] = scratch.idx_b[start];
            }
            continue;
        }

        if len <= MSD_INSERTION_CUTOFF {
            if from_b {
                scratch.idx_a[start..end].copy_from_slice(&scratch.idx_b[start..end]);
            }
            insertion_sort_indices_msd(
                keys,
                &mut scratch.idx_a[start..end],
                fields,
                field,
                global_field_mask,
            );
            continue;
        }

        let mut split_done = false;
        while field < fields.len() {
            if (global_field_mask & (1u32 << field)) == 0 {
                field += 1;
                max_byte = 8;
                continue;
            }
            let src = if from_b {
                &scratch.idx_b[start..end]
            } else {
                &scratch.idx_a[start..end]
            };
            let words = &mut scratch.word_scratch[..len];
            let raw_diff = extract_msd_field(keys, src, fields[field], words);
            let byte_mask = if max_byte >= 7 {
                u64::MAX
            } else {
                (1u64 << ((max_byte as u32 + 1) * 8)) - 1
            };
            let diff = raw_diff & byte_mask;
            if diff == 0 {
                field += 1;
                max_byte = 8;
                continue;
            }

            let byte_idx = (63 - diff.leading_zeros()) as u8 / 8;
            let shift = (byte_idx as u32) * 8;
            let mut counts = [0u32; 256];
            for &w in words.iter() {
                counts[((w >> shift) & 0xFF) as usize] += 1;
            }

            let mut offsets = [0u32; 256];
            let mut cursor = task.start;
            for b in 0..256usize {
                offsets[b] = cursor;
                cursor += counts[b];
            }

            if from_b {
                let src = &scratch.idx_b[start..end];
                let dst = &mut scratch.idx_a;
                for (&w, &idx) in words.iter().zip(src.iter()) {
                    let b = ((w >> shift) & 0xFF) as usize;
                    let pos = offsets[b] as usize;
                    offsets[b] = (pos + 1) as u32;
                    dst[pos] = idx;
                }
            } else {
                let src = &scratch.idx_a[start..end];
                let dst = &mut scratch.idx_b;
                for (&w, &idx) in words.iter().zip(src.iter()) {
                    let b = ((w >> shift) & 0xFF) as usize;
                    let pos = offsets[b] as usize;
                    offsets[b] = (pos + 1) as u32;
                    dst[pos] = idx;
                }
            }

            let lower_mask = if shift == 0 {
                0u64
            } else {
                (1u64 << shift) - 1
            };
            let (next_field, next_max_byte) = if (diff & lower_mask) == 0 {
                ((field + 1) as u8, 8u8)
            } else {
                (field as u8, byte_idx - 1)
            };
            let next_from_b = !from_b;

            // Push largest bucket first so smaller sub-buckets finish first, bounding stack depth.
            let mut largest_b = 256usize;
            let mut largest_c = 1u32;
            for (b, &c) in counts.iter().enumerate() {
                if c > largest_c {
                    largest_c = c;
                    largest_b = b;
                }
            }
            if largest_b < 256 {
                let b_end = offsets[largest_b];
                let b_start = b_end - counts[largest_b];
                scratch.msd_stack.push(MsdTask {
                    start: b_start,
                    end: b_end,
                    field: next_field,
                    max_byte: next_max_byte,
                    from_b: next_from_b,
                });
            }
            for b in 0..256usize {
                let c = counts[b];
                if c == 0 || b == largest_b {
                    continue;
                }
                let b_end = offsets[b];
                let b_start = b_end - c;
                if c == 1 {
                    if next_from_b {
                        scratch.idx_a[b_start as usize] = scratch.idx_b[b_start as usize];
                    }
                } else {
                    scratch.msd_stack.push(MsdTask {
                        start: b_start,
                        end: b_end,
                        field: next_field,
                        max_byte: next_max_byte,
                        from_b: next_from_b,
                    });
                }
            }

            split_done = true;
            break;
        }

        if !split_done && from_b {
            scratch.idx_a[start..end].copy_from_slice(&scratch.idx_b[start..end]);
        }
    }
}

/// Gathers `keys` in `indices` order into `scratch.keys_out`.
#[inline]
fn gather_keys_by_indices(keys: &[NativeSortKey], indices: &[u32], out: &mut Vec<NativeSortKey>) {
    out.clear();
    out.reserve(indices.len());
    for &idx in indices {
        out.push(keys[idx as usize]);
    }
}

#[inline(always)]
fn bits_for_u32_span(span: u32) -> u32 {
    if span == 0 {
        0
    } else {
        32 - span.leading_zeros()
    }
}

#[inline(always)]
fn bits_for_u64_span(span: u64) -> u32 {
    if span == 0 {
        0
    } else {
        64 - span.leading_zeros()
    }
}

/// Stack-allocated open-addressed table mapping up to `VARIANT_RANK_MAX_DISTINCT` 64-bit
/// `variant_key` hashes to compact order-preserving ranks (`0..distinct_len`, <= 8 bits).
struct VariantRankTable {
    slots: [u16; VARIANT_RANK_TABLE_SIZE],
    distinct: [u64; VARIANT_RANK_MAX_DISTINCT],
    len: usize,
    overflowed: bool,
}

impl VariantRankTable {
    #[inline(always)]
    fn new(first: u64) -> Self {
        let mut t = Self {
            slots: [0u16; VARIANT_RANK_TABLE_SIZE],
            distinct: [0u64; VARIANT_RANK_MAX_DISTINCT],
            len: 1,
            overflowed: false,
        };
        t.distinct[0] = first;
        t.slots[Self::hash(first)] = 1;
        t
    }

    #[inline(always)]
    fn hash(v: u64) -> usize {
        ((v.wrapping_mul(0x9E37_79B9_7F4A_7C15)) >> 55) as usize
    }

    #[inline(always)]
    fn insert(&mut self, v: u64) {
        if self.overflowed {
            return;
        }
        let mut h = Self::hash(v);
        loop {
            let entry = self.slots[h];
            if entry == 0 {
                if self.len >= VARIANT_RANK_MAX_DISTINCT {
                    self.overflowed = true;
                    return;
                }
                self.distinct[self.len] = v;
                self.len += 1;
                self.slots[h] = self.len as u16;
                return;
            }
            if self.distinct[(entry - 1) as usize] == v {
                return;
            }
            h = (h + 1) & (VARIANT_RANK_TABLE_SIZE - 1);
        }
    }

    /// Finalizes order-preserving ranks so `lookup(a) < lookup(b)` iff `a < b`.
    #[inline]
    fn finalize_ranks(&mut self) {
        self.distinct[..self.len].sort_unstable();
        self.slots.fill(0);
        for (rank, &v) in self.distinct[..self.len].iter().enumerate() {
            let mut h = Self::hash(v);
            while self.slots[h] != 0 {
                h = (h + 1) & (VARIANT_RANK_TABLE_SIZE - 1);
            }
            self.slots[h] = (rank + 1) as u16;
        }
    }

    #[inline(always)]
    fn lookup(&self, v: u64) -> u64 {
        let mut h = Self::hash(v);
        loop {
            let entry = self.slots[h];
            let idx = (entry - 1) as usize;
            if self.distinct[idx] == v {
                return idx as u64;
            }
            h = (h + 1) & (VARIANT_RANK_TABLE_SIZE - 1);
        }
    }
}

/// Sorts `keys` by `cmp_opaque_state` into `scratch.keys_out`.
///
/// Computes exact per-subfield value ranges (and order-preserving ranks for up to 256 distinct
/// 64-bit `variant_key` hashes) in a single sequential scan, then bit-packs active subfields into:
/// - `Key32Idx` (`<= 31` bits): 8-byte fused 11-11-10 LSD radix sort,
/// - `Key64Idx` (`<= 64` bits, the common URP opaque case): 16-byte fused LSD radix sort,
/// - `Key128Idx` (`<= 128` bits): 24-byte fused 8-bit LSD radix sort,
///
/// falling back to index-based iterative MSD when total active width exceeds 128 bits.
///
/// Returns `true` if `scratch.keys_out` contains the sorted result, `false` if `keys` was already sorted.
fn sort_opaque_state_to_out(keys: &[NativeSortKey], scratch: &mut SortScratch) -> SortOutcome {
    const OPAQUE_FIELDS: [MsdField; 7] = [
        MsdField::HighKey,
        MsdField::QueueDist,
        MsdField::ShaderId,
        MsdField::VariantKey,
        MsdField::StateMat,
        MsdField::Mesh,
        MsdField::SubmeshOrStart,
    ];
    let n = keys.len();
    let f = &keys[0];
    let mut min_hhi = (f.high_key >> 32) as u32;
    let mut max_hhi = min_hhi;
    let mut min_hlo = f.high_key as u32;
    let mut max_hlo = min_hlo;
    let mut min_qk = (f.queue_dist >> 32) as u32;
    let mut max_qk = min_qk;
    let mut min_dk = f.queue_dist as u32;
    let mut max_dk = min_dk;
    let mut min_sh = f.shader_id;
    let mut max_sh = min_sh;
    let mut min_var = f.variant_key;
    let mut max_var = min_var;
    let mut min_st = (f.state_mat >> 32) as u32;
    let mut max_st = min_st;
    let mut min_mat = f.state_mat as u32;
    let mut max_mat = min_mat;
    let mut min_mesh = f.mesh;
    let mut max_mesh = min_mesh;
    let mut min_sub = f.submesh_or_index_start;
    let mut max_sub = min_sub;

    let mut var_table = VariantRankTable::new(f.variant_key);
    let mut last_var = f.variant_key;

    let mut seq_strict = true;
    let mut prev_seq = f.sequence;
    for k in &keys[1..] {
        let hhi = (k.high_key >> 32) as u32;
        let hlo = k.high_key as u32;
        let qk = (k.queue_dist >> 32) as u32;
        let dk = k.queue_dist as u32;
        let st = (k.state_mat >> 32) as u32;
        let mat = k.state_mat as u32;

        min_hhi = min_hhi.min(hhi);
        max_hhi = max_hhi.max(hhi);
        min_hlo = min_hlo.min(hlo);
        max_hlo = max_hlo.max(hlo);
        min_qk = min_qk.min(qk);
        max_qk = max_qk.max(qk);
        min_dk = min_dk.min(dk);
        max_dk = max_dk.max(dk);
        min_sh = min_sh.min(k.shader_id);
        max_sh = max_sh.max(k.shader_id);
        min_var = min_var.min(k.variant_key);
        max_var = max_var.max(k.variant_key);
        if k.variant_key != last_var {
            last_var = k.variant_key;
            var_table.insert(last_var);
        }
        min_st = min_st.min(st);
        max_st = max_st.max(st);
        min_mat = min_mat.min(mat);
        max_mat = max_mat.max(mat);
        min_mesh = min_mesh.min(k.mesh);
        max_mesh = max_mesh.max(k.mesh);
        min_sub = min_sub.min(k.submesh_or_index_start);
        max_sub = max_sub.max(k.submesh_or_index_start);

        if k.sequence <= prev_seq {
            seq_strict = false;
        }
        prev_seq = k.sequence;
    }

    let b_hhi = bits_for_u32_span(max_hhi - min_hhi);
    let b_hlo = bits_for_u32_span(max_hlo - min_hlo);
    let b_qk = bits_for_u32_span(max_qk - min_qk);
    let b_dk = bits_for_u32_span(max_dk - min_dk);
    let b_sh = bits_for_u32_span(max_sh - min_sh);
    let b_st = bits_for_u32_span(max_st - min_st);
    let b_mat = bits_for_u32_span(max_mat - min_mat);
    let b_mesh = bits_for_u64_span(max_mesh - min_mesh);
    let b_sub = bits_for_u32_span(max_sub - min_sub);

    let raw_b_var = bits_for_u64_span(max_var - min_var);
    let use_var_rank = !var_table.overflowed && var_table.len > 1 && raw_b_var > 8;
    let b_var = if use_var_rank {
        var_table.finalize_ranks();
        bits_for_u32_span((var_table.len - 1) as u32)
    } else {
        raw_b_var
    };

    let total_bits = b_hhi + b_hlo + b_qk + b_dk + b_sh + b_var + b_st + b_mat + b_mesh + b_sub;
    if total_bits == 0 {
        if seq_strict {
            return SortOutcome::AlreadySorted;
        }
        if presort_indices_by_sequence(keys, scratch) {
            return SortOutcome::FallbackIntrosort;
        }
        gather_keys_by_indices(keys, &scratch.idx_a[..n], &mut scratch.keys_out);
        return SortOutcome::WrittenToOut;
    }

    if !seq_strict && presort_indices_by_sequence(keys, scratch) {
        return SortOutcome::FallbackIntrosort;
    }

    // Fast Path A: active subfields fit in <= 31 bits -> 8-byte `Key32Idx` fused 11-11-10 LSD!
    // (`<= 31` guarantees every `u32` shift amount is strictly `< 32`.)
    if total_bits <= 31 {
        let mut cache_v = f.variant_key;
        let mut cache_r = if use_var_rank {
            var_table.lookup(cache_v) as u32
        } else {
            0
        };
        let mut pack32 = |k: &NativeSortKey| -> u32 {
            let var_part = if b_var == 0 {
                0u32
            } else if use_var_rank {
                if k.variant_key != cache_v {
                    cache_v = k.variant_key;
                    cache_r = var_table.lookup(cache_v) as u32;
                }
                cache_r
            } else {
                (k.variant_key - min_var) as u32
            };
            let mut acc = (k.high_key >> 32) as u32 - min_hhi;
            acc = (acc << b_hlo) | (k.high_key as u32 - min_hlo);
            acc = (acc << b_qk) | ((k.queue_dist >> 32) as u32 - min_qk);
            acc = (acc << b_dk) | (k.queue_dist as u32 - min_dk);
            acc = (acc << b_sh) | (k.shader_id - min_sh);
            acc = (acc << b_var) | var_part;
            acc = (acc << b_st) | ((k.state_mat >> 32) as u32 - min_st);
            acc = (acc << b_mat) | (k.state_mat as u32 - min_mat);
            acc = (acc << b_mesh) | ((k.mesh - min_mesh) as u32);
            acc = (acc << b_sub) | (k.submesh_or_index_start - min_sub);
            acc
        };
        scratch.keys_out.clear();
        if !seq_strict {
            let indices = std::mem::take(&mut scratch.idx_a);
            let in_b =
                build_and_radix_sort_key32(&indices, scratch, |idx| pack32(&keys[idx as usize]));
            append_key32_to_out(keys, scratch, n, in_b);
            scratch.idx_a = indices;
        } else {
            let in_b = build_and_radix_sort_key32_direct(n, scratch, |i| pack32(&keys[i]));
            append_key32_to_out(keys, scratch, n, in_b);
        }
        return SortOutcome::WrittenToOut;
    }

    // Fast Path B: active subfields fit in <= 64 bits -> 16-byte `Key64Idx` fused LSD radix sort!
    if total_bits <= 64 {
        let mut cache_v = f.variant_key;
        let mut cache_r = if use_var_rank {
            var_table.lookup(cache_v)
        } else {
            0
        };
        let mut pack64 = |k: &NativeSortKey| -> u64 {
            let var_part = if b_var == 0 {
                0u64
            } else if use_var_rank {
                if k.variant_key != cache_v {
                    cache_v = k.variant_key;
                    cache_r = var_table.lookup(cache_v);
                }
                cache_r
            } else {
                k.variant_key - min_var
            };
            let mut acc = ((k.high_key >> 32) as u32 - min_hhi) as u64;
            acc = (acc << b_hlo) | ((k.high_key as u32 - min_hlo) as u64);
            acc = (acc << b_qk) | (((k.queue_dist >> 32) as u32 - min_qk) as u64);
            acc = (acc << b_dk) | ((k.queue_dist as u32 - min_dk) as u64);
            acc = (acc << b_sh) | ((k.shader_id - min_sh) as u64);
            acc = acc.checked_shl(b_var).unwrap_or(0) | var_part;
            acc = (acc << b_st) | (((k.state_mat >> 32) as u32 - min_st) as u64);
            acc = (acc << b_mat) | ((k.state_mat as u32 - min_mat) as u64);
            acc = acc.checked_shl(b_mesh).unwrap_or(0) | (k.mesh - min_mesh);
            acc = (acc << b_sub) | ((k.submesh_or_index_start - min_sub) as u64);
            acc
        };
        scratch.keys_out.clear();
        if !seq_strict {
            let indices = std::mem::take(&mut scratch.idx_a);
            let in_b =
                build_and_radix_sort_key64(&indices, scratch, |idx| pack64(&keys[idx as usize]));
            append_key64_to_out(keys, scratch, n, in_b);
            scratch.idx_a = indices;
        } else {
            let in_b = build_and_radix_sort_key64_direct(n, scratch, |i| pack64(&keys[i]));
            append_key64_to_out(keys, scratch, n, in_b);
        }
        return SortOutcome::WrittenToOut;
    }

    // Fast Path C: active subfields fit in <= 128 bits -> 24-byte `Key128Idx` fused LSD radix sort!
    if total_bits <= 128 {
        let mut cache_v = f.variant_key;
        let mut cache_r = if use_var_rank {
            var_table.lookup(cache_v)
        } else {
            0
        };
        let mut pack128 = |k: &NativeSortKey| -> (u64, u64) {
            let var_part = if b_var == 0 {
                0u128
            } else if use_var_rank {
                if k.variant_key != cache_v {
                    cache_v = k.variant_key;
                    cache_r = var_table.lookup(cache_v);
                }
                cache_r as u128
            } else {
                (k.variant_key - min_var) as u128
            };
            let mut acc = ((k.high_key >> 32) as u32 - min_hhi) as u128;
            acc = (acc << b_hlo) | ((k.high_key as u32 - min_hlo) as u128);
            acc = (acc << b_qk) | (((k.queue_dist >> 32) as u32 - min_qk) as u128);
            acc = (acc << b_dk) | ((k.queue_dist as u32 - min_dk) as u128);
            acc = (acc << b_sh) | ((k.shader_id - min_sh) as u128);
            acc = (acc << b_var) | var_part;
            acc = (acc << b_st) | (((k.state_mat >> 32) as u32 - min_st) as u128);
            acc = (acc << b_mat) | ((k.state_mat as u32 - min_mat) as u128);
            acc = (acc << b_mesh) | ((k.mesh - min_mesh) as u128);
            acc = (acc << b_sub) | ((k.submesh_or_index_start - min_sub) as u128);
            (acc as u64, (acc >> 64) as u64)
        };
        scratch.keys_out.clear();
        if !seq_strict {
            let indices = std::mem::take(&mut scratch.idx_a);
            let in_b =
                build_and_radix_sort_key128(&indices, scratch, |idx| pack128(&keys[idx as usize]));
            append_key128_to_out(keys, scratch, n, in_b);
            scratch.idx_a = indices;
        } else {
            let in_b = build_and_radix_sort_key128_direct(n, scratch, |i| pack128(&keys[i]));
            append_key128_to_out(keys, scratch, n, in_b);
        }
        return SortOutcome::WrittenToOut;
    }

    // Fallback Path D (> 128 active bits): iterative MSD on u32 indices.
    let mut mask = 0u32;
    if (b_hhi | b_hlo) != 0 {
        mask |= 1 << 0;
    }
    if (b_qk | b_dk) != 0 {
        mask |= 1 << 1;
    }
    if b_sh != 0 {
        mask |= 1 << 2;
    }
    if b_var != 0 {
        mask |= 1 << 3;
    }
    if (b_st | b_mat) != 0 {
        mask |= 1 << 4;
    }
    if b_mesh != 0 {
        mask |= 1 << 5;
    }
    if b_sub != 0 {
        mask |= 1 << 6;
    }

    if seq_strict {
        scratch.idx_a.clear();
        scratch.idx_a.reserve(n);
        for i in 0..n {
            scratch.idx_a.push(i as u32);
        }
    }

    run_msd_indices(keys, &OPAQUE_FIELDS, mask, scratch);
    gather_keys_by_indices(keys, &scratch.idx_a[..n], &mut scratch.keys_out);
    SortOutcome::WrittenToOut
}

/// Sorts `keys` by `compare_for_list` when `OptimizeStateChanges` is enabled (including `RendererPriority`).
fn sort_optimize_state_list_to_out(
    keys: &[NativeSortKey],
    criteria: u32,
    scratch: &mut SortScratch,
) -> SortOutcome {
    let layer = (criteria & SORT_CRITERIA_SORTING_LAYER) != 0;
    let queue = (criteria & SORT_CRITERIA_RENDER_QUEUE) != 0;
    let priority = (criteria & SORT_CRITERIA_RENDERER_PRIORITY) != 0;
    let quantized_ftb = (criteria & SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK) != 0;

    let mut fields = [MsdField::ShaderId; 9];
    let mut fc = 0usize;
    if layer {
        fields[fc] = MsdField::LayerOrder;
        fc += 1;
    }
    if priority {
        fields[fc] = MsdField::Priority;
        fc += 1;
    }
    if queue {
        fields[fc] = MsdField::QueueOnly;
        fc += 1;
    }
    if quantized_ftb {
        fields[fc] = MsdField::QuantizedDist;
        fc += 1;
    }
    fields[fc] = MsdField::ShaderId;
    fc += 1;
    fields[fc] = MsdField::VariantKey;
    fc += 1;
    fields[fc] = MsdField::StateMat;
    fc += 1;
    fields[fc] = MsdField::Mesh;
    fc += 1;
    fields[fc] = MsdField::SubmeshOrStart;
    fc += 1;

    let active_fields = &fields[..fc];
    let n = keys.len();
    let f = &keys[0];
    let mut seq_strict = true;
    let mut prev_seq = f.sequence;
    let mut diffs = [0u64; 9];
    let mut firsts = [0u64; 9];
    for (dst, &field) in firsts[..fc].iter_mut().zip(active_fields.iter()) {
        *dst = msd_field_value(f, field);
    }
    for k in &keys[1..] {
        for ((diff, &first), &field) in diffs[..fc]
            .iter_mut()
            .zip(firsts[..fc].iter())
            .zip(active_fields.iter())
        {
            *diff |= msd_field_value(k, field) ^ first;
        }
        if k.sequence <= prev_seq {
            seq_strict = false;
        }
        prev_seq = k.sequence;
    }
    let mut mask = 0u32;
    for (i, &d) in diffs[..fc].iter().enumerate() {
        if d != 0 {
            mask |= 1u32 << i;
        }
    }
    if mask == 0 && seq_strict {
        return SortOutcome::AlreadySorted;
    }
    if !seq_strict {
        if presort_indices_by_sequence(keys, scratch) {
            return SortOutcome::FallbackIntrosort;
        }
    } else {
        scratch.idx_a.clear();
        scratch.idx_a.reserve(n);
        for i in 0..n {
            scratch.idx_a.push(i as u32);
        }
    }
    run_msd_indices(keys, active_fields, mask, scratch);
    gather_keys_by_indices(keys, &scratch.idx_a[..n], &mut scratch.keys_out);
    SortOutcome::WrittenToOut
}

/// Sorts an ungrouped transparent subset `subset` (indices into `keys`) by
/// `(sorting_layer asc, sorting_order asc, queue asc, distance desc, sequence asc)`,
/// appending the sorted `NativeSortKey`s to `scratch.keys_out`.
/// Returns `false` if duplicate `sequence` ties require falling back to `introsort_by`.
fn sort_ungrouped_transparent_subset_append(
    keys: &[NativeSortKey],
    subset: &mut [u32],
    scratch: &mut SortScratch,
) -> bool {
    let n = subset.len();
    if n == 0 {
        return true;
    }
    if n == 1 {
        scratch.keys_out.push(keys[subset[0] as usize]);
        return true;
    }
    if n <= RADIX_SMALL_THRESHOLD {
        let start = scratch.keys_out.len();
        scratch.keys_out.reserve(n);
        for &idx in subset.iter() {
            scratch.keys_out.push(keys[idx as usize]);
        }
        introsort_by(&mut scratch.keys_out[start..], &|a, b| {
            compare_transparent(a, b, &[])
        });
        return true;
    }
    if presort_subset_by_sequence(keys, subset, scratch) {
        return false;
    }

    let k0 = &keys[subset[0] as usize];
    let first_hi = ((i32_to_u32_asc(k0.sorting_layer) as u64) << 32)
        | (i32_to_u32_asc(k0.sorting_order) as u64);
    let first_q = k0.queue;
    let mut hi_varies = false;
    let mut q_varies = false;
    for &idx in &subset[1..] {
        let k = &keys[idx as usize];
        let hi = ((i32_to_u32_asc(k.sorting_layer) as u64) << 32)
            | (i32_to_u32_asc(k.sorting_order) as u64);
        if hi != first_hi {
            hi_varies = true;
            break;
        }
        if k.queue != first_q {
            q_varies = true;
        }
    }

    if !hi_varies && !q_varies {
        // Common 3D case: all transparent items share (layer, order, queue) -> 8-byte Key32Idx!
        let in_b = build_and_radix_sort_key32(subset, scratch, |idx| {
            f32_to_u32_desc(keys[idx as usize].distance)
        });
        append_key32_to_out(keys, scratch, n, in_b);
    } else if !hi_varies {
        // Layer/order constant, queue + distance vary -> 16-byte Key64Idx!
        let in_b = build_and_radix_sort_key64(subset, scratch, |idx| {
            let k = &keys[idx as usize];
            ((i32_to_u32_asc(k.queue) as u64) << 32) | (f32_to_u32_desc(k.distance) as u64)
        });
        append_key64_to_out(keys, scratch, n, in_b);
    } else {
        // Full 128-bit key: (layer, order) + (queue, dist_desc).
        let in_b = build_and_radix_sort_key128(subset, scratch, |idx| {
            let k = &keys[idx as usize];
            let lo =
                ((i32_to_u32_asc(k.queue) as u64) << 32) | (f32_to_u32_desc(k.distance) as u64);
            let hi = ((i32_to_u32_asc(k.sorting_layer) as u64) << 32)
                | (i32_to_u32_asc(k.sorting_order) as u64);
            (lo, hi)
        });
        append_key128_to_out(keys, scratch, n, in_b);
    }
    true
}

/// Sorts an opaque built-in camera subset by `compare_builtin_camera_opaque` and appends to
/// `scratch.keys_out`. Returns `false` if duplicate sequence numbers require `FallbackIntrosort`.
fn sort_builtin_camera_opaque_subset_append(
    keys: &[NativeSortKey],
    subset: &mut Vec<u32>,
    no_dist: bool,
    scratch: &mut SortScratch,
) -> bool {
    let n = subset.len();
    if n <= RADIX_SMALL_THRESHOLD {
        if presort_subset_by_sequence(keys, subset, scratch) {
            return false;
        }
        let start = scratch.keys_out.len();
        for &idx in subset.iter() {
            scratch.keys_out.push(keys[idx as usize]);
        }
        introsort_by(&mut scratch.keys_out[start..], &|a, b| {
            compare_builtin_camera_opaque(a, b, no_dist)
        });
        return true;
    }

    let f = &keys[subset[0] as usize];
    let mut min_q = i32_to_u32_asc(f.queue);
    let mut max_q = min_q;
    let mut min_grab = u32::from((f.sort_flags & SORT_KEY_FLAG_GRAB_PASS) != 0);
    let mut max_grab = min_grab;
    let mut min_qd = if no_dist {
        0u32
    } else {
        i32_to_u32_asc(quantize_opaque_distance(f.distance))
    };
    let mut max_qd = min_qd;
    let mut min_sh = f.shader_id;
    let mut max_sh = min_sh;
    let mut min_mat = f.state_mat as u32;
    let mut max_mat = min_mat;
    let mut min_mesh = f.mesh;
    let mut max_mesh = min_mesh;
    let mut min_sub = f.submesh_or_index_start;
    let mut max_sub = min_sub;
    let mut min_ed = if no_dist {
        0u32
    } else {
        f32_to_u32_asc(f.distance)
    };
    let mut max_ed = min_ed;

    let mut seq_strict = true;
    let mut prev_seq = f.sequence;
    for &idx in &subset[1..] {
        let k = &keys[idx as usize];
        let q = i32_to_u32_asc(k.queue);
        let grab = u32::from((k.sort_flags & SORT_KEY_FLAG_GRAB_PASS) != 0);
        let qd = if no_dist {
            0u32
        } else {
            i32_to_u32_asc(quantize_opaque_distance(k.distance))
        };
        let ed = if no_dist {
            0u32
        } else {
            f32_to_u32_asc(k.distance)
        };
        let mat = k.state_mat as u32;
        min_q = min_q.min(q);
        max_q = max_q.max(q);
        min_grab = min_grab.min(grab);
        max_grab = max_grab.max(grab);
        min_qd = min_qd.min(qd);
        max_qd = max_qd.max(qd);
        min_sh = min_sh.min(k.shader_id);
        max_sh = max_sh.max(k.shader_id);
        min_mat = min_mat.min(mat);
        max_mat = max_mat.max(mat);
        min_mesh = min_mesh.min(k.mesh);
        max_mesh = max_mesh.max(k.mesh);
        min_sub = min_sub.min(k.submesh_or_index_start);
        max_sub = max_sub.max(k.submesh_or_index_start);
        min_ed = min_ed.min(ed);
        max_ed = max_ed.max(ed);
        if k.sequence <= prev_seq {
            seq_strict = false;
        }
        prev_seq = k.sequence;
    }

    if !seq_strict && presort_subset_by_sequence(keys, subset, scratch) {
        return false;
    }

    let b_q = bits_for_u32_span(max_q - min_q);
    let b_grab = bits_for_u32_span(max_grab - min_grab);
    let b_qd = bits_for_u32_span(max_qd - min_qd);
    let b_sh = bits_for_u32_span(max_sh - min_sh);
    let b_mat = bits_for_u32_span(max_mat - min_mat);
    let b_mesh = bits_for_u64_span(max_mesh - min_mesh);
    let b_sub = bits_for_u32_span(max_sub - min_sub);
    let b_ed = bits_for_u32_span(max_ed - min_ed);
    let total_bits = b_q + b_grab + b_qd + b_sh + b_mat + b_mesh + b_sub + b_ed;

    if total_bits == 0 {
        for &idx in subset.iter() {
            scratch.keys_out.push(keys[idx as usize]);
        }
        return true;
    }

    if total_bits <= 31 {
        let in_b = build_and_radix_sort_key32(subset, scratch, |idx| {
            let k = &keys[idx as usize];
            let grab = u32::from((k.sort_flags & SORT_KEY_FLAG_GRAB_PASS) != 0);
            let qd = if no_dist {
                0u32
            } else {
                i32_to_u32_asc(quantize_opaque_distance(k.distance))
            };
            let ed = if no_dist {
                0u32
            } else {
                f32_to_u32_asc(k.distance)
            };
            let mut acc = i32_to_u32_asc(k.queue) - min_q;
            acc = (acc << b_grab) | (grab - min_grab);
            acc = (acc << b_qd) | (qd - min_qd);
            acc = (acc << b_sh) | (k.shader_id - min_sh);
            acc = (acc << b_mat) | (k.state_mat as u32 - min_mat);
            acc = (acc << b_mesh) | ((k.mesh - min_mesh) as u32);
            acc = (acc << b_sub) | (k.submesh_or_index_start - min_sub);
            acc = (acc << b_ed) | (ed - min_ed);
            acc
        });
        append_key32_to_out(keys, scratch, n, in_b);
        return true;
    }

    if total_bits <= 64 {
        let in_b = build_and_radix_sort_key64(subset, scratch, |idx| {
            let k = &keys[idx as usize];
            let grab = u32::from((k.sort_flags & SORT_KEY_FLAG_GRAB_PASS) != 0);
            let qd = if no_dist {
                0u32
            } else {
                i32_to_u32_asc(quantize_opaque_distance(k.distance))
            };
            let ed = if no_dist {
                0u32
            } else {
                f32_to_u32_asc(k.distance)
            };
            let mut acc = (i32_to_u32_asc(k.queue) - min_q) as u64;
            acc = (acc << b_grab) | ((grab - min_grab) as u64);
            acc = (acc << b_qd) | ((qd - min_qd) as u64);
            acc = (acc << b_sh) | ((k.shader_id - min_sh) as u64);
            acc = (acc << b_mat) | ((k.state_mat as u32 - min_mat) as u64);
            acc = acc.checked_shl(b_mesh).unwrap_or(0) | (k.mesh - min_mesh);
            acc = (acc << b_sub) | ((k.submesh_or_index_start - min_sub) as u64);
            acc = (acc << b_ed) | ((ed - min_ed) as u64);
            acc
        });
        append_key64_to_out(keys, scratch, n, in_b);
        return true;
    }

    if total_bits <= 128 {
        let in_b = build_and_radix_sort_key128(subset, scratch, |idx| {
            let k = &keys[idx as usize];
            let grab = u32::from((k.sort_flags & SORT_KEY_FLAG_GRAB_PASS) != 0);
            let qd = if no_dist {
                0u32
            } else {
                i32_to_u32_asc(quantize_opaque_distance(k.distance))
            };
            let ed = if no_dist {
                0u32
            } else {
                f32_to_u32_asc(k.distance)
            };
            let mut acc = (i32_to_u32_asc(k.queue) - min_q) as u128;
            acc = (acc << b_grab) | ((grab - min_grab) as u128);
            acc = (acc << b_qd) | ((qd - min_qd) as u128);
            acc = (acc << b_sh) | ((k.shader_id - min_sh) as u128);
            acc = (acc << b_mat) | ((k.state_mat as u32 - min_mat) as u128);
            acc = (acc << b_mesh) | ((k.mesh - min_mesh) as u128);
            acc = (acc << b_sub) | ((k.submesh_or_index_start - min_sub) as u128);
            acc = (acc << b_ed) | ((ed - min_ed) as u128);
            (acc as u64, (acc >> 64) as u64)
        });
        append_key128_to_out(keys, scratch, n, in_b);
        return true;
    }

    let start = scratch.keys_out.len();
    for &idx in subset.iter() {
        scratch.keys_out.push(keys[idx as usize]);
    }
    introsort_by(&mut scratch.keys_out[start..], &|a, b| {
        compare_builtin_camera_opaque(a, b, no_dist)
    });
    true
}

/// Sorts `keys` by `compare_builtin_camera` into `scratch.keys_out`.
fn sort_builtin_camera_to_out(
    keys: &[NativeSortKey],
    criteria: u32,
    group_levels: &[NativeSortLevel],
    scratch: &mut SortScratch,
) -> SortOutcome {
    let n = keys.len();
    let gl_len = group_levels.len();
    let no_dist = (criteria & SORT_MODE_BUILTIN_NO_DISTANCE_SORT) != 0;
    scratch.idx_a.clear();
    scratch.trans_idx.clear();
    let mut trans_any_grouped = false;
    for (i, k) in keys.iter().enumerate() {
        if k.queue <= 2500 {
            scratch.idx_a.push(i as u32);
        } else {
            if k.group_level_count > 0 && (k.group_level_start as usize) < gl_len {
                trans_any_grouped = true;
            }
            scratch.trans_idx.push(i as u32);
        }
    }

    let opaque_n = scratch.idx_a.len();
    let trans_n = scratch.trans_idx.len();
    scratch.keys_out.clear();
    scratch.keys_out.reserve(n);

    // 1. Opaque partition: `compare_builtin_camera_opaque` via fused radix fast path.
    if opaque_n == 1 {
        scratch.keys_out.push(keys[scratch.idx_a[0] as usize]);
    } else if opaque_n > 1 {
        let mut opaque_idx = std::mem::take(&mut scratch.idx_a);
        let ok = sort_builtin_camera_opaque_subset_append(keys, &mut opaque_idx, no_dist, scratch);
        scratch.idx_a = opaque_idx;
        if !ok {
            return SortOutcome::FallbackIntrosort;
        }
    }

    // 2. Transparent partition: `compare_transparent`.
    if trans_n == 1 {
        scratch.keys_out.push(keys[scratch.trans_idx[0] as usize]);
    } else if trans_n > 1 {
        let mut trans_idx = std::mem::take(&mut scratch.trans_idx);
        if trans_any_grouped || trans_n <= RADIX_SMALL_THRESHOLD {
            if !trans_any_grouped && presort_subset_by_sequence(keys, &mut trans_idx, scratch) {
                scratch.trans_idx = trans_idx;
                return SortOutcome::FallbackIntrosort;
            }
            let trans_start = scratch.keys_out.len();
            for &idx in &trans_idx {
                scratch.keys_out.push(keys[idx as usize]);
            }
            introsort_by(&mut scratch.keys_out[trans_start..], &|a, b| {
                compare_transparent(a, b, group_levels)
            });
        } else if !sort_ungrouped_transparent_subset_append(keys, &mut trans_idx, scratch) {
            scratch.trans_idx = trans_idx;
            return SortOutcome::FallbackIntrosort;
        }
        scratch.trans_idx = trans_idx;
    }
    SortOutcome::WrittenToOut
}

/// Sorts `keys` by `compare_for_list` when `OptimizeStateChanges` is NOT set.
fn sort_general_non_state_to_out(
    keys: &[NativeSortKey],
    criteria: u32,
    scratch: &mut SortScratch,
) -> SortOutcome {
    let layer = (criteria & SORT_CRITERIA_SORTING_LAYER) != 0;
    let queue = (criteria & SORT_CRITERIA_RENDER_QUEUE) != 0;
    let back_to_front = (criteria & SORT_CRITERIA_BACK_TO_FRONT) != 0;
    let priority = (criteria & SORT_CRITERIA_RENDERER_PRIORITY) != 0;
    let quantized_ftb = !back_to_front && (criteria & SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK) != 0;
    let has_dist = back_to_front || quantized_ftb;
    let n = keys.len();

    let mut seq_strict = true;
    let mut prev_seq = keys[0].sequence;
    let k0 = &keys[0];
    let first_lo = if layer {
        ((i32_to_u32_asc(k0.sorting_layer) as u64) << 32)
            | (i32_to_u32_asc(k0.sorting_order) as u64)
    } else {
        0
    };
    let first_prio = if priority { k0.renderer_priority } else { 0 };
    let first_q = if queue { k0.queue } else { 0 };
    let first_d = if back_to_front {
        f32_to_u32_desc(k0.distance)
    } else if quantized_ftb {
        f32_to_u32_asc(k0.distance)
    } else {
        0
    };

    let mut d_layer = 0u64;
    let mut d_prio = 0u32;
    let mut d_q = 0u32;
    let mut d_dist = 0u32;
    for k in &keys[1..] {
        if layer {
            let lo = ((i32_to_u32_asc(k.sorting_layer) as u64) << 32)
                | (i32_to_u32_asc(k.sorting_order) as u64);
            d_layer |= lo ^ first_lo;
        }
        if priority {
            d_prio |= (k.renderer_priority ^ first_prio) as u32;
        }
        if queue {
            d_q |= (k.queue ^ first_q) as u32;
        }
        if has_dist {
            let d = if back_to_front {
                f32_to_u32_desc(k.distance)
            } else {
                f32_to_u32_asc(k.distance)
            };
            d_dist |= d ^ first_d;
        }
        if k.sequence <= prev_seq {
            seq_strict = false;
        }
        prev_seq = k.sequence;
    }

    if d_layer == 0 && d_prio == 0 && d_q == 0 && d_dist == 0 && seq_strict {
        return SortOutcome::AlreadySorted;
    }

    if !seq_strict {
        if presort_indices_by_sequence(keys, scratch) {
            return SortOutcome::FallbackIntrosort;
        }
    } else {
        scratch.idx_a.clear();
        scratch.idx_a.reserve(n);
        for i in 0..n {
            scratch.idx_a.push(i as u32);
        }
    }

    let mut indices = std::mem::take(&mut scratch.idx_a);

    // Stage 1: if all three groups (layer, prio+queue, dist) vary, sort by dist (32-bit) first.
    let need_dist_pass = d_dist != 0;
    let need_pq_pass = d_prio != 0 || d_q != 0;
    let need_layer_pass = d_layer != 0;

    if !need_layer_pass && d_prio == 0 && d_q == 0 && need_dist_pass {
        // Pure 32-bit distance sort (`Key32Idx`).
        let in_b = build_and_radix_sort_key32(&indices, scratch, |idx| {
            if back_to_front {
                f32_to_u32_desc(keys[idx as usize].distance)
            } else {
                f32_to_u32_asc(keys[idx as usize].distance)
            }
        });
        scratch.keys_out.clear();
        append_key32_to_out(keys, scratch, n, in_b);
        scratch.idx_a = indices;
        return SortOutcome::WrittenToOut;
    }

    if !need_layer_pass && d_prio == 0 && (d_q != 0 || need_dist_pass) {
        // `(queue << 32) | dist` fits in a single `Key64Idx`.
        let in_b = build_and_radix_sort_key64(&indices, scratch, |idx| {
            let k = &keys[idx as usize];
            let q = if queue {
                i32_to_u32_asc(k.queue) as u64
            } else {
                0
            };
            let d = if back_to_front {
                f32_to_u32_desc(k.distance) as u64
            } else if quantized_ftb {
                f32_to_u32_asc(k.distance) as u64
            } else {
                0
            };
            (q << 32) | d
        });
        scratch.keys_out.clear();
        append_key64_to_out(keys, scratch, n, in_b);
        scratch.idx_a = indices;
        return SortOutcome::WrittenToOut;
    }

    // General path (handles any combination of layer, priority, queue, distance):
    // Sort by dist first if needed, then by `(layer_order, priority_queue)` via `Key128Idx`.
    if need_dist_pass {
        let in_b = build_and_radix_sort_key32(&indices, scratch, |idx| {
            if back_to_front {
                f32_to_u32_desc(keys[idx as usize].distance)
            } else {
                f32_to_u32_asc(keys[idx as usize].distance)
            }
        });
        let res = if in_b {
            &scratch.key32_b[..n]
        } else {
            &scratch.key32_a[..n]
        };
        for (dst, item) in indices.iter_mut().zip(res.iter()) {
            *dst = item.idx;
        }
    }

    if need_layer_pass || need_pq_pass {
        let in_b = build_and_radix_sort_key128(&indices, scratch, |idx| {
            let k = &keys[idx as usize];
            let lo = (if priority {
                (i32_to_u32_asc(k.renderer_priority) as u64) << 32
            } else {
                0
            }) | (if queue {
                i32_to_u32_asc(k.queue) as u64
            } else {
                0
            });
            let hi = if layer {
                ((i32_to_u32_asc(k.sorting_layer) as u64) << 32)
                    | (i32_to_u32_asc(k.sorting_order) as u64)
            } else {
                0
            };
            (lo, hi)
        });
        scratch.keys_out.clear();
        append_key128_to_out(keys, scratch, n, in_b);
    } else {
        gather_keys_by_indices(keys, &indices, &mut scratch.keys_out);
    }

    scratch.idx_a = indices;
    SortOutcome::WrittenToOut
}

/// Sorts `keys` by ascending `sequence` (used for `SORT_CRITERIA_NONE` in `emit_sorted_segments`),
/// swapping `keys` with `scratch.keys_out` to avoid a copy-back.
fn sort_by_sequence_vec(keys: &mut Vec<NativeSortKey>, scratch: &mut SortScratch) {
    let n = keys.len();
    if n <= 1 {
        return;
    }
    let mut sorted = true;
    let mut prev = keys[0].sequence;
    for k in &keys[1..] {
        if k.sequence < prev {
            sorted = false;
            break;
        }
        prev = k.sequence;
    }
    if sorted {
        return;
    }
    if n <= RADIX_SMALL_THRESHOLD || n > u32::MAX as usize {
        keys.sort_unstable_by_key(|k| k.sequence);
        return;
    }
    let _ = presort_indices_by_sequence(keys, scratch);
    gather_keys_by_indices(keys, &scratch.idx_a[..n], &mut scratch.keys_out);
    std::mem::swap(keys, &mut scratch.keys_out);
}

/// Core sorter dispatching into zero-alloc radix/MSD paths (returning `true` when sorted output
/// was written into `scratch.keys_out`, or `false` when `keys` was already sorted or sorted in place).
fn sort_keys_core(
    keys: &mut [NativeSortKey],
    group_levels: &[NativeSortLevel],
    criteria: u32,
    scratch: &mut SortScratch,
) -> bool {
    let n = keys.len();
    if n <= 1 || criteria == SORT_CRITERIA_NONE {
        return false;
    }
    if n <= RADIX_SMALL_THRESHOLD || n > u32::MAX as usize {
        sort_keys_introsort(keys, group_levels, criteria);
        return false;
    }
    let outcome = if (criteria & SORT_MODE_BUILTIN_CAMERA) != 0 {
        sort_builtin_camera_to_out(keys, criteria, group_levels, scratch)
    } else {
        let layer = (criteria & SORT_CRITERIA_SORTING_LAYER) != 0;
        let queue = (criteria & SORT_CRITERIA_RENDER_QUEUE) != 0;
        let back_to_front = (criteria & SORT_CRITERIA_BACK_TO_FRONT) != 0;
        let priority = (criteria & SORT_CRITERIA_RENDERER_PRIORITY) != 0;
        let optimize_state =
            !back_to_front && (criteria & SORT_CRITERIA_OPTIMIZE_STATE_CHANGES) != 0;

        if optimize_state && !priority {
            sort_opaque_state_to_out(keys, scratch)
        } else if back_to_front && layer && queue && !priority {
            let gl_len = group_levels.len();
            let any_grouped = gl_len > 0
                && keys
                    .iter()
                    .any(|k| k.group_level_count > 0 && (k.group_level_start as usize) < gl_len);
            if any_grouped {
                SortOutcome::FallbackIntrosort
            } else {
                scratch.idx_a.clear();
                scratch.idx_a.reserve(n);
                for i in 0..n {
                    scratch.idx_a.push(i as u32);
                }
                let mut all_idx = std::mem::take(&mut scratch.idx_a);
                scratch.keys_out.clear();
                let ok = sort_ungrouped_transparent_subset_append(keys, &mut all_idx, scratch);
                scratch.idx_a = all_idx;
                if ok {
                    SortOutcome::WrittenToOut
                } else {
                    SortOutcome::FallbackIntrosort
                }
            }
        } else if optimize_state {
            sort_optimize_state_list_to_out(keys, criteria, scratch)
        } else {
            sort_general_non_state_to_out(keys, criteria, scratch)
        }
    };

    match outcome {
        SortOutcome::WrittenToOut => true,
        SortOutcome::AlreadySorted => false,
        SortOutcome::FallbackIntrosort => {
            sort_keys_introsort(keys, group_levels, criteria);
            false
        }
    }
}

/// Reference introsort dispatch (used for small slices `<= RADIX_SMALL_THRESHOLD`, grouped
/// transparent hierarchies, and unit-test equivalence verification).
fn sort_keys_introsort(
    keys: &mut [NativeSortKey],
    group_levels: &[NativeSortLevel],
    criteria: u32,
) {
    if keys.len() <= 1 || criteria == SORT_CRITERIA_NONE {
        return;
    }
    if (criteria & SORT_MODE_BUILTIN_CAMERA) != 0 {
        introsort_by(keys, &|a, b| {
            compare_builtin_camera(a, b, criteria, group_levels)
        });
        return;
    }
    let layer = (criteria & SORT_CRITERIA_SORTING_LAYER) != 0;
    let queue = (criteria & SORT_CRITERIA_RENDER_QUEUE) != 0;
    let back_to_front = (criteria & SORT_CRITERIA_BACK_TO_FRONT) != 0;
    let priority = (criteria & SORT_CRITERIA_RENDERER_PRIORITY) != 0;
    let optimize_state = !back_to_front && (criteria & SORT_CRITERIA_OPTIMIZE_STATE_CHANGES) != 0;

    if optimize_state && !priority {
        introsort_by(keys, &NativeSortKey::cmp_opaque_state);
        return;
    }
    if back_to_front && layer && queue && !priority {
        introsort_by(keys, &|a, b| compare_transparent(a, b, group_levels));
        return;
    }
    introsort_by(keys, &|a, b| compare_for_list(a, b, criteria, group_levels));
}

/// Sorts a `Vec<NativeSortKey>` using `scratch` with zero copy-back via `std::mem::swap`.
fn sort_keys_vec_with_scratch(
    keys: &mut Vec<NativeSortKey>,
    group_levels: &[NativeSortLevel],
    criteria: u32,
    scratch: &mut SortScratch,
) {
    if sort_keys_core(keys.as_mut_slice(), group_levels, criteria, scratch) {
        std::mem::swap(keys, &mut scratch.keys_out);
    }
}

/// Sorts `keys` in place under `criteria` (any Unity `SortingCriteria` bitmask or
/// `SORT_MODE_BUILTIN_CAMERA`) using `group_levels` for `SortingGroup` hierarchies.
pub fn sort_keys_in_place(
    keys: &mut [NativeSortKey],
    group_levels: &[NativeSortLevel],
    criteria: u32,
) {
    if keys.len() <= 1 || criteria == SORT_CRITERIA_NONE {
        return;
    }
    TLS_SORT_SCRATCH.with(|cell| {
        let mut scratch = cell.borrow_mut();
        if sort_keys_core(keys, group_levels, criteria, &mut scratch) {
            keys.copy_from_slice(&scratch.keys_out[..keys.len()]);
        }
    });
}

// ---------------------------------------------------------------------------
// DrawTable storage & emission
// ---------------------------------------------------------------------------

/// Native SoA draw table and reusable scratch buffers owned by [`RenderWorld`].
#[derive(Default)]
pub struct DrawTable {
    pub stamp: u32,
    pub slots: Vec<DrawSlotMeta>,
    pub entries: Vec<NativeDrawEntry>,
    pub slot_lighting: Vec<NativeSlotLighting>,
    pub vis_scratch: Vec<u32>,
    pub new_vis_scratch: Vec<u32>,
    pub uncached_scratch: Vec<u32>,
    pub fallback_scratch: Vec<u32>,
    pub sort_keys: Vec<NativeSortKey>,
    pub fallback_group_levels: Vec<NativeSortLevel>,
    pub stream_bytes: Vec<u8>,
    pub segments: Vec<NativeEmitSegment>,
    pub used_materials: Vec<u64>,
    pub used_meshes: Vec<u64>,
    pub used_mat_slots: Vec<u32>,
    used_mat_slot_marks: Vec<u32>,
    used_mat_slot_gen: u32,
    /// Scratch buffer for lightmap STs when emitting lightmapped auto-instanced batches.
    instanced_lm_st_scratch: Vec<[f32; 4]>,
}

// SAFETY: `DrawTable` lives inside `RenderWorld` behind its global `Mutex` and is only accessed
// on the main thread (or synchronized test threads).
unsafe impl Send for DrawTable {}

impl DrawTable {
    /// Resets cached entries for a new structural stamp without freeing backing capacities.
    pub fn reset(&mut self, stamp: u32) {
        self.stamp = stamp;
        self.entries.clear();
        self.slot_lighting.clear();
        if stamp == 0 {
            self.slots.clear();
        }
    }

    /// Invalidates a single renderer slot (called on `RendererTable::remove`).
    #[inline]
    pub fn invalidate_slot(&mut self, slot: usize) {
        if let Some(meta) = self.slots.get_mut(slot) {
            meta.stamp = 0;
            meta.kind = DRAW_SLOT_UNCACHED;
            meta.entry_count = 0;
            meta.lighting_index = -1;
            meta.model_header = ptr::null_mut();
        }
    }

    /// Scrubs references to a transform hierarchy header that is about to be destroyed.
    pub fn scrub_transform_header(&mut self, header: *mut TransformHierarchyHeader) {
        for meta in &mut self.slots {
            if meta.model_header == header {
                meta.stamp = 0;
                meta.kind = DRAW_SLOT_UNCACHED;
                meta.entry_count = 0;
                meta.lighting_index = -1;
                meta.model_header = ptr::null_mut();
            }
        }
    }

    /// Clears all cached slots and entries (called on `RendererTable::compact` / `reset_all`).
    pub fn clear_all(&mut self) {
        self.stamp = 0;
        self.slots.clear();
        self.entries.clear();
        self.slot_lighting.clear();
        self.sort_keys.clear();
        self.fallback_group_levels.clear();
        self.stream_bytes.clear();
        self.segments.clear();
        self.used_materials.clear();
        self.used_meshes.clear();
        self.used_mat_slots.clear();
    }

    /// Updates the GPU material handle across all cached entries referencing `material_slot`
    /// without invalidating the table.
    pub fn update_material_handle(&mut self, material_slot: u32, new_handle: u64) {
        for entry in &mut self.entries {
            if entry.material_slot == material_slot {
                entry.material_handle = new_handle;
            }
        }
    }

    /// Submits one native segment's pre-encoded `GfxStream` bytes directly to `unbound-runtime`
    /// via the registered direct stream sink (zero managed copy).
    pub fn submit_segment(&self, seg_idx: usize) -> bool {
        let Some(seg) = self.segments.get(seg_idx) else {
            return false;
        };
        if seg.fallback_index >= 0 {
            return false;
        }
        let start = seg.byte_offset as usize;
        let end = start.saturating_add(seg.byte_len as usize);
        if end > self.stream_bytes.len() {
            return false;
        }
        try_submit_direct_stream(&self.stream_bytes[start..end])
    }

    /// Stores one renderer slot's cached state, optional draw entries, and optional lighting
    /// sidecar, and optionally appends in-range entries to the active `sort_keys` scratch buffer.
    #[allow(clippy::too_many_arguments)]
    pub fn set_slot(
        &mut self,
        slot: u32,
        stamp: u32,
        kind: u8,
        model_header: *mut TransformHierarchyHeader,
        model_slot: u32,
        model_version: i32,
        entries: &[NativeDrawEntry],
        lighting: Option<&NativeSlotLighting>,
        append_keys: bool,
        range_low: i32,
        range_high: i32,
        use_queue: bool,
        dist_bucket_key: u32,
        exact_distance: f32,
        group_level_start: u32,
        group_level_count: u16,
        sequence: &mut i64,
    ) {
        if !model_header.is_null() {
            // SAFETY: `model_header` is live while registered by the caller; setting this bit
            // ensures `TransformWorld::destroy_hierarchy` scrubs `DrawTable` before freeing it.
            unsafe {
                (*model_header).flags |= HIERARCHY_FLAG_HAS_RENDER_LINK;
            }
        }
        let s = slot as usize;
        if s >= self.slots.len() {
            self.slots.resize(s + 1, DrawSlotMeta::default());
        }
        let first_entry = self.entries.len() as u32;
        let lighting_index = if kind == DRAW_SLOT_NATIVE
            && let Some(l) = lighting
            && (l.flags != 0 || l.wind_profile_id != 0)
        {
            let idx = self.slot_lighting.len() as i32;
            self.slot_lighting.push(*l);
            idx
        } else {
            -1
        };
        if kind == DRAW_SLOT_NATIVE && !entries.is_empty() {
            self.entries.extend_from_slice(entries);
            if append_keys {
                for (offset, e) in entries.iter().enumerate() {
                    if e.queue >= range_low && e.queue <= range_high {
                        let seq = *sequence;
                        *sequence += 1;
                        let qk = if use_queue { e.queue_key } else { 0x8000_0000 };
                        self.sort_keys.push(NativeSortKey {
                            high_key: e.high_key,
                            queue_dist: ((qk as u64) << 32) | (dist_bucket_key as u64),
                            variant_key: e.variant_key,
                            state_mat: e.state_mat,
                            mesh: e.mesh_handle,
                            sequence: seq,
                            shader_id: e.shader_id_key,
                            submesh_or_index_start: e.submesh_or_index_start,
                            index: (first_entry as i32) + (offset as i32),
                            renderer_priority: e.renderer_priority,
                            distance: exact_distance,
                            group_level_start,
                            queue: e.queue,
                            sorting_layer: e.sorting_layer,
                            sorting_order: e.sorting_order,
                            group_level_count,
                            sort_flags: if (e.flags & ENTRY_FLAG_HAS_GRAB_PASS) != 0 {
                                SORT_KEY_FLAG_GRAB_PASS
                            } else {
                                0
                            },
                        });
                    }
                }
            }
        }
        self.slots[s] = DrawSlotMeta {
            stamp,
            kind,
            entry_count: if kind == DRAW_SLOT_NATIVE {
                entries.len().min(u16::MAX as usize) as u16
            } else {
                0
            },
            first_entry,
            lighting_index,
            model_header,
            model_slot,
            model_version,
        };
    }

    #[inline]
    fn begin_used_mat_slot_tracking(&mut self) {
        self.used_mat_slots.clear();
        self.used_mat_slot_gen = self.used_mat_slot_gen.wrapping_add(1);
        if self.used_mat_slot_gen == 0 {
            self.used_mat_slot_marks.fill(0);
            self.used_mat_slot_gen = 1;
        }
    }

    #[inline]
    fn mark_used_mat_slot(&mut self, mat_slot: u32) {
        let idx = mat_slot as usize;
        if idx >= self.used_mat_slot_marks.len() {
            self.used_mat_slot_marks.resize(idx + 1, 0);
        }
        if self.used_mat_slot_marks[idx] != self.used_mat_slot_gen {
            self.used_mat_slot_marks[idx] = self.used_mat_slot_gen;
            self.used_mat_slots.push(mat_slot);
        }
    }

    #[inline]
    fn slot_lighting_for_entry(&self, entry: &NativeDrawEntry) -> Option<&NativeSlotLighting> {
        let s = entry.renderer_slot as usize;
        let meta = self.slots.get(s)?;
        if meta.lighting_index < 0 {
            None
        } else {
            self.slot_lighting.get(meta.lighting_index as usize)
        }
    }

    /// Refreshes a slot's cached world matrix directly from `TransformWorld` when its transform
    /// version has changed. Returns `false` if the hierarchy/node was released or destroyed.
    #[inline]
    unsafe fn refresh_slot_transform(&mut self, slot: usize, transform_measured: bool) -> bool {
        let meta = self.slots[slot];
        if meta.model_header.is_null() {
            return true;
        }
        // SAFETY: `model_header` points to a pinned `TransformHierarchyHeader` kept alive while
        // the renderer's transform exists; released headers keep `HIERARCHY_FLAG_RELEASED` set.
        unsafe {
            let header = &mut *meta.model_header;
            if (header.flags & (HIERARCHY_FLAG_RELEASED | HIERARCHY_FLAG_HAS_RECT)) != 0
                || meta.model_slot >= header.count
            {
                return false;
            }
            let tslot = meta.model_slot as usize;
            let nflags = *header.node_flags.add(tslot);
            if (nflags & NODE_FLAG_ALIVE) == 0 {
                return false;
            }
            if (nflags & NODE_FLAG_WORLD_DIRTY) != 0 {
                hierarchy::ensure_world(header, meta.model_slot, transform_measured);
            }
            let ver = *header.versions.add(tslot);
            if ver != meta.model_version {
                // Moving renderers that blend light probes or reflection probes must re-populate
                // their cached `NativeSlotLighting` at the new world position.
                if meta.lighting_index >= 0
                    && self
                        .slot_lighting
                        .get(meta.lighting_index as usize)
                        .is_some_and(|sl| (sl.flags & SLOT_LIGHT_USES_PROBE_BLENDING) != 0)
                {
                    return false;
                }
                let model = *header.local_to_world.add(tslot);
                let mirrored = determinant3(&model) < 0.0;
                self.slots[slot].model_version = ver;
                let start = meta.first_entry as usize;
                let end = start + meta.entry_count as usize;
                for entry in &mut self.entries[start..end] {
                    entry.model = model;
                    let key_mirrored =
                        if entry.sb_index_count > 0 && (entry.flags & ENTRY_FLAG_HAS_MODEL) == 0 {
                            false
                        } else {
                            mirrored
                        };
                    entry.state_mat =
                        (entry.state_mat & !(1u64 << 32)) | ((key_mirrored as u64) << 32);
                }
            }
        }
        true
    }
}

/// Emits sorted segments for `table_id` using `RenderWorld`'s renderer/light/sorting-group/string
/// tables, optionally submitting directly to `unbound-runtime` via the direct stream sink.
#[allow(clippy::too_many_arguments)]
fn emit_sorted_segments(
    rw: &mut RenderWorld,
    table_id: usize,
    params: &NativeShadowEmitParams,
    next_sequence: i64,
    out: &mut NativeShadowEmitResult,
) {
    let string_ids = rw.draw_string_ids;
    let per_object = params.per_object_data;
    let pass_mode = params.pass_mode;
    let is_builtin_forward = pass_mode == PASS_MODE_BUILTIN_FORWARD;
    let is_explicit_pass = pass_mode == PASS_MODE_EXPLICIT;

    let need_per_obj_lights = !is_builtin_forward
        && !is_explicit_pass
        && (per_object & (PER_OBJECT_LIGHT_DATA | PER_OBJECT_LIGHT_INDICES)) != 0;
    let need_lightmaps = (per_object & PER_OBJECT_LIGHTMAPS) != 0;
    let need_probes = (per_object & (PER_OBJECT_LIGHT_PROBE | PER_OBJECT_OCCLUSION_PROBE)) != 0;
    let need_reflections =
        (per_object & (PER_OBJECT_REFLECTION_PROBES | PER_OBJECT_REFLECTION_PROBE_DATA)) != 0;

    let dt = &mut rw.draw_tables[table_id];
    dt.stream_bytes.clear();
    dt.segments.clear();
    dt.used_materials.clear();
    dt.used_meshes.clear();
    dt.begin_used_mat_slot_tracking();

    let key_count = dt.sort_keys.len();
    if key_count == 0 {
        out.next_sequence = next_sequence;
        return;
    }

    let skip_sort = (params.sorting_criteria & SORT_FLAG_SKIP_SORT) != 0;
    let raw_criteria = params.sorting_criteria & !SORT_FLAG_SKIP_SORT;
    // Build effective sorting criteria (backwards-compatible when `sorting_criteria == 0`
    // and legacy `optimize_state != 0` was set).
    let criteria = if raw_criteria != 0 {
        raw_criteria
    } else if params.optimize_state != 0 {
        let mut c = SORT_CRITERIA_OPTIMIZE_STATE_CHANGES | SORT_CRITERIA_SORTING_LAYER;
        if params.use_queue != 0 {
            c |= SORT_CRITERIA_RENDER_QUEUE;
        }
        c
    } else {
        SORT_CRITERIA_NONE
    };

    if !skip_sort && key_count > 1 {
        if criteria == SORT_CRITERIA_NONE {
            // Preserve original collection order when native and fallback draws were collected separately.
            sort_by_sequence_vec(&mut dt.sort_keys, &mut rw.draw_sort_scratch);
        } else {
            let levels = if !dt.fallback_group_levels.is_empty() {
                dt.fallback_group_levels.as_slice()
            } else {
                rw.sorting_groups.levels.as_slice()
            };
            sort_keys_vec_with_scratch(
                &mut dt.sort_keys,
                levels,
                criteria,
                &mut rw.draw_sort_scratch,
            );
        }
    }

    let allow_auto_inst = params.allow_auto_instancing != 0 && !is_builtin_forward;
    let allow_static_coalesce = !is_builtin_forward;
    let srp_set_pass = params.srp_batcher_set_pass != 0;
    let default_rlm = params.default_rendering_layer_mask;
    let rlm_str_id = if params.rendering_layer_str_id != 0 {
        params.rendering_layer_str_id
    } else {
        string_ids.rendering_layer
    };

    // Check if `"unity_RenderingLayer"` string ID is still un-interned while any entry needs it.
    if rlm_str_id == 0 && !is_builtin_forward {
        for k in &dt.sort_keys {
            if k.index >= 0 {
                let e = &dt.entries[k.index as usize];
                if e.rendering_layer_mask != default_rlm {
                    out.needs_rlm_string_id = 1;
                    out.next_sequence = next_sequence;
                    return;
                }
            }
        }
    }

    let global_kw_bits = params.global_keyword_bits;
    let mut current_kw_bits = global_kw_bits;
    let mut last_used_mat = 0u64;
    let mut last_used_mesh = 0u64;
    let mut seg_open = false;
    let mut seg = NativeEmitSegment::default();
    let mut seg_prev_mat = 0u64;
    let mut seg_prev_pass = i32::MIN;
    let mut seg_prev_srp = 0u64;
    let mut seg_prev_props: Option<(usize, usize)> = None;

    // Cache last resolved per-object lights for multi-submesh renderers.
    let mut cached_light_slot = u32::MAX;
    let mut cached_light_val = ResolvedObjectLights::default();

    let mut i = 0usize;
    while i < key_count {
        let key = rw.draw_tables[table_id].sort_keys[i];
        if key.index < 0 {
            if seg_open {
                // Restore global keywords before handing control to a fallback draw.
                emit_keyword_diff(
                    &mut rw.draw_tables[table_id].stream_bytes,
                    &string_ids.kw_ids,
                    &mut current_kw_bits,
                    global_kw_bits,
                );
                seg.byte_len =
                    (rw.draw_tables[table_id].stream_bytes.len() as u32) - seg.byte_offset;
                rw.draw_tables[table_id].segments.push(seg);
                seg_open = false;
                seg_prev_props = None;
            }
            rw.draw_tables[table_id].segments.push(NativeEmitSegment {
                fallback_index: !key.index,
                ..Default::default()
            });
            i += 1;
            continue;
        }

        if !seg_open {
            seg_open = true;
            current_kw_bits = global_kw_bits;
            seg_prev_props = None;
            seg = NativeEmitSegment {
                byte_offset: rw.draw_tables[table_id].stream_bytes.len() as u32,
                byte_len: 0,
                fallback_index: -1,
                draw_commands: 0,
                draws: 0,
                internal_set_passes: 0,
                triangles: 0,
                vertices: 0,
                first_material: 0,
                first_pass_count: 0,
                last_pass_count: 0,
                first_srp_key: 0,
                last_material: 0,
                last_srp_key: 0,
            };
        }

        let head = rw.draw_tables[table_id].entries[key.index as usize];
        let head_mat = head.material_handle;
        let head_mesh = head.mesh_handle;
        let head_rlm = head.rendering_layer_mask;
        let head_mirrored = ((key.state_mat >> 32) & 1) != 0;
        let head_lighting = rw.draw_tables[table_id]
            .slot_lighting_for_entry(&head)
            .copied();
        let head_wind_profile_id = head_lighting.as_ref().map_or(0, |sl| sl.wind_profile_id);

        let head_obj_lights = if need_per_obj_lights {
            if head.renderer_slot == cached_light_slot {
                cached_light_val
            } else {
                let resolved = rw.per_object_lights.resolve_for_slot(
                    &rw.renderers,
                    head.renderer_slot as usize,
                    need_lightmaps,
                );
                cached_light_slot = head.renderer_slot;
                cached_light_val = resolved;
                resolved
            }
        } else {
            ResolvedObjectLights::default()
        };

        // Compute draw-scoped keyword bits for this draw.
        let mut target_kw_bits = global_kw_bits;
        if let Some(ref sl) = head_lighting {
            if need_lightmaps && (sl.flags & SLOT_LIGHT_HAS_LIGHTMAP) != 0 {
                target_kw_bits |= sl.keyword_bits;
            }
        }
        if is_builtin_forward
            && rw.builtin_lights.screen_shadows
            && (head.flags & ENTRY_FLAG_IS_LIT) != 0
            && (head.flags & ENTRY_FLAG_RECEIVES_SHADOWS) != 0
        {
            target_kw_bits |= KW_BIT_SHADOWS_SCREEN;
        }

        let head_lightmapped = need_lightmaps
            && head_lighting
                .as_ref()
                .is_some_and(|sl| (sl.flags & SLOT_LIGHT_HAS_LIGHTMAP) != 0);
        let head_lm_idx = if head_lightmapped {
            head_lighting.as_ref().map_or(-1, |sl| sl.lightmap_index)
        } else {
            -1
        };
        let head_baked_static_st = head_lighting
            .as_ref()
            .is_some_and(|sl| (sl.flags & SLOT_LIGHT_BAKED_STATIC_ST) != 0);

        let mut draw_mode = 0u32;
        let mut total_tris = head.triangles;
        let mut total_verts = head.vertices;
        let mut batch_len = 1usize;

        let draw_pass = if is_explicit_pass {
            head.explicit_pass
        } else if is_builtin_forward {
            GFX_FORWARD_PASSES
        } else {
            GFX_TAGGED_PASSES
        };

        // -----------------------------------------------------------------
        // Built-in ForwardBase + ForwardAdd path
        // -----------------------------------------------------------------
        if is_builtin_forward {
            let is_lit = (head.flags & ENTRY_FLAG_IS_LIT) != 0;
            let (pixel_fade, vertex_fade) = if is_lit && !rw.builtin_lights.lights.is_empty() {
                rw.builtin_lights
                    .classify_for_slot(&rw.renderers, head.renderer_slot as usize)
            } else {
                rw.builtin_lights.pixel_indices.clear();
                rw.builtin_lights.vertex_indices.clear();
                rw.builtin_lights.spherical_indices.clear();
                (1.0, 1.0)
            };
            let has_vertex = !rw.builtin_lights.vertex_indices.is_empty();
            if has_vertex {
                target_kw_bits |= KW_BIT_VERTEXLIGHT_ON;
            }
            let has_spherical = !rw.builtin_lights.spherical_indices.is_empty();

            let head_wind_props = rw.wind_profiles.props_for(head_wind_profile_id);
            let dt = &mut rw.draw_tables[table_id];
            emit_keyword_diff(
                &mut dt.stream_bytes,
                &string_ids.kw_ids,
                &mut current_kw_bits,
                target_kw_bits,
            );
            let model = if (head.flags & ENTRY_FLAG_HAS_MODEL) != 0 {
                &head.model
            } else {
                &IDENTITY_MATRIX
            };
            let builtin_sh = if has_spherical {
                Some(compute_builtin_spherical_sh(
                    &rw.builtin_lights,
                    &rw.renderers,
                    head.renderer_slot as usize,
                ))
            } else {
                None
            };
            encode_draw_ex(
                &mut dt.stream_bytes,
                head_mesh,
                head.submesh,
                head_mat,
                draw_pass,
                model,
                &string_ids,
                0, // Built-in RP does not attach per-renderer unity_RenderingLayer
                0,
                0,
                None,
                head_lighting.as_ref(),
                need_lightmaps,
                need_probes,
                need_reflections,
                false,
                if has_vertex {
                    Some((&rw.builtin_lights, pixel_fade, vertex_fade))
                } else {
                    None
                },
                builtin_sh.as_ref(),
                head_wind_props,
                &mut seg_prev_props,
            );
            record_draw_stats(
                &mut seg,
                &mut seg_prev_mat,
                &mut seg_prev_pass,
                &mut seg_prev_srp,
                head_mat,
                head.pass_count,
                total_tris,
                total_verts,
                0,
            );

            // Emit ForwardAdd draws for each pixel light reaching this object.
            if is_lit && head.forward_add_pass >= 0 && !rw.builtin_lights.pixel_indices.is_empty() {
                // Restore base-pass draw keywords before ForwardAdd passes.
                emit_keyword_diff(
                    &mut dt.stream_bytes,
                    &string_ids.kw_ids,
                    &mut current_kw_bits,
                    global_kw_bits,
                );
                let pixel_count = rw.builtin_lights.pixel_indices.len();
                for p in 0..pixel_count {
                    let bl_idx = rw.builtin_lights.pixel_indices[p];
                    let bl = &rw.builtin_lights.lights[bl_idx];
                    let scale = if p + 1 == pixel_count {
                        pixel_fade
                    } else {
                        1.0
                    };
                    let kw_id = string_ids
                        .kw_add_light
                        .get(bl.kw_kind as usize)
                        .copied()
                        .unwrap_or(0);
                    let already_global = ((global_kw_bits >> (16 + bl.kw_kind as u32)) & 1) != 0;
                    if kw_id != 0 && !already_global {
                        encode_keyword(&mut dt.stream_bytes, kw_id, true);
                    }
                    encode_builtin_forward_add_draw(
                        &mut dt.stream_bytes,
                        head_mesh,
                        head.submesh,
                        head_mat,
                        head.forward_add_pass,
                        model,
                        bl,
                        scale,
                        &string_ids,
                        head_wind_props,
                    );
                    seg_prev_props = None;
                    if kw_id != 0 && !already_global {
                        encode_keyword(&mut dt.stream_bytes, kw_id, false);
                    }
                    // Each ForwardAdd light pass uses a distinct pass/light state (matches `RenderStats.NextDrawLight`).
                    seg_prev_pass = i32::MIN + 1;
                    record_draw_stats(
                        &mut seg,
                        &mut seg_prev_mat,
                        &mut seg_prev_pass,
                        &mut seg_prev_srp,
                        head_mat,
                        1,
                        head.triangles,
                        head.vertices,
                        0,
                    );
                    // Force the next ForwardBase draw on the same material to count a SetPass change.
                    seg_prev_pass = i32::MIN + 1;
                }
            }

            if head_mat != last_used_mat {
                dt.used_materials.push(head_mat);
                last_used_mat = head_mat;
            }
            if head_mesh != last_used_mesh {
                dt.used_meshes.push(head_mesh);
                last_used_mesh = head_mesh;
            }
            if head.pass_count > 0 {
                dt.mark_used_mat_slot(head.material_slot);
            }
            i += 1;
            continue;
        }

        // -----------------------------------------------------------------
        // Path 1: Coalesce consecutive contiguous static-batched draws.
        // -----------------------------------------------------------------
        let can_static_head = allow_static_coalesce
            && head.sb_index_count > 0
            && i + 1 < key_count
            && (!head_lightmapped || head_baked_static_st);
        if can_static_head {
            let mut batch_count = head.sb_index_count;
            let batch_start = head.sb_index_start;
            for j in (i + 1)..key_count {
                let nk = rw.draw_tables[table_id].sort_keys[j];
                if nk.index < 0 {
                    break;
                }
                let next = rw.draw_tables[table_id].entries[nk.index as usize];
                if next.material_handle != head_mat
                    || next.mesh_handle != head_mesh
                    || next.sb_index_count == 0
                    || next.sb_index_start != batch_start + batch_count
                    || next.rendering_layer_mask != head_rlm
                    || next.static_batch_root_id != head.static_batch_root_id
                    || (is_explicit_pass && next.explicit_pass != head.explicit_pass)
                {
                    break;
                }
                let next_lighting = rw.draw_tables[table_id]
                    .slot_lighting_for_entry(&next)
                    .copied();
                if !lighting_compatible_for_batch(
                    head_lighting.as_ref(),
                    next_lighting.as_ref(),
                    need_lightmaps,
                    need_probes,
                    need_reflections,
                    true,
                ) {
                    break;
                }
                if need_per_obj_lights {
                    let next_lights = if next.renderer_slot == cached_light_slot {
                        cached_light_val
                    } else {
                        let r = rw.per_object_lights.resolve_for_slot(
                            &rw.renderers,
                            next.renderer_slot as usize,
                            need_lightmaps,
                        );
                        cached_light_slot = next.renderer_slot;
                        cached_light_val = r;
                        r
                    };
                    if !head_obj_lights.same_bits(&next_lights) {
                        break;
                    }
                }
                batch_count += next.sb_index_count;
                total_tris += next.triangles;
                total_verts += next.vertices;
                batch_len += 1;
            }
            if batch_len >= 2 {
                let head_wind_props = rw.wind_profiles.props_for(head_wind_profile_id);
                let dt = &mut rw.draw_tables[table_id];
                emit_keyword_diff(
                    &mut dt.stream_bytes,
                    &string_ids.kw_ids,
                    &mut current_kw_bits,
                    target_kw_bits,
                );
                encode_draw_index_range(&mut dt.stream_bytes, batch_start, batch_count, 0);
                let model = if (head.flags & ENTRY_FLAG_HAS_MODEL) != 0 {
                    &head.model
                } else {
                    &IDENTITY_MATRIX
                };
                encode_draw_ex(
                    &mut dt.stream_bytes,
                    head_mesh,
                    head.submesh,
                    head_mat,
                    draw_pass,
                    model,
                    &string_ids,
                    head_rlm,
                    default_rlm,
                    rlm_str_id,
                    if need_per_obj_lights {
                        Some(&head_obj_lights)
                    } else {
                        None
                    },
                    head_lighting.as_ref(),
                    need_lightmaps,
                    need_probes,
                    need_reflections,
                    false,
                    None,
                    None,
                    head_wind_props,
                    &mut seg_prev_props,
                );
            }
        }

        // -----------------------------------------------------------------
        // Path 2: Auto-instance consecutive compatible non-static-batched MeshRenderers.
        // -----------------------------------------------------------------
        if batch_len == 1
            && allow_auto_inst
            && (head.flags & ENTRY_FLAG_IS_STATIC_BATCHED) == 0
            && head.sb_index_count == 0
            && (head.flags & ENTRY_FLAG_AUTO_INSTANCING) != 0
            && i + 1 < key_count
        {
            let max_end = key_count.min(i + MAX_GPU_INSTANCES_PER_BATCH);
            if head_lightmapped {
                rw.draw_tables[table_id].instanced_lm_st_scratch.clear();
                let st = head_lighting
                    .as_ref()
                    .map_or(DEFAULT_TEX_ST, |sl| sl.lightmap_st);
                rw.draw_tables[table_id].instanced_lm_st_scratch.push(st);
            }
            for j in (i + 1)..max_end {
                let nk = rw.draw_tables[table_id].sort_keys[j];
                if nk.index < 0 {
                    break;
                }
                let next = rw.draw_tables[table_id].entries[nk.index as usize];
                if next.material_handle != head_mat
                    || next.mesh_handle != head_mesh
                    || next.submesh != head.submesh
                    || (next.flags & ENTRY_FLAG_IS_STATIC_BATCHED) != 0
                    || next.sb_index_count != 0
                    || (((nk.state_mat >> 32) & 1) != 0) != head_mirrored
                    || next.rendering_layer_mask != head_rlm
                    || (is_explicit_pass && next.explicit_pass != head.explicit_pass)
                {
                    break;
                }
                let next_lighting = rw.draw_tables[table_id]
                    .slot_lighting_for_entry(&next)
                    .copied();
                if !lighting_compatible_for_batch(
                    head_lighting.as_ref(),
                    next_lighting.as_ref(),
                    need_lightmaps,
                    need_probes,
                    need_reflections,
                    false,
                ) {
                    break;
                }
                if need_per_obj_lights {
                    let next_lights = if next.renderer_slot == cached_light_slot {
                        cached_light_val
                    } else {
                        let r = rw.per_object_lights.resolve_for_slot(
                            &rw.renderers,
                            next.renderer_slot as usize,
                            need_lightmaps,
                        );
                        cached_light_slot = next.renderer_slot;
                        cached_light_val = r;
                        r
                    };
                    if !head_obj_lights.same_bits(&next_lights) {
                        break;
                    }
                }
                if head_lightmapped {
                    let st = next_lighting
                        .as_ref()
                        .map_or(DEFAULT_TEX_ST, |sl| sl.lightmap_st);
                    rw.draw_tables[table_id].instanced_lm_st_scratch.push(st);
                }
                total_tris += next.triangles;
                total_verts += next.vertices;
                batch_len += 1;
            }
            if batch_len >= 2 {
                draw_mode = 1;
                let head_wind_props = rw.wind_profiles.props_for(head_wind_profile_id);
                let dt = &mut rw.draw_tables[table_id];
                emit_keyword_diff(
                    &mut dt.stream_bytes,
                    &string_ids.kw_ids,
                    &mut current_kw_bits,
                    target_kw_bits,
                );
                let lm_sts = if head_lightmapped && head_lm_idx >= 0 {
                    dt.instanced_lm_st_scratch.as_slice()
                } else {
                    &[]
                };
                encode_instanced_batch_models(
                    &mut dt.stream_bytes,
                    &dt.entries,
                    &dt.sort_keys[i..i + batch_len],
                    lm_sts,
                );
                let model = if (head.flags & ENTRY_FLAG_HAS_MODEL) != 0 {
                    &head.model
                } else {
                    &IDENTITY_MATRIX
                };
                encode_draw_ex(
                    &mut dt.stream_bytes,
                    head_mesh,
                    head.submesh,
                    head_mat,
                    draw_pass,
                    model,
                    &string_ids,
                    head_rlm,
                    default_rlm,
                    rlm_str_id,
                    if need_per_obj_lights {
                        Some(&head_obj_lights)
                    } else {
                        None
                    },
                    head_lighting.as_ref(),
                    need_lightmaps,
                    need_probes,
                    need_reflections,
                    false,
                    None,
                    None,
                    head_wind_props,
                    &mut seg_prev_props,
                );
            }
        }

        // -----------------------------------------------------------------
        // Path 3: Single draw.
        // -----------------------------------------------------------------
        if batch_len == 1 {
            let head_wind_props = rw.wind_profiles.props_for(head_wind_profile_id);
            let dt = &mut rw.draw_tables[table_id];
            emit_keyword_diff(
                &mut dt.stream_bytes,
                &string_ids.kw_ids,
                &mut current_kw_bits,
                target_kw_bits,
            );
            let model = if (head.flags & ENTRY_FLAG_HAS_MODEL) != 0 {
                &head.model
            } else {
                &IDENTITY_MATRIX
            };
            encode_draw_ex(
                &mut dt.stream_bytes,
                head_mesh,
                head.submesh,
                head_mat,
                draw_pass,
                model,
                &string_ids,
                head_rlm,
                default_rlm,
                rlm_str_id,
                if need_per_obj_lights {
                    Some(&head_obj_lights)
                } else {
                    None
                },
                head_lighting.as_ref(),
                need_lightmaps,
                need_probes,
                need_reflections,
                false,
                None,
                None,
                head_wind_props,
                &mut seg_prev_props,
            );
        }

        let dt = &mut rw.draw_tables[table_id];
        // Deduplicate emitted handles for `GfxStream` pending sets and profiler tracking.
        if head_mat != last_used_mat {
            dt.used_materials.push(head_mat);
            last_used_mat = head_mat;
        }
        if head_mesh != last_used_mesh {
            dt.used_meshes.push(head_mesh);
            last_used_mesh = head_mesh;
        }
        if head.pass_count > 0 {
            dt.mark_used_mat_slot(head.material_slot);
        }

        // Exact RenderStats tracking matching `RenderStats.DrawFast`.
        let srp_key = if srp_set_pass {
            mix_srp_set_pass_key(key.variant_key, head_mirrored, draw_mode)
        } else {
            0
        };
        record_draw_stats(
            &mut seg,
            &mut seg_prev_mat,
            &mut seg_prev_pass,
            &mut seg_prev_srp,
            head_mat,
            head.pass_count,
            total_tris,
            total_verts,
            srp_key,
        );

        i += batch_len;
    }

    let dt = &mut rw.draw_tables[table_id];
    if seg_open {
        emit_keyword_diff(
            &mut dt.stream_bytes,
            &string_ids.kw_ids,
            &mut current_kw_bits,
            global_kw_bits,
        );
        seg.byte_len = (dt.stream_bytes.len() as u32) - seg.byte_offset;
        dt.segments.push(seg);
    }

    // Direct Rust-to-Rust submission when requested, pure-native, and a direct sink is registered!
    let mut submitted_direct = 0u32;
    if params.direct_submit != 0
        && dt.segments.len() == 1
        && dt.segments[0].fallback_index < 0
        && !dt.stream_bytes.is_empty()
        && try_submit_direct_stream(&dt.stream_bytes)
    {
        submitted_direct = 1;
    }

    out.emitted_direct = 1;
    out.submitted_direct = submitted_direct;
    out.stream_bytes_len = dt.stream_bytes.len() as u32;
    out.stream_bytes_ptr = dt.stream_bytes.as_ptr();
    out.segment_count = dt.segments.len() as u32;
    out.segments_ptr = dt.segments.as_ptr();
    out.used_materials_count = dt.used_materials.len() as u32;
    out.used_materials_ptr = dt.used_materials.as_ptr();
    out.used_meshes_count = dt.used_meshes.len() as u32;
    out.used_meshes_ptr = dt.used_meshes.as_ptr();
    out.used_mat_slots_count = dt.used_mat_slots.len() as u32;
    out.used_mat_slots_ptr = dt.used_mat_slots.as_ptr();
    out.next_sequence = next_sequence;
}

#[inline]
#[allow(clippy::too_many_arguments)]
fn record_draw_stats(
    seg: &mut NativeEmitSegment,
    seg_prev_mat: &mut u64,
    seg_prev_pass: &mut i32,
    seg_prev_srp: &mut u64,
    head_mat: u64,
    passes: i32,
    total_tris: i64,
    total_verts: i64,
    srp_key: u64,
) {
    seg.draw_commands += 1;
    if passes > 0 {
        let p64 = passes as i64;
        if total_tris > 0 {
            seg.triangles += total_tris * p64;
        }
        if total_verts > 0 {
            seg.vertices += total_verts * p64;
        }
        seg.draws += p64;
        if seg.first_pass_count == 0 {
            seg.first_material = head_mat;
            seg.first_pass_count = passes;
            seg.first_srp_key = srp_key;
            if passes > 1 {
                *seg_prev_mat = head_mat;
                *seg_prev_pass = i32::MIN + 1; // SeveralPasses
                *seg_prev_srp = 0;
            } else {
                *seg_prev_mat = head_mat;
                *seg_prev_pass = GFX_TAGGED_PASSES;
                *seg_prev_srp = srp_key;
            }
        } else if passes > 1 {
            seg.internal_set_passes += p64;
            *seg_prev_mat = head_mat;
            *seg_prev_pass = i32::MIN + 1;
            *seg_prev_srp = 0;
        } else {
            let same_mat = head_mat == *seg_prev_mat
                && GFX_TAGGED_PASSES == *seg_prev_pass
                && (srp_key == 0 || srp_key == *seg_prev_srp);
            let same_srp =
                srp_key != 0 && srp_key == *seg_prev_srp && GFX_TAGGED_PASSES == *seg_prev_pass;
            if same_mat {
                // no SetPass change
            } else if same_srp {
                *seg_prev_mat = head_mat;
            } else {
                seg.internal_set_passes += 1;
                *seg_prev_mat = head_mat;
                *seg_prev_pass = GFX_TAGGED_PASSES;
                *seg_prev_srp = srp_key;
            }
        }
        seg.last_material = *seg_prev_mat;
        seg.last_pass_count = if *seg_prev_pass == i32::MIN + 1 { 2 } else { 1 };
        seg.last_srp_key = *seg_prev_srp;
    }
}

#[inline]
fn lighting_compatible_for_batch(
    head: Option<&NativeSlotLighting>,
    next: Option<&NativeSlotLighting>,
    need_lightmaps: bool,
    need_probes: bool,
    need_reflections: bool,
    static_batch: bool,
) -> bool {
    let head_wind = head.map_or(0, |a| a.wind_profile_id);
    let next_wind = next.map_or(0, |b| b.wind_profile_id);
    if head_wind != next_wind {
        return false;
    }
    match (head, next) {
        (None, None) => true,
        (Some(a), Some(b)) => {
            if need_lightmaps {
                let la = (a.flags & SLOT_LIGHT_HAS_LIGHTMAP) != 0;
                let lb = (b.flags & SLOT_LIGHT_HAS_LIGHTMAP) != 0;
                if la != lb {
                    return false;
                }
                if la {
                    if a.lightmap_index != b.lightmap_index
                        || a.keyword_bits != b.keyword_bits
                        || a.lightmap_color != b.lightmap_color
                        || a.lightmap_dir != b.lightmap_dir
                        || a.shadow_mask != b.shadow_mask
                    {
                        return false;
                    }
                    if static_batch && (b.flags & SLOT_LIGHT_BAKED_STATIC_ST) == 0 {
                        return false;
                    }
                }
            }
            if need_probes && !a.same_sh_and_occlusion(b) {
                return false;
            }
            if need_reflections && !a.same_reflection(b) {
                return false;
            }
            true
        }
        (Some(a), None) | (None, Some(a)) => {
            if need_lightmaps && (a.flags & SLOT_LIGHT_HAS_LIGHTMAP) != 0 {
                return false;
            }
            if need_probes
                && (a.flags & (SLOT_LIGHT_HAS_SH | SLOT_LIGHT_ZERO_SH | SLOT_LIGHT_HAS_OCCLUSION))
                    != 0
            {
                return false;
            }
            if need_reflections && (a.flags & SLOT_LIGHT_HAS_REFLECTION) != 0 {
                return false;
            }
            true
        }
    }
}

/// Computes `RenderSettings.ambientProbe` + spherical lights SH constants for Built-in ForwardBase,
/// matching `ForwardLights.WithSphericalLights` + `SphericalHarmonicsL2.AddDirectionalLight` +
/// `SphericalHarmonicsL2.ShaderConstants` bit-for-bit.
fn compute_builtin_spherical_sh(
    store: &BuiltinLightStore,
    renderers: &RendererTable,
    slot: usize,
) -> [[f32; 4]; 7] {
    const SH_C0: f32 = 0.282094806432724;
    const SH_C1: f32 = 0.48860251903533936;
    const SH_C2: f32 = 1.0925484895706177;
    const SH_C2Z: f32 = 0.946174681186676;
    const SH_C2Z_OFFSET: f32 = -0.3333333432674408;
    const SH_C2XY: f32 = 0.5462742447853088;
    // pi * 16 / 17 in single precision (matches `SphericalHarmonicsL2.DirectionalIrradianceScale`).
    const DIR_IRRADIANCE_SCALE: f32 = 2.9567930698394775;
    const NORM: [f32; 9] = [
        0.2820947766304016,
        -0.3257349729537964,
        0.3257349729537964,
        -0.3257349729537964,
        0.27313709259033203,
        -0.27313709259033203,
        0.07884789258241653,
        -0.27313709259033203,
        0.13656854629516602,
    ];

    let mut sh = store.ambient_sh;
    let center = [
        renderers.world_cx[slot],
        renderers.world_cy[slot],
        renderers.world_cz[slot],
    ];
    let mut coeffs = [[0.0f32; 9]; 3];
    for &(l_idx, share) in &store.spherical_indices {
        let bl = &store.lights[l_idx];
        let (dir, atten) = if bl.prepared.light_type == LIGHT_TYPE_DIRECTIONAL {
            ([-bl.forward[0], -bl.forward[1], -bl.forward[2]], 1.0f32)
        } else {
            let dx = bl.prepared.position[0] - center[0];
            let dy = bl.prepared.position[1] - center[1];
            let dz = bl.prepared.position[2] - center[2];
            let d2 = dx * dx + dy * dy + dz * dz;
            let len = d2.sqrt();
            let dir = if d2 > 1e-12 {
                [dx / len, dy / len, dz / len]
            } else {
                [0.0, 1.0, 0.0]
            };
            let d = len / bl.range.max(1e-4);
            let a = 1.0 / (1.0 + 25.0 * d * d);
            (dir, a)
        };
        // `ForwardLights.WithSphericalLights` calls `AddDirectionalLight(dir, c * atten, 0.5f)`,
        // where `scale = intensity * 2f = 1f`.
        let scale = share * atten;
        let col = [
            bl.color[0] * scale * DIR_IRRADIANCE_SCALE,
            bl.color[1] * scale * DIR_IRRADIANCE_SCALE,
            bl.color[2] * scale * DIR_IRRADIANCE_SCALE,
        ];
        let (x, y, z) = (dir[0], dir[1], dir[2]);
        let basis = [
            SH_C0,
            -y * SH_C1,
            z * SH_C1,
            -x * SH_C1,
            (x * y) * SH_C2,
            -(y * z) * SH_C2,
            (z * z + SH_C2Z_OFFSET) * SH_C2Z,
            -(x * z) * SH_C2,
            (x * x - y * y) * SH_C2XY,
        ];
        for ch in 0..3 {
            let c = col[ch];
            for b in 0..9 {
                coeffs[ch][b] += c * (basis[b] * NORM[b]);
            }
        }
    }
    // Fold accumulated L0/L1/L2 coefficients into Unity's `ShaderConstants` layout (`SHA`, `SHB`, `SHC`).
    for ch in 0..3 {
        sh[ch][0] += coeffs[ch][3];
        sh[ch][1] += coeffs[ch][1];
        sh[ch][2] += coeffs[ch][2];
        sh[ch][3] += coeffs[ch][0] - coeffs[ch][6];
        sh[3 + ch][0] += coeffs[ch][4];
        sh[3 + ch][1] += coeffs[ch][5];
        sh[3 + ch][2] += 3.0 * coeffs[ch][6];
        sh[3 + ch][3] += coeffs[ch][7];
        sh[6][ch] += coeffs[ch][8];
    }
    sh
}

/// Culls one shadow split, refreshes cached `TransformWorld` matrices, collects native sort keys,
/// and when pure-native immediately sorts, coalesces, and encodes (or direct-submits) binary
/// `GfxStream` commands.
pub unsafe fn cull_and_emit_shadow_split(
    rw: &mut RenderWorld,
    table_id: u32,
    cull_params: &ShadowSplitCullParams,
    emit_params: &NativeShadowEmitParams,
) -> NativeShadowEmitResult {
    let mut out = NativeShadowEmitResult {
        next_sequence: emit_params.sequence_start,
        ..Default::default()
    };

    let t_idx = (table_id as usize).min(MAX_DRAW_TABLES - 1);
    if t_idx >= rw.draw_tables.len() {
        rw.draw_tables.resize_with(t_idx + 1, DrawTable::default);
    }

    let live_cap = rw.renderers.flags.len().max(1);
    let (mut vis, mut new_vis) = {
        let dt = &mut rw.draw_tables[t_idx];
        (
            std::mem::take(&mut dt.vis_scratch),
            std::mem::take(&mut dt.new_vis_scratch),
        )
    };
    if vis.len() < live_cap {
        vis.resize(live_cap, 0);
    }
    if new_vis.len() < live_cap {
        new_vis.resize(live_cap, 0);
    }

    let counts = culling::cull_shadow_split(rw, cull_params, &mut vis, &mut new_vis);

    let vis_count = counts.visible_count as usize;
    let new_count = counts.newly_visible_count as usize;
    {
        let dt = &mut rw.draw_tables[t_idx];
        dt.vis_scratch = vis;
        dt.new_vis_scratch = new_vis;

        out.vis_count = vis_count as u32;
        out.newly_visible_count = new_count as u32;
        out.vis_ptr = dt.vis_scratch.as_ptr();
        out.newly_visible_ptr = dt.new_vis_scratch.as_ptr();

        dt.uncached_scratch.clear();
        dt.fallback_scratch.clear();
        dt.sort_keys.clear();
        dt.fallback_group_levels.clear();
    }

    // When any renderer became newly visible, caller must deliver `OnBecameVisible` callbacks
    // before reading transforms/materials (callbacks may mutate transforms or trigger nested renders).
    if new_count > 0 || vis_count == 0 {
        return out;
    }

    let stamp = emit_params.stamp;
    let range_low = emit_params.range_low;
    let range_high = emit_params.range_high;
    let use_queue = emit_params.use_queue != 0;
    let all_sort_layers = emit_params.all_sorting_layers != 0;
    let sort_layer_min = emit_params.sorting_layer_min as i32;
    let sort_layer_max = emit_params.sorting_layer_max as i32;
    let transform_measured = cull_params.transform_measured != 0;
    let seq_base = emit_params.sequence_start;
    const SLOT_SEQ_STRIDE: i64 = 1 << 16;
    const ZERO_DIST_KEY: u32 = 0x8000_0000;

    if !all_sort_layers && !rw.sorting_groups.is_empty() {
        rw.sorting_groups
            .prepare_for_camera([0.0; 3], [0.0, 0.0, 1.0], 0, transform_measured);
    }

    {
        let renderers = &rw.renderers;
        let sorting_groups = &rw.sorting_groups;
        let dt = &mut rw.draw_tables[t_idx];

        for idx in 0..vis_count {
            let slot = dt.vis_scratch[idx] as usize;
            if !all_sort_layers && slot < renderers.sorting_layer_values.len() {
                let own_layer = renderers.sorting_layer_values[slot] as i32;
                let gslot = renderers
                    .sorting_group_slots
                    .get(slot)
                    .copied()
                    .unwrap_or(-1);
                let eff_layer = sorting_groups.outermost_layer_value(gslot, own_layer);
                if eff_layer < sort_layer_min || eff_layer > sort_layer_max {
                    continue;
                }
            }
            if slot >= dt.slots.len() || dt.slots[slot].stamp != stamp {
                dt.uncached_scratch.push(slot as u32);
                continue;
            }
            match dt.slots[slot].kind {
                DRAW_SLOT_NATIVE => {
                    // SAFETY: `refresh_slot_transform` validates header released/count/alive flags.
                    if !unsafe { dt.refresh_slot_transform(slot, transform_measured) } {
                        dt.uncached_scratch.push(slot as u32);
                        continue;
                    }
                    let meta = dt.slots[slot];
                    let start = meta.first_entry as usize;
                    let end = start + meta.entry_count as usize;
                    let slot_seq = seq_base + (idx as i64) * SLOT_SEQ_STRIDE;
                    let mut entry_seq = 0i64;
                    for di in start..end {
                        let e = &dt.entries[di];
                        if e.queue >= range_low && e.queue <= range_high {
                            let seq = slot_seq + entry_seq;
                            entry_seq += 1;
                            let qk = if use_queue { e.queue_key } else { 0x8000_0000 };
                            dt.sort_keys.push(NativeSortKey {
                                high_key: e.high_key,
                                queue_dist: ((qk as u64) << 32) | (ZERO_DIST_KEY as u64),
                                variant_key: e.variant_key,
                                state_mat: e.state_mat,
                                mesh: e.mesh_handle,
                                sequence: seq,
                                shader_id: e.shader_id_key,
                                submesh_or_index_start: e.submesh_or_index_start,
                                index: di as i32,
                                renderer_priority: e.renderer_priority,
                                distance: 0.0,
                                group_level_start: 0,
                                queue: e.queue,
                                sorting_layer: e.sorting_layer,
                                sorting_order: e.sorting_order,
                                group_level_count: 0,
                                sort_flags: if (e.flags & ENTRY_FLAG_HAS_GRAB_PASS) != 0 {
                                    SORT_KEY_FLAG_GRAB_PASS
                                } else {
                                    0
                                },
                            });
                        }
                    }
                }
                DRAW_SLOT_SKIP => {}
                DRAW_SLOT_FALLBACK => {
                    dt.fallback_scratch.push(slot as u32);
                }
                _ => {
                    dt.uncached_scratch.push(slot as u32);
                }
            }
        }

        out.uncached_count = dt.uncached_scratch.len() as u32;
        out.uncached_ptr = dt.uncached_scratch.as_ptr();
        out.fallback_count = dt.fallback_scratch.len() as u32;
        out.fallback_ptr = dt.fallback_scratch.as_ptr();
        out.native_key_count = dt.sort_keys.len() as u32;
        out.next_sequence = seq_base + (vis_count as i64) * SLOT_SEQ_STRIDE;
    }

    if emit_params.can_direct_emit != 0
        && rw.draw_tables[t_idx].uncached_scratch.is_empty()
        && rw.draw_tables[t_idx].fallback_scratch.is_empty()
    {
        let next_seq = out.next_sequence;
        emit_sorted_segments(rw, t_idx, emit_params, next_seq, &mut out);
    }

    out
}

/// Filters camera-visible `RenderWorld` slots for a non-shadow 3D or Built-in RP pass, refreshes
/// moving `TransformWorld` matrices, evaluates `SortingGroup` hierarchies, computes exact and
/// quantized distances under `TransparencySortMode`, collects native sort keys, and when
/// pure-native immediately sorts, coalesces, and encodes (or direct-submits) binary `GfxStream`
/// commands.
pub unsafe fn collect_and_emit_visible(
    rw: &mut RenderWorld,
    table_id: u32,
    visible_slots: &[u32],
    params: &NativeVisibleEmitParams,
) -> NativeShadowEmitResult {
    let mut out = NativeShadowEmitResult {
        next_sequence: params.sequence_start,
        ..Default::default()
    };

    let t_idx = (table_id as usize).min(MAX_DRAW_TABLES - 1);
    if t_idx >= rw.draw_tables.len() {
        rw.draw_tables.resize_with(t_idx + 1, DrawTable::default);
    }

    let transform_measured = params.transform_measured != 0;
    let bounds_measured = params.bounds_measured != 0;
    let axis_mode = params.distance_axis_mode;
    let cam_pos = params.cam_pos;
    let cam_axis = params.cam_axis;

    // Prepare active `SortingGroup` world positions, distances, and outermost-first chains once.
    if !rw.sorting_groups.is_empty() {
        rw.sorting_groups
            .prepare_for_camera(cam_pos, cam_axis, axis_mode, transform_measured);
    }

    let stamp = params.stamp;
    let layer_mask = params.layer_mask;
    let rlm_mask = params.rendering_layer_mask;
    let exclude_motion = params.exclude_motion_object != 0;
    let range_low = params.range_low;
    let range_high = params.range_high;
    let criteria = params.sorting_criteria;
    let use_queue = params.use_queue != 0;
    let use_ftb = params.use_front_to_back != 0;
    let use_btf = (criteria & SORT_CRITERIA_BACK_TO_FRONT) != 0;
    let is_builtin_sort = (criteria & SORT_MODE_BUILTIN_CAMERA) != 0;
    let need_distance = use_ftb || use_btf || is_builtin_sort;
    let all_sort_layers = params.all_sorting_layers != 0;
    let sort_layer_min = params.sorting_layer_min as i32;
    let sort_layer_max = params.sorting_layer_max as i32;
    let strip_bits = params.strip_slot_bits != 0;
    let seq_base = params.sequence_start;
    const SLOT_SEQ_STRIDE: i64 = 1 << 16;
    const ZERO_DIST_KEY: u32 = 0x8000_0000;

    {
        let renderers = &mut rw.renderers;
        let sorting_groups = &rw.sorting_groups;
        let dt = &mut rw.draw_tables[t_idx];
        dt.uncached_scratch.clear();
        dt.fallback_scratch.clear();
        dt.sort_keys.clear();
        dt.fallback_group_levels.clear();

        let r_len = renderers.flags.len();
        let has_groups = !sorting_groups.is_empty();

        for (vis_idx, &raw) in visible_slots.iter().enumerate() {
            let raw_slot = if strip_bits {
                raw & BUILTIN_SLOT_MASK
            } else {
                raw
            };
            let slot = raw_slot as usize;
            if slot >= r_len {
                continue;
            }
            let flags = renderers.flags[slot];
            if (flags & RENDERER_FLAG_ALIVE) == 0 {
                continue;
            }
            if renderers.shadow_modes[slot] == SHADOW_CASTING_SHADOWS_ONLY {
                continue;
            }
            let layer = renderers.layers[slot];
            if (layer_mask & (1u32 << (layer & 31))) == 0 {
                continue;
            }
            if (rlm_mask & renderers.rendering_layer_masks[slot]) == 0 {
                continue;
            }
            if exclude_motion && (flags & RENDERER_FLAG_MOTION_OBJECT) != 0 {
                continue;
            }
            let gslot = if has_groups {
                renderers
                    .sorting_group_slots
                    .get(slot)
                    .copied()
                    .unwrap_or(-1)
            } else {
                -1
            };
            if !all_sort_layers {
                let own_layer = renderers.sorting_layer_values[slot] as i32;
                let eff_layer = sorting_groups.outermost_layer_value(gslot, own_layer);
                if eff_layer < sort_layer_min || eff_layer > sort_layer_max {
                    continue;
                }
            }
            if slot >= dt.slots.len() || dt.slots[slot].stamp != stamp {
                dt.uncached_scratch.push(raw_slot);
                continue;
            }
            match dt.slots[slot].kind {
                DRAW_SLOT_NATIVE => {
                    // SAFETY: `refresh_slot_transform` validates header released/count/alive flags.
                    if !unsafe { dt.refresh_slot_transform(slot, transform_measured) } {
                        dt.uncached_scratch.push(raw_slot);
                        continue;
                    }
                    let (exact_dist, dist_key) = if need_distance {
                        let center = if (renderers.flags[slot] & RENDERER_FLAG_BOUNDS_DIRTY) != 0 {
                            renderers
                                .get_world_bounds(raw_slot, transform_measured, bounds_measured)
                                .map_or(
                                    [
                                        renderers.world_cx[slot],
                                        renderers.world_cy[slot],
                                        renderers.world_cz[slot],
                                    ],
                                    |(c, _)| c,
                                )
                        } else {
                            [
                                renderers.world_cx[slot],
                                renderers.world_cy[slot],
                                renderers.world_cz[slot],
                            ]
                        };
                        let dx = center[0] - cam_pos[0];
                        let dy = center[1] - cam_pos[1];
                        let dz = center[2] - cam_pos[2];
                        let dist = if axis_mode != 0 {
                            dx * cam_axis[0] + dy * cam_axis[1] + dz * cam_axis[2]
                        } else {
                            dx * dx + dy * dy + dz * dz
                        };
                        let dk = if use_ftb {
                            (quantize_opaque_distance(dist) as u32) ^ 0x8000_0000
                        } else {
                            ZERO_DIST_KEY
                        };
                        (dist, dk)
                    } else {
                        (0.0, ZERO_DIST_KEY)
                    };
                    let (gl_start, gl_count) = if has_groups && gslot >= 0 {
                        sorting_groups.level_range(gslot)
                    } else {
                        (0, 0)
                    };
                    let meta = dt.slots[slot];
                    let start = meta.first_entry as usize;
                    let end = start + meta.entry_count as usize;
                    let slot_seq = seq_base + (vis_idx as i64) * SLOT_SEQ_STRIDE;
                    let mut entry_seq = 0i64;
                    for di in start..end {
                        let e = &dt.entries[di];
                        if e.queue >= range_low && e.queue <= range_high {
                            let seq = slot_seq + entry_seq;
                            entry_seq += 1;
                            let qk = if use_queue { e.queue_key } else { 0x8000_0000 };
                            dt.sort_keys.push(NativeSortKey {
                                high_key: e.high_key,
                                queue_dist: ((qk as u64) << 32) | (dist_key as u64),
                                variant_key: e.variant_key,
                                state_mat: e.state_mat,
                                mesh: e.mesh_handle,
                                sequence: seq,
                                shader_id: e.shader_id_key,
                                submesh_or_index_start: e.submesh_or_index_start,
                                index: di as i32,
                                renderer_priority: e.renderer_priority,
                                distance: exact_dist,
                                group_level_start: gl_start,
                                queue: e.queue,
                                sorting_layer: e.sorting_layer,
                                sorting_order: e.sorting_order,
                                group_level_count: gl_count,
                                sort_flags: if (e.flags & ENTRY_FLAG_HAS_GRAB_PASS) != 0 {
                                    SORT_KEY_FLAG_GRAB_PASS
                                } else {
                                    0
                                },
                            });
                        }
                    }
                }
                DRAW_SLOT_SKIP => {}
                DRAW_SLOT_FALLBACK => {
                    dt.fallback_scratch.push(raw_slot);
                }
                _ => {
                    dt.uncached_scratch.push(raw_slot);
                }
            }
        }

        out.vis_count = visible_slots.len() as u32;
        out.uncached_count = dt.uncached_scratch.len() as u32;
        out.uncached_ptr = dt.uncached_scratch.as_ptr();
        out.fallback_count = dt.fallback_scratch.len() as u32;
        out.fallback_ptr = dt.fallback_scratch.as_ptr();
        out.native_key_count = dt.sort_keys.len() as u32;
        out.next_sequence = seq_base + (visible_slots.len() as i64) * SLOT_SEQ_STRIDE;
    }

    if params.can_direct_emit != 0
        && rw.draw_tables[t_idx].uncached_scratch.is_empty()
        && rw.draw_tables[t_idx].fallback_scratch.is_empty()
    {
        let next_seq = out.next_sequence;
        let emit_params = NativeShadowEmitParams {
            sequence_start: next_seq,
            stamp: params.stamp,
            range_low: params.range_low,
            range_high: params.range_high,
            sorting_criteria: params.sorting_criteria,
            per_object_data: params.per_object_data,
            global_keyword_bits: params.global_keyword_bits,
            default_rendering_layer_mask: params.default_rendering_layer_mask,
            rendering_layer_str_id: params.rendering_layer_str_id,
            use_queue: params.use_queue,
            optimize_state: params.optimize_state,
            allow_auto_instancing: params.allow_auto_instancing,
            srp_batcher_set_pass: params.srp_batcher_set_pass,
            can_direct_emit: params.can_direct_emit,
            pass_mode: params.pass_mode,
            direct_submit: params.direct_submit,
            all_sorting_layers: params.all_sorting_layers,
            sorting_layer_min: params.sorting_layer_min,
            sorting_layer_max: params.sorting_layer_max,
            is_shadows: 0,
            _pad0: [0; 3],
        };
        emit_sorted_segments(rw, t_idx, &emit_params, next_seq, &mut out);
    }

    out
}

/// Appends optional managed fallback sort keys (and optional fallback `NativeSortLevel`s) to the
/// active native `sort_keys`, sorts the combined draw list natively, and emits pre-encoded
/// `GfxStream` segments interleaved with fallback indices.
pub fn sort_and_emit_mixed(
    rw: &mut RenderWorld,
    table_id: u32,
    emit_params: &NativeShadowEmitParams,
    fallback_keys: &[NativeSortKey],
    fallback_group_levels: &[NativeSortLevel],
) -> NativeShadowEmitResult {
    let t_idx = (table_id as usize).min(MAX_DRAW_TABLES - 1);
    if t_idx >= rw.draw_tables.len() {
        rw.draw_tables.resize_with(t_idx + 1, DrawTable::default);
    }
    let key_count = {
        let base_levels = &rw.sorting_groups.levels;
        let dt = &mut rw.draw_tables[t_idx];
        if !fallback_group_levels.is_empty() {
            dt.fallback_group_levels.clear();
            dt.fallback_group_levels.extend_from_slice(base_levels);
            let fb_offset = dt.fallback_group_levels.len() as u32;
            dt.fallback_group_levels
                .extend_from_slice(fallback_group_levels);
            for k in fallback_keys {
                let mut adjusted = *k;
                if adjusted.group_level_count > 0 {
                    adjusted.group_level_start = adjusted.group_level_start.wrapping_add(fb_offset);
                }
                dt.sort_keys.push(adjusted);
            }
        } else if !fallback_keys.is_empty() {
            dt.sort_keys.extend_from_slice(fallback_keys);
        }
        dt.sort_keys.len() as u32
    };
    let mut out = NativeShadowEmitResult {
        native_key_count: key_count,
        next_sequence: emit_params.sequence_start,
        ..Default::default()
    };
    emit_sorted_segments(rw, t_idx, emit_params, emit_params.sequence_start, &mut out);
    out
}

// ---------------------------------------------------------------------------
// Low-level math & binary `GfxStream` encoders
// ---------------------------------------------------------------------------

#[inline]
pub(crate) fn quantize_opaque_distance(d: f32) -> i32 {
    if d.is_nan() {
        i32::MIN
    } else if d <= 0.0 {
        0
    } else {
        (d.to_bits() as i32) >> 25
    }
}

#[inline]
fn determinant3(m: &[f32; 16]) -> f32 {
    m[0] * (m[5] * m[10] - m[9] * m[6]) - m[4] * (m[1] * m[10] - m[9] * m[2])
        + m[8] * (m[1] * m[6] - m[5] * m[2])
}

#[inline]
fn mix_srp_set_pass_key(variant_key: u64, winding_flip: bool, draw_mode: u32) -> u64 {
    if variant_key == 0 {
        return 0;
    }
    let mix = ((draw_mode << 1) | u32::from(winding_flip)) as u64;
    let h = (variant_key ^ mix).wrapping_mul(1_099_511_628_211);
    if h == 0 { 1 } else { h }
}

#[inline]
fn encode_keyword(buf: &mut Vec<u8>, str_id: u32, enabled: bool) {
    if str_id == 0 {
        return;
    }
    let mut raw = [0u8; 6];
    raw[0] = GFX_OP_KEYWORD;
    raw[1..5].copy_from_slice(&str_id.to_le_bytes());
    raw[5] = u8::from(enabled);
    buf.extend_from_slice(&raw);
}

#[inline]
fn emit_keyword_diff(buf: &mut Vec<u8>, kw_ids: &[u32; 9], current: &mut u32, target: u32) {
    let mut diff = *current ^ target;
    if diff == 0 {
        return;
    }
    while diff != 0 {
        let bit = diff.trailing_zeros() as usize;
        diff &= diff - 1;
        if bit < kw_ids.len() {
            let id = kw_ids[bit];
            if id != 0 {
                encode_keyword(buf, id, (target & (1u32 << bit)) != 0);
            }
        }
    }
    *current = target;
}

#[inline]
fn encode_draw_index_range(
    buf: &mut Vec<u8>,
    first_index: u32,
    index_count: u32,
    base_vertex: i32,
) {
    buf.reserve(13);
    buf.push(GFX_OP_DRAW_INDEX_RANGE);
    buf.extend_from_slice(&first_index.to_le_bytes());
    buf.extend_from_slice(&index_count.to_le_bytes());
    buf.extend_from_slice(&base_vertex.to_le_bytes());
}

#[inline]
fn encode_instanced_batch_models(
    buf: &mut Vec<u8>,
    entries: &[NativeDrawEntry],
    keys: &[NativeSortKey],
    lightmap_sts: &[[f32; 4]],
) {
    let count = keys.len() as u32;
    let has_lm_st = lightmap_sts.len() == keys.len() && !lightmap_sts.is_empty();
    let flags = if has_lm_st {
        INSTANCED_BATCH_HAS_LIGHTMAP_ST
    } else {
        0u8
    };
    buf.reserve(6 + keys.len() * 64 + if has_lm_st { keys.len() * 16 } else { 0 });
    buf.push(GFX_OP_INSTANCED_BATCH);
    buf.extend_from_slice(&count.to_le_bytes());
    buf.push(flags);
    for k in keys {
        let e = &entries[k.index as usize];
        let m = if (e.flags & ENTRY_FLAG_HAS_MODEL) != 0 {
            &e.model
        } else {
            &IDENTITY_MATRIX
        };
        for &f in m {
            buf.extend_from_slice(&f.to_le_bytes());
        }
    }
    if has_lm_st {
        for st in lightmap_sts {
            for &f in st {
                buf.extend_from_slice(&f.to_le_bytes());
            }
        }
    }
}

#[inline]
fn push_prop_vec4(buf: &mut Vec<u8>, str_id: u32, v: &[f32; 4]) {
    if str_id == 0 {
        return;
    }
    let mut raw = [0u8; 21];
    raw[0..4].copy_from_slice(&str_id.to_le_bytes());
    raw[4] = GFX_PROP_VECTOR_KIND;
    raw[5..9].copy_from_slice(&v[0].to_le_bytes());
    raw[9..13].copy_from_slice(&v[1].to_le_bytes());
    raw[13..17].copy_from_slice(&v[2].to_le_bytes());
    raw[17..21].copy_from_slice(&v[3].to_le_bytes());
    buf.extend_from_slice(&raw);
}

#[inline]
fn push_prop_tex(buf: &mut Vec<u8>, str_id: u32, handle: u64) {
    if str_id == 0 {
        return;
    }
    let mut raw = [0u8; 29];
    raw[0..4].copy_from_slice(&str_id.to_le_bytes());
    raw[4] = GFX_PROP_TEXTURE_KIND;
    raw[5..13].copy_from_slice(&handle.to_le_bytes());
    raw[13..17].copy_from_slice(&DEFAULT_TEX_ST[0].to_le_bytes());
    raw[17..21].copy_from_slice(&DEFAULT_TEX_ST[1].to_le_bytes());
    raw[21..25].copy_from_slice(&DEFAULT_TEX_ST[2].to_le_bytes());
    raw[25..29].copy_from_slice(&DEFAULT_TEX_ST[3].to_le_bytes());
    buf.extend_from_slice(&raw);
}

#[inline]
fn push_prop_matrix(buf: &mut Vec<u8>, str_id: u32, m: &[f32; 16]) {
    if str_id == 0 {
        return;
    }
    buf.reserve(69);
    buf.extend_from_slice(&str_id.to_le_bytes());
    buf.push(GFX_PROP_MATRIX_KIND);
    for &f in m {
        buf.extend_from_slice(&f.to_le_bytes());
    }
}

#[inline]
fn push_prop_vec4_array(buf: &mut Vec<u8>, str_id: u32, floats: &[f32]) {
    if str_id == 0 {
        return;
    }
    buf.reserve(13 + floats.len() * 4);
    buf.extend_from_slice(&str_id.to_le_bytes());
    buf.push(GFX_PROP_ARRAY_KIND);
    buf.extend_from_slice(&4u32.to_le_bytes());
    buf.extend_from_slice(&(floats.len() as u32).to_le_bytes());
    for &f in floats {
        buf.extend_from_slice(&f.to_le_bytes());
    }
}

#[inline]
fn write_draw_header(
    buf: &mut Vec<u8>,
    mesh: u64,
    submesh: i32,
    material: u64,
    pass: i32,
    model: &[f32; 16],
) -> usize {
    let mut raw = [0u8; 134];
    raw[0] = GFX_OP_DRAW;
    raw[1..9].copy_from_slice(&mesh.to_le_bytes());
    raw[9..13].copy_from_slice(&submesh.to_le_bytes());
    raw[13..21].copy_from_slice(&material.to_le_bytes());
    raw[21..25].copy_from_slice(&pass.to_le_bytes());
    for (i, &f) in model.iter().enumerate() {
        let off = 25 + i * 4;
        raw[off..off + 4].copy_from_slice(&f.to_le_bytes());
    }
    let one = 1.0f32.to_le_bytes();
    raw[89..93].copy_from_slice(&one);
    raw[93..97].copy_from_slice(&one);
    raw[97..101].copy_from_slice(&one);
    raw[101..105].copy_from_slice(&one);
    // mainTexture = 0 (105..113), flags = 0 (113), clip = 0 (114..130), prop_count = 0 (130..134)
    let prop_count_pos = buf.len() + 130;
    buf.extend_from_slice(&raw);
    prop_count_pos
}

#[allow(clippy::too_many_arguments)]
fn encode_draw_ex(
    buf: &mut Vec<u8>,
    mesh: u64,
    submesh: i32,
    material: u64,
    pass: i32,
    model: &[f32; 16],
    ids: &NativeDrawStringIds,
    rendering_layer_mask: u32,
    default_rlm: u32,
    rlm_str_id: u32,
    obj_lights: Option<&ResolvedObjectLights>,
    slot_lighting: Option<&NativeSlotLighting>,
    need_lightmaps: bool,
    need_probes: bool,
    need_reflections: bool,
    _unused: bool,
    builtin_vertex_lights: Option<(&BuiltinLightStore, f32, f32)>,
    builtin_sh: Option<&[[f32; 4]; 7]>,
    wind_props: &[NativeWindProp],
    prev_props: &mut Option<(usize, usize)>,
) {
    let prop_count_pos = write_draw_header(buf, mesh, submesh, material, pass, model);
    let mut prop_count = 0u32;

    if rendering_layer_mask != default_rlm && rlm_str_id != 0 {
        let rlm_f = f32::from_bits(rendering_layer_mask);
        push_prop_vec4(buf, rlm_str_id, &[rlm_f, 0.0, 0.0, 0.0]);
        prop_count += 1;
    }

    if let Some(ol) = obj_lights {
        if ids.light_data != 0 {
            push_prop_vec4(
                buf,
                ids.light_data,
                &[ol.offset, ol.count, ol.main_lit, 0.0],
            );
            prop_count += 1;
        }
        if ids.light_indices != 0 {
            push_prop_vec4_array(buf, ids.light_indices, &ol.indices);
            prop_count += 1;
        }
    }

    if let Some(sl) = slot_lighting {
        let has_lm = need_lightmaps && (sl.flags & SLOT_LIGHT_HAS_LIGHTMAP) != 0;
        if has_lm {
            if ids.lightmap_st != 0 {
                push_prop_vec4(buf, ids.lightmap_st, &sl.lightmap_st);
                prop_count += 1;
            }
            if ids.lightmap != 0 && sl.lightmap_color != 0 {
                push_prop_tex(buf, ids.lightmap, sl.lightmap_color);
                prop_count += 1;
            }
            if ids.lightmap_hdr != 0 {
                push_prop_vec4(buf, ids.lightmap_hdr, &sl.lightmap_hdr);
                prop_count += 1;
            }
            if (sl.flags & SLOT_LIGHT_DIRECTIONAL) != 0
                && sl.lightmap_dir != 0
                && ids.lightmap_ind != 0
            {
                push_prop_tex(buf, ids.lightmap_ind, sl.lightmap_dir);
                prop_count += 1;
            }
            if (sl.flags & SLOT_LIGHT_HAS_SHADOWMASK) != 0
                && sl.shadow_mask != 0
                && ids.shadow_mask != 0
            {
                push_prop_tex(buf, ids.shadow_mask, sl.shadow_mask);
                prop_count += 1;
            }
            if (sl.flags & SLOT_LIGHT_ZERO_SH) != 0 {
                for k in 0..6 {
                    if ids.sh[k] != 0 {
                        push_prop_vec4(buf, ids.sh[k], &ZERO_VEC4);
                        prop_count += 1;
                    }
                }
                if ids.sh[6] != 0 {
                    push_prop_vec4(buf, ids.sh[6], &ZERO_SH_C);
                    prop_count += 1;
                }
            }
        } else if need_probes {
            if builtin_sh.is_none() && (sl.flags & SLOT_LIGHT_HAS_SH) != 0 {
                for k in 0..7 {
                    if ids.sh[k] != 0 {
                        push_prop_vec4(buf, ids.sh[k], &sl.sh[k]);
                        prop_count += 1;
                    }
                }
            }
            if (sl.flags & SLOT_LIGHT_HAS_OCCLUSION) != 0 && ids.probes_occlusion != 0 {
                push_prop_vec4(buf, ids.probes_occlusion, &sl.probes_occlusion);
                prop_count += 1;
            }
        }

        if need_reflections && (sl.flags & SLOT_LIGHT_HAS_REFLECTION) != 0 {
            if ids.spec_cube0 != 0 && sl.spec_cube0 != 0 {
                push_prop_tex(buf, ids.spec_cube0, sl.spec_cube0);
                prop_count += 1;
            }
            if ids.spec_hdr0 != 0 {
                push_prop_vec4(buf, ids.spec_hdr0, &sl.spec_hdr0);
                prop_count += 1;
            }
            if ids.spec_min0 != 0 {
                push_prop_vec4(buf, ids.spec_min0, &sl.spec_min0);
                prop_count += 1;
            }
            if ids.spec_max0 != 0 {
                push_prop_vec4(buf, ids.spec_max0, &sl.spec_max0);
                prop_count += 1;
            }
            if ids.spec_pos0 != 0 {
                push_prop_vec4(buf, ids.spec_pos0, &sl.spec_pos0);
                prop_count += 1;
            }
            if ids.spec_cube1 != 0 && sl.spec_cube1 != 0 {
                push_prop_tex(buf, ids.spec_cube1, sl.spec_cube1);
                prop_count += 1;
            }
            if ids.spec_hdr1 != 0 {
                push_prop_vec4(buf, ids.spec_hdr1, &sl.spec_hdr1);
                prop_count += 1;
            }
            if ids.spec_min1 != 0 {
                push_prop_vec4(buf, ids.spec_min1, &sl.spec_min1);
                prop_count += 1;
            }
            if ids.spec_max1 != 0 {
                push_prop_vec4(buf, ids.spec_max1, &sl.spec_max1);
                prop_count += 1;
            }
            if ids.spec_pos1 != 0 {
                push_prop_vec4(buf, ids.spec_pos1, &sl.spec_pos1);
                prop_count += 1;
            }
        }
    }

    // Built-in ForwardBase vertex lights (`unity_4LightPosX0..unity_LightColor`).
    if let Some((store, pixel_fade, vertex_fade)) = builtin_vertex_lights {
        let mut vx = [0.0f32; 4];
        let mut vy = [0.0f32; 4];
        let mut vz = [0.0f32; 4];
        let mut atten = [0.0f32; 4];
        let mut colors = [0.0f32; 32]; // 8 Vector4s matching `ForwardLights.VertexLightProperties`
        let count = store.vertex_indices.len().min(4);
        for vi in 0..count {
            let bl = &store.lights[store.vertex_indices[vi]];
            vx[vi] = bl.prepared.position[0];
            vy[vi] = bl.prepared.position[1];
            vz[vi] = bl.prepared.position[2];
            let r2 = (bl.range * bl.range).max(1e-8);
            atten[vi] = 25.0 / r2;
            let scale = if vi == 0 && pixel_fade != 1.0 {
                1.0 - pixel_fade
            } else if vi + 1 == count {
                vertex_fade
            } else {
                1.0
            };
            colors[vi * 4] = bl.color[0] * scale;
            colors[vi * 4 + 1] = bl.color[1] * scale;
            colors[vi * 4 + 2] = bl.color[2] * scale;
            colors[vi * 4 + 3] = bl.color[3] * scale;
        }
        if ids.four_light_pos_x0 != 0 {
            push_prop_vec4(buf, ids.four_light_pos_x0, &vx);
            prop_count += 1;
        }
        if ids.four_light_pos_y0 != 0 {
            push_prop_vec4(buf, ids.four_light_pos_y0, &vy);
            prop_count += 1;
        }
        if ids.four_light_pos_z0 != 0 {
            push_prop_vec4(buf, ids.four_light_pos_z0, &vz);
            prop_count += 1;
        }
        if ids.four_light_atten0 != 0 {
            push_prop_vec4(buf, ids.four_light_atten0, &atten);
            prop_count += 1;
        }
        if ids.unity_light_color != 0 {
            push_prop_vec4_array(buf, ids.unity_light_color, &colors);
            prop_count += 1;
        }
    }

    if let Some(sh) = builtin_sh {
        for k in 0..7 {
            if ids.sh[k] != 0 {
                push_prop_vec4(buf, ids.sh[k], &sh[k]);
                prop_count += 1;
            }
        }
    }

    for wp in wind_props {
        if wp.str_id != 0 {
            push_prop_vec4(buf, wp.str_id, &wp.value);
            prop_count += 1;
        }
    }

    buf[prop_count_pos..prop_count_pos + 4].copy_from_slice(&prop_count.to_le_bytes());
    if prop_count > 0 {
        let cur_len = buf.len() - prop_count_pos;
        if let Some((prev_start, prev_len)) = *prev_props
            && prev_len == cur_len
            && buf[prev_start..prev_start + prev_len]
                == buf[prop_count_pos..prop_count_pos + cur_len]
        {
            // `flags` sits 17 bytes before `prop_count` (`raw[113]` vs `raw[130]`).
            buf[prop_count_pos - 17] |= GFX_DRAW_FLAG_REUSE_PROPERTIES;
            buf.truncate(prop_count_pos);
        } else {
            *prev_props = Some((prop_count_pos, cur_len));
        }
    } else {
        *prev_props = None;
    }
}

#[allow(clippy::too_many_arguments)]
fn encode_builtin_forward_add_draw(
    buf: &mut Vec<u8>,
    mesh: u64,
    submesh: i32,
    material: u64,
    add_pass: i32,
    model: &[f32; 16],
    bl: &NativeBuiltinLight,
    scale: f32,
    ids: &NativeDrawStringIds,
    wind_props: &[NativeWindProp],
) {
    let prop_count_pos = write_draw_header(buf, mesh, submesh, material, add_pass, model);
    let mut prop_count = 0u32;

    if ids.light_color0 != 0 {
        push_prop_vec4(
            buf,
            ids.light_color0,
            &[
                bl.color[0] * scale,
                bl.color[1] * scale,
                bl.color[2] * scale,
                bl.color[3] * scale,
            ],
        );
        prop_count += 1;
    }
    if ids.occlusion_mask_selector != 0 {
        push_prop_vec4(buf, ids.occlusion_mask_selector, &bl.occlusion_selector);
        prop_count += 1;
    }
    if ids.world_space_light_pos0 != 0 {
        let lp = if bl.prepared.light_type == LIGHT_TYPE_DIRECTIONAL {
            [-bl.forward[0], -bl.forward[1], -bl.forward[2], 0.0]
        } else {
            [
                bl.prepared.position[0],
                bl.prepared.position[1],
                bl.prepared.position[2],
                1.0,
            ]
        };
        push_prop_vec4(buf, ids.world_space_light_pos0, &lp);
        prop_count += 1;
    }
    if ids.world_to_light != 0 {
        push_prop_matrix(buf, ids.world_to_light, &bl.world_to_light);
        prop_count += 1;
    }
    if ids.light_texture0 != 0 && bl.tex0 != 0 {
        push_prop_tex(buf, ids.light_texture0, bl.tex0);
        prop_count += 1;
    }
    if ids.light_texture_b0 != 0 && bl.tex_b0 != 0 {
        push_prop_tex(buf, ids.light_texture_b0, bl.tex_b0);
        prop_count += 1;
    }

    for wp in wind_props {
        if wp.str_id != 0 {
            push_prop_vec4(buf, wp.str_id, &wp.value);
            prop_count += 1;
        }
    }

    buf[prop_count_pos..prop_count_pos + 4].copy_from_slice(&prop_count.to_le_bytes());
}

// ---------------------------------------------------------------------------
// Unit tests
// ---------------------------------------------------------------------------

#[cfg(test)]
mod tests {
    use super::*;
    use crate::hierarchy::{self, NODE_FLAG_WORLD_DIRTY};
    use crate::render_world::NativeSortingGroupDesc;
    use std::sync::Mutex;

    fn make_entry(
        mesh: u64,
        submesh: i32,
        mat: u64,
        mat_id: u32,
        variant: u64,
        sb_start: u32,
        sb_count: u32,
        flags: u32,
        rlm: u32,
    ) -> NativeDrawEntry {
        NativeDrawEntry {
            mesh_handle: mesh,
            material_handle: mat,
            variant_key: variant,
            high_key: 0,
            state_mat: (mat_id ^ 0x8000_0000) as u64,
            triangles: 12,
            vertices: 24,
            queue_key: 2000u32 ^ 0x8000_0000,
            shader_id_key: 1u32 ^ 0x8000_0000,
            submesh_or_index_start: if sb_count > 0 {
                sb_start
            } else {
                submesh as u32
            },
            submesh,
            sb_index_start: sb_start,
            sb_index_count: sb_count,
            static_batch_root_id: 0,
            rendering_layer_mask: rlm,
            queue: 2000,
            pass_count: 1,
            flags,
            material_slot: 0,
            renderer_slot: 0,
            explicit_pass: -3,
            forward_add_pass: -1,
            sorting_layer: 0,
            sorting_order: 0,
            renderer_priority: 0,
            model: IDENTITY_MATRIX,
        }
    }

    fn make_string_ids() -> NativeDrawStringIds {
        NativeDrawStringIds {
            rendering_layer: 1,
            light_data: 2,
            light_indices: 3,
            lightmap: 4,
            lightmap_ind: 5,
            shadow_mask: 6,
            lightmap_st: 7,
            lightmap_hdr: 8,
            sh: [9, 10, 11, 12, 13, 14, 15],
            probes_occlusion: 16,
            spec_cube0: 17,
            spec_cube1: 18,
            spec_hdr0: 19,
            spec_hdr1: 20,
            spec_min0: 21,
            spec_min1: 22,
            spec_max0: 23,
            spec_max1: 24,
            spec_pos0: 25,
            spec_pos1: 26,
            kw_ids: [27, 28, 29, 30, 31, 32, 33, 34, 35],
            world_space_light_pos0: 36,
            light_color0: 37,
            world_to_light: 38,
            light_texture0: 39,
            light_texture_b0: 40,
            occlusion_mask_selector: 41,
            four_light_pos_x0: 42,
            four_light_pos_y0: 43,
            four_light_pos_z0: 44,
            four_light_atten0: 45,
            unity_light_color: 46,
            kw_add_light: [47, 48, 49, 50, 51],
        }
    }

    #[test]
    fn static_batch_coalescing_and_controls() {
        let mut rw = RenderWorld::default();
        rw.draw_table_mut(0).reset(1);
        let mut seq = 1i64;
        let e0 = make_entry(100, 0, 200, 1, 77, 0, 36, ENTRY_FLAG_IS_STATIC_BATCHED, 1);
        let e1 = make_entry(100, 1, 200, 1, 77, 36, 36, ENTRY_FLAG_IS_STATIC_BATCHED, 1);
        let e2 = make_entry(100, 2, 200, 1, 77, 100, 36, ENTRY_FLAG_IS_STATIC_BATCHED, 1);
        for (slot, mut entry) in [e0, e1, e2].into_iter().enumerate() {
            entry.renderer_slot = slot as u32;
            rw.draw_table_mut(0).set_slot(
                slot as u32,
                1,
                DRAW_SLOT_NATIVE,
                ptr::null_mut(),
                0,
                0,
                &[entry],
                None,
                true,
                0,
                5000,
                true,
                0x8000_0000,
                0.0,
                0,
                0,
                &mut seq,
            );
        }

        let params = NativeShadowEmitParams {
            stamp: 1,
            range_low: 0,
            range_high: 5000,
            use_queue: 1,
            optimize_state: 1,
            allow_auto_instancing: 1,
            srp_batcher_set_pass: 1,
            can_direct_emit: 1,
            default_rendering_layer_mask: 1,
            rendering_layer_str_id: 5,
            sequence_start: seq,
            ..Default::default()
        };
        let res = sort_and_emit_mixed(&mut rw, 0, &params, &[], &[]);
        assert_eq!(res.emitted_direct, 1);
        assert_eq!(res.segment_count, 1);
        let dt = rw.draw_table_mut(0);
        let seg = dt.segments[0];
        assert_eq!(seg.draw_commands, 2);
        assert_eq!(seg.draws, 2);
        assert_eq!(seg.internal_set_passes, 0);
        assert_eq!(seg.triangles, 36);
        assert_eq!(seg.vertices, 72);
        assert_eq!(res.stream_bytes_len, 13 + 134 + 134);
        assert_eq!(dt.stream_bytes[0], GFX_OP_DRAW_INDEX_RANGE);
        let coalesced_count = u32::from_le_bytes(dt.stream_bytes[5..9].try_into().unwrap());
        assert_eq!(coalesced_count, 72);
    }

    #[test]
    fn auto_instancing_coalesces_matching_and_splits_on_mirrored_or_rlm() {
        let mut rw = RenderWorld::default();
        rw.draw_table_mut(0).reset(1);
        let mut seq = 1i64;
        let flags = ENTRY_FLAG_HAS_MODEL | ENTRY_FLAG_AUTO_INSTANCING;
        let e0 = make_entry(10, 0, 20, 1, 99, 0, 0, flags, 1);
        let e1 = make_entry(10, 0, 20, 1, 99, 0, 0, flags, 1);
        let e2 = make_entry(10, 0, 20, 1, 99, 0, 0, flags, 4);
        for (slot, mut entry) in [e0, e1, e2].into_iter().enumerate() {
            entry.renderer_slot = slot as u32;
            rw.draw_table_mut(0).set_slot(
                slot as u32,
                1,
                DRAW_SLOT_NATIVE,
                ptr::null_mut(),
                0,
                0,
                &[entry],
                None,
                true,
                0,
                5000,
                true,
                0x8000_0000,
                0.0,
                0,
                0,
                &mut seq,
            );
        }

        let params = NativeShadowEmitParams {
            stamp: 1,
            range_low: 0,
            range_high: 5000,
            use_queue: 1,
            optimize_state: 1,
            allow_auto_instancing: 1,
            srp_batcher_set_pass: 1,
            can_direct_emit: 1,
            default_rendering_layer_mask: 1,
            rendering_layer_str_id: 7,
            sequence_start: seq,
            ..Default::default()
        };
        let res = sort_and_emit_mixed(&mut rw, 0, &params, &[], &[]);
        assert_eq!(res.segment_count, 1);
        let dt = rw.draw_table_mut(0);
        let seg = dt.segments[0];
        assert_eq!(seg.draw_commands, 2);
        assert_eq!(seg.triangles, 36);
        assert_eq!(dt.stream_bytes[0], GFX_OP_INSTANCED_BATCH);
        let inst_count = u32::from_le_bytes(dt.stream_bytes[1..5].try_into().unwrap());
        assert_eq!(inst_count, 2);
        assert_eq!(res.stream_bytes_len, 6 + 128 + 134 + 155);
    }

    #[test]
    fn refresh_slot_transform_updates_matrix_and_mirrored_bit_in_place() {
        let header = hierarchy::create_root(false, 1, 4);
        unsafe {
            hierarchy::ensure_world(&mut *header, 0, true);
            let initial_ver = *(*header).versions.add(0);
            let mut dt = DrawTable::default();
            dt.reset(1);
            let mut seq = 1i64;
            let mut entry = make_entry(1, 0, 2, 1, 5, 0, 0, ENTRY_FLAG_HAS_MODEL, 1);
            entry.state_mat |= 5u64 << 34;
            dt.set_slot(
                0,
                1,
                DRAW_SLOT_NATIVE,
                header,
                0,
                initial_ver,
                &[entry],
                None,
                false,
                0,
                5000,
                true,
                0x8000_0000,
                0.0,
                0,
                0,
                &mut seq,
            );
            assert_ne!((*header).flags & HIERARCHY_FLAG_HAS_RENDER_LINK, 0);

            *(*header).local_pos.add(0) = [3.0, 4.0, 5.0];
            *(*header).local_scale.add(0) = [-1.0, 1.0, 1.0];
            *(*header).versions.add(0) = initial_ver + 1;
            *(*header).node_flags.add(0) |= NODE_FLAG_WORLD_DIRTY;
            (*header).flags |= crate::hierarchy::HIERARCHY_FLAG_DIRTY;

            assert!(dt.refresh_slot_transform(0, true));
            let updated = &dt.entries[0];
            assert_eq!(updated.model[12], 3.0);
            assert_eq!(updated.model[13], 4.0);
            assert_eq!(updated.model[14], 5.0);
            assert_eq!(updated.model[0], -1.0);
            assert_eq!((updated.state_mat >> 32) & 1, 1);
            assert_eq!((updated.state_mat >> 34) & 0xFFFF, 5);

            dt.scrub_transform_header(header);
            assert_eq!(dt.slots[0].kind, DRAW_SLOT_UNCACHED);
            assert!(dt.slots[0].model_header.is_null());

            hierarchy::destroy_header(header);
        }
    }

    #[test]
    fn mixed_native_and_fallback_interleaves_segments_in_exact_sort_order() {
        let mut rw = RenderWorld::default();
        rw.draw_table_mut(0).reset(1);
        let mut seq = 1i64;
        let mut e_low = make_entry(10, 0, 20, 1, 10, 0, 0, ENTRY_FLAG_HAS_MODEL, 1);
        e_low.queue = 2000;
        e_low.queue_key = 2000u32 ^ 0x8000_0000;
        e_low.renderer_slot = 1;
        let mut e_high = make_entry(11, 0, 21, 2, 11, 0, 0, ENTRY_FLAG_HAS_MODEL, 1);
        e_high.queue = 2450;
        e_high.queue_key = 2450u32 ^ 0x8000_0000;
        e_high.renderer_slot = 0;

        rw.draw_table_mut(0).set_slot(
            0,
            1,
            DRAW_SLOT_NATIVE,
            ptr::null_mut(),
            0,
            0,
            &[e_high],
            None,
            true,
            0,
            5000,
            true,
            0x8000_0000,
            0.0,
            0,
            0,
            &mut seq,
        );
        rw.draw_table_mut(0).set_slot(
            1,
            1,
            DRAW_SLOT_NATIVE,
            ptr::null_mut(),
            0,
            0,
            &[e_low],
            None,
            true,
            0,
            5000,
            true,
            0x8000_0000,
            0.0,
            0,
            0,
            &mut seq,
        );

        let fb_mid = NativeSortKey {
            high_key: 0,
            queue_dist: ((2200u32 ^ 0x8000_0000) as u64) << 32 | 0x8000_0000,
            variant_key: 0,
            state_mat: 0,
            mesh: 0,
            sequence: seq,
            shader_id: 1u32 ^ 0x8000_0000,
            submesh_or_index_start: 0,
            index: !0,
            queue: 2200,
            ..Default::default()
        };
        let params = NativeShadowEmitParams {
            stamp: 1,
            range_low: 0,
            range_high: 5000,
            use_queue: 1,
            optimize_state: 1,
            allow_auto_instancing: 1,
            srp_batcher_set_pass: 1,
            can_direct_emit: 0,
            default_rendering_layer_mask: 1,
            rendering_layer_str_id: 1,
            sequence_start: seq + 1,
            ..Default::default()
        };
        let res = sort_and_emit_mixed(&mut rw, 0, &params, &[fb_mid], &[]);
        assert_eq!(res.segment_count, 3);
        let dt = rw.draw_table_mut(0);
        assert_eq!(dt.segments[0].fallback_index, -1);
        assert_eq!(dt.segments[0].first_material, 20);
        assert_eq!(dt.segments[1].fallback_index, 0);
        assert_eq!(dt.segments[2].fallback_index, -1);
        assert_eq!(dt.segments[2].first_material, 21);
    }

    #[test]
    fn back_to_front_vs_front_to_back_and_transparency_sort_modes() {
        let mut rw = RenderWorld::default();
        let add_at = |rw: &mut RenderWorld, pos: [f32; 3]| -> u32 {
            rw.renderers.add(
                RENDERER_FLAG_ALIVE,
                0,
                1,
                1,
                0,
                -1,
                0,
                1,
                ptr::null_mut(),
                0,
                [0.0; 3],
                [1.0; 3],
                pos,
                [1.0; 3],
            )
        };
        // A: (10, 0, 2) -> Perspective sqrDist = 104, Ortho(+Z) = 2, Custom(+X) = 10
        let s_a = add_at(&mut rw, [10.0, 0.0, 2.0]);
        // B: (0, 0, 8)  -> Perspective sqrDist = 64,  Ortho(+Z) = 8, Custom(+X) = 0
        let s_b = add_at(&mut rw, [0.0, 0.0, 8.0]);
        // C: (5, 0, 5)  -> Perspective sqrDist = 50,  Ortho(+Z) = 5, Custom(+X) = 5
        let s_c = add_at(&mut rw, [5.0, 0.0, 5.0]);

        let table_id = 1u32;
        rw.draw_table_mut(table_id).reset(1);
        let mut seq = 1i64;
        for (slot, mat) in [(s_a, 100u64), (s_b, 200), (s_c, 300)] {
            let mut e = make_entry(
                slot as u64 + 1,
                0,
                mat,
                slot + 1,
                1,
                0,
                0,
                ENTRY_FLAG_HAS_MODEL,
                1,
            );
            e.renderer_slot = slot;
            e.queue = 3000;
            e.queue_key = 3000u32 ^ 0x8000_0000;
            rw.draw_table_mut(table_id).set_slot(
                slot,
                1,
                DRAW_SLOT_NATIVE,
                ptr::null_mut(),
                0,
                0,
                &[e],
                None,
                false,
                0,
                5000,
                true,
                0x8000_0000,
                0.0,
                0,
                0,
                &mut seq,
            );
        }

        let vis = [s_a, s_b, s_c];
        let common_transparent = SORT_CRITERIA_SORTING_LAYER
            | SORT_CRITERIA_RENDER_QUEUE
            | SORT_CRITERIA_BACK_TO_FRONT
            | SORT_CRITERIA_OPTIMIZE_STATE_CHANGES;

        // 1. Perspective BackToFront: A(104) -> B(64) -> C(50)
        let mut p = NativeVisibleEmitParams {
            stamp: 1,
            layer_mask: 1,
            rendering_layer_mask: 1,
            range_low: 0,
            range_high: 5000,
            sorting_criteria: common_transparent,
            use_queue: 1,
            can_direct_emit: 1,
            all_sorting_layers: 1,
            distance_axis_mode: 0, // Perspective
            cam_pos: [0.0, 0.0, 0.0],
            cam_axis: [0.0, 0.0, 1.0],
            default_rendering_layer_mask: 1,
            rendering_layer_str_id: 1,
            sequence_start: 1,
            ..Default::default()
        };
        let res = unsafe { collect_and_emit_visible(&mut rw, table_id, &vis, &p) };
        assert_eq!(res.emitted_direct, 1);
        let seg = rw.draw_table_mut(table_id).segments[0];
        assert_eq!((seg.first_material, seg.last_material), (100, 300));

        // 2. Orthographic (+Z) BackToFront: B(8) -> C(5) -> A(2)
        p.distance_axis_mode = 1;
        p.cam_axis = [0.0, 0.0, 1.0];
        let _ = unsafe { collect_and_emit_visible(&mut rw, table_id, &vis, &p) };
        let seg = rw.draw_table_mut(table_id).segments[0];
        assert_eq!((seg.first_material, seg.last_material), (200, 100));

        // 3. CustomAxis (+X) BackToFront: A(10) -> C(5) -> B(0)
        p.cam_axis = [1.0, 0.0, 0.0];
        let _ = unsafe { collect_and_emit_visible(&mut rw, table_id, &vis, &p) };
        let seg = rw.draw_table_mut(table_id).segments[0];
        assert_eq!((seg.first_material, seg.last_material), (100, 200));

        // 4. FrontToBack (QuantizedFrontToBack without OptimizeStateChanges) along +Z: A(2) -> C(5) -> B(8)
        p.cam_axis = [0.0, 0.0, 1.0];
        p.sorting_criteria = SORT_CRITERIA_RENDER_QUEUE | SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK;
        p.use_front_to_back = 1;
        let _ = unsafe { collect_and_emit_visible(&mut rw, table_id, &vis, &p) };
        let seg = rw.draw_table_mut(table_id).segments[0];
        assert_eq!((seg.first_material, seg.last_material), (100, 200));
    }

    #[test]
    fn sorting_group_nested_sort_at_root_disabled_and_layer_filtering() {
        let mut rw = RenderWorld::default();
        // Group 0: outer (layer 1, order 10, pos z=5)
        // Group 1: inner child of 0 (layer 0, order 1, pos z=2)
        // Group 2: inner child of 0 WITH sort_at_root=1 (layer 0, order -5, pos z=2) -> breaks out of Group 0!
        // Group 3: disabled child of 0 (must be skipped, inheriting Group 0!)
        rw.sorting_groups.sync(&[
            NativeSortingGroupDesc {
                instance_id: 100,
                sorting_layer_value: 1,
                sorting_order: 10,
                parent_group_slot: -1,
                fallback_pos: [0.0, 0.0, 5.0],
                sort_at_root: 0,
                enabled: 1,
                ..Default::default()
            },
            NativeSortingGroupDesc {
                instance_id: 101,
                sorting_layer_value: 0,
                sorting_order: 1,
                parent_group_slot: 0,
                fallback_pos: [0.0, 0.0, 2.0],
                sort_at_root: 0,
                enabled: 1,
                ..Default::default()
            },
            NativeSortingGroupDesc {
                instance_id: 102,
                sorting_layer_value: 0,
                sorting_order: -5,
                parent_group_slot: 0,
                fallback_pos: [0.0, 0.0, 2.0],
                sort_at_root: 1,
                enabled: 1,
                ..Default::default()
            },
            NativeSortingGroupDesc {
                instance_id: 103,
                sorting_layer_value: 5,
                sorting_order: 99,
                parent_group_slot: 0,
                fallback_pos: [0.0, 0.0, 1.0],
                sort_at_root: 0,
                enabled: 0,
                ..Default::default()
            },
        ]);

        rw.draw_table_mut(2).reset(1);
        let mut add_r = |sorting_order: i32, group_slot: i32, mat: u64| -> u32 {
            let s = rw.renderers.add(
                RENDERER_FLAG_ALIVE,
                0,
                1,
                1,
                0,
                -1,
                0,
                1,
                ptr::null_mut(),
                0,
                [0.0; 3],
                [1.0; 3],
                [0.0, 0.0, 1.0],
                [1.0; 3],
            );
            rw.renderers.set_sorting(s, sorting_order, 0, group_slot);
            let mut e = make_entry(
                s as u64 + 1,
                0,
                mat,
                s + 1,
                1,
                0,
                0,
                ENTRY_FLAG_HAS_MODEL,
                1,
            );
            e.renderer_slot = s;
            e.queue = 3000;
            e.queue_key = 3000u32 ^ 0x8000_0000;
            e.sorting_order = sorting_order;
            let mut seq = 1i64;
            rw.draw_table_mut(2).set_slot(
                s,
                1,
                DRAW_SLOT_NATIVE,
                ptr::null_mut(),
                0,
                0,
                &[e],
                None,
                false,
                0,
                5000,
                true,
                0x8000_0000,
                0.0,
                0,
                0,
                &mut seq,
            );
            s
        };
        // s_in_inner: inside Group 0 -> Group 1 (effective outer layer 1, order 10)
        let s_in_inner = add_r(-100, 1, 1000);
        // s_root_break: inside Group 2 (sortAtRoot=1 -> effective layer 0, order -5) -> MUST sort BEFORE ungrouped (layer 0, order 0)!
        let s_root_break = add_r(500, 2, 2000);
        // s_ungrouped: layer 0, order 0 -> sorts after s_root_break, before Group 0!
        let s_ungrouped = add_r(0, -1, 3000);
        // s_disabled_child: inside disabled Group 3 -> inherits Group 0 (layer 1, order 10);
        // inside Group 0 it compares directly against Group 1 (layer 0, order 1) with its own order 50 -> sorts AFTER s_in_inner!
        let s_disabled_child = add_r(50, 3, 4000);

        let vis = [s_in_inner, s_root_break, s_ungrouped, s_disabled_child];
        let p = NativeVisibleEmitParams {
            stamp: 1,
            layer_mask: 1,
            rendering_layer_mask: 1,
            range_low: 0,
            range_high: 5000,
            sorting_criteria: SORT_CRITERIA_SORTING_LAYER
                | SORT_CRITERIA_RENDER_QUEUE
                | SORT_CRITERIA_BACK_TO_FRONT,
            use_queue: 1,
            can_direct_emit: 1,
            all_sorting_layers: 1,
            cam_pos: [0.0; 3],
            cam_axis: [0.0, 0.0, 1.0],
            default_rendering_layer_mask: 1,
            rendering_layer_str_id: 1,
            sequence_start: 1,
            ..Default::default()
        };
        let res = unsafe { collect_and_emit_visible(&mut rw, 2, &vis, &p) };
        assert_eq!(res.emitted_direct, 1);
        let dt = rw.draw_table_mut(2);
        let mats: Vec<u64> = dt
            .sort_keys
            .iter()
            .map(|k| dt.entries[k.index as usize].material_handle)
            .collect();
        // Exact order: s_root_break (2000) -> s_ungrouped (3000) -> s_in_inner (1000) -> s_disabled_child (4000)
        assert_eq!(mats, vec![2000, 3000, 1000, 4000]);

        // Layer filtering: only sorting layer 1 -> keeps Group 0 members (s_in_inner, s_disabled_child) and excludes s_root_break (layer 0) & s_ungrouped (layer 0)!
        let mut p_filtered = p;
        p_filtered.all_sorting_layers = 0;
        p_filtered.sorting_layer_min = 1;
        p_filtered.sorting_layer_max = 1;
        let _ = unsafe { collect_and_emit_visible(&mut rw, 2, &vis, &p_filtered) };
        let dt = rw.draw_table_mut(2);
        let filtered_mats: Vec<u64> = dt
            .sort_keys
            .iter()
            .map(|k| dt.entries[k.index as usize].material_handle)
            .collect();
        assert_eq!(filtered_mats, vec![1000, 4000]);
    }

    #[test]
    fn non_transitive_transparent_sort_stays_safe_and_complete() {
        let levels = [NativeSortLevel {
            id: 300,
            sorting_layer: 0,
            sorting_order: 0,
            distance: 5.0,
        }];
        let mut keys = Vec::with_capacity(20);
        for i in 0..20 {
            let mut k = NativeSortKey {
                index: i,
                ..Default::default()
            };
            if i == 0 {
                k.queue = 3000;
                k.distance = 5.0;
                k.sequence = 0;
            } else if i == 9 {
                k.queue = 2500;
                k.distance = 5.0;
                k.sequence = 0;
                k.group_level_start = 0;
                k.group_level_count = 1;
            } else if i == 19 {
                k.queue = 2000;
                k.distance = 5.0;
                k.sequence = 1;
            } else {
                k.queue = 3000;
                k.distance = 1.0;
                k.sequence = (i + 10) as i64;
            }
            keys.push(k);
        }
        sort_keys_in_place(
            &mut keys,
            &levels,
            SORT_CRITERIA_SORTING_LAYER | SORT_CRITERIA_RENDER_QUEUE | SORT_CRITERIA_BACK_TO_FRONT,
        );
        let mut idxs: Vec<i32> = keys.iter().map(|k| k.index).collect();
        idxs.sort_unstable();
        assert_eq!(idxs, (0..20).collect::<Vec<i32>>());
    }

    #[test]
    fn per_object_data_emits_lights_lightmaps_probes_and_reflections() {
        let mut rw = RenderWorld::default();
        rw.draw_string_ids = make_string_ids();
        let s0 = rw.renderers.add(
            RENDERER_FLAG_ALIVE | RENDERER_FLAG_LIGHTMAPPED,
            0,
            1,
            1,
            0,
            -1,
            0,
            1,
            ptr::null_mut(),
            0,
            [0.0; 3],
            [1.0; 3],
            [0.0, 0.0, 2.0],
            [1.0; 3],
        );
        let s1 = rw.renderers.add(
            RENDERER_FLAG_ALIVE,
            0,
            1,
            1,
            0,
            -1,
            0,
            1,
            ptr::null_mut(),
            0,
            [0.0; 3],
            [1.0; 3],
            [0.0, 0.0, 50.0], // outside point light range!
            [1.0; 3],
        );

        let point_light = NativePreparedLight {
            mapped_index: 3,
            light_type: 2, // Point
            culling_mask: !0,
            in_lightmap: 0,
            position: [0.0, 0.0, 2.0],
            range_sq: 25.0,
            falloff_factor: 1.0,
            brightness: 2.0,
            ..Default::default()
        };
        rw.per_object_lights
            .set(true, true, false, !0, false, &[point_light], &[], &[], &[]);

        rw.draw_table_mut(3).reset(1);
        let mut seq = 1i64;
        let mut e0 = make_entry(10, 0, 20, 1, 1, 0, 0, ENTRY_FLAG_HAS_MODEL, 1);
        e0.renderer_slot = s0;
        let lm_lighting = NativeSlotLighting {
            flags: SLOT_LIGHT_HAS_LIGHTMAP | SLOT_LIGHT_ZERO_SH | SLOT_LIGHT_HAS_REFLECTION,
            lightmap_index: 0,
            keyword_bits: KW_BIT_LIGHTMAP_ON,
            lightmap_color: 901,
            lightmap_st: [0.5, 0.5, 0.25, 0.25],
            lightmap_hdr: [1.0, 1.0, 0.0, 0.0],
            spec_cube0: 902,
            spec_cube1: 903,
            ..Default::default()
        };
        rw.draw_table_mut(3).set_slot(
            s0,
            1,
            DRAW_SLOT_NATIVE,
            ptr::null_mut(),
            0,
            0,
            &[e0],
            Some(&lm_lighting),
            false,
            0,
            5000,
            true,
            0x8000_0000,
            0.0,
            0,
            0,
            &mut seq,
        );

        let mut e1 = make_entry(11, 0, 21, 2, 2, 0, 0, ENTRY_FLAG_HAS_MODEL, 1);
        e1.renderer_slot = s1;
        let sh_lighting = NativeSlotLighting {
            flags: SLOT_LIGHT_HAS_SH | SLOT_LIGHT_HAS_OCCLUSION,
            lightmap_index: -1,
            sh: [[0.1, 0.2, 0.3, 0.4]; 7],
            probes_occlusion: [1.0, 0.5, 1.0, 1.0],
            ..Default::default()
        };
        rw.draw_table_mut(3).set_slot(
            s1,
            1,
            DRAW_SLOT_NATIVE,
            ptr::null_mut(),
            0,
            0,
            &[e1],
            Some(&sh_lighting),
            false,
            0,
            5000,
            true,
            0x8000_0000,
            0.0,
            0,
            0,
            &mut seq,
        );

        let p = NativeVisibleEmitParams {
            stamp: 1,
            layer_mask: 1,
            rendering_layer_mask: 1,
            range_low: 0,
            range_high: 5000,
            sorting_criteria: SORT_CRITERIA_RENDER_QUEUE | SORT_CRITERIA_OPTIMIZE_STATE_CHANGES,
            per_object_data: PER_OBJECT_LIGHT_DATA
                | PER_OBJECT_LIGHT_INDICES
                | PER_OBJECT_LIGHTMAPS
                | PER_OBJECT_LIGHT_PROBE
                | PER_OBJECT_OCCLUSION_PROBE
                | PER_OBJECT_REFLECTION_PROBES,
            use_queue: 1,
            optimize_state: 1,
            can_direct_emit: 1,
            all_sorting_layers: 1,
            default_rendering_layer_mask: 1,
            rendering_layer_str_id: 1,
            sequence_start: 1,
            ..Default::default()
        };
        let res = unsafe { collect_and_emit_visible(&mut rw, 3, &[s0, s1], &p) };
        assert_eq!(res.emitted_direct, 1);
        let dt = rw.draw_table_mut(3);
        assert_eq!(dt.segments[0].draw_commands, 2);
        // Must have toggled LIGHTMAP_ON (kw_ids[1] = 28) ON before s0 and OFF before s1!
        let bytes = &dt.stream_bytes;
        let kw_on = [GFX_OP_KEYWORD, 28, 0, 0, 0, 1];
        let kw_off = [GFX_OP_KEYWORD, 28, 0, 0, 0, 0];
        assert!(bytes.windows(6).any(|w| w == kw_on));
        assert!(bytes.windows(6).any(|w| w == kw_off));
    }

    #[test]
    fn builtin_rp_forward_base_add_and_shadow_caster_passes() {
        let mut rw = RenderWorld::default();
        rw.draw_string_ids = make_string_ids();
        let s0 = rw.renderers.add(
            RENDERER_FLAG_ALIVE,
            0,
            1,
            1,
            0,
            -1,
            0,
            1,
            ptr::null_mut(),
            0,
            [0.0; 3],
            [1.0; 3],
            [0.0, 0.0, 2.0],
            [1.0; 3],
        );
        let point = NativeBuiltinLight {
            tex0: 777,
            tex_b0: 0,
            prepared: NativePreparedLight {
                mapped_index: 0,
                light_type: 2, // Point
                culling_mask: !0,
                position: [0.0, 0.0, 2.0],
                range_sq: 100.0,
                falloff_factor: 0.25,
                brightness: 2.0,
                ..Default::default()
            },
            world_to_light: IDENTITY_MATRIX,
            color: [1.0, 0.5, 0.25, 1.0],
            occlusion_selector: [1.0, 0.0, 0.0, 0.0],
            range: 10.0,
            render_mode: RENDER_MODE_FORCE_PIXEL,
            kw_kind: 0, // POINT
            is_main: 0,
            ..Default::default()
        };
        rw.builtin_lights.set(4, true, [[0.0; 4]; 7], &[point]);

        rw.draw_table_mut(4).reset(1);
        let mut seq = 1i64;
        let mut e = make_entry(
            10,
            0,
            20,
            1,
            1,
            0,
            0,
            ENTRY_FLAG_HAS_MODEL | ENTRY_FLAG_IS_LIT | ENTRY_FLAG_RECEIVES_SHADOWS,
            1,
        );
        e.renderer_slot = s0;
        e.explicit_pass = 2; // e.g., ShadowCaster pass index 2
        e.forward_add_pass = 1;
        rw.draw_table_mut(4).set_slot(
            s0,
            1,
            DRAW_SLOT_NATIVE,
            ptr::null_mut(),
            0,
            0,
            &[e],
            None,
            false,
            0,
            5000,
            true,
            0x8000_0000,
            0.0,
            0,
            0,
            &mut seq,
        );

        // 1. Built-in ForwardBase + ForwardAdd: must emit 2 draws (ForwardBase=-1 + ForwardAdd=1)
        // with SHADOWS_SCREEN (kw_ids[7]=34) on ForwardBase and POINT (kw_add_light[0]=47) on ForwardAdd!
        let p_fwd = NativeVisibleEmitParams {
            stamp: 1,
            layer_mask: 1,
            rendering_layer_mask: 1,
            range_low: 0,
            range_high: 2500,
            sorting_criteria: SORT_MODE_BUILTIN_CAMERA,
            pass_mode: PASS_MODE_BUILTIN_FORWARD,
            use_queue: 1,
            can_direct_emit: 1,
            all_sorting_layers: 1,
            sequence_start: 1,
            ..Default::default()
        };
        let res = unsafe { collect_and_emit_visible(&mut rw, 4, &[s0], &p_fwd) };
        assert_eq!(res.emitted_direct, 1);
        let dt = rw.draw_table_mut(4);
        assert_eq!(dt.segments[0].draw_commands, 2);
        assert_eq!(dt.segments[0].draws, 2);
        let shadows_on = [GFX_OP_KEYWORD, 34, 0, 0, 0, 1];
        let point_on = [GFX_OP_KEYWORD, 47, 0, 0, 0, 1];
        let point_off = [GFX_OP_KEYWORD, 47, 0, 0, 0, 0];
        assert!(dt.stream_bytes.windows(6).any(|w| w == shadows_on));
        assert!(dt.stream_bytes.windows(6).any(|w| w == point_on));
        assert!(dt.stream_bytes.windows(6).any(|w| w == point_off));

        // 2. Built-in Explicit pass (ShadowCaster / Deferred / DepthNormals): emits 1 draw with explicit_pass=2!
        let p_exp = NativeVisibleEmitParams {
            pass_mode: PASS_MODE_EXPLICIT,
            ..p_fwd
        };
        let res2 = unsafe { collect_and_emit_visible(&mut rw, 4, &[s0], &p_exp) };
        assert_eq!(res2.emitted_direct, 1);
        let dt = rw.draw_table_mut(4);
        assert_eq!(dt.segments[0].draw_commands, 1);
        assert_eq!(dt.stream_bytes[0], GFX_OP_DRAW);
        let pass_written = i32::from_le_bytes(dt.stream_bytes[21..25].try_into().unwrap());
        assert_eq!(pass_written, 2);
    }

    static TEST_SINK_LOG: Mutex<Vec<Vec<u8>>> = Mutex::new(Vec::new());
    static TEST_SINK_LOCK: Mutex<()> = Mutex::new(());

    extern "C" fn mock_direct_sink(bytes: *const u8, len: usize) -> u32 {
        let slice = unsafe { std::slice::from_raw_parts(bytes, len) };
        TEST_SINK_LOG.lock().unwrap().push(slice.to_vec());
        1
    }

    #[test]
    fn direct_rust_to_rust_sink_submits_without_copy_and_preserves_order() {
        let _guard = TEST_SINK_LOCK.lock().unwrap();
        TEST_SINK_LOG.lock().unwrap().clear();
        set_direct_stream_sink(Some(mock_direct_sink));
        assert!(has_direct_stream_sink());

        let mut rw = RenderWorld::default();
        rw.draw_table_mut(5).reset(1);
        let mut seq = 1i64;
        let e = make_entry(10, 0, 20, 1, 1, 0, 0, ENTRY_FLAG_HAS_MODEL, 1);
        rw.draw_table_mut(5).set_slot(
            0,
            1,
            DRAW_SLOT_NATIVE,
            ptr::null_mut(),
            0,
            0,
            &[e],
            None,
            true,
            0,
            5000,
            true,
            0x8000_0000,
            0.0,
            0,
            0,
            &mut seq,
        );
        let params = NativeShadowEmitParams {
            stamp: 1,
            range_low: 0,
            range_high: 5000,
            use_queue: 1,
            optimize_state: 1,
            can_direct_emit: 1,
            direct_submit: 1,
            default_rendering_layer_mask: 1,
            rendering_layer_str_id: 1,
            sequence_start: seq,
            ..Default::default()
        };
        let res = sort_and_emit_mixed(&mut rw, 5, &params, &[], &[]);
        assert_eq!(res.emitted_direct, 1);
        assert_eq!(res.submitted_direct, 1);

        // Also test explicit `submit_segment(0)` for mixed-list segment submission.
        assert!(rw.draw_table_mut(5).submit_segment(0));

        let captured = TEST_SINK_LOG.lock().unwrap().clone();
        set_direct_stream_sink(None);
        assert!(!has_direct_stream_sink());

        assert_eq!(captured.len(), 2);
        assert_eq!(captured[0], rw.draw_table_mut(5).stream_bytes);
        assert_eq!(captured[1], rw.draw_table_mut(5).stream_bytes);
    }

    #[test]
    fn draw_table_ffi_struct_layouts() {
        use std::mem::{offset_of, size_of};
        assert_eq!(size_of::<NativeDrawEntry>(), 192);
        assert_eq!(offset_of!(NativeDrawEntry, state_mat), 32);
        assert_eq!(offset_of!(NativeDrawEntry, triangles), 40);
        assert_eq!(offset_of!(NativeDrawEntry, queue_key), 56);
        assert_eq!(offset_of!(NativeDrawEntry, renderer_slot), 104);
        assert_eq!(offset_of!(NativeDrawEntry, model), 128);

        assert_eq!(size_of::<NativeSortKey>(), 88);
        assert_eq!(offset_of!(NativeSortKey, queue_dist), 8);
        assert_eq!(offset_of!(NativeSortKey, sequence), 40);
        assert_eq!(offset_of!(NativeSortKey, shader_id), 48);
        assert_eq!(offset_of!(NativeSortKey, index), 56);
        assert_eq!(offset_of!(NativeSortKey, distance), 64);
        assert_eq!(offset_of!(NativeSortKey, group_level_count), 84);
        assert_eq!(offset_of!(NativeSortKey, sort_flags), 86);

        assert_eq!(size_of::<NativeShadowEmitParams>(), 56);
        assert_eq!(offset_of!(NativeShadowEmitParams, stamp), 8);
        assert_eq!(offset_of!(NativeShadowEmitParams, sorting_criteria), 20);
        assert_eq!(offset_of!(NativeShadowEmitParams, direct_submit), 46);

        assert_eq!(size_of::<NativeVisibleEmitParams>(), 96);
        assert_eq!(offset_of!(NativeVisibleEmitParams, stamp), 8);
        assert_eq!(offset_of!(NativeVisibleEmitParams, sorting_criteria), 28);
        assert_eq!(offset_of!(NativeVisibleEmitParams, cam_pos), 48);
        assert_eq!(offset_of!(NativeVisibleEmitParams, cam_axis), 60);
        assert_eq!(offset_of!(NativeVisibleEmitParams, distance_axis_mode), 84);
        assert_eq!(offset_of!(NativeVisibleEmitParams, direct_submit), 88);

        assert_eq!(size_of::<NativeEmitSegment>(), 88);
        assert_eq!(offset_of!(NativeEmitSegment, first_material), 48);
        assert_eq!(offset_of!(NativeEmitSegment, first_srp_key), 64);

        assert_eq!(size_of::<NativeShadowEmitResult>(), 136);
        assert_eq!(offset_of!(NativeShadowEmitResult, stream_bytes_ptr), 8);
        assert_eq!(offset_of!(NativeShadowEmitResult, vis_count), 80);
        assert_eq!(offset_of!(NativeShadowEmitResult, submitted_direct), 104);

        assert_eq!(size_of::<NativeSlotLighting>(), 344);
        assert_eq!(offset_of!(NativeSlotLighting, flags), 40);
        assert_eq!(offset_of!(NativeSlotLighting, lightmap_st), 56);
        assert_eq!(offset_of!(NativeSlotLighting, sh), 88);

        assert_eq!(size_of::<NativeDrawStringIds>(), 204);
        assert_eq!(size_of::<NativeBuiltinLight>(), 352);
        assert_eq!(size_of::<NativeSortingGroupDesc>(), 48);
        assert_eq!(size_of::<NativeSortLevel>(), 16);
    }

    #[test]
    fn refresh_rejects_rect_hierarchy_and_compaction_scrubs_cached_slots() {
        let header = crate::world::create_root(false, 100, 4);
        unsafe {
            let child = crate::hierarchy::append_node(
                &mut *header,
                0,
                [1.0, 2.0, 3.0],
                [0.0, 0.0, 0.0, 1.0],
                [1.0, 1.0, 1.0],
                1,
                1,
                0,
                101,
            );
            assert_eq!(child, 1);
            crate::hierarchy::ensure_world(&mut *header, 1, true);

            let mut dt = DrawTable::default();
            let entry = make_entry(10, 20, 2000, 1, 0, 0, 0, ENTRY_FLAG_HAS_MODEL, 1);
            let mut seq = 0i64;
            dt.set_slot(
                0,
                1,
                DRAW_SLOT_NATIVE,
                header,
                1,
                1,
                &[entry],
                None,
                false,
                0,
                5000,
                true,
                0x8000_0000,
                0.0,
                0,
                0,
                &mut seq,
            );
            assert_eq!(dt.slots[0].kind, DRAW_SLOT_NATIVE);
            assert!(dt.refresh_slot_transform(0, true));

            (*header).flags |= HIERARCHY_FLAG_HAS_RECT;
            assert!(!dt.refresh_slot_transform(0, true));
            (*header).flags &= !HIERARCHY_FLAG_HAS_RECT;
            assert!(dt.refresh_slot_transform(0, true));

            dt.scrub_transform_header(header);
            assert_eq!(dt.slots[0].kind, DRAW_SLOT_UNCACHED);
            assert!(dt.slots[0].model_header.is_null());

            crate::world::destroy_hierarchy(header);
        }
    }

    #[test]
    fn builtin_spherical_sh_matches_unity_irradiance_and_probe_blending_invalidates_on_move() {
        // 1. Verify directional spherical harmonic light matches Unity's `SphericalHarmonicsL2`
        // (16/17 irradiance normalization + L2 zonal `(z^2 - 1/3)` offset).
        let mut rw = RenderWorld::default();
        let slot = rw.renderers.add(
            0,
            0,
            1,
            1,
            0,
            -1,
            0,
            0,
            ptr::null_mut(),
            0,
            [0.0; 3],
            [0.5; 3],
            [0.0; 3],
            [0.5; 3],
        );
        let dir_light = NativeBuiltinLight {
            tex0: 0,
            tex_b0: 0,
            prepared: crate::light_indexing::NativePreparedLight {
                light_type: LIGHT_TYPE_DIRECTIONAL,
                culling_mask: -1,
                ..Default::default()
            },
            world_to_light: IDENTITY_MATRIX,
            color: [1.0, 0.5, 0.25, 1.0],
            occlusion_selector: [0.0; 4],
            // Light forward = (0, 0, -1) => direction to light = (0, 0, +1).
            forward: [0.0, 0.0, -1.0],
            range: 10.0,
            render_mode: 0,
            kw_kind: 2,
            is_main: 0,
            _pad0: [0; 2],
        };
        let mut store = BuiltinLightStore::default();
        store.set(0, false, [[0.0; 4]; 7], &[dir_light]);
        store.spherical_indices.push((0, 1.0));
        let sh = compute_builtin_spherical_sh(&store, &rw.renderers, slot as usize);
        // For dir = (0, 0, 1), col = (1, 0.5, 0.25), intensity = 0.5 (scale = 1.0):
        // c0 = 2.956793 * 0.2820948 * 0.28209478 = 0.23529412 (= 4/17)
        // c2 = 2.956793 * 0.48860252 * 0.32573497 = 0.47058824 (= 8/17)
        // c6 = 2.956793 * (2/3 * 0.9461747) * 0.07884789 = 0.14705883 (= 5/34)
        // SHAr = (0, 0, c2, c0 - c6), SHBr = (0, 0, 3*c6, 0), SHC = (0, 0, 0, 0)
        assert!(
            (sh[0][2] - (8.0 / 17.0)).abs() < 1e-5,
            "SHAr.z={}",
            sh[0][2]
        );
        assert!(
            (sh[0][3] - ((4.0 / 17.0) - (5.0 / 34.0))).abs() < 1e-5,
            "SHAr.w={}",
            sh[0][3]
        );
        assert!(
            (sh[3][2] - (15.0 / 34.0)).abs() < 1e-5,
            "SHBr.z={}",
            sh[3][2]
        );
        // Control at z = 0 (dir = (1, 0, 0)): SHAr.w MUST be positive (~0.30882353), NOT negative!
        store.lights[0].forward = [-1.0, 0.0, 0.0];
        let sh_x = compute_builtin_spherical_sh(&store, &rw.renderers, slot as usize);
        assert!(
            (sh_x[0][3] - (21.0 / 68.0)).abs() < 1e-5,
            "SHAr.w(x)={}",
            sh_x[0][3]
        );
        assert!(
            (sh_x[3][2] - (-15.0 / 68.0)).abs() < 1e-5,
            "SHBr.z(x)={}",
            sh_x[3][2]
        );

        // 2. Verify `SLOT_LIGHT_USES_PROBE_BLENDING` invalidates cached slot on transform move.
        unsafe {
            let header = crate::world::create_root(false, 200, 4);
            let child = crate::hierarchy::append_node(
                &mut *header,
                0,
                [0.0, 0.0, 0.0],
                [0.0, 0.0, 0.0, 1.0],
                [1.0, 1.0, 1.0],
                1,
                1,
                0,
                201,
            ) as u32;
            crate::hierarchy::ensure_world(&mut *header, child, true);
            let ver0 = *(*header).versions.add(child as usize);

            let mut dt = DrawTable::default();
            let entry = make_entry(10, 20, 2000, 1, 0, 0, 0, ENTRY_FLAG_HAS_MODEL, 1);
            let mut seq = 0i64;
            let probe_light = NativeSlotLighting {
                flags: SLOT_LIGHT_USES_PROBE_BLENDING | SLOT_LIGHT_HAS_SH,
                ..Default::default()
            };
            // Slot 0: uses probe blending; Slot 1 (control): static/no probe blending.
            dt.set_slot(
                0,
                1,
                DRAW_SLOT_NATIVE,
                header,
                child,
                ver0,
                &[entry],
                Some(&probe_light),
                false,
                0,
                5000,
                true,
                0x8000_0000,
                0.0,
                0,
                0,
                &mut seq,
            );
            dt.set_slot(
                1,
                1,
                DRAW_SLOT_NATIVE,
                header,
                child,
                ver0,
                &[entry],
                None,
                false,
                0,
                5000,
                true,
                0x8000_0000,
                0.0,
                0,
                0,
                &mut seq,
            );
            // Stationary: both stay cached.
            assert!(dt.refresh_slot_transform(0, true));
            assert!(dt.refresh_slot_transform(1, true));

            // Move node -> version increments: probe-blended slot invalidates (false), control updates in-place (true).
            *(*header).local_pos.add(child as usize) = [5.0, 0.0, 0.0];
            crate::hierarchy::mark_subtree_dirty(&mut *header, child, true);
            assert!(!dt.refresh_slot_transform(0, true));
            assert!(dt.refresh_slot_transform(1, true));
            crate::world::destroy_hierarchy(header);
        }

        // 3. Verify `SortingGroupTable::sync` clears stale `level_ranges` on shrink.
        let mut sgt = crate::render_world::SortingGroupTable::default();
        let g = crate::render_world::NativeSortingGroupDesc {
            instance_id: 1,
            sorting_layer_value: 2,
            sorting_order: 3,
            parent_group_slot: -1,
            enabled: 1,
            ..Default::default()
        };
        sgt.sync(&[g, g]);
        sgt.prepare_for_camera([0.0; 3], [0.0, 0.0, 1.0], 0, true);
        assert_eq!(sgt.level_range(0), (0, 1));
        sgt.sync(&[g]);
        assert_eq!(sgt.level_range(0), (0, 0));
    }

    struct Lcg(u64);
    impl Lcg {
        fn next_u64(&mut self) -> u64 {
            self.0 = self
                .0
                .wrapping_mul(6364136223846793005)
                .wrapping_add(1442695040888963407);
            self.0
        }
        fn next_u32(&mut self) -> u32 {
            (self.next_u64() >> 32) as u32
        }
    }

    fn make_fuzz_keys(
        rng: &mut Lcg,
        n: usize,
        realistic_urp: bool,
        shuffled_seq: bool,
        with_edge_floats: bool,
        allow_dup_seq: bool,
    ) -> Vec<NativeSortKey> {
        const EDGE_FLOATS: [f32; 16] = [
            f32::NEG_INFINITY,
            -f32::MAX,
            -1000.5,
            -1.0,
            -f32::MIN_POSITIVE,
            -f32::from_bits(1),
            -0.0,
            0.0,
            f32::from_bits(1),
            f32::MIN_POSITIVE,
            1.0,
            1000.5,
            f32::MAX,
            f32::INFINITY,
            f32::NAN,
            f32::from_bits(0xFFC0_0007),
        ];
        let mut out = Vec::with_capacity(n);
        for i in 0..n {
            let (layer, order, queue, prio, shader, variant, state_mat, mesh, submesh, dist) =
                if realistic_urp {
                    let q = if (rng.next_u32() % 20) == 0 {
                        2450
                    } else {
                        2000
                    };
                    let d = ((rng.next_u32() % 10000) as f32) * 0.01;
                    let sh = (rng.next_u32() % 5) + 1;
                    let var_idx = (rng.next_u32() % 15) as u64;
                    let var = var_idx.wrapping_mul(0x9E37_79B9_7F4A_7C15) ^ 0xA5A5_5A5A_1234_5678;
                    let mat_id = (rng.next_u32() % 60) + 1;
                    let lm_bits = ((rng.next_u32() % 4) as u64) << 34;
                    let sm = lm_bits | ((mat_id ^ 0x8000_0000) as u64);
                    let m = ((rng.next_u32() % 300) + 1) as u64;
                    let sub = rng.next_u32() % 3;
                    (0i32, 0i32, q, 0i32, sh ^ 0x8000_0000, var, sm, m, sub, d)
                } else {
                    let layer = match rng.next_u32() % 6 {
                        0 => i32::MIN,
                        1 => -5,
                        2 | 3 => 0,
                        4 => 3,
                        _ => i32::MAX,
                    };
                    let order = match rng.next_u32() % 5 {
                        0 => i32::MIN,
                        1 => -10,
                        2 => 0,
                        3 => 10,
                        _ => i32::MAX,
                    };
                    let queue = match rng.next_u32() % 6 {
                        0 => 1000,
                        1 => 2000,
                        2 => 2450,
                        3 => 2500,
                        4 => 3000,
                        _ => 4000,
                    };
                    let prio = (rng.next_u32() % 7) as i32 - 3;
                    let sh = rng.next_u32();
                    let var = if (rng.next_u32() % 3) == 0 {
                        (rng.next_u32() % 8) as u64
                    } else {
                        rng.next_u64()
                    };
                    let sm = rng.next_u64();
                    let m = if (rng.next_u32() % 2) == 0 {
                        (rng.next_u32() % 16) as u64
                    } else {
                        rng.next_u64()
                    };
                    let sub = rng.next_u32();
                    let d = if with_edge_floats && (rng.next_u32() % 4) == 0 {
                        EDGE_FLOATS[(rng.next_u32() as usize) % EDGE_FLOATS.len()]
                    } else {
                        ((rng.next_u32() as i32) % 2000) as f32 * 0.125
                    };
                    (layer, order, queue, prio, sh, var, sm, m, sub, d)
                };
            let seq = if allow_dup_seq {
                (rng.next_u32() % 8) as i64 - 4
            } else if shuffled_seq {
                match rng.next_u32() % 16 {
                    0 => i64::MIN + (i as i64),
                    1 => i64::MAX - (i as i64),
                    _ => (rng.next_u64() as i64) & !0xFFFF | (i as i64 & 0xFFFF),
                }
            } else {
                i as i64
            };
            let high_key = ((i32_to_u32_asc(layer) as u64) << 32) | (i32_to_u32_asc(order) as u64);
            let qk = i32_to_u32_asc(queue);
            let dk = (quantize_opaque_distance(dist) as u32) ^ 0x8000_0000;
            out.push(NativeSortKey {
                high_key,
                queue_dist: ((qk as u64) << 32) | (dk as u64),
                variant_key: variant,
                state_mat,
                mesh,
                sequence: seq,
                shader_id: shader,
                submesh_or_index_start: submesh,
                index: i as i32,
                renderer_priority: prio,
                distance: dist,
                group_level_start: 0,
                queue,
                sorting_layer: layer,
                sorting_order: order,
                group_level_count: 0,
                sort_flags: 0,
            });
        }
        out
    }

    #[test]
    fn f32_sortable_key_matches_cmp_f32_csharp_exhaustively() {
        let vals = [
            f32::NAN,
            -f32::NAN,
            f32::from_bits(0x7FC0_0001),
            f32::from_bits(0x7F80_0001),
            f32::from_bits(0xFFC0_0005),
            f32::from_bits(0xFF80_0001),
            f32::from_bits(0xFFFF_FFFF),
            f32::NEG_INFINITY,
            -f32::MAX,
            -1e10,
            -1.0,
            -f32::MIN_POSITIVE,
            -f32::from_bits(0x007F_FFFF),
            -f32::from_bits(1),
            -0.0,
            0.0,
            f32::from_bits(1),
            f32::from_bits(0x007F_FFFF),
            f32::MIN_POSITIVE,
            1.0,
            1e10,
            f32::MAX,
            f32::INFINITY,
        ];
        for &a in &vals {
            for &b in &vals {
                assert_eq!(
                    f32_to_u32_asc(a).cmp(&f32_to_u32_asc(b)),
                    cmp_f32_csharp(a, b),
                    "asc mismatch for a={a:?} ({:#010x}) b={b:?} ({:#010x})",
                    a.to_bits(),
                    b.to_bits()
                );
                assert_eq!(
                    f32_to_u32_desc(a).cmp(&f32_to_u32_desc(b)),
                    cmp_f32_csharp(b, a),
                    "desc mismatch for a={a:?} ({:#010x}) b={b:?} ({:#010x})",
                    a.to_bits(),
                    b.to_bits()
                );
            }
        }
    }

    #[test]
    fn radix_sort_matches_introsort_across_all_criteria_and_edge_cases() {
        let common_opaque = SORT_CRITERIA_SORTING_LAYER
            | SORT_CRITERIA_RENDER_QUEUE
            | SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK
            | SORT_CRITERIA_OPTIMIZE_STATE_CHANGES;
        let common_transparent = SORT_CRITERIA_SORTING_LAYER
            | SORT_CRITERIA_RENDER_QUEUE
            | SORT_CRITERIA_BACK_TO_FRONT
            | SORT_CRITERIA_OPTIMIZE_STATE_CHANGES;
        let criteria_list = [
            SORT_CRITERIA_NONE,
            common_opaque,
            common_transparent,
            SORT_CRITERIA_BACK_TO_FRONT,
            SORT_CRITERIA_SORTING_LAYER,
            SORT_CRITERIA_RENDER_QUEUE,
            SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK,
            SORT_CRITERIA_OPTIMIZE_STATE_CHANGES,
            SORT_CRITERIA_RENDER_QUEUE | SORT_CRITERIA_OPTIMIZE_STATE_CHANGES,
            SORT_CRITERIA_RENDER_QUEUE | SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK,
            SORT_CRITERIA_RENDER_QUEUE | SORT_CRITERIA_BACK_TO_FRONT,
            SORT_CRITERIA_RENDERER_PRIORITY,
            SORT_CRITERIA_SORTING_LAYER
                | SORT_CRITERIA_RENDER_QUEUE
                | SORT_CRITERIA_RENDERER_PRIORITY
                | SORT_CRITERIA_OPTIMIZE_STATE_CHANGES
                | SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK,
            SORT_CRITERIA_SORTING_LAYER
                | SORT_CRITERIA_RENDER_QUEUE
                | SORT_CRITERIA_RENDERER_PRIORITY
                | SORT_CRITERIA_BACK_TO_FRONT,
            SORT_CRITERIA_SORTING_LAYER
                | SORT_CRITERIA_RENDER_QUEUE
                | SORT_CRITERIA_RENDERER_PRIORITY
                | SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK,
            SORT_CRITERIA_SORTING_LAYER
                | SORT_CRITERIA_RENDER_QUEUE
                | SORT_CRITERIA_RENDERER_PRIORITY,
            SORT_MODE_BUILTIN_CAMERA,
        ];

        let mut rng = Lcg(0xDEAD_BEEF_CAFE_BABE);
        let mut scratch = SortScratch::default();

        // 1. Unique-sequence exact identity check across sizes and distributions.
        for &n in &[0usize, 1, 2, 15, 16, 17, 32, 33, 64, 257, 700] {
            for &(realistic, shuffled_seq, edge_floats) in &[
                (true, false, false),
                (false, false, true),
                (false, true, true),
            ] {
                let base = make_fuzz_keys(&mut rng, n, realistic, shuffled_seq, edge_floats, false);
                for &crit in &criteria_list {
                    let mut expected = base.clone();
                    sort_keys_introsort(&mut expected, &[], crit);

                    let mut actual_slice = base.clone();
                    sort_keys_in_place(&mut actual_slice, &[], crit);

                    let mut actual_vec = base.clone();
                    sort_keys_vec_with_scratch(&mut actual_vec, &[], crit, &mut scratch);

                    let exp_ids: Vec<i32> = expected.iter().map(|k| k.index).collect();
                    let act_slice_ids: Vec<i32> = actual_slice.iter().map(|k| k.index).collect();
                    let act_vec_ids: Vec<i32> = actual_vec.iter().map(|k| k.index).collect();
                    assert_eq!(
                        act_slice_ids, exp_ids,
                        "sort_keys_in_place mismatch (n={n}, crit={crit:#x}, realistic={realistic}, shuffled={shuffled_seq})"
                    );
                    assert_eq!(
                        act_vec_ids, exp_ids,
                        "sort_keys_vec_with_scratch mismatch (n={n}, crit={crit:#x}, realistic={realistic}, shuffled={shuffled_seq})"
                    );
                }
            }
        }

        // 2. Duplicate-sequence exact tie-break identity check (matches .NET `Array.Sort` IntroSort
        // even when many items tie on every key including `sequence`).
        let dup_base = make_fuzz_keys(&mut rng, 400, false, false, true, true);
        for &crit in &criteria_list {
            if crit == SORT_CRITERIA_NONE {
                continue;
            }
            let mut expected = dup_base.clone();
            sort_keys_introsort(&mut expected, &[], crit);
            let mut actual = dup_base.clone();
            sort_keys_in_place(&mut actual, &[], crit);
            assert_eq!(
                actual.iter().map(|k| k.index).collect::<Vec<_>>(),
                expected.iter().map(|k| k.index).collect::<Vec<_>>(),
                "duplicate-sequence tie-break mismatch for crit={crit:#x}"
            );
        }

        // 3. Built-in camera mixed opaque + grouped transparent parity check.
        let group_levels = [
            NativeSortLevel {
                id: 10,
                sorting_layer: 0,
                sorting_order: 2,
                distance: 15.0,
            },
            NativeSortLevel {
                id: 20,
                sorting_layer: 1,
                sorting_order: -1,
                distance: 5.0,
            },
        ];
        let mut grouped = make_fuzz_keys(&mut rng, 200, false, true, true, false);
        for (i, k) in grouped.iter_mut().enumerate() {
            if k.queue > 2500 && i % 3 == 0 {
                k.group_level_start = (i % 2) as u32;
                k.group_level_count = 1;
            }
        }
        for &crit in &[common_transparent, SORT_MODE_BUILTIN_CAMERA] {
            let mut exp = grouped.clone();
            sort_keys_introsort(&mut exp, &group_levels, crit);
            let mut act = grouped.clone();
            sort_keys_in_place(&mut act, &group_levels, crit);
            let exp_ids: Vec<i32> = exp.iter().map(|k| k.index).collect();
            let act_ids: Vec<i32> = act.iter().map(|k| k.index).collect();
            assert_eq!(act_ids, exp_ids, "grouped mismatch for crit={crit:#x}");
        }

        // 4. Single-field 64-bit full-span (`b_var == 64`), VariantRankTable exact boundary (256 vs
        // 257 distinct hashes including 0), full-span u32 (`b_sub == 32`), and `sort_by_sequence_vec`.
        let mut full64_var = vec![NativeSortKey::default(); 80];
        for (i, k) in full64_var.iter_mut().enumerate() {
            k.index = i as i32;
            k.sequence = i as i64;
            k.variant_key = match i {
                0 => u64::MAX,
                1 => 0,
                _ => rng.next_u64(),
            };
        }
        let mut full64_exp = full64_var.clone();
        sort_keys_introsort(&mut full64_exp, &[], common_opaque);
        sort_keys_vec_with_scratch(&mut full64_var, &[], common_opaque, &mut scratch);
        assert_eq!(
            full64_var.iter().map(|k| k.index).collect::<Vec<_>>(),
            full64_exp.iter().map(|k| k.index).collect::<Vec<_>>()
        );

        for &distinct_vars in &[256usize, 257usize] {
            let mut vkeys = vec![NativeSortKey::default(); 600];
            for (i, k) in vkeys.iter_mut().enumerate() {
                let slot = (i * 73) % distinct_vars;
                k.index = i as i32;
                k.sequence = i as i64;
                k.queue_dist = ((2000u32 ^ 0x8000_0000) as u64) << 32 | ((i % 8) as u64);
                k.variant_key = if slot == 0 {
                    0
                } else if slot == 1 {
                    u64::MAX
                } else {
                    (slot as u64).wrapping_mul(0x9E37_79B9_7F4A_7C15)
                };
                k.mesh = (i % 100) as u64;
            }
            let mut vexp = vkeys.clone();
            sort_keys_introsort(&mut vexp, &[], common_opaque);
            sort_keys_vec_with_scratch(&mut vkeys, &[], common_opaque, &mut scratch);
            assert_eq!(
                vkeys.iter().map(|k| k.index).collect::<Vec<_>>(),
                vexp.iter().map(|k| k.index).collect::<Vec<_>>(),
                "VariantRankTable boundary failed for distinct_vars={distinct_vars}"
            );
        }

        let mut full32_sub = vec![NativeSortKey::default(); 64];
        for (i, k) in full32_sub.iter_mut().enumerate() {
            k.index = i as i32;
            k.sequence = i as i64;
            k.submesh_or_index_start = match i {
                0 => u32::MAX,
                1 => 0,
                _ => rng.next_u32(),
            };
        }
        let mut full32_exp = full32_sub.clone();
        sort_keys_introsort(&mut full32_exp, &[], common_opaque);
        sort_keys_vec_with_scratch(&mut full32_sub, &[], common_opaque, &mut scratch);
        assert_eq!(
            full32_sub.iter().map(|k| k.index).collect::<Vec<_>>(),
            full32_exp.iter().map(|k| k.index).collect::<Vec<_>>()
        );

        let mut seq_keys = make_fuzz_keys(&mut rng, 200, true, true, false, false);
        let mut seq_exp = seq_keys.clone();
        seq_exp.sort_unstable_by_key(|k| k.sequence);
        sort_by_sequence_vec(&mut seq_keys, &mut scratch);
        assert_eq!(
            seq_keys.iter().map(|k| k.index).collect::<Vec<_>>(),
            seq_exp.iter().map(|k| k.index).collect::<Vec<_>>()
        );
        // Second call hits the already-sorted O(N) fast path.
        let before_ids: Vec<i32> = seq_keys.iter().map(|k| k.index).collect();
        sort_by_sequence_vec(&mut seq_keys, &mut scratch);
        assert_eq!(
            seq_keys.iter().map(|k| k.index).collect::<Vec<_>>(),
            before_ids
        );

        // 5. Explicit bit-packing & control edge cases:
        // (a) `total_bits == 0` in `sort_opaque_state_to_out` (both `seq_sorted == true` and `false`).
        for &shuffled in &[false, true] {
            let mut zero_bits = vec![NativeSortKey::default(); 64];
            for (i, k) in zero_bits.iter_mut().enumerate() {
                k.index = i as i32;
                k.sequence = if shuffled { (64 - i) as i64 } else { i as i64 };
                k.queue_dist = ((2000u32 ^ 0x8000_0000) as u64) << 32;
            }
            let mut zero_exp = zero_bits.clone();
            sort_keys_introsort(&mut zero_exp, &[], common_opaque);
            sort_keys_vec_with_scratch(&mut zero_bits, &[], common_opaque, &mut scratch);
            assert_eq!(
                zero_bits.iter().map(|k| k.index).collect::<Vec<_>>(),
                zero_exp.iter().map(|k| k.index).collect::<Vec<_>>(),
                "total_bits==0 failed (shuffled={shuffled})"
            );
        }

        // (b) Exact bit-packing boundaries: `total_bits == 31`, `b_mesh == 64` (`total_bits == 64`),
        // and `total_bits == 128` (`b_var == 64 && b_mesh == 64`, > 256 distinct variants so raw 64-bit).
        let mut bits31 = vec![NativeSortKey::default(); 64];
        for (i, k) in bits31.iter_mut().enumerate() {
            k.index = i as i32;
            k.sequence = (64 - i) as i64;
            k.submesh_or_index_start = match i {
                0 => (1u32 << 31) - 1,
                1 => 0,
                _ => rng.next_u32() & ((1u32 << 31) - 1),
            };
        }
        let mut bits31_exp = bits31.clone();
        sort_keys_introsort(&mut bits31_exp, &[], common_opaque);
        sort_keys_vec_with_scratch(&mut bits31, &[], common_opaque, &mut scratch);
        assert_eq!(
            bits31.iter().map(|k| k.index).collect::<Vec<_>>(),
            bits31_exp.iter().map(|k| k.index).collect::<Vec<_>>()
        );

        let mut full64_mesh = vec![NativeSortKey::default(); 64];
        for (i, k) in full64_mesh.iter_mut().enumerate() {
            k.index = i as i32;
            k.sequence = (64 - i) as i64;
            k.mesh = match i {
                0 => u64::MAX,
                1 => 0,
                _ => rng.next_u64(),
            };
        }
        let mut full64_mesh_exp = full64_mesh.clone();
        sort_keys_introsort(&mut full64_mesh_exp, &[], common_opaque);
        sort_keys_vec_with_scratch(&mut full64_mesh, &[], common_opaque, &mut scratch);
        assert_eq!(
            full64_mesh.iter().map(|k| k.index).collect::<Vec<_>>(),
            full64_mesh_exp.iter().map(|k| k.index).collect::<Vec<_>>()
        );

        let mut bits128 = vec![NativeSortKey::default(); 300];
        for (i, k) in bits128.iter_mut().enumerate() {
            k.index = i as i32;
            k.sequence = (300 - i) as i64;
            k.variant_key = match i {
                0 => u64::MAX,
                1 => 0,
                _ => (i as u64).wrapping_mul(0x9E37_79B9_7F4A_7C15),
            };
            k.mesh = match i {
                0 => 0,
                1 => u64::MAX,
                _ => rng.next_u64(),
            };
        }
        let mut bits128_exp = bits128.clone();
        sort_keys_introsort(&mut bits128_exp, &[], common_opaque);
        sort_keys_vec_with_scratch(&mut bits128, &[], common_opaque, &mut scratch);
        assert_eq!(
            bits128.iter().map(|k| k.index).collect::<Vec<_>>(),
            bits128_exp.iter().map(|k| k.index).collect::<Vec<_>>()
        );

        // (c) `SORT_CRITERIA_CANVAS_ORDER` (sequence-only fallback in `sort_general_non_state_to_out`).
        for &shuffled in &[false, true] {
            let mut canvas_keys = make_fuzz_keys(&mut rng, 128, false, shuffled, false, false);
            let mut canvas_exp = canvas_keys.clone();
            sort_keys_introsort(&mut canvas_exp, &[], SORT_CRITERIA_CANVAS_ORDER);
            sort_keys_vec_with_scratch(
                &mut canvas_keys,
                &[],
                SORT_CRITERIA_CANVAS_ORDER,
                &mut scratch,
            );
            assert_eq!(
                canvas_keys.iter().map(|k| k.index).collect::<Vec<_>>(),
                canvas_exp.iter().map(|k| k.index).collect::<Vec<_>>(),
                "SORT_CRITERIA_CANVAS_ORDER failed (shuffled={shuffled})"
            );
        }

        // (d) Skewed `SORT_MODE_BUILTIN_CAMERA` partitions (large opaque + small transparent, and
        // small opaque + large transparent, with shuffled sequence).
        for &(opaque_cnt, trans_cnt) in &[(200usize, 5usize), (5usize, 200usize)] {
            let mut skewed =
                make_fuzz_keys(&mut rng, opaque_cnt + trans_cnt, false, true, true, false);
            for (i, k) in skewed.iter_mut().enumerate() {
                k.queue = if i < opaque_cnt { 2000 } else { 3000 };
            }
            let mut skewed_exp = skewed.clone();
            sort_keys_introsort(&mut skewed_exp, &[], SORT_MODE_BUILTIN_CAMERA);
            sort_keys_vec_with_scratch(&mut skewed, &[], SORT_MODE_BUILTIN_CAMERA, &mut scratch);
            assert_eq!(
                skewed.iter().map(|k| k.index).collect::<Vec<_>>(),
                skewed_exp.iter().map(|k| k.index).collect::<Vec<_>>(),
                "skewed builtin camera failed ({opaque_cnt}/{trans_cnt})"
            );
        }

        // (e) `emit_sorted_segments` followed by `SORT_FLAG_SKIP_SORT` re-encode confirms
        // `dt.sort_keys` preserves exact sorted elements and length across `std::mem::swap`.
        let mut rw = RenderWorld::default();
        rw.draw_table_mut(6).reset(1);
        let mut seq = 1i64;
        for slot in 0..48u32 {
            let mut e = make_entry(
                (slot % 7) as u64 + 1,
                0,
                (slot % 5) as u64 + 10,
                (slot % 5) + 1,
                (slot % 3) as u64 + 1,
                0,
                0,
                ENTRY_FLAG_HAS_MODEL,
                1,
            );
            e.renderer_slot = slot;
            e.queue = if slot % 2 == 0 { 2450 } else { 2000 };
            e.queue_key = i32_to_u32_asc(e.queue);
            rw.draw_table_mut(6).set_slot(
                slot,
                1,
                DRAW_SLOT_NATIVE,
                ptr::null_mut(),
                0,
                0,
                &[e],
                None,
                true,
                0,
                5000,
                true,
                0x8000_0000,
                0.0,
                0,
                0,
                &mut seq,
            );
        }
        let emit_p = NativeShadowEmitParams {
            stamp: 1,
            range_low: 0,
            range_high: 5000,
            sorting_criteria: common_opaque,
            use_queue: 1,
            optimize_state: 1,
            can_direct_emit: 1,
            default_rendering_layer_mask: 1,
            rendering_layer_str_id: 1,
            sequence_start: seq,
            ..Default::default()
        };
        let res1 = sort_and_emit_mixed(&mut rw, 6, &emit_p, &[], &[]);
        let bytes1 = rw.draw_table_mut(6).stream_bytes.clone();
        let sorted_indices_1: Vec<i32> = rw
            .draw_table_mut(6)
            .sort_keys
            .iter()
            .map(|k| k.index)
            .collect();
        assert_eq!(sorted_indices_1.len(), 48);

        let replay_p = NativeShadowEmitParams {
            sorting_criteria: common_opaque | SORT_FLAG_SKIP_SORT,
            ..emit_p
        };
        let res2 = sort_and_emit_mixed(&mut rw, 6, &replay_p, &[], &[]);
        let bytes2 = rw.draw_table_mut(6).stream_bytes.clone();
        let sorted_indices_2: Vec<i32> = rw
            .draw_table_mut(6)
            .sort_keys
            .iter()
            .map(|k| k.index)
            .collect();
        assert_eq!(res1.stream_bytes_len, res2.stream_bytes_len);
        assert_eq!(bytes1, bytes2);
        assert_eq!(sorted_indices_1, sorted_indices_2);
    }

    #[test]
    fn radix_sort_has_zero_steady_state_allocations() {
        let mut rng = Lcg(0x1234_5678_9ABC_DEF0);
        let mut scratch = SortScratch::default();
        let common_opaque = SORT_CRITERIA_SORTING_LAYER
            | SORT_CRITERIA_RENDER_QUEUE
            | SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK
            | SORT_CRITERIA_OPTIMIZE_STATE_CHANGES;
        let common_transparent = SORT_CRITERIA_SORTING_LAYER
            | SORT_CRITERIA_RENDER_QUEUE
            | SORT_CRITERIA_BACK_TO_FRONT
            | SORT_CRITERIA_OPTIMIZE_STATE_CHANGES;
        let modes = [
            common_opaque,
            common_transparent,
            SORT_CRITERIA_BACK_TO_FRONT,
            SORT_CRITERIA_SORTING_LAYER
                | SORT_CRITERIA_RENDER_QUEUE
                | SORT_CRITERIA_RENDERER_PRIORITY
                | SORT_CRITERIA_BACK_TO_FRONT,
            SORT_MODE_BUILTIN_CAMERA,
        ];
        let base_keys = make_fuzz_keys(&mut rng, 512, false, true, true, false);
        // Warm all scratch buffers.
        let mut buf = base_keys.clone();
        for &mode in &modes {
            buf.clear();
            buf.extend_from_slice(&base_keys);
            sort_keys_vec_with_scratch(&mut buf, &[], mode, &mut scratch);
        }
        buf.clear();
        buf.extend_from_slice(&base_keys);
        sort_by_sequence_vec(&mut buf, &mut scratch);

        let caps_before = (
            scratch.idx_a.capacity(),
            scratch.idx_b.capacity(),
            scratch.trans_idx.capacity(),
            scratch.word_scratch.capacity(),
            scratch.key32_a.capacity(),
            scratch.key32_b.capacity(),
            scratch.key64_a.capacity(),
            scratch.key64_b.capacity(),
            scratch.key128_a.capacity(),
            scratch.key128_b.capacity(),
            scratch.msd_stack.capacity(),
            scratch.keys_out.capacity(),
        );
        for _ in 0..8 {
            for &mode in &modes {
                buf.clear();
                buf.extend_from_slice(&base_keys);
                sort_keys_vec_with_scratch(&mut buf, &[], mode, &mut scratch);
            }
            buf.clear();
            buf.extend_from_slice(&base_keys);
            sort_by_sequence_vec(&mut buf, &mut scratch);
        }
        let caps_after = (
            scratch.idx_a.capacity(),
            scratch.idx_b.capacity(),
            scratch.trans_idx.capacity(),
            scratch.word_scratch.capacity(),
            scratch.key32_a.capacity(),
            scratch.key32_b.capacity(),
            scratch.key64_a.capacity(),
            scratch.key64_b.capacity(),
            scratch.key128_a.capacity(),
            scratch.key128_b.capacity(),
            scratch.msd_stack.capacity(),
            scratch.keys_out.capacity(),
        );
        assert_eq!(
            caps_before, caps_after,
            "SortScratch must not reallocate in steady state"
        );
    }

    #[test]
    #[ignore]
    fn bench_draw_table_sort_before_vs_after() {
        use std::time::Instant;
        let common_opaque = SORT_CRITERIA_SORTING_LAYER
            | SORT_CRITERIA_RENDER_QUEUE
            | SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK
            | SORT_CRITERIA_OPTIMIZE_STATE_CHANGES;
        let common_transparent = SORT_CRITERIA_SORTING_LAYER
            | SORT_CRITERIA_RENDER_QUEUE
            | SORT_CRITERIA_BACK_TO_FRONT
            | SORT_CRITERIA_OPTIMIZE_STATE_CHANGES;
        let cases: &[(&str, u32, bool, bool)] = &[
            ("CommonOpaque (URP realistic)", common_opaque, true, false),
            ("CommonOpaque (high entropy)", common_opaque, false, false),
            (
                "CommonTransparent (ungrouped)",
                common_transparent,
                true,
                false,
            ),
            (
                "CommonTransparent (multi-layer)",
                common_transparent,
                false,
                false,
            ),
            ("BackToFront", SORT_CRITERIA_BACK_TO_FRONT, true, false),
            (
                "QuantizedFrontToBack",
                SORT_CRITERIA_QUANTIZED_FRONT_TO_BACK,
                true,
                false,
            ),
            (
                "BuiltinCamera (opaque+trans)",
                SORT_MODE_BUILTIN_CAMERA,
                true,
                false,
            ),
            ("CommonOpaque (shuffled seq)", common_opaque, true, true),
        ];
        let mut scratch = SortScratch::default();
        for &n in &[1_000usize, 10_000, 20_000] {
            let iters = if n <= 1_000 {
                200
            } else if n <= 10_000 {
                40
            } else {
                20
            };
            println!("=== N = {n} (iters = {iters}) ===");
            for &(name, crit, realistic, shuffled) in cases {
                let mut rng = Lcg(0x517C_C1B7_2722_0A95 ^ (n as u64));
                let template = make_fuzz_keys(&mut rng, n, realistic, shuffled, false, false);
                let mut work = template.clone();

                // Warm both paths.
                sort_keys_introsort(&mut work, &[], crit);
                work.clear();
                work.extend_from_slice(&template);
                sort_keys_vec_with_scratch(&mut work, &[], crit, &mut scratch);

                let mut total_before = std::time::Duration::ZERO;
                for _ in 0..iters {
                    work.clear();
                    work.extend_from_slice(&template);
                    let t0 = Instant::now();
                    sort_keys_introsort(&mut work, &[], crit);
                    total_before += t0.elapsed();
                }

                let mut total_after = std::time::Duration::ZERO;
                for _ in 0..iters {
                    work.clear();
                    work.extend_from_slice(&template);
                    let t0 = Instant::now();
                    sort_keys_vec_with_scratch(&mut work, &[], crit, &mut scratch);
                    total_after += t0.elapsed();
                }

                let before_us = total_before.as_secs_f64() * 1e6 / (iters as f64);
                let after_us = total_after.as_secs_f64() * 1e6 / (iters as f64);
                let speedup = before_us / after_us.max(1e-9);
                println!(
                    "  {name:<34} before={before_us:8.1} us ({:5.1} ns/item)  after={after_us:8.1} us ({:5.1} ns/item)  speedup={speedup:5.2}x",
                    before_us * 1000.0 / (n as f64),
                    after_us * 1000.0 / (n as f64),
                );
            }
        }
    }

    #[test]
    fn wind_profile_emission_batching_and_reuse_properties() {
        let mut rw = RenderWorld::default();
        rw.wind_profiles.set(
            &[
                NativeWindProfileRange { offset: 0, len: 0 },
                NativeWindProfileRange { offset: 0, len: 2 },
                NativeWindProfileRange { offset: 2, len: 2 },
            ],
            &[
                NativeWindProp {
                    str_id: 71,
                    value: [1.0, 2.0, 3.0, 4.0],
                },
                NativeWindProp {
                    str_id: 72,
                    value: [5.0, 6.0, 7.0, 8.0],
                },
                NativeWindProp {
                    str_id: 71,
                    value: [9.0, 10.0, 11.0, 12.0],
                },
                NativeWindProp {
                    str_id: 72,
                    value: [13.0, 14.0, 15.0, 16.0],
                },
            ],
        );

        let dt = rw.draw_table_mut(0);
        dt.reset(1);
        let mut seq = 0i64;
        let e0 = make_entry(
            10,
            0,
            20,
            100,
            1,
            0,
            0,
            ENTRY_FLAG_HAS_MODEL | ENTRY_FLAG_AUTO_INSTANCING,
            1,
        );
        let l1 = NativeSlotLighting {
            wind_profile_id: 1,
            ..Default::default()
        };
        let l2 = NativeSlotLighting {
            wind_profile_id: 2,
            ..Default::default()
        };

        // 1. Two compatible trees with wind_profile_id=1 coalesce into one instanced batch,
        //    while a third tree with wind_profile_id=2 splits into its own draw (even in shadow pass).
        dt.set_slot(
            0,
            1,
            DRAW_SLOT_NATIVE,
            ptr::null_mut(),
            0,
            0,
            &[e0],
            Some(&l1),
            true,
            0,
            5000,
            true,
            0,
            0.0,
            0,
            0,
            &mut seq,
        );
        dt.set_slot(
            1,
            1,
            DRAW_SLOT_NATIVE,
            ptr::null_mut(),
            0,
            0,
            &[NativeDrawEntry {
                renderer_slot: 1,
                ..e0
            }],
            Some(&l1),
            true,
            0,
            5000,
            true,
            0,
            0.0,
            0,
            0,
            &mut seq,
        );
        dt.set_slot(
            2,
            1,
            DRAW_SLOT_NATIVE,
            ptr::null_mut(),
            0,
            0,
            &[NativeDrawEntry {
                renderer_slot: 2,
                ..e0
            }],
            Some(&l2),
            true,
            0,
            5000,
            true,
            0,
            0.0,
            0,
            0,
            &mut seq,
        );

        let params = NativeShadowEmitParams {
            sequence_start: 0,
            stamp: 1,
            range_low: 0,
            range_high: 5000,
            sorting_criteria: SORT_CRITERIA_NONE,
            per_object_data: 0,
            global_keyword_bits: 0,
            default_rendering_layer_mask: 1,
            rendering_layer_str_id: 0,
            use_queue: 1,
            optimize_state: 0,
            allow_auto_instancing: 1,
            srp_batcher_set_pass: 0,
            can_direct_emit: 1,
            pass_mode: PASS_MODE_SRP_TAGGED,
            direct_submit: 0,
            all_sorting_layers: 1,
            sorting_layer_min: 0,
            sorting_layer_max: 0,
            is_shadows: 1,
            _pad0: [0; 3],
        };
        let mut res = NativeShadowEmitResult::default();
        emit_sorted_segments(&mut rw, 0, &params, seq, &mut res);
        assert_eq!(res.segment_count, 1);
        let seg = rw.draw_tables[0].segments[0];
        assert_eq!(
            seg.draw_commands, 2,
            "matching wind profiles coalesce, mismatched split"
        );
        // Batch 1: 6 + 2*64 (InstancedBatch) + 134 (Draw) + 2*21 (2 wind vec4s) = 310
        // Draw 2: 134 (Draw) + 2*21 (2 wind vec4s) = 176 -> total 486
        assert_eq!(res.stream_bytes_len, (6 + 128 + 134 + 42) + (134 + 42));

        // 2. Non-instanced consecutive draws with identical wind profile emit DRAW_FLAG_REUSE_PROPERTIES,
        //    and a fallback segment boundary resets reuse state so the next segment starts fresh.
        let dt = rw.draw_table_mut(0);
        dt.reset(2);
        dt.sort_keys.clear();
        seq = 0;
        let non_inst = make_entry(10, 0, 20, 100, 1, 0, 0, ENTRY_FLAG_HAS_MODEL, 1);
        for slot in 0..3u32 {
            dt.set_slot(
                slot,
                2,
                DRAW_SLOT_NATIVE,
                ptr::null_mut(),
                0,
                0,
                &[NativeDrawEntry {
                    renderer_slot: slot,
                    ..non_inst
                }],
                Some(&l1),
                true,
                0,
                5000,
                true,
                0,
                0.0,
                0,
                0,
                &mut seq,
            );
        }
        // Insert a fallback key between slot 1 and slot 2 by overriding sequence order.
        dt.sort_keys[2].sequence = 10;
        dt.sort_keys.push(NativeSortKey {
            sequence: 5,
            index: !0i32,
            ..Default::default()
        });
        let params_no_inst = NativeShadowEmitParams {
            allow_auto_instancing: 0,
            stamp: 2,
            ..params
        };
        let mut res2 = NativeShadowEmitResult::default();
        emit_sorted_segments(&mut rw, 0, &params_no_inst, seq, &mut res2);
        assert_eq!(res2.segment_count, 3);
        let bytes = &rw.draw_tables[0].stream_bytes;
        let seg0 = rw.draw_tables[0].segments[0];
        let seg2 = rw.draw_tables[0].segments[2];
        // Segment 0: draw 0 = 134 + 42 = 176 bytes (flags=0), draw 1 = 130 bytes (flags=32, reused!).
        assert_eq!(seg0.byte_len, 176 + 130);
        assert_eq!(bytes[seg0.byte_offset as usize + 113], 0);
        assert_eq!(
            bytes[seg0.byte_offset as usize + 176 + 113],
            GFX_DRAW_FLAG_REUSE_PROPERTIES
        );
        // Segment 2 (after fallback): MUST NOT emit REUSE_PROPERTIES on its first draw!
        assert_eq!(seg2.byte_len, 176);
        assert_eq!(bytes[seg2.byte_offset as usize + 113], 0);
    }

    #[test]
    fn builtin_camera_opaque_sort_honors_quantized_distance_and_no_distance_sort() {
        let mut scratch = SortScratch::default();
        // Same queue (2000), same quantized distance bucket (160.27 vs 167.96), different shaders:
        // lower shader_id draws first even though the higher shader_id item is slightly closer.
        let mut same_bucket = vec![
            NativeSortKey {
                queue: 2000,
                distance: 160.27,
                shader_id: 20,
                state_mat: 200,
                sequence: 1,
                index: 1,
                ..Default::default()
            },
            NativeSortKey {
                queue: 2000,
                distance: 167.96,
                shader_id: 10,
                state_mat: 100,
                sequence: 2,
                index: 2,
                ..Default::default()
            },
        ];
        sort_keys_vec_with_scratch(
            &mut same_bucket,
            &[],
            SORT_MODE_BUILTIN_CAMERA,
            &mut scratch,
        );
        assert_eq!(
            same_bucket.iter().map(|k| k.index).collect::<Vec<_>>(),
            vec![2, 1]
        );

        // Different quantized distance buckets (25.0 vs 250_000.0):
        // FrontToBack draws nearer bucket first; NoDistanceSort skips distance and sorts by shader.
        let base_diff = vec![
            NativeSortKey {
                queue: 2000,
                distance: 25.0,
                shader_id: 20,
                state_mat: 200,
                sequence: 1,
                index: 1,
                ..Default::default()
            },
            NativeSortKey {
                queue: 2000,
                distance: 250_000.0,
                shader_id: 10,
                state_mat: 100,
                sequence: 2,
                index: 2,
                ..Default::default()
            },
        ];
        let mut ftb = base_diff.clone();
        sort_keys_vec_with_scratch(&mut ftb, &[], SORT_MODE_BUILTIN_CAMERA, &mut scratch);
        assert_eq!(ftb.iter().map(|k| k.index).collect::<Vec<_>>(), vec![1, 2]);

        let mut no_dist = base_diff;
        let crit_no_dist = SORT_MODE_BUILTIN_CAMERA | SORT_MODE_BUILTIN_NO_DISTANCE_SORT;
        sort_keys_vec_with_scratch(&mut no_dist, &[], crit_no_dist, &mut scratch);
        assert_eq!(
            no_dist.iter().map(|k| k.index).collect::<Vec<_>>(),
            vec![2, 1]
        );

        // Verify introsort reference matches radix fast path for large opaque partitions across
        // FrontToBack and NoDistanceSort, duplicate sequences, and mirrored state_mat bit 32.
        let mut rng = Lcg(0x5eed_cafe_1234_5678);
        for &crit in &[SORT_MODE_BUILTIN_CAMERA, crit_no_dist] {
            for &dup_seq in &[false, true] {
                let mut skewed = make_fuzz_keys(&mut rng, 520, dup_seq, true, true, false);
                for (i, k) in skewed.iter_mut().enumerate() {
                    k.queue = if i < 500 { 2000 } else { 3000 };
                    if i % 3 == 0 {
                        // Set key_mirrored bit 32 to verify it never shifts the opaque sort bucket.
                        k.state_mat |= 1u64 << 32;
                    }
                    if i % 5 == 0 {
                        k.sort_flags = SORT_KEY_FLAG_GRAB_PASS;
                    }
                }
                let mut skewed_exp = skewed.clone();
                sort_keys_introsort(&mut skewed_exp, &[], crit);
                sort_keys_vec_with_scratch(&mut skewed, &[], crit, &mut scratch);
                assert_eq!(
                    skewed.iter().map(|k| k.index).collect::<Vec<_>>(),
                    skewed_exp.iter().map(|k| k.index).collect::<Vec<_>>()
                );
            }
        }

        // Control: bit 32 (key_mirrored) in state_mat must not change opaque sort order.
        let mut mirrored = vec![
            NativeSortKey {
                queue: 2000,
                distance: 10.0,
                shader_id: 10,
                state_mat: 100 | (1u64 << 32),
                mesh: 1,
                sequence: 1,
                index: 1,
                ..Default::default()
            },
            NativeSortKey {
                queue: 2000,
                distance: 10.0,
                shader_id: 10,
                state_mat: 200,
                mesh: 1,
                sequence: 2,
                index: 2,
                ..Default::default()
            },
        ];
        sort_keys_vec_with_scratch(&mut mirrored, &[], SORT_MODE_BUILTIN_CAMERA, &mut scratch);
        assert_eq!(
            mirrored.iter().map(|k| k.index).collect::<Vec<_>>(),
            vec![1, 2]
        );
    }

    #[test]
    fn builtin_opaque_grab_pass_sorts_after_non_grab_in_same_queue() {
        let mut scratch = SortScratch::default();
        let crit_no_dist = SORT_MODE_BUILTIN_CAMERA | SORT_MODE_BUILTIN_NO_DISTANCE_SORT;
        for &crit in &[SORT_MODE_BUILTIN_CAMERA, crit_no_dist] {
            // GrabPass object is closer (z=3), lower shader_id, and earlier sequence than
            // plain opaque background (z=5), both at queue 2000; plus a queue-2001 non-grab
            // object that must still draw after queue-2000 GrabPass (measured on Unity 6000.0.71f1).
            let mut keys = vec![
                NativeSortKey {
                    queue: 2000,
                    distance: 3.0,
                    shader_id: 1,
                    state_mat: 1,
                    mesh: 1,
                    sequence: 1,
                    index: 10, // GrabPass q=2000
                    sort_flags: SORT_KEY_FLAG_GRAB_PASS,
                    ..Default::default()
                },
                NativeSortKey {
                    queue: 2001,
                    distance: 4.0,
                    shader_id: 2,
                    state_mat: 2,
                    mesh: 2,
                    sequence: 2,
                    index: 20, // Plain opaque q=2001
                    sort_flags: 0,
                    ..Default::default()
                },
                NativeSortKey {
                    queue: 2000,
                    distance: 5.0,
                    shader_id: 99,
                    state_mat: 99,
                    mesh: 99,
                    sequence: 3,
                    index: 30, // Plain opaque q=2000
                    sort_flags: 0,
                    ..Default::default()
                },
            ];
            let mut expected = keys.clone();
            sort_keys_introsort(&mut expected, &[], crit);
            sort_keys_vec_with_scratch(&mut keys, &[], crit, &mut scratch);
            assert_eq!(
                keys.iter().map(|k| k.index).collect::<Vec<_>>(),
                vec![30, 10, 20],
                "crit={crit:#x}: non-grab q=2000 must precede grab q=2000, which precedes q=2001"
            );
            assert_eq!(
                keys.iter().map(|k| k.index).collect::<Vec<_>>(),
                expected.iter().map(|k| k.index).collect::<Vec<_>>(),
                "radix fast path must match introsort comparator"
            );

            // Large partitions (n = 96 > RADIX_SMALL_THRESHOLD) spanning Key32 (total_bits <= 31),
            // Key64 (32..=64), and Key128 (65..=128) radix fast paths.
            for (tier, (mesh_step, shader_step, mat_step, dist_scale)) in [
                ("key32", (1u64, 1u32, 1u64, 0.0f32)),
                ("key64", (1u64 << 18, 1u32 << 10, 1u64 << 10, 1.0f32)),
                ("key128", (1u64 << 42, 1u32 << 20, 1u64 << 20, 13.7f32)),
            ] {
                let mut rng = Lcg(0x00ab_cd12_3456_7890 ^ (mesh_step.wrapping_mul(31)));
                let mut large = Vec::with_capacity(96);
                for i in 0..96u32 {
                    let queue = match rng.next_u32() % 3 {
                        0 => 2000,
                        1 => 2001,
                        _ => 2450,
                    };
                    let is_grab = (rng.next_u32() & 1) != 0;
                    // Make grab draws intentionally closer / lower shader_id so any missing
                    // grab bit in Key32/Key64/Key128 packing immediately mis-orders them.
                    let dist = if dist_scale == 0.0 {
                        10.0
                    } else if is_grab {
                        1.0 + (rng.next_u32() % 5) as f32 * dist_scale
                    } else {
                        500.0 + (rng.next_u32() % 50) as f32 * dist_scale
                    };
                    let sh = ((rng.next_u32() % 7) + if is_grab { 1 } else { 8 })
                        .wrapping_mul(shader_step);
                    let mat = (((rng.next_u32() % 11) + 1) as u64).wrapping_mul(mat_step);
                    let mesh = (((rng.next_u32() % 13) + 1) as u64).wrapping_mul(mesh_step);
                    large.push(NativeSortKey {
                        queue,
                        distance: dist,
                        shader_id: sh,
                        state_mat: mat,
                        mesh,
                        submesh_or_index_start: rng.next_u32() % 3,
                        sequence: (96 - i) as i64,
                        index: i as i32,
                        sort_flags: if is_grab { SORT_KEY_FLAG_GRAB_PASS } else { 0 },
                        ..Default::default()
                    });
                }
                let mut expected_large = large.clone();
                sort_keys_introsort(&mut expected_large, &[], crit);
                sort_keys_vec_with_scratch(&mut large, &[], crit, &mut scratch);
                assert_eq!(
                    large.iter().map(|k| k.index).collect::<Vec<_>>(),
                    expected_large.iter().map(|k| k.index).collect::<Vec<_>>(),
                    "tier={tier} crit={crit:#x}: radix fast path must match introsort"
                );
                // Verify monotonic (queue, grab) ordering across the entire sorted output.
                for w in large.windows(2) {
                    let a_key = (w[0].queue, (w[0].sort_flags & SORT_KEY_FLAG_GRAB_PASS) != 0);
                    let b_key = (w[1].queue, (w[1].sort_flags & SORT_KEY_FLAG_GRAB_PASS) != 0);
                    assert!(
                        a_key <= b_key,
                        "tier={tier} crit={crit:#x}: out-of-order (queue, grab): {a_key:?} > {b_key:?}"
                    );
                }
            }
        }
    }
}
