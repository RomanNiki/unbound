//! Budgeted, LRU-cached native GPU thumbnail manager for the Project Browser.
//!
//! Renders Textures, Sprites (including sub-asset sprite sheet crops), Materials, Prefabs,
//! Models, and Meshes directly on the GPU via `GuiOpCode::AssetThumbnailRender` and
//! `ViewportBlitter::blit_thumbnail_texture`, storing results in a bounded pool of reusable
//! `wgpu::Texture` + `egui::TextureId` slots (zero CPU pixel readback, zero JSON, zero
//! per-frame allocations on idle cache hits).

use std::collections::{HashMap, HashSet, VecDeque};
use unbound_app::overlay::ViewportBlitter;
use unbound_runtime::editor_gui_ffi::NativeThumbnailResult;

pub const DEFAULT_THUMBNAIL_CAPACITY: usize = 256;
pub const DEFAULT_THUMBNAIL_SIZE: u32 = 128;
pub const DEFAULT_PER_FRAME_BUDGET: usize = 2;
pub const DEFAULT_MAX_IN_FLIGHT: usize = 4;
const MAX_BLIT_RETRIES: u8 = 2;

/// Dispatched thumbnail render request tagged with the cache epoch at dispatch time so stale
/// responses arriving after `invalidate_path` / `invalidate_all` are discarded.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ThumbnailRequest {
    pub path: String,
    pub sub_asset_id: i32,
    pub epoch: u64,
}

#[inline]
fn contains_ascii_ci(haystack: &str, needle_lower: &str) -> bool {
    let h = haystack.as_bytes();
    let n = needle_lower.as_bytes();
    if n.is_empty() {
        return true;
    }
    if n.len() > h.len() {
        return false;
    }
    h.windows(n.len()).any(|w| w.eq_ignore_ascii_case(n))
}

/// Cache key identifying either a main asset (`sub_asset_id == 0`) or a specific sub-asset.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct ThumbnailKey {
    pub path: String,
    pub sub_asset_id: i32,
}

impl ThumbnailKey {
    pub fn main_asset(path: impl Into<String>) -> Self {
        Self {
            path: path.into(),
            sub_asset_id: 0,
        }
    }

    pub fn sub_asset(path: impl Into<String>, sub_asset_id: i32) -> Self {
        Self {
            path: path.into(),
            sub_asset_id,
        }
    }
}

/// Ready-to-paint GPU thumbnail handle returned on cache hits.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ThumbnailEntry {
    pub egui_id: egui::TextureId,
    pub width: u32,
    pub height: u32,
}

impl ThumbnailEntry {
    pub fn aspect(&self) -> f32 {
        if self.width == 0 || self.height == 0 {
            1.0
        } else {
            (self.width as f32 / self.height as f32).clamp(0.15, 6.0)
        }
    }
}

struct ThumbnailGpuSlot {
    _texture: wgpu::Texture,
    view: wgpu::TextureView,
    egui_id: egui::TextureId,
    size: u32,
}

#[derive(Clone, Debug)]
enum RecordState {
    /// Backed by `gpu_slots[slot_idx]` (or synthetic `egui_id` in headless unit tests).
    Ready {
        slot_idx: usize,
        egui_id: egui::TextureId,
        width: u32,
        height: u32,
    },
    /// Asset has no 2D/3D visual preview (e.g., empty prefab or script) — use crisp vector icon.
    FallbackIcon,
}

#[derive(Clone, Debug)]
struct ThumbnailRecord {
    state: RecordState,
    last_used_frame: u64,
}

#[derive(Clone, Debug)]
struct PendingThumbnailBlit {
    key: ThumbnailKey,
    texture_handle: u64,
    width: u32,
    height: u32,
}

