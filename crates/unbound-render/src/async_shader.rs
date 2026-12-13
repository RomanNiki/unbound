//! Background asynchronous shader variant and graphics pipeline compiler.
//!
//! When enabled (interactive Editor GUI by default, or `UNBOUND_ASYNC_SHADERS=1`), cold graphics
//! shader variants and `wgpu::RenderPipeline` objects are compiled on a lazily-spawned bounded
//! background worker pool while the render thread draws a pre-compiled solid cyan (`#00FFFF`)
//! placeholder. Once compilation finishes, the render thread drains completed results
//! non-blockingly at the next frame boundary and swaps in the real program and pipeline with zero
//! allocations on the steady-state hit path.
//!
//! Headless runs, parity probes, scripted captures, standalone `unbound run`, compute dispatches,
//! `Graphics.Blit` / procedural draws, and explicit shader warm-up always compile synchronously.

use crate::compiled::{Depthless, build_render_pipeline_for_program};
#[cfg(feature = "runtime-shader-compile")]
use crate::compiled::{ProgramGpu, build_program_gpu};
use crate::pipelines::PipelineKey;
use crate::vulkan_pipeline_cache::VulkanPipelineCache;
use rustc_hash::FxHashSet as HashSet;
use std::sync::{
    Arc, Mutex,
    atomic::{AtomicBool, Ordering},
    mpsc,
};
use std::thread::JoinHandle;
use unbound_shaders::{Compiled, Program, Uniform, UniformBinding};

pub use crate::async_shader_config::{
    add_pending, effective_enabled, env_override, pending_count, session_allows_async,
    set_session_allows_async, set_user_enabled, sub_pending, user_enabled,
};

/// Built-in pure-WGSL cyan (`#00FFFF`) async-compilation placeholder shader.
///
/// Transforms mesh vertex positions (`@location(0) vec3<f32>`) by `unity_ObjectToWorld` and
/// `unity_MatrixVP`, writing solid cyan to `@location(0)`. Because it has zero HLSL/include
/// dependencies and uses only `VERTEX_STREAM_POS`, it compiles once in < 1 ms and pairs safely
/// with any float/unorm/srgb/MRT/MSAA/depth-only target configuration via `create_pipeline`.
pub(crate) const CYAN_PLACEHOLDER_SHADER_NAME: &str = "Hidden/UnboundAsyncCompilePlaceholder";
pub(crate) const CYAN_PLACEHOLDER_WGSL_ZERO_TO_ONE: &str = r#"
struct PlaceholderUniforms {
    unity_ObjectToWorld: mat4x4<f32>,
    unity_MatrixVP: mat4x4<f32>,
};

@group(0) @binding(0) var<uniform> u: PlaceholderUniforms;

@vertex
fn vs_main(@location(0) pos: vec3<f32>) -> @builtin(position) vec4<f32> {
    let world = u.unity_ObjectToWorld * vec4<f32>(pos, 1.0);
    return u.unity_MatrixVP * world;
}

@fragment
fn fs_main() -> @location(0) vec4<f32> {
    return vec4<f32>(0.0, 1.0, 1.0, 1.0);
}
"#;

/// OpenGL Core clip-space variant (`!clip_depth_zero_to_one`): matches `fit::ClipSpace::OpenGl`
/// (`y = -y`, `z = z * 0.5 + w * 0.5`) since `DeviceConventions::gpu_projection` leaves OpenGL
/// projection matrices in `[-w, w]` depth with unflipped Y.
pub(crate) const CYAN_PLACEHOLDER_WGSL_OPENGL: &str = r#"
struct PlaceholderUniforms {
    unity_ObjectToWorld: mat4x4<f32>,
    unity_MatrixVP: mat4x4<f32>,
};

@group(0) @binding(0) var<uniform> u: PlaceholderUniforms;

@vertex
fn vs_main(@location(0) pos: vec3<f32>) -> @builtin(position) vec4<f32> {
    let world = u.unity_ObjectToWorld * vec4<f32>(pos, 1.0);
    let clip = u.unity_MatrixVP * world;
    return vec4<f32>(clip.x, -clip.y, clip.z * 0.5 + clip.w * 0.5, clip.w);
}

@fragment
fn fs_main() -> @location(0) vec4<f32> {
    return vec4<f32>(0.0, 1.0, 1.0, 1.0);
}
"#;

