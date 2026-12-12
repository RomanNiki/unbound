//! Lock-free MPSC command queue and callback re-entrancy guards for the real-time audio thread.
//!
//! Main-thread and re-entrant callback mutations push [`AudioCommand`]s wait-free into
//! [`LockFreeQueue`] (Vyukov intrusive MPSC queue backed by a pre-allocated bounded Vyukov MPMC
//! node pool). The audio thread drains commands once per render quantum with zero heap
//! allocations and zero deallocations on the hot path.
use super::{
    mixer::{SharedRing, Source, SourceParams},
    protocol::{AudioFilterDescriptor, AudioSourceCommand, Callback},
    spatial,
};
use std::{
    cell::{Cell, UnsafeCell},
    mem::MaybeUninit,
    ptr,
    sync::atomic::{AtomicPtr, AtomicUsize, Ordering},
};

thread_local! {
    /// Nesting depth of managed audio callbacks executing on the current thread.
    static IN_AUDIO_CALLBACK_DEPTH: Cell<u32> = const { Cell::new(0) };
}

/// Returns true while the current thread is inside an audio callback (`OnAudioFilterRead`,
/// `PCMReaderCallback`, `PCMSetPositionCallback`, `GROUP_OUTPUT`).
#[inline]
pub(crate) fn in_audio_callback() -> bool {
    IN_AUDIO_CALLBACK_DEPTH.with(|depth| depth.get() > 0)
}

/// RAII scope marking the current thread as executing an audio callback.
pub(crate) struct AudioCallbackGuard;

impl AudioCallbackGuard {
    #[inline]
    pub(crate) fn enter() -> Self {
        IN_AUDIO_CALLBACK_DEPTH.with(|depth| depth.set(depth.get() + 1));
        Self
    }
}

impl Drop for AudioCallbackGuard {
    #[inline]
    fn drop(&mut self) {
        IN_AUDIO_CALLBACK_DEPTH.with(|depth| depth.set(depth.get().saturating_sub(1)));
    }
}

/// Invokes a managed audio callback inside [`AudioCallbackGuard`] so re-entrant FFI calls from
/// inside the callback route through lock-free paths and never deadlock.
#[inline]
pub(crate) fn invoke_callback(
    cb: Callback,
    kind: i32,
    handle: u64,
    data: *mut f32,
    frames: i32,
    channels: i32,
    arg: i64,
) {
    let _guard = AudioCallbackGuard::enter();
    cb(kind, handle, data, frames, channels, arg);
}

/// Decoded per-frame listener & reverb-zone update enqueued from `AudioFramePacket`.
pub(crate) struct FrameUpdate {
    pub listener: spatial::Listener,
    pub listener_matrix: [f32; 16],
    pub listener_volume: f32,
    pub flags: i32,
    pub listener_plan: u64,
    pub listener_filters: Result<Vec<AudioFilterDescriptor>, String>,
    pub zone: AudioFilterDescriptor,
}

/// Commands sent from the main thread or re-entrant callbacks to the mixer without locking it.
pub(crate) enum AudioCommand {
    UpdateSource {
        handle: u64,
        params: SourceParams,
        output_ring: Option<SharedRing>,
    },
    SourceCommand {
        handle: u64,
        command: AudioSourceCommand,
    },
    ReleaseSource {
        handle: u64,
    },
    SourceSetSpatialize {
        handle: u64,
        spatialize: bool,
    },
    AttachOutputRing {
        handle: u64,
        ring: SharedRing,
    },
    UpdateGroup {
        handle: u64,
        gain: f32,
        pitch: f32,
    },
    Frame(FrameUpdate),
    SetCallback(Option<Callback>),
}

/// Heap-owning values retired by the real-time audio thread and freed on the main thread so
/// draining commands never allocates or deallocates on the audio device thread.
#[allow(clippy::large_enum_variant, dead_code)]
pub(crate) enum RetiredPayload {
    Source(Source),
    Params(SourceParams),
    Filters(Result<Vec<AudioFilterDescriptor>, String>),
    Ring(SharedRing),
}

