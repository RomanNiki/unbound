use super::tests::uniform;
use super::*;
use unbound_shaders::Uniform;

#[test]
fn affine_inverse_matches_general_inverse_and_edge_cases() {
    let cases: [Mat; 6] = [
        // Identity
        [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ],
        // Non-uniform scale + translation
        [
            2.5, 0.0, 0.0, 0.0, 0.0, -0.5, 0.0, 0.0, 0.0, 0.0, 4.0, 0.0, 12.25, -7.5, 3.125, 1.0,
        ],
        // Rotation + shear + mirrored scale + large translation
        [
            0.8, 0.6, -0.1, 0.0, -0.5, 0.7, 0.4, 0.0, 0.25, -0.35, -1.2, 0.0, 1024.5, -512.25,
            256.75, 1.0,
        ],
        // Singular affine matrix (zero scale axis) -> identity
        [
            1.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 5.0, 6.0, 7.0, 1.0,
        ],
        // Perspective projection (non-affine bottom row) -> general fallback
        [
            1.5, 0.0, 0.0, 0.0, 0.0, 2.0, 0.0, 0.0, 0.0, 0.0, -1.02, -1.0, 0.0, 0.0, -0.2, 0.0,
        ],
        // General non-affine matrix with non-zero m[3]/m[7]/m[11]
        [
            1.2, 0.1, 0.0, 0.05, -0.2, 0.9, 0.3, -0.02, 0.0, -0.1, 1.1, 0.04, 3.0, -2.0, 1.5, 1.3,
        ],
    ];
    for (idx, m) in cases.iter().enumerate() {
        let fast = inverse(m);
        let general = inverse_general(m);
        // The rotation and scale part of an affine matrix's inverse is the general one's,
        // bit for bit (the translation is computed differently).
        for k in [0, 1, 2, 4, 5, 6, 8, 9, 10] {
            assert_eq!(
                fast[k].to_bits(),
                general[k].to_bits(),
                "case {idx} elem {k}"
            );
        }
        for (k, (&a, &b)) in fast.iter().zip(general.iter()).enumerate() {
            let tol = 1e-5 * b.abs().max(1.0);
            assert!(
                (a - b).abs() <= tol,
                "case {idx} elem {k}: fast={a} vs general={b}"
            );
        }
    }
}

#[test]
fn prepadded_material_block_and_single_pass_overrides_match_full_fill() {
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        uniforms: vec![
            uniform("_Color", 0, 4, 1),
            uniform("_Spec", 16, 4, 1),
            uniform("_MainTex_ST", 32, 4, 1),
        ],
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 48,
        uniform_bindings: vec![unbound_shaders::UniformBinding {
            offset: 0,
            size: 48,
        }],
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
    let mat = Material {
        shader: String::new(),
        render_queue: 2000,
        keywords: Vec::new(),
        properties: vec![("_Color".into(), PropertyValue::Vector([0.2, 0.3, 0.4, 1.0]))],
        index: Default::default(),
    };
    let block = material_block(&program, &plan, &layout, &mat, &lab, false);
    assert_eq!(
        block.binding_bytes[0].len(),
        DRAW_SLOT as usize,
        "non-empty static binding bytes are pre-padded to DRAW_SLOT"
    );
    assert!(
        block.binding_bytes[0][48..].iter().all(|&b| b == 0),
        "padding past binding size stays zero"
    );

    let overrides = vec![
        (PropName::from("_Unused"), PropertyValue::Buffer(99)),
        (
            PropName::from("_Color"),
            PropertyValue::Vector([1.0, 0.0, 0.0, 1.0]),
        ),
        (
            PropName::from("_Color"),
            PropertyValue::Vector([0.0, 1.0, 0.0, 1.0]),
        ),
        (
            PropName::from("_Spec"),
            PropertyValue::Vector([9.0, 9.0, 9.0, 9.0]),
        ),
        (
            PropName::from("_MainTex"),
            PropertyValue::Texture {
                handle: 5,
                st: [2.0, 3.0, 0.5, 0.25],
            },
        ),
    ];
    let globals: Vec<(PropName, PropertyValue)> = Vec::new();
    let globals_index = crate::protocol::owned::NameIndex::default();
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let values = DrawValues {
        model: [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ],
        gizmo_draw: false,
        default_rendering_layer: 1,
        color: [1.0; 4],
        sprite_color: [1.0; 4],
        view: [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ],
        proj: [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ],
        gpu_proj: [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ],
        flipped: false,
        reversed_z: false,
        camera_view: [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ],
        camera_proj: [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ],
        camera_clip_planes: None,
        screen: [640.0, 480.0],
        time: 1.0,
        linear: false,
        material: &mat,
        overrides: &overrides,
        hidden: Some(PropName::from("_Spec")),
        lab: &lab,
        globals: &globals,
        globals_index: &globals_index,
        globals_revision: 1,
        textures_generation: 1,
        main_texture_handle: 5,
        texture_size: &size,
        constant_buffer: &cb,
        instance: None,
        instance_empty: false,
        element: None,
    };
    let cam = CachedCamera::compute(1, CameraInput::from_values(&values), &values);
    let mut caches = UniformCaches::default();
    let d = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &values,
        &cam,
        &mut caches,
    );
    let mut full = vec![0u8; 48];
    fill(&program, &plan, &values, &mut full);
    let at = d.offsets[0] as usize;
    assert_eq!(&caches.data[at..at + 48], &full[..]);
    assert!(
        caches.data[at + 48..at + DRAW_SLOT as usize]
            .iter()
            .all(|&b| b == 0)
    );
}

