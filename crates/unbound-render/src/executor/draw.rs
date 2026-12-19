//! Draw planning, SRP fast paths, async shader fallback, and instancing/index validation.

use super::*;

/// A `RenderStateBlock`'s overrides over a pass's render state; the stencil reference drawn with.
pub(super) fn apply_override(
    state: &mut crate::materials::RenderState,
    stencil_ref: u32,
    o: &commands::StateOverride,
) -> u32 {
    use commands::state_mask;
    if o.mask & state_mask::BLEND != 0 {
        let [write_mask, src, dst, src_alpha, dst_alpha, op, op_alpha] = o.blend;
        // One Zero for color and alpha is Blend Off.
        state.blend = if [src, dst, src_alpha, dst_alpha] == [1, 0, 1, 0] {
            None
        } else {
            Some([src, dst, src_alpha, dst_alpha])
        };
        state.blend_op = [op, op_alpha];
        state.color_mask = write_mask;
        // A render state block's blend state is every target's.
        state.targets = None;
    }
    if o.mask & state_mask::RASTER != 0 {
        state.cull = o.cull;
        state.offset = [o.offset_factor.round() as i32, o.offset_units];
        state.conservative = o.conservative;
    }
    if o.mask & state_mask::CULL != 0 {
        state.cull = o.cull;
    }
    if o.mask & state_mask::DEPTH != 0 {
        state.zwrite = o.zwrite;
        state.ztest = o.ztest;
        state.gui_ztest = false;
    }
    if o.mask & state_mask::ENGINE_STENCIL != 0 {
        // Compare Always (8), pass Replace (2), keep (0) on failures, every bit written: the
        // engine's bits with the kept bits of the pass's own reference, whatever its test,
        // operation and write mask (tests/projects/builtinfx `deferredStencil.*`).
        let bits = o.stencil_ref as u32;
        let kept = o.stencil_read_mask as u32;
        state.stencil = Some(crate::materials::StencilState {
            comp: 8,
            pass: 2,
            fail: 0,
            zfail: 0,
            read_mask: 0xff,
            write_mask: 0xff,
            back: [8, 2, 0, 0],
        });
        return (stencil_ref & kept) | bits;
    }
    if o.mask & state_mask::STENCIL == 0 {
        return stencil_ref;
    }
    // Front faces, then back faces (the block's own).
    state.stencil = o.stencil_enabled.then(|| crate::materials::StencilState {
        comp: o.stencil[0],
        pass: o.stencil[1],
        fail: o.stencil[2],
        zfail: o.stencil[3],
        read_mask: o.stencil_read_mask,
        write_mask: o.stencil_write_mask,
        back: [o.stencil[4], o.stencil[5], o.stencil[6], o.stencil[7]],
    });
    o.stencil_ref as u32
}

/// The determinant of a column-major 4x4 matrix's upper 3x3 (the sign of its handedness).
pub(super) fn determinant3(m: &[f32; 16]) -> f32 {
    m[0] * (m[5] * m[10] - m[9] * m[6]) - m[4] * (m[1] * m[10] - m[9] * m[2])
        + m[8] * (m[1] * m[6] - m[5] * m[2])
}

/// What a planned draw binds, for [`external_index_refusal`]: whether its program reads vertex
/// inputs, whether its counts are read on the GPU, and the sizes of its vertex buffers (channels
/// 0..3, and 4..7 when bound).
pub(super) struct DrawInputs {
    pub(super) vertex_inputs: bool,
    pub(super) indirect: bool,
    pub(super) vertex_bytes: u64,
    pub(super) extra_bytes: Option<u64>,
}

/// How a draw reads its indices (`DrawShape`; the default: as its submesh says).
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub(super) struct DrawShape {
    /// The topology they are read as (none: the submesh's).
    pub(super) topology: Option<resources::Topology>,
    /// Added to external indices (`DrawIndices`).
    pub(super) base_vertex: i32,
    /// At most this many of the submesh's indices (0: all).
    pub(super) count: u32,
    /// The indices are a buffer's 16-bit ones (`DrawIndices`), not the mesh's 32-bit ones.
    pub(super) index16: bool,
}

/// The index format a draw of `topology` names in its pipeline: a strip's (16-bit for a buffer's
/// 16-bit indices, else 32-bit, as a mesh's are), none for a list.
pub(crate) fn strip_index(
    topology: resources::Topology,
    index16: bool,
) -> Option<wgpu::IndexFormat> {
    (topology == resources::Topology::LineStrip).then_some(if index16 {
        wgpu::IndexFormat::Uint16
    } else {
        wgpu::IndexFormat::Uint32
    })
}

/// The topology a `DrawShape` reads a draw's indices as (none: its submesh's own; the decoder
/// admits only these and that).
pub(super) fn shape_topology(topology: u8) -> Option<resources::Topology> {
    match topology {
        commands::DRAW_SHAPE_TRIANGLES => Some(resources::Topology::Triangles),
        commands::DRAW_SHAPE_LINES => Some(resources::Topology::Lines),
        commands::DRAW_SHAPE_LINE_STRIP => Some(resources::Topology::LineStrip),
        commands::DRAW_SHAPE_POINTS => Some(resources::Topology::Points),
        _ => None,
    }
}

/// The vertices a draw of 16-bit indices with base vertex 0 can fetch: one per index value,
/// 0..=0xFFFF.
pub(super) const INDEXED_VERTICES: u64 = 1 << 16;

/// Why draws cannot read `count` indices of `size` bytes from index `first` of a buffer (its size
/// in bytes and whether it can be read as indices; none: it does not exist), if they cannot. They
/// can when the buffer holds the range (a strip's pipeline names its index format, so any
/// topology a draw reads indices as is drawn), and each draw either reads no vertex inputs
/// (its pipeline binds no vertex buffer: "a draw call on the GPU, without a vertex buffer", the
/// indexed DrawProcedural 6000.0, so any index, base vertex or indirect count is safe) or is a
/// direct draw of 16-bit indices whose every vertex buffer holds a vertex for each of the 2^16
/// index values (the procedural stand-in's 65536): with base vertex 0, no index fetches past
/// vertex 0xFFFF (another base vertex could, so such a draw is refused).
pub(super) fn external_index_refusal(
    buffer: Option<(u64, bool)>,
    (size, first, count): (u8, u32, u32),
    base_vertex: i32,
    draws: &[DrawInputs],
) -> Option<&'static str> {
    let Some((bytes, index_usage)) = buffer else {
        return Some("the buffer does not exist");
    };
    if !index_usage {
        return Some("the buffer cannot be read as indices");
    }
    if (u64::from(first) + u64::from(count)) * u64::from(size) > bytes {
        return Some("the indices pass the end of the buffer");
    }
    let vertex = size_of::<resources::Vertex>() as u64;
    let extra = size_of::<resources::ExtraVertex>() as u64;
    for d in draws.iter().filter(|d| d.vertex_inputs) {
        if size != commands::DRAW_INDEX_SIZE {
            return Some("the program reads vertex inputs, which 32-bit indices can pass");
        }
        if d.indirect {
            return Some("an indirect draw's base vertex is read on the GPU");
        }
        if base_vertex != 0 {
            return Some("the program reads vertex inputs, which a base vertex can pass");
        }
        if d.vertex_bytes / vertex < INDEXED_VERTICES
            || d.extra_bytes.is_some_and(|e| e / extra < INDEXED_VERTICES)
        {
            return Some("the draw's vertex buffers do not hold a vertex for every 16-bit index");
        }
    }
    None
}

/// Direct draw instance count after applying `CommandBuffer.SetInstanceMultiplier`.
/// `instances == 0` encodes an unmultiplied single-instance draw (OpenGL Core zero-count
/// procedural draws in Unity 6000.0, tests/projects/instancemultiplier).
pub(super) fn effective_direct_instances(instances: u32, multiplier: u32) -> u32 {
    if instances == 0 {
        1
    } else {
        instances.wrapping_mul(multiplier)
    }
}

impl UnityRenderer {
    /// A direct draw where `SV_VertexID` counts from the draw's first vertex
    /// ([`first_vertex_binding`]).
    pub(super) fn draw_from_first_vertex(&self, d: &mut PlannedDraw) {
        if d.base_vertex == 0
            || !self.gpu.conventions.vertex_id_from_draw_start
            || d.indirect.is_some()
        {
            return;
        }
        let vertices = [
            Some(u64::from(d.vertex_sections.vertices)),
            d.extra
                .as_ref()
                .map(|e| e.size() / size_of::<resources::ExtraVertex>() as u64),
        ]
        .into_iter()
        .flatten()
        .min()
        .unwrap_or(0);
        let inputs = self.shaders.compiled.program(d.program.0).vertex_inputs;
        (d.base_vertex, d.first_bound_vertex) =
            first_vertex_binding(d.base_vertex, inputs, vertices);
    }

    /// Active random-write render texture formats bound at UAV registers `0..8`.
    pub(super) fn active_uav_format_key(&self) -> [Option<wgpu::TextureFormat>; 8] {
        if self.shader_state.uav_textures == [0; 8] {
            return [None; 8];
        }
        std::array::from_fn(|r| {
            let h = self.shader_state.uav_textures[r];
            (h != 0)
                .then(|| {
                    self.resources
                        .textures
                        .get(&h)
                        .filter(|t| !t.storage_views.is_empty())
                        .map(|t| t.texture.format())
                })
                .flatten()
        })
    }

    /// Compile exactly the program a draw would use, including its existing error fallback.
    /// Whether a graphics draw is eligible for asynchronous background shader/pipeline
    /// compilation with a cyan (`#00FFFF`) placeholder while compiling.
    ///
    /// Always returns `false` (strictly synchronous) for compute shaders (handled elsewhere),
    /// explicit shader warmup, `Graphics.Blit` / `CommandBuffer.Blit`, procedural draws without
    /// vertex position streams (`DrawProcedural` / URP `Blitter`), and offscreen unit-quad blits
    /// so game logic, procedural RTs, and immediate readbacks never observe cyan placeholders.
    #[inline]
    pub(super) fn draw_allows_async_shader(
        &self,
        draw: &commands::Draw,
        target: &Target,
        vertex_sections: resources::VertexSections,
        all_positions_zero: bool,
    ) -> bool {
        if !self.shaders.compiled.async_compilation_enabled() {
            return false;
        }
        // Standalone offscreen batches outside `BeginFrame..EndFrame` (such as Editor
        // `CaptureScreenshotPng`, `Camera.Render`, `ReflectionProbe.RenderProbe`, or
        // `ScreenCapture` superSize tiles) render one-shot frames often immediately read back
        // via `ReadPixels`, with no subsequent frame to swap in background compilations.
        if !self.targets.in_screen_frame {
            return false;
        }
        if draw.pass == -4 || draw.pass == -2 {
            return false;
        }
        // Explicit-pass procedural fullscreen blits (URP Blitter DrawTriangle/DrawQuad using
        // all-zero procedural stand-in meshes, SSAO, Bloom, CopyColor, CopyDepth, UberPost,
        // FinalBlit) and offscreen unit-quad blits stay synchronous so post-processing passes
        // and offscreen RTs never disappear (a zero-position procedural triangle rasterizes
        // zero pixels under the cyan placeholder) or show cyan placeholders.
        // Instanced/indirect procedural draws (VFX Graph particles) carry `draw_setup.is_some()`
        // and remain asynchronous (skipped cleanly while compiling).
        if draw.pass >= 0
            && (vertex_sections.vertices == 0
                || (self.state.draw_setup.is_none()
                    && draw.model == IDENTITY
                    && ((all_positions_zero && vertex_sections.vertices <= 4)
                        || (!target.screen_like
                            && vertex_sections.vertices == 4
                            && self.state.view == IDENTITY))))
        {
            return false;
        }
        true
    }