/// Bounded LRU GPU thumbnail cache with per-frame request budgeting and dirty invalidation.
pub struct ThumbnailCache {
    capacity: usize,
    thumb_size: u32,
    per_frame_budget: usize,
    max_in_flight: usize,
    entries: HashMap<ThumbnailKey, ThumbnailRecord>,
    gpu_slots: Vec<ThumbnailGpuSlot>,
    free_slots: Vec<usize>,
    pending_requests: VecDeque<ThumbnailKey>,
    queued_set: HashSet<ThumbnailKey>,
    /// Key -> cache epoch when the request was dispatched.
    in_flight: HashMap<ThumbnailKey, u64>,
    pending_blits: Vec<PendingThumbnailBlit>,
    /// Tracks consecutive failed GPU blits per key (e.g. unfilterable float textures) so a
    /// permanently unblittable texture falls back to a vector icon instead of looping forever.
    blit_retries: HashMap<ThumbnailKey, u8>,
    /// Monotonic invalidation epoch incremented on `invalidate_path` / `invalidate_all` / `release_gpu`.
    epoch: u64,
    /// Reusable lookup key so steady-state `lookup_or_enqueue` hits allocate zero Strings.
    scratch_key: ThumbnailKey,
}

impl Default for ThumbnailCache {
    fn default() -> Self {
        Self::new(
            DEFAULT_THUMBNAIL_CAPACITY,
            DEFAULT_THUMBNAIL_SIZE,
            DEFAULT_PER_FRAME_BUDGET,
        )
    }
}

impl ThumbnailCache {
    pub fn new(capacity: usize, thumb_size: u32, per_frame_budget: usize) -> Self {
        let cap = capacity.max(1);
        let budget = per_frame_budget.max(1);
        Self {
            capacity: cap,
            thumb_size: thumb_size.clamp(32, 256),
            per_frame_budget: budget,
            max_in_flight: (budget * 2).max(DEFAULT_MAX_IN_FLIGHT),
            entries: HashMap::with_capacity(cap.min(256)),
            gpu_slots: Vec::new(),
            free_slots: Vec::new(),
            pending_requests: VecDeque::new(),
            queued_set: HashSet::new(),
            in_flight: HashMap::new(),
            pending_blits: Vec::new(),
            blit_retries: HashMap::new(),
            epoch: 1,
            scratch_key: ThumbnailKey {
                path: String::with_capacity(128),
                sub_asset_id: 0,
            },
        }
    }

    pub fn thumbnail_size(&self) -> u32 {
        self.thumb_size
    }

    pub fn capacity(&self) -> usize {
        self.capacity
    }

    pub fn per_frame_budget(&self) -> usize {
        self.per_frame_budget
    }

    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    pub fn ready_count(&self) -> usize {
        self.entries
            .values()
            .filter(|r| matches!(r.state, RecordState::Ready { .. }))
            .count()
    }

    pub fn pending_request_count(&self) -> usize {
        self.pending_requests.len()
    }

    pub fn in_flight_count(&self) -> usize {
        self.in_flight.len()
    }

    pub fn has_pending_work(&self) -> bool {
        !self.pending_requests.is_empty()
            || !self.in_flight.is_empty()
            || !self.pending_blits.is_empty()
    }

