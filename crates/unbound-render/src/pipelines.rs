//! Pipelines: a compiled program's per (Unity render state, topology, target), the viewport
//! clear and the present blit. Unity's enums map to wgpu's here.
use super::resources::{
    Topology, VERTEX_STREAM_BASE_ALL, VERTEX_STREAM_CUV, VERTEX_STREAM_EXTRA, VERTEX_STREAM_NT,
    VERTEX_STREAM_POS, VERTEX_STREAM_UV0, color_uv123_vertex_layout, extra_vertex_layout,
    nt_vertex_layout, pos_vertex_layout, uv0_vertex_layout,
};
use crate::materials::RenderState;
use crate::vulkan_pipeline_cache::VulkanPipelineCache;
use rustc_hash::FxHashMap as HashMap;
use std::sync::Arc;

pub const DEPTH_FORMAT: wgpu::TextureFormat = wgpu::TextureFormat::Depth24PlusStencil8;
/// One draw's uniform slot (dynamic offset alignment).
pub const DRAW_SLOT: u64 = 256;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct PipelineKey {
    pub state: RenderState,
    pub topology: Topology,
    /// A strip draw's index format (none for list topologies): a mesh's indices are 32-bit, a
    /// buffer's (`DrawIndices`) 16- or 32-bit.
    pub strip_index: Option<wgpu::IndexFormat>,
    /// The first color attachment's format (none for a depth-only render target).
    pub format: Option<wgpu::TextureFormat>,
    /// The target's depth buffer format (none: no depth buffer).
    pub depth: Option<wgpu::TextureFormat>,
    /// The target's MSAA samples.
    pub samples: u32,
    /// The global depth bias added to the pass's `Offset`: units, slope factor (`f32` bits).
    pub depth_bias: [u32; 2],
    /// The formats of the target's further colors (multiple render targets), in output order.
    pub extra: [Option<wgpu::TextureFormat>; 7],
    /// Native 16-bit packed Metal pixel format overrides per color attachment (slot 0..7).
    pub packed: [wgpu::MetalPackedFormat; 8],
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct ClearKey {
    /// The first color attachment's format (none for a depth-only render target).
    pub format: Option<wgpu::TextureFormat>,
    /// The target's further colors: a viewport clear clears the first (Unbound), leaving them.
    pub extra: [Option<wgpu::TextureFormat>; 7],
    /// Native 16-bit packed Metal pixel format overrides per color attachment (slot 0..7).
    pub packed: [wgpu::MetalPackedFormat; 8],
    pub depth: Option<wgpu::TextureFormat>,
    pub color: bool,
    pub clear_depth: bool,
    pub samples: u32,
}

pub struct Pipelines {
    clear_module: wgpu::ShaderModule,
    pub draw_layout: wgpu::BindGroupLayout,
    pub texture_layout: wgpu::BindGroupLayout,
    clear_layout: wgpu::PipelineLayout,
    pub blit_layout: wgpu::BindGroupLayout,
    blit_pipeline_layout: wgpu::PipelineLayout,
    blit_module: wgpu::ShaderModule,
    pipeline_cache: Option<Arc<VulkanPipelineCache>>,
    clears: HashMap<ClearKey, wgpu::RenderPipeline>,
    blits: HashMap<wgpu::TextureFormat, wgpu::RenderPipeline>,
}

fn texture_entry(binding: u32) -> wgpu::BindGroupLayoutEntry {
    wgpu::BindGroupLayoutEntry {
        binding,
        visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
        ty: wgpu::BindingType::Texture {
            sample_type: wgpu::TextureSampleType::Float { filterable: true },
            view_dimension: wgpu::TextureViewDimension::D2,
            multisampled: false,
        },
        count: None,
    }
}

fn sampler_entry(binding: u32) -> wgpu::BindGroupLayoutEntry {
    wgpu::BindGroupLayoutEntry {
        binding,
        visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
        ty: wgpu::BindingType::Sampler(wgpu::SamplerBindingType::Filtering),
        count: None,
    }
}

fn uniform_entry(binding: u32, dynamic: bool) -> wgpu::BindGroupLayoutEntry {
    wgpu::BindGroupLayoutEntry {
        binding,
        visibility: wgpu::ShaderStages::VERTEX_FRAGMENT,
        ty: wgpu::BindingType::Buffer {
            ty: wgpu::BufferBindingType::Uniform,
            has_dynamic_offset: dynamic,
            min_binding_size: None,
        },
        count: None,
    }
}

pub fn blend_factor(f: u8) -> wgpu::BlendFactor {
    use wgpu::BlendFactor::*;
    match f {
        0 => Zero,
        1 => One,
        2 => Dst,
        3 => Src,
        4 => OneMinusDst,
        5 => SrcAlpha,
        6 => OneMinusSrc,
        7 => DstAlpha,
        8 => OneMinusDstAlpha,
        9 => SrcAlphaSaturated,
        10 => OneMinusSrcAlpha,
        _ => One,
    }
}

pub fn blend_op(op: u8) -> wgpu::BlendOperation {
    match op {
        1 => wgpu::BlendOperation::Subtract,
        2 => wgpu::BlendOperation::ReverseSubtract,
        3 => wgpu::BlendOperation::Min,
        4 => wgpu::BlendOperation::Max,
        _ => wgpu::BlendOperation::Add,
    }
}

pub fn compare(c: u8) -> wgpu::CompareFunction {
    use wgpu::CompareFunction::*;
    match c {
        1 => Never,
        2 => Less,
        3 => Equal,
        4 => LessEqual,
        5 => Greater,
        6 => NotEqual,
        7 => GreaterEqual,
        _ => Always,
    }
}

pub fn stencil_op(op: u8) -> wgpu::StencilOperation {
    use wgpu::StencilOperation::*;
    match op {
        1 => Zero,
        2 => Replace,
        3 => IncrementClamp,
        4 => DecrementClamp,
        5 => Invert,
        6 => IncrementWrap,
        7 => DecrementWrap,
        _ => Keep,
    }
}

fn color_writes(mask: u8) -> wgpu::ColorWrites {
    let mut w = wgpu::ColorWrites::empty();
    if mask & 8 != 0 {
        w |= wgpu::ColorWrites::RED;
    }
    if mask & 4 != 0 {
        w |= wgpu::ColorWrites::GREEN;
    }
    if mask & 2 != 0 {
        w |= wgpu::ColorWrites::BLUE;
    }
    if mask & 1 != 0 {
        w |= wgpu::ColorWrites::ALPHA;
    }
    w
}

impl Pipelines {
    pub fn new(
        device: &wgpu::Device,
        pipeline_cache: Option<Arc<VulkanPipelineCache>>,
    ) -> Pipelines {
        let clear_module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("unbound clear"),
            source: wgpu::ShaderSource::Wgsl(include_str!("../shaders/clear.wgsl").into()),
        });
        let blit_module = device.create_shader_module(wgpu::ShaderModuleDescriptor {
            label: Some("unbound blit"),
            source: wgpu::ShaderSource::Wgsl(include_str!("../shaders/blit.wgsl").into()),
        });
        let draw_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("unbound draw"),
            entries: &[uniform_entry(0, true)],
        });
        let texture_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("unbound main texture"),
            entries: &[texture_entry(0), sampler_entry(1)],
        });
        let clear_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("unbound clear"),
            bind_group_layouts: &[Some(&draw_layout)],
            immediate_size: 0,
        });
        let blit_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
            label: Some("unbound blit"),
            entries: &[texture_entry(0), sampler_entry(1), uniform_entry(2, false)],
        });
        let blit_pipeline_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
            label: Some("unbound blit"),
            bind_group_layouts: &[Some(&blit_layout)],
            immediate_size: 0,
        });
        Pipelines {
            clear_module,
            draw_layout,
            texture_layout,
            clear_layout,
            blit_layout,
            blit_pipeline_layout,
            blit_module,
            pipeline_cache,
            clears: HashMap::default(),
            blits: HashMap::default(),
        }
    }

    /// Clears a camera's viewport (color, and depth with stencil) by drawing over it.
    pub fn clear(&mut self, device: &wgpu::Device, key: ClearKey) -> wgpu::RenderPipeline {
        if let Some(p) = self.clears.get(&key) {
            return p.clone();
        }
        let clear_targets: Vec<_> = key
            .format
            .into_iter()
            .map(|format| {
                Some(wgpu::ColorTargetState {
                    format,
                    blend: None,
                    write_mask: if key.color {
                        wgpu::ColorWrites::ALL
                    } else {
                        wgpu::ColorWrites::empty()
                    },
                })
            })
            .chain(key.extra.iter().flatten().map(|&format| {
                Some(wgpu::ColorTargetState {
                    format,
                    blend: None,
                    write_mask: wgpu::ColorWrites::empty(),
                })
            }))
            .collect();
        let desc = wgpu::RenderPipelineDescriptor {
            label: Some("unbound viewport clear"),
            layout: Some(&self.clear_layout),
            vertex: wgpu::VertexState {
                module: &self.clear_module,
                entry_point: Some("vs_clear"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            primitive: wgpu::PrimitiveState::default(),
            depth_stencil: key.depth.map(|format| {
                let face = wgpu::StencilFaceState {
                    compare: wgpu::CompareFunction::Always,
                    fail_op: wgpu::StencilOperation::Replace,
                    depth_fail_op: wgpu::StencilOperation::Replace,
                    pass_op: wgpu::StencilOperation::Replace,
                };
                wgpu::DepthStencilState {
                    format,
                    depth_write_enabled: Some(key.clear_depth),
                    depth_compare: Some(wgpu::CompareFunction::Always),
                    stencil: if format.has_stencil_aspect() {
                        wgpu::StencilState {
                            front: face,
                            back: face,
                            read_mask: 0xff,
                            write_mask: if key.clear_depth { 0xff } else { 0 },
                        }
                    } else {
                        wgpu::StencilState::default()
                    },
                    bias: wgpu::DepthBiasState::default(),
                }
            }),
            multisample: wgpu::MultisampleState {
                count: key.samples,
                ..Default::default()
            },
            fragment: key.format.map(|format| wgpu::FragmentState {
                module: &self.clear_module,
                entry_point: Some(match format.sample_type(None, None) {
                    Some(wgpu::TextureSampleType::Sint) => "fs_clear_signed",
                    Some(wgpu::TextureSampleType::Uint) => "fs_clear_unsigned",
                    _ => "fs_clear",
                }),
                compilation_options: Default::default(),
                targets: &clear_targets,
            }),
            multiview_mask: None,
            cache: self
                .pipeline_cache
                .as_deref()
                .map(VulkanPipelineCache::wgpu_cache_for_create),
        };
        let _pso_scope = crate::stage_profile::scope_pso();
        let pipeline = if key
            .packed
            .iter()
            .any(|&p| p != wgpu::MetalPackedFormat::None)
        {
            device
                .create_render_pipeline_metal_packed(&desc, &key.packed)
                .unwrap_or_else(|| device.create_render_pipeline(&desc))
        } else {
            device.create_render_pipeline(&desc)
        };
        drop(_pso_scope);
        self.clears.insert(key, pipeline.clone());
        pipeline
    }

    pub fn blit_cached(&self, format: wgpu::TextureFormat) -> Option<wgpu::RenderPipeline> {
        self.blits.get(&format).cloned()
    }

    pub fn blit(
        &mut self,
        device: &wgpu::Device,
        format: wgpu::TextureFormat,
    ) -> wgpu::RenderPipeline {
        if let Some(p) = self.blits.get(&format) {
            return p.clone();
        }
        let _pso_scope = crate::stage_profile::scope_pso();
        let pipeline = device.create_render_pipeline(&wgpu::RenderPipelineDescriptor {
            label: Some("unbound present"),
            layout: Some(&self.blit_pipeline_layout),
            vertex: wgpu::VertexState {
                module: &self.blit_module,
                entry_point: Some("vs_blit"),
                compilation_options: Default::default(),
                buffers: &[],
            },
            primitive: wgpu::PrimitiveState::default(),
            depth_stencil: None,
            multisample: wgpu::MultisampleState::default(),
            fragment: Some(wgpu::FragmentState {
                module: &self.blit_module,
                entry_point: Some("fs_blit"),
                compilation_options: Default::default(),
                targets: &[Some(wgpu::ColorTargetState {
                    format,
                    blend: None,
                    write_mask: wgpu::ColorWrites::ALL,
                })],
            }),
            multiview_mask: None,
            cache: self
                .pipeline_cache
                .as_deref()
                .map(VulkanPipelineCache::wgpu_cache_for_create),
        });
        drop(_pso_scope);
        self.blits.insert(format, pipeline.clone());
        pipeline
    }
}

/// Extracts all `@location(N)` numbers occurring in `slice`, calling `record(n)` for each.
fn scan_wgsl_locations(slice: &str, mut record: impl FnMut(u32)) {
    let bytes = slice.as_bytes();
    let mut i = 0;
    while let Some(rel) = slice[i..].find("@location(") {
        let mut p = i + rel + "@location(".len();
        while p < bytes.len() && bytes[p].is_ascii_whitespace() {
            p += 1;
        }
        let start = p;
        while p < bytes.len() && bytes[p].is_ascii_digit() {
            p += 1;
        }
        if p > start
            && let Ok(loc) = slice[start..p].parse::<u32>()
        {
            record(loc);
        }
        i = p;
    }
}

/// Computes the exact 5-bit vertex stream mask (`VERTEX_STREAM_*`) read by `wgsl`'s vertex entry
/// point, falling back conservatively to all base streams (plus extra if `extra_vertex_inputs`) if
/// the shader is not WGSL or cannot be inspected.
pub fn vertex_stream_mask(wgsl: &str, vertex_inputs: bool, extra_vertex_inputs: bool) -> u8 {
    if !vertex_inputs {
        return 0;
    }
    let fallback = VERTEX_STREAM_BASE_ALL
        | if extra_vertex_inputs {
            VERTEX_STREAM_EXTRA
        } else {
            0
        };
    let Some(at) = wgsl.find("@vertex") else {
        return fallback;
    };
    let after = &wgsl[at..];
    let Some(fn_pos) = after.find("fn ") else {
        return fallback;
    };
    let sig = &after[fn_pos..];
    let Some(open) = sig.find('(') else {
        return fallback;
    };
    // Find matching closing `)` for the entry-point parameter list.
    let mut depth = 0usize;
    let mut close = None;
    for (idx, b) in sig[open..].bytes().enumerate() {
        match b {
            b'(' => depth += 1,
            b')' => {
                depth -= 1;
                if depth == 0 {
                    close = Some(open + idx);
                    break;
                }
            }
            _ => {}
        }
    }
    let Some(close) = close else {
        return fallback;
    };
    let params = &sig[open + 1..close];
    let mut mask = 0u8;
    let mut record = |loc: u32| match loc {
        0 => mask |= VERTEX_STREAM_POS,
        4 => mask |= VERTEX_STREAM_UV0,
        1 | 2 => mask |= VERTEX_STREAM_NT,
        3 | 5 | 6 | 7 => mask |= VERTEX_STREAM_CUV,
        8..=11 => mask |= VERTEX_STREAM_EXTRA,
        _ => {}
    };
    scan_wgsl_locations(params, &mut record);
    // Also inspect any struct-typed input parameters (`param: StructName`).
    for part in params.split(',') {
        if let Some((_, ty_raw)) = part.rsplit_once(':') {
            let ty_name = ty_raw.trim();
            if !ty_name.is_empty()
                && ty_name
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b == b'_')
            {
                let needle = format!("struct {ty_name}");
                let mut search = wgsl;
                while let Some(pos) = search.find(&needle) {
                    let rest = &search[pos + needle.len()..];
                    let boundary = rest
                        .as_bytes()
                        .first()
                        .is_none_or(|b| !(b.is_ascii_alphanumeric() || *b == b'_'));
                    let trimmed = rest.trim_start();
                    if boundary
                        && let Some(body_rest) = trimmed.strip_prefix('{')
                        && let Some(end_brace) = body_rest.find('}')
                    {
                        scan_wgsl_locations(&body_rest[..end_brace], &mut record);
                        break;
                    }
                    search = rest;
                }
            }
        }
    }
    if extra_vertex_inputs {
        mask |= VERTEX_STREAM_EXTRA;
    }
    if mask == 0 { fallback } else { mask }
}

