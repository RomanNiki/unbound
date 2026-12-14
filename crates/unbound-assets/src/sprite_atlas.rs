//! Sprite Atlas packing as the Unity 6000.0.71f1 Editor packs atlases before it enters Play
//! mode (tests/projects/spriteatlas): where each sprite goes on which page, and the pages'
//! pixels.
//!
//! The layout:
//! - Sprites are ordered by their secondary-texture hash (0 for none), then by texture rect area
//!   (largest first), then by texture (by GUID; on one texture by the FNV-1a hash of the name).
//! - Each sprite's mask is its render mesh rasterized over the texture rect's pixel bounds (the
//!   whole covered box unless the atlas packs tightly), grown by the padding towards +x and +y.
//! - A sprite tries the pages from the last to the first, then opens a new page, where it goes to
//!   the origin. On a page it searches a power-of-two region that starts at the region already
//!   used: 50 random positions (a xorshift128 generator seeded from the MD4 of the previous
//!   sprite's seed and this one's rect size), each one narrowing the search to below the last
//!   free one, then one corner position; the region grows by doubling until the page size. A free
//!   position slides towards the origin, diagonally, then left, then down. With rotation allowed
//!   a position that does not fit as is is tried flipped horizontally, vertically, then both.
//! - Mask bits may hang off a page's right or top edge by less than the padding.
//! - A page's texture is the power of two around its sprites (at least 32). The sprites' texels
//!   are copied under their masks, then the empty texels within 7 texels of a sprite take the
//!   colour of the nearest sprite texel (a jump flood of steps 4, 2, 1).
use std::cmp::Ordering;

pub mod definition;

/// The largest jump of the border fill.
const FILL_MAX_STEP: usize = 4;
/// Random positions tried in each search region.
const RANDOM_TRIES: u32 = 50;
/// The smallest page texture side.
const MIN_PAGE_SIZE: i32 = 32;
/// The generator's seeding multiplier (the Mersenne Twister's).
const SEED_MULTIPLIER: u32 = 0x6c07_8965;

/// An atlas's packing settings.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, serde::Serialize, serde::Deserialize)]
pub struct PackSettings {
    /// The page size (the target's maximum texture size).
    pub max_size: u32,
    pub padding: u32,
    /// Positions are multiples of this (`blockOffset`; 0 reads as 1).
    pub block_offset: u32,
    pub allow_rotation: bool,
    pub tight: bool,
    /// The texture format needs square textures (PVRTC).
    pub square: bool,
    /// `enableAlphaDilation`: the border fill copies colour only, the filled texels stay
    /// transparent (otherwise it copies the whole texel).
    pub alpha_dilation: bool,
}

/// A sprite to pack.
#[derive(Debug, Clone, Copy)]
pub struct PackSprite<'a> {
    pub name: &'a str,
    /// The texture's GUID and which texture it is among the inputs (same index, same texture).
    pub texture_guid: u128,
    pub texture: usize,
    /// The hash of the sprite's secondary textures (0 without any).
    pub secondary_hash: u64,
    /// The source texture's size.
    pub texture_size: [u32; 2],
    /// `textureRect` in the source texture's pixels.
    pub rect: [f32; 4],
    /// The render data's `uvTransform`: (pixels per unit, x offset, pixels per unit, y offset),
    /// mapping a vertex to texture pixels.
    pub uv_transform: [f32; 4],
    /// The render mesh: vertices in units from the pivot.
    pub vertices: &'a [[f32; 2]],
    pub indices: &'a [u16],
}

/// Packing failed before anything was placed.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum PackError {
    /// A sprite's rect is larger than the page: the size the atlas would need.
    Oversize { needed: u32 },
}

/// SpritePackingRotation.
pub mod rotation {
    pub const NONE: u8 = 0;
    pub const FLIP_HORIZONTAL: u8 = 1;
    pub const FLIP_VERTICAL: u8 = 2;
    pub const ROTATE_180: u8 = 3;
}

/// Where a sprite went.
#[derive(Debug, Clone, Copy, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub struct Placement {
    pub page: u32,
    /// The mask's position on the page.
    pub x: i32,
    pub y: i32,
    /// [`rotation`].
    pub rotation: u8,
    /// The mask's origin in the source texture (the rect's pixel bounds).
    pub origin: [i32; 2],
}

/// Packed sprites.
#[derive(Debug, Clone)]
pub struct Layout {
    /// The sprites (input indices) in packing order.
    pub order: Vec<usize>,
    /// By input index.
    pub placements: Vec<Placement>,
    /// Page texture sizes.
    pub pages: Vec<[u32; 2]>,
    /// The rotated (unpadded) masks, by input index.
    masks: Vec<Bits>,
    /// The source textures' sizes, by input index.
    sources: Vec<[u32; 2]>,
}

impl Layout {
    /// The sprite's `textureRect` in its page.
    pub fn texture_rect(&self, sprite: usize, rect: [f32; 4]) -> [f32; 4] {
        let p = &self.placements[sprite];
        [
            rect[0] + p.x as f32 - p.origin[0] as f32,
            rect[1] + p.y as f32 - p.origin[1] as f32,
            rect[2],
            rect[3],
        ]
    }

    /// The sprite's `uvTransform` in its page (unflipped: the flips apply to the UVs).
    pub fn uv_transform(&self, sprite: usize, uv_transform: [f32; 4]) -> [f32; 4] {
        let p = &self.placements[sprite];
        [
            uv_transform[0],
            p.x as f32 + uv_transform[1] - p.origin[0] as f32,
            uv_transform[2],
            p.y as f32 + uv_transform[3] - p.origin[1] as f32,
        ]
    }

    /// A page's RGBA8 texels (rows bottom-up). `source(i)` is sprite `i`'s texture as RGBA8,
    /// rows bottom-up, of its [`PackSprite::texture_size`].
    pub fn page_pixels<'s>(
        &self,
        page: u32,
        settings: &PackSettings,
        source: impl Fn(usize) -> &'s [u8],
    ) -> Vec<u8> {
        let [w, h] = self.pages[page as usize];
        let (w, h) = (w as usize, h as usize);
        let mut out = vec![0u8; w * h * 4];
        let mut solid = vec![false; w * h];
        for (i, p) in self.placements.iter().enumerate() {
            if p.page != page {
                continue;
            }
            let mask = &self.masks[i];
            let texels = source(i);
            let [tw, th] = self.sources[i].map(|v| v as usize);
            if texels.len() < tw * th * 4 {
                continue;
            }
            // Fast path: unrotated sprite whose mask lies completely within both page and source
            // texture copies contiguous 1-bit runs via slice `copy_from_slice` and `fill(true)`.
            if p.rotation == rotation::NONE
                && p.x >= 0
                && p.y >= 0
                && (p.x + mask.w) as usize <= w
                && (p.y + mask.h) as usize <= h
                && p.origin[0] >= 0
                && p.origin[1] >= 0
                && (p.origin[0] + mask.w) as usize <= tw
                && (p.origin[1] + mask.h) as usize <= th
            {
                let px0 = p.x as usize;
                let py0 = p.y as usize;
                let ox0 = p.origin[0] as usize;
                let oy0 = p.origin[1] as usize;
                let mw = mask.w as usize;
                for row in 0..mask.h {
                    let row_words = mask.row(row);
                    let dy_base = (py0 + row as usize) * w + px0;
                    let sy_base = (oy0 + row as usize) * tw + ox0;
                    let mut col = 0usize;
                    while col < mw {
                        let w_idx = col / 64;
                        let bit = col % 64;
                        let mut word = row_words[w_idx] >> bit;
                        if word == 0 {
                            col = (w_idx + 1) * 64;
                            continue;
                        }
                        let skip = word.trailing_zeros() as usize;
                        col += skip;
                        if col >= mw {
                            break;
                        }
                        let run_start = col;
                        word >>= skip;
                        let mut run_len = word.trailing_ones() as usize;
                        col += run_len;
                        // Extend contiguous 1-bit run across full 64-bit words.
                        while col < mw && col % 64 == 0 {
                            let next_word = row_words[col / 64];
                            if next_word == u64::MAX {
                                col += 64;
                                run_len += 64;
                            } else {
                                let more = next_word.trailing_ones() as usize;
                                run_len += more;
                                break;
                            }
                        }
                        let run_end = (run_start + run_len).min(mw);
                        let count = run_end - run_start;
                        let d0 = dy_base + run_start;
                        let s0 = sy_base + run_start;
                        solid[d0..d0 + count].fill(true);
                        out[d0 * 4..(d0 + count) * 4]
                            .copy_from_slice(&texels[s0 * 4..(s0 + count) * 4]);
                        col = run_end;
                    }
                }
                continue;
            }
            for row in 0..mask.h {
                for col in 0..mask.w {
                    if !mask.get(col, row) {
                        continue;
                    }
                    let (dx, dy) = (p.x + col, p.y + row);
                    let sx =
                        if matches!(p.rotation, rotation::FLIP_HORIZONTAL | rotation::ROTATE_180) {
                            mask.w - 1 - col
                        } else {
                            col
                        } + p.origin[0];
                    let sy = if matches!(p.rotation, rotation::FLIP_VERTICAL | rotation::ROTATE_180)
                    {
                        mask.h - 1 - row
                    } else {
                        row
                    } + p.origin[1];
                    if dx < 0 || dy < 0 || dx as usize >= w || dy as usize >= h {
                        continue;
                    }
                    let d = dy as usize * w + dx as usize;
                    // The burned-in masks are the fill's solid texels, also where the source
                    // texel is missing.
                    solid[d] = true;
                    if sx < 0 || sy < 0 || sx as usize >= tw || sy as usize >= th {
                        continue;
                    }
                    let s = (sy as usize * tw + sx as usize) * 4;
                    out[d * 4..d * 4 + 4].copy_from_slice(&texels[s..s + 4]);
                }
            }
        }
        let alpha_dilation = settings.alpha_dilation;
        crate::dilate::jump_flood_with(
            w,
            h,
            FILL_MAX_STEP,
            &mut out,
            |_, x, y| solid[y * w + x],
            |out, x, y, (sx, sy)| {
                let i = (y * w + x) * 4;
                let s = (sy as usize * w + sx as usize) * 4;
                let color: [u8; 4] = out[s..s + 4].try_into().unwrap();
                out[i..i + 3].copy_from_slice(&color[..3]);
                out[i + 3] = if alpha_dilation { 0 } else { color[3] };
            },
        );
        out
    }
}