/// Constructs the `Compiled` metadata for the built-in cyan placeholder shader.
pub(crate) fn cyan_placeholder_compiled(clip_depth_zero_to_one: bool) -> Compiled {
    let wgsl = if clip_depth_zero_to_one {
        CYAN_PLACEHOLDER_WGSL_ZERO_TO_ONE
    } else {
        CYAN_PLACEHOLDER_WGSL_OPENGL
    };
    Compiled {
        vertex: wgsl.to_string(),
        fragment: wgsl.to_string(),
        vertex_entry: "vs_main".to_string(),
        fragment_entry: "fs_main".to_string(),
        uniforms: vec![
            Uniform {
                name: "unity_ObjectToWorld".into(),
                offset: 0,
                rows: 4,
                columns: 4,
                count: 1,
                stride: 0,
                scalar: unbound_shaders::Scalar::Float,
                unread: false,
            },
            Uniform {
                name: "unity_MatrixVP".into(),
                offset: 64,
                rows: 4,
                columns: 4,
                count: 1,
                stride: 0,
                scalar: unbound_shaders::Scalar::Float,
                unread: false,
            },
        ],
        uniform_size: 128,
        uniform_bindings: vec![UniformBinding {
            offset: 0,
            size: 128,
        }],
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        blocks: Vec::new(),
        textures: Vec::new(),
        texture_dims: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        main_texture: false,
        vertex_inputs: true,
        extra_vertex_inputs: false,
        framebuffer_fetch: 0,
        keywords: Vec::new(),
        native_stages: None,
        native_fragment_outputs: 1,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    }
}

/// Compact deduplication key for a graphics shader variant compilation request.
///
/// Stores the precomputed 128-bit BLAKE3 `program_hash` instead of cloning and re-hashing
/// multi-kilobyte HLSL `Program::source` strings on every pending draw or cache entry.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct VariantKey {
    pub program_hash: [u8; 16],
    pub keywords: Vec<String>,
    pub linear: bool,
    pub uav_formats: Vec<(u32, String)>,
}

impl VariantKey {
    pub fn from_hash(
        program_hash: [u8; 16],
        keywords: &[String],
        linear: bool,
        uav_texture_formats: &[(u32, String)],
    ) -> Self {
        let mut sorted_keywords = keywords.to_vec();
        sorted_keywords.sort_unstable();
        sorted_keywords.dedup();
        let mut uav_formats = uav_texture_formats.to_vec();
        uav_formats.sort_unstable();
        Self {
            program_hash,
            keywords: sorted_keywords,
            linear,
            uav_formats,
        }
    }

    pub fn new(
        source: &Program,
        keywords: &[String],
        linear: bool,
        uav_texture_formats: &[(u32, String)],
    ) -> Self {
        Self::from_hash(source.content_hash(), keywords, linear, uav_texture_formats)
    }
}

/// Result of a non-blocking variant lookup when asynchronous compilation is enabled.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum VariantLookup {
    /// Variant is already compiled and installed at the given program ID.
    Ready(u32),
    /// Variant is currently compiling on a background worker thread; draw cyan placeholder.
    Pending,
    /// Variant failed to compile or cannot be bound on this device; draw error shader.
    Failed,
}

/// Result of a non-blocking pipeline lookup when asynchronous compilation is enabled.
pub enum PipelineLookup {
    /// Pipeline is already compiled and cached.
    Ready(wgpu::RenderPipeline),
    /// Pipeline is currently compiling on a background worker thread; draw cyan placeholder.
    Pending,
    /// Pipeline cannot be created for this target configuration (e.g. scalar output mismatch).
    Failed(String),
}

#[cfg(feature = "runtime-shader-compile")]
pub(crate) struct VariantJob {
    pub key: VariantKey,
    pub source: Program,
    pub shader: String,
    pub device: wgpu::Device,
    pub main_texture_layout: wgpu::BindGroupLayout,
    pub initial_pipeline_key: Option<PipelineKey>,
    pub pipeline_cache: Option<Arc<VulkanPipelineCache>>,
    pub create_gpu_on_worker: bool,
}

