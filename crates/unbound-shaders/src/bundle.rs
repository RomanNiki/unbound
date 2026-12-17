//! Versioned precompiled shader bundle (`shaders.ushader`) produced at host build time by
//! `unbound-build` and loaded at runtime by mobile builds (`unbound-render` without the
//! `runtime-shader-compile` feature, so no `shaderc` or `naga` compiler ships on device).

use crate::{Compiled, Program, compute, shaderlab};
use anyhow::{Context, Result, bail};
use serde::{Deserialize, Serialize};
use std::{
    collections::{HashMap, HashSet},
    path::PathBuf,
    sync::{Arc, Mutex},
};

/// File header magic for `shaders.ushader`.
pub const BUNDLE_MAGIC: &[u8; 8] = b"USHDR001";

/// Binary envelope format version. Bumped whenever the `shaders.ushader` envelope changes.
pub const BUNDLE_FORMAT_VERSION: u32 = 2;

/// Line prefix injected into stripped ShaderLab program blocks to identify the precompiled pass.
pub const PRECOMPILED_MARKER: &str = "// __UNBOUND_PRECOMPILED__:";

/// One ShaderLab asset packed into a precompiled shader bundle.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PackedShaderEntry {
    /// ShaderLab name (`Shader "<name>"`).
    pub name: String,
    /// Optional Unity `.shader.meta` / `.shadergraph.meta` GUID.
    #[serde(default)]
    pub guid: Option<String>,
    /// Virtual path used inside [`shaderlab::ShaderIndex`] (e.g. `precompiled/Standard.shader`).
    pub virtual_path: String,
    /// Stripped ShaderLab source preserving SubShaders, Passes, Properties, Tags, render states,
    /// `#pragma` directives, and [`PRECOMPILED_MARKER`] keys in place of full HLSL/CG bodies.
    pub stripped_shaderlab: String,
}

/// One precompiled graphics shader pass variant stored in a bundle.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct PrecompiledVariant {
    pub shader_name: String,
    pub program_key: String,
    #[serde(default)]
    pub keywords: Vec<String>,
    #[serde(default)]
    pub linear: bool,
    #[serde(default)]
    pub uav_formats: Vec<(u32, String)>,
    pub compiled: Compiled,
}

/// One precompiled compute shader kernel variant stored in a bundle.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct PrecompiledComputeKernel {
    pub file: String,
    pub kernel: String,
    #[serde(default)]
    pub keywords: Vec<String>,
    pub compiled: compute::CompiledKernel,
}

/// Serializable payload of a `shaders.ushader` bundle.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct PrecompiledShaderBundle {
    pub device: String,
    pub unity_version: String,
    #[serde(default)]
    pub shaders: Vec<PackedShaderEntry>,
    #[serde(default)]
    pub variants: Vec<PrecompiledVariant>,
    #[serde(default)]
    pub compute_kernels: Vec<PrecompiledComputeKernel>,
}

/// Computes the deterministic content key for a ShaderLab pass program (`cg` + combined code).
pub fn program_key(cg: bool, combined_source: &str) -> String {
    let mut h = blake3::Hasher::new();
    h.update(&[u8::from(cg)]);
    for line in combined_source.lines() {
        h.update(line.trim_end_matches('\r').as_bytes());
        h.update(b"\n");
    }
    h.finalize().to_hex().to_string()
}

/// Extracts the [`PRECOMPILED_MARKER`] key from a stripped pass program source, if present.
pub fn extract_precompiled_key(source: &str) -> Option<&str> {
    let idx = source.rfind(PRECOMPILED_MARKER)?;
    let rest = &source[idx + PRECOMPILED_MARKER.len()..];
    let key = rest.lines().next()?.trim();
    if key.is_empty() { None } else { Some(key) }
}

/// Qualifies a pass program content key with its normalized ShaderLab `LightMode` tag so
/// synthesized multi-pass surface shaders (`ForwardBase`, `ForwardAdd`, `ShadowCaster`) that
/// share identical source text never collide in the precompiled shader bundle.
pub fn qualify_program_key(base_key: &str, light_mode: Option<&str>) -> String {
    match light_mode.map(str::trim).filter(|m| !m.is_empty()) {
        Some(mode) => format!("{base_key}:{}", mode.to_ascii_lowercase()),
        None => base_key.to_string(),
    }
}

/// Resolves the bundle lookup key for `program`: uses its embedded [`PRECOMPILED_MARKER`] when
/// present (stripped ShaderLab), otherwise hashes `(program.cg, program.source)` (e.g. synthesized
/// fixed-function pass programs), qualified with `program.light_mode` so passes with distinct
/// `LightMode` tags remain isolated.
pub fn lookup_key_for_program(program: &Program) -> String {
    let base = if let Some(key) = extract_precompiled_key(&program.source) {
        key.to_string()
    } else {
        program_key(program.cg, &program.source)
    };
    qualify_program_key(&base, program.light_mode.as_deref())
}

/// Strips HLSL/CG program bodies from a `.shader` source while keeping all ShaderLab structure,
/// properties, tags, render states, `#pragma` directives, and injecting [`PRECOMPILED_MARKER`]
/// keys matching [`program_key`] of each pass's full combined code.
pub fn strip_shaderlab_for_bundle(source: &str) -> String {
    shaderlab::strip_shaderlab_for_bundle(source)
}

