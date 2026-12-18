//! Native Rust dynamic 2D sprite geometry cache and zero-allocation SoA batch builder.
//!
//! Caches small single-submesh triangle meshes (`Sprite.RenderMesh()`, `FlippedMesh`,
//! `SlicedMesh`, deformed sprite meshes, and `TilemapRenderer` individual cell meshes) on
//! upload, and merges runs of compatible adjacent 2D draws into pooled 4-section SoA vertex
//! and 32-bit index buffers (`Position`, `Uv0`, `NormalTangent`, `ColorUv123`) matching
//! `unbound-render`'s mesh layout byte-for-byte.

use std::collections::HashMap;
use std::sync::{Mutex, OnceLock, RwLock};

/// Maximum vertex count of an individual mesh retained in the CPU sprite geometry cache.
/// Covers tight sprites, 9-slice meshes, tiled meshes, and tilemap cells while skipping
/// large 3D meshes.
pub const MAX_CACHED_MESH_VERTICES: usize = 4096;

/// Maximum vertex count accumulated into a single merged dynamic sprite batch chunk before
/// splitting cleanly into the next draw call. Fits comfortably inside 16-bit index space
/// while using 32-bit indices on the GPU.
pub const MAX_BATCH_VERTICES: u32 = 65_532;

/// Dedicated GPU mesh handle range for native dynamic sprite batches, guaranteed disjoint
/// from ascending `RenderHandles.Next()` handles.
pub const SPRITE_BATCH_HANDLE_BASE: u64 = 1u64 << 62;

/// Maximum concurrent dynamic batch mesh handles retained in a single frame before falling
/// back to passthrough draws (never wrapping and overwriting in-flight handles in `GfxStream`).
pub const MAX_DYNAMIC_HANDLES_PER_FRAME: usize = 512;

/// Number of dynamic batch handles kept warm indefinitely without idle trimming.
const STEADY_DYNAMIC_HANDLES: usize = 64;

/// Idle frames before excess pooled dynamic batch handles above [`STEADY_DYNAMIC_HANDLES`]
/// are released back to the GPU backend.
const DYNAMIC_HANDLE_IDLE_FRAMES: u64 = 120;

/// Maximum number of unchanged merged sprite/canvas batches retained across frames so static
/// UI canvases and sprite layers skip per-frame SoA repacking and GPU buffer uploads.
const MAX_CACHED_BATCHES: usize = 128;

/// Unused frames before a retained cached batch slot is evicted and recycled. Exceeds
/// `MAX_IN_FLIGHT_FRAMES` so an evicted handle is never still referenced by an in-flight draw.
const CACHED_BATCH_IDLE_FRAMES: u64 = 8;

const POS_BYTES: usize = 12;
const UV0_BYTES: usize = 16;
const NT_BYTES: usize = 28;
const CUV_BYTES: usize = 64;

const DEFAULT_NORMAL: [f32; 3] = [0.0, 0.0, -1.0];
const DEFAULT_TANGENT: [f32; 4] = [1.0, 0.0, 0.0, 1.0];
const DEFAULT_COLOR: [f32; 4] = [1.0, 1.0, 1.0, 1.0];
const ZERO_UV: [f32; 4] = [0.0, 0.0, 0.0, 0.0];

/// SoA byte layout offsets matching `unbound_render::protocol::VertexSections::of`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct SoaSections {
    pub vertices: u32,
    pub uv0_offset: u64,
    pub nt_offset: u64,
    pub cuv_offset: u64,
    pub total_bytes: u64,
}

impl SoaSections {
    #[inline]
    pub const fn of(vertices: u32) -> Self {
        let n = vertices as u64;
        let uv0_offset = (n * POS_BYTES as u64).next_multiple_of(16);
        let nt_offset = (uv0_offset + n * UV0_BYTES as u64).next_multiple_of(16);
        let cuv_offset = (nt_offset + n * NT_BYTES as u64).next_multiple_of(16);
        let total = cuv_offset + n * CUV_BYTES as u64;
        let total_bytes = if total < 16 { 16 } else { total };
        Self {
            vertices,
            uv0_offset,
            nt_offset,
            cuv_offset,
            total_bytes,
        }
    }
}

/// One sprite draw descriptor passed across FFI from `FrameBuilder` (`#[repr(C)]`, flat POD).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct NativeSpriteBatchItem {
    pub mesh_handle: u64,
    /// Column-major 4x4 `localToWorldMatrix`.
    pub model: [f32; 16],
    /// Renderer tint color (already converted to active color space).
    pub color: [f32; 4],
    /// `1` = bake quantized `DrawTint::Vertices` color into vertex colors (emitted draw uses
    /// white color + `DrawTint::None`); `0` = keep mesh vertex colors untouched (emitted draw
    /// keeps `head.Color` + `DrawTint::Vertices` for shaders declaring `unity_SpriteColor`).
    pub bake_color: u8,
    /// `1` = `det(model) < 0`: vertices are pre-multiplied by `F = diag(-1, 1, 1, 1)` so
    /// `det(F * model) > 0` and the merged batch is emitted with `model = F`, preserving
    /// exact world positions, normals, tangents, `unity_WorldTransformParams.w`, and winding.
    pub mirrored: u8,
    pub _pad: [u8; 2],
}

/// Output chunk descriptor produced by [`build_sprite_batch`] (`#[repr(C)]`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct NativeSpriteBatchChunk {
    /// Dynamic GPU mesh handle for a merged batch (`item_count >= 2`), or `0` for a
    /// passthrough single item (`item_count == 1`) that should be emitted with its own mesh.
    pub mesh_handle: u64,
    /// Index of the first item in the input slice covered by this chunk.
    pub first_item: u32,
    /// Number of consecutive input items merged into this chunk.
    pub item_count: u32,
    /// Total triangles in the merged chunk (0 for passthrough).
    pub triangles: u32,
    /// Total vertices in the merged chunk, clamped to `triangles * 3` (0 for passthrough).
    pub vertices: u32,
}

/// Compact CPU copy of a small single-submesh triangle mesh retained for dynamic 2D batching.
#[derive(Clone, Debug)]
pub struct CachedSpriteMesh {
    /// Monotonic revision bumped on every upload or deformed update for batch cache validation.
    pub version: u64,
    pub positions: Box<[[f32; 3]]>,
    pub normals: Box<[[f32; 3]]>,
    pub tangents: Box<[[f32; 4]]>,
    pub colors: Box<[[f32; 4]]>,
    pub uv0: Box<[[f32; 4]]>,
    /// Populated only when at least one of UV1..UV3 is explicitly present; when empty,
    /// UV1..UV3 alias UV0 identically to `resources::build_mesh_soa`.
    pub uv123: Box<[[[f32; 4]; 3]]>,
    pub indices: Box<[u32]>,
}

/// CPU geometry cache for small batchable meshes, keyed by GPU mesh handle.
#[derive(Default)]
pub struct SpriteMeshCache {
    meshes: HashMap<u64, CachedSpriteMesh>,
    next_version: u64,
}

impl SpriteMeshCache {
    pub fn new() -> Self {
        Self {
            meshes: HashMap::new(),
            next_version: 1,
        }
    }

    #[inline]
    fn alloc_version(&mut self) -> u64 {
        let v = self.next_version.max(1);
        self.next_version = v.wrapping_add(1).max(1);
        v
    }

