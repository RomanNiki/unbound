//! How a material draws: the forward passes of its shader (the project's, else Unity's built-in
//! one, compiled from Unity's sources), each with its program and its render state under the
//! material's properties. A shader that is missing, or has no SubShader the built-in render
//! pipeline runs and no fallback that has one, draws with Unity's error shader.
pub use crate::material_props::{Material, PropName, PropertyIndex, PropertyValue};
use crate::shaderlab::{PassInfo, PropertyDefault, ShaderIndex, ShaderLab, Value};
use std::{
    collections::HashSet,
    path::{Path, PathBuf},
    sync::Arc,
};

/// Unity's error shader, used when the built-in sources (which hold the real one) are missing.
const ERROR_SHADER: &str = r#"Shader "Hidden/InternalErrorShader" {
SubShader {
    Pass {
        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        #include "UnityCG.cginc"
        float4 vert(float4 vertex : POSITION) : SV_POSITION { return UnityObjectToClipPos(vertex); }
        fixed4 frag() : SV_Target { return fixed4(1, 0, 1, 1); }
        ENDCG
    }
}}"#;

pub const ERROR_SHADER_NAME: &str = "Hidden/InternalErrorShader";

/// Unity's enums as stored in materials: `BlendMode`, `BlendOp`, `CompareFunction`, `CullMode`,
/// `StencilOp`, `ColorWriteMask` bits.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct StencilState {
    /// Front faces' compare and operations.
    pub comp: u8,
    pub pass: u8,
    pub fail: u8,
    pub zfail: u8,
    pub read_mask: u8,
    pub write_mask: u8,
    /// Back faces' `[comp, pass, fail, zfail]`.
    pub back: [u8; 4],
}

/// A render target's own blending and write mask (`Blend N ...`, `ColorMask mask N`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct TargetState {
    pub blend: Option<[u8; 4]>,
    pub color_mask: u8,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct RenderState {
    /// `[src, dst, src_alpha, dst_alpha]` (`BlendMode`); `None` = Blend Off.
    pub blend: Option<[u8; 4]>,
    pub blend_op: [u8; 2],
    pub zwrite: bool,
    pub ztest: u8,
    /// The depth test is `unity_GUIZTestMode`, which Unity sets per canvas: Always for
    /// screen-space overlay canvases, LessEqual otherwise.
    pub gui_ztest: bool,
    pub cull: u8,
    pub color_mask: u8,
    /// Each render target's states where a pass gives any target its own (None: every target
    /// has `blend` and `color_mask`).
    pub targets: Option<[TargetState; crate::shaderlab::MAX_TARGETS]>,
    pub stencil: Option<StencilState>,
    /// `Offset factor, units`, as integers (factor is rounded; units are what Unity's are).
    pub offset: [i32; 2],
    /// `AlphaToMask On`: the alpha output is the sample coverage (under MSAA).
    pub alpha_to_mask: bool,
    /// `ZClip` (on by default); off clamps depth instead of clipping at the near and far planes.
    pub zclip: bool,
    /// `Conservative True|False` (off by default); overestimates rasterization coverage.
    pub conservative: bool,
    /// Triangles drawn as their edges (`GL.wireframe`, set per draw by the camera's state).
    pub wireframe: bool,
    /// Triangles drawn as points at their vertices (`commands::camera::POINT_MODE`).
    pub point_mode: bool,
    /// The faces as drawn are the other way round (a mirrored matrix the draw corrects, inverted
    /// culling, a target stored the other way up; set per draw): the pipeline's front faces wind
    /// the other way, which turns the culled faces, the stencil's face states and the program's
    /// front-facing input together, as Unity's do (tests/projects/samplerstates `StencilFaces`,
    /// `RendererFaces`, `FrontFaces`).
    pub faces_turned: bool,
}

impl Default for RenderState {
    fn default() -> Self {
        RenderState {
            blend: None,
            blend_op: [0, 0],
            zwrite: true,
            ztest: 4,
            gui_ztest: false,
            cull: 2,
            color_mask: 15,
            targets: None,
            stencil: None,
            offset: [0, 0],
            alpha_to_mask: false,
            zclip: true,
            conservative: false,
            wireframe: false,
            point_mode: false,
            faces_turned: false,
        }
    }
}

/// One pass a material draws.
#[derive(Debug, Clone)]
pub struct ResolvedPass {
    pub program: crate::Program,
    /// Precomputed 128-bit BLAKE3 hash of `program` so async lookups avoid cloning/hashing HLSL.
    pub program_hash: [u8; 16],
    pub state: RenderState,
    pub stencil_ref: u32,
    /// A `GrabPass`: the texture it copies the target into (it draws nothing).
    pub grab: Option<String>,
}

