//! The native world C API table (`WorldApi`), mirrored in `managed/UnityEngine/Core/TransformWorld.cs`.

use crate::culling::{
    self, BuiltinCullParams, BuiltinShadowCullParams, CullCounts, NativeBoundingSphere,
    NativeCullingGroupEvent, NativePlane, ShadowCasterBoundsParams, ShadowSplitCullParams,
    SrpCullParams,
};
use crate::draw_table::{
    self, NativeBuiltinLight, NativeDrawEntry, NativeDrawStringIds, NativeShadowEmitParams,
    NativeShadowEmitResult, NativeSlotLighting, NativeSortKey, NativeVisibleEmitParams,
    NativeWindProfileRange, NativeWindProp,
};
use crate::hierarchy::{self, TransformHierarchyHeader};
use crate::light_indexing::{
    self, NativeLightObject, NativeObjectIndexRange, NativePreparedLight, NativePreparedProbe,
    NativeProbeObject,
};
use crate::math;
use crate::particles::{self, ParticleApi};
use crate::render_world::{self, NativeSortLevel, NativeSortingGroupDesc};
use crate::skinning::{self, SkinningApi};
use crate::terrain_trees::{
    self, NativeTerrainLegacyBillboard, NativeTerrainTreeCullCounts, NativeTerrainTreeCullParams,
    NativeTerrainTreeInstance, NativeTerrainTreePartDesc, NativeTerrainTreeVisibleDraw,
};
use crate::world;

/// Version of [`WorldApi`]; both Rust and managed sides verify this before installing.
pub const WORLD_API_VERSION: u32 = 4;

/// Version of [`RenderWorldApi`]; both Rust and managed sides verify this before installing.
pub const RENDER_WORLD_API_VERSION: u32 = 9;

#[repr(C)]
pub struct WorldApi {
    pub version: u32,
    /// `(is_rect, instance_id, capacity) -> *mut TransformHierarchyHeader`
    pub create_root: extern "C" fn(i32, i32, u32) -> *mut TransformHierarchyHeader,
    /// `(header)` — unregisters and frees the pinned header and its backing SoA slab.
    pub destroy_hierarchy: extern "C" fn(*mut TransformHierarchyHeader),
    /// `(header, new_capacity)` — reallocates the backing SoA slab to `new_capacity` (`>= count`).
    pub reserve: extern "C" fn(*mut TransformHierarchyHeader, u32),
    /// `(header, parent_slot, local_pos*, local_rot*, local_scale*, version, pose_version, node_flags, instance_id) -> slot`
    pub append_node: extern "C" fn(
        *mut TransformHierarchyHeader,
        i32,
        *const f32,
        *const f32,
        *const f32,
        i32,
        i32,
        u32,
        i32,
    ) -> i32,
    /// `(header, slot) -> tombstoned count`
    pub tombstone_subtree: extern "C" fn(*mut TransformHierarchyHeader, u32) -> u32,
    /// `(header, new_capacity, out_slot_map_or_null)`
    pub compact_and_reserve: extern "C" fn(*mut TransformHierarchyHeader, u32, *mut i32),
    /// `(header, capacity)` — resets `header` for a bulk pre-order rebuild.
    pub reset_for_rebuild: extern "C" fn(*mut TransformHierarchyHeader, u32),
    /// `(header, slot, pose_changed)` — marks `slot` and its descendants dirty (leaf-fast, lock-free).
    pub mark_subtree_dirty: extern "C" fn(*mut TransformHierarchyHeader, u32, i32),
    /// `(header, slot, measured)` — ensures `slot` has clean world pose/matrix (lock-free).
    pub ensure_world: extern "C" fn(*mut TransformHierarchyHeader, u32, i32),
    /// `(header, measured)` — propagates all dirty nodes in `header` (lock-free).
    pub propagate_hierarchy: extern "C" fn(*mut TransformHierarchyHeader, i32),
    /// `(measured, include_rect) -> dirty hierarchies propagated` (parallel over `unbound-jobs`).
    pub propagate_all: extern "C" fn(i32, i32) -> u32,
    /// `(header, slot, out_matrix16)` — computes `worldToLocalMatrix` (lock-free).
    pub world_to_local_matrix: extern "C" fn(*const TransformHierarchyHeader, u32, *mut f32),
    /// `(header, slot, in_point3, out_point3)` — `Transform.TransformPoint` (lock-free).
    pub transform_point: extern "C" fn(*const TransformHierarchyHeader, u32, *const f32, *mut f32),
    /// `(header, slot, in_point3, out_point3)` — `Transform.InverseTransformPoint` (lock-free).
    pub inverse_transform_point:
        extern "C" fn(*const TransformHierarchyHeader, u32, *const f32, *mut f32),
    /// `(header, slot, in_quat4, out_quat4)` — `Transform.InverseHierarchyRotation` (lock-free).
    pub inverse_hierarchy_rotation:
        extern "C" fn(*const TransformHierarchyHeader, u32, *const f32, *mut f32),
    /// Frees all registered hierarchies (clean teardown/reset).
    pub reset_all: extern "C" fn(),
    /// Native particle simulation and noise API (`ParticleApi`).
    pub particle_api: extern "C" fn() -> *const ParticleApi,
    /// Native render-world SoA bounds and culling API (`RenderWorldApi`).
    pub render_world_api: extern "C" fn() -> *const RenderWorldApi,
    /// Native SIMD + parallel skinning API (`SkinningApi`).
    pub skinning_api: extern "C" fn() -> *const SkinningApi,
}

