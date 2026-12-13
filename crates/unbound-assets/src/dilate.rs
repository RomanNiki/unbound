//! The jump flood the Unity Editor fills empty texels with: the texture importer's "Alpha is
//! Transparency" and the sprite atlas packer's border fill both find, for every texel that is
//! not solid, the nearest solid texel this way (Unity 6000.0.71f1, tests/projects/textureimport
//! and tests/projects/spriteatlas).

/// No solid texel reached.
pub const NONE: (u16, u16) = (u16::MAX, u16::MAX);

/// Tile side for tiled jump flooding. With a bounded halo (at most `TILE`), each tile uses two
/// small scratch buffers reused across the whole image rather than two full-image seed grids.
const TILE: usize = 256;

/// Packed `(sx, sy)` seed: `((sy as u32) << 16) | (sx as u32)`, or `PACKED_NONE`.
const PACKED_NONE: u32 = u32::MAX;

#[inline(always)]
fn pack_seed(x: usize, y: usize) -> u32 {
    ((y as u32) << 16) | (x as u32)
}

#[inline(always)]
fn unpack_seed(seed: u32) -> (u16, u16) {
    ((seed & 0xffff) as u16, (seed >> 16) as u16)
}

#[inline(always)]
fn packed_distance(seed: u32, gx: u32, gy: u32) -> u32 {
    (seed & 0xffff).abs_diff(gx) + (seed >> 16).abs_diff(gy)
}

#[inline(always)]
fn consider_seed(seed: u32, gx: u32, gy: u32, best: &mut u32, best_distance: &mut u32) {
    if seed != PACKED_NONE {
        let d = packed_distance(seed, gx, gy);
        if d < *best_distance {
            *best = seed;
            *best_distance = d;
        }
    }
}

