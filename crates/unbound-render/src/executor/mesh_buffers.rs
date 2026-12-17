//! Translate mesh-owned GPU streams into the renderer's interleaved layout after a write.
//! Layouts, pipelines and bindings live with the mesh; unchanged draws do no conversion work.
use super::{Op, UnityRenderer, compute::DispatchOp};
use crate::protocol::commands::MeshBuffers;

struct Conversion {
    source: u64,
    index: bool,
    revision: u64,
    pipeline: wgpu::ComputePipeline,
    group: wgpu::BindGroup,
    count: u32,
}

pub(super) struct Binding {
    description: MeshBuffers,
    vertex: wgpu::Buffer,
    sections: super::resources::VertexSections,
    extra: Option<wgpu::Buffer>,
    index: wgpu::Buffer,
    conversions: Vec<Conversion>,
}

fn width(format: u32) -> u32 {
    match format {
        0 | 10 | 11 => 4,
        1 | 4 | 5 | 8 | 9 => 2,
        _ => 1,
    }
}

/// Read one packed component without alignment assumptions beyond the layout's whole words.
fn component(format: u32, offset: u32) -> String {
    let word = format!("src[(base + {offset}u) / 4u]");
    let shift = (offset % 4) * 8;
    let bits = width(format) * 8;
    let value = if bits == 32 {
        word
    } else {
        format!("(({word} >> {shift}u) & {}u)", (1u32 << bits) - 1)
    };
    match format {
        0 => format!("bitcast<f32>({value})"),
        1 => format!("unpack2x16float({value}).x"),
        2 | 4 => format!("(f32({value}) / {}.0)", (1u32 << bits) - 1),
        3 | 5 => format!(
            "max(f32(bitcast<i32>({value} << {}u) >> {}u) / {}.0, -1.0)",
            32 - bits,
            32 - bits,
            (1u32 << (bits - 1)) - 1
        ),
        7 | 9 => format!(
            "f32(bitcast<i32>({value} << {}u) >> {}u)",
            32 - bits,
            32 - bits
        ),
        11 => format!("f32(bitcast<i32>({value}))"),
        _ => format!("f32({value})"),
    }
}

const POS_WORDS: u32 = (size_of::<super::resources::PositionVertex>() / 4) as u32;
const UV0_WORDS: u32 = (size_of::<super::resources::Uv0Vertex>() / 4) as u32;
const NT_WORDS: u32 = (size_of::<super::resources::NormalTangentVertex>() / 4) as u32;
const CUV_WORDS: u32 = (size_of::<super::resources::ColorUv123Vertex>() / 4) as u32;
const EXTRA_WORDS: u32 = (size_of::<super::resources::ExtraVertex>() / 4) as u32;

const HEADER: &str = "@group(0) @binding(0) var<storage, read> src: array<u32>;\n@group(0) @binding(1) var<storage, read_write> dst: array<u32>;\n";

