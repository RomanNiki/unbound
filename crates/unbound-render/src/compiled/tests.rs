use super::tests_instancing::BOUND;
use super::*;
use unbound_shaders::Uniform;

#[test]
fn prepared_counts_answer_to_a_shader_file_by_its_declared_name() {
    let keyed = "Probe/Warmup#0123456789abcdef";
    assert!(counted_for(keyed, "Probe/Warmup"));
    assert!(counted_for(keyed, keyed));
    assert!(counted_for("Probe/Warmup", "Probe/Warmup"));
    assert!(counted_for(keyed, ""));
    // Another shader, another file of the name asked by its own key, or a name that only
    // starts alike, is not counted.
    assert!(!counted_for("Probe/Other#0123456789abcdef", "Probe/Warmup"));
    assert!(!counted_for(keyed, "Probe/Warmup#fedcba9876543210"));
    assert!(!counted_for(
        "Probe/WarmupFallback#0123456789abcdef",
        "Probe/Warmup"
    ));
}

/// The per-draw dynamic offsets in binding order: the first uniform binding, the per-draw
/// uniform, then the further ones, each at its start in the draw's uniform data.
#[test]
fn dynamic_offsets_follow_the_binding_order() {
    assert_eq!(
        dynamic_offsets(&[], 768),
        ([0, 768, 0, 0, 0, 0, 0, 0, 0], 2)
    );
    let (offsets, count) = dynamic_offsets(&[4096, 5120, 70656], 256);
    assert_eq!(&offsets[..count], &[4096, 256, 5120, 70656]);
}

/// A program the device cannot bind is refused with its cbuffers named: one binding over the
/// device's uniform buffer size, or more bindings than it binds beside the per-draw one.
#[test]
fn uniform_bindings_over_the_device_limits_are_refused_by_name() {
    let block = |name: &str, offset, size| unbound_shaders::BlockRange {
        name: name.into(),
        offset,
        size,
    };
    let binding = |offset, size| unbound_shaders::UniformBinding { offset, size };
    let mut program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        uniforms: Vec::new(),
        instanced_properties: Vec::new(),
        mesh_instance_stride: Some(0),
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 1024 + 65536 + 16384,
        uniform_bindings: vec![
            binding(0, 1024),
            binding(1024, 65536),
            binding(66560, 16384),
        ],
        textures: Vec::new(),
        texture_dims: Vec::new(),
        main_texture: false,
        keywords: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        blocks: vec![
            block("UnityPerDraw", 0, 1024),
            block("urp_TileBuffer", 1024, 65536),
            block("urp_ZBinBuffer", 66560, 8192),
            block("AdditionalLights", 74752, 8192),
        ],
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        extra_vertex_inputs: false,
        vertex_inputs: true,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };
    let desktop = wgpu::Limits {
        max_uniform_buffer_binding_size: 65536,
        max_uniform_buffers_per_shader_stage: 14,
        max_dynamic_uniform_buffers_per_pipeline_layout: 15,
        ..wgpu::Limits::default()
    };
    assert_eq!(uniform_bindings_refused(&program, &desktop), None);
    let small = wgpu::Limits {
        max_uniform_buffer_binding_size: 16384,
        ..desktop.clone()
    };
    let why = uniform_bindings_refused(&program, &small).unwrap();
    assert!(why.contains("`urp_TileBuffer` takes 65536 bytes"), "{why}");
    assert!(why.contains("16384"), "{why}");
    let few = wgpu::Limits {
        max_dynamic_uniform_buffers_per_pipeline_layout: 3,
        ..desktop.clone()
    };
    let why = uniform_bindings_refused(&program, &few).unwrap();
    assert!(why.contains("4 uniform buffers"), "{why}");
    // Past the renderer's own count, whatever the device takes.
    program.uniform_bindings = (0..MAX_UNIFORM_BINDINGS as u32 + 1)
        .map(|k| binding(k * 256, 16))
        .collect();
    assert!(uniform_bindings_refused(&program, &desktop).is_some());
    program.uniform_bindings.pop();
    assert_eq!(uniform_bindings_refused(&program, &desktop), None);

    // Textures: each with its sampler, aliases as further textures, and the main texture
    // group's one for a program that reads it (WebGPU's defaults bind 16 of each).
    program.main_texture = true;
    let sampled = unbound_shaders::TextureSlot {
        sampler: true,
        ..Default::default()
    };
    program.textures = (0..20).map(|k| format!("_T{k}")).collect();
    program.texture_slots = vec![sampled; 20];
    program.texture_aliases = vec![0];
    let gl = wgpu::Limits {
        max_sampled_textures_per_shader_stage: 32,
        max_samplers_per_shader_stage: 32,
        ..desktop.clone()
    };
    assert_eq!(texture_bindings_refused(&program, &gl), None);
    let webgpu = wgpu::Limits::default();
    let why = texture_bindings_refused(&program, &webgpu).unwrap();
    assert!(why.contains("22 textures, over the 16"), "{why}");
    let few_samplers = wgpu::Limits {
        max_sampled_textures_per_shader_stage: 32,
        ..webgpu.clone()
    };
    let why = texture_bindings_refused(&program, &few_samplers).unwrap();
    assert!(why.contains("21 samplers, over the 16"), "{why}");
    // Samplers are those the program samples through, however many textures share one:
    // 20 textures through 3 samplers bind 4 with the main one.
    let shared = unbound_shaders::TextureSlot::default();
    program.texture_slots = vec![shared; 20];
    for k in [0, 7, 19] {
        program.texture_slots[k] = sampled;
    }
    assert_eq!(texture_bindings_refused(&program, &few_samplers), None);
    // 15 samplers and the main one bind; one more does not.
    program.texture_slots = (0..20)
        .map(|k| if k < 15 { sampled } else { shared })
        .collect();
    assert_eq!(texture_bindings_refused(&program, &few_samplers), None);
    program.texture_slots[15] = sampled;
    let why = texture_bindings_refused(&program, &few_samplers).unwrap();
    assert!(why.contains("17 samplers, over the 16"), "{why}");
    // A program that does not read the main texture group binds 16 samplers of its own.
    program.main_texture = false;
    assert_eq!(texture_bindings_refused(&program, &few_samplers), None);
    program.texture_slots[16] = sampled;
    let why = texture_bindings_refused(&program, &few_samplers).unwrap();
    assert!(why.contains("17 samplers, over the 16"), "{why}");
    program.main_texture = true;
    // At the limit: 15 textures and the main one bind; one more does not.
    program.textures = (0..15).map(|k| format!("_T{k}")).collect();
    program.texture_slots = vec![sampled; 15];
    program.texture_aliases.clear();
    assert_eq!(texture_bindings_refused(&program, &webgpu), None);
    program.texture_aliases = vec![3];
    assert!(texture_bindings_refused(&program, &webgpu).is_some());
    program.texture_aliases.clear();
    program.textures.push("_T15".into());
    program.texture_slots.push(shared);
    assert!(texture_bindings_refused(&program, &webgpu).is_some());
    // Fragment storage textures count against max_storage_textures_per_shader_stage.
    program.textures.clear();
    program.texture_slots.clear();
    program.main_texture = false;
    let storage_slot = |r: u32| unbound_shaders::StorageTextureSlot {
        name: format!("_U{r}"),
        register: r,
        dim: TextureDim::D3,
        format: "Rgba16Float".into(),
        write_only: true,
    };
    let few_storage = wgpu::Limits {
        max_storage_textures_per_shader_stage: 1,
        ..webgpu.clone()
    };
    program.storage_textures = vec![storage_slot(4)];
    assert_eq!(texture_bindings_refused(&program, &few_storage), None);
    program.storage_textures.push(storage_slot(5));
    let why = texture_bindings_refused(&program, &few_storage).unwrap();
    assert!(why.contains("2 storage textures, over the 1"), "{why}");
}

pub(super) fn uniform(name: &str, offset: u32, rows: u32, columns: u32) -> Uniform {
    Uniform {
        name: name.into(),
        offset,
        scalar: Scalar::Float,
        rows,
        columns,
        count: 1,
        stride: 0,
        unread: false,
    }
}

