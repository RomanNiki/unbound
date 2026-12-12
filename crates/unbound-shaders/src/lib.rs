//! Unity shader programs (a ShaderLab pass's `CGPROGRAM`/`HLSLPROGRAM`) compiled to WGSL for
//! Unbound's renderer: every shader draws with its own code.
//!
//! The pipeline: Unity's preprocessing ([`preprocess`]) with the defines of an OpenGL-convention
//! platform (`SHADER_API_GLCORE`: the renderer's matrices and texture rows are OpenGL's), glslang
//! (through shaderc) from HLSL to SPIR-V, naga from SPIR-V to its IR, where the program is fitted
//! to the renderer (see [`fit`]), and WGSL out. Results are cached on disk by a hash of the
//! preprocessed sources, [`FORMAT_VERSION`] and the compiler's identity ([`COMPILER`]). Surface
//! shaders compile as the forward base pass Unity generates for them (see [`surface`]);
//! fixed-function passes as the program their commands stand for (see [`fixed`]).
pub mod compute;
pub mod fixed;
pub mod keywords;
mod material_props;
pub mod materials;
pub mod preprocess;
pub mod shader_tags;
pub mod shaderlab;
pub mod stages;

mod buffer_members;
mod buffer_parameters;
mod empty_structs;
mod exponents;
pub mod fetch;
mod fit;
mod inout_parameters;
mod matrix_casts;
mod matrix_swizzles;
mod opaque_members;
pub mod precache;
mod samplers;
mod scopes;
mod spirv;
mod surface;
pub mod targets;
mod truncating_overloads;

use anyhow::{Context, Result, anyhow, bail};
use serde::{Deserialize, Serialize};
use std::{
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    sync::Arc,
};

/// Bumped whenever the output for a given source changes (cache entries of other versions are
/// never used).
pub const FORMAT_VERSION: u32 = 94;

/// The identity of this build's compiler (`unbound_source_identity::SHADER_COMPILER`): the hash
/// of the sources that decide its output. Cache entries are keyed by it beside
/// [`FORMAT_VERSION`], so a build never reads another compiler's entries, whatever format
/// number each declares.
pub const COMPILER: &str = unbound_source_identity::SHADER_COMPILER;

/// Starts a cache key with what every entry is keyed by: the format and the compiler.
pub(crate) fn cache_key_hasher() -> blake3::Hasher {
    keyed_by(FORMAT_VERSION, COMPILER)
}

/// A cache key started with a format number and a compiler identity.
fn keyed_by(format: u32, compiler: &str) -> blake3::Hasher {
    let mut h = blake3::Hasher::new();
    h.update(&format.to_le_bytes());
    h.update(compiler.as_bytes());
    h
}

/// One pass's program.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct Program {
    /// The `.shader` file: relative includes resolve from its directory.
    pub file: PathBuf,
    /// The pass's `CGINCLUDE`/`HLSLINCLUDE` blocks, then its program.
    pub source: String,
    /// `CGPROGRAM` (implicitly includes `HLSLSupport.cginc`, `UnityShaderVariables.cginc` and
    /// `UnityShaderUtilities.cginc`), or `HLSLPROGRAM`.
    pub cg: bool,
    /// The pass's `LightMode` tag.
    pub light_mode: Option<String>,
}

/// Where `#include`s are found.
#[derive(Debug, Clone, Default)]
pub struct Includes {
    /// The project root (`Assets/...` includes).
    pub project: PathBuf,
    /// Packages by name (`Packages/<name>/...` includes).
    pub packages: Vec<(String, PathBuf)>,
    /// The Unity release's `Editor/Data/CGIncludes` (`UnityCG.cginc`, ...).
    pub cg_includes: Option<PathBuf>,
}

#[derive(Debug, Clone, Default)]
pub struct Settings {
    pub includes: Includes,
    /// `UNITY_VERSION` (e.g. 6000071 for 6000.0.71).
    pub unity_version: u32,
    /// Where compiled programs are cached (none: not cached).
    pub cache_dir: Option<PathBuf>,
    /// The build target's and its graphics tier's built-in defines (`SHADER_API_MOBILE`,
    /// `UNITY_PBS_USE_BRDF2`, ...).
    pub platform_defines: Vec<String>,
    /// The graphics device programs compile for: its `SHADER_API_*` define and clip space.
    pub device: unbound_graphics::GraphicsDevice,
    /// Whether the device is drawn through OpenGL itself
    /// (`GraphicsDevice::drawn_by_opengl`): its programs become OpenGL shading language, which
    /// cannot read a depth texture with `Load`, so a program that does is refused.
    pub opengl_shading_language: bool,
}

/// The scalar type of a uniform member.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum Scalar {
    Float,
    Int,
    Uint,
}

/// A member of the program's uniform block (`$Globals`): built-in variables and material
/// properties, filled by name.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Uniform {
    pub name: String,
    pub offset: u32,
    pub scalar: Scalar,
    /// Vector components (1 for scalars).
    pub rows: u32,
    /// Matrix columns (1 for vectors and scalars).
    pub columns: u32,
    /// Array elements (1 when not an array) and their stride.
    pub count: u32,
    pub stride: u32,
    /// True when neither the vertex nor fragment stage reads this uniform (still kept in
    /// `Compiled::uniforms` for metadata/layout inspection, skipped when packing draws).
    #[serde(default)]
    pub unread: bool,
}

/// A compiled program, fitted to the renderer's interface:
/// - vertex inputs at the renderer's vertex locations (0 position, 1 normal, 2 tangent, 3 color,
///   4..7 uv0..uv3; 8..11 uv4..uv7 from a second vertex buffer, see `extra_vertex_inputs`);
/// - group 0: binding 0 the uniform block (dynamic offset), binding 1 the renderer's per-draw
///   uniform (its color multiplies the vertex color, as a CanvasRenderer's color does), bindings
///   2.. the further uniform bindings of a program whose cbuffers do not fit one
///   ([`Compiled::uniform_bindings`]);
/// - group 1: binding 2k / 2k+1 the texture and sampler of `textures[k]`;
/// - group 2: binding 0 / 1 `_MainTex` and its sampler, when the program samples it;
/// - clip space as OpenGL's, turned into the renderer's (bottom-up targets, depth 0..w).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Compiled {
    pub vertex: String,
    pub fragment: String,
    pub vertex_entry: String,
    pub fragment_entry: String,
    pub uniforms: Vec<Uniform>,
    /// Properties declared through UNITY_DEFINE_INSTANCED_PROP in this variant.
    pub instanced_properties: Vec<String>,
    /// Largest instancing-property struct in the replay variant; unknown types are refused.
    pub mesh_instance_stride: Option<u32>,
    pub mesh_instance_uniform_scaling: bool,
    pub mesh_instance_max_count: Option<u32>,
    /// The size of a draw's uniform data, every uniform binding's range of it (0 without one).
    pub uniform_size: u32,
    /// The ranges of the uniform data bound in group 0: the first at binding 0, the `k`th after
    /// it at binding `k + 1`; one for a program whose cbuffers fit one binding, none without any.
    #[serde(default)]
    pub uniform_bindings: Vec<UniformBinding>,
    /// The texture slots' properties, bound in group 1 (slot `k`: the texture at `2 * k`, its
    /// sampler at `2 * k + 1`). A property sampled with and without comparisons is two slots,
    /// the plain one first ([`TextureSlot`]).
    pub textures: Vec<String>,
    /// Each texture's dimension.
    pub texture_dims: Vec<TextureDim>,
    pub main_texture: bool,
    /// The keywords this variant was compiled with.
    pub keywords: Vec<String>,
    /// How each texture slot samples (by `textures` index).
    #[serde(default)]
    pub texture_slots: Vec<TextureSlot>,
    /// The texture variables a program drawn as OpenGL shading language has beyond its slots,
    /// each for a sampler another than its texture's own (OpenGL's combined texture-and-sampler
    /// units; none on the other backends): the `textures` index of
    /// the slot whose texture the `j`th one shows, bound in the texture group at binding
    /// `2 * textures.len() + j`.
    #[serde(default)]
    pub texture_aliases: Vec<u32>,
    /// The cbuffers in the uniform block: where each one lies (a constant buffer bound by its
    /// name, `SetGlobalConstantBuffer`, fills its range).
    #[serde(default)]
    pub blocks: Vec<BlockRange>,
    /// Structured and byte address buffers, bound in group 3 at their index.
    #[serde(default)]
    pub buffers: Vec<BufferSlot>,
    /// Storage textures (`RWTexture*`) written (and optionally read) by the fragment program,
    /// bound in group 3 starting at `buffers.len()`.
    #[serde(default)]
    pub storage_textures: Vec<StorageTextureSlot>,
    /// Whether the vertex program reads `TEXCOORD4..7` (the second vertex buffer).
    #[serde(default)]
    pub extra_vertex_inputs: bool,
    /// Whether the vertex program reads any vertex input: one that reads none (built from its
    /// vertex and instance ids) draws without vertex buffers, so any index it is given is safe.
    pub vertex_inputs: bool,
    /// The color targets the fragment program reads, one bit each ([`fetch::texture`]): the
    /// renderer copies each there before each draw.
    #[serde(default)]
    pub framebuffer_fetch: u8,
    /// Native SPIR-V graphics stages for passes declaring `#pragma geometry`, `#pragma hull`,
    /// and/or `#pragma domain`. `None` for ordinary vertex+fragment passes compiled to WGSL.
    #[serde(default)]
    pub native_stages: Option<stages::NativeStages>,
    /// Fragment color output bitmask (`SV_Target0..7`) for native SPIR-V passes.
    #[serde(default)]
    pub native_fragment_outputs: u8,
    /// Fragment color output scalar kinds by target location for native SPIR-V passes.
    #[serde(default)]
    pub native_fragment_output_kinds: Vec<(u32, Scalar)>,
}

/// A buffer a program reads (or, in the fragment program, writes) by name.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct BufferSlot {
    pub name: String,
    pub read_only: bool,
    /// The UAV register (`register(uN)`) of a buffer the fragment program writes: a random
    /// write target set at that index (`Graphics.SetRandomWriteTarget`) binds there.
    #[serde(default)]
    pub register: Option<u32>,
}

/// A storage texture (`RWTexture2D`/`RWTexture3D`/...) the fragment program writes (and
/// optionally reads), bound in group 3 after `buffers`: a random write render texture set at
/// `register` (`Graphics.SetRandomWriteTarget(index, RenderTexture)`) binds there.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct StorageTextureSlot {
    pub name: String,
    pub dim: TextureDim,
    pub format: String,
    pub write_only: bool,
    pub register: u32,
}

/// The most bytes a uniform binding holds: WebGPU's default `maxUniformBufferBindingSize`, which
/// the renderer's devices take (65536 on the measured OpenGL Core and Vulkan drivers), and the
/// most an HLSL cbuffer holds (4096 four-component registers).
pub const UNIFORM_BINDING_BYTES: u32 = 65536;

/// Where a uniform binding after the first starts in a draw's uniform data: WebGPU's largest
/// allowed `minUniformBufferOffsetAlignment`, so its dynamic offset is aligned on every device.
pub const UNIFORM_BINDING_ALIGN: u32 = 256;

/// A uniform binding's byte range in a draw's uniform data.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct UniformBinding {
    pub offset: u32,
    pub size: u32,
}

/// A cbuffer's byte range in the program's uniform data.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct BlockRange {
    pub name: String,
    pub offset: u32,
    pub size: u32,
}

/// How a texture slot is sampled: what its texture's texels are ([`SampleKind`]), a comparison
/// sampler (`SamplerComparisonState`), a sampler whose name spells its state (Unity's inline
/// samplers, such as `sampler_LinearClampCompare`).
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct TextureSlot {
    pub sample: SampleKind,
    /// Texture2DMS loads individual samples rather than the resolved image.
    pub multisampled: bool,
    pub comparison: bool,
    pub inline: Option<InlineSampler>,
    /// The program samples through the slot's sampler (either stage uses a sampler variable of
    /// the slot): only then does the slot bind one. Where a program samples through the sampler
    /// it names, textures share samplers (the Unity 6000.0 Manual, Using sampler states: "sample
    /// a second texture with the sampler from a texture"), and a device may bind fewer samplers
    /// than textures in a stage (16 on wgpu's Metal device). Required in a cache entry: one
    /// written without it (another build's, of the same format number) is compiled again, as
    /// reading it as no sampler would leave the program's samplers out of its layout.
    pub sampler: bool,
}

/// The texel type a texture slot declares: floats (`Texture2D`, `sampler2D`; the default), signed
/// or unsigned integers (`Texture2D<int4>`, `Texture2D<uint2>`, read with `Load`), or a depth
/// texture (`Texture2D` read with comparisons).
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum SampleKind {
    #[default]
    Float,
    Sint,
    Uint,
    Depth,
}

/// A compiled fragment program ([`Compiled::fragment`]) without its depth output, and its
/// entry point: what a target without a depth buffer is drawn with (there is nothing to write
/// the depth to; the colors are drawn as they are, tests/projects/samplerstates `Fill.color`).
/// None for a program that writes no depth.
pub fn without_depth_output(fragment: &str) -> Result<Option<(String, String)>> {
    fit::without_depth_output(fragment)
}

impl TextureSlot {
    /// The slot reads a depth texture (comparisons).
    pub fn depth(&self) -> bool {
        self.sample == SampleKind::Depth
    }

    /// The slot reads integers: its texture cannot be filtered.
    pub fn integer(&self) -> bool {
        matches!(self.sample, SampleKind::Sint | SampleKind::Uint)
    }
}

/// A sampler state spelt by a sampler's name: filter 0 point, 1 linear, 2 trilinear; the wrap
/// mode along U, V and W, 0 repeat, 1 clamp, 2 mirror, 3 mirror once; the anisotropic level.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct InlineSampler {
    pub filter: i32,
    pub wrap: [i32; 3],
    pub aniso: i32,
}

/// The wrap modes an inline sampler's name can spell, in [`InlineSampler::wrap`]'s numbers.
const WRAP_WORDS: [(&str, i32); 4] = [
    ("clamp", 1),
    ("repeat", 0),
    ("mirroronce", 3),
    ("mirror", 2),
];

impl InlineSampler {
    /// The state a sampler's name spells (the Unity 6000.0 Manual, Using sampler states: a
    /// filter and a wrap mode are required, wrap modes can be given per axis as in
    /// `ClampU_RepeatV`, `AnisoX` is 2, 4, 8 or 16), read as the Editor reads it
    /// (tests/projects/samplerstates `Inline*`, `--device vulkan`), in any case:
    ///
    /// - one filter word, `point`, `linear` or `trilinear`;
    /// - wrap words `clamp`, `repeat`, `mirror`, `mirroronce`: a word followed by `u`, `v` or
    ///   `w` anywhere in the name is that axis's (`ClampUV` is U's alone), a word without any
    ///   is every axis's, of which `clamp` wins, then `repeat`, `mirroronce`, `mirror` (which
    ///   `mirroronce` also spells: the axes a `MirrorOnceU` name leaves out mirror); axes
    ///   nothing names repeat;
    /// - `aniso` and its level.
    ///
    /// None for a name without a filter or without a wrap word (no inline state); an error, in
    /// the Editor's words, for a name that spells one wrongly.
    pub fn parse(name: &str) -> std::result::Result<Option<InlineSampler>, String> {
        InlineSampler::read(name, true)
    }

    /// The state a sampler's name spells as the macOS Editor's Metal compiler reads it, which
    /// refuses no wrongly spelt name: the same words and precedence with nothing refused (of two
    /// filters trilinear, then linear; `Clamp` with `Repeat` or `Mirror` clamps), and an invalid
    /// anisotropic level is taken as none. Measured on an Apple M2 Pro (two identical captures)
    /// with a texture of two texels, whatever its own state (point and repeat, bilinear and clamp,
    /// point and mirror), at u 0.4, 1.4, -0.4 and 1.9: through `sampler_PointLinearClamp`,
    /// `sampler_LinearPointClamp` and `sampler_TrilinearPointClamp` it samples filtered and
    /// clamped (without mips trilinear and linear are not told apart), through
    /// `sampler_PointClampRepeat`, `sampler_PointClampMirror`, `sampler_PointMirrorClamp`,
    /// `sampler_PointClampAniso3` and `my_point_clamp_aniso3_sampler` point and clamped
    /// (tests/projects/samplerstates `Bad*` are the probe's rows, bilinear names on a bilinear
    /// texture). An invalid level's own effect (none, or another level) is not measured.
    pub fn read_leniently(name: &str) -> Option<InlineSampler> {
        InlineSampler::read(name, false).ok().flatten()
    }

    fn read(name: &str, strict: bool) -> std::result::Result<Option<InlineSampler>, String> {
        let n = name.to_ascii_lowercase();
        // `trilinear` holds `linear`: that one occurrence is not a second filter.
        let trilinear = n.find("trilinear");
        let linear = match (n.find("linear"), trilinear) {
            (Some(l), Some(t)) => l != t + 3,
            (l, _) => l.is_some(),
        };
        let filters = n.contains("point") as u32 + trilinear.is_some() as u32 + linear as u32;
        // For each wrap word: whether the name has it, and with which axis letters.
        let named = |word: &str| -> Option<[bool; 3]> {
            n.contains(word)
                .then(|| ["u", "v", "w"].map(|axis| n.contains(&format!("{word}{axis}"))))
        };
        let words = WRAP_WORDS.map(|(word, mode)| (named(word), mode));
        if filters == 0 || words.iter().all(|(axes, _)| axes.is_none()) {
            return Ok(None);
        }
        if filters > 1 && strict {
            return Err(format!(
                "Unrecognized inline sampler name '{n}' - only 1 filter mode can be selected at once ('point', 'linear' or `trilinear`"
            ));
        }
        // A word that names no axis is the whole sampler's.
        let whole = |k: usize| words[k].0 == Some([false; 3]);
        for (other, k) in [("repeat", 1), ("mirror", 3)] {
            if whole(0) && whole(k) && strict {
                return Err(format!(
                    "Unrecognized inline sampler name '{n}' - can't have both 'clamp' and '{other}'"
                ));
            }
        }
        let mut wrap = [(0..4).find(|&k| whole(k)).map_or(0, |k| words[k].1); 3];
        // Each axis a word names takes it: clamp, then repeat, mirror once, mirror (a wholly
        // clamped name's own axis letters name what is clamped already).
        for (axes, mode) in words {
            for axis in 0..3 {
                if axes.is_some_and(|axes| axes[axis]) {
                    wrap[axis] = mode;
                }
            }
        }
        // The level's digits: 2, 4, 8 or 16, with no digit after it (nor one place further).
        let aniso = match n.find("aniso") {
            None => 1,
            Some(at) => {
                let digit = |k: usize| n[at + 5..].chars().nth(k).and_then(|c| c.to_digit(10));
                match (digit(0), digit(1), digit(2)) {
                    (Some(level @ (2 | 4 | 8)), None, None) => level as i32,
                    (Some(1), Some(6), None) => 16,
                    _ if !strict => 1,
                    _ => {
                        return Err(format!(
                            "Unrecognized inline sampler name '{n}' - invalid anisotropic filter value. Only 2/4/8/16 are valid sample counts."
                        ));
                    }
                }
            }
        };
        let filter = match (trilinear.is_some(), linear) {
            (true, _) => 2,
            (_, true) => 1,
            _ => 0,
        };
        Ok(Some(InlineSampler {
            filter,
            wrap,
            aniso,
        }))
    }

