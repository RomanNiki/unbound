//! Renderer construction, deferred batching/hazard flushing, staging uploads, and resource apply.

use super::*;

/// Maximum coalesced CPU-to-GPU staging payload accumulated in a single deferred batch before
/// forcing a submission, bounding transient upload memory on large loads or offscreen runs while
/// keeping dynamic particle-heavy frames inside the reusable `StagingRing`.
pub(super) const MAX_STAGING_BATCH_BYTES: usize = 32 * 1024 * 1024;
/// Largest individual buffer upload coalesced through the shared staging buffer; larger single
/// uploads write directly via `wgpu::Queue::write_buffer` so the reusable staging buffer does not
/// grow to hold one-off giant assets.
pub(super) const MAX_COALESCED_UPLOAD_BYTES: usize = 4 * 1024 * 1024;
/// Maximum queued operations in a deferred mid-frame batch before forcing a submission (bounds
/// memory for offscreen workloads that do not issue `Command::EndFrame`).
pub(super) const MAX_DEFERRED_OPS: usize = 8192;
/// Maximum per-draw uniform slots in a deferred mid-frame batch before forcing a submission.
pub(super) const MAX_DEFERRED_UNIFORMS: usize = 65_536;
/// Oversized reusable staging buffers above this threshold are released after idle frames.
pub(super) const STAGING_HIGH_WATER_BYTES: u64 = 1024 * 1024;
/// Idle frames before an oversized reusable staging buffer is released.
pub(super) const STAGING_HIGH_WATER_IDLE_FRAMES: u64 = 8;
/// Maximum pooled `Pass::items` vectors retained across frames for FIFO per-pass reuse.
pub(super) const MAX_POOLED_PASS_ITEMS: usize = 32;
/// Maximum retained capacity of one pooled `Pass::items` vector (prevents one-off giant spikes).
pub(super) const MAX_POOLED_PASS_ITEM_CAP: usize = 16_384;
/// Maximum retained capacity of `passes_scratch`.
pub(super) const MAX_POOLED_PASSES_CAP: usize = 512;
/// Idle frames before transient feedback/repack/resolve helper GPU resources are released.
pub(super) const TRANSIENT_GPU_CACHE_IDLE_FRAMES: u64 = 60;
/// Idle frames before unused GrabPass/framebuffer-fetch textures are released from VRAM.
pub(super) const GRAB_TEXTURE_IDLE_FRAMES: u64 = 120;
/// Maximum detached dynamic mesh buffers retained in the cross-frame reuse pool.
const MAX_POOLED_MESH_BUFFERS: usize = 32;
/// Maximum total VRAM bytes held in the detached dynamic mesh buffer pool.
const MAX_POOLED_MESH_BUFFER_BYTES: u64 = 16 * 1024 * 1024;

const MESH_VERTEX_USAGE: wgpu::BufferUsages = wgpu::BufferUsages::VERTEX
    .union(wgpu::BufferUsages::STORAGE)
    .union(wgpu::BufferUsages::COPY_SRC);
const MESH_EXTRA_USAGE: wgpu::BufferUsages =
    wgpu::BufferUsages::VERTEX.union(wgpu::BufferUsages::STORAGE);
const MESH_INDEX_USAGE: wgpu::BufferUsages =
    wgpu::BufferUsages::INDEX.union(wgpu::BufferUsages::STORAGE);

/// GPU-to-GPU static vertex section copy scheduled when detaching a deformed mesh mid-frame.
pub(super) struct MeshSectionCopy {
    pub(super) source: wgpu::Buffer,
    pub(super) destination: wgpu::Buffer,
    pub(super) offset: u64,
    pub(super) size: u64,
}

/// A range of bytes uploaded once per submission via [`staging::StagingRing`] and copied
/// into `destination` in exact command-stream order inside the same `wgpu::CommandEncoder`.
/// A mapped `StagingRing` chunk written directly during pre-pass mesh uploads (eliminating the
/// CPU `pre_stage_uploads` -> mapped staging double-copy in `encode_frame`).
pub(super) struct DirectPreStageChunk {
    pub(super) chunk: staging::AcquiredChunk,
    pub(super) written: u64,
}

/// A buffer copy sourced from [`UnityRenderer::pre_stage_direct_chunks`].
pub(super) struct DirectPreStageCopy {
    pub(super) chunk_idx: usize,
    pub(super) src_offset: u64,
    pub(super) destination: wgpu::Buffer,
    pub(super) dst_offset: u64,
    pub(super) size: u64,
}

pub(super) struct StageCopy {
    pub(super) staging_offset: u64,
    pub(super) destination: wgpu::Buffer,
    pub(super) destination_offset: u64,
    pub(super) size: u64,
}

impl StageCopy {
    pub(super) fn append(
        staging: &mut Vec<u8>,
        destination: &wgpu::Buffer,
        destination_offset: u64,
        data: &[u8],
        padded_len: usize,
    ) -> Self {
        let staging_offset = staging.len() as u64;
        staging.extend_from_slice(data);
        if padded_len > data.len() {
            staging.resize(staging.len() + (padded_len - data.len()), 0);
        }
        Self {
            staging_offset,
            destination: destination.clone(),
            destination_offset,
            size: padded_len as u64,
        }
    }

    pub(super) fn encode(
        &self,
        encoder: &mut wgpu::CommandEncoder,
        staging: &wgpu::Buffer,
        base_offset: u64,
    ) {
        encoder.copy_buffer_to_buffer(
            staging,
            base_offset + self.staging_offset,
            &self.destination,
            self.destination_offset,
            self.size,
        );
    }
}

/// An indirect draw's arguments copied on the GPU, after the work before the draw, into its
/// slot of [`IndirectArgsPool`], zeroing `startInstance` when the device's raw `SV_InstanceID`
/// starts at 0 (`!DeviceConventions::indirect_instance_id_from_start`: OpenGL Core and Metal;
/// `tests/projects/cmdbuffers` `render.indexed.startinstance.*`, `tests/projects/renderindirectwrapw`).
/// On Vulkan, raw `SV_InstanceID` includes `startInstance` (matching `UnityIndirect.cginc`'s
/// `SHADER_API_VULKAN` helpers), so the arguments are kept intact. The caller's buffer keeps its
/// arguments for the shader's `unity_IndirectDrawArgs` reads. Where `SV_VertexID` counts from the
/// draw's first vertex (`DeviceConventions::vertex_id_from_draw_start`), the base vertex (indexed)
/// or start vertex is zeroed too for programs that read no vertex inputs.
pub(super) struct ArgsCopy {
    pub(super) source: wgpu::Buffer,
    pub(super) source_offset: u64,
    pub(super) destination: wgpu::Buffer,
    pub(super) destination_offset: u64,
    pub(super) indexed: bool,
    pub(super) zero_first_vertex: bool,
    pub(super) zero_start_instance: bool,
}

impl ArgsCopy {
    pub(super) fn encode(&self, encoder: &mut wgpu::CommandEncoder) {
        // Indexed: index count, instance count, first index, base vertex, start instance (20 B);
        // non-indexed: vertex count, instance count, first vertex, start instance (16 B).
        // `IndirectArgsPool::clear_used_ranges` zeroes every allocated slot once at the start of
        // the encoder, so trailing zeroed words (`start_instance` and, right before it,
        // `first_vertex` / `base_vertex`) only need to be omitted from the copy length.
        let size = if self.indexed { INDIRECT_ARGS_SLOT } else { 16 };
        let counts = size - INDIRECT_START_INSTANCE_SIZE;
        if self.zero_start_instance {
            let copy_len = if self.zero_first_vertex {
                counts - INDIRECT_FIRST_VERTEX_SIZE
            } else {
                counts
            };
            encoder.copy_buffer_to_buffer(
                &self.source,
                self.source_offset,
                &self.destination,
                self.destination_offset,
                copy_len,
            );
        } else if self.zero_first_vertex {
            let prefix = counts - INDIRECT_FIRST_VERTEX_SIZE;
            encoder.copy_buffer_to_buffer(
                &self.source,
                self.source_offset,
                &self.destination,
                self.destination_offset,
                prefix,
            );
            encoder.copy_buffer_to_buffer(
                &self.source,
                self.source_offset + counts,
                &self.destination,
                self.destination_offset + counts,
                INDIRECT_START_INSTANCE_SIZE,
            );
        } else {
            encoder.copy_buffer_to_buffer(
                &self.source,
                self.source_offset,
                &self.destination,
                self.destination_offset,
                size,
            );
        }
    }
}

/// The base vertex and first bound vertex of a direct draw whose `SV_VertexID` must read the
/// index alone (`DeviceConventions::vertex_id_from_draw_start`; a non-indexed draw's start vertex
/// is its shape's base vertex here): a program that reads no vertex inputs draws without the
/// base vertex, which moves nothing else for it; one that does binds its vertex buffers from a
/// positive base vertex inside them (`vertices`), the same vertices with ids from the index. A
/// negative base vertex, or one past the buffers, stays added to the id (unmeasured).
pub(super) fn first_vertex_binding(
    base_vertex: i32,
    vertex_inputs: bool,
    vertices: u64,
) -> (i32, u32) {
    match base_vertex {
        0 => (0, 0),
        _ if !vertex_inputs => (0, 0),
        b if b > 0 && (b as u64) < vertices => (0, b as u32),
        b => (b, 0),
    }
}

/// The bytes of an indirect draw's base vertex (indexed) or start vertex argument.
pub(super) const INDIRECT_FIRST_VERTEX_SIZE: u64 = 4;

/// The bytes of an indirect draw's start instance argument.
pub(super) const INDIRECT_START_INSTANCE_SIZE: u64 = 4;
/// One slot of [`IndirectArgsPool`]: the indexed arguments' 20 bytes (the others use 16).
pub(super) const INDIRECT_ARGS_SLOT: u64 = 20;

/// Key deduplicating sanitized indirect draw argument copies within a single submission.
pub(super) type IndirectArgsCacheKey = (u64, u64, u64, bool, bool, bool);

/// The arguments buffer every indirect draw of a submission draws from, one slot each, grown by
/// doubling; slots are reused by the next submission, which the queue runs after this one.
#[derive(Default)]
pub(super) struct IndirectArgsPool {
    pub(super) buffer: Option<wgpu::Buffer>,
    pub(super) used: u64,
    /// Smaller buffers outgrown earlier in the same submission whose used prefix still needs
    /// bulk zeroing before their `ArgsCopy`s run.
    pub(super) retired_to_zero: Vec<(wgpu::Buffer, u64)>,
    /// Per-submission cache from `(args_handle, revision, offset, indexed, zero_first_vertex,
    /// zero_start_instance)` to the already-scheduled sanitized `(buffer, offset)`.
    pub(super) cache: HashMap<IndirectArgsCacheKey, (wgpu::Buffer, u64)>,
}

