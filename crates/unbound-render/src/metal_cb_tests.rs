//! GPU tests verifying wgpu pre-pass skipping, Metal command-buffer and compute-encoder
//! coalescing, per-group bind-group dirty masks, and lock-free memory-init tracking.

use std::sync::mpsc;

fn new_gpu_device() -> Option<(wgpu::Device, wgpu::Queue)> {
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor::new_without_display_handle());
    let adapter = crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
        power_preference: wgpu::PowerPreference::HighPerformance,
        compatible_surface: None,
        force_fallback_adapter: false,
        ..Default::default()
    }))
    .ok()?;
    crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default())).ok()
}

fn read_u32_buffer(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    src: &wgpu::Buffer,
    count: usize,
) -> Vec<u32> {
    let byte_len = (count * size_of::<u32>()) as u64;
    let staging = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("readback"),
        size: byte_len,
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });
    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    enc.copy_buffer_to_buffer(src, 0, &staging, 0, byte_len);
    queue.submit([enc.finish()]);
    let slice = staging.slice(..);
    let (tx, rx) = mpsc::channel();
    slice.map_async(wgpu::MapMode::Read, move |res| {
        let _ = tx.send(res);
    });
    let _ = device.poll(wgpu::PollType::wait_indefinitely());
    rx.recv().unwrap().unwrap();
    let mapped = slice.get_mapped_range().unwrap();
    let out: Vec<u32> = mapped
        .chunks_exact(4)
        .map(|c| u32::from_le_bytes(c.try_into().unwrap()))
        .collect();
    drop(mapped);
    staging.unmap();
    out
}

fn read_rgba8_pixel(device: &wgpu::Device, queue: &wgpu::Queue, tex: &wgpu::Texture) -> [u8; 4] {
    let staging = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("tex readback"),
        size: 256,
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });
    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    enc.copy_texture_to_buffer(
        wgpu::TexelCopyTextureInfo {
            texture: tex,
            mip_level: 0,
            origin: wgpu::Origin3d::ZERO,
            aspect: wgpu::TextureAspect::All,
        },
        wgpu::TexelCopyBufferInfo {
            buffer: &staging,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(256),
                rows_per_image: Some(1),
            },
        },
        wgpu::Extent3d {
            width: 1,
            height: 1,
            depth_or_array_layers: 1,
        },
    );
    queue.submit([enc.finish()]);
    let slice = staging.slice(..4);
    let (tx, rx) = mpsc::channel();
    slice.map_async(wgpu::MapMode::Read, move |res| {
        let _ = tx.send(res);
    });
    let _ = device.poll(wgpu::PollType::wait_indefinitely());
    rx.recv().unwrap().unwrap();
    let mapped = slice.get_mapped_range().unwrap();
    let px = [mapped[0], mapped[1], mapped[2], mapped[3]];
    drop(mapped);
    staging.unmap();
    px
}

#[test]
fn coalesced_compute_passes_preserve_chained_buffer_hazards() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };

    let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("chain_compute"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            @group(0) @binding(0) var<storage, read_write> data: array<u32>;
            @compute @workgroup_size(1)
            fn add_one() {
                data[0] = data[0] + 1u;
            }
            @compute @workgroup_size(1)
            fn double_val() {
                data[0] = data[0] * 2u;
            }
            "#
            .into(),
        ),
    });

    let bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: None,
        entries: &[wgpu::BindGroupLayoutEntry {
            binding: 0,
            visibility: wgpu::ShaderStages::COMPUTE,
            ty: wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Storage { read_only: false },
                has_dynamic_offset: false,
                min_binding_size: None,
            },
            count: None,
        }],
    });
    let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
        label: None,
        bind_group_layouts: &[Some(&bgl)],
        immediate_size: 0,
    });
    let add_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some("add_one"),
        layout: Some(&layout),
        module: &shader,
        entry_point: Some("add_one"),
        compilation_options: Default::default(),
        cache: None,
    });
    let dbl_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some("double_val"),
        layout: Some(&layout),
        module: &shader,
        entry_point: Some("double_val"),
        compilation_options: Default::default(),
        cache: None,
    });

    // Uninitialized buffer verifies zero-init + 12 consecutive coalesced compute passes:
    // (((((0 + 1) * 2) + 1) * 2) + 1) * 2 ...
    let buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("chain_buf"),
        size: 16,
        usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_SRC,
        mapped_at_creation: false,
    });
    let bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &bgl,
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: buf.as_entire_binding(),
        }],
    });

    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    let mut expected = 0u32;
    for step in 0..12 {
        let mut pass = enc.begin_compute_pass(&wgpu::ComputePassDescriptor {
            label: Some("coalesced_dispatch"),
            timestamp_writes: None,
        });
        if step % 2 == 0 {
            pass.set_pipeline(&add_pipe);
            expected += 1;
        } else {
            pass.set_pipeline(&dbl_pipe);
            expected *= 2;
        }
        pass.set_bind_group(0, &bg, &[]);
        pass.dispatch_workgroups(1, 1, 1);
    }
    queue.submit([enc.finish()]);

    let got = read_u32_buffer(&device, &queue, &buf, 1);
    assert_eq!(got[0], expected);
}

#[test]
fn discarded_attachment_triggers_zero_init_fixup_before_sampling() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };

    let tex_desc = wgpu::TextureDescriptor {
        label: Some("discarded_rt"),
        size: wgpu::Extent3d {
            width: 4,
            height: 4,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT
            | wgpu::TextureUsages::TEXTURE_BINDING
            | wgpu::TextureUsages::COPY_SRC
            | wgpu::TextureUsages::COPY_DST,
        view_formats: &[],
    };
    let discarded_tex = device.create_texture(&tex_desc);
    let output_tex = device.create_texture(&tex_desc);
    let discarded_view = discarded_tex.create_view(&Default::default());
    let output_view = output_tex.create_view(&Default::default());

    let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("sample_tex"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            @group(0) @binding(0) var src_tex: texture_2d<f32>;
            @vertex fn vs(@builtin(vertex_index) idx: u32) -> @builtin(position) vec4<f32> {
                var pos = array<vec2<f32>, 3>(
                    vec2<f32>(-1.0, -1.0),
                    vec2<f32>(3.0, -1.0),
                    vec2<f32>(-1.0, 3.0),
                );
                return vec4<f32>(pos[idx], 0.0, 1.0);
            }
            @fragment fn fs() -> @location(0) vec4<f32> {
                return textureLoad(src_tex, vec2<i32>(0, 0), 0);
            }
            "#
            .into(),
        ),
    });

    let bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: None,
        entries: &[wgpu::BindGroupLayoutEntry {
            binding: 0,
            visibility: wgpu::ShaderStages::FRAGMENT,
            ty: wgpu::BindingType::Texture {
                sample_type: wgpu::TextureSampleType::Float { filterable: false },
                view_dimension: wgpu::TextureViewDimension::D2,
                multisampled: false,
            },
            count: None,
        }],
    });
    let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
        label: None,
        bind_group_layouts: &[Some(&bgl)],
        immediate_size: 0,
    });
    let pipe = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: None,
        layout: Some(&layout),
        vertex: wgpu::VertexState {
            module: &shader,
            entry_point: Some("vs"),
            compilation_options: Default::default(),
            buffers: &[],
        },
        primitive: Default::default(),
        depth_stencil: None,
        multisample: Default::default(),
        fragment: Some(wgpu::FragmentState {
            module: &shader,
            entry_point: Some("fs"),
            compilation_options: Default::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format: wgpu::TextureFormat::Rgba8Unorm,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        multiview_mask: None,
        cache: None,
    });
    let bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &bgl,
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: wgpu::BindingResource::TextureView(&discarded_view),
        }],
    });

    // First initialize `discarded_tex` to solid red (marks `fully_initialized = true`).
    queue.write_texture(
        wgpu::TexelCopyTextureInfo {
            texture: &discarded_tex,
            mip_level: 0,
            origin: wgpu::Origin3d::ZERO,
            aspect: wgpu::TextureAspect::All,
        },
        &[255u8, 0, 0, 255].repeat(16),
        wgpu::TexelCopyBufferLayout {
            offset: 0,
            bytes_per_row: Some(16),
            rows_per_image: Some(4),
        },
        tex_desc.size,
    );

    // Same CommandEncoder: pass 1 clears to green with StoreOp::Discard, pass 2 samples it.
    // WebGPU requires a zero-init fixup before pass 2 reads the discarded surface.
    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    {
        let _p1 = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("discard_pass"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &discarded_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::GREEN),
                    store: wgpu::StoreOp::Discard,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
    }
    {
        let mut p2 = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("sample_after_discard"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &output_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::BLUE),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        p2.set_pipeline(&pipe);
        p2.set_bind_group(0, &bg, &[]);
        p2.draw(0..3, 0..1);
    }
    queue.submit([enc.finish()]);
    assert_eq!(
        read_rgba8_pixel(&device, &queue, &output_tex),
        [0, 0, 0, 0],
        "sampling a discarded surface in the same encoder must observe zeroed memory"
    );

    // Cross-submission check: discard in submission A, sample in submission B.
    // Verifies `Texture::fully_initialized` atomic flag resets to false on discard.
    let mut enc_a = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    {
        let _p = enc_a.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("discard_sub_a"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &discarded_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::WHITE),
                    store: wgpu::StoreOp::Discard,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
    }
    queue.submit([enc_a.finish()]);

    let mut enc_b = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    {
        let mut p = enc_b.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("sample_sub_b"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &output_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::BLUE),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        p.set_pipeline(&pipe);
        p.set_bind_group(0, &bg, &[]);
        p.draw(0..3, 0..1);
    }
    queue.submit([enc_b.finish()]);
    assert_eq!(
        read_rgba8_pixel(&device, &queue, &output_tex),
        [0, 0, 0, 0],
        "sampling a discarded surface in a later submission must observe zeroed memory"
    );
}

