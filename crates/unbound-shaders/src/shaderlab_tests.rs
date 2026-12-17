/// The managed queries' rule (ShaderDeclarations.RunsUnder), canonical
/// tests/projects/graphicsgaps `select.*`.
#[test]
fn pipeline_tags_match_by_name() {
    for (tag, pipeline, runs) in [
        (None, "", true),
        (Some(""), "Foo", true),
        (Some("UniversalPipeline"), "", false),
        (Some("UniversalPipeline"), "UniversalPipeline,Foo", true),
        (Some("UniversalPipeline"), "Foo, UniversalPipeline", false),
        (Some(" UniversalPipeline"), "Foo, UniversalPipeline", true),
        (Some("universalpipeline"), "UniversalPipeline", true),
        (Some("UniversalPipeline"), "universalpipeline", false),
        (
            Some("UniversalPipeline,HDRenderPipeline"),
            "HDRenderPipeline",
            true,
        ),
        (Some("foo"), "Foo", false),
        (Some(" "), "", false),
    ] {
        assert_eq!(
            runs_under(tag, pipeline),
            runs,
            "{tag:?} under {pipeline:?}"
        );
    }
    let mut lab = ShaderLab::parse(
        r#"Shader "T" { SubShader { Tags { "RenderPipeline"="HDRenderPipeline,UniversalPipeline" } Pass { ColorMask R } } SubShader { Pass { ColorMask G } } }"#,
    )
    .unwrap();
    lab.select("UniversalPipeline");
    assert_eq!(
        lab.tags.get("RenderPipeline").map(String::as_str),
        Some("HDRenderPipeline,UniversalPipeline")
    );
    lab.select(" UniversalPipeline");
    assert!(lab.tags.get("RenderPipeline").is_none());
}
use super::*;

#[test]
fn a_pass_whose_program_excludes_the_device_is_dropped() {
    let source = "Shader \"R\" { SubShader { \
        Pass { Name \"Forward\" Tags { \"LightMode\"=\"UniversalForward\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } \
        Pass { Name \"GBuffer\" Tags { \"LightMode\"=\"UniversalGBuffer\" } HLSLPROGRAM\n#pragma exclude_renderers gles3 glcore\n#pragma vertex v\nENDHLSL } \
        Pass { Name \"D3DOnly\" Tags { \"LightMode\"=\"CustomD3D\" } HLSLPROGRAM\n  #  pragma only_renderers d3d11 // tessellation\nENDHLSL } \
        Pass { Name \"Comment\" Tags { \"LightMode\"=\"UniversalForward\" } HLSLPROGRAM\n// #pragma exclude_renderers glcore\nENDHLSL } } \
        SubShader { Pass { Name \"Fallback\" } } }";
    let names = |lab: &ShaderLab| {
        lab.passes
            .iter()
            .map(|p| p.name.clone())
            .collect::<Vec<_>>()
    };

    // On OpenGL Core and Vulkan a SubShader with a geometry-shader pass runs directly;
    // on Metal it is skipped for a fallback SubShader.
    let geom = "Shader \"G\" { SubShader { \
        Pass { Name \"Terrain\" HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } \
        Pass { Name \"Mesh\" HLSLPROGRAM\n#pragma vertex v\n#pragma geometry g\n#pragma fragment f\nENDHLSL } } \
        SubShader { \
        Pass { Name \"Terrain\" HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } \
        Pass { Name \"MeshFallback\" HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } } }";
    for renderer in ["glcore", "vulkan"] {
        let lab = ShaderLab::parse_file_for(geom, Path::new(""), renderer).unwrap();
        assert!(!lab.subshaders[0].unsupported);
        assert!(!lab.subshaders[0].uses_unsupported_stage());
        assert_eq!(names(&lab), vec!["Terrain", "Mesh"]);
    }
    let lab_metal = ShaderLab::parse_file_for(geom, Path::new(""), "metal").unwrap();
    assert!(!lab_metal.subshaders[0].unsupported);
    assert!(lab_metal.subshaders[0].uses_unsupported_stage());
    assert!(!lab_metal.subshaders[1].uses_unsupported_stage());
    assert_eq!(names(&lab_metal), vec!["Terrain", "MeshFallback"]);

    let names = |lab: &ShaderLab| {
        lab.passes
            .iter()
            .map(|p| p.name.clone())
            .collect::<Vec<_>>()
    };
    let glcore = ShaderLab::parse_file_for(source, Path::new(""), "glcore").unwrap();
    assert_eq!(names(&glcore), ["Forward", "Comment"]);
    let vulkan = ShaderLab::parse_file_for(source, Path::new(""), "vulkan").unwrap();
    assert_eq!(names(&vulkan), ["Forward", "GBuffer", "Comment"]);
    let d3d = ShaderLab::parse_file_for(source, Path::new(""), "d3d11").unwrap();
    assert_eq!(names(&d3d), ["Forward", "GBuffer", "D3DOnly", "Comment"]);
    // A SubShader whose every pass the device drops is passed over.
    let only = "Shader \"O\" { SubShader { Pass { Name \"A\" HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } } \
        SubShader { Pass { Name \"B\" } } }";
    let lab = ShaderLab::parse_file_for(only, Path::new(""), "glcore").unwrap();
    assert!(lab.subshaders[0].unsupported);
    assert_eq!(names(&lab), ["B"]);
    let lab = ShaderLab::parse_file_for(only, Path::new(""), "d3d11").unwrap();
    assert_eq!(names(&lab), ["A"]);
}

#[test]
fn mixed_pass_exclusion_rules_and_negative_lod_match_unity() {
    let names = |lab: &ShaderLab| {
        lab.passes
            .iter()
            .map(|p| p.name.clone())
            .collect::<Vec<_>>()
    };
    // Untagged excluded pass rejects the entire SubShader.
    let untagged = "Shader \"U\" { SubShader { \
        Pass { Name \"DropUntagged\" HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } \
        Pass { Name \"KeepCustom\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } \
        SubShader { Pass { Name \"Sub1\" } } }";
    let lab = ShaderLab::parse_file_for(untagged, Path::new(""), "glcore").unwrap();
    assert!(lab.subshaders[0].unsupported);
    assert_eq!(names(&lab), ["Sub1"]);

    // Vertex / VertexLM / VertexLMRGBM excluded passes reject the entire SubShader (measured 6000.0).
    for mode in ["Vertex", "VertexLM", "VertexLMRGBM"] {
        let v = format!(
            "Shader \"V\" {{ SubShader {{ \
            Pass {{ Name \"DropV\" Tags {{ \"LightMode\"=\"{mode}\" }} HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL }} \
            Pass {{ Name \"KeepC\" Tags {{ \"LightMode\"=\"CustomMode\" }} HLSLPROGRAM\n#pragma vertex v\nENDHLSL }} }} \
            SubShader {{ Pass {{ Name \"Sub1\" }} }} }}"
        );
        let lab = ShaderLab::parse_file_for(&v, Path::new(""), "glcore").unwrap();
        assert!(lab.subshaders[0].unsupported, "{mode}");
        assert_eq!(names(&lab), ["Sub1"], "{mode}");
    }

    // Excluded Always / Deferred / Meta / MotionVectors / PrepassBase / PrepassFinal drop
    // same-mode siblings while keeping other modes and custom passes (measured 6000.0).
    for mode in [
        "Always",
        "Deferred",
        "Meta",
        "MotionVectors",
        "PrepassBase",
        "PrepassFinal",
    ] {
        let s = format!(
            "Shader \"M\" {{ SubShader {{ \
            Pass {{ Name \"Drop0\" Tags {{ \"LightMode\"=\"{mode}\" }} HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL }} \
            Pass {{ Name \"Sib1\" Tags {{ \"LightMode\"=\"{mode}\" }} HLSLPROGRAM\n#pragma vertex v\nENDHLSL }} \
            Pass {{ Name \"KeepC\" Tags {{ \"LightMode\"=\"CustomMode\" }} HLSLPROGRAM\n#pragma vertex v\nENDHLSL }} }} }}"
        );
        let lab = ShaderLab::parse_file_for(&s, Path::new(""), "glcore").unwrap();
        assert!(!lab.subshaders[0].unsupported, "{mode}");
        assert_eq!(names(&lab), ["KeepC"], "{mode}");
    }

    // SubShader-level LightMode is inherited by an untagged excluded pass (measured 6000.0).
    let sub_tag_conflict = "Shader \"ST\" { SubShader { Tags { \"LightMode\"=\"Meta\" } \
        Pass { Name \"DropUntagged\" HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } \
        Pass { Name \"KeepCustom\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } \
        SubShader { Pass { Name \"Sub1\" } } }";
    let lab = ShaderLab::parse_file_for(sub_tag_conflict, Path::new(""), "glcore").unwrap();
    assert!(!lab.subshaders[0].unsupported);
    assert_eq!(names(&lab), ["KeepCustom"]);

    // Excluded SRPDefaultUnlit drops only the excluded pass, keeping same-mode and custom siblings.
    let srp_unlit = "Shader \"SU\" { SubShader { \
        Pass { Name \"Drop0\" Tags { \"LightMode\"=\"SRPDefaultUnlit\" } HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } \
        Pass { Name \"Sib1\" Tags { \"LightMode\"=\"SRPDefaultUnlit\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } \
        Pass { Name \"KeepC\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } }";
    let lab = ShaderLab::parse_file_for(srp_unlit, Path::new(""), "glcore").unwrap();
    assert!(!lab.subshaders[0].unsupported);
    assert_eq!(names(&lab), ["Sib1", "KeepC"]);

    // Excluded ForwardAdd also drops sibling ForwardBase in the same render path (measured 6000.0),
    // while an unmeasured release family (`rules = None`) preserves ForwardBase.
    let fwd = "Shader \"F\" { SubShader { \
        Pass { Name \"FwdBase\" Tags { \"LightMode\"=\"ForwardBase\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } \
        Pass { Name \"FwdAdd\" Tags { \"LightMode\"=\"ForwardAdd\" } HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } } \
        SubShader { Pass { Name \"Sub1\" } } }";
    let lab = ShaderLab::parse_file_for(fwd, Path::new(""), "glcore").unwrap();
    assert!(lab.subshaders[0].unsupported);
    assert_eq!(names(&lab), ["Sub1"]);
    let unm = ShaderLab::parse_file_for_rules(fwd, Path::new(""), "glcore", None).unwrap();
    assert!(!unm.subshaders[0].unsupported);
    assert_eq!(names(&unm), ["FwdBase"]);

    // Excluded ShadowCaster drops sibling ShadowCaster passes and keeps ForwardBase.
    let shadow = "Shader \"S\" { SubShader { \
        Pass { Name \"Shadow0\" Tags { \"LightMode\"=\"ShadowCaster\" } HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } \
        Pass { Name \"Shadow1\" Tags { \"LightMode\"=\"ShadowCaster\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } \
        Pass { Name \"FwdBase\" Tags { \"LightMode\"=\"ForwardBase\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } \
        SubShader { Pass { Name \"Sub1\" } } }";
    let lab = ShaderLab::parse_file_for(shadow, Path::new(""), "glcore").unwrap();
    assert!(!lab.subshaders[0].unsupported);
    assert_eq!(names(&lab), ["FwdBase"]);

    // Excluded custom SRP LightMode drops only that pass, keeping siblings with the same mode.
    let srp = "Shader \"C\" { SubShader { \
        Pass { Name \"Drop0\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } \
        Pass { Name \"Keep1\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } \
        Pass { Name \"Keep2\" Tags { \"LightMode\"=\"OtherMode\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } }";
    let lab = ShaderLab::parse_file_for(srp, Path::new(""), "glcore").unwrap();
    assert!(!lab.subshaders[0].unsupported);
    assert_eq!(names(&lab), ["Keep1", "Keep2"]);

    // Lone remaining GrabPass after dropping other passes makes the SubShader unsupported.
    let grab = "Shader \"G\" { SubShader { \
        GrabPass {} \
        Pass { Name \"Drop0\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } } \
        SubShader { Pass { Name \"Sub1\" } } }";
    let lab = ShaderLab::parse_file_for(grab, Path::new(""), "glcore").unwrap();
    assert!(lab.subshaders[0].unsupported);
    assert_eq!(names(&lab), ["Sub1"]);

    // Negative LOD limits are preserved as signed i32 and reject LOD 0 SubShaders.
    let (base, sel) = Selection::parse("Probe/Neg|lod=-2");
    assert_eq!((base, sel.max_lod), ("Probe/Neg", Some(-2)));
    let mut lod_lab = ShaderLab::parse(
        "Shader \"Probe/Neg\" { SubShader { LOD 200 Pass { Name \"A\" } } SubShader { LOD 0 Pass { Name \"B\" } } }",
    )
    .unwrap();
    lod_lab.select_with("", &sel);
    assert!(!lod_lab.has_subshader);
    lod_lab.select_with("", &Selection::parse("Probe/Neg|lod=0").1);
    assert!(lod_lab.has_subshader);
    assert_eq!(names(&lod_lab), ["B"]);

    // Unmeasured release family (`rules = None`): clamps negative LOD to 0 as before.
    let mut unm_lod = ShaderLab::parse_file_for_rules(
        "Shader \"Probe/Neg\" { SubShader { LOD 200 Pass { Name \"A\" } } SubShader { LOD 0 Pass { Name \"B\" } } }",
        Path::new(""),
        "glcore",
        None,
    )
    .unwrap();
    unm_lod.select_with("", &sel);
    assert!(unm_lod.has_subshader);
    assert_eq!(names(&unm_lod), ["B"]);
}

