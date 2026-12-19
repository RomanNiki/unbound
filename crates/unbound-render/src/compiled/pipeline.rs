//! Shader module/bind-group layout construction, render pipeline assembly, and async compilation.

use super::*;

pub(super) fn layout_entry(binding: u32, ty: wgpu::BindingType) -> wgpu::BindGroupLayoutEntry {
    wgpu::BindGroupLayoutEntry {
        binding,
        visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
        ty,
        count: None,
    }
}

pub(super) fn program_output_kinds(program: &Compiled, wgsl: &str) -> [Option<OutputKind>; 8] {
    if program.native_stages.is_some() {
        let mut kinds = [None; 8];
        for &(loc, scalar) in &program.native_fragment_output_kinds {
            if (loc as usize) < kinds.len() {
                kinds[loc as usize] = Some(match scalar {
                    Scalar::Int => OutputKind::Sint,
                    Scalar::Uint => OutputKind::Uint,
                    Scalar::Float => OutputKind::Float,
                });
            }
        }
        return kinds;
    }
    crate::pipelines::fragment_output_kinds(wgsl)
}

pub(super) fn dynamic_uniform() -> wgpu::BindingType {
    wgpu::BindingType::Buffer {
        ty: wgpu::BufferBindingType::Uniform,
        has_dynamic_offset: true,
        min_binding_size: None,
    }
}