#[repr(C)]
pub struct RenderWorldApi {
    pub version: u32,
    pub transform_epoch_ptr: extern "C" fn() -> *mut u64,
    pub renderer_add: extern "C" fn(
        u32,
        u8,
        u8,
        u32,
        i16,
        i32,
        u32,
        i32,
        *mut TransformHierarchyHeader,
        u32,
        *const f32,
        *const f32,
        *const f32,
        *const f32,
    ) -> u32,
    pub renderer_remove: extern "C" fn(u32),
    pub renderer_compact: extern "C" fn() -> u32,
    pub renderer_set_transform: extern "C" fn(u32, *mut TransformHierarchyHeader, u32),
    pub renderer_mark_bounds_dirty: extern "C" fn(u32),
    pub renderer_set_local_bounds: extern "C" fn(u32, *const f32, *const f32),
    pub renderer_set_world_bounds: extern "C" fn(u32, *const f32, *const f32),
    pub renderer_set_meta: extern "C" fn(u32, u32, u8, u8, u32, i16, i32, u32),
    pub renderer_set_visibility: extern "C" fn(u32, i32, i32),
    pub renderer_get_world_bounds: extern "C" fn(u32, i32, i32, *mut f32, *mut f32) -> i32,
    pub lod_group_create: extern "C" fn(
        i32,
        i32,
        *const f32,
        f32,
        *const f32,
        u32,
        *mut TransformHierarchyHeader,
        u32,
    ) -> u32,
    pub lod_group_destroy: extern "C" fn(u32),
    pub lod_group_update: extern "C" fn(
        u32,
        i32,
        i32,
        *const f32,
        f32,
        *const f32,
        u32,
        *mut TransformHierarchyHeader,
        u32,
    ),
    pub cull_camera_srp: extern "C" fn(
        *const SrpCullParams,
        *mut u32,
        u32,
        *mut u32,
        u32,
        *mut u32,
        u32,
        *mut u32,
        u32,
        *mut CullCounts,
    ),
    pub cull_camera_builtin:
        extern "C" fn(*const BuiltinCullParams, *mut u32, u32, *mut u32, u32, *mut CullCounts),
    pub cull_shadow_split:
        extern "C" fn(*const ShadowSplitCullParams, *mut u32, u32, *mut u32, u32, *mut CullCounts),
    pub compute_shadow_caster_bounds:
        extern "C" fn(*const ShadowCasterBoundsParams, *mut f32, *mut f32) -> i32,
    pub cull_builtin_shadow_casters: extern "C" fn(
        *const BuiltinShadowCullParams,
        *mut u32,
        u32,
        *mut u32,
        u32,
        *mut CullCounts,
    ),
    pub collect_invisible: extern "C" fn(i32, *mut u32, u32) -> u32,
    pub evaluate_culling_group: extern "C" fn(
        *const NativeBoundingSphere,
        u32,
        *mut u8,
        *mut u8,
        *const NativePlane,
        *const f32,
        u32,
        *const f32,
        i32,
        *mut NativeCullingGroupEvent,
        u32,
    ) -> u32,
    pub gather_transform_dispatch: extern "C" fn(
        *const *mut TransformHierarchyHeader,
        *const u32,
        u32,
        i32,
        i32,
        *mut f32,
        *mut f32,
        *mut f32,
        *mut f32,
        *mut i32,
    ),
    pub transform_bounds_to_world:
        extern "C" fn(*const f32, *const f32, *const f32, i32, *mut f32, *mut f32),
    pub reset_all: extern "C" fn(),

    // Version 4..7: Multi-table native SoA 3D & Built-in RP draw tables with direct submission.
    pub draw_table_reset: extern "C" fn(u32, u32),
    pub draw_table_update_material_handle: extern "C" fn(u32, u32, u64),
    pub draw_table_set_slot: extern "C" fn(
        u32,
        u32,
        u32,
        u8,
        *mut TransformHierarchyHeader,
        u32,
        i32,
        *const NativeDrawEntry,
        u32,
        *const NativeSlotLighting,
        i32,
        i32,
        i32,
        i32,
        u32,
        f32,
        *mut i64,
    ),
    pub draw_table_cull_and_emit_shadow_split: extern "C" fn(
        u32,
        *const ShadowSplitCullParams,
        *const NativeShadowEmitParams,
        *mut NativeShadowEmitResult,
    ),
    pub draw_table_collect_and_emit_visible: extern "C" fn(
        u32,
        *const u32,
        u32,
        *const NativeVisibleEmitParams,
        *mut NativeShadowEmitResult,
    ),
    pub draw_table_sort_and_emit_mixed: extern "C" fn(
        u32,
        *const NativeShadowEmitParams,
        *const NativeSortKey,
        u32,
        *const NativeSortLevel,
        u32,
        *mut NativeShadowEmitResult,
    ),

    // Version 5: Native Terrain tree SoA instancing, culling, LOD & prototype batching.
    pub terrain_trees_upsert: extern "C" fn(
        u32,
        *const f32,
        *const f32,
        *const NativeTerrainTreePartDesc,
        u32,
        *const NativeTerrainTreeInstance,
        u32,
    ) -> u32,
    pub terrain_trees_destroy: extern "C" fn(u32),
    pub terrain_trees_cull: extern "C" fn(
        u32,
        *const NativeTerrainTreeCullParams,
        *mut NativeTerrainTreeVisibleDraw,
        u32,
        *mut NativeTerrainLegacyBillboard,
        u32,
        *mut NativeTerrainTreeCullCounts,
    ),

    // Version 6: Native SrpContext per-object light & reflection probe indexing.
    pub assign_object_lights: extern "C" fn(
        *const NativePreparedLight,
        u32,
        *const NativeLightObject,
        u32,
        u32,
        i32,
        *mut NativeObjectIndexRange,
        *mut i32,
        *mut u8,
        u32,
        *mut u32,
    ) -> u32,
    pub assign_object_probes: extern "C" fn(
        *const NativePreparedProbe,
        u32,
        *const NativeProbeObject,
        u32,
        u32,
        *mut NativeObjectIndexRange,
        *mut i32,
        u32,
        *mut u32,
    ) -> u32,

    // Version 7: Direct Rust-to-Rust stream submission, SortingGroups, PerObjectData & Built-in RP.
    pub draw_table_has_direct_sink: extern "C" fn() -> u32,
    pub draw_table_submit_segment: extern "C" fn(u32, u32) -> u32,
    pub draw_table_set_string_ids: extern "C" fn(*const NativeDrawStringIds),
    pub draw_table_set_per_object_lights: extern "C" fn(
        i32,
        i32,
        i32,
        i32,
        i32,
        *const NativePreparedLight,
        u32,
        *const i32,
        u32,
        *const u8,
        *const NativeObjectIndexRange,
        u32,
    ),
    pub draw_table_set_builtin_lights:
        extern "C" fn(i32, i32, *const f32, *const NativeBuiltinLight, u32),
    pub draw_table_sort_keys:
        extern "C" fn(*mut NativeSortKey, u32, *const NativeSortLevel, u32, u32),
    pub sorting_groups_sync: extern "C" fn(*const NativeSortingGroupDesc, u32, *const i32, u32),
    pub renderer_set_sorting: extern "C" fn(u32, i32, i32, i32),
    // Version 8: 64-bit scene culling mask per renderer for Preview / Prefab Stage isolation.
    pub renderer_set_scene_culling_mask: extern "C" fn(u32, u64),
    // Version 9: Shared per-frame SpeedTree wind profiles for native `DrawTable` emission.
    pub draw_table_set_wind_profiles:
        extern "C" fn(*const NativeWindProfileRange, u32, *const NativeWindProp, u32),
}

