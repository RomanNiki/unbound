use super::*;

#[test]
fn global_warmup_resolves_all_subshaders_use_passes_and_fallbacks() {
    let first = r#"Shader "Warm/First" {
        SubShader { LOD 300 Pass { Name "HIGH" ColorMask R } }
        SubShader { LOD 100 UsePass "Warm/Source/SOURCE" }
        Fallback "Warm/Fallback"
    }"#;
    let source = r#"Shader "Warm/Source" { SubShader { Pass { Name "SOURCE" ColorMask G
        HLSLPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
        float4 frag() : SV_Target { return 1; }
        ENDHLSL
    } } }"#;
    let fallback = r#"Shader "Warm/Fallback" {
        SubShader { Tags { "RenderPipeline"="Other" } Pass { ColorMask B } }
        Fallback "Warm/First"
    }"#;
    let unused = r#"Shader "Warm/Unused" { SubShader { Pass { } } }"#;
    let mut resolver = Resolver::new(index(&[first, source, fallback, unused]));
    let input = material("Warm/First", vec![]);
    let ordinary = resolver.resolve(&input);
    assert_eq!(ordinary.all.len(), 1);
    assert_eq!(ordinary.all[0].as_ref().unwrap().state.color_mask, 8);
    let sources = resolver.warmup_sources(&input).unwrap();
    assert_eq!(
        sources.len(),
        3,
        "a cyclic fallback visits each source once"
    );
    let masks: Vec<_> = sources
        .iter()
        .map(|s| s.all[0].as_ref().unwrap().state.color_mask)
        .collect();
    assert_eq!(masks, vec![8, 4, 2]);
    assert!(
        resolver
            .warmup_sources(&material("Warm/Absent", vec![]))
            .is_err()
    );
}

#[test]
fn global_warmup_ends_at_a_fallback_without_source() {
    let shader =
        r#"Shader "Warm/Lost" { SubShader { Pass { ColorMask R } } Fallback "Warm/Missing" }"#;
    let mut resolver = Resolver::new(index(&[shader]));
    let sources = resolver
        .warmup_sources(&material("Warm/Lost", vec![]))
        .unwrap();
    assert_eq!(sources.len(), 1);
}

#[test]
fn a_known_shader_that_draws_nothing_now_is_described_as_known() {
    let hidden = r#"Shader "Warm/Hidden" { SubShader { LOD 300 Pass { } } }"#;
    let mut resolver = Resolver::new(index(&[hidden]));
    let described = |r: &mut Resolver, name: &str| -> (bool, bool) {
        let v: serde_json::Value = serde_json::from_str(&r.describe(name)).unwrap();
        (v["found"].as_bool().unwrap(), v["known"].as_bool().unwrap())
    };
    assert_eq!(described(&mut resolver, "Warm/Hidden"), (true, true));
    assert_eq!(
        described(&mut resolver, "Warm/Hidden|lod=100"),
        (false, true)
    );
    assert_eq!(described(&mut resolver, "Warm/Absent"), (false, false));
}

fn material(shader: &str, props: Vec<(&str, PropertyValue)>) -> Material {
    Material {
        shader: shader.into(),
        render_queue: 3000,
        keywords: Vec::new(),
        properties: props.into_iter().map(|(n, v)| (n.into(), v)).collect(),
        index: Default::default(),
    }
}

/// The shaders in a scan directory of their own (tests run in parallel).
fn index(shaders: &[&str]) -> ShaderIndex {
    static NEXT: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);
    let dir = std::env::temp_dir().join(format!(
        "unbound-materials-{}-{}",
        std::process::id(),
        NEXT.fetch_add(1, std::sync::atomic::Ordering::Relaxed)
    ));
    let _ = std::fs::create_dir_all(&dir);
    for (i, text) in shaders.iter().enumerate() {
        std::fs::write(dir.join(format!("s{i}.shader")), text).unwrap();
    }
    ShaderIndex::scan(&[dir])
}

