use super::tests::test_renderer;
use super::*;

#[test]
fn draw_color_uniform_deduplicates_identical_tints_and_separates_distinct_tints() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    renderer.reset_pending_batch();
    let w1 = renderer.push_draw_color_uniform([1.0, 1.0, 1.0, 1.0]);
    let w2 = renderer.push_draw_color_uniform([1.0, 1.0, 1.0, 1.0]);
    assert_eq!(w1, w2);

    let a1 = renderer.push_draw_color_uniform([0.5, 0.25, 0.75, 1.0]);
    let a2 = renderer.push_draw_color_uniform([0.5, 0.25, 0.75, 1.0]);
    let b = renderer.push_draw_color_uniform([0.1, 0.2, 0.3, 0.4]);
    assert_eq!(a1, a2);
    assert_ne!(w1, a1);
    assert_ne!(a1, b);
    assert_eq!(renderer.batch.uniforms.len(), 3);
    assert_eq!(renderer.batch.uniforms[0].color, [1.0, 1.0, 1.0, 1.0]);
    assert_eq!(renderer.batch.uniforms[1].color, [0.5, 0.25, 0.75, 1.0]);
    assert_eq!(renderer.batch.uniforms[2].color, [0.1, 0.2, 0.3, 0.4]);

    renderer.reset_pending_batch();
    assert!(renderer.batch.uniforms.is_empty());
    assert!(renderer.batch.white_draw_uniform.is_none());
    assert!(renderer.batch.draw_color_uniforms.is_empty());
}

#[test]
fn staging_ring_rounded_size_class_guard_and_unused_return() {
    let Some((renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let mb = 1024 * 1024u64;
    assert_eq!(
        staging::rounded_buffer_size(100, 256 * 1024, 256 * mb),
        256 * 1024
    );
    assert_eq!(
        staging::rounded_buffer_size(512 * 1024, 256 * 1024, 256 * mb),
        512 * 1024
    );
    // Above 1 MiB, uses 1 MiB steps + ~6.25% headroom rather than doubling to 32 MiB.
    assert_eq!(
        staging::rounded_buffer_size(21 * mb, 256 * 1024, 256 * mb),
        23 * mb
    );

    let mut ring = staging::StagingRing::default();
    // Acquire a 4 MiB chunk and return it unused; verify it returns directly to the free pool.
    let big = ring
        .acquire(&renderer.gpu.device, 4 * mb, 1)
        .expect("acquire 4 MiB chunk");
    let (buf, size, last_used) = big.into_parts();
    assert!(size >= 4 * mb && size < 8 * mb);
    ring.return_mapped_unused(staging::AcquiredChunk::from_parts(buf, size, last_used));
    let allocs_after_big = ring.allocations();

    // A small 16 KiB upload must NOT steal the 4 MiB chunk (4x size-class guard).
    let small = ring
        .acquire(&renderer.gpu.device, 16 * 1024, 2)
        .expect("acquire small chunk");
    assert!(
        small.buffer.size() <= 1024 * 1024,
        "small acquire stole oversized chunk of {} bytes",
        small.buffer.size()
    );
    assert_eq!(ring.allocations(), allocs_after_big + 1);
    ring.return_mapped_unused(small);

    // Next 4 MiB acquire reuses the returned 4 MiB chunk with zero new allocations.
    let big2 = ring
        .acquire(&renderer.gpu.device, 4 * mb, 3)
        .expect("reuse 4 MiB chunk");
    assert_eq!(ring.allocations(), allocs_after_big + 1);
    ring.return_mapped_unused(big2);
}

#[test]
fn mapped_uniform_streaming_rollover_readback_and_idle_shrink() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let program = unbound_shaders::Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 256,
        uniform_bindings: vec![unbound_shaders::UniformBinding {
            offset: 0,
            size: 256,
        }],
        uniforms: vec![unbound_shaders::Uniform {
            name: "_Val".into(),
            offset: 0,
            rows: 4,
            columns: 1,
            count: 1,
            stride: 0,
            scalar: unbound_shaders::Scalar::Float,
            unread: false,
        }],
        textures: Vec::new(),
        texture_dims: Vec::new(),
        main_texture: false,
        keywords: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        blocks: Vec::new(),
        extra_vertex_inputs: false,
        vertex_inputs: false,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };
    let pid = renderer
        .shaders
        .compiled
        .register_compiled_for_test(&renderer.gpu.device, program);
    let material = owned::Material::default();
    let lab = crate::shaderlab::ShaderLab::default();
    let block = renderer
        .shaders
        .compiled
        .material_block(pid, &material, &lab, false);
    let globals = Vec::new();
    let globals_index = owned::NameIndex::default();
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let ident = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];

    // Force rollover across >256 KiB staging chunk: 1200 draws * 256 B = 307,200 B.
    renderer.shaders.compiled.begin_frame();
    let mut expected_samples = Vec::new();
    for i in 0..1200u32 {
        let ov = vec![(
            PropName::from("_Val"),
            owned::PropertyValue::Vector([i as f32, (i * 2) as f32, 3.5, 4.25]),
        )];
        let values = compiled::DrawValues {
            gizmo_draw: false,
            default_rendering_layer: 1,
            color: [1.0; 4],
            sprite_color: [1.0; 4],
            model: ident,
            view: ident,
            proj: ident,
            gpu_proj: ident,
            flipped: false,
            reversed_z: true,
            camera_view: ident,
            camera_proj: ident,
            camera_clip_planes: None,
            screen: [64.0, 64.0],
            time: 1.0,
            linear: false,
            material: &material,
            overrides: &ov,
            hidden: None,
            lab: &lab,
            globals: &globals,
            globals_index: &globals_index,
            globals_revision: 1,
            textures_generation: 1,
            main_texture_handle: 0,
            texture_size: &size,
            constant_buffer: &cb,
            instance: None,
            instance_empty: false,
            element: None,
        };
        renderer.shaders.compiled.ensure_mapped_chunk(pid, |bytes| {
            renderer
                .batch
                .staging_ring
                .acquire(&renderer.gpu.device, bytes, 1)
                .map(|c| c.into_parts())
        });
        let (offs, _) = renderer.shaders.compiled.push_with_hints(
            pid,
            &values,
            Some(&block),
            1,
            false,
            false,
            None,
            None,
        );
        if i == 0 || i == 1023 || i == 1024 || i == 1199 {
            expected_samples.push((
                offs.offsets[0] as u64,
                [i as f32, (i * 2) as f32, 3.5, 4.25],
            ));
        }
    }
    let draws_buf = renderer.gpu.device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("test draws"),
        size: 256,
        usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let uniform_buf = renderer
        .shaders
        .compiled
        .prepare_buffers_and_groups(&renderer.gpu.device, &draws_buf, 1, 256)
        .expect("uniform buffer created")
        .clone();
    let upload = renderer.shaders.compiled.take_mapped_upload();
    assert!(
        upload.chunks.len() >= 2,
        "expected multi-chunk rollover, got {} chunk(s)",
        upload.chunks.len()
    );
    assert!(!upload.has_fallback);
    assert!(renderer.shaders.compiled.data_bytes().is_empty());
    let readback = renderer.gpu.device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("test uniform readback"),
        size: uniform_buf.size(),
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });
    let mut encoder = renderer
        .gpu
        .device
        .create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    for c in &upload.chunks {
        encoder.copy_buffer_to_buffer(&c.buffer, 0, &uniform_buf, c.dst_offset, c.written);
        encoder.copy_buffer_to_buffer(&c.buffer, 0, &readback, c.dst_offset, c.written);
    }
    renderer.gpu.queue.submit([encoder.finish()]);
    for c in upload.chunks {
        renderer
            .batch
            .staging_ring
            .recycle(staging::AcquiredChunk::from_parts(
                c.buffer,
                c.size,
                c.last_used_frame,
            ));
    }
    for (buf, sz, last) in upload.unused_mapped {
        renderer
            .batch
            .staging_ring
            .return_mapped_unused(staging::AcquiredChunk::from_parts(buf, sz, last));
    }

    let slice = readback.slice(..);
    let (tx, rx) = std::sync::mpsc::channel();
    slice.map_async(wgpu::MapMode::Read, move |r| {
        let _ = tx.send(r);
    });
    let _ = renderer
        .gpu
        .device
        .poll(wgpu::PollType::wait_indefinitely());
    rx.recv().unwrap().unwrap();
    let view = slice.get_mapped_range().unwrap();
    for (off, want) in expected_samples {
        let got: [f32; 4] = *bytemuck::from_bytes(&view[off as usize..off as usize + 16]);
        assert_eq!(got, want, "uniform readback mismatch at offset {off}");
    }
    drop(view);
    readback.unmap();

    // Inflate buffer > 4 MiB, then run 65 tiny batches and verify idle shrink triggers.
    renderer.shaders.compiled.begin_frame();
    let big_draws = 18_000u32; // ~4.6 MiB
    for i in 0..big_draws {
        let ov = vec![(
            PropName::from("_Val"),
            owned::PropertyValue::Vector([i as f32, 0.0, 0.0, 1.0]),
        )];
        let values = compiled::DrawValues {
            gizmo_draw: false,
            default_rendering_layer: 1,
            color: [1.0; 4],
            sprite_color: [1.0; 4],
            model: ident,
            view: ident,
            proj: ident,
            gpu_proj: ident,
            flipped: false,
            reversed_z: true,
            camera_view: ident,
            camera_proj: ident,
            camera_clip_planes: None,
            screen: [64.0, 64.0],
            time: 1.0,
            linear: false,
            material: &material,
            overrides: &ov,
            hidden: None,
            lab: &lab,
            globals: &globals,
            globals_index: &globals_index,
            globals_revision: 1,
            textures_generation: 1,
            main_texture_handle: 0,
            texture_size: &size,
            constant_buffer: &cb,
            instance: None,
            instance_empty: false,
            element: None,
        };
        renderer.shaders.compiled.push_with_hints(
            pid,
            &values,
            Some(&block),
            1,
            false,
            false,
            None,
            None,
        );
    }
    let peak_size = renderer
        .shaders
        .compiled
        .prepare_buffers_and_groups(&renderer.gpu.device, &draws_buf, 1, 256)
        .expect("big uniform buffer")
        .size();
    assert!(peak_size >= 4 * 1024 * 1024);

    let mut shrunk_size = peak_size;
    for batch in 0..65u64 {
        renderer.shaders.compiled.begin_frame();
        let values = compiled::DrawValues {
            gizmo_draw: false,
            default_rendering_layer: 1,
            color: [1.0; 4],
            sprite_color: [1.0; 4],
            model: ident,
            view: ident,
            proj: ident,
            gpu_proj: ident,
            flipped: false,
            reversed_z: true,
            camera_view: ident,
            camera_proj: ident,
            camera_clip_planes: None,
            screen: [64.0, 64.0],
            time: batch as f32,
            linear: false,
            material: &material,
            overrides: &[],
            hidden: None,
            lab: &lab,
            globals: &globals,
            globals_index: &globals_index,
            globals_revision: 1,
            textures_generation: 1,
            main_texture_handle: 0,
            texture_size: &size,
            constant_buffer: &cb,
            instance: None,
            instance_empty: false,
            element: None,
        };
        renderer.shaders.compiled.push_with_hints(
            pid,
            &values,
            Some(&block),
            1,
            false,
            false,
            None,
            None,
        );
        shrunk_size = renderer
            .shaders
            .compiled
            .prepare_buffers_and_groups(&renderer.gpu.device, &draws_buf, 1, 256)
            .expect("shrunk uniform buffer")
            .size();
    }
    assert!(
        shrunk_size < peak_size / 2,
        "expected idle shrink from {peak_size}, got {shrunk_size}"
    );
}

#[test]
fn pass_item_pool_reuses_and_caps_across_frames() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    // Seed one allocated Vec<PassItem> and verify open_pass pops it and encode() recycles it
    // back into pass_item_pool across multiple frames without losing capacity.
    renderer
        .batch
        .pass_item_pool
        .push_back(Vec::with_capacity(32));
    for _ in 0..3 {
        let mut b = CommandBatch::new();
        b.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 0,
            fixed_game_view: false,
        });
        b.push(Command::Clear {
            flags: 3,
            color: [0.1, 0.2, 0.3, 1.0],
            depth: 1.0,
            stencil: 0,
        });
        b.push(Command::EndFrame);
        renderer.execute(b);
        assert_eq!(renderer.batch.pass_item_pool.len(), 1);
        assert!(
            renderer.batch.pass_item_pool[0].capacity() >= 32,
            "expected pooled Vec<PassItem> capacity to survive frame reuse"
        );
        assert!(renderer.batch.passes_scratch.is_empty());
    }
    assert!(renderer.batch.pass_item_pool.len() <= MAX_POOLED_PASS_ITEMS);
}

#[test]
fn fast_texture_bind_group_overrides_and_invalidation() {
    let ov_a = vec![
        (PropName::from("_Float"), owned::PropertyValue::Float(1.0)),
        (
            PropName::from("_Lightmap"),
            owned::PropertyValue::Texture {
                handle: 101,
                st: [1.0, 1.0, 0.0, 0.0],
            },
        ),
    ];
    let ov_b = vec![
        (PropName::from("_Float"), owned::PropertyValue::Float(2.0)),
        (
            PropName::from("_Lightmap"),
            owned::PropertyValue::Texture {
                handle: 101,
                st: [2.0, 2.0, 0.0, 0.0],
            },
        ),
    ];
    let ov_c = vec![(
        PropName::from("_Lightmap"),
        owned::PropertyValue::Texture {
            handle: 202,
            st: [1.0, 1.0, 0.0, 0.0],
        },
    )];
    assert_eq!(texture_overrides_hash(&[], false, 0), 0);
    assert_eq!(
        texture_overrides_hash(&ov_a, true, 0),
        texture_overrides_hash(&ov_b, true, 0),
        "non-texture overrides and st must not split texture bind group hash"
    );
    assert_ne!(
        texture_overrides_hash(&ov_a, true, 0),
        texture_overrides_hash(&ov_c, true, 0)
    );
    assert_ne!(
        texture_overrides_hash(&ov_a, true, 0),
        texture_overrides_hash(&ov_a, true, 55)
    );
    let expected = [(PropName::from("_Lightmap"), 101u64)];
    assert!(texture_overrides_match(&ov_a, true, &expected));
    assert!(texture_overrides_match(&ov_b, true, &expected));
    assert!(!texture_overrides_match(&ov_c, true, &expected));
    assert!(!texture_overrides_match(&[], false, &expected));
    assert!(texture_overrides_match(&[], false, &[]));
}

