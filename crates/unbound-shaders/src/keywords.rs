//! The keywords a shader or compute shader declares (`Shader.keywordSpace`), in Unity's order,
//! read from its programs' `#pragma` lines after preprocessing: declarations in inactive `#if`
//! branches and in plain `#include`s are not the program's, `#include_with_pragmas` ones are.
//!
//! These are the rules of one release. Which release has them is the compatibility profile's
//! choice (`unbound_compat::ShaderKeywordRules`); this module does not look at versions, and a
//! caller must not apply it for a release the profile gives no rules. Measured on 6000.0.71f1
//! (tests/projects/shaderkeywords `Reference/unity-6000.0.71f1.jsonl`, probe shaders on a Linux
//! Editor with OpenGLCore) and checked offline against the keyword lists Unity serialized for its
//! built-in shaders of that release:
//!
//! A shader's space starts with the four stereo keywords. Each pass of each of its own SubShaders
//! then adds its new keywords stage by stage (vertex first, then fragment,
//! hull, domain, geometry, ray tracing; declarations for all stages count as the vertex stage's,
//! after its own). Within a stage: global declarations (`multi_compile`, `shader_feature`,
//! `dynamic_branch`) in source order, then the fog, instancing and particle sets, then local
//! declarations, then the light pass sets (`multi_compile_fwdbase`, `_shadowcaster`, ...).
//! `skip_variants` keywords are not the program's. A fixed-function pass declares the fog set; a
//! surface shader the keywords of the passes Unity generates for it. A compute shader lists its
//! local declarations before its global ones, without stereo keywords.
//!
//! A declaration form these rules do not know makes the whole space unknown (an error), never a
//! partial list. The provider also checks the Fallback chain; an extension/flag merge it cannot
//! establish remains unknown. Surface options, unrecognized fixed-function Fog Mode values, and
//! lightpass ordering are unsupported metadata cases, not guessed complete spaces.
use crate::preprocess::Pragma;
use anyhow::{Result, bail};

/// A declared keyword: local (`_local` declarations) or global (overridable by global keyword
/// state), and whether it is a `dynamic_branch` keyword.
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub struct Declared {
    pub name: String,
    pub local: bool,
    pub dynamic: bool,
}

/// The keywords every shader's space starts with (the engine's stereo rendering modes).
pub const STEREO: [&str; 4] = [
    "STEREO_INSTANCING_ON",
    "UNITY_SINGLE_PASS_STEREO",
    "STEREO_MULTIVIEW_ON",
    "STEREO_CUBEMAP_RENDER_ON",
];

/// Where a declaration comes in a stage's list.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Group {
    Global,
    /// The fog, instancing and particle sets.
    Builtin,
    Local,
    /// A light pass set (`multi_compile_fwdbase`, ...).
    LightPass,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Stage {
    All,
    Vertex,
    Fragment,
    Hull,
    Domain,
    Geometry,
    RayTracing,
}

const STAGES: [Stage; 6] = [
    Stage::Vertex,
    Stage::Fragment,
    Stage::Hull,
    Stage::Domain,
    Stage::Geometry,
    Stage::RayTracing,
];

#[derive(Debug, Clone)]
struct Declaration {
    keywords: Vec<String>,
    group: Group,
    stage: Stage,
    dynamic: bool,
}

fn set(words: &[&str], group: Group) -> Declaration {
    Declaration {
        keywords: words.iter().map(|w| w.to_string()).collect(),
        group,
        stage: Stage::All,
        dynamic: false,
    }
}

