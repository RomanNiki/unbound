//! Render pass coalescing, command encoding, GPU submission/timing, and pixel/texture readback.

use super::*;

pub(super) enum TextureReadPlan {
    Immediate(Option<Vec<u8>>),
    Copy {
        source: wgpu::Texture,
        mip: u32,
        layer: u32,
        x0: u32,
        y0: u32,
        w: u32,
        h: u32,
        row: u32,
        copy_len: u64,
        decode: readback::TextureDecodeParams,
    },
}

impl UnityRenderer {
    /// Encodes and queues the work planned so far (before a GPU fence, readback, or budget overflow).
    /// Returns `true` if a GPU submission was issued.
    pub(super) fn flush_ops(&mut self, ops: &mut Vec<Op>, open: &mut bool) -> bool {
        if ops.is_empty()
            && self.batch.pre_stage_copies.is_empty()
            && self.batch.pre_stage_direct_copies.is_empty()
            && self.batch.pre_stage_mesh_copies.is_empty()
        {
            return false;
        }
        self.process_packed(ops);
        self.encode(std::mem::take(ops));
        self.reset_pending_batch();
        *open = false;
        true
    }

    pub(super) fn recycle_passes_scratch(&mut self, mut passes: Vec<Op>) {
        debug_assert!(passes.is_empty());
        if passes.capacity() > self.batch.passes_scratch.capacity() {
            if passes.capacity() > MAX_POOLED_PASSES_CAP {
                passes.shrink_to(MAX_POOLED_PASSES_CAP);
            }
            self.batch.passes_scratch = passes;
        }
    }

    /// Folds consecutive empty clear-only render passes into the immediately following draw pass
    /// when that pass binds the same color/depth attachments (avoiding standalone clear-store +
    /// reload DRAM round-trips on tile-based GPUs, including multi-RT G-buffer clear runs).
    /// Never reorders a clear past any draw pass, non-pass op, or kept clear targeting the same
    /// attachment.
    pub(super) fn coalesce_empty_clear_passes(passes: &mut Vec<Op>) {
        let len = passes.len();
        if len < 2 {
            return;
        }
        let is_foldable_clear = |op: &Op| match op {
            Op::Pass(p) => {
                p.items.is_empty()
                    && p.args.is_empty()
                    && p.windows.is_empty()
                    && p.seed.is_none()
                    && p.native_depth.is_none()
                    && p.target.extra.is_empty()
                    && p.target.resolve.is_none()
                    && p.target.native_packed == wgpu::MetalPackedFormat::None
                    && (matches!(p.color_load, wgpu::LoadOp::Clear(_)) || p.depth_clear.is_some())
            }
            _ => false,
        };
        let mut drop_mask = vec![false; len];
        let mut i = 0;
        while i < len {
            if !is_foldable_clear(&passes[i]) {
                i += 1;
                continue;
            }
            let run_start = i;
            let mut j = i + 1;
            while j < len && is_foldable_clear(&passes[j]) {
                j += 1;
            }
            if j < len
                && matches!(
                    &passes[j],
                    Op::Pass(next)
                        if next.seed.is_none()
                            && next.target.native_packed == wgpu::MetalPackedFormat::None
                            && next
                                .target
                                .extra
                                .iter()
                                .all(|e| e.native_packed == wgpu::MetalPackedFormat::None)
                )
            {
                let (prefix, tail) = passes.split_at_mut(j);
                let Op::Pass(next) = &mut tail[0] else {
                    unreachable!();
                };
                let mut blocked_colors: Vec<(&wgpu::TextureView, Option<u32>)> = Vec::new();
                let mut blocked_depths: Vec<&wgpu::TextureView> = Vec::new();
                for idx in (run_start..j).rev() {
                    let Op::Pass(p) = &prefix[idx] else {
                        continue;
                    };
                    let clears_color = matches!(p.color_load, wgpu::LoadOp::Clear(_));
                    let clears_depth = p.depth_clear.is_some();

                    let color_blocked = clears_color
                        && p.target
                            .color
                            .as_ref()
                            .is_some_and(|pv| blocked_colors.contains(&(pv, p.target.depth_slice)));
                    let depth_blocked = clears_depth
                        && p.target
                            .depth
                            .as_ref()
                            .is_some_and(|dv| blocked_depths.contains(&dv));

                    let color_slot = if clears_color && !color_blocked {
                        p.target.color.as_ref().and_then(|pv| {
                            if next.target.color.as_ref() == Some(pv)
                                && next.target.depth_slice == p.target.depth_slice
                            {
                                Some(0usize)
                            } else {
                                next.target
                                    .extra
                                    .iter()
                                    .position(|e| {
                                        &e.color == pv && e.depth_slice == p.target.depth_slice
                                    })
                                    .map(|k| k + 1)
                            }
                        })
                    } else {
                        None
                    };
                    let can_fold_color = !clears_color || color_slot.is_some();
                    let can_fold_depth = !clears_depth
                        || (!depth_blocked
                            && p.target.depth.is_some()
                            && next.target.depth == p.target.depth);

                    if can_fold_color && can_fold_depth {
                        if let Some(slot) = color_slot {
                            if slot == 0 {
                                if !next.target.extra.is_empty()
                                    && next.extra_color_loads.is_empty()
                                {
                                    next.extra_color_loads =
                                        vec![next.color_load; next.target.extra.len()];
                                }
                                if matches!(next.color_load, wgpu::LoadOp::Load) {
                                    next.color_load = p.color_load;
                                }
                            } else {
                                let extra_idx = slot - 1;
                                if next.extra_color_loads.is_empty() {
                                    next.extra_color_loads =
                                        vec![next.color_load; next.target.extra.len()];
                                }
                                if matches!(next.extra_color_loads[extra_idx], wgpu::LoadOp::Load) {
                                    next.extra_color_loads[extra_idx] = p.color_load;
                                }
                            }
                        }
                        if clears_depth && next.depth_clear.is_none() {
                            next.depth_clear = p.depth_clear;
                        }
                        drop_mask[idx] = true;
                    } else {
                        if clears_color && let Some(pv) = p.target.color.as_ref() {
                            blocked_colors.push((pv, p.target.depth_slice));
                        }
                        if clears_depth && let Some(dv) = p.target.depth.as_ref() {
                            blocked_depths.push(dv);
                        }
                    }
                }
            }
            i = j;
        }
        if drop_mask.iter().any(|&d| d) {
            let mut idx = 0;
            passes.retain(|_| {
                let keep = !drop_mask[idx];
                idx += 1;
                keep
            });
        }
    }

    /// Uploads the planned uniforms and staged writes through [`StagingRing`], encodes the passes
    /// into a single `CommandEncoder`, and submits once.
    pub(super) fn encode(&mut self, passes: Vec<Op>) {
        self.encode_frame(passes, false);
    }