/// Runs the jump flood in bounded-memory tiles and invokes `visit(ctx, x, y, seed)` for every
/// non-solid texel `(x, y)` that reaches a solid texel `seed` (rows bottom-up, `y = 0` first).
///
/// Each texel starts with itself if `solid(ctx, x, y)`, then for steps
/// `k = min(max(w, h) / 2, max_step)`, `k / 2`, ..., 1 looks at its own candidate and those of
/// the texels `k` left, right, below and above (in that order), keeping the first one nearest in
/// Manhattan distance; a solid texel keeps itself. Coordinates are 16-bit with 0xffff for none:
/// images of 0xffff texels or more on a side are not flooded.
///
/// `visit` may mutate `ctx` (for example, writing dilated RGB into transparent pixels) as long
/// as `solid(ctx, x, y)` remains invariant for every texel across tiles.
pub fn jump_flood_with<C: ?Sized>(
    width: usize,
    height: usize,
    max_step: usize,
    ctx: &mut C,
    mut solid: impl FnMut(&C, usize, usize) -> bool,
    mut visit: impl FnMut(&mut C, usize, usize, (u16, u16)),
) {
    let (w, h) = (width, height);
    if w == 0 || h == 0 || w > 0xfffe || h > 0xfffe {
        return;
    }
    let mut steps = [0usize; 16];
    let mut step_count = 0usize;
    let mut step = (w.max(h) / 2).min(max_step);
    while step > 0 {
        steps[step_count] = step;
        step_count += 1;
        step /= 2;
    }
    if step_count == 0 {
        return;
    }
    let steps = &steps[..step_count];
    // Across all passes, a texel can only read from within `total_halo` texels on each axis.
    let total_halo: usize = steps.iter().sum();
    let (tile_w, tile_h) = if total_halo <= TILE {
        (w.min(TILE), h.min(TILE))
    } else {
        (w, h)
    };

    let mut cur: Vec<u32> = Vec::new();
    let mut next: Vec<u32> = Vec::new();

    for ty0 in (0..h).step_by(tile_h) {
        let ty1 = (ty0 + tile_h).min(h);
        for tx0 in (0..w).step_by(tile_w) {
            let tx1 = (tx0 + tile_w).min(w);

            let mut any_empty = false;
            'scan: for y in ty0..ty1 {
                for x in tx0..tx1 {
                    if !solid(ctx, x, y) {
                        any_empty = true;
                        break 'scan;
                    }
                }
            }
            if !any_empty {
                continue;
            }

            let ex0 = tx0.saturating_sub(total_halo);
            let ex1 = (tx1 + total_halo).min(w);
            let ey0 = ty0.saturating_sub(total_halo);
            let ey1 = (ty1 + total_halo).min(h);
            let ew = ex1 - ex0;
            let eh = ey1 - ey0;
            let len = ew * eh;

            cur.resize(len, PACKED_NONE);
            next.resize(len, PACKED_NONE);

            let mut any_solid = false;
            for ly in 0..eh {
                let gy = ey0 + ly;
                let row = &mut cur[ly * ew..(ly + 1) * ew];
                let gy_hi = (gy as u32) << 16;
                for (lx, slot) in row.iter_mut().enumerate() {
                    let gx = ex0 + lx;
                    if solid(ctx, gx, gy) {
                        *slot = gy_hi | (gx as u32);
                        any_solid = true;
                    } else {
                        *slot = PACKED_NONE;
                    }
                }
            }
            if !any_solid {
                continue;
            }

            let mut rem = total_halo;
            for &k in steps {
                rem -= k;
                let ax0 = tx0.saturating_sub(rem) - ex0;
                let ax1 = (tx1 + rem).min(w) - ex0;
                let ay0 = ty0.saturating_sub(rem) - ey0;
                let ay1 = (ty1 + rem).min(h) - ey0;
                let k_rows = k * ew;
                let mid_lo = k.saturating_sub(ex0).clamp(ax0, ax1);
                let mid_hi = w.saturating_sub(k).saturating_sub(ex0).clamp(mid_lo, ax1);
                let cur_slice = cur.as_slice();
                let next_slice = next.as_mut_slice();
                for ly in ay0..ay1 {
                    let gy = ey0 + ly;
                    let gy_u32 = gy as u32;
                    let gy_hi = gy_u32 << 16;
                    let row = ly * ew;
                    let has_below = gy >= k;
                    let has_above = gy + k < h;

                    // Left border where `gx < k`.
                    for lx in ax0..mid_lo {
                        let gx = ex0 + lx;
                        let gx_u32 = gx as u32;
                        let idx = row + lx;
                        let mut best = cur_slice[idx];
                        if best != (gy_hi | gx_u32) {
                            let mut best_distance = if best == PACKED_NONE {
                                u32::MAX
                            } else {
                                packed_distance(best, gx_u32, gy_u32)
                            };
                            if gx + k < w {
                                consider_seed(
                                    cur_slice[idx + k],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                            }
                            if has_below {
                                consider_seed(
                                    cur_slice[idx - k_rows],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                            }
                            if has_above {
                                consider_seed(
                                    cur_slice[idx + k_rows],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                            }
                        }
                        next_slice[idx] = best;
                    }

                    // Interior where both `gx >= k` and `gx + k < w`.
                    if has_below && has_above {
                        for lx in mid_lo..mid_hi {
                            let gx_u32 = (ex0 + lx) as u32;
                            let idx = row + lx;
                            let mut best = cur_slice[idx];
                            if best != (gy_hi | gx_u32) {
                                let mut best_distance = if best == PACKED_NONE {
                                    u32::MAX
                                } else {
                                    packed_distance(best, gx_u32, gy_u32)
                                };
                                // Exact candidate order: (-k, 0), (+k, 0), (0, -k), (0, +k).
                                consider_seed(
                                    cur_slice[idx - k],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                                consider_seed(
                                    cur_slice[idx + k],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                                consider_seed(
                                    cur_slice[idx - k_rows],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                                consider_seed(
                                    cur_slice[idx + k_rows],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                            }
                            next_slice[idx] = best;
                        }
                    } else {
                        for lx in mid_lo..mid_hi {
                            let gx_u32 = (ex0 + lx) as u32;
                            let idx = row + lx;
                            let mut best = cur_slice[idx];
                            if best != (gy_hi | gx_u32) {
                                let mut best_distance = if best == PACKED_NONE {
                                    u32::MAX
                                } else {
                                    packed_distance(best, gx_u32, gy_u32)
                                };
                                consider_seed(
                                    cur_slice[idx - k],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                                consider_seed(
                                    cur_slice[idx + k],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                                if has_below {
                                    consider_seed(
                                        cur_slice[idx - k_rows],
                                        gx_u32,
                                        gy_u32,
                                        &mut best,
                                        &mut best_distance,
                                    );
                                }
                                if has_above {
                                    consider_seed(
                                        cur_slice[idx + k_rows],
                                        gx_u32,
                                        gy_u32,
                                        &mut best,
                                        &mut best_distance,
                                    );
                                }
                            }
                            next_slice[idx] = best;
                        }
                    }

                    // Right border where `gx + k >= w`.
                    for lx in mid_hi..ax1 {
                        let gx = ex0 + lx;
                        let gx_u32 = gx as u32;
                        let idx = row + lx;
                        let mut best = cur_slice[idx];
                        if best != (gy_hi | gx_u32) {
                            let mut best_distance = if best == PACKED_NONE {
                                u32::MAX
                            } else {
                                packed_distance(best, gx_u32, gy_u32)
                            };
                            if gx >= k {
                                consider_seed(
                                    cur_slice[idx - k],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                            }
                            if has_below {
                                consider_seed(
                                    cur_slice[idx - k_rows],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                            }
                            if has_above {
                                consider_seed(
                                    cur_slice[idx + k_rows],
                                    gx_u32,
                                    gy_u32,
                                    &mut best,
                                    &mut best_distance,
                                );
                            }
                        }
                        next_slice[idx] = best;
                    }
                }
                std::mem::swap(&mut cur, &mut next);
            }

            for y in ty0..ty1 {
                let row = (y - ey0) * ew;
                for x in tx0..tx1 {
                    let seed = cur[row + (x - ex0)];
                    if seed != PACKED_NONE && seed != pack_seed(x, y) {
                        visit(ctx, x, y, unpack_seed(seed));
                    }
                }
            }
        }
    }
}

/// The solid texel each texel of a `width` x `height` image (bottom-up rows, `y = 0` first)
/// takes its colour from, or [`NONE`]. See [`jump_flood_with`] for the step schedule and
/// tie-breaking rules.
pub fn jump_flood(
    width: usize,
    height: usize,
    max_step: usize,
    solid: impl Fn(usize, usize) -> bool,
) -> Vec<(u16, u16)> {
    let mut seeds = vec![NONE; width * height];
    if width == 0 || height == 0 || width > 0xfffe || height > 0xfffe {
        return seeds;
    }
    for y in 0..height {
        for x in 0..width {
            if solid(x, y) {
                seeds[y * width + x] = (x as u16, y as u16);
            }
        }
    }
    jump_flood_with(
        width,
        height,
        max_step,
        &mut seeds,
        |_, x, y| solid(x, y),
        |seeds, x, y, seed| seeds[y * width + x] = seed,
    );
    seeds
}

#[cfg(test)]
mod tests {
    use super::*;

    fn distance((sx, sy): (u16, u16), x: usize, y: usize) -> usize {
        sx.abs_diff(x as u16) as usize + sy.abs_diff(y as u16) as usize
    }

    /// Straightforward full-image reference jump flood for equivalence testing.
    fn reference_jump_flood(
        width: usize,
        height: usize,
        max_step: usize,
        solid: impl Fn(usize, usize) -> bool,
    ) -> Vec<(u16, u16)> {
        let (w, h) = (width, height);
        if w == 0 || h == 0 || w > 0xfffe || h > 0xfffe {
            return vec![NONE; w * h];
        }
        let mut seeds: Vec<(u16, u16)> = vec![NONE; w * h];
        for y in 0..h {
            for x in 0..w {
                if solid(x, y) {
                    seeds[y * w + x] = (x as u16, y as u16);
                }
            }
        }
        let mut next = seeds.clone();
        let mut step = (w.max(h) / 2).min(max_step);
        while step > 0 {
            let k = step as isize;
            for y in 0..h {
                for x in 0..w {
                    let mut best = seeds[y * w + x];
                    if best != (x as u16, y as u16) {
                        let mut best_distance = if best == NONE {
                            usize::MAX
                        } else {
                            distance(best, x, y)
                        };
                        for (dx, dy) in [(-k, 0), (k, 0), (0, -k), (0, k)] {
                            let (nx, ny) = (x as isize + dx, y as isize + dy);
                            if nx < 0 || ny < 0 || nx >= w as isize || ny >= h as isize {
                                continue;
                            }
                            let seed = seeds[ny as usize * w + nx as usize];
                            if seed == NONE {
                                continue;
                            }
                            let d = distance(seed, x, y);
                            if d < best_distance {
                                (best, best_distance) = (seed, d);
                            }
                        }
                    }
                    next[y * w + x] = best;
                }
            }
            std::mem::swap(&mut seeds, &mut next);
            step /= 2;
        }
        seeds
    }

    #[test]
    fn floods_nearest_solid_within_the_step_reach() {
        // One solid texel at x = 0 of a 16 x 1 row; steps 4, 2, 1 reach 7 texels.
        let seeds = jump_flood(16, 1, 4, |x, _| x == 0);
        for (x, seed) in seeds.iter().enumerate() {
            assert_eq!(*seed == (0, 0), x <= 7, "{x}");
        }
        // Ties keep the first candidate (left before right).
        let seeds = jump_flood(5, 1, 4, |x, _| x == 0 || x == 4);
        assert_eq!(seeds[2], (0, 0));
        assert_eq!(jump_flood(0, 4, 4, |_, _| true), Vec::new());
        assert!(jump_flood(3, 2, 4, |_, _| false).iter().all(|s| *s == NONE));
    }

    #[test]
    fn tiled_jump_flood_matches_reference_across_boundaries_and_shapes() {
        // Sizes that straddle TILE (256), non-square shapes, 1x1, thin islands, edges and ties.
        let cases: &[(usize, usize, usize)] = &[
            (1, 1, 16),
            (2, 1, 16),
            (1, 3, 16),
            (3, 2, 0),
            (16, 16, 4),
            (64, 64, 16),
            (255, 257, 16),
            (256, 256, 16),
            (257, 257, 16),
            (520, 300, 16),
            (300, 520, 4),
            (530, 19, 16),
            (19, 530, 16),
        ];
        for &(w, h, max_step) in cases {
            // Pattern with opaque blocks, transparent voids, 1px thin islands straddling x=256/y=256,
            // and symmetric tie pairs across tile seams.
            let mask: Vec<bool> = (0..w * h)
                .map(|i| {
                    let (x, y) = (i % w, i / w);
                    let hash = (x.wrapping_mul(73856093) ^ y.wrapping_mul(19349663)) % 997;
                    hash < 7
                        || (x == 255 && y % 17 == 0)
                        || (x == 256 && y % 23 == 0)
                        || (y == 255 && x % 19 == 0)
                        || (x == 0 && y == 0)
                        || (x + 1 == w && y + 1 == h)
                        || ((240..272).contains(&x) && (240..272).contains(&y) && (x + y) % 13 == 0)
                })
                .collect();
            let expected = reference_jump_flood(w, h, max_step, |x, y| mask[y * w + x]);
            let actual = jump_flood(w, h, max_step, |x, y| mask[y * w + x]);
            assert_eq!(actual, expected, "mismatch for {w}x{h} max_step={max_step}");
        }

        // All-opaque and all-transparent across multiple tiles.
        for all_solid in [true, false] {
            let expected = reference_jump_flood(520, 300, 16, |_, _| all_solid);
            let actual = jump_flood(520, 300, 16, |_, _| all_solid);
            assert_eq!(actual, expected, "all_solid={all_solid}");
        }
    }
}