#[test]
fn rebinding_group0_dynamic_offset_preserves_higher_bind_groups() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };

    let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("dyn_offset_multi_group"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            struct Scale { v: vec4<f32> };
            @group(0) @binding(0) var<uniform> u_scale: Scale;
            @group(1) @binding(0) var<uniform> u_bias: Scale;
            @group(2) @binding(0) var u_tex: texture_2d<f32>;

            @vertex fn vs(@builtin(vertex_index) idx: u32) -> @builtin(position) vec4<f32> {
                var pos = array<vec2<f32>, 3>(
                    vec2<f32>(-1.0, -1.0),
                    vec2<f32>(3.0, -1.0),
                    vec2<f32>(-1.0, 3.0),
                );
                return vec4<f32>(pos[idx], 0.0, 1.0);
            }
            @fragment fn fs() -> @location(0) vec4<f32> {
                let t = textureLoad(u_tex, vec2<i32>(0, 0), 0);
                return t * u_scale.v + u_bias.v;
            }
            "#
            .into(),
        ),
    });

    let bgl0 = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: None,
        entries: &[wgpu::BindGroupLayoutEntry {
            binding: 0,
            visibility: wgpu::ShaderStages::FRAGMENT,
            ty: wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Uniform,
                has_dynamic_offset: true,
                min_binding_size: wgpu::BufferSize::new(16),
            },
            count: None,
        }],
    });
    let bgl1 = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: None,
        entries: &[wgpu::BindGroupLayoutEntry {
            binding: 0,
            visibility: wgpu::ShaderStages::FRAGMENT,
            ty: wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Uniform,
                has_dynamic_offset: false,
                min_binding_size: wgpu::BufferSize::new(16),
            },
            count: None,
        }],
    });
    let bgl2 = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: None,
        entries: &[wgpu::BindGroupLayoutEntry {
            binding: 0,
            visibility: wgpu::ShaderStages::FRAGMENT,
            ty: wgpu::BindingType::Texture {
                sample_type: wgpu::TextureSampleType::Float { filterable: false },
                view_dimension: wgpu::TextureViewDimension::D2,
                multisampled: false,
            },
            count: None,
        }],
    });
    let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
        label: None,
        bind_group_layouts: &[Some(&bgl0), Some(&bgl1), Some(&bgl2)],
        immediate_size: 0,
    });
    let pipe = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: None,
        layout: Some(&layout),
        vertex: wgpu::VertexState {
            module: &shader,
            entry_point: Some("vs"),
            compilation_options: Default::default(),
            buffers: &[],
        },
        primitive: Default::default(),
        depth_stencil: None,
        multisample: Default::default(),
        fragment: Some(wgpu::FragmentState {
            module: &shader,
            entry_point: Some("fs"),
            compilation_options: Default::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format: wgpu::TextureFormat::Rgba8Unorm,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        multiview_mask: None,
        cache: None,
    });

    let align = device.limits().min_uniform_buffer_offset_alignment.max(256) as usize;
    let mut dyn_bytes = vec![0u8; align * 2];
    let first_scale: [f32; 4] = [0.5, 0.0, 0.0, 1.0];
    let second_scale: [f32; 4] = [0.0, 0.5, 0.0, 1.0];
    for (i, v) in first_scale.iter().enumerate() {
        dyn_bytes[i * 4..(i + 1) * 4].copy_from_slice(&v.to_le_bytes());
    }
    for (i, v) in second_scale.iter().enumerate() {
        dyn_bytes[align + i * 4..align + (i + 1) * 4].copy_from_slice(&v.to_le_bytes());
    }
    let dyn_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: dyn_bytes.len() as u64,
        usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    queue.write_buffer(&dyn_buf, 0, &dyn_bytes);

    let mut bias_bytes = [0u8; 16];
    let bias: [f32; 4] = [0.0, 0.0, 0.25, 0.0];
    for (i, v) in bias.iter().enumerate() {
        bias_bytes[i * 4..(i + 1) * 4].copy_from_slice(&v.to_le_bytes());
    }
    let bias_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 16,
        usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    queue.write_buffer(&bias_buf, 0, &bias_bytes);

    let tex_desc = wgpu::TextureDescriptor {
        label: None,
        size: wgpu::Extent3d {
            width: 2,
            height: 2,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::TEXTURE_BINDING
            | wgpu::TextureUsages::COPY_DST
            | wgpu::TextureUsages::RENDER_ATTACHMENT
            | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    };
    let src_tex = device.create_texture(&tex_desc);
    queue.write_texture(
        wgpu::TexelCopyTextureInfo {
            texture: &src_tex,
            mip_level: 0,
            origin: wgpu::Origin3d::ZERO,
            aspect: wgpu::TextureAspect::All,
        },
        &[255u8, 255, 255, 255].repeat(4),
        wgpu::TexelCopyBufferLayout {
            offset: 0,
            bytes_per_row: Some(8),
            rows_per_image: Some(2),
        },
        tex_desc.size,
    );
    let out_tex = device.create_texture(&tex_desc);

    let bg0 = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &bgl0,
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: wgpu::BindingResource::Buffer(wgpu::BufferBinding {
                buffer: &dyn_buf,
                offset: 0,
                size: wgpu::BufferSize::new(16),
            }),
        }],
    });
    let bg1 = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &bgl1,
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: bias_buf.as_entire_binding(),
        }],
    });
    let src_view = src_tex.create_view(&Default::default());
    let bg2 = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &bgl2,
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: wgpu::BindingResource::TextureView(&src_view),
        }],
    });

    let out_view = out_tex.create_view(&Default::default());
    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    {
        let mut rp = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("multi_draw"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &out_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        rp.set_pipeline(&pipe);
        rp.set_bind_group(0, &bg0, &[0]);
        rp.set_bind_group(1, &bg1, &[]);
        rp.set_bind_group(2, &bg2, &[]);
        // Draw 1: scale=(0.5,0,0,1), bias=(0,0,0.25,0), tex=(1,1,1,1) -> (0.5, 0, 0.25, 1)
        rp.draw(0..3, 0..1);
        // Rebind ONLY group 0 with new dynamic offset; groups 1 and 2 must remain intact.
        rp.set_bind_group(0, &bg0, &[align as u32]);
        // Draw 2: scale=(0,0.5,0,1), bias=(0,0,0.25,0), tex=(1,1,1,1) -> (0, 0.5, 0.25, 1)
        rp.draw(0..3, 0..1);
    }
    queue.submit([enc.finish()]);

    let px = read_rgba8_pixel(&device, &queue, &out_tex);
    assert!(px[0] <= 1, "expected R~0, got {px:?}");
    assert!((126..=129).contains(&px[1]), "expected G~128, got {px:?}");
    assert!(
        (62..=66).contains(&px[2]),
        "expected B~64 from preserved group 1, got {px:?}"
    );
    assert_eq!(
        px[3], 255,
        "expected A=255 from preserved group 2, got {px:?}"
    );
}