#[derive(Debug, Clone)]
pub struct ResolvedMaterial {
    /// The shader drawn (the error shader's name when it stands in).
    pub shader: String,
    pub lab: Arc<ShaderLab>,
    pub material: Material,
    /// The passes the built-in forward renderer draws.
    pub passes: Vec<ResolvedPass>,
    /// Every pass of the SubShader by index (`Material.SetPass`, `Graphics.Blit`, command
    /// buffers): `Err` says why one cannot draw.
    pub all: Vec<Result<ResolvedPass, String>>,
    /// First device-supported SubShader (its `ShaderLab` and passes) when no SubShader matched
    /// the active render pipeline or maximum LOD. Explicit-pass draws (`CommandBuffer.DrawMesh`,
    /// `Graphics.Blit`, `Material.SetPass`) draw from this SubShader (with its own declared
    /// property defaults) while camera/SRP render-path draws keep `passes` and `all` unchanged
    /// (matches the Unity 6000.0.71f1 Editor, tests/projects/shadersubselection and
    /// tests/projects/graphicsgaps).
    pub explicit_all: Option<(Arc<ShaderLab>, Vec<Result<ResolvedPass, String>>)>,
}

impl ResolvedMaterial {
    /// Updates `self` in place for a new [`Material`] snapshot sharing the exact same shader
    /// selection string (`self.material.shader == material.shader`). Reuses `lab` and every
    /// pass's HLSL [`crate::Program`] without cloning, recomputing only dynamic
    /// ShaderLab render states. Returns `(keywords_same, state_same, textures_same)`.
    pub fn update_same_shader_in_place(&mut self, material: Material) -> (bool, bool, bool) {
        let keywords_same = self.material.keywords == material.keywords;
        let textures_same = {
            let mut old_tex = self
                .material
                .properties
                .iter()
                .filter(|(_, v)| matches!(v, PropertyValue::Texture { .. }));
            let mut new_tex = material
                .properties
                .iter()
                .filter(|(_, v)| matches!(v, PropertyValue::Texture { .. }));
            let mut same = true;
            loop {
                match (old_tex.next(), new_tex.next()) {
                    (None, None) => break,
                    (
                        Some((k1, PropertyValue::Texture { handle: h1, .. })),
                        Some((k2, PropertyValue::Texture { handle: h2, .. })),
                    ) if k1 == k2 && h1 == h2 => {}
                    _ => {
                        same = false;
                        break;
                    }
                }
            }
            same
        };
        let mut state_same = true;
        {
            let props = Props {
                material: &material,
                lab: &self.lab,
            };
            for (pass_info, resolved) in self.lab.passes.iter().zip(&mut self.all) {
                if let Ok(rp) = resolved
                    && rp.grab.is_none()
                {
                    let (state, stencil_ref) = render_state(&props, pass_info);
                    if rp.state != state || rp.stencil_ref != stencil_ref {
                        state_same = false;
                        rp.state = state;
                        rp.stencil_ref = stencil_ref;
                    }
                }
            }
            let mut fwd = self.passes.iter_mut();
            for index in self.lab.forward_passes() {
                if let Ok(src) = &self.all[index]
                    && let Some(dst) = fwd.next()
                {
                    dst.state = src.state;
                    dst.stencil_ref = src.stencil_ref;
                }
            }
        }
        if let Some((explicit_lab, explicit_passes)) = &mut self.explicit_all {
            let props = Props {
                material: &material,
                lab: explicit_lab,
            };
            for (pass_info, resolved) in explicit_lab.passes.iter().zip(explicit_passes.iter_mut())
            {
                if let Ok(rp) = resolved
                    && rp.grab.is_none()
                {
                    let (state, stencil_ref) = render_state(&props, pass_info);
                    if rp.state != state || rp.stencil_ref != stencil_ref {
                        state_same = false;
                        rp.state = state;
                        rp.stencil_ref = stencil_ref;
                    }
                }
            }
        }
        self.material = material;
        (keywords_same, state_same, textures_same)
    }

