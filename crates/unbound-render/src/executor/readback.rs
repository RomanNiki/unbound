//! Shared staging storage and non-blocking asynchronous GPU readbacks.
use super::*;
use crate::protocol::{AsyncReadbackPoll, TextureReadOptions};
use std::sync::atomic::{AtomicU8, AtomicU64, AtomicUsize, Ordering};

// Reuse staging storage across nearby reads, then release its high-water allocation after a
// short idle span so occasional screenshots do not retain peak download memory indefinitely.
const STAGING_IDLE_FRAMES: u64 = 8;
/// Maximum number of recycled staging buffers retained for asynchronous GPU readbacks.
const MAX_POOLED_ASYNC_STAGING: usize = 16;
/// Minimum pooled async staging buffer allocation so tiny per-system readbacks share one tier.
const MIN_ASYNC_STAGING_BYTES: u64 = 256;

const MAP_PENDING: u8 = 0;
const MAP_OK: u8 = 1;
const MAP_ERR: u8 = 2;

#[derive(Default)]
pub(super) struct Staging {
    buffer: Option<wgpu::Buffer>,
    last_used: u64,
}

impl Staging {
    pub(super) fn frame(&mut self, frame: u64) {
        if frame.saturating_sub(self.last_used) >= STAGING_IDLE_FRAMES {
            self.buffer = None;
        }
    }
}

/// Request queued from the game thread for execution on the render thread in strict FIFO order.
pub(crate) enum AsyncReadbackRequest {
    Buffer {
        id: u64,
        handle: u64,
        offset: u64,
        size: u64,
    },
    Texture {
        id: u64,
        texture: u64,
        mip: u32,
        layer: u32,
        rect: [i32; 4],
        options: TextureReadOptions,
    },
}

/// Parameters required to unpack raw GPU texture rows into Unity's readback pixel layout.
#[derive(Clone, Copy)]
pub(super) struct TextureDecodeParams {
    pub(super) w: u32,
    pub(super) h: u32,
    pub(super) row: u32,
    pub(super) texel: u32,
    pub(super) format: wgpu::TextureFormat,
    pub(super) native_packed: wgpu::MetalPackedFormat,
    pub(super) alpha_only: bool,
    pub(super) top_down: bool,
    pub(super) float: bool,
    pub(super) unorm16_reciprocal: bool,
}

