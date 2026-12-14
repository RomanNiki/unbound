//! Parallel batch pre-compilation of cold compute kernels, graphics shader variants, and render
//! pipelines before `UnityRenderer::execute` processes a `CommandBatch`.
//!
//! On cold-cache frames (such as entering Play Mode on a scene with many VFX compute kernels and
//! `DOTS_INSTANCING_ON` / Play-only graphics variants), all cold shaders in the incoming batch
//! otherwise compile serially on one thread. This pass scans the batch with zero heap allocations
//! on warm frames and, whenever at least two unique cold compile/PSO jobs are discovered, compiles
//! them across a bounded scoped thread pool (HLSL -> WGSL, Naga -> backend shader, GPU library,
//! and pipeline state creation) before handing the populated caches back to `execute`.

use super::*;
#[cfg(feature = "runtime-shader-compile")]
use crate::async_shader::VariantKey;
#[cfg(feature = "runtime-shader-compile")]
use crate::compiled::{Depthless, ProgramGpu, PsoBuildInputs};
#[cfg(feature = "runtime-shader-compile")]
use crate::executor::compute::{KernelGpu, KernelKey, KernelLookup};
#[cfg(feature = "runtime-shader-compile")]
use std::sync::atomic::{AtomicUsize, Ordering};
#[cfg(feature = "runtime-shader-compile")]
use unbound_shaders::{Program, ShaderCompiler, compute::ComputeProgram};

/// Copy-only summary of a bound render target sufficient to compute [`PipelineKey`] without
/// allocating `Arc<Target>` or `wgpu::TextureView`s during the pre-compilation scan.
#[cfg(feature = "runtime-shader-compile")]
#[derive(Clone, Copy)]
struct ScanTarget {
    width: u32,
    height: u32,
    format: Option<wgpu::TextureFormat>,
    depth_format: Option<wgpu::TextureFormat>,
    samples: u32,
    screen_like: bool,
    alpha_one: bool,
    any_alpha_one: bool,
    extra_formats: [Option<wgpu::TextureFormat>; 7],
    extra_alpha_one: [bool; 7],
    packed_formats: [wgpu::MetalPackedFormat; 8],
}

#[cfg(feature = "runtime-shader-compile")]
impl ScanTarget {
    fn from_target(t: &Target) -> Self {
        let mut extra_alpha_one = [false; 7];
        for (i, e) in t.extra.iter().enumerate().take(7) {
            extra_alpha_one[i] = e.alpha_one;
        }
        Self {
            width: t.width,
            height: t.height,
            format: t.format,
            depth_format: t.depth_format,
            samples: t.samples,
            screen_like: t.screen_like,
            alpha_one: t.alpha_one,
            any_alpha_one: t.any_alpha_one,
            extra_formats: t.extra_formats(),
            extra_alpha_one,
            packed_formats: t.packed_formats(),
        }
    }
}

#[cfg(feature = "runtime-shader-compile")]
struct VariantPrecompileJob {
    key: VariantKey,
    shader: String,
    source: Program,
    pipeline_keys: Vec<PipelineKey>,
}

#[cfg(feature = "runtime-shader-compile")]
struct PipelinePrecompileJob {
    program_id: u32,
    key: PipelineKey,
    inputs: PsoBuildInputs,
}

#[cfg(feature = "runtime-shader-compile")]
enum PrecompileJob {
    Compute(KernelKey),
    Variant(Box<VariantPrecompileJob>),
    Pipeline(Box<PipelinePrecompileJob>),
}

#[cfg(feature = "runtime-shader-compile")]
type PipelineBuildOutcome = Result<
    (wgpu::RenderPipeline, Option<Result<Depthless, String>>),
    (String, Option<Result<Depthless, String>>),
>;

#[cfg(feature = "runtime-shader-compile")]
enum PrecompileOutcome {
    Compute {
        key: KernelKey,
        result: Result<Arc<KernelGpu>, String>,
    },
    Variant {
        key: VariantKey,
        shader: String,
        result: Result<(ProgramGpu, Vec<(PipelineKey, String)>), String>,
    },
    Pipeline {
        program_id: u32,
        key: PipelineKey,
        result: PipelineBuildOutcome,
    },
}

#[cfg(feature = "runtime-shader-compile")]
struct ScanState<'a> {
    color_space: i32,
    screen_size: (u32, u32),
    in_screen_frame: bool,
    screen_stand_in: u64,
    no_srgb_write: bool,
    gamma_framebuffer_srgb: bool,
    overlay: bool,
    wireframe: bool,
    point_mode: bool,
    invert_culling: bool,
    state_override: Option<commands::StateOverride>,
    depth_bias: [f32; 2],
    uav_textures: [u64; 8],
    view_is_identity: bool,
    target: Option<ScanTarget>,
    kw_set_id: Option<u32>,
    keywords_dirty: bool,
    pass_tags_id: Option<u32>,
    pass_tags: &'a [PropName],
    graphics_stopped: bool,
    // One-shot draw modifiers consumed by the next Command::Draw.
    dots_flip: Option<bool>,
    has_instanced_batch: bool,
    has_mesh_instance: bool,
    has_draw_setup: bool,
    draw_shape: Option<DrawShape>,
    draw_indices_16: bool,
    draw_index_range: Option<(u32, u32)>,
}

impl UnityRenderer {
    /// Pre-compiles cold compute kernels, synchronous graphics shader variants, and render
    /// pipelines referenced by `batch` in parallel before executing the batch.
    #[cfg(not(feature = "runtime-shader-compile"))]
    pub(super) fn precompile_batch(&mut self, _batch: &CommandBatch) {}