const UI: &str = r#"Shader "UI/Default" {
Properties {
_MainTex ("Sprite Texture", 2D) = "white" {}
_StencilComp ("Stencil Comparison", Float) = 8
_Stencil ("Stencil ID", Float) = 0
_StencilOp ("Stencil Operation", Float) = 0
_ColorMask ("Color Mask", Float) = 15
}
SubShader {
Stencil { Ref [_Stencil] Comp [_StencilComp] Pass [_StencilOp] }
Cull Off ZWrite Off ZTest [unity_GUIZTestMode]
Blend One OneMinusSrcAlpha
ColorMask [_ColorMask]
Pass {
    CGPROGRAM
    #pragma vertex vert
    ENDCG
}
}}"#;

#[test]
fn states_follow_properties() {
    let mut r = Resolver::new(index(&[UI]));
    let m = r.resolve(&material(
        "UI/Default",
        vec![
            ("_Stencil", PropertyValue::Float(1.0)),
            ("_StencilComp", PropertyValue::Float(3.0)),
            ("_ColorMask", PropertyValue::Float(0.0)),
        ],
    ));
    assert_eq!(m.passes.len(), 1);
    let p = &m.passes[0];
    assert_eq!(p.state.blend, Some([1, 10, 1, 10]));
    assert!(!p.state.zwrite);
    assert_eq!((p.state.cull, p.state.ztest, p.state.color_mask), (0, 4, 0));
    assert_eq!(p.stencil_ref, 1);
    assert_eq!(p.state.stencil.unwrap().comp, 3);
    assert!(p.program.source.contains("#pragma vertex vert"));
    // Default material: no stencil test.
    let plain = r.resolve(&material("UI/Default", vec![]));
    assert_eq!(plain.passes[0].state.stencil, None);
    assert_eq!(plain.texture("_MainTex"), (0, "white".to_string()));
    assert_eq!(
        plain.texture("_Other"),
        (0, "unbound-unassigned".to_string())
    );
}

#[test]
fn state_words_ignore_case() {
    // As Unity's Hidden/Internal-Halo writes them.
    let halo = r#"Shader "Probe/LowerCase" {
SubShader {
ZWrite off Cull off // the halo meshes flip handedness
Blend oneminusdstcolor one
ColorMask rgb
ZTest lequal
Pass {
    CGPROGRAM
    #pragma vertex vert
    ENDCG
}
}}"#;
    let other = r#"Shader "Probe/Other" { SubShader { Pass { } } }"#;
    let mut r = Resolver::new(index(&[halo, UI, other]));
    let m = r.resolve(&material("Probe/LowerCase", vec![]));
    let p = &m.passes[0];
    assert_eq!(
        (p.state.cull, p.state.ztest, p.state.color_mask),
        (0, 4, 14)
    );
    assert!(!p.state.zwrite);
    assert_eq!(p.state.blend, Some([4, 1, 4, 1]));
}

/// Indexed `ColorMask`/`Blend` lines are their render target's own (as the Decal Shader
/// Graph's DBuffer passes write them); the unindexed ones stay every other target's.
#[test]
fn render_targets_take_their_own_masks_and_blends() {
    let decal = r#"Shader "Probe/Targets" {
SubShader {
Pass {
    Blend SrcAlpha OneMinusSrcAlpha
    Blend 1 One One
    ColorMask RGBA
    ColorMask 0 1
    ColorMask RGB 2
    CGPROGRAM
    #pragma vertex vert
    ENDCG
}
}}"#;
    let plain = r#"Shader "Probe/Plain" { SubShader { Pass { ColorMask 0 } } }"#;
    let other = r#"Shader "Probe/Other" { SubShader { Pass { } } }"#;
    let mut r = Resolver::new(index(&[decal, plain, other]));
    let p = &r.resolve(&material("Probe/Targets", vec![])).passes[0];
    assert_eq!(
        (p.state.blend, p.state.color_mask),
        (Some([5, 10, 5, 10]), 15)
    );
    let targets = p.state.targets.expect("targets of their own");
    assert_eq!(
        (targets[0].blend, targets[0].color_mask),
        (Some([5, 10, 5, 10]), 15)
    );
    assert_eq!(
        (targets[1].blend, targets[1].color_mask),
        (Some([1, 1, 1, 1]), 0)
    );
    assert_eq!(
        (targets[2].blend, targets[2].color_mask),
        (Some([5, 10, 5, 10]), 14)
    );
    assert_eq!(targets[3].color_mask, 15);
    // Without an index the mask is every target's.
    let p = &r.resolve(&material("Probe/Plain", vec![])).passes[0];
    assert_eq!((p.state.color_mask, p.state.targets), (0, None));
}