/// The packing order: by [`PackSprite::secondary_hash`] ascending (0 for sprites without secondary
/// textures first), then by area (largest first), then by texture (matches the Unity 6000.0.71f1
/// Editor, tests/projects/spriteatlassecondary).
fn compare(a: &PackSprite, b: &PackSprite) -> Ordering {
    a.secondary_hash
        .cmp(&b.secondary_hash)
        .then_with(|| {
            let area = |s: &PackSprite| s.rect[2] * s.rect[3];
            area(b).partial_cmp(&area(a)).unwrap_or(Ordering::Equal)
        })
        .then_with(|| compare_texture_only(a, b))
}

/// Sprites by texture: one texture's by the FNV-1a hash of their names (signed), others by
/// their textures' GUIDs. (Secondary textures do not take part: the order `GetSprites` lists
/// sprites of different sets in is unmeasured.)
fn compare_texture_only(a: &PackSprite, b: &PackSprite) -> Ordering {
    if a.texture == b.texture {
        (fnv1a(a.name) as i32).cmp(&(fnv1a(b.name) as i32))
    } else {
        guid_words(a.texture_guid)
            .cmp(&guid_words(b.texture_guid))
            .then(a.texture.cmp(&b.texture))
    }
}

/// The sprites by texture, as `SpriteAtlas.GetSprites` lists an atlas's packed sprites.
pub fn texture_order(sprites: &[PackSprite]) -> Vec<usize> {
    let mut order: Vec<usize> = (0..sprites.len()).collect();
    order.sort_by(|&a, &b| compare_texture_only(&sprites[a], &sprites[b]));
    order
}

/// FNV-1a, 32 bits.
fn fnv1a(text: &str) -> u32 {
    text.bytes()
        .fold(0x811c_9dc5, |h, b| (h ^ b as u32).wrapping_mul(0x0100_0193))
}

/// The packer's key for a sprite's secondary textures (0 when it has none): the sorted,
/// deduplicated property names folded with CityHash64-with-seed in the high 32 bits and the
/// xxHash32 of the sprite texture's GUID words in the low 32 bits (matches the Unity 6000.0.71f1
/// Editor, tests/projects/spriteatlassecondary).
pub fn secondary_hash<'a>(names: impl IntoIterator<Item = &'a str>, texture_guid: u128) -> u64 {
    const XXH_SEED: u32 = 0x8f37_154b;
    let mut keyed: Vec<(u32, &str)> = names
        .into_iter()
        .map(|name| (xxh32(name.as_bytes(), XXH_SEED), name))
        .collect();
    if keyed.is_empty() {
        return 0;
    }
    keyed.sort_unstable_by_key(|&(h, _)| h);
    keyed.dedup_by_key(|&mut (h, _)| h);
    let mut hi = 0u64;
    for (_, name) in keyed {
        hi = cityhash64_with_seed(name.as_bytes(), hi);
    }
    if hi == 0 {
        return 0;
    }
    let words = guid_words(texture_guid);
    let mut guid_bytes = [0u8; 16];
    for (i, word) in words.iter().enumerate() {
        guid_bytes[i * 4..i * 4 + 4].copy_from_slice(&word.to_le_bytes());
    }
    let lo = xxh32(&guid_bytes, XXH_SEED) as u64;
    ((hi & 0xffff_ffff) << 32) | lo
}

/// xxHash32.
fn xxh32(data: &[u8], seed: u32) -> u32 {
    const P1: u32 = 0x9e37_79b1;
    const P2: u32 = 0x85eb_ca77;
    const P3: u32 = 0xc2b2_ae3d;
    const P4: u32 = 0x27d4_eb2f;
    const P5: u32 = 0x1656_67b1;
    let read32 = |i: usize| u32::from_le_bytes(data[i..i + 4].try_into().unwrap());
    let round = |acc: u32, lane: u32| {
        acc.wrapping_add(lane.wrapping_mul(P2))
            .rotate_left(13)
            .wrapping_mul(P1)
    };
    let n = data.len();
    let mut i = 0;
    let mut h = if n >= 16 {
        let mut v1 = seed.wrapping_add(P1).wrapping_add(P2);
        let mut v2 = seed.wrapping_add(P2);
        let mut v3 = seed;
        let mut v4 = seed.wrapping_sub(P1);
        while i + 16 <= n {
            v1 = round(v1, read32(i));
            v2 = round(v2, read32(i + 4));
            v3 = round(v3, read32(i + 8));
            v4 = round(v4, read32(i + 12));
            i += 16;
        }
        v1.rotate_left(1)
            .wrapping_add(v2.rotate_left(7))
            .wrapping_add(v3.rotate_left(12))
            .wrapping_add(v4.rotate_left(18))
    } else {
        seed.wrapping_add(P5)
    };
    h = h.wrapping_add(n as u32);
    while i + 4 <= n {
        h = h
            .wrapping_add(read32(i).wrapping_mul(P3))
            .rotate_left(17)
            .wrapping_mul(P4);
        i += 4;
    }
    while i < n {
        h = h
            .wrapping_add((data[i] as u32).wrapping_mul(P5))
            .rotate_left(11)
            .wrapping_mul(P1);
        i += 1;
    }
    h ^= h >> 15;
    h = h.wrapping_mul(P2);
    h ^= h >> 13;
    h = h.wrapping_mul(P3);
    h ^ (h >> 16)
}

/// CityHash64 with a single seed (CityHash64WithSeed).
fn cityhash64_with_seed(data: &[u8], seed: u64) -> u64 {
    const K2: u64 = 0x9ae1_6a3b_2f90_404f;
    city_hash_len_16(cityhash64(data).wrapping_sub(K2), seed)
}

fn city_hash_len_16(u: u64, v: u64) -> u64 {
    city_hash_len_16_mul(u, v, 0x9ddf_ea08_eb38_2d69)
}

fn city_hash_len_16_mul(u: u64, v: u64, mul: u64) -> u64 {
    let mut a = (u ^ v).wrapping_mul(mul);
    a ^= a >> 47;
    let mut b = (v ^ a).wrapping_mul(mul);
    b ^= b >> 47;
    b.wrapping_mul(mul)
}

fn cityhash64(data: &[u8]) -> u64 {
    const K0: u64 = 0xc3a5_c85c_97cb_3127;
    const K1: u64 = 0xb492_b66f_be98_f273;
    const K2: u64 = 0x9ae1_6a3b_2f90_404f;
    let shift_mix = |v: u64| v ^ (v >> 47);
    let read64 = |i: usize| u64::from_le_bytes(data[i..i + 8].try_into().unwrap());
    let read32 = |i: usize| u32::from_le_bytes(data[i..i + 4].try_into().unwrap()) as u64;
    let weak_hash_len_32 = |i: usize, mut a: u64, mut b: u64| -> (u64, u64) {
        let w = read64(i);
        let x = read64(i + 8);
        let y = read64(i + 16);
        let z = read64(i + 24);
        a = a.wrapping_add(w);
        b = b.wrapping_add(a).wrapping_add(z).rotate_right(21);
        let c = a;
        a = a.wrapping_add(x).wrapping_add(y);
        b = b.wrapping_add(a.rotate_right(44));
        (a.wrapping_add(z), b.wrapping_add(c))
    };
    let n = data.len();
    if n <= 16 {
        if n >= 8 {
            let mul = K2.wrapping_add((n as u64) * 2);
            let a = read64(0).wrapping_add(K2);
            let b = read64(n - 8);
            let c = b.rotate_right(37).wrapping_mul(mul).wrapping_add(a);
            let d = a.rotate_right(25).wrapping_add(b).wrapping_mul(mul);
            return city_hash_len_16_mul(c, d, mul);
        }
        if n >= 4 {
            let mul = K2.wrapping_add((n as u64) * 2);
            let a = read32(0);
            return city_hash_len_16_mul((n as u64).wrapping_add(a << 3), read32(n - 4), mul);
        }
        if n > 0 {
            let a = data[0] as u32;
            let b = data[n >> 1] as u32;
            let c = data[n - 1] as u32;
            let y = a.wrapping_add(b << 8) as u64;
            let z = (n as u32).wrapping_add(c << 2) as u64;
            return shift_mix(y.wrapping_mul(K2) ^ z.wrapping_mul(K0)).wrapping_mul(K2);
        }
        return K2;
    }
    if n <= 32 {
        let mul = K2.wrapping_add((n as u64) * 2);
        let a = read64(0).wrapping_mul(K1);
        let b = read64(8);
        let c = read64(n - 8).wrapping_mul(mul);
        let d = read64(n - 16).wrapping_mul(K2);
        return city_hash_len_16_mul(
            a.wrapping_add(b)
                .rotate_right(43)
                .wrapping_add(c.rotate_right(30))
                .wrapping_add(d),
            a.wrapping_add(b.wrapping_add(K2).rotate_right(18))
                .wrapping_add(c),
            mul,
        );
    }
    if n <= 64 {
        let mul = K2.wrapping_add((n as u64) * 2);
        let mut a = read64(0).wrapping_mul(K2);
        let b = read64(8);
        let c = read64(n - 24);
        let d = read64(n - 32);
        let e = read64(16).wrapping_mul(K2);
        let f = read64(24).wrapping_mul(9);
        let g = read64(n - 8);
        let h = read64(n - 16).wrapping_mul(mul);
        let u = a
            .wrapping_add(g)
            .rotate_right(43)
            .wrapping_add(b.rotate_right(30).wrapping_add(c).wrapping_mul(9));
        let v = (a.wrapping_add(g) ^ d).wrapping_add(f).wrapping_add(1);
        let w = u
            .wrapping_add(v)
            .wrapping_mul(mul)
            .swap_bytes()
            .wrapping_add(h);
        let x = e.wrapping_add(f).rotate_right(42).wrapping_add(c);
        let y = v
            .wrapping_add(w)
            .wrapping_mul(mul)
            .swap_bytes()
            .wrapping_add(g)
            .wrapping_mul(mul);
        let z = e.wrapping_add(f).wrapping_add(c);
        a = x
            .wrapping_add(z)
            .wrapping_mul(mul)
            .wrapping_add(y)
            .swap_bytes()
            .wrapping_add(b);
        let b2 = shift_mix(
            z.wrapping_add(a)
                .wrapping_mul(mul)
                .wrapping_add(d)
                .wrapping_add(h),
        )
        .wrapping_mul(mul);
        return b2.wrapping_add(x);
    }
    let mut x = read64(n - 40);
    let mut y = read64(n - 16).wrapping_add(read64(n - 56));
    let mut z = city_hash_len_16(read64(n - 48).wrapping_add(n as u64), read64(n - 24));
    let mut v = weak_hash_len_32(n - 64, n as u64, z);
    let mut w = weak_hash_len_32(n - 32, y.wrapping_add(K1), x);
    x = x.wrapping_mul(K1).wrapping_add(read64(0));
    let mut len = (n - 1) & !63;
    let mut pos = 0;
    loop {
        x = x
            .wrapping_add(y)
            .wrapping_add(v.0)
            .wrapping_add(read64(pos + 8))
            .rotate_right(37)
            .wrapping_mul(K1);
        y = y
            .wrapping_add(v.1)
            .wrapping_add(read64(pos + 48))
            .rotate_right(42)
            .wrapping_mul(K1);
        x ^= w.1;
        y = y.wrapping_add(v.0).wrapping_add(read64(pos + 40));
        z = z.wrapping_add(w.0).rotate_right(33).wrapping_mul(K1);
        v = weak_hash_len_32(pos, v.1.wrapping_mul(K1), x.wrapping_add(w.0));
        w = weak_hash_len_32(
            pos + 32,
            z.wrapping_add(w.1),
            y.wrapping_add(read64(pos + 16)),
        );
        std::mem::swap(&mut z, &mut x);
        pos += 64;
        len -= 64;
        if len == 0 {
            break;
        }
    }
    city_hash_len_16(
        city_hash_len_16(v.0, w.0)
            .wrapping_add(shift_mix(y).wrapping_mul(K1))
            .wrapping_add(z),
        city_hash_len_16(v.1, w.1).wrapping_add(x),
    )
}