    /// Pre-compiles cold compute kernels, synchronous graphics shader variants, and render
    /// pipelines referenced by `batch` in parallel before executing the batch.
    #[cfg(feature = "runtime-shader-compile")]
    pub(super) fn precompile_batch(&mut self, batch: &CommandBatch) {
        if batch.is_empty()
            || self.gpu.is_gles
            || !self.shaders.compiled.worker_gpu_create_allowed()
            || self.shaders.compiled.precompiled().is_some()
            || self.shaders.compiled.worker_settings().is_none()
        {
            return;
        }

        let jobs = self.collect_precompile_jobs(batch);
        if jobs.len() < 2 {
            return;
        }
        let Some(worker_settings) = self.shaders.compiled.worker_settings().cloned() else {
            return;
        };

        let max_workers = std::thread::available_parallelism()
            .map(std::num::NonZeroUsize::get)
            .unwrap_or(4)
            .saturating_sub(2)
            .clamp(2, 4);
        let worker_count = jobs.len().min(max_workers);
        let next_idx = AtomicUsize::new(0);
        let device = self.gpu.device.clone();
        let main_texture_layout = self.shaders.pipelines.texture_layout.clone();
        let pipeline_cache = self.gpu.pipeline_cache.as_deref();

        let worker_fn = || -> Vec<(usize, PrecompileOutcome)> {
            let mut local_compiler: Option<Result<ShaderCompiler, String>> = None;
            let mut local_native_placeholder: Option<wgpu::ShaderModule> = None;
            let mut out = Vec::new();
            loop {
                let idx = next_idx.fetch_add(1, Ordering::Relaxed);
                let Some(job) = jobs.get(idx) else {
                    break;
                };
                let outcome = match job {
                    PrecompileJob::Compute(key) => {
                        let compiler = local_compiler.get_or_insert_with(|| {
                            ShaderCompiler::new(worker_settings.clone())
                                .map_err(|e| format!("{e:#}"))
                        });
                        let result = match compiler {
                            Ok(compiler) => std::fs::read_to_string(&key.file)
                                .map_err(|e| format!("reading {}: {e}", key.file))
                                .and_then(|source| {
                                    let program = ComputeProgram {
                                        file: key.file.clone().into(),
                                        source,
                                    };
                                    compiler
                                        .compile_kernel(
                                            &program,
                                            &key.kernel,
                                            &key.keywords,
                                            &key.formats,
                                        )
                                        .map_err(|e| format!("{e:#}"))
                                })
                                .map(|compiled| {
                                    compute::build_kernel_gpu(
                                        &device,
                                        pipeline_cache,
                                        &key.file,
                                        &key.kernel,
                                        compiled,
                                    )
                                }),
                            Err(err) => Err(err.clone()),
                        };
                        PrecompileOutcome::Compute {
                            key: key.clone(),
                            result,
                        }
                    }
                    PrecompileJob::Variant(vjob) => {
                        let compiler = local_compiler.get_or_insert_with(|| {
                            ShaderCompiler::new(worker_settings.clone())
                                .map_err(|e| format!("{e:#}"))
                        });
                        let result = match compiler {
                            Ok(compiler) => compiler
                                .compile_with_uav_formats(
                                    &vjob.source,
                                    &vjob.key.keywords,
                                    vjob.key.linear,
                                    &vjob.key.uav_formats,
                                )
                                .map_err(|e| format!("{e:#}"))
                                .and_then(|program| {
                                    let mut gpu = compiled::build_program_gpu(
                                        &device,
                                        &vjob.shader,
                                        program,
                                        vjob.key.linear,
                                        &main_texture_layout,
                                        &mut local_native_placeholder,
                                    )?;
                                    let mut failed_psos = Vec::new();
                                    for &pk in &vjob.pipeline_keys {
                                        match compiled::build_render_pipeline_for_program(
                                            &device,
                                            &gpu.shader,
                                            &gpu.layout,
                                            &gpu.vertex,
                                            &gpu.fragment,
                                            &gpu.program,
                                            gpu.vertex_stream_mask,
                                            gpu.native_stages.as_ref(),
                                            gpu.depthless.as_ref(),
                                            pk,
                                            pipeline_cache,
                                        ) {
                                            Ok((pipeline, depthless)) => {
                                                if gpu.depthless.is_none()
                                                    && let Some(d) = depthless
                                                {
                                                    gpu.depthless = Some(d);
                                                }
                                                gpu.pipelines.entry(pk).or_insert(pipeline);
                                            }
                                            Err((reason, depthless)) => {
                                                if gpu.depthless.is_none()
                                                    && let Some(d) = depthless
                                                {
                                                    gpu.depthless = Some(d);
                                                }
                                                failed_psos.push((pk, reason));
                                            }
                                        }
                                    }
                                    Ok((gpu, failed_psos))
                                }),
                            Err(err) => Err(err.clone()),
                        };
                        PrecompileOutcome::Variant {
                            key: vjob.key.clone(),
                            shader: vjob.shader.clone(),
                            result,
                        }
                    }
                    PrecompileJob::Pipeline(pjob) => {
                        let result = compiled::build_render_pipeline_for_program(
                            &device,
                            &pjob.inputs.shader,
                            &pjob.inputs.layout,
                            &pjob.inputs.vertex,
                            &pjob.inputs.fragment,
                            &pjob.inputs.program,
                            pjob.inputs.vertex_stream_mask,
                            pjob.inputs.native_stages.as_ref(),
                            pjob.inputs.depthless.as_ref(),
                            pjob.key,
                            pipeline_cache,
                        );
                        PrecompileOutcome::Pipeline {
                            program_id: pjob.program_id,
                            key: pjob.key,
                            result,
                        }
                    }
                };
                out.push((idx, outcome));
            }
            out
        };

        let mut all_outcomes: Vec<(usize, PrecompileOutcome)> = Vec::with_capacity(jobs.len());
        std::thread::scope(|s| {
            let mut handles = Vec::with_capacity(worker_count - 1);
            for _ in 1..worker_count {
                handles.push(s.spawn(&worker_fn));
            }
            all_outcomes.extend(worker_fn());
            for handle in handles {
                if let Ok(mut part) = handle.join() {
                    all_outcomes.append(&mut part);
                }
            }
        });
        all_outcomes.sort_unstable_by_key(|(idx, _)| *idx);

        for (_, outcome) in all_outcomes {
            match outcome {
                PrecompileOutcome::Compute { key, result } => {
                    if let Err(e) = &result {
                        tracing::error!(
                            "compute kernel `{}` of {} cannot run: {e}",
                            key.kernel,
                            key.file
                        );
                    }
                    self.shaders.kernels.insert(key, result);
                }
                PrecompileOutcome::Variant {
                    key,
                    shader,
                    result,
                } => {
                    self.shaders
                        .compiled
                        .install_precompiled_variant(key, &shader, result);
                }
                PrecompileOutcome::Pipeline {
                    program_id,
                    key,
                    result,
                } => {
                    self.shaders
                        .compiled
                        .install_precompiled_pipeline(program_id, key, result);
                }
            }
        }
    }