#[test]
fn defaults_convert_but_assigned_packets_and_overrides_are_already_working_space() {
    let lab = ShaderLab::parse(
        r#"Shader "S" { Properties {
        _C("C",Color)=(2,0.5,-0.25,3)
        [HDR] _H("H",Color)=(2,0.5,-0.25,3)
        [Gamma] _F("F",Float)=2
    } SubShader { Pass {} } }"#,
    )
    .unwrap();
    let c = property_of(None, &lab, "_C", true).unwrap();
    assert!((c[0] - 4.594794).abs() < 0.00002);
    assert!((c[1] - 0.21404114).abs() < 0.00002);
    assert_eq!([c[2], c[3]], [0.0, 3.0]);
    assert_eq!(
        property_of(None, &lab, "_H", true),
        Some([2.0, 0.5, -0.25, 3.0])
    );
    assert!((property_of(None, &lab, "_F", true).unwrap()[0] - 4.594794).abs() < 0.00002);
    let value = PropertyValue::Vector([-0.5, 4.0, 8.0, -3.0]);
    assert_eq!(
        property_of(Some(&value), &lab, "_C", true),
        Some([-0.5, 4.0, 8.0, -3.0])
    );
    assert_eq!(
        property_of(None, &lab, "_C", false),
        Some([2.0, 0.5, -0.25, 3.0])
    );
}

/// The block path as it was before the draw's own properties were left out of the uniforms
/// it fills: those from all of the draw's values, then the overrides by name.
pub(super) fn fill_over_block_reference(
    program: &Compiled,
    plan: &[Source],
    by_name: &rustc_hash::FxHashMap<String, u32>,
    layout: &ProgramBindings,
    block: &MaterialBlock,
    values: &DrawValues,
    out: &mut [u8],
) {
    for (k, bp) in layout.bindings.iter().enumerate() {
        let src = &block.binding_bytes[k];
        if !src.is_empty() {
            let start = bp.offset as usize;
            let end = (start + src.len()).min(out.len());
            if end > start {
                out[start..end].copy_from_slice(&src[..end - start]);
            }
        }
    }
    fill_arrays(program, values, out);
    for dynamics in &block.binding_shared_dynamic {
        for entry in dynamics {
            write_uniform(program, plan, entry.index as usize, values, out);
        }
    }
    for dynamics in &block.binding_per_draw_dynamic {
        for entry in dynamics {
            write_uniform(program, plan, entry.index as usize, values, out);
        }
    }
    fill_constant_buffers(program, values, out);
    for (name, value) in values.taken_overrides() {
        let mut redo = |uniform: &str| {
            if let Some(&i) = by_name.get(uniform) {
                write_uniform(program, plan, i as usize, values, out);
            }
        };
        redo(name.as_str());
        if matches!(value, PropertyValue::Texture { .. }) {
            redo(&format!("{name}_ST"));
            redo(&format!("{name}_TexelSize"));
        }
    }
}

/// The block path (the material's part once, the draw's properties where they apply) writes
/// what it wrote when every uniform the draw fills searched the draw's properties, and what a
/// full fill writes for draws without array or texture properties (an array under a plain
/// uniform's name outside instancing leaves a full fill's uniform unwritten, the block's the
/// material's; a texture's `_ST` inside a bound constant buffer is the buffer's in a full
/// fill, the texture's over a block).
#[test]
fn a_draw_over_its_material_block_fills_what_it_did() {
    let names = [
        ("unity_ObjectToWorld", 4),
        ("_Color", 1),
        ("_Cut", 1),
        ("_MainTex_ST", 1),
        ("_MainTex_TexelSize", 1),
        ("_Detail_ST", 1),
        ("_Mask_ST", 1),
        ("_Global", 1),
        ("unity_SHAr", 1),
        ("_ClipRect", 1),
    ];
    let mut uniforms = Vec::new();
    let mut offset = 0;
    for (name, columns) in names {
        uniforms.push(uniform(name, offset, 4, columns));
        offset += 16 * columns;
    }
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        instanced_properties: vec!["_Cut".into()],
        mesh_instance_stride: Some(0),
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniforms,
        uniform_size: offset,
        uniform_bindings: vec![unbound_shaders::UniformBinding {
            offset: 0,
            size: offset,
        }],
        textures: Vec::new(),
        texture_dims: Vec::new(),
        main_texture: true,
        keywords: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        // A buffer bound over `_MainTex_ST` (offset 96).
        blocks: vec![unbound_shaders::BlockRange {
            name: "Bound".into(),
            offset: 96,
            size: 16,
        }],
        extra_vertex_inputs: false,
        vertex_inputs: true,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };
    fill_over_block_matches(&program, "Bound", &BOUND);
}

/// The same over a program of three bindings: a bound constant buffer that fills binding 1
/// (shared across draws unless an override targets a uniform in it: a texture's `_ST` there),
/// and the material's, global and instanced values in binding 2, at their offsets in it.
#[test]
fn a_draw_over_its_material_block_fills_what_it_did_across_bindings() {
    let at = |name: &str, offset| uniform(name, offset, 4, 1);
    let mut uniforms = vec![uniform("unity_ObjectToWorld", 0, 4, 4)];
    uniforms.extend([
        at("_Cut", 64),
        at("_ClipRect", 80),
        at("_MainTex_ST", 256),
        at("_MainTex_TexelSize", 272),
        at("_Detail_ST", 288),
        at("_Mask_ST", 304),
        at("_Color", 512),
        at("_Global", 528),
        at("unity_SHAr", 544),
    ]);
    // Arrays: one inside the bound block, one in binding 2.
    let array = |name: &str, offset| Uniform {
        count: 2,
        stride: 16,
        ..uniform(name, offset, 4, 1)
    };
    uniforms.extend([array("_TileArr", 320), array("_Palette", 560)]);
    let binding = |offset, size| unbound_shaders::UniformBinding { offset, size };
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        instanced_properties: vec!["_Cut".into()],
        mesh_instance_stride: Some(0),
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniforms,
        uniform_size: 592,
        uniform_bindings: vec![binding(0, 96), binding(256, 96), binding(512, 80)],
        textures: Vec::new(),
        texture_dims: Vec::new(),
        main_texture: true,
        keywords: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        blocks: vec![unbound_shaders::BlockRange {
            name: "Tiles".into(),
            offset: 256,
            size: 96,
        }],
        extra_vertex_inputs: false,
        vertex_inputs: true,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };
    let tiles: Vec<u8> = (0..24)
        .flat_map(|i| (i as f32 + 0.5).to_le_bytes())
        .collect();
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let layout = ProgramBindings::of(&program, &plan);
    assert_eq!(
        layout.bindings[1].standalone_block.map(PropName::as_str),
        Some("Tiles")
    );
    assert_eq!(layout.bindings[2].arrays.len(), 1);
    fill_over_block_matches(&program, "Tiles", &tiles);
    // A bound buffer shorter than its binding is copied per draw over the material's values.
    fill_over_block_matches(&program, "Tiles", &tiles[..32]);
}