#[test]
fn transient_gpu_caches_evict_idle_and_preserve_bound_grabs() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let dummy_tex = |label: &'static str| {
        renderer
            .gpu
            .device
            .create_texture(&wgpu::TextureDescriptor {
                label: Some(label),
                size: wgpu::Extent3d {
                    width: 4,
                    height: 4,
                    depth_or_array_layers: 1,
                },
                mip_level_count: 1,
                sample_count: 1,
                dimension: wgpu::TextureDimension::D2,
                format: wgpu::TextureFormat::Rgba8Unorm,
                usage: wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::COPY_DST,
                view_formats: &[],
            })
    };
    renderer
        .targets
        .feedback_copies
        .insert(9001, (dummy_tex("fb"), wgpu::MetalPackedFormat::None, 1));
    let repack = dummy_tex("repack");
    let repack_view = repack.create_view(&wgpu::TextureViewDescriptor::default());
    renderer.targets.repack_textures.push((
        RepackTexture {
            texture: repack,
            native_packed: wgpu::MetalPackedFormat::None,
            target: repack_view,
            alternate: None,
        },
        1,
    ));
    let grab_idle = 9002u64;
    let grab_bound = 9003u64;
    for h in [grab_idle, grab_bound] {
        renderer.apply(Upload::UploadTexture(
            h,
            owned::Texture {
                width: 4,
                height: 4,
                format: 0,
                mip_count: 1,
                data: vec![0u8; 4 * 4 * 4],
                filter_mode: 1,
                wrap_u: 1,
                wrap_v: 1,
                wrap_w: 0,
                aniso_level: 0,
                render_target: false,
                random_write: false,
                auto_generate_mips: false,
                defer_mips: false,
                retain_resolve: false,
                bind_ms: false,
                depth_compare: None,
                samples: 1,
                depth_bits: 0,
                layers: 1,
                dimension: 2,
                logical: None,
                screen_order: false,
                blue_first: false,
                packed: 0,
            },
        ));
        renderer.targets.grab_last_frame.insert(h, 1);
    }
    Arc::make_mut(&mut renderer.shader_state.globals).push((
        PropName::from("_BoundGrab"),
        owned::PropertyValue::Texture {
            handle: grab_bound,
            st: [1.0, 1.0, 0.0, 0.0],
        },
    ));
    // Advance to frame 180 (multiple of 60, past both TRANSIENT_GPU_CACHE_IDLE_FRAMES and GRAB_TEXTURE_IDLE_FRAMES).
    renderer.frame.frame_number = 179;
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 0,
                fixed_game_view: false,
            },
            Command::EndFrame,
        ]
        .into(),
    );
    assert!(renderer.targets.feedback_copies.is_empty());
    assert!(renderer.targets.repack_textures.is_empty());
    assert!(
        !renderer.resources.textures.contains_key(&grab_idle),
        "idle unbound grab texture must be evicted"
    );
    assert!(
        renderer.resources.textures.contains_key(&grab_bound),
        "grab texture still bound in globals must be preserved"
    );
}

#[test]
fn set_target_marks_pending_handles_across_multiple_switches_in_one_batch() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let rt_a = 9101u64;
    let rt_b = 9102u64;
    for h in [rt_a, rt_b] {
        renderer.apply(Upload::UploadTexture(
            h,
            owned::Texture {
                width: 8,
                height: 8,
                format: 0,
                mip_count: 1,
                data: Vec::new(),
                filter_mode: 1,
                wrap_u: 1,
                wrap_v: 1,
                wrap_w: 0,
                aniso_level: 0,
                render_target: true,
                random_write: false,
                auto_generate_mips: false,
                defer_mips: false,
                retain_resolve: false,
                bind_ms: false,
                depth_compare: None,
                samples: 1,
                depth_bits: 0,
                layers: 1,
                dimension: 2,
                logical: None,
                screen_order: false,
                blue_first: false,
                packed: 0,
            },
        ));
    }
    // Switch from rt_a -> Clear -> rt_b within a single deferred batch (no EndFrame) and verify
    // both targets are recorded in `pending_texture_handles` so neither can be released early.
    let mut b = CommandBatch::new();
    b.push(Command::BeginFrame {
        screen_width: 16,
        screen_height: 16,
        color_space: 0,
        fixed_game_view: false,
    });
    let extra = commands::ArenaRange::EMPTY;
    b.push(Command::SetTarget {
        color: rt_a,
        depth: 0,
        mip: 0,
        slice: 0,
        extra,
    });
    b.push(Command::Clear {
        flags: 1,
        color: [0.0, 0.0, 0.0, 1.0],
        depth: 1.0,
        stencil: 0,
    });
    b.push(Command::SetTarget {
        color: rt_b,
        depth: 0,
        mip: 0,
        slice: 0,
        extra,
    });
    renderer.execute(b);
    assert!(
        renderer.batch.pending_texture_handles.contains(&rt_a),
        "first SetTarget handle must be marked pending"
    );
    assert!(
        renderer.batch.pending_texture_handles.contains(&rt_b),
        "second SetTarget handle in the same batch must be marked pending"
    );
}

#[test]
fn vulkan_renderer_end_to_end_records_gpu_frame_time_and_populates_pipeline_cache() {
    let _gpu_lock = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::VULKAN,
        ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
    });
    let Ok(adapter) =
        crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            ..Default::default()
        }))
    else {
        return;
    };
    let info = adapter.get_info();
    let wanted = wgpu::Features::PIPELINE_CACHE
        | wgpu::Features::TIMESTAMP_QUERY
        | wgpu::Features::TIMESTAMP_QUERY_INSIDE_ENCODERS;
    if !adapter.features().contains(wanted) {
        return;
    }
    let Ok((device, queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
            label: Some("vulkan-e2e-timing-cache-test"),
            required_features: wanted,
            required_limits: adapter.limits(),
            experimental_features: wgpu::ExperimentalFeatures::disabled(),
            memory_hints: wgpu::MemoryHints::MemoryUsage,
            trace: wgpu::Trace::Off,
        }))
    else {
        return;
    };

    struct TempDirGuard(std::path::PathBuf);
    impl Drop for TempDirGuard {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }
    let tmp_dir = TempDirGuard(
        std::env::temp_dir().join(format!("unbound-vk-e2e-test-{}", std::process::id())),
    );
    let _ = std::fs::remove_dir_all(&tmp_dir.0);
    let cache_path = tmp_dir.0.join("vk-e2e.bin");
    let pipeline_cache = Some(crate::vulkan_pipeline_cache::VulkanPipelineCache::open_at(
        &device,
        &info,
        cache_path.clone(),
    ));
    let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[]));
    let compiled =
        compiled::CompiledPrograms::new(None).with_pipeline_cache(pipeline_cache.clone());
    let presented = Arc::new(Mutex::new(None));
    let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
    let mut renderer = UnityRenderer::new(
        adapter,
        device.clone(),
        queue,
        resolver,
        compiled,
        presented,
        conventions,
        true,
        pipeline_cache.clone(),
    );
    let ring = renderer
        .vulkan_timing_ring()
        .expect("Vulkan renderer should expose non-blocking GPU timing ring");

    // Run 3 frames with a viewport clear (which compiles the viewport clear pipeline through
    // `Pipelines::clear` using the shared `VulkanPipelineCache` and executes timed GPU work).
    for _ in 0..3 {
        let mut b = CommandBatch::new();
        b.push(Command::BeginFrame {
            screen_width: 64,
            screen_height: 64,
            color_space: 0,
            fixed_game_view: false,
        });
        b.push(Command::SetTarget {
            color: 0,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: commands::ArenaRange::EMPTY,
        });
        b.push(Command::Viewport([0.0, 0.0, 0.5, 0.5]));
        b.push(Command::Clear {
            flags: 1,
            color: [0.2, 0.4, 0.6, 1.0],
            depth: 1.0,
            stencil: 0,
        });
        b.push(Command::EndFrame);
        renderer.execute(b);
    }

    // Non-blocking poll loop until all 3 frames complete on the GPU.
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(3);
    while (1..=3).any(|id| ring.gpu_frame_time_ns(id) == 0) && std::time::Instant::now() < deadline
    {
        let _ = device.poll(wgpu::PollType::Poll);
        if let Some(timing) = renderer.gpu.vulkan_timing.as_mut() {
            timing.poll_completed();
        }
        std::thread::sleep(std::time::Duration::from_millis(2));
    }
    for id in 1..=3 {
        assert!(
            ring.gpu_frame_time_ns(id) > 0,
            "Vulkan renderer frame {id} should report > 0 ns GPU time"
        );
    }

    let cache = pipeline_cache.unwrap();
    assert!(
        cache.stats().pipelines_created > 0,
        "viewport clear should compile at least one pipeline through VulkanPipelineCache"
    );
    drop(renderer);
    assert!(
        cache_path.exists(),
        "UnityRenderer::drop should persist VulkanPipelineCache to disk"
    );
}