#[test]
fn indirect_draw_and_neighboring_passes_preserve_ordering() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };

    let tex_desc = wgpu::TextureDescriptor {
        label: Some("indirect_rt"),
        size: wgpu::Extent3d {
            width: 2,
            height: 2,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    };
    let out_tex = device.create_texture(&tex_desc);
    let out_view = out_tex.create_view(&Default::default());

    // Compute shader fills indirect draw args: vertex_count=3, instance_count=1, first_vertex=0, first_instance=0.
    let cs = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("fill_indirect"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            @group(0) @binding(0) var<storage, read_write> args: array<u32, 4>;
            @compute @workgroup_size(1)
            fn main() {
                args[0] = 3u;
                args[1] = 1u;
                args[2] = 0u;
                args[3] = 0u;
            }
            "#
            .into(),
        ),
    });
    let cs_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: None,
        entries: &[wgpu::BindGroupLayoutEntry {
            binding: 0,
            visibility: wgpu::ShaderStages::COMPUTE,
            ty: wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Storage { read_only: false },
                has_dynamic_offset: false,
                min_binding_size: None,
            },
            count: None,
        }],
    });
    let cs_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
        label: None,
        bind_group_layouts: &[Some(&cs_bgl)],
        immediate_size: 0,
    });
    let cs_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: None,
        layout: Some(&cs_layout),
        module: &cs,
        entry_point: Some("main"),
        compilation_options: Default::default(),
        cache: None,
    });

    let rs = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("indirect_render"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            @vertex fn vs(@builtin(vertex_index) idx: u32) -> @builtin(position) vec4<f32> {
                var pos = array<vec2<f32>, 3>(
                    vec2<f32>(-1.0, -1.0),
                    vec2<f32>(3.0, -1.0),
                    vec2<f32>(-1.0, 3.0),
                );
                return vec4<f32>(pos[idx], 0.0, 1.0);
            }
            @fragment fn fs() -> @location(0) vec4<f32> {
                return vec4<f32>(0.0, 1.0, 0.0, 1.0);
            }
            "#
            .into(),
        ),
    });
    let r_pipe = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: None,
        layout: None,
        vertex: wgpu::VertexState {
            module: &rs,
            entry_point: Some("vs"),
            compilation_options: Default::default(),
            buffers: &[],
        },
        primitive: Default::default(),
        depth_stencil: None,
        multisample: Default::default(),
        fragment: Some(wgpu::FragmentState {
            module: &rs,
            entry_point: Some("fs"),
            compilation_options: Default::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format: wgpu::TextureFormat::Rgba8Unorm,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        multiview_mask: None,
        cache: None,
    });

    let indirect_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("indirect_args"),
        size: 16,
        usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::INDIRECT,
        mapped_at_creation: false,
    });
    let cs_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &cs_bgl,
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: indirect_buf.as_entire_binding(),
        }],
    });

    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    {
        let mut cp = enc.begin_compute_pass(&Default::default());
        cp.set_pipeline(&cs_pipe);
        cp.set_bind_group(0, &cs_bg, &[]);
        cp.dispatch_workgroups(1, 1, 1);
    }
    {
        let mut rp = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("indirect_pass"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &out_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::RED),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        rp.set_pipeline(&r_pipe);
        rp.draw_indirect(&indirect_buf, 0);
    }
    queue.submit([enc.finish()]);
    assert_eq!(
        read_rgba8_pixel(&device, &queue, &out_tex),
        [0, 255, 0, 255],
        "indirect draw following a coalesced compute pass must draw green"
    );
}

#[test]
fn coalesced_compute_passes_flush_storage_texture_before_sampling() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };

    let tex = device.create_texture(&wgpu::TextureDescriptor {
        label: Some("storage_tex"),
        size: wgpu::Extent3d {
            width: 4,
            height: 4,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::STORAGE_BINDING | wgpu::TextureUsages::TEXTURE_BINDING,
        view_formats: &[],
    });
    let view = tex.create_view(&Default::default());
    let out_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("sampled_out"),
        size: 16,
        usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_SRC,
        mapped_at_creation: false,
    });

    let write_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("write_storage_tex"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            @group(0) @binding(0) var dst: texture_storage_2d<rgba8unorm, write>;
            @compute @workgroup_size(1)
            fn main() {
                textureStore(dst, vec2<i32>(0, 0), vec4<f32>(0.25, 0.5, 0.75, 1.0));
            }
            "#
            .into(),
        ),
    });
    let read_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("read_sampled_tex"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            @group(0) @binding(0) var src: texture_2d<f32>;
            @group(0) @binding(1) var<storage, read_write> out_data: array<u32, 4>;
            @compute @workgroup_size(1)
            fn main() {
                let c = textureLoad(src, vec2<i32>(0, 0), 0);
                out_data[0] = u32(round(c.r * 255.0));
                out_data[1] = u32(round(c.g * 255.0));
                out_data[2] = u32(round(c.b * 255.0));
                out_data[3] = u32(round(c.a * 255.0));
            }
            "#
            .into(),
        ),
    });

    let write_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some("write_pipe"),
        layout: None,
        module: &write_shader,
        entry_point: Some("main"),
        compilation_options: Default::default(),
        cache: None,
    });
    let read_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some("read_pipe"),
        layout: None,
        module: &read_shader,
        entry_point: Some("main"),
        compilation_options: Default::default(),
        cache: None,
    });

    let write_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &write_pipe.get_bind_group_layout(0),
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: wgpu::BindingResource::TextureView(&view),
        }],
    });
    let read_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &read_pipe.get_bind_group_layout(0),
        entries: &[
            wgpu::BindGroupEntry {
                binding: 0,
                resource: wgpu::BindingResource::TextureView(&view),
            },
            wgpu::BindGroupEntry {
                binding: 1,
                resource: out_buf.as_entire_binding(),
            },
        ],
    });

    // Pass 1 writes storage texture (triggers compute_needs_end_on_pass_exit on Metal);
    // Pass 2 reads it as a sampled texture in the same CommandEncoder.
    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    {
        let mut p1 = enc.begin_compute_pass(&Default::default());
        p1.set_pipeline(&write_pipe);
        p1.set_bind_group(0, &write_bg, &[]);
        p1.dispatch_workgroups(1, 1, 1);
    }
    {
        let mut p2 = enc.begin_compute_pass(&Default::default());
        p2.set_pipeline(&read_pipe);
        p2.set_bind_group(0, &read_bg, &[]);
        p2.dispatch_workgroups(1, 1, 1);
    }
    queue.submit([enc.finish()]);

    let got = read_u32_buffer(&device, &queue, &out_buf, 4);
    assert!((63..=65).contains(&got[0]), "expected R~64, got {got:?}");
    assert!((126..=129).contains(&got[1]), "expected G~128, got {got:?}");
    assert!((190..=192).contains(&got[2]), "expected B~191, got {got:?}");
    assert_eq!(got[3], 255, "expected A=255, got {got:?}");
}