static RENDER_API: RenderWorldApi = RenderWorldApi {
    version: RENDER_WORLD_API_VERSION,
    transform_epoch_ptr: rw_transform_epoch_ptr,
    renderer_add: rw_renderer_add,
    renderer_remove: rw_renderer_remove,
    renderer_compact: rw_renderer_compact,
    renderer_set_transform: rw_renderer_set_transform,
    renderer_mark_bounds_dirty: rw_renderer_mark_bounds_dirty,
    renderer_set_local_bounds: rw_renderer_set_local_bounds,
    renderer_set_world_bounds: rw_renderer_set_world_bounds,
    renderer_set_meta: rw_renderer_set_meta,
    renderer_set_visibility: rw_renderer_set_visibility,
    renderer_get_world_bounds: rw_renderer_get_world_bounds,
    lod_group_create: rw_lod_group_create,
    lod_group_destroy: rw_lod_group_destroy,
    lod_group_update: rw_lod_group_update,
    cull_camera_srp: rw_cull_camera_srp,
    cull_camera_builtin: rw_cull_camera_builtin,
    cull_shadow_split: rw_cull_shadow_split,
    compute_shadow_caster_bounds: rw_compute_shadow_caster_bounds,
    cull_builtin_shadow_casters: rw_cull_builtin_shadow_casters,
    collect_invisible: rw_collect_invisible,
    evaluate_culling_group: rw_evaluate_culling_group,
    gather_transform_dispatch: rw_gather_transform_dispatch,
    transform_bounds_to_world: rw_transform_bounds_to_world,
    reset_all: rw_reset_all,
    draw_table_reset: rw_draw_table_reset,
    draw_table_update_material_handle: rw_draw_table_update_material_handle,
    draw_table_set_slot: rw_draw_table_set_slot,
    draw_table_cull_and_emit_shadow_split: rw_draw_table_cull_and_emit_shadow_split,
    draw_table_collect_and_emit_visible: rw_draw_table_collect_and_emit_visible,
    draw_table_sort_and_emit_mixed: rw_draw_table_sort_and_emit_mixed,
    terrain_trees_upsert: terrain_trees::rw_terrain_trees_upsert,
    terrain_trees_destroy: terrain_trees::rw_terrain_trees_destroy,
    terrain_trees_cull: terrain_trees::rw_terrain_trees_cull,
    assign_object_lights: light_indexing::rw_assign_object_lights,
    assign_object_probes: light_indexing::rw_assign_object_probes,
    draw_table_has_direct_sink: rw_draw_table_has_direct_sink,
    draw_table_submit_segment: rw_draw_table_submit_segment,
    draw_table_set_string_ids: rw_draw_table_set_string_ids,
    draw_table_set_per_object_lights: rw_draw_table_set_per_object_lights,
    draw_table_set_builtin_lights: rw_draw_table_set_builtin_lights,
    draw_table_sort_keys: rw_draw_table_sort_keys,
    sorting_groups_sync: rw_sorting_groups_sync,
    renderer_set_sorting: rw_renderer_set_sorting,
    renderer_set_scene_culling_mask: rw_renderer_set_scene_culling_mask,
    draw_table_set_wind_profiles: rw_draw_table_set_wind_profiles,
};

static API: WorldApi = WorldApi {
    version: WORLD_API_VERSION,
    create_root,
    destroy_hierarchy,
    reserve,
    append_node,
    tombstone_subtree,
    compact_and_reserve,
    reset_for_rebuild,
    mark_subtree_dirty,
    ensure_world,
    propagate_hierarchy,
    propagate_all,
    world_to_local_matrix,
    transform_point,
    inverse_transform_point,
    inverse_hierarchy_rotation,
    reset_all,
    particle_api,
    render_world_api,
    skinning_api,
};

/// Returns the static `WorldApi` table for `unbound-runtime`.
pub fn api() -> &'static WorldApi {
    &API
}

fn panic_payload_message(payload: &(dyn std::any::Any + Send)) -> &str {
    if let Some(s) = payload.downcast_ref::<&str>() {
        s
    } else if let Some(s) = payload.downcast_ref::<String>() {
        s.as_str()
    } else {
        "non-string panic payload"
    }
}

#[cold]
#[inline(never)]
pub(crate) fn log_ffi_panic(name: &'static str, payload: &(dyn std::any::Any + Send)) {
    let message = panic_payload_message(payload);
    let _ = std::io::Write::write_fmt(
        &mut std::io::stderr(),
        format_args!("unbound-world: FFI panic caught in `{name}`: {message}\n"),
    );
}

macro_rules! ffi_guard {
    ($name:expr, $fallback:expr, $body:block) => {
        match std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| $body)) {
            Ok(value) => value,
            Err(payload) => {
                $crate::ffi::log_ffi_panic($name, payload.as_ref());
                $fallback
            }
        }
    };
}
pub(crate) use ffi_guard;

/// Returns the static `WorldApi` table when loaded as a shared library (e.g. managed tests).
#[unsafe(no_mangle)]
pub extern "C" fn unbound_world_api() -> *const WorldApi {
    ffi_guard!("unbound_world_api", std::ptr::null(), { &API })
}

extern "C" fn create_root(
    is_rect: i32,
    instance_id: i32,
    capacity: u32,
) -> *mut TransformHierarchyHeader {
    ffi_guard!("create_root", std::ptr::null_mut(), {
        world::create_root(is_rect != 0, instance_id, capacity)
    })
}

extern "C" fn destroy_hierarchy(header: *mut TransformHierarchyHeader) {
    ffi_guard!("destroy_hierarchy", (), {
        // SAFETY: caller ensures `header` came from `create_root` and is no longer referenced.
        unsafe { world::destroy_hierarchy(header) };
    })
}

extern "C" fn reserve(header: *mut TransformHierarchyHeader, new_capacity: u32) {
    ffi_guard!("reserve", (), {
        if header.is_null() {
            return;
        }
        // SAFETY: caller holds exclusive access to `header`.
        unsafe { hierarchy::reserve(&mut *header, new_capacity) };
    })
}

extern "C" fn append_node(
    header: *mut TransformHierarchyHeader,
    parent_slot: i32,
    local_pos: *const f32,
    local_rot: *const f32,
    local_scale: *const f32,
    version: i32,
    pose_version: i32,
    node_flags: u32,
    instance_id: i32,
) -> i32 {
    ffi_guard!("append_node", -1, {
        if header.is_null() || local_pos.is_null() || local_rot.is_null() || local_scale.is_null() {
            return -1;
        }
        // SAFETY: caller passes valid non-null pointers to 3, 4, 3 floats respectively.
        unsafe {
            let pos = [*local_pos, *local_pos.add(1), *local_pos.add(2)];
            let rot = [
                *local_rot,
                *local_rot.add(1),
                *local_rot.add(2),
                *local_rot.add(3),
            ];
            let scale = [*local_scale, *local_scale.add(1), *local_scale.add(2)];
            hierarchy::append_node(
                &mut *header,
                parent_slot,
                pos,
                rot,
                scale,
                version,
                pose_version,
                node_flags,
                instance_id,
            )
        }
    })
}

extern "C" fn tombstone_subtree(header: *mut TransformHierarchyHeader, slot: u32) -> u32 {
    ffi_guard!("tombstone_subtree", 0, {
        if header.is_null() {
            return 0;
        }
        // SAFETY: caller holds exclusive access to `header`.
        unsafe { hierarchy::tombstone_subtree(&mut *header, slot) }
    })
}

