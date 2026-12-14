//! Native `RenderWorld` SoA tables (`RendererTable`, `LodGroupTable`) integrated with
//! `TransformWorld` for zero-scan world-bounds maintenance and BVH/SIMD culling.

use crate::bvh::{BVH_THRESHOLD, RendererBvh};
use crate::hierarchy::{
    self, HIERARCHY_FLAG_HAS_RECT, HIERARCHY_FLAG_HAS_RENDER_LINK, HIERARCHY_FLAG_RELEASED,
    NODE_FLAG_ALIVE, NODE_FLAG_WORLD_DIRTY, TransformHierarchyHeader,
};
use crate::math;
use std::ptr;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, MutexGuard, PoisonError};

// Per-renderer flags stored in `RendererTable::flags`.
pub const RENDERER_FLAG_ALIVE: u32 = 1 << 0;
pub const RENDERER_FLAG_FORCE_OFF: u32 = 1 << 1;
pub const RENDERER_FLAG_GPU_DRIVEN: u32 = 1 << 2;
pub const RENDERER_FLAG_TRUSTS_BOUNDS: u32 = 1 << 3;
pub const RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS: u32 = 1 << 4;
pub const RENDERER_FLAG_WORLD_BOUNDS_OVERRIDE: u32 = 1 << 5;
pub const RENDERER_FLAG_DYNAMIC_BOUNDS: u32 = 1 << 6;
pub const RENDERER_FLAG_NOTHING_TO_DRAW: u32 = 1 << 7;
pub const RENDERER_FLAG_VISIBLE: u32 = 1 << 8;
pub const RENDERER_FLAG_HAS_PROBE_ANCHOR: u32 = 1 << 9;
pub const RENDERER_FLAG_MOTION_OBJECT: u32 = 1 << 10;
pub const RENDERER_FLAG_BOUNDS_DIRTY: u32 = 1 << 11;
pub const RENDERER_FLAG_MESH_LIKE_SHADOW: u32 = 1 << 12;
pub const RENDERER_FLAG_ACTIVE: u32 = 1 << 13;
pub const RENDERER_FLAG_LIGHTMAPPED: u32 = 1 << 14;

pub const SHADOW_CASTING_OFF: u8 = 0;
pub const SHADOW_CASTING_ON: u8 = 1;
pub const SHADOW_CASTING_TWO_SIDED: u8 = 2;
pub const SHADOW_CASTING_SHADOWS_ONLY: u8 = 3;

/// Sentinel returned by `LodGroupTable::evaluate_level` when the group is inactive/disabled
/// (meaning every renderer in the group is drawn regardless of level).
pub const LOD_GROUP_PASSTHROUGH: i32 = i32::MAX;

/// Monotonic transform mutation epoch.
///
/// Managed `Transform` leaf fast-path writes increment this counter directly via
/// [`transform_epoch_ptr`] (zero FFI) and Rust structural/subtree mutations increment it via
/// [`bump_transform_epoch`]. When unchanged between culling passes in the same frame,
/// `RenderWorld::sync_bounds` skips transform version scans in O(1).
static TRANSFORM_EPOCH: AtomicU64 = AtomicU64::new(1);

#[inline]
pub fn bump_transform_epoch() {
    TRANSFORM_EPOCH.fetch_add(1, Ordering::Relaxed);
}

#[inline]
pub fn current_transform_epoch() -> u64 {
    TRANSFORM_EPOCH.load(Ordering::Relaxed)
}

/// Returns a stable pointer to the global transform mutation epoch for zero-FFI managed increments.
#[inline]
pub fn transform_epoch_ptr() -> *mut u64 {
    TRANSFORM_EPOCH.as_ptr()
}

/// Camera-invariant LOD evaluation parameters mirrored from `LODGroup.CameraLodParams`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeLodParams {
    pub cam_pos: [f32; 3],
    pub dist_or_scale_sq: f32,
    pub min_level: i32,
    pub orthographic: i32,
    pub has_camera: i32,
    pub _pad: i32,
}

/// Active `SortingGroup` descriptor synced into `RenderWorld::sorting_groups`.
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeSortingGroupDesc {
    pub transform_header: *mut TransformHierarchyHeader,
    pub instance_id: i32,
    pub sorting_layer_id: i32,
    pub sorting_layer_value: i32,
    pub sorting_order: i32,
    pub parent_group_slot: i32,
    pub transform_slot: u32,
    pub fallback_pos: [f32; 3],
    pub sort_at_root: u8,
    pub enabled: u8,
    pub _pad: [u8; 2],
}

impl Default for NativeSortingGroupDesc {
    fn default() -> Self {
        Self {
            transform_header: ptr::null_mut(),
            instance_id: 0,
            sorting_layer_id: 0,
            sorting_layer_value: 0,
            sorting_order: 0,
            parent_group_slot: -1,
            transform_slot: 0,
            fallback_pos: [0.0; 3],
            sort_at_root: 0,
            enabled: 0,
            _pad: [0; 2],
        }
    }
}

/// One resolved sorting-group level in a draw's outermost-first sort chain (matches
/// `FrameBuilder.SortLevel`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct NativeSortLevel {
    pub id: i32,
    pub sorting_layer: i32,
    pub sorting_order: i32,
    pub distance: f32,
}

/// Dense table of active `SortingGroup`s with zero-allocation per-pass chain evaluation.
#[derive(Default)]
pub struct SortingGroupTable {
    pub groups: Vec<NativeSortingGroupDesc>,
    pub distances: Vec<f32>,
    pub level_ranges: Vec<(u32, u16)>,
    pub levels: Vec<NativeSortLevel>,
    pub outermost_layer_values: Vec<i32>,
    chain_scratch: Vec<NativeSortLevel>,
}

// SAFETY: lives inside `RenderWorld` behind its global `Mutex`.
unsafe impl Send for SortingGroupTable {}

impl SortingGroupTable {
    #[inline]
    pub fn is_empty(&self) -> bool {
        self.groups.is_empty()
    }

    pub fn clear(&mut self) {
        self.groups.clear();
        self.distances.clear();
        self.level_ranges.clear();
        self.levels.clear();
        self.outermost_layer_values.clear();
        self.chain_scratch.clear();
    }

    pub fn sync(&mut self, groups: &[NativeSortingGroupDesc]) {
        self.groups.clear();
        self.groups.extend_from_slice(groups);
        for g in &self.groups {
            mark_header_has_render_link(g.transform_header);
        }
        self.distances.resize(self.groups.len(), 0.0);
        self.distances.fill(0.0);
        self.level_ranges.resize(self.groups.len(), (0, 0));
        self.level_ranges.fill((0, 0));
        self.outermost_layer_values.resize(self.groups.len(), 0);
        self.outermost_layer_values.fill(0);
        self.levels.clear();
    }