#[test]
fn project_shaders_of_one_name_answer_to_their_content_keys() {
    let root = std::env::temp_dir().join(format!("unbound-content-keys-{}", std::process::id()));
    let (a, b) = (root.join("A"), root.join("B"));
    std::fs::create_dir_all(&a).unwrap();
    std::fs::create_dir_all(&b).unwrap();
    let first = "Shader \"Unbound/Dup\" { SubShader { Pass { Name \"First\" } } }";
    let second = "Shader \"Unbound/Dup\" { SubShader { Pass { Name \"Second\" } } }";
    std::fs::write(a.join("Dup.shader"), first).unwrap();
    std::fs::write(b.join("Dup.shader"), second).unwrap();
    // A file whose comment is not UTF-8 is found by its key and loads.
    let latin = b"// caf\xe9\nShader \"Unbound/Latin\" { SubShader { Pass { Name \"L\" } } }";
    std::fs::write(a.join("Latin.shader"), latin).unwrap();
    let mut index = ShaderIndex::scan(std::slice::from_ref(&root));
    let latin_key = content_key("Unbound/Latin", latin);
    assert_eq!(index.get(&latin_key).unwrap().passes[0].name, "L");
    // Keys are not listed as names of their own; the first file by path keeps the name.
    assert_eq!(index.names(), ["Unbound/Dup", "Unbound/Latin"]);
    let key = content_key("Unbound/Dup", second.as_bytes());
    // The known FNV-1a 64 value of the empty input, as the managed side computes it.
    assert_eq!(content_key("N", b""), "N#cbf29ce484222325");
    assert_eq!(content_key("N", b"a"), "N#af63dc4c8601ec8c");
    let lab = index.get(&key).unwrap();
    assert_eq!(lab.passes[0].name, "Second");
    assert_eq!(lab.name, key);
    assert!(index.get(&format!("{key}|lod=100")).is_some());
    let plain = index.get("Unbound/Dup").unwrap();
    assert_eq!(plain.name, "Unbound/Dup");
    assert_eq!(plain.passes[0].name, "First");
    let _ = std::fs::remove_dir_all(&root);
}

/// The generated shaders' root is known wherever Unbound's directory was asked to be, not
/// by the default name: only then is it scanned by key and scanned again as shaders arrive.
#[test]
fn the_generated_shaders_root_follows_the_place_of_unbounds_directory() {
    let default = |dir: &Path| dir.ends_with(Path::new("UnboundData"));
    let outside = |dir: &Path| dir == Path::new("/elsewhere/data");
    let nested = |dir: &Path| dir.ends_with(Path::new("Build/Data"));
    assert!(is_generated_shaders_of(
        Path::new("/p/UnboundData/GeneratedShaders"),
        default
    ));
    assert!(!is_generated_shaders_of(
        Path::new("/p/Other/GeneratedShaders"),
        default
    ));
    assert!(!is_generated_shaders_of(
        Path::new("/p/Assets/GeneratedShaders"),
        default
    ));
    assert!(is_generated_shaders_of(
        Path::new("/elsewhere/data/GeneratedShaders"),
        outside
    ));
    assert!(!is_generated_shaders_of(
        Path::new("/p/UnboundData/GeneratedShaders"),
        outside
    ));
    assert!(is_generated_shaders_of(
        Path::new("/p/Build/Data/GeneratedShaders"),
        nested
    ));
    assert!(!is_generated_shaders_of(
        Path::new("/p/Build/Data/Other"),
        nested
    ));
}

fn test_unbound_dir(dir: &Path) -> bool {
    dir.file_name().is_some_and(|n| n == "UnboundData")
}

#[test]
fn generated_shaders_answer_to_their_key_and_their_newest_plain_name() {
    let root = std::env::temp_dir().join(format!("unbound-generated-index-{}", std::process::id()));
    let generated = generated_shaders_in(&root.join("UnboundData"));
    let assets = root.join("Assets");
    std::fs::create_dir_all(&generated).unwrap();
    std::fs::create_dir_all(&assets).unwrap();
    let write = |dir: &Path, file: &str, name: &str| {
        std::fs::write(
            dir.join(file),
            format!("Shader \"{name}\" {{ SubShader {{ Pass {{ Name \"P\" }} }} }}"),
        )
        .unwrap();
        std::thread::sleep(std::time::Duration::from_millis(20));
    };
    let a = "Hidden/VFX/Twin/System/Output Particle|Unlit Quad#0123456789abcdef";
    let b = "Hidden/VFX/Twin/System/Output Particle|Unlit Quad#fedcba9876543210";
    write(
        &generated,
        "old.shader",
        "Hidden/VFX/Twin/System/Output Particle|Unlit Quad",
    );
    write(&generated, "a.shader", a);
    write(&generated, "b.shader", b);
    write(
        &generated,
        "graph.shader",
        "Shader Graphs/Mine#00000000000000aa",
    );
    write(&assets, "mine.shader", "Shader Graphs/Mine");
    let mut index = ShaderIndex::scan_with(
        &[assets.clone(), generated.clone()],
        Some(SelectionRules::Unity6000_0),
        Some(test_unbound_dir),
    );
    // Each keyed source answers to its own name, also with a selection after it.
    assert_eq!(index.files[a], generated.join("a.shader"));
    assert_eq!(index.files[b], generated.join("b.shader"));
    assert!(index.get(&format!("{b}|lod=200")).is_some());
    // The plain name: the newest generated file, not the one written before keys.
    assert_eq!(
        index.files["Hidden/VFX/Twin/System/Output Particle|Unlit Quad"],
        generated.join("b.shader")
    );
    // A project shader of the name keeps it.
    assert_eq!(
        index.files["Shader Graphs/Mine"],
        assets.join("mine.shader")
    );
    assert_eq!(
        generated_base(a),
        Some("Hidden/VFX/Twin/System/Output Particle|Unlit Quad")
    );
    assert_eq!(generated_base("Plain"), None);
    assert_eq!(generated_base("#0123456789abcdef"), None);
    assert_eq!(generated_base("A#0123456789abcdeg"), None);
    let _ = std::fs::remove_dir_all(&root);
}

#[test]
fn a_selection_leaves_separators_of_the_name_itself() {
    let own = "Hidden/VFX/Graph/System (1)/Output Particle|Unlit Quad";
    assert_eq!(Selection::parse(own), (own, Selection::default()));
    let suffixed = format!("{own}|lod=200|vertexlit");
    let (name, selection) = Selection::parse(&suffixed);
    assert_eq!(name, own);
    assert_eq!((selection.max_lod, selection.vertex_lit), (Some(200), true));
    let (name, selection) = Selection::parse("A|B|tag=RenderType=Opaque");
    assert_eq!(name, "A|B");
    assert_eq!(
        selection.tag,
        Some(("RenderType".to_string(), "Opaque".to_string()))
    );
    // Of two maximum LODs the last counts, as before.
    assert_eq!(Selection::parse("A|lod=100|lod=300").1.max_lod, Some(300));
}

