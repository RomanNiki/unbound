//! SIMD-vectorized frustum, layer, LOD, distance, shadow-split, `CullingGroup`, light, and
//! reflection-probe culling over `RenderWorld` SoA tables and `RendererBvh`.

use crate::bvh::{BvhNode, is_empty_extents};
use crate::hierarchy::{self, NODE_FLAG_WORLD_DIRTY, TransformHierarchyHeader};
use crate::render_world::{
    NativeLodParams, RENDERER_FLAG_ACTIVE, RENDERER_FLAG_ALIVE, RENDERER_FLAG_DYNAMIC_BOUNDS,
    RENDERER_FLAG_FORCE_OFF, RENDERER_FLAG_GPU_DRIVEN, RENDERER_FLAG_LIGHTMAPPED,
    RENDERER_FLAG_MESH_LIKE_SHADOW, RENDERER_FLAG_MOTION_OBJECT, RENDERER_FLAG_NOTHING_TO_DRAW,
    RENDERER_FLAG_TRUSTS_BOUNDS, RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS, RENDERER_FLAG_VISIBLE,
    RENDERER_FLAG_WORLD_BOUNDS_OVERRIDE, RenderWorld, SHADOW_CASTING_OFF,
    SHADOW_CASTING_SHADOWS_ONLY,
};

/// Inward-facing plane `(nx, ny, nz, distance)` matching `UnityEngine.Plane` layout.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativePlane {
    pub nx: f32,
    pub ny: f32,
    pub nz: f32,
    pub distance: f32,
}

/// Precomputed plane SoA for up to 18 planes (camera frustum = 6, SRP = <=10, shadow hull = <=18).
#[derive(Clone, Copy)]
struct PlaneSet<const N: usize> {
    count: usize,
    nx: [f32; N],
    ny: [f32; N],
    nz: [f32; N],
    d: [f32; N],
    ax: [f32; N],
    ay: [f32; N],
    az: [f32; N],
}

impl<const N: usize> PlaneSet<N> {
    fn from_planes(planes: &[NativePlane]) -> Self {
        let count = planes.len().min(N);
        let mut set = Self {
            count,
            nx: [0.0; N],
            ny: [0.0; N],
            nz: [0.0; N],
            d: [0.0; N],
            ax: [0.0; N],
            ay: [0.0; N],
            az: [0.0; N],
        };
        for i in 0..count {
            let p = planes[i];
            set.nx[i] = p.nx;
            set.ny[i] = p.ny;
            set.nz[i] = p.nz;
            set.d[i] = p.distance;
            set.ax[i] = p.nx.abs();
            set.ay[i] = p.ny.abs();
            set.az[i] = p.nz.abs();
        }
        set
    }

    fn from_two_plane_slices(first: &[NativePlane], second: &[NativePlane]) -> Self {
        let n1 = first.len().min(N);
        let n2 = second.len().min(N - n1);
        let mut set = Self {
            count: n1 + n2,
            nx: [0.0; N],
            ny: [0.0; N],
            nz: [0.0; N],
            d: [0.0; N],
            ax: [0.0; N],
            ay: [0.0; N],
            az: [0.0; N],
        };
        for (i, &p) in first[..n1].iter().chain(second[..n2].iter()).enumerate() {
            set.nx[i] = p.nx;
            set.ny[i] = p.ny;
            set.nz[i] = p.nz;
            set.d[i] = p.distance;
            set.ax[i] = p.nx.abs();
            set.ay[i] = p.ny.abs();
            set.az[i] = p.nz.abs();
        }
        set
    }

    fn from_gribb_hartmann(m: &[f32; 16]) -> Self {
        // Column-major `m`: row `r`, col `c` is `m[c * 4 + r]`.
        let mut raw = [NativePlane::default(); 6];
        for i in 0..6 {
            let row = i / 2;
            let sign = if (i & 1) == 0 { 1.0f32 } else { -1.0f32 };
            raw[i] = NativePlane {
                nx: m[3] + sign * m[row],
                ny: m[7] + sign * m[4 + row],
                nz: m[11] + sign * m[8 + row],
                distance: m[15] + sign * m[12 + row],
            };
        }
        Self::from_planes(&raw)
    }

    /// Tests a conservative BVH node against active planes (bit `i` in `active_mask`).
    /// Returns `None` if completely outside any plane, or `Some(remaining_active_mask)` where
    /// bits for planes the node is strictly inside are cleared (frustum coherency).
    #[inline]
    fn test_bvh_node(&self, node: &BvhNode, active_mask: u32) -> Option<u32> {
        let mut next_mask = active_mask;
        let mut m = active_mask;
        while m != 0 {
            let i = m.trailing_zeros() as usize;
            m &= m - 1;
            let dist =
                ((self.nx[i] * node.cx + self.ny[i] * node.cy) + self.nz[i] * node.cz) + self.d[i];
            let radius = (self.ax[i] * node.ex + self.ay[i] * node.ey) + self.az[i] * node.ez;
            if dist + radius < 0.0 {
                return None;
            }
            if dist - radius >= 0.0 {
                next_mask &= !(1u32 << i);
            }
        }
        Some(next_mask)
    }

    /// Scalar exact plane test matching `SrpContext.InsidePlanes`:
    /// `Vector3.Dot(n, c) + plane.distance < -radius`.
    #[inline]
    fn inside_srp_scalar(&self, cx: f32, cy: f32, cz: f32, ex: f32, ey: f32, ez: f32) -> bool {
        for i in 0..self.count {
            let radius = (self.ax[i] * ex + self.ay[i] * ey) + self.az[i] * ez;
            let dist = ((self.nx[i] * cx + self.ny[i] * cy) + self.nz[i] * cz) + self.d[i];
            if dist < -radius {
                return false;
            }
        }
        true
    }

    /// Scalar exact plane test matching `FrameBuilder.InFrustum` / `SplitCullContext.Sees`:
    /// `distance + radius < 0.0`.
    #[inline]
    fn inside_plus_scalar(&self, cx: f32, cy: f32, cz: f32, ex: f32, ey: f32, ez: f32) -> bool {
        for i in 0..self.count {
            let dist = ((self.nx[i] * cx + self.ny[i] * cy) + self.nz[i] * cz) + self.d[i];
            let radius = (self.ax[i] * ex + self.ay[i] * ey) + self.az[i] * ez;
            if dist + radius < 0.0 {
                return false;
            }
        }
        true
    }

    /// Tests up to 8 contiguous AABBs in `cx[0..len]..ez[0..len]` against active planes using
    /// bit-identical SIMD (SSE2 4-wide / AVX2 8-wide / NEON 4-wide, no FMA) and returns a bitmask
    /// of surviving lanes (`bit k = 1` means lane `k` is inside all active planes).
    #[inline]
    #[allow(clippy::too_many_arguments)]
    fn test_leaf_simd(
        &self,
        cx: &[f32],
        cy: &[f32],
        cz: &[f32],
        ex: &[f32],
        ey: &[f32],
        ez: &[f32],
        active_mask: u32,
        use_plus_zero_cmp: bool,
    ) -> u32 {
        let len = cx.len();
        debug_assert!(len <= 8);
        if active_mask == 0 {
            return (1u32 << len) - 1;
        }

        #[cfg(target_arch = "x86_64")]
        {
            if len == 8 && is_x86_feature_detected!("avx2") {
                // SAFETY: AVX2 runtime-checked and `len == 8` guarantees valid 8-float slices.
                return unsafe {
                    self.test_leaf_avx2_8(cx, cy, cz, ex, ey, ez, active_mask, use_plus_zero_cmp)
                };
            }
            if len >= 4 {
                // SAFETY: SSE2 is baseline on x86_64 and `len >= 4`.
                let lo = unsafe {
                    self.test_leaf_sse2_4(
                        &cx[0..4],
                        &cy[0..4],
                        &cz[0..4],
                        &ex[0..4],
                        &ey[0..4],
                        &ez[0..4],
                        active_mask,
                        use_plus_zero_cmp,
                    )
                };
                if len == 8 {
                    let hi = unsafe {
                        self.test_leaf_sse2_4(
                            &cx[4..8],
                            &cy[4..8],
                            &cz[4..8],
                            &ex[4..8],
                            &ey[4..8],
                            &ez[4..8],
                            active_mask,
                            use_plus_zero_cmp,
                        )
                    };
                    return lo | (hi << 4);
                }
                let mut mask = lo;
                for lane in 4..len {
                    if self.test_lane_scalar(
                        cx[lane],
                        cy[lane],
                        cz[lane],
                        ex[lane],
                        ey[lane],
                        ez[lane],
                        active_mask,
                        use_plus_zero_cmp,
                    ) {
                        mask |= 1u32 << lane;
                    }
                }
                return mask;
            }
        }

        #[cfg(target_arch = "aarch64")]
        {
            if len >= 4 {
                // SAFETY: NEON is baseline on aarch64 and `len >= 4`.
                let lo = unsafe {
                    self.test_leaf_neon_4(
                        &cx[0..4],
                        &cy[0..4],
                        &cz[0..4],
                        &ex[0..4],
                        &ey[0..4],
                        &ez[0..4],
                        active_mask,
                        use_plus_zero_cmp,
                    )
                };
                if len == 8 {
                    let hi = unsafe {
                        self.test_leaf_neon_4(
                            &cx[4..8],
                            &cy[4..8],
                            &cz[4..8],
                            &ex[4..8],
                            &ey[4..8],
                            &ez[4..8],
                            active_mask,
                            use_plus_zero_cmp,
                        )
                    };
                    return lo | (hi << 4);
                }
                let mut mask = lo;
                for lane in 4..len {
                    if self.test_lane_scalar(
                        cx[lane],
                        cy[lane],
                        cz[lane],
                        ex[lane],
                        ey[lane],
                        ez[lane],
                        active_mask,
                        use_plus_zero_cmp,
                    ) {
                        mask |= 1u32 << lane;
                    }
                }
                return mask;
            }
        }

        let mut mask = 0u32;
        for lane in 0..len {
            if self.test_lane_scalar(
                cx[lane],
                cy[lane],
                cz[lane],
                ex[lane],
                ey[lane],
                ez[lane],
                active_mask,
                use_plus_zero_cmp,
            ) {
                mask |= 1u32 << lane;
            }
        }
        mask
    }

    #[inline]
    #[allow(clippy::too_many_arguments)]
    fn test_lane_scalar(
        &self,
        cx: f32,
        cy: f32,
        cz: f32,
        ex: f32,
        ey: f32,
        ez: f32,
        active_mask: u32,
        use_plus_zero_cmp: bool,
    ) -> bool {
        let mut m = active_mask;
        while m != 0 {
            let i = m.trailing_zeros() as usize;
            m &= m - 1;
            let dist = ((self.nx[i] * cx + self.ny[i] * cy) + self.nz[i] * cz) + self.d[i];
            let radius = (self.ax[i] * ex + self.ay[i] * ey) + self.az[i] * ez;
            let outside = if use_plus_zero_cmp {
                dist + radius < 0.0
            } else {
                dist < -radius
            };
            if outside {
                return false;
            }
        }
        true
    }

    #[cfg(target_arch = "x86_64")]
    #[inline]
    #[allow(clippy::too_many_arguments)]
    unsafe fn test_leaf_sse2_4(
        &self,
        cx: &[f32],
        cy: &[f32],
        cz: &[f32],
        ex: &[f32],
        ey: &[f32],
        ez: &[f32],
        active_mask: u32,
        use_plus_zero_cmp: bool,
    ) -> u32 {
        use std::arch::x86_64::*;
        unsafe {
            let vcx = _mm_loadu_ps(cx.as_ptr());
            let vcy = _mm_loadu_ps(cy.as_ptr());
            let vcz = _mm_loadu_ps(cz.as_ptr());
            let vex = _mm_loadu_ps(ex.as_ptr());
            let vey = _mm_loadu_ps(ey.as_ptr());
            let vez = _mm_loadu_ps(ez.as_ptr());
            let zero = _mm_setzero_ps();
            let neg_zero = _mm_set1_ps(-0.0f32);
            let mut outside_bits = 0u32;
            let mut m = active_mask;
            while m != 0 {
                let i = m.trailing_zeros() as usize;
                m &= m - 1;
                let dist = _mm_add_ps(
                    _mm_add_ps(
                        _mm_add_ps(
                            _mm_mul_ps(_mm_set1_ps(self.nx[i]), vcx),
                            _mm_mul_ps(_mm_set1_ps(self.ny[i]), vcy),
                        ),
                        _mm_mul_ps(_mm_set1_ps(self.nz[i]), vcz),
                    ),
                    _mm_set1_ps(self.d[i]),
                );
                let radius = _mm_add_ps(
                    _mm_add_ps(
                        _mm_mul_ps(_mm_set1_ps(self.ax[i]), vex),
                        _mm_mul_ps(_mm_set1_ps(self.ay[i]), vey),
                    ),
                    _mm_mul_ps(_mm_set1_ps(self.az[i]), vez),
                );
                let cmp = if use_plus_zero_cmp {
                    _mm_cmplt_ps(_mm_add_ps(dist, radius), zero)
                } else {
                    _mm_cmplt_ps(dist, _mm_xor_ps(radius, neg_zero))
                };
                outside_bits |= _mm_movemask_ps(cmp) as u32;
                if outside_bits == 0xF {
                    return 0;
                }
            }
            (!outside_bits) & 0xF
        }
    }