    pub fn scrub_transform_header(&mut self, header: *mut TransformHierarchyHeader) {
        for g in &mut self.groups {
            if g.transform_header == header {
                g.transform_header = ptr::null_mut();
            }
        }
    }

    pub fn scrub_all_transform_headers(&mut self) {
        for g in &mut self.groups {
            g.transform_header = ptr::null_mut();
        }
    }

    /// Evaluates world positions and distances for all active sorting groups and builds their
    /// outermost-first `NativeSortLevel` chains once per camera pass (zero allocations).
    pub fn prepare_for_camera(
        &mut self,
        cam_pos: [f32; 3],
        cam_axis: [f32; 3],
        axis_mode: u8,
        transform_measured: bool,
    ) {
        let count = self.groups.len();
        self.levels.clear();
        if count == 0 {
            return;
        }
        self.distances.resize(count, 0.0);
        self.level_ranges.resize(count, (0, 0));
        self.outermost_layer_values.resize(count, 0);

        for i in 0..count {
            let g = self.groups[i];
            if g.enabled == 0 {
                self.distances[i] = 0.0;
                continue;
            }
            let pos = if !g.transform_header.is_null() {
                // SAFETY: `transform_header` is scrubbed before destruction.
                unsafe {
                    let h = &mut *g.transform_header;
                    if (h.flags & (HIERARCHY_FLAG_RELEASED | HIERARCHY_FLAG_HAS_RECT)) == 0
                        && g.transform_slot < h.count
                    {
                        let ts = g.transform_slot as usize;
                        let nf = *h.node_flags.add(ts);
                        if (nf & NODE_FLAG_ALIVE) != 0 {
                            if (nf & NODE_FLAG_WORLD_DIRTY) != 0 {
                                hierarchy::ensure_world(h, g.transform_slot, transform_measured);
                            }
                            let m = *h.local_to_world.add(ts);
                            [m[12], m[13], m[14]]
                        } else {
                            g.fallback_pos
                        }
                    } else {
                        g.fallback_pos
                    }
                }
            } else {
                g.fallback_pos
            };
            let dx = pos[0] - cam_pos[0];
            let dy = pos[1] - cam_pos[1];
            let dz = pos[2] - cam_pos[2];
            self.distances[i] = if axis_mode != 0 {
                dx * cam_axis[0] + dy * cam_axis[1] + dz * cam_axis[2]
            } else {
                dx * dx + dy * dy + dz * dz
            };
        }

        // Build outermost-first chains (stopping at `sort_at_root` or root, guarded against cycles).
        for i in 0..count {
            self.chain_scratch.clear();
            let mut cur = i as i32;
            let mut hops = 0usize;
            while cur >= 0 && (cur as usize) < count && hops < 64 {
                let idx = cur as usize;
                let g = self.groups[idx];
                if g.enabled != 0 {
                    self.chain_scratch.push(NativeSortLevel {
                        id: g.instance_id,
                        sorting_layer: g.sorting_layer_value,
                        sorting_order: g.sorting_order,
                        distance: self.distances[idx],
                    });
                    if g.sort_at_root != 0 {
                        break;
                    }
                }
                cur = g.parent_group_slot;
                hops += 1;
            }
            if self.chain_scratch.is_empty() {
                self.level_ranges[i] = (0, 0);
                self.outermost_layer_values[i] = self.groups[i].sorting_layer_value;
            } else {
                let start = self.levels.len() as u32;
                let len = self.chain_scratch.len().min(u16::MAX as usize) as u16;
                // Reverse to outermost-first order matching `FrameBuilder.GroupsOf`.
                for lvl in self.chain_scratch.iter().rev() {
                    self.levels.push(*lvl);
                }
                self.level_ranges[i] = (start, len);
                self.outermost_layer_values[i] = self.levels[start as usize].sorting_layer;
            }
        }
    }

    #[inline]
    pub fn level_range(&self, group_slot: i32) -> (u32, u16) {
        if group_slot >= 0 && (group_slot as usize) < self.level_ranges.len() {
            self.level_ranges[group_slot as usize]
        } else {
            (0, 0)
        }
    }

    #[inline]
    pub fn outermost_layer_value(&self, group_slot: i32, fallback_layer: i32) -> i32 {
        if group_slot >= 0 && (group_slot as usize) < self.outermost_layer_values.len() {
            let (_, len) = self.level_ranges[group_slot as usize];
            if len > 0 {
                return self.outermost_layer_values[group_slot as usize];
            }
        }
        fallback_layer
    }
}

/// Order-preserving tombstoned dense SoA renderer table mirroring `RenderRegistry.Renderers` 1:1.
#[derive(Default)]
pub struct RendererTable {
    pub live_count: usize,
    pub flags: Vec<u32>,
    pub layers: Vec<u8>,
    pub shadow_modes: Vec<u8>,
    pub rendering_layer_masks: Vec<u32>,
    pub scene_culling_masks: Vec<u64>,
    pub sorting_layer_values: Vec<i16>,
    pub sorting_orders: Vec<i32>,
    pub renderer_priorities: Vec<i32>,
    pub sorting_group_slots: Vec<i32>,
    pub lod_group_slots: Vec<i32>,
    pub lod_level_masks: Vec<u32>,
    pub rendered_frames: Vec<i32>,

    pub transform_headers: Vec<*mut TransformHierarchyHeader>,
    pub transform_slots: Vec<u32>,
    pub transform_versions: Vec<i32>,

    pub local_cx: Vec<f32>,
    pub local_cy: Vec<f32>,
    pub local_cz: Vec<f32>,
    pub local_ex: Vec<f32>,
    pub local_ey: Vec<f32>,
    pub local_ez: Vec<f32>,

    pub world_cx: Vec<f32>,
    pub world_cy: Vec<f32>,
    pub world_cz: Vec<f32>,
    pub world_ex: Vec<f32>,
    pub world_ey: Vec<f32>,
    pub world_ez: Vec<f32>,

    /// Slots whose local bounds, transform link, or world override changed since last `sync_bounds`.
    pub dirty_bounds_slots: Vec<u32>,
    /// Last `TRANSFORM_EPOCH` observed by `sync_bounds`.
    pub last_synced_epoch: u64,
    /// Last `bounds_transform_measured` flag observed by `sync_bounds`.
    pub last_bounds_measured: Option<bool>,