/// The renderer supplies absent UVs from the nearest lower channel. Update those aliases too.
fn vertex_shader(
    m: &MeshBuffers,
    stream: u32,
    extra: bool,
    sections: super::resources::VertexSections,
) -> String {
    let stride = m.streams[stream as usize].1;
    let uv0_base = (sections.uv0_offset / 4) as u32;
    let nt_base = (sections.nt_offset / 4) as u32;
    let cuv_base = (sections.cuv_offset / 4) as u32;
    let mut code = format!(
        "{HEADER}@compute @workgroup_size(64) fn main(@builtin(global_invocation_id) id: vec3<u32>) {{\nlet v = id.x; if (v >= {}u) {{ return; }}\nlet base = v * {stride}u;\n",
        m.vertices
    );
    let mut offset = 0;
    for &[attribute, format, dimension, source] in &m.attributes {
        if source != stream {
            continue;
        }
        let values: Vec<String> = (0..4)
            .map(|c| {
                if c < dimension {
                    component(format, offset + c * width(format))
                } else if c == 3 {
                    "1.0".into()
                } else {
                    "0.0".into()
                }
            })
            .collect();
        offset += dimension * width(format);
        if m.vertex_mask & (1 << attribute) == 0 {
            continue;
        }
        // `(section_word_base, element_words, field_word_offset, max_components)`
        let mut targets: Vec<(u32, u32, u32, u32)> = Vec::new();
        if !extra {
            match attribute {
                0 => targets.push((0, POS_WORDS, 0, 3)),
                1 => targets.push((nt_base, NT_WORDS, 0, 3)),
                2 => targets.push((nt_base, NT_WORDS, 3, 4)),
                3 => targets.push((cuv_base, CUV_WORDS, 0, 4)),
                4..=7 => {
                    for uv in attribute..=7 {
                        if uv > attribute && m.attributes.iter().any(|a| a[0] == uv) {
                            break;
                        }
                        if m.vertex_mask & (1 << uv) != 0 {
                            if uv == 4 {
                                targets.push((uv0_base, UV0_WORDS, 0, 4));
                            } else {
                                targets.push((cuv_base, CUV_WORDS, 4 + (uv - 5) * 4, 4));
                            }
                        }
                    }
                }
                _ => {}
            }
        } else if (8..=11).contains(&attribute) {
            targets.push((0, EXTRA_WORDS, (attribute - 8) * 4, 4));
        }
        for (sec_base, elem_words, field_off, count) in targets {
            for c in 0..count.min(dimension) {
                code += &format!(
                    "dst[{sec_base}u + v * {elem_words}u + {}u] = bitcast<u32>({});\n",
                    field_off + c,
                    values[c as usize]
                );
            }
        }
    }
    code + "}\n"
}

fn index_shader(m: &MeshBuffers) -> (String, u32) {
    let read = if m.index_size == 4 {
        "src[i]"
    } else {
        "((src[i / 2u] >> ((i % 2u) * 16u)) & 65535u)"
    };
    let mut code = format!(
        "{HEADER}fn index(i: u32) -> u32 {{ return {read}; }}\n@compute @workgroup_size(64) fn main(@builtin(global_invocation_id) id: vec3<u32>) {{ let n = id.x;\n"
    );
    let mut destination = 0u32;
    let mut quad_tail = m.index_count;
    for &[start, count, topology] in &m.submeshes {
        let count = if topology == 2 { count / 4 * 6 } else { count };
        if count == 0 {
            continue;
        }
        let source = if topology == 2 {
            let tail = quad_tail;
            quad_tail += count;
            tail
        } else {
            start
        };
        code += &format!(
            "if (n >= {destination}u && n < {}u) {{ let k = n - {destination}u; dst[n] = index({source}u + k); }}\n",
            destination + count
        );
        destination += count;
    }
    (code + "}\n", destination)
}

