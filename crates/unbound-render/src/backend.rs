//! The render backend the managed engine talks to. Once the GPU device is installed, a dedicated
//! render thread (`Unbound Render`, an Unbound design: the measured Editor renders on its main
//! thread, tests/projects/nativegfx) owns [`UnityRenderer`] and executes uploads and command
//! streams in strict FIFO order while the game thread builds the next frame (up to one frame in
//! flight). Synchronous readbacks and queries flush in order on the render thread. Native plugin
//! callbacks and native-texture interop retire the render thread (outside `-force-gfx-mt`) and
//! transfer ownership of [`UnityRenderer`] directly to a main-thread slot so plugin thread
//! identity, OpenGL context ownership, and log deferral are preserved without per-call channel
//! handoffs or thread wakeups (see [`GpuBackend`]). A panic on the render thread stops the
//! process. Calls made before the renderer exists wait in order until [`GpuBackend::install`];
//! shader queries before then are answered by the backend's own resolver.
use crate::executor::{
    UnityRenderer, Upload,
    readback::{AsyncReadbackHub, AsyncReadbackRequest},
};
use crate::materials::Resolver;
use crate::protocol::{
    AsyncReadbackPoll, RenderBackend, ShaderWarmupRequest, TextureReadOptions,
    commands::{Command, CommandBatch},
    owned,
};
use crate::shaderlab::ShaderIndex;
use std::collections::VecDeque;
use std::path::PathBuf;
use std::sync::mpsc::{self, Receiver, SyncSender};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::JoinHandle;

/// Maximum completed frames (`Command::EndFrame`) allowed to be queued ahead of the render thread.
/// One frame in flight overlaps managed frame building with GPU command encoding/submission
/// without growing latency or command-buffer memory unboundedly.
const MAX_IN_FLIGHT_FRAMES: usize = 1;

enum Pending {
    Upload(Upload),
    Commands(CommandBatch),
    Warmup(ShaderWarmupRequest),
}

/// Cumulative staged texture/mesh upload byte budget before committing pending `wgpu::Queue`
/// staging writes and reclaiming staging buffers. Without periodic flushes during bulk startup or
/// scene-load uploads, `wgpu::Queue::write_texture` accumulates gigabytes of host-visible Vulkan
/// staging buffers before the first `EndFrame` submit.
const UPLOAD_STAGING_FLUSH_BYTES: usize = 64 * 1024 * 1024;

/// Estimates the host-visible GPU staging bytes queued by one [`Upload`], accounting for RGBA8
/// software expansion when mobile-compressed textures upload on desktop GPUs.
fn upload_staging_bytes(upload: &Upload) -> usize {
    match upload {
        Upload::UploadTexture(_, t) => {
            if t.render_target || t.data.is_empty() {
                return 0;
            }
            let base_rgba = (t.width.max(0) as usize)
                .saturating_mul(t.height.max(0) as usize)
                .saturating_mul(4)
                .saturating_mul(t.layers.max(1) as usize);
            let with_mips = if t.mip_count > 1 {
                base_rgba.saturating_add(base_rgba / 3)
            } else {
                base_rgba
            };
            t.data.len().max(with_mips)
        }
        Upload::UploadMesh(_, m) => m
            .positions
            .len()
            .saturating_mul(112)
            .saturating_add(m.indices.len().saturating_mul(4)),
        Upload::UploadMeshPrepacked(_, m) => m
            .vertex_bytes
            .len()
            .saturating_add(m.indices.len().saturating_mul(4))
            .saturating_add(m.extra_vertices.as_ref().map_or(0, |e| {
                e.len()
                    .saturating_mul(size_of::<crate::protocol::ExtraVertex>())
            })),
        Upload::UploadMeshPrepackedBatch(meshes) => meshes.iter().fold(0usize, |acc, (_, m)| {
            acc.saturating_add(
                m.vertex_bytes
                    .len()
                    .saturating_add(m.indices.len().saturating_mul(4))
                    .saturating_add(m.extra_vertices.as_ref().map_or(0, |e| {
                        e.len()
                            .saturating_mul(size_of::<crate::protocol::ExtraVertex>())
                    })),
            )
        }),
        Upload::UploadMeshDeformed {
            positions,
            normals,
            tangents,
            ..
        } => positions
            .len()
            .saturating_mul(12)
            .saturating_add(normals.len().saturating_mul(12))
            .saturating_add(tangents.len().saturating_mul(16)),
        _ => 0,
    }
}

/// What the render thread drives: the renderer (a stand-in in tests).
trait Rendering: Send + 'static {
    fn apply(&mut self, upload: Upload);
    fn try_apply_mesh_deformed_native(
        &mut self,
        _handle: u64,
        _skin_output_id: u64,
    ) -> Option<usize> {
        None
    }
    fn execute(&mut self, commands: CommandBatch);
    fn flush_deferred(&mut self) {}
    /// Commits queued `wgpu` staging writes and waits for transfer completion so host-visible
    /// staging buffers are reclaimed during bulk uploads between frames.
    fn flush_upload_staging(&mut self) {}
    fn shader_warmup(&mut self, request: ShaderWarmupRequest) -> Result<String, String>;
    fn invalidate_shaders(&mut self) {}
    #[cfg(target_os = "macos")]
    fn metal_timing_ring(&self) -> Option<Arc<crate::executor::metal_timing::MetalGpuTimingRing>> {
        None
    }
    fn vulkan_timing_ring(
        &self,
    ) -> Option<Arc<crate::executor::vulkan_timing::VulkanGpuTimingRing>> {
        None
    }
    fn graphics_fence_completed_atomic(&self) -> Option<Arc<std::sync::atomic::AtomicU64>> {
        None
    }
    fn readback_hub(&self) -> Option<Arc<AsyncReadbackHub>> {
        None
    }
    fn enqueue_async_readback(&mut self, _request: AsyncReadbackRequest) {}
}

impl Rendering for UnityRenderer {
    fn apply(&mut self, upload: Upload) {
        UnityRenderer::apply(self, upload);
    }

    fn try_apply_mesh_deformed_native(
        &mut self,
        handle: u64,
        skin_output_id: u64,
    ) -> Option<usize> {
        UnityRenderer::try_apply_mesh_deformed_native(self, handle, skin_output_id)
    }

    fn execute(&mut self, commands: CommandBatch) {
        UnityRenderer::execute(self, commands);
    }

    fn flush_deferred(&mut self) {
        UnityRenderer::flush_deferred(self);
    }

    fn shader_warmup(&mut self, request: ShaderWarmupRequest) -> Result<String, String> {
        UnityRenderer::shader_warmup(self, request)
    }

    fn invalidate_shaders(&mut self) {
        UnityRenderer::invalidate_shaders(self);
    }

    #[cfg(target_os = "macos")]
    fn metal_timing_ring(&self) -> Option<Arc<crate::executor::metal_timing::MetalGpuTimingRing>> {
        UnityRenderer::metal_timing_ring(self)
    }

    fn vulkan_timing_ring(
        &self,
    ) -> Option<Arc<crate::executor::vulkan_timing::VulkanGpuTimingRing>> {
        UnityRenderer::vulkan_timing_ring(self)
    }

    fn graphics_fence_completed_atomic(&self) -> Option<Arc<std::sync::atomic::AtomicU64>> {
        Some(UnityRenderer::graphics_fence_completed_atomic(self))
    }

    fn readback_hub(&self) -> Option<Arc<AsyncReadbackHub>> {
        Some(UnityRenderer::readback_hub(self))
    }

    fn enqueue_async_readback(&mut self, request: AsyncReadbackRequest) {
        UnityRenderer::enqueue_async_readback(self, request);
    }
}

const MAX_RAW_COMMAND_POOL: usize = 8;
const MAX_RAW_COMMAND_POOL_CAP: usize = 4 * 1024 * 1024;

fn raw_command_pool() -> &'static Mutex<Vec<Vec<u8>>> {
    static POOL: std::sync::OnceLock<Mutex<Vec<Vec<u8>>>> = std::sync::OnceLock::new();
    POOL.get_or_init(|| Mutex::new(Vec::with_capacity(MAX_RAW_COMMAND_POOL)))
}

fn acquire_raw_command_buffer(min_len: usize) -> Vec<u8> {
    let mut buf = raw_command_pool()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .pop()
        .unwrap_or_else(|| Vec::with_capacity(min_len));
    buf.clear();
    if buf.capacity() < min_len {
        buf.reserve(min_len - buf.len());
    }
    buf
}

fn recycle_raw_command_buffer(mut buf: Vec<u8>) {
    buf.clear();
    if buf.capacity() > MAX_RAW_COMMAND_POOL_CAP {
        return;
    }
    let mut pool = raw_command_pool().lock().unwrap_or_else(|e| e.into_inner());
    if pool.len() < MAX_RAW_COMMAND_POOL {
        pool.push(buf);
    }
}

enum RenderMsg<R> {
    Upload(Upload),
    Commands {
        commands: CommandBatch,
        end_frames: usize,
    },
    RawCommands {
        bytes: Vec<u8>,
        end_frames: usize,
    },
    AsyncReadback(AsyncReadbackRequest),
    FlushDeferred,
    Call(Box<dyn FnOnce(&mut R) + Send>),
    /// Temporarily lends `UnityRenderer` to the caller thread (in strict FIFO order after all
    /// prior messages finish) so native-texture interop in multithreaded mode runs on the caller
    /// thread after draining prior work.
    Lend {
        take_tx: SyncSender<R>,
        return_rx: Receiver<R>,
    },
    /// Permanently transfers `UnityRenderer` out of the render thread after draining all prior
    /// messages, then exits the render thread.
    Retire(SyncSender<Box<R>>),
    Flush(SyncSender<()>),
    Shutdown(SyncSender<()>),
}

struct QueueState<R> {
    items: VecDeque<RenderMsg<R>>,
    in_flight_frames: usize,
    closed: bool,
}

struct RenderQueue<R> {
    state: Mutex<QueueState<R>>,
    has_work: Condvar,
    frame_slot: Condvar,
}

impl<R> RenderQueue<R> {
    fn new() -> Arc<Self> {
        Arc::new(Self {
            state: Mutex::new(QueueState {
                items: VecDeque::new(),
                in_flight_frames: 0,
                closed: false,
            }),
            has_work: Condvar::new(),
            frame_slot: Condvar::new(),
        })
    }

    fn push(&self, msg: RenderMsg<R>) -> Result<(), RenderMsg<R>> {
        let mut q = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if q.closed {
            return Err(msg);
        }
        q.items.push_back(msg);
        self.has_work.notify_one();
        Ok(())
    }

    fn push_commands(&self, commands: CommandBatch, end_frames: usize) -> Result<(), CommandBatch> {
        let mut q = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if end_frames > 0 {
            while q.in_flight_frames >= MAX_IN_FLIGHT_FRAMES && !q.closed {
                q = self.frame_slot.wait(q).unwrap_or_else(|e| e.into_inner());
            }
        }
        if q.closed {
            return Err(commands);
        }
        q.in_flight_frames += end_frames;
        q.items.push_back(RenderMsg::Commands {
            commands,
            end_frames,
        });
        self.has_work.notify_one();
        Ok(())
    }