/// Result of a single non-blocking pop from [`LockFreeQueue`].
pub(crate) enum Pop<T> {
    Data(T),
    Empty,
    /// A concurrent producer swapped `head` and has not yet stored `prev.next`.
    Inconsistent,
}

const POOL_CAP: usize = 1024;
const POOL_MASK: usize = POOL_CAP - 1;
const POOL_PREALLOC: usize = 128;

struct Node<T> {
    next: AtomicPtr<Node<T>>,
    value: UnsafeCell<MaybeUninit<T>>,
}

impl<T> Node<T> {
    fn new_empty() -> *mut Self {
        Box::into_raw(Box::new(Self {
            next: AtomicPtr::new(ptr::null_mut()),
            value: UnsafeCell::new(MaybeUninit::uninit()),
        }))
    }

    fn new_with(value: T) -> *mut Self {
        Box::into_raw(Box::new(Self {
            next: AtomicPtr::new(ptr::null_mut()),
            value: UnsafeCell::new(MaybeUninit::new(value)),
        }))
    }
}

struct PoolSlot<T> {
    seq: AtomicUsize,
    ptr: UnsafeCell<*mut Node<T>>,
}

/// Bounded Vyukov MPMC ring buffer of recycled [`Node`] pointers (ABA-free via monotonic sequences).
struct NodePool<T> {
    slots: Box<[PoolSlot<T>]>,
    enqueue_pos: AtomicUsize,
    dequeue_pos: AtomicUsize,
}

impl<T> NodePool<T> {
    fn new(prealloc: usize) -> Self {
        let slots: Vec<PoolSlot<T>> = (0..POOL_CAP)
            .map(|i| PoolSlot {
                seq: AtomicUsize::new(i),
                ptr: UnsafeCell::new(ptr::null_mut()),
            })
            .collect();
        let pool = Self {
            slots: slots.into_boxed_slice(),
            enqueue_pos: AtomicUsize::new(0),
            dequeue_pos: AtomicUsize::new(0),
        };
        for _ in 0..prealloc.min(POOL_CAP) {
            let node = Node::new_empty();
            if let Err(ptr) = pool.try_push(node) {
                // SAFETY: `node` was just allocated with `Box::into_raw` and has uninit `value`.
                unsafe { drop(Box::from_raw(ptr)) };
                break;
            }
        }
        pool
    }

    fn try_push(&self, ptr: *mut Node<T>) -> Result<(), *mut Node<T>> {
        let mut pos = self.enqueue_pos.load(Ordering::Relaxed);
        loop {
            let slot = &self.slots[pos & POOL_MASK];
            let seq = slot.seq.load(Ordering::Acquire);
            let diff = seq.wrapping_sub(pos) as isize;
            if diff == 0 {
                match self.enqueue_pos.compare_exchange_weak(
                    pos,
                    pos.wrapping_add(1),
                    Ordering::Relaxed,
                    Ordering::Relaxed,
                ) {
                    Ok(_) => {
                        // SAFETY: Exclusive slot ownership for cycle `pos`.
                        unsafe { *slot.ptr.get() = ptr };
                        slot.seq.store(pos.wrapping_add(1), Ordering::Release);
                        return Ok(());
                    }
                    Err(next) => pos = next,
                }
            } else if diff < 0 {
                return Err(ptr);
            } else {
                pos = self.enqueue_pos.load(Ordering::Relaxed);
            }
        }
    }

    fn try_pop(&self) -> Option<*mut Node<T>> {
        let mut pos = self.dequeue_pos.load(Ordering::Relaxed);
        loop {
            let slot = &self.slots[pos & POOL_MASK];
            let seq = slot.seq.load(Ordering::Acquire);
            let diff = seq.wrapping_sub(pos.wrapping_add(1)) as isize;
            if diff == 0 {
                match self.dequeue_pos.compare_exchange_weak(
                    pos,
                    pos.wrapping_add(1),
                    Ordering::Relaxed,
                    Ordering::Relaxed,
                ) {
                    Ok(_) => {
                        // SAFETY: Exclusive slot ownership for cycle `pos + 1`.
                        let ptr = unsafe { *slot.ptr.get() };
                        slot.seq
                            .store(pos.wrapping_add(POOL_CAP), Ordering::Release);
                        return Some(ptr);
                    }
                    Err(next) => pos = next,
                }
            } else if diff < 0 {
                return None;
            } else {
                pos = self.dequeue_pos.load(Ordering::Relaxed);
            }
        }
    }
}