impl IndirectArgsPool {
    /// The next slot: its buffer and byte offset.
    pub(super) fn slot(&mut self, device: &wgpu::Device) -> (wgpu::Buffer, u64) {
        let offset = self.used * INDIRECT_ARGS_SLOT;
        if self
            .buffer
            .as_ref()
            .is_none_or(|b| b.size() < offset + INDIRECT_ARGS_SLOT)
        {
            if let Some(old) = self.buffer.take()
                && self.used > 0
            {
                self.retired_to_zero
                    .push((old, self.used * INDIRECT_ARGS_SLOT));
            }
            // Draws planned before keep the smaller buffer they copied into.
            let slots = (self.used + 1).next_power_of_two().max(64);
            self.buffer = Some(device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("unbound indirect args"),
                size: slots * INDIRECT_ARGS_SLOT,
                usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::INDIRECT,
                mapped_at_creation: false,
            }));
            self.used = 0;
        }
        let offset = self.used * INDIRECT_ARGS_SLOT;
        self.used += 1;
        (self.buffer.clone().unwrap(), offset)
    }

    /// Zeroes every slot allocated during this submission once at encoder start so individual
    /// `ArgsCopy`s never emit per-draw `clear_buffer` blits.
    pub(super) fn clear_used_ranges(&mut self, encoder: &mut wgpu::CommandEncoder) {
        for (buf, bytes) in self.retired_to_zero.drain(..) {
            if bytes > 0 {
                encoder.clear_buffer(&buf, 0, Some(bytes));
            }
        }
        if self.used > 0
            && let Some(buf) = &self.buffer
        {
            encoder.clear_buffer(buf, 0, Some(self.used * INDIRECT_ARGS_SLOT));
        }
    }

    pub(super) fn reset(&mut self) {
        self.used = 0;
        self.retired_to_zero.clear();
        self.cache.clear();
    }
}

/// Copies `bytes` into `shadow` at `destination_offset`, returning `false` without panicking
/// if the offset overflows or the target range exceeds `shadow.len()`.
pub(super) fn copy_into_shadow_checked(
    shadow: &mut [u8],
    destination_offset: u64,
    bytes: &[u8],
) -> bool {
    let Some(start) = usize::try_from(destination_offset).ok() else {
        return false;
    };
    let Some(end) = start.checked_add(bytes.len()) else {
        return false;
    };
    let Some(target) = shadow.get_mut(start..end) else {
        return false;
    };
    target.copy_from_slice(bytes);
    true
}

