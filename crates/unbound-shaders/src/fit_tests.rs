use super::*;

/// A uniform block whose second member lies 44 bytes after the first ends: the padding needs a
/// `vec4` array type the module does not have yet, which naga appends after the block's
/// struct; the types must be put back in dependency order before the module validates.
#[test]
fn padding_with_new_types_keeps_the_types_in_dependency_order() {
    let mut module = naga::front::wgsl::parse_str(
        "struct U { a: f32, b: vec4<f32> }
         @group(0) @binding(0) var<uniform> u: U;
         @fragment fn main() -> @location(0) vec4<f32> { return u.b * u.a; }",
    )
    .unwrap();
    let (block, members, _) = module
        .types
        .iter()
        .find_map(|(h, t)| match &t.inner {
            TypeInner::Struct { members, span } => Some((h, members.clone(), *span)),
            _ => None,
        })
        .unwrap();
    let mut members = members;
    members[1].offset = 48;
    module.types.replace(
        block,
        Type {
            name: Some("U".into()),
            inner: TypeInner::Struct { members, span: 64 },
        },
    );
    pad_member_gaps(&mut module).unwrap();
    let padded = module.types.iter().find_map(|(h, t)| match t.inner {
        TypeInner::Array { .. } => Some(h),
        _ => None,
    });
    assert!(
        padded.unwrap().index() > block.index(),
        "the padding type comes after the block"
    );
    assert!(to_wgsl(&module).is_err());
    order_types(&mut module);
    let wgsl = to_wgsl(&module).unwrap();
    assert!(wgsl.contains("array<vec4<f32>, 2>"), "{wgsl}");
    // A module already in order is left as it is.
    let before = format!("{:?}", module.types);
    order_types(&mut module);
    assert_eq!(before, format!("{:?}", module.types));
}

fn fragment_spirv(source: &str) -> Vec<u32> {
    let compiler = shaderc::Compiler::new().unwrap();
    let mut o = shaderc::CompileOptions::new().unwrap();
    o.set_source_language(shaderc::SourceLanguage::HLSL);
    compiler
        .compile_into_spirv(source, shaderc::ShaderKind::Fragment, "t", "frag", Some(&o))
        .unwrap()
        .as_binary()
        .to_vec()
}

#[test]
fn integer_coordinate_vectors_are_declared_once_for_arrayed_images_only() {
    let count = |words: &[u32], size: u32| {
        let mut n = 0;
        let mut at = 5;
        while at < words.len() {
            let len = (words[at] >> 16) as usize;
            if words[at] & 0xffff == 23 && words[at + 3] == size {
                n += 1;
            }
            at += len;
        }
        n
    };
    // The layer of a 2D array from scalars only, by a signed and an unsigned coordinate.
    let arrays = fragment_spirv(
        "Texture2DArray<int4> A; int L; uint U;\n\
         float4 frag() : SV_Target { return float4(A.Load(int4(1, 2, L, 0)) + A.Load(uint4(1, 2, U, 0))); }",
    );
    let declared = image_coordinate_vectors(&arrays).unwrap();
    assert!(declared.len() > arrays.len());
    // Declared once: a second pass adds nothing.
    assert_eq!(image_coordinate_vectors(&declared).unwrap(), declared);
    assert_eq!(count(&declared, 2), count(&arrays, 2) + 2);
    parse(&arrays, ClipSpace::Renderer).unwrap();
    // A cube array samples with float coordinates: unchanged.
    let cube = fragment_spirv(
        "TextureCubeArray C; SamplerState s; int L;\n\
         float4 frag() : SV_Target { return C.SampleLevel(s, float4(1, 0, 0, L), 0); }",
    );
    assert_eq!(image_coordinate_vectors(&cube).unwrap(), cube);
    // Without an arrayed image the module is unchanged.
    let plain = fragment_spirv(
        "Texture2D<int4> T; int L;\nfloat4 frag() : SV_Target { return float4(T.Load(int3(1, L, 0))); }",
    );
    assert_eq!(image_coordinate_vectors(&plain).unwrap(), plain);
}

fn layout(blocks: &[(&str, u32)]) -> BlockLayout {
    binding_layout(
        blocks
            .iter()
            .map(|(n, s)| (n.to_string(), *s, is_per_draw_block(n, &[], None)))
            .collect(),
    )
}