#[test]
fn default_rendering_layer_follows_pipeline_state_and_material_override_wins() {
    let identity = [
        1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let mat = Material {
        shader: String::new(),
        render_queue: 2000,
        keywords: Vec::new(),
        properties: Vec::new(),
        index: Default::default(),
    };
    let lab = ShaderLab::default();
    let globals = Vec::new();
    let globals_index = crate::protocol::owned::NameIndex::default();
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let base = DrawValues {
        model: identity,
        gizmo_draw: false,
        default_rendering_layer: 0,
        color: [1.0; 4],
        sprite_color: [1.0; 4],
        view: identity,
        proj: identity,
        gpu_proj: identity,
        flipped: false,
        reversed_z: false,
        camera_view: identity,
        camera_proj: identity,
        camera_clip_planes: None,
        screen: [64.0, 64.0],
        time: 0.0,
        linear: false,
        material: &mat,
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
    let src = Source::of("unity_RenderingLayer");
    let layer_prop = PropName::from("unity_RenderingLayer");
    let Some(Value::Vector(v0)) = value(layer_prop, PropName::EMPTY, src, &base, &[]) else {
        panic!("expected vector for unity_RenderingLayer");
    };
    assert_eq!(v0[0].to_bits(), 0);

    let srp = DrawValues {
        default_rendering_layer: 1,
        ..base
    };
    let Some(Value::Vector(v1)) = value(layer_prop, PropName::EMPTY, src, &srp, &[]) else {
        panic!("expected vector for unity_RenderingLayer");
    };
    assert_eq!(v1[0].to_bits(), 1);

    let mat_override = Material {
        shader: String::new(),
        render_queue: 2000,
        keywords: Vec::new(),
        properties: vec![(
            "unity_RenderingLayer".into(),
            PropertyValue::Vector([f32::from_bits(7), 0.0, 0.0, 0.0]),
        )],
        index: Default::default(),
    };
    let with_mat = DrawValues {
        material: &mat_override,
        ..base
    };
    let Some(Value::Vector(vm)) = value(layer_prop, PropName::EMPTY, src, &with_mat, &[]) else {
        panic!("expected vector for unity_RenderingLayer");
    };
    assert_eq!(vm[0].to_bits(), 7);
}

#[test]
fn explicit_clip_planes_avoid_float32_projection_cancellation() {
    // Perspective projection for near=0.3, far=1000.0 (m22 = -(f+n)/(f-n), m23 = -2*f*n/(f-n)).
    let near = 0.3f32;
    let far = 1000.0f32;
    let mut proj = [0.0f32; 16];
    proj[0] = 1.0;
    proj[5] = 1.0;
    proj[10] = -(far + near) / (far - near);
    proj[11] = -1.0;
    proj[14] = -2.0 * far * near / (far - near);

    // Matrix recovery suffers float32 cancellation on m22 + 1.0, shifting far away from 1000.0.
    let (_, recovered_far, ortho) = effective_clip_planes(&proj, None);
    assert!(!ortho);
    assert!((recovered_far - far).abs() > 0.05);

    // Explicit clip planes keep exact near/far in both _ProjectionParams and _ZBufferParams,
    // and CachedCamera keys on them so changing clip planes invalidates the cache.
    let identity = [
        1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let mat = Material {
        shader: String::new(),
        render_queue: 2000,
        keywords: Vec::new(),
        properties: Vec::new(),
        index: Default::default(),
    };
    let lab = ShaderLab::default();
    let globals = Vec::new();
    let globals_index = Default::default();
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let v_exact = DrawValues {
        model: identity,
        gizmo_draw: false,
        default_rendering_layer: 0,
        color: [1.0; 4],
        sprite_color: [1.0; 4],
        view: identity,
        proj,
        gpu_proj: proj,
        flipped: false,
        reversed_z: false,
        camera_view: identity,
        camera_proj: proj,
        camera_clip_planes: Some([near, far]),
        screen: [200.0, 150.0],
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
        texture_size: &size,
        constant_buffer: &cb,
        instance: None,
        instance_empty: false,
        element: None,
    };
    let v_fallback = DrawValues {
        camera_clip_planes: None,
        ..v_exact
    };
    assert_ne!(
        CameraInput::from_values(&v_exact),
        CameraInput::from_values(&v_fallback)
    );
    let cached = CachedCamera::compute(1, CameraInput::from_values(&v_exact), &v_exact);
    assert_eq!(cached.projection_params, [1.0, near, far, 1.0 / far]);
    let expected_zx = 1.0 - far / near;
    let expected_zy = far / near;
    assert_eq!(
        cached.zbuffer_params,
        [
            expected_zx,
            expected_zy,
            expected_zx / far,
            expected_zy / far
        ]
    );
    let Some(Value::Vector(uncached_pp)) = value(
        PropName::from("_ProjectionParams"),
        PropName::EMPTY,
        Source::of("_ProjectionParams"),
        &v_exact,
        &[],
    ) else {
        panic!("expected vector");
    };
    assert_eq!(uncached_pp, cached.projection_params);
    let Some(Value::Vector(uncached_zb)) = value(
        PropName::from("_ZBufferParams"),
        PropName::EMPTY,
        Source::of("_ZBufferParams"),
        &v_exact,
        &[],
    ) else {
        panic!("expected vector");
    };
    assert_eq!(uncached_zb, cached.zbuffer_params);
}

#[test]
fn override_dedup_and_instanced_sharing_and_templates_match_fill() {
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
        uniforms: vec![
            uniform("unity_ObjectToWorld", 0, 4, 4),
            uniform("_Cut", 64, 1, 1),
            uniform("unity_MatrixVP", 256, 4, 4),
            uniform("_Glob", 320, 1, 1),
            uniform("_Mat", 512, 1, 1),
        ],
        uniform_size: 528,
        uniform_bindings: vec![binding(0, 80), binding(256, 80), binding(512, 16)],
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
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let layout = ProgramBindings::of(&program, &plan);
    let mut material = Material::default();
    material
        .properties
        .push(("_Mat".into(), PropertyValue::Float(4.0)));
    material
        .properties
        .push(("_Cut".into(), PropertyValue::Float(0.25)));
    let lab = ShaderLab::default();
    let block = material_block(&program, &plan, &layout, &material, &lab, false);
    let globals = vec![(PropName::from("_Glob"), PropertyValue::Float(7.5))];
    let mut globals_index = crate::protocol::owned::NameIndex::default();
    globals_index.refresh(&globals);
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let ident = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let base_values = DrawValues {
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
        screen: [640.0, 480.0],
        time: 1.0,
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
    let cam = CachedCamera::compute(1, CameraInput::from_values(&base_values), &base_values);
    let mut caches = UniformCaches::default();

    // Non-instanced draw and MeshInstance replay draws share non-per-draw binding 1.
    let mut model_b = ident;
    model_b[12] = 5.0;
    let inst0 = DrawValues {
        model: model_b,
        instance: Some(0),
        ..base_values
    };
    let inst1 = DrawValues {
        model: model_b,
        instance: Some(1),
        ..base_values
    };
    let d_base = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &base_values,
        &cam,
        &mut caches,
    );
    let d_i0 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &inst0,
        &cam,
        &mut caches,
    );
    let d_i1 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &inst1,
        &cam,
        &mut caches,
    );
    assert_eq!(
        d_base.offsets[1], d_i0.offsets[1],
        "MeshInstance replay draw must share non-per-draw binding 1"
    );
    assert_eq!(d_base.offsets[1], d_i1.offsets[1]);
    assert_ne!(
        d_base.offsets[0], d_i0.offsets[0],
        "per-draw model binding 0 must stay distinct"
    );

    // Simple override dedup (Fast Path 3): identical `_Glob` overrides share binding 1,
    // while a distinct override value gets its own binding 1 offset.
    let ov_a = vec![(PropName::from("_Glob"), PropertyValue::Float(12.25))];
    let ov_b = vec![(PropName::from("_Glob"), PropertyValue::Float(99.5))];
    let v_ov_a1 = DrawValues {
        overrides: &ov_a,
        ..base_values
    };
    let v_ov_a2 = DrawValues {
        model: model_b,
        overrides: &ov_a,
        ..base_values
    };
    let v_ov_b = DrawValues {
        overrides: &ov_b,
        ..base_values
    };
    let d_a1 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v_ov_a1,
        &cam,
        &mut caches,
    );
    let d_a2 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v_ov_a2,
        &cam,
        &mut caches,
    );
    let d_b = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v_ov_b,
        &cam,
        &mut caches,
    );
    assert_ne!(d_a1.offsets[1], d_base.offsets[1]);
    assert_eq!(
        d_a1.offsets[1], d_a2.offsets[1],
        "identical simple draw overrides on non-per-draw binding must deduplicate"
    );
    assert_ne!(
        d_a1.offsets[1], d_b.offsets[1],
        "distinct draw overrides must not collide"
    );
    assert!(
        caches.binding_templates.len() <= 3,
        "expected bounded pass-wide templates, got {}",
        caches.binding_templates.len()
    );

    // Every draw's packed bindings must match `fill()` bit-for-bit.
    for (label, vals, offs) in [
        ("base", &base_values, d_base),
        ("inst0", &inst0, d_i0),
        ("inst1", &inst1, d_i1),
        ("ov_a1", &v_ov_a1, d_a1),
        ("ov_a2", &v_ov_a2, d_a2),
        ("ov_b", &v_ov_b, d_b),
    ] {
        let mut expected = vec![0u8; program.uniform_size as usize];
        fill(&program, &plan, vals, &mut expected);
        let mut actual = vec![0u8; program.uniform_size as usize];
        for (k, bp) in layout.bindings.iter().enumerate() {
            let src_start = offs.offsets[k] as usize;
            let dst_start = bp.offset as usize;
            let len = bp.size as usize;
            actual[dst_start..dst_start + len]
                .copy_from_slice(&caches.data[src_start..src_start + len]);
        }
        assert_eq!(actual, expected, "bit mismatch for {label}");
    }
}