impl UnityRenderer {
    pub(super) fn bind_mesh_buffers(&mut self, m: MeshBuffers) {
        let key = (m.mesh, m.source_slot);
        if m.vertices == 0 && m.indices == 0 && m.attributes.is_empty() {
            self.resources.mesh_buffers.remove(&key);
            if !(0..4).any(|s| self.resources.mesh_buffers.contains_key(&(m.mesh, s))) {
                self.resources.mesh_buffer_meshes.remove(&m.mesh);
            }
            return;
        }
        let Some(mesh) = self.resources.meshes.get(&m.mesh) else {
            return;
        };
        if self.resources.mesh_buffers.get(&key).is_some_and(|b| {
            b.description == m
                && b.vertex == mesh.vertex
                && b.sections == mesh.sections
                && b.extra == mesh.extra
                && b.index == mesh.index
        }) {
            return;
        }
        let sections = mesh.sections;
        let mut binding = Binding {
            description: m.clone(),
            vertex: mesh.vertex.clone(),
            sections,
            extra: mesh.extra.clone(),
            index: mesh.index.clone(),
            conversions: Vec::new(),
        };
        let mut add = |source, output: &wgpu::Buffer, code: String, count, index| {
            let Some(input) = self.resources.buffers.get(&source) else {
                return;
            };
            if count == 0 {
                return;
            }
            let _pso_scope = crate::stage_profile::scope_pso();
            let module = self
                .gpu
                .device
                .create_shader_module(wgpu::ShaderModuleDescriptor {
                    label: Some("unbound mesh stream conversion"),
                    source: wgpu::ShaderSource::Wgsl(code.into()),
                });
            let pipeline =
                self.gpu
                    .device
                    .create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
                    label: Some("unbound mesh stream conversion"),
                    layout: None,
                    module: &module,
                    entry_point: Some("main"),
                    compilation_options: Default::default(),
                    cache: self.gpu.pipeline_cache.as_deref().map(
                        crate::vulkan_pipeline_cache::VulkanPipelineCache::wgpu_cache_for_create,
                    ),
                });
            drop(_pso_scope);
            let group = self
                .gpu
                .device
                .create_bind_group(&wgpu::BindGroupDescriptor {
                    label: Some("unbound mesh stream conversion"),
                    layout: &pipeline.get_bind_group_layout(0),
                    entries: &[
                        wgpu::BindGroupEntry {
                            binding: 0,
                            resource: input.buffer.as_entire_binding(),
                        },
                        wgpu::BindGroupEntry {
                            binding: 1,
                            resource: output.as_entire_binding(),
                        },
                    ],
                });
            binding.conversions.push(Conversion {
                source,
                index,
                revision: u64::MAX,
                pipeline,
                group,
                count,
            });
        };
        for stream in 0..4 {
            let source = m.streams[stream as usize].0;
            if source == 0 {
                continue;
            }
            if m.attributes
                .iter()
                .any(|a| a[3] == stream && a[0] <= 7 && m.vertex_mask & (1 << a[0]) != 0)
            {
                add(
                    source,
                    &binding.vertex,
                    vertex_shader(&m, stream, false, sections),
                    m.vertices,
                    false,
                );
            }
            if let Some(extra) = &binding.extra {
                if m.attributes.iter().any(|a| {
                    a[3] == stream && (8..=11).contains(&a[0]) && m.vertex_mask & (1 << a[0]) != 0
                }) {
                    add(
                        source,
                        extra,
                        vertex_shader(&m, stream, true, sections),
                        m.vertices,
                        false,
                    );
                }
            }
        }
        let (code, count) = index_shader(&m);
        add(m.indices, &binding.index, code, count, true);
        self.resources.mesh_buffers.insert(key, binding);
        self.resources.mesh_buffer_meshes.insert(m.mesh);
    }

    pub(super) fn mesh_has_gpu_indices(&self, mesh: u64) -> bool {
        (0..4).any(|slot| {
            self.resources
                .mesh_buffers
                .get(&(mesh, slot))
                .is_some_and(|b| b.description.indices != 0)
        })
    }

    pub(super) fn invalidate_mesh_buffers(&mut self, mesh: u64, keep_indices: bool) {
        if self.resources.mesh_buffer_meshes.is_empty()
            || !self.resources.mesh_buffer_meshes.contains(&mesh)
        {
            return;
        }
        for slot in 0..4 {
            if let Some(binding) = self.resources.mesh_buffers.get_mut(&(mesh, slot)) {
                for conversion in &mut binding.conversions {
                    if !keep_indices || !conversion.index {
                        conversion.revision = u64::MAX;
                    }
                }
            }
        }
    }

    pub(super) fn sync_mesh_buffers(&mut self, mesh: u64, ops: &mut Vec<Op>) -> bool {
        if self.resources.mesh_buffer_meshes.is_empty()
            || !self.resources.mesh_buffer_meshes.contains(&mesh)
        {
            return false;
        }
        let index_source = (0..4).rev().find(|slot| {
            self.resources
                .mesh_buffers
                .get(&(mesh, *slot))
                .is_some_and(|b| b.description.indices != 0)
        });
        let mut changed = false;
        for slot in 0..4 {
            let Some(binding) = self.resources.mesh_buffers.get_mut(&(mesh, slot)) else {
                continue;
            };
            for conversion in &mut binding.conversions {
                if conversion.index && index_source != Some(slot) {
                    continue;
                }
                let Some(source) = self.resources.buffers.get(&conversion.source) else {
                    continue;
                };
                if source.revision == conversion.revision {
                    continue;
                }
                conversion.revision = source.revision;
                self.batch.pending_buffer_handles.insert(conversion.source);
                ops.push(Op::Dispatch(DispatchOp {
                    pipeline: conversion.pipeline.clone(),
                    bind_group: conversion.group.clone(),
                    groups: [conversion.count.div_ceil(64), 1, 1],
                    indirect: None,
                }));
                changed = true;
            }
        }
        changed
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn validate(code: &str) {
        let module = naga::front::wgsl::parse_str(code)
            .unwrap_or_else(|e| panic!("{}", e.emit_to_string(code)));
        naga::valid::Validator::new(
            naga::valid::ValidationFlags::all(),
            naga::valid::Capabilities::all(),
        )
        .validate(&module)
        .unwrap_or_else(|e| panic!("{e:?}\n{code}"));
    }

    #[test]
    fn conversions_accept_packed_formats_and_uv_aliases() {
        for format in 0..12 {
            let m = MeshBuffers {
                mesh: 1,
                source_slot: 0,
                vertex_mask: u32::MAX,
                vertices: 4,
                streams: [(1, 64); 4],
                attributes: vec![
                    [0, 0, 3, 0],
                    [3, format, 4, 1],
                    [4, format, 4, 1],
                    [8, format, 4, 2],
                ],
                indices: 2,
                index_size: 2,
                index_count: 6,
                submeshes: vec![[0, 4, 2], [0, 2, 3]],
            };
            let sections = super::super::resources::VertexSections::of(m.vertices);
            for stream in 0..2 {
                validate(&vertex_shader(&m, stream, false, sections));
            }
            validate(&vertex_shader(&m, 2, true, sections));
            validate(&index_shader(&m).0);
        }
    }

    #[test]
    fn masked_attributes_keep_source_offsets_and_limit_uv_aliases() {
        let m = MeshBuffers {
            mesh: 1,
            source_slot: 3,
            vertex_mask: (1 << 4) | (1 << 5),
            vertices: 3,
            streams: [(1, 32), (0, 0), (0, 0), (0, 0)],
            attributes: vec![[0, 0, 3, 0], [3, 0, 4, 0], [4, 1, 2, 0]],
            indices: 0,
            index_size: 2,
            index_count: 0,
            submeshes: vec![],
        };
        let sections = super::super::resources::VertexSections::of(m.vertices);
        let code = vertex_shader(&m, 0, false, sections);
        validate(&code);
        assert!(code.contains("base + 28u"));
        let uv0_base = sections.uv0_offset / 4;
        let cuv_base = sections.cuv_offset / 4;
        assert!(code.contains(&format!("dst[{uv0_base}u + v * 4u + 0u]")));
        assert!(code.contains(&format!("dst[{cuv_base}u + v * 16u + 4u]")));
        assert!(!code.contains(&format!("dst[{cuv_base}u + v * 16u + 8u]")));
        assert!(!code.contains(&format!("dst[{cuv_base}u + v * 16u + 0u]")));
    }

    #[test]
    fn index_conversion_preserves_ranges_and_expands_quads() {
        let m = MeshBuffers {
            mesh: 1,
            source_slot: 0,
            vertex_mask: u32::MAX,
            vertices: 4,
            streams: [(0, 0); 4],
            attributes: vec![],
            indices: 2,
            index_size: 2,
            index_count: 7,
            submeshes: vec![[3, 4, 2], [0, 2, 3], [0, 0, 0]],
        };
        let (code, count) = index_shader(&m);
        assert_eq!(count, 8);
        assert!(code.contains("index(7u +"));
        assert!(code.contains("n >= 6u && n < 8u"));
    }
}