pub(crate) struct PipelineJob {
    pub id: u32,
    pub key: PipelineKey,
    pub shader: String,
    pub device: wgpu::Device,
    pub layout: wgpu::PipelineLayout,
    pub vertex: wgpu::ShaderModule,
    pub fragment: wgpu::ShaderModule,
    pub program: Arc<Compiled>,
    pub vertex_stream_mask: u8,
    pub native_stages: Option<wgpu::NativeGraphicsStages>,
    pub existing_depthless: Option<Result<Depthless, String>>,
    pub pipeline_cache: Option<Arc<VulkanPipelineCache>>,
}

pub(crate) enum AsyncJob {
    #[cfg(feature = "runtime-shader-compile")]
    Variant(Box<VariantJob>),
    Pipeline(Box<PipelineJob>),
}

pub(crate) enum AsyncResult {
    /// Variant HLSL->WGSL + GPU shader modules (+ optional initial RenderPipeline) completed on worker.
    #[cfg(feature = "runtime-shader-compile")]
    VariantGpuReady {
        key: VariantKey,
        gpu: Box<ProgramGpu>,
    },
    /// Variant HLSL->WGSL completed on worker, awaiting main-thread GL shader module creation.
    #[cfg(feature = "runtime-shader-compile")]
    VariantCompiled {
        key: VariantKey,
        shader: String,
        program: Arc<Compiled>,
        device: wgpu::Device,
        main_texture_layout: wgpu::BindGroupLayout,
    },
    /// Variant failed to compile or exceeded device binding limits.
    #[cfg(feature = "runtime-shader-compile")]
    VariantFailed {
        key: VariantKey,
        shader: String,
        reason: String,
    },
    /// Graphics `RenderPipeline` completed on worker for an existing `ProgramGpu`.
    PipelineReady {
        id: u32,
        key: PipelineKey,
        pipeline: wgpu::RenderPipeline,
        depthless: Option<Result<Depthless, String>>,
    },
    /// Graphics `RenderPipeline` failed for an existing `ProgramGpu` (e.g. output scalar mismatch).
    PipelineFailed {
        id: u32,
        key: PipelineKey,
        reason: String,
        depthless: Option<Result<Depthless, String>>,
    },
    /// Job was cancelled during shutdown before running.
    Cancelled,
}

/// Bounded background worker pool for asynchronous shader & pipeline compilation.
///
/// Workers are spawned lazily on the first submitted job, so synchronous / headless / mobile runs
/// incur zero thread-creation overhead. Dropping the pool cancels queued jobs, closes the job
/// channel, joins all workers cleanly, and releases any remaining pending telemetry count.
pub(crate) struct AsyncShaderPool {
    #[cfg(feature = "runtime-shader-compile")]
    shader_settings: Option<unbound_shaders::Settings>,
    /// Optional per-instance override used by unit tests to isolate async behavior from global state.
    enabled_override: Option<Arc<AtomicBool>>,
    /// Optional per-job delay injected only in unit tests to deterministically observe `Pending`.
    #[cfg(test)]
    test_delay_ms: std::sync::atomic::AtomicU64,
    cancelled: Arc<AtomicBool>,
    job_tx: Option<mpsc::Sender<AsyncJob>>,
    result_tx: mpsc::Sender<AsyncResult>,
    result_rx: mpsc::Receiver<AsyncResult>,
    workers: Vec<JoinHandle<()>>,
    in_flight_variants: HashSet<VariantKey>,
    in_flight_pipelines: HashSet<(u32, PipelineKey)>,
    /// Number of in-flight jobs contributed by this pool to the global `pending_count()`.
    local_pending: u32,
}

impl AsyncShaderPool {
    pub(crate) fn new(
        #[cfg(feature = "runtime-shader-compile")] shader_settings: Option<
            unbound_shaders::Settings,
        >,
    ) -> Self {
        let (result_tx, result_rx) = mpsc::channel();
        Self {
            #[cfg(feature = "runtime-shader-compile")]
            shader_settings,
            enabled_override: None,
            #[cfg(test)]
            test_delay_ms: std::sync::atomic::AtomicU64::new(0),
            cancelled: Arc::new(AtomicBool::new(false)),
            job_tx: None,
            result_tx,
            result_rx,
            workers: Vec::new(),
            in_flight_variants: HashSet::default(),
            in_flight_pipelines: HashSet::default(),
            local_pending: 0,
        }
    }

    /// Attaches a per-instance atomic toggle (used in tests for deterministic isolation).
    pub(crate) fn set_enabled_override(&mut self, toggle: Option<Arc<AtomicBool>>) {
        self.enabled_override = toggle;
    }