/// A pipeline drawing with Unity render state `key.state` (blend, depth, stencil, culling, color
/// mask) through the given layout and entry points, reading the vertex streams named in
/// `vertex_stream_mask` (`0` for a program that reads no vertex inputs).
pub fn create_pipeline(
    device: &wgpu::Device,
    layout: &wgpu::PipelineLayout,
    vertex: (&wgpu::ShaderModule, &str),
    fragment: (&wgpu::ShaderModule, &str),
    key: PipelineKey,
    vertex_stream_mask: u8,
    outputs: u8,
    omit_fragment_depth_only: bool,
    pipeline_cache: Option<&VulkanPipelineCache>,
) -> wgpu::RenderPipeline {
    create_pipeline_inner(
        device,
        layout,
        vertex,
        fragment,
        key,
        vertex_stream_mask,
        outputs,
        omit_fragment_depth_only,
        None,
        pipeline_cache,
    )
    .expect("ordinary pipeline creation always produces a pipeline")
}

/// Like [`create_pipeline`], but builds a multi-stage native SPIR-V pipeline (geometry and/or
/// hull+domain tessellation stages) on OpenGL Core and Vulkan. Returns `None` if the active
/// backend does not support native multi-stage pipelines.
#[allow(clippy::too_many_arguments)]
pub fn create_pipeline_native_stages(
    device: &wgpu::Device,
    layout: &wgpu::PipelineLayout,
    vertex: (&wgpu::ShaderModule, &str),
    fragment: (&wgpu::ShaderModule, &str),
    key: PipelineKey,
    vertex_stream_mask: u8,
    outputs: u8,
    native: &wgpu::NativeGraphicsStages,
    pipeline_cache: Option<&VulkanPipelineCache>,
) -> Option<wgpu::RenderPipeline> {
    create_pipeline_inner(
        device,
        layout,
        vertex,
        fragment,
        key,
        vertex_stream_mask,
        outputs,
        false,
        Some(native),
        pipeline_cache,
    )
}