/// Builds a [`ProgramGpu`] (bind group layouts, pipeline layout, WGSL/native shader modules, and
/// uniform/instancing metadata) from a compiled shader variant. Shared by synchronous compilation
/// and background async shader worker threads.
pub(crate) fn build_program_gpu(
    device: &wgpu::Device,
    shader: &str,
    program: Arc<Compiled>,
    linear: bool,
    main_texture_layout: &wgpu::BindGroupLayout,
    native_placeholder: &mut Option<wgpu::ShaderModule>,
) -> Result<ProgramGpu, String> {
    let limits = device.limits();
    if let Some(why) = uniform_bindings_refused(&program, &limits)
        .or_else(|| texture_bindings_refused(&program, &limits))
    {
        return Err(why);
    }
    tracing::info!(
        "shader `{shader}`: compiled its program ({}{})",
        if program.keywords.is_empty() {
            "no keywords".to_string()
        } else {
            program.keywords.join(" ")
        },
        if linear { ", linear" } else { "" }
    );
    let runtime_checks = shader_runtime_checks();
    let module = |label: &str, wgsl: &str| {
        let _pso_scope = crate::stage_profile::scope_pso();
        // SAFETY: Shaders are compiled from trusted project HLSL/ShaderLab sources by
        // `unbound-shaders`; see `shader_runtime_checks()` for per-backend bounds semantics.
        unsafe {
            device.create_shader_module_trusted(
                wgpu::ShaderModuleDescriptor {
                    label: Some(label),
                    source: wgpu::ShaderSource::Wgsl(wgsl.into()),
                },
                runtime_checks,
            )
        }
    };
    let further = program.uniform_bindings.len().saturating_sub(1);
    let uniform_entries: Vec<_> = (0..2 + further as u32)
        .map(|binding| layout_entry(binding, dynamic_uniform()))
        .collect();
    let uniform_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: Some("unbound program uniforms"),
        entries: &uniform_entries,
    });
    let mut texture_entries = Vec::new();
    let mut slot_textures = Vec::with_capacity(program.textures.len());
    for k in 0..program.textures.len() as u32 {
        let dim = program
            .texture_dims
            .get(k as usize)
            .copied()
            .unwrap_or(TextureDim::D2);
        let slot = program
            .texture_slots
            .get(k as usize)
            .copied()
            .unwrap_or_default();
        let texture = layout_entry(
            2 * k,
            wgpu::BindingType::Texture {
                sample_type: if slot.multisampled
                    && slot.sample == unbound_shaders::SampleKind::Float
                {
                    wgpu::TextureSampleType::Float { filterable: false }
                } else {
                    sample_type(slot.sample)
                },
                view_dimension: view_dimension(dim),
                multisampled: slot.multisampled,
            },
        );
        texture_entries.push(texture);
        slot_textures.push(texture);
        if !slot.sampler {
            continue;
        }
        texture_entries.push(layout_entry(
            2 * k + 1,
            wgpu::BindingType::Sampler(if slot.comparison {
                wgpu::SamplerBindingType::Comparison
            } else if slot.integer() || slot.multisampled {
                wgpu::SamplerBindingType::NonFiltering
            } else {
                wgpu::SamplerBindingType::Filtering
            }),
        ));
    }
    let slots = program.textures.len() as u32;
    for (j, &slot) in program.texture_aliases.iter().enumerate() {
        texture_entries.push(wgpu::BindGroupLayoutEntry {
            binding: 2 * slots + j as u32,
            ..slot_textures[slot as usize]
        });
    }
    let texture_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: Some("unbound program textures"),
        entries: &texture_entries,
    });
    let buffer_layout =
        (!program.buffers.is_empty() || !program.storage_textures.is_empty()).then(|| {
            let mut entries: Vec<_> = program
                .buffers
                .iter()
                .enumerate()
                .map(|(k, b)| wgpu::BindGroupLayoutEntry {
                    binding: k as u32,
                    visibility: if b.read_only {
                        wgpu::ShaderStages::VERTEX_FRAGMENT
                    } else {
                        wgpu::ShaderStages::FRAGMENT
                    },
                    ty: wgpu::BindingType::Buffer {
                        ty: wgpu::BufferBindingType::Storage {
                            read_only: b.read_only,
                        },
                        has_dynamic_offset: false,
                        min_binding_size: None,
                    },
                    count: None,
                })
                .collect();
            let base = program.buffers.len() as u32;
            for (j, st) in program.storage_textures.iter().enumerate() {
                entries.push(wgpu::BindGroupLayoutEntry {
                    binding: base + j as u32,
                    visibility: wgpu::ShaderStages::FRAGMENT,
                    ty: wgpu::BindingType::StorageTexture {
                        access: if st.write_only {
                            wgpu::StorageTextureAccess::WriteOnly
                        } else {
                            wgpu::StorageTextureAccess::ReadWrite
                        },
                        format: crate::executor::compute::wgpu_storage_format(&st.format),
                        view_dimension: view_dimension(st.dim),
                    },
                    count: None,
                });
            }
            device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
                label: Some("unbound program buffers"),
                entries: &entries,
            })
        });
    let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
        label: Some("unbound program"),
        bind_group_layouts: &[
            Some(&uniform_layout),
            Some(&texture_layout),
            program.main_texture.then_some(main_texture_layout),
            buffer_layout.as_ref(),
        ],
        immediate_size: 0,
    });
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let bindings = ProgramBindings::of(&program, &plan);
    let (vertex, fragment, native_stages) = if let Some(ns) = &program.native_stages {
        let placeholder = native_placeholder
            .get_or_insert_with(|| {
                device.create_shader_module(wgpu::ShaderModuleDescriptor {
                    label: Some("unbound native stages placeholder"),
                    source: wgpu::ShaderSource::Wgsl(
                        "@vertex fn vs() -> @builtin(position) vec4<f32> { return vec4<f32>(0.0); }\n\
                         @fragment fn fs() -> @location(0) vec4<f32> { return vec4<f32>(0.0); }\n"
                            .into(),
                    ),
                })
            })
            .clone();
        let to_stage = |s: &unbound_shaders::stages::NativeSpirv| wgpu::NativeSpirvStage {
            words: s.words.clone(),
            entry_point: s.entry_point.clone(),
            gl_binding_remaps: s.gl_binding_remaps.clone(),
        };
        let native = wgpu::NativeGraphicsStages {
            vertex: to_stage(&ns.vertex),
            hull: ns.hull.as_ref().map(to_stage),
            domain: ns.domain.as_ref().map(to_stage),
            geometry: ns.geometry.as_ref().map(to_stage),
            fragment: Some(to_stage(&ns.fragment)),
            patch_control_points: ns.patch_control_points,
            gl_sampler_pairs: ns.gl_sampler_pairs.clone(),
        };
        (placeholder.clone(), placeholder, Some(native))
    } else {
        (
            module(&format!("{shader} (vertex)"), &program.vertex),
            module(&format!("{shader} (fragment)"), &program.fragment),
            None,
        )
    };
    let vertex_stream_mask = crate::pipelines::vertex_stream_mask(
        &program.vertex,
        program.vertex_inputs,
        program.extra_vertex_inputs,
    );
    let has_instancing_keyword = program.keywords.iter().any(|k| k == "INSTANCING_ON");
    Ok(ProgramGpu {
        shader: shader.into(),
        plan,
        bindings,
        buffer_names: program
            .buffers
            .iter()
            .map(|b| PropName::intern(&b.name))
            .collect(),
        vertex_inputs: program.vertex_inputs,
        vertex_stream_mask,
        sprite_color: program.uniforms.iter().any(|u| u.name == SPRITE_COLOR),
        dots: crate::dots::DotsLayout::of(&program),
        gpu_instancing: GpuInstancingLayout::of(&program),
        has_instancing_keyword,
        vertex,
        fragment,
        native_stages,
        depthless: None,
        program,
        uniform_layout,
        uniform_group: None,
        texture_layout,
        buffer_layout,
        layout,
        pipelines: HashMap::default(),
        last_pipelines: [None, None],
    })
}

/// Cloned immutable inputs for building a `wgpu::RenderPipeline` off the render thread.
pub(crate) struct PsoBuildInputs {
    pub(crate) shader: String,
    pub(crate) layout: wgpu::PipelineLayout,
    pub(crate) vertex: wgpu::ShaderModule,
    pub(crate) fragment: wgpu::ShaderModule,
    pub(crate) program: Arc<Compiled>,
    pub(crate) vertex_stream_mask: u8,
    pub(crate) native_stages: Option<wgpu::NativeGraphicsStages>,
    pub(crate) depthless: Option<Result<Depthless, String>>,
}