    /// Loose/flat binary BVH over active finite non-empty renderers.
    pub bvh: RendererBvh,
    /// Compact side lists of untrusted-bounds renderers (rebuilt when BVH rebuilds).
    pub untrusted_camera_slots: Vec<u32>,
    pub untrusted_shadow_slots: Vec<u32>,
    pub gpu_driven_slots: Vec<u32>,
    pub probe_anchor_slots: Vec<u32>,
    /// Reusable visible-slot bitset for O(N/64 + hits) ascending insertion-order output.
    pub visible_bits: Vec<u64>,
    /// Always-zeroed shadow-split visible bitset + touched word list for O(touched) per-split output.
    pub shadow_vis_bits: Vec<u64>,
    pub shadow_vis_words: Vec<u32>,
    /// Reusable flag bitset marking `in_view` for untrusted Built-in RP draw collection.
    pub in_view_bits: Vec<u64>,
    /// Reusable BVH traversal stack `(node_idx, active_plane_mask)`.
    pub bvh_stack: Vec<(u32, u32)>,
}

// SAFETY: `RenderWorld` is protected by a global `Mutex` and only accessed on the main thread
// (or synchronized test threads).
unsafe impl Send for RendererTable {}

/// Dense SoA table of live `LODGroup` components.
#[derive(Default)]
pub struct LodGroupTable {
    pub alive: Vec<bool>,
    pub enabled_and_active: Vec<bool>,
    pub forced_level: Vec<i32>,
    pub lod_count: Vec<u8>,
    pub transition_heights: Vec<[f32; 8]>,
    pub extra_heights: Vec<Vec<f32>>,
    pub local_ref_point: Vec<[f32; 3]>,
    pub local_size: Vec<f32>,
    pub transform_headers: Vec<*mut TransformHierarchyHeader>,
    pub transform_slots: Vec<u32>,
    pub transform_versions: Vec<i32>,
    pub world_ref_point: Vec<[f32; 3]>,
    pub world_size: Vec<f32>,
    pub cached_cull_pass: Vec<u32>,
    pub cached_level: Vec<i32>,
    free_slots: Vec<u32>,
    cull_pass_counter: u32,
}

unsafe impl Send for LodGroupTable {}

/// Global native `RenderWorld` holding renderer, LOD, sorting-group, and per-pass draw tables.
#[derive(Default)]
pub struct RenderWorld {
    pub renderers: RendererTable,
    pub lod_groups: LodGroupTable,
    pub sorting_groups: SortingGroupTable,
    pub draw_tables: Vec<crate::draw_table::DrawTable>,
    pub(crate) draw_sort_scratch: crate::draw_table::SortScratch,
    pub draw_string_ids: crate::draw_table::NativeDrawStringIds,
    pub per_object_lights: crate::draw_table::PerObjectLightStore,
    pub builtin_lights: crate::draw_table::BuiltinLightStore,
    pub wind_profiles: crate::draw_table::NativeWindProfileStore,
}

impl RenderWorld {
    #[inline]
    pub fn draw_table_mut(&mut self, table_id: u32) -> &mut crate::draw_table::DrawTable {
        let idx = (table_id as usize).min(crate::draw_table::MAX_DRAW_TABLES - 1);
        if idx >= self.draw_tables.len() {
            self.draw_tables
                .resize_with(idx + 1, crate::draw_table::DrawTable::default);
        }
        &mut self.draw_tables[idx]
    }

    #[inline]
    pub fn invalidate_draw_slot_all(&mut self, slot: usize) {
        for dt in &mut self.draw_tables {
            dt.invalidate_slot(slot);
        }
    }

    pub fn clear_all_draw_tables(&mut self) {
        for dt in &mut self.draw_tables {
            dt.clear_all();
        }
        self.draw_sort_scratch.clear();
    }
}

static RENDER_WORLD: Mutex<Option<RenderWorld>> = Mutex::new(None);

pub fn with_render_world<R>(f: impl FnOnce(&mut RenderWorld) -> R) -> R {
    let mut guard: MutexGuard<'_, Option<RenderWorld>> =
        RENDER_WORLD.lock().unwrap_or_else(PoisonError::into_inner);
    let rw = guard.get_or_insert_with(RenderWorld::default);
    f(rw)
}

#[inline]
fn mark_header_has_render_link(header: *mut TransformHierarchyHeader) {
    if !header.is_null() {
        // SAFETY: `header` is live while registered by the caller.
        unsafe {
            (*header).flags |= HIERARCHY_FLAG_HAS_RENDER_LINK;
        }
    }
}

/// Scrubs any remaining references to `header` before `TransformWorld` frees it.
pub fn scrub_transform_header(header: *mut TransformHierarchyHeader) {
    if header.is_null() {
        return;
    }
    let mut guard = RENDER_WORLD.lock().unwrap_or_else(PoisonError::into_inner);
    let Some(rw) = guard.as_mut() else {
        return;
    };
    for h in rw.renderers.transform_headers.iter_mut() {
        if *h == header {
            *h = ptr::null_mut();
        }
    }
    for h in rw.lod_groups.transform_headers.iter_mut() {
        if *h == header {
            *h = ptr::null_mut();
        }
    }
    rw.sorting_groups.scrub_transform_header(header);
    for dt in &mut rw.draw_tables {
        dt.scrub_transform_header(header);
    }
}

/// Invalidates cached `DrawTable` entries referencing `header` when a live hierarchy is compacted
/// or reset so slots re-resolve their updated transform slot indices.
pub fn scrub_draw_tables_for_transform_header(header: *mut TransformHierarchyHeader) {
    if header.is_null() {
        return;
    }
    let mut guard = RENDER_WORLD.lock().unwrap_or_else(PoisonError::into_inner);
    let Some(rw) = guard.as_mut() else {
        return;
    };
    for dt in &mut rw.draw_tables {
        dt.scrub_transform_header(header);
    }
}

/// Scrubs all transform header pointers during `TransformWorld::reset_all`.
pub fn scrub_all_transform_headers() {
    let mut guard = RENDER_WORLD.lock().unwrap_or_else(PoisonError::into_inner);
    let Some(rw) = guard.as_mut() else {
        return;
    };
    for h in rw.renderers.transform_headers.iter_mut() {
        *h = ptr::null_mut();
    }
    for h in rw.lod_groups.transform_headers.iter_mut() {
        *h = ptr::null_mut();
    }
    rw.sorting_groups.scrub_all_transform_headers();
    rw.clear_all_draw_tables();
}

impl RendererTable {
    #[inline]
    pub fn slot_count(&self) -> usize {
        self.flags.len()
    }

