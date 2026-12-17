use crate::hierarchy::{
    self, HIERARCHY_FLAG_DIRTY, NODE_FLAG_ALIVE, NODE_FLAG_HAS_CHANGED, NODE_FLAG_WORLD_DIRTY,
};
use crate::{math, world};

fn matrix_hex(m: &[f32; 16]) -> String {
    m.iter()
        .map(|v| format!("{:08x}", v.to_bits()))
        .collect::<Vec<_>>()
        .join(" ")
}

fn vec3_hex(v: [f32; 3]) -> String {
    v.iter()
        .map(|x| format!("{:08x}", x.to_bits()))
        .collect::<Vec<_>>()
        .join(" ")
}

fn quat_hex(q: [f32; 4]) -> String {
    q.iter()
        .map(|x| format!("{:08x}", x.to_bits()))
        .collect::<Vec<_>>()
        .join(" ")
}

/// Verifies bit-exact 32-bit float words against the Unity 6000.0.71f1 reference values from
/// `tests/projects/transformmatrix/Reference/unity-6000.0.71f1/values.jsonl`.
#[test]
fn transformmatrix_reference_vectors_are_bit_exact() {
    unsafe {
        let h = hierarchy::create_root(false, 10, 4);
        let root_rot = math::normalize_parenting_rotation([0.31313, -0.2941, 0.36018, 0.72811]);
        *(*h).local_pos = [1.7641, -3.13, 0.58093];
        *(*h).local_rot = root_rot;
        *(*h).local_scale = [1.0, 1.0, 1.0];

        let parent_rot = math::normalize_parenting_rotation([-0.645, 0.0135, 0.27376451, 0.71]);
        let p_slot = hierarchy::append_node(
            &mut *h,
            0,
            [-0.51283, 1.7872, 0.5159],
            parent_rot,
            [1.0, 1.0, 1.0],
            0,
            0,
            0,
            20,
        );
        assert_eq!(p_slot, 1);

        let child_rot = math::normalize_parenting_rotation([0.1736, 0.05623, 0.4987, -0.40198]);
        let c_slot = hierarchy::append_node(
            &mut *h,
            p_slot,
            [0.663, 0.8, -1.259],
            child_rot,
            [1.0, 1.0, 1.0],
            0,
            0,
            0,
            30,
        );
        assert_eq!(c_slot, 2);

        hierarchy::propagate_hierarchy(&mut *h, true);

        assert_eq!(
            matrix_hex(&*(*h).local_to_world.add(0)),
            "3ef9caa2 3ece58b6 3f463910 00000000 bf56d987 3eebc748 3e9405f6 00000000 be75d142 bf4a77e1 3f101a9e 00000000 3fe1ce07 c04851ec 3f14b7d4 3f800000"
        );
        assert_eq!(quat_hex(root_rot), "3eae77cb bea3dd6a 3ec8aed8 3f4ad78f");
        assert_eq!(
            matrix_hex(&*(*h).local_to_world.add(2)),
            "bf0441e1 bf03b0c8 3f2f37fc 00000000 3eba1092 3f17921a 3f3823ac 00000000 bf467770 3f1ececb bdf396de 00000000 3fa138d8 c008dd1c 3f1249cd 3f800000"
        );
        assert_eq!(quat_hex(child_rot), "3e857411 3dace7b9 3f3faf7c bf1a825b");

        // Shear case: negative/non-uniform parent scale + non-uniform child scale.
        *(*h).local_scale.add(1) = [-1.43, 0.877, 1.9999];
        *(*h).local_scale.add(2) = [0.8123, 1.191, 1.37];
        hierarchy::mark_subtree_dirty(&mut *h, 1, true);
        hierarchy::ensure_world(&mut *h, 2, true);
        assert_eq!(
            matrix_hex(&*(*h).local_to_world.add(2)),
            "bf42a087 bdb3a6f5 3f2c729e 00000000 3e0495f0 bfc40dc3 bf37f59c 00000000 c018e225 3e60df88 bf0467dd 00000000 400bf4a0 c06d03e7 bebc1d44 3f800000"
        );

        // Degenerate zero scale on parent X axis.
        *(*h).local_scale.add(0) = [0.2108, -2.613, 1.842];
        *(*h).local_scale.add(1) = [0.0, 1.0, -1.0];
        hierarchy::mark_subtree_dirty(&mut *h, 0, true);
        hierarchy::ensure_world(&mut *h, 2, true);
        assert_eq!(
            matrix_hex(&*(*h).local_to_world.add(2)),
            "bf859c2b beae3c5e 3f72ee24 00000000 3e9fe3b3 bf33abcf 3e3a76b1 00000000 c0008357 4018889b 3d82f0d7 00000000 4102461a c0d966ee bfefe74e 3f800000"
        );

        // Signed zeros on root (positive off-diagonal zeros before scaling in 6000.0 measured mode).
        let neg_zero = f32::from_bits(0x8000_0000);
        *(*h).local_pos.add(0) = [neg_zero, -8.0, 0.0];
        *(*h).local_rot.add(0) = math::normalize_parenting_rotation([0.0, 0.0, neg_zero, 1.0]);
        *(*h).local_scale.add(0) = [1.0, -1.0, neg_zero];
        hierarchy::mark_subtree_dirty(&mut *h, 0, true);
        hierarchy::ensure_world(&mut *h, 0, true);
        assert_eq!(
            matrix_hex(&*(*h).local_to_world.add(0)),
            "3f800000 00000000 00000000 00000000 80000000 bf800000 80000000 00000000 80000000 80000000 80000000 00000000 80000000 c1000000 00000000 3f800000"
        );

        // Tiny / zero / cutoff rotation normalization.
        assert_eq!(
            quat_hex(math::normalize_parenting_rotation([
                1e-17, -2e-17, 0.0, 0.0
            ])),
            "00000000 00000000 00000000 3f800000"
        );
        assert_eq!(
            quat_hex(math::normalize_parenting_rotation([
                1.01e-15, 0.0, 0.0, 0.0
            ])),
            "3f800000 00000000 00000000 00000000"
        );
        assert_eq!(
            quat_hex(math::normalize_parenting_rotation([0.0, 0.0, 0.0, 0.0])),
            "00000000 00000000 00000000 3f800000"
        );

        // TransformPoint geometry check.
        *(*h).local_pos.add(0) = [6.0, 3.0, 5.0];
        *(*h).local_rot.add(0) = [0.5, 0.5, 0.5, 0.5];
        *(*h).local_scale.add(0) = [-2.0, 3.0, 4.0];
        *(*h).local_pos.add(1) = [1.0, 2.0, 3.0];
        *(*h).local_rot.add(1) = math::QUAT_IDENTITY;
        *(*h).local_scale.add(1) = [1.0, 1.0, 1.0];
        let pt = hierarchy::transform_point(&*h, 1, [2.0, -3.0, 4.0]);
        assert_eq!(vec3_hex(pt), "42080000 c0400000 40000000");

        hierarchy::destroy_header(h);
    }
}

#[test]
fn collapsed_scale_and_nan_inf_handling() {
    // Collapsed zero scale produces affine inverse of identity bottom-right with zero upper 3x3.
    let inv = math::inverse_trs([1.0, 2.0, 3.0], math::QUAT_IDENTITY, [0.0, 0.0, 0.0], true);
    for (i, &val) in inv.iter().enumerate() {
        assert_eq!(val, if i == 15 { 1.0 } else { 0.0 });
    }
    assert_eq!(math::reciprocal_scale(0.0), 0.0);
    assert_eq!(math::reciprocal_scale(1e-10), 0.0);
    assert_eq!(math::reciprocal_scale(-1e-10), 0.0);

    // NaN in local position stays finite-safe (no panic) and propagates cleanly.
    unsafe {
        let h = hierarchy::create_root(false, 1, 1);
        *(*h).local_pos = [f32::NAN, 1.0, f32::INFINITY];
        hierarchy::ensure_world(&mut *h, 0, true);
        assert!((*(*h).world_pos)[0].is_nan());
        assert_eq!((*(*h).world_pos)[1], 1.0);
        assert!((*(*h).world_pos)[2].is_infinite());
        hierarchy::destroy_header(h);
    }
}

#[test]
fn tombstone_compaction_and_capacity_doubling() {
    unsafe {
        let h = hierarchy::create_root(false, 100, 1);
        assert_eq!((*h).capacity, 1);
        assert_eq!((*h).live_count, 1);

        // Append children -> capacity grows geometrically (2 * live_count).
        let a = hierarchy::append_node(
            &mut *h,
            0,
            [1.0, 0.0, 0.0],
            math::QUAT_IDENTITY,
            [1.0; 3],
            0,
            0,
            0,
            101,
        );
        assert_eq!(a, 1);
        assert_eq!((*h).capacity, 4); // 2 * (1 + 1)
        let b = hierarchy::append_node(
            &mut *h,
            0,
            [2.0, 0.0, 0.0],
            math::QUAT_IDENTITY,
            [1.0; 3],
            0,
            0,
            0,
            102,
        );
        let a1 = hierarchy::append_node(
            &mut *h,
            a,
            [0.0, 5.0, 0.0],
            math::QUAT_IDENTITY,
            [1.0; 3],
            0,
            0,
            0,
            103,
        );
        let b1 = hierarchy::append_node(
            &mut *h,
            b,
            [0.0, 9.0, 0.0],
            math::QUAT_IDENTITY,
            [1.0; 3],
            0,
            0,
            0,
            104,
        );
        assert_eq!((*h).live_count, 5);
        assert_eq!((*h).count, 5);
        assert_eq!((*h).capacity, 10);

        // Tombstone subtree rooted at `a` (removes `a` and `a1`).
        let removed = hierarchy::tombstone_subtree(&mut *h, a as u32);
        assert_eq!(removed, 2);
        assert_eq!((*h).live_count, 3);
        assert_eq!((*h).count, 5);
        assert_eq!(*(*h).node_flags.add(a as usize) & NODE_FLAG_ALIVE, 0);
        assert_eq!(*(*h).node_flags.add(a1 as usize) & NODE_FLAG_ALIVE, 0);
        assert_ne!(*(*h).node_flags.add(b as usize) & NODE_FLAG_ALIVE, 0);
        assert_ne!(*(*h).node_flags.add(b1 as usize) & NODE_FLAG_ALIVE, 0);

        // Compact & shrink to exact live_count (3).
        let mut slot_map = [-99i32; 5];
        hierarchy::compact_and_reserve(&mut *h, 3, slot_map.as_mut_ptr());
        assert_eq!((*h).count, 3);
        assert_eq!((*h).live_count, 3);
        assert_eq!((*h).capacity, 3);
        assert_eq!(slot_map, [0, -1, 1, -1, 2]);
        assert_eq!(*(*h).parent_idx.add(0), -1);
        assert_eq!(*(*h).parent_idx.add(1), 0); // b
        assert_eq!(*(*h).parent_idx.add(2), 1); // b1 -> b
        assert_eq!(*(*h).instance_ids.add(1), 102);
        assert_eq!(*(*h).instance_ids.add(2), 104);

        // Propagate after compaction and verify world position of b1 = (2, 9, 0).
        hierarchy::mark_subtree_dirty(&mut *h, 0, true);
        hierarchy::propagate_hierarchy(&mut *h, true);
        assert_eq!(*(*h).world_pos.add(2), [2.0, 9.0, 0.0]);
        assert_eq!((*h).flags & HIERARCHY_FLAG_DIRTY, 0);

        hierarchy::destroy_header(h);
    }
}