#[test]
fn program_keywords_share_lines() {
    let lab = ShaderLab::parse(
        "Shader \"S\" { SubShader { Pass { CGPROGRAM\n#pragma vertex v\nfloat4 v() : SV_POSITION { return 0; }\nENDCG }\n Pass { CGPROGRAM // x\n#pragma vertex w\nENDCG } } }",
    )
    .unwrap();
    assert_eq!(lab.passes.len(), 2);
    assert!(
        lab.passes[0]
            .program
            .as_ref()
            .unwrap()
            .code
            .contains("#pragma vertex v")
    );
    assert!(
        lab.passes[1]
            .program
            .as_ref()
            .unwrap()
            .code
            .contains("#pragma vertex w")
    );
    let lod = ShaderLab::parse("Shader \"L\" { SubShader { LOD 300 Pass { } } SubShader { LOD 100 Tags { \"RenderType\"=\"Opaque\" } Pass { } } Fallback \"F\" }").unwrap();
    assert_eq!(lod.subshaders[0].lod, 300);
    assert_eq!(lod.subshaders[1].lod, 100);
    let mut picked = lod.clone();
    picked.select_with(
        "",
        &Selection {
            max_lod: Some(200),
            ..Default::default()
        },
    );
    assert!(picked.has_subshader && picked.tags.get("RenderType").is_some());
    picked.select_with(
        "",
        &Selection {
            max_lod: Some(50),
            ..Default::default()
        },
    );
    assert!(!picked.has_subshader);
    let (name, selection) = Selection::parse("A/B|tag=RenderType=TransparentCutout");
    assert_eq!(name, "A/B");
    assert_eq!(
        selection.tag,
        Some(("RenderType".to_string(), "TransparentCutout".to_string()))
    );
    picked.select_with("", &Selection::parse("L|tag=RenderType=Opaque").1);
    assert!(picked.has_subshader);
}

#[test]
fn color_transfer_flags_match_native_material_defaults() {
    let lab = ShaderLab::parse(
        r#"Shader "S" { Properties {
        _C("C",Color)=(2,0.5,-0.25,3)
        [HDR] _H("H",Color)=(2,0.5,-0.25,3)
        _V("V",Vector)=(2,0.5,-0.25,3)
        [Gamma][HDR] _GH("GH",Color)=(2,0.5,-0.25,3)
        [Gamma] _GV("GV",Vector)=(2,0.5,-0.25,3)
        [Gamma] _GF("GF",Float)=2
    } SubShader { Pass {} } }"#,
    )
    .unwrap();
    for name in ["_C", "_GH", "_GV", "_GF"] {
        assert!(lab.colors.contains(name), "{name}");
    }
    for name in ["_H", "_V"] {
        assert!(!lab.colors.contains(name), "{name}");
    }
}

#[test]
fn passes_keep_their_programs_with_includes_in_scope() {
    let source = r#"Shader "P" {
        Properties { _Tint ("Tint", Color) = (1,1,1,1) [Gamma] _Raw ("Raw", Color) = (0,0,0,0) _V ("V", Vector) = (1,2,3,4) }
        CGINCLUDE
        float shared;
        ENDCG
        SubShader {
            Pass { Tags { "LightMode"="ShadowCaster" }
                CGPROGRAM
                #pragma vertex shadow
                ENDCG
            }
            Pass { Name "MAIN"
                HLSLINCLUDE
                float hlsl_only;
                ENDHLSL
                CGPROGRAM
                #pragma vertex vert
                ENDCG
                Blend One One
            }
        }
    }"#;
    let lab = ShaderLab::parse_file(source, Path::new("/p/P.shader")).unwrap();
    assert_eq!(lab.forward_passes(), vec![1]);
    let main = &lab.passes[1];
    assert_eq!(main.name, "MAIN");
    let program = main.program.as_ref().unwrap();
    assert!(program.cg && program.file == Path::new("/p/P.shader"));
    // The shader's CGINCLUDE, not the HLSL one, then the program.
    assert!(program.code.contains("float shared;") && program.code.contains("#pragma vertex vert"));
    assert!(!program.code.contains("hlsl_only") && !program.code.contains("shadow"));
    // States still parse around the program block.
    assert!(main.states.blend.is_some());
    assert!(
        lab.colors.contains("_Tint") && lab.colors.contains("_Raw") && !lab.colors.contains("_V")
    );
}

const TMP_LIKE: &str = r#"
// comment
Shader "TextMeshPro/Mobile/Distance Field" {
Properties {
_FaceColor ("Face Color", Color) = (1,1,1,1)
[HideInInspector] _StencilComp ("Stencil Comparison", Float) = 8
_MainTex ("Font Atlas", 2D) = "white" {}
_Ratio ("R", Range(-1,1)) = -0.5
}
SubShader {
Tags { "Queue"="Transparent" "IgnoreProjector"="True" }
Stencil { Ref [_Stencil] Comp [_StencilComp] Pass [_StencilOp] }
Cull [_CullMode]
ZWrite Off
ZTest [unity_GUIZTestMode]
Blend One OneMinusSrcAlpha
ColorMask [_ColorMask]
Pass {
    CGPROGRAM
    #pragma vertex VertShader
    float4 x = { 1, 2 };
    ENDCG
}
Pass {
    Tags { "LightMode"="ShadowCaster" }
    ZWrite On
}
}
Fallback "Other"
}
"#;

#[test]
fn grab_passes_name_their_texture() {
    let s = ShaderLab::parse(
        r#"Shader "G" { SubShader {
            GrabPass { }
            GrabPass { "_Behind" }
            GrabPass { Name "NAMED" Tags { "LightMode" = "Always" } "_Tagged" }
            Pass { }
        } }"#,
    )
    .unwrap();
    let grabs: Vec<Option<&str>> = s.passes.iter().map(|p| p.grab.as_deref()).collect();
    assert_eq!(
        grabs,
        [Some(""), Some("_Behind"), Some("_Tagged"), None],
        "{:?}",
        s.passes
    );
    // The forward renderer runs them in order with the passes.
    assert_eq!(s.forward_passes(), [0, 1, 2, 3]);
}

#[test]
fn parses_states_and_properties() {
    let s = ShaderLab::parse(TMP_LIKE).unwrap();
    assert_eq!(s.name, "TextMeshPro/Mobile/Distance Field");
    assert_eq!(
        s.property("_FaceColor"),
        Some(&PropertyDefault::Vector([1.0; 4]))
    );
    assert_eq!(
        s.property("_StencilComp"),
        Some(&PropertyDefault::Float(8.0))
    );
    assert_eq!(
        s.property("_MainTex"),
        Some(&PropertyDefault::Texture("white".into()))
    );
    assert_eq!(s.property("_Ratio"), Some(&PropertyDefault::Float(-0.5)));
    assert_eq!(s.fallback.as_deref(), Some("Other"));
    assert_eq!(s.forward_passes(), vec![0]);
    let states = &s.passes[0].states;
    assert_eq!(states.zwrite, Some(Value::Word("Off".into())));
    assert_eq!(
        states.blend,
        Some(vec![
            Value::Word("One".into()),
            Value::Word("OneMinusSrcAlpha".into())
        ])
    );
    assert_eq!(states.ztest, Some(Value::Prop("unity_GUIZTestMode".into())));
    assert_eq!(s.tags.get("Queue").map(String::as_str), Some("Transparent"));
    let stencil = states.stencil.clone().unwrap();
    assert_eq!(stencil.comp, Some(Value::Prop("_StencilComp".into())));
    // The shadow caster pass writes depth (its own state on the SubShader's).
    assert_eq!(s.passes[1].states.zwrite, Some(Value::Word("On".into())));
}

#[test]
fn categories_and_fixed_function_passes() {
    let s = ShaderLab::parse(
        r#"Shader "Mobile/Particles/Additive" {
        Properties { _MainTex ("Particle Texture", 2D) = "white" {} }
        Category {
            Tags { "Queue"="Transparent" }
            Blend SrcAlpha One, Zero One
            ColorMask RGB
            Cull Off Lighting Off ZWrite Off Fog { Color (0,0,0,0) }
            BindChannels { Bind "Color", color Bind "Vertex", vertex Bind "TexCoord", texcoord }
            SubShader { Pass {
                AlphaTest Greater [_Cutoff]
                SetTexture [_MainTex] { constantColor (1, 0.5, 0, 1) combine texture * primary Double, texture }
            } }
        }
        }"#,
    )
    .unwrap();
    let states = &s.passes[0].states;
    assert_eq!(states.blend.as_ref().map(Vec::len), Some(4));
    assert_eq!(states.color_mask, Some(Value::Word("RGB".into())));
    assert_eq!(states.cull, Some(Value::Word("Off".into())));
    assert_eq!(states.zwrite, Some(Value::Word("Off".into())));
    let ff = states.fixed_function();
    assert!(!ff.lighting);
    assert_eq!(ff.bindings.len(), 3);
    assert_eq!(
        ff.alpha_test,
        Some(("Greater".into(), ColorValue::Property("_Cutoff".into())))
    );
    assert_eq!(ff.stages.len(), 1);
    assert_eq!(ff.stages[0].texture, "_MainTex");
    assert_eq!(
        ff.stages[0].combine.trim(),
        "texture * primary Double , texture"
    );
    assert_eq!(
        ff.stages[0].constant,
        Some(ColorValue::Literal([1.0, 0.5, 0.0, 1.0]))
    );
}

