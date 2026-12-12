//! Metal hardware GPU frame timing for `UnityEngine.FrameTimingManager` on macOS.
//!
//! Each rendered frame with `wgpu` submissions on the Metal queue is bracketed once by a pair of
//! lightweight marker command buffers on the same `MTLCommandQueue` (whose command buffers execute
//! in strict FIFO submission order): one start marker before the frame's first submission and one
//! end marker at `Command::EndFrame`. Marker completion handlers read hardware `GPUStartTime` and
//! `GPUEndTime` and record per-frame GPU duration in nanoseconds into a fixed lock-free atomic
//! ring indexed by 1-based `Command::EndFrame` sequence number. When a rendered frame has no
//! `wgpu` submissions, `end_frame` commits a single marker command buffer so idle frames still
//! measure real GPU execution time, matching the Unity 6000.0.71f1 macOS Metal Editor
//! (`tests/projects/macframetiming`, `tests/projects/asyncread`).
use block2::RcBlock;
use objc2::Message;
use objc2::rc::{Retained, autoreleasepool};
use objc2::runtime::ProtocolObject;
use objc2_foundation::NSRange;
use objc2_metal::{
    MTLBlitCommandEncoder, MTLBuffer, MTLCommandBuffer, MTLCommandEncoder, MTLCommandQueue,
    MTLDevice, MTLEvent, MTLResourceOptions, MTLSharedEvent,
};
use std::ptr::NonNull;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU32, AtomicU64, Ordering};
use wgpu::hal::api::Metal;

/// Fixed ring of recent frames (covers the 32-frame history plus the 4-frame delay with margin).
const FRAME_SLOTS: usize = 64;

/// Lock-free per-frame GPU duration accumulator.
struct FrameSlot {
    /// 1-based `Command::EndFrame` sequence number currently occupying this slot (0: empty).
    frame_id: AtomicU64,
    /// Accumulated completed GPU duration in nanoseconds for `frame_id`.
    gpu_ns: AtomicU64,
    /// Number of timed submissions still awaiting Metal GPU completion for `frame_id`.
    pending: AtomicU32,
    /// Set once `Command::EndFrame` has finished submitting all GPU work for `frame_id`.
    finalized: AtomicBool,
}

impl FrameSlot {
    const fn new() -> Self {
        Self {
            frame_id: AtomicU64::new(0),
            gpu_ns: AtomicU64::new(0),
            pending: AtomicU32::new(0),
            finalized: AtomicBool::new(false),
        }
    }
}

/// Lock-free start/end timestamp handoff for one bracketed `queue.submit` batch.
///
/// Both completion handlers (`start_cb` and `end_cb`) share ownership of one `SubmissionPair` and
/// race cleanly via `done.fetch_add(1, AcqRel)`: whichever handler finishes second sees `1`, reads
/// both timestamps (synchronized by the release/acquire edge on `done`), accumulates
/// `(end - start)` into the owning `FrameSlot`, and decrements `FrameSlot::pending`.
struct SubmissionPair {
    /// `GPUStartTime` seconds bit-cast as `u64` (`0` when unavailable).
    start_bits: AtomicU64,
    /// `GPUEndTime` seconds bit-cast as `u64` (`0` when unavailable).
    end_bits: AtomicU64,
    /// Completion barrier counter: 0 -> 1 -> 2.
    done: AtomicU8,
}

impl SubmissionPair {
    fn new() -> Self {
        Self {
            start_bits: AtomicU64::new(0),
            end_bits: AtomicU64::new(0),
            done: AtomicU8::new(0),
        }
    }
}

/// Lock-free ring shared between the Metal completion handlers, the render thread, and the game
/// thread's `FrameTimingManager` queries.
pub struct MetalGpuTimingRing {
    frames: [FrameSlot; FRAME_SLOTS],
}

impl MetalGpuTimingRing {
    pub fn new() -> Self {
        Self {
            frames: [const { FrameSlot::new() }; FRAME_SLOTS],
        }
    }

    fn frame_slot(&self, frame_id: u64) -> &FrameSlot {
        &self.frames[(frame_id as usize) % FRAME_SLOTS]
    }