    pub fn clear(&mut self) {
        self.live_count = 0;
        self.flags.clear();
        self.layers.clear();
        self.shadow_modes.clear();
        self.rendering_layer_masks.clear();
        self.scene_culling_masks.clear();
        self.sorting_layer_values.clear();
        self.sorting_orders.clear();
        self.renderer_priorities.clear();
        self.sorting_group_slots.clear();
        self.lod_group_slots.clear();
        self.lod_level_masks.clear();
        self.rendered_frames.clear();
        self.transform_headers.clear();
        self.transform_slots.clear();
        self.transform_versions.clear();
        self.local_cx.clear();
        self.local_cy.clear();
        self.local_cz.clear();
        self.local_ex.clear();
        self.local_ey.clear();
        self.local_ez.clear();
        self.world_cx.clear();
        self.world_cy.clear();
        self.world_cz.clear();
        self.world_ex.clear();
        self.world_ey.clear();
        self.world_ez.clear();
        self.dirty_bounds_slots.clear();
        self.untrusted_camera_slots.clear();
        self.untrusted_shadow_slots.clear();
        self.gpu_driven_slots.clear();
        self.probe_anchor_slots.clear();
        self.bvh.clear();
        self.last_synced_epoch = 0;
        self.last_bounds_measured = None;
    }

    /// Appends a renderer at the end of the dense table (matching `OrderedRenderers.Add`)
    /// and returns its slot index.
    #[allow(clippy::too_many_arguments)]
    pub fn add(
        &mut self,
        flags: u32,
        layer: u8,
        shadow_mode: u8,
        rendering_layer_mask: u32,
        sorting_layer_value: i16,
        lod_group_slot: i32,
        lod_level_mask: u32,
        rendered_frame: i32,
        transform_header: *mut TransformHierarchyHeader,
        transform_slot: u32,
        local_center: [f32; 3],
        local_extents: [f32; 3],
        world_center: [f32; 3],
        world_extents: [f32; 3],
    ) -> u32 {
        let slot = self.flags.len() as u32;
        mark_header_has_render_link(transform_header);
        let init_flags = flags | RENDERER_FLAG_ALIVE | RENDERER_FLAG_BOUNDS_DIRTY;
        self.flags.push(init_flags);
        self.layers.push(layer & 31);
        self.shadow_modes.push(shadow_mode & 3);
        self.rendering_layer_masks.push(rendering_layer_mask);
        self.scene_culling_masks.push(u64::MAX);
        self.sorting_layer_values.push(sorting_layer_value);
        self.sorting_orders.push(0);
        self.renderer_priorities.push(0);
        self.sorting_group_slots.push(-1);
        self.lod_group_slots.push(lod_group_slot);
        self.lod_level_masks.push(lod_level_mask);
        self.rendered_frames.push(rendered_frame);
        self.transform_headers.push(transform_header);
        self.transform_slots.push(transform_slot);
        self.transform_versions.push(i32::MIN);
        self.local_cx.push(local_center[0]);
        self.local_cy.push(local_center[1]);
        self.local_cz.push(local_center[2]);
        self.local_ex.push(local_extents[0]);
        self.local_ey.push(local_extents[1]);
        self.local_ez.push(local_extents[2]);
        self.world_cx.push(world_center[0]);
        self.world_cy.push(world_center[1]);
        self.world_cz.push(world_center[2]);
        self.world_ex.push(world_extents[0]);
        self.world_ey.push(world_extents[1]);
        self.world_ez.push(world_extents[2]);
        self.dirty_bounds_slots.push(slot);
        self.live_count += 1;
        self.bvh.mark_structure_dirty();
        slot
    }

    /// Tombstones a renderer slot (matching `OrderedRenderers.Remove`).
    pub fn remove(&mut self, slot: u32) {
        let s = slot as usize;
        if s >= self.flags.len() {
            return;
        }
        if (self.flags[s] & RENDERER_FLAG_ALIVE) == 0 {
            return;
        }
        self.flags[s] = 0;
        self.transform_headers[s] = ptr::null_mut();
        self.live_count = self.live_count.saturating_sub(1);
        self.bvh.mark_structure_dirty();
    }

    /// Compacts all tombstones in-place, preserving exact insertion order (matching
    /// `OrderedRenderers.Compact` 1:1).
    pub fn compact(&mut self) -> u32 {
        let len = self.flags.len();
        let mut to = 0usize;
        for i in 0..len {
            if (self.flags[i] & RENDERER_FLAG_ALIVE) == 0 {
                continue;
            }
            if to != i {
                self.flags[to] = self.flags[i];
                self.layers[to] = self.layers[i];
                self.shadow_modes[to] = self.shadow_modes[i];
                self.rendering_layer_masks[to] = self.rendering_layer_masks[i];
                self.scene_culling_masks[to] = self.scene_culling_masks[i];
                self.sorting_layer_values[to] = self.sorting_layer_values[i];
                self.sorting_orders[to] = self.sorting_orders[i];
                self.renderer_priorities[to] = self.renderer_priorities[i];
                self.sorting_group_slots[to] = self.sorting_group_slots[i];
                self.lod_group_slots[to] = self.lod_group_slots[i];
                self.lod_level_masks[to] = self.lod_level_masks[i];
                self.rendered_frames[to] = self.rendered_frames[i];
                self.transform_headers[to] = self.transform_headers[i];
                self.transform_slots[to] = self.transform_slots[i];
                self.transform_versions[to] = self.transform_versions[i];
                self.local_cx[to] = self.local_cx[i];
                self.local_cy[to] = self.local_cy[i];
                self.local_cz[to] = self.local_cz[i];
                self.local_ex[to] = self.local_ex[i];
                self.local_ey[to] = self.local_ey[i];
                self.local_ez[to] = self.local_ez[i];
                self.world_cx[to] = self.world_cx[i];
                self.world_cy[to] = self.world_cy[i];
                self.world_cz[to] = self.world_cz[i];
                self.world_ex[to] = self.world_ex[i];
                self.world_ey[to] = self.world_ey[i];
                self.world_ez[to] = self.world_ez[i];
            }
            to += 1;
        }
        self.flags.truncate(to);
        self.layers.truncate(to);
        self.shadow_modes.truncate(to);
        self.rendering_layer_masks.truncate(to);
        self.scene_culling_masks.truncate(to);
        self.sorting_layer_values.truncate(to);
        self.sorting_orders.truncate(to);
        self.renderer_priorities.truncate(to);
        self.sorting_group_slots.truncate(to);
        self.lod_group_slots.truncate(to);
        self.lod_level_masks.truncate(to);
        self.rendered_frames.truncate(to);
        self.transform_headers.truncate(to);
        self.transform_slots.truncate(to);
        self.transform_versions.truncate(to);
        self.local_cx.truncate(to);
        self.local_cy.truncate(to);
        self.local_cz.truncate(to);
        self.local_ex.truncate(to);
        self.local_ey.truncate(to);
        self.local_ez.truncate(to);
        self.world_cx.truncate(to);
        self.world_cy.truncate(to);
        self.world_cz.truncate(to);
        self.world_ex.truncate(to);
        self.world_ey.truncate(to);
        self.world_ez.truncate(to);
        self.live_count = to;

        // Rebuild dirty_bounds_slots for any surviving slot still marked dirty.
        self.dirty_bounds_slots.clear();
        for i in 0..to {
            if (self.flags[i] & RENDERER_FLAG_BOUNDS_DIRTY) != 0 {
                self.dirty_bounds_slots.push(i as u32);
            }
        }
        self.bvh.mark_structure_dirty();
        to as u32
    }