/// Strips a `#<16-hex>` generated-shader content-key suffix from `name`, returning the base
/// ShaderLab name when present.
pub fn strip_content_key_suffix(name: &str) -> Option<&str> {
    let (base, suffix) = name.rsplit_once('#')?;
    if !base.is_empty() && suffix.len() == 16 && suffix.bytes().all(|b| b.is_ascii_hexdigit()) {
        Some(base)
    } else {
        None
    }
}

impl PrecompiledShaderBundle {
    /// Encodes this bundle into the versioned LZ4-compressed `shaders.ushader` binary format.
    pub fn encode(&self) -> Result<Vec<u8>> {
        let json = serde_json::to_vec(self).context("serializing precompiled shader bundle")?;
        let compressed = lz4_flex::compress_prepend_size(&json);
        let mut out = Vec::with_capacity(8 + 4 + 4 + compressed.len());
        out.extend_from_slice(BUNDLE_MAGIC);
        out.extend_from_slice(&BUNDLE_FORMAT_VERSION.to_le_bytes());
        out.extend_from_slice(&crate::FORMAT_VERSION.to_le_bytes());
        out.extend_from_slice(&compressed);
        Ok(out)
    }

    /// Decodes a `shaders.ushader` binary bundle, validating magic and format versions.
    pub fn decode(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < 16 {
            bail!(
                "precompiled shader bundle truncated ({} bytes)",
                bytes.len()
            );
        }
        if &bytes[..8] != BUNDLE_MAGIC {
            bail!("invalid precompiled shader bundle magic");
        }
        let bundle_ver = u32::from_le_bytes(bytes[8..12].try_into().unwrap());
        if bundle_ver != BUNDLE_FORMAT_VERSION {
            bail!(
                "unsupported precompiled shader bundle format version {bundle_ver} (expected {BUNDLE_FORMAT_VERSION})"
            );
        }
        let shader_ver = u32::from_le_bytes(bytes[12..16].try_into().unwrap());
        if shader_ver != crate::FORMAT_VERSION {
            bail!(
                "precompiled shader bundle shader format version {shader_ver} does not match runtime {}",
                crate::FORMAT_VERSION
            );
        }
        let json = lz4_flex::decompress_size_prepended(&bytes[16..])
            .context("decompressing precompiled shader bundle")?;
        let bundle: Self =
            serde_json::from_slice(&json).context("deserializing precompiled shader bundle")?;
        Ok(bundle)
    }

    /// Lists all shader names in this bundle plus base-name aliases for generated `#<hex16>`
    /// shaders when no unhashed shader with that exact name exists.
    pub fn shader_names_with_aliases(&self) -> Vec<String> {
        let mut seen: HashSet<String> = HashSet::with_capacity(self.shaders.len());
        let mut names: Vec<String> = Vec::with_capacity(self.shaders.len());
        for s in &self.shaders {
            if seen.insert(s.name.clone()) {
                names.push(s.name.clone());
            }
        }
        for s in &self.shaders {
            if let Some(base) = strip_content_key_suffix(&s.name)
                && seen.insert(base.to_string())
            {
                names.push(base.to_string());
            }
        }
        names
    }

    /// Builds an in-memory [`shaderlab::ShaderIndex`] from the stripped ShaderLab entries in this
    /// bundle so `Resolver`, `Shader.Find`, and `shader-passes` work without filesystem scanning.
    pub fn build_shader_index(
        &self,
        rules: Option<shaderlab::SelectionRules>,
    ) -> shaderlab::ShaderIndex {
        let mut seen: HashSet<String> = HashSet::with_capacity(self.shaders.len());
        let mut entries: Vec<(String, PathBuf, String)> = Vec::with_capacity(self.shaders.len());
        for s in &self.shaders {
            seen.insert(s.name.clone());
            entries.push((
                s.name.clone(),
                PathBuf::from(&s.virtual_path),
                s.stripped_shaderlab.clone(),
            ));
        }
        // Register base-name aliases for generated shaders (e.g. `Shader Graphs/Example#...`
        // -> `Shader Graphs/Example`) when no unhashed shader with that exact name exists.
        for s in &self.shaders {
            if let Some(base) = strip_content_key_suffix(&s.name)
                && seen.insert(base.to_string())
            {
                entries.push((
                    base.to_string(),
                    PathBuf::from(&s.virtual_path),
                    s.stripped_shaderlab.clone(),
                ));
            }
        }
        shaderlab::ShaderIndex::from_in_memory(entries, rules)
    }
}

type ExactVariantKey = (String, Vec<String>, bool, Vec<(u32, String)>);

struct IndexedVariant {
    keywords: Vec<String>,
    linear: bool,
    uav_formats: Vec<(u32, String)>,
    compiled: Arc<Compiled>,
}

struct IndexedCompute {
    keywords: Vec<String>,
    compiled: Arc<compute::CompiledKernel>,
}

/// Fast runtime lookup table constructed from a [`PrecompiledShaderBundle`].
pub struct PrecompiledShaderIndex {
    exact: HashMap<ExactVariantKey, Arc<Compiled>>,
    by_program: HashMap<String, Vec<IndexedVariant>>,
    by_shader_name: HashMap<String, Vec<IndexedVariant>>,
    compute_exact: HashMap<(String, String, Vec<String>), Arc<compute::CompiledKernel>>,
    compute_by_kernel: HashMap<(String, String), Vec<IndexedCompute>>,
    compute_files: HashMap<String, Vec<String>>,
    shader_guid_by_name: HashMap<String, String>,
    shader_name_by_guid: HashMap<String, String>,
    shader_sources_by_name: HashMap<String, String>,
    warned_fallbacks: Mutex<HashSet<(String, Vec<String>, bool)>>,
}