#[test]
fn srp_cache_per_material_persists_across_interleaved_draws_and_same_format_targets() {
    let _gpu = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::PRIMARY,
        ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
    });
    let Ok(adapter) =
        crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            ..Default::default()
        }))
    else {
        return;
    };
    let Ok((device, queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
    else {
        return;
    };
    let tmp_dir =
        std::env::temp_dir().join(format!("unbound-srp-cache-test-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&tmp_dir);
    std::fs::create_dir_all(&tmp_dir).unwrap();
    struct DirGuard(std::path::PathBuf);
    impl Drop for DirGuard {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }
    let _guard = DirGuard(tmp_dir.clone());
    std::fs::write(
        tmp_dir.join("SrpCacheTest.shader"),
        r#"
Shader "Tests/SrpCacheSolid" {
Properties { _Color ("Color", Color) = (1,1,1,1) }
SubShader {
    Pass {
        HLSLPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        float4 _Color;
        struct appdata { float4 vertex : POSITION; };
        struct v2f { float4 pos : SV_POSITION; };
        v2f vert(appdata v) { v2f o; o.pos = v.vertex; return o; }
        float4 frag(v2f i) : SV_Target { return _Color; }
        ENDHLSL
    }
}
}
"#,
    )
    .unwrap();
    let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[tmp_dir]));
    let compiled = compiled::CompiledPrograms::new(Some(unbound_shaders::Settings {
        unity_version: 600000,
        device: unbound_compat::GraphicsDevice::Vulkan,
        ..Default::default()
    }));
    let presented = Arc::new(Mutex::new(None));
    let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
    let mut renderer = UnityRenderer::new(
        adapter,
        device,
        queue,
        resolver,
        compiled,
        presented,
        conventions,
        false,
        None,
    );
    // Upload a simple triangle mesh and two materials using the test shader,
    // plus two identical-format offscreen render targets (simulating multi-slice passes).
    let mesh_h = 9101u64;
    let mat_a = 9201u64;
    let mat_b = 9202u64;
    let rt_1 = 9301u64;
    let rt_2 = 9302u64;

    let v3 = |x, y, z| crate::protocol::Vector3 { x, y, z };
    renderer.apply(Upload::UploadMesh(
        mesh_h,
        owned::Mesh {
            positions: vec![v3(0.0, 0.0, 0.0), v3(1.0, 0.0, 0.0), v3(0.0, 1.0, 0.0)],
            normals: vec![v3(0.0, 0.0, 1.0); 3],
            tangents: Vec::new(),
            colors: Vec::new(),
            uv: Default::default(),
            indices: vec![0, 1, 2],
            submeshes: vec![crate::protocol::SubMeshPacket {
                index_start: 0,
                index_count: 3,
                topology: 0,
                base_vertex: 0,
            }],
        },
    ));
    for mat_h in [mat_a, mat_b] {
        renderer.apply(Upload::UpdateMaterial(
            mat_h,
            owned::Material {
                shader: "Tests/SrpCacheSolid".into(),
                ..Default::default()
            },
        ));
    }
    for rt_h in [rt_1, rt_2] {
        renderer.apply(Upload::UploadTexture(
            rt_h,
            owned::Texture {
                width: 32,
                height: 32,
                format: 0,
                mip_count: 1,
                data: Vec::new(),
                filter_mode: 1,
                wrap_u: 1,
                wrap_v: 1,
                wrap_w: 1,
                aniso_level: 1,
                render_target: true,
                random_write: false,
                auto_generate_mips: false,
                defer_mips: false,
                retain_resolve: false,
                bind_ms: false,
                depth_compare: None,
                samples: 1,
                depth_bits: 24,
                layers: 1,
                dimension: 2,
                logical: None,
                screen_order: false,
                blue_first: false,
                packed: 0,
            },
        ));
    }
    let mut setup = CommandBatch::new();
    setup.push(Command::BeginFrame {
        screen_width: 32,
        screen_height: 32,
        color_space: 0,
        fixed_game_view: false,
    });
    setup.push(Command::SrpBatching(true));
    setup.push(Command::SetTarget {
        color: rt_1,
        depth: rt_1,
        mip: 0,
        slice: 0,
        extra: commands::ArenaRange::EMPTY,
    });
    setup.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
    setup.push(Command::Clear {
        flags: 3,
        color: [0.0, 0.0, 0.0, 1.0],
        depth: 1.0,
        stencil: 0,
    });
    // Interleave mat_a, mat_b, mat_a on rt_1, then switch to same-format rt_2 and draw mat_a again.
    let make_draw = |mat_h: u64| {
        Command::Draw(commands::Draw {
            mesh: mesh_h,
            submesh: 0,
            material: mat_h,
            pass: 0,
            model: IDENTITY,
            color: [1.0; 4],
            main_texture: 0,
            clip: None,
            raw_winding: false,
            flip_winding: false,
            tint: commands::DrawTint::None,
            properties: commands::ArenaRange::EMPTY,
        })
    };
    setup.push(make_draw(mat_a));
    setup.push(make_draw(mat_b));
    setup.push(make_draw(mat_a));
    setup.push(Command::SetTarget {
        color: rt_2,
        depth: rt_2,
        mip: 0,
        slice: 0,
        extra: commands::ArenaRange::EMPTY,
    });
    setup.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
    setup.push(make_draw(mat_a));
    setup.push(Command::EndFrame);
    renderer.execute(setup);

    // Both materials must retain populated per-material SRP cache entries without evicting each other,
    // and mat_a's entry must have `any_render_target == false` so switching rt_1 -> rt_2 reuses it.
    let cache_a = renderer
        .resources
        .materials
        .get(&mat_a)
        .and_then(|m| m.srp_cache[0].as_deref())
        .expect("mat_a should retain its per-material SRP cache entry after mat_b drew");
    let cache_b = renderer
        .resources
        .materials
        .get(&mat_b)
        .and_then(|m| m.srp_cache[0].as_deref())
        .expect("mat_b should retain its own per-material SRP cache entry");
    assert!(!cache_a.any_render_target);
    assert!(!cache_b.any_render_target);
    assert_eq!(cache_a.target_format_key, cache_b.target_format_key);
    // Control: PassTags interning assigns stable IDs for repeated tag sets.
    let mut tags_batch = CommandBatch::new();
    let shd_tags = tags_batch.push_names([PropName::from("ShadowCaster")]);
    tags_batch.push(Command::PassTags(shd_tags));
    renderer.execute(tags_batch);
    let id_shd_1 = renderer.shader_state.pass_tags_id;
    let mut tags_batch2 = CommandBatch::new();
    let fwd_tags2 = tags_batch2.push_names([PropName::from("UniversalForward")]);
    tags_batch2.push(Command::PassTags(fwd_tags2));
    renderer.execute(tags_batch2);
    let id_fwd = renderer.shader_state.pass_tags_id;
    assert_ne!(id_shd_1, id_fwd);
    let mut tags_batch3 = CommandBatch::new();
    let shd_tags3 = tags_batch3.push_names([PropName::from("ShadowCaster")]);
    tags_batch3.push(Command::PassTags(shd_tags3));
    renderer.execute(tags_batch3);
    assert_eq!(renderer.shader_state.pass_tags_id, id_shd_1);
}

#[test]
fn srp_cache_invalidates_rt_and_ignores_stale_fast_texture_and_buffer_metadata() {
    let _gpu = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::PRIMARY,
        ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
    });
    let Ok(adapter) =
        crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            ..Default::default()
        }))
    else {
        return;
    };
    let Ok((device, queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
    else {
        return;
    };
    let tmp_dir = std::env::temp_dir().join(format!(
        "unbound-srp-cache-rt-buf-test-{}",
        std::process::id()
    ));
    let _ = std::fs::remove_dir_all(&tmp_dir);
    std::fs::create_dir_all(&tmp_dir).unwrap();
    struct DirGuard(std::path::PathBuf);
    impl Drop for DirGuard {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }
    let _guard = DirGuard(tmp_dir.clone());
    std::fs::write(
        tmp_dir.join("SrpCacheGlobalTex.shader"),
        r#"
Shader "Tests/SrpCacheGlobalTex" {
Properties { _Color ("Color", Color) = (1,1,1,1) }
SubShader {
    Pass {
        HLSLPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        Texture2D _TestGlobalTex;
        SamplerState sampler_TestGlobalTex;
        float4 _Color;
        struct appdata { float4 vertex : POSITION; float2 uv : TEXCOORD0; };
        struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
        v2f vert(appdata v) { v2f o; o.pos = v.vertex; o.uv = v.uv; return o; }
        float4 frag(v2f i) : SV_Target { return _TestGlobalTex.Sample(sampler_TestGlobalTex, i.uv) * _Color; }
        ENDHLSL
    }
}
}
"#,
    )
    .unwrap();
    std::fs::write(
        tmp_dir.join("SrpCacheBuf.shader"),
        r#"
Shader "Tests/SrpCacheBuf" {
Properties { _Color ("Color", Color) = (1,1,1,1) }
SubShader {
    Pass {
        HLSLPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        StructuredBuffer<float4> _TestBuf;
        float4 _Color;
        struct appdata { float4 vertex : POSITION; };
        struct v2f { float4 pos : SV_POSITION; };
        v2f vert(appdata v) { v2f o; o.pos = v.vertex; return o; }
        float4 frag(v2f i) : SV_Target { return _TestBuf[0] * _Color; }
        ENDHLSL
    }
}
}
"#,
    )
    .unwrap();
    let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[tmp_dir]));
    let compiled = compiled::CompiledPrograms::new(Some(unbound_shaders::Settings {
        unity_version: 600000,
        device: unbound_compat::GraphicsDevice::Vulkan,
        ..Default::default()
    }));
    let presented = Arc::new(Mutex::new(None));
    let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
    let mut renderer = UnityRenderer::new(
        adapter,
        device,
        queue,
        resolver,
        compiled,
        presented,
        conventions,
        false,
        None,
    );

    let mesh_h = 9401u64;
    let mat_tex = 9501u64;
    let mat_buf_global = 9502u64;
    let mat_buf_local = 9503u64;
    let rt_1 = 9601u64;
    let rt_2 = 9602u64;
    let buf_1 = 9701u64;
    let buf_2 = 9702u64;

    let v3 = |x, y, z| crate::protocol::Vector3 { x, y, z };
    let v4 = |x, y| crate::protocol::Vector4 {
        x,
        y,
        z: 0.0,
        w: 0.0,
    };
    renderer.apply(Upload::UploadMesh(
        mesh_h,
        owned::Mesh {
            positions: vec![v3(0.0, 0.0, 0.0), v3(1.0, 0.0, 0.0), v3(0.0, 1.0, 0.0)],
            normals: vec![v3(0.0, 0.0, 1.0); 3],
            tangents: Vec::new(),
            colors: Vec::new(),
            uv: [
                vec![v4(0.0, 0.0), v4(1.0, 0.0), v4(0.0, 1.0)],
                Vec::new(),
                Vec::new(),
                Vec::new(),
                Vec::new(),
                Vec::new(),
                Vec::new(),
                Vec::new(),
            ],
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
        mat_tex,
        owned::Material {
            shader: "Tests/SrpCacheGlobalTex".into(),
            ..Default::default()
        },
    ));
    renderer.apply(Upload::UpdateMaterial(
        mat_buf_global,
        owned::Material {
            shader: "Tests/SrpCacheBuf".into(),
            ..Default::default()
        },
    ));
    renderer.apply(Upload::UpdateMaterial(
        mat_buf_local,
        owned::Material {
            shader: "Tests/SrpCacheBuf".into(),
            properties: vec![("_TestBuf".into(), owned::PropertyValue::Buffer(buf_2))],
            ..Default::default()
        },
    ));
    for rt_h in [rt_1, rt_2] {
        renderer.apply(Upload::UploadTexture(
            rt_h,
            owned::Texture {
                width: 16,
                height: 16,
                format: 0,
                mip_count: 1,
                data: Vec::new(),
                filter_mode: 1,
                wrap_u: 1,
                wrap_v: 1,
                wrap_w: 1,
                aniso_level: 1,
                render_target: true,
                random_write: false,
                auto_generate_mips: false,
                defer_mips: false,
                retain_resolve: false,
                bind_ms: false,
                depth_compare: None,
                samples: 1,
                depth_bits: 0,
                layers: 1,
                dimension: 2,
                logical: None,
                screen_order: false,
                blue_first: false,
                packed: 0,
            },
        ));
    }

    let make_draw = |mat_h: u64| {
        Command::Draw(commands::Draw {
            mesh: mesh_h,
            submesh: 0,
            material: mat_h,
            pass: 0,
            model: IDENTITY,
            color: [1.0; 4],
            main_texture: 0,
            clip: None,
            raw_winding: false,
            flip_winding: false,
            tint: commands::DrawTint::None,
            properties: commands::ArenaRange::EMPTY,
        })
    };

    // 1. Create buffers and draw mat_tex while _TestGlobalTex is unbound (handle 0).
    //    This seeds fast_texture_bgs with any_render_target = false.
    let mut b1 = CommandBatch::new();
    b1.push(Command::BeginFrame {
        screen_width: 16,
        screen_height: 16,
        color_space: 0,
        fixed_game_view: false,
    });
    b1.push(Command::SrpBatching(true));
    for buf_h in [buf_1, buf_2] {
        b1.push(Command::CreateBuffer {
            handle: buf_h,
            size: 16,
            usage: commands::buffer::STRUCTURED,
        });
        let data = b1.push_bytes(&[0u8; 16]);
        b1.push(Command::BufferData {
            handle: buf_h,
            offset: 0,
            data,
        });
    }
    b1.push(Command::SetTarget {
        color: rt_2,
        depth: 0,
        mip: 0,
        slice: 0,
        extra: commands::ArenaRange::EMPTY,
    });
    b1.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
    b1.push(make_draw(mat_tex));
    b1.push(Command::EndFrame);
    renderer.execute(b1);

    let c1 = renderer
        .resources
        .materials
        .get(&mat_tex)
        .and_then(|m| m.srp_cache[0].as_deref())
        .expect("mat_tex should populate srp_cache on default texture");
    assert!(!c1.any_render_target);
    assert!(c1.can_cross_batch);

    // 2. Bind render target rt_1 to _TestGlobalTex and draw mat_tex again into rt_2.
    //    SrpMaterialCache must NOT inherit stale any_render_target=false from fast_texture_bgs.
    let mut b2 = CommandBatch::new();
    b2.push(Command::BeginFrame {
        screen_width: 16,
        screen_height: 16,
        color_space: 0,
        fixed_game_view: false,
    });
    b2.push(Command::SrpBatching(true));
    b2.push(Command::Global(
        PropName::from("_TestGlobalTex"),
        owned::PropertyValue::Texture {
            handle: rt_1,
            st: [1.0, 1.0, 0.0, 0.0],
        },
    ));
    b2.push(Command::SetTarget {
        color: rt_2,
        depth: 0,
        mip: 0,
        slice: 0,
        extra: commands::ArenaRange::EMPTY,
    });
    b2.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
    b2.push(make_draw(mat_tex));
    b2.push(Command::EndFrame);
    renderer.execute(b2);

    let c2 = renderer
        .resources
        .materials
        .get(&mat_tex)
        .and_then(|m| m.srp_cache[0].as_deref())
        .expect("mat_tex should update srp_cache when sampling rt_1");
    assert!(
        c2.any_render_target,
        "sampling a render target must mark srp_cache.any_render_target = true"
    );
    let gen_before = c2.target_generation;

    // 3. Render into rt_1 (bumping target_generation), then redraw mat_tex into rt_2.
    //    The cache entry must miss on target_generation mismatch and refresh its target_generation.
    let mut b3 = CommandBatch::new();
    b3.push(Command::BeginFrame {
        screen_width: 16,
        screen_height: 16,
        color_space: 0,
        fixed_game_view: false,
    });
    b3.push(Command::SrpBatching(true));
    b3.push(Command::SetTarget {
        color: rt_1,
        depth: 0,
        mip: 0,
        slice: 0,
        extra: commands::ArenaRange::EMPTY,
    });
    b3.push(Command::Clear {
        flags: 1,
        color: [0.2, 0.4, 0.6, 1.0],
        depth: 1.0,
        stencil: 0,
    });
    b3.push(Command::SetTarget {
        color: rt_2,
        depth: 0,
        mip: 0,
        slice: 0,
        extra: commands::ArenaRange::EMPTY,
    });
    b3.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
    b3.push(make_draw(mat_tex));
    b3.push(Command::EndFrame);
    renderer.execute(b3);

    let c3 = renderer
        .resources
        .materials
        .get(&mat_tex)
        .and_then(|m| m.srp_cache[0].as_deref())
        .expect("mat_tex should retain srp_cache after rt_1 update");
    assert!(c3.any_render_target);
    assert!(
        c3.target_generation > gen_before,
        "target_generation must advance and invalidate/refresh the RT-sampling srp_cache entry"
    );

    // 4. Buffer metadata control: mat_buf_global seeds fast_buffer_bgs with [buf_1].
    //    mat_buf_local has its own material buffer property (buf_2) and must NOT inherit
    //    mat_buf_global's fast_buffer_bgs entry or set can_cross_batch = true.
    let mut b4 = CommandBatch::new();
    b4.push(Command::BeginFrame {
        screen_width: 16,
        screen_height: 16,
        color_space: 0,
        fixed_game_view: false,
    });
    b4.push(Command::SrpBatching(true));
    b4.push(Command::Global(
        PropName::from("_TestBuf"),
        owned::PropertyValue::Buffer(buf_1),
    ));
    b4.push(Command::SetTarget {
        color: rt_2,
        depth: 0,
        mip: 0,
        slice: 0,
        extra: commands::ArenaRange::EMPTY,
    });
    b4.push(Command::Viewport([0.0, 0.0, 1.0, 1.0]));
    b4.push(make_draw(mat_buf_global));
    b4.push(make_draw(mat_buf_local));
    b4.push(Command::EndFrame);
    renderer.execute(b4);

    let cg = renderer
        .resources
        .materials
        .get(&mat_buf_global)
        .and_then(|m| m.srp_cache[0].as_deref())
        .expect("mat_buf_global should cache");
    assert!(cg.can_cross_batch);
    assert_eq!(&*cg.bound_buffer_handles, &[buf_1]);

    let cl = renderer
        .resources
        .materials
        .get(&mat_buf_local)
        .and_then(|m| m.srp_cache[0].as_deref())
        .expect("mat_buf_local should cache");
    assert!(
        !cl.can_cross_batch,
        "material with its own buffer property must not inherit global fast_buffer_bgs for cross-batch reuse"
    );
    assert!(cl.bound_buffer_handles.is_empty());
}