    #[cfg(feature = "runtime-shader-compile")]
    fn collect_precompile_jobs(&mut self, batch: &CommandBatch) -> Vec<PrecompileJob> {
        let async_enabled = self.shaders.compiled.async_compilation_enabled();
        let mut formats = std::mem::take(&mut self.shaders.compute_bindings.formats);
        let mut sim_keywords = std::mem::take(&mut self.batch.precompile_keywords);
        sim_keywords.clear();
        let mut pass_indices = std::mem::take(&mut self.batch.pass_indices_scratch);
        pass_indices.clear();

        let mut jobs: Vec<PrecompileJob> = Vec::new();
        // Lazy deduplication maps: stay unallocated on steady-state warm frames.
        let mut seen_kernels: HashSet<KernelKey> = HashSet::default();
        let mut seen_variants: HashMap<VariantKey, usize> = HashMap::default();
        let mut seen_pipelines: HashSet<(u32, PipelineKey)> = HashSet::default();

        let mut scan = ScanState {
            color_space: self.targets.color_space,
            screen_size: self.targets.screen_size,
            in_screen_frame: self.targets.in_screen_frame,
            screen_stand_in: self.targets.screen_stand_in,
            no_srgb_write: self.state.no_srgb_write,
            gamma_framebuffer_srgb: self.state.gamma_framebuffer_srgb,
            overlay: self.state.overlay,
            wireframe: self.state.wireframe,
            point_mode: self.state.point_mode,
            invert_culling: self.state.invert_culling,
            state_override: self.state.state_override,
            depth_bias: self.state.depth_bias,
            uav_textures: self.shader_state.uav_textures,
            view_is_identity: self.state.view == IDENTITY,
            target: self.state.target.as_deref().map(ScanTarget::from_target),
            kw_set_id: Some(self.shader_state.keyword_set),
            keywords_dirty: false,
            pass_tags_id: Some(self.shader_state.pass_tags_id),
            pass_tags: &self.shader_state.pass_tags,
            graphics_stopped: false,
            dots_flip: self.state.dots.map(|d| {
                d.header[commands::DOTS_HEADER_FLAGS] & commands::DOTS_FLAG_FLIP_WINDING != 0
            }),
            has_instanced_batch: self.state.instanced_batch.is_some(),
            has_mesh_instance: self.state.mesh_instance.is_some(),
            has_draw_setup: self.state.draw_setup.is_some(),
            draw_shape: self.state.draw_shape,
            draw_indices_16: self
                .state
                .draw_indices
                .is_some_and(|(_, size, _, _)| size == commands::DRAW_INDEX_SIZE),
            draw_index_range: self
                .state
                .draw_index_range
                .map(|(first, count, _)| (first, count)),
        };

        for cmd in batch.iter() {
            match cmd {
                &Command::BeginFrame {
                    screen_width,
                    screen_height,
                    color_space,
                    ..
                } => {
                    scan.screen_size = (screen_width.max(1) as u32, screen_height.max(1) as u32);
                    scan.color_space = color_space.clamp(0, 1);
                    scan.in_screen_frame = true;
                    scan.target = None;
                    scan.depth_bias = [0.0; 2];
                    scan.state_override = None;
                    scan.has_instanced_batch = false;
                    scan.draw_index_range = None;
                }
                Command::EndFrame => {
                    scan.in_screen_frame = false;
                }
                &Command::ColorSpace(space) => {
                    scan.color_space = space.clamp(0, 1);
                }
                &Command::ScreenStandIn(texture) => {
                    scan.screen_stand_in = texture;
                }
                &Command::SetTarget {
                    color,
                    depth,
                    mip,
                    slice,
                    extra,
                } => {
                    let extra_handles = batch.targets(extra);
                    scan.target =
                        self.scan_resolve_target(&scan, color, depth, mip, slice, extra_handles);
                }
                &Command::Camera { view, flags, .. } => {
                    scan.view_is_identity = view == IDENTITY;
                    scan.overlay = flags & commands::camera::OVERLAY != 0;
                    scan.invert_culling = flags & commands::camera::INVERT_CULLING != 0;
                    scan.wireframe = flags & commands::camera::WIREFRAME != 0;
                    scan.point_mode = flags & commands::camera::POINT_MODE != 0;
                    scan.no_srgb_write = flags & commands::camera::NO_SRGB_WRITE != 0;
                    scan.gamma_framebuffer_srgb =
                        flags & commands::camera::GAMMA_FRAMEBUFFER_SRGB != 0;
                }
                &Command::DepthBias { bias, slope } => {
                    let sign = if self.gpu.conventions.reversed_z {
                        -1.0
                    } else {
                        1.0
                    };
                    scan.depth_bias = [bias * sign, slope * sign];
                }
                &Command::StateOverride(o) => {
                    scan.state_override = o;
                }
                Command::Global(name, value) => {
                    if let Some(r) = self
                        .shader_state
                        .known_props
                        .random_write_targets
                        .iter()
                        .position(|k| k == name)
                    {
                        scan.uav_textures[r] = match value {
                            owned::PropertyValue::Texture { handle, .. } => *handle,
                            _ => 0,
                        };
                    }
                }
                &Command::Keyword(name, on) => {
                    if !scan.keywords_dirty {
                        sim_keywords.clear();
                        sim_keywords.extend_from_slice(&self.shader_state.keywords);
                        scan.keywords_dirty = true;
                    }
                    let present = sim_keywords.iter().position(|k| *k == name);
                    let changed = match (present, on) {
                        (None, true) => {
                            sim_keywords.push(name);
                            true
                        }
                        (Some(i), false) => {
                            sim_keywords.remove(i);
                            true
                        }
                        _ => false,
                    };
                    if changed {
                        self.shader_state.keyword_scratch.clear();
                        self.shader_state
                            .keyword_scratch
                            .extend_from_slice(&sim_keywords);
                        self.shader_state.keyword_scratch.sort_unstable();
                        scan.kw_set_id = self
                            .shader_state
                            .keyword_sets
                            .get(self.shader_state.keyword_scratch.as_slice())
                            .copied();
                    }
                }
                &Command::PassTags(tags) => {
                    let tags = batch.names(tags);
                    scan.pass_tags = tags;
                    scan.pass_tags_id = if tags.is_empty() {
                        Some(0)
                    } else {
                        self.shader_state.pass_tags_sets.get(tags).copied()
                    };
                }
                Command::RenderPipeline(pipe) => {
                    if pipe.as_str() != self.shaders.resolver.index.pipeline() {
                        scan.graphics_stopped = true;
                    }
                }
                &Command::DotsDraw(dots) => {
                    let flip = dots.header[commands::DOTS_HEADER_FLAGS]
                        & commands::DOTS_FLAG_FLIP_WINDING
                        != 0;
                    scan.dots_flip = Some(flip);
                }
                Command::InstancedBatch(_) => {
                    scan.has_instanced_batch = true;
                }
                Command::MeshInstance { .. } => {
                    scan.has_mesh_instance = true;
                }
                Command::DrawSetup { .. } => {
                    scan.has_draw_setup = true;
                }
                &Command::DrawIndices { size, .. } => {
                    scan.draw_indices_16 = size == commands::DRAW_INDEX_SIZE;
                }
                &Command::DrawShape {
                    topology,
                    base_vertex,
                    count,
                } => {
                    scan.draw_shape = Some(DrawShape {
                        topology: shape_topology(topology),
                        base_vertex,
                        count,
                        index16: false,
                    });
                }
                &Command::DrawIndexRange {
                    first_index,
                    index_count,
                    ..
                } => {
                    scan.draw_index_range = Some((first_index, index_count));
                }
                Command::Dispatch(d) => {
                    let keywords = batch.names(d.keywords);
                    let properties = batch.properties(d.properties);
                    compute::collect_dispatch_formats(
                        &self.resources.textures,
                        properties,
                        &mut formats,
                    );
                    let lookup = KernelLookup {
                        file: d.file.as_str(),
                        kernel: d.kernel.as_str(),
                        keywords,
                        formats: &formats,
                        properties,
                    };
                    if self.shaders.kernels.contains_key(&lookup) {
                        continue;
                    }
                    let key = KernelKey {
                        file: d.file.as_str().into(),
                        kernel: d.kernel.as_str().into(),
                        keywords: keywords.iter().map(|k| k.as_str().to_string()).collect(),
                        formats: formats
                            .iter()
                            .map(|(index, format)| {
                                (properties[*index].0.as_str().to_string(), (*format).into())
                            })
                            .collect(),
                    };
                    if seen_kernels.insert(key.clone()) {
                        jobs.push(PrecompileJob::Compute(key));
                    }
                }
                Command::Draw(draw) => {
                    let dots_flip = scan.dots_flip.take();
                    let has_instanced_batch = scan.has_instanced_batch;
                    scan.has_instanced_batch = false;
                    let has_mesh_instance = scan.has_mesh_instance;
                    scan.has_mesh_instance = false;
                    let has_draw_setup = scan.has_draw_setup;
                    scan.has_draw_setup = false;
                    let draw_indices_16 = scan.draw_indices_16;
                    scan.draw_indices_16 = false;
                    let draw_index_range = scan.draw_index_range.take();
                    let mut shape = scan.draw_shape.take().unwrap_or_default();
                    if draw_indices_16 {
                        shape.index16 = true;
                    }

                    if scan.graphics_stopped {
                        continue;
                    }
                    let Some(target) = scan.target else {
                        continue;
                    };
                    let Some(mesh) = self.resources.meshes.get(&draw.mesh) else {
                        continue;
                    };
                    let submesh_index = draw.submesh.max(0) as usize;
                    let sub_topology = if let Some((first_index, index_count)) = draw_index_range {
                        let max_indices = (mesh.index.size() / 4) as u32;
                        let clamped_start = first_index.min(max_indices);
                        let clamped_count =
                            index_count.min(max_indices.saturating_sub(clamped_start));
                        if clamped_count == 0 {
                            continue;
                        }
                        mesh.submeshes
                            .get(submesh_index)
                            .map_or(resources::Topology::Triangles, |s| s.topology)
                    } else {
                        let Some(sub) = mesh.submeshes.get(submesh_index) else {
                            continue;
                        };
                        if sub.count == 0 {
                            continue;
                        }
                        sub.topology
                    };
                    let Some(material) = self.resources.materials.get(&draw.material) else {
                        continue;
                    };

                    if async_enabled
                        && scan.in_screen_frame
                        && draw.pass != -4
                        && draw.pass != -2
                        && !(draw.pass >= 0
                            && (mesh.sections.vertices == 0
                                || (!has_draw_setup
                                    && draw.model == IDENTITY
                                    && ((mesh.all_positions_zero && mesh.sections.vertices <= 4)
                                        || (!target.screen_like
                                            && mesh.sections.vertices == 4
                                            && scan.view_is_identity)))))
                    {
                        continue;
                    }

                    let resolved = &material.resolved;
                    let forward = resolved.passes.len();
                    let (explicit_all, explicit_source) = match &resolved.explicit_all {
                        Some((_, all)) => (all.as_slice(), 2u8),
                        None => (resolved.all.as_slice(), 1u8),
                    };
                    pass_indices.clear();
                    match draw.pass {
                        -1 => {
                            for i in 0..resolved.passes.len() {
                                pass_indices.push((i, 0));
                            }
                        }
                        -3 => {
                            if let Some(tid) = scan.pass_tags_id
                                && let Some((cached_id, cached_indices)) =
                                    material.tagged_passes.as_ref()
                                && *cached_id == tid
                            {
                                for &i in cached_indices {
                                    pass_indices.push((i, 1));
                                }
                            } else {
                                for tag in scan.pass_tags {
                                    let Some(i) = resolved.lab.tagged_pass(tag.as_str()) else {
                                        continue;
                                    };
                                    if pass_indices.iter().any(|&(p, _)| p == i) {
                                        continue;
                                    }
                                    if resolved.all[i].is_ok() {
                                        pass_indices.push((i, 1));
                                    }
                                }
                            }
                        }
                        -4 => {
                            for (i, p) in explicit_all.iter().enumerate() {
                                if p.as_ref().is_ok_and(|p| p.grab.is_none()) {
                                    pass_indices.push((i, explicit_source));
                                }
                            }
                        }
                        -2 => {
                            for (i, p) in explicit_all.iter().enumerate() {
                                if p.is_ok() {
                                    pass_indices.push((i, explicit_source));
                                }
                            }
                        }
                        n => {
                            if explicit_all.get(n as usize).is_some_and(Result::is_ok) {
                                pass_indices.push((n as usize, explicit_source));
                            }
                        }
                    }
                    if pass_indices.is_empty() {
                        continue;
                    }

                    let overrides = batch.properties(draw.properties);
                    let batch_limits_prop = mesh_batch_limits_prop();
                    let has_mesh_batch_limits =
                        overrides.iter().any(|&(name, _)| name == batch_limits_prop);
                    let mode = if dots_flip.is_some() {
                        InstancingMode::Dots
                    } else if has_instanced_batch {
                        InstancingMode::GpuBatch
                    } else if has_mesh_instance || has_mesh_batch_limits {
                        InstancingMode::MeshReplay
                    } else {
                        InstancingMode::None
                    };
                    let linear = scan.color_space == 1;
                    let multisampled = target.samples > 1;
                    let no_uav = scan.uav_textures == [0; 8];
                    let topology = shape.topology.unwrap_or(sub_topology);
                    let top_down = self.gpu.conventions.top_down(target.screen_like);
                    let mirrored = !draw.raw_winding && determinant3(&draw.model) < 0.0;
                    let flip = dots_flip.unwrap_or(false);
                    let winding_turned = ((mirrored != draw.flip_winding) != top_down) != flip;

                    for &(raw_index, source) in &pass_indices {
                        let (pass_index, pass) = match source {
                            0 => (raw_index, &resolved.passes[raw_index]),
                            1 => (
                                forward + raw_index,
                                resolved.all[raw_index].as_ref().expect("checked ok"),
                            ),
                            _ => {
                                let (_, passes) =
                                    resolved.explicit_all.as_ref().expect("explicit_all");
                                (
                                    forward + resolved.all.len() + raw_index,
                                    passes[raw_index].as_ref().expect("checked ok"),
                                )
                            }
                        };
                        if pass.grab.is_some() {
                            continue;
                        }

                        let pk = self.scan_pipeline_key(
                            &scan,
                            &target,
                            pass.state,
                            pass.stencil_ref,
                            winding_turned,
                            topology,
                            shape.index16,
                        );

                        // Zero-allocation fast path for steady-state warm frames.
                        if no_uav && let Some(kw_id) = scan.kw_set_id {
                            let fast_key = (
                                pass_index,
                                kw_id,
                                pack_variant_flags(linear, mode, multisampled),
                            );
                            if let Some(&(prog_opt, errored)) =
                                material.variants_no_uav.get(&fast_key)
                            {
                                if errored {
                                    continue;
                                }
                                if let Some(prog_id) = prog_opt {
                                    if !self.shaders.compiled.has_pipeline(prog_id, &pk)
                                        && seen_pipelines.insert((prog_id, pk))
                                        && let Some(inputs) =
                                            self.shaders.compiled.clone_pso_inputs(prog_id)
                                    {
                                        jobs.push(PrecompileJob::Pipeline(Box::new(
                                            PipelinePrecompileJob {
                                                program_id: prog_id,
                                                key: pk,
                                                inputs,
                                            },
                                        )));
                                    }
                                    continue;
                                }
                            }
                        }

                        // Cold path: construct VariantKey and check CompiledPrograms caches.
                        let active_kws: &[PropName] = if scan.keywords_dirty {
                            &sim_keywords
                        } else {
                            &self.shader_state.keywords
                        };
                        let mut keywords = resolved.material.keywords.clone();
                        keywords.extend(active_kws.iter().map(|k| k.as_str().to_owned()));
                        keywords.retain(|k| k != INSTANCING_KEYWORD);
                        match mode {
                            InstancingMode::MeshReplay => {
                                keywords.push(INSTANCING_KEYWORD.into());
                                keywords.push(unbound_shaders::MESH_INSTANCE_REPLAY.into());
                            }
                            InstancingMode::GpuBatch => {
                                keywords.push(INSTANCING_KEYWORD.into());
                                keywords.push(unbound_shaders::GPU_INSTANCING_BATCH.into());
                            }
                            InstancingMode::Dots => {
                                keywords.push(DOTS_INSTANCING_KEYWORD.into());
                            }
                            InstancingMode::None => {}
                        }
                        let uav_formats: Vec<(u32, String)> = if no_uav {
                            Vec::new()
                        } else {
                            scan.uav_textures
                                .iter()
                                .enumerate()
                                .filter_map(|(r, &h)| {
                                    (h != 0)
                                        .then(|| {
                                            self.resources
                                                .textures
                                                .get(&h)
                                                .filter(|t| !t.storage_views.is_empty())
                                                .and_then(|t| {
                                                    compute::storage_format_name(t.texture.format())
                                                })
                                                .map(|name| (r as u32, name.to_string()))
                                        })
                                        .flatten()
                                })
                                .collect()
                        };

                        let variant_key = VariantKey::from_hash(
                            pass.program_hash,
                            &keywords,
                            linear,
                            &uav_formats,
                        );
                        match self.shaders.compiled.variant_lookup_cached(&variant_key) {
                            Some(Err(())) => continue,
                            Some(Ok(prog_id)) => {
                                if !self.shaders.compiled.has_pipeline(prog_id, &pk)
                                    && seen_pipelines.insert((prog_id, pk))
                                    && let Some(inputs) =
                                        self.shaders.compiled.clone_pso_inputs(prog_id)
                                {
                                    jobs.push(PrecompileJob::Pipeline(Box::new(
                                        PipelinePrecompileJob {
                                            program_id: prog_id,
                                            key: pk,
                                            inputs,
                                        },
                                    )));
                                }
                            }
                            None => {
                                if let Some(&job_idx) = seen_variants.get(&variant_key) {
                                    if let PrecompileJob::Variant(ref mut vjob) = jobs[job_idx]
                                        && !vjob.pipeline_keys.contains(&pk)
                                    {
                                        vjob.pipeline_keys.push(pk);
                                    }
                                } else {
                                    let job_idx = jobs.len();
                                    seen_variants.insert(variant_key.clone(), job_idx);
                                    jobs.push(PrecompileJob::Variant(Box::new(
                                        VariantPrecompileJob {
                                            key: variant_key,
                                            shader: resolved.shader.clone(),
                                            source: pass.program.clone(),
                                            pipeline_keys: vec![pk],
                                        },
                                    )));
                                }
                            }
                        }
                    }
                }
                _ => {}
            }
        }

        self.shaders.compute_bindings.formats = formats;
        self.batch.precompile_keywords = sim_keywords;
        self.batch.pass_indices_scratch = pass_indices;
        jobs
    }