    /// Updates a renderer's transform hierarchy link (called on reparenting, hierarchy compaction,
    /// or `RectTransform` replacement).
    pub fn set_transform(
        &mut self,
        slot: u32,
        header: *mut TransformHierarchyHeader,
        transform_slot: u32,
    ) {
        let s = slot as usize;
        if s >= self.flags.len() || (self.flags[s] & RENDERER_FLAG_ALIVE) == 0 {
            return;
        }
        mark_header_has_render_link(header);
        self.transform_headers[s] = header;
        self.transform_slots[s] = transform_slot;
        self.transform_versions[s] = i32::MIN;
        if (self.flags[s] & RENDERER_FLAG_BOUNDS_DIRTY) == 0 {
            self.flags[s] |= RENDERER_FLAG_BOUNDS_DIRTY;
            self.dirty_bounds_slots.push(slot);
        }
    }

    /// Marks a renderer's world bounds dirty (e.g. its leaf transform moved) without forcing a
    /// full-world transform scan.
    pub fn mark_bounds_dirty(&mut self, slot: u32) {
        let s = slot as usize;
        if s >= self.flags.len() || (self.flags[s] & RENDERER_FLAG_ALIVE) == 0 {
            return;
        }
        if (self.flags[s] & RENDERER_FLAG_BOUNDS_DIRTY) == 0 {
            self.flags[s] |= RENDERER_FLAG_BOUNDS_DIRTY;
            self.dirty_bounds_slots.push(slot);
        }
    }

    /// Updates a renderer's local bounds and marks world bounds dirty.
    pub fn set_local_bounds(&mut self, slot: u32, center: [f32; 3], extents: [f32; 3]) {
        let s = slot as usize;
        if s >= self.flags.len() || (self.flags[s] & RENDERER_FLAG_ALIVE) == 0 {
            return;
        }
        self.local_cx[s] = center[0];
        self.local_cy[s] = center[1];
        self.local_cz[s] = center[2];
        self.local_ex[s] = extents[0];
        self.local_ey[s] = extents[1];
        self.local_ez[s] = extents[2];
        if (self.flags[s] & RENDERER_FLAG_BOUNDS_DIRTY) == 0 {
            self.flags[s] |= RENDERER_FLAG_BOUNDS_DIRTY;
            self.dirty_bounds_slots.push(slot);
        }
    }

    /// Updates a renderer's world bounds directly (for `m_BoundsOverride` or dynamic-bounds
    /// renderers synced from C# `PrepareCullingBounds`).
    pub fn set_world_bounds(&mut self, slot: u32, center: [f32; 3], extents: [f32; 3]) {
        let s = slot as usize;
        if s >= self.flags.len() || (self.flags[s] & RENDERER_FLAG_ALIVE) == 0 {
            return;
        }
        let changed = self.world_cx[s].to_bits() != center[0].to_bits()
            || self.world_cy[s].to_bits() != center[1].to_bits()
            || self.world_cz[s].to_bits() != center[2].to_bits()
            || self.world_ex[s].to_bits() != extents[0].to_bits()
            || self.world_ey[s].to_bits() != extents[1].to_bits()
            || self.world_ez[s].to_bits() != extents[2].to_bits();
        if !changed {
            self.flags[s] &= !RENDERER_FLAG_BOUNDS_DIRTY;
            return;
        }
        self.world_cx[s] = center[0];
        self.world_cy[s] = center[1];
        self.world_cz[s] = center[2];
        self.world_ex[s] = extents[0];
        self.world_ey[s] = extents[1];
        self.world_ez[s] = extents[2];
        self.flags[s] &= !RENDERER_FLAG_BOUNDS_DIRTY;
        self.bvh.update_slot_bounds(
            slot,
            center[0],
            center[1],
            center[2],
            extents[0],
            extents[1],
            extents[2],
            self.layers[s],
            self.shadow_modes[s],
        );
    }