impl<T> Drop for NodePool<T> {
    fn drop(&mut self) {
        while let Some(ptr) = self.try_pop() {
            // SAFETY: Every pooled node has an uninitialized `value` and unique ownership here.
            unsafe { drop(Box::from_raw(ptr)) };
        }
    }
}

/// Unbounded, strictly FIFO, lock-free MPSC queue with zero-allocation RT consumption.
///
/// Producers are wait-free (one `AtomicPtr::swap` and one `Release` store, recycling nodes from a
/// bounded MPMC pool). The single consumer pops without allocating or freeing on the audio thread.
pub(crate) struct LockFreeQueue<T> {
    head: AtomicPtr<Node<T>>,
    tail: UnsafeCell<*mut Node<T>>,
    pending: AtomicUsize,
    pool: NodePool<T>,
    overflow_head: AtomicPtr<Node<T>>,
}

// SAFETY: Ownership of `T: Send` values transfers cleanly across threads through atomic handoff;
// `tail` is accessed exclusively by the single consumer (enforced by `unsafe fn try_pop`) or `Drop`.
unsafe impl<T: Send> Send for LockFreeQueue<T> {}
unsafe impl<T: Send> Sync for LockFreeQueue<T> {}

impl<T> LockFreeQueue<T> {
    pub(crate) fn new() -> Self {
        Self::with_prealloc(POOL_PREALLOC)
    }

    pub(crate) fn with_prealloc(prealloc: usize) -> Self {
        let stub = Node::new_empty();
        Self {
            head: AtomicPtr::new(stub),
            tail: UnsafeCell::new(stub),
            pending: AtomicUsize::new(0),
            pool: NodePool::new(prealloc),
            overflow_head: AtomicPtr::new(ptr::null_mut()),
        }
    }

    /// True if at least one pushed item has not yet been popped.
    #[inline]
    pub(crate) fn has_pending(&self) -> bool {
        self.pending.load(Ordering::Acquire) > 0
    }

    /// Enqueues `value` in strict FIFO order without locking.
    pub(crate) fn push(&self, value: T) {
        let node = match self.pool.try_pop() {
            Some(ptr) => {
                // SAFETY: `ptr` was uniquely popped from the pool with uninitialized `value`.
                unsafe {
                    (*ptr).next.store(ptr::null_mut(), Ordering::Relaxed);
                    (*ptr).value.get().write(MaybeUninit::new(value));
                }
                ptr
            }
            None => Node::new_with(value),
        };
        self.pending.fetch_add(1, Ordering::Release);
        let prev = self.head.swap(node, Ordering::AcqRel);
        // SAFETY: `prev` remains valid until the consumer advances `tail` past `prev`, which
        // cannot occur until `(*prev).next` becomes non-null here.
        unsafe {
            (*prev).next.store(node, Ordering::Release);
        }
    }

    /// Attempts to pop the oldest item.
    ///
    /// # Safety
    /// Must only be called by one consumer thread at a time (e.g. while holding the render lock).
    pub(crate) unsafe fn try_pop(&self) -> Pop<T> {
        unsafe {
            let tail = *self.tail.get();
            let next = (*tail).next.load(Ordering::Acquire);
            if !next.is_null() {
                *self.tail.get() = next;
                let value = (*next).value.get().read().assume_init();
                self.pending.fetch_sub(1, Ordering::Release);
                if let Err(ptr) = self.pool.try_push(tail) {
                    self.retire_overflow(ptr);
                }
                return Pop::Data(value);
            }
            if self.head.load(Ordering::Acquire) == tail {
                Pop::Empty
            } else {
                Pop::Inconsistent
            }
        }
    }

    /// Frees any nodes that overflowed the bounded node pool; call from control paths, never RT.
    pub(crate) fn reclaim_overflow(&self) {
        let mut ptr = self.overflow_head.swap(ptr::null_mut(), Ordering::AcqRel);
        while !ptr.is_null() {
            // SAFETY: Stolen list is exclusively owned and every node has uninitialized `value`.
            let next = unsafe { (*ptr).next.load(Ordering::Relaxed) };
            unsafe { drop(Box::from_raw(ptr)) };
            ptr = next;
        }
    }

