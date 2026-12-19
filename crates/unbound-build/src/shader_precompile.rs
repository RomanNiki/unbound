//! Host-side shader precompilation for standalone mobile builds (Android & iOS).
//!
//! Compiles built-in engine shaders, render-pipeline shaders, project `.shader` files, generated
//! ShaderGraph shaders, and material keyword variants on the build host via `unbound-shaders`,
//! packing the resulting WGSL modules, reflection metadata, and stripped ShaderLab descriptions
//! into a versioned LZ4-compressed `shaders.ushader` bundle.

use anyhow::{Context, Result};
use rayon::prelude::*;
use std::{
    collections::{BTreeMap, BTreeSet, HashMap, HashSet},
    fs,
    path::{Path, PathBuf},
};
use unbound_graphics::GraphicsDevice;
use unbound_project::Project;
use unbound_shaders::{
    Program, Settings, ShaderCompiler,
    bundle::{
        BUNDLE_FORMAT_VERSION, PackedShaderEntry, PrecompiledComputeKernel,
        PrecompiledShaderBundle, PrecompiledVariant, program_key, qualify_program_key,
        strip_shaderlab_for_bundle,
    },
    compute::ComputeProgram,
    shaderlab::{SelectionRules, ShaderIndex, ShaderLab},
};
use walkdir::WalkDir;

/// Target platform options for host shader precompilation.
#[derive(Debug, Clone)]
pub struct PrecompileTarget {
    /// Unity build target name (`"ios"` or `"android"`).
    pub target_name: &'static str,
    /// Graphics backend the compiled WGSL targets (`Metal` on iOS, `Vulkan` on Android).
    pub device: GraphicsDevice,
    /// Optional explicit list of `.shader` / `.shadergraph` paths discovered for this build.
    pub extra_shader_files: Vec<PathBuf>,
}

/// Summary metrics returned by [`precompile_project_shaders`].
#[derive(Debug, Clone, Default)]
pub struct PrecompileSummary {
    pub shader_count: usize,
    pub variant_count: usize,
    pub compute_kernel_count: usize,
    pub bundle_bytes: usize,
    pub from_cache: bool,
}

/// Built-in shaders always included when present in the scanned Unity / package shader roots.
const ESSENTIAL_BUILTIN_SHADERS: &[&str] = &[
    "Hidden/InternalErrorShader",
    "Hidden/InternalClear",
    "Hidden/Internal-Colored",
    "Hidden/Internal-StencilWrite",
    "Hidden/BlitCopy",
    "Hidden/BlitCopyDepth",
    "Hidden/BlitCopyWithDepth",
    "Hidden/Internal-ScreenSpaceShadows",
    "Hidden/Internal-DepthNormalsTexture",
    "Hidden/Internal-DeferredShading",
    "Hidden/Internal-DeferredReflections",
    "Hidden/Internal-GUITexture",
    "Hidden/Internal-GUITextureClip",
    "Hidden/Internal-GUITextureClipText",
    "Hidden/Internal-GUIRoundedRect",
    "Hidden/Internal-GUIRoundedRectWithColorPerBorderRadius",
    "Hidden/Internal-UIRDefault",
    "Hidden/Unbound/Masked/Hidden/Internal-UIRDefault",
    "Hidden/Internal-UIE-ColorConversionBlit",
    "Hidden/TextCore/Distance Field SSD",
    "Hidden/TextCore/Sprite",
    "Hidden/CubeBlend",
    "Hidden/CubeBlur",
    "Hidden/CubeCopy",
    "Standard",
    "Standard (Specular setup)",
    "Unlit/Texture",
    "Unlit/Color",
    "Unlit/Transparent",
    "Unlit/Transparent Cutout",
    "Sprites/Default",
    "Sprites/Diffuse",
    "Sprites/Mask",
    "UI/Default",
    "UI/DefaultETC1",
    "UI/Default Font",
    "UI/Lit/Transparent",
    "Skybox/Procedural",
    "Skybox/6 Sided",
    "Skybox/Cubemap",
    "Skybox/Panoramic",
    "Particles/Standard Unlit",
    "Particles/Standard Surface",
    "Mobile/Particles/Additive",
    "Mobile/Particles/Alpha Blended",
    "Legacy Shaders/Particles/Additive",
    "Legacy Shaders/Particles/Alpha Blended",
    "Mobile/Diffuse",
    "Mobile/Bumped Diffuse",
    "Legacy Shaders/Diffuse",
    "Legacy Shaders/Specular",
    "Legacy Shaders/Bumped Diffuse",
    "Legacy Shaders/VertexLit",
    "TextMeshPro/Distance Field",
    "TextMeshPro/Mobile/Distance Field",
    "TextMeshPro/Bitmap",
    "TextMeshPro/Mobile/Bitmap",
    "TextMeshPro/Sprite",
];

/// URP shaders included automatically whenever `com.unity.render-pipelines.universal` is installed.
const ESSENTIAL_URP_SHADERS: &[&str] = &[
    "Universal Render Pipeline/Lit",
    "Universal Render Pipeline/Simple Lit",
    "Universal Render Pipeline/Complex Lit",
    "Universal Render Pipeline/Baked Lit",
    "Universal Render Pipeline/Unlit",
    "Universal Render Pipeline/Terrain/Lit",
    "Universal Render Pipeline/Particles/Unlit",
    "Universal Render Pipeline/Particles/Lit",
    "Universal Render Pipeline/Particles/Simple Lit",
    "Universal Render Pipeline/2D/Sprite-Lit-Default",
    "Universal Render Pipeline/2D/Sprite-Unlit-Default",
    "Universal Render Pipeline/2D/Sprite-Mask",
    "Hidden/CoreSRP/CoreCopy",
    "Hidden/Core/FallbackError",
    "Hidden/Core/Blit",
    "Hidden/Universal/CoreBlit",
    "Hidden/Universal/CoreBlitColorAndDepth",
    "Hidden/Universal/BlitHDROverlay",
    "Hidden/Universal/FallbackError",
    "Hidden/Universal Render Pipeline/Blit",
    "Hidden/Universal Render Pipeline/CopyColor",
    "Hidden/Universal Render Pipeline/CopyDepth",
    "Hidden/Universal Render Pipeline/Sampling",
    "Hidden/Universal Render Pipeline/Scaling Setup",
    "Hidden/Universal Render Pipeline/ScreenSpaceShadows",
    "Hidden/Universal Render Pipeline/ScreenSpaceAmbientOcclusion",
    "Hidden/Universal Render Pipeline/StencilDeferred",
    "Hidden/Universal Render Pipeline/FinalPost",
    "Hidden/Universal Render Pipeline/UberPost",
    "Hidden/Universal Render Pipeline/Bloom",
    "Hidden/Universal Render Pipeline/GaussianDepthOfField",
    "Hidden/Universal Render Pipeline/BokehDepthOfField",
    "Hidden/Universal Render Pipeline/PaniniProjection",
    "Hidden/Universal Render Pipeline/CameraMotionBlur",
    "Hidden/Universal Render Pipeline/SubpixelMorphologicalAntialiasing",
    "Hidden/Universal Render Pipeline/Edge Adaptive Spatial Upsampling",
    "Hidden/Universal Render Pipeline/TemporalAA",
    "Hidden/Universal Render Pipeline/LensFlareScreenSpace",
    "Hidden/Universal Render Pipeline/LensFlareDataDriven",
    "Hidden/Universal Render Pipeline/LutBuilderLdr",
    "Hidden/Universal Render Pipeline/LutBuilderHdr",
    "Hidden/Universal Render Pipeline/Stop NaN",
    "Hidden/Universal Render Pipeline/FallbackError",
    "Hidden/Universal Render Pipeline/MaterialError",
    "Hidden/Light2D",
    "Hidden/ShadowProjected2D",
    "Hidden/Shadow2DShadowGeometry",
    "Hidden/Shadow2DShadowSprite",
    "Hidden/Shadow2DUnshadowGeometry",
    "Hidden/Shadow2DUnshadowSprite",
];

/// Post-Processing Stack v2 shaders included automatically whenever `com.unity.postprocessing`
/// is installed (referenced from `PostProcessResources.asset` outside any `Resources/` folder).
const ESSENTIAL_POSTPROCESSING_SHADERS: &[&str] = &[
    "Hidden/PostProcessing/CopyStd",
    "Hidden/PostProcessing/Copy",
    "Hidden/PostProcessing/CopyStdFromDoubleWide",
    "Hidden/PostProcessing/Uber",
    "Hidden/PostProcessing/FinalPass",
    "Hidden/PostProcessing/Bloom",
    "Hidden/PostProcessing/Lut2DBaker",
    "Hidden/PostProcessing/GrainBaker",
    "Hidden/PostProcessing/DiscardAlpha",
    "Hidden/PostProcessing/DeferredFog",
    "Hidden/PostProcessing/DepthOfField",
    "Hidden/PostProcessing/AutoExposure",
    "Hidden/PostProcessing/MotionBlur",
    "Hidden/PostProcessing/ScalableAO",
    "Hidden/PostProcessing/MultiScaleVO",
    "Hidden/PostProcessing/ScreenSpaceReflections",
    "Hidden/PostProcessing/SubpixelMorphologicalAntialiasing",
    "Hidden/PostProcessing/TemporalAntialiasing",
];

/// Cache version for host-side mobile shader precompilation selection, compute kernels & UAV rules.
const PRECOMPILE_CACHE_VERSION: u32 = 20;

/// Maps a precompile target name (`"android"`, `"Android"`, `"webgl"`, ...) to the canonical Unity
/// `BuildTargetGroup` expected by [`unbound_project::Settings::shader_defines`].
///
/// `"ios"` is intentionally left unmapped until `build_ios_assets.rs` encodes iOS baked lightmaps
/// via `encode_lighting`; until then iOS packed lightmaps stay linear `Rgba16F` and must pair with
/// `UNITY_LIGHTMAP_FULL_HDR`.
fn shader_define_group(target_name: &str) -> &str {
    if target_name.eq_ignore_ascii_case("android") {
        "Android"
    } else if target_name.eq_ignore_ascii_case("webgl") {
        "WebGL"
    } else {
        target_name
    }
}