/// Runs draws with and without overrides, hidden overrides and instances over `program`'s
/// material block, with `bound` bound to the cbuffer `bound_name`, and checks the per-binding
/// fill against the reference and the full fill.
pub(super) fn fill_over_block_matches(program: &Compiled, bound_name: &str, bound: &[u8]) {
    let size_of_program = program.uniform_size as usize;
    let lab = ShaderLab::parse(r#"Shader "S" { Properties { _Color ("C", Color) = (0.5, 1, 1, 1) _Cut ("Cut", Range(0,1)) = 0.25 } SubShader { Pass { } } }"#).unwrap();
    let material = Material {
        shader: "S".into(),
        properties: vec![
            (
                "_MainTex".into(),
                PropertyValue::Texture {
                    handle: 7,
                    st: [2.0, 3.0, 0.5, 0.0],
                },
            ),
            (
                "_Detail_ST".into(),
                PropertyValue::Vector([5.0, 6.0, 7.0, 8.0]),
            ),
        ],
        ..Default::default()
    };
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let by_name: rustc_hash::FxHashMap<String, u32> = program
        .uniforms
        .iter()
        .enumerate()
        .map(|(i, u)| (u.name.clone(), i as u32))
        .collect();
    let layout = ProgramBindings::of(program, &plan);
    let block = material_block(program, &plan, &layout, &material, &lab, true);
    let index = |name: &str| by_name[name] as usize;
    assert!(
        block.is_dynamic[index("_MainTex_ST")] && !block.is_dynamic[index("_Detail_ST")],
        "_MainTex_ST per draw, _Detail_ST the material's"
    );
    let mut model = [0.0; 16];
    for i in 0..4 {
        model[i * 5] = 1.0;
    }
    model[12] = 5.0;
    let size = |name: PropName| (name == "_MainTex").then_some((64, 32));
    let globals_index = Default::default();
    let globals = [
        (
            PropName::from("_Palette"),
            PropertyValue::Array {
                components: 4,
                data: vec![0.5; 8].into(),
            },
        ),
        (PropName::from("_Global"), PropertyValue::Float(3.0)),
        (
            PropName::from("unity_SHAr"),
            PropertyValue::Vector([0.1, 0.2, 0.3, 0.4]),
        ),
    ];
    let texture = |handle, st| PropertyValue::Texture { handle, st };
    let pair = |a: f32| PropertyValue::Array {
        components: 4,
        data: (0..8).map(|i| a + i as f32).collect::<Vec<_>>().into(),
    };
    let cases: Vec<Vec<(PropName, PropertyValue)>> = vec![
        vec![],
        // Arrays by override, in a bound block and in a binding of its own.
        vec![
            ("_TileArr".into(), pair(10.0)),
            ("_Palette".into(), pair(20.0)),
        ],
        vec![
            (
                "_Color".into(),
                PropertyValue::Vector([0.25, 0.5, 0.75, 1.0]),
            ),
            ("_Global".into(), PropertyValue::Float(9.0)),
            (
                "unity_SHAr".into(),
                PropertyValue::Vector([1.0, 2.0, 3.0, 4.0]),
            ),
        ],
        // A value of another kind under a texture's name hides the material's texture.
        vec![("_MainTex".into(), PropertyValue::Float(1.0))],
        vec![("_Detail".into(), PropertyValue::Float(1.0))],
        vec![
            ("_MainTex".into(), texture(9, [4.0, 4.0, 1.0, 1.0])),
            ("_Mask".into(), texture(3, [0.5, 0.5, 0.0, 0.0])),
            ("_Cut".into(), PropertyValue::Float(0.75)),
            ("_Cut".into(), PropertyValue::Float(0.5)),
        ],
        // Mesh instancing: per-instance arrays and an instanced property's single value.
        vec![
            (
                "_Global".into(),
                PropertyValue::Array {
                    components: 1,
                    data: vec![4.0, 5.0].into(),
                },
            ),
            (
                "_Color".into(),
                PropertyValue::Array {
                    components: 4,
                    data: vec![0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8].into(),
                },
            ),
            ("_Cut".into(), PropertyValue::Float(0.5)),
        ],
    ];
    let instances = [None, Some(0), Some(1), Some(2)];
    // A hidden override (a renderer constant the program reads elsewhere): every path fills
    // what it fills without that override, and the others still apply.
    let hiddens = [
        None,
        Some(PropName::from("_Color")),
        Some(PropName::from("_Cut")),
    ];
    for ((overrides, instance), hidden) in cases
        .iter()
        .flat_map(|o| instances.iter().map(move |i| (o, *i)))
        .flat_map(|c| hiddens.iter().map(move |h| (c, *h)))
    {
        let kept: Vec<(PropName, PropertyValue)> = overrides
            .iter()
            .filter(|(n, _)| Some(*n) != hidden)
            .cloned()
            .collect();
        let values = DrawValues {
            gizmo_draw: false,
            default_rendering_layer: 1,
            color: [1.0; 4],
            sprite_color: [1.0; 4],
            globals_index: &globals_index,
            overrides,
            hidden,
            model,
            view: model,
            proj: model,
            gpu_proj: model,
            flipped: false,
            reversed_z: false,
            camera_view: model,
            camera_proj: model,
            camera_clip_planes: None,
            screen: [960.0, 540.0],
            time: 1.0,
            linear: true,
            material: &material,
            lab: &lab,
            globals: &globals,
            globals_revision: 0,
            textures_generation: 0,
            main_texture_handle: 0,
            texture_size: &size,
            constant_buffer: &|name| {
                (name == bound_name).then_some(ConstantBufferRef {
                    handle: 1,
                    revision: 1,
                    offset: 0,
                    bytes: bound,
                })
            },
            instance,
            instance_empty: false,
            element: None,
        };
        let mut full = vec![0u8; size_of_program];
        fill(program, &plan, &values, &mut full);
        let mut without = vec![0u8; size_of_program];
        let unhidden = DrawValues {
            overrides: &kept,
            hidden: None,
            ..values
        };
        fill(program, &plan, &unhidden, &mut without);
        assert_eq!(full, without, "hidden {hidden:?}, overrides {overrides:?}");
        let mut caches = UniformCaches::default();
        let cam = CachedCamera::compute(1, CameraInput::from_values(&values), &values);
        let draw_offsets = push_program_uniforms(
            0,
            program,
            &plan,
            &layout,
            Some(&block),
            &values,
            &cam,
            &mut caches,
        );
        // Each binding's bytes at its place in the program's uniform block.
        let mut over = vec![0u8; size_of_program];
        for (k, bp) in layout.bindings.iter().enumerate() {
            let at = draw_offsets.offsets[k] as usize;
            let (start, len) = (bp.offset as usize, bp.size as usize);
            over[start..start + len].copy_from_slice(&caches.data[at..at + len]);
        }
        // A bound buffer that fills its binding is shared unless an override targets a
        // uniform in it.
        let targets_bound = values.taken_overrides().any(|(n, v)| {
            let in_bound = |name: &str| {
                by_name.get(name).is_some_and(|&i| {
                    layout.bindings[layout.uniform_binding[i as usize] as usize]
                        .standalone_block
                        .map(PropName::as_str)
                        == Some(bound_name)
                })
            };
            in_bound(n.as_str())
                || matches!(v, PropertyValue::Texture { .. })
                    && TEXTURE_SUFFIXES
                        .iter()
                        .any(|s| in_bound(&format!("{n}{s}")))
        });
        let shares = bound.len() as u32
            >= layout
                .bindings
                .iter()
                .find(|b| b.standalone_block.map(PropName::as_str) == Some(bound_name))
                .map_or(u32::MAX, |b| b.size);
        // Never shared under an override that reaches it; always without overrides (other
        // overrides may keep a per-draw copy: that costs a copy, not a value).
        let bound_bit = layout
            .bindings
            .iter()
            .position(|b| b.standalone_block.map(PropName::as_str) == Some(bound_name))
            .map_or(0, |k| 1u8 << k);
        let reached = values.taken_overrides().any(|(n, _)| {
            layout
                .override_targets
                .get(n)
                .is_some_and(|target| target.binding_mask & bound_bit != 0)
        });
        if targets_bound || !shares {
            assert_eq!(caches.shared_constants.len(), 0, "overrides {overrides:?}");
        } else if !reached {
            assert_eq!(caches.shared_constants.len(), 1, "overrides {overrides:?}");
        }
        let mut reference = vec![0u8; size_of_program];
        fill_over_block_reference(
            program,
            &plan,
            &by_name,
            &layout,
            &block,
            &values,
            &mut reference,
        );
        assert_eq!(
            reference, over,
            "overrides {overrides:?}, instance {instance:?}, hidden {hidden:?}"
        );
        if !overrides.iter().any(|(_, v)| {
            matches!(
                v,
                PropertyValue::Array { .. } | PropertyValue::Texture { .. }
            )
        }) {
            assert_eq!(full, over, "overrides {overrides:?}, instance {instance:?}");
        }
    }
}

/// A uniform's global property, looked up once: missing until it is added, then followed
/// where it is as it is set again (and as other globals are added).
#[test]
fn a_global_slot_follows_the_globals_as_they_are_added_and_set() {
    use crate::protocol::owned::NameIndex;
    let slot = GlobalSlot::default();
    let mut globals: Vec<(PropName, PropertyValue)> = Vec::new();
    let mut index = NameIndex::default();
    let float = |v: Option<&PropertyValue>| match v {
        Some(PropertyValue::Float(f)) => Some(*f),
        _ => None,
    };
    let g = PropName::from("_G");
    assert_eq!(float(slot.find(&globals, &index, g)), None);
    globals.push(("_Other".into(), PropertyValue::Float(1.0)));
    index.refresh(&globals);
    assert_eq!(float(slot.find(&globals, &index, g)), None);
    globals.push((g, PropertyValue::Float(2.0)));
    index.refresh(&globals);
    assert_eq!(float(slot.find(&globals, &index, g)), Some(2.0));
    globals[1].1 = PropertyValue::Float(3.0);
    globals.push(("_More".into(), PropertyValue::Float(4.0)));
    index.refresh(&globals);
    assert_eq!(float(slot.find(&globals, &index, g)), Some(3.0));
    assert_eq!(float(slot.find(&globals, &index, g)), Some(3.0));
}

#[test]
fn uniforms_are_filled_by_name() {
    let lab = ShaderLab::parse(r#"Shader "S" { Properties { _Color ("C", Color) = (0.5, 1, 1, 1) _Cut ("Cut", Range(0,1)) = 0.25 } SubShader { Pass { } } }"#).unwrap();
    let material = Material {
        shader: "S".into(),
        properties: vec![(
            "_MainTex".into(),
            PropertyValue::Texture {
                handle: 7,
                st: [2.0, 3.0, 0.5, 0.0],
            },
        )],
        ..Default::default()
    };
    let mut model = [0.0; 16];
    for i in 0..4 {
        model[i * 5] = 1.0;
    }
    model[12] = 5.0;
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        instanced_properties: Vec::new(),
        mesh_instance_stride: Some(0),
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniforms: vec![
            uniform("unity_ObjectToWorld", 0, 4, 4),
            uniform("_Color", 64, 4, 1),
            uniform("_Cut", 80, 1, 1),
            uniform("_MainTex_ST", 96, 4, 1),
            uniform("_MainTex_TexelSize", 112, 4, 1),
            uniform("_ClipRect", 128, 4, 1),
            uniform("_Global", 144, 1, 1),
        ],
        uniform_size: 176,
        uniform_bindings: vec![unbound_shaders::UniformBinding {
            offset: 0,
            size: 176,
        }],
        textures: Vec::new(),
        texture_dims: Vec::new(),
        main_texture: true,
        keywords: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        blocks: vec![unbound_shaders::BlockRange {
            name: "Bound".into(),
            offset: 160,
            size: 16,
        }],
        extra_vertex_inputs: false,
        vertex_inputs: true,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };
    let size = |name: PropName| (name == "_MainTex").then_some((64, 32));
    let globals_index = Default::default();
    let values = DrawValues {
        gizmo_draw: false,
        default_rendering_layer: 1,
        color: [1.0; 4],
        sprite_color: [1.0; 4],
        globals_index: &globals_index,
        overrides: &[],
        hidden: None,
        model,
        view: model,
        proj: model,
        gpu_proj: model,
        flipped: false,
        reversed_z: false,
        camera_view: model,
        camera_proj: model,
        camera_clip_planes: None,
        screen: [960.0, 540.0],
        time: 1.0,
        linear: true,
        material: &material,
        lab: &lab,
        globals: &[(PropName::from("_Global"), PropertyValue::Float(3.0))],
        globals_revision: 0,
        textures_generation: 0,
        main_texture_handle: 0,
        texture_size: &size,
        constant_buffer: &|name| {
            (name == "Bound").then_some(ConstantBufferRef {
                handle: 1,
                revision: 1,
                offset: 0,
                bytes: &BOUND[..],
            })
        },
        instance: None,
        instance_empty: false,
        element: None,
    };
    let mut out = vec![0u8; 176];
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    fill(&program, &plan, &values, &mut out);
    let f = |at: usize| f32::from_le_bytes(out[at..at + 4].try_into().unwrap());
    assert_eq!(f(48), 5.0, "the model's translation");
    // A Color property in linear space: converted (0.5 → 0.214); alpha is not.
    assert!((f(64) - 0.214).abs() < 0.001 && f(76) == 1.0);
    assert_eq!(f(80), 0.25);
    assert_eq!([f(96), f(100), f(104)], [2.0, 3.0, 0.5]);
    assert_eq!([f(112), f(120), f(124)], [1.0 / 64.0, 64.0, 32.0]);
    assert_eq!(f(128), -2e10);
    assert_eq!(f(144), 3.0, "a global property");
    assert_eq!([f(160), f(172)], [7.0, 8.0], "a bound constant buffer");

    let mut instanced = program.clone();
    instanced.instanced_properties.push("_Color".into());
    let overrides = [
        ("_Color".into(), PropertyValue::Vector([1.0; 4])),
        ("_Cut".into(), PropertyValue::Float(0.75)),
    ];
    let later_instance = DrawValues {
        overrides: &overrides,
        instance: Some(1),
        ..values
    };
    fill(&instanced, &plan, &later_instance, &mut out);
    assert!(
        (f32::from_le_bytes(out[64..68].try_into().unwrap()) - 0.214).abs() < 0.001,
        "a scalar instanced property falls back to the material after instance zero"
    );
    assert_eq!(
        f32::from_le_bytes(out[80..84].try_into().unwrap()),
        0.75,
        "ordinary scalar uniforms apply to every instance"
    );
    let first_instance = DrawValues {
        instance: Some(0),
        ..later_instance
    };
    fill(&instanced, &plan, &first_instance, &mut out);
    assert_eq!(
        f32::from_le_bytes(out[64..68].try_into().unwrap()),
        1.0,
        "instance zero takes the scalar"
    );
    instanced.uniforms.push(Uniform {
        count: 2,
        stride: 16,
        ..uniform("_Palette", 176, 4, 1)
    });
    instanced.uniform_size = 208;
    let shared: std::sync::Arc<[f32]> = [0.25, 0.25, 0.25, 0.25, 0.75, 0.75, 0.75, 0.75].into();
    let array = PropertyValue::Array {
        components: 4,
        data: shared.clone(),
    };
    let overrides = [
        ("_Palette".into(), array.clone()),
        ("_Color".into(), array.clone()),
        (
            "_Cut".into(),
            PropertyValue::Array {
                components: 1,
                data: [0.125, 0.5].into(),
            },
        ),
    ];
    let instance = DrawValues {
        overrides: &overrides,
        instance: Some(1),
        ..values
    };
    let mut plan = plan.clone();
    plan.push(Source::Named);
    out.resize(208, 0);
    fill(&instanced, &plan, &instance, &mut out);
    let f = |out: &[u8], at: usize| f32::from_le_bytes(out[at..at + 4].try_into().unwrap());
    assert_eq!(
        f(&out, 64),
        0.75,
        "declared instanced arrays select their element"
    );
    assert_eq!(
        f(&out, 80),
        0.5,
        "so do ordinary scalar uniforms of an array"
    );
    assert_eq!(
        [f(&out, 176), f(&out, 192)],
        [0.25, 0.75],
        "ordinary uniform arrays retain every element"
    );
    let past = DrawValues {
        instance: Some(2),
        ..instance
    };
    fill(&instanced, &plan, &past, &mut out);
    assert!(
        (f(&out, 64) - 0.214).abs() < 0.001 && f(&out, 80) == 0.25,
        "past an array's end the material's value applies"
    );
    // An instance an instance multiplier adds past the call's count has no instance data.
    let added = DrawValues {
        model: [0.0; 16],
        instance: Some(2),
        instance_empty: true,
        ..instance
    };
    out.fill(0xff);
    fill(&instanced, &plan, &added, &mut out);
    assert_eq!(
        [f(&out, 64), f(&out, 76), f(&out, 80)],
        [0.0; 3],
        "its instanced properties and the call's arrays read zero"
    );
    assert_eq!(
        [f(&out, 96), f(&out, 144), f(&out, 176), f(&out, 192)],
        [2.0, 3.0, 0.25, 0.75],
        "ordinary uniforms, globals and uniform arrays keep their values"
    );
    // Its inverse matrix is zero too, where a zero matrix's inverse would be the identity.
    let mut inverted = instanced.clone();
    inverted
        .uniforms
        .push(uniform("unity_WorldToObject", 208, 4, 4));
    inverted.uniform_size = 272;
    let mut inverted_plan = plan.clone();
    inverted_plan.push(Source::of("unity_WorldToObject"));
    let mut block = vec![0xffu8; 272];
    let world_to_object =
        |block: &[u8]| -> Vec<f32> { (0..16).map(|k| f(block, 208 + 4 * k)).collect() };
    fill(&inverted, &inverted_plan, &past, &mut block);
    assert_eq!(
        world_to_object(&block),
        inverse(&model).to_vec(),
        "an instance's own inverse"
    );
    fill(&inverted, &inverted_plan, &added, &mut block);
    assert_eq!(
        world_to_object(&block),
        vec![0.0; 16],
        "an added instance's is zero"
    );
    let not_instance = DrawValues {
        instance: None,
        ..instance
    };
    fill(&instanced, &plan, &not_instance, &mut out);
    assert!(
        (f(&out, 64) - 0.214).abs() < 0.001,
        "outside mesh instancing an instanced property's array keeps the material's value"
    );
    instanced.uniforms.push(Uniform {
        count: 1,
        stride: 16,
        ..uniform("_Single", 208, 4, 1)
    });
    instanced.uniform_size = 224;
    plan.push(Source::Named);
    let overrides = [(
        "_Single".into(),
        PropertyValue::Array {
            components: 4,
            data: vec![0.5; 4].into(),
        },
    )];
    let instance = DrawValues {
        overrides: &overrides,
        instance: Some(0),
        ..values
    };
    out.resize(224, 0);
    fill(&instanced, &plan, &instance, &mut out);
    assert_eq!(
        f(&out, 208),
        0.5,
        "a one-element uniform array is still an array"
    );
}

/// Typed slots: only float slots are filterable; integer and depth slots bind their types.
#[test]
fn slot_texel_types_select_the_layout_sample_type() {
    use unbound_shaders::SampleKind;
    assert_eq!(
        sample_type(SampleKind::Float),
        wgpu::TextureSampleType::Float { filterable: true }
    );
    assert_eq!(sample_type(SampleKind::Sint), wgpu::TextureSampleType::Sint);
    assert_eq!(sample_type(SampleKind::Uint), wgpu::TextureSampleType::Uint);
    assert_eq!(
        sample_type(SampleKind::Depth),
        wgpu::TextureSampleType::Depth
    );
}

/// A standalone cbuffer bound by name (such as Forward+ tile/z-bin tables) is copied once per
/// `(handle, revision, binding_size)` and shared across draws by offset; revision changes,
/// short buffers and overrides inside the cbuffer stay isolated and byte-exact.
#[test]
fn standalone_constant_buffers_are_shared_across_draws() {
    let lab = ShaderLab::parse(r#"Shader "S" { Properties {} SubShader { Pass { } } }"#).unwrap();
    let material = Material {
        shader: "S".into(),
        ..Default::default()
    };
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        uniforms: vec![
            uniform("unity_ObjectToWorld", 0, 4, 4),
            uniform("urp_Tiles", 256, 4, 1),
        ],
        instanced_properties: Vec::new(),
        mesh_instance_stride: Some(0),
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 256 + 16384,
        uniform_bindings: vec![
            unbound_shaders::UniformBinding {
                offset: 0,
                size: 64,
            },
            unbound_shaders::UniformBinding {
                offset: 256,
                size: 16384,
            },
        ],
        textures: Vec::new(),
        texture_dims: Vec::new(),
        main_texture: false,
        keywords: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        blocks: vec![
            unbound_shaders::BlockRange {
                name: "UnityPerDraw".into(),
                offset: 0,
                size: 64,
            },
            unbound_shaders::BlockRange {
                name: "urp_TileBuffer".into(),
                offset: 256,
                size: 16384,
            },
        ],
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        extra_vertex_inputs: false,
        vertex_inputs: true,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let layout = ProgramBindings::of(&program, &plan);
    assert_eq!(
        layout.bindings[0].standalone_block.map(PropName::as_str),
        Some("UnityPerDraw")
    );
    assert_eq!(
        layout.bindings[1].standalone_block.map(PropName::as_str),
        Some("urp_TileBuffer")
    );
    let block = material_block(&program, &plan, &layout, &material, &lab, true);
    assert!(
        block.binding_bytes[1].is_empty(),
        "no static bytes in tile binding"
    );

    let tiles_v1 = vec![0x3Cu8; 16384];
    let tiles_v2 = vec![0x5Au8; 16384];
    let short_tiles = vec![0x77u8; 64];
    let mut model1 = [0.0f32; 16];
    model1[12] = 1.0;
    let mut model2 = [0.0f32; 16];
    model2[12] = 2.0;
    let globals_index = Default::default();
    let size = |_: PropName| None;
    let none_cb = |_: PropName| None;
    let base = DrawValues {
        gizmo_draw: false,
        default_rendering_layer: 1,
        color: [1.0; 4],
        sprite_color: [1.0; 4],
        model: model1,
        view: model1,
        proj: model1,
        gpu_proj: model1,
        flipped: false,
        reversed_z: false,
        camera_view: model1,
        camera_proj: model1,
        camera_clip_planes: None,
        screen: [1280.0, 720.0],
        time: 0.0,
        linear: true,
        material: &material,
        overrides: &[],
        hidden: None,
        lab: &lab,
        globals: &[],
        globals_index: &globals_index,
        globals_revision: 0,
        textures_generation: 0,
        main_texture_handle: 0,
        texture_size: &size,
        constant_buffer: &none_cb,
        instance: None,
        instance_empty: false,
        element: None,
    };

    let mut caches = UniformCaches::default();
    let cam = CachedCamera::compute(1, CameraInput::from_values(&base), &base);

    let cb1 = |name: PropName| {
        (name == "urp_TileBuffer").then_some(ConstantBufferRef {
            handle: 42,
            revision: 1,
            offset: 0,
            bytes: &tiles_v1,
        })
    };
    let v1 = DrawValues {
        model: model1,
        constant_buffer: &cb1,
        ..base
    };
    let d1 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v1,
        &cam,
        &mut caches,
    );
    let len_after_d1 = caches.data.len();
    let v2 = DrawValues {
        model: model2,
        constant_buffer: &cb1,
        ..base
    };
    let d2 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v2,
        &cam,
        &mut caches,
    );
    assert_eq!(
        d1.offsets[1], d2.offsets[1],
        "second draw reuses shared tile buffer"
    );
    assert_ne!(
        d1.offsets[0], d2.offsets[0],
        "per-draw binding stays distinct"
    );
    assert_eq!(
        caches.data.len() - len_after_d1,
        DRAW_SLOT as usize,
        "second draw only allocates its 256-byte per-draw binding"
    );
    assert_eq!(
        &caches.data[d1.offsets[1] as usize..d1.offsets[1] as usize + 16384],
        &tiles_v1[..]
    );

    // Updated revision allocates a new shared copy without mutating d1/d2's bytes.
    let cb2 = |name: PropName| {
        (name == "urp_TileBuffer").then_some(ConstantBufferRef {
            handle: 42,
            revision: 2,
            offset: 0,
            bytes: &tiles_v2,
        })
    };
    let v3 = DrawValues {
        model: model1,
        constant_buffer: &cb2,
        ..base
    };
    let d3 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v3,
        &cam,
        &mut caches,
    );
    assert_ne!(d3.offsets[1], d1.offsets[1]);
    assert_eq!(
        &caches.data[d1.offsets[1] as usize..d1.offsets[1] as usize + 16384],
        &tiles_v1[..]
    );
    assert_eq!(
        &caches.data[d3.offsets[1] as usize..d3.offsets[1] as usize + 16384],
        &tiles_v2[..]
    );

    // Draw override targeting a uniform inside the standalone cbuffer falls back to per-draw
    // so the override applies without mutating the shared copy.
    let overrides = [(
        PropName::from("urp_Tiles"),
        PropertyValue::Vector([9.0, 8.0, 7.0, 6.0]),
    )];
    let v4 = DrawValues {
        model: model1,
        constant_buffer: &cb1,
        overrides: &overrides,
        ..base
    };
    let d4 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v4,
        &cam,
        &mut caches,
    );
    assert_ne!(d4.offsets[1], d1.offsets[1]);
    assert_eq!(
        f32::from_le_bytes(
            caches.data[d4.offsets[1] as usize..d4.offsets[1] as usize + 4]
                .try_into()
                .unwrap()
        ),
        9.0
    );
    assert_eq!(
        &caches.data[d1.offsets[1] as usize..d1.offsets[1] as usize + 16384],
        &tiles_v1[..]
    );

    // A buffer shorter than the binding falls back to per-draw so trailing bytes match.
    let cb_short = |name: PropName| {
        (name == "urp_TileBuffer").then_some(ConstantBufferRef {
            handle: 99,
            revision: 1,
            offset: 0,
            bytes: &short_tiles,
        })
    };
    let v5 = DrawValues {
        model: model1,
        constant_buffer: &cb_short,
        ..base
    };
    let d5 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v5,
        &cam,
        &mut caches,
    );
    assert_eq!(
        &caches.data[d5.offsets[1] as usize..d5.offsets[1] as usize + 64],
        &short_tiles[..]
    );
    assert!(
        caches.data[d5.offsets[1] as usize + 64..d5.offsets[1] as usize + 16384]
            .iter()
            .all(|&b| b == 0)
    );
}