    #[cfg(test)]
    pub(crate) fn set_test_delay_ms(&self, ms: u64) {
        self.test_delay_ms.store(ms, Ordering::Release);
    }

    #[inline]
    pub(crate) fn is_enabled(&self) -> bool {
        match &self.enabled_override {
            Some(toggle) => toggle.load(Ordering::Acquire),
            None => effective_enabled(),
        }
    }

    #[inline]
    pub(crate) fn has_in_flight(&self) -> bool {
        self.local_pending > 0
    }

    #[inline]
    pub(crate) fn in_flight_count(&self) -> u32 {
        self.local_pending
    }

    #[inline]
    pub(crate) fn is_variant_in_flight(&self, key: &VariantKey) -> bool {
        self.in_flight_variants.contains(key)
    }

    #[inline]
    pub(crate) fn is_pipeline_in_flight(&self, id: u32, key: &PipelineKey) -> bool {
        self.in_flight_pipelines.contains(&(id, *key))
    }

    fn worker_count() -> usize {
        let cores = std::thread::available_parallelism()
            .map(std::num::NonZeroUsize::get)
            .unwrap_or(4);
        cores.saturating_sub(2).clamp(2, 4)
    }

    fn ensure_workers(&mut self) -> &mpsc::Sender<AsyncJob> {
        if self.job_tx.is_none() {
            let (job_tx, job_rx) = mpsc::channel::<AsyncJob>();
            let shared_rx = Arc::new(Mutex::new(job_rx));
            let count = Self::worker_count();
            self.workers.reserve(count);
            for idx in 0..count {
                let rx = Arc::clone(&shared_rx);
                let result_tx = self.result_tx.clone();
                let cancelled = Arc::clone(&self.cancelled);
                #[cfg(feature = "runtime-shader-compile")]
                let settings = self.shader_settings.clone();
                #[cfg(test)]
                let delay_ms = self.test_delay_ms.load(Ordering::Acquire);
                let handle = std::thread::Builder::new()
                    .name(format!("unbound-shader-{idx}"))
                    .spawn(move || {
                        worker_loop(
                            rx,
                            result_tx,
                            cancelled,
                            #[cfg(feature = "runtime-shader-compile")]
                            settings,
                            #[cfg(test)]
                            delay_ms,
                        );
                    })
                    .expect("spawning async shader worker thread");
                self.workers.push(handle);
            }
            self.job_tx = Some(job_tx);
        }
        self.job_tx.as_ref().expect("workers initialized")
    }

    /// Enqueues a variant compilation job if not already in flight. Returns `true` if newly queued.
    #[cfg(feature = "runtime-shader-compile")]
    pub(crate) fn enqueue_variant(&mut self, job: VariantJob) -> bool {
        if !self.in_flight_variants.insert(job.key.clone()) {
            return false;
        }
        let tx = self.ensure_workers().clone();
        if let Err(mpsc::SendError(AsyncJob::Variant(returned))) =
            tx.send(AsyncJob::Variant(Box::new(job)))
        {
            self.in_flight_variants.remove(&returned.key);
            return false;
        }
        self.local_pending = self.local_pending.saturating_add(1);
        add_pending(1);
        true
    }

    /// Enqueues a pipeline compilation job if not already in flight. Returns `true` if newly queued.
    pub(crate) fn enqueue_pipeline(&mut self, job: PipelineJob) -> bool {
        let flight_key = (job.id, job.key);
        if !self.in_flight_pipelines.insert(flight_key) {
            return false;
        }
        let tx = self.ensure_workers().clone();
        if tx.send(AsyncJob::Pipeline(Box::new(job))).is_err() {
            self.in_flight_pipelines.remove(&flight_key);
            return false;
        }
        self.local_pending = self.local_pending.saturating_add(1);
        add_pending(1);
        true
    }