/// Builds a `wgpu::RenderPipeline` for a compiled program and `PipelineKey`, optionally creating
/// a depth-stripped fragment module when drawing into a target without a depth buffer. Shared by
/// synchronous pipeline creation and background async shader workers.
#[allow(clippy::too_many_arguments)]
pub(crate) fn build_render_pipeline_for_program(
    device: &wgpu::Device,
    shader: &str,
    layout: &wgpu::PipelineLayout,
    vertex: &wgpu::ShaderModule,
    fragment_module: &wgpu::ShaderModule,
    program: &Compiled,
    vertex_stream_mask: u8,
    native_stages: Option<&wgpu::NativeGraphicsStages>,
    existing_depthless: Option<&Result<Depthless, String>>,
    key: PipelineKey,
    pipeline_cache: Option<&crate::vulkan_pipeline_cache::VulkanPipelineCache>,
) -> Result<
    (wgpu::RenderPipeline, Option<Result<Depthless, String>>),
    (String, Option<Result<Depthless, String>>),
> {
    if let Some(native) = native_stages {
        let kinds = program_output_kinds(program, &program.fragment);
        if let Some((location, kind, format)) =
            crate::pipelines::output_mismatch(key.format, &key.extra, kinds)
        {
            return Err((
                format!(
                    "its output {location} ({kind:?}) cannot be written into a {format:?} target"
                ),
                None,
            ));
        }
        let pipeline = create_pipeline_native_stages(
            device,
            layout,
            (vertex, "vs"),
            (fragment_module, "fs"),
            key,
            vertex_stream_mask,
            program.native_fragment_outputs,
            native,
            pipeline_cache,
        )
        .ok_or_else(|| {
            (
                "the active graphics backend does not support native geometry/tessellation pipelines"
                    .to_string(),
                None,
            )
        })?;
        return Ok((pipeline, None));
    }
    let mut new_depthless: Option<Result<Depthless, String>> = None;
    if key.depth.is_none()
        && existing_depthless.is_none()
        && crate::pipelines::writes_depth(&program.fragment)
    {
        let device_type = unbound_graphics::current_device();
        new_depthless = Some(if device_type.draws_depth_output_without_depth_buffer() {
            let stripped = if let Some((wgsl, entry)) = &program.fragment_without_depth {
                Ok((wgsl.clone(), entry.clone()))
            } else {
                #[cfg(feature = "runtime-shader-compile")]
                {
                    unbound_shaders::without_depth_output(&program.fragment)
                        .map_err(|e| format!("its depth output cannot be left out: {e:#}"))
                        .and_then(|found| found.ok_or_else(|| "it has no depth output".to_string()))
                }
                #[cfg(not(feature = "runtime-shader-compile"))]
                {
                    Err("depth-stripped fragment variant was not precompiled".to_string())
                }
            };
            stripped.map(|(wgsl, entry)| Depthless {
                // SAFETY: `wgsl` is derived from the program's trusted compiled fragment
                // shader; see `shader_runtime_checks()` for per-backend bounds semantics.
                module: {
                    let _pso_scope = crate::stage_profile::scope_pso();
                    unsafe {
                        device.create_shader_module_trusted(
                            wgpu::ShaderModuleDescriptor {
                                label: Some(&format!("{shader} (fragment, no depth)")),
                                source: wgpu::ShaderSource::Wgsl(wgsl.as_str().into()),
                            },
                            shader_runtime_checks(),
                        )
                    }
                },
                entry,
                wgsl,
            })
        } else {
            Err(format!(
                "it writes depth into a target without a depth buffer, for which the {device_type} device makes no pipeline"
            ))
        });
    }
    let active_depthless = existing_depthless.or(new_depthless.as_ref());
    let (fragment, entry, wgsl) = match (active_depthless, key.depth) {
        (Some(depthless), None) => match depthless {
            Ok(d) => (&d.module, d.entry.as_str(), d.wgsl.as_str()),
            Err(why) => return Err((why.clone(), new_depthless)),
        },
        _ => (
            fragment_module,
            program.fragment_entry.as_str(),
            program.fragment.as_str(),
        ),
    };
    let kinds = crate::pipelines::fragment_output_kinds(wgsl);
    if let Some((location, kind, format)) =
        crate::pipelines::output_mismatch(key.format, &key.extra, kinds)
    {
        return Err((
            format!("its output {location} ({kind:?}) cannot be written into a {format:?} target"),
            new_depthless,
        ));
    }
    let pipeline = create_pipeline(
        device,
        layout,
        (vertex, &program.vertex_entry),
        (fragment, entry),
        key,
        vertex_stream_mask,
        crate::pipelines::fragment_outputs(wgsl),
        crate::pipelines::can_omit_fragment_for_depth_only(wgsl),
        pipeline_cache,
    );
    Ok((pipeline, new_depthless))
}

/// Whether a program compiled for the shader `compiled` counts for the shader a diagnostic
/// query names: every shader for an empty query, else that shader, by the name it was compiled
/// under or, for a project file known by its content key, by the name the file declares (which
/// is what a script's `Shader.name` gives).
pub(super) fn counted_for(compiled: &str, queried: &str) -> bool {
    queried.is_empty()
        || compiled == queried
        || crate::shaderlab::generated_base(compiled) == Some(queried)
}

impl CompiledPrograms {
    /// The variant of a pass's program a material with `keywords` draws with (compiled on first
    /// use), or `None` when it does not compile (the reason is logged once).
    pub fn variant(
        &mut self,
        device: &wgpu::Device,
        shader: &str,
        source: &Program,
        keywords: &[String],
        linear: bool,
        main_texture_layout: &wgpu::BindGroupLayout,
    ) -> Option<u32> {
        self.variant_with_uav_formats(
            device,
            shader,
            source,
            keywords,
            linear,
            main_texture_layout,
            &[],
        )
    }