#[test]
fn huge_draw_batch_grows_uniform_slab_without_overflow_or_corruption() {
    const DRAWS: usize = 12_000;
    let binding = |offset, size| unbound_shaders::UniformBinding { offset, size };
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniforms: vec![
            uniform("unity_ObjectToWorld", 0, 4, 4),
            uniform("_Glob", 256, 1, 1),
        ],
        uniform_size: 272,
        uniform_bindings: vec![binding(0, 64), binding(256, 16)],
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
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let layout = ProgramBindings::of(&program, &plan);
    let material = Material::default();
    let lab = ShaderLab::default();
    let block = material_block(&program, &plan, &layout, &material, &lab, false);
    let globals = vec![(PropName::from("_Glob"), PropertyValue::Float(3.25))];
    let mut globals_index = crate::protocol::owned::NameIndex::default();
    globals_index.refresh(&globals);
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let ident = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let mut values = DrawValues {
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
        time: 0.5,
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
    let cam = CachedCamera::compute(1, CameraInput::from_values(&values), &values);
    let mut caches = UniformCaches::default();
    let mut recorded = Vec::with_capacity(DRAWS);
    for i in 0..DRAWS {
        values.model[12] = i as f32;
        let offs = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &values,
            &cam,
            &mut caches,
        );
        for k in 0..offs.count as usize {
            assert_eq!(offs.offsets[k] as u64 % DRAW_SLOT, 0);
        }
        recorded.push(offs);
    }
    // Shared binding 1 must reuse one slot across all 12,000 draws.
    let shared_b1 = recorded[0].offsets[1];
    for (i, offs) in recorded.iter().enumerate() {
        assert_eq!(offs.offsets[1], shared_b1);
        let tx_off = offs.offsets[0] as usize + 12 * 4;
        let tx = f32::from_le_bytes(caches.data[tx_off..tx_off + 4].try_into().unwrap());
        assert_eq!(tx, i as f32, "corrupted model translation at draw {i}");
    }
}

#[test]
fn templated_binding_array_overrides_match_fill_for_shorter_and_non_array_overrides() {
    let binding = |offset, size| unbound_shaders::UniformBinding { offset, size };
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniforms: vec![
            uniform("unity_ObjectToWorld", 0, 4, 4),
            Uniform {
                count: 3,
                stride: 16,
                ..uniform("_Weights", 64, 4, 1)
            },
        ],
        uniform_size: 112,
        uniform_bindings: vec![binding(0, 112)],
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
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let layout = ProgramBindings::of(&program, &plan);
    let mut material = Material::default();
    material.properties.push((
        "_Weights".into(),
        PropertyValue::Array {
            components: 4,
            data: vec![
                1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0, 9.0, 10.0, 11.0, 12.0,
            ]
            .into(),
        },
    ));
    let lab = ShaderLab::default();
    let block = material_block(&program, &plan, &layout, &material, &lab, false);
    let globals = vec![(
        PropName::from("_Weights"),
        PropertyValue::Array {
            components: 4,
            data: vec![20.0, 21.0, 22.0, 23.0, 24.0, 25.0, 26.0, 27.0].into(),
        },
    )];
    let mut globals_index = crate::protocol::owned::NameIndex::default();
    globals_index.refresh(&globals);
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let ident = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let base_values = DrawValues {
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
        screen: [640.0, 480.0],
        time: 1.0,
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
    let cam = CachedCamera::compute(1, CameraInput::from_values(&base_values), &base_values);
    let mut caches = UniformCaches::default();

    // Warm binding template with the full 3-element material array.
    let d_base = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &base_values,
        &cam,
        &mut caches,
    );
    // Shorter array override: elements 1..3 must be zero, not stale template bytes.
    let short_ov = vec![(
        PropName::from("_Weights"),
        PropertyValue::Array {
            components: 4,
            data: vec![99.0, 98.0, 97.0, 96.0].into(),
        },
    )];
    let v_short = DrawValues {
        overrides: &short_ov,
        ..base_values
    };
    let d_short = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v_short,
        &cam,
        &mut caches,
    );
    // Non-Array override (Float): must fall back to globals (2 elements + 0 tail), not
    // retain the 3-element material array baked into the template.
    let scalar_ov = vec![(PropName::from("_Weights"), PropertyValue::Float(42.0))];
    let v_scalar = DrawValues {
        overrides: &scalar_ov,
        ..base_values
    };
    let d_scalar = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v_scalar,
        &cam,
        &mut caches,
    );

    for (label, vals, offs) in [
        ("base", &base_values, d_base),
        ("shorter_array_override", &v_short, d_short),
        ("non_array_override", &v_scalar, d_scalar),
    ] {
        let mut expected = vec![0u8; program.uniform_size as usize];
        fill(&program, &plan, vals, &mut expected);
        let start = offs.offsets[0] as usize;
        let actual = &caches.data[start..start + program.uniform_size as usize];
        assert_eq!(actual, expected.as_slice(), "mismatch for {label}");
    }
}