    /// Drains all completed background jobs non-blockingly, invoking `on_result` for each one.
    pub(crate) fn drain(&mut self, mut on_result: impl FnMut(AsyncResult)) -> usize {
        if self.local_pending == 0 {
            return 0;
        }
        let mut drained = 0usize;
        while let Ok(res) = self.result_rx.try_recv() {
            match &res {
                #[cfg(feature = "runtime-shader-compile")]
                AsyncResult::VariantGpuReady { key, .. }
                | AsyncResult::VariantCompiled { key, .. }
                | AsyncResult::VariantFailed { key, .. } => {
                    self.in_flight_variants.remove(key);
                }
                AsyncResult::PipelineReady { id, key, .. }
                | AsyncResult::PipelineFailed { id, key, .. } => {
                    self.in_flight_pipelines.remove(&(*id, *key));
                }
                AsyncResult::Cancelled => {}
            }
            if self.local_pending > 0 {
                self.local_pending -= 1;
                sub_pending(1);
            }
            on_result(res);
            drained += 1;
        }
        drained
    }

    /// Drops the job sender and joins all background worker threads cleanly.
    pub(crate) fn shutdown(&mut self) {
        self.cancelled.store(true, Ordering::Release);
        self.job_tx.take();
        for handle in self.workers.drain(..) {
            let _ = handle.join();
        }
        // Drain any remaining unread results and release telemetry count cleanly.
        while self.result_rx.try_recv().is_ok() {}
        if self.local_pending > 0 {
            sub_pending(self.local_pending);
            self.local_pending = 0;
        }
        self.in_flight_variants.clear();
        self.in_flight_pipelines.clear();
    }

    /// Cancels and joins any running background compiler workers, discards stale results, and
    /// resets channels so subsequent async compilations spawn fresh workers with clean include
    /// and program caches.
    pub(crate) fn reset_for_shader_reload(&mut self) {
        self.shutdown();
        let (result_tx, result_rx) = mpsc::channel();
        self.cancelled = Arc::new(AtomicBool::new(false));
        self.result_tx = result_tx;
        self.result_rx = result_rx;
    }
}

impl Drop for AsyncShaderPool {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn worker_loop(
    rx: Arc<Mutex<mpsc::Receiver<AsyncJob>>>,
    result_tx: mpsc::Sender<AsyncResult>,
    cancelled: Arc<AtomicBool>,
    #[cfg(feature = "runtime-shader-compile")] settings: Option<unbound_shaders::Settings>,
    #[cfg(test)] delay_ms: u64,
) {
    #[cfg(feature = "runtime-shader-compile")]
    let mut compiler: Option<unbound_shaders::ShaderCompiler> = None;
    #[cfg(feature = "runtime-shader-compile")]
    let mut compiler_init_attempted = false;

    loop {
        let job = {
            let guard = match rx.lock() {
                Ok(g) => g,
                Err(_) => break,
            };
            match guard.recv() {
                Ok(j) => j,
                Err(_) => break,
            }
        };
        if cancelled.load(Ordering::Acquire) {
            let _ = result_tx.send(AsyncResult::Cancelled);
            continue;
        }
        #[cfg(test)]
        if delay_ms > 0 {
            std::thread::sleep(std::time::Duration::from_millis(delay_ms));
            if cancelled.load(Ordering::Acquire) {
                let _ = result_tx.send(AsyncResult::Cancelled);
                continue;
            }
        }
        let result = match job {
            #[cfg(feature = "runtime-shader-compile")]
            AsyncJob::Variant(job) => {
                let panic_key = job.key.clone();
                let panic_shader = job.shader.clone();
                match std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    run_variant_job(
                        *job,
                        &cancelled,
                        &settings,
                        &mut compiler,
                        &mut compiler_init_attempted,
                    )
                })) {
                    Ok(res) => res,
                    Err(payload) => {
                        let msg = panic_message(payload.as_ref());
                        tracing::error!(
                            "async shader worker panicked compiling `{panic_shader}`: {msg}"
                        );
                        AsyncResult::VariantFailed {
                            key: panic_key,
                            shader: panic_shader,
                            reason: format!("async shader worker panicked: {msg}"),
                        }
                    }
                }
            }
            AsyncJob::Pipeline(job) => {
                let panic_id = job.id;
                let panic_key = job.key;
                let panic_shader = job.shader.clone();
                match std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    run_pipeline_job(*job, &cancelled)
                })) {
                    Ok(res) => res,
                    Err(payload) => {
                        let msg = panic_message(payload.as_ref());
                        tracing::error!(
                            "async pipeline worker panicked building `{panic_shader}`: {msg}"
                        );
                        AsyncResult::PipelineFailed {
                            id: panic_id,
                            key: panic_key,
                            reason: format!("async pipeline worker panicked: {msg}"),
                            depthless: None,
                        }
                    }
                }
            }
        };
        if result_tx.send(result).is_err() {
            break;
        }
    }
}