    /// Updates mutable culling metadata (`flags`, `layer`, `shadow_mode`, `rendering_layer_mask`,
    /// `sorting_layer_value`, `lod_group_slot`, `lod_level_mask`).
    #[allow(clippy::too_many_arguments)]
    pub fn set_meta(
        &mut self,
        slot: u32,
        flags: u32,
        layer: u8,
        shadow_mode: u8,
        rendering_layer_mask: u32,
        sorting_layer_value: i16,
        lod_group_slot: i32,
        lod_level_mask: u32,
    ) {
        let s = slot as usize;
        if s >= self.flags.len() || (self.flags[s] & RENDERER_FLAG_ALIVE) == 0 {
            return;
        }
        let prev = self.flags[s];
        // Preserve ALIVE, VISIBLE, and BOUNDS_DIRTY unless explicitly modified.
        let keep =
            prev & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_VISIBLE | RENDERER_FLAG_BOUNDS_DIRTY);
        let next = (flags
            & !(RENDERER_FLAG_ALIVE | RENDERER_FLAG_VISIBLE | RENDERER_FLAG_BOUNDS_DIRTY))
            | keep;
        let struct_mask = RENDERER_FLAG_FORCE_OFF
            | RENDERER_FLAG_GPU_DRIVEN
            | RENDERER_FLAG_TRUSTS_BOUNDS
            | RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS
            | RENDERER_FLAG_HAS_PROBE_ANCHOR
            | RENDERER_FLAG_NOTHING_TO_DRAW
            | RENDERER_FLAG_ACTIVE;
        if (prev & struct_mask) != (next & struct_mask) {
            self.bvh.mark_structure_dirty();
        }
        let prev_override =
            (prev & (RENDERER_FLAG_WORLD_BOUNDS_OVERRIDE | RENDERER_FLAG_DYNAMIC_BOUNDS)) != 0;
        let next_override =
            (next & (RENDERER_FLAG_WORLD_BOUNDS_OVERRIDE | RENDERER_FLAG_DYNAMIC_BOUNDS)) != 0;
        self.flags[s] = next;
        if prev_override && !next_override {
            self.transform_versions[s] = i32::MIN;
            if (self.flags[s] & RENDERER_FLAG_BOUNDS_DIRTY) == 0 {
                self.flags[s] |= RENDERER_FLAG_BOUNDS_DIRTY;
                self.dirty_bounds_slots.push(slot);
            }
        }
        let new_layer = layer & 31;
        let new_shadow = shadow_mode & 3;
        if self.layers[s] != new_layer || self.shadow_modes[s] != new_shadow {
            self.layers[s] = new_layer;
            self.shadow_modes[s] = new_shadow;
            self.bvh.update_slot_metadata(slot, new_layer, new_shadow);
        }
        self.rendering_layer_masks[s] = rendering_layer_mask;
        self.sorting_layer_values[s] = sorting_layer_value;
        self.lod_group_slots[s] = lod_group_slot;
        self.lod_level_masks[s] = lod_level_mask;
    }

    /// Updates a renderer's 64-bit Unity scene culling mask (used for Preview / Prefab Stage isolation).
    #[inline]
    pub fn set_scene_culling_mask(&mut self, slot: u32, scene_culling_mask: u64) {
        let s = slot as usize;
        if s >= self.flags.len() || (self.flags[s] & RENDERER_FLAG_ALIVE) == 0 {
            return;
        }
        self.scene_culling_masks[s] = scene_culling_mask;
    }

    /// Updates a renderer's sorting order, renderer priority, and enclosing sorting-group slot.
    pub fn set_sorting(
        &mut self,
        slot: u32,
        sorting_order: i32,
        renderer_priority: i32,
        sorting_group_slot: i32,
    ) {
        let s = slot as usize;
        if s >= self.flags.len() || (self.flags[s] & RENDERER_FLAG_ALIVE) == 0 {
            return;
        }
        self.sorting_orders[s] = sorting_order;
        self.renderer_priorities[s] = renderer_priority;
        self.sorting_group_slots[s] = sorting_group_slot;
    }

    /// Bulk-updates enclosing sorting-group slots for all live renderers (zero allocations).
    pub fn set_sorting_group_slots(&mut self, slots: &[i32]) {
        let n = self.sorting_group_slots.len();
        let copy = n.min(slots.len());
        self.sorting_group_slots[..copy].copy_from_slice(&slots[..copy]);
        if copy < n {
            self.sorting_group_slots[copy..n].fill(-1);
        }
    }

    /// Mirrors managed `m_IsVisible` and `m_RenderedFrame` into native state.
    pub fn set_visibility_state(&mut self, slot: u32, visible: bool, rendered_frame: i32) {
        let s = slot as usize;
        if s >= self.flags.len() || (self.flags[s] & RENDERER_FLAG_ALIVE) == 0 {
            return;
        }
        if visible {
            self.flags[s] |= RENDERER_FLAG_VISIBLE;
        } else {
            self.flags[s] &= !RENDERER_FLAG_VISIBLE;
        }
        self.rendered_frames[s] = rendered_frame;
    }

    /// Returns cached world bounds for `slot` after ensuring its transform is clean.
    pub fn get_world_bounds(
        &mut self,
        slot: u32,
        transform_measured: bool,
        bounds_measured: bool,
    ) -> Option<([f32; 3], [f32; 3])> {
        let s = slot as usize;
        if s >= self.flags.len() || (self.flags[s] & RENDERER_FLAG_ALIVE) == 0 {
            return None;
        }
        if (self.flags[s] & (RENDERER_FLAG_WORLD_BOUNDS_OVERRIDE | RENDERER_FLAG_DYNAMIC_BOUNDS))
            == 0
        {
            self.update_single_transform_bounds(s, transform_measured, bounds_measured);
        }
        Some((
            [self.world_cx[s], self.world_cy[s], self.world_cz[s]],
            [self.world_ex[s], self.world_ey[s], self.world_ez[s]],
        ))
    }

    #[inline]
    fn update_single_transform_bounds(
        &mut self,
        s: usize,
        transform_measured: bool,
        bounds_measured: bool,
    ) -> bool {
        let header = self.transform_headers[s];
        if header.is_null() {
            self.flags[s] &= !RENDERER_FLAG_BOUNDS_DIRTY;
            return false;
        }
        let tslot = self.transform_slots[s];
        // SAFETY: `header` is live (scrubbed before free) and `tslot < header.count`.
        let (ver, dirty_node) = unsafe {
            let h = &*header;
            if tslot >= h.count {
                self.flags[s] &= !RENDERER_FLAG_BOUNDS_DIRTY;
                return false;
            }
            let v = *h.versions.add(tslot as usize);
            let nf = *h.node_flags.add(tslot as usize);
            (v, (nf & NODE_FLAG_WORLD_DIRTY) != 0)
        };
        let force_dirty = (self.flags[s] & RENDERER_FLAG_BOUNDS_DIRTY) != 0
            || self.last_bounds_measured != Some(bounds_measured);
        if !force_dirty && !dirty_node && ver == self.transform_versions[s] {
            return false;
        }
        // SAFETY: main-thread exclusive access to `header`.
        let mat = unsafe {
            if dirty_node {
                hierarchy::ensure_world(&mut *header, tslot, transform_measured);
            }
            *(*header).local_to_world.add(tslot as usize)
        };
        let (wc, we) = math::transform_bounds_to_world(
            [self.local_cx[s], self.local_cy[s], self.local_cz[s]],
            [self.local_ex[s], self.local_ey[s], self.local_ez[s]],
            &mat,
            bounds_measured,
        );
        self.transform_versions[s] = ver;
        self.flags[s] &= !RENDERER_FLAG_BOUNDS_DIRTY;
        let changed = self.world_cx[s].to_bits() != wc[0].to_bits()
            || self.world_cy[s].to_bits() != wc[1].to_bits()
            || self.world_cz[s].to_bits() != wc[2].to_bits()
            || self.world_ex[s].to_bits() != we[0].to_bits()
            || self.world_ey[s].to_bits() != we[1].to_bits()
            || self.world_ez[s].to_bits() != we[2].to_bits();
        if changed {
            self.world_cx[s] = wc[0];
            self.world_cy[s] = wc[1];
            self.world_cz[s] = wc[2];
            self.world_ex[s] = we[0];
            self.world_ey[s] = we[1];
            self.world_ez[s] = we[2];
            self.bvh.update_slot_bounds(
                s as u32,
                wc[0],
                wc[1],
                wc[2],
                we[0],
                we[1],
                we[2],
                self.layers[s],
                self.shadow_modes[s],
            );
        }
        changed
    }

    /// Synchronizes world bounds from `TransformWorld` for any dirty renderers and ensures the
    /// BVH & auxiliary lists are up to date before culling.
    pub fn sync_bounds_and_bvh(&mut self, transform_measured: bool, bounds_measured: bool) {
        let epoch = current_transform_epoch();
        let measured_changed = self.last_bounds_measured != Some(bounds_measured);
        let transforms_changed = epoch != self.last_synced_epoch || measured_changed;

        if transforms_changed {
            let count = self.flags.len();
            for s in 0..count {
                let f = self.flags[s];
                if (f & RENDERER_FLAG_ALIVE) == 0 {
                    continue;
                }
                if (f & (RENDERER_FLAG_WORLD_BOUNDS_OVERRIDE | RENDERER_FLAG_DYNAMIC_BOUNDS)) != 0 {
                    self.flags[s] = f & !RENDERER_FLAG_BOUNDS_DIRTY;
                    continue;
                }
                self.update_single_transform_bounds(s, transform_measured, bounds_measured);
            }
            self.dirty_bounds_slots.clear();
            self.last_synced_epoch = epoch;
            self.last_bounds_measured = Some(bounds_measured);
        } else if !self.dirty_bounds_slots.is_empty() {
            let dirty = std::mem::take(&mut self.dirty_bounds_slots);
            for &slot in &dirty {
                let s = slot as usize;
                if s >= self.flags.len() {
                    continue;
                }
                let f = self.flags[s];
                if (f & RENDERER_FLAG_ALIVE) == 0 {
                    continue;
                }
                if (f & (RENDERER_FLAG_WORLD_BOUNDS_OVERRIDE | RENDERER_FLAG_DYNAMIC_BOUNDS)) != 0 {
                    self.flags[s] = f & !RENDERER_FLAG_BOUNDS_DIRTY;
                    continue;
                }
                self.update_single_transform_bounds(s, transform_measured, bounds_measured);
            }
            // Restore capacity of reusable dirty scratch buffer.
            let mut empty = dirty;
            empty.clear();
            self.dirty_bounds_slots = empty;
        }

        if self.bvh.dirty_structure {
            self.rebuild_aux_lists();
            if self.live_count > BVH_THRESHOLD {
                self.bvh.rebuild(
                    self.flags.len(),
                    &self.flags,
                    RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE,
                    RENDERER_FLAG_FORCE_OFF | RENDERER_FLAG_GPU_DRIVEN,
                    &self.layers,
                    &self.shadow_modes,
                    &self.world_cx,
                    &self.world_cy,
                    &self.world_cz,
                    &self.world_ex,
                    &self.world_ey,
                    &self.world_ez,
                );
            } else {
                // Keep structure flag clear while below threshold so we don't rebuild aux lists
                // redundantly every cull.
                self.bvh.nodes.clear();
                self.bvh.dirty_structure = false;
            }
        }
    }

    /// Forces a BVH build even below `BVH_THRESHOLD` (used by differential equivalence tests).
    pub fn force_rebuild_bvh(&mut self) {
        self.rebuild_aux_lists();
        self.bvh.rebuild(
            self.flags.len(),
            &self.flags,
            RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE,
            RENDERER_FLAG_FORCE_OFF | RENDERER_FLAG_GPU_DRIVEN,
            &self.layers,
            &self.shadow_modes,
            &self.world_cx,
            &self.world_cy,
            &self.world_cz,
            &self.world_ex,
            &self.world_ey,
            &self.world_ez,
        );
    }

    fn rebuild_aux_lists(&mut self) {
        self.untrusted_camera_slots.clear();
        self.untrusted_shadow_slots.clear();
        self.gpu_driven_slots.clear();
        self.probe_anchor_slots.clear();
        for s in 0..self.flags.len() {
            let f = self.flags[s];
            if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
                != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
                || (f & RENDERER_FLAG_FORCE_OFF) != 0
            {
                continue;
            }
            if (f & RENDERER_FLAG_HAS_PROBE_ANCHOR) != 0 {
                self.probe_anchor_slots.push(s as u32);
            }
            if (f & RENDERER_FLAG_GPU_DRIVEN) != 0 {
                self.gpu_driven_slots.push(s as u32);
            }
            if (f & RENDERER_FLAG_TRUSTS_BOUNDS) == 0 {
                self.untrusted_camera_slots.push(s as u32);
            }
            if (f & RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS) == 0 {
                self.untrusted_shadow_slots.push(s as u32);
            }
        }
    }

    /// Collects all visible renderers whose `rendered_frame != last_frame`, clears their
    /// `RENDERER_FLAG_VISIBLE` bit, and writes their slot indices into `out_slots`.
    pub fn collect_invisible(&mut self, last_frame: i32, out_slots: &mut [u32]) -> u32 {
        let mut written = 0usize;
        let cap = out_slots.len();
        for s in 0..self.flags.len() {
            let f = self.flags[s];
            if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_VISIBLE))
                != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_VISIBLE)
            {
                continue;
            }
            if self.rendered_frames[s] == last_frame {
                continue;
            }
            if written < cap {
                self.flags[s] = f & !RENDERER_FLAG_VISIBLE;
                out_slots[written] = s as u32;
                written += 1;
            }
        }
        written as u32
    }
}