extern "C" fn compact_and_reserve(
    header: *mut TransformHierarchyHeader,
    new_capacity: u32,
    out_slot_map: *mut i32,
) {
    ffi_guard!("compact_and_reserve", (), {
        if header.is_null() {
            return;
        }
        // SAFETY: caller holds exclusive access to `header` and sized `out_slot_map`.
        unsafe {
            if ((*header).flags & crate::hierarchy::HIERARCHY_FLAG_HAS_RENDER_LINK) != 0 {
                render_world::scrub_draw_tables_for_transform_header(header);
            }
            hierarchy::compact_and_reserve(&mut *header, new_capacity, out_slot_map);
        }
    })
}

extern "C" fn reset_for_rebuild(header: *mut TransformHierarchyHeader, capacity: u32) {
    ffi_guard!("reset_for_rebuild", (), {
        if header.is_null() {
            return;
        }
        // SAFETY: caller holds exclusive access to `header`.
        unsafe {
            if ((*header).flags & crate::hierarchy::HIERARCHY_FLAG_HAS_RENDER_LINK) != 0 {
                render_world::scrub_draw_tables_for_transform_header(header);
            }
            hierarchy::reset_for_rebuild(&mut *header, capacity);
        }
    })
}

extern "C" fn mark_subtree_dirty(
    header: *mut TransformHierarchyHeader,
    slot: u32,
    pose_changed: i32,
) {
    ffi_guard!("mark_subtree_dirty", (), {
        if header.is_null() {
            return;
        }
        // SAFETY: caller has exclusive write access to `header`.
        unsafe { hierarchy::mark_subtree_dirty(&mut *header, slot, pose_changed != 0) };
    })
}

extern "C" fn ensure_world(header: *mut TransformHierarchyHeader, slot: u32, measured: i32) {
    ffi_guard!("ensure_world", (), {
        if header.is_null() {
            return;
        }
        // SAFETY: caller has exclusive write access to `header`.
        unsafe { hierarchy::ensure_world(&mut *header, slot, measured != 0) };
    })
}

extern "C" fn propagate_hierarchy(header: *mut TransformHierarchyHeader, measured: i32) {
    ffi_guard!("propagate_hierarchy", (), {
        if header.is_null() {
            return;
        }
        // SAFETY: `header` is live and structurally immutable; concurrent callers serialize via
        // `HIERARCHY_FLAG_PROPAGATING` with acquire/release ordering.
        unsafe { hierarchy::propagate_hierarchy_concurrent(header, measured != 0) };
    })
}

extern "C" fn propagate_all(measured: i32, include_rect: i32) -> u32 {
    ffi_guard!("propagate_all", 0, {
        world::propagate_all(measured != 0, include_rect != 0)
    })
}

extern "C" fn world_to_local_matrix(
    header: *const TransformHierarchyHeader,
    slot: u32,
    out_mat: *mut f32,
) {
    ffi_guard!("world_to_local_matrix", (), {
        if header.is_null() || out_mat.is_null() {
            return;
        }
        // SAFETY: `header` is valid and `out_mat` points to 16 writable floats.
        unsafe {
            let mat = hierarchy::world_to_local_matrix(&*header, slot);
            std::ptr::copy_nonoverlapping(mat.as_ptr(), out_mat, 16);
        }
    })
}

extern "C" fn transform_point(
    header: *const TransformHierarchyHeader,
    slot: u32,
    in_point: *const f32,
    out_point: *mut f32,
) {
    ffi_guard!("transform_point", (), {
        if header.is_null() || in_point.is_null() || out_point.is_null() {
            return;
        }
        // SAFETY: `in_point` and `out_point` point to 3 floats.
        unsafe {
            let p = [*in_point, *in_point.add(1), *in_point.add(2)];
            let r = hierarchy::transform_point(&*header, slot, p);
            *out_point = r[0];
            *out_point.add(1) = r[1];
            *out_point.add(2) = r[2];
        }
    })
}

extern "C" fn inverse_transform_point(
    header: *const TransformHierarchyHeader,
    slot: u32,
    in_point: *const f32,
    out_point: *mut f32,
) {
    ffi_guard!("inverse_transform_point", (), {
        if header.is_null() || in_point.is_null() || out_point.is_null() {
            return;
        }
        // SAFETY: `in_point` and `out_point` point to 3 floats.
        unsafe {
            let p = [*in_point, *in_point.add(1), *in_point.add(2)];
            let r = hierarchy::inverse_transform_point(&*header, slot, p);
            *out_point = r[0];
            *out_point.add(1) = r[1];
            *out_point.add(2) = r[2];
        }
    })
}

extern "C" fn inverse_hierarchy_rotation(
    header: *const TransformHierarchyHeader,
    slot: u32,
    in_quat: *const f32,
    out_quat: *mut f32,
) {
    ffi_guard!("inverse_hierarchy_rotation", (), {
        if header.is_null() || in_quat.is_null() || out_quat.is_null() {
            return;
        }
        // SAFETY: `in_quat` and `out_quat` point to 4 floats.
        unsafe {
            let q = [*in_quat, *in_quat.add(1), *in_quat.add(2), *in_quat.add(3)];
            let r = hierarchy::inverse_hierarchy_rotation(&*header, slot, q);
            *out_quat = r[0];
            *out_quat.add(1) = r[1];
            *out_quat.add(2) = r[2];
            *out_quat.add(3) = r[3];
        }
    })
}

extern "C" fn reset_all() {
    ffi_guard!("reset_all", (), {
        // SAFETY: caller ensures no active references remain.
        unsafe { world::reset_all() };
    })
}

extern "C" fn particle_api() -> *const ParticleApi {
    ffi_guard!("particle_api", std::ptr::null(), { particles::api() })
}

extern "C" fn render_world_api() -> *const RenderWorldApi {
    ffi_guard!("render_world_api", std::ptr::null(), { &RENDER_API })
}

extern "C" fn skinning_api() -> *const SkinningApi {
    ffi_guard!("skinning_api", std::ptr::null(), { skinning::api() })
}

extern "C" fn rw_transform_epoch_ptr() -> *mut u64 {
    ffi_guard!("rw_transform_epoch_ptr", std::ptr::null_mut(), {
        render_world::transform_epoch_ptr()
    })
}

#[inline]
unsafe fn read_vec3(ptr: *const f32) -> [f32; 3] {
    if ptr.is_null() {
        [0.0, 0.0, 0.0]
    } else {
        unsafe { [*ptr, *ptr.add(1), *ptr.add(2)] }
    }
}

#[inline]
unsafe fn write_vec3(ptr: *mut f32, v: [f32; 3]) {
    if !ptr.is_null() {
        unsafe {
            *ptr = v[0];
            *ptr.add(1) = v[1];
            *ptr.add(2) = v[2];
        }
    }
}