    #[cfg(feature = "runtime-shader-compile")]
    fn scan_resolve_single_target(
        &self,
        scan: &ScanState<'_>,
        color: u64,
        depth: u64,
        mip: i32,
        slice: i32,
    ) -> Option<ScanTarget> {
        if color == commands::NO_TEXTURE {
            return None;
        }
        let stand_in = scan.screen_stand_in;
        let screen_like = stand_in != 0 && (color == stand_in || depth == stand_in);
        let space = if scan.no_srgb_write {
            0
        } else {
            scan.color_space
        };
        let mut target = if color == 0 {
            let screen_space = if scan.gamma_framebuffer_srgb {
                1
            } else {
                space
            };
            let base = self.gpu.conventions.screen_format();
            let format = if screen_space == 1 && self.gpu.view_formats_supported {
                base.add_srgb_suffix()
            } else {
                base
            };
            ScanTarget {
                width: scan.screen_size.0,
                height: scan.screen_size.1,
                format: Some(format),
                depth_format: Some(DEPTH_FORMAT),
                samples: 1,
                screen_like: true,
                alpha_one: false,
                any_alpha_one: false,
                extra_formats: [None; 7],
                extra_alpha_one: [false; 7],
                packed_formats: [wgpu::MetalPackedFormat::None; 8],
            }
        } else {
            let t = self
                .resources
                .textures
                .get(&color)
                .filter(|t| t.render_target)?;
            let layers = if t.volume {
                t.layers.checked_shr(mip.max(0) as u32).unwrap_or(0).max(1)
            } else {
                t.layers
            };
            if mip < 0 || mip as u32 >= t.mip_count || slice < 0 || slice as u32 >= layers {
                return None;
            }
            let mip_u = mip as u32;
            let width = (t.width >> mip_u).max(1);
            let height = (t.height >> mip_u).max(1);
            let has_depth = t
                .depth_texture
                .as_ref()
                .is_some_and(|d| mip_u < d.mip_level_count());
            if t.depth_only {
                if !has_depth {
                    return None;
                }
                ScanTarget {
                    width,
                    height,
                    format: None,
                    depth_format: t.depth_format(),
                    samples: 1,
                    screen_like,
                    alpha_one: false,
                    any_alpha_one: false,
                    extra_formats: [None; 7],
                    extra_alpha_one: [false; 7],
                    packed_formats: [wgpu::MetalPackedFormat::None; 8],
                }
            } else {
                let samples = if t.msaa.is_some() && mip_u == 0 {
                    t.samples
                } else {
                    1
                };
                let alpha_one = t.format == texture_format::RGB16_SNORM;
                let mut packed_formats = [wgpu::MetalPackedFormat::None; 8];
                packed_formats[0] = t.native_packed;
                ScanTarget {
                    width,
                    height,
                    format: Some(t.target_format(space)),
                    depth_format: has_depth.then(|| t.depth_format()).flatten(),
                    samples,
                    screen_like,
                    alpha_one,
                    any_alpha_one: alpha_one,
                    extra_formats: [None; 7],
                    extra_alpha_one: [false; 7],
                    packed_formats,
                }
            }
        };

        if depth == commands::NO_TEXTURE {
            target.depth_format = None;
        } else if depth != 0 && depth != color {
            let separate = self
                .resources
                .textures
                .get(&depth)
                .and_then(|d| d.depth.as_ref().and(d.depth_format()));
            target.depth_format = separate;
        }
        if target.format.is_none() && target.depth_format.is_none() {
            return None;
        }
        Some(target)
    }