    /// Like [`variant`], specializing fragment `RWTexture*` storage textures bound to UAV
    /// registers (`register(uN)`) to the bound render texture formats.
    pub fn variant_with_uav_formats(
        &mut self,
        device: &wgpu::Device,
        shader: &str,
        source: &Program,
        keywords: &[String],
        linear: bool,
        main_texture_layout: &wgpu::BindGroupLayout,
        uav_texture_formats: &[(u32, String)],
    ) -> Option<u32> {
        let variant_key =
            crate::async_shader::VariantKey::new(source, keywords, linear, uav_texture_formats);
        if let Some(&id) = self.variant_cache.get(&variant_key) {
            return Some(id);
        }
        if self.failed.contains(&variant_key) {
            return None;
        }
        let program = if let Some(bundle) = self.precompiled.as_ref() {
            match bundle.lookup_graphics(shader, source, keywords, linear, &variant_key.uav_formats)
            {
                Some(p) => p,
                None => {
                    #[cfg(feature = "runtime-shader-compile")]
                    {
                        let compiler = self.compiler.as_mut()?;
                        match compiler.compile_with_uav_formats(
                            source,
                            keywords,
                            linear,
                            &variant_key.uav_formats,
                        ) {
                            Ok(p) => p,
                            Err(e) => {
                                tracing::warn!(
                                    "shader `{shader}` (keywords: {}): a pass does not compile for Unbound, so it draws with the error shader: {e:#}",
                                    if keywords.is_empty() {
                                        "none".to_string()
                                    } else {
                                        keywords.join(" ")
                                    }
                                );
                                self.failed.insert(variant_key);
                                return None;
                            }
                        }
                    }
                    #[cfg(not(feature = "runtime-shader-compile"))]
                    {
                        tracing::warn!(
                            "shader `{shader}` (keywords: {}): no precompiled variant in bundle, so it draws with the error shader",
                            if keywords.is_empty() {
                                "none".to_string()
                            } else {
                                keywords.join(" ")
                            }
                        );
                        self.failed.insert(variant_key);
                        return None;
                    }
                }
            }
        } else {
            #[cfg(feature = "runtime-shader-compile")]
            {
                let compiler = self.compiler.as_mut()?;
                match compiler.compile_with_uav_formats(
                    source,
                    keywords,
                    linear,
                    &variant_key.uav_formats,
                ) {
                    Ok(p) => p,
                    Err(e) => {
                        tracing::warn!(
                            "shader `{shader}` (keywords: {}): a pass does not compile for Unbound, so it draws with the error shader: {e:#}",
                            if keywords.is_empty() {
                                "none".to_string()
                            } else {
                                keywords.join(" ")
                            }
                        );
                        self.failed.insert(variant_key);
                        return None;
                    }
                }
            }
            #[cfg(not(feature = "runtime-shader-compile"))]
            {
                return None;
            }
        };
        let ptr_key = Arc::as_ptr(&program) as usize;
        if let Some(&id) = self.ids.get(&ptr_key) {
            self.variant_cache.insert(variant_key, id);
            return Some(id);
        }
        let canonical_key = crate::async_shader::VariantKey::from_hash(
            variant_key.program_hash,
            &program.keywords,
            linear,
            &variant_key.uav_formats,
        );
        if let Some(&id) = self.canonical_variants.get(&canonical_key) {
            // Do not insert `ptr_key` into `self.ids` here: `program` is dropped on return (not
            // stored in `self.programs`), so caching its address would leave a dangling pointer
            // key that can alias a newly loaded lazy shader variant at the reused heap address.
            self.variant_cache.insert(variant_key, id);
            return Some(id);
        }
        let gpu = match build_program_gpu(
            device,
            shader,
            program,
            linear,
            main_texture_layout,
            &mut self.native_placeholder,
        ) {
            Ok(gpu) => gpu,
            Err(why) => {
                tracing::warn!(
                    "shader `{shader}` (keywords: {}): a pass cannot be bound on this device, so it draws with the error shader: {why}",
                    if keywords.is_empty() {
                        "none".to_string()
                    } else {
                        keywords.join(" ")
                    }
                );
                self.failed.insert(variant_key);
                return None;
            }
        };
        let id =
            self.install_program_gpu(Some(ptr_key), Some(variant_key), Some(canonical_key), gpu);
        Some(id)
    }

    /// Non-blocking variant lookup when asynchronous shader compilation is enabled.
    ///
    /// Returns [`VariantLookup::Ready`] on cache hit, [`VariantLookup::Failed`] if compilation
    /// previously failed, or enqueues a deduplicated background compile job (including optional
    /// initial [`PipelineKey`] PSO creation on Vulkan/Metal/DX12) and returns
    /// [`VariantLookup::Pending`]. When async compilation is disabled, falls back to synchronous
    /// [`Self::variant_with_uav_formats`].
    #[allow(clippy::too_many_arguments)]
    pub fn variant_async(
        &mut self,
        device: &wgpu::Device,
        shader: &str,
        source: &Program,
        keywords: &[String],
        linear: bool,
        main_texture_layout: &wgpu::BindGroupLayout,
        uav_texture_formats: &[(u32, String)],
        initial_pipeline_key: Option<PipelineKey>,
    ) -> crate::async_shader::VariantLookup {
        self.variant_async_hashed(
            device,
            shader,
            source,
            source.content_hash(),
            keywords,
            linear,
            main_texture_layout,
            uav_texture_formats,
            initial_pipeline_key,
        )
    }