#[test]
fn subtree_dirty_marks_only_target_branch() {
    unsafe {
        let h = hierarchy::create_root(false, 1, 8);
        let a = hierarchy::append_node(
            &mut *h,
            0,
            [1.0, 0.0, 0.0],
            math::QUAT_IDENTITY,
            [1.0; 3],
            0,
            0,
            0,
            2,
        );
        let b = hierarchy::append_node(
            &mut *h,
            0,
            [2.0, 0.0, 0.0],
            math::QUAT_IDENTITY,
            [1.0; 3],
            0,
            0,
            0,
            3,
        );
        let a1 = hierarchy::append_node(
            &mut *h,
            a,
            [0.0, 3.0, 0.0],
            math::QUAT_IDENTITY,
            [1.0; 3],
            0,
            0,
            0,
            4,
        );
        let b1 = hierarchy::append_node(
            &mut *h,
            b,
            [0.0, 4.0, 0.0],
            math::QUAT_IDENTITY,
            [1.0; 3],
            0,
            0,
            0,
            5,
        );
        hierarchy::propagate_hierarchy(&mut *h, true);

        // Clear HAS_CHANGED on all nodes, then dirty only branch `a`.
        for i in 0..5 {
            *(*h).node_flags.add(i) &= !NODE_FLAG_HAS_CHANGED;
        }
        hierarchy::mark_subtree_dirty(&mut *h, a as u32, true);

        assert_eq!(*(*h).node_flags.add(0) & NODE_FLAG_WORLD_DIRTY, 0);
        assert_ne!(*(*h).node_flags.add(a as usize) & NODE_FLAG_WORLD_DIRTY, 0);
        assert_ne!(*(*h).node_flags.add(a1 as usize) & NODE_FLAG_WORLD_DIRTY, 0);
        assert_eq!(*(*h).node_flags.add(b as usize) & NODE_FLAG_WORLD_DIRTY, 0);
        assert_eq!(*(*h).node_flags.add(b1 as usize) & NODE_FLAG_WORLD_DIRTY, 0);
        assert_eq!(*(*h).versions.add(a as usize), 1);
        assert_eq!(*(*h).versions.add(a1 as usize), 1);
        assert_eq!(*(*h).versions.add(b as usize), 0);
        assert_eq!(*(*h).versions.add(b1 as usize), 0);

        hierarchy::destroy_header(h);
    }
}

#[test]
fn parallel_world_propagation_across_many_roots() {
    const ROOTS: usize = 32;
    const CHILDREN: usize = 32;
    let mut headers = Vec::with_capacity(ROOTS);
    unsafe {
        for r in 0..ROOTS {
            let h = world::create_root(false, (r * 100) as i32, (CHILDREN + 1) as u32);
            *(*h).local_pos = [r as f32, 1.0, -2.0];
            for c in 0..CHILDREN {
                let parent = (c / 3) as i32;
                hierarchy::append_node(
                    &mut *h,
                    parent,
                    [0.5, 0.25, 0.125],
                    math::QUAT_IDENTITY,
                    [1.0; 3],
                    0,
                    0,
                    0,
                    (r * 100 + c + 1) as i32,
                );
            }
            headers.push(h);
        }

        let propagated = world::propagate_all(true, false);
        assert!(propagated >= ROOTS as u32);

        for (r, &h) in headers.iter().enumerate() {
            assert_eq!((*h).flags & HIERARCHY_FLAG_DIRTY, 0);
            // Direct child (slot 1, parent 0): world_pos = root + (0.5, 0.25, 0.125)
            assert_eq!(*(*h).world_pos.add(1), [r as f32 + 0.5, 1.25, -1.875]);
            // Verify inverse_transform_point round-trips back to local origin.
            let round_trip = hierarchy::inverse_transform_point(
                &*h,
                CHILDREN as u32,
                *(*h).world_pos.add(CHILDREN),
            );
            assert!(round_trip[0].abs() < 1e-5);
            assert!(round_trip[1].abs() < 1e-5);
            assert!(round_trip[2].abs() < 1e-5);
        }

        for h in headers {
            world::destroy_hierarchy(h);
        }
    }
}

#[test]
fn large_hierarchy_partial_read_then_full_propagation() {
    unsafe {
        let h = hierarchy::create_root(false, 1, 600);
        *(*h).local_pos = [10.0, 0.0, 0.0];
        for i in 1..600 {
            hierarchy::append_node(
                &mut *h,
                (i - 1) / 3,
                [1.0, 0.0, 0.0],
                math::QUAT_IDENTITY,
                [1.0; 3],
                0,
                0,
                0,
                i + 1,
            );
        }
        // First dirty read on a deep node computes only that node and sets PARTIAL_READ.
        hierarchy::ensure_world(&mut *h, 599, true);
        assert_eq!(*(*h).node_flags.add(599) & NODE_FLAG_WORLD_DIRTY, 0);
        assert_ne!((*h).flags & HIERARCHY_FLAG_DIRTY, 0);

        // Second dirty child read triggers full batch propagation.
        hierarchy::ensure_world(&mut *h, 598, true);
        assert_eq!((*h).flags & HIERARCHY_FLAG_DIRTY, 0);
        for i in 0..600 {
            assert_eq!(*(*h).node_flags.add(i) & NODE_FLAG_WORLD_DIRTY, 0);
        }
        hierarchy::destroy_header(h);
    }
}

#[test]
fn concurrent_read_only_propagation_serializes_cleanly() {
    use std::sync::{Arc, Barrier};

    unsafe {
        let h = hierarchy::create_root(false, 1, 256);
        for i in 1..256 {
            hierarchy::append_node(
                &mut *h,
                (i - 1) / 2,
                [1.0, 0.5, -0.25],
                math::QUAT_IDENTITY,
                [1.0; 3],
                0,
                0,
                0,
                i + 1,
            );
        }

        let raw = h as usize;
        for round in 0..16 {
            let offset = round as f32 * 3.0;
            *(*h).local_pos = [offset, 0.0, 0.0];
            hierarchy::mark_subtree_dirty(&mut *h, 0, true);

            let barrier = Arc::new(Barrier::new(8));
            let mut handles = Vec::with_capacity(8);
            for _ in 0..8 {
                let b = Arc::clone(&barrier);
                handles.push(std::thread::spawn(move || {
                    let ptr = raw as *mut hierarchy::TransformHierarchyHeader;
                    b.wait();
                    hierarchy::propagate_hierarchy_concurrent(ptr, true);
                    assert_eq!((*ptr).flags & HIERARCHY_FLAG_DIRTY, 0);
                    assert_eq!(*(*ptr).node_flags.add(255) & NODE_FLAG_WORLD_DIRTY, 0);
                    // Depth of node 255 in binary heap `(i-1)/2`: 255->127->63->31->15->7->3->1->0 (depth 8).
                    let wp = *(*ptr).world_pos.add(255);
                    assert!((wp[0] - (offset + 8.0)).abs() < 1e-5);
                    assert!((wp[1] - 4.0).abs() < 1e-5);
                    assert!((wp[2] - (-2.0)).abs() < 1e-5);
                }));
            }
            for handle in handles {
                handle.join().unwrap();
            }
        }
        hierarchy::destroy_header(h);
    }
}

#[test]
fn render_world_ffi_struct_sizes() {
    use crate::culling::*;
    use crate::render_world::NativeLodParams;
    assert_eq!(std::mem::size_of::<NativePlane>(), 16);
    assert_eq!(std::mem::size_of::<NativeLodParams>(), 32);
    assert_eq!(std::mem::size_of::<CullCounts>(), 16);
    assert_eq!(std::mem::size_of::<NativeBoundingSphere>(), 16);
    assert_eq!(std::mem::size_of::<NativeCullingGroupEvent>(), 8);
    assert_eq!(std::mem::size_of::<SrpCullParams>(), 232);
    assert_eq!(std::mem::size_of::<BuiltinCullParams>(), 296);
    assert_eq!(std::mem::size_of::<ShadowSplitCullParams>(), 1008);
    assert_eq!(std::mem::size_of::<ShadowCasterBoundsParams>(), 616);
    assert_eq!(std::mem::size_of::<BuiltinShadowCullParams>(), 344);
}

#[test]
fn transform_bounds_to_world_measured_and_unmeasured_controls() {
    let q = math::normalize_parenting_rotation([0.25, -0.4, 0.3, 0.8]);
    let mat = math::trs([10.0, -5.0, 3.5], q, [-2.0, 3.0, -0.5], true);
    let (wc, we) = math::transform_bounds_to_world([1.0, -2.0, 0.5], [0.5, 1.5, 2.0], &mat, true);
    assert!(wc.iter().all(|v| v.is_finite()));
    assert!(we.iter().all(|v| *v > 0.0 && v.is_finite()));

    let mut inf_col2 = math::MAT4_IDENTITY;
    inf_col2[8] = f32::INFINITY; // m02 = +Inf
    let (_, we_m2) =
        math::transform_bounds_to_world([0.0, 0.0, 0.0], [1.0, 2.0, 3.0], &inf_col2, true);
    assert!(we_m2[0].is_infinite());
    let (_, we_unm2) =
        math::transform_bounds_to_world([0.0, 0.0, 0.0], [1.0, 2.0, 3.0], &inf_col2, false);
    assert!(we_unm2[0].is_nan());

    let (zc, ze) = math::transform_bounds_to_world([1.0, 2.0, 3.0], [0.0, 0.0, 0.0], &mat, true);
    assert_eq!(ze, [0.0, 0.0, 0.0]);
    assert!(zc.iter().all(|v| v.is_finite()));
}