    fn push_raw_commands(&self, bytes: Vec<u8>, end_frames: usize) -> bool {
        let mut q = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if end_frames > 0 {
            while q.in_flight_frames >= MAX_IN_FLIGHT_FRAMES && !q.closed {
                q = self.frame_slot.wait(q).unwrap_or_else(|e| e.into_inner());
            }
        }
        if q.closed {
            recycle_raw_command_buffer(bytes);
            return false;
        }
        q.in_flight_frames += end_frames;
        q.items
            .push_back(RenderMsg::RawCommands { bytes, end_frames });
        self.has_work.notify_one();
        true
    }

    /// Enqueues a retirement handoff and closes the queue to new pushes while letting the worker
    /// drain every previously queued item in FIFO order before handing ownership back.
    fn begin_retire(&self, reply: SyncSender<Box<R>>) -> bool {
        let mut q = self.state.lock().unwrap_or_else(|e| e.into_inner());
        if q.closed {
            return false;
        }
        q.items.push_back(RenderMsg::Retire(reply));
        q.closed = true;
        self.has_work.notify_all();
        self.frame_slot.notify_all();
        true
    }

    fn complete_frames(&self, count: usize) {
        if count == 0 {
            return;
        }
        let mut q = self.state.lock().unwrap_or_else(|e| e.into_inner());
        q.in_flight_frames = q.in_flight_frames.saturating_sub(count);
        self.frame_slot.notify_all();
    }

    fn pop(&self) -> Option<RenderMsg<R>> {
        let mut q = self.state.lock().unwrap_or_else(|e| e.into_inner());
        loop {
            if let Some(msg) = q.items.pop_front() {
                return Some(msg);
            }
            if q.closed {
                return None;
            }
            q = self.has_work.wait(q).unwrap_or_else(|e| e.into_inner());
        }
    }

    fn close(&self) {
        let mut q = self.state.lock().unwrap_or_else(|e| e.into_inner());
        q.closed = true;
        // Drop any queued sync senders so callers waiting on replies unblock immediately.
        q.items.clear();
        self.has_work.notify_all();
        self.frame_slot.notify_all();
    }
}

/// Ensures the render queue is closed and waiting callers unblock even if the render thread
/// unwinds on a panic.
struct CloseOnDrop<R>(Arc<RenderQueue<R>>);

impl<R> Drop for CloseOnDrop<R> {
    fn drop(&mut self) {
        self.0.close();
    }
}

struct Worker<R = UnityRenderer> {
    queue: Arc<RenderQueue<R>>,
    join: Mutex<Option<JoinHandle<()>>>,
}

impl<R: Rendering> Worker<R> {
    fn spawn(renderer: R, staging_flusher: Option<Arc<dyn Fn() + Send + Sync>>) -> Arc<Self> {
        let queue = RenderQueue::new();
        let worker_queue = Arc::clone(&queue);
        let handle = std::thread::Builder::new()
            .name("Unbound Render".into())
            .spawn(move || {
                let _close_on_exit = CloseOnDrop(Arc::clone(&worker_queue));
                // A renderer that panics leaves nothing drawn from then on: stop the process
                // loudly, as a panic on the game thread did before the render thread existed.
                let run = std::panic::AssertUnwindSafe(|| {
                    Self::serve(&worker_queue, renderer, staging_flusher.as_deref())
                });
                if let Err(panic) = std::panic::catch_unwind(run) {
                    let message = panic
                        .downcast_ref::<&str>()
                        .map(|s| s.to_string())
                        .or_else(|| panic.downcast_ref::<String>().cloned())
                        .unwrap_or_default();
                    tracing::error!("the render thread panicked: {message}");
                    eprintln!("Unbound: the render thread panicked: {message}");
                    std::process::abort();
                }
            })
            .expect("failed to spawn Unbound Render thread");
        Arc::new(Self {
            queue,
            join: Mutex::new(Some(handle)),
        })
    }

    /// The render thread's loop: the queue's messages in order until it closes or shuts down.
    fn serve(
        worker_queue: &RenderQueue<R>,
        mut renderer: R,
        staging_flusher: Option<&(dyn Fn() + Send + Sync)>,
    ) {
        let mut staged_bytes: usize = 0;
        while let Some(msg) = worker_queue.pop() {
            match msg {
                RenderMsg::Upload(u) => {
                    let bytes = upload_staging_bytes(&u);
                    renderer.apply(u);
                    staged_bytes = staged_bytes.saturating_add(bytes);
                    if staged_bytes >= UPLOAD_STAGING_FLUSH_BYTES {
                        renderer.flush_upload_staging();
                        if let Some(flush) = staging_flusher {
                            flush();
                        }
                        staged_bytes = 0;
                    }
                }
                RenderMsg::Commands {
                    commands,
                    end_frames,
                } => {
                    // Plugin callbacks among them (multithreaded rendering) log after the batch.
                    unbound_plugin_api::while_rendering(|| renderer.execute(commands));
                    if end_frames > 0 {
                        staged_bytes = 0;
                    }
                    worker_queue.complete_frames(end_frames);
                }
                RenderMsg::RawCommands { bytes, end_frames } => {
                    let parsed = crate::commands::parse_session(&bytes, false);
                    recycle_raw_command_buffer(bytes);
                    match parsed {
                        Ok(commands) => {
                            unbound_plugin_api::while_rendering(|| renderer.execute(commands));
                        }
                        Err(error) => {
                            tracing::error!("a rendering command stream is malformed: {error}");
                        }
                    }
                    if end_frames > 0 {
                        staged_bytes = 0;
                    }
                    worker_queue.complete_frames(end_frames);
                }
                RenderMsg::AsyncReadback(request) => renderer.enqueue_async_readback(request),
                RenderMsg::FlushDeferred => {
                    renderer.flush_deferred();
                }
                RenderMsg::Call(op) => {
                    op(&mut renderer);
                }
                RenderMsg::Lend { take_tx, return_rx } => {
                    if take_tx.send(renderer).is_err() {
                        return;
                    }
                    match return_rx.recv() {
                        Ok(returned) => renderer = returned,
                        Err(_) => return,
                    }
                }
                RenderMsg::Retire(reply) => {
                    renderer.flush_deferred();
                    let _ = reply.send(Box::new(renderer));
                    return;
                }
                RenderMsg::Flush(reply) => {
                    renderer.flush_deferred();
                    let _ = reply.send(());
                }
                RenderMsg::Shutdown(reply) => {
                    renderer.flush_deferred();
                    drop(renderer);
                    worker_queue.close();
                    let _ = reply.send(());
                    return;
                }
            }
        }
        drop(renderer);
    }

    fn call<T: Send + 'static>(
        &self,
        op: impl FnOnce(&mut R) -> T + Send + 'static,
    ) -> Result<Option<T>, Box<dyn FnOnce(&mut R) -> T + Send + 'static>> {
        let (tx, rx) = mpsc::sync_channel(1);
        let op_slot = Arc::new(Mutex::new(Some(
            Box::new(op) as Box<dyn FnOnce(&mut R) -> T + Send + 'static>
        )));
        let worker_slot = Arc::clone(&op_slot);
        let msg = RenderMsg::Call(Box::new(move |r| {
            if let Some(f) = worker_slot.lock().unwrap_or_else(|e| e.into_inner()).take() {
                let _ = tx.send(f(r));
            }
        }));
        if self.queue.push(msg).is_err() {
            if let Some(f) = op_slot.lock().unwrap_or_else(|e| e.into_inner()).take() {
                return Err(f);
            }
            return Ok(None);
        }
        Ok(rx.recv().ok())
    }

    /// Runs `op` on the caller thread after every previously queued upload and command has
    /// completed on the render thread, then returns `UnityRenderer` to the render thread (even
    /// if `op` unwinds).
    fn with_renderer_on_caller<T>(&self, op: impl FnOnce(&mut R) -> T) -> Option<T> {
        let (take_tx, take_rx) = mpsc::sync_channel(1);
        let (return_tx, return_rx) = mpsc::sync_channel(1);
        if self
            .queue
            .push(RenderMsg::Lend { take_tx, return_rx })
            .is_err()
        {
            return None;
        }
        let renderer = take_rx.recv().ok()?;
        struct ReturnOnDrop<R> {
            renderer: Option<R>,
            return_tx: SyncSender<R>,
        }
        impl<R> Drop for ReturnOnDrop<R> {
            fn drop(&mut self) {
                if let Some(renderer) = self.renderer.take() {
                    let _ = self.return_tx.send(renderer);
                }
            }
        }
        let mut guard = ReturnOnDrop {
            renderer: Some(renderer),
            return_tx,
        };
        Some(op(guard.renderer.as_mut().unwrap()))
    }

    fn flush(&self) -> bool {
        let (tx, rx) = mpsc::sync_channel(1);
        if self.queue.push(RenderMsg::Flush(tx)).is_ok() {
            let _ = rx.recv();
            return true;
        }
        false
    }

    /// Drains all previously queued work, transfers ownership of the renderer back to the caller,
    /// and joins the retired render thread.
    fn retire(&self) -> Option<Box<R>> {
        let handle = self.join.lock().unwrap_or_else(|e| e.into_inner()).take()?;
        let (tx, rx) = mpsc::sync_channel(1);
        let renderer = if self.queue.begin_retire(tx) {
            rx.recv().ok()
        } else {
            None
        };
        let _ = handle.join();
        renderer
    }

    fn shutdown(&self) {
        let handle = self.join.lock().unwrap_or_else(|e| e.into_inner()).take();
        let Some(handle) = handle else {
            return;
        };
        let (tx, rx) = mpsc::sync_channel(1);
        if self.queue.push(RenderMsg::Shutdown(tx)).is_ok() {
            let _ = rx.recv();
        } else {
            self.queue.close();
        }
        let _ = handle.join();
    }
}

enum BackendState<R> {
    Pending,
    Threaded(Arc<Worker<R>>),
    Direct,
    Stopped,
}

struct Inner<R = UnityRenderer> {
    state: BackendState<R>,
    pending: Vec<Pending>,
    /// Where `.shader` files are, for the resolver.
    shader_roots: Vec<PathBuf>,
    /// Release compatibility rules for shader parsing and SubShader selection.
    shader_rules: Option<unbound_compat::ShaderKeywordRules>,
    /// The shader resolver before the renderer takes it, made on the first shader query (one
    /// made before the GPU is up, e.g. a render pipeline looking up its blit passes when it is
    /// created in the first frame's scripts).
    resolver: Option<Resolver>,
}

impl<R> Default for Inner<R> {
    fn default() -> Self {
        Self {
            state: BackendState::Pending,
            pending: Vec::new(),
            shader_roots: Vec::new(),
            shader_rules: Some(unbound_compat::ShaderKeywordRules::Unity6000_0),
            resolver: None,
        }
    }
}

pub use crate::{forced_multithreading, set_forced_multithreading};

fn selection_rules(
    rules: Option<unbound_compat::ShaderKeywordRules>,
) -> Option<crate::shaderlab::SelectionRules> {
    rules.map(|r| match r {
        unbound_compat::ShaderKeywordRules::Unity6000_0 => {
            crate::shaderlab::SelectionRules::Unity6000_0
        }
    })
}