pub(super) const BOUND: [u8; 16] = {
    let (a, b) = (7.0f32.to_le_bytes(), 8.0f32.to_le_bytes());
    [
        a[0], a[1], a[2], a[3], 0, 0, 0, 0, 0, 0, 0, 0, b[0], b[1], b[2], b[3],
    ]
};

#[test]
fn write_array_at_bulk_matches_scalar_oracle_across_shapes() {
    fn oracle(u: &Uniform, offset: usize, components: u32, data: &[f32], out: &mut [u8]) {
        let mut put = |at: usize, x: f32| {
            if at + 4 > out.len() {
                return;
            }
            let bytes = match u.scalar {
                Scalar::Float => x.to_le_bytes(),
                Scalar::Int => (x as i32).to_le_bytes(),
                Scalar::Uint => (x as u32).to_le_bytes(),
            };
            out[at..at + 4].copy_from_slice(&bytes);
        };
        if components == 0 {
            for (i, x) in data.iter().enumerate() {
                put(offset + i * 4, *x);
            }
            return;
        }
        let n = components as usize;
        let (rows, columns) = (u.rows.max(1) as usize, u.columns.max(1) as usize);
        let count = (u.count as usize).min(data.len() / n);
        for i in 0..count {
            let element = &data[i * n..(i + 1) * n];
            let base = offset + i * u.stride as usize;
            for c in 0..columns {
                for r in 0..rows {
                    if let Some(x) = element.get(c * 4 + r) {
                        put(base + c * 16 + r * 4, *x);
                    }
                }
            }
        }
    }

    let data: Vec<f32> = (0..128).map(|i| i as f32 * 1.25 - 10.5).collect();
    let cases: &[(u32, u32, u32, u32, u32, Scalar, usize, usize)] = &[
        // (components, rows, cols, count, stride, scalar, offset, out_len)
        (0, 1, 1, 16, 4, Scalar::Float, 8, 96),
        (0, 1, 1, 16, 4, Scalar::Float, 8, 22),
        (4, 4, 1, 6, 16, Scalar::Float, 16, 128),
        (4, 4, 1, 6, 16, Scalar::Float, 16, 52),
        (16, 4, 4, 4, 64, Scalar::Float, 0, 256),
        (16, 4, 4, 4, 64, Scalar::Float, 0, 108),
        (1, 1, 1, 8, 4, Scalar::Float, 4, 64),
        (4, 3, 1, 5, 16, Scalar::Float, 0, 96),
        (16, 3, 4, 3, 64, Scalar::Float, 0, 180),
        (4, 4, 1, 4, 32, Scalar::Float, 0, 128),
        (4, 4, 1, 4, 16, Scalar::Int, 0, 64),
        (4, 4, 1, 4, 16, Scalar::Uint, 0, 64),
    ];
    for &(components, rows, columns, count, stride, scalar, offset, out_len) in cases {
        let u = Uniform {
            name: "_Arr".into(),
            offset: offset as u32,
            rows,
            columns,
            count,
            stride,
            scalar,
            unread: false,
        };
        let mut got = vec![0xAAu8; out_len];
        let mut expected = vec![0xAAu8; out_len];
        write_array_at(&u, offset, components, &data, got.as_mut_slice());
        oracle(&u, offset, components, &data, expected.as_mut_slice());
        assert_eq!(
            got, expected,
            "write_array_at mismatch for comp={components} {rows}x{columns} count={count} stride={stride} {scalar:?} off={offset} len={out_len}"
        );
    }
}