#[inline]
unsafe fn slice_mut_or_empty<'a, T>(ptr: *mut T, len: u32) -> &'a mut [T] {
    if ptr.is_null() || len == 0 {
        &mut []
    } else {
        unsafe { std::slice::from_raw_parts_mut(ptr, len as usize) }
    }
}

extern "C" fn rw_renderer_add(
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
    local_center: *const f32,
    local_extents: *const f32,
    world_center: *const f32,
    world_extents: *const f32,
) -> u32 {
    ffi_guard!("rw_renderer_add", u32::MAX, {
        let (lc, le, wc, we) = unsafe {
            (
                read_vec3(local_center),
                read_vec3(local_extents),
                read_vec3(world_center),
                read_vec3(world_extents),
            )
        };
        render_world::with_render_world(|rw| {
            let slot = rw.renderers.add(
                flags,
                layer,
                shadow_mode,
                rendering_layer_mask,
                sorting_layer_value,
                lod_group_slot,
                lod_level_mask,
                rendered_frame,
                transform_header,
                transform_slot,
                lc,
                le,
                wc,
                we,
            );
            rw.invalidate_draw_slot_all(slot as usize);
            slot
        })
    })
}

extern "C" fn rw_renderer_remove(slot: u32) {
    ffi_guard!("rw_renderer_remove", (), {
        render_world::with_render_world(|rw| {
            rw.renderers.remove(slot);
            rw.invalidate_draw_slot_all(slot as usize);
        });
    })
}

extern "C" fn rw_renderer_compact() -> u32 {
    ffi_guard!("rw_renderer_compact", 0, {
        render_world::with_render_world(|rw| {
            rw.clear_all_draw_tables();
            rw.renderers.compact()
        })
    })
}

extern "C" fn rw_renderer_set_transform(
    slot: u32,
    header: *mut TransformHierarchyHeader,
    transform_slot: u32,
) {
    ffi_guard!("rw_renderer_set_transform", (), {
        render_world::with_render_world(|rw| {
            rw.renderers.set_transform(slot, header, transform_slot);
            rw.invalidate_draw_slot_all(slot as usize);
        });
    })
}

extern "C" fn rw_renderer_mark_bounds_dirty(slot: u32) {
    ffi_guard!("rw_renderer_mark_bounds_dirty", (), {
        render_world::with_render_world(|rw| rw.renderers.mark_bounds_dirty(slot));
    })
}

extern "C" fn rw_renderer_set_local_bounds(slot: u32, center: *const f32, extents: *const f32) {
    ffi_guard!("rw_renderer_set_local_bounds", (), {
        let (c, e) = unsafe { (read_vec3(center), read_vec3(extents)) };
        render_world::with_render_world(|rw| rw.renderers.set_local_bounds(slot, c, e));
    })
}

extern "C" fn rw_renderer_set_world_bounds(slot: u32, center: *const f32, extents: *const f32) {
    ffi_guard!("rw_renderer_set_world_bounds", (), {
        let (c, e) = unsafe { (read_vec3(center), read_vec3(extents)) };
        render_world::with_render_world(|rw| rw.renderers.set_world_bounds(slot, c, e));
    })
}

extern "C" fn rw_renderer_set_meta(
    slot: u32,
    flags: u32,
    layer: u8,
    shadow_mode: u8,
    rendering_layer_mask: u32,
    sorting_layer_value: i16,
    lod_group_slot: i32,
    lod_level_mask: u32,
) {
    ffi_guard!("rw_renderer_set_meta", (), {
        render_world::with_render_world(|rw| {
            rw.renderers.set_meta(
                slot,
                flags,
                layer,
                shadow_mode,
                rendering_layer_mask,
                sorting_layer_value,
                lod_group_slot,
                lod_level_mask,
            );
            rw.invalidate_draw_slot_all(slot as usize);
        });
    })
}

extern "C" fn rw_renderer_set_scene_culling_mask(slot: u32, scene_culling_mask: u64) {
    ffi_guard!("rw_renderer_set_scene_culling_mask", (), {
        render_world::with_render_world(|rw| {
            rw.renderers
                .set_scene_culling_mask(slot, scene_culling_mask);
        });
    })
}

extern "C" fn rw_renderer_set_visibility(slot: u32, visible: i32, rendered_frame: i32) {
    ffi_guard!("rw_renderer_set_visibility", (), {
        render_world::with_render_world(|rw| {
            rw.renderers
                .set_visibility_state(slot, visible != 0, rendered_frame)
        });
    })
}

extern "C" fn rw_renderer_get_world_bounds(
    slot: u32,
    transform_measured: i32,
    bounds_measured: i32,
    out_center: *mut f32,
    out_extents: *mut f32,
) -> i32 {
    ffi_guard!("rw_renderer_get_world_bounds", 0, {
        let Some((c, e)) = render_world::with_render_world(|rw| {
            rw.renderers
                .get_world_bounds(slot, transform_measured != 0, bounds_measured != 0)
        }) else {
            return 0;
        };
        unsafe {
            write_vec3(out_center, c);
            write_vec3(out_extents, e);
        }
        1
    })
}

extern "C" fn rw_lod_group_create(
    enabled_and_active: i32,
    forced_level: i32,
    local_ref_point: *const f32,
    local_size: f32,
    heights: *const f32,
    height_count: u32,
    header: *mut TransformHierarchyHeader,
    transform_slot: u32,
) -> u32 {
    ffi_guard!("rw_lod_group_create", u32::MAX, {
        let ref_pt = unsafe { read_vec3(local_ref_point) };
        let h_slice = if heights.is_null() || height_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(heights, height_count as usize) }
        };
        render_world::with_render_world(|rw| {
            rw.lod_groups.create(
                enabled_and_active != 0,
                forced_level,
                ref_pt,
                local_size,
                h_slice,
                header,
                transform_slot,
            )
        })
    })
}

extern "C" fn rw_lod_group_destroy(slot: u32) {
    ffi_guard!("rw_lod_group_destroy", (), {
        render_world::with_render_world(|rw| rw.lod_groups.destroy(slot));
    })
}

extern "C" fn rw_lod_group_update(
    slot: u32,
    enabled_and_active: i32,
    forced_level: i32,
    local_ref_point: *const f32,
    local_size: f32,
    heights: *const f32,
    height_count: u32,
    header: *mut TransformHierarchyHeader,
    transform_slot: u32,
) {
    ffi_guard!("rw_lod_group_update", (), {
        let ref_pt = unsafe { read_vec3(local_ref_point) };
        let h_slice = if heights.is_null() || height_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(heights, height_count as usize) }
        };
        render_world::with_render_world(|rw| {
            rw.lod_groups.update(
                slot,
                enabled_and_active != 0,
                forced_level,
                ref_pt,
                local_size,
                h_slice,
                header,
                transform_slot,
            )
        });
    })
}