    /// Inserts or replaces a mesh if it is eligible for dynamic 2D batching, otherwise removes
    /// any stale cached copy for `handle`.
    #[allow(clippy::too_many_arguments)]
    pub fn cache_mesh(
        &mut self,
        handle: u64,
        positions: &[[f32; 3]],
        normals: &[[f32; 3]],
        tangents: &[[f32; 4]],
        colors: &[[f32; 4]],
        uv0: &[[f32; 4]],
        uv1: &[[f32; 4]],
        uv2: &[[f32; 4]],
        uv3: &[[f32; 4]],
        has_extra_uvs: bool,
        indices: &[u32],
        single_triangle_submesh_zero_base: bool,
    ) {
        if handle == 0 || handle >= SPRITE_BATCH_HANDLE_BASE {
            return;
        }
        let n = positions.len();
        if !single_triangle_submesh_zero_base
            || has_extra_uvs
            || n == 0
            || n > MAX_CACHED_MESH_VERTICES
            || indices.is_empty()
            || !indices.len().is_multiple_of(3)
        {
            self.meshes.remove(&handle);
            return;
        }
        let limit = n as u32;
        if indices.iter().any(|&idx| idx >= limit) {
            self.meshes.remove(&handle);
            return;
        }

        let sources: [Option<usize>; 4] = [
            (!uv0.is_empty()).then_some(0),
            (!uv1.is_empty())
                .then_some(1)
                .or_else(|| (!uv0.is_empty()).then_some(0)),
            (!uv2.is_empty())
                .then_some(2)
                .or_else(|| (!uv1.is_empty()).then_some(1))
                .or_else(|| (!uv0.is_empty()).then_some(0)),
            (!uv3.is_empty())
                .then_some(3)
                .or_else(|| (!uv2.is_empty()).then_some(2))
                .or_else(|| (!uv1.is_empty()).then_some(1))
                .or_else(|| (!uv0.is_empty()).then_some(0)),
        ];
        let uv_slices = [uv0, uv1, uv2, uv3];
        let has_distinct_uv123 = !uv1.is_empty() || !uv2.is_empty() || !uv3.is_empty();

        let uv0_box: Box<[[f32; 4]]> = if uv0.is_empty() {
            Box::new([])
        } else if uv0.len() == n {
            uv0.to_vec().into_boxed_slice()
        } else {
            (0..n)
                .map(|i| uv0.get(i).copied().unwrap_or(ZERO_UV))
                .collect::<Vec<_>>()
                .into_boxed_slice()
        };

        let uv123_box: Box<[[[f32; 4]; 3]]> = if !has_distinct_uv123 {
            Box::new([])
        } else {
            (0..n)
                .map(|i| {
                    [
                        sources[1]
                            .and_then(|s| uv_slices[s].get(i).copied())
                            .unwrap_or(ZERO_UV),
                        sources[2]
                            .and_then(|s| uv_slices[s].get(i).copied())
                            .unwrap_or(ZERO_UV),
                        sources[3]
                            .and_then(|s| uv_slices[s].get(i).copied())
                            .unwrap_or(ZERO_UV),
                    ]
                })
                .collect::<Vec<_>>()
                .into_boxed_slice()
        };

        let normals_box: Box<[[f32; 3]]> = if normals.is_empty() {
            Box::new([])
        } else if normals.len() == n {
            normals.to_vec().into_boxed_slice()
        } else {
            (0..n)
                .map(|i| normals.get(i).copied().unwrap_or(DEFAULT_NORMAL))
                .collect::<Vec<_>>()
                .into_boxed_slice()
        };

        let tangents_box: Box<[[f32; 4]]> = if tangents.is_empty() {
            Box::new([])
        } else if tangents.len() == n {
            tangents.to_vec().into_boxed_slice()
        } else {
            (0..n)
                .map(|i| tangents.get(i).copied().unwrap_or(DEFAULT_TANGENT))
                .collect::<Vec<_>>()
                .into_boxed_slice()
        };

        let colors_box: Box<[[f32; 4]]> = if colors.is_empty() {
            Box::new([])
        } else if colors.len() == n {
            colors.to_vec().into_boxed_slice()
        } else {
            (0..n)
                .map(|i| colors.get(i).copied().unwrap_or(DEFAULT_COLOR))
                .collect::<Vec<_>>()
                .into_boxed_slice()
        };

        let version = self.alloc_version();
        self.meshes.insert(
            handle,
            CachedSpriteMesh {
                version,
                positions: positions.to_vec().into_boxed_slice(),
                normals: normals_box,
                tangents: tangents_box,
                colors: colors_box,
                uv0: uv0_box,
                uv123: uv123_box,
                indices: indices.to_vec().into_boxed_slice(),
            },
        );
    }

    /// Updates positions/normals/tangents in place after `UploadMeshDeformed` (e.g. 2D
    /// Animation `SpriteSkin`); evicts the entry if vertex count mismatches.
    pub fn update_mesh_deformed(
        &mut self,
        handle: u64,
        positions: &[[f32; 3]],
        normals: &[[f32; 3]],
        tangents: &[[f32; 4]],
    ) {
        let next_version = self.alloc_version();
        let Some(entry) = self.meshes.get_mut(&handle) else {
            return;
        };
        let n = entry.positions.len();
        if positions.len() != n {
            self.meshes.remove(&handle);
            return;
        }
        entry.version = next_version;
        entry.positions.copy_from_slice(positions);
        if normals.is_empty() {
            entry.normals = Box::new([]);
        } else if normals.len() == n && entry.normals.len() == n {
            entry.normals.copy_from_slice(normals);
        } else {
            entry.normals = (0..n)
                .map(|i| normals.get(i).copied().unwrap_or(DEFAULT_NORMAL))
                .collect::<Vec<_>>()
                .into_boxed_slice();
        }
        if tangents.is_empty() {
            entry.tangents = Box::new([]);
        } else if tangents.len() == n && entry.tangents.len() == n {
            entry.tangents.copy_from_slice(tangents);
        } else {
            entry.tangents = (0..n)
                .map(|i| tangents.get(i).copied().unwrap_or(DEFAULT_TANGENT))
                .collect::<Vec<_>>()
                .into_boxed_slice();
        }
    }

    #[inline]
    pub fn remove_mesh(&mut self, handle: u64) {
        self.meshes.remove(&handle);
    }

    #[inline]
    pub fn clear(&mut self) {
        self.meshes.clear();
    }

    #[inline]
    pub fn get(&self, handle: u64) -> Option<&CachedSpriteMesh> {
        self.meshes.get(&handle)
    }

    #[inline]
    pub fn len(&self) -> usize {
        self.meshes.len()
    }