#[test]
fn bvh_vs_brute_force_srp_and_builtin_equivalence() {
    use crate::culling::*;
    use crate::render_world::*;

    let mut rw = RenderWorld::default();
    let mut headers = Vec::new();
    let base_flags = RENDERER_FLAG_ALIVE
        | RENDERER_FLAG_ACTIVE
        | RENDERER_FLAG_TRUSTS_BOUNDS
        | RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS
        | RENDERER_FLAG_MESH_LIKE_SHADOW;

    let n = 1200usize;
    for i in 0..n {
        let h = hierarchy::create_root(false, (i + 1) as i32, 1);
        headers.push(h);
        let (px, py, pz) = if i < 200 {
            (0.0, 0.0, 10.0)
        } else {
            let fx = ((i * 37) % 100) as f32 - 50.0;
            let fy = ((i * 19) % 40) as f32 - 20.0;
            let fz = ((i * 53) % 120) as f32 - 30.0;
            (fx, fy, fz)
        };
        unsafe {
            *(*h).local_pos = [px, py, pz];
            *(*h).local_scale = if i % 7 == 0 {
                [-1.5, 1.0, 2.0]
            } else {
                [1.0, 1.0, 1.0]
            };
            hierarchy::mark_subtree_dirty(&mut *h, 0, true);
        }
        let mut flags = base_flags;
        let mut shadow_mode = SHADOW_CASTING_ON;
        let mut le = [0.5f32, 0.5, 0.5];
        if i == 5 {
            le = [0.0, 0.0, 0.0];
        } else if i == 6 {
            le = [1.0, -0.5, 1.0];
        } else if i == 7 {
            le = [f32::NAN, 1.0, 1.0];
        } else if i == 8 {
            flags |= RENDERER_FLAG_FORCE_OFF;
        } else if i == 9 {
            flags |= RENDERER_FLAG_GPU_DRIVEN;
        } else if i == 10 {
            shadow_mode = SHADOW_CASTING_SHADOWS_ONLY;
        } else if i == 11 {
            flags |= RENDERER_FLAG_NOTHING_TO_DRAW;
        }
        rw.renderers.add(
            flags,
            (i % 5) as u8,
            shadow_mode,
            1u32 << (i % 3),
            0,
            -1,
            0,
            -1,
            h,
            0,
            [0.0; 3],
            le,
            [0.0; 3],
            [0.0; 3],
        );
    }

    let mut planes = [NativePlane::default(); 10];
    planes[0] = NativePlane {
        nx: 1.0,
        ny: 0.0,
        nz: 0.0,
        distance: 20.0,
    };
    planes[1] = NativePlane {
        nx: -1.0,
        ny: 0.0,
        nz: 0.0,
        distance: 20.0,
    };
    planes[2] = NativePlane {
        nx: 0.0,
        ny: 1.0,
        nz: 0.0,
        distance: 15.0,
    };
    planes[3] = NativePlane {
        nx: 0.0,
        ny: -1.0,
        nz: 0.0,
        distance: 15.0,
    };
    planes[4] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: 1.0,
        distance: -1.0,
    };
    planes[5] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: -1.0,
        distance: 60.0,
    };

    let srp_bvh = SrpCullParams {
        culling_mask: 0b01011,
        plane_count: 6,
        planes,
        lod: NativeLodParams::default(),
        frame_count: 1,
        mark_visible: 0,
        transform_measured: 1,
        bounds_measured: 1,
        force_brute_force: 0,
        scene_culling_mask: u64::MAX,
    };
    let mut srp_brute = srp_bvh;
    srp_brute.force_brute_force = 1;

    let mut vis_bvh = vec![0u32; n];
    let mut vis_brute = vec![0u32; n];
    let mut dummy1 = vec![0u32; n];
    let mut dummy2 = vec![0u32; n];
    let mut dummy3 = vec![0u32; n];

    let c_bvh = cull_camera_srp(
        &mut rw,
        &srp_bvh,
        &mut vis_bvh,
        &mut dummy1,
        &mut dummy2,
        &mut dummy3,
    );
    assert!(rw.renderers.bvh.is_built());
    let c_brute = cull_camera_srp(
        &mut rw,
        &srp_brute,
        &mut vis_brute,
        &mut dummy1,
        &mut dummy2,
        &mut dummy3,
    );

    assert_eq!(c_bvh.visible_count, c_brute.visible_count);
    assert!(c_bvh.visible_count > 100);
    assert_eq!(
        &vis_bvh[..c_bvh.visible_count as usize],
        &vis_brute[..c_brute.visible_count as usize]
    );
    for w in vis_bvh[..c_bvh.visible_count as usize].windows(2) {
        assert!(w[0] < w[1]);
    }

    let mut srp_all_layers = srp_bvh;
    srp_all_layers.culling_mask = u32::MAX;
    let c_all_bvh = cull_camera_srp(
        &mut rw,
        &srp_all_layers,
        &mut vis_bvh,
        &mut dummy1,
        &mut dummy2,
        &mut dummy3,
    );
    srp_all_layers.force_brute_force = 1;
    let c_all_brute = cull_camera_srp(
        &mut rw,
        &srp_all_layers,
        &mut vis_brute,
        &mut dummy1,
        &mut dummy2,
        &mut dummy3,
    );
    assert_eq!(
        &vis_bvh[..c_all_bvh.visible_count as usize],
        &vis_brute[..c_all_brute.visible_count as usize]
    );
    assert!(vis_bvh[..c_all_bvh.visible_count as usize].contains(&7));

    unsafe {
        *(*headers[250]).local_pos = [0.0, 0.0, 15.0];
        hierarchy::mark_subtree_dirty(&mut *headers[250], 0, true);
    }
    rw.renderers.mark_bounds_dirty(250);
    for i in (0..400).step_by(2) {
        rw.renderers.remove(i as u32);
    }
    rw.renderers.compact();

    let c2_bvh = cull_camera_srp(
        &mut rw,
        &srp_bvh,
        &mut vis_bvh,
        &mut dummy1,
        &mut dummy2,
        &mut dummy3,
    );
    let c2_brute = cull_camera_srp(
        &mut rw,
        &srp_brute,
        &mut vis_brute,
        &mut dummy1,
        &mut dummy2,
        &mut dummy3,
    );
    assert_eq!(
        &vis_bvh[..c2_bvh.visible_count as usize],
        &vis_brute[..c2_brute.visible_count as usize]
    );

    let mut vp = math::MAT4_IDENTITY;
    vp[0] = 1.0 / 20.0;
    vp[5] = 1.0 / 15.0;
    vp[10] = 1.0 / 30.0;
    vp[14] = -1.0;
    let mut layer_dists = [0.0f32; 32];
    layer_dists[1] = 25.0;
    let bi_bvh = BuiltinCullParams {
        vp_matrix: vp,
        culling_mask: u32::MAX,
        cam_pos: [0.0, 0.0, 0.0],
        cam_forward: [0.0, 0.0, 1.0],
        layer_distances: layer_dists,
        has_layer_distances: 1,
        layer_cull_spherical: 1,
        rendering_measured: 1,
        lod: NativeLodParams::default(),
        frame_count: 2,
        mark_visible: 0,
        include_untrusted: 1,
        transform_measured: 1,
        bounds_measured: 1,
        force_brute_force: 0,
        scene_culling_mask: u64::MAX,
    };
    let mut bi_brute = bi_bvh;
    bi_brute.force_brute_force = 1;
    let cb1 = cull_camera_builtin(&mut rw, &bi_bvh, &mut vis_bvh, &mut dummy1);
    let cb2 = cull_camera_builtin(&mut rw, &bi_brute, &mut vis_brute, &mut dummy1);
    assert_eq!(
        &vis_bvh[..cb1.visible_count as usize],
        &vis_brute[..cb2.visible_count as usize]
    );

    for h in headers {
        unsafe { hierarchy::destroy_header(h) };
    }
}

#[test]
fn shadow_split_culling_cascade_and_layer_distance_controls() {
    use crate::culling::*;
    use crate::render_world::*;

    let mut rw = RenderWorld::default();
    let flags = RENDERER_FLAG_ALIVE
        | RENDERER_FLAG_ACTIVE
        | RENDERER_FLAG_TRUSTS_BOUNDS
        | RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS
        | RENDERER_FLAG_WORLD_BOUNDS_OVERRIDE
        | RENDERER_FLAG_MESH_LIKE_SHADOW;

    rw.renderers.add(
        flags,
        0,
        SHADOW_CASTING_ON,
        1,
        0,
        -1,
        0,
        -1,
        std::ptr::null_mut(),
        0,
        [0.0; 3],
        [0.0; 3],
        [0.0, 0.0, 5.0],
        [1.0, 1.0, 1.0],
    );
    rw.renderers.add(
        flags,
        0,
        SHADOW_CASTING_ON,
        1,
        0,
        -1,
        0,
        -1,
        std::ptr::null_mut(),
        0,
        [0.0; 3],
        [0.0; 3],
        [0.0, 0.0, 35.0],
        [1.0, 1.0, 1.0],
    );
    rw.renderers.add(
        flags,
        1,
        SHADOW_CASTING_ON,
        1,
        0,
        -1,
        0,
        -1,
        std::ptr::null_mut(),
        0,
        [0.0; 3],
        [0.0; 3],
        [0.0, 0.0, 50.0],
        [1.0, 1.0, 1.0],
    );

    let mut frustum = [NativePlane::default(); 6];
    frustum[0] = NativePlane {
        nx: 1.0,
        ny: 0.0,
        nz: 0.0,
        distance: 100.0,
    };
    frustum[1] = NativePlane {
        nx: -1.0,
        ny: 0.0,
        nz: 0.0,
        distance: 100.0,
    };
    frustum[2] = NativePlane {
        nx: 0.0,
        ny: 1.0,
        nz: 0.0,
        distance: 100.0,
    };
    frustum[3] = NativePlane {
        nx: 0.0,
        ny: -1.0,
        nz: 0.0,
        distance: 100.0,
    };
    frustum[4] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: 1.0,
        distance: 0.0,
    };
    frustum[5] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: -1.0,
        distance: 100.0,
    };

    let mut split_planes = [NativePlane::default(); 10];
    split_planes[..6].copy_from_slice(&frustum);
    let mut layer_dists = [0.0f32; 32];
    layer_dists[1] = 30.0;

    let mut params = ShadowSplitCullParams {
        camera_culling_mask: u32::MAX,
        filter_layer_mask: u32::MAX,
        filter_rendering_layer_mask: u32::MAX,
        sorting_layer_min: i16::MIN,
        sorting_layer_max: i16::MAX,
        all_sorting_layers: 1,
        exclude_motion_object: 0,
        lod: NativeLodParams::default(),
        rendering_measured: 1,
        split_excluded: 0,
        plane_count: 6,
        planes: split_planes,
        check_cascade: 1,
        cascade_split: 0,
        cascade_exclusion_mask: 0,
        cascade_right: [1.0, 0.0, 0.0],
        cascade_up: [0.0, 1.0, 0.0],
        cascade_along: [0.0, 0.0, 1.0],
        shadow_frustum: frustum,
        cascade_spheres: [
            [0.0, 0.0, 5.0, 20.0],
            [0.0, 0.0, 35.0, 40.0],
            [0.0; 4],
            [0.0; 4],
        ],
        cascade_projected: [[0.0, 0.0, 5.0], [0.0, 0.0, 35.0], [0.0; 3], [0.0; 3]],
        cascade_blend: [1.0, 1.0, 1.0, 1.0],
        effective_layer_distances: layer_dists,
        has_layer_distances: 1,
        layer_cull_spherical: 1,
        cam_pos: [0.0, 0.0, 0.0],
        cam_forward: [0.0, 0.0, 1.0],
        frame_count: 1,
        mark_visible: 0,
        transform_measured: 1,
        bounds_measured: 1,
        force_brute_force: 0,
        hull_plane_count: 0,
        hull_planes: [NativePlane::default(); 18],
        is_point: 0,
        is_spot: 0,
        light_pos: [0.0; 3],
        range_sq: 0.0,
        exclude_lightmapped: 0,
        scene_culling_mask: u64::MAX,
    };

    let mut vis = [0u32; 8];
    let mut new_vis = [0u32; 8];
    let c0 = cull_shadow_split(&mut rw, &params, &mut vis, &mut new_vis);
    assert_eq!(&vis[..c0.visible_count as usize], &[0]);

    params.cascade_split = 1;
    let c1 = cull_shadow_split(&mut rw, &params, &mut vis, &mut new_vis);
    assert!(!vis[..c1.visible_count as usize].contains(&2));
    assert!(vis[..c1.visible_count as usize].contains(&1));

    params.shadow_frustum[5].distance = 20.0;
    let c1_held = cull_shadow_split(&mut rw, &params, &mut vis, &mut new_vis);
    assert_eq!(&vis[..c1_held.visible_count as usize], &[1]);
}