    pub(super) fn cyan_placeholder_pipeline_key(
        mut key: PipelineKey,
        target: &Target,
    ) -> PipelineKey {
        key.state.blend = None;
        key.state.targets = None;
        key.state.color_mask = 15;
        key.state.stencil = None;
        key.state.alpha_to_mask = false;
        if target.any_alpha_one {
            let mut targets = [crate::materials::TargetState {
                blend: None,
                color_mask: 15,
            }; crate::shaderlab::MAX_TARGETS];
            if target.alpha_one {
                targets[0].color_mask &= !1;
            }
            for (i, e) in target.extra.iter().enumerate() {
                if e.alpha_one {
                    targets[i + 1].color_mask &= !1;
                }
            }
            key.state.targets = Some(targets);
        }
        key
    }

    pub(super) fn variant_or_error(
        &mut self,
        shader: &str,
        source: &unbound_shaders::Program,
        keywords: &[String],
        linear: bool,
        layout: &wgpu::BindGroupLayout,
        uav_key: &[Option<wgpu::TextureFormat>; 8],
    ) -> (Option<u32>, bool) {
        let device = self.gpu.device.clone();
        let uav_formats: Vec<(u32, String)> = if uav_key.iter().any(Option::is_some) {
            uav_key
                .iter()
                .enumerate()
                .filter_map(|(r, fmt)| {
                    fmt.and_then(compute::storage_format_name)
                        .map(|name| (r as u32, name.to_string()))
                })
                .collect()
        } else {
            Vec::new()
        };
        let id = self.shaders.compiled.variant_with_uav_formats(
            &device,
            shader,
            source,
            keywords,
            linear,
            layout,
            &uav_formats,
        );
        if id.is_some() {
            return (id, false);
        }
        let error = self.error_program();
        (
            self.shaders.compiled.variant(
                &device,
                crate::materials::ERROR_SHADER_NAME,
                &error,
                &[],
                linear,
                layout,
            ),
            true,
        )
    }

    /// The instances an instance multiplier adds to a mesh-instancing call of `slot.count`
    /// instances drawn one by one: IDs `count..count * multiplier` (as `SetInstanceMultiplier`
    /// multiplies a draw's instance count), drawn after its last instance as one draw of that
    /// instance's (`draw`, its matrix zeroed), whose slot this returns. They
    /// have no instance data: their matrices and instanced properties read zero, what the Unity
    /// 6000.0.71f1 Editor's added instances read where no earlier instanced draw wrote
    /// (tests/projects/cmdbuffers `device.multiplier.*`). Where earlier draws wrote more
    /// instances the Editor's read what they left (`device.multiplier.stale.*`, not reproduced:
    /// warned of). They keep the last instance's winding (Unbound's choice; the Editor draws the
    /// call as one). None past a native batch of standalone instancing (unmeasured, warned of).
    pub(super) fn multiplied_instances(
        &mut self,
        draw: &mut commands::Draw,
        slot: MeshInstanceSlot,
        past_batch: bool,
    ) -> Option<MeshInstanceSlot> {
        if past_batch {
            if !self.frame.multiplied_past_batch_warned {
                self.frame.multiplied_past_batch_warned = true;
                tracing::warn!(
                    "an instance multiplier on standalone mesh instancing past a native batch's instances is unmeasured: the instances it adds are not drawn"
                );
            }
            return None;
        }
        if !self.frame.multiplied_instances_warned {
            self.frame.multiplied_instances_warned = true;
            tracing::warn!(
                "an instance multiplier's added mesh instances read zero instance data; Unity's read what earlier instanced draws left in its instance buffer"
            );
        }
        let mirrored = determinant3(&draw.model) < 0.0;
        draw.model = [0.0; 16];
        Some(MeshInstanceSlot {
            index: slot.count,
            count: slot.count,
            added: slot
                .count
                .saturating_mul(self.state.instance_multiplier - 1),
            mirrored,
        })
    }

    #[inline]
    pub(super) fn clamped_viewport_and_scissor(
        &mut self,
        tw: u32,
        th: u32,
    ) -> ([f32; 4], [u32; 4]) {
        if let Some((cw, ch, vp, sc)) = self.state.cached_viewport
            && cw == tw
            && ch == th
        {
            return (vp, sc);
        }
        let vp = clamp_viewport(self.state.viewport, tw, th);
        let sc = clamp_rect(vp, tw, th);
        self.state.cached_viewport = Some((tw, th, vp, sc));
        (vp, sc)
    }

    #[inline]
    fn resolve_submesh(
        mesh: &resources::GpuMesh,
        submesh_index: i32,
        index_range: Option<(u32, u32, i32)>,
        shape: DrawShape,
    ) -> Option<resources::SubMesh> {
        let mut sub = if let Some((first_index, index_count, base_vertex)) = index_range {
            let max_indices = (mesh.index.size() / 4) as u32;
            let clamped_start = first_index.min(max_indices);
            let clamped_count = index_count.min(max_indices.saturating_sub(clamped_start));
            if clamped_count == 0 {
                return None;
            }
            let topology = mesh
                .submeshes
                .get(submesh_index.max(0) as usize)
                .map_or(resources::Topology::Triangles, |s| s.topology);
            resources::SubMesh {
                start: clamped_start,
                count: clamped_count,
                topology,
                base_vertex,
                quad_start: 0,
                quad_count: 0,
            }
        } else {
            let sub = *mesh.submeshes.get(submesh_index.max(0) as usize)?;
            if sub.count == 0 {
                return None;
            }
            sub
        };
        if let Some(topology) = shape.topology {
            sub.topology = topology;
        }
        if shape.count > 0 {
            sub.count = sub.count.min(shape.count);
        }
        Some(sub)
    }

    /// Shared SRP cache-hit matcher and uniform emitter used by both
    /// [`Self::try_plan_simple_srp_draw`] and [`Self::plan_draw`]. Looks up `draw.mesh` once and
    /// reuses it for both submesh resolution and buffer handles on hit.
    #[allow(clippy::too_many_arguments)]
    pub(super) fn try_plan_srp_cache_hit(
        &mut self,
        draw: &commands::Draw,
        overrides: &[(PropName, owned::PropertyValue)],
        props_range: Option<(u32, u32)>,
        target: &Target,
        time: f32,
        index_range: Option<(u32, u32, i32)>,
        viewport: [f32; 4],
        scissor: [u32; 4],
        draw_instancing_mode: InstancingMode,
        dots: Option<(&commands::DotsDraw, &[u32])>,
        instanced_batch: Option<(&commands::InstancedBatch, &[f32])>,
        dots_data_buf: u64,
        dots_ind_vis_buf: u64,
        dots_indirect: bool,
        shape: DrawShape,
        state_flags: u8,
        depth_bias_bits: [u32; 2],
        target_format_key: TargetFormatKey,
        has_texture_override: bool,
        gpu_batch_fallback: &mut bool,
    ) -> SimpleSrpResult {
        let Some(mesh) = self.resources.meshes.get(&draw.mesh) else {
            return SimpleSrpResult::Miss;
        };
        let Some(sub) = Self::resolve_submesh(mesh, draw.submesh, index_range, shape) else {
            return SimpleSrpResult::Skip;
        };
        let space = self.targets.color_space;
        let (tw, th) = (target.width, target.height);
        let top_down = self.gpu.conventions.top_down(target.screen_like);
        let dots_flip = dots.is_some_and(|(d, _)| {
            d.header[commands::DOTS_HEADER_FLAGS] & commands::DOTS_FLAG_FLIP_WINDING != 0
        });
        let mirrored = !draw.raw_winding && determinant3(&draw.model) < 0.0;
        let winding_flip = ((mirrored != draw.flip_winding) != top_down) != dots_flip;
        let tex_override_hash = if has_texture_override {
            texture_overrides_hash(overrides, true, draw.main_texture)
        } else {
            0
        };

        if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
            self.shader_state
                .globals_index
                .refresh(&self.shader_state.globals);
            self.shader_state.globals_index_revision = self.shader_state.globals_revision;
        }
        let globals = &self.shader_state.globals;
        let globals_index = &self.shader_state.globals_index;
        let global_buffers = &self.shader_state.global_buffers;
        let textures = &self.resources.textures;
        let target_handles = self.targets.target_handles;
        let global_textures_revision = self.shader_state.global_textures_revision;
        let global_buffers_revision = self.shader_state.global_buffers_revision;
        let target_generation = self.targets.target_generation;