    /// Prepares the ring slot for a new 1-based `frame_id` before any submission enters it.
    fn prepare_frame(&self, frame_id: u64) {
        let slot = self.frame_slot(frame_id);
        slot.finalized.store(false, Ordering::Release);
        // Clear `frame_id` to 0 first so any very old completion handler from 64 frames ago
        // observes a mismatch and exits without touching the reset counters.
        slot.frame_id.store(0, Ordering::Release);
        slot.gpu_ns.store(0, Ordering::Relaxed);
        slot.pending.store(0, Ordering::Relaxed);
        slot.frame_id.store(frame_id, Ordering::Release);
    }

    /// Allocates a per-submission `SubmissionPair` and increments `pending` on `frame_id`'s slot.
    fn begin_submission(&self, frame_id: u64) -> Arc<SubmissionPair> {
        let slot = self.frame_slot(frame_id);
        slot.pending.fetch_add(1, Ordering::AcqRel);
        Arc::new(SubmissionPair::new())
    }

    /// Cancels a reserved submission when a Metal command buffer could not be created.
    #[cfg(test)]
    fn cancel_submission(&self, frame_id: u64) {
        let slot = self.frame_slot(frame_id);
        if slot.frame_id.load(Ordering::Acquire) == frame_id {
            slot.pending.fetch_sub(1, Ordering::AcqRel);
        }
    }

    /// Records the start timestamp (`GPUStartTime` in seconds) for a bracketed submission.
    fn record_start(&self, frame_id: u64, pair: &SubmissionPair, start_secs: f64) {
        let bits = timestamp_bits(start_secs);
        pair.start_bits.store(bits, Ordering::Relaxed);
        if pair.done.fetch_add(1, Ordering::AcqRel) == 1 {
            let end_bits = pair.end_bits.load(Ordering::Relaxed);
            self.complete_interval(frame_id, bits, end_bits);
        }
    }

    /// Records the end timestamp (`GPUEndTime` in seconds) for a bracketed submission.
    fn record_end(&self, frame_id: u64, pair: &SubmissionPair, end_secs: f64) {
        let bits = timestamp_bits(end_secs);
        pair.end_bits.store(bits, Ordering::Relaxed);
        if pair.done.fetch_add(1, Ordering::AcqRel) == 1 {
            let start_bits = pair.start_bits.load(Ordering::Relaxed);
            self.complete_interval(frame_id, start_bits, bits);
        }
    }

    /// Records a single-command-buffer duration (`start_secs..end_secs`) directly on `frame_id`.
    fn complete_single(&self, frame_id: u64, start_secs: f64, end_secs: f64) {
        self.complete_interval(
            frame_id,
            timestamp_bits(start_secs),
            timestamp_bits(end_secs),
        );
    }

    fn complete_interval(&self, frame_id: u64, start_bits: u64, end_bits: u64) {
        let slot = self.frame_slot(frame_id);
        if slot.frame_id.load(Ordering::Acquire) != frame_id {
            return;
        }
        let delta_ns = duration_ns(start_bits, end_bits);
        if delta_ns > 0 {
            slot.gpu_ns.fetch_add(delta_ns, Ordering::AcqRel);
        }
        if slot.frame_id.load(Ordering::Acquire) == frame_id {
            slot.pending.fetch_sub(1, Ordering::AcqRel);
        }
    }

    fn finalize_frame(&self, frame_id: u64) {
        let slot = self.frame_slot(frame_id);
        if slot.frame_id.load(Ordering::Acquire) == frame_id {
            slot.finalized.store(true, Ordering::Release);
        }
    }

    /// Completed GPU execution duration in nanoseconds for `frame_id`, or `0` when the frame has
    /// not yet finished on the GPU, has been evicted, or `frame_id == 0`.
    pub fn gpu_frame_time_ns(&self, frame_id: u64) -> u64 {
        if frame_id == 0 {
            return 0;
        }
        let slot = self.frame_slot(frame_id);
        if slot.frame_id.load(Ordering::Acquire) != frame_id {
            return 0;
        }
        if !slot.finalized.load(Ordering::Acquire) {
            return 0;
        }
        if slot.pending.load(Ordering::Acquire) != 0 {
            return 0;
        }
        let ns = slot.gpu_ns.load(Ordering::Acquire);
        if slot.frame_id.load(Ordering::Acquire) != frame_id {
            return 0;
        }
        ns
    }
}

