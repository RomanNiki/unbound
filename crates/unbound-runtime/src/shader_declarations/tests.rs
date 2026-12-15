use super::*;
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};

type Provider = ShaderDeclarations;

/// A private directory in our cache (never /tmp, never a project's authored files), removed
/// with everything in it when the test ends.
struct Scratch(PathBuf);

impl Scratch {
    fn new(label: &str) -> Scratch {
        static N: AtomicUsize = AtomicUsize::new(0);
        let dir = unbound_project::cache_root().join("tests").join(format!(
            "{label}-{}-{}",
            std::process::id(),
            N.fetch_add(1, Ordering::Relaxed)
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        Scratch(dir)
    }

    fn write(&self, relative: &str, text: &str) -> PathBuf {
        let path = self.0.join(relative);
        std::fs::create_dir_all(path.parent().unwrap()).unwrap();
        std::fs::write(&path, text).unwrap();
        path
    }
}

impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

/// Every file and directory below `dir`.
fn entries(dir: &Path) -> Vec<PathBuf> {
    let mut out = Vec::new();
    let mut stack = vec![dir.to_path_buf()];
    while let Some(d) = stack.pop() {
        for e in std::fs::read_dir(&d).into_iter().flatten().flatten() {
            let p = e.path();
            if p.is_dir() {
                stack.push(p.clone());
            }
            out.push(p);
        }
    }
    out.sort();
    out
}

/// Inputs over a scratch project: its `Assets`, includes from `cg` (a directory with a
/// `UnityCG.cginc`, or one without it so the built-in sources are asked for), the given
/// built-in resources and rules. `sources` counts the calls for built-in sources and answers
/// with `cg` once `available` is set.
fn inputs(
    scratch: &Scratch,
    cg: PathBuf,
    unity_data: PathBuf,
    rules: Option<ShaderKeywordRules>,
    calls: Arc<AtomicUsize>,
    available: Arc<AtomicBool>,
) -> Inputs {
    let sources_cg = scratch.0.join("sources/CGIncludes");
    Inputs {
        project_roots: vec![scratch.0.join("Assets"), generated_shaders(&scratch.0)],
        settings: unbound_shaders::Settings {
            includes: unbound_shaders::Includes {
                project: scratch.0.clone(),
                ..Default::default()
            },
            unity_version: 6000071,
            ..Default::default()
        },
        install_cg_includes: cg,
        unity_data,
        cache_root: scratch.0.join("cache"),
        declarations_cache_dir: None,
        rules,
        release: "6000.0.71f1".into(),
        builtin_sources: Arc::new(move || {
            calls.fetch_add(1, Ordering::Relaxed);
            if available.load(Ordering::Relaxed) {
                Ok(BuiltinSources {
                    cg_includes: sources_cg.clone(),
                    shader_roots: Vec::new(),
                })
            } else {
                anyhow::bail!("offline")
            }
        }),
    }
}

const MEASURED: Option<ShaderKeywordRules> = Some(ShaderKeywordRules::Unity6000_0);

fn ask(provider: &Provider, name: &str) -> Value {
    serde_json::from_str(&provider.shader(name)).unwrap()
}

fn ask_compute(provider: &Provider, file: &Path) -> Value {
    serde_json::from_str(&provider.compute(file.to_str().unwrap())).unwrap()
}

#[test]
fn opaque_choices_keep_their_reason_and_retry_state() {
    let opaque = pass_json(
        "Opaque",
        &[],
        Err(Unknown::fixed("unreadable choices")),
        None,
        None,
        false,
        None,
        None,
        None,
    );
    assert!(opaque["keyword_sets"].is_null());
    assert_eq!(opaque["keyword_sets_reason"], "unreadable choices");
    assert_eq!(opaque["keyword_sets_transient"], false);
    let retry = pass_json(
        "Retry",
        &[],
        Err(Unknown::transient("includes unavailable")),
        Some(true),
        Some(true),
        false,
        None,
        None,
        None,
    );
    assert!(retry["keyword_sets"].is_null());
    assert_eq!(retry["keyword_sets_transient"], true);
    let empty = pass_json(
        "Empty",
        &[],
        Ok(Vec::new()),
        Some(false),
        Some(false),
        false,
        None,
        None,
        None,
    );
    assert_eq!(empty["keyword_sets"], json!([]));
    // Whether the pass declares procedural / GPU instancing: unknown, yes, no.
    assert!(opaque["procedural_instancing"].is_null());
    assert_eq!(retry["procedural_instancing"], true);
    assert_eq!(empty["procedural_instancing"], false);
    assert!(opaque["instancing"].is_null());
    assert_eq!(retry["instancing"], true);
    assert_eq!(empty["instancing"], false);
    assert_eq!(empty["keyword_sets_reason"], "");
    assert_eq!(empty["keyword_sets_transient"], false);
}

#[test]
fn opaque_and_known_empty_source_passes_are_distinct() {
    let scratch = Scratch::new("decl-opaque-choices");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/Opaque.shader",
        r#"Shader "Tests/OpaqueChoices" {
        SubShader {
            Pass { GLSLPROGRAM
                void main() { }
                ENDGLSL }
            Pass { HLSLPROGRAM
                #pragma vertex vert
                #pragma fragment frag
                float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                float4 frag() : SV_Target { return 1; }
                ENDHLSL }
        }
    }"#,
    );
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        scratch.0.join("no-install"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let answer = ask(&provider, "Tests/OpaqueChoices");
    assert_eq!(answer["subshaders_known"], true);
    let passes = &answer["subshaders"][0]["passes"];
    assert!(passes[0]["keyword_sets"].is_null());
    assert!(
        !passes[0]["keyword_sets_reason"]
            .as_str()
            .unwrap()
            .is_empty()
    );
    assert_eq!(passes[1]["keyword_sets"], json!([]));
    assert_eq!(passes[1]["keyword_sets_reason"], "");
}

#[test]
fn variant_choices_follow_each_resolved_pass_program() {
    let scratch = Scratch::new("decl-variant-choices");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/Sets.shader",
        r#"Shader "Tests/Sets" {
        SubShader {
            Pass { Name "Plain"
                HLSLPROGRAM
                #pragma vertex vert
                #pragma fragment frag
                #pragma multi_compile _ A B
                #pragma shader_feature_local __ C D
                #pragma skip_variants B
                float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                float4 frag() : SV_Target { return 1; }
                ENDHLSL
            }
            Pass { Tags { "LightMode" = "ForwardBase" }
                HLSLPROGRAM
                #pragma vertex vert
                #pragma fragment frag
                #pragma multi_compile _ FORWARD
                float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                float4 frag() : SV_Target { return 1; }
                ENDHLSL
            }
        }
    }"#,
    );
    scratch.write(
        "Assets/UseSets.shader",
        r#"Shader "Tests/UseSets" {
        SubShader { UsePass "Tests/Sets/PLAIN" }
    }"#,
    );
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        scratch.0.join("no-install"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let answer = ask(&provider, "Tests/Sets");
    assert_eq!(
        answer["subshaders"][0]["passes"][0]["keyword_sets"],
        json!([["_", "A"], ["__", "C", "D"]])
    );
    assert_eq!(
        answer["subshaders"][0]["passes"][1]["keyword_sets"],
        json!([["_", "FORWARD"]])
    );
    let used = ask(&provider, "Tests/UseSets");
    assert_eq!(
        used["subshaders"][0]["passes"][0]["keyword_sets"],
        answer["subshaders"][0]["passes"][0]["keyword_sets"]
    );
}

fn names(answer: &Value) -> Vec<String> {
    answer["keywords"]
        .as_array()
        .unwrap()
        .iter()
        .map(|k| k["name"].as_str().unwrap().to_string())
        .collect()
}

const STEREO: [&str; 4] = [
    "STEREO_INSTANCING_ON",
    "UNITY_SINGLE_PASS_STEREO",
    "STEREO_MULTIVIEW_ON",
    "STEREO_CUBEMAP_RENDER_ON",
];

fn stereo_and(rest: &[&str]) -> Vec<String> {
    STEREO.iter().chain(rest).map(|s| s.to_string()).collect()
}

#[test]
fn tags_are_stored_as_unity_stores_them() {
    let tags: std::collections::HashMap<String, String> = [
        ("LightMode", "ForwardBase"),
        ("Queue", "Geometry+5"),
        ("IgnoreProjector", "True"),
        ("DisableBatching", "LODFading"),
        ("PerformanceChecks", "False"),
        ("RenderType", "Opaque"),
    ]
    .iter()
    .map(|(k, v)| (k.to_string(), v.to_string()))
    .collect();
    let want: Vec<(String, String)> = [
        ("DisableBatching", "LodFading"),
        ("IGNOREPROJECTOR", "true"),
        ("LIGHTMODE", "FORWARDBASE"),
        ("PerformanceChecks", "False"),
        ("QUEUE", "Geometry+5"),
        ("RenderType", "Opaque"),
    ]
    .iter()
    .map(|(k, v)| (k.to_string(), v.to_string()))
    .collect();
    assert_eq!(canonical_tags(tags.iter()), want);
    // The canonical probe.Probe/KwFixed.passLightModes `ALWAYS`; a pipeline's and the vertex
    // lit modes as written (`UniversalForward`, `Vertex`).
    // Unmeasured canonical_tags preserves PrepassBase/PrepassFinal/SRPDefaultUnlit as written,
    // while measured 6000.0 rules upper-case them.
    for (raw, expected) in [
        ("PrepassBase", "PREPASSBASE"),
        ("PrepassFinal", "PREPASSFINAL"),
        ("SRPDefaultUnlit", "SRPDEFAULTUNLIT"),
    ] {
        assert_eq!(
            canonical_tags([(&"LightMode".to_string(), &raw.to_string())].into_iter()),
            vec![("LIGHTMODE".to_string(), raw.to_string())]
        );
        assert_eq!(
            canonical_tags_for_rules(
                [(&"LightMode".to_string(), &raw.to_string())].into_iter(),
                true
            ),
            vec![("LIGHTMODE".to_string(), expected.to_string())]
        );
    }
    assert_eq!(one_tag("LightMode", "Always")[0].1, "ALWAYS");
    assert_eq!(
        one_tag("LightMode", "UniversalForward")[0].1,
        "UniversalForward"
    );
    assert_eq!(one_tag("LightMode", "Vertex")[0].1, "Vertex");
}

#[test]
fn surface_options_follow_function_and_model() {
    assert_eq!(
        surface_options("CGPROGRAM\n#pragma surface surf Lambert addshadow noforwardadd\nENDCG"),
        vec!["addshadow".to_string(), "noforwardadd".to_string()]
    );
}

/// A pass's own tags leave out the SubShader's, also a tag both have; the effective tags the
/// renderer reads keep both, the pass's winning.
#[test]
fn own_pass_tags_leave_out_the_subshaders() {
    let lab = ShaderLab::parse(
        r#"Shader "Tests/OwnTags" {
            SubShader {
                Tags { "RenderType"="Opaque" "Queue"="Geometry" "LightMode"="Always" }
                Pass { Tags { "LightMode"="ForwardBase" } }
                Pass { Tags { "RenderType"="Opaque" } }
                Pass { }
            }
        }"#,
    )
    .unwrap();
    let passes = &lab.subshaders[0].passes;
    let own = |i: usize| {
        let mut t: Vec<_> = passes[i]
            .own_tags
            .iter()
            .map(|(k, v)| (k.as_str(), v.as_str()))
            .collect();
        t.sort();
        t
    };
    assert_eq!(own(0), [("LightMode", "ForwardBase")]);
    assert_eq!(own(1), [("RenderType", "Opaque")]);
    assert!(own(2).is_empty());
    assert_eq!(passes[0].states.tags["LightMode"], "ForwardBase");
    assert_eq!(passes[0].states.tags["Queue"], "Geometry");
    assert_eq!(passes[2].states.tags["LightMode"], "Always");
}

/// Installing the provider reads and creates nothing; a question about a fixed-function project
/// shader needs neither the built-in resources nor the built-in sources nor a preprocessor.
#[test]
fn installing_reads_nothing_and_questions_read_only_what_they_need() {
    let scratch = Scratch::new("decl-lazy");
    let calls = Arc::new(AtomicUsize::new(0));
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("no-includes"),
        scratch.0.join("no-install"),
        MEASURED,
        calls.clone(),
        Arc::new(AtomicBool::new(true)),
    ));
    assert!(entries(&scratch.0).is_empty(), "{:?}", entries(&scratch.0));
    assert_eq!(calls.load(Ordering::Relaxed), 0);
    assert!(provider.state.lock().unwrap().project.is_none());

    scratch.write(
        "Assets/Fixed.shader",
        r#"Shader "Tests/Fixed" { SubShader { Tags { "IgnoreProjector"="True" } Pass { Tags { "LightMode"="Always" } Color (1,1,1,1) } } }"#,
    );
    let answer = ask(&provider, "Tests/Fixed");
    assert_eq!(answer["found"], true);
    assert_eq!(answer["subshaders_known"], true);
    assert_eq!(answer["keywords_known"], true);
    assert_eq!(answer["transient"], false);
    assert_eq!(
        names(&answer),
        stereo_and(&["FOG_LINEAR", "FOG_EXP", "FOG_EXP2"])
    );
    assert_eq!(
        answer["subshaders"][0]["tags"],
        json!([["IGNOREPROJECTOR", "true"]])
    );
    assert_eq!(
        answer["subshaders"][0]["passes"][0]["tags"],
        json!([["LIGHTMODE", "ALWAYS"]])
    );
    assert_eq!(
        calls.load(Ordering::Relaxed),
        0,
        "no built-in sources were needed"
    );
    assert!(
        !scratch.0.join("cache").exists(),
        "no built-in resources were read or cached"
    );
    assert!(
        !scratch.0.join("Library").exists() && !unbound_project::unbound_dir(&scratch.0).exists(),
        "nothing was created in the project"
    );
}

/// An unmeasured release: project shaders and compute files are unknown (not empty), and not
/// transient; nothing about them is guessed.
#[test]
fn an_unmeasured_release_reports_project_spaces_unknown() {
    let scratch = Scratch::new("decl-unmeasured");
    scratch.write(
        "Assets/Fixed.shader",
        r#"Shader "Tests/Fixed" { SubShader { Pass { } } }"#,
    );
    let compute = scratch.write("Assets/Empty.compute", "#pragma kernel CSMain\n");
    let mut i = inputs(
        &scratch,
        scratch.0.join("no-includes"),
        scratch.0.join("no-install"),
        None,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(true)),
    );
    i.release = "6000.3.0f1".into();
    let provider = Provider::new(i);
    let answer = ask(&provider, "Tests/Fixed");
    assert_eq!(answer["found"], true);
    assert_eq!(answer["subshaders_known"], false);
    assert_eq!(answer["keywords_known"], false);
    assert_eq!(answer["transient"], false);
    assert!(answer["reason"].as_str().unwrap().contains("6000.3.0f1"));
    assert_eq!(answer["keywords"], json!([]));
    let answer = ask_compute(&provider, &compute);
    assert_eq!(answer["keywords_known"], false);
    assert_eq!(answer["transient"], false);
}