    /// Like [`Self::variant_async`], using a precomputed `program_hash` so repeated pending draws
    /// never clone or re-hash multi-kilobyte HLSL source text on the render thread.
    #[allow(clippy::too_many_arguments)]
    pub fn variant_async_hashed(
        &mut self,
        device: &wgpu::Device,
        shader: &str,
        source: &Program,
        program_hash: [u8; 16],
        keywords: &[String],
        linear: bool,
        main_texture_layout: &wgpu::BindGroupLayout,
        uav_texture_formats: &[(u32, String)],
        initial_pipeline_key: Option<PipelineKey>,
    ) -> crate::async_shader::VariantLookup {
        #[cfg(feature = "runtime-shader-compile")]
        use crate::async_shader::VariantJob;
        use crate::async_shader::{VariantKey, VariantLookup};
        if !self.async_pool.is_enabled() || self.precompiled.is_some() {
            return match self.variant_with_uav_formats(
                device,
                shader,
                source,
                keywords,
                linear,
                main_texture_layout,
                uav_texture_formats,
            ) {
                Some(id) => VariantLookup::Ready(id),
                None => VariantLookup::Failed,
            };
        }
        let variant_key =
            VariantKey::from_hash(program_hash, keywords, linear, uav_texture_formats);
        if let Some(&id) = self.variant_cache.get(&variant_key) {
            return VariantLookup::Ready(id);
        }
        if self.failed.contains(&variant_key) {
            return VariantLookup::Failed;
        }
        if self.async_pool.is_variant_in_flight(&variant_key) {
            return VariantLookup::Pending;
        }
        #[cfg(not(feature = "runtime-shader-compile"))]
        {
            let _ = initial_pipeline_key;
            return VariantLookup::Failed;
        }
        #[cfg(feature = "runtime-shader-compile")]
        {
            if self.compiler.is_none() {
                return VariantLookup::Failed;
            }
            let create_gpu_on_worker = self.worker_gpu_create_allowed;
            self.async_pool.enqueue_variant(VariantJob {
                key: variant_key,
                source: source.clone(),
                shader: shader.to_string(),
                device: device.clone(),
                main_texture_layout: main_texture_layout.clone(),
                initial_pipeline_key: create_gpu_on_worker
                    .then_some(initial_pipeline_key)
                    .flatten(),
                pipeline_cache: self.pipeline_cache.clone(),
                create_gpu_on_worker,
            });
            VariantLookup::Pending
        }
    }

    /// Returns whether asynchronous shader compilation is currently active on this renderer.
    #[inline]
    pub fn async_compilation_enabled(&self) -> bool {
        self.async_pool.is_enabled() && self.precompiled.is_none()
    }

    /// Returns whether any background shader or pipeline compilations are currently in flight.
    #[inline]
    pub fn has_in_flight_async(&self) -> bool {
        self.async_pool.has_in_flight()
    }

    /// Number of background shader/pipeline jobs currently in flight on this renderer.
    #[inline]
    pub fn in_flight_async_count(&self) -> u32 {
        self.async_pool.in_flight_count()
    }

    /// Sets an isolated per-instance async compilation toggle (used by unit tests).
    pub fn set_async_enabled_override(
        &mut self,
        toggle: Option<Arc<std::sync::atomic::AtomicBool>>,
    ) {
        self.async_pool.set_enabled_override(toggle);
    }

    #[cfg(test)]
    pub(crate) fn set_async_test_delay_ms(&self, ms: u64) {
        self.async_pool.set_test_delay_ms(ms);
    }