#[test]
fn culling_group_and_transform_dispatch_and_header_scrub() {
    use crate::culling::*;
    use crate::render_world::*;

    let spheres = [
        NativeBoundingSphere {
            x: 0.0,
            y: 0.0,
            z: 5.0,
            radius: 1.0,
        },
        NativeBoundingSphere {
            x: 0.0,
            y: 0.0,
            z: 25.0,
            radius: 1.0,
        },
        NativeBoundingSphere {
            x: 100.0,
            y: 0.0,
            z: 5.0,
            radius: 1.0,
        },
    ];
    let mut states = [0u8; 3];
    let mut sent = [0u8; 3];
    let planes = [
        NativePlane {
            nx: 1.0,
            ny: 0.0,
            nz: 0.0,
            distance: 10.0,
        },
        NativePlane {
            nx: -1.0,
            ny: 0.0,
            nz: 0.0,
            distance: 10.0,
        },
        NativePlane {
            nx: 0.0,
            ny: 1.0,
            nz: 0.0,
            distance: 10.0,
        },
        NativePlane {
            nx: 0.0,
            ny: -1.0,
            nz: 0.0,
            distance: 10.0,
        },
        NativePlane {
            nx: 0.0,
            ny: 0.0,
            nz: 1.0,
            distance: 0.0,
        },
        NativePlane {
            nx: 0.0,
            ny: 0.0,
            nz: -1.0,
            distance: 50.0,
        },
    ];
    let distances = [10.0f32, 20.0f32];
    let mut events = [NativeCullingGroupEvent::default(); 3];
    let n = evaluate_culling_group(
        &spheres,
        &mut states,
        &mut sent,
        &planes,
        &distances,
        [0.0, 0.0, 0.0],
        true,
        &mut events,
    );
    assert_eq!(n, 3);
    assert_eq!(states[0], 0x80);
    assert_eq!(states[1], 0x02);
    assert_eq!(states[2], 0x02);

    unsafe {
        let h = world::create_root(false, 100, 4);
        *(*h).local_pos = [3.0, 4.0, 5.0];
        let c = hierarchy::append_node(
            &mut *h,
            0,
            [1.0, 2.0, 3.0],
            math::QUAT_IDENTITY,
            [1.0; 3],
            1,
            1,
            0,
            200,
        ) as u32;
        let hdrs = [h, h];
        let slots = [0u32, c];
        let mut mats = [[0.0f32; 16]; 2];
        let mut parents = [0i32; 2];
        gather_transform_dispatch(
            hdrs.as_ptr(),
            slots.as_ptr(),
            2,
            TRANSFORM_DISPATCH_GLOBAL_TRS,
            true,
            mats.as_mut_ptr(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        );
        assert_eq!(mats[0][12], 3.0);
        assert_eq!(mats[1][12], 4.0);
        gather_transform_dispatch(
            hdrs.as_ptr(),
            slots.as_ptr(),
            2,
            TRANSFORM_DISPATCH_PARENT,
            true,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            std::ptr::null_mut(),
            parents.as_mut_ptr(),
        );
        assert_eq!(parents, [0, 100]);

        let rslot = with_render_world(|rw| {
            rw.renderers.add(
                RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE,
                0,
                SHADOW_CASTING_ON,
                1,
                0,
                -1,
                0,
                -1,
                h,
                0,
                [0.0; 3],
                [1.0; 3],
                [0.0; 3],
                [1.0; 3],
            )
        });
        world::destroy_hierarchy(h);
        with_render_world(|rw| {
            assert!(rw.renderers.transform_headers[rslot as usize].is_null());
            rw.renderers.remove(rslot);
        });
    }
}

#[test]
fn bvh_extreme_finite_bounds_and_collect_invisible_capacity_guard() {
    use crate::render_world::*;

    let mut rw = RenderWorld::default();
    // Extreme finite extent near f32::MAX must route to non_finite_slots without producing
    // Inf/NaN in BVH nodes.
    let extreme = rw.renderers.add(
        RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE | RENDERER_FLAG_WORLD_BOUNDS_OVERRIDE,
        0,
        SHADOW_CASTING_ON,
        1,
        0,
        -1,
        0,
        1,
        std::ptr::null_mut(),
        0,
        [0.0; 3],
        [0.0; 3],
        [0.0, 0.0, 0.0],
        [f32::MAX, 1.0, 1.0],
    );
    let normal1 = rw.renderers.add(
        RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE | RENDERER_FLAG_VISIBLE,
        0,
        SHADOW_CASTING_ON,
        1,
        0,
        -1,
        0,
        1,
        std::ptr::null_mut(),
        0,
        [0.0; 3],
        [1.0; 3],
        [0.0, 0.0, 5.0],
        [1.0, 1.0, 1.0],
    );
    let normal2 = rw.renderers.add(
        RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE | RENDERER_FLAG_VISIBLE,
        0,
        SHADOW_CASTING_ON,
        1,
        0,
        -1,
        0,
        1,
        std::ptr::null_mut(),
        0,
        [0.0; 3],
        [1.0; 3],
        [2.0, 0.0, 5.0],
        [1.0, 1.0, 1.0],
    );
    rw.renderers.force_rebuild_bvh();
    assert!(rw.renderers.bvh.non_finite_slots.contains(&extreme));
    for node in &rw.renderers.bvh.nodes {
        assert!(node.cx.is_finite() && node.cy.is_finite() && node.cz.is_finite());
        assert!(node.ex.is_finite() && node.ey.is_finite() && node.ez.is_finite());
    }

    // Small output buffer in collect_invisible must not drop remaining transitions.
    let mut one = [u32::MAX; 1];
    let first = rw.renderers.collect_invisible(2, &mut one);
    assert_eq!(first, 1);
    assert_eq!(one[0], normal1);
    assert_eq!(
        rw.renderers.flags[normal1 as usize] & RENDERER_FLAG_VISIBLE,
        0
    );
    assert_ne!(
        rw.renderers.flags[normal2 as usize] & RENDERER_FLAG_VISIBLE,
        0
    );
    let second = rw.renderers.collect_invisible(2, &mut one);
    assert_eq!(second, 1);
    assert_eq!(one[0], normal2);
    assert_eq!(
        rw.renderers.flags[normal2 as usize] & RENDERER_FLAG_VISIBLE,
        0
    );
    assert_eq!(rw.renderers.collect_invisible(2, &mut one), 0);
}

#[test]
fn skinning_bone_matrix_assembly_from_transforms_and_skeleton() {
    use crate::skinning::{
        self, NativeBoneTransform, assemble_bone_matrices_from_skeleton,
        assemble_bone_matrices_from_transforms, mat4_mul,
    };

    unsafe {
        let h = hierarchy::create_root(false, 100, 4);
        *(*h).local_pos = [2.0, -1.0, 0.5];
        *(*h).local_rot = math::normalize_parenting_rotation([0.1, 0.2, 0.3, 0.92736185]);
        *(*h).local_scale = [-1.5, 2.0, 0.5];
        let child = hierarchy::append_node(
            &mut *h,
            0,
            [0.5, 1.0, -0.25],
            math::QUAT_IDENTITY,
            [1.0, 1.0, 1.0],
            0,
            0,
            0,
            101,
        );
        assert_eq!(child, 1);
        // Leave hierarchy dirty intentionally to verify lazy `ensure_world` propagation.

        let r2w = math::trs([5.0, 0.0, -2.0], math::QUAT_IDENTITY, [1.0, 1.0, 1.0], true);
        let to_root = math::trs([-1.0, 2.0, 0.0], math::QUAT_IDENTITY, [0.5, 1.0, 2.0], true);
        let normal_to_root = math::trs([0.0, 0.0, 0.0], math::QUAT_IDENTITY, [2.0, 1.0, 0.5], true);
        let bind0 = math::MAT4_IDENTITY;
        let bind1 = math::trs([0.0, -1.0, 0.0], math::QUAT_IDENTITY, [1.0, 1.0, 1.0], true);
        let bind2 = math::trs([1.0, 0.0, 0.0], math::QUAT_IDENTITY, [1.0, 1.0, 1.0], true);
        let bindposes = [bind0, bind1, bind2];

        let bones = [
            NativeBoneTransform {
                header: h,
                slot: 0,
                _pad: 0,
            },
            NativeBoneTransform {
                header: h,
                slot: 1,
                _pad: 0,
            },
            // Missing/null bone falls back to renderer_to_world.
            NativeBoneTransform {
                header: std::ptr::null_mut(),
                slot: 0,
                _pad: 0,
            },
        ];
        let mut out_mats = [[0.0f32; 16]; 3];
        let mut out_nmats = [[0.0f32; 16]; 3];

        let changed0 = assemble_bone_matrices_from_transforms(
            bones.as_ptr(),
            bindposes.as_ptr(),
            3,
            &r2w,
            &to_root,
            &normal_to_root,
            true,
            out_mats.as_mut_ptr(),
            out_nmats.as_mut_ptr(),
            false,
        );
        assert!(changed0);

        // Second identical call with check_changed = true reports no change.
        let changed1 = assemble_bone_matrices_from_transforms(
            bones.as_ptr(),
            bindposes.as_ptr(),
            3,
            &r2w,
            &to_root,
            &normal_to_root,
            true,
            out_mats.as_mut_ptr(),
            out_nmats.as_mut_ptr(),
            true,
        );
        assert!(!changed1);

        // Verify exact formula: to_root * (bone_l2w * bindpose) and normal_to_root * (bone_l2w * bindpose).
        let l2w0 = *(*h).local_to_world.add(0);
        let l2w1 = *(*h).local_to_world.add(1);
        assert_eq!(out_mats[0], mat4_mul(&to_root, &mat4_mul(&l2w0, &bind0)));
        assert_eq!(out_mats[1], mat4_mul(&to_root, &mat4_mul(&l2w1, &bind1)));
        assert_eq!(out_mats[2], mat4_mul(&to_root, &mat4_mul(&r2w, &bind2)));
        assert_eq!(
            out_nmats[1],
            mat4_mul(&normal_to_root, &mat4_mul(&l2w1, &bind1))
        );

        // Mutating child bone triggers dirty propagation and changed = true.
        *(*h).local_pos.add(1) = [3.0, 1.0, -0.25];
        hierarchy::mark_subtree_dirty(&mut *h, 1, true);
        let changed2 = assemble_bone_matrices_from_transforms(
            bones.as_ptr(),
            bindposes.as_ptr(),
            3,
            &r2w,
            &to_root,
            &normal_to_root,
            true,
            out_mats.as_mut_ptr(),
            out_nmats.as_mut_ptr(),
            true,
        );
        assert!(changed2);

        // Skeleton assembly path matches `to_world * skeleton[node] * bindpose` and handles negative node index.
        let skel_mats = [l2w0, l2w1];
        let skin_nodes = [0i32, 1, -1];
        let mut skel_out = [[0.0f32; 16]; 3];
        let skel_changed = assemble_bone_matrices_from_skeleton(
            skel_mats.as_ptr(),
            2,
            skin_nodes.as_ptr(),
            bindposes.as_ptr(),
            3,
            &r2w,
            &r2w,
            std::ptr::null(),
            std::ptr::null(),
            skel_out.as_mut_ptr(),
            std::ptr::null_mut(),
            false,
        );
        assert!(skel_changed);
        assert_eq!(
            skel_out[0],
            mat4_mul(&mat4_mul(&r2w, &skel_mats[0]), &bind0)
        );
        assert_eq!(skel_out[2], mat4_mul(&r2w, &bind2));

        // API table version and struct sizes are consistent.
        let api = skinning::api();
        assert_eq!(api.version, skinning::SKINNING_API_VERSION);
        assert_eq!(api.bone_weight_size, 32);
        assert_eq!(api.bone_weight1_size, 8);

        hierarchy::destroy_header(h);
    }
}

#[test]
fn skinning_fixed_variable_blendshapes_and_parallel_parity() {
    use crate::skinning::{
        self, NativeBlendShapeTerm, NativeBoneWeight, NativeBoneWeight1, NativeSkinBounds,
        NativeSkinJob, SKIN_FLAG_COMPUTE_BOUNDS, SKIN_FLAG_FORCE_SINGLE_THREAD,
        SKIN_FLAG_IS_SKINNED, SKIN_FLAG_SAME_NORMAL_MAT, SKIN_FLAG_VARIABLE_WEIGHTS,
    };

    fn mul_pt(m: &[f32; 16], v: [f32; 3]) -> [f32; 3] {
        [
            m[0] * v[0] + m[4] * v[1] + m[8] * v[2] + m[12],
            m[1] * v[0] + m[5] * v[1] + m[9] * v[2] + m[13],
            m[2] * v[0] + m[6] * v[1] + m[10] * v[2] + m[14],
        ]
    }
    fn mul_vec(m: &[f32; 16], v: [f32; 3]) -> [f32; 3] {
        [
            m[0] * v[0] + m[4] * v[1] + m[8] * v[2],
            m[1] * v[0] + m[5] * v[1] + m[9] * v[2],
            m[2] * v[0] + m[6] * v[1] + m[10] * v[2],
        ]
    }

    const N: usize = 4608; // Exceeds PARALLEL_VERTEX_THRESHOLD (4096) to test Rayon chunks.
    const BONES: usize = 6;

    let mut mats = [[0.0f32; 16]; BONES];
    let mut nmats = [[0.0f32; 16]; BONES];
    for b in 0..BONES {
        let q = math::normalize_parenting_rotation([
            0.05 * (b as f32 + 1.0),
            -0.08 * (b as f32),
            0.04 * (b as f32 + 0.5),
            0.95,
        ]);
        let s = if b % 2 == 0 {
            [1.2 + 0.1 * b as f32, 0.8, -1.1]
        } else {
            [0.9, 1.5, 0.7]
        };
        mats[b] = math::trs([b as f32 * 0.5, -0.3 * b as f32, 0.2], q, s, true);
        nmats[b] = math::trs(
            [0.0, 0.0, 0.0],
            q,
            [1.0 / s[0], 1.0 / s[1], 1.0 / s[2]],
            true,
        );
    }
    let fallback = math::trs(
        [10.0, -5.0, 2.0],
        math::QUAT_IDENTITY,
        [1.0, 1.0, 1.0],
        true,
    );
    let nfallback = math::trs([0.0, 0.0, 0.0], math::QUAT_IDENTITY, [1.0, -1.0, 1.0], true);

    let mut src_pos = Vec::with_capacity(N);
    let mut src_norm = Vec::with_capacity(N);
    let mut src_tan = Vec::with_capacity(N);
    let mut fixed_w = Vec::with_capacity(N);
    let mut dv_a = Vec::with_capacity(N);
    let mut dv_b = Vec::with_capacity(N);
    let mut dn_a = Vec::with_capacity(N);
    let mut dt_a = Vec::with_capacity(N);

    for i in 0..N {
        src_pos.push([
            ((i * 17) % 101) as f32 * 0.02 - 1.0,
            ((i * 31) % 89) as f32 * 0.03 - 1.2,
            ((i * 7) % 53) as f32 * 0.04 - 0.8,
        ]);
        src_norm.push(if i == 5 {
            [0.0, 0.0, 0.0]
        } else {
            [0.3, 0.4, 0.866_025_4]
        });
        src_tan.push([0.8, -0.6, 0.0, if i % 2 == 0 { 1.0 } else { -1.0 }]);
        dv_a.push([0.1, -0.05, 0.02]);
        dv_b.push([-0.03, 0.08, 0.04]);
        dn_a.push([0.01, 0.02, -0.01]);
        dt_a.push([-0.02, 0.01, 0.005]);

        let b0 = (i % BONES) as i32;
        let b1 = ((i + 1) % BONES) as i32;
        let b2 = ((i + 2) % BONES) as i32;
        let b3 = ((i + 3) % BONES) as i32;
        fixed_w.push(match i {
            0 => NativeBoneWeight::default(), // zero weight -> fallback
            1 => NativeBoneWeight {
                weight0: 0.5,
                weight1: 0.5,
                bone_index0: -2,
                bone_index1: 99,
                ..Default::default()
            },
            2 => NativeBoneWeight {
                weight0: f32::NAN,
                weight1: 0.4,
                bone_index0: 0,
                bone_index1: 1,
                ..Default::default()
            },
            _ => match i % 4 {
                0 => NativeBoneWeight {
                    weight0: 1.0,
                    bone_index0: b0,
                    ..Default::default()
                },
                1 => NativeBoneWeight {
                    weight0: 0.6,
                    weight1: 0.4,
                    bone_index0: b0,
                    bone_index1: b1,
                    ..Default::default()
                },
                2 => NativeBoneWeight {
                    weight0: 0.5,
                    weight1: 0.2,
                    bone_index0: b0,
                    bone_index1: b1,
                    ..Default::default()
                },
                _ => NativeBoneWeight {
                    weight0: 0.4,
                    weight1: 0.3,
                    weight2: 0.2,
                    weight3: 0.1,
                    bone_index0: b0,
                    bone_index1: b1,
                    bone_index2: b2,
                    bone_index3: b3,
                },
            },
        });
    }

    let term = NativeBlendShapeTerm {
        verts_a: dv_a.as_ptr(),
        verts_a_len: N as u32,
        _pad0: 0,
        verts_b: dv_b.as_ptr(),
        verts_b_len: (N - 10) as u32, // Mismatched length guard!
        _pad1: 0,
        norms_a: dn_a.as_ptr(),
        norms_a_len: N as u32,
        _pad2: 0,
        norms_b: std::ptr::null(),
        norms_b_len: 0,
        _pad3: 0,
        tans_a: dt_a.as_ptr(),
        tans_a_len: N as u32,
        _pad4: 0,
        tans_b: std::ptr::null(),
        tans_b_len: 0,
        _pad5: 0,
        weight_a: 0.4,
        weight_b: 0.6,
    };

    let mut dst_par_p = vec![[0.0f32; 3]; N];
    let mut dst_par_n = vec![[0.0f32; 3]; N];
    let mut dst_par_t = vec![[0.0f32; 4]; N];
    let mut bounds_par = NativeSkinBounds::default();

    let mut dst_seq_p = vec![[0.0f32; 3]; N];
    let mut dst_seq_n = vec![[0.0f32; 3]; N];
    let mut dst_seq_t = vec![[0.0f32; 4]; N];
    let mut bounds_seq = NativeSkinBounds::default();

    let job_par = NativeSkinJob {
        vertex_count: N as u32,
        flags: SKIN_FLAG_IS_SKINNED | SKIN_FLAG_COMPUTE_BOUNDS, // rooted (!SAME_NORMAL_MAT)
        max_bones: 4,
        bone_count: BONES as u32,
        src_positions: src_pos.as_ptr(),
        dst_positions: dst_par_p.as_mut_ptr(),
        src_normals: src_norm.as_ptr(),
        dst_normals: dst_par_n.as_mut_ptr(),
        src_tangents: src_tan.as_ptr(),
        dst_tangents: dst_par_t.as_mut_ptr(),
        fixed_weights: fixed_w.as_ptr(),
        var_counts: std::ptr::null(),
        var_counts_len: 0,
        var_influences_len: 0,
        var_offsets: std::ptr::null(),
        var_influences: std::ptr::null(),
        matrices: mats.as_ptr(),
        normal_matrices: nmats.as_ptr(),
        fallback,
        normal_fallback: nfallback,
        blend_terms: &term,
        blend_term_count: 1,
        _pad: 0,
        out_bounds: &mut bounds_par,
    };

    let mut job_seq = job_par;
    job_seq.flags |= SKIN_FLAG_FORCE_SINGLE_THREAD;
    job_seq.dst_positions = dst_seq_p.as_mut_ptr();
    job_seq.dst_normals = dst_seq_n.as_mut_ptr();
    job_seq.dst_tangents = dst_seq_t.as_mut_ptr();
    job_seq.out_bounds = &mut bounds_seq;

    unsafe {
        skinning::skin_mesh(&job_par);
        skinning::skin_mesh(&job_seq);
    }

    // Parallel and single-thread runs must be bit-for-bit identical.
    for i in 0..N {
        assert_eq!(vec3_hex(dst_par_p[i]), vec3_hex(dst_seq_p[i]));
        assert_eq!(vec3_hex(dst_par_n[i]), vec3_hex(dst_seq_n[i]));
        assert_eq!(quat_hex(dst_par_t[i]), quat_hex(dst_seq_t[i]));
    }
    assert_eq!(vec3_hex(bounds_par.min), vec3_hex(bounds_seq.min));
    assert_eq!(vec3_hex(bounds_par.max), vec3_hex(bounds_seq.max));

    // Spot-check against scalar reference math.
    for i in [0usize, 1, 2, 3, 4, 5, 7, N - 1] {
        let mut p = src_pos[i];
        if i < N - 10 {
            for c in 0..3 {
                p[c] += dv_a[i][c] * 0.4 + dv_b[i][c] * 0.6;
            }
        }
        let mut n = src_norm[i];
        for c in 0..3 {
            n[c] += dn_a[i][c] * 0.4;
        }
        let w = fixed_w[i];
        let pairs = [
            (w.weight0, w.bone_index0),
            (w.weight1, w.bone_index1),
            (w.weight2, w.bone_index2),
            (w.weight3, w.bone_index3),
        ];
        let mut ep = [0.0f32; 3];
        let mut en = [0.0f32; 3];
        let mut tot = 0.0f32;
        for (wk, idx) in pairs {
            if wk > 0.0 && (idx as u32) < BONES as u32 {
                let tp = mul_pt(&mats[idx as usize], p);
                let tn = mul_vec(&nmats[idx as usize], n);
                for c in 0..3 {
                    ep[c] += tp[c] * wk;
                    en[c] += tn[c] * wk;
                }
                tot += wk;
            }
        }
        if tot <= 0.0 {
            ep = mul_pt(&fallback, p);
            en = mul_vec(&nfallback, n);
        } else if tot < 0.999 {
            for c in 0..3 {
                ep[c] /= tot;
                en[c] /= tot;
            }
        }
        for c in 0..3 {
            assert!((dst_par_p[i][c] - ep[c]).abs() < 1e-5, "pos[{i}][{c}]");
            assert!((dst_par_n[i][c] - en[c]).abs() < 1e-5, "norm[{i}][{c}]");
        }
        assert_eq!(dst_par_t[i][3], src_tan[i][3]);
    }

    // Variable weights (`BoneWeight1`) with 5 influences per vertex + batch parity.
    let counts = vec![5u8; N];
    let mut offsets = Vec::with_capacity(N);
    let mut influences = Vec::with_capacity(N * 5);
    for i in 0..N {
        offsets.push((i * 5) as i32);
        for k in 0..5 {
            influences.push(NativeBoneWeight1 {
                weight: 0.2,
                bone_index: ((i + k) % BONES) as i32,
            });
        }
    }
    let mut var_p1 = vec![[0.0f32; 3]; N];
    let mut var_p2 = vec![[0.0f32; 3]; N];
    let mut var_b1 = NativeSkinBounds::default();
    let mut var_b2 = NativeSkinBounds::default();
    let var_job1 = NativeSkinJob {
        vertex_count: N as u32,
        flags: SKIN_FLAG_IS_SKINNED
            | SKIN_FLAG_VARIABLE_WEIGHTS
            | SKIN_FLAG_SAME_NORMAL_MAT
            | SKIN_FLAG_COMPUTE_BOUNDS,
        max_bones: 5,
        bone_count: BONES as u32,
        src_positions: src_pos.as_ptr(),
        dst_positions: var_p1.as_mut_ptr(),
        src_normals: std::ptr::null(),
        dst_normals: std::ptr::null_mut(),
        src_tangents: std::ptr::null(),
        dst_tangents: std::ptr::null_mut(),
        fixed_weights: std::ptr::null(),
        var_counts: counts.as_ptr(),
        var_counts_len: N as u32,
        var_influences_len: influences.len() as u32,
        var_offsets: offsets.as_ptr(),
        var_influences: influences.as_ptr(),
        matrices: mats.as_ptr(),
        normal_matrices: mats.as_ptr(),
        fallback,
        normal_fallback: fallback,
        blend_terms: std::ptr::null(),
        blend_term_count: 0,
        _pad: 0,
        out_bounds: &mut var_b1,
    };
    let mut var_job2 = var_job1;
    var_job2.dst_positions = var_p2.as_mut_ptr();
    var_job2.out_bounds = &mut var_b2;
    let jobs = [var_job1, var_job2];
    unsafe { skinning::skin_batch(&jobs) };
    for i in 0..N {
        assert_eq!(vec3_hex(var_p1[i]), vec3_hex(var_p2[i]));
    }
    assert_eq!(vec3_hex(var_b1.min), vec3_hex(var_b2.min));
    assert_eq!(vec3_hex(var_b1.max), vec3_hex(var_b2.max));

    // TransformVertices (`BakeMesh` path) matches scalar and parallel == single-thread.
    let bake_mat = mats[0];
    let mut tp_par = vec![[0.0f32; 3]; N];
    let mut tn_par = vec![[0.0f32; 3]; N];
    let mut tt_par = vec![[0.0f32; 4]; N];
    let mut tb_par = NativeSkinBounds::default();
    let mut tp_seq = vec![[0.0f32; 3]; N];
    let mut tn_seq = vec![[0.0f32; 3]; N];
    let mut tt_seq = vec![[0.0f32; 4]; N];
    let mut tb_seq = NativeSkinBounds::default();
    unsafe {
        skinning::transform_vertices(
            N as u32,
            &bake_mat,
            src_pos.as_ptr(),
            tp_par.as_mut_ptr(),
            src_norm.as_ptr(),
            tn_par.as_mut_ptr(),
            src_tan.as_ptr(),
            tt_par.as_mut_ptr(),
            &mut tb_par,
            false,
        );
        skinning::transform_vertices(
            N as u32,
            &bake_mat,
            src_pos.as_ptr(),
            tp_seq.as_mut_ptr(),
            src_norm.as_ptr(),
            tn_seq.as_mut_ptr(),
            src_tan.as_ptr(),
            tt_seq.as_mut_ptr(),
            &mut tb_seq,
            true,
        );
    }
    for i in 0..N {
        assert_eq!(vec3_hex(tp_par[i]), vec3_hex(tp_seq[i]));
        assert_eq!(vec3_hex(tn_par[i]), vec3_hex(tn_seq[i]));
        assert_eq!(quat_hex(tt_par[i]), quat_hex(tt_seq[i]));
    }
    assert_eq!(vec3_hex(tb_par.min), vec3_hex(tb_seq.min));
    assert_eq!(vec3_hex(tb_par.max), vec3_hex(tb_seq.max));
}

#[test]
fn cull_shadow_split_swept_hull_point_sphere_spot_obb_and_lightmapped_bvh_parity() {
    use crate::culling::{
        NativePlane, ShadowCasterBoundsParams, ShadowSplitCullParams, compute_shadow_caster_bounds,
        cull_shadow_split,
    };
    use crate::render_world::{
        NativeLodParams, RENDERER_FLAG_ACTIVE, RENDERER_FLAG_LIGHTMAPPED,
        RENDERER_FLAG_MESH_LIKE_SHADOW, RENDERER_FLAG_TRUSTS_BOUNDS,
        RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS, RenderWorld, SHADOW_CASTING_ON,
    };
    use std::f32::consts::FRAC_PI_4;

    let mut rw = RenderWorld::default();
    let mut headers = Vec::new();
    let base_flags = RENDERER_FLAG_ACTIVE
        | RENDERER_FLAG_TRUSTS_BOUNDS
        | RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS
        | RENDERER_FLAG_MESH_LIKE_SHADOW;

    // Helper: create a static-bounds renderer with custom rotation and local extents.
    let mut add_box = |pos: [f32; 3], rot: [f32; 4], le: [f32; 3], extra_flags: u32| -> u32 {
        let h = hierarchy::create_root(false, (headers.len() + 1) as i32, 1);
        headers.push(h);
        unsafe {
            *(*h).local_pos = pos;
            *(*h).local_rot = rot;
            *(*h).local_scale = [1.0, 1.0, 1.0];
            hierarchy::mark_subtree_dirty(&mut *h, 0, true);
        }
        rw.renderers.add(
            base_flags | extra_flags,
            0,
            SHADOW_CASTING_ON,
            1,
            0,
            -1,
            0,
            0,
            h,
            0,
            [0.0, 0.0, 0.0],
            le,
            [0.0; 3],
            [0.0; 3],
        )
    };

    let id_q = [0.0, 0.0, 0.0, 1.0];
    // 45° around Y axis: local beam (extents [5, 0.5, 0.1]) at (0, 0, 5) has world AABB
    // extents ~(3.606, 0.5, 3.606), reaching x = +3.606, z = +1.394..+8.606.
    // Its corner closest to (x = 4, z = 8) along (-1, 0, -1) is far from the diagonal!
    // Specifically, rotated by +45° around Y:
    //   local +X maps to (+0.707, 0, -0.707) -> beam runs from (-3.54, 0, +8.54) to (+3.54, 0, +1.46).
    //   Plane `x + z >= 10` (normal (+0.707, 0, +0.707), d = -7.071):
    //   - World AABB max corner (+3.61, 0.5, +8.61) has (x + z)*0.707 = 8.64 > 7.071 -> PASSES AABB test!
    //   - True OBB projection onto (+0.707, 0, +0.707):
    //     center = (0, 0, 5) -> dot = 3.536
    //     axis_x = (+3.536, 0, -3.536) -> |n·axis_x| = 0
    //     axis_z = (+0.071, 0, +0.071) -> |n·axis_z| = 0.100
    //     max dot = 3.636 < 7.071 -> STRICTLY OUTSIDE plane -> CULLED by OBB test!
    let rot_y45 = [0.0, (FRAC_PI_4 * 0.5).sin(), 0.0, (FRAC_PI_4 * 0.5).cos()];

    // Slot 0: inside split, inside hull, inside point range, non-lightmapped.
    let s_in_all = add_box([2.0, 0.0, 9.0], id_q, [0.5, 0.5, 0.5], 0);
    // Slot 1: inside split, inside hull, inside point range, LIGHTMAPPED.
    let s_lightmapped = add_box(
        [2.0, 0.0, 9.0],
        id_q,
        [0.5, 0.5, 0.5],
        RENDERER_FLAG_LIGHTMAPPED,
    );
    // Slot 2: inside split, OUTSIDE swept view-frustum hull (x = -20).
    let s_outside_hull = add_box([-20.0, 0.0, 9.0], id_q, [0.5, 0.5, 0.5], 0);
    // Slot 3: inside split & hull, OUTSIDE point light range sphere (corner at (6, 6, 9), dist > 6 from (0,0,9)).
    let s_outside_sphere = add_box([6.0, 6.0, 9.0], id_q, [0.5, 0.5, 0.5], 0);
    // Slot 4: 45° rotated beam whose world AABB crosses `x + z >= 10` but whose OBB does NOT.
    let s_obb_miss = add_box([0.0, 0.0, 5.0], rot_y45, [5.0, 0.5, 0.1], 0);
    // Slot 5: 45° rotated beam shifted to (5, 0, 5) whose OBB DOES cross `x + z >= 10`.
    let s_obb_hit = add_box([5.0, 0.0, 5.0], rot_y45, [5.0, 0.5, 0.1], 0);
    // Slot 6: isolated lightmapped caster far from the padding grid for compute_shadow_caster_bounds.
    let _s_isolated_lm = add_box(
        [500.0, 500.0, 500.0],
        id_q,
        [0.5, 0.5, 0.5],
        RENDERER_FLAG_LIGHTMAPPED,
    );

    // Pad past BVH_THRESHOLD (512) so both BVH+SIMD and brute-force linear paths are exercised.
    for i in 0..560 {
        let fx = ((i * 29) % 80) as f32 - 40.0;
        let fz = ((i * 41) % 60) as f32 - 10.0;
        let lm = if i % 2 == 0 {
            RENDERER_FLAG_LIGHTMAPPED
        } else {
            0
        };
        add_box([fx, 0.0, fz], id_q, [0.4, 0.4, 0.4], lm);
    }

    let inv_sqrt2 = std::f32::consts::FRAC_1_SQRT_2;
    let mut split_planes = [NativePlane::default(); 10];
    // Split plane 0: x + z >= 10 (tests OBB vs AABB) for spot test, or wide box for hull/point test.
    split_planes[0] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: 1.0,
        distance: 20.0, // z >= -20
    };
    let mut hull_planes = [NativePlane::default(); 18];
    hull_planes[0] = NativePlane {
        nx: 1.0,
        ny: 0.0,
        nz: 0.0,
        distance: 10.0, // x >= -10 (culls s_outside_hull at x = -20)
    };

    let base_params = ShadowSplitCullParams {
        camera_culling_mask: u32::MAX,
        filter_layer_mask: u32::MAX,
        filter_rendering_layer_mask: u32::MAX,
        sorting_layer_min: i16::MIN,
        sorting_layer_max: i16::MAX,
        all_sorting_layers: 1,
        exclude_motion_object: 0,
        lod: NativeLodParams::default(),
        rendering_measured: 1,
        split_excluded: 0,
        plane_count: 1,
        planes: split_planes,
        check_cascade: 0,
        cascade_split: 0,
        cascade_exclusion_mask: 0,
        cascade_right: [1.0, 0.0, 0.0],
        cascade_up: [0.0, 1.0, 0.0],
        cascade_along: [0.0, 0.0, 1.0],
        shadow_frustum: [NativePlane::default(); 6],
        cascade_spheres: [[0.0; 4]; 4],
        cascade_projected: [[0.0; 3]; 4],
        cascade_blend: [1.0; 4],
        effective_layer_distances: [0.0; 32],
        has_layer_distances: 0,
        layer_cull_spherical: 0,
        cam_pos: [0.0; 3],
        cam_forward: [0.0, 0.0, 1.0],
        frame_count: 1,
        mark_visible: 0,
        transform_measured: 1,
        bounds_measured: 1,
        force_brute_force: 0,
        hull_plane_count: 1,
        hull_planes,
        is_point: 1,
        is_spot: 0,
        light_pos: [0.0, 0.0, 9.0],
        range_sq: 36.0, // radius 6 around (0, 0, 9)
        exclude_lightmapped: 1,
        scene_culling_mask: u64::MAX,
    };

    let mut vis_bvh = vec![0u32; 600];
    let mut vis_lin = vec![0u32; 600];
    let mut dummy = vec![0u32; 600];

    // 1. Point light + swept hull + exclude_lightmapped: BVH == Linear bit-for-bit.
    let c_bvh = cull_shadow_split(&mut rw, &base_params, &mut vis_bvh, &mut dummy);
    let mut lin_params = base_params;
    lin_params.force_brute_force = 1;
    let c_lin = cull_shadow_split(&mut rw, &lin_params, &mut vis_lin, &mut dummy);
    assert_eq!(c_bvh.visible_count, c_lin.visible_count);
    let bvh_slice = &vis_bvh[..c_bvh.visible_count as usize];
    assert_eq!(bvh_slice, &vis_lin[..c_lin.visible_count as usize]);
    assert!(bvh_slice.contains(&s_in_all));
    assert!(!bvh_slice.contains(&s_lightmapped));
    assert!(!bvh_slice.contains(&s_outside_hull));
    assert!(!bvh_slice.contains(&s_outside_sphere));

    // Control: exclude_lightmapped = 0 includes s_lightmapped.
    let mut keep_lm = base_params;
    keep_lm.exclude_lightmapped = 0;
    let c_lm = cull_shadow_split(&mut rw, &keep_lm, &mut vis_bvh, &mut dummy);
    assert!(vis_bvh[..c_lm.visible_count as usize].contains(&s_lightmapped));

    // Control: unmeasured (rendering_measured = 0) bypasses hull/sphere/lightmap culling.
    let mut unmeasured = base_params;
    unmeasured.rendering_measured = 0;
    let c_unm = cull_shadow_split(&mut rw, &unmeasured, &mut vis_bvh, &mut dummy);
    let unm_slice = &vis_bvh[..c_unm.visible_count as usize];
    assert!(unm_slice.contains(&s_lightmapped));
    assert!(unm_slice.contains(&s_outside_hull));
    assert!(unm_slice.contains(&s_outside_sphere));

    // 2. Spot light OBB test vs AABB-only control (BVH == Linear).
    let mut spot_planes = [NativePlane::default(); 10];
    spot_planes[0] = NativePlane {
        nx: inv_sqrt2,
        ny: 0.0,
        nz: inv_sqrt2,
        distance: -10.0 * inv_sqrt2, // x + z >= 10
    };
    let mut spot_params = base_params;
    spot_params.plane_count = 1;
    spot_params.planes = spot_planes;
    spot_params.hull_plane_count = 0;
    spot_params.is_point = 0;
    spot_params.is_spot = 1;
    spot_params.exclude_lightmapped = 0;

    let c_spot_bvh = cull_shadow_split(&mut rw, &spot_params, &mut vis_bvh, &mut dummy);
    let mut spot_lin = spot_params;
    spot_lin.force_brute_force = 1;
    let c_spot_lin = cull_shadow_split(&mut rw, &spot_lin, &mut vis_lin, &mut dummy);
    assert_eq!(c_spot_bvh.visible_count, c_spot_lin.visible_count);
    let spot_slice = &vis_bvh[..c_spot_bvh.visible_count as usize];
    assert_eq!(spot_slice, &vis_lin[..c_spot_lin.visible_count as usize]);
    assert!(
        !spot_slice.contains(&s_obb_miss),
        "rotated beam whose world AABB overlaps plane but OBB does not should be culled"
    );
    assert!(
        spot_slice.contains(&s_obb_hit),
        "rotated beam whose OBB crosses plane must remain visible"
    );

    // Control: with is_spot = 0 (AABB-only), s_obb_miss passes because its inflated world AABB crosses the plane.
    let mut aabb_only = spot_params;
    aabb_only.is_spot = 0;
    let c_aabb = cull_shadow_split(&mut rw, &aabb_only, &mut vis_bvh, &mut dummy);
    assert!(vis_bvh[..c_aabb.visible_count as usize].contains(&s_obb_miss));

    // 3. compute_shadow_caster_bounds: exclude_lightmapped and hull_plane_count = 0 (useViewFrustum = false).
    // Only `_s_isolated_lm` lies inside range_sq around (500, 500, 500).
    let mut bounds_params = ShadowCasterBoundsParams {
        camera_culling_mask: u32::MAX,
        light_culling_mask: u32::MAX,
        lod: NativeLodParams::default(),
        is_point: 1,
        light_pos: [500.0, 500.0, 500.0],
        range_sq: 1.0,
        volume_plane_count: 0,
        volume_planes: [NativePlane::default(); 5],
        hull_plane_count: 0,
        hull_planes: [NativePlane::default(); 18],
        effective_layer_distances: [0.0; 32],
        check_layer_distance: 0,
        layer_cull_spherical: 0,
        cam_pos: [0.0; 3],
        cam_forward: [0.0, 0.0, 1.0],
        transform_measured: 1,
        bounds_measured: 1,
        exclude_lightmapped: 1,
        scene_culling_mask: u64::MAX,
    };
    assert!(compute_shadow_caster_bounds(&mut rw, &bounds_params).is_none());
    bounds_params.exclude_lightmapped = 0;
    assert!(compute_shadow_caster_bounds(&mut rw, &bounds_params).is_some());

    // 4. Split-planes-first BVH leaf culling parity vs brute-force:
    //    - Control A: caster inside swept hull planes (`x >= -10`) but outside split planes (`z >= 2`).
    //    - Control B: caster inside split planes (`z >= 2`) but outside swept hull planes (`x >= -10`).
    let mut split_and_hull = base_params;
    split_and_hull.is_point = 0;
    split_and_hull.is_spot = 0;
    split_and_hull.exclude_lightmapped = 0;
    split_and_hull.plane_count = 2;
    split_and_hull.planes[0] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: 1.0,
        distance: -2.0, // z >= 2
    };
    split_and_hull.planes[1] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: -1.0,
        distance: 15.0, // z <= 15
    };
    split_and_hull.hull_plane_count = 2;
    split_and_hull.hull_planes[0] = NativePlane {
        nx: 1.0,
        ny: 0.0,
        nz: 0.0,
        distance: 10.0, // x >= -10
    };
    split_and_hull.hull_planes[1] = NativePlane {
        nx: -1.0,
        ny: 0.0,
        nz: 0.0,
        distance: 10.0, // x <= 10
    };
    let c_sh_bvh = cull_shadow_split(&mut rw, &split_and_hull, &mut vis_bvh, &mut dummy);
    let mut sh_lin = split_and_hull;
    sh_lin.force_brute_force = 1;
    let c_sh_lin = cull_shadow_split(&mut rw, &sh_lin, &mut vis_lin, &mut dummy);
    assert_eq!(c_sh_bvh.visible_count, c_sh_lin.visible_count);
    assert_eq!(
        &vis_bvh[..c_sh_bvh.visible_count as usize],
        &vis_lin[..c_sh_lin.visible_count as usize]
    );
    let sh_slice = &vis_bvh[..c_sh_bvh.visible_count as usize];
    assert!(sh_slice.contains(&s_in_all));
    assert!(!sh_slice.contains(&s_outside_hull));
    // Control: removing the z >= 2 split plane admits renderers with z < 2 that were inside hull.
    let mut hull_only = split_and_hull;
    hull_only.plane_count = 0;
    let c_hull_only = cull_shadow_split(&mut rw, &hull_only, &mut vis_bvh, &mut dummy);
    assert!(c_hull_only.visible_count > c_sh_bvh.visible_count);

    // 5. Active-plane-mask `compute_shadow_caster_bounds` parity vs brute-force (nested BVH nodes)
    //    plus all-outside control returning None.
    let mut bvh_bounds = bounds_params;
    bvh_bounds.is_point = 0;
    bvh_bounds.exclude_lightmapped = 0;
    bvh_bounds.volume_plane_count = 2;
    bvh_bounds.volume_planes[0] = NativePlane {
        nx: 1.0,
        ny: 0.0,
        nz: 0.0,
        distance: 5.0, // x >= -5
    };
    bvh_bounds.volume_planes[1] = NativePlane {
        nx: -1.0,
        ny: 0.0,
        nz: 0.0,
        distance: 5.0, // x <= 5
    };
    bvh_bounds.hull_plane_count = 2;
    bvh_bounds.hull_planes[0] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: 1.0,
        distance: 0.0, // z >= 0
    };
    bvh_bounds.hull_planes[1] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: -1.0,
        distance: 20.0, // z <= 20
    };
    assert!(rw.renderers.bvh.is_built());
    let bvh_res =
        compute_shadow_caster_bounds(&mut rw, &bvh_bounds).expect("expected casters in box");
    // Brute-force control: clear BVH nodes temporarily via a copy? Instead compare against manual
    // union of all slots matching the same volume+hull planes.
    let mut exp_min = [f32::INFINITY; 3];
    let mut exp_max = [f32::NEG_INFINITY; 3];
    for s in 0..rw.renderers.slot_count() {
        let cx = rw.renderers.world_cx[s];
        let cy = rw.renderers.world_cy[s];
        let cz = rw.renderers.world_cz[s];
        let ex = rw.renderers.world_ex[s];
        let ey = rw.renderers.world_ey[s];
        let ez = rw.renderers.world_ez[s];
        if cx + ex >= -5.0 && -cx + ex >= -5.0 && cz + ez >= 0.0 && -cz + ez >= -20.0 {
            exp_min[0] = exp_min[0].min(cx - ex);
            exp_min[1] = exp_min[1].min(cy - ey);
            exp_min[2] = exp_min[2].min(cz - ez);
            exp_max[0] = exp_max[0].max(cx + ex);
            exp_max[1] = exp_max[1].max(cy + ey);
            exp_max[2] = exp_max[2].max(cz + ez);
        }
    }
    let exp_c = [
        (exp_min[0] + exp_max[0]) * 0.5,
        (exp_min[1] + exp_max[1]) * 0.5,
        (exp_min[2] + exp_max[2]) * 0.5,
    ];
    let exp_e = [
        (exp_max[0] - exp_min[0]) * 0.5,
        (exp_max[1] - exp_min[1]) * 0.5,
        (exp_max[2] - exp_min[2]) * 0.5,
    ];
    for a in 0..3 {
        assert!(
            (bvh_res.0[a] - exp_c[a]).abs() < 1e-4,
            "center[{a}] mismatch"
        );
        assert!(
            (bvh_res.1[a] - exp_e[a]).abs() < 1e-4,
            "extents[{a}] mismatch"
        );
    }
    // Control: disjoint planes exclude all casters -> None.
    let mut empty_bounds = bvh_bounds;
    empty_bounds.volume_planes[0] = NativePlane {
        nx: 1.0,
        ny: 0.0,
        nz: 0.0,
        distance: -9999.0, // x >= 9999
    };
    assert!(compute_shadow_caster_bounds(&mut rw, &empty_bounds).is_none());

    for h in headers {
        unsafe { hierarchy::destroy_header(h) };
    }
}