    /// Returns true if a main asset can produce a live GPU thumbnail (Textures, Sprites,
    /// Materials, Prefabs, Models, Meshes). Scripts, Folders, Scenes, and Audio clips use
    /// crisp vector icons directly without issuing GPU thumbnail requests.
    pub fn is_thumbnail_eligible(asset_type: &str, path: &str, is_folder: bool) -> bool {
        if is_folder {
            return false;
        }
        if let Some((_, ext)) = path.rsplit_once('.')
            && (ext.eq_ignore_ascii_case("png")
                || ext.eq_ignore_ascii_case("jpg")
                || ext.eq_ignore_ascii_case("jpeg")
                || ext.eq_ignore_ascii_case("tga")
                || ext.eq_ignore_ascii_case("psd")
                || ext.eq_ignore_ascii_case("bmp")
                || ext.eq_ignore_ascii_case("tif")
                || ext.eq_ignore_ascii_case("tiff")
                || ext.eq_ignore_ascii_case("gif")
                || ext.eq_ignore_ascii_case("webp")
                || ext.eq_ignore_ascii_case("exr")
                || ext.eq_ignore_ascii_case("hdr")
                || ext.eq_ignore_ascii_case("mat")
                || ext.eq_ignore_ascii_case("prefab")
                || ext.eq_ignore_ascii_case("fbx")
                || ext.eq_ignore_ascii_case("obj")
                || ext.eq_ignore_ascii_case("glb")
                || ext.eq_ignore_ascii_case("gltf")
                || ext.eq_ignore_ascii_case("dae")
                || ext.eq_ignore_ascii_case("3ds")
                || ext.eq_ignore_ascii_case("blend")
                || ext.eq_ignore_ascii_case("mesh"))
        {
            return true;
        }
        contains_ascii_ci(asset_type, "texture")
            || contains_ascii_ci(asset_type, "sprite")
            || contains_ascii_ci(asset_type, "material")
            || contains_ascii_ci(asset_type, "mesh")
    }

    /// Returns true if a sub-asset short type can produce a live GPU thumbnail.
    pub fn is_sub_asset_thumbnail_eligible(short_type: &str) -> bool {
        matches!(
            short_type,
            "Sprite" | "Texture2D" | "Texture" | "Material" | "Mesh" | "GameObject"
        )
    }

    /// Looks up a cached GPU thumbnail (updating its LRU timestamp with zero heap allocation on
    /// hit), or enqueues it for budgeted rendering on miss.
    pub fn lookup_or_enqueue(
        &mut self,
        path: &str,
        sub_asset_id: i32,
        frame: u64,
    ) -> Option<ThumbnailEntry> {
        self.scratch_key.path.clear();
        self.scratch_key.path.push_str(path);
        self.scratch_key.sub_asset_id = sub_asset_id;

        if let Some(rec) = self.entries.get_mut(&self.scratch_key) {
            rec.last_used_frame = frame;
            return match rec.state {
                RecordState::Ready {
                    egui_id,
                    width,
                    height,
                    ..
                } => Some(ThumbnailEntry {
                    egui_id,
                    width,
                    height,
                }),
                RecordState::FallbackIcon => None,
            };
        }

        if !self.queued_set.contains(&self.scratch_key)
            && !self.in_flight.contains_key(&self.scratch_key)
            && !self.pending_blits.iter().any(|b| b.key == self.scratch_key)
        {
            // Cap the pending queue to avoid unbounded growth while scrolling quickly through
            // thousands of assets; oldest off-screen requests drop first.
            let max_queue = self.capacity.saturating_mul(2).max(64);
            while self.pending_requests.len() >= max_queue {
                if let Some(dropped) = self.pending_requests.pop_front() {
                    self.queued_set.remove(&dropped);
                }
            }
            let key = ThumbnailKey {
                path: path.to_string(),
                sub_asset_id,
            };
            self.queued_set.insert(key.clone());
            self.pending_requests.push_back(key);
        }
        None
    }

    /// Drains up to `per_frame_budget` requests while bounding `in_flight + pending_blits` by
    /// `max_in_flight` so the managed thumbnail RT ring is never overwritten before GPU blits run.
    pub fn take_requests(&mut self) -> Vec<ThumbnailRequest> {
        let active_rt_slots = self.in_flight.len() + self.pending_blits.len();
        let available_slots = self.max_in_flight.saturating_sub(active_rt_slots);
        let take_count = self
            .per_frame_budget
            .min(available_slots)
            .min(self.pending_requests.len());
        if take_count == 0 {
            return Vec::new();
        }
        let req_epoch = self.epoch;
        let mut out = Vec::with_capacity(take_count);
        for _ in 0..take_count {
            if let Some(key) = self.pending_requests.pop_front() {
                self.queued_set.remove(&key);
                if !self.entries.contains_key(&key) {
                    self.in_flight.insert(key.clone(), req_epoch);
                    out.push(ThumbnailRequest {
                        path: key.path,
                        sub_asset_id: key.sub_asset_id,
                        epoch: req_epoch,
                    });
                }
            }
        }
        out
    }