impl<R> Inner<R> {
    fn resolver(&mut self) -> &mut Resolver {
        let roots = &self.shader_roots;
        let rules = self.shader_rules;
        self.resolver.get_or_insert_with(|| {
            #[cfg(feature = "desktop")]
            let is_unbound_dir: Option<fn(&std::path::Path) -> bool> =
                Some(unbound_project::is_unbound_dir);
            #[cfg(not(feature = "desktop"))]
            let is_unbound_dir: Option<fn(&std::path::Path) -> bool> = None;
            let index = ShaderIndex::scan_with(roots, selection_rules(rules), is_unbound_dir);
            if !roots.is_empty() {
                tracing::info!("indexed {} shaders", index.len());
            }
            Resolver::new(index)
        })
    }
}

/// The backend of the engine's renderer (see the module's description and [`Backend`]).
#[derive(Default)]
pub struct GpuBackend(Backend<UnityRenderer>);

// Explicit `Send`/`Sync` impls stop rustc's auto-trait solver at `GpuBackend` so downstream crates
// wrapping it in `Arc<GpuBackend>` or `OnceLock<Arc<GpuBackend>>` (e.g. `unbound-ios`,
// `unbound-android`, `unbound-app` examples) do not overflow the default recursion limit walking
// `UnityRenderer`'s nested `wgpu_core`/`naga` fields.
const _: fn(&GpuBackend) = |GpuBackend(inner)| {
    fn assert_send_sync<T: Send + Sync>(_: &T) {}
    assert_send_sync(inner);
};
// SAFETY: `GpuBackend` holds only `Backend<UnityRenderer>`, proven `Send + Sync` at compile time
// by the exhaustive destructuring assertion above.
unsafe impl Send for GpuBackend {}
unsafe impl Sync for GpuBackend {}

/// Execution mode for [`Backend`]. Transitions are strictly monotonic:
/// `MODE_THREADED -> MODE_DIRECT_PENDING -> MODE_DIRECT_ACTIVE` or
/// `MODE_THREADED -> MODE_DIRECT_ACTIVE`.
const MODE_THREADED: u8 = 0;
const MODE_DIRECT_PENDING: u8 = 1;
const MODE_DIRECT_ACTIVE: u8 = 2;

/// Where uploads, command batches and calls to the renderer run (a stand-in renderer in tests).
struct Backend<R: Rendering> {
    inner: Mutex<Inner<R>>,
    /// Main-thread renderer slot populated once direct mode is active and the render worker has
    /// been retired (or skipped during one-time initialization in `install()`). Never acquire
    /// `inner` while holding `direct_renderer`.
    direct_renderer: Mutex<Option<Box<R>>>,
    /// Monotonic mode state (`MODE_THREADED`, `MODE_DIRECT_PENDING`, `MODE_DIRECT_ACTIVE`).
    /// Once direct mode is enabled (a native plugin loaded, a plugin event was issued, or a native
    /// texture pointer was handed out outside `-force-gfx-mt`), the render thread is retired and
    /// uploads/command batches execute directly on `direct_renderer` without channel roundtrips.
    mode: std::sync::atomic::AtomicU8,
    /// Serializes the one-time transition into direct mode (and coordinates with `install`).
    going_direct: Mutex<()>,
    /// Multithreaded rendering (`SystemInfo.renderingThreadingMode` MultiThreaded: Vulkan with
    /// `-force-gfx-mt`): plugin callbacks run on the render thread in the order they were
    /// issued, and nothing moves to the game thread (`direct` stays off); a native pointer waits
    /// for the render thread. Latched once the process-wide forced mode is set (or overridden in
    /// tests) and fixed to `false` once `go_direct()` commits to direct mode.
    multithreaded: std::sync::OnceLock<bool>,
    /// Monotonic count of `Command::EndFrame` submissions accepted by `submit`.
    submitted_gpu_frames: std::sync::atomic::AtomicU64,
    /// Cumulative staged upload bytes accumulated on the direct-mode path since the last submit
    /// or staging flush.
    direct_staged_bytes: std::sync::atomic::AtomicUsize,
    /// Optional GPU staging flusher (`queue.submit([])` + `device.poll(Wait)`) installed from
    /// [`crate::device::RenderResources`] for explicit-staging backends (Vulkan/Metal/DX12).
    staging_flusher: std::sync::OnceLock<Arc<dyn Fn() + Send + Sync>>,
    /// Lock-free Metal GPU frame timing ring shared with `UnityRenderer` on macOS.
    #[cfg(target_os = "macos")]
    metal_timing: std::sync::OnceLock<Arc<crate::executor::metal_timing::MetalGpuTimingRing>>,
    /// Lock-free Vulkan GPU frame timing ring shared with `UnityRenderer`.
    vulkan_timing: std::sync::OnceLock<Arc<crate::executor::vulkan_timing::VulkanGpuTimingRing>>,
    /// Lock-free GPU graphics fence completion sequence shared with `UnityRenderer`.
    fence_completed: std::sync::OnceLock<Arc<std::sync::atomic::AtomicU64>>,
    /// Asynchronous GPU readback coordinator shared with `UnityRenderer`.
    readback_hub: std::sync::OnceLock<Arc<AsyncReadbackHub>>,
    /// When true (headless runs without swapchain/VSync pacing), `poll_async_readbacks` flushes
    /// queued readbacks and waits for mapped staging copies so frame-to-frame readback timing is
    /// deterministic. Interactive windowed runs leave this false for non-blocking polling.
    deterministic_readback_poll: std::sync::atomic::AtomicBool,
}

impl<R: Rendering> Default for Backend<R> {
    fn default() -> Self {
        Self {
            inner: Mutex::new(Inner::default()),
            direct_renderer: Mutex::new(None),
            mode: std::sync::atomic::AtomicU8::new(MODE_THREADED),
            going_direct: Mutex::new(()),
            multithreaded: std::sync::OnceLock::new(),
            submitted_gpu_frames: std::sync::atomic::AtomicU64::new(0),
            direct_staged_bytes: std::sync::atomic::AtomicUsize::new(0),
            staging_flusher: std::sync::OnceLock::new(),
            #[cfg(target_os = "macos")]
            metal_timing: std::sync::OnceLock::new(),
            vulkan_timing: std::sync::OnceLock::new(),
            fence_completed: std::sync::OnceLock::new(),
            readback_hub: std::sync::OnceLock::new(),
            deterministic_readback_poll: std::sync::atomic::AtomicBool::new(false),
        }
    }
}

impl<R: Rendering> Drop for Backend<R> {
    fn drop(&mut self) {
        let prev = {
            let mut inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
            std::mem::replace(&mut inner.state, BackendState::Stopped)
        };
        match prev {
            BackendState::Threaded(worker) => worker.shutdown(),
            BackendState::Direct => {
                if let Some(mut renderer) = self
                    .direct_renderer
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .take()
                {
                    renderer.flush_deferred();
                }
            }
            BackendState::Pending | BackendState::Stopped => {}
        }
    }
}

impl GpuBackend {
    pub fn new() -> Self {
        Self::default()
    }

    /// A backend whose shaders are under `shader_roots` (Assets and package roots, then Unity's
    /// built-in shaders).
    pub fn with_shader_roots(shader_roots: Vec<PathBuf>) -> Self {
        Self::with_shader_roots_and_rules(
            shader_roots,
            Some(unbound_compat::ShaderKeywordRules::Unity6000_0),
        )
    }

    /// [`GpuBackend::with_shader_roots`] with explicit release compatibility `rules` (`None`
    /// keeps unmeasured release-family shader selection behavior).
    pub fn with_shader_roots_and_rules(
        shader_roots: Vec<PathBuf>,
        rules: Option<unbound_compat::ShaderKeywordRules>,
    ) -> Self {
        let backend = Self::default();
        let mut inner = backend.0.inner.lock().unwrap();
        inner.shader_roots = shader_roots;
        inner.shader_rules = rules;
        drop(inner);
        backend
    }

    /// Creates a backend seeded with an explicit [`Resolver`] (e.g. built from a precompiled
    /// `shaders.ushader` bundle on mobile).
    pub fn with_resolver(
        resolver: Resolver,
        rules: Option<unbound_compat::ShaderKeywordRules>,
    ) -> Self {
        let backend = Self::default();
        let mut inner = backend.0.inner.lock().unwrap();
        inner.shader_rules = rules;
        inner.resolver = Some(resolver);
        drop(inner);
        backend
    }

    /// Installs or replaces the pre-renderer [`Resolver`] (useful when a mobile bundle loads after
    /// `GpuBackend::new()`).
    pub fn set_resolver(&self, resolver: Resolver) {
        let mut inner = self.0.inner.lock().unwrap();
        inner.resolver = Some(resolver);
    }

    /// Permanently moves rendering onto the calling thread (zero render-thread spawn; ideal for
    /// single-threaded mobile CADisplayLink / Android NativeActivity render loops).
    pub fn enable_direct_mode(&self) {
        self.0.go_direct();
    }

    /// Whether the project's Unity release belongs to the measured `6000.0` family.
    pub fn rendering_measured(&self) -> bool {
        self.0.inner.lock().unwrap().shader_rules
            == Some(unbound_compat::ShaderKeywordRules::Unity6000_0)
    }

    /// The shader resolver for the renderer (the one that answered queries so far), under the
    /// built-in pipeline as a new one is: the pipeline tag among the pending commands reaches it
    /// in order when they run. `shader_roots` are used when the backend was made without any.
    pub fn take_resolver(&self, shader_roots: &[PathBuf]) -> Resolver {
        let mut inner = self.0.inner.lock().unwrap();
        if inner.resolver.is_none() && inner.shader_roots.is_empty() {
            inner.shader_roots = shader_roots.to_vec();
        }
        inner.resolver();
        let mut resolver = inner.resolver.take().expect("made above");
        resolver.set_pipeline("");
        resolver
    }

    /// Registers the GPU `(device, queue)` handles so bulk upload drains can commit and reclaim
    /// host-visible `wgpu` staging buffers before the first `EndFrame` submit. Skipped for OpenGL,
    /// which uploads directly without a Vulkan/Metal/DX12 staging belt.
    pub fn set_gpu_upload_flusher(
        &self,
        device: wgpu::Device,
        queue: wgpu::Queue,
        backend: wgpu::Backend,
    ) {
        if backend == wgpu::Backend::Gl {
            return;
        }
        let _ = self.0.staging_flusher.set(Arc::new(move || {
            let idx = queue.submit(std::iter::empty());
            let _ = device.poll(wgpu::PollType::Wait {
                submission_index: Some(idx),
                timeout: None,
            });
        }));
    }

    /// Configures whether `poll_async_readbacks` deterministically flushes and waits for mapped
    /// readbacks (enabled for headless runs with no swapchain pacing; disabled in interactive mode).
    pub fn set_deterministic_readback_poll(&self, enabled: bool) {
        self.0
            .deterministic_readback_poll
            .store(enabled, std::sync::atomic::Ordering::Release);
    }

    /// Hands the backend its renderer, drains what waited for it, and starts the render thread.
    pub fn install(&self, renderer: UnityRenderer) {
        unbound_plugin_api::while_rendering(|| self.0.install(renderer));
    }

    /// Waits until every upload and command submitted before this call has finished executing on
    /// the render thread (for frame-exact screenshots/snapshots, plugin context handoff, and
    /// clean shutdown).
    pub fn flush(&self) {
        self.0.flush();
    }
}