fn timestamp_bits(secs: f64) -> u64 {
    if secs.is_finite() && secs > 0.0 {
        secs.to_bits()
    } else {
        0
    }
}

fn duration_ns(start_bits: u64, end_bits: u64) -> u64 {
    if start_bits == 0 || end_bits == 0 {
        return 0;
    }
    let start = f64::from_bits(start_bits);
    let end = f64::from_bits(end_bits);
    if !start.is_finite() || !end.is_finite() || end <= start {
        return 0;
    }
    let ns = (end - start) * 1e9;
    if !ns.is_finite() || ns <= 0.0 {
        return 0;
    }
    ns.round().min(u64::MAX as f64) as u64
}

/// Number of GPU frames allowed in flight on Metal before `end_frame` waits for the oldest one.
/// Combined with `GpuBackend`'s 1-frame render-thread queue (`MAX_IN_FLIGHT_FRAMES = 1`), this
/// bounds total in-flight frames to 3 (matching Metal's triple-buffered pipeline) and guarantees
/// completed hardware GPU timestamps are available within `FrameTimingManager`'s 4-frame delay
/// even when running unpaced (`vSyncCount = 0` or `--frames`).
const MAX_GPU_FRAMES_IN_FLIGHT: usize = 2;

/// Owned Metal command queue and tiny private scratch buffer used by [`UnityRenderer`] to bracket
/// GPU submissions on macOS.
///
/// SAFETY: Metal devices, command queues and private buffers may be held and used across threads
/// (as wgpu's Metal backend holds them).
pub(super) struct MetalFrameTiming {
    queue: Retained<ProtocolObject<dyn MTLCommandQueue>>,
    scratch: Retained<ProtocolObject<dyn MTLBuffer>>,
    /// Shared event signaled at the tail of each `wgpu::Queue::submit` in the frame and waited on
    /// by the frame's closing timing marker so Metal cannot execute the closing blit marker in
    /// parallel with coalesced render/compute command buffers.
    completion_event: Option<Retained<ProtocolObject<dyn MTLSharedEvent>>>,
    next_event_value: u64,
    frame_wait_event_value: Option<u64>,
    ring: Arc<MetalGpuTimingRing>,
    next_frame_id: u64,
    frame_prepared: bool,
    frame_had_submission: bool,
    frame_pair: Option<Arc<SubmissionPair>>,
    #[cfg(test)]
    markers_committed: u64,
    last_cb_in_frame: Option<Retained<ProtocolObject<dyn MTLCommandBuffer>>>,
    in_flight: [Option<Retained<ProtocolObject<dyn MTLCommandBuffer>>>; MAX_GPU_FRAMES_IN_FLIGHT],
}

// SAFETY: `MTLCommandQueue` and `MTLBuffer` are thread-safe Metal objects; `MetalFrameTiming` is
// owned by `UnityRenderer` (moving between threads only via synchronized `Backend` ownership).
unsafe impl Send for MetalFrameTiming {}

impl MetalFrameTiming {
    /// Creates Metal GPU timing resources from `wgpu`'s active Metal device and queue, or `None`
    /// when the renderer is not using Metal.
    pub(super) fn new(device: &wgpu::Device, queue: &wgpu::Queue) -> Option<Self> {
        // SAFETY: We only clone/retain the underlying Metal device and command queue from wgpu's
        // Metal HAL without mutating wgpu-managed state.
        let raw_device = unsafe { device.as_hal::<Metal>() }?.raw_device().clone();
        // SAFETY: Retaining the raw `MTLCommandQueue` keeps it valid for `MetalFrameTiming`'s
        // lifetime alongside wgpu's queue.
        let raw_queue = unsafe { queue.as_hal::<Metal>() }?.as_raw().retain();
        let scratch =
            raw_device.newBufferWithLength_options(4, MTLResourceOptions::StorageModePrivate)?;
        let completion_event = raw_device.newSharedEvent();
        Some(Self {
            queue: raw_queue,
            scratch,
            completion_event,
            next_event_value: 0,
            frame_wait_event_value: None,
            ring: Arc::new(MetalGpuTimingRing::new()),
            next_frame_id: 1,
            frame_prepared: false,
            frame_had_submission: false,
            frame_pair: None,
            #[cfg(test)]
            markers_committed: 0,
            last_cb_in_frame: None,
            in_flight: [const { None }; MAX_GPU_FRAMES_IN_FLIGHT],
        })
    }