#[test]
fn surface_generated_slots_preserve_the_later_pass_indices() {
    let shader = ShaderLab::parse(
        r#"Shader "S" { SubShader {
CGPROGRAM
#pragma surface surf Lambert addshadow
ENDCG
Pass { Name "TAIL" Tags { "LightMode"="Always" } }
} }"#,
    )
    .unwrap();
    assert_eq!(
        shader
            .passes
            .iter()
            .map(|p| p.name.as_str())
            .collect::<Vec<_>>(),
        [
            "FORWARD",
            "FORWARD",
            "DEFERRED",
            "ShadowCaster",
            "Meta",
            "TAIL"
        ]
    );
    assert_eq!(shader.forward_passes(), [0, 5]);
    assert!(!shader.passes[0].unsupported_surface_pass());
    assert!(!shader.passes[1].unsupported_surface_pass());
    assert!(!shader.passes[2].unsupported_surface_pass()); // DEFERRED
    assert!(!shader.passes[3].unsupported_surface_pass()); // ShadowCaster
    assert!(!shader.passes[4].unsupported_surface_pass()); // Meta
    assert!(!shader.passes[5].unsupported_surface_pass());
    assert_eq!(shader.tagged_pass("ShadowCaster"), Some(3));
    assert_eq!(shader.tagged_pass("Deferred"), Some(2));
    assert_eq!(shader.tagged_pass("Meta"), Some(4));
    let later = ShaderLab::parse(
        r#"Shader "S" { SubShader {
CGPROGRAM
#pragma surface surf Lambert
ENDCG
Pass { Name "CUSTOM" Tags { "LightMode"="Deferred" } }
} }"#,
    )
    .unwrap();
    assert_eq!(later.tagged_pass("Deferred"), Some(2));
    let shader = ShaderLab::parse(
        r#"Shader "S" { SubShader {
CGPROGRAM
#pragma surface surf Lambert exclude_path:forward nometa
ENDCG
Pass { Name "TAIL" }
} }"#,
    )
    .unwrap();
    assert_eq!(
        shader
            .passes
            .iter()
            .map(|p| p.name.as_str())
            .collect::<Vec<_>>(),
        ["DEFERRED", "TAIL"]
    );
    assert_eq!(shader.forward_passes(), [1]);
}

#[test]
fn passes_subshaders_and_surface_shaders() {
    let s = ShaderLab::parse(
        r#"Shader "Outline" {
        SubShader {
            Tags { "RenderPipeline"="UniversalPipeline" }
            Pass { Name "URP" }
        }
        SubShader {
            Cull Off ZWrite Off Blend One OneMinusSrcAlpha
            Pass { Name "Outline" Blend SrcAlpha One }
            Pass { Name "Normal" }
            Pass { Name "Caster" Tags { "LightMode"="ShadowCaster" } }
        }}"#,
    )
    .unwrap();
    // The URP SubShader is skipped; both drawing passes draw, in order.
    assert_eq!(s.passes.len(), 3);
    assert_eq!(s.forward_passes(), vec![0, 1]);
    assert_eq!(
        s.passes[0].states.blend.as_ref().unwrap()[1],
        Value::Word("One".into())
    );
    assert_eq!(
        s.passes[1].states.blend.as_ref().unwrap()[1],
        Value::Word("OneMinusSrcAlpha".into())
    );
    let surface = ShaderLab::parse(
        "Shader \"S\" { SubShader { Tags { \"Queue\"=\"Transparent\" }\nCGPROGRAM\n#pragma surface surf Lambert alpha:fade\nENDCG\n} }",
    )
    .unwrap();
    assert_eq!(surface.forward_passes(), vec![0]);
    let pass = &surface.passes[0];
    assert!(pass.program.as_ref().unwrap().surface);
    assert_eq!(pass.light_mode(), LightMode::ForwardBase);
    assert_eq!(
        pass.states.blend,
        Some(vec![
            Value::Word("SrcAlpha".into()),
            Value::Word("OneMinusSrcAlpha".into())
        ])
    );
    assert_eq!(pass.states.zwrite, Some(Value::Word("Off".into())));
    // Vertex-lit passes draw only without forward ones.
    let vertex_lit = ShaderLab::parse(
        r#"Shader "V" { SubShader {
            Pass { Tags { "LightMode"="Vertex" } }
            Pass { Tags { "LightMode"="VertexLM" } }
        } }"#,
    )
    .unwrap();
    assert_eq!(vertex_lit.forward_passes(), vec![0]);
}

#[test]
fn a_use_pass_of_a_pass_the_device_does_not_run_goes_with_it() {
    let dir = std::env::temp_dir().join(format!("unbound-usepass-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    // The tests run for the OS's default device (OpenGL Core on Linux, Metal on macOS).
    let renderer = unbound_graphics::current_device().pragma_renderer();
    std::fs::write(
        dir.join("Source.shader"),
        format!(
            "Shader \"Tests/Source\" {{ SubShader {{ Pass {{ Name \"KEPT\" Tags {{ \"LightMode\"=\"CustomKept\" }} }} \
             Pass {{ Name \"GONE\" Tags {{ \"LightMode\"=\"CustomGone\" }} HLSLPROGRAM\n#pragma exclude_renderers {renderer}\nENDHLSL }} }} }}"
        ),
    )
    .unwrap();
    std::fs::write(
        dir.join("User.shader"),
        "Shader \"Tests/User\" { SubShader { UsePass \"Tests/Source/KEPT\" UsePass \"Tests/Source/GONE\" } }",
    )
    .unwrap();
    let mut index = ShaderIndex::scan(std::slice::from_ref(&dir));
    let names: Vec<String> = index
        .get("Tests/User")
        .unwrap()
        .passes
        .iter()
        .map(|p| p.name.clone())
        .collect();
    std::fs::remove_dir_all(&dir).ok();
    assert_eq!(names, ["KEPT"]);

    // On Unity 6000.0, a runnable UsePass importing a pass with the same built-in LightMode as
    // a device-excluded pass in the same SubShader is also dropped.
    let dir2 = std::env::temp_dir().join(format!("unbound-usepass-sibling-{}", std::process::id()));
    std::fs::create_dir_all(&dir2).unwrap();
    std::fs::write(
        dir2.join("Donor.shader"),
        "Shader \"Tests/Donor\" { \
         SubShader { Pass { Name \"UNRELATED\" Tags { \"LightMode\"=\"CustomOther\" } } } \
         SubShader { Pass { Name \"PB\" Tags { \"LightMode\"=\"PrepassBase\" } } } }",
    )
    .unwrap();
    std::fs::write(
        dir2.join("Mixed.shader"),
        format!(
            "Shader \"Tests/MixedUp\" {{ SubShader {{ \
             Pass {{ Name \"DropPB\" Tags {{ \"LightMode\"=\"PrepassBase\" }} HLSLPROGRAM\n#pragma exclude_renderers {renderer}\nENDHLSL }} \
             UsePass \"Tests/Donor/PB\" \
             Pass {{ Name \"KeepPF\" Tags {{ \"LightMode\"=\"PrepassFinal\" }} }} }} }}"
        ),
    )
    .unwrap();
    std::fs::write(
        dir2.join("DirectUse.shader"),
        "Shader \"Tests/DirectUse\" { SubShader { UsePass \"Tests/Donor/PB\" } }",
    )
    .unwrap();
    let mut idx_meas = ShaderIndex::scan(std::slice::from_ref(&dir2));
    let meas_names: Vec<String> = idx_meas
        .get("Tests/MixedUp")
        .unwrap()
        .passes
        .iter()
        .map(|p| p.name.clone())
        .collect();
    let direct_names: Vec<String> = idx_meas
        .get("Tests/DirectUse")
        .unwrap()
        .passes
        .iter()
        .map(|p| p.name.clone())
        .collect();
    let mut idx_unm = ShaderIndex::scan_for(std::slice::from_ref(&dir2), None);
    let unm_names: Vec<String> = idx_unm
        .get("Tests/MixedUp")
        .unwrap()
        .passes
        .iter()
        .map(|p| p.name.clone())
        .collect();
    std::fs::remove_dir_all(&dir2).ok();
    assert_eq!(meas_names, ["KeepPF"]);
    assert_eq!(direct_names, ["PB"]);
    // Unmeasured release preserves the pre-P024 selected-SubShader-only UsePass lookup
    // (Donor SubShader 0 lacks PB, leaving the UsePass placeholder unresolved with empty name).
    assert_eq!(unm_names, ["", "KeepPF"]);

    // Duplicate matching passes in one SubShader are all imported in declaration order, and a
    // chained UsePass in SubShader 0 takes precedence over a direct pass in SubShader 1.
    let dir3 = std::env::temp_dir().join(format!("unbound-usepass-order-{}", std::process::id()));
    std::fs::create_dir_all(&dir3).unwrap();
    std::fs::write(
        dir3.join("DupDonor.shader"),
        "Shader \"Tests/DupDonor\" { SubShader { \
         Pass { Name \"DUP\" Tags { \"LightMode\"=\"First\" } } \
         Pass { Name \"DUP\" Tags { \"LightMode\"=\"Second\" } } } }",
    )
    .unwrap();
    std::fs::write(
        dir3.join("DupUser.shader"),
        "Shader \"Tests/DupUser\" { SubShader { UsePass \"Tests/DupDonor/DUP\" } }",
    )
    .unwrap();
    std::fs::write(
        dir3.join("Leaf.shader"),
        "Shader \"Tests/ChainLeaf\" { SubShader { Pass { Name \"CH\" Tags { \"LightMode\"=\"FromLeaf\" } } } }",
    )
    .unwrap();
    std::fs::write(
        dir3.join("Mid.shader"),
        "Shader \"Tests/ChainMid\" { \
         SubShader { UsePass \"Tests/ChainLeaf/CH\" } \
         SubShader { Pass { Name \"CH\" Tags { \"LightMode\"=\"FromSub1\" } } } }",
    )
    .unwrap();
    std::fs::write(
        dir3.join("Top.shader"),
        "Shader \"Tests/ChainTop\" { SubShader { UsePass \"Tests/ChainMid/CH\" } }",
    )
    .unwrap();
    let mut idx3 = ShaderIndex::scan(std::slice::from_ref(&dir3));
    let dup_modes: Vec<Option<String>> = idx3
        .get("Tests/DupUser")
        .unwrap()
        .passes
        .iter()
        .map(|p| p.states.tags.get("LightMode").cloned())
        .collect();
    let chain_modes: Vec<Option<String>> = idx3
        .get("Tests/ChainTop")
        .unwrap()
        .passes
        .iter()
        .map(|p| p.states.tags.get("LightMode").cloned())
        .collect();
    std::fs::remove_dir_all(&dir3).ok();
    assert_eq!(dup_modes, [Some("First".into()), Some("Second".into())]);
    assert_eq!(chain_modes, [Some("FromLeaf".into())]);

    // Mixed LightMode duplicates: when a UsePass imports two same-named passes and only one
    // shares an excluded built-in LightMode, the renderer drops only the excluded sibling so
    // pass indices match declarations; unmeasured releases keep the pre-P024 single-pass path.
    let dir4 =
        std::env::temp_dir().join(format!("unbound-usepass-mixed-dup-{}", std::process::id()));
    std::fs::create_dir_all(&dir4).unwrap();
    std::fs::write(
        dir4.join("MixedDupDonor.shader"),
        "Shader \"Tests/MixedDupDonor\" { SubShader { \
         Pass { Name \"MIX\" Tags { \"LightMode\"=\"PrepassBase\" } } \
         Pass { Name \"MIX\" Tags { \"LightMode\"=\"CustomKeep\" } } } }",
    )
    .unwrap();
    std::fs::write(
        dir4.join("MixedDupUser.shader"),
        format!(
            "Shader \"Tests/MixedDupUser\" {{ SubShader {{ \
             Pass {{ Name \"DropPB\" Tags {{ \"LightMode\"=\"PrepassBase\" }} HLSLPROGRAM\n#pragma exclude_renderers {renderer}\nENDHLSL }} \
             UsePass \"Tests/MixedDupDonor/MIX\" }} }}"
        ),
    )
    .unwrap();
    let mut idx4_meas = ShaderIndex::scan(std::slice::from_ref(&dir4));
    let mixed_dup_modes: Vec<Option<String>> = idx4_meas
        .get("Tests/MixedDupUser")
        .unwrap()
        .passes
        .iter()
        .map(|p| p.states.tags.get("LightMode").cloned())
        .collect();
    let mut idx4_unm = ShaderIndex::scan_for(std::slice::from_ref(&dir4), None);
    let unm_dup_modes: Vec<Option<String>> = idx4_unm
        .get("Tests/MixedDupUser")
        .unwrap()
        .passes
        .iter()
        .map(|p| p.states.tags.get("LightMode").cloned())
        .collect();
    std::fs::remove_dir_all(&dir4).ok();
    assert_eq!(mixed_dup_modes, [Some("CustomKeep".into())]);
    assert_eq!(unm_dup_modes, [Some("PrepassBase".into())]);
}

/// Every shader of a real project parses: `UNBOUND_TEST_PROJECT=<unity project> cargo test`.
#[test]
fn parses_project_shaders() {
    let Some(root) = std::env::var_os("UNBOUND_TEST_PROJECT") else {
        return;
    };
    let root = PathBuf::from(root);
    let mut index = ShaderIndex::scan(&[root.join("Assets"), root.join("Packages")]);
    let names: Vec<String> = index.files.keys().cloned().collect();
    assert!(!names.is_empty());
    for name in names {
        let lab = index
            .get(&name)
            .unwrap_or_else(|| panic!("{name} does not parse"));
        eprintln!("{name}: passes {:?}", lab.forward_passes());
    }
}

#[test]
fn fog_mode_metadata_inherits_and_pass_modes_override_it() {
    let s = ShaderLab::parse(
        r#"Shader "Tests/FogMetadata" {
        Category { Fog { Mode Off } SubShader {
            Pass { Color (1,1,1,1) }
            Pass { Fog { Mode Global } Color (1,1,1,1) }
        } }
    }"#,
    )
    .unwrap();
    assert_eq!(s.passes[0].states.fog_mode, Some(Value::Word("Off".into())));
    assert_eq!(
        s.passes[1].states.fog_mode,
        Some(Value::Word("Global".into()))
    );
    assert_eq!(
        s.passes[0].states.fixed_function().fog_mode,
        FixedFogMode::Off
    );
    assert_eq!(
        s.passes[1].states.fixed_function().fog_mode,
        FixedFogMode::Global
    );
    assert_ne!(
        s.passes[0].states.fixed_function(),
        s.passes[1].states.fixed_function()
    );

    let unrecognized = ShaderLab::parse(
        r#"Shader "Tests/FogUnrecognized" {
        SubShader {
            Pass { Fog { Mode Bogus } Color (1,1,1,1) }
            Pass { Fog { Mode [_FogProp] } Color (1,1,1,1) }
        }
    }"#,
    )
    .unwrap();
    assert_eq!(unrecognized.passes[0].states.fixed_fog_mode(), None);
    assert_eq!(unrecognized.passes[1].states.fixed_fog_mode(), None);
}