/// Unknown is not empty: a GLSL pass, an unresolved include, an unresolved UsePass and an
/// unknown declaration form make the space unknown; a pass that declares nothing gives a known
/// space of the stereo keywords only.
#[test]
fn failures_are_unknown_and_declaring_nothing_is_known() {
    let scratch = Scratch::new("decl-unknown");
    let cg = scratch.0.join("CGIncludes");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/Glsl.shader",
        "Shader \"Tests/Glsl\" { SubShader { Pass { GLSLPROGRAM\nvoid main() {}\nENDGLSL } } }",
    );
    scratch.write(
        "Assets/Missing.shader",
        "Shader \"Tests/Missing\" { SubShader { Pass { HLSLPROGRAM\n#pragma vertex vert\n#pragma multi_compile _ A\n#include \"Missing.hlsl\"\nENDHLSL } } }",
    );
    scratch.write(
        "Assets/UsePass.shader",
        "Shader \"Tests/UsePass\" { SubShader { UsePass \"Tests/Nowhere/MAIN\" } }",
    );
    scratch.write(
        "Assets/NewForm.shader",
        "Shader \"Tests/NewForm\" { SubShader { Pass { HLSLPROGRAM\n#pragma multi_compile_somethingnew _ B\nENDHLSL } } }",
    );
    scratch.write(
        "Assets/Empty.shader",
        "Shader \"Tests/Empty\" { SubShader { Pass { HLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\nENDHLSL } } }",
    );
    let provider = Provider::new(inputs(
        &scratch,
        cg,
        scratch.0.join("no-install"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    for name in ["Tests/Glsl", "Tests/Missing", "Tests/NewForm"] {
        let answer = ask(&provider, name);
        assert_eq!(answer["found"], true, "{name}");
        assert_eq!(answer["subshaders_known"], true, "{name}");
        assert_eq!(answer["keywords_known"], false, "{name}");
        assert_eq!(answer["transient"], false, "{name}");
        assert_eq!(answer["keywords"], json!([]), "{name}: no partial list");
    }
    let answer = ask(&provider, "Tests/UsePass");
    assert_eq!(answer["subshaders_known"], false);
    assert_eq!(answer["keywords_known"], false);
    // The UsePass shader names no project shader and the built-in resources are missing: may
    // become known, so not kept.
    assert_eq!(answer["transient"], true);
    let answer = ask(&provider, "Tests/Empty");
    assert_eq!(answer["keywords_known"], true);
    assert_eq!(names(&answer), stereo_and(&[]));
    // No project shader has the name and the built-in resources cannot be read, so it may
    // still be a built-in one: not found, and asked again later.
    let answer = ask(&provider, "Tests/Nothing");
    assert_eq!(answer["found"], false);
    assert_eq!(answer["transient"], true);
}

/// A compute file: a missing file is a transient unknown and is answered once it exists; a
/// file without declarations has a known, empty space; a changed file is answered anew (no
/// answer is kept); an unresolved include is unknown.
#[test]
fn compute_answers_follow_the_file() {
    let scratch = Scratch::new("decl-compute");
    let cg = scratch.0.join("CGIncludes");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    let provider = Provider::new(inputs(
        &scratch,
        cg,
        scratch.0.join("no-install"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let file = scratch.0.join("Assets/Kw.compute");
    let answer = ask_compute(&provider, &file);
    assert_eq!(answer["keywords_known"], false);
    assert_eq!(answer["transient"], true);

    scratch.write("Assets/Kw.compute", "#pragma kernel CSMain\n");
    let answer = ask_compute(&provider, &file);
    assert_eq!(answer["keywords_known"], true);
    assert_eq!(answer["keywords"], json!([]));

    scratch.write(
        "Assets/Kw.compute",
        "#pragma kernel CSMain\n#pragma kernel CSOther\n#pragma multi_compile _ CS_GLOBAL_A CS_GLOBAL_B\n#pragma multi_compile_local _ CS_LOCAL\n#pragma dynamic_branch CS_DYN\n#pragma multi_compile _ LIGHTMAP_ON\n",
    );
    let answer = ask_compute(&provider, &file);
    assert_eq!(answer["keywords_known"], true);
    // The canonical compute.space.keywordNames.
    assert_eq!(
        names(&answer),
        [
            "CS_LOCAL",
            "CS_GLOBAL_A",
            "CS_GLOBAL_B",
            "CS_DYN",
            "LIGHTMAP_ON"
        ]
    );
    assert_eq!(answer["keywords"][0]["local"], true);
    assert_eq!(answer["keywords"][3]["dynamic"], true);

    scratch.write(
        "Assets/Kw.compute",
        "#pragma kernel CSMain\n#include \"Missing.hlsl\"\n",
    );
    let answer = ask_compute(&provider, &file);
    assert_eq!(answer["keywords_known"], false);
    assert_eq!(answer["transient"], false);
    assert_eq!(answer["keywords"], json!([]));
}

/// Without the install's includes the built-in sources are asked for; while they are not
/// available the space is a transient unknown, and it becomes known when they are.
#[test]
fn an_unavailable_input_recovers() {
    let scratch = Scratch::new("decl-recover");
    scratch.write("sources/CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/Hlsl.shader",
        "Shader \"Tests/Hlsl\" { SubShader { Pass { HLSLPROGRAM\n#pragma multi_compile _ HLSL_A\n#pragma shader_feature_local HLSL_LOCAL\nENDHLSL } } }",
    );
    let calls = Arc::new(AtomicUsize::new(0));
    let available = Arc::new(AtomicBool::new(false));
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("no-includes"),
        scratch.0.join("no-install"),
        MEASURED,
        calls.clone(),
        available.clone(),
    ));
    let answer = ask(&provider, "Tests/Hlsl");
    assert_eq!(answer["keywords_known"], false);
    assert_eq!(answer["transient"], true);
    assert_eq!(answer["subshaders_known"], true);
    assert_eq!(calls.load(Ordering::Relaxed), 1);
    let again = ask(&provider, "Tests/Hlsl");
    assert_eq!(again["transient"], true);
    assert_eq!(
        calls.load(Ordering::Relaxed),
        1,
        "a failure backs off across questions"
    );

    available.store(true, Ordering::Relaxed);
    {
        let mut state = provider.state.lock().unwrap();
        let retry_at = state.sources_failed.as_ref().unwrap().0 + SOURCE_RETRY_DELAY;
        assert!(state.sources_at(&provider.inputs, retry_at).is_ok());
    }
    let answer = ask(&provider, "Tests/Hlsl");
    assert_eq!(answer["keywords_known"], true);
    assert_eq!(answer["transient"], false);
    // The canonical probe.Probe/KwHlsl.space.keywordNames and flags.
    assert_eq!(names(&answer), stereo_and(&["HLSL_A", "HLSL_LOCAL"]));
    assert_eq!(answer["keywords"][4]["local"], false);
    assert_eq!(answer["keywords"][5]["local"], true);
    let _ = ask(&provider, "Tests/Hlsl");
    assert_eq!(calls.load(Ordering::Relaxed), 2, "found once, then kept");
}

/// Questions from many threads at once get the same complete answers.
#[test]
fn concurrent_questions_get_whole_answers() {
    let scratch = Scratch::new("decl-threads");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/Hlsl.shader",
        "Shader \"Tests/Hlsl\" { SubShader { Pass { HLSLPROGRAM\n#pragma multi_compile _ HLSL_A\nENDHLSL } } }",
    );
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        scratch.0.join("no-install"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let first = provider.shader("Tests/Hlsl");
    std::thread::scope(|scope| {
        let handles: Vec<_> = (0..8)
            .map(|_| scope.spawn(|| provider.shader("Tests/Hlsl")))
            .collect();
        for h in handles {
            assert_eq!(h.join().unwrap(), first);
        }
    });
}

/// The probe's own shaders and compute file (read in place, never written) against the canonical
/// tests/projects/shaderkeywords answers, with the installed 6000.0.71f1's includes and built-in
/// resources (skipped without the install).
#[test]
fn probe_shaders_match_the_canonical_reference() {
    let Some(data) = unbound_project::install::installed_data("6000.0.71f1") else {
        eprintln!("no 6000.0.71f1 install: skipped");
        return;
    };
    if !data.join("CGIncludes/UnityCG.cginc").is_file() {
        eprintln!("no 6000.0.71f1 includes: skipped");
        return;
    }
    let probe = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/shaderkeywords");
    let scratch = Scratch::new("decl-probe");
    let mut i = inputs(
        &scratch,
        data.join("CGIncludes"),
        data.clone(),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    );
    i.project_roots = vec![probe.join("Assets")];
    i.settings.includes.project = probe.clone();
    let provider = Provider::new(i);
    let reference: std::collections::HashMap<String, Value> =
        std::fs::read_to_string(probe.join("Reference/unity-6000.0.71f1.jsonl"))
            .unwrap()
            .lines()
            .map(|l| {
                let v: Value = serde_json::from_str(l).unwrap();
                (v["k"].as_str().unwrap().to_string(), v["v"].clone())
            })
            .collect();
    for shader in [
        "Probe/KwForms",
        "Probe/KwPlain",
        "Probe/KwHlsl",
        "Probe/KwSurface",
        "Probe/KwFixed",
    ] {
        let answer = ask(&provider, shader);
        let key = |k: &str| &reference[&format!("probe.{shader}.{k}")];
        assert_eq!(answer["found"], true, "{shader}");
        assert_eq!(
            answer["keywords_known"], true,
            "{shader}: {}",
            answer["reason"]
        );
        assert_eq!(
            answer["subshaders_known"], true,
            "{shader}: {}",
            answer["reason"]
        );
        assert_eq!(
            json!(names(&answer)),
            *key("space.keywordNames"),
            "{shader}"
        );
        for (k, want) in answer["keywords"]
            .as_array()
            .unwrap()
            .iter()
            .zip(key("space.keywords").as_array().unwrap())
        {
            assert_eq!(
                k["local"].as_bool().unwrap(),
                !want["isOverridable"].as_bool().unwrap(),
                "{shader} {k}"
            );
            assert_eq!(k["dynamic"], want["isDynamic"], "{shader} {k}");
        }
        let subs = answer["subshaders"].as_array().unwrap();
        assert_eq!(json!(subs.len()), *key("subshaderCount"), "{shader}");
        let counts: Vec<String> = subs
            .iter()
            .map(|s| s["passes"].as_array().unwrap().len().to_string())
            .collect();
        assert_eq!(json!(counts), *key("passCountInSubshader"), "{shader}");
        // LODs from the probe sources (the Fallback Unlit/Color's as serialized); the device runs
        // every SubShader (KwForms's `#include_with_pragmas` file limits no device).
        let (lods, runs): (&[u64], &[Value]) = match shader {
            "Probe/KwForms" => (
                &[300, 0, 100][..],
                &[json!(true), json!(true), json!(true)][..],
            ),
            "Probe/KwFixed" => (
                &[400, 200, 100][..],
                &[json!(true), json!(true), json!(true)][..],
            ),
            _ => (&[0][..], &[json!(true)][..]),
        };
        assert_eq!(
            subs.iter()
                .map(|s| s["lod"].as_u64().unwrap())
                .collect::<Vec<_>>(),
            lods,
            "{shader}"
        );
        assert_eq!(
            subs.iter().map(|s| s["runs"].clone()).collect::<Vec<_>>(),
            runs,
            "{shader}"
        );
        let tag = |tags: &Value, name: &str| {
            tags.as_array()
                .unwrap()
                .iter()
                .find(|t| t[0].as_str().unwrap().eq_ignore_ascii_case(name))
                .map(|t| t[1].as_str().unwrap().to_string())
        };
        let mut modes = Vec::new();
        let mut sub_tags = Vec::new();
        for (s, sub) in subs.iter().enumerate() {
            for t in [
                "RenderType",
                "Queue",
                "RenderPipeline",
                "ProbeTag",
                "IgnoreProjector",
                "PreviewType",
                "DisableBatching",
                "LightMode",
            ] {
                if let Some(v) = tag(&sub["tags"], t) {
                    sub_tags.push(format!("{s}:{t}={v}"));
                }
            }
            for (p, pass) in sub["passes"].as_array().unwrap().iter().enumerate() {
                modes.push(format!(
                    "{s}.{p}:{}",
                    tag(&pass["tags"], "LightMode").unwrap_or("-".into())
                ));
            }
        }
        assert_eq!(json!(sub_tags), *key("subshaderTags"), "{shader}");
        assert_eq!(json!(modes), *key("passLightModes"), "{shader}");
    }
    let compute = ask_compute(&provider, &probe.join("Assets/Resources/KwCompute.compute"));
    assert_eq!(
        json!(names(&compute)),
        reference["compute.space.keywordNames"]
    );
    // The canonical's undeclared names are not in the spaces.
    let forms = names(&ask(&provider, "Probe/KwForms"));
    for absent in ["D3D_ONLY", "PLAIN_INCLUDE_KW", "GLOBAL_B"] {
        assert!(!forms.iter().any(|n| n == absent), "{absent}");
    }
}

/// Every built-in shader whose source Unity publishes, read as a project shader: its keyword
/// space against the one Unity serialized for it (6000.0.71f1 installed, its built-in shader
/// sources in the global cache; skipped otherwise). Offline evidence for the source rules on
/// Unity's own shaders, not a proof for every project shader.
#[test]
fn builtin_sources_declare_the_keywords_unity_lists() {
    let Some(data) = unbound_project::install::installed_data("6000.0.71f1") else {
        eprintln!("skipped: no 6000.0.71f1 install");
        return;
    };
    let Some(sources) =
        unbound_project::builtin_shaders::BuiltinShaders::cached("6000.0.71f1".parse().unwrap())
            .unwrap()
    else {
        eprintln!("skipped: no 6000.0.71f1 built-in shader sources");
        return;
    };
    let sources = sources.root;
    let scratch = Scratch::new("decl-builtin-sources");
    let builtin = unbound_assets::builtin_shaders::declarations(&data, &scratch.0).unwrap();
    let mut i = inputs(
        &scratch,
        sources.join("CGIncludes"),
        data.clone(),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    );
    i.project_roots = ["DefaultResourcesExtra", "DefaultResources"]
        .iter()
        .map(|d| sources.join(d))
        .collect();
    let provider = Provider::new(i);
    let all = ShaderIndex::scan(&provider.inputs.project_roots).names();
    let (mut same, mut differ, mut unknown) = (0, Vec::new(), Vec::new());
    for name in all {
        let Some(want) = builtin.get(&name) else {
            continue;
        };
        let answer = ask(&provider, &name);
        let got: Vec<(String, bool, bool)> = answer["keywords"]
            .as_array()
            .unwrap()
            .iter()
            .map(|k| {
                (
                    k["name"].as_str().unwrap().to_string(),
                    k["local"].as_bool().unwrap(),
                    k["dynamic"].as_bool().unwrap(),
                )
            })
            .collect();
        let want: Vec<(String, bool, bool)> = want
            .keywords
            .iter()
            .map(|k| (k.name.clone(), k.local, k.dynamic))
            .collect();
        if answer["keywords_known"] != true {
            assert!(
                got.is_empty(),
                "{name}: unknown space must not expose a partial list"
            );
            assert!(
                !answer["reason"].as_str().unwrap().is_empty(),
                "{name}: unknown requires a reason"
            );
            unknown.push(format!("{name}: {}", answer["reason"]));
        } else if got == want {
            same += 1;
        } else {
            differ.push(format!(
                "{name} ({})\n  unity   {want:?}\n  unbound {got:?}",
                answer["reason"]
            ));
        }
    }
    eprintln!(
        "{same} known exact, {} unknown, {} KNOWN WRONG\nunknown:\n{}\nknown wrong:\n{}",
        unknown.len(),
        differ.len(),
        unknown.join("\n"),
        differ.join("\n")
    );
    // Coverage includes every reported unsupported form, never counted as an exact match.
    // The five canonical project shaders above must still remain known and exact.
    assert!(same + unknown.len() > 100, "insufficient source coverage");
    assert!(same > 0, "no source space was known");
    assert!(differ.is_empty(), "{} differ", differ.len());
}

#[test]
fn an_unreadable_project_fallback_never_becomes_a_partial_known_answer() {
    let scratch = Scratch::new("decl-fallback-unreadable");
    scratch.write(
        "Assets/A.shader",
        r#"Shader "Tests/A" { SubShader { Pass { } } Fallback "Tests/B" }"#,
    );
    let b = scratch.write(
        "Assets/B.shader",
        r#"Shader "Tests/B" { SubShader { Pass { } } }"#,
    );
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("no-includes"),
        scratch.0.join("no-install"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    provider.state.lock().unwrap().project(&provider.inputs);
    std::fs::remove_file(&b).unwrap();
    let answer = ask(&provider, "Tests/A");
    assert_eq!(answer["subshaders_known"], false);
    assert_eq!(answer["subshaders"], json!([]));
    assert_eq!(answer["keywords_known"], false);
    assert_eq!(answer["keywords"], json!([]));
    assert_eq!(answer["transient"], true);
    scratch.write(
        "Assets/B.shader",
        r#"Shader "Tests/B" { SubShader { Pass { } } }"#,
    );
    let answer = ask(&provider, "Tests/A");
    assert_eq!(answer["subshaders_known"], true);
    assert_eq!(answer["subshaders"].as_array().unwrap().len(), 2);
}

#[test]
fn serialized_builtins_do_not_enable_unmeasured_release_rules() {
    let scratch = Scratch::new("decl-unmeasured-builtin");
    let data = scratch.0.join("install");
    scratch.write("install/Resources/unity_builtin_extra", "stand-in");
    scratch.write("install/Resources/unity default resources", "stand-in");
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("no-includes"),
        data.clone(),
        None,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let mut map = DeclarationMap::new();
    map.insert("Standard".into(), Builtin::default());
    let seen = stamp(&unbound_assets::builtin_shaders::declaration_sources(&data)).unwrap();
    provider.state.lock().unwrap().builtin = Some((Arc::new(map), seen));
    let answer = ask(&provider, "Standard");
    assert_eq!(answer["found"], true);
    assert_eq!(answer["keywords_known"], false);
    assert_eq!(answer["subshaders_known"], false);
    assert_eq!(answer["transient"], false);
    assert!(answer["reason"].as_str().unwrap().contains("not measured"));
}

/// A Fallback chain's keywords join the shader's own space after them, in the chain's order;
/// a name the shader declares keeps its own flags (canonical tests/projects/graphicsgaps
/// keywords.Probe/KwOwn, KwPlain).
#[test]
fn fallback_keywords_follow_the_shaders_own() {
    let scratch = Scratch::new("decl-fallback-space");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write("Assets/Own.shader", "Shader \"Tests/Own\" { SubShader { Pass { HLSLPROGRAM\n#pragma multi_compile_local _ A_ON\n#pragma shader_feature B_ON\nENDHLSL } } Fallback \"Tests/Fall\" }");
    scratch.write("Assets/Plain.shader", "Shader \"Tests/Plain\" { SubShader { Pass { HLSLPROGRAM\nENDHLSL } } Fallback \"Tests/Fall\" }");
    scratch.write("Assets/Fall.shader", "Shader \"Tests/Fall\" { SubShader { Pass { HLSLPROGRAM\n#pragma multi_compile _ C_ON\n#pragma shader_feature_local B_ON\n#pragma dynamic_branch D_ON\nENDHLSL } } Fallback \"Tests/Fall2\" }");
    scratch.write("Assets/Fall2.shader", "Shader \"Tests/Fall2\" { SubShader { Pass { HLSLPROGRAM\n#pragma multi_compile_local _ E_ON\nENDHLSL } } }");
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        scratch.0.join("no-install"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let space = |name: &str| {
        let answer = ask(&provider, name);
        assert_eq!(answer["keywords_known"], true, "{name}: {answer}");
        answer["keywords"]
            .as_array()
            .unwrap()
            .iter()
            .skip(4)
            .map(|k| {
                format!(
                    "{}{}{}",
                    k["name"].as_str().unwrap(),
                    if k["local"] == true { ":l" } else { "" },
                    if k["dynamic"] == true { ":d" } else { "" }
                )
            })
            .collect::<Vec<_>>()
    };
    assert_eq!(
        space("Tests/Own"),
        ["B_ON", "A_ON:l", "C_ON", "D_ON:d", "E_ON:l"]
    );
    assert_eq!(space("Tests/Plain"), ["C_ON", "D_ON:d", "B_ON:l", "E_ON:l"]);
    assert_eq!(space("Tests/Fall"), ["C_ON", "D_ON:d", "B_ON:l", "E_ON:l"]);
}

#[test]
fn surface_options_and_fog_are_not_partial_known_spaces() {
    let scratch = Scratch::new("decl-unsupported-space");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write("Assets/Surface.shader", "Shader \"Tests/SurfaceOptions\" { SubShader { CGPROGRAM\n#pragma surface surf Lambert dualforward\nENDCG } }");
    scratch.write(
        "Assets/FogOff.shader",
        r#"Shader "Tests/FogOff" { SubShader { Fog { Mode Off } Pass { Color (1,1,1,1) } } }"#,
    );
    scratch.write(
        "Assets/FogGlobal.shader",
        r#"Shader "Tests/FogGlobal" { SubShader { Fog { Mode Global } Pass { Color (1,1,1,1) } } }"#,
    );
    scratch.write(
        "Assets/FogUnrecognized.shader",
        r#"Shader "Tests/FogUnrecognized" { SubShader { Fog { Mode Bogus } Pass { Color (1,1,1,1) } } }"#,
    );
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        scratch.0.join("no-install"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    for name in ["Tests/SurfaceOptions", "Tests/FogUnrecognized"] {
        let answer = ask(&provider, name);
        assert_eq!(answer["keywords_known"], false, "{name}: {answer}");
        assert_eq!(answer["keywords"], json!([]), "{name}");
        assert!(!answer["reason"].as_str().unwrap().is_empty(), "{name}");
    }
    let fog_off = ask(&provider, "Tests/FogOff");
    assert_eq!(fog_off["keywords_known"], true, "Tests/FogOff: {fog_off}");
    let fog_off_names: Vec<&str> = fog_off["keywords"]
        .as_array()
        .unwrap()
        .iter()
        .map(|k| k["name"].as_str().unwrap())
        .collect();
    assert_eq!(
        fog_off_names,
        [
            "STEREO_INSTANCING_ON",
            "UNITY_SINGLE_PASS_STEREO",
            "STEREO_MULTIVIEW_ON",
            "STEREO_CUBEMAP_RENDER_ON",
        ]
    );
    let fog_global = ask(&provider, "Tests/FogGlobal");
    assert_eq!(
        fog_global["keywords_known"], true,
        "Tests/FogGlobal: {fog_global}"
    );
    let fog_global_names: Vec<&str> = fog_global["keywords"]
        .as_array()
        .unwrap()
        .iter()
        .map(|k| k["name"].as_str().unwrap())
        .collect();
    assert!(fog_global_names.contains(&"FOG_LINEAR"));
    assert!(fog_global_names.contains(&"FOG_EXP"));
    assert!(fog_global_names.contains(&"FOG_EXP2"));
    assert_eq!(
        ask(&provider, "Tests/SurfaceOptions")["subshaders_known"],
        false
    );
}

#[test]
fn measured_surface_options_report_known_spaces_and_passes() {
    let scratch = Scratch::new("decl-measured-surface-options");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write("CGIncludes/HLSLSupport.cginc", "// stand-in\n");
    scratch.write("CGIncludes/UnityShaderVariables.cginc", "// stand-in\n");
    scratch.write("CGIncludes/UnityShaderUtilities.cginc", "// stand-in\n");
    scratch.write(
        "Assets/NoFog.shader",
        "Shader \"Tests/SurfNoFog\" { SubShader { CGPROGRAM\n#pragma surface surf Lambert nofog\nENDCG } }",
    );
    scratch.write(
        "Assets/FullShadows.shader",
        "Shader \"Tests/SurfFullShadows\" { SubShader { CGPROGRAM\n#pragma surface surf Lambert fullforwardshadows\nENDCG } }",
    );
    scratch.write(
        "Assets/NoDirLm.shader",
        "Shader \"Tests/SurfNoDirLm\" { SubShader { CGPROGRAM\n#pragma surface surf Lambert nodirlightmap\nENDCG } }",
    );
    scratch.write(
        "Assets/AlphaFade.shader",
        "Shader \"Tests/SurfAlphaFade\" { SubShader { CGPROGRAM\n#pragma surface surf Lambert alpha:fade\nENDCG } }",
    );
    scratch.write(
        "Assets/Combined.shader",
        "Shader \"Tests/SurfCombined\" { SubShader { CGPROGRAM\n#pragma surface surf Lambert nofog fullforwardshadows nodirlightmap alpha:fade\nENDCG } }",
    );
    scratch.write(
        "Assets/NoFwdAdd.shader",
        "Shader \"Tests/SurfNoFwdAdd\" { SubShader { CGPROGRAM\n#pragma surface surf Lambert noforwardadd\nENDCG } }",
    );
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        scratch.0.join("no-install"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let kw_names = |ans: &Value| -> Vec<String> {
        ans["keywords"]
            .as_array()
            .unwrap()
            .iter()
            .map(|k| k["name"].as_str().unwrap().to_string())
            .collect()
    };

    let nofog = ask(&provider, "Tests/SurfNoFog");
    assert_eq!(nofog["keywords_known"], true, "{nofog}");
    assert_eq!(nofog["subshaders_known"], true, "{nofog}");
    assert_eq!(
        nofog["subshaders"][0]["passes"].as_array().unwrap().len(),
        4
    );
    assert!(!kw_names(&nofog).iter().any(|k| k.starts_with("FOG_")));

    let full = ask(&provider, "Tests/SurfFullShadows");
    assert_eq!(full["keywords_known"], true, "{full}");
    assert_eq!(full["subshaders_known"], true, "{full}");
    assert!(kw_names(&full).iter().any(|k| k == "SHADOWS_DEPTH"));
    assert!(kw_names(&full).iter().any(|k| k == "SHADOWS_CUBE"));

    let nodir = ask(&provider, "Tests/SurfNoDirLm");
    assert_eq!(nodir["keywords_known"], true, "{nodir}");
    assert_eq!(nodir["subshaders_known"], true, "{nodir}");
    assert!(!kw_names(&nodir).iter().any(|k| k == "DIRLIGHTMAP_COMBINED"));

    let fade = ask(&provider, "Tests/SurfAlphaFade");
    assert_eq!(fade["keywords_known"], true, "{fade}");
    assert_eq!(fade["subshaders_known"], true, "{fade}");
    assert_eq!(fade["subshaders"][0]["passes"].as_array().unwrap().len(), 3);
    assert!(!kw_names(&fade).iter().any(|k| k == "SHADOWS_SCREEN"));
    assert!(!kw_names(&fade).iter().any(|k| k == "SHADOWS_SHADOWMASK"));
    assert!(!kw_names(&fade).iter().any(|k| k == "UNITY_HDR_ON"));

    let combined = ask(&provider, "Tests/SurfCombined");
    assert_eq!(combined["keywords_known"], true, "{combined}");
    assert_eq!(
        combined["subshaders"][0]["passes"]
            .as_array()
            .unwrap()
            .len(),
        3
    );
    assert!(!kw_names(&combined).iter().any(|k| k == "SHADOWS_DEPTH"));
    assert!(!kw_names(&combined).iter().any(|k| k.starts_with("FOG_")));
    assert!(
        !kw_names(&combined)
            .iter()
            .any(|k| k == "DIRLIGHTMAP_COMBINED")
    );

    let no_add = ask(&provider, "Tests/SurfNoFwdAdd");
    assert_eq!(no_add["keywords_known"], true, "{no_add}");
    assert_eq!(
        no_add["subshaders"][0]["passes"].as_array().unwrap().len(),
        3
    );
    assert!(!kw_names(&no_add).iter().any(|k| k == "POINT"));
}

#[test]
fn lit_fixed_function_spaces_and_their_fallbacks_are_unknown() {
    let scratch = Scratch::new("decl-fixed-lighting");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/Lit.shader",
        r#"Shader "Tests/Lit" { SubShader { Lighting On Pass { Color (1,1,1,1) } } }"#,
    );
    scratch.write("Assets/Fallback.shader", r#"Shader "Tests/LitFallback" { SubShader { Pass { Color (1,1,1,1) } } Fallback "Tests/Lit" }"#);
    scratch.write(
        "Assets/Unlit.shader",
        r#"Shader "Tests/Unlit" { SubShader { Lighting Off Pass { Color (1,1,1,1) } } }"#,
    );
    scratch.write("Assets/Program.shader", "Shader \"Tests/LitProgram\" { SubShader { Lighting On Pass { HLSLPROGRAM\n#pragma vertex vert\n#pragma fragment frag\nENDHLSL } } }");
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        scratch.0.join("no-install"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    for name in ["Tests/Lit", "Tests/LitFallback"] {
        let answer = ask(&provider, name);
        assert_eq!(answer["keywords_known"], false, "{name}: {answer}");
        assert_eq!(answer["keywords"], json!([]));
        assert!(answer["reason"].as_str().unwrap().contains("Lighting On"));
    }
    for name in ["Tests/Unlit", "Tests/LitProgram"] {
        assert_eq!(ask(&provider, name)["keywords_known"], true, "{name}");
    }
}

/// A built-in shader's `UsePass` passes the reader resolved are ordinary passes with the named
/// pass's name and tags (canonical builtin.Nature/Terrain/*.passLightModes `Picking`). One it
/// could not resolve makes the SubShaders unknown, also through another shader's Fallback, never
/// a pass without tags; the keyword space stays known.
#[test]
fn unresolved_builtin_use_passes_are_unknown_not_tagless() {
    use unbound_assets::builtin_shaders::{DeclaredPass, DeclaredSubShader};
    let scratch = Scratch::new("decl-builtin-use-pass");
    let data = scratch.0.join("install");
    scratch.write("install/Resources/unity_builtin_extra", "stand-in");
    scratch.write("install/Resources/unity default resources", "stand-in");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/FallsBack.shader",
        r#"Shader "Tests/FallsBack" { SubShader { Pass { } } Fallback "Tests/Unresolved" }"#,
    );
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        data.clone(),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let pass = |name: &str, light_mode: &str, use_pass: &str| DeclaredPass {
        name: name.into(),
        tags: vec![("LIGHTMODE".into(), light_mode.into())],
        use_pass: use_pass.into(),
        is_grab_pass: false,
    };
    let shader = |passes: Vec<DeclaredPass>| Builtin {
        subshaders: vec![DeclaredSubShader {
            tags: Vec::new(),
            passes,
            lod: 0,
        }],
        ..Default::default()
    };
    let mut map = DeclarationMap::new();
    map.insert(
        "Tests/Resolved".into(),
        shader(vec![
            pass("FORWARD", "FORWARDBASE", ""),
            pass("Picking", "Picking", ""),
        ]),
    );
    map.insert(
        "Tests/Unresolved".into(),
        shader(vec![
            pass("FORWARD", "FORWARDBASE", ""),
            DeclaredPass {
                use_pass: "Hidden/Nowhere/PASS".into(),
                ..Default::default()
            },
        ]),
    );
    let seen = stamp(&unbound_assets::builtin_shaders::declaration_sources(&data)).unwrap();
    provider.state.lock().unwrap().builtin = Some((Arc::new(map), seen));

    let resolved = ask(&provider, "Tests/Resolved");
    assert_eq!(resolved["subshaders_known"], true, "{resolved}");
    assert_eq!(
        resolved["subshaders"][0]["passes"][1],
        json!({ "name": "Picking", "tags": [["LIGHTMODE", "Picking"]], "is_grab_pass": false, "source_code": null, "stages": null, "stage_keywords": null, "keyword_sets": null, "keyword_sets_reason": "serialized built-in variant choices are not read", "keyword_sets_transient": false, "procedural_instancing": false, "instancing": false })
    );

    let unresolved = ask(&provider, "Tests/Unresolved");
    assert_eq!(unresolved["found"], true);
    assert_eq!(unresolved["subshaders_known"], false, "{unresolved}");
    assert_eq!(unresolved["subshaders"], json!([]));
    assert_eq!(unresolved["keywords_known"], true);
    assert_eq!(unresolved["transient"], false);
    assert!(
        unresolved["reason"]
            .as_str()
            .unwrap()
            .contains("UsePass \"Hidden/Nowhere/PASS\" names no pass"),
        "{unresolved}"
    );

    let falls_back = ask(&provider, "Tests/FallsBack");
    assert_eq!(falls_back["subshaders_known"], false, "{falls_back}");
    assert!(
        falls_back["reason"]
            .as_str()
            .unwrap()
            .contains("Hidden/Nowhere/PASS"),
        "{falls_back}"
    );
}

/// An `#include_with_pragmas` leaves pragmas unread; other lines do not.
#[test]
fn unread_pragmas_are_include_with_pragmas() {
    for unread in [
        "#include_with_pragmas \"Pragmas.cginc\"",
        "  # include_with_pragmas\t\"Pragmas.hlsl\"",
    ] {
        assert!(unread_pragmas(&format!("a\n{unread}\nb")), "{unread}");
    }
    for plain in [
        "#pragma only_renderers d3d11",
        "#pragma exclude_renderers gles",
        "#include_with_pragmasX",
        "// #include_with_pragmas \"P.cginc\"",
        "#include \"UnityCG.cginc\"",
        "",
    ] {
        assert!(!unread_pragmas(plain), "{plain}");
    }
}

/// Every SubShader carries its `LOD` (0 without one) and whether the device runs it, in the
/// merged order: own, then the Fallback chain's, a built-in Fallback's LOD from its serialized
/// form and always run. One whose every pass the device drops is not among them; for GLSL, or one
/// left without passes by a dropped `UsePass`, whether the device runs it is not known. Shader.passCount picks by them
/// (managed ShaderPassCountTests).
#[test]
fn a_pass_the_device_does_not_run_is_not_among_the_passes() {
    let scratch = Scratch::new("decl-dropped");
    let data = scratch.0.join("install");
    scratch.write("install/Resources/unity_builtin_extra", "stand-in");
    scratch.write("install/Resources/unity default resources", "stand-in");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    // The pass is excluded for the default device of either host OS in tests (OpenGL Core on
    // Linux, Metal on macOS: graphics_device::get).
    scratch.write(
        "Assets/Dropped.shader",
        "Shader \"Tests/Dropped\" {\n\
         SubShader { Pass { Name \"FORWARD\" HLSLPROGRAM\n#pragma multi_compile _ KW_FIRST\n#pragma vertex vert\nENDHLSL } Pass { Name \"GBUFFER\" Tags { \"LightMode\"=\"UniversalGBuffer\" } HLSLPROGRAM\n#pragma exclude_renderers gles3 glcore metal\n#pragma multi_compile _ KW_GBUFFER_ONLY\n#pragma vertex vert\nENDHLSL } Pass { Name \"META\" HLSLPROGRAM\n#pragma multi_compile_local _ KW_LAST\n#pragma vertex vert\nENDHLSL } }\n\
         SubShader { Pass { Name \"OTHER\" } UsePass \"Tests/Dropped/GBUFFER\" }\n}",
    );
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        data,
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let answer = ask(&provider, "Tests/Dropped");
    assert_eq!(answer["subshaders_known"], true, "{answer}");
    let subs = answer["subshaders"].as_array().unwrap();
    let names = |s: &Value| {
        s["passes"]
            .as_array()
            .unwrap()
            .iter()
            .map(|p| p["name"].as_str().unwrap().to_string())
            .collect::<Vec<_>>()
    };
    assert_eq!(names(&subs[0]), ["FORWARD", "META"]);
    assert_eq!(names(&subs[1]), ["OTHER"]);
    // A SubShader that lost a pass, or a UsePass of one, runs with the rest.
    assert_eq!(subs[0]["runs"], true);
    assert_eq!(subs[1]["runs"], true);
    // The keyword space is every declared pass's, the dropped one's and its UsePass's included.
    assert_eq!(answer["keywords_known"], true, "{answer}");
    // In declaration order, the dropped pass's keyword where it is declared.
    let mine: Vec<&str> = answer["keywords"]
        .as_array()
        .unwrap()
        .iter()
        .filter_map(|k| k["name"].as_str())
        .filter(|n| n.starts_with("KW_"))
        .collect();
    assert_eq!(mine, ["KW_FIRST", "KW_GBUFFER_ONLY", "KW_LAST"], "{answer}");

    // A runnable UsePass (project or built-in) sharing a dropped built-in LightMode with an
    // excluded pass in the same SubShader is also dropped from declaration queries.
    let scratch2 = Scratch::new("decl-usepass-sibling");
    let data2 = scratch2.0.join("install");
    scratch2.write("install/Resources/unity_builtin_extra", "stand-in");
    scratch2.write("install/Resources/unity default resources", "stand-in");
    scratch2.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch2.write(
        "Assets/Donor.shader",
        "Shader \"Tests/DonorPB\" { \
         SubShader { Pass { Name \"UNRELATED\" Tags { \"LightMode\"=\"CustomOther\" } } } \
         SubShader { Tags { \"LightMode\"=\"PrepassBase\" } Pass { Name \"PB\" } } }",
    );
    scratch2.write(
        "Assets/MixedUp.shader",
        "Shader \"Tests/MixedUpDecl\" { SubShader {\n\
         Pass { Name \"DropPB\" Tags { \"LightMode\"=\"PrepassBase\" } HLSLPROGRAM\n#pragma only_renderers d3d11\n#pragma vertex vert\nENDHLSL }\n\
         UsePass \"Tests/DonorPB/PB\"\n\
         UsePass \"Tests/BuiltinPB/BUILTINPB\"\n\
         Pass { Name \"KeepPF\" Tags { \"LightMode\"=\"PrepassFinal\" } }\n\
         } }",
    );
    let provider2 = Provider::new(inputs(
        &scratch2,
        scratch2.0.join("CGIncludes"),
        data2.clone(),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let mut map2 = unbound_assets::builtin_shaders::DeclarationMap::new();
    map2.insert(
        "Tests/BuiltinPB".into(),
        unbound_assets::builtin_shaders::Declarations {
            subshaders: vec![unbound_assets::builtin_shaders::DeclaredSubShader {
                tags: Vec::new(),
                passes: vec![unbound_assets::builtin_shaders::DeclaredPass {
                    name: "BUILTINPB".into(),
                    tags: vec![("LIGHTMODE".into(), "PREPASSBASE".into())],
                    use_pass: String::new(),
                    is_grab_pass: false,
                }],
                lod: 0,
            }],
            ..Default::default()
        },
    );
    let seen2 = stamp(&unbound_assets::builtin_shaders::declaration_sources(
        &data2,
    ))
    .unwrap();
    provider2.state.lock().unwrap().builtin = Some((Arc::new(map2), seen2));
    let ans2 = ask(&provider2, "Tests/MixedUpDecl");
    assert_eq!(ans2["subshaders_known"], true, "{ans2}");
    let subs2 = ans2["subshaders"].as_array().unwrap();
    assert_eq!(names(&subs2[0]), ["KeepPF"], "{ans2}");

    // Duplicate pass names in a donor SubShader expand all matches in order with each pass's own
    // program metadata, and a chained UsePass in SubShader 0 takes precedence over a direct pass
    // in SubShader 1 for both tags and program metadata.
    scratch2.write(
        "Assets/DupDonor.shader",
        "Shader \"Tests/DupDonorDecl\" { SubShader { \
         Pass { Name \"DUP\" Tags { \"LightMode\"=\"First\" } HLSLPROGRAM\n#pragma multi_compile _ KW_DUP_FIRST\n#pragma vertex vert\nENDHLSL } \
         Pass { Name \"DUP\" Tags { \"LightMode\"=\"Second\" } HLSLPROGRAM\n#pragma multi_compile _ KW_DUP_SECOND\n#pragma vertex vert\nENDHLSL } } }",
    );
    scratch2.write(
        "Assets/DupUser.shader",
        "Shader \"Tests/DupUserDecl\" { SubShader { UsePass \"Tests/DupDonorDecl/DUP\" } }",
    );
    scratch2.write(
        "Assets/ChainLeaf.shader",
        "Shader \"Tests/ChainLeafDecl\" { SubShader { Pass { Name \"CH\" Tags { \"LightMode\"=\"FromLeaf\" } HLSLPROGRAM\n#pragma multi_compile _ KW_CHAIN_LEAF\n#pragma vertex vert\nENDHLSL } } }",
    );
    scratch2.write(
        "Assets/ChainMid.shader",
        "Shader \"Tests/ChainMidDecl\" { \
         SubShader { UsePass \"Tests/ChainLeafDecl/CH\" } \
         SubShader { Pass { Name \"CH\" Tags { \"LightMode\"=\"FromSub1\" } HLSLPROGRAM\n#pragma multi_compile _ KW_CHAIN_SUB1\n#pragma vertex vert\nENDHLSL } } }",
    );
    scratch2.write(
        "Assets/ChainTop.shader",
        "Shader \"Tests/ChainTopDecl\" { SubShader { UsePass \"Tests/ChainMidDecl/CH\" } }",
    );
    scratch2.write(
        "Assets/MixedDupDonor.shader",
        "Shader \"Tests/MixedDupDonorDecl\" { SubShader { \
         Pass { Name \"MIX\" Tags { \"LightMode\"=\"PrepassBase\" } } \
         Pass { Name \"MIX\" Tags { \"LightMode\"=\"CustomKeep\" } } } }",
    );
    scratch2.write(
        "Assets/MixedDupUser.shader",
        "Shader \"Tests/MixedDupUserDecl\" { SubShader {\n\
         Pass { Name \"DropPB\" Tags { \"LightMode\"=\"PrepassBase\" } HLSLPROGRAM\n#pragma only_renderers d3d11\n#pragma vertex vert\nENDHLSL }\n\
         UsePass \"Tests/MixedDupDonorDecl/MIX\"\n\
         } }",
    );
    let provider3 = Provider::new(inputs(
        &scratch2,
        scratch2.0.join("CGIncludes"),
        data2.clone(),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    fn light_mode_of(p: &Value) -> &str {
        p["tags"]
            .as_array()
            .unwrap()
            .iter()
            .find(|pair| pair[0] == "LIGHTMODE")
            .unwrap()[1]
            .as_str()
            .unwrap()
    }
    let dup_ans = ask(&provider3, "Tests/DupUserDecl");
    let dup_passes = dup_ans["subshaders"][0]["passes"].as_array().unwrap();
    let dup_modes: Vec<&str> = dup_passes.iter().map(light_mode_of).collect();
    assert_eq!(dup_modes, ["First", "Second"], "{dup_ans}");
    assert!(
        dup_passes[0]["source_code"]
            .as_str()
            .unwrap()
            .contains("KW_DUP_FIRST"),
        "{dup_ans}"
    );
    assert!(
        dup_passes[1]["source_code"]
            .as_str()
            .unwrap()
            .contains("KW_DUP_SECOND"),
        "{dup_ans}"
    );
    let chain_ans = ask(&provider3, "Tests/ChainTopDecl");
    let chain_passes = chain_ans["subshaders"][0]["passes"].as_array().unwrap();
    let chain_modes: Vec<&str> = chain_passes.iter().map(light_mode_of).collect();
    assert_eq!(chain_modes, ["FromLeaf"], "{chain_ans}");
    assert!(
        chain_passes[0]["source_code"]
            .as_str()
            .unwrap()
            .contains("KW_CHAIN_LEAF"),
        "{chain_ans}"
    );
    fn kw_names(v: &Value) -> Vec<&str> {
        v["keywords"]
            .as_array()
            .unwrap()
            .iter()
            .filter_map(|k| k["name"].as_str())
            .filter(|n| n.starts_with("KW_"))
            .collect()
    }
    assert_eq!(
        kw_names(&dup_ans),
        ["KW_DUP_FIRST", "KW_DUP_SECOND"],
        "{dup_ans}"
    );
    assert_eq!(kw_names(&chain_ans), ["KW_CHAIN_LEAF"], "{chain_ans}");
    let mixed_dup_ans = ask(&provider3, "Tests/MixedDupUserDecl");
    let mixed_dup_modes: Vec<&str> = mixed_dup_ans["subshaders"][0]["passes"]
        .as_array()
        .unwrap()
        .iter()
        .map(light_mode_of)
        .collect();
    assert_eq!(mixed_dup_modes, ["CustomKeep"], "{mixed_dup_ans}");

    // Built-in UsePass with two serialized same-named passes whose source excludes the first pass:
    // must report explicit unknown program metadata rather than mis-pairing the second pass's
    // source/keywords onto both entries.
    scratch2.write(
        "BuiltinSrc/DupBuiltin.shader",
        "Shader \"Tests/BuiltinDup\" { SubShader { \
         Pass { Name \"DUP\" Tags { \"LightMode\"=\"First\" } HLSLPROGRAM\n#pragma only_renderers d3d11\n#pragma multi_compile _ KW_BI_FIRST\n#pragma vertex vert\nENDHLSL } \
         Pass { Name \"DUP\" Tags { \"LightMode\"=\"Second\" } HLSLPROGRAM\n#pragma multi_compile _ KW_BI_SECOND\n#pragma vertex vert\nENDHLSL } } }",
    );
    scratch2.write(
        "Assets/UseBuiltinDup.shader",
        "Shader \"Tests/UseBuiltinDup\" { SubShader { UsePass \"Tests/BuiltinDup/DUP\" } }",
    );
    let bi_src_root = scratch2.0.join("BuiltinSrc");
    let bi_cg = scratch2.0.join("CGIncludes");
    let mut bi_inputs = inputs(
        &scratch2,
        bi_cg.clone(),
        data2.clone(),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    );
    bi_inputs.builtin_sources = Arc::new(move || {
        Ok(BuiltinSources {
            cg_includes: bi_cg.clone(),
            shader_roots: vec![bi_src_root.clone()],
        })
    });
    let provider_bi = Provider::new(bi_inputs);
    let mut map_bi = unbound_assets::builtin_shaders::DeclarationMap::new();
    map_bi.insert(
        "Tests/BuiltinDup".into(),
        unbound_assets::builtin_shaders::Declarations {
            subshaders: vec![unbound_assets::builtin_shaders::DeclaredSubShader {
                tags: Vec::new(),
                passes: vec![
                    unbound_assets::builtin_shaders::DeclaredPass {
                        name: "DUP".into(),
                        tags: vec![("LIGHTMODE".into(), "First".into())],
                        use_pass: String::new(),
                        is_grab_pass: false,
                    },
                    unbound_assets::builtin_shaders::DeclaredPass {
                        name: "DUP".into(),
                        tags: vec![("LIGHTMODE".into(), "Second".into())],
                        use_pass: String::new(),
                        is_grab_pass: false,
                    },
                ],
                lod: 0,
            }],
            ..Default::default()
        },
    );
    let seen_bi = stamp(&unbound_assets::builtin_shaders::declaration_sources(
        &data2,
    ))
    .unwrap();
    provider_bi.state.lock().unwrap().builtin = Some((Arc::new(map_bi.clone()), seen_bi.clone()));
    let bi_ans = ask(&provider_bi, "Tests/UseBuiltinDup");
    let bi_passes = bi_ans["subshaders"][0]["passes"].as_array().unwrap();
    assert_eq!(bi_passes.len(), 2, "{bi_ans}");
    for p in bi_passes {
        assert!(p["keyword_sets"].is_null(), "{bi_ans}");
        assert!(p["source_code"].is_null(), "{bi_ans}");
        assert!(
            p["keyword_sets_reason"]
                .as_str()
                .unwrap_or("")
                .contains("does not match serialized pass count"),
            "{bi_ans}"
        );
    }

    // Unmeasured release family (`rules = None`): directly verify use_pass_metas and
    // use_pass_programs preserve single-pass lookup without duplicate expansion.
    scratch2.write(
        "BuiltinSrc/DupBuiltinBoth.shader",
        "Shader \"Tests/BuiltinDupBoth\" { SubShader { \
         Pass { Name \"DUP\" Tags { \"LightMode\"=\"First\" } HLSLPROGRAM\n#pragma multi_compile _ KW_BI_BOTH_FIRST\n#pragma vertex vert\nENDHLSL } \
         Pass { Name \"DUP\" Tags { \"LightMode\"=\"Second\" } HLSLPROGRAM\n#pragma multi_compile _ KW_BI_BOTH_SECOND\n#pragma vertex vert\nENDHLSL } } }",
    );
    let unm_bi_src_root = scratch2.0.join("BuiltinSrc");
    let unm_bi_cg = scratch2.0.join("CGIncludes");
    let mut unm_inputs = inputs(
        &scratch2,
        unm_bi_cg.clone(),
        data2,
        None,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    );
    unm_inputs.builtin_sources = Arc::new(move || {
        Ok(BuiltinSources {
            cg_includes: unm_bi_cg.clone(),
            shader_roots: vec![unm_bi_src_root.clone()],
        })
    });
    let mut unm_state = State::default();
    unm_state.builtin = Some((Arc::new(map_bi), seen_bi));
    let mut tracker = EvalTracker::default();
    let unm_proj_metas = unm_state
        .use_pass_metas(&unm_inputs, "Tests/DupDonorDecl/DUP", 0, &mut tracker)
        .unwrap();
    assert_eq!(unm_proj_metas.len(), 1);
    assert_eq!(unm_proj_metas[0].effective_mode.as_deref(), Some("First"));
    let unm_proj_progs = unm_state
        .use_pass_programs(&unm_inputs, "Tests/DupDonorDecl/DUP", 0, &mut tracker)
        .unwrap();
    assert_eq!(unm_proj_progs.len(), 1);
    assert!(
        unm_proj_progs[0]
            .program
            .as_ref()
            .unwrap()
            .code
            .contains("KW_DUP_FIRST")
    );
    let unm_chain_metas = unm_state
        .use_pass_metas(&unm_inputs, "Tests/ChainMidDecl/CH", 0, &mut tracker)
        .unwrap();
    assert_eq!(unm_chain_metas.len(), 1);
    assert_eq!(
        unm_chain_metas[0].effective_mode.as_deref(),
        Some("FromSub1")
    );
    let unm_chain_progs = unm_state
        .use_pass_programs(&unm_inputs, "Tests/ChainMidDecl/CH", 0, &mut tracker)
        .unwrap();
    assert_eq!(unm_chain_progs.len(), 1);
    assert!(
        unm_chain_progs[0]
            .program
            .as_ref()
            .unwrap()
            .code
            .contains("KW_CHAIN_SUB1")
    );
    let unm_bi_metas = unm_state
        .use_pass_metas(&unm_inputs, "Tests/BuiltinDup/DUP", 0, &mut tracker)
        .unwrap();
    assert_eq!(unm_bi_metas.len(), 1);
    assert_eq!(unm_bi_metas[0].effective_mode.as_deref(), Some("First"));
    let unm_bi_progs = unm_state
        .use_pass_programs(&unm_inputs, "Tests/BuiltinDupBoth/DUP", 0, &mut tracker)
        .unwrap();
    assert_eq!(unm_bi_progs.len(), 1);
    assert!(
        unm_bi_progs[0]
            .program
            .as_ref()
            .unwrap()
            .code
            .contains("KW_BI_BOTH_FIRST")
    );
}

#[test]
fn subshaders_carry_their_lod_and_device_limits() {
    use unbound_assets::builtin_shaders::{DeclaredPass, DeclaredSubShader};
    let scratch = Scratch::new("decl-lod");
    let data = scratch.0.join("install");
    scratch.write("install/Resources/unity_builtin_extra", "stand-in");
    scratch.write("install/Resources/unity default resources", "stand-in");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/Lods.shader",
        "Shader \"Tests/Lods\" {\n\
         SubShader { Tags { \"RenderPipeline\"=\"UniversalPipeline\" } LOD 400 Pass { } }\n\
         SubShader { LOD 200 Pass { Name \"LIMITED\" CGPROGRAM\n#pragma only_renderers d3d11\n#pragma vertex vert\nENDCG } }\n\
         SubShader { Pass { } }\n\
         SubShader { LOD 100 Pass { GLSLPROGRAM\nvoid main() {}\nENDGLSL } }\n\
         SubShader { LOD 50 UsePass \"Tests/Lods/LIMITED\" }\n\
         Fallback \"Tests/Builtin\" }",
    );
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        data.clone(),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let mut map = DeclarationMap::new();
    map.insert(
        "Tests/Builtin".into(),
        Builtin {
            subshaders: vec![DeclaredSubShader {
                tags: Vec::new(),
                passes: vec![DeclaredPass {
                    name: "FORWARD".into(),
                    tags: vec![("LIGHTMODE".into(), "FORWARDBASE".into())],
                    use_pass: String::new(),
                    is_grab_pass: false,
                }],
                lod: 150,
            }],
            ..Default::default()
        },
    );
    let seen = stamp(&unbound_assets::builtin_shaders::declaration_sources(&data)).unwrap();
    provider.state.lock().unwrap().builtin = Some((Arc::new(map), seen));

    let answer = ask(&provider, "Tests/Lods");
    assert_eq!(answer["subshaders_known"], true, "{answer}");
    let subs = answer["subshaders"].as_array().unwrap();
    let field = |name: &str| subs.iter().map(|s| s[name].clone()).collect::<Vec<_>>();
    // The SubShader whose only pass runs on Direct3D 11 alone is not among them.
    assert_eq!(field("lod"), [400, 0, 100, 50, 150].map(|l| json!(l)));
    assert_eq!(
        field("runs"),
        [
            json!(true),
            json!(true),
            Value::Null,
            Value::Null,
            json!(true)
        ]
    );
    // The passes are unchanged: one each.
    assert!(
        subs.iter()
            .all(|s| s["passes"].as_array().unwrap().len() == 1)
    );
}

/// A program declares procedural instancing with `#pragma instancing_options procedural:...`
/// (the built-in particle Standard shaders); ordinary instancing options do not; an
/// `#include_with_pragmas` leaves it unknown.
#[test]
fn procedural_instancing_is_read_from_the_instancing_options() {
    let particle = "#pragma multi_compile_instancing\n  #pragma instancing_options procedural:vertInstancingSetup\n";
    assert_eq!(procedural_instancing(particle), Some(true));
    let standard =
        "#pragma multi_compile_instancing\n#pragma instancing_options assumeuniformscaling\n";
    assert_eq!(procedural_instancing(standard), Some(false));
    assert_eq!(procedural_instancing("#pragma vertex vert\n"), Some(false));
    assert_eq!(
        procedural_instancing("#include_with_pragmas \"Inst.hlsl\"\n"),
        None
    );
}

#[test]
fn instancing_is_read_from_pragmas_and_surface_options() {
    assert_eq!(
        instancing("#pragma multi_compile_instancing\n", false),
        Some(true)
    );
    assert_eq!(
        instancing("#pragma instancing_options procedural:Setup\n", false),
        Some(false)
    );
    assert_eq!(instancing("#pragma vertex vert\n", false), Some(false));
    assert_eq!(
        instancing("#include_with_pragmas \"Inst.hlsl\"\n", false),
        None
    );
    assert_eq!(
        instancing("#pragma surface surf Lambert\n", true),
        Some(true)
    );
    assert_eq!(
        instancing("#pragma surface surf Lambert noinstancing\n", true),
        Some(false)
    );
    assert_eq!(
        instancing("# pragma surface surf Lambert noinstancing\n", true),
        Some(false)
    );
    assert_eq!(
        surface_options("#pragma surface surf Lambert noinstancing // off\n"),
        vec!["noinstancing"]
    );
    assert_eq!(
        instancing("#pragma surface surf Lambert noinstancing // off\n", true),
        Some(false)
    );
    assert_eq!(
        surface_options("#pragma surface surf Lambert noinstancing//off\n"),
        vec!["noinstancing"]
    );
    assert_eq!(
        instancing("#pragma surface surf Lambert noinstancing//off\n", true),
        Some(false)
    );
    assert_eq!(
        instancing("#pragma multi_compile_instancing//on\n", false),
        Some(true)
    );
    assert_eq!(
        instancing("/* #pragma multi_compile_instancing */\n", false),
        Some(false)
    );
    assert_eq!(
        instancing(
            "// /* note\n#pragma multi_compile_instancing\n// */\n",
            false
        ),
        Some(true)
    );
    assert_eq!(
        instancing("float x; /*\n*/ #pragma multi_compile_instancing\n", false),
        Some(true)
    );
    assert_eq!(
        surface_options("#pragma surface surf Lambert /* note */ noinstancing /* tail */\n"),
        vec!["noinstancing"]
    );
    assert_eq!(
        instancing(
            "#pragma surface surf Lambert /* note */ noinstancing /* tail */\n",
            true
        ),
        Some(false)
    );
}

/// A shader whose own SubShaders are all device-excluded resolves through its Fallback chain
/// (`isSupported == true`) or falls back to `Hidden/InternalErrorShader` (`isSupported == false`);
/// a Fallback that itself fell back to the error shader contributes that error-shader SubShader
/// and leaves the referring shader supported (tests/projects/shadersubselection `excluded.*`).
/// When built-in shader resources are unavailable or omit `Hidden/InternalErrorShader`, the
/// resource error is preserved (`subshaders_known == false`) while `supported` stays `false`.
#[test]
fn device_excluded_shaders_resolve_fallback_and_error_shader() {
    use unbound_assets::builtin_shaders::{DeclaredPass, DeclaredSubShader};
    let scratch = Scratch::new("decl-none-run");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    let data = scratch.0.join("install");
    scratch.write("install/Resources/unity_builtin_extra", "stand-in");
    scratch.write("install/Resources/unity default resources", "stand-in");
    // Excluded for the default device of either host OS in tests (OpenGL Core, Metal).
    let only = "SubShader { Pass { HLSLPROGRAM\n#pragma vertex vert\n#pragma only_renderers d3d11 gles3\nENDHLSL } }";
    scratch.write(
        "Assets/None.shader",
        &format!("Shader \"Tests/None\" {{ {only} Fallback Off }}"),
    );
    scratch.write(
        "Assets/NoneFalls.shader",
        &format!("Shader \"Tests/NoneFalls\" {{ {only} Fallback \"Tests/Plain\" }}"),
    );
    scratch.write(
        "Assets/NoneDeadFall.shader",
        &format!("Shader \"Tests/NoneDeadFall\" {{ {only} Fallback \"Tests/None\" }}"),
    );
    scratch.write(
        "Assets/Plain.shader",
        "Shader \"Tests/Plain\" { SubShader { Tags { \"SubId\"=\"plain0\" } Pass { Name \"PlainP0\" } } }",
    );
    scratch.write(
        "Assets/FallsToNone.shader",
        "Shader \"Tests/FallsToNone\" { SubShader { Tags { \"Queue\"=\"Geometry+5\" } Pass { } } Fallback \"Tests/None\" }",
    );
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        data.clone(),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let mut map = DeclarationMap::new();
    map.insert(
        "Hidden/InternalErrorShader".into(),
        Builtin {
            subshaders: vec![DeclaredSubShader {
                tags: Vec::new(),
                passes: vec![
                    DeclaredPass {
                        name: String::new(),
                        tags: Vec::new(),
                        use_pass: String::new(),
                        is_grab_pass: false,
                    },
                    DeclaredPass {
                        name: String::new(),
                        tags: vec![("LIGHTMODE".into(), "DepthNormalsOnly".into())],
                        use_pass: String::new(),
                        is_grab_pass: false,
                    },
                    DeclaredPass {
                        name: String::new(),
                        tags: vec![("LIGHTMODE".into(), "DepthOnly".into())],
                        use_pass: String::new(),
                        is_grab_pass: false,
                    },
                ],
                lod: 0,
            }],
            ..Default::default()
        },
    );
    let seen = stamp(&unbound_assets::builtin_shaders::declaration_sources(&data)).unwrap();
    provider.state.lock().unwrap().builtin = Some((Arc::new(map), seen));

    // Excluded own SubShader with Fallback Off -> unsupported, falls back to 3-pass error shader.
    let none = ask(&provider, "Tests/None");
    assert_eq!(none["found"], true, "{none}");
    assert_eq!(none["subshaders_known"], true, "{none}");
    assert_eq!(none["supported"], false, "{none}");
    assert_eq!(none["subshaders"].as_array().unwrap().len(), 1, "{none}");
    assert_eq!(
        none["subshaders"][0]["passes"].as_array().unwrap().len(),
        3,
        "{none}"
    );
    assert_eq!(none["subshaders"][0]["runs"], true, "{none}");

    // Excluded own SubShader with supported Fallback -> supported, exposes Fallback's SubShader.
    let falls = ask(&provider, "Tests/NoneFalls");
    assert_eq!(falls["subshaders_known"], true, "{falls}");
    assert_eq!(falls["supported"], true, "{falls}");
    assert_eq!(falls["subshaders"].as_array().unwrap().len(), 1, "{falls}");
    assert_eq!(
        falls["subshaders"][0]["passes"][0]["name"], "PlainP0",
        "{falls}"
    );

    // Excluded own SubShader with Fallback to an unsupported shader -> supported, inherits 3-pass error SubShader.
    let dead_fall = ask(&provider, "Tests/NoneDeadFall");
    assert_eq!(dead_fall["subshaders_known"], true, "{dead_fall}");
    assert_eq!(dead_fall["supported"], true, "{dead_fall}");
    assert_eq!(
        dead_fall["subshaders"].as_array().unwrap().len(),
        1,
        "{dead_fall}"
    );
    assert_eq!(
        dead_fall["subshaders"][0]["passes"]
            .as_array()
            .unwrap()
            .len(),
        3,
        "{dead_fall}"
    );
    assert_eq!(dead_fall["subshaders"][0]["runs"], true, "{dead_fall}");

    assert_eq!(ask(&provider, "Tests/Plain")["supported"], true);

    // Supported own SubShader falling back to an unsupported shader appends its 3-pass error SubShader.
    let answer = ask(&provider, "Tests/FallsToNone");
    assert_eq!(answer["subshaders_known"], true, "{answer}");
    assert_eq!(answer["supported"], true, "{answer}");
    let subs = answer["subshaders"].as_array().unwrap();
    assert_eq!(
        subs.iter().map(|s| s["runs"].clone()).collect::<Vec<_>>(),
        [json!(true), json!(true)],
        "{answer}"
    );
    assert_eq!(subs[1]["passes"].as_array().unwrap().len(), 3, "{answer}");

    // Control: unreadable/missing built-in resources preserve the resource failure instead of
    // fabricating a synthetic pass layout, while still reporting `supported: false`.
    let missing_data = scratch.0.join("missing-unity");
    std::fs::create_dir_all(&missing_data).unwrap();
    let no_builtins = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        missing_data,
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let missing_err = ask(&no_builtins, "Tests/None");
    assert_eq!(missing_err["found"], true, "{missing_err}");
    assert_eq!(missing_err["supported"], false, "{missing_err}");
    assert_eq!(missing_err["subshaders_known"], false, "{missing_err}");
    assert!(
        !missing_err["reason"].as_str().unwrap_or("").is_empty(),
        "{missing_err}"
    );

    // Control: unmeasured release still refuses project shader declarations and keeps supported=true.
    let unmeasured = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        data,
        None,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let unm = ask(&unmeasured, "Tests/None");
    assert_eq!(unm["subshaders_known"], false, "{unm}");
    assert_eq!(unm["supported"], true, "{unm}");
}

/// An `#include_with_pragmas` file's pragmas are read: keywords and targets leave the SubShader
/// run; a renderer limit there, which the renderer does not apply, leaves it not known.
#[test]
fn included_pragmas_that_limit_renderers_leave_the_answer_unknown() {
    let scratch = Scratch::new("decl-included-limits");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/Keywords.hlsl",
        "#pragma multi_compile _ KW_INCLUDED\n#pragma target 4.5 KW_INCLUDED\n",
    );
    scratch.write(
        "Assets/Limits.hlsl",
        "#pragma exclude_renderers d3d11\n#pragma multi_compile _ KW_LIMITED\n",
    );
    let program = |include: &str| {
        format!(
            "SubShader {{ Pass {{ HLSLPROGRAM\n#pragma vertex vert\n#pragma exclude_renderers gles\n#include_with_pragmas \"{include}\"\nENDHLSL }} }}"
        )
    };
    scratch.write(
        "Assets/Included.shader",
        &format!(
            "Shader \"Tests/Included\" {{\n{}\n{}\n}}",
            program("Keywords.hlsl"),
            program("Limits.hlsl")
        ),
    );
    let data = scratch.0.join("unity");
    std::fs::create_dir_all(&data).unwrap();
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        data,
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let answer = ask(&provider, "Tests/Included");
    assert_eq!(answer["subshaders_known"], true, "{answer}");
    let subs = answer["subshaders"].as_array().unwrap();
    assert_eq!(subs[0]["runs"], true, "{answer}");
    assert_eq!(subs[1]["runs"], Value::Null, "{answer}");
}

#[test]
fn a_subshader_with_a_geometry_stage_runs_as_the_editors_device_runs_it() {
    let scratch = Scratch::new("decl-geom-runs");
    scratch.write(
        "Assets/GeomFallback.shader",
        r#"Shader "Tests/GeomFallback" {
            SubShader {
                Tags { "RenderType"="Geom" }
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma geometry geom
                    #pragma fragment frag
                    ENDHLSL
                }
            }
            SubShader {
                Tags { "RenderType"="Fallback" }
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
        }"#,
    );
    let data = scratch.0.join("unity");
    std::fs::create_dir_all(&data).unwrap();
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        data,
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let answer = ask(&provider, "Tests/GeomFallback");
    assert_eq!(answer["subshaders_known"], true, "{answer}");
    let subs = answer["subshaders"].as_array().unwrap();
    assert_eq!(subs.len(), 2);
    // The Editor's OpenGL Core and Vulkan devices run the geometry stage
    // (tests/projects/graphicsgaps select.restricted.SelG); Metal's is not measured.
    let geometry = match crate::graphics_device::get().editor_runs_geometry_stages() {
        Some(runs) => json!(runs),
        None => Value::Null,
    };
    assert_eq!(subs[0]["runs"], geometry, "{answer}");
    assert_eq!(subs[1]["runs"], true, "{answer}");
}

#[test]
fn serialized_subshaders_preprocessed_stages_and_all_shaders() {
    let scratch = Scratch::new("decl-s7");
    scratch.write("CGIncludes/UnityCG.cginc", "");
    let include = scratch.0.join("Assets/Includes/SharedStage.hlsl");
    std::fs::create_dir_all(include.parent().unwrap()).unwrap();
    std::fs::write(
        &include,
        "#pragma vertex vert\n#pragma fragment frag\n#pragma multi_compile_fragment _ KW_INC_FRAG\n",
    )
    .unwrap();
    scratch.write(
        "Assets/Edge.shader",
        r#"Shader "Tests/S7Edge" {
            SubShader {
                Tags { "Custom"="D3D" }
                Pass {
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
            SubShader {
                Tags { "Custom"="GL" }
                Pass {
                    HLSLPROGRAM
                    #include_with_pragmas "Includes/SharedStage.hlsl"
                    #if 0
                    #pragma geometry geom
                    #endif
                    #pragma multi_compile_geometry _ KW_ABSENT_G
                    ENDHLSL
                }
            }
        }"#,
    );
    let data = scratch.0.join("unity");
    std::fs::create_dir_all(&data).unwrap();
    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        data,
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let names: Vec<String> = serde_json::from_str(&provider.all_shaders()).unwrap();
    assert!(names.iter().any(|n| n == "Tests/S7Edge"), "{names:?}");

    let answer = ask(&provider, "Tests/S7Edge");
    assert_eq!(answer["subshaders_known"], true, "{answer}");
    assert_eq!(answer["serialized_subshader_count"], 2, "{answer}");
    let runtime = answer["subshaders"].as_array().unwrap();
    let serialized = answer["serialized_subshaders"].as_array().unwrap();
    assert_eq!(runtime.len(), 1, "{answer}");
    assert_eq!(serialized.len(), 2, "{answer}");
    assert_eq!(runtime[0]["tags"][0], json!(["Custom", "GL"]));
    assert_eq!(serialized[0]["tags"][0], json!(["Custom", "D3D"]));
    assert_eq!(serialized[1]["tags"][0], json!(["Custom", "GL"]));

    // Preprocessed stages from #include_with_pragmas have Vertex|Fragment (3) and exclude #if 0 geometry (4).
    let pass = &runtime[0]["passes"][0];
    assert_eq!(
        pass["stages"].as_u64(),
        Some(
            (unbound_shaders::keywords::STAGE_VERTEX | unbound_shaders::keywords::STAGE_FRAGMENT)
                as u64
        ),
        "{pass}"
    );
    let stage_kws = pass["stage_keywords"].as_array().unwrap();
    assert!(
        stage_kws.contains(&json!([
            "KW_INC_FRAG",
            unbound_shaders::keywords::STAGE_FRAGMENT
        ])),
        "{stage_kws:?}"
    );
    assert!(
        stage_kws.contains(&json!([
            "KW_ABSENT_G",
            unbound_shaders::keywords::STAGE_GEOMETRY
        ])),
        "{stage_kws:?}"
    );

    // Unsupported SubShader failing to resolve (unmeasured surface option inside a renderer-excluded SubShader)
    // sets serialized_subshaders_known=false rather than silently copying runtime SubShaders;
    // direct and UsePass surface shaders report null stages and source_code (unmeasured).
    scratch.write(
        "Assets/SurfTarget.shader",
        r#"Shader "Tests/S7SurfTarget" {
            SubShader {
                CGPROGRAM
                #pragma surface surf Lambert
                struct Input { float2 uv; };
                void surf(Input i, inout SurfaceOutput o) {}
                ENDCG
            }
        }"#,
    );
    scratch.write(
        "Assets/UseSurf.shader",
        r#"Shader "Tests/S7UseSurf" {
            SubShader {
                UsePass "Tests/S7SurfTarget/FORWARD"
            }
        }"#,
    );
    scratch.write(
        "Assets/BadUnsup.shader",
        r#"Shader "Tests/S7BadUnsup" {
            SubShader {
                Tags { "Custom"="D3D" }
                CGPROGRAM
                #pragma only_renderers d3d11
                #pragma surface surf Lambert dualforward
                struct Input { float2 uv; };
                void surf(Input i, inout SurfaceOutput o) {}
                ENDCG
            }
            SubShader {
                Tags { "Custom"="GL" }
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
        }"#,
    );
    scratch.write(
        "Assets/FixedFunc.shader",
        r#"Shader "Tests/S7FixedFunc" {
            SubShader {
                Pass {
                    SetTexture [_MainTex] { combine texture }
                }
            }
        }"#,
    );
    scratch.write(
        "Assets/MixedDrop.shader",
        r#"Shader "Tests/S7MixedDrop" {
            SubShader {
                Tags { "Custom"="Mixed" }
                Pass {
                    Tags { "LightMode"="ShadowCaster" }
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
                Pass {
                    Tags { "LightMode"="ForwardBase" }
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
        }"#,
    );
    scratch.write(
        "Assets/D3dTarget.shader",
        r#"Shader "Tests/S7D3dTarget" {
            SubShader {
                Pass {
                    Name "D3D_ONLY"
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
        }"#,
    );
    scratch.write(
        "Assets/MixedUsePassDrop.shader",
        r#"Shader "Tests/S7MixedUsePassDrop" {
            SubShader {
                UsePass "Tests/S7D3dTarget/D3D_ONLY"
                Pass {
                    Name "GL"
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
        }"#,
    );
    scratch.write(
        "Assets/RayTracing.shader",
        r#"Shader "Tests/S7RayTracing" {
            SubShader {
                Pass {
                    HLSLPROGRAM
                    #pragma raytracing test
                    ENDHLSL
                }
            }
        }"#,
    );
    let provider2 = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        scratch.0.join("unity"),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let surf_target = ask(&provider2, "Tests/S7SurfTarget");
    assert_eq!(surf_target["subshaders_known"], true, "{surf_target}");
    assert!(
        surf_target["subshaders"][0]["passes"][0]["stages"].is_null(),
        "{surf_target}"
    );
    assert!(
        surf_target["subshaders"][0]["passes"][0]["source_code"].is_null(),
        "{surf_target}"
    );
    let use_surf = ask(&provider2, "Tests/S7UseSurf");
    assert_eq!(use_surf["subshaders_known"], true, "{use_surf}");
    assert!(
        use_surf["subshaders"][0]["passes"][0]["stages"].is_null(),
        "{use_surf}"
    );
    assert!(
        use_surf["subshaders"][0]["passes"][0]["source_code"].is_null(),
        "{use_surf}"
    );
    let fixed_func = ask(&provider2, "Tests/S7FixedFunc");
    assert_eq!(fixed_func["subshaders_known"], true, "{fixed_func}");
    assert!(
        fixed_func["subshaders"][0]["passes"][0]["stages"].is_null(),
        "{fixed_func}"
    );
    let mixed_drop = ask(&provider2, "Tests/S7MixedDrop");
    assert_eq!(mixed_drop["subshaders_known"], true, "{mixed_drop}");
    assert_eq!(
        mixed_drop["serialized_subshaders_known"], false,
        "{mixed_drop}"
    );
    assert!(
        mixed_drop["serialized_subshaders"].is_null(),
        "{mixed_drop}"
    );
    assert!(
        !mixed_drop["reason"].as_str().unwrap_or("").is_empty(),
        "{mixed_drop}"
    );
    let mixed_use_pass_drop = ask(&provider2, "Tests/S7MixedUsePassDrop");
    assert_eq!(
        mixed_use_pass_drop["subshaders_known"], true,
        "{mixed_use_pass_drop}"
    );
    assert_eq!(
        mixed_use_pass_drop["serialized_subshaders_known"], false,
        "{mixed_use_pass_drop}"
    );
    assert!(
        mixed_use_pass_drop["serialized_subshaders"].is_null(),
        "{mixed_use_pass_drop}"
    );
    assert!(
        !mixed_use_pass_drop["reason"]
            .as_str()
            .unwrap_or("")
            .is_empty(),
        "{mixed_use_pass_drop}"
    );
    let raytracing = ask(&provider2, "Tests/S7RayTracing");
    assert_eq!(raytracing["subshaders_known"], true, "{raytracing}");
    assert_eq!(
        raytracing["subshaders"][0]["passes"][0]["stages"],
        unbound_shaders::keywords::STAGE_RAYTRACING,
        "{raytracing}"
    );
    let bad_unsup = ask(&provider2, "Tests/S7BadUnsup");
    assert_eq!(bad_unsup["subshaders_known"], true, "{bad_unsup}");
    assert_eq!(
        bad_unsup["serialized_subshaders_known"], false,
        "{bad_unsup}"
    );
    assert!(bad_unsup["serialized_subshaders"].is_null(), "{bad_unsup}");
    assert!(
        !bad_unsup["reason"].as_str().unwrap_or("").is_empty(),
        "{bad_unsup}"
    );
}

#[test]
fn mixed_srp_subshader_separates_runtime_and_serialized_passes() {
    let scratch = Scratch::new("decl-q864");
    scratch.write("CGIncludes/UnityCG.cginc", "");
    let data = scratch.0.join("unity");
    std::fs::create_dir_all(&data).unwrap();

    // Direct mixed SubShader with isolated SRP/custom LightMode dropped passes (matches URP GBuffer
    // and tests/projects/graphicsrest Probe/GraphicsRestMixed).
    scratch.write(
        "Assets/MixedSrp.shader",
        r#"Shader "Tests/Q864MixedSrp" {
            SubShader {
                Tags { "Queue"="Geometry+5" "Custom"="MixedSub" }
                Pass {
                    Name "P0_D3D"
                    Tags { "LightMode"="LM0" "PassTag"="T0" }
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ KW_MIX_D3D
                    ENDHLSL
                }
                Pass {
                    Name "P1_GL"
                    Tags { "LightMode"="UniversalForward" "PassTag"="T1" }
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ KW_MIX_GL1
                    ENDHLSL
                }
                Pass {
                    Name "GBuffer"
                    Tags { "LightMode"="UniversalGBuffer" "PassTag"="T2" }
                    HLSLPROGRAM
                    #pragma exclude_renderers gles3 glcore vulkan metal
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ KW_MIX_GBUF
                    ENDHLSL
                }
                Pass {
                    Name "P3_GL"
                    Tags { "LightMode"="DepthOnly" "PassTag"="T3" }
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ KW_MIX_GL2
                    ENDHLSL
                }
            }
        }"#,
    );

    // Unsupported SubShader 0 followed by mixed SRP SubShader 1.
    scratch.write(
        "Assets/MixedSubOrder.shader",
        r#"Shader "Tests/Q864MixedSubOrder" {
            SubShader {
                Tags { "Custom"="Sub0D3D" }
                Pass {
                    Name "S0_D3D"
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ KW_SO_D3D
                    ENDHLSL
                }
            }
            SubShader {
                Tags { "Queue"="Geometry+9" "Custom"="Sub1Mixed" }
                Pass {
                    Name "S1_DROP"
                    Tags { "LightMode"="LM_DROP" }
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ KW_SO_DROP
                    ENDHLSL
                }
                Pass {
                    Name "S1_KEEP"
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ KW_SO_KEEP
                    ENDHLSL
                }
            }
        }"#,
    );

    // Control: dropped pass with built-in render-path LightMode (ForwardBase / Vertex) stays loud.
    scratch.write(
        "Assets/MixedBuiltinLm.shader",
        r#"Shader "Tests/Q864MixedBuiltinLm" {
            SubShader {
                Pass {
                    Name "DROP_FWD"
                    Tags { "LightMode"="ForwardBase" }
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
                Pass {
                    Name "KEEP_GL"
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
        }"#,
    );

    // Controls: unmeasured dropped LightModes (SRPDefaultUnlit, GrabPass) and SubShader-inherited
    // LightMode on an untagged dropped pass all stay in has_mixed_unmeasured.
    scratch.write(
        "Assets/MixedSrpDefaultUnlit.shader",
        r#"Shader "Tests/Q864MixedSrpDefaultUnlit" {
            SubShader {
                Pass {
                    Name "DROP_DEF"
                    Tags { "LightMode"="SRPDefaultUnlit" }
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
                Pass {
                    Name "KEEP_GL"
                    Tags { "LightMode"="UniversalForward" }
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
        }"#,
    );
    scratch.write(
        "Assets/MixedGrabLm.shader",
        r#"Shader "Tests/Q864MixedGrabLm" {
            SubShader {
                Pass {
                    Name "DROP_GRAB"
                    Tags { "LightMode"="GrabPass" }
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
                Pass {
                    Name "KEEP_GL"
                    Tags { "LightMode"="UniversalForward" }
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
        }"#,
    );
    scratch.write(
        "Assets/MixedSubInheritedLm.shader",
        r#"Shader "Tests/Q864MixedSubInheritedLm" {
            SubShader {
                Tags { "LightMode"="CustomSubMode" }
                Pass {
                    Name "DROP_UNTAGGED"
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
                Pass {
                    Name "KEEP_GL"
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
        }"#,
    );

    // Control: mixed SRP shader where serialized subshader_list(true) fails resolution (unmeasured
    // surface option in unsupported SubShader 0) keeps subshaders_known=true and reports the surface
    // option error rather than silently succeeding or misreporting mixed-pass error.
    scratch.write(
        "Assets/MixedBadDrop.shader",
        r#"Shader "Tests/Q864MixedBadDrop" {
            SubShader {
                Tags { "Custom"="UnsupBadSurf" }
                CGPROGRAM
                #pragma only_renderers d3d11
                #pragma surface surf Lambert dualforward
                struct Input { float2 uv; };
                void surf(Input i, inout SurfaceOutput o) {}
                ENDCG
            }
            SubShader {
                Tags { "Custom"="MixedGood" }
                Pass {
                    Name "S1_DROP"
                    Tags { "LightMode"="UniversalGBuffer" }
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
                Pass {
                    Name "S1_KEEP"
                    Tags { "LightMode"="UniversalForward" }
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
            }
        }"#,
    );

    let provider = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        data.clone(),
        MEASURED,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));

    let mixed = ask(&provider, "Tests/Q864MixedSrp");
    assert_eq!(mixed["subshaders_known"], true, "{mixed}");
    assert_eq!(mixed["serialized_subshaders_known"], true, "{mixed}");
    assert_eq!(mixed["reason"], "", "{mixed}");
    assert_eq!(mixed["serialized_subshader_count"], 1, "{mixed}");
    let rt_passes = mixed["subshaders"][0]["passes"].as_array().unwrap();
    let ser_passes = mixed["serialized_subshaders"][0]["passes"]
        .as_array()
        .unwrap();
    assert_eq!(rt_passes.len(), 2, "{mixed}");
    assert_eq!(rt_passes[0]["name"], "P1_GL");
    assert_eq!(rt_passes[1]["name"], "P3_GL");
    assert_eq!(ser_passes.len(), 4, "{mixed}");
    assert_eq!(ser_passes[0]["name"], "P0_D3D");
    assert_eq!(ser_passes[1]["name"], "P1_GL");
    assert_eq!(ser_passes[2]["name"], "GBuffer");
    assert_eq!(ser_passes[3]["name"], "P3_GL");
    assert!(
        ser_passes[0]["stage_keywords"]
            .as_array()
            .unwrap()
            .contains(&json!(["KW_MIX_D3D", 127])),
        "{ser_passes:?}"
    );
    assert!(
        ser_passes[2]["stage_keywords"]
            .as_array()
            .unwrap()
            .contains(&json!(["KW_MIX_GBUF", 127])),
        "{ser_passes:?}"
    );

    let sub_order = ask(&provider, "Tests/Q864MixedSubOrder");
    assert_eq!(sub_order["subshaders_known"], true, "{sub_order}");
    assert_eq!(
        sub_order["serialized_subshaders_known"], true,
        "{sub_order}"
    );
    assert_eq!(sub_order["reason"], "", "{sub_order}");
    assert_eq!(sub_order["subshaders"].as_array().unwrap().len(), 1);
    assert_eq!(
        sub_order["subshaders"][0]["passes"]
            .as_array()
            .unwrap()
            .len(),
        1
    );
    assert_eq!(sub_order["subshaders"][0]["passes"][0]["name"], "S1_KEEP");
    let ser_subs = sub_order["serialized_subshaders"].as_array().unwrap();
    assert_eq!(ser_subs.len(), 2);
    assert_eq!(ser_subs[0]["passes"].as_array().unwrap().len(), 1);
    assert_eq!(ser_subs[0]["passes"][0]["name"], "S0_D3D");
    assert_eq!(ser_subs[1]["passes"].as_array().unwrap().len(), 2);
    assert_eq!(ser_subs[1]["passes"][0]["name"], "S1_DROP");
    assert_eq!(ser_subs[1]["passes"][1]["name"], "S1_KEEP");

    for name in [
        "Tests/Q864MixedBuiltinLm",
        "Tests/Q864MixedSrpDefaultUnlit",
        "Tests/Q864MixedGrabLm",
        "Tests/Q864MixedSubInheritedLm",
    ] {
        let res = ask(&provider, name);
        assert_eq!(res["subshaders_known"], true, "{name}: {res}");
        assert_eq!(res["serialized_subshaders_known"], false, "{name}: {res}");
        assert!(res["serialized_subshaders"].is_null(), "{name}: {res}");
        assert!(
            res["reason"]
                .as_str()
                .unwrap_or("")
                .contains("mixed supported and renderer-excluded passes are not measured"),
            "{name}: {res}"
        );
    }

    let bad_drop = ask(&provider, "Tests/Q864MixedBadDrop");
    assert_eq!(bad_drop["subshaders_known"], true, "{bad_drop}");
    assert_eq!(bad_drop["serialized_subshaders_known"], false, "{bad_drop}");
    assert!(bad_drop["serialized_subshaders"].is_null());
    assert!(
        bad_drop["reason"]
            .as_str()
            .unwrap_or("")
            .contains("surface shader option `dualforward` is not measured"),
        "{bad_drop}"
    );

    // Unmeasured release stays gated by Compat/ShaderKeywordRules.
    let unmeasured = Provider::new(inputs(
        &scratch,
        scratch.0.join("CGIncludes"),
        data,
        None,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    ));
    let unm = ask(&unmeasured, "Tests/Q864MixedSrp");
    assert_eq!(unm["subshaders_known"], false, "{unm}");
    assert_eq!(unm["serialized_subshaders_known"], false, "{unm}");
    assert_eq!(unm["keywords_known"], false, "{unm}");
    assert!(!unm["reason"].as_str().unwrap_or("").is_empty());
}

fn cached_inputs(
    scratch: &Scratch,
    project_roots: Vec<PathBuf>,
    platform_defines: Vec<String>,
    rules: Option<ShaderKeywordRules>,
) -> Inputs {
    let mut inp = inputs(
        scratch,
        scratch.0.join("CGIncludes"),
        scratch.0.join("no-install"),
        rules,
        Arc::new(AtomicUsize::new(0)),
        Arc::new(AtomicBool::new(false)),
    );
    inp.project_roots = project_roots;
    inp.settings.cache_dir = Some(scratch.0.join("shader-cache"));
    inp.settings.platform_defines = platform_defines;
    inp.declarations_cache_dir =
        Some(unbound_project::unbound_dir(&scratch.0).join("shader-declarations"));
    inp
}

#[test]
fn shader_declarations_disk_cache_hits_without_preprocessing_and_invalidates_soundly() {
    let scratch = Scratch::new("decl-disk-cache");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "CGIncludes/ShadowMe.hlsl",
        "#pragma multi_compile _ FROM_CG_INC\n",
    );
    scratch.write("Assets/Leaf.hlsl", "#pragma multi_compile _ LEAF_V1\n");
    scratch.write(
        "Assets/Mid.hlsl",
        "#include_with_pragmas \"Leaf.hlsl\"\n#include_with_pragmas \"ShadowMe.hlsl\"\n",
    );
    scratch.write(
        "Assets/UseTarget.shader",
        r#"Shader "Tests/UseTarget" {
            SubShader {
                Pass {
                    Name "SHARED"
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ USE_V1
                    ENDHLSL
                }
            }
        }"#,
    );
    scratch.write(
        "Assets/Fall.shader",
        r#"Shader "Tests/Fall" {
            SubShader {
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ FALL_V1
                    ENDHLSL
                }
            }
        }"#,
    );
    let main_shader = r#"Shader "Tests/CachedMain" {
        SubShader {
            Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Opaque" }
            Pass {
                Name "MainPass"
                Tags { "LightMode" = "UniversalForward" }
                HLSLPROGRAM
                #pragma vertex vert
                #pragma fragment frag
                #include_with_pragmas "Assets/Mid.hlsl"
                #ifdef DEF_EXTRA
                #pragma multi_compile _ DEF_KW
                #endif
                ENDHLSL
            }
            UsePass "Tests/UseTarget/SHARED"
        }
        Fallback "Tests/Fall"
    }"#;
    scratch.write("Packages/PkgA/Main.shader", main_shader);

    let roots = vec![scratch.0.join("Assets"), scratch.0.join("Packages/PkgA")];

    // 1. Cold run extracts declarations and writes disk cache under unbound_dir.
    let p1 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a1 = ask(&p1, "Tests/CachedMain");
    assert!(p1.preprocess_runs() > 0);
    assert!(names(&a1).contains(&"LEAF_V1".to_string()));
    assert!(names(&a1).contains(&"FROM_CG_INC".to_string()));
    assert!(names(&a1).contains(&"USE_V1".to_string()));
    assert!(names(&a1).contains(&"FALL_V1".to_string()));
    let library_entries: Vec<_> = std::fs::read_dir(scratch.0.join("Library"))
        .unwrap()
        .map(|e| e.unwrap().file_name())
        .collect();
    assert_eq!(library_entries, ["Unbound"]);
    assert!(!scratch.0.join(unbound_project::FORMER_UNBOUND_DIR).exists());

    // 2. Warm run on a fresh Provider returns exact identical JSON with 0 preprocessing runs
    // and without even initializing ShaderCompiler.
    let p2 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a2 = ask(&p2, "Tests/CachedMain");
    assert_eq!(a1, a2);
    assert_eq!(p2.preprocess_runs(), 0);
    assert!(p2.state.lock().unwrap().compiler.is_none());

    // 3. Editing transitive #include invalidates cleanly.
    scratch.write("Assets/Leaf.hlsl", "#pragma multi_compile _ LEAF_V2\n");
    let p3 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a3 = ask(&p3, "Tests/CachedMain");
    assert!(p3.preprocess_runs() > 0);
    assert!(names(&a3).contains(&"LEAF_V2".to_string()));
    assert!(!names(&a3).contains(&"LEAF_V1".to_string()));

    // 4. Creating and deleting a higher-priority shadowing #include invalidates cleanly.
    let shadow_inc = scratch.write(
        "Packages/PkgA/ShadowMe.hlsl",
        "#pragma multi_compile _ FROM_SHADOW_INC\n",
    );
    let p4 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a4 = ask(&p4, "Tests/CachedMain");
    assert!(p4.preprocess_runs() > 0);
    assert!(names(&a4).contains(&"FROM_SHADOW_INC".to_string()));
    assert!(!names(&a4).contains(&"FROM_CG_INC".to_string()));

    std::fs::remove_file(&shadow_inc).unwrap();
    let p5 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a5 = ask(&p5, "Tests/CachedMain");
    assert!(p5.preprocess_runs() > 0);
    assert!(names(&a5).contains(&"FROM_CG_INC".to_string()));

    // 5. Editing UsePass target and Fallback shader invalidates cleanly.
    scratch.write(
        "Assets/UseTarget.shader",
        r#"Shader "Tests/UseTarget" {
            SubShader {
                Pass {
                    Name "SHARED"
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ USE_V2
                    ENDHLSL
                }
            }
        }"#,
    );
    let p6 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a6 = ask(&p6, "Tests/CachedMain");
    assert!(names(&a6).contains(&"USE_V2".to_string()));
    assert!(!names(&a6).contains(&"USE_V1".to_string()));

    scratch.write(
        "Assets/Fall.shader",
        r#"Shader "Tests/Fall" {
            SubShader {
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ FALL_V2
                    ENDHLSL
                }
            }
        }"#,
    );
    let p7 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a7 = ask(&p7, "Tests/CachedMain");
    assert!(names(&a7).contains(&"FALL_V2".to_string()));
    assert!(!names(&a7).contains(&"FALL_V1".to_string()));

    // 6. Changing platform defines misses cleanly.
    let p8 = Provider::new(cached_inputs(
        &scratch,
        roots.clone(),
        vec!["DEF_EXTRA".into()],
        MEASURED,
    ));
    let a8 = ask(&p8, "Tests/CachedMain");
    assert!(p8.preprocess_runs() > 0);
    assert!(names(&a8).contains(&"DEF_KW".to_string()));

    // 7. Adding a higher-priority shadowing .shader file in Assets/ invalidates cleanly.
    let shadow_shader = scratch.write(
        "Assets/ShadowMain.shader",
        r#"Shader "Tests/CachedMain" {
            SubShader {
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ SHADOW_SHADER_KW
                    ENDHLSL
                }
            }
        }"#,
    );
    let p9 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a9 = ask(&p9, "Tests/CachedMain");
    assert!(p9.preprocess_runs() > 0);
    assert!(names(&a9).contains(&"SHADOW_SHADER_KW".to_string()));
    std::fs::remove_file(&shadow_shader).unwrap();

    // 8. Corrupt cache file recovers cleanly.
    let cache_dir =
        declarations_cache_dir(&cached_inputs(&scratch, roots.clone(), vec![], MEASURED)).unwrap();
    for entry in std::fs::read_dir(&cache_dir).unwrap().flatten() {
        let name = entry.file_name().to_string_lossy().into_owned();
        if name.starts_with("sd-") {
            std::fs::write(entry.path(), "not-json").unwrap();
        }
    }
    let p10 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a10 = ask(&p10, "Tests/CachedMain");
    assert_eq!(a10, a7);

    // 9. Distinct DECLARATIONS_CACHE_VERSION uses a distinct keyed directory.
    let base_dir = unbound_project::unbound_dir(&scratch.0).join("shader-declarations");
    assert_ne!(
        unbound_shaders::precache::keyed_dir(&base_dir, DECLARATIONS_CACHE_VERSION, "id"),
        unbound_shaders::precache::keyed_dir(&base_dir, DECLARATIONS_CACHE_VERSION + 1, "id")
    );
}

#[test]
fn shader_passes_and_compute_kernel_threads_disk_cache_hit_and_invalidate() {
    let scratch = Scratch::new("decl-passes-compute-cache");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/PassShader.shader",
        r#"Shader "Tests/PassShader" {
            SubShader {
                Tags { "RenderPipeline" = "UniversalPipeline" }
                Pass { Name "URPPass" Tags { "LightMode" = "UniversalForward" } }
            }
            SubShader {
                Pass { Name "BuiltinPass" Tags { "LightMode" = "ForwardBase" } }
            }
            Fallback "Tests/PassFall"
        }"#,
    );
    scratch.write(
        "Assets/PassFall.shader",
        r#"Shader "Tests/PassFall" {
            SubShader {
                Pass { Name "FallPass" Tags { "LightMode" = "ShadowCaster" } }
            }
        }"#,
    );
    let roots = vec![scratch.0.join("Assets")];

    // 1. shader-passes cold + warm hit + pipeline separation + file edit invalidation.
    let p1 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let urp1: Value =
        serde_json::from_str(&p1.shader_passes("Tests/PassShader", "UniversalPipeline")).unwrap();
    let bi1: Value = serde_json::from_str(&p1.shader_passes("Tests/PassShader", "")).unwrap();
    assert_eq!(urp1["passes"][0]["name"], "URPPass");
    assert_eq!(bi1["passes"][0]["name"], "BuiltinPass");

    let p2 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let urp2: Value =
        serde_json::from_str(&p2.shader_passes("Tests/PassShader", "UniversalPipeline")).unwrap();
    assert_eq!(urp1, urp2);

    // Edit shader pass name -> invalidates disk cache cleanly.
    scratch.write(
        "Assets/PassShader.shader",
        r#"Shader "Tests/PassShader" {
            SubShader {
                Tags { "RenderPipeline" = "UniversalPipeline" }
                Pass { Name "URPPassV2" Tags { "LightMode" = "UniversalForward" } }
            }
        }"#,
    );
    let p3 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let urp3: Value =
        serde_json::from_str(&p3.shader_passes("Tests/PassShader", "UniversalPipeline")).unwrap();
    assert_eq!(urp3["passes"][0]["name"], "URPPassV2");

    // 2. compute-kernel-threads cold + repeated memoization + warm disk hit (0 preprocess) + invalidation.
    scratch.write("Assets/CompThreads.hlsl", "#define CS_X 8\n");
    let comp_path = scratch.write(
        "Assets/MyCompute.compute",
        r#"
#pragma kernel CSMain
#pragma multi_compile _ ALT_THREADS
#include "CompThreads.hlsl"
RWStructuredBuffer<float> _Buf;
#ifdef ALT_THREADS
[numthreads(4, 4, 1)]
#else
[numthreads(CS_X, 2, 1)]
#endif
void CSMain(uint3 id : SV_DispatchThreadID) {
    _Buf[id.x] = 1.0;
}
"#,
    );
    let comp_str = comp_path.to_str().unwrap();

    let c1 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    assert_eq!(
        c1.compute_kernel_threads(comp_str, "CSMain", &[]),
        Some(Ok([8, 2, 1]))
    );
    let runs_after_cold = c1.preprocess_runs();
    assert!(runs_after_cold > 0);
    // Repeated query on same provider hits in-memory memoization without re-preprocessing.
    assert_eq!(
        c1.compute_kernel_threads(comp_str, "CSMain", &[]),
        Some(Ok([8, 2, 1]))
    );
    assert_eq!(c1.preprocess_runs(), runs_after_cold);

    // Warm query on fresh provider hits disk cache with 0 preprocessing runs.
    let c2 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    assert_eq!(
        c2.compute_kernel_threads(comp_str, "CSMain", &[]),
        Some(Ok([8, 2, 1]))
    );
    assert_eq!(
        c2.preprocess_runs(),
        0,
        "warm compute-kernel-threads must skip preprocessing"
    );

    // Editing transitive include invalidates cleanly.
    scratch.write("Assets/CompThreads.hlsl", "#define CS_X 16\n");
    let c3 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    assert_eq!(
        c3.compute_kernel_threads(comp_str, "CSMain", &[]),
        Some(Ok([16, 2, 1]))
    );
    assert!(c3.preprocess_runs() > 0);

    // Keyword change selects the alternate thread group size.
    assert_eq!(
        c3.compute_kernel_threads(comp_str, "CSMain", &["ALT_THREADS".into()]),
        Some(Ok([4, 4, 1]))
    );
}