impl PrecompiledShaderIndex {
    /// Indexes all precompiled variants and compute kernels in `bundle` for O(1) exact lookups.
    pub fn from_bundle(bundle: PrecompiledShaderBundle) -> Self {
        let mut exact = HashMap::with_capacity(bundle.variants.len());
        let mut by_program: HashMap<String, Vec<IndexedVariant>> = HashMap::new();
        let mut by_shader_name: HashMap<String, Vec<IndexedVariant>> = HashMap::new();

        for mut v in bundle.variants {
            v.keywords.sort();
            v.keywords.dedup();
            v.uav_formats.sort();
            let compiled = Arc::new(v.compiled);
            let key = (
                v.program_key.clone(),
                v.keywords.clone(),
                v.linear,
                v.uav_formats.clone(),
            );
            exact.entry(key).or_insert_with(|| compiled.clone());
            // Alias the first declared-UAV variant under `uav_formats: []` in memory so callers
            // without explicit UAV format overrides get an O(1) hit without duplicating WGSL in
            // the serialized bundle.
            if !v.uav_formats.is_empty() {
                let default_key = (
                    v.program_key.clone(),
                    v.keywords.clone(),
                    v.linear,
                    Vec::new(),
                );
                exact.entry(default_key).or_insert_with(|| compiled.clone());
            }
            by_program
                .entry(v.program_key)
                .or_default()
                .push(IndexedVariant {
                    keywords: v.keywords.clone(),
                    linear: v.linear,
                    uav_formats: v.uav_formats.clone(),
                    compiled: compiled.clone(),
                });
            let base_alias = strip_content_key_suffix(&v.shader_name).map(str::to_string);
            by_shader_name
                .entry(v.shader_name)
                .or_default()
                .push(IndexedVariant {
                    keywords: v.keywords.clone(),
                    linear: v.linear,
                    uav_formats: v.uav_formats.clone(),
                    compiled: compiled.clone(),
                });
            if let Some(base) = base_alias {
                by_shader_name
                    .entry(base)
                    .or_default()
                    .push(IndexedVariant {
                        keywords: v.keywords,
                        linear: v.linear,
                        uav_formats: v.uav_formats,
                        compiled,
                    });
            }
        }

        let mut compute_exact = HashMap::with_capacity(bundle.compute_kernels.len());
        let mut compute_by_kernel: HashMap<(String, String), Vec<IndexedCompute>> = HashMap::new();
        let mut compute_files: HashMap<String, Vec<String>> = HashMap::new();
        for mut k in bundle.compute_kernels {
            k.keywords.sort();
            k.keywords.dedup();
            let norm_file = normalize_compute_file_key(&k.file);
            let compiled = Arc::new(k.compiled);
            let kw_list = compute_files.entry(norm_file.clone()).or_default();
            for kw in &k.keywords {
                if !kw_list.contains(kw) {
                    kw_list.push(kw.clone());
                }
            }
            compute_exact
                .entry((norm_file.clone(), k.kernel.clone(), k.keywords.clone()))
                .or_insert_with(|| compiled.clone());
            compute_by_kernel
                .entry((norm_file, k.kernel))
                .or_default()
                .push(IndexedCompute {
                    keywords: k.keywords,
                    compiled,
                });
        }

        let mut shader_guid_by_name = HashMap::new();
        let mut shader_name_by_guid = HashMap::new();
        let mut shader_sources_by_name = HashMap::with_capacity(bundle.shaders.len());
        for s in &bundle.shaders {
            shader_sources_by_name.insert(s.name.clone(), s.stripped_shaderlab.clone());
            if let Some(guid) = &s.guid {
                let g = guid.to_ascii_lowercase();
                shader_guid_by_name.insert(s.name.clone(), g.clone());
                shader_name_by_guid.insert(g, s.name.clone());
            }
        }
        for s in &bundle.shaders {
            if let Some(base) = strip_content_key_suffix(&s.name) {
                shader_sources_by_name
                    .entry(base.to_string())
                    .or_insert_with(|| s.stripped_shaderlab.clone());
                if let Some(guid) = &s.guid {
                    shader_guid_by_name
                        .entry(base.to_string())
                        .or_insert_with(|| guid.to_ascii_lowercase());
                }
            }
        }

        Self {
            exact,
            by_program,
            by_shader_name,
            compute_exact,
            compute_by_kernel,
            compute_files,
            shader_guid_by_name,
            shader_name_by_guid,
            shader_sources_by_name,
            warned_fallbacks: Mutex::new(HashSet::new()),
        }
    }

    pub fn variant_count(&self) -> usize {
        self.exact.len()
    }

    pub fn compute_kernel_count(&self) -> usize {
        self.compute_exact.len()
    }

    pub fn shader_guid(&self, name: &str) -> Option<&str> {
        self.shader_guid_by_name.get(name).map(String::as_str)
    }

