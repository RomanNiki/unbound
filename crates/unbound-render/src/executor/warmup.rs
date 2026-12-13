use super::*;

impl UnityRenderer {
    /// Prepare real GPU programs and pipelines for the current attachment configuration.
    /// As with an ordinary draw, a different later render state can require another pipeline.
    pub fn shader_warmup(
        &mut self,
        request: crate::protocol::ShaderWarmupRequest,
    ) -> Result<String, String> {
        if request.stats {
            let (programs, pipelines) = self.shaders.compiled.prepared_counts(&request.shader);
            return Ok(
                serde_json::json!({"programs": programs, "pipelines": pipelines}).to_string(),
            );
        }
        let material = owned::Material {
            shader: request.shader,
            render_queue: -1,
            keywords: request.keywords,
            ..Default::default()
        };
        let sources = if request.all_variants {
            self.shaders.resolver.warmup_sources(&material)?
        } else {
            vec![self.shaders.resolver.resolve(&material)]
        };
        let target = match self.state.target.clone() {
            Some(target) => target,
            None => self.screen_target(self.targets.color_space),
        };
        let layout = self.shaders.pipelines.texture_layout.clone();
        for resolved in sources {
            let passes: Vec<usize> = if request.all_variants {
                (0..resolved.all.len()).collect()
            } else {
                request.passes.clone()
            };
            for index in passes {
                let pass = match resolved
                    .all
                    .get(index)
                    .ok_or("warm-up pass is out of range")?
                {
                    Ok(pass) => pass,
                    Err(why) => {
                        tracing::warn!(
                            "shader `{}` pass {index} cannot draw during warm-up: {why}",
                            resolved.shader
                        );
                        continue;
                    }
                };
                if pass.grab.is_some() {
                    continue;
                }
                let variants: Box<dyn Iterator<Item = Vec<String>>> = if request.all_variants {
                    Box::new(
                        self.shaders
                            .compiled
                            .warmup_variants(&pass.program, self.targets.color_space == 1)?,
                    )
                } else {
                    Box::new(std::iter::once(material.keywords.clone()))
                };
                for variant in variants {
                    // The variants draws take ([`Executor::plan_draw`]): the draw decides
                    // instancing, so a variant's INSTANCING_ON is left out, and an instanced
                    // mesh call draws the replay variant.
                    let instancing = variant.iter().any(|k| k == super::INSTANCING_KEYWORD);
                    for replay in [false, true] {
                        if replay && !instancing {
                            continue;
                        }
                        let mut keywords: Vec<String> = variant
                            .iter()
                            .filter(|k| *k != super::INSTANCING_KEYWORD)
                            .cloned()
                            .collect();
                        if replay {
                            keywords.push(super::INSTANCING_KEYWORD.into());
                            keywords.push(unbound_shaders::MESH_INSTANCE_REPLAY.into());
                        }
                        let (id, errored) = self.variant_or_error(
                            &resolved.shader,
                            &pass.program,
                            &keywords,
                            self.targets.color_space == 1,
                            &layout,
                            &[None; 8],
                        );
                        let id = id.ok_or_else(|| {
                            format!(
                                "shader `{}` pass {index} could not be warmed up",
                                resolved.shader
                            )
                        })?;
                        // Program preparation does not require this attachment configuration.
                        // As with other later target changes, an incompatible scalar type can
                        // require a pipeline on the first draw into the appropriate target.
                        if !self.shaders.compiled.accepts_target(
                            id,
                            target.format,
                            &target.extra_formats(),
                        ) {
                            continue;
                        }
                        let topologies: &[resources::Topology] =
                            if self.shaders.compiled.patch_control_points(id) > 0 {
                                &[resources::Topology::Triangles]
                            } else {
                                match self.shaders.compiled.geometry_input(id) {
                                    Some(unbound_shaders::stages::GeometryInput::Points) => {
                                        &[resources::Topology::Points]
                                    }
                                    Some(unbound_shaders::stages::GeometryInput::Lines) => &[
                                        resources::Topology::Lines,
                                        resources::Topology::LineStrip,
                                    ],
                                    Some(unbound_shaders::stages::GeometryInput::Triangles) => {
                                        &[resources::Topology::Triangles]
                                    }
                                    None => &[
                                        resources::Topology::Triangles,
                                        resources::Topology::Lines,
                                        resources::Topology::LineStrip,
                                        resources::Topology::Points,
                                    ],
                                }
                            };
                        for &topology in topologies {
                            for mirrored in [false, true] {
                                let (state, _) = self.draw_state(
                                    if errored {
                                        Default::default()
                                    } else {
                                        pass.state
                                    },
                                    pass.stencil_ref,
                                    mirrored,
                                );
                                self.shaders.compiled.pipeline(
                                    &self.gpu.device,
                                    id,
                                    PipelineKey {
                                        state,
                                        topology,
                                        strip_index: strip_index(topology, false),
                                        format: target.format,
                                        depth: target.depth_format,
                                        samples: target.samples,
                                        depth_bias: self.state.depth_bias.map(f32::to_bits),
                                        extra: target.extra_formats(),
                                        packed: target.packed_formats(),
                                    },
                                )?;
                            }
                        }
                    }
                }
            }
        }
        Ok("{}".into())
    }

    pub(super) fn draw_state(
        &self,
        mut state: crate::materials::RenderState,
        mut stencil_ref: u32,
        mirrored: bool,
    ) -> (crate::materials::RenderState, u32) {
        if state.gui_ztest {
            state.ztest = if self.state.overlay { 8 } else { 4 };
        }
        if let Some(o) = &self.state.state_override {
            stencil_ref = apply_override(&mut state, stencil_ref, o);
        }
        state.wireframe = self.state.wireframe;
        state.point_mode = self.state.point_mode;
        // The device's depth direction: tests and offsets mirrored on reversed Z.
        if self.gpu.conventions.reversed_z {
            state.ztest = super::mirror_compare(state.ztest);
            state.offset = state.offset.map(|o| -o);
        }
        state.faces_turned = self.state.invert_culling != mirrored;
        (state, stencil_ref)
    }
}