/// A `Stencil` block's settings in any case, as Unity reads them (its deferred shading final
/// pass writes them in lower case).
#[test]
fn stencil_settings_ignore_case() {
    let lower = r#"Shader "Probe/Lower" {
SubShader {
Pass { Stencil { ref 128 readmask 128 compback equal compfront equal } }
}}"#;
    let mut r = Resolver::new(index(&[lower]));
    let m = r.resolve(&material("Probe/Lower", vec![]));
    let s = m.passes[0].state.stencil.expect("a test");
    assert_eq!((s.read_mask, m.passes[0].stencil_ref), (128, 128));
    assert_eq!((s.comp, s.back[0]), (3, 3));
}

/// `Comp`/`Pass` are both faces'; `CompBack`/`PassBack` (as URP's deferred SimpleLit light
/// passes write them) a back face's own, the front then testing nothing; a mirrored draw's
/// faces swap.
#[test]
fn stencil_faces_take_their_own_settings() {
    let faces = r#"Shader "Probe/Faces" {
SubShader {
Pass { Stencil { Ref 80 ReadMask 112 CompBack Equal PassBack Zero } }
Pass { Stencil { Ref 48 Comp Equal Pass Zero CompFront Always } }
}}"#;
    let mut r = Resolver::new(index(&[faces]));
    let m = r.resolve(&material("Probe/Faces", vec![]));
    let back_only = m.passes[0].state.stencil.expect("a back-face test");
    assert_eq!(
        [
            back_only.comp,
            back_only.pass,
            back_only.fail,
            back_only.zfail
        ],
        [8, 0, 0, 0]
    );
    assert_eq!(back_only.back, [3, 1, 0, 0]);
    assert_eq!((back_only.read_mask, m.passes[0].stencil_ref), (112, 80));
    let both = m.passes[1].state.stencil.expect("a test");
    assert_eq!([both.comp, both.pass], [8, 1]);
    assert_eq!(both.back, [3, 1, 0, 0]);
}

#[test]
fn fixed_function_fallbacks_and_errors() {
    let ff = r#"Shader "Mobile/Particles/Additive" {
Properties { _MainTex ("Particle Texture", 2D) = "white" {} }
Category { Blend SrcAlpha One Cull Off Lighting Off ZWrite Off
BindChannels { Bind "Color", color Bind "Vertex", vertex Bind "TexCoord", texcoord }
SubShader { Pass { SetTexture [_MainTex] { combine texture * primary } } }
}}"#;
    let srp_only = r#"Shader "SRP" {
SubShader { Tags { "RenderPipeline"="UniversalPipeline" } Pass { } }
Fallback "Mobile/Particles/Additive"
}"#;
    let mut r = Resolver::new(index(&[ff, srp_only]));
    let m = r.resolve(&material("Mobile/Particles/Additive", vec![]));
    assert_eq!(m.passes.len(), 1);
    assert_eq!(m.passes[0].state.blend, Some([5, 1, 5, 1]));
    assert!(m.passes[0].program.source.contains("tex2D(_MainTex"));
    // No SubShader for the built-in pipeline: the fallback draws.
    let fallback = r.resolve(&material("SRP", vec![]));
    assert_eq!(fallback.shader, "Mobile/Particles/Additive");
    // Unknown: the error shader.
    let missing = r.resolve(&material("Nope/Nothing", vec![]));
    assert_eq!(missing.shader, ERROR_SHADER_NAME);
    assert_eq!(missing.passes.len(), 1);
    assert!(missing.explicit_all.is_none());
}