/// Precompiles project, package, and built-in Unity shaders into `output_path` (`shaders.ushader`).
pub fn precompile_project_shaders(
    project: &Project,
    target: &PrecompileTarget,
    output_path: &Path,
) -> Result<PrecompileSummary> {
    let has_urp = project
        .packages
        .iter()
        .any(|p| p.matches_name("com.unity.render-pipelines.universal"));
    let has_postprocessing = project
        .packages
        .iter()
        .any(|p| p.matches_name("com.unity.postprocessing"));
    let linear = project_uses_linear_color_space(project);
    let active_pipeline = detect_active_pipeline(project, has_urp);

    // 1. Locate Unity CGIncludes and built-in + project + package + generated shader roots.
    let mut roots = vec![project.assets.clone()];
    roots.extend(project.packages.iter().map(|p| p.root.clone()));
    let generated = unbound_runtime::shader_declarations::generated_shaders(&project.root);
    let mut generated_dirs: Vec<PathBuf> = Vec::new();
    if generated.is_dir() {
        roots.push(generated.clone());
        generated_dirs.push(generated);
    }

    let mut cg_includes = project.install.data.join("CGIncludes");
    match project.builtin_shaders() {
        Ok(builtin) => {
            if !cg_includes.join("UnityCG.cginc").is_file() {
                cg_includes = builtin.cg_includes();
            }
            roots.extend(builtin.shader_roots());
            if let Ok(ui_dir) = unbound_assets::builtin_shaders::write_generated(
                &project.install.data,
                &unbound_project::cache_root(),
                &project.version.to_string(),
            ) {
                roots.push(ui_dir);
            }
        }
        Err(err) => {
            tracing::warn!(
                "precompile_project_shaders: Unity built-in shaders unavailable ({err:#}); compiling project/package shaders only"
            );
        }
    }

    let rules = Some(SelectionRules::Unity6000_0);
    let mut index = ShaderIndex::scan_with(&roots, rules, Some(unbound_project::is_unbound_dir));
    index.set_pipeline(&active_pipeline);

    // 2. Harvest project `.shader` GUIDs (including `unbound-compat.json` aliases), installed
    //    built-in shader fileIDs, and `.mat` usage.
    let mut guid_to_shader_name = collect_shader_guids(&roots);
    add_compat_shader_guid_aliases(project, &mut guid_to_shader_name);
    let builtin_file_ids = collect_builtin_shader_file_ids(&project.install.data);
    let material_usage =
        harvest_material_keywords(project, &guid_to_shader_name, &builtin_file_ids);

    // 3. Build the closed set of shader names to pack and precompile.
    let mut wanted: BTreeSet<String> = BTreeSet::new();
    for &name in ESSENTIAL_BUILTIN_SHADERS {
        if index.path_of(name).is_some() {
            wanted.insert(name.to_string());
        }
    }
    if has_urp {
        for &name in ESSENTIAL_URP_SHADERS {
            if index.path_of(name).is_some() {
                wanted.insert(name.to_string());
            }
        }
    }
    if has_postprocessing {
        for &name in ESSENTIAL_POSTPROCESSING_SHADERS {
            if index.path_of(name).is_some() {
                wanted.insert(name.to_string());
            }
        }
    }
    // Include every `.shader` authored under Assets/, under any resolved package's `Resources/`
    // directory (excluding Editor/Tests/hidden `~` folders), generated from ShaderGraph, or
    // explicitly discovered.
    let package_roots: Vec<PathBuf> = project.packages.iter().map(|p| p.root.clone()).collect();
    for path in
        collect_asset_shader_files(&project.assets, &generated_dirs, &target.extra_shader_files)
            .into_iter()
            .chain(collect_package_resources_shader_files(&package_roots))
    {
        if let Ok(bytes) = fs::read(&path) {
            let text = String::from_utf8_lossy(&bytes);
            if let Some(name) = unbound_shaders::shader_tags::declared_shader_name(&text) {
                wanted.insert(name.to_string());
            }
        }
    }
    // Include every shader listed in ProjectSettings/GraphicsSettings.asset `m_AlwaysIncludedShaders`.
    for name in
        collect_always_included_shaders(&project.root, &guid_to_shader_name, &builtin_file_ids)
    {
        if index.path_of(&name).is_some() {
            wanted.insert(name);
        }
    }
    // Include every shader referenced by a project material.
    for name in material_usage.keys() {
        if index.path_of(name).is_some() {
            wanted.insert(name.clone());
        }
    }
    // Expand transitive `Fallback` and `UsePass` dependencies under both Built-in and active RP.
    let closed_shaders =
        expand_shader_closure(&mut index, &wanted, &active_pipeline, target.device);

    // 4. Read each selected shader's source & compute a bundle cache key.
    let mut shader_sources: Vec<(String, PathBuf, Option<String>, String)> = Vec::new();
    let mut name_to_guid: HashMap<String, String> = HashMap::new();
    for (g, n) in &guid_to_shader_name {
        name_to_guid.entry(n.clone()).or_insert_with(|| g.clone());
    }

    let mut cache_hasher = blake3::Hasher::new();
    cache_hasher.update(&PRECOMPILE_CACHE_VERSION.to_le_bytes());
    cache_hasher.update(&BUNDLE_FORMAT_VERSION.to_le_bytes());
    cache_hasher.update(&unbound_shaders::FORMAT_VERSION.to_le_bytes());
    cache_hasher.update(unbound_shaders::COMPILER.as_bytes());
    cache_hasher.update(target.target_name.as_bytes());
    cache_hasher.update(target.device.pragma_renderer().as_bytes());
    cache_hasher.update(&[
        u8::from(linear),
        u8::from(has_urp),
        u8::from(has_postprocessing),
    ]);
    cache_hasher.update(active_pipeline.as_bytes());
    cache_hasher.update(project.version.to_string().as_bytes());
    let define_group = shader_define_group(target.target_name);
    let platform_defines = project.settings.shader_defines(define_group, target.device);
    for def in &platform_defines {
        cache_hasher.update(def.as_bytes());
        cache_hasher.update(b"\0");
    }
    let mut include_roots = roots.clone();
    if cg_includes.is_dir() {
        include_roots.push(cg_includes.clone());
    }
    hash_shader_includes(&mut cache_hasher, &include_roots, Some(&project.root));

    for name in &closed_shaders {
        let Some(path) = index.path_of(name).cloned() else {
            continue;
        };
        let Ok(bytes) = fs::read(&path) else {
            continue;
        };
        let text = String::from_utf8_lossy(&bytes).into_owned();
        let guid = name_to_guid
            .get(name)
            .or_else(|| {
                unbound_shaders::bundle::strip_content_key_suffix(name)
                    .and_then(|base| name_to_guid.get(base))
            })
            .cloned();
        cache_hasher.update(name.as_bytes());
        cache_hasher.update(b"\0");
        if let Some(g) = &guid {
            cache_hasher.update(g.as_bytes());
        }
        cache_hasher.update(b"\0");
        cache_hasher.update(blake3::hash(&bytes).as_bytes());
        if let Some(kw_sets) = material_usage.get(name).or_else(|| {
            unbound_shaders::bundle::strip_content_key_suffix(name)
                .and_then(|base| material_usage.get(base))
        }) {
            for kws in kw_sets {
                for k in kws {
                    cache_hasher.update(k.as_bytes());
                    cache_hasher.update(b",");
                }
                cache_hasher.update(b";");
            }
        }
        shader_sources.push((name.clone(), path, guid, text));
    }

    // 4b. Discover project and package `.compute` shaders and fold them into the bundle cache key.
    let compute_files = collect_compute_shader_files(project, &target.extra_shader_files);
    cache_hasher.update(b"compute\0");
    for (rel_key, path, bytes) in &compute_files {
        cache_hasher.update(rel_key.as_bytes());
        cache_hasher.update(b"\0");
        cache_hasher.update(blake3::hash(bytes).as_bytes());
        let _ = path;
    }

    let bundle_key = cache_hasher.finalize().to_hex().to_string();
    let bundle_cache_dir = unbound_project::cache_root().join("mobile-shader-bundles");
    let cached_bundle_path = bundle_cache_dir.join(format!("{bundle_key}.ushader"));
    if cached_bundle_path.is_file()
        && let Ok(bytes) = fs::read(&cached_bundle_path)
        && let Ok(decoded) = PrecompiledShaderBundle::decode(&bytes)
    {
        if let Some(parent) = output_path.parent() {
            fs::create_dir_all(parent)?;
        }
        fs::write(output_path, &bytes)
            .with_context(|| format!("writing cached {}", output_path.display()))?;
        return Ok(PrecompileSummary {
            shader_count: decoded.shaders.len(),
            variant_count: decoded.variants.len(),
            compute_kernel_count: decoded.compute_kernels.len(),
            bundle_bytes: bytes.len(),
            from_cache: true,
        });
    }

    // 5. Build compile jobs per pass (deduplicated by `program_key` + candidate keyword sets).
    let settings = build_mobile_shader_settings(project, target, Some(cg_includes));
    let (packed_entries, compile_jobs) = build_compile_jobs(
        &shader_sources,
        &material_usage,
        &active_pipeline,
        target.device,
        linear,
        has_urp,
    );

    // 6. Compile all graphics pass variants and compute shader kernels in parallel using rayon +
    //    thread-local `ShaderCompiler` backed by the shared on-disk shader cache.
    let compiled_variants: Vec<PrecompiledVariant> = compile_jobs
        .par_iter()
        .map_init(
            || ShaderCompiler::new(settings.clone()).ok(),
            |compiler_opt, job| {
                let Some(compiler) = compiler_opt.as_mut() else {
                    return Vec::new();
                };
                compile_job_variants(compiler, job, &project.assets)
            },
        )
        .flatten()
        .collect();

    let compiled_compute_kernels: Vec<PrecompiledComputeKernel> = compute_files
        .par_iter()
        .map_init(
            || ShaderCompiler::new(settings.clone()).ok(),
            |compiler_opt, (rel_key, path, bytes)| {
                let Some(compiler) = compiler_opt.as_mut() else {
                    return Vec::new();
                };
                compile_compute_file_kernels(compiler, rel_key, path, bytes)
            },
        )
        .flatten()
        .collect();

    let bundle = PrecompiledShaderBundle {
        device: format!("{:?}", target.device),
        unity_version: project.version.to_string(),
        shaders: packed_entries,
        variants: compiled_variants,
        compute_kernels: compiled_compute_kernels,
    };

    let encoded = bundle.encode()?;
    if let Some(parent) = output_path.parent() {
        fs::create_dir_all(parent)?;
    }
    fs::write(output_path, &encoded)
        .with_context(|| format!("writing {}", output_path.display()))?;

    // Save to host bundle cache atomically via temp file + rename.
    if fs::create_dir_all(&bundle_cache_dir).is_ok() {
        let tmp = bundle_cache_dir.join(format!("{bundle_key}.tmp.{}", std::process::id()));
        if fs::write(&tmp, &encoded).is_ok() {
            let _ = fs::rename(&tmp, &cached_bundle_path);
        }
    }

    Ok(PrecompileSummary {
        shader_count: bundle.shaders.len(),
        variant_count: bundle.variants.len(),
        compute_kernel_count: bundle.compute_kernels.len(),
        bundle_bytes: encoded.len(),
        from_cache: false,
    })
}

fn build_mobile_shader_settings(
    project: &Project,
    target: &PrecompileTarget,
    cg_includes: Option<PathBuf>,
) -> Settings {
    let v = project.version;
    Settings {
        includes: unbound_shaders::Includes {
            project: project.root.clone(),
            packages: project.shader_include_packages(),
            cg_includes,
        },
        unity_version: format!("{}{}{}", v.major, v.minor, v.patch)
            .parse()
            .unwrap_or(6000071),
        cache_dir: Some(unbound_project::cache_root().join("shaders")),
        platform_defines: project
            .settings
            .shader_defines(shader_define_group(target.target_name), target.device)
            .into_iter()
            .map(String::from)
            .collect(),
        device: target.device,
        opengl_shading_language: false,
    }
}

struct PassCompileJob {
    shader_name: String,
    program_key: String,
    program: Program,
    linear: bool,
    candidate_keyword_sets: Vec<Vec<String>>,
}

fn build_compile_jobs(
    shader_sources: &[(String, PathBuf, Option<String>, String)],
    material_usage: &BTreeMap<String, BTreeSet<Vec<String>>>,
    active_pipeline: &str,
    device: GraphicsDevice,
    linear: bool,
    has_urp: bool,
) -> (Vec<PackedShaderEntry>, Vec<PassCompileJob>) {
    let mut entries = Vec::with_capacity(shader_sources.len());
    let mut jobs_by_key: HashMap<(String, bool), (PassCompileJob, HashSet<Vec<String>>)> =
        HashMap::new();
    let renderer_name = device.pragma_renderer();

    for (idx, (name, path, guid, source)) in shader_sources.iter().enumerate() {
        let stripped = strip_shaderlab_for_bundle(source);
        let safe_stem: String = name
            .chars()
            .map(|c| if c.is_ascii_alphanumeric() { c } else { '_' })
            .collect();
        entries.push(PackedShaderEntry {
            name: name.clone(),
            guid: guid.clone(),
            virtual_path: format!("precompiled/{idx:04}_{safe_stem}.shader"),
            stripped_shaderlab: stripped,
        });

        let Some(mut lab) = ShaderLab::parse_file_for_rules(
            source,
            path,
            renderer_name,
            Some(SelectionRules::Unity6000_0),
        ) else {
            continue;
        };

        // Select passes under the active pipeline (and built-in fallback if URP is active, since
        // UI/Sprites/Blit/Skybox shaders have untagged SubShaders).
        let mut pipelines_to_scan = vec![active_pipeline];
        if !active_pipeline.is_empty() {
            pipelines_to_scan.push("");
        }

        let mat_sets: Vec<Vec<String>> = material_usage
            .get(name)
            .or_else(|| {
                unbound_shaders::bundle::strip_content_key_suffix(name)
                    .and_then(|base| material_usage.get(base))
            })
            .map(|s| s.iter().cloned().collect())
            .unwrap_or_default();

        for pipe in pipelines_to_scan {
            lab.select(pipe);
            for pass in &lab.passes {
                if pass.glsl || pass.grab.is_some() || pass.unsupported_surface_pass() {
                    continue;
                }
                let raw_light_mode = pass.states.tags.get("LightMode").cloned();
                let (cg, source, light_mode) = match pass.program.as_ref() {
                    Some(pass_prog) => {
                        let lm = if pass_prog.surface {
                            raw_light_mode.or_else(|| Some("ForwardBase".into()))
                        } else {
                            raw_light_mode
                        };
                        (pass_prog.cg, pass_prog.code.clone(), lm)
                    }
                    None => {
                        if pass.use_pass.is_some() && pass.states.fixed.stages.is_empty() {
                            continue;
                        }
                        let Ok(generated) =
                            unbound_shaders::fixed::generate(&pass.states.fixed_function())
                        else {
                            continue;
                        };
                        (true, generated, raw_light_mode)
                    }
                };
                let key = qualify_program_key(&program_key(cg, &source), light_mode.as_deref());
                let candidates =
                    build_candidate_keyword_sets(name, light_mode.as_deref(), &mat_sets, has_urp);
                let (entry, entry_seen) =
                    jobs_by_key.entry((key.clone(), linear)).or_insert_with(|| {
                        (
                            PassCompileJob {
                                shader_name: name.clone(),
                                program_key: key,
                                program: Program {
                                    file: path.clone(),
                                    source,
                                    cg,
                                    light_mode,
                                },
                                linear,
                                candidate_keyword_sets: Vec::new(),
                            },
                            HashSet::new(),
                        )
                    });
                for set in candidates {
                    if entry_seen.insert(set.clone()) {
                        entry.candidate_keyword_sets.push(set);
                    }
                }
            }
        }
    }

    (
        entries,
        jobs_by_key.into_values().map(|(job, _)| job).collect(),
    )
}