#[test]
fn coalesce_empty_clear_passes_folds_mrt_clears_and_respects_order() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let make_rt = |handle: u64, renderer: &mut UnityRenderer| {
        renderer.apply(Upload::UploadTexture(
            handle,
            owned::Texture {
                width: 8,
                height: 8,
                layers: 1,
                mip_count: 1,
                format: 0,
                render_target: true,
                depth_bits: 24,
                samples: 1,
                ..Default::default()
            },
        ));
    };
    make_rt(501, &mut renderer);
    make_rt(502, &mut renderer);
    make_rt(503, &mut renderer);

    let t0 = Arc::new(renderer.resolve_target(501, 0, 0, 0).unwrap());
    let t1 = Arc::new(renderer.resolve_target(502, 0, 0, 0).unwrap());
    let t2 = Arc::new(renderer.resolve_target(503, 0, 0, 0).unwrap());

    let mut mrt = (*t0).clone();
    mrt.extra = vec![
        ExtraColor {
            color: t1.color.clone().unwrap(),
            depth_slice: None,
            resolve: None,
            format: t1.format.unwrap(),
            alpha_one: false,
            texture: t1.texture.clone(),
            auto_mips: false,
            defer_mips: None,
            packed: 0,
            native_packed: wgpu::MetalPackedFormat::None,
        },
        ExtraColor {
            color: t2.color.clone().unwrap(),
            depth_slice: None,
            resolve: None,
            format: t2.format.unwrap(),
            alpha_one: false,
            texture: t2.texture.clone(),
            auto_mips: false,
            defer_mips: None,
            packed: 0,
            native_packed: wgpu::MetalPackedFormat::None,
        },
    ];
    mrt.refresh_cached_formats();
    let mrt = Arc::new(mrt);

    let mut clear0 = renderer.new_pass(t0.clone());
    clear0.color_load = wgpu::LoadOp::Clear(wgpu::Color {
        r: 0.1,
        g: 0.2,
        b: 0.3,
        a: 1.0,
    });
    let mut clear1 = renderer.new_pass(t1.clone());
    clear1.color_load = wgpu::LoadOp::Clear(wgpu::Color {
        r: 0.4,
        g: 0.5,
        b: 0.6,
        a: 1.0,
    });
    let mut clear2 = renderer.new_pass(t2.clone());
    clear2.color_load = wgpu::LoadOp::Clear(wgpu::Color {
        r: 0.7,
        g: 0.8,
        b: 0.9,
        a: 1.0,
    });
    let draw_pass = renderer.new_pass(mrt.clone());

    // 1. All 3 empty single-RT clear passes fold into the immediately following 3-MRT pass.
    let mut ops = vec![
        Op::Pass(clear0),
        Op::Pass(clear1),
        Op::Pass(clear2),
        Op::Pass(draw_pass),
    ];
    UnityRenderer::coalesce_empty_clear_passes(&mut ops);
    assert_eq!(
        ops.len(),
        1,
        "all 3 empty clear passes should fold into the MRT pass"
    );
    let Op::Pass(folded) = &ops[0] else {
        panic!("expected Op::Pass");
    };
    assert_eq!(
        folded.color_load,
        wgpu::LoadOp::Clear(wgpu::Color {
            r: 0.1,
            g: 0.2,
            b: 0.3,
            a: 1.0,
        })
    );
    assert_eq!(folded.extra_color_loads.len(), 2);
    assert_eq!(
        folded.extra_color_loads[0],
        wgpu::LoadOp::Clear(wgpu::Color {
            r: 0.4,
            g: 0.5,
            b: 0.6,
            a: 1.0,
        })
    );
    assert_eq!(
        folded.extra_color_loads[1],
        wgpu::LoadOp::Clear(wgpu::Color {
            r: 0.7,
            g: 0.8,
            b: 0.9,
            a: 1.0,
        })
    );

    // 2. Ordering control: an earlier clear of `t0` (red) must NOT leapfrog a kept clear of
    //    `t0` + mismatched depth `t1.depth` (blue) into a following pass on `t0` + `t0.depth`.
    let mut first_red = renderer.new_pass(t0.clone());
    first_red.color_load = wgpu::LoadOp::Clear(wgpu::Color::RED);
    let mut t0_with_t1_depth = (*t0).clone();
    t0_with_t1_depth.depth = t1.depth.clone();
    let mut mid_blue = renderer.new_pass(Arc::new(t0_with_t1_depth));
    mid_blue.color_load = wgpu::LoadOp::Clear(wgpu::Color::BLUE);
    mid_blue.depth_clear = Some((1.0, 0));
    let final_pass = renderer.new_pass(t0.clone());

    let mut ops2 = vec![
        Op::Pass(first_red),
        Op::Pass(mid_blue),
        Op::Pass(final_pass),
    ];
    UnityRenderer::coalesce_empty_clear_passes(&mut ops2);
    assert_eq!(
        ops2.len(),
        3,
        "red clear must not leapfrog kept blue clear on the same color attachment"
    );
    let Op::Pass(final_p) = &ops2[2] else {
        panic!("expected Op::Pass");
    };
    assert_eq!(final_p.color_load, wgpu::LoadOp::Load);
}

#[test]
fn stencil_only_clear_marks_depth_copy_dirty() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    renderer.apply(Upload::UploadTexture(
        601,
        owned::Texture {
            width: 8,
            height: 8,
            layers: 1,
            mip_count: 1,
            format: 0,
            render_target: true,
            depth_bits: 24,
            samples: 1,
            ..Default::default()
        },
    ));
    assert!(renderer.depth_element_view(601).is_some());
    renderer
        .resources
        .textures
        .get_mut(&601)
        .unwrap()
        .depth_copy_dirty = false;

    renderer.execute(
        vec![
            Command::SetTarget {
                color: 601,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: commands::clear::STENCIL,
                color: [0.0; 4],
                depth: 0.25,
                stencil: 1,
            },
        ]
        .into(),
    );
    assert!(
        renderer
            .resources
            .textures
            .get(&601)
            .is_some_and(|t| t.depth_copy_dirty),
        "stencil-only clear also clears depth in encode_frame and must mark depth_copy_dirty"
    );
}

#[test]
fn indirect_args_cache_evicts_on_buffer_release_and_recreate() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let handle = 777u64;
    renderer.create_buffer(handle, 64, 0);
    let (slot_a, off_a) = renderer.batch.indirect_args.slot(&renderer.gpu.device);
    let key = (handle, 0, 0, true, false, true);
    renderer
        .batch
        .indirect_args
        .cache
        .insert(key, (slot_a, off_a));
    assert!(renderer.batch.indirect_args.cache.contains_key(&key));

    // Releasing and recreating the same handle within a single deferred submission must evict
    // the old cache entry so the recreated buffer (which restarts at revision 0) never reuses
    // stale sanitized arguments.
    renderer.release_buffer(handle);
    assert!(
        !renderer.batch.indirect_args.cache.contains_key(&key),
        "release_buffer must evict cached indirect args slots for the released handle"
    );
    renderer.create_buffer(handle, 64, 0);
    assert!(
        !renderer.batch.indirect_args.cache.contains_key(&key),
        "recreating a buffer at the same handle must not hit a prior indirect args slot"
    );
}

#[test]
fn warn_key_deduplicates_typed_keys_without_collisions() {
    let mut warned: rustc_hash::FxHashSet<WarnKey> = Default::default();
    let mut count = 0usize;
    let mut record = |key: WarnKey| -> usize {
        if warned.insert(key) {
            count += 1;
        }
        count
    };

    assert_eq!(record(WarnKey::One(WarnKind::MeshMissing, 42)), 1);
    assert_eq!(record(WarnKey::One(WarnKind::MeshMissing, 42)), 1);

    // Distinct kind with same handle must not collide.
    assert_eq!(record(WarnKey::One(WarnKind::MaterialMissing, 42)), 2);

    // Distinct submesh with same mesh handle must not collide.
    assert_eq!(record(WarnKey::Two(WarnKind::SubmeshRange, 42, 1)), 3);
    assert_eq!(record(WarnKey::Two(WarnKind::SubmeshRange, 42, 2)), 4);
    assert_eq!(record(WarnKey::Two(WarnKind::SubmeshRange, 42, 1)), 4);

    // Named keys deduplicate by interned PropName.
    let shader = PropName::intern("Test/WarnShader");
    assert_eq!(
        record(WarnKey::Named(WarnKind::ShaderPassError, 0, shader)),
        5
    );
    assert_eq!(
        record(WarnKey::Named(WarnKind::ShaderPassError, 0, shader)),
        5
    );
    assert_eq!(
        record(WarnKey::Named(WarnKind::ShaderPassMissing, 0, shader)),
        6
    );
}

#[test]
fn keyword_set_scratch_lookup_is_order_independent_and_reuses_ids() {
    let mut keywords: Vec<PropName> = Vec::new();
    let mut scratch: Vec<PropName> = Vec::new();
    let mut sets: rustc_hash::FxHashMap<Vec<PropName>, u32> = Default::default();
    let mut apply = |name: PropName, on: bool| -> u32 {
        let present = keywords.iter().position(|k| *k == name);
        match (present, on) {
            (None, true) => keywords.push(name),
            (Some(i), false) => {
                keywords.remove(i);
            }
            _ => {}
        }
        scratch.clear();
        scratch.extend_from_slice(&keywords);
        scratch.sort_unstable();
        if let Some(&id) = sets.get(scratch.as_slice()) {
            id
        } else {
            let next = sets.len() as u32 + 1;
            sets.insert(scratch.clone(), next);
            next
        }
    };

    let a = PropName::intern("_KW_A");
    let b = PropName::intern("_KW_B");
    let id_a = apply(a, true);
    let id_ab = apply(b, true);
    let id_b = apply(a, false);
    let id_ba = apply(a, true);
    assert_eq!(id_ab, id_ba, "A+B and B+A must resolve to the same set id");
    assert_ne!(id_a, id_b);
    assert_ne!(id_a, id_ab);
    assert_eq!(sets.len(), 3);
}

