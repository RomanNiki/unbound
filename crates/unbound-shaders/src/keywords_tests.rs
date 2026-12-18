use super::*;

fn pragmas(text: &str) -> Vec<Pragma> {
    text.lines()
        .filter_map(|l| l.trim().strip_prefix("#pragma "))
        .map(|l| Pragma {
            words: l.split_whitespace().map(String::from).collect(),
        })
        .collect()
}

fn names(space: &[Declared]) -> Vec<&str> {
    space.iter().map(|k| k.name.as_str()).collect()
}

/// The first SubShader's two passes and the second SubShader's pass of the probe's
/// `Probe/KwForms` (after preprocessing on OpenGLCore: the `SHADER_API_D3D11` declaration
/// and the plain `#include`'s are gone, the `#include_with_pragmas` file's are in), against
/// the canonical `probe.Probe/KwForms.space.keywordNames` and its local/dynamic flags.
#[test]
fn variant_choices_keep_placeholders_and_separate_independent_sets() {
    let sets = variant_sets(&pragmas("#pragma multi_compile _ A B\n#pragma shader_feature_local __ C D\n#pragma dynamic_branch E F\n#pragma multi_compile_fog\n#pragma multi_compile_fwdbase\n#pragma skip_variants B")).unwrap();
    assert_eq!(sets[0], ["_", "A"]);
    assert_eq!(sets[1], ["__", "C", "D"]);
    assert_eq!(sets[2], ["E", "F"]);
    assert_eq!(sets[3], ["__", "FOG_LINEAR", "FOG_EXP", "FOG_EXP2"]);
    assert!(sets.iter().any(|s| s == &["DIRECTIONAL"]));
    assert!(sets.iter().any(|s| s == &["LIGHTMAP_ON"]));
    assert!(variant_sets(&pragmas("#pragma multi_compile_new_unmeasured A B")).is_err());
}

#[test]
fn pass_keywords_are_grouped_by_stage_and_kind() {
    let mut space = Space::shader();
    space
        .add_program(&pragmas(
            "#pragma vertex vert
             #pragma fragment frag
             #pragma multi_compile _ GLOBAL_A GLOBAL_B
             #pragma multi_compile_local _ LOCAL_A
             #pragma multi_compile_local __ LOCAL_B LOCAL_C
             #pragma shader_feature FEATURE_A
             #pragma shader_feature_local _ FEATURE_LOCAL_A FEATURE_LOCAL_B
             #pragma shader_feature_local_fragment FRAG_LOCAL
             #pragma multi_compile_vertex _ VTX_GLOBAL
             #pragma dynamic_branch DYN_GLOBAL
             #pragma dynamic_branch_local DYN_LOCAL_A DYN_LOCAL_B
             #pragma dynamic_branch_local_fragment DYN_FRAG
             #pragma multi_compile _ SHARED_KW
             #pragma multi_compile _ LIGHTMAP_ON
             #pragma multi_compile_fwdbase
             #pragma multi_compile_fog
             #pragma shader_feature TOGGLE_KW
             #pragma skip_variants GLOBAL_B
             #pragma multi_compile_local _ INCLUDED_LOCAL
             #pragma multi_compile _ INCLUDED_GLOBAL",
        ))
        .unwrap();
    space
        .add_program(&pragmas(
            "#pragma multi_compile_local _ SHARED_KW
             #pragma multi_compile_local _ PASS2_ONLY
             #pragma multi_compile_shadowcaster
             #pragma multi_compile_instancing",
        ))
        .unwrap();
    space
        .add_program(&pragmas(
            "#pragma multi_compile _ SUB2_GLOBAL
             #pragma multi_compile_local _ LOCAL_A",
        ))
        .unwrap();
    // The second SubShader's untagged fixed-function pass adds nothing new.
    space.add_fixed_function();
    assert_eq!(
        names(&space.keywords),
        [
            "STEREO_INSTANCING_ON",
            "UNITY_SINGLE_PASS_STEREO",
            "STEREO_MULTIVIEW_ON",
            "STEREO_CUBEMAP_RENDER_ON",
            "VTX_GLOBAL",
            "GLOBAL_A",
            "FEATURE_A",
            "DYN_GLOBAL",
            "SHARED_KW",
            "LIGHTMAP_ON",
            "TOGGLE_KW",
            "INCLUDED_GLOBAL",
            "FOG_LINEAR",
            "FOG_EXP",
            "FOG_EXP2",
            "LOCAL_A",
            "LOCAL_B",
            "LOCAL_C",
            "FEATURE_LOCAL_A",
            "FEATURE_LOCAL_B",
            "DYN_LOCAL_A",
            "DYN_LOCAL_B",
            "INCLUDED_LOCAL",
            "DIRECTIONAL",
            "LIGHTPROBE_SH",
            "SHADOWS_SHADOWMASK",
            "DYNAMICLIGHTMAP_ON",
            "LIGHTMAP_SHADOW_MIXING",
            "DIRLIGHTMAP_COMBINED",
            "SHADOWS_SCREEN",
            "VERTEXLIGHT_ON",
            "FRAG_LOCAL",
            "DYN_FRAG",
            "INSTANCING_ON",
            "PASS2_ONLY",
            "SHADOWS_DEPTH",
            "SHADOWS_CUBE",
            "SUB2_GLOBAL",
        ]
    );
    let get = |n: &str| space.keywords.iter().find(|k| k.name == n).unwrap().clone();
    // The canonical's isOverridable is !local, isDynamic is dynamic.
    assert!(!get("SHARED_KW").local, "the first declaration decides");
    assert!(!get("STEREO_INSTANCING_ON").local && !get("STEREO_INSTANCING_ON").dynamic);
    assert!(get("DYN_GLOBAL").dynamic && !get("DYN_GLOBAL").local);
    assert!(get("DYN_FRAG").dynamic && get("DYN_FRAG").local);
    assert!(get("LOCAL_A").local && !get("LOCAL_A").dynamic);
    assert!(!get("FOG_LINEAR").local && !get("DIRECTIONAL").local);
    assert!(!space.keywords.iter().any(|k| k.name == "GLOBAL_B"));
}