#[test]
fn unread_per_draw_member_in_global_cbuffer_does_not_block_shared_split() {
    // $Global declares glstate_matrix_transpose_modelview0 (like URP's UnityInput.hlsl)
    // without reading it, alongside >1 KB of globals. It must move to the shared binding (1),
    // while UnityPerDraw stays in binding 0.
    let unread_src = r#"
        cbuffer UnityPerDraw { float4x4 unity_ObjectToWorld; };
        float4x4 glstate_matrix_transpose_modelview0;
        float4 _Globals[70];
        float4 frag() : SV_Target { return unity_ObjectToWorld[0] + _Globals[0]; }
    "#;
    let unread_mod = parse(&fragment_spirv(unread_src), ClipSpace::Renderer).unwrap();
    let read_set = read_uniform_names(&[&unread_mod]);
    assert!(read_set.contains("unity_ObjectToWorld"));
    assert!(read_set.contains("_Globals"));
    assert!(
        !read_set.contains("glstate_matrix_transpose_modelview0"),
        "unread global member must not be marked read"
    );
    let l_unread = block_layout(&[&unread_mod], Some(&read_set));
    assert_eq!(l_unread.bindings.len(), 2, "{:?}", l_unread.bindings);
    assert_eq!(l_unread.binding("UnityPerDraw"), Some(0));
    assert_eq!(l_unread.binding("$Global"), Some(1));

    // Control: when glstate_matrix_transpose_modelview0 IS actually read, $Global stays in
    // per-draw binding 0.
    let read_src = r#"
        cbuffer UnityPerDraw { float4x4 unity_ObjectToWorld; };
        float4x4 glstate_matrix_transpose_modelview0;
        float4 _Globals[70];
        float4 frag() : SV_Target { return unity_ObjectToWorld[0] + glstate_matrix_transpose_modelview0[0] + _Globals[0]; }
    "#;
    let read_mod = parse(&fragment_spirv(read_src), ClipSpace::Renderer).unwrap();
    let read_set2 = read_uniform_names(&[&read_mod]);
    assert!(read_set2.contains("glstate_matrix_transpose_modelview0"));
    let l_read = block_layout(&[&read_mod], Some(&read_set2));
    assert_eq!(l_read.bindings.len(), 1, "{:?}", l_read.bindings);
    assert_eq!(l_read.binding("$Global"), Some(0));
}

#[test]
fn shared_globals_split_from_per_draw_within_budget() {
    // GL Forward+ layout: per-draw+material in binding 0, shared globals in binding 1,
    // large standalone tables in bindings 2 and 3.
    let gl = layout(&[
        ("UnityPerDraw", 720),
        ("$Global", 2192),
        ("LightShadows", 528),
        ("AdditionalLights", 3072),
        ("urp_ReflectionProbeBuffer", 5120),
        ("UnityPerMaterial", 224),
        ("urp_ZBinBuffer", 16384),
        ("urp_TileBuffer", 16384),
    ]);
    assert_eq!(gl.bindings.len(), 4);
    assert_eq!(gl.binding("UnityPerDraw"), Some(0));
    assert_eq!(gl.binding("UnityPerMaterial"), Some(0));
    assert_eq!(gl.binding("$Global"), Some(1));
    assert_eq!(gl.binding("LightShadows"), Some(1));
    assert_eq!(gl.binding("AdditionalLights"), Some(1));
    assert_eq!(gl.binding("urp_ReflectionProbeBuffer"), Some(1));
    assert_eq!(gl.binding("urp_ZBinBuffer"), Some(2));
    assert_eq!(gl.binding("urp_TileBuffer"), Some(3));
    assert_eq!(gl.bindings[0].size, 944);

    // Disambiguated duplicate per-material blocks (`UnityPerMaterial__unbound_cb1`) are also
    // classified as per-draw/per-material and stay in binding 0 rather than the shared binding.
    let dup_mat = layout(&[
        ("UnityPerDraw", 720),
        ("$Global", 2048),
        ("UnityPerMaterial", 128),
        ("UnityPerMaterial__unbound_cb1", 64),
    ]);
    assert!(is_per_draw_block(
        "UnityPerMaterial__unbound_cb1",
        &[],
        None
    ));
    assert_eq!(dup_mat.bindings.len(), 2);
    assert_eq!(dup_mat.binding("UnityPerDraw"), Some(0));
    assert_eq!(dup_mat.binding("UnityPerMaterial"), Some(0));
    assert_eq!(dup_mat.binding("UnityPerMaterial__unbound_cb1"), Some(0));
    assert_eq!(dup_mat.binding("$Global"), Some(1));

    // Vulkan Forward+ layout: AdditionalLights is >= 16 KB so it gets its own binding too
    // (total 5 <= MAX_SPLIT_BINDINGS).
    let vk = layout(&[
        ("UnityPerDraw", 720),
        ("$Global", 2176),
        ("LightShadows", 528),
        ("urp_ReflectionProbeBuffer", 10240),
        ("UnityPerMaterial", 208),
        ("urp_ZBinBuffer", 16384),
        ("urp_TileBuffer", 65536),
        ("AdditionalLights", 24576),
    ]);
    assert_eq!(vk.bindings.len(), 5);
    assert_eq!(vk.binding("UnityPerDraw"), Some(0));
    assert_eq!(vk.binding("UnityPerMaterial"), Some(0));
    assert_eq!(vk.binding("$Global"), Some(1));
    assert_eq!(vk.binding("LightShadows"), Some(1));
    assert_eq!(vk.binding("urp_ReflectionProbeBuffer"), Some(1));
    assert_eq!(vk.binding("urp_ZBinBuffer"), Some(2));
    assert_eq!(vk.binding("urp_TileBuffer"), Some(3));
    assert_eq!(vk.binding("AdditionalLights"), Some(4));

    // Tiny shared blocks (< SHARED_SPLIT_MIN_BYTES) stay in binding 0.
    let tiny = layout(&[("UnityPerDraw", 720), ("$Global", 256)]);
    assert_eq!(tiny.bindings.len(), 1);
}