#[test]
fn async_shader_queue_dedup_placeholder_ready_swap_blit_sync_and_shutdown() {
    let _gpu_lock = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::PRIMARY,
        ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
    });
    let Ok(adapter) =
        crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            ..Default::default()
        }))
    else {
        return;
    };
    let Ok((device, queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
    else {
        return;
    };
    let tmp_dir =
        std::env::temp_dir().join(format!("unbound-async-shader-test-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&tmp_dir);
    std::fs::create_dir_all(&tmp_dir).unwrap();
    let write_solid_shader = |file: &str, name: &str, rgba: &str| {
        std::fs::write(
            tmp_dir.join(file),
            format!(
                r#"Shader "{name}" {{
SubShader {{
    Pass {{
        Cull Off
        ZTest Always
        ZWrite Off
        HLSLPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        struct appdata {{ float4 vertex : POSITION; }};
        struct v2f {{ float4 pos : SV_POSITION; }};
        v2f vert(appdata v) {{ v2f o; o.pos = v.vertex; return o; }}
        float4 frag(v2f i) : SV_Target {{ return float4({rgba}); }}
        ENDHLSL
    }}
}}
}}"#
            ),
        )
        .unwrap();
    };
    write_solid_shader("Red.shader", "Tests/AsyncRed", "1, 0, 0, 1");
    write_solid_shader("Green.shader", "Tests/AsyncGreen", "0, 1, 0, 1");
    write_solid_shader("Blue.shader", "Tests/AsyncBlue", "0, 0, 1, 1");
    write_solid_shader("Yellow.shader", "Tests/AsyncYellow", "1, 1, 0, 1");
    std::fs::write(
        tmp_dir.join("ProceduralBlit.shader"),
        r#"Shader "Tests/AsyncProceduralBlit" {
    SubShader {
        Pass {
            Cull Off
            ZTest Always
            ZWrite Off
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            struct v2f { float4 pos : SV_POSITION; };
            v2f vert(uint vid : SV_VertexID) {
                v2f o;
                float2 p = float2((vid == 1) ? 3.0 : -1.0, (vid == 2) ? 3.0 : -1.0);
                o.pos = float4(p, 0.0, 1.0);
                return o;
            }
            float4 frag(v2f i) : SV_Target { return float4(1, 0, 1, 1); }
            ENDHLSL
        }
    }
}"#,
    )
    .unwrap();

    let shader_settings = unbound_shaders::Settings {
        unity_version: 6000071,
        device: unbound_compat::GraphicsDevice::Vulkan,
        ..Default::default()
    };
    let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[tmp_dir.clone()]));
    let async_toggle = Arc::new(std::sync::atomic::AtomicBool::new(false));
    let mut compiled = compiled::CompiledPrograms::new(Some(shader_settings.clone()));
    compiled.set_async_enabled_override(Some(Arc::clone(&async_toggle)));
    compiled.set_async_test_delay_ms(80);
    let presented = Arc::new(Mutex::new(None));
    let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
    let mut renderer = UnityRenderer::new(
        adapter,
        device.clone(),
        queue,
        resolver,
        compiled,
        presented,
        conventions,
        false,
        None,
    );

    let mesh_h = 9501u64;
    let proc_mesh_h = 9502u64;
    let mat_red = 9511u64;
    let mat_green = 9512u64;
    let mat_blue = 9513u64;
    let mat_yellow = 9514u64;
    let mat_proc = 9515u64;
    let v3 = |x, y, z| crate::protocol::Vector3 { x, y, z };
    // Fullscreen clip-space triangle covering [-1, 1] x [-1, 1].
    renderer.apply(Upload::UploadMesh(
        mesh_h,
        owned::Mesh {
            positions: vec![v3(-1.0, -1.0, 0.0), v3(3.0, -1.0, 0.0), v3(-1.0, 3.0, 0.0)],
            normals: Vec::new(),
            tangents: Vec::new(),
            colors: Vec::new(),
            uv: Default::default(),
            indices: vec![0, 1, 2],
            submeshes: vec![crate::protocol::SubMeshPacket {
                index_start: 0,
                index_count: 3,
                topology: 0,
                base_vertex: 0,
            }],
        },
    ));
    // Procedural 3-vertex stand-in mesh (all zero positions), matching ProceduralMeshes.Get.
    renderer.apply(Upload::UploadMesh(
        proc_mesh_h,
        owned::Mesh {
            positions: vec![v3(0.0, 0.0, 0.0); 3],
            normals: Vec::new(),
            tangents: Vec::new(),
            colors: Vec::new(),
            uv: Default::default(),
            indices: vec![0, 1, 2],
            submeshes: vec![crate::protocol::SubMeshPacket {
                index_start: 0,
                index_count: 3,
                topology: 0,
                base_vertex: 0,
            }],
        },
    ));
    for (h, name) in [
        (mat_red, "Tests/AsyncRed"),
        (mat_green, "Tests/AsyncGreen"),
        (mat_blue, "Tests/AsyncBlue"),
        (mat_yellow, "Tests/AsyncYellow"),
        (mat_proc, "Tests/AsyncProceduralBlit"),
    ] {
        renderer.apply(Upload::UpdateMaterial(
            h,
            owned::Material {
                shader: name.into(),
                ..Default::default()
            },
        ));
    }

    let draw_cmd = |material: u64, pass: i32| {
        Command::Draw(commands::Draw {
            mesh: mesh_h,
            submesh: 0,
            material,
            pass,
            model: IDENTITY,
            color: [1.0; 4],
            tint: commands::DrawTint::None,
            main_texture: 0,
            clip: None,
            flip_winding: false,
            raw_winding: false,
            properties: commands::ArenaRange::EMPTY,
        })
    };
    let render_frame = |r: &mut UnityRenderer, cmds: Vec<Command>| -> [u8; 4] {
        let mut batch = Vec::with_capacity(cmds.len() + 5);
        batch.push(Command::BeginFrame {
            screen_width: 8,
            screen_height: 8,
            color_space: 0,
            fixed_game_view: false,
        });
        batch.push(Command::SetTarget {
            color: 0,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: commands::ArenaRange::EMPTY,
        });
        batch.push(Command::Clear {
            flags: 1 | 2,
            color: [0.0, 0.0, 0.0, 1.0],
            depth: 1.0,
            stencil: 0,
        });
        batch.push(Command::Camera {
            view: IDENTITY,
            projection: IDENTITY,
            clip_planes: Some([0.1, 100.0]),
            flags: 0,
        });
        batch.extend(cmds);
        batch.push(Command::EndFrame);
        r.execute(batch.into());
        let px = r
            .read_pixels(0, [4, 4, 1, 1], false)
            .expect("read back center pixel");
        [px[0], px[1], px[2], px[3]]
    };

    // Control 1: Synchronous mode (`async_enabled == false`) compiles and renders real red
    // immediately on Frame 1 with zero in-flight background jobs.
    let red_px = render_frame(&mut renderer, vec![draw_cmd(mat_red, -1)]);
    assert_eq!(
        red_px,
        [255, 0, 0, 255],
        "sync mode must render real red on frame 1"
    );
    assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);

    // Test 2: Async mode (`async_enabled == true`) deduplicates repeated draws of an
    // uncompiled shader and renders the solid cyan (#00FFFF) placeholder on Frame 1.
    async_toggle.store(true, std::sync::atomic::Ordering::Release);
    let cyan_px = render_frame(
        &mut renderer,
        vec![draw_cmd(mat_green, -1), draw_cmd(mat_green, -1)],
    );
    assert_eq!(
        cyan_px,
        [0, 255, 255, 255],
        "async mode must render cyan placeholder while compiling"
    );
    assert_eq!(
        renderer.shaders.compiled.in_flight_async_count(),
        1,
        "identical variant draws must deduplicate to a single background job"
    );

    // Wait for the background worker to complete, then verify Frame 2 seamlessly swaps
    // from cyan placeholder to the real compiled green shader.
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
    while renderer.shaders.compiled.in_flight_async_count() > 0
        && std::time::Instant::now() < deadline
    {
        renderer.shaders.compiled.drain_async_completions();
        std::thread::sleep(std::time::Duration::from_millis(5));
    }
    assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);
    let green_px = render_frame(&mut renderer, vec![draw_cmd(mat_green, -1)]);
    assert_eq!(
        green_px,
        [0, 255, 0, 255],
        "frame after completion must swap seamlessly to real green shader"
    );
    assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);

    // Test 2b: Worker-thread PSO path (`PipelineLookup::Pending -> PipelineReady`) on an
    // already-compiled variant with a new target format, plus canonical-variant deduplication
    // merging prebuilt pipelines when a different raw keyword set resolves to the same variant.
    let green_program = renderer
        .resources
        .materials
        .get(&mat_green)
        .unwrap()
        .resolved
        .passes[0]
        .program
        .clone();
    let main_layout = renderer.shaders.pipelines.texture_layout.clone();
    let green_id = match renderer.shaders.compiled.variant_async(
        &device,
        "Tests/AsyncGreen",
        &green_program,
        &[],
        false,
        &main_layout,
        &[],
        None,
    ) {
        crate::async_shader::VariantLookup::Ready(id) => id,
        other => panic!("expected Tests/AsyncGreen to be ready, got {other:?}"),
    };
    if !renderer.gpu.is_gles {
        let alt_pk = PipelineKey {
            state: Default::default(),
            topology: resources::Topology::Triangles,
            strip_index: None,
            format: Some(wgpu::TextureFormat::Rgba16Float),
            depth: None,
            samples: 1,
            depth_bias: [0, 0],
            extra: [None; 7],
            packed: [wgpu::MetalPackedFormat::None; 8],
        };
        assert!(
            matches!(
                renderer
                    .shaders
                    .compiled
                    .pipeline_async(&device, green_id, alt_pk),
                crate::async_shader::PipelineLookup::Pending
            ),
            "new PipelineKey on non-GL backend must compile asynchronously on worker thread"
        );
        assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 1);
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
        while renderer.shaders.compiled.in_flight_async_count() > 0
            && std::time::Instant::now() < deadline
        {
            renderer.shaders.compiled.drain_async_completions();
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);
        assert!(
            matches!(
                renderer
                    .shaders
                    .compiled
                    .pipeline_async(&device, green_id, alt_pk),
                crate::async_shader::PipelineLookup::Ready(_)
            ),
            "drained async pipeline must hit cache immediately"
        );

        // Canonical variant collision: an unused global keyword resolves to the same canonical
        // variant ID and must merge its worker-prebuilt pipeline into the existing ProgramGpu.
        let mut canonical_pk = alt_pk;
        canonical_pk.format = Some(wgpu::TextureFormat::Bgra8Unorm);
        let extra_kw = vec!["UNUSED_GLOBAL_KW".to_string()];
        assert_eq!(
            renderer.shaders.compiled.variant_async(
                &device,
                "Tests/AsyncGreen",
                &green_program,
                &extra_kw,
                false,
                &main_layout,
                &[],
                Some(canonical_pk),
            ),
            crate::async_shader::VariantLookup::Pending
        );
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
        while renderer.shaders.compiled.in_flight_async_count() > 0
            && std::time::Instant::now() < deadline
        {
            renderer.shaders.compiled.drain_async_completions();
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        assert_eq!(
            renderer.shaders.compiled.variant_async(
                &device,
                "Tests/AsyncGreen",
                &green_program,
                &extra_kw,
                false,
                &main_layout,
                &[],
                None,
            ),
            crate::async_shader::VariantLookup::Ready(green_id),
            "canonical variant hit must reuse existing program ID"
        );
        assert!(
            matches!(
                renderer
                    .shaders
                    .compiled
                    .pipeline_async(&device, green_id, canonical_pk),
                crate::async_shader::PipelineLookup::Ready(_)
            ),
            "prebuilt pipeline from canonical collision must be merged into existing ProgramGpu"
        );
        assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);
    }

    // Test 2c: OpenGL Core cyan placeholder clip-space transform control.
    let gl_placeholder = crate::async_shader::cyan_placeholder_compiled(false);
    let z01_placeholder = crate::async_shader::cyan_placeholder_compiled(true);
    assert!(
        gl_placeholder.vertex.contains("-clip.y")
            && gl_placeholder
                .vertex
                .contains("clip.z * 0.5 + clip.w * 0.5"),
        "OpenGL Core cyan placeholder must apply OpenGL-to-wgpu clip-space transform"
    );
    assert!(
        !z01_placeholder.vertex.contains("-clip.y"),
        "0..1 clip-space cyan placeholder must not apply OpenGL Y-flip"
    );
    let gl_placeholder_id =
        renderer
            .shaders
            .compiled
            .cyan_placeholder(&device, &main_layout, false);
    assert_ne!(
        gl_placeholder_id,
        renderer
            .shaders
            .compiled
            .cyan_placeholder(&device, &main_layout, true)
    );

    // Test 3: Synchronous boundary control — Graphics.Blit (`pass == -4`) compiles
    // synchronously even while async mode is ON so offscreen/blit targets never capture cyan.
    let blue_px = render_frame(&mut renderer, vec![draw_cmd(mat_blue, -4)]);
    assert_eq!(
        blue_px,
        [0, 0, 255, 255],
        "blit draws (pass == -4) must compile synchronously even when async mode is enabled"
    );
    assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);

    // Test 3b: Synchronous boundary control — Procedural fullscreen triangle blits
    // (all-zero 3-vertex stand-in mesh, explicit pass >= 0, identity model, like URP Blitter
    // DrawTriangle / UberPost / FinalBlit) must compile synchronously inside a screen frame
    // so post-processing never drops to a degenerate zero-area placeholder triangle.
    let proc_px = render_frame(
        &mut renderer,
        vec![Command::Draw(commands::Draw {
            mesh: proc_mesh_h,
            submesh: 0,
            material: mat_proc,
            pass: 0,
            model: IDENTITY,
            color: [1.0; 4],
            tint: commands::DrawTint::None,
            main_texture: 0,
            clip: None,
            flip_winding: false,
            raw_winding: false,
            properties: commands::ArenaRange::EMPTY,
        })],
    );
    assert_eq!(
        proc_px,
        [255, 0, 255, 255],
        "procedural fullscreen triangle blits must compile synchronously even in async mode"
    );
    assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);

    // Test 3c: Synchronous boundary control — Standalone offscreen batches outside
    // `BeginFrame..EndFrame` (such as Editor `CaptureScreenshotPng` / `Camera.Render` ->
    // `ReadPixels`) must compile synchronously even when async mode is ON so one-shot
    // captures targeting a fresh RT format never read back cyan placeholders.
    let offscreen_rt = 9520u64;
    renderer.apply(Upload::UploadTexture(
        offscreen_rt,
        owned::Texture {
            width: 8,
            height: 8,
            render_target: true,
            samples: 1,
            ..Default::default()
        },
    ));
    renderer.execute(
        vec![
            Command::SetTarget {
                color: offscreen_rt,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: 1,
                color: [0.0, 0.0, 0.0, 0.0],
                depth: 1.0,
                stencil: 0,
            },
            Command::Camera {
                view: IDENTITY,
                projection: IDENTITY,
                clip_planes: Some([0.1, 100.0]),
                flags: 0,
            },
            draw_cmd(mat_yellow, -1),
        ]
        .into(),
    );
    let offscreen_px = renderer
        .read_pixels(offscreen_rt, [4, 4, 1, 1], false)
        .expect("read back offscreen pixel");
    assert_eq!(
        [
            offscreen_px[0],
            offscreen_px[1],
            offscreen_px[2],
            offscreen_px[3]
        ],
        [255, 255, 0, 255],
        "standalone offscreen captures outside BeginFrame..EndFrame must compile synchronously"
    );
    assert_eq!(renderer.shaders.compiled.in_flight_async_count(), 0);

    // Test 4: Graceful shutdown — dropping a `CompiledPrograms` with an active background
    // compile job cleanly cancels, joins workers, and releases global pending telemetry.
    let pending_before = crate::async_shader_config::pending_count();
    {
        let shutdown_toggle = Arc::new(std::sync::atomic::AtomicBool::new(true));
        let mut drop_compiled = compiled::CompiledPrograms::new(Some(shader_settings));
        drop_compiled.set_async_enabled_override(Some(shutdown_toggle));
        drop_compiled.set_async_test_delay_ms(120);
        let program = renderer.error_program();
        let main_layout = renderer.shaders.pipelines.texture_layout.clone();
        let res = drop_compiled.variant_async(
            &device,
            "Tests/ShutdownDrop",
            &program,
            &[],
            false,
            &main_layout,
            &[],
            None,
        );
        assert_eq!(res, crate::async_shader::VariantLookup::Pending);
        assert!(crate::async_shader_config::pending_count() >= pending_before + 1);
    }
    assert_eq!(
        crate::async_shader_config::pending_count(),
        pending_before,
        "dropping CompiledPrograms must cleanly release pending telemetry count"
    );

    let _ = std::fs::remove_dir_all(&tmp_dir);
}