    #[inline]
    pub fn is_empty(&self) -> bool {
        self.meshes.is_empty()
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
struct CachedBatchItemKey {
    mesh_handle: u64,
    mesh_version: u64,
    model_bits: [u32; 16],
    color_bits: [u32; 4],
    bake_color: u8,
    mirrored: u8,
}

impl CachedBatchItemKey {
    #[inline]
    fn from_item(item: &NativeSpriteBatchItem, mesh_version: u64) -> Self {
        Self {
            mesh_handle: item.mesh_handle,
            mesh_version,
            model_bits: item.model.map(f32::to_bits),
            color_bits: item.color.map(f32::to_bits),
            bake_color: item.bake_color,
            mirrored: item.mirrored,
        }
    }

    #[inline]
    fn matches(&self, item: &NativeSpriteBatchItem, mesh_version: u64) -> bool {
        self.mesh_handle == item.mesh_handle
            && self.mesh_version == mesh_version
            && self.bake_color == item.bake_color
            && self.mirrored == item.mirrored
            && self.color_bits == item.color.map(f32::to_bits)
            && self.model_bits == item.model.map(f32::to_bits)
    }
}

#[inline]
fn mix_u64(acc: u64, v: u64) -> u64 {
    acc.rotate_left(5)
        .wrapping_add(v)
        .wrapping_mul(0x517c_c1b7_2722_0a95)
}

fn hash_batch_slice(cache: &SpriteMeshCache, items: &[NativeSpriteBatchItem]) -> u64 {
    let mut h = mix_u64(0x9e37_79b9_7f4a_7c15, items.len() as u64);
    for item in items {
        let ver = cache.get(item.mesh_handle).map_or(0, |m| m.version);
        h = mix_u64(h, item.mesh_handle);
        h = mix_u64(h, ver);
        h = mix_u64(h, ((item.bake_color as u64) << 8) | (item.mirrored as u64));
        for c in item.color {
            h = mix_u64(h, c.to_bits() as u64);
        }
        for k in (0..16).step_by(2) {
            let pair =
                (item.model[k].to_bits() as u64) | ((item.model[k + 1].to_bits() as u64) << 32);
            h = mix_u64(h, pair);
        }
    }
    h
}

struct CachedBatchEntry {
    slot: usize,
    handle: u64,
    triangles: u32,
    vertices: u32,
    last_used_frame: u64,
    items: Vec<CachedBatchItemKey>,
}

/// Dynamic GPU mesh handle pool recycled across frames with idle high-water trimming and
/// content-keyed retention for unchanged merged sprite/canvas batches.
pub struct SpriteBatchPool {
    frame_cursor: usize,
    allocated_count: usize,
    frame_index: u64,
    last_high_water_frame: u64,
    retained_slots: [bool; MAX_DYNAMIC_HANDLES_PER_FRAME],
    cached_batches: HashMap<u64, Vec<CachedBatchEntry>>,
    cached_count: usize,
    free_entries: Vec<CachedBatchEntry>,
    free_buckets: Vec<Vec<CachedBatchEntry>>,
    empty_hashes_scratch: Vec<u64>,
}

impl Default for SpriteBatchPool {
    fn default() -> Self {
        Self {
            frame_cursor: 0,
            allocated_count: 0,
            frame_index: 0,
            last_high_water_frame: 0,
            retained_slots: [false; MAX_DYNAMIC_HANDLES_PER_FRAME],
            cached_batches: HashMap::new(),
            cached_count: 0,
            free_entries: Vec::new(),
            free_buckets: Vec::new(),
            empty_hashes_scratch: Vec::new(),
        }
    }
}

impl SpriteBatchPool {
    /// Allocates the next unretained dynamic GPU mesh handle for the current frame, or returns
    /// `None` once [`MAX_DYNAMIC_HANDLES_PER_FRAME`] handles are already in flight in the current
    /// unflushed command stream (preventing wrap-around overwrite of buffered draws).
    pub fn next_handle(&mut self) -> Option<u64> {
        while self.frame_cursor < MAX_DYNAMIC_HANDLES_PER_FRAME
            && self.retained_slots[self.frame_cursor]
        {
            self.frame_cursor += 1;
        }
        if self.frame_cursor >= MAX_DYNAMIC_HANDLES_PER_FRAME {
            return None;
        }
        let slot = self.frame_cursor;
        self.frame_cursor += 1;
        let needed = slot + 1;
        if needed > self.allocated_count {
            self.allocated_count = needed;
        }
        if needed > STEADY_DYNAMIC_HANDLES {
            self.last_high_water_frame = self.frame_index;
        }
        Some(SPRITE_BATCH_HANDLE_BASE + slot as u64)
    }

    fn lookup_cached_batch(
        &mut self,
        hash: u64,
        items: &[NativeSpriteBatchItem],
        cache: &SpriteMeshCache,
    ) -> Option<(u64, u32, u32)> {
        let bucket = self.cached_batches.get_mut(&hash)?;
        for entry in bucket.iter_mut() {
            if entry.items.len() != items.len() {
                continue;
            }
            let all_match = entry.items.iter().zip(items.iter()).all(|(k, item)| {
                cache
                    .get(item.mesh_handle)
                    .is_some_and(|m| k.matches(item, m.version))
            });
            if all_match {
                entry.last_used_frame = self.frame_index;
                if entry.slot + 1 > STEADY_DYNAMIC_HANDLES {
                    self.last_high_water_frame = self.frame_index;
                }
                return Some((entry.handle, entry.triangles, entry.vertices));
            }
        }
        None
    }

    fn retain_cached_batch(
        &mut self,
        hash: u64,
        handle: u64,
        triangles: u32,
        vertices: u32,
        items: &[NativeSpriteBatchItem],
        cache: &SpriteMeshCache,
    ) {
        if self.cached_count >= MAX_CACHED_BATCHES {
            return;
        }
        let slot = (handle - SPRITE_BATCH_HANDLE_BASE) as usize;
        if slot >= MAX_DYNAMIC_HANDLES_PER_FRAME || self.retained_slots[slot] {
            return;
        }
        let mut entry = self.free_entries.pop().unwrap_or_else(|| CachedBatchEntry {
            slot: 0,
            handle: 0,
            triangles: 0,
            vertices: 0,
            last_used_frame: 0,
            items: Vec::with_capacity(items.len()),
        });
        entry.slot = slot;
        entry.handle = handle;
        entry.triangles = triangles;
        entry.vertices = vertices;
        entry.last_used_frame = self.frame_index;
        entry.items.clear();
        entry.items.extend(items.iter().map(|item| {
            let ver = cache.get(item.mesh_handle).map_or(0, |m| m.version);
            CachedBatchItemKey::from_item(item, ver)
        }));
        self.retained_slots[slot] = true;
        self.cached_count += 1;
        if let Some(bucket) = self.cached_batches.get_mut(&hash) {
            bucket.push(entry);
        } else {
            let mut bucket = self.free_buckets.pop().unwrap_or_default();
            bucket.push(entry);
            self.cached_batches.insert(hash, bucket);
        }
    }

    /// Resets the per-frame handle cursor at `EndFrame`, evicts stale retained batch cache
    /// entries, and appends any excess idle dynamic handles (above [`STEADY_DYNAMIC_HANDLES`])
    /// into `retired_handles` so the backend can release their GPU buffers.
    pub fn end_frame(&mut self, retired_handles: &mut Vec<u64>) {
        self.frame_cursor = 0;
        self.frame_index = self.frame_index.wrapping_add(1);
        if self.cached_count > 0 {
            let now = self.frame_index;
            self.empty_hashes_scratch.clear();
            for (&hash, entries) in &mut self.cached_batches {
                let mut idx = 0;
                while idx < entries.len() {
                    if now.saturating_sub(entries[idx].last_used_frame) >= CACHED_BATCH_IDLE_FRAMES
                    {
                        let mut evicted = entries.swap_remove(idx);
                        self.retained_slots[evicted.slot] = false;
                        self.cached_count = self.cached_count.saturating_sub(1);
                        evicted.items.clear();
                        if evicted.items.capacity() > 256 {
                            evicted.items.shrink_to(256);
                        }
                        if self.free_entries.len() < MAX_CACHED_BATCHES {
                            self.free_entries.push(evicted);
                        }
                    } else {
                        idx += 1;
                    }
                }
                if entries.is_empty() {
                    self.empty_hashes_scratch.push(hash);
                }
            }
            for hash in self.empty_hashes_scratch.drain(..) {
                if let Some(bucket) = self.cached_batches.remove(&hash) {
                    if self.free_buckets.len() < MAX_CACHED_BATCHES {
                        self.free_buckets.push(bucket);
                    }
                }
            }
        }
        if self.allocated_count > STEADY_DYNAMIC_HANDLES
            && self.frame_index.saturating_sub(self.last_high_water_frame)
                >= DYNAMIC_HANDLE_IDLE_FRAMES
        {
            let mut new_allocated = STEADY_DYNAMIC_HANDLES;
            for slot in (STEADY_DYNAMIC_HANDLES..self.allocated_count).rev() {
                if self.retained_slots[slot] {
                    new_allocated = slot + 1;
                    break;
                }
            }
            for slot in new_allocated..self.allocated_count {
                retired_handles.push(SPRITE_BATCH_HANDLE_BASE + slot as u64);
            }
            self.allocated_count = new_allocated;
        }
    }

    /// Releases every allocated dynamic handle (e.g. domain reload / renderer reset).
    pub fn release_all(&mut self, retired_handles: &mut Vec<u64>) {
        for slot in 0..self.allocated_count {
            retired_handles.push(SPRITE_BATCH_HANDLE_BASE + slot as u64);
        }
        self.frame_cursor = 0;
        self.allocated_count = 0;
        self.last_high_water_frame = self.frame_index;
        self.retained_slots.fill(false);
        self.cached_batches.clear();
        self.cached_count = 0;
        self.free_entries.clear();
        self.free_buckets.clear();
        self.empty_hashes_scratch.clear();
    }
}

static GLOBAL_MESH_CACHE: OnceLock<RwLock<SpriteMeshCache>> = OnceLock::new();
static GLOBAL_HANDLE_POOL: OnceLock<Mutex<SpriteBatchPool>> = OnceLock::new();

#[inline]
pub fn global_cache() -> &'static RwLock<SpriteMeshCache> {
    GLOBAL_MESH_CACHE.get_or_init(|| RwLock::new(SpriteMeshCache::new()))
}

#[inline]
pub fn global_pool() -> &'static Mutex<SpriteBatchPool> {
    GLOBAL_HANDLE_POOL.get_or_init(|| Mutex::new(SpriteBatchPool::default()))
}