/// `Probe/KwPlain` (a CG pass without declarations and a fixed-function pass) and
/// `Probe/KwFixed` (fixed-function only): stereo, then the fog set.
#[test]
fn fixed_function_passes_declare_the_fog_set() {
    let mut plain = Space::shader();
    plain
        .add_program(&pragmas("#pragma vertex vert\n#pragma fragment frag"))
        .unwrap();
    plain.add_fixed_function();
    let mut fixed = Space::shader();
    for _ in 0..5 {
        fixed.add_fixed_function();
    }
    let want = [
        "STEREO_INSTANCING_ON",
        "UNITY_SINGLE_PASS_STEREO",
        "STEREO_MULTIVIEW_ON",
        "STEREO_CUBEMAP_RENDER_ON",
        "FOG_LINEAR",
        "FOG_EXP",
        "FOG_EXP2",
    ];
    assert_eq!(names(&plain.keywords), want);
    assert_eq!(names(&fixed.keywords), want);

    // Explicit Fog Mode Off/Linear/Exp/Exp2 declare no fog keywords; Global declares FOG_*.
    let stereo_only = [
        "STEREO_INSTANCING_ON",
        "UNITY_SINGLE_PASS_STEREO",
        "STEREO_MULTIVIEW_ON",
        "STEREO_CUBEMAP_RENDER_ON",
    ];
    for mode in [
        crate::fixed::FixedFogMode::Off,
        crate::fixed::FixedFogMode::Linear,
        crate::fixed::FixedFogMode::Exp,
        crate::fixed::FixedFogMode::Exp2,
    ] {
        let mut s = Space::shader();
        s.add_fixed_function_with_fog(mode);
        assert_eq!(names(&s.keywords), stereo_only, "{mode:?}");
    }
    let mut global = Space::shader();
    global.add_fixed_function_with_fog(crate::fixed::FixedFogMode::Global);
    assert_eq!(names(&global.keywords), want);
}