    /// A texture property's texture handle (0: none) and default texture name, without allocating.
    pub fn texture_ref(&self, name: &str) -> (u64, &str) {
        let handle = match self.material.get_texture(name) {
            Some(PropertyValue::Texture { handle, .. }) => *handle,
            _ => 0,
        };
        let prop = self.lab.property(name).or_else(|| {
            self.explicit_all
                .as_ref()
                .and_then(|(lab, _)| lab.property(name))
        });
        // Declared empty texture defaults use gray; a sampler without a ShaderLab property has
        // a distinct neutral placeholder (resources defaults.texels, builtinrp events probes).
        let default = match prop {
            Some(PropertyDefault::Texture(t)) if !t.is_empty() => t.as_str(),
            Some(PropertyDefault::Texture(_)) => "gray",
            // Built-in BRDF3 specular lookup texture referenced by UnityStandardBRDF.cginc.
            _ if name == "unity_NHxRoughness" => "unity_NHxRoughness",
            _ => "unbound-unassigned",
        };
        (handle, default)
    }

    /// A texture property's texture handle (0: none) and default texture name.
    pub fn texture(&self, name: &str) -> (u64, String) {
        let (handle, default) = self.texture_ref(name);
        (handle, default.to_string())
    }

    /// Whether the shader's Properties block declares `name`: a declared texture reads the
    /// material's texture or its default, and only an undeclared one a global texture
    /// (Shader.SetGlobalTexture; tests/projects/postprocessv2 `global.*`).
    pub fn declares(&self, name: &str) -> bool {
        self.lab.property(name).is_some()
            || self
                .explicit_all
                .as_ref()
                .is_some_and(|(lab, _)| lab.property(name).is_some())
    }
}

/// Resolves materials; logs once per shader that cannot draw as written.
pub struct Resolver {
    pub index: ShaderIndex,
    logged: HashSet<String>,
}

impl Resolver {
    pub fn new(index: ShaderIndex) -> Resolver {
        Resolver {
            index,
            logged: HashSet::new(),
        }
    }

    fn log_once(&mut self, key: String, message: impl FnOnce() -> String) {
        if self.logged.insert(key) {
            tracing::warn!("{}", message());
        }
    }

    /// The shader that draws `name`: itself, else the first in its fallback chain with a
    /// SubShader the active render pipeline runs. On Unity 6000.0 (`measured_selection`), a
    /// Fallback shader whose own SubShaders and fallback chain are all device-excluded contributes
    /// the untagged LOD 0 error shader, which matches when no replacement tag is active and the
    /// LOD limit is non-negative (matching tests/projects/shadersubselection `excluded.PipeDeadFall.*`).
    fn shader(&mut self, name: &str) -> Option<ShaderLab> {
        // A maximum LOD carries over to the fallbacks; a replacement tag does not fall back.
        let selection = crate::shaderlab::Selection::parse(name).1;
        let suffix = selection.fallback_suffix();
        let measured = self.index.measured_selection();
        let mut current = name.to_string();
        let mut fallback_dead = false;
        for step in 0..8 {
            let Some(lab) = self.index.get(&current).cloned() else {
                break;
            };
            if lab.has_subshader {
                return Some(lab);
            }
            if step > 0 {
                if lab.subshaders.iter().any(|s| !s.unsupported) {
                    fallback_dead = false;
                } else if !lab.subshaders.is_empty() {
                    fallback_dead = true;
                }
            }
            let Some(fallback) = &lab.fallback else {
                break;
            };
            let Some(suf) = suffix.as_deref() else {
                break;
            };
            current = format!("{fallback}{suf}");
        }
        if measured
            && fallback_dead
            && selection.tag.is_none()
            && selection.max_lod.is_none_or(|max| max >= 0)
        {
            return Some(self.error_shader());
        }
        None
    }

    /// The first device-supported SubShader of `name` (or its fallback chain), ignoring render
    /// pipeline and maximum LOD. Returns `None` when the shader is unknown or no SubShader in its
    /// fallback chain runs on this device.
    fn first_supported_subshader(&mut self, name: &str) -> Option<ShaderLab> {
        let mut current = crate::shaderlab::Selection::parse(name).0.to_string();
        for _ in 0..8 {
            if let Some(lab) = self.index.first_supported_subshader(&current) {
                return Some(lab);
            }
            let lab = self.index.get(&current)?.clone();
            current = lab.fallback?;
        }
        None
    }

    /// The active render pipeline's tag; true when it changed (materials must be resolved again).
    pub fn set_pipeline(&mut self, tag: &str) -> bool {
        self.index.set_pipeline(tag)
    }

    /// Rescans shader roots and clears cached parsed ShaderLab state and one-shot missing-shader
    /// warnings so shaders added or edited during a live session resolve immediately.
    pub fn reload_shaders(&mut self) {
        self.index.reload();
        self.logged.clear();
    }