    #[cfg(target_arch = "x86_64")]
    #[target_feature(enable = "avx2")]
    #[allow(clippy::too_many_arguments)]
    unsafe fn test_leaf_avx2_8(
        &self,
        cx: &[f32],
        cy: &[f32],
        cz: &[f32],
        ex: &[f32],
        ey: &[f32],
        ez: &[f32],
        active_mask: u32,
        use_plus_zero_cmp: bool,
    ) -> u32 {
        use std::arch::x86_64::*;
        unsafe {
            let vcx = _mm256_loadu_ps(cx.as_ptr());
            let vcy = _mm256_loadu_ps(cy.as_ptr());
            let vcz = _mm256_loadu_ps(cz.as_ptr());
            let vex = _mm256_loadu_ps(ex.as_ptr());
            let vey = _mm256_loadu_ps(ey.as_ptr());
            let vez = _mm256_loadu_ps(ez.as_ptr());
            let zero = _mm256_setzero_ps();
            let neg_zero = _mm256_set1_ps(-0.0f32);
            let mut outside_bits = 0u32;
            let mut m = active_mask;
            while m != 0 {
                let i = m.trailing_zeros() as usize;
                m &= m - 1;
                let dist = _mm256_add_ps(
                    _mm256_add_ps(
                        _mm256_add_ps(
                            _mm256_mul_ps(_mm256_set1_ps(self.nx[i]), vcx),
                            _mm256_mul_ps(_mm256_set1_ps(self.ny[i]), vcy),
                        ),
                        _mm256_mul_ps(_mm256_set1_ps(self.nz[i]), vcz),
                    ),
                    _mm256_set1_ps(self.d[i]),
                );
                let radius = _mm256_add_ps(
                    _mm256_add_ps(
                        _mm256_mul_ps(_mm256_set1_ps(self.ax[i]), vex),
                        _mm256_mul_ps(_mm256_set1_ps(self.ay[i]), vey),
                    ),
                    _mm256_mul_ps(_mm256_set1_ps(self.az[i]), vez),
                );
                let cmp = if use_plus_zero_cmp {
                    _mm256_cmp_ps::<_CMP_LT_OQ>(_mm256_add_ps(dist, radius), zero)
                } else {
                    _mm256_cmp_ps::<_CMP_LT_OQ>(dist, _mm256_xor_ps(radius, neg_zero))
                };
                outside_bits |= _mm256_movemask_ps(cmp) as u32;
                if outside_bits == 0xFF {
                    return 0;
                }
            }
            (!outside_bits) & 0xFF
        }
    }

    #[cfg(target_arch = "aarch64")]
    #[inline]
    #[allow(clippy::too_many_arguments)]
    unsafe fn test_leaf_neon_4(
        &self,
        cx: &[f32],
        cy: &[f32],
        cz: &[f32],
        ex: &[f32],
        ey: &[f32],
        ez: &[f32],
        active_mask: u32,
        use_plus_zero_cmp: bool,
    ) -> u32 {
        use std::arch::aarch64::*;
        unsafe {
            let vcx = vld1q_f32(cx.as_ptr());
            let vcy = vld1q_f32(cy.as_ptr());
            let vcz = vld1q_f32(cz.as_ptr());
            let vex = vld1q_f32(ex.as_ptr());
            let vey = vld1q_f32(ey.as_ptr());
            let vez = vld1q_f32(ez.as_ptr());
            let zero = vdupq_n_f32(0.0);
            let mut outside_mask = vdupq_n_u32(0);
            let mut m = active_mask;
            while m != 0 {
                let i = m.trailing_zeros() as usize;
                m &= m - 1;
                let dist = vaddq_f32(
                    vaddq_f32(
                        vaddq_f32(
                            vmulq_f32(vdupq_n_f32(self.nx[i]), vcx),
                            vmulq_f32(vdupq_n_f32(self.ny[i]), vcy),
                        ),
                        vmulq_f32(vdupq_n_f32(self.nz[i]), vcz),
                    ),
                    vdupq_n_f32(self.d[i]),
                );
                let radius = vaddq_f32(
                    vaddq_f32(
                        vmulq_f32(vdupq_n_f32(self.ax[i]), vex),
                        vmulq_f32(vdupq_n_f32(self.ay[i]), vey),
                    ),
                    vmulq_f32(vdupq_n_f32(self.az[i]), vez),
                );
                let cmp = if use_plus_zero_cmp {
                    vcltq_f32(vaddq_f32(dist, radius), zero)
                } else {
                    vcltq_f32(dist, vnegq_f32(radius))
                };
                outside_mask = vorrq_u32(outside_mask, cmp);
            }
            let mut lanes = [0u32; 4];
            vst1q_u32(lanes.as_mut_ptr(), outside_mask);
            let mut surviving = 0u32;
            for k in 0..4 {
                if lanes[k] == 0 {
                    surviving |= 1u32 << k;
                }
            }
            surviving
        }
    }
}

#[inline]
fn ensure_bitset(bits: &mut Vec<u64>, slot_count: usize) {
    let words = slot_count.div_ceil(64);
    if bits.len() < words {
        bits.resize(words, 0);
    }
    bits[..words].fill(0);
}

#[inline]
fn set_bit(bits: &mut [u64], slot: usize) {
    bits[slot >> 6] |= 1u64 << (slot & 63);
}

/// Parameters for SRP camera culling (`ScriptableRenderContext.Cull`).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct SrpCullParams {
    pub culling_mask: u32,
    pub plane_count: u32,
    pub planes: [NativePlane; 10],
    pub lod: NativeLodParams,
    pub frame_count: i32,
    pub mark_visible: i32,
    pub transform_measured: i32,
    pub bounds_measured: i32,
    pub force_brute_force: i32,
    pub scene_culling_mask: u64,
}

/// Counts returned from camera / shadow culling calls.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct CullCounts {
    pub visible_count: u32,
    pub newly_visible_count: u32,
    pub gpu_driven_newly_visible_count: u32,
    pub probe_anchor_count: u32,
}

/// Executes SRP camera culling (`ScriptableRenderContext.Cull`) natively over `RenderWorld`.
///
/// Writes ascending insertion-order slot indices into caller-provided buffers (0 allocations).
#[allow(clippy::too_many_arguments)]
pub fn cull_camera_srp(
    rw: &mut RenderWorld,
    params: &SrpCullParams,
    out_visible: &mut [u32],
    out_newly_visible: &mut [u32],
    out_gpu_driven_newly_visible: &mut [u32],
    out_probe_anchors: &mut [u32],
) -> CullCounts {
    let transform_measured = params.transform_measured != 0;
    let bounds_measured = params.bounds_measured != 0;
    rw.renderers
        .sync_bounds_and_bvh(transform_measured, bounds_measured);

    let slot_count = rw.renderers.slot_count();
    let mut counts = CullCounts::default();
    if slot_count == 0 {
        return counts;
    }

    let planes =
        PlaneSet::<10>::from_planes(&params.planes[..(params.plane_count as usize).min(10)]);
    let cull_pass = rw.lod_groups.next_cull_pass();
    let mask = params.culling_mask;
    let scene_mask = if params.scene_culling_mask != 0 {
        params.scene_culling_mask
    } else {
        u64::MAX
    };
    let mark_visible = params.mark_visible != 0;
    let frame_count = params.frame_count;

    // Emit probe-anchor slots (always listed regardless of camera frustum/layer).
    let anchor_cap = out_probe_anchors.len();
    for &slot in &rw.renderers.probe_anchor_slots {
        if (rw.renderers.scene_culling_masks[slot as usize] & scene_mask) == 0 {
            continue;
        }
        if (counts.probe_anchor_count as usize) < anchor_cap {
            out_probe_anchors[counts.probe_anchor_count as usize] = slot;
        }
        counts.probe_anchor_count += 1;
    }

    // Mark GPU-driven renderers rendered (always visible regardless of layer/frustum/LOD).
    let gpu_cap = out_gpu_driven_newly_visible.len();
    for &slot in &rw.renderers.gpu_driven_slots {
        let s = slot as usize;
        if (rw.renderers.scene_culling_masks[s] & scene_mask) == 0 {
            continue;
        }
        if mark_visible {
            rw.renderers.rendered_frames[s] = frame_count;
            if (rw.renderers.flags[s] & RENDERER_FLAG_VISIBLE) == 0 {
                rw.renderers.flags[s] |= RENDERER_FLAG_VISIBLE;
                if (counts.gpu_driven_newly_visible_count as usize) < gpu_cap {
                    out_gpu_driven_newly_visible[counts.gpu_driven_newly_visible_count as usize] =
                        slot;
                }
                counts.gpu_driven_newly_visible_count += 1;
            }
        }
    }

    let use_bvh = params.force_brute_force == 0 && rw.renderers.bvh.is_built();
    if !use_bvh {
        // Linear SoA path (small scenes <= 512 renderers, or brute-force control).
        let vis_cap = out_visible.len();
        let new_cap = out_newly_visible.len();
        for s in 0..slot_count {
            let f = rw.renderers.flags[s];
            if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
                != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
                || (f & (RENDERER_FLAG_FORCE_OFF | RENDERER_FLAG_GPU_DRIVEN)) != 0
            {
                continue;
            }
            if (mask & (1u32 << rw.renderers.layers[s])) == 0
                || (rw.renderers.scene_culling_masks[s] & scene_mask) == 0
            {
                continue;
            }
            if !rw.lod_groups.renderer_passes_lod(
                rw.renderers.lod_group_slots[s],
                rw.renderers.lod_level_masks[s],
                &params.lod,
                cull_pass,
                transform_measured,
            ) {
                continue;
            }
            let in_view = planes.inside_srp_scalar(
                rw.renderers.world_cx[s],
                rw.renderers.world_cy[s],
                rw.renderers.world_cz[s],
                rw.renderers.world_ex[s],
                rw.renderers.world_ey[s],
                rw.renderers.world_ez[s],
            );
            if !in_view && (f & RENDERER_FLAG_TRUSTS_BOUNDS) != 0 {
                continue;
            }
            if (counts.visible_count as usize) < vis_cap {
                out_visible[counts.visible_count as usize] = s as u32;
            }
            counts.visible_count += 1;
            if mark_visible
                && in_view
                && rw.renderers.shadow_modes[s] != SHADOW_CASTING_SHADOWS_ONLY
            {
                rw.renderers.rendered_frames[s] = frame_count;
                if (f & RENDERER_FLAG_VISIBLE) == 0 {
                    rw.renderers.flags[s] = f | RENDERER_FLAG_VISIBLE;
                    if (counts.newly_visible_count as usize) < new_cap {
                        out_newly_visible[counts.newly_visible_count as usize] = s as u32;
                    }
                    counts.newly_visible_count += 1;
                }
            }
        }
        return counts;
    }

    // BVH + SIMD path: collect into reusable bitset, then extract in ascending insertion order.
    let words = slot_count.div_ceil(64);
    ensure_bitset(&mut rw.renderers.visible_bits, slot_count);
    ensure_bitset(&mut rw.renderers.in_view_bits, slot_count);
    let all_planes_mask = if planes.count >= 32 {
        u32::MAX
    } else {
        (1u32 << planes.count) - 1
    };

    // 1. Traverse BVH nodes with layer_mask + frustum coherency + 8-wide SIMD leaves.
    rw.renderers.bvh_stack.clear();
    if !rw.renderers.bvh.nodes.is_empty() {
        rw.renderers.bvh_stack.push((0, all_planes_mask));
    }

    let r = &mut rw.renderers;
    let lods = &mut rw.lod_groups;
    while let Some((node_idx_u32, active_planes)) = r.bvh_stack.pop() {
        let node_idx = node_idx_u32 as usize;
        let node = r.bvh.nodes[node_idx];
        if (node.layer_mask & mask) == 0 {
            continue;
        }
        let Some(next_planes) = planes.test_bvh_node(&node, active_planes) else {
            continue;
        };
        if node.count == 0 {
            let left = node.first;
            r.bvh_stack.push((left + 1, next_planes));
            r.bvh_stack.push((left, next_planes));
        } else {
            let start = node.first as usize;
            let end = start + node.count as usize;
            let mut hit_mask = planes.test_leaf_simd(
                &r.bvh.leaf_cx[start..end],
                &r.bvh.leaf_cy[start..end],
                &r.bvh.leaf_cz[start..end],
                &r.bvh.leaf_ex[start..end],
                &r.bvh.leaf_ey[start..end],
                &r.bvh.leaf_ez[start..end],
                next_planes,
                false,
            );
            while hit_mask != 0 {
                let lane = hit_mask.trailing_zeros() as usize;
                hit_mask &= hit_mask - 1;
                let s = r.bvh.leaf_slots[start + lane] as usize;
                if (mask & (1u32 << r.layers[s])) == 0
                    || (r.scene_culling_masks[s] & scene_mask) == 0
                {
                    continue;
                }
                if !lods.renderer_passes_lod(
                    r.lod_group_slots[s],
                    r.lod_level_masks[s],
                    &params.lod,
                    cull_pass,
                    transform_measured,
                ) {
                    continue;
                }
                set_bit(&mut r.visible_bits, s);
                set_bit(&mut r.in_view_bits, s);
            }
        }
    }

    // 2. Test side lists (empty extents & non-finite bounds) with exact SRP plane test.
    for &slot in r
        .bvh
        .empty_slots
        .iter()
        .chain(r.bvh.non_finite_slots.iter())
    {
        let s = slot as usize;
        let f = r.flags[s];
        if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
            != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
            || (f & (RENDERER_FLAG_FORCE_OFF | RENDERER_FLAG_GPU_DRIVEN)) != 0
        {
            continue;
        }
        if (mask & (1u32 << r.layers[s])) == 0 || (r.scene_culling_masks[s] & scene_mask) == 0 {
            continue;
        }
        if !lods.renderer_passes_lod(
            r.lod_group_slots[s],
            r.lod_level_masks[s],
            &params.lod,
            cull_pass,
            transform_measured,
        ) {
            continue;
        }
        if planes.inside_srp_scalar(
            r.world_cx[s],
            r.world_cy[s],
            r.world_cz[s],
            r.world_ex[s],
            r.world_ey[s],
            r.world_ez[s],
        ) {
            set_bit(&mut r.visible_bits, s);
            set_bit(&mut r.in_view_bits, s);
        }
    }

    // 2b. Untrusted bounds (e.g. multi-bone SkinnedMeshRenderer with updateWhenOffscreen): coarse
    // bind-pose bounds cannot reject posed geometry, so keep them in out_visible without marking
    // them in_view unless the frustum test also matched.
    for &slot in &r.untrusted_camera_slots {
        let s = slot as usize;
        let f = r.flags[s];
        if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
            != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
            || (f & (RENDERER_FLAG_FORCE_OFF | RENDERER_FLAG_GPU_DRIVEN)) != 0
        {
            continue;
        }
        if (mask & (1u32 << r.layers[s])) == 0 || (r.scene_culling_masks[s] & scene_mask) == 0 {
            continue;
        }
        if !lods.renderer_passes_lod(
            r.lod_group_slots[s],
            r.lod_level_masks[s],
            &params.lod,
            cull_pass,
            transform_measured,
        ) {
            continue;
        }
        set_bit(&mut r.visible_bits, s);
    }

    // 3. Extract visible slots in exact ascending insertion order.
    let vis_cap = out_visible.len();
    let new_cap = out_newly_visible.len();
    for w in 0..words {
        let mut word = r.visible_bits[w];
        let base = w * 64;
        while word != 0 {
            let bit = word.trailing_zeros() as usize;
            word &= word - 1;
            let s = base + bit;
            if (counts.visible_count as usize) < vis_cap {
                out_visible[counts.visible_count as usize] = s as u32;
            }
            counts.visible_count += 1;
            if mark_visible
                && (r.in_view_bits[w] & (1u64 << bit)) != 0
                && r.shadow_modes[s] != SHADOW_CASTING_SHADOWS_ONLY
            {
                r.rendered_frames[s] = frame_count;
                let f = r.flags[s];
                if (f & RENDERER_FLAG_VISIBLE) == 0 {
                    r.flags[s] = f | RENDERER_FLAG_VISIBLE;
                    if (counts.newly_visible_count as usize) < new_cap {
                        out_newly_visible[counts.newly_visible_count as usize] = s as u32;
                    }
                    counts.newly_visible_count += 1;
                }
            }
        }
    }

    counts
}