    /// Records the managed `AssetThumbnailRender` response, discarding stale responses whose
    /// `request_epoch` predates an invalidation, or queuing a GPU blit for the next render pass.
    pub fn on_render_response(
        &mut self,
        result: NativeThumbnailResult,
        request_epoch: u64,
        frame: u64,
    ) {
        let key = ThumbnailKey {
            path: result.path,
            sub_asset_id: result.sub_asset_id,
        };
        if self.in_flight.get(&key).copied() != Some(request_epoch) {
            return;
        }
        self.in_flight.remove(&key);
        if result.texture_handle == 0 || result.kind == "icon" {
            self.blit_retries.remove(&key);
            self.evict_if_full();
            self.entries.insert(
                key,
                ThumbnailRecord {
                    state: RecordState::FallbackIcon,
                    last_used_frame: frame,
                },
            );
            return;
        }
        // Replace any older pending blit for the same key.
        if let Some(existing) = self.pending_blits.iter_mut().find(|b| b.key == key) {
            existing.texture_handle = result.texture_handle;
            existing.width = result.width;
            existing.height = result.height;
        } else {
            self.pending_blits.push(PendingThumbnailBlit {
                key,
                texture_handle: result.texture_handle,
                width: result.width,
                height: result.height,
            });
        }
    }

    /// Blits all newly rendered GPU thumbnails directly into cached `egui_wgpu` texture slots
    /// (zero CPU pixel readback).
    pub fn process_pending_blits(
        &mut self,
        device: &wgpu::Device,
        renderer: &mut egui_wgpu::Renderer,
        encoder: &mut wgpu::CommandEncoder,
        blitter: &mut dyn ViewportBlitter,
        frame: u64,
    ) {
        if self.pending_blits.is_empty() {
            return;
        }
        let blits = std::mem::take(&mut self.pending_blits);
        let size = self.thumb_size;
        let format = wgpu::TextureFormat::Rgba8Unorm;
        for blit in blits {
            // Check if an existing entry already owns a GPU slot we can overwrite in-place.
            let existing_slot = self.entries.get(&blit.key).and_then(|r| match r.state {
                RecordState::Ready { slot_idx, .. } => Some(slot_idx),
                RecordState::FallbackIcon => None,
            });
            let slot_idx = match existing_slot {
                Some(idx) if idx < self.gpu_slots.len() => idx,
                _ => self.acquire_gpu_slot(device, renderer, size, format),
            };
            let Some(slot) = self.gpu_slots.get(slot_idx) else {
                continue;
            };
            if let Some((src_w, src_h)) = blitter.blit_thumbnail_texture(
                encoder,
                &slot.view,
                (slot.size, slot.size),
                format,
                blit.texture_handle,
            ) {
                let w = if blit.width > 0 { blit.width } else { src_w };
                let h = if blit.height > 0 { blit.height } else { src_h };
                let egui_id = slot.egui_id;
                self.blit_retries.remove(&blit.key);
                self.entries.insert(
                    blit.key,
                    ThumbnailRecord {
                        state: RecordState::Ready {
                            slot_idx,
                            egui_id,
                            width: w,
                            height: h,
                        },
                        last_used_frame: frame,
                    },
                );
            } else {
                // Handle was not yet published or uses an unfilterable format (e.g. float HDR/EXR).
                // Allow up to MAX_BLIT_RETRIES for a 1-frame publish race, then fall back to a
                // crisp vector icon so we never spin in an infinite thumbnail render loop.
                if existing_slot.is_none() {
                    self.free_slots.push(slot_idx);
                }
                self.record_blit_failure(blit.key, frame);
            }
        }
    }