#[test]
fn disk_caches_skip_errors_handle_sibling_dropped_usepass_and_cg_switch() {
    let scratch = Scratch::new("decl-cache-controls");
    let roots = vec![scratch.0.join("Assets"), scratch.0.join("Packages/PkgA")];

    // 1. Provider::new with declarations_cache_dir: Some(...) creates nothing until queried.
    let lazy_provider = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    assert!(
        entries(&scratch.0).is_empty(),
        "Provider::new must create no files or directories: {:?}",
        entries(&scratch.0)
    );
    drop(lazy_provider);

    scratch.write(
        "CGIncludes/UnityCG.cginc",
        "#pragma multi_compile _ CG_INSTALL\n",
    );
    scratch.write(
        "sources/CGIncludes/UnityCG.cginc",
        "#pragma multi_compile _ CG_BUILTIN_SRC\n",
    );

    let make_with_sources = |cache_sub: &str| {
        let mut inp = cached_inputs(&scratch, roots.clone(), vec![], MEASURED);
        inp.cache_root = scratch.0.join(cache_sub);
        let src_cg = scratch.0.join("sources/CGIncludes");
        inp.builtin_sources = Arc::new(move || {
            Ok(BuiltinSources {
                cg_includes: src_cg.clone(),
                shader_roots: Vec::new(),
            })
        });
        Provider::new(inp)
    };

    // 2. `found: false` and `known: false` are never cached: creating the shader later succeeds.
    let p_miss = make_with_sources("cache-a");
    assert_eq!(ask(&p_miss, "Tests/Later")["found"], false);
    let sp_miss: Value = serde_json::from_str(&p_miss.shader_passes("Tests/Later", "")).unwrap();
    assert_eq!(sp_miss["known"], false);

    scratch.write(
        "Assets/Later.shader",
        r#"Shader "Tests/Later" {
            SubShader { Pass { Name "LATER" Tags { "LightMode"="Always" } } }
        }"#,
    );
    let p_found = make_with_sources("cache-a");
    assert_eq!(ask(&p_found, "Tests/Later")["found"], true);
    let sp_found: Value = serde_json::from_str(&p_found.shader_passes("Tests/Later", "")).unwrap();
    assert_eq!(sp_found["known"], true);
    assert_eq!(sp_found["passes"][0]["name"], "LATER");

    // 3. Broken `#include` error is never cached: adding the missing include later succeeds.
    scratch.write(
        "Assets/NeedsInc.shader",
        r#"Shader "Tests/NeedsInc" {
            SubShader {
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #include_with_pragmas "LateInclude.hlsl"
                    ENDHLSL
                }
            }
        }"#,
    );
    let p_err = make_with_sources("cache-a");
    assert_eq!(ask(&p_err, "Tests/NeedsInc")["keywords_known"], false);
    scratch.write(
        "Assets/LateInclude.hlsl",
        "#pragma multi_compile _ LATE_KW\n",
    );
    let p_fixed = make_with_sources("cache-a");
    let a_fixed = ask(&p_fixed, "Tests/NeedsInc");
    assert_eq!(a_fixed["keywords_known"], true);
    assert!(names(&a_fixed).contains(&"LATE_KW".to_string()));

    // 4. Compute compile failure is never cached: fixing the compute shader later succeeds.
    let broken_comp = scratch.write(
        "Assets/Recover.compute",
        "#pragma kernel CSMain\nvoid CSMain() { missing_fn(); }\n",
    );
    let broken_str = broken_comp.to_str().unwrap();
    let c_err = make_with_sources("cache-a");
    assert!(
        c_err
            .compute_kernel_threads(broken_str, "CSMain", &[])
            .unwrap()
            .is_err()
    );
    scratch.write(
        "Assets/Recover.compute",
        "#pragma kernel CSMain\nRWStructuredBuffer<float> _Out;\n[numthreads(4, 2, 1)]\nvoid CSMain(uint3 id : SV_DispatchThreadID) { _Out[id.x] = 1.0; }\n",
    );
    let c_ok = make_with_sources("cache-a");
    assert_eq!(
        c_ok.compute_kernel_threads(broken_str, "CSMain", &[]),
        Some(Ok([4, 2, 1]))
    );

    // 5. Switching between install CGIncludes and builtin_sources invalidates cleanly.
    scratch.write(
        "Assets/CgSwitch.shader",
        r#"Shader "Tests/CgSwitch" {
            SubShader {
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #include_with_pragmas "UnityCG.cginc"
                    ENDHLSL
                }
            }
        }"#,
    );
    let cg_p1 = make_with_sources("cache-a");
    let cg_a1 = ask(&cg_p1, "Tests/CgSwitch");
    assert!(names(&cg_a1).contains(&"CG_INSTALL".to_string()));

    std::fs::remove_file(scratch.0.join("CGIncludes/UnityCG.cginc")).unwrap();
    let cg_p2 = make_with_sources("cache-a");
    let cg_a2 = ask(&cg_p2, "Tests/CgSwitch");
    assert!(cg_p2.preprocess_runs() > 0);
    assert!(names(&cg_a2).contains(&"CG_BUILTIN_SRC".to_string()));
    assert!(!names(&cg_a2).contains(&"CG_INSTALL".to_string()));

    scratch.write(
        "CGIncludes/UnityCG.cginc",
        "#pragma multi_compile _ CG_INSTALL\n",
    );
    let cg_p3 = make_with_sources("cache-a");
    let cg_a3 = ask(&cg_p3, "Tests/CgSwitch");
    assert!(names(&cg_a3).contains(&"CG_INSTALL".to_string()));
    assert!(!names(&cg_a3).contains(&"CG_BUILTIN_SRC".to_string()));

    scratch.write(
        "CGIncludes/UnityCG.cginc",
        "#pragma multi_compile _ CG_INSTALL_V2\n",
    );
    let cg_p4 = make_with_sources("cache-a");
    let cg_a4 = ask(&cg_p4, "Tests/CgSwitch");
    assert!(cg_p4.preprocess_runs() > 0);
    assert!(names(&cg_a4).contains(&"CG_INSTALL_V2".to_string()));

    // 6. Sibling-dropped UsePass donor edit invalidates BOTH shader-declarations (with GLSLPROGRAM
    // declared BEFORE UsePass so keyword extraction exits early) AND shader-passes, including
    // through a non-mixed intermediate chained donor.
    scratch.write(
        "Assets/SiblingDonor.shader",
        r#"Shader "Tests/SiblingDonor" {
            SubShader {
                Pass { Name "DONOR" Tags { "LightMode"="ForwardAdd" } }
            }
        }"#,
    );
    scratch.write(
        "Packages/PkgA/SiblingConsumer.shader",
        r#"Shader "Tests/SiblingConsumer" {
            SubShader {
                Pass {
                    Tags { "LightMode"="ForwardBase" }
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
                Pass {
                    Name "GLSL"
                    Tags { "LightMode"="CustomSrp" }
                    GLSLPROGRAM
                    void main() {}
                    ENDGLSL
                }
                UsePass "Tests/SiblingDonor/DONOR"
            }
        }"#,
    );
    let sd1 = make_with_sources("cache-a");
    let decl1 = ask(&sd1, "Tests/SiblingConsumer");
    assert_eq!(decl1["keywords_known"], false);
    assert_eq!(
        decl1["subshaders"][0]["passes"].as_array().unwrap().len(),
        1
    );
    let sp1: Value = serde_json::from_str(&sd1.shader_passes("Tests/SiblingConsumer", "")).unwrap();
    assert_eq!(sp1["passes"].as_array().unwrap().len(), 1);

    // Edit donor so its LightMode is no longer dropped as a sibling of ForwardBase.
    scratch.write(
        "Assets/SiblingDonor.shader",
        r#"Shader "Tests/SiblingDonor" {
            SubShader {
                Pass { Name "DONOR" Tags { "LightMode"="CustomDonor" } }
            }
        }"#,
    );
    let sd2 = make_with_sources("cache-a");
    let decl2 = ask(&sd2, "Tests/SiblingConsumer");
    assert_eq!(
        decl2["subshaders"][0]["passes"].as_array().unwrap().len(),
        2
    );
    let sp2: Value = serde_json::from_str(&sd2.shader_passes("Tests/SiblingConsumer", "")).unwrap();
    assert_eq!(sp2["passes"].as_array().unwrap().len(), 2);

    // Chained 2-hop donor where the intermediate shader has NO excluded passes (`sub.dropped` empty).
    scratch.write(
        "Assets/ChainLeaf.shader",
        r#"Shader "Tests/ChainLeaf" {
            SubShader {
                Pass { Name "DONOR" Tags { "LightMode"="ForwardAdd" } }
            }
        }"#,
    );
    scratch.write(
        "Assets/ChainMid.shader",
        r#"Shader "Tests/ChainMid" {
            SubShader {
                UsePass "Tests/ChainLeaf/DONOR"
            }
        }"#,
    );
    scratch.write(
        "Packages/PkgA/ChainConsumer.shader",
        r#"Shader "Tests/ChainConsumer" {
            SubShader {
                Pass {
                    Tags { "LightMode"="ForwardBase" }
                    HLSLPROGRAM
                    #pragma only_renderers d3d11
                    #pragma vertex vert
                    #pragma fragment frag
                    ENDHLSL
                }
                Pass {
                    Name "GLSL"
                    Tags { "LightMode"="CustomSrp" }
                    GLSLPROGRAM
                    void main() {}
                    ENDGLSL
                }
                UsePass "Tests/ChainMid/DONOR"
            }
        }"#,
    );
    let ch1 = make_with_sources("cache-a");
    let ch_decl1 = ask(&ch1, "Tests/ChainConsumer");
    assert_eq!(ch_decl1["keywords_known"], false);
    assert_eq!(
        ch_decl1["subshaders"][0]["passes"]
            .as_array()
            .unwrap()
            .len(),
        1
    );
    let ch_sp1: Value =
        serde_json::from_str(&ch1.shader_passes("Tests/ChainConsumer", "")).unwrap();
    assert_eq!(ch_sp1["passes"].as_array().unwrap().len(), 1);

    // Editing ChainLeaf invalidates BOTH cached declarations and cached shader-passes.
    scratch.write(
        "Assets/ChainLeaf.shader",
        r#"Shader "Tests/ChainLeaf" {
            SubShader {
                Pass { Name "DONOR" Tags { "LightMode"="CustomLeaf" } }
            }
        }"#,
    );
    let ch2 = make_with_sources("cache-a");
    let ch_decl2 = ask(&ch2, "Tests/ChainConsumer");
    assert_eq!(
        ch_decl2["subshaders"][0]["passes"]
            .as_array()
            .unwrap()
            .len(),
        2
    );
    let ch_sp2: Value =
        serde_json::from_str(&ch2.shader_passes("Tests/ChainConsumer", "")).unwrap();
    assert_eq!(ch_sp2["passes"].as_array().unwrap().len(), 2);

    // 7. shader-passes invalidates on Fallback edit, shadowing shader creation/deletion, and
    // corrupt `sp-*.json` recovery.
    scratch.write(
        "Packages/PkgA/FbBase.shader",
        r#"Shader "Tests/FbBase" {
            SubShader { Tags { "RenderPipeline"="OtherPipe" } Pass { Name "OTHER" } }
            Fallback "Tests/FbTarget"
        }"#,
    );
    scratch.write(
        "Packages/PkgA/FbTarget.shader",
        r#"Shader "Tests/FbTarget" {
            SubShader { Pass { Name "FB_V1" } }
        }"#,
    );
    let fb1 = make_with_sources("cache-a");
    let fb_sp1: Value = serde_json::from_str(&fb1.shader_passes("Tests/FbBase", "")).unwrap();
    assert_eq!(fb_sp1["passes"][0]["name"], "FB_V1");

    scratch.write(
        "Packages/PkgA/FbTarget.shader",
        r#"Shader "Tests/FbTarget" {
            SubShader { Pass { Name "FB_V2" } }
        }"#,
    );
    let fb2 = make_with_sources("cache-a");
    let fb_sp2: Value = serde_json::from_str(&fb2.shader_passes("Tests/FbBase", "")).unwrap();
    assert_eq!(fb_sp2["passes"][0]["name"], "FB_V2");

    // Higher-priority shadowing shader creation and deletion.
    let shadow_fb = scratch.write(
        "Assets/FbShadow.shader",
        r#"Shader "Tests/FbBase" {
            SubShader { Pass { Name "SHADOWED" } }
        }"#,
    );
    let fb3 = make_with_sources("cache-a");
    let fb_sp3: Value = serde_json::from_str(&fb3.shader_passes("Tests/FbBase", "")).unwrap();
    assert_eq!(fb_sp3["passes"][0]["name"], "SHADOWED");

    std::fs::remove_file(&shadow_fb).unwrap();
    let fb4 = make_with_sources("cache-a");
    let fb_sp4: Value = serde_json::from_str(&fb4.shader_passes("Tests/FbBase", "")).unwrap();
    assert_eq!(fb_sp4["passes"][0]["name"], "FB_V2");

    // Corrupt `sp-*.json` recovers cleanly.
    let cache_dir =
        declarations_cache_dir(&cached_inputs(&scratch, roots.clone(), vec![], MEASURED)).unwrap();
    let mut sp_corrupted = 0;
    for entry in std::fs::read_dir(&cache_dir).unwrap().flatten() {
        let name = entry.file_name().to_string_lossy().into_owned();
        if name.starts_with("sp-") {
            std::fs::write(entry.path(), "{corrupt").unwrap();
            sp_corrupted += 1;
        }
    }
    assert!(sp_corrupted > 0);
    let fb5 = make_with_sources("cache-a");
    let fb_sp5: Value = serde_json::from_str(&fb5.shader_passes("Tests/FbBase", "")).unwrap();
    assert_eq!(fb_sp5, fb_sp4);

    // 8. Different `cache_root` produces distinct declaration and pass cache keys.
    let mut inp_a = cached_inputs(&scratch, roots.clone(), vec![], MEASURED);
    let mut inp_b = cached_inputs(&scratch, roots, vec![], MEASURED);
    inp_a.cache_root = scratch.0.join("cache-a");
    inp_b.cache_root = scratch.0.join("cache-b");
    assert_ne!(
        shader_declaration_key(&inp_a, "Tests/FbBase"),
        shader_declaration_key(&inp_b, "Tests/FbBase")
    );
    assert_ne!(
        shader_passes_key(&inp_a, "Tests/FbBase", ""),
        shader_passes_key(&inp_b, "Tests/FbBase", "")
    );
}