extern "C" fn rw_cull_camera_srp(
    params: *const SrpCullParams,
    out_visible: *mut u32,
    visible_cap: u32,
    out_newly_visible: *mut u32,
    newly_visible_cap: u32,
    out_gpu_driven_newly_visible: *mut u32,
    gpu_driven_cap: u32,
    out_probe_anchors: *mut u32,
    probe_anchor_cap: u32,
    out_counts: *mut CullCounts,
) {
    ffi_guard!(
        "rw_cull_camera_srp",
        {
            if !out_counts.is_null() {
                unsafe { *out_counts = CullCounts::default() };
            }
        },
        {
            if params.is_null() {
                if !out_counts.is_null() {
                    unsafe { *out_counts = CullCounts::default() };
                }
                return;
            }
            let counts = render_world::with_render_world(|rw| unsafe {
                culling::cull_camera_srp(
                    rw,
                    &*params,
                    slice_mut_or_empty(out_visible, visible_cap),
                    slice_mut_or_empty(out_newly_visible, newly_visible_cap),
                    slice_mut_or_empty(out_gpu_driven_newly_visible, gpu_driven_cap),
                    slice_mut_or_empty(out_probe_anchors, probe_anchor_cap),
                )
            });
            if !out_counts.is_null() {
                unsafe { *out_counts = counts };
            }
        }
    )
}

extern "C" fn rw_cull_camera_builtin(
    params: *const BuiltinCullParams,
    out_visible: *mut u32,
    visible_cap: u32,
    out_newly_visible: *mut u32,
    newly_visible_cap: u32,
    out_counts: *mut CullCounts,
) {
    ffi_guard!(
        "rw_cull_camera_builtin",
        {
            if !out_counts.is_null() {
                unsafe { *out_counts = CullCounts::default() };
            }
        },
        {
            if params.is_null() {
                if !out_counts.is_null() {
                    unsafe { *out_counts = CullCounts::default() };
                }
                return;
            }
            let counts = render_world::with_render_world(|rw| unsafe {
                culling::cull_camera_builtin(
                    rw,
                    &*params,
                    slice_mut_or_empty(out_visible, visible_cap),
                    slice_mut_or_empty(out_newly_visible, newly_visible_cap),
                )
            });
            if !out_counts.is_null() {
                unsafe { *out_counts = counts };
            }
        }
    )
}

extern "C" fn rw_cull_shadow_split(
    params: *const ShadowSplitCullParams,
    out_visible: *mut u32,
    visible_cap: u32,
    out_newly_visible: *mut u32,
    newly_visible_cap: u32,
    out_counts: *mut CullCounts,
) {
    ffi_guard!(
        "rw_cull_shadow_split",
        {
            if !out_counts.is_null() {
                unsafe { *out_counts = CullCounts::default() };
            }
        },
        {
            if params.is_null() {
                if !out_counts.is_null() {
                    unsafe { *out_counts = CullCounts::default() };
                }
                return;
            }
            let counts = render_world::with_render_world(|rw| unsafe {
                culling::cull_shadow_split(
                    rw,
                    &*params,
                    slice_mut_or_empty(out_visible, visible_cap),
                    slice_mut_or_empty(out_newly_visible, newly_visible_cap),
                )
            });
            if !out_counts.is_null() {
                unsafe { *out_counts = counts };
            }
        }
    )
}

extern "C" fn rw_compute_shadow_caster_bounds(
    params: *const ShadowCasterBoundsParams,
    out_center: *mut f32,
    out_extents: *mut f32,
) -> i32 {
    ffi_guard!("rw_compute_shadow_caster_bounds", 0, {
        if params.is_null() {
            return 0;
        }
        let Some((c, e)) = render_world::with_render_world(|rw| unsafe {
            culling::compute_shadow_caster_bounds(rw, &*params)
        }) else {
            return 0;
        };
        unsafe {
            write_vec3(out_center, c);
            write_vec3(out_extents, e);
        }
        1
    })
}

extern "C" fn rw_cull_builtin_shadow_casters(
    params: *const BuiltinShadowCullParams,
    out_visible: *mut u32,
    visible_cap: u32,
    out_newly_visible: *mut u32,
    newly_visible_cap: u32,
    out_counts: *mut CullCounts,
) {
    ffi_guard!(
        "rw_cull_builtin_shadow_casters",
        {
            if !out_counts.is_null() {
                unsafe { *out_counts = CullCounts::default() };
            }
        },
        {
            if params.is_null() {
                if !out_counts.is_null() {
                    unsafe { *out_counts = CullCounts::default() };
                }
                return;
            }
            let counts = render_world::with_render_world(|rw| unsafe {
                culling::cull_builtin_shadow_casters(
                    rw,
                    &*params,
                    slice_mut_or_empty(out_visible, visible_cap),
                    slice_mut_or_empty(out_newly_visible, newly_visible_cap),
                )
            });
            if !out_counts.is_null() {
                unsafe { *out_counts = counts };
            }
        }
    )
}

extern "C" fn rw_collect_invisible(last_frame: i32, out_slots: *mut u32, cap: u32) -> u32 {
    ffi_guard!("rw_collect_invisible", 0, {
        render_world::with_render_world(|rw| unsafe {
            rw.renderers
                .collect_invisible(last_frame, slice_mut_or_empty(out_slots, cap))
        })
    })
}

extern "C" fn rw_evaluate_culling_group(
    spheres: *const NativeBoundingSphere,
    count: u32,
    states: *mut u8,
    sent_states: *mut u8,
    planes: *const NativePlane,
    distances: *const f32,
    dist_count: u32,
    reference_point: *const f32,
    has_target_camera: i32,
    out_events: *mut NativeCullingGroupEvent,
    event_cap: u32,
) -> u32 {
    ffi_guard!("rw_evaluate_culling_group", 0, {
        if spheres.is_null()
            || states.is_null()
            || sent_states.is_null()
            || planes.is_null()
            || count == 0
        {
            return 0;
        }
        unsafe {
            let s_slice = std::slice::from_raw_parts(spheres, count as usize);
            let st_slice = std::slice::from_raw_parts_mut(states, count as usize);
            let sent_slice = std::slice::from_raw_parts_mut(sent_states, count as usize);
            let p_arr = &*(planes as *const [NativePlane; 6]);
            let d_slice = if distances.is_null() || dist_count == 0 {
                &[]
            } else {
                std::slice::from_raw_parts(distances, dist_count as usize)
            };
            let ref_pt = read_vec3(reference_point);
            let ev_slice = slice_mut_or_empty(out_events, event_cap);
            culling::evaluate_culling_group(
                s_slice,
                st_slice,
                sent_slice,
                p_arr,
                d_slice,
                ref_pt,
                has_target_camera != 0,
                ev_slice,
            )
        }
    })
}