    /// The SubShader a shader draws with under the active pipeline (after its fallbacks; the
    /// error shader's when none), as JSON: `{ shader, found, known, tags, passes: [{ name, tags,
    /// lighting }], has_grab_pass, uses_sprite_color }`. `known`: the renderer has the shader's
    /// source, whatever it draws now.
    pub fn describe(&mut self, name: &str) -> String {
        self.describe_with_deps(name).0
    }

    /// Like [`Self::describe`], also returning any `#include`d files inspected on disk so callers
    /// caching the JSON response can track them as cache dependencies.
    pub fn describe_with_deps(&mut self, name: &str) -> (String, Vec<PathBuf>) {
        let known = self.index.get(name).is_some();
        let measured = self.index.measured_selection();
        let (found, lab) = match self.shader(name) {
            Some(lab) => (true, lab),
            None => (false, self.error_shader()),
        };
        let passes: Vec<serde_json::Value> = lab
            .passes
            .iter()
            .map(|p| {
                serde_json::json!({
                    "name": p.name,
                    "tags": p.states.tags,
                    "lighting": p.states.fixed.lighting.unwrap_or(false),
                    "supported": !p.unsupported_surface_pass(),
                    "query_tags": crate::shader_tags::canonical_tags_for_rules(
                        p.own_tags.iter(),
                        measured,
                    )
                    .into_iter().collect::<std::collections::HashMap<_, _>>(),
                })
            })
            .collect();
        let has_grab_pass = lab.passes.iter().any(|p| p.grab.is_some());
        let mut extra_deps = Vec::new();
        let roots = self.index.roots();
        let mut seen_includes = HashSet::new();
        let uses_sprite_color = lab.passes.iter().any(|p| {
            p.program.as_ref().is_some_and(|pr| {
                program_uses_sprite_color(
                    &pr.code,
                    &pr.file,
                    roots,
                    &mut seen_includes,
                    &mut extra_deps,
                    0,
                )
            })
        });
        let json = serde_json::json!({
            "shader": lab.name,
            "found": found,
            "known": known,
            "tags": lab.tags,
            "passes": passes,
            "dependencies": lab.dependencies.iter().cloned().collect::<std::collections::HashMap<_, _>>(),
            "gamma": lab.gamma,
            "colors": lab.colors,
            "fallback": lab.fallback,
            "has_grab_pass": has_grab_pass,
            "uses_sprite_color": uses_sprite_color,
        })
        .to_string();
        (json, extra_deps)
    }

    /// Unity's error shader: the built-in one, else the restatement above.
    pub fn error_shader(&mut self) -> ShaderLab {
        self.index
            .get(ERROR_SHADER_NAME)
            .cloned()
            .unwrap_or_else(|| ShaderLab::parse(ERROR_SHADER).expect("error shader parses"))
    }

    pub fn resolve(&mut self, material: &Material) -> ResolvedMaterial {
        let found = self.shader(&material.shader);
        let pipeline = self.index.pipeline().to_string();
        let (lab, explicit_fallback) = match found {
            Some(lab) => (lab, None),
            None => {
                let known = self.index.get(&material.shader).is_some();
                let key = format!("{}@{pipeline}", material.shader);
                let selection = crate::shaderlab::Selection::parse(&material.shader).1;
                let lod = selection.max_lod;
                self.log_once(key, || {
                    if let (true, Some(lod)) = (known, lod) {
                        format!(
                            "shader `{}` has no SubShader within LOD {lod} (nor does its fallback): its renderers draw nothing",
                            crate::shaderlab::Selection::parse(&material.shader).0
                        )
                    } else if known {
                        let pipeline = match pipeline.as_str() {
                            "" => "the built-in render pipeline".to_string(),
                            tag => format!("the `{tag}` render pipeline"),
                        };
                        format!(
                            "shader `{}` has no SubShader {pipeline} runs (nor does its fallback): drawn with the error shader",
                            material.shader
                        )
                    } else {
                        format!(
                            "shader `{}` is unknown (not in the project nor built in): drawn with the error shader",
                            material.shader
                        )
                    }
                });
                let explicit = if self.index.measured_selection() && selection.tag.is_none() {
                    self.first_supported_subshader(&material.shader)
                } else {
                    None
                };
                (self.error_shader(), explicit)
            }
        };
        let mut resolved = self.resolve_lab(material, lab);
        if let Some(first) = explicit_fallback {
            let explicit_passes = self.resolve_all_passes(material, &first);
            resolved.explicit_all = Some((Arc::new(first), explicit_passes));
        }
        resolved
    }