    pub fn shader_name_by_guid(&self, guid: &str) -> Option<&str> {
        self.shader_name_by_guid
            .get(&guid.to_ascii_lowercase())
            .map(String::as_str)
    }

    /// Looks up a precompiled graphics shader pass variant.
    ///
    /// First tries an exact match on `(program_key, sorted_keywords, linear, uav_formats)`.
    /// If the exact variant was not precompiled, selects the closest compatible variant of the
    /// same pass (preferring a keyword subset with maximum overlap and matching color space, or
    /// the base variant) and logs a single warning per missed key.
    pub fn lookup_graphics(
        &self,
        shader_name: &str,
        program: &Program,
        keywords: &[String],
        linear: bool,
        uav_formats: &[(u32, String)],
    ) -> Option<Arc<Compiled>> {
        let program_key = lookup_key_for_program(program);
        let mut norm_kw: Vec<String> = keywords.to_vec();
        norm_kw.sort();
        norm_kw.dedup();
        let mut norm_uav: Vec<(u32, String)> = uav_formats.to_vec();
        norm_uav.sort();

        let exact_key = (
            program_key.clone(),
            norm_kw.clone(),
            linear,
            norm_uav.clone(),
        );
        if let Some(hit) = self.exact.get(&exact_key) {
            return Some(hit.clone());
        }

        // Never cross-fallback an additive `ForwardAdd` or depth-only `ShadowCaster` pass to
        // `by_shader_name` (which mixes `ForwardBase` variants and would blend unattenuated base
        // lighting additively on top of every point/spot light).
        let disallow_cross_pass_fallback = program.light_mode.as_deref().is_some_and(|m| {
            m.eq_ignore_ascii_case("forwardadd") || m.eq_ignore_ascii_case("shadowcaster")
        });
        let candidates = match self.by_program.get(&program_key) {
            Some(c) => c,
            None if disallow_cross_pass_fallback => return None,
            None => self.by_shader_name.get(shader_name)?,
        };
        let best = pick_best_variant(candidates, &norm_kw, linear, &norm_uav)?;

        if self
            .warned_fallbacks
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .insert((program_key, norm_kw.clone(), linear))
        {
            tracing::warn!(
                "precompiled shader `{shader_name}`: variant (keywords=[{}], linear={linear}) not in bundle; falling back to (keywords=[{}], linear={})",
                norm_kw.join(" "),
                best.keywords.join(" "),
                best.linear,
            );
        }
        Some(best.compiled.clone())
    }

    /// Looks up a precompiled compute kernel variant, falling back to the nearest compatible
    /// keyword subset for `(file, kernel)` when the exact keyword set is absent. Matches both
    /// exact file paths and normalized `Assets/...` / `Packages/...` project-relative paths.
    pub fn lookup_compute(
        &self,
        file: &str,
        kernel: &str,
        keywords: &[String],
    ) -> Option<Arc<compute::CompiledKernel>> {
        let mut norm_kw: Vec<String> = keywords.to_vec();
        norm_kw.sort();
        norm_kw.dedup();
        let norm_file = normalize_compute_file_key(file);
        if let Some(hit) =
            self.compute_exact
                .get(&(norm_file.clone(), kernel.to_string(), norm_kw.clone()))
        {
            return Some(hit.clone());
        }
        let candidates = self
            .compute_by_kernel
            .get(&(norm_file, kernel.to_string()))?;
        let best = candidates
            .iter()
            .max_by_key(|c| keyword_match_score(&c.keywords, &norm_kw))?;
        Some(best.compiled.clone())
    }

    /// Returns the workgroup thread-group dimensions `[x, y, z]` of a precompiled compute kernel.
    pub fn compute_kernel_threads(
        &self,
        file: &str,
        kernel: &str,
        keywords: &[String],
    ) -> Option<[u32; 3]> {
        self.lookup_compute(file, kernel, keywords)
            .map(|k| k.workgroup_size)
    }

    /// Returns all known precompiled keywords for a compute shader file, or `None` if not in bundle.
    pub fn compute_keywords_for_file(&self, file: &str) -> Option<&[String]> {
        let norm = normalize_compute_file_key(file);
        self.compute_files.get(&norm).map(Vec::as_slice)
    }

    /// Returns a `ShaderDeclarations`-compatible JSON object for a precompiled compute shader file.
    pub fn compute_declarations_json(&self, file: &str) -> String {
        let Some(keywords) = self.compute_keywords_for_file(file) else {
            return serde_json::json!({
                "found": false,
                "keywords_known": false,
            })
            .to_string();
        };
        let kw_json: Vec<serde_json::Value> = keywords
            .iter()
            .map(|name| {
                serde_json::json!({
                    "name": name,
                    "local": false,
                    "dynamic": false,
                })
            })
            .collect();
        serde_json::json!({
            "found": true,
            "supported": true,
            "keywords_known": true,
            "keywords": kw_json,
        })
        .to_string()
    }