#[test]
fn cbuffers_that_fit_one_binding_keep_the_single_block_layout() {
    let l = layout(&[("A", 68), ("B", 20), ("C", 4)]);
    assert_eq!(
        l.bases,
        vec![("A".into(), 0), ("B".into(), 80), ("C".into(), 112)]
    );
    assert_eq!(
        l.bindings,
        vec![crate::UniformBinding {
            offset: 0,
            size: 128
        }]
    );
    assert_eq!(l.size, 128);
}

#[test]
fn large_cbuffers_get_aligned_standalone_bindings_within_budget() {
    let l = layout(&[
        ("UnityPerDraw", 800),
        ("urp_TileBuffer", 65536),
        ("urp_ZBinBuffer", 16384),
        ("AdditionalLights", 24576),
        ("UnityPerMaterial", 20),
    ]);
    let binding = |name: &str| l.binding(name).unwrap();
    assert_eq!(binding("UnityPerDraw"), 0);
    assert_eq!(binding("UnityPerMaterial"), 0);
    assert_eq!(binding("urp_TileBuffer"), 1);
    assert_eq!(binding("urp_ZBinBuffer"), 2);
    assert_eq!(binding("AdditionalLights"), 3);
    assert_eq!(l.bindings.len(), 4);
    assert_eq!(l.bindings[0].offset, 0);
    assert_eq!(l.bindings[0].size, 832);
    assert_eq!(l.bindings[1].offset, 1024);
    assert_eq!(l.bindings[1].size, 65536);
    assert_eq!(l.bindings[2].offset, 1024 + 65536);
    assert_eq!(l.bindings[2].size, 16384);
    assert_eq!(l.bindings[3].offset, 1024 + 65536 + 16384);
    assert_eq!(l.bindings[3].size, 24576);
    assert_eq!(l.size, l.bindings[3].offset + l.bindings[3].size);

    // Even when all cbuffers would fit one 64 KB binding (e.g. GL Forward+ with 16 KB
    // tile/z-bin tables), isolating large cbuffers keeps per-draw data compact.
    let gl = layout(&[
        ("UnityPerDraw", 720),
        ("urp_ZBinBuffer", 16384),
        ("urp_TileBuffer", 16384),
        ("UnityPerMaterial", 160),
    ]);
    assert_eq!(gl.bindings.len(), 3);
    assert_eq!(gl.binding("UnityPerDraw"), Some(0));
    assert_eq!(gl.binding("UnityPerMaterial"), Some(0));
    assert_eq!(gl.binding("urp_ZBinBuffer"), Some(1));
    assert_eq!(gl.binding("urp_TileBuffer"), Some(2));

    // Past MAX_SPLIT_BINDINGS, fall back to sequential 64 KB packing so binding counts stay
    // within device limits.
    let many = layout(&[
        ("Small", 128),
        ("L0", 16384),
        ("L1", 16384),
        ("L2", 16384),
        ("L3", 16384),
        ("L4", 16384),
        ("L5", 16384),
    ]);
    assert!(many.bindings.len() <= 3, "{:?}", many.bindings);
}