/// Quantizes a `DrawTint::Vertices` color identically to `unbound-render`'s `vertex_tint`
/// (each channel clamped to `0..=1`, multiplied by `255`, rounded half-up, divided by `255`;
/// `NaN` maps to `0.0`).
#[inline]
pub fn quantize_sprite_color(color: [f32; 4]) -> [f32; 4] {
    color.map(|c| {
        if c.is_nan() {
            0.0
        } else {
            (c.clamp(0.0, 1.0) * 255.0 + 0.5).floor() / 255.0
        }
    })
}

#[inline]
fn is_affine(m: &[f32; 16]) -> bool {
    m[3] == 0.0 && m[7] == 0.0 && m[11] == 0.0 && m[15] == 1.0
}

#[inline]
fn is_identity(m: &[f32; 16]) -> bool {
    m[0] == 1.0
        && m[1] == 0.0
        && m[2] == 0.0
        && m[3] == 0.0
        && m[4] == 0.0
        && m[5] == 1.0
        && m[6] == 0.0
        && m[7] == 0.0
        && m[8] == 0.0
        && m[9] == 0.0
        && m[10] == 1.0
        && m[11] == 0.0
        && m[12] == 0.0
        && m[13] == 0.0
        && m[14] == 0.0
        && m[15] == 1.0
}

#[inline(always)]
fn write_f32s<const N: usize>(dst: &mut [u8], vals: [f32; N]) {
    debug_assert!(dst.len() >= N * 4);
    // SAFETY: `[f32; N]` has no padding and `dst` has at least `N * 4` writable bytes.
    unsafe {
        std::ptr::copy_nonoverlapping(vals.as_ptr().cast::<u8>(), dst.as_mut_ptr(), N * 4);
    }
}

#[inline(always)]
fn copy_f32_arrays<const N: usize>(dst: &mut [u8], src: &[[f32; N]]) {
    let bytes = src.len() * N * 4;
    debug_assert!(dst.len() >= bytes);
    // SAFETY: `[[f32; N]]` is tightly packed f32 data with no padding.
    unsafe {
        std::ptr::copy_nonoverlapping(src.as_ptr().cast::<u8>(), dst.as_mut_ptr(), bytes);
    }
}

#[inline]
fn cross(a: [f32; 3], b: [f32; 3]) -> [f32; 3] {
    [
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    ]
}

#[inline]
fn normalize_or_fallback(v: [f32; 3], fallback: [f32; 3]) -> [f32; 3] {
    let len_sq = v[0] * v[0] + v[1] * v[1] + v[2] * v[2];
    if len_sq > 1e-24 && len_sq.is_finite() {
        let inv = 1.0 / len_sq.sqrt();
        [v[0] * inv, v[1] * inv, v[2] * inv]
    } else {
        fallback
    }
}