    /// Returns a `ShaderDeclarations`-compatible JSON object for a precompiled graphics shader by
    /// parsing its packed stripped ShaderLab (SubShader/Pass tags, names, GrabPass, LOD) and
    /// collecting all keywords present in its precompiled variants.
    pub fn shader_declarations_json(&self, name: &str) -> String {
        let Some(source) = self.shader_sources_by_name.get(name) else {
            return serde_json::json!({
                "found": false,
                "subshaders_known": false,
                "keywords_known": false,
            })
            .to_string();
        };
        let mut keywords: Vec<String> = Vec::new();
        if let Some(variants) = self.by_shader_name.get(name) {
            for v in variants {
                for kw in &v.keywords {
                    if !keywords.contains(kw) {
                        keywords.push(kw.clone());
                    }
                }
            }
            keywords.sort();
        }
        let kw_json: Vec<serde_json::Value> = keywords
            .iter()
            .map(|kw| {
                serde_json::json!({
                    "name": kw,
                    "local": false,
                    "dynamic": false,
                })
            })
            .collect();

        if let Some(parsed) = shaderlab::ShaderLab::parse(source) {
            let subshaders: Vec<serde_json::Value> = parsed
                .subshaders
                .iter()
                .map(|sub| {
                    let mut sub_tags: Vec<serde_json::Value> = sub
                        .tags
                        .iter()
                        .map(|(k, v)| serde_json::json!([k, v]))
                        .collect();
                    sub_tags.sort_by(|a, b| a[0].as_str().cmp(&b[0].as_str()));
                    let passes: Vec<serde_json::Value> = sub
                        .passes
                        .iter()
                        .map(|p| {
                            let mut ptags: Vec<serde_json::Value> = p
                                .own_tags
                                .iter()
                                .map(|(k, v)| serde_json::json!([k, v]))
                                .collect();
                            ptags.sort_by(|a, b| a[0].as_str().cmp(&b[0].as_str()));
                            let pass_name = (!p.name.is_empty()).then_some(p.name.as_str());
                            serde_json::json!({
                                "name": pass_name,
                                "tags": ptags,
                                "is_grab_pass": p.grab.is_some(),
                            })
                        })
                        .collect();
                    serde_json::json!({
                        "tags": sub_tags,
                        "lod": sub.lod,
                        "runs": !sub.unsupported,
                        "passes": passes,
                    })
                })
                .collect();
            let sub_count = subshaders.len();
            return serde_json::json!({
                "found": true,
                "supported": sub_count > 0 && parsed.subshaders.iter().any(|s| !s.unsupported),
                "subshaders_known": true,
                "serialized_subshaders_known": true,
                "serialized_subshader_count": sub_count,
                "subshaders": subshaders,
                "keywords_known": !kw_json.is_empty(),
                "keywords": kw_json,
            })
            .to_string();
        }

        serde_json::json!({
            "found": true,
            "supported": true,
            "subshaders_known": false,
            "keywords_known": !kw_json.is_empty(),
            "keywords": kw_json,
        })
        .to_string()
    }
}

/// Normalizes a `.compute` file path (whether absolute on-device or project-relative) to its
/// canonical lowercase Unity asset tail (`assets/...` or `packages/...`) for bundle lookup.
pub fn normalize_compute_file_key(file: &str) -> String {
    let slash = file.replace('\\', "/");
    let lower = slash.to_ascii_lowercase();
    for marker in ["/assets/", "/packages/"] {
        if let Some(idx) = lower.rfind(marker) {
            return lower[idx + 1..].to_string();
        }
    }
    lower
        .trim_start_matches("./")
        .trim_start_matches('/')
        .to_string()
}

/// Unrequested keywords that fundamentally alter lighting, lightmap sampling, shadows, or fog
/// and must not be preferred over default ForwardBase branch keywords (`DIRECTIONAL`,
/// `LIGHTPROBE_SH`) when falling back to an approximate precompiled variant.
fn is_incompatible_extra_keyword(kw: &str) -> bool {
    matches!(
        kw,
        "LIGHTMAP_ON"
            | "DYNAMICLIGHTMAP_ON"
            | "DIRLIGHTMAP_COMBINED"
            | "LIGHTMAP_SHADOW_MIXING"
            | "SHADOWS_SHADOWMASK"
            | "SHADOWS_SCREEN"
            | "SHADOWS_DEPTH"
            | "SHADOWS_CUBE"
            | "SHADOWS_SOFT"
            | "_MAIN_LIGHT_SHADOWS"
            | "_MAIN_LIGHT_SHADOWS_CASCADE"
            | "_MAIN_LIGHT_SHADOWS_SCREEN"
            | "_ADDITIONAL_LIGHT_SHADOWS"
            | "_SHADOWS_SOFT"
            | "FOG_LINEAR"
            | "FOG_EXP"
            | "FOG_EXP2"
            | "VERTEXLIGHT_ON"
            | "POINT"
            | "POINT_COOKIE"
            | "SPOT"
            | "DIRECTIONAL_COOKIE"
    )
}

/// Default `multi_compile_fwdbase` branch keywords that `ShaderCompiler` enables automatically
/// when no mutually exclusive branch (such as `LIGHTMAP_ON`) is requested.
fn is_default_forward_keyword(kw: &str) -> bool {
    matches!(kw, "DIRECTIONAL" | "LIGHTPROBE_SH")
}

