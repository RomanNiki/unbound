//! Compute shaders (`.compute` files): kernels compiled from Unity's sources to WGSL compute
//! programs. The same pipeline as draw programs (Unity preprocessing, glslang, naga); resources
//! keep their names and are bound in group 0 one after another, so the renderer binds a
//! dispatch's buffers, textures and uniforms by name, as `ComputeShader.SetBuffer` names them.
use super::{
    CompiledKernel, ComputePragmas, ComputeProgram, Kernel, KernelResource, ResourceKind,
    UniformBlock,
};
use crate::targets::Variant;
use crate::{
    Program, ShaderCompiler, TextureDim,
    fit::{
        Stage, align_uniform_members, pad_array_elements, parse, scan, strip_relaxed_precision,
        texture_dim, uniform, unify_int_signedness,
    },
};
use anyhow::{Context, Result, anyhow, bail};
use naga::{AddressSpace, Expression, ImageClass, Module, ResourceBinding, TypeInner};
#[cfg(test)]
use std::path::PathBuf;
use std::{collections::HashSet, sync::Arc};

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
mod tests {
    use super::*;
    use crate::Settings;

    #[test]
    fn kernel_cache_key_separates_its_fields() {
        let rw = |pairs: &[(&str, &str)]| -> Vec<(String, String)> {
            pairs
                .iter()
                .map(|(a, b)| (a.to_string(), b.to_string()))
                .collect()
        };
        let keys =
            |words: &[&str]| -> Vec<String> { words.iter().map(|w| w.to_string()).collect() };
        // Field boundaries move without the bytes changing: every key must differ.
        let a = kernel_cache_key(
            "s",
            "CSMain",
            &keys(&[]),
            &rw(&[("ab", "Rgba8Unorm")]),
            false,
        );
        let b = kernel_cache_key(
            "s",
            "CSMain",
            &keys(&[]),
            &rw(&[("a", "bRgba8Unorm")]),
            false,
        );
        let c = kernel_cache_key(
            "s",
            "CSMai",
            &keys(&[]),
            &rw(&[("nab", "Rgba8Unorm")]),
            false,
        );
        let d = kernel_cache_key("s", "CSMain", &keys(&["A B"]), &rw(&[]), false);
        let e = kernel_cache_key("s", "CSMain", &keys(&["A", "B"]), &rw(&[]), false);
        // A kernel compiled for OpenGL's shading language is cached apart.
        assert_ne!(
            kernel_cache_key("s", "CSMain", &keys(&[]), &rw(&[]), false),
            kernel_cache_key("s", "CSMain", &keys(&[]), &rw(&[]), true)
        );
        let all = [&a, &b, &c, &d, &e];
        for (i, x) in all.iter().enumerate() {
            for y in &all[i + 1..] {
                assert_ne!(x, y);
            }
        }
        assert_eq!(
            a,
            kernel_cache_key(
                "s",
                "CSMain",
                &keys(&[]),
                &rw(&[("ab", "Rgba8Unorm")]),
                false
            )
        );
    }

    const SOURCE: &str = r#"
#pragma kernel Fill
#pragma kernel Scale SCALE_TWICE=1
#pragma multi_compile __ OFFSET_ON
RWStructuredBuffer<float> _Values;
StructuredBuffer<float4> _Input;
RWTexture2D<float4> _Result;
Texture2D<float4> _Source;
SamplerState sampler_Source;
float _Factor;
float4 _Tint;
cbuffer Params { uint _Count; float _Offset; };
[numthreads(8, 4, 1)]
void Fill(uint3 id : SV_DispatchThreadID)
{
    float v = _Input[id.x].x * _Factor;
#ifdef OFFSET_ON
    v += _Offset;
#endif
    if (id.x < _Count) _Values[id.x] = v;
    _Result[id.xy] = _Tint * _Source.SampleLevel(sampler_Source, float2(0.5, 0.5), 0);
}
[numthreads(64, 1, 1)]
void Scale(uint3 id : SV_DispatchThreadID)
{
#ifdef SCALE_TWICE
    _Values[id.x] = _Values[id.x] * 2;
#endif
}
"#;

    fn program() -> ComputeProgram {
        ComputeProgram {
            file: PathBuf::from("Test.compute"),
            source: SOURCE.into(),
        }
    }