#[test]
fn coalesced_compute_pass_followed_by_timestamp_pass_transitions_cleanly() {
    let _guard = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor::new_without_display_handle());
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
    if !adapter.features().contains(wgpu::Features::TIMESTAMP_QUERY) {
        return;
    }
    let Ok((device, queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
            required_features: wgpu::Features::TIMESTAMP_QUERY,
            ..Default::default()
        }))
    else {
        return;
    };

    let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("ts_compute"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            @group(0) @binding(0) var<storage, read_write> data: array<u32>;
            @compute @workgroup_size(1)
            fn inc() {
                data[0] = data[0] + 5u;
            }
            "#
            .into(),
        ),
    });
    let pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: None,
        layout: None,
        module: &shader,
        entry_point: Some("inc"),
        compilation_options: Default::default(),
        cache: None,
    });
    let buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("ts_data"),
        size: 16,
        usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_SRC,
        mapped_at_creation: false,
    });
    let bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &pipe.get_bind_group_layout(0),
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: buf.as_entire_binding(),
        }],
    });
    let queries = device.create_query_set(&wgpu::QuerySetDescriptor {
        label: Some("compute_ts"),
        ty: wgpu::QueryType::Timestamp,
        count: 2,
    });
    let ts_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("ts_resolve"),
        size: 16,
        usage: wgpu::BufferUsages::QUERY_RESOLVE | wgpu::BufferUsages::COPY_SRC,
        mapped_at_creation: false,
    });

    // Pass 1: timestamp-free buffer compute pass (kept open on Metal).
    // Pass 2: timestamp_writes compute pass (must close Pass 1's encoder cleanly first).
    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    {
        let mut p1 = enc.begin_compute_pass(&Default::default());
        p1.set_pipeline(&pipe);
        p1.set_bind_group(0, &bg, &[]);
        p1.dispatch_workgroups(1, 1, 1);
    }
    {
        let mut p2 = enc.begin_compute_pass(&wgpu::ComputePassDescriptor {
            label: Some("timestamped_pass"),
            timestamp_writes: Some(wgpu::ComputePassTimestampWrites {
                query_set: &queries,
                beginning_of_pass_write_index: Some(0),
                end_of_pass_write_index: Some(1),
            }),
        });
        p2.set_pipeline(&pipe);
        p2.set_bind_group(0, &bg, &[]);
        p2.dispatch_workgroups(1, 1, 1);
    }
    enc.resolve_query_set(&queries, 0..2, &ts_buf, 0);
    queue.submit([enc.finish()]);

    assert_eq!(read_u32_buffer(&device, &queue, &buf, 1)[0], 10);
    let ts_words = read_u32_buffer(&device, &queue, &ts_buf, 4);
    let t0 = (ts_words[0] as u64) | ((ts_words[1] as u64) << 32);
    let t1 = (ts_words[2] as u64) | ((ts_words[3] as u64) << 32);
    assert!(
        t1 >= t0,
        "expected monotonic timestamps, got t0={t0}, t1={t1}"
    );
}

#[test]
fn multi_slice_3d_discard_and_load_in_same_render_pass_does_not_panic() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };

    let tex3d = device.create_texture(&wgpu::TextureDescriptor {
        label: Some("vol_rt"),
        size: wgpu::Extent3d {
            width: 4,
            height: 4,
            depth_or_array_layers: 2,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D3,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT
            | wgpu::TextureUsages::COPY_SRC
            | wgpu::TextureUsages::COPY_DST,
        view_formats: &[],
    });
    // Initialize both depth slices to solid red so `fully_initialized` starts true.
    queue.write_texture(
        wgpu::TexelCopyTextureInfo {
            texture: &tex3d,
            mip_level: 0,
            origin: wgpu::Origin3d::ZERO,
            aspect: wgpu::TextureAspect::All,
        },
        &[255u8, 0, 0, 255].repeat(32),
        wgpu::TexelCopyBufferLayout {
            offset: 0,
            bytes_per_row: Some(16),
            rows_per_image: Some(4),
        },
        wgpu::Extent3d {
            width: 4,
            height: 4,
            depth_or_array_layers: 2,
        },
    );
    let view = tex3d.create_view(&Default::default());

    // Single render pass attaching depth_slice 0 (Discard) and depth_slice 1 (Load):
    // must take the pre-pass path cleanly rather than tripping debug_assert on discard fixups.
    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    {
        let _rp = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("vol_multi_slice"),
            color_attachments: &[
                Some(wgpu::RenderPassColorAttachment {
                    view: &view,
                    depth_slice: Some(0),
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color::GREEN),
                        store: wgpu::StoreOp::Discard,
                    },
                }),
                Some(wgpu::RenderPassColorAttachment {
                    view: &view,
                    depth_slice: Some(1),
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Load,
                        store: wgpu::StoreOp::Store,
                    },
                }),
            ],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
    }
    queue.submit([enc.finish()]);
    let _ = device.poll(wgpu::PollType::wait_indefinitely());
}

#[test]
fn concurrent_compute_interleaved_raw_waw_war_hazards_preserve_order() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };
    let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("concurrent_hazard"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            @group(0) @binding(0) var<storage, read> src: array<u32>;
            @group(0) @binding(1) var<storage, read_write> dst: array<u32>;
            @compute @workgroup_size(64)
            fn add_copy(@builtin(global_invocation_id) id: vec3<u32>) {
                let i = id.x;
                if i < arrayLength(&dst) {
                    dst[i] = src[i] + 7u;
                }
            }
            @compute @workgroup_size(64)
            fn overwrite(@builtin(global_invocation_id) id: vec3<u32>) {
                let i = id.x;
                if i < arrayLength(&dst) {
                    dst[i] = 999u;
                }
            }
            "#
            .into(),
        ),
    });
    let add_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some("add_copy"),
        layout: None,
        module: &shader,
        entry_point: Some("add_copy"),
        compilation_options: Default::default(),
        cache: None,
    });
    let ov_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some("overwrite"),
        layout: None,
        module: &shader,
        entry_point: Some("overwrite"),
        compilation_options: Default::default(),
        cache: None,
    });

    const N: usize = 256;
    let init_a: Vec<u32> = (0..N as u32).map(|i| i * 3 + 1).collect();
    let init_b: Vec<u32> = (0..N as u32).map(|i| i * 5 + 2).collect();
    let make_buf = |label, data: Option<&[u32]>| {
        let b = device.create_buffer(&wgpu::BufferDescriptor {
            label: Some(label),
            size: (N * 4) as u64,
            usage: wgpu::BufferUsages::STORAGE
                | wgpu::BufferUsages::COPY_SRC
                | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });
        if let Some(d) = data {
            queue.write_buffer(&b, 0, bytemuck::cast_slice(d));
        }
        b
    };
    // Chain A: a0 -> a1 -> a2, then WAR overwrite of a1 (must not race with a1 -> a2 read).
    // Chain B: b0 -> b1 -> b2, interleaved with Chain A inside one concurrent compute encoder.
    let a0 = make_buf("a0", Some(&init_a));
    let a1 = make_buf("a1", None);
    let a2 = make_buf("a2", None);
    let b0 = make_buf("b0", Some(&init_b));
    let b1 = make_buf("b1", None);
    let b2 = make_buf("b2", None);

    let bg = |pipe: &wgpu::ComputePipeline, s: &wgpu::Buffer, d: &wgpu::Buffer| {
        device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: None,
            layout: &pipe.get_bind_group_layout(0),
            entries: &[
                wgpu::BindGroupEntry {
                    binding: 0,
                    resource: s.as_entire_binding(),
                },
                wgpu::BindGroupEntry {
                    binding: 1,
                    resource: d.as_entire_binding(),
                },
            ],
        })
    };
    let bg_a01 = bg(&add_pipe, &a0, &a1);
    let bg_b01 = bg(&add_pipe, &b0, &b1);
    let bg_a12 = bg(&add_pipe, &a1, &a2);
    let bg_b12 = bg(&add_pipe, &b1, &b2);
    let bg_a1_war = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &ov_pipe.get_bind_group_layout(0),
        entries: &[wgpu::BindGroupEntry {
            binding: 1,
            resource: a1.as_entire_binding(),
        }],
    });

    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    for (pipe, group) in [
        (&add_pipe, &bg_a01),
        (&add_pipe, &bg_b01),
        (&add_pipe, &bg_a12),
        (&add_pipe, &bg_b12),
        (&ov_pipe, &bg_a1_war),
    ] {
        let mut cp = enc.begin_compute_pass(&Default::default());
        cp.set_pipeline(pipe);
        cp.set_bind_group(0, group, &[]);
        cp.dispatch_workgroups((N as u32) / 64, 1, 1);
    }
    queue.submit([enc.finish()]);

    let got_a2 = read_u32_buffer(&device, &queue, &a2, N);
    let got_b2 = read_u32_buffer(&device, &queue, &b2, N);
    let got_a1 = read_u32_buffer(&device, &queue, &a1, N);
    for i in 0..N {
        assert_eq!(got_a2[i], init_a[i] + 14, "Chain A RAW/WAR mismatch at {i}");
        assert_eq!(got_b2[i], init_b[i] + 14, "Chain B RAW mismatch at {i}");
        assert_eq!(got_a1[i], 999, "Chain A WAW/WAR overwrite mismatch at {i}");
    }
}

