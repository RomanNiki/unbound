//! Non-blocking Vulkan `TIMESTAMP_QUERY` GPU frame timing for `UnityEngine.FrameTimingManager`
//! and the `"GPU Frame Time"` profiler counter.
//!
//! Each rendered frame on Vulkan is bracketed once (start of the frame's first GPU work to end of
//! the frame's last GPU work) using a pre-allocated ring of timestamp query pairs and small
//! `MAP_READ` staging buffers. Readbacks are strictly non-blocking (`map_async` +
//! `device.poll(wgpu::PollType::Poll)`), with zero per-frame buffer allocations and zero blocking
//! waits on the render loop. Completed durations are converted via `queue.get_timestamp_period()`
//! and published into a fixed lock-free atomic ring indexed by 1-based `Command::EndFrame` frame
//! sequence number.
//!
//! When `TIMESTAMP_QUERY_INSIDE_ENCODERS` is available, timestamps are written directly on the
//! `CommandEncoder`; if only `TIMESTAMP_QUERY` is available, timing falls back to pass-level
//! `RenderPassTimestampWrites` / `ComputePassTimestampWrites`; if `TIMESTAMP_QUERY` is absent or
//! the timestamp period is invalid, timing is disabled and `gpuFrameTime` reports `0.0`.
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU64, Ordering};

/// Fixed ring of recent completed frames (covers the 32-frame `FrameTimingManager` history plus
/// the 4-frame reporting delay with margin).
const FRAME_SLOTS: usize = 64;

/// Number of pre-allocated GPU timestamp query + readback slots that can be in flight concurrently.
/// Bounds GPU readback memory to 4 KiB resolve + 256 B staging while avoiding slot starvation even
/// under unpaced workloads.
const IN_FLIGHT_SLOTS: usize = 16;

/// Per-slot byte stride in the shared `QUERY_RESOLVE` buffer (`wgpu::QUERY_RESOLVE_BUFFER_ALIGNMENT`
/// is 256 bytes).
const QUERY_RESOLVE_STRIDE: u64 = wgpu::QUERY_RESOLVE_BUFFER_ALIGNMENT;

/// Byte length of two resolved 64-bit GPU timestamps (`[start_tick, end_tick]`).
const READBACK_BYTES: u64 = 16;

const MAP_IDLE: u8 = 0;
const MAP_PENDING: u8 = 1;
const MAP_READY: u8 = 2;
const MAP_FAILED: u8 = 3;

/// Lock-free completed GPU frame duration slot.
struct FrameSlot {
    /// 1-based `Command::EndFrame` sequence number currently occupying this slot (`0`: empty).
    frame_id: AtomicU64,
    /// Completed GPU duration in nanoseconds for `frame_id`.
    gpu_ns: AtomicU64,
    /// Set once `gpu_ns` has been published for `frame_id`.
    ready: AtomicBool,
}

impl FrameSlot {
    const fn new() -> Self {
        Self {
            frame_id: AtomicU64::new(0),
            gpu_ns: AtomicU64::new(0),
            ready: AtomicBool::new(false),
        }
    }
}

/// Lock-free atomic ring shared between the render thread and the game thread's
/// `FrameTimingManager` / `"GPU Frame Time"` queries.
pub struct VulkanGpuTimingRing {
    frames: [FrameSlot; FRAME_SLOTS],
}

impl VulkanGpuTimingRing {
    pub fn new() -> Self {
        Self {
            frames: [const { FrameSlot::new() }; FRAME_SLOTS],
        }
    }

    fn frame_slot(&self, frame_id: u64) -> &FrameSlot {
        &self.frames[(frame_id as usize) % FRAME_SLOTS]
    }

