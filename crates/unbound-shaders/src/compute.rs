//! Compute shaders (`.compute` files): kernels compiled from Unity's sources to WGSL compute
//! programs. The same pipeline as draw programs (Unity preprocessing, glslang, naga); resources
//! keep their names and are bound in group 0 one after another, so the renderer binds a
//! dispatch's buffers, textures and uniforms by name, as `ComputeShader.SetBuffer` names them.
use crate::targets::Variant;
use crate::{
    Program, ShaderCompiler, TextureDim, Uniform,
    fit::{
        Stage, align_uniform_members, pad_array_elements, parse, scan, strip_relaxed_precision,
        texture_dim, uniform, unify_int_signedness,
    },
};
use anyhow::{Context, Result, anyhow, bail};
use naga::{AddressSpace, Expression, ImageClass, Module, ResourceBinding, TypeInner};
use serde::{Deserialize, Serialize};
use std::{collections::HashSet, path::PathBuf, sync::Arc};

/// A `.compute` file.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct ComputeProgram {
    pub file: PathBuf,
    pub source: String,
}

impl ComputeProgram {
    fn as_program(&self) -> Program {
        Program {
            file: self.file.clone(),
            source: self.source.clone(),
            cg: false,
            light_mode: None,
        }
    }
}

/// A kernel a `#pragma kernel` declares, with the defines it adds.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Kernel {
    pub name: String,
    pub defines: Vec<(String, String)>,
}

/// What a compute file declares: its kernels in order and its keyword sets.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct ComputePragmas {
    pub kernels: Vec<Kernel>,
    pub keyword_sets: Vec<(Vec<String>, bool)>,
}

/// A uniform block (a `cbuffer`, or `$Globals` for loose uniforms), filled by member name.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct UniformBlock {
    pub name: String,
    pub binding: u32,
    pub size: u32,
    pub uniforms: Vec<Uniform>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum ResourceKind {
    /// A structured or byte-address buffer.
    Buffer { read_only: bool },
    /// A sampled texture: `sample` is `float`, `sint`, `uint` or `depth`.
    Texture {
        dim: TextureDim,
        sample: String,
        multisampled: bool,
    },
    /// A RW texture: its format (naga's name, e.g. `Rgba8Unorm`) and whether it is only written.
    StorageTexture {
        dim: TextureDim,
        format: String,
        write_only: bool,
    },
    /// A sampler: of the texture `sampler_<name>` pairs with, or an inline state its name spells
    /// (`linear`/`point`/`trilinear`, `clamp`/`repeat`/`mirror`/`mirroronce`). `unfiltered`: it
    /// samples (gathers) an integer texture, which no filtering sampler may.
    Sampler {
        texture: Option<String>,
        comparison: bool,
        unfiltered: bool,
    },
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct KernelResource {
    pub name: String,
    pub binding: u32,
    pub kind: ResourceKind,
}

/// A kernel compiled for the renderer: group 0 holds its uniform blocks and resources at the
/// bindings listed.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CompiledKernel {
    pub wgsl: String,
    pub entry: String,
    pub workgroup_size: [u32; 3],
    pub blocks: Vec<UniformBlock>,
    pub resources: Vec<KernelResource>,
    pub keywords: Vec<String>,
}

impl ComputePragmas {
    fn read(pragmas: &[crate::preprocess::Pragma]) -> ComputePragmas {
        let mut out = ComputePragmas::default();
        for pragma in pragmas {
            let Some((first, rest)) = pragma.words.split_first() else {
                continue;
            };
            match first.as_str() {
                "kernel" => {
                    let Some((name, defines)) = rest.split_first() else {
                        continue;
                    };
                    let defines = defines
                        .iter()
                        .map(|d| match d.split_once('=') {
                            Some((k, v)) => (k.to_string(), v.to_string()),
                            None => (d.to_string(), "1".to_string()),
                        })
                        .collect();
                    out.kernels.push(Kernel {
                        name: name.clone(),
                        defines,
                    });
                }
                other
                    if other.starts_with("multi_compile")
                        || other.starts_with("shader_feature") =>
                {
                    let none = other.starts_with("shader_feature")
                        || rest.iter().any(|k| k.chars().all(|c| c == '_'));
                    let keywords: Vec<String> = rest
                        .iter()
                        .filter(|k| !k.chars().all(|c| c == '_'))
                        .cloned()
                        .collect();
                    if !keywords.is_empty() {
                        out.keyword_sets.push((keywords, none));
                    }
                }
                _ => {}
            }
        }
        out
    }

