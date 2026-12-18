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
pub mod bundle;
pub mod compute;
pub mod fixed;
pub mod keywords;
mod material_props;
pub mod materials;
pub mod preprocess;
pub mod shader_tags;
pub mod shaderlab;
pub mod stages;

#[cfg(feature = "compile")]
mod array_length;
#[cfg(feature = "compile")]
mod buffer_members;
#[cfg(feature = "compile")]
mod buffer_parameters;
#[cfg(feature = "compile")]
mod empty_structs;
#[cfg(feature = "compile")]
mod exponents;
pub mod fetch;
#[cfg(feature = "compile")]
mod fit;
#[cfg(feature = "compile")]
mod inout_parameters;
#[cfg(feature = "compile")]
mod matrix_casts;
#[cfg(feature = "compile")]
mod matrix_lerp;
#[cfg(feature = "compile")]
mod matrix_swizzles;
#[cfg(feature = "compile")]
mod opaque_members;
#[cfg(feature = "compile")]
pub mod precache;
#[cfg(feature = "compile")]
mod samplers;
#[cfg(feature = "compile")]
mod scopes;
#[cfg(feature = "compile")]
mod spirv;
#[cfg(feature = "compile")]
mod surface;
pub mod targets;
#[cfg(feature = "compile")]
mod truncating_overloads;

#[cfg(feature = "compile")]
use anyhow::{Context, Result, anyhow, bail};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;
#[cfg(feature = "compile")]
use std::{
    collections::{HashMap, HashSet},
    path::Path,
    sync::Arc,
};

/// Bumped whenever the output for a given source changes (cache entries of other versions are
/// never used).
pub const FORMAT_VERSION: u32 = 108;

/// The identity of this build's compiler (`unbound_source_identity::SHADER_COMPILER`): the hash
/// of the sources that decide its output. Cache entries are keyed by it beside
/// [`FORMAT_VERSION`], so a build never reads another compiler's entries, whatever format
/// number each declares.
pub const COMPILER: &str = unbound_source_identity::SHADER_COMPILER;

/// Starts a cache key with what every entry is keyed by: the format and the compiler.
#[cfg(feature = "compile")]
pub(crate) fn cache_key_hasher() -> blake3::Hasher {
    keyed_by(FORMAT_VERSION, COMPILER)
}

/// A cache key started with a format number and a compiler identity.
#[cfg(feature = "compile")]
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

impl Program {
    /// Stable 128-bit BLAKE3 content hash of this pass program (`file`, `source`, `cg`, `light_mode`).
    pub fn content_hash(&self) -> [u8; 16] {
        let mut h = blake3::Hasher::new();
        let file_bytes = self.file.as_os_str().as_encoded_bytes();
        h.update(&(file_bytes.len() as u64).to_le_bytes());
        h.update(file_bytes);
        h.update(&(self.source.len() as u64).to_le_bytes());
        h.update(self.source.as_bytes());
        h.update(&[u8::from(self.cg)]);
        match &self.light_mode {
            Some(lm) => {
                h.update(&[1]);
                h.update(&(lm.len() as u64).to_le_bytes());
                h.update(lm.as_bytes());
            }
            None => {
                h.update(&[0]);
            }
        }
        let mut out = [0u8; 16];
        out.copy_from_slice(&h.finalize().as_bytes()[..16]);
        out
    }
}

/// Where `#include`s are found.
#[derive(Debug, Clone, Default)]
pub struct Includes {
    /// The project root (`Assets/...`, `Modules/...`, and other project-root-relative includes).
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
    /// Precomputed depth-stripped fragment WGSL (`without_depth_output`) for targets without a
    /// depth attachment, populated at compile time so mobile builds need no runtime WGSL rewrite.
    #[serde(default)]
    pub fragment_without_depth: Option<(String, String)>,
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
#[cfg(feature = "compile")]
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
    #[cfg(feature = "compile")]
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
                    // Unity 6000.0.71f1 ignores trailing options on `multi_compile_fwdbase_fullshadows`.
                    let opts: &[String] = if first == "multi_compile_fwdbase_fullshadows" {
                        &[]
                    } else {
                        rest
                    };
                    p.keyword_sets.push((words(&["DIRECTIONAL"]), false));
                    let no_lightmap = opts.iter().any(|w| w == "nolightmap");
                    let no_dyn_lightmap = opts.iter().any(|w| w == "nodynlightmap");
                    let no_shadow = opts.iter().any(|w| w == "noshadow");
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
                    if !opts.iter().any(|w| w == "nodirlightmap") {
                        p.keyword_sets
                            .push((words(&["DIRLIGHTMAP_COMBINED"]), true));
                    }
                    if !opts.iter().any(|w| w == "novertexlight") {
                        p.keyword_sets.push((words(&["VERTEXLIGHT_ON"]), true));
                    }
                    // The main light's shadows, collected in screen space, and shadowmask.
                    if !no_shadow {
                        p.keyword_sets.push((words(&["SHADOWS_SCREEN"]), true));
                        if !opts.iter().any(|w| w == "noshadowmask") {
                            p.keyword_sets.push((words(&["SHADOWS_SHADOWMASK"]), true));
                        }
                    }
                    if !(no_lightmap && no_shadow) {
                        p.keyword_sets
                            .push((words(&["LIGHTMAP_SHADOW_MIXING"]), true));
                    }
                }
                "multi_compile_prepassfinal" => {
                    // A Deferred pass: ambient from light probes or a lightmap, as a forward base
                    // pass has it (a renderer without a lightmap samples the probes: tests/projects/
                    // builtinfx deferred_volume_*, the flat ambient under no light), an HDR light
                    // buffer, the shadow mask.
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
                    if !rest.iter().any(|w| w == "nodirlightmap") {
                        p.keyword_sets
                            .push((words(&["DIRLIGHTMAP_COMBINED"]), true));
                    }
                    if !no_dyn_lightmap {
                        p.keyword_sets.push((words(&["DYNAMICLIGHTMAP_ON"]), true));
                    }
                    p.keyword_sets.push((words(&["UNITY_HDR_ON"]), true));
                    if !rest.iter().any(|w| w == "noshadowmask") {
                        p.keyword_sets.push((words(&["SHADOWS_SHADOWMASK"]), true));
                    }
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
                        if !rest.iter().any(|w| w == "noshadowmask") {
                            p.keyword_sets.push((words(&["SHADOWS_SHADOWMASK"]), true));
                        }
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

#[cfg(feature = "compile")]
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

/// The keyword Unbound adds for the variant of a framebuffer-fetching program drawn into a
/// multisampled target: its fetch reads each fragment's own sample ([`fetch::rewrite`]).
pub const FETCH_MULTISAMPLED: &str = "UNBOUND_FETCH_MULTISAMPLED";

/// A compiler diagnostic (error or warning) reported by [`ShaderCompiler::check_program`] or
/// [`ShaderCompiler::check_compute`]. Line numbers are 1-based relative to the input program text.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Diagnostic {
    pub message: String,
    pub details: String,
    pub line: u32,
    pub is_warning: bool,
}

#[cfg(feature = "compile")]
include!("compiler.rs");