/// Packs `items[start..end]` directly into 4-section SoA `vertex_bytes` and `indices_out`.
/// Returns `all_positions_zero`.
pub fn pack_sprite_chunk_soa(
    cache: &SpriteMeshCache,
    items: &[NativeSpriteBatchItem],
    total_verts: u32,
    total_indices: u32,
    vertex_bytes: &mut [u8],
    indices_out: &mut Vec<u32>,
) -> bool {
    let sections = SoaSections::of(total_verts);
    debug_assert!(vertex_bytes.len() >= sections.total_bytes as usize);

    let n = total_verts as usize;
    let pos_end = n * POS_BYTES;
    let uv0_start = sections.uv0_offset as usize;
    let uv0_end = uv0_start + n * UV0_BYTES;
    let nt_start = sections.nt_offset as usize;
    let nt_end = nt_start + n * NT_BYTES;
    let cuv_start = sections.cuv_offset as usize;
    let cuv_end = cuv_start + n * CUV_BYTES;
    let total = sections.total_bytes as usize;

    // Zero any alignment padding gaps between sections.
    vertex_bytes[pos_end..uv0_start].fill(0);
    vertex_bytes[uv0_end..nt_start].fill(0);
    vertex_bytes[nt_end..cuv_start].fill(0);
    vertex_bytes[cuv_end..total].fill(0);

    let (pos_sec, rest) = vertex_bytes.split_at_mut(uv0_start);
    let (uv0_sec, rest) = rest.split_at_mut(nt_start - uv0_start);
    let (nt_sec, cuv_sec) = rest.split_at_mut(cuv_start - nt_start);

    indices_out.clear();
    indices_out.reserve(total_indices as usize);

    let mut base_v: usize = 0;
    let mut all_positions_zero = true;

    for item in items {
        let mesh = cache
            .get(item.mesh_handle)
            .expect("verified cached in planning pass");
        let vcount = mesh.positions.len();

        // If `mirrored != 0`, pre-multiply by F = diag(-1, 1, 1, 1) (negate row 0) so
        // `det(m) >= 0` and the emitted draw uses `model = F`.
        let mut m = item.model;
        if item.mirrored != 0 {
            m[0] = -m[0];
            m[4] = -m[4];
            m[8] = -m[8];
            m[12] = -m[12];
        }

        let col0 = [m[0], m[1], m[2]];
        let col1 = [m[4], m[5], m[6]];
        let col2 = [m[8], m[9], m[10]];
        // Cofactor matrix columns: C = det(A) * (A^-1)^T. Since det(A) >= 0, normalizing C * n
        // yields exact `UnityObjectToWorldNormal(n)` even under non-uniform scale or scale.z = 0.
        let cof0 = cross(col1, col2);
        let cof1 = cross(col2, col0);
        let cof2 = cross(col0, col1);

        let bake_color = item.bake_color != 0;
        let q_color = if bake_color {
            quantize_sprite_color(item.color)
        } else {
            DEFAULT_COLOR
        };

        let has_normals = !mesh.normals.is_empty();
        let has_tangents = !mesh.tangents.is_empty();
        let has_colors = !mesh.colors.is_empty();
        let has_uv0 = !mesh.uv0.is_empty();
        let has_uv123 = !mesh.uv123.is_empty();

        let identity_xform = item.mirrored == 0 && is_identity(&m);
        if identity_xform {
            // Section 0: Position (bulk memcpy)
            let p_start = base_v * POS_BYTES;
            copy_f32_arrays(
                &mut pos_sec[p_start..p_start + vcount * POS_BYTES],
                &mesh.positions,
            );
            if all_positions_zero
                && mesh
                    .positions
                    .iter()
                    .any(|p| p[0] != 0.0 || p[1] != 0.0 || p[2] != 0.0)
            {
                all_positions_zero = false;
            }

            // Section 1: UV0 (bulk memcpy or zero-fill)
            let u_start = base_v * UV0_BYTES;
            if has_uv0 {
                copy_f32_arrays(
                    &mut uv0_sec[u_start..u_start + vcount * UV0_BYTES],
                    &mesh.uv0,
                );
            } else {
                uv0_sec[u_start..u_start + vcount * UV0_BYTES].fill(0);
            }

            // Section 2: Normal + Tangent
            if has_normals && has_tangents {
                for i in 0..vcount {
                    let wn = mesh.normals[i];
                    let wt = mesh.tangents[i];
                    let nt_off = (base_v + i) * NT_BYTES;
                    write_f32s(
                        &mut nt_sec[nt_off..nt_off + NT_BYTES],
                        [wn[0], wn[1], wn[2], wt[0], wt[1], wt[2], wt[3]],
                    );
                }
            } else if !has_normals && !has_tangents {
                let def_nt = [
                    DEFAULT_NORMAL[0],
                    DEFAULT_NORMAL[1],
                    DEFAULT_NORMAL[2],
                    DEFAULT_TANGENT[0],
                    DEFAULT_TANGENT[1],
                    DEFAULT_TANGENT[2],
                    DEFAULT_TANGENT[3],
                ];
                for i in 0..vcount {
                    let nt_off = (base_v + i) * NT_BYTES;
                    write_f32s(&mut nt_sec[nt_off..nt_off + NT_BYTES], def_nt);
                }
            } else {
                for i in 0..vcount {
                    let wn = if has_normals {
                        mesh.normals[i]
                    } else {
                        DEFAULT_NORMAL
                    };
                    let wt = if has_tangents {
                        mesh.tangents[i]
                    } else {
                        DEFAULT_TANGENT
                    };
                    let nt_off = (base_v + i) * NT_BYTES;
                    write_f32s(
                        &mut nt_sec[nt_off..nt_off + NT_BYTES],
                        [wn[0], wn[1], wn[2], wt[0], wt[1], wt[2], wt[3]],
                    );
                }
            }

            // Section 3: Color + UV1..UV3
            for i in 0..vcount {
                let c = match (has_colors, bake_color) {
                    (true, true) => {
                        let mc = mesh.colors[i];
                        [
                            mc[0] * q_color[0],
                            mc[1] * q_color[1],
                            mc[2] * q_color[2],
                            mc[3] * q_color[3],
                        ]
                    }
                    (true, false) => mesh.colors[i],
                    (false, true) => q_color,
                    (false, false) => DEFAULT_COLOR,
                };
                let (u1, u2, u3) = if has_uv123 {
                    let extra = mesh.uv123[i];
                    (extra[0], extra[1], extra[2])
                } else {
                    let u0 = if has_uv0 { mesh.uv0[i] } else { ZERO_UV };
                    (u0, u0, u0)
                };
                let c_off = (base_v + i) * CUV_BYTES;
                write_f32s(
                    &mut cuv_sec[c_off..c_off + CUV_BYTES],
                    [
                        c[0], c[1], c[2], c[3], u1[0], u1[1], u1[2], u1[3], u2[0], u2[1], u2[2],
                        u2[3], u3[0], u3[1], u3[2], u3[3],
                    ],
                );
            }

            let base_u32 = base_v as u32;
            indices_out.extend(mesh.indices.iter().map(|&idx| base_u32 + idx));
            base_v += vcount;
            continue;
        }

        // Fast-path precomputed transformed default normal/tangent when uniform across vertices.
        let default_world_n = if !has_normals {
            normalize_or_fallback(
                [
                    cof0[0] * DEFAULT_NORMAL[0]
                        + cof1[0] * DEFAULT_NORMAL[1]
                        + cof2[0] * DEFAULT_NORMAL[2],
                    cof0[1] * DEFAULT_NORMAL[0]
                        + cof1[1] * DEFAULT_NORMAL[1]
                        + cof2[1] * DEFAULT_NORMAL[2],
                    cof0[2] * DEFAULT_NORMAL[0]
                        + cof1[2] * DEFAULT_NORMAL[1]
                        + cof2[2] * DEFAULT_NORMAL[2],
                ],
                DEFAULT_NORMAL,
            )
        } else {
            DEFAULT_NORMAL
        };
        let default_world_t = if !has_tangents {
            let txyz = normalize_or_fallback(
                [
                    col0[0] * DEFAULT_TANGENT[0]
                        + col1[0] * DEFAULT_TANGENT[1]
                        + col2[0] * DEFAULT_TANGENT[2],
                    col0[1] * DEFAULT_TANGENT[0]
                        + col1[1] * DEFAULT_TANGENT[1]
                        + col2[1] * DEFAULT_TANGENT[2],
                    col0[2] * DEFAULT_TANGENT[0]
                        + col1[2] * DEFAULT_TANGENT[1]
                        + col2[2] * DEFAULT_TANGENT[2],
                ],
                [DEFAULT_TANGENT[0], DEFAULT_TANGENT[1], DEFAULT_TANGENT[2]],
            );
            [txyz[0], txyz[1], txyz[2], DEFAULT_TANGENT[3]]
        } else {
            DEFAULT_TANGENT
        };

        for i in 0..vcount {
            let dst_v = base_v + i;

            // Section 0: Position
            let p = mesh.positions[i];
            let wx = m[0] * p[0] + m[4] * p[1] + m[8] * p[2] + m[12];
            let wy = m[1] * p[0] + m[5] * p[1] + m[9] * p[2] + m[13];
            let wz = m[2] * p[0] + m[6] * p[1] + m[10] * p[2] + m[14];
            if wx != 0.0 || wy != 0.0 || wz != 0.0 {
                all_positions_zero = false;
            }
            let p_off = dst_v * POS_BYTES;
            write_f32s(&mut pos_sec[p_off..p_off + POS_BYTES], [wx, wy, wz]);

            // Section 1: UV0
            let u0 = if has_uv0 { mesh.uv0[i] } else { ZERO_UV };
            let u_off = dst_v * UV0_BYTES;
            write_f32s(&mut uv0_sec[u_off..u_off + UV0_BYTES], u0);

            // Section 2: Normal + Tangent
            let wn = if has_normals {
                let n0 = mesh.normals[i];
                normalize_or_fallback(
                    [
                        cof0[0] * n0[0] + cof1[0] * n0[1] + cof2[0] * n0[2],
                        cof0[1] * n0[0] + cof1[1] * n0[1] + cof2[1] * n0[2],
                        cof0[2] * n0[0] + cof1[2] * n0[1] + cof2[2] * n0[2],
                    ],
                    n0,
                )
            } else {
                default_world_n
            };
            let wt = if has_tangents {
                let t0 = mesh.tangents[i];
                let txyz = normalize_or_fallback(
                    [
                        col0[0] * t0[0] + col1[0] * t0[1] + col2[0] * t0[2],
                        col0[1] * t0[0] + col1[1] * t0[1] + col2[1] * t0[2],
                        col0[2] * t0[0] + col1[2] * t0[1] + col2[2] * t0[2],
                    ],
                    [t0[0], t0[1], t0[2]],
                );
                [txyz[0], txyz[1], txyz[2], t0[3]]
            } else {
                default_world_t
            };
            let nt_off = dst_v * NT_BYTES;
            write_f32s(
                &mut nt_sec[nt_off..nt_off + NT_BYTES],
                [wn[0], wn[1], wn[2], wt[0], wt[1], wt[2], wt[3]],
            );

            // Section 3: Color + UV1..UV3
            let c = match (has_colors, bake_color) {
                (true, true) => {
                    let mc = mesh.colors[i];
                    [
                        mc[0] * q_color[0],
                        mc[1] * q_color[1],
                        mc[2] * q_color[2],
                        mc[3] * q_color[3],
                    ]
                }
                (true, false) => mesh.colors[i],
                (false, true) => q_color,
                (false, false) => DEFAULT_COLOR,
            };
            let (u1, u2, u3) = if has_uv123 {
                let extra = mesh.uv123[i];
                (extra[0], extra[1], extra[2])
            } else {
                (u0, u0, u0)
            };
            let c_off = dst_v * CUV_BYTES;
            write_f32s(
                &mut cuv_sec[c_off..c_off + CUV_BYTES],
                [
                    c[0], c[1], c[2], c[3], u1[0], u1[1], u1[2], u1[3], u2[0], u2[1], u2[2], u2[3],
                    u3[0], u3[1], u3[2], u3[3],
                ],
            );
        }

        let base_u32 = base_v as u32;
        for &idx in mesh.indices.iter() {
            indices_out.push(base_u32 + idx);
        }
        base_v += vcount;
    }

    all_positions_zero
}