    /// Resets the ring slot for a new 1-based `frame_id` before GPU work starts.
    pub(crate) fn prepare_frame(&self, frame_id: u64) {
        let slot = self.frame_slot(frame_id);
        slot.ready.store(false, Ordering::Release);
        // Clear `frame_id` to 0 first so a concurrent reader or stale callback from 64 frames ago
        // observes a mismatch and cannot mix old and new fields.
        slot.frame_id.store(0, Ordering::Release);
        slot.gpu_ns.store(0, Ordering::Release);
        slot.frame_id.store(frame_id, Ordering::Release);
    }

    /// Publishes the completed GPU execution duration in nanoseconds for `frame_id`.
    pub(crate) fn complete_frame(&self, frame_id: u64, gpu_ns: u64) {
        if frame_id == 0 {
            return;
        }
        let slot = self.frame_slot(frame_id);
        if slot.frame_id.load(Ordering::Acquire) != frame_id {
            return;
        }
        slot.gpu_ns.store(gpu_ns, Ordering::Release);
        if slot.frame_id.load(Ordering::Acquire) == frame_id {
            slot.ready.store(true, Ordering::Release);
        }
    }

    /// Completed GPU execution duration in nanoseconds for `frame_id`, or `0` when the frame has
    /// not yet finished reading back, has been evicted, or `frame_id == 0`.
    pub fn gpu_frame_time_ns(&self, frame_id: u64) -> u64 {
        if frame_id == 0 {
            return 0;
        }
        let slot = self.frame_slot(frame_id);
        if slot.frame_id.load(Ordering::Acquire) != frame_id {
            return 0;
        }
        if !slot.ready.load(Ordering::Acquire) {
            return 0;
        }
        let ns = slot.gpu_ns.load(Ordering::Acquire);
        if slot.frame_id.load(Ordering::Acquire) != frame_id {
            return 0;
        }
        ns
    }
}

/// Converts a pair of raw Vulkan GPU timestamp ticks and `queue.get_timestamp_period()`
/// (nanoseconds per tick) into an integer nanosecond duration, clamping invalid or non-monotonic
/// samples to `0`.
pub(crate) fn ticks_to_ns(start_tick: u64, end_tick: u64, timestamp_period_ns: f32) -> u64 {
    if !timestamp_period_ns.is_finite() || timestamp_period_ns <= 0.0 || end_tick <= start_tick {
        return 0;
    }
    let delta = end_tick - start_tick;
    let ns = (delta as f64) * f64::from(timestamp_period_ns);
    if !ns.is_finite() || ns <= 0.0 {
        return 0;
    }
    ns.round().min(u64::MAX as f64) as u64
}

/// Timestamp capture strategy selected from the active Vulkan device's features.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum TimingMode {
    /// Writes start/end timestamps directly on `CommandEncoder` (`TIMESTAMP_QUERY_INSIDE_ENCODERS`).
    Encoder,
    /// Falls back to `RenderPassTimestampWrites` / `ComputePassTimestampWrites` when only base
    /// `TIMESTAMP_QUERY` is available.
    Pass,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SlotState {
    Idle,
    Recording,
    Submitted,
    Mapping,
}

struct QuerySlot {
    readback_buf: wgpu::Buffer,
    map_state: Arc<AtomicU8>,
    state: SlotState,
    frame_id: u64,
}

/// Non-blocking Vulkan GPU frame timer owned by `UnityRenderer`.
pub(super) struct VulkanFrameTiming {
    mode: TimingMode,
    timestamp_period: f32,
    query_set: wgpu::QuerySet,
    resolve_buf: wgpu::Buffer,
    slots: [QuerySlot; IN_FLIGHT_SLOTS],
    next_slot_cursor: usize,
    active_slot: Option<usize>,
    active_pass_written: bool,
    pending_arm_slot: Option<usize>,
    ring: Arc<VulkanGpuTimingRing>,
    next_frame_id: u64,
    frame_prepared: bool,
}