    /// Resolve all source SubShaders and their fallback chain for global preparation.
    /// A visited set also terminates malformed cyclic fallback chains.
    pub fn warmup_sources(&mut self, material: &Material) -> Result<Vec<ResolvedMaterial>, String> {
        let mut current = material.shader.clone();
        let mut seen = HashSet::new();
        let mut sources = Vec::new();
        while seen.insert(current.clone()) {
            let Some((labs, fallback)) = self.index.warmup_sources(&current) else {
                if current == material.shader {
                    return Err(format!(
                        "shader `{current}` has no readable source for global warm-up"
                    ));
                }
                // Drawing ends a fallback chain at a shader it lacks; so does warm-up.
                let root = material.shader.clone();
                self.log_once(format!("warm-up fallback {root}>{current}"), || {
                    format!(
                        "shader `{root}`: its fallback `{current}` has no readable source; global warm-up stops there"
                    )
                });
                break;
            };
            sources.extend(labs.into_iter().map(|lab| self.resolve_lab(material, lab)));
            let Some(fallback) = fallback else {
                break;
            };
            current = fallback;
        }
        Ok(sources)
    }

    fn resolve_all_passes(
        &self,
        material: &Material,
        lab: &ShaderLab,
    ) -> Vec<Result<ResolvedPass, String>> {
        let props = Props { material, lab };
        lab.passes
            .iter()
            .map(|pass| {
                if let Some(name) = &pass.grab {
                    let program = crate::Program {
                        file: lab.path.clone(),
                        source: String::new(),
                        cg: false,
                        light_mode: None,
                    };
                    let program_hash = program.content_hash();
                    return Ok(ResolvedPass {
                        program,
                        program_hash,
                        state: RenderState::default(),
                        stencil_ref: 0,
                        grab: Some(if name.is_empty() {
                            "_GrabTexture".into()
                        } else {
                            name.clone()
                        }),
                    });
                }
                let program = self.pass_program(lab, pass)?;
                let program_hash = program.content_hash();
                let (state, stencil_ref) = render_state(&props, pass);
                Ok(ResolvedPass {
                    program,
                    program_hash,
                    state,
                    stencil_ref,
                    grab: None,
                })
            })
            .collect()
    }

    fn resolve_lab(&mut self, material: &Material, lab: ShaderLab) -> ResolvedMaterial {
        let all = self.resolve_all_passes(material, &lab);
        let mut passes = Vec::new();
        for index in lab.forward_passes() {
            let pass = &lab.passes[index];
            match &all[index] {
                Ok(resolved) => passes.push(resolved.clone()),
                Err(reason) => self.log_once(format!("{}#{index}", lab.name), || {
                    format!(
                        "shader `{}`: pass {index}{} is not drawn: {reason}",
                        lab.name,
                        if pass.name.is_empty() {
                            String::new()
                        } else {
                            format!(" (`{}`)", pass.name)
                        }
                    )
                }),
            }
        }
        ResolvedMaterial {
            shader: lab.name.clone(),
            lab: Arc::new(lab),
            material: material.clone(),
            passes,
            all,
            explicit_all: None,
        }
    }

    /// The program a pass draws with: its own, or its fixed-function setup's.
    fn pass_program(&self, lab: &ShaderLab, pass: &PassInfo) -> Result<crate::Program, String> {
        if pass.glsl {
            return Err("GLSLPROGRAM passes are not supported".into());
        }
        if pass.use_pass.is_some() && pass.program.is_none() && pass.states.fixed.stages.is_empty()
        {
            return Err(format!(
                "UsePass \"{}\" names no pass Unbound found",
                pass.use_pass.as_deref().unwrap_or_default()
            ));
        }
        let light_mode = pass.states.tags.get("LightMode").cloned();
        if pass.unsupported_surface_pass() {
            return Err(format!(
                "generated surface {} pass is not supported",
                light_mode.as_deref().unwrap_or("unknown")
            ));
        }
        Ok(match &pass.program {
            Some(p) => crate::Program {
                file: p.file.clone(),
                source: p.code.clone(),
                cg: p.cg,
                light_mode: if p.surface {
                    light_mode.or_else(|| Some("ForwardBase".into()))
                } else {
                    light_mode
                },
            },
            None => crate::Program {
                file: lab.path.clone(),
                source: crate::fixed::generate(&pass.states.fixed_function())
                    .map_err(|e| format!("{e:#}"))?,
                cg: true,
                light_mode,
            },
        })
    }
}

struct Props<'a> {
    material: &'a Material,
    lab: &'a ShaderLab,
}