#[test]
fn override_bits_prefilter_matches_fill_including_shadowing_buffer() {
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 64,
        uniform_bindings: vec![unbound_shaders::UniformBinding {
            offset: 0,
            size: 64,
        }],
        uniforms: vec![uniform("_Gain", 0, 1, 1), uniform("_MainTex_ST", 16, 4, 1)],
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
    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let layout = ProgramBindings::of(&program, &plan);
    for &prop in layout.override_targets.keys() {
        let bidx = (prop.id() as usize) & 511;
        assert_ne!(
            (layout.override_bits[bidx >> 6] >> (bidx & 63)) & 1,
            0,
            "override_bits missing bit for {}",
            prop.as_str()
        );
    }
    let mut material = Material::default();
    material
        .properties
        .push(("_Gain".into(), PropertyValue::Float(9.0)));
    material.properties.push((
        "_MainTex".into(),
        PropertyValue::Texture {
            handle: 5,
            st: [4.0, 5.0, 0.5, 0.5],
        },
    ));
    let lab = ShaderLab::default();
    let block = material_block(&program, &plan, &layout, &material, &lab, false);
    let globals = vec![(PropName::from("_Gain"), PropertyValue::Float(2.0))];
    let mut globals_index = crate::protocol::owned::NameIndex::default();
    globals_index.refresh(&globals);
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let ident = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    // Case 1: unrelated buffer + matching scalar and texture overrides.
    let overrides_normal = vec![
        (PropName::from("_UnusedBuffer"), PropertyValue::Buffer(77)),
        (PropName::from("_UnusedScalar"), PropertyValue::Float(99.0)),
        (PropName::from("_Gain"), PropertyValue::Float(3.5)),
        (
            PropName::from("_MainTex"),
            PropertyValue::Texture {
                handle: 1,
                st: [2.0, 3.0, 0.25, 0.75],
            },
        ),
    ];
    // Case 2: buffer overrides shadowing declared uniform `_Gain` and texture base `_MainTex`
    // must match `fill()` semantics (shadowing material values instead of preserving them).
    let overrides_shadow = vec![
        (PropName::from("_Gain"), PropertyValue::Buffer(88)),
        (PropName::from("_MainTex"), PropertyValue::Buffer(89)),
    ];
    let mut caches = UniformCaches::default();
    for (label, overrides) in [
        ("unrelated_buffer", overrides_normal.as_slice()),
        ("shadowing_buffer", overrides_shadow.as_slice()),
    ] {
        let values = DrawValues {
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
            screen: [640.0, 480.0],
            time: 1.0,
            linear: false,
            material: &material,
            overrides,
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
        let cam = CachedCamera::compute(1, CameraInput::from_values(&values), &values);
        let offs = push_program_uniforms(
            0,
            &program,
            &plan,
            &layout,
            Some(&block),
            &values,
            &cam,
            &mut caches,
        );
        let mut expected = vec![0u8; 64];
        fill(&program, &plan, &values, &mut expected);
        let start = offs.offsets[0] as usize;
        assert_eq!(
            &caches.data[start..start + 64],
            expected.as_slice(),
            "mismatch for {label}"
        );
    }
}

#[test]
fn camera_revision_cache_reuses_and_invalidates() {
    let material = Material::default();
    let lab = ShaderLab::default();
    let globals = Vec::new();
    let globals_index = crate::protocol::owned::NameIndex::default();
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let ident = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let mut values = DrawValues {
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
        screen: [800.0, 600.0],
        time: 2.0,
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
    let mut cache = None;
    let mut next_id = 1u64;
    let id1 = update_camera_cache(&mut cache, &mut next_id, &values, 10).id;
    assert_eq!(
        update_camera_cache(&mut cache, &mut next_id, &values, 10).id,
        id1
    );
    values.screen = [1280.0, 720.0];
    let cam2 = update_camera_cache(&mut cache, &mut next_id, &values, 11);
    assert_ne!(cam2.id, id1);
    assert_eq!(cam2.screen_params[0], 1280.0);
    assert_eq!(cam2.screen_params[1], 720.0);
}

#[test]
fn gpu_instancing_layout_writes_matrices_lightmaps_terrain_and_custom_props() {
    use crate::commands::{
        ArenaRange, INSTANCED_BATCH_HAS_LIGHTMAP_ST, INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA,
        InstancedBatch,
    };
    use unbound_shaders::{BlockRange, Compiled, Scalar, Uniform, UniformBinding};

    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 720,
        uniform_bindings: vec![UniformBinding {
            offset: 0,
            size: 720,
        }],
        uniforms: vec![
            Uniform {
                name: "unity_BaseInstanceID".into(),
                offset: 0,
                scalar: Scalar::Int,
                rows: 1,
                columns: 1,
                count: 1,
                stride: 0,
                unread: false,
            },
            Uniform {
                name: "unity_InstanceCount".into(),
                offset: 4,
                scalar: Scalar::Int,
                rows: 1,
                columns: 1,
                count: 1,
                stride: 0,
                unread: false,
            },
            Uniform {
                name: "unity_ObjectToWorldArray".into(),
                offset: 16,
                scalar: Scalar::Float,
                rows: 4,
                columns: 4,
                count: 4,
                stride: 128,
                unread: false,
            },
            Uniform {
                name: "unity_WorldToObjectArray".into(),
                offset: 80,
                scalar: Scalar::Float,
                rows: 4,
                columns: 4,
                count: 4,
                stride: 128,
                unread: false,
            },
            Uniform {
                name: "unity_LightmapSTArray".into(),
                offset: 528,
                scalar: Scalar::Float,
                rows: 4,
                columns: 1,
                count: 4,
                stride: 16,
                unread: false,
            },
            Uniform {
                name: "_TerrainPatchInstanceData".into(),
                offset: 592,
                scalar: Scalar::Float,
                rows: 4,
                columns: 1,
                count: 4,
                stride: 16,
                unread: false,
            },
            Uniform {
                name: "_TintColor".into(),
                offset: 656,
                scalar: Scalar::Float,
                rows: 4,
                columns: 1,
                count: 4,
                stride: 16,
                unread: false,
            },
        ],
        textures: Vec::new(),
        texture_dims: Vec::new(),
        main_texture: false,
        keywords: vec!["INSTANCING_ON".into()],
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        blocks: vec![
            BlockRange {
                name: "UnityDrawCallInfo".into(),
                offset: 0,
                size: 16,
            },
            BlockRange {
                name: "UnityInstancing_PerDraw0".into(),
                offset: 16,
                size: 512,
            },
            BlockRange {
                name: "UnityInstancing_PerDraw2".into(),
                offset: 528,
                size: 64,
            },
            BlockRange {
                name: "UnityInstancing_Terrain".into(),
                offset: 592,
                size: 64,
            },
            BlockRange {
                name: "UnityInstancing_Props".into(),
                offset: 656,
                size: 64,
            },
        ],
        extra_vertex_inputs: false,
        vertex_inputs: false,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };

    let layout = GpuInstancingLayout::of(&program);
    assert!(layout.supported_for(0, 4));
    assert!(!layout.supported_for(0, 5));
    assert!(!layout.supported_for(0, 0));
    assert!(layout.supported_for(INSTANCED_BATCH_HAS_LIGHTMAP_ST, 4));
    assert!(layout.supported_for(INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA, 4));

    // Dimension mismatch on a builtin instancing array must reject hardware batching.
    let mut bad_dim_program = program.clone();
    bad_dim_program.uniforms[4].rows = 1;
    assert!(!GpuInstancingLayout::of(&bad_dim_program).supported_for(0, 2));

    // 0x0 unsupported field sentinel from fit.rs must reject hardware batching.
    let mut unsupported_sentinel = program.clone();
    unsupported_sentinel.uniforms.push(Uniform {
        name: "_NestedStructProp".into(),
        offset: 672,
        scalar: Scalar::Float,
        rows: 0,
        columns: 0,
        count: 4,
        stride: 16,
        unread: false,
    });
    assert!(!GpuInstancingLayout::of(&unsupported_sentinel).supported_for(0, 2));

    let plan: Vec<Source> = program
        .uniforms
        .iter()
        .map(|u| Source::of(&u.name))
        .collect();
    let bindings = ProgramBindings::of(&program, &plan);
    let mut material = Material::default();
    material.properties.push((
        "_TintColor".into(),
        PropertyValue::Vector([0.25, 0.5, 0.75, 1.0]),
    ));
    let lab = ShaderLab::default();
    let globals = Vec::new();
    let globals_index = crate::protocol::owned::NameIndex::default();
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let ident = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let values = DrawValues {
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
        screen: [640.0, 480.0],
        time: 0.0,
        linear: true,
        material: &material,
        overrides: &[],
        hidden: None,
        lab: &lab,
        globals: &globals,
        globals_index: &globals_index,
        globals_revision: 0,
        textures_generation: 0,
        main_texture_handle: 0,
        texture_size: &size,
        constant_buffer: &cb,
        instance: None,
        instance_empty: false,
        element: None,
    };

    let m0 = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 3.0, -4.0, 5.0, 1.0,
    ];
    let m1 = [
        2.0f32, 0.0, 0.0, 0.0, 0.0, 2.0, 0.0, 0.0, 0.0, 0.0, 2.0, 0.0, 10.0, 0.0, 0.0, 1.0,
    ];
    let mut floats = Vec::new();
    floats.extend_from_slice(&m0);
    floats.extend_from_slice(&m1);
    floats.extend_from_slice(&[0.5, 0.5, 0.0, 0.0, 0.25, 0.25, 0.5, 0.5]); // lightmap ST
    floats.extend_from_slice(&[16.0, 32.0, 1.0, 0.0, 48.0, 64.0, 2.0, 0.0]); // terrain patch
    let batch = InstancedBatch {
        count: 2,
        flags: INSTANCED_BATCH_HAS_LIGHTMAP_ST | INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA,
        floats: ArenaRange::EMPTY,
    };
    let mut buf = vec![0u8; 720];
    write_instanced_batch_to(
        &program,
        &plan,
        &bindings,
        &layout,
        &batch,
        &floats,
        &values,
        &mut buf[..],
        |off| Some(off as usize),
    );

    let read_i32 = |off: usize| i32::from_le_bytes(buf[off..off + 4].try_into().unwrap());
    let read_f32 = |off: usize| f32::from_le_bytes(buf[off..off + 4].try_into().unwrap());
    assert_eq!(read_i32(0), 0); // unity_BaseInstanceID
    assert_eq!(read_i32(4), 2); // unity_InstanceCount
    // Instance 0 translation & inverse translation
    assert!((read_f32(16 + 12 * 4) - 3.0).abs() < 1e-5);
    assert!((read_f32(80 + 12 * 4) - (-3.0)).abs() < 1e-5);
    // Instance 1 scale=2 & inverse scale=0.5, inverse tx = -5.0
    assert!((read_f32(16 + 128) - 2.0).abs() < 1e-5);
    assert!((read_f32(80 + 128) - 0.5).abs() < 1e-5);
    assert!((read_f32(80 + 128 + 12 * 4) - (-5.0)).abs() < 1e-5);
    // Lightmap ST per instance
    assert!((read_f32(528) - 0.5).abs() < 1e-5);
    assert!((read_f32(528 + 16 + 8) - 0.5).abs() < 1e-5);
    // Terrain patch data per instance
    assert!((read_f32(592) - 16.0).abs() < 1e-5);
    assert!((read_f32(592 + 16 + 8) - 2.0).abs() < 1e-5);
    // Custom instanced prop replicated to both instances
    assert!((read_f32(656 + 4) - 0.5).abs() < 1e-5);
    assert!((read_f32(656 + 16 + 8) - 0.75).abs() < 1e-5);
}