/// Tests per-layer camera cull distance (Built-in RP `Culler.WithinLayerDistance`).
#[inline]
#[allow(clippy::too_many_arguments)]
fn within_camera_layer_distance(
    layer: u8,
    distances: &[f32; 32],
    spherical: bool,
    rendering_measured: bool,
    cam_pos: [f32; 3],
    cam_forward: [f32; 3],
    cx: f32,
    cy: f32,
    cz: f32,
    ex: f32,
    ey: f32,
    ez: f32,
) -> bool {
    let limit = distances[(layer & 31) as usize];
    if rendering_measured {
        if limit == 0.0 {
            return true;
        }
        if spherical {
            if !(limit > 0.0) {
                return true;
            }
            let dx = cx - cam_pos[0];
            let dy = cy - cam_pos[1];
            let dz = cz - cam_pos[2];
            return !((dx * dx + dy * dy + dz * dz) > limit * limit);
        }
        let r2 = cam_forward[0].abs() * ex + cam_forward[1].abs() * ey + cam_forward[2].abs() * ez;
        let dot = (cx - cam_pos[0]) * cam_forward[0]
            + (cy - cam_pos[1]) * cam_forward[1]
            + (cz - cam_pos[2]) * cam_forward[2];
        return !(dot - r2 > limit);
    }
    if !(limit > 0.0) {
        return true;
    }
    if spherical {
        let dx = cx - cam_pos[0];
        let dy = cy - cam_pos[1];
        let dz = cz - cam_pos[2];
        let dist = (dx * dx + dy * dy + dz * dz).sqrt();
        let rad = (ex * ex + ey * ey + ez * ez).sqrt();
        return dist - rad <= limit;
    }
    let radius = cam_forward[0].abs() * ex + cam_forward[1].abs() * ey + cam_forward[2].abs() * ez;
    let dot = (cx - cam_pos[0]) * cam_forward[0]
        + (cy - cam_pos[1]) * cam_forward[1]
        + (cz - cam_pos[2]) * cam_forward[2];
    dot - radius <= limit
}

/// Tests effective per-layer shadow cull distance (`ShadowCasterCulling.WithinLayerDistance`).
#[inline]
#[allow(clippy::too_many_arguments)]
fn within_shadow_layer_distance(
    layer: u8,
    effective_distances: &[f32; 32],
    spherical: bool,
    cam_pos: [f32; 3],
    cam_forward: [f32; 3],
    cx: f32,
    cy: f32,
    cz: f32,
    ex: f32,
    ey: f32,
    ez: f32,
) -> bool {
    let d = effective_distances[(layer & 31) as usize];
    if d == 0.0 {
        return true;
    }
    if spherical {
        let dx = cx - cam_pos[0];
        let dy = cy - cam_pos[1];
        let dz = cz - cam_pos[2];
        return !((dx * dx + dy * dy + dz * dz) > d * d);
    }
    let radius = cam_forward[0].abs() * ex + cam_forward[1].abs() * ey + cam_forward[2].abs() * ez;
    let dot = (cx - cam_pos[0]) * cam_forward[0]
        + (cy - cam_pos[1]) * cam_forward[1]
        + (cz - cam_pos[2]) * cam_forward[2];
    !(dot - radius > d)
}

/// Parameters for Built-in RP camera culling (`CullCameraCore` and `CollectCameraItems`).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct BuiltinCullParams {
    pub vp_matrix: [f32; 16],
    pub culling_mask: u32,
    pub cam_pos: [f32; 3],
    pub cam_forward: [f32; 3],
    pub layer_distances: [f32; 32],
    pub has_layer_distances: i32,
    pub layer_cull_spherical: i32,
    pub rendering_measured: i32,
    pub lod: NativeLodParams,
    pub frame_count: i32,
    pub mark_visible: i32,
    pub include_untrusted: i32,
    pub transform_measured: i32,
    pub bounds_measured: i32,
    pub force_brute_force: i32,
    pub scene_culling_mask: u64,
}

/// Bit 31 of `out_visible[i]` when `include_untrusted != 0`: indicates the renderer passed
/// frustum + layer-distance culling (`inView == true`), vs included only because bounds are
/// untrusted.
pub const BUILTIN_VISIBLE_IN_VIEW_BIT: u32 = 1 << 31;

