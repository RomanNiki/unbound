//! Reusable `MAP_WRITE | COPY_SRC` staging ring for per-submission uniform and buffer uploads.
//!
//! Coalesces all CPU-to-GPU buffer uploads for a submission into a single mapped staging buffer
//! copied inside the submission's `wgpu::CommandEncoder`, eliminating per-write transient
//! `wgpu` staging buffer allocations and extra `pending_writes` command buffers across Metal,
//! Vulkan, and OpenGL Core.

use std::sync::{Arc, Mutex};

/// Minimum ring chunk size (256 KB) so steady-state frames reuse one chunk without tiny allocs.
const MIN_CHUNK_BYTES: u64 = 256 * 1024;
/// Chunks larger than this threshold use 1 MiB granularity instead of power-of-two doubling,
/// and are released after [`IDLE_CHUNK_FRAMES`] idle frames.
const HIGH_WATER_CHUNK_BYTES: u64 = 1024 * 1024;
/// Idle frames before releasing an oversized staging chunk.
const IDLE_CHUNK_FRAMES: u64 = 16;
/// Maximum number of free staging chunks retained in the pool to bound steady-state VRAM/RSS
/// while covering multi-frame in-flight uniform + upload staging across asynchronous GPU frames.
const MAX_RETAINED_CHUNKS: usize = 12;

/// Smooth GPU buffer sizing: power-of-two up to 1 MiB, then 1 MiB steps with ~6.25% headroom so
/// multi-megabyte uniform/staging buffers avoid 2x power-of-two VRAM bloat while preventing
/// frame-to-frame draw-count jitter from triggering reallocations.
pub(crate) fn rounded_buffer_size(required: u64, min_bytes: u64, max_bytes: u64) -> u64 {
    let clamped_min = min_bytes.min(max_bytes);
    if required <= HIGH_WATER_CHUNK_BYTES {
        required
            .checked_next_power_of_two()
            .unwrap_or(max_bytes)
            .max(clamped_min)
            .min(max_bytes)
            .next_multiple_of(wgpu::COPY_BUFFER_ALIGNMENT)
    } else {
        let with_headroom = required.saturating_add(required >> 4);
        let step = HIGH_WATER_CHUNK_BYTES;
        let rounded = with_headroom
            .checked_next_multiple_of(step)
            .unwrap_or(max_bytes);
        rounded
            .max(clamped_min)
            .min(max_bytes)
            .next_multiple_of(wgpu::COPY_BUFFER_ALIGNMENT)
    }
}

struct Chunk {
    buffer: wgpu::Buffer,
    size: u64,
    last_used_frame: u64,
}

/// A mapped `MAP_WRITE | COPY_SRC` buffer checked out from [`StagingRing`] for one submission.
pub(super) struct AcquiredChunk {
    pub(super) buffer: wgpu::Buffer,
    size: u64,
    last_used_frame: u64,
}

impl AcquiredChunk {
    pub(super) fn into_parts(self) -> (wgpu::Buffer, u64, u64) {
        (self.buffer, self.size, self.last_used_frame)
    }

    pub(super) fn from_parts(buffer: wgpu::Buffer, size: u64, last_used_frame: u64) -> Self {
        Self {
            buffer,
            size,
            last_used_frame,
        }
    }
}

/// Asynchronous staging buffer ring recycled via `map_async(MapMode::Write)` after GPU submission.
#[derive(Default)]
pub(super) struct StagingRing {
    free: Vec<Chunk>,
    returned: Arc<Mutex<Vec<Chunk>>>,
    #[cfg(test)]
    allocations: u64,
}

impl StagingRing {
    fn drain_returned(&mut self) {
        if let Ok(mut guard) = self.returned.lock()
            && !guard.is_empty()
        {
            self.free.append(&mut guard);
        }
    }

    fn take_best_fit(&mut self, required: u64) -> Option<Chunk> {
        // Avoid handing a multi-megabyte uniform chunk to a tiny pre-stage upload (which would
        // force the next uniform stream acquisition to allocate a duplicate large chunk).
        let max_acceptable = required.max(MIN_CHUNK_BYTES).saturating_mul(4);
        let mut best_idx: Option<usize> = None;
        let mut best_size = u64::MAX;
        for (idx, chunk) in self.free.iter().enumerate() {
            if chunk.size >= required && chunk.size <= max_acceptable && chunk.size < best_size {
                best_idx = Some(idx);
                best_size = chunk.size;
            }
        }
        best_idx.map(|idx| self.free.swap_remove(idx))
    }