    /// Drains all completed background shader variant and graphics pipeline jobs non-blockingly,
    /// installing them into the ready maps for immediate use on the current frame.
    pub fn drain_async_completions(&mut self) -> usize {
        if !self.async_pool.has_in_flight() {
            return 0;
        }
        let mut completed = Vec::new();
        let count = self.async_pool.drain(|res| completed.push(res));
        for res in completed {
            match res {
                #[cfg(feature = "runtime-shader-compile")]
                crate::async_shader::AsyncResult::VariantGpuReady { key, gpu } => {
                    self.merge_or_install_program_gpu(key, *gpu);
                }
                #[cfg(feature = "runtime-shader-compile")]
                crate::async_shader::AsyncResult::VariantCompiled {
                    key,
                    shader,
                    program,
                    device,
                    main_texture_layout,
                } => {
                    if self.variant_cache.contains_key(&key) {
                        continue;
                    }
                    let canonical_key = crate::async_shader::VariantKey::from_hash(
                        key.program_hash,
                        &program.keywords,
                        key.linear,
                        &key.uav_formats,
                    );
                    if let Some(&existing_id) = self.canonical_variants.get(&canonical_key) {
                        self.variant_cache.insert(key, existing_id);
                        continue;
                    }
                    let ptr_key = Arc::as_ptr(&program) as usize;
                    if let Some(&id) = self.ids.get(&ptr_key) {
                        self.variant_cache.insert(key, id);
                        self.canonical_variants.insert(canonical_key, id);
                        continue;
                    }
                    match build_program_gpu(
                        &device,
                        &shader,
                        program,
                        key.linear,
                        &main_texture_layout,
                        &mut self.native_placeholder,
                    ) {
                        Ok(gpu) => {
                            self.install_program_gpu(
                                Some(ptr_key),
                                Some(key),
                                Some(canonical_key),
                                gpu,
                            );
                        }
                        Err(why) => {
                            tracing::warn!(
                                "shader `{shader}` (keywords: {}): a pass cannot be bound on this device, so it draws with the error shader: {why}",
                                if key.keywords.is_empty() {
                                    "none".to_string()
                                } else {
                                    key.keywords.join(" ")
                                }
                            );
                            self.failed.insert(key);
                        }
                    }
                }
                #[cfg(feature = "runtime-shader-compile")]
                crate::async_shader::AsyncResult::VariantFailed {
                    key,
                    shader,
                    reason,
                } => {
                    if !self.failed.contains(&key) {
                        tracing::warn!(
                            "shader `{shader}` (keywords: {}): a pass does not compile for Unbound, so it draws with the error shader: {reason}",
                            if key.keywords.is_empty() {
                                "none".to_string()
                            } else {
                                key.keywords.join(" ")
                            }
                        );
                        self.failed.insert(key);
                    }
                }
                crate::async_shader::AsyncResult::PipelineReady {
                    id,
                    key,
                    pipeline,
                    depthless,
                } => {
                    if let Some(gpu) = self.programs.get_mut(id as usize) {
                        if let Some(d) = depthless {
                            gpu.depthless = Some(d);
                        }
                        gpu.pipelines.entry(key).or_insert_with(|| pipeline.clone());
                        gpu.last_pipelines[1] = gpu.last_pipelines[0].take();
                        gpu.last_pipelines[0] = Some((key, pipeline));
                    }
                }
                crate::async_shader::AsyncResult::PipelineFailed {
                    id,
                    key,
                    reason,
                    depthless,
                } => {
                    if let Some(gpu) = self.programs.get_mut(id as usize)
                        && let Some(d) = depthless
                    {
                        gpu.depthless = Some(d);
                    }
                    self.failed_pipelines.insert((id, key), reason);
                }
                crate::async_shader::AsyncResult::Cancelled => {}
            }
        }
        count
    }

    /// Cloned immutable GPU handles needed to build a `wgpu::RenderPipeline` for an already
    /// compiled `ProgramGpu` on a worker thread.
    pub(crate) fn clone_pso_inputs(&self, id: u32) -> Option<PsoBuildInputs> {
        let gpu = self.programs.get(id as usize)?;
        Some(PsoBuildInputs {
            shader: gpu.shader.clone(),
            layout: gpu.layout.clone(),
            vertex: gpu.vertex.clone(),
            fragment: gpu.fragment.clone(),
            program: Arc::clone(&gpu.program),
            vertex_stream_mask: gpu.vertex_stream_mask,
            native_stages: gpu.native_stages.clone(),
            depthless: gpu.depthless.clone(),
        })
    }

    /// Merges a prebuilt [`ProgramGpu`] (and any prebuilt render pipelines) into the variant and
    /// canonical caches, deduplicating against existing entries. Returns the installed program ID.
    pub(crate) fn merge_or_install_program_gpu(
        &mut self,
        key: crate::async_shader::VariantKey,
        gpu: ProgramGpu,
    ) -> u32 {
        if let Some(&existing_id) = self.variant_cache.get(&key) {
            if let Some(existing_gpu) = self.programs.get_mut(existing_id as usize) {
                if existing_gpu.depthless.is_none() && gpu.depthless.is_some() {
                    existing_gpu.depthless = gpu.depthless;
                }
                for (pk, pipeline) in gpu.pipelines {
                    existing_gpu.pipelines.entry(pk).or_insert(pipeline);
                }
            }
            return existing_id;
        }
        let canonical_key = crate::async_shader::VariantKey::from_hash(
            key.program_hash,
            &gpu.program.keywords,
            key.linear,
            &key.uav_formats,
        );
        if let Some(&existing_id) = self.canonical_variants.get(&canonical_key) {
            self.variant_cache.insert(key, existing_id);
            if let Some(existing_gpu) = self.programs.get_mut(existing_id as usize) {
                if existing_gpu.depthless.is_none() && gpu.depthless.is_some() {
                    existing_gpu.depthless = gpu.depthless;
                }
                for (pk, pipeline) in gpu.pipelines {
                    existing_gpu.pipelines.entry(pk).or_insert(pipeline);
                }
            }
            return existing_id;
        }
        let ptr_key = Arc::as_ptr(&gpu.program) as usize;
        self.install_program_gpu(Some(ptr_key), Some(key), Some(canonical_key), gpu)
    }