/// Unpacks mapped GPU texture staging bytes into bottom-first RGBA8 or RGBAFloat texels.
pub(super) fn decode_texture_readback(data: &[u8], p: &TextureDecodeParams) -> Option<Vec<u8>> {
    let TextureDecodeParams {
        w,
        h,
        row,
        texel,
        format,
        native_packed,
        alpha_only,
        top_down,
        float,
        unorm16_reciprocal,
    } = *p;
    let mut out = Vec::with_capacity((w * h) as usize * if float { 16 } else { 4 });
    for r in 0..h as usize {
        let r = if top_down { h as usize - 1 - r } else { r };
        let start = r * row as usize;
        let end = start + (w * texel) as usize;
        let line = data.get(start..end)?;
        if native_packed != wgpu::MetalPackedFormat::None {
            for pixel in line.chunks_exact(2) {
                let rgba = resources::unpack_metal_packed_texel(native_packed, pixel);
                for v in rgba {
                    if float {
                        out.extend_from_slice(&v.to_le_bytes());
                    } else {
                        out.push((v.clamp(0.0, 1.0) * 255.0).round() as u8);
                    }
                }
            }
            continue;
        }
        match format {
            wgpu::TextureFormat::Rgba8Unorm | wgpu::TextureFormat::Rgba8UnormSrgb if !float => {
                out.extend_from_slice(line);
            }
            wgpu::TextureFormat::Bgra8Unorm | wgpu::TextureFormat::Bgra8UnormSrgb if !float => {
                let dst_start = out.len();
                out.resize(dst_start + line.len(), 0);
                let dst = &mut out[dst_start..];
                for (src_px, dst_px) in line.chunks_exact(4).zip(dst.chunks_exact_mut(4)) {
                    dst_px[0] = src_px[2];
                    dst_px[1] = src_px[1];
                    dst_px[2] = src_px[0];
                    dst_px[3] = src_px[3];
                }
            }
            wgpu::TextureFormat::Rgba8Unorm
            | wgpu::TextureFormat::Rgba8UnormSrgb
            | wgpu::TextureFormat::Bgra8Unorm
            | wgpu::TextureFormat::Bgra8UnormSrgb => {
                for pixel in line.chunks_exact(4) {
                    for b in resources::rgba8_texel_to_rgba(format, pixel)? {
                        out.extend_from_slice(&(b as f32 / 255.0).to_le_bytes());
                    }
                }
            }
            wgpu::TextureFormat::Rgb9e5Ufloat => {
                for pixel in line.as_chunks::<4>().0 {
                    let rgb = unbound_compat::decode_rgb9e5(u32::from_le_bytes(*pixel));
                    for v in [rgb[0], rgb[1], rgb[2], 1.0] {
                        if float {
                            out.extend_from_slice(&v.to_le_bytes());
                        } else {
                            out.push((v.clamp(0.0, 1.0) * 255.0).round() as u8);
                        }
                    }
                }
            }
            wgpu::TextureFormat::R32Float
            | wgpu::TextureFormat::Rg32Float
            | wgpu::TextureFormat::Rgba32Float
            | wgpu::TextureFormat::R16Float
            | wgpu::TextureFormat::Rg16Float
            | wgpu::TextureFormat::Rgba16Float => {
                let half = matches!(
                    format,
                    wgpu::TextureFormat::R16Float
                        | wgpu::TextureFormat::Rg16Float
                        | wgpu::TextureFormat::Rgba16Float
                );
                for pixel in line.chunks_exact(texel as usize) {
                    let mut rgba = [0.0f32, 0.0, 0.0, 1.0];
                    for (i, bytes) in pixel.chunks_exact(if half { 2 } else { 4 }).enumerate() {
                        rgba[i] = if half {
                            resources::f16_to_f32(u16::from_le_bytes(bytes.try_into().unwrap()))
                        } else {
                            f32::from_le_bytes(bytes.try_into().unwrap())
                        };
                    }
                    for v in rgba {
                        if float {
                            out.extend_from_slice(&v.to_le_bytes());
                        } else {
                            out.push((v.clamp(0.0, 1.0) * 255.0).round() as u8);
                        }
                    }
                }
            }
            wgpu::TextureFormat::R16Unorm
            | wgpu::TextureFormat::Rg16Unorm
            | wgpu::TextureFormat::Rgba16Unorm
            | wgpu::TextureFormat::Rgb10a2Unorm
            | wgpu::TextureFormat::R8Snorm
            | wgpu::TextureFormat::Rg8Snorm
            | wgpu::TextureFormat::R16Snorm
            | wgpu::TextureFormat::Rg16Snorm
            | wgpu::TextureFormat::Rgba16Snorm
            | wgpu::TextureFormat::Rgba8Snorm => {
                for pixel in line.chunks_exact(texel as usize) {
                    let rgba = resources::norm_texel_to_f32(format, pixel, unorm16_reciprocal)?;
                    for v in rgba {
                        if float {
                            out.extend_from_slice(&v.to_le_bytes());
                        } else {
                            // Negative (signed) values read as 0.
                            out.push((v.clamp(0.0, 1.0) * 255.0).round() as u8);
                        }
                    }
                }
            }
            // One- and two-channel 8-bit texels read as they sample: Alpha8 as
            // (0, 0, 0, a), R8/RG8 as (r, 0, 0, 1) / (r, g, 0, 1).
            wgpu::TextureFormat::R8Unorm if alpha_only => {
                for &a in line {
                    for b in [0, 0, 0, a] {
                        if float {
                            out.extend_from_slice(&(b as f32 / 255.0).to_le_bytes());
                        } else {
                            out.push(b);
                        }
                    }
                }
            }
            wgpu::TextureFormat::R8Unorm | wgpu::TextureFormat::Rg8Unorm => {
                for pixel in line.chunks_exact(texel as usize) {
                    let g = pixel.get(1).copied().unwrap_or(0);
                    for b in [pixel[0], g, 0, 255] {
                        if float {
                            out.extend_from_slice(&(b as f32 / 255.0).to_le_bytes());
                        } else {
                            out.push(b);
                        }
                    }
                }
            }
            wgpu::TextureFormat::Rg11b10Ufloat => {
                for c in line.as_chunks::<4>().0 {
                    let [r, g, b] = resources::rg11b10_to_f32(u32::from_le_bytes(*c));
                    for v in [r, g, b, 1.0] {
                        if float {
                            out.extend_from_slice(&v.to_le_bytes());
                        } else {
                            out.push((v.clamp(0.0, 1.0) * 255.0).round() as u8);
                        }
                    }
                }
            }
            _ => {
                for &b in line {
                    if float {
                        out.extend_from_slice(&(b as f32 / 255.0).to_le_bytes());
                    } else {
                        out.push(b);
                    }
                }
            }
        }
    }
    Some(out)
}