fn build_candidate_keyword_sets(
    shader_name: &str,
    light_mode: Option<&str>,
    material_sets: &[Vec<String>],
    has_urp: bool,
) -> Vec<Vec<String>> {
    let mut out: Vec<Vec<String>> = Vec::new();
    let mut seen: HashSet<Vec<String>> = HashSet::new();
    let mut push = |mut set: Vec<String>| {
        set.sort();
        set.dedup();
        if seen.insert(set.clone()) {
            out.push(set);
        }
    };

    // Always include base variant (`[]`) and every exact material keyword set. For up to the
    // first 12 material keyword sets with 2..=6 normalized keywords, also include single-keyword
    // removal subsets (covering runtime `material.DisableKeyword(...)` toggles such as
    // screenshot/render-to-texture cameras temporarily disabling a feature keyword on a
    // serialized material).
    push(Vec::new());
    for m in material_sets {
        push(m.clone());
    }

    // Dynamic global keywords toggled by FrameBuilder / Built-in RP / URP / CanvasRenderer.
    let mode_lower = light_mode.unwrap_or("").to_ascii_lowercase();
    let is_ui = shader_name.starts_with("UI/")
        || shader_name.starts_with("TextMeshPro/")
        || shader_name.starts_with("Sprites/");

    let mut base_sets: Vec<Vec<String>> = vec![Vec::new()];
    let mut base_seen: HashSet<Vec<String>> = HashSet::new();
    base_seen.insert(Vec::new());
    for m in material_sets.iter().take(12) {
        let mut norm = m.clone();
        norm.sort();
        norm.dedup();
        if !norm.is_empty() && base_seen.insert(norm.clone()) {
            base_sets.push(norm.clone());
        }
        // Single-keyword subsets for small material keyword sets (2..=6 keywords) so runtime
        // `DisableKeyword` on a material with 2+ keywords still matches an exact precompiled
        // variant instead of falling back to an unrelated variant.
        if norm.len() >= 2 && norm.len() <= 6 {
            for skip in 0..norm.len() {
                let mut sub = Vec::with_capacity(norm.len() - 1);
                for (i, kw) in norm.iter().enumerate() {
                    if i != skip {
                        sub.push(kw.clone());
                    }
                }
                if base_seen.insert(sub.clone()) {
                    push(sub.clone());
                    base_sets.push(sub);
                }
            }
        }
    }

    let mut dynamic_extras: Vec<&[&str]> = Vec::new();
    if is_ui {
        dynamic_extras.push(&["UNITY_UI_CLIP_RECT"]);
        dynamic_extras.push(&["UNITY_UI_ALPHACLIP"]);
        dynamic_extras.push(&["UNITY_UI_CLIP_RECT", "UNITY_UI_ALPHACLIP"]);
    }
    if shader_name.starts_with("TextMeshPro/") {
        dynamic_extras.push(&["OUTLINE_ON"]);
        dynamic_extras.push(&["UNDERLAY_ON"]);
        dynamic_extras.push(&["OUTLINE_ON", "UNDERLAY_ON"]);
    }
    if mode_lower == "forwardbase" || mode_lower.is_empty() {
        dynamic_extras.push(&["DIRECTIONAL"]);
        dynamic_extras.push(&["DIRECTIONAL", "SHADOWS_SCREEN"]);
        dynamic_extras.push(&["DIRECTIONAL", "LIGHTMAP_ON"]);
        dynamic_extras.push(&["DIRECTIONAL", "LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED"]);
        dynamic_extras.push(&["DIRECTIONAL", "LIGHTMAP_ON", "FOG_LINEAR"]);
        dynamic_extras.push(&[
            "DIRECTIONAL",
            "LIGHTMAP_ON",
            "DIRLIGHTMAP_COMBINED",
            "FOG_LINEAR",
        ]);
        dynamic_extras.push(&["DIRECTIONAL", "LIGHTMAP_ON", "FOG_EXP2"]);
        dynamic_extras.push(&[
            "DIRECTIONAL",
            "LIGHTMAP_ON",
            "DIRLIGHTMAP_COMBINED",
            "FOG_EXP2",
        ]);
        dynamic_extras.push(&["DIRECTIONAL", "LIGHTMAP_ON", "SHADOWS_SCREEN", "FOG_LINEAR"]);
        dynamic_extras.push(&[
            "DIRECTIONAL",
            "LIGHTMAP_ON",
            "DIRLIGHTMAP_COMBINED",
            "SHADOWS_SCREEN",
            "FOG_LINEAR",
        ]);
        dynamic_extras.push(&[
            "DIRECTIONAL",
            "LIGHTMAP_ON",
            "LIGHTMAP_SHADOW_MIXING",
            "SHADOWS_SCREEN",
        ]);
        dynamic_extras.push(&[
            "DIRECTIONAL",
            "LIGHTMAP_ON",
            "LIGHTMAP_SHADOW_MIXING",
            "SHADOWS_SCREEN",
            "FOG_LINEAR",
        ]);
        dynamic_extras.push(&[
            "DIRECTIONAL",
            "LIGHTMAP_ON",
            "DIRLIGHTMAP_COMBINED",
            "LIGHTMAP_SHADOW_MIXING",
            "SHADOWS_SCREEN",
            "FOG_LINEAR",
        ]);
        dynamic_extras.push(&["DIRECTIONAL", "SHADOWS_SCREEN", "FOG_LINEAR"]);
        dynamic_extras.push(&["DIRECTIONAL", "SHADOWS_SCREEN", "FOG_EXP2"]);
        dynamic_extras.push(&["DIRECTIONAL", "FOG_LINEAR"]);
        dynamic_extras.push(&["DIRECTIONAL", "FOG_EXP2"]);
    }
    if mode_lower == "forwardadd" {
        dynamic_extras.push(&["POINT"]);
        dynamic_extras.push(&["SPOT"]);
        dynamic_extras.push(&["DIRECTIONAL"]);
        dynamic_extras.push(&["POINT", "FOG_LINEAR"]);
        dynamic_extras.push(&["SPOT", "FOG_LINEAR"]);
        dynamic_extras.push(&["DIRECTIONAL", "FOG_LINEAR"]);
        dynamic_extras.push(&["POINT", "SHADOWS_CUBE"]);
        dynamic_extras.push(&["SPOT", "SHADOWS_DEPTH"]);
    }
    if mode_lower == "shadowcaster" {
        dynamic_extras.push(&["SHADOWS_DEPTH"]);
        dynamic_extras.push(&["SHADOWS_CUBE"]);
        if has_urp {
            dynamic_extras.push(&["_CASTING_PUNCTUAL_LIGHT_SHADOW"]);
        }
    }
    if shader_name == "Hidden/Internal-ScreenSpaceShadows" {
        dynamic_extras.push(&["SHADOWS_SINGLE_CASCADE"]);
        dynamic_extras.push(&["SHADOWS_SPLIT_SPHERES"]);
        dynamic_extras.push(&["SHADOWS_SINGLE_CASCADE", "SHADOWS_SPLIT_SPHERES"]);
        dynamic_extras.push(&["UNITY_HDR_ON"]);
        dynamic_extras.push(&["SHADOWS_SINGLE_CASCADE", "UNITY_HDR_ON"]);
        dynamic_extras.push(&["SHADOWS_SPLIT_SPHERES", "UNITY_HDR_ON"]);
        dynamic_extras.push(&[
            "SHADOWS_SINGLE_CASCADE",
            "SHADOWS_SPLIT_SPHERES",
            "UNITY_HDR_ON",
        ]);
    }
    if shader_name == "Hidden/Internal-DeferredShading"
        || shader_name == "Hidden/Internal-DeferredReflections"
    {
        dynamic_extras.push(&["UNITY_HDR_ON"]);
        dynamic_extras.push(&["DIRECTIONAL"]);
        dynamic_extras.push(&["DIRECTIONAL", "UNITY_HDR_ON"]);
        dynamic_extras.push(&["DIRECTIONAL", "SHADOWS_SCREEN"]);
        dynamic_extras.push(&["DIRECTIONAL", "SHADOWS_SCREEN", "UNITY_HDR_ON"]);
        dynamic_extras.push(&["DIRECTIONAL_COOKIE"]);
        dynamic_extras.push(&["DIRECTIONAL_COOKIE", "UNITY_HDR_ON"]);
        dynamic_extras.push(&["POINT"]);
        dynamic_extras.push(&["POINT", "UNITY_HDR_ON"]);
        dynamic_extras.push(&["POINT", "SHADOWS_CUBE"]);
        dynamic_extras.push(&["POINT", "SHADOWS_CUBE", "UNITY_HDR_ON"]);
        dynamic_extras.push(&["SPOT"]);
        dynamic_extras.push(&["SPOT", "UNITY_HDR_ON"]);
        dynamic_extras.push(&["SPOT", "SHADOWS_DEPTH"]);
        dynamic_extras.push(&["SPOT", "SHADOWS_DEPTH", "UNITY_HDR_ON"]);
    }
    if shader_name == "Hidden/PostProcessing/FinalPass" {
        for aa in ["", "FXAA", "FXAA_LOW"] {
            for alpha in ["", "FXAA_KEEP_ALPHA", "FXAA_NO_ALPHA"] {
                let mut v = Vec::new();
                if !aa.is_empty() {
                    v.push(aa.to_string());
                }
                if !alpha.is_empty() {
                    v.push(alpha.to_string());
                }
                push(v);
            }
        }
    }
    if shader_name == "Hidden/PostProcessing/Uber" {
        for bloom in ["", "BLOOM", "BLOOM_LOW"] {
            for grade in ["", "COLOR_GRADING_LDR_2D", "COLOR_GRADING_HDR_2D"] {
                for final_pass in ["", "FINALPASS"] {
                    let mut v = Vec::new();
                    for k in [bloom, grade, final_pass] {
                        if !k.is_empty() {
                            v.push(k.to_string());
                        }
                    }
                    push(v);
                }
            }
        }
        for extra in [
            "VIGNETTE",
            "CHROMATIC_ABERRATION",
            "CHROMATIC_ABERRATION_LOW",
            "GRAIN",
            "DISTORT",
        ] {
            push(vec![extra.to_string()]);
            push(vec![extra.to_string(), "FINALPASS".to_string()]);
            push(vec![
                extra.to_string(),
                "BLOOM_LOW".to_string(),
                "COLOR_GRADING_LDR_2D".to_string(),
            ]);
        }
    }
    if shader_name == "Skybox/Procedural" {
        dynamic_extras.push(&["_SUNDISK_NONE"]);
        dynamic_extras.push(&["_SUNDISK_SIMPLE"]);
        dynamic_extras.push(&["_SUNDISK_HIGH_QUALITY"]);
    }
    if shader_name == "Skybox/Panoramic" {
        dynamic_extras.push(&["_MAPPING_6_FRAMES_LAYOUT"]);
        dynamic_extras.push(&["_MAPPING_LATITUDE_LONGITUDE_LAYOUT"]);
    }
    if has_urp {
        if shader_name.contains("Blit")
            || shader_name == "Hidden/Universal Render Pipeline/FinalPost"
        {
            dynamic_extras.push(&["_LINEAR_TO_SRGB_CONVERSION"]);
            dynamic_extras.push(&["BLIT_DECODE_HDR"]);
            dynamic_extras.push(&["_LINEAR_TO_SRGB_CONVERSION", "BLIT_DECODE_HDR"]);
        }
        if shader_name == "Hidden/Universal Render Pipeline/StencilDeferred" {
            for render_pass in [false, true] {
                for ssao in [false, true] {
                    let mut append = |kws: &[&str]| {
                        let mut v: Vec<String> = kws.iter().map(|s| (*s).to_string()).collect();
                        if ssao {
                            v.push("_SCREEN_SPACE_OCCLUSION".to_string());
                        }
                        if render_pass {
                            v.push("_RENDER_PASS_ENABLED".to_string());
                        }
                        push(v);
                    };
                    // Punctual point & spot deferred lighting passes.
                    for kind in ["_POINT", "_SPOT"] {
                        append(&[kind]);
                        append(&[kind, "_ADDITIONAL_LIGHT_SHADOWS"]);
                        append(&[kind, "_ADDITIONAL_LIGHT_SHADOWS", "_SHADOWS_SOFT"]);
                        append(&[kind, "_SHADOWS_SOFT"]);
                    }
                    // Directional deferred lighting passes (main & additional, first light & subsequent).
                    for dir_flags in [
                        &["_DIRECTIONAL"][..],
                        &["_DIRECTIONAL", "_DEFERRED_MAIN_LIGHT"],
                        &["_DIRECTIONAL", "_DEFERRED_FIRST_LIGHT"],
                        &[
                            "_DIRECTIONAL",
                            "_DEFERRED_MAIN_LIGHT",
                            "_DEFERRED_FIRST_LIGHT",
                        ],
                    ] {
                        append(dir_flags);
                        for shadow_flags in [
                            &["_MAIN_LIGHT_SHADOWS"][..],
                            &["_MAIN_LIGHT_SHADOWS_CASCADE"],
                            &["_MAIN_LIGHT_SHADOWS", "_SHADOWS_SOFT"],
                            &["_MAIN_LIGHT_SHADOWS_CASCADE", "_SHADOWS_SOFT"],
                        ] {
                            let mut combined: Vec<&str> = dir_flags.to_vec();
                            combined.extend_from_slice(shadow_flags);
                            append(&combined);
                        }
                    }
                    // ClearStencil / SSAO & Fog passes.
                    append(&[]);
                    append(&["FOG_LINEAR"]);
                    append(&["FOG_EXP"]);
                    append(&["FOG_EXP2"]);
                }
            }
        } else if shader_name == "Hidden/Universal Render Pipeline/ScreenSpaceAmbientOcclusion" {
            for noise in ["_INTERLEAVED_GRADIENT", "_BLUE_NOISE"] {
                for count in ["_SAMPLE_COUNT_LOW", "_SAMPLE_COUNT_MEDIUM"] {
                    for source in [
                        "_SOURCE_DEPTH_LOW",
                        "_SOURCE_DEPTH_MEDIUM",
                        "_SOURCE_DEPTH_HIGH",
                        "_SOURCE_DEPTH_NORMALS",
                    ] {
                        push(vec![
                            noise.to_string(),
                            count.to_string(),
                            source.to_string(),
                        ]);
                    }
                }
            }
        } else if shader_name == "Hidden/Universal Render Pipeline/LutBuilderHdr"
            || shader_name == "Hidden/Universal Render Pipeline/LutBuilderLdr"
        {
            dynamic_extras.push(&["_TONEMAP_ACES"]);
            dynamic_extras.push(&["_TONEMAP_NEUTRAL"]);
        } else if shader_name == "Hidden/Light2D" {
            for shape in [
                "USE_SHAPE_LIGHT_TYPE_0",
                "USE_SHAPE_LIGHT_TYPE_1",
                "USE_SHAPE_LIGHT_TYPE_2",
                "USE_SHAPE_LIGHT_TYPE_3",
            ] {
                push(vec![shape.to_string()]);
                push(vec![shape.to_string(), "USE_NORMAL_MAP".to_string()]);
                push(vec![
                    shape.to_string(),
                    "USE_ADDITIVE_BLENDING".to_string(),
                    "USE_NORMAL_MAP".to_string(),
                ]);
                push(vec![
                    shape.to_string(),
                    "USE_ADDITIVE_BLENDING".to_string(),
                    "USE_NORMAL_MAP".to_string(),
                    "USE_SHADOW_MAP".to_string(),
                ]);
                push(vec![
                    shape.to_string(),
                    "USE_NORMAL_MAP".to_string(),
                    "USE_SHADOW_MAP".to_string(),
                ]);
            }
            push(vec![
                "USE_NORMAL_MAP".to_string(),
                "USE_VOLUMETRIC".to_string(),
            ]);
        } else if shader_name == "Hidden/Universal Render Pipeline/Bloom" {
            dynamic_extras.push(&["_BLOOM_HQ"]);
            dynamic_extras.push(&["_ENABLE_ALPHA_OUTPUT"]);
            dynamic_extras.push(&["_BLOOM_HQ", "_ENABLE_ALPHA_OUTPUT"]);
        } else if shader_name == "Hidden/Universal Render Pipeline/CopyDepth" {
            dynamic_extras.push(&["_DEPTH_MSAA_2"]);
            dynamic_extras.push(&["_DEPTH_MSAA_4"]);
            dynamic_extras.push(&["_DEPTH_MSAA_8"]);
            dynamic_extras.push(&["_OUTPUT_DEPTH"]);
            dynamic_extras.push(&["_DEPTH_MSAA_2", "_OUTPUT_DEPTH"]);
            dynamic_extras.push(&["_DEPTH_MSAA_4", "_OUTPUT_DEPTH"]);
            dynamic_extras.push(&["_DEPTH_MSAA_8", "_OUTPUT_DEPTH"]);
        } else if shader_name == "Hidden/Universal Render Pipeline/GaussianDepthOfField" {
            dynamic_extras.push(&["_HIGH_QUALITY_SAMPLING"]);
            dynamic_extras.push(&["_ENABLE_ALPHA_OUTPUT"]);
            dynamic_extras.push(&["_HIGH_QUALITY_SAMPLING", "_ENABLE_ALPHA_OUTPUT"]);
        } else if shader_name == "Hidden/Universal Render Pipeline/BokehDepthOfField" {
            dynamic_extras.push(&["_USE_FAST_SRGB_LINEAR_CONVERSION"]);
            dynamic_extras.push(&["_ENABLE_ALPHA_OUTPUT"]);
            dynamic_extras.push(&["_USE_FAST_SRGB_LINEAR_CONVERSION", "_ENABLE_ALPHA_OUTPUT"]);
        } else if shader_name == "Hidden/Universal Render Pipeline/PaniniProjection" {
            dynamic_extras.push(&["_GENERIC"]);
            dynamic_extras.push(&["_UNIT_DISTANCE"]);
        } else if shader_name
            == "Hidden/Universal Render Pipeline/SubpixelMorphologicalAntialiasing"
        {
            dynamic_extras.push(&["_SMAA_PRESET_LOW"]);
            dynamic_extras.push(&["_SMAA_PRESET_MEDIUM"]);
            dynamic_extras.push(&["_SMAA_PRESET_HIGH"]);
        } else if shader_name == "Hidden/Universal Render Pipeline/TemporalAA" {
            dynamic_extras.push(&["_ENABLE_ALPHA_OUTPUT"]);
            dynamic_extras.push(&["TAA_LOW_PRECISION_SOURCE"]);
            dynamic_extras.push(&["_ENABLE_ALPHA_OUTPUT", "TAA_LOW_PRECISION_SOURCE"]);
        } else if shader_name == "Hidden/Universal Render Pipeline/CameraMotionBlur"
            || shader_name == "Hidden/Universal Render Pipeline/Edge Adaptive Spatial Upsampling"
        {
            dynamic_extras.push(&["_ENABLE_ALPHA_OUTPUT"]);
        } else if shader_name == "Hidden/Universal Render Pipeline/UberPost" {
            for bloom in ["", "_BLOOM_LQ", "_BLOOM_HQ"] {
                for grade in ["", "_HDR_GRADING", "_TONEMAP_ACES", "_TONEMAP_NEUTRAL"] {
                    for distort in ["", "_DISTORTION"] {
                        for srgb in [
                            "",
                            "_LINEAR_TO_SRGB_CONVERSION",
                            "_USE_FAST_SRGB_LINEAR_CONVERSION",
                        ] {
                            let mut v = Vec::new();
                            for k in [bloom, grade, distort, srgb] {
                                if !k.is_empty() {
                                    v.push(k.to_string());
                                }
                            }
                            push(v);
                        }
                    }
                }
            }
        }
        if mode_lower == "universalgbuffer" {
            dynamic_extras.push(&["_RENDER_PASS_ENABLED"]);
            dynamic_extras.push(&["_REFLECTION_PROBE_BLENDING"]);
            dynamic_extras.push(&["_RENDER_PASS_ENABLED", "_REFLECTION_PROBE_BLENDING"]);
            dynamic_extras.push(&[
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_SHADOWS_SOFT",
                "_REFLECTION_PROBE_BLENDING",
                "_RENDER_PASS_ENABLED",
            ]);
            dynamic_extras.push(&["LIGHTMAP_ON"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "_RENDER_PASS_ENABLED"]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "_RENDER_PASS_ENABLED",
            ]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "SHADOWS_SHADOWMASK",
                "_RENDER_PASS_ENABLED",
            ]);
        }
        if mode_lower == "universalforward"
            || mode_lower == "universalforwardonly"
            || mode_lower == "universal2d"
        {
            dynamic_extras.push(&["_MAIN_LIGHT_SHADOWS"]);
            dynamic_extras.push(&["_MAIN_LIGHT_SHADOWS_CASCADE"]);
            dynamic_extras.push(&["_MAIN_LIGHT_SHADOWS", "_ADDITIONAL_LIGHTS"]);
            dynamic_extras.push(&["_MAIN_LIGHT_SHADOWS_CASCADE", "_ADDITIONAL_LIGHTS"]);
            dynamic_extras.push(&[
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_ADDITIONAL_LIGHTS",
                "_SHADOWS_SOFT",
            ]);
            dynamic_extras.push(&[
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_ADDITIONAL_LIGHTS",
                "_ADDITIONAL_LIGHT_SHADOWS",
                "_SHADOWS_SOFT",
                "_SCREEN_SPACE_OCCLUSION",
                "_REFLECTION_PROBE_BLENDING",
            ]);
            dynamic_extras.push(&["_ADDITIONAL_LIGHTS"]);
            dynamic_extras.push(&["_FORWARD_PLUS"]);
            dynamic_extras.push(&["_MAIN_LIGHT_SHADOWS_CASCADE", "_FORWARD_PLUS"]);
            dynamic_extras.push(&[
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_SHADOWS_SOFT",
                "_FORWARD_PLUS",
            ]);
            // URP forward fog variants (scenes using RenderSettings.fog enable FOG_LINEAR /
            // FOG_EXP / FOG_EXP2 globally alongside main/additional light & Forward+ keywords).
            dynamic_extras.push(&["FOG_LINEAR"]);
            dynamic_extras.push(&["FOG_LINEAR", "_FORWARD_PLUS"]);
            dynamic_extras.push(&["FOG_LINEAR", "_MAIN_LIGHT_SHADOWS"]);
            dynamic_extras.push(&["FOG_LINEAR", "_MAIN_LIGHT_SHADOWS", "_FORWARD_PLUS"]);
            dynamic_extras.push(&["FOG_LINEAR", "_MAIN_LIGHT_SHADOWS_CASCADE"]);
            dynamic_extras.push(&["FOG_LINEAR", "_MAIN_LIGHT_SHADOWS_CASCADE", "_FORWARD_PLUS"]);
            dynamic_extras.push(&["FOG_LINEAR", "_ADDITIONAL_LIGHTS"]);
            dynamic_extras.push(&["FOG_LINEAR", "_MAIN_LIGHT_SHADOWS", "_ADDITIONAL_LIGHTS"]);
            dynamic_extras.push(&[
                "FOG_LINEAR",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_ADDITIONAL_LIGHTS",
            ]);
            dynamic_extras.push(&[
                "FOG_LINEAR",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_ADDITIONAL_LIGHTS",
                "_SHADOWS_SOFT",
            ]);
            dynamic_extras.push(&[
                "FOG_LINEAR",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_SHADOWS_SOFT",
                "_FORWARD_PLUS",
            ]);
            dynamic_extras.push(&["FOG_EXP"]);
            dynamic_extras.push(&["FOG_EXP", "_FORWARD_PLUS"]);
            dynamic_extras.push(&["FOG_EXP2"]);
            dynamic_extras.push(&["FOG_EXP2", "_FORWARD_PLUS"]);
            dynamic_extras.push(&["FOG_EXP2", "_MAIN_LIGHT_SHADOWS_CASCADE"]);
            dynamic_extras.push(&["FOG_EXP2", "_MAIN_LIGHT_SHADOWS_CASCADE", "_FORWARD_PLUS"]);
            dynamic_extras.push(&[
                "FOG_EXP2",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_ADDITIONAL_LIGHTS",
            ]);
            // URP baked & directional lightmap variants (scenes with baked LightingData enable
            // LIGHTMAP_ON and optionally DIRLIGHTMAP_COMBINED / SHADOWS_SHADOWMASK /
            // LIGHTMAP_SHADOW_MIXING / DYNAMICLIGHTMAP_ON alongside fog, shadows, and Forward+).
            dynamic_extras.push(&["LIGHTMAP_ON"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "_FORWARD_PLUS"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "_FORWARD_PLUS"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "FOG_LINEAR"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "FOG_LINEAR"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "FOG_LINEAR", "_FORWARD_PLUS"]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "FOG_LINEAR",
                "_FORWARD_PLUS",
            ]);
            dynamic_extras.push(&["LIGHTMAP_ON", "FOG_EXP"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "FOG_EXP"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "FOG_EXP2"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "FOG_EXP2"]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "FOG_EXP2",
                "_FORWARD_PLUS",
            ]);
            dynamic_extras.push(&["LIGHTMAP_ON", "SHADOWS_SHADOWMASK"]);
            dynamic_extras.push(&["LIGHTMAP_ON", "DIRLIGHTMAP_COMBINED", "SHADOWS_SHADOWMASK"]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "LIGHTMAP_SHADOW_MIXING",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
            ]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "LIGHTMAP_SHADOW_MIXING",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "FOG_LINEAR",
            ]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "SHADOWS_SHADOWMASK",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "FOG_LINEAR",
            ]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_ADDITIONAL_LIGHTS",
                "_SHADOWS_SOFT",
            ]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_ADDITIONAL_LIGHTS",
                "_SHADOWS_SOFT",
            ]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_ADDITIONAL_LIGHTS",
                "_SHADOWS_SOFT",
                "_REFLECTION_PROBE_BLENDING",
                "_REFLECTION_PROBE_BOX_PROJECTION",
            ]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_SHADOWS_SOFT",
                "_FORWARD_PLUS",
            ]);
            dynamic_extras.push(&[
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_ADDITIONAL_LIGHTS",
                "_SHADOWS_SOFT",
                "_REFLECTION_PROBE_BLENDING",
                "_REFLECTION_PROBE_BOX_PROJECTION",
            ]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_ADDITIONAL_LIGHTS",
                "_SHADOWS_SOFT",
                "FOG_LINEAR",
            ]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "_MAIN_LIGHT_SHADOWS_CASCADE",
                "_SHADOWS_SOFT",
                "_FORWARD_PLUS",
                "FOG_LINEAR",
            ]);
            dynamic_extras.push(&["LIGHTMAP_ON", "DYNAMICLIGHTMAP_ON"]);
            dynamic_extras.push(&[
                "LIGHTMAP_ON",
                "DIRLIGHTMAP_COMBINED",
                "DYNAMICLIGHTMAP_ON",
                "FOG_LINEAR",
            ]);
            dynamic_extras.push(&["USE_SHAPE_LIGHT_TYPE_0"]);
            dynamic_extras.push(&["USE_SHAPE_LIGHT_TYPE_0", "USE_SHAPE_LIGHT_TYPE_1"]);
            dynamic_extras.push(&["USE_SHAPE_LIGHT_TYPE_0", "USE_SHAPE_LIGHT_TYPE_3"]);
            dynamic_extras.push(&["ETC1_EXTERNAL_ALPHA", "USE_SHAPE_LIGHT_TYPE_0"]);
            dynamic_extras.push(&[
                "ETC1_EXTERNAL_ALPHA",
                "USE_SHAPE_LIGHT_TYPE_0",
                "USE_SHAPE_LIGHT_TYPE_3",
            ]);
        }
    }

    for base in &base_sets {
        for extra in &dynamic_extras {
            let mut combined = base.clone();
            combined.extend(extra.iter().map(|s| (*s).to_string()));
            push(combined);
        }
    }

    out
}