    /// The state a sampler's name spells; None for no inline state or a wrongly spelt one.
    pub fn from_name(name: &str) -> Option<InlineSampler> {
        InlineSampler::parse(name).ok().flatten()
    }
}

/// A texture binding's dimension.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum TextureDim {
    D2,
    D2Array,
    Cube,
    D3,
    /// An array of cube maps (`TextureCubeArray`, a CubemapArray).
    CubeArray,
}

/// A program's `#pragma`s that matter here.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct Pragmas {
    pub vertex: Option<String>,
    pub hull: Option<String>,
    pub domain: Option<String>,
    pub geometry: Option<String>,
    pub fragment: Option<String>,
    /// `multi_compile` / `shader_feature` sets: (keywords, whether "none" is an option).
    pub keyword_sets: Vec<(Vec<String>, bool)>,
    /// Keywords excluded from global preparation by `skip_variants`.
    pub skipped_keywords: Vec<String>,
    /// `#pragma target` and `#pragma require` lines: each variant's `SHADER_TARGET` and GPU
    /// features ([`targets::Requirements::variant`]).
    pub requirements: targets::Requirements,
    /// A surface shader's `#pragma surface` words after `surface` (its function, lighting model
    /// and options); `vertex`, `fragment` and the keyword sets are then the generated pass's.
    pub surface: Option<Vec<String>>,
    /// Options listed by `#pragma instancing_options` (such as `nomatrices` or
    /// `assumeuniformscaling`).
    #[serde(default)]
    pub instancing_options: Vec<String>,
    /// A stage or kind of program Unbound cannot compile (`kernel`, `raytracing`, ...).
    pub unsupported: Option<String>,
}

impl Pragmas {
    fn read(pragmas: &[preprocess::Pragma]) -> Pragmas {
        let mut p = Pragmas {
            skipped_keywords: keywords::skipped_keywords(pragmas).cloned().collect(),
            ..Default::default()
        };
        for pragma in pragmas {
            let Some((first, rest)) = pragma.words.split_first() else {
                continue;
            };
            match first.as_str() {
                "vertex" => p.vertex = rest.first().cloned(),
                "hull" => {
                    p.hull = rest.first().cloned();
                    p.requirements.require_tessellation_stage();
                }
                "domain" => {
                    p.domain = rest.first().cloned();
                    p.requirements.require_tessellation_stage();
                }
                "geometry" => {
                    p.geometry = rest.first().cloned();
                    p.requirements.require_geometry_stage();
                }
                "fragment" => p.fragment = rest.first().cloned(),
                "target" => p.requirements.target(rest),
                "require" => p.requirements.require(rest),
                "surface" => p.surface = Some(rest.to_vec()),
                "instancing_options" => p.instancing_options.extend(rest.iter().cloned()),
                "kernel" | "raytracing" => {
                    p.unsupported = Some(format!("#pragma {first}"));
                }
                "multi_compile_fog" => p
                    .keyword_sets
                    .push((words(&["FOG_LINEAR", "FOG_EXP", "FOG_EXP2"]), true)),
                "multi_compile_instancing" => {
                    p.keyword_sets.push((words(&["INSTANCING_ON"]), true))
                }
                "multi_compile_particles" => {
                    p.keyword_sets.push((words(&["SOFTPARTICLES_ON"]), true))
                }
                "multi_compile_fwdbase"
                | "multi_compile_fwdbasealpha"
                | "multi_compile_fwdbase_fullshadows" => {
                    // The main directional light, ambient from light probes or a lightmap
                    // (directional or not), and point lights lit per vertex when the renderer
                    // has them.
                    // A renderer with a realtime lightmap alone (DYNAMICLIGHTMAP_ON) samples no
                    // light probes; one with both lightmaps draws with both keywords.
                    p.keyword_sets.push((words(&["DIRECTIONAL"]), false));
                    let no_lightmap = rest.iter().any(|w| w == "nolightmap");
                    let no_dyn_lightmap = rest.iter().any(|w| w == "nodynlightmap");
                    let mut gi_set = vec!["LIGHTPROBE_SH".to_string()];
                    if !no_lightmap {
                        gi_set.push("LIGHTMAP_ON".to_string());
                    }
                    if !no_dyn_lightmap {
                        gi_set.push("DYNAMICLIGHTMAP_ON".to_string());
                    }
                    p.keyword_sets.push((gi_set, false));
                    if !no_dyn_lightmap {
                        p.keyword_sets.push((words(&["DYNAMICLIGHTMAP_ON"]), true));
                    }
                    if !rest.iter().any(|w| w == "nodirlightmap") {
                        p.keyword_sets
                            .push((words(&["DIRLIGHTMAP_COMBINED"]), true));
                    }
                    if !rest.iter().any(|w| w == "novertexlight") {
                        p.keyword_sets.push((words(&["VERTEXLIGHT_ON"]), true));
                    }
                    // The main light's shadows, collected in screen space, and shadowmask.
                    if !rest.iter().any(|w| w == "noshadow") {
                        p.keyword_sets.push((words(&["SHADOWS_SCREEN"]), true));
                        if !rest.iter().any(|w| w == "noshadowmask") {
                            p.keyword_sets.push((words(&["SHADOWS_SHADOWMASK"]), true));
                        }
                    }
                    p.keyword_sets
                        .push((words(&["LIGHTMAP_SHADOW_MIXING"]), true));
                }
                "multi_compile_prepassfinal" => {
                    // A Deferred pass: ambient from light probes or a lightmap, as a forward base
                    // pass has it (a renderer without a lightmap samples the probes: tests/projects/
                    // builtinfx deferred_volume_*, the flat ambient under no light), an HDR light
                    // buffer, the shadow mask.
                    p.keyword_sets.push((
                        words(&["LIGHTPROBE_SH", "LIGHTMAP_ON", "DYNAMICLIGHTMAP_ON"]),
                        false,
                    ));
                    if !rest.iter().any(|w| w == "nodirlightmap") {
                        p.keyword_sets
                            .push((words(&["DIRLIGHTMAP_COMBINED"]), true));
                    }
                    p.keyword_sets.push((words(&["DYNAMICLIGHTMAP_ON"]), true));
                    p.keyword_sets.push((words(&["UNITY_HDR_ON"]), true));
                    p.keyword_sets.push((words(&["SHADOWS_SHADOWMASK"]), true));
                }
                "multi_compile_shadowcaster" => {
                    p.keyword_sets
                        .push((words(&["SHADOWS_DEPTH", "SHADOWS_CUBE"]), true));
                }
                "multi_compile_shadowcollector" => {
                    p.keyword_sets
                        .push((words(&["SHADOWS_SPLIT_SPHERES"]), true));
                    p.keyword_sets
                        .push((words(&["SHADOWS_SINGLE_CASCADE"]), true));
                }
                "multi_compile_fwdadd"
                | "multi_compile_lightpass"
                | "multi_compile_fwdadd_fullshadows" => {
                    // A ForwardAdd pass draws once per pixel light: its kind (and cookie), and
                    // with full shadows the light's shadow map.
                    p.keyword_sets.push((
                        words(&[
                            "POINT",
                            "DIRECTIONAL",
                            "SPOT",
                            "POINT_COOKIE",
                            "DIRECTIONAL_COOKIE",
                        ]),
                        false,
                    ));
                    // The deferred lights' pass has them all too.
                    if first == "multi_compile_fwdadd_fullshadows"
                        || first == "multi_compile_lightpass"
                    {
                        p.keyword_sets.push((
                            words(&["SHADOWS_DEPTH", "SHADOWS_SCREEN", "SHADOWS_CUBE"]),
                            true,
                        ));
                        p.keyword_sets.push((words(&["SHADOWS_SOFT"]), true));
                        // A mixed light's shadow mask (UnityShadowLibrary.cginc's table).
                        p.keyword_sets.push((words(&["SHADOWS_SHADOWMASK"]), true));
                        p.keyword_sets
                            .push((words(&["LIGHTMAP_SHADOW_MIXING"]), true));
                    }
                }
                other => {
                    let shader_feature = other.starts_with("shader_feature");
                    if !(other.starts_with("multi_compile") || shader_feature)
                        || other.contains("multi_compile_fwd")
                    {
                        continue;
                    }
                    let none = shader_feature || rest.iter().any(|k| k.chars().all(|c| c == '_'));
                    let keywords: Vec<String> = rest
                        .iter()
                        .filter(|k| !k.chars().all(|c| c == '_'))
                        .cloned()
                        .collect();
                    if !keywords.is_empty() {
                        // A single keyword in a shader_feature line is optional too.
                        p.keyword_sets.push((keywords, none));
                    }
                }
            }
        }
        p
    }

    /// Lazily enumerate the compiler's source choices, rather than a keyword-space powerset.
    pub fn variants(&self) -> KeywordVariants {
        let mut seen = std::collections::HashSet::new();
        let groups: Vec<Vec<Option<String>>> = self
            .keyword_sets
            .iter()
            .filter(|group| seen.insert(*group))
            .map(|(keys, none)| {
                let mut choices = Vec::new();
                if *none {
                    choices.push(None);
                }
                choices.extend(
                    keys.iter()
                        .filter(|k| !self.skipped_keywords.contains(k))
                        .cloned()
                        .map(Some),
                );
                choices
            })
            .collect();
        let finished = groups.iter().any(Vec::is_empty);
        KeywordVariants {
            positions: vec![0; groups.len()],
            groups,
            finished,
        }
    }

    /// The keywords a material with `enabled` keywords draws with: per set, the first enabled
    /// one, else none when that is an option, else the set's first.
    pub fn select(&self, enabled: &[String]) -> Vec<String> {
        let mut selected: Vec<String> = Vec::new();
        for (set, none) in &self.keyword_sets {
            if let Some(k) = set.iter().find(|k| enabled.contains(k)) {
                selected.push(k.clone());
            } else if !none && let Some(first) = set.first() {
                selected.push(first.clone());
            }
        }
        selected.sort();
        selected.dedup();
        selected
    }
}

/// Cold preparation iterator. Its storage grows with source groups, not variant count.
pub struct KeywordVariants {
    groups: Vec<Vec<Option<String>>>,
    positions: Vec<usize>,
    finished: bool,
}

impl Iterator for KeywordVariants {
    type Item = Vec<String>;
    fn next(&mut self) -> Option<Self::Item> {
        if self.finished {
            return None;
        }
        let mut keys: Vec<String> = self
            .groups
            .iter()
            .zip(&self.positions)
            .filter_map(|(group, &position)| group[position].clone())
            .collect();
        keys.sort();
        keys.dedup();
        self.finished = true;
        for (group, position) in self.groups.iter().zip(&mut self.positions).rev() {
            *position += 1;
            if *position < group.len() {
                self.finished = false;
                break;
            }
            *position = 0;
        }
        Some(keys)
    }
}

fn words(w: &[&str]) -> Vec<String> {
    w.iter().map(|s| s.to_string()).collect()
}

/// Internal variant for CPU-expanded mesh instances. Matrices and property elements are
/// supplied per draw; the GPU instance input still carries the logical ID.
pub const MESH_INSTANCE_REPLAY: &str = "UNBOUND_MESH_INSTANCE_REPLAY";

/// Internal variant for hardware GPU instanced batches (`INSTANCING_ON` with a fixed uniform-array
/// upper bound so `UnityInstancing_PerDraw*` cbuffers fit within uniform buffer binding limits).
pub const GPU_INSTANCING_BATCH: &str = "UNBOUND_GPU_INSTANCING_BATCH";

/// Maximum instances packed into a single hardware GPU instanced draw batch.
pub const GPU_INSTANCING_MAX_COUNT: u32 = 64;

/// Removes `cbuffer UnityInstancing_*` blocks whose sole struct-array body has no fields (which
/// Unity's `UnityInstancing` headers emit under options like `nomatrices` or `nolightmap` and
/// which glslang compiles into SPIR-V block arrays missing `ArrayStride`), preserving newlines.
fn strip_empty_instancing_cbuffers(text: String) -> String {
    const NEEDLE: &str = "UnityInstancing_";
    if !text.contains(NEEDLE) {
        return text;
    }
    let bytes = text.as_bytes();
    let mut edits: Vec<(usize, usize)> = Vec::new();
    let mut search = 0;
    while let Some(rel) = text[search..].find(NEEDLE) {
        let name_start = search + rel;
        search = name_start + NEEDLE.len();
        // Must be preceded by `cbuffer` + whitespace.
        let mut p = name_start;
        while p > 0 && bytes[p - 1].is_ascii_whitespace() {
            p -= 1;
        }
        if p < 7 || &bytes[p - 7..p] != b"cbuffer" {
            continue;
        }
        let kw_start = p - 7;
        if kw_start > 0
            && (bytes[kw_start - 1].is_ascii_alphanumeric() || bytes[kw_start - 1] == b'_')
        {
            continue;
        }
        // Advance past the cbuffer name and optional `: register(...)` to `{`.
        let mut q = search;
        while q < bytes.len() && bytes[q] != b'{' && bytes[q] != b';' {
            q += 1;
        }
        if q >= bytes.len() || bytes[q] != b'{' {
            continue;
        }
        let cb_open = q;
        let Some(cb_close) = find_matching_brace(bytes, cb_open) else {
            continue;
        };
        let mut cb_end = cb_close + 1;
        let mut after = cb_end;
        while after < bytes.len() && bytes[after].is_ascii_whitespace() {
            after += 1;
        }
        if after < bytes.len() && bytes[after] == b';' {
            cb_end = after + 1;
        }
        if cbuffer_has_only_empty_struct(&bytes[cb_open + 1..cb_close]) {
            edits.push((kw_start, cb_end));
        }
        search = cb_end;
    }
    if edits.is_empty() {
        return text;
    }
    let mut out = text.into_bytes();
    for (s, e) in edits {
        for b in &mut out[s..e] {
            if *b != b'\n' {
                *b = b' ';
            }
        }
    }
    // SAFETY: only ASCII non-newline bytes in ASCII ranges were replaced with ASCII space.
    String::from_utf8(out).expect("ASCII replacement preserves UTF-8")
}

fn find_matching_brace(bytes: &[u8], open: usize) -> Option<usize> {
    let mut depth = 0usize;
    let mut i = open;
    while i < bytes.len() {
        match bytes[i] {
            b'/' if i + 1 < bytes.len() && bytes[i + 1] == b'/' => {
                i += 2;
                while i < bytes.len() && bytes[i] != b'\n' {
                    i += 1;
                }
                continue;
            }
            b'/' if i + 1 < bytes.len() && bytes[i + 1] == b'*' => {
                i += 2;
                while i + 1 < bytes.len() && !(bytes[i] == b'*' && bytes[i + 1] == b'/') {
                    i += 1;
                }
                i = (i + 2).min(bytes.len());
                continue;
            }
            b'#' => {
                while i < bytes.len() && bytes[i] != b'\n' {
                    i += 1;
                }
                continue;
            }
            b'"' => {
                i += 1;
                while i < bytes.len() {
                    if bytes[i] == b'\\' && i + 1 < bytes.len() {
                        i += 2;
                        continue;
                    }
                    if bytes[i] == b'"' {
                        i += 1;
                        break;
                    }
                    i += 1;
                }
                continue;
            }
            b'{' => depth += 1,
            b'}' => {
                depth = depth.checked_sub(1)?;
                if depth == 0 {
                    return Some(i);
                }
            }
            _ => {}
        }
        i += 1;
    }
    None
}

fn cbuffer_has_only_empty_struct(body: &[u8]) -> bool {
    let mut i = skip_ws_and_directives(body, 0);
    if i >= body.len() {
        return true;
    }
    if !body[i..].starts_with(b"struct") {
        return false;
    }
    i += 6;
    if i < body.len() && (body[i].is_ascii_alphanumeric() || body[i] == b'_') {
        return false;
    }
    // Optional struct tag name before `{`.
    while i < body.len() && body[i] != b'{' {
        if body[i] == b';' {
            return false;
        }
        i += 1;
    }
    if i >= body.len() {
        return false;
    }
    let Some(s_close) = find_matching_brace(body, i) else {
        return false;
    };
    // The struct body must contain only whitespace, `;`, or `#line ...` directives.
    let inner = &body[i + 1..s_close];
    let mut j = 0;
    while j < inner.len() {
        j = skip_ws_and_directives(inner, j);
        if j < inner.len() {
            if inner[j] == b';' {
                j += 1;
            } else {
                return false;
            }
        }
    }
    // After `}`, expect the array declarator (`name[N];`) and nothing else.
    let mut k = s_close + 1;
    while k < body.len() && body[k] != b';' {
        if body[k] == b'{' || body[k] == b'}' {
            return false;
        }
        k += 1;
    }
    if k < body.len() && body[k] == b';' {
        k += 1;
    }
    skip_ws_and_directives(body, k) == body.len()
}

fn skip_ws_and_directives(bytes: &[u8], mut i: usize) -> usize {
    while i < bytes.len() {
        if bytes[i].is_ascii_whitespace() {
            i += 1;
        } else if bytes[i] == b'#' {
            while i < bytes.len() && bytes[i] != b'\n' {
                i += 1;
            }
        } else if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'/' {
            while i < bytes.len() && bytes[i] != b'\n' {
                i += 1;
            }
        } else if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'*' {
            i += 2;
            while i + 1 < bytes.len() && !(bytes[i] == b'*' && bytes[i + 1] == b'/') {
                i += 1;
            }
            i = (i + 2).min(bytes.len());
        } else {
            break;
        }
    }
    i
}

/// The keyword Unbound adds for the variant of a framebuffer-fetching program drawn into a
/// multisampled target: its fetch reads each fragment's own sample ([`fetch::rewrite`]).
pub const FETCH_MULTISAMPLED: &str = "UNBOUND_FETCH_MULTISAMPLED";
const MESH_INSTANCE_MACROS: &str = r#"
#define INSTANCING_ON 1
#define UNITY_INSTANCING_ENABLED
static uint unity_InstanceID;
void UnitySetupInstanceID(uint id) { unity_InstanceID = id; }
#undef UNITY_VERTEX_INPUT_INSTANCE_ID
#define UNITY_VERTEX_INPUT_INSTANCE_ID uint instanceID : SV_InstanceID;
#undef UNITY_GET_INSTANCE_ID
#define UNITY_GET_INSTANCE_ID(input) input.instanceID
#undef UNITY_SETUP_INSTANCE_ID
#define UNITY_SETUP_INSTANCE_ID(input) UnitySetupInstanceID(UNITY_GET_INSTANCE_ID(input))
#undef UNITY_TRANSFER_INSTANCE_ID
#define UNITY_TRANSFER_INSTANCE_ID(input, output) output.instanceID = UNITY_GET_INSTANCE_ID(input)
"#;