pub(super) enum ReadbackDecode {
    Buffer { skip: usize, size: usize },
    Texture(TextureDecodeParams),
}

impl ReadbackDecode {
    fn decode(&self, data: &[u8]) -> Option<Vec<u8>> {
        match self {
            Self::Buffer { skip, size } => {
                let take = (*size).min(data.len().saturating_sub(*skip));
                Some(data[*skip..*skip + take].to_vec())
            }
            Self::Texture(params) => decode_texture_readback(data, params),
        }
    }
}

pub(super) enum PendingCopy {
    Buffer {
        source: wgpu::Buffer,
        start: u64,
    },
    Texture {
        source: wgpu::Texture,
        mip: u32,
        layer: u32,
        x0: u32,
        y0: u32,
        w: u32,
        h: u32,
        row: u32,
    },
}

/// An asynchronous readback copy queued in `deferred_passes` to be encoded in command order.
pub(super) struct PendingReadback {
    pub(super) id: u64,
    pub(super) copy: PendingCopy,
    pub(super) staging: wgpu::Buffer,
    pub(super) copy_len: u64,
    pub(super) decode: ReadbackDecode,
}

impl PendingReadback {
    pub(super) fn encode(&self, encoder: &mut wgpu::CommandEncoder) {
        match &self.copy {
            PendingCopy::Buffer { source, start } => {
                encoder.copy_buffer_to_buffer(source, *start, &self.staging, 0, self.copy_len);
            }
            PendingCopy::Texture {
                source,
                mip,
                layer,
                x0,
                y0,
                w,
                h,
                row,
            } => {
                encoder.copy_texture_to_buffer(
                    wgpu::TexelCopyTextureInfo {
                        texture: source,
                        mip_level: *mip,
                        origin: wgpu::Origin3d {
                            x: *x0,
                            y: *y0,
                            z: *layer,
                        },
                        aspect: wgpu::TextureAspect::All,
                    },
                    wgpu::TexelCopyBufferInfo {
                        buffer: &self.staging,
                        layout: wgpu::TexelCopyBufferLayout {
                            offset: 0,
                            bytes_per_row: Some(*row),
                            rows_per_image: Some(*h),
                        },
                    },
                    wgpu::Extent3d {
                        width: *w,
                        height: *h,
                        depth_or_array_layers: 1,
                    },
                );
            }
        }
    }
}

struct PooledStaging {
    buffer: wgpu::Buffer,
    last_used: u64,
}

enum AsyncReadbackState {
    /// Queued in the render queue or `deferred_passes`, not yet submitted to the GPU queue.
    Queued,
    /// Submitted to the GPU queue with `map_async` active.
    Mapped {
        staging: wgpu::Buffer,
        copy_len: u64,
        decode: ReadbackDecode,
        mapped: Arc<AtomicU8>,
        submission_index: wgpu::SubmissionIndex,
    },
    /// Completed without GPU mapping (empty slice, unstarted screen, or immediate validation error).
    Ready(Option<Vec<u8>>),
}