#[test]
fn subshader_with_geometry_stage_runs_on_glcore_vulkan_and_falls_back_on_metal() {
    let multi_src = r#"Shader "Tests/GeomMulti" {
            SubShader {
                Tags { "RenderType"="Geom" }
                Pass {
                    Name "GeomPass"
                    HLSLPROGRAM
                    #pragma vertex v
                    #pragma geometry g
                    #pragma fragment f
                    ENDHLSL
                }
            }
            SubShader {
                Tags { "RenderType"="Fallback" }
                Pass {
                    Name "FallbackPass"
                    HLSLPROGRAM
                    #pragma vertex v
                    #pragma fragment f
                    ENDHLSL
                }
            }
        }"#;
    // OpenGL Core and Vulkan run geometry stages directly and select SubShader 0.
    for renderer in ["glcore", "vulkan"] {
        let multi = ShaderLab::parse_file_for(multi_src, Path::new(""), renderer).unwrap();
        assert!(multi.has_subshader);
        assert_eq!(multi.passes.len(), 1);
        assert_eq!(multi.passes[0].name, "GeomPass");
        assert!(!multi.subshaders[0].uses_unsupported_stage());
    }
    // Metal does not run geometry stages: prefers the vertex/fragment fallback SubShader.
    let multi_metal = ShaderLab::parse_file_for(multi_src, Path::new(""), "metal").unwrap();
    assert!(multi_metal.has_subshader);
    assert_eq!(multi_metal.passes.len(), 1);
    assert_eq!(multi_metal.passes[0].name, "FallbackPass");
    assert!(multi_metal.subshaders[0].uses_unsupported_stage());
    assert!(!multi_metal.subshaders[1].uses_unsupported_stage());

    // Single-SubShader on Metal with a working sibling pass + a geometry pass (and Fallback "Diffuse"):
    // must keep the SubShader selected so Pass 0 still renders and Pass 1 fails loudly at
    // compile time instead of silently following Fallback "Diffuse".
    let single = ShaderLab::parse_file_for(
        r#"Shader "Tests/GeomSingle" {
            SubShader {
                Pass {
                    Name "WorkingPass"
                    HLSLPROGRAM
                    #pragma vertex v
                    #pragma fragment f
                    ENDHLSL
                }
                Pass {
                    Name "GeomPass"
                    HLSLPROGRAM
                    #pragma vertex v
                    #pragma geometry g
                    #pragma fragment f
                    ENDHLSL
                }
            }
            Fallback "Diffuse"
        }"#,
        Path::new(""),
        "metal",
    )
    .unwrap();
    assert!(single.has_subshader);
    assert_eq!(single.passes.len(), 2);
    assert_eq!(single.passes[0].name, "WorkingPass");
    assert_eq!(single.passes[1].name, "GeomPass");
}

/// A SubShader passed over for its stage where the Editor's device would draw it is named:
/// Linux OpenGL Core and Vulkan run geometry and tessellation directly (no substitution),
/// while Metal still substitutes and reports unmeasured picks.
#[test]
fn a_subshader_passed_over_for_its_stage_is_a_substitution() {
    use unbound_graphics::GraphicsDevice::{Metal, OpenGLCore, Vulkan};
    let source = |stage: &str| {
        format!(
            "Shader \"Tests/Stage\" {{ \
             SubShader {{ Tags {{ \"RenderPipeline\"=\"UniversalPipeline\" }} \
               Pass {{ Name \"A\" HLSLPROGRAM\n#pragma vertex v\n#pragma {stage} s\n#pragma fragment f\nENDHLSL }} }} \
             SubShader {{ Tags {{ \"RenderPipeline\"=\"UniversalPipeline\" }} \
               Pass {{ Name \"B\" HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL }} }} \
             SubShader {{ Pass {{ Name \"C\" HLSLPROGRAM\n#pragma vertex v\n#pragma {stage} s\n#pragma fragment f\nENDHLSL }} }} \
             Fallback \"Diffuse\" }}"
        )
    };
    let urp = "UniversalPipeline";
    let none = Selection::default();
    // OpenGL Core and Vulkan run SubShader 0 directly: no substitution.
    for device in [OpenGLCore, Vulkan] {
        for stage in ["geometry", "hull"] {
            let lab =
                ShaderLab::parse_file_for(&source(stage), Path::new(""), device.pragma_renderer())
                    .unwrap();
            assert_eq!(lab.substitution(urp, &none, device), None);
            assert_eq!(lab.substitution("", &none, device), None);
        }
    }
    // On Metal, geometry and hull/domain stages are not run by Unbound's renderer:
    // whether the macOS Editor draws them or passes over them is unmeasured.
    let geometry = ShaderLab::parse_file_for(&source("geometry"), Path::new(""), "metal").unwrap();
    let hull = ShaderLab::parse_file_for(&source("hull"), Path::new(""), "metal").unwrap();
    for (lab, stage) in [
        (&geometry, ProgramStage::Geometry),
        (&hull, ProgramStage::Hull),
    ] {
        let s = lab.substitution(urp, &none, Metal).unwrap();
        assert_eq!(
            s,
            Substitution {
                drawn: Some(1),
                editor: Some(0),
                passed_over: Some(Some(1)),
                subshader: 0,
                stage,
            }
        );
        assert!(s.unmeasured());
    }
    // Under the built-in pipeline only SubShader 2 matches: on Metal the Editor may pass over it
    // and take the Fallback (not measured).
    assert_eq!(
        geometry.substitution("", &none, Metal),
        Some(Substitution {
            drawn: Some(2),
            editor: Some(2),
            passed_over: Some(None),
            subshader: 2,
            stage: ProgramStage::Geometry,
        })
    );
    // A device without the stage: the Editor passes over SubShader 0 and draws 1 as the
    // renderer does; where SubShader 2 is the only match it takes the Fallback.
    let without = |stage: ProgramStage| Some(stage != ProgramStage::Geometry);
    assert_eq!(geometry.substitution_with(urp, &none, &without), None);
    assert_eq!(
        geometry.substitution_with("", &none, &without),
        Some(Substitution {
            drawn: Some(2),
            editor: None,
            passed_over: None,
            subshader: 2,
            stage: ProgramStage::Geometry,
        })
    );
    assert_eq!(
        hull.substitution_with(urp, &none, &without)
            .map(|s| s.editor),
        Some(Some(0))
    );
    let metal =
        geometry
            .substitution("", &none, Metal)
            .unwrap()
            .message(&geometry.name, Some(""), Metal);
    assert_eq!(
        metal,
        "shader `Tests/Stage` under the built-in render pipeline: SubShader 2 has a geometry \
         stage (`#pragma geometry`), which Unbound's renderer does not run; Unbound draws \
         SubShader 2 where it is not measured whether the Unity Editor on Metal draws \
         SubShader 2 or passes over it and draws its Fallback (the error shader without one)"
    );
    // A replacement tag no SubShader has: neither draws any.
    let tagged = Selection::parse("X|tag=RenderType=Nope").1;
    assert_eq!(geometry.substitution(urp, &tagged, Metal), None);

    // Warned once per process.
    let unique = format!("{metal} (test {:?})", std::thread::current().id());
    assert!(first_substitution_warning(&unique));
    assert!(!first_substitution_warning(&unique));
}