    /// Installs a variant compilation outcome produced by scoped parallel batch pre-compilation.
    #[cfg(feature = "runtime-shader-compile")]
    pub(crate) fn install_precompiled_variant(
        &mut self,
        key: crate::async_shader::VariantKey,
        shader: &str,
        result: Result<(ProgramGpu, Vec<(PipelineKey, String)>), String>,
    ) {
        match result {
            Ok((gpu, failed_psos)) => {
                let id = self.merge_or_install_program_gpu(key, gpu);
                for (pk, reason) in failed_psos {
                    self.failed_pipelines.entry((id, pk)).or_insert(reason);
                }
            }
            Err(reason) => {
                if !self.failed.contains(&key) {
                    tracing::warn!(
                        "shader `{shader}` (keywords: {}): a pass does not compile for Unbound, so it draws with the error shader: {reason}",
                        if key.keywords.is_empty() {
                            "none".to_string()
                        } else {
                            key.keywords.join(" ")
                        }
                    );
                    self.failed.insert(key);
                }
            }
        }
    }

    /// Installs a render pipeline built by scoped parallel batch pre-compilation for an already
    /// compiled `ProgramGpu`.
    pub(crate) fn install_precompiled_pipeline(
        &mut self,
        id: u32,
        key: PipelineKey,
        result: Result<
            (wgpu::RenderPipeline, Option<Result<Depthless, String>>),
            (String, Option<Result<Depthless, String>>),
        >,
    ) {
        let Some(gpu) = self.programs.get_mut(id as usize) else {
            return;
        };
        match result {
            Ok((pipeline, depthless)) => {
                if gpu.depthless.is_none()
                    && let Some(d) = depthless
                {
                    gpu.depthless = Some(d);
                }
                gpu.pipelines.entry(key).or_insert(pipeline);
            }
            Err((reason, depthless)) => {
                if gpu.depthless.is_none()
                    && let Some(d) = depthless
                {
                    gpu.depthless = Some(d);
                }
                self.failed_pipelines.entry((id, key)).or_insert(reason);
            }
        }
    }

    pub(super) fn install_program_gpu(
        &mut self,
        ptr_key: Option<usize>,
        variant_key: Option<crate::async_shader::VariantKey>,
        canonical_key: Option<crate::async_shader::VariantKey>,
        gpu: ProgramGpu,
    ) -> u32 {
        let id = self.programs.len() as u32;
        self.programs.push(gpu);
        self.used_mask.push(false);
        if let Some(ptr) = ptr_key {
            self.ids.insert(ptr, id);
        }
        if let Some(vk) = variant_key {
            self.variant_cache.insert(vk, id);
        }
        if let Some(ck) = canonical_key {
            self.canonical_variants.insert(ck, id);
        }
        id
    }

    /// Returns (lazily creating once) the built-in solid cyan (`#00FFFF`) placeholder program ID
    /// used while real shader variants or graphics pipelines compile asynchronously.
    pub fn cyan_placeholder(
        &mut self,
        device: &wgpu::Device,
        main_texture_layout: &wgpu::BindGroupLayout,
        clip_depth_zero_to_one: bool,
    ) -> u32 {
        if let Some((cached_z01, id)) = self.cyan_placeholder
            && cached_z01 == clip_depth_zero_to_one
        {
            return id;
        }
        let program = Arc::new(crate::async_shader::cyan_placeholder_compiled(
            clip_depth_zero_to_one,
        ));
        let gpu = build_program_gpu(
            device,
            crate::async_shader::CYAN_PLACEHOLDER_SHADER_NAME,
            program,
            false,
            main_texture_layout,
            &mut self.native_placeholder,
        )
        .expect("built-in cyan async placeholder shader must always build");
        let id = self.install_program_gpu(None, None, None, gpu);
        self.cyan_placeholder = Some((clip_depth_zero_to_one, id));
        id
    }