    /// Encodes `passes` into a single `CommandEncoder` and submits once. When `closing_frame` is
    /// true and Vulkan timestamp timing is active, brackets the closing timestamp and resolve
    /// inside the same encoder and returns `true`.
    pub(super) fn encode_frame(&mut self, mut passes: Vec<Op>, closing_frame: bool) -> bool {
        let perf_t0 = crate::stage_profile::is_enabled().then(Instant::now);
        if passes.is_empty()
            && self.batch.pre_stage_copies.is_empty()
            && self.batch.pre_stage_direct_copies.is_empty()
            && self.batch.pre_stage_mesh_copies.is_empty()
        {
            for dc in self.batch.pre_stage_direct_chunks.drain(..) {
                self.batch.staging_ring.return_mapped_unused(dc.chunk);
            }
            self.batch.pre_stage_direct_targets.clear();
            self.batch.pre_stage_direct_bytes = 0;
            let mut upload = self.shaders.compiled.take_mapped_upload();
            for (buf, sz, frame) in upload.unused_mapped.drain(..) {
                self.batch
                    .staging_ring
                    .return_mapped_unused(staging::AcquiredChunk::from_parts(buf, sz, frame));
            }
            for chunk in upload.chunks {
                self.batch
                    .staging_ring
                    .recycle(staging::AcquiredChunk::from_parts(
                        chunk.buffer,
                        chunk.size,
                        chunk.last_used_frame,
                    ));
            }
            self.recycle_passes_scratch(passes);
            return false;
        }
        Self::coalesce_empty_clear_passes(&mut passes);
        let device = self.gpu.device.clone();
        const _: () = assert!(size_of::<DrawUniform>() == DRAW_SLOT as usize);
        let draw_bytes_len = self.batch.uniforms.len() * size_of::<DrawUniform>();
        let compiled_has_used = self.shaders.compiled.has_used();
        if draw_bytes_len > 0 || compiled_has_used {
            let bytes = self.batch.uniforms.len().max(1) as u64 * DRAW_SLOT;
            if self
                .batch
                .draw_buffer
                .as_ref()
                .is_none_or(|b| b.size() < bytes)
            {
                let buffer = device.create_buffer(&wgpu::BufferDescriptor {
                    label: Some("unbound draws"),
                    size: staging::rounded_buffer_size(
                        bytes,
                        DRAW_SLOT * 64,
                        device.limits().max_buffer_size,
                    ),
                    usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
                    mapped_at_creation: false,
                });
                self.batch.draw_bind_group =
                    Some(device.create_bind_group(&wgpu::BindGroupDescriptor {
                        label: Some("unbound draws"),
                        layout: &self.shaders.pipelines.draw_layout,
                        entries: &[wgpu::BindGroupEntry {
                            binding: 0,
                            resource: wgpu::BindingResource::Buffer(wgpu::BufferBinding {
                                buffer: &buffer,
                                offset: 0,
                                size: wgpu::BufferSize::new(size_of::<DrawUniform>() as u64),
                            }),
                        }],
                    }));
                self.batch.draw_buffer = Some(buffer);
                self.batch.draw_buffer_gen = self.batch.draw_buffer_gen.wrapping_add(1).max(1);
            }
        }
        let compiled_buffer = if compiled_has_used {
            self.shaders
                .compiled
                .prepare_buffers_and_groups(
                    &device,
                    self.batch.draw_buffer.as_ref().unwrap(),
                    self.batch.draw_buffer_gen,
                    size_of::<DrawUniform>() as u64,
                )
                .cloned()
        } else {
            None
        };
        let mut compiled_upload = if compiled_buffer.is_some() {
            let mut upload = self.shaders.compiled.take_mapped_upload();
            for (buf, sz, frame) in upload.unused_mapped.drain(..) {
                self.batch
                    .staging_ring
                    .return_mapped_unused(staging::AcquiredChunk::from_parts(buf, sz, frame));
            }
            Some(upload)
        } else {
            None
        };

        let pre_len = self.batch.pre_stage_uploads.len();
        let pre_aligned = pre_len.next_multiple_of(4);
        let in_batch_len = self.batch.staging_uploads.len();
        let in_batch_aligned = in_batch_len.next_multiple_of(4);
        let draw_aligned = draw_bytes_len.next_multiple_of(4);
        let compiled_fallback_len = if compiled_upload.as_ref().is_some_and(|u| u.has_fallback) {
            self.shaders.compiled.data_bytes().len()
        } else {
            0
        };
        let compiled_fallback_aligned = compiled_fallback_len.next_multiple_of(4);
        let compiled_fallback_dst = compiled_upload
            .as_ref()
            .map_or(0, |u| u.fallback_dst_offset);

        let pre_off = 0u64;
        let in_batch_off = pre_aligned as u64;
        let draw_off = in_batch_off + in_batch_aligned as u64;
        let compiled_off = draw_off + draw_aligned as u64;
        let total_upload_bytes = compiled_off + compiled_fallback_aligned as u64;

        if pre_len + in_batch_len > STAGING_HIGH_WATER_BYTES as usize {
            self.batch.staging_high_water_frame = self.frame.frame_number;
        }

        let mut ring_chunk =
            self.batch
                .staging_ring
                .acquire(&device, total_upload_bytes, self.frame.frame_number);
        let mut fallback_pre_buf: Option<wgpu::Buffer> = None;
        let mut fallback_in_batch_buf: Option<wgpu::Buffer> = None;

        let mut mapped_ok = false;
        if let Some(chunk) = ring_chunk.as_ref() {
            if let Ok(mut mapped) = chunk
                .buffer
                .slice(0..total_upload_bytes)
                .get_mapped_range_mut()
            {
                if pre_len > 0 {
                    mapped
                        .slice(..pre_len)
                        .copy_from_slice(&self.batch.pre_stage_uploads);
                    if pre_aligned > pre_len {
                        mapped.slice(pre_len..pre_aligned).fill(0);
                    }
                }
                if in_batch_len > 0 {
                    let s = in_batch_off as usize;
                    mapped
                        .slice(s..s + in_batch_len)
                        .copy_from_slice(&self.batch.staging_uploads);
                    if in_batch_aligned > in_batch_len {
                        mapped.slice(s + in_batch_len..s + in_batch_aligned).fill(0);
                    }
                }
                if draw_bytes_len > 0 {
                    let s = draw_off as usize;
                    mapped
                        .slice(s..s + draw_bytes_len)
                        .copy_from_slice(bytemuck::cast_slice(&self.batch.uniforms));
                }
                if compiled_fallback_len > 0 {
                    let s = compiled_off as usize;
                    mapped
                        .slice(s..s + compiled_fallback_len)
                        .copy_from_slice(self.shaders.compiled.data_bytes());
                    if compiled_fallback_aligned > compiled_fallback_len {
                        mapped
                            .slice(s + compiled_fallback_len..s + compiled_fallback_aligned)
                            .fill(0);
                    }
                }
                drop(mapped);
                chunk.buffer.unmap();
                mapped_ok = true;
            }
        }
        if !mapped_ok {
            ring_chunk = None;
        }
        if ring_chunk.is_none() && total_upload_bytes > 0 {
            // Fallback when total upload exceeds `device.limits().max_buffer_size`.
            if pre_len > 0 {
                let buf = device.create_buffer(&wgpu::BufferDescriptor {
                    label: Some("unbound fallback pre-staging"),
                    size: pre_aligned as u64,
                    usage: wgpu::BufferUsages::COPY_SRC | wgpu::BufferUsages::COPY_DST,
                    mapped_at_creation: false,
                });
                self.gpu
                    .queue
                    .write_buffer(&buf, 0, &self.batch.pre_stage_uploads);
                fallback_pre_buf = Some(buf);
            }
            if in_batch_len > 0 {
                let buf = device.create_buffer(&wgpu::BufferDescriptor {
                    label: Some("unbound fallback staging"),
                    size: in_batch_aligned as u64,
                    usage: wgpu::BufferUsages::COPY_SRC | wgpu::BufferUsages::COPY_DST,
                    mapped_at_creation: false,
                });
                self.gpu
                    .queue
                    .write_buffer(&buf, 0, &self.batch.staging_uploads);
                fallback_in_batch_buf = Some(buf);
            }
            if draw_bytes_len > 0 {
                self.gpu.queue.write_buffer(
                    self.batch.draw_buffer.as_ref().unwrap(),
                    0,
                    bytemuck::cast_slice(&self.batch.uniforms),
                );
            }
            if compiled_fallback_len > 0 {
                self.gpu.queue.write_buffer(
                    compiled_buffer.as_ref().unwrap(),
                    compiled_fallback_dst,
                    self.shaders.compiled.data_bytes(),
                );
            }
        }

        let draw_bg = self.batch.draw_bind_group.clone();
        let mut encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
            label: Some("unbound commands"),
        });
        if let Some(timing) = self.gpu.vulkan_timing.as_mut() {
            timing.begin_encoder(&mut encoder);
        }
        self.batch.indirect_args.clear_used_ranges(&mut encoder);
        if let Some(upload) = compiled_upload.as_ref()
            && let Some(dst_buf) = compiled_buffer.as_ref()
        {
            for c in &upload.chunks {
                encoder.copy_buffer_to_buffer(&c.buffer, 0, dst_buf, c.dst_offset, c.written);
            }
        }
        let mut direct_pre_chunks = std::mem::take(&mut self.batch.pre_stage_direct_chunks);
        let direct_pre_copies = std::mem::take(&mut self.batch.pre_stage_direct_copies);
        self.batch.pre_stage_direct_targets.clear();
        self.batch.pre_stage_direct_bytes = 0;
        for dc in &direct_pre_chunks {
            dc.chunk.buffer.unmap();
        }
        if !direct_pre_copies.is_empty() {
            for copy in &direct_pre_copies {
                encoder.copy_buffer_to_buffer(
                    &direct_pre_chunks[copy.chunk_idx].chunk.buffer,
                    copy.src_offset,
                    &copy.destination,
                    copy.dst_offset,
                    copy.size,
                );
            }
        }
        let mesh_section_copies = std::mem::take(&mut self.batch.pre_stage_mesh_copies);
        for copy in &mesh_section_copies {
            encoder.copy_buffer_to_buffer(
                &copy.source,
                copy.offset,
                &copy.destination,
                copy.offset,
                copy.size,
            );
        }
        if let Some(chunk) = ring_chunk.as_ref() {
            for copy in &self.batch.pre_stage_copies {
                copy.encode(&mut encoder, &chunk.buffer, pre_off);
            }
            if draw_bytes_len > 0 {
                encoder.copy_buffer_to_buffer(
                    &chunk.buffer,
                    draw_off,
                    self.batch.draw_buffer.as_ref().unwrap(),
                    0,
                    draw_aligned as u64,
                );
            }
            if compiled_fallback_len > 0 {
                encoder.copy_buffer_to_buffer(
                    &chunk.buffer,
                    compiled_off,
                    compiled_buffer.as_ref().unwrap(),
                    compiled_fallback_dst,
                    compiled_fallback_aligned as u64,
                );
            }
        } else if let Some(buf) = fallback_pre_buf.as_ref() {
            for copy in &self.batch.pre_stage_copies {
                copy.encode(&mut encoder, buf, 0);
            }
        }
        let mut submitted_readbacks = Vec::new();
        let desaturate_count = passes
            .iter()
            .filter(|op| matches!(op, Op::Desaturate(_)))
            .count() as u32;
        let desaturate_uniform =
            (desaturate_count > 0).then(|| self.ensure_desaturate_uniform(desaturate_count));
        let mut desaturate_slot = 0u32;
        let outline_count = passes
            .iter()
            .filter(|op| matches!(op, Op::SelectionOutline(_)))
            .count() as u32;
        let outline_uniform =
            (outline_count > 0).then(|| self.ensure_selection_outline_uniform(outline_count));
        let mut outline_slot = 0u32;
        let mut op_idx = 0usize;
        while op_idx < passes.len() {
            if matches!(passes[op_idx], Op::Dispatch(_)) {
                let start = op_idx;
                while op_idx < passes.len() && matches!(passes[op_idx], Op::Dispatch(_)) {
                    op_idx += 1;
                }
                let timestamp_writes = self
                    .gpu
                    .vulkan_timing
                    .as_mut()
                    .and_then(|t| t.compute_pass_timestamp_writes());
                compute::encode_batch(
                    &mut encoder,
                    passes[start..op_idx].iter().filter_map(|op| match op {
                        Op::Dispatch(d) => Some(d),
                        _ => None,
                    }),
                    timestamp_writes,
                );
                continue;
            }
            let op = &mut passes[op_idx];
            op_idx += 1;
            let pass = match op {
                Op::Pass(pass) => pass,
                Op::StageCopy(copy) => {
                    if let Some(chunk) = ring_chunk.as_ref() {
                        copy.encode(&mut encoder, &chunk.buffer, in_batch_off);
                    } else if let Some(buf) = fallback_in_batch_buf.as_ref() {
                        copy.encode(&mut encoder, buf, 0);
                    }
                    continue;
                }
                Op::Mips(texture, format, packed, layers) => {
                    self.shaders
                        .mipmaps
                        .prepare(&device, texture, *format, *packed);
                    self.shaders.mipmaps.encode(
                        &mut encoder,
                        texture,
                        *format,
                        *packed,
                        0,
                        *layers,
                    );
                    continue;
                }
                Op::AsyncReadback(slot) => {
                    if let Some(req) = slot.take() {
                        req.encode(&mut encoder);
                        submitted_readbacks.push(req);
                    }
                    continue;
                }
                Op::Dispatch(_) => unreachable!(),
                Op::IndirectArgs(copy) => {
                    copy.encode(&mut encoder);
                    continue;
                }
                Op::Window(copy) => {
                    copy.encode(&mut encoder, self.shaders.compiled.uniform_buffer());
                    continue;
                }
                Op::BufferCopy(c) => {
                    compute::encode_copy(&mut encoder, c);
                    continue;
                }
                Op::DepthBlit(b) => {
                    #[cfg(target_os = "linux")]
                    if let Some(native) = &b.native {
                        native.encode(&mut encoder);
                        continue;
                    }
                    let (pipeline, layout) = self.depth_blit_pipeline(
                        b.source_samples > 1,
                        b.samples,
                        b.samples > 1 && b.samples == b.source_samples,
                        b.format,
                        b.resolve_sample,
                        b.flip,
                    );
                    let group = b.group.clone().unwrap_or_else(|| {
                        device.create_bind_group(&wgpu::BindGroupDescriptor {
                            label: Some("unbound depth blit"),
                            layout: &layout,
                            entries: &[wgpu::BindGroupEntry {
                                binding: 0,
                                resource: wgpu::BindingResource::TextureView(&b.source),
                            }],
                        })
                    });
                    let mut rp = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                        label: Some("unbound depth blit"),
                        color_attachments: &[],
                        depth_stencil_attachment: Some(wgpu::RenderPassDepthStencilAttachment {
                            view: &b.destination,
                            depth_ops: Some(wgpu::Operations {
                                load: wgpu::LoadOp::Load,
                                store: wgpu::StoreOp::Store,
                            }),
                            stencil_ops: b.format.has_stencil_aspect().then_some(
                                wgpu::Operations {
                                    load: wgpu::LoadOp::Load,
                                    store: wgpu::StoreOp::Store,
                                },
                            ),
                        }),
                        timestamp_writes: self
                            .gpu
                            .vulkan_timing
                            .as_mut()
                            .and_then(|t| t.render_pass_timestamp_writes()),
                        occlusion_query_set: None,
                        multiview_mask: None,
                    });
                    rp.set_pipeline(&pipeline);
                    rp.set_bind_group(0, &group, &[]);
                    rp.draw(0..3, 0..1);
                    drop(rp);
                    #[cfg(target_os = "linux")]
                    if let Some(native) = &b.native_after {
                        native.encode(&mut encoder);
                    }
                    continue;
                }
                Op::Desaturate(d) => {
                    let (uniform, stride, cap) = desaturate_uniform.as_ref().unwrap();
                    let offset = desaturate_slot * *stride;
                    desaturate_slot += 1;
                    encoder.copy_texture_to_texture(
                        wgpu::TexelCopyTextureInfo {
                            texture: &d.src_texture,
                            mip_level: 0,
                            origin: wgpu::Origin3d::ZERO,
                            aspect: wgpu::TextureAspect::All,
                        },
                        wgpu::TexelCopyTextureInfo {
                            texture: &d.scratch_texture,
                            mip_level: 0,
                            origin: wgpu::Origin3d::ZERO,
                            aspect: wgpu::TextureAspect::All,
                        },
                        d.size,
                    );
                    let (pipeline, layout) = self.desaturate_pipeline(d.format);
                    let mut param_bytes = [0u8; 32];
                    for (i, f) in d.params.iter().enumerate() {
                        param_bytes[i * 4..i * 4 + 4].copy_from_slice(&f.to_le_bytes());
                    }
                    self.gpu
                        .queue
                        .write_buffer(uniform, u64::from(offset), &param_bytes);
                    let group = self.desaturate_bind_group(
                        d.scratch_id,
                        &d.scratch_view,
                        d.format,
                        &layout,
                        uniform,
                        *cap,
                    );
                    let mut rp = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                        label: Some("unbound desaturate"),
                        color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                            view: &d.dst_view,
                            depth_slice: None,
                            resolve_target: None,
                            ops: wgpu::Operations {
                                load: wgpu::LoadOp::Load,
                                store: wgpu::StoreOp::Store,
                            },
                        })],
                        depth_stencil_attachment: None,
                        timestamp_writes: self
                            .gpu
                            .vulkan_timing
                            .as_mut()
                            .and_then(|t| t.render_pass_timestamp_writes()),
                        occlusion_query_set: None,
                        multiview_mask: None,
                    });
                    rp.set_pipeline(&pipeline);
                    rp.set_bind_group(0, &group, &[offset]);
                    rp.draw(0..3, 0..1);
                    continue;
                }
                Op::SelectionOutline(o) => {
                    let (uniform, stride, cap) = outline_uniform.as_ref().unwrap();
                    let offset = outline_slot * *stride;
                    outline_slot += 1;
                    let (pipeline, layout) = self.selection_outline_pipeline(o.format, o.samples);
                    let mut param_bytes = [0u8; 64];
                    for (i, f) in o.params.iter().enumerate() {
                        param_bytes[i * 4..i * 4 + 4].copy_from_slice(&f.to_le_bytes());
                    }
                    self.gpu
                        .queue
                        .write_buffer(uniform, u64::from(offset), &param_bytes);
                    let group = self.selection_outline_bind_group(
                        o.mask_handle,
                        o.mask_generation,
                        &o.mask_view,
                        o.format,
                        o.samples,
                        &layout,
                        uniform,
                        *cap,
                    );
                    let mut rp = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                        label: Some("unbound selection outline"),
                        color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                            view: &o.dst_view,
                            depth_slice: None,
                            resolve_target: o.resolve_view.as_ref(),
                            ops: wgpu::Operations {
                                load: wgpu::LoadOp::Load,
                                store: wgpu::StoreOp::Store,
                            },
                        })],
                        depth_stencil_attachment: None,
                        timestamp_writes: self
                            .gpu
                            .vulkan_timing
                            .as_mut()
                            .and_then(|t| t.render_pass_timestamp_writes()),
                        occlusion_query_set: None,
                        multiview_mask: None,
                    });
                    rp.set_pipeline(&pipeline);
                    rp.set_bind_group(0, &group, &[offset]);
                    rp.draw(0..3, 0..1);
                    continue;
                }
                Op::DepthCopy(c) => {
                    let filled = resources::filled_depth_copy(c.target.texture().format());
                    let (pipeline, layout) =
                        self.depth_copy_pipeline(c.kind, c.depth.texture().sample_count(), filled);
                    let group = device.create_bind_group(&wgpu::BindGroupDescriptor {
                        label: Some("unbound depth copy"),
                        layout: &layout,
                        entries: &[wgpu::BindGroupEntry {
                            binding: 0,
                            resource: wgpu::BindingResource::TextureView(&c.depth),
                        }],
                    });
                    let mut rp = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                        label: Some("unbound depth copy"),
                        color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                            view: &c.target,
                            depth_slice: None,
                            resolve_target: None,
                            ops: wgpu::Operations {
                                load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                                store: wgpu::StoreOp::Store,
                            },
                        })],
                        depth_stencil_attachment: None,
                        timestamp_writes: self
                            .gpu
                            .vulkan_timing
                            .as_mut()
                            .and_then(|t| t.render_pass_timestamp_writes()),
                        occlusion_query_set: None,
                        multiview_mask: None,
                    });
                    rp.set_pipeline(&pipeline);
                    rp.set_bind_group(0, &group, &[]);
                    rp.draw(0..3, 0..1);
                    continue;
                }
                Op::Copy(c) => {
                    // Texels in another storage are drawn into a level of the destination's first.
                    let repacked = c.channels.as_ref().map(|channels| {
                        let (pipeline, group, format, target_packed) = match channels.transfer {
                            ChannelTransfer::Storage(kind) => {
                                let (pipeline, layout) =
                                    self.depth_copy_pipeline(kind, c.source.sample_count(), false);
                                let group =
                                    Self::channel_copy_group(&device, &layout, &channels.source);
                                let target_format = match kind {
                                    CopyKind::Rg8ToRgba8Srgb => wgpu::TextureFormat::Rgba8UnormSrgb,
                                    CopyKind::Rgba8SrgbToRg8 => wgpu::TextureFormat::Rg8Unorm,
                                    _ => c.destination.format().remove_srgb_suffix(),
                                };
                                (pipeline, group, target_format, kind.native_packed())
                            }
                            ChannelTransfer::PackedBits {
                                source,
                                destination,
                                destination_format,
                                destination_packed,
                            } => {
                                let (pipeline, layout) = self.packed_bits_pipeline(
                                    source,
                                    destination,
                                    destination_format,
                                    destination_packed,
                                );
                                let group =
                                    Self::channel_copy_group(&device, &layout, &channels.source);
                                (pipeline, group, destination_format, destination_packed)
                            }
                            ChannelTransfer::Framebuffer {
                                srgb,
                                display,
                                destination_format,
                                destination_packed,
                            } => {
                                let repack;
                                let view = if let Some(FramebufferDisplay {
                                    format,
                                    resize_uniform,
                                }) = display
                                {
                                    repack = self.repack_texture(
                                        format,
                                        wgpu::MetalPackedFormat::None,
                                        channels.size,
                                        true,
                                    );
                                    let transfer = if resize_uniform.is_some() {
                                        FramebufferTransfer::ResizeToDisplay
                                    } else {
                                        FramebufferTransfer::LinearToDisplay
                                    };
                                    let (pipeline, group) = self.framebuffer_copy_resources(
                                        &channels.source,
                                        format,
                                        wgpu::MetalPackedFormat::None,
                                        transfer,
                                    );
                                    draw_channel_copy(
                                        &mut encoder,
                                        &repack.target,
                                        &pipeline,
                                        &group,
                                        resize_uniform
                                            .map(|offset| (draw_bg.as_ref().unwrap(), offset)),
                                    );
                                    repack.sample(srgb)
                                } else {
                                    &channels.source
                                };
                                let transfer = if srgb {
                                    FramebufferTransfer::SrgbToTexture
                                } else {
                                    FramebufferTransfer::UnormToTexture
                                };
                                let (pipeline, group) = self.framebuffer_copy_resources(
                                    view,
                                    destination_format,
                                    destination_packed,
                                    transfer,
                                );
                                (pipeline, group, destination_format, destination_packed)
                            }
                        };
                        let repacked =
                            self.repack_texture(format, target_packed, channels.size, false);
                        draw_channel_copy(&mut encoder, &repacked.target, &pipeline, &group, None);
                        repacked.texture
                    });
                    let (source, source_mip, source_origin) = match &repacked {
                        Some(texture) => (
                            texture,
                            0,
                            wgpu::Origin3d {
                                z: 0,
                                ..c.source_origin
                            },
                        ),
                        None => (&c.source, c.source_mip, c.source_origin),
                    };
                    c.encode_from(&mut encoder, (source, source_mip, source_origin));
                    continue;
                }
            };
            for copy in &pass.args {
                copy.encode(&mut encoder);
            }
            for copy in &pass.windows {
                copy.encode(&mut encoder, self.shaders.compiled.uniform_buffer());
            }
            if let (Some(seed), wgpu::LoadOp::Load) = (&pass.seed, pass.color_load)
                && let Some((texture, ..)) = &pass.target.texture
                && seed.size() == texture.size()
            {
                encoder.copy_texture_to_texture(
                    seed.as_image_copy(),
                    texture.as_image_copy(),
                    texture.size(),
                );
            }
            // The first color, then the further ones (cleared or loaded alike; integer ones
            // store the clear color's bits or truncate floats as their device does, packed ones
            // round it as their device does).
            let conventions = self.gpu.conventions;
            let load =
                |op: wgpu::LoadOp<wgpu::Color>, format, alpha_one, packed, native_packed, level| {
                    match op {
                        wgpu::LoadOp::Clear(mut c) => {
                            if alpha_one {
                                c.a = 1.0;
                            }
                            let c = if native_packed != wgpu::MetalPackedFormat::None {
                                c
                            } else {
                                let c = resources::unorm8_clear_color(format, c);
                                let [r, g, b, a] = packed_clear(
                                    conventions,
                                    packed,
                                    level,
                                    [c.r as f32, c.g as f32, c.b as f32, c.a as f32],
                                );
                                if packed == 0 {
                                    c
                                } else {
                                    wgpu::Color {
                                        r: r as f64,
                                        g: g as f64,
                                        b: b as f64,
                                        a: a as f64,
                                    }
                                }
                            };
                            wgpu::LoadOp::Clear(resources::integer_clear_with_mode(
                                format,
                                c,
                                conventions.integer_clear_truncates_float,
                            ))
                        }
                        load => load,
                    }
                };
            let mut colors_stack: [Option<wgpu::RenderPassColorAttachment<'_>>; 8] =
                [const { None }; 8];
            let mut colors_len = 0usize;
            let mut colors_overflow: Vec<Option<wgpu::RenderPassColorAttachment<'_>>> = Vec::new();
            let total_colors =
                usize::from(pass.target.color.is_some() && pass.target.format.is_some())
                    + pass.target.extra.len();
            if let Some((view, format)) = pass.target.color.as_ref().zip(pass.target.format) {
                let att = Some(wgpu::RenderPassColorAttachment {
                    view,
                    depth_slice: pass.target.depth_slice,
                    resolve_target: pass.target.resolve.as_ref(),
                    ops: wgpu::Operations {
                        load: load(
                            pass.color_load,
                            format,
                            pass.target.alpha_one,
                            pass.target.packed,
                            pass.target.native_packed,
                            level_of(&pass.target.texture),
                        ),
                        store: wgpu::StoreOp::Store,
                    },
                });
                if total_colors <= colors_stack.len() {
                    colors_stack[colors_len] = att;
                    colors_len += 1;
                } else {
                    colors_overflow.push(att);
                }
            }
            for (idx, e) in pass.target.extra.iter().enumerate() {
                let op = pass
                    .extra_color_loads
                    .get(idx)
                    .copied()
                    .unwrap_or(pass.color_load);
                let att = Some(wgpu::RenderPassColorAttachment {
                    view: &e.color,
                    depth_slice: e.depth_slice,
                    resolve_target: e.resolve.as_ref(),
                    ops: wgpu::Operations {
                        load: load(
                            op,
                            e.format,
                            e.alpha_one,
                            e.packed,
                            e.native_packed,
                            level_of(&e.texture),
                        ),
                        store: wgpu::StoreOp::Store,
                    },
                });
                if total_colors <= colors_stack.len() {
                    colors_stack[colors_len] = att;
                    colors_len += 1;
                } else {
                    colors_overflow.push(att);
                }
            }
            let colors: &[Option<wgpu::RenderPassColorAttachment<'_>>] =
                if total_colors <= colors_stack.len() {
                    &colors_stack[..colors_len]
                } else {
                    &colors_overflow
                };
            let is_shadow_pass = pass.target.format.is_none() && pass.target.depth.is_some();
            self.frame.frame_stats.render_passes =
                self.frame.frame_stats.render_passes.saturating_add(1);
            if is_shadow_pass {
                self.frame.frame_stats.shadow_passes =
                    self.frame.frame_stats.shadow_passes.saturating_add(1);
            }
            let frame_debug_active = self.frame.frame_debug_active;
            let frame_debug_limit = if frame_debug_active {
                crate::frame_debugger::effective_step_limit_for_frame(
                    self.frame.frame_is_scene_view,
                )
            } else {
                0
            };
            let current_debug_pass_idx = if frame_debug_active {
                let idx = self.frame.frame_debug_passes.len() as u32;
                let label = if is_shadow_pass {
                    format!(
                        "Shadows.RenderShadowMap ({}x{})",
                        pass.target.width, pass.target.height
                    )
                } else if pass.target.screen_like {
                    if self.frame.frame_is_scene_view {
                        format!(
                            "Scene Camera ({}x{})",
                            pass.target.width, pass.target.height
                        )
                    } else {
                        format!("Game Camera ({}x{})", pass.target.width, pass.target.height)
                    }
                } else {
                    format!(
                        "RenderTarget Pass ({}x{})",
                        pass.target.width, pass.target.height
                    )
                };
                self.frame
                    .frame_debug_passes
                    .push(crate::frame_debugger::FrameDebugPassInfo {
                        pass_index: idx,
                        label,
                        is_shadow_pass,
                        is_scene_view: self.frame.frame_is_scene_view,
                        width: pass.target.width,
                        height: pass.target.height,
                        samples: pass.target.samples,
                        color_format: pass
                            .target
                            .format
                            .map(|f| format!("{f:?}"))
                            .unwrap_or_else(|| "None".to_string()),
                        depth_format: pass
                            .target
                            .depth_format
                            .map(|f| format!("{f:?}"))
                            .unwrap_or_else(|| "None".to_string()),
                        first_event: self.frame.frame_debug_draw_cursor + 1,
                        draw_count: 0,
                    });
                Some(idx)
            } else {
                None
            };
            let mut rp = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("unbound pass"),
                color_attachments: colors,
                depth_stencil_attachment: pass.target.depth.as_ref().map(|depth| {
                    wgpu::RenderPassDepthStencilAttachment {
                        view: depth,
                        depth_ops: Some(wgpu::Operations {
                            load: match pass.depth_clear {
                                Some((d, _)) => wgpu::LoadOp::Clear(d),
                                None => wgpu::LoadOp::Load,
                            },
                            store: wgpu::StoreOp::Store,
                        }),
                        // A buffer without stencil (16 bits) has no stencil to load or clear.
                        stencil_ops: pass
                            .target
                            .depth_format
                            .is_some_and(|f| f.has_stencil_aspect())
                            .then_some(wgpu::Operations {
                                load: match pass.depth_clear {
                                    Some((_, s)) => wgpu::LoadOp::Clear(s),
                                    None => wgpu::LoadOp::Load,
                                },
                                store: wgpu::StoreOp::Store,
                            }),
                    }
                }),
                timestamp_writes: self
                    .gpu
                    .vulkan_timing
                    .as_mut()
                    .and_then(|t| t.render_pass_timestamp_writes()),
                occlusion_query_set: None,
                multiview_mask: None,
            });
            let mut current_viewport = None;
            let mut current_srp_bundle: Option<*const SrpBindBundle> = None;
            let mut current_pipeline: Option<&wgpu::RenderPipeline> = None;
            let mut current_group1: Option<&wgpu::BindGroup> = None;
            let mut current_group2: Option<&wgpu::BindGroup> = None;
            let mut current_group3: Option<&wgpu::BindGroup> = None;
            let mut current_vb: [Option<(&wgpu::Buffer, u64)>; 5] = [None; 5];
            let mut current_ib: Option<(&wgpu::Buffer, wgpu::IndexFormat)> = None;
            let mut current_stencil: Option<u32> = None;
            let mut current_scissor: Option<[u32; 4]> = None;
            // Viewports and scissors are bottom-up (Unity's); a target stored top-down counts its
            // rows from the top.
            let target_height = pass.target.height;
            let top_down = self.gpu.conventions.top_down(pass.target.screen_like);
            let stored = |[x, y, w, h]: [f32; 4]| {
                [
                    x,
                    if top_down {
                        target_height as f32 - y - h
                    } else {
                        y
                    },
                    w,
                    h,
                ]
            };
            let stored_rect = |[x, y, w, h]: [u32; 4]| {
                [
                    x,
                    if top_down {
                        target_height.saturating_sub(y + h)
                    } else {
                        y
                    },
                    w,
                    h,
                ]
            };
            for item in &pass.items {
                let viewport = match item {
                    PassItem::Clear(_, _, v) => {
                        clamp_viewport(*v, pass.target.width, pass.target.height)
                    }
                    PassItem::Draw(d) => d.viewport,
                };
                if viewport[2] <= 0.0 || viewport[3] <= 0.0 {
                    continue;
                }
                if current_viewport != Some(viewport) {
                    let [x, y, w, h] = stored(viewport);
                    rp.set_viewport(x, y, w, h, 0.0, 1.0);
                    current_viewport = Some(viewport);
                }
                match item {
                    PassItem::Clear(pipeline, offset, _) => {
                        let s = stored_rect(clamp_rect(
                            viewport,
                            pass.target.width,
                            pass.target.height,
                        ));
                        if current_pipeline != Some(pipeline) {
                            rp.set_pipeline(pipeline);
                            current_pipeline = Some(pipeline);
                        }
                        rp.set_bind_group(0, draw_bg.as_ref().unwrap(), &[*offset]);
                        current_srp_bundle = None;
                        current_group1 = None;
                        current_group2 = None;
                        current_group3 = None;
                        if current_stencil != Some(0) {
                            rp.set_stencil_reference(0);
                            current_stencil = Some(0);
                        }
                        if current_scissor != Some(s) {
                            rp.set_scissor_rect(s[0], s[1], s[2], s[3]);
                            current_scissor = Some(s);
                        }
                        rp.draw(0..3, 0..1);
                    }
                    PassItem::Draw(d) => {
                        let (id, ref program_offsets) = d.program;
                        let Some(uniform_group) = self.shaders.compiled.uniform_group(id) else {
                            continue;
                        };
                        let prev_set_passes = self.frame.frame_stats.set_pass_calls;
                        let mut skip_gpu_draw = false;
                        let debug_event_index = if frame_debug_active {
                            self.frame.frame_debug_draw_cursor =
                                self.frame.frame_debug_draw_cursor.saturating_add(1);
                            let ev = self.frame.frame_debug_draw_cursor;
                            if frame_debug_limit > 0 && ev > frame_debug_limit {
                                skip_gpu_draw = true;
                            }
                            ev
                        } else {
                            0
                        };
                        let (offsets, count) = program_offsets.dynamic_offsets(d.offset);
                        if !skip_gpu_draw {
                            match &d.bindings {
                                DrawBindings::Srp(bundle)
                                    if current_srp_bundle == Some(Arc::as_ptr(bundle)) =>
                                {
                                    rp.set_bind_group(0, uniform_group, &offsets[..count]);
                                }
                                DrawBindings::Srp(bundle) => {
                                    if current_pipeline != Some(&bundle.pipeline) {
                                        rp.set_pipeline(&bundle.pipeline);
                                        current_pipeline = Some(&bundle.pipeline);
                                        self.frame.frame_stats.set_pass_calls =
                                            self.frame.frame_stats.set_pass_calls.saturating_add(1);
                                    }
                                    rp.set_bind_group(0, uniform_group, &offsets[..count]);
                                    if current_group1 != Some(&bundle.material) {
                                        rp.set_bind_group(1, &bundle.material, &[]);
                                        current_group1 = Some(&bundle.material);
                                    }
                                    if let Some(texture) = &bundle.texture
                                        && current_group2 != Some(texture)
                                    {
                                        rp.set_bind_group(2, texture, &[]);
                                        current_group2 = Some(texture);
                                    }
                                    if let Some(buffers) = &bundle.buffers
                                        && current_group3 != Some(buffers)
                                    {
                                        rp.set_bind_group(3, buffers, &[]);
                                        current_group3 = Some(buffers);
                                    }
                                    current_srp_bundle = Some(Arc::as_ptr(bundle));
                                }
                                DrawBindings::Owned {
                                    pipeline,
                                    material,
                                    texture,
                                    buffers,
                                } => {
                                    current_srp_bundle = None;
                                    if current_pipeline != Some(pipeline) {
                                        rp.set_pipeline(pipeline);
                                        current_pipeline = Some(pipeline);
                                        self.frame.frame_stats.set_pass_calls =
                                            self.frame.frame_stats.set_pass_calls.saturating_add(1);
                                    }
                                    rp.set_bind_group(0, uniform_group, &offsets[..count]);
                                    if current_group1 != Some(material) {
                                        rp.set_bind_group(1, material, &[]);
                                        current_group1 = Some(material);
                                    }
                                    if let Some(texture) = texture
                                        && current_group2 != Some(texture)
                                    {
                                        rp.set_bind_group(2, texture, &[]);
                                        current_group2 = Some(texture);
                                    }
                                    if let Some(buffers) = buffers
                                        && current_group3 != Some(buffers)
                                    {
                                        rp.set_bind_group(3, buffers, &[]);
                                        current_group3 = Some(buffers);
                                    }
                                }
                            }
                            let mask = d.vertex_stream_mask;
                            if mask != 0 {
                                let first = u64::from(d.first_bound_vertex);
                                if mask & resources::VERTEX_STREAM_POS != 0 {
                                    let off = first * size_of::<resources::PositionVertex>() as u64;
                                    if current_vb[0] != Some((&d.vertex, off)) {
                                        rp.set_vertex_buffer(0, d.vertex.slice(off..));
                                        current_vb[0] = Some((&d.vertex, off));
                                    }
                                }
                                if mask & resources::VERTEX_STREAM_UV0 != 0 {
                                    let off = d.vertex_sections.uv0_offset
                                        + first * size_of::<resources::Uv0Vertex>() as u64;
                                    if current_vb[1] != Some((&d.vertex, off)) {
                                        rp.set_vertex_buffer(1, d.vertex.slice(off..));
                                        current_vb[1] = Some((&d.vertex, off));
                                    }
                                }
                                if mask & resources::VERTEX_STREAM_NT != 0 {
                                    let off = d.vertex_sections.nt_offset
                                        + first
                                            * size_of::<resources::NormalTangentVertex>() as u64;
                                    if current_vb[2] != Some((&d.vertex, off)) {
                                        rp.set_vertex_buffer(2, d.vertex.slice(off..));
                                        current_vb[2] = Some((&d.vertex, off));
                                    }
                                }
                                if mask & resources::VERTEX_STREAM_CUV != 0 {
                                    let off = d.vertex_sections.cuv_offset
                                        + first * size_of::<resources::ColorUv123Vertex>() as u64;
                                    if current_vb[3] != Some((&d.vertex, off)) {
                                        rp.set_vertex_buffer(3, d.vertex.slice(off..));
                                        current_vb[3] = Some((&d.vertex, off));
                                    }
                                }
                                if mask & resources::VERTEX_STREAM_EXTRA != 0
                                    && let Some(extra) = &d.extra
                                {
                                    let off = first * size_of::<resources::ExtraVertex>() as u64;
                                    if current_vb[4] != Some((extra, off)) {
                                        rp.set_vertex_buffer(4, extra.slice(off..));
                                        current_vb[4] = Some((extra, off));
                                    }
                                }
                            }
                            if current_ib != Some((&d.index, d.index_format)) {
                                rp.set_index_buffer(d.index.slice(..), d.index_format);
                                current_ib = Some((&d.index, d.index_format));
                            }
                            if current_stencil != Some(d.stencil_ref) {
                                rp.set_stencil_reference(d.stencil_ref);
                                current_stencil = Some(d.stencil_ref);
                            }
                            let s = stored_rect(d.scissor);
                            if current_scissor != Some(s) {
                                rp.set_scissor_rect(s[0], s[1], s[2], s[3]);
                                current_scissor = Some(s);
                            }
                            match &d.indirect {
                                Some((args, offset, true)) => {
                                    rp.draw_indexed_indirect(args, *offset)
                                }
                                Some((args, offset, false)) => rp.draw_indirect(args, *offset),
                                None => rp.draw_indexed(
                                    d.range.clone(),
                                    d.base_vertex,
                                    d.first_instance..d.first_instance.saturating_add(d.instances),
                                ),
                            }
                        }
                        let instances = u64::from(d.instances.max(1));
                        let idx_count = d.range.len() as u64;
                        let tri_count = (idx_count / 3).saturating_mul(instances);
                        let vtx_count = if d.vertex_sections.vertices > 0 {
                            u64::from(d.vertex_sections.vertices)
                        } else {
                            idx_count
                        };
                        if !skip_gpu_draw {
                            self.frame.frame_stats.draw_calls =
                                self.frame.frame_stats.draw_calls.saturating_add(1);
                            self.frame.frame_stats.batches =
                                self.frame.frame_stats.batches.saturating_add(1);
                            self.frame.frame_stats.triangles =
                                self.frame.frame_stats.triangles.saturating_add(tri_count);
                            self.frame.frame_stats.vertices = self
                                .frame
                                .frame_stats
                                .vertices
                                .saturating_add(vtx_count.saturating_mul(instances));
                            if is_shadow_pass {
                                self.frame.frame_stats.shadow_caster_draws =
                                    self.frame.frame_stats.shadow_caster_draws.saturating_add(1);
                            }
                            if frame_debug_active {
                                self.frame.frame_debug_executed_draws =
                                    self.frame.frame_debug_executed_draws.saturating_add(1);
                            }
                        }
                        if frame_debug_active && let Some(pidx) = current_debug_pass_idx {
                            if let Some(pinfo) =
                                self.frame.frame_debug_passes.get_mut(pidx as usize)
                            {
                                pinfo.draw_count = pinfo.draw_count.saturating_add(1);
                            }
                            let set_pass_changed =
                                self.frame.frame_stats.set_pass_calls != prev_set_passes;
                            let (
                                shader_name,
                                pass_name,
                                light_mode,
                                mesh_handle,
                                material_handle,
                                submesh,
                                topology,
                                cull,
                                zwrite,
                                ztest,
                                blend,
                                blend_op,
                                color_mask,
                                stencil_enabled,
                                stencil_ref,
                                wireframe,
                            ) = if let Some(meta) = d.debug_meta.as_deref() {
                                (
                                    meta.shader_name.clone(),
                                    meta.pass_name.clone(),
                                    meta.light_mode.clone(),
                                    meta.mesh_handle,
                                    meta.material_handle,
                                    meta.submesh,
                                    meta.topology,
                                    meta.cull,
                                    meta.zwrite,
                                    meta.ztest,
                                    meta.blend,
                                    meta.blend_op,
                                    meta.color_mask,
                                    meta.stencil_enabled,
                                    meta.stencil_ref,
                                    meta.wireframe,
                                )
                            } else {
                                (
                                    "Unknown Shader".to_string(),
                                    "Pass 0".to_string(),
                                    String::new(),
                                    0,
                                    0,
                                    0,
                                    0,
                                    2,
                                    true,
                                    4,
                                    None,
                                    [0, 0],
                                    15,
                                    false,
                                    d.stencil_ref,
                                    false,
                                )
                            };
                            self.frame.frame_debug_events.push(
                                crate::frame_debugger::FrameDebugDrawEvent {
                                    event_index: debug_event_index,
                                    pass_index: pidx,
                                    shader_name,
                                    pass_name,
                                    light_mode,
                                    mesh_handle,
                                    material_handle,
                                    submesh,
                                    vertex_count: vtx_count.min(u64::from(u32::MAX)) as u32,
                                    index_count: idx_count.min(u64::from(u32::MAX)) as u32,
                                    triangle_count: tri_count,
                                    instances: d.instances.max(1),
                                    viewport: d.viewport,
                                    topology,
                                    cull,
                                    zwrite,
                                    ztest,
                                    blend,
                                    blend_op,
                                    color_mask,
                                    stencil_enabled,
                                    stencil_ref,
                                    wireframe,
                                    set_pass_changed,
                                    is_shadow_pass,
                                },
                            );
                        }
                    }
                }
            }
            drop(rp);
            #[cfg(target_os = "linux")]
            if let Some(native) = pass.native_depth.as_ref().and_then(|d| d.native.as_ref()) {
                native.encode(&mut encoder);
            }
            if pass.target.auto_mips {
                if let (Some((texture, layer, _)), Some(format)) =
                    (&pass.target.texture, pass.target.format)
                {
                    self.shaders.mipmaps.prepare(
                        &device,
                        texture,
                        format,
                        pass.target.native_packed,
                    );
                    self.shaders.mipmaps.encode(
                        &mut encoder,
                        texture,
                        format,
                        pass.target.native_packed,
                        *layer,
                        1,
                    );
                }
            }
            for extra in &pass.target.extra {
                if extra.auto_mips {
                    if let Some((texture, layer, _)) = &extra.texture {
                        self.shaders.mipmaps.prepare(
                            &device,
                            texture,
                            extra.format,
                            extra.native_packed,
                        );
                        self.shaders.mipmaps.encode(
                            &mut encoder,
                            texture,
                            extra.format,
                            extra.native_packed,
                            *layer,
                            1,
                        );
                    }
                }
            }
        }
        let closed_vulkan_frame =
            if closing_frame && let Some(timing) = self.gpu.vulkan_timing.as_mut() {
                timing.finish_encoder(&mut encoder);
                true
            } else {
                false
            };
        let submission_index = self.submit_timed([encoder.finish()]);
        if closed_vulkan_frame && let Some(timing) = self.gpu.vulkan_timing.as_mut() {
            timing.arm_submitted();
        }
        if let Some(chunk) = ring_chunk.take() {
            self.batch.staging_ring.recycle(chunk);
        }
        for dc in direct_pre_chunks.drain(..) {
            self.batch.staging_ring.recycle(dc.chunk);
        }
        if let Some(mut upload) = compiled_upload.take() {
            for c in upload.chunks.drain(..) {
                self.batch
                    .staging_ring
                    .recycle(staging::AcquiredChunk::from_parts(
                        c.buffer,
                        c.size,
                        c.last_used_frame,
                    ));
            }
        }
        if !submitted_readbacks.is_empty() {
            self.resources
                .readback_hub
                .arm_submitted(submitted_readbacks, &submission_index);
        }
        // The next submission's argument copies run after this one's draws.
        self.batch.indirect_args.reset();
        for op in passes.drain(..) {
            if let Op::Pass(mut pass) = op
                && pass.items.capacity() > 0
                && self.batch.pass_item_pool.len() < MAX_POOLED_PASS_ITEMS
            {
                pass.items.clear();
                if pass.items.capacity() > MAX_POOLED_PASS_ITEM_CAP {
                    pass.items.shrink_to(MAX_POOLED_PASS_ITEM_CAP);
                }
                self.batch.pass_item_pool.push_back(pass.items);
            }
        }
        self.recycle_passes_scratch(passes);
        if let Some(t0) = perf_t0 {
            self.frame.perf.encode_us += t0.elapsed().as_micros() as u64;
        }
        closed_vulkan_frame
    }

    pub(crate) fn readback_hub(&self) -> Arc<readback::AsyncReadbackHub> {
        Arc::clone(&self.resources.readback_hub)
    }

    pub(crate) fn vulkan_timing_ring(&self) -> Option<Arc<vulkan_timing::VulkanGpuTimingRing>> {
        self.gpu.vulkan_timing.as_ref().map(|t| t.ring())
    }

    #[cfg(target_os = "macos")]
    pub(crate) fn metal_timing_ring(&self) -> Option<Arc<metal_timing::MetalGpuTimingRing>> {
        self.gpu.metal_timing.as_ref().map(|t| t.ring())
    }

    pub(crate) fn graphics_fence_completed_atomic(&self) -> Arc<std::sync::atomic::AtomicU64> {
        Arc::clone(&self.gpu.fence_completed)
    }

    /// Signals a GPU graphics fence sequence after all prior submitted queue work (including
    /// pending `wgpu` staging buffer/texture writes) completes.
    /// On macOS Metal, commits a marker command buffer on the same `MTLCommandQueue` whose
    /// completion handler advances `fence_completed` atomically on Metal's completion thread.
    /// On OpenGL Core and Vulkan, registers a `wgpu::Queue::on_submitted_work_done` callback
    /// polled on `EndFrame` and explicit fence polls.
    pub(super) fn signal_graphics_fence(&mut self, sequence: u64, flush_queue_writes: bool) {
        use std::sync::atomic::Ordering;
        self.gpu.fence_issued = self.gpu.fence_issued.max(sequence);
        if flush_queue_writes {
            // Commit any staged wgpu queue writes (write_buffer / write_texture) to the GPU queue
            // strictly ahead of the fence marker on all backends including Metal.
            self.gpu.queue.submit([]);
        }
        #[cfg(target_os = "macos")]
        if let Some(signaler) = self.gpu.metal_fence_queue.as_ref()
            && signaler.signal(sequence, &self.gpu.fence_completed)
        {
            return;
        }
        let completed = Arc::clone(&self.gpu.fence_completed);
        self.gpu.queue.on_submitted_work_done(move || {
            completed.fetch_max(sequence, Ordering::Release);
        });
    }

    #[cfg(test)]
    pub(crate) fn submit_count(&self) -> u64 {
        self.gpu.submit_count
    }

    /// Submits GPU work to `self.gpu.queue`, bracketing it with hardware Metal GPU timing markers on
    /// macOS when `metal_timing` is active.
    pub(super) fn submit_timed<I>(&mut self, commands: I) -> wgpu::SubmissionIndex
    where
        I: IntoIterator<Item = wgpu::CommandBuffer>,
    {
        self.gpu.submit_count += 1;
        let perf_t0 = if crate::stage_profile::is_enabled() {
            self.frame.perf.flushes += 1;
            Some(Instant::now())
        } else {
            None
        };
        #[cfg(target_os = "macos")]
        if let Some(timing) = self.gpu.metal_timing.as_mut() {
            let idx = timing.submit_timed(&self.gpu.queue, commands);
            if let Some(t0) = perf_t0 {
                self.frame.perf.submit_us += t0.elapsed().as_micros() as u64;
            }
            return idx;
        }
        let idx = self.gpu.queue.submit(commands);
        if let Some(t0) = perf_t0 {
            self.frame.perf.submit_us += t0.elapsed().as_micros() as u64;
        }
        idx
    }

    /// The pixels of a rectangle of a texture (0: this frame's screen) after everything queued:
    /// RGBA rows bottom first, 4 bytes per pixel, or 4 `f32`s when `float`.
    pub fn read_pixels(&mut self, texture: u64, rect: [i32; 4], float: bool) -> Option<Vec<u8>> {
        let options = TextureReadOptions {
            float,
            current_attachment: true,
            ..Default::default()
        };
        self.read_texture(texture, 0, 0, rect, options)
    }

    /// A read of the part of `rect` inside a screen of `size` that no pass has started:
    /// transparent black, four bytes or floats per pixel.
    pub(super) fn unstarted_screen(size: (u32, u32), rect: [i32; 4], float: bool) -> Vec<u8> {
        let (tw, th) = (size.0 as i32, size.1 as i32);
        let w = ((rect[0] + rect[2]).clamp(0, tw) - rect[0].clamp(0, tw)) as usize;
        let h = ((rect[1] + rect[3]).clamp(0, th) - rect[1].clamp(0, th)) as usize;
        vec![0; w * h * if float { 16 } else { 4 }]
    }

    /// Resolves texture readback parameters shared between synchronous and asynchronous reads.
    pub(super) fn resolve_texture_read_plan(
        &mut self,
        texture: u64,
        mip: u32,
        layer: u32,
        rect: [i32; 4],
        options: TextureReadOptions,
    ) -> TextureReadPlan {
        let TextureReadOptions {
            float,
            current_attachment,
            unorm16_reciprocal,
        } = options;
        let (native_packed, alpha_only) = if texture == 0 {
            (wgpu::MetalPackedFormat::None, false)
        } else {
            self.resources
                .textures
                .get(&texture)
                .map_or((wgpu::MetalPackedFormat::None, false), |g| {
                    (g.native_packed, g.alpha_only)
                })
        };
        let source = if texture == 0 {
            if self.targets.screen_touched {
                let Some(screen) = self.targets.screens[self.targets.screen_slot].as_ref() else {
                    return TextureReadPlan::Immediate(None);
                };
                screen.texture.clone()
            } else {
                // Before this frame's first screen pass the screen still shows the last frame:
                // its own slot holds an older one until that pass carries the screen forward. On
                // the first frame and after a resize it is transparent black, as that pass
                // starts it (tests/projects/screenread).
                match self.previous_screen() {
                    Some(previous) => previous,
                    // Before any frame has begun there is no screen to read.
                    None if self.frame.frame_number == 0 => {
                        return TextureReadPlan::Immediate(None);
                    }
                    None if mip != 0 || layer != 0 => return TextureReadPlan::Immediate(None),
                    None => {
                        return TextureReadPlan::Immediate(Some(Self::unstarted_screen(
                            self.targets.screen_size,
                            rect,
                            float,
                        )));
                    }
                }
            }
        } else {
            let Some(gpu) = self.resources.textures.get(&texture) else {
                return TextureReadPlan::Immediate(None);
            };
            if gpu.depth_only {
                self.warn_once(WarnKey::One(WarnKind::ReadDepthOnly, texture), || {
                    format!("reading the pixels of depth-only render texture {texture}, which has no color image (unmeasured): nothing read")
                });
                return TextureReadPlan::Immediate(None);
            }
            let current = &self.resources.textures.get(&texture).unwrap().texture;
            if !current_attachment {
                self.targets
                    .resolve_history
                    .get(current)
                    .map_or(current, |history| &history.texture)
                    .clone()
            } else {
                current.clone()
            }
        };
        if mip >= source.mip_level_count() {
            return TextureReadPlan::Immediate(None);
        }
        let level = source.size().mip_level_size(mip, source.dimension());
        if layer >= level.depth_or_array_layers {
            return TextureReadPlan::Immediate(None);
        }
        let format = source.format();
        // Integer texels have no colors to read (ReadPixels refuses those targets); blocks are
        // no texels.
        if resources::is_integer(format) || format.is_compressed() {
            return TextureReadPlan::Immediate(None);
        }
        let (tw, th) = (level.width as i32, level.height as i32);
        let x0 = rect[0].clamp(0, tw);
        let y0 = rect[1].clamp(0, th);
        let x1 = (rect[0] + rect[2]).clamp(0, tw);
        let y1 = (rect[1] + rect[3]).clamp(0, th);
        let (w, h) = ((x1 - x0) as u32, (y1 - y0) as u32);
        if w == 0 || h == 0 {
            return TextureReadPlan::Immediate(Some(Vec::new()));
        }
        // A screen stored top-down (or its stand-in) is read from its last rows up, so rows
        // still come bottom first.
        let top_down = self.stored_as_screen(texture) && self.gpu.conventions.top_down(true);
        let y0 = if top_down { th - y1 } else { y0 };
        let Some(texel) = format.block_copy_size(None) else {
            return TextureReadPlan::Immediate(None);
        };
        let row = (w * texel).next_multiple_of(wgpu::COPY_BYTES_PER_ROW_ALIGNMENT);
        TextureReadPlan::Copy {
            source,
            mip,
            layer,
            x0: x0 as u32,
            y0: y0 as u32,
            w,
            h,
            row,
            copy_len: row as u64 * h as u64,
            decode: readback::TextureDecodeParams {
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
            },
        }
    }

    /// As [`Self::read_pixels`], from a mip level of a layer (an array slice, a cube face or a
    /// volume's depth slice at that level); `None` when the texture has no such level or layer.
    pub fn read_texture(
        &mut self,
        texture: u64,
        mip: u32,
        layer: u32,
        rect: [i32; 4],
        options: TextureReadOptions,
    ) -> Option<Vec<u8>> {
        self.flush_deferred();
        match self.resolve_texture_read_plan(texture, mip, layer, rect, options) {
            TextureReadPlan::Immediate(result) => result,
            TextureReadPlan::Copy {
                source,
                mip,
                layer,
                x0,
                y0,
                w,
                h,
                row,
                copy_len,
                decode,
            } => self.read_gpu_data(
                copy_len,
                "unbound read pixels",
                |encoder, staging| {
                    encoder.copy_texture_to_buffer(
                        wgpu::TexelCopyTextureInfo {
                            texture: &source,
                            mip_level: mip,
                            origin: wgpu::Origin3d {
                                x: x0,
                                y: y0,
                                z: layer,
                            },
                            aspect: wgpu::TextureAspect::All,
                        },
                        wgpu::TexelCopyBufferInfo {
                            buffer: staging,
                            layout: wgpu::TexelCopyBufferLayout {
                                offset: 0,
                                bytes_per_row: Some(row),
                                rows_per_image: Some(h),
                            },
                        },
                        wgpu::Extent3d {
                            width: w,
                            height: h,
                            depth_or_array_layers: 1,
                        },
                    );
                },
                |data| readback::decode_texture_readback(data, &decode),
            ),
        }
    }

    /// Enqueues an asynchronous GPU texture copy in strict command-stream order without blocking.
    pub(super) fn enqueue_texture_readback(
        &mut self,
        id: u64,
        texture: u64,
        mip: u32,
        layer: u32,
        rect: [i32; 4],
        options: TextureReadOptions,
    ) {
        if !self.batch.deferred_passes.is_empty() {
            let mut passes = std::mem::take(&mut self.batch.deferred_passes);
            self.batch.deferred_open = false;
            self.process_packed(&mut passes);
            self.batch.deferred_passes = passes;
        }
        match self.resolve_texture_read_plan(texture, mip, layer, rect, options) {
            TextureReadPlan::Immediate(result) => {
                self.resources.readback_hub.finish_immediate(id, result);
            }
            TextureReadPlan::Copy {
                source,
                mip,
                layer,
                x0,
                y0,
                w,
                h,
                row,
                copy_len,
                decode,
            } => {
                let Some(staging) = self
                    .resources
                    .readback_hub
                    .acquire_staging(copy_len, self.frame.frame_number)
                else {
                    self.resources.readback_hub.finish_immediate(id, None);
                    return;
                };
                if texture != 0 {
                    self.batch.pending_texture_handles.insert(texture);
                }
                self.batch.pending_texture_storage.insert(source.clone());
                self.batch.deferred_open = false;
                self.batch.deferred_passes.push(Op::AsyncReadback(Some(
                    readback::PendingReadback {
                        id,
                        copy: readback::PendingCopy::Texture {
                            source,
                            mip,
                            layer,
                            x0,
                            y0,
                            w,
                            h,
                            row,
                        },
                        staging,
                        copy_len,
                        decode: readback::ReadbackDecode::Texture(decode),
                    },
                )));
                if self.exceeds_pending_budget(&self.batch.deferred_passes) {
                    self.flush_deferred();
                }
            }
        }
    }
}