    #[test]
    fn typed_scalar_buffers_become_structured_buffers_of_their_element() {
        let source = "RWBuffer<uint> a; Buffer< float > b; RWBuffer<float4> c; StructuredBuffer<uint> d; \
                      RWStructuredBuffer<int> e; ByteAddressBuffer f; MyBuffer<uint> g; Buffer<int>h;";
        assert_eq!(
            typed_scalar_buffers_as_structured(source),
            "RWStructuredBuffer<uint> a; StructuredBuffer<float> b; RWBuffer<float4> c; StructuredBuffer<uint> d; \
                      RWStructuredBuffer<int> e; ByteAddressBuffer f; MyBuffer<uint> g; StructuredBuffer<int>h;"
        );
    }

    /// A character of several bytes right before a typed buffer's name is not split (it is
    /// no identifier's part, so the name is the buffer's).
    #[test]
    fn a_character_of_several_bytes_before_a_typed_buffer_is_not_split() {
        assert_eq!(
            typed_scalar_buffers_as_structured("\"\u{20ac}Buffer<uint>\" Buffer<uint> b;"),
            "\"\u{20ac}StructuredBuffer<uint>\" StructuredBuffer<uint> b;"
        );
    }

    /// A kernel writing a `RWBuffer<uint>` and reading a `Buffer<uint>` translates: both are
    /// the words of their buffers.
    #[test]
    fn a_kernel_with_typed_scalar_buffers_translates() {
        let program = ComputeProgram {
            file: PathBuf::from("Typed.compute"),
            source: "#pragma kernel K\nRWBuffer<uint> outArgs;\nBuffer<uint> counts;\n[numthreads(64,1,1)] void K(uint3 id : SV_DispatchThreadID) { outArgs[id.x * 10] = counts[id.x] + counts.Load(id.x + 1); }".into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let kernel = compiler.compile_kernel(&program, "K", &[], &[]).unwrap();
        assert!(
            kernel.wgsl.contains("outArgs") && kernel.wgsl.contains("counts"),
            "{}",
            kernel.wgsl
        );
        let module = naga::front::wgsl::parse_str(&kernel.wgsl).unwrap();
        let storage = module
            .global_variables
            .iter()
            .filter(|(_, v)| matches!(v.space, naga::AddressSpace::Storage { .. }))
            .count();
        assert_eq!(storage, 2);
    }

    #[test]
    fn packed_float3_buffers_support_whole_vector_and_component_accesses() {
        let program = ComputeProgram {
            file: PathBuf::from("Packed.compute"),
            source: "#pragma kernel Copy\nRWStructuredBuffer<float3> values;\n[numthreads(1,1,1)] void Copy(uint3 id : SV_DispatchThreadID) { float3 v = values[id.x]; values[id.x + 1] = v + 1; values[id.x].y = 9; }".into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let kernel = compiler.compile_kernel(&program, "Copy", &[], &[]).unwrap();
        let module = naga::front::wgsl::parse_str(&kernel.wgsl).unwrap();
        assert!(module.types.iter().any(|(_, t)| matches!(
            t.inner,
            naga::TypeInner::Array {
                size: naga::ArraySize::Dynamic,
                stride: 12,
                ..
            }
        )));
    }

    #[test]
    fn packed_struct_buffers_use_tight_hlsl_offsets_for_float3_fields() {
        let program = ComputeProgram {
            file: PathBuf::from("PackedStruct.compute"),
            source: "#pragma kernel Run
struct OBB {
    float3 corner;
    float3 X;
    float3 Y;
    float3 Z;
    int a;
    int b;
    int c;
    int d;
};
RWStructuredBuffer<OBB> _Boxes;
RWStructuredBuffer<float4> _Out;
float3 Sum(OBB obb) { return obb.corner + obb.X + obb.Y + obb.Z; }
[numthreads(1,1,1)]
void Run(uint3 id : SV_DispatchThreadID) {
    OBB obb = _Boxes[id.x];
    _Out[id.x] = float4(Sum(obb), float(obb.a + obb.b + obb.c + obb.d));
    obb.Y = obb.X;
    _Boxes[id.x] = obb;
    _Boxes[id.x].Z = float3(1, 2, 3);
    _Boxes[id.x].X.y = 4.0;
}"
            .into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let kernel = compiler.compile_kernel(&program, "Run", &[], &[]).unwrap();
        let module = naga::front::wgsl::parse_str(&kernel.wgsl).unwrap();
        // 4 x float3 (48 B) + 4 x int (16 B) = 64 B, not 80 B (std430).
        assert!(
            module.types.iter().any(|(_, t)| matches!(
                t.inner,
                naga::TypeInner::Array {
                    size: naga::ArraySize::Dynamic,
                    stride: 64,
                    ..
                }
            )),
            "expected 64-byte stride in WGSL:\n{}",
            kernel.wgsl
        );
    }

    /// A kernel can fetch stored depth while comparing through a separate binding in GLSL.
    /// Other backends and comparison-only kernels retain their original resource count.
    #[test]
    fn a_kernel_can_load_a_compared_texture_in_opengl_shading_language() {
        let program = |body: &str| ComputeProgram {
            file: PathBuf::from("Depth.compute"),
            source: format!(
                "#pragma kernel K\nTexture2D<float> _Depth;\nSamplerComparisonState sampler_Depth;\nRWStructuredBuffer<float> _Out;\n[numthreads(1, 1, 1)] void K(uint3 id : SV_DispatchThreadID) {{ _Out[0] = {body}; }}"
            ),
        };
        let compile = |body: &str, opengl_shading_language| {
            let mut compiler = ShaderCompiler::new(Settings {
                opengl_shading_language,
                ..Settings::default()
            })
            .unwrap();
            compiler.compile_kernel(&program(body), "K", &[], &[])
        };
        let both = "_Depth.SampleCmpLevelZero(sampler_Depth, float2(0.5, 0.5), 0.5) + _Depth.Load(int3(0, 0, 0))";
        let gl = compile(both, true).unwrap();
        let textures = |kernel: &CompiledKernel| {
            kernel
                .resources
                .iter()
                .filter(|r| matches!(r.kind, ResourceKind::Texture { .. }))
                .count()
        };
        assert_eq!(textures(&gl), 2);
        for sample in ["float", "depth"] {
            assert!(gl.resources.iter().any(|r| r.name == "_Depth" && matches!(&r.kind, ResourceKind::Texture { sample: kind, .. } if kind == sample)));
        }
        assert_eq!(textures(&compile(both, false).unwrap()), 1);
        compile(
            "_Depth.SampleCmpLevelZero(sampler_Depth, float2(0.5, 0.5), 0.5)",
            true,
        )
        .unwrap();
    }

    #[test]
    fn compared_fetches_reject_unavailable_depth_copy_shapes_and_mips() {
        let compile = |array: bool, location: &str, gl: bool| {
            let (texture, sample_coord) = if array {
                ("Texture2DArray<float>", "float3(.25,.5,1)")
            } else {
                ("Texture2D<float>", "float2(.25,.5)")
            };
            let program = ComputeProgram {
                file: PathBuf::from("DepthFetch.compute"),
                source: format!(
                    "#pragma kernel K\n{texture} _Depth; SamplerComparisonState sampler_Depth; RWStructuredBuffer<float2> _Out; [numthreads(1,1,1)] void K(uint3 id : SV_DispatchThreadID) {{ _Out[0] = float2(_Depth.SampleCmpLevelZero(sampler_Depth, {sample_coord}, .5), _Depth.Load({location})); }}"
                ),
            };
            ShaderCompiler::new(Settings {
                opengl_shading_language: gl,
                ..Settings::default()
            })
            .unwrap()
            .compile_kernel(&program, "K", &[], &[])
        };
        // Coordinates outside the original two-texel probe remain valid.
        compile(false, "int3(3,5,0)", true).unwrap();
        for (array, location, message) in [
            (true, "int4(0,0,1,0)", "non-array, single-sampled 2D"),
            (false, "int3(0,0,2)", "constant mip zero"),
            (false, "int3(0,0,id.x)", "constant mip zero"),
        ] {
            let error = compile(array, location, true).unwrap_err();
            assert!(format!("{error:#}").contains(message), "{error:#}");
            compile(array, location, false).unwrap();
        }
    }

    #[test]
    fn reserved_entry_names_match_emitted_wgsl() {
        let program = ComputeProgram {
            file: PathBuf::from("Reserved.compute"),
            source: "#pragma kernel array\nRWStructuredBuffer<float> _Out;\n[numthreads(1, 1, 1)] void array(uint3 id : SV_DispatchThreadID) { _Out[id.x] = 1; }".into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let kernel = compiler
            .compile_kernel(&program, "array", &[], &[])
            .unwrap();
        let module = naga::front::wgsl::parse_str(&kernel.wgsl).unwrap();
        assert_ne!(kernel.entry, "array");
        assert_eq!(module.entry_points[0].name, kernel.entry);
    }

    /// Append, Consume and counter methods compile with each buffer's hidden counter in a block
    /// of its own, `<name>@count`, which the renderer binds to the buffer's counter.
    #[test]
    fn counters_are_blocks_named_after_their_buffers() {
        let program = ComputeProgram {
            file: PathBuf::from("Counters.compute"),
            source: r#"
#pragma kernel Append
#pragma kernel Consume
#pragma kernel Count
AppendStructuredBuffer<uint> _Append;
ConsumeStructuredBuffer<uint> _Consume;
RWStructuredBuffer<uint> _Counter;
RWStructuredBuffer<uint> _Out;
[numthreads(64, 1, 1)] void Append(uint3 id : SV_DispatchThreadID) { if (id.x % 3 == 0) _Append.Append(id.x); }
[numthreads(8, 1, 1)] void Consume(uint3 id : SV_DispatchThreadID) { _Out[id.x] = _Consume.Consume(); }
[numthreads(16, 1, 1)] void Count(uint3 id : SV_DispatchThreadID) { uint i = _Counter.IncrementCounter(); _Counter[i] = id.x; InterlockedAdd(_Out[0], 1); }
"#
            .into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        for (kernel, buffer) in [
            ("Append", "_Append"),
            ("Consume", "_Consume"),
            ("Count", "_Counter"),
        ] {
            let k = compiler.compile_kernel(&program, kernel, &[], &[]).unwrap();
            let names: Vec<_> = k.resources.iter().map(|r| r.name.as_str()).collect();
            let counter = format!("{buffer}@count");
            assert!(names.contains(&buffer), "{kernel}: {names:?}");
            assert!(names.contains(&counter.as_str()), "{kernel}: {names:?}");
            naga::front::wgsl::parse_str(&k.wgsl).unwrap();
        }
    }

    /// A cbuffer's block carries the cbuffer's name, which a constant buffer binds it by
    /// (`ComputeShader.SetConstantBuffer`); loose uniforms stay in `$Global`.
    #[test]
    fn cbuffer_blocks_are_named_after_their_cbuffers() {
        let program = ComputeProgram {
            file: PathBuf::from("Constants.compute"),
            source: "#pragma kernel Read\ncbuffer Params { uint4 _Values; };\nuint _Tag;\nRWStructuredBuffer<uint> _Out;\n[numthreads(4, 1, 1)] void Read(uint id : SV_DispatchThreadID) { _Out[id] = _Values[id] + _Tag; }".into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let k = compiler.compile_kernel(&program, "Read", &[], &[]).unwrap();
        let block = |member: &str| {
            k.blocks
                .iter()
                .find(|b| b.uniforms.iter().any(|u| u.name == member))
                .map(|b| b.name.clone())
        };
        assert_eq!(
            block("_Values").as_deref(),
            Some("Params"),
            "{:?}",
            k.blocks
        );
        assert_eq!(block("_Tag").as_deref(), Some("$Global"), "{:?}", k.blocks);
    }

    /// Render textures of the normalized 16-bit formats are written in them (where the device
    /// lets kernels write them, the renderer stores them so and names them here).
    #[test]
    fn rw_textures_compile_in_normalized_16_bit_formats() {
        use naga::StorageFormat as F;
        assert_eq!(storage_format("Rg16Unorm"), Some(F::Rg16Unorm));
        assert_eq!(storage_format("Rgba16Unorm"), Some(F::Rgba16Unorm));
        assert_eq!(storage_format("R16Unorm"), Some(F::R16Unorm));
        assert_eq!(storage_format("Rgb10a2Uint"), Some(F::Rgb10a2Uint));
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        for (name, wgsl) in [
            ("R16Unorm", "r16unorm"),
            ("Rg16Unorm", "rg16unorm"),
            ("Rgba16Unorm", "rgba16unorm"),
            ("R16Snorm", "r16snorm"),
            ("Rg16Snorm", "rg16snorm"),
            ("Rgba16Snorm", "rgba16snorm"),
        ] {
            let k = compiler
                .compile_kernel(&program(), "Fill", &[], &[("_Result".into(), name.into())])
                .unwrap();
            let result = k.resources.iter().find(|r| r.name == "_Result").unwrap();
            assert_eq!(
                result.kind,
                ResourceKind::StorageTexture {
                    dim: TextureDim::D2,
                    format: name.into(),
                    write_only: true
                }
            );
            assert!(k.wgsl.contains(wgsl), "{}", k.wgsl);
        }
    }

    #[test]
    fn kernels_and_keywords() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let p = compiler.compute_pragmas(&program()).unwrap();
        let names: Vec<_> = p.kernels.iter().map(|k| k.name.as_str()).collect();
        assert_eq!(names, ["Fill", "Scale"]);
        assert_eq!(p.kernels[1].defines, [("SCALE_TWICE".into(), "1".into())]);
        assert_eq!(p.select(&["OFFSET_ON".into()]), ["OFFSET_ON"]);
    }

    /// A buffer with a counter passed to a function, as the Visual Effect Graph's output kernels
    /// append to their indirect buffers: the function works on the buffer the call names.
    #[test]
    fn compiles_a_counter_buffer_passed_to_a_function() {
        let source = "#pragma kernel Append\n\
            struct Kvp { float sortKey; uint index; };\n\
            RWStructuredBuffer<Kvp> outputBuffer0;\n\
            RWStructuredBuffer<Kvp> outputBuffer1;\n\
            void AppendOutput(RWStructuredBuffer<Kvp> outputBuffer, Kvp output, uint slot, uint increment = 1)\n\
            {\n\
                uint at;\n\
                InterlockedAdd(outputBuffer[slot].index, increment, at);\n\
                outputBuffer[at] = output;\n\
            }\n\
            [numthreads(64,1,1)]\n\
            void Append(uint3 id : SV_DispatchThreadID)\n\
            {\n\
                Kvp k; k.sortKey = 1; k.index = id.x;\n\
                AppendOutput(outputBuffer0, k, 0);\n\
                AppendOutput(outputBuffer1, k, 0, 2);\n\
            }\n";
        let program = ComputeProgram {
            file: PathBuf::from("Append.compute"),
            source: source.into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let k = compiler
            .compile_kernel(&program, "Append", &[], &[])
            .unwrap();
        for buffer in ["outputBuffer0", "outputBuffer1"] {
            assert!(
                k.resources.iter().any(
                    |r| r.name == buffer && r.kind == ResourceKind::Buffer { read_only: false }
                ),
                "{buffer} in {:?}",
                k.resources
            );
        }
        assert_eq!(k.wgsl.matches("atomicAdd(").count(), 2, "{}", k.wgsl);
    }

    #[test]
    fn compiles_a_kernel() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let k = compiler
            .compile_kernel(
                &program(),
                "Fill",
                &["OFFSET_ON".into()],
                &[("_Result".into(), "Rgba8Unorm".into())],
            )
            .unwrap();
        assert_eq!(k.workgroup_size, [8, 4, 1]);
        let kind = |n: &str| {
            k.resources
                .iter()
                .find(|r| r.name == n)
                .map(|r| r.kind.clone())
                .unwrap_or_else(|| panic!("{n} in {:?}", k.resources))
        };
        assert_eq!(kind("_Values"), ResourceKind::Buffer { read_only: false });
        assert_eq!(kind("_Input"), ResourceKind::Buffer { read_only: true });
        assert_eq!(
            kind("_Result"),
            ResourceKind::StorageTexture {
                dim: TextureDim::D2,
                format: "Rgba8Unorm".into(),
                write_only: true
            }
        );
        assert!(
            matches!(kind("sampler_Source"), ResourceKind::Sampler { texture: Some(t), .. } if t == "Source" || t == "_Source")
        );
        let members: Vec<_> = k
            .blocks
            .iter()
            .flat_map(|b| b.uniforms.iter().map(|u| u.name.as_str()))
            .collect();
        for name in ["_Factor", "_Tint", "_Count", "_Offset"] {
            assert!(members.contains(&name), "{name} in {members:?}");
        }
        assert!(k.wgsl.contains("@compute"), "{}", k.wgsl);
        assert!(k.wgsl.contains("rgba8unorm"), "{}", k.wgsl);
        let second = compiler
            .compile_kernel(&program(), "Scale", &[], &[])
            .unwrap();
        assert_eq!(second.workgroup_size, [64, 1, 1]);
    }

    /// A sampler that gathers an integer texture is marked unfiltered (STP gathers its packed
    /// depth and motion through a point sampler); one sampling a float texture is not.
    #[test]
    fn samplers_of_integer_textures_are_unfiltered() {
        let program = ComputeProgram {
            file: PathBuf::from("Gather.compute"),
            source: "#pragma kernel Main\nTexture2D<uint> _Ids; Texture2D _Color;\n\
                SamplerState s_point_clamp_sampler; SamplerState s_linear_clamp_sampler;\n\
                RWStructuredBuffer<float> _Out;\n\
                [numthreads(1,1,1)] void Main(uint3 id : SV_DispatchThreadID) \
                { _Out[id.x] = _Ids.GatherRed(s_point_clamp_sampler, float2(0.5, 0.5)).x \
                + _Color.SampleLevel(s_linear_clamp_sampler, float2(0.5, 0.5), 0).x; }"
                .into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let k = compiler.compile_kernel(&program, "Main", &[], &[]).unwrap();
        let unfiltered = |n: &str| {
            k.resources
                .iter()
                .find(|r| r.name == n)
                .map(|r| match r.kind {
                    ResourceKind::Sampler { unfiltered, .. } => unfiltered,
                    _ => panic!("{n} is not a sampler"),
                })
        };
        assert_eq!(unfiltered("s_point_clamp_sampler"), Some(true));
        assert_eq!(unfiltered("s_linear_clamp_sampler"), Some(false));
    }
    #[test]
    fn multisampled_compute_loads_preserve_sample_queries() {
        let program = ComputeProgram {
            file: PathBuf::from("Multisampled.compute"),
            source: r#"
#pragma kernel Main
Texture2DMS<float4> _Source;
Texture2D<float4> _Single;
RWStructuredBuffer<float4> _Out;
[numthreads(1,1,1)] void Main(uint3 id : SV_DispatchThreadID) {
    uint w,h,s; _Source.GetDimensions(w,h,s);
    _Out[0] = _Source.Load(int2(id.xy), s - 1) + _Single.Load(int3(0,0,0));
}"#
            .into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler.compile_kernel(&program, "Main", &[], &[]).unwrap();
        let multisampled = |name| {
            compiled.resources.iter().find_map(|r| {
                if r.name != name {
                    return None;
                }
                match r.kind {
                    ResourceKind::Texture { multisampled, .. } => Some(multisampled),
                    _ => None,
                }
            })
        };
        assert_eq!(multisampled("_Source"), Some(true));
        assert_eq!(multisampled("_Single"), Some(false));
        assert!(compiled.wgsl.contains("texture_multisampled_2d<f32>"));
        assert!(compiled.wgsl.contains("textureNumSamples"));
    }

    #[test]
    fn named_and_predefined_compute_samplers_keep_distinct_bindings() {
        let program = ComputeProgram {
            file: PathBuf::from("SamplerBindings.compute"),
            source: r#"#pragma kernel Main
Texture2D<float4> _Source;
SamplerState sampler_Source;
SamplerState s_linear_clamp_sampler;
SamplerState s_point_repeat_sampler;
RWStructuredBuffer<float4> _Out;
[numthreads(1,1,1)] void Main(uint3 id : SV_DispatchThreadID) {
    _Out[0] = _Source.SampleLevel(sampler_Source, float2(.5,.5), 0);
    _Out[1] = _Source.SampleLevel(s_linear_clamp_sampler, float2(.5,.5), 0);
    _Out[2] = _Source.SampleLevel(s_point_repeat_sampler, float2(.5,.5), 0);
}"#
            .into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler.compile_kernel(&program, "Main", &[], &[]).unwrap();
        let samplers: Vec<_> = compiled
            .resources
            .iter()
            .filter_map(|resource| {
                if let ResourceKind::Sampler {
                    texture,
                    comparison,
                    unfiltered,
                } = &resource.kind
                {
                    assert!(!comparison && !unfiltered);
                    Some((resource.name.as_str(), texture.as_deref()))
                } else {
                    None
                }
            })
            .collect();
        assert_eq!(samplers.len(), 3);
        // The texture has a variable for each of them, every one bound by the texture's name.
        let textures: Vec<u32> = compiled
            .resources
            .iter()
            .filter(|r| matches!(r.kind, ResourceKind::Texture { .. }))
            .map(|r| {
                assert_eq!(r.name, "_Source");
                r.binding
            })
            .collect();
        assert_eq!(textures.len(), 3);
        assert!(textures[0] != textures[1] && textures[1] != textures[2]);
        assert!(
            samplers
                .iter()
                .any(|&(name, texture)| name == "sampler_Source"
                    && matches!(texture, Some("Source" | "_Source")))
        );
        assert!(samplers.contains(&("s_linear_clamp_sampler", None)));
        assert!(samplers.contains(&("s_point_repeat_sampler", None)));
    }

    #[test]
    fn rw_texture_struct_members_specialize_formats_and_compile() {
        // Mirrors ProbeVolumeBlendStates.compute: the helper function is defined before
        // the RWTexture3D globals it writes through the struct parameter.
        let program = ComputeProgram {
            file: PathBuf::from("ApvBlendLike.compute"),
            source: r#"#pragma kernel Blend
struct APVResourcesRW {
    RWTexture3D<float4> L0;
    RWTexture3D<float4> L1;
    RWTexture3D<float4> UnusedL2;
};
void Store(APVResourcesRW r, int3 loc, float4 a, float4 b) {
    r.L0[loc].rgba = a;
    r.L1[loc].rgba = b;
}
Texture3D<float4> _State0_L0;
Texture3D<float4> _State1_L0;
RWTexture3D<float4> _Out_L0;
RWTexture3D<float4> _Out_L1;
[numthreads(4, 4, 4)]
void Blend(uint3 id : SV_DispatchThreadID) {
    float4 s0 = _State0_L0.Load(int4(id, 0));
    float4 s1 = _State1_L0.Load(int4(id, 0));
    APVResourcesRW output;
    output.L0 = _Out_L0;
    output.L1 = _Out_L1;
    Store(output, int3(id), lerp(s0, s1, 0.5), s0);
}"#
            .into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile_kernel(
                &program,
                "Blend",
                &[],
                &[
                    ("_Out_L0".into(), "Rgba16Float".into()),
                    ("_Out_L1".into(), "Rgba8Unorm".into()),
                ],
            )
            .unwrap();
        let storage_format = |name: &str| {
            compiled.resources.iter().find_map(|r| match &r.kind {
                ResourceKind::StorageTexture { format, .. } if r.name == name => {
                    Some(format.as_str())
                }
                _ => None,
            })
        };
        assert_eq!(storage_format("_Out_L0"), Some("Rgba16Float"));
        assert_eq!(storage_format("_Out_L1"), Some("Rgba8Unorm"));
    }

    #[test]
    fn out_float3_called_with_uint3_compiles() {
        let program = ComputeProgram {
            file: PathBuf::from("ApvUploadLike.compute"),
            source: r#"#pragma kernel Upload
ByteAddressBuffer _ScratchBuffer;
RWTexture3D<float4> _Out;
void GetLoc(uint idx, out float3 loc) {
    uint3 dst = _ScratchBuffer.Load4(idx * 16).xyz;
    loc = dst + uint3(1, 2, 3);
}
[numthreads(64, 1, 1)]
void Upload(uint3 id : SV_DispatchThreadID) {
    uint3 loc;
    GetLoc(id.z, loc);
    _Out[loc] = float4(1, 2, 3, 4);
}"#
            .into(),
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile_kernel(
                &program,
                "Upload",
                &[],
                &[("_Out".into(), "Rgba16Float".into())],
            )
            .unwrap();
        assert!(compiled.wgsl.contains("textureStore"));
    }
}