const FOG: [&str; 3] = ["FOG_LINEAR", "FOG_EXP", "FOG_EXP2"];
const FWDBASE: [&str; 9] = [
    "DIRECTIONAL",
    "LIGHTPROBE_SH",
    "SHADOWS_SHADOWMASK",
    "DYNAMICLIGHTMAP_ON",
    "LIGHTMAP_ON",
    "LIGHTMAP_SHADOW_MIXING",
    "DIRLIGHTMAP_COMBINED",
    "SHADOWS_SCREEN",
    "VERTEXLIGHT_ON",
];
const FWDADD: [&str; 5] = [
    "POINT",
    "DIRECTIONAL",
    "SPOT",
    "POINT_COOKIE",
    "DIRECTIONAL_COOKIE",
];
const FULLSHADOWS: [&str; 4] = [
    "SHADOWS_DEPTH",
    "SHADOWS_SCREEN",
    "SHADOWS_SOFT",
    "SHADOWS_CUBE",
];
const SHADOWCASTER: [&str; 2] = ["SHADOWS_DEPTH", "SHADOWS_CUBE"];
const PREPASSFINAL: [&str; 6] = [
    "LIGHTPROBE_SH",
    "DYNAMICLIGHTMAP_ON",
    "SHADOWS_SHADOWMASK",
    "LIGHTMAP_ON",
    "DIRLIGHTMAP_COMBINED",
    "UNITY_HDR_ON",
];

const SHADOWCOLLECTOR: [&str; 2] = ["SHADOWS_SPLIT_SPHERES", "SHADOWS_SINGLE_CASCADE"];

pub(crate) fn skipped_keywords(pragmas: &[Pragma]) -> impl Iterator<Item = &String> {
    pragmas
        .iter()
        .filter(|p| p.words.first().is_some_and(|w| w == "skip_variants"))
        .flat_map(|p| p.words.iter().skip(1))
}

/// A program's keyword declarations, in source order, without the keywords its `skip_variants`
/// lines name.
fn declarations(pragmas: &[Pragma]) -> Result<Vec<Declaration>> {
    let skipped: Vec<&String> = skipped_keywords(pragmas).collect();
    let mut out = declared(pragmas, false)?;
    for d in &mut out {
        d.keywords.retain(|k| !skipped.contains(&k));
    }
    out.retain(|d| !d.keywords.is_empty());
    Ok(out)
}