#[allow(clippy::too_many_arguments)]
fn create_pipeline_inner(
    device: &wgpu::Device,
    layout: &wgpu::PipelineLayout,
    vertex: (&wgpu::ShaderModule, &str),
    fragment: (&wgpu::ShaderModule, &str),
    key: PipelineKey,
    vertex_stream_mask: u8,
    outputs: u8,
    omit_fragment_depth_only: bool,
    native: Option<&wgpu::NativeGraphicsStages>,
    pipeline_cache: Option<&VulkanPipelineCache>,
) -> Option<wgpu::RenderPipeline> {
    let s = key.state;
    let is_patch = native.is_some_and(|n| n.patch_control_points > 0);
    let has_geometry = native.is_some_and(|n| n.geometry.is_some());
    let blend_of = |blend: Option<[u8; 4]>| -> Option<wgpu::BlendState> {
        let blend = blend.map(|[src, dst, src_a, dst_a]| wgpu::BlendState {
            color: wgpu::BlendComponent {
                src_factor: blend_factor(src),
                dst_factor: blend_factor(dst),
                operation: blend_op(s.blend_op[0]),
            },
            alpha: wgpu::BlendComponent {
                src_factor: blend_factor(src_a),
                dst_factor: blend_factor(dst_a),
                operation: blend_op(s.blend_op[1]),
            },
        });
        // Min/Max ignore the factors, which wgpu requires to be One.
        let blend = blend.map(|mut b| {
            for c in [&mut b.color, &mut b.alpha] {
                if matches!(
                    c.operation,
                    wgpu::BlendOperation::Min | wgpu::BlendOperation::Max
                ) {
                    c.src_factor = wgpu::BlendFactor::One;
                    c.dst_factor = wgpu::BlendFactor::One;
                }
            }
            b
        });
        blend
    };
    // Each color target's blending and write mask (a pass may give targets their own).
    let target = |i: usize| match s.targets {
        Some(targets) => (
            blend_of(targets[i].blend),
            color_writes(targets[i].color_mask),
        ),
        None => (blend_of(s.blend), color_writes(s.color_mask)),
    };
    let depth_stencil = key.depth.map(|format| {
        // A buffer without stencil (16 bits) ignores the pass's stencil state.
        let stencil = match s.stencil.filter(|_| format.has_stencil_aspect()) {
            Some(st) => {
                let face = |[comp, pass, fail, zfail]: [u8; 4]| wgpu::StencilFaceState {
                    compare: compare(comp),
                    fail_op: stencil_op(fail),
                    depth_fail_op: stencil_op(zfail),
                    pass_op: stencil_op(pass),
                };
                wgpu::StencilState {
                    front: face([st.comp, st.pass, st.fail, st.zfail]),
                    back: face(st.back),
                    read_mask: st.read_mask as u32,
                    write_mask: st.write_mask as u32,
                }
            }
            None => wgpu::StencilState::default(),
        };
        wgpu::DepthStencilState {
            format,
            depth_write_enabled: Some(s.zwrite),
            depth_compare: Some(compare(s.ztest)),
            stencil,
            // Polygon offset applies to triangle primitives (and tessellated patches, which
            // emit triangles). Lines and points do not support depth bias in wgpu (renderapi
            // Game-view wire controls).
            bias: if is_patch || key.topology == Topology::Triangles {
                wgpu::DepthBiasState {
                    constant: s.offset[1] + f32::from_bits(key.depth_bias[0]).round() as i32,
                    slope_scale: s.offset[0] as f32 + f32::from_bits(key.depth_bias[1]),
                    clamp: 0.0,
                }
            } else {
                wgpu::DepthBiasState::default()
            },
        }
    });
    let triangles = is_patch || key.topology == Topology::Triangles;
    let cull_triangles = triangles || has_geometry;
    let mask = vertex_stream_mask & 0x1F;
    let buffers = [
        (mask & VERTEX_STREAM_POS != 0).then(pos_vertex_layout),
        (mask & VERTEX_STREAM_UV0 != 0).then(uv0_vertex_layout),
        (mask & VERTEX_STREAM_NT != 0).then(nt_vertex_layout),
        (mask & VERTEX_STREAM_CUV != 0).then(color_uv123_vertex_layout),
        (mask & VERTEX_STREAM_EXTRA != 0).then(extra_vertex_layout),
    ];
    let buffer_count = if mask == 0 {
        0
    } else {
        (8 - mask.leading_zeros()) as usize
    };
    let targets: Vec<_> = key
        .format
        .into_iter()
        .map(|format| {
            let written = outputs & 1 != 0;
            let (blend, write_mask) = target(0);
            Some(wgpu::ColorTargetState {
                format,
                blend: blend.filter(|_| written && !super::resources::is_integer(format)),
                write_mask: if written {
                    write_mask
                } else {
                    wgpu::ColorWrites::empty()
                },
            })
        })
        .chain(key.extra.iter().flatten().enumerate().map(|(i, &format)| {
            let written = outputs & (1 << (i + 1)) != 0;
            let (blend, write_mask) = target((i + 1).min(crate::shaderlab::MAX_TARGETS - 1));
            Some(wgpu::ColorTargetState {
                format,
                blend: blend.filter(|_| written && !super::resources::is_integer(format)),
                write_mask: if written {
                    write_mask
                } else {
                    wgpu::ColorWrites::empty()
                },
            })
        }))
        .collect();
    let poly_mode = polygon_mode(&s, triangles, device.features());
    let conservative = s.conservative
        && poly_mode == wgpu::PolygonMode::Fill
        && device
            .features()
            .contains(wgpu::Features::CONSERVATIVE_RASTERIZATION);
    let alpha_to_coverage = s.alpha_to_mask && key.samples > 1;
    let skip_fragment = omit_fragment_depth_only
        && targets.is_empty()
        && depth_stencil.is_some()
        && native.is_none()
        && !alpha_to_coverage
        && matches!(
            unbound_graphics::current_device(),
            unbound_graphics::GraphicsDevice::Vulkan | unbound_graphics::GraphicsDevice::Metal
        );
    let desc = wgpu::RenderPipelineDescriptor {
        label: Some("unbound draw"),
        layout: Some(layout),
        vertex: wgpu::VertexState {
            module: vertex.0,
            entry_point: Some(vertex.1),
            compilation_options: Default::default(),
            buffers: &buffers[..buffer_count],
        },
        primitive: wgpu::PrimitiveState {
            topology: if is_patch {
                wgpu::PrimitiveTopology::TriangleList
            } else {
                key.topology.wgpu()
            },
            // An indexed strip draw needs its index format here.
            strip_index_format: if is_patch { None } else { key.strip_index },
            // Targets are stored bottom-up (clip y negated), which turns Unity's clockwise
            // front faces counter-clockwise; a draw whose faces are turned round winds them the
            // other way.
            front_face: if s.faces_turned {
                wgpu::FrontFace::Cw
            } else {
                wgpu::FrontFace::Ccw
            },
            cull_mode: match (cull_triangles, s.cull) {
                (true, 1) => Some(wgpu::Face::Front),
                (true, 2) => Some(wgpu::Face::Back),
                _ => None,
            },
            // ZClip False clamps depth (where the device can: else it clips).
            unclipped_depth: !s.zclip
                && device
                    .features()
                    .contains(wgpu::Features::DEPTH_CLIP_CONTROL),
            polygon_mode: poly_mode,
            conservative,
        },
        depth_stencil,
        multisample: wgpu::MultisampleState {
            count: key.samples,
            // AlphaToMask only means something with samples (measured: without MSAA the
            // Editor draws the whole primitive).
            alpha_to_coverage_enabled: alpha_to_coverage,
            ..Default::default()
        },
        fragment: (!skip_fragment).then_some(wgpu::FragmentState {
            module: fragment.0,
            entry_point: Some(fragment.1),
            compilation_options: Default::default(),
            // Further colors take the outputs after the first; one the program does not write,
            // the first too (a program that writes only the depth), keeps its pixels (a write
            // mask of nothing, as WebGPU requires). Depth-only targets (`key.format == None`)
            // attach no color targets.
            // Integer targets do not blend (OpenGL ignores blending for them).
            targets: &targets,
        }),
        multiview_mask: None,
        cache: pipeline_cache.map(VulkanPipelineCache::wgpu_cache_for_create),
    };
    let _pso_scope = crate::stage_profile::scope_pso();
    if let Some(native) = native {
        device.create_render_pipeline_native_stages(&desc, native)
    } else if key
        .packed
        .iter()
        .any(|&p| p != wgpu::MetalPackedFormat::None)
    {
        Some(
            device
                .create_render_pipeline_metal_packed(&desc, &key.packed)
                .unwrap_or_else(|| device.create_render_pipeline(&desc)),
        )
    } else {
        Some(device.create_render_pipeline(&desc))
    }
}