    #[cfg(feature = "runtime-shader-compile")]
    fn scan_resolve_target(
        &self,
        scan: &ScanState<'_>,
        color: u64,
        depth: u64,
        mip: i32,
        slice: i32,
        extra: &[u64],
    ) -> Option<ScanTarget> {
        let mut target = self.scan_resolve_single_target(scan, color, depth, mip, slice)?;

        if !extra.is_empty() {
            let limits = self.gpu.device.limits();
            let max_attachments = limits.max_color_attachments as usize;
            let max_bytes = limits.max_color_attachment_bytes_per_sample;
            let mut used_bytes = target
                .format
                .and_then(|f| f.target_pixel_byte_cost())
                .unwrap_or(0);
            let mut slot = 0usize;
            for &e in extra {
                if 1 + slot >= max_attachments || slot >= 7 {
                    break;
                }
                let Some(et) =
                    self.scan_resolve_single_target(scan, e, commands::NO_TEXTURE, mip, slice)
                else {
                    continue;
                };
                if et.width != target.width
                    || et.height != target.height
                    || et.samples != target.samples
                {
                    continue;
                }
                let Some(format) = et.format else {
                    continue;
                };
                let align = format.target_component_alignment().unwrap_or(1).max(1);
                let cost = format.target_pixel_byte_cost().unwrap_or(0);
                let next_bytes = used_bytes.next_multiple_of(align).saturating_add(cost);
                if next_bytes > max_bytes {
                    // Stop binding further color targets rather than skipping this slot,
                    // matching execute.rs so PipelineKey attachments match identically.
                    break;
                }
                used_bytes = next_bytes;
                target.extra_formats[slot] = Some(format);
                target.extra_alpha_one[slot] = et.alpha_one;
                target.any_alpha_one |= et.alpha_one;
                target.packed_formats[slot + 1] = et.packed_formats[0];
                slot += 1;
            }
        }
        Some(target)
    }

    #[cfg(feature = "runtime-shader-compile")]
    #[allow(clippy::too_many_arguments)]
    fn scan_pipeline_key(
        &self,
        scan: &ScanState<'_>,
        target: &ScanTarget,
        mut state: crate::materials::RenderState,
        stencil_ref: u32,
        winding_turned: bool,
        topology: resources::Topology,
        index16: bool,
    ) -> PipelineKey {
        if state.gui_ztest {
            state.ztest = if scan.overlay { 8 } else { 4 };
        }
        if let Some(o) = &scan.state_override {
            let _ = apply_override(&mut state, stencil_ref, o);
        }
        state.wireframe = scan.wireframe;
        state.point_mode = scan.point_mode;
        if self.gpu.conventions.reversed_z {
            state.ztest = super::mirror_compare(state.ztest);
            state.offset = state.offset.map(|o| -o);
        }
        state.faces_turned = scan.invert_culling != winding_turned;
        if target.any_alpha_one {
            let mut targets = state.targets.unwrap_or(
                [crate::materials::TargetState {
                    blend: state.blend,
                    color_mask: state.color_mask,
                }; crate::shaderlab::MAX_TARGETS],
            );
            if target.alpha_one {
                targets[0].color_mask &= !1;
            }
            for (i, &a1) in target.extra_alpha_one.iter().enumerate() {
                if a1 {
                    targets[i + 1].color_mask &= !1;
                }
            }
            state.targets = Some(targets);
        }
        PipelineKey {
            state,
            topology,
            strip_index: strip_index(topology, index16),
            format: target.format,
            depth: target.depth_format,
            samples: target.samples,
            depth_bias: scan.depth_bias.map(f32::to_bits),
            extra: target.extra_formats,
            packed: target.packed_formats,
        }
    }
}

#[cfg(all(test, feature = "runtime-shader-compile"))]
mod tests {
    use super::*;
    use crate::protocol::commands::Dispatch;