fn declared(pragmas: &[Pragma], placeholders: bool) -> Result<Vec<Declaration>> {
    let mut out = Vec::new();
    let procedural = pragmas.iter().any(|p| {
        p.words.first().is_some_and(|w| w == "instancing_options")
            && p.words.iter().skip(1).any(|w| w.starts_with("procedural:"))
    });
    for pragma in pragmas {
        let Some((first, rest)) = pragma.words.split_first() else {
            continue;
        };
        let light = |words: &[&str]| set(words, Group::LightPass);
        match first.as_str() {
            "multi_compile_fog" => {
                let mut d = set(&FOG, Group::Builtin);
                if placeholders {
                    d.keywords.insert(0, "__".into());
                }
                out.push(d);
            }
            "multi_compile_instancing" => {
                let mut d = set(&["INSTANCING_ON"], Group::Builtin);
                if procedural {
                    d.keywords.push("PROCEDURAL_INSTANCING_ON".into());
                }
                out.push(d);
            }
            "multi_compile_particles" => out.push(set(&["SOFTPARTICLES_ON"], Group::Builtin)),
            "multi_compile_fwdbase" | "multi_compile_fwdbasealpha" => {
                let mut d = light(&FWDBASE);
                let mut no_lightmap = false;
                let mut no_shadow = false;
                for option in rest {
                    match option.as_str() {
                        "nodirlightmap" => d.keywords.retain(|k| k != "DIRLIGHTMAP_COMBINED"),
                        "noshadowmask" => d.keywords.retain(|k| k != "SHADOWS_SHADOWMASK"),
                        "nodynlightmap" => d.keywords.retain(|k| k != "DYNAMICLIGHTMAP_ON"),
                        "novertexlight" => d.keywords.retain(|k| k != "VERTEXLIGHT_ON"),
                        "noshadow" => {
                            no_shadow = true;
                            d.keywords
                                .retain(|k| k != "SHADOWS_SHADOWMASK" && k != "SHADOWS_SCREEN");
                        }
                        "nolightmap" => {
                            no_lightmap = true;
                            d.keywords.retain(|k| k != "LIGHTMAP_ON");
                        }
                        _ => bail!("multi_compile_fwdbase option `{option}` is not measured"),
                    }
                }
                if no_lightmap {
                    if no_shadow {
                        d.keywords.retain(|k| k != "LIGHTMAP_SHADOW_MIXING");
                    } else {
                        move_keyword_after(
                            &mut d.keywords,
                            "LIGHTMAP_SHADOW_MIXING",
                            "SHADOWS_SCREEN",
                        );
                    }
                }
                out.push(d);
            }
            "multi_compile_fwdbase_fullshadows" => {
                // Unity 6000.0.71f1 ignores trailing options on `multi_compile_fwdbase_fullshadows`
                // and declares the full forward-base keyword set.
                out.push(light(&FWDBASE));
            }
            "multi_compile_fwdadd" => out.push(light(&FWDADD)),
            "multi_compile_fwdadd_fullshadows" => {
                let mut d = light(&FWDADD);
                d.keywords.extend(FULLSHADOWS.iter().map(|k| k.to_string()));
                out.push(d);
            }
            "multi_compile_lightpass" => {
                bail!("multi_compile_lightpass keyword order is not measured")
            }
            "multi_compile_shadowcaster" => out.push(light(&SHADOWCASTER)),
            "multi_compile_shadowcollector" => out.push(light(&SHADOWCOLLECTOR)),
            "multi_compile_prepassfinal" => {
                let mut d = light(&PREPASSFINAL);
                for option in rest {
                    match option.as_str() {
                        "nodirlightmap" => d.keywords.retain(|k| k != "DIRLIGHTMAP_COMBINED"),
                        "noshadowmask" => d.keywords.retain(|k| k != "SHADOWS_SHADOWMASK"),
                        _ => bail!("multi_compile_prepassfinal option `{option}` is not measured"),
                    }
                }
                out.push(d);
            }
            other => {
                let Some((dynamic, suffix)) = other
                    .strip_prefix("multi_compile")
                    .map(|s| (false, s))
                    .or_else(|| other.strip_prefix("shader_feature").map(|s| (false, s)))
                    .or_else(|| other.strip_prefix("dynamic_branch").map(|s| (true, s)))
                else {
                    continue;
                };
                let (local, suffix) = match suffix.strip_prefix("_local") {
                    Some(s) => (true, s),
                    None => (false, suffix),
                };
                let stage = match suffix {
                    "" => Stage::All,
                    "_vertex" => Stage::Vertex,
                    "_fragment" => Stage::Fragment,
                    "_hull" => Stage::Hull,
                    "_domain" => Stage::Domain,
                    "_geometry" => Stage::Geometry,
                    "_raytracing" => Stage::RayTracing,
                    // A built-in set or form these rules do not know: the space is unknown.
                    _ => bail!("`#pragma {other}` is a keyword declaration Unbound cannot list"),
                };
                let keywords: Vec<String> = rest
                    .iter()
                    .filter(|k| placeholders || !k.chars().all(|c| c == '_'))
                    .cloned()
                    .collect();
                if keywords.is_empty() {
                    continue;
                }
                out.push(Declaration {
                    keywords,
                    group: if local { Group::Local } else { Group::Global },
                    stage,
                    dynamic,
                });
            }
        }
    }
    Ok(out)
}

/// Bitmask of shader stages a pass keyword applies to (`ShaderUtil.PassHasKeyword` /
/// `ShaderUtil.GetPassKeywords` stage filtering, matching `UnityEngine.Rendering.ShaderType`).
pub const STAGE_VERTEX: u8 = 1 << 0;
pub const STAGE_FRAGMENT: u8 = 1 << 1;
pub const STAGE_GEOMETRY: u8 = 1 << 2;
pub const STAGE_HULL: u8 = 1 << 3;
pub const STAGE_DOMAIN: u8 = 1 << 4;
pub const STAGE_RAYTRACING: u8 = 1 << 5;
/// Keyword applies to every stage present in the pass (unqualified `#pragma multi_compile` etc.).
pub const STAGE_ALL: u8 = 0x7F;

