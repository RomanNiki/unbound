//! Pipeline layouts the renderer makes, on the machine's real GPU device (skipped without one):
//! a program that does not read the main texture group leaves group 2 out of its layout, while
//! the draw still binds the main group there (`compiled.rs`, `executor.rs`).
use wgpu::util::DeviceExt;

/// A device of each of the machine's backends that has an adapter (Vulkan, Metal, OpenGL),
/// with the backend's name.
fn devices() -> Vec<(&'static str, wgpu::Device, wgpu::Queue)> {
    let mut out = Vec::new();
    for (name, backends) in [
        ("Vulkan", wgpu::Backends::VULKAN),
        ("Metal", wgpu::Backends::METAL),
        ("OpenGL", wgpu::Backends::GL),
    ] {
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Some(adapter) = crate::device::block_on(instance.enumerate_adapters(backends))
            .into_iter()
            .next()
        else {
            continue;
        };
        if let Ok((device, queue)) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                label: Some("layout test"),
                required_features: wgpu::Features::empty(),
                required_limits: adapter.limits(),
                ..Default::default()
            }))
        {
            out.push((name, device, queue));
        }
    }
    out
}

fn texel(device: &wgpu::Device, queue: &wgpu::Queue, rgba: [u8; 4]) -> wgpu::TextureView {
    device
        .create_texture_with_data(
            queue,
            &wgpu::TextureDescriptor {
                label: None,
                size: wgpu::Extent3d {
                    width: 1,
                    height: 1,
                    depth_or_array_layers: 1,
                },
                mip_level_count: 1,
                sample_count: 1,
                dimension: wgpu::TextureDimension::D2,
                format: wgpu::TextureFormat::Rgba8Unorm,
                usage: wgpu::TextureUsages::TEXTURE_BINDING,
                view_formats: &[],
            },
            wgpu::util::TextureDataOrder::LayerMajor,
            &rgba,
        )
        .create_view(&Default::default())
}

fn entry(binding: u32, ty: wgpu::BindingType) -> wgpu::BindGroupLayoutEntry {
    wgpu::BindGroupLayoutEntry {
        binding,
        visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
        ty,
        count: None,
    }
}

const TEXTURE: wgpu::BindingType = wgpu::BindingType::Texture {
    sample_type: wgpu::TextureSampleType::Float { filterable: true },
    view_dimension: wgpu::TextureViewDimension::D2,
    multisampled: false,
};
const SAMPLER: wgpu::BindingType = wgpu::BindingType::Sampler(wgpu::SamplerBindingType::Filtering);

/// The shader of both programs: a full-screen triangle, and a color from the uniform (group 0),
/// a texture (group 1) and a storage buffer (group 3), or (`main`) the main texture (group 2).
const SHADER: &str = r#"
@group(0) @binding(0) var<uniform> u: vec4f;
@group(1) @binding(0) var t: texture_2d<f32>;
@group(1) @binding(1) var s: sampler;
@group(2) @binding(0) var main_t: texture_2d<f32>;
@group(2) @binding(1) var main_s: sampler;
@group(3) @binding(0) var<storage, read> b: vec4f;
@vertex fn vs(@builtin(vertex_index) i: u32) -> @builtin(position) vec4f {
    let p = vec2f(f32((i << 1u) & 2u), f32(i & 2u));
    return vec4f(p * 2.0 - 1.0, 0.0, 1.0);
}
@fragment fn without_main() -> @location(0) vec4f {
    return u + textureSample(t, s, vec2f(0.5)) + b;
}
@fragment fn main() -> @location(0) vec4f {
    return textureSample(main_t, main_s, vec2f(0.5));
}
"#;