/// Executes Built-in RP camera culling (`CullCameraCore` / `CollectCameraItems`).
pub fn cull_camera_builtin(
    rw: &mut RenderWorld,
    params: &BuiltinCullParams,
    out_visible: &mut [u32],
    out_newly_visible: &mut [u32],
) -> CullCounts {
    let transform_measured = params.transform_measured != 0;
    let bounds_measured = params.bounds_measured != 0;
    rw.renderers
        .sync_bounds_and_bvh(transform_measured, bounds_measured);

    let slot_count = rw.renderers.slot_count();
    let mut counts = CullCounts::default();
    if slot_count == 0 {
        return counts;
    }

    let planes = PlaneSet::<6>::from_gribb_hartmann(&params.vp_matrix);
    let cull_pass = rw.lod_groups.next_cull_pass();
    let mask = params.culling_mask;
    let scene_mask = if params.scene_culling_mask != 0 {
        params.scene_culling_mask
    } else {
        u64::MAX
    };
    let has_dist = params.has_layer_distances != 0;
    let spherical = params.layer_cull_spherical != 0;
    let rendering_measured = params.rendering_measured != 0;
    let mark_visible = params.mark_visible != 0;
    let include_untrusted = params.include_untrusted != 0;
    let frame_count = params.frame_count;

    let use_bvh = params.force_brute_force == 0 && rw.renderers.bvh.is_built();
    if !use_bvh {
        let vis_cap = out_visible.len();
        let new_cap = out_newly_visible.len();
        for s in 0..slot_count {
            let f = rw.renderers.flags[s];
            if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
                != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
                || (f & RENDERER_FLAG_FORCE_OFF) != 0
            {
                continue;
            }
            if rw.renderers.shadow_modes[s] == SHADOW_CASTING_SHADOWS_ONLY {
                continue;
            }
            let layer = rw.renderers.layers[s];
            if (mask & (1u32 << layer)) == 0
                || (rw.renderers.scene_culling_masks[s] & scene_mask) == 0
            {
                continue;
            }
            if !rw.lod_groups.renderer_passes_lod(
                rw.renderers.lod_group_slots[s],
                rw.renderers.lod_level_masks[s],
                &params.lod,
                cull_pass,
                transform_measured,
            ) {
                continue;
            }
            let cx = rw.renderers.world_cx[s];
            let cy = rw.renderers.world_cy[s];
            let cz = rw.renderers.world_cz[s];
            let ex = rw.renderers.world_ex[s];
            let ey = rw.renderers.world_ey[s];
            let ez = rw.renderers.world_ez[s];
            let in_view = if (f & RENDERER_FLAG_NOTHING_TO_DRAW) != 0 {
                false
            } else {
                let in_frustum = is_empty_extents(ex, ey, ez)
                    || planes.inside_plus_scalar(cx, cy, cz, ex, ey, ez);
                in_frustum
                    && (!has_dist
                        || within_camera_layer_distance(
                            layer,
                            &params.layer_distances,
                            spherical,
                            rendering_measured,
                            params.cam_pos,
                            params.cam_forward,
                            cx,
                            cy,
                            cz,
                            ex,
                            ey,
                            ez,
                        ))
            };

            if !in_view && (!include_untrusted || (f & RENDERER_FLAG_TRUSTS_BOUNDS) != 0) {
                continue;
            }

            if (counts.visible_count as usize) < vis_cap {
                let entry = (s as u32)
                    | if in_view {
                        BUILTIN_VISIBLE_IN_VIEW_BIT
                    } else {
                        0
                    };
                out_visible[counts.visible_count as usize] = entry;
            }
            counts.visible_count += 1;
            if mark_visible && in_view {
                rw.renderers.rendered_frames[s] = frame_count;
                if (f & RENDERER_FLAG_VISIBLE) == 0 {
                    rw.renderers.flags[s] = f | RENDERER_FLAG_VISIBLE;
                    if (counts.newly_visible_count as usize) < new_cap {
                        out_newly_visible[counts.newly_visible_count as usize] = s as u32;
                    }
                    counts.newly_visible_count += 1;
                }
            }
        }
        return counts;
    }

    // BVH + SIMD path.
    let words = slot_count.div_ceil(64);
    ensure_bitset(&mut rw.renderers.visible_bits, slot_count);
    if include_untrusted {
        ensure_bitset(&mut rw.renderers.in_view_bits, slot_count);
    }

    let r = &mut rw.renderers;
    let lods = &mut rw.lod_groups;
    r.bvh_stack.clear();
    if !r.bvh.nodes.is_empty() {
        r.bvh_stack.push((0, 0x3F));
    }
    let non_shadows_only_mask = (1u8 << SHADOW_CASTING_OFF) | (1u8 << 1) | (1u8 << 2);

    while let Some((node_idx_u32, active_planes)) = r.bvh_stack.pop() {
        let node_idx = node_idx_u32 as usize;
        let node = r.bvh.nodes[node_idx];
        if (node.layer_mask & mask) == 0 || (node.shadow_mode_mask & non_shadows_only_mask) == 0 {
            continue;
        }
        let Some(next_planes) = planes.test_bvh_node(&node, active_planes) else {
            continue;
        };
        if node.count == 0 {
            let left = node.first;
            r.bvh_stack.push((left + 1, next_planes));
            r.bvh_stack.push((left, next_planes));
        } else {
            let start = node.first as usize;
            let end = start + node.count as usize;
            let mut hit_mask = planes.test_leaf_simd(
                &r.bvh.leaf_cx[start..end],
                &r.bvh.leaf_cy[start..end],
                &r.bvh.leaf_cz[start..end],
                &r.bvh.leaf_ex[start..end],
                &r.bvh.leaf_ey[start..end],
                &r.bvh.leaf_ez[start..end],
                next_planes,
                true,
            );
            while hit_mask != 0 {
                let lane = hit_mask.trailing_zeros() as usize;
                hit_mask &= hit_mask - 1;
                let s = r.bvh.leaf_slots[start + lane] as usize;
                if (r.flags[s] & RENDERER_FLAG_NOTHING_TO_DRAW) != 0
                    || r.shadow_modes[s] == SHADOW_CASTING_SHADOWS_ONLY
                {
                    continue;
                }
                let layer = r.layers[s];
                if (mask & (1u32 << layer)) == 0 || (r.scene_culling_masks[s] & scene_mask) == 0 {
                    continue;
                }
                if has_dist
                    && !within_camera_layer_distance(
                        layer,
                        &params.layer_distances,
                        spherical,
                        rendering_measured,
                        params.cam_pos,
                        params.cam_forward,
                        r.world_cx[s],
                        r.world_cy[s],
                        r.world_cz[s],
                        r.world_ex[s],
                        r.world_ey[s],
                        r.world_ez[s],
                    )
                {
                    continue;
                }
                if !lods.renderer_passes_lod(
                    r.lod_group_slots[s],
                    r.lod_level_masks[s],
                    &params.lod,
                    cull_pass,
                    transform_measured,
                ) {
                    continue;
                }
                set_bit(&mut r.visible_bits, s);
                if include_untrusted {
                    set_bit(&mut r.in_view_bits, s);
                }
            }
        }
    }

    // Side lists: empty extents (pass frustum!), non-finite, GPU-driven (Built-in RP draws them too),
    // and untrusted bounds (drawn even when out of view during `CollectCameraItems`).
    for &slot in r
        .bvh
        .empty_slots
        .iter()
        .chain(r.bvh.non_finite_slots.iter())
        .chain(r.gpu_driven_slots.iter())
    {
        let s = slot as usize;
        let f = r.flags[s];
        if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
            != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
            || (f & (RENDERER_FLAG_FORCE_OFF | RENDERER_FLAG_NOTHING_TO_DRAW)) != 0
            || r.shadow_modes[s] == SHADOW_CASTING_SHADOWS_ONLY
        {
            continue;
        }
        let layer = r.layers[s];
        if (mask & (1u32 << layer)) == 0 || (r.scene_culling_masks[s] & scene_mask) == 0 {
            continue;
        }
        if !lods.renderer_passes_lod(
            r.lod_group_slots[s],
            r.lod_level_masks[s],
            &params.lod,
            cull_pass,
            transform_measured,
        ) {
            continue;
        }
        let cx = r.world_cx[s];
        let cy = r.world_cy[s];
        let cz = r.world_cz[s];
        let ex = r.world_ex[s];
        let ey = r.world_ey[s];
        let ez = r.world_ez[s];
        let in_frustum =
            is_empty_extents(ex, ey, ez) || planes.inside_plus_scalar(cx, cy, cz, ex, ey, ez);
        if in_frustum
            && (!has_dist
                || within_camera_layer_distance(
                    layer,
                    &params.layer_distances,
                    spherical,
                    rendering_measured,
                    params.cam_pos,
                    params.cam_forward,
                    cx,
                    cy,
                    cz,
                    ex,
                    ey,
                    ez,
                ))
        {
            set_bit(&mut r.visible_bits, s);
            if include_untrusted {
                set_bit(&mut r.in_view_bits, s);
            }
        }
    }

    if include_untrusted {
        for &slot in &r.untrusted_camera_slots {
            let s = slot as usize;
            let f = r.flags[s];
            if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
                != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
                || (f & RENDERER_FLAG_FORCE_OFF) != 0
                || r.shadow_modes[s] == SHADOW_CASTING_SHADOWS_ONLY
            {
                continue;
            }
            if (mask & (1u32 << r.layers[s])) == 0 || (r.scene_culling_masks[s] & scene_mask) == 0 {
                continue;
            }
            if !lods.renderer_passes_lod(
                r.lod_group_slots[s],
                r.lod_level_masks[s],
                &params.lod,
                cull_pass,
                transform_measured,
            ) {
                continue;
            }
            set_bit(&mut r.visible_bits, s);
        }
    }

    // Extract in ascending insertion order.
    let vis_cap = out_visible.len();
    let new_cap = out_newly_visible.len();
    for w in 0..words {
        let mut word = r.visible_bits[w];
        let in_view_word = if include_untrusted {
            r.in_view_bits[w]
        } else {
            word
        };
        let base = w * 64;
        while word != 0 {
            let bit = word.trailing_zeros() as usize;
            word &= word - 1;
            let s = base + bit;
            let in_view = (in_view_word & (1u64 << bit)) != 0;
            if (counts.visible_count as usize) < vis_cap {
                let entry = (s as u32)
                    | if in_view {
                        BUILTIN_VISIBLE_IN_VIEW_BIT
                    } else {
                        0
                    };
                out_visible[counts.visible_count as usize] = entry;
            }
            counts.visible_count += 1;
            if mark_visible && in_view {
                r.rendered_frames[s] = frame_count;
                let f = r.flags[s];
                if (f & RENDERER_FLAG_VISIBLE) == 0 {
                    r.flags[s] = f | RENDERER_FLAG_VISIBLE;
                    if (counts.newly_visible_count as usize) < new_cap {
                        out_newly_visible[counts.newly_visible_count as usize] = s as u32;
                    }
                    counts.newly_visible_count += 1;
                }
            }
        }
    }

    counts
}

// =========================================================================
// SRP Shadow Split Culling (`FrameBuilder.DrawRendererList` shadow passes)
// =========================================================================

const GRAZING_SLOPE: f32 = 1e-6;
const LENGTH_GUARD: f32 = 1e-4;

#[inline]
fn shadow_volume_length(
    radius: f32,
    direction: [f32; 3],
    origin: [f32; 3],
    frustum: &[NativePlane; 6],
) -> f32 {
    let mut exit = -1i32;
    let mut best = f32::INFINITY;
    for (i, face) in frustum.iter().enumerate() {
        let slope = (direction[2] * face.nz + direction[0] * face.nx) + direction[1] * face.ny;
        if slope > 0.0 || !(slope.abs() > GRAZING_SLOPE) {
            continue;
        }
        let t = (-((face.nz * origin[2] + face.ny * origin[1]) + face.nx * origin[0])
            - face.distance)
            / slope;
        if t > 0.0 && t < best {
            best = t;
            exit = i as i32;
        }
    }
    if exit < 0 {
        return 0.0;
    }
    let face = frustum[exit as usize];
    let distance =
        (((origin[2] * face.nz + face.nx * origin[0]) + origin[1] * face.ny) + face.distance).abs();
    let ratio = distance / (LENGTH_GUARD + best);
    let across = (1.0 - ratio * ratio).sqrt();
    best + radius / (ratio / across + LENGTH_GUARD)
}

#[inline]
fn capsule_inside_sphere(a: [f32; 3], b: [f32; 3], radius: f32, sphere: [f32; 4]) -> bool {
    if !(radius < sphere[3]) {
        return false;
    }
    let mut room = sphere[3] - radius;
    room *= room;
    let ax = sphere[0] - a[0];
    let ay = sphere[1] - a[1];
    let az = sphere[2] - a[2];
    if !((ay * ay + ax * ax) + az * az < room) {
        return false;
    }
    let bx = sphere[0] - b[0];
    let by = sphere[1] - b[1];
    let bz = sphere[2] - b[2];
    ((bz * bz + by * by) + bx * bx) < room
}

/// Parameters for SRP shadow split culling (`FrameBuilder.DrawRendererList` with `shadows`).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct ShadowSplitCullParams {
    pub camera_culling_mask: u32,
    pub filter_layer_mask: u32,
    pub filter_rendering_layer_mask: u32,
    pub sorting_layer_min: i16,
    pub sorting_layer_max: i16,
    pub all_sorting_layers: i32,
    pub exclude_motion_object: i32,

    pub lod: NativeLodParams,
    pub rendering_measured: i32,
    pub split_excluded: i32,

    pub plane_count: u32,
    pub planes: [NativePlane; 10],

    pub check_cascade: i32,
    pub cascade_split: i32,
    pub cascade_exclusion_mask: i32,
    pub cascade_right: [f32; 3],
    pub cascade_up: [f32; 3],
    pub cascade_along: [f32; 3],
    pub shadow_frustum: [NativePlane; 6],
    pub cascade_spheres: [[f32; 4]; 4],
    pub cascade_projected: [[f32; 3]; 4],
    pub cascade_blend: [f32; 4],

    pub effective_layer_distances: [f32; 32],
    pub has_layer_distances: i32,
    pub layer_cull_spherical: i32,
    pub cam_pos: [f32; 3],
    pub cam_forward: [f32; 3],

    pub frame_count: i32,
    pub mark_visible: i32,
    pub transform_measured: i32,
    pub bounds_measured: i32,
    pub force_brute_force: i32,

    pub hull_plane_count: u32,
    pub hull_planes: [NativePlane; 18],
    pub is_point: i32,
    pub is_spot: i32,
    pub light_pos: [f32; 3],
    pub range_sq: f32,
    pub exclude_lightmapped: i32,
    pub scene_culling_mask: u64,
}

#[inline]
fn obb_inside_planes<const N: usize>(
    planes: &PlaneSet<N>,
    plane_count: usize,
    local_c: [f32; 3],
    local_e: [f32; 3],
    m: &[f32; 16],
) -> bool {
    let cx = m[0] * local_c[0] + m[4] * local_c[1] + m[8] * local_c[2] + m[12];
    let cy = m[1] * local_c[0] + m[5] * local_c[1] + m[9] * local_c[2] + m[13];
    let cz = m[2] * local_c[0] + m[6] * local_c[1] + m[10] * local_c[2] + m[14];
    let ax = [m[0] * local_e[0], m[1] * local_e[0], m[2] * local_e[0]];
    let ay = [m[4] * local_e[1], m[5] * local_e[1], m[6] * local_e[1]];
    let az = [m[8] * local_e[2], m[9] * local_e[2], m[10] * local_e[2]];
    for i in 0..plane_count {
        let nx = planes.nx[i];
        let ny = planes.ny[i];
        let nz = planes.nz[i];
        let dist = ((nx * cx + ny * cy) + nz * cz) + planes.d[i];
        let r = (nx * ax[0] + ny * ax[1] + nz * ax[2]).abs()
            + (nx * ay[0] + ny * ay[1] + nz * ay[2]).abs()
            + (nx * az[0] + ny * az[1] + nz * az[2]).abs();
        if dist + r < 0.0 {
            return false;
        }
    }
    true
}

#[inline]
fn renderer_obb_inside_spot_planes<const N: usize>(
    r: &crate::render_world::RendererTable,
    s: usize,
    f: u32,
    planes: &PlaneSet<N>,
    split_plane_count: usize,
) -> bool {
    if split_plane_count == 0
        || (f & (RENDERER_FLAG_WORLD_BOUNDS_OVERRIDE | RENDERER_FLAG_DYNAMIC_BOUNDS)) != 0
    {
        return true;
    }
    let header = r.transform_headers[s];
    if header.is_null() {
        return true;
    }
    let lx = r.local_ex[s];
    let ly = r.local_ey[s];
    let lz = r.local_ez[s];
    if is_empty_extents(lx, ly, lz) {
        return true;
    }
    let lc = [r.local_cx[s], r.local_cy[s], r.local_cz[s]];
    if !(lc[0] + lc[1] + lc[2] + lx + ly + lz).is_finite() {
        return true;
    }
    let tslot = r.transform_slots[s];
    // SAFETY: `header` is live (scrubbed before free) and `sync_bounds_and_bvh` already updated
    // non-dynamic renderers' world matrices.
    let mat = unsafe {
        let h = &*header;
        if tslot >= h.count {
            return true;
        }
        if (*h.node_flags.add(tslot as usize) & NODE_FLAG_WORLD_DIRTY) != 0 {
            return true;
        }
        *h.local_to_world.add(tslot as usize)
    };
    obb_inside_planes(planes, split_plane_count, lc, [lx, ly, lz], &mat)
}