    /// The keywords a dispatch with `enabled` keywords compiles with (as [`crate::Pragmas::select`]).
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

impl ShaderCompiler {
    /// The kernels and keyword sets of a compute file.
    pub fn compute_pragmas(&mut self, program: &ComputeProgram) -> Result<ComputePragmas> {
        self.compute_pragmas_with_deps(program).map(|(p, _)| p)
    }

    pub(crate) fn compute_pragmas_with_deps(
        &mut self,
        program: &ComputeProgram,
    ) -> Result<(ComputePragmas, crate::precache::Deps)> {
        if let Some(hit) = self.compute_pragmas.get(program) {
            return Ok(hit.clone());
        }
        let pre_path = self.cache_dir().map(|dir| {
            let pre_key = crate::precache::compute_pragmas_key(&self.settings, program);
            dir.join(format!("cp-{pre_key}.json"))
        });
        if let Some(path) = &pre_path
            && let Some(cached) =
                crate::precache::read_json::<crate::precache::CachedComputePragmas>(path)
            && self.file_hashes.deps_valid(&cached.deps)
        {
            let entry = (cached.pragmas, cached.deps);
            self.compute_pragmas.insert(program.clone(), entry.clone());
            return Ok(entry);
        }
        let p = program.as_program();
        let defines = self.defines(
            &p,
            &[],
            &[],
            &Variant::COMPUTE,
            true,
            "SHADER_STAGE_COMPUTE",
        );
        let mut deps = crate::precache::DepRecorder::default();
        let out = self.preprocess_pragmas_only_tracked(&p, &defines, Some(&mut deps))?;
        let pragmas = ComputePragmas::read(&out.pragmas);
        let deps = deps.into_deps();
        if let Some(path) = &pre_path {
            crate::precache::write_json(
                path,
                &crate::precache::CachedComputePragmas {
                    deps: deps.clone(),
                    pragmas: pragmas.clone(),
                },
            );
        }
        let entry = (pragmas, deps);
        self.compute_pragmas.insert(program.clone(), entry.clone());
        Ok(entry)
    }

    /// A compute file's declared keywords (`ComputeShader.keywordSpace`) under the given rules
    /// ([`crate::keywords`]): an error when the file cannot be preprocessed or declares a form the
    /// rules do not know (the space is then unknown, not empty). Cached in memory and, when
    /// `settings.cache_dir` is set, on disk with full `#include` dependency validation; errors are
    /// never cached.
    pub fn compute_keywords(
        &mut self,
        program: &ComputeProgram,
    ) -> Result<Vec<crate::keywords::Declared>> {
        self.compute_keywords_with_deps(program).map(|(k, _)| k)
    }