#[test]
fn concurrent_compute_indirect_dispatch_observes_written_args() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };
    let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("concurrent_indirect"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            @group(0) @binding(0) var<storage, read_write> out: array<u32>;
            @compute @workgroup_size(1)
            fn write_args() {
                out[0] = 4u;
                out[1] = 1u;
                out[2] = 1u;
            }
            @compute @workgroup_size(1)
            fn mark(@builtin(global_invocation_id) id: vec3<u32>) {
                out[id.x] = 100u + id.x;
            }
            "#
            .into(),
        ),
    });
    let args_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some("write_args"),
        layout: None,
        module: &shader,
        entry_point: Some("write_args"),
        compilation_options: Default::default(),
        cache: None,
    });
    let mark_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some("mark"),
        layout: None,
        module: &shader,
        entry_point: Some("mark"),
        compilation_options: Default::default(),
        cache: None,
    });
    let args_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("ind_args"),
        size: 16,
        usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::INDIRECT,
        mapped_at_creation: false,
    });
    let dst_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("ind_dst"),
        size: 16,
        usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_SRC,
        mapped_at_creation: false,
    });
    let args_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &args_pipe.get_bind_group_layout(0),
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: args_buf.as_entire_binding(),
        }],
    });
    let dst_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &mark_pipe.get_bind_group_layout(0),
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: dst_buf.as_entire_binding(),
        }],
    });

    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    {
        let mut p1 = enc.begin_compute_pass(&Default::default());
        p1.set_pipeline(&args_pipe);
        p1.set_bind_group(0, &args_bg, &[]);
        p1.dispatch_workgroups(1, 1, 1);
    }
    {
        let mut p2 = enc.begin_compute_pass(&Default::default());
        p2.set_pipeline(&mark_pipe);
        p2.set_bind_group(0, &dst_bg, &[]);
        p2.dispatch_workgroups_indirect(&args_buf, 0);
    }
    queue.submit([enc.finish()]);

    let got = read_u32_buffer(&device, &queue, &dst_buf, 4);
    assert_eq!(got, vec![100, 101, 102, 103]);
}

#[test]
fn render_pass_cached_dynamic_offset_rebind_updates_each_draw() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };
    let shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("dyn_off_render"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
            struct U { color: vec4<f32>, rect: vec4<f32> };
            @group(0) @binding(0) var<uniform> u: U;
            @vertex
            fn vs(@builtin(vertex_index) vid: u32) -> @builtin(position) vec4<f32> {
                let x = select(u.rect.x, u.rect.z, (vid & 1u) != 0u);
                let y = select(u.rect.y, u.rect.w, (vid & 2u) != 0u);
                return vec4<f32>(x, y, 0.0, 1.0);
            }
            @fragment
            fn fs() -> @location(0) vec4<f32> {
                return u.color;
            }
            "#
            .into(),
        ),
    });
    let bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: None,
        entries: &[wgpu::BindGroupLayoutEntry {
            binding: 0,
            visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
            ty: wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Uniform,
                has_dynamic_offset: true,
                min_binding_size: wgpu::BufferSize::new(32),
            },
            count: None,
        }],
    });
    let pl = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
        label: None,
        bind_group_layouts: &[Some(&bgl)],
        immediate_size: 0,
    });
    let pipe = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: None,
        layout: Some(&pl),
        vertex: wgpu::VertexState {
            module: &shader,
            entry_point: Some("vs"),
            compilation_options: Default::default(),
            buffers: &[],
        },
        primitive: wgpu::PrimitiveState {
            topology: wgpu::PrimitiveTopology::TriangleStrip,
            ..Default::default()
        },
        depth_stencil: None,
        multisample: Default::default(),
        fragment: Some(wgpu::FragmentState {
            module: &shader,
            entry_point: Some("fs"),
            compilation_options: Default::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format: wgpu::TextureFormat::Rgba8Unorm,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        multiview_mask: None,
        cache: None,
    });
    let align = device.limits().min_uniform_buffer_offset_alignment.max(256) as usize;
    let mut bytes = vec![0u8; align * 2];
    // Slot 0: left half red; Slot 1: right half green.
    let s0: [f32; 8] = [1.0, 0.0, 0.0, 1.0, -1.0, -1.0, 0.0, 1.0];
    let s1: [f32; 8] = [0.0, 1.0, 0.0, 1.0, 0.0, -1.0, 1.0, 1.0];
    bytes[..32].copy_from_slice(bytemuck::cast_slice(&s0));
    bytes[align..align + 32].copy_from_slice(bytemuck::cast_slice(&s1));
    let ubuf = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("dyn_u"),
        size: bytes.len() as u64,
        usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    queue.write_buffer(&ubuf, 0, &bytes);
    let bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &bgl,
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: wgpu::BindingResource::Buffer(wgpu::BufferBinding {
                buffer: &ubuf,
                offset: 0,
                size: wgpu::BufferSize::new(32),
            }),
        }],
    });
    let tex = device.create_texture(&wgpu::TextureDescriptor {
        label: Some("dyn_rt"),
        size: wgpu::Extent3d {
            width: 4,
            height: 2,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let view = tex.create_view(&Default::default());
    let readback = device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("dyn_rb"),
        size: 512,
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });
    let mut enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor::default());
    {
        let mut rp = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: None,
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        rp.set_pipeline(&pipe);
        // Same bind group rebound twice with different dynamic offsets (hits wgpu-core
        // same-group fast path + Metal HAL setVertexBufferOffset/setFragmentBufferOffset).
        rp.set_bind_group(0, &bg, &[0]);
        rp.draw(0..4, 0..1);
        rp.set_bind_group(0, &bg, &[align as u32]);
        rp.draw(0..4, 0..1);
    }
    enc.copy_texture_to_buffer(
        tex.as_image_copy(),
        wgpu::TexelCopyBufferInfo {
            buffer: &readback,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(256),
                rows_per_image: Some(2),
            },
        },
        wgpu::Extent3d {
            width: 4,
            height: 2,
            depth_or_array_layers: 1,
        },
    );
    queue.submit([enc.finish()]);
    let slice = readback.slice(..);
    let (tx, rx) = std::sync::mpsc::channel();
    slice.map_async(wgpu::MapMode::Read, move |r| {
        let _ = tx.send(r);
    });
    let _ = device.poll(wgpu::PollType::wait_indefinitely());
    rx.recv().unwrap().unwrap();
    let mapped = slice.get_mapped_range().unwrap();
    // Pixel (0, 0) = red, Pixel (3, 0) = green.
    assert_eq!(&mapped[0..4], &[255, 0, 0, 255]);
    assert_eq!(&mapped[12..16], &[0, 255, 0, 255]);
}

#[test]
fn metal_stage_in_and_unaligned_fallback_render_exact_vertices() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };

    // Test 1: 4-byte aligned sparse multi-stream vertex buffers (slot 0 = position, slot 2 = color,
    // slot 1 omitted) using native Metal hardware [[stage_in]] + MTLVertexDescriptor with non-zero
    // base_vertex and vertex buffer offset.
    let stage_in_wgsl = r#"