#[test]
fn shared_identity_bindings_deduplicates_identity_and_separates_controls() {
    use unbound_shaders::{Compiled, Scalar, Uniform};
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 128,
        uniform_bindings: vec![unbound_shaders::UniformBinding {
            offset: 0,
            size: 128,
        }],
        uniforms: vec![
            Uniform {
                name: "unity_ObjectToWorld".into(),
                offset: 0,
                scalar: Scalar::Float,
                rows: 4,
                columns: 4,
                count: 1,
                stride: 0,
                unread: false,
            },
            Uniform {
                name: "unity_MatrixVP".into(),
                offset: 64,
                scalar: Scalar::Float,
                rows: 4,
                columns: 4,
                count: 1,
                stride: 0,
                unread: false,
            },
        ],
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
    let material = Material::default();
    let lab = ShaderLab::default();
    let block = material_block(&program, &plan, &layout, &material, &lab, true);
    let globals = Vec::new();
    let globals_index = crate::protocol::owned::NameIndex::default();
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let ident = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let mut translated = ident;
    translated[12] = 7.0;

    let make_values = |model: [f32; 16], view: [f32; 16], color: [f32; 4]| DrawValues {
        gizmo_draw: false,
        default_rendering_layer: 1,
        color,
        sprite_color: color,
        model,
        view,
        proj: ident,
        gpu_proj: ident,
        flipped: false,
        reversed_z: true,
        camera_view: view,
        camera_proj: ident,
        camera_clip_planes: None,
        screen: [640.0, 480.0],
        time: 0.0,
        linear: true,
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

    let mut caches = UniformCaches::default();
    let v1 = make_values(ident, ident, [1.0; 4]);
    let cam1 = CachedCamera::compute(1, CameraInput::from_values(&v1), &v1);
    let o1 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v1,
        &cam1,
        &mut caches,
    );
    let bytes_after_first = caches.data.len();

    // Second identical identity-model draw must reuse the exact same dynamic offset without growing data.
    let o2 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v1,
        &cam1,
        &mut caches,
    );
    assert_eq!(o1.offsets[0], o2.offsets[0]);
    assert_eq!(caches.data.len(), bytes_after_first);

    // Control 1: non-identity model must allocate a fresh slot with the translated matrix.
    let v_moved = make_values(translated, ident, [1.0; 4]);
    let o_moved = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v_moved,
        &cam1,
        &mut caches,
    );
    assert_ne!(o_moved.offsets[0], o1.offsets[0]);
    let start = o_moved.offsets[0] as usize;
    let tx = f32::from_le_bytes(
        caches.data[start + 12 * 4..start + 13 * 4]
            .try_into()
            .unwrap(),
    );
    assert!((tx - 7.0).abs() < 1e-5);

    // Control 2: different camera_id (e.g. next shadow slice) must allocate a fresh slot even for identity model.
    let v_cam2 = make_values(ident, translated, [1.0; 4]);
    let cam2 = CachedCamera::compute(2, CameraInput::from_values(&v_cam2), &v_cam2);
    let o_cam2 = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v_cam2,
        &cam2,
        &mut caches,
    );
    assert_ne!(o_cam2.offsets[0], o1.offsets[0]);
    let mvp_start = o_cam2.offsets[0] as usize + 64;
    let mvp_tx = f32::from_le_bytes(
        caches.data[mvp_start + 12 * 4..mvp_start + 13 * 4]
            .try_into()
            .unwrap(),
    );
    assert!((mvp_tx - 7.0).abs() < 1e-5);

    // Control 3: non-white color must not alias the cached white identity slot.
    let v_tinted = make_values(ident, ident, [0.5, 0.5, 0.5, 1.0]);
    let o_tinted = push_program_uniforms(
        0,
        &program,
        &plan,
        &layout,
        Some(&block),
        &v_tinted,
        &cam1,
        &mut caches,
    );
    assert_ne!(o_tinted.offsets[0], o1.offsets[0]);

    // Control 4: allow_identity_cache=false (used by GPU-instanced draws that mutate
    // uniform slots in place after push) must allocate distinct slots even for identical inputs.
    let empty_dots = crate::dots::DotsLayout::default();
    let (o_no_id_1, _) = push_program_uniforms_with_hints(
        0,
        &program,
        &plan,
        &layout,
        &empty_dots,
        Some(&block),
        &v1,
        &cam1,
        true,
        false,
        None,
        None,
        &mut caches,
    );
    let (o_no_id_2, _) = push_program_uniforms_with_hints(
        0,
        &program,
        &plan,
        &layout,
        &empty_dots,
        Some(&block),
        &v1,
        &cam1,
        true,
        false,
        None,
        None,
        &mut caches,
    );
    assert_ne!(o_no_id_1.offsets[0], o1.offsets[0]);
    assert_ne!(o_no_id_2.offsets[0], o_no_id_1.offsets[0]);
}