    /// Like [`ShaderCompiler::compute_keywords`], also returning the `#include` dependency closure.
    pub fn compute_keywords_with_deps(
        &mut self,
        program: &ComputeProgram,
    ) -> Result<(Vec<crate::keywords::Declared>, crate::precache::Deps)> {
        if let Some(hit) = self.compute_keywords.get(program) {
            return Ok(hit.clone());
        }
        let pre_path = self.cache_dir().map(|dir| {
            let pre_key = crate::precache::compute_keywords_key(&self.settings, program);
            dir.join(format!("ckw-{pre_key}.json"))
        });
        if let Some(path) = &pre_path
            && let Some(cached) =
                crate::precache::read_json::<crate::precache::CachedComputeKeywords>(path)
            && self.file_hashes.deps_valid(&cached.deps)
        {
            let entry = (cached.keywords, cached.deps);
            self.compute_keywords.insert(program.clone(), entry.clone());
            return Ok(entry);
        }
        let p = program.as_program();
        let defines = self.defines(
            &p,
            &[],
            &[],
            &Variant::COMPUTE,
            true,
            "SHADER_STAGE_COMPUTE",
        );
        let mut deps = crate::precache::DepRecorder::default();
        let out = self.preprocess_pragmas_only_tracked(&p, &defines, Some(&mut deps))?;
        let keywords = crate::keywords::compute_space(&out.pragmas)?;
        let deps = deps.into_deps();
        if let Some(path) = &pre_path {
            crate::precache::write_json(
                path,
                &crate::precache::CachedComputeKeywords {
                    deps: deps.clone(),
                    keywords: keywords.clone(),
                },
            );
        }
        let entry = (keywords, deps);
        self.compute_keywords.insert(program.clone(), entry.clone());
        Ok(entry)
    }

    /// A kernel's `[numthreads(x, y, z)]` workgroup size after verifying compilation. On a warm
    /// disk-cache hit, validates dependencies and reads the cached workgroup size directly from
    /// the pre-preprocess compute index without preprocessing, compiling, or reading WGSL. On a
    /// miss, runs [`ShaderCompiler::compile_kernel`] so compile errors are reported identically.
    pub fn kernel_workgroup_size(
        &mut self,
        program: &ComputeProgram,
        kernel: &str,
        keywords: &[String],
    ) -> Result<[u32; 3]> {
        self.kernel_workgroup_size_with_deps(program, kernel, keywords)
            .map(|(size, _)| size)
    }

    /// Like [`ShaderCompiler::kernel_workgroup_size`], also returning the merged `#include`
    /// dependency closure from pragma discovery and kernel compilation.
    pub fn kernel_workgroup_size_with_deps(
        &mut self,
        program: &ComputeProgram,
        kernel: &str,
        keywords: &[String],
    ) -> Result<([u32; 3], crate::precache::Deps)> {
        let (pragmas, pragma_deps) = self.compute_pragmas_with_deps(program)?;
        let declared = pragmas
            .kernels
            .iter()
            .find(|k| k.name == kernel)
            .ok_or_else(|| anyhow!("no kernel `{kernel}` (#pragma kernel)"))?;
        let selected = pragmas.select(keywords);
        let wg_key = (program.clone(), kernel.to_string(), selected.clone());
        if let Some(hit) = self.compute_workgroup_sizes.get(&wg_key) {
            return Ok(hit.clone());
        }
        if let Some(dir) = self.cache_dir() {
            let pre_key = crate::precache::compute_kernel_key(
                &self.settings,
                program,
                kernel,
                &declared.defines,
                &selected,
                &[],
            );
            let pre_path = dir.join(format!("ck-{pre_key}.json"));
            if let Some(index) =
                crate::precache::read_json::<crate::precache::CachedComputeIndex>(&pre_path)
                && self.file_hashes.deps_valid(&index.deps)
            {
                let mut merged = crate::precache::DepRecorder::default();
                merged.merge(&pragma_deps);
                merged.merge(&index.deps);
                let entry = (index.workgroup_size, merged.into_deps());
                self.compute_workgroup_sizes.insert(wg_key, entry.clone());
                return Ok(entry);
            }
        }
        let compiled = self.compile_kernel(program, kernel, keywords, &[])?;
        if let Some(hit) = self.compute_workgroup_sizes.get(&wg_key) {
            return Ok(hit.clone());
        }
        Ok((compiled.workgroup_size, pragma_deps))
    }