    pub(super) fn ring(&self) -> Arc<MetalGpuTimingRing> {
        Arc::clone(&self.ring)
    }

    fn ensure_prepared(&mut self) {
        if !self.frame_prepared {
            self.ring.prepare_frame(self.next_frame_id);
            self.frame_prepared = true;
        }
    }

    /// Encodes a 1-byte blit fill into `self.scratch` on a retained-references command buffer so
    /// Metal retains `self.scratch` until GPU completion and populates hardware `GPUStartTime` and
    /// `GPUEndTime`.
    fn make_marker(&self) -> Option<Retained<ProtocolObject<dyn MTLCommandBuffer>>> {
        let cb = self.queue.commandBuffer()?;
        let blit = cb.blitCommandEncoder()?;
        blit.fillBuffer_range_value(&self.scratch, NSRange::new(0, 1), 0);
        blit.endEncoding();
        Some(cb)
    }

    /// Submits a `wgpu::Queue::submit` batch, opening the frame's single Metal timing bracket on
    /// the frame's first submission and submitting subsequent batches in the same frame directly
    /// with zero extra marker command buffers.
    pub(super) fn submit_timed<I>(
        &mut self,
        queue: &wgpu::Queue,
        commands: I,
    ) -> wgpu::SubmissionIndex
    where
        I: IntoIterator<Item = wgpu::CommandBuffer>,
    {
        let stage_signal = |this: &mut Self| -> Option<u64> {
            let event = this.completion_event.as_ref()?;
            // SAFETY: Staging a completion signal event on wgpu's Metal queue uses its documented
            // `add_signal_event` API without mutating command buffer state.
            let raw_queue = unsafe { queue.as_hal::<Metal>() }?;
            this.next_event_value = this.next_event_value.wrapping_add(1).max(1);
            let value = this.next_event_value;
            raw_queue.add_signal_event(event.clone(), value);
            Some(value)
        };
        let finish_signal = |this: &mut Self, staged: Option<u64>| {
            if let (Some(value), Some(event)) = (staged, this.completion_event.as_ref()) {
                // If `queue.submit` returned early before HAL submit, remove the staged signal so
                // `end_frame` never waits on an unsignaled event.
                let still_pending = unsafe { queue.as_hal::<Metal>() }
                    .is_some_and(|raw_queue| raw_queue.remove_signal_event(event));
                if !still_pending {
                    this.frame_wait_event_value = Some(value);
                }
            }
        };

        if self.frame_had_submission {
            let staged = stage_signal(self);
            let index = queue.submit(commands);
            finish_signal(self, staged);
            return index;
        }
        self.ensure_prepared();
        let frame_id = self.next_frame_id;
        autoreleasepool(|_| {
            let Some(start_cb) = self.make_marker() else {
                let staged = stage_signal(self);
                let index = queue.submit(commands);
                finish_signal(self, staged);
                return index;
            };
            let pair = self.ring.begin_submission(frame_id);

            let start_ring = Arc::clone(&self.ring);
            let start_pair = Arc::clone(&pair);
            let start_block =
                RcBlock::new(move |cb: NonNull<ProtocolObject<dyn MTLCommandBuffer>>| {
                    // SAFETY: Metal passes a valid completed `MTLCommandBuffer` pointer to the handler.
                    let start = unsafe { cb.as_ref().GPUStartTime() };
                    start_ring.record_start(frame_id, &start_pair, start);
                });
            // SAFETY: `start_block` is a heap-retained Obj-C block matching `MTLCommandBufferHandler`.
            unsafe { start_cb.addCompletedHandler(RcBlock::as_ptr(&start_block)) };

            start_cb.commit();
            #[cfg(test)]
            {
                self.markers_committed += 1;
            }
            let staged = stage_signal(self);
            let index = queue.submit(commands);
            finish_signal(self, staged);
            self.frame_pair = Some(pair);
            self.frame_had_submission = true;
            index
        })
    }