    #[cfg(test)]
    pub fn register_compiled_for_test(&mut self, device: &wgpu::Device, program: Compiled) -> u32 {
        let program = Arc::new(program);
        let entry = |binding: u32, size: u64| wgpu::BindGroupLayoutEntry {
            binding,
            visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
            ty: wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Uniform,
                has_dynamic_offset: true,
                min_binding_size: std::num::NonZeroU64::new(size.max(16)),
            },
            count: None,
        };
        let mut uniform_entries = Vec::new();
        uniform_entries.push(entry(
            0,
            program
                .uniform_bindings
                .first()
                .map_or(program.uniform_size.max(16) as u64, |b| b.size as u64),
        ));
        uniform_entries.push(entry(1, 16));
        for (i, b) in program.uniform_bindings.iter().enumerate().skip(1) {
            uniform_entries.push(entry(i as u32 + 1, b.size as u64));
        }
        let uniform_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("test uniforms"),
            entries: &uniform_entries,
        });
        let texture_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("test textures"),
            entries: &[],
        });
        let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("test layout"),
            bind_group_layouts: &[Some(&uniform_layout), Some(&texture_layout)],
            immediate_size: 0,
        });
        let plan: Vec<Source> = program
            .uniforms
            .iter()
            .map(|u| Source::of(&u.name))
            .collect();
        let bindings = ProgramBindings::of(&program, &plan);
        let shader_src = "@vertex fn vs() -> @builtin(position) vec4<f32> { return vec4<f32>(0.0); } @fragment fn fs() -> @location(0) vec4<f32> { return vec4<f32>(1.0); }";
        let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("test module"),
            source: wgpu::ShaderSource::Wgsl(shader_src.into()),
        });
        let has_instancing_keyword = program.keywords.iter().any(|k| k == "INSTANCING_ON");
        let gpu = ProgramGpu {
            shader: "Test/Dummy".into(),
            plan,
            bindings,
            buffer_names: Vec::new(),
            vertex_inputs: false,
            vertex_stream_mask: 0,
            sprite_color: false,
            dots: crate::dots::DotsLayout::of(&program),
            gpu_instancing: GpuInstancingLayout::of(&program),
            has_instancing_keyword,
            vertex: module.clone(),
            fragment: module,
            native_stages: None,
            depthless: None,
            program,
            uniform_layout,
            uniform_group: None,
            texture_layout,
            buffer_layout: None,
            layout,
            pipelines: HashMap::default(),
            last_pipelines: [None, None],
        };
        let id = self.programs.len() as u32;
        self.programs.push(gpu);
        self.used_mask.push(false);
        id
    }

    pub fn pipeline(
        &mut self,
        device: &wgpu::Device,
        id: u32,
        key: PipelineKey,
    ) -> Result<wgpu::RenderPipeline, String> {
        let gpu = &mut self.programs[id as usize];
        if let Some((cached_key, p)) = &gpu.last_pipelines[0]
            && *cached_key == key
        {
            return Ok(p.clone());
        }
        if let Some((cached_key, p)) = &gpu.last_pipelines[1]
            && *cached_key == key
        {
            let p = p.clone();
            gpu.last_pipelines.swap(0, 1);
            return Ok(p);
        }
        if let Some(p) = gpu.pipelines.get(&key) {
            let p = p.clone();
            gpu.last_pipelines[1] = gpu.last_pipelines[0].take();
            gpu.last_pipelines[0] = Some((key, p.clone()));
            return Ok(p);
        }
        if let Some(reason) = self.failed_pipelines.get(&(id, key)) {
            return Err(reason.clone());
        }
        match build_render_pipeline_for_program(
            device,
            &gpu.shader,
            &gpu.layout,
            &gpu.vertex,
            &gpu.fragment,
            &gpu.program,
            gpu.vertex_stream_mask,
            gpu.native_stages.as_ref(),
            gpu.depthless.as_ref(),
            key,
            self.pipeline_cache.as_deref(),
        ) {
            Ok((pipeline, depthless)) => {
                if let Some(d) = depthless {
                    gpu.depthless = Some(d);
                }
                gpu.pipelines.insert(key, pipeline.clone());
                gpu.last_pipelines[1] = gpu.last_pipelines[0].take();
                gpu.last_pipelines[0] = Some((key, pipeline.clone()));
                Ok(pipeline)
            }
            Err((reason, depthless)) => {
                if let Some(d) = depthless {
                    gpu.depthless = Some(d);
                }
                self.failed_pipelines.insert((id, key), reason.clone());
                Err(reason)
            }
        }
    }

    /// Non-blocking pipeline lookup when asynchronous compilation is enabled.
    ///
    /// Hits the zero-allocation MRU / HashMap cache on steady-state draws; on a miss on backends
    /// supporting thread-safe pipeline creation (Vulkan/Metal/DX12), enqueues a deduplicated
    /// background pipeline creation job and returns [`PipelineLookup::Pending`].
    pub fn pipeline_async(
        &mut self,
        device: &wgpu::Device,
        id: u32,
        key: PipelineKey,
    ) -> crate::async_shader::PipelineLookup {
        use crate::async_shader::{PipelineJob, PipelineLookup};
        let gpu = &mut self.programs[id as usize];
        if let Some((cached_key, p)) = &gpu.last_pipelines[0]
            && *cached_key == key
        {
            return PipelineLookup::Ready(p.clone());
        }
        if let Some((cached_key, p)) = &gpu.last_pipelines[1]
            && *cached_key == key
        {
            let p = p.clone();
            gpu.last_pipelines.swap(0, 1);
            return PipelineLookup::Ready(p);
        }
        if let Some(p) = gpu.pipelines.get(&key) {
            let p = p.clone();
            gpu.last_pipelines[1] = gpu.last_pipelines[0].take();
            gpu.last_pipelines[0] = Some((key, p.clone()));
            return PipelineLookup::Ready(p);
        }
        if let Some(reason) = self.failed_pipelines.get(&(id, key)) {
            return PipelineLookup::Failed(reason.clone());
        }
        if !self.async_pool.is_enabled() || !self.worker_gpu_create_allowed {
            return match self.pipeline(device, id, key) {
                Ok(p) => PipelineLookup::Ready(p),
                Err(why) => PipelineLookup::Failed(why),
            };
        }
        if self.async_pool.is_pipeline_in_flight(id, &key) {
            return PipelineLookup::Pending;
        }
        let gpu = &self.programs[id as usize];
        self.async_pool.enqueue_pipeline(PipelineJob {
            id,
            key,
            shader: gpu.shader.clone(),
            device: device.clone(),
            layout: gpu.layout.clone(),
            vertex: gpu.vertex.clone(),
            fragment: gpu.fragment.clone(),
            program: Arc::clone(&gpu.program),
            vertex_stream_mask: gpu.vertex_stream_mask,
            native_stages: gpu.native_stages.clone(),
            existing_depthless: gpu.depthless.clone(),
            pipeline_cache: self.pipeline_cache.clone(),
        });
        PipelineLookup::Pending
    }
}