struct VsIn {
    @location(0) pos: vec3<f32>,
    @location(3) color: vec4<f32>,
}
struct VsOut {
    @builtin(position) pos: vec4<f32>,
    @location(0) color: vec4<f32>,
}
@vertex
fn vs(v: VsIn) -> VsOut {
    var out: VsOut;
    out.pos = vec4<f32>(v.pos, 1.0);
    out.color = v.color;
    return out;
}
@fragment
fn fs(in: VsOut) -> @location(0) vec4<f32> {
    return in.color;
}
"#;
    let stage_in_shader = unsafe {
        device.create_shader_module_trusted(
            wgpu::ShaderModuleDescriptor {
                label: Some("stage_in test"),
                source: wgpu::ShaderSource::Wgsl(stage_in_wgsl.into()),
            },
            wgpu::ShaderRuntimeChecks {
                force_loop_bounding: false,
                ..wgpu::ShaderRuntimeChecks::checked()
            },
        )
    };
    let pos_attrs = [wgpu::VertexAttribute {
        format: wgpu::VertexFormat::Float32x3,
        offset: 0,
        shader_location: 0,
    }];
    let col_attrs = [wgpu::VertexAttribute {
        format: wgpu::VertexFormat::Float32x4,
        offset: 0,
        shader_location: 3,
    }];
    let stage_in_pipe = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: Some("stage_in pipe"),
        layout: None,
        vertex: wgpu::VertexState {
            module: &stage_in_shader,
            entry_point: Some("vs"),
            compilation_options: Default::default(),
            buffers: &[
                Some(wgpu::VertexBufferLayout {
                    array_stride: 12,
                    step_mode: wgpu::VertexStepMode::Vertex,
                    attributes: &pos_attrs,
                }),
                None,
                Some(wgpu::VertexBufferLayout {
                    array_stride: 16,
                    step_mode: wgpu::VertexStepMode::Vertex,
                    attributes: &col_attrs,
                }),
            ],
        },
        fragment: Some(wgpu::FragmentState {
            module: &stage_in_shader,
            entry_point: Some("fs"),
            compilation_options: Default::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format: wgpu::TextureFormat::Rgba8Unorm,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        primitive: wgpu::PrimitiveState::default(),
        depth_stencil: None,
        multisample: wgpu::MultisampleState::default(),
        multiview_mask: None,
        cache: None,
    });

    // Test 2: Unaligned attribute offset (offset=2 with Uint16x2) triggers software vertex-pulling
    // fallback and still produces exact expected pixels.
    let unaligned_wgsl = r#"
@vertex
fn vs(@location(0) pos: vec2<f32>, @location(1) rg: vec2<f32>) -> @builtin(position) vec4<f32> {
    let _keep = rg;
    return vec4<f32>(pos, 0.0, 1.0);
}
@fragment
fn fs() -> @location(0) vec4<f32> {
    return vec4<f32>(0.0, 0.0, 1.0, 1.0);
}
"#;
    let unaligned_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("unaligned fallback test"),
        source: wgpu::ShaderSource::Wgsl(unaligned_wgsl.into()),
    });
    let unaligned_attrs = [
        wgpu::VertexAttribute {
            format: wgpu::VertexFormat::Float32x2,
            offset: 0,
            shader_location: 0,
        },
        wgpu::VertexAttribute {
            format: wgpu::VertexFormat::Unorm8x2,
            offset: 10, // valid 2-byte alignment, not 4-byte aligned -> exercises fallback path
            shader_location: 1,
        },
    ];
    let unaligned_pipe = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: Some("unaligned fallback pipe"),
        layout: None,
        vertex: wgpu::VertexState {
            module: &unaligned_shader,
            entry_point: Some("vs"),
            compilation_options: Default::default(),
            buffers: &[Some(wgpu::VertexBufferLayout {
                array_stride: 16,
                step_mode: wgpu::VertexStepMode::Vertex,
                attributes: &unaligned_attrs,
            })],
        },
        fragment: Some(wgpu::FragmentState {
            module: &unaligned_shader,
            entry_point: Some("fs"),
            compilation_options: Default::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format: wgpu::TextureFormat::Rgba8Unorm,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        primitive: wgpu::PrimitiveState::default(),
        depth_stencil: None,
        multisample: wgpu::MultisampleState::default(),
        multiview_mask: None,
        cache: None,
    });

    // Vertex 0 is dummy; vertices 1..4 cover left half with red (drawn via base_vertex = 1).
    let positions: [[f32; 3]; 4] = [
        [0.0, 0.0, 0.0],
        [-1.0, -1.0, 0.0],
        [0.0, -1.0, 0.0],
        [-1.0, 1.0, 0.0],
    ];
    let colors: [[f32; 4]; 4] = [
        [0.0, 0.0, 0.0, 1.0],
        [1.0, 0.0, 0.0, 1.0],
        [1.0, 0.0, 0.0, 1.0],
        [1.0, 0.0, 0.0, 1.0],
    ];
    let indices: [u32; 3] = [0, 1, 2];
    // Right half triangle for unaligned fallback test (stride 16 bytes per vertex).
    let mut unaligned_verts = vec![0u8; 3 * 16];
    let tri_right: [[f32; 2]; 3] = [[0.0, -1.0], [1.0, -1.0], [1.0, 1.0]];
    for (i, p) in tri_right.iter().enumerate() {
        unaligned_verts[i * 16..i * 16 + 8].copy_from_slice(bytemuck::cast_slice(p));
    }

    let pos_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 64,
        usage: wgpu::BufferUsages::VERTEX | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let col_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 64,
        usage: wgpu::BufferUsages::VERTEX | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let idx_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 16,
        usage: wgpu::BufferUsages::INDEX | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let unaligned_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 64,
        usage: wgpu::BufferUsages::VERTEX | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    queue.write_buffer(&pos_buf, 0, bytemuck::cast_slice(&positions));
    queue.write_buffer(&col_buf, 0, bytemuck::cast_slice(&colors));
    queue.write_buffer(&idx_buf, 0, bytemuck::cast_slice(&indices));
    queue.write_buffer(&unaligned_buf, 0, &unaligned_verts);

    let tex = device.create_texture(&wgpu::TextureDescriptor {
        label: None,
        size: wgpu::Extent3d {
            width: 4,
            height: 4,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let view = tex.create_view(&Default::default());
    let readback = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 256 * 4,
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });

    let mut enc = device.create_command_encoder(&Default::default());
    {
        let mut rp = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: None,
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        rp.set_pipeline(&stage_in_pipe);
        rp.set_vertex_buffer(0, pos_buf.slice(..));
        rp.set_vertex_buffer(2, col_buf.slice(..));
        rp.set_index_buffer(idx_buf.slice(..), wgpu::IndexFormat::Uint32);
        rp.draw_indexed(0..3, 1, 0..1);

        rp.set_pipeline(&unaligned_pipe);
        rp.set_vertex_buffer(0, unaligned_buf.slice(..));
        rp.draw(0..3, 0..1);
    }
    enc.copy_texture_to_buffer(
        tex.as_image_copy(),
        wgpu::TexelCopyBufferInfo {
            buffer: &readback,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(256),
                rows_per_image: Some(4),
            },
        },
        wgpu::Extent3d {
            width: 4,
            height: 4,
            depth_or_array_layers: 1,
        },
    );
    queue.submit([enc.finish()]);
    let slice = readback.slice(..);
    let (tx, rx) = std::sync::mpsc::channel();
    slice.map_async(wgpu::MapMode::Read, move |r| {
        let _ = tx.send(r);
    });
    let _ = device.poll(wgpu::PollType::wait_indefinitely());
    rx.recv().unwrap().unwrap();
    let mapped = slice.get_mapped_range().unwrap();
    // Bottom-left pixel (0, 3) is inside left triangle -> red from sparse stage_in streams.
    assert_eq!(&mapped[3 * 256..3 * 256 + 4], &[255, 0, 0, 255]);
    // Bottom-right pixel (3, 3) is inside right triangle -> blue from unaligned fallback path.
    assert_eq!(&mapped[3 * 256 + 12..3 * 256 + 16], &[0, 0, 255, 255]);
}