#[test]
fn generated_shaders_root_matches_unbound_project_dir_settings() {
    use unbound_project::is_unbound_dir_at;
    use unbound_shaders::shaderlab::is_generated_shaders_of;
    let default = |dir: &Path| is_unbound_dir_at(dir, None);
    let outside = |dir: &Path| is_unbound_dir_at(dir, Some(Path::new("/elsewhere/data")));
    let nested = |dir: &Path| is_unbound_dir_at(dir, Some(Path::new("Build/Data")));
    assert!(is_generated_shaders_of(
        Path::new("/p/Library/Unbound/GeneratedShaders"),
        default
    ));
    assert!(!is_generated_shaders_of(
        Path::new("/p/Other/Unbound/GeneratedShaders"),
        default
    ));
    assert!(!is_generated_shaders_of(
        Path::new("/p/LibraryUnbound/GeneratedShaders"),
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
        Path::new("/p/Library/Unbound/GeneratedShaders"),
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

#[test]
fn shader_declarations_persisted_file_stamps_hit_and_invalidate_on_edits() {
    use std::time::{Duration, SystemTime};
    let scratch = Scratch::new("decl-stamped-cache");
    let cg = scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    let inc = scratch.write("Assets/StampInc.hlsl", "#pragma multi_compile _ INC_A\n");
    let donor = scratch.write(
        "Assets/StampDonor.shader",
        r#"Shader "Tests/StampDonor" {
            SubShader {
                Pass {
                    Name "SHARED"
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ DON_A
                    ENDHLSL
                }
            }
        }"#,
    );
    let main = scratch.write(
        "Assets/StampMain.shader",
        r#"Shader "Tests/StampMain" {
            SubShader {
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #include_with_pragmas "Assets/StampInc.hlsl"
                    #pragma multi_compile _ OWN_A
                    ENDHLSL
                }
                UsePass "Tests/StampDonor/SHARED"
            }
        }"#,
    );

    // Age all inputs past STABLE_AGE so the cold cache write persists FileStamps.
    let aged = SystemTime::now() - Duration::from_secs(10);
    for path in [&cg, &inc, &donor, &main] {
        std::fs::OpenOptions::new()
            .write(true)
            .open(path)
            .unwrap()
            .set_modified(aged)
            .unwrap();
    }

    let roots = vec![scratch.0.join("Assets")];

    // Cold run writes framed cache with persisted FileStamps.
    let p1 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a1 = ask(&p1, "Tests/StampMain");
    assert!(p1.preprocess_runs() > 0);
    assert!(names(&a1).contains(&"OWN_A".to_string()));
    assert!(names(&a1).contains(&"INC_A".to_string()));
    assert!(names(&a1).contains(&"DON_A".to_string()));

    // Verify at least one persisted FileStamp was written into the disk cache.
    let cache_dir =
        declarations_cache_dir(&cached_inputs(&scratch, roots.clone(), vec![], MEASURED)).unwrap();
    let cache_file = std::fs::read_dir(&cache_dir)
        .unwrap()
        .flatten()
        .find(|e| e.file_name().to_string_lossy().starts_with("sd-"))
        .expect("sd-* cache file")
        .path();
    let entry = read_cached_declaration(&cache_file).expect("framed declaration cache");
    assert!(
        entry.deps.files.iter().any(|dep| dep.stamp.is_some()),
        "aged dependencies should persist FileStamp metadata"
    );

    // Warm run hits via persisted FileStamps without preprocessing.
    let p2 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a2 = ask(&p2, "Tests/StampMain");
    assert_eq!(a1, a2);
    assert_eq!(p2.preprocess_runs(), 0);

    // Control 1: same-length edit to aged shader immediately invalidates.
    scratch.write(
        "Assets/StampMain.shader",
        r#"Shader "Tests/StampMain" {
            SubShader {
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #include_with_pragmas "Assets/StampInc.hlsl"
                    #pragma multi_compile _ OWN_B
                    ENDHLSL
                }
                UsePass "Tests/StampDonor/SHARED"
            }
        }"#,
    );
    let p3 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a3 = ask(&p3, "Tests/StampMain");
    assert!(p3.preprocess_runs() > 0);
    assert!(names(&a3).contains(&"OWN_B".to_string()));
    assert!(!names(&a3).contains(&"OWN_A".to_string()));

    // Control 2: same-length edit to aged .hlsl include immediately invalidates.
    scratch.write("Assets/StampInc.hlsl", "#pragma multi_compile _ INC_B\n");
    let p4 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a4 = ask(&p4, "Tests/StampMain");
    assert!(p4.preprocess_runs() > 0);
    assert!(names(&a4).contains(&"INC_B".to_string()));
    assert!(!names(&a4).contains(&"INC_A".to_string()));

    // Control 3: same-length edit to aged UsePass donor immediately invalidates.
    scratch.write(
        "Assets/StampDonor.shader",
        r#"Shader "Tests/StampDonor" {
            SubShader {
                Pass {
                    Name "SHARED"
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ DON_B
                    ENDHLSL
                }
            }
        }"#,
    );
    let p5 = Provider::new(cached_inputs(&scratch, roots.clone(), vec![], MEASURED));
    let a5 = ask(&p5, "Tests/StampMain");
    assert!(p5.preprocess_runs() > 0);
    assert!(names(&a5).contains(&"DON_B".to_string()));
    assert!(!names(&a5).contains(&"DON_A".to_string()));
}