/// Plans and builds merged SoA chunks for a contiguous run of compatible sprite draws.
///
/// For each merged chunk (`item_count >= 2`), invokes `upload_chunk(handle, total_verts,
/// total_indices, pack_fn)` where `pack_fn` fills the caller's pooled vertex/index buffers
/// directly in-place and returns `all_positions_zero`. Any uncached/ineligible item or
/// trailing 1-item chunk is emitted as a passthrough (`mesh_handle == 0`).
///
/// Returns the number of chunks written into `out_chunks`.
pub fn build_sprite_batch<F>(
    cache: &SpriteMeshCache,
    pool: &mut SpriteBatchPool,
    items: &[NativeSpriteBatchItem],
    out_chunks: &mut [NativeSpriteBatchChunk],
    mut upload_chunk: F,
) -> usize
where
    F: FnMut(u64, u32, u32, &mut dyn FnMut(&mut [u8], &mut Vec<u32>) -> bool),
{
    let count = items.len();
    if count == 0 || out_chunks.is_empty() {
        return 0;
    }

    let mut chunk_count = 0usize;
    let mut i = 0usize;
    while i < count {
        if chunk_count >= out_chunks.len() {
            break;
        }
        // Check if `items[i]` is eligible to start a merged chunk.
        let Some(first_mesh) = cache.get(items[i].mesh_handle) else {
            out_chunks[chunk_count] = NativeSpriteBatchChunk {
                mesh_handle: 0,
                first_item: i as u32,
                item_count: 1,
                triangles: 0,
                vertices: 0,
            };
            chunk_count += 1;
            i += 1;
            continue;
        };
        if !is_affine(&items[i].model) {
            out_chunks[chunk_count] = NativeSpriteBatchChunk {
                mesh_handle: 0,
                first_item: i as u32,
                item_count: 1,
                triangles: 0,
                vertices: 0,
            };
            chunk_count += 1;
            i += 1;
            continue;
        }

        let start = i;
        let mut total_verts = first_mesh.positions.len() as u32;
        let mut total_indices = first_mesh.indices.len() as u32;
        let mut j = i + 1;
        while j < count {
            if !is_affine(&items[j].model) {
                break;
            }
            let Some(m) = cache.get(items[j].mesh_handle) else {
                break;
            };
            let v = m.positions.len() as u32;
            let idx = m.indices.len() as u32;
            if total_verts.saturating_add(v) > MAX_BATCH_VERTICES {
                break;
            }
            total_verts += v;
            total_indices += idx;
            j += 1;
        }

        let item_count = j - start;
        if item_count < 2 {
            out_chunks[chunk_count] = NativeSpriteBatchChunk {
                mesh_handle: 0,
                first_item: start as u32,
                item_count: 1,
                triangles: 0,
                vertices: 0,
            };
            chunk_count += 1;
            i = j;
            continue;
        }

        let slice = &items[start..j];
        let chunk_hash = hash_batch_slice(cache, slice);
        if let Some((handle, triangles, reported_verts)) =
            pool.lookup_cached_batch(chunk_hash, slice, cache)
        {
            out_chunks[chunk_count] = NativeSpriteBatchChunk {
                mesh_handle: handle,
                first_item: start as u32,
                item_count: item_count as u32,
                triangles,
                vertices: reported_verts,
            };
            chunk_count += 1;
            i = j;
            continue;
        }

        let Some(handle) = pool.next_handle() else {
            out_chunks[chunk_count] = NativeSpriteBatchChunk {
                mesh_handle: 0,
                first_item: start as u32,
                item_count: item_count as u32,
                triangles: 0,
                vertices: 0,
            };
            chunk_count += 1;
            i = j;
            continue;
        };
        let mut pack = |vbuf: &mut [u8], ibuf: &mut Vec<u32>| -> bool {
            pack_sprite_chunk_soa(cache, slice, total_verts, total_indices, vbuf, ibuf)
        };
        upload_chunk(handle, total_verts, total_indices, &mut pack);

        let triangles = total_indices / 3;
        let reported_verts = total_verts.min(triangles.saturating_mul(3));
        pool.retain_cached_batch(chunk_hash, handle, triangles, reported_verts, slice, cache);
        out_chunks[chunk_count] = NativeSpriteBatchChunk {
            mesh_handle: handle,
            first_item: start as u32,
            item_count: item_count as u32,
            triangles,
            vertices: reported_verts,
        };
        chunk_count += 1;
        i = j;
    }

    chunk_count
}

#[cfg(test)]
mod tests {
    use super::*;

    fn identity() -> [f32; 16] {
        [
            1.0, 0.0, 0.0, 0.0, //
            0.0, 1.0, 0.0, 0.0, //
            0.0, 0.0, 1.0, 0.0, //
            0.0, 0.0, 0.0, 1.0, //
        ]
    }

    fn translation_scale(tx: f32, ty: f32, tz: f32, sx: f32, sy: f32, sz: f32) -> [f32; 16] {
        [
            sx, 0.0, 0.0, 0.0, //
            0.0, sy, 0.0, 0.0, //
            0.0, 0.0, sz, 0.0, //
            tx, ty, tz, 1.0, //
        ]
    }

    fn read_f32(bytes: &[u8], off: usize) -> f32 {
        f32::from_ne_bytes(bytes[off..off + 4].try_into().unwrap())
    }

    fn insert_quad(
        cache: &mut SpriteMeshCache,
        handle: u64,
        u_offset: f32,
        color: Option<[f32; 4]>,
    ) {
        let positions = [
            [-0.5, -0.5, 0.0],
            [-0.5, 0.5, 0.0],
            [0.5, 0.5, 0.0],
            [0.5, -0.5, 0.0],
        ];
        let normals = [[0.0, 0.0, -1.0]; 4];
        let tangents = [[1.0, 0.0, 0.0, -1.0]; 4];
        let colors = color.map_or_else(Vec::new, |c| vec![c; 4]);
        let uv0 = [
            [u_offset, 0.0, 0.0, 0.0],
            [u_offset, 1.0, 0.0, 0.0],
            [u_offset + 0.5, 1.0, 0.0, 0.0],
            [u_offset + 0.5, 0.0, 0.0, 0.0],
        ];
        let indices = [0u32, 1, 2, 2, 3, 0];
        cache.cache_mesh(
            handle,
            &positions,
            &normals,
            &tangents,
            &colors,
            &uv0,
            &[],
            &[],
            &[],
            false,
            &indices,
            true,
        );
    }

    #[test]
    fn merges_multiple_sprites_with_baked_quantized_colors_and_uvs() {
        let mut cache = SpriteMeshCache::new();
        let mut pool = SpriteBatchPool::default();
        insert_quad(&mut cache, 10, 0.0, None);
        insert_quad(&mut cache, 11, 0.5, Some([0.5, 1.0, 1.0, 1.0]));

        let items = [
            NativeSpriteBatchItem {
                mesh_handle: 10,
                model: translation_scale(2.0, 3.0, 0.5, 2.0, 4.0, 1.0),
                color: [0.5, 0.0, 1.5, -0.2],
                bake_color: 1,
                mirrored: 0,
                _pad: [0; 2],
            },
            NativeSpriteBatchItem {
                mesh_handle: 11,
                model: translation_scale(-1.0, 0.0, 0.0, 1.0, 1.0, 1.0),
                color: [1.0, 0.502, f32::NAN, 0.3],
                bake_color: 1,
                mirrored: 0,
                _pad: [0; 2],
            },
        ];

        let mut chunks = [NativeSpriteBatchChunk::default(); 4];
        let mut uploaded: Vec<(u64, Vec<u8>, Vec<u32>, bool)> = Vec::new();
        let n = build_sprite_batch(&cache, &mut pool, &items, &mut chunks, |h, v, idx, pack| {
            let sec = SoaSections::of(v);
            let mut vb = vec![0u8; sec.total_bytes as usize];
            let mut ib = Vec::with_capacity(idx as usize);
            let zero = pack(&mut vb, &mut ib);
            uploaded.push((h, vb, ib, zero));
        });

        assert_eq!(n, 1);
        assert_eq!(chunks[0].mesh_handle, SPRITE_BATCH_HANDLE_BASE);
        assert_eq!(chunks[0].first_item, 0);
        assert_eq!(chunks[0].item_count, 2);
        assert_eq!(chunks[0].triangles, 4);
        assert_eq!(chunks[0].vertices, 8);
        assert_eq!(uploaded.len(), 1);

        let (_, vb, ib, all_zero) = &uploaded[0];
        assert!(!all_zero);
        assert_eq!(ib.as_slice(), &[0, 1, 2, 2, 3, 0, 4, 5, 6, 6, 7, 4]);

        // Sprite 0 vertex 0: (-0.5*2 + 2, -0.5*4 + 3, 0.5) = (1.0, 1.0, 0.5)
        assert_eq!(read_f32(vb, 0), 1.0);
        assert_eq!(read_f32(vb, 4), 1.0);
        assert_eq!(read_f32(vb, 8), 0.5);

        // Sprite 0 baked color: [128/255, 0, 1.0, 0.0]
        let sec = SoaSections::of(8);
        let c0 = sec.cuv_offset as usize;
        assert!((read_f32(vb, c0) - 128.0 / 255.0).abs() < 1e-6);
        assert_eq!(read_f32(vb, c0 + 4), 0.0);
        assert_eq!(read_f32(vb, c0 + 8), 1.0);
        assert_eq!(read_f32(vb, c0 + 12), 0.0);
        // UV1 aliases UV0
        assert_eq!(read_f32(vb, c0 + 16), 0.0);

        // Sprite 1 vertex 4 color: mesh [0.5, 1, 1, 1] * quantized([1, 0.502, NaN, 0.3])
        let c4 = sec.cuv_offset as usize + 4 * CUV_BYTES;
        assert!((read_f32(vb, c4) - 0.5).abs() < 1e-6);
        assert!((read_f32(vb, c4 + 4) - 128.0 / 255.0).abs() < 1e-6);
        assert_eq!(read_f32(vb, c4 + 8), 0.0);
        assert!((read_f32(vb, c4 + 12) - 77.0 / 255.0).abs() < 1e-6);
    }