    #[test]
    fn parallel_batch_precompile_populates_compute_kernels_and_is_noop_when_warm() {
        let Some((mut renderer, _guard)) = super::super::tests::test_renderer() else {
            return;
        };
        if renderer.gpu.is_gles {
            return;
        }
        renderer.shaders.compiled =
            compiled::CompiledPrograms::new(Some(unbound_shaders::Settings::default()))
                .with_worker_gpu_create(true);
        let dir =
            std::env::temp_dir().join(format!("unbound-precompile-test-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&dir);
        let file_a = dir.join("a.compute");
        let file_b = dir.join("b.compute");
        let src = r#"
#pragma kernel CSMain
RWStructuredBuffer<uint> OutBuf;
[numthreads(1,1,1)]
void CSMain(uint3 id : SV_DispatchThreadID) {
    OutBuf[id.x] = id.x + 1u;
}
"#;
        std::fs::write(&file_a, src).expect("write a.compute");
        std::fs::write(&file_b, src).expect("write b.compute");

        let mut batch = CommandBatch::new();
        let empty_kw = batch.push_names(std::iter::empty());
        let empty_props = batch.push_properties(std::iter::empty());
        batch.push(Command::Dispatch(Dispatch {
            file: PropName::intern(file_a.to_str().unwrap()),
            kernel: PropName::intern("CSMain"),
            groups: [1, 1, 1],
            indirect: None,
            keywords: empty_kw,
            properties: empty_props,
        }));
        batch.push(Command::Dispatch(Dispatch {
            file: PropName::intern(file_b.to_str().unwrap()),
            kernel: PropName::intern("CSMain"),
            groups: [1, 1, 1],
            indirect: None,
            keywords: empty_kw,
            properties: empty_props,
        }));
        // Duplicate dispatch of `a.compute` must deduplicate into 2 unique jobs, not 3.
        batch.push(Command::Dispatch(Dispatch {
            file: PropName::intern(file_a.to_str().unwrap()),
            kernel: PropName::intern("CSMain"),
            groups: [1, 1, 1],
            indirect: None,
            keywords: empty_kw,
            properties: empty_props,
        }));

        let jobs_before = renderer.collect_precompile_jobs(&batch);
        assert_eq!(
            jobs_before.len(),
            2,
            "two unique cold compute kernels expected"
        );

        renderer.precompile_batch(&batch);
        assert!(
            renderer.shaders.kernels.len() >= 2,
            "both compute kernels must be installed in cache"
        );

        let jobs_after = renderer.collect_precompile_jobs(&batch);
        assert!(
            jobs_after.is_empty(),
            "warm batch scan must emit zero precompile jobs"
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn parallel_batch_precompile_populates_graphics_variants_and_pipelines() {
        let Some((mut renderer, _guard)) = super::super::tests::test_renderer() else {
            return;
        };
        if renderer.gpu.is_gles {
            return;
        }
        renderer.shaders.compiled =
            compiled::CompiledPrograms::new(Some(unbound_shaders::Settings::default()))
                .with_worker_gpu_create(true);
        // Create two distinct shaders so both compile in parallel within one batch.
        let shader_a = r#"
Shader "Test/PrecompileA" {
    SubShader {
        Pass {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile _ ALT_COLOR
            float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
            float4 frag() : SV_Target {
                #ifdef ALT_COLOR
                return float4(0, 1, 0, 1);
                #else
                return float4(1, 0, 0, 1);
                #endif
            }
            ENDHLSL
        }
    }
}
"#;
        let shader_b = r#"
Shader "Test/PrecompileB" {
    SubShader {
        Pass {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
            float4 frag() : SV_Target { return float4(0, 0, 1, 1); }
            ENDHLSL
        }
    }
}
"#;
        let dir = std::env::temp_dir().join(format!(
            "unbound-precompile-gfx-test-{}",
            std::process::id()
        ));
        let _ = std::fs::create_dir_all(&dir);
        std::fs::write(dir.join("PrecompileA.shader"), shader_a).expect("write shader A");
        std::fs::write(dir.join("PrecompileB.shader"), shader_b).expect("write shader B");
        renderer.shaders.resolver =
            Resolver::new(crate::shaderlab::ShaderIndex::scan(&[dir.clone()]));

        renderer.apply(Upload::UploadMesh(
            1,
            owned::Mesh {
                positions: vec![
                    crate::protocol::Vector3 {
                        x: 0.0,
                        y: 0.0,
                        z: 0.0,
                    },
                    crate::protocol::Vector3 {
                        x: 1.0,
                        y: 0.0,
                        z: 0.0,
                    },
                    crate::protocol::Vector3 {
                        x: 0.0,
                        y: 1.0,
                        z: 0.0,
                    },
                ],
                normals: Vec::new(),
                tangents: Vec::new(),
                colors: Vec::new(),
                uv: std::array::from_fn(|_| Vec::new()),
                indices: vec![0, 1, 2],
                submeshes: vec![crate::protocol::SubMeshPacket {
                    index_start: 0,
                    index_count: 3,
                    topology: 0,
                    base_vertex: 0,
                }],
            },
        ));
        renderer.apply(Upload::UpdateMaterial(
            10,
            owned::Material {
                shader: "Test/PrecompileA".into(),
                render_queue: 2000,
                ..owned::Material::default()
            },
        ));
        renderer.apply(Upload::UpdateMaterial(
            11,
            owned::Material {
                shader: "Test/PrecompileB".into(),
                render_queue: 2000,
                ..owned::Material::default()
            },
        ));

        let mut batch = CommandBatch::new();
        let empty_targets = batch.push_targets(&[]);
        let empty_props = batch.push_properties(std::iter::empty());
        batch.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 1,
            fixed_game_view: false,
        });
        batch.push(Command::SetTarget {
            color: 0,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: empty_targets,
        });
        batch.push(Command::Draw(commands::Draw {
            mesh: 1,
            submesh: 0,
            material: 10,
            main_texture: 0,
            model: IDENTITY,
            color: [1.0; 4],
            tint: commands::DrawTint::None,
            clip: None,
            flip_winding: false,
            raw_winding: false,
            pass: -1,
            properties: empty_props,
        }));
        batch.push(Command::Keyword(PropName::intern("ALT_COLOR"), true));
        batch.push(Command::Draw(commands::Draw {
            mesh: 1,
            submesh: 0,
            material: 10,
            main_texture: 0,
            model: IDENTITY,
            color: [1.0; 4],
            tint: commands::DrawTint::None,
            clip: None,
            flip_winding: false,
            raw_winding: false,
            pass: -1,
            properties: empty_props,
        }));
        batch.push(Command::Draw(commands::Draw {
            mesh: 1,
            submesh: 0,
            material: 11,
            main_texture: 0,
            model: IDENTITY,
            color: [1.0; 4],
            tint: commands::DrawTint::None,
            clip: None,
            flip_winding: false,
            raw_winding: false,
            pass: -1,
            properties: empty_props,
        }));
        batch.push(Command::EndFrame);

        let jobs_before = renderer.collect_precompile_jobs(&batch);
        assert_eq!(
            jobs_before.len(),
            3,
            "expected 3 cold graphics variants (A default, A ALT_COLOR, B)"
        );

        renderer.precompile_batch(&batch);

        let jobs_after = renderer.collect_precompile_jobs(&batch);
        assert!(
            jobs_after.is_empty(),
            "warm batch scan after precompile must emit zero variant or pipeline jobs"
        );
        let (a_progs, a_pipes) = renderer
            .shaders
            .compiled
            .prepared_counts("Test/PrecompileA");
        let (b_progs, b_pipes) = renderer
            .shaders
            .compiled
            .prepared_counts("Test/PrecompileB");
        assert_eq!(a_progs, 2);
        assert_eq!(a_pipes, 2);
        assert_eq!(b_progs, 1);
        assert_eq!(b_pipes, 1);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn parallel_batch_precompile_populates_cold_pipelines_for_warm_variant_and_respects_guards() {
        let Some((mut renderer, _guard)) = super::super::tests::test_renderer() else {
            return;
        };
        if renderer.gpu.is_gles {
            return;
        }
        renderer.shaders.compiled =
            compiled::CompiledPrograms::new(Some(unbound_shaders::Settings::default()))
                .with_worker_gpu_create(true);

        let shader = r#"
Shader "Test/PrecompilePso" {
    SubShader {
        Pass {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
            float4 frag() : SV_Target { return float4(1, 0, 0, 1); }
            ENDHLSL
        }
    }
}
"#;
        let dir = std::env::temp_dir().join(format!(
            "unbound-precompile-pso-test-{}",
            std::process::id()
        ));
        let _ = std::fs::create_dir_all(&dir);
        std::fs::write(dir.join("PrecompilePso.shader"), shader).expect("write shader");
        let compute_file = dir.join("c.compute");
        std::fs::write(
            &compute_file,
            r#"
#pragma kernel CSMain
RWStructuredBuffer<uint> OutBuf;
[numthreads(1,1,1)]
void CSMain(uint3 id : SV_DispatchThreadID) {
    OutBuf[id.x] = id.x;
}
"#,
        )
        .expect("write compute");
        renderer.shaders.resolver =
            Resolver::new(crate::shaderlab::ShaderIndex::scan(&[dir.clone()]));

        renderer.apply(Upload::UploadMesh(
            1,
            owned::Mesh {
                positions: vec![
                    crate::protocol::Vector3 {
                        x: 0.0,
                        y: 0.0,
                        z: 0.0,
                    },
                    crate::protocol::Vector3 {
                        x: 1.0,
                        y: 0.0,
                        z: 0.0,
                    },
                    crate::protocol::Vector3 {
                        x: 0.0,
                        y: 1.0,
                        z: 0.0,
                    },
                ],
                normals: Vec::new(),
                tangents: Vec::new(),
                colors: Vec::new(),
                uv: std::array::from_fn(|_| Vec::new()),
                indices: vec![0, 1, 2],
                submeshes: vec![crate::protocol::SubMeshPacket {
                    index_start: 0,
                    index_count: 3,
                    topology: 0,
                    base_vertex: 0,
                }],
            },
        ));
        renderer.apply(Upload::UpdateMaterial(
            10,
            owned::Material {
                shader: "Test/PrecompilePso".into(),
                render_queue: 2000,
                ..owned::Material::default()
            },
        ));

        // 1) Guard: when worker_gpu_create_allowed is false (OpenGL Core), precompile_batch is a no-op.
        let mut guard_batch = CommandBatch::new();
        let empty_targets = guard_batch.push_targets(&[]);
        let empty_props = guard_batch.push_properties(std::iter::empty());
        let empty_kw = guard_batch.push_names(std::iter::empty());
        guard_batch.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 1,
            fixed_game_view: false,
        });
        guard_batch.push(Command::SetTarget {
            color: 0,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: empty_targets,
        });
        guard_batch.push(Command::Draw(commands::Draw {
            mesh: 1,
            submesh: 0,
            material: 10,
            main_texture: 0,
            model: IDENTITY,
            color: [1.0; 4],
            tint: commands::DrawTint::None,
            clip: None,
            flip_winding: false,
            raw_winding: false,
            pass: -1,
            properties: empty_props,
        }));
        guard_batch.push(Command::Dispatch(Dispatch {
            file: PropName::intern(compute_file.to_str().unwrap()),
            kernel: PropName::intern("CSMain"),
            groups: [1, 1, 1],
            indirect: None,
            keywords: empty_kw,
            properties: empty_props,
        }));
        guard_batch.push(Command::EndFrame);

        renderer.shaders.compiled =
            compiled::CompiledPrograms::new(Some(unbound_shaders::Settings::default()))
                .with_worker_gpu_create(false);
        renderer.precompile_batch(&guard_batch);
        assert!(
            renderer.shaders.kernels.is_empty(),
            "worker_gpu_create_allowed == false must not precompile compute kernels"
        );
        assert_eq!(
            renderer
                .shaders
                .compiled
                .prepared_counts("Test/PrecompilePso"),
            (0, 0),
            "worker_gpu_create_allowed == false must not precompile graphics variants"
        );

        // 2) Async shader compilation enabled: skips async-eligible screen draws (pass -1),
        //    but still precompiles compute dispatches and synchronous blit draws (pass -2).
        renderer.shaders.compiled =
            compiled::CompiledPrograms::new(Some(unbound_shaders::Settings::default()))
                .with_worker_gpu_create(true);
        let async_on = Arc::new(std::sync::atomic::AtomicBool::new(true));
        renderer
            .shaders
            .compiled
            .set_async_enabled_override(Some(Arc::clone(&async_on)));

        let async_jobs_skipped = renderer.collect_precompile_jobs(&guard_batch);
        assert_eq!(
            async_jobs_skipped.len(),
            1,
            "async-eligible screen draw must be skipped, leaving only the compute dispatch"
        );
        assert!(matches!(async_jobs_skipped[0], PrecompileJob::Compute(_)));

        let mut async_sync_batch = CommandBatch::new();
        let empty_targets = async_sync_batch.push_targets(&[]);
        let empty_props = async_sync_batch.push_properties(std::iter::empty());
        let empty_kw = async_sync_batch.push_names(std::iter::empty());
        async_sync_batch.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 1,
            fixed_game_view: false,
        });
        async_sync_batch.push(Command::SetTarget {
            color: 0,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: empty_targets,
        });
        // pass == -2 (Graphics.Blit) is strictly synchronous even when async shaders are enabled.
        async_sync_batch.push(Command::Draw(commands::Draw {
            mesh: 1,
            submesh: 0,
            material: 10,
            main_texture: 0,
            model: IDENTITY,
            color: [1.0; 4],
            tint: commands::DrawTint::None,
            clip: None,
            flip_winding: false,
            raw_winding: false,
            pass: -2,
            properties: empty_props,
        }));
        async_sync_batch.push(Command::Dispatch(Dispatch {
            file: PropName::intern(compute_file.to_str().unwrap()),
            kernel: PropName::intern("CSMain"),
            groups: [1, 1, 1],
            indirect: None,
            keywords: empty_kw,
            properties: empty_props,
        }));
        async_sync_batch.push(Command::EndFrame);