impl<R: Rendering> Backend<R> {
    /// Runs what waited for the renderer, in order, then either starts the render thread or
    /// installs the renderer directly into the main-thread slot if `go_direct()` already ran.
    fn install(&self, mut renderer: R) {
        #[cfg(target_os = "macos")]
        if let Some(ring) = renderer.metal_timing_ring() {
            let _ = self.metal_timing.set(ring);
        }
        if let Some(ring) = renderer.vulkan_timing_ring() {
            let _ = self.vulkan_timing.set(ring);
        }
        if let Some(fence_completed) = renderer.graphics_fence_completed_atomic() {
            let _ = self.fence_completed.set(fence_completed);
        }
        if let Some(hub) = renderer.readback_hub() {
            let _ = self.readback_hub.set(hub);
        }
        let _switching = self.going_direct.lock().unwrap_or_else(|e| e.into_inner());
        let staging_flusher = self.staging_flusher.get().cloned();
        let mut inner = self.inner.lock().unwrap();
        let mut staged_bytes: usize = 0;
        for pending in std::mem::take(&mut inner.pending) {
            match pending {
                Pending::Upload(u) => {
                    let bytes = upload_staging_bytes(&u);
                    renderer.apply(u);
                    staged_bytes = staged_bytes.saturating_add(bytes);
                    if staged_bytes >= UPLOAD_STAGING_FLUSH_BYTES {
                        renderer.flush_upload_staging();
                        if let Some(flush) = staging_flusher.as_deref() {
                            flush();
                        }
                        staged_bytes = 0;
                    }
                }
                Pending::Commands(c) => {
                    let has_end_frame = c.iter().any(|cmd| matches!(cmd, Command::EndFrame));
                    renderer.execute(c);
                    if has_end_frame {
                        staged_bytes = 0;
                    }
                }
                Pending::Warmup(request) => {
                    renderer
                        .shader_warmup(request)
                        .unwrap_or_else(|why| panic!("startup shader warm-up failed: {why}"));
                }
            }
        }
        if staged_bytes > 0 {
            renderer.flush_upload_staging();
            if let Some(flush) = staging_flusher.as_deref() {
                flush();
            }
        }
        if self.is_direct() {
            *self
                .direct_renderer
                .lock()
                .unwrap_or_else(|e| e.into_inner()) = Some(Box::new(renderer));
            inner.state = BackendState::Direct;
            self.mode
                .store(MODE_DIRECT_ACTIVE, std::sync::atomic::Ordering::Release);
        } else {
            inner.state = BackendState::Threaded(Worker::spawn(renderer, staging_flusher));
        }
    }

    fn is_direct(&self) -> bool {
        self.mode.load(std::sync::atomic::Ordering::Acquire) != MODE_THREADED
    }

    fn is_direct_active(&self) -> bool {
        self.mode.load(std::sync::atomic::Ordering::Acquire) == MODE_DIRECT_ACTIVE
    }

    fn with_direct<T>(&self, op: impl FnOnce(&mut R) -> T) -> Option<T> {
        let mut guard = self
            .direct_renderer
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let renderer = guard.as_deref_mut()?;
        Some(op(renderer))
    }

    /// Waits for any in-flight `go_direct()` transition to finish, then runs `op` on the direct
    /// slot if direct mode is active.
    fn fallback_direct_after_closed<T>(&self, op: impl FnOnce(&mut R) -> T) -> Option<T> {
        let _switching = self.going_direct.lock().unwrap_or_else(|e| e.into_inner());
        drop(_switching);
        if self.is_direct_active() {
            self.with_direct(op)
        } else {
            None
        }
    }

    fn is_installed(&self) -> bool {
        if self.is_direct_active() {
            return true;
        }
        matches!(
            self.inner.lock().unwrap().state,
            BackendState::Threaded(_) | BackendState::Direct
        )
    }

    fn worker(&self) -> Option<Arc<Worker<R>>> {
        match &self.inner.lock().unwrap().state {
            BackendState::Threaded(w) => Some(Arc::clone(w)),
            _ => None,
        }
    }

    fn flush(&self) {
        if self.is_direct_active() {
            let _ = self.with_direct(|r| r.flush_deferred());
            return;
        }
        let worker = {
            let inner = self.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(w) => Arc::clone(w),
                BackendState::Direct => {
                    drop(inner);
                    let _ = self.with_direct(|r| r.flush_deferred());
                    return;
                }
                BackendState::Pending | BackendState::Stopped => return,
            }
        };
        if !worker.flush() {
            let _ = self.fallback_direct_after_closed(|r| r.flush_deferred());
        }
    }

    fn record_direct_staged_bytes(&self, r: &mut R, bytes: usize) {
        if bytes > 0 {
            let prev = self
                .direct_staged_bytes
                .fetch_add(bytes, std::sync::atomic::Ordering::AcqRel);
            if prev.saturating_add(bytes) >= UPLOAD_STAGING_FLUSH_BYTES {
                r.flush_upload_staging();
                if let Some(flush) = self.staging_flusher.get() {
                    flush();
                }
                self.direct_staged_bytes
                    .store(0, std::sync::atomic::Ordering::Release);
            }
        }
    }

    fn apply_direct_upload(&self, r: &mut R, upload: Upload) {
        let bytes = upload_staging_bytes(&upload);
        r.apply(upload);
        self.record_direct_staged_bytes(r, bytes);
    }

    fn try_upload_mesh_deformed_native(&self, handle: u64, skin_output_id: u64) -> bool {
        if !self.is_direct_active() {
            return false;
        }
        self.with_direct(|r| {
            let Some(bytes) = r.try_apply_mesh_deformed_native(handle, skin_output_id) else {
                return false;
            };
            self.record_direct_staged_bytes(r, bytes);
            true
        })
        .unwrap_or(false)
    }

    fn upload(&self, upload: Upload) {
        if self.is_direct_active() {
            let _ = self.with_direct(|r| self.apply_direct_upload(r, upload));
            return;
        }
        let worker = {
            let mut inner = self.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(worker) => Arc::clone(worker),
                BackendState::Direct => {
                    drop(inner);
                    let _ = self.with_direct(|r| self.apply_direct_upload(r, upload));
                    return;
                }
                BackendState::Pending => {
                    inner.pending.push(Pending::Upload(upload));
                    return;
                }
                BackendState::Stopped => return,
            }
        };
        if let Err(RenderMsg::Upload(upload)) = worker.queue.push(RenderMsg::Upload(upload)) {
            let _ = self.fallback_direct_after_closed(|r| self.apply_direct_upload(r, upload));
        }
    }

    /// A command batch: queued for the render thread, or run directly on the caller once direct
    /// (a batch with a plugin event retires the render thread first).
    fn submit(&self, commands: CommandBatch) {
        let end_frames = commands
            .iter()
            .filter(|c| matches!(c, Command::EndFrame))
            .count();
        if end_frames > 0 {
            self.submitted_gpu_frames
                .fetch_add(end_frames as u64, std::sync::atomic::Ordering::Release);
        }
        // A plugin event, also one waiting for the device: the plugin works with it from now on
        // (multithreaded: on the render thread, as the batch's other commands).
        if !self.multithreaded() && commands.iter().any(|c| matches!(c, Command::Plugin(_))) {
            self.go_direct();
        }
        if self.is_direct_active() {
            unbound_plugin_api::while_rendering(|| {
                let _ = self.with_direct(|r| r.execute(commands));
            });
            if end_frames > 0 {
                self.direct_staged_bytes
                    .store(0, std::sync::atomic::Ordering::Release);
            }
            return;
        }
        let worker = {
            let mut inner = self.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(w) => Arc::clone(w),
                BackendState::Direct => {
                    drop(inner);
                    unbound_plugin_api::while_rendering(|| {
                        let _ = self.with_direct(|r| r.execute(commands));
                    });
                    if end_frames > 0 {
                        self.direct_staged_bytes
                            .store(0, std::sync::atomic::Ordering::Release);
                    }
                    return;
                }
                BackendState::Pending => {
                    inner.pending.push(Pending::Commands(commands));
                    return;
                }
                BackendState::Stopped => return,
            }
        };
        if let Err(commands) = worker.queue.push_commands(commands, end_frames) {
            unbound_plugin_api::while_rendering(|| {
                let _ = self.fallback_direct_after_closed(|r| r.execute(commands));
            });
            if end_frames > 0 {
                self.direct_staged_bytes
                    .store(0, std::sync::atomic::Ordering::Release);
            }
        }
    }

    /// Submits an encoded command stream for asynchronous decoding on the render thread whenever
    /// the background render worker is active (not direct). Returns `false` when direct execution
    /// or deferred startup queuing requires synchronous parsing on the caller thread.
    fn submit_raw(&self, bytes: &[u8], end_frames: usize) -> bool {
        if self.is_direct() {
            return false;
        }
        let worker = {
            let inner = self.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(w) => Arc::clone(w),
                _ => return false,
            }
        };
        if end_frames > 0 {
            self.submitted_gpu_frames
                .fetch_add(end_frames as u64, std::sync::atomic::Ordering::Release);
        }
        let mut owned = acquire_raw_command_buffer(bytes.len());
        owned.extend_from_slice(bytes);
        if !worker.queue.push_raw_commands(owned, end_frames) {
            if end_frames > 0 {
                self.submitted_gpu_frames
                    .fetch_sub(end_frames as u64, std::sync::atomic::Ordering::Release);
            }
            return false;
        }
        true
    }

    /// Executes a synchronous closure on the renderer (directly on the main-thread slot once
    /// direct, or queued onto the render thread otherwise). Returns `None` if the renderer is not
    /// installed yet or has stopped.
    fn call<T: Send + 'static>(&self, op: impl FnOnce(&mut R) -> T + Send + 'static) -> Option<T> {
        if self.is_direct_active() {
            return self.with_direct(op);
        }
        let worker = {
            let inner = self.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(w) => Arc::clone(w),
                BackendState::Direct => {
                    drop(inner);
                    return self.with_direct(op);
                }
                BackendState::Pending | BackendState::Stopped => return None,
            }
        };
        match worker.call(op) {
            Ok(result) => result,
            Err(op) => self.fallback_direct_after_closed(|r| op(r)),
        }
    }

    /// Like [`Backend::call`], distinguishing not-yet-installed from stopped.
    fn call_if_up<T: Send + 'static>(
        &self,
        op: impl FnOnce(&mut R) -> T + Send + 'static,
    ) -> Result<T, String> {
        if self.is_direct_active() {
            return self
                .with_direct(op)
                .ok_or_else(|| "the renderer has stopped".to_string());
        }
        let worker = {
            let inner = self.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(w) => Arc::clone(w),
                BackendState::Direct => {
                    drop(inner);
                    return self
                        .with_direct(op)
                        .ok_or_else(|| "the renderer has stopped".to_string());
                }
                BackendState::Pending => return Err("the renderer is not up yet".to_string()),
                BackendState::Stopped => return Err("the renderer has stopped".to_string()),
            }
        };
        match worker.call(op) {
            Ok(result) => result.ok_or_else(|| "the renderer has stopped".to_string()),
            Err(op) => self
                .fallback_direct_after_closed(|r| op(r))
                .ok_or_else(|| "the renderer has stopped".to_string()),
        }
    }

    fn enqueue_async_readback(&self, req: AsyncReadbackRequest) -> bool {
        if self.is_direct_active() {
            return self
                .with_direct(|r| r.enqueue_async_readback(req))
                .is_some();
        }
        let worker = {
            let inner = self.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(w) => Arc::clone(w),
                BackendState::Direct => {
                    drop(inner);
                    return self
                        .with_direct(|r| r.enqueue_async_readback(req))
                        .is_some();
                }
                BackendState::Pending | BackendState::Stopped => return false,
            }
        };
        match worker.queue.push(RenderMsg::AsyncReadback(req)) {
            Ok(()) => true,
            Err(RenderMsg::AsyncReadback(req)) => self
                .fallback_direct_after_closed(|r| r.enqueue_async_readback(req))
                .is_some(),
            Err(_) => unreachable!(),
        }
    }

    fn flush_deferred_async(&self) {
        if self.is_direct_active() {
            let _ = self.with_direct(|r| r.flush_deferred());
            return;
        }
        let worker = {
            let inner = self.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(w) => Arc::clone(w),
                BackendState::Direct => {
                    drop(inner);
                    let _ = self.with_direct(|r| r.flush_deferred());
                    return;
                }
                BackendState::Pending | BackendState::Stopped => return,
            }
        };
        if worker.queue.push(RenderMsg::FlushDeferred).is_err() {
            let _ = self.fallback_direct_after_closed(|r| r.flush_deferred());
        }
    }

    /// Native device work on the renderer (a native pointer handed to a plugin): on the caller,
    /// direct from now on (outside `-force-gfx-mt`). None without a renderer or when it stopped.
    fn lend<T>(&self, op: impl FnOnce(&mut R) -> T) -> Option<T> {
        if !self.is_installed() {
            return None;
        }
        // Multithreaded, a native pointer only waits for the render thread (Unity 6000.0
        // Texture.GetNativeTexturePtr: "will synchronize with the rendering thread").
        if !self.multithreaded() {
            self.go_direct();
        }
        if self.is_direct_active() {
            return self.with_direct(|r| {
                r.flush_deferred();
                op(r)
            });
        }
        let worker = self.worker()?;
        worker.with_renderer_on_caller(|r| {
            r.flush_deferred();
            op(r)
        })
    }

    /// A plugin loading, queried or shutting down: rendering runs on the game thread from now
    /// on, and on OpenGL Core the work runs with the plugins' context current.
    fn plugin_context(&self, work: &mut dyn FnMut()) {
        if self.multithreaded() {
            // The callbacks already issued run before the plugin's own work.
            self.flush();
        } else {
            self.go_direct();
        }
        // Only OpenGL Core has a context of the plugins' to make current (the other devices'
        // plugins use the device's own interface): the work alone elsewhere.
        if unbound_graphics::current_device() != unbound_compat::GraphicsDevice::OpenGLCore {
            return work();
        }
        // Flush any queued texture/target uploads before the plugin inspects the GL share group.
        self.flush();
        // The renderer is not held meanwhile: the plugin may call back into the engine.
        let mut ran = false;
        let _ = crate::gl_interop::with(|_| {
            ran = true;
            work();
        });
        if !ran {
            work();
        }
    }

    fn multithreaded(&self) -> bool {
        if let Some(&latched) = self.multithreaded.get() {
            return latched;
        }
        match forced_multithreading() {
            Some(enabled) => *self.multithreaded.get_or_init(|| enabled),
            None => false,
        }
    }

    /// Permanently moves rendering onto the calling game thread: drains every previously queued
    /// item, retires and joins the render thread, and stores the renderer in `direct_renderer`.
    fn go_direct(&self) {
        let _ = self.multithreaded.set(false);
        if self.is_direct() {
            return;
        }
        let _switching = self.going_direct.lock().unwrap_or_else(|e| e.into_inner());
        if self.is_direct() {
            return;
        }
        let worker = {
            let inner = self.inner.lock().unwrap();
            match &inner.state {
                BackendState::Pending => {
                    self.mode
                        .store(MODE_DIRECT_PENDING, std::sync::atomic::Ordering::Release);
                    return;
                }
                BackendState::Direct => {
                    self.mode
                        .store(MODE_DIRECT_ACTIVE, std::sync::atomic::Ordering::Release);
                    return;
                }
                BackendState::Stopped => return,
                BackendState::Threaded(w) => Arc::clone(w),
            }
        };
        if let Some(renderer) = worker.retire() {
            *self
                .direct_renderer
                .lock()
                .unwrap_or_else(|e| e.into_inner()) = Some(renderer);
            let mut inner = self.inner.lock().unwrap();
            inner.state = BackendState::Direct;
            self.mode
                .store(MODE_DIRECT_ACTIVE, std::sync::atomic::Ordering::Release);
        } else {
            self.inner.lock().unwrap().state = BackendState::Stopped;
        }
    }
}