#[inline]
fn in_cascade_sphere(params: &ShadowSplitCullParams, center: [f32; 3], extent: [f32; 3]) -> bool {
    if !(center[0] + center[1] + center[2] + extent[0] + extent[1] + extent[2]).is_finite() {
        return true;
    }
    let right = params.cascade_right;
    let up = params.cascade_up;
    let along = params.cascade_along;
    let radius = ((extent[2] * extent[2] + extent[1] * extent[1]) + extent[0] * extent[0]).sqrt();
    let length = shadow_volume_length(radius, along, center, &params.shadow_frustum);
    let end = [
        along[0] * length + center[0],
        along[1] * length + center[1],
        length * along[2] + center[2],
    ];
    let x = (right[2] * center[2] + right[1] * center[1]) + right[0] * center[0];
    let y = (up[2] * center[2] + up[1] * center[1]) + up[0] * center[0];
    let depth = (along[0] * center[0] + along[1] * center[1]) + along[2] * center[2];
    let mut mask = 0i32;
    let split = params.cascade_split.clamp(0, 3);
    for s in 0..=split {
        if (params.cascade_exclusion_mask & (1 << s)) != 0 {
            continue;
        }
        let sphere = params.cascade_spheres[s as usize];
        let proj = params.cascade_projected[s as usize];
        let mut dx = x - proj[0];
        let mut dy = y - proj[1];
        dx *= dx;
        dy *= dy;
        let reach = (sphere[3] + radius) * (sphere[3] + radius);
        if !(dx + dy <= reach) {
            continue;
        }
        let overlap = ((reach - dx) - dy).sqrt();
        if !(depth <= proj[2] + overlap) {
            continue;
        }
        mask |= 1 << s;
        let holding = [
            sphere[0],
            sphere[1],
            sphere[2],
            sphere[3] * params.cascade_blend[s as usize],
        ];
        if capsule_inside_sphere(center, end, radius, holding) {
            break;
        }
    }
    (mask & (1 << split)) != 0
}

/// Executes SRP shadow split culling over `RenderWorld` with BVH + SIMD acceleration.
pub fn cull_shadow_split(
    rw: &mut RenderWorld,
    params: &ShadowSplitCullParams,
    out_visible: &mut [u32],
    out_newly_visible: &mut [u32],
) -> CullCounts {
    let mut counts = CullCounts::default();
    if params.split_excluded != 0 {
        return counts;
    }
    let transform_measured = params.transform_measured != 0;
    let bounds_measured = params.bounds_measured != 0;
    rw.renderers
        .sync_bounds_and_bvh(transform_measured, bounds_measured);

    let slot_count = rw.renderers.slot_count();
    if slot_count == 0 {
        return counts;
    }

    let combined_layer_mask = params.camera_culling_mask & params.filter_layer_mask;
    let scene_mask = if params.scene_culling_mask != 0 {
        params.scene_culling_mask
    } else {
        u64::MAX
    };
    if combined_layer_mask == 0 || params.filter_rendering_layer_mask == 0 {
        return counts;
    }

    let measured = params.rendering_measured != 0;
    let split_plane_count = (params.plane_count as usize).min(10);
    let hull_plane_count = if measured {
        (params.hull_plane_count as usize).min(18)
    } else {
        0
    };
    let planes = PlaneSet::<28>::from_two_plane_slices(
        &params.planes[..split_plane_count],
        &params.hull_planes[..hull_plane_count],
    );
    let cull_pass = rw.lod_groups.next_cull_pass();
    let check_cascade = measured && params.check_cascade != 0;
    let has_dist = measured && params.has_layer_distances != 0;
    let spherical = params.layer_cull_spherical != 0;
    let is_point = measured && params.is_point != 0;
    let is_spot = measured && params.is_spot != 0;
    let exclude_lightmapped = measured && params.exclude_lightmapped != 0;
    let all_sorting = params.all_sorting_layers != 0;
    let exclude_motion = params.exclude_motion_object != 0;
    let mark_visible = params.mark_visible != 0;
    let frame_count = params.frame_count;
    let caster_shadow_mask = (1u8 << 1) | (1u8 << 2) | (1u8 << SHADOW_CASTING_SHADOWS_ONLY);

    let use_bvh = measured
        && params.force_brute_force == 0
        && rw.renderers.bvh.is_built()
        && (planes.count > 0 || is_point);
    if !use_bvh {
        let vis_cap = out_visible.len();
        let new_cap = out_newly_visible.len();
        for s in 0..slot_count {
            let f = rw.renderers.flags[s];
            if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
                != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
                || (f & (RENDERER_FLAG_FORCE_OFF | RENDERER_FLAG_GPU_DRIVEN)) != 0
            {
                continue;
            }
            if rw.renderers.shadow_modes[s] == SHADOW_CASTING_OFF {
                continue;
            }
            if exclude_lightmapped && (f & RENDERER_FLAG_LIGHTMAPPED) != 0 {
                continue;
            }
            let layer = rw.renderers.layers[s];
            if (combined_layer_mask & (1u32 << layer)) == 0
                || (rw.renderers.scene_culling_masks[s] & scene_mask) == 0
            {
                continue;
            }
            if (params.filter_rendering_layer_mask & rw.renderers.rendering_layer_masks[s]) == 0 {
                continue;
            }
            if exclude_motion && (f & RENDERER_FLAG_MOTION_OBJECT) != 0 {
                continue;
            }
            if !all_sorting {
                let sv = rw.renderers.sorting_layer_values[s];
                if sv < params.sorting_layer_min || sv > params.sorting_layer_max {
                    continue;
                }
            }
            if !rw.lod_groups.renderer_passes_lod(
                rw.renderers.lod_group_slots[s],
                rw.renderers.lod_level_masks[s],
                &params.lod,
                cull_pass,
                transform_measured,
            ) {
                continue;
            }
            if measured && (f & RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS) != 0 {
                let cx = rw.renderers.world_cx[s];
                let cy = rw.renderers.world_cy[s];
                let cz = rw.renderers.world_cz[s];
                let ex = rw.renderers.world_ex[s];
                let ey = rw.renderers.world_ey[s];
                let ez = rw.renderers.world_ez[s];
                if has_dist
                    && !within_shadow_layer_distance(
                        layer,
                        &params.effective_layer_distances,
                        spherical,
                        params.cam_pos,
                        params.cam_forward,
                        cx,
                        cy,
                        cz,
                        ex,
                        ey,
                        ez,
                    )
                {
                    continue;
                }
                if !is_empty_extents(ex, ey, ez) {
                    if is_point
                        && sqr_distance_aabb_point(cx, cy, cz, ex, ey, ez, params.light_pos)
                            > params.range_sq
                    {
                        continue;
                    }
                    if check_cascade && !in_cascade_sphere(params, [cx, cy, cz], [ex, ey, ez]) {
                        continue;
                    }
                    if planes.count > 0 && !planes.inside_plus_scalar(cx, cy, cz, ex, ey, ez) {
                        continue;
                    }
                    if is_spot
                        && !renderer_obb_inside_spot_planes(
                            &rw.renderers,
                            s,
                            f,
                            &planes,
                            split_plane_count,
                        )
                    {
                        continue;
                    }
                }
            }

            if (counts.visible_count as usize) < vis_cap {
                out_visible[counts.visible_count as usize] = s as u32;
            }
            counts.visible_count += 1;
            if mark_visible {
                rw.renderers.rendered_frames[s] = frame_count;
                if (f & RENDERER_FLAG_VISIBLE) == 0 {
                    rw.renderers.flags[s] = f | RENDERER_FLAG_VISIBLE;
                    if (counts.newly_visible_count as usize) < new_cap {
                        out_newly_visible[counts.newly_visible_count as usize] = s as u32;
                    }
                    counts.newly_visible_count += 1;
                }
            }
        }
        return counts;
    }

    // BVH + SIMD path: use an always-zeroed shadow bitset with dirty-word tracking so sparse
    // point/spot shadow splits avoid zeroing and scanning all `slot_count/64` words.
    let words = slot_count.div_ceil(64);
    if rw.renderers.shadow_vis_bits.len() < words {
        rw.renderers.shadow_vis_bits.resize(words, 0);
    }
    rw.renderers.shadow_vis_words.clear();
    let all_planes_mask = if planes.count >= 32 {
        u32::MAX
    } else if planes.count > 0 {
        (1u32 << planes.count) - 1
    } else {
        0
    };
    let split_planes_mask = if split_plane_count > 0 {
        (1u32 << split_plane_count) - 1
    } else {
        0
    };
    let hull_planes_mask = all_planes_mask & !split_planes_mask;
    let r = &mut rw.renderers;
    let lods = &mut rw.lod_groups;
    r.bvh_stack.clear();
    if !r.bvh.nodes.is_empty() {
        r.bvh_stack.push((0, all_planes_mask));
    }

    while let Some((node_idx_u32, active_planes)) = r.bvh_stack.pop() {
        let node_idx = node_idx_u32 as usize;
        let node = r.bvh.nodes[node_idx];
        if (node.layer_mask & combined_layer_mask) == 0
            || (node.shadow_mode_mask & caster_shadow_mask) == 0
        {
            continue;
        }
        if is_point
            && sqr_distance_aabb_point(
                node.cx,
                node.cy,
                node.cz,
                node.ex,
                node.ey,
                node.ez,
                params.light_pos,
            ) > params.range_sq
        {
            continue;
        }
        let active_split = active_planes & split_planes_mask;
        let active_hull = active_planes & hull_planes_mask;
        let next_split = if active_split != 0 {
            let Some(ns) = planes.test_bvh_node(&node, active_split) else {
                continue;
            };
            ns
        } else {
            0
        };
        let next_hull = if active_hull != 0 {
            let Some(nh) = planes.test_bvh_node(&node, active_hull) else {
                continue;
            };
            nh
        } else {
            0
        };
        let next_planes = next_split | next_hull;
        if node.count == 0 {
            let left = node.first;
            r.bvh_stack.push((left + 1, next_planes));
            r.bvh_stack.push((left, next_planes));
        } else {
            let start = node.first as usize;
            let end = start + node.count as usize;
            let split_active = next_planes & split_planes_mask;
            let hull_active = next_planes & hull_planes_mask;
            let mut hit_mask = if split_active != 0 && hull_active != 0 {
                let first = planes.test_leaf_simd(
                    &r.bvh.leaf_cx[start..end],
                    &r.bvh.leaf_cy[start..end],
                    &r.bvh.leaf_cz[start..end],
                    &r.bvh.leaf_ex[start..end],
                    &r.bvh.leaf_ey[start..end],
                    &r.bvh.leaf_ez[start..end],
                    split_active,
                    true,
                );
                if first == 0 {
                    0
                } else {
                    first
                        & planes.test_leaf_simd(
                            &r.bvh.leaf_cx[start..end],
                            &r.bvh.leaf_cy[start..end],
                            &r.bvh.leaf_cz[start..end],
                            &r.bvh.leaf_ex[start..end],
                            &r.bvh.leaf_ey[start..end],
                            &r.bvh.leaf_ez[start..end],
                            hull_active,
                            true,
                        )
                }
            } else {
                planes.test_leaf_simd(
                    &r.bvh.leaf_cx[start..end],
                    &r.bvh.leaf_cy[start..end],
                    &r.bvh.leaf_cz[start..end],
                    &r.bvh.leaf_ex[start..end],
                    &r.bvh.leaf_ey[start..end],
                    &r.bvh.leaf_ez[start..end],
                    next_planes,
                    true,
                )
            };
            while hit_mask != 0 {
                let lane = hit_mask.trailing_zeros() as usize;
                hit_mask &= hit_mask - 1;
                let s = r.bvh.leaf_slots[start + lane] as usize;
                let f = r.flags[s];
                if r.shadow_modes[s] == SHADOW_CASTING_OFF {
                    continue;
                }
                if exclude_lightmapped && (f & RENDERER_FLAG_LIGHTMAPPED) != 0 {
                    continue;
                }
                let layer = r.layers[s];
                if (combined_layer_mask & (1u32 << layer)) == 0
                    || (r.scene_culling_masks[s] & scene_mask) == 0
                {
                    continue;
                }
                if (params.filter_rendering_layer_mask & r.rendering_layer_masks[s]) == 0 {
                    continue;
                }
                if exclude_motion && (f & RENDERER_FLAG_MOTION_OBJECT) != 0 {
                    continue;
                }
                if !all_sorting {
                    let sv = r.sorting_layer_values[s];
                    if sv < params.sorting_layer_min || sv > params.sorting_layer_max {
                        continue;
                    }
                }
                if (f & RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS) != 0 {
                    let cx = r.world_cx[s];
                    let cy = r.world_cy[s];
                    let cz = r.world_cz[s];
                    let ex = r.world_ex[s];
                    let ey = r.world_ey[s];
                    let ez = r.world_ez[s];
                    if has_dist
                        && !within_shadow_layer_distance(
                            layer,
                            &params.effective_layer_distances,
                            spherical,
                            params.cam_pos,
                            params.cam_forward,
                            cx,
                            cy,
                            cz,
                            ex,
                            ey,
                            ez,
                        )
                    {
                        continue;
                    }
                    if is_point
                        && sqr_distance_aabb_point(cx, cy, cz, ex, ey, ez, params.light_pos)
                            > params.range_sq
                    {
                        continue;
                    }
                    if check_cascade && !in_cascade_sphere(params, [cx, cy, cz], [ex, ey, ez]) {
                        continue;
                    }
                    if is_spot
                        && !renderer_obb_inside_spot_planes(r, s, f, &planes, split_plane_count)
                    {
                        continue;
                    }
                }
                if !lods.renderer_passes_lod(
                    r.lod_group_slots[s],
                    r.lod_level_masks[s],
                    &params.lod,
                    cull_pass,
                    transform_measured,
                ) {
                    continue;
                }
                let w = s >> 6;
                let mask_bit = 1u64 << (s & 63);
                if r.shadow_vis_bits[w] == 0 {
                    r.shadow_vis_words.push(w as u32);
                }
                r.shadow_vis_bits[w] |= mask_bit;
            }
        }
    }

    // Side lists: empty extents, non-finite, and untrusted shadow bounds.
    for &slot in r
        .bvh
        .empty_slots
        .iter()
        .chain(r.bvh.non_finite_slots.iter())
        .chain(r.untrusted_shadow_slots.iter())
    {
        let s = slot as usize;
        let f = r.flags[s];
        if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
            != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
            || (f & (RENDERER_FLAG_FORCE_OFF | RENDERER_FLAG_GPU_DRIVEN)) != 0
            || r.shadow_modes[s] == SHADOW_CASTING_OFF
        {
            continue;
        }
        if exclude_lightmapped && (f & RENDERER_FLAG_LIGHTMAPPED) != 0 {
            continue;
        }
        let layer = r.layers[s];
        if (combined_layer_mask & (1u32 << layer)) == 0
            || (r.scene_culling_masks[s] & scene_mask) == 0
        {
            continue;
        }
        if (params.filter_rendering_layer_mask & r.rendering_layer_masks[s]) == 0 {
            continue;
        }
        if exclude_motion && (f & RENDERER_FLAG_MOTION_OBJECT) != 0 {
            continue;
        }
        if !all_sorting {
            let sv = r.sorting_layer_values[s];
            if sv < params.sorting_layer_min || sv > params.sorting_layer_max {
                continue;
            }
        }
        if !lods.renderer_passes_lod(
            r.lod_group_slots[s],
            r.lod_level_masks[s],
            &params.lod,
            cull_pass,
            transform_measured,
        ) {
            continue;
        }
        if (f & RENDERER_FLAG_TRUSTS_SHADOW_BOUNDS) != 0 {
            let cx = r.world_cx[s];
            let cy = r.world_cy[s];
            let cz = r.world_cz[s];
            let ex = r.world_ex[s];
            let ey = r.world_ey[s];
            let ez = r.world_ez[s];
            if has_dist
                && !within_shadow_layer_distance(
                    layer,
                    &params.effective_layer_distances,
                    spherical,
                    params.cam_pos,
                    params.cam_forward,
                    cx,
                    cy,
                    cz,
                    ex,
                    ey,
                    ez,
                )
            {
                continue;
            }
            if !is_empty_extents(ex, ey, ez) {
                if is_point
                    && sqr_distance_aabb_point(cx, cy, cz, ex, ey, ez, params.light_pos)
                        > params.range_sq
                {
                    continue;
                }
                if check_cascade && !in_cascade_sphere(params, [cx, cy, cz], [ex, ey, ez]) {
                    continue;
                }
                if planes.count > 0 && !planes.inside_plus_scalar(cx, cy, cz, ex, ey, ez) {
                    continue;
                }
                if is_spot && !renderer_obb_inside_spot_planes(r, s, f, &planes, split_plane_count)
                {
                    continue;
                }
            }
        }
        let w = s >> 6;
        let mask_bit = 1u64 << (s & 63);
        if r.shadow_vis_bits[w] == 0 {
            r.shadow_vis_words.push(w as u32);
        }
        r.shadow_vis_bits[w] |= mask_bit;
    }

    let vis_cap = out_visible.len();
    let new_cap = out_newly_visible.len();
    if r.shadow_vis_words.len() > 1 {
        r.shadow_vis_words.sort_unstable();
    }
    for i in 0..r.shadow_vis_words.len() {
        let w = r.shadow_vis_words[i] as usize;
        let mut word = r.shadow_vis_bits[w];
        r.shadow_vis_bits[w] = 0;
        let base = w * 64;
        while word != 0 {
            let bit = word.trailing_zeros() as usize;
            word &= word - 1;
            let s = base + bit;
            if (counts.visible_count as usize) < vis_cap {
                out_visible[counts.visible_count as usize] = s as u32;
            }
            counts.visible_count += 1;
            if mark_visible {
                r.rendered_frames[s] = frame_count;
                let f = r.flags[s];
                if (f & RENDERER_FLAG_VISIBLE) == 0 {
                    r.flags[s] = f | RENDERER_FLAG_VISIBLE;
                    if (counts.newly_visible_count as usize) < new_cap {
                        out_newly_visible[counts.newly_visible_count as usize] = s as u32;
                    }
                    counts.newly_visible_count += 1;
                }
            }
        }
    }
    r.shadow_vis_words.clear();

    counts
}