#[test]
fn sizes_slot_invalidated_when_other_pipeline_overwrites_buffer_slot() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };

    // P1 uses 2 buffer bindings (slots 0 and 1), so Metal places `_buffer_sizes` at slot 2.
    // P2 uses 3 buffer bindings (slots 0, 1, 2), overwriting Metal buffer slot 2 with a real
    // buffer. Switching P1 -> P2 -> P1 inside the same compute pass and inside the same render
    // pass must re-upload P1's `_buffer_sizes` at slot 2 instead of trusting the stale cache.
    let p1_cs = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("p1 cs sizes"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
@group(0) @binding(0) var<storage, read> data: array<u32>;
@group(0) @binding(1) var<storage, read_write> out: array<u32>;

@compute @workgroup_size(1)
fn main() {
    let len = arrayLength(&data);
    out[0] = out[0] + len;
    out[1] = len;
}
"#
            .into(),
        ),
    });
    let p2_cs = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("p2 cs overwrite slot 2"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
@group(0) @binding(0) var<storage, read> b0: array<u32>;
@group(0) @binding(1) var<storage, read> b1: array<u32>;
@group(0) @binding(2) var<storage, read_write> b2: array<u32>;

@compute @workgroup_size(1)
fn main() {
    b2[0] = b0[0] + b1[0];
}
"#
            .into(),
        ),
    });

    let pipe1 = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some("p1 cs"),
        layout: None,
        module: &p1_cs,
        entry_point: Some("main"),
        compilation_options: Default::default(),
        cache: None,
    });
    let pipe2 = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some("p2 cs"),
        layout: None,
        module: &p2_cs,
        entry_point: Some("main"),
        compilation_options: Default::default(),
        cache: None,
    });

    // `data` has 7 u32 elements (28 bytes) -> `arrayLength(&data)` must equal 7 both times.
    let data_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 28,
        usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let out_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 16,
        usage: wgpu::BufferUsages::STORAGE
            | wgpu::BufferUsages::COPY_SRC
            | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let scratch_buf = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 16,
        usage: wgpu::BufferUsages::STORAGE | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    // Put a non-7 sentinel in `scratch_buf` so reading slot 2 as `_buffer_sizes` would return != 7.
    queue.write_buffer(&data_buf, 0, bytemuck::cast_slice(&[1u32; 7]));
    queue.write_buffer(&out_buf, 0, bytemuck::cast_slice(&[0u32; 4]));
    queue.write_buffer(
        &scratch_buf,
        0,
        bytemuck::cast_slice(&[0xDEAD_BEEFu32, 0x1234_5678, 0, 0]),
    );

    let bg1 = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &pipe1.get_bind_group_layout(0),
        entries: &[
            wgpu::BindGroupEntry {
                binding: 0,
                resource: data_buf.as_entire_binding(),
            },
            wgpu::BindGroupEntry {
                binding: 1,
                resource: out_buf.as_entire_binding(),
            },
        ],
    });
    let bg2 = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &pipe2.get_bind_group_layout(0),
        entries: &[
            wgpu::BindGroupEntry {
                binding: 0,
                resource: data_buf.as_entire_binding(),
            },
            wgpu::BindGroupEntry {
                binding: 1,
                resource: data_buf.as_entire_binding(),
            },
            wgpu::BindGroupEntry {
                binding: 2,
                resource: scratch_buf.as_entire_binding(),
            },
        ],
    });

    // Also test P1 -> P2 -> P1 in a single render pass (fragment stage sizes_slot = 1 overwritten
    // by P2's 2-buffer bind group).
    let rp1_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("p1 rp sizes"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
@group(0) @binding(0) var<storage, read> data: array<u32>;

@vertex
fn vs(@builtin(vertex_index) idx: u32) -> @builtin(position) vec4<f32> {
    var pos = array<vec2<f32>, 3>(vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
    return vec4<f32>(pos[idx], 0.0, 1.0);
}
@fragment
fn fs() -> @location(0) vec4<f32> {
    let len = arrayLength(&data);
    return vec4<f32>(f32(len) / 255.0, 0.0, 0.0, 1.0);
}
"#
            .into(),
        ),
    });
    let rp2_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("p2 rp overwrite slot 1"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
@group(0) @binding(0) var<storage, read> b0: array<u32>;
@group(0) @binding(1) var<storage, read> b1: array<u32>;

@vertex
fn vs(@builtin(vertex_index) idx: u32) -> @builtin(position) vec4<f32> {
    var pos = array<vec2<f32>, 3>(vec2(-1.0, -1.0), vec2(3.0, -1.0), vec2(-1.0, 3.0));
    return vec4<f32>(pos[idx], 0.0, 1.0);
}
@fragment
fn fs() -> @location(0) vec4<f32> {
    let _v = b0[0] + b1[0];
    return vec4<f32>(0.0, 1.0, 0.0, 1.0);
}
"#
            .into(),
        ),
    });
    let rpipe1 = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: Some("rp1"),
        layout: None,
        vertex: wgpu::VertexState {
            module: &rp1_shader,
            entry_point: Some("vs"),
            compilation_options: Default::default(),
            buffers: &[],
        },
        fragment: Some(wgpu::FragmentState {
            module: &rp1_shader,
            entry_point: Some("fs"),
            compilation_options: Default::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format: wgpu::TextureFormat::Rgba8Unorm,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        primitive: wgpu::PrimitiveState::default(),
        depth_stencil: None,
        multisample: wgpu::MultisampleState::default(),
        multiview_mask: None,
        cache: None,
    });
    let rpipe2 = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
        label: Some("rp2"),
        layout: None,
        vertex: wgpu::VertexState {
            module: &rp2_shader,
            entry_point: Some("vs"),
            compilation_options: Default::default(),
            buffers: &[],
        },
        fragment: Some(wgpu::FragmentState {
            module: &rp2_shader,
            entry_point: Some("fs"),
            compilation_options: Default::default(),
            targets: &[Some(wgpu::ColorTargetState {
                format: wgpu::TextureFormat::Rgba8Unorm,
                blend: None,
                write_mask: wgpu::ColorWrites::ALL,
            })],
        }),
        primitive: wgpu::PrimitiveState::default(),
        depth_stencil: None,
        multisample: wgpu::MultisampleState::default(),
        multiview_mask: None,
        cache: None,
    });
    let rbg1 = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &rpipe1.get_bind_group_layout(0),
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: data_buf.as_entire_binding(),
        }],
    });
    let rbg2 = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &rpipe2.get_bind_group_layout(0),
        entries: &[
            wgpu::BindGroupEntry {
                binding: 0,
                resource: data_buf.as_entire_binding(),
            },
            wgpu::BindGroupEntry {
                binding: 1,
                resource: scratch_buf.as_entire_binding(),
            },
        ],
    });

    let tex = device.create_texture(&wgpu::TextureDescriptor {
        label: None,
        size: wgpu::Extent3d {
            width: 2,
            height: 2,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let view = tex.create_view(&Default::default());
    let cs_readback = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 16,
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });
    let rp_readback = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 256 * 2,
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });

    let mut enc = device.create_command_encoder(&Default::default());
    {
        let mut cp = enc.begin_compute_pass(&Default::default());
        cp.set_pipeline(&pipe1);
        cp.set_bind_group(0, &bg1, &[]);
        cp.dispatch_workgroups(1, 1, 1);

        cp.set_pipeline(&pipe2);
        cp.set_bind_group(0, &bg2, &[]);
        cp.dispatch_workgroups(1, 1, 1);

        // Switching back to P1 must re-upload `_buffer_sizes` at slot 2.
        cp.set_pipeline(&pipe1);
        cp.set_bind_group(0, &bg1, &[]);
        cp.dispatch_workgroups(1, 1, 1);
    }
    {
        let mut rp = enc.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: None,
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        rp.set_pipeline(&rpipe1);
        rp.set_bind_group(0, &rbg1, &[]);
        rp.draw(0..3, 0..1);

        rp.set_pipeline(&rpipe2);
        rp.set_bind_group(0, &rbg2, &[]);
        rp.draw(0..3, 0..1);

        // Switching back to RP1 must re-upload fragment `_buffer_sizes` at slot 1.
        rp.set_pipeline(&rpipe1);
        rp.set_bind_group(0, &rbg1, &[]);
        rp.draw(0..3, 0..1);
    }
    enc.copy_buffer_to_buffer(&out_buf, 0, &cs_readback, 0, 16);
    enc.copy_texture_to_buffer(
        tex.as_image_copy(),
        wgpu::TexelCopyBufferInfo {
            buffer: &rp_readback,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(256),
                rows_per_image: Some(2),
            },
        },
        wgpu::Extent3d {
            width: 2,
            height: 2,
            depth_or_array_layers: 1,
        },
    );
    queue.submit([enc.finish()]);

    let read_buf = |buf: &wgpu::Buffer| -> Vec<u8> {
        let slice = buf.slice(..);
        let (tx, rx) = std::sync::mpsc::channel();
        slice.map_async(wgpu::MapMode::Read, move |r| {
            let _ = tx.send(r);
        });
        let _ = device.poll(wgpu::PollType::wait_indefinitely());
        rx.recv().unwrap().unwrap();
        slice.get_mapped_range().unwrap().to_vec()
    };
    let cs_bytes = read_buf(&cs_readback);
    let cs_words: &[u32] = bytemuck::cast_slice(&cs_bytes);
    assert_eq!(
        cs_words[0], 14,
        "compute P1 must observe arrayLength == 7 on both dispatches across P2 slot-2 overwrite"
    );
    assert_eq!(cs_words[1], 7);

    let rp_bytes = read_buf(&rp_readback);
    assert_eq!(
        &rp_bytes[0..4],
        &[7, 0, 0, 255],
        "render RP1 must observe arrayLength == 7 after RP2 overwrites fragment slot 1"
    );
}