impl RenderBackend for GpuBackend {
    fn upload_mesh(&self, handle: u64, mesh: owned::Mesh) {
        self.0.upload(Upload::UploadMesh(handle, mesh));
    }

    fn supports_prepacked_mesh(&self) -> bool {
        true
    }

    fn upload_mesh_prepacked(&self, handle: u64, mesh: owned::PrepackedMesh) {
        self.0.upload(Upload::UploadMeshPrepacked(handle, mesh));
    }

    fn upload_meshes_prepacked_batch(&self, meshes: Vec<(u64, owned::PrepackedMesh)>) {
        if !meshes.is_empty() {
            self.0.upload(Upload::UploadMeshPrepackedBatch(meshes));
        }
    }

    fn upload_mesh_deformed(
        &self,
        handle: u64,
        positions: Vec<crate::protocol::Vector3>,
        normals: Vec<crate::protocol::Vector3>,
        tangents: Vec<crate::protocol::Vector4>,
    ) {
        self.0.upload(Upload::UploadMeshDeformed {
            handle,
            positions,
            normals,
            tangents,
        });
    }

    fn upload_mesh_deformed_native(&self, handle: u64, skin_output_id: u64) -> bool {
        self.0
            .try_upload_mesh_deformed_native(handle, skin_output_id)
    }

    fn release_mesh(&self, handle: u64) {
        self.0.upload(Upload::ReleaseMesh(handle));
    }

    fn upload_texture(&self, handle: u64, texture: owned::Texture) {
        self.0.upload(Upload::UploadTexture(handle, texture));
    }

    fn release_texture(&self, handle: u64) {
        self.0.upload(Upload::ReleaseTexture(handle));
    }

    fn texture_mip_bias(&self, handle: u64, bias: f32) {
        self.0.upload(Upload::TextureMipBias(handle, bias));
    }

    fn texture_sampler(&self, handle: u64, properties: [i32; 5]) {
        self.0.upload(Upload::TextureSampler(handle, properties));
    }

    fn texture_mip_limit(&self, handle: u64, max_drop: u32, fixed: bool) {
        self.0
            .upload(Upload::TextureMipLimit(handle, max_drop, fixed));
    }

    fn update_material(&self, handle: u64, material: owned::Material) {
        self.0.upload(Upload::UpdateMaterial(handle, material));
    }

    fn release_material(&self, handle: u64) {
        self.0.upload(Upload::ReleaseMaterial(handle));
    }

    fn submit_commands(&self, commands: CommandBatch) {
        // The game thread keeps the plugins' OpenGL context current between script calls.
        crate::gl_interop::mark_render_thread();
        self.0.submit(commands);
    }

    fn submit_raw_commands(&self, bytes: &[u8], end_frames: usize) -> bool {
        crate::gl_interop::mark_render_thread();
        self.0.submit_raw(bytes, end_frames)
    }

    fn flush_commands(&self) {
        self.0.flush();
    }

    fn read_buffer(&self, buffer: u64, offset: u64, size: u64) -> Option<Vec<u8>> {
        self.0.call(move |r| r.read_buffer(buffer, offset, size))?
    }

    fn read_buffer_async(&self, buffer: u64, offset: u64, size: u64) -> u64 {
        if !self.0.is_installed() {
            return 0;
        }
        let Some(hub) = self.0.readback_hub.get() else {
            return 0;
        };
        let id = hub.allocate_queued();
        let req = AsyncReadbackRequest::Buffer {
            id,
            handle: buffer,
            offset,
            size,
        };
        if !self.0.enqueue_async_readback(req) {
            hub.cancel(id);
            return 0;
        }
        id
    }

    fn read_texture_async(
        &self,
        texture: u64,
        mip: u32,
        layer: u32,
        rect: [i32; 4],
        options: TextureReadOptions,
    ) -> u64 {
        if !self.0.is_installed() {
            return 0;
        }
        let Some(hub) = self.0.readback_hub.get() else {
            return 0;
        };
        let id = hub.allocate_queued();
        let req = AsyncReadbackRequest::Texture {
            id,
            texture,
            mip,
            layer,
            rect,
            options,
        };
        if !self.0.enqueue_async_readback(req) {
            hub.cancel(id);
            return 0;
        }
        id
    }

    fn poll_async_readbacks(&self) {
        let Some(hub) = self.0.readback_hub.get() else {
            return;
        };
        if self
            .0
            .deterministic_readback_poll
            .load(std::sync::atomic::Ordering::Acquire)
        {
            if hub.has_queued() {
                self.0.flush();
            }
            hub.poll_wait_mapped();
            return;
        }
        if hub.has_queued() {
            self.0.flush_deferred_async();
        }
        hub.poll_nonblocking();
    }

    fn try_take_async_readback(&self, id: u64) -> AsyncReadbackPoll {
        let Some(hub) = self.0.readback_hub.get() else {
            return AsyncReadbackPoll::Error;
        };
        hub.try_take(id)
    }

    fn wait_async_readback(&self, id: u64) -> Option<Vec<u8>> {
        let hub = self.0.readback_hub.get()?;
        hub.wait(id, || {
            self.0.flush();
        })
    }

    fn cancel_async_readback(&self, id: u64) {
        if let Some(hub) = self.0.readback_hub.get() {
            hub.cancel(id);
        }
    }

    fn graphics_fence(&self, insert: bool) -> Result<u64, String> {
        self.0.call_if_up(move |r| r.graphics_fence(insert))?
    }