/// The cached binding of a draw is reused only while what its values come from is the same:
/// a material texture's `_ST` (another material), a `_TexelSize` (a texture resized), the
/// main texture's (another main texture) and a bound constant buffer's bytes (a new revision).
/// Each draw's binding is what a full fill of it writes.
#[test]
fn a_cached_binding_follows_materials_textures_and_bound_buffers() {
    let lab = ShaderLab::parse(r#"Shader "S" { Properties {} SubShader { Pass { } } }"#).unwrap();
    let material = |st: [f32; 4]| Material {
        shader: "S".into(),
        properties: vec![
            ("_Detail".into(), PropertyValue::Texture { handle: 5, st }),
            (
                "_MainTex".into(),
                PropertyValue::Texture {
                    handle: 6,
                    st: [1.0, 1.0, 0.0, 0.0],
                },
            ),
        ],
        ..Default::default()
    };
    let (mat_a, mat_b) = (
        material([2.0, 2.0, 0.5, 0.0]),
        material([3.0, 1.0, 0.0, 0.25]),
    );
    // Binding 0: per draw. Binding 1: texture-derived values, no static bytes. Binding 2: a
    // bound cbuffer beside a global (two blocks: not a standalone binding).
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        uniforms: vec![
            uniform("unity_ObjectToWorld", 0, 4, 4),
            uniform("_Detail_ST", 256, 4, 1),
            uniform("_Detail_TexelSize", 272, 4, 1),
            uniform("_MainTex_TexelSize", 288, 4, 1),
            uniform("_Bound", 512, 4, 1),
            uniform("_G", 528, 4, 1),
        ],
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 544,
        uniform_bindings: vec![
            unbound_shaders::UniformBinding {
                offset: 0,
                size: 64,
            },
            unbound_shaders::UniformBinding {
                offset: 256,
                size: 48,
            },
            unbound_shaders::UniformBinding {
                offset: 512,
                size: 32,
            },
        ],
        textures: vec!["_Detail".into(), "_MainTex".into()],
        texture_dims: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        main_texture: true,
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        keywords: Vec::new(),
        blocks: vec![
            unbound_shaders::BlockRange {
                name: "Params".into(),
                offset: 512,
                size: 16,
            },
            unbound_shaders::BlockRange {
                name: "$Global".into(),
                offset: 528,
                size: 16,
            },
        ],
        extra_vertex_inputs: false,
        vertex_inputs: true,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let layout = ProgramBindings::of(&program, &plan);
    assert!(!layout.bindings[1].has_per_draw_builtin && !layout.bindings[2].has_per_draw_builtin);
    assert!(layout.bindings[2].standalone_block.is_none());
    let block_a = material_block(&program, &plan, &layout, &mat_a, &lab, true);
    let block_b = material_block(&program, &plan, &layout, &mat_b, &lab, true);

    let globals = vec![(
        PropName::from("_G"),
        PropertyValue::Vector([4.0, 3.0, 2.0, 1.0]),
    )];
    let mut globals_index = crate::protocol::owned::NameIndex::default();
    globals_index.refresh(&globals);
    let small = |name: PropName| match name.as_str() {
        "_Detail" => Some((64, 32)),
        "_MainTex" => Some((128, 128)),
        _ => None,
    };
    let resized = |name: PropName| match name.as_str() {
        "_Detail" => Some((256, 16)),
        "_MainTex" => Some((128, 128)),
        _ => None,
    };
    let other_main = |name: PropName| match name.as_str() {
        "_Detail" => Some((64, 32)),
        "_MainTex" => Some((32, 8)),
        _ => None,
    };
    let params_1 = 1.0f32.to_le_bytes().repeat(4);
    let params_2 = 7.0f32.to_le_bytes().repeat(4);
    let bound_1 = |name: PropName| {
        (name == "Params").then_some(ConstantBufferRef {
            handle: 3,
            revision: 1,
            offset: 0,
            bytes: &params_1,
        })
    };
    let bound_2 = |name: PropName| {
        (name == "Params").then_some(ConstantBufferRef {
            handle: 3,
            revision: 2,
            offset: 0,
            bytes: &params_2,
        })
    };
    let ident = {
        let mut m = [0.0f32; 16];
        for i in 0..4 {
            m[i * 5] = 1.0;
        }
        m
    };
    let base = DrawValues {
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
        screen: [1280.0, 720.0],
        time: 1.0,
        linear: true,
        material: &mat_a,
        overrides: &[],
        hidden: None,
        lab: &lab,
        globals: &globals,
        globals_index: &globals_index,
        globals_revision: 1,
        textures_generation: 1,
        main_texture_handle: 6,
        texture_size: &small,
        constant_buffer: &bound_1,
        instance: None,
        instance_empty: false,
        element: None,
    };
    let cam = CachedCamera::compute(1, CameraInput::from_values(&base), &base);
    let mut caches = UniformCaches::default();
    // Pushes a draw; returns its binding offsets after checking each binding's bytes.
    let mut draw = |values: &DrawValues, block: &MaterialBlock| {
        let offsets = push_program_uniforms(
            7,
            &program,
            &plan,
            &layout,
            Some(block),
            values,
            &cam,
            &mut caches,
        );
        let mut full = vec![0u8; program.uniform_size as usize];
        fill(&program, &plan, values, &mut full);
        for k in 1..3 {
            let b = &layout.bindings[k];
            let at = offsets.offsets[k] as usize;
            assert_eq!(
                &caches.data[at..at + b.size as usize],
                &full[b.offset as usize..(b.offset + b.size) as usize],
                "binding {k}"
            );
        }
        [offsets.offsets[1], offsets.offsets[2]]
    };
    let first = draw(&base, &block_a);
    // The same draw again: both bindings reused.
    assert_eq!(draw(&base, &block_a), first);
    // Another material: its texture's `_ST` differs.
    let other_material = draw(
        &DrawValues {
            material: &mat_b,
            ..base
        },
        &block_b,
    );
    assert_ne!(other_material[0], first[0]);
    // A texture resized (a new generation): its `_TexelSize` differs.
    let resized_texture = draw(
        &DrawValues {
            textures_generation: 2,
            texture_size: &resized,
            ..base
        },
        &block_a,
    );
    assert_ne!(resized_texture[0], first[0]);
    // Another main texture: `_MainTex_TexelSize` differs.
    let main = draw(
        &DrawValues {
            main_texture_handle: 9,
            texture_size: &other_main,
            ..base
        },
        &block_a,
    );
    assert_ne!(main[0], first[0]);
    // The bound buffer's next revision: binding 2's bytes differ.
    let rewritten = draw(
        &DrawValues {
            constant_buffer: &bound_2,
            ..base
        },
        &block_a,
    );
    assert_ne!(rewritten[1], first[1]);
}

#[test]
fn shared_global_binding_and_camera_cache_reuse_and_invalidate() {
    use unbound_shaders::{BlockRange, Uniform, UniformBinding};

    let lab = ShaderLab::parse(
        r#"Shader "S" { Properties { _Color ("C", Color) = (1, 1, 1, 1) } SubShader { Pass { } } }"#,
    )
    .unwrap();
    let mat_a = Material {
        shader: "S".into(),
        properties: vec![("_Color".into(), PropertyValue::Vector([0.2, 0.4, 0.6, 1.0]))],
        ..Default::default()
    };
    let mat_b = Material {
        shader: "S".into(),
        properties: vec![("_Color".into(), PropertyValue::Vector([0.8, 0.1, 0.2, 1.0]))],
        ..Default::default()
    };
    let scalar = |name: &str, offset: u32, rows: u32, columns: u32| Uniform {
        name: name.into(),
        offset,
        rows,
        columns,
        count: 1,
        stride: 0,
        scalar: Scalar::Float,
        unread: false,
    };
    // Binding 0: UnityPerDraw + UnityPerMaterial (per-draw + per-material).
    // Binding 1: $Global (camera built-in + global scalar + unread per-draw built-in).
    // Binding 2: AdditionalLights (camera-free global array).
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        uniforms: vec![
            scalar("unity_ObjectToWorld", 0, 4, 4),
            scalar("_Color", 64, 4, 1),
            scalar("unity_MatrixVP", 256, 4, 4),
            scalar("_WorldSpaceCameraPos", 320, 4, 1),
            scalar("_MainLightIntensity", 336, 1, 1),
            Uniform {
                name: "glstate_matrix_transpose_modelview0".into(),
                offset: 352,
                rows: 4,
                columns: 4,
                count: 1,
                stride: 0,
                scalar: Scalar::Float,
                unread: true,
            },
            Uniform {
                name: "_AdditionalLightsColor".into(),
                offset: 512,
                rows: 4,
                columns: 1,
                count: 4,
                stride: 16,
                scalar: Scalar::Float,
                unread: false,
            },
        ],
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 576,
        uniform_bindings: vec![
            UniformBinding {
                offset: 0,
                size: 80,
            },
            UniformBinding {
                offset: 256,
                size: 160,
            },
            UniformBinding {
                offset: 512,
                size: 64,
            },
        ],
        textures: Vec::new(),
        texture_dims: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        main_texture: false,
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        keywords: Vec::new(),
        blocks: vec![
            BlockRange {
                name: "UnityPerDraw".into(),
                offset: 0,
                size: 64,
            },
            BlockRange {
                name: "UnityPerMaterial".into(),
                offset: 64,
                size: 16,
            },
            BlockRange {
                name: "$Global".into(),
                offset: 256,
                size: 160,
            },
            BlockRange {
                name: "AdditionalLights".into(),
                offset: 512,
                size: 64,
            },
        ],
        extra_vertex_inputs: false,
        vertex_inputs: true,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };

    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let layout = ProgramBindings::of(&program, &plan);
    assert!(layout.bindings[0].has_per_draw_builtin);
    assert!(!layout.bindings[1].has_per_draw_builtin && layout.bindings[1].has_camera_builtin);
    assert!(!layout.bindings[2].has_per_draw_builtin && !layout.bindings[2].has_camera_builtin);

    let block_a = material_block(&program, &plan, &layout, &mat_a, &lab, true);
    let block_b = material_block(&program, &plan, &layout, &mat_b, &lab, true);
    assert!(block_a.binding_material_dependent[0]);
    assert!(!block_a.binding_material_dependent[1]);
    assert!(!block_a.binding_material_dependent[2]);

    let ident = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let mut view1 = ident;
    view1[12] = 3.0;
    view1[13] = 4.0;
    view1[14] = -5.0;
    let mut view2 = ident;
    view2[12] = -9.0;
    let mut proj = ident;
    proj[0] = 1.5;
    proj[5] = 2.0;
    proj[10] = -1.02;
    proj[11] = -1.0;
    proj[14] = -0.2;
    proj[15] = 0.0;

    let mut model1 = ident;
    model1[12] = 10.0;
    let mut model2 = ident;
    model2[12] = 20.0;

    let globals1 = vec![
        (
            PropName::from("_MainLightIntensity"),
            PropertyValue::Float(2.5),
        ),
        (
            PropName::from("_AdditionalLightsColor"),
            PropertyValue::Array {
                components: 4,
                data: vec![1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0].into(),
            },
        ),
    ];
    let mut globals_index1 = crate::protocol::owned::NameIndex::default();
    globals_index1.refresh(&globals1);
    let size = |_: PropName| None;
    let none_cb = |_: PropName| None;

    let base = DrawValues {
        gizmo_draw: false,
        default_rendering_layer: 1,
        color: [1.0; 4],
        sprite_color: [1.0; 4],
        model: model1,
        view: view1,
        proj,
        gpu_proj: proj,
        flipped: false,
        reversed_z: true,
        camera_view: view1,
        camera_proj: proj,
        camera_clip_planes: None,
        screen: [1280.0, 720.0],
        time: 1.5,
        linear: true,
        material: &mat_a,
        overrides: &[],
        hidden: None,
        lab: &lab,
        globals: &globals1,
        globals_index: &globals_index1,
        globals_revision: 1,
        textures_generation: 1,
        main_texture_handle: 0,
        texture_size: &size,
        constant_buffer: &none_cb,
        instance: None,
        instance_empty: false,
        element: None,
    };

    // CachedCamera must match uncached builtin_value bit-for-bit.
    let cam1 = CachedCamera::compute(1, CameraInput::from_values(&base), &base);
    for which in [
        Builtin::MatrixInvV,
        Builtin::MatrixVP,
        Builtin::InvProjection,
        Builtin::WorldToCamera,
        Builtin::CameraToWorld,
        Builtin::CameraPos,
        Builtin::ProjectionParams,
        Builtin::ScreenParams,
        Builtin::ZBufferParams,
        Builtin::OrthoParams,
        Builtin::Time,
        Builtin::SinTime,
        Builtin::CosTime,
    ] {
        let a = builtin_value(which, PropName::EMPTY, PropName::EMPTY, &base, &[], None).unwrap();
        let b = builtin_value(
            which,
            PropName::EMPTY,
            PropName::EMPTY,
            &base,
            &[],
            Some(&cam1),
        )
        .unwrap();
        assert_eq!(
            a.as_slice().iter().map(|x| x.to_bits()).collect::<Vec<_>>(),
            b.as_slice().iter().map(|x| x.to_bits()).collect::<Vec<_>>(),
            "CachedCamera mismatch for {which:?}"
        );
    }

    let mut caches = UniformCaches::default();

    // Draw 1 (mat_a, model1) populates bindings 0, 1, 2.
    let d1 = push_program_uniforms(
        7,
        &program,
        &plan,
        &layout,
        Some(&block_a),
        &base,
        &cam1,
        &mut caches,
    );
    let len_after_d1 = caches.data.len();

    // Draw 2 (mat_b, model2, same camera & globals) MUST reuse BOTH binding 1 and binding 2!
    let v2 = DrawValues {
        model: model2,
        material: &mat_b,
        ..base
    };
    let d2 = push_program_uniforms(
        7,
        &program,
        &plan,
        &layout,
        Some(&block_b),
        &v2,
        &cam1,
        &mut caches,
    );
    assert_ne!(
        d1.offsets[0], d2.offsets[0],
        "per-draw binding stays distinct"
    );
    assert_eq!(
        d1.offsets[1], d2.offsets[1],
        "shared $Global reused across materials"
    );
    assert_eq!(
        d1.offsets[2], d2.offsets[2],
        "shared AdditionalLights reused across materials"
    );
    assert_eq!(
        caches.data.len() - len_after_d1,
        DRAW_SLOT as usize,
        "second draw only allocates per-draw binding 0"
    );

    // Verify bit-exact parity with uncached full fill for all read uniforms of draw 2.
    let mut full2 = vec![0u8; program.uniform_size as usize];
    fill(&program, &plan, &v2, &mut full2);
    for (k, bp) in layout.bindings.iter().enumerate() {
        let at = d2.offsets[k] as usize;
        let lo = bp.offset as usize;
        let len = if k == 1 { 96 } else { bp.size as usize };
        assert_eq!(
            &caches.data[at..at + len],
            &full2[lo..lo + len],
            "binding {k} read bytes must match uncached fill"
        );
    }

    // Camera change invalidates binding 1 (has_camera_builtin) while binding 2 stays shared!
    let v3 = DrawValues {
        view: view2,
        camera_view: view2,
        ..base
    };
    let cam2 = CachedCamera::compute(2, CameraInput::from_values(&v3), &v3);
    let d3 = push_program_uniforms(
        7,
        &program,
        &plan,
        &layout,
        Some(&block_a),
        &v3,
        &cam2,
        &mut caches,
    );
    assert_ne!(
        d3.offsets[1], d1.offsets[1],
        "camera change invalidates $Global"
    );
    assert_eq!(
        d3.offsets[2], d1.offsets[2],
        "camera-free AdditionalLights stays shared"
    );

    // Globals revision change invalidates both binding 1 and binding 2.
    let globals2 = vec![
        (
            PropName::from("_MainLightIntensity"),
            PropertyValue::Float(9.0),
        ),
        (
            PropName::from("_AdditionalLightsColor"),
            PropertyValue::Array {
                components: 4,
                data: vec![9.0, 8.0, 7.0, 6.0].into(),
            },
        ),
    ];
    let mut globals_index2 = crate::protocol::owned::NameIndex::default();
    globals_index2.refresh(&globals2);
    let v4 = DrawValues {
        globals: &globals2,
        globals_index: &globals_index2,
        globals_revision: 2,
        ..base
    };
    let d4 = push_program_uniforms(
        7,
        &program,
        &plan,
        &layout,
        Some(&block_a),
        &v4,
        &cam1,
        &mut caches,
    );
    assert_ne!(d4.offsets[1], d1.offsets[1]);
    assert_ne!(d4.offsets[2], d1.offsets[2]);

    // Draw override targeting a uniform in binding 1 bypasses cache without poisoning d1.
    let overrides = [(
        PropName::from("_MainLightIntensity"),
        PropertyValue::Float(42.0),
    )];
    let v5 = DrawValues {
        overrides: &overrides,
        ..base
    };
    let d5 = push_program_uniforms(
        7,
        &program,
        &plan,
        &layout,
        Some(&block_a),
        &v5,
        &cam1,
        &mut caches,
    );
    assert_ne!(
        d5.offsets[1], d1.offsets[1],
        "override bypasses shared binding 1"
    );
    assert_eq!(
        d5.offsets[2], d1.offsets[2],
        "unaffected binding 2 stays shared"
    );
    assert_eq!(
        f32::from_le_bytes(
            caches.data[d5.offsets[1] as usize + 80..d5.offsets[1] as usize + 84]
                .try_into()
                .unwrap()
        ),
        42.0
    );
    assert_eq!(
        f32::from_le_bytes(
            caches.data[d1.offsets[1] as usize + 80..d1.offsets[1] as usize + 84]
                .try_into()
                .unwrap()
        ),
        2.5
    );
}