/// A program whose layout has no group 2 draws with the main group bound there, right after a
/// program that reads it, in one pass, on each of the machine's backends: its groups 0, 1 and 3
/// are its own (the backends that number bindings across groups, Metal and OpenGL, number past
/// the gap; on Vulkan they are set again after the gap, vendor/wgpu-sampler/PATCHES.md) and
/// nothing fails validation.
#[test]
fn a_layout_without_the_main_group_draws_beside_one_with_it() {
    let _gpu_lock = crate::gpu_test_lock();
    let devices = devices();
    if devices.is_empty() {
        eprintln!("skipped: no GPU adapter");
    }
    for (backend, device, queue) in devices {
        if device.limits().max_storage_buffers_per_shader_stage == 0 {
            eprintln!("skipped on {backend}: the device binds no storage buffers");
            continue;
        }
        let drawn = draw_beside(&device, &queue);
        let expected = [64, 128, 191, 255];
        assert!(
            drawn
                .iter()
                .zip(expected)
                .all(|(&d, e)| (d as i32 - e).abs() <= 1),
            "{backend}: {drawn:?}"
        );
    }
}

/// The pixel the program without the main group drew, after the one with it drew beside it.
fn draw_beside(device: &wgpu::Device, queue: &wgpu::Queue) -> [u8; 4] {
    let scope = device.push_error_scope(wgpu::ErrorFilter::Validation);
    let module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
        label: None,
        source: wgpu::ShaderSource::Wgsl(SHADER.into()),
    });
    let uniform_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: None,
        entries: &[entry(
            0,
            wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Uniform,
                has_dynamic_offset: false,
                min_binding_size: None,
            },
        )],
    });
    let texture_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: None,
        entries: &[entry(0, TEXTURE), entry(1, SAMPLER)],
    });
    // Read by the fragment stage only (a vertex stage's storage buffers are a downlevel feature).
    let buffer_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: None,
        entries: &[wgpu::BindGroupLayoutEntry {
            visibility: wgpu::ShaderStages::FRAGMENT,
            ..entry(
                0,
                wgpu::BindingType::Buffer {
                    ty: wgpu::BufferBindingType::Storage { read_only: true },
                    has_dynamic_offset: false,
                    min_binding_size: None,
                },
            )
        }],
    });
    let pipeline = |entry_point: &str, groups: &[Option<&wgpu::BindGroupLayout>]| {
        let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: None,
            bind_group_layouts: groups,
            immediate_size: 0,
        });
        device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: None,
            layout: Some(&layout),
            vertex: wgpu::VertexState {
                module: &module,
                entry_point: Some("vs"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            fragment: Some(wgpu::FragmentState {
                module: &module,
                entry_point: Some(entry_point),
                compilation_options: Default::default(),
                targets: &[Some(wgpu::TextureFormat::Rgba8Unorm.into())],
            }),
            primitive: Default::default(),
            depth_stencil: None,
            multisample: Default::default(),
            multiview_mask: None,
            cache: None,
        })
    };
    // The program reading the main group, and one whose layout leaves it out.
    let with_main = pipeline(
        "main",
        &[
            Some(&uniform_layout),
            Some(&texture_layout),
            Some(&texture_layout),
            Some(&buffer_layout),
        ],
    );
    let without_main = pipeline(
        "without_main",
        &[
            Some(&uniform_layout),
            Some(&texture_layout),
            None,
            Some(&buffer_layout),
        ],
    );
    let sampler = device.create_sampler(&Default::default());
    let buffer = |usage, data: [f32; 4]| {
        device.create_buffer_init(&wgpu::util::BufferInitDescriptor {
            label: None,
            contents: bytemuck::cast_slice(&data),
            usage,
        })
    };
    let uniform = buffer(wgpu::BufferUsages::UNIFORM, [0.25, 0.0, 0.0, 0.0]);
    let storage = buffer(wgpu::BufferUsages::STORAGE, [0.0, 0.0, 0.75, 1.0]);
    let bind = |layout: &wgpu::BindGroupLayout, entries: &[wgpu::BindingResource]| {
        let entries: Vec<_> = entries
            .iter()
            .enumerate()
            .map(|(k, resource)| wgpu::BindGroupEntry {
                binding: k as u32,
                resource: resource.clone(),
            })
            .collect();
        device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: None,
            layout,
            entries: &entries,
        })
    };
    let own_texture = texel(device, queue, [0, 128, 0, 0]);
    let main_texture = texel(device, queue, [255, 0, 255, 255]);
    let uniform_group = bind(&uniform_layout, &[uniform.as_entire_binding()]);
    let texture_group = bind(
        &texture_layout,
        &[
            wgpu::BindingResource::TextureView(&own_texture),
            wgpu::BindingResource::Sampler(&sampler),
        ],
    );
    let main_group = bind(
        &texture_layout,
        &[
            wgpu::BindingResource::TextureView(&main_texture),
            wgpu::BindingResource::Sampler(&sampler),
        ],
    );
    let buffer_group = bind(&buffer_layout, &[storage.as_entire_binding()]);
    let target = device.create_texture(&wgpu::TextureDescriptor {
        label: None,
        size: wgpu::Extent3d {
            width: 2,
            height: 1,
            depth_or_array_layers: 1,
        },
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format: wgpu::TextureFormat::Rgba8Unorm,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let view = target.create_view(&Default::default());
    let mut encoder = device.create_command_encoder(&Default::default());
    {
        let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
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
        // As the executor binds them: every group for every draw, the main group at 2.
        for (x, pipeline) in [(0.0, &with_main), (1.0, &without_main)] {
            pass.set_viewport(x, 0.0, 1.0, 1.0, 0.0, 1.0);
            pass.set_pipeline(pipeline);
            pass.set_bind_group(0, &uniform_group, &[]);
            pass.set_bind_group(1, &texture_group, &[]);
            pass.set_bind_group(2, &main_group, &[]);
            pass.set_bind_group(3, &buffer_group, &[]);
            pass.draw(0..3, 0..1);
        }
    }
    let readback = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: 256,
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });
    encoder.copy_texture_to_buffer(
        target.as_image_copy(),
        wgpu::TexelCopyBufferInfo {
            buffer: &readback,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(256),
                rows_per_image: None,
            },
        },
        wgpu::Extent3d {
            width: 2,
            height: 1,
            depth_or_array_layers: 1,
        },
    );
    queue.submit([encoder.finish()]);
    readback
        .slice(..)
        .map_async(wgpu::MapMode::Read, |r| r.unwrap());
    device.poll(wgpu::PollType::wait_indefinitely()).unwrap();
    if let Some(error) = crate::device::block_on(scope.pop()) {
        panic!("{error}");
    }
    let data = readback.slice(..).get_mapped_range().unwrap();
    // The main texture where its program drew; the uniform, own texture and buffer where the
    // program without the main group drew.
    assert_eq!(data[0..4], [255, 0, 255, 255]);
    data[4..8].try_into().unwrap()
}