/// The canonical `compute.space.keywordNames` of the probe's `KwCompute.compute`.
#[test]
fn compute_spaces_list_locals_first() {
    let space = compute_space(&pragmas(
        "#pragma kernel CSMain
         #pragma kernel CSOther
         #pragma multi_compile _ CS_GLOBAL_A CS_GLOBAL_B
         #pragma multi_compile_local _ CS_LOCAL
         #pragma dynamic_branch CS_DYN
         #pragma multi_compile _ LIGHTMAP_ON",
    ))
    .unwrap();
    assert_eq!(
        names(&space),
        [
            "CS_LOCAL",
            "CS_GLOBAL_A",
            "CS_GLOBAL_B",
            "CS_DYN",
            "LIGHTMAP_ON"
        ]
    );
    assert!(space[0].local && !space[3].local && space[3].dynamic);
}

/// A compute file that declares nothing has a known, empty space (not an unknown one).
#[test]
fn a_compute_file_without_declarations_has_an_empty_space() {
    let space = compute_space(&pragmas("#pragma kernel CSMain")).unwrap();
    assert!(space.is_empty());
}

/// The canonical `probe.Probe/KwSurface.space.keywordNames`: four generated passes.
#[test]
fn surface_shaders_declare_their_generated_passes_keywords() {
    let mut space = Space::shader();
    let options: Vec<String> = Vec::new();
    assert_eq!(surface_passes(&options).len(), 4);
    space
        .add_surface(
            &pragmas(
                "#pragma surface surf Lambert
                 #pragma shader_feature_local _ SURF_LOCAL
                 #pragma multi_compile _ SURF_GLOBAL",
            ),
            &options,
        )
        .unwrap();
    assert_eq!(
        names(&space.keywords)[4..],
        [
            "SURF_GLOBAL",
            "INSTANCING_ON",
            "FOG_LINEAR",
            "FOG_EXP",
            "FOG_EXP2",
            "SURF_LOCAL",
            "DIRECTIONAL",
            "LIGHTPROBE_SH",
            "SHADOWS_SHADOWMASK",
            "DYNAMICLIGHTMAP_ON",
            "LIGHTMAP_ON",
            "LIGHTMAP_SHADOW_MIXING",
            "DIRLIGHTMAP_COMBINED",
            "SHADOWS_SCREEN",
            "VERTEXLIGHT_ON",
            "POINT",
            "SPOT",
            "POINT_COOKIE",
            "DIRECTIONAL_COOKIE",
            "UNITY_HDR_ON",
            "EDITOR_VISUALIZATION",
        ]
    );
}

/// A declaration form the rules do not know is an error (the caller reports the space as
/// unknown), never a silently shorter list.
#[test]
fn an_unknown_declaration_form_makes_the_space_unknown() {
    let mut space = Space::shader();
    let err = space
        .add_program(&pragmas(
            "#pragma multi_compile _ KNOWN_A
             #pragma multi_compile_somethingnew _ NEW_A",
        ))
        .unwrap_err();
    assert!(format!("{err}").contains("multi_compile_somethingnew"));
    assert!(compute_space(&pragmas("#pragma shader_feature_tessellation X")).is_err());
    assert!(compute_space(&pragmas("#pragma multi_compile_fwdbase")).is_err());
    // Pragmas that declare nothing are not declarations.
    let mut other = Space::shader();
    other
        .add_program(&pragmas(
            "#pragma target 3.0\n#pragma multi_compile __\n#pragma instancing_options assumeuniformscaling",
        ))
        .unwrap();
    assert_eq!(other.keywords.len(), STEREO.len());
}