#[test]
fn concurrent_compute_storage_texture_rebind_and_same_group_barriers() {
    let _guard = crate::gpu_test_lock();
    let Some((device, queue)) = new_gpu_device() else {
        return;
    };

    // Exercises storage-texture synchronization inside a single concurrent compute pass with
    // zero buffers bound:
    // 1. Rebound bind groups: Dispatch 1 writes `tex_a`, Dispatch 2 reads `tex_a` via a second
    //    bind group and writes `tex_b`.
    // 2. Reused bind group: Dispatches 3..6 reuse the exact same `read_write` bind group on
    //    `tex_b` without calling `set_bind_group` between dispatches.
    let write_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("stex write"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
@group(0) @binding(0) var dst: texture_storage_2d<r32uint, write>;

@compute @workgroup_size(8, 8)
fn main(@builtin(global_invocation_id) id: vec3<u32>) {
    textureStore(dst, vec2<i32>(id.xy), vec4<u32>(10u + id.x + id.y * 32u, 0u, 0u, 1u));
}
"#
            .into(),
        ),
    });
    let copy_add_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("stex copy add"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
@group(0) @binding(0) var src: texture_storage_2d<r32uint, read_write>;
@group(0) @binding(1) var dst: texture_storage_2d<r32uint, write>;

@compute @workgroup_size(8, 8)
fn main(@builtin(global_invocation_id) id: vec3<u32>) {
    let v = textureLoad(src, vec2<i32>(id.xy)).x;
    textureStore(dst, vec2<i32>(id.xy), vec4<u32>(v + 5u, 0u, 0u, 1u));
}
"#
            .into(),
        ),
    });
    let accum_shader = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: Some("stex in-place accum"),
        source: wgpu::ShaderSource::Wgsl(
            r#"
@group(0) @binding(0) var rw: texture_storage_2d<r32uint, read_write>;

@compute @workgroup_size(8, 8)
fn main(@builtin(global_invocation_id) id: vec3<u32>) {
    let v = textureLoad(rw, vec2<i32>(id.xy)).x;
    textureStore(rw, vec2<i32>(id.xy), vec4<u32>(v * 2u + 1u, 0u, 0u, 1u));
}
"#
            .into(),
        ),
    });

    let write_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: None,
        layout: None,
        module: &write_shader,
        entry_point: Some("main"),
        compilation_options: Default::default(),
        cache: None,
    });
    let copy_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: None,
        layout: None,
        module: &copy_add_shader,
        entry_point: Some("main"),
        compilation_options: Default::default(),
        cache: None,
    });
    let accum_pipe = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: None,
        layout: None,
        module: &accum_shader,
        entry_point: Some("main"),
        compilation_options: Default::default(),
        cache: None,
    });

    let desc = wgpu::TextureDescriptor {
        label: None,
        size: wgpu::Extent3d {
            width: 32,
            height: 32,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::R32Uint,
        usage: wgpu::TextureUsages::STORAGE_BINDING | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    };
    let tex_a = device.create_texture(&desc);
    let tex_b = device.create_texture(&desc);
    let view_a = tex_a.create_view(&Default::default());
    let view_b = tex_b.create_view(&Default::default());

    let bg_write = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &write_pipe.get_bind_group_layout(0),
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: wgpu::BindingResource::TextureView(&view_a),
        }],
    });
    let bg_copy = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &copy_pipe.get_bind_group_layout(0),
        entries: &[
            wgpu::BindGroupEntry {
                binding: 0,
                resource: wgpu::BindingResource::TextureView(&view_a),
            },
            wgpu::BindGroupEntry {
                binding: 1,
                resource: wgpu::BindingResource::TextureView(&view_b),
            },
        ],
    });
    let bg_accum = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: None,
        layout: &accum_pipe.get_bind_group_layout(0),
        entries: &[wgpu::BindGroupEntry {
            binding: 0,
            resource: wgpu::BindingResource::TextureView(&view_b),
        }],
    });

    let readback = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 256 * 32,
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });

    let mut enc = device.create_command_encoder(&Default::default());
    {
        let mut cp = enc.begin_compute_pass(&Default::default());
        cp.set_pipeline(&write_pipe);
        cp.set_bind_group(0, &bg_write, &[]);
        cp.dispatch_workgroups(4, 4, 1);

        cp.set_pipeline(&copy_pipe);
        cp.set_bind_group(0, &bg_copy, &[]);
        cp.dispatch_workgroups(4, 4, 1);

        // Reuse the same bind group across 4 back-to-back read_write dispatches.
        cp.set_pipeline(&accum_pipe);
        cp.set_bind_group(0, &bg_accum, &[]);
        for _ in 0..4 {
            cp.dispatch_workgroups(4, 4, 1);
        }
    }
    enc.copy_texture_to_buffer(
        tex_b.as_image_copy(),
        wgpu::TexelCopyBufferInfo {
            buffer: &readback,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(256),
                rows_per_image: Some(32),
            },
        },
        wgpu::Extent3d {
            width: 32,
            height: 32,
            depth_or_array_layers: 1,
        },
    );
    queue.submit([enc.finish()]);

    let slice = readback.slice(..);
    let (tx, rx) = std::sync::mpsc::channel();
    slice.map_async(wgpu::MapMode::Read, move |r| {
        let _ = tx.send(r);
    });
    let _ = device.poll(wgpu::PollType::wait_indefinitely());
    rx.recv().unwrap().unwrap();
    let mapped = slice.get_mapped_range().unwrap();
    for y in 0..32u32 {
        let row: &[u32] =
            bytemuck::cast_slice(&mapped[(y as usize) * 256..(y as usize) * 256 + 32 * 4]);
        for x in 0..32u32 {
            let mut expected = 10u32 + x + y * 32 + 5;
            for _ in 0..4 {
                expected = expected * 2 + 1;
            }
            assert_eq!(
                row[x as usize], expected,
                "storage texture hazard mismatch at ({x}, {y})"
            );
        }
    }
}