    #[test]
    fn mirrored_batch_preserves_world_positions_and_normal_orientation() {
        let mut cache = SpriteMeshCache::new();
        let mut pool = SpriteBatchPool::default();
        insert_quad(&mut cache, 20, 0.0, None);

        // Negative X scale (det < 0)
        let model = translation_scale(5.0, 2.0, 0.0, -2.0, 3.0, 1.0);
        let items = [
            NativeSpriteBatchItem {
                mesh_handle: 20,
                model,
                color: [1.0; 4],
                bake_color: 0,
                mirrored: 1,
                _pad: [0; 2],
            },
            NativeSpriteBatchItem {
                mesh_handle: 20,
                model,
                color: [1.0; 4],
                bake_color: 0,
                mirrored: 1,
                _pad: [0; 2],
            },
        ];

        let mut chunks = [NativeSpriteBatchChunk::default(); 2];
        let mut vb_out = Vec::new();
        let n = build_sprite_batch(&cache, &mut pool, &items, &mut chunks, |_, v, idx, pack| {
            let sec = SoaSections::of(v);
            let mut vb = vec![0u8; sec.total_bytes as usize];
            let mut ib = Vec::with_capacity(idx as usize);
            pack(&mut vb, &mut ib);
            vb_out = vb;
        });
        assert_eq!(n, 1);

        // World pos of (-0.5, -0.5, 0) under model is (-0.5 * -2 + 5, -0.5 * 3 + 2, 0) = (6.0, 0.5, 0).
        // Baked pos is F * world = (-6.0, 0.5, 0), so F * baked = (6.0, 0.5, 0)!
        assert_eq!(read_f32(&vb_out, 0), -6.0);
        assert_eq!(read_f32(&vb_out, 4), 0.5);
        assert_eq!(read_f32(&vb_out, 8), 0.0);

        // Normal under F*model (det > 0): still (0, 0, -1), finite.
        let sec = SoaSections::of(8);
        let nt = sec.nt_offset as usize;
        assert_eq!(read_f32(&vb_out, nt), 0.0);
        assert_eq!(read_f32(&vb_out, nt + 4), 0.0);
        assert_eq!(read_f32(&vb_out, nt + 8), -1.0);
        // Tangent under F*model: col0 of F*model is (+2, 0, 0) -> normalized (+1, 0, 0), w=-1.
        assert_eq!(read_f32(&vb_out, nt + 12), 1.0);
        assert_eq!(read_f32(&vb_out, nt + 24), -1.0);
    }

    #[test]
    fn handles_zero_z_scale_and_degenerate_scale_without_nan() {
        let mut cache = SpriteMeshCache::new();
        let mut pool = SpriteBatchPool::default();
        insert_quad(&mut cache, 30, 0.0, None);

        let items = [
            NativeSpriteBatchItem {
                mesh_handle: 30,
                model: translation_scale(0.0, 0.0, 0.0, 1.0, 1.0, 0.0),
                color: [1.0; 4],
                bake_color: 1,
                mirrored: 0,
                _pad: [0; 2],
            },
            NativeSpriteBatchItem {
                mesh_handle: 30,
                model: translation_scale(1.0, 0.0, 0.0, 0.0, 0.0, 0.0),
                color: [1.0; 4],
                bake_color: 1,
                mirrored: 0,
                _pad: [0; 2],
            },
        ];

        let mut chunks = [NativeSpriteBatchChunk::default(); 2];
        let mut vb_out = Vec::new();
        let n = build_sprite_batch(&cache, &mut pool, &items, &mut chunks, |_, v, idx, pack| {
            let sec = SoaSections::of(v);
            let mut vb = vec![0u8; sec.total_bytes as usize];
            let mut ib = Vec::with_capacity(idx as usize);
            pack(&mut vb, &mut ib);
            vb_out = vb;
        });
        assert_eq!(n, 1);
        for chunk in vb_out.chunks_exact(4) {
            let f = f32::from_ne_bytes(chunk.try_into().unwrap());
            assert!(f.is_finite(), "found non-finite float in packed vertices");
        }
        let sec = SoaSections::of(8);
        // scale.z == 0 preserves normal (0, 0, -1).
        assert_eq!(read_f32(&vb_out, sec.nt_offset as usize + 8), -1.0);
    }

    #[test]
    fn splits_huge_runs_over_max_batch_vertices_and_passes_through_uncached() {
        let mut cache = SpriteMeshCache::new();
        let mut pool = SpriteBatchPool::default();
        insert_quad(&mut cache, 40, 0.0, None);

        // 16_384 quads = 65_536 verts (> MAX_BATCH_VERTICES = 65_532) -> splits into 16_383 + 1 passthrough
        // Add 2 more quads after -> 16_383 + 3 = 2 merged chunks!
        let mut items = vec![
            NativeSpriteBatchItem {
                mesh_handle: 40,
                model: identity(),
                color: [1.0; 4],
                bake_color: 1,
                mirrored: 0,
                _pad: [0; 2],
            };
            16_386
        ];
        // Insert an uncached handle in the middle of the second chunk.
        items[16_384].mesh_handle = 9999;

        let mut chunks = [NativeSpriteBatchChunk::default(); 8];
        let mut upload_calls = 0usize;
        let n = build_sprite_batch(&cache, &mut pool, &items, &mut chunks, |_, v, idx, pack| {
            upload_calls += 1;
            let sec = SoaSections::of(v);
            let mut vb = vec![0u8; sec.total_bytes as usize];
            let mut ib = Vec::with_capacity(idx as usize);
            pack(&mut vb, &mut ib);
        });

        assert_eq!(n, 4);
        assert_eq!(upload_calls, 1);
        // Chunk 0: 16_383 merged quads (65_532 verts)
        assert_eq!(chunks[0].mesh_handle, SPRITE_BATCH_HANDLE_BASE);
        assert_eq!(chunks[0].first_item, 0);
        assert_eq!(chunks[0].item_count, 16_383);
        assert_eq!(chunks[0].vertices, 65_532);
        // Chunk 1: single item 16_383 before uncached item -> passthrough
        assert_eq!(chunks[1].mesh_handle, 0);
        assert_eq!(chunks[1].first_item, 16_383);
        assert_eq!(chunks[1].item_count, 1);
        // Chunk 2: uncached item 16_384 -> passthrough
        assert_eq!(chunks[2].mesh_handle, 0);
        assert_eq!(chunks[2].first_item, 16_384);
        assert_eq!(chunks[2].item_count, 1);
        // Chunk 3: trailing single item 16_385 -> passthrough
        assert_eq!(chunks[3].mesh_handle, 0);
        assert_eq!(chunks[3].first_item, 16_385);
        assert_eq!(chunks[3].item_count, 1);
    }