    fn record_blit_failure(&mut self, key: ThumbnailKey, frame: u64) {
        let attempts = {
            let entry = self.blit_retries.entry(key.clone()).or_insert(0);
            *entry = entry.saturating_add(1);
            *entry
        };
        if attempts >= MAX_BLIT_RETRIES {
            self.blit_retries.remove(&key);
            if let Some(removed) = self.entries.remove(&key)
                && let RecordState::Ready { slot_idx, .. } = removed.state
            {
                self.free_slots.push(slot_idx);
            }
            self.evict_if_full();
            self.entries.insert(
                key,
                ThumbnailRecord {
                    state: RecordState::FallbackIcon,
                    last_used_frame: frame,
                },
            );
        }
    }

    fn acquire_gpu_slot(
        &mut self,
        device: &wgpu::Device,
        renderer: &mut egui_wgpu::Renderer,
        size: u32,
        format: wgpu::TextureFormat,
    ) -> usize {
        if let Some(idx) = self.free_slots.pop() {
            return idx;
        }
        if self.gpu_slots.len() < self.capacity {
            let texture = device.create_texture(&wgpu::TextureDescriptor {
                label: Some("unbound project thumbnail"),
                size: wgpu::Extent3d {
                    width: size,
                    height: size,
                    depth_or_array_layers: 1,
                },
                mip_level_count: 1,
                sample_count: 1,
                dimension: wgpu::TextureDimension::D2,
                format,
                usage: wgpu::TextureUsages::RENDER_ATTACHMENT
                    | wgpu::TextureUsages::TEXTURE_BINDING,
                view_formats: &[],
            });
            let view = texture.create_view(&wgpu::TextureViewDescriptor::default());
            let egui_id = renderer.register_native_texture(device, &view, wgpu::FilterMode::Linear);
            let idx = self.gpu_slots.len();
            self.gpu_slots.push(ThumbnailGpuSlot {
                _texture: texture,
                view,
                egui_id,
                size,
            });
            return idx;
        }
        // Pool is full: evict the least-recently-used Ready entry and reuse its GPU slot.
        if let Some(evicted_slot) = self.evict_lru_ready_slot() {
            return evicted_slot;
        }
        // Fallback: evict any LRU entry and reuse slot 0.
        self.evict_lru_any();
        0
    }

    fn evict_if_full(&mut self) {
        while self.entries.len() >= self.capacity {
            if !self.evict_lru_any() {
                break;
            }
        }
    }

    fn evict_lru_ready_slot(&mut self) -> Option<usize> {
        let victim = self
            .entries
            .iter()
            .filter_map(|(k, r)| match r.state {
                RecordState::Ready { slot_idx, .. } => {
                    Some((k.clone(), r.last_used_frame, slot_idx))
                }
                RecordState::FallbackIcon => None,
            })
            .min_by_key(|(_, frame, _)| *frame);
        if let Some((key, _, slot_idx)) = victim {
            self.entries.remove(&key);
            Some(slot_idx)
        } else {
            None
        }
    }

    fn evict_lru_any(&mut self) -> bool {
        let victim = self
            .entries
            .iter()
            .min_by_key(|(_, r)| r.last_used_frame)
            .map(|(k, _)| k.clone());
        if let Some(key) = victim {
            if let Some(removed) = self.entries.remove(&key)
                && let RecordState::Ready { slot_idx, .. } = removed.state
            {
                self.free_slots.push(slot_idx);
            }
            true
        } else {
            false
        }
    }