/// Shared coordinator between `GpuBackend` (game thread) and `UnityRenderer` (render thread) for
/// non-blocking GPU readbacks and pooled `MAP_READ | COPY_DST` staging buffers.
pub(crate) struct AsyncReadbackHub {
    device: wgpu::Device,
    next_id: AtomicU64,
    queued_count: AtomicUsize,
    mapped_count: AtomicUsize,
    current_frame: AtomicU64,
    entries: std::sync::Mutex<HashMap<u64, AsyncReadbackState>>,
    pool: std::sync::Mutex<Vec<PooledStaging>>,
}

impl AsyncReadbackHub {
    pub(super) fn new(device: wgpu::Device) -> Arc<Self> {
        Arc::new(Self {
            device,
            next_id: AtomicU64::new(1),
            queued_count: AtomicUsize::new(0),
            mapped_count: AtomicUsize::new(0),
            current_frame: AtomicU64::new(0),
            entries: std::sync::Mutex::new(HashMap::default()),
            pool: std::sync::Mutex::new(Vec::new()),
        })
    }

    pub(crate) fn allocate_queued(&self) -> u64 {
        let id = self.next_id.fetch_add(1, Ordering::Relaxed);
        let mut entries = self.entries.lock().unwrap_or_else(|e| e.into_inner());
        entries.insert(id, AsyncReadbackState::Queued);
        self.queued_count.fetch_add(1, Ordering::AcqRel);
        id
    }

    pub(crate) fn has_queued(&self) -> bool {
        self.queued_count.load(Ordering::Acquire) > 0
    }