#[test]
fn constant_buffer_non_zero_offset_slices_and_separates_cache_entries() {
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        uniforms: vec![
            uniform("unity_ObjectToWorld", 0, 16, 1),
            uniform("_SliceVal", 256, 4, 1),
        ],
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 272,
        uniform_bindings: vec![
            unbound_shaders::UniformBinding {
                offset: 0,
                size: 64,
            },
            unbound_shaders::UniformBinding {
                offset: 256,
                size: 16,
            },
        ],
        textures: Vec::new(),
        texture_dims: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        main_texture: false,
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        keywords: Vec::new(),
        blocks: vec![unbound_shaders::BlockRange {
            name: "SliceCBuffer".into(),
            offset: 256,
            size: 16,
        }],
        extra_vertex_inputs: false,
        vertex_inputs: true,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let layout = ProgramBindings::of(&program, &plan);
    let lab = ShaderLab::default();
    let mat = Material::default();
    let block = material_block(&program, &plan, &layout, &mat, &lab, true);
    let globals = Vec::new();
    let globals_index = crate::protocol::owned::NameIndex::default();
    let no_tex = |_name: PropName| None;
    let mut backing = Vec::with_capacity(32);
    for f in [1.0f32, 2.0, 3.0, 4.0, 9.0, 8.0, 7.0, 6.0] {
        backing.extend_from_slice(&f.to_le_bytes());
    }
    let slice_0 = |name: PropName| {
        (name == "SliceCBuffer").then_some(ConstantBufferRef {
            handle: 77,
            revision: 1,
            offset: 0,
            bytes: &backing[0..16],
        })
    };
    let slice_1 = |name: PropName| {
        (name == "SliceCBuffer").then_some(ConstantBufferRef {
            handle: 77,
            revision: 1,
            offset: 16,
            bytes: &backing[16..32],
        })
    };
    let mut caches = UniformCaches::default();
    let ident = {
        let mut m = [0.0f32; 16];
        for i in 0..4 {
            m[i * 5] = 1.0;
        }
        m
    };
    let base = DrawValues {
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
        screen: [1280.0, 720.0],
        time: 0.0,
        linear: true,
        material: &mat,
        overrides: &[],
        hidden: None,
        lab: &lab,
        globals: &globals,
        globals_index: &globals_index,
        globals_revision: 1,
        textures_generation: 1,
        main_texture_handle: 0,
        texture_size: &no_tex,
        constant_buffer: &slice_0,
        instance: None,
        instance_empty: false,
        element: None,
    };
    let cam = CachedCamera::compute(1, CameraInput::from_values(&base), &base);
    let d0 = push_program_uniforms(
        1,
        &program,
        &plan,
        &layout,
        Some(&block),
        &base,
        &cam,
        &mut caches,
    );
    let d0_again = push_program_uniforms(
        1,
        &program,
        &plan,
        &layout,
        Some(&block),
        &base,
        &cam,
        &mut caches,
    );
    assert_eq!(
        d0.offsets[1], d0_again.offsets[1],
        "same handle+revision+offset reuses cached slice"
    );

    let v1 = DrawValues {
        constant_buffer: &slice_1,
        ..base
    };
    let d1 = push_program_uniforms(
        1,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v1,
        &cam,
        &mut caches,
    );
    assert_ne!(
        d0.offsets[1], d1.offsets[1],
        "same handle+revision at a different offset must not collide in shared_constants"
    );
    let read_f32 = |off: u32| {
        f32::from_le_bytes(
            caches.data[off as usize..off as usize + 4]
                .try_into()
                .unwrap(),
        )
    };
    assert_eq!(read_f32(d0.offsets[1]), 1.0);
    assert_eq!(read_f32(d1.offsets[1]), 9.0);
}

