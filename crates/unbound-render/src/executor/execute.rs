//! Main command-stream dispatcher (`UnityRenderer::execute`).

use super::*;

impl UnityRenderer {
    /// Executes commands: plans them, then encodes and queues the work.
    pub fn execute(&mut self, batch: CommandBatch) {
        // Bound each GL context-pin burst so long warmup shader compiles still yield regularly
        // to the presenting thread well below wgpu-hal's context lock timeout.
        const GL_PIN_BURST: std::time::Duration = std::time::Duration::from_millis(50);

        let perf_enabled = crate::stage_profile::is_enabled();
        let perf_exec_t0 = perf_enabled.then(Instant::now);
        if self.shaders.compiled.has_in_flight_async() {
            self.shaders.compiled.drain_async_completions();
        }
        let perf_pre_t0 = perf_enabled.then(Instant::now);
        self.precompile_batch(&batch);
        if let Some(t0) = perf_pre_t0 {
            self.frame.perf.precompile_us += t0.elapsed().as_micros() as u64;
            self.frame.perf.cmds += batch.len() as u64;
        }
        let resuming = self.has_pending_work();
        self.batch.last_prop_summary = None;
        if !resuming {
            self.reset_pending_batch();
        } else {
            self.shaders.compiled.clear_batch_props_caches();
        }
        let time = self.frame.started.elapsed().as_secs_f32();
        let time_bits = time.to_bits();
        if time_bits != self.shader_state.last_camera_time_bits {
            self.shader_state.last_camera_time_bits = time_bits;
            self.shader_state.camera_revision =
                self.shader_state.camera_revision.wrapping_add(1).max(1);
        }
        let device = self.gpu.device.clone();
        let pin_gles = self.gpu.is_gles && !batch.iter().any(|c| matches!(c, Command::Plugin(_)));
        let mut passes: Vec<Op> = if !self.batch.deferred_passes.is_empty() {
            std::mem::take(&mut self.batch.deferred_passes)
        } else {
            let mut v = std::mem::take(&mut self.batch.passes_scratch);
            v.clear();
            v
        };
        // Whether the last pass is still open for the current target.
        let mut open = std::mem::take(&mut self.batch.deferred_open);
        let mut end_frame = false;
        let mut end_frames_seen = 0usize;
        let mut preview_publish: Option<(u64, bool)> = None;
        let mut thumbnail_publishes: Vec<(u64, bool)> = Vec::new();
        let mut closed_in_encode = false;
        let mut draws = 0usize;
        // The instances an instance multiplier adds to a mesh-instancing call, drawn after its
        // last instance, from its draw, before the next command (`multiplied_instances`).
        let mut added: Option<(MeshInstanceSlot, commands::Draw)> = None;
        let mut cursor = 0usize;
        let command_len = batch.len();
        let mut run_burst = |deadline: Option<std::time::Instant>| -> bool {
            if !self.batch.pending_gles_uploads.is_empty() {
                let drain_t0 = perf_enabled.then(Instant::now);
                self.drain_pending_gles_uploads_in_pin();
                if let Some(t0) = drain_t0 {
                    let us = t0.elapsed().as_micros() as u64;
                    self.frame.perf.upload_us += us;
                    self.frame.perf.gles_drain_us += us;
                }
            }
            loop {
                if deadline.is_some_and(|until| std::time::Instant::now() >= until) {
                    return false;
                }
                let added_cmd;
                let command: &Command = match added.take() {
                    Some((slot, draw)) => {
                        self.state.mesh_instance = Some(slot);
                        added_cmd = Command::Draw(draw);
                        &added_cmd
                    }
                    None => {
                        if cursor >= command_len {
                            break;
                        }
                        let cmd = &batch[cursor];
                        cursor += 1;
                        cmd
                    }
                };
                if !matches!(command, Command::Plugin(_)) {
                    self.gpu.plugin_pass_open = false;
                }
                match command {
                    &Command::BeginFrame {
                        screen_width,
                        screen_height,
                        color_space,
                        fixed_game_view,
                    } => {
                        // Coalesce offscreen pre-BeginFrame work (compute dispatches, buffer
                        // writes, offscreen copies) into this frame's single CommandEncoder and
                        // queue submission. Only flush here if an unended prior frame already
                        // touched the screen in the pending batch or the batch budget was reached.
                        if self.targets.screen_in_pending_batch
                            || self.exceeds_pending_budget(&passes)
                        {
                            self.flush_ops(&mut passes, &mut open);
                        } else if !passes.is_empty() {
                            self.sync_msaa_targets(None, &mut passes);
                            self.process_packed(&mut passes);
                        }
                        if self.shaders.compiled.has_in_flight_async() {
                            self.shaders.compiled.drain_async_completions();
                        }
                        self.targets.screen_size =
                            (screen_width.max(1) as u32, screen_height.max(1) as u32);
                        self.targets.color_space = color_space.clamp(0, 1);
                        self.frame.fixed_game_view = fixed_game_view;
                        self.frame.frame_is_scene_view = false;
                        self.frame.frame_stats = crate::RenderStats::default();
                        self.frame.frame_started = Instant::now();
                        self.frame.frame_debug_active = crate::frame_debugger::is_enabled();
                        self.frame.frame_debug_draw_cursor = 0;
                        self.frame.frame_debug_executed_draws = 0;
                        if self.frame.frame_debug_active
                            || !self.frame.frame_debug_passes.is_empty()
                            || !self.frame.frame_debug_events.is_empty()
                        {
                            self.frame.frame_debug_passes.clear();
                            self.frame.frame_debug_events.clear();
                        }
                        self.targets.prev_screen_slot = Some(self.targets.screen_slot);
                        let mut next_slot =
                            (self.targets.screen_slot + 1) % self.targets.screens.len();
                        for _ in 0..self.targets.screens.len() {
                            if Some(next_slot) != self.targets.last_scene_slot
                                && Some(next_slot) != self.targets.last_game_slot
                            {
                                break;
                            }
                            next_slot = (next_slot + 1) % self.targets.screens.len();
                        }
                        self.targets.screen_slot = next_slot;
                        self.targets.screen_touched = false;
                        self.targets.in_screen_frame = true;
                        self.frame.frame_number += 1;
                        self.resources.readback.frame(self.frame.frame_number);
                        self.resources
                            .readback_hub
                            .prune_idle(self.frame.frame_number);
                        self.shaders.compute_bindings.frame(self.frame.frame_number);
                        self.batch.staging_ring.prune_idle(self.frame.frame_number);
                        if self.batch.staging_uploads.is_empty()
                            && self.batch.pre_stage_uploads.is_empty()
                            && self
                                .frame
                                .frame_number
                                .saturating_sub(self.batch.staging_high_water_frame)
                                >= STAGING_HIGH_WATER_IDLE_FRAMES
                        {
                            if self.batch.staging_uploads.capacity()
                                > STAGING_HIGH_WATER_BYTES as usize
                            {
                                self.batch.staging_uploads.shrink_to(64 * 1024);
                            }
                            if self.batch.pre_stage_uploads.capacity()
                                > STAGING_HIGH_WATER_BYTES as usize
                            {
                                self.batch.pre_stage_uploads.shrink_to(64 * 1024);
                            }
                        }
                        let cutoff = self
                            .frame
                            .frame_number
                            .saturating_sub(PROGRAM_BINDING_IDLE_FRAMES - 1);
                        if self.frame.frame_number % 60 == 0 {
                            self.shaders
                                .program_texture_groups
                                .retain(|_, (last, _)| *last >= cutoff);
                            self.shaders
                                .program_buffer_groups
                                .retain(|_, (last, _, _)| *last >= cutoff);
                            self.shaders
                                .fast_buffer_bgs
                                .retain(|_, entry| entry.last_frame >= cutoff);
                            for mat in self.resources.materials.values_mut() {
                                mat.fast_texture_bgs
                                    .retain(|_, entry| entry.last_frame >= cutoff);
                                for slot in &mut mat.srp_cache {
                                    if slot.as_deref().is_some_and(|c| c.last_frame < cutoff) {
                                        *slot = None;
                                    }
                                }
                            }
                            let transient_cutoff = self
                                .frame
                                .frame_number
                                .saturating_sub(TRANSIENT_GPU_CACHE_IDLE_FRAMES);
                            self.targets
                                .feedback_copies
                                .retain(|_, (_, _, last)| *last >= transient_cutoff);
                            self.targets
                                .repack_textures
                                .retain(|(_, last)| *last >= transient_cutoff);
                            self.shaders
                                .framebuffer_resolve_groups
                                .retain(|(_, _, _, last)| *last >= transient_cutoff);
                            let grab_cutoff = self
                                .frame
                                .frame_number
                                .saturating_sub(GRAB_TEXTURE_IDLE_FRAMES);
                            let mut stale_grabs = Vec::new();
                            self.targets.grab_last_frame.retain(|&h, last| {
                                if *last < grab_cutoff
                                    && !self.shader_state.globals.iter().any(|(_, v)| {
                                        matches!(
                                            v,
                                            owned::PropertyValue::Texture { handle: th, .. }
                                                if *th == h
                                        )
                                    })
                                {
                                    stale_grabs.push(h);
                                    false
                                } else {
                                    true
                                }
                            });
                            for h in stale_grabs {
                                if let Some(texture) = self.resources.textures.remove(&h) {
                                    self.resources.generation += 1;
                                    self.shaders
                                        .compute_bindings
                                        .release_texture(&texture.texture);
                                    self.shaders.mipmaps.release(&texture.texture);
                                    self.targets.pending_mips.remove(&texture.texture);
                                    self.targets
                                        .pending_packed
                                        .retain(|(t, _, _), _| *t != texture.texture);
                                    self.release_resolve_history(&texture.texture);
                                    self.evict_texture_groups(h);
                                }
                            }
                        }
                        self.state.target = None;
                        self.targets.target_generation =
                            self.targets.target_generation.wrapping_add(1).max(1);
                        self.shader_state.camera_revision =
                            self.shader_state.camera_revision.wrapping_add(1).max(1);
                        self.targets.target_handles = (0, 0);
                        self.targets.target_extra_handles.clear();
                        #[cfg(any(target_os = "macos", target_os = "ios"))]
                        {
                            // A frame begins its own encoder over the screen (unmeasured).
                            self.gpu.plugin_target_drawn = false;
                            self.gpu.plugin_redirect = Default::default();
                        }
                        self.targets.depth_target = None;
                        self.state.depth_bias = [0.0; 2];
                        self.state.state_override = None;
                        self.state.instanced_batch = None;
                        self.state.draw_index_range = None;
                        open = false;
                    }
                    &Command::ResolveTexture {
                        texture,
                        destination,
                    } => {
                        self.mark_pending_texture(texture);
                        self.mark_pending_texture(destination);
                        if texture == destination {
                            if let Some(depth) = self.native_depth_resolve(texture) {
                                passes.push(Op::DepthBlit(depth));
                                self.mark_depth_dirty(texture);
                            }
                            if let Some(copies) = self.resolve_msaa(texture) {
                                passes.extend(copies.map(Op::Copy));
                            }
                        } else if self
                            .resources
                            .textures
                            .get(&destination)
                            .is_none_or(|t| t.samples == 1)
                        {
                            self.prepare_screen_copy(texture, destination, &mut passes);
                            let source_view = self.bound_resolve_source(texture, destination);
                            if let Some(copy) = self.plan_copy(
                                texture,
                                source_view,
                                [0, 0, -1, -1],
                                destination,
                                [0, 0],
                                [0, 0],
                                false,
                                false,
                            ) {
                                passes.push(Op::Copy(copy));
                            }
                        }
                        open = false;
                    }
                    &Command::ResolveFramebuffer {
                        source,
                        destination,
                        retained,
                        screen_camera,
                        screen_rect,
                    } => {
                        self.mark_pending_texture(source);
                        self.mark_pending_texture(destination);
                        if screen_rect.is_some() {
                            // The camera's intermediate supplies only its rectangle. Outside it
                            // the resolve reads the display that the camera is drawn over.
                            self.prepare_screen_copy(0, destination, &mut passes);
                            if let Some(copy) = self.plan_framebuffer_resolve(
                                0,
                                destination,
                                retained,
                                screen_camera,
                                None,
                            ) {
                                passes.push(Op::Copy(copy));
                            }
                        } else {
                            self.prepare_screen_copy(source, destination, &mut passes);
                        }
                        if let Some(copy) = self.plan_framebuffer_resolve(
                            source,
                            destination,
                            retained,
                            screen_camera,
                            screen_rect,
                        ) {
                            passes.push(Op::Copy(copy));
                        }
                        open = false;
                    }
                    &Command::GenerateMips { texture } => {
                        self.mark_pending_texture(texture);
                        self.process_packed(&mut passes);
                        if let Some(t) = self.resources.textures.get(&texture) {
                            if resources::is_integer(t.texture.format()) {
                                self.warn_once(WarnKey::One(WarnKind::Mips, texture), || format!("GenerateMips cannot filter the integer render texture {texture}: skipped"));
                            } else if t.render_target {
                                self.batch.pending_texture_storage.insert(t.texture.clone());
                                passes.push(Op::Mips(
                                    t.texture.clone(),
                                    t.target_format(self.targets.color_space),
                                    t.native_packed,
                                    t.layers,
                                ));
                            } else {
                                self.warn_once(WarnKey::One(WarnKind::Mips, texture), || {
                                    format!(
                                        "GenerateMips requires a render target ({texture}); skipped"
                                    )
                                });
                            }
                        }
                        open = false;
                    }
                    Command::Plugin(call) => {
                        // The plugin sees everything before it drawn, and draws before what follows.
                        if let Some(h) = self.targets.depth_target {
                            self.flush_depth_copy_if_dirty(h, &mut passes);
                        }
                        // A Metal plugin's encoder over the screen is a use of it: the frame's screen
                        // starts there, as at a pass's first use.
                        #[cfg(any(target_os = "macos", target_os = "ios"))]
                        if self.gpu.metal_plugins.is_some()
                            && !self.targets.screen_touched
                            && (self.targets.target_handles.0 == 0
                                || self.gpu.plugin_redirect != plugins_metal::Redirect::Target)
                        {
                            let target = self.screen_target(self.targets.color_space);
                            let pass = self.new_pass(target);
                            passes.push(Op::Pass(pass));
                        }
                        self.encode(std::mem::take(&mut passes));
                        self.reset_pending_batch();
                        // Whether the current target's pass was drawing: a plugin event that does not
                        // care where it runs runs inside it on the Vulkan device.
                        self.gpu.plugin_pass_open |= open;
                        self.run_plugin(call);
                        self.mark_current_depth_dirty();
                        open = false;
                        // What the callback drew into a multisampled target's samples reaches the
                        // resolved image through a pass that draws nothing.
                        if std::mem::take(&mut self.gpu.plugins.drew_into_samples)
                            && let Some(target) = self.state.target.clone()
                        {
                            self.sync_msaa_targets(Some(&target), &mut passes);
                            self.prepare_framebuffer(&mut passes);
                            self.mark_msaa_written_if_needed(&target);
                            passes.push(Op::Pass(self.new_pass(target)));
                            open = true;
                        }
                    }
                    Command::EndFrame => {
                        // A packed level is packed before its mips are made from it.
                        self.process_packed(&mut passes);
                        self.process_mips(&mut passes);
                        self.targets.depth_target = None;
                        if !self.targets.screen_touched {
                            // Nothing drew on the screen: keep the previous frame when one exists
                            // at this size, else transparent black (matches the Unity 6000.0.71f1
                            // Editor, tests/projects/onguiimmediate nocam.*, tests/projects/screenread).
                            self.sync_msaa_targets(None, &mut passes);
                            let target = self.screen_target(self.targets.color_space);
                            let pass = self.new_pass(target);
                            passes.push(Op::Pass(pass));
                        }
                        open = false;
                        self.targets.in_screen_frame = false;
                        end_frame = true;
                        end_frames_seen += 1;
                    }
                    &Command::SetTarget {
                        color,
                        depth,
                        mip,
                        slice,
                        extra,
                    } => {
                        let extra = batch.targets(extra);
                        let before_ops = passes.len();
                        #[cfg(any(target_os = "macos", target_os = "ios"))]
                        {
                            self.gpu.plugin_target_drawn = false;
                            self.gpu.plugin_redirect = Default::default();
                        }
                        // The texture whose depth buffer is attached (the color's own, or another's:
                        // a G-buffer's) is tracked so plugins can flush its depth copy when needed.
                        self.targets.depth_target = depth_owner(color, depth).filter(|h| {
                            self.resources
                                .textures
                                .get(h)
                                .is_some_and(|t| t.depth_copy.is_some())
                        });
                        let changed = !self.same_target(color, depth, mip, slice, extra);
                        let keep_open = !changed
                            && open
                            && self.gpu.conventions.native_metal_packed
                            && passes.len() == before_ops
                            && Self::last_pass_is_native_packed(&passes);
                        self.targets.framebuffer_dirty |= changed;
                        let target_still_valid = !changed
                            && self.state.target.is_some()
                            && self.targets.target_resolved_generation == self.resources.generation
                            && self.targets.target_resolved_color_space == self.targets.color_space
                            && self.targets.target_resolved_no_srgb_write
                                == self.state.no_srgb_write
                            && self.targets.target_resolved_gamma_framebuffer_srgb
                                == self.state.gamma_framebuffer_srgb
                            && self.targets.target_resolved_screen_slot == self.targets.screen_slot
                            && self.targets.target_resolved_screen_size == self.targets.screen_size
                            && self.targets.target_resolved_stand_in
                                == self.targets.screen_stand_in;
                        if target_still_valid {
                            if !self.targets.resolve_history.is_empty()
                                || self.targets.resolve_targets.iter().any(Option::is_some)
                            {
                                let next = self.msaa_targets(self.state.target.as_deref());
                                self.switch_msaa_targets(next, &mut passes);
                            }
                            if let Some(t) = &self.state.target {
                                self.state.viewport = [0.0, 0.0, t.width as f32, t.height as f32];
                                self.state.cached_viewport = None;
                            }
                            open = keep_open && passes.len() == before_ops;
                            continue;
                        }
                        self.targets.target_handles = (color, depth);
                        self.targets.target_extra_handles.clear();
                        self.targets.target_extra_handles.extend_from_slice(extra);
                        self.targets.target_generation =
                            self.targets.target_generation.wrapping_add(1).max(1);
                        self.mark_active_target_textures();
                        self.gpu.plugins.target = (mip, slice);
                        let mut resolved_target = self.resolve_target(color, depth, mip, slice);
                        self.shader_state.camera_revision =
                            self.shader_state.camera_revision.wrapping_add(1).max(1);
                        // Further colors are drawn as the first is stored.
                        let stand_in = self.targets.screen_stand_in;
                        if stand_in != 0 && color != stand_in && extra.contains(&stand_in) {
                            self.warn_once(WarnKey::Tag(WarnKind::StandInExtra), || {
                                "the screen camera's target is a further color of a target: it is drawn as the first color is stored (unmeasured)".into()
                            });
                        }
                        let size = resolved_target
                            .as_ref()
                            .map(|t| (t.width, t.height, t.samples));
                        if let Some((width, height, samples)) = size.filter(|_| !extra.is_empty()) {
                            let limits = self.gpu.device.limits();
                            let max_attachments = limits.max_color_attachments as usize;
                            let max_bytes = limits.max_color_attachment_bytes_per_sample;
                            let mut used_bytes = resolved_target
                                .as_ref()
                                .and_then(|t| t.format)
                                .and_then(|f| f.target_pixel_byte_cost())
                                .unwrap_or(0);
                            let mut further = Vec::new();
                            for e in extra {
                                if 1 + further.len() >= max_attachments {
                                    self.warn_once(WarnKey::One(WarnKind::MrtSize, *e), || {
                                        format!("render target {e} exceeds device max_color_attachments ({max_attachments}): not bound")
                                    });
                                    break;
                                }
                                // Each further color as a target of its own, without depth.
                                let Some(t) =
                                    self.resolve_target(*e, commands::NO_TEXTURE, mip, slice)
                                else {
                                    continue;
                                };
                                if t.width != width || t.height != height || t.samples != samples {
                                    self.warn_once(WarnKey::One(WarnKind::MrtSize, *e), || {
                                        format!("render target {e} differs in size or samples from the first color: not bound")
                                    });
                                    continue;
                                }
                                let (Some(color_view), Some(format)) = (t.color, t.format) else {
                                    continue;
                                };
                                let align = format.target_component_alignment().unwrap_or(1).max(1);
                                let cost = format.target_pixel_byte_cost().unwrap_or(0);
                                let next_bytes =
                                    used_bytes.next_multiple_of(align).saturating_add(cost);
                                if next_bytes > max_bytes {
                                    self.warn_once(WarnKey::One(WarnKind::MrtSize, *e), || {
                                        format!("render target {e} ({format:?}) would use {next_bytes} bytes/sample exceeding device limit {max_bytes}: not bound")
                                    });
                                    // Stop binding further color targets rather than skipping this
                                    // slot, which would shift later attachments to lower @location indices.
                                    break;
                                }
                                used_bytes = next_bytes;
                                further.push(ExtraColor {
                                    color: color_view,
                                    depth_slice: t.depth_slice,
                                    resolve: t.resolve,
                                    format,
                                    alpha_one: t.alpha_one,
                                    texture: t.texture,
                                    auto_mips: t.auto_mips,
                                    defer_mips: t.defer_mips,
                                    packed: t.packed,
                                    native_packed: t.native_packed,
                                });
                            }
                            let target = resolved_target.as_mut().unwrap();
                            target.extra = further;
                            target.refresh_cached_formats();
                        }
                        self.state.target = resolved_target.map(Arc::new);
                        self.targets.target_resolved_generation = self.resources.generation;
                        self.targets.target_resolved_color_space = self.targets.color_space;
                        self.targets.target_resolved_no_srgb_write = self.state.no_srgb_write;
                        self.targets.target_resolved_gamma_framebuffer_srgb =
                            self.state.gamma_framebuffer_srgb;
                        self.targets.target_resolved_screen_slot = self.targets.screen_slot;
                        self.targets.target_resolved_screen_size = self.targets.screen_size;
                        self.targets.target_resolved_stand_in = self.targets.screen_stand_in;
                        if !self.targets.resolve_history.is_empty()
                            || self.targets.resolve_targets.iter().any(Option::is_some)
                        {
                            let next = self.msaa_targets(self.state.target.as_deref());
                            self.switch_msaa_targets(next, &mut passes);
                        }
                        if let Some(t) = &self.state.target {
                            self.state.viewport = [0.0, 0.0, t.width as f32, t.height as f32];
                            self.state.cached_viewport = None;
                        }
                        open = keep_open && passes.len() == before_ops;
                    }
                    &Command::Viewport(v) => {
                        self.state.viewport = v;
                        self.state.cached_viewport = None;
                    }
                    &Command::MeshInstance { index, count } => {
                        self.state.mesh_instance = Some(MeshInstanceSlot {
                            index,
                            count,
                            added: 0,
                            mirrored: false,
                        })
                    }
                    &Command::InstanceMultiplier(multiplier) => {
                        self.state.instance_multiplier = multiplier.max(1)
                    }
                    &Command::ScreenStandIn(texture) => self.targets.screen_stand_in = texture,
                    &Command::DotsDraw(dots) => {
                        self.state.dots_visible.clear();
                        self.state
                            .dots_visible
                            .extend_from_slice(batch.visible(dots.visible));
                        self.state.dots = Some(dots);
                    }
                    &Command::DrawSetup {
                        instances,
                        args,
                        offset,
                        indexed,
                    } => self.state.draw_setup = Some((instances, args, offset, indexed)),
                    &Command::DrawIndices {
                        buffer,
                        size,
                        first,
                        count,
                    } => self.state.draw_indices = Some((buffer, size, first, count)),
                    &Command::DrawShape {
                        topology,
                        base_vertex,
                        count,
                    } => {
                        self.state.draw_shape = Some(DrawShape {
                            topology: shape_topology(topology),
                            base_vertex,
                            count,
                            index16: false,
                        });
                    }
                    &Command::InstancedBatch(inst) => {
                        self.state.instanced_floats.clear();
                        self.state
                            .instanced_floats
                            .extend_from_slice(batch.floats(inst.floats));
                        self.state.instanced_batch = Some(inst);
                    }
                    &Command::DrawIndexRange {
                        first_index,
                        index_count,
                        base_vertex,
                    } => {
                        self.state.draw_index_range = Some((first_index, index_count, base_vertex));
                    }
                    &Command::SrpBatching(_) => {
                        // The per-material draw plan cache (`SrpMaterialCache`) validates all
                        // Built-in RP and SRP invariants per draw, so it stays active regardless
                        // of `GraphicsSettings.useScriptableRenderPipelineBatching`.
                    }
                    &Command::ViewportTag(is_scene_view) => {
                        self.frame.frame_is_scene_view = is_scene_view;
                    }
                    &Command::Camera {
                        view,
                        projection,
                        flags,
                        clip_planes,
                    } => {
                        self.state.view = view;
                        self.state.projection = projection;
                        self.state.cached_gpu_projection = None;
                        self.shader_state.camera_revision =
                            self.shader_state.camera_revision.wrapping_add(1).max(1);
                        // A scriptable pipeline sets the camera variables itself as it sets its
                        // matrices: there they follow every matrix change, as before.
                        if flags & commands::camera::PROPERTIES != 0
                            || !self.shaders.resolver.index.pipeline().is_empty()
                        {
                            self.state.camera = Some((view, projection, clip_planes));
                        }
                        let new_overlay = flags & commands::camera::OVERLAY != 0;
                        let new_invert_culling = flags & commands::camera::INVERT_CULLING != 0;
                        let new_wireframe = flags & commands::camera::WIREFRAME != 0;
                        let new_point_mode = flags & commands::camera::POINT_MODE != 0;
                        self.state.overlay = new_overlay;
                        self.state.invert_culling = new_invert_culling;
                        self.state.wireframe = new_wireframe;
                        self.state.point_mode = new_point_mode;
                        self.state.no_srgb_write = flags & commands::camera::NO_SRGB_WRITE != 0;
                        self.state.gamma_framebuffer_srgb =
                            flags & commands::camera::GAMMA_FRAMEBUFFER_SRGB != 0;
                        self.state.gizmo_draw = flags & commands::camera::GIZMO != 0;
                        if flags & commands::camera::BEGIN != 0 {
                            self.targets.grabbed.clear();
                        }
                    }
                    Command::Global(name, value) => {
                        let name = *name;
                        if let Some(r) = self
                            .shader_state
                            .known_props
                            .random_write_targets
                            .iter()
                            .position(|&k| k == name)
                        {
                            self.shader_state.uav_textures[r] = match value {
                                owned::PropertyValue::Texture { handle, .. } => *handle,
                                _ => 0,
                            };
                        }
                        let globals = Arc::make_mut(&mut self.shader_state.globals);
                        let new_is_tex = matches!(value, owned::PropertyValue::Texture { .. });
                        let new_buf = match value {
                            owned::PropertyValue::Buffer(h) => Some(*h),
                            _ => None,
                        };
                        match self.shader_state.globals_index.position(globals, name) {
                            Some(i) => {
                                if !same_property_value(&globals[i].1, value) {
                                    let old_is_tex = matches!(
                                        globals[i].1,
                                        owned::PropertyValue::Texture { .. }
                                    );
                                    let old_is_buf =
                                        matches!(globals[i].1, owned::PropertyValue::Buffer(_));
                                    globals[i].1 = value.clone();
                                    self.shader_state.globals_revision =
                                        self.shader_state.globals_revision.wrapping_add(1);
                                    if old_is_tex || new_is_tex {
                                        self.shader_state.global_textures_revision = self
                                            .shader_state
                                            .global_textures_revision
                                            .wrapping_add(1);
                                    }
                                    if old_is_buf || new_buf.is_some() {
                                        if let Some(h) = new_buf {
                                            self.ensure_cbuffer_range_names(name);
                                            self.shader_state.global_buffers.insert(name, h);
                                        } else {
                                            self.shader_state.global_buffers.remove(&name);
                                        }
                                        self.shader_state.global_buffers_revision = self
                                            .shader_state
                                            .global_buffers_revision
                                            .wrapping_add(1);
                                        self.refresh_has_global_shadow_buffer();
                                    }
                                }
                            }
                            None => {
                                globals.push((name, value.clone()));
                                self.shader_state.globals_revision =
                                    self.shader_state.globals_revision.wrapping_add(1);
                                if new_is_tex {
                                    self.shader_state.global_textures_revision =
                                        self.shader_state.global_textures_revision.wrapping_add(1);
                                }
                                if let Some(h) = new_buf {
                                    self.ensure_cbuffer_range_names(name);
                                    self.shader_state.global_buffers.insert(name, h);
                                    self.shader_state.global_buffers_revision =
                                        self.shader_state.global_buffers_revision.wrapping_add(1);
                                    self.refresh_has_global_shadow_buffer();
                                }
                            }
                        }
                    }
                    &Command::RenderPipeline(tag) => {
                        if self.shaders.resolver.set_pipeline(tag.as_str()) {
                            // Materials draw with the SubShader the new pipeline runs.
                            self.shaders.error_program = None;
                            let handles: Vec<u64> =
                                self.resources.materials.keys().copied().collect();
                            for handle in handles {
                                let material =
                                    self.resources.materials[&handle].resolved.material.clone();
                                let resolved = self.shaders.resolver.resolve(&material);
                                self.resources
                                    .materials
                                    .insert(handle, GpuMaterial::new(resolved));
                            }
                        }
                    }
                    &Command::PassTags(tags) => {
                        let tags = batch.names(tags);
                        if self.shader_state.pass_tags.as_slice() != tags {
                            self.shader_state.pass_tags.clear();
                            self.shader_state.pass_tags.extend_from_slice(tags);
                            self.shader_state.pass_tags_id =
                                if self.shader_state.pass_tags.is_empty() {
                                    0
                                } else if let Some(&id) = self
                                    .shader_state
                                    .pass_tags_sets
                                    .get(&self.shader_state.pass_tags)
                                {
                                    id
                                } else {
                                    let id = self.shader_state.pass_tags_sets.len() as u32 + 1;
                                    self.shader_state
                                        .pass_tags_sets
                                        .insert(self.shader_state.pass_tags.clone(), id);
                                    id
                                };
                        }
                    }
                    &Command::DepthBias { bias, slope } => {
                        // Toward the far plane in the device's depth direction.
                        let sign = if self.gpu.conventions.reversed_z {
                            -1.0
                        } else {
                            1.0
                        };
                        self.state.depth_bias = [bias * sign, slope * sign];
                    }
                    &Command::StateOverride(o) => {
                        self.state.state_override = o;
                    }
                    &Command::ColorSpace(space) => self.targets.color_space = space.clamp(0, 1),
                    &Command::DefaultRenderingLayer(bits) => {
                        self.targets.default_rendering_layer = bits
                    }
                    &Command::SignalFence(sequence) => {
                        if sequence > 0 {
                            let flushed = self.flush_ops(&mut passes, &mut open);
                            self.signal_graphics_fence(sequence, !flushed);
                        }
                    }
                    &Command::MipmapLimit(limit) => {
                        let limit = limit.max(0) as u32;
                        if limit != self.resources.mipmap_limit {
                            self.resources.mipmap_limit = limit;
                            let limited: Vec<u64> = self
                                .resources
                                .texture_mip_limits
                                .iter()
                                .filter(|(_, (_, fixed))| !fixed)
                                .map(|(&handle, _)| handle)
                                .collect();
                            for handle in limited {
                                self.apply_mip_base(handle);
                            }
                        }
                    }
                    &Command::SetShadowSamplingMode {
                        texture,
                        compare,
                        filter,
                    } => {
                        self.evict_texture_groups(texture);
                        if let Some(t) = self.resources.textures.get_mut(&texture)
                            && t.depth_texture.is_some()
                        {
                            let filter_changed = filter.is_some_and(|f| t.sampler_key.filter != f);
                            if t.depth_compare != Some(compare) || filter_changed {
                                self.shaders.compute_bindings.release_sampler(&t.texture);
                            }
                            self.resources.generation += 1;
                            t.depth_compare = Some(compare);
                            if let Some(f) = filter {
                                t.sampler_key.filter = f;
                            }
                            t.generation = self.resources.generation;
                            t.bind_groups = [None, None];
                        }
                    }
                    &Command::Anisotropy {
                        mode,
                        forced_min,
                        global_max,
                    } => {
                        let anisotropy = [mode, forced_min, global_max];
                        if anisotropy != self.resources.anisotropy {
                            self.resources.anisotropy = anisotropy;
                            // Cached bind groups hold samplers of the old anisotropy levels.
                            self.shaders.texture_group_epoch =
                                self.shaders.texture_group_epoch.wrapping_add(1).max(1);
                            self.shaders.program_texture_groups.clear();
                            for mat in self.resources.materials.values_mut() {
                                mat.fast_texture_bgs.clear();
                                mat.srp_cache = Default::default();
                            }
                            for texture in self
                                .resources
                                .textures
                                .values_mut()
                                .chain(self.resources.defaults.values_mut())
                            {
                                texture.bind_groups = [None, None];
                            }
                            self.shaders.depth_main_groups.clear();
                        }
                    }
                    &Command::Keyword(name, on) => {
                        let present = self.shader_state.keywords.iter().position(|k| *k == name);
                        let changed = match (present, on) {
                            (None, true) => {
                                self.shader_state.keywords.push(name);
                                true
                            }
                            (Some(i), false) => {
                                self.shader_state.keywords.remove(i);
                                true
                            }
                            _ => false,
                        };
                        if changed {
                            self.shader_state.keyword_scratch.clear();
                            self.shader_state
                                .keyword_scratch
                                .extend_from_slice(&self.shader_state.keywords);
                            self.shader_state.keyword_scratch.sort_unstable();
                            if let Some(&id) = self
                                .shader_state
                                .keyword_sets
                                .get(self.shader_state.keyword_scratch.as_slice())
                            {
                                self.shader_state.keyword_set = id;
                            } else {
                                let next = self.shader_state.keyword_sets.len() as u32 + 1;
                                self.shader_state
                                    .keyword_sets
                                    .insert(self.shader_state.keyword_scratch.clone(), next);
                                self.shader_state.keyword_set = next;
                            }
                        }
                    }
                    &Command::Clear {
                        flags,
                        color,
                        depth,
                        stencil,
                    } => {
                        let Some(target) = self.state.target.clone() else {
                            continue;
                        };
                        self.mark_active_target_textures();
                        self.sync_msaa_targets(Some(&target), &mut passes);
                        if self.targets.framebuffer_dirty {
                            self.prepare_framebuffer(&mut passes);
                        }
                        // Emulated packed 16-bit targets (`native_packed == None`) quantize drawn
                        // texels between draws inside the same encoder so additive/alpha blends
                        // read quantized channel precision (tests/projects/samplerstates).
                        if !self.targets.pending_packed.is_empty() {
                            self.process_packed(&mut passes);
                            open = false;
                        }
                        if !open {
                            let pass = self.new_pass(target.clone());
                            passes.push(Op::Pass(pass));
                            open = true;
                        }
                        let clear_color =
                            target.color.is_some() && flags & commands::clear::COLOR != 0;
                        if clear_color {
                            self.mark_msaa_written_if_needed(&target);
                        }
                        let color = match target.format {
                            Some(format)
                                if target.native_packed == wgpu::MetalPackedFormat::None =>
                            {
                                resources::unorm8_clear(format, color)
                            }
                            _ => color,
                        };
                        let clear_depth =
                            flags & (commands::clear::DEPTH | commands::clear::STENCIL) != 0;
                        if target.depth.is_some() && clear_depth {
                            self.mark_current_depth_dirty();
                        }
                        let viewport = self.state.viewport;
                        let full = viewport[0] <= 0.0
                            && viewport[1] <= 0.0
                            && viewport[0] + viewport[2] >= target.width as f32
                            && viewport[1] + viewport[3] >= target.height as f32;
                        // Integer targets are cleared by a pass's load (the clear pipeline writes
                        // floats): a whole-target clear after draws starts a pass of its own.
                        let integer = target.format.is_some_and(resources::is_integer);
                        if full
                            && integer
                            && (clear_color || clear_depth)
                            && !last_pass(&mut passes).items.is_empty()
                        {
                            let pass = self.new_pass(target.clone());
                            passes.push(Op::Pass(pass));
                        }
                        let conventions = self.gpu.conventions;
                        let pass = last_pass(&mut passes);
                        if full && pass.items.is_empty() {
                            // Each color's own packing rounds this when the pass begins.
                            if clear_color {
                                pass.color_load = wgpu::LoadOp::Clear(wgpu::Color {
                                    r: color[0] as f64,
                                    g: color[1] as f64,
                                    b: color[2] as f64,
                                    a: color[3] as f64,
                                });
                            }
                            if clear_depth {
                                pass.depth_clear =
                                    Some((self.gpu.conventions.depth(depth), stencil));
                            }
                        } else if clear_color || clear_depth {
                            let pipeline = self.shaders.pipelines.clear(
                                &device,
                                ClearKey {
                                    format: target.format,
                                    extra: target.extra_formats(),
                                    packed: target.packed_formats(),
                                    depth: target.depth_format,
                                    samples: target.samples,
                                    color: clear_color,
                                    clear_depth,
                                },
                            );
                            // The clear program writes one color: the first color's packing
                            // (native Metal packed targets quantize in hardware).
                            let mut color = if target.native_packed != wgpu::MetalPackedFormat::None
                            {
                                color
                            } else {
                                packed_clear(
                                    conventions,
                                    target.packed,
                                    level_of(&target.texture),
                                    color,
                                )
                            };
                            if target.alpha_one {
                                color[3] = 1.0;
                            }
                            let color = if let Some(format) = target.format.filter(|_| integer) {
                                let c = resources::integer_clear_with_mode(
                                    format,
                                    wgpu::Color {
                                        r: color[0] as f64,
                                        g: color[1] as f64,
                                        b: color[2] as f64,
                                        a: color[3] as f64,
                                    },
                                    conventions.integer_clear_truncates_float,
                                );
                                let signed = format.sample_type(None, None)
                                    == Some(wgpu::TextureSampleType::Sint);
                                [c.r, c.g, c.b, c.a].map(|v| {
                                    f32::from_bits(if signed { v as i32 as u32 } else { v as u32 })
                                })
                            } else {
                                color
                            };
                            let offset = self.push_uniform(DrawUniform {
                                color,
                                misc: [self.gpu.conventions.depth(depth), 0.0, 0.0, 0.0],
                                ..Zeroable::zeroed()
                            });
                            last_pass(&mut passes)
                                .items
                                .push(PassItem::Clear(pipeline, offset, viewport));
                        }
                        if clear_depth {
                            if let Some(resolve) =
                                self.native_depth_resolve(if self.targets.target_handles.1 == 0 {
                                    self.targets.target_handles.0
                                } else {
                                    self.targets.target_handles.1
                                })
                            {
                                passes.push(Op::DepthBlit(resolve));
                                open = false;
                            }
                        }
                    }
                    Command::Draw(draw) => {
                        let mut draw = *draw;
                        #[cfg(any(target_os = "macos", target_os = "ios"))]
                        {
                            self.gpu.plugin_target_drawn = true;
                            self.gpu.plugin_redirect = Default::default();
                        }
                        if self.batch.last_pending_mesh != draw.mesh {
                            self.batch.pending_mesh_handles.insert(draw.mesh);
                            self.batch.last_pending_mesh = draw.mesh;
                        }
                        self.mark_active_target_textures();
                        if draw.main_texture != 0 {
                            self.mark_pending_texture(draw.main_texture);
                        }
                        if self.sync_mesh_buffers(draw.mesh, &mut passes) {
                            open = false;
                        }
                        let mesh_instance = self.state.mesh_instance.take();
                        let first_instance = mesh_instance.map_or(0, |m| m.index);
                        let dots = self.state.dots.take();
                        let dots_visible = if dots.is_some() {
                            std::mem::take(&mut self.state.dots_visible)
                        } else {
                            Vec::new()
                        };
                        let instanced_batch = self.state.instanced_batch.take();
                        let instanced_floats = if instanced_batch.is_some() {
                            std::mem::take(&mut self.state.instanced_floats)
                        } else {
                            Vec::new()
                        };
                        let index_range = self.state.draw_index_range.take();
                        // Taken first: a draw's indices and shape never pass to a later draw.
                        let indices = self.state.draw_indices.take();
                        let raw_shape = self.state.draw_shape.take();
                        // When the framebuffer only needs deferred mips (no pending packed/mips
                        // ops to flush), prepare it up front so pass-opening draws after an
                        // uncleared SetTarget still hit the zero-Vec SRP fast path.
                        if self.targets.framebuffer_dirty
                            && self.targets.pending_packed.is_empty()
                            && self.targets.pending_mips.is_empty()
                            && self.state.target.is_some()
                        {
                            self.defer_target_mips();
                            self.targets.framebuffer_dirty = false;
                        }
                        let mut tried_srp_cache = false;
                        // Direct zero-Vec fast path for simple, DOTS (including indirect GPU-culled
                        // draws), and GPU-instanced SRP draws (including the first draw of a pass
                        // when `!open`): avoids `planned_scratch` and falls back to `plan_draw` on
                        // cache miss.
                        let simple_draw_setup_ok = match self.state.draw_setup {
                            None => true,
                            Some((_, 0, _, _)) => true,
                            Some((_, args, offset, indexed)) => {
                                self.gpu.indirect_execution
                                    && self.gpu.conventions.indirect_instance_id_from_start
                                    && self.resources.buffers.get(&args).is_some_and(|b| {
                                        let size = if indexed { INDIRECT_ARGS_SLOT } else { 16 };
                                        u64::from(offset) % 4 == 0
                                            && u64::from(offset) + size <= b.buffer.size()
                                    })
                            }
                        };
                        if !self.targets.framebuffer_dirty
                            && self.targets.pending_packed.is_empty()
                            && mesh_instance.is_none()
                            && indices.is_none()
                            && simple_draw_setup_ok
                            && self.state.instance_multiplier == 1
                            && self.shader_state.uav_textures == [0; 8]
                            && !trace_render()
                            && trace_uniforms().is_none()
                        {
                            let overrides = batch.properties(draw.properties);
                            let dots_ref = dots.as_ref().map(|d| (d, dots_visible.as_slice()));
                            let inst_ref = instanced_batch
                                .as_ref()
                                .map(|b| (b, instanced_floats.as_slice()));
                            let simple_shape = raw_shape.unwrap_or_default();
                            let is_indirect_args =
                                matches!(self.state.draw_setup, Some((_, args, _, _)) if args != 0);
                            if open
                                && let Some(Op::Pass(pass)) = passes.last_mut()
                                && self
                                    .state
                                    .target
                                    .as_ref()
                                    .is_some_and(|t| Arc::ptr_eq(t, &pass.target))
                            {
                                tried_srp_cache = true;
                                match self.try_plan_simple_srp_draw(
                                    &draw,
                                    overrides,
                                    &pass.target,
                                    time,
                                    dots_ref,
                                    inst_ref,
                                    index_range,
                                    simple_shape,
                                    is_indirect_args,
                                ) {
                                    SimpleSrpResult::Hit(mut d) => {
                                        if instanced_batch.is_some() {
                                            self.state.instanced_floats = instanced_floats;
                                        }
                                        if let Some(dots_val) = &dots {
                                            let vis_len = dots_visible.len();
                                            self.state.dots_visible = dots_visible;
                                            if dots_val.indirect == 0 {
                                                if vis_len == 0 {
                                                    self.state.draw_setup = None;
                                                    continue;
                                                }
                                                d.instances = vis_len as u32;
                                            }
                                        }
                                        let mut has_indirect = false;
                                        if let Some((instances, args, offset, indexed)) =
                                            self.state.draw_setup.take()
                                        {
                                            if args != 0 {
                                                self.batch.pending_buffer_handles.insert(args);
                                                let source = self
                                                    .resources
                                                    .buffers
                                                    .get(&args)
                                                    .expect("validated indirect args")
                                                    .buffer
                                                    .clone();
                                                d.instances = instances.max(1);
                                                d.indirect =
                                                    Some((source, u64::from(offset), indexed));
                                                has_indirect = true;
                                            } else {
                                                d.instances =
                                                    effective_direct_instances(instances, 1);
                                            }
                                        }
                                        let window_copy = d.window.take();
                                        let need_new_pass = pass.writes_buffers
                                            && (window_copy.is_some() || has_indirect);
                                        if need_new_pass {
                                            let target = pass.target.clone();
                                            let mut next_pass = self.new_pass(target);
                                            if let Some(copy) = window_copy {
                                                next_pass.windows.push(copy);
                                            }
                                            self.draw_from_first_vertex(&mut d);
                                            draws += 1;
                                            let need_depth = next_pass.target.depth.is_some();
                                            next_pass.msaa_marked = true;
                                            next_pass.depth_marked = need_depth;
                                            next_pass.items.push(PassItem::Draw(d));
                                            self.mark_msaa_written_if_needed(&next_pass.target);
                                            if need_depth {
                                                self.mark_current_depth_dirty();
                                            }
                                            passes.push(Op::Pass(next_pass));
                                            continue;
                                        }
                                        if let Some(copy) = window_copy {
                                            pass.windows.push(copy);
                                        }
                                        self.draw_from_first_vertex(&mut d);
                                        draws += 1;
                                        let need_msaa = !pass.msaa_marked;
                                        let need_depth =
                                            pass.target.depth.is_some() && !pass.depth_marked;
                                        if need_msaa {
                                            pass.msaa_marked = true;
                                        }
                                        if need_depth {
                                            pass.depth_marked = true;
                                        }
                                        pass.items.push(PassItem::Draw(d));
                                        if need_msaa {
                                            self.mark_msaa_written_if_needed(&pass.target);
                                        }
                                        if need_depth {
                                            self.mark_current_depth_dirty();
                                        }
                                        continue;
                                    }
                                    SimpleSrpResult::Skip => {
                                        if instanced_batch.is_some() {
                                            self.state.instanced_floats = instanced_floats;
                                        }
                                        if dots.is_some() {
                                            self.state.dots_visible = dots_visible;
                                        }
                                        self.state.draw_setup = None;
                                        continue;
                                    }
                                    SimpleSrpResult::Miss => {}
                                }
                            } else if !open && let Some(target) = self.state.target.clone() {
                                tried_srp_cache = true;
                                match self.try_plan_simple_srp_draw(
                                    &draw,
                                    overrides,
                                    &target,
                                    time,
                                    dots_ref,
                                    inst_ref,
                                    index_range,
                                    simple_shape,
                                    is_indirect_args,
                                ) {
                                    SimpleSrpResult::Hit(mut d) => {
                                        if instanced_batch.is_some() {
                                            self.state.instanced_floats = instanced_floats;
                                        }
                                        if let Some(dots_val) = &dots {
                                            let vis_len = dots_visible.len();
                                            self.state.dots_visible = dots_visible;
                                            if dots_val.indirect == 0 {
                                                if vis_len == 0 {
                                                    self.state.draw_setup = None;
                                                    continue;
                                                }
                                                d.instances = vis_len as u32;
                                            }
                                        }
                                        if let Some((instances, args, offset, indexed)) =
                                            self.state.draw_setup.take()
                                        {
                                            if args != 0 {
                                                self.batch.pending_buffer_handles.insert(args);
                                                let source = self
                                                    .resources
                                                    .buffers
                                                    .get(&args)
                                                    .expect("validated indirect args")
                                                    .buffer
                                                    .clone();
                                                d.instances = instances.max(1);
                                                d.indirect =
                                                    Some((source, u64::from(offset), indexed));
                                            } else {
                                                d.instances =
                                                    effective_direct_instances(instances, 1);
                                            }
                                        }
                                        self.sync_msaa_targets(Some(&target), &mut passes);
                                        let mut pass = self.new_pass(target);
                                        if let Some(copy) = d.window.take() {
                                            pass.windows.push(copy);
                                        }
                                        self.draw_from_first_vertex(&mut d);
                                        draws += 1;
                                        let need_depth = pass.target.depth.is_some();
                                        pass.msaa_marked = true;
                                        pass.depth_marked = need_depth;
                                        pass.items.push(PassItem::Draw(d));
                                        self.mark_msaa_written_if_needed(&pass.target);
                                        if need_depth {
                                            self.mark_current_depth_dirty();
                                        }
                                        passes.push(Op::Pass(pass));
                                        open = true;
                                        continue;
                                    }
                                    SimpleSrpResult::Skip => {
                                        if instanced_batch.is_some() {
                                            self.state.instanced_floats = instanced_floats;
                                        }
                                        if dots.is_some() {
                                            self.state.dots_visible = dots_visible;
                                        }
                                        self.state.draw_setup = None;
                                        continue;
                                    }
                                    SimpleSrpResult::Miss => {}
                                }
                            }
                        }
                        let shape = DrawShape {
                            index16: indices.is_some_and(|i| i.1 != commands::DRAW_INDEX32_SIZE),
                            ..raw_shape.unwrap_or_default()
                        };
                        let Some(target) = self.state.target.clone() else {
                            if dots.is_some() {
                                self.state.dots_visible = dots_visible;
                            }
                            if instanced_batch.is_some() {
                                self.state.instanced_floats = instanced_floats;
                            }
                            if self.targets.target_handles.0 != commands::NO_TEXTURE {
                                self.warn_once(WarnKey::Tag(WarnKind::DrawNoTarget), || {
                                    "a draw came before any render target was set: skipped".into()
                                });
                            }
                            continue;
                        };
                        if !open {
                            self.sync_msaa_targets(Some(&target), &mut passes);
                        }
                        if self.targets.framebuffer_dirty {
                            self.prepare_framebuffer(&mut passes);
                        }
                        // Emulated packed 16-bit targets (`native_packed == None`) quantize drawn
                        // texels between draws inside the same encoder so additive/alpha blends
                        // read quantized channel precision (tests/projects/samplerstates).
                        if !self.targets.pending_packed.is_empty() {
                            self.process_packed(&mut passes);
                            open = false;
                        }
                        if !open {
                            let pass = self.new_pass(target.clone());
                            passes.push(Op::Pass(pass));
                            open = true;
                        }
                        if !self.batch.depth_reads.is_empty() {
                            self.batch.depth_reads.clear();
                        }
                        if !self.batch.pre_draw.is_empty() {
                            self.batch.pre_draw.clear();
                        }
                        if !self.batch.pre_copies.is_empty() {
                            self.batch.pre_copies.clear();
                        }
                        let mut planned = std::mem::take(&mut self.batch.planned_scratch);
                        planned.clear();
                        let overrides = batch.properties(draw.properties);
                        let mut gpu_batch_fallback =
                            instanced_batch.is_some() && self.state.instance_multiplier > 1;
                        let mesh_batch_limits = if gpu_batch_fallback {
                            None
                        } else {
                            self.plan_draw(
                                &draw,
                                overrides,
                                Some((draw.properties.start, draw.properties.len)),
                                &target,
                                time,
                                mesh_instance,
                                dots.as_ref().map(|d| (d, dots_visible.as_slice())),
                                instanced_batch
                                    .as_ref()
                                    .map(|b| (b, instanced_floats.as_slice())),
                                index_range,
                                shape,
                                !tried_srp_cache,
                                &mut planned,
                                &mut gpu_batch_fallback,
                            )
                        };
                        if gpu_batch_fallback && let Some(inst) = instanced_batch {
                            self.batch.last_prop_summary = None;
                            planned.clear();
                            self.batch.depth_reads.clear();
                            self.batch.pre_draw.clear();
                            self.batch.pre_copies.clear();
                            let count = inst.count as usize;
                            let has_lm =
                                inst.flags & commands::INSTANCED_BATCH_HAS_LIGHTMAP_ST != 0;
                            let has_lod = inst.flags & commands::INSTANCED_BATCH_HAS_LOD_FADE != 0;
                            let has_tp =
                                inst.flags & commands::INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA != 0;
                            let lm_start = count * 16;
                            let lod_start = lm_start + if has_lm { count * 4 } else { 0 };
                            let tp_start = lod_start + if has_lod { count * 2 } else { 0 };
                            let lm_prop = has_lm.then(|| PropName::intern("unity_LightmapST"));
                            let lod_prop = has_lod.then(|| PropName::intern("unity_LODFade"));
                            let tp_prop =
                                has_tp.then(|| PropName::intern("_TerrainPatchInstanceData"));
                            let still_motion =
                                inst.flags & commands::INSTANCED_BATCH_STILL_MOTION != 0;
                            let prev_m_prop =
                                still_motion.then(|| PropName::intern("unity_MatrixPreviousM"));
                            let prev_mi_prop =
                                still_motion.then(|| PropName::intern("unity_MatrixPreviousMI"));
                            let mut fb_overrides =
                                std::mem::take(&mut self.batch.instanced_fallback_overrides);
                            for i in 0..count {
                                if (i + 1) * 16 > instanced_floats.len() {
                                    break;
                                }
                                draw.model
                                    .copy_from_slice(&instanced_floats[i * 16..(i + 1) * 16]);
                                let inst_overrides = if has_lm || has_lod || has_tp || still_motion
                                {
                                    fb_overrides.clear();
                                    fb_overrides.extend_from_slice(overrides);
                                    if let (Some(pm), Some(pmi)) = (prev_m_prop, prev_mi_prop) {
                                        fb_overrides
                                            .push((pm, owned::PropertyValue::Matrix(draw.model)));
                                        fb_overrides.push((
                                            pmi,
                                            owned::PropertyValue::Matrix(compiled::inverse(
                                                &draw.model,
                                            )),
                                        ));
                                    }
                                    if let Some(p) = lm_prop
                                        && lm_start + (i + 1) * 4 <= instanced_floats.len()
                                    {
                                        let v = [
                                            instanced_floats[lm_start + i * 4],
                                            instanced_floats[lm_start + i * 4 + 1],
                                            instanced_floats[lm_start + i * 4 + 2],
                                            instanced_floats[lm_start + i * 4 + 3],
                                        ];
                                        fb_overrides.push((p, owned::PropertyValue::Vector(v)));
                                    }
                                    if let Some(p) = lod_prop
                                        && lod_start + (i + 1) * 2 <= instanced_floats.len()
                                    {
                                        let v = [
                                            instanced_floats[lod_start + i * 2],
                                            instanced_floats[lod_start + i * 2 + 1],
                                            0.0,
                                            0.0,
                                        ];
                                        fb_overrides.push((p, owned::PropertyValue::Vector(v)));
                                    }
                                    if let Some(p) = tp_prop
                                        && tp_start + (i + 1) * 4 <= instanced_floats.len()
                                    {
                                        let v = [
                                            instanced_floats[tp_start + i * 4],
                                            instanced_floats[tp_start + i * 4 + 1],
                                            instanced_floats[tp_start + i * 4 + 2],
                                            instanced_floats[tp_start + i * 4 + 3],
                                        ];
                                        fb_overrides.push((p, owned::PropertyValue::Vector(v)));
                                    }
                                    fb_overrides.as_slice()
                                } else {
                                    overrides
                                };
                                let mut ignored = false;
                                let fb_mesh_inst = has_tp.then_some(MeshInstanceSlot {
                                    index: 0,
                                    count: 1,
                                    added: 0,
                                    mirrored: false,
                                });
                                let fb_props_range = if has_lm || has_lod || has_tp || still_motion
                                {
                                    None
                                } else {
                                    Some((draw.properties.start, draw.properties.len))
                                };
                                self.batch.last_prop_summary = None;
                                self.plan_draw(
                                    &draw,
                                    inst_overrides,
                                    fb_props_range,
                                    &target,
                                    time,
                                    fb_mesh_inst,
                                    None,
                                    None,
                                    index_range,
                                    shape,
                                    true,
                                    &mut planned,
                                    &mut ignored,
                                );
                            }
                            self.batch.last_prop_summary = None;
                            self.batch.instanced_fallback_overrides = fb_overrides;
                        }
                        if instanced_batch.is_some() {
                            self.state.instanced_floats = instanced_floats;
                        }
                        if let Some(dots) = &dots {
                            // One instance per visible instance (an empty command draws nothing); an
                            // indirect command's count comes from its arguments buffer (DrawSetup).
                            let visible_len = dots_visible.len();
                            self.state.dots_visible = dots_visible;
                            if dots.indirect == 0 {
                                if visible_len == 0 {
                                    planned.clear();
                                    self.batch.planned_scratch = planned;
                                    continue;
                                }
                                for p in &mut planned {
                                    if let Planned::Draw(p) = p {
                                        p.instances = visible_len as u32;
                                    }
                                }
                            }
                        }
                        // Depth elements the draw samples whose copies lag (made just now or
                        // written since the last copy): copied here, right before this draw.
                        if !self.batch.depth_reads.is_empty() {
                            let mut reads = std::mem::take(&mut self.batch.depth_reads);
                            for (texture, now) in reads.drain() {
                                if let Some(resolve) = self.native_depth_resolve(texture) {
                                    open = false;
                                    passes.push(Op::DepthBlit(resolve));
                                    self.mark_depth_dirty(texture);
                                }
                                if now
                                    || self
                                        .resources
                                        .textures
                                        .get(&texture)
                                        .is_some_and(|t| t.depth_copy_dirty)
                                {
                                    if let Some(copy) = self.depth_copy_op(texture) {
                                        open = false;
                                        passes.push(Op::DepthCopy(copy));
                                        if let Some(t) = self.resources.textures.get_mut(&texture) {
                                            t.depth_copy_dirty = false;
                                        }
                                    }
                                }
                            }
                            self.batch.depth_reads = reads;
                        }
                        if let Some((instances, args, offset, indexed)) =
                            self.state.draw_setup.take()
                        {
                            let mut buffer = (args != 0)
                                .then(|| {
                                    self.batch.pending_buffer_handles.insert(args);
                                    self.resources.buffers.get(&args).map(|b| b.buffer.clone())
                                })
                                .flatten();
                            if args != 0 && buffer.is_none() {
                                self.warn_once(WarnKey::One(WarnKind::ArgsMissing, args), || {
                                    format!("an indirect draw's arguments buffer {args} does not exist: skipped")
                                });
                                self.batch.planned_scratch = planned;
                                continue;
                            }
                            let mut draw_offset = u64::from(offset);
                            if let Some(source) = buffer.take() {
                                let size = if indexed { INDIRECT_ARGS_SLOT } else { 16 };
                                if draw_offset % 4 != 0 || draw_offset + size > source.size() {
                                    self.warn_once(WarnKey::Two(WarnKind::ArgsRange, args, offset as u64), || {
                                        format!("an indirect draw's arguments at byte {offset} of buffer {args} are not 4-byte aligned or lie past its end: skipped")
                                    });
                                    self.batch.planned_scratch = planned;
                                    continue;
                                }
                                let zero_start_instance =
                                    !self.gpu.conventions.indirect_instance_id_from_start;
                                // One copy serves the call's passes: zeroed only when none reads
                                // vertex inputs (whose vertices the first vertex moves).
                                let zero_first_vertex =
                                    self.gpu.conventions.vertex_id_from_draw_start
                                        && planned.iter().all(|p| match p {
                                            Planned::Draw(d) => {
                                                !self
                                                    .shaders
                                                    .compiled
                                                    .program(d.program.0)
                                                    .vertex_inputs
                                            }
                                            _ => true,
                                        });
                                if !self.gpu.indirect_execution {
                                    self.warn_once(
                                        WarnKey::One(WarnKind::IndirectUnsupported, 0),
                                        || {
                                            "indirect draw skipped: adapter lacks INDIRECT_EXECUTION support"
                                                .to_string()
                                        },
                                    );
                                    continue;
                                }
                                if !zero_start_instance && !zero_first_vertex {
                                    // End the open pass if an earlier draw wrote buffers, so the
                                    // indirect read gets a pass boundary after any UAV writes.
                                    if open
                                        && matches!(passes.last(), Some(Op::Pass(pass)) if pass.writes_buffers)
                                    {
                                        open = false;
                                    }
                                    // When neither field needs rewriting, draw straight from the
                                    // caller's buffer (every GPU buffer carries INDIRECT usage).
                                    buffer = Some(source);
                                } else {
                                    let args_rev =
                                        self.resources.buffers.get(&args).map_or(0, |b| b.revision);
                                    let cache_key = (
                                        args,
                                        args_rev,
                                        draw_offset,
                                        indexed,
                                        zero_first_vertex,
                                        zero_start_instance,
                                    );
                                    if let Some((cached_buf, cached_off)) =
                                        self.batch.indirect_args.cache.get(&cache_key).cloned()
                                    {
                                        buffer = Some(cached_buf);
                                        draw_offset = cached_off;
                                    } else {
                                        let (destination, at) =
                                            self.batch.indirect_args.slot(&self.gpu.device);
                                        self.batch
                                            .indirect_args
                                            .cache
                                            .insert(cache_key, (destination.clone(), at));
                                        let copy = ArgsCopy {
                                            source,
                                            source_offset: draw_offset,
                                            destination: destination.clone(),
                                            destination_offset: at,
                                            indexed,
                                            zero_first_vertex,
                                            zero_start_instance,
                                        };
                                        // Hoisted before the open pass unless a draw in it could
                                        // have written the arguments; then the pass ends here.
                                        match passes.last_mut() {
                                            Some(Op::Pass(pass))
                                                if open && !pass.writes_buffers =>
                                            {
                                                pass.args.push(copy)
                                            }
                                            _ => {
                                                open = false;
                                                passes.push(Op::IndirectArgs(copy));
                                            }
                                        }
                                        buffer = Some(destination);
                                        draw_offset = at;
                                    }
                                }
                            }
                            for p in &mut planned {
                                if let Planned::Draw(p) = p {
                                    p.instances = if buffer.is_some() {
                                        instances.max(1)
                                    } else {
                                        instances
                                    };
                                    p.indirect = buffer.clone().map(|b| (b, draw_offset, indexed));
                                }
                            }
                        }
                        if let Some((handle, size, first, count)) = indices {
                            self.batch.pending_buffer_handles.insert(handle);
                            let Some(index) = self.external_indices(
                                (handle, size, first, count),
                                shape,
                                &planned,
                            ) else {
                                self.batch.planned_scratch = planned;
                                continue;
                            };
                            for p in &mut planned {
                                if let Planned::Draw(p) = p {
                                    p.index = index.clone();
                                    p.index_format = if size == commands::DRAW_INDEX32_SIZE {
                                        wgpu::IndexFormat::Uint32
                                    } else {
                                        wgpu::IndexFormat::Uint16
                                    };
                                    p.range = first..first + count;
                                    p.base_vertex = shape.base_vertex;
                                }
                            }
                        }
                        // Standalone instancing whose multiplied IDs pass a native batch.
                        let mut past_batch = false;
                        for item in planned.drain(..) {
                            match item {
                                Planned::Draw(mut d) => {
                                    d.first_instance = first_instance;
                                    self.draw_from_first_vertex(&mut d);
                                    if let Some(slot) = mesh_instance
                                        && slot.added > 0
                                    {
                                        d.instances = slot.added;
                                    }
                                    // A mesh-instancing call's instances are drawn one by one, the
                                    // multiplier's are added after them (`multiplied_instances`).
                                    // `d.instances == 0` encodes an unmultiplied single-instance
                                    // draw (OpenGL Core zero-count procedural draws,
                                    // tests/projects/instancemultiplier).
                                    if d.indirect.is_none() && mesh_instance.is_none() {
                                        d.instances = effective_direct_instances(
                                            d.instances,
                                            self.state.instance_multiplier,
                                        );
                                        d.first_instance = d
                                            .first_instance
                                            .wrapping_mul(self.state.instance_multiplier);
                                    }
                                    if let Some(limits) = mesh_batch_limits
                                        && limits[0] > 0.0
                                    {
                                        let program = self.shaders.compiled.program(d.program.0);
                                        let Some(stride) = program.mesh_instance_stride else {
                                            self.warn_once(WarnKey::One(WarnKind::MeshInstanceLayout, d.program.0 as u64), ||
                                                "standalone mesh instancing has an unsupported property type: draw skipped".into());
                                            continue;
                                        };
                                        let mut capacity = limits
                                            [usize::from(program.mesh_instance_uniform_scaling)]
                                            as u32;
                                        if stride > 0 {
                                            capacity = capacity.min(limits[2] as u32 / stride);
                                        }
                                        if let Some(max) = program.mesh_instance_max_count {
                                            capacity = capacity.min(max);
                                        }
                                        if capacity == 0 {
                                            self.warn_once(WarnKey::One(WarnKind::MeshInstanceCapacity, d.program.0 as u64), ||
                                                "standalone mesh instancing property data exceeds a native batch: draw skipped".into());
                                            continue;
                                        }
                                        if mesh_instance.is_some_and(|slot| {
                                            slot.count
                                                .saturating_mul(self.state.instance_multiplier)
                                                > capacity
                                        }) {
                                            // Checked before any is added (`multiplied_instances`).
                                            past_batch = true;
                                        }
                                        d.first_instance %= capacity;
                                    }
                                    if !open {
                                        let pass = self.new_pass(target.clone());
                                        passes.push(Op::Pass(pass));
                                        open = true;
                                    }
                                    // The window is copied after what came before the draw: before
                                    // its pass unless a draw in it could have written the buffer;
                                    // then the pass ends here.
                                    if let Some(copy) = d.window.take() {
                                        match passes.last_mut() {
                                            Some(Op::Pass(pass)) if !pass.writes_buffers => {
                                                pass.windows.push(copy)
                                            }
                                            _ => {
                                                passes.push(Op::Window(copy));
                                                passes
                                                    .push(Op::Pass(self.new_pass(target.clone())));
                                            }
                                        }
                                    }
                                    draws += 1;
                                    let pass = last_pass(&mut passes);
                                    let need_msaa = !pass.msaa_marked;
                                    let need_depth = target.depth.is_some() && !pass.depth_marked;
                                    if need_msaa {
                                        pass.msaa_marked = true;
                                    }
                                    if need_depth {
                                        pass.depth_marked = true;
                                    }
                                    pass.writes_buffers |= d.writes_buffers;
                                    pass.items.push(PassItem::Draw(d));
                                    if need_msaa {
                                        self.mark_msaa_written_if_needed(&target);
                                    }
                                    if need_depth {
                                        self.mark_current_depth_dirty();
                                    }
                                }
                                // A grab ends the pass: the copy reads what is drawn so far, the
                                // passes after it draw in a pass of their own.
                                Planned::Grab(copy) => {
                                    open = false;
                                    passes.push(Op::Copy(copy));
                                }
                                Planned::Convert(copy) => {
                                    open = false;
                                    passes.push(Op::DepthCopy(copy));
                                }
                            }
                        }
                        self.batch.planned_scratch = planned;
                        if let Some(slot) = mesh_instance
                            && slot.added == 0
                            && slot.index + 1 == slot.count
                            && self.state.instance_multiplier > 1
                        {
                            added = self
                                .multiplied_instances(&mut draw, slot, past_batch)
                                .map(|slot| (slot, draw));
                        }
                    }
                    Command::MeshBuffers(binding) => self.bind_mesh_buffers((**binding).clone()),
                    &Command::CreateBuffer {
                        handle,
                        size,
                        usage,
                    } => {
                        // Allocates a fresh `wgpu::Buffer`; unsubmitted ops keep their cloned
                        // references to any earlier buffer of this handle.
                        self.create_buffer(handle, size, usage);
                    }
                    &Command::BufferData {
                        handle,
                        offset,
                        data,
                    } => {
                        self.write_buffer_staged(
                            handle,
                            offset,
                            batch.bytes(data),
                            &mut passes,
                            &mut open,
                        );
                    }
                    &Command::ReleaseBuffer(handle) => {
                        // Unsubmitted ops hold cloned `wgpu::Buffer` references until `encode()`.
                        self.release_buffer(handle);
                    }
                    Command::Dispatch(d) => {
                        self.process_packed(&mut passes);
                        open = false;
                        let planned = self.plan_dispatch(
                            d,
                            batch.names(d.keywords),
                            batch.properties(d.properties),
                        );
                        for texture in std::mem::take(&mut self.batch.dispatch_fills) {
                            self.flush_depth_copy_if_dirty(texture, &mut passes);
                        }
                        if let Some(op) = planned {
                            passes.push(op);
                        }
                    }
                    &Command::CopyBuffer {
                        source,
                        source_offset,
                        destination,
                        destination_offset,
                        size,
                    } => {
                        open = false;
                        if let Some(copy) = self.plan_buffer_copy(
                            source,
                            source_offset,
                            destination,
                            destination_offset,
                            size,
                        ) {
                            self.batch.pending_buffer_handles.insert(source);
                            self.batch.pending_buffer_handles.insert(destination);
                            if let Some(buffer) = self.resources.buffers.get_mut(&destination) {
                                buffer.revision = buffer.revision.wrapping_add(1);
                            }
                            passes.push(Op::BufferCopy(copy));
                            if self
                                .resources
                                .buffers
                                .get(&destination)
                                .is_some_and(|b| b.shadow.is_some())
                            {
                                // Draw constants are packed from a CPU shadow. Read the completed
                                // destination so preceding dispatches and copies are reflected too.
                                self.flush_ops(&mut passes, &mut open);
                                if let Some(bytes) =
                                    self.read_buffer(destination, destination_offset, size)
                                {
                                    if let Some(shadow) = self
                                        .resources
                                        .buffers
                                        .get_mut(&destination)
                                        .and_then(|b| b.shadow.as_mut())
                                    {
                                        if !copy_into_shadow_checked(
                                            shadow,
                                            destination_offset,
                                            &bytes,
                                        ) {
                                            tracing::warn!(
                                                "CopyBuffer shadow synchronization out of bounds for buffer {destination}: offset={destination_offset}, bytes={}, shadow_len={}; skipped",
                                                bytes.len(),
                                                shadow.len()
                                            );
                                        }
                                    } else {
                                        tracing::warn!(
                                            "CopyBuffer destination buffer {destination} lost its CPU shadow during synchronization; skipped"
                                        );
                                    }
                                } else {
                                    tracing::warn!(
                                        "CopyBuffer could not synchronize constant buffer {destination} (offset={destination_offset}, size={size}); skipped"
                                    );
                                }
                            }
                        }
                    }
                    &Command::SetCounter { buffer, value } => {
                        self.set_counter_staged(buffer, value, &mut passes, &mut open);
                    }
                    &Command::CopyCounter {
                        source,
                        destination,
                        offset,
                    } => {
                        open = false;
                        if let Some(op) = self.plan_counter_copy(source, destination, offset) {
                            self.batch.pending_buffer_handles.insert(source);
                            self.batch.pending_buffer_handles.insert(destination);
                            if let Some(buffer) = self.resources.buffers.get_mut(&destination) {
                                buffer.revision = buffer.revision.wrapping_add(1);
                            }
                            passes.push(op);
                        }
                    }
                    &Command::CopyTexture {
                        source,
                        source_slice,
                        source_mip,
                        source_rect,
                        destination,
                        destination_slice,
                        destination_mip,
                        destination_x,
                        destination_y,
                    } => {
                        self.mark_pending_texture(source);
                        self.mark_pending_texture(destination);
                        open = false;
                        self.process_packed(&mut passes);
                        self.prepare_screen_copy(source, destination, &mut passes);
                        if let Some(copy) = self.plan_copy(
                            source,
                            [source_slice, source_mip],
                            source_rect,
                            destination,
                            [destination_slice, destination_mip],
                            [destination_x, destination_y],
                            true,
                            false,
                        ) {
                            let copied_depth = self
                                .resources
                                .textures
                                .get(&destination)
                                .is_some_and(|t| t.depth_only);
                            passes.push(Op::Copy(copy));
                            if copied_depth {
                                self.mark_depth_dirty(destination);
                            }
                        }
                    }
                    &Command::CopyTextureAlpha {
                        source,
                        destination,
                        destination_slice,
                    } => {
                        self.mark_pending_texture(source);
                        self.mark_pending_texture(destination);
                        open = false;
                        self.process_packed(&mut passes);
                        self.prepare_screen_copy(source, destination, &mut passes);
                        if let Some(copy) = self.plan_copy(
                            source,
                            [0, 0],
                            [0, 0, -1, -1],
                            destination,
                            [destination_slice, 0],
                            [0, 0],
                            true,
                            true,
                        ) {
                            passes.push(Op::Copy(copy));
                        }
                    }
                    &Command::CopyDepth {
                        source,
                        destination,
                    } => {
                        self.mark_pending_texture(source);
                        self.mark_pending_texture(destination);
                        open = false;
                        self.prepare_screen_copy(source, destination, &mut passes);
                        if let Some(blit) = self.plan_depth_blit(source, destination) {
                            passes.push(Op::DepthBlit(blit));
                            // What sampling the destination's depth element reads follows lazily.
                            self.mark_depth_dirty(destination);
                        }
                    }
                    &Command::DesaturateTarget {
                        target,
                        saturation,
                        brightness,
                        tint,
                    } => {
                        self.mark_pending_texture(target);
                        open = false;
                        if let Some(op) = self.plan_desaturate(target, saturation, brightness, tint)
                        {
                            passes.push(Op::Desaturate(op));
                        }
                    }
                    &Command::PublishEditorPreview {
                        handle,
                        is_render_target,
                        is_thumbnail,
                    } => {
                        if handle != 0 {
                            self.mark_pending_texture(handle);
                        }
                        open = false;
                        if is_thumbnail {
                            if handle != 0 {
                                thumbnail_publishes.push((handle, is_render_target));
                            }
                        } else {
                            preview_publish = Some((handle, is_render_target));
                        }
                    }
                    &Command::SelectionOutline {
                        target,
                        mask,
                        primary_color,
                        child_color,
                        thickness,
                    } => {
                        self.mark_pending_texture(target);
                        if mask != 0 {
                            self.mark_pending_texture(mask);
                        }
                        open = false;
                        if let Some(op) = self.plan_selection_outline(
                            target,
                            mask,
                            primary_color,
                            child_color,
                            thickness,
                        ) {
                            if let Some(ref tex) = op.target_texture {
                                self.mark_msaa_texture_written(tex);
                            }
                            passes.push(Op::SelectionOutline(op));
                        }
                    }
                }
            }
            if end_frame && trace_render() {
                self.frame.traced_frames += 1;
                if self.frame.traced_frames % 60 == 1 {
                    tracing::info!(
                        "[trace] renderer: frame {} in {} passes, {draws} draws, screen {}x{}",
                        self.frame.frame_number,
                        passes.len(),
                        self.targets.screen_size.0,
                        self.targets.screen_size.1,
                    );
                }
            }
            // Batch mid-frame command submissions into a single `CommandEncoder` / `queue.submit`
            // until `Command::EndFrame` or a synchronization/hazard boundary (bounded by the
            // pending budget so offscreen workloads without `EndFrame` stay memory-bounded).
            if !end_frame
                && preview_publish.is_none()
                && thumbnail_publishes.is_empty()
                && !self.exceeds_pending_budget(&passes)
            {
                if passes.is_empty() {
                    self.recycle_passes_scratch(std::mem::take(&mut passes));
                } else {
                    self.batch.deferred_passes = std::mem::take(&mut passes);
                }
                self.batch.deferred_open = open;
                return true;
            }
            if !passes.is_empty() || end_frames_seen > 0 {
                self.process_packed(&mut passes);
                closed_in_encode =
                    self.encode_frame(std::mem::take(&mut passes), end_frames_seen > 0);
                self.reset_pending_batch();
            } else {
                self.recycle_passes_scratch(std::mem::take(&mut passes));
            }
            if let Some((handle, is_render_target)) = preview_publish.take()
                && let Some(slot) = self.frame.published_preview.as_ref()
            {
                if handle == 0 {
                    *slot.lock().unwrap() = None;
                } else if let Some(gpu) = self.resources.textures.get(&handle)
                    && gpu.texture.dimension() == wgpu::TextureDimension::D2
                    && !gpu.depth_only
                    && gpu.samples == 1
                {
                    let size = gpu.texture.size();
                    let fmt = gpu.texture.format();
                    let gamma_source = if is_render_target {
                        self.targets.color_space == 0 && !fmt.is_srgb()
                    } else {
                        !fmt.is_srgb()
                    };
                    let top_down = is_render_target && self.gpu.conventions.top_down(false);
                    let mip_count = gpu.texture.mip_level_count().max(1);
                    let mut guard = slot.lock().unwrap();
                    let same_resource = guard.as_ref().is_some_and(|prev| {
                        prev.handle == handle
                            && prev.texture == gpu.texture
                            && prev.width == size.width
                            && prev.height == size.height
                            && prev.mip_count == mip_count
                            && prev.top_down == top_down
                            && prev.gamma_source == gamma_source
                            && prev.alpha_only == gpu.alpha_only
                            && prev.is_render_target == is_render_target
                    });
                    if !same_resource {
                        self.frame.preview_generation =
                            self.frame.preview_generation.wrapping_add(1).max(1);
                        *guard = Some(PublishedPreviewTexture {
                            handle,
                            texture: gpu.texture.clone(),
                            width: size.width,
                            height: size.height,
                            mip_count,
                            top_down,
                            gamma_source,
                            alpha_only: gpu.alpha_only,
                            is_render_target,
                            generation: self.frame.preview_generation,
                        });
                    }
                    drop(guard);
                } else {
                    *slot.lock().unwrap() = None;
                };
            }
            if !thumbnail_publishes.is_empty()
                && let Some(slot) = self.frame.published_thumbnails.as_ref()
            {
                let mut guard = slot.lock().unwrap();
                for (handle, is_render_target) in thumbnail_publishes.drain(..) {
                    if let Some(gpu) = self.resources.textures.get(&handle)
                        && gpu.texture.dimension() == wgpu::TextureDimension::D2
                        && !gpu.depth_only
                        && gpu.samples == 1
                    {
                        let size = gpu.texture.size();
                        let fmt = gpu.texture.format();
                        let gamma_source = if is_render_target {
                            self.targets.color_space == 0 && !fmt.is_srgb()
                        } else {
                            !fmt.is_srgb()
                        };
                        let top_down = is_render_target && self.gpu.conventions.top_down(false);
                        let mip_count = gpu.texture.mip_level_count().max(1);
                        self.frame.preview_generation =
                            self.frame.preview_generation.wrapping_add(1).max(1);
                        let entry = PublishedPreviewTexture {
                            handle,
                            texture: gpu.texture.clone(),
                            width: size.width,
                            height: size.height,
                            mip_count,
                            top_down,
                            gamma_source,
                            alpha_only: gpu.alpha_only,
                            is_render_target,
                            generation: self.frame.preview_generation,
                        };
                        if let Some(pos) = guard.iter().position(|e| e.handle == handle) {
                            guard[pos] = entry;
                        } else {
                            if guard.len() >= 256 {
                                guard.remove(0);
                            }
                            guard.push(entry);
                        }
                    }
                }
            }
            if end_frame {
                // On GLES, run the non-blocking poll inside the already-pinned EGL context so
                // reclaiming StagingRing buffers does not incur a separate `eglMakeCurrent` pair.
                if self.gpu.is_gles {
                    let poll_t0 = perf_enabled.then(Instant::now);
                    let _ = self.gpu.device.poll(wgpu::PollType::Poll);
                    if let Some(t0) = poll_t0 {
                        self.frame.perf.poll_us += t0.elapsed().as_micros() as u64;
                    }
                }
            }
            true
        };
        if pin_gles {
            crate::gl_interop::deferring_forgets(|| {
                loop {
                    let deadline = Some(std::time::Instant::now() + GL_PIN_BURST);
                    if device.with_gles_context_pinned(|| run_burst(deadline)) {
                        break;
                    }
                    std::thread::yield_now();
                }
            });
        } else {
            run_burst(None);
        }
        drop(run_burst);
        // What plugins encoded from scripts this frame runs after its work.
        #[cfg(any(target_os = "macos", target_os = "ios"))]
        if end_frame && self.gpu.metal_plugins.is_some() {
            plugins_metal::commit_outside();
            // Scripts' encoders are over the screen of the latest frame or callback.
            self.publish_metal_screen();
        }
        #[cfg(target_os = "macos")]
        if end_frames_seen > 0
            && let Some(timing) = self.gpu.metal_timing.as_mut()
        {
            for _ in 0..end_frames_seen {
                timing.end_frame();
            }
        }
        let remaining_end_frames = end_frames_seen.saturating_sub(usize::from(closed_in_encode));
        if remaining_end_frames > 0
            && let Some(timing) = self.gpu.vulkan_timing.as_mut()
        {
            for _ in 0..remaining_end_frames {
                timing.end_frame(&self.gpu.device, &self.gpu.queue);
            }
        }
        #[cfg(target_os = "linux")]
        if end_frame && let Some(plugins) = self.gpu.vulkan_plugins.as_mut() {
            // What plugins used in frames the GPU finished is freed; when it finishes this one,
            // what they used in it may be.
            plugins.free_retired(
                self.gpu
                    .frames_completed
                    .load(std::sync::atomic::Ordering::Acquire),
            );
            let completed = self.gpu.frames_completed.clone();
            let frame = self.frame.frame_number;
            self.gpu.queue.on_submitted_work_done(move || {
                completed.fetch_max(frame, std::sync::atomic::Ordering::AcqRel);
            });
        }
        if let Some(t0) = perf_exec_t0 {
            self.frame.perf.exec_us += t0.elapsed().as_micros() as u64;
        }
        if end_frame {
            if !self.gpu.is_gles {
                let poll_t0 = perf_enabled.then(Instant::now);
                let _ = self.gpu.device.poll(wgpu::PollType::Poll);
                if let Some(t0) = poll_t0 {
                    self.frame.perf.poll_us += t0.elapsed().as_micros() as u64;
                }
            }
            if let Some(timing) = self.gpu.vulkan_timing.as_mut() {
                timing.poll_completed();
            }
            if let Some(cache) = self.gpu.pipeline_cache.as_ref() {
                cache.maybe_periodic_flush();
            }
            let slot = self.targets.screen_slot;
            let space = self.targets.color_space;
            let screen = self.ensure_screen(slot).view(space).0.clone();
            self.frame.frame_stats.render_thread_ms =
                self.frame.frame_started.elapsed().as_secs_f32() * 1000.0;
            let entry = Presented {
                color: screen,
                size: self.targets.screen_size,
                fixed_game_view: self.frame.fixed_game_view,
                color_space: self.targets.color_space,
                top_down: self.gpu.conventions.top_down(true),
                frame: self.frame.frame_number,
                is_scene_view: self.frame.frame_is_scene_view,
                stats: self.frame.frame_stats,
                slot,
            };
            if self.frame.frame_is_scene_view {
                self.targets.last_scene_slot = Some(slot);
                if let Some(scene_slot) = self.frame.presented_scene.as_ref() {
                    *scene_slot.lock().unwrap() = Some(entry.clone());
                }
            } else {
                self.targets.last_game_slot = Some(slot);
                if let Some(game_slot) = self.frame.presented_game.as_ref() {
                    *game_slot.lock().unwrap() = Some(entry.clone());
                }
            }
            if self.frame.frame_debug_active {
                let mut total_tris = 0u64;
                let mut total_verts = 0u64;
                for ev in &self.frame.frame_debug_events {
                    total_tris = total_tris.saturating_add(ev.triangle_count);
                    total_verts = total_verts.saturating_add(
                        u64::from(ev.vertex_count).saturating_mul(u64::from(ev.instances.max(1))),
                    );
                }
                crate::frame_debugger::publish_snapshot(
                    crate::frame_debugger::FrameDebuggerSnapshot {
                        frame_number: self.frame.frame_number,
                        is_scene_view: self.frame.frame_is_scene_view,
                        target_width: self.targets.screen_size.0,
                        target_height: self.targets.screen_size.1,
                        total_draws: self.frame.frame_debug_draw_cursor,
                        executed_draws: self.frame.frame_debug_executed_draws,
                        set_pass_calls: self.frame.frame_stats.set_pass_calls,
                        total_triangles: total_tris,
                        total_vertices: total_verts,
                        passes: self.frame.frame_debug_passes.clone(),
                        events: self.frame.frame_debug_events.clone(),
                    },
                );
            }
            *self.frame.presented.lock().unwrap() = Some(entry);
            if perf_enabled {
                let p = &mut self.frame.perf;
                p.frames += 1;
                p.draws += u64::from(self.frame.frame_stats.draw_calls);
                p.setpass += u64::from(self.frame.frame_stats.set_pass_calls);
                p.passes += u64::from(self.frame.frame_stats.render_passes);
                p.shadow_passes += u64::from(self.frame.frame_stats.shadow_passes);
                p.shadow_draws += u64::from(self.frame.frame_stats.shadow_caster_draws);
                if p.frames >= 60 || (p.frames >= 15 && p.exec_us >= 2_000_000) {
                    let n = f64::from(p.frames);
                    let avg_exec = p.exec_us as f64 / (1000.0 * n);
                    let avg_pre = p.precompile_us as f64 / (1000.0 * n);
                    let avg_enc = p.encode_us as f64 / (1000.0 * n);
                    let avg_sub = p.submit_us as f64 / (1000.0 * n);
                    let avg_poll = p.poll_us as f64 / (1000.0 * n);
                    let avg_up = p.upload_us as f64 / (1000.0 * n);
                    let avg_gles_drain = p.gles_drain_us as f64 / (1000.0 * n);
                    let avg_plan = (avg_exec - avg_pre - avg_enc - avg_gles_drain).max(0.0);
                    let extra = format!(
                        "frames={} pre_ms={:.2} plan_ms={:.2} enc_ms={:.2} sub_ms={:.2} poll_ms={:.2} up_ms={:.2} cmds={:.0} draws={:.0} setpass={:.0} passes={:.1} spasses={:.1} sdraws={:.0} flushes={:.1} bg_new={:.1} deforms={:.1} m_up={:.1} t_up={:.1} mat_up={:.1} srp_hit={:.0} srp_miss={:.0}",
                        p.frames,
                        avg_pre,
                        avg_plan,
                        avg_enc,
                        avg_sub,
                        avg_poll,
                        avg_up,
                        p.cmds as f64 / n,
                        p.draws as f64 / n,
                        p.setpass as f64 / n,
                        p.passes as f64 / n,
                        p.shadow_passes as f64 / n,
                        p.shadow_draws as f64 / n,
                        p.flushes as f64 / n,
                        p.bg_creates as f64 / n,
                        p.deforms as f64 / n,
                        p.mesh_uploads as f64 / n,
                        p.tex_uploads as f64 / n,
                        p.mat_updates as f64 / n,
                        p.srp_hits as f64 / n,
                        p.srp_misses as f64 / n,
                    );
                    *p = RenderPerfAccum::default();
                    crate::stage_profile::emit_phase("render_perf", avg_exec, &extra);
                }
            }
        }
    }
}