    fn shader_passes(&self, shader: &str) -> Result<String, String> {
        if self.0.is_direct_active() {
            return self
                .0
                .with_direct(|r| r.shader_passes(shader))
                .ok_or_else(|| "the renderer has stopped".to_string());
        }
        let worker = {
            let mut inner = self.0.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(w) => Arc::clone(w),
                BackendState::Direct => {
                    drop(inner);
                    return self
                        .0
                        .with_direct(|r| r.shader_passes(shader))
                        .ok_or_else(|| "the renderer has stopped".to_string());
                }
                BackendState::Stopped => return Err("the renderer has stopped".to_string()),
                BackendState::Pending => {
                    if inner.shader_roots.is_empty() && inner.resolver.is_none() {
                        return Err("the renderer is not up yet".into());
                    }
                    // The pipeline the waiting commands leave active, as the renderer will see it.
                    let tag = inner
                        .pending
                        .iter()
                        .rev()
                        .filter_map(|p| match p {
                            Pending::Commands(commands) => {
                                commands.iter().rev().find_map(|c| match c {
                                    Command::RenderPipeline(tag) => Some(tag.as_str()),
                                    _ => None,
                                })
                            }
                            Pending::Upload(_) | Pending::Warmup(_) => None,
                        })
                        .next()
                        .unwrap_or("")
                        .to_string();
                    let resolver = inner.resolver();
                    resolver.set_pipeline(&tag);
                    return Ok(resolver.describe(shader));
                }
            }
        };
        let shader = shader.to_string();
        match worker.call(move |r| r.shader_passes(&shader)) {
            Ok(result) => result.ok_or_else(|| "the renderer has stopped".to_string()),
            Err(op) => self
                .0
                .fallback_direct_after_closed(|r| op(r))
                .ok_or_else(|| "the renderer has stopped".to_string()),
        }
    }

    fn shader_warmup(&self, request: ShaderWarmupRequest) -> Result<String, String> {
        if self.0.is_direct_active() {
            return self
                .0
                .with_direct(|r| r.shader_warmup(request))
                .ok_or_else(|| "the renderer has stopped".to_string())?;
        }
        let worker = {
            let mut inner = self.0.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(w) => Arc::clone(w),
                BackendState::Direct => {
                    drop(inner);
                    return self
                        .0
                        .with_direct(|r| r.shader_warmup(request))
                        .ok_or_else(|| "the renderer has stopped".to_string())?;
                }
                BackendState::Stopped => return Err("the renderer has stopped".to_string()),
                BackendState::Pending => {
                    if request.stats {
                        return Err("shader statistics require an active renderer".into());
                    }
                    // Like uploads and draws, preparation waits for the device and keeps submission order.
                    inner.pending.push(Pending::Warmup(request));
                    return Ok("{}".into());
                }
            }
        };
        match worker.call(move |r| r.shader_warmup(request)) {
            Ok(result) => result.ok_or_else(|| "the renderer has stopped".to_string())?,
            Err(op) => self
                .0
                .fallback_direct_after_closed(|r| op(r))
                .ok_or_else(|| "the renderer has stopped".to_string())?,
        }
    }

    fn invalidate_shaders(&self) {
        if self.0.is_direct_active() {
            let _ = self.0.with_direct(Rendering::invalidate_shaders);
            return;
        }
        let worker = {
            let mut inner = self.0.inner.lock().unwrap();
            match &inner.state {
                BackendState::Threaded(w) => Arc::clone(w),
                BackendState::Direct => {
                    drop(inner);
                    let _ = self.0.with_direct(Rendering::invalidate_shaders);
                    return;
                }
                BackendState::Stopped => return,
                BackendState::Pending => {
                    if let Some(resolver) = inner.resolver.as_mut() {
                        resolver.reload_shaders();
                    }
                    return;
                }
            }
        };
        if let Err(op) = worker.call(Rendering::invalidate_shaders) {
            let _ = self.0.fallback_direct_after_closed(|r| op(r));
        }
    }

    fn kernel_threads(
        &self,
        file: &str,
        kernel: &str,
        keywords: &[String],
    ) -> Result<[u32; 3], String> {
        if self.0.is_direct_active() {
            return self
                .0
                .with_direct(|r| r.kernel_threads(file, kernel, keywords))
                .ok_or_else(|| "the renderer has stopped".to_string())?;
        }
        let file = file.to_string();
        let kernel = kernel.to_string();
        let keywords = keywords.to_vec();
        self.0
            .call_if_up(move |r| r.kernel_threads(&file, &kernel, &keywords))?
    }

    fn with_plugin_context(&self, work: &mut dyn FnMut()) {
        self.0.plugin_context(work);
    }

    fn native_texture(&self, texture: u64, depth: bool) -> u64 {
        if texture == 0 {
            // No texture (one not created): the query only waits for the render thread.
            return self.0.lend(|_| 0).unwrap_or(0);
        }
        // A native pointer is for a plugin's own device work.
        self.0
            .lend(|r| r.native_texture(texture, depth))
            .unwrap_or(0)
    }

    #[cfg(any(target_os = "macos", target_os = "ios"))]
    fn render_buffer_texture(&self, texture: u64, image: u8) -> u64 {
        self.0
            .lend(|r| r.metal_render_buffer_texture(texture, image))
            .unwrap_or(0)
    }

    fn external_texture(
        &self,
        texture: u64,
        native: u64,
        info: &crate::protocol::ExternalTextureInfo,
    ) -> Result<(), String> {
        if !self.0.is_installed() {
            return Err("the renderer is not up yet".to_string());
        }
        self.0
            .lend(|r| r.external_texture(texture, native, info))
            .ok_or_else(|| "the renderer has stopped".to_string())?
    }

    fn read_pixels(&self, texture: u64, rect: [i32; 4], float: bool) -> Option<Vec<u8>> {
        self.0.call(move |r| r.read_pixels(texture, rect, float))?
    }

    fn read_texture(
        &self,
        texture: u64,
        mip: u32,
        layer: u32,
        rect: [i32; 4],
        options: TextureReadOptions,
    ) -> Option<Vec<u8>> {
        self.0
            .call(move |r| r.read_texture(texture, mip, layer, rect, options))?
    }

    fn gpu_submitted_frame_id(&self) -> u64 {
        self.0
            .submitted_gpu_frames
            .load(std::sync::atomic::Ordering::Acquire)
    }

    fn gpu_frame_time_ns(&self, gpu_frame_id: u64) -> u64 {
        #[cfg(target_os = "macos")]
        if let Some(ring) = self.0.metal_timing.get() {
            return ring.gpu_frame_time_ns(gpu_frame_id);
        }
        self.0
            .vulkan_timing
            .get()
            .map_or(0, |ring| ring.gpu_frame_time_ns(gpu_frame_id))
    }

    fn graphics_fence_completed(&self) -> u64 {
        self.0
            .fence_completed
            .get()
            .map_or(0, |c| c.load(std::sync::atomic::Ordering::Acquire))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SHADER: &str = r#"Shader "Test/Pipelines" {
SubShader {
    Tags { "RenderPipeline" = "UniversalPipeline" }
    Pass { Name "First" }
    Pass { Name "Second" }
}
SubShader {
    Pass { Name "Builtin" }
}
}"#;

    fn names(json: &str) -> Vec<String> {
        let value: serde_json::Value = serde_json::from_str(json).unwrap();
        value["passes"]
            .as_array()
            .unwrap()
            .iter()
            .map(|p| p["name"].as_str().unwrap().to_string())
            .collect()
    }

    #[test]
    fn startup_warmup_keeps_command_order_and_does_not_fake_statistics() {
        let backend = GpuBackend::new();
        backend.submit_commands(vec![Command::ColorSpace(1)].into());
        backend
            .shader_warmup(ShaderWarmupRequest {
                shader: "Test/Warm".into(),
                passes: vec![0],
                ..Default::default()
            })
            .unwrap();
        assert!(
            backend
                .shader_warmup(ShaderWarmupRequest {
                    stats: true,
                    ..Default::default()
                })
                .is_err()
        );
        backend.submit_commands(vec![Command::ColorSpace(0)].into());
        let inner = backend.0.inner.lock().unwrap();
        assert!(matches!(
            &inner.pending[..],
            [
                Pending::Commands(_),
                Pending::Warmup(_),
                Pending::Commands(_)
            ]
        ));
    }

    #[test]
    fn shader_queries_are_answered_before_the_renderer_is_up() {
        let dir = std::env::temp_dir().join(format!("unbound-backend-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("s.shader"), SHADER).unwrap();
        let backend = GpuBackend::with_shader_roots(vec![dir.clone()]);
        // The built-in pipeline's SubShader, then the one the waiting pipeline tag selects.
        assert_eq!(
            names(&backend.shader_passes("Test/Pipelines").unwrap()),
            ["Builtin"]
        );
        backend.submit_commands(vec![Command::RenderPipeline("UniversalPipeline".into())].into());
        assert_eq!(
            names(&backend.shader_passes("Test/Pipelines").unwrap()),
            ["First", "Second"]
        );
        // The renderer takes the same resolver back under the built-in pipeline: the waiting
        // tag reaches it in order.
        let mut resolver = backend.take_resolver(&[]);
        assert_eq!(names(&resolver.describe("Test/Pipelines")), ["Builtin"]);
        // Without shader roots nothing can answer before the renderer.
        assert!(GpuBackend::new().shader_passes("Test/Pipelines").is_err());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn render_queue_backpressures_second_end_frame_until_first_completes() {
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::time::Duration;

        let queue = RenderQueue::<UnityRenderer>::new();
        // Frame 1 Enqueues immediately (0 -> 1 in flight) and mid-frame chunks do not block.
        assert!(
            queue
                .push_commands(vec![Command::ColorSpace(1)].into(), 0)
                .is_ok()
        );
        assert!(
            queue
                .push_commands(vec![Command::EndFrame].into(), 1)
                .is_ok()
        );

        let pushed_second = Arc::new(AtomicBool::new(false));
        let flag = Arc::clone(&pushed_second);
        let q2 = Arc::clone(&queue);
        let producer = std::thread::spawn(move || {
            assert!(q2.push_commands(vec![Command::EndFrame].into(), 1).is_ok());
            flag.store(true, Ordering::SeqCst);
        });

        // Give the producer a moment to hit the backpressure wait.
        std::thread::sleep(Duration::from_millis(25));
        assert!(!pushed_second.load(Ordering::SeqCst));

        // FIFO: first item is ColorSpace(1) (0 end frames), second is EndFrame (1 end frame).
        let first = queue.pop().unwrap();
        assert!(matches!(first, RenderMsg::Commands { end_frames: 0, .. }));
        assert!(!pushed_second.load(Ordering::SeqCst));

        let second = queue.pop().unwrap();
        assert!(matches!(second, RenderMsg::Commands { end_frames: 1, .. }));
        queue.complete_frames(1);

        producer.join().unwrap();
        assert!(pushed_second.load(Ordering::SeqCst));

        let third = queue.pop().unwrap();
        assert!(matches!(third, RenderMsg::Commands { end_frames: 1, .. }));
        queue.complete_frames(1);
        queue.close();
        assert!(queue.pop().is_none());
    }

    #[test]
    fn render_queue_close_unblocks_waiting_end_frame_and_lend_waiter() {
        use std::time::Duration;

        let queue = RenderQueue::<UnityRenderer>::new();
        // Queue a lend request and an in-flight frame, then close (simulating worker unwind).
        let (take_tx, take_rx) = mpsc::sync_channel(1);
        let (_return_tx, return_rx) = mpsc::sync_channel(1);
        assert!(queue.push(RenderMsg::Lend { take_tx, return_rx }).is_ok());
        assert!(
            queue
                .push_commands(vec![Command::EndFrame].into(), 1)
                .is_ok()
        );

        let q2 = Arc::clone(&queue);
        let blocked_producer =
            std::thread::spawn(move || q2.push_commands(vec![Command::EndFrame].into(), 1).is_ok());

        std::thread::sleep(Duration::from_millis(25));
        queue.close();

        // Both the queued lend receiver and the backpressured EndFrame producer unblock immediately.
        assert!(take_rx.recv().is_err());
        assert!(!blocked_producer.join().unwrap());
        let (take_tx2, _take_rx2) = mpsc::sync_channel(1);
        let (_return_tx2, return_rx2) = mpsc::sync_channel(1);
        assert!(
            queue
                .push(RenderMsg::Lend {
                    take_tx: take_tx2,
                    return_rx: return_rx2,
                })
                .is_err()
        );
    }

    /// A stand-in renderer: what ran, in order, and on which thread; `ColorSpace(99)` panics.
    struct Recorder(Arc<Mutex<Vec<(String, std::thread::ThreadId)>>>);

    impl Rendering for Recorder {
        fn apply(&mut self, _upload: Upload) {
            self.0
                .lock()
                .unwrap()
                .push(("upload".into(), std::thread::current().id()));
        }

        fn execute(&mut self, commands: CommandBatch) {
            for command in commands.commands() {
                if let Command::ColorSpace(n) = *command {
                    assert_ne!(n, 99, "test panic on the render thread");
                    self.0
                        .lock()
                        .unwrap()
                        .push((format!("commands {n}"), std::thread::current().id()));
                }
            }
        }

        fn shader_warmup(&mut self, _request: ShaderWarmupRequest) -> Result<String, String> {
            self.0
                .lock()
                .unwrap()
                .push(("warmup".into(), std::thread::current().id()));
            Ok("{}".into())
        }
    }

    type Log = Arc<Mutex<Vec<(String, std::thread::ThreadId)>>>;

    fn recording() -> (Backend<Recorder>, Log) {
        let log = Log::default();
        let backend = Backend::default();
        backend.install(Recorder(Arc::clone(&log)));
        (backend, log)
    }

    fn plugin_event() -> Command {
        Command::Plugin(crate::commands::PluginCall::Event { callback: 0, id: 0 })
    }

    /// What ran, in order, and whether on the calling thread (else on the render thread).
    fn ran(log: &Log) -> Vec<(String, bool)> {
        let caller = std::thread::current().id();
        let log = log.lock().unwrap();
        log.iter()
            .map(|(name, thread)| (name.clone(), *thread == caller))
            .collect()
    }

    fn on(entries: &[(&str, bool)]) -> Vec<(String, bool)> {
        entries
            .iter()
            .map(|(name, caller)| (name.to_string(), *caller))
            .collect()
    }

    static FORCED_MT_TEST_LOCK: Mutex<()> = Mutex::new(());

    struct ForcedMultithreadingGuard {
        prev: Option<bool>,
        _lock: std::sync::MutexGuard<'static, ()>,
    }

    impl ForcedMultithreadingGuard {
        fn new(value: Option<bool>) -> Self {
            let lock = FORCED_MT_TEST_LOCK
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            let prev = forced_multithreading();
            Self::apply(value);
            Self { prev, _lock: lock }
        }

        fn set(&self, value: Option<bool>) {
            Self::apply(value);
        }

        fn apply(value: Option<bool>) {
            match value {
                Some(enabled) => set_forced_multithreading(enabled),
                None => crate::clear_forced_multithreading_for_test(),
            }
        }
    }

    impl Drop for ForcedMultithreadingGuard {
        fn drop(&mut self) {
            Self::apply(self.prev);
        }
    }

    /// Uploads and batches run on the render thread until a batch with a plugin event; that
    /// batch and everything after it run on the calling thread, in order.
    #[test]
    fn a_plugin_event_moves_rendering_to_the_caller() {
        let _mt = ForcedMultithreadingGuard::new(None);
        let (backend, log) = recording();
        backend.upload(Upload::ReleaseMesh(1));
        backend.submit(vec![Command::ColorSpace(1)].into());
        backend.submit(vec![plugin_event(), Command::ColorSpace(2)].into());
        backend.upload(Upload::ReleaseMesh(2));
        backend.submit(vec![Command::ColorSpace(3)].into());
        backend.flush();
        assert_eq!(
            ran(&log),
            on(&[
                ("upload", false),
                ("commands 1", false),
                ("commands 2", true),
                ("upload", true),
                ("commands 3", true),
            ])
        );
    }

    /// A native pointer handed out (native texture, external texture, render buffer) moves
    /// rendering to the caller as well.
    #[test]
    fn a_native_pointer_moves_rendering_to_the_caller() {
        let _mt = ForcedMultithreadingGuard::new(None);
        let (backend, log) = recording();
        backend.submit(vec![Command::ColorSpace(1)].into());
        assert_eq!(backend.lend(|_| 7), Some(7));
        backend.upload(Upload::ReleaseMesh(1));
        backend.submit(vec![Command::ColorSpace(2)].into());
        backend.flush();
        assert_eq!(
            ran(&log),
            on(&[
                ("commands 1", false),
                ("upload", true),
                ("commands 2", true)
            ])
        );
    }

    /// A plugin's load, query or shutdown moves rendering to the caller.
    #[test]
    fn a_plugin_context_moves_rendering_to_the_caller() {
        let _mt = ForcedMultithreadingGuard::new(None);
        let (backend, log) = recording();
        backend.submit(vec![Command::ColorSpace(1)].into());
        // The plugin's work starts after what was queued before it has run.
        let mut seen = Vec::new();
        // On OpenGL Core the plugin context goes through gl_interop::with.
        let pending = crate::gl_interop::PENDING_TESTS
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        backend.plugin_context(&mut || seen = ran(&log));
        drop(pending);
        assert_eq!(seen, on(&[("commands 1", false)]));
        backend.submit(vec![Command::ColorSpace(2)].into());
        backend.flush();
        assert_eq!(
            ran(&log),
            on(&[("commands 1", false), ("commands 2", true)])
        );
    }

    /// A plugin event issued before the renderer exists: everything after the renderer is
    /// installed runs on the caller (what waited runs where the renderer is installed).
    #[test]
    fn a_plugin_event_before_the_renderer_moves_its_rendering_to_the_caller() {
        let _mt = ForcedMultithreadingGuard::new(None);
        let log = Log::default();
        let backend = Backend::default();
        backend.submit(vec![plugin_event(), Command::ColorSpace(1)].into());
        backend.install(Recorder(Arc::clone(&log)));
        backend.upload(Upload::ReleaseMesh(1));
        backend.submit(vec![Command::ColorSpace(2)].into());
        backend.flush();
        assert_eq!(
            ran(&log),
            on(&[("commands 1", true), ("upload", true), ("commands 2", true)])
        );
    }

    /// Setting process-wide forced multithreading before `Backend::multithreaded()` reflects both
    /// `Some(true)` and `Some(false)`, including when plugin work arrives before `install()`;
    /// querying while unset does not latch stale `false`, while committing to direct mode fixes
    /// `multithreaded()` to `false`.
    #[test]
    fn forced_multithreading_before_backend_use_reflects_true_and_false() {
        let mt = ForcedMultithreadingGuard::new(Some(true));
        assert_eq!(forced_multithreading(), Some(true));
        let log_mt = Log::default();
        let backend_mt = Backend::default();
        // Plugin load / event before `install()` must observe `true` and keep rendering threaded.
        let pending = crate::gl_interop::PENDING_TESTS
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        backend_mt.plugin_context(&mut || {});
        drop(pending);
        assert!(backend_mt.multithreaded());
        assert!(!backend_mt.is_direct());
        backend_mt.submit(vec![plugin_event(), Command::ColorSpace(1)].into());
        backend_mt.install(Recorder(Arc::clone(&log_mt)));
        backend_mt.submit(vec![plugin_event(), Command::ColorSpace(2)].into());
        backend_mt.flush();
        assert_eq!(
            ran(&log_mt),
            on(&[("commands 1", true), ("commands 2", false)])
        );

        // Explicit `Some(false)` latches non-multithreaded mode and retires to direct on plugins.
        mt.set(Some(false));
        assert_eq!(forced_multithreading(), Some(false));
        let log_direct = Log::default();
        let backend_direct = Backend::default();
        assert!(!backend_direct.multithreaded());
        backend_direct.submit(vec![plugin_event(), Command::ColorSpace(1)].into());
        assert!(backend_direct.is_direct());
        backend_direct.install(Recorder(Arc::clone(&log_direct)));
        backend_direct.submit(vec![Command::ColorSpace(2)].into());
        backend_direct.flush();
        assert_eq!(
            ran(&log_direct),
            on(&[("commands 1", true), ("commands 2", true)])
        );

        // Control: reading `multithreaded()` while unset must not silently latch stale `false`.
        mt.set(None);
        assert_eq!(forced_multithreading(), None);
        let backend_late = Backend::<Recorder>::default();
        backend_late.submit(vec![Command::ColorSpace(1)].into());
        assert!(!backend_late.multithreaded());
        mt.set(Some(true));
        assert!(backend_late.multithreaded());

        // Control: once `go_direct()` commits to direct mode, a later forced-MT write does not
        // flip that already-direct backend to `true`.
        mt.set(None);
        let backend_committed_direct = Backend::<Recorder>::default();
        backend_committed_direct.go_direct();
        mt.set(Some(true));
        assert!(!backend_committed_direct.multithreaded());
    }

    /// Multithreaded rendering: plugin events run on the render thread with the batches around
    /// them, in order, and neither a native pointer nor a plugin context moves rendering to the
    /// caller (a native pointer runs on the caller after what was queued).
    #[test]
    fn multithreaded_rendering_keeps_plugin_work_on_the_render_thread() {
        let log = Log::default();
        let backend = Backend::default();
        backend.multithreaded.set(true).unwrap();
        backend.install(Recorder(Arc::clone(&log)));
        backend.submit(vec![Command::ColorSpace(1)].into());
        backend.submit(vec![plugin_event(), Command::ColorSpace(2)].into());
        backend.upload(Upload::ReleaseMesh(1));
        let mut seen = Vec::new();
        // On OpenGL Core the plugin context goes through gl_interop::with.
        let pending = crate::gl_interop::PENDING_TESTS
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        backend.plugin_context(&mut || seen = ran(&log));
        drop(pending);
        assert_eq!(
            seen,
            on(&[
                ("commands 1", false),
                ("commands 2", false),
                ("upload", false)
            ])
        );
        assert_eq!(
            backend.lend(|r| r.execute(vec![Command::ColorSpace(3)].into())),
            Some(())
        );
        backend.submit(vec![Command::ColorSpace(4)].into());
        backend.flush();
        assert_eq!(
            ran(&log),
            on(&[
                ("commands 1", false),
                ("commands 2", false),
                ("upload", false),
                ("commands 3", true),
                ("commands 4", false),
            ])
        );
    }

    /// Raw command streams decode on the render thread in strict FIFO order alongside uploads and
    /// pre-parsed batches whenever the render worker is active (including default non-forced-MT
    /// mode), and fall back to synchronous parsing before worker install or in direct mode.
    #[test]
    fn submit_raw_decodes_on_render_thread_in_fifo_order() {
        let log = Log::default();
        let backend = Backend::default();
        // Before worker installation, submit_raw declines so caller parses synchronously.
        let raw_cs1: [u8; 5] = [19, 1, 0, 0, 0]; // ColorSpace(1)
        let raw_cs2_end: [u8; 6] = [19, 2, 0, 0, 0, 2]; // ColorSpace(2), EndFrame
        assert!(!backend.submit_raw(&raw_cs1, 0));

        // Default mode (without `-force-gfx-mt` / `multithreaded`) still decodes on the render
        // thread as long as rendering has not switched to direct mode.
        backend.install(Recorder(Arc::clone(&log)));
        assert!(backend.submit_raw(&raw_cs1, 0));
        backend.upload(Upload::ReleaseMesh(1));
        assert!(backend.submit_raw(&raw_cs2_end, 1));
        backend.submit(vec![Command::ColorSpace(3)].into());
        backend.flush();
        assert_eq!(
            backend
                .submitted_gpu_frames
                .load(std::sync::atomic::Ordering::Acquire),
            1
        );
        assert_eq!(
            ran(&log),
            on(&[
                ("commands 1", false),
                ("upload", false),
                ("commands 2", false),
                ("commands 3", false),
            ])
        );

        // Once direct mode is active, submit_raw declines.
        backend.go_direct();
        assert!(!backend.submit_raw(&raw_cs1, 0));
    }

    /// Without any plugin work everything stays on the render thread.
    #[test]
    fn without_plugins_rendering_stays_on_the_render_thread() {
        let (backend, log) = recording();
        backend.upload(Upload::ReleaseMesh(1));
        backend.submit(vec![Command::ColorSpace(1)].into());
        backend.flush();
        assert_eq!(ran(&log), on(&[("upload", false), ("commands 1", false)]));
    }

    /// A lent renderer runs the caller's work on the calling thread, after everything queued
    /// before it ran on the render thread, and goes back to the render thread afterwards.
    #[test]
    fn a_lent_renderer_runs_on_the_caller_after_what_was_queued() {
        let log = Arc::new(Mutex::new(Vec::new()));
        let worker = Worker::spawn(Recorder(Arc::clone(&log)), None);
        assert!(
            worker
                .queue
                .push(RenderMsg::Upload(Upload::ReleaseMesh(1)))
                .is_ok()
        );
        assert!(
            worker
                .queue
                .push_commands(vec![Command::ColorSpace(1)].into(), 0)
                .is_ok()
        );
        let caller = std::thread::current().id();
        worker
            .with_renderer_on_caller(|r| r.execute(vec![Command::ColorSpace(2)].into()))
            .unwrap();
        assert!(
            worker
                .queue
                .push_commands(vec![Command::ColorSpace(3)].into(), 0)
                .is_ok()
        );
        assert!(worker.flush());
        let log = log.lock().unwrap().clone();
        let names: Vec<&str> = log.iter().map(|(name, _)| name.as_str()).collect();
        assert_eq!(names, ["upload", "commands 1", "commands 2", "commands 3"]);
        assert_ne!(log[0].1, caller);
        assert_eq!(log[2].1, caller);
        assert_eq!(log[3].1, log[0].1);
        worker.shutdown();
    }

    /// `go_direct()` retires and joins the background render worker, moving renderer ownership
    /// into `direct_renderer` so subsequent uploads, commands, calls, lends, and flushes execute
    /// directly on the caller without a background worker thread.
    #[test]
    fn go_direct_retires_worker_and_executes_directly() {
        let (backend, log) = recording();
        assert!(backend.worker().is_some());
        backend.upload(Upload::ReleaseMesh(1));
        backend.submit(vec![Command::ColorSpace(1)].into());

        backend.go_direct();
        // Worker thread is retired and direct_renderer holds the owned renderer.
        assert!(backend.is_direct_active());
        assert!(backend.worker().is_none());
        assert!(backend.direct_renderer.lock().unwrap().is_some());

        // Subsequent operations execute directly on the calling thread in order.
        backend.upload(Upload::ReleaseMesh(2));
        backend.submit(vec![Command::ColorSpace(2)].into());
        assert_eq!(
            backend.call(|r| {
                r.execute(vec![Command::ColorSpace(3)].into());
                42
            }),
            Some(42)
        );
        assert_eq!(
            backend.call_if_up(|r| r.shader_warmup(ShaderWarmupRequest::default())),
            Ok(Ok("{}".to_string()))
        );
        assert_eq!(
            backend.lend(|r| {
                r.execute(vec![Command::ColorSpace(4)].into());
                99
            }),
            Some(99)
        );
        backend.flush();

        assert_eq!(
            ran(&log),
            on(&[
                ("upload", false),
                ("commands 1", false),
                ("upload", true),
                ("commands 2", true),
                ("commands 3", true),
                ("warmup", true),
                ("commands 4", true),
            ])
        );
    }

    /// Calling `go_direct()` before `install()` skips spawning a worker thread altogether and
    /// installs the renderer straight into `direct_renderer`.
    #[test]
    fn go_direct_before_install_skips_worker_spawn() {
        let log = Log::default();
        let backend = Backend::default();
        backend.go_direct();
        assert!(backend.is_direct());
        assert!(!backend.is_direct_active());
        backend.upload(Upload::ReleaseMesh(1));
        backend.install(Recorder(Arc::clone(&log)));
        assert!(backend.is_direct_active());
        assert!(backend.worker().is_none());
        assert!(backend.direct_renderer.lock().unwrap().is_some());
        backend.submit(vec![Command::ColorSpace(1)].into());
        assert_eq!(ran(&log), on(&[("upload", true), ("commands 1", true)]));
    }

    /// A panic on the render thread stops the process (it would otherwise go on without
    /// rendering). Run as a child process that must die.
    #[test]
    fn a_render_thread_panic_aborts_the_process() {
        const CHILD: &str = "UNBOUND_RENDER_PANIC_CHILD";
        if std::env::var_os(CHILD).is_some() {
            let worker = Worker::spawn(Recorder(Arc::new(Mutex::new(Vec::new()))), None);
            let _ = worker
                .queue
                .push_commands(vec![Command::ColorSpace(99)].into(), 0);
            worker.flush();
            // Not reached: the process aborts before the flush returns.
            std::process::exit(0);
        }
        let status = std::process::Command::new(std::env::current_exe().unwrap())
            .args([
                "--exact",
                "backend::tests::a_render_thread_panic_aborts_the_process",
                "--nocapture",
            ])
            .env(CHILD, "1")
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .status()
            .unwrap();
        assert!(
            !status.success(),
            "the child process went on after the panic"
        );
        #[cfg(unix)]
        {
            use std::os::unix::process::ExitStatusExt;
            assert_eq!(status.signal(), Some(6), "{status:?}");
        }
    }

    struct FlushCountingRenderer(Arc<std::sync::atomic::AtomicUsize>);

    impl Rendering for FlushCountingRenderer {
        fn apply(&mut self, _upload: Upload) {}
        fn execute(&mut self, _commands: CommandBatch) {}
        fn flush_upload_staging(&mut self) {
            self.0.fetch_add(1, std::sync::atomic::Ordering::AcqRel);
        }
        fn shader_warmup(&mut self, _request: ShaderWarmupRequest) -> Result<String, String> {
            Ok("{}".into())
        }
    }

    fn dummy_texture_upload(
        id: u64,
        width: i32,
        height: i32,
        mip_count: i32,
        data_len: usize,
    ) -> Upload {
        Upload::UploadTexture(
            id,
            owned::Texture {
                width,
                height,
                mip_count,
                layers: 1,
                data: vec![1u8; data_len],
                ..Default::default()
            },
        )
    }

    #[test]
    fn upload_staging_bytes_estimates_compressed_expansion_and_mips() {
        // 2048x2048 compressed texture (small compressed payload) expands to 16 MiB base + ~5.33 MiB mips.
        let compressed = dummy_texture_upload(1, 2048, 2048, 12, 1024 * 1024);
        let expected_rgba = 2048 * 2048 * 4;
        assert_eq!(
            upload_staging_bytes(&compressed),
            expected_rgba + expected_rgba / 3
        );
        // Render targets and release commands stage zero upload bytes.
        let rt = Upload::UploadTexture(
            2,
            owned::Texture {
                width: 2048,
                height: 2048,
                render_target: true,
                ..Default::default()
            },
        );
        assert_eq!(upload_staging_bytes(&rt), 0);
        assert_eq!(upload_staging_bytes(&Upload::ReleaseTexture(2)), 0);
    }

    #[test]
    fn upload_staging_flushes_at_threshold_and_resets_on_end_frame() {
        use std::sync::atomic::{AtomicUsize, Ordering};

        // 1) Queued pre-install uploads > 64 MiB flush mid-install and once more at end of install.
        let flushes = Arc::new(AtomicUsize::new(0));
        let backend = Backend::default();
        // Each 2048x2048x1 mip=1 texture stages 16 MiB; 5 textures = 80 MiB (1 mid-flush at 64 + 1 tail flush at 16).
        for id in 1..=5 {
            backend.upload(dummy_texture_upload(id, 2048, 2048, 1, 16));
        }
        backend.install(FlushCountingRenderer(Arc::clone(&flushes)));
        assert_eq!(flushes.load(Ordering::Acquire), 2);

        // 2) Control: 3 textures (48 MiB) -> EndFrame resets accumulator -> 3 more textures (48 MiB)
        // must trigger zero mid-stream staging flushes.
        flushes.store(0, Ordering::Release);
        for id in 10..13 {
            backend.upload(dummy_texture_upload(id, 2048, 2048, 1, 16));
        }
        backend.submit(vec![Command::EndFrame].into());
        for id in 13..16 {
            backend.upload(dummy_texture_upload(id, 2048, 2048, 1, 16));
        }
        backend.flush();
        assert_eq!(flushes.load(Ordering::Acquire), 0);

        // 3) 4 textures (64 MiB) without an intervening EndFrame triggers a worker staging flush,
        // even when `backend.flush()` runs between uploads (a no-op flush_deferred must not clear
        // the staging accumulator).
        for id in 20..22 {
            backend.upload(dummy_texture_upload(id, 2048, 2048, 1, 16));
        }
        backend.flush();
        for id in 22..24 {
            backend.upload(dummy_texture_upload(id, 2048, 2048, 1, 16));
        }
        backend.flush();
        assert_eq!(flushes.load(Ordering::Acquire), 1);

        // 4) Direct mode applies the same budget and resets on EndFrame.
        backend.go_direct();
        flushes.store(0, Ordering::Release);
        for id in 30..33 {
            backend.upload(dummy_texture_upload(id, 2048, 2048, 1, 16));
        }
        backend.submit(vec![Command::EndFrame].into());
        for id in 33..36 {
            backend.upload(dummy_texture_upload(id, 2048, 2048, 1, 16));
        }
        assert_eq!(flushes.load(Ordering::Acquire), 0);
        backend.upload(dummy_texture_upload(36, 2048, 2048, 1, 16));
        assert_eq!(flushes.load(Ordering::Acquire), 1);
    }

    #[test]
    fn gpu_backend_invalidate_shaders_reloads_pending_resolver() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-gpu-backend-shader-reload-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();

        let backend = GpuBackend::with_shader_roots(vec![dir.clone()]);
        let before: serde_json::Value =
            serde_json::from_str(&backend.shader_passes("Tests/BackendHot").unwrap()).unwrap();
        assert_eq!(before["found"], false);
        assert_eq!(before["known"], false);

        std::fs::write(
            dir.join("BackendHot.shader"),
            r#"Shader "Tests/BackendHot" { SubShader { Pass { Name "HOT" } } }"#,
        )
        .unwrap();
        backend.invalidate_shaders();

        let after: serde_json::Value =
            serde_json::from_str(&backend.shader_passes("Tests/BackendHot").unwrap()).unwrap();
        assert_eq!(after["found"], true);
        assert_eq!(after["known"], true);
        assert_eq!(after["passes"][0]["name"], "HOT");

        let _ = std::fs::remove_dir_all(&dir);
    }
}