impl VulkanFrameTiming {
    /// Creates Vulkan timestamp query resources when running on Vulkan with `TIMESTAMP_QUERY`
    /// enabled and a valid positive timestamp period; otherwise returns `None`.
    pub(super) fn new(
        device: &wgpu::Device,
        queue: &wgpu::Queue,
        adapter_info: &wgpu::AdapterInfo,
    ) -> Option<Self> {
        if adapter_info.backend != wgpu::Backend::Vulkan {
            return None;
        }
        let features = device.features();
        if !features.contains(wgpu::Features::TIMESTAMP_QUERY) {
            tracing::debug!("Vulkan GPU frame timing unavailable: device lacks TIMESTAMP_QUERY");
            return None;
        }
        let mode = if features.contains(wgpu::Features::TIMESTAMP_QUERY_INSIDE_ENCODERS) {
            TimingMode::Encoder
        } else {
            TimingMode::Pass
        };
        Self::new_with_mode(device, queue, mode)
    }

    pub(crate) fn new_with_mode(
        device: &wgpu::Device,
        queue: &wgpu::Queue,
        mode: TimingMode,
    ) -> Option<Self> {
        let features = device.features();
        if !features.contains(wgpu::Features::TIMESTAMP_QUERY) {
            return None;
        }
        if mode == TimingMode::Encoder
            && !features.contains(wgpu::Features::TIMESTAMP_QUERY_INSIDE_ENCODERS)
        {
            return None;
        }
        let timestamp_period = queue.get_timestamp_period();
        if !timestamp_period.is_finite() || timestamp_period <= 0.0 {
            tracing::debug!(
                "Vulkan GPU frame timing unavailable: invalid timestamp period ({timestamp_period})"
            );
            return None;
        }
        let query_set = device.create_query_set(&wgpu::QuerySetDescriptor {
            label: Some("unbound vulkan frame timestamps"),
            ty: wgpu::QueryType::Timestamp,
            count: (IN_FLIGHT_SLOTS * 2) as u32,
        });
        let resolve_buf = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("unbound vulkan timestamp resolve"),
            size: (IN_FLIGHT_SLOTS as u64) * QUERY_RESOLVE_STRIDE,
            usage: wgpu::BufferUsages::QUERY_RESOLVE | wgpu::BufferUsages::COPY_SRC,
            mapped_at_creation: false,
        });
        let slots = std::array::from_fn(|_| QuerySlot {
            readback_buf: device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("unbound vulkan timestamp readback"),
                size: READBACK_BYTES,
                usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
                mapped_at_creation: false,
            }),
            map_state: Arc::new(AtomicU8::new(MAP_IDLE)),
            state: SlotState::Idle,
            frame_id: 0,
        });
        tracing::debug!(
            "Vulkan GPU frame timing enabled (mode={mode:?}, period={timestamp_period} ns/tick, slots={IN_FLIGHT_SLOTS})"
        );
        Some(Self {
            mode,
            timestamp_period,
            query_set,
            resolve_buf,
            slots,
            next_slot_cursor: 0,
            active_slot: None,
            active_pass_written: false,
            pending_arm_slot: None,
            ring: Arc::new(VulkanGpuTimingRing::new()),
            next_frame_id: 1,
            frame_prepared: false,
        })
    }

    pub(super) fn ring(&self) -> Arc<VulkanGpuTimingRing> {
        Arc::clone(&self.ring)
    }

    #[cfg(test)]
    pub(crate) fn mode(&self) -> TimingMode {
        self.mode
    }

    fn ensure_prepared(&mut self) {
        if !self.frame_prepared {
            self.ring.prepare_frame(self.next_frame_id);
            self.frame_prepared = true;
        }
    }

    fn acquire_idle_slot(&mut self) -> Option<usize> {
        for offset in 0..IN_FLIGHT_SLOTS {
            let idx = (self.next_slot_cursor + offset) % IN_FLIGHT_SLOTS;
            if self.slots[idx].state == SlotState::Idle {
                self.next_slot_cursor = (idx + 1) % IN_FLIGHT_SLOTS;
                return Some(idx);
            }
        }
        None
    }

    /// Harvests any completed async timestamp readbacks without blocking and publishes their
    /// nanosecond durations into the lock-free [`VulkanGpuTimingRing`].
    pub(super) fn poll_completed(&mut self) {
        for slot in &mut self.slots {
            if slot.state != SlotState::Mapping {
                continue;
            }
            match slot.map_state.load(Ordering::Acquire) {
                MAP_READY => {
                    let ns = {
                        let slice = slot.readback_buf.slice(..);
                        match slice.get_mapped_range() {
                            Ok(bytes) if bytes.len() >= READBACK_BYTES as usize => {
                                let start = u64::from_le_bytes(bytes[0..8].try_into().unwrap());
                                let end = u64::from_le_bytes(bytes[8..16].try_into().unwrap());
                                ticks_to_ns(start, end, self.timestamp_period)
                            }
                            _ => 0,
                        }
                    };
                    slot.readback_buf.unmap();
                    self.ring.complete_frame(slot.frame_id, ns);
                    slot.map_state.store(MAP_IDLE, Ordering::Relaxed);
                    slot.state = SlotState::Idle;
                    slot.frame_id = 0;
                }
                MAP_FAILED => {
                    self.ring.complete_frame(slot.frame_id, 0);
                    slot.map_state.store(MAP_IDLE, Ordering::Relaxed);
                    slot.state = SlotState::Idle;
                    slot.frame_id = 0;
                }
                _ => {}
            }
        }
    }

    /// Opens the frame's single Vulkan timestamp bracket at the start of the frame's first
    /// `CommandEncoder`. Subsequent encoders within the same frame reuse the active slot.
    pub(super) fn begin_encoder(&mut self, encoder: &mut wgpu::CommandEncoder) {
        self.poll_completed();
        self.ensure_prepared();
        if self.active_slot.is_some() {
            return;
        }
        let Some(idx) = self.acquire_idle_slot() else {
            return;
        };
        let slot = &mut self.slots[idx];
        slot.state = SlotState::Recording;
        slot.frame_id = self.next_frame_id;
        self.active_slot = Some(idx);
        self.active_pass_written = false;
        if self.mode == TimingMode::Encoder {
            encoder.write_timestamp(&self.query_set, (idx as u32) * 2);
        }
    }

    /// Pass-level timestamp writes for `TimingMode::Pass` (`None` in `TimingMode::Encoder`).
    pub(super) fn render_pass_timestamp_writes(
        &mut self,
    ) -> Option<wgpu::RenderPassTimestampWrites<'_>> {
        if self.mode != TimingMode::Pass {
            return None;
        }
        let idx = self.active_slot?;
        let first = !self.active_pass_written;
        self.active_pass_written = true;
        let base = (idx as u32) * 2;
        Some(wgpu::RenderPassTimestampWrites {
            query_set: &self.query_set,
            beginning_of_pass_write_index: first.then_some(base),
            end_of_pass_write_index: Some(base + 1),
        })
    }

    /// Compute pass-level timestamp writes for `TimingMode::Pass` (`None` in `TimingMode::Encoder`).
    pub(super) fn compute_pass_timestamp_writes(
        &mut self,
    ) -> Option<wgpu::ComputePassTimestampWrites<'_>> {
        if self.mode != TimingMode::Pass {
            return None;
        }
        let idx = self.active_slot?;
        let first = !self.active_pass_written;
        self.active_pass_written = true;
        let base = (idx as u32) * 2;
        Some(wgpu::ComputePassTimestampWrites {
            query_set: &self.query_set,
            beginning_of_pass_write_index: first.then_some(base),
            end_of_pass_write_index: Some(base + 1),
        })
    }

    /// Closes the frame's timestamp bracket at the end of the closing `CommandEncoder`,
    /// encoding the end timestamp (in `Encoder` mode), `resolve_query_set`, and copy into the
    /// slot's `MAP_READ` staging buffer. Must be followed by [`Self::arm_submitted`] right after
    /// `queue.submit`.
    pub(super) fn finish_encoder(&mut self, encoder: &mut wgpu::CommandEncoder) {
        self.ensure_prepared();
        if let Some(idx) = self.active_slot.take() {
            let pass_written = std::mem::take(&mut self.active_pass_written);
            let should_resolve = match self.mode {
                TimingMode::Encoder => {
                    encoder.write_timestamp(&self.query_set, (idx as u32) * 2 + 1);
                    true
                }
                TimingMode::Pass => pass_written,
            };
            if should_resolve {
                let base = (idx as u32) * 2;
                let resolve_offset = (idx as u64) * QUERY_RESOLVE_STRIDE;
                encoder.resolve_query_set(
                    &self.query_set,
                    base..(base + 2),
                    &self.resolve_buf,
                    resolve_offset,
                );
                encoder.copy_buffer_to_buffer(
                    &self.resolve_buf,
                    resolve_offset,
                    &self.slots[idx].readback_buf,
                    0,
                    READBACK_BYTES,
                );
                self.slots[idx].state = SlotState::Submitted;
                self.pending_arm_slot = Some(idx);
            } else {
                self.ring.complete_frame(self.slots[idx].frame_id, 0);
                self.slots[idx].state = SlotState::Idle;
                self.slots[idx].frame_id = 0;
            }
        } else {
            self.ring.complete_frame(self.next_frame_id, 0);
        }
        self.next_frame_id = self.next_frame_id.wrapping_add(1).max(1);
        self.frame_prepared = false;
    }

    /// Initiates non-blocking `map_async` on the slot resolved by [`Self::finish_encoder`]
    /// immediately after `queue.submit` returns.
    pub(super) fn arm_submitted(&mut self) {
        let Some(idx) = self.pending_arm_slot.take() else {
            return;
        };
        let slot = &mut self.slots[idx];
        slot.state = SlotState::Mapping;
        slot.map_state.store(MAP_PENDING, Ordering::Release);
        let map_state = Arc::clone(&slot.map_state);
        slot.readback_buf
            .slice(..)
            .map_async(wgpu::MapMode::Read, move |res| {
                map_state.store(
                    if res.is_ok() { MAP_READY } else { MAP_FAILED },
                    Ordering::Release,
                );
            });
    }

    /// Fallback frame closer for any `Command::EndFrame` whose work was already flushed mid-frame
    /// (or which submitted no passes in the final batch).
    pub(super) fn end_frame(&mut self, device: &wgpu::Device, queue: &wgpu::Queue) {
        self.poll_completed();
        if self.active_slot.is_some() {
            let mut encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
                label: Some("unbound vulkan frame timestamp end"),
            });
            self.finish_encoder(&mut encoder);
            if self.pending_arm_slot.is_some() {
                queue.submit([encoder.finish()]);
                self.arm_submitted();
            }
        } else {
            self.ensure_prepared();
            self.ring.complete_frame(self.next_frame_id, 0);
            self.next_frame_id = self.next_frame_id.wrapping_add(1).max(1);
            self.frame_prepared = false;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::device::block_on;
    use crate::gpu_test_lock;

    fn new_vulkan_device(
        required_features: wgpu::Features,
    ) -> Option<(wgpu::Device, wgpu::Queue, wgpu::AdapterInfo)> {
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::VULKAN,
            flags: wgpu::InstanceFlags::default(),
            memory_budget_thresholds: wgpu::MemoryBudgetThresholds::default(),
            display: None,
            backend_options: wgpu::BackendOptions::default(),
        });
        let adapter = block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            compatible_surface: None,
            force_fallback_adapter: false,
            apply_limit_buckets: false,
        }))
        .ok()?;
        let info = adapter.get_info();
        if !adapter.features().contains(required_features) {
            return None;
        }
        let (device, queue) = block_on(adapter.request_device(&wgpu::DeviceDescriptor {
            label: Some("vk-timing-test"),
            required_features,
            required_limits: adapter.limits(),
            experimental_features: wgpu::ExperimentalFeatures::disabled(),
            memory_hints: wgpu::MemoryHints::MemoryUsage,
            trace: wgpu::Trace::Off,
        }))
        .ok()?;
        Some((device, queue, info))
    }

    #[test]
    fn ticks_to_ns_converts_period_and_clamps_invalid_samples() {
        assert_eq!(ticks_to_ns(1_000, 2_500, 1.0), 1_500);
        assert_eq!(ticks_to_ns(100, 200, 41.666_668), 4_167);
        assert_eq!(ticks_to_ns(500, 500, 1.0), 0);
        assert_eq!(ticks_to_ns(500, 400, 1.0), 0);
        assert_eq!(ticks_to_ns(100, 200, 0.0), 0);
        assert_eq!(ticks_to_ns(100, 200, -1.0), 0);
        assert_eq!(ticks_to_ns(100, 200, f32::NAN), 0);
        assert_eq!(ticks_to_ns(100, 200, f32::INFINITY), 0);
    }

    #[test]
    fn ring_tracks_frame_ids_and_ignores_stale_wraparound_writes() {
        let ring = VulkanGpuTimingRing::new();
        assert_eq!(ring.gpu_frame_time_ns(0), 0);
        assert_eq!(ring.gpu_frame_time_ns(1), 0);

        ring.prepare_frame(1);
        assert_eq!(ring.gpu_frame_time_ns(1), 0);
        ring.complete_frame(1, 2_500_000);
        assert_eq!(ring.gpu_frame_time_ns(1), 2_500_000);

        // Wrap 64 frames later: slot 1 is reused by frame 65; stale completion for frame 1 must
        // not overwrite frame 65.
        let reused_id = 1 + FRAME_SLOTS as u64;
        ring.prepare_frame(reused_id);
        assert_eq!(ring.gpu_frame_time_ns(1), 0);
        assert_eq!(ring.gpu_frame_time_ns(reused_id), 0);

        ring.complete_frame(1, 9_999_999);
        assert_eq!(ring.gpu_frame_time_ns(reused_id), 0);

        ring.complete_frame(reused_id, 4_250_000);
        assert_eq!(ring.gpu_frame_time_ns(reused_id), 4_250_000);
    }

    #[test]
    fn unsupported_device_features_fall_back_gracefully_to_none() {
        let _guard = gpu_test_lock();
        let Some((device, queue, info)) = new_vulkan_device(wgpu::Features::empty()) else {
            return;
        };
        assert!(
            VulkanFrameTiming::new(&device, &queue, &info).is_none(),
            "device without TIMESTAMP_QUERY must disable timing gracefully"
        );
    }

    fn run_gpu_clear_frame(
        device: &wgpu::Device,
        queue: &wgpu::Queue,
        timing: &mut VulkanFrameTiming,
        target: &wgpu::TextureView,
        passes: usize,
    ) {
        let mut encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
            label: Some("vk-timing-test-frame"),
        });
        timing.begin_encoder(&mut encoder);
        for _ in 0..passes {
            let tw = timing.render_pass_timestamp_writes();
            let _rp = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("vk-timing-clear"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: target,
                    depth_slice: None,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color {
                            r: 0.25,
                            g: 0.5,
                            b: 0.75,
                            a: 1.0,
                        }),
                        store: wgpu::StoreOp::Store,
                    },
                })],
                depth_stencil_attachment: None,
                timestamp_writes: tw,
                occlusion_query_set: None,
                multiview_mask: None,
            });
        }
        timing.finish_encoder(&mut encoder);
        queue.submit([encoder.finish()]);
        timing.arm_submitted();
    }

    fn wait_for_non_blocking_readbacks(
        device: &wgpu::Device,
        timing: &mut VulkanFrameTiming,
        ring: &VulkanGpuTimingRing,
        frame_ids: &[u64],
    ) {
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(3);
        while frame_ids.iter().any(|&id| ring.gpu_frame_time_ns(id) == 0)
            && std::time::Instant::now() < deadline
        {
            // Strictly non-blocking PollType::Poll, matching the render loop.
            let _ = device.poll(wgpu::PollType::Poll);
            timing.poll_completed();
            std::thread::sleep(std::time::Duration::from_millis(2));
        }
    }

    #[test]
    fn vulkan_encoder_and_pass_timestamp_modes_record_positive_non_blocking_gpu_time() {
        let _guard = gpu_test_lock();
        let Some((device, queue, info)) = new_vulkan_device(
            wgpu::Features::TIMESTAMP_QUERY | wgpu::Features::TIMESTAMP_QUERY_INSIDE_ENCODERS,
        ) else {
            return;
        };
        let tex = device.create_texture(&wgpu::TextureDescriptor {
            label: Some("vk-timing-target"),
            size: wgpu::Extent3d {
                width: 256,
                height: 256,
                depth_or_array_layers: 1,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: wgpu::TextureFormat::Rgba8Unorm,
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT,
            view_formats: &[],
        });
        let view = tex.create_view(&wgpu::TextureViewDescriptor::default());

        // 1. Primary Encoder mode (auto-selected via VulkanFrameTiming::new).
        {
            let mut timing =
                VulkanFrameTiming::new(&device, &queue, &info).expect("VulkanFrameTiming");
            assert_eq!(timing.mode(), TimingMode::Encoder);
            let ring = timing.ring();

            // Frame 1: single-submission frame.
            run_gpu_clear_frame(&device, &queue, &mut timing, &view, 2);

            // Frame 2: multi-submission frame (mid-frame submit + closing EndFrame).
            {
                let mut enc1 = device.create_command_encoder(&Default::default());
                timing.begin_encoder(&mut enc1);
                let _rp = enc1.begin_render_pass(&wgpu::RenderPassDescriptor {
                    label: Some("mid-frame-pass"),
                    color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                        view: &view,
                        depth_slice: None,
                        resolve_target: None,
                        ops: wgpu::Operations {
                            load: wgpu::LoadOp::Clear(wgpu::Color::RED),
                            store: wgpu::StoreOp::Store,
                        },
                    })],
                    depth_stencil_attachment: None,
                    timestamp_writes: None,
                    occlusion_query_set: None,
                    multiview_mask: None,
                });
                drop(_rp);
                queue.submit([enc1.finish()]);
                timing.end_frame(&device, &queue);
            }

            wait_for_non_blocking_readbacks(&device, &mut timing, &ring, &[1, 2]);
            assert!(
                ring.gpu_frame_time_ns(1) > 0,
                "single-submit Vulkan frame should record > 0 ns"
            );
            assert!(
                ring.gpu_frame_time_ns(2) > 0,
                "multi-submit Vulkan frame should record > 0 ns"
            );
        }

        // 2. Fallback Pass mode (RenderPassTimestampWrites across multiple passes).
        {
            let mut timing = VulkanFrameTiming::new_with_mode(&device, &queue, TimingMode::Pass)
                .expect("Pass mode VulkanFrameTiming");
            assert_eq!(timing.mode(), TimingMode::Pass);
            let ring = timing.ring();

            run_gpu_clear_frame(&device, &queue, &mut timing, &view, 3);
            wait_for_non_blocking_readbacks(&device, &mut timing, &ring, &[1]);
            assert!(
                ring.gpu_frame_time_ns(1) > 0,
                "pass-level fallback Vulkan frame should record > 0 ns"
            );
        }
    }
}