/// A cbuffer larger than a binding holds is a binding of its own, which the renderer then
/// refuses by name on a device that does not take it.
#[test]
fn an_oversized_cbuffer_is_a_binding_of_its_own() {
    let l = layout(&[("Small", 16), ("$Global", 70000), ("After", 16)]);
    assert_eq!(l.binding("Small"), Some(0));
    assert_eq!(l.binding("After"), Some(0));
    assert_eq!(l.binding("$Global"), Some(1));
    assert_eq!(l.bindings[1].size, 70000);
    assert_eq!(l.bindings[1].offset, 256);
}

#[test]
fn read_uniform_names_matches_compacted_module() {
    let wgsl = "
        struct Globals {
            used_a: vec4<f32>,
            dead_b: vec4<f32>,
            via_helper: vec4<f32>,
        }
        @group(0) @binding(0) var<uniform> g: Globals;
        fn live_helper() -> vec4<f32> { return g.via_helper; }
        fn dead_helper() -> vec4<f32> { return g.dead_b; }
        @fragment fn main() -> @location(0) vec4<f32> {
            return g.used_a + live_helper();
        }
    ";
    let module = naga::front::wgsl::parse_str(wgsl).unwrap();
    let reads = read_uniform_names(&[&module]);
    assert!(reads.contains("used_a"));
    assert!(reads.contains("via_helper"));
    assert!(!reads.contains("dead_b"));
}

#[test]
fn read_uniform_names_traces_local_variable_init() {
    let wgsl = "
        struct Globals {
            used_a: vec4<f32>,
            via_init: vec4<f32>,
            dead_b: vec4<f32>,
        }
        @group(0) @binding(0) var<uniform> g: Globals;
        @fragment fn main() -> @location(0) vec4<f32> {
            return g.used_a;
        }
    ";
    let mut module = naga::front::wgsl::parse_str(wgsl).unwrap();
    let global_handle = module.global_variables.iter().next().unwrap().0;
    let vec4_ty = module
        .types
        .iter()
        .find_map(|(h, ty)| matches!(ty.inner, TypeInner::Vector { .. }).then_some(h))
        .unwrap();
    let func = &mut module.entry_points[0].function;
    let g_expr = func
        .expressions
        .append(Expression::GlobalVariable(global_handle), Span::UNDEFINED);
    let field_ptr = func.expressions.append(
        Expression::AccessIndex {
            base: g_expr,
            index: 1,
        },
        Span::UNDEFINED,
    );
    let load_expr = func
        .expressions
        .append(Expression::Load { pointer: field_ptr }, Span::UNDEFINED);
    func.local_variables.append(
        naga::LocalVariable {
            name: Some("initialized_from_uniform".into()),
            ty: vec4_ty,
            init: Some(load_expr),
        },
        Span::UNDEFINED,
    );

    let reads = read_uniform_names(&[&module]);
    assert!(reads.contains("used_a"));
    assert!(reads.contains("via_init"));
    assert!(!reads.contains("dead_b"));
}