#[test]
fn mixed_dots_metadata_identity_binding_dedups_and_isolates_props_ranges() {
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        uniforms: vec![
            Uniform {
                name: "unity_ObjectToWorld".into(),
                offset: 0,
                scalar: Scalar::Float,
                rows: 4,
                columns: 4,
                count: 1,
                stride: 0,
                unread: false,
            },
            Uniform {
                name: "unity_DOTSInstancingF16_Metadata_BaseColor".into(),
                offset: 64,
                scalar: Scalar::Uint,
                rows: 1,
                columns: 1,
                count: 1,
                stride: 0,
                unread: false,
            },
            Uniform {
                name: "unity_DOTSVisibleInstances".into(),
                offset: 256,
                scalar: Scalar::Uint,
                rows: 4,
                columns: 1,
                count: 1024,
                stride: 16,
                unread: false,
            },
        ],
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 256 + 16384,
        uniform_bindings: vec![
            unbound_shaders::UniformBinding {
                offset: 0,
                size: 128,
            },
            unbound_shaders::UniformBinding {
                offset: 256,
                size: 16384,
            },
        ],
        textures: Vec::new(),
        texture_dims: Vec::new(),
        main_texture: false,
        keywords: vec!["DOTS_INSTANCING_ON".into()],
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        blocks: vec![
            unbound_shaders::BlockRange {
                name: "UnityPerDraw".into(),
                offset: 0,
                size: 64,
            },
            unbound_shaders::BlockRange {
                name: "UnityDOTSInstancing_Test".into(),
                offset: 64,
                size: 64,
            },
            unbound_shaders::BlockRange {
                name: "UnityInstancingDOTS_InstanceVisibility".into(),
                offset: 256,
                size: 16384,
            },
        ],
        vertex_inputs: true,
        extra_vertex_inputs: false,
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
    let dots = crate::dots::DotsLayout::of(&program);
    assert!(layout.bindings[0].has_dots_metadata);
    assert!(!layout.bindings[0].has_per_draw_dots);
    assert!(layout.bindings[1].is_standalone_dots_visibility);
    assert!(layout.all_dots_metadata_cacheable);

    let material = Material::default();
    let lab = ShaderLab::default();
    let block = material_block(&program, &plan, &layout, &material, &lab, true);
    let globals = Vec::new();
    let globals_index = crate::protocol::owned::NameIndex::default();
    let tex_size = |_: PropName| None;
    let cb = |_: PropName| None;
    let ident = [
        1.0f32, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let meta_key = PropName::intern("<DOTS>_BaseColor");
    let ov_a = vec![(meta_key, PropertyValue::Int(0x1234_5678))];
    let ov_b = vec![(meta_key, PropertyValue::Int(0x00AB_CDEF))];
    let mut caches = UniformCaches::default();
    let v_a = DrawValues {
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
        material: &material,
        overrides: &ov_a,
        hidden: None,
        lab: &lab,
        globals: &globals,
        globals_index: &globals_index,
        globals_revision: 1,
        textures_generation: 1,
        main_texture_handle: 0,
        texture_size: &tex_size,
        constant_buffer: &cb,
        instance: None,
        instance_empty: false,
        element: None,
    };
    let cam = CachedCamera::compute(1, CameraInput::from_values(&v_a), &v_a);
    let hint_a = Some(DotsPushHint {
        vis_elements: 4,
        props_range: Some((10, 1)),
    });
    let (o1, pre1) = push_program_uniforms_with_hints(
        0,
        &program,
        &plan,
        &layout,
        &dots,
        Some(&block),
        &v_a,
        &cam,
        false,
        true,
        hint_a,
        None,
        &mut caches,
    );
    let (o2, pre2) = push_program_uniforms_with_hints(
        0,
        &program,
        &plan,
        &layout,
        &dots,
        Some(&block),
        &v_a,
        &cam,
        false,
        true,
        hint_a,
        None,
        &mut caches,
    );
    assert!(pre1 && pre2);
    // Mixed UnityPerDraw + DOTS metadata binding deduplicates; visibility binding stays per-draw and compact.
    assert_eq!(o1.offsets[0], o2.offsets[0]);
    assert_ne!(o1.offsets[1], o2.offsets[1]);
    assert!(caches.max_tail_pad >= 16384 - 256);
    let m1 = u32::from_le_bytes(
        caches.data[o1.offsets[0] as usize + 64..o1.offsets[0] as usize + 68]
            .try_into()
            .unwrap(),
    );
    assert_eq!(m1, 0x1234_5678);

    // Control: distinct props_range allocates a distinct binding with its own metadata value.
    let v_b = DrawValues {
        overrides: &ov_b,
        ..v_a
    };
    let hint_b = Some(DotsPushHint {
        vis_elements: 4,
        props_range: Some((20, 1)),
    });
    let (o3, pre3) = push_program_uniforms_with_hints(
        0,
        &program,
        &plan,
        &layout,
        &dots,
        Some(&block),
        &v_b,
        &cam,
        false,
        true,
        hint_b,
        None,
        &mut caches,
    );
    assert!(pre3);
    assert_ne!(o3.offsets[0], o1.offsets[0]);
    let m3 = u32::from_le_bytes(
        caches.data[o3.offsets[0] as usize + 64..o3.offsets[0] as usize + 68]
            .try_into()
            .unwrap(),
    );
    assert_eq!(m3, 0x00AB_CDEF);
}

#[test]
fn gpu_instancing_layout_rejects_scalar_previous_matrix_and_accepts_instanced_array() {
    let inst_block = unbound_shaders::BlockRange {
        name: "UnityInstancing_PerDraw0".into(),
        offset: 0,
        size: 4096,
    };
    let o2w = Uniform {
        name: "unity_ObjectToWorldArray".into(),
        offset: 0,
        scalar: Scalar::Float,
        rows: 4,
        columns: 4,
        count: 2,
        stride: 64,
        unread: false,
    };
    let prev_array = Uniform {
        name: "unity_PrevObjectToWorldArray".into(),
        offset: 128,
        scalar: Scalar::Float,
        rows: 4,
        columns: 4,
        count: 2,
        stride: 64,
        unread: false,
    };
    let prev_scalar = Uniform {
        name: "unity_MatrixPreviousM".into(),
        offset: 4096,
        scalar: Scalar::Float,
        rows: 4,
        columns: 4,
        count: 1,
        stride: 0,
        unread: false,
    };
    let make = |uniforms: Vec<Uniform>| Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        uniforms,
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 4224,
        uniform_bindings: Vec::new(),
        textures: Vec::new(),
        texture_dims: Vec::new(),
        main_texture: false,
        keywords: vec!["INSTANCING_ON".into()],
        texture_slots: Vec::new(),
        texture_aliases: Vec::new(),
        buffers: Vec::new(),
        storage_textures: Vec::new(),
        blocks: vec![inst_block.clone()],
        vertex_inputs: true,
        extra_vertex_inputs: false,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth: None,
    };

    let instanced = GpuInstancingLayout::of(&make(vec![o2w.clone(), prev_array]));
    assert!(instanced.supported_for(0, 2));
    assert!(!instanced.supported_for(0, 3));

    let scalar_prev = GpuInstancingLayout::of(&make(vec![o2w, prev_scalar]));
    assert!(!scalar_prev.supported_for(0, 2));
}