/// The color outputs a compiled fragment program writes, as a mask of locations: the members of
/// the struct its `@fragment` entry returns, or its single output's location.
pub fn fragment_outputs(wgsl: &str) -> u8 {
    fragment_output_kinds(wgsl)
        .iter()
        .enumerate()
        .filter(|(_, k)| k.is_some())
        .fold(0, |mask, (i, _)| mask | 1 << i)
}

/// The scalar type of a fragment output.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum OutputKind {
    Float,
    Sint,
    Uint,
}

/// Whether a compiled fragment program has no depth writes, discards, sample-mask outputs, or
/// storage/atomic side effects, allowing depth-only pipelines on Vulkan/Metal to omit the
/// fragment stage completely for full hardware depth-only rasterization throughput.
pub fn can_omit_fragment_for_depth_only(wgsl: &str) -> bool {
    !writes_depth(wgsl)
        && !wgsl.contains("discard")
        && !wgsl.contains("sample_mask")
        && !wgsl.contains("read_write")
        && !wgsl.contains("texture_storage_")
        && !wgsl.contains("atomic")
}

/// Whether a compiled fragment program writes the depth.
pub fn writes_depth(wgsl: &str) -> bool {
    wgsl.contains("@builtin(frag_depth)")
}

/// The scalar each color location a compiled fragment program writes holds (see
/// [`fragment_outputs`]); location 0 as floats where the entry's result cannot be read, none for
/// an entry that writes only builtins or nothing.
pub fn fragment_output_kinds(wgsl: &str) -> [Option<OutputKind>; 8] {
    let kind = |ty: &str| {
        Some(if ty.contains("i32") {
            OutputKind::Sint
        } else if ty.contains("u32") {
            OutputKind::Uint
        } else {
            OutputKind::Float
        })
    };
    let mut kinds = [None; 8];
    let fallback = {
        let mut k = [None; 8];
        k[0] = Some(OutputKind::Float);
        k
    };
    let Some(at) = wgsl.find("@fragment") else {
        return fallback;
    };
    let rest = &wgsl[at..];
    let Some(open) = rest.find('{') else {
        return fallback;
    };
    // An entry without a result writes nothing.
    let Some(arrow) = rest[..open].find("->") else {
        return kinds;
    };
    let result = rest[arrow + 2..open].trim();
    // A single color output at its location (a 2D light drawn into the light pass's targets, one
    // per active blend style, writes only the target of its style's place among them).
    if let Some(after) = result.strip_prefix("@location(") {
        if let Some(end) = after.find(')')
            && let Ok(n) = after[..end].trim().parse::<usize>()
            && n < kinds.len()
        {
            kinds[n] = kind(&after[end + 1..]);
        }
        // A location past the targets a pass can bind (HLSL has SV_Target0-7 only) writes none.
        return kinds;
    }
    // A single builtin output (`frag_depth`): no colors.
    if result.starts_with('@') {
        return kinds;
    }
    let name = result
        .split(|c: char| !(c.is_alphanumeric() || c == '_'))
        .next()
        .unwrap_or("");
    let Some(start) = wgsl.find(&format!("struct {name} {{")) else {
        return fallback;
    };
    let Some(close) = wgsl[start..].find('}') else {
        return fallback;
    };
    let body = &wgsl[start..start + close];
    for part in body.split("@location(").skip(1) {
        if let Some(end) = part.find(')')
            && let Ok(n) = part[..end].trim().parse::<usize>()
            && n < 8
        {
            let ty = part[end + 1..].split([',', '\n']).next().unwrap_or("");
            kinds[n] = kind(ty.split(':').nth(1).unwrap_or(ty));
        }
    }
    kinds
}