    /// Finalizes the current rendered frame (`Command::EndFrame`), closing the frame-level Metal
    /// timing bracket with one end marker (or committing one lightweight marker if no passes were
    /// submitted so idle frames still measure hardware GPU duration), and waiting on the oldest
    /// in-flight GPU frame (`MAX_GPU_FRAMES_IN_FLIGHT` frames ago) to bound GPU queue depth under
    /// unpaced workloads.
    pub(super) fn end_frame(&mut self) {
        self.ensure_prepared();
        let frame_id = self.next_frame_id;
        let wait_event_value = self.frame_wait_event_value.take();
        autoreleasepool(|_| {
            if let Some(pair) = self.frame_pair.take() {
                if let Some(end_cb) = self.queue.commandBuffer() {
                    if let (Some(event), Some(value)) =
                        (self.completion_event.as_ref(), wait_event_value)
                    {
                        let base_event: &ProtocolObject<dyn MTLEvent> =
                            ProtocolObject::from_ref(&**event);
                        end_cb.encodeWaitForEvent_value(base_event, value);
                    }
                    if let Some(blit) = end_cb.blitCommandEncoder() {
                        blit.fillBuffer_range_value(&self.scratch, NSRange::new(0, 1), 0);
                        blit.endEncoding();
                    }
                    let end_ring = Arc::clone(&self.ring);
                    let end_block =
                        RcBlock::new(move |cb: NonNull<ProtocolObject<dyn MTLCommandBuffer>>| {
                            // SAFETY: Metal passes a valid completed `MTLCommandBuffer` pointer to the handler.
                            let end = unsafe { cb.as_ref().GPUEndTime() };
                            end_ring.record_end(frame_id, &pair, end);
                        });
                    // SAFETY: `end_block` is a heap-retained Obj-C block matching `MTLCommandBufferHandler`.
                    unsafe { end_cb.addCompletedHandler(RcBlock::as_ptr(&end_block)) };
                    end_cb.commit();
                    #[cfg(test)]
                    {
                        self.markers_committed += 1;
                    }
                    self.last_cb_in_frame = Some(end_cb);
                } else {
                    self.ring.record_end(frame_id, &pair, 0.0);
                }
            } else if !self.frame_had_submission
                && let Some(marker_cb) = self.make_marker()
            {
                let slot = self.ring.frame_slot(frame_id);
                slot.pending.fetch_add(1, Ordering::AcqRel);
                let ring = Arc::clone(&self.ring);
                let block =
                    RcBlock::new(move |cb: NonNull<ProtocolObject<dyn MTLCommandBuffer>>| {
                        // SAFETY: Metal passes a valid completed `MTLCommandBuffer` pointer.
                        let (start, end) = unsafe {
                            let r = cb.as_ref();
                            (r.GPUStartTime(), r.GPUEndTime())
                        };
                        ring.complete_single(frame_id, start, end);
                    });
                // SAFETY: `block` is a heap-retained Obj-C block matching `MTLCommandBufferHandler`.
                unsafe { marker_cb.addCompletedHandler(RcBlock::as_ptr(&block)) };
                marker_cb.commit();
                #[cfg(test)]
                {
                    self.markers_committed += 1;
                }
                self.last_cb_in_frame = Some(marker_cb);
            }
            self.ring.finalize_frame(frame_id);
            let slot = (frame_id as usize) % MAX_GPU_FRAMES_IN_FLIGHT;
            if let Some(oldest) =
                std::mem::replace(&mut self.in_flight[slot], self.last_cb_in_frame.take())
            {
                oldest.waitUntilCompleted();
            }
        });
        self.next_frame_id = self.next_frame_id.wrapping_add(1).max(1);
        self.frame_prepared = false;
        self.frame_had_submission = false;
    }
}