impl LodGroupTable {
    pub fn clear(&mut self) {
        self.alive.clear();
        self.enabled_and_active.clear();
        self.forced_level.clear();
        self.lod_count.clear();
        self.transition_heights.clear();
        self.extra_heights.clear();
        self.local_ref_point.clear();
        self.local_size.clear();
        self.transform_headers.clear();
        self.transform_slots.clear();
        self.transform_versions.clear();
        self.world_ref_point.clear();
        self.world_size.clear();
        self.cached_cull_pass.clear();
        self.cached_level.clear();
        self.free_slots.clear();
        self.cull_pass_counter = 0;
    }

    pub fn next_cull_pass(&mut self) -> u32 {
        self.cull_pass_counter = self.cull_pass_counter.wrapping_add(1);
        if self.cull_pass_counter == 0 {
            self.cull_pass_counter = 1;
            self.cached_cull_pass.fill(0);
        }
        self.cull_pass_counter
    }

    #[allow(clippy::too_many_arguments)]
    pub fn create(
        &mut self,
        enabled_and_active: bool,
        forced_level: i32,
        local_ref_point: [f32; 3],
        local_size: f32,
        heights: &[f32],
        header: *mut TransformHierarchyHeader,
        transform_slot: u32,
    ) -> u32 {
        mark_header_has_render_link(header);
        let mut h8 = [0.0f32; 8];
        let mut extra = Vec::new();
        let count = heights.len().min(u8::MAX as usize);
        for (i, &h) in heights.iter().take(count).enumerate() {
            if i < 8 {
                h8[i] = h;
            } else {
                extra.push(h);
            }
        }
        if let Some(slot) = self.free_slots.pop() {
            let s = slot as usize;
            self.alive[s] = true;
            self.enabled_and_active[s] = enabled_and_active;
            self.forced_level[s] = forced_level;
            self.lod_count[s] = count as u8;
            self.transition_heights[s] = h8;
            self.extra_heights[s] = extra;
            self.local_ref_point[s] = local_ref_point;
            self.local_size[s] = local_size;
            self.transform_headers[s] = header;
            self.transform_slots[s] = transform_slot;
            self.transform_versions[s] = i32::MIN;
            self.world_ref_point[s] = [0.0; 3];
            self.world_size[s] = local_size;
            self.cached_cull_pass[s] = 0;
            self.cached_level[s] = -1;
            return slot;
        }
        let slot = self.alive.len() as u32;
        self.alive.push(true);
        self.enabled_and_active.push(enabled_and_active);
        self.forced_level.push(forced_level);
        self.lod_count.push(count as u8);
        self.transition_heights.push(h8);
        self.extra_heights.push(extra);
        self.local_ref_point.push(local_ref_point);
        self.local_size.push(local_size);
        self.transform_headers.push(header);
        self.transform_slots.push(transform_slot);
        self.transform_versions.push(i32::MIN);
        self.world_ref_point.push([0.0; 3]);
        self.world_size.push(local_size);
        self.cached_cull_pass.push(0);
        self.cached_level.push(-1);
        slot
    }