#[test]
fn direct_draw_setup_zero_instances_on_srp_fast_path_renders_single_instance() {
    let _gpu_lock = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::PRIMARY,
        ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
    });
    let Ok(adapter) =
        crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            ..Default::default()
        }))
    else {
        return;
    };
    let Ok((device, queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
    else {
        return;
    };
    let tmp_dir = std::env::temp_dir().join(format!(
        "unbound-direct-draw-setup-srp-test-{}",
        std::process::id()
    ));
    let _ = std::fs::remove_dir_all(&tmp_dir);
    std::fs::create_dir_all(&tmp_dir).unwrap();
    std::fs::write(
        tmp_dir.join("SolidRed.shader"),
        r#"Shader "Tests/DirectSetupRed" {
SubShader {
    Pass {
        Cull Off
        ZTest Always
        ZWrite Off
        HLSLPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        struct appdata { float4 vertex : POSITION; };
        struct v2f { float4 pos : SV_POSITION; };
        v2f vert(appdata v) { v2f o; o.pos = v.vertex; return o; }
        float4 frag(v2f i) : SV_Target { return float4(1, 0, 0, 1); }
        ENDHLSL
    }
}
}"#,
    )
    .unwrap();
    std::fs::write(
        tmp_dir.join("SolidBlue.shader"),
        r#"Shader "Tests/DirectSetupBlue" {
SubShader {
    Pass {
        Cull Off
        ZTest Always
        ZWrite Off
        HLSLPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        struct appdata { float4 vertex : POSITION; };
        struct v2f { float4 pos : SV_POSITION; };
        v2f vert(appdata v) { v2f o; o.pos = v.vertex; return o; }
        float4 frag(v2f i) : SV_Target { return float4(0, 0, 1, 1); }
        ENDHLSL
    }
}
}"#,
    )
    .unwrap();

    let shader_settings = unbound_shaders::Settings {
        unity_version: 6000071,
        device: unbound_compat::GraphicsDevice::Vulkan,
        ..Default::default()
    };
    let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[tmp_dir.clone()]));
    let compiled = compiled::CompiledPrograms::new(Some(shader_settings));
    let presented = Arc::new(Mutex::new(None));
    let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
    let mut renderer = UnityRenderer::new(
        adapter,
        device,
        queue,
        resolver,
        compiled,
        presented,
        conventions,
        false,
        None,
    );

    let mesh_h = 9601u64;
    let mat_h = 9602u64;
    let mat_blue_h = 9604u64;
    let rt_h = 9603u64;
    let v3 = |x, y, z| crate::protocol::Vector3 { x, y, z };
    renderer.apply(Upload::UploadMesh(
        mesh_h,
        owned::Mesh {
            positions: vec![v3(-1.0, -1.0, 0.0), v3(3.0, -1.0, 0.0), v3(-1.0, 3.0, 0.0)],
            normals: Vec::new(),
            tangents: Vec::new(),
            colors: Vec::new(),
            uv: Default::default(),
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
        mat_h,
        owned::Material {
            shader: "Tests/DirectSetupRed".into(),
            ..Default::default()
        },
    ));
    renderer.apply(Upload::UpdateMaterial(
        mat_blue_h,
        owned::Material {
            shader: "Tests/DirectSetupBlue".into(),
            ..Default::default()
        },
    ));
    renderer.apply(Upload::UploadTexture(
        rt_h,
        owned::Texture {
            width: 8,
            height: 8,
            render_target: true,
            samples: 1,
            ..Default::default()
        },
    ));
    let draw = Command::Draw(commands::Draw {
        mesh: mesh_h,
        submesh: 0,
        material: mat_h,
        pass: -1,
        model: IDENTITY,
        color: [1.0; 4],
        main_texture: 0,
        clip: None,
        properties: commands::ArenaRange::EMPTY,
        flip_winding: false,
        raw_winding: false,
        tint: commands::DrawTint::None,
    });

    let draw_blue = Command::Draw(commands::Draw {
        mesh: mesh_h,
        submesh: 0,
        material: mat_blue_h,
        pass: -1,
        model: IDENTITY,
        color: [1.0; 4],
        main_texture: 0,
        clip: None,
        properties: commands::ArenaRange::EMPTY,
        flip_winding: false,
        raw_winding: false,
        tint: commands::DrawTint::None,
    });

    // Warm the SRP cache on both materials.
    renderer.execute(
        vec![
            Command::SrpBatching(true),
            Command::SetTarget {
                color: rt_h,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: 1,
                color: [0.0, 0.0, 0.0, 0.0],
                depth: 1.0,
                stencil: 0,
            },
            Command::Camera {
                view: IDENTITY,
                projection: IDENTITY,
                clip_planes: Some([0.1, 100.0]),
                flags: 0,
            },
            draw_blue.clone(),
            draw.clone(),
        ]
        .into(),
    );

    // 1. Direct `DrawSetup { instances: 0, args: 0 }` on the `!open` SRP fast path must draw
    //    1 instance (matching `effective_direct_instances(0, 1) == 1`), not 0.
    renderer.execute(
        vec![
            Command::SetTarget {
                color: rt_h,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: 1,
                color: [0.0, 0.0, 0.0, 0.0],
                depth: 1.0,
                stencil: 0,
            },
            Command::DrawSetup {
                instances: 0,
                args: 0,
                offset: 0,
                indexed: false,
            },
            draw.clone(),
        ]
        .into(),
    );
    let px_not_open = renderer
        .read_pixels(rt_h, [4, 4, 1, 1], false)
        .expect("read back !open pixel");
    assert_eq!(
        &px_not_open[..4],
        &[255, 0, 0, 255],
        "direct DrawSetup(instances=0) on !open SRP fast path must draw 1 instance"
    );

    // 2. Direct `DrawSetup { instances: 0, args: 0 }` on an already-`open` pass (first draw
    //    fills blue with `instances: 2`, second draw overwrites red with `instances: 0` in the
    //    same open pass without an intervening Clear).
    renderer.execute(
        vec![
            Command::SetTarget {
                color: rt_h,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: 1,
                color: [0.0, 0.0, 0.0, 0.0],
                depth: 1.0,
                stencil: 0,
            },
            Command::DrawSetup {
                instances: 2,
                args: 0,
                offset: 0,
                indexed: false,
            },
            draw_blue,
            Command::DrawSetup {
                instances: 0,
                args: 0,
                offset: 0,
                indexed: false,
            },
            draw,
        ]
        .into(),
    );
    let px_open = renderer
        .read_pixels(rt_h, [4, 4, 1, 1], false)
        .expect("read back open pixel");
    assert_eq!(
        &px_open[..4],
        &[255, 0, 0, 255],
        "direct DrawSetup(instances=0) on open SRP fast path must draw 1 instance"
    );

    let _ = std::fs::remove_dir_all(&tmp_dir);
}

#[test]
fn selection_outline_renders_primary_and_child_on_single_sample_and_msaa_and_skips_invalid() {
    let _gpu_lock = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::PRIMARY,
        ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
    });
    let Ok(adapter) =
        crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            compatible_surface: None,
            force_fallback_adapter: false,
            ..Default::default()
        }))
    else {
        return;
    };
    let Ok((device, queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
    else {
        return;
    };
    let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[]));
    let compiled = compiled::CompiledPrograms::new(None);
    let presented = Arc::new(Mutex::new(None));
    let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
    let mut renderer = UnityRenderer::new(
        adapter,
        device,
        queue,
        resolver,
        compiled,
        presented,
        conventions,
        false,
        None,
    );

    let w = 16usize;
    let h = 16usize;
    // Build a 16x16 mask:
    // - Primary (red=255) square at x in 3..=5, y in 6..=8
    // - Child (green=255) square at x in 10..=12, y in 6..=8
    let mut mask_rgba = vec![0u8; w * h * 4];
    for y in 6..=8 {
        for x in 3..=5 {
            let idx = (y * w + x) * 4;
            mask_rgba[idx] = 255;
            mask_rgba[idx + 3] = 255;
        }
        for x in 10..=12 {
            let idx = (y * w + x) * 4;
            mask_rgba[idx + 1] = 255;
            mask_rgba[idx + 3] = 255;
        }
    }

    let mask_h = 9801u64;
    let rt_1x = 9802u64;
    let rt_4x = 9803u64;
    let non_rt_tex = 9804u64;
    renderer.apply(Upload::UploadTexture(
        mask_h,
        owned::Texture {
            width: w as i32,
            height: h as i32,
            mip_count: 1,
            layers: 1,
            data: mask_rgba,
            ..Default::default()
        },
    ));
    renderer.apply(Upload::UploadTexture(
        rt_1x,
        owned::Texture {
            width: w as i32,
            height: h as i32,
            render_target: true,
            samples: 1,
            ..Default::default()
        },
    ));
    renderer.apply(Upload::UploadTexture(
        rt_4x,
        owned::Texture {
            width: w as i32,
            height: h as i32,
            render_target: true,
            samples: 4,
            ..Default::default()
        },
    ));
    // Sampled-only texture lacking RENDER_ATTACHMENT must be safely skipped (no validation panic).
    renderer.apply(Upload::UploadTexture(
        non_rt_tex,
        owned::Texture {
            width: 4,
            height: 4,
            mip_count: 1,
            layers: 1,
            data: vec![0u8; 4 * 4 * 4],
            ..Default::default()
        },
    ));

    let orange = [1.0, 0.42, 0.0, 1.0];
    let blue = [0.2, 0.55, 1.0, 1.0];
    for (label, target) in [("1x", rt_1x), ("4x_msaa", rt_4x)] {
        renderer.execute(
            vec![
                Command::SetTarget {
                    color: target,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Clear {
                    flags: 1,
                    color: [0.0, 0.0, 0.0, 1.0],
                    depth: 1.0,
                    stencil: 0,
                },
                Command::SelectionOutline {
                    target,
                    mask: mask_h,
                    primary_color: orange,
                    child_color: blue,
                    thickness: 1.5,
                },
            ]
            .into(),
        );
        // Read the full 16x16 resolved target and inspect primary outline, primary interior,
        // child outline, and background pixels.
        let pixels = renderer
            .read_pixels(target, [0, 0, w as i32, h as i32], false)
            .expect("read back outline target");
        let px = |x: usize, y: usize| -> [u8; 4] {
            let i = (y * w + x) * 4;
            [pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]]
        };
        // Neighbor of primary square (x=2, y=7) must be orange (high R, medium G, low B).
        let primary_edge = px(2, 7);
        assert!(
            primary_edge[0] > 200 && primary_edge[1] > 70 && primary_edge[2] < 30,
            "{label}: expected orange primary outline at (2,7), got {primary_edge:?}"
        );
        // Interior of primary square (x=4, y=7) must remain untouched black background.
        let primary_inside = px(4, 7);
        assert!(
            primary_inside[0] < 10 && primary_inside[1] < 10 && primary_inside[2] < 10,
            "{label}: expected untouched interior at (4,7), got {primary_inside:?}"
        );
        // Neighbor of child square (x=9, y=7) must be blue (low R, high B).
        let child_edge = px(9, 7);
        assert!(
            child_edge[2] > 200 && child_edge[0] < 80,
            "{label}: expected blue child outline at (9,7), got {child_edge:?}"
        );
        // Far background (x=0, y=0) must remain black.
        let bg = px(0, 0);
        assert!(
            bg[0] < 10 && bg[1] < 10 && bg[2] < 10,
            "{label}: expected black background at (0,0), got {bg:?}"
        );
    }

    // Invalid targets (non-RT texture lacking RENDER_ATTACHMENT, or MSAA texture used as mask)
    // must be ignored cleanly without wgpu validation errors.
    renderer.execute(
        vec![
            Command::SelectionOutline {
                target: non_rt_tex,
                mask: mask_h,
                primary_color: orange,
                child_color: blue,
                thickness: 2.0,
            },
            Command::SelectionOutline {
                target: rt_1x,
                mask: rt_4x,
                primary_color: orange,
                child_color: blue,
                thickness: 2.0,
            },
        ]
        .into(),
    );
}