    #[test]
    fn deformed_mesh_update_and_pool_idle_trim() {
        let mut cache = SpriteMeshCache::new();
        insert_quad(&mut cache, 50, 0.0, None);
        let moved = [
            [1.0, 2.0, 3.0],
            [1.0, 3.0, 3.0],
            [2.0, 3.0, 3.0],
            [2.0, 2.0, 3.0],
        ];
        cache.update_mesh_deformed(50, &moved, &[], &[]);
        assert_eq!(cache.get(50).unwrap().positions[0], [1.0, 2.0, 3.0]);
        cache.remove_mesh(50);
        assert!(cache.get(50).is_none());

        let mut pool = SpriteBatchPool::default();
        for _ in 0..80 {
            assert!(pool.next_handle().is_some());
        }
        let mut retired = Vec::new();
        for _ in 0..(DYNAMIC_HANDLE_IDLE_FRAMES - 1) {
            pool.end_frame(&mut retired);
            assert!(retired.is_empty());
        }
        pool.end_frame(&mut retired);
        assert_eq!(retired.len(), 80 - STEADY_DYNAMIC_HANDLES);
        assert_eq!(
            retired[0],
            SPRITE_BATCH_HANDLE_BASE + STEADY_DYNAMIC_HANDLES as u64
        );
    }

    #[test]
    fn pool_exhaustion_falls_back_to_passthrough_without_wrapping_in_flight_handles() {
        let mut cache = SpriteMeshCache::new();
        let mut pool = SpriteBatchPool::default();
        insert_quad(&mut cache, 60, 0.0, None);

        for slot in 0..MAX_DYNAMIC_HANDLES_PER_FRAME {
            assert_eq!(
                pool.next_handle(),
                Some(SPRITE_BATCH_HANDLE_BASE + slot as u64)
            );
        }
        assert_eq!(pool.next_handle(), None);

        let items = [NativeSpriteBatchItem {
            mesh_handle: 60,
            model: identity(),
            color: [1.0; 4],
            bake_color: 1,
            mirrored: 0,
            _pad: [0; 2],
        }; 3];
        let mut chunks = [NativeSpriteBatchChunk::default(); 2];
        let mut upload_calls = 0usize;
        let n = build_sprite_batch(&cache, &mut pool, &items, &mut chunks, |_, _, _, _| {
            upload_calls += 1;
        });
        assert_eq!(n, 1);
        assert_eq!(upload_calls, 0);
        assert_eq!(chunks[0].mesh_handle, 0);
        assert_eq!(chunks[0].first_item, 0);
        assert_eq!(chunks[0].item_count, 3);

        // After end_frame(), slot 0 is available again cleanly.
        let mut retired = Vec::new();
        pool.end_frame(&mut retired);
        assert_eq!(pool.next_handle(), Some(SPRITE_BATCH_HANDLE_BASE));
    }

    #[test]
    fn ffi_abi_sizes_and_offsets_match_managed() {
        assert_eq!(std::mem::size_of::<NativeSpriteBatchItem>(), 96);
        assert_eq!(std::mem::align_of::<NativeSpriteBatchItem>(), 8);
        assert_eq!(std::mem::offset_of!(NativeSpriteBatchItem, mesh_handle), 0);
        assert_eq!(std::mem::offset_of!(NativeSpriteBatchItem, model), 8);
        assert_eq!(std::mem::offset_of!(NativeSpriteBatchItem, color), 72);
        assert_eq!(std::mem::offset_of!(NativeSpriteBatchItem, bake_color), 88);
        assert_eq!(std::mem::offset_of!(NativeSpriteBatchItem, mirrored), 89);

        assert_eq!(std::mem::size_of::<NativeSpriteBatchChunk>(), 24);
        assert_eq!(std::mem::align_of::<NativeSpriteBatchChunk>(), 8);
        assert_eq!(std::mem::offset_of!(NativeSpriteBatchChunk, mesh_handle), 0);
        assert_eq!(std::mem::offset_of!(NativeSpriteBatchChunk, first_item), 8);
        assert_eq!(std::mem::offset_of!(NativeSpriteBatchChunk, item_count), 12);
        assert_eq!(std::mem::offset_of!(NativeSpriteBatchChunk, triangles), 16);
        assert_eq!(std::mem::offset_of!(NativeSpriteBatchChunk, vertices), 20);
    }

    #[test]
    fn unchanged_batch_reuses_cached_handle_and_invalidates_on_mesh_or_transform_change() {
        let mut cache = SpriteMeshCache::new();
        let mut pool = SpriteBatchPool::default();
        insert_quad(&mut cache, 70, 0.0, None);
        insert_quad(&mut cache, 71, 0.25, None);

        let mut items = [
            NativeSpriteBatchItem {
                mesh_handle: 70,
                model: identity(),
                color: [1.0; 4],
                bake_color: 1,
                mirrored: 0,
                _pad: [0; 2],
            },
            NativeSpriteBatchItem {
                mesh_handle: 71,
                model: identity(),
                color: [1.0; 4],
                bake_color: 1,
                mirrored: 0,
                _pad: [0; 2],
            },
        ];
        let run = |cache: &SpriteMeshCache,
                   pool: &mut SpriteBatchPool,
                   items: &[NativeSpriteBatchItem],
                   uploads: &mut usize|
         -> NativeSpriteBatchChunk {
            let mut chunks = [NativeSpriteBatchChunk::default(); 2];
            let n = build_sprite_batch(cache, pool, items, &mut chunks, |_, v, idx, pack| {
                *uploads += 1;
                let sec = SoaSections::of(v);
                let mut vb = vec![0u8; sec.total_bytes as usize];
                let mut ib = Vec::with_capacity(idx as usize);
                pack(&mut vb, &mut ib);
            });
            assert_eq!(n, 1);
            chunks[0]
        };

        let mut uploads = 0usize;

        // Frame 1: miss -> packs & uploads once.
        let c1 = run(&cache, &mut pool, &items, &mut uploads);
        assert_eq!(uploads, 1);
        assert_eq!(c1.mesh_handle, SPRITE_BATCH_HANDLE_BASE);

        // Frame 2: identical inputs -> cache hit, zero repacking/upload.
        let mut retired = Vec::new();
        pool.end_frame(&mut retired);
        let c2 = run(&cache, &mut pool, &items, &mut uploads);
        assert_eq!(uploads, 1);
        assert_eq!(c2.mesh_handle, c1.mesh_handle);
        assert_eq!(c2.triangles, c1.triangles);

        // Control 1: deform one source mesh -> version bumps -> cache miss -> re-uploads.
        pool.end_frame(&mut retired);
        let moved = [
            [1.0, 0.0, 0.0],
            [1.0, 1.0, 0.0],
            [2.0, 1.0, 0.0],
            [2.0, 0.0, 0.0],
        ];
        cache.update_mesh_deformed(70, &moved, &[], &[]);
        let c3 = run(&cache, &mut pool, &items, &mut uploads);
        assert_eq!(uploads, 2);
        assert_ne!(c3.mesh_handle, c1.mesh_handle);

        // Control 2: change item transform -> cache miss -> re-uploads.
        pool.end_frame(&mut retired);
        items[1].model = translation_scale(3.0, 4.0, 0.0, 1.0, 1.0, 1.0);
        let c4 = run(&cache, &mut pool, &items, &mut uploads);
        assert_eq!(uploads, 3);
        assert_ne!(c4.mesh_handle, c3.mesh_handle);

        // After CACHED_BATCH_IDLE_FRAMES unused frames, stale retained entries are evicted.
        for _ in 0..CACHED_BATCH_IDLE_FRAMES {
            pool.end_frame(&mut retired);
        }
        assert_eq!(pool.cached_count, 0);
        assert_eq!(pool.next_handle(), Some(SPRITE_BATCH_HANDLE_BASE));
    }
}