    /// A kernel's variant for the enabled keywords, its RW textures in the given formats (naga
    /// names: `Rgba8Unorm`, `Rgba16Float`, ...; others take the format glslang inferred).
    pub fn compile_kernel(
        &mut self,
        program: &ComputeProgram,
        kernel: &str,
        keywords: &[String],
        storage_formats: &[(String, String)],
    ) -> Result<Arc<CompiledKernel>> {
        let (pragmas, pragma_deps) = self.compute_pragmas_with_deps(program)?;
        let declared = pragmas
            .kernels
            .iter()
            .find(|k| k.name == kernel)
            .ok_or_else(|| anyhow!("no kernel `{kernel}` (#pragma kernel)"))?;
        let selected = pragmas.select(keywords);
        let mem_key = (
            program.clone(),
            kernel.to_string(),
            selected.clone(),
            storage_formats.to_vec(),
        );
        if let Some(compiled) = self.compute_memory.get(&mem_key) {
            return Ok(compiled.clone());
        }
        let cache_dir = self.cache_dir();
        let pre_path = cache_dir.as_ref().map(|dir| {
            let pre_key = crate::precache::compute_kernel_key(
                &self.settings,
                program,
                kernel,
                &declared.defines,
                &selected,
                storage_formats,
            );
            dir.join(format!("ck-{pre_key}.json"))
        });
        if let (Some(dir), Some(path)) = (&cache_dir, &pre_path)
            && let Some(index) =
                crate::precache::read_json::<crate::precache::CachedComputeIndex>(path)
            && self.file_hashes.deps_valid(&index.deps)
            && let Some(compiled) = crate::precache::read_json::<CompiledKernel>(
                &dir.join(format!("k-{}.json", index.compiled_hash)),
            )
        {
            if storage_formats.is_empty() {
                let mut merged = crate::precache::DepRecorder::default();
                merged.merge(&pragma_deps);
                merged.merge(&index.deps);
                self.compute_workgroup_sizes.insert(
                    (program.clone(), kernel.to_string(), selected.clone()),
                    (compiled.workgroup_size, merged.into_deps()),
                );
            }
            let compiled = Arc::new(compiled);
            self.compute_memory.insert(mem_key, compiled.clone());
            return Ok(compiled);
        }
        let p = program.as_program();
        let mut defines = self.defines(
            &p,
            &selected,
            &[],
            &Variant::COMPUTE,
            true,
            "SHADER_STAGE_COMPUTE",
        );
        defines.extend(declared.defines.iter().cloned());
        let mut deps = crate::precache::DepRecorder::default();
        let source = typed_scalar_buffers_as_structured(
            &self.preprocess_tracked(&p, &defines, Some(&mut deps))?.text,
        );
        let opengl = self.settings.opengl_shading_language;
        let hash = kernel_cache_key(&source, kernel, &selected, storage_formats, opengl);
        let cached = cache_dir.as_ref().map(|d| d.join(format!("k-{hash}.json")));
        if let Some(path) = &cached
            && let Ok(text) = std::fs::read_to_string(path)
            && let Ok(compiled) = serde_json::from_str::<CompiledKernel>(&text)
        {
            let kernel_deps = deps.into_deps();
            if let Some(pre) = &pre_path {
                crate::precache::write_json(
                    pre,
                    &crate::precache::CachedComputeIndex {
                        deps: kernel_deps.clone(),
                        compiled_hash: hash,
                        workgroup_size: compiled.workgroup_size,
                    },
                );
            }
            if storage_formats.is_empty() {
                let mut merged = crate::precache::DepRecorder::default();
                merged.merge(&pragma_deps);
                merged.merge(&kernel_deps);
                self.compute_workgroup_sizes.insert(
                    (program.clone(), kernel.to_string(), selected.clone()),
                    (compiled.workgroup_size, merged.into_deps()),
                );
            }
            let compiled = Arc::new(compiled);
            self.compute_memory.insert(mem_key, compiled.clone());
            return Ok(compiled);
        }
        let spv = self.glslang(&source, shaderc::ShaderKind::Compute, kernel, &program.file)?;
        let mut compiled = fit_kernel(&spv, storage_formats, opengl)
            .with_context(|| format!("kernel `{kernel}` of {}", program.file.display()))?;
        compiled.keywords = selected.clone();
        let kernel_deps = deps.into_deps();
        if let Some(path) = &cached
            && crate::precache::write_json(path, &compiled)
            && let Some(pre) = &pre_path
        {
            crate::precache::write_json(
                pre,
                &crate::precache::CachedComputeIndex {
                    deps: kernel_deps.clone(),
                    compiled_hash: hash,
                    workgroup_size: compiled.workgroup_size,
                },
            );
        }
        if storage_formats.is_empty() {
            let mut merged = crate::precache::DepRecorder::default();
            merged.merge(&pragma_deps);
            merged.merge(&kernel_deps);
            self.compute_workgroup_sizes.insert(
                (program.clone(), kernel.to_string(), selected),
                (compiled.workgroup_size, merged.into_deps()),
            );
        }
        let compiled = Arc::new(compiled);
        self.compute_memory.insert(mem_key, compiled.clone());
        Ok(compiled)
    }
}

/// The element types a typed buffer (`Buffer<T>`, `RWBuffer<T>`) may have to be read and
/// written as a structured buffer: one 32-bit scalar per element, whose bits a GraphicsBuffer
/// holds as they are (an `R32_UINT`/`R32_SINT`/`R32_FLOAT` view of it).
const TYPED_SCALARS: [&str; 7] = ["uint", "int", "float", "dword", "uint1", "int1", "float1"];

/// A kernel's typed buffers of one 32-bit scalar per element as structured buffers of it:
/// the shader translator takes no buffer-dimensioned images, and such a buffer's elements are
/// the words of the GraphicsBuffer bound to it either way (the Visual Effect Graph package's
/// indirect-argument kernel writes its arguments into a `RWBuffer<uint>`). Typed buffers of
/// other elements (vectors, formats narrower than 32 bits) are left as they are and fail to
/// translate, loudly.
fn typed_scalar_buffers_as_structured(source: &str) -> String {
    let bytes = source.as_bytes();
    let identifier = |b: u8| b.is_ascii_alphanumeric() || b == b'_';
    let mut out = String::with_capacity(source.len());
    let mut copied = 0;
    let mut at = 0;
    while let Some(found) = source[at..].find("Buffer") {
        let start = found + at;
        at = start + "Buffer".len();
        // `RWBuffer` or `Buffer`, as a whole word.
        let word = if start >= 2 && &bytes[start - 2..start] == b"RW" {
            start - 2
        } else {
            start
        };
        if word > 0 && identifier(bytes[word - 1]) {
            continue;
        }
        let rest = &source[at..];
        let open = rest.len() - rest.trim_start().len();
        if !rest[open..].starts_with('<') {
            continue;
        }
        let Some(close) = rest[open..].find('>') else {
            continue;
        };
        let element = rest[open + 1..open + close].trim();
        if !TYPED_SCALARS.contains(&element) {
            continue;
        }
        out.push_str(&source[copied..word]);
        out.push_str(if word == start {
            "StructuredBuffer<"
        } else {
            "RWStructuredBuffer<"
        });
        out.push_str(element);
        out.push('>');
        at += open + close + 1;
        copied = at;
    }
    out.push_str(&source[copied..]);
    out
}

pub(crate) fn storage_format(name: &str) -> Option<naga::StorageFormat> {
    use naga::StorageFormat as F;
    Some(match name {
        "R8Unorm" => F::R8Unorm,
        "Rg8Unorm" => F::Rg8Unorm,
        "R16Unorm" => F::R16Unorm,
        "R16Float" => F::R16Float,
        "R32Float" => F::R32Float,
        "R32Uint" => F::R32Uint,
        "R32Sint" => F::R32Sint,
        "Rg16Unorm" => F::Rg16Unorm,
        "Rg16Float" => F::Rg16Float,
        "Rg32Float" => F::Rg32Float,
        "Rgba8Unorm" => F::Rgba8Unorm,
        "R8Snorm" => F::R8Snorm,
        "Rg8Snorm" => F::Rg8Snorm,
        "Rgba8Snorm" => F::Rgba8Snorm,
        "R16Snorm" => F::R16Snorm,
        "Rg16Snorm" => F::Rg16Snorm,
        "Rgba16Snorm" => F::Rgba16Snorm,
        "Rgb10a2Uint" => F::Rgb10a2Uint,
        "Rgba16Unorm" => F::Rgba16Unorm,
        "Rgba16Float" => F::Rgba16Float,
        "Rgba32Float" => F::Rgba32Float,
        "Rgba32Uint" => F::Rgba32Uint,
        "Rgba32Sint" => F::Rgba32Sint,
        "Rg11b10Ufloat" => F::Rg11b10Ufloat,
        "Rgb10a2Unorm" => F::Rgb10a2Unorm,
        "R8Uint" => F::R8Uint,
        "R8Sint" => F::R8Sint,
        "R16Uint" => F::R16Uint,
        "R16Sint" => F::R16Sint,
        "Rg8Uint" => F::Rg8Uint,
        "Rg8Sint" => F::Rg8Sint,
        "Rg16Uint" => F::Rg16Uint,
        "Rg16Sint" => F::Rg16Sint,
        "Rg32Uint" => F::Rg32Uint,
        "Rg32Sint" => F::Rg32Sint,
        "Rgba8Uint" => F::Rgba8Uint,
        "Rgba8Sint" => F::Rgba8Sint,
        "Rgba16Uint" => F::Rgba16Uint,
        "Rgba16Sint" => F::Rgba16Sint,
        _ => return None,
    })
}

/// The globals a module reads as images (`ImageLoad`) anywhere.
pub(crate) fn loaded_images(module: &Module) -> HashSet<naga::Handle<naga::GlobalVariable>> {
    let mut loaded = HashSet::new();
    let functions = module
        .functions
        .iter()
        .map(|(_, f)| f)
        .chain(module.entry_points.iter().map(|e| &e.function));
    for f in functions {
        for (_, e) in f.expressions.iter() {
            if let Expression::ImageLoad { image, .. } = e
                && let Expression::GlobalVariable(g) = f.expressions[*image]
            {
                loaded.insert(g);
            }
        }
    }
    loaded
}

/// The sampler globals a module samples or gathers an integer texture with.
fn integer_samplers(module: &Module) -> HashSet<naga::Handle<naga::GlobalVariable>> {
    let mut found = HashSet::new();
    let functions = module
        .functions
        .iter()
        .map(|(_, f)| f)
        .chain(module.entry_points.iter().map(|e| &e.function));
    for f in functions {
        for (_, e) in f.expressions.iter() {
            if let Expression::ImageSample { image, sampler, .. } = e
                && let Expression::GlobalVariable(i) = f.expressions[*image]
                && let Expression::GlobalVariable(s) = f.expressions[*sampler]
                && let TypeInner::Image {
                    class:
                        ImageClass::Sampled {
                            kind: naga::ScalarKind::Sint | naga::ScalarKind::Uint,
                            ..
                        },
                    ..
                } = module.types[module.global_variables[i].ty].inner
            {
                found.insert(s);
            }
        }
    }
    found
}

/// Binds a kernel's resources in group 0 by order, reads its uniform blocks, sets its RW
/// textures' formats and access, and writes WGSL.
/// `opengl_shading_language`: the kernel runs as OpenGL shading language
/// (`Settings::opengl_shading_language`): fetches need a raw binding beside comparisons.
fn fit_kernel(
    spv: &[u32],
    storage_formats: &[(String, String)],
    opengl_shading_language: bool,
) -> Result<CompiledKernel> {
    // GLSL fetches use an ordinary image binding alongside a comparison binding.
    let separated = if opengl_shading_language {
        Some(crate::samplers::separate_depth_fetches(spv)?)
    } else {
        None
    };
    let spv = separated.as_deref().unwrap_or(spv);
    // A texture sampled through several samplers: a variable for each (the renderer binds a
    // resource by its name, the texture's).
    let primary = crate::samplers::primary_samplers(&crate::samplers::sampled_pairs(spv)?);
    let words = scan(
        &unify_int_signedness(&pad_array_elements(&align_uniform_members(
            &strip_relaxed_precision(&crate::samplers::one_sampler_per_texture(spv, &primary)?),
        )?)?)?,
        Stage::Compute,
    )?
    .words;
    // Compute programs have no clip space.
    let mut module = parse(&words, crate::fit::ClipSpace::Renderer).context("compute program")?;
    if opengl_shading_language {
        crate::fit::loads_no_compared_texture(&module)?;
    }
    let entry = module
        .entry_points
        .iter()
        .find(|e| e.stage == naga::ShaderStage::Compute)
        .ok_or_else(|| anyhow!("no compute entry point"))?;
    let workgroup_size = entry.workgroup_size;
    let loaded = loaded_images(&module);
    let integer_samplers = integer_samplers(&module);
    let mut blocks = Vec::new();
    let mut resources = Vec::new();
    let mut next = 0u32;
    let handles: Vec<_> = module.global_variables.iter().map(|(h, _)| h).collect();
    for h in handles {
        let g = module.global_variables[h].clone();
        let mut name = g.name.clone().unwrap_or_default();
        let kind = match g.space {
            AddressSpace::Uniform => {
                let TypeInner::Struct { members, span } = &module.types[g.ty].inner else {
                    bail!("uniform block `{name}` is not a struct");
                };
                let uniforms = members
                    .iter()
                    .filter_map(|m| uniform(&module, m.name.as_deref()?, m.ty, m.offset))
                    .collect();
                blocks.push(UniformBlock {
                    // glslang's cbuffer variables are anonymous; their struct type has the
                    // cbuffer's name (a constant buffer binds to the cbuffer by it).
                    name: Some(name.clone())
                        .filter(|n| !n.is_empty())
                        .or_else(|| module.types[g.ty].name.clone())
                        .unwrap_or_default(),
                    binding: next,
                    size: *span,
                    uniforms,
                });
                None
            }
            AddressSpace::Storage { access } => Some(ResourceKind::Buffer {
                read_only: !access.contains(naga::StorageAccess::STORE),
            }),
            AddressSpace::Handle => match module.types[g.ty].inner.clone() {
                TypeInner::Sampler { comparison } => {
                    let texture = name
                        .strip_prefix("sampler_")
                        .or_else(|| name.strip_prefix("sampler"))
                        .filter(|t| !t.is_empty())
                        .map(str::to_string);
                    Some(ResourceKind::Sampler {
                        texture,
                        comparison,
                        unfiltered: integer_samplers.contains(&h),
                    })
                }
                TypeInner::Image {
                    dim,
                    arrayed,
                    class,
                } => {
                    name = crate::samplers::variable_texture(&name).to_string();
                    let dim = texture_dim(&name, dim, arrayed)?;
                    match class {
                        ImageClass::Sampled { kind, multi } => {
                            if multi && dim != TextureDim::D2 {
                                bail!("multisampled texture `{name}` must be two-dimensional");
                            }
                            Some(ResourceKind::Texture {
                                dim,
                                multisampled: multi,
                                sample: match kind {
                                    naga::ScalarKind::Sint => "sint",
                                    naga::ScalarKind::Uint => "uint",
                                    _ => "float",
                                }
                                .into(),
                            })
                        }
                        ImageClass::Depth { multi } => {
                            if multi && dim != TextureDim::D2 {
                                bail!("multisampled texture `{name}` must be two-dimensional");
                            }
                            Some(ResourceKind::Texture {
                                dim,
                                sample: "depth".into(),
                                multisampled: multi,
                            })
                        }
                        ImageClass::Storage { format, .. } => {
                            let format = storage_formats
                                .iter()
                                .find(|(n, _)| *n == name)
                                .and_then(|(_, f)| storage_format(f))
                                .unwrap_or(format);
                            let write_only = !loaded.contains(&h);
                            let access = if write_only {
                                naga::StorageAccess::STORE
                            } else {
                                naga::StorageAccess::LOAD | naga::StorageAccess::STORE
                            };
                            let ty = module.types.insert(
                                naga::Type {
                                    name: None,
                                    inner: TypeInner::Image {
                                        dim: match dim {
                                            TextureDim::D3 => naga::ImageDimension::D3,
                                            TextureDim::Cube | TextureDim::CubeArray => {
                                                naga::ImageDimension::Cube
                                            }
                                            _ => naga::ImageDimension::D2,
                                        },
                                        arrayed,
                                        class: ImageClass::Storage { format, access },
                                    },
                                },
                                naga::Span::UNDEFINED,
                            );
                            module.global_variables[h].ty = ty;
                            Some(ResourceKind::StorageTexture {
                                dim,
                                format: format!("{format:?}"),
                                write_only,
                            })
                        }
                        ImageClass::External => bail!("external texture `{name}` is not supported"),
                    }
                }
                other => bail!("resource `{name}` ({other:?}) is not supported"),
            },
            _ => continue,
        };
        module.global_variables[h].binding = Some(ResourceBinding {
            group: 0,
            binding: next,
        });
        if let Some(kind) = kind {
            resources.push(KernelResource {
                name,
                binding: next,
                kind,
            });
        }
        next += 1;
    }
    // Image stores through a parameter would need the parameter's type changed too: rare.
    reject_storage_texture_params(&module)?;
    // Promote read-only constant-array locals into named module constants before WGSL emission.
    crate::fit::promote_readonly_const_locals(&mut module);
    // A safeguard: the kernel fitting inserts no types after their users today.
    crate::fit::order_types(&mut module);
    let info = naga::valid::Validator::new(
        naga::valid::ValidationFlags::all(),
        naga::valid::Capabilities::all(),
    )
    .validate(&module)
    .map_err(|e| anyhow!("invalid after fitting: {}", e.emit_to_string("")))?;
    let wgsl =
        naga::back::wgsl::write_string(&module, &info, naga::back::wgsl::WriterFlags::empty())
            .map_err(|e| anyhow!("writing WGSL: {e}"))?;
    let entry = crate::fit::wgsl_entry(&wgsl, naga::ShaderStage::Compute)?;
    Ok(CompiledKernel {
        wgsl,
        entry,
        workgroup_size,
        blocks,
        resources,
        keywords: Vec::new(),
    })
}

/// Rejects `RWTexture*` passed as a function argument (rewriting the storage format/access on
/// global variables would leave parameter types mismatched). Shared by compute and fragment fitting.
pub(crate) fn reject_storage_texture_params(module: &naga::Module) -> Result<()> {
    for f in module.functions.iter().map(|(_, f)| f) {
        for arg in &f.arguments {
            if matches!(
                module.types[arg.ty].inner,
                TypeInner::Image {
                    class: ImageClass::Storage { .. },
                    ..
                }
            ) {
                bail!("RW textures passed to functions are not supported");
            }
        }
    }
    Ok(())
}

/// The kernel cache key: every input is length-prefixed, so two different inputs cannot join
/// into the same bytes ("ab"+"c" vs "a"+"bc"); the `kernel-v2` tag keeps keys of the earlier
/// unprefixed layout from ever matching.
fn kernel_cache_key(
    source: &str,
    kernel: &str,
    keywords: &[String],
    storage_formats: &[(String, String)],
    opengl_shading_language: bool,
) -> String {
    fn field(h: &mut blake3::Hasher, bytes: &[u8]) {
        h.update(&(bytes.len() as u64).to_le_bytes());
        h.update(bytes);
    }
    let mut h = crate::cache_key_hasher();
    h.update(b"kernel-v2");
    h.update(&[opengl_shading_language as u8]);
    field(&mut h, source.as_bytes());
    field(&mut h, kernel.as_bytes());
    h.update(&(keywords.len() as u64).to_le_bytes());
    for keyword in keywords {
        field(&mut h, keyword.as_bytes());
    }
    h.update(&(storage_formats.len() as u64).to_le_bytes());
    for (name, format) in storage_formats {
        field(&mut h, name.as_bytes());
        field(&mut h, format.as_bytes());
    }
    h.finalize().to_hex().to_string()
}

#[cfg(test)]
#[path = "compute_tests.rs"]
mod tests;