    /// Invalidates all cached thumbnails (main asset + any sub-assets) for `path` (e.g. on
    /// AssetReimport, Material edit, or Prefab save).
    pub fn invalidate_path(&mut self, path: &str) {
        self.epoch = self.epoch.wrapping_add(1);
        let mut freed = Vec::new();
        self.entries.retain(|k, r| {
            if k.path.eq_ignore_ascii_case(path) {
                if let RecordState::Ready { slot_idx, .. } = r.state {
                    freed.push(slot_idx);
                }
                false
            } else {
                true
            }
        });
        self.free_slots.extend(freed);
        self.pending_blits
            .retain(|b| !b.key.path.eq_ignore_ascii_case(path));
        self.in_flight
            .retain(|k, _| !k.path.eq_ignore_ascii_case(path));
        self.blit_retries
            .retain(|k, _| !k.path.eq_ignore_ascii_case(path));
        self.pending_requests
            .retain(|k| !k.path.eq_ignore_ascii_case(path));
        self.queued_set
            .retain(|k| !k.path.eq_ignore_ascii_case(path));
    }

    /// Invalidates all cached thumbnails (keeps allocated GPU slots ready for reuse).
    pub fn invalidate_all(&mut self) {
        self.epoch = self.epoch.wrapping_add(1);
        self.entries.clear();
        self.free_slots.clear();
        for idx in (0..self.gpu_slots.len()).rev() {
            self.free_slots.push(idx);
        }
        self.pending_requests.clear();
        self.queued_set.clear();
        self.in_flight.clear();
        self.pending_blits.clear();
        self.blit_retries.clear();
    }

    /// Releases all GPU texture resources (called when the `wgpu` renderer shuts down).
    pub fn release_gpu(&mut self) {
        self.epoch = self.epoch.wrapping_add(1);
        self.entries.clear();
        self.gpu_slots.clear();
        self.free_slots.clear();
        self.pending_requests.clear();
        self.queued_set.clear();
        self.in_flight.clear();
        self.pending_blits.clear();
        self.blit_retries.clear();
    }