impl Props<'_> {
    fn float(&self, name: &str, default: f32) -> f32 {
        match self.material.get_value(name) {
            Some(PropertyValue::Float(v)) => return *v,
            Some(PropertyValue::Int(v)) => return *v as f32,
            Some(PropertyValue::Vector(v)) => return v[0],
            _ => {}
        }
        match self.lab.property(name) {
            Some(PropertyDefault::Float(v)) => *v,
            Some(PropertyDefault::Vector(v)) => v[0],
            _ => default,
        }
    }

    /// A state value: a literal (resolved by the caller) or a property.
    fn number(&self, value: &Value, default: f32) -> f32 {
        match value {
            Value::Num(n) => *n,
            Value::Prop(p) if p == "unity_GUIZTestMode" => self.float(p, 4.0),
            Value::Prop(p) => self.float(p, default),
            Value::Word(_) => default,
        }
    }
}

fn blend_factor(v: &Value, props: &Props, default: u8) -> u8 {
    match v {
        Value::Word(w) => match w.to_ascii_lowercase().as_str() {
            "zero" => 0,
            "one" => 1,
            "dstcolor" => 2,
            "srccolor" => 3,
            "oneminusdstcolor" => 4,
            "srcalpha" => 5,
            "oneminussrccolor" => 6,
            "dstalpha" => 7,
            "oneminusdstalpha" => 8,
            "srcalphasaturate" => 9,
            "oneminussrcalpha" => 10,
            _ => default,
        },
        other => props.number(other, default as f32) as u8,
    }
}

fn blend_op(v: &Value, props: &Props) -> u8 {
    match v {
        Value::Word(w) => match w.to_ascii_lowercase().as_str() {
            "sub" => 1,
            "revsub" => 2,
            "min" => 3,
            "max" => 4,
            _ => 0,
        },
        other => props.number(other, 0.0) as u8,
    }
}

fn compare(v: &Value, props: &Props, default: u8) -> u8 {
    let n = match v {
        Value::Word(w) => match w.to_ascii_lowercase().as_str() {
            "never" => 1,
            "less" => 2,
            "equal" => 3,
            "lequal" => 4,
            "greater" => 5,
            "notequal" => 6,
            "gequal" => 7,
            "always" | "off" | "disabled" => 8,
            _ => default,
        },
        other => props.number(other, default as f32) as u8,
    };
    // 0 (Disabled) means no test.
    if n == 0 || n > 8 { 8 } else { n }
}

fn stencil_op(v: &Value, props: &Props, default: u8) -> u8 {
    match v {
        Value::Word(w) => match w.to_ascii_lowercase().as_str() {
            "keep" => 0,
            "zero" => 1,
            "replace" => 2,
            "incrsat" => 3,
            "decrsat" => 4,
            "invert" => 5,
            "incrwrap" => 6,
            "decrwrap" => 7,
            _ => default,
        },
        other => (props.number(other, default as f32) as u8).min(7),
    }
}

/// `Blend src dst [, src_alpha dst_alpha]` (None: Off, or One Zero, which is no blending).
fn blend_state(values: &[Value], props: &Props) -> Option<[u8; 4]> {
    let off = matches!(values.first(), Some(Value::Word(w)) if w.eq_ignore_ascii_case("off"))
        || values.len() < 2;
    if off {
        return None;
    }
    let src = blend_factor(&values[0], props, 1);
    let dst = blend_factor(&values[1], props, 0);
    let (src_a, dst_a) = if values.len() >= 4 {
        (
            blend_factor(&values[2], props, 1),
            blend_factor(&values[3], props, 0),
        )
    } else {
        (src, dst)
    };
    (!(src == 1 && dst == 0 && src_a == 1 && dst_a == 0)).then_some([src, dst, src_a, dst_a])
}

/// `ColorMask`: RGBA bits 8, 4, 2, 1 (0: nothing written).
fn color_mask(v: &Value, props: &Props) -> u8 {
    match v {
        Value::Num(n) => *n as u8 & 15,
        Value::Word(w) => w.chars().fold(0, |m, c| {
            m | match c.to_ascii_uppercase() {
                'R' => 8,
                'G' => 4,
                'B' => 2,
                'A' => 1,
                _ => 0,
            }
        }),
        other => props.number(other, 15.0) as u8 & 15,
    }
}