// =========================================================================
// SRP `GetShadowCasterBounds` (BVH-accelerated union world AABB)
// =========================================================================

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct ShadowCasterBoundsParams {
    pub camera_culling_mask: u32,
    pub light_culling_mask: u32,
    pub lod: NativeLodParams,
    pub is_point: i32,
    pub light_pos: [f32; 3],
    pub range_sq: f32,
    pub volume_plane_count: u32,
    pub volume_planes: [NativePlane; 5],
    pub hull_plane_count: u32,
    pub hull_planes: [NativePlane; 18],
    pub effective_layer_distances: [f32; 32],
    pub check_layer_distance: i32,
    pub layer_cull_spherical: i32,
    pub cam_pos: [f32; 3],
    pub cam_forward: [f32; 3],
    pub transform_measured: i32,
    pub bounds_measured: i32,
    pub exclude_lightmapped: i32,
    pub scene_culling_mask: u64,
}

#[inline]
fn sqr_distance_aabb_point(
    cx: f32,
    cy: f32,
    cz: f32,
    ex: f32,
    ey: f32,
    ez: f32,
    p: [f32; 3],
) -> f32 {
    let min_x = cx - ex;
    let max_x = cx + ex;
    let min_y = cy - ey;
    let max_y = cy + ey;
    let min_z = cz - ez;
    let max_z = cz + ez;
    let dx = if p[0] < min_x {
        min_x - p[0]
    } else if p[0] > max_x {
        p[0] - max_x
    } else {
        0.0
    };
    let dy = if p[1] < min_y {
        min_y - p[1]
    } else if p[1] > max_y {
        p[1] - max_y
    } else {
        0.0
    };
    let dz = if p[2] < min_z {
        min_z - p[2]
    } else if p[2] > max_z {
        p[2] - max_z
    } else {
        0.0
    };
    dx * dx + dy * dy + dz * dz
}

/// Computes `CullingResults.GetShadowCasterBounds` union world AABB natively.
/// Returns `true` and writes `(center, extents)` when at least one shadow caster matches.
pub fn compute_shadow_caster_bounds(
    rw: &mut RenderWorld,
    params: &ShadowCasterBoundsParams,
) -> Option<([f32; 3], [f32; 3])> {
    let transform_measured = params.transform_measured != 0;
    let bounds_measured = params.bounds_measured != 0;
    rw.renderers
        .sync_bounds_and_bvh(transform_measured, bounds_measured);

    let slot_count = rw.renderers.slot_count();
    let mask = params.camera_culling_mask & params.light_culling_mask;
    let scene_mask = if params.scene_culling_mask != 0 {
        params.scene_culling_mask
    } else {
        u64::MAX
    };
    if slot_count == 0 || mask == 0 {
        return None;
    }

    let volume = PlaneSet::<5>::from_planes(
        &params.volume_planes[..(params.volume_plane_count as usize).min(5)],
    );
    let hull = PlaneSet::<18>::from_planes(
        &params.hull_planes[..(params.hull_plane_count as usize).min(18)],
    );
    let cull_pass = rw.lod_groups.next_cull_pass();
    let is_point = params.is_point != 0;
    let check_layer = params.check_layer_distance != 0;
    let spherical = params.layer_cull_spherical != 0;
    let exclude_lightmapped = params.exclude_lightmapped != 0;
    let caster_shadow_mask = (1u8 << 1) | (1u8 << 2) | (1u8 << SHADOW_CASTING_SHADOWS_ONLY);

    let mut any = false;
    let mut union_min = [0.0f32; 3];
    let mut union_max = [0.0f32; 3];
    #[inline]
    fn encapsulate(
        any: &mut bool,
        union_min: &mut [f32; 3],
        union_max: &mut [f32; 3],
        cx: f32,
        cy: f32,
        cz: f32,
        ex: f32,
        ey: f32,
        ez: f32,
    ) {
        let bmin = [cx - ex, cy - ey, cz - ez];
        let bmax = [cx + ex, cy + ey, cz + ez];
        if !*any {
            *union_min = bmin;
            *union_max = bmax;
            *any = true;
        } else {
            for k in 0..3 {
                if bmin[k] < union_min[k] {
                    union_min[k] = bmin[k];
                }
                if bmax[k] > union_max[k] {
                    union_max[k] = bmax[k];
                }
            }
        }
    }

    let use_bvh = rw.renderers.bvh.is_built() && (hull.count > 0 || volume.count > 0 || is_point);
    if !use_bvh {
        for s in 0..slot_count {
            let f = rw.renderers.flags[s];
            if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
                != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
                || (f & (RENDERER_FLAG_FORCE_OFF | RENDERER_FLAG_GPU_DRIVEN)) != 0
                || rw.renderers.shadow_modes[s] == SHADOW_CASTING_OFF
            {
                continue;
            }
            if exclude_lightmapped && (f & RENDERER_FLAG_LIGHTMAPPED) != 0 {
                continue;
            }
            let layer = rw.renderers.layers[s];
            if (mask & (1u32 << layer)) == 0
                || (rw.renderers.scene_culling_masks[s] & scene_mask) == 0
            {
                continue;
            }
            if !rw.lod_groups.renderer_passes_lod(
                rw.renderers.lod_group_slots[s],
                rw.renderers.lod_level_masks[s],
                &params.lod,
                cull_pass,
                transform_measured,
            ) {
                continue;
            }
            let cx = rw.renderers.world_cx[s];
            let cy = rw.renderers.world_cy[s];
            let cz = rw.renderers.world_cz[s];
            let ex = rw.renderers.world_ex[s];
            let ey = rw.renderers.world_ey[s];
            let ez = rw.renderers.world_ez[s];
            if check_layer
                && !within_shadow_layer_distance(
                    layer,
                    &params.effective_layer_distances,
                    spherical,
                    params.cam_pos,
                    params.cam_forward,
                    cx,
                    cy,
                    cz,
                    ex,
                    ey,
                    ez,
                )
            {
                continue;
            }
            if is_point
                && sqr_distance_aabb_point(cx, cy, cz, ex, ey, ez, params.light_pos)
                    > params.range_sq
            {
                continue;
            }
            if volume.count > 0 && !volume.inside_srp_scalar(cx, cy, cz, ex, ey, ez) {
                continue;
            }
            if hull.count > 0 && !hull.inside_srp_scalar(cx, cy, cz, ex, ey, ez) {
                continue;
            }
            encapsulate(
                &mut any,
                &mut union_min,
                &mut union_max,
                cx,
                cy,
                cz,
                ex,
                ey,
                ez,
            );
        }
    } else {
        let all_hull = if hull.count >= 32 {
            u32::MAX
        } else if hull.count > 0 {
            (1u32 << hull.count) - 1
        } else {
            0
        };
        let all_vol = if volume.count > 0 {
            (1u32 << volume.count) - 1
        } else {
            0
        };
        let r = &mut rw.renderers;
        let lods = &mut rw.lod_groups;
        r.bvh_stack.clear();
        if !r.bvh.nodes.is_empty() {
            r.bvh_stack.push((0, (all_vol << 24) | all_hull));
        }

        while let Some((node_idx, packed_planes)) = r.bvh_stack.pop() {
            let node = r.bvh.nodes[node_idx as usize];
            if (node.layer_mask & mask) == 0 || (node.shadow_mode_mask & caster_shadow_mask) == 0 {
                continue;
            }
            if any
                && (node.cx - node.ex) >= union_min[0]
                && (node.cx + node.ex) <= union_max[0]
                && (node.cy - node.ey) >= union_min[1]
                && (node.cy + node.ey) <= union_max[1]
                && (node.cz - node.ez) >= union_min[2]
                && (node.cz + node.ez) <= union_max[2]
            {
                continue;
            }
            if is_point
                && sqr_distance_aabb_point(
                    node.cx,
                    node.cy,
                    node.cz,
                    node.ex,
                    node.ey,
                    node.ez,
                    params.light_pos,
                ) > params.range_sq
            {
                continue;
            }
            let active_vol = packed_planes >> 24;
            let active_hull = packed_planes & 0x00FF_FFFF;
            let next_vol = if active_vol != 0 {
                let Some(nv) = volume.test_bvh_node(&node, active_vol) else {
                    continue;
                };
                nv
            } else {
                0
            };
            let next_hull = if active_hull != 0 {
                let Some(nh) = hull.test_bvh_node(&node, active_hull) else {
                    continue;
                };
                nh
            } else {
                0
            };
            if node.count == 0 {
                let next_packed = (next_vol << 24) | next_hull;
                let left = node.first;
                r.bvh_stack.push((left + 1, next_packed));
                r.bvh_stack.push((left, next_packed));
            } else {
                let start = node.first as usize;
                let end = start + node.count as usize;
                let mut hit_mask = if next_vol != 0 {
                    volume.test_leaf_simd(
                        &r.bvh.leaf_cx[start..end],
                        &r.bvh.leaf_cy[start..end],
                        &r.bvh.leaf_cz[start..end],
                        &r.bvh.leaf_ex[start..end],
                        &r.bvh.leaf_ey[start..end],
                        &r.bvh.leaf_ez[start..end],
                        next_vol,
                        false,
                    )
                } else {
                    (1u32 << (end - start)) - 1
                };
                if hit_mask != 0 && next_hull != 0 {
                    hit_mask &= hull.test_leaf_simd(
                        &r.bvh.leaf_cx[start..end],
                        &r.bvh.leaf_cy[start..end],
                        &r.bvh.leaf_cz[start..end],
                        &r.bvh.leaf_ex[start..end],
                        &r.bvh.leaf_ey[start..end],
                        &r.bvh.leaf_ez[start..end],
                        next_hull,
                        false,
                    );
                }
                while hit_mask != 0 {
                    let lane = hit_mask.trailing_zeros() as usize;
                    hit_mask &= hit_mask - 1;
                    let s = r.bvh.leaf_slots[start + lane] as usize;
                    if r.shadow_modes[s] == SHADOW_CASTING_OFF {
                        continue;
                    }
                    if exclude_lightmapped && (r.flags[s] & RENDERER_FLAG_LIGHTMAPPED) != 0 {
                        continue;
                    }
                    let layer = r.layers[s];
                    if (mask & (1u32 << layer)) == 0 || (r.scene_culling_masks[s] & scene_mask) == 0
                    {
                        continue;
                    }
                    let cx = r.world_cx[s];
                    let cy = r.world_cy[s];
                    let cz = r.world_cz[s];
                    let ex = r.world_ex[s];
                    let ey = r.world_ey[s];
                    let ez = r.world_ez[s];
                    if check_layer
                        && !within_shadow_layer_distance(
                            layer,
                            &params.effective_layer_distances,
                            spherical,
                            params.cam_pos,
                            params.cam_forward,
                            cx,
                            cy,
                            cz,
                            ex,
                            ey,
                            ez,
                        )
                    {
                        continue;
                    }
                    if is_point
                        && sqr_distance_aabb_point(cx, cy, cz, ex, ey, ez, params.light_pos)
                            > params.range_sq
                    {
                        continue;
                    }
                    if !lods.renderer_passes_lod(
                        r.lod_group_slots[s],
                        r.lod_level_masks[s],
                        &params.lod,
                        cull_pass,
                        transform_measured,
                    ) {
                        continue;
                    }
                    encapsulate(
                        &mut any,
                        &mut union_min,
                        &mut union_max,
                        cx,
                        cy,
                        cz,
                        ex,
                        ey,
                        ez,
                    );
                }
            }
        }

        for &slot in r
            .bvh
            .empty_slots
            .iter()
            .chain(r.bvh.non_finite_slots.iter())
        {
            let s = slot as usize;
            let f = r.flags[s];
            if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE))
                != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE)
                || (f & (RENDERER_FLAG_FORCE_OFF | RENDERER_FLAG_GPU_DRIVEN)) != 0
                || r.shadow_modes[s] == SHADOW_CASTING_OFF
            {
                continue;
            }
            if exclude_lightmapped && (f & RENDERER_FLAG_LIGHTMAPPED) != 0 {
                continue;
            }
            let layer = r.layers[s];
            if (mask & (1u32 << layer)) == 0 || (r.scene_culling_masks[s] & scene_mask) == 0 {
                continue;
            }
            if !lods.renderer_passes_lod(
                r.lod_group_slots[s],
                r.lod_level_masks[s],
                &params.lod,
                cull_pass,
                transform_measured,
            ) {
                continue;
            }
            let cx = r.world_cx[s];
            let cy = r.world_cy[s];
            let cz = r.world_cz[s];
            let ex = r.world_ex[s];
            let ey = r.world_ey[s];
            let ez = r.world_ez[s];
            if check_layer
                && !within_shadow_layer_distance(
                    layer,
                    &params.effective_layer_distances,
                    spherical,
                    params.cam_pos,
                    params.cam_forward,
                    cx,
                    cy,
                    cz,
                    ex,
                    ey,
                    ez,
                )
            {
                continue;
            }
            if is_point
                && sqr_distance_aabb_point(cx, cy, cz, ex, ey, ez, params.light_pos)
                    > params.range_sq
            {
                continue;
            }
            if volume.count > 0 && !volume.inside_srp_scalar(cx, cy, cz, ex, ey, ez) {
                continue;
            }
            if hull.count > 0 && !hull.inside_srp_scalar(cx, cy, cz, ex, ey, ez) {
                continue;
            }
            encapsulate(
                &mut any,
                &mut union_min,
                &mut union_max,
                cx,
                cy,
                cz,
                ex,
                ey,
                ez,
            );
        }
    }

    if !any {
        return None;
    }
    let center = [
        (union_min[0] + union_max[0]) * 0.5,
        (union_min[1] + union_max[1]) * 0.5,
        (union_min[2] + union_max[2]) * 0.5,
    ];
    let extents = [
        (union_max[0] - union_min[0]) * 0.5,
        (union_max[1] - union_min[1]) * 0.5,
        (union_max[2] - union_min[2]) * 0.5,
    ];
    Some((center, extents))
}