/// Declared keywords of a pass together with the bitmask of shader stages each keyword applies to.
pub fn pass_stage_keywords(pragmas: &[Pragma]) -> Result<Vec<(String, u8)>> {
    let mut out: Vec<(String, u8)> = Vec::new();
    for d in declarations(pragmas)? {
        let mask = match d.stage {
            Stage::All => STAGE_ALL,
            Stage::Vertex => STAGE_VERTEX,
            Stage::Fragment => STAGE_FRAGMENT,
            Stage::Geometry => STAGE_GEOMETRY,
            Stage::Hull => STAGE_HULL,
            Stage::Domain => STAGE_DOMAIN,
            Stage::RayTracing => STAGE_RAYTRACING,
        };
        for kw in d.keywords {
            if let Some(existing) = out.iter_mut().find(|(n, _)| *n == kw) {
                existing.1 |= mask;
            } else {
                out.push((kw, mask));
            }
        }
    }
    Ok(out)
}

/// A pass's keyword choices for variant validation. Explicit declarations retain their
/// placeholders, which the variant constructor treats as choices even though keywordSpace
/// omits them. Light-pass shorthand lists describe keyword membership, not exclusive choices:
/// e.g. DIRECTIONAL and LIGHTMAP_ON can coexist in a forward-base variant.
pub fn variant_sets(pragmas: &[Pragma]) -> Result<Vec<Vec<String>>> {
    let skipped: Vec<&String> = skipped_keywords(pragmas).collect();
    let mut sets = Vec::new();
    for mut d in declared(pragmas, true)? {
        d.keywords.retain(|k| !skipped.contains(&k));
        match d.group {
            Group::Global | Group::Local | Group::Builtin => sets.push(d.keywords),
            Group::LightPass => {
                sets.extend(d.keywords.into_iter().map(|k| vec![k]));
            }
        }
    }
    Ok(sets)
}

/// A keyword space being built: keywords in order, each once (its first declaration's kind).
#[derive(Debug, Clone, Default)]
pub struct Space {
    pub keywords: Vec<Declared>,
}

impl Space {
    /// A shader's space before its passes: the stereo keywords (global, not dynamic).
    pub fn shader() -> Space {
        let mut space = Space::default();
        for k in STEREO {
            space.add(k, false, false);
        }
        space
    }

    fn add(&mut self, name: &str, local: bool, dynamic: bool) {
        if !self.keywords.iter().any(|k| k.name == name) {
            self.keywords.push(Declared {
                name: name.to_string(),
                local,
                dynamic,
            });
        }
    }

    fn add_declarations(&mut self, declarations: &[Declaration]) {
        for (i, stage) in STAGES.iter().enumerate() {
            let mut list: Vec<&Declaration> =
                declarations.iter().filter(|d| d.stage == *stage).collect();
            if i == 0 {
                list.extend(declarations.iter().filter(|d| d.stage == Stage::All));
            }
            // Stable: source order within each group.
            list.sort_by_key(|d| d.group);
            for d in list {
                for k in &d.keywords {
                    self.add(k, d.group == Group::Local, d.dynamic);
                }
            }
        }
    }

    /// A pass's program, by its `#pragma` lines.
    pub fn add_program(&mut self, pragmas: &[Pragma]) -> Result<()> {
        let declarations = declarations(pragmas)?;
        self.add_declarations(&declarations);
        Ok(())
    }

    /// An unlit fixed-function pass with default (`Global`) Fog Mode.
    pub fn add_fixed_function(&mut self) {
        self.add_fixed_function_with_fog(crate::fixed::FixedFogMode::Global);
    }