/// Loading a substituted shader warns once on Metal (and selects SubShader 0 without warning
/// on OpenGL Core / Vulkan).
#[test]
fn loading_a_substituted_shader_warns_once() {
    #[derive(Clone, Default)]
    struct Captured(std::sync::Arc<std::sync::Mutex<Vec<u8>>>);
    impl std::io::Write for Captured {
        fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
            self.0.lock().unwrap().extend_from_slice(bytes);
            Ok(bytes.len())
        }
        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }
    let dir = std::env::temp_dir().join(format!(
        "unbound-substitution-warning-{}-{:?}",
        std::process::id(),
        std::thread::current().id()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    std::fs::write(
        dir.join("Warned.shader"),
        "Shader \"Tests/WarnedOnce\" { \
         SubShader { Tags { \"RenderPipeline\"=\"UniversalPipeline\" } \
           Pass { Name \"Geom\" HLSLPROGRAM\n#pragma vertex v\n#pragma geometry g\n#pragma fragment f\nENDHLSL } } \
         SubShader { Pass { Name \"Fallback\" HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } } }",
    )
    .unwrap();
    let captured = Captured::default();
    let writer = captured.clone();
    let subscriber = tracing_subscriber::fmt()
        .with_writer(move || writer.clone())
        .with_ansi(false)
        .finish();
    let device = unbound_graphics::current_device();
    let mut selected_pass = String::new();
    tracing::subscriber::with_default(subscriber, || {
        let mut index = ShaderIndex::scan(std::slice::from_ref(&dir));
        // The built-in pipeline: SubShader 1 is the only match, nothing to warn.
        assert!(index.get("Tests/WarnedOnce").is_some());
        index.set_pipeline("UniversalPipeline");
        let lab = index.get("Tests/WarnedOnce").unwrap();
        assert_eq!(lab.passes.len(), 1);
        selected_pass = lab.passes[0].name.clone();
        assert!(index.get("Tests/WarnedOnce|lod=900").is_some());
        index.set_pipeline("");
        index.set_pipeline("UniversalPipeline");
        assert!(index.get("Tests/WarnedOnce").is_some());
    });
    std::fs::remove_dir_all(&dir).ok();
    let text = String::from_utf8(captured.0.lock().unwrap().clone()).unwrap();
    let warned: Vec<&str> = text
        .lines()
        .filter(|l| l.contains("Tests/WarnedOnce"))
        .collect();
    if device == unbound_graphics::GraphicsDevice::Metal {
        assert_eq!(selected_pass, "Fallback");
        assert_eq!(warned.len(), 1, "{text}");
        assert!(warned[0].contains("WARN"), "{text}");
        assert!(
            warned[0].contains(
                "shader `Tests/WarnedOnce` under render pipeline `UniversalPipeline`: SubShader 0 \
                 has a geometry stage (`#pragma geometry`), which Unbound's renderer does not run; \
                 Unbound draws SubShader 1 where it is not measured whether the Unity Editor on Metal \
                 draws SubShader 0 or passes over it and draws SubShader 1"
            ),
            "{text}"
        );
    } else {
        assert_eq!(selected_pass, "Geom");
        assert!(warned.is_empty(), "{text}");
    }
}

/// The doctor's list: each substituted shader of an index once per pipeline (empty on
/// OpenGL Core and Vulkan where geometry/tessellation run; listed on Metal).
#[test]
fn the_index_lists_substitutions() {
    let dir = std::env::temp_dir().join(format!(
        "unbound-substitutions-{}-{:?}",
        std::process::id(),
        std::thread::current().id()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    std::fs::write(
        dir.join("Stage.shader"),
        "Shader \"Tests/Listed\" { \
         SubShader { Tags { \"RenderPipeline\"=\"universalpipeline\" } \
           Pass { HLSLPROGRAM\n#pragma vertex v\n#pragma domain d\n#pragma fragment f\nENDHLSL } } \
         SubShader { Pass { HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } } }",
    )
    .unwrap();
    std::fs::write(
        dir.join("Untagged.shader"),
        "Shader \"Tests/Untagged\" { \
         SubShader { Pass { HLSLPROGRAM\n#pragma vertex v\n#pragma geometry g\n#pragma fragment f\nENDHLSL } } \
         SubShader { Pass { HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } } }",
    )
    .unwrap();
    std::fs::write(
        dir.join("Plain.shader"),
        "Shader \"Tests/Plain\" { SubShader { Pass { HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } }",
    )
    .unwrap();
    let index = ShaderIndex::scan(std::slice::from_ref(&dir));
    assert!(
        index
            .substitutions(unbound_graphics::GraphicsDevice::OpenGLCore)
            .is_empty()
    );
    assert!(
        index
            .substitutions(unbound_graphics::GraphicsDevice::Vulkan)
            .is_empty()
    );
    let listed: Vec<String> = index
        .substitutions(unbound_graphics::GraphicsDevice::Metal)
        .into_iter()
        .map(|(message, unmeasured)| {
            assert!(unmeasured);
            message
        })
        .collect();
    std::fs::remove_dir_all(&dir).ok();
    assert_eq!(
        listed,
        [
            "shader `Tests/Listed` under render pipeline `UniversalPipeline`: SubShader 0 has \
             a domain stage (`#pragma domain`), which Unbound's renderer does not run; \
             Unbound draws SubShader 1 where it is not measured whether the Unity Editor on Metal \
             draws SubShader 0 or passes over it and draws SubShader 1",
            "shader `Tests/Untagged` under every render pipeline: SubShader 0 has a geometry \
             stage (`#pragma geometry`), which Unbound's renderer does not run; Unbound draws \
             SubShader 1 where it is not measured whether the Unity Editor on Metal draws \
             SubShader 0 or passes over it and draws SubShader 1",
        ]
    );
}

#[test]
fn syntax_errors_reports_unknown_directive_and_accepts_valid_shaderlab() {
    let valid = r#"Shader "Tests/Valid"
{
Properties { _Color ("Color", Color) = (1,1,1,1) }
SubShader
{
    Tags { "RenderType"="Opaque" }
    LOD 100
    Cull Off
    Blend SrcAlpha OneMinusSrcAlpha
    Pass
    {
        Name "Forward"
        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        ENDCG
    }
}
Fallback "Diffuse"
CustomEditor "MyEditor"
}"#;
    assert!(ShaderLab::syntax_errors(valid).is_empty());

    let broken = "Shader \"Tests/Broken\"\n{\n    SubShader\n    {\n        InvalidDirectiveXYZ 123\n        Pass { Color (1,0,0,1) }\n    }\n}\n";
    let errs = ShaderLab::syntax_errors(broken);
    assert_eq!(errs.len(), 1);
    assert_eq!(errs[0].0, 5);
    assert!(errs[0].1.contains("InvalidDirectiveXYZ"));

    let unclosed = "Shader \"Tests/Unclosed\" {\n    SubShader {\n        Pass {\n            CGPROGRAM\n            void v() {}\n";
    let errs = ShaderLab::syntax_errors(unclosed);
    assert_eq!(errs.len(), 1);
    assert_eq!(errs[0].0, 4);

    let missing_brace =
        "Shader \"Tests/MissingBrace\" {\n    SubShader {\n        Tags foo\n    }\n}\n";
    let errs = ShaderLab::syntax_errors(missing_brace);
    assert_eq!(errs.len(), 1);
    assert_eq!(errs[0].0, 3);
    assert!(errs[0].1.contains("expected '{'"));

    let missing_props_brace = "Shader \"Tests/MissingProps\" {\n    Properties\n}\n";
    let errs = ShaderLab::syntax_errors(missing_props_brace);
    assert_eq!(errs.len(), 1);
    assert!(errs[0].1.contains("expected '{'"));

    let multiline = "Shader \"Tests/Multiline\" {\n    SubShader {\n        Blend SrcAlpha\n            OneMinusSrcAlpha\n        Pass {\n            Color (\n                1, 0, 0, 1\n            )\n        }\n    }\n}\n";
    assert!(ShaderLab::syntax_errors(multiline).is_empty());

    let case_insensitive_top = "Shader \"Tests/CaseInsensitiveTop\" {\n    SubShader { Pass { Color (1,1,1,1) } }\n    dependency \"BaseMapShader\" = \"Hidden/Base\"\n    customeditorforrenderpipeline \"MyEditor\" \"MyPipeline\"\n}\n";
    assert!(ShaderLab::syntax_errors(case_insensitive_top).is_empty());

    let trailing_junk = "Shader \"Tests/Junk\" {\n    SubShader {\n        Cull Off\n        BogusNextLine\n    }\n}\n";
    let errs = ShaderLab::syntax_errors(trailing_junk);
    assert_eq!(errs.len(), 1);
    assert_eq!(errs[0].0, 4);
    assert!(errs[0].1.contains("BogusNextLine"));
}

#[test]
fn block_and_line_comments_hide_program_blocks_and_strings_keep_keywords() {
    let source = r#"Shader "Tests/CommentedPass" {
CGINCLUDE
float sharedVal() { return 1.0; }
ENDCG
SubShader {
    // CGPROGRAM
    /* CGPROGRAM
       #pragma vertex bogus
       ENDCG */
    Pass {
        Name "CGPROGRAM"
        // /* not a block comment
        /* // */ CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
        half4 frag() : SV_Target { return sharedVal(); }
        ENDCG
    }
    /*Pass {
        Name "ShadowCaster"
        Tags { "LightMode" = "ShadowCaster" }
        CGPROGRAM
        #pragma vertex vertShadowCaster
        #pragma fragment fragShadowCaster
        float4 vertShadowCaster(float4 p : POSITION) : SV_POSITION { return p; }
        half4 fragShadowCaster() : SV_Target { return 1; }
        ENDCG
    }*/
}
}"#;
    assert!(ShaderLab::syntax_errors(source).is_empty());
    let lab = ShaderLab::parse(source).unwrap();
    assert!(lab.has_subshader);
    assert_eq!(lab.subshaders.len(), 1);
    assert!(!lab.subshaders[0].unsupported);
    assert_eq!(lab.passes.len(), 1);
    assert_eq!(lab.passes[0].name, "CGPROGRAM");
    let prog = lab.passes[0].program.as_ref().unwrap();
    assert!(!prog.surface);
    assert!(prog.code.contains("float sharedVal()"));
    assert!(prog.code.contains("#pragma vertex vert"));
    assert!(!prog.code.contains("vertShadowCaster"));
}

#[test]
fn subshader_program_without_surface_pragma_does_not_panic_and_reports_error() {
    let no_surface = r#"Shader "Tests/SubNoSurface" {
SubShader {
    CGPROGRAM
    #pragma vertex vert
    #pragma fragment frag
    float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
    half4 frag() : SV_Target { return 1; }
    ENDCG
}
}"#;
    let lab = ShaderLab::parse(no_surface).unwrap();
    assert!(!lab.has_subshader);
    assert!(lab.passes.is_empty());
    assert!(lab.subshaders[0].unsupported);
    let errs = ShaderLab::syntax_errors(no_surface);
    assert_eq!(errs.len(), 1);
    assert!(errs[0].1.contains("#pragma surface"));

    // A commented-out `#pragma surface` in a SubShader block is also not a surface shader.
    let commented_surface = r#"Shader "Tests/CommentedSurface" {
SubShader {
    Pass {
        Name "P0"
        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
        half4 frag() : SV_Target { return 1; }
        ENDCG
    }
    CGPROGRAM
    /* #pragma surface surf Standard */
    // #pragma surface surf Lambert
    #pragma vertex vert
    ENDCG
}
}"#;
    let lab = ShaderLab::parse(commented_surface).unwrap();
    assert!(!lab.has_subshader);
    assert!(lab.passes.is_empty());
    assert!(lab.subshaders[0].unsupported);
    assert!(!ShaderLab::syntax_errors(commented_surface).is_empty());

    // Valid surface shader with a commented-out earlier `#pragma surface` still generates passes.
    let live_surface = r#"Shader "Tests/LiveSurface" {
SubShader {
    CGPROGRAM
    //#pragma surface surf Standard alpha:fade
    #pragma surface surf Lambert noforwardadd // trailing comment
    void surf() {}
    ENDCG
}
}"#;
    assert!(ShaderLab::syntax_errors(live_surface).is_empty());
    let lab = ShaderLab::parse(live_surface).unwrap();
    assert!(lab.has_subshader);
    assert!(!lab.subshaders[0].unsupported);
    assert!(
        lab.passes
            .iter()
            .all(|p| p.states.tags.get("LightMode").map(String::as_str) != Some("ForwardAdd"))
    );
}