/// A pass's render state and stencil reference under a material's properties.
fn render_state(props: &Props, pass: &PassInfo) -> (RenderState, u32) {
    let s = &pass.states;
    let mut state = RenderState::default();
    if let Some(values) = &s.blend {
        state.blend = blend_state(values, props);
    }
    if let Some(ops) = &s.blend_op {
        let color = ops.first().map(|v| blend_op(v, props)).unwrap_or(0);
        let alpha = ops.get(1).map(|v| blend_op(v, props)).unwrap_or(color);
        state.blend_op = [color, alpha];
    }
    if let Some(v) = &s.zwrite {
        state.zwrite = match v {
            Value::Word(w) => w.eq_ignore_ascii_case("on"),
            other => props.number(other, 1.0) != 0.0,
        };
    }
    if let Some(v) = &s.ztest {
        state.ztest = compare(v, props, 4);
        state.gui_ztest = matches!(v, Value::Prop(p) if p == "unity_GUIZTestMode");
    }
    if let Some(v) = &s.cull {
        state.cull = match v {
            // ShaderLab words are case-insensitive (`Cull off`).
            Value::Word(w) => match w.to_ascii_lowercase().as_str() {
                "off" => 0,
                "front" => 1,
                _ => 2,
            },
            other => (props.number(other, 2.0) as u8).min(2),
        };
    }
    if let Some(v) = &s.color_mask {
        state.color_mask = color_mask(v, props);
    }
    // Targets with their own states keep the pass's for the rest; a target's own state wins
    // over the unindexed one whatever their order (unmeasured).
    if s.target_blends.iter().any(Option::is_some)
        || s.target_color_masks.iter().any(Option::is_some)
    {
        let mut targets = [TargetState {
            blend: state.blend,
            color_mask: state.color_mask,
        }; crate::shaderlab::MAX_TARGETS];
        for (target, (blend, mask)) in targets
            .iter_mut()
            .zip(s.target_blends.iter().zip(&s.target_color_masks))
        {
            if let Some(values) = blend {
                target.blend = blend_state(values, props);
            }
            if let Some(v) = mask {
                target.color_mask = color_mask(v, props);
            }
        }
        state.targets = Some(targets);
    }
    if let Some([factor, units]) = &s.offset {
        state.offset = [
            props.number(factor, 0.0).round() as i32,
            props.number(units, 0.0).round() as i32,
        ];
    }
    let switch = |v: &Value, default: bool| match v {
        Value::Word(w) => {
            w.eq_ignore_ascii_case("on") || w.eq_ignore_ascii_case("true") || w == "1"
        }
        other => props.number(other, if default { 1.0 } else { 0.0 }) != 0.0,
    };
    if let Some(v) = &s.alpha_to_mask {
        state.alpha_to_mask = switch(v, false);
    }
    if let Some(v) = &s.zclip {
        state.zclip = switch(v, true);
    }
    if let Some(v) = &s.conservative {
        state.conservative = switch(v, false);
    }
    let mut stencil_ref = 0;
    if let Some(st) = &s.stencil {
        let mask = |v: &Option<Value>| {
            v.as_ref()
                .map(|v| props.number(v, 255.0) as u32 as u8)
                .unwrap_or(255)
        };
        // A face's own setting, else both faces' (Always, Keep by default); the face's own wins
        // whatever their order (unmeasured).
        let both = [&st.comp, &st.pass, &st.fail, &st.zfail];
        let face = |own: &[Option<Value>; 4]| -> [u8; 4] {
            std::array::from_fn(|i| match own[i].as_ref().or(both[i].as_ref()) {
                Some(v) if i == 0 => compare(v, props, 8),
                Some(v) => stencil_op(v, props, 0),
                None if i == 0 => 8,
                None => 0,
            })
        };
        let [comp, pass, fail, zfail] = face(&st.front);
        let stencil = StencilState {
            comp,
            pass,
            fail,
            zfail,
            read_mask: mask(&st.read_mask),
            write_mask: mask(&st.write_mask),
            back: face(&st.back),
        };
        // Always/Keep everywhere, on both faces, is no stencil test.
        let idle = |f: [u8; 4]| f == [8, 0, 0, 0];
        if !(idle([comp, pass, fail, zfail]) && idle(stencil.back)) {
            state.stencil = Some(stencil);
        }
        stencil_ref = st
            .reference
            .as_ref()
            .map(|v| props.number(v, 0.0) as u32 & 0xff)
            .unwrap_or(0);
    }
    (state, stencil_ref)
}