impl UnityRenderer {
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        adapter: wgpu::Adapter,
        device: wgpu::Device,
        queue: wgpu::Queue,
        resolver: Resolver,
        mut compiled: compiled::CompiledPrograms,
        presented: Arc<Mutex<Option<Presented>>>,
        conventions: DeviceConventions,
        rendering_measured: bool,
        pipeline_cache: Option<Arc<crate::vulkan_pipeline_cache::VulkanPipelineCache>>,
    ) -> Self {
        let adapter_info = adapter.get_info();
        compiled.set_worker_gpu_create_allowed(adapter_info.backend != wgpu::Backend::Gl);
        let vulkan_timing = vulkan_timing::VulkanFrameTiming::new(&device, &queue, &adapter_info);
        let pipelines = Pipelines::new(&device, pipeline_cache.clone());
        let mipmaps = mipmaps::Mipmaps::with_pipeline_cache(pipeline_cache.clone());
        let defaults = resources::default_textures(&device, &queue);
        let readback_hub = readback::AsyncReadbackHub::new(device.clone());
        let downlevel = adapter.get_downlevel_capabilities().flags;
        let indirect_execution = downlevel.contains(wgpu::DownlevelFlags::INDIRECT_EXECUTION);
        let view_formats_supported = downlevel.contains(wgpu::DownlevelFlags::VIEW_FORMATS);
        #[cfg(target_os = "linux")]
        let vulkan_plugins = (unbound_graphics::current_device()
            == unbound_compat::GraphicsDevice::Vulkan)
            .then(|| plugins_vulkan::VulkanPlugins::new(&device, &queue))
            .flatten();
        #[cfg(any(target_os = "macos", target_os = "ios"))]
        let metal_plugins = (unbound_graphics::current_device()
            == unbound_compat::GraphicsDevice::Metal)
            .then(|| plugins_metal::MetalPlugins::new(&device, &queue))
            .flatten();
        #[cfg(target_os = "macos")]
        let metal_timing = (unbound_graphics::current_device()
            == unbound_compat::GraphicsDevice::Metal)
            .then(|| metal_timing::MetalFrameTiming::new(&device, &queue))
            .flatten();
        #[cfg(target_os = "macos")]
        let metal_fence_queue = metal_timing::MetalFenceSignaler::new(&queue);
        UnityRenderer {
            gpu: GpuContext {
                adapter,
                device,
                queue,
                pipeline_cache,
                conventions,
                stored_depth_reads: resources::stored_depth_reads(&adapter_info),
                warn_stored_depth_fallback: resources::warns_stored_depth_fallback(&adapter_info),
                is_gles: adapter_info.backend == wgpu::Backend::Gl,
                indirect_execution,
                view_formats_supported,
                vulkan_strict_shadow_compare: rendering_measured
                    && unbound_graphics::current_device() == unbound_compat::GraphicsDevice::Vulkan,
                plugins: Default::default(),
                #[cfg(target_os = "linux")]
                vulkan_plugins,
                #[cfg(any(target_os = "macos", target_os = "ios"))]
                metal_plugins,
                #[cfg(target_os = "macos")]
                metal_timing,
                #[cfg(target_os = "macos")]
                metal_fence_queue,
                vulkan_timing,
                #[cfg(any(target_os = "macos", target_os = "ios"))]
                plugin_target_drawn: false,
                #[cfg(any(target_os = "macos", target_os = "ios"))]
                plugin_redirect: Default::default(),
                frames_completed: Default::default(),
                plugin_pass_open: false,
                fence_issued: 0,
                fence_completed: Arc::new(std::sync::atomic::AtomicU64::new(0)),
                submit_count: 0,
            },
            resources: ResourceTables {
                meshes: HashMap::default(),
                mesh_buffers: HashMap::default(),
                mesh_buffer_meshes: Default::default(),
                mesh_build_scratch: Vec::new(),
                mesh_buffer_pool: Vec::new(),
                mesh_buffer_pool_bytes: 0,
                zero_extra: None,
                textures: HashMap::default(),
                full_resolution: HashMap::default(),
                texture_mip_biases: HashMap::default(),
                texture_mip_limits: HashMap::default(),
                mipmap_limit: 0,
                defaults: defaults.into_iter().collect(),
                dim_defaults: HashMap::default(),
                depth_default: [None, None],
                integer_defaults: [None, None],
                integer_array_defaults: HashMap::default(),
                samplers: HashMap::default(),
                materials: HashMap::default(),
                buffers: HashMap::default(),
                empty_storage: None,
                anisotropy: [1, 9, 16],
                generation: 1,
                readback: Default::default(),
                readback_hub,
            },
            shaders: ShaderAndBindingCache {
                resolver,
                pipelines,
                compiled,
                error_program: None,
                mipmaps,
                kernels: Default::default(),
                compute_bindings: Default::default(),
                unaligned_count: None,
                framebuffer_resolve_layout: None,
                framebuffer_resolve_pipelines: Default::default(),
                framebuffer_resolve_groups: Vec::new(),
                depth_copy_pipelines: std::array::from_fn(|_| None),
                packed_bits_pipelines: HashMap::default(),
                depth_blit_pipelines: HashMap::default(),
                desaturate_pipelines: HashMap::default(),
                desaturate_scratch: None,
                desaturate_scratch_gen: 0,
                desaturate_uniform: None,
                desaturate_bind_group: None,
                selection_outline_pipelines: HashMap::default(),
                selection_outline_uniform: None,
                selection_outline_bind_group: None,
                bit_views: HashMap::default(),
                stencil_views: HashMap::default(),
                depth_main_groups: HashMap::default(),
                program_texture_groups: Default::default(),
                program_buffer_groups: Default::default(),
                fast_buffer_bgs: Default::default(),
                texture_group_epoch: 1,
                buffer_group_epoch: 1,
            },
            targets: RenderTargetState {
                screens: [None, None, None, None],
                screen_slot: 0,
                prev_screen_slot: None,
                last_scene_slot: None,
                last_game_slot: None,
                screen_size: (1, 1),
                screen_touched: false,
                in_screen_frame: false,
                screen_in_pending_batch: false,
                screen_stand_in: 0,
                target_handles: (0, 0),
                target_extra_handles: Vec::new(),
                target_generation: 1,
                target_resolved_generation: 0,
                target_resolved_color_space: -1,
                target_resolved_no_srgb_write: false,
                target_resolved_gamma_framebuffer_srgb: false,
                target_resolved_screen_slot: usize::MAX,
                target_resolved_screen_size: (0, 0),
                target_resolved_stand_in: u64::MAX,
                active_target_marked: (0, 0),
                pending_mips: Default::default(),
                pending_packed: Default::default(),
                resolve_history: Default::default(),
                resolve_targets: Default::default(),
                framebuffer_dirty: true,
                depth_target: None,
                repack_textures: Vec::new(),
                feedback_copies: HashMap::default(),
                grabs: GrabSlots::default(),
                grab_last_frame: HashMap::default(),
                grabbed: HashSet::default(),
                color_space: 0,
                default_rendering_layer: 1,
            },
            batch: DrawBatchAndStagingState {
                deferred_passes: Vec::new(),
                passes_scratch: Vec::new(),
                pass_item_pool: VecDeque::new(),
                deferred_open: false,
                staging_uploads: Vec::new(),
                pre_stage_uploads: Vec::new(),
                pre_stage_copies: Vec::new(),
                pre_stage_direct_chunks: Vec::new(),
                pre_stage_direct_copies: Vec::new(),
                pre_stage_mesh_copies: Vec::new(),
                retired_mesh_buffers: Vec::new(),
                pre_stage_direct_targets: Default::default(),
                pre_stage_direct_bytes: 0,
                pre_stage_buffer_handles: Default::default(),
                staging_ring: Default::default(),
                staging_high_water_frame: 0,
                pending_gles_uploads: Vec::new(),
                pending_gles_upload_bytes: 0,
                pending_mesh_handles: Default::default(),
                last_pending_mesh: 0,
                pending_texture_handles: Default::default(),
                pending_texture_storage: Default::default(),
                pending_buffer_handles: Default::default(),
                dispatch_fills: Vec::new(),
                pre_draw: Vec::new(),
                pre_copies: Vec::new(),
                depth_reads: HashMap::default(),
                texture_slot_scratch: Vec::new(),
                texture_override_scratch: Vec::new(),
                buffer_slot_scratch: Vec::new(),
                planned_scratch: Vec::new(),
                pass_indices_scratch: Vec::new(),
                #[cfg(feature = "runtime-shader-compile")]
                precompile_keywords: Vec::new(),
                instanced_fallback_overrides: Vec::new(),
                last_prop_summary: None,
                batch_id: 1,
                draw_buffer: None,
                draw_buffer_gen: 0,
                indirect_args: IndirectArgsPool::default(),
                draw_bind_group: None,
                uniforms: Vec::new(),
                white_draw_uniform: None,
                draw_color_uniforms: Default::default(),
            },
            shader_state: ShaderGlobalState {
                known_props: KnownProps::new(),
                globals: Arc::new(Vec::new()),
                globals_index: Default::default(),
                globals_revision: 0,
                globals_index_revision: u64::MAX,
                global_textures_revision: 0,
                global_buffers: Default::default(),
                cbuffer_range_names: Default::default(),
                global_buffers_revision: 0,
                shadow_buffer_count: 0,
                has_global_shadow_buffer: false,
                uav_textures: [0; 8],
                keywords: Vec::new(),
                keyword_scratch: Vec::new(),
                keyword_set: 0,
                keyword_sets: Default::default(),
                pass_tags: Vec::new(),
                pass_tags_id: 0,
                pass_tags_sets: Default::default(),
                camera_revision: 1,
                last_camera_time_bits: u32::MAX,
            },
            frame: FramePresentationAndTelemetry {
                frame_number: 0,
                presented,
                presented_scene: None,
                presented_game: None,
                published_preview: None,
                published_thumbnails: None,
                preview_generation: 0,
                fixed_game_view: false,
                frame_is_scene_view: false,
                frame_stats: crate::RenderStats::default(),
                frame_started: Instant::now(),
                frame_debug_active: false,
                frame_debug_draw_cursor: 0,
                frame_debug_executed_draws: 0,
                frame_debug_passes: Vec::new(),
                frame_debug_events: Vec::new(),
                started: Instant::now(),
                warned: Default::default(),
                multiplied_instances_warned: false,
                multiplied_past_batch_warned: false,
                traced_frames: 0,
                perf: RenderPerfAccum::default(),
            },
            state: State {
                target: None,
                viewport: [0.0; 4],
                cached_viewport: None,
                view: IDENTITY,
                projection: IDENTITY,
                cached_gpu_projection: None,
                camera: None,
                overlay: false,
                invert_culling: false,
                wireframe: false,
                point_mode: false,
                no_srgb_write: false,
                gamma_framebuffer_srgb: false,
                depth_bias: [0.0; 2],
                gizmo_draw: false,
                state_override: None,
                draw_setup: None,
                instance_multiplier: 1,
                mesh_instance: None,
                dots: None,
                dots_visible: Vec::new(),
                draw_indices: None,
                draw_shape: None,
                instanced_batch: None,
                instanced_floats: Vec::new(),
                draw_index_range: None,
            },
        }
    }

    /// Attaches separate Scene View and Game View presented slots for multi-viewport editors.
    pub fn with_viewport_slots(
        mut self,
        presented_scene: Arc<Mutex<Option<Presented>>>,
        presented_game: Arc<Mutex<Option<Presented>>>,
    ) -> Self {
        self.frame.presented_scene = Some(presented_scene);
        self.frame.presented_game = Some(presented_game);
        self
    }

    /// Attaches the shared native GPU preview texture slot for the Editor Asset Preview Pane.
    pub fn with_preview_slot(
        mut self,
        published_preview: Arc<Mutex<Option<PublishedPreviewTexture>>>,
    ) -> Self {
        self.frame.published_preview = Some(published_preview);
        self
    }

    /// Attaches the shared native GPU thumbnail ring slot for the Project Browser.
    pub fn with_thumbnail_slot(
        mut self,
        published_thumbnails: Arc<Mutex<Vec<PublishedPreviewTexture>>>,
    ) -> Self {
        self.frame.published_thumbnails = Some(published_thumbnails);
        self
    }

    /// A buffer of at least `size` zero bytes, for channels 4..7 of meshes without them.
    pub(super) fn zero_extra(&mut self, size: u64) -> wgpu::Buffer {
        zero_extra_parts(&self.gpu.device, &mut self.resources.zero_extra, size)
    }

    /// Puts a texture's new storage in place of `previous` (its texture and sampler): what
    /// referred to the previous texture is released, the new one's mips and resolve history
    /// prepared. `packet` describes it.
    pub(super) fn install_texture(
        &mut self,
        handle: u64,
        mut gpu: GpuTexture,
        previous: Option<(wgpu::Texture, SamplerKey)>,
        packet: &owned::Texture,
    ) {
        let device = self.gpu.device.clone();
        if let Some((previous, sampler)) = &previous {
            self.evict_texture_groups(handle);
            if *sampler != gpu.sampler_key {
                self.shaders.compute_bindings.release_sampler(&gpu.texture);
            }
            if *previous != gpu.texture {
                self.plugin_texture_replaced(handle, &gpu.texture);
                if !self.storage_held(previous) {
                    self.shaders.compute_bindings.release_texture(previous);
                    self.shaders.mipmaps.release(previous);
                    self.targets.pending_mips.remove(previous);
                    self.targets
                        .pending_packed
                        .retain(|(t, _, _), _| *t != *previous);
                    self.release_resolve_history(previous);
                }
                self.shaders.bit_views.retain(|(h, _), _| *h != handle);
                self.shaders.stencil_views.remove(&handle);
                self.shaders
                    .depth_main_groups
                    .retain(|(h, _), _| *h != handle);
                self.targets.feedback_copies.remove(&handle);
            }
        }
        self.prepare_resolve_history(&gpu, packet.retain_resolve, packet.dimension);
        #[cfg(target_os = "linux")]
        if let Some(plugins) = self.gpu.vulkan_plugins.as_mut() {
            plugins.release_depth_resolve(handle);
        }
        #[cfg(target_os = "linux")]
        if let Some(plugins) = self.gpu.vulkan_plugins.as_mut()
            && let (Some(source), Some(destination)) = (&gpu.depth, &gpu.native_depth)
            && source.texture().format().has_stencil_aspect()
        {
            if plugins.prepare_depth_resolve(
                &self.gpu.adapter,
                &device,
                handle,
                source,
                &destination.view,
                self.frame.frame_number + 1,
            ) {
                // Establish wgpu's initialization state before raw publication or plugin writes.
                let mut encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
                    label: Some("unbound native depth initialization"),
                });
                for view in [source, &destination.view] {
                    drop(encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                        label: Some("unbound native depth initialization"),
                        color_attachments: &[],
                        depth_stencil_attachment: Some(wgpu::RenderPassDepthStencilAttachment {
                            view,
                            depth_ops: Some(wgpu::Operations {
                                load: wgpu::LoadOp::Load,
                                store: wgpu::StoreOp::Store,
                            }),
                            stencil_ops: Some(wgpu::Operations {
                                load: wgpu::LoadOp::Load,
                                store: wgpu::StoreOp::Store,
                            }),
                        }),
                        ..Default::default()
                    }));
                }
                self.gpu.queue.submit([encoder.finish()]);
            } else {
                tracing::warn!(
                    "Unbound: Vulkan depth/stencil publication requires matching 2D attachments and sample-zero depth/stencil resolve support; stencil publication is unsupported on this device"
                );
            }
        }
        if let Some(resolve) = &mut gpu.native_depth {
            if resolve.group.is_none() {
                let (_, layout) = self.depth_blit_pipeline(
                    true,
                    1,
                    false,
                    resolve.view.texture().format(),
                    self.gpu.conventions.depth_resolve_sample(gpu.samples),
                    false,
                );
                resolve.group = Some(device.create_bind_group(&wgpu::BindGroupDescriptor {
                    label: Some("unbound native depth resolve"),
                    layout: &layout,
                    entries: &[wgpu::BindGroupEntry {
                        binding: 0,
                        resource: wgpu::BindingResource::TextureView(
                            gpu.depth_msaa.as_ref().expect("multisampled depth"),
                        ),
                    }],
                }));
            }
        }
        gpu.set_mip_base(self.mip_base(handle));
        self.resources.textures.insert(handle, gpu);
    }

    pub(super) fn warn_once(&mut self, key: WarnKey, message: impl FnOnce() -> String) {
        if self.frame.warned.insert(key) {
            tracing::warn!("{}", message());
        }
    }

    /// The buffer a draw's external indices are read from (`DrawIndices`, render protocols 8 and
    /// 10): `count` indices of `size` bytes from `first`, drawn with the base vertex of `shape` (a
    /// `DrawShape`'s, else 0; an indirect draw's arguments give their own). None, warned once,
    /// when the planned draws cannot read them safely ([`external_index_refusal`]): the draw is
    /// skipped.
    pub(super) fn external_indices(
        &mut self,
        (handle, size, first, count): (u64, u8, u32, u32),
        shape: DrawShape,
        planned: &[Planned],
    ) -> Option<wgpu::Buffer> {
        let buffer = self
            .resources
            .buffers
            .get(&handle)
            .map(|b| (b.buffer.clone(), b.size));
        let draws: Vec<DrawInputs> = planned
            .iter()
            .filter_map(|p| match p {
                Planned::Draw(d) => Some(DrawInputs {
                    vertex_inputs: self.shaders.compiled.reads_vertex_inputs(d.program.0),
                    indirect: d.indirect.is_some(),
                    vertex_bytes: u64::from(d.vertex_sections.vertices)
                        * size_of::<resources::Vertex>() as u64,
                    extra_bytes: d.extra.as_ref().map(wgpu::Buffer::size),
                }),
                _ => None,
            })
            .collect();
        let source = buffer
            .as_ref()
            .map(|(b, size)| (*size, b.usage().contains(wgpu::BufferUsages::INDEX)));
        if let Some(why) =
            external_index_refusal(source, (size, first, count), shape.base_vertex, &draws)
        {
            self.warn_once(
                WarnKey::Named(WarnKind::ExternalIndices, handle, PropName::intern(why)),
                || {
                    format!(
                        "a draw's {}-bit indices from buffer {handle}: {why}; skipped",
                        size * 8
                    )
                },
            );
            return None;
        }
        buffer.map(|(b, _)| b)
    }

    pub(super) fn mark_pending_texture(&mut self, raw: u64) {
        if raw == 0 || raw == commands::NO_TEXTURE {
            return;
        }
        let plain = handle::split(raw).0;
        if plain != 0 {
            self.batch.pending_texture_handles.insert(plain);
        }
    }

    pub(super) fn mark_active_target_textures(&mut self) {
        let key = (self.batch.batch_id, self.targets.target_generation);
        if self.targets.active_target_marked == key {
            return;
        }
        self.targets.active_target_marked = key;
        let (c, d) = self.targets.target_handles;
        self.mark_pending_texture(c);
        self.mark_pending_texture(d);
        for i in 0..self.targets.target_extra_handles.len() {
            let h = self.targets.target_extra_handles[i];
            self.mark_pending_texture(h);
        }
    }

    #[inline]
    pub(super) fn sync_msaa_targets(&mut self, target: Option<&Target>, passes: &mut Vec<Op>) {
        if self.targets.resolve_history.is_empty()
            && self.targets.resolve_targets.iter().all(Option::is_none)
        {
            return;
        }
        let next = self.msaa_targets(target);
        self.switch_msaa_targets(next, passes);
    }

    #[inline]
    pub(super) fn mark_msaa_written_if_needed(&mut self, target: &Target) {
        if !self.targets.resolve_history.is_empty() {
            self.mark_msaa_written(target);
        }
    }

    pub(super) fn has_pending_work(&self) -> bool {
        !self.batch.deferred_passes.is_empty()
            || !self.batch.pre_stage_copies.is_empty()
            || !self.batch.pre_stage_direct_copies.is_empty()
            || !self.batch.pre_stage_mesh_copies.is_empty()
    }

    pub(super) fn exceeds_pending_budget(&self, passes: &[Op]) -> bool {
        passes.len() >= MAX_DEFERRED_OPS
            || self.batch.uniforms.len() >= MAX_DEFERRED_UNIFORMS
            || self.batch.pre_stage_uploads.len()
                + self.batch.pre_stage_direct_bytes
                + self.batch.staging_uploads.len()
                >= MAX_STAGING_BATCH_BYTES
    }

    pub(super) fn reset_pending_batch(&mut self) {
        self.batch.batch_id = self.batch.batch_id.wrapping_add(1).max(1);
        self.targets.screen_in_pending_batch = false;
        self.batch.uniforms.clear();
        self.batch.white_draw_uniform = None;
        self.batch.draw_color_uniforms.clear();
        self.shaders.compute_bindings.begin();
        self.shaders.compiled.begin_frame();
        self.batch.staging_uploads.clear();
        self.batch.pre_stage_uploads.clear();
        self.batch.pre_stage_copies.clear();
        for dc in self.batch.pre_stage_direct_chunks.drain(..) {
            self.batch.staging_ring.return_mapped_unused(dc.chunk);
        }
        self.batch.pre_stage_direct_copies.clear();
        self.batch.pre_stage_mesh_copies.clear();
        self.recycle_retired_mesh_buffers();
        self.batch.pre_stage_direct_targets.clear();
        self.batch.pre_stage_direct_bytes = 0;
        self.batch.pre_stage_buffer_handles.clear();
        self.batch.pending_mesh_handles.clear();
        self.batch.last_pending_mesh = 0;
        self.batch.pending_texture_handles.clear();
        self.batch.pending_texture_storage.clear();
        self.batch.pending_buffer_handles.clear();
    }

    pub(super) fn texture_storage_pending(&self, handle: u64) -> bool {
        self.resources
            .textures
            .get(&handle)
            .is_some_and(|t| self.batch.pending_texture_storage.contains(&t.texture))
            || self
                .resources
                .full_resolution
                .get(&handle)
                .is_some_and(|f| self.batch.pending_texture_storage.contains(&f.gpu.texture))
    }

    pub(super) fn texture_upload_needs_flush(&self, handle: u64) -> bool {
        #[cfg(target_os = "linux")]
        let vulkan_shared = self
            .gpu
            .vulkan_plugins
            .as_ref()
            .is_some_and(|p| p.has_shared(handle));
        #[cfg(not(target_os = "linux"))]
        let vulkan_shared = false;
        #[cfg(any(target_os = "macos", target_os = "ios"))]
        let metal_shared = self
            .gpu
            .metal_plugins
            .as_ref()
            .is_some_and(|p| p.has_shared(handle));
        #[cfg(not(any(target_os = "macos", target_os = "ios")))]
        let metal_shared = false;
        self.batch.pending_texture_handles.contains(&handle)
            || self.texture_storage_pending(handle)
            || self.targets.target_handles.0 == handle
            || self.targets.target_handles.1 == handle
            || self.targets.target_extra_handles.contains(&handle)
            || self.targets.depth_target == Some(handle)
            || self.gpu.plugins.has_shared(handle)
            || vulkan_shared
            || metal_shared
    }

    /// Encodes and submits any unsubmitted deferred passes.
    pub fn flush_deferred(&mut self) {
        self.drain_pending_gles_uploads();
        if !self.has_pending_work() {
            return;
        }
        let mut passes = std::mem::take(&mut self.batch.deferred_passes);
        self.batch.deferred_open = false;
        self.process_packed(&mut passes);
        self.encode(passes);
        self.reset_pending_batch();
    }

    /// Maximum queued bytes of deferred GLES uploads before auto-draining under one EGL pin.
    const MAX_PENDING_GLES_UPLOAD_BYTES: usize = 32 * 1024 * 1024;
    /// Maximum count of deferred GLES uploads before auto-draining under one EGL pin.
    const MAX_PENDING_GLES_UPLOADS: usize = 256;

    /// Returns whether `upload` can be applied purely on CPU without binding an EGL/GL context.
    fn upload_is_cpu_only(upload: &Upload) -> bool {
        matches!(
            upload,
            Upload::UpdateMaterial(_, _)
                | Upload::ReleaseMaterial(_)
                | Upload::TextureMipBias(_, _)
                | Upload::TextureSampler(_, _)
        )
    }

    fn upload_approx_bytes(upload: &Upload) -> usize {
        match upload {
            Upload::UploadMesh(_, mesh) => {
                mesh.positions.len() * 12
                    + mesh.normals.len() * 12
                    + mesh.tangents.len() * 16
                    + mesh.colors.len() * 16
                    + mesh.uv.iter().map(|u| u.len() * 16).sum::<usize>()
                    + mesh.indices.len() * 4
            }
            Upload::UploadMeshPrepacked(_, mesh) => {
                mesh.vertex_bytes.len()
                    + mesh.indices.len() * 4
                    + mesh.extra_vertices.as_ref().map_or(0, |v| v.len() * 64)
            }
            Upload::UploadMeshPrepackedBatch(meshes) => meshes
                .iter()
                .map(|(_, m)| {
                    m.vertex_bytes.len()
                        + m.indices.len() * 4
                        + m.extra_vertices.as_ref().map_or(0, |v| v.len() * 64)
                })
                .sum(),
            Upload::UploadMeshDeformed {
                positions, normals, ..
            } => positions.len() * 12 + normals.len() * 12,
            Upload::UploadMeshDeformedNative { .. } => 16 * 1024,
            Upload::UploadTexture(_, tex) => tex.data.len(),
            _ => 64,
        }
    }

    fn take_pooled_mesh_buffer(
        &mut self,
        usage: wgpu::BufferUsages,
        min_size: u64,
    ) -> Option<wgpu::Buffer> {
        let max_acceptable = min_size.max(4096).saturating_mul(4);
        let mut best_idx: Option<usize> = None;
        let mut best_size = u64::MAX;
        for (idx, (u, buf)) in self.resources.mesh_buffer_pool.iter().enumerate() {
            let sz = buf.size();
            if *u == usage && sz >= min_size && sz <= max_acceptable && sz < best_size {
                best_idx = Some(idx);
                best_size = sz;
            }
        }
        best_idx.map(|idx| {
            let (_, buf) = self.resources.mesh_buffer_pool.swap_remove(idx);
            self.resources.mesh_buffer_pool_bytes = self
                .resources
                .mesh_buffer_pool_bytes
                .saturating_sub(buf.size());
            buf
        })
    }

    fn retire_mesh_buffer(&mut self, usage: wgpu::BufferUsages, buffer: wgpu::Buffer) {
        self.batch.retired_mesh_buffers.push((usage, buffer));
    }

    fn recycle_retired_mesh_buffers(&mut self) {
        for (usage, buf) in self.batch.retired_mesh_buffers.drain(..) {
            let sz = buf.size();
            if sz > MAX_COALESCED_UPLOAD_BYTES as u64 {
                continue;
            }
            while !self.resources.mesh_buffer_pool.is_empty()
                && (self.resources.mesh_buffer_pool.len() >= MAX_POOLED_MESH_BUFFERS
                    || self.resources.mesh_buffer_pool_bytes.saturating_add(sz)
                        > MAX_POOLED_MESH_BUFFER_BYTES)
            {
                let (_, evicted) = self.resources.mesh_buffer_pool.remove(0);
                self.resources.mesh_buffer_pool_bytes = self
                    .resources
                    .mesh_buffer_pool_bytes
                    .saturating_sub(evicted.size());
            }
            if self.resources.mesh_buffer_pool_bytes.saturating_add(sz)
                <= MAX_POOLED_MESH_BUFFER_BYTES
            {
                self.resources.mesh_buffer_pool_bytes =
                    self.resources.mesh_buffer_pool_bytes.saturating_add(sz);
                self.resources.mesh_buffer_pool.push((usage, buf));
            }
        }
    }

    #[inline]
    fn mesh_requires_flush(&self, handle: u64) -> bool {
        self.batch.pending_mesh_handles.contains(&handle)
            && (self.mesh_has_gpu_indices(handle)
                || self.resources.mesh_buffer_meshes.contains(&handle))
    }

    /// Drains all buffered GLES uploads inside the caller's already-pinned EGL context.
    /// Callers outside `apply()` are responsible for attributing elapsed time to `upload_us`
    /// (and `gles_drain_us` when running inside `execute()`).
    pub(super) fn drain_pending_gles_uploads_in_pin(&mut self) {
        if self.batch.pending_gles_uploads.is_empty() {
            return;
        }
        let mut queued = std::mem::take(&mut self.batch.pending_gles_uploads);
        self.batch.pending_gles_upload_bytes = 0;
        for upload in queued.drain(..) {
            self.apply_inner(upload);
        }
        if self.batch.pending_gles_uploads.is_empty() {
            if queued.capacity() > Self::MAX_PENDING_GLES_UPLOADS {
                queued.shrink_to(Self::MAX_PENDING_GLES_UPLOADS);
            }
            self.batch.pending_gles_uploads = queued;
        }
    }

    /// Drains all buffered GLES uploads under a single `with_gles_context_pinned` scope without
    /// modifying `upload_us` (used by `apply()`, which already times the whole call).
    fn drain_pending_gles_uploads_unaccounted(&mut self) {
        if self.batch.pending_gles_uploads.is_empty() {
            return;
        }
        if self.gpu.is_gles {
            let device = self.gpu.device.clone();
            crate::gl_interop::deferring_forgets(|| {
                device.with_gles_context_pinned(|| self.drain_pending_gles_uploads_in_pin())
            });
        } else {
            self.drain_pending_gles_uploads_in_pin();
        }
    }

    /// Drains all buffered GLES uploads under a single `with_gles_context_pinned` scope and
    /// attributes elapsed time to `upload_us` (never `gles_drain_us`, which is only for drains
    /// inside `execute()`).
    pub(super) fn drain_pending_gles_uploads(&mut self) {
        if self.batch.pending_gles_uploads.is_empty() {
            return;
        }
        let perf_t0 = crate::stage_profile::is_enabled().then(Instant::now);
        self.drain_pending_gles_uploads_unaccounted();
        if let Some(t0) = perf_t0 {
            self.frame.perf.upload_us += t0.elapsed().as_micros() as u64;
        }
    }

    pub(super) fn last_pass_is_native_packed(passes: &[Op]) -> bool {
        matches!(passes.last(), Some(Op::Pass(pass)) if pass.target.has_native_packed())
    }

    pub(super) fn upload_needs_flush(&self, upload: &Upload) -> bool {
        if !self.has_pending_work() {
            return false;
        }
        match upload {
            Upload::UpdateMaterial(_, _)
            | Upload::ReleaseMaterial(_)
            | Upload::ReleaseMesh(_)
            | Upload::TextureMipBias(_, _)
            | Upload::TextureMipLimit(_, _, _)
            | Upload::TextureSampler(_, _) => false,
            Upload::UploadMesh(handle, _)
            | Upload::UploadMeshPrepacked(handle, _)
            | Upload::UploadMeshDeformed { handle, .. }
            | Upload::UploadMeshDeformedNative { handle, .. } => self.mesh_requires_flush(*handle),
            Upload::UploadMeshPrepackedBatch(meshes) => meshes
                .iter()
                .any(|(handle, _)| self.mesh_requires_flush(*handle)),
            Upload::UploadTexture(handle, _) | Upload::ReleaseTexture(handle) => {
                self.texture_upload_needs_flush(*handle)
            }
        }
    }

    /// Applies a resource change.
    pub fn apply(&mut self, upload: Upload) {
        let perf_t0 = if crate::stage_profile::is_enabled() {
            match &upload {
                Upload::UploadMeshDeformed { .. } | Upload::UploadMeshDeformedNative { .. } => {
                    self.frame.perf.deforms += 1
                }
                Upload::UploadMesh(_, _)
                | Upload::UploadMeshPrepacked(_, _)
                | Upload::UploadMeshPrepackedBatch(_) => self.frame.perf.mesh_uploads += 1,
                Upload::UploadTexture(_, _) => self.frame.perf.tex_uploads += 1,
                Upload::UpdateMaterial(_, _) => self.frame.perf.mat_updates += 1,
                _ => {}
            }
            Some(Instant::now())
        } else {
            None
        };
        if self.upload_needs_flush(&upload) {
            self.flush_deferred();
        }
        if self.gpu.is_gles {
            if Self::upload_is_cpu_only(&upload) && self.batch.pending_gles_uploads.is_empty() {
                self.apply_inner(upload);
                if let Some(t0) = perf_t0 {
                    self.frame.perf.upload_us += t0.elapsed().as_micros() as u64;
                }
                return;
            }
            let bytes = Self::upload_approx_bytes(&upload);
            self.batch.pending_gles_uploads.push(upload);
            self.batch.pending_gles_upload_bytes =
                self.batch.pending_gles_upload_bytes.saturating_add(bytes);
            if self.batch.pending_gles_uploads.len() >= Self::MAX_PENDING_GLES_UPLOADS
                || self.batch.pending_gles_upload_bytes >= Self::MAX_PENDING_GLES_UPLOAD_BYTES
            {
                self.drain_pending_gles_uploads_unaccounted();
            }
        } else {
            self.apply_inner(upload);
        }
        if let Some(t0) = perf_t0 {
            self.frame.perf.upload_us += t0.elapsed().as_micros() as u64;
        }
    }

    /// Uploads mesh buffer bytes without transient `wgpu` staging buffer allocations:
    /// - When creating/growing a buffer, maps it at creation and copies directly.
    /// - When updating an existing buffer up to `MAX_COALESCED_UPLOAD_BYTES` within the current
    ///   batch's `MAX_STAGING_BATCH_BYTES` budget, coalesces the upload into `pre_stage_uploads` /
    ///   `pre_stage_copies` so the reusable [`staging::StagingRing`] carries it on the next
    ///   submission (zero per-frame `MTLBuffer` / `IOGPUResourceCreate` syscalls for dynamic
    ///   skinned and particle meshes).
    /// - Falls back to [`resources::write_buffer`] only when an oversized reused buffer exceeds the
    ///   staging budget, discarding any earlier pending staged copy targeting the same buffer so
    ///   the direct write cannot be overwritten on submission.
    /// Streams `data` directly into a mapped [`staging::StagingRing`] chunk for `buffer` at
    /// `dst_offset`, eliminating the intermediate `pre_stage_uploads` copy in `encode_frame`.
    /// Returns `false` if the write exceeds staging budgets or cannot acquire a mapped chunk.
    pub(super) fn stage_direct_write(
        &mut self,
        buffer: &wgpu::Buffer,
        dst_offset: u64,
        data: &[u8],
    ) -> bool {
        let len = data.len();
        if len == 0 {
            return true;
        }
        let aligned = len.next_multiple_of(4);
        let slot_bytes = aligned.next_multiple_of(wgpu::MAP_ALIGNMENT as usize);
        let staged_bytes = self.batch.pre_stage_uploads.len()
            + self.batch.pre_stage_direct_bytes
            + self.batch.staging_uploads.len();
        if slot_bytes > MAX_COALESCED_UPLOAD_BYTES
            || staged_bytes.saturating_add(slot_bytes) > MAX_STAGING_BATCH_BYTES
        {
            return false;
        }
        let aligned_u64 = aligned as u64;
        let slot_u64 = slot_bytes as u64;
        let end_dst = dst_offset + aligned_u64;
        // Drop any earlier staged copy whose destination range is fully overwritten by this write.
        // Fast path: when this buffer has not been direct-staged yet in this batch (typical for
        // distinct dynamic particle/trail meshes), skip the O(N) scan of `pre_stage_direct_copies`.
        let already_direct_targeted = self.batch.pre_stage_direct_targets.contains(buffer);
        if already_direct_targeted {
            self.batch.pre_stage_direct_copies.retain(|c| {
                !(c.destination == *buffer
                    && c.dst_offset >= dst_offset
                    && c.dst_offset + c.size <= end_dst)
            });
        }
        if !self.batch.pre_stage_copies.is_empty() {
            self.batch.pre_stage_copies.retain(|c| {
                !(c.destination == *buffer
                    && c.destination_offset >= dst_offset
                    && c.destination_offset + c.size <= end_dst)
            });
        }
        if !self.batch.pre_stage_mesh_copies.is_empty() {
            self.batch.pre_stage_mesh_copies.retain(|c| {
                !(c.destination == *buffer && c.offset < end_dst && c.offset + c.size > dst_offset)
            });
        }
        let need_new_chunk = self
            .batch
            .pre_stage_direct_chunks
            .last()
            .is_none_or(|c| c.chunk.buffer.size().saturating_sub(c.written) < slot_u64);
        if need_new_chunk {
            // Scale subsequent chunks in the same frame (256 KiB -> 512 KiB -> 1 MiB -> 2 MiB) so
            // heavy dynamic particle/mesh upload frames reuse a handful of larger mapped chunks
            // instead of churning dozens of 256 KiB buffers past `MAX_RETAINED_CHUNKS`.
            let min_chunk = (256 * 1024u64) << self.batch.pre_stage_direct_chunks.len().min(3);
            let req = slot_u64.max(min_chunk);
            let Some(chunk) =
                self.batch
                    .staging_ring
                    .acquire(&self.gpu.device, req, self.frame.frame_number)
            else {
                return false;
            };
            self.batch
                .pre_stage_direct_chunks
                .push(DirectPreStageChunk { chunk, written: 0 });
        }
        let chunk_idx = self.batch.pre_stage_direct_chunks.len() - 1;
        let dc = &mut self.batch.pre_stage_direct_chunks[chunk_idx];
        let src_offset = dc.written;
        let Ok(mut mapped) = dc
            .chunk
            .buffer
            .slice(src_offset..src_offset + aligned_u64)
            .get_mapped_range_mut()
        else {
            return false;
        };
        mapped.slice(..len).copy_from_slice(data);
        if aligned > len {
            mapped.slice(len..aligned).fill(0);
        }
        drop(mapped);
        // Advance by `wgpu::MAP_ALIGNMENT` (8 bytes) so subsequent `get_mapped_range_mut()`
        // calls on the same chunk stay properly aligned even after 4-byte-aligned index writes.
        dc.written += slot_u64;
        self.batch.pre_stage_direct_bytes += slot_bytes;
        if !already_direct_targeted {
            self.batch.pre_stage_direct_targets.insert(buffer.clone());
        }
        self.batch.pre_stage_direct_copies.push(DirectPreStageCopy {
            chunk_idx,
            src_offset,
            destination: buffer.clone(),
            dst_offset,
            size: aligned_u64,
        });
        true
    }

    pub(super) fn write_mesh_buffer(
        &mut self,
        existing: Option<wgpu::Buffer>,
        data: &[u8],
        usage: wgpu::BufferUsages,
        label: &str,
    ) -> wgpu::Buffer {
        let size = (data.len() as u64).max(16).next_multiple_of(4);
        match existing {
            Some(buffer) if buffer.size() >= size => {
                if !data.is_empty() {
                    if !self.batch.pre_stage_mesh_copies.is_empty() {
                        self.batch
                            .pre_stage_mesh_copies
                            .retain(|c| c.destination != buffer);
                    }
                    if self.stage_direct_write(&buffer, 0, data) {
                        return buffer;
                    }
                    // Drop any superseded pre-stage copy targeting this exact mesh buffer so
                    // repeated uploads within one batch neither double-copy nor overwrite a
                    // fallback `queue.write_buffer`.
                    self.batch
                        .pre_stage_copies
                        .retain(|c| c.destination != buffer);
                    if self.batch.pre_stage_direct_targets.remove(&buffer) {
                        self.batch
                            .pre_stage_direct_copies
                            .retain(|c| c.destination != buffer);
                    }
                    return resources::write_buffer(
                        &self.gpu.device,
                        &self.gpu.queue,
                        Some(buffer),
                        data,
                        usage,
                        label,
                    );
                }
                buffer
            }
            other => {
                // First upload allocates exact size (most meshes are static imported assets);
                // only growing an existing dynamic mesh rounds up to amortize reallocations.
                let alloc_size = resources::buffer_alloc_size(data.len(), other.is_some());
                let buffer = self.gpu.device.create_buffer(&wgpu::BufferDescriptor {
                    label: Some(label),
                    size: alloc_size,
                    usage: usage | wgpu::BufferUsages::COPY_DST,
                    mapped_at_creation: !data.is_empty(),
                });
                if !data.is_empty() {
                    let copy_len = data.len();
                    let padded = copy_len.next_multiple_of(4);
                    {
                        let mut mapped = buffer
                            .slice(0..padded as u64)
                            .get_mapped_range_mut()
                            .expect("buffer created mapped_at_creation");
                        mapped.slice(..copy_len).copy_from_slice(data);
                        if padded > copy_len {
                            mapped.slice(copy_len..padded).fill(0);
                        }
                    }
                    buffer.unmap();
                }
                buffer
            }
        }
    }

    pub(super) fn fallback_write_partial_mesh_buffer(
        &mut self,
        buf: &wgpu::Buffer,
        offset: u64,
        data: &[u8],
    ) {
        let end = offset + data.len().next_multiple_of(4) as u64;
        let has_partial_overlap = self.batch.pre_stage_copies.iter().any(|c| {
            c.destination == *buf
                && c.destination_offset < end
                && c.destination_offset + c.size > offset
                && (c.destination_offset < offset || c.destination_offset + c.size > end)
        }) || self.batch.pre_stage_direct_copies.iter().any(|c| {
            c.destination == *buf
                && c.dst_offset < end
                && c.dst_offset + c.size > offset
                && (c.dst_offset < offset || c.dst_offset + c.size > end)
        }) || self.batch.pre_stage_mesh_copies.iter().any(|c| {
            c.destination == *buf
                && c.offset < end
                && c.offset + c.size > offset
                && (c.offset < offset || c.offset + c.size > end)
        });
        if has_partial_overlap {
            // An earlier staged copy extends outside `[offset, end)` (for example a full
            // `UploadMesh` covering UV/color streams); flush it before `queue.write_buffer`.
            self.flush_deferred();
        } else {
            self.batch.pre_stage_copies.retain(|c| {
                !(c.destination == *buf
                    && c.destination_offset >= offset
                    && c.destination_offset + c.size <= end)
            });
            self.batch.pre_stage_direct_copies.retain(|c| {
                !(c.destination == *buf && c.dst_offset >= offset && c.dst_offset + c.size <= end)
            });
            if !self.batch.pre_stage_mesh_copies.is_empty() {
                self.batch.pre_stage_mesh_copies.retain(|c| {
                    !(c.destination == *buf && c.offset >= offset && c.offset + c.size <= end)
                });
            }
        }
        self.gpu.queue.write_buffer(buf, offset, data);
    }

    fn apply_prepacked_mesh(
        &mut self,
        handle: u64,
        mut mesh: crate::protocol::owned::PrepackedMesh,
    ) {
        let _mesh_scope = crate::stage_profile::scope_mesh();
        let detached = self.batch.pending_mesh_handles.remove(&handle);
        if detached && self.batch.last_pending_mesh == handle {
            self.batch.last_pending_mesh = 0;
        }
        // Steady-state fast path for dynamic particle/trail meshes whose existing GPU buffers
        // already cover the new upload: stage directly in place without removing/reinserting the
        // `GpuMesh`, allocating a fresh `Vec<SubMesh>`, or churning `wgpu::Buffer` handles.
        let v_len = mesh.vertex_bytes.len();
        let v_aligned = v_len.next_multiple_of(4);
        let v_slot = v_aligned.next_multiple_of(wgpu::MAP_ALIGNMENT as usize);
        let v_size = (v_aligned as u64).max(16);
        let idx_bytes: &[u8] = bytemuck::cast_slice(&mesh.indices);
        let i_len = idx_bytes.len();
        let i_aligned = i_len.next_multiple_of(4);
        let i_slot = i_aligned.next_multiple_of(wgpu::MAP_ALIGNMENT as usize);
        let i_size = (i_aligned as u64).max(16);
        let staged_bytes = self.batch.pre_stage_uploads.len()
            + self.batch.pre_stage_direct_bytes
            + self.batch.staging_uploads.len();
        let both_fit_staging = v_slot <= MAX_COALESCED_UPLOAD_BYTES
            && i_slot <= MAX_COALESCED_UPLOAD_BYTES
            && staged_bytes.saturating_add(v_slot).saturating_add(i_slot)
                <= MAX_STAGING_BATCH_BYTES;
        if !detached
            && both_fit_staging
            && mesh.extra_vertices.is_none()
            && !self.mesh_has_gpu_indices(handle)
            && let Some((vertex_buf, index_buf)) =
                self.resources.meshes.get(&handle).and_then(|m| {
                    if m.extra.is_none() && m.vertex.size() >= v_size && m.index.size() >= i_size {
                        Some((m.vertex.clone(), m.index.clone()))
                    } else {
                        None
                    }
                })
        {
            // A full prepacked upload replaces the entire vertex layout (including `v_len == 0`),
            // so drop any queued `pre_stage_mesh_copies` targeting `vertex_buf` before staging.
            if !self.batch.pre_stage_mesh_copies.is_empty() {
                self.batch
                    .pre_stage_mesh_copies
                    .retain(|c| c.destination != vertex_buf);
            }
            let v_ok = v_len == 0 || self.stage_direct_write(&vertex_buf, 0, &mesh.vertex_bytes);
            if v_ok {
                let i_ok = i_len == 0 || self.stage_direct_write(&index_buf, 0, idx_bytes);
                if !i_ok {
                    // Vertex upload already succeeded in place; fall back only for the index
                    // buffer without duplicating the staged vertex copy.
                    self.batch
                        .pre_stage_copies
                        .retain(|c| c.destination != index_buf);
                    if self.batch.pre_stage_direct_targets.remove(&index_buf) {
                        self.batch
                            .pre_stage_direct_copies
                            .retain(|c| c.destination != index_buf);
                    }
                    let _ = resources::write_buffer(
                        &self.gpu.device,
                        &self.gpu.queue,
                        Some(index_buf),
                        idx_bytes,
                        MESH_INDEX_USAGE,
                        "unbound indices",
                    );
                }
                self.invalidate_mesh_buffers(handle, false);
                if let Some(existing) = self.resources.meshes.get_mut(&handle) {
                    existing.sections = mesh.sections;
                    existing.all_positions_zero = mesh.all_positions_zero;
                    let sub = resources::SubMesh {
                        start: 0,
                        count: mesh.index_count,
                        quad_start: 0,
                        quad_count: 0,
                        base_vertex: 0,
                        topology: resources::Topology::Triangles,
                    };
                    if existing.submeshes.len() == 1 {
                        existing.submeshes[0] = sub;
                    } else {
                        existing.submeshes.clear();
                        existing.submeshes.push(sub);
                    }
                }
                crate::protocol::owned::recycle_prepacked_mesh(mesh);
                return;
            }
        }

        let old = self.resources.meshes.remove(&handle);
        let (old_vertex, old_extra, old_index) = match old {
            Some(m) => (Some(m.vertex), m.extra, Some(m.index)),
            None => (None, None, None),
        };
        let (reuse_vertex, reuse_extra, reuse_index) = if detached {
            if let Some(b) = old_vertex {
                self.retire_mesh_buffer(MESH_VERTEX_USAGE, b);
            }
            if let Some(b) = old_extra {
                self.retire_mesh_buffer(MESH_EXTRA_USAGE, b);
            }
            if let Some(b) = old_index {
                self.retire_mesh_buffer(MESH_INDEX_USAGE, b);
            }
            let extra_need = mesh.extra_vertices.as_ref().map(|e| {
                (std::mem::size_of_val(e.as_slice()) as u64)
                    .max(16)
                    .next_multiple_of(4)
            });
            (
                self.take_pooled_mesh_buffer(MESH_VERTEX_USAGE, v_size),
                extra_need.and_then(|sz| self.take_pooled_mesh_buffer(MESH_EXTRA_USAGE, sz)),
                self.take_pooled_mesh_buffer(MESH_INDEX_USAGE, i_size),
            )
        } else {
            (old_vertex, old_extra, old_index)
        };
        let extra = mesh.extra_vertices.take().map(|e| {
            self.write_mesh_buffer(
                reuse_extra,
                bytemuck::cast_slice(&e),
                MESH_EXTRA_USAGE,
                "unbound extra vertices",
            )
        });
        let vertex = self.write_mesh_buffer(
            reuse_vertex,
            &mesh.vertex_bytes,
            MESH_VERTEX_USAGE,
            "unbound vertices",
        );
        let keep_gpu_indices = !detached
            && self.mesh_has_gpu_indices(handle)
            && reuse_index
                .as_ref()
                .is_some_and(|buffer| buffer.size() >= (mesh.indices.len() as u64 * 4).max(16));
        self.invalidate_mesh_buffers(handle, keep_gpu_indices);
        let index = if keep_gpu_indices {
            reuse_index.unwrap()
        } else {
            self.write_mesh_buffer(
                reuse_index,
                bytemuck::cast_slice(&mesh.indices),
                MESH_INDEX_USAGE,
                "unbound indices",
            )
        };
        let submeshes = vec![resources::SubMesh {
            start: 0,
            count: mesh.index_count,
            quad_start: 0,
            quad_count: 0,
            base_vertex: 0,
            topology: resources::Topology::Triangles,
        }];
        let sections = mesh.sections;
        let all_positions_zero = mesh.all_positions_zero;
        crate::protocol::owned::recycle_prepacked_mesh(mesh);
        self.resources.meshes.insert(
            handle,
            GpuMesh {
                vertex,
                sections,
                extra,
                index,
                submeshes,
                all_positions_zero,
            },
        );
    }

    /// Directly streams native skinning output slices into an existing mesh's vertex buffer
    /// without intermediate heap `Vec` allocations. On GLES backends, queues a lightweight
    /// `UploadMeshDeformedNative` entry drained inside the single pinned EGL context scope.
    /// Returns `Some(staged_bytes)` if handled directly, or `None` to fall back to `UploadMeshDeformed`.
    pub fn try_apply_mesh_deformed_native(
        &mut self,
        handle: u64,
        skin_output_id: u64,
    ) -> Option<usize> {
        if self.gpu.is_gles {
            let staged = unbound_world::skinning::with_deformed_output(
                skin_output_id,
                |positions, normals, tangents| {
                    if let Ok(mut cache) = unbound_world::sprite_batch::global_cache().write() {
                        cache.update_mesh_deformed(handle, positions, normals, tangents);
                    }
                    positions.len().saturating_mul(
                        size_of::<resources::PositionVertex>()
                            + size_of::<resources::NormalTangentVertex>(),
                    )
                },
            )?;
            self.apply(Upload::UploadMeshDeformedNative {
                handle,
                skin_output_id,
            });
            return Some(staged);
        }
        let perf_t0 = if crate::stage_profile::is_enabled() {
            self.frame.perf.deforms += 1;
            Some(Instant::now())
        } else {
            None
        };
        if self.has_pending_work() && self.mesh_requires_flush(handle) {
            self.flush_deferred();
        }
        let staged = unbound_world::skinning::with_deformed_output(
            skin_output_id,
            |positions, normals, tangents| {
                if let Ok(mut cache) = unbound_world::sprite_batch::global_cache().write() {
                    cache.update_mesh_deformed(handle, positions, normals, tangents);
                }
                self.apply_mesh_deformed_slices(handle, positions, normals, tangents);
                positions.len().saturating_mul(
                    size_of::<resources::PositionVertex>()
                        + size_of::<resources::NormalTangentVertex>(),
                )
            },
        )
        .unwrap_or(0);
        if let Some(t0) = perf_t0 {
            self.frame.perf.upload_us += t0.elapsed().as_micros() as u64;
        }
        Some(staged)
    }

    fn apply_mesh_deformed_slices(
        &mut self,
        handle: u64,
        positions: &[[f32; 3]],
        normals: &[[f32; 3]],
        tangents: &[[f32; 4]],
    ) {
        let _mesh_scope = crate::stage_profile::scope_mesh();
        let n = positions.len();
        let target = self.resources.meshes.get_mut(&handle).and_then(|m| {
            if m.sections.vertices == n as u32 && m.vertex.size() >= m.sections.total_bytes {
                m.all_positions_zero = positions
                    .iter()
                    .all(|p| p[0] == 0.0 && p[1] == 0.0 && p[2] == 0.0);
                Some((m.vertex.clone(), m.sections))
            } else {
                None
            }
        });
        if let Some((mut vertex_buf, sections)) = target {
            if n > 0 {
                // Only remove from `pending_mesh_handles` when actually detaching and writing the
                // deformed slices; skipped/empty deforms leave the existing in-flight buffer bound.
                let detached = self.batch.pending_mesh_handles.remove(&handle);
                if detached && self.batch.last_pending_mesh == handle {
                    self.batch.last_pending_mesh = 0;
                }
                if detached {
                    let need_size = sections.total_bytes.max(16).next_multiple_of(4);
                    let new_buf = self
                        .take_pooled_mesh_buffer(MESH_VERTEX_USAGE, need_size)
                        .unwrap_or_else(|| {
                            let alloc_size =
                                resources::buffer_alloc_size(sections.total_bytes as usize, true);
                            self.gpu.device.create_buffer(&wgpu::BufferDescriptor {
                                label: Some("unbound vertices"),
                                size: alloc_size,
                                usage: MESH_VERTEX_USAGE | wgpu::BufferUsages::COPY_DST,
                                mapped_at_creation: false,
                            })
                        });
                    let uv0_len = sections.nt_offset.saturating_sub(sections.uv0_offset);
                    if uv0_len > 0 {
                        self.batch.pre_stage_mesh_copies.push(MeshSectionCopy {
                            source: vertex_buf.clone(),
                            destination: new_buf.clone(),
                            offset: sections.uv0_offset,
                            size: uv0_len,
                        });
                    }
                    let tail_len = sections.total_bytes.saturating_sub(sections.cuv_offset);
                    if tail_len > 0 {
                        self.batch.pre_stage_mesh_copies.push(MeshSectionCopy {
                            source: vertex_buf.clone(),
                            destination: new_buf.clone(),
                            offset: sections.cuv_offset,
                            size: tail_len,
                        });
                    }
                    if let Some(m) = self.resources.meshes.get_mut(&handle) {
                        m.vertex = new_buf.clone();
                    }
                    self.retire_mesh_buffer(MESH_VERTEX_USAGE, vertex_buf);
                    vertex_buf = new_buf;
                }
                let pos_slice: &[u8] = bytemuck::cast_slice(positions);
                if !self.stage_direct_write(&vertex_buf, 0, pos_slice) {
                    self.fallback_write_partial_mesh_buffer(&vertex_buf, 0, pos_slice);
                }
                // Pack normals+tangents in L1-cached scratch first so the write into write-combined
                // mapped GPU staging memory is a single sequential vectorized `memcpy`.
                let nt_bytes = n * size_of::<resources::NormalTangentVertex>();
                let mut scratch = std::mem::take(&mut self.resources.mesh_build_scratch);
                scratch.resize(nt_bytes, 0);
                resources::write_normal_tangent_section_raw(
                    n,
                    normals,
                    tangents,
                    &mut scratch[..nt_bytes],
                );
                if !self.stage_direct_write(&vertex_buf, sections.nt_offset, &scratch[..nt_bytes]) {
                    self.fallback_write_partial_mesh_buffer(
                        &vertex_buf,
                        sections.nt_offset,
                        &scratch[..nt_bytes],
                    );
                }
                if scratch.capacity() > MAX_COALESCED_UPLOAD_BYTES {
                    scratch = Vec::new();
                }
                self.resources.mesh_build_scratch = scratch;
            }
            self.invalidate_mesh_buffers(handle, true);
        }
    }

    pub(super) fn apply_inner(&mut self, upload: Upload) {
        let device = self.gpu.device.clone();
        match upload {
            Upload::UploadMeshDeformed {
                handle,
                positions,
                normals,
                tangents,
            } => {
                const _: () =
                    assert!(size_of::<crate::protocol::Vector3>() == size_of::<[f32; 3]>());
                const _: () =
                    assert!(align_of::<crate::protocol::Vector3>() == align_of::<[f32; 3]>());
                const _: () =
                    assert!(size_of::<crate::protocol::Vector4>() == size_of::<[f32; 4]>());
                const _: () =
                    assert!(align_of::<crate::protocol::Vector4>() == align_of::<[f32; 4]>());
                // SAFETY: `Vector3`/`Vector4` are `#[repr(C)]` f32 tuples layout-identical to `[f32; 3]`/`[f32; 4]`.
                let raw_pos: &[[f32; 3]] = unsafe {
                    std::slice::from_raw_parts(
                        positions.as_ptr().cast::<[f32; 3]>(),
                        positions.len(),
                    )
                };
                let raw_norm: &[[f32; 3]] = unsafe {
                    std::slice::from_raw_parts(normals.as_ptr().cast::<[f32; 3]>(), normals.len())
                };
                let raw_tan: &[[f32; 4]] = unsafe {
                    std::slice::from_raw_parts(tangents.as_ptr().cast::<[f32; 4]>(), tangents.len())
                };
                self.apply_mesh_deformed_slices(handle, raw_pos, raw_norm, raw_tan);
            }
            Upload::UploadMeshDeformedNative {
                handle,
                skin_output_id,
            } => {
                unbound_world::skinning::with_deformed_output(
                    skin_output_id,
                    |positions, normals, tangents| {
                        self.apply_mesh_deformed_slices(handle, positions, normals, tangents);
                    },
                );
            }
            Upload::UploadMesh(handle, mesh) => {
                let _mesh_scope = crate::stage_profile::scope_mesh();
                let detached = self.batch.pending_mesh_handles.remove(&handle);
                if detached && self.batch.last_pending_mesh == handle {
                    self.batch.last_pending_mesh = 0;
                }
                let sections = resources::VertexSections::of(mesh.positions.len() as u32);
                let total_bytes = sections.total_bytes as usize;
                let (indices, submeshes) = resources::build_mesh_indices_cow(&mesh);
                let extra_vertices = resources::build_extra(&mesh);
                let old = self.resources.meshes.remove(&handle);
                let (old_vertex, old_extra, old_index) = match old {
                    Some(m) => (Some(m.vertex), m.extra, Some(m.index)),
                    None => (None, None, None),
                };
                let vertex_size = (total_bytes as u64).max(16).next_multiple_of(4);
                let index_size = (indices.len() as u64 * 4).max(16).next_multiple_of(4);
                let (reuse_vertex, reuse_extra, reuse_index) = if detached {
                    if let Some(b) = old_vertex {
                        self.retire_mesh_buffer(MESH_VERTEX_USAGE, b);
                    }
                    if let Some(b) = old_extra {
                        self.retire_mesh_buffer(MESH_EXTRA_USAGE, b);
                    }
                    if let Some(b) = old_index {
                        self.retire_mesh_buffer(MESH_INDEX_USAGE, b);
                    }
                    let extra_need = extra_vertices.as_ref().map(|e| {
                        (std::mem::size_of_val(e.as_slice()) as u64)
                            .max(16)
                            .next_multiple_of(4)
                    });
                    (
                        self.take_pooled_mesh_buffer(MESH_VERTEX_USAGE, vertex_size),
                        extra_need
                            .and_then(|sz| self.take_pooled_mesh_buffer(MESH_EXTRA_USAGE, sz)),
                        self.take_pooled_mesh_buffer(MESH_INDEX_USAGE, index_size),
                    )
                } else {
                    (old_vertex, old_extra, old_index)
                };
                let extra = extra_vertices.map(|e| {
                    self.write_mesh_buffer(
                        reuse_extra,
                        bytemuck::cast_slice(&e),
                        MESH_EXTRA_USAGE,
                        "unbound extra vertices",
                    )
                });
                let vertex = match reuse_vertex {
                    Some(buffer) if buffer.size() >= vertex_size => {
                        let mut scratch = std::mem::take(&mut self.resources.mesh_build_scratch);
                        if scratch.len() < total_bytes {
                            scratch.resize(total_bytes, 0);
                        } else {
                            scratch.truncate(total_bytes);
                        }
                        resources::write_mesh_soa_into(&mesh, sections, &mut scratch);
                        let buf = self.write_mesh_buffer(
                            Some(buffer),
                            &scratch,
                            MESH_VERTEX_USAGE,
                            "unbound vertices",
                        );
                        if scratch.capacity() > MAX_COALESCED_UPLOAD_BYTES {
                            scratch = Vec::new();
                        }
                        self.resources.mesh_build_scratch = scratch;
                        buf
                    }
                    other => {
                        let alloc_size =
                            resources::buffer_alloc_size(total_bytes, detached || other.is_some());
                        let buffer = self.gpu.device.create_buffer(&wgpu::BufferDescriptor {
                            label: Some("unbound vertices"),
                            size: alloc_size,
                            usage: MESH_VERTEX_USAGE | wgpu::BufferUsages::COPY_DST,
                            mapped_at_creation: total_bytes > 0,
                        });
                        if total_bytes > 0 {
                            let padded = total_bytes.next_multiple_of(4);
                            {
                                let mut mapped = buffer
                                    .slice(0..padded as u64)
                                    .get_mapped_range_mut()
                                    .expect("buffer created mapped_at_creation");
                                resources::write_mesh_soa_to_mapped(
                                    &mesh,
                                    sections,
                                    mapped.slice(..total_bytes),
                                );
                                if padded > total_bytes {
                                    mapped.slice(total_bytes..padded).fill(0);
                                }
                            }
                            buffer.unmap();
                        }
                        buffer
                    }
                };
                let keep_gpu_indices = !detached
                    && self.mesh_has_gpu_indices(handle)
                    && reuse_index
                        .as_ref()
                        .is_some_and(|buffer| buffer.size() >= (indices.len() as u64 * 4).max(16));
                self.invalidate_mesh_buffers(handle, keep_gpu_indices);
                let index = if keep_gpu_indices {
                    reuse_index.unwrap()
                } else {
                    self.write_mesh_buffer(
                        reuse_index,
                        bytemuck::cast_slice(&indices),
                        MESH_INDEX_USAGE,
                        "unbound indices",
                    )
                };
                let all_positions_zero = mesh
                    .positions
                    .iter()
                    .all(|p| p.x == 0.0 && p.y == 0.0 && p.z == 0.0);
                self.resources.meshes.insert(
                    handle,
                    GpuMesh {
                        vertex,
                        sections,
                        extra,
                        index,
                        submeshes,
                        all_positions_zero,
                    },
                );
            }
            Upload::UploadMeshPrepacked(handle, mesh) => {
                self.apply_prepacked_mesh(handle, mesh);
            }
            Upload::UploadMeshPrepackedBatch(meshes) => {
                for (handle, mesh) in meshes {
                    self.apply_prepacked_mesh(handle, mesh);
                }
            }
            Upload::ReleaseMesh(handle) => {
                self.resources.meshes.remove(&handle);
                for slot in 0..4 {
                    self.resources.mesh_buffers.remove(&(handle, slot));
                }
                self.resources.mesh_buffer_meshes.remove(&handle);
            }
            Upload::UploadTexture(handle, mut texture) => {
                // Stored in the screen's channel order only where the screen is blue first.
                texture.screen_order &= self.gpu.conventions.screen_bgra;
                self.resources.generation += 1;
                let mut old = self.resources.textures.remove(&handle);
                let previous = old
                    .as_ref()
                    .map(|gpu| (gpu.texture.clone(), gpu.sampler_key));
                let size = (texture.width.max(1) as u32, texture.height.max(1) as u32);
                let mut restored = None;
                if let (Some(logical), Some(full)) = (texture.logical, &old)
                    && size != logical
                    && (full.width, full.height) == logical
                {
                    // Scaled from its full size: that allocation is kept, the scaled one new,
                    // its samples published first if it is still the bound target.
                    let gpu = old.take().expect("matched");
                    self.publish_resolve_now(&gpu.texture);
                    let kept = FullResolution {
                        mips: self.targets.pending_mips.get(&gpu.texture).copied(),
                        resolve: self.targets.resolve_history.remove(&gpu.texture),
                        gpu,
                    };
                    self.resources.full_resolution.insert(handle, kept);
                } else if let Some(full) = self.resources.full_resolution.remove(&handle) {
                    if (full.gpu.width, full.gpu.height) == size {
                        // At its full size again (the factors may still round up to it): the
                        // kept allocation, whose shape the upload checks.
                        restored = Some((full.gpu.texture.clone(), full.mips, full.resolve));
                        old = Some(full.gpu);
                    } else if texture.logical.is_some() {
                        // Scaled to another size: still kept.
                        self.resources.full_resolution.insert(handle, full);
                    }
                }
                let gpu = resources::upload_texture_with_packed(
                    &device,
                    &self.gpu.queue,
                    old,
                    &texture,
                    self.resources.generation,
                    self.gpu.conventions.native_metal_packed,
                    &mut |desc| device.create_texture(desc),
                );
                // What it had when it was scaled, if it is the one kept: its pending automatic
                // mips and its retained resolve (a multisampled texture's published image).
                if let Some((_, mips, resolve)) =
                    restored.filter(|(kept, _, _)| *kept == gpu.texture)
                {
                    if let Some(format) = mips {
                        self.targets
                            .pending_mips
                            .insert(gpu.texture.clone(), format);
                    }
                    if let Some(resolve) = resolve {
                        self.targets
                            .resolve_history
                            .insert(gpu.texture.clone(), resolve);
                    }
                }
                self.install_texture(handle, gpu, previous, &texture);
            }
            Upload::ReleaseTexture(handle) => {
                #[cfg(target_os = "linux")]
                self.restore_external_vulkan(handle);
                self.resources.generation += 1;
                // Before the plugins forget it: an external texture's storage stays its source's.
                if let Some(texture) = self.resources.textures.remove(&handle)
                    && !self.storage_held(&texture.texture)
                {
                    self.shaders
                        .compute_bindings
                        .release_texture(&texture.texture);
                    self.shaders.mipmaps.release(&texture.texture);
                    self.targets.pending_mips.remove(&texture.texture);
                    self.targets
                        .pending_packed
                        .retain(|(t, _, _), _| *t != texture.texture);
                    self.release_resolve_history(&texture.texture);
                }
                self.release_plugin_texture(handle);
                self.resources.texture_mip_biases.remove(&handle);
                self.resources.texture_mip_limits.remove(&handle);
                self.shaders.bit_views.retain(|(h, _), _| *h != handle);
                self.shaders.stencil_views.remove(&handle);
                self.shaders
                    .depth_main_groups
                    .retain(|(h, _), _| *h != handle);
                self.targets.feedback_copies.remove(&handle);
                self.targets.grab_last_frame.remove(&handle);
                self.resources.full_resolution.remove(&handle);
                self.evict_texture_groups(handle);
            }
            Upload::TextureMipBias(handle, bias) => {
                self.resources.texture_mip_biases.insert(handle, bias);
                self.evict_texture_groups(handle);
                if let Some(texture) = self.resources.textures.get_mut(&handle) {
                    self.resources.generation += 1;
                    let bias = if bias == 0.0 || !self.gpu.conventions.mip_bias {
                        0
                    } else {
                        bias.to_bits()
                    };
                    if texture.sampler_key.lod_bias_bits != bias {
                        self.shaders
                            .compute_bindings
                            .release_sampler(&texture.texture);
                        texture.sampler_key.lod_bias_bits = bias;
                    }
                    texture.generation = self.resources.generation;
                    texture.bind_groups = [None, None];
                }
            }
            Upload::TextureMipLimit(handle, max_drop, fixed) => {
                if max_drop == 0 {
                    self.resources.texture_mip_limits.remove(&handle);
                } else {
                    self.resources
                        .texture_mip_limits
                        .insert(handle, (max_drop, fixed));
                }
                self.apply_mip_base(handle);
            }
            Upload::TextureSampler(handle, [filter, wrap_u, wrap_v, wrap_w, aniso]) => {
                self.evict_texture_groups(handle);
                if let Some(texture) = self.resources.textures.get_mut(&handle) {
                    self.resources.generation += 1;
                    if (
                        texture.sampler_key.filter,
                        texture.sampler_key.wrap_u,
                        texture.sampler_key.wrap_v,
                        texture.sampler_key.wrap_w,
                        texture.sampler_key.aniso,
                    ) != (filter, wrap_u, wrap_v, wrap_w, aniso)
                    {
                        self.shaders
                            .compute_bindings
                            .release_sampler(&texture.texture);
                    }
                    texture.sampler_key.filter = filter;
                    texture.sampler_key.wrap_u = wrap_u;
                    texture.sampler_key.wrap_v = wrap_v;
                    texture.sampler_key.wrap_w = wrap_w;
                    texture.sampler_key.aniso = aniso;
                    texture.generation = self.resources.generation;
                    texture.bind_groups = [None, None];
                }
            }
            Upload::UpdateMaterial(handle, material) => {
                for (prop_name, prop_val) in &material.properties {
                    if matches!(prop_val, owned::PropertyValue::Buffer(_)) {
                        self.ensure_cbuffer_range_names(*prop_name);
                    }
                }
                if let Some(existing) = self.resources.materials.get_mut(&handle)
                    && existing.resolved.material.shader == material.shader
                {
                    existing.update_same_shader(material);
                } else {
                    let resolved = self.shaders.resolver.resolve(&material);
                    self.resources
                        .materials
                        .insert(handle, GpuMaterial::new(resolved));
                }
            }
            Upload::ReleaseMaterial(handle) => {
                self.resources.materials.remove(&handle);
            }
        }
    }

    /// The top mips a texture drops: the quality level's limit, at most the texture's own; a
    /// fixed count whatever the limit.
    pub(super) fn mip_base(&self, handle: u64) -> u32 {
        self.resources
            .texture_mip_limits
            .get(&handle)
            .map_or(0, |&(max, fixed)| {
                if fixed {
                    max
                } else {
                    max.min(self.resources.mipmap_limit)
                }
            })
    }

    /// Makes a texture's sampled views start at its [`Self::mip_base`]; the bind groups holding
    /// its old views are dropped.
    pub(super) fn apply_mip_base(&mut self, handle: u64) {
        let base = self.mip_base(handle);
        let Some(texture) = self.resources.textures.get_mut(&handle) else {
            return;
        };
        if texture.set_mip_base(base) {
            self.resources.generation += 1;
            texture.generation = self.resources.generation;
            let storage = texture.texture.clone();
            self.shaders.compute_bindings.release_texture(&storage);
            self.evict_texture_groups(handle);
        }
    }

    /// Rescans shader roots, clears compiled graphics/compute shader and program bind-group caches,
    /// and re-resolves all live GPU materials so newly imported or modified shaders take effect
    /// immediately without restarting the process.
    pub fn invalidate_shaders(&mut self) {
        self.flush_deferred();
        self.shaders.resolver.reload_shaders();
        self.shaders.compiled.invalidate_shaders();
        self.shaders.error_program = None;
        self.shaders.kernels.clear();
        self.shaders.program_texture_groups.clear();
        self.shaders.program_buffer_groups.clear();
        self.shaders.fast_buffer_bgs.clear();
        self.shaders.texture_group_epoch = self.shaders.texture_group_epoch.wrapping_add(1);
        self.shaders.buffer_group_epoch = self.shaders.buffer_group_epoch.wrapping_add(1);
        self.frame.warned.retain(|key| {
            !matches!(
                key.kind(),
                WarnKind::ShaderPassError | WarnKind::ShaderPassMissing
            )
        });
        let handles: Vec<u64> = self.resources.materials.keys().copied().collect();
        for handle in handles {
            let material = self.resources.materials[&handle].resolved.material.clone();
            let resolved = self.shaders.resolver.resolve(&material);
            self.resources
                .materials
                .insert(handle, GpuMaterial::new(resolved));
        }
    }
}