#[test]
fn measured_surface_options_match_editor_keywords_and_passes() {
    let user = pragmas(
        "#pragma shader_feature_local _ SURF_LOCAL
         #pragma multi_compile _ SURF_GLOBAL",
    );
    let run = |opts: &[&str]| {
        let opts: Vec<String> = opts.iter().map(|s| s.to_string()).collect();
        let mut space = Space::shader();
        space.add_surface(&user, &opts).unwrap();
        (
            surface_passes(&opts).len(),
            names(&space.keywords)[4..]
                .iter()
                .map(|s| s.to_string())
                .collect::<Vec<_>>(),
        )
    };

    let (passes, kws) = run(&["nofog"]);
    assert_eq!(passes, 4);
    assert!(!kws.iter().any(|k| k.starts_with("FOG_")));
    assert!(kws.iter().any(|k| k == "INSTANCING_ON"));

    let (passes, kws) = run(&["fullforwardshadows"]);
    assert_eq!(passes, 4);
    assert_eq!(
        &kws[kws.len() - 5..],
        [
            "SHADOWS_DEPTH",
            "SHADOWS_SOFT",
            "SHADOWS_CUBE",
            "UNITY_HDR_ON",
            "EDITOR_VISUALIZATION",
        ]
    );

    let (passes, kws) = run(&["nodirlightmap"]);
    assert_eq!(passes, 4);
    assert!(!kws.iter().any(|k| k == "DIRLIGHTMAP_COMBINED"));
    assert!(kws.iter().any(|k| k == "LIGHTMAP_ON"));

    let (passes, kws) = run(&["alpha:fade"]);
    assert_eq!(passes, 3);
    assert!(!kws.iter().any(|k| k == "SHADOWS_SHADOWMASK"));
    assert!(!kws.iter().any(|k| k == "SHADOWS_SCREEN"));
    assert!(!kws.iter().any(|k| k == "UNITY_HDR_ON"));
    assert!(kws.iter().any(|k| k == "LIGHTMAP_SHADOW_MIXING"));

    // Control: alpha:fade suppresses fullforwardshadows too.
    let (passes_af_fs, kws_af_fs) = run(&["alpha:fade", "fullforwardshadows"]);
    assert_eq!(passes_af_fs, 3);
    assert_eq!(kws_af_fs, kws);

    let (passes, kws) = run(&["nofog", "fullforwardshadows", "nodirlightmap", "alpha:fade"]);
    assert_eq!(passes, 3);
    assert_eq!(
        kws,
        [
            "SURF_GLOBAL",
            "INSTANCING_ON",
            "SURF_LOCAL",
            "DIRECTIONAL",
            "LIGHTPROBE_SH",
            "DYNAMICLIGHTMAP_ON",
            "LIGHTMAP_ON",
            "LIGHTMAP_SHADOW_MIXING",
            "VERTEXLIGHT_ON",
            "POINT",
            "SPOT",
            "POINT_COOKIE",
            "DIRECTIONAL_COOKIE",
            "EDITOR_VISUALIZATION",
        ]
    );

    let (passes, kws) = run(&["noforwardadd"]);
    assert_eq!(passes, 3);
    assert!(!kws.iter().any(|k| k == "POINT"));
    assert!(kws.iter().any(|k| k == "UNITY_HDR_ON"));

    // Direct multi_compile_fwdbase / multi_compile_prepassfinal with nodirlightmap.
    let mut fwd = Space::shader();
    fwd.add_program(&pragmas("#pragma multi_compile_fwdbase nodirlightmap"))
        .unwrap();
    assert!(
        !fwd.keywords
            .iter()
            .any(|k| k.name == "DIRLIGHTMAP_COMBINED")
    );
    assert!(fwd.keywords.iter().any(|k| k.name == "LIGHTMAP_ON"));

    let mut prepass = Space::shader();
    prepass
        .add_program(&pragmas("#pragma multi_compile_prepassfinal nodirlightmap"))
        .unwrap();
    assert_eq!(
        names(&prepass.keywords)[4..],
        [
            "LIGHTPROBE_SH",
            "DYNAMICLIGHTMAP_ON",
            "SHADOWS_SHADOWMASK",
            "LIGHTMAP_ON",
            "UNITY_HDR_ON",
        ]
    );

    // Newly measured surface options: alphatest:_Cutoff, vertex:vert, keepalpha, nolightmap,
    // nodynlightmap, alpha:blend, addshadow, novertexlights, halfasview, interpolateview.
    let (plain_passes, plain_kws) = run(&[]);
    for same_as_plain in [
        "alphatest:_Cutoff",
        "vertex:vert",
        "keepalpha",
        "halfasview",
        "interpolateview",
    ] {
        let (p, k) = run(&[same_as_plain]);
        assert_eq!(p, plain_passes, "{same_as_plain}");
        assert_eq!(k, plain_kws, "{same_as_plain}");
    }

    let (passes, kws) = run(&["nolightmap"]);
    assert_eq!(passes, 3);
    assert_eq!(
        kws,
        [
            "SURF_GLOBAL",
            "INSTANCING_ON",
            "FOG_LINEAR",
            "FOG_EXP",
            "FOG_EXP2",
            "SURF_LOCAL",
            "DIRECTIONAL",
            "LIGHTPROBE_SH",
            "SHADOWS_SCREEN",
            "LIGHTMAP_SHADOW_MIXING",
            "VERTEXLIGHT_ON",
            "POINT",
            "SPOT",
            "POINT_COOKIE",
            "DIRECTIONAL_COOKIE",
            "UNITY_HDR_ON",
        ]
    );

    let (passes, kws) = run(&["nodynlightmap"]);
    assert_eq!(passes, 4);
    assert!(!kws.iter().any(|k| k == "DYNAMICLIGHTMAP_ON"));
    assert!(kws.iter().any(|k| k == "LIGHTMAP_ON"));
    assert!(kws.iter().any(|k| k == "EDITOR_VISUALIZATION"));

    let (passes_blend, kws_blend) = run(&["alpha:blend"]);
    let (passes_fade, kws_fade) = run(&["alpha:fade"]);
    assert_eq!(passes_blend, passes_fade);
    assert_eq!(kws_blend, kws_fade);

    let (passes, kws) = run(&["addshadow"]);
    assert_eq!(passes, 5);
    assert_eq!(
        &kws[kws.len() - 4..],
        [
            "UNITY_HDR_ON",
            "SHADOWS_DEPTH",
            "SHADOWS_CUBE",
            "EDITOR_VISUALIZATION",
        ]
    );

    let (passes, kws) = run(&["novertexlights"]);
    assert_eq!(passes, 4);
    assert!(!kws.iter().any(|k| k == "VERTEXLIGHT_ON"));

    // Direct multi_compile_fwdbase_fullshadows and multi_compile_fwdbase options.
    let mut fwd_full = Space::shader();
    fwd_full
        .add_program(&pragmas("#pragma multi_compile_fwdbase_fullshadows"))
        .unwrap();
    assert_eq!(names(&fwd_full.keywords)[4..], FWDBASE);

    // Control: multi_compile_fwdbase_fullshadows ignores trailing options (Unity 6000.0.71f1).
    let mut fwd_full_opts = Space::shader();
    fwd_full_opts
        .add_program(&pragmas(
            "#pragma multi_compile_fwdbase_fullshadows nolightmap nodirlightmap noshadow",
        ))
        .unwrap();
    assert_eq!(names(&fwd_full_opts.keywords)[4..], FWDBASE);

    let mut fwd_nolm = Space::shader();
    fwd_nolm
        .add_program(&pragmas("#pragma multi_compile_fwdbase nolightmap"))
        .unwrap();
    assert_eq!(
        names(&fwd_nolm.keywords)[4..],
        [
            "DIRECTIONAL",
            "LIGHTPROBE_SH",
            "SHADOWS_SHADOWMASK",
            "DYNAMICLIGHTMAP_ON",
            "DIRLIGHTMAP_COMBINED",
            "SHADOWS_SCREEN",
            "LIGHTMAP_SHADOW_MIXING",
            "VERTEXLIGHT_ON",
        ]
    );

    let mut fwd_nosm = Space::shader();
    fwd_nosm
        .add_program(&pragmas("#pragma multi_compile_fwdbase noshadowmask"))
        .unwrap();
    assert!(
        !fwd_nosm
            .keywords
            .iter()
            .any(|k| k.name == "SHADOWS_SHADOWMASK")
    );
    assert!(fwd_nosm.keywords.iter().any(|k| k.name == "LIGHTMAP_ON"));

    let mut fwd_nodyn = Space::shader();
    fwd_nodyn
        .add_program(&pragmas("#pragma multi_compile_fwdbase nodynlightmap"))
        .unwrap();
    assert!(
        !fwd_nodyn
            .keywords
            .iter()
            .any(|k| k.name == "DYNAMICLIGHTMAP_ON")
    );
    assert!(fwd_nodyn.keywords.iter().any(|k| k.name == "LIGHTMAP_ON"));

    let mut fwd_noshad = Space::shader();
    fwd_noshad
        .add_program(&pragmas("#pragma multi_compile_fwdbase noshadow"))
        .unwrap();
    assert_eq!(
        names(&fwd_noshad.keywords)[4..],
        [
            "DIRECTIONAL",
            "LIGHTPROBE_SH",
            "DYNAMICLIGHTMAP_ON",
            "LIGHTMAP_ON",
            "LIGHTMAP_SHADOW_MIXING",
            "DIRLIGHTMAP_COMBINED",
            "VERTEXLIGHT_ON",
        ]
    );

    let mut fwd_novl = Space::shader();
    fwd_novl
        .add_program(&pragmas("#pragma multi_compile_fwdbase novertexlight"))
        .unwrap();
    assert!(!fwd_novl.keywords.iter().any(|k| k.name == "VERTEXLIGHT_ON"));
    assert!(fwd_novl.keywords.iter().any(|k| k.name == "SHADOWS_SCREEN"));

    // Control: nolightmap + noshadow removes LIGHTMAP_SHADOW_MIXING too (neither lightmaps nor
    // shadows remain), matching Unity 6000.0.71f1.
    let mut fwd_nolm_noshad = Space::shader();
    fwd_nolm_noshad
        .add_program(&pragmas(
            "#pragma multi_compile_fwdbase nolightmap noshadow",
        ))
        .unwrap();
    assert_eq!(
        names(&fwd_nolm_noshad.keywords)[4..],
        [
            "DIRECTIONAL",
            "LIGHTPROBE_SH",
            "DYNAMICLIGHTMAP_ON",
            "DIRLIGHTMAP_COMBINED",
            "VERTEXLIGHT_ON",
        ]
    );

    // Control: multi_compile_fwdbasealpha noshadow matches multi_compile_fwdbase noshadow.
    let mut fwd_alpha_noshad = Space::shader();
    fwd_alpha_noshad
        .add_program(&pragmas("#pragma multi_compile_fwdbasealpha noshadow"))
        .unwrap();
    assert_eq!(
        names(&fwd_alpha_noshad.keywords),
        names(&fwd_noshad.keywords)
    );

    // Control: alpha:fade + nolightmap drops LIGHTMAP_SHADOW_MIXING as well.
    let (passes_af_nolm, kws_af_nolm) = run(&["alpha:fade", "nolightmap"]);
    assert_eq!(passes_af_nolm, 2);
    assert!(!kws_af_nolm.iter().any(|k| k == "LIGHTMAP_SHADOW_MIXING"));
    assert!(!kws_af_nolm.iter().any(|k| k == "LIGHTMAP_ON"));
    assert!(!kws_af_nolm.iter().any(|k| k == "SHADOWS_SCREEN"));

    // Measured surface options: exclude_path:deferred, noshadow, nometa, and controls
    // (matches Unity 6000.0.71f1, tests/projects/surfaceshaderoptions).
    let (passes_ex_def, kws_ex_def) = run(&["exclude_path:deferred"]);
    assert_eq!(passes_ex_def, 3);
    assert!(!kws_ex_def.iter().any(|k| k == "UNITY_HDR_ON"));
    assert!(kws_ex_def.iter().any(|k| k == "EDITOR_VISUALIZATION"));
    assert!(kws_ex_def.iter().any(|k| k == "SHADOWS_SCREEN"));

    let (passes_noshad, kws_noshad) = run(&["noshadow"]);
    assert_eq!(passes_noshad, 4);
    assert!(!kws_noshad.iter().any(|k| k == "SHADOWS_SCREEN"));
    assert!(!kws_noshad.iter().any(|k| k == "SHADOWS_SHADOWMASK"));
    assert!(kws_noshad.iter().any(|k| k == "LIGHTMAP_SHADOW_MIXING"));
    assert!(kws_noshad.iter().any(|k| k == "UNITY_HDR_ON"));

    let (passes_noshad_nolm, kws_noshad_nolm) = run(&["noshadow", "nolightmap"]);
    assert_eq!(passes_noshad_nolm, 3);
    assert!(!kws_noshad_nolm.iter().any(|k| k == "SHADOWS_SCREEN"));
    assert!(!kws_noshad_nolm.iter().any(|k| k == "SHADOWS_SHADOWMASK"));
    assert!(!kws_noshad_nolm.iter().any(|k| k == "LIGHTMAP_ON"));
    assert!(
        !kws_noshad_nolm
            .iter()
            .any(|k| k == "LIGHTMAP_SHADOW_MIXING")
    );

    let (passes_nometa, kws_nometa) = run(&["nometa"]);
    assert_eq!(passes_nometa, 3);
    assert!(!kws_nometa.iter().any(|k| k == "EDITOR_VISUALIZATION"));
    assert!(kws_nometa.iter().any(|k| k == "UNITY_HDR_ON"));

    let (passes_ex_def_noshad, kws_ex_def_noshad) = run(&["exclude_path:deferred", "noshadow"]);
    assert_eq!(passes_ex_def_noshad, 3);
    assert!(!kws_ex_def_noshad.iter().any(|k| k == "UNITY_HDR_ON"));
    assert!(!kws_ex_def_noshad.iter().any(|k| k == "SHADOWS_SCREEN"));
    assert!(!kws_ex_def_noshad.iter().any(|k| k == "SHADOWS_SHADOWMASK"));

    let (passes_noshad_full, kws_noshad_full) = run(&["noshadow", "fullforwardshadows"]);
    assert_eq!(passes_noshad_full, 4);
    assert!(!kws_noshad_full.iter().any(|k| k == "SHADOWS_SCREEN"));
    assert!(!kws_noshad_full.iter().any(|k| k == "SHADOWS_DEPTH"));
    assert!(!kws_noshad_full.iter().any(|k| k == "SHADOWS_CUBE"));

    let (passes_ex_prepass, kws_ex_prepass) = run(&["exclude_path:prepass"]);
    assert_eq!(passes_ex_prepass, 4);
    assert!(kws_ex_prepass.iter().any(|k| k == "UNITY_HDR_ON"));
    assert!(kws_ex_prepass.iter().any(|k| k == "INSTANCING_ON"));

    let (passes_nolppv, kws_nolppv) = run(&["nolppv"]);
    assert_eq!(passes_nolppv, 4);
    assert!(kws_nolppv.iter().any(|k| k == "SHADOWS_SCREEN"));

    let (passes_noamb, kws_noamb) = run(&["noambient"]);
    assert_eq!(passes_noamb, 4);
    assert!(kws_noamb.iter().any(|k| k == "LIGHTPROBE_SH"));

    let (passes_noinst, kws_noinst) = run(&["noinstancing"]);
    assert_eq!(passes_noinst, 4);
    assert!(!kws_noinst.iter().any(|k| k == "INSTANCING_ON"));
    assert!(kws_noinst.iter().any(|k| k == "UNITY_HDR_ON"));

    let (passes_nosm, kws_nosm) = run(&["noshadowmask"]);
    assert_eq!(passes_nosm, 4);
    assert!(!kws_nosm.iter().any(|k| k == "SHADOWS_SHADOWMASK"));
    assert!(kws_nosm.iter().any(|k| k == "SHADOWS_SCREEN"));
    assert!(kws_nosm.iter().any(|k| k == "LIGHTMAP_ON"));
    assert!(kws_nosm.iter().any(|k| k == "LIGHTMAP_SHADOW_MIXING"));
    assert!(kws_nosm.iter().any(|k| k == "UNITY_HDR_ON"));

    let (passes_nosm_full, kws_nosm_full) = run(&["noshadowmask", "fullforwardshadows"]);
    assert_eq!(passes_nosm_full, 4);
    assert!(!kws_nosm_full.iter().any(|k| k == "SHADOWS_SHADOWMASK"));
    assert!(kws_nosm_full.iter().any(|k| k == "SHADOWS_DEPTH"));
    assert!(kws_nosm_full.iter().any(|k| k == "SHADOWS_SOFT"));
    assert!(kws_nosm_full.iter().any(|k| k == "SHADOWS_CUBE"));

    let (passes_nosm_exdef, kws_nosm_exdef) = run(&["noshadowmask", "exclude_path:deferred"]);
    assert_eq!(passes_nosm_exdef, 3);
    assert!(!kws_nosm_exdef.iter().any(|k| k == "SHADOWS_SHADOWMASK"));
    assert!(!kws_nosm_exdef.iter().any(|k| k == "UNITY_HDR_ON"));

    let mut prepass_nosm = Space::shader();
    prepass_nosm
        .add_program(&pragmas("#pragma multi_compile_prepassfinal noshadowmask"))
        .unwrap();
    let prepass_nosm_names: Vec<&str> = prepass_nosm
        .keywords
        .iter()
        .map(|k| k.name.as_str())
        .collect();
    assert!(!prepass_nosm_names.contains(&"SHADOWS_SHADOWMASK"));
    assert!(prepass_nosm_names.contains(&"UNITY_HDR_ON"));
    assert!(prepass_nosm_names.contains(&"DIRLIGHTMAP_COMBINED"));

    // Custom lighting model without Lighting<Model>_Deferred omits Deferred and UNITY_HDR_ON,
    // while one with Lighting<Model>_Deferred keeps both.
    let mut no_def = Space::shader();
    no_def.add_surface_with_deferred(&user, &[], false).unwrap();
    assert_eq!(surface_passes_for_model(&[], false).len(), 3);
    assert!(!no_def.keywords.iter().any(|k| k.name == "UNITY_HDR_ON"));

    let mut with_def = Space::shader();
    with_def
        .add_surface_with_deferred(&user, &[], true)
        .unwrap();
    assert_eq!(surface_passes_for_model(&[], true).len(), 4);
    assert!(with_def.keywords.iter().any(|k| k.name == "UNITY_HDR_ON"));

    // Whole-identifier comment-aware deferred lookup.
    assert!(!source_has_deferred_lighting(
        "// LightingFoo_Deferred\n/* LightingFoo_Deferred */\nhalf4 LightingFoo_DeferredHelper() {}",
        "Foo"
    ));
    assert!(source_has_deferred_lighting(
        "half4 LightingFoo_Deferred(SurfaceOutput s) { return 0; }",
        "Foo"
    ));
}