    pub fn destroy(&mut self, slot: u32) {
        let s = slot as usize;
        if s >= self.alive.len() || !self.alive[s] {
            return;
        }
        self.alive[s] = false;
        self.enabled_and_active[s] = false;
        self.transform_headers[s] = ptr::null_mut();
        self.extra_heights[s].clear();
        self.free_slots.push(slot);
    }

    #[allow(clippy::too_many_arguments)]
    pub fn update(
        &mut self,
        slot: u32,
        enabled_and_active: bool,
        forced_level: i32,
        local_ref_point: [f32; 3],
        local_size: f32,
        heights: &[f32],
        header: *mut TransformHierarchyHeader,
        transform_slot: u32,
    ) {
        let s = slot as usize;
        if s >= self.alive.len() || !self.alive[s] {
            return;
        }
        mark_header_has_render_link(header);
        self.enabled_and_active[s] = enabled_and_active;
        self.forced_level[s] = forced_level;
        let count = heights.len().min(u8::MAX as usize);
        self.lod_count[s] = count as u8;
        self.extra_heights[s].clear();
        for (i, &h) in heights.iter().take(count).enumerate() {
            if i < 8 {
                self.transition_heights[s][i] = h;
            } else {
                self.extra_heights[s].push(h);
            }
        }
        let local_changed = self.local_ref_point[s][0].to_bits() != local_ref_point[0].to_bits()
            || self.local_ref_point[s][1].to_bits() != local_ref_point[1].to_bits()
            || self.local_ref_point[s][2].to_bits() != local_ref_point[2].to_bits()
            || self.local_size[s].to_bits() != local_size.to_bits()
            || self.transform_headers[s] != header
            || self.transform_slots[s] != transform_slot;
        self.local_ref_point[s] = local_ref_point;
        self.local_size[s] = local_size;
        self.transform_headers[s] = header;
        self.transform_slots[s] = transform_slot;
        if local_changed {
            self.transform_versions[s] = i32::MIN;
        }
        self.cached_cull_pass[s] = 0;
    }

    /// Evaluates the active LOD level for `slot` under `params`, caching the result for `cull_pass`.
    /// Returns [`LOD_GROUP_PASSTHROUGH`] when the group is inactive/disabled, `-1` when culled,
    /// or `0..lod_count` for the active level.
    #[inline]
    pub fn evaluate_level(
        &mut self,
        slot: usize,
        params: &NativeLodParams,
        cull_pass: u32,
        transform_measured: bool,
    ) -> i32 {
        if slot >= self.alive.len() || !self.alive[slot] || !self.enabled_and_active[slot] {
            return LOD_GROUP_PASSTHROUGH;
        }
        if cull_pass != 0 && self.cached_cull_pass[slot] == cull_pass {
            return self.cached_level[slot];
        }
        let lod_count = self.lod_count[slot] as i32;
        if lod_count == 0 {
            self.cached_cull_pass[slot] = cull_pass;
            self.cached_level[slot] = -1;
            return -1;
        }
        let forced = self.forced_level[slot];
        if forced >= 0 {
            let lvl = forced.min(lod_count - 1);
            self.cached_cull_pass[slot] = cull_pass;
            self.cached_level[slot] = lvl;
            return lvl;
        }

        // Ensure world reference point and world size are current.
        let header = self.transform_headers[slot];
        if !header.is_null() {
            let tslot = self.transform_slots[slot];
            // SAFETY: `header` is live (scrubbed before free).
            unsafe {
                let h = &*header;
                if tslot < h.count {
                    let ver = *h.versions.add(tslot as usize);
                    let dirty = (*h.node_flags.add(tslot as usize) & NODE_FLAG_WORLD_DIRTY) != 0;
                    if dirty || ver != self.transform_versions[slot] {
                        if dirty {
                            hierarchy::ensure_world(&mut *header, tslot, transform_measured);
                        }
                        self.world_ref_point[slot] =
                            hierarchy::transform_point(&*header, tslot, self.local_ref_point[slot]);
                        let scale = *(*header).world_lossy_scale.add(tslot as usize);
                        let max_scale = scale[0].abs().max(scale[1].abs().max(scale[2].abs()));
                        self.world_size[slot] = self.local_size[slot] * max_scale;
                        self.transform_versions[slot] = ver;
                    }
                }
            }
        }

        let distance = if params.orthographic != 0 {
            params.dist_or_scale_sq
        } else {
            let r = self.world_ref_point[slot];
            let tx = r[0] - params.cam_pos[0];
            let ty = r[1] - params.cam_pos[1];
            let tz = r[2] - params.cam_pos[2];
            // Exact float summation order matching `LODGroup.LevelFor`.
            (((tz * tz + ty * ty) + tx * tx) * params.dist_or_scale_sq).sqrt()
        };

        let world_size = self.world_size[slot];
        let mut level = -1i32;
        let min_lvl = params.min_level.max(0) as usize;
        let count = lod_count as usize;
        for i in min_lvl..count {
            let h = if i < 8 {
                self.transition_heights[slot][i]
            } else {
                self.extra_heights[slot][i - 8]
            };
            if distance < world_size / h {
                level = i as i32;
                break;
            }
        }
        self.cached_cull_pass[slot] = cull_pass;
        self.cached_level[slot] = level;
        level
    }

    #[inline]
    pub fn renderer_passes_lod(
        &mut self,
        lod_group_slot: i32,
        lod_level_mask: u32,
        params: &NativeLodParams,
        cull_pass: u32,
        transform_measured: bool,
    ) -> bool {
        if lod_group_slot < 0 || params.has_camera == 0 {
            return true;
        }
        let level = self.evaluate_level(
            lod_group_slot as usize,
            params,
            cull_pass,
            transform_measured,
        );
        if level == LOD_GROUP_PASSTHROUGH {
            return true;
        }
        if level < 0 {
            return false;
        }
        let bit = 1u32.checked_shl(level as u32).unwrap_or(0);
        (lod_level_mask & bit) != 0
    }
}