#[test]
fn prepacked_mesh_in_place_direct_staging_handles_updates_and_budget_fallback() {
    let _gpu_lock = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::PRIMARY,
        ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
    });
    let Ok(adapter) =
        crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            ..Default::default()
        }))
    else {
        return;
    };
    let Ok((device, queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
    else {
        return;
    };
    let tmp_dir = std::env::temp_dir().join(format!(
        "unbound-prepacked-direct-stage-test-{}",
        std::process::id()
    ));
    let _ = std::fs::remove_dir_all(&tmp_dir);
    std::fs::create_dir_all(&tmp_dir).unwrap();
    std::fs::write(
        tmp_dir.join("VertexColor.shader"),
        r#"Shader "Tests/PrepackedVertexColor" {
SubShader {
    Pass {
        Cull Off
        ZTest Always
        ZWrite Off
        HLSLPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        struct appdata { float4 vertex : POSITION; float4 color : COLOR; };
        struct v2f { float4 pos : SV_POSITION; float4 color : COLOR; };
        v2f vert(appdata v) { v2f o; o.pos = v.vertex; o.color = v.color; return o; }
        float4 frag(v2f i) : SV_Target { return i.color; }
        ENDHLSL
    }
}
}"#,
    )
    .unwrap();

    let shader_settings = unbound_shaders::Settings {
        unity_version: 6000071,
        device: unbound_compat::GraphicsDevice::Vulkan,
        ..Default::default()
    };
    let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[tmp_dir.clone()]));
    let compiled = compiled::CompiledPrograms::new(Some(shader_settings));
    let presented = Arc::new(Mutex::new(None));
    let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
    let mut renderer = UnityRenderer::new(
        adapter,
        device,
        queue,
        resolver,
        compiled,
        presented,
        conventions,
        false,
        None,
    );

    let mesh_h = 9701u64;
    let mat_h = 9702u64;
    let rt_h = 9703u64;

    let make_tri = |rgba: [u8; 4]| {
        let positions = [[-1.0f32, -1.0, 0.0], [3.0, -1.0, 0.0], [-1.0, 3.0, 0.0]];
        let colors = [rgba; 3];
        let indices = [0i32, 1, 2];
        owned::pack_particle_mesh_soa(&positions, &[], &[], &colors, [&[]; 8], &indices, 3)
    };

    renderer.apply(Upload::UpdateMaterial(
        mat_h,
        owned::Material {
            shader: "Tests/PrepackedVertexColor".into(),
            ..Default::default()
        },
    ));
    renderer.apply(Upload::UploadTexture(
        rt_h,
        owned::Texture {
            width: 8,
            height: 8,
            render_target: true,
            samples: 1,
            ..Default::default()
        },
    ));

    // 1. Initial upload creates GpuMesh buffers.
    renderer.apply(Upload::UploadMeshPrepacked(
        mesh_h,
        make_tri([255, 0, 0, 255]),
    ));
    let (v_buf_initial, i_buf_initial) = {
        let m = renderer.resources.meshes.get(&mesh_h).expect("mesh exists");
        (m.vertex.clone(), m.index.clone())
    };

    // 2. Steady-state in-place batch update twice to the SAME handle: must reuse existing GPU
    //    buffers, track targets in `pre_stage_direct_targets`, and draw the LAST color (green).
    renderer.apply(Upload::UploadMeshPrepackedBatch(vec![
        (mesh_h, make_tri([0, 0, 255, 255])),
        (mesh_h, make_tri([0, 255, 0, 255])),
    ]));
    {
        let m = renderer.resources.meshes.get(&mesh_h).expect("mesh exists");
        assert_eq!(
            m.vertex, v_buf_initial,
            "steady-state direct update must reuse vertex buffer"
        );
        assert_eq!(
            m.index, i_buf_initial,
            "steady-state direct update must reuse index buffer"
        );
        assert!(
            renderer
                .batch
                .pre_stage_direct_targets
                .contains(&v_buf_initial),
            "in-place direct staging must track vertex buffer target"
        );
    }

    let draw_and_read = |renderer: &mut UnityRenderer| -> [u8; 4] {
        renderer.execute(
            vec![
                Command::SetTarget {
                    color: rt_h,
                    depth: 0,
                    mip: 0,
                    slice: 0,
                    extra: commands::ArenaRange::EMPTY,
                },
                Command::Clear {
                    flags: 1,
                    color: [0.0, 0.0, 0.0, 0.0],
                    depth: 1.0,
                    stencil: 0,
                },
                Command::Camera {
                    view: IDENTITY,
                    projection: IDENTITY,
                    clip_planes: Some([0.1, 100.0]),
                    flags: 0,
                },
                Command::Draw(commands::Draw {
                    mesh: mesh_h,
                    submesh: 0,
                    material: mat_h,
                    pass: -1,
                    model: IDENTITY,
                    color: [1.0; 4],
                    main_texture: 0,
                    clip: None,
                    properties: commands::ArenaRange::EMPTY,
                    flip_winding: false,
                    raw_winding: false,
                    tint: commands::DrawTint::None,
                }),
            ]
            .into(),
        );
        let px = renderer
            .read_pixels(rt_h, [4, 4, 1, 1], false)
            .expect("read back pixel");
        [px[0], px[1], px[2], px[3]]
    };

    assert_eq!(
        draw_and_read(&mut renderer),
        [0, 255, 0, 255],
        "repeated in-place direct update to the same mesh handle must render the latest payload"
    );
    assert!(
        renderer.batch.pre_stage_direct_targets.is_empty(),
        "execute must clear pre_stage_direct_targets"
    );

    // 3. Staging-budget exhaustion fallback: push staged byte accounting to MAX_STAGING_BATCH_BYTES
    //    so direct in-place staging declines and falls back cleanly to queue write_buffer.
    renderer.batch.pre_stage_direct_bytes = super::uploads::MAX_STAGING_BATCH_BYTES;
    renderer.apply(Upload::UploadMeshPrepacked(
        mesh_h,
        make_tri([0, 0, 255, 255]),
    ));
    renderer.batch.pre_stage_direct_bytes = 0;
    assert_eq!(
        draw_and_read(&mut renderer),
        [0, 0, 255, 255],
        "staging-budget fallback must still upload and render the updated mesh"
    );

    let _ = std::fs::remove_dir_all(&tmp_dir);
}

#[test]
fn detached_mid_frame_mesh_reupload_and_builtin_material_cache_render_both_draws_in_one_submit() {
    let _gpu = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::PRIMARY,
        ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
    });
    let Ok(adapter) =
        crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            ..Default::default()
        }))
    else {
        return;
    };
    let Ok((device, queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
    else {
        return;
    };
    let tmp_dir =
        std::env::temp_dir().join(format!("unbound-detached-mesh-test-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&tmp_dir);
    std::fs::create_dir_all(&tmp_dir).unwrap();
    struct DirGuard(std::path::PathBuf);
    impl Drop for DirGuard {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }
    let _guard = DirGuard(tmp_dir.clone());
    std::fs::write(
        tmp_dir.join("VCol.shader"),
        r#"
Shader "Tests/DetachedVCol" {
SubShader {
    Pass {
        Cull Off
        ZTest Always
        ZWrite Off
        HLSLPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        struct appdata { float4 vertex : POSITION; float4 color : COLOR; };
        struct v2f { float4 pos : SV_POSITION; float4 color : COLOR; };
        v2f vert(appdata v) { v2f o; o.pos = v.vertex; o.color = v.color; return o; }
        float4 frag(v2f i) : SV_Target { return i.color; }
        ENDHLSL
    }
}
}
"#,
    )
    .unwrap();
    let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[tmp_dir]));
    let compiled = compiled::CompiledPrograms::new(Some(unbound_shaders::Settings {
        unity_version: 600000,
        device: unbound_compat::GraphicsDevice::Vulkan,
        ..Default::default()
    }));
    let presented = Arc::new(Mutex::new(None));
    let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
    let mut renderer = UnityRenderer::new(
        adapter,
        device,
        queue,
        resolver,
        compiled,
        presented,
        conventions,
        true,
        None,
    );

    let rt_h = 9101u64;
    let mesh_h = 9102u64;
    let mat_h = 9103u64;
    let make_rect = |x0: f32, y0: f32, x1: f32, y1: f32, color: [f32; 4]| {
        use crate::protocol::{SubMeshPacket, Vector3, Vector4};
        let c = Vector4 {
            x: color[0],
            y: color[1],
            z: color[2],
            w: color[3],
        };
        owned::Mesh {
            positions: vec![
                Vector3 {
                    x: x0,
                    y: y0,
                    z: 0.5,
                },
                Vector3 {
                    x: x1,
                    y: y0,
                    z: 0.5,
                },
                Vector3 {
                    x: x1,
                    y: y1,
                    z: 0.5,
                },
                Vector3 {
                    x: x0,
                    y: y1,
                    z: 0.5,
                },
            ],
            normals: vec![],
            tangents: vec![],
            colors: vec![c, c, c, c],
            uv: Default::default(),
            indices: vec![0, 1, 2, 0, 2, 3],
            submeshes: vec![SubMeshPacket {
                index_start: 0,
                index_count: 6,
                base_vertex: 0,
                topology: 0,
            }],
        }
    };

    renderer.apply(Upload::UploadTexture(
        rt_h,
        owned::Texture {
            width: 16,
            height: 16,
            render_target: true,
            samples: 1,
            ..Default::default()
        },
    ));
    renderer.apply(Upload::UpdateMaterial(
        mat_h,
        owned::Material {
            shader: "Tests/DetachedVCol".into(),
            ..Default::default()
        },
    ));
    // Left half red.
    renderer.apply(Upload::UploadMesh(
        mesh_h,
        make_rect(-1.0, -1.0, 0.0, 1.0, [1.0, 0.0, 0.0, 1.0]),
    ));
    renderer.flush_deferred();

    let draw_cmd = Command::Draw(commands::Draw {
        mesh: mesh_h,
        submesh: 0,
        material: mat_h,
        pass: 0,
        model: IDENTITY,
        color: [1.0; 4],
        main_texture: 0,
        clip: None,
        properties: commands::ArenaRange::EMPTY,
        flip_winding: false,
        raw_winding: false,
        tint: commands::DrawTint::None,
    });

    let submits_before = renderer.submit_count();
    // Explicitly test with SrpBatching(false) (Built-in RP default).
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 0,
                fixed_game_view: false,
            },
            Command::SrpBatching(false),
            Command::SetTarget {
                color: rt_h,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: 1,
                color: [0.0, 0.0, 0.0, 1.0],
                depth: 1.0,
                stencil: 0,
            },
            draw_cmd.clone(),
        ]
        .into(),
    );
    assert_eq!(renderer.submit_count(), submits_before);
    // Built-in RP draw (SrpBatching(false)) must populate per-material srp_cache.
    assert!(
        renderer
            .resources
            .materials
            .get(&mat_h)
            .and_then(|m| m.srp_cache[0].as_deref())
            .is_some(),
        "Built-in RP draw with SrpBatching(false) must populate per-material cache"
    );

    // Mid-frame UploadMesh re-upload to bottom-right green: ZERO mid-frame flush.
    renderer.apply(Upload::UploadMesh(
        mesh_h,
        make_rect(0.0, -1.0, 1.0, 0.0, [0.0, 1.0, 0.0, 1.0]),
    ));
    assert_eq!(renderer.submit_count(), submits_before);
    renderer.execute(vec![draw_cmd.clone()].into());
    assert_eq!(renderer.submit_count(), submits_before);

    // Mid-frame UploadMeshDeformed moves the same green vertex colors to top-right: ZERO flush.
    use crate::protocol::Vector3;
    renderer.apply(Upload::UploadMeshDeformed {
        handle: mesh_h,
        positions: vec![
            Vector3 {
                x: 0.0,
                y: 0.0,
                z: 0.5,
            },
            Vector3 {
                x: 1.0,
                y: 0.0,
                z: 0.5,
            },
            Vector3 {
                x: 1.0,
                y: 1.0,
                z: 0.5,
            },
            Vector3 {
                x: 0.0,
                y: 1.0,
                z: 0.5,
            },
        ],
        normals: vec![],
        tangents: vec![],
    });
    assert_eq!(renderer.submit_count(), submits_before);
    renderer.execute(vec![draw_cmd, Command::EndFrame].into());
    assert_eq!(
        renderer.submit_count(),
        submits_before + 1,
        "all 3 draws across UploadMesh + UploadMeshDeformed must coalesce into 1 submission"
    );
    assert!(
        !renderer.resources.mesh_buffer_pool.is_empty(),
        "retired mesh buffers must recycle into mesh_buffer_pool after submit"
    );

    let left_px = renderer.read_pixels(rt_h, [3, 8, 1, 1], false).unwrap();
    let bot_right_px = renderer.read_pixels(rt_h, [12, 3, 1, 1], false).unwrap();
    let top_right_px = renderer.read_pixels(rt_h, [12, 12, 1, 1], false).unwrap();
    assert_eq!(
        left_px,
        vec![255, 0, 0, 255],
        "first draw must keep original red geometry"
    );
    assert_eq!(
        bot_right_px,
        vec![0, 255, 0, 255],
        "second draw must render detached green geometry"
    );
    assert_eq!(
        top_right_px,
        vec![0, 255, 0, 255],
        "deformed draw must preserve static green vertex colors"
    );
}