/// Built-in RP Unity `CGIncludes` files known never to declare `unity_SpriteColor`.
fn is_builtin_rp_cginclude_without_sprite_color(inc: &str) -> bool {
    let name = inc.rsplit(['/', '\\']).next().unwrap_or(inc);
    matches!(
        name,
        "UnityCG.cginc"
            | "UnityCG.glslinc"
            | "UnitySprites.cginc"
            | "UnityUI.cginc"
            | "HLSLSupport.cginc"
            | "UnityShaderVariables.cginc"
            | "UnityShaderUtilities.cginc"
            | "UnityInstancing.cginc"
            | "Lighting.cginc"
            | "AutoLight.cginc"
            | "UnityLightingCommon.cginc"
            | "UnityGlobalIllumination.cginc"
            | "UnityShadowLibrary.cginc"
            | "UnityPBSLighting.cginc"
            | "UnityImageBasedLighting.cginc"
            | "UnityStandardCore.cginc"
            | "UnityStandardCoreForward.cginc"
            | "UnityStandardCoreForwardSimple.cginc"
            | "UnityStandardInput.cginc"
            | "UnityStandardUtils.cginc"
            | "UnityStandardBRDF.cginc"
            | "UnityStandardConfig.cginc"
            | "UnityStandardShadow.cginc"
            | "UnityGBuffer.cginc"
            | "UnityMetaPass.cginc"
            | "UnityDeprecated.cginc"
            | "TerrainEngine.cginc"
            | "TerrainSplatmapCommon.cginc"
            | "UnityBuiltin2xTreeLibrary.cginc"
            | "UnityBuiltin3xTreeLibrary.cginc"
    )
}

fn resolve_include_for_scan(inc: &str, cur_file: &Path, roots: &[PathBuf]) -> Option<PathBuf> {
    use crate::preprocess::{
        is_absolute_include_path, lexical_normalize, normalize_contained_relative, path_within_root,
    };
    let rel = inc.replace('\\', "/");
    if rel.is_empty() || is_absolute_include_path(&rel) {
        return None;
    }
    if let Some(dir) = cur_file.parent()
        && !dir.as_os_str().is_empty()
    {
        let norm_dir = lexical_normalize(dir);
        let candidate = lexical_normalize(&norm_dir.join(&rel));
        let enclosing = roots.iter().find_map(|root| {
            let norm_root = lexical_normalize(root);
            if norm_dir == norm_root || path_within_root(&norm_dir, &norm_root) {
                return Some(
                    norm_root
                        .parent()
                        .map(Path::to_path_buf)
                        .unwrap_or(norm_root),
                );
            }
            None
        });
        if enclosing.is_none_or(|bound| path_within_root(&candidate, &bound)) && candidate.is_file()
        {
            return Some(candidate);
        }
    }
    let contained = normalize_contained_relative(&rel)?;
    for root in roots {
        let candidate = root.join(&contained);
        if candidate.is_file() {
            return Some(candidate);
        }
        if let Some(root_name) = root.file_name()
            && let Ok(stripped) = contained.strip_prefix(root_name)
        {
            let candidate = root.join(stripped);
            if candidate.is_file() {
                return Some(candidate);
            }
        }
        if let Some(parent) = root.parent() {
            let candidate = parent.join(&contained);
            if candidate.is_file() {
                return Some(candidate);
            }
        }
    }
    None
}

fn extract_include_path(line: &str) -> Option<&str> {
    let rest = line.trim_start().strip_prefix('#')?.trim_start();
    let after_kw = rest
        .strip_prefix("include_with_pragmas")
        .or_else(|| rest.strip_prefix("include"))?;
    if !after_kw.starts_with(|c: char| c.is_whitespace() || c == '"') {
        return None;
    }
    let trimmed = after_kw.trim_start();
    let inner = trimmed.strip_prefix('"')?;
    let end = inner.find('"')?;
    Some(&inner[..end])
}

/// Checks whether a pass program or any transitively `#include`d file mentions `unity_SpriteColor`.
/// Unknown/unresolvable non-builtin includes return `true` conservatively so dynamic sprite
/// batching never wrongly bakes vertex color and overwrites `unity_SpriteColor` with white.
fn program_uses_sprite_color(
    code: &str,
    cur_file: &Path,
    roots: &[PathBuf],
    seen: &mut HashSet<PathBuf>,
    deps: &mut Vec<PathBuf>,
    depth: u32,
) -> bool {
    if code.contains("unity_SpriteColor") {
        return true;
    }
    if depth >= 8 {
        return true;
    }
    for line in code.lines() {
        let Some(inc) = extract_include_path(line) else {
            continue;
        };
        if inc.is_empty() || is_builtin_rp_cginclude_without_sprite_color(inc) {
            continue;
        }
        let Some(path) = resolve_include_for_scan(inc, cur_file, roots) else {
            return true;
        };
        if !seen.insert(path.clone()) {
            continue;
        }
        deps.push(path.clone());
        let Ok(text) = std::fs::read_to_string(&path) else {
            return true;
        };
        if program_uses_sprite_color(&text, &path, roots, seen, deps, depth + 1) {
            return true;
        }
    }
    false
}

#[cfg(test)]
#[path = "materials_tests.rs"]
mod tests;