#[test]
fn explicit_pass_fallback_uses_first_supported_subshader_when_lod_or_pipeline_misses() {
    let renderer = unbound_graphics::current_device().pragma_renderer();
    let srp_no_fb = r#"Shader "Probe/SrpOnly" {
        SubShader { Tags { "RenderPipeline"="Alpha" } LOD 200 Pass { ColorMask R } }
        SubShader { Tags { "RenderPipeline"="Beta" } LOD 100 Pass { ColorMask G } }
        Fallback Off
    }"#;
    let all_excluded = format!(
        r#"Shader "Probe/AllExcluded" {{
            SubShader {{ Pass {{ HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma exclude_renderers {renderer}
            ENDHLSL }} }}
            Fallback Off
        }}"#
    );
    let mut r = Resolver::new(index(&[srp_no_fb, &all_excluded]));
    // Built-in pipeline misses both Alpha and Beta: explicit_all falls back to SubShader 0.
    let no_pipe = r.resolve(&material("Probe/SrpOnly", vec![]));
    assert_eq!(no_pipe.shader, ERROR_SHADER_NAME);
    let (exp_lab, exp) = no_pipe.explicit_all.expect("SubShader 0 explicit fallback");
    assert_eq!(exp_lab.name, "Probe/SrpOnly");
    assert_eq!(exp.len(), 1);
    assert_eq!(exp[0].as_ref().unwrap().state.color_mask, 8);
    // Negative LOD misses all SubShaders: explicit_all falls back to SubShader 0.
    let neg_lod = r.resolve(&material("Probe/SrpOnly|lod=-2", vec![]));
    assert!(neg_lod.explicit_all.is_some());
    // Replacement tag does not fall back to SubShader 0.
    let repl = r.resolve(&material("Probe/SrpOnly|tag=RenderType=Missing", vec![]));
    assert!(repl.explicit_all.is_none());
    // Device-excluded shader with no Fallback keeps error shader even for explicit passes.
    let excl = r.resolve(&material("Probe/AllExcluded", vec![]));
    assert!(excl.explicit_all.is_none());

    // Pipeline-tagged runnable SubShader + device-excluded Fallback: under built-in RP at
    // default LOD the Fallback's error SubShader matches (draws error shader, no explicit_all);
    // under negative LOD neither SubShader matches so explicit_all falls back to SubShader 0.
    let pipe_dead_fall = r#"Shader "Probe/PipeDeadFall" {
        SubShader { Tags { "RenderPipeline"="Alpha" } LOD 200 Pass { ColorMask R } }
        Fallback "Probe/AllExcluded"
    }"#;
    let mut r2 = Resolver::new(index(&[pipe_dead_fall, &all_excluded]));
    let builtin = r2.resolve(&material("Probe/PipeDeadFall", vec![]));
    assert_eq!(builtin.shader, ERROR_SHADER_NAME);
    assert!(builtin.explicit_all.is_none());
    let neg = r2.resolve(&material("Probe/PipeDeadFall|lod=-2", vec![]));
    assert_eq!(neg.shader, ERROR_SHADER_NAME);
    let (neg_lab, neg_passes) = neg.explicit_all.expect("SubShader 0 under negative LOD");
    assert_eq!(neg_lab.name, "Probe/PipeDeadFall");
    assert_eq!(neg_passes[0].as_ref().unwrap().state.color_mask, 8);
    r2.set_pipeline("Alpha");
    let alpha = r2.resolve(&material("Probe/PipeDeadFall", vec![]));
    assert_eq!(alpha.shader, "Probe/PipeDeadFall");
    assert!(alpha.explicit_all.is_none());

    // Same chain when the excluded fallback itself names a missing fallback: must still
    // yield the error shader under built-in RP instead of replaying SubShader 0.
    let excl_missing = format!(
        r#"Shader "Probe/ExclMissing" {{
            SubShader {{ Pass {{ HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma exclude_renderers {renderer}
            ENDHLSL }} }}
            Fallback "Probe/DoesNotExist"
        }}"#
    );
    let pipe_dead_missing = r#"Shader "Probe/PipeDeadMissing" {
        SubShader { Tags { "RenderPipeline"="Alpha" } LOD 200 Pass { ColorMask R } }
        Fallback "Probe/ExclMissing"
    }"#;
    let mut r3 = Resolver::new(index(&[pipe_dead_missing, &excl_missing]));
    let builtin_missing = r3.resolve(&material("Probe/PipeDeadMissing", vec![]));
    assert_eq!(builtin_missing.shader, ERROR_SHADER_NAME);
    assert!(builtin_missing.explicit_all.is_none());
    let neg_missing = r3.resolve(&material("Probe/PipeDeadMissing|lod=-2", vec![]));
    assert!(neg_missing.explicit_all.is_some());

    // Control: excluded intermediate fallback whose own fallback has a supported SubShader
    // for another pipeline must not collapse to the error shader (matches declarations.rs).
    let beta_supported = r#"Shader "Probe/BetaSupported" {
        SubShader { Tags { "RenderPipeline"="Beta" } LOD 200 Pass { ColorMask G } }
    }"#;
    let excl_to_beta = format!(
        r#"Shader "Probe/ExclToBeta" {{
            SubShader {{ Pass {{ HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma exclude_renderers {renderer}
            ENDHLSL }} }}
            Fallback "Probe/BetaSupported"
        }}"#
    );
    let pipe_to_excl_beta = r#"Shader "Probe/PipeToExclBeta" {
        SubShader { Tags { "RenderPipeline"="Alpha" } LOD 200 Pass { ColorMask R } }
        Fallback "Probe/ExclToBeta"
    }"#;
    let mut r4 = Resolver::new(index(&[pipe_to_excl_beta, &excl_to_beta, beta_supported]));
    let builtin_live_tail = r4.resolve(&material("Probe/PipeToExclBeta", vec![]));
    assert_eq!(builtin_live_tail.shader, ERROR_SHADER_NAME);
    let (live_lab, live_passes) = builtin_live_tail
        .explicit_all
        .expect("SubShader 0 when excluded fallback reaches supported tail");
    assert_eq!(live_lab.name, "Probe/PipeToExclBeta");
    assert_eq!(live_passes[0].as_ref().unwrap().state.color_mask, 8);

    // Unmeasured release family (`rules = None`): preserves prior behavior (no explicit_all
    // fallback, ForwardBase kept when ForwardAdd is excluded, negative LOD clamped to 0).
    let mixed_fwd = format!(
        r#"Shader "Probe/MixedFwd" {{
            SubShader {{
                Pass {{ Name "FwdBase" Tags {{ "LightMode"="ForwardBase" }} ColorMask R }}
                Pass {{ Name "FwdAdd" Tags {{ "LightMode"="ForwardAdd" }} HLSLPROGRAM
                #pragma vertex vert
                #pragma fragment frag
                #pragma exclude_renderers {renderer}
                ENDHLSL }}
            }}
        }}"#
    );
    let dir = std::env::temp_dir().join(format!(
        "unbound-mat-unmeasured-{}",
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    let light_modes = r#"Shader "Probe/LightModeCase" {
        SubShader {
            Pass { Name "P0" Tags { "LightMode"="PrepassBase" } ColorMask R }
            Pass { Name "P1" Tags { "LightMode"="PrepassFinal" } ColorMask G }
            Pass { Name "P2" Tags { "LightMode"="SRPDefaultUnlit" } ColorMask B }
        }
    }"#;
    let mut r_meas = Resolver::new(index(&[light_modes]));
    let meas_json: serde_json::Value =
        serde_json::from_str(&r_meas.describe("Probe/LightModeCase")).unwrap();
    let meas_modes: Vec<&str> = meas_json["passes"]
        .as_array()
        .unwrap()
        .iter()
        .map(|p| p["query_tags"]["LIGHTMODE"].as_str().unwrap())
        .collect();
    assert_eq!(
        meas_modes,
        ["PREPASSBASE", "PREPASSFINAL", "SRPDEFAULTUNLIT"]
    );
    std::fs::create_dir_all(&dir).unwrap();
    std::fs::write(dir.join("s0.shader"), srp_no_fb).unwrap();
    std::fs::write(dir.join("s1.shader"), &mixed_fwd).unwrap();
    std::fs::write(dir.join("s2.shader"), light_modes).unwrap();
    let mut unm = Resolver::new(ShaderIndex::scan_for(&[dir.clone()], None));
    let unm_pipe = unm.resolve(&material("Probe/SrpOnly", vec![]));
    assert_eq!(unm_pipe.shader, ERROR_SHADER_NAME);
    assert!(unm_pipe.explicit_all.is_none());
    let unm_fwd = unm.resolve(&material("Probe/MixedFwd", vec![]));
    assert_eq!(unm_fwd.shader, "Probe/MixedFwd");
    assert_eq!(unm_fwd.passes.len(), 1);
    let unm_json: serde_json::Value =
        serde_json::from_str(&unm.describe("Probe/LightModeCase")).unwrap();
    let unm_modes: Vec<&str> = unm_json["passes"]
        .as_array()
        .unwrap()
        .iter()
        .map(|p| p["query_tags"]["LIGHTMODE"].as_str().unwrap())
        .collect();
    assert_eq!(
        unm_modes,
        ["PrepassBase", "PrepassFinal", "SRPDefaultUnlit"]
    );
    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn conservative_state_resolves_literal_and_property() {
    let shader = r#"Shader "Tests/Conservative" {
        Properties { _Cons ("Cons", Float) = 0 }
        SubShader {
            Pass { Name "Default" }
            Pass { Name "On" Conservative True }
            Pass { Name "Off" Conservative False }
            Pass { Name "Prop" Conservative [_Cons] }
        }
    }"#;
    let mut r = Resolver::new(index(&[shader]));
    let off = r.resolve(&material("Tests/Conservative", vec![]));
    assert!(!off.all[0].as_ref().unwrap().state.conservative);
    assert!(off.all[1].as_ref().unwrap().state.conservative);
    assert!(!off.all[2].as_ref().unwrap().state.conservative);
    assert!(!off.all[3].as_ref().unwrap().state.conservative);
    let on = r.resolve(&material(
        "Tests/Conservative",
        vec![("_Cons".into(), PropertyValue::Float(1.0))],
    ));
    assert!(on.all[3].as_ref().unwrap().state.conservative);
}