#[test]
fn path_of_and_clone_with_extra_roots_match_get_without_parsing() {
    let dir = std::env::temp_dir().join(format!(
        "unbound-shaderindex-pathof-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    let proj = dir.join("proj");
    let generated = generated_shaders_in(&dir.join("UnboundData"));
    let extra = dir.join("extra");
    std::fs::create_dir_all(&proj).unwrap();
    std::fs::create_dir_all(&generated).unwrap();
    std::fs::create_dir_all(&extra).unwrap();

    let proj_shared = proj.join("Shared.shader");
    let extra_shared = extra.join("Shared.shader");
    let extra_legacy = extra.join("VertexLit.shader");
    let extra_shadowed = extra.join("Shadowed.shader");
    std::fs::write(
        &proj_shared,
        "Shader \"Custom/Shared\" { SubShader { Pass {} } }\n",
    )
    .unwrap();
    std::fs::write(
        &extra_shared,
        "Shader \"Custom/Shared\" { SubShader { Pass {} } }\n",
    )
    .unwrap();
    std::fs::write(
        &extra_legacy,
        "Shader \"Legacy Shaders/VertexLit\" { SubShader { Pass {} } }\n",
    )
    .unwrap();
    std::fs::write(
        &extra_shadowed,
        "Shader \"Custom/Shadowed\" { SubShader { Pass {} } }\n",
    )
    .unwrap();

    let mut base = ShaderIndex::scan_with(
        &[proj.clone(), generated.clone()],
        Some(SelectionRules::Unity6000_0),
        Some(test_unbound_dir),
    );
    assert_eq!(base.live.len(), 1);
    // Simulate a newly written shader appearing in the live GeneratedShaders root after the
    // initial project scan, before `clone_scanned_with_extra_roots` adds lower-priority roots.
    let gen_shadowed = generated.join("Shadowed.shader");
    std::fs::write(
        &gen_shadowed,
        "Shader \"Custom/Shadowed#0123456789abcdef\" { SubShader { Pass {} } }\n",
    )
    .unwrap();
    for (_, seen) in &mut base.live {
        *seen = Some(std::time::SystemTime::UNIX_EPOCH);
    }
    let mut combined = base.clone_scanned_with_extra_roots(&[extra.clone()]);

    // Earlier project root and refreshed live GeneratedShaders root win over extra roots,
    // legacy fallback resolves, and nothing is parsed.
    assert_eq!(combined.path_of("Custom/Shared"), Some(&proj_shared));
    assert_eq!(combined.path_of("Custom/Shadowed"), Some(&gen_shadowed));
    assert_eq!(combined.path_of("VertexLit"), Some(&extra_legacy));
    assert_eq!(combined.path_of("Missing/Shader"), None);
    assert!(combined.parsed.is_empty());

    // `get()` resolves the exact same paths.
    assert_eq!(
        combined.get("Custom/Shared").map(|l| &l.path),
        Some(&proj_shared)
    );
    assert_eq!(
        combined.get("Custom/Shadowed").map(|l| &l.path),
        Some(&gen_shadowed)
    );
    assert_eq!(
        combined.get("VertexLit").map(|l| &l.path),
        Some(&extra_legacy)
    );

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn shader_name_fast_path_handles_comments_bom_and_fallback() {
    assert_eq!(
        shader_name("\u{feff}// lead comment\n/* block\ncomment */ Shader /* mid */ \"URP/Fast\" {\nSubShader { Pass { HLSLPROGRAM\nENDHLSL } }\n}").as_deref(),
        Some("URP/Fast")
    );
    assert_eq!(
        shader_name("CGINCLUDE\n// Shader \"Wrong\"\nENDCG\nShader \"AfterBlock\" {}").as_deref(),
        Some("AfterBlock")
    );
    assert_eq!(
        shader_name("shader \"Lower/Case\" {}").as_deref(),
        Some("Lower/Case")
    );
    assert_eq!(
        shader_name("SHADER \"Upper/Case\" {}").as_deref(),
        Some("Upper/Case")
    );
    assert_eq!(shader_name("/* only comment */"), None);
}

#[test]
fn lowercase_and_mixed_case_shaderlab_keywords_parse_and_index() {
    let source = r#"
        // leading comment
        shader "Custom/LowerCase" {
            properties {
                _Tint ("Tint", color) = (0.25, 0.5, 0.75, 1)
                _Scale ("Scale", float) = 0.5
            }
            subshader {
                tags { "Queue" = "Transparent" }
                pass {
                    name "MAIN"
                    material {
                        diffuse (0.1, 0.2, 0.3, 1)
                        ambient (0.4, 0.5, 0.6, 1)
                        specular (0.7, 0.8, 0.9, 1)
                        emission (0.2, 0.3, 0.4, 1)
                        shininess 0.5
                    }
                    bindchannels {
                        bind "vertex", vertex
                    }
                }
            }
            fallback "Custom/Fallback"
            customeditor "CustomInspector"
        }
    "#;
    let lab = ShaderLab::parse(source).expect("lowercase shader header must parse");
    assert_eq!(lab.name, "Custom/LowerCase");
    assert_eq!(lab.fallback.as_deref(), Some("Custom/Fallback"));
    assert_eq!(lab.properties.len(), 2);
    assert!(lab.colors.contains("_Tint"));
    assert_eq!(lab.passes.len(), 1);
    assert_eq!(lab.passes[0].name, "MAIN");
    assert_eq!(
        lab.passes[0].states.tags.get("Queue").map(String::as_str),
        Some("Transparent")
    );
    let mat = lab.passes[0]
        .states
        .fixed
        .material
        .as_ref()
        .expect("lowercase Material block must parse");
    assert!(mat.diffuse.is_some());
    assert!(mat.ambient.is_some());
    assert!(mat.specular.is_some());
    assert!(mat.emission.is_some());
    assert!(mat.shininess.is_some());
    assert_eq!(
        lab.passes[0].states.fixed.bindings.as_deref(),
        Some(&[("vertex".to_string(), "vertex".to_string())][..])
    );
    assert!(ShaderLab::syntax_errors(source).is_empty());

    // ShaderIndex scans and loads lowercase `shader "..."` files from disk.
    let dir = std::env::temp_dir().join(format!(
        "unbound-shaderlab-lower-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    let file = dir.join("Lower.shader");
    std::fs::write(&file, source).unwrap();
    let mut index = ShaderIndex::scan(&[dir.clone()]);
    assert_eq!(index.path_of("Custom/LowerCase"), Some(&file));
    assert_eq!(
        index.get("Custom/LowerCase").map(|l| l.name.as_str()),
        Some("Custom/LowerCase")
    );
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn subshader_states_apply_in_declaration_order_per_pass() {
    // Surface program followed by a state change and an explicit Pass (outline + fill pattern):
    // the state written after the first pass must apply only to subsequent passes.
    let outline = r#"
        Shader "Test/SequentialSubShaderState" {
            SubShader {
                Tags { "Queue" = "Transparent" }
                ZWrite Off
                Cull Front
                CGPROGRAM
                #pragma surface surf Lambert vertex:vert
                struct Input { float2 uv_MainTex; };
                void vert(inout appdata_full v) {}
                void surf(Input IN, inout SurfaceOutput o) { o.Albedo = 0; }
                ENDCG
                ZWrite On
                Cull Back
                Pass {
                    CGPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
                    fixed4 frag() : SV_Target { return 1; }
                    ENDCG
                }
            }
        }
    "#;
    let lab = ShaderLab::parse(outline).expect("outline shader must parse");
    assert!(
        lab.passes.len() >= 2,
        "surface shader + explicit pass must produce at least 2 passes, got {}",
        lab.passes.len()
    );
    let (last_pass, surface_passes) = lab.passes.split_last().unwrap();
    for pass in surface_passes {
        assert_eq!(pass.states.zwrite, Some(Value::Word("Off".into())));
        let expected_cull = if pass
            .states
            .tags
            .get("LightMode")
            .is_some_and(|m| m.eq_ignore_ascii_case("Meta"))
        {
            "Off"
        } else {
            "Front"
        };
        assert_eq!(pass.states.cull, Some(Value::Word(expected_cull.into())));
    }
    assert_eq!(last_pass.states.zwrite, Some(Value::Word("On".into())));
    assert_eq!(last_pass.states.cull, Some(Value::Word("Back".into())));

    // Two explicit passes with an intervening SubShader state change + a local pass override
    // that must not leak into a third pass.
    let multi = r#"
        Shader "Test/SequentialExplicitPasses" {
            SubShader {
                ZWrite Off
                Pass {
                    Cull Front
                    CGPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
                    fixed4 frag() : SV_Target { return 1; }
                    ENDCG
                }
                ZWrite On
                Pass {
                    CGPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
                    fixed4 frag() : SV_Target { return 1; }
                    ENDCG
                }
                Pass {
                    CGPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
                    fixed4 frag() : SV_Target { return 1; }
                    ENDCG
                }
            }
        }
    "#;
    let multi_lab = ShaderLab::parse(multi).expect("multi-pass shader must parse");
    assert_eq!(multi_lab.passes.len(), 3);
    assert_eq!(
        multi_lab.passes[0].states.zwrite,
        Some(Value::Word("Off".into()))
    );
    assert_eq!(
        multi_lab.passes[0].states.cull,
        Some(Value::Word("Front".into()))
    );
    assert_eq!(
        multi_lab.passes[1].states.zwrite,
        Some(Value::Word("On".into()))
    );
    assert_eq!(multi_lab.passes[1].states.cull, None);
    // Control: the third pass inherits ZWrite On set before pass 1.
    assert_eq!(
        multi_lab.passes[2].states.zwrite,
        Some(Value::Word("On".into()))
    );
}

#[test]
fn strip_shaderlab_preserves_utf8_and_pragma_after_line_comment_slash_star() {
    let src = r#"Shader "Custom/Тест — 日本語" {
            Properties {
                _Color ("Цвет — カラー", Color) = (1,1,1,1)
            }
            SubShader {
                Pass {
                    HLSLPROGRAM
                    // comment containing /* should not swallow following pragmas
                    #pragma vertex vert
                    #pragma fragment frag
                    float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                    float4 frag() : SV_Target { return 1; }
                    ENDHLSL
                }
            }
        }"#;
    let stripped = strip_shaderlab_for_bundle(src);
    assert!(stripped.contains("Custom/Тест — 日本語"));
    assert!(stripped.contains("Цвет — カラー"));
    assert!(stripped.contains("#pragma vertex vert"));
    assert!(stripped.contains("#pragma fragment frag"));
    let parsed =
        ShaderLab::parse_file(&stripped, Path::new("Utf8.shader")).expect("parse stripped");
    assert_eq!(parsed.name, "Custom/Тест — 日本語");
    assert_eq!(parsed.passes.len(), 1);
}

#[test]
fn surface_pass_states_match_unity_colormask_and_shadow_zwrite() {
    // alphatest:<prop> sets ColorMask RGB on both ForwardBase and ForwardAdd (even with keepalpha).
    let at = ShaderLab::parse(
        r#"Shader "S" { SubShader {
CGPROGRAM
#pragma surface surf Lambert alphatest:_MyCut keepalpha addshadow
ENDCG
} }"#,
    )
    .unwrap();
    assert_eq!(
        at.passes[0].states.color_mask,
        Some(Value::Word("RGB".into()))
    );
    assert_eq!(
        at.passes[1].states.color_mask,
        Some(Value::Word("RGB".into()))
    );
    assert_eq!(at.passes[3].name, "ShadowCaster");
    assert_eq!(at.passes[3].states.zwrite, Some(Value::Word("On".into())));
    assert_eq!(
        at.passes[3].states.ztest,
        Some(Value::Word("LEqual".into()))
    );
    assert!(!at.passes[3].unsupported_surface_pass());

    // alpha:fade sets ColorMask RGB on both ForwardBase and ForwardAdd.
    let fade = ShaderLab::parse(
        r#"Shader "S" { SubShader {
CGPROGRAM
#pragma surface surf Lambert alpha:fade
ENDCG
} }"#,
    )
    .unwrap();
    assert_eq!(
        fade.passes[0].states.color_mask,
        Some(Value::Word("RGB".into()))
    );
    assert_eq!(
        fade.passes[1].states.color_mask,
        Some(Value::Word("RGB".into()))
    );

    // Control: opaque keepalpha leaves ColorMask default (RGBA) on both ForwardBase and ForwardAdd.
    let ka = ShaderLab::parse(
        r#"Shader "S" { SubShader {
CGPROGRAM
#pragma surface surf Lambert keepalpha
ENDCG
} }"#,
    )
    .unwrap();
    assert_eq!(ka.passes[0].states.color_mask, None);
    assert_eq!(ka.passes[1].states.color_mask, None);

    // Control: generated ShadowCaster overrides SubShader-level ZWrite Off with ZWrite On.
    let zoff = ShaderLab::parse(
        r#"Shader "S" { SubShader {
ZWrite Off
CGPROGRAM
#pragma surface surf Lambert addshadow
ENDCG
} }"#,
    )
    .unwrap();
    assert_eq!(
        zoff.passes[0].states.zwrite,
        Some(Value::Word("Off".into()))
    );
    let sc = zoff
        .passes
        .iter()
        .find(|p| p.name == "ShadowCaster")
        .unwrap();
    assert_eq!(sc.states.zwrite, Some(Value::Word("On".into())));
    assert_eq!(sc.states.ztest, Some(Value::Word("LEqual".into())));
}