fn compile_job_variants(
    compiler: &mut ShaderCompiler,
    job: &PassCompileJob,
    project_assets_root: &Path,
) -> Vec<PrecompiledVariant> {
    let is_project_shader = job.program.file.starts_with(project_assets_root);
    let pragmas = match compiler.pragmas(&job.program, job.linear) {
        Ok(p) => p,
        Err(err) => {
            if is_project_shader {
                tracing::warn!(
                    "precompile: failed reading pragmas for project shader `{}` ({}): {err:#}",
                    job.shader_name,
                    job.program.file.display()
                );
            }
            return Vec::new();
        }
    };
    if pragmas.unsupported.is_some() || pragmas.vertex.is_none() || pragmas.fragment.is_none() {
        if is_project_shader && let Some(reason) = &pragmas.unsupported {
            tracing::warn!(
                "precompile: skipping unsupported project shader `{}`: {reason}",
                job.shader_name
            );
        }
        return Vec::new();
    }

    // Deduplicate candidate keyword sets through `pragmas.select` BEFORE calling glslang/naga.
    let mut unique_selected: Vec<Vec<String>> = Vec::new();
    let mut seen: HashSet<Vec<String>> = HashSet::new();
    for cand in &job.candidate_keyword_sets {
        let mut selected = pragmas.select(cand);
        selected.sort();
        selected.dedup();
        if seen.insert(selected.clone()) {
            unique_selected.push(selected);
        }
    }

    let mut out = Vec::new();
    for selected in unique_selected {
        match compiler.compile(&job.program, &selected, job.linear) {
            Ok(compiled) => {
                let declared_uavs: Vec<(u32, String)> = compiled
                    .storage_textures
                    .iter()
                    .map(|st| (st.register, st.format.clone()))
                    .collect();
                out.push(PrecompiledVariant {
                    shader_name: job.shader_name.clone(),
                    program_key: job.program_key.clone(),
                    keywords: selected.clone(),
                    linear: job.linear,
                    uav_formats: declared_uavs.clone(),
                    compiled: (*compiled).clone(),
                });
                // If the pass declares storage textures (UAVs) defaulting to `Rgba8Unorm`, also
                // precompile an HDR `Rgba16Float` UAV specialization (`PrecompiledShaderIndex`
                // aliases the default variant under `uav_formats: []` in memory without duplicating
                // serialized bytes).
                if !declared_uavs.is_empty() && declared_uavs.iter().any(|(_, f)| f == "Rgba8Unorm")
                {
                    let hdr_uavs: Vec<(u32, String)> = declared_uavs
                        .iter()
                        .map(|(reg, f)| {
                            (
                                *reg,
                                if f == "Rgba8Unorm" {
                                    "Rgba16Float".to_string()
                                } else {
                                    f.clone()
                                },
                            )
                        })
                        .collect();
                    if let Ok(hdr_compiled) = compiler.compile_with_uav_formats(
                        &job.program,
                        &selected,
                        job.linear,
                        &hdr_uavs,
                    ) {
                        out.push(PrecompiledVariant {
                            shader_name: job.shader_name.clone(),
                            program_key: job.program_key.clone(),
                            keywords: selected,
                            linear: job.linear,
                            uav_formats: hdr_uavs,
                            compiled: (*hdr_compiled).clone(),
                        });
                    }
                }
            }
            Err(err) => {
                if is_project_shader && selected.is_empty() {
                    tracing::warn!(
                        "precompile: failed compiling project shader `{}` base variant (linear={}): {err:#}",
                        job.shader_name,
                        job.linear
                    );
                } else {
                    tracing::debug!(
                        "precompile skip `{}` (keywords={:?}, linear={}): {err:#}",
                        job.shader_name,
                        selected,
                        job.linear
                    );
                }
            }
        }
    }
    out
}