fn keyword_match_score(candidate: &[String], requested: &[String]) -> (i32, i32, i32, i32) {
    let mut matched = 0i32;
    let mut extra = 0i32;
    let mut incompatible_extra = 0i32;
    let mut default_extra = 0i32;
    for k in candidate {
        if requested.binary_search(k).is_ok() {
            matched += 1;
        } else {
            extra += 1;
            if is_incompatible_extra_keyword(k) {
                incompatible_extra += 1;
            } else if is_default_forward_keyword(k) {
                default_extra += 1;
            }
        }
    }
    let is_subset = i32::from(extra == 0);
    let non_default_extra = extra - default_extra;
    // Prefer:
    // 1. Exact subset of requested keywords (no unrequested extras at all).
    // 2. Fewest semantically incompatible unrequested extras (never select LIGHTMAP_ON / SHADOWS
    //    / FOG when not requested).
    // 3. Most matched requested keywords, penalizing default ForwardBase keywords less than
    //    unrelated material features.
    // 4. Shortest candidate keyword list.
    (
        is_subset,
        -incompatible_extra,
        matched * 4 - non_default_extra * 8 - default_extra,
        -(candidate.len() as i32),
    )
}

fn pick_best_variant<'a>(
    candidates: &'a [IndexedVariant],
    requested_kw: &[String],
    linear: bool,
    uav_formats: &[(u32, String)],
) -> Option<&'a IndexedVariant> {
    candidates.iter().max_by_key(|c| {
        let uav_match = i32::from(c.uav_formats == uav_formats);
        let linear_match = i32::from(c.linear == linear);
        let kw_score = keyword_match_score(&c.keywords, requested_kw);
        (uav_match, linear_match, kw_score)
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn dummy_compiled(tag: &str, keywords: &[&str]) -> Compiled {
        Compiled {
            vertex: format!("// vs {tag}"),
            fragment: format!("// fs {tag}"),
            vertex_entry: "vs_main".to_string(),
            fragment_entry: "fs_main".to_string(),
            uniforms: Vec::new(),
            instanced_properties: Vec::new(),
            mesh_instance_stride: Some(0),
            mesh_instance_uniform_scaling: false,
            mesh_instance_max_count: None,
            uniform_size: 0,
            uniform_bindings: Vec::new(),
            textures: Vec::new(),
            texture_dims: Vec::new(),
            main_texture: false,
            keywords: keywords.iter().map(|s| (*s).to_string()).collect(),
            texture_slots: Vec::new(),
            texture_aliases: Vec::new(),
            blocks: Vec::new(),
            buffers: Vec::new(),
            storage_textures: Vec::new(),
            extra_vertex_inputs: false,
            vertex_inputs: true,
            framebuffer_fetch: 0,
            native_stages: None,
            native_fragment_outputs: 0,
            native_fragment_output_kinds: Vec::new(),
            fragment_without_depth: None,
        }
    }

    #[test]
    fn bundle_round_trip_and_fallback_selection() {
        let src = r#"Shader "Test/Simple" {
            Properties { _Color ("Color", Color) = (1,1,1,1) }
            SubShader {
                Tags { "RenderType"="Opaque" }
                Pass {
                    Tags { "LightMode"="ForwardBase" }
                    CGPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                    float4 frag() : SV_Target { return 1; }
                    ENDCG
                }
            }
        }"#;
        let stripped = strip_shaderlab_for_bundle(src);
        let orig = shaderlab::ShaderLab::parse_file(src, std::path::Path::new("Simple.shader"))
            .expect("orig parse");
        let parsed_stripped = shaderlab::ShaderLab::parse_file(
            &stripped,
            std::path::Path::new("precompiled/Simple.shader"),
        )
        .expect("stripped parse");
        assert_eq!(orig.passes.len(), parsed_stripped.passes.len());
        let orig_prog = orig.passes[0].program.as_ref().unwrap();
        let stripped_prog = parsed_stripped.passes[0].program.as_ref().unwrap();
        let raw_key = program_key(orig_prog.cg, &orig_prog.code);
        assert_eq!(
            extract_precompiled_key(&stripped_prog.code),
            Some(raw_key.as_str())
        );
        let expected_key = qualify_program_key(&raw_key, Some("ForwardBase"));

        let bundle = PrecompiledShaderBundle {
            device: "Metal".to_string(),
            unity_version: "6000.0.71f1".to_string(),
            shaders: vec![PackedShaderEntry {
                name: "Test/Simple".to_string(),
                guid: Some("abcd1234".to_string()),
                virtual_path: "precompiled/Simple.shader".to_string(),
                stripped_shaderlab: stripped,
            }],
            variants: vec![
                PrecompiledVariant {
                    shader_name: "Test/Simple".to_string(),
                    program_key: expected_key.clone(),
                    keywords: vec![],
                    linear: true,
                    uav_formats: vec![],
                    compiled: dummy_compiled("base_linear", &[]),
                },
                PrecompiledVariant {
                    shader_name: "Test/Simple".to_string(),
                    program_key: expected_key.clone(),
                    keywords: vec!["_NORMALMAP".to_string()],
                    linear: true,
                    uav_formats: vec![],
                    compiled: dummy_compiled("normal_linear", &["_NORMALMAP"]),
                },
                PrecompiledVariant {
                    shader_name: "Test/Simple".to_string(),
                    program_key: expected_key,
                    keywords: vec!["_EMISSION".to_string(), "_NORMALMAP".to_string()],
                    linear: true,
                    uav_formats: vec![],
                    compiled: dummy_compiled("both_linear", &["_EMISSION", "_NORMALMAP"]),
                },
            ],
            compute_kernels: vec![],
        };

        let bytes = bundle.encode().expect("encode");
        let decoded = PrecompiledShaderBundle::decode(&bytes).expect("decode");
        assert_eq!(bundle, decoded);

        let mut shader_idx =
            decoded.build_shader_index(Some(shaderlab::SelectionRules::Unity6000_0));
        let loaded = shader_idx
            .get("Test/Simple")
            .expect("loaded from in-memory index");
        assert_eq!(loaded.passes.len(), 1);
        let prog = Program {
            file: PathBuf::from("precompiled/Simple.shader"),
            source: loaded.passes[0].program.as_ref().unwrap().code.clone(),
            cg: loaded.passes[0].program.as_ref().unwrap().cg,
            light_mode: Some("ForwardBase".to_string()),
        };

        let index = PrecompiledShaderIndex::from_bundle(decoded);
        // Exact match:
        let hit = index
            .lookup_graphics("Test/Simple", &prog, &["_NORMALMAP".into()], true, &[])
            .unwrap();
        assert_eq!(hit.vertex, "// vs normal_linear");
        // Missing extra keyword falls back to maximal subset (_NORMALMAP), not unrelated (_EMISSION + _NORMALMAP):
        let fallback = index
            .lookup_graphics(
                "Test/Simple",
                &prog,
                &["_NORMALMAP".into(), "_FOG_EXP".into()],
                true,
                &[],
            )
            .unwrap();
        assert_eq!(fallback.vertex, "// vs normal_linear");
        // Missing unrelated keyword falls back to base variant ([]):
        let base_fb = index
            .lookup_graphics("Test/Simple", &prog, &["_UNKNOWN_KW".into()], true, &[])
            .unwrap();
        assert_eq!(base_fb.vertex, "// vs base_linear");
        // Gamma fallback to linear when only linear exists:
        let gamma_fb = index
            .lookup_graphics("Test/Simple", &prog, &[], false, &[])
            .unwrap();
        assert_eq!(gamma_fb.vertex, "// vs base_linear");

        // Control: a ForwardAdd pass sharing identical source text must NEVER fall back to
        // ForwardBase variants (which would blend full directional+ambient lighting additively).
        let add_prog = Program {
            light_mode: Some("ForwardAdd".to_string()),
            ..prog.clone()
        };
        assert_ne!(
            lookup_key_for_program(&prog),
            lookup_key_for_program(&add_prog)
        );
        assert!(
            index
                .lookup_graphics("Test/Simple", &add_prog, &["SPOT".into()], true, &[])
                .is_none(),
            "ForwardAdd pass must not cross-fallback to ForwardBase variants"
        );
    }

    #[test]
    fn strip_content_key_suffix_and_base_name_alias() {
        assert_eq!(
            strip_content_key_suffix("Shader Graphs/Example#0123456789abcdef"),
            Some("Shader Graphs/Example")
        );
        assert_eq!(
            strip_content_key_suffix("Shader Graphs/Example#ABCDEF0123456789"),
            Some("Shader Graphs/Example")
        );
        assert_eq!(
            strip_content_key_suffix("Shader Graphs/Example#short"),
            None
        );
        assert_eq!(
            strip_content_key_suffix("Shader Graphs/Example#0123456789abcdeg"),
            None
        );
        assert_eq!(strip_content_key_suffix("Shader Graphs/Example"), None);
        assert_eq!(strip_content_key_suffix("#0123456789abcdef"), None);

        let src = r#"Shader "Shader Graphs/Example#0123456789abcdef" {
            SubShader {
                Pass {
                    Tags { "LightMode"="UniversalForward" }
                    CGPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                    float4 frag() : SV_Target { return 1; }
                    ENDCG
                }
            }
        }"#;
        let stripped = strip_shaderlab_for_bundle(src);
        let parsed = shaderlab::ShaderLab::parse_file(src, std::path::Path::new("Example.shader"))
            .expect("parse");
        let key = program_key(
            parsed.passes[0].program.as_ref().unwrap().cg,
            &parsed.passes[0].program.as_ref().unwrap().code,
        );
        let bundle = PrecompiledShaderBundle {
            device: "Metal".to_string(),
            unity_version: "6000.0.71f1".to_string(),
            shaders: vec![PackedShaderEntry {
                name: "Shader Graphs/Example#0123456789abcdef".to_string(),
                guid: Some("deadbeef".to_string()),
                virtual_path: "precompiled/Example.shader".to_string(),
                stripped_shaderlab: stripped,
            }],
            variants: vec![PrecompiledVariant {
                shader_name: "Shader Graphs/Example#0123456789abcdef".to_string(),
                program_key: key,
                keywords: vec![],
                linear: true,
                uav_formats: vec![],
                compiled: dummy_compiled("aliased_base", &[]),
            }],
            compute_kernels: vec![],
        };

        let names = bundle.shader_names_with_aliases();
        assert!(names.contains(&"Shader Graphs/Example#0123456789abcdef".to_string()));
        assert!(names.contains(&"Shader Graphs/Example".to_string()));

        let mut shader_idx =
            bundle.build_shader_index(Some(shaderlab::SelectionRules::Unity6000_0));
        assert!(shader_idx.get("Shader Graphs/Example").is_some());
        let precompiled = PrecompiledShaderIndex::from_bundle(bundle);
        assert_eq!(
            precompiled.shader_guid("Shader Graphs/Example"),
            Some("deadbeef")
        );
    }

    #[test]
    fn forward_base_fallback_prefers_lightprobe_sh_over_lightmap_on() {
        let src = r#"Shader "Test/ForwardLit" {
            SubShader {
                Pass {
                    Tags { "LightMode"="ForwardBase" }
                    CGPROGRAM
                    #pragma vertex vert
                    #pragma fragment frag
                    float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                    float4 frag() : SV_Target { return 1; }
                    ENDCG
                }
            }
        }"#;
        let stripped = strip_shaderlab_for_bundle(src);
        let parsed =
            shaderlab::ShaderLab::parse_file(src, std::path::Path::new("ForwardLit.shader"))
                .expect("parse");
        let key = program_key(
            parsed.passes[0].program.as_ref().unwrap().cg,
            &parsed.passes[0].program.as_ref().unwrap().code,
        );
        // Place LIGHTMAP_ON AFTER LIGHTPROBE_SH (same insertion order as shader_precompile) so
        // any tie-breaker that falls through to the last element would erroneously pick LIGHTMAP_ON.
        let bundle = PrecompiledShaderBundle {
            device: "Vulkan".to_string(),
            unity_version: "6000.0.71f1".to_string(),
            shaders: vec![PackedShaderEntry {
                name: "Test/ForwardLit".to_string(),
                guid: None,
                virtual_path: "precompiled/ForwardLit.shader".to_string(),
                stripped_shaderlab: stripped,
            }],
            variants: vec![
                PrecompiledVariant {
                    shader_name: "Test/ForwardLit".to_string(),
                    program_key: key.clone(),
                    keywords: vec!["DIRECTIONAL".into(), "LIGHTPROBE_SH".into()],
                    linear: false,
                    uav_formats: vec![],
                    compiled: dummy_compiled("sh", &["DIRECTIONAL", "LIGHTPROBE_SH"]),
                },
                PrecompiledVariant {
                    shader_name: "Test/ForwardLit".to_string(),
                    program_key: key.clone(),
                    keywords: vec!["DIRECTIONAL".into(), "LIGHTMAP_ON".into()],
                    linear: false,
                    uav_formats: vec![],
                    compiled: dummy_compiled("lightmap", &["DIRECTIONAL", "LIGHTMAP_ON"]),
                },
                PrecompiledVariant {
                    shader_name: "Test/ForwardLit".to_string(),
                    program_key: key.clone(),
                    keywords: vec![
                        "DIRECTIONAL".into(),
                        "LIGHTPROBE_SH".into(),
                        "SHADOWS_SCREEN".into(),
                    ],
                    linear: false,
                    uav_formats: vec![],
                    compiled: dummy_compiled(
                        "sh_shadows",
                        &["DIRECTIONAL", "LIGHTPROBE_SH", "SHADOWS_SCREEN"],
                    ),
                },
                PrecompiledVariant {
                    shader_name: "Test/ForwardLit".to_string(),
                    program_key: key,
                    keywords: vec![
                        "DIRECTIONAL".into(),
                        "LIGHTMAP_ON".into(),
                        "SHADOWS_SCREEN".into(),
                    ],
                    linear: false,
                    uav_formats: vec![],
                    compiled: dummy_compiled(
                        "lightmap_shadows",
                        &["DIRECTIONAL", "LIGHTMAP_ON", "SHADOWS_SCREEN"],
                    ),
                },
            ],
            compute_kernels: vec![],
        };
        let mut shader_idx =
            bundle.build_shader_index(Some(shaderlab::SelectionRules::Unity6000_0));
        let loaded = shader_idx.get("Test/ForwardLit").expect("loaded");
        let prog = Program {
            file: PathBuf::from("precompiled/ForwardLit.shader"),
            source: loaded.passes[0].program.as_ref().unwrap().code.clone(),
            cg: loaded.passes[0].program.as_ref().unwrap().cg,
            light_mode: Some("ForwardBase".to_string()),
        };
        let index = PrecompiledShaderIndex::from_bundle(bundle);

        // Unshadowed non-lightmapped draw: must select LIGHTPROBE_SH, never LIGHTMAP_ON.
        let empty = index
            .lookup_graphics("Test/ForwardLit", &prog, &[], false, &[])
            .unwrap();
        assert_eq!(empty.vertex, "// vs sh");

        let dir_only = index
            .lookup_graphics(
                "Test/ForwardLit",
                &prog,
                &["DIRECTIONAL".into()],
                false,
                &[],
            )
            .unwrap();
        assert_eq!(dir_only.vertex, "// vs sh");

        // Shadowed non-lightmapped draw: must select LIGHTPROBE_SH + SHADOWS_SCREEN.
        let shadowed = index
            .lookup_graphics(
                "Test/ForwardLit",
                &prog,
                &["DIRECTIONAL".into(), "SHADOWS_SCREEN".into()],
                false,
                &[],
            )
            .unwrap();
        assert_eq!(shadowed.vertex, "// vs sh_shadows");

        // Control: explicitly requesting LIGHTMAP_ON still selects the lightmapped variant.
        let lm = index
            .lookup_graphics(
                "Test/ForwardLit",
                &prog,
                &["DIRECTIONAL".into(), "LIGHTMAP_ON".into()],
                false,
                &[],
            )
            .unwrap();
        assert_eq!(lm.vertex, "// vs lightmap");
    }
}