        let Some(mat) = self.resources.materials.get_mut(&draw.material) else {
            return SimpleSrpResult::Miss;
        };
        let mut found = None;
        for (i, slot) in mat.srp_cache.iter().enumerate() {
            let Some(cached) = slot.as_deref() else {
                continue;
            };
            if !(cached.pass == draw.pass
                && (draw.pass != -3 || cached.pass_tags_id == self.shader_state.pass_tags_id)
                && cached.keyword_set == self.shader_state.keyword_set
                && cached.instancing_mode == draw_instancing_mode
                && cached.dots_data_buffer == dots_data_buf
                && cached.dots_indirect_vis_buffer == dots_ind_vis_buf
                && cached.dots_indirect == dots_indirect
                && cached.state_flags == state_flags
                && cached.depth_bias == depth_bias_bits
                && cached.state_override == self.state.state_override
                && cached.texture_group_epoch == self.shaders.texture_group_epoch
                && cached.buffer_group_epoch == self.shaders.buffer_group_epoch
                && cached.target_format_key == target_format_key
                && (cached.can_cross_batch || cached.pending_batch == self.batch.batch_id)
                && cached.color_space == space
                && cached.main_texture == draw.main_texture
                && cached.texture_override_hash == tex_override_hash
                && (!has_texture_override
                    || texture_overrides_match(overrides, true, &cached.texture_overrides))
                && (has_texture_override || cached.texture_overrides.is_empty())
                && cached.topology == sub.topology
                && cached.index16 == shape.index16
                && cached.winding_flip == winding_flip)
            {
                continue;
            }
            if cached.any_global_texture
                && cached.global_textures_revision != global_textures_revision
            {
                if !cached.has_exact_global_textures {
                    continue;
                }
                let ok = cached
                    .global_texture_bindings
                    .iter()
                    .all(|&(prop, expected)| {
                        let cur = match globals_index.find(globals, prop) {
                            Some(owned::PropertyValue::Texture { handle, .. }) => *handle,
                            _ => 0,
                        };
                        cur == expected
                    });
                if !ok {
                    continue;
                }
            }
            if cached.bindings.buffers.is_some()
                && cached.global_buffers_revision != global_buffers_revision
            {
                if !cached.has_exact_global_buffers {
                    continue;
                }
                let ok = cached
                    .global_buffer_bindings
                    .iter()
                    .all(|&(prop, expected)| {
                        global_buffers.get(&prop).copied().unwrap_or(0) == expected
                    });
                if !ok {
                    continue;
                }
            }
            if cached.any_render_target && cached.target_generation != target_generation {
                if !cached.can_cross_batch {
                    continue;
                }
                let ok = cached.bound_texture_handles.iter().all(|&h| {
                    let Some(t) = textures.get(&h) else {
                        return false;
                    };
                    if (t.depth_copy.is_some() && t.depth_copy_dirty) || t.native_depth.is_some() {
                        return false;
                    }
                    if t.depth_only && target_handles.0 == h {
                        return false;
                    }
                    if target
                        .texture
                        .as_ref()
                        .is_some_and(|(x, ..)| *x == t.texture)
                    {
                        return false;
                    }
                    !target
                        .extra
                        .iter()
                        .any(|e| e.texture.as_ref().is_some_and(|(x, ..)| *x == t.texture))
                });
                if !ok {
                    continue;
                }
            }
            found = Some(i);
            break;
        }
        let Some(idx) = found else {
            if crate::stage_profile::is_enabled() {
                self.frame.perf.srp_misses += 1;
            }
            return SimpleSrpResult::Miss;
        };
        if crate::stage_profile::is_enabled() {
            self.frame.perf.srp_hits += 1;
        }
        if idx > 0 {
            mat.srp_cache[0..=idx].rotate_right(1);
        }
        let cached = mat.srp_cache[0].as_deref_mut().expect("srp cache hit");
        cached.global_textures_revision = global_textures_revision;
        cached.global_buffers_revision = global_buffers_revision;
        cached.target_generation = target_generation;
        let id = cached.id;
        if let Some((inst, _)) = instanced_batch
            && !self
                .shaders
                .compiled
                .gpu_instanced(id, inst.flags, inst.count)
        {
            *gpu_batch_fallback = true;
            return SimpleSrpResult::Miss;
        }
        let vertex = mesh.vertex.clone();
        let vertex_sections = mesh.sections;
        let index = mesh.index.clone();
        let extra_size =
            u64::from(vertex_sections.vertices) * size_of::<resources::ExtraVertex>() as u64;
        let extra = if cached.extra_vertex_inputs {
            Some(mesh.extra.clone().unwrap_or_else(|| {
                zero_extra_parts(&self.gpu.device, &mut self.resources.zero_extra, extra_size)
            }))
        } else {
            None
        };
        cached.last_frame = self.frame.frame_number;
        if cached.pending_batch != self.batch.batch_id {
            cached.pending_batch = self.batch.batch_id;
            for &h in &cached.bound_texture_handles {
                self.batch.pending_texture_handles.insert(h);
            }
            for &h in &cached.bound_buffer_handles {
                self.batch.pending_buffer_handles.insert(h);
            }
        }
        let resolved = &*cached.resolved;
        let block = &*cached.block;
        let draw_lab = if cached.use_explicit_lab {
            &resolved.explicit_all.as_ref().expect("explicit_all").0
        } else {
            &resolved.lab
        };
        let (view, projection) = (self.state.view, self.state.projection);
        let flipped = self.gpu.conventions.flips(target.screen_like);
        let gpu_projection = match self.state.cached_gpu_projection {
            Some((cached_flipped, cached_proj)) if cached_flipped == flipped => cached_proj,
            _ => {
                let proj = self.gpu.conventions.gpu_projection(&projection, flipped);
                self.state.cached_gpu_projection = Some((flipped, proj));
                proj
            }
        };
        let offset = push_draw_color_uniform_parts(
            &mut self.batch.uniforms,
            &mut self.batch.white_draw_uniform,
            &mut self.batch.draw_color_uniforms,
            if draw.tint == commands::DrawTint::Vertices && cached.declares_sprite_color {
                [1.0; 4]
            } else {
                vertex_tint(draw.tint, draw.color)
            },
        );
        let material_props: &owned::Material = &resolved.material;
        let globals: &[(PropName, owned::PropertyValue)] = &self.shader_state.globals;
        let textures = &self.resources.textures;
        let globals_index = &self.shader_state.globals_index;
        let main_tex_prop = self.shader_state.known_props.main_tex;
        let main_handle = cached.main_handle;
        let size = |name: PropName| {
            let mut handle = if name == main_tex_prop {
                main_handle
            } else {
                layered_texture(overrides, material_props, name)
            };
            if handle == 0
                && !resolved.declares(name.as_str())
                && let Some(owned::PropertyValue::Texture { handle: h, .. }) =
                    globals_index.find(globals, name)
            {
                handle = *h;
            }
            textures
                .get(&handle::split(handle).0)
                .map(|t| t.logical.unwrap_or((t.width, t.height)))
        };
        let buffers = &self.resources.buffers;
        let global_buffers = &self.shader_state.global_buffers;
        let cbuffer_range_names = &self.shader_state.cbuffer_range_names;
        let mat_has_buffer_props = cached.mat_has_buffer_props;
        let has_any_cb = self.shader_state.shadow_buffer_count > 0
            && (mat_has_buffer_props
                || self.shader_state.has_global_shadow_buffer
                || dots_data_buf != 0
                || dots_ind_vis_buf != 0);
        let dots_data_prop = self.shader_state.known_props.dots_instance_data;
        let dots_ind_vis_prop = dots_indirect_vis_prop();
        let constant_buffer = |name: PropName| -> Option<compiled::ConstantBufferRef<'_>> {
            if !has_any_cb {
                return None;
            }
            enum Source {
                Dots,
                Material,
                Global,
            }
            let (handle, source) = if dots_data_buf != 0 && name == dots_data_prop {
                Some((dots_data_buf, Source::Dots))
            } else if dots_ind_vis_buf != 0 && name == dots_ind_vis_prop {
                Some((dots_ind_vis_buf, Source::Dots))
            } else if mat_has_buffer_props
                && let Some(owned::PropertyValue::Buffer(h)) = material_props.get_buffer_prop(name)
            {
                Some((*h, Source::Material))
            } else {
                global_buffers
                    .get(&name)
                    .copied()
                    .map(|h| (h, Source::Global))
            }?;
            let b = buffers.get(&handle)?;
            let raw = b.shadow.as_deref()?;
            let (offset_bytes, size_bytes) = match source {
                Source::Dots => (0, 0),
                Source::Material => cbuffer_range_names
                    .get(&name)
                    .map(|&(off_name, sz_name)| {
                        (
                            material_props
                                .get_prop(off_name)
                                .and_then(prop_int)
                                .unwrap_or(0),
                            material_props
                                .get_prop(sz_name)
                                .and_then(prop_int)
                                .unwrap_or(0),
                        )
                    })
                    .unwrap_or((0, 0)),
                Source::Global => cbuffer_range_names
                    .get(&name)
                    .map(|&(off_name, sz_name)| {
                        (
                            globals_index
                                .find(globals, off_name)
                                .and_then(prop_int)
                                .unwrap_or(0),
                            globals_index
                                .find(globals, sz_name)
                                .and_then(prop_int)
                                .unwrap_or(0),
                        )
                    })
                    .unwrap_or((0, 0)),
            };
            let (offset, bytes) = slice_constant_buffer(raw, offset_bytes, size_bytes);
            Some(compiled::ConstantBufferRef {
                handle,
                revision: b.revision,
                offset,
                bytes,
            })
        };
        let (camera_view, camera_proj, camera_clip_planes) =
            self.state.camera.unwrap_or((view, projection, None));
        let values = compiled::DrawValues {
            gizmo_draw: self.state.gizmo_draw,
            default_rendering_layer: self.targets.default_rendering_layer,
            color: draw.color,
            sprite_color: match draw.tint {
                commands::DrawTint::None => [1.0; 4],
                _ => draw.color,
            },
            model: draw.model,
            view,
            proj: projection,
            gpu_proj: gpu_projection,
            flipped,
            reversed_z: self.gpu.conventions.reversed_z,
            camera_view,
            camera_proj,
            camera_clip_planes,
            screen: [tw as f32, th as f32],
            time,
            linear: space == 1,
            material: material_props,
            overrides,
            hidden: (draw.tint == commands::DrawTint::Constant && cached.declares_sprite_color)
                .then_some(self.shader_state.known_props.renderer_color),
            lab: draw_lab,
            globals,
            globals_index,
            globals_revision: self.shader_state.globals_revision,
            textures_generation: self.resources.generation,
            main_texture_handle: main_handle,
            texture_size: &size,
            constant_buffer: &constant_buffer,
            instance: None,
            instance_empty: false,
            element: None,
        };
        let device = &self.gpu.device;
        let staging_ring = &mut self.batch.staging_ring;
        let frame_number = self.frame.frame_number;
        self.shaders.compiled.ensure_mapped_chunk(id, |bytes| {
            staging_ring
                .acquire(device, bytes, frame_number)
                .map(staging::AcquiredChunk::into_parts)
        });
        let allow_identity = draw_instancing_mode != InstancingMode::GpuBatch
            && draw_instancing_mode != InstancingMode::MeshReplay;
        let dots_hint = dots.map(|(d, vis)| compiled::DotsPushHint {
            vis_elements: if d.indirect != 0 { 4 } else { vis.len().max(4) },
            props_range,
        });
        let (program_offsets, metadata_prewritten) = self.shaders.compiled.push_with_hints(
            id,
            &values,
            Some(block),
            self.shader_state.camera_revision,
            has_any_cb,
            allow_identity,
            dots_hint,
            props_range,
        );
        if let Some((inst, inst_floats)) = instanced_batch {
            self.shaders.compiled.write_instanced_batch(
                id,
                &program_offsets,
                inst,
                inst_floats,
                &values,
            );
        }
        let mut window = None;
        if let Some((dots_draw, visible)) = dots {
            if dots_data_buf != 0 {
                self.batch.pending_buffer_handles.insert(dots_data_buf);
            }
            let data = (dots_data_buf != 0)
                .then(|| self.resources.buffers.get(&dots_data_buf))
                .flatten();
            let data_size = data.map_or(0, |b| b.size);
            window = self
                .shaders
                .compiled
                .write_dots(
                    id,
                    &program_offsets,
                    dots_draw,
                    visible,
                    overrides,
                    data_size,
                    metadata_prewritten,
                )
                .zip(data)
                .map(|((offset, source_offset, size), b)| WindowCopy {
                    source: b.buffer.clone(),
                    source_offset,
                    offset,
                    size,
                });
        }
        let range = if cached.patch_control_points == 4 && sub.quad_count > 0 {
            let count = if shape.count > 0 {
                sub.quad_count.min(shape.count)
            } else {
                sub.quad_count
            };
            sub.quad_start..sub.quad_start + count
        } else {
            sub.start..sub.start + sub.count
        };
        let instances = instanced_batch.map_or(1, |(inst, _)| inst.count);
        SimpleSrpResult::Hit(PlannedDraw {
            bindings: DrawBindings::Srp(Arc::clone(&cached.bindings)),
            vertex,
            vertex_sections,
            vertex_stream_mask: cached.vertex_stream_mask,
            extra,
            index,
            index_format: wgpu::IndexFormat::Uint32,
            range,
            base_vertex: sub.base_vertex,
            offset,
            stencil_ref: cached.stencil_ref,
            viewport,
            scissor,
            program: (id, program_offsets),
            instances,
            first_instance: 0,
            first_bound_vertex: 0,
            indirect: None,
            window,
            writes_buffers: false,
            debug_meta: None,
        })
    }

    /// Direct SRP cache-hit planner for simple, DOTS (including indirect GPU-culled), and
    /// GPU-instanced draws (no custom index buffer, mesh-instance replay, or UAVs). Borrows
    /// `&Target` without cloning `Arc<Target>` (on open passes) or touching `planned_scratch`.
    #[allow(clippy::too_many_arguments)]
    pub(super) fn try_plan_simple_srp_draw(
        &mut self,
        draw: &commands::Draw,
        overrides: &[(PropName, owned::PropertyValue)],
        target: &Target,
        time: f32,
        dots: Option<(&commands::DotsDraw, &[u32])>,
        instanced_batch: Option<(&commands::InstancedBatch, &[f32])>,
        index_range: Option<(u32, u32, i32)>,
        shape: DrawShape,
        is_indirect_args: bool,
    ) -> SimpleSrpResult {
        if crate::frame_debugger::is_enabled() {
            return SimpleSrpResult::Miss;
        }
        let (tw, th) = (target.width, target.height);
        let (viewport, viewport_scissor) = self.clamped_viewport_and_scissor(tw, th);
        if viewport[2] <= 0.0 || viewport[3] <= 0.0 {
            return SimpleSrpResult::Skip;
        }
        let scissor = match draw.clip {
            Some(clip) => intersect(clamp_rect(clip, tw, th), viewport_scissor),
            None => viewport_scissor,
        };
        if scissor[2] == 0 || scissor[3] == 0 {
            return SimpleSrpResult::Skip;
        }
        let prop_key = (draw.properties.start, draw.properties.len);
        let prop_summary = if let Some((k, summary)) = self.batch.last_prop_summary
            && k == prop_key
        {
            summary
        } else {
            let summary = scan_draw_properties(overrides);
            if prop_key.1 > 0 {
                self.batch.last_prop_summary = Some((prop_key, summary));
            }
            summary
        };
        let draw_instancing_mode = if dots.is_some() {
            InstancingMode::Dots
        } else if instanced_batch.is_some() {
            InstancingMode::GpuBatch
        } else {
            InstancingMode::None
        };
        let buffers_ok = if draw_instancing_mode == InstancingMode::Dots {
            !prop_summary.has_other_buffer_override
        } else {
            !prop_summary.has_buffer_override
        };
        if !buffers_ok || prop_summary.has_mesh_batch_limits {
            return SimpleSrpResult::Miss;
        }
        let dots_indirect = dots.is_some_and(|(d, _)| d.indirect != 0);
        let dots_data_buf = if draw_instancing_mode == InstancingMode::Dots {
            prop_summary.dots_data_buffer
        } else {
            0
        };
        let dots_ind_vis_buf = if dots_indirect {
            prop_summary.dots_indirect_vis_buffer
        } else {
            0
        };
        let state_flags = pack_state_flags(
            self.state.overlay,
            self.state.invert_culling,
            self.state.wireframe,
            self.state.point_mode,
        );
        let depth_bias_bits = self.state.depth_bias.map(f32::to_bits);
        let target_format_key = target.format_key();
        let mut ignored = false;
        match self.try_plan_srp_cache_hit(
            draw,
            overrides,
            Some(prop_key),
            target,
            time,
            index_range,
            viewport,
            scissor,
            draw_instancing_mode,
            dots,
            instanced_batch,
            dots_data_buf,
            dots_ind_vis_buf,
            dots_indirect,
            shape,
            state_flags,
            depth_bias_bits,
            target_format_key,
            prop_summary.has_texture_override,
            &mut ignored,
        ) {
            SimpleSrpResult::Hit(d) => {
                if is_indirect_args
                    && self.gpu.conventions.vertex_id_from_draw_start
                    && !self.shaders.compiled.program(d.program.0).vertex_inputs
                {
                    SimpleSrpResult::Miss
                } else {
                    SimpleSrpResult::Hit(d)
                }
            }
            SimpleSrpResult::Skip => SimpleSrpResult::Skip,
            SimpleSrpResult::Miss => SimpleSrpResult::Miss,
        }
    }

    /// The pipelines, bind groups and uniforms of a draw: one per pass it draws, appended to
    /// `planned`. Returns any `<MeshInstanceBatchLimits>` vector carried in `draw.properties`.
    #[allow(clippy::too_many_arguments)]
    pub(super) fn plan_draw(
        &mut self,
        draw: &commands::Draw,
        overrides: &[(PropName, owned::PropertyValue)],
        props_range: Option<(u32, u32)>,
        target: &Target,
        time: f32,
        mesh_instance: Option<MeshInstanceSlot>,
        dots: Option<(&commands::DotsDraw, &[u32])>,
        instanced_batch: Option<(&commands::InstancedBatch, &[f32])>,
        index_range: Option<(u32, u32, i32)>,
        shape: DrawShape,
        allow_srp_cache: bool,
        planned: &mut Vec<Planned>,
        gpu_batch_fallback: &mut bool,
    ) -> Option<[f32; 4]> {
        let space = self.targets.color_space;
        let (tw, th) = (target.width, target.height);
        let Some(mesh) = self.resources.meshes.get(&draw.mesh) else {
            self.warn_once(WarnKey::One(WarnKind::MeshMissing, draw.mesh), || {
                format!("a draw uses unknown mesh {}; skipped", draw.mesh)
            });
            return None;
        };
        let mut sub = if let Some((first_index, index_count, base_vertex)) = index_range {
            let max_indices = (mesh.index.size() / 4) as u32;
            let clamped_start = first_index.min(max_indices);
            let clamped_count = index_count.min(max_indices.saturating_sub(clamped_start));
            if clamped_count == 0 {
                return None;
            }
            let topology = mesh
                .submeshes
                .get(draw.submesh.max(0) as usize)
                .map_or(resources::Topology::Triangles, |s| s.topology);
            resources::SubMesh {
                start: clamped_start,
                count: clamped_count,
                topology,
                base_vertex,
                quad_start: 0,
                quad_count: 0,
            }
        } else {
            let Some(sub) = mesh.submeshes.get(draw.submesh.max(0) as usize).cloned() else {
                self.warn_once(
                    WarnKey::Two(WarnKind::SubmeshRange, draw.mesh, draw.submesh as u64),
                    || {
                        format!(
                            "a draw uses missing submesh {} of mesh {}; skipped",
                            draw.submesh, draw.mesh
                        )
                    },
                );
                return None;
            };
            if sub.count == 0 {
                return None;
            }
            sub
        };
        // The indices read as another topology, and only the first ones (`DrawShape`).
        if let Some(topology) = shape.topology {
            sub.topology = topology;
        }
        if shape.count > 0 {
            sub.count = sub.count.min(shape.count);
        }
        let (vertex, vertex_sections, index, all_positions_zero) = (
            mesh.vertex.clone(),
            mesh.sections,
            mesh.index.clone(),
            mesh.all_positions_zero,
        );
        let has_mesh_extra = mesh.extra.is_some();
        let extra_size =
            u64::from(vertex_sections.vertices) * size_of::<resources::ExtraVertex>() as u64;
        let (viewport, viewport_scissor) = self.clamped_viewport_and_scissor(tw, th);
        if viewport[2] <= 0.0 || viewport[3] <= 0.0 {
            return None;
        }
        let scissor = match draw.clip {
            Some(clip) => intersect(clamp_rect(clip, tw, th), viewport_scissor),
            None => viewport_scissor,
        };
        if scissor[2] == 0 || scissor[3] == 0 {
            if trace_render() {
                tracing::info!(
                    "[trace] draw of mesh {} clipped away (scissor {scissor:?})",
                    draw.mesh
                );
            }
            return None;
        }
        let (view, projection) = (self.state.view, self.state.projection);
        let flipped = self.gpu.conventions.flips(target.screen_like);
        let gpu_projection = match self.state.cached_gpu_projection {
            Some((cached_flipped, cached_proj)) if cached_flipped == flipped => cached_proj,
            _ => {
                let proj = self.gpu.conventions.gpu_projection(&projection, flipped);
                self.state.cached_gpu_projection = Some((flipped, proj));
                proj
            }
        };
        let top_down = self.gpu.conventions.top_down(target.screen_like);
        // Single scan of the draw's per-draw properties.
        let prop_key = (draw.properties.start, draw.properties.len);
        let prop_summary = if let Some((k, summary)) = self.batch.last_prop_summary
            && k == prop_key
        {
            summary
        } else {
            let summary = scan_draw_properties(overrides);
            if prop_key.1 > 0 {
                self.batch.last_prop_summary = Some((prop_key, summary));
            }
            summary
        };
        let no_uav = self.shader_state.uav_textures == [0; 8];
        let draw_instancing_mode = if dots.is_some() {
            InstancingMode::Dots
        } else if instanced_batch.is_some() {
            InstancingMode::GpuBatch
        } else if mesh_instance.is_some() {
            InstancingMode::MeshReplay
        } else {
            InstancingMode::None
        };
        let dots_indirect = dots.is_some_and(|(d, _)| d.indirect != 0);
        let srp_buffers_ok = if draw_instancing_mode == InstancingMode::Dots {
            !prop_summary.has_other_buffer_override
        } else {
            !prop_summary.has_buffer_override
        };
        let srp_eligible = no_uav
            && draw_instancing_mode != InstancingMode::MeshReplay
            && srp_buffers_ok
            && !prop_summary.has_mesh_batch_limits
            && !trace_render()
            && trace_uniforms().is_none();
        let state_flags = pack_state_flags(
            self.state.overlay,
            self.state.invert_culling,
            self.state.wireframe,
            self.state.point_mode,
        );
        let depth_bias_bits = self.state.depth_bias.map(f32::to_bits);
        let target_format_key = target.format_key();
        if allow_srp_cache && srp_eligible {
            let dots_data_buf = if draw_instancing_mode == InstancingMode::Dots {
                prop_summary.dots_data_buffer
            } else {
                0
            };
            let dots_ind_vis_buf = if dots_indirect {
                prop_summary.dots_indirect_vis_buffer
            } else {
                0
            };
            match self.try_plan_srp_cache_hit(
                draw,
                overrides,
                props_range,
                target,
                time,
                index_range,
                viewport,
                scissor,
                draw_instancing_mode,
                dots,
                instanced_batch,
                dots_data_buf,
                dots_ind_vis_buf,
                dots_indirect,
                shape,
                state_flags,
                depth_bias_bits,
                target_format_key,
                prop_summary.has_texture_override,
                gpu_batch_fallback,
            ) {
                SimpleSrpResult::Hit(d) => {
                    planned.push(Planned::Draw(d));
                    return None;
                }
                SimpleSrpResult::Skip => return None,
                SimpleSrpResult::Miss => {}
            }
            if *gpu_batch_fallback {
                return None;
            }
        }
        let Some(material) = self.resources.materials.get(&draw.material) else {
            self.warn_once(
                WarnKey::One(WarnKind::MaterialMissing, draw.material),
                || format!("a draw uses unknown material {}; skipped", draw.material),
            );
            return None;
        };
        let resolved = material.resolved.clone();
        let mat_main_tex_handle = material.main_tex_handle;
        let mat_declares_main_tex = material.declares_main_tex;
        let mat_has_buffer_props = material.has_buffer_props;
        let mut pass_indices = std::mem::take(&mut self.batch.pass_indices_scratch);
        pass_indices.clear();
        let mut tagged_passes_hit = false;
        if draw.pass == -3
            && let Some((cached_id, cached_indices)) = material.tagged_passes.as_ref()
            && *cached_id == self.shader_state.pass_tags_id
        {
            for &i in cached_indices {
                pass_indices.push((i, 1));
            }
            tagged_passes_hit = true;
        }
        // The passes drawn: the forward ones (a renderer's), every one, or one by index.
        // Stored into a reusable scratch vector of `(index, source)` (0=forward, 1=all,
        // 2=explicit_all) to avoid per-draw heap allocations and `pass_tags` cloning.
        let forward = resolved.passes.len();
        let (explicit_all, explicit_source) = match &resolved.explicit_all {
            Some((_, all)) => (all.as_slice(), 2u8),
            None => (resolved.all.as_slice(), 1u8),
        };
        match draw.pass {
            -1 => {
                for i in 0..resolved.passes.len() {
                    pass_indices.push((i, 0));
                }
            }
            // A renderer list's: per tag in order, the first pass with that LightMode.
            -3 => {
                if !tagged_passes_hit {
                    let tags_id = self.shader_state.pass_tags_id;
                    let mut chosen_all = Vec::new();
                    let mut errors: Vec<(usize, String)> = Vec::new();
                    for tag in &self.shader_state.pass_tags {
                        let Some(i) = resolved.lab.tagged_pass(tag.as_str()) else {
                            continue;
                        };
                        if chosen_all.contains(&i) {
                            continue;
                        }
                        match &resolved.all[i] {
                            Ok(_) => chosen_all.push(i),
                            Err(reason) => errors.push((i, reason.clone())),
                        }
                    }
                    for (i, reason) in errors {
                        self.warn_once(
                            WarnKey::Named(
                                WarnKind::ShaderPassError,
                                i as u64,
                                PropName::intern(&resolved.shader),
                            ),
                            || {
                                format!(
                                    "shader `{}`: pass {i} is not drawn: {reason}",
                                    resolved.shader
                                )
                            },
                        );
                    }
                    for &i in &chosen_all {
                        pass_indices.push((i, 1));
                    }
                    if let Some(m) = self.resources.materials.get_mut(&draw.material) {
                        m.tagged_passes = Some((tags_id, chosen_all));
                    }
                }
            }
            // A blit executes shader passes without capturing framebuffer grabs.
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
            n => match explicit_all.get(n as usize) {
                Some(Ok(_)) => pass_indices.push((n as usize, explicit_source)),
                Some(Err(reason)) => {
                    let reason = reason.clone();
                    self.warn_once(
                        WarnKey::Named(
                            WarnKind::ShaderPassError,
                            n as u64,
                            PropName::intern(&resolved.shader),
                        ),
                        || {
                            format!(
                                "shader `{}`: pass {n} is not drawn: {reason}",
                                resolved.shader
                            )
                        },
                    );
                    self.batch.pass_indices_scratch = pass_indices;
                    return None;
                }
                None => {
                    self.warn_once(
                        WarnKey::Named(
                            WarnKind::ShaderPassMissing,
                            n as u64,
                            PropName::intern(&resolved.shader),
                        ),
                        || {
                            format!(
                                "shader `{}` has no pass {n} ({} passes): nothing drawn",
                                resolved.shader,
                                explicit_all.len()
                            )
                        },
                    );
                    self.batch.pass_indices_scratch = pass_indices;
                    return None;
                }
            },
        }
        if pass_indices.is_empty() {
            self.batch.pass_indices_scratch = pass_indices;
            return None;
        }
        let material_props: &owned::Material = &resolved.material;
        let texture_of = |name: PropName| layered_texture(overrides, material_props, name);
        // `_MainTex`: the renderer's (a sprite's texture), else the draw override's, else the
        // material's, else a global one when the shader does not declare it.
        let layered_main = prop_summary
            .main_tex_override
            .unwrap_or(mat_main_tex_handle);
        let main_handle = match (draw.main_texture, layered_main) {
            (0, 0) if !mat_declares_main_tex => {
                match self.shader_state.globals_index.find(
                    &self.shader_state.globals,
                    self.shader_state.known_props.main_tex,
                ) {
                    Some(owned::PropertyValue::Texture { handle, .. }) => *handle,
                    _ => 0,
                }
            }
            (0, material) => material,
            (renderer, _) => renderer,
        };
        let mut main_texture_bg: Option<wgpu::BindGroup> = None;
        let offset = self.push_draw_color_uniform(vertex_tint(draw.tint, draw.color));
        // A renderer's color for the vertices goes to a program declaring `unity_SpriteColor`
        // there instead (read or not): its vertex colors are left alone (the draw's uniform with a white color,
        // made for the first such pass).
        let mut untinted_offset = None;
        let linear = space == 1;
        let allow_async =
            self.draw_allows_async_shader(draw, target, vertex_sections, all_positions_zero);
        let mesh_replay = mesh_instance.is_some() || prop_summary.has_mesh_batch_limits;
        if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
            self.shader_state
                .globals_index
                .refresh(&self.shader_state.globals);
            self.shader_state.globals_index_revision = self.shader_state.globals_revision;
        }
        for &(raw_index, source) in &pass_indices {
            let (pass_index, pass, draw_lab) = match source {
                0 => (raw_index, &resolved.passes[raw_index], &resolved.lab),
                1 => (
                    forward + raw_index,
                    resolved.all[raw_index].as_ref().expect("checked ok"),
                    &resolved.lab,
                ),
                _ => {
                    let (lab, passes) = resolved.explicit_all.as_ref().expect("explicit_all");
                    (
                        forward + resolved.all.len() + raw_index,
                        passes[raw_index].as_ref().expect("checked ok"),
                        lab,
                    )
                }
            };
            if let Some(name) = &pass.grab {
                if let Some(copy) = self.grab(
                    name,
                    target.texture.clone(),
                    (target.width, target.height),
                    target.alpha_one,
                    target.native_packed,
                ) {
                    planned.push(Planned::Grab(copy));
                }
                if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
                    self.shader_state
                        .globals_index
                        .refresh(&self.shader_state.globals);
                    self.shader_state.globals_index_revision = self.shader_state.globals_revision;
                }
                continue;
            }
            // The pass's variant for the material's and the global keywords, chosen once per
            // keyword set (the material's cache goes with it when it changes).
            let mode = if dots.is_some() {
                InstancingMode::Dots
            } else if instanced_batch.is_some() {
                InstancingMode::GpuBatch
            } else if mesh_replay {
                InstancingMode::MeshReplay
            } else {
                InstancingMode::None
            };
            let multisampled = target.samples > 1;
            let fast_key = (
                pass_index,
                self.shader_state.keyword_set,
                pack_variant_flags(linear, mode, multisampled),
            );
            let cached = if no_uav {
                self.resources
                    .materials
                    .get_mut(&draw.material)
                    .and_then(|m| {
                        if let Some((k, v)) = m.last_variant
                            && k == fast_key
                        {
                            return Some(v);
                        }
                        let v = m.variants_no_uav.get(&fast_key).copied()?;
                        m.last_variant = Some((fast_key, v));
                        Some(v)
                    })
            } else {
                let uav_key = self.active_uav_format_key();
                if uav_key == [None; 8] {
                    self.resources
                        .materials
                        .get(&draw.material)
                        .and_then(|m| m.variants_no_uav.get(&fast_key).copied())
                } else {
                    let key = (
                        pass_index,
                        self.shader_state.keyword_set,
                        linear,
                        mode,
                        multisampled,
                        uav_key,
                    );
                    self.resources.materials.get(&draw.material).and_then(|m| {
                        m.variants.get(&key).copied().or_else(|| {
                            let v @ (Some(id), false) =
                                m.variants_no_uav.get(&fast_key).copied()?
                            else {
                                return None;
                            };
                            self.shaders
                                .compiled
                                .program(id)
                                .storage_textures
                                .is_empty()
                                .then_some(v)
                        })
                    })
                }
            };
            let flip = dots.is_some_and(|(d, _)| {
                d.header[commands::DOTS_HEADER_FLAGS] & commands::DOTS_FLAG_FLIP_WINDING != 0
            });
            // An added mesh instance keeps its call's winding (`multiplied_instances`).
            let mirrored = match mesh_instance {
                Some(slot) if slot.added > 0 => slot.mirrored,
                _ => determinant3(&draw.model) < 0.0,
            };
            let winding_turned =
                (((!draw.raw_winding && mirrored) != draw.flip_winding) != top_down) != flip;
            let build_pipeline_key =
                |renderer: &Self, base_state: crate::materials::RenderState, base_stencil: u32| {
                    let (mut state, stencil_ref) =
                        renderer.draw_state(base_state, base_stencil, winding_turned);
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
                        for (i, e) in target.extra.iter().enumerate() {
                            if e.alpha_one {
                                targets[i + 1].color_mask &= !1;
                            }
                        }
                        state.targets = Some(targets);
                    }
                    (
                        PipelineKey {
                            state,
                            topology: sub.topology,
                            strip_index: strip_index(sub.topology, shape.index16),
                            format: target.format,
                            depth: target.depth_format,
                            samples: target.samples,
                            depth_bias: renderer.state.depth_bias.map(f32::to_bits),
                            extra: target.extra_formats(),
                            packed: target.packed_formats(),
                        },
                        stencil_ref,
                    )
                };
            let mut is_async_placeholder = false;
            let (id, errored) = match cached {
                Some(v) => v,
                None => {
                    let uav_key = if no_uav {
                        [None; 8]
                    } else {
                        self.active_uav_format_key()
                    };
                    let layout = self.shaders.pipelines.texture_layout.clone();
                    let mut keywords = resolved.material.keywords.clone();
                    keywords.extend(
                        self.shader_state
                            .keywords
                            .iter()
                            .map(|k| k.as_str().to_owned()),
                    );
                    // The draw decides the instancing variant: a material's INSTANCING_ON
                    // selects nothing (tests/projects/shadertargets `BuiltinKeywords`; a global
                    // one is taken alike, unmeasured).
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
                        InstancingMode::Dots => keywords.push(DOTS_INSTANCING_KEYWORD.into()),
                        InstancingMode::None => {}
                    }
                    let uav_formats: Vec<(u32, String)> = if uav_key.iter().any(Option::is_some) {
                        uav_key
                            .iter()
                            .enumerate()
                            .filter_map(|(r, fmt)| {
                                fmt.and_then(compute::storage_format_name)
                                    .map(|name| (r as u32, name.to_string()))
                            })
                            .collect()
                    } else {
                        Vec::new()
                    };
                    let (mut id, mut errored) = if allow_async {
                        let (initial_pk, _) =
                            build_pipeline_key(self, pass.state, pass.stencil_ref);
                        let device = self.gpu.device.clone();
                        match self.shaders.compiled.variant_async_hashed(
                            &device,
                            &resolved.shader,
                            &pass.program,
                            pass.program_hash,
                            &keywords,
                            linear,
                            &layout,
                            &uav_formats,
                            Some(initial_pk),
                        ) {
                            crate::async_shader::VariantLookup::Ready(ready_id) => {
                                (Some(ready_id), false)
                            }
                            crate::async_shader::VariantLookup::Pending => {
                                is_async_placeholder = true;
                                (None, false)
                            }
                            crate::async_shader::VariantLookup::Failed => {
                                let error = self.error_program();
                                (
                                    self.shaders.compiled.variant(
                                        &device,
                                        crate::materials::ERROR_SHADER_NAME,
                                        &error,
                                        &[],
                                        linear,
                                        &layout,
                                    ),
                                    true,
                                )
                            }
                        }
                    } else {
                        self.variant_or_error(
                            &resolved.shader,
                            &pass.program,
                            &keywords,
                            linear,
                            &layout,
                            &uav_key,
                        )
                    };
                    // A program reading its color targets draws into a multisampled one with
                    // its variant that reads each fragment's own sample.
                    if !is_async_placeholder
                        && multisampled
                        && !errored
                        && id.is_some_and(|id| {
                            self.shaders.compiled.program(id).framebuffer_fetch != 0
                        })
                    {
                        keywords.push(unbound_shaders::FETCH_MULTISAMPLED.into());
                        if allow_async {
                            let (initial_pk, _) =
                                build_pipeline_key(self, pass.state, pass.stencil_ref);
                            let device = self.gpu.device.clone();
                            match self.shaders.compiled.variant_async_hashed(
                                &device,
                                &resolved.shader,
                                &pass.program,
                                pass.program_hash,
                                &keywords,
                                linear,
                                &layout,
                                &uav_formats,
                                Some(initial_pk),
                            ) {
                                crate::async_shader::VariantLookup::Ready(ready_id) => {
                                    id = Some(ready_id);
                                    errored = false;
                                }
                                crate::async_shader::VariantLookup::Pending => {
                                    is_async_placeholder = true;
                                    id = None;
                                    errored = false;
                                }
                                crate::async_shader::VariantLookup::Failed => {
                                    let error = self.error_program();
                                    id = self.shaders.compiled.variant(
                                        &device,
                                        crate::materials::ERROR_SHADER_NAME,
                                        &error,
                                        &[],
                                        linear,
                                        &layout,
                                    );
                                    errored = true;
                                }
                            }
                        } else {
                            (id, errored) = self.variant_or_error(
                                &resolved.shader,
                                &pass.program,
                                &keywords,
                                linear,
                                &layout,
                                &uav_key,
                            );
                        }
                    }
                    // Never cache a pending placeholder result in the material variant cache so
                    // the next frame seamlessly picks up the compiled variant once ready.
                    if !is_async_placeholder {
                        // A BatchRendererGroup draw of a pass without DOTS instancing (or that does
                        // not compile) is skipped, decided once: its instances would all draw at the
                        // draw's own place.
                        if mode == InstancingMode::Dots
                            && id.is_some_and(|id| {
                                errored || !self.shaders.compiled.dots_instanced(id)
                            })
                        {
                            id = None;
                            let shader = resolved.shader.clone();
                            self.warn_once(
                                WarnKey::Named(
                                    WarnKind::DotsUnsupported,
                                    pass_index as u64,
                                    PropName::intern(&shader),
                                ),
                                || {
                                    format!(
                                        "shader `{shader}` pass {pass_index} has no DOTS instancing variant: its BatchRendererGroup draws are skipped"
                                    )
                                },
                            );
                        }
                        let no_uav_tex = !errored
                            && id.is_some_and(|id| {
                                self.shaders
                                    .compiled
                                    .program(id)
                                    .storage_textures
                                    .is_empty()
                            });
                        if let Some(m) = self.resources.materials.get_mut(&draw.material) {
                            if uav_key == [None; 8] {
                                m.variants_no_uav.insert(fast_key, (id, errored));
                                m.last_variant = Some((fast_key, (id, errored)));
                            } else {
                                let key = (
                                    pass_index,
                                    self.shader_state.keyword_set,
                                    linear,
                                    mode,
                                    multisampled,
                                    uav_key,
                                );
                                m.variants.insert(key, (id, errored));
                                if no_uav_tex {
                                    m.variants_no_uav.insert(fast_key, (id, errored));
                                    m.last_variant = Some((fast_key, (id, errored)));
                                }
                            }
                        }
                    }
                    (id, errored)
                }
            };
            if trace_render() {
                tracing::info!(
                    "[trace] draw mesh {} sub {}: `{}` pass {} ({}){}",
                    draw.mesh,
                    draw.submesh,
                    resolved.shader,
                    pass_index,
                    pass.program.light_mode.as_deref().unwrap_or("-"),
                    if is_async_placeholder {
                        " -> async compiling (cyan placeholder)"
                    } else if !errored && id.is_some() {
                        ""
                    } else {
                        " -> error shader"
                    }
                );
            }
            let (id, pipeline, stencil_ref) = if is_async_placeholder {
                if self.state.draw_setup.is_some()
                    || vertex_sections.vertices == 0
                    || all_positions_zero
                    || matches!(mode, InstancingMode::Dots | InstancingMode::GpuBatch)
                {
                    continue;
                }
                let (key, stencil_ref) = build_pipeline_key(self, pass.state, pass.stencil_ref);
                let layout = self.shaders.pipelines.texture_layout.clone();
                let placeholder_id = self.shaders.compiled.cyan_placeholder(
                    &self.gpu.device,
                    &layout,
                    self.gpu.conventions.clip_depth_zero_to_one,
                );
                let placeholder_key = Self::cyan_placeholder_pipeline_key(key, target);
                let Ok(pipeline) = self.shaders.compiled.pipeline(
                    &self.gpu.device,
                    placeholder_id,
                    placeholder_key,
                ) else {
                    continue;
                };
                (placeholder_id, pipeline, stencil_ref)
            } else {
                let Some(id) = id else {
                    if mode == InstancingMode::GpuBatch {
                        *gpu_batch_fallback = true;
                        self.batch.pass_indices_scratch = pass_indices;
                        return None;
                    }
                    continue;
                };
                // A hardware GPU instanced batch of a pass without a compatible `INSTANCING_ON`
                // variant (or with unsupported instancing fields / insufficient array length) falls
                // back to per-instance replay.
                if mode == InstancingMode::GpuBatch {
                    let (inst_flags, inst_count) =
                        instanced_batch.map_or((0, 0), |(inst, _)| (inst.flags, inst.count));
                    if errored
                        || !self
                            .shaders
                            .compiled
                            .gpu_instanced(id, inst_flags, inst_count)
                    {
                        *gpu_batch_fallback = true;
                        self.batch.pass_indices_scratch = pass_indices;
                        return None;
                    }
                }
                let (base_state, base_stencil) = if errored {
                    (Default::default(), 0)
                } else {
                    (pass.state, pass.stencil_ref)
                };
                let (key, stencil_ref) = build_pipeline_key(self, base_state, base_stencil);
                if trace_render() {
                    tracing::info!(
                        "[trace]   state cull {} zwrite {} ztest {} blend {:?} mirrored {}",
                        key.state.cull,
                        key.state.zwrite,
                        key.state.ztest,
                        key.state.blend,
                        determinant3(&draw.model) < 0.0
                    );
                }
                if allow_async && !errored {
                    match self
                        .shaders
                        .compiled
                        .pipeline_async(&self.gpu.device, id, key)
                    {
                        crate::async_shader::PipelineLookup::Ready(pipeline) => {
                            (id, pipeline, stencil_ref)
                        }
                        crate::async_shader::PipelineLookup::Pending => {
                            is_async_placeholder = true;
                            if self.state.draw_setup.is_some()
                                || vertex_sections.vertices == 0
                                || all_positions_zero
                                || matches!(mode, InstancingMode::Dots | InstancingMode::GpuBatch)
                            {
                                continue;
                            }
                            let layout = self.shaders.pipelines.texture_layout.clone();
                            let placeholder_id = self.shaders.compiled.cyan_placeholder(
                                &self.gpu.device,
                                &layout,
                                self.gpu.conventions.clip_depth_zero_to_one,
                            );
                            let placeholder_key = Self::cyan_placeholder_pipeline_key(key, target);
                            let Ok(pipeline) = self.shaders.compiled.pipeline(
                                &self.gpu.device,
                                placeholder_id,
                                placeholder_key,
                            ) else {
                                continue;
                            };
                            (placeholder_id, pipeline, stencil_ref)
                        }
                        crate::async_shader::PipelineLookup::Failed(why) => {
                            let shader = resolved.shader.clone();
                            self.warn_once(
                                WarnKey::NamedFormat(
                                    WarnKind::OutputsFormat,
                                    PropName::intern(&shader),
                                    pass_index as u64,
                                    key.format,
                                ),
                                || {
                                    format!(
                                        "shader `{shader}` pass {pass_index} is not drawn: {why}"
                                    )
                                },
                            );
                            continue;
                        }
                    }
                } else {
                    match self.shaders.compiled.pipeline(&self.gpu.device, id, key) {
                        Ok(pipeline) => (id, pipeline, stencil_ref),
                        Err(why) => {
                            let shader = resolved.shader.clone();
                            self.warn_once(
                                WarnKey::NamedFormat(
                                    WarnKind::OutputsFormat,
                                    PropName::intern(&shader),
                                    pass_index as u64,
                                    key.format,
                                ),
                                || {
                                    format!(
                                        "shader `{shader}` pass {pass_index} is not drawn: {why}"
                                    )
                                },
                            );
                            continue;
                        }
                    }
                }
            };
            let extra = if self.shaders.compiled.program(id).extra_vertex_inputs {
                Some(if has_mesh_extra {
                    self.resources
                        .meshes
                        .get(&draw.mesh)
                        .and_then(|m| m.extra.clone())
                        .unwrap_or_else(|| self.zero_extra(extra_size))
                } else {
                    self.zero_extra(extra_size)
                })
            } else {
                None
            };
            // A program reading its color targets (framebuffer fetch, Metal) reads a copy of each
            // made right before the draw (`unbound_shaders::fetch`).
            let reads = self.shaders.compiled.program(id).framebuffer_fetch;
            if !errored && !is_async_placeholder && reads != 0 {
                // A color target the draw lacks: the macOS Editor does not draw (shadertargets
                // `fetch.Second.missing`, `fetch.SecondHalf.missing`).
                let lacking = (1..unbound_shaders::fetch::TARGETS)
                    .find(|&i| reads & 1 << i != 0 && target.extra.len() < i as usize);
                if let Some(index) = lacking {
                    let shader = resolved.shader.clone();
                    self.warn_once(
                        WarnKey::NamedIdx(
                            WarnKind::FetchLacks,
                            PropName::intern(&shader),
                            pass_index as u64,
                            index as u64,
                        ),
                        || {
                        format!(
                            "shader `{shader}` pass {pass_index} reads color target {index} (framebuffer fetch), which the draw does not have: not drawn"
                        )
                    });
                    continue;
                }
                for index in (0..unbound_shaders::fetch::TARGETS).filter(|i| reads & 1 << i != 0) {
                    // A multisampled target's samples themselves (its color view's texture).
                    let (texture, alpha_one, native_packed) = match index {
                        0 if target.samples > 1 => (
                            target.color.as_ref().map(|c| (c.texture().clone(), 0, 0)),
                            target.alpha_one,
                            target.native_packed,
                        ),
                        0 => (
                            target.texture.clone(),
                            target.alpha_one,
                            target.native_packed,
                        ),
                        _ => {
                            let e = &target.extra[index as usize - 1];
                            let texture = if target.samples > 1 {
                                Some((e.color.texture().clone(), 0, 0))
                            } else {
                                e.texture.clone()
                            };
                            (texture, e.alpha_one, e.native_packed)
                        }
                    };
                    let name = unbound_shaders::fetch::texture(index);
                    match self.grab(
                        name,
                        texture,
                        (target.width, target.height),
                        alpha_one,
                        native_packed,
                    ) {
                        Some(copy) => planned.push(Planned::Grab(copy)),
                        None => {
                            // Not an earlier draw's copy: nothing.
                            self.set_global_texture(name, 0);
                            let shader = resolved.shader.clone();
                            self.warn_once(
                                WarnKey::NamedIdx(
                                    WarnKind::FetchSlot,
                                    PropName::intern(&shader),
                                    pass_index as u64,
                                    index as u64,
                                ),
                                || {
                                format!(
                                    "shader `{shader}` pass {pass_index} reads color target {index} (framebuffer fetch), which has no texture to copy: it reads the default texture"
                                )
                            });
                        }
                    }
                }
                if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
                    self.shader_state
                        .globals_index
                        .refresh(&self.shader_state.globals);
                    self.shader_state.globals_index_revision = self.shader_state.globals_revision;
                }
            }
            let Some(material_bg) = self.program_bind_group(
                draw.material,
                id,
                space,
                overrides,
                prop_summary.has_texture_override,
                draw.main_texture,
            ) else {
                self.batch.pre_draw.clear();
                continue;
            };
            // Legacy group-2 `_MainTex` bind group is only created/bound when the program reads it.
            let texture_bg = if self.shaders.compiled.program(id).main_texture {
                self.mark_pending_texture(main_handle);
                Some(
                    main_texture_bg
                        .get_or_insert_with(|| {
                            let default_name = self
                                .resources
                                .materials
                                .get(&draw.material)
                                .map(|m| m.main_tex_default.clone())
                                .unwrap_or_default();
                            self.main_bind_group(main_handle, &default_name, space).0
                        })
                        .clone(),
                )
            } else {
                None
            };
            // The copies of textures it draws into and the conversions this pass reads run right
            // before it, after the grabs before it. Record whether any pre-work was queued before
            // draining so `srp_cache` never skips feedback copies or conversions on later draws.
            let had_pre_work = !self.batch.pre_copies.is_empty() || !self.batch.pre_draw.is_empty();
            for copy in self.batch.pre_copies.drain(..) {
                planned.push(Planned::Grab(copy));
            }
            for copy in self.batch.pre_draw.drain(..) {
                planned.push(Planned::Convert(copy));
            }
            // A direct DOTS draw does not read the indirect visible instances.
            let unread = dots
                .filter(|(d, _)| d.indirect == 0)
                .map(|_| crate::dots::INDIRECT_VISIBILITY_BUFFER);
            let Ok(buffers_bg) = self.buffer_bind_group(
                id,
                &resolved.shader,
                overrides,
                prop_summary.has_buffer_override,
                mat_has_buffer_props,
                material_props,
                unread,
            ) else {
                continue;
            };
            if prop_summary.has_buffer_override {
                for (prop_name, prop_val) in overrides {
                    if matches!(prop_val, owned::PropertyValue::Buffer(_)) {
                        self.ensure_cbuffer_range_names(*prop_name);
                    }
                }
            }
            if !is_async_placeholder
                && self
                    .resources
                    .materials
                    .get(&draw.material)
                    .is_none_or(|m| !m.blocks.contains_key(&id))
            {
                let b = Arc::new(self.shaders.compiled.material_block(
                    id,
                    material_props,
                    draw_lab,
                    linear,
                ));
                if let Some(m) = self.resources.materials.get_mut(&draw.material) {
                    m.blocks.insert(id, b);
                }
            }
            let globals: &[(PropName, owned::PropertyValue)] = &self.shader_state.globals;
            let textures = &self.resources.textures;
            let globals_index = &self.shader_state.globals_index;
            let main_tex_prop = self.shader_state.known_props.main_tex;
            let size = |name: PropName| {
                let mut handle = if name == main_tex_prop {
                    main_handle
                } else {
                    texture_of(name)
                };
                // `<name>_TexelSize` of a global texture too, as Unity provides it (of the
                // texture the slot reads: a declared property never reads a global one).
                if handle == 0
                    && !resolved.declares(name.as_str())
                    && let Some(owned::PropertyValue::Texture { handle: h, .. }) =
                        globals_index.find(globals, name)
                {
                    handle = *h;
                }
                // A depth element is the size of its texture; a dynamically scaled one gives
                // its size before scaling (tests/projects/nativegfx `dynres.*.texelsize`).
                textures
                    .get(&handle::split(handle).0)
                    .map(|t| t.logical.unwrap_or((t.width, t.height)))
            };
            // A buffer bound by a cbuffer's name: the draw's, the material's, else a global one.
            let draw_has_buffer = prop_summary.has_buffer_override;
            let buffers = &self.resources.buffers;
            let global_buffers = &self.shader_state.global_buffers;
            let cbuffer_range_names = &self.shader_state.cbuffer_range_names;
            let has_any_cb = self.shader_state.shadow_buffer_count > 0
                && (draw_has_buffer
                    || mat_has_buffer_props
                    || self.shader_state.has_global_shadow_buffer);
            let constant_buffer = |name: PropName| -> Option<compiled::ConstantBufferRef<'_>> {
                if !has_any_cb {
                    return None;
                }
                enum Source {
                    Override,
                    Material,
                    Global,
                }
                let (handle, source) = if draw_has_buffer {
                    overrides.iter().rev().find_map(|(n, v)| match v {
                        owned::PropertyValue::Buffer(h) if *n == name => {
                            Some((*h, Source::Override))
                        }
                        _ => None,
                    })
                } else {
                    None
                }
                .or_else(|| {
                    if mat_has_buffer_props
                        && let Some(owned::PropertyValue::Buffer(h)) =
                            material_props.get_buffer_prop(name)
                    {
                        return Some((*h, Source::Material));
                    }
                    global_buffers
                        .get(&name)
                        .copied()
                        .map(|h| (h, Source::Global))
                })?;
                let b = buffers.get(&handle)?;
                let raw = b.shadow.as_deref()?;
                let (offset_bytes, size_bytes) = match source {
                    Source::Override => cbuffer_range_names
                        .get(&name)
                        .map(|&(off_name, sz_name)| {
                            let off = overrides
                                .iter()
                                .rev()
                                .find_map(|(n, v)| (*n == off_name).then(|| prop_int(v)).flatten())
                                .unwrap_or(0);
                            let sz = overrides
                                .iter()
                                .rev()
                                .find_map(|(n, v)| (*n == sz_name).then(|| prop_int(v)).flatten())
                                .unwrap_or(0);
                            (off, sz)
                        })
                        .unwrap_or((0, 0)),
                    Source::Material => cbuffer_range_names
                        .get(&name)
                        .map(|&(off_name, sz_name)| {
                            (
                                material_props
                                    .get_prop(off_name)
                                    .and_then(prop_int)
                                    .unwrap_or(0),
                                material_props
                                    .get_prop(sz_name)
                                    .and_then(prop_int)
                                    .unwrap_or(0),
                            )
                        })
                        .unwrap_or((0, 0)),
                    Source::Global => cbuffer_range_names
                        .get(&name)
                        .map(|&(off_name, sz_name)| {
                            (
                                globals_index
                                    .find(globals, off_name)
                                    .and_then(prop_int)
                                    .unwrap_or(0),
                                globals_index
                                    .find(globals, sz_name)
                                    .and_then(prop_int)
                                    .unwrap_or(0),
                            )
                        })
                        .unwrap_or((0, 0)),
                };
                let (offset, bytes) = slice_constant_buffer(raw, offset_bytes, size_bytes);
                Some(compiled::ConstantBufferRef {
                    handle,
                    revision: b.revision,
                    offset,
                    bytes,
                })
            };
            let (camera_view, camera_proj, camera_clip_planes) =
                self.state.camera.unwrap_or((view, projection, None));
            let values = compiled::DrawValues {
                gizmo_draw: self.state.gizmo_draw,
                default_rendering_layer: self.targets.default_rendering_layer,
                color: draw.color,
                sprite_color: match draw.tint {
                    commands::DrawTint::None => [1.0; 4],
                    _ => draw.color,
                },
                model: draw.model,
                view,
                proj: projection,
                gpu_proj: gpu_projection,
                flipped,
                reversed_z: self.gpu.conventions.reversed_z,
                camera_view,
                camera_proj,
                camera_clip_planes,
                screen: [tw as f32, th as f32],
                time,
                linear: space == 1,
                material: material_props,
                overrides,
                // A renderer's color of the constants alone reaches a program declaring
                // `unity_SpriteColor` there only: the renderer's `_RendererColor` is not set for
                // it (matches the Unity 6000.0.71f1 Editor, tests/projects/vertexcolors
                // spriteshape.urprenderercolor); the draw's other properties are.
                hidden: (draw.tint == commands::DrawTint::Constant
                    && self.shaders.compiled.declares_sprite_color(id))
                .then_some(self.shader_state.known_props.renderer_color),
                lab: draw_lab,
                globals,
                globals_index,
                globals_revision: self.shader_state.globals_revision,
                textures_generation: self.resources.generation,
                main_texture_handle: main_handle,
                texture_size: &size,
                constant_buffer: &constant_buffer,
                instance: mesh_instance.map(|m| m.index),
                instance_empty: mesh_instance.is_some_and(|m| m.added > 0),
                element: None,
            };
            if let Some(filter) = trace_uniforms()
                && resolved.shader.contains(filter)
            {
                tracing::info!(
                    "[uniforms] `{}` pass {} target {}x{}: {}",
                    resolved.shader,
                    pass_index,
                    tw,
                    th,
                    self.shaders.compiled.describe(id, &values)
                );
            }
            let device = &self.gpu.device;
            let staging_ring = &mut self.batch.staging_ring;
            let frame_number = self.frame.frame_number;
            self.shaders.compiled.ensure_mapped_chunk(id, |bytes| {
                staging_ring
                    .acquire(device, bytes, frame_number)
                    .map(staging::AcquiredChunk::into_parts)
            });
            let block = if is_async_placeholder {
                None
            } else {
                self.resources
                    .materials
                    .get(&draw.material)
                    .and_then(|m| m.blocks.get(&id))
                    .map(|b| &**b)
            };
            let allow_identity = draw_instancing_mode != InstancingMode::GpuBatch
                && draw_instancing_mode != InstancingMode::MeshReplay;
            let dots_hint = dots.map(|(d, vis)| compiled::DotsPushHint {
                vis_elements: if d.indirect != 0 { 4 } else { vis.len().max(4) },
                props_range,
            });
            let (program_offsets, metadata_prewritten) = self.shaders.compiled.push_with_hints(
                id,
                &values,
                block,
                self.shader_state.camera_revision,
                has_any_cb,
                allow_identity,
                dots_hint,
                props_range,
            );
            if let Some((inst, inst_floats)) = instanced_batch {
                self.shaders.compiled.write_instanced_batch(
                    id,
                    &program_offsets,
                    inst,
                    inst_floats,
                    &values,
                );
            }
            let mut window = None;
            if let Some((dots, visible)) = dots {
                let dots_data_prop = self.shader_state.known_props.dots_instance_data;
                let data_handle = overrides.iter().rev().find_map(|(n, v)| match v {
                    owned::PropertyValue::Buffer(h) if *n == dots_data_prop => Some(*h),
                    _ => None,
                });
                if let Some(h) = data_handle {
                    self.batch.pending_buffer_handles.insert(h);
                }
                let data = data_handle.and_then(|h| self.resources.buffers.get(&h));
                let size = data.map_or(0, |b| b.size);
                window = self
                    .shaders
                    .compiled
                    .write_dots(
                        id,
                        &program_offsets,
                        dots,
                        visible,
                        overrides,
                        size,
                        metadata_prewritten,
                    )
                    .zip(data)
                    .map(|((offset, source_offset, size), b)| WindowCopy {
                        source: b.buffer.clone(),
                        source_offset,
                        offset,
                        size,
                    });
            }
            let range = if self.shaders.compiled.patch_control_points(id) == 4 && sub.quad_count > 0
            {
                let count = if shape.count > 0 {
                    sub.quad_count.min(shape.count)
                } else {
                    sub.quad_count
                };
                sub.quad_start..sub.quad_start + count
            } else {
                sub.start..sub.start + sub.count
            };
            let instances = instanced_batch.map_or(1, |(inst, _)| inst.count);
            let program_ref = self.shaders.compiled.program(id);
            let writes_buffers = program_ref.buffers.iter().any(|b| !b.read_only);
            let srp_cacheable_program = program_ref.storage_textures.is_empty() && !writes_buffers;
            if srp_eligible
                && srp_cacheable_program
                && pass_indices.len() == 1
                && !errored
                && !is_async_placeholder
                && reads == 0
                && !had_pre_work
                && self.batch.depth_reads.is_empty()
                && let Some(cached_block) = self
                    .resources
                    .materials
                    .get(&draw.material)
                    .and_then(|m| m.blocks.get(&id))
                    .cloned()
            {
                let winding_flip =
                    (((!draw.raw_winding && mirrored) != draw.flip_winding) != top_down) != flip;
                let dots_data_buf = if draw_instancing_mode == InstancingMode::Dots {
                    prop_summary.dots_data_buffer
                } else {
                    0
                };
                let dots_ind_vis_buf = if dots_indirect {
                    prop_summary.dots_indirect_vis_buffer
                } else {
                    0
                };
                let has_tex_ov = prop_summary.has_texture_override;
                let override_hash =
                    texture_overrides_hash(overrides, has_tex_ov, draw.main_texture);
                let main_tex_prop = self.shader_state.known_props.main_tex;
                let override_has_main_tex = has_tex_ov && overrides.iter().any(|(n, v)| {
                    *n == main_tex_prop
                        && matches!(v, owned::PropertyValue::Texture { handle, .. } if *handle != 0)
                });
                let main_reads_global = draw.main_texture == 0
                    && mat_main_tex_handle == 0
                    && !mat_declares_main_tex
                    && !override_has_main_tex;
                if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
                    self.shader_state
                        .globals_index
                        .refresh(&self.shader_state.globals);
                    self.shader_state.globals_index_revision = self.shader_state.globals_revision;
                }
                let (plan_any_global, fast_tex_info, tex_plan_arc) = self
                    .resources
                    .materials
                    .get(&draw.material)
                    .map(|m| {
                        let plan = m.texture_plans.get(&id).cloned();
                        let any_global = plan.as_ref().map_or(true, |p| p.any_global_texture);
                        let fast = m
                            .fast_texture_bgs
                            .get(&(id, override_hash))
                            .filter(|f| {
                                f.space == space
                                    && f.main_override == draw.main_texture
                                    && f.global_textures_revision
                                        == self.shader_state.global_textures_revision
                                    && f.texture_group_epoch == self.shaders.texture_group_epoch
                                    && (!f.any_render_target
                                        || f.target_generation == self.targets.target_generation)
                                    && texture_overrides_match(
                                        overrides,
                                        has_tex_ov,
                                        &f.override_textures,
                                    )
                                    && f.pending_batch == self.batch.batch_id
                            })
                            .map(|f| (f.any_render_target, f.bound_handles.clone()));
                        (any_global, fast, plan)
                    })
                    .unwrap_or((true, None, None));
                let tex_override_hash = if has_tex_ov { override_hash } else { 0 };
                let texture_overrides: Box<[(PropName, u64)]> = if has_tex_ov {
                    overrides
                        .iter()
                        .filter_map(|(name, v)| match *v {
                            owned::PropertyValue::Texture { handle, .. } => Some((*name, handle)),
                            _ => None,
                        })
                        .collect::<Vec<_>>()
                        .into_boxed_slice()
                } else {
                    Box::new([])
                };
                let any_global_texture = plan_any_global || main_reads_global;
                let (has_exact_global_textures, global_texture_bindings) = if !any_global_texture {
                    (true, Box::new([]) as Box<[(PropName, u64)]>)
                } else if let Some(plan) = tex_plan_arc.as_ref() {
                    let mut gtex: Vec<(PropName, u64)> = Vec::new();
                    for slot in &plan.slots {
                        if slot.material_handle == 0
                            && !slot.declares
                            && !(slot.is_main_2d && draw.main_texture != 0)
                            && !texture_overrides.iter().any(|(n, _)| *n == slot.name)
                            && !gtex.iter().any(|(n, _)| *n == slot.name)
                        {
                            let h = match self
                                .shader_state
                                .globals_index
                                .find(&self.shader_state.globals, slot.name)
                            {
                                Some(owned::PropertyValue::Texture { handle, .. }) => *handle,
                                _ => 0,
                            };
                            gtex.push((slot.name, h));
                        }
                    }
                    if main_reads_global && !gtex.iter().any(|(n, _)| *n == main_tex_prop) {
                        let h = match self
                            .shader_state
                            .globals_index
                            .find(&self.shader_state.globals, main_tex_prop)
                        {
                            Some(owned::PropertyValue::Texture { handle, .. }) => *handle,
                            _ => 0,
                        };
                        gtex.push((main_tex_prop, h));
                    }
                    (true, gtex.into_boxed_slice())
                } else {
                    (false, Box::new([]) as Box<[(PropName, u64)]>)
                };
                let (has_exact_global_buffers, global_buffer_bindings) = if buffers_bg.is_none() {
                    (true, Box::new([]) as Box<[(PropName, u64)]>)
                } else if !mat_has_buffer_props {
                    let dots_data_prop = self.shader_state.known_props.dots_instance_data;
                    let dots_ind_vis_prop = dots_indirect_vis_prop();
                    let mut gbuf: Vec<(PropName, u64)> = Vec::new();
                    for &name in self.shaders.compiled.buffer_names(id) {
                        if draw_instancing_mode == InstancingMode::Dots
                            && (name == dots_data_prop || name == dots_ind_vis_prop)
                        {
                            continue;
                        }
                        if !gbuf.iter().any(|(n, _)| *n == name) {
                            let h = self
                                .shader_state
                                .global_buffers
                                .get(&name)
                                .copied()
                                .unwrap_or(0);
                            gbuf.push((name, h));
                        }
                    }
                    (true, gbuf.into_boxed_slice())
                } else {
                    (false, Box::new([]) as Box<[(PropName, u64)]>)
                };
                let main_plain = if texture_bg.is_some() {
                    handle::split(main_handle).0
                } else {
                    0
                };
                let main_is_rt = main_plain != 0
                    && self
                        .resources
                        .textures
                        .get(&main_plain)
                        .is_some_and(|t| t.render_target || t.depth_only);
                let any_render_target =
                    main_is_rt || fast_tex_info.as_ref().map_or(true, |(is_rt, _)| *is_rt);
                let fast_buf_handles = if buffers_bg.is_some() {
                    if !mat_has_buffer_props {
                        if draw_instancing_mode == InstancingMode::Dots {
                            let dots_data_prop = self.shader_state.known_props.dots_instance_data;
                            let dots_ind_vis_prop = dots_indirect_vis_prop();
                            let mut handles = Vec::with_capacity(program_ref.buffers.len());
                            for &name in self.shaders.compiled.buffer_names(id) {
                                let h = if name == dots_data_prop {
                                    dots_data_buf
                                } else if dots_indirect && name == dots_ind_vis_prop {
                                    dots_ind_vis_buf
                                } else if !dots_indirect && name == dots_ind_vis_prop {
                                    0
                                } else {
                                    self.shader_state
                                        .global_buffers
                                        .get(&name)
                                        .copied()
                                        .unwrap_or(0)
                                };
                                if h != 0 && !handles.contains(&h) {
                                    handles.push(h);
                                }
                            }
                            Some(handles)
                        } else {
                            self.shaders
                                .fast_buffer_bgs
                                .get(&id)
                                .filter(|f| {
                                    f.global_buffers_revision
                                        == self.shader_state.global_buffers_revision
                                        && f.buffer_group_epoch == self.shaders.buffer_group_epoch
                                        && f.pending_batch == self.batch.batch_id
                                })
                                .map(|f| f.bound_handles.clone())
                        }
                    } else {
                        None
                    }
                } else {
                    Some(Vec::new())
                };
                let can_cross_batch =
                    fast_tex_info.is_some() && fast_buf_handles.is_some() && !main_is_rt;
                let bound_texture_handles: Box<[u64]> = match fast_tex_info {
                    Some((_, mut handles)) => {
                        if main_plain != 0 && !handles.contains(&main_plain) {
                            handles.push(main_plain);
                        }
                        handles.into_boxed_slice()
                    }
                    None => Box::new([]),
                };
                let bound_buffer_handles: Box<[u64]> =
                    fast_buf_handles.unwrap_or_default().into_boxed_slice();
                let entry = Box::new(SrpMaterialCache {
                    pass: draw.pass,
                    pass_tags_id: if draw.pass == -3 {
                        self.shader_state.pass_tags_id
                    } else {
                        0
                    },
                    keyword_set: self.shader_state.keyword_set,
                    instancing_mode: draw_instancing_mode,
                    dots_data_buffer: dots_data_buf,
                    dots_indirect_vis_buffer: dots_ind_vis_buf,
                    dots_indirect,
                    state_flags,
                    depth_bias: depth_bias_bits,
                    state_override: self.state.state_override,
                    texture_group_epoch: self.shaders.texture_group_epoch,
                    buffer_group_epoch: self.shaders.buffer_group_epoch,
                    global_textures_revision: self.shader_state.global_textures_revision,
                    global_buffers_revision: self.shader_state.global_buffers_revision,
                    target_format_key,
                    target_generation: self.targets.target_generation,
                    any_render_target,
                    any_global_texture,
                    has_exact_global_textures,
                    has_exact_global_buffers,
                    can_cross_batch,
                    pending_batch: self.batch.batch_id,
                    last_frame: self.frame.frame_number,
                    bound_texture_handles,
                    bound_buffer_handles,
                    global_texture_bindings,
                    global_buffer_bindings,
                    color_space: space,
                    main_texture: draw.main_texture,
                    texture_override_hash: tex_override_hash,
                    texture_overrides,
                    topology: sub.topology,
                    index16: shape.index16,
                    winding_flip,
                    resolved: resolved.clone(),
                    id,
                    bindings: Arc::new(SrpBindBundle {
                        pipeline: pipeline.clone(),
                        material: material_bg.clone(),
                        texture: texture_bg.clone(),
                        buffers: buffers_bg.clone(),
                    }),
                    block: cached_block,
                    stencil_ref,
                    main_handle,
                    mat_has_buffer_props,
                    extra_vertex_inputs: self.shaders.compiled.program(id).extra_vertex_inputs,
                    vertex_stream_mask: self.shaders.compiled.vertex_stream_mask(id),
                    patch_control_points: self.shaders.compiled.patch_control_points(id),
                    declares_sprite_color: self.shaders.compiled.declares_sprite_color(id),
                    use_explicit_lab: source == 2,
                });
                if let Some(mat) = self.resources.materials.get_mut(&draw.material) {
                    let target_slot = mat
                        .srp_cache
                        .iter()
                        .position(|s| {
                            s.as_deref().is_some_and(|c| {
                                c.pass == entry.pass
                                    && c.pass_tags_id == entry.pass_tags_id
                                    && c.keyword_set == entry.keyword_set
                                    && c.target_format_key == entry.target_format_key
                                    && c.instancing_mode == entry.instancing_mode
                                    && c.dots_data_buffer == entry.dots_data_buffer
                                    && c.dots_indirect_vis_buffer == entry.dots_indirect_vis_buffer
                                    && c.dots_indirect == entry.dots_indirect
                                    && c.texture_override_hash == entry.texture_override_hash
                                    && c.texture_overrides == entry.texture_overrides
                                    && c.winding_flip == entry.winding_flip
                            })
                        })
                        .or_else(|| mat.srp_cache.iter().position(Option::is_none))
                        .unwrap_or(SRP_CACHE_SLOTS - 1);
                    mat.srp_cache[target_slot] = Some(entry);
                    if target_slot > 0 {
                        mat.srp_cache[0..=target_slot].rotate_right(1);
                    }
                }
            }
            let debug_meta = if crate::frame_debugger::is_enabled() {
                let mut eff_state = pass.state;
                let mut eff_stencil_ref = stencil_ref;
                if let Some(ov) = self.state.state_override.as_ref() {
                    eff_stencil_ref = apply_override(&mut eff_state, eff_stencil_ref, ov);
                }
                let eff_topo = shape.topology.unwrap_or(sub.topology);
                let topo_u8 = match eff_topo {
                    resources::Topology::Triangles => 0u8,
                    resources::Topology::Lines => 1u8,
                    resources::Topology::LineStrip => 2u8,
                    resources::Topology::Points => 3u8,
                };
                let pass_name = draw_lab
                    .passes
                    .get(pass_index)
                    .map(|p| p.name.as_str())
                    .filter(|n| !n.is_empty())
                    .map(str::to_string)
                    .unwrap_or_else(|| format!("Pass {pass_index}"));
                Some(Box::new(crate::frame_debugger::FrameDebugDrawMeta {
                    shader_name: resolved.shader.clone(),
                    pass_name,
                    light_mode: pass.program.light_mode.clone().unwrap_or_default(),
                    mesh_handle: draw.mesh,
                    material_handle: draw.material,
                    submesh: draw.submesh.max(0) as u32,
                    pass_index: pass_index as i32,
                    topology: topo_u8,
                    cull: eff_state.cull,
                    zwrite: eff_state.zwrite,
                    ztest: eff_state.ztest,
                    blend: eff_state.blend,
                    blend_op: eff_state.blend_op,
                    color_mask: eff_state.color_mask,
                    stencil_enabled: eff_state.stencil.is_some(),
                    stencil_ref: eff_stencil_ref,
                    wireframe: self.state.wireframe || eff_state.wireframe,
                }))
            } else {
                None
            };
            planned.push(Planned::Draw(PlannedDraw {
                bindings: DrawBindings::Owned {
                    pipeline,
                    material: material_bg,
                    texture: texture_bg,
                    buffers: buffers_bg,
                },
                vertex: vertex.clone(),
                vertex_sections,
                vertex_stream_mask: self.shaders.compiled.vertex_stream_mask(id),
                extra,
                index: index.clone(),
                index_format: wgpu::IndexFormat::Uint32,
                range,
                base_vertex: sub.base_vertex,
                offset: if draw.tint == commands::DrawTint::Vertices
                    && self.shaders.compiled.declares_sprite_color(id)
                {
                    *untinted_offset.get_or_insert_with(|| self.push_draw_color_uniform([1.0; 4]))
                } else {
                    offset
                },
                stencil_ref,
                viewport,
                scissor,
                program: (id, program_offsets),
                instances,
                first_instance: 0,
                first_bound_vertex: 0,
                indirect: None,
                window,
                writes_buffers,
                debug_meta,
            }));
        }
        self.batch.pass_indices_scratch = pass_indices;
        prop_summary.mesh_batch_limits
    }

    pub(super) fn ensure_cbuffer_range_names(&mut self, name: PropName) {
        self.shader_state
            .cbuffer_range_names
            .entry(name)
            .or_insert_with(|| {
                let s = name.as_str();
                (
                    PropName::intern(&format!("{s}@offset")),
                    PropName::intern(&format!("{s}@size")),
                )
            });
    }
}

#[inline]
fn prop_int(v: &owned::PropertyValue) -> Option<i32> {
    match *v {
        owned::PropertyValue::Int(i) => Some(i),
        owned::PropertyValue::Float(f) => Some(f as i32),
        _ => None,
    }
}

#[inline]
fn slice_constant_buffer<'a>(raw: &'a [u8], offset: i32, size: i32) -> (u32, &'a [u8]) {
    let start = (offset.max(0) as usize).min(raw.len());
    let end = if size > 0 {
        start.saturating_add(size as usize).min(raw.len())
    } else {
        raw.len()
    };
    (start as u32, &raw[start..end])
}