#[test]
fn unmeasured_surface_options_and_lightpass_order_are_rejected() {
    let mut space = Space::shader();
    assert!(
        space
            .add_program(&pragmas("#pragma multi_compile_lightpass"))
            .is_err()
    );
    for option in [
        "dithercrossfade",
        "alpha:premul",
        "dualforward",
        "alphatest:",
        "vertex:",
    ] {
        assert!(
            space.add_surface(&[], &[option.to_string()]).is_err(),
            "{option}"
        );
    }
    assert_eq!(space.keywords.len(), STEREO.len());
}

#[test]
fn unmeasured_fwdbase_options_never_publish_a_partial_set() {
    for option in ["nolppv", "other"] {
        let mut space = Space::shader();
        assert!(
            space
                .add_program(&pragmas(&format!("#pragma multi_compile_fwdbase {option}")))
                .is_err()
        );
        assert_eq!(space.keywords.len(), STEREO.len());
    }
    let mut plain = Space::shader();
    assert!(
        plain
            .add_program(&pragmas("#pragma multi_compile_fwdbase"))
            .is_ok()
    );
    assert!(plain.keywords.iter().any(|k| k.name == "LIGHTMAP_ON"));
}

#[test]
fn pass_stage_keywords_tracks_stage_masks_merges_and_skips() {
    let p = pragmas(
        "#pragma multi_compile _ KW_ALL\n\
         #pragma multi_compile_vertex _ KW_VERT KW_SHARED\n\
         #pragma multi_compile_fragment _ KW_FRAG KW_SHARED\n\
         #pragma multi_compile_geometry _ KW_GEOM\n\
         #pragma skip_variants KW_VERT",
    );
    let kws = pass_stage_keywords(&p).unwrap();
    assert!(kws.contains(&("KW_ALL".to_string(), STAGE_ALL)));
    assert!(!kws.iter().any(|(n, _)| n == "KW_VERT"));
    assert!(kws.contains(&("KW_FRAG".to_string(), STAGE_FRAGMENT)));
    assert!(kws.contains(&("KW_GEOM".to_string(), STAGE_GEOMETRY)));
    assert!(kws.contains(&("KW_SHARED".to_string(), STAGE_VERTEX | STAGE_FRAGMENT)));
}