/// Lightweight Metal command-queue handle used to signal GPU graphics fence completion sequences
/// via native `MTLCommandBuffer` completion handlers on the renderer's `MTLCommandQueue`.
///
/// Metal executes command buffers on a single `MTLCommandQueue` in strict FIFO commit order, so a
/// marker command buffer committed immediately after the flushed `wgpu` work runs its completion
/// handler on Metal's completion thread once all prior GPU passes/dispatches have finished —
/// updating the shared atomic without blocking or polling the render thread.
pub(super) struct MetalFenceSignaler {
    queue: Retained<ProtocolObject<dyn MTLCommandQueue>>,
}

// SAFETY: `MTLCommandQueue` is thread-safe for command buffer creation/commit (as held by wgpu's
// Metal backend); `MetalFenceSignaler` is owned by `UnityRenderer`.
unsafe impl Send for MetalFenceSignaler {}

impl MetalFenceSignaler {
    /// Retains `wgpu`'s underlying `MTLCommandQueue` when running on Metal, else `None`.
    pub(super) fn new(queue: &wgpu::Queue) -> Option<Self> {
        // SAFETY: Retaining the raw `MTLCommandQueue` keeps it valid alongside wgpu's queue
        // without mutating wgpu-managed state.
        let raw_queue = unsafe { queue.as_hal::<Metal>() }?.as_raw().retain();
        Some(Self { queue: raw_queue })
    }