/// Discovers `.compute` shaders under `Assets/`, non-Editor/Test packages, and explicit extras,
/// returning deterministic `(unity_relative_path, disk_path, raw_bytes)` triples.
fn collect_compute_shader_files(
    project: &Project,
    extra_files: &[PathBuf],
) -> Vec<(String, PathBuf, Vec<u8>)> {
    let mut by_key: BTreeMap<String, (PathBuf, Vec<u8>)> = BTreeMap::new();
    let is_compute = |p: &Path| {
        p.extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("compute"))
    };
    let is_excluded_dir = |p: &Path| {
        p.file_name().and_then(|n| n.to_str()).is_some_and(|n| {
            n.ends_with('~')
                || n.eq_ignore_ascii_case("Editor")
                || n.eq_ignore_ascii_case("Tests")
                || n.eq_ignore_ascii_case("Test")
        })
    };

    if project.assets.is_dir() {
        for entry in WalkDir::new(&project.assets)
            .into_iter()
            .filter_entry(|e| {
                !unbound_project::is_unbound_dir(e.path())
                    && !(e.file_type().is_dir() && is_excluded_dir(e.path()))
            })
            .filter_map(|e| e.ok())
        {
            if !entry.file_type().is_file() || !is_compute(entry.path()) {
                continue;
            }
            if let Ok(rel) = entry.path().strip_prefix(&project.assets)
                && let Ok(bytes) = fs::read(entry.path())
            {
                let key = format!("Assets/{}", rel.to_string_lossy().replace('\\', "/"));
                by_key.insert(key, (entry.path().to_path_buf(), bytes));
            }
        }
    }

    for pkg in &project.packages {
        if !pkg.root.is_dir() {
            continue;
        }
        for entry in WalkDir::new(&pkg.root)
            .into_iter()
            .filter_entry(|e| {
                !unbound_project::is_unbound_dir(e.path())
                    && !(e.file_type().is_dir() && is_excluded_dir(e.path()))
            })
            .filter_map(|e| e.ok())
        {
            if !entry.file_type().is_file() || !is_compute(entry.path()) {
                continue;
            }
            if let Ok(rel) = entry.path().strip_prefix(&pkg.root)
                && let Ok(bytes) = fs::read(entry.path())
            {
                let rel_norm = rel.to_string_lossy().replace('\\', "/");
                let key = format!("Packages/{}/{rel_norm}", pkg.name);
                by_key.insert(key, (entry.path().to_path_buf(), bytes.clone()));
                if pkg.virtual_path_alias()
                    && let Some(orig) = &pkg.replaces
                {
                    let alias_key = format!("Packages/{orig}/{rel_norm}");
                    by_key
                        .entry(alias_key)
                        .or_insert_with(|| (entry.path().to_path_buf(), bytes));
                }
            }
        }
    }

    for p in extra_files {
        if p.is_file()
            && is_compute(p)
            && let Ok(bytes) = fs::read(p)
        {
            let key = if let Ok(rel) = p.strip_prefix(&project.root) {
                rel.to_string_lossy().replace('\\', "/")
            } else {
                p.to_string_lossy().replace('\\', "/")
            };
            by_key.insert(key, (p.clone(), bytes));
        }
    }

    by_key.into_iter().map(|(k, (p, b))| (k, p, b)).collect()
}

/// Builds bounded candidate keyword sets for a compute shader from its `#pragma multi_compile` /
/// `#pragma shader_feature` sets (full product when <= 32 combinations, otherwise base + each
/// individual branch keyword).
fn compute_candidate_keyword_sets(
    pragmas: &unbound_shaders::compute::ComputePragmas,
) -> Vec<Vec<String>> {
    const MAX_PRODUCT_VARIANTS: usize = 32;
    let mut combos: Vec<Vec<String>> = vec![Vec::new()];
    let mut product_ok = true;
    for (set, allow_none) in &pragmas.keyword_sets {
        let mut choices: Vec<Option<&String>> = Vec::new();
        if *allow_none {
            choices.push(None);
        }
        for kw in set {
            choices.push(Some(kw));
        }
        if choices.is_empty() {
            continue;
        }
        if combos.len().saturating_mul(choices.len()) > MAX_PRODUCT_VARIANTS {
            product_ok = false;
            break;
        }
        let mut next = Vec::with_capacity(combos.len() * choices.len());
        for base in &combos {
            for choice in &choices {
                let mut v = base.clone();
                if let Some(kw) = choice {
                    v.push((*kw).clone());
                }
                next.push(v);
            }
        }
        combos = next;
    }

    let mut raw_candidates = if product_ok {
        combos
    } else {
        let mut cands = vec![Vec::new()];
        for (set, _) in &pragmas.keyword_sets {
            for kw in set {
                cands.push(vec![kw.clone()]);
            }
        }
        cands
    };

    let mut unique = Vec::new();
    let mut seen: HashSet<Vec<String>> = HashSet::new();
    for cand in raw_candidates.drain(..) {
        let selected = pragmas.select(&cand);
        if seen.insert(selected.clone()) {
            unique.push(selected);
        }
    }
    if unique.is_empty() {
        unique.push(Vec::new());
    }
    unique
}

fn compile_compute_file_kernels(
    compiler: &mut ShaderCompiler,
    rel_key: &str,
    path: &Path,
    bytes: &[u8],
) -> Vec<PrecompiledComputeKernel> {
    let source = String::from_utf8_lossy(bytes).into_owned();
    let program = ComputeProgram {
        file: path.to_path_buf(),
        source,
    };
    let pragmas = match compiler.compute_pragmas(&program) {
        Ok(p) => p,
        Err(err) => {
            tracing::warn!("precompile compute `{rel_key}`: pragma scan failed: {err:#}");
            return Vec::new();
        }
    };
    if pragmas.kernels.is_empty() {
        return Vec::new();
    }
    let keyword_sets = compute_candidate_keyword_sets(&pragmas);
    let mut out = Vec::new();
    for kernel in &pragmas.kernels {
        for keywords in &keyword_sets {
            match compiler.compile_kernel(&program, &kernel.name, keywords, &[]) {
                Ok(compiled) => {
                    out.push(PrecompiledComputeKernel {
                        file: rel_key.to_string(),
                        kernel: kernel.name.clone(),
                        keywords: compiled.keywords.clone(),
                        compiled: (*compiled).clone(),
                    });
                }
                Err(err) => {
                    tracing::warn!(
                        "precompile compute `{rel_key}`::{} (keywords={keywords:?}) failed: {err:#}",
                        kernel.name
                    );
                }
            }
        }
    }
    out
}

fn expand_shader_closure(
    index: &mut ShaderIndex,
    seed: &BTreeSet<String>,
    active_pipeline: &str,
    device: GraphicsDevice,
) -> BTreeSet<String> {
    let mut closed = BTreeSet::new();
    let mut queue: Vec<String> = seed.iter().cloned().collect();
    let renderer_name = device.pragma_renderer();

    while let Some(name) = queue.pop() {
        if !closed.insert(name.clone()) {
            continue;
        }
        let Some(path) = index.path_of(&name).cloned() else {
            continue;
        };
        let Ok(bytes) = fs::read(&path) else {
            continue;
        };
        let text = String::from_utf8_lossy(&bytes);
        let Some(mut lab) = ShaderLab::parse_file_for_rules(
            &text,
            &path,
            renderer_name,
            Some(SelectionRules::Unity6000_0),
        ) else {
            continue;
        };
        if let Some(fb) = &lab.fallback
            && !fb.eq_ignore_ascii_case("off")
            && index.path_of(fb).is_some()
            && !closed.contains(fb)
        {
            queue.push(fb.clone());
        }
        for pipe in [active_pipeline, ""] {
            lab.select(pipe);
            for pass in &lab.passes {
                if let Some(use_pass) = &pass.use_pass
                    && let Some((target_shader, _)) = use_pass.rsplit_once('/')
                    && index.path_of(target_shader).is_some()
                    && !closed.contains(target_shader)
                {
                    queue.push(target_shader.to_string());
                }
            }
        }
    }
    closed
}

fn is_shader_include_file(path: &Path) -> bool {
    path.extension().and_then(|e| e.to_str()).is_some_and(|e| {
        e.eq_ignore_ascii_case("hlsl")
            || e.eq_ignore_ascii_case("cginc")
            || e.eq_ignore_ascii_case("glslinc")
            || e.eq_ignore_ascii_case("hlslinc")
    })
}

/// Top-level Unity project directories that either are already walked via `roots` (`Assets`,
/// `Packages`) or hold build/editor/VCS artifacts rather than project-root-relative shader
/// includes (such as `Modules/...`).
fn skip_project_root_include_dir(name: &std::ffi::OsStr) -> bool {
    name.to_str().is_some_and(|s| {
        s.starts_with('.')
            || matches!(
                s,
                "Assets"
                    | "Packages"
                    | "Library"
                    | "Temp"
                    | "Obj"
                    | "Logs"
                    | "Build"
                    | "Builds"
                    | "UserSettings"
                    | "ProjectSettings"
                    | "MemoryCaptures"
                    | "Recordings"
                    | "node_modules"
            )
    })
}

/// Hashes all shader include files (`.hlsl`, `.cginc`, `.glslinc`, `.hlslinc`) under `roots`
/// (and any project-root-relative include files outside `Assets`/`Packages`, such as `Modules/...`)
/// in deterministic path order so editing any project/package/built-in include invalidates the
/// cached precompiled bundle.
fn hash_shader_includes(
    hasher: &mut blake3::Hasher,
    roots: &[PathBuf],
    project_root: Option<&Path>,
) {
    let mut files: BTreeMap<String, PathBuf> = BTreeMap::new();
    for (root_idx, root) in roots.iter().enumerate() {
        if !root.is_dir() {
            continue;
        }
        for entry in WalkDir::new(root)
            .into_iter()
            .filter_entry(|e| !unbound_project::is_unbound_dir(e.path()))
            .filter_map(|e| e.ok())
        {
            if !entry.file_type().is_file() {
                continue;
            }
            let path = entry.path();
            if !is_shader_include_file(path) {
                continue;
            }
            let rel = path.strip_prefix(root).unwrap_or(path);
            files.insert(
                format!("{root_idx}:{}", rel.to_string_lossy()),
                path.to_path_buf(),
            );
        }
    }
    if let Some(proj) = project_root
        && proj.is_dir()
    {
        for entry in WalkDir::new(proj)
            .into_iter()
            .filter_entry(|e| {
                if unbound_project::is_unbound_dir(e.path()) {
                    return false;
                }
                if e.depth() == 1 && e.file_type().is_dir() {
                    return !skip_project_root_include_dir(e.file_name());
                }
                true
            })
            .filter_map(|e| e.ok())
        {
            if !entry.file_type().is_file() {
                continue;
            }
            let path = entry.path();
            if !is_shader_include_file(path) {
                continue;
            }
            let rel = path.strip_prefix(proj).unwrap_or(path);
            files.insert(
                format!("project-root:{}", rel.to_string_lossy()),
                path.to_path_buf(),
            );
        }
    }
    hasher.update(b"includes\0");
    for (rel, path) in files {
        if let Ok(bytes) = fs::read(&path) {
            hasher.update(rel.as_bytes());
            hasher.update(b"\0");
            hasher.update(blake3::hash(&bytes).as_bytes());
        }
    }
}

pub(crate) fn declared_shadergraph_name_from_text(
    path: &Path,
    text: Option<&str>,
) -> Option<String> {
    let stem = path.file_stem()?.to_str()?;
    let mut prefix = String::from("Shader Graphs");
    if let Some(raw) = text {
        // Unity `.shadergraph` files begin with the serialized `GraphData` JSON object, which
        // optionally declares `"m_Path": "Custom/Folder"`. Strip any UTF-8 BOM before parsing.
        let clean = raw.strip_prefix('\u{feff}').unwrap_or(raw);
        let mut de = serde_json::Deserializer::from_str(clean).into_iter::<serde_json::Value>();
        if let Some(Ok(first)) = de.next()
            && let Some(p) = first.get("m_Path").and_then(|v| v.as_str())
        {
            let trimmed = p.trim().trim_matches('/');
            if !trimmed.is_empty() {
                prefix = trimmed.to_string();
            }
        }
    }
    Some(format!("{prefix}/{stem}"))
}

fn declared_shadergraph_name(path: &Path) -> Option<String> {
    let text = fs::read_to_string(path).ok();
    declared_shadergraph_name_from_text(path, text.as_deref())
}

fn add_compat_shader_guid_aliases(project: &Project, map: &mut HashMap<String, String>) {
    for pkg in &project.packages {
        let Some(compat) = &pkg.compat else {
            continue;
        };
        for (guid_str, rel_path) in &compat.guid_map {
            let rel_norm = rel_path.replace('\\', "/");
            let rel_norm = rel_norm.trim_start_matches('/');
            let path = pkg.root.join(rel_norm);
            let ext = path.extension().and_then(|e| e.to_str()).unwrap_or("");
            let is_shader = ext.eq_ignore_ascii_case("shader");
            let is_shadergraph = ext.eq_ignore_ascii_case("shadergraph");
            if !is_shader && !is_shadergraph {
                continue;
            }
            let Some(parsed_guid) = unbound_yaml::Guid::parse(guid_str) else {
                continue;
            };
            let alias_key = parsed_guid.to_string();
            if is_shader {
                if let Ok(bytes) = fs::read(&path) {
                    let text = String::from_utf8_lossy(&bytes);
                    if let Some(name) = unbound_shaders::shader_tags::declared_shader_name(&text) {
                        map.entry(alias_key).or_insert_with(|| name.to_string());
                    }
                }
            } else {
                let text = fs::read_to_string(&path).ok();
                if let Some(name) = declared_shadergraph_name_from_text(&path, text.as_deref()) {
                    map.entry(alias_key).or_insert(name);
                }
            }
        }
    }
}

fn collect_shader_guids(roots: &[PathBuf]) -> HashMap<String, String> {
    let mut map = HashMap::new();
    for root in roots {
        if !root.is_dir() {
            continue;
        }
        for entry in WalkDir::new(root).into_iter().filter_map(|e| e.ok()) {
            if !entry.file_type().is_file() {
                continue;
            }
            let path = entry.path();
            let ext = path.extension().and_then(|e| e.to_str()).unwrap_or("");
            let is_shader = ext.eq_ignore_ascii_case("shader");
            let is_shadergraph = ext.eq_ignore_ascii_case("shadergraph");
            if !is_shader && !is_shadergraph {
                continue;
            }
            let meta_path = PathBuf::from(format!("{}.meta", path.display()));
            let Ok(meta_text) = fs::read_to_string(&meta_path) else {
                continue;
            };
            let Some(guid) = extract_meta_guid(&meta_text) else {
                continue;
            };
            if is_shader {
                if let Ok(bytes) = fs::read(path) {
                    let text = String::from_utf8_lossy(&bytes);
                    if let Some(name) = unbound_shaders::shader_tags::declared_shader_name(&text) {
                        map.insert(guid.to_ascii_lowercase(), name.to_string());
                    }
                }
            } else if let Some(name) = declared_shadergraph_name(path) {
                map.insert(guid.to_ascii_lowercase(), name);
            }
        }
    }
    map
}

fn extract_meta_guid(meta_text: &str) -> Option<String> {
    for line in meta_text.lines() {
        let trimmed = line.trim();
        if let Some(rest) = trimmed.strip_prefix("guid:") {
            let g = rest.trim();
            if !g.is_empty() {
                return Some(g.to_string());
            }
        }
    }
    None
}