#[test]
fn scene_culling_mask_filters_linear_and_bvh_and_builtin() {
    use crate::culling::*;
    use crate::render_world::*;

    let mut rw = RenderWorld::default();
    let mut headers = Vec::new();
    let stage_mask: u64 = 1u64 << 0;
    let main_mask: u64 = 0xE000_0000_0000_0000u64;
    let main_excluding: u64 = 1u64 << 62;
    let base_flags = RENDERER_FLAG_ALIVE
        | RENDERER_FLAG_ACTIVE
        | RENDERER_FLAG_TRUSTS_BOUNDS
        | RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS
        | RENDERER_FLAG_MESH_LIKE_SHADOW;

    // Populate > BVH_THRESHOLD (512) renderers so BVH is built; put 3 in stage_mask and the rest in main_mask.
    let n = 600usize;
    let mut stage_slots = Vec::new();
    for i in 0..n {
        let h = hierarchy::create_root(false, (i + 1) as i32, 1);
        headers.push(h);
        unsafe {
            *(*h).local_pos = [(i as f32 % 10.0) - 5.0, 0.0, 5.0 + (i as f32) * 0.01];
            hierarchy::mark_subtree_dirty(&mut *h, 0, true);
        }
        let s = rw.renderers.add(
            base_flags,
            0,
            SHADOW_CASTING_ON,
            1,
            0,
            -1,
            0,
            -1,
            h,
            0,
            [0.0; 3],
            [0.5; 3],
            [0.0; 3],
            [0.0; 3],
        );
        if i < 3 {
            rw.renderers.set_scene_culling_mask(s, stage_mask);
            stage_slots.push(s);
        } else {
            rw.renderers.set_scene_culling_mask(s, main_mask);
        }
    }

    let mut planes = [NativePlane::default(); 10];
    planes[0] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: 1.0,
        distance: 100.0,
    };
    let mut srp = SrpCullParams {
        culling_mask: u32::MAX,
        plane_count: 1,
        planes,
        lod: NativeLodParams::default(),
        frame_count: 1,
        mark_visible: 0,
        transform_measured: 1,
        bounds_measured: 1,
        force_brute_force: 0,
        scene_culling_mask: stage_mask,
    };
    let mut vis_bvh = vec![0u32; n];
    let mut vis_lin = vec![0u32; n];
    let mut d1 = vec![0u32; n];
    let mut d2 = vec![0u32; n];
    let mut d3 = vec![0u32; n];
    let c_bvh = cull_camera_srp(&mut rw, &srp, &mut vis_bvh, &mut d1, &mut d2, &mut d3);
    assert!(rw.renderers.bvh.is_built(), "expected BVH to be built");
    srp.force_brute_force = 1;
    let c_lin = cull_camera_srp(&mut rw, &srp, &mut vis_lin, &mut d1, &mut d2, &mut d3);
    assert_eq!(c_bvh.visible_count, 3);
    assert_eq!(c_lin.visible_count, 3);
    assert_eq!(&vis_bvh[..3], stage_slots.as_slice());
    assert_eq!(&vis_lin[..3], stage_slots.as_slice());

    // In-context combined mask sees both stage and main renderers; hiding one main renderer
    // (clearing MainStageExcluding) removes only that renderer from Built-in Scene View culling.
    let hidden_slot = 10u32;
    rw.renderers
        .set_scene_culling_mask(hidden_slot, main_mask & !main_excluding);
    let mut vp = math::MAT4_IDENTITY;
    vp[0] = 1.0 / 50.0;
    vp[5] = 1.0 / 50.0;
    vp[10] = 1.0 / 50.0;
    let mut bi = BuiltinCullParams {
        vp_matrix: vp,
        culling_mask: u32::MAX,
        cam_pos: [0.0; 3],
        cam_forward: [0.0, 0.0, 1.0],
        layer_distances: [0.0; 32],
        has_layer_distances: 0,
        layer_cull_spherical: 0,
        rendering_measured: 1,
        lod: NativeLodParams::default(),
        frame_count: 2,
        mark_visible: 0,
        include_untrusted: 1,
        transform_measured: 1,
        bounds_measured: 1,
        force_brute_force: 0,
        scene_culling_mask: stage_mask | main_excluding,
    };
    let cb_combined = cull_camera_builtin(&mut rw, &bi, &mut vis_bvh, &mut d1);
    assert_eq!(cb_combined.visible_count as usize, n - 1);
    assert!(
        !vis_bvh[..cb_combined.visible_count as usize]
            .iter()
            .any(|&s| (s & !BUILTIN_VISIBLE_IN_VIEW_BIT) == hidden_slot)
    );

    // Control: isolated stage mask returns only the 3 stage renderers in Built-in culling too.
    bi.scene_culling_mask = stage_mask;
    let cb_iso = cull_camera_builtin(&mut rw, &bi, &mut vis_bvh, &mut d1);
    assert_eq!(cb_iso.visible_count, 3);
    let iso_slots: Vec<u32> = vis_bvh[..3]
        .iter()
        .map(|&s| s & !BUILTIN_VISIBLE_IN_VIEW_BIT)
        .collect();
    assert_eq!(iso_slots, stage_slots);

    // Shadow culling and shadow-caster bounds must also enforce scene_culling_mask, including
    // BVH empty-bounds side-list entries (regression control for side-list leakage).
    let h_empty = hierarchy::create_root(false, 9999, 1);
    headers.push(h_empty);
    unsafe {
        *(*h_empty).local_pos = [500.0, 0.0, 5.0];
        hierarchy::mark_subtree_dirty(&mut *h_empty, 0, true);
    }
    let s_empty_main = rw.renderers.add(
        base_flags,
        0,
        SHADOW_CASTING_ON,
        1,
        0,
        -1,
        0,
        -1,
        h_empty,
        0,
        [0.0; 3],
        [0.0; 3], // zero extents -> routed to BVH empty_slots side list
        [0.0; 3],
        [0.0; 3],
    );
    rw.renderers.set_scene_culling_mask(s_empty_main, main_mask);

    let mut split_params = ShadowSplitCullParams {
        camera_culling_mask: u32::MAX,
        filter_layer_mask: u32::MAX,
        filter_rendering_layer_mask: u32::MAX,
        sorting_layer_min: i16::MIN,
        sorting_layer_max: i16::MAX,
        all_sorting_layers: 1,
        exclude_motion_object: 0,
        lod: NativeLodParams::default(),
        rendering_measured: 1,
        split_excluded: 0,
        plane_count: 1,
        planes: [NativePlane::default(); 10],
        check_cascade: 0,
        cascade_split: 0,
        cascade_exclusion_mask: 0,
        cascade_right: [1.0, 0.0, 0.0],
        cascade_up: [0.0, 1.0, 0.0],
        cascade_along: [0.0, 0.0, 1.0],
        shadow_frustum: [NativePlane::default(); 6],
        cascade_spheres: [[0.0; 4]; 4],
        cascade_projected: [[0.0; 3]; 4],
        cascade_blend: [1.0; 4],
        effective_layer_distances: [0.0; 32],
        has_layer_distances: 0,
        layer_cull_spherical: 0,
        cam_pos: [0.0; 3],
        cam_forward: [0.0, 0.0, 1.0],
        frame_count: 3,
        mark_visible: 0,
        transform_measured: 1,
        bounds_measured: 1,
        force_brute_force: 0,
        hull_plane_count: 0,
        hull_planes: [NativePlane::default(); 18],
        is_point: 0,
        is_spot: 0,
        light_pos: [0.0; 3],
        range_sq: 0.0,
        exclude_lightmapped: 0,
        scene_culling_mask: stage_mask,
    };
    split_params.planes[0] = planes[0];
    let mut vis_sh_bvh = vec![0u32; n + 4];
    let mut vis_sh_lin = vec![0u32; n + 4];
    let mut sh_dummy = vec![0u32; n + 4];
    let sh_bvh = cull_shadow_split(&mut rw, &split_params, &mut vis_sh_bvh, &mut sh_dummy);
    split_params.force_brute_force = 1;
    let sh_lin = cull_shadow_split(&mut rw, &split_params, &mut vis_sh_lin, &mut sh_dummy);
    assert_eq!(sh_bvh.visible_count, 3);
    assert_eq!(sh_lin.visible_count, 3);
    assert_eq!(&vis_sh_bvh[..3], stage_slots.as_slice());
    assert_eq!(&vis_sh_lin[..3], stage_slots.as_slice());

    let mut bounds_params = ShadowCasterBoundsParams {
        camera_culling_mask: u32::MAX,
        light_culling_mask: u32::MAX,
        lod: NativeLodParams::default(),
        is_point: 0,
        light_pos: [0.0; 3],
        range_sq: 0.0,
        volume_plane_count: 1,
        volume_planes: [NativePlane::default(); 5],
        hull_plane_count: 0,
        hull_planes: [NativePlane::default(); 18],
        effective_layer_distances: [0.0; 32],
        check_layer_distance: 0,
        layer_cull_spherical: 0,
        cam_pos: [0.0; 3],
        cam_forward: [0.0, 0.0, 1.0],
        transform_measured: 1,
        bounds_measured: 1,
        exclude_lightmapped: 0,
        scene_culling_mask: stage_mask,
    };
    bounds_params.volume_planes[0] = planes[0];
    let (bc, be) = compute_shadow_caster_bounds(&mut rw, &bounds_params)
        .expect("stage shadow casters should produce bounds");
    // Stage slots 0..3 sit at x in [-5, -3]; main-scene empty-extent side-list slot sits at x=500.
    assert!(
        bc[0] + be[0] < 10.0,
        "main-scene empty-bounds side-list renderer leaked into stage shadow bounds: c={bc:?} e={be:?}"
    );

    let mut bi_sh = BuiltinShadowCullParams {
        camera_culling_mask: u32::MAX,
        light_culling_mask: u32::MAX,
        lod: NativeLodParams::default(),
        is_directional: 1,
        light_pos: [0.0; 3],
        range_sq: 0.0,
        plane_count: 1,
        swept_planes: [NativePlane::default(); 6],
        effective_layer_distances: [0.0; 32],
        has_layer_distances: 0,
        layer_cull_spherical: 0,
        rendering_measured: 1,
        cam_pos: [0.0; 3],
        cam_forward: [0.0, 0.0, 1.0],
        frame_count: 4,
        transform_measured: 1,
        bounds_measured: 1,
        scene_culling_mask: stage_mask,
    };
    bi_sh.swept_planes[0] = planes[0];
    let mut bi_sh_vis = vec![0u32; n + 4];
    let bi_sh_count = cull_builtin_shadow_casters(&mut rw, &bi_sh, &mut bi_sh_vis, &mut sh_dummy);
    assert_eq!(bi_sh_count.visible_count, 3);
    let bi_sh_slots: Vec<u32> = bi_sh_vis[..3]
        .iter()
        .map(|&s| s & !BUILTIN_VISIBLE_IN_VIEW_BIT)
        .collect();
    assert_eq!(bi_sh_slots, stage_slots);

    for h in headers {
        unsafe { hierarchy::destroy_header(h) };
    }
}