#[test]
#[ignore]
fn bench_shader_declarations_warm_startup() {
    use std::time::{Duration, Instant, SystemTime};
    let scratch = Scratch::new("bench-shader-decl");
    scratch.write("CGIncludes/UnityCG.cginc", "// stand-in\n");
    scratch.write(
        "Assets/Includes/SharedA.hlsl",
        "#pragma multi_compile _ BENCH_A_ON\nfloat bench_a(float x) { return x * 2.0; }\n",
    );
    scratch.write(
        "Assets/Includes/SharedB.hlsl",
        "#include_with_pragmas \"SharedA.hlsl\"\n#pragma shader_feature_local _ BENCH_B_ON\n",
    );
    // Populate 150 directories with 2,000 non-shader asset files to simulate a real Unity project.
    for d in 0..150 {
        for f in 0..13 {
            scratch.write(
                &format!("Assets/Content/Dir{d:03}/Asset{f:02}.mat"),
                "%YAML 1.1\n--- !u!21 &2100000\nMaterial:\n  m_Name: M\n",
            );
        }
    }
    let filler: String = (0..180)
        .map(|i| format!("float helper_{i}(float v) {{ return v * {i}.0 + 1.0; }}\n"))
        .collect();
    let mut shader_names = Vec::new();
    for i in 0..40 {
        let name = format!("Bench/CustomShader{i:02}");
        let src = format!(
            r#"Shader "{name}" {{
    Properties {{ _Color ("Color", Color) = (1,1,1,1) }}
    SubShader {{
        Tags {{ "RenderType"="Opaque" "Queue"="Geometry" }}
        Pass {{
            Name "FORWARD"
            Tags {{ "LightMode"="ForwardBase" }}
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include_with_pragmas "Assets/Includes/SharedB.hlsl"
            #pragma multi_compile _ KEY_{i}_A KEY_{i}_B
            {filler}
            ENDHLSL
        }}
        Pass {{
            Name "SHADOWCASTER"
            Tags {{ "LightMode"="ShadowCaster" }}
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_shadowcaster
            {filler}
            ENDHLSL
        }}
    }}
}}"#
        );
        scratch.write(
            &format!("Assets/Shaders/Group{}/S{i:02}.shader", i % 8),
            &src,
        );
        shader_names.push(name);
    }

    let installed_data = unbound_project::install::installed_data("6000.0.71f1");
    let builtin_names = [
        "Standard",
        "UI/Default",
        "Sprites/Default",
        "Unlit/Texture",
        "Unlit/Color",
        "Particles/Standard Unlit",
        "Hidden/BlitCopy",
        "Mobile/Diffuse",
        "GUI/Text Shader",
        "Legacy Shaders/Diffuse",
    ];
    if installed_data.is_some() {
        for b in builtin_names {
            shader_names.push(b.to_string());
        }
    }

    let roots = vec![scratch.0.join("Assets")];
    let make_inputs = || {
        let mut inp = cached_inputs(&scratch, roots.clone(), vec![], MEASURED);
        if let Some(ref data) = installed_data {
            inp.unity_data = data.clone();
            inp.cache_root = unbound_project::cache_root();
        }
        inp
    };

    // Cold run to populate disk cache.
    let t_cold = Instant::now();
    let p_cold = Provider::new(make_inputs());
    for name in &shader_names {
        let ans = ask(&p_cold, name);
        assert_eq!(ans["found"], true, "shader {name} should be found");
    }
    let cold_ms = t_cold.elapsed().as_secs_f64() * 1000.0;

    // Age all scratch files past STABLE_AGE (2s) so warm startup matches real disk state.
    let aged = SystemTime::now() - Duration::from_secs(10);
    for entry in walkdir::WalkDir::new(scratch.0.join("Assets"))
        .into_iter()
        .flatten()
    {
        if entry.file_type().is_file() {
            if let Ok(f) = std::fs::OpenOptions::new().write(true).open(entry.path()) {
                let _ = f.set_modified(aged);
            }
        }
    }
    if let Ok(f) = std::fs::OpenOptions::new()
        .write(true)
        .open(scratch.0.join("CGIncludes/UnityCG.cginc"))
    {
        let _ = f.set_modified(aged);
    }

    // Measure standalone ShaderIndex::scan_with.
    let mut scan_samples = Vec::new();
    for _ in 0..5 {
        let t = Instant::now();
        let idx = ShaderIndex::scan_with(
            &roots,
            selection_rules(MEASURED),
            Some(unbound_project::is_unbound_dir),
        );
        assert_eq!(idx.len(), 40);
        scan_samples.push(t.elapsed().as_secs_f64() * 1000.0);
    }
    scan_samples.sort_by(|a, b| a.total_cmp(b));

    // Measure warm disk-cache startup on fresh Provider (5 runs, median).
    let mut warm_disk_samples = Vec::new();
    let mut warm_mem_samples = Vec::new();
    for _ in 0..5 {
        let p = Provider::new(make_inputs());
        let t0 = Instant::now();
        for name in &shader_names {
            let s = p.shader(name);
            assert!(s.contains("\"found\":true"));
        }
        warm_disk_samples.push(t0.elapsed().as_secs_f64() * 1000.0);
        assert_eq!(
            p.preprocess_runs(),
            0,
            "warm disk cache must do 0 preprocess runs"
        );

        let t1 = Instant::now();
        for name in &shader_names {
            let s = p.shader(name);
            assert!(s.contains("\"found\":true"));
        }
        warm_mem_samples.push(t1.elapsed().as_secs_f64() * 1000.0);
    }
    warm_disk_samples.sort_by(|a, b| a.total_cmp(b));
    warm_mem_samples.sort_by(|a, b| a.total_cmp(b));

    eprintln!(
        "BENCH shader_declarations (n={}, builtins={}): cold={:.2} ms | scan_with_med={:.2} ms | warm_disk_med={:.2} ms ({:.3} ms/call) | warm_mem_med={:.2} ms ({:.3} ms/call)",
        shader_names.len(),
        installed_data.is_some(),
        cold_ms,
        scan_samples[2],
        warm_disk_samples[2],
        warm_disk_samples[2] / shader_names.len() as f64,
        warm_mem_samples[2],
        warm_mem_samples[2] / shader_names.len() as f64,
    );
}