#[test]
fn promote_readonly_const_locals_deduplicates_static_const_arrays_from_hlsl() {
    // Models URP's `DebugMipmapStreaming.hlsl` pattern: a large `static const` 2D uint table
    // dynamically indexed from multiple inlined call sites. Without promotion, unoptimized
    // HLSL-to-SPIR-V emits a separate stack-local array copy per lookup.
    let mut rows = String::new();
    for r in 0..30 {
        rows.push_str("    {");
        for c in 0..32 {
            if c > 0 {
                rows.push(',');
            }
            rows.push_str(&format!("{}u", (r * 32 + c) as u32));
        }
        rows.push_str("},\n");
    }
    let hlsl = format!(
        "static const uint kTable[30][32] = {{\n{rows}}};\n\
         uint _Mode; uint _Row; uint _Col;\n\
         uint ReadRow(uint row, uint col) {{\n\
             uint acc = kTable[row][0];\n\
             for (uint i = 1u; i < 4u; ++i) {{ acc += kTable[row][(col + i) & 31u]; }}\n\
             return acc;\n\
         }}\n\
         float4 frag() : SV_Target {{\n\
             uint v = 0u;\n\
             if (_Mode == 1u) v = ReadRow(29u, _Col);\n\
             else if (_Mode == 2u) v = ReadRow(_Row % 30u, _Col);\n\
             else if (_Mode == 3u) v = ReadRow(5u, _Col + 1u);\n\
             return float4(float(v), 0.0, 0.0, 1.0);\n\
         }}\n"
    );

    let spv = fragment_spirv(&hlsl);
    let mut module = parse(&spv, ClipSpace::Renderer).unwrap();
    // Before promotion, glslang emits multiple local copies of the 30x32 array.
    let array_locals_before = module
        .functions
        .iter()
        .map(|(_, f)| f)
        .chain(module.entry_points.iter().map(|e| &e.function))
        .flat_map(|f| f.local_variables.iter())
        .filter(|(_, lv)| matches!(module.types[lv.ty].inner, TypeInner::Array { .. }))
        .count();
    assert!(
        array_locals_before >= 2,
        "expected glslang to emit multiple local copies of kTable, got {array_locals_before}"
    );

    promote_readonly_const_locals(&mut module);
    let array_locals_after = module
        .functions
        .iter()
        .map(|(_, f)| f)
        .chain(module.entry_points.iter().map(|e| &e.function))
        .flat_map(|f| f.local_variables.iter())
        .filter(|(_, lv)| matches!(module.types[lv.ty].inner, TypeInner::Array { .. }))
        .count();
    assert_eq!(
        array_locals_after, 0,
        "all read-only constant array locals should be promoted"
    );

    // Round-trip through WGSL emission, parsing, and validation.
    let (wgsl, back) = to_wgsl_checked(&module).expect("promoted WGSL must round-trip cleanly");
    assert_eq!(
        wgsl.matches(": array<array<u32, 32>, 30> =").count(),
        1,
        "all duplicate copies of kTable should share one named module const:\n{wgsl}"
    );
    assert!(
        !wgsl.contains(": array<array<u32, 32>, 30>;") && !wgsl.contains(": array<u32, 32>;"),
        "no stack-local array variables should remain in WGSL:\n{wgsl}"
    );

    // Confirm the parsed-back module still preserves the named constant(s) (which lower to Metal
    // `constant` address space with zero stack footprint).
    let named_array_consts = back
        .constants
        .iter()
        .filter(|(_, c)| {
            c.name.is_some() && matches!(back.types[c.ty].inner, TypeInner::Array { .. })
        })
        .count();
    assert!(named_array_consts >= 1);
}

#[test]
fn promote_readonly_const_locals_keeps_mutated_and_conditionally_initialized_arrays() {
    let hlsl = "
        uint _Idx; uint _Flag;
        float4 frag() : SV_Target {
            uint mutArr[4] = { 1u, 2u, 3u, 4u };
            mutArr[_Idx & 3u] = 99u;
            uint condArr[4];
            condArr[0] = 0u; condArr[1] = 0u; condArr[2] = 0u; condArr[3] = 0u;
            if (_Flag != 0u) {
                uint tmp[4] = { 10u, 20u, 30u, 40u };
                condArr = tmp;
            }
            return float4(float(mutArr[(_Idx + 1u) & 3u]), float(condArr[_Idx & 3u]), 0.0, 1.0);
        }
    ";
    let spv = fragment_spirv(hlsl);
    let mut module = parse(&spv, ClipSpace::Renderer).unwrap();
    promote_readonly_const_locals(&mut module);

    // Both `mutArr` (element-written) and `condArr` (written in branch) must remain local vars.
    let remaining_array_locals = module
        .functions
        .iter()
        .map(|(_, f)| f)
        .chain(module.entry_points.iter().map(|e| &e.function))
        .flat_map(|f| f.local_variables.iter())
        .filter(|(_, lv)| matches!(module.types[lv.ty].inner, TypeInner::Array { .. }))
        .count();
    assert!(
        remaining_array_locals >= 2,
        "mutated and conditionally-assigned local arrays must not be promoted"
    );
    to_wgsl_checked(&module).expect("module with non-promoted arrays must validate cleanly");
}