/// A GUID's four 32-bit words, which order textures: each word's nibbles are its group's eight
/// hex digits, the first digit the lowest nibble (matches the Unity 6000.0.71f1 Editor's order,
/// tests/projects/spriteatlas).
pub fn guid_words(guid: u128) -> [u32; 4] {
    let mut words = [0u32; 4];
    for (i, word) in words.iter_mut().enumerate() {
        let digits = (guid >> (96 - 32 * i)) as u32;
        // Digit j of the group (from the left) is nibble j of the word.
        for j in 0..8 {
            let digit = (digits >> (28 - 4 * j)) & 0xf;
            *word |= digit << (4 * j);
        }
    }
    words
}

/// The search's random generator: xorshift128, its state seeded from one word by the Mersenne
/// Twister's recurrence.
struct Rng([u32; 4]);

impl Rng {
    fn new(seed: u32) -> Self {
        let mut s = [seed, 0, 0, 0];
        for i in 1..4 {
            s[i] = s[i - 1].wrapping_mul(SEED_MULTIPLIER).wrapping_add(1);
        }
        Self(s)
    }

    fn next(&mut self) -> u32 {
        let [x, y, z, w] = self.0;
        let t = x ^ (x << 11);
        let next = t ^ w ^ (t >> 8) ^ (w >> 19);
        self.0 = [y, z, w, next];
        next
    }

    /// A position in `0..range / step` (negative for a negative range; 0 without drawing for a
    /// range under one step).
    fn coordinate(&mut self, range: i32, step: i32) -> i32 {
        let n = range / step;
        match n.cmp(&0) {
            Ordering::Greater => (self.next() % n as u32) as i32,
            Ordering::Less => -((self.next() % n.unsigned_abs()) as i32),
            Ordering::Equal => 0,
        }
    }
}

/// The seed of a sprite's search: the MD4 of the previous seed and the rect's size (each as
/// thousandths).
fn seed(previous: u32, width: f32, height: f32) -> u32 {
    let mut message = Vec::with_capacity(20);
    message.extend_from_slice(&previous.to_le_bytes());
    for v in [width, height] {
        message.extend_from_slice(&float_feed(v));
    }
    let digest = unbound_project::md4::md4(&message);
    let word = |i: usize| u32::from_le_bytes(digest[i * 4..i * 4 + 4].try_into().unwrap());
    word(0) ^ word(1) ^ word(2) ^ word(3)
}

/// How a float enters the hash: finite values as thousandths (64-bit), infinities as text.
fn float_feed(v: f32) -> Vec<u8> {
    if v == f32::NEG_INFINITY {
        b"-inf".to_vec()
    } else if v < f32::INFINITY {
        ((v as f64 * 1000.0) as i64).to_le_bytes().to_vec()
    } else {
        b"+inf".to_vec()
    }
}

/// The smallest power of two above `v` (`v` = 2^k - 1 gives 2^k).
fn power_of_two_above(v: i32) -> i32 {
    let mut v = v as u32;
    v |= v >> 16;
    v |= v >> 8;
    v |= v >> 4;
    v |= v >> 2;
    v |= v >> 1;
    v.wrapping_add(1) as i32
}

/// The smallest power of two at or above `v` (at least 1).
fn power_of_two_at_least(v: i32) -> i32 {
    power_of_two_above(v - 1)
}

/// A bit grid, rows bottom-up.
#[derive(Debug, Clone, PartialEq, Eq)]
struct Bits {
    w: i32,
    h: i32,
    words: usize,
    data: Vec<u64>,
}

impl Bits {
    fn new(w: i32, h: i32) -> Self {
        let (w, h) = (w.max(0), h.max(0));
        let words = (w as usize).div_ceil(64).max(1);
        Self {
            w,
            h,
            words,
            data: vec![0; words * h as usize],
        }
    }

    fn get(&self, x: i32, y: i32) -> bool {
        self.data[y as usize * self.words + x as usize / 64] >> (x % 64) & 1 != 0
    }

    fn set(&mut self, x: i32, y: i32) {
        self.data[y as usize * self.words + x as usize / 64] |= 1 << (x % 64);
    }

    fn row(&self, y: i32) -> &[u64] {
        &self.data[y as usize * self.words..(y as usize + 1) * self.words]
    }

    fn row_mut(&mut self, y: i32) -> &mut [u64] {
        let start = y as usize * self.words;
        &mut self.data[start..start + self.words]
    }

    /// Sets every bit in `x0..=x1` on row `y` at word granularity.
    fn set_span(&mut self, y: i32, x0: i32, x1: i32) {
        if x0 > x1 {
            return;
        }
        let (x0, x1) = (x0 as usize, x1 as usize);
        let w0 = x0 / 64;
        let w1 = x1 / 64;
        let b0 = x0 % 64;
        let b1 = x1 % 64;
        let row = self.row_mut(y);
        if w0 == w1 {
            let count = b1 - b0 + 1;
            let mask = if count == 64 {
                u64::MAX
            } else {
                ((1u64 << count) - 1) << b0
            };
            row[w0] |= mask;
        } else {
            row[w0] |= u64::MAX << b0;
            for slot in &mut row[w0 + 1..w1] {
                *slot = u64::MAX;
            }
            let end_mask = if b1 == 63 {
                u64::MAX
            } else {
                (1u64 << (b1 + 1)) - 1
            };
            row[w1] |= end_mask;
        }
    }

    /// Bits `start..start + 64` of row `y` when `start = word * 64 + bit` (`bit < 64`).
    /// Assumes no bits at or beyond `self.w` are set in `self.data`.
    #[inline(always)]
    fn window_word(&self, y: i32, word: usize, bit: u32) -> u64 {
        let row = self.row(y);
        let low = row.get(word).copied().unwrap_or(0) >> bit;
        if bit == 0 {
            low
        } else {
            low | (row.get(word + 1).copied().unwrap_or(0) << (64 - bit))
        }
    }

    /// The highest set column of row `y`.
    fn last_set(&self, y: i32) -> Option<i32> {
        let row = self.row(y);
        row.iter()
            .enumerate()
            .rev()
            .find(|(_, w)| **w != 0)
            .map(|(i, w)| i as i32 * 64 + 63 - w.leading_zeros() as i32)
    }

    fn first_set(&self, y: i32) -> Option<i32> {
        let row = self.row(y);
        row.iter()
            .enumerate()
            .find(|(_, w)| **w != 0)
            .map(|(i, w)| i as i32 * 64 + w.trailing_zeros() as i32)
    }