    pub(super) fn acquire_staging(&self, min_size: u64, frame: u64) -> Option<wgpu::Buffer> {
        let limit = self.device.limits().max_buffer_size;
        if min_size > limit {
            tracing::warn!(
                "GPU readback needs {min_size} bytes, beyond the device's {limit}-byte staging limit"
            );
            return None;
        }
        let target = min_size
            .max(MIN_ASYNC_STAGING_BYTES)
            .checked_next_power_of_two()
            .unwrap_or(limit)
            .min(limit);
        let max_reuse = target.saturating_mul(4);
        {
            let mut pool = self.pool.lock().unwrap_or_else(|e| e.into_inner());
            let mut best: Option<(usize, u64)> = None;
            for (index, item) in pool.iter().enumerate() {
                let sz = item.buffer.size();
                if sz >= min_size && sz <= max_reuse && best.is_none_or(|(_, best_sz)| sz < best_sz)
                {
                    best = Some((index, sz));
                }
            }
            if let Some((index, _)) = best {
                return Some(pool.swap_remove(index).buffer);
            }
        }
        self.current_frame.store(frame, Ordering::Relaxed);
        Some(self.device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("unbound async readback staging"),
            size: target,
            usage: wgpu::BufferUsages::MAP_READ | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        }))
    }

    fn recycle_staging(&self, buffer: wgpu::Buffer) {
        let frame = self.current_frame.load(Ordering::Relaxed);
        let mut pool = self.pool.lock().unwrap_or_else(|e| e.into_inner());
        if pool.len() < MAX_POOLED_ASYNC_STAGING {
            pool.push(PooledStaging {
                buffer,
                last_used: frame,
            });
        }
    }

    pub(super) fn prune_idle(&self, frame: u64) {
        self.current_frame.store(frame, Ordering::Relaxed);
        let mut pool = self.pool.lock().unwrap_or_else(|e| e.into_inner());
        pool.retain(|item| frame.saturating_sub(item.last_used) < STAGING_IDLE_FRAMES);
    }

    pub(super) fn finish_immediate(&self, id: u64, data: Option<Vec<u8>>) {
        let mut entries = self.entries.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(slot) = entries.get_mut(&id)
            && matches!(slot, AsyncReadbackState::Queued)
        {
            *slot = AsyncReadbackState::Ready(data);
            self.queued_count.fetch_sub(1, Ordering::AcqRel);
        }
    }

    pub(super) fn mark_mapped(
        &self,
        id: u64,
        staging: wgpu::Buffer,
        copy_len: u64,
        decode: ReadbackDecode,
        mapped: Arc<AtomicU8>,
        submission_index: wgpu::SubmissionIndex,
    ) {
        let mut dropped_staging = None;
        {
            let mut entries = self.entries.lock().unwrap_or_else(|e| e.into_inner());
            if let Some(slot) = entries.get_mut(&id)
                && matches!(slot, AsyncReadbackState::Queued)
            {
                *slot = AsyncReadbackState::Mapped {
                    staging,
                    copy_len,
                    decode,
                    mapped,
                    submission_index,
                };
                self.queued_count.fetch_sub(1, Ordering::AcqRel);
                self.mapped_count.fetch_add(1, Ordering::AcqRel);
            } else {
                dropped_staging = Some(staging);
            }
        }
        drop(dropped_staging);
    }

    /// Submits `map_async` on each staging buffer from a just-submitted `CommandEncoder` and
    /// transitions those requests into the `Mapped` state.
    pub(super) fn arm_submitted(
        &self,
        submitted: Vec<PendingReadback>,
        submission_index: &wgpu::SubmissionIndex,
    ) {
        for req in submitted {
            let mapped = Arc::new(AtomicU8::new(MAP_PENDING));
            let flag = Arc::clone(&mapped);
            req.staging
                .slice(..req.copy_len)
                .map_async(wgpu::MapMode::Read, move |res| {
                    flag.store(
                        if res.is_ok() { MAP_OK } else { MAP_ERR },
                        Ordering::Release,
                    );
                });
            self.mark_mapped(
                req.id,
                req.staging,
                req.copy_len,
                req.decode,
                mapped,
                submission_index.clone(),
            );
        }
    }

    /// Drives completed GPU `map_async` callbacks without blocking the caller.
    pub(crate) fn poll_nonblocking(&self) {
        if self.mapped_count.load(Ordering::Acquire) == 0 {
            return;
        }
        let _ = self.device.poll(wgpu::PollType::Poll);
    }

    /// Waits for all currently mapped GPU staging readbacks to finish their `map_async`
    /// callbacks (used in headless mode where there is no swapchain pacing between frames).
    pub(crate) fn poll_wait_mapped(&self) {
        if self.mapped_count.load(Ordering::Acquire) == 0 {
            return;
        }
        let _ = self.device.poll(wgpu::PollType::wait_indefinitely());
    }

    fn finish_mapped(
        &self,
        staging: wgpu::Buffer,
        copy_len: u64,
        decode: ReadbackDecode,
        status: u8,
    ) -> Option<Vec<u8>> {
        if status != MAP_OK {
            return None;
        }
        let slice = staging.slice(..copy_len);
        let output = match slice.get_mapped_range() {
            Ok(data) => {
                let out = decode.decode(&data);
                drop(data);
                staging.unmap();
                self.recycle_staging(staging);
                out
            }
            Err(error) => {
                tracing::warn!("async GPU readback mapping failed: {error}");
                staging.unmap();
                None
            }
        };
        output
    }

    /// Non-blocking take of an asynchronous readback result.
    pub(crate) fn try_take(&self, id: u64) -> AsyncReadbackPoll {
        let taken = {
            let mut entries = self.entries.lock().unwrap_or_else(|e| e.into_inner());
            match entries.get(&id) {
                None => return AsyncReadbackPoll::Error,
                Some(AsyncReadbackState::Queued) => return AsyncReadbackPoll::Pending,
                Some(AsyncReadbackState::Mapped { mapped, .. })
                    if mapped.load(Ordering::Acquire) == MAP_PENDING =>
                {
                    return AsyncReadbackPoll::Pending;
                }
                _ => {
                    let state = entries.remove(&id);
                    if matches!(state, Some(AsyncReadbackState::Mapped { .. })) {
                        self.mapped_count.fetch_sub(1, Ordering::AcqRel);
                    }
                    state
                }
            }
        };
        match taken {
            Some(AsyncReadbackState::Ready(Some(bytes))) => AsyncReadbackPoll::Ready(bytes),
            Some(AsyncReadbackState::Ready(None)) | None => AsyncReadbackPoll::Error,
            Some(AsyncReadbackState::Mapped {
                staging,
                copy_len,
                decode,
                mapped,
                ..
            }) => {
                match self.finish_mapped(staging, copy_len, decode, mapped.load(Ordering::Acquire))
                {
                    Some(bytes) => AsyncReadbackPoll::Ready(bytes),
                    None => AsyncReadbackPoll::Error,
                }
            }
            Some(AsyncReadbackState::Queued) => AsyncReadbackPoll::Pending,
        }
    }

    /// Blocks until `id` completes, flushing any still-queued renderer work via `flush_renderer`.
    pub(crate) fn wait(&self, id: u64, flush_renderer: impl FnOnce()) -> Option<Vec<u8>> {
        let needs_flush = {
            let mut entries = self.entries.lock().unwrap_or_else(|e| e.into_inner());
            match entries.get(&id) {
                None => return None,
                Some(AsyncReadbackState::Ready(_)) => {
                    return match entries.remove(&id) {
                        Some(AsyncReadbackState::Ready(data)) => data,
                        _ => None,
                    };
                }
                Some(AsyncReadbackState::Queued) => true,
                Some(AsyncReadbackState::Mapped { .. }) => false,
            }
        };
        if needs_flush {
            flush_renderer();
        }
        let submission_index = {
            let mut entries = self.entries.lock().unwrap_or_else(|e| e.into_inner());
            match entries.get(&id) {
                None => return None,
                Some(AsyncReadbackState::Ready(_)) => {
                    return match entries.remove(&id) {
                        Some(AsyncReadbackState::Ready(data)) => data,
                        _ => None,
                    };
                }
                Some(AsyncReadbackState::Queued) => {
                    // Renderer shut down before processing the queued request.
                    entries.remove(&id);
                    self.queued_count.fetch_sub(1, Ordering::AcqRel);
                    return None;
                }
                Some(AsyncReadbackState::Mapped {
                    mapped,
                    submission_index,
                    ..
                }) => {
                    if mapped.load(Ordering::Acquire) != MAP_PENDING {
                        let Some(AsyncReadbackState::Mapped {
                            staging,
                            copy_len,
                            decode,
                            mapped,
                            ..
                        }) = entries.remove(&id)
                        else {
                            return None;
                        };
                        self.mapped_count.fetch_sub(1, Ordering::AcqRel);
                        drop(entries);
                        return self.finish_mapped(
                            staging,
                            copy_len,
                            decode,
                            mapped.load(Ordering::Acquire),
                        );
                    }
                    submission_index.clone()
                }
            }
        };
        let poll_res = self.device.poll(wgpu::PollType::Wait {
            submission_index: Some(submission_index),
            timeout: None,
        });
        let taken = {
            let mut entries = self.entries.lock().unwrap_or_else(|e| e.into_inner());
            let state = entries.remove(&id);
            if matches!(state, Some(AsyncReadbackState::Mapped { .. })) {
                self.mapped_count.fetch_sub(1, Ordering::AcqRel);
            }
            state
        };
        match taken {
            Some(AsyncReadbackState::Ready(data)) => data,
            Some(AsyncReadbackState::Mapped {
                staging,
                copy_len,
                decode,
                mapped,
                ..
            }) => {
                if let Err(error) = poll_res {
                    tracing::warn!("async GPU readback wait failed: {error}");
                    return None;
                }
                if mapped.load(Ordering::Acquire) == MAP_PENDING {
                    let _ = self.device.poll(wgpu::PollType::wait_indefinitely());
                }
                self.finish_mapped(staging, copy_len, decode, mapped.load(Ordering::Acquire))
            }
            _ => None,
        }
    }

    pub(crate) fn cancel(&self, id: u64) {
        let removed = {
            let mut entries = self.entries.lock().unwrap_or_else(|e| e.into_inner());
            let state = entries.remove(&id);
            match state {
                Some(AsyncReadbackState::Queued) => {
                    self.queued_count.fetch_sub(1, Ordering::AcqRel);
                }
                Some(AsyncReadbackState::Mapped { .. }) => {
                    self.mapped_count.fetch_sub(1, Ordering::AcqRel);
                }
                _ => {}
            }
            state
        };
        if let Some(AsyncReadbackState::Mapped {
            staging, mapped, ..
        }) = removed
            && mapped.load(Ordering::Acquire) == MAP_OK
        {
            staging.unmap();
            self.recycle_staging(staging);
        }
    }

    pub(super) fn clear(&self) {
        let drained = {
            let mut entries = self.entries.lock().unwrap_or_else(|e| e.into_inner());
            self.queued_count.store(0, Ordering::Release);
            self.mapped_count.store(0, Ordering::Release);
            std::mem::take(&mut *entries)
        };
        let pooled = {
            let mut pool = self.pool.lock().unwrap_or_else(|e| e.into_inner());
            std::mem::take(&mut *pool)
        };
        drop(drained);
        drop(pooled);
    }

    #[cfg(test)]
    pub(crate) fn pooled_count(&self) -> usize {
        self.pool.lock().unwrap_or_else(|e| e.into_inner()).len()
    }

    #[cfg(test)]
    pub(crate) fn in_flight_count(&self) -> usize {
        self.entries.lock().unwrap_or_else(|e| e.into_inner()).len()
    }
}