    fn retire_overflow(&self, ptr: *mut Node<T>) {
        let mut head = self.overflow_head.load(Ordering::Relaxed);
        loop {
            // SAFETY: `ptr` is uniquely owned by the consumer and uninitialized.
            unsafe { (*ptr).next.store(head, Ordering::Relaxed) };
            match self.overflow_head.compare_exchange_weak(
                head,
                ptr,
                Ordering::Release,
                Ordering::Relaxed,
            ) {
                Ok(_) => break,
                Err(next) => head = next,
            }
        }
    }
}

impl<T> Drop for LockFreeQueue<T> {
    fn drop(&mut self) {
        // Exclusive `&mut self` guarantees no concurrent producers or consumers.
        loop {
            match unsafe { self.try_pop() } {
                Pop::Data(value) => drop(value),
                Pop::Empty | Pop::Inconsistent => break,
            }
        }
        let stub = *self.tail.get_mut();
        if !stub.is_null() {
            // SAFETY: `stub` is the final uninitialized sentinel node.
            unsafe { drop(Box::from_raw(stub)) };
        }
        self.reclaim_overflow();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Arc;

    #[test]
    fn fifo_order_and_node_recycling() {
        let queue = LockFreeQueue::with_prealloc(16);
        for round in 0..4 {
            for i in 0..64u64 {
                queue.push(round * 1000 + i);
            }
            assert!(queue.has_pending());
            for i in 0..64u64 {
                match unsafe { queue.try_pop() } {
                    Pop::Data(v) => assert_eq!(v, round * 1000 + i),
                    _ => panic!("expected queued value"),
                }
            }
            assert!(!queue.has_pending());
            assert!(matches!(unsafe { queue.try_pop() }, Pop::Empty));
        }
    }

    #[test]
    fn overflow_beyond_pool_capacity_preserves_fifo_and_reclaims() {
        let queue = LockFreeQueue::with_prealloc(4);
        let count = POOL_CAP + 256;
        for i in 0..count {
            queue.push(i);
        }
        for i in 0..count {
            match unsafe { queue.try_pop() } {
                Pop::Data(v) => assert_eq!(v, i),
                _ => panic!("expected item {i}"),
            }
        }
        queue.reclaim_overflow();
        assert!(!queue.has_pending());
    }

    #[test]
    fn mpsc_concurrent_stress_delivers_every_item_in_per_producer_order() {
        let queue = Arc::new(LockFreeQueue::<(usize, usize)>::new());
        let producers = 4;
        let per_producer = 5_000;
        let mut handles = Vec::new();
        for tid in 0..producers {
            let q = queue.clone();
            handles.push(std::thread::spawn(move || {
                for seq in 0..per_producer {
                    q.push((tid, seq));
                }
            }));
        }
        let mut expected = vec![0usize; producers];
        let mut received = 0usize;
        let total = producers * per_producer;
        while received < total {
            match unsafe { queue.try_pop() } {
                Pop::Data((tid, seq)) => {
                    assert_eq!(seq, expected[tid], "out-of-order item for producer {tid}");
                    expected[tid] += 1;
                    received += 1;
                }
                Pop::Empty | Pop::Inconsistent => std::thread::yield_now(),
            }
        }
        for handle in handles {
            handle.join().unwrap();
        }
        assert!(matches!(unsafe { queue.try_pop() }, Pop::Empty));
        queue.reclaim_overflow();
    }

    #[test]
    fn callback_guard_nests_and_unwinds() {
        assert!(!in_audio_callback());
        {
            let _outer = AudioCallbackGuard::enter();
            assert!(in_audio_callback());
            let panicked = std::panic::catch_unwind(|| {
                let _inner = AudioCallbackGuard::enter();
                assert!(in_audio_callback());
                panic!("simulated callback panic");
            });
            assert!(panicked.is_err());
            assert!(in_audio_callback());
        }
        assert!(!in_audio_callback());
    }
}