    /// This grid mirrored as [`rotation`] says, using word-level bit reversal and row copies.
    fn rotated(&self, rotation: u8) -> Bits {
        if rotation == rotation::NONE {
            return self.clone();
        }
        let mut out = Bits::new(self.w, self.h);
        if self.w == 0 || self.h == 0 {
            return out;
        }
        let flip_x = matches!(rotation, rotation::FLIP_HORIZONTAL | rotation::ROTATE_180);
        let flip_y = matches!(rotation, rotation::FLIP_VERTICAL | rotation::ROTATE_180);
        if !flip_x {
            // Pure vertical flip: copy rows in reverse order.
            for y in 0..self.h {
                let ty = self.h - 1 - y;
                out.row_mut(ty).copy_from_slice(self.row(y));
            }
            return out;
        }
        let words = self.words;
        let pad_bits = (words * 64 - self.w as usize) as u32;
        for y in 0..self.h {
            let ty = if flip_y { self.h - 1 - y } else { y };
            let src = self.row(y);
            let dst = out.row_mut(ty);
            if pad_bits == 0 {
                for i in 0..words {
                    dst[i] = src[words - 1 - i].reverse_bits();
                }
            } else {
                let inv = 64 - pad_bits;
                for i in 0..words {
                    let lo = src[words - 1 - i].reverse_bits() >> pad_bits;
                    let hi = if i + 1 < words {
                        src[words - 2 - i].reverse_bits() << inv
                    } else {
                        0
                    };
                    dst[i] = lo | hi;
                }
            }
        }
        out
    }

    /// This grid `pad` larger, each set bit spread `pad` times to its right, upper-right and
    /// upper neighbours, computed separably at word granularity in `O(log(pad) * h * words)`.
    fn padded(&self, pad: i32) -> Bits {
        let pad = pad.max(0);
        let mut out = Bits::new(self.w + pad, self.h + pad);
        if self.w == 0 || self.h == 0 {
            return out;
        }
        for y in 0..self.h {
            let src = self.row(y);
            out.row_mut(y)[..self.words].copy_from_slice(src);
        }
        if pad == 0 {
            return out;
        }
        // Horizontal dilation by `pad` via binary doubling shifts on rows `0..self.h`.
        let out_words = out.words;
        let mut cur = 1i32;
        while cur <= pad {
            let shift = cur.min(pad + 1 - cur) as usize;
            let word_shift = shift / 64;
            let bit_shift = (shift % 64) as u32;
            for y in 0..self.h {
                let row = out.row_mut(y);
                for dst in (word_shift..out_words).rev() {
                    let src_idx = dst - word_shift;
                    let mut val = row[src_idx] << bit_shift;
                    if bit_shift != 0 && src_idx > 0 {
                        val |= row[src_idx - 1] >> (64 - bit_shift);
                    }
                    row[dst] |= val;
                }
            }
            cur += shift as i32;
        }
        // Vertical dilation by `pad` via binary doubling row-ORs.
        let mut cur_y = 1i32;
        while cur_y <= pad {
            let step = cur_y.min(pad + 1 - cur_y);
            for y in (step..out.h).rev() {
                let src_start = (y - step) as usize * out_words;
                let dst_start = y as usize * out_words;
                for w in 0..out_words {
                    out.data[dst_start + w] |= out.data[src_start + w];
                }
            }
            cur_y += step;
        }
        out
    }
}

/// A padded sprite mask with precomputed per-row set-bit bounds for fast overlap checks and burns.
#[derive(Clone)]
struct PaddedMask {
    bits: Bits,
    row_first: Vec<i32>,
    row_last: Vec<i32>,
    min_y: i32,
    max_y: i32,
    max_last: i32,
}

impl PaddedMask {
    fn from_bits(bits: Bits) -> Self {
        let h = bits.h as usize;
        let mut row_first = vec![-1i32; h];
        let mut row_last = vec![-1i32; h];
        let mut min_y = bits.h;
        let mut max_y = -1i32;
        let mut max_last = -1i32;
        for y in 0..bits.h {
            if let (Some(first), Some(last)) = (bits.first_set(y), bits.last_set(y)) {
                row_first[y as usize] = first;
                row_last[y as usize] = last;
                if min_y == bits.h {
                    min_y = y;
                }
                max_y = y;
                max_last = max_last.max(last);
            }
        }
        Self {
            bits,
            row_first,
            row_last,
            min_y,
            max_y,
            max_last,
        }
    }
}

/// A sprite being placed: its padded mask and the flips tried so far.
struct Candidate {
    padded: [Option<PaddedMask>; 4],
    rotation: u8,
}

impl Candidate {
    fn variant(&mut self, rotation: u8) -> &PaddedMask {
        if self.padded[rotation as usize].is_none() {
            let rotated = self.padded[0].as_ref().unwrap().bits.rotated(rotation);
            self.padded[rotation as usize] = Some(PaddedMask::from_bits(rotated));
        }
        self.padded[rotation as usize].as_ref().unwrap()
    }
}

/// A page being filled.
struct Page {
    bits: Bits,
    /// The highest column and row its sprites use (without their padding).
    used: [i32; 2],
}

/// Whether `mask` at (`x`, `y`) overlaps the page: an occupied bit, or a bit off the page beyond
/// the padding's overhang.
fn overlaps(mask: &PaddedMask, page: &Bits, pad: i32, x: i32, y: i32) -> bool {
    if x < 0 || y < 0 {
        return true;
    }
    if mask.min_y > mask.max_y {
        return false;
    }
    let x_word = x as usize / 64;
    let x_bit = (x as u32) % 64;
    // Fast path: every non-empty row lies below `page.h`.
    if y + mask.max_y < page.h {
        if x + mask.max_last >= page.w + pad {
            return true;
        }
        let max_col_on_page = page.w - 1 - x;
        if max_col_on_page < 0 {
            return false;
        }
        for row in mask.min_y..=mask.max_y {
            let last = mask.row_last[row as usize];
            if last < 0 {
                continue;
            }
            let first = mask.row_first[row as usize];
            if first > max_col_on_page {
                continue;
            }
            let py = y + row;
            let m_row = mask.bits.row(row);
            let w_start = first as usize / 64;
            let w_end = last.min(max_col_on_page) as usize / 64;
            for w_idx in w_start..=w_end {
                let m_word = m_row[w_idx];
                if m_word != 0 && (m_word & page.window_word(py, x_word + w_idx, x_bit)) != 0 {
                    return true;
                }
            }
        }
        return false;
    }
    // Boundary path: some non-empty rows reach or exceed `page.h`.
    let max_col_on_page = page.w - 1 - x;
    for row in mask.min_y..=mask.max_y {
        let last = mask.row_last[row as usize];
        if last < 0 {
            continue;
        }
        let first = mask.row_first[row as usize];
        let py = y + row;
        if py >= page.h {
            // Rows above the page: only bits within the padding band above it are allowed,
            // except those also within the band to its right.
            if py - page.h < pad {
                continue;
            }
            if x + first < page.w || x + last >= page.w + pad {
                return true;
            }
            continue;
        }
        if x + last >= page.w + pad {
            return true;
        }
        if first > max_col_on_page {
            continue;
        }
        let m_row = mask.bits.row(row);
        let w_start = first as usize / 64;
        let w_end = last.min(max_col_on_page) as usize / 64;
        for w_idx in w_start..=w_end {
            let m_word = m_row[w_idx];
            if m_word != 0 && (m_word & page.window_word(py, x_word + w_idx, x_bit)) != 0 {
                return true;
            }
        }
    }
    false
}

fn burn(page: &mut Page, mask: &PaddedMask, pad: i32, x: i32, y: i32) {
    if mask.min_y > mask.max_y {
        page.used[0] = page.used[0].max(-pad);
        page.used[1] = page.used[1].max(-pad);
        return;
    }
    let (mut max_x, mut max_y) = (0, 0);
    let page_w = page.bits.w;
    let page_h = page.bits.h;
    let page_words = page.bits.words;
    let last_page_word = (page_w as usize).saturating_sub(1) / 64;
    let tail_bits = (page_w as usize) % 64;
    let last_word_mask = if tail_bits == 0 {
        u64::MAX
    } else {
        (1u64 << tail_bits) - 1
    };
    let x_word = x as usize / 64;
    let x_bit = (x as u32) % 64;
    let row_end = mask.max_y.min(page_h - 1 - y);
    for row in mask.min_y..=row_end {
        let last = mask.row_last[row as usize];
        if last < 0 {
            continue;
        }
        let first = mask.row_first[row as usize];
        if x + first >= page_w {
            continue;
        }
        let py = y + row;
        let m_row = mask.bits.row(row);
        let p_row = page.bits.row_mut(py);
        let w_start = first as usize / 64;
        let w_end = last.min(page_w - 1 - x) as usize / 64;
        let mut row_max_x = -1i32;
        for w_idx in w_start..=w_end {
            let m_word = m_row[w_idx];
            if m_word == 0 {
                continue;
            }
            let dst0 = x_word + w_idx;
            if dst0 < page_words {
                let mut lo = m_word << x_bit;
                if dst0 == last_page_word {
                    lo &= last_word_mask;
                }
                if lo != 0 {
                    p_row[dst0] |= lo;
                    row_max_x = row_max_x.max(dst0 as i32 * 64 + 63 - lo.leading_zeros() as i32);
                }
            }
            if x_bit != 0 {
                let dst1 = dst0 + 1;
                if dst1 < page_words {
                    let mut hi = m_word >> (64 - x_bit);
                    if dst1 == last_page_word {
                        hi &= last_word_mask;
                    }
                    if hi != 0 {
                        p_row[dst1] |= hi;
                        row_max_x =
                            row_max_x.max(dst1 as i32 * 64 + 63 - hi.leading_zeros() as i32);
                    }
                }
            }
        }
        if row_max_x >= 0 {
            max_x = max_x.max(row_max_x);
            max_y = max_y.max(py);
        }
    }
    page.used[0] = page.used[0].max(max_x - pad);
    page.used[1] = page.used[1].max(max_y - pad);
}

/// Tests a position, flipping the mask when rotation is allowed; the fitting flip is kept.
fn fits(candidate: &mut Candidate, page: &Bits, pad: i32, x: i32, y: i32, rotate: bool) -> bool {
    if !overlaps(candidate.variant(rotation::NONE), page, pad, x, y) {
        candidate.rotation = rotation::NONE;
        return true;
    }
    if !rotate {
        return false;
    }
    for r in [
        rotation::FLIP_HORIZONTAL,
        rotation::FLIP_VERTICAL,
        rotation::ROTATE_180,
    ] {
        if !overlaps(candidate.variant(r), page, pad, x, y) {
            candidate.rotation = r;
            return true;
        }
    }
    false
}