fn panic_message(payload: &(dyn std::any::Any + Send)) -> &str {
    if let Some(s) = payload.downcast_ref::<&str>() {
        s
    } else if let Some(s) = payload.downcast_ref::<String>() {
        s.as_str()
    } else {
        "unknown panic"
    }
}

#[cfg(feature = "runtime-shader-compile")]
fn run_variant_job(
    job: VariantJob,
    cancelled: &AtomicBool,
    settings: &Option<unbound_shaders::Settings>,
    compiler: &mut Option<unbound_shaders::ShaderCompiler>,
    compiler_init_attempted: &mut bool,
) -> AsyncResult {
    {
        if !*compiler_init_attempted {
            *compiler_init_attempted = true;
            if let Some(s) = settings.clone() {
                match unbound_shaders::ShaderCompiler::new(s) {
                    Ok(c) => *compiler = Some(c),
                    Err(e) => {
                        tracing::warn!("async shader worker failed to start compiler: {e:#}");
                    }
                }
            }
        }
        let Some(c) = compiler.as_mut() else {
            return AsyncResult::VariantFailed {
                key: job.key,
                shader: job.shader,
                reason: "shader compiler is unavailable".into(),
            };
        };
        let program = match c.compile_with_uav_formats(
            &job.source,
            &job.key.keywords,
            job.key.linear,
            &job.key.uav_formats,
        ) {
            Ok(p) => p,
            Err(e) => {
                return AsyncResult::VariantFailed {
                    key: job.key,
                    shader: job.shader,
                    reason: format!("{e:#}"),
                };
            }
        };
        if cancelled.load(Ordering::Acquire) {
            return AsyncResult::Cancelled;
        }
        if !job.create_gpu_on_worker {
            return AsyncResult::VariantCompiled {
                key: job.key,
                shader: job.shader,
                program,
                device: job.device,
                main_texture_layout: job.main_texture_layout,
            };
        }
        let mut native_placeholder = None;
        let mut gpu = match build_program_gpu(
            &job.device,
            &job.shader,
            program,
            job.key.linear,
            &job.main_texture_layout,
            &mut native_placeholder,
        ) {
            Ok(gpu) => gpu,
            Err(reason) => {
                return AsyncResult::VariantFailed {
                    key: job.key,
                    shader: job.shader,
                    reason,
                };
            }
        };
        // Pre-build the initial `RenderPipeline` on the same worker thread so the next frame
        // swaps straight into the compiled pipeline with zero render-thread PSO stall.
        if !cancelled.load(Ordering::Acquire)
            && let Some(pk) = job.initial_pipeline_key
            && let Ok((pipeline, depthless)) = build_render_pipeline_for_program(
                &job.device,
                &gpu.shader,
                &gpu.layout,
                &gpu.vertex,
                &gpu.fragment,
                &gpu.program,
                gpu.vertex_stream_mask,
                gpu.native_stages.as_ref(),
                gpu.depthless.as_ref(),
                pk,
                job.pipeline_cache.as_deref(),
            )
        {
            if let Some(d) = depthless {
                gpu.depthless = Some(d);
            }
            gpu.pipelines.insert(pk, pipeline.clone());
            gpu.last_pipelines[0] = Some((pk, pipeline));
        }
        AsyncResult::VariantGpuReady {
            key: job.key,
            gpu: Box::new(gpu),
        }
    }
}

fn run_pipeline_job(job: PipelineJob, cancelled: &AtomicBool) -> AsyncResult {
    if cancelled.load(Ordering::Acquire) {
        return AsyncResult::Cancelled;
    }
    match build_render_pipeline_for_program(
        &job.device,
        &job.shader,
        &job.layout,
        &job.vertex,
        &job.fragment,
        &job.program,
        job.vertex_stream_mask,
        job.native_stages.as_ref(),
        job.existing_depthless.as_ref(),
        job.key,
        job.pipeline_cache.as_deref(),
    ) {
        Ok((pipeline, depthless)) => AsyncResult::PipelineReady {
            id: job.id,
            key: job.key,
            pipeline,
            depthless,
        },
        Err((reason, depthless)) => AsyncResult::PipelineFailed {
            id: job.id,
            key: job.key,
            reason,
            depthless,
        },
    }
}