extern "C" fn rw_gather_transform_dispatch(
    headers: *const *mut TransformHierarchyHeader,
    slots: *const u32,
    count: u32,
    tracking_type: i32,
    transform_measured: i32,
    out_matrices: *mut f32,
    out_positions: *mut f32,
    out_rotations: *mut f32,
    out_scales: *mut f32,
    out_parent_ids: *mut i32,
) {
    ffi_guard!("rw_gather_transform_dispatch", (), {
        unsafe {
            culling::gather_transform_dispatch(
                headers,
                slots,
                count,
                tracking_type,
                transform_measured != 0,
                out_matrices as *mut [f32; 16],
                out_positions as *mut [f32; 3],
                out_rotations as *mut [f32; 4],
                out_scales as *mut [f32; 3],
                out_parent_ids,
            );
        }
    })
}

extern "C" fn rw_transform_bounds_to_world(
    local_center: *const f32,
    local_extents: *const f32,
    matrix16: *const f32,
    bounds_measured: i32,
    out_center: *mut f32,
    out_extents: *mut f32,
) {
    ffi_guard!("rw_transform_bounds_to_world", (), {
        if matrix16.is_null() {
            return;
        }
        unsafe {
            let lc = read_vec3(local_center);
            let le = read_vec3(local_extents);
            let mat = &*(matrix16 as *const [f32; 16]);
            let (wc, we) = math::transform_bounds_to_world(lc, le, mat, bounds_measured != 0);
            write_vec3(out_center, wc);
            write_vec3(out_extents, we);
        }
    })
}

extern "C" fn rw_reset_all() {
    ffi_guard!("rw_reset_all", (), {
        render_world::with_render_world(|rw| {
            rw.renderers.clear();
            rw.lod_groups.clear();
            rw.sorting_groups.clear();
            rw.per_object_lights.clear();
            rw.builtin_lights.clear();
            rw.wind_profiles.clear();
            rw.clear_all_draw_tables();
        });
        terrain_trees::reset_all();
        light_indexing::reset_all();
    })
}

extern "C" fn rw_draw_table_reset(table_id: u32, stamp: u32) {
    ffi_guard!("rw_draw_table_reset", (), {
        render_world::with_render_world(|rw| rw.draw_table_mut(table_id).reset(stamp));
    })
}

extern "C" fn rw_draw_table_update_material_handle(
    table_id: u32,
    material_slot: u32,
    new_handle: u64,
) {
    ffi_guard!("rw_draw_table_update_material_handle", (), {
        render_world::with_render_world(|rw| {
            rw.draw_table_mut(table_id)
                .update_material_handle(material_slot, new_handle);
        });
    })
}

#[allow(clippy::too_many_arguments)]
extern "C" fn rw_draw_table_set_slot(
    table_id: u32,
    slot: u32,
    stamp: u32,
    kind: u8,
    model_header: *mut TransformHierarchyHeader,
    model_slot: u32,
    model_version: i32,
    entries: *const NativeDrawEntry,
    entry_count: u32,
    lighting: *const NativeSlotLighting,
    append_keys: i32,
    range_low: i32,
    range_high: i32,
    use_queue: i32,
    dist_bucket_key: u32,
    exact_distance: f32,
    sequence: *mut i64,
) {
    ffi_guard!("rw_draw_table_set_slot", (), {
        let slice = if entries.is_null() || entry_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(entries, entry_count as usize) }
        };
        let lighting_opt = if lighting.is_null() {
            None
        } else {
            Some(unsafe { &*lighting })
        };
        let mut seq = if sequence.is_null() {
            0
        } else {
            unsafe { *sequence }
        };
        render_world::with_render_world(|rw| {
            let gslot = rw
                .renderers
                .sorting_group_slots
                .get(slot as usize)
                .copied()
                .unwrap_or(-1);
            let (gl_start, gl_count) = if gslot >= 0 {
                rw.sorting_groups.level_range(gslot)
            } else {
                (0, 0)
            };
            rw.draw_table_mut(table_id).set_slot(
                slot,
                stamp,
                kind,
                model_header,
                model_slot,
                model_version,
                slice,
                lighting_opt,
                append_keys != 0,
                range_low,
                range_high,
                use_queue != 0,
                dist_bucket_key,
                exact_distance,
                gl_start,
                gl_count,
                &mut seq,
            );
        });
        if !sequence.is_null() {
            unsafe {
                *sequence = seq;
            }
        }
    })
}

extern "C" fn rw_draw_table_cull_and_emit_shadow_split(
    table_id: u32,
    cull_params: *const ShadowSplitCullParams,
    emit_params: *const NativeShadowEmitParams,
    out_result: *mut NativeShadowEmitResult,
) {
    ffi_guard!(
        "rw_draw_table_cull_and_emit_shadow_split",
        {
            if !out_result.is_null() {
                unsafe { *out_result = NativeShadowEmitResult::default() };
            }
        },
        {
            if cull_params.is_null() || emit_params.is_null() || out_result.is_null() {
                return;
            }
            let res = render_world::with_render_world(|rw| unsafe {
                draw_table::cull_and_emit_shadow_split(rw, table_id, &*cull_params, &*emit_params)
            });
            unsafe {
                *out_result = res;
            }
        }
    )
}

extern "C" fn rw_draw_table_collect_and_emit_visible(
    table_id: u32,
    visible_slots: *const u32,
    visible_count: u32,
    emit_params: *const NativeVisibleEmitParams,
    out_result: *mut NativeShadowEmitResult,
) {
    ffi_guard!(
        "rw_draw_table_collect_and_emit_visible",
        {
            if !out_result.is_null() {
                unsafe { *out_result = NativeShadowEmitResult::default() };
            }
        },
        {
            if emit_params.is_null() || out_result.is_null() {
                return;
            }
            let slots = if visible_slots.is_null() || visible_count == 0 {
                &[]
            } else {
                unsafe { std::slice::from_raw_parts(visible_slots, visible_count as usize) }
            };
            let res = render_world::with_render_world(|rw| unsafe {
                draw_table::collect_and_emit_visible(rw, table_id, slots, &*emit_params)
            });
            unsafe {
                *out_result = res;
            }
        }
    )
}

extern "C" fn rw_draw_table_sort_and_emit_mixed(
    table_id: u32,
    emit_params: *const NativeShadowEmitParams,
    fallback_keys: *const NativeSortKey,
    fallback_key_count: u32,
    fallback_group_levels: *const NativeSortLevel,
    fallback_group_level_count: u32,
    out_result: *mut NativeShadowEmitResult,
) {
    ffi_guard!(
        "rw_draw_table_sort_and_emit_mixed",
        {
            if !out_result.is_null() {
                unsafe { *out_result = NativeShadowEmitResult::default() };
            }
        },
        {
            if emit_params.is_null() || out_result.is_null() {
                return;
            }
            let fb = if fallback_keys.is_null() || fallback_key_count == 0 {
                &[]
            } else {
                unsafe { std::slice::from_raw_parts(fallback_keys, fallback_key_count as usize) }
            };
            let fb_levels = if fallback_group_levels.is_null() || fallback_group_level_count == 0 {
                &[]
            } else {
                unsafe {
                    std::slice::from_raw_parts(
                        fallback_group_levels,
                        fallback_group_level_count as usize,
                    )
                }
            };
            let res = render_world::with_render_world(|rw| unsafe {
                draw_table::sort_and_emit_mixed(rw, table_id, &*emit_params, fb, fb_levels)
            });
            unsafe {
                *out_result = res;
            }
        }
    )
}