/// Searches a position on `page`; `origin` places a page's first sprite at the origin.
fn fit(
    rng: &mut Rng,
    candidate: &mut Candidate,
    size: [i32; 2],
    page: &Page,
    settings: &PackSettings,
    origin: bool,
) -> Option<(i32, i32)> {
    let pad = settings.padding as i32;
    let step = settings.block_offset.max(1) as i32;
    let [w, h] = size;
    let (max_w, max_h) = (page.bits.w, page.bits.h);
    let mut region_w = power_of_two_above(page.used[0]).max(power_of_two_above(w - 1));
    let mut region_h = power_of_two_above(page.used[1]).max(power_of_two_above(h - 1));
    let (x, y) = loop {
        let (rw, rh) = if settings.square {
            let side = region_w.max(region_h);
            (side, side)
        } else {
            (region_w, region_h)
        };
        let (mut cx, mut cy) = (rw - w, rh - h);
        let mut found = false;
        if origin {
            (cx, cy) = (0, 0);
        } else {
            for _ in 0..RANDOM_TRIES {
                let rx = rng.coordinate(cx, step) * step;
                let ry = rng.coordinate(cy, step) * step;
                if fits(candidate, &page.bits, pad, rx, ry, settings.allow_rotation) {
                    found = true;
                    (cx, cy) = (rx, ry);
                }
            }
        }
        if !found
            && (step == 1 || origin)
            && fits(candidate, &page.bits, pad, cx, cy, settings.allow_rotation)
        {
            found = true;
        }
        if found {
            break (cx, cy);
        }
        if max_w <= rw && max_h <= rh {
            return None;
        }
        let grow_height = if settings.square {
            rw >= max_w
        } else if rw != rh {
            max_w <= rw || (rh <= rw && rh < max_h)
        } else {
            !(rw < max_w && (w <= h || max_h <= rh))
        };
        if grow_height {
            (region_w, region_h) = (rw, power_of_two_above(rh).min(max_h));
        } else {
            (region_w, region_h) = (power_of_two_above(rw).min(max_w), rh);
        }
    };
    // Slide towards the origin (without flipping again).
    let mask = candidate.variant(candidate.rotation);
    let (mut x, mut y) = (x, y);
    loop {
        if x - step >= 0 && y - step >= 0 && !overlaps(mask, &page.bits, pad, x - step, y - step) {
            (x, y) = (x - step, y - step);
        } else if x - step >= 0 && !overlaps(mask, &page.bits, pad, x - step, y) {
            x -= step;
        } else if y - step >= 0 && !overlaps(mask, &page.bits, pad, x, y - step) {
            y -= step;
        } else {
            break;
        }
    }
    Some((x, y))
}

/// The pixel bounds of a texture rect: its rounded-out box, clamped to the texture's right and
/// top.
fn pixel_bounds(rect: [f32; 4], texture: [u32; 2]) -> [i32; 4] {
    let x0 = rect[0].floor() as i32;
    let y0 = rect[1].floor() as i32;
    let x1 = ((rect[0] + rect[2]).ceil() as i32).min(texture[0] as i32);
    let y1 = ((rect[1] + rect[3]).ceil() as i32).min(texture[1] as i32);
    [x0, y0, x1, y1]
}

/// The sprite's mask: its mesh's triangles rasterized in texture pixels within its pixel bounds
/// (each covered pixel counts 8 per triangle in a byte, so 32 overlapping triangles wrap to 0), and the
/// bounding box of the covered bits; unless packing tightly, the whole box.
fn sprite_mask(sprite: &PackSprite, tight: bool) -> (Bits, [i32; 2], [i32; 4]) {
    let [x0, y0, x1, y1] = pixel_bounds(sprite.rect, sprite.texture_size);
    let (w, h) = ((x1 - x0).max(0), (y1 - y0).max(0));
    let mut coverage = vec![0u8; (w * h) as usize];
    let [tw, th] = [sprite.texture_size[0] as i32, sprite.texture_size[1] as i32];
    let t = sprite.uv_transform;
    let pixel =
        |v: [f32; 2]| -> [i32; 2] { [(v[0] * t[0] + t[1]) as i32, (v[1] * t[2] + t[3]) as i32] };
    for tri in sprite.indices.chunks_exact(3) {
        let (Some(a), Some(b), Some(c)) = (
            sprite.vertices.get(tri[0] as usize),
            sprite.vertices.get(tri[1] as usize),
            sprite.vertices.get(tri[2] as usize),
        ) else {
            continue;
        };
        let (p0, mut p1, mut p2) = (pixel(*a), pixel(*b), pixel(*c));
        if (p2[1] - p0[1]) * (p1[0] - p0[0]) < (p2[0] - p0[0]) * (p1[1] - p0[1]) {
            std::mem::swap(&mut p1, &mut p2);
        }
        rasterize(p0, p1, p2, [tw, th], [x0, y0, w, h], &mut coverage);
    }
    let mut bits = Bits::new(w, h);
    let mut bbox = [i32::MAX, i32::MAX, i32::MIN, i32::MIN];
    for row in 0..h {
        for col in 0..w {
            if coverage[(row * w + col) as usize] != 0 {
                bits.set(col, row);
                bbox = [
                    bbox[0].min(col),
                    bbox[1].min(row),
                    bbox[2].max(col),
                    bbox[3].max(row),
                ];
            }
        }
    }
    if !tight && bbox[0] <= bbox[2] {
        for row in bbox[1]..=bbox[3] {
            bits.set_span(row, bbox[0], bbox[2]);
        }
    }
    (bits, [x0, y0], bbox)
}

/// A triangle's pixels (edge functions on the integer pixel coordinates, edges inclusive) within
/// the texture, counted into the window `[x, y, w, h]` of it.
fn rasterize(
    p0: [i32; 2],
    p1: [i32; 2],
    p2: [i32; 2],
    texture: [i32; 2],
    window: [i32; 4],
    coverage: &mut [u8],
) {
    let [x0, y0] = p0;
    let [x1, y1] = p1;
    let [x2, y2] = p2;
    let min_x = x0.min(x1).min(x2).max(0).max(window[0]);
    let min_y = y0.min(y1).min(y2).max(0).max(window[1]);
    let max_x = x0
        .max(x1)
        .max(x2)
        .min(texture[0] - 1)
        .min(window[0] + window[2] - 1);
    let max_y = y0
        .max(y1)
        .max(y2)
        .min(texture[1] - 1)
        .min(window[1] + window[3] - 1);
    for y in min_y..=max_y {
        for x in min_x..=max_x {
            let w0 = (y - y0)
                .wrapping_mul(x1 - x0)
                .wrapping_sub((y1 - y0).wrapping_mul(x - x0));
            let w1 = (y - y2)
                .wrapping_mul(x0 - x2)
                .wrapping_sub((y0 - y2).wrapping_mul(x - x2));
            let w2 = (y - y1)
                .wrapping_mul(x2 - x1)
                .wrapping_sub((y2 - y1).wrapping_mul(x - x1));
            if (w0 | w1 | w2) >= 0 {
                let i = ((y - window[1]) * window[2] + (x - window[0])) as usize;
                coverage[i] = coverage[i].wrapping_add(8);
            }
        }
    }
}

/// The size an atlas needs for its sprites' rects (`max_size` when they fit).
pub fn needed_size(rects: impl IntoIterator<Item = [f32; 2]>, max_size: u32) -> u32 {
    let mut needed = max_size;
    for [w, h] in rects {
        for side in [w, h] {
            let side = side as i64 as u32;
            if needed < side {
                needed = power_of_two_at_least(side as i32) as u32;
            }
        }
    }
    needed
}