#[test]
fn promote_readonly_const_locals_assigns_deterministic_names_for_multiple_arrays() {
    let hlsl = "
        static const uint kFirst[4] = { 11u, 22u, 33u, 44u };
        static const uint kSecond[4] = { 55u, 66u, 77u, 88u };
        static const uint kThird[4] = { 101u, 102u, 103u, 104u };
        uint _Idx;
        float4 frag() : SV_Target {
            uint a = kFirst[_Idx & 3u];
            uint b = kSecond[(_Idx + 1u) & 3u];
            uint c = kThird[(_Idx + 2u) & 3u];
            return float4(float(a), float(b), float(c), 1.0);
        }
    ";
    let spv = fragment_spirv(hlsl);

    let mut first_wgsl: Option<String> = None;
    for _ in 0..8 {
        let mut module = parse(&spv, ClipSpace::Renderer).unwrap();
        promote_readonly_const_locals(&mut module);
        let (wgsl, _) =
            to_wgsl_checked(&module).expect("promoted multi-array WGSL must validate cleanly");
        assert!(
            wgsl.contains(
                "const unbound_const_0_: array<u32, 4> = array<u32, 4>(11u, 22u, 33u, 44u);"
            ),
            "first constant should deterministically receive unbound_const_0_:\n{wgsl}"
        );
        assert!(
            wgsl.contains(
                "const unbound_const_1_: array<u32, 4> = array<u32, 4>(55u, 66u, 77u, 88u);"
            ),
            "second constant should deterministically receive unbound_const_1_:\n{wgsl}"
        );
        assert!(
            wgsl.contains(
                "const unbound_const_2_: array<u32, 4> = array<u32, 4>(101u, 102u, 103u, 104u);"
            ),
            "third constant should deterministically receive unbound_const_2_:\n{wgsl}"
        );
        if let Some(prev) = &first_wgsl {
            assert_eq!(
                prev, &wgsl,
                "emitted WGSL must be byte-identical across runs"
            );
        } else {
            first_wgsl = Some(wgsl);
        }
    }
}

#[test]
fn spv_parser_guard_converts_naga_panics_into_errors() {
    let err = run_spv_parser_guarded(|| -> std::result::Result<Module, naga::front::spv::Error> {
        panic!("Atomic operations on Access expressions only work for arrays");
    })
    .unwrap_err();
    let msg = format!("{err:#}");
    assert!(msg.contains("naga parser panicked"));
    assert!(msg.contains("Atomic operations on Access expressions"));

    // Control: normal valid SPIR-V parses without error.
    let spv = fragment_spirv("float4 frag() : SV_Target { return float4(1.0, 0.0, 0.0, 1.0); }");
    assert!(parse(&spv, ClipSpace::Renderer).is_ok());
}

#[test]
fn lowers_hlsl_smoothstep_for_inverted_edge_compatibility() {
    let spv = fragment_spirv(
        r#"
cbuffer Params {
    float _Edge0;
    float _Edge1;
    float3 _Vec0;
    float3 _Vec1;
    float3 _Val;
};
float4 frag() : SV_Target {
    float s = smoothstep(_Edge0, _Edge1, _Val.x);
    float3 v = smoothstep(_Vec0, _Vec1, _Val);
    return float4(v, s);
}
"#,
    );
    let module = parse(&spv, ClipSpace::Renderer).expect("lowered smoothstep must parse");
    let info = naga::valid::Validator::new(
        naga::valid::ValidationFlags::all() - naga::valid::ValidationFlags::BINDINGS,
        naga::valid::Capabilities::default(),
    )
    .validate(&module)
    .expect("lowered smoothstep must validate");
    let wgsl =
        naga::back::wgsl::write_string(&module, &info, naga::back::wgsl::WriterFlags::empty())
            .expect("lowered smoothstep must emit WGSL");
    assert!(
        !wgsl.contains("smoothstep("),
        "WGSL must not retain WGSL/MSL smoothstep() (UB for edge0 > edge1):\n{wgsl}"
    );
    assert!(
        wgsl.contains("clamp("),
        "lowered HLSL smoothstep must emit explicit clamp() Hermite polynomial:\n{wgsl}"
    );
    assert!(
        naga::front::wgsl::parse_str(&wgsl).is_ok(),
        "emitted WGSL must parse back cleanly:\n{wgsl}"
    );
}