#[test]
fn describe_reports_grab_pass_and_included_sprite_color() {
    let dir = std::env::temp_dir().join(format!(
        "unbound-describe-sprite-batch-test-{}",
        std::process::id()
    ));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();

    std::fs::write(
        dir.join("HasSpriteColor.cginc"),
        "fixed4 unity_SpriteColor;\nfixed4 ReadTint() { return unity_SpriteColor; }\n",
    )
    .unwrap();
    std::fs::write(dir.join("NoSpriteColor.cginc"), "fixed4 _CustomTint;\n").unwrap();

    let grab_shader = r#"Shader "Tests/GrabSprite" {
        SubShader {
            GrabPass { "_GrabTex" }
            Pass {
                CGPROGRAM
                #pragma vertex vert
                #pragma fragment frag
                #include "UnityCG.cginc"
                float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
                fixed4 frag() : SV_Target { return 1; }
                ENDCG
            }
        }
    }"#;
    let inc_sprite_color = r#"Shader "Tests/IncSpriteColor" {
        SubShader {
            Pass {
                CGPROGRAM
                #pragma vertex vert
                #pragma fragment frag
                #include "HasSpriteColor.cginc"
                float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
                fixed4 frag() : SV_Target { return ReadTint(); }
                ENDCG
            }
        }
    }"#;
    let inc_plain = r#"Shader "Tests/IncPlain" {
        SubShader {
            Pass {
                CGPROGRAM
                #pragma vertex vert
                #pragma fragment frag
                #include "UnitySprites.cginc"
                #include "NoSpriteColor.cginc"
                float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
                fixed4 frag() : SV_Target { return _CustomTint; }
                ENDCG
            }
        }
    }"#;
    let inc_unresolved = r#"Shader "Tests/IncUnresolved" {
        SubShader {
            Pass {
                CGPROGRAM
                #pragma vertex vert
                #pragma fragment frag
                #include "MissingCustomLib.hlsl"
                float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
                fixed4 frag() : SV_Target { return 1; }
                ENDCG
            }
        }
    }"#;

    std::fs::write(dir.join("GrabSprite.shader"), grab_shader).unwrap();
    std::fs::write(dir.join("IncSpriteColor.shader"), inc_sprite_color).unwrap();
    std::fs::write(dir.join("IncPlain.shader"), inc_plain).unwrap();
    std::fs::write(dir.join("IncUnresolved.shader"), inc_unresolved).unwrap();

    let mut r = Resolver::new(ShaderIndex::scan(&[dir.clone()]));

    let grab_json: serde_json::Value =
        serde_json::from_str(&r.describe("Tests/GrabSprite")).unwrap();
    assert_eq!(grab_json["has_grab_pass"].as_bool(), Some(true));
    assert_eq!(grab_json["uses_sprite_color"].as_bool(), Some(false));

    let (inc_sc_str, inc_sc_deps) = r.describe_with_deps("Tests/IncSpriteColor");
    let inc_sc_json: serde_json::Value = serde_json::from_str(&inc_sc_str).unwrap();
    assert_eq!(inc_sc_json["has_grab_pass"].as_bool(), Some(false));
    assert_eq!(inc_sc_json["uses_sprite_color"].as_bool(), Some(true));
    assert!(
        inc_sc_deps
            .iter()
            .any(|p| p.ends_with("HasSpriteColor.cginc"))
    );

    let (inc_plain_str, inc_plain_deps) = r.describe_with_deps("Tests/IncPlain");
    let inc_plain_json: serde_json::Value = serde_json::from_str(&inc_plain_str).unwrap();
    assert_eq!(inc_plain_json["has_grab_pass"].as_bool(), Some(false));
    assert_eq!(inc_plain_json["uses_sprite_color"].as_bool(), Some(false));
    assert!(
        inc_plain_deps
            .iter()
            .any(|p| p.ends_with("NoSpriteColor.cginc"))
    );

    // Conservative fallback: unresolved custom include reports uses_sprite_color=true.
    let inc_unres_json: serde_json::Value =
        serde_json::from_str(&r.describe("Tests/IncUnresolved")).unwrap();
    assert_eq!(inc_unres_json["uses_sprite_color"].as_bool(), Some(true));

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn kind_aware_material_lookup_resolves_texture_and_value_sharing_a_name() {
    let shader = r#"Shader "Tests/ColorAsTexture" {
        Properties {
            _Color ("Color", 2D) = "white" {}
            _Cull ("Cull", Float) = 2
        }
        SubShader {
            Pass {
                Cull [_Cull]
                CGPROGRAM
                #pragma vertex vert
                #pragma fragment frag
                float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
                fixed4 frag() : SV_Target { return 1; }
                ENDCG
            }
        }
    }"#;
    let dir = std::env::temp_dir().join(format!(
        "unbound_mat_dup_{}_{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    std::fs::write(dir.join("ColorAsTexture.shader"), shader).unwrap();

    let mut r = Resolver::new(ShaderIndex::scan(&[dir.clone()]));
    let mat = Material {
        shader: "Tests/ColorAsTexture".into(),
        properties: vec![
            ("_Color".into(), PropertyValue::Vector([1.0, 1.0, 1.0, 1.0])),
            (
                "_Color".into(),
                PropertyValue::Texture {
                    handle: 42,
                    st: [2.0, 3.0, 0.5, 0.25],
                },
            ),
            (
                "_Cull".into(),
                PropertyValue::Texture {
                    handle: 99,
                    st: [1.0, 1.0, 0.0, 0.0],
                },
            ),
            ("_Cull".into(), PropertyValue::Float(0.0)),
            ("_Buf".into(), PropertyValue::Float(1.0)),
            ("_Buf".into(), PropertyValue::Buffer(77)),
        ],
        ..Default::default()
    };

    let resolved = r.resolve(&mat);
    assert_eq!(resolved.texture_ref("_Color"), (42, "white"));
    assert_eq!(
        resolved.material.get_texture("_Color"),
        Some(&PropertyValue::Texture {
            handle: 42,
            st: [2.0, 3.0, 0.5, 0.25],
        })
    );
    assert_eq!(
        resolved.material.get_value("_Color"),
        Some(&PropertyValue::Vector([1.0, 1.0, 1.0, 1.0]))
    );
    assert_eq!(
        resolved.material.get_value("_Cull"),
        Some(&PropertyValue::Float(0.0))
    );
    assert_eq!(
        resolved.material.get_buffer_prop(PropName::intern("_Buf")),
        Some(&PropertyValue::Buffer(77))
    );
    // Render state reads the float _Cull (0 = Off), ignoring the leading texture _Cull.
    let pass = resolved.all[0].as_ref().unwrap();
    assert_eq!(pass.state.cull, 0);

    let _ = std::fs::remove_dir_all(&dir);
}