/// The render pipelines' instancing library's flag for any instancing path, which their
/// generated passes test to declare the instance ID input.
const SRP_INSTANCE_MACROS: &str =
    "#undef UNITY_ANY_INSTANCING_ENABLED\n#define UNITY_ANY_INSTANCING_ENABLED 1\n";

/// OpenGL 4.5 SPIR-V macro replacement for the DX9 `tex*` helpers in [`SAMPLERS`]: glslang's
/// `set_auto_combined_image_sampler(true)` combines `x.t` and `x.s` on direct global `sampler*_f`
/// references, whereas passing `sampler*_f` through a helper function leaves an uncombined
/// `OpTypeImage` inside `OpImageSampleExplicitLod`.
const SAMPLERS_TEX_MACROS_OPENGL: &str = "\
float _unbound_tex1dproj_u(float2 v) { return v.x / v.y; } float _unbound_tex1dproj_u(float4 v) { return v.x / v.w; }\n\
float2 _unbound_tex2dproj_uv(float3 v) { return v.xy / v.z; } float2 _unbound_tex2dproj_uv(float4 v) { return v.xy / v.w; }\n\
#define _UNBOUND_T1D_2(smp, coord) ((smp).t.Sample((smp).s, float2((coord), 0.5)))\n\
#define _UNBOUND_T1D_4(smp, coord, dx, dy) ((smp).t.SampleGrad((smp).s, float2((coord), 0.5), float2((dx), 0.0), float2((dy), 0.0)))\n\
#define _UNBOUND_T1D_PICK(_1, _2, _3, _4, M, ...) M\n\
#define tex1D(...) _UNBOUND_T1D_PICK(__VA_ARGS__, _UNBOUND_T1D_4, _, _UNBOUND_T1D_2)(__VA_ARGS__)\n\
#define tex1Dlod(smp, coord) ((smp).t.SampleLevel((smp).s, float2((coord).x, 0.5), (coord).w))\n\
#define tex1Dbias(smp, coord) ((smp).t.SampleBias((smp).s, float2((coord).x, 0.5), (coord).w))\n\
#define tex1Dgrad(smp, coord, dx, dy) ((smp).t.SampleGrad((smp).s, float2((coord), 0.5), float2((dx), 0.0), float2((dy), 0.0)))\n\
#define tex1Dproj(smp, coord) ((smp).t.Sample((smp).s, float2(_unbound_tex1dproj_u(coord), 0.5)))\n\
#define _UNBOUND_T2D_2(x, v) ((x).t.Sample((x).s, (v)))\n\
#define _UNBOUND_T2D_4(x, v, dx, dy) ((x).t.SampleGrad((x).s, (v), (dx), (dy)))\n\
#define _UNBOUND_T2D_PICK(_1, _2, _3, _4, M, ...) M\n\
#define tex2D(...) _UNBOUND_T2D_PICK(__VA_ARGS__, _UNBOUND_T2D_4, _, _UNBOUND_T2D_2)(__VA_ARGS__)\n\
#define tex2Dlod(x, v) ((x).t.SampleLevel((x).s, (v).xy, (v).w))\n\
#define tex2Dbias(x, v) ((x).t.SampleBias((x).s, (v).xy, (v).w))\n\
#define tex2Dgrad(x, v, dx, dy) ((x).t.SampleGrad((x).s, (v), (dx), (dy)))\n\
#define tex2Dproj(x, v) ((x).t.Sample((x).s, _unbound_tex2dproj_uv(v)))\n\
#define tex3D(x, v) ((x).t.Sample((x).s, (v)))\n\
#define tex3Dlod(x, v) ((x).t.SampleLevel((x).s, (v).xyz, (v).w))\n\
#define texCUBE(x, v) ((x).t.Sample((x).s, (v)))\n\
#define texCUBElod(x, v) ((x).t.SampleLevel((x).s, (v).xyz, (v).w))\n\
#define texCUBEbias(x, v) ((x).t.SampleBias((x).s, (v).xyz, (v).w))";

/// DX9-style samplers as texture-and-sampler pairs (glslang has no `sampler2D` for HLSL), the
/// way Unity's own DXC path emulates them; Unity's emulation is skipped (it names the struct
/// `sampler2D` on OpenGL, a glslang keyword). `sampler1D` wraps a 2D texture sampled at `v = 0.5`
/// (matches the Unity 6000.0.71f1 Editor, `tests/projects/shaderlab1d`).
const SAMPLERS_HEAD: &str = r#"
#define DXC_SAMPLER_COMPATIBILITY 1
struct sampler1D_f { Texture2D<float4> t; SamplerState s; };
struct sampler2D_f { Texture2D<float4> t; SamplerState s; };
struct sampler3D_f { Texture3D<float4> t; SamplerState s; };
struct samplerCUBE_f { TextureCube<float4> t; SamplerState s; };
#define sampler1D sampler1D_f
#define sampler2D sampler2D_f
#define sampler3D sampler3D_f
#define samplerCUBE samplerCUBE_f
#define sampler2D_half sampler2D_f
#define sampler2D_float sampler2D_f
#define samplerCUBE_half samplerCUBE_f
#define samplerCUBE_float samplerCUBE_f
"#;