/// Whether a target format takes outputs of a scalar kind (integer formats integers of their
/// signedness, every other format floats).
pub fn takes_output(format: wgpu::TextureFormat, kind: OutputKind) -> bool {
    let wanted = match format.sample_type(None, None) {
        Some(wgpu::TextureSampleType::Sint) => OutputKind::Sint,
        Some(wgpu::TextureSampleType::Uint) => OutputKind::Uint,
        _ => OutputKind::Float,
    };
    kind == wanted
}

/// The first attached color whose scalar type cannot consume its fragment output.
pub fn output_mismatch(
    first: Option<wgpu::TextureFormat>,
    extra: &[Option<wgpu::TextureFormat>; 7],
    kinds: [Option<OutputKind>; 8],
) -> Option<(usize, OutputKind, wgpu::TextureFormat)> {
    std::iter::once(first)
        .chain(extra.iter().copied())
        .zip(kinds)
        .enumerate()
        .find_map(|(location, (format, kind))| match (format, kind) {
            (Some(format), Some(kind)) if !takes_output(format, kind) => {
                Some((location, kind, format))
            }
            _ => None,
        })
}

fn polygon_mode(
    s: &crate::materials::RenderState,
    triangles: bool,
    features: wgpu::Features,
) -> wgpu::PolygonMode {
    if s.point_mode && triangles && features.contains(wgpu::Features::POLYGON_MODE_POINT) {
        wgpu::PolygonMode::Point
    } else if s.wireframe && triangles && features.contains(wgpu::Features::POLYGON_MODE_LINE) {
        wgpu::PolygonMode::Line
    } else {
        wgpu::PolygonMode::Fill
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn target_compatibility_preserves_integer_signedness_and_mrt_locations() {
        use super::{OutputKind as K, output_mismatch};
        use wgpu::TextureFormat as F;
        let mut kinds = [None; 8];
        kinds[0] = Some(K::Uint);
        kinds[2] = Some(K::Sint);
        let mut extra = [None; 7];
        extra[1] = Some(F::Rgba32Sint);
        assert_eq!(output_mismatch(Some(F::Rgba32Uint), &extra, kinds), None);
        assert_eq!(
            output_mismatch(Some(F::Rgba8Unorm), &extra, kinds),
            Some((0, K::Uint, F::Rgba8Unorm))
        );
        extra[1] = Some(F::Rgba32Uint);
        assert_eq!(
            output_mismatch(Some(F::Rgba32Uint), &extra, kinds),
            Some((2, K::Sint, F::Rgba32Uint))
        );
        kinds[0] = Some(K::Float);
        assert_eq!(
            output_mismatch(Some(F::Rgba32Sint), &[None; 7], kinds),
            Some((0, K::Float, F::Rgba32Sint))
        );
        assert_eq!(
            output_mismatch(Some(F::Rgba32Sint), &[None; 7], [None; 8]),
            None
        );
        // Depth-only render targets attach no color targets, so any fragment output is accepted.
        assert_eq!(output_mismatch(None, &[None; 7], kinds), None);
    }

    #[test]
    fn finds_the_outputs_a_program_writes() {
        assert_eq!(
            super::fragment_outputs("@fragment fn f() -> @location(0) vec4<f32> {}"),
            1
        );
        // A single output at another location than the first.
        assert_eq!(
            super::fragment_outputs("@fragment fn f() -> @location(1) vec4<f32> {}"),
            0b10
        );
        assert_eq!(
            super::fragment_output_kinds("@fragment fn f() -> @location(3) vec4<i32> {}")[3],
            Some(super::OutputKind::Sint)
        );
        // Spacing inside the attribute; a location no pass can bind writes nothing.
        assert_eq!(
            super::fragment_outputs("@fragment fn f() -> @location( 2 ) vec4<f32> {}"),
            0b100
        );
        assert_eq!(
            super::fragment_outputs("@fragment fn f() -> @location(8) vec4<f32> {}"),
            0
        );
        let two = "struct targets {\n @location(0) a: vec4<f32>,\n @location(2) b: vec4<f32>,\n}\n@fragment fn main(x: f32) -> targets { }";
        assert_eq!(super::fragment_outputs(two), 0b101);
        use super::OutputKind as K;
        let ints = "struct targets {\n @location(0) a: vec4<i32>,\n @location(1) b: vec4<u32>,\n @location(2) c: vec4<f32>,\n}\n@fragment fn main(x: f32) -> targets { }";
        assert_eq!(
            super::fragment_output_kinds(ints)[..3],
            [Some(K::Sint), Some(K::Uint), Some(K::Float)]
        );
        assert_eq!(
            super::fragment_output_kinds("@fragment fn f() -> @location(0) vec4<u32> {}")[0],
            Some(K::Uint)
        );
        let depth = "@fragment fn f() -> @builtin(frag_depth) f32 {}";
        assert_eq!(super::fragment_output_kinds(depth), [None; 8]);
        assert!(super::writes_depth(depth));
        // An entry without a result writes nothing, whatever a function after it returns.
        let nothing = "@fragment fn f() { }\nfn g() -> vec4<f32> { return vec4<f32>(0.0); }";
        assert_eq!(super::fragment_output_kinds(nothing), [None; 8]);
        assert_eq!(super::fragment_outputs(nothing), 0);
        assert!(!super::writes_depth(nothing));
        assert!(super::takes_output(wgpu::TextureFormat::R8Sint, K::Sint));
        assert!(!super::takes_output(wgpu::TextureFormat::R8Sint, K::Float));
        assert!(!super::takes_output(
            wgpu::TextureFormat::Rgba8Unorm,
            K::Uint
        ));
    }

    #[test]
    fn polygon_mode_prefers_point_then_line_when_supported() {
        let mut state = crate::materials::RenderState::default();
        assert!(!state.point_mode);
        let both = wgpu::Features::POLYGON_MODE_POINT | wgpu::Features::POLYGON_MODE_LINE;
        assert_eq!(
            super::polygon_mode(&state, true, both),
            wgpu::PolygonMode::Fill
        );

        state.wireframe = true;
        assert_eq!(
            super::polygon_mode(&state, true, both),
            wgpu::PolygonMode::Line
        );
        assert_eq!(
            super::polygon_mode(&state, false, both),
            wgpu::PolygonMode::Fill
        );

        state.point_mode = true;
        assert_eq!(
            super::polygon_mode(&state, true, both),
            wgpu::PolygonMode::Point
        );
        // Without POLYGON_MODE_POINT (e.g. Metal), falls back to Line when wireframe is set, else Fill.
        assert_eq!(
            super::polygon_mode(&state, true, wgpu::Features::POLYGON_MODE_LINE),
            wgpu::PolygonMode::Line
        );
        state.wireframe = false;
        assert_eq!(
            super::polygon_mode(&state, true, wgpu::Features::POLYGON_MODE_LINE),
            wgpu::PolygonMode::Fill
        );
        assert_eq!(
            super::polygon_mode(&state, false, both),
            wgpu::PolygonMode::Fill
        );
    }

    fn validate(source: &str) {
        let module = naga::front::wgsl::parse_str(source).unwrap_or_else(|e| {
            panic!("{}", e.emit_to_string(source));
        });
        naga::valid::Validator::new(
            naga::valid::ValidationFlags::all(),
            naga::valid::Capabilities::empty(),
        )
        .validate(&module)
        .unwrap_or_else(|e| panic!("{}", e.emit_to_string(source)));
    }

    #[test]
    fn shaders_validate() {
        validate(include_str!("../shaders/clear.wgsl"));
        validate(include_str!("../shaders/blit.wgsl"));
    }

    #[test]
    fn vertex_stream_mask_extracts_exact_streams() {
        use super::super::resources::{
            VERTEX_STREAM_BASE_ALL, VERTEX_STREAM_CUV, VERTEX_STREAM_EXTRA, VERTEX_STREAM_NT,
            VERTEX_STREAM_POS, VERTEX_STREAM_UV0,
        };
        use super::vertex_stream_mask;

        // Procedural shader (no vertex inputs) binds no streams.
        assert_eq!(vertex_stream_mask("@vertex fn vs() {}", false, false), 0);
        assert_eq!(vertex_stream_mask("@vertex fn vs() {}", false, true), 0);

        // Opaque shadow caster: only position (@location(0)).
        let pos_only = "@vertex fn vs(@location(0) p: vec3<f32>) -> @builtin(position) vec4<f32> { return vec4(p, 1.0); }";
        assert_eq!(vertex_stream_mask(pos_only, true, false), VERTEX_STREAM_POS);

        // Alpha-cutout shadow / depth pass: position + uv0 (@location(0), @location(4)).
        let cutout = "
            // comment mentioning struct VsIn shouldn't fool the scanner
            struct VsIn {
                @location(0) pos: vec3<f32>,
                @location(4) uv0: vec4<f32>,
            }
            @vertex fn vs_main(v: VsIn) -> @builtin(position) vec4<f32> { return vec4(v.pos, 1.0); }
        ";
        assert_eq!(
            vertex_stream_mask(cutout, true, false),
            VERTEX_STREAM_POS | VERTEX_STREAM_UV0
        );

        // Depth-normals pass: position + normal + uv0.
        let depth_normals = "
            struct In { @location(0) p: vec3<f32>, @location(1) n: vec3<f32>, @location(4) uv: vec4<f32> }
            @vertex fn vs(i: In) {}
        ";
        assert_eq!(
            vertex_stream_mask(depth_normals, true, false),
            VERTEX_STREAM_POS | VERTEX_STREAM_UV0 | VERTEX_STREAM_NT
        );

        // Full lit shader with color/uv1 + extra UV4..7.
        let lit_extra = "
            struct In {
                @location(0) p: vec3<f32>,
                @location(2) t: vec4<f32>,
                @location(3) c: vec4<f32>,
                @location(4) uv0: vec4<f32>,
                @location(8) uv4: vec4<f32>,
            }
            @vertex fn vs(i: In) {}
        ";
        assert_eq!(
            vertex_stream_mask(lit_extra, true, true),
            VERTEX_STREAM_POS
                | VERTEX_STREAM_UV0
                | VERTEX_STREAM_NT
                | VERTEX_STREAM_CUV
                | VERTEX_STREAM_EXTRA
        );

        // Non-WGSL or builtin-only vertex shader with vertex_inputs=true falls back conservatively.
        assert_eq!(
            vertex_stream_mask("not wgsl", true, false),
            VERTEX_STREAM_BASE_ALL
        );
        assert_eq!(
            vertex_stream_mask("not wgsl", true, true),
            VERTEX_STREAM_BASE_ALL | VERTEX_STREAM_EXTRA
        );
        assert_eq!(
            vertex_stream_mask(
                "@vertex fn vs(@builtin(vertex_index) id: u32) {}",
                true,
                false
            ),
            VERTEX_STREAM_BASE_ALL
        );
    }

    #[test]
    fn can_omit_fragment_for_depth_only_rejects_side_effects() {
        use super::can_omit_fragment_for_depth_only;

        assert!(can_omit_fragment_for_depth_only(
            "@fragment fn fs() -> @location(0) vec4<f32> { return vec4<f32>(0.0); }"
        ));
        assert!(!can_omit_fragment_for_depth_only(
            "@fragment fn fs() { if (true) { discard; } }"
        ));
        assert!(!can_omit_fragment_for_depth_only(
            "@fragment fn fs() -> @builtin(frag_depth) f32 { return 0.5; }"
        ));
        assert!(!can_omit_fragment_for_depth_only(
            "@fragment fn fs() -> @builtin(sample_mask) u32 { return 1u; }"
        ));
        assert!(!can_omit_fragment_for_depth_only(
            "@group(2) @binding(0) var<storage, read_write> buf: array<u32>; @fragment fn fs() {}"
        ));
        assert!(!can_omit_fragment_for_depth_only(
            "@group(1) @binding(0) var img: texture_storage_2d<rgba8unorm, write>; @fragment fn fs() {}"
        ));
        assert!(!can_omit_fragment_for_depth_only(
            "@fragment fn fs() { atomicAdd(&counter, 1u); }"
        ));
    }
}