fn collect_asset_shader_files(
    assets_dir: &Path,
    generated_dirs: &[PathBuf],
    extra: &[PathBuf],
) -> Vec<PathBuf> {
    let mut out = BTreeSet::new();
    for p in extra {
        if p.is_file() {
            out.insert(p.clone());
        }
    }
    let mut scan_dirs: Vec<&Path> = vec![assets_dir];
    for dir in generated_dirs {
        scan_dirs.push(dir.as_path());
    }
    for dir in scan_dirs {
        if !dir.is_dir() {
            continue;
        }
        for entry in WalkDir::new(dir).into_iter().filter_map(|e| e.ok()) {
            if !entry.file_type().is_file() {
                continue;
            }
            let path = entry.path();
            if path
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("shader"))
            {
                out.insert(path.to_path_buf());
            }
        }
    }
    out.into_iter().collect()
}

/// Collects `.shader` files inside any runtime `Resources/` directory of resolved UPM packages,
/// skipping Unity hidden (`~` / `.`) directories as well as `Editor/` and `Tests/` folders.
fn collect_package_resources_shader_files(package_roots: &[PathBuf]) -> Vec<PathBuf> {
    let mut out = BTreeSet::new();
    for pkg_root in package_roots {
        if !pkg_root.is_dir() {
            continue;
        }
        let walker = WalkDir::new(pkg_root).into_iter().filter_entry(|entry| {
            if entry.depth() == 0 {
                return true;
            }
            if !entry.file_type().is_dir() {
                return true;
            }
            let Some(name) = entry.file_name().to_str() else {
                return true;
            };
            !name.starts_with('.')
                && !name.ends_with('~')
                && !name.eq_ignore_ascii_case("Editor")
                && !name.eq_ignore_ascii_case("Tests")
        });
        for entry in walker.filter_map(|e| e.ok()) {
            if !entry.file_type().is_file() {
                continue;
            }
            let path = entry.path();
            if !path
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("shader"))
            {
                continue;
            }
            let Ok(rel) = path.strip_prefix(pkg_root) else {
                continue;
            };
            let in_resources = rel.parent().is_some_and(|parent| {
                parent.components().any(|c| {
                    c.as_os_str()
                        .to_str()
                        .is_some_and(|s| s.eq_ignore_ascii_case("Resources"))
                })
            });
            if in_resources {
                out.insert(path.to_path_buf());
            }
        }
    }
    out.into_iter().collect()
}

/// Extracts shader names listed in `ProjectSettings/GraphicsSettings.asset` under
/// `m_AlwaysIncludedShaders:` using `unbound_yaml` and `resolve_material_shader_name`
/// (covering both GUID-referenced project/package shaders and built-in `fileID` shaders).
fn collect_always_included_shaders(
    project_root: &Path,
    guid_to_shader_name: &HashMap<String, String>,
    builtin_file_ids: &HashMap<(String, i64), String>,
) -> Vec<String> {
    let gs = project_root
        .join("ProjectSettings")
        .join("GraphicsSettings.asset");
    let Ok(text) = fs::read_to_string(gs) else {
        return Vec::new();
    };
    let Ok(docs) = unbound_yaml::parse_documents(&text) else {
        return Vec::new();
    };
    let mut out = BTreeSet::new();
    for doc in docs {
        let Some(entries) = doc
            .body
            .get("m_AlwaysIncludedShaders")
            .and_then(|v| v.as_seq())
        else {
            continue;
        };
        for entry in entries {
            if let Some(name) =
                resolve_material_shader_name(entry, guid_to_shader_name, builtin_file_ids)
            {
                out.insert(name);
            }
        }
    }
    out.into_iter().collect()
}

const BUILTIN_EXTRA_GUID: &str = "0000000000000000f000000000000000";
const BUILTIN_DEFAULT_GUID: &str = "0000000000000000e000000000000000";

/// Reads built-in `Shader` (`class_id == 48`) `(guid, fileID) -> shader_name` entries directly
/// from the selected Unity installation's `Resources/unity_builtin_extra` and
/// `Resources/unity default resources` serialized archives so every built-in shader referenced by
/// `.mat` or `GraphicsSettings.asset` is discovered accurately for that Unity release.
fn collect_builtin_shader_file_ids(unity_data: &Path) -> HashMap<(String, i64), String> {
    let mut map = HashMap::new();
    for (guid, rel) in [
        (BUILTIN_EXTRA_GUID, "Resources/unity_builtin_extra"),
        (BUILTIN_DEFAULT_GUID, "Resources/unity default resources"),
    ] {
        let path = unity_data.join(rel);
        let Ok(bytes) = fs::read(&path) else {
            continue;
        };
        let Ok(file) = unbound_bundle::serialized::SerializedFile::parse(&bytes) else {
            continue;
        };
        for object in file.objects.iter().filter(|o| o.class_id == 48) {
            let Ok(shader) = file.read(object.path_id) else {
                continue;
            };
            let name = shader
                .get("m_ParsedForm")
                .and_then(|p| p.get("m_Name"))
                .and_then(|v| v.as_str())
                .or_else(|| shader.get("m_Name").and_then(|v| v.as_str()))
                .unwrap_or("");
            if !name.is_empty() {
                map.insert((guid.to_string(), object.path_id), name.to_string());
            }
        }
    }
    map
}

fn harvest_material_keywords(
    project: &Project,
    guid_to_shader_name: &HashMap<String, String>,
    builtin_file_ids: &HashMap<(String, i64), String>,
) -> BTreeMap<String, BTreeSet<Vec<String>>> {
    let mut out: BTreeMap<String, BTreeSet<Vec<String>>> = BTreeMap::new();
    let mut scan_roots = vec![project.assets.clone()];
    for pkg in &project.packages {
        scan_roots.push(pkg.root.clone());
    }

    for root in scan_roots {
        if !root.is_dir() {
            continue;
        }
        for entry in WalkDir::new(&root).into_iter().filter_map(|e| e.ok()) {
            if !entry.file_type().is_file() {
                continue;
            }
            let path = entry.path();
            if !path
                .extension()
                .and_then(|e| e.to_str())
                .is_some_and(|e| e.eq_ignore_ascii_case("mat"))
            {
                continue;
            }
            let Ok(text) = fs::read_to_string(path) else {
                continue;
            };
            let Ok(docs) = unbound_yaml::parse_documents(&text) else {
                continue;
            };
            for doc in docs {
                if doc.type_name != "Material" {
                    continue;
                }
                let mat = &doc.body;
                let Some(shader_ref) = mat.get("m_Shader") else {
                    continue;
                };
                let shader_name =
                    resolve_material_shader_name(shader_ref, guid_to_shader_name, builtin_file_ids);
                let Some(shader_name) = shader_name else {
                    continue;
                };
                let mut kws = Vec::new();
                if let Some(arr) = mat.get("m_ValidKeywords").and_then(|v| v.as_seq()) {
                    for item in arr {
                        if let Some(s) = item.as_str()
                            && !s.is_empty()
                        {
                            kws.push(s.to_string());
                        }
                    }
                }
                if let Some(legacy) = mat.get("m_ShaderKeywords").and_then(|v| v.as_str()) {
                    for s in legacy.split_whitespace() {
                        if !s.is_empty() {
                            kws.push(s.to_string());
                        }
                    }
                }
                kws.sort();
                kws.dedup();
                out.entry(shader_name).or_default().insert(kws);
            }
        }
    }
    out
}

fn resolve_material_shader_name(
    shader_ref: &unbound_yaml::Value,
    guid_to_shader_name: &HashMap<String, String>,
    builtin_file_ids: &HashMap<(String, i64), String>,
) -> Option<String> {
    let guid = shader_ref
        .get("guid")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    let file_id = shader_ref
        .get("fileID")
        .and_then(|v| v.as_i64())
        .unwrap_or(0);
    let is_builtin_guid =
        guid.is_empty() || guid == BUILTIN_EXTRA_GUID || guid == BUILTIN_DEFAULT_GUID;
    if !is_builtin_guid {
        if let Some(name) = guid_to_shader_name.get(&guid) {
            return Some(name.clone());
        }
    } else {
        let lookup_guid = if guid.is_empty() {
            BUILTIN_EXTRA_GUID
        } else {
            guid.as_str()
        };
        if let Some(name) = builtin_file_ids.get(&(lookup_guid.to_string(), file_id)) {
            return Some(name.clone());
        }
    }
    builtin_shader_name_for_file_id(file_id).map(String::from)
}

fn builtin_shader_name_for_file_id(file_id: i64) -> Option<&'static str> {
    match file_id {
        46 => Some("Standard"),
        45 => Some("Standard (Specular setup)"),
        103 => Some("Skybox/Cubemap"),
        104 => Some("Skybox/6 Sided"),
        105 => Some("Skybox/Panoramic"),
        106 => Some("Skybox/Procedural"),
        10750 => Some("Unlit/Texture"),
        10751 => Some("Unlit/Transparent"),
        10752 => Some("Unlit/Transparent Cutout"),
        10753 => Some("Sprites/Default"),
        10755 => Some("Sprites/Mask"),
        10770 => Some("UI/Default"),
        10771 => Some("UI/DefaultETC1"),
        10782 => Some("UI/Default Font"),
        _ => None,
    }
}

fn project_uses_linear_color_space(project: &Project) -> bool {
    let ps = project
        .root
        .join("ProjectSettings")
        .join("ProjectSettings.asset");
    let Ok(text) = fs::read_to_string(ps) else {
        // Match `unbound_runtime::config` default (Gamma = 0) when ProjectSettings.asset is absent.
        return false;
    };
    for line in text.lines() {
        if let Some(rest) = line.trim().strip_prefix("m_ActiveColorSpace:") {
            return rest.trim() == "1";
        }
    }
    false
}

pub fn detect_active_pipeline_for_project(project: &Project) -> String {
    let has_urp = project
        .packages
        .iter()
        .any(|p| p.matches_name("com.unity.render-pipelines.universal"));
    detect_active_pipeline(project, has_urp)
}

fn detect_active_pipeline(project: &Project, has_urp: bool) -> String {
    detect_active_pipeline_in_root(&project.root, has_urp)
}