/// Packs `sprites`.
pub fn layout(sprites: &[PackSprite], settings: &PackSettings) -> Result<Layout, PackError> {
    let needed = needed_size(
        sprites.iter().map(|s| [s.rect[2], s.rect[3]]),
        settings.max_size,
    );
    if needed != settings.max_size {
        return Err(PackError::Oversize { needed });
    }
    let mut order: Vec<usize> = (0..sprites.len()).collect();
    order.sort_by(|&a, &b| compare(&sprites[a], &sprites[b]));
    let pad = settings.padding as i32;
    let max = settings.max_size as i32;
    let mut pages: Vec<Page> = Vec::new();
    let mut placements = vec![
        Placement {
            page: 0,
            x: 0,
            y: 0,
            rotation: 0,
            origin: [0, 0],
        };
        sprites.len()
    ];
    let mut masks = vec![Bits::new(0, 0); sprites.len()];
    let mut boxes = vec![[0i32; 4]; sprites.len()];
    let mut previous_seed = 0u32;
    for &i in &order {
        let sprite = &sprites[i];
        previous_seed = seed(previous_seed, sprite.rect[2], sprite.rect[3]);
        let mut rng = Rng::new(previous_seed);
        let (mask, origin, bbox) = sprite_mask(sprite, settings.tight);
        let size = [mask.w, mask.h];
        let mut candidate = Candidate {
            padded: [
                Some(PaddedMask::from_bits(mask.padded(pad))),
                None,
                None,
                None,
            ],
            rotation: rotation::NONE,
        };
        let mut placed = None;
        for p in (0..pages.len()).rev() {
            if let Some(at) = fit(&mut rng, &mut candidate, size, &pages[p], settings, false) {
                placed = Some((p, at));
                break;
            }
        }
        let (p, (x, y)) = match placed {
            Some(placed) => placed,
            None => {
                pages.push(Page {
                    bits: Bits::new(max, max),
                    used: [0, 0],
                });
                let p = pages.len() - 1;
                // A first sprite always fits at the origin: the size check came first.
                let at = fit(&mut rng, &mut candidate, size, &pages[p], settings, true)
                    .unwrap_or((0, 0));
                (p, at)
            }
        };
        let padded = candidate.variant(candidate.rotation);
        burn(&mut pages[p], padded, pad, x, y);
        placements[i] = Placement {
            page: p as u32,
            x,
            y,
            rotation: candidate.rotation,
            origin,
        };
        masks[i] = mask.rotated(candidate.rotation);
        boxes[i] = bbox;
    }
    let page_sizes = (0..pages.len())
        .map(|p| {
            let (mut w, mut h) = (MIN_PAGE_SIZE, MIN_PAGE_SIZE);
            for (i, placement) in placements.iter().enumerate() {
                // An empty mask's box is inverted: it adds nothing.
                if placement.page as usize == p {
                    w = w.max(placement.x.wrapping_add(boxes[i][2]).wrapping_add(1));
                    h = h.max(placement.y.wrapping_add(boxes[i][3]).wrapping_add(1));
                }
            }
            if settings.square {
                let side = w.max(h);
                (w, h) = (side, side);
            }
            [
                power_of_two_at_least(w) as u32,
                power_of_two_at_least(h) as u32,
            ]
        })
        .collect();
    Ok(Layout {
        order,
        placements,
        pages: page_sizes,
        masks,
        sources: sprites.iter().map(|s| s.texture_size).collect(),
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A sprite of the Editor capture these tests replay, with where the Editor put it.
    struct Case {
        name: &'static str,
        texture: usize,
        size: [u32; 2],
        rect: [f32; 4],
        uv_transform: [f32; 4],
        vertices: &'static [[f32; 2]],
        indices: &'static [u16],
        page: u32,
        at: [f32; 2],
        rotation: u8,
    }

    // Unity 6000.0.71f1 Editor, an atlas of eight single-sprite textures (Tight and Full Rect
    // meshes; padding 4, no rotation, no tight packing, 128 x 128 pages: two pages), and one of
    // a 64 x 64 sheet's four 32 x 32 Tight cells (padding 2, rotation and tight packing allowed).
    const B: &[Case] = &[
        Case {
            name: "Big",
            texture: 0,
            size: [100, 60],
            rect: [0.0, 0.0, 100.0, 60.0],
            uv_transform: [100.0, 50.0, 100.0, 30.0],
            vertices: &[
                [0.5f32, 0.3f32],
                [0.44f32, -0.3f32],
                [0.5f32, -0.13f32],
                [-0.33f32, -0.3f32],
                [-0.46f32, 0.3f32],
                [-0.5f32, 0.16f32],
                [-0.5f32, -0.14f32],
            ],
            indices: &[6, 5, 3, 4, 3, 5, 0, 3, 4, 1, 3, 0, 2, 1, 0],
            page: 0,
            at: [0.0, 0.0],
            rotation: 0,
        },
        Case {
            name: "Wide",
            texture: 1,
            size: [90, 20],
            rect: [0.0, 0.0, 90.0, 20.0],
            uv_transform: [100.0, 45.0, 100.0, 10.0],
            vertices: &[
                [-0.45f32, 0.1f32],
                [0.45f32, 0.1f32],
                [-0.45f32, -0.1f32],
                [0.45f32, -0.1f32],
            ],
            indices: &[0, 1, 2, 2, 1, 3],
            page: 1,
            at: [0.0, 0.0],
            rotation: 0,
        },
        Case {
            name: "Tall",
            texture: 2,
            size: [18, 70],
            rect: [0.0, 0.0, 18.0, 70.0],
            uv_transform: [100.0, 9.0, 100.0, 35.0],
            vertices: &[
                [-0.09f32, 0.35f32],
                [0.09f32, 0.35f32],
                [-0.09f32, -0.35f32],
                [0.09f32, -0.35f32],
            ],
            indices: &[0, 1, 2, 2, 1, 3],
            page: 1,
            at: [0.0, 24.0],
            rotation: 0,
        },
        Case {
            name: "Small",
            texture: 3,
            size: [12, 12],
            rect: [0.0, 0.0, 12.0, 12.0],
            uv_transform: [100.0, 6.0, 100.0, 6.0],
            vertices: &[
                [-0.06f32, 0.06f32],
                [0.06f32, 0.06f32],
                [-0.06f32, -0.06f32],
                [0.06f32, -0.06f32],
            ],
            indices: &[0, 1, 2, 2, 1, 3],
            page: 1,
            at: [0.0, 98.0],
            rotation: 0,
        },
        Case {
            name: "Ring",
            texture: 4,
            size: [48, 48],
            rect: [0.0, 0.0, 48.0, 48.0],
            uv_transform: [100.0, 24.0, 100.0, 24.0],
            vertices: &[
                [0.2f32, 0.24f32],
                [0.24f32, -0.19f32],
                [0.24f32, 0.15f32],
                [0.19f32, -0.24f32],
                [-0.17f32, 0.24f32],
                [-0.22f32, -0.24f32],
                [-0.24f32, 0.18f32],
                [-0.24f32, -0.16f32],
            ],
            indices: &[7, 6, 5, 4, 5, 6, 3, 5, 4, 0, 3, 4, 1, 3, 0, 2, 1, 0],
            page: 0,
            at: [0.0, 64.0],
            rotation: 0,
        },
        Case {
            name: "Tri",
            texture: 5,
            size: [40, 30],
            rect: [0.0, 0.0, 40.0, 30.0],
            uv_transform: [100.0, 20.0, 100.0, 15.0],
            vertices: &[
                [-0.2f32, 0.15f32],
                [0.2f32, 0.15f32],
                [-0.2f32, -0.15f32],
                [0.2f32, -0.15f32],
            ],
            indices: &[0, 1, 2, 2, 1, 3],
            page: 1,
            at: [22.0, 24.0],
            rotation: 0,
        },
        Case {
            name: "Odd",
            texture: 6,
            size: [33, 17],
            rect: [0.0, 0.0, 33.0, 17.0],
            uv_transform: [100.0, 16.5, 100.0, 8.5],
            vertices: &[
                [-0.165f32, 0.085f32],
                [0.165f32, 0.085f32],
                [-0.165f32, -0.085f32],
                [0.165f32, -0.085f32],
            ],
            indices: &[0, 1, 2, 2, 1, 3],
            page: 1,
            at: [22.0, 58.0],
            rotation: 0,
        },
        Case {
            name: "Tiny",
            texture: 7,
            size: [5, 7],
            rect: [0.0, 0.0, 5.0, 7.0],
            uv_transform: [100.0, 2.5, 100.0, 3.5],
            vertices: &[
                [-0.025f32, 0.035f32],
                [0.025f32, 0.035f32],
                [-0.025f32, -0.035f32],
                [0.025f32, -0.035f32],
            ],
            indices: &[0, 1, 2, 2, 1, 3],
            page: 1,
            at: [59.0, 58.0],
            rotation: 0,
        },
    ];
    const C: &[Case] = &[
        Case {
            name: "Cell0",
            texture: 0,
            size: [64, 64],
            rect: [0.0, 0.0, 32.0, 32.0],
            uv_transform: [100.0, 16.0, 100.0, 16.0],
            vertices: &[
                [-0.16f32, 0.16f32],
                [0.16f32, -0.16f32],
                [0.16f32, 0.16f32],
                [-0.16f32, -0.16f32],
            ],
            indices: &[3, 0, 1, 2, 1, 0],
            page: 0,
            at: [34.0, 0.0],
            rotation: 0,
        },
        Case {
            name: "Cell1",
            texture: 0,
            size: [64, 64],
            rect: [32.0, 0.0, 32.0, 32.0],
            uv_transform: [100.0, 48.0, 100.0, 16.0],
            vertices: &[
                [0.16f32, 0.14f32],
                [0.15f32, -0.16f32],
                [0.16f32, -0.14f32],
                [0.13f32, 0.16f32],
                [-0.13f32, 0.16f32],
                [-0.15f32, -0.16f32],
                [-0.16f32, 0.14f32],
                [-0.16f32, -0.13f32],
            ],
            indices: &[7, 6, 5, 4, 5, 6, 1, 5, 4, 3, 1, 4, 0, 1, 3, 2, 1, 0],
            page: 0,
            at: [0.0, 0.0],
            rotation: 0,
        },
        Case {
            name: "Cell2",
            texture: 0,
            size: [64, 64],
            rect: [0.0, 32.0, 32.0, 32.0],
            uv_transform: [100.0, 16.0, 100.0, 48.0],
            vertices: &[
                [0.02f32, 0.16f32],
                [0.16f32, -0.16f32],
                [0.16f32, -0.11f32],
                [-0.03f32, 0.16f32],
                [-0.16f32, -0.09f32],
                [-0.16f32, -0.16f32],
            ],
            indices: &[5, 4, 1, 3, 1, 4, 0, 1, 3, 2, 1, 0],
            page: 0,
            at: [94.0, 22.0],
            rotation: 2,
        },
        Case {
            name: "Cell3",
            texture: 0,
            size: [64, 64],
            rect: [32.0, 32.0, 32.0, 32.0],
            uv_transform: [100.0, 48.0, 100.0, 48.0],
            vertices: &[
                [0.16f32, 0.14f32],
                [0.15f32, -0.16f32],
                [0.16f32, -0.14f32],
                [0.13f32, 0.16f32],
                [-0.13f32, 0.16f32],
                [-0.15f32, -0.16f32],
                [-0.16f32, 0.14f32],
                [-0.16f32, -0.13f32],
            ],
            indices: &[7, 6, 5, 4, 5, 6, 1, 5, 4, 3, 1, 4, 0, 1, 3, 2, 1, 0],
            page: 0,
            at: [68.0, 0.0],
            rotation: 0,
        },
    ];

    fn sprites(cases: &[Case]) -> Vec<PackSprite<'_>> {
        cases
            .iter()
            .map(|c| PackSprite {
                name: c.name,
                texture_guid: c.texture as u128,
                texture: c.texture,
                secondary_hash: 0,
                texture_size: c.size,
                rect: c.rect,
                uv_transform: c.uv_transform,
                vertices: c.vertices,
                indices: c.indices,
            })
            .collect()
    }

    fn settings(max_size: u32, padding: u32, rotate: bool, tight: bool) -> PackSettings {
        PackSettings {
            max_size,
            padding,
            block_offset: 1,
            allow_rotation: rotate,
            tight,
            square: false,
            alpha_dilation: false,
        }
    }

    fn check(cases: &[Case], settings: &PackSettings, pages: &[[u32; 2]]) {
        let sprites = sprites(cases);
        let layout = layout(&sprites, settings).unwrap();
        for (i, case) in cases.iter().enumerate() {
            let rect = layout.texture_rect(i, case.rect);
            let p = layout.placements[i];
            assert_eq!(
                (p.page, [rect[0], rect[1]], p.rotation),
                (case.page, case.at, case.rotation),
                "{}",
                case.name
            );
        }
        assert_eq!(layout.pages, pages);
    }

    #[test]
    fn places_sprites_as_the_editor() {
        check(
            B,
            &settings(128, 4, false, false),
            &[[128, 128], [128, 128]],
        );
        check(C, &settings(128, 2, true, true), &[[128, 64]]);
    }

    #[test]
    fn orders_by_area_then_name_hash() {
        let sprites = sprites(C);
        let layout = layout(&sprites, &settings(128, 2, true, true)).unwrap();
        // Equal areas on one texture: by the signed FNV-1a of the names.
        let names: Vec<_> = layout.order.iter().map(|&i| C[i].name).collect();
        assert_eq!(names, ["Cell1", "Cell0", "Cell3", "Cell2"]);
        let sprites = sprites_b();
        let layout = layout_b(&sprites);
        let names: Vec<_> = layout.order.iter().map(|&i| B[i].name).collect();
        assert_eq!(
            names,
            ["Big", "Ring", "Wide", "Tall", "Tri", "Odd", "Small", "Tiny"]
        );
    }

    fn sprites_b() -> Vec<PackSprite<'static>> {
        sprites(B)
    }

    fn layout_b(sprites: &[PackSprite]) -> Layout {
        layout(sprites, &settings(128, 4, false, false)).unwrap()
    }

    #[test]
    fn rejects_sprites_larger_than_the_page() {
        let sprites = sprites(B);
        // Big is 100 wide: a 64 page needs 128.
        assert_eq!(
            layout(&sprites, &settings(64, 2, false, false)).unwrap_err(),
            PackError::Oversize { needed: 128 }
        );
        assert_eq!(needed_size([[64.0, 64.0]], 64), 64);
        assert_eq!(needed_size([[65.0, 3.0], [3.0, 300.0]], 64), 512);
    }

    #[test]
    fn hashes_and_words() {
        assert_eq!(fnv1a(""), 0x811c_9dc5);
        assert_eq!(fnv1a("a"), 0xe40c_292c);
        // The first hex digit of each group is its word's lowest nibble.
        let guid = u128::from_str_radix("10000000200000003000000040000000", 16).unwrap();
        assert_eq!(guid_words(guid), [1, 2, 3, 4]);
        assert_eq!(float_feed(f32::INFINITY), b"+inf");
        assert_eq!(float_feed(1.5), 1500i64.to_le_bytes());
    }

    #[test]
    fn masks_pad_and_flip() {
        let mut bits = Bits::new(2, 1);
        bits.set(0, 0);
        let padded = bits.padded(2);
        assert_eq!((padded.w, padded.h), (4, 3));
        let set: Vec<_> = (0..3)
            .flat_map(|y| (0..4).map(move |x| (x, y)))
            .filter(|&(x, y)| padded.get(x, y))
            .collect();
        assert_eq!(
            set,
            [
                (0, 0),
                (1, 0),
                (2, 0),
                (0, 1),
                (1, 1),
                (2, 1),
                (0, 2),
                (1, 2),
                (2, 2)
            ]
        );
        let flipped = bits.rotated(rotation::FLIP_HORIZONTAL);
        assert!(flipped.get(1, 0) && !flipped.get(0, 0));
        // A mask may hang off the page by less than the padding.
        let padded_mask = PaddedMask::from_bits(padded);
        let mut page = Bits::new(4, 4);
        assert!(!overlaps(&padded_mask, &page, 1, 2, 2));
        assert!(overlaps(&padded_mask, &page, 1, 3, 3));
        assert!(!overlaps(&padded_mask, &page, 2, 3, 3));
        page.set(2, 2);
        assert!(overlaps(&padded_mask, &page, 2, 0, 0));
        assert!(overlaps(&padded_mask, &page, 2, -1, 0));
    }

    #[test]
    fn page_pixels_copy_and_fill() {
        let vertices: &[[f32; 2]] = &[[-0.5, 0.5], [0.5, 0.5], [-0.5, -0.5], [0.5, -0.5]];
        let sprite = PackSprite {
            name: "S",
            texture_guid: 1,
            texture: 0,
            secondary_hash: 0,
            texture_size: [2, 2],
            rect: [0.0, 0.0, 2.0, 2.0],
            uv_transform: [2.0, 1.0, 2.0, 1.0],
            vertices,
            indices: &[0, 1, 2, 2, 1, 3],
        };
        let texels: Vec<u8> = (0..16).map(|i| i as u8 * 10 + 1).collect();
        for dilation in [false, true] {
            let settings = PackSettings {
                alpha_dilation: dilation,
                ..settings(32, 2, false, false)
            };
            let layout = layout(&[sprite], &settings).unwrap();
            assert_eq!(layout.pages, [[32, 32]]);
            let pixels = layout.page_pixels(0, &settings, |_| &texels);
            assert_eq!(&pixels[..8], &texels[..8]);
            // The texel right of the sprite takes its neighbour's colour; with alpha dilation
            // it stays transparent.
            let right = &pixels[8..12];
            assert_eq!(&right[..3], &texels[4..7]);
            assert_eq!(right[3], if dilation { 0 } else { texels[7] });
            // Beyond 7 texels nothing is filled.
            assert_eq!(&pixels[9 * 4..10 * 4], &[0, 0, 0, 0]);
        }
    }

    #[test]
    fn empty_and_degenerate_meshes_pack() {
        // No triangles, a degenerate (zero-area) triangle and an index past the vertices: the
        // masks are empty (a Tight atlas) or the covered box (none), and nothing panics.
        let vertices: &[[f32; 2]] = &[[0.0, 0.0], [0.1, 0.0], [0.2, 0.0]];
        let base = PackSprite {
            name: "E",
            texture_guid: 1,
            texture: 0,
            secondary_hash: 0,
            texture_size: [16, 16],
            rect: [2.0, 2.0, 8.0, 8.0],
            uv_transform: [10.0, 4.0, 10.0, 4.0],
            vertices,
            indices: &[],
        };
        let sprites = [
            base,
            PackSprite {
                name: "D",
                indices: &[0, 1, 2],
                ..base
            },
            PackSprite {
                name: "X",
                indices: &[0, 1, 9],
                ..base
            },
        ];
        for tight in [false, true] {
            let layout = layout(&sprites, &settings(32, 2, true, tight)).unwrap();
            assert_eq!(layout.pages, [[32, 32]]);
            let texels = vec![255u8; 16 * 16 * 4];
            let pixels = layout.page_pixels(0, &settings(32, 2, true, tight), |_| &texels);
            assert_eq!(pixels.len(), 32 * 32 * 4);
        }
    }

    #[test]
    fn secondary_hash_and_packing_order() {
        let a_guid = 0xc66d_2bec_041d_41ac_b50e_331a_e0be_99beu128;
        let b_guid = 0x098b_d20c_5d6e_4e51_83a4_79e7_f1c8_ed03u128;
        let d_guid = 0x004c_e611_c288_474f_8da7_ca87_8b03_b9dbu128;
        let f_guid = 0x370e_18e2_7df8_4a38_9722_c2d7_dc0c_59b6u128;
        assert_eq!(secondary_hash([], a_guid), 0);
        // Order and duplicate invariance for property names.
        let h_a = secondary_hash(["_NormalMap", "_MaskTex"], a_guid);
        assert_eq!(h_a, 0x8b2b_77f9_4659_974c);
        assert_eq!(
            secondary_hash(["_MaskTex", "_NormalMap", "_NormalMap"], a_guid),
            h_a
        );
        let h_b = secondary_hash(["_NormalMap"], b_guid);
        assert_eq!(h_b, 0xdd6a_6110_7189_967d);
        let h_d = secondary_hash(["_NormalMap", "_MaskTex"], d_guid);
        assert_eq!(h_d, 0x8b2b_77f9_5aed_2333);
        let h_f = secondary_hash(["_NormalMap", "_MaskTex"], f_guid);
        assert_eq!(h_f, 0x8b2b_77f9_a7a5_9d59);
        assert_eq!(h_a >> 32, h_d >> 32);
        assert_eq!(h_a >> 32, h_f >> 32);
        // Short property names (<4 bytes) must not underflow xxh32 and produce distinct hashes.
        let h_empty = secondary_hash([""], a_guid);
        let h_1 = secondary_hash(["a"], a_guid);
        let h_2 = secondary_hash(["_N"], a_guid);
        let h_3 = secondary_hash(["tex"], a_guid);
        assert_eq!(h_empty, 0);
        assert_ne!(h_1, 0);
        assert_ne!(h_2, 0);
        assert_ne!(h_3, 0);
        assert_ne!(h_1, h_2);
        assert_ne!(h_2, h_3);
        // Long property names (>32 and >64 bytes) produce distinct non-zero hashes.
        let long40 = "_SecondaryPropertyNameLongerThanThirtyTwo";
        let long72 = "_SecondaryPropertyNameMuchLongerThanSixtyFourBytesForCityHashLoopCoverage";
        assert_ne!(secondary_hash([long40], a_guid), 0);
        assert_ne!(secondary_hash([long72], a_guid), 0);
        assert_ne!(
            secondary_hash([long40], a_guid),
            secondary_hash([long72], a_guid)
        );

        // compare() orders by secondary_hash ascending BEFORE area (even when the higher hash has
        // larger area), while texture_order() ignores secondary_hash.
        let vertices: &[[f32; 2]] = &[[-0.5, 0.5], [0.5, 0.5], [-0.5, -0.5], [0.5, -0.5]];
        let make =
            |name: &'static str, guid: u128, texture: usize, hash: u64, side: f32| PackSprite {
                name,
                texture_guid: guid,
                texture,
                secondary_hash: hash,
                texture_size: [side as u32, side as u32],
                rect: [0.0, 0.0, side, side],
                uv_transform: [1.0, side / 2.0, 1.0, side / 2.0],
                vertices,
                indices: &[0, 1, 2, 2, 1, 3],
            };
        let sprites = [
            make("LargeHighHash", b_guid, 0, h_b, 16.0),
            make("SmallLowHash", a_guid, 1, h_a, 8.0),
            make("SmallNone", d_guid, 2, 0, 4.0),
            make("LargeMidHash", f_guid, 3, h_f, 20.0),
        ];
        let packed = layout(&sprites, &settings(64, 2, false, false)).unwrap();
        // Secondary hash order: 0 (SmallNone) < h_a (SmallLowHash) < h_f (LargeMidHash) < h_b (LargeHighHash).
        assert_eq!(packed.order, [2, 1, 3, 0]);
        // texture_order() orders purely by texture GUID words, ignoring secondary_hash.
        let mut by_guid: Vec<usize> = (0..sprites.len()).collect();
        by_guid.sort_by_key(|&i| guid_words(sprites[i].texture_guid));
        assert_eq!(texture_order(&sprites), by_guid);
    }

    #[test]
    fn word_level_bits_ops_match_scalar_reference() {
        // Verify set_span, rotated, padded, overlaps, burn across single-word and multi-word
        // widths (including exact multiples of 64 and off-by-one widths).
        for &(w, h) in &[
            (1, 1),
            (17, 9),
            (63, 7),
            (64, 5),
            (65, 6),
            (130, 11),
            (192, 4),
        ] {
            let mut bits = Bits::new(w, h);
            let mut ref_grid = vec![false; (w * h) as usize];
            for y in 0..h {
                for x in 0..w {
                    let set = ((x * 37 + y * 13 + w * 7) % 11) < 4;
                    if set {
                        bits.set(x, y);
                        ref_grid[(y * w + x) as usize] = true;
                    }
                }
            }
            // Test set_span on a dedicated grid against scalar sets.
            let mut span_bits = Bits::new(w, h);
            let mut span_ref = Bits::new(w, h);
            for y in 0..h {
                let x0 = (y * 19) % w;
                let x1 = (x0 + (y * 29 + 17) % (w - x0)).min(w - 1);
                span_bits.set_span(y, x0, x1);
                for x in x0..=x1 {
                    span_ref.set(x, y);
                }
            }
            assert_eq!(
                span_bits.data, span_ref.data,
                "set_span mismatch for {w}x{h}"
            );

            // Test rotated for all 4 orientations.
            for rot in [
                rotation::NONE,
                rotation::FLIP_HORIZONTAL,
                rotation::FLIP_VERTICAL,
                rotation::ROTATE_180,
            ] {
                let fast = bits.rotated(rot);
                let flip_x = matches!(rot, rotation::FLIP_HORIZONTAL | rotation::ROTATE_180);
                let flip_y = matches!(rot, rotation::FLIP_VERTICAL | rotation::ROTATE_180);
                let mut slow = Bits::new(w, h);
                for y in 0..h {
                    for x in 0..w {
                        if ref_grid[(y * w + x) as usize] {
                            let tx = if flip_x { w - 1 - x } else { x };
                            let ty = if flip_y { h - 1 - y } else { y };
                            slow.set(tx, ty);
                        }
                    }
                }
                assert_eq!(fast.data, slow.data, "rotated({rot}) mismatch for {w}x{h}");
            }

            // Test padded for zero, small, and multi-word padding values (including word_shift >= 1).
            for &pad in &[0, 1, 2, 4, 7, 16, 65] {
                let fast = bits.padded(pad);
                let mut slow = Bits::new(w + pad, h + pad);
                for y in 0..h {
                    for x in 0..w {
                        if ref_grid[(y * w + x) as usize] {
                            for dy in 0..=pad {
                                for dx in 0..=pad {
                                    slow.set(x + dx, y + dy);
                                }
                            }
                        }
                    }
                }
                assert_eq!(fast.data, slow.data, "padded({pad}) mismatch for {w}x{h}");
            }
        }

        // Verify overlaps & burn on non-multiple-of-64 page width across interior and boundary coords.
        let mut raw_mask = Bits::new(71, 9);
        for y in 0..9 {
            raw_mask.set_span(y, (y * 3) % 20, 60 + (y % 11));
        }
        let pm = PaddedMask::from_bits(raw_mask.clone());
        let mut page = Page {
            bits: Bits::new(130, 20),
            used: [0, 0],
        };
        page.bits.set_span(5, 10, 40);
        page.bits.set_span(12, 80, 129);
        let pad = 4;
        for &y in &[-1, 0, 1, 5, 11, 14, 15, 16, 20] {
            for &x in &[-1, 0, 1, 30, 59, 60, 63, 64, 65, 129] {
                let got = overlaps(&pm, &page.bits, pad, x, y);
                let mut expected = x < 0 || y < 0;
                if !expected {
                    'outer: for r in 0..raw_mask.h {
                        let (Some(first), Some(last)) =
                            (raw_mask.first_set(r), raw_mask.last_set(r))
                        else {
                            continue;
                        };
                        let py = y + r;
                        if py >= page.bits.h {
                            if py - page.bits.h < pad {
                                continue;
                            }
                            if x + first < page.bits.w || x + last >= page.bits.w + pad {
                                expected = true;
                                break 'outer;
                            }
                            continue;
                        }
                        if x + last >= page.bits.w + pad {
                            expected = true;
                            break 'outer;
                        }
                        for c in 0..raw_mask.w {
                            if raw_mask.get(c, r) && x + c < page.bits.w && page.bits.get(x + c, py)
                            {
                                expected = true;
                                break 'outer;
                            }
                        }
                    }
                }
                assert_eq!(got, expected, "overlaps mismatch at ({x}, {y})");
            }
        }
        // Burn into a fresh page at an unaligned x that crosses page_w boundary (within pad).
        let mut p_fast = Page {
            bits: Bits::new(130, 20),
            used: [0, 0],
        };
        let mut p_slow = Page {
            bits: Bits::new(130, 20),
            used: [0, 0],
        };
        let (bx, by) = (61, 13);
        burn(&mut p_fast, &pm, pad, bx, by);
        let (mut mx, mut my) = (0, 0);
        for r in 0..raw_mask.h {
            for c in 0..raw_mask.w {
                if raw_mask.get(c, r) {
                    let (px, py) = (bx + c, by + r);
                    if px < p_slow.bits.w && py < p_slow.bits.h {
                        p_slow.bits.set(px, py);
                        mx = mx.max(px);
                        my = my.max(py);
                    }
                }
            }
        }
        p_slow.used[0] = p_slow.used[0].max(mx - pad);
        p_slow.used[1] = p_slow.used[1].max(my - pad);
        assert_eq!(p_fast.bits.data, p_slow.bits.data);
        assert_eq!(p_fast.used, p_slow.used);

        // Test page_pixels fast path on an unrotated multi-word tight sprite with an interior
        // hole (two disjoint rectangles spanning >64px wide, leaving a central vertical gap).
        let (sw, sh) = (140u32, 12u32);
        let hx = sw as f32 / 2.0;
        let hy = sh as f32 / 2.0;
        // Left bar [0..72) and right bar [80..140) in texel coordinates -> 8px interior hole,
        // crossing the 64-bit word boundary inside the left bar and starting mid-word on the right.
        let vertices: &[[f32; 2]] = &[
            [-hx, hy],
            [-hx + 72.0, hy],
            [-hx, -hy],
            [-hx + 72.0, -hy],
            [-hx + 80.0, hy],
            [hx, hy],
            [-hx + 80.0, -hy],
            [hx, -hy],
        ];
        let sprite = PackSprite {
            name: "WideRunWithHole",
            texture_guid: 42,
            texture: 0,
            secondary_hash: 0,
            texture_size: [sw, sh],
            rect: [0.0, 0.0, sw as f32, sh as f32],
            uv_transform: [1.0, hx, 1.0, hy],
            vertices,
            indices: &[0, 1, 2, 2, 1, 3, 4, 5, 6, 6, 5, 7],
        };
        let s = settings(256, 2, false, true);
        let packed = layout(&[sprite], &s).unwrap();
        let mut texels = vec![0u8; (sw * sh * 4) as usize];
        for i in 0..(sw * sh) as usize {
            texels[i * 4] = (i % 251) as u8;
            texels[i * 4 + 1] = ((i * 3) % 251) as u8;
            texels[i * 4 + 2] = ((i * 7) % 251) as u8;
            texels[i * 4 + 3] = 255;
        }
        let pixels = packed.page_pixels(0, &s, |_| &texels);
        let [pw, _ph] = packed.pages[0];
        let p = &packed.placements[0];
        let mut saw_solid = false;
        let mut saw_hole = false;
        for y in 0..sh as usize {
            for x in 0..sw as usize {
                let d = ((p.y as usize + y) * pw as usize + (p.x as usize + x)) * 4;
                let src = (y * sw as usize + x) * 4;
                if packed.masks[0].get(x as i32, y as i32) {
                    saw_solid = true;
                    assert_eq!(&pixels[d..d + 4], &texels[src..src + 4]);
                } else {
                    saw_hole = true;
                }
            }
        }
        assert!(saw_solid && saw_hole, "expected both solid and hole pixels");
    }
}