// =========================================================================
// Built-in RP Shadow Casters (`FrameBuilder.Shadows.CollectCasters`)
// =========================================================================

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct BuiltinShadowCullParams {
    pub camera_culling_mask: u32,
    pub light_culling_mask: u32,
    pub lod: NativeLodParams,
    pub is_directional: i32,
    pub light_pos: [f32; 3],
    pub range_sq: f32,
    pub plane_count: u32,
    pub swept_planes: [NativePlane; 6],
    pub effective_layer_distances: [f32; 32],
    pub has_layer_distances: i32,
    pub layer_cull_spherical: i32,
    pub rendering_measured: i32,
    pub cam_pos: [f32; 3],
    pub cam_forward: [f32; 3],
    pub frame_count: i32,
    pub transform_measured: i32,
    pub bounds_measured: i32,
    pub scene_culling_mask: u64,
}

/// Executes Built-in RP shadow caster culling (`FrameBuilder.Shadows.CollectCasters`).
/// Bit 31 of `out_visible[i]` marks whether `seen == true` (for `MarkRendered`), vs included
/// only because `!TrustsBounds`.
pub fn cull_builtin_shadow_casters(
    rw: &mut RenderWorld,
    params: &BuiltinShadowCullParams,
    out_visible: &mut [u32],
    out_newly_visible: &mut [u32],
) -> CullCounts {
    let transform_measured = params.transform_measured != 0;
    let bounds_measured = params.bounds_measured != 0;
    rw.renderers
        .sync_bounds_and_bvh(transform_measured, bounds_measured);

    let slot_count = rw.renderers.slot_count();
    let mask = params.camera_culling_mask & params.light_culling_mask;
    let scene_mask = if params.scene_culling_mask != 0 {
        params.scene_culling_mask
    } else {
        u64::MAX
    };
    let mut counts = CullCounts::default();
    if slot_count == 0 || mask == 0 {
        return counts;
    }

    let planes =
        PlaneSet::<6>::from_planes(&params.swept_planes[..(params.plane_count as usize).min(6)]);
    let cull_pass = rw.lod_groups.next_cull_pass();
    let is_dir = params.is_directional != 0;
    let has_dist = params.has_layer_distances != 0;
    let spherical = params.layer_cull_spherical != 0;
    let rendering_measured = params.rendering_measured != 0;
    let frame_count = params.frame_count;
    let caster_shadow_mask = (1u8 << 1) | (1u8 << 2) | (1u8 << SHADOW_CASTING_SHADOWS_ONLY);

    let check_dist = |layer: u8, cx: f32, cy: f32, cz: f32, ex: f32, ey: f32, ez: f32| -> bool {
        if !has_dist {
            return true;
        }
        if rendering_measured {
            within_shadow_layer_distance(
                layer,
                &params.effective_layer_distances,
                spherical,
                params.cam_pos,
                params.cam_forward,
                cx,
                cy,
                cz,
                ex,
                ey,
                ez,
            )
        } else {
            within_camera_layer_distance(
                layer,
                &params.effective_layer_distances,
                spherical,
                false,
                params.cam_pos,
                params.cam_forward,
                cx,
                cy,
                cz,
                ex,
                ey,
                ez,
            )
        }
    };

    let use_bvh = rw.renderers.bvh.is_built();
    if !use_bvh {
        let vis_cap = out_visible.len();
        let new_cap = out_newly_visible.len();
        for s in 0..slot_count {
            let f = rw.renderers.flags[s];
            if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE | RENDERER_FLAG_MESH_LIKE_SHADOW))
                != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE | RENDERER_FLAG_MESH_LIKE_SHADOW)
                || (f & RENDERER_FLAG_FORCE_OFF) != 0
                || rw.renderers.shadow_modes[s] == SHADOW_CASTING_OFF
            {
                continue;
            }
            let layer = rw.renderers.layers[s];
            if (mask & (1u32 << layer)) == 0
                || (rw.renderers.scene_culling_masks[s] & scene_mask) == 0
            {
                continue;
            }
            if !rw.lod_groups.renderer_passes_lod(
                rw.renderers.lod_group_slots[s],
                rw.renderers.lod_level_masks[s],
                &params.lod,
                cull_pass,
                transform_measured,
            ) {
                continue;
            }
            let cx = rw.renderers.world_cx[s];
            let cy = rw.renderers.world_cy[s];
            let cz = rw.renderers.world_cz[s];
            let ex = rw.renderers.world_ex[s];
            let ey = rw.renderers.world_ey[s];
            let ez = rw.renderers.world_ez[s];
            let seen = if (f & RENDERER_FLAG_NOTHING_TO_DRAW) != 0 {
                false
            } else if !check_dist(layer, cx, cy, cz, ex, ey, ez) {
                false
            } else if is_empty_extents(ex, ey, ez) {
                true
            } else if is_dir {
                planes.inside_plus_scalar(cx, cy, cz, ex, ey, ez)
            } else {
                sqr_distance_aabb_point(cx, cy, cz, ex, ey, ez, params.light_pos) <= params.range_sq
            };
            if !seen && (f & RENDERER_FLAG_TRUSTS_BOUNDS) != 0 {
                continue;
            }
            if (counts.visible_count as usize) < vis_cap {
                out_visible[counts.visible_count as usize] =
                    (s as u32) | if seen { BUILTIN_VISIBLE_IN_VIEW_BIT } else { 0 };
            }
            counts.visible_count += 1;
            if seen {
                rw.renderers.rendered_frames[s] = frame_count;
                if (f & RENDERER_FLAG_VISIBLE) == 0 {
                    rw.renderers.flags[s] = f | RENDERER_FLAG_VISIBLE;
                    if (counts.newly_visible_count as usize) < new_cap {
                        out_newly_visible[counts.newly_visible_count as usize] = s as u32;
                    }
                    counts.newly_visible_count += 1;
                }
            }
        }
        return counts;
    }

    let words = slot_count.div_ceil(64);
    ensure_bitset(&mut rw.renderers.visible_bits, slot_count);
    ensure_bitset(&mut rw.renderers.in_view_bits, slot_count);

    let r = &mut rw.renderers;
    let lods = &mut rw.lod_groups;
    let all_planes = if is_dir && planes.count > 0 {
        (1u32 << planes.count) - 1
    } else {
        0
    };
    r.bvh_stack.clear();
    if !r.bvh.nodes.is_empty() {
        r.bvh_stack.push((0, all_planes));
    }

    while let Some((node_idx_u32, active_planes)) = r.bvh_stack.pop() {
        let node_idx = node_idx_u32 as usize;
        let node = r.bvh.nodes[node_idx];
        if (node.layer_mask & mask) == 0 || (node.shadow_mode_mask & caster_shadow_mask) == 0 {
            continue;
        }
        let next_planes = if is_dir {
            let Some(np) = planes.test_bvh_node(&node, active_planes) else {
                continue;
            };
            np
        } else {
            if sqr_distance_aabb_point(
                node.cx,
                node.cy,
                node.cz,
                node.ex,
                node.ey,
                node.ez,
                params.light_pos,
            ) > params.range_sq
            {
                continue;
            }
            0
        };
        if node.count == 0 {
            let left = node.first;
            r.bvh_stack.push((left + 1, next_planes));
            r.bvh_stack.push((left, next_planes));
        } else {
            let start = node.first as usize;
            let end = start + node.count as usize;
            let mut hit_mask = if is_dir {
                planes.test_leaf_simd(
                    &r.bvh.leaf_cx[start..end],
                    &r.bvh.leaf_cy[start..end],
                    &r.bvh.leaf_cz[start..end],
                    &r.bvh.leaf_ex[start..end],
                    &r.bvh.leaf_ey[start..end],
                    &r.bvh.leaf_ez[start..end],
                    next_planes,
                    true,
                )
            } else {
                (1u32 << (end - start)) - 1
            };
            while hit_mask != 0 {
                let lane = hit_mask.trailing_zeros() as usize;
                hit_mask &= hit_mask - 1;
                let s = r.bvh.leaf_slots[start + lane] as usize;
                let f = r.flags[s];
                if (f & RENDERER_FLAG_MESH_LIKE_SHADOW) == 0
                    || (f & RENDERER_FLAG_NOTHING_TO_DRAW) != 0
                    || r.shadow_modes[s] == SHADOW_CASTING_OFF
                {
                    continue;
                }
                let layer = r.layers[s];
                if (mask & (1u32 << layer)) == 0 || (r.scene_culling_masks[s] & scene_mask) == 0 {
                    continue;
                }
                let cx = r.world_cx[s];
                let cy = r.world_cy[s];
                let cz = r.world_cz[s];
                let ex = r.world_ex[s];
                let ey = r.world_ey[s];
                let ez = r.world_ez[s];
                if !check_dist(layer, cx, cy, cz, ex, ey, ez) {
                    continue;
                }
                if !is_dir
                    && sqr_distance_aabb_point(cx, cy, cz, ex, ey, ez, params.light_pos)
                        > params.range_sq
                {
                    continue;
                }
                if !lods.renderer_passes_lod(
                    r.lod_group_slots[s],
                    r.lod_level_masks[s],
                    &params.lod,
                    cull_pass,
                    transform_measured,
                ) {
                    continue;
                }
                set_bit(&mut r.visible_bits, s);
                set_bit(&mut r.in_view_bits, s);
            }
        }
    }

    for &slot in r
        .bvh
        .empty_slots
        .iter()
        .chain(r.bvh.non_finite_slots.iter())
        .chain(r.gpu_driven_slots.iter())
        .chain(r.untrusted_camera_slots.iter())
    {
        let s = slot as usize;
        let f = r.flags[s];
        if (f & (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE | RENDERER_FLAG_MESH_LIKE_SHADOW))
            != (RENDERER_FLAG_ALIVE | RENDERER_FLAG_ACTIVE | RENDERER_FLAG_MESH_LIKE_SHADOW)
            || (f & RENDERER_FLAG_FORCE_OFF) != 0
            || r.shadow_modes[s] == SHADOW_CASTING_OFF
        {
            continue;
        }
        let layer = r.layers[s];
        if (mask & (1u32 << layer)) == 0 || (r.scene_culling_masks[s] & scene_mask) == 0 {
            continue;
        }
        if !lods.renderer_passes_lod(
            r.lod_group_slots[s],
            r.lod_level_masks[s],
            &params.lod,
            cull_pass,
            transform_measured,
        ) {
            continue;
        }
        let cx = r.world_cx[s];
        let cy = r.world_cy[s];
        let cz = r.world_cz[s];
        let ex = r.world_ex[s];
        let ey = r.world_ey[s];
        let ez = r.world_ez[s];
        let seen = if (f & RENDERER_FLAG_NOTHING_TO_DRAW) != 0 {
            false
        } else if !check_dist(layer, cx, cy, cz, ex, ey, ez) {
            false
        } else if is_empty_extents(ex, ey, ez) {
            true
        } else if is_dir {
            planes.inside_plus_scalar(cx, cy, cz, ex, ey, ez)
        } else {
            sqr_distance_aabb_point(cx, cy, cz, ex, ey, ez, params.light_pos) <= params.range_sq
        };
        if seen {
            set_bit(&mut r.visible_bits, s);
            set_bit(&mut r.in_view_bits, s);
        } else if (f & RENDERER_FLAG_TRUSTS_BOUNDS) == 0 {
            set_bit(&mut r.visible_bits, s);
        }
    }

    let vis_cap = out_visible.len();
    let new_cap = out_newly_visible.len();
    for w in 0..words {
        let mut word = r.visible_bits[w];
        let seen_word = r.in_view_bits[w];
        let base = w * 64;
        while word != 0 {
            let bit = word.trailing_zeros() as usize;
            word &= word - 1;
            let s = base + bit;
            let seen = (seen_word & (1u64 << bit)) != 0;
            if (counts.visible_count as usize) < vis_cap {
                out_visible[counts.visible_count as usize] =
                    (s as u32) | if seen { BUILTIN_VISIBLE_IN_VIEW_BIT } else { 0 };
            }
            counts.visible_count += 1;
            if seen {
                r.rendered_frames[s] = frame_count;
                let f = r.flags[s];
                if (f & RENDERER_FLAG_VISIBLE) == 0 {
                    r.flags[s] = f | RENDERER_FLAG_VISIBLE;
                    if (counts.newly_visible_count as usize) < new_cap {
                        out_newly_visible[counts.newly_visible_count as usize] = s as u32;
                    }
                    counts.newly_visible_count += 1;
                }
            }
        }
    }

    counts
}