#[test]
fn shader_index_and_resolver_reload_pick_up_added_modified_and_deleted_shaders() {
    let dir = std::env::temp_dir().join(format!(
        "unbound-shaderlab-reload-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    std::fs::create_dir_all(&dir).unwrap();

    let mut resolver =
        crate::materials::Resolver::new(ShaderIndex::scan(std::slice::from_ref(&dir)));
    let before: serde_json::Value =
        serde_json::from_str(&resolver.describe("Tests/LiveReload")).unwrap();
    assert_eq!(before["found"], false);
    assert_eq!(before["known"], false);

    // Adding a .shader file and reloading resolves it immediately.
    let file = dir.join("Live.shader");
    std::fs::write(
        &file,
        r#"Shader "Tests/LiveReload" { SubShader { Tags { "Queue"="Transparent" } Pass { Name "LIVE_V1" } } }"#,
    )
    .unwrap();
    resolver.reload_shaders();
    let added: serde_json::Value =
        serde_json::from_str(&resolver.describe("Tests/LiveReload")).unwrap();
    assert_eq!(added["found"], true);
    assert_eq!(added["known"], true);
    assert_eq!(added["tags"]["Queue"], "Transparent");
    assert_eq!(added["passes"][0]["name"], "LIVE_V1");

    // Replacing the .shader file in place and reloading updates parsed passes.
    std::fs::write(
        &file,
        r#"Shader "Tests/LiveReload" { SubShader { Tags { "Queue"="Geometry" } Pass { Name "LIVE_V2" } } }"#,
    )
    .unwrap();
    resolver.reload_shaders();
    let updated: serde_json::Value =
        serde_json::from_str(&resolver.describe("Tests/LiveReload")).unwrap();
    assert_eq!(updated["found"], true);
    assert_eq!(updated["tags"]["Queue"], "Geometry");
    assert_eq!(updated["passes"][0]["name"], "LIVE_V2");

    // Removing the .shader file and reloading drops it cleanly.
    std::fs::remove_file(&file).unwrap();
    resolver.reload_shaders();
    let removed: serde_json::Value =
        serde_json::from_str(&resolver.describe("Tests/LiveReload")).unwrap();
    assert_eq!(removed["found"], false);
    assert_eq!(removed["known"], false);

    let _ = std::fs::remove_dir_all(&dir);
}