fn detect_active_pipeline_in_root(project_root: &Path, has_urp: bool) -> String {
    if !has_urp {
        return String::new();
    }
    let settings_dir = project_root.join("ProjectSettings");
    let gs = settings_dir.join("GraphicsSettings.asset");
    if let Ok(text) = fs::read_to_string(gs) {
        for line in text.lines() {
            let trimmed = line.trim();
            if let Some(rest) = trimmed.strip_prefix("m_CustomRenderPipeline:")
                && rest.contains("guid:")
                && !rest.contains("fileID: 0")
            {
                return "UniversalPipeline".to_string();
            }
        }
    }
    // Projects configured via per-quality-level `customRenderPipeline` in `QualitySettings.asset`
    // leave `GraphicsSettings.m_CustomRenderPipeline` null while still rendering with URP.
    let qs = settings_dir.join("QualitySettings.asset");
    if let Ok(text) = fs::read_to_string(qs) {
        for line in text.lines() {
            let trimmed = line.trim();
            if let Some(rest) = trimmed.strip_prefix("customRenderPipeline:")
                && rest.contains("guid:")
                && !rest.contains("fileID: 0")
            {
                return "UniversalPipeline".to_string();
            }
        }
    }
    String::new()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn host_precompile_compiles_shader_and_round_trips_bundle() {
        let tmp =
            std::env::temp_dir().join(format!("unbound_precompile_test_{}", std::process::id()));
        let _ = fs::remove_dir_all(&tmp);
        fs::create_dir_all(&tmp).unwrap();
        let shader_path = tmp.join("SimpleUnlit.shader");
        let source = r#"Shader "Test/HostPrecompileUnlit" {
            Properties {
                _Color ("Color", Color) = (1, 1, 1, 1)
            }
            SubShader {
                Tags { "RenderType"="Opaque" }
                Pass {
                    HLSLPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    #pragma multi_compile _ TINT_HALF
                    float4 _Color;
                    struct appdata { float4 vertex : POSITION; };
                    struct v2f { float4 pos : SV_POSITION; };
                    v2f vert(appdata v) {
                        v2f o;
                        o.pos = v.vertex;
                        return o;
                    }
                    float4 frag(v2f i) : SV_Target {
                        #ifdef TINT_HALF
                        return _Color * 0.5;
                        #else
                        return _Color;
                        #endif
                    }
                    ENDHLSL
                }
            }
        }"#;
        fs::write(&shader_path, source).unwrap();

        let mut mat_usage = BTreeMap::new();
        let mut kws = BTreeSet::new();
        kws.insert(vec!["TINT_HALF".to_string()]);
        mat_usage.insert("Test/HostPrecompileUnlit".to_string(), kws);

        let sources = vec![(
            "Test/HostPrecompileUnlit".to_string(),
            shader_path.clone(),
            Some("deadbeef".to_string()),
            source.to_string(),
        )];
        let (entries, jobs) =
            build_compile_jobs(&sources, &mat_usage, "", GraphicsDevice::Metal, true, false);
        assert_eq!(entries.len(), 1);
        assert_eq!(jobs.len(), 1);

        let settings = Settings {
            unity_version: 6000071,
            device: GraphicsDevice::Metal,
            ..Default::default()
        };
        let mut compiler = ShaderCompiler::new(settings).unwrap();
        let variants = compile_job_variants(&mut compiler, &jobs[0], Path::new(""));
        assert_eq!(variants.len(), 2, "expected base and TINT_HALF variants");

        let bundle = PrecompiledShaderBundle {
            device: "Metal".to_string(),
            unity_version: "6000.0.71f1".to_string(),
            shaders: entries,
            variants,
            compute_kernels: Vec::new(),
        };
        let encoded = bundle.encode().unwrap();
        let decoded = PrecompiledShaderBundle::decode(&encoded).unwrap();
        assert_eq!(decoded.shaders.len(), 1);
        assert_eq!(decoded.variants.len(), 2);

        let mut idx = decoded.build_shader_index(Some(SelectionRules::Unity6000_0));
        let lab = idx.get("Test/HostPrecompileUnlit").unwrap();
        let prog = Program {
            file: PathBuf::from("precompiled/0000_Test_HostPrecompileUnlit.shader"),
            source: lab.passes[0].program.as_ref().unwrap().code.clone(),
            cg: lab.passes[0].program.as_ref().unwrap().cg,
            light_mode: None,
        };
        let lookup = unbound_shaders::bundle::PrecompiledShaderIndex::from_bundle(decoded);
        let base = lookup
            .lookup_graphics("Test/HostPrecompileUnlit", &prog, &[], true, &[])
            .unwrap();
        let half = lookup
            .lookup_graphics(
                "Test/HostPrecompileUnlit",
                &prog,
                &["TINT_HALF".to_string()],
                true,
                &[],
            )
            .unwrap();
        assert_ne!(base.fragment, half.fragment);
        let _ = fs::remove_dir_all(&tmp);
    }

    #[test]
    fn shadergraph_guids_quality_pipeline_and_include_hash_work() {
        let tmp = std::env::temp_dir().join(format!(
            "unbound_precompile_meta_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&tmp);
        let assets = tmp.join("Assets");
        let ps = tmp.join("ProjectSettings");
        fs::create_dir_all(&assets).unwrap();
        fs::create_dir_all(&ps).unwrap();

        // 1. `.shadergraph` `.meta` GUIDs resolve to `"Shader Graphs/<stem>"` or `"<m_Path>/<stem>"`.
        let sg_default = assets.join("Triplanar.shadergraph");
        fs::write(&sg_default, r#"{"m_SGVersion":3,"m_Path":"Shader Graphs"}"#).unwrap();
        fs::write(
            format!("{}.meta", sg_default.display()),
            "fileFormatVersion: 2\nguid: aaaa1111bbbb2222cccc3333dddd4444\n",
        )
        .unwrap();
        let sg_custom = assets.join("Water.shadergraph");
        fs::write(&sg_custom, r#"{"m_SGVersion":3,"m_Path":"Custom/Env"}"#).unwrap();
        fs::write(
            format!("{}.meta", sg_custom.display()),
            "fileFormatVersion: 2\nguid: 11112222333344445555666677778888\n",
        )
        .unwrap();

        let guids = collect_shader_guids(&[assets.clone()]);
        assert_eq!(
            guids
                .get("aaaa1111bbbb2222cccc3333dddd4444")
                .map(String::as_str),
            Some("Shader Graphs/Triplanar")
        );
        assert_eq!(
            guids
                .get("11112222333344445555666677778888")
                .map(String::as_str),
            Some("Custom/Env/Water")
        );

        // 2. QualitySettings-only URP project detects `UniversalPipeline`.
        fs::write(
            ps.join("GraphicsSettings.asset"),
            "m_CustomRenderPipeline: {fileID: 0}\n",
        )
        .unwrap();
        fs::write(
            ps.join("QualitySettings.asset"),
            "  - name: High\n    customRenderPipeline: {fileID: 11400000, guid: deadbeef, type: 2}\n",
        )
        .unwrap();
        assert_eq!(
            detect_active_pipeline_in_root(&tmp, true),
            "UniversalPipeline"
        );
        assert_eq!(detect_active_pipeline_in_root(&tmp, false), "");

        // 3. Editing an `.hlsl` include file changes the include hash.
        let inc = assets.join("Common.hlsl");
        fs::write(&inc, "float foo() { return 1.0; }\n").unwrap();
        let mut h1 = blake3::Hasher::new();
        hash_shader_includes(&mut h1, &[assets.clone()], Some(&tmp));
        fs::write(&inc, "float foo() { return 2.0; }\n").unwrap();
        let mut h2 = blake3::Hasher::new();
        hash_shader_includes(&mut h2, &[assets.clone()], Some(&tmp));
        assert_ne!(h1.finalize(), h2.finalize());

        // 4. Editing a project-root-relative include under `Modules/` also invalidates the hash.
        let mod_inc = tmp.join("Modules/Sub/Common.cginc");
        fs::create_dir_all(mod_inc.parent().unwrap()).unwrap();
        fs::write(&mod_inc, "#define MOD_A 1\n").unwrap();
        let mut h3 = blake3::Hasher::new();
        hash_shader_includes(&mut h3, &[assets.clone()], Some(&tmp));
        assert_ne!(h2.finalize(), h3.finalize());
        fs::write(&mod_inc, "#define MOD_A 2\n").unwrap();
        let mut h4 = blake3::Hasher::new();
        hash_shader_includes(&mut h4, &[assets.clone()], Some(&tmp));
        assert_ne!(h3.finalize(), h4.finalize());

        let _ = fs::remove_dir_all(&tmp);
    }

    #[test]
    fn fixed_function_particle_shader_generates_matching_precompile_job() {
        let ff_shader = r#"Shader "Mobile/Particles/Alpha Blended" {
Properties {
    _MainTex ("Particle Texture", 2D) = "white" {}
}
Category {
    Tags { "Queue"="Transparent" "IgnoreProjector"="True" "RenderType"="Transparent" }
    Blend SrcAlpha OneMinusSrcAlpha
    Cull Off Lighting Off ZWrite Off
    BindChannels {
        Bind "Color", color
        Bind "Vertex", vertex
        Bind "TexCoord", texcoord
    }
    SubShader {
        Pass {
            SetTexture [_MainTex] {
                combine texture * primary
            }
        }
    }
}
}"#;
        let grab_only_shader = r#"Shader "Custom/GrabOnly" {
SubShader {
    GrabPass { "_GrabTex" }
}
}"#;
        let sources = vec![
            (
                "Mobile/Particles/Alpha Blended".to_string(),
                PathBuf::from("Mobile-Particle-Alpha.shader"),
                None,
                ff_shader.to_string(),
            ),
            (
                "Custom/GrabOnly".to_string(),
                PathBuf::from("GrabOnly.shader"),
                None,
                grab_only_shader.to_string(),
            ),
        ];
        let (entries, jobs) = build_compile_jobs(
            &sources,
            &BTreeMap::new(),
            "",
            GraphicsDevice::Metal,
            false,
            false,
        );
        assert_eq!(entries.len(), 2);
        assert_eq!(
            jobs.len(),
            1,
            "fixed-function pass must produce a compile job while GrabPass must be skipped"
        );
        let job = &jobs[0];
        assert_eq!(job.shader_name, "Mobile/Particles/Alpha Blended");
        assert!(job.program.cg);

        // Verify the runtime parser produces the exact same program_key from stripped_shaderlab.
        let mut parsed = ShaderLab::parse_file_for_rules(
            &entries[0].stripped_shaderlab,
            Path::new(&entries[0].virtual_path),
            GraphicsDevice::Metal.pragma_renderer(),
            Some(SelectionRules::Unity6000_0),
        )
        .expect("stripped fixed-function shader should parse");
        parsed.select("");
        let generated = unbound_shaders::fixed::generate(&parsed.passes[0].states.fixed_function())
            .expect("fixed-function codegen should succeed");
        assert_eq!(program_key(true, &generated), job.program_key);
    }

    #[test]
    fn surface_shader_forward_base_and_forward_add_get_distinct_compile_jobs() {
        let surf_shader = r#"Shader "Test/SurfaceMultiPass" {
            Properties { _MainTex ("Base", 2D) = "white" {} }
            SubShader {
                Tags { "RenderType"="Opaque" }
                CGPROGRAM
                #pragma surface surf Lambert
                sampler2D _MainTex;
                struct Input { float2 uv_MainTex; };
                void surf(Input IN, inout SurfaceOutput o) {
                    o.Albedo = tex2D(_MainTex, IN.uv_MainTex).rgb;
                }
                ENDCG
            }
        }"#;
        let sources = vec![(
            "Test/SurfaceMultiPass".to_string(),
            PathBuf::from("Assets/Shaders/SurfaceMultiPass.shader"),
            None,
            surf_shader.to_string(),
        )];
        let (_entries, jobs) = build_compile_jobs(
            &sources,
            &BTreeMap::new(),
            "",
            GraphicsDevice::Metal,
            false,
            false,
        );
        let base_job = jobs
            .iter()
            .find(|j| j.program.light_mode.as_deref() == Some("ForwardBase"))
            .expect("ForwardBase job must exist");
        let add_job = jobs
            .iter()
            .find(|j| j.program.light_mode.as_deref() == Some("ForwardAdd"))
            .expect("ForwardAdd job must exist separately from ForwardBase");
        assert_ne!(
            base_job.program_key, add_job.program_key,
            "ForwardBase and ForwardAdd must not share one program_key"
        );
        assert!(add_job.program_key.ends_with(":forwardadd"));
        assert!(
            base_job.candidate_keyword_sets.contains(&vec![
                "DIRECTIONAL".to_string(),
                "FOG_LINEAR".to_string(),
                "LIGHTMAP_ON".to_string(),
                "LIGHTMAP_SHADOW_MIXING".to_string(),
                "SHADOWS_SCREEN".to_string(),
            ]),
            "ForwardBase must precompile Subtractive LIGHTMAP_SHADOW_MIXING variant"
        );
        assert!(
            add_job
                .candidate_keyword_sets
                .contains(&vec!["FOG_LINEAR".to_string(), "SPOT".to_string()])
        );
    }

    #[test]
    fn collects_package_resources_and_always_included_shaders() {
        let tmp =
            std::env::temp_dir().join(format!("unbound-pkg-res-shaders-{}", std::process::id()));
        let _ = fs::remove_dir_all(&tmp);
        let pkg = tmp.join("Packages").join("com.example.effects");
        let ps = tmp.join("ProjectSettings");
        fs::create_dir_all(pkg.join("Resources/Sub")).unwrap();
        fs::create_dir_all(pkg.join("Shaders")).unwrap();
        fs::create_dir_all(pkg.join("Editor/Resources")).unwrap();
        fs::create_dir_all(pkg.join("Tests/Resources")).unwrap();
        fs::create_dir_all(pkg.join("Samples~/Demo/Resources")).unwrap();
        fs::create_dir_all(&ps).unwrap();

        let runtime_res = pkg.join("Resources/Sub/Effect.shader");
        fs::write(&runtime_res, "Shader \"Hidden/Example/Effect\" {}").unwrap();
        fs::write(
            pkg.join("Shaders/Unused.shader"),
            "Shader \"Example/Unused\" {}",
        )
        .unwrap();
        fs::write(
            pkg.join("Editor/Resources/Ed.shader"),
            "Shader \"Example/Ed\" {}",
        )
        .unwrap();
        fs::write(
            pkg.join("Tests/Resources/Test.shader"),
            "Shader \"Example/Test\" {}",
        )
        .unwrap();
        fs::write(
            pkg.join("Samples~/Demo/Resources/Sample.shader"),
            "Shader \"Example/Sample\" {}",
        )
        .unwrap();

        let found = collect_package_resources_shader_files(&[pkg.clone()]);
        assert_eq!(found, vec![runtime_res]);

        // Also test GraphicsSettings.asset `m_AlwaysIncludedShaders`.
        fs::write(
            ps.join("GraphicsSettings.asset"),
            r#"%YAML 1.1
--- !u!30 &1
GraphicsSettings:
  m_AlwaysIncludedShaders:
  - {fileID: 4800000, guid: aabbccdd11223344556677889900aabb, type: 3}
  - {fileID: 4800000, guid: 0000000000000000f000000000000000, type: 0}
  m_PreloadedShaders: []
"#,
        )
        .unwrap();
        let mut guids = HashMap::new();
        guids.insert(
            "aabbccdd11223344556677889900aabb".to_string(),
            "Custom/AlwaysIncluded".to_string(),
        );
        let mut builtins = HashMap::new();
        builtins.insert(
            (BUILTIN_EXTRA_GUID.to_string(), 202),
            "Legacy Shaders/Particles/Additive (Soft)".to_string(),
        );
        builtins.insert(
            (BUILTIN_EXTRA_GUID.to_string(), 200),
            "Legacy Shaders/Particles/Additive".to_string(),
        );
        let always = collect_always_included_shaders(&tmp, &guids, &builtins);
        assert_eq!(always, vec!["Custom/AlwaysIncluded".to_string()]);

        // Verify built-in archive lookup resolves fileIDs beyond the static fallback table
        // and takes precedence over fallback IDs for the active Unity release.
        let mat_ref = unbound_yaml::parse_value(
            "{fileID: 202, guid: 0000000000000000f000000000000000, type: 0}",
        )
        .unwrap();
        assert_eq!(
            resolve_material_shader_name(&mat_ref, &guids, &builtins).as_deref(),
            Some("Legacy Shaders/Particles/Additive (Soft)")
        );
        let mat_ref_200 = unbound_yaml::parse_value(
            "{fileID: 200, guid: 0000000000000000f000000000000000, type: 0}",
        )
        .unwrap();
        assert_eq!(
            resolve_material_shader_name(&mat_ref_200, &guids, &builtins).as_deref(),
            Some("Legacy Shaders/Particles/Additive")
        );
        // Missing directory returns empty map without failing.
        assert!(collect_builtin_shader_file_ids(&tmp.join("nonexistent")).is_empty());

        let _ = fs::remove_dir_all(&tmp);
    }

    #[test]
    fn urp_post_processing_and_copy_depth_precompile_coverage() {
        for required in [
            "Hidden/Universal Render Pipeline/GaussianDepthOfField",
            "Hidden/Universal Render Pipeline/BokehDepthOfField",
            "Hidden/Universal Render Pipeline/PaniniProjection",
            "Hidden/Universal Render Pipeline/CameraMotionBlur",
            "Hidden/Universal Render Pipeline/SubpixelMorphologicalAntialiasing",
            "Hidden/Universal Render Pipeline/Edge Adaptive Spatial Upsampling",
            "Hidden/Universal Render Pipeline/TemporalAA",
            "Hidden/Universal Render Pipeline/LensFlareScreenSpace",
            "Hidden/Universal Render Pipeline/LensFlareDataDriven",
        ] {
            assert!(
                ESSENTIAL_URP_SHADERS.contains(&required),
                "missing essential URP post-processing shader: {required}"
            );
        }

        let copy_depth = build_candidate_keyword_sets(
            "Hidden/Universal Render Pipeline/CopyDepth",
            None,
            &[],
            true,
        );
        assert!(copy_depth.contains(&vec!["_DEPTH_MSAA_4".to_string()]));
        assert!(copy_depth.contains(&vec![
            "_DEPTH_MSAA_4".to_string(),
            "_OUTPUT_DEPTH".to_string()
        ]));

        let dof = build_candidate_keyword_sets(
            "Hidden/Universal Render Pipeline/GaussianDepthOfField",
            None,
            &[],
            true,
        );
        assert!(dof.contains(&vec!["_HIGH_QUALITY_SAMPLING".to_string()]));
        assert!(dof.contains(&vec!["_ENABLE_ALPHA_OUTPUT".to_string()]));

        let panini = build_candidate_keyword_sets(
            "Hidden/Universal Render Pipeline/PaniniProjection",
            None,
            &[],
            true,
        );
        assert!(panini.contains(&vec!["_GENERIC".to_string()]));
        assert!(panini.contains(&vec!["_UNIT_DISTANCE".to_string()]));

        let urp_lit = build_candidate_keyword_sets(
            "Universal Render Pipeline/Lit",
            Some("UniversalForward"),
            &[],
            true,
        );
        assert!(urp_lit.contains(&vec![
            "FOG_LINEAR".to_string(),
            "_ADDITIONAL_LIGHTS".to_string(),
            "_MAIN_LIGHT_SHADOWS_CASCADE".to_string(),
        ]));
        assert!(urp_lit.contains(&vec![
            "FOG_EXP2".to_string(),
            "_MAIN_LIGHT_SHADOWS_CASCADE".to_string(),
        ]));

        let skybox = build_candidate_keyword_sets("Skybox/Procedural", None, &[], false);
        assert!(skybox.contains(&vec!["_SUNDISK_NONE".to_string()]));
        assert!(skybox.contains(&vec!["_SUNDISK_SIMPLE".to_string()]));
        assert!(skybox.contains(&vec!["_SUNDISK_HIGH_QUALITY".to_string()]));
    }

    #[test]
    fn tmp_shaders_include_outline_and_underlay_candidate_keywords() {
        let tmp_sets =
            build_candidate_keyword_sets("TextMeshPro/Mobile/Distance Field", None, &[], false);
        assert!(tmp_sets.contains(&vec!["OUTLINE_ON".to_string()]));
        assert!(tmp_sets.contains(&vec!["UNDERLAY_ON".to_string()]));
        assert!(tmp_sets.contains(&vec!["OUTLINE_ON".to_string(), "UNDERLAY_ON".to_string()]));
        assert!(tmp_sets.contains(&vec!["UNITY_UI_CLIP_RECT".to_string()]));

        // Non-TMP UI shaders must not pick up TMP-specific keywords.
        let ui_sets = build_candidate_keyword_sets("UI/Default", None, &[], false);
        assert!(!ui_sets.contains(&vec!["UNDERLAY_ON".to_string()]));
        assert!(!ui_sets.contains(&vec!["OUTLINE_ON".to_string()]));
    }

    #[test]
    fn deferred_and_postprocessing_shaders_include_hdr_and_effect_variants() {
        assert!(ESSENTIAL_BUILTIN_SHADERS.contains(&"Hidden/Internal-DeferredShading"));
        assert!(ESSENTIAL_BUILTIN_SHADERS.contains(&"Hidden/Internal-DeferredReflections"));
        assert!(ESSENTIAL_POSTPROCESSING_SHADERS.contains(&"Hidden/PostProcessing/CopyStd"));
        assert!(ESSENTIAL_POSTPROCESSING_SHADERS.contains(&"Hidden/PostProcessing/Uber"));
        assert!(ESSENTIAL_POSTPROCESSING_SHADERS.contains(&"Hidden/PostProcessing/FinalPass"));

        let sss =
            build_candidate_keyword_sets("Hidden/Internal-ScreenSpaceShadows", None, &[], false);
        assert!(sss.contains(&vec![
            "SHADOWS_SPLIT_SPHERES".to_string(),
            "UNITY_HDR_ON".to_string()
        ]));

        let def = build_candidate_keyword_sets("Hidden/Internal-DeferredShading", None, &[], false);
        assert!(def.contains(&vec![
            "DIRECTIONAL".to_string(),
            "SHADOWS_SCREEN".to_string(),
            "UNITY_HDR_ON".to_string()
        ]));

        let final_pass =
            build_candidate_keyword_sets("Hidden/PostProcessing/FinalPass", None, &[], false);
        assert!(final_pass.contains(&vec!["FXAA_LOW".to_string()]));

        let uber = build_candidate_keyword_sets("Hidden/PostProcessing/Uber", None, &[], false);
        assert!(uber.contains(&vec![
            "BLOOM_LOW".to_string(),
            "COLOR_GRADING_LDR_2D".to_string(),
            "FINALPASS".to_string()
        ]));
    }

    #[test]
    fn compute_shaders_precompile_for_android_vulkan_and_ios_metal() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_precompile_compute_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        let compute_dir = dir.join("Assets/Shaders");
        fs::create_dir_all(&compute_dir).unwrap();
        let compute_src = r#"
#pragma kernel CSMain
#pragma multi_compile _ DOUBLE_SCALE

RWStructuredBuffer<float> Result;
float _Factor;

[numthreads(8, 4, 1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    float v = float(id.x) * _Factor;
#ifdef DOUBLE_SCALE
    v *= 2.0;
#endif
    Result[id.x] = v;
}
"#;
        let compute_path = compute_dir.join("Scale.compute");
        fs::write(&compute_path, compute_src).unwrap();

        for (target_name, device) in [
            ("android", GraphicsDevice::Vulkan),
            ("ios", GraphicsDevice::Metal),
        ] {
            let settings = Settings {
                includes: unbound_shaders::Includes {
                    project: dir.clone(),
                    packages: Vec::new(),
                    cg_includes: None,
                },
                unity_version: 6000071,
                cache_dir: None,
                platform_defines: Vec::new(),
                device,
                opengl_shading_language: false,
            };
            let mut compiler = ShaderCompiler::new(settings).expect("compiler");
            let kernels = compile_compute_file_kernels(
                &mut compiler,
                "Assets/Shaders/Scale.compute",
                &compute_path,
                compute_src.as_bytes(),
            );
            assert!(
                kernels.len() >= 2,
                "{target_name}: expected base + DOUBLE_SCALE compute kernels, got {}",
                kernels.len()
            );
            let bundle = PrecompiledShaderBundle {
                device: format!("{device:?}"),
                unity_version: "6000.0.71f1".to_string(),
                shaders: Vec::new(),
                variants: Vec::new(),
                compute_kernels: kernels,
            };
            let encoded = bundle.encode().expect("encode bundle");
            let decoded = PrecompiledShaderBundle::decode(&encoded).expect("decode bundle");
            let index = unbound_shaders::bundle::PrecompiledShaderIndex::from_bundle(decoded);
            assert!(index.compute_kernel_count() >= 2);
            // Lookup must work both by Unity-relative path and by absolute device path!
            let base = index
                .lookup_compute(
                    "/data/app/unbound/assets/Assets/Shaders/Scale.compute",
                    "CSMain",
                    &[],
                )
                .expect("base compute kernel");
            assert_eq!(base.workgroup_size, [8, 4, 1]);
            assert!(!base.wgsl.is_empty());
            let scaled = index
                .lookup_compute(
                    "Assets/Shaders/Scale.compute",
                    "CSMain",
                    &["DOUBLE_SCALE".to_string()],
                )
                .expect("DOUBLE_SCALE compute kernel");
            assert_eq!(scaled.workgroup_size, [8, 4, 1]);
            assert_eq!(
                index.compute_kernel_threads("Assets/Shaders/Scale.compute", "CSMain", &[]),
                Some([8, 4, 1])
            );
            let kws = index
                .compute_keywords_for_file("/tmp/Assets/Shaders/Scale.compute")
                .expect("compute keywords");
            assert!(kws.iter().any(|k| k == "DOUBLE_SCALE"));
        }

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn candidate_keyword_sets_include_single_keyword_disable_subsets() {
        let mat_sets = vec![vec!["FEATURE_A".to_string(), "FEATURE_B".to_string()]];
        let cands = build_candidate_keyword_sets(
            "Custom/TestShader",
            Some("ForwardBase"),
            &mat_sets,
            false,
        );
        assert!(
            cands.contains(&vec!["FEATURE_A".to_string(), "FEATURE_B".to_string()]),
            "exact material keyword set must be present"
        );
        assert!(
            cands.contains(&vec!["FEATURE_B".to_string()]),
            "single-keyword DisableKeyword subset (without FEATURE_A) must be present"
        );
        assert!(
            cands.contains(&vec![
                "DIRECTIONAL".to_string(),
                "FEATURE_B".to_string(),
                "SHADOWS_SCREEN".to_string(),
            ]),
            "single-keyword subset must also combine with ForwardBase dynamic lighting keywords"
        );

        // Unsorted / duplicate input keywords are normalized before generating subsets.
        let dup_mat_sets = vec![vec![
            "KW_B".to_string(),
            "KW_A".to_string(),
            "KW_B".to_string(),
        ]];
        let dup_cands =
            build_candidate_keyword_sets("Custom/TestShader", Some("Always"), &dup_mat_sets, false);
        assert!(dup_cands.contains(&vec!["KW_A".to_string(), "KW_B".to_string()]));
        assert!(dup_cands.contains(&vec!["KW_A".to_string()]));
        assert!(dup_cands.contains(&vec!["KW_B".to_string()]));

        // Boundary len == 1: exact + base `[]` present, no extra bogus subsets.
        let one = vec![vec!["ONLY_ONE".to_string()]];
        let one_cands =
            build_candidate_keyword_sets("Custom/TestShader", Some("Always"), &one, false);
        assert_eq!(one_cands.len(), 2);
        assert!(one_cands.contains(&vec![]));
        assert!(one_cands.contains(&vec!["ONLY_ONE".to_string()]));

        // Boundary len == 6: single-keyword removal subsets ARE generated (1 base + 1 full + 6 subsets = 8).
        let six: Vec<String> = (1..=6).map(|i| format!("K{i}")).collect();
        let six_cands = build_candidate_keyword_sets(
            "Custom/TestShader",
            Some("Always"),
            std::slice::from_ref(&six),
            false,
        );
        assert_eq!(six_cands.len(), 8);
        assert!(six_cands.contains(&vec![
            "K1".to_string(),
            "K2".to_string(),
            "K3".to_string(),
            "K4".to_string(),
            "K5".to_string(),
        ]));

        // Boundary len == 7: above cap (<= 6), so only base `[]` and exact 7-keyword set are emitted.
        let seven: Vec<String> = (1..=7).map(|i| format!("K{i}")).collect();
        let seven_cands = build_candidate_keyword_sets(
            "Custom/TestShader",
            Some("Always"),
            std::slice::from_ref(&seven),
            false,
        );
        assert_eq!(seven_cands.len(), 2);
        assert!(seven_cands.contains(&vec![]));
        assert!(seven_cands.contains(&seven));
    }

    #[test]
    fn urp_forward_and_gbuffer_passes_include_lightmap_forward_plus_and_skybox_variants() {
        let normal_base = vec![vec!["_NORMALMAP".to_string()]];
        let urp_fwd = build_candidate_keyword_sets(
            "Custom/BakedLit",
            Some("UniversalForwardOnly"),
            &normal_base,
            true,
        );
        assert!(urp_fwd.contains(&vec![
            "DIRLIGHTMAP_COMBINED".to_string(),
            "FOG_LINEAR".to_string(),
            "LIGHTMAP_ON".to_string(),
            "_FORWARD_PLUS".to_string(),
            "_NORMALMAP".to_string(),
        ]));
        assert!(urp_fwd.contains(&vec![
            "DIRLIGHTMAP_COMBINED".to_string(),
            "FOG_LINEAR".to_string(),
            "LIGHTMAP_ON".to_string(),
            "_FORWARD_PLUS".to_string(),
        ]));
        assert!(urp_fwd.contains(&vec!["LIGHTMAP_ON".to_string()]));
        assert!(urp_fwd.contains(&vec![
            "DIRLIGHTMAP_COMBINED".to_string(),
            "LIGHTMAP_ON".to_string(),
            "SHADOWS_SHADOWMASK".to_string(),
        ]));

        let urp_gbuf = build_candidate_keyword_sets(
            "Universal Render Pipeline/Lit",
            Some("UniversalGBuffer"),
            &[],
            true,
        );
        assert!(urp_gbuf.contains(&vec![
            "DIRLIGHTMAP_COMBINED".to_string(),
            "LIGHTMAP_ON".to_string(),
            "_RENDER_PASS_ENABLED".to_string(),
        ]));

        // Control: non-URP projects do not receive URP UniversalForwardOnly extras.
        let non_urp = build_candidate_keyword_sets(
            "Custom/BakedLit",
            Some("UniversalForwardOnly"),
            &[],
            false,
        );
        assert!(!non_urp.contains(&vec![
            "DIRLIGHTMAP_COMBINED".to_string(),
            "LIGHTMAP_ON".to_string(),
            "_FORWARD_PLUS".to_string(),
        ]));

        let panoramic = build_candidate_keyword_sets("Skybox/Panoramic", None, &[], true);
        assert!(panoramic.contains(&vec!["_MAPPING_LATITUDE_LONGITUDE_LAYOUT".to_string()]));
        assert!(panoramic.contains(&vec!["_MAPPING_6_FRAMES_LAYOUT".to_string()]));

        let core_blit = build_candidate_keyword_sets("Hidden/Universal/CoreBlit", None, &[], true);
        assert!(core_blit.contains(&vec!["BLIT_DECODE_HDR".to_string()]));
        assert!(core_blit.contains(&vec![
            "BLIT_DECODE_HDR".to_string(),
            "_LINEAR_TO_SRGB_CONVERSION".to_string(),
        ]));
    }

    #[test]
    fn android_precompile_target_resolves_mobile_and_lightmap_shader_defines() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_precompile_android_defines_test_{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(dir.join("ProjectSettings")).unwrap();
        fs::write(
            dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        fs::write(
            dir.join("ProjectSettings/ProjectSettings.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!129 &1\nPlayerSettings:\n  productName: Demo\n",
        )
        .unwrap();
        let settings = unbound_project::Settings::read(&dir).unwrap();

        // Both lowercase "android" and canonical "Android" must resolve Android mobile defines
        // (SHADER_API_MOBILE, UNITY_NO_DXT5nm, UNITY_LIGHTMAP_DLDR_ENCODING) rather than falling
        // back to desktop Standalone defines.
        for tag in ["android", "Android"] {
            let defines = settings.shader_defines(shader_define_group(tag), GraphicsDevice::Vulkan);
            assert!(defines.contains(&"SHADER_API_MOBILE"), "{tag}: {defines:?}");
            assert!(defines.contains(&"UNITY_NO_DXT5nm"), "{tag}: {defines:?}");
            assert!(
                defines.contains(&"UNITY_LIGHTMAP_DLDR_ENCODING"),
                "{tag}: {defines:?}"
            );
            assert!(
                !defines.contains(&"SHADER_API_DESKTOP"),
                "{tag}: {defines:?}"
            );
        }

        // Control: High lightmap encoding quality on Android selects UNITY_LIGHTMAP_FULL_HDR.
        fs::write(
            dir.join("ProjectSettings/ProjectSettings.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!129 &1\nPlayerSettings:\n  productName: Demo\n  m_BuildTargetGroupLightmapEncodingQuality:\n  - serializedVersion: 2\n    m_BuildTarget: Android\n    m_EncodingQuality: 2\n",
        )
        .unwrap();
        let high_settings = unbound_project::Settings::read(&dir).unwrap();
        let high_defines =
            high_settings.shader_defines(shader_define_group("android"), GraphicsDevice::Vulkan);
        assert!(high_defines.contains(&"UNITY_LIGHTMAP_FULL_HDR"));
        assert!(!high_defines.contains(&"UNITY_LIGHTMAP_DLDR_ENCODING"));

        let _ = fs::remove_dir_all(&dir);
    }
}