extern "C" fn rw_draw_table_has_direct_sink() -> u32 {
    ffi_guard!("rw_draw_table_has_direct_sink", 0, {
        u32::from(draw_table::has_direct_stream_sink())
    })
}

extern "C" fn rw_draw_table_submit_segment(table_id: u32, seg_idx: u32) -> u32 {
    ffi_guard!("rw_draw_table_submit_segment", 0, {
        render_world::with_render_world(|rw| {
            let idx = (table_id as usize).min(draw_table::MAX_DRAW_TABLES - 1);
            let Some(dt) = rw.draw_tables.get(idx) else {
                return 0;
            };
            u32::from(dt.submit_segment(seg_idx as usize))
        })
    })
}

extern "C" fn rw_draw_table_set_string_ids(ids: *const NativeDrawStringIds) {
    ffi_guard!("rw_draw_table_set_string_ids", (), {
        if ids.is_null() {
            return;
        }
        let val = unsafe { *ids };
        render_world::with_render_world(|rw| {
            rw.draw_string_ids = val;
        });
    })
}

#[allow(clippy::too_many_arguments)]
extern "C" fn rw_draw_table_set_per_object_lights(
    enabled: i32,
    lightmaps_enabled: i32,
    has_subtractive_light: i32,
    main_light_culling_mask: i32,
    main_light_in_lightmap: i32,
    lights: *const NativePreparedLight,
    light_count: u32,
    culling_indices: *const i32,
    culling_index_count: u32,
    culling_in_lightmap: *const u8,
    slot_ranges: *const NativeObjectIndexRange,
    slot_range_count: u32,
) {
    ffi_guard!("rw_draw_table_set_per_object_lights", (), {
        let lights_slice = if lights.is_null() || light_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(lights, light_count as usize) }
        };
        let idx_slice = if culling_indices.is_null() || culling_index_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(culling_indices, culling_index_count as usize) }
        };
        let in_lm_slice = if culling_in_lightmap.is_null() || culling_index_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(culling_in_lightmap, culling_index_count as usize) }
        };
        let ranges_slice = if slot_ranges.is_null() || slot_range_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(slot_ranges, slot_range_count as usize) }
        };
        render_world::with_render_world(|rw| {
            rw.per_object_lights.set(
                enabled != 0,
                lightmaps_enabled != 0,
                has_subtractive_light != 0,
                main_light_culling_mask,
                main_light_in_lightmap != 0,
                lights_slice,
                idx_slice,
                in_lm_slice,
                ranges_slice,
            );
        });
    })
}

extern "C" fn rw_draw_table_set_builtin_lights(
    pixel_light_count: i32,
    screen_shadows: i32,
    ambient_sh: *const f32,
    lights: *const NativeBuiltinLight,
    light_count: u32,
) {
    ffi_guard!("rw_draw_table_set_builtin_lights", (), {
        let mut sh = [[0.0f32; 4]; 7];
        if !ambient_sh.is_null() {
            unsafe {
                for row in 0..7 {
                    for col in 0..4 {
                        sh[row][col] = *ambient_sh.add(row * 4 + col);
                    }
                }
            }
        }
        let lights_slice = if lights.is_null() || light_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(lights, light_count as usize) }
        };
        render_world::with_render_world(|rw| {
            rw.builtin_lights
                .set(pixel_light_count, screen_shadows != 0, sh, lights_slice);
        });
    })
}

extern "C" fn rw_draw_table_sort_keys(
    keys: *mut NativeSortKey,
    key_count: u32,
    group_levels: *const NativeSortLevel,
    group_level_count: u32,
    criteria: u32,
) {
    ffi_guard!("rw_draw_table_sort_keys", (), {
        if keys.is_null() || key_count <= 1 {
            return;
        }
        let key_slice = unsafe { std::slice::from_raw_parts_mut(keys, key_count as usize) };
        let levels = if group_levels.is_null() || group_level_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(group_levels, group_level_count as usize) }
        };
        draw_table::sort_keys_in_place(key_slice, levels, criteria);
    })
}

extern "C" fn rw_sorting_groups_sync(
    groups: *const NativeSortingGroupDesc,
    group_count: u32,
    renderer_group_slots: *const i32,
    renderer_count: u32,
) {
    ffi_guard!("rw_sorting_groups_sync", (), {
        let g_slice = if groups.is_null() || group_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(groups, group_count as usize) }
        };
        let r_slice = if renderer_group_slots.is_null() || renderer_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(renderer_group_slots, renderer_count as usize) }
        };
        render_world::with_render_world(|rw| {
            rw.sorting_groups.sync(g_slice);
            rw.renderers.set_sorting_group_slots(r_slice);
        });
    })
}

extern "C" fn rw_renderer_set_sorting(
    slot: u32,
    sorting_order: i32,
    renderer_priority: i32,
    sorting_group_slot: i32,
) {
    ffi_guard!("rw_renderer_set_sorting", (), {
        render_world::with_render_world(|rw| {
            rw.renderers
                .set_sorting(slot, sorting_order, renderer_priority, sorting_group_slot);
            rw.invalidate_draw_slot_all(slot as usize);
        });
    })
}

extern "C" fn rw_draw_table_set_wind_profiles(
    ranges: *const NativeWindProfileRange,
    range_count: u32,
    props: *const NativeWindProp,
    prop_count: u32,
) {
    ffi_guard!("rw_draw_table_set_wind_profiles", (), {
        let range_slice = if ranges.is_null() || range_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(ranges, range_count as usize) }
        };
        let prop_slice = if props.is_null() || prop_count == 0 {
            &[]
        } else {
            unsafe { std::slice::from_raw_parts(props, prop_count as usize) }
        };
        render_world::with_render_world(|rw| {
            rw.wind_profiles.set(range_slice, prop_slice);
        });
    })
}

#[cfg(test)]
mod tests {
    #[test]
    fn ffi_guard_catches_panics_and_returns_sentinel() {
        extern "C" fn panicking_slot() -> u32 {
            ffi_guard!("test_panicking_slot", u32::MAX, {
                panic!("simulated world ffi panic");
            })
        }
        extern "C" fn panicking_void() {
            ffi_guard!("test_panicking_void", (), {
                panic!("{}", String::from("simulated void panic"));
            })
        }
        extern "C" fn ok_slot() -> u32 {
            ffi_guard!("test_ok_slot", u32::MAX, { 7 })
        }

        assert_eq!(panicking_slot(), u32::MAX);
        panicking_void();
        assert_eq!(ok_slot(), 7);
    }
}