impl UnityRenderer {
    pub(super) fn read_gpu_data(
        &mut self,
        size: u64,
        label: &'static str,
        encode: impl FnOnce(&mut wgpu::CommandEncoder, &wgpu::Buffer),
        decode: impl FnOnce(&[u8]) -> Option<Vec<u8>>,
    ) -> Option<Vec<u8>> {
        let limit = self.gpu.device.limits().max_buffer_size;
        if size > limit {
            tracing::warn!(
                "GPU readback needs {size} bytes, beyond the device's {limit}-byte staging limit"
            );
            return None;
        }
        if self
            .resources
            .readback
            .buffer
            .as_ref()
            .is_none_or(|buffer| buffer.size() < size)
        {
            self.resources.readback.buffer =
                Some(self.gpu.device.create_buffer(&wgpu::BufferDescriptor {
                    label: Some("unbound readback staging"),
                    size: size.checked_next_power_of_two().unwrap_or(limit).min(limit),
                    usage: wgpu::BufferUsages::MAP_READ | wgpu::BufferUsages::COPY_DST,
                    mapped_at_creation: false,
                }));
        }
        self.resources.readback.last_used = self.frame.frame_number;
        let buffer = self.resources.readback.buffer.as_ref()?.clone();
        let mut encoder = self
            .gpu
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor { label: Some(label) });
        encode(&mut encoder, &buffer);
        let index = self.submit_timed([encoder.finish()]);
        let slice = buffer.slice(..size);
        slice.map_async(wgpu::MapMode::Read, |_| {});
        if let Err(error) = self.gpu.device.poll(wgpu::PollType::Wait {
            submission_index: Some(index),
            timeout: None,
        }) {
            buffer.unmap();
            tracing::warn!("GPU readback failed: {error}");
            return None;
        }
        let data = match slice.get_mapped_range() {
            Ok(data) => data,
            Err(error) => {
                buffer.unmap();
                tracing::warn!("GPU readback mapping failed: {error}");
                return None;
            }
        };
        let output = decode(&data);
        drop(data);
        buffer.unmap();
        output
    }

    pub(crate) fn enqueue_async_readback(&mut self, request: AsyncReadbackRequest) {
        self.drain_pending_gles_uploads();
        match request {
            AsyncReadbackRequest::Buffer {
                id,
                handle,
                offset,
                size,
            } => self.enqueue_buffer_readback(id, handle, offset, size),
            AsyncReadbackRequest::Texture {
                id,
                texture,
                mip,
                layer,
                rect,
                options,
            } => self.enqueue_texture_readback(id, texture, mip, layer, rect, options),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn params(format: wgpu::TextureFormat, top_down: bool, float: bool) -> TextureDecodeParams {
        TextureDecodeParams {
            w: 3,
            h: 2,
            row: 256,
            texel: 4,
            format,
            native_packed: wgpu::MetalPackedFormat::None,
            alpha_only: false,
            top_down,
            float,
            unorm16_reciprocal: false,
        }
    }

    fn padded_rows(row0: &[u8], row1: &[u8]) -> Vec<u8> {
        let mut buf = vec![0xAAu8; 512];
        buf[..row0.len()].copy_from_slice(row0);
        buf[256..256 + row1.len()].copy_from_slice(row1);
        buf
    }

    #[test]
    fn decode_rgba8_and_bgra8_bulk_matches_rows_and_flip() {
        let r0 = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120];
        let r1 = [130, 140, 150, 160, 170, 180, 190, 200, 210, 220, 230, 240];
        let src = padded_rows(&r0, &r1);

        for fmt in [
            wgpu::TextureFormat::Rgba8Unorm,
            wgpu::TextureFormat::Rgba8UnormSrgb,
        ] {
            let direct = decode_texture_readback(&src, &params(fmt, false, false)).unwrap();
            let mut expected_direct = Vec::new();
            expected_direct.extend_from_slice(&r0);
            expected_direct.extend_from_slice(&r1);
            assert_eq!(direct, expected_direct);

            let flipped = decode_texture_readback(&src, &params(fmt, true, false)).unwrap();
            let mut expected_flipped = Vec::new();
            expected_flipped.extend_from_slice(&r1);
            expected_flipped.extend_from_slice(&r0);
            assert_eq!(flipped, expected_flipped);
        }

        for fmt in [
            wgpu::TextureFormat::Bgra8Unorm,
            wgpu::TextureFormat::Bgra8UnormSrgb,
        ] {
            let direct = decode_texture_readback(&src, &params(fmt, false, false)).unwrap();
            let expected_direct = vec![
                30, 20, 10, 40, 70, 60, 50, 80, 110, 100, 90, 120, 150, 140, 130, 160, 190, 180,
                170, 200, 230, 220, 210, 240,
            ];
            assert_eq!(direct, expected_direct);

            let flipped = decode_texture_readback(&src, &params(fmt, true, false)).unwrap();
            let expected_flipped = vec![
                150, 140, 130, 160, 190, 180, 170, 200, 230, 220, 210, 240, 30, 20, 10, 40, 70, 60,
                50, 80, 110, 100, 90, 120,
            ];
            assert_eq!(flipped, expected_flipped);
        }

        // Control: float output still decodes normalized f32 channels for both RGBA8 and BGRA8.
        let rgba_f32 =
            decode_texture_readback(&src, &params(wgpu::TextureFormat::Rgba8Unorm, false, true))
                .unwrap();
        assert_eq!(rgba_f32.len(), 3 * 2 * 16);
        let first_rgba_px: Vec<f32> = rgba_f32[..16]
            .chunks_exact(4)
            .map(|c| f32::from_le_bytes(c.try_into().unwrap()))
            .collect();
        assert_eq!(
            first_rgba_px,
            vec![10.0 / 255.0, 20.0 / 255.0, 30.0 / 255.0, 40.0 / 255.0]
        );

        let bgra_f32 =
            decode_texture_readback(&src, &params(wgpu::TextureFormat::Bgra8Unorm, false, true))
                .unwrap();
        assert_eq!(bgra_f32.len(), 3 * 2 * 16);
        let first_px: Vec<f32> = bgra_f32[..16]
            .chunks_exact(4)
            .map(|c| f32::from_le_bytes(c.try_into().unwrap()))
            .collect();
        assert_eq!(
            first_px,
            vec![30.0 / 255.0, 20.0 / 255.0, 10.0 / 255.0, 40.0 / 255.0]
        );

        // Edge case: truncated source buffer returns None for both bulk byte paths.
        assert!(
            decode_texture_readback(
                &src[..100],
                &params(wgpu::TextureFormat::Rgba8Unorm, false, false),
            )
            .is_none()
        );
        assert!(
            decode_texture_readback(
                &src[..100],
                &params(wgpu::TextureFormat::Bgra8Unorm, false, false),
            )
            .is_none()
        );
    }
}