    /// An unlit fixed-function pass with the given `Fog { Mode ... }` (matches the Unity
    /// 6000.0.71f1 Editor, `tests/projects/fixedfunctionfog`: `Global` declares `FOG_LINEAR`,
    /// `FOG_EXP`, `FOG_EXP2`; explicit `Off`, `Linear`, `Exp`, `Exp2` declare no fog keywords).
    pub fn add_fixed_function_with_fog(&mut self, fog_mode: crate::fixed::FixedFogMode) {
        if fog_mode == crate::fixed::FixedFogMode::Global {
            self.add_declarations(&[set(&FOG, Group::Builtin)]);
        }
    }

    /// The passes Unity generates for a surface shader ([`surface_passes`]): each has the
    /// program's own declarations and those of its kind of pass.
    pub fn add_surface(&mut self, pragmas: &[Pragma], options: &[String]) -> Result<()> {
        self.add_surface_with_deferred(pragmas, options, true)
    }

    /// Like [`Space::add_surface`], passing whether the lighting model supports Deferred shading
    /// (built-in models or a custom `Lighting<Model>_Deferred` function; otherwise Unity omits the
    /// Deferred pass and its `UNITY_HDR_ON` keyword).
    pub fn add_surface_with_deferred(
        &mut self,
        pragmas: &[Pragma],
        options: &[String],
        deferred_lighting: bool,
    ) -> Result<()> {
        if let Some(option) = options.iter().find(|o| !is_measured_surface_option(o)) {
            bail!("surface shader option `{option}` is not measured");
        }
        let own = declarations(pragmas)?;
        let has = |w: &str| options.iter().any(|o| o == w);
        // `alpha:fade`, `alpha:blend`, and `noshadow` disable shadow reception on both forward
        // passes (matches the Unity 6000.0.71f1 Editor, tests/projects/surfaceshaderoptions).
        let no_shadow = has("alpha:fade") || has("alpha:blend") || has("noshadow");
        let no_lightmap = has("nolightmap");
        let no_dyn_lightmap = has("nodynlightmap") || no_lightmap;
        let no_dir_lightmap = has("nodirlightmap") || no_lightmap;
        let no_shadowmask = no_shadow || no_lightmap || has("noshadowmask");
        let builtins = |instancing: bool, fog: bool| {
            let mut d = Vec::new();
            if instancing && !has("noinstancing") {
                d.push(set(&["INSTANCING_ON"], Group::Builtin));
            }
            if fog && !has("nofog") {
                d.push(set(&FOG, Group::Builtin));
            }
            d
        };
        for pass in surface_passes_for_model(options, deferred_lighting) {
            let mut list = own.clone();
            match pass.light_mode {
                "ForwardBase" => {
                    list.extend(builtins(true, true));
                    let mut d = set(&FWDBASE, Group::LightPass);
                    if no_shadow {
                        d.keywords.retain(|k| k != "SHADOWS_SCREEN");
                    }
                    if no_shadowmask {
                        d.keywords.retain(|k| k != "SHADOWS_SHADOWMASK");
                    }
                    if no_dyn_lightmap {
                        d.keywords.retain(|k| k != "DYNAMICLIGHTMAP_ON");
                    }
                    if no_dir_lightmap {
                        d.keywords.retain(|k| k != "DIRLIGHTMAP_COMBINED");
                    }
                    if no_lightmap {
                        d.keywords.retain(|k| k != "LIGHTMAP_ON");
                        if no_shadow {
                            d.keywords.retain(|k| k != "LIGHTMAP_SHADOW_MIXING");
                        } else {
                            move_keyword_after(
                                &mut d.keywords,
                                "LIGHTMAP_SHADOW_MIXING",
                                "SHADOWS_SCREEN",
                            );
                        }
                    }
                    if has("novertexlights") {
                        d.keywords.retain(|k| k != "VERTEXLIGHT_ON");
                    }
                    list.push(d);
                }
                "ForwardAdd" => {
                    list.extend(builtins(false, true));
                    let mut d = set(&FWDADD, Group::LightPass);
                    if has("fullforwardshadows") && !no_shadow {
                        d.keywords.extend(FULLSHADOWS.iter().map(|k| k.to_string()));
                    }
                    list.push(d);
                }
                "Deferred" => {
                    list.extend(builtins(true, false));
                    let mut d = set(&PREPASSFINAL, Group::LightPass);
                    if no_shadowmask {
                        d.keywords.retain(|k| k != "SHADOWS_SHADOWMASK");
                    }
                    if no_dyn_lightmap {
                        d.keywords.retain(|k| k != "DYNAMICLIGHTMAP_ON");
                    }
                    if no_dir_lightmap {
                        d.keywords.retain(|k| k != "DIRLIGHTMAP_COMBINED");
                    }
                    if no_lightmap {
                        d.keywords.retain(|k| k != "LIGHTMAP_ON");
                    }
                    list.push(d);
                }
                "Meta" => list.push(set(&["EDITOR_VISUALIZATION"], Group::Global)),
                "ShadowCaster" => {
                    list.extend(builtins(true, false));
                    list.push(set(&SHADOWCASTER, Group::LightPass));
                }
                _ => {}
            }
            self.add_declarations(&list);
        }
        Ok(())
    }
}