    /// Commits a minimal Metal command buffer whose completion handler advances `completed` to at
    /// least `sequence`. Returns `true` if the command buffer was committed.
    pub(super) fn signal(&self, sequence: u64, completed: &Arc<AtomicU64>) -> bool {
        autoreleasepool(|_| {
            let Some(cb) = self.queue.commandBuffer() else {
                return false;
            };
            let target = Arc::clone(completed);
            let block = RcBlock::new(move |_cb: NonNull<ProtocolObject<dyn MTLCommandBuffer>>| {
                target.fetch_max(sequence, Ordering::Release);
            });
            // SAFETY: `block` is a heap-retained Obj-C block matching `MTLCommandBufferHandler`.
            unsafe { cb.addCompletedHandler(RcBlock::as_ptr(&block)) };
            cb.commit();
            true
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ring_accumulates_multiple_submissions_and_handles_out_of_order_callbacks() {
        let ring = MetalGpuTimingRing::new();
        ring.prepare_frame(1);

        // First submission: normal start -> end order (2.5 ms).
        let p1 = ring.begin_submission(1);
        // Second submission: end arrives before start (1.25 ms).
        let p2 = ring.begin_submission(1);
        ring.finalize_frame(1);

        // Still pending until both submissions complete.
        assert_eq!(ring.gpu_frame_time_ns(1), 0);

        ring.record_start(1, &p1, 10.000);
        assert_eq!(ring.gpu_frame_time_ns(1), 0);
        ring.record_end(1, &p1, 10.0025);
        assert_eq!(ring.gpu_frame_time_ns(1), 0);

        ring.record_end(1, &p2, 10.00525);
        assert_eq!(ring.gpu_frame_time_ns(1), 0);
        ring.record_start(1, &p2, 10.004);

        assert_eq!(ring.gpu_frame_time_ns(1), 3_750_000);
    }

    #[test]
    fn ring_ignores_unfinalized_zero_and_stale_frames() {
        let ring = MetalGpuTimingRing::new();
        assert_eq!(ring.gpu_frame_time_ns(0), 0);
        assert_eq!(ring.gpu_frame_time_ns(1), 0);

        ring.prepare_frame(1);
        let p1 = ring.begin_submission(1);
        let p_stale = ring.begin_submission(1);
        ring.record_start(1, &p1, 5.0);
        ring.record_end(1, &p1, 5.001);
        // Still pending `p_stale` and not finalized yet.
        assert_eq!(ring.gpu_frame_time_ns(1), 0);

        // Wrap around 64 frames later and reuse slot 1 while `p_stale` is still incomplete.
        let reused_id = 1 + FRAME_SLOTS as u64;
        ring.prepare_frame(reused_id);
        let p_new = ring.begin_submission(reused_id);
        // Late completion of frame 1's submission and single-marker callback must not corrupt
        // frame 65's `gpu_ns` or `pending`.
        ring.record_start(1, &p_stale, 1.0);
        ring.record_end(1, &p_stale, 2.0);
        ring.complete_single(1, 3.0, 4.0);
        ring.finalize_frame(reused_id);

        assert_eq!(ring.gpu_frame_time_ns(1), 0);
        assert_eq!(ring.gpu_frame_time_ns(reused_id), 0);
        assert_eq!(
            ring.frame_slot(reused_id).pending.load(Ordering::Acquire),
            1
        );

        ring.record_start(reused_id, &p_new, 20.0);
        ring.record_end(reused_id, &p_new, 20.003);
        assert_eq!(ring.gpu_frame_time_ns(reused_id), 3_000_000);
    }

    #[test]
    fn ring_handles_over_256_concurrent_submissions_without_leaking_pending() {
        let ring = MetalGpuTimingRing::new();
        ring.prepare_frame(1);
        let pairs: Vec<_> = (0..300).map(|_| ring.begin_submission(1)).collect();
        ring.finalize_frame(1);
        assert_eq!(ring.gpu_frame_time_ns(1), 0);

        for (i, pair) in pairs.iter().enumerate() {
            let start = 1.0 + i as f64 * 0.001;
            ring.record_start(1, pair, start);
            ring.record_end(1, pair, start + 0.0001);
        }
        assert_eq!(ring.gpu_frame_time_ns(1), 300 * 100_000);
    }

    #[test]
    fn ring_clamps_invalid_or_non_monotonic_timestamps_and_completes_pending() {
        let ring = MetalGpuTimingRing::new();
        ring.prepare_frame(2);
        let p1 = ring.begin_submission(2);
        let _p2 = ring.begin_submission(2);
        ring.cancel_submission(2);
        ring.finalize_frame(2);

        // Non-monotonic timestamps (end < start) contribute 0 ns and still complete pending.
        ring.record_start(2, &p1, 10.0);
        ring.record_end(2, &p1, 9.5);
        assert_eq!(ring.gpu_frame_time_ns(2), 0);
        assert_eq!(ring.frame_slot(2).pending.load(Ordering::Acquire), 0);
    }

    #[test]
    fn metal_device_records_positive_gpu_frame_time() {
        let _gpu_lock = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::METAL,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Ok(adapter) =
            crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::HighPerformance,
                ..Default::default()
            }))
        else {
            return;
        };
        let (device, queue) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
                .expect("Metal device");
        let mut timing = MetalFrameTiming::new(&device, &queue).expect("MetalFrameTiming");
        let ring = timing.ring();

        // Idle frame (single marker in end_frame).
        timing.end_frame();
        assert_eq!(timing.markers_committed, 1);
        // Multi-submit frame: only one start marker + one end marker for all submissions combined.
        for _ in 0..5 {
            let encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
            timing.submit_timed(&queue, [encoder.finish()]);
        }
        timing.end_frame();
        assert_eq!(
            timing.markers_committed, 3,
            "5 submits in one frame must emit only 1 frame-level start/end bracket (2 markers)"
        );

        // Wait up to 2 seconds for Metal GPU completion handlers.
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(2);
        while (ring.gpu_frame_time_ns(1) == 0 || ring.gpu_frame_time_ns(2) == 0)
            && std::time::Instant::now() < deadline
        {
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        assert!(
            ring.gpu_frame_time_ns(1) > 0,
            "idle Metal frame should report > 0 ns"
        );
        assert!(
            ring.gpu_frame_time_ns(2) > 0,
            "submitted Metal frame should report > 0 ns"
        );
    }

    #[test]
    fn metal_fence_signaler_advances_completed_sequence_in_order() {
        let _gpu_lock = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::METAL,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Ok(adapter) =
            crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
                power_preference: wgpu::PowerPreference::HighPerformance,
                ..Default::default()
            }))
        else {
            return;
        };
        let (device, queue) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
                .expect("Metal device");
        let signaler = MetalFenceSignaler::new(&queue).expect("MetalFenceSignaler");
        let completed = Arc::new(AtomicU64::new(0));

        let encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
        queue.submit([encoder.finish()]);
        assert!(signaler.signal(7, &completed));
        assert!(signaler.signal(19, &completed));

        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(2);
        while completed.load(Ordering::Acquire) < 19 && std::time::Instant::now() < deadline {
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        assert_eq!(completed.load(Ordering::Acquire), 19);
    }
}