#[test]
fn props_range_deduplicates_non_dots_shared_override_binding() {
    let program = Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: String::new(),
        fragment_entry: String::new(),
        uniforms: vec![Uniform {
            name: "_ST_WindVector".into(),
            offset: 0,
            scalar: Scalar::Float,
            rows: 4,
            columns: 1,
            count: 1,
            stride: 0,
            unread: false,
        }],
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size: 16,
        uniform_bindings: vec![unbound_shaders::UniformBinding {
            offset: 0,
            size: 16,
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
        vertex_inputs: true,
        extra_vertex_inputs: false,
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
    let dots = crate::dots::DotsLayout::of(&program);
    let layout = ProgramBindings::of(&program, &plan);
    let mat = Material::default();
    let lab = ShaderLab::default();
    let globals: Vec<(PropName, PropertyValue)> = Vec::new();
    let globals_index = crate::protocol::owned::NameIndex::default();
    let size = |_: PropName| None;
    let cb = |_: PropName| None;
    let block = material_block(&program, &plan, &layout, &mat, &lab, false);
    let mut caches = UniformCaches::default();
    let wind_prop = PropName::intern("_ST_WindVector");
    let ov_a = [(wind_prop, PropertyValue::Vector([1.0, 2.0, 3.0, 4.0]))];
    let ov_b = [(wind_prop, PropertyValue::Vector([5.0, 6.0, 7.0, 8.0]))];
    let ident = [
        1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    let v_a = DrawValues {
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
        time: 0.0,
        linear: false,
        material: &mat,
        overrides: &ov_a,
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
    let cam = CachedCamera::compute(1, CameraInput::from_values(&v_a), &v_a);
    let (o1, _) = push_program_uniforms_with_hints(
        0,
        &program,
        &plan,
        &layout,
        &dots,
        Some(&block),
        &v_a,
        &cam,
        false,
        true,
        None,
        Some((100, 1)),
        &mut caches,
    );
    let len_after_first = caches.data.len();
    let (o2, _) = push_program_uniforms_with_hints(
        0,
        &program,
        &plan,
        &layout,
        &dots,
        Some(&block),
        &v_a,
        &cam,
        false,
        true,
        None,
        Some((100, 1)),
        &mut caches,
    );
    assert_eq!(o1.offsets[0], o2.offsets[0]);
    assert_eq!(
        caches.data.len(),
        len_after_first,
        "shared props_range must hit MRU override cache without allocating"
    );
    let f0 = f32::from_le_bytes(
        caches.data[o1.offsets[0] as usize..o1.offsets[0] as usize + 4]
            .try_into()
            .unwrap(),
    );
    assert_eq!(f0, 1.0);

    // Control 1: distinct props_range allocates a fresh slot with new override values.
    let v_b = DrawValues {
        overrides: &ov_b,
        ..v_a
    };
    let (o3, _) = push_program_uniforms_with_hints(
        0,
        &program,
        &plan,
        &layout,
        &dots,
        Some(&block),
        &v_b,
        &cam,
        false,
        true,
        None,
        Some((200, 1)),
        &mut caches,
    );
    assert_ne!(o3.offsets[0], o1.offsets[0]);
    let f3 = f32::from_le_bytes(
        caches.data[o3.offsets[0] as usize..o3.offsets[0] as usize + 4]
            .try_into()
            .unwrap(),
    );
    assert_eq!(f3, 5.0);

    // Control 2: hiding the overridden property bypasses the MRU props_range cache.
    let v_hidden = DrawValues {
        hidden: Some(wind_prop),
        ..v_b
    };
    let (o4, _) = push_program_uniforms_with_hints(
        0,
        &program,
        &plan,
        &layout,
        &dots,
        Some(&block),
        &v_hidden,
        &cam,
        false,
        true,
        None,
        Some((200, 1)),
        &mut caches,
    );
    assert_ne!(o4.offsets[0], o3.offsets[0]);
    let f4 = f32::from_le_bytes(
        caches.data[o4.offsets[0] as usize..o4.offsets[0] as usize + 4]
            .try_into()
            .unwrap(),
    );
    assert_eq!(f4, 0.0);

    // Control 3: a coalesced second CommandBatch reusing the same `(100, 1)` props_range with
    // different override values must not alias after `clear_batch_props_caches`.
    let ov_c = [(wind_prop, PropertyValue::Vector([9.0, 10.0, 11.0, 12.0]))];
    let v_c = DrawValues {
        overrides: &ov_c,
        ..v_a
    };
    caches.clear_batch_props_caches();
    let (o5, _) = push_program_uniforms_with_hints(
        0,
        &program,
        &plan,
        &layout,
        &dots,
        Some(&block),
        &v_c,
        &cam,
        false,
        true,
        None,
        Some((100, 1)),
        &mut caches,
    );
    assert_ne!(o5.offsets[0], o1.offsets[0]);
    let f5 = f32::from_le_bytes(
        caches.data[o5.offsets[0] as usize..o5.offsets[0] as usize + 4]
            .try_into()
            .unwrap(),
    );
    assert_eq!(f5, 9.0);
}