#[test]
fn detached_mesh_controls_chained_deform_prepacked_skipped_pool_and_builtin_overrides() {
    let _gpu = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::PRIMARY,
        ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
    });
    let Ok(adapter) =
        crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            ..Default::default()
        }))
    else {
        return;
    };
    let Ok((device, queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
    else {
        return;
    };
    let tmp_dir =
        std::env::temp_dir().join(format!("unbound-detached-ctrl-test-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&tmp_dir);
    std::fs::create_dir_all(&tmp_dir).unwrap();
    struct DirGuard(std::path::PathBuf);
    impl Drop for DirGuard {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }
    let _guard = DirGuard(tmp_dir.clone());
    // Shader multiplies vertex color by `_Color` so we verify both static vertex-color
    // preservation across detached/chained/prepacked uploads AND per-draw Built-in RP
    // `MaterialPropertyBlock` `_Color` overrides on `srp_cache` hits.
    std::fs::write(
        tmp_dir.join("DetachedMeshControls.shader"),
        r#"
Shader "Tests/DetachedMeshControls" {
Properties {
    _Color ("Color", Color) = (1, 1, 1, 1)
}
SubShader {
    Pass {
        Cull Off
        ZWrite Off
        ZTest Always
        HLSLPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        float4 _Color;
        struct a2v { float4 vertex : POSITION; float4 color : COLOR; };
        struct v2f { float4 pos : SV_POSITION; float4 col : COLOR; };
        v2f vert(a2v v) {
            v2f o;
            o.pos = float4(v.vertex.xy, 0.5, 1.0);
            o.col = v.color * _Color;
            return o;
        }
        float4 frag(v2f i) : SV_Target { return i.col; }
        ENDHLSL
    }
}
}
"#,
    )
    .unwrap();
    let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[tmp_dir]));
    let compiled = compiled::CompiledPrograms::new(Some(unbound_shaders::Settings {
        unity_version: 600000,
        device: unbound_compat::GraphicsDevice::Vulkan,
        ..Default::default()
    }));
    let presented = Arc::new(Mutex::new(None));
    let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
    let mut renderer = UnityRenderer::new(
        adapter,
        device,
        queue,
        resolver,
        compiled,
        presented,
        conventions,
        true,
        None,
    );

    let rt_h = 9201u64;
    let mat_h = 9202u64;
    let mesh_chain = 9203u64;
    let mesh_prepacked = 9204u64;
    let mesh_skipped = 9205u64;

    renderer.apply(Upload::UploadTexture(
        rt_h,
        owned::Texture {
            width: 16,
            height: 16,
            render_target: true,
            samples: 1,
            ..Default::default()
        },
    ));
    renderer.apply(Upload::UpdateMaterial(
        mat_h,
        owned::Material {
            shader: "Tests/DetachedMeshControls".into(),
            properties: vec![(
                PropName::from("_Color"),
                owned::PropertyValue::Vector([1.0, 1.0, 1.0, 1.0]),
            )],
            ..Default::default()
        },
    ));

    let make_rect = |x0: f32, y0: f32, x1: f32, y1: f32, color: [f32; 4]| {
        use crate::protocol::{SubMeshPacket, Vector3, Vector4};
        let c = Vector4 {
            x: color[0],
            y: color[1],
            z: color[2],
            w: color[3],
        };
        owned::Mesh {
            positions: vec![
                Vector3 {
                    x: x0,
                    y: y0,
                    z: 0.5,
                },
                Vector3 {
                    x: x1,
                    y: y0,
                    z: 0.5,
                },
                Vector3 {
                    x: x1,
                    y: y1,
                    z: 0.5,
                },
                Vector3 {
                    x: x0,
                    y: y1,
                    z: 0.5,
                },
            ],
            normals: vec![],
            tangents: vec![],
            uv: Default::default(),
            colors: vec![c, c, c, c],
            indices: vec![0, 1, 2, 0, 2, 3],
            submeshes: vec![SubMeshPacket {
                index_start: 0,
                index_count: 6,
                topology: 0,
                base_vertex: 0,
            }],
        }
    };
    let make_prepacked = |mesh: &owned::Mesh| {
        let sections = resources::VertexSections::of(mesh.positions.len() as u32);
        let mut vertex_bytes = vec![0u8; sections.total_bytes as usize];
        resources::write_mesh_soa_into(mesh, sections, &mut vertex_bytes);
        owned::PrepackedMesh {
            vertex_bytes,
            sections,
            extra_vertices: None,
            indices: mesh.indices.clone(),
            index_count: mesh.indices.len() as u32,
            all_positions_zero: false,
        }
    };
    let rect_pos = |x0: f32, y0: f32, x1: f32, y1: f32| {
        use crate::protocol::Vector3;
        vec![
            Vector3 {
                x: x0,
                y: y0,
                z: 0.5,
            },
            Vector3 {
                x: x1,
                y: y0,
                z: 0.5,
            },
            Vector3 {
                x: x1,
                y: y1,
                z: 0.5,
            },
            Vector3 {
                x: x0,
                y: y1,
                z: 0.5,
            },
        ]
    };
    let draw_mesh = |mesh: u64, properties: commands::ArenaRange| {
        Command::Draw(commands::Draw {
            mesh,
            submesh: 0,
            material: mat_h,
            pass: 0,
            model: IDENTITY,
            color: [1.0; 4],
            main_texture: 0,
            clip: None,
            properties,
            flip_winding: false,
            raw_winding: false,
            tint: commands::DrawTint::None,
        })
    };

    // Initial mesh uploads before Frame 1.
    renderer.apply(Upload::UploadMesh(
        mesh_chain,
        make_rect(-1.0, -1.0, -0.5, 0.0, [1.0, 0.0, 0.0, 1.0]),
    ));
    renderer.apply(Upload::UploadMesh(
        mesh_prepacked,
        make_rect(-1.0, 0.0, -0.5, 1.0, [1.0, 0.0, 0.0, 1.0]),
    ));
    renderer.apply(Upload::UploadMesh(
        mesh_skipped,
        make_rect(0.0, 0.0, 0.5, 1.0, [1.0, 0.0, 0.0, 1.0]),
    ));
    renderer.flush_deferred();

    // --- Frame 1: Control 1 (chained deforms B0->B1->B2), Control 2 (Draw->Deform->Prepacked),
    //     Control 3 (Draw->mismatched/empty Deform->UploadMesh) ---
    let submits_before = renderer.submit_count();
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 0,
                fixed_game_view: false,
            },
            Command::SrpBatching(false),
            Command::SetTarget {
                color: rt_h,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: 1,
                color: [0.0, 0.0, 0.0, 1.0],
                depth: 1.0,
                stencil: 0,
            },
            draw_mesh(mesh_chain, commands::ArenaRange::EMPTY),
            draw_mesh(mesh_prepacked, commands::ArenaRange::EMPTY),
            draw_mesh(mesh_skipped, commands::ArenaRange::EMPTY),
        ]
        .into(),
    );

    // Control 1: Chained mid-frame deforms B0 -> B1 -> B2 must preserve static red vertex colors.
    renderer.apply(Upload::UploadMeshDeformed {
        handle: mesh_chain,
        positions: rect_pos(-0.5, -1.0, 0.0, 0.0),
        normals: vec![],
        tangents: vec![],
    });
    renderer.execute(vec![draw_mesh(mesh_chain, commands::ArenaRange::EMPTY)].into());
    renderer.apply(Upload::UploadMeshDeformed {
        handle: mesh_chain,
        positions: rect_pos(0.0, -1.0, 0.5, 0.0),
        normals: vec![],
        tangents: vec![],
    });
    renderer.execute(vec![draw_mesh(mesh_chain, commands::ArenaRange::EMPTY)].into());

    // Control 2 (P1 #1 regression): Draw(B0 red) -> Deform(B0->B1, queues pre_stage_mesh_copies)
    // -> UploadMeshPrepacked(blue into B1 fast-path) -> Draw(B1 blue). Stale B0 red must NOT
    // overwrite B1 blue.
    renderer.apply(Upload::UploadMeshDeformed {
        handle: mesh_prepacked,
        positions: rect_pos(-0.5, 0.0, 0.0, 1.0),
        normals: vec![],
        tangents: vec![],
    });
    let blue_mesh = make_rect(-0.5, 0.0, 0.0, 1.0, [0.0, 0.0, 1.0, 1.0]);
    renderer.apply(Upload::UploadMeshPrepacked(
        mesh_prepacked,
        make_prepacked(&blue_mesh),
    ));
    assert!(
        renderer
            .batch
            .pre_stage_mesh_copies
            .iter()
            .all(|c| c.destination != renderer.resources.meshes[&mesh_prepacked].vertex),
        "UploadMeshPrepacked fast path must prune queued pre_stage_mesh_copies for its vertex buffer"
    );
    renderer.execute(vec![draw_mesh(mesh_prepacked, commands::ArenaRange::EMPTY)].into());

    // Control 3 (P1 #2 regression): Draw(B0 red) -> mismatched & empty UploadMeshDeformed (must
    // NOT drop pending_mesh_handles) -> UploadMesh(green at right half) -> Draw(green).
    renderer.apply(Upload::UploadMeshDeformed {
        handle: mesh_skipped,
        positions: vec![],
        normals: vec![],
        tangents: vec![],
    });
    renderer.apply(Upload::UploadMeshDeformed {
        handle: mesh_skipped,
        positions: vec![
            crate::protocol::Vector3 {
                x: 0.0,
                y: 0.0,
                z: 0.5
            };
            3
        ],
        normals: vec![],
        tangents: vec![],
    });
    assert!(
        renderer.batch.pending_mesh_handles.contains(&mesh_skipped),
        "skipped/empty deform must keep mesh handle in pending_mesh_handles"
    );
    renderer.apply(Upload::UploadMesh(
        mesh_skipped,
        make_rect(0.5, 0.0, 1.0, 1.0, [0.0, 1.0, 0.0, 1.0]),
    ));
    renderer.execute(
        vec![
            draw_mesh(mesh_skipped, commands::ArenaRange::EMPTY),
            Command::EndFrame,
        ]
        .into(),
    );
    assert_eq!(
        renderer.submit_count(),
        submits_before + 1,
        "all Frame 1 draws across chained deforms, prepacked upload, and skipped deform must coalesce into 1 submit"
    );

    // Bottom half in NDC (y = -1..0 -> top-down pixel y = 12): chained deforms B0, B1, B2 all red.
    assert_eq!(
        renderer.read_pixels(rt_h, [2, 12, 1, 1], false).unwrap(),
        vec![255, 0, 0, 255],
        "chained deform draw 1 (B0) must render red"
    );
    assert_eq!(
        renderer.read_pixels(rt_h, [6, 12, 1, 1], false).unwrap(),
        vec![255, 0, 0, 255],
        "chained deform draw 2 (B1) must preserve static red vertex colors"
    );
    assert_eq!(
        renderer.read_pixels(rt_h, [10, 12, 1, 1], false).unwrap(),
        vec![255, 0, 0, 255],
        "chained deform draw 3 (B2) must preserve static red vertex colors via ordered B0->B1->B2 copies"
    );
    // Top half in NDC (y = 0..1 -> top-down pixel y = 3): prepacked control (B0 red, B1 blue)
    // and skipped-deform control (B0 red, detached UploadMesh green).
    assert_eq!(
        renderer.read_pixels(rt_h, [2, 3, 1, 1], false).unwrap(),
        vec![255, 0, 0, 255],
        "prepacked control draw 1 (B0) must keep original red"
    );
    assert_eq!(
        renderer.read_pixels(rt_h, [6, 3, 1, 1], false).unwrap(),
        vec![0, 0, 255, 255],
        "prepacked control draw 2 (B1) must render blue and not be clobbered by stale pre_stage_mesh_copies"
    );
    assert_eq!(
        renderer.read_pixels(rt_h, [10, 3, 1, 1], false).unwrap(),
        vec![255, 0, 0, 255],
        "skipped-deform control draw 1 (B0) must keep original red"
    );
    assert_eq!(
        renderer.read_pixels(rt_h, [14, 3, 1, 1], false).unwrap(),
        vec![0, 255, 0, 255],
        "skipped-deform control draw 2 must render detached green"
    );

    // --- Frame 2: Control 4 (cross-frame mesh_buffer_pool reuse + Built-in RP `srp_cache` hit
    //     with distinct per-draw MaterialPropertyBlock `_Color` overrides) ---
    let pool_before = renderer.resources.mesh_buffer_pool.len();
    assert!(
        pool_before >= 2,
        "Frame 1 must have recycled detached buffers into mesh_buffer_pool"
    );
    renderer.apply(Upload::UploadMesh(
        mesh_chain,
        make_rect(-1.0, -1.0, 0.0, 1.0, [1.0, 1.0, 1.0, 1.0]),
    ));
    let mut frame2 = CommandBatch::new();
    frame2.push(Command::BeginFrame {
        screen_width: 16,
        screen_height: 16,
        color_space: 0,
        fixed_game_view: false,
    });
    frame2.push(Command::SrpBatching(false));
    frame2.push(Command::SetTarget {
        color: rt_h,
        depth: 0,
        mip: 0,
        slice: 0,
        extra: commands::ArenaRange::EMPTY,
    });
    frame2.push(Command::Clear {
        flags: 1,
        color: [0.0, 0.0, 0.0, 1.0],
        depth: 1.0,
        stencil: 0,
    });
    let yellow_props = frame2.push_properties([(
        PropName::from("_Color"),
        owned::PropertyValue::Vector([1.0, 1.0, 0.0, 1.0]),
    )]);
    frame2.push(draw_mesh(mesh_chain, yellow_props));
    renderer.execute(frame2);

    // Mid-frame detach on Frame 2 must pull a recycled buffer from `mesh_buffer_pool`.
    renderer.apply(Upload::UploadMesh(
        mesh_chain,
        make_rect(0.0, -1.0, 1.0, 1.0, [1.0, 1.0, 1.0, 1.0]),
    ));
    assert!(
        renderer.resources.mesh_buffer_pool.len() < pool_before,
        "Frame 2 mid-frame detach must reuse a recycled buffer from mesh_buffer_pool"
    );

    let mut frame2_b = CommandBatch::new();
    let cyan_props = frame2_b.push_properties([(
        PropName::from("_Color"),
        owned::PropertyValue::Vector([0.0, 1.0, 1.0, 1.0]),
    )]);
    frame2_b.push(draw_mesh(mesh_chain, cyan_props));
    frame2_b.push(Command::EndFrame);
    renderer.execute(frame2_b);

    assert_eq!(
        renderer.read_pixels(rt_h, [3, 8, 1, 1], false).unwrap(),
        vec![255, 255, 0, 255],
        "Built-in RP srp_cache hit with yellow MaterialPropertyBlock override must render yellow"
    );
    assert_eq!(
        renderer.read_pixels(rt_h, [12, 8, 1, 1], false).unwrap(),
        vec![0, 255, 255, 255],
        "Built-in RP srp_cache hit with cyan MaterialPropertyBlock override + pooled mesh must render cyan"
    );
}