    /// Acquires a mapped staging buffer of at least `required_bytes` (4-byte aligned).
    /// Returns `None` if `required_bytes == 0` or exceeds `device.limits().max_buffer_size`.
    pub(super) fn acquire(
        &mut self,
        device: &wgpu::Device,
        required_bytes: u64,
        frame: u64,
    ) -> Option<AcquiredChunk> {
        let required = required_bytes.next_multiple_of(wgpu::COPY_BUFFER_ALIGNMENT);
        if required == 0 {
            return None;
        }
        let max_size = device.limits().max_buffer_size;
        if required > max_size {
            return None;
        }

        self.drain_returned();
        if let Some(chunk) = self.take_best_fit(required) {
            return Some(AcquiredChunk {
                buffer: chunk.buffer,
                size: chunk.size,
                last_used_frame: frame,
            });
        }

        // Poll once without blocking to reclaim chunks whose GPU submissions have already finished.
        let _ = device.poll(wgpu::PollType::Poll);
        self.drain_returned();
        if let Some(chunk) = self.take_best_fit(required) {
            return Some(AcquiredChunk {
                buffer: chunk.buffer,
                size: chunk.size,
                last_used_frame: frame,
            });
        }

        // Cap retained undersized chunks before allocating a larger tier so growth stays bounded.
        if self.free.len() >= MAX_RETAINED_CHUNKS {
            self.free.sort_by_key(|c| c.size);
            self.free.remove(0);
        }

        let alloc_size = rounded_buffer_size(required, MIN_CHUNK_BYTES, max_size);
        let buffer = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("unbound staging ring"),
            size: alloc_size,
            usage: wgpu::BufferUsages::MAP_WRITE | wgpu::BufferUsages::COPY_SRC,
            mapped_at_creation: true,
        });
        #[cfg(test)]
        {
            self.allocations += 1;
        }
        Some(AcquiredChunk {
            buffer,
            size: alloc_size,
            last_used_frame: frame,
        })
    }

    /// Arms asynchronous remapping of a submitted chunk so a future submission can reuse it.
    pub(super) fn recycle(&self, chunk: AcquiredChunk) {
        let buffer = chunk.buffer;
        let size = chunk.size;
        let last_used_frame = chunk.last_used_frame;
        let returned = Arc::clone(&self.returned);
        let callback_buf = buffer.clone();
        buffer
            .slice(..)
            .map_async(wgpu::MapMode::Write, move |result| {
                if result.is_ok()
                    && let Ok(mut guard) = returned.lock()
                    && guard.len() < MAX_RETAINED_CHUNKS
                {
                    guard.push(Chunk {
                        buffer: callback_buf,
                        size,
                        last_used_frame,
                    });
                }
            });
    }

    /// Returns an acquired chunk that was never unmapped/submitted directly to the free pool.
    pub(super) fn return_mapped_unused(&mut self, chunk: AcquiredChunk) {
        if self.free.len() < MAX_RETAINED_CHUNKS {
            self.free.push(Chunk {
                buffer: chunk.buffer,
                size: chunk.size,
                last_used_frame: chunk.last_used_frame,
            });
        }
    }

    /// Drops oversized idle chunks and enforces the retained chunk cap.
    pub(super) fn prune_idle(&mut self, frame: u64) {
        self.drain_returned();
        self.free.retain(|chunk| {
            !(chunk.size > HIGH_WATER_CHUNK_BYTES
                && frame.saturating_sub(chunk.last_used_frame) >= IDLE_CHUNK_FRAMES)
        });
        if self.free.len() > MAX_RETAINED_CHUNKS {
            self.free
                .sort_by(|a, b| b.last_used_frame.cmp(&a.last_used_frame));
            self.free.truncate(MAX_RETAINED_CHUNKS);
        }
    }

    /// Releases all pooled buffers on renderer teardown.
    pub(super) fn clear(&mut self) {
        self.free.clear();
        if let Ok(mut guard) = self.returned.lock() {
            guard.clear();
        }
    }

    #[cfg(test)]
    pub(super) fn allocations(&self) -> u64 {
        self.allocations
    }
}