#[test]
fn srp_culling_keeps_untrusted_bounds_renderers_in_both_linear_and_bvh_paths() {
    use crate::culling::{NativePlane, SrpCullParams, cull_camera_srp};
    use crate::render_world::{
        NativeLodParams, RENDERER_FLAG_ACTIVE, RENDERER_FLAG_ALIVE, RENDERER_FLAG_TRUSTS_BOUNDS,
        RENDERER_FLAG_VISIBLE, RenderWorld, SHADOW_CASTING_ON,
    };

    let mut rw = RenderWorld::default();
    let trusted_flags = RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE | RENDERER_FLAG_TRUSTS_BOUNDS;
    let untrusted_flags = RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE;

    // Populate > 512 renderers so BVH builds, placing all filler renderers far outside the frustum.
    let mut headers = Vec::new();
    for i in 0..520 {
        let h = hierarchy::create_root(false, 2000 + i as i32, 1);
        headers.push(h);
        unsafe {
            *(*h).local_pos = [0.0, 0.0, -500.0 - i as f32];
            hierarchy::mark_subtree_dirty(&mut *h, 0, true);
        }
        rw.renderers.add(
            trusted_flags,
            0,
            SHADOW_CASTING_ON,
            1,
            0,
            -1,
            0,
            -1,
            h,
            0,
            [0.0; 3],
            [0.5; 3],
            [0.0; 3],
            [0.5; 3],
        );
    }

    let mut add_probe =
        |rw: &mut RenderWorld, id: i32, flags: u32, layer: u8, pos: [f32; 3]| -> u32 {
            let h = hierarchy::create_root(false, id, 1);
            headers.push(h);
            unsafe {
                *(*h).local_pos = pos;
                hierarchy::mark_subtree_dirty(&mut *h, 0, true);
            }
            rw.renderers.add(
                flags,
                layer,
                SHADOW_CASTING_ON,
                1,
                0,
                -1,
                0,
                -1,
                h,
                0,
                [0.0; 3],
                [0.5; 3],
                [0.0; 3],
                [0.5; 3],
            )
        };

    let untrusted_out = add_probe(&mut rw, 9001, untrusted_flags, 0, [0.0, 0.0, -50.0]);
    let untrusted_in = add_probe(&mut rw, 9002, untrusted_flags, 0, [0.0, 0.0, 5.0]);
    let trusted_out = add_probe(&mut rw, 9003, trusted_flags, 0, [0.0, 0.0, -50.0]);
    let untrusted_other_layer = add_probe(&mut rw, 9004, untrusted_flags, 3, [0.0, 0.0, -50.0]);

    // Single frustum plane: z >= 0 (normal +Z, distance 0).
    let mut planes = [NativePlane::default(); 10];
    planes[0] = NativePlane {
        nx: 0.0,
        ny: 0.0,
        nz: 1.0,
        distance: 0.0,
    };
    let n = rw.renderers.slot_count();
    let mut vis = vec![0u32; n];
    let mut newly = vec![0u32; n];
    let mut gpu_new = vec![0u32; n];
    let mut anchors = vec![0u32; n];

    for (frame, force_brute) in [(1, 0i32), (2, 1i32)] {
        // Reset visibility flags between BVH and linear passes to compare newly_visible identically.
        for f in &mut rw.renderers.flags {
            *f &= !RENDERER_FLAG_VISIBLE;
        }
        let params = SrpCullParams {
            culling_mask: 1u32 << 0,
            plane_count: 1,
            planes,
            lod: NativeLodParams::default(),
            frame_count: frame,
            mark_visible: 1,
            transform_measured: 1,
            bounds_measured: 1,
            force_brute_force: force_brute,
            scene_culling_mask: u64::MAX,
        };
        let c = cull_camera_srp(
            &mut rw,
            &params,
            &mut vis,
            &mut newly,
            &mut gpu_new,
            &mut anchors,
        );
        if force_brute == 0 {
            assert!(rw.renderers.bvh.is_built(), "expected BVH to be built");
        }
        let visible_slice = &vis[..c.visible_count as usize];
        let newly_slice = &newly[..c.newly_visible_count as usize];
        assert_eq!(visible_slice, &[untrusted_out, untrusted_in]);
        assert_eq!(newly_slice, &[untrusted_in]);
        assert!(!visible_slice.contains(&trusted_out));
        assert!(!visible_slice.contains(&untrusted_other_layer));
    }

    for h in headers {
        unsafe { hierarchy::destroy_header(h) };
    }
}