// =========================================================================
// Native `CullingGroup` Sphere / Distance-Band Evaluation
// =========================================================================

/// Mirrors `UnityEngine.BoundingSphere` layout (`position: Vector3, radius: float`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeBoundingSphere {
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub radius: f32,
}

/// Mirrors `UnityEngine.CullingGroupEvent` layout (`index: int, prev: byte, curr: byte`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct NativeCullingGroupEvent {
    pub index: i32,
    pub prev_state: u8,
    pub this_state: u8,
    pub _pad: [u8; 2],
}

const CULLING_GROUP_VISIBLE_BIT: u8 = 1 << 7;
const CULLING_GROUP_DISTANCE_MASK: u8 = (1 << 7) - 1;

/// Evaluates `CullingGroup` spheres natively, updating `states` and `sent_states` in place and
/// emitting state-change events into `out_events`.
///
/// Returns the total number of state-change events emitted (may exceed `out_events.len()`, in
/// which case `out_events` holds the prefix; callers size `out_events` to `count` for single-pass
/// zero-allocation evaluation).
#[allow(clippy::too_many_arguments)]
pub fn evaluate_culling_group(
    spheres: &[NativeBoundingSphere],
    states: &mut [u8],
    sent_states: &mut [u8],
    planes: &[NativePlane; 6],
    distances: &[f32],
    reference_point: [f32; 3],
    has_target_camera: bool,
    out_events: &mut [NativeCullingGroupEvent],
) -> u32 {
    let count = spheres.len().min(states.len()).min(sent_states.len());
    let dist_len = distances.len();
    let rx = reference_point[0];
    let ry = reference_point[1];
    let rz = reference_point[2];

    if !has_target_camera {
        for i in 0..count {
            let s = spheres[i];
            let dx = s.x - rx;
            let dy = s.y - ry;
            let dz = s.z - rz;
            let d = (dx * dx + dy * dy + dz * dz).sqrt() - s.radius;
            let mut band = 0usize;
            while band < dist_len && d > distances[band] {
                band += 1;
            }
            states[i] = (states[i] & CULLING_GROUP_VISIBLE_BIT)
                | ((band as u8) & CULLING_GROUP_DISTANCE_MASK);
        }
        return 0;
    }

    let mut emitted = 0u32;
    let out_cap = out_events.len();
    let p0 = planes[0];
    let p1 = planes[1];
    let p2 = planes[2];
    let p3 = planes[3];
    let p4 = planes[4];
    let p5 = planes[5];

    for i in 0..count {
        let s = spheres[i];
        let dx = s.x - rx;
        let dy = s.y - ry;
        let dz = s.z - rz;
        let d = (dx * dx + dy * dy + dz * dz).sqrt() - s.radius;
        let mut band = 0usize;
        while band < dist_len && d > distances[band] {
            band += 1;
        }

        let neg_r = -s.radius;
        let visible = (dist_len == 0 || band < dist_len)
            && !((p0.nx * s.x + p0.ny * s.y + p0.nz * s.z) + p0.distance < neg_r)
            && !((p1.nx * s.x + p1.ny * s.y + p1.nz * s.z) + p1.distance < neg_r)
            && !((p2.nx * s.x + p2.ny * s.y + p2.nz * s.z) + p2.distance < neg_r)
            && !((p3.nx * s.x + p3.ny * s.y + p3.nz * s.z) + p3.distance < neg_r)
            && !((p4.nx * s.x + p4.ny * s.y + p4.nz * s.z) + p4.distance < neg_r)
            && !((p5.nx * s.x + p5.ny * s.y + p5.nz * s.z) + p5.distance < neg_r);

        let state = (if visible {
            CULLING_GROUP_VISIBLE_BIT
        } else {
            0
        }) | ((band as u8) & CULLING_GROUP_DISTANCE_MASK);
        states[i] = state;
        let prev = sent_states[i];
        if state != prev {
            if (emitted as usize) < out_cap {
                out_events[emitted as usize] = NativeCullingGroupEvent {
                    index: i as i32,
                    prev_state: prev,
                    this_state: state,
                    _pad: [0; 2],
                };
            }
            emitted += 1;
            sent_states[i] = state;
        }
    }
    emitted
}

// =========================================================================
// Bulk `ObjectDispatcher.GetTransformChangesAndClear` Gather from `TransformWorld`
// =========================================================================

pub const TRANSFORM_DISPATCH_GLOBAL_TRS: i32 = 0;
pub const TRANSFORM_DISPATCH_LOCAL_TRS: i32 = 1;
pub const TRANSFORM_DISPATCH_PARENT: i32 = 2;

/// Gathers `GlobalTRS` (`localToWorldMatrix`), `LocalTRS` (`localPosition`, `localRotation`,
/// `localScale`), or `Parent` (`parentInstanceId`) directly from `TransformWorld` SoA columns
/// into caller-provided `NativeArray` buffers in one native pass.
#[allow(clippy::too_many_arguments)]
pub unsafe fn gather_transform_dispatch(
    headers: *const *mut TransformHierarchyHeader,
    slots: *const u32,
    count: u32,
    tracking_type: i32,
    transform_measured: bool,
    out_matrices: *mut [f32; 16],
    out_positions: *mut [f32; 3],
    out_rotations: *mut [f32; 4],
    out_scales: *mut [f32; 3],
    out_parent_ids: *mut i32,
) {
    let n = count as usize;
    if n == 0 || headers.is_null() || slots.is_null() {
        return;
    }
    match tracking_type {
        TRANSFORM_DISPATCH_GLOBAL_TRS => {
            if out_matrices.is_null() {
                return;
            }
            for i in 0..n {
                // SAFETY: caller passes valid parallel arrays of length `count`.
                let h = unsafe { *headers.add(i) };
                let slot = unsafe { *slots.add(i) };
                if h.is_null() {
                    unsafe { *out_matrices.add(i) = crate::math::MAT4_IDENTITY };
                    continue;
                }
                unsafe {
                    if slot < (*h).count {
                        if (*(*h).node_flags.add(slot as usize) & NODE_FLAG_WORLD_DIRTY) != 0 {
                            hierarchy::ensure_world(&mut *h, slot, transform_measured);
                        }
                        *out_matrices.add(i) = *(*h).local_to_world.add(slot as usize);
                    } else {
                        *out_matrices.add(i) = crate::math::MAT4_IDENTITY;
                    }
                }
            }
        }
        TRANSFORM_DISPATCH_LOCAL_TRS => {
            if out_positions.is_null() || out_rotations.is_null() || out_scales.is_null() {
                return;
            }
            for i in 0..n {
                let h = unsafe { *headers.add(i) };
                let slot = unsafe { *slots.add(i) };
                if h.is_null() {
                    unsafe {
                        *out_positions.add(i) = [0.0; 3];
                        *out_rotations.add(i) = crate::math::QUAT_IDENTITY;
                        *out_scales.add(i) = [1.0; 3];
                    }
                    continue;
                }
                unsafe {
                    if slot < (*h).count {
                        let idx = slot as usize;
                        *out_positions.add(i) = *(*h).local_pos.add(idx);
                        *out_rotations.add(i) = *(*h).local_rot.add(idx);
                        *out_scales.add(i) = *(*h).local_scale.add(idx);
                    } else {
                        *out_positions.add(i) = [0.0; 3];
                        *out_rotations.add(i) = crate::math::QUAT_IDENTITY;
                        *out_scales.add(i) = [1.0; 3];
                    }
                }
            }
        }
        TRANSFORM_DISPATCH_PARENT => {
            if out_parent_ids.is_null() {
                return;
            }
            for i in 0..n {
                let h = unsafe { *headers.add(i) };
                let slot = unsafe { *slots.add(i) };
                if h.is_null() {
                    unsafe { *out_parent_ids.add(i) = 0 };
                    continue;
                }
                unsafe {
                    if slot < (*h).count {
                        let p = *(*h).parent_idx.add(slot as usize);
                        if p >= 0 && (p as u32) < (*h).count {
                            *out_parent_ids.add(i) = *(*h).instance_ids.add(p as usize);
                        } else {
                            *out_parent_ids.add(i) = 0;
                        }
                    } else {
                        *out_parent_ids.add(i) = 0;
                    }
                }
            }
        }
        _ => {}
    }
}