#[test]
fn native_tessellation_runs_on_vulkan_and_opengl() {
    let _gpu_lock = crate::gpu_test_lock();
    let hlsl = r#"
#pragma target 4.6
#pragma vertex vert
#pragma hull hull
#pragma domain domain
#pragma fragment frag
struct CP { float4 vertex : INTERNALTESSPOS; };
struct Factors { float edge[3] : SV_TessFactor; float inside : SV_InsideTessFactor; };
struct d2f { float4 pos : SV_POSITION; float4 col : COLOR0; };
CP vert(uint vid : SV_VertexID) {
    float2 pts[3] = { float2(-1, -1), float2(3, -1), float2(-1, 3) };
    CP o; o.vertex = float4(pts[vid], 0, 1); return o;
}
Factors pc(InputPatch<CP, 3> p) {
    Factors f; f.edge[0] = 2; f.edge[1] = 2; f.edge[2] = 2; f.inside = 2; return f;
}
[domain("tri")]
[partitioning("integer")]
[outputtopology("triangle_cw")]
[patchconstantfunc("pc")]
[outputcontrolpoints(3)]
CP hull(InputPatch<CP, 3> p, uint id : SV_OutputControlPointID) { return p[id]; }
[domain("tri")]
d2f domain(Factors f, OutputPatch<CP, 3> p, float3 b : SV_DomainLocation) {
    d2f o;
    o.pos = p[0].vertex * b.x + p[1].vertex * b.y + p[2].vertex * b.z;
    o.col = float4(0.25, 0.75, 1.0, 1.0);
    return o;
}
float4 frag(d2f i) : SV_Target { return i.col; }
"#;
    let program = unbound_shaders::Program {
        source: hlsl.into(),
        file: std::path::PathBuf::from("tess_gpu_test.shader"),
        cg: false,
        light_mode: None,
    };
    for (name, device, queue) in devices() {
        if !device.supports_native_tessellation_shaders() {
            continue;
        }
        let opengl = name == "OpenGL";
        let gfx_dev = if opengl {
            unbound_compat::GraphicsDevice::OpenGLCore
        } else {
            unbound_compat::GraphicsDevice::Vulkan
        };
        let settings = unbound_shaders::Settings {
            unity_version: 600000,
            device: gfx_dev,
            opengl_shading_language: opengl,
            ..Default::default()
        };
        let mut compiler = unbound_shaders::ShaderCompiler::new(settings).unwrap();
        let compiled = compiler.compile(&program, &[], true).unwrap();
        let ns = compiled.native_stages.as_ref().expect("native stages");
        let placeholder = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("placeholder"),
            source: wgpu::ShaderSource::Wgsl(
                "@vertex fn vs() -> @builtin(position) vec4<f32> { return vec4<f32>(0.0); }\n\
                 @fragment fn fs() -> @location(0) vec4<f32> { return vec4<f32>(0.0); }\n"
                    .into(),
            ),
        });
        let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: None,
            bind_group_layouts: &[],
            immediate_size: 0,
        });
        let to_hal = |s: &unbound_shaders::stages::NativeSpirv| wgpu::NativeSpirvStage {
            words: s.words.clone(),
            entry_point: s.entry_point.clone(),
            gl_binding_remaps: s.gl_binding_remaps.clone(),
        };
        let native = wgpu::NativeGraphicsStages {
            vertex: to_hal(&ns.vertex),
            hull: ns.hull.as_ref().map(to_hal),
            domain: ns.domain.as_ref().map(to_hal),
            geometry: ns.geometry.as_ref().map(to_hal),
            fragment: Some(to_hal(&ns.fragment)),
            patch_control_points: ns.patch_control_points,
            gl_sampler_pairs: ns.gl_sampler_pairs.clone(),
        };
        let desc = wgpu::RenderPipelineDescriptor {
            label: Some("native tess test"),
            layout: Some(&layout),
            vertex: wgpu::VertexState {
                module: &placeholder,
                entry_point: Some("vs"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            fragment: Some(wgpu::FragmentState {
                module: &placeholder,
                entry_point: Some("fs"),
                compilation_options: Default::default(),
                targets: &[Some(wgpu::TextureFormat::Rgba8Unorm.into())],
            }),
            primitive: wgpu::PrimitiveState {
                cull_mode: None,
                ..Default::default()
            },
            depth_stencil: None,
            multisample: Default::default(),
            multiview_mask: None,
            cache: None,
        };
        let scope = device.push_error_scope(wgpu::ErrorFilter::Validation);
        let pipeline = device
            .create_render_pipeline_native_stages(&desc, &native)
            .expect("native tessellation pipeline");
        let target = device.create_texture(&wgpu::TextureDescriptor {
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
        let view = target.create_view(&Default::default());
        let mut encoder = device.create_command_encoder(&Default::default());
        {
            let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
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
            pass.set_pipeline(&pipeline);
            pass.draw(0..3, 0..1);
        }
        let readback = device.create_buffer(&wgpu::BufferDescriptor {
            label: None,
            size: 1024,
            usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
            mapped_at_creation: false,
        });
        encoder.copy_texture_to_buffer(
            target.as_image_copy(),
            wgpu::TexelCopyBufferInfo {
                buffer: &readback,
                layout: wgpu::TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(256),
                    rows_per_image: None,
                },
            },
            wgpu::Extent3d {
                width: 4,
                height: 4,
                depth_or_array_layers: 1,
            },
        );
        queue.submit([encoder.finish()]);
        readback
            .slice(..)
            .map_async(wgpu::MapMode::Read, |r| r.unwrap());
        device.poll(wgpu::PollType::wait_indefinitely()).unwrap();
        if let Some(error) = crate::device::block_on(scope.pop()) {
            panic!("{name}: {error}");
        }
        let data = readback.slice(..).get_mapped_range().unwrap();
        assert_eq!(
            &data[0..4],
            &[64, 191, 255, 255],
            "{name}: wrong tessellated pixel"
        );
    }
}

/// Geometry + conservative raster + `ZClip Off` + `ColorMask 0` fragment pass writing narrow
/// `RWTexture3D<float>` / `RWTexture2D<float2>` / `RWTexture2D<float3>` UAVs into 4-channel
/// `Rgba16Float` storage textures on both OpenGL Core and Vulkan (matches the URP APV voxelizer
/// `Hidden/ProbeVolume/VoxelizeScene` and `tests/projects/uavtextures` channel widening).
#[test]
fn native_geometry_stage_specializes_uav_storage_textures_and_widens_channels() {
    let _gpu_lock = crate::gpu_test_lock();
    let hlsl = r#"
#pragma vertex vert
#pragma geometry geom
#pragma fragment frag
RWTexture3D<float> _Out3D : register(u4);
RWTexture2D<float2> _Out2 : register(u5);
RWTexture2D<float3> _Out3 : register(u6);
struct v2g { float4 pos : SV_POSITION; float3 cellPos01 : TEXCOORD0; };
struct g2f {
    float4 pos : SV_POSITION;
    float3 cellPos01 : TEXCOORD0;
    nointerpolation float2 minMaxX : TEXCOORD1;
};
v2g vert(uint id : SV_VertexID) {
    float2 p[3] = { float2(-1, -1), float2(3, -1), float2(-1, 3) };
    v2g o;
    // Negative clip Z (-0.5) exercises ZClip Off / unclipped_depth on Vulkan & OpenGL.
    o.pos = float4(p[id], -0.5, 1.0);
    o.cellPos01 = float3(0.5, 0.5, 0.5);
    return o;
}
[maxvertexcount(3)]
void geom(triangle v2g inp[3], inout TriangleStream<g2f> stream) {
    float2 mm = float2(0.0, 1.0);
    for (int i = 0; i < 3; i++) {
        g2f o;
        o.pos = inp[i].pos;
        o.cellPos01 = inp[i].cellPos01;
        o.minMaxX = mm;
        stream.Append(o);
    }
}
float4 frag(g2f i) : SV_Target {
    if (i.cellPos01.x < i.minMaxX.x || i.cellPos01.x > i.minMaxX.y)
        return 0;
    _Out3D[uint3(1, 2, 3)] = 1.0;
    _Out2[uint2(0, 0)] = float2(0.25, 0.5);
    _Out3[uint2(0, 0)] = float3(0.25, 0.5, 0.75);
    return float4(i.cellPos01, 1.0);
}
"#;
    let program = unbound_shaders::Program {
        source: hlsl.into(),
        file: std::path::PathBuf::from("geom_uav_gpu_test.shader"),
        cg: false,
        light_mode: None,
    };

    for (name, backends) in [
        ("Vulkan", wgpu::Backends::VULKAN),
        ("OpenGL", wgpu::Backends::GL),
    ] {
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Some(adapter) = crate::device::block_on(instance.enumerate_adapters(backends))
            .into_iter()
            .next()
        else {
            continue;
        };
        let optional =
            wgpu::Features::CONSERVATIVE_RASTERIZATION | wgpu::Features::DEPTH_CLIP_CONTROL;
        let Ok((device, queue)) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                label: Some("geom uav test"),
                required_features: adapter.features() & optional,
                required_limits: adapter.limits(),
                ..Default::default()
            }))
        else {
            continue;
        };
        if !device.supports_native_geometry_shaders() {
            continue;
        }
        let opengl = name == "OpenGL";
        let gfx_dev = if opengl {
            unbound_compat::GraphicsDevice::OpenGLCore
        } else {
            unbound_compat::GraphicsDevice::Vulkan
        };
        let settings = unbound_shaders::Settings {
            unity_version: 600000,
            device: gfx_dev,
            opengl_shading_language: opengl,
            ..Default::default()
        };
        let mut compiler = unbound_shaders::ShaderCompiler::new(settings).unwrap();
        let compiled = compiler
            .compile_with_uav_formats(
                &program,
                &[],
                true,
                &[
                    (4, "Rgba16Float".into()),
                    (5, "Rgba16Float".into()),
                    (6, "Rgba16Float".into()),
                ],
            )
            .unwrap();
        assert_eq!(compiled.storage_textures.len(), 3);
        let ns = compiled.native_stages.as_ref().expect("native stages");

        let empty_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("empty"),
            entries: &[],
        });
        let empty_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("empty"),
            layout: &empty_bgl,
            entries: &[],
        });
        let buf_entries: Vec<_> = compiled
            .storage_textures
            .iter()
            .enumerate()
            .map(|(j, st)| wgpu::BindGroupLayoutEntry {
                binding: j as u32,
                visibility: wgpu::ShaderStages::FRAGMENT,
                ty: wgpu::BindingType::StorageTexture {
                    access: wgpu::StorageTextureAccess::WriteOnly,
                    format: wgpu::TextureFormat::Rgba16Float,
                    view_dimension: super::compiled::view_dimension(st.dim),
                },
                count: None,
            })
            .collect();
        let buf_bgl = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("uav storage"),
            entries: &buf_entries,
        });

        let tex3d = device.create_texture(&wgpu::TextureDescriptor {
            label: Some("uav 3d"),
            size: wgpu::Extent3d {
                width: 4,
                height: 4,
                depth_or_array_layers: 4,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D3,
            format: wgpu::TextureFormat::Rgba16Float,
            usage: wgpu::TextureUsages::STORAGE_BINDING | wgpu::TextureUsages::COPY_SRC,
            view_formats: &[],
        });
        let make_tex2d = |label: &str| {
            device.create_texture(&wgpu::TextureDescriptor {
                label: Some(label),
                size: wgpu::Extent3d {
                    width: 4,
                    height: 4,
                    depth_or_array_layers: 1,
                },
                mip_level_count: 1,
                sample_count: 1,
                dimension: wgpu::TextureDimension::D2,
                format: wgpu::TextureFormat::Rgba16Float,
                usage: wgpu::TextureUsages::STORAGE_BINDING | wgpu::TextureUsages::COPY_SRC,
                view_formats: &[],
            })
        };
        let tex2 = make_tex2d("uav 2ch");
        let tex3 = make_tex2d("uav 3ch");
        let v3d = tex3d.create_view(&Default::default());
        let v2 = tex2.create_view(&Default::default());
        let v3 = tex3.create_view(&Default::default());

        let bg_entries: Vec<_> = compiled
            .storage_textures
            .iter()
            .enumerate()
            .map(|(j, st)| wgpu::BindGroupEntry {
                binding: j as u32,
                resource: wgpu::BindingResource::TextureView(match st.register {
                    4 => &v3d,
                    5 => &v2,
                    6 => &v3,
                    other => panic!("unexpected UAV register {other}"),
                }),
            })
            .collect();
        let buf_bg = device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("uav bg"),
            layout: &buf_bgl,
            entries: &bg_entries,
        });

        let layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: None,
            bind_group_layouts: &[Some(&empty_bgl), Some(&empty_bgl), None, Some(&buf_bgl)],
            immediate_size: 0,
        });
        let placeholder = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("placeholder"),
            source: wgpu::ShaderSource::Wgsl(
                "@vertex fn vs() -> @builtin(position) vec4<f32> { return vec4<f32>(0.0); }\n\
                 @fragment fn fs() -> @location(0) vec4<f32> { return vec4<f32>(0.0); }\n"
                    .into(),
            ),
        });
        let to_hal = |s: &unbound_shaders::stages::NativeSpirv| wgpu::NativeSpirvStage {
            words: s.words.clone(),
            entry_point: s.entry_point.clone(),
            gl_binding_remaps: s.gl_binding_remaps.clone(),
        };
        let native = wgpu::NativeGraphicsStages {
            vertex: to_hal(&ns.vertex),
            hull: None,
            domain: None,
            geometry: ns.geometry.as_ref().map(to_hal),
            fragment: Some(to_hal(&ns.fragment)),
            patch_control_points: 0,
            gl_sampler_pairs: ns.gl_sampler_pairs.clone(),
        };
        let desc = wgpu::RenderPipelineDescriptor {
            label: Some("native geom uav test"),
            layout: Some(&layout),
            vertex: wgpu::VertexState {
                module: &placeholder,
                entry_point: Some("vs"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            fragment: Some(wgpu::FragmentState {
                module: &placeholder,
                entry_point: Some("fs"),
                compilation_options: Default::default(),
                targets: &[Some(wgpu::ColorTargetState {
                    format: wgpu::TextureFormat::Rgba8Unorm,
                    blend: None,
                    write_mask: wgpu::ColorWrites::empty(),
                })],
            }),
            primitive: wgpu::PrimitiveState {
                cull_mode: None,
                unclipped_depth: device
                    .features()
                    .contains(wgpu::Features::DEPTH_CLIP_CONTROL),
                conservative: device
                    .features()
                    .contains(wgpu::Features::CONSERVATIVE_RASTERIZATION),
                ..Default::default()
            },
            depth_stencil: None,
            multisample: Default::default(),
            multiview_mask: None,
            cache: None,
        };
        let scope = device.push_error_scope(wgpu::ErrorFilter::Validation);
        let pipeline = device
            .create_render_pipeline_native_stages(&desc, &native)
            .expect("native geometry UAV pipeline");

        let dummy_rt = device.create_texture(&wgpu::TextureDescriptor {
            label: Some("dummy rt"),
            size: wgpu::Extent3d {
                width: 4,
                height: 4,
                depth_or_array_layers: 1,
            },
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: wgpu::TextureFormat::Rgba8Unorm,
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT,
            view_formats: &[],
        });
        let dummy_view = dummy_rt.create_view(&Default::default());
        let mut encoder = device.create_command_encoder(&Default::default());
        {
            let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: None,
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: &dummy_view,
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
            pass.set_pipeline(&pipeline);
            pass.set_bind_group(0, &empty_bg, &[]);
            pass.set_bind_group(1, &empty_bg, &[]);
            pass.set_bind_group(3, &buf_bg, &[]);
            pass.draw(0..3, 0..1);
        }

        let read_texel = |tex: &wgpu::Texture, origin: wgpu::Origin3d| -> [u16; 4] {
            let mut enc = device.create_command_encoder(&Default::default());
            let buf = device.create_buffer(&wgpu::BufferDescriptor {
                label: None,
                size: 256,
                usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
                mapped_at_creation: false,
            });
            enc.copy_texture_to_buffer(
                wgpu::TexelCopyTextureInfo {
                    origin,
                    ..tex.as_image_copy()
                },
                wgpu::TexelCopyBufferInfo {
                    buffer: &buf,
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
            buf.slice(..).map_async(wgpu::MapMode::Read, |r| r.unwrap());
            device.poll(wgpu::PollType::wait_indefinitely()).unwrap();
            let raw = buf.slice(..).get_mapped_range().unwrap();
            [
                u16::from_le_bytes([raw[0], raw[1]]),
                u16::from_le_bytes([raw[2], raw[3]]),
                u16::from_le_bytes([raw[4], raw[5]]),
                u16::from_le_bytes([raw[6], raw[7]]),
            ]
        };

        queue.submit([encoder.finish()]);
        device.poll(wgpu::PollType::wait_indefinitely()).unwrap();
        if let Some(error) = crate::device::block_on(scope.pop()) {
            panic!("{name}: {error}");
        }

        // IEEE-754 binary16 bit patterns: 0.25=0x3400, 0.5=0x3800, 0.75=0x3A00, 1.0=0x3C00.
        let p3d = read_texel(&tex3d, wgpu::Origin3d { x: 1, y: 2, z: 3 });
        assert_eq!(
            p3d,
            [0x3C00, 0x3C00, 0x3C00, 0x3C00],
            "{name}: RWTexture3D<float> -> Rgba16Float must replicate .xxxx (including .a)"
        );
        let p2 = read_texel(&tex2, wgpu::Origin3d::ZERO);
        assert_eq!(
            p2,
            [0x3400, 0x3800, 0x3400, 0x3400],
            "{name}: RWTexture2D<float2> -> Rgba16Float must replicate .xyxx"
        );
        let p3 = read_texel(&tex3, wgpu::Origin3d::ZERO);
        assert_eq!(
            p3,
            [0x3400, 0x3800, 0x3A00, 0x3400],
            "{name}: RWTexture2D<float3> -> Rgba16Float must replicate .xyzx"
        );
    }
}