        let async_jobs_both = renderer.collect_precompile_jobs(&async_sync_batch);
        assert_eq!(
            async_jobs_both.len(),
            2,
            "synchronous pass -2 blit and compute dispatch must both precompile under async mode"
        );
        renderer.precompile_batch(&async_sync_batch);
        assert_eq!(
            renderer
                .shaders
                .compiled
                .prepared_counts("Test/PrecompilePso"),
            (1, 1)
        );
        assert_eq!(renderer.shaders.kernels.len(), 1);

        // 3) PrecompileJob::Pipeline: variant is now warm; two new distinct render states
        //    (e.g. different depth biases) emit two Pipeline jobs and install both PSOs in parallel.
        renderer.shaders.compiled.set_async_enabled_override(None);
        let mut pso_batch = CommandBatch::new();
        let empty_targets = pso_batch.push_targets(&[]);
        let empty_props = pso_batch.push_properties(std::iter::empty());
        pso_batch.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 1,
            fixed_game_view: false,
        });
        pso_batch.push(Command::SetTarget {
            color: 0,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: empty_targets,
        });
        pso_batch.push(Command::DepthBias {
            bias: 1.0,
            slope: 1.0,
        });
        pso_batch.push(Command::Draw(commands::Draw {
            mesh: 1,
            submesh: 0,
            material: 10,
            main_texture: 0,
            model: IDENTITY,
            color: [1.0; 4],
            tint: commands::DrawTint::None,
            clip: None,
            flip_winding: false,
            raw_winding: false,
            pass: -1,
            properties: empty_props,
        }));
        pso_batch.push(Command::DepthBias {
            bias: 2.0,
            slope: 2.0,
        });
        pso_batch.push(Command::Draw(commands::Draw {
            mesh: 1,
            submesh: 0,
            material: 10,
            main_texture: 0,
            model: IDENTITY,
            color: [1.0; 4],
            tint: commands::DrawTint::None,
            clip: None,
            flip_winding: false,
            raw_winding: false,
            pass: -1,
            properties: empty_props,
        }));
        pso_batch.push(Command::EndFrame);

        let pso_jobs = renderer.collect_precompile_jobs(&pso_batch);
        assert_eq!(pso_jobs.len(), 2, "expected 2 cold Pipeline jobs");
        assert!(
            pso_jobs
                .iter()
                .all(|j| matches!(j, PrecompileJob::Pipeline(_))),
            "warm variant must emit Pipeline jobs rather than Variant jobs"
        );
        renderer.precompile_batch(&pso_batch);
        assert_eq!(
            renderer
                .shaders
                .compiled
                .prepared_counts("Test/PrecompilePso"),
            (1, 3),
            "both cold PSOs must be installed alongside the initial PSO"
        );
        assert!(
            renderer.collect_precompile_jobs(&pso_batch).is_empty(),
            "warm PSO batch must emit zero jobs"
        );

        // 4) Failed pipeline caching: recording a failed PSO prevents repeated precompile jobs.
        let fake_key = PipelineKey {
            state: crate::materials::RenderState::default(),
            topology: resources::Topology::Triangles,
            strip_index: None,
            format: Some(wgpu::TextureFormat::Rgba8Unorm),
            depth: Some(DEPTH_FORMAT),
            samples: 1,
            depth_bias: [99.0f32.to_bits(), 99.0f32.to_bits()],
            extra: [None; 7],
            packed: [wgpu::MetalPackedFormat::None; 8],
        };
        assert!(!renderer.shaders.compiled.has_pipeline(0, &fake_key));
        renderer.shaders.compiled.install_precompiled_pipeline(
            0,
            fake_key,
            Err(("synthetic incompatible target".into(), None)),
        );
        assert!(
            renderer.shaders.compiled.has_pipeline(0, &fake_key),
            "failed precompiled PSO must be cached so warm scans do not re-spawn workers"
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn scan_resolve_target_rejects_attachmentless_and_validates_mrt_extra_targets() {
        let Some((mut renderer, _guard)) = super::super::tests::test_renderer() else {
            return;
        };
        // Depth-only RT (DEPTH_ONLY + depth_bits 24).
        renderer.apply(Upload::UploadTexture(
            100,
            owned::Texture {
                width: 16,
                height: 16,
                layers: 1,
                mip_count: 1,
                format: texture_format::DEPTH_ONLY,
                depth_bits: 24,
                render_target: true,
                samples: 1,
                ..Default::default()
            },
        ));
        // Primary color RT (16x16, RGBA32Float = 16 bytes/sample).
        renderer.apply(Upload::UploadTexture(
            101,
            owned::Texture {
                width: 16,
                height: 16,
                layers: 1,
                mip_count: 1,
                format: texture_format::RGBA32_FLOAT,
                render_target: true,
                samples: 1,
                ..Default::default()
            },
        ));
        // Mismatched-size RT (8x8).
        renderer.apply(Upload::UploadTexture(
            102,
            owned::Texture {
                width: 8,
                height: 8,
                layers: 1,
                mip_count: 1,
                format: texture_format::RGBA32_FLOAT,
                render_target: true,
                samples: 1,
                ..Default::default()
            },
        ));
        // Matching-size RGBA32Float RTs for MRT byte-budget test.
        for h in 103..=108u64 {
            renderer.apply(Upload::UploadTexture(
                h,
                owned::Texture {
                    width: 16,
                    height: 16,
                    layers: 1,
                    mip_count: 1,
                    format: texture_format::RGBA32_FLOAT,
                    render_target: true,
                    samples: 1,
                    ..Default::default()
                },
            ));
        }

        let scan = ScanState {
            color_space: 1,
            screen_size: (16, 16),
            in_screen_frame: true,
            screen_stand_in: 0,
            no_srgb_write: false,
            gamma_framebuffer_srgb: false,
            overlay: false,
            wireframe: false,
            point_mode: false,
            invert_culling: false,
            state_override: None,
            depth_bias: [0.0; 2],
            uav_textures: [0; 8],
            view_is_identity: true,
            target: None,
            kw_set_id: Some(0),
            keywords_dirty: false,
            pass_tags_id: Some(0),
            pass_tags: &[],
            graphics_stopped: false,
            dots_flip: None,
            has_instanced_batch: false,
            has_mesh_instance: false,
            has_draw_setup: false,
            draw_shape: None,
            draw_indices_16: false,
            draw_index_range: None,
        };

        // Depth-only color paired with NO_TEXTURE depth has no attachments -> must return None.
        assert!(
            renderer
                .scan_resolve_target(&scan, 100, commands::NO_TEXTURE, 0, 0, &[])
                .is_none(),
            "depth-only target paired with NO_TEXTURE depth must be rejected as attachmentless"
        );
        // Depth-only color paired with a color-only texture (no depth) -> must return None.
        assert!(
            renderer
                .scan_resolve_target(&scan, 100, 101, 0, 0, &[])
                .is_none(),
            "depth-only target paired with depthless texture must be rejected as attachmentless"
        );
        // Depth-only color paired with itself -> valid depth-only target.
        let valid_depth = renderer
            .scan_resolve_target(&scan, 100, 100, 0, 0, &[])
            .expect("depth-only target with its own depth is valid");
        assert!(valid_depth.format.is_none());
        assert!(valid_depth.depth_format.is_some());

        // Mismatched-size extra MRT attachment must be skipped.
        let mrt_mismatch = renderer
            .scan_resolve_target(&scan, 101, commands::NO_TEXTURE, 0, 0, &[102])
            .expect("primary color RT is valid");
        assert_eq!(
            mrt_mismatch.extra_formats[0], None,
            "mismatched-size extra MRT attachment must not be bound"
        );

        // Byte-per-sample budget enforcement must match device limits and execute.rs identically.
        let extra_handles = [103, 104, 105, 106, 107, 108];
        let mrt_budget = renderer
            .scan_resolve_target(&scan, 101, commands::NO_TEXTURE, 0, 0, &extra_handles)
            .expect("primary color RT is valid");
        let limits = renderer.gpu.device.limits();
        let max_bytes = limits.max_color_attachment_bytes_per_sample;
        let max_attachments = limits.max_color_attachments as usize;
        let pixel_cost = mrt_budget
            .format
            .and_then(|f| f.target_pixel_byte_cost())
            .expect("primary color RT has pixel byte cost");
        let expected_extra = ((max_bytes / pixel_cost) as usize)
            .min(max_attachments)
            .min(8)
            .saturating_sub(1);
        let bound_extra = mrt_budget
            .extra_formats
            .iter()
            .filter(|f| f.is_some())
            .count();
        assert_eq!(
            bound_extra, expected_extra,
            "MRT extra attachments must respect max_color_attachment_bytes_per_sample"
        );
        // Parity control: execute.rs must produce the exact same MRT attachment formats.
        let mut mrt_batch = CommandBatch::new();
        let extra_range = mrt_batch.push_targets(&extra_handles);
        mrt_batch.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 1,
            fixed_game_view: false,
        });
        mrt_batch.push(Command::SetTarget {
            color: 101,
            depth: commands::NO_TEXTURE,
            mip: 0,
            slice: 0,
            extra: extra_range,
        });
        mrt_batch.push(Command::EndFrame);
        renderer.execute(mrt_batch);
        assert_eq!(
            mrt_budget.extra_formats,
            renderer.state.target.as_ref().unwrap().extra_formats(),
            "scan_resolve_target MRT extra formats must match execute.rs"
        );
    }
}