#[test]
fn canonical_variant_fallback_does_not_leak_dangling_ptr_key_into_ids() {
    let instance = wgpu::Instance::default();
    let Some(adapter) =
        crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::default(),
            compatible_surface: None,
            force_fallback_adapter: false,
            ..Default::default()
        }))
        .ok()
    else {
        return;
    };
    let Ok((device, _queue)) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
            label: Some("canonical-fallback-test"),
            required_features: wgpu::Features::empty(),
            required_limits: adapter.limits(),
            experimental_features: wgpu::ExperimentalFeatures::disabled(),
            memory_hints: wgpu::MemoryHints::default(),
            trace: wgpu::Trace::Off,
        }))
    else {
        return;
    };
    let main_texture_layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: Some("test-main-tex"),
        entries: &[],
    });

    let minimal_wgsl_vs = "@vertex fn vs_main() -> @builtin(position) vec4<f32> { return vec4<f32>(0.0, 0.0, 0.0, 1.0); }";
    let minimal_wgsl_fs_a = "@fragment fn fs_main() -> @location(0) vec4<f32> { return vec4<f32>(1.0, 0.0, 0.0, 1.0); }";
    let minimal_wgsl_fs_b = "@fragment fn fs_main() -> @location(0) vec4<f32> { return vec4<f32>(0.0, 1.0, 0.0, 1.0); }";

    let make_compiled = |fs: &str| Compiled {
        vertex: minimal_wgsl_vs.to_string(),
        fragment: fs.to_string(),
        vertex_entry: "vs_main".to_string(),
        fragment_entry: "fs_main".to_string(),
        uniforms: Vec::new(),
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 0,
        uniform_bindings: Vec::new(),
        textures: Vec::new(),
        texture_dims: Vec::new(),
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        main_texture: false,
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        keywords: Vec::new(),
        blocks: Vec::new(),
        extra_vertex_inputs: false,
        vertex_inputs: false,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };

    let bundle = unbound_shaders::bundle::PrecompiledShaderBundle {
        device: "test-gpu".into(),
        unity_version: "6000.0.71f1".into(),
        shaders: vec![
            unbound_shaders::bundle::PackedShaderEntry {
                name: "Test/ShaderA".into(),
                guid: None,
                virtual_path: "precompiled/ShaderA.shader".into(),
                stripped_shaderlab: "Shader \"Test/ShaderA\" { SubShader { Pass {} } }".into(),
            },
            unbound_shaders::bundle::PackedShaderEntry {
                name: "Test/ShaderB".into(),
                guid: None,
                virtual_path: "precompiled/ShaderB.shader".into(),
                stripped_shaderlab: "Shader \"Test/ShaderB\" { SubShader { Pass {} } }".into(),
            },
        ],
        variants: vec![
            unbound_shaders::bundle::PrecompiledVariant {
                shader_name: "Test/ShaderA".into(),
                program_key: "pk_shader_a".into(),
                keywords: Vec::new(),
                linear: false,
                uav_formats: Vec::new(),
                compiled: make_compiled(minimal_wgsl_fs_a),
            },
            unbound_shaders::bundle::PrecompiledVariant {
                shader_name: "Test/ShaderB".into(),
                program_key: "pk_shader_b".into(),
                keywords: Vec::new(),
                linear: false,
                uav_formats: Vec::new(),
                compiled: make_compiled(minimal_wgsl_fs_b),
            },
        ],
        compute_kernels: Vec::new(),
    };

    let encoded = bundle.encode().expect("encode v4 bundle");
    let tmp_dir = std::env::temp_dir().join(format!(
        "unbound-render-canonical-test-{}",
        std::process::id()
    ));
    let _ = std::fs::create_dir_all(&tmp_dir);
    let path = tmp_dir.join("shaders.ushader");
    std::fs::write(&path, &encoded).expect("write v4 bundle");
    let (precompiled, _) = unbound_shaders::bundle::PrecompiledShaderIndex::open_file(&path, None)
        .expect("open lazy v4 bundle");

    let mut shaders = CompiledPrograms::new(None).with_precompiled(Arc::new(precompiled));
    let prog_a = unbound_shaders::Program {
        cg: false,
        source: "// __UNBOUND_PRECOMPILED__:pk_shader_a\n".into(),
        file: std::path::PathBuf::from("precompiled/ShaderA.shader"),
        light_mode: None,
    };
    let prog_b = unbound_shaders::Program {
        cg: false,
        source: "// __UNBOUND_PRECOMPILED__:pk_shader_b\n".into(),
        file: std::path::PathBuf::from("precompiled/ShaderB.shader"),
        light_mode: None,
    };

    let id_a_1 = shaders
        .variant(
            &device,
            "Test/ShaderA",
            &prog_a,
            &["FALLBACK_KW_1".to_string()],
            false,
            &main_texture_layout,
        )
        .expect("ShaderA fallback 1");
    let id_a_2 = shaders
        .variant(
            &device,
            "Test/ShaderA",
            &prog_a,
            &["FALLBACK_KW_2".to_string()],
            false,
            &main_texture_layout,
        )
        .expect("ShaderA fallback 2");
    assert_eq!(id_a_1, id_a_2, "canonical fallback should reuse ShaderA id");
    assert_eq!(
        shaders.ids.len(),
        shaders.programs.len(),
        "ids map must only hold pointers owned by live ProgramGpu entries"
    );

    let id_b = shaders
        .variant(
            &device,
            "Test/ShaderB",
            &prog_b,
            &["FALLBACK_KW_3".to_string()],
            false,
            &main_texture_layout,
        )
        .expect("ShaderB fallback");
    assert_ne!(id_a_1, id_b, "ShaderB must compile its own ProgramGpu");
    assert_eq!(shaders.ids.len(), 2);
    assert_eq!(shaders.programs.len(), 2);
    let _ = std::fs::remove_dir_all(&tmp_dir);
}