/// Moves `moved` to immediately after `anchor` when both are present in `keywords` (e.g.
/// `LIGHTMAP_SHADOW_MIXING` moves after `SHADOWS_SCREEN` when `nolightmap` omits `LIGHTMAP_ON`,
/// matching the Unity 6000.0.71f1 Editor, `tests/projects/surfaceshaderoptions`).
fn move_keyword_after(keywords: &mut Vec<String>, moved: &str, anchor: &str) {
    let Some(from) = keywords.iter().position(|k| k == moved) else {
        return;
    };
    if !keywords.iter().any(|k| k == anchor) {
        return;
    }
    let item = keywords.remove(from);
    if let Some(after) = keywords.iter().position(|k| k == anchor) {
        keywords.insert(after + 1, item);
    } else {
        keywords.push(item);
    }
}

/// Whether `#pragma surface` option `option` has its `keywordSpace` measured against Unity
/// 6000.0.71f1 (`tests/projects/surfaceshaderoptions`).
pub fn is_measured_surface_option(option: &str) -> bool {
    matches!(
        option,
        "nofog"
            | "fullforwardshadows"
            | "nodirlightmap"
            | "nolightmap"
            | "nodynlightmap"
            | "alpha:fade"
            | "alpha:blend"
            | "noforwardadd"
            | "keepalpha"
            | "addshadow"
            | "novertexlights"
            | "halfasview"
            | "interpolateview"
            | "exclude_path:deferred"
            | "exclude_path:prepass"
            | "noshadow"
            | "noshadowmask"
            | "nometa"
            | "nolppv"
            | "noambient"
            | "noinstancing"
    ) || option
        .strip_prefix("alphatest:")
        .is_some_and(|v| !v.is_empty())
        || option
            .strip_prefix("vertex:")
            .is_some_and(|v| !v.is_empty())
}

/// A pass Unity generates for a surface shader.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SurfacePass {
    pub name: &'static str,
    pub light_mode: &'static str,
}

/// Built-in Unity lighting models that define a `Lighting<Model>_Deferred` function in
/// `Lighting.cginc` / `UnityPBSLighting.cginc`.
pub fn is_builtin_deferred_lighting_model(model: &str) -> bool {
    matches!(
        model,
        "Lambert" | "BlinnPhong" | "Standard" | "StandardSpecular"
    )
}