const SAMPLERS_TAIL: &str = r#"
// abs of a matrix, which FXC takes per component: glslang's would be invalid SPIR-V (FAbs of a
// matrix type), so it goes row by row.
float2x2 abs(float2x2 m) { return float2x2(abs(m[0]), abs(m[1])); }
float2x3 abs(float2x3 m) { return float2x3(abs(m[0]), abs(m[1])); }
float2x4 abs(float2x4 m) { return float2x4(abs(m[0]), abs(m[1])); }
float3x2 abs(float3x2 m) { return float3x2(abs(m[0]), abs(m[1]), abs(m[2])); }
float3x3 abs(float3x3 m) { return float3x3(abs(m[0]), abs(m[1]), abs(m[2])); }
float3x4 abs(float3x4 m) { return float3x4(abs(m[0]), abs(m[1]), abs(m[2])); }
float4x2 abs(float4x2 m) { return float4x2(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
float4x3 abs(float4x3 m) { return float4x3(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
float4x4 abs(float4x4 m) { return float4x4(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
"#;

const SAMPLERS: &str = r#"
#define DXC_SAMPLER_COMPATIBILITY 1
struct sampler1D_f { Texture2D<float4> t; SamplerState s; };
struct sampler2D_f { Texture2D<float4> t; SamplerState s; };
struct sampler3D_f { Texture3D<float4> t; SamplerState s; };
struct samplerCUBE_f { TextureCube<float4> t; SamplerState s; };
#define sampler1D sampler1D_f
#define sampler2D sampler2D_f
#define sampler3D sampler3D_f
#define samplerCUBE samplerCUBE_f
#define sampler2D_half sampler2D_f
#define sampler2D_float sampler2D_f
#define samplerCUBE_half samplerCUBE_f
#define samplerCUBE_float samplerCUBE_f
float4 tex1D(sampler1D_f x, float v) { return x.t.Sample(x.s, float2(v, 0.5)); }
float4 tex1D(sampler1D_f x, float v, float dx, float dy) { return x.t.SampleGrad(x.s, float2(v, 0.5), float2(dx, 0.0), float2(dy, 0.0)); }
float4 tex1Dlod(sampler1D_f x, float4 v) { return x.t.SampleLevel(x.s, float2(v.x, 0.5), v.w); }
float4 tex1Dbias(sampler1D_f x, float4 v) { return x.t.SampleBias(x.s, float2(v.x, 0.5), v.w); }
float4 tex1Dgrad(sampler1D_f x, float v, float dx, float dy) { return x.t.SampleGrad(x.s, float2(v, 0.5), float2(dx, 0.0), float2(dy, 0.0)); }
float4 tex1Dproj(sampler1D_f x, float2 v) { return x.t.Sample(x.s, float2(v.x / v.y, 0.5)); }
float4 tex1Dproj(sampler1D_f x, float4 v) { return x.t.Sample(x.s, float2(v.x / v.w, 0.5)); }
float4 tex2D(sampler2D_f x, float2 v) { return x.t.Sample(x.s, v); }
float4 tex2D(sampler2D_f x, float2 v, float2 dx, float2 dy) { return x.t.SampleGrad(x.s, v, dx, dy); }
float4 tex2Dlod(sampler2D_f x, float4 v) { return x.t.SampleLevel(x.s, v.xy, v.w); }
float4 tex2Dbias(sampler2D_f x, float4 v) { return x.t.SampleBias(x.s, v.xy, v.w); }
float4 tex2Dgrad(sampler2D_f x, float2 v, float2 dx, float2 dy) { return x.t.SampleGrad(x.s, v, dx, dy); }
float4 tex2Dproj(sampler2D_f x, float3 v) { return x.t.Sample(x.s, v.xy / v.z); }
float4 tex2Dproj(sampler2D_f x, float4 v) { return x.t.Sample(x.s, v.xy / v.w); }
float4 tex3D(sampler3D_f x, float3 v) { return x.t.Sample(x.s, v); }
float4 tex3Dlod(sampler3D_f x, float4 v) { return x.t.SampleLevel(x.s, v.xyz, v.w); }
float4 texCUBE(samplerCUBE_f x, float3 v) { return x.t.Sample(x.s, v); }
float4 texCUBElod(samplerCUBE_f x, float4 v) { return x.t.SampleLevel(x.s, v.xyz, v.w); }
float4 texCUBEbias(samplerCUBE_f x, float4 v) { return x.t.SampleBias(x.s, v.xyz, v.w); }
// abs of a matrix, which FXC takes per component: glslang's would be invalid SPIR-V (FAbs of a
// matrix type), so it goes row by row.
float2x2 abs(float2x2 m) { return float2x2(abs(m[0]), abs(m[1])); }
float2x3 abs(float2x3 m) { return float2x3(abs(m[0]), abs(m[1])); }
float2x4 abs(float2x4 m) { return float2x4(abs(m[0]), abs(m[1])); }
float3x2 abs(float3x2 m) { return float3x2(abs(m[0]), abs(m[1]), abs(m[2])); }
float3x3 abs(float3x3 m) { return float3x3(abs(m[0]), abs(m[1]), abs(m[2])); }
float3x4 abs(float3x4 m) { return float3x4(abs(m[0]), abs(m[1]), abs(m[2])); }
float4x2 abs(float4x2 m) { return float4x2(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
float4x3 abs(float4x3 m) { return float4x3(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
float4x4 abs(float4x4 m) { return float4x4(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
"#;

pub struct ShaderCompiler {
    settings: Settings,
    compiler: shaderc::Compiler,
    /// Compiled variants by program, keywords, linear space, and UAV storage texture formats.
    memory: HashMap<(Program, Vec<String>, bool, Vec<(u32, String)>), Arc<Compiled>>,
    pragmas: HashMap<(Program, bool), Pragmas>,
    pragma_lines: HashMap<Program, (Vec<preprocess::Pragma>, precache::Deps)>,
    compute_pragmas: HashMap<compute::ComputeProgram, (compute::ComputePragmas, precache::Deps)>,
    compute_keywords: HashMap<compute::ComputeProgram, (Vec<keywords::Declared>, precache::Deps)>,
    compute_workgroup_sizes:
        HashMap<(compute::ComputeProgram, String, Vec<String>), ([u32; 3], precache::Deps)>,
    compute_memory: HashMap<
        (
            compute::ComputeProgram,
            String,
            Vec<String>,
            Vec<(String, String)>,
        ),
        Arc<compute::CompiledKernel>,
    >,
    file_hashes: precache::FileHashCache,
    include_cache: precache::IncludeCache,
    /// Number of HLSL preprocessing runs performed by this compiler instance.
    preprocess_runs: std::sync::atomic::AtomicUsize,
    /// The shader files and requirement names warned of ([`ShaderCompiler::pragmas`]): each
    /// once per file, however many of its passes and variants read them.
    warned: HashSet<(PathBuf, String)>,
    /// The cache directory is claimed for this process ([`unbound_source_identity::claim`]).
    claimed: bool,
}

/// The device's framebuffer fetch define (Metal). With it every program also compiles with
/// [`FRAMEBUFFER_FETCH_ENABLED`], as in the macOS Editor (tests/projects/shadertargets
/// `fetch.Flags`); [`fetch`] takes the programs' fetch paths. (Metal's fallback,
/// `UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK`, compiles as it is: its framebuffer inputs read
/// `_UnityFBInput<i>`, the textures the render pipelines' inputs are bound to.)
const FRAMEBUFFER_FETCH_AVAILABLE: &str = "UNITY_FRAMEBUFFER_FETCH_AVAILABLE";
const FRAMEBUFFER_FETCH_ENABLED: &str = "UNITY_FRAMEBUFFER_FETCH_ENABLED";
/// The warning for a requirement name Unity does not know ([`targets::Requirements::unknown`]),
/// naming the shader file it was read from.
fn left_out_warning(file: &Path, what: &str) -> String {
    format!("{}: {what}: left out", file.display())
}

impl ShaderCompiler {
    /// A compiler; its cache entries go to the directory of this compiler's format and
    /// identity below `settings.cache_dir` ([`unbound_source_identity::keyed_dir`]).
    pub fn new(mut settings: Settings) -> Result<ShaderCompiler> {
        settings.cache_dir = settings
            .cache_dir
            .map(|dir| unbound_source_identity::keyed_dir(&dir, FORMAT_VERSION, COMPILER));
        Ok(ShaderCompiler {
            settings,
            compiler: shaderc::Compiler::new().context("starting glslang (shaderc)")?,
            memory: HashMap::new(),
            pragmas: HashMap::new(),
            pragma_lines: HashMap::new(),
            compute_pragmas: HashMap::new(),
            compute_keywords: HashMap::new(),
            compute_workgroup_sizes: HashMap::new(),
            compute_memory: HashMap::new(),
            file_hashes: precache::FileHashCache::default(),
            include_cache: precache::IncludeCache::default(),
            preprocess_runs: std::sync::atomic::AtomicUsize::new(0),
            warned: HashSet::new(),
            claimed: false,
        })
    }

    /// Number of HLSL preprocessing runs performed by this compiler instance.
    pub fn preprocess_runs(&self) -> usize {
        self.preprocess_runs
            .load(std::sync::atomic::Ordering::Relaxed)
    }

    /// The directory of this compiler's cache entries, claimed for the process on first use
    /// (marked used and held, its stale siblings pruned: [`unbound_source_identity::claim`]).
    pub(crate) fn cache_dir(&mut self) -> Option<PathBuf> {
        let dir = self.settings.cache_dir.clone()?;
        if !self.claimed {
            self.claimed = true;
            if let Err(e) = unbound_source_identity::claim(&dir) {
                tracing::debug!("claiming the shader cache {}: {e}", dir.display());
            }
        }
        Some(dir)
    }

    /// The program's pragmas (keyword sets, entry points), read once. A surface shader's are
    /// those of its generated pass.
    pub fn pragmas(&mut self, program: &Program, linear: bool) -> Result<Pragmas> {
        let key = (program.clone(), linear);
        if let Some(p) = self.pragmas.get(&key) {
            return Ok(p.clone());
        }
        let pre_path = self.cache_dir().map(|dir| {
            let pre_key = precache::pragmas_key(&self.settings, program, linear);
            dir.join(format!("p-{pre_key}.json"))
        });
        if let Some(path) = &pre_path
            && let Some(cached) = precache::read_json::<precache::CachedPragmas>(path)
            && self.file_hashes.deps_valid(&cached.deps)
        {
            self.warn_left_out(&program.file, &cached.pragmas.requirements.unknown);
            self.pragmas.insert(key, cached.pragmas.clone());
            return Ok(cached.pragmas);
        }
        let mut deps = precache::DepRecorder::default();
        let discovered = self.discover_tracked(program, linear, Some(&mut deps))?;
        let pragmas =
            self.finish_pragmas_tracked(key, program, linear, &discovered, Some(&mut deps))?;
        if let Some(path) = &pre_path {
            precache::write_json(
                path,
                &precache::CachedPragmas {
                    deps: deps.into_deps(),
                    pragmas: pragmas.clone(),
                },
            );
        }
        Ok(pragmas)
    }

    fn finish_pragmas(
        &mut self,
        key: (Program, bool),
        program: &Program,
        linear: bool,
        discovered: &[preprocess::Pragma],
    ) -> Result<Pragmas> {
        self.finish_pragmas_tracked(key, program, linear, discovered, None)
    }

    fn finish_pragmas_tracked(
        &mut self,
        key: (Program, bool),
        program: &Program,
        linear: bool,
        discovered: &[preprocess::Pragma],
        mut deps: Option<&mut precache::DepRecorder>,
    ) -> Result<Pragmas> {
        let mut pragmas = Pragmas::read(discovered);
        if let Some(words) = pragmas.surface.take() {
            let pass = surface::Surface::parse(&words)?.program(program, None);
            pragmas = Pragmas::read(&self.discover_tracked(&pass, linear, deps.as_deref_mut())?);
            pragmas.surface = Some(words);
        }
        self.warn_left_out(&program.file, &pragmas.requirements.unknown);
        self.pragmas.insert(key, pragmas.clone());
        Ok(pragmas)
    }

    /// Warns of the requirement names Unity does not know that `file` has not been warned of
    /// yet; returns how many it warned of.
    fn warn_left_out(&mut self, file: &Path, unknown: &[String]) -> usize {
        let mut warned = 0;
        for what in unknown {
            if self.warned.insert((file.to_path_buf(), what.clone())) {
                tracing::warn!("{}", left_out_warning(file, what));
                warned += 1;
            }
        }
        warned
    }

    /// A program's `#pragma` lines after preprocessing (active branches, `#include_with_pragmas`
    /// files), for its keyword declarations ([`keywords`]). Cached in memory and, when
    /// `settings.cache_dir` is set, on disk with full `#include` dependency validation; a missing
    /// include or preprocessing error is never cached.
    pub fn pragma_lines(&mut self, program: &Program) -> Result<Vec<preprocess::Pragma>> {
        self.pragma_lines_with_deps(program).map(|(p, _)| p)
    }

    /// Like [`ShaderCompiler::pragma_lines`], also returning the resolved `#include` dependency
    /// closure and absent higher-priority candidates for callers that build higher-level caches.
    pub fn pragma_lines_with_deps(
        &mut self,
        program: &Program,
    ) -> Result<(Vec<preprocess::Pragma>, precache::Deps)> {
        if let Some(hit) = self.pragma_lines.get(program) {
            return Ok(hit.clone());
        }
        let pre_path = self.cache_dir().map(|dir| {
            let pre_key = precache::pragma_lines_key(&self.settings, program);
            dir.join(format!("pl-{pre_key}.json"))
        });
        if let Some(path) = &pre_path
            && let Some(cached) = precache::read_json::<precache::CachedPragmaLines>(path)
            && self.file_hashes.deps_valid(&cached.deps)
        {
            let entry = (cached.pragmas, cached.deps);
            self.pragma_lines.insert(program.clone(), entry.clone());
            return Ok(entry);
        }
        let mut deps = precache::DepRecorder::default();
        let pragmas = self.discover_tracked(program, true, Some(&mut deps))?;
        let deps = deps.into_deps();
        if let Some(path) = &pre_path {
            precache::write_json(
                path,
                &precache::CachedPragmaLines {
                    deps: deps.clone(),
                    pragmas: pragmas.clone(),
                },
            );
        }
        let entry = (pragmas, deps);
        self.pragma_lines.insert(program.clone(), entry.clone());
        Ok(entry)
    }

    /// Whether a surface shader's lighting model supports Deferred shading (built-in lighting
    /// models or a `Lighting<Model>_Deferred` function in the preprocessed program), along with
    /// the include dependencies read to decide it.
    pub fn surface_has_deferred_lighting_with_deps(
        &self,
        program: &Program,
        model: &str,
    ) -> Result<(bool, precache::Deps)> {
        if keywords::is_builtin_deferred_lighting_model(model) {
            return Ok((true, precache::Deps::default()));
        }
        let mut deps = precache::DepRecorder::default();
        let variant = targets::Requirements::default().variant(&[], self.settings.device);
        let defines = self.defines(program, &[], &[], &variant, true, "SHADER_STAGE_VERTEX");
        let out = self.preprocess_with_options_tracked(
            program,
            &defines,
            true,
            false,
            false,
            Some(&mut deps),
        )?;
        let found = keywords::source_has_deferred_lighting(&out.text, model);
        Ok((found, deps.into_deps()))
    }

    /// A program's active `#pragma` lines under its own `#pragma target`: read with the default
    /// target, then again with the target they name. An `#error` in code that tests
    /// `SHADER_TARGET` before the pragma (URP's FSR include under `#pragma target 4.5`) does
    /// not stop the reading; compiling the variant still fails on an active one.
    fn discover_tracked(
        &self,
        program: &Program,
        linear: bool,
        deps: Option<&mut precache::DepRecorder>,
    ) -> Result<Vec<preprocess::Pragma>> {
        self.discover_output_tracked(program, linear, deps)
            .map(|out| out.pragmas)
    }

    fn discover_output(&self, program: &Program, linear: bool) -> Result<preprocess::Output> {
        self.discover_output_tracked(program, linear, None)
    }

    fn discover_output_tracked(
        &self,
        program: &Program,
        linear: bool,
        mut deps: Option<&mut precache::DepRecorder>,
    ) -> Result<preprocess::Output> {
        let mut read = |requirements: &targets::Requirements| {
            let variant = requirements.variant(&[], self.settings.device);
            let defines = self.defines(program, &[], &[], &variant, linear, "SHADER_STAGE_VERTEX");
            self.preprocess_with_options_tracked(
                program,
                &defines,
                true,
                false,
                true,
                deps.as_deref_mut(),
            )
        };
        let unread = targets::Requirements::default();
        let out = read(&unread)?;
        let requirements = Pragmas::read(&out.pragmas).requirements;
        if requirements.variant(&[], self.settings.device)
            == unread.variant(&[], self.settings.device)
        {
            return Ok(out);
        }
        read(&requirements)
    }

    /// The variant of `program` a material with `keywords` enabled draws with.
    pub fn compile(
        &mut self,
        program: &Program,
        keywords: &[String],
        linear: bool,
    ) -> Result<Arc<Compiled>> {
        self.compile_with_uav_formats(program, keywords, linear, &[])
    }

    /// Like [`compile`], specializing fragment `RWTexture*` storage textures bound to UAV
    /// registers (`register(uN)`) to the actual bound texture formats.
    pub fn compile_with_uav_formats(
        &mut self,
        program: &Program,
        keywords: &[String],
        linear: bool,
        uav_texture_formats: &[(u32, String)],
    ) -> Result<Arc<Compiled>> {
        let pragmas = self.pragmas(program, linear)?;
        if let Some(what) = &pragmas.unsupported {
            bail!("{what} programs are not supported (Unbound compiles vertex/fragment programs)");
        }
        let vertex_entry = pragmas
            .vertex
            .clone()
            .ok_or_else(|| anyhow!("no #pragma vertex"))?;
        let fragment_entry = pragmas
            .fragment
            .clone()
            .ok_or_else(|| anyhow!("no #pragma fragment"))?;
        let hull_entry = pragmas.hull.clone();
        let domain_entry = pragmas.domain.clone();
        let geometry_entry = pragmas.geometry.clone();
        let has_extra_stages =
            hull_entry.is_some() || domain_entry.is_some() || geometry_entry.is_some();
        if hull_entry.is_some() != domain_entry.is_some() {
            bail!("tessellation requires both #pragma hull and #pragma domain");
        }
        if has_extra_stages && self.settings.device == unbound_graphics::GraphicsDevice::Metal {
            bail!("geometry/tessellation stages are not supported on Metal");
        }
        let mut selected = pragmas.select(keywords);
        if keywords.iter().any(|k| k == MESH_INSTANCE_REPLAY) {
            selected.push(MESH_INSTANCE_REPLAY.into());
        }
        if keywords.iter().any(|k| k == GPU_INSTANCING_BATCH)
            && selected.iter().any(|k| k == "INSTANCING_ON")
        {
            selected.push(GPU_INSTANCING_BATCH.into());
        }
        let fetch_multisampled = keywords.iter().any(|k| k == FETCH_MULTISAMPLED);
        if fetch_multisampled {
            selected.push(FETCH_MULTISAMPLED.into());
        }
        let mut uav_formats = uav_texture_formats.to_vec();
        uav_formats.sort();
        let key = (
            program.clone(),
            selected.clone(),
            linear,
            uav_formats.clone(),
        );
        if let Some(c) = self.memory.get(&key) {
            return Ok(c.clone());
        }
        let variant = pragmas
            .requirements
            .variant(&selected, self.settings.device);
        if let Some(feature) = variant.missing {
            bail!(
                "the variant requires `{feature}`: the Unity Editor draws such a variant with the error shader"
            );
        }
        let cache_dir = self.cache_dir();
        let empty_pre_path = cache_dir.as_ref().map(|dir| {
            let pre_key = precache::graphics_key(
                &self.settings,
                program,
                &selected,
                linear,
                &[],
                &pragmas,
                &variant,
            );
            dir.join(format!("g-{pre_key}.json"))
        });
        let uav_pre_path = if uav_formats.is_empty() {
            None
        } else {
            cache_dir.as_ref().map(|dir| {
                let pre_key = precache::graphics_key(
                    &self.settings,
                    program,
                    &selected,
                    linear,
                    &uav_formats,
                    &pragmas,
                    &variant,
                );
                dir.join(format!("g-{pre_key}.json"))
            })
        };
        if let Some(dir) = &cache_dir {
            let hit = empty_pre_path
                .as_deref()
                .and_then(precache::read_json::<precache::CachedGraphicsIndex>)
                .filter(|idx| {
                    (uav_formats.is_empty() || !idx.has_rw_texture)
                        && self.file_hashes.deps_valid(&idx.deps)
                })
                .or_else(|| {
                    uav_pre_path
                        .as_deref()
                        .and_then(precache::read_json::<precache::CachedGraphicsIndex>)
                        .filter(|idx| self.file_hashes.deps_valid(&idx.deps))
                });
            if let Some(index) = hit
                && let Some(compiled) = precache::read_json::<Compiled>(
                    &dir.join(format!("{}.json", index.compiled_hash)),
                )
            {
                if compiled.framebuffer_fetch != 0
                    && self
                        .warned
                        .insert((program.file.clone(), FRAMEBUFFER_FETCH_AVAILABLE.into()))
                {
                    tracing::warn!(
                        "{}: the program reads its color targets (framebuffer fetch): Unbound copies \
                         them before each of its draws, so triangles of one draw that overlap read the \
                         color from before the draw (Metal's read what the earlier ones wrote)",
                        program.file.display()
                    );
                }
                let compiled = Arc::new(compiled);
                if !index.has_rw_texture && !uav_formats.is_empty() {
                    let ek = (key.0.clone(), selected.clone(), linear, Vec::new());
                    self.memory.insert(ek, compiled.clone());
                }
                self.memory.insert(key, compiled.clone());
                return Ok(compiled);
            }
        }

        let mut deps = precache::DepRecorder::default();
        let generated;
        let program = match &pragmas.surface {
            Some(words) => {
                // The pass is generated for the variant's code, as Unity analyses each variant.
                let surface = surface::Surface::parse(words)?;
                let probe = surface.program(program, None);
                let defines = self.defines(
                    &probe,
                    &selected,
                    &pragmas.instancing_options,
                    &variant,
                    linear,
                    "SHADER_STAGE_FRAGMENT",
                );
                let text = self
                    .preprocess_tracked(&probe, &defines, Some(&mut deps))?
                    .text;
                let analysis = surface
                    .analyse(&text)
                    .with_context(|| format!("surface shader {}", program.file.display()))?;
                generated = surface.program(program, Some(&analysis));
                &generated
            }
            None => program,
        };
        let vertex_defines = self.defines(
            program,
            &selected,
            &pragmas.instancing_options,
            &variant,
            linear,
            "SHADER_STAGE_VERTEX",
        );
        let fragment_defines = self.defines(
            program,
            &selected,
            &pragmas.instancing_options,
            &variant,
            linear,
            "SHADER_STAGE_FRAGMENT",
        );
        let opengl_tex_macros = has_extra_stages && self.settings.opengl_shading_language;
        let (vertex, hull_pp, domain_pp, geometry_pp, fragment) = if !has_extra_stages {
            let (v_res, f_res) = rayon::join(
                || {
                    let mut d = precache::DepRecorder::default();
                    let r = self.preprocess_stage_tracked(
                        program,
                        &vertex_defines,
                        opengl_tex_macros,
                        Some(&mut d),
                    );
                    (r, d)
                },
                || {
                    let mut d = precache::DepRecorder::default();
                    let r = self.preprocess_stage_tracked(
                        program,
                        &fragment_defines,
                        opengl_tex_macros,
                        Some(&mut d),
                    );
                    (r, d)
                },
            );
            let vertex = v_res.0?;
            let fragment = f_res.0?;
            deps.merge(&v_res.1.into_deps());
            deps.merge(&f_res.1.into_deps());
            (vertex, None, None, None, fragment)
        } else {
            let vertex = self.preprocess_stage_tracked(
                program,
                &vertex_defines,
                opengl_tex_macros,
                Some(&mut deps),
            )?;
            let hull_pp = match hull_entry.as_deref() {
                Some(_) => {
                    let d = self.defines(
                        program,
                        &selected,
                        &pragmas.instancing_options,
                        &variant,
                        linear,
                        "SHADER_STAGE_HULL",
                    );
                    Some(self.preprocess_stage_tracked(
                        program,
                        &d,
                        opengl_tex_macros,
                        Some(&mut deps),
                    )?)
                }
                None => None,
            };
            let domain_pp = match domain_entry.as_deref() {
                Some(_) => {
                    let d = self.defines(
                        program,
                        &selected,
                        &pragmas.instancing_options,
                        &variant,
                        linear,
                        "SHADER_STAGE_DOMAIN",
                    );
                    Some(self.preprocess_stage_tracked(
                        program,
                        &d,
                        opengl_tex_macros,
                        Some(&mut deps),
                    )?)
                }
                None => None,
            };
            let geometry_pp = match geometry_entry.as_deref() {
                Some(_) => {
                    let d = self.defines(
                        program,
                        &selected,
                        &pragmas.instancing_options,
                        &variant,
                        linear,
                        "SHADER_STAGE_GEOMETRY",
                    );
                    Some(self.preprocess_stage_tracked(
                        program,
                        &d,
                        opengl_tex_macros,
                        Some(&mut deps),
                    )?)
                }
                None => None,
            };
            let fragment = self.preprocess_stage_tracked(
                program,
                &fragment_defines,
                opengl_tex_macros,
                Some(&mut deps),
            )?;
            (vertex, hull_pp, domain_pp, geometry_pp, fragment)
        };
        let mut instanced_set = vertex.instanced_properties.clone();
        for pp in [&hull_pp, &domain_pp, &geometry_pp].into_iter().flatten() {
            instanced_set.extend(pp.instanced_properties.iter().cloned());
        }
        instanced_set.extend(fragment.instanced_properties.iter().cloned());
        let mut instanced_properties: Vec<_> = instanced_set.into_iter().collect();
        instanced_properties.sort();
        let mesh_instance_stride = vertex
            .instanced_buffer_sizes
            .values()
            .chain(
                [&hull_pp, &domain_pp, &geometry_pp]
                    .into_iter()
                    .flatten()
                    .flat_map(|pp| pp.instanced_buffer_sizes.values()),
            )
            .chain(fragment.instanced_buffer_sizes.values())
            .try_fold(0u32, |max, size| {
                size.map(|size| max.max(size.div_ceil(16) * 16))
            });
        let options: Vec<_> = vertex
            .pragmas
            .iter()
            .filter(|p| p.words.first().is_some_and(|w| w == "instancing_options"))
            .flat_map(|p| p.words.iter().skip(1))
            .collect();
        let mesh_instance_uniform_scaling =
            options.iter().any(|w| w.as_str() == "assumeuniformscaling");
        let mesh_instance_max_count = options.iter().find_map(|w| {
            w.strip_prefix("forcemaxcount:")
                .and_then(|n| n.parse::<u32>().ok())
        });
        // Only a device with framebuffer fetch takes an `inout` color target.
        let fetches = self
            .settings
            .platform_defines
            .iter()
            .any(|k| k == FRAMEBUFFER_FETCH_AVAILABLE);
        let vertex_source = vertex.text;
        let (fragment_source, framebuffer_fetch) = if fetches {
            fetch::rewrite(&fragment.text, &fragment_entry, fetch_multisampled)
                .with_context(|| program.file.display().to_string())?
        } else {
            (fragment.text, 0)
        };
        if framebuffer_fetch != 0
            && self
                .warned
                .insert((program.file.clone(), FRAMEBUFFER_FETCH_AVAILABLE.into()))
        {
            tracing::warn!(
                "{}: the program reads its color targets (framebuffer fetch): Unbound copies \
                 them before each of its draws, so triangles of one draw that overlap read the \
                 color from before the draw (Metal's read what the earlier ones wrote)",
                program.file.display()
            );
        }

        let has_rw_texture = fragment_source.contains("RWTexture")
            || vertex_source.contains("RWTexture")
            || hull_pp
                .as_ref()
                .is_some_and(|p| p.text.contains("RWTexture"))
            || domain_pp
                .as_ref()
                .is_some_and(|p| p.text.contains("RWTexture"))
            || geometry_pp
                .as_ref()
                .is_some_and(|p| p.text.contains("RWTexture"));
        let effective_uav_formats: Vec<(u32, String)> = if has_rw_texture {
            uav_formats.clone()
        } else {
            Vec::new()
        };
        let effective_key = if effective_uav_formats.len() != uav_formats.len() {
            let ek = (
                key.0.clone(),
                selected.clone(),
                linear,
                effective_uav_formats.clone(),
            );
            if let Some(c) = self.memory.get(&ek) {
                let c = c.clone();
                self.memory.insert(key, c.clone());
                return Ok(c);
            }
            Some(ek)
        } else {
            None
        };

        let hash = {
            let mut h = cache_key_hasher();
            h.update(b"native-sampler-lod-bias-v1");
            // The device's clip space is fitted after compiling.
            h.update(self.settings.device.name().as_bytes());
            h.update(&[self.settings.opengl_shading_language as u8]);
            for part in [
                vertex_source.as_str(),
                hull_pp.as_ref().map_or("", |p| p.text.as_str()),
                domain_pp.as_ref().map_or("", |p| p.text.as_str()),
                geometry_pp.as_ref().map_or("", |p| p.text.as_str()),
                fragment_source.as_str(),
                vertex_entry.as_str(),
                hull_entry.as_deref().unwrap_or(""),
                domain_entry.as_deref().unwrap_or(""),
                geometry_entry.as_deref().unwrap_or(""),
                fragment_entry.as_str(),
            ] {
                h.update(&(part.len() as u64).to_le_bytes());
                h.update(part.as_bytes());
            }
            h.update(selected.join(" ").as_bytes());
            h.update(instanced_properties.join(" ").as_bytes());
            h.update(format!("{mesh_instance_stride:?}/{mesh_instance_uniform_scaling}/{mesh_instance_max_count:?}").as_bytes());
            h.update(&(effective_uav_formats.len() as u64).to_le_bytes());
            for (reg, fmt) in &effective_uav_formats {
                h.update(&reg.to_le_bytes());
                h.update(&(fmt.len() as u64).to_le_bytes());
                h.update(fmt.as_bytes());
            }
            h.finalize().to_hex().to_string()
        };
        let index_path = if has_rw_texture && !uav_formats.is_empty() {
            uav_pre_path.as_deref()
        } else {
            empty_pre_path.as_deref()
        };
        let cached = cache_dir.as_ref().map(|d| d.join(format!("{hash}.json")));
        if let Some(path) = &cached
            && let Ok(text) = std::fs::read_to_string(path)
            && let Ok(compiled) = serde_json::from_str::<Compiled>(&text)
        {
            if let Some(pre) = index_path {
                precache::write_json(
                    pre,
                    &precache::CachedGraphicsIndex {
                        deps: deps.into_deps(),
                        compiled_hash: hash,
                        has_rw_texture,
                    },
                );
            }
            let compiled = Arc::new(compiled);
            if let Some(ek) = effective_key {
                self.memory.insert(ek, compiled.clone());
            }
            self.memory.insert(key, compiled.clone());
            return Ok(compiled);
        }

        let mut compiled = if has_extra_stages {
            let opengl_spv = self.settings.opengl_shading_language;
            // Neither OpenGL Core (bottom-up RT, gl_Position.y unflipped) nor Vulkan (wgpu's
            // negative-height viewport already maps WebGPU Y-up NDC to Vulkan's Y-down framebuffer,
            // matching `fit::ClipSpace::Renderer`) should invert clip-space Y.
            let vertex_spv = self.glslang_stage(
                &vertex_source,
                shaderc::ShaderKind::Vertex,
                &vertex_entry,
                &program.file,
                opengl_spv,
            )?;
            let hull_spv = match (hull_pp.as_ref(), hull_entry.as_deref()) {
                (Some(pp), Some(entry)) => Some((
                    self.glslang_stage(
                        &pp.text,
                        shaderc::ShaderKind::TessControl,
                        entry,
                        &program.file,
                        opengl_spv,
                    )?,
                    entry,
                    pp.text.as_str(),
                )),
                _ => None,
            };
            let domain_spv = match (domain_pp.as_ref(), domain_entry.as_deref()) {
                (Some(pp), Some(entry)) => Some((
                    self.glslang_stage(
                        &pp.text,
                        shaderc::ShaderKind::TessEvaluation,
                        entry,
                        &program.file,
                        opengl_spv,
                    )?,
                    entry,
                )),
                _ => None,
            };
            let geometry_spv = match (geometry_pp.as_ref(), geometry_entry.as_deref()) {
                (Some(pp), Some(entry)) => Some((
                    self.glslang_stage(
                        &pp.text,
                        shaderc::ShaderKind::Geometry,
                        entry,
                        &program.file,
                        opengl_spv,
                    )?,
                    entry,
                )),
                _ => None,
            };
            let fragment_spv = self.glslang_stage(
                &fragment_source,
                shaderc::ShaderKind::Fragment,
                &fragment_entry,
                &program.file,
                opengl_spv,
            )?;
            let mut all_uav_regs = uav_registers(&vertex_source);
            for pp in [&hull_pp, &domain_pp, &geometry_pp].into_iter().flatten() {
                all_uav_regs.extend(uav_registers(&pp.text));
            }
            all_uav_regs.extend(uav_registers(&fragment_source));
            stages::fit_stages(
                (&vertex_spv, &vertex_entry),
                hull_spv.as_ref().map(|(w, e, s)| (w.as_slice(), *e, *s)),
                domain_spv.as_ref().map(|(w, e)| (w.as_slice(), *e)),
                geometry_spv.as_ref().map(|(w, e)| (w.as_slice(), *e)),
                (&fragment_spv, &fragment_entry),
                &all_uav_regs,
                &effective_uav_formats,
                self.settings.device.named_samplers(),
                opengl_spv,
            )?
        } else {
            let (vertex_spv, fragment_spv) = rayon::join(
                || {
                    self.glslang(
                        &vertex_source,
                        shaderc::ShaderKind::Vertex,
                        &vertex_entry,
                        &program.file,
                    )
                },
                || {
                    self.glslang(
                        &fragment_source,
                        shaderc::ShaderKind::Fragment,
                        &fragment_entry,
                        &program.file,
                    )
                },
            );
            let vertex_spv = vertex_spv?;
            let fragment_spv = fragment_spv?;
            fit::fit(
                &vertex_spv,
                &fragment_spv,
                &uav_registers(&fragment_source),
                &effective_uav_formats,
                fit::ClipSpace::of(self.settings.device.conventions()),
                self.settings.device.named_samplers(),
                self.settings.opengl_shading_language,
            )?
        };
        compiled.keywords = selected;
        compiled.framebuffer_fetch = framebuffer_fetch;
        compiled.instanced_properties = instanced_properties;
        compiled.mesh_instance_stride = mesh_instance_stride;
        compiled.mesh_instance_uniform_scaling = mesh_instance_uniform_scaling;
        compiled.mesh_instance_max_count = mesh_instance_max_count;
        if let Some(path) = &cached {
            if let Some(dir) = path.parent() {
                let _ = std::fs::create_dir_all(dir);
            }
            let temp = path.with_extension(format!("{}.tmp", std::process::id()));
            if std::fs::write(&temp, serde_json::to_vec(&compiled)?).is_ok() {
                let _ = std::fs::rename(&temp, path);
                if let Some(pre) = index_path {
                    precache::write_json(
                        pre,
                        &precache::CachedGraphicsIndex {
                            deps: deps.into_deps(),
                            compiled_hash: hash,
                            has_rw_texture,
                        },
                    );
                }
            }
        }
        let compiled = Arc::new(compiled);
        if let Some(ek) = effective_key {
            self.memory.insert(ek, compiled.clone());
        }
        self.memory.insert(key, compiled.clone());
        Ok(compiled)
    }

    fn defines(
        &self,
        program: &Program,
        keywords: &[String],
        instancing_options: &[String],
        variant: &targets::Variant,
        linear: bool,
        stage: &str,
    ) -> Vec<(String, String)> {
        let mut d: Vec<(String, String)> = [
            (self.settings.device.shader_api(), "1"),
            ("UNITY_COMPILER_HLSL", "1"),
            ("UNITY_COMPILER_HLSLCC", "1"),
            ("UNITY_ENABLE_REFLECTION_BUFFERS", "1"),
        ]
        .iter()
        .map(|(k, v)| (k.to_string(), v.to_string()))
        .collect();
        d.extend(
            self.settings
                .platform_defines
                .iter()
                .map(|k| (k.clone(), "1".to_string())),
        );
        if self
            .settings
            .platform_defines
            .iter()
            .any(|k| k == FRAMEBUFFER_FETCH_AVAILABLE)
        {
            d.push((FRAMEBUFFER_FETCH_ENABLED.into(), "1".into()));
        }
        d.extend(variant.defines());
        d.push((
            "UNITY_VERSION".into(),
            self.settings.unity_version.to_string(),
        ));
        d.push((stage.into(), "1".into()));
        if !linear {
            d.push(("UNITY_COLORSPACE_GAMMA".into(), "1".into()));
        }
        if let Some(mode) = &program.light_mode {
            let pass = match mode.to_ascii_lowercase().as_str() {
                "forwardbase" => Some("UNITY_PASS_FORWARDBASE"),
                "forwardadd" => Some("UNITY_PASS_FORWARDADD"),
                "shadowcaster" => Some("UNITY_PASS_SHADOWCASTER"),
                "deferred" => Some("UNITY_PASS_DEFERRED"),
                "meta" => Some("UNITY_PASS_META"),
                "prepassbase" => Some("UNITY_PASS_PREPASSBASE"),
                "prepassfinal" => Some("UNITY_PASS_PREPASSFINAL"),
                _ => None,
            };
            if let Some(pass) = pass {
                d.push((pass.into(), "1".into()));
            }
        }
        for k in keywords {
            d.push((k.clone(), "1".into()));
        }
        if keywords.iter().any(|k| k == GPU_INSTANCING_BATCH) {
            d.push((
                "UNITY_FORCE_MAX_INSTANCE_COUNT".into(),
                GPU_INSTANCING_MAX_COUNT.to_string(),
            ));
            // Match Unity's `UnityInstancing` headers for `#pragma instancing_options`:
            // `nomatrices` keeps `unity_ObjectToWorld` per-draw instead of indexing a matrix
            // array; `assumeuniformscaling` omits `unity_WorldToObjectArray` and enables direct
            // uniform-scale normal transforms.
            if instancing_options.iter().any(|o| o == "nomatrices") {
                d.push(("UNITY_DONT_INSTANCE_OBJECT_MATRICES".into(), "1".into()));
            }
            if instancing_options
                .iter()
                .any(|o| o == "assumeuniformscaling")
            {
                d.push(("UNITY_ASSUME_UNIFORM_SCALING".into(), "1".into()));
            }
        }
        d
    }

    fn preprocess(
        &self,
        program: &Program,
        defines: &[(String, String)],
    ) -> Result<preprocess::Output> {
        self.preprocess_tracked(program, defines, None)
    }

    pub(crate) fn preprocess_tracked(
        &self,
        program: &Program,
        defines: &[(String, String)],
        deps: Option<&mut precache::DepRecorder>,
    ) -> Result<preprocess::Output> {
        self.preprocess_with_options_tracked(program, defines, false, false, false, deps)
    }

    pub(crate) fn preprocess_pragmas_only_tracked(
        &self,
        program: &Program,
        defines: &[(String, String)],
        deps: Option<&mut precache::DepRecorder>,
    ) -> Result<preprocess::Output> {
        self.preprocess_with_options_tracked(program, defines, false, false, true, deps)
    }

    fn preprocess_stage_tracked(
        &self,
        program: &Program,
        defines: &[(String, String)],
        opengl_tex_macros: bool,
        deps: Option<&mut precache::DepRecorder>,
    ) -> Result<preprocess::Output> {
        self.preprocess_with_options_tracked(
            program,
            defines,
            false,
            opengl_tex_macros,
            false,
            deps,
        )
    }

    fn preprocess_with_options_tracked(
        &self,
        program: &Program,
        defines: &[(String, String)],
        defer_errors: bool,
        opengl_tex_macros: bool,
        pragmas_only: bool,
        deps: Option<&mut precache::DepRecorder>,
    ) -> Result<preprocess::Output> {
        self.preprocess_runs
            .fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        let includes = &self.settings.includes;
        let include_cache = &self.include_cache;
        let root = program.file.parent();
        let replay = defines.iter().any(|(k, _)| k == MESH_INSTANCE_REPLAY);
        let tracked = std::cell::RefCell::new(deps);
        let resolve = |dir: Option<&Path>, name: &str| {
            let (path, parsed) = {
                let mut guard = tracked.borrow_mut();
                resolve_include_parsed(
                    includes,
                    include_cache,
                    root,
                    dir,
                    name,
                    guard.as_deref_mut(),
                )?
            };
            // The instancing library, built-in or the render pipelines', is read without
            // instancing (its instanced properties are plain per-draw uniforms), then the
            // replay's instance ID macros follow.
            let srp = name.ends_with("/UnityInstancing.hlsl");
            let parsed = if replay && (name == "UnityInstancing.cginc" || srp) {
                let any = if srp { SRP_INSTANCE_MACROS } else { "" };
                include_cache.get_replay_wrapped(&path, &parsed.hash, srp, |text| {
                    format!(
                        "#ifndef UNBOUND_REPLAY_INSTANCING_INCLUDED\n#define UNBOUND_REPLAY_INSTANCING_INCLUDED\n#undef INSTANCING_ON\n{text}\n{MESH_INSTANCE_MACROS}{any}\n#endif\n"
                    )
                })?
            } else {
                parsed
            };
            Some((path, parsed))
        };
        let mut pp = preprocess::Preprocessor::new_parsed(&resolve);
        if defer_errors {
            pp.defer_errors();
        }
        if pragmas_only {
            pp.pragmas_only();
        }
        if self.settings.device.subpass_inputs() {
            for definition in FRAMEBUFFER_INPUT_MACROS {
                pp.provide(definition)?;
            }
        }
        for (k, v) in defines {
            pp.define(k, v);
        }
        if self.settings.device.coarse_derivatives() {
            pp.define("ddx", "ddx_coarse");
            pp.define("ddy", "ddy_coarse");
            // `fwidth` is `abs(ddx(x)) + abs(ddy(x))`, which Shader Model 5 compiles from the same
            // coarse derivatives (it has no instruction of its own).
            pp.provide(COARSE_FWIDTH)?;
        }
        let mut source = if opengl_tex_macros {
            let mut s = String::with_capacity(
                SAMPLERS_HEAD.len() + SAMPLERS_TEX_MACROS_OPENGL.len() + SAMPLERS_TAIL.len(),
            );
            s.push_str(SAMPLERS_HEAD);
            s.push_str(SAMPLERS_TEX_MACROS_OPENGL);
            s.push('\n');
            s.push_str(SAMPLERS_TAIL);
            s
        } else {
            String::from(SAMPLERS)
        };
        if self.settings.device.compiler_precision_types() {
            source.push_str(PRECISION_TYPES);
        }
        // As the Editor's: `UnityObjectToClipPos` works in a CG program (or its CGINCLUDE) that
        // includes nothing, `UnityObjectToWorldNormal` (UnityCG) does not (measured, 6000.0).
        if program.cg {
            source.push_str(
                "#include \"HLSLSupport.cginc\"\n#include \"UnityShaderVariables.cginc\"\n\
                 #include \"UnityShaderUtilities.cginc\"\n",
            );
        }
        // The program's own lines start after a marker, so errors can name them.
        source.push_str(&program.source);
        let mut out = pp
            .run(&source, Some(&program.file))
            .with_context(|| format!("preprocessing {}", program.file.display()))?;
        // With fetch enabled HLSLSupport renames color semantics: every reader of the text
        // (surface analysis, the compilers) gets them by their usual names.
        if defines.iter().any(|(k, _)| k == FRAMEBUFFER_FETCH_ENABLED) {
            out.text = fetch::semantics(&out.text);
        }
        // UnityInstancing declares empty `UnityInstancing_PerDraw*` struct-array cbuffers when
        // options such as `nomatrices` or `nolightmap` disable all fields in a block; glslang
        // emits such empty block arrays without `ArrayStride`, failing SPIR-V validation.
        if defines.iter().any(|(k, _)| k == GPU_INSTANCING_BATCH) {
            out.text = strip_empty_instancing_cbuffers(out.text);
        }
        Ok(out)
    }

    fn glslang(
        &self,
        source: &str,
        kind: shaderc::ShaderKind,
        entry: &str,
        file: &Path,
    ) -> Result<Vec<u32>> {
        self.glslang_stage(source, kind, entry, file, false)
    }

    fn glslang_stage(
        &self,
        source: &str,
        kind: shaderc::ShaderKind,
        entry: &str,
        file: &Path,
        opengl_spv: bool,
    ) -> Result<Vec<u32>> {
        let mut o = shaderc::CompileOptions::new().context("glslang options")?;
        o.set_source_language(shaderc::SourceLanguage::HLSL);
        o.set_auto_bind_uniforms(true);
        o.set_auto_map_locations(true);
        o.set_hlsl_functionality1(true);
        o.set_hlsl_io_mapping(true);
        // Names survive (textures and uniforms are matched by name); drivers optimize anyway.
        o.set_optimization_level(shaderc::OptimizationLevel::Zero);
        if opengl_spv {
            o.set_target_env(
                shaderc::TargetEnv::OpenGL,
                shaderc::EnvVersion::OpenGL4_5 as u32,
            );
            o.set_auto_combined_image_sampler(true);
        } else {
            o.set_target_env(
                shaderc::TargetEnv::Vulkan,
                shaderc::EnvVersion::Vulkan1_1 as u32,
            );
        }
        o.set_suppress_warnings();
        // Before either compile: glslang folds an integer literal cast to a float matrix into
        // another constant from one compile to the next ([`matrix_casts`]).
        let source_cow = matrix_casts::matrix_literal_casts(source);
        let source = source_cow.as_ref();
        let name = file
            .file_name()
            .map_or("shader".into(), |n| n.to_string_lossy().to_string());
        // Macros expanded once: skip shaderc's C++ preprocessor when our preprocessor already
        // stripped comments, line continuations, and non-`#pragma` directives.
        let did_shaderc_preprocess = needs_shaderc_preprocess(source);
        let expanded: std::borrow::Cow<'_, str> = if did_shaderc_preprocess {
            std::borrow::Cow::Owned(
                self.compiler
                    .preprocess(source, &name, entry, Some(&o))
                    .map_err(|e| anyhow!("{}: {e}", stage_name(kind)))?
                    .as_text(),
            )
        } else {
            std::borrow::Cow::Borrowed(source)
        };
        // The rewrite with the first scope of `inout` parameters, then, for a program glslang
        // still rejects, with the second ([`inout_parameters::Scope`]): a program that compiles
        // with the first compiles as it did before the second existed. When glslang reports a
        // missing overload for a user-defined function, retry with truncating wrapper overloads
        // ([`truncating_overloads`]) before failing.
        let compile_with_truncation = |src: &str, err: &shaderc::Error| {
            let missing = truncating_overloads::missing_overload_names(&err.to_string());
            if missing.is_empty() {
                return None;
            }
            let widened = truncating_overloads::add_truncating_overloads(src, &missing);
            if widened == src {
                return None;
            }
            self.compiler
                .compile_into_spirv(&widened, kind, &name, entry, Some(&o))
                .ok()
        };
        let handle_fixed_error =
            |fixed: &str, e: shaderc::Error| -> Result<shaderc::CompilationArtifact> {
                if let Some(artifact) = compile_with_truncation(fixed, &e) {
                    return Ok(artifact);
                }
                let all = fxc_compatible_detail(&expanded, inout_parameters::Scope::All).text;
                if all.as_ref() == fixed {
                    dump_failed(fixed, &name, kind);
                    return Err(anyhow!("{}: {e}", stage_name(kind)));
                }
                self.compiler
                .compile_into_spirv(&all, kind, &name, entry, Some(&o))
                .or_else(|retried| {
                    if let Some(artifact) = compile_with_truncation(&all, &retried) {
                        return Ok(artifact);
                    }
                    dump_failed(fixed, &name, kind);
                    dump_failed(&all, &format!("{name}.inout"), kind);
                    Err(anyhow!(
                        "{}: {e}; with every scalar and vector `inout` parameter split: {retried}",
                        stage_name(kind)
                    ))
                })
            };
        let fixed_bools = fxc_compatible_detail(&expanded, inout_parameters::Scope::Bools);
        let fixed_is_same_as_source =
            !did_shaderc_preprocess && matches!(fixed_bools.text, std::borrow::Cow::Borrowed(_));
        let prefer_fixed = fixed_bools.must_rewrite || fixed_bools.has_rw_texture_member;
        let artifact = if fixed_bools.crashes {
            self.compiler
                .compile_into_spirv(&fixed_bools.text, kind, &name, entry, Some(&o))
                .or_else(|e| handle_fixed_error(&fixed_bools.text, e))?
        } else if prefer_fixed {
            match self
                .compiler
                .compile_into_spirv(&fixed_bools.text, kind, &name, entry, Some(&o))
                .or_else(|e| handle_fixed_error(&fixed_bools.text, e))
            {
                Ok(artifact) => artifact,
                Err(fixed_err) => self
                    .compiler
                    .compile_into_spirv(source, kind, &name, entry, Some(&o))
                    .map_err(|_| fixed_err)?,
            }
        } else if fixed_is_same_as_source {
            self.compiler
                .compile_into_spirv(source, kind, &name, entry, Some(&o))
                .or_else(|e| handle_fixed_error(source, e))?
        } else {
            match self
                .compiler
                .compile_into_spirv(source, kind, &name, entry, Some(&o))
            {
                Ok(artifact) => artifact,
                // Code FXC (Unity's compiler) accepts and glslang does not: compile again with
                // the macros expanded and those constructs rewritten.
                Err(_) => self
                    .compiler
                    .compile_into_spirv(&fixed_bools.text, kind, &name, entry, Some(&o))
                    .or_else(|e| handle_fixed_error(&fixed_bools.text, e))?,
            }
        };
        Ok(artifact.as_binary().to_vec())
    }

    /// Collects compiler diagnostics (unrecognized `#pragma` warnings and preprocess/HLSL compile
    /// errors) for a shader pass's default variant without running naga translation or disk caching.
    pub fn check_program(&mut self, program: &Program, linear: bool) -> Vec<Diagnostic> {
        let mut out = Vec::new();
        let discovered = match self.discover_output(program, linear) {
            Ok(pp) => pp,
            Err(e) => {
                let text = format!("{e:#}");
                let line = self.extract_preprocess_line(&text, &program.source, program.cg);
                out.push(Diagnostic {
                    message: first_line(&text),
                    details: text,
                    line,
                    is_warning: false,
                });
                return out;
            }
        };
        let preamble = self.source_preamble_lines(program.cg);
        for (raw_line, words) in &discovered.top_pragmas {
            let Some(directive) = words.first().map(String::as_str) else {
                continue;
            };
            if !is_known_unity_pragma(directive) {
                out.push(Diagnostic {
                    message: format!("Unrecognized #pragma directive: {directive}"),
                    details: String::new(),
                    line: raw_line.saturating_sub(preamble).max(1),
                    is_warning: true,
                });
            }
        }
        let key = (program.clone(), linear);
        let pragmas = if let Some(p) = self.pragmas.get(&key) {
            p.clone()
        } else {
            match self.finish_pragmas(key, program, linear, &discovered.pragmas) {
                Ok(p) => p,
                Err(e) => {
                    let text = format!("{e:#}");
                    let line = self.extract_preprocess_line(&text, &program.source, program.cg);
                    out.push(Diagnostic {
                        message: first_line(&text),
                        details: text,
                        line,
                        is_warning: false,
                    });
                    return out;
                }
            }
        };
        if pragmas.unsupported.is_some() {
            return out;
        }
        let selected = pragmas.select(&[]);
        let variant = pragmas
            .requirements
            .variant(&selected, self.settings.device);
        if variant.missing.is_some() {
            return out;
        }
        let stages = [
            (
                pragmas.vertex.as_deref(),
                shaderc::ShaderKind::Vertex,
                "SHADER_STAGE_VERTEX",
            ),
            (
                pragmas.hull.as_deref(),
                shaderc::ShaderKind::TessControl,
                "SHADER_STAGE_HULL",
            ),
            (
                pragmas.domain.as_deref(),
                shaderc::ShaderKind::TessEvaluation,
                "SHADER_STAGE_DOMAIN",
            ),
            (
                pragmas.geometry.as_deref(),
                shaderc::ShaderKind::Geometry,
                "SHADER_STAGE_GEOMETRY",
            ),
            (
                pragmas.fragment.as_deref(),
                shaderc::ShaderKind::Fragment,
                "SHADER_STAGE_FRAGMENT",
            ),
        ];
        for (entry_opt, kind, stage_define) in stages {
            let Some(entry) = entry_opt else {
                continue;
            };
            let defines = self.defines(
                program,
                &selected,
                &pragmas.instancing_options,
                &variant,
                linear,
                stage_define,
            );
            let preprocessed = match self.preprocess(program, &defines) {
                Ok(pp) => pp,
                Err(e) => {
                    let text = format!("{e:#}");
                    let line = self.extract_preprocess_line(&text, &program.source, program.cg);
                    out.push(Diagnostic {
                        message: first_line(&text),
                        details: text,
                        line,
                        is_warning: false,
                    });
                    continue;
                }
            };
            if let Err(e) = self.glslang(&preprocessed.text, kind, entry, &program.file) {
                let text = format!("{e:#}");
                let preamble_lines = self.preamble_line_count(&preprocessed.text, &program.source);
                let raw_line = extract_glslang_line(&text);
                let rel_line = raw_line
                    .map(|l| l.saturating_sub(preamble_lines).max(1))
                    .unwrap_or_else(|| extract_source_line(&text, &program.source));
                out.push(Diagnostic {
                    message: first_line(&text),
                    details: text,
                    line: rel_line,
                    is_warning: false,
                });
            }
        }
        out
    }

    /// Collects preprocess and HLSL compile diagnostics for a `.compute` asset.
    pub fn check_compute(&mut self, program: &compute::ComputeProgram) -> Vec<Diagnostic> {
        let mut out = Vec::new();
        let pragmas = match self.compute_pragmas(program) {
            Ok(p) => p,
            Err(e) => {
                let text = format!("{e:#}");
                let line = self.extract_preprocess_line(&text, &program.source, false);
                out.push(Diagnostic {
                    message: first_line(&text),
                    details: text,
                    line,
                    is_warning: false,
                });
                return out;
            }
        };
        let p = Program {
            file: program.file.clone(),
            source: program.source.clone(),
            cg: false,
            light_mode: None,
        };
        let selected = pragmas.select(&[]);
        for kernel in &pragmas.kernels {
            let mut defines = self.defines(
                &p,
                &selected,
                &[],
                &targets::Variant::COMPUTE,
                true,
                "SHADER_STAGE_COMPUTE",
            );
            defines.extend(kernel.defines.iter().cloned());
            let preprocessed = match self.preprocess(&p, &defines) {
                Ok(pp) => pp,
                Err(e) => {
                    let text = format!("{e:#}");
                    let line = self.extract_preprocess_line(&text, &program.source, false);
                    out.push(Diagnostic {
                        message: first_line(&text),
                        details: text,
                        line,
                        is_warning: false,
                    });
                    continue;
                }
            };
            if let Err(e) = self.glslang(
                &preprocessed.text,
                shaderc::ShaderKind::Compute,
                &kernel.name,
                &program.file,
            ) {
                let text = format!("{e:#}");
                let preamble_lines = self.preamble_line_count(&preprocessed.text, &program.source);
                let raw_line = extract_glslang_line(&text);
                let rel_line = raw_line
                    .map(|l| l.saturating_sub(preamble_lines).max(1))
                    .unwrap_or_else(|| extract_source_line(&text, &program.source));
                out.push(Diagnostic {
                    message: first_line(&text),
                    details: text,
                    line: rel_line,
                    is_warning: false,
                });
            }
        }
        out
    }

    fn preamble_line_count(&self, preprocessed: &str, original: &str) -> u32 {
        let total_pre = preprocessed.lines().count();
        let total_orig = original.lines().count();
        total_pre.saturating_sub(total_orig) as u32
    }

    fn source_preamble_lines(&self, cg: bool) -> u32 {
        let mut count = SAMPLERS.lines().count();
        if self.settings.device.compiler_precision_types() {
            count += PRECISION_TYPES.lines().count();
        }
        if cg {
            count += 3;
        }
        count as u32
    }

    fn extract_preprocess_line(&self, err_text: &str, source: &str, cg: bool) -> u32 {
        let preamble = self.source_preamble_lines(cg);
        if let Some(raw) = extract_glslang_line(err_text) {
            return raw.saturating_sub(preamble).max(1);
        }
        extract_source_line(err_text, source)
    }
}

/// A compiler diagnostic (error or warning) reported by [`ShaderCompiler::check_program`] or
/// [`ShaderCompiler::check_compute`]. Line numbers are 1-based relative to the input program text.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Diagnostic {
    pub message: String,
    pub details: String,
    pub line: u32,
    pub is_warning: bool,
}

fn first_line(text: &str) -> String {
    text.lines().next().unwrap_or(text).trim().to_string()
}

fn extract_glslang_line(text: &str) -> Option<u32> {
    // glslang formats errors as `<file>:<line>: error: ...`.
    for line in text.lines() {
        let mut parts = line.split(':');
        let _ = parts.next();
        for seg in parts {
            let trimmed = seg.trim();
            if !trimmed.is_empty() && trimmed.chars().all(|c| c.is_ascii_digit()) {
                if let Ok(n) = trimmed.parse::<u32>()
                    && n > 0
                {
                    return Some(n);
                }
            }
        }
    }
    None
}

fn extract_source_line(err_text: &str, source: &str) -> u32 {
    if let Some(n) = extract_glslang_line(err_text) {
        return n;
    }
    // Match missing `#include "..."` or `#error` directive directly in source.
    if let Some(start) = err_text.find('`')
        && let Some(end) = err_text[start + 1..].find('`')
    {
        let needle = &err_text[start + 1..start + 1 + end];
        if !needle.is_empty() {
            for (idx, line) in source.lines().enumerate() {
                if line.contains(needle) {
                    return (idx + 1) as u32;
                }
            }
        }
    }
    for (idx, line) in source.lines().enumerate() {
        let t = line.trim_start();
        if t.starts_with("#error") || t.starts_with("#include") {
            return (idx + 1) as u32;
        }
    }
    1
}

fn is_known_unity_pragma(directive: &str) -> bool {
    matches!(
        directive,
        "vertex"
            | "fragment"
            | "geometry"
            | "hull"
            | "domain"
            | "raytracing"
            | "surface"
            | "kernel"
            | "target"
            | "require"
            | "only_renderers"
            | "exclude_renderers"
            | "skip_variants"
            | "instancing_options"
            | "enable_cbuffer"
            | "enable_d3d11_debug_symbols"
            | "prefer_hlslcc"
            | "use_dxc"
            | "debug"
            | "editor_sync_compilation"
            | "fragmentoption"
            | "hardware_tier_variants"
            | "dynamic_branch"
            | "no_explicit_bindings"
            | "warning"
            | "disable_fastmath"
            | "disable_optimizations"
            | "argument"
            | "pack_matrix"
            | "unroll"
            | "loop"
            | "branch"
            | "flatten"
            | "call"
            | "forcecase"
            | "fastopt"
            | "once"
            | "glsl"
            | "nolightmap"
            | "nofog"
            | "noambient"
            | "novertexlights"
            | "noselfshadow"
            | "addshadow"
            | "fullforwardshadows"
            | "exclude_path"
            | "multi_compile"
            | "shader_feature"
            | "shader_feature_local"
            | "multi_compile_local"
            | "multi_compile_fog"
            | "multi_compile_instancing"
            | "multi_compile_fwdbase"
            | "multi_compile_fwdbase_fullshadows"
            | "multi_compile_fwdadd"
            | "multi_compile_fwdadd_fullshadows"
            | "multi_compile_shadowcaster"
            | "multi_compile_prepassfinal"
            | "multi_compile_particles"
            | "multi_compile_fragment"
            | "multi_compile_vertex"
            | "multi_compile_local_fragment"
            | "multi_compile_local_vertex"
            | "shader_feature_fragment"
            | "shader_feature_vertex"
            | "shader_feature_local_fragment"
            | "shader_feature_local_vertex"
            | "dynamic_branch_local"
            | "dynamic_branch_vertex"
            | "dynamic_branch_fragment"
            | "dynamic_branch_local_vertex"
            | "dynamic_branch_local_fragment"
    ) || directive.starts_with("multi_compile")
        || directive.starts_with("shader_feature")
        || directive.starts_with("dynamic_branch")
        || directive.starts_with("hlslcc_")
}

/// The UAV registers a program declares (`name : register(uN)`), by name: glslang's bindings do
/// not tell a declared register from one it assigned.
fn uav_registers(source: &str) -> HashMap<String, u32> {
    let mut found = HashMap::new();
    for (at, _) in source.match_indices("register") {
        let before = source[..at].trim_end();
        let Some(before) = before.strip_suffix(':') else {
            continue;
        };
        let before = before.trim_end();
        let start = before
            .rfind(|c: char| !(c.is_ascii_alphanumeric() || c == '_'))
            .map_or(0, |i| i + 1);
        let name = &before[start..];
        let after = source[at + "register".len()..].trim_start();
        let Some(after) = after.strip_prefix('(') else {
            continue;
        };
        let Some(digits) = after.trim_start().strip_prefix('u') else {
            continue;
        };
        let end = digits
            .find(|c: char| !c.is_ascii_digit())
            .unwrap_or(digits.len());
        if let (false, Ok(register)) = (name.is_empty(), digits[..end].parse()) {
            found.insert(name.to_string(), register);
        }
    }
    found
}

/// With `UNBOUND_SHADER_DUMP` set to a directory, writes a program glslang rejected there (the
/// error lines number it).
fn dump_failed(source: &str, name: &str, kind: shaderc::ShaderKind) {
    let Some(dir) = std::env::var_os("UNBOUND_SHADER_DUMP") else {
        return;
    };
    let dir = PathBuf::from(dir);
    let _ = std::fs::create_dir_all(&dir);
    let path = dir.join(format!(
        "{name}.{}.hlsl",
        stage_name(kind).replace(' ', "-")
    ));
    if std::fs::write(&path, source).is_ok() {
        tracing::info!("wrote the failed program to {}", path.display());
    }
}

/// The precision texture and sampler type names on devices where Unity's compiler provides
/// them (`GraphicsDevice::compiler_precision_types`): plain types, as `HLSLSupport.cginc`
/// defines them elsewhere (`UNITY_DECLARE_SHADOWMAP` declares a `Texture2D_float`).
const PRECISION_TYPES: &str = r#"
#define sampler1D_half sampler1D
#define sampler1D_float sampler1D
#define sampler3D_half sampler3D
#define sampler3D_float sampler3D
#define Texture2D_half Texture2D
#define Texture2D_float Texture2D
#define Texture2DArray_half Texture2DArray
#define Texture2DArray_float Texture2DArray
#define Texture2DMS_half Texture2DMS
#define Texture2DMS_float Texture2DMS
#define TextureCube_half TextureCube
#define TextureCube_float TextureCube
#define TextureCubeArray_half TextureCubeArray
#define TextureCubeArray_float TextureCubeArray
#define Texture3D_half Texture3D
#define Texture3D_float Texture3D
"#;

/// `fwidth` from coarse derivatives (see [`unbound_graphics::GraphicsDevice::coarse_derivatives`]).
const COARSE_FWIDTH: &str = "fwidth(x) (abs(ddx_coarse(x)) + abs(ddy_coarse(x)))";

/// Framebuffer inputs on devices where the render pipelines read them as subpass inputs
/// (`GraphicsDevice::subpass_inputs`): Unbound reads each as its input attachment's texture,
/// `_UnityFBInput<idx>` at the fragment's pixel, as the Core RP library declares them where
/// there are no subpass inputs. The render pass binds input `idx` of a subpass there
/// (`RenderPasses` on the managed side). The `_X_` macros from `TextureXR.hlsl` and URP's
/// `Core.hlsl` delegate to the same 2D definitions so Metal's fallback does not declare a
/// `Texture2DMSArray` and `LOAD_FRAMEBUFFER_INPUT_X_MS` passes its coordinate argument through.
const FRAMEBUFFER_INPUT_MACROS: &[&str] = &[
    "FRAMEBUFFER_INPUT_FLOAT(idx) TEXTURE2D_FLOAT(_UnityFBInput##idx); float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_HALF(idx) TEXTURE2D_HALF(_UnityFBInput##idx); float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_INT(idx) TEXTURE2D_INT(_UnityFBInput##idx); float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_UINT(idx) TEXTURE2D_UINT(_UnityFBInput##idx); float4 _UnityFBInput##idx##_TexelSize",
    "LOAD_FRAMEBUFFER_INPUT(idx, v2fvertexname) _UnityFBInput##idx.Load(uint3(v2fvertexname.xy, 0))",
    "FRAMEBUFFER_INPUT_FLOAT_MS(idx) Texture2DMS<float4> _UnityFBInput##idx; float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_HALF_MS(idx) Texture2DMS<float4> _UnityFBInput##idx; float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_INT_MS(idx) Texture2DMS<int4> _UnityFBInput##idx; float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_UINT_MS(idx) Texture2DMS<uint4> _UnityFBInput##idx; float4 _UnityFBInput##idx##_TexelSize",
    "LOAD_FRAMEBUFFER_INPUT_MS(idx, sampleIdx, v2fvertexname) _UnityFBInput##idx.Load(uint2(v2fvertexname.xy), sampleIdx)",
    "FRAMEBUFFER_INPUT_X_FLOAT(idx) FRAMEBUFFER_INPUT_FLOAT(idx)",
    "FRAMEBUFFER_INPUT_X_HALF(idx) FRAMEBUFFER_INPUT_HALF(idx)",
    "FRAMEBUFFER_INPUT_X_INT(idx) FRAMEBUFFER_INPUT_INT(idx)",
    "FRAMEBUFFER_INPUT_X_UINT(idx) FRAMEBUFFER_INPUT_UINT(idx)",
    "LOAD_FRAMEBUFFER_INPUT_X(idx, v2fvertexname) LOAD_FRAMEBUFFER_INPUT(idx, v2fvertexname)",
    "LOAD_FRAMEBUFFER_X_INPUT(idx, v2fvertexname) LOAD_FRAMEBUFFER_INPUT(idx, v2fvertexname)",
    "FRAMEBUFFER_INPUT_X_FLOAT_MS(idx) FRAMEBUFFER_INPUT_FLOAT_MS(idx)",
    "FRAMEBUFFER_INPUT_X_HALF_MS(idx) FRAMEBUFFER_INPUT_HALF_MS(idx)",
    "FRAMEBUFFER_INPUT_X_INT_MS(idx) FRAMEBUFFER_INPUT_INT_MS(idx)",
    "FRAMEBUFFER_INPUT_X_UINT_MS(idx) FRAMEBUFFER_INPUT_UINT_MS(idx)",
    "LOAD_FRAMEBUFFER_INPUT_X_MS(idx, sampleIdx, v2fvertexname) LOAD_FRAMEBUFFER_INPUT_MS(idx, sampleIdx, v2fvertexname)",
];

/// Expanded HLSL rewritten where FXC is more lenient than glslang: overloads that differ only in
/// `half`/minimum precision types (one stays), empty member declarations (`;;` in a struct or
/// cbuffer, left by macros), namespaces and member functions defined outside their struct
/// ([`scopes`]), half literals (`1.0h`, which glslang types as 16-bit floats that mix with no
/// integer; `half` is `float` on desktop), buffers held in structs ([`buffer_members`]) or passed to functions
/// with their counters ([`buffer_parameters`]), matrix
/// swizzles of several elements ([`matrix_swizzles`]), `frexp` and `ldexp` ([`exponents`]),
/// arguments converted to scalar and vector `inout` parameters ([`inout_parameters`]),
/// functions declared to return a `const` value ([`plain_returns`]), structs declared without
/// members ([`empty_structs`]).
/// Whether `source` still contains comments, line continuations, or preprocessor directives
/// other than `#pragma` (such as raw HLSL passed directly in tests) and therefore needs
/// shaderc's C++ preprocessor before FXC-compatibility rewrites.
fn needs_shaderc_preprocess(source: &str) -> bool {
    if source.contains("__LINE__")
        || source.contains("__FILE__")
        || source.contains("__VERSION__")
        || source.contains("GL_")
    {
        return true;
    }
    let bytes = source.as_bytes();
    let mut line_start = true;
    let mut i = 0usize;
    while i < bytes.len() {
        let b = bytes[i];
        if b == b'\n' {
            line_start = true;
            i += 1;
            continue;
        }
        if b == b'\\' && matches!(bytes.get(i + 1), Some(b'\n' | b'\r')) {
            return true;
        }
        if b == b'/' && matches!(bytes.get(i + 1), Some(b'/' | b'*')) {
            return true;
        }
        if line_start {
            if b.is_ascii_whitespace() {
                i += 1;
                continue;
            }
            line_start = false;
            if b == b'#' {
                let rest = source[i + 1..].trim_start_matches([' ', '\t']);
                let is_pragma = rest
                    .strip_prefix("pragma")
                    .is_some_and(|after| after.is_empty() || !is_ident_byte(after.as_bytes()[0]));
                if !is_pragma {
                    return true;
                }
            }
        }
        i += 1;
    }
    false
}

struct FxcRewrite<'a> {
    text: std::borrow::Cow<'a, str>,
    /// True when a pass modified a construct that glslang rejects or miscompiles without the
    /// rewrite, so compiling the rewritten source first avoids a wasted failing compile.
    must_rewrite: bool,
    /// True when the program calls `frexp` or splits a scalar `inout bool` parameter (glslang can
    /// crash the process on either, so raw compilation must never be attempted).
    crashes: bool,
    /// True when any top-level struct declares a storage-texture (`RWTexture*`) member.
    has_rw_texture_member: bool,
}

fn fxc_compatible_detail<'a>(source: &'a str, inout: inout_parameters::Scope) -> FxcRewrite<'a> {
    use std::borrow::Cow;
    let mut text = Cow::Borrowed(source);
    let mut toks: Option<Vec<scopes::Token>> = None;
    let mut must_rewrite = false;
    let mut crashes = false;

    if text.contains("inout") && (inout == inout_parameters::Scope::All || text.contains("bool")) {
        let t = toks.get_or_insert_with(|| scopes::tokens(&text));
        if let Some(next) = inout_parameters::inout_parameters_with_tokens(&text, t, inout) {
            text = Cow::Owned(next);
            toks = None;
            must_rewrite = true;
            if inout == inout_parameters::Scope::Bools {
                crashes = true;
            }
        }
    }
    must_rewrite |= scopes::flatten_scopes_with_tokens(&mut text, &mut toks);
    if text.contains("struct") {
        let t = toks.get_or_insert_with(|| scopes::tokens(&text));
        if let Some(next) = opaque_members::opaque_members_with_tokens(&text, t) {
            text = Cow::Owned(next);
            toks = None;
            must_rewrite = true;
        }
    }
    if text.contains("const") {
        let t = toks.get_or_insert_with(|| scopes::tokens(&text));
        if let Some(next) = plain_returns_with_tokens(&text, t) {
            text = Cow::Owned(next);
            toks = None;
        }
    }
    if text.contains("StructuredBuffer") {
        let t = toks.get_or_insert_with(|| scopes::tokens(&text));
        if let Some(next) = buffer_parameters::buffer_parameters_with_tokens(&text, t) {
            text = Cow::Owned(next);
            toks = None;
            must_rewrite = true;
        }
    }
    drop(toks);

    macro_rules! apply_cow {
        ($func:path, $required:expr) => {
            if let Cow::Owned(next) = $func(&text) {
                text = Cow::Owned(next);
                if $required {
                    must_rewrite = true;
                }
            }
        };
    }

    let (exp_out, calls_frexp) = exponents::exponent_calls_detail(&text);
    if calls_frexp {
        crashes = true;
    }
    if let Cow::Owned(next) = exp_out {
        text = Cow::Owned(next);
        must_rewrite = true;
    }
    apply_cow!(matrix_swizzles::matrix_swizzles_cow, true);
    apply_cow!(half_literals_cow, false);
    apply_cow!(drop_duplicate_overloads_cow, true);
    apply_cow!(drop_empty_declarations_cow, false);
    apply_cow!(rename_type_semantics_cow, true);
    apply_cow!(flat_bool_varyings_cow, true);
    apply_cow!(constructor_statements_cow, true);
    apply_cow!(writable_globals_cow, true);
    let (bm_out, has_rw_texture_member) = buffer_members::buffer_members_detail(&text);
    if let Cow::Owned(next) = bm_out {
        text = Cow::Owned(next);
        must_rewrite = true;
    }
    apply_cow!(empty_structs::empty_structs_cow, false);
    FxcRewrite {
        text,
        must_rewrite,
        crashes,
        has_rw_texture_member,
    }
}

#[cfg(test)]
fn fxc_compatible(source: &str, inout: inout_parameters::Scope) -> String {
    fxc_compatible_detail(source, inout).text.into_owned()
}

/// Functions declared to return a `const` value (`const StripData GetStripData(uint i) {..}`,
/// the Visual Effect Graph's strip helpers) without the qualifier. To FXC it says nothing of a
/// value returned by copy; glslang takes a call of such a function for a constant expression,
/// and rejects `const StripData data = GetStripData(i);` as a constant of another type.
fn plain_returns_with_tokens(source: &str, toks: &[scopes::Token]) -> Option<String> {
    use scopes::{Kind, edit, matching, text};
    let word = |k: usize| {
        toks.get(k)
            .filter(|t| t.kind == Kind::Word)
            .map(|t| text(source, t))
    };
    let punct = |k: usize| {
        toks.get(k)
            .filter(|t| t.kind == Kind::Punct)
            .map(|t| text(source, t))
    };
    let mut removed = Vec::new();
    for (k, t) in toks.iter().enumerate() {
        // `const Type name(parameters)` outside any braces, then a body, `;` or a semantic.
        if t.depth != 0
            || word(k) != Some("const")
            || word(k + 1).is_none()
            || word(k + 2).is_none()
        {
            continue;
        }
        if punct(k + 3) != Some("(") {
            continue;
        }
        let Some(close) = matching(source, toks, k + 3) else {
            continue;
        };
        if matches!(punct(close + 1), Some("{" | ";" | ":")) {
            removed.push(t.start..t.end);
        }
    }
    if removed.is_empty() {
        return None;
    }
    Some(edit(source, removed, Vec::new()))
}

#[cfg(test)]
fn plain_returns(source: &str) -> String {
    if !source.contains("const") {
        return source.to_string();
    }
    let toks = scopes::tokens(source);
    plain_returns_with_tokens(source, &toks).unwrap_or_else(|| source.to_string())
}

/// Float literals with the `h` suffix (`1.0h`) written as plain float literals. FXC reads them as
/// `half`, which is `float` on desktop, so `uint * 1.0h` multiplies as floats; glslang rejects a
/// `uint` times such a literal (URP's `PackMaterialFlags`, in Terrain Lit's passes).
fn half_literals_cow(source: &str) -> std::borrow::Cow<'_, str> {
    let bytes = source.as_bytes();
    let mut out = String::new();
    let mut copied = 0;
    let mut i = 0;
    while i < bytes.len() {
        let b = bytes[i];
        // A number starts with a digit, or a `.` before one, after a non-identifier byte.
        let starts = (b.is_ascii_digit()
            || (b == b'.' && bytes.get(i + 1).is_some_and(u8::is_ascii_digit)))
            && (i == 0 || !is_ident_byte(bytes[i - 1]));
        if !starts {
            i += 1;
            continue;
        }
        let start = i;
        let hex = b == b'0' && matches!(bytes.get(i + 1), Some(b'x' | b'X'));
        let mut fractional = false;
        while i < bytes.len() {
            let c = bytes[i];
            if c.is_ascii_digit() || (hex && c.is_ascii_hexdigit()) || (hex && i == start + 1) {
                i += 1;
            } else if c == b'.' && !hex {
                fractional = true;
                i += 1;
            } else if (c == b'e' || c == b'E') && !hex {
                fractional = true;
                i += 1;
                if matches!(bytes.get(i), Some(b'+' | b'-')) {
                    i += 1;
                }
            } else {
                break;
            }
        }
        let suffixed = !hex
            && matches!(bytes.get(i), Some(b'h' | b'H'))
            && !bytes.get(i + 1).is_some_and(|&c| is_ident_byte(c));
        if suffixed {
            if out.is_empty() {
                out.reserve(source.len());
            }
            out.push_str(&source[copied..i]);
            // `1h` is a float too.
            if !fractional {
                out.push_str(".0");
            }
            i += 1;
            copied = i;
        } else {
            // The rest of the token (`1.0f`, `2u`, an identifier glued to it) stays as it is.
            while i < bytes.len() && is_ident_byte(bytes[i]) {
                i += 1;
            }
        }
    }
    if out.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn half_literals(source: &str) -> String {
    half_literals_cow(source).into_owned()
}

/// The functions of a program: where each one's header starts, and its body as the byte range
/// inside its braces (top-level blocks other than `struct`/`cbuffer` bodies and initializer
/// lists).
fn function_bodies(source: &str) -> Vec<(usize, std::ops::Range<usize>)> {
    let bytes = source.as_bytes();
    let mut bodies = Vec::new();
    let (mut depth, mut header_start, mut open, mut function) = (0usize, 0usize, 0usize, false);
    for (i, &b) in bytes.iter().enumerate() {
        match b {
            b'{' => {
                if depth == 0 {
                    let mut first: Option<&str> = None;
                    let mut has_eq = false;
                    let mut has_rparen = false;
                    for line in source[header_start..i].lines() {
                        let trimmed = line.trim_start();
                        if trimmed.starts_with('#') {
                            continue;
                        }
                        if first.is_none() {
                            first = trimmed.split_whitespace().next();
                        }
                        if !has_eq && trimmed.contains('=') {
                            has_eq = true;
                        }
                        if !has_rparen && trimmed.contains(')') {
                            has_rparen = true;
                        }
                    }
                    let first = first.unwrap_or("");
                    function =
                        !matches!(first, "struct" | "cbuffer" | "tbuffer") && !has_eq && has_rparen;
                    open = i + 1;
                }
                depth += 1;
            }
            b'}' if depth > 0 => {
                depth -= 1;
                if depth == 0 {
                    if function {
                        bodies.push((header_start, open..i));
                    }
                    header_start = i + 1;
                }
            }
            b';' if depth == 0 => header_start = i + 1,
            _ => {}
        }
    }
    bodies
}

fn is_ident_byte(b: u8) -> bool {
    b.is_ascii_alphanumeric() || b == b'_'
}

/// Where `name` occurs as an identifier in `text` (not as a member after `.`).
fn identifier_uses<'a>(text: &'a str, name: &'a str) -> impl Iterator<Item = usize> + 'a {
    let bytes = text.as_bytes();
    text.match_indices(name)
        .map(|(at, _)| at)
        .filter(move |&at| {
            let end = at + name.len();
            (at == 0 || !(is_ident_byte(bytes[at - 1]) || bytes[at - 1] == b'.'))
                && (end == bytes.len() || !is_ident_byte(bytes[end]))
        })
}

/// Scans every maximal identifier token in `text` not immediately preceded by `.`, invoking `f`
/// with `(ident, start_offset, end_offset)`.
fn scan_ident_uses<'a>(text: &'a str, mut f: impl FnMut(&'a str, usize, usize)) {
    let bytes = text.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        if is_ident_byte(bytes[i]) {
            let start = i;
            i += 1;
            while i < bytes.len() && is_ident_byte(bytes[i]) {
                i += 1;
            }
            if start == 0 || bytes[start - 1] != b'.' {
                f(&text[start..i], start, i);
            }
        } else {
            i += 1;
        }
    }
}

/// Skips leading whitespace and `#...` preprocessor lines, returning the remaining slice.
fn skip_ws_and_pp(mut s: &str) -> &str {
    loop {
        s = s.trim_start();
        if s.starts_with('#') {
            match s.find('\n') {
                Some(nl) => s = &s[nl + 1..],
                None => return "",
            }
        } else {
            return s;
        }
    }
}

/// Advances past an initializer, register/semantic, or array declarator to right after the next
/// top-level `,` (tracking `()[]{}` nesting and skipping `#...\n` lines and quoted strings).
fn skip_to_next_comma(s: &str) -> Option<&str> {
    let bytes = s.as_bytes();
    let mut depth = 0usize;
    let mut i = 0;
    let mut at_line_start = false;
    while i < bytes.len() {
        let b = bytes[i];
        if at_line_start && b == b'#' {
            while i < bytes.len() && bytes[i] != b'\n' {
                i += 1;
            }
            if i < bytes.len() {
                i += 1;
            }
            continue;
        }
        match b {
            b'\n' => {
                at_line_start = true;
                i += 1;
            }
            b' ' | b'\t' | b'\r' => {
                i += 1;
            }
            b'"' => {
                at_line_start = false;
                i += 1;
                while i < bytes.len() {
                    if bytes[i] == b'\\' && i + 1 < bytes.len() {
                        i += 2;
                    } else if bytes[i] == b'"' {
                        i += 1;
                        break;
                    } else {
                        i += 1;
                    }
                }
            }
            b'(' | b'[' | b'{' => {
                at_line_start = false;
                depth += 1;
                i += 1;
            }
            b')' | b']' | b'}' => {
                at_line_start = false;
                depth = depth.saturating_sub(1);
                i += 1;
            }
            b',' if depth == 0 => {
                return Some(&s[i + 1..]);
            }
            _ => {
                at_line_start = false;
                i += 1;
            }
        }
    }
    None
}

/// Parses `[uniform] type decl1 [, decl2 ...]` from a raw declaration slice, skipping `#` lines
/// without heap allocation on non-matching statements. Each simple scalar/vector declarator
/// (`name [: ...] [= ...]`, excluding arrays and function prototypes) is passed to `emit`.
fn parse_global_decls<'a>(raw: &'a str, mut emit: impl FnMut(&'a str, &'a str)) {
    let mut s = skip_ws_and_pp(raw);
    let ty;
    loop {
        let len = s.bytes().take_while(|&b| is_ident_byte(b)).count();
        if len == 0 {
            return;
        }
        let word = &s[..len];
        s = skip_ws_and_pp(&s[len..]);
        if word == "uniform" {
            continue;
        }
        ty = word;
        break;
    }
    if !is_type_name(ty) {
        return;
    }
    let mut first = true;
    while !s.is_empty() {
        s = skip_ws_and_pp(s);
        let len = s.bytes().take_while(|&b| is_ident_byte(b)).count();
        if len == 0 {
            return;
        }
        let name = &s[..len];
        s = skip_ws_and_pp(&s[len..]);
        match s.as_bytes().first() {
            // Function declaration (`float Foo(...)`): not a variable declaration at all.
            Some(b'(') if first => return,
            // Simple declarator ended by `;` (end of slice), `,`, `:`, or `=`.
            None => {
                emit(ty, name);
                return;
            }
            Some(b',') => {
                emit(ty, name);
                s = &s[1..];
            }
            Some(b':') | Some(b'=') => {
                emit(ty, name);
                match skip_to_next_comma(s) {
                    Some(rest) => s = rest,
                    None => return,
                }
            }
            // Array declarator (`float a[4], b;`): skip this declarator, continue to next `,`.
            Some(b'[') => match skip_to_next_comma(s) {
                Some(rest) => s = rest,
                None => return,
            },
            // Unexpected trailing tokens before `,` / `:` / `=` (not a simple global declaration).
            _ => return,
        }
        first = false;
    }
}

/// Globals a function writes (`_Time *= x;`, `_MainTex_ST.zw -= y;`), which FXC (Unity compiles
/// with backwards compatibility) allows as a copy of the uniform each invocation writes, and
/// glslang rejects as a write to a uniform. Each becomes a `static` copy, initialized from the
/// uniform (which keeps its name, as properties bind by name), that the functions use instead.
fn writable_globals_cow(source: &str) -> std::borrow::Cow<'_, str> {
    let functions = function_bodies(source);
    if functions.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    // Declarations outside functions: `[uniform] type name [: register(..)];`, at the top level
    // or in a cbuffer; each with where its copy can be declared (after it, or after the cbuffer).
    let mut globals: Vec<(&str, &str, usize)> = Vec::new();
    let bytes = source.as_bytes();
    let (mut depth, mut start, mut cbuffer_members) = (0usize, 0usize, Vec::new());
    let mut in_cbuffer = false;
    let mut fn_idx = 0usize;
    let mut i = 0usize;
    while i < bytes.len() {
        while fn_idx < functions.len() && functions[fn_idx].1.end <= i {
            fn_idx += 1;
        }
        if fn_idx < functions.len() && i >= functions[fn_idx].1.start {
            i = functions[fn_idx].1.end;
            continue;
        }
        match bytes[i] {
            b'{' => {
                if depth == 0 {
                    let header = source[start..i].trim_start();
                    in_cbuffer = header.starts_with("cbuffer") || header.starts_with("tbuffer");
                }
                depth += 1;
                start = i + 1;
            }
            b'}' => {
                depth = depth.saturating_sub(1);
                start = i + 1;
                if depth == 0 {
                    if !cbuffer_members.is_empty() {
                        let after = source[i + 1..]
                            .find(|c: char| !c.is_whitespace())
                            .filter(|&n| bytes[i + 1 + n] == b';')
                            .map_or(i + 1, |n| i + 2 + n);
                        for (ty, name) in cbuffer_members.drain(..) {
                            globals.push((ty, name, after));
                        }
                    }
                }
            }
            b';' => {
                if depth == 0 || (depth == 1 && in_cbuffer) {
                    parse_global_decls(&source[start..i], |ty, name| {
                        if depth == 0 {
                            globals.push((ty, name, i + 1));
                        } else {
                            cbuffer_members.push((ty, name));
                        }
                    });
                }
                start = i + 1;
            }
            _ => {}
        }
        i += 1;
    }
    if globals.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    // A name declared again (FXC merges repeated declarations): its first declaration.
    let mut global_index: HashMap<&str, usize> = HashMap::with_capacity(globals.len());
    let mut deduped: Vec<(&str, &str, usize)> = Vec::with_capacity(globals.len());
    for g in globals {
        if !global_index.contains_key(g.1) {
            let idx = deduped.len();
            global_index.insert(g.1, idx);
            deduped.push(g);
        }
    }
    let globals = deduped;

    // Single linear scan over all function headers and bodies: find globals written by at least
    // one function that sees them (not shadowed by a parameter or local of the same name).
    let mut shadowed_stamp = vec![0u32; globals.len()];
    let mut is_written = vec![false; globals.len()];
    let mut fn_writes: Vec<usize> = Vec::new();
    for (fn_i, (header, body)) in functions.iter().enumerate() {
        let stamp = (fn_i as u32) + 1;
        fn_writes.clear();
        scan_ident_uses(&source[*header..body.start], |ident, _, _| {
            if let Some(&gi) = global_index.get(ident) {
                shadowed_stamp[gi] = stamp;
            }
        });
        let text = &source[body.clone()];
        let tb = text.as_bytes();
        scan_ident_uses(text, |ident, at, end| {
            let Some(&gi) = global_index.get(ident) else {
                return;
            };
            if shadowed_stamp[gi] == stamp {
                return;
            }
            let before = text[..at].trim_end();
            let prev_word = before
                .rsplit(|c: char| !(c.is_ascii_alphanumeric() || c == '_'))
                .next()
                .unwrap_or("");
            if is_type_name(prev_word) {
                shadowed_stamp[gi] = stamp;
                return;
            }
            if is_written[gi] {
                return;
            }
            let mut after_end = end;
            // A swizzle or member: `.xyzw`.
            if tb.get(after_end) == Some(&b'.') {
                after_end += 1;
                while after_end < tb.len() && is_ident_byte(tb[after_end]) {
                    after_end += 1;
                }
            }
            let after = text[after_end..].trim_start();
            let written_here = (after.starts_with('=') && !after.starts_with("=="))
                || ["+=", "-=", "*=", "/=", "%=", "++", "--"]
                    .iter()
                    .any(|op| after.starts_with(op))
                || before.ends_with("++")
                || before.ends_with("--");
            if written_here {
                fn_writes.push(gi);
            }
        });
        for &gi in &fn_writes {
            if shadowed_stamp[gi] != stamp {
                is_written[gi] = true;
            }
        }
    }

    let written: Vec<(&str, &str, usize)> = globals
        .into_iter()
        .enumerate()
        .filter_map(|(gi, g)| is_written[gi].then_some(g))
        .collect();
    if written.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }

    // The functions that see a global: not those with a parameter or local of its name.
    let sees = |header: usize, body: &std::ops::Range<usize>, name: &str| {
        identifier_uses(&source[header..body.start], name)
            .next()
            .is_none()
            && !identifier_uses(&source[body.clone()], name).any(|at| {
                let before = source[body.start..body.start + at].trim_end();
                let word = before
                    .rsplit(|c: char| !(c.is_ascii_alphanumeric() || c == '_'))
                    .next()
                    .unwrap_or("");
                is_type_name(word)
            })
    };
    let mut edits: Vec<(usize, usize, String)> = Vec::new();
    for &(ty, name, at) in &written {
        edits.push((at, at, format!("\nstatic {ty} {name}__unbound = {name};\n")));
        for (header, body) in &functions {
            if !sees(*header, body, name) {
                continue;
            }
            for at in identifier_uses(&source[body.clone()], name) {
                let at = body.start + at;
                edits.push((at, at + name.len(), format!("{name}__unbound")));
            }
        }
    }
    edits.sort_by_key(|e| e.0);
    let mut out = String::with_capacity(source.len() + 64 * edits.len());
    let mut copied = 0;
    for (start, end, text) in edits {
        out.push_str(&source[copied..start]);
        out.push_str(&text);
        copied = end;
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn writable_globals(source: &str) -> String {
    writable_globals_cow(source).into_owned()
}

/// A constructor alone as a statement (`half4(c.rgb, 1.0);`, its value unused), which FXC takes
/// as an expression and glslang as a broken declaration: it is parenthesized.
fn constructor_statements_cow(source: &str) -> std::borrow::Cow<'_, str> {
    let bytes = source.as_bytes();
    let mut edits = Vec::new();
    for (_, body) in function_bodies(source) {
        let mut i = body.start;
        while i < body.end {
            if !(bytes[i].is_ascii_alphabetic() && (i == 0 || !is_ident_byte(bytes[i - 1]))) {
                i += 1;
                continue;
            }
            let mut end = i;
            while end < body.end && is_ident_byte(bytes[end]) {
                end += 1;
            }
            if bytes.get(end) == Some(&b'(') && is_type_name(&source[i..end]) {
                let previous = source[body.start..i]
                    .trim_end()
                    .bytes()
                    .last()
                    .unwrap_or(b'{');
                if matches!(previous, b';' | b'{' | b'}') {
                    let mut parens = 0;
                    let mut close = end;
                    while close < body.end {
                        match bytes[close] {
                            b'(' => parens += 1,
                            b')' => {
                                parens -= 1;
                                if parens == 0 {
                                    break;
                                }
                            }
                            _ => {}
                        }
                        close += 1;
                    }
                    if close < body.end && source[close + 1..body.end].trim_start().starts_with(';')
                    {
                        edits.push(i);
                        edits.push(close + 1);
                    }
                }
            }
            i = end;
        }
    }
    if edits.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    let mut out = String::with_capacity(source.len() + edits.len());
    let mut copied = 0;
    for (n, at) in edits.into_iter().enumerate() {
        out.push_str(&source[copied..at]);
        out.push(if n % 2 == 0 { '(' } else { ')' });
        copied = at;
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn constructor_statements(source: &str) -> String {
    constructor_statements_cow(source).into_owned()
}

/// A struct member `boolN name : SEMANTIC;` (a varying or vertex input): FXC passes it as an
/// integer, which interpolates flat; SPIR-V allows no bool in a stage's inputs and outputs. It
/// becomes `nointerpolation uintN`, which converts to and from bool as FXC's did. System values
/// (`SV_*`, `VFACE`) keep their type.
fn flat_bool_varyings_cow(source: &str) -> std::borrow::Cow<'_, str> {
    if !source.contains("bool") {
        return std::borrow::Cow::Borrowed(source);
    }
    let bytes = source.as_bytes();
    let ident = |at: usize| -> usize {
        let mut end = at;
        while end < bytes.len() && (bytes[end].is_ascii_alphanumeric() || bytes[end] == b'_') {
            end += 1;
        }
        end
    };
    let skip_space = |mut at: usize| -> usize {
        while at < bytes.len() && bytes[at].is_ascii_whitespace() {
            at += 1;
        }
        at
    };
    let mut out = String::new();
    let mut copied = 0;
    let mut i = 0;
    while let Some(found) = source[i..].find("bool") {
        let at = i + found;
        i = at + 4;
        if at > 0 && (bytes[at - 1].is_ascii_alphanumeric() || bytes[at - 1] == b'_') {
            continue;
        }
        let type_end = ident(at);
        let dims = &source[at + 4..type_end];
        if !(dims.is_empty() || matches!(dims, "1" | "2" | "3" | "4")) {
            continue;
        }
        let name_start = skip_space(type_end);
        let name_end = ident(name_start);
        if name_end == name_start {
            continue;
        }
        let colon = skip_space(name_end);
        if bytes.get(colon) != Some(&b':') {
            continue;
        }
        let semantic_start = skip_space(colon + 1);
        let semantic_end = ident(semantic_start);
        let semantic = &source[semantic_start..semantic_end];
        if semantic.is_empty()
            || semantic.len() >= 3 && semantic[..3].eq_ignore_ascii_case("SV_")
            || semantic.eq_ignore_ascii_case("VFACE")
        {
            continue;
        }
        if bytes.get(skip_space(semantic_end)) != Some(&b';') {
            continue;
        }
        if out.is_empty() {
            out.reserve(source.len() + 64);
        }
        out.push_str(&source[copied..at]);
        out.push_str("nointerpolation uint");
        out.push_str(dims);
        copied = type_end;
    }
    if out.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn flat_bool_varyings(source: &str) -> String {
    flat_bool_varyings_cow(source).into_owned()
}

/// A member's semantic that is a type name once expanded (`fixed3 other : fixed3;`, the macro
/// becoming `half3`), which FXC takes as any semantic and glslang does not parse: it becomes the
/// user semantic `UNBOUND_<type>`.
fn rename_type_semantics_cow(source: &str) -> std::borrow::Cow<'_, str> {
    let mut out = String::new();
    let mut copied = 0usize;
    let mut pos = 0usize;
    while let Some(rel) = source[pos..].find(':') {
        let colon = pos + rel;
        let after = &source[colon + 1..];
        let trimmed = after.trim_start();
        let word_len = trimmed
            .find(|c: char| !(c.is_ascii_alphanumeric() || c == '_'))
            .unwrap_or(trimmed.len());
        let word = &trimmed[..word_len];
        if is_type_name(word) && trimmed[word_len..].trim_start().starts_with(';') {
            if out.is_empty() {
                out.reserve(source.len() + 64);
            }
            let skipped = after.len() - trimmed.len();
            let word_start = colon + 1 + skipped;
            out.push_str(&source[copied..word_start]);
            out.push_str("UNBOUND_");
            out.push_str(word);
            copied = word_start + word_len;
            pos = copied;
        } else {
            pos = colon + 1;
        }
    }
    if out.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn rename_type_semantics(source: &str) -> String {
    rename_type_semantics_cow(source).into_owned()
}

fn is_type_name(word: &str) -> bool {
    let base = word.trim_end_matches(|c: char| c.is_ascii_digit() || c == 'x');
    let dims = &word[base.len()..];
    let dims_ok = dims.is_empty()
        || dims.bytes().all(|c| c.is_ascii_digit() || c == b'x')
            && dims.as_bytes().first().is_some_and(u8::is_ascii_digit);
    dims_ok
        && matches!(
            base,
            "float"
                | "half"
                | "fixed"
                | "double"
                | "int"
                | "uint"
                | "bool"
                | "min16float"
                | "min10float"
                | "min16int"
                | "min16uint"
        )
}

/// Removes a `;` that only repeats the previous one inside braces (not in a `for (;;)`).
fn drop_empty_declarations_cow(source: &str) -> std::borrow::Cow<'_, str> {
    let bytes = source.as_bytes();
    let mut out = String::new();
    let mut copied = 0usize;
    let (mut braces, mut parens) = (0i32, 0i32);
    let mut last_significant = b' ';
    let mut i = 0usize;
    while i < bytes.len() {
        let b = bytes[i];
        match b {
            b'{' => braces += 1,
            b'}' => braces -= 1,
            b'(' => parens += 1,
            b')' => parens -= 1,
            _ => {}
        }
        if b == b';' && last_significant == b';' && braces > 0 && parens == 0 {
            if out.is_empty() {
                out.reserve(source.len());
            }
            out.push_str(&source[copied..i]);
            copied = i + 1;
            i += 1;
            continue;
        }
        if b < 0x80 {
            if !b.is_ascii_whitespace() {
                last_significant = b;
            }
            i += 1;
        } else {
            let ch = source[i..].chars().next().unwrap();
            if !ch.is_whitespace() {
                last_significant = 0xff;
            }
            i += ch.len_utf8();
        }
    }
    if out.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn drop_empty_declarations(source: &str) -> String {
    drop_empty_declarations_cow(source).into_owned()
}

/// Drops top-level function definitions whose signature repeats an earlier one once `half` and
/// minimum precision types are read as the full types glslang gives them (the first definition
/// stays; the render pipelines define the float overload first, and on desktop half is float).
fn drop_duplicate_overloads_cow(source: &str) -> std::borrow::Cow<'_, str> {
    fn push_normalized_word(word: &str, out: &mut String) {
        if let Some(rest) = word.strip_prefix("half")
            && rest.bytes().all(|c| c.is_ascii_digit() || c == b'x')
        {
            out.push_str("float");
            out.push_str(rest);
            out.push(' ');
            return;
        }
        if word.contains("min1") {
            let mut rem = word;
            while !rem.is_empty() {
                if let Some(rest) = rem.strip_prefix("min16float") {
                    out.push_str("float");
                    rem = rest;
                } else if let Some(rest) = rem.strip_prefix("min10float") {
                    out.push_str("float");
                    rem = rest;
                } else if let Some(rest) = rem.strip_prefix("min16uint") {
                    out.push_str("uint");
                    rem = rest;
                } else if let Some(rest) = rem.strip_prefix("min16int") {
                    out.push_str("int");
                    rem = rest;
                } else if let Some(rest) = rem.strip_prefix("min12int") {
                    out.push_str("int");
                    rem = rest;
                } else {
                    let ch = rem.chars().next().unwrap();
                    out.push(ch);
                    rem = &rem[ch.len_utf8()..];
                }
            }
            out.push(' ');
            return;
        }
        out.push_str(word);
        out.push(' ');
    }

    fn normalize_into(header: &str, out: &mut String) -> bool {
        if !header.contains('(') || !header.contains(')') {
            return false;
        }
        // Locate first `(` and last `)` across non-preprocessor lines, plus the leading word.
        let mut first_word: Option<&str> = None;
        let mut first_open: Option<usize> = None;
        let mut last_close: Option<usize> = None;
        let mut offset = 0usize;
        for line in header.split_inclusive('\n') {
            let line_start = offset;
            offset += line.len();
            let trimmed = line.trim_start();
            if trimmed.starts_with('#') {
                continue;
            }
            if first_word.is_none() {
                first_word = trimmed.split_whitespace().next();
            }
            if first_open.is_none()
                && let Some(pos) = line.find('(')
            {
                first_open = Some(line_start + pos);
            }
            if let Some(pos) = line.rfind(')') {
                last_close = Some(line_start + pos);
            }
        }
        let (Some(open), Some(close), Some(first)) = (first_open, last_close, first_word) else {
            return false;
        };
        if open > close {
            return false;
        }
        if matches!(
            first,
            "struct" | "cbuffer" | "tbuffer" | "class" | "interface" | "namespace"
        ) {
            return false;
        }
        out.clear();
        for line in header[..=close].split_inclusive('\n') {
            let trimmed = line.trim_start();
            if trimmed.starts_with('#') {
                continue;
            }
            let bytes = line.as_bytes();
            let mut k = 0usize;
            while k < bytes.len() {
                let b = bytes[k];
                if b < 0x80 && b.is_ascii_whitespace() {
                    k += 1;
                    continue;
                }
                if matches!(b, b'(' | b')' | b',') {
                    out.push(b as char);
                    out.push(' ');
                    k += 1;
                    continue;
                }
                let tok_start = k;
                while k < bytes.len() {
                    let c = bytes[k];
                    if (c < 0x80 && c.is_ascii_whitespace()) || matches!(c, b'(' | b')' | b',') {
                        break;
                    }
                    k += if c < 0x80 {
                        1
                    } else {
                        let ch = line[k..].chars().next().unwrap();
                        if ch.is_whitespace() {
                            break;
                        }
                        ch.len_utf8()
                    };
                }
                if k > tok_start {
                    push_normalized_word(&line[tok_start..k], out);
                } else {
                    let ch = line[k..].chars().next().unwrap();
                    k += ch.len_utf8();
                }
            }
        }
        true
    }

    let bytes = source.as_bytes();
    let mut seen: HashSet<String> = HashSet::new();
    let mut sig_buf = String::with_capacity(128);
    let mut out = String::new();
    let mut depth = 0usize;
    // The start of the current top-level declaration (after the last `;` or `}` at depth 0).
    let mut start = 0usize;
    let mut has_non_ws = false;
    let mut starts_with_hash = false;
    let mut copied = 0usize;
    let mut i = 0usize;
    while i < bytes.len() {
        let b = bytes[i];
        match b {
            b'{' => {
                if depth == 0 {
                    let header = &source[start..i];
                    if normalize_into(header, &mut sig_buf) {
                        if seen.contains(sig_buf.as_str()) {
                            // Skip this definition: from its header to its closing brace.
                            let mut d = 0usize;
                            let mut j = i;
                            while j < bytes.len() {
                                match bytes[j] {
                                    b'{' => d += 1,
                                    b'}' => {
                                        d -= 1;
                                        if d == 0 {
                                            break;
                                        }
                                    }
                                    _ => {}
                                }
                                j += 1;
                            }
                            if out.is_empty() {
                                out.reserve(source.len());
                            }
                            out.push_str(&source[copied..start]);
                            copied = (j + 1).min(bytes.len());
                            start = copied;
                            has_non_ws = false;
                            starts_with_hash = false;
                            i = copied;
                            continue;
                        }
                        seen.insert(sig_buf.clone());
                    }
                }
                depth += 1;
            }
            b'}' => {
                depth = depth.saturating_sub(1);
                if depth == 0 {
                    start = i + 1;
                    has_non_ws = false;
                    starts_with_hash = false;
                }
            }
            b';' if depth == 0 => {
                start = i + 1;
                has_non_ws = false;
                starts_with_hash = false;
            }
            b'\n' if depth == 0 => {
                if starts_with_hash {
                    start = i + 1;
                    has_non_ws = false;
                    starts_with_hash = false;
                }
            }
            _ if depth == 0 && !has_non_ws => {
                if b < 0x80 {
                    if !b.is_ascii_whitespace() {
                        has_non_ws = true;
                        starts_with_hash = b == b'#';
                    }
                } else {
                    let ch = source[i..].chars().next().unwrap();
                    if !ch.is_whitespace() {
                        has_non_ws = true;
                        starts_with_hash = false;
                    }
                    i += ch.len_utf8();
                    continue;
                }
            }
            _ => {}
        }
        i += 1;
    }
    if out.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn drop_duplicate_overloads(source: &str) -> String {
    drop_duplicate_overloads_cow(source).into_owned()
}

fn stage_name(kind: shaderc::ShaderKind) -> &'static str {
    match kind {
        shaderc::ShaderKind::Vertex => "vertex program",
        shaderc::ShaderKind::TessControl => "hull program",
        shaderc::ShaderKind::TessEvaluation => "domain program",
        shaderc::ShaderKind::Geometry => "geometry program",
        shaderc::ShaderKind::Compute => "compute program",
        _ => "fragment program",
    }
}

/// Unity's include lookup: `Assets/...` and `Packages/<name>/...` from the project, then the
/// including file's directory, the `.shader` file's, then the release's CGIncludes.
fn resolve_include_parsed(
    includes: &Includes,
    cache: &precache::IncludeCache,
    root: Option<&Path>,
    dir: Option<&Path>,
    name: &str,
    mut deps: Option<&mut precache::DepRecorder>,
) -> Option<(PathBuf, Arc<preprocess::ParsedInclude>)> {
    let normalized;
    let name = if name.contains('\\') {
        normalized = name.replace('\\', "/");
        normalized.as_str()
    } else {
        name
    };
    let mut candidates: Vec<PathBuf> = Vec::with_capacity(4);
    if name.starts_with("Assets/") {
        candidates.push(includes.project.join(name));
    }
    if let Some(rest) = name.strip_prefix("Packages/") {
        let (package, path) = rest.split_once('/').unwrap_or((rest, ""));
        if let Some((_, root)) = includes.packages.iter().find(|(n, _)| n == package) {
            candidates.push(root.join(path));
        }
    }
    if let Some(dir) = dir {
        candidates.push(dir.join(name));
    }
    if let Some(root) = root {
        candidates.push(root.join(name));
    }
    if let Some(cg) = &includes.cg_includes {
        candidates.push(cg.join(name));
    }
    for p in candidates {
        match cache.get(&p) {
            Some(parsed) => {
                if let Some(recorder) = deps.as_deref_mut() {
                    recorder.record_resolved_hash(p.clone(), parsed.hash.clone());
                }
                return Some((p, parsed));
            }
            None => {
                if let Some(recorder) = deps.as_deref_mut() {
                    recorder.record_absent(p);
                }
            }
        }
    }
    None
}

#[cfg(test)]
#[path = "lib_tests.rs"]
mod tests;