    #[cfg(test)]
    fn insert_ready_for_test(
        &mut self,
        path: &str,
        sub_asset_id: i32,
        egui_id: egui::TextureId,
        width: u32,
        height: u32,
        frame: u64,
    ) {
        self.evict_if_full();
        let slot_idx = self.free_slots.pop().unwrap_or(self.entries.len());
        let key = ThumbnailKey {
            path: path.to_string(),
            sub_asset_id,
        };
        self.in_flight.remove(&key);
        self.entries.insert(
            key,
            ThumbnailRecord {
                state: RecordState::Ready {
                    slot_idx,
                    egui_id,
                    width,
                    height,
                },
                last_used_frame: frame,
            },
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn thumbnail_cache_enforces_per_frame_budget_and_deduplicates() {
        let mut cache = ThumbnailCache::new(16, 128, 2);
        // Enqueue 5 unique assets + 2 duplicates.
        for path in [
            "Assets/A.png",
            "Assets/B.mat",
            "Assets/C.prefab",
            "Assets/D.fbx",
            "Assets/E.png",
            "Assets/A.png",
            "Assets/B.mat",
        ] {
            assert!(cache.lookup_or_enqueue(path, 0, 1).is_none());
        }
        assert_eq!(cache.pending_request_count(), 5);

        // Frame 1: drains strictly per_frame_budget (2).
        let batch1 = cache.take_requests();
        assert_eq!(batch1.len(), 2);
        assert_eq!(batch1[0].path, "Assets/A.png");
        assert_eq!(batch1[1].path, "Assets/B.mat");
        assert_eq!(cache.in_flight_count(), 2);
        assert_eq!(cache.pending_request_count(), 3);

        // Frame 2: drains next 2 (total in_flight = 4 == max_in_flight).
        let batch2 = cache.take_requests();
        assert_eq!(batch2.len(), 2);
        assert_eq!(cache.in_flight_count(), 4);

        // Frame 3: capped by max_in_flight until a response returns.
        let batch3 = cache.take_requests();
        assert!(batch3.is_empty());

        // Complete one request -> frees slot for the 5th asset.
        cache.on_render_response(
            NativeThumbnailResult {
                path: "Assets/A.png".into(),
                sub_asset_id: 0,
                kind: "icon".into(),
                texture_handle: 0,
                width: 0,
                height: 0,
                is_render_target: false,
            },
            batch1[0].epoch,
            3,
        );
        assert_eq!(cache.in_flight_count(), 3);
        let batch4 = cache.take_requests();
        assert_eq!(batch4.len(), 1);
        assert_eq!(batch4[0].path, "Assets/E.png");
    }

    #[test]
    fn thumbnail_cache_bounds_in_flight_plus_pending_blits_and_deduplicates_pending_blits() {
        let mut cache = ThumbnailCache::new(16, 128, 2);
        for path in [
            "Assets/A.mat",
            "Assets/B.mat",
            "Assets/C.mat",
            "Assets/D.mat",
            "Assets/E.mat",
        ] {
            assert!(cache.lookup_or_enqueue(path, 0, 1).is_none());
        }
        let b1 = cache.take_requests();
        let b2 = cache.take_requests();
        assert_eq!(cache.in_flight_count(), 4);

        // Response moves A from in_flight to pending_blits (RT still unblitted!).
        cache.on_render_response(
            NativeThumbnailResult {
                path: "Assets/A.mat".into(),
                sub_asset_id: 0,
                kind: "material".into(),
                texture_handle: 42,
                width: 128,
                height: 128,
                is_render_target: true,
            },
            b1[0].epoch,
            2,
        );
        assert_eq!(cache.in_flight_count(), 3);
        assert_eq!(cache.pending_blits.len(), 1);
        // Combined active RT slots == 4 == max_in_flight, so E must wait until A is blitted.
        assert!(cache.take_requests().is_empty());
        // Looking up A while in pending_blits must not re-enqueue A.
        assert!(cache.lookup_or_enqueue("Assets/A.mat", 0, 2).is_none());
        assert_eq!(cache.pending_request_count(), 1);
        let _ = b2;
    }

    #[test]
    fn thumbnail_cache_discards_stale_responses_after_invalidation_and_caps_blit_retries() {
        let mut cache = ThumbnailCache::new(16, 128, 2);
        assert!(cache.lookup_or_enqueue("Assets/Sky.exr", 0, 1).is_none());
        let first = cache.take_requests();
        assert_eq!(first.len(), 1);

        // Invalidate path while request is in flight, then re-enqueue.
        cache.invalidate_path("Assets/Sky.exr");
        assert!(cache.lookup_or_enqueue("Assets/Sky.exr", 0, 2).is_none());
        let second = cache.take_requests();
        assert_eq!(second.len(), 1);
        assert_ne!(first[0].epoch, second[0].epoch);

        // Stale response from the first epoch must be ignored without clearing the new in-flight request.
        cache.on_render_response(
            NativeThumbnailResult {
                path: "Assets/Sky.exr".into(),
                sub_asset_id: 0,
                kind: "texture".into(),
                texture_handle: 99,
                width: 128,
                height: 128,
                is_render_target: false,
            },
            first[0].epoch,
            3,
        );
        assert_eq!(cache.in_flight_count(), 1);
        assert!(cache.pending_blits.is_empty());

        // Exhaust MAX_BLIT_RETRIES -> transitions to FallbackIcon so lookup stops re-enqueueing.
        let key = ThumbnailKey::main_asset("Assets/Sky.exr");
        cache.record_blit_failure(key.clone(), 4);
        assert!(!cache.entries.contains_key(&key));
        cache.record_blit_failure(key.clone(), 5);
        assert!(matches!(
            cache.entries.get(&key).map(|r| &r.state),
            Some(RecordState::FallbackIcon)
        ));
        assert!(cache.lookup_or_enqueue("Assets/Sky.exr", 0, 6).is_none());
        assert_eq!(cache.pending_request_count(), 0);
    }

    #[test]
    fn thumbnail_cache_lru_evicts_oldest_untouched_entry() {
        let mut cache = ThumbnailCache::new(3, 128, 2);
        cache.insert_ready_for_test("Assets/A.png", 0, egui::TextureId::Managed(1), 64, 64, 1);
        cache.insert_ready_for_test("Assets/B.png", 0, egui::TextureId::Managed(2), 64, 64, 2);
        cache.insert_ready_for_test("Assets/C.png", 0, egui::TextureId::Managed(3), 64, 64, 3);
        assert_eq!(cache.len(), 3);

        // Touch A at frame 10 so B (frame 2) becomes the least-recently-used entry.
        let hit_a = cache.lookup_or_enqueue("Assets/A.png", 0, 10);
        assert_eq!(hit_a.unwrap().egui_id, egui::TextureId::Managed(1));

        // Inserting D must evict B, keeping A, C, and D.
        cache.insert_ready_for_test("Assets/D.png", 0, egui::TextureId::Managed(4), 64, 64, 11);
        assert_eq!(cache.len(), 3);
        assert!(cache.lookup_or_enqueue("Assets/A.png", 0, 12).is_some());
        assert!(cache.lookup_or_enqueue("Assets/C.png", 0, 12).is_some());
        assert!(cache.lookup_or_enqueue("Assets/D.png", 0, 12).is_some());
        assert!(cache.lookup_or_enqueue("Assets/B.png", 0, 12).is_none());
    }

    #[test]
    fn thumbnail_cache_invalidates_main_and_sub_assets_on_reimport() {
        let mut cache = ThumbnailCache::new(8, 128, 2);
        cache.insert_ready_for_test(
            "Assets/Sheet.png",
            0,
            egui::TextureId::Managed(1),
            128,
            128,
            1,
        );
        cache.insert_ready_for_test(
            "Assets/Sheet.png",
            42,
            egui::TextureId::Managed(2),
            32,
            32,
            1,
        );
        cache.insert_ready_for_test(
            "Assets/Keep.mat",
            0,
            egui::TextureId::Managed(3),
            128,
            128,
            1,
        );

        cache.invalidate_path("Assets/Sheet.png");
        assert_eq!(cache.len(), 1);
        assert!(cache.lookup_or_enqueue("Assets/Keep.mat", 0, 2).is_some());
        assert!(cache.lookup_or_enqueue("Assets/Sheet.png", 0, 2).is_none());
        assert!(cache.lookup_or_enqueue("Assets/Sheet.png", 42, 2).is_none());
    }

    #[test]
    fn thumbnail_eligibility_filters_non_visual_assets() {
        assert!(ThumbnailCache::is_thumbnail_eligible(
            "Texture2D",
            "Assets/Tex.png",
            false
        ));
        assert!(ThumbnailCache::is_thumbnail_eligible(
            "Material",
            "Assets/Mat.mat",
            false
        ));
        assert!(ThumbnailCache::is_thumbnail_eligible(
            "GameObject",
            "Assets/Hero.prefab",
            false
        ));
        assert!(ThumbnailCache::is_thumbnail_eligible(
            "GameObject",
            "Assets/Prop.fbx",
            false
        ));
        assert!(!ThumbnailCache::is_thumbnail_eligible(
            "MonoScript",
            "Assets/Player.cs",
            false
        ));
        assert!(!ThumbnailCache::is_thumbnail_eligible(
            "SceneAsset",
            "Assets/Main.unity",
            false
        ));
        assert!(!ThumbnailCache::is_thumbnail_eligible(
            "DefaultAsset",
            "Assets/Art",
            true
        ));
        assert!(ThumbnailCache::is_sub_asset_thumbnail_eligible("Sprite"));
        assert!(ThumbnailCache::is_sub_asset_thumbnail_eligible("Mesh"));
        assert!(!ThumbnailCache::is_sub_asset_thumbnail_eligible(
            "AnimationClip"
        ));
    }
}