/// Whether `code` mentions `Lighting<model>_Deferred` as a whole identifier outside `//` and
/// `/* ... */` comments (or `model` is a built-in deferred lighting model).
pub fn source_has_deferred_lighting(code: &str, model: &str) -> bool {
    if is_builtin_deferred_lighting_model(model) {
        return true;
    }
    if model.is_empty() {
        return false;
    }
    let needle = format!("Lighting{model}_Deferred");
    let nb = needle.as_bytes();
    let bytes = code.as_bytes();
    let is_id = |b: u8| b.is_ascii_alphanumeric() || b == b'_';
    let mut i = 0;
    while i < bytes.len() {
        match bytes[i] {
            b'/' if bytes.get(i + 1) == Some(&b'/') => {
                i += 2;
                while i < bytes.len() && bytes[i] != b'\n' {
                    i += 1;
                }
            }
            b'/' if bytes.get(i + 1) == Some(&b'*') => {
                i += 2;
                while i + 1 < bytes.len() && !(bytes[i] == b'*' && bytes[i + 1] == b'/') {
                    i += 1;
                }
                i = (i + 2).min(bytes.len());
            }
            b if is_id(b) => {
                let start = i;
                while i < bytes.len() && is_id(bytes[i]) {
                    i += 1;
                }
                if &bytes[start..i] == nb {
                    return true;
                }
            }
            _ => i += 1,
        }
    }
    false
}

/// The passes Unity generates for a surface shader with these `#pragma surface` options (the
/// words after the surface function and lighting model): forward base, forward add (not with
/// `noforwardadd`), deferred (when the lighting model supports deferred shading, not for blended
/// or decal surfaces, nor with `exclude_path:deferred`; `keepalpha` alone still generates
/// Deferred), a shadow caster with `addshadow`, then meta (not with `nometa` or `nolightmap`).
pub fn surface_passes(options: &[String]) -> Vec<SurfacePass> {
    surface_passes_for_model(options, true)
}

/// Like [`surface_passes`], taking whether the surface shader's lighting model supports Deferred
/// shading (`Lighting<Model>_Deferred`).
pub fn surface_passes_for_model(options: &[String], deferred_lighting: bool) -> Vec<SurfacePass> {
    let has = |w: &str| options.iter().any(|o| o == w);
    let blended = options
        .iter()
        .any(|o| o == "alpha" || o.starts_with("alpha:") || o.starts_with("decal:"));
    let mut passes = Vec::new();
    if !has("exclude_path:forward") {
        passes.push(SurfacePass {
            name: "FORWARD",
            light_mode: "ForwardBase",
        });
        if !has("noforwardadd") {
            passes.push(SurfacePass {
                name: "FORWARD",
                light_mode: "ForwardAdd",
            });
        }
    }
    if deferred_lighting && !blended && !has("exclude_path:deferred") {
        passes.push(SurfacePass {
            name: "DEFERRED",
            light_mode: "Deferred",
        });
    }
    if has("addshadow") {
        passes.push(SurfacePass {
            name: "ShadowCaster",
            light_mode: "ShadowCaster",
        });
    }
    if !has("nometa") && !has("nolightmap") {
        passes.push(SurfacePass {
            name: "Meta",
            light_mode: "Meta",
        });
    }
    passes
}

/// A compute shader's space: its local declarations, then its global ones.
pub fn compute_space(pragmas: &[Pragma]) -> Result<Vec<Declared>> {
    let declared = declarations(pragmas)?;
    if let Some(set) = declared.iter().find(|d| d.group == Group::LightPass) {
        bail!(
            "a light pass keyword set ({}) in a compute shader is a declaration Unbound cannot list",
            set.keywords.join(" ")
        );
    }
    let mut space = Space::default();
    for local in [true, false] {
        for d in declared
            .iter()
            .filter(|d| (d.group == Group::Local) == local)
        {
            for k in &d.keywords {
                space.add(k, local, d.dynamic);
            }
        }
    }
    Ok(space.keywords)
}

#[cfg(test)]
#[path = "keywords_tests.rs"]
mod tests;
