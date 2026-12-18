//! What shaders declare (SubShaders and their tags, pass names and tags, keyword spaces), for the
//! managed `Shader`/`ComputeShader` metadata API, served directly by `unbound-runtime` with or
//! without a renderer.
//!
//! Answers are JSON. A shader (`{"name": ...}`):
//!
//! ```text
//! { "found": bool,             // a shader by the name exists
//!   "builtin": bool,           // answered from Unity's serialized built-in shader
//!   "subshaders_known": bool,  // `subshaders` is complete (own, then the Fallback chain's)
//!   "keywords_known": bool,    // `keywords` is the complete keyword space
//!   "transient": bool,         // something unknown may become known (an unreadable file):
//!                              // ask again later instead of keeping this answer
//!   "reason": string,          // why something is unknown (empty when everything is known)
//!   "subshaders": [{ "tags": [[name, value]], "passes": [{ "name", "tags": [[name, value]] }],
//!                    "lod": u32,          // its `LOD` (0: none)
//!                    "runs": bool|null    // whether the device runs it: false when it runs
//!                  }],                    //   none of its passes; null when not known (GLSL,
//!                                         //   `#include_with_pragmas` not read, stages not
//!                                         //   measured on the device)
//!   "keywords": [{ "name", "local", "dynamic" }] }
//! ```
//!
//! Built-in shaders answer from Unity's serialized shaders in the install's resources (their
//! keyword lists and tags are the engine's own data). Project shaders answer from their ShaderLab
//! source: tags as Unity stores them ([`canonical_tags`]) and the keywords their programs declare
//! ([`unbound_shaders::keywords`]). Both of those are rules of a release, so project shaders are
//! described only for a release the compatibility profile gives rules for
//! ([`unbound_compat::ShaderKeywordRules`]); otherwise they are reported unknown and the managed
//! side keeps its name-based behaviour.
//!
//! Constructing [`ShaderDeclarations`] reads nothing. The first question scans the project's
//! shader roots; the built-in resources are read when a built-in shader (or a fallback to one) is
//! asked about, Unity's built-in shader sources only when a program needs their includes or a
//! `UsePass` names one of their passes. A failure to get an input is reported as a transient
//! unknown (asked again later), never as an empty or partial answer. Managed known answers are
//! kept for the session. Authored shader, compute and include edits require a process restart,
//! since content hot reload is not implemented. Generated files use content-hashed paths; missing
//! shaders can appear later. Resource and source-discovery failures back off for 30s; resource
//! changes allow an earlier retry.
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::collections::{BTreeMap, HashMap, HashSet, VecDeque};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use unbound_assets::builtin_shaders::{DeclarationMap, Declarations as Builtin};
use unbound_compat::ShaderKeywordRules;
use unbound_shaders::keywords::{Declared, Space};
use unbound_shaders::precache::{DepRecorder, Deps, FileHashCache, KeyHasher};
use unbound_shaders::shaderlab::{
    PassInfo, PassProgram, Selection, SelectionRules, ShaderIndex, ShaderLab,
};

/// The error message returned when shader declarations have not been configured for the session.
pub const UNAVAILABLE: &str = "shader declarations are not available in this host";

/// Maps the compatibility profile's shader keyword rules to `unbound-shaders`'s ShaderLab
/// selection rules without coupling `unbound-shaders` to `unbound-compat`.
pub fn selection_rules(rules: Option<ShaderKeywordRules>) -> Option<SelectionRules> {
    rules.map(|r| match r {
        ShaderKeywordRules::Unity6000_0 => SelectionRules::Unity6000_0,
    })
}

/// The project's folder for importer-generated shaders (`ShaderUtil.CreateShaderAsset`) inside
/// Unbound's per-project directory (`unbound_project::unbound_dir`).
pub fn generated_shaders(project_root: &Path) -> PathBuf {
    unbound_shaders::shaderlab::generated_shaders_in(&unbound_project::unbound_dir(project_root))
}

/// How the project's shader programs are preprocessed and compiled (reads nothing).
pub fn shader_settings(
    project: &unbound_project::Project,
    target: &str,
    cg_includes: Option<PathBuf>,
    cache_dir: Option<PathBuf>,
) -> unbound_shaders::Settings {
    let v = project.version;
    let device = crate::graphics_device::get();
    unbound_shaders::Settings {
        includes: unbound_shaders::Includes {
            project: project.root.clone(),
            packages: project
                .packages
                .iter()
                .map(|p| (p.name.clone(), p.root.clone()))
                .collect(),
            cg_includes,
        },
        // `UNITY_VERSION`: the release's numbers written one after another (6000.0.71: 6000071).
        unity_version: format!("{}{}{}", v.major, v.minor, v.patch)
            .parse()
            .unwrap_or(0),
        cache_dir,
        platform_defines: project
            .settings
            .shader_defines(target, device)
            .into_iter()
            .map(String::from)
            .collect(),
        device,
        opengl_shading_language: device.drawn_by_opengl(unbound_compat::HostOs::current()),
    }
}

/// Bumped whenever the serialized declaration/pass cache schema or extraction logic changes.
pub const DECLARATIONS_CACHE_VERSION: u32 = 10;

/// Unity's built-in shader sources (`builtin_shaders-<release>.zip`): their includes and the
/// directories of their `.shader` files.
pub struct BuiltinSources {
    pub cg_includes: PathBuf,
    pub shader_roots: Vec<PathBuf>,
}

/// Finds (and, the first time, downloads) the built-in shader sources.
pub type FindBuiltinSources = dyn Fn() -> anyhow::Result<BuiltinSources> + Send + Sync;

/// Where the provider finds what it reads. Gathering these reads nothing.
pub struct Inputs {
    /// The project's Assets, its packages and its generated-shaders directory, scanned when
    /// first asked (a directory that does not exist is skipped, never created).
    pub project_roots: Vec<PathBuf>,
    /// How programs are preprocessed (the include directory is resolved when first needed;
    /// `cache_dir` shares the pre-preprocess pragma/compute disk cache when set).
    pub settings: unbound_shaders::Settings,
    /// The install's `Editor/Data/CGIncludes` (used when it has `UnityCG.cginc`).
    pub install_cg_includes: PathBuf,
    /// The install's `Editor/Data` (its built-in resources).
    pub unity_data: PathBuf,
    pub cache_root: PathBuf,
    /// Optional per-project directory for cached shader declarations and pass metadata (via
    /// `unbound_project::unbound_dir`; `None` disables the declaration/pass disk cache).
    pub declarations_cache_dir: Option<PathBuf>,
    /// The compatibility profile's rules for the project's release (None: not measured).
    pub rules: Option<ShaderKeywordRules>,
    /// The project's release, for messages.
    pub release: String,
    pub builtin_sources: Arc<FindBuiltinSources>,
}

/// Something not known, why, and whether asking again may help.
#[derive(Debug, Clone)]
struct Unknown {
    reason: String,
    transient: bool,
}

impl Unknown {
    fn fixed(reason: impl Into<String>) -> Unknown {
        Unknown {
            reason: reason.into(),
            transient: false,
        }
    }

    fn transient(reason: impl Into<String>) -> Unknown {
        Unknown {
            reason: reason.into(),
            transient: true,
        }
    }
}

/// A known empty choice list and opaque choices remain distinct in every provider reply.
/// `procedural_instancing` is whether the pass's program declares procedural instancing, and
/// `instancing` is whether the pass enables GPU instancing (`#pragma multi_compile_instancing` or
/// a surface shader without `noinstancing`; null: not known).
fn pass_json(
    name: &str,
    tags: &[(String, String)],
    choices: Result<Vec<Vec<String>>, Unknown>,
    procedural_instancing: Option<bool>,
    instancing: Option<bool>,
    is_grab_pass: bool,
    source_code: Option<&str>,
    stages: Option<u8>,
    stage_keywords: Option<Vec<(String, u8)>>,
) -> Value {
    let (sets, reason, transient) = match choices {
        Ok(sets) => (Some(sets), String::new(), false),
        Err(unknown) => (None, unknown.reason, unknown.transient),
    };
    let stage_kw_json = stage_keywords
        .map(|kws| Value::Array(kws.into_iter().map(|(k, mask)| json!([k, mask])).collect()));
    json!({"name": name, "tags": tags_json(tags), "keyword_sets": sets,
        "keyword_sets_reason": reason, "keyword_sets_transient": transient,
        "procedural_instancing": procedural_instancing, "instancing": instancing,
        "is_grab_pass": is_grab_pass, "source_code": source_code,
        "stages": stages, "stage_keywords": stage_kw_json})
}

/// Bitmask of declared `#pragma <stage>` entry points from preprocessed pragmas
/// (using `unbound_shaders::keywords::STAGE_*` bits).
fn stages_from_pragmas(pragmas: &[unbound_shaders::preprocess::Pragma]) -> u8 {
    use unbound_shaders::keywords::{
        STAGE_DOMAIN, STAGE_FRAGMENT, STAGE_GEOMETRY, STAGE_HULL, STAGE_RAYTRACING, STAGE_VERTEX,
    };
    let mut mask = 0u8;
    for p in pragmas {
        match p.words.first().map(String::as_str) {
            Some("vertex") => mask |= STAGE_VERTEX,
            Some("fragment") => mask |= STAGE_FRAGMENT,
            Some("geometry") => mask |= STAGE_GEOMETRY,
            Some("hull") => mask |= STAGE_HULL,
            Some("domain") => mask |= STAGE_DOMAIN,
            Some("raytracing") => mask |= STAGE_RAYTRACING,
            _ => {}
        }
    }
    mask
}

/// The keyword of a procedural instancing variant (`#pragma instancing_options procedural:...`).
const PROCEDURAL_INSTANCING_KEYWORD: &str = "PROCEDURAL_INSTANCING_ON";
/// The keyword of a GPU instancing variant (`#pragma multi_compile_instancing`).
const INSTANCING_KEYWORD: &str = "INSTANCING_ON";

/// Whether a program declares procedural instancing: `#pragma instancing_options` with a
/// `procedural:<function>` option, what particle instancing needs (the built-in particle
/// Standard shaders declare it). An `#include_with_pragmas` is not followed: unknown.
fn procedural_instancing(code: &str) -> Option<bool> {
    let mut found = false;
    for line in code.lines() {
        let Some(rest) = line.trim_start().strip_prefix('#') else {
            continue;
        };
        let mut words = rest.split_whitespace();
        match words.next() {
            Some("include_with_pragmas") => return None,
            Some("pragma") if words.next() == Some("instancing_options") => {
                found |= words.any(|w| w.starts_with("procedural:"));
            }
            _ => {}
        }
    }
    Some(found)
}

/// Blanks `//` line comments and `/* ... */` block comments with spaces while preserving newlines
/// and string literals (single pass, matching `ShaderLab.BlankComments`).
fn blank_comments(code: &str) -> String {
    let bytes = code.as_bytes();
    let mut out = String::with_capacity(code.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'"' {
            let start = i;
            i += 1;
            while i < bytes.len() {
                if bytes[i] == b'\\' && i + 1 < bytes.len() {
                    i += 1;
                    i += code[i..].chars().next().unwrap().len_utf8();
                } else if bytes[i] == b'"' {
                    i += 1;
                    break;
                } else {
                    i += code[i..].chars().next().unwrap().len_utf8();
                }
            }
            out.push_str(&code[start..i]);
        } else if bytes[i] == b'/' && i + 1 < bytes.len() && bytes[i + 1] == b'/' {
            while i < bytes.len() && bytes[i] != b'\n' && bytes[i] != b'\r' {
                out.push(' ');
                i += 1;
            }
        } else if bytes[i] == b'/' && i + 1 < bytes.len() && bytes[i + 1] == b'*' {
            out.push_str("  ");
            i += 2;
            while i < bytes.len() {
                if bytes[i] == b'*' && i + 1 < bytes.len() && bytes[i + 1] == b'/' {
                    out.push_str("  ");
                    i += 2;
                    break;
                }
                let ch = code[i..].chars().next().unwrap();
                if ch == '\n' || ch == '\r' {
                    out.push(ch);
                } else {
                    out.push(' ');
                }
                i += ch.len_utf8();
            }
        } else {
            let ch = code[i..].chars().next().unwrap();
            out.push(ch);
            i += ch.len_utf8();
        }
    }
    out
}

/// Whether a program declares GPU instancing (`#pragma multi_compile_instancing`, or a surface
/// shader without `noinstancing`, matching the Unity 6000.0.71f1 Editor,
/// tests/projects/materialeditorfields instancing.*). An `#include_with_pragmas` without a direct
/// instancing pragma leaves it unknown.
fn instancing(code: &str, surface: bool) -> Option<bool> {
    let stripped = blank_comments(code);
    let mut saw_include_with_pragmas = false;
    for line in stripped.lines() {
        let Some(rest) = line.trim_start().strip_prefix('#') else {
            continue;
        };
        let mut words = rest.split_whitespace();
        match words.next() {
            Some("include_with_pragmas") => saw_include_with_pragmas = true,
            Some("pragma") if words.next() == Some("multi_compile_instancing") => {
                return Some(true);
            }
            _ => {}
        }
    }
    if surface {
        if !surface_options_stripped(&stripped)
            .iter()
            .any(|o| o == "noinstancing")
        {
            return Some(true);
        }
        return if saw_include_with_pragmas {
            None
        } else {
            Some(false)
        };
    }
    if saw_include_with_pragmas {
        None
    } else {
        Some(false)
    }
}

/// The resource files' sizes and modification times when they were read: a change reads them
/// again (their cache entry is keyed by their bytes).
type Stamp = Vec<(u64, Option<std::time::SystemTime>)>;

fn stamp(files: &[PathBuf]) -> Option<Stamp> {
    files
        .iter()
        .map(|f| {
            let m = std::fs::metadata(f).ok()?;
            Some((m.len(), m.modified().ok()))
        })
        .collect()
}

const SOURCE_RETRY_DELAY: Duration = Duration::from_secs(30);

const DECL_BLOB_MAGIC: &[u8; 4] = b"UBSD";
const PASSES_BLOB_MAGIC: &[u8; 4] = b"UBSP";

#[derive(Debug, Clone)]
struct CachedShaderDeclaration {
    deps: Deps,
    project_lookups: Vec<(String, Option<PathBuf>)>,
    answer: String,
    reason: String,
}

#[derive(Serialize, Deserialize)]
struct CachedShaderDeclarationHeader<'a> {
    deps: std::borrow::Cow<'a, Deps>,
    project_lookups: std::borrow::Cow<'a, [(String, Option<PathBuf>)]>,
    reason: std::borrow::Cow<'a, str>,
}

#[derive(Debug, Clone)]
struct CachedShaderPasses {
    deps: Deps,
    lookups: Vec<(String, Option<PathBuf>)>,
    answer: String,
}

#[derive(Serialize, Deserialize)]
struct CachedShaderPassesHeader<'a> {
    deps: std::borrow::Cow<'a, Deps>,
    lookups: std::borrow::Cow<'a, [(String, Option<PathBuf>)]>,
}

fn write_framed_cache<H: Serialize>(
    path: &Path,
    magic: &[u8; 4],
    header: &H,
    answer: &str,
) -> bool {
    static NEXT_TEMP: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    if let Some(dir) = path.parent() {
        let _ = std::fs::create_dir_all(dir);
    }
    let Ok(header_bytes) = serde_json::to_vec(header) else {
        return false;
    };
    let Ok(header_len) = u32::try_from(header_bytes.len()) else {
        return false;
    };
    let mut buf = Vec::with_capacity(12 + header_bytes.len() + answer.len());
    buf.extend_from_slice(magic);
    buf.extend_from_slice(&DECLARATIONS_CACHE_VERSION.to_le_bytes());
    buf.extend_from_slice(&header_len.to_le_bytes());
    buf.extend_from_slice(&header_bytes);
    buf.extend_from_slice(answer.as_bytes());
    let seq = NEXT_TEMP.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let temp = path.with_extension(format!("{}.{}.tmp", std::process::id(), seq));
    if std::fs::write(&temp, &buf).is_err() || std::fs::rename(&temp, path).is_err() {
        let _ = std::fs::remove_file(&temp);
        return false;
    }
    true
}

fn read_framed_cache<H: for<'de> Deserialize<'de>>(
    path: &Path,
    magic: &[u8; 4],
) -> Option<(H, String)> {
    let bytes = std::fs::read(path).ok()?;
    if bytes.len() < 12 || &bytes[0..4] != magic {
        return None;
    }
    let version = u32::from_le_bytes(bytes[4..8].try_into().ok()?);
    if version != DECLARATIONS_CACHE_VERSION {
        return None;
    }
    let header_len = u32::from_le_bytes(bytes[8..12].try_into().ok()?) as usize;
    let body_start = 12usize.checked_add(header_len)?;
    if body_start > bytes.len() {
        return None;
    }
    let header: H = serde_json::from_slice(&bytes[12..body_start]).ok()?;
    let answer = String::from_utf8(bytes[body_start..].to_vec()).ok()?;
    Some((header, answer))
}

fn read_cached_declaration(path: &Path) -> Option<CachedShaderDeclaration> {
    let (header, answer): (CachedShaderDeclarationHeader<'static>, String) =
        read_framed_cache(path, DECL_BLOB_MAGIC)?;
    Some(CachedShaderDeclaration {
        deps: header.deps.into_owned(),
        project_lookups: header.project_lookups.into_owned(),
        answer,
        reason: header.reason.into_owned(),
    })
}

fn write_cached_declaration(path: &Path, entry: &CachedShaderDeclaration) -> bool {
    let header = CachedShaderDeclarationHeader {
        deps: std::borrow::Cow::Borrowed(&entry.deps),
        project_lookups: std::borrow::Cow::Borrowed(&entry.project_lookups),
        reason: std::borrow::Cow::Borrowed(&entry.reason),
    };
    write_framed_cache(path, DECL_BLOB_MAGIC, &header, &entry.answer)
}

fn read_cached_passes(path: &Path) -> Option<CachedShaderPasses> {
    let (header, answer): (CachedShaderPassesHeader<'static>, String) =
        read_framed_cache(path, PASSES_BLOB_MAGIC)?;
    Some(CachedShaderPasses {
        deps: header.deps.into_owned(),
        lookups: header.lookups.into_owned(),
        answer,
    })
}

fn write_cached_passes(path: &Path, entry: &CachedShaderPasses) -> bool {
    let header = CachedShaderPassesHeader {
        deps: std::borrow::Cow::Borrowed(&entry.deps),
        lookups: std::borrow::Cow::Borrowed(&entry.lookups),
    };
    write_framed_cache(path, PASSES_BLOB_MAGIC, &header, &entry.answer)
}

struct EvalTracker {
    deps: DepRecorder,
    project_lookups: BTreeMap<String, Option<PathBuf>>,
    cacheable: bool,
}

impl Default for EvalTracker {
    fn default() -> Self {
        Self {
            deps: DepRecorder::default(),
            project_lookups: BTreeMap::new(),
            cacheable: true,
        }
    }
}

impl EvalTracker {
    fn record_project_lookup(&mut self, name: String, path: Option<PathBuf>) {
        self.project_lookups.entry(name).or_insert(path);
    }

    fn record_file(&mut self, path: &Path, hashes: &mut FileHashCache) {
        if let Some((hash, stamp)) = hashes.hash_file_with_stamp(path) {
            self.deps
                .record_resolved_hash_with_stamp(path.to_path_buf(), hash, stamp);
        } else {
            self.cacheable = false;
        }
    }
}

fn hash_rules(h: &mut KeyHasher, rules: Option<ShaderKeywordRules>) {
    match rules {
        None => h.u8(0),
        Some(ShaderKeywordRules::Unity6000_0) => h.u8(1),
    }
}

fn declarations_cache_dir(inputs: &Inputs) -> Option<PathBuf> {
    let dir = inputs.declarations_cache_dir.as_ref()?;
    let identity = format!(
        "{}:{}",
        unbound_shaders::COMPILER,
        unbound_shaders::precache::BUILTIN_SHADERS_IDENTITY
    );
    Some(unbound_shaders::precache::keyed_dir(
        dir,
        DECLARATIONS_CACHE_VERSION,
        &identity,
    ))
}

fn shader_declaration_key(inputs: &Inputs, name: &str) -> String {
    let mut h = KeyHasher::new(b"shader-decl-v1");
    h.u32(DECLARATIONS_CACHE_VERSION);
    h.str(unbound_shaders::precache::BUILTIN_SHADERS_IDENTITY);
    h.str(name);
    h.str(&inputs.release);
    hash_rules(&mut h, inputs.rules);
    h.str(crate::graphics_device::get().name());
    h.settings(&inputs.settings);
    h.path(&inputs.install_cg_includes);
    h.path(&inputs.unity_data);
    h.path(&inputs.cache_root);
    h.u32(inputs.project_roots.len() as u32);
    for root in &inputs.project_roots {
        h.path(root);
    }
    h.finish_hex()
}

fn shader_passes_key(inputs: &Inputs, shader: &str, pipeline: &str) -> String {
    let mut h = KeyHasher::new(b"shader-passes-v2");
    h.u32(DECLARATIONS_CACHE_VERSION);
    h.str(unbound_shaders::precache::BUILTIN_SHADERS_IDENTITY);
    h.str(shader);
    h.str(pipeline);
    h.str(&inputs.release);
    hash_rules(&mut h, inputs.rules);
    h.str(crate::graphics_device::get().name());
    h.path(&inputs.unity_data);
    h.path(&inputs.cache_root);
    h.u32(inputs.project_roots.len() as u32);
    for root in &inputs.project_roots {
        h.path(root);
    }
    h.finish_hex()
}

fn answer_has_transient_pass(answer: &Value) -> bool {
    for field in ["subshaders", "serialized_subshaders"] {
        let Some(subs) = answer[field].as_array() else {
            continue;
        };
        for sub in subs {
            let Some(passes) = sub["passes"].as_array() else {
                continue;
            };
            if passes
                .iter()
                .any(|p| p["keyword_sets_transient"].as_bool() == Some(true))
            {
                return true;
            }
        }
    }
    false
}

#[derive(Default)]
struct State {
    project: Option<ShaderIndex>,
    builtin: Option<(Arc<DeclarationMap>, Stamp)>,
    sources_paths: Option<(PathBuf, Vec<PathBuf>)>,
    sources_index: Option<ShaderIndex>,
    passes_resolver: Option<unbound_shaders::materials::Resolver>,
    // Input failures are transient, but repeated metadata reads must not repeat large reads or downloads.
    builtin_failed: Option<(Option<Stamp>, Instant, Unknown)>,
    sources_failed: Option<(Instant, Unknown)>,
    compiler: Option<unbound_shaders::ShaderCompiler>,
    file_hashes: FileHashCache,
    declarations_cache_dir: Option<Option<PathBuf>>,
    shader_decl_mem: HashMap<String, CachedShaderDeclaration>,
    shader_passes_mem: HashMap<(String, String), CachedShaderPasses>,
    kernel_threads_mem: HashMap<(PathBuf, String, Vec<String>), ([u32; 3], Deps)>,
    /// Conditions already warned about.
    warned: HashSet<String>,
}

/// Resolves shader and compute shader declarations, passes, compiler messages, and kernel thread
/// sizes directly inside `unbound-runtime` without global callback indirection.
pub struct ShaderDeclarations {
    inputs: Inputs,
    state: Mutex<State>,
}

impl ShaderDeclarations {
    /// Reads nothing: see the module documentation.
    pub fn new(inputs: Inputs) -> ShaderDeclarations {
        ShaderDeclarations {
            inputs,
            state: Mutex::new(State::default()),
        }
    }

    /// Drops project shader/include indices and in-memory declaration, pass, and compiler caches
    /// so newly imported, replaced, or deleted `.shader`/`.cginc`/`.hlsl`/`.compute` files take
    /// effect immediately on the next query without restarting the process.
    pub fn invalidate(&self) {
        let mut state = self
            .state
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner);
        state.project = None;
        state.passes_resolver = None;
        if let Some(compiler) = state.compiler.as_mut() {
            compiler.clear_caches();
        }
        state.file_hashes.clear();
        state.shader_decl_mem.clear();
        state.shader_passes_mem.clear();
        state.kernel_threads_mem.clear();
        state.warned.clear();
    }

    /// Creates lazy shader declaration inputs for `project` and build `target` without reading,
    /// downloading, or creating files.
    pub fn for_project(project: &unbound_project::Project, target: &str) -> ShaderDeclarations {
        let mut project_roots = vec![project.assets.clone()];
        project_roots.extend(project.packages.iter().map(|p| p.root.clone()));
        // Scanned only; the renderer's setup creates it.
        project_roots.push(generated_shaders(&project.root));
        let install = project.install.clone();
        let version_txt = project.root.join("ProjectSettings/ProjectVersion.txt");
        let inputs = Inputs {
            project_roots,
            settings: shader_settings(
                project,
                target,
                None,
                Some(unbound_project::cache_root().join("shaders")),
            ),
            install_cg_includes: project.install.data.join("CGIncludes"),
            unity_data: project.install.data.clone(),
            cache_root: unbound_project::cache_root(),
            declarations_cache_dir: Some(project.unbound_dir().join("shader-declarations")),
            rules: project.profile.shader_keyword_rules(),
            release: project.version.to_string(),
            builtin_sources: Arc::new(move || {
                let txt = std::fs::read_to_string(&version_txt).ok();
                let builtin = unbound_project::builtin_shaders::BuiltinShaders::find(
                    &install,
                    txt.as_deref(),
                )?;
                Ok(BuiltinSources {
                    cg_includes: builtin.cg_includes(),
                    shader_roots: builtin.shader_roots(),
                })
            }),
        };
        ShaderDeclarations::new(inputs)
    }

    #[cfg(test)]
    fn preprocess_runs(&self) -> usize {
        self.state
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .compiler
            .as_ref()
            .map_or(0, |c| c.preprocess_runs())
    }

    /// A shader by name (see the module documentation).
    pub fn shader(&self, name: &str) -> String {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.describe_cached(&self.inputs, name)
    }

    /// A compute shader file's keywords (see the module documentation).
    pub fn compute(&self, file: &str) -> String {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        let answer = match state.compute_keywords(&self.inputs, file) {
            Ok(keywords) => json!({
                "found": true, "keywords_known": true, "transient": false, "reason": "",
                "keywords": keywords_json(&keywords),
            }),
            Err(u) => json!({
                "found": true, "keywords_known": false, "transient": u.transient,
                "reason": format!("compute shader {file}: {}", u.reason), "keywords": [],
            }),
        };
        state.warn(&answer);
        answer.to_string()
    }

    /// All known project and built-in shader names as a JSON array of strings.
    pub fn all_shaders(&self) -> String {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        let mut names = std::collections::BTreeSet::<String>::new();
        for name in state.project(&self.inputs).names() {
            names.insert(name);
        }
        match state.builtin(&self.inputs) {
            Ok(map) => {
                for name in map.keys() {
                    names.insert(name.clone());
                }
            }
            Err(u) => {
                let msg = format!("shader list: built-in shaders unavailable: {}", u.reason);
                if state.warned.insert(msg.clone()) {
                    tracing::warn!("{msg}");
                }
            }
        }
        serde_json::to_string(&names.into_iter().collect::<Vec<_>>())
            .unwrap_or_else(|_| "[]".into())
    }

    /// Compiler messages (errors and warnings) for a `.shader` asset file as a JSON array.
    pub fn shader_messages(&self, file: &str) -> String {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.shader_messages(&self.inputs, file).to_string()
    }

    /// Compiler messages (errors and warnings) for a `.compute` asset file as a JSON array.
    pub fn compute_messages(&self, file: &str) -> String {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.compute_messages(&self.inputs, file).to_string()
    }

    /// A shader's passes under `pipeline` (same JSON schema as `RenderBackend::shader_passes`).
    pub fn shader_passes(&self, shader: &str, pipeline: &str) -> String {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.shader_passes_cached(&self.inputs, shader, pipeline)
    }

    /// A compute kernel's thread group size `(x, y, z)`. Returning `None` falls back to the
    /// active render backend.
    pub fn compute_kernel_threads(
        &self,
        file: &str,
        kernel: &str,
        keywords: &[String],
    ) -> Option<Result<[u32; 3], String>> {
        let mut state = self.state.lock().unwrap_or_else(|e| e.into_inner());
        state.compute_kernel_threads(&self.inputs, file, kernel, keywords)
    }

    /// `shader-declarations`: `{"name": ...}`.
    pub(crate) fn shader_request(&self, request: &str) -> anyhow::Result<String> {
        #[derive(serde::Deserialize)]
        struct Request {
            name: String,
        }
        let r: Request = serde_json::from_str(request)?;
        Ok(self.shader(&r.name))
    }

    /// `compute-declarations`: `{"file": ...}`.
    pub(crate) fn compute_request(&self, request: &str) -> anyhow::Result<String> {
        #[derive(serde::Deserialize)]
        struct Request {
            file: String,
        }
        let r: Request = serde_json::from_str(request)?;
        Ok(self.compute(&r.file))
    }

    /// `shader-messages`: `{"file": ...}`.
    pub(crate) fn shader_messages_request(&self, request: &str) -> anyhow::Result<String> {
        #[derive(serde::Deserialize)]
        struct Request {
            file: String,
        }
        let r: Request = serde_json::from_str(request)?;
        Ok(self.shader_messages(&r.file))
    }

    /// `compute-messages`: `{"file": ...}`.
    pub(crate) fn compute_messages_request(&self, request: &str) -> anyhow::Result<String> {
        #[derive(serde::Deserialize)]
        struct Request {
            file: String,
        }
        let r: Request = serde_json::from_str(request)?;
        Ok(self.compute_messages(&r.file))
    }
}

pub use unbound_shaders::shader_tags::{canonical_tags, canonical_tags_for_rules};

fn one_tag(name: &str, value: &str) -> Vec<(String, String)> {
    let (k, v) = (name.to_string(), value.to_string());
    canonical_tags([(&k, &v)].into_iter())
}

fn tags_json(tags: &[(String, String)]) -> Value {
    Value::Array(tags.iter().map(|(k, v)| json!([k, v])).collect())
}

fn keywords_json(keywords: &[Declared]) -> Value {
    serde_json::to_value(keywords).unwrap_or(Value::Array(Vec::new()))
}

fn active_shader_compiler_platform() -> i32 {
    match crate::graphics_device::get() {
        unbound_compat::GraphicsDevice::Metal => 14,
        unbound_compat::GraphicsDevice::OpenGLCore => 15,
        unbound_compat::GraphicsDevice::Vulkan => 18,
    }
}

/// A built-in shader's SubShaders as Unity serialized them, its `UsePass` passes resolved by the
/// reader. One that names no pass in the resources makes them unknown, as an unresolved
/// `UsePass` of a project shader does (not a pass without tags).
fn builtin_subshaders(builtin: &Builtin) -> Result<Vec<Value>, Unknown> {
    if let Some(p) = builtin
        .subshaders
        .iter()
        .flat_map(|s| s.passes.iter())
        .find(|p| !p.use_pass.is_empty())
    {
        return Err(Unknown::fixed(format!(
            "its UsePass \"{}\" names no pass",
            p.use_pass
        )));
    }
    // The serialized form names the shader's keywords, not each pass's pragmas: a shader whose
    // keyword space has the procedural/GPU instancing keyword is taken to declare it in every pass.
    let procedural = builtin
        .keywords
        .iter()
        .any(|k| k.name == PROCEDURAL_INSTANCING_KEYWORD);
    let has_instancing = builtin
        .keywords
        .iter()
        .any(|k| k.name == INSTANCING_KEYWORD);
    Ok(builtin
        .subshaders
        .iter()
        .map(|sub| {
            json!({
                "tags": tags_json(&sub.tags),
                "passes": sub.passes.iter().map(|p| pass_json(&p.name, &p.tags,
                    Err(Unknown::fixed("serialized built-in variant choices are not read")), Some(procedural), Some(has_instancing),
                    p.is_grab_pass, None, if p.is_grab_pass { Some(0) } else { None }, None)).collect::<Vec<_>>(),
                "lod": sub.lod,
                // The serialized form does not say which devices a SubShader runs on; a built-in
                // SubShader is taken as one the device runs, as the renderer does.
                "runs": true,
            })
        })
        .collect())
}

/// Whether a program takes pragmas from a file (`#include_with_pragmas`), which may limit the
/// devices the program runs on ([`State::included_limits`] reads them).
fn unread_pragmas(code: &str) -> bool {
    code.lines().any(|line| {
        line.trim_start()
            .strip_prefix('#')
            .map(str::trim_start)
            .and_then(|rest| rest.strip_prefix("include_with_pragmas"))
            .is_some_and(|r| r.starts_with(char::is_whitespace))
    })
}

/// Non-isolated `LightMode` values (built-in render-path tags plus `SRPDefaultUnlit` and
/// `GrabPass`) where excluding a pass in Unity 6000.0.71f1 can reject the whole SubShader,
/// drop sibling passes of the same path, or is not measured as an isolated SRP pass drop.
const NON_ISOLATED_LIGHT_MODES: [&str; 14] = [
    "Always",
    "Vertex",
    "VertexLM",
    "VertexLMRGBM",
    "ForwardBase",
    "ForwardAdd",
    "PrepassBase",
    "PrepassFinal",
    "ShadowCaster",
    "MotionVectors",
    "Deferred",
    "Meta",
    "SRPDefaultUnlit",
    "GrabPass",
];

/// Whether a renderer-excluded pass in a mixed SubShader declares its own explicit custom/SRP
/// `LightMode` tag (for example `UniversalGBuffer`, `ProbeExtra`, `LM0`), so Unity 6000.0.71f1
/// drops only that pass from the runtime SubShader while keeping all declared passes in
/// serialized pass-index order (tests/projects/graphicsrest `mixed.*`/`mixedSub.*`,
/// tests/projects/graphicsgaps `select.restricted.SelY`).
fn dropped_pass_is_isolated_srp(pass: &PassInfo) -> bool {
    if pass.grab.is_some()
        || pass.use_pass.is_some()
        || pass.program.as_ref().is_some_and(|p| p.surface)
    {
        return false;
    }
    let Some(mode) = pass
        .own_tags
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case("LightMode"))
        .map(|(_, v)| v.as_str())
    else {
        return false;
    };
    !mode.is_empty()
        && !NON_ISOLATED_LIGHT_MODES
            .iter()
            .any(|builtin| mode.eq_ignore_ascii_case(builtin))
}

/// An answer for a shader, its parts known or not.
struct Description {
    found: bool,
    builtin: bool,
    supported: bool,
    serialized_subshader_count: Option<usize>,
    serialized_subshaders: Option<Result<Vec<Value>, Unknown>>,
    subshaders: Result<Vec<Value>, Unknown>,
    keywords: Result<Vec<Declared>, Unknown>,
}

impl Description {
    fn not_found(why: Option<Unknown>) -> Description {
        let why = why.unwrap_or_else(|| Unknown::fixed("no shader by this name"));
        Description {
            found: false,
            builtin: false,
            supported: true,
            serialized_subshader_count: None,
            serialized_subshaders: None,
            subshaders: Err(why.clone()),
            keywords: Err(why),
        }
    }

    fn to_json(&self, name: &str) -> Value {
        let mut reasons = Vec::new();
        let mut transient = false;
        let ser_err = self
            .serialized_subshaders
            .as_ref()
            .and_then(|r| r.as_ref().err());
        for part in [
            self.subshaders.as_ref().err(),
            self.keywords.as_ref().err(),
            ser_err,
        ]
        .into_iter()
        .flatten()
        {
            transient |= part.transient;
            if !reasons.contains(&part.reason) {
                reasons.push(part.reason.clone());
            }
        }
        let reason = if reasons.is_empty() || !self.found && !transient {
            String::new()
        } else {
            format!("shader `{name}`: {}", reasons.join("; "))
        };
        let (serialized_known, serialized_val) = match &self.serialized_subshaders {
            Some(Ok(list)) => (true, Value::Array(list.clone())),
            Some(Err(_)) => (false, Value::Null),
            None => (self.subshaders.is_ok(), Value::Null),
        };
        json!({
            "found": self.found,
            "builtin": self.builtin,
            "supported": self.supported,
            "serialized_subshader_count": self.serialized_subshader_count,
            "serialized_subshaders_known": serialized_known,
            "serialized_subshaders": serialized_val,
            "subshaders_known": self.subshaders.is_ok(),
            "keywords_known": self.keywords.is_ok(),
            "transient": transient,
            "reason": reason,
            "subshaders": self.subshaders.as_ref().map(|s| Value::Array(s.clone())).unwrap_or(json!([])),
            "keywords": self.keywords.as_ref().map(|k| keywords_json(k)).unwrap_or(json!([])),
        })
    }
}

impl State {
    /// Warns once per condition an answer reports.
    fn warn(&mut self, answer: &Value) {
        self.warn_reason(answer["reason"].as_str().unwrap_or(""));
    }

    fn warn_reason(&mut self, reason: &str) {
        if !reason.is_empty() && self.warned.insert(reason.to_string()) {
            tracing::warn!("{reason}");
        }
    }

    fn project(&mut self, inputs: &Inputs) -> &mut ShaderIndex {
        self.project.get_or_insert_with(|| {
            ShaderIndex::scan_with(
                &inputs.project_roots,
                selection_rules(inputs.rules),
                Some(unbound_project::is_unbound_dir),
            )
        })
    }

    fn project_get_tracked(
        &mut self,
        inputs: &Inputs,
        name: &str,
        tracker: &mut EvalTracker,
    ) -> Option<ShaderLab> {
        let mut expanded_donors = HashMap::new();
        self.project_get_tracked_at(inputs, name, tracker, 0, &mut expanded_donors)
    }

    fn project_get_tracked_at(
        &mut self,
        inputs: &Inputs,
        name: &str,
        tracker: &mut EvalTracker,
        use_pass_depth: u32,
        expanded_donors: &mut HashMap<String, u32>,
    ) -> Option<ShaderLab> {
        let lab = self.project(inputs).get(name).cloned();
        let path = lab.as_ref().map(|l| l.path.clone());
        tracker.record_project_lookup(name.to_string(), path.clone());
        if let Some(p) = path {
            tracker.record_file(&p, &mut self.file_hashes);
        }
        // `ShaderIndex::get` runs `filter_use_pass_siblings` on mixed SubShaders (moving matching
        // `UsePass` entries into `sub.dropped`) and resolves chained `UsePass` donors across all
        // SubShaders (including non-mixed intermediates and self-`UsePass`) up to depth 5. Track
        // those donor shaders here so an early fixed error on another pass cannot leave a donor
        // unrecorded in `deps` / `project_lookups`.
        if use_pass_depth < 5
            && let Some(ref parsed) = lab
        {
            for sub in &parsed.subshaders {
                if use_pass_depth == 0 && sub.dropped.is_empty() {
                    continue;
                }
                for pass in sub.dropped.iter().chain(sub.declared.iter()) {
                    if let Some(target) = &pass.use_pass
                        && let Some((donor, _)) = target.rsplit_once('/')
                    {
                        let next_depth = use_pass_depth + 1;
                        let should_visit = match expanded_donors.get(donor) {
                            Some(&prev_depth) => next_depth < prev_depth,
                            None => true,
                        };
                        if should_visit {
                            expanded_donors.insert(donor.to_string(), next_depth);
                            let _ = self.project_get_tracked_at(
                                inputs,
                                donor,
                                tracker,
                                next_depth,
                                expanded_donors,
                            );
                        }
                    }
                }
            }
        }
        lab
    }

    fn builtin_tracked(
        &mut self,
        inputs: &Inputs,
        tracker: &mut EvalTracker,
    ) -> Result<Arc<DeclarationMap>, Unknown> {
        let map = match self.builtin(inputs) {
            Ok(map) => map,
            Err(u) => {
                tracker.cacheable = false;
                return Err(u);
            }
        };
        for file in unbound_assets::builtin_shaders::declaration_sources(&inputs.unity_data) {
            tracker.record_file(&file, &mut self.file_hashes);
        }
        Ok(map)
    }

    fn pragma_lines_tracked(
        &mut self,
        inputs: &Inputs,
        program: &unbound_shaders::Program,
        tracker: &mut EvalTracker,
    ) -> Result<Vec<unbound_shaders::preprocess::Pragma>, Result<Unknown, anyhow::Error>> {
        let install_cg = inputs.install_cg_includes.join("UnityCG.cginc");
        if install_cg.is_file() {
            tracker.record_file(&install_cg, &mut self.file_hashes);
        } else {
            tracker.deps.record_absent(install_cg);
        }
        let compiler = match self.compiler_mut(inputs) {
            Ok(c) => c,
            Err(u) => {
                tracker.cacheable = false;
                return Err(Ok(u));
            }
        };
        match compiler.pragma_lines_with_deps(program) {
            Ok((pragmas, deps)) => {
                tracker.deps.merge(&deps);
                Ok(pragmas)
            }
            Err(e) => {
                tracker.cacheable = false;
                Err(Err(e))
            }
        }
    }

    fn surface_deferred_lighting_tracked(
        &mut self,
        inputs: &Inputs,
        program: &unbound_shaders::shaderlab::PassProgram,
        tracker: &mut EvalTracker,
    ) -> bool {
        let Some(model) = surface_model(&program.code) else {
            return true;
        };
        if unbound_shaders::keywords::is_builtin_deferred_lighting_model(&model) {
            return true;
        }
        let p = unbound_shaders::Program {
            file: program.file.clone(),
            source: program.code.clone(),
            cg: program.cg,
            light_mode: None,
        };
        let Ok(compiler) = self.compiler_mut(inputs) else {
            tracker.cacheable = false;
            return unbound_shaders::keywords::source_has_deferred_lighting(&program.code, &model);
        };
        match compiler.surface_has_deferred_lighting_with_deps(&p, &model) {
            Ok((has, deps)) => {
                tracker.deps.merge(&deps);
                has
            }
            Err(_) => {
                tracker.cacheable = false;
                unbound_shaders::keywords::source_has_deferred_lighting(&program.code, &model)
            }
        }
    }

    /// The built-in shaders' declarations, read again when the resource files changed.
    fn builtin(&mut self, inputs: &Inputs) -> Result<Arc<DeclarationMap>, Unknown> {
        let files = unbound_assets::builtin_shaders::declaration_sources(&inputs.unity_data);
        let now = stamp(&files);
        if let (Some((map, seen)), Some(now)) = (&self.builtin, &now)
            && seen == now
        {
            return Ok(map.clone());
        }
        if let Some((seen, when, why)) = &self.builtin_failed
            && seen == &now
            && when.elapsed() < SOURCE_RETRY_DELAY
        {
            return Err(why.clone());
        }
        self.builtin = None;
        self.builtin_failed = None;
        let map = match unbound_assets::builtin_shaders::declarations(
            &inputs.unity_data,
            &inputs.cache_root,
        ) {
            Ok(map) => map,
            Err(e) => {
                let why =
                    Unknown::transient(format!("Unity's built-in shaders cannot be read: {e:#}"));
                self.builtin_failed = Some((now, Instant::now(), why.clone()));
                return Err(why);
            }
        };
        let map = Arc::new(map);
        if let Some(now) = now {
            self.builtin = Some((map.clone(), now));
        }
        Ok(map)
    }

    /// Failed source discovery retries at most once in 30 seconds across all shader questions.
    fn sources(&mut self, inputs: &Inputs) -> Result<&(PathBuf, Vec<PathBuf>), Unknown> {
        self.sources_at(inputs, Instant::now())
    }

    fn sources_at(
        &mut self,
        inputs: &Inputs,
        now: Instant,
    ) -> Result<&(PathBuf, Vec<PathBuf>), Unknown> {
        if self.sources_paths.is_none() {
            if let Some((when, why)) = &self.sources_failed
                && now.duration_since(*when) < SOURCE_RETRY_DELAY
            {
                return Err(why.clone());
            }
            let found = match (inputs.builtin_sources)() {
                Ok(found) => found,
                Err(e) => {
                    let why = Unknown::transient(format!(
                        "Unity's built-in shader sources are not available: {e:#}"
                    ));
                    self.sources_failed = Some((now, why.clone()));
                    return Err(why);
                }
            };
            self.sources_failed = None;
            self.sources_paths = Some((found.cg_includes, found.shader_roots));
        }
        Ok(self.sources_paths.as_ref().unwrap())
    }

    fn sources_index(&mut self, inputs: &Inputs) -> Result<&mut ShaderIndex, Unknown> {
        if self.sources_index.is_none() {
            let roots = self.sources(inputs)?.1.clone();
            self.sources_index = Some(ShaderIndex::scan_for(&roots, selection_rules(inputs.rules)));
        }
        Ok(self.sources_index.as_mut().unwrap())
    }

    /// The preprocessor, its includes resolved when first needed.
    fn compiler(&mut self, inputs: &Inputs) -> Result<&unbound_shaders::ShaderCompiler, Unknown> {
        if self.compiler.is_none() {
            let cg = if inputs.install_cg_includes.join("UnityCG.cginc").is_file() {
                inputs.install_cg_includes.clone()
            } else {
                self.sources(inputs)
                    .map_err(|u| {
                        Unknown::transient(format!(
                            "its programs' includes are not available ({})",
                            u.reason
                        ))
                    })?
                    .0
                    .clone()
            };
            let mut settings = inputs.settings.clone();
            settings.includes.cg_includes = Some(cg);
            let compiler = unbound_shaders::ShaderCompiler::new(settings).map_err(|e| {
                Unknown::transient(format!("shader programs cannot be read: {e:#}"))
            })?;
            self.compiler = Some(compiler);
        }
        Ok(self.compiler.as_ref().unwrap())
    }

    fn compiler_mut(
        &mut self,
        inputs: &Inputs,
    ) -> Result<&mut unbound_shaders::ShaderCompiler, Unknown> {
        let _ = self.compiler(inputs)?;
        Ok(self.compiler.as_mut().unwrap())
    }

    /// Compiler messages for a `.shader` file: ShaderLab syntax errors (platform -1, empty file)
    /// followed by per-pass preprocessor/HLSL warnings and errors on the active graphics device's
    /// shader compiler platform.
    fn shader_messages(&mut self, inputs: &Inputs, file: &str) -> Value {
        let path = Path::new(file);
        let Ok(source) = std::fs::read_to_string(path) else {
            return Value::Array(Vec::new());
        };
        let syntax = ShaderLab::syntax_errors(&source);
        if !syntax.is_empty() {
            let msgs: Vec<Value> = syntax
                .into_iter()
                .map(|(line, message)| {
                    json!({
                        "message": message,
                        "messageDetails": "",
                        "file": "",
                        "line": line as i32,
                        "platform": -1,
                        "severity": 0,
                    })
                })
                .collect();
            return Value::Array(msgs);
        }
        let Some(lab) = ShaderLab::parse_file(&source, path) else {
            return Value::Array(Vec::new());
        };
        let Ok(compiler) = self.compiler_mut(inputs) else {
            return Value::Array(Vec::new());
        };
        let platform = active_shader_compiler_platform();
        let file_label = path
            .file_name()
            .map(|n| n.to_string_lossy().into_owned())
            .unwrap_or_default();
        let mut msgs = Vec::new();
        for sub in &lab.subshaders {
            for pass in &sub.declared {
                let Some(prog) = &pass.program else {
                    continue;
                };
                if prog.surface {
                    continue;
                }
                let program = unbound_shaders::Program {
                    file: prog.file.clone(),
                    source: prog.code.clone(),
                    cg: prog.cg,
                    light_mode: pass.states.tags.get("LightMode").cloned(),
                };
                for diag in compiler.check_program(&program, true) {
                    let body_line = diag.line.saturating_sub(prog.include_lines).max(1);
                    let file_line = prog.start_line.saturating_add(body_line.saturating_sub(1));
                    msgs.push(json!({
                        "message": diag.message,
                        "messageDetails": diag.details,
                        "file": file_label,
                        "line": file_line as i32,
                        "platform": platform,
                        "severity": if diag.is_warning { 1 } else { 0 },
                    }));
                }
            }
        }
        Value::Array(msgs)
    }

    /// Compiler messages for a `.compute` file on the active graphics device's compiler platform.
    fn compute_messages(&mut self, inputs: &Inputs, file: &str) -> Value {
        let path = Path::new(file);
        let Ok(source) = std::fs::read_to_string(path) else {
            return Value::Array(Vec::new());
        };
        let Ok(compiler) = self.compiler_mut(inputs) else {
            return Value::Array(Vec::new());
        };
        let platform = active_shader_compiler_platform();
        let file_label = path
            .file_name()
            .map(|n| n.to_string_lossy().into_owned())
            .unwrap_or_default();
        let program = unbound_shaders::compute::ComputeProgram {
            file: path.to_path_buf(),
            source,
        };
        let msgs: Vec<Value> = compiler
            .check_compute(&program)
            .into_iter()
            .map(|diag| {
                json!({
                    "message": diag.message,
                    "messageDetails": diag.details,
                    "file": file_label,
                    "line": diag.line.max(1) as i32,
                    "platform": platform,
                    "severity": if diag.is_warning { 1 } else { 0 },
                })
            })
            .collect();
        Value::Array(msgs)
    }

    fn cache_dir(&mut self, inputs: &Inputs) -> Option<PathBuf> {
        self.declarations_cache_dir
            .get_or_insert_with(|| declarations_cache_dir(inputs))
            .clone()
    }

    fn declaration_entry_valid_parts(
        file_hashes: &mut FileHashCache,
        project: &mut Option<ShaderIndex>,
        inputs: &Inputs,
        entry: &CachedShaderDeclaration,
    ) -> bool {
        if !file_hashes.deps_valid(&entry.deps) {
            return false;
        }
        if !entry.project_lookups.is_empty() {
            let idx = project.get_or_insert_with(|| {
                ShaderIndex::scan_with(
                    &inputs.project_roots,
                    selection_rules(inputs.rules),
                    Some(unbound_project::is_unbound_dir),
                )
            });
            for (shader_name, expected_path) in &entry.project_lookups {
                let actual_path = idx.path_of(shader_name);
                if actual_path != expected_path.as_ref() {
                    return false;
                }
            }
        }
        true
    }

    fn declaration_entry_valid(
        &mut self,
        inputs: &Inputs,
        entry: &CachedShaderDeclaration,
    ) -> bool {
        Self::declaration_entry_valid_parts(&mut self.file_hashes, &mut self.project, inputs, entry)
    }

    fn describe_cached(&mut self, inputs: &Inputs, name: &str) -> String {
        if !name.is_empty() {
            if let Some(cached) = self.shader_decl_mem.get(name)
                && Self::declaration_entry_valid_parts(
                    &mut self.file_hashes,
                    &mut self.project,
                    inputs,
                    cached,
                )
            {
                let answer = cached.answer.clone();
                let reason = cached.reason.clone();
                self.warn_reason(&reason);
                return answer;
            }
            let cache_path = self
                .cache_dir(inputs)
                .map(|dir| dir.join(format!("sd-{}.bin", shader_declaration_key(inputs, name))));
            if let Some(path) = &cache_path
                && let Some(cached) = read_cached_declaration(path)
                && self.declaration_entry_valid(inputs, &cached)
            {
                self.warn_reason(&cached.reason);
                let answer = cached.answer.clone();
                self.shader_decl_mem.insert(name.to_string(), cached);
                return answer;
            }
            let mut tracker = EvalTracker::default();
            let answer = self.description(inputs, name, &mut tracker).to_json(name);
            let reason = answer["reason"].as_str().unwrap_or("").to_string();
            self.warn_reason(&reason);
            let answer_str = answer.to_string();
            let cacheable = tracker.cacheable
                && answer["found"].as_bool() == Some(true)
                && answer["transient"].as_bool() != Some(true)
                && !answer_has_transient_pass(&answer);
            if cacheable {
                let entry = CachedShaderDeclaration {
                    deps: tracker.deps.into_deps(),
                    project_lookups: tracker.project_lookups.into_iter().collect(),
                    answer: answer_str.clone(),
                    reason,
                };
                if let Some(path) = &cache_path {
                    write_cached_declaration(path, &entry);
                }
                self.shader_decl_mem.insert(name.to_string(), entry);
            }
            return answer_str;
        }
        let mut tracker = EvalTracker::default();
        let answer = self.description(inputs, name, &mut tracker).to_json(name);
        self.warn(&answer);
        answer.to_string()
    }

    fn passes_resolver(&mut self, inputs: &Inputs) -> &mut unbound_shaders::materials::Resolver {
        if self.passes_resolver.is_none() {
            let mut extra_roots = Vec::new();
            if let Ok((_, builtin_roots)) = self.sources(inputs) {
                extra_roots.extend(builtin_roots.iter().cloned());
                if let Ok(generated) = unbound_assets::builtin_shaders::write_generated(
                    &inputs.unity_data,
                    &inputs.cache_root,
                    &inputs.release,
                ) {
                    extra_roots.push(generated);
                }
            }
            let index = self
                .project(inputs)
                .clone_scanned_with_extra_roots(&extra_roots);
            self.passes_resolver = Some(unbound_shaders::materials::Resolver::new(index));
        }
        self.passes_resolver.as_mut().unwrap()
    }

    fn passes_entry_valid(
        &mut self,
        inputs: &Inputs,
        pipeline: &str,
        entry: &CachedShaderPasses,
    ) -> bool {
        if !self.file_hashes.deps_valid(&entry.deps) {
            return false;
        }
        let resolver = self.passes_resolver(inputs);
        resolver.set_pipeline(pipeline);
        for (shader_name, expected_path) in &entry.lookups {
            let actual_path = resolver.index.path_of(shader_name);
            if actual_path != expected_path.as_ref() {
                return false;
            }
        }
        true
    }

    fn collect_passes_deps(
        &mut self,
        inputs: &Inputs,
        shader: &str,
        pipeline: &str,
        answer: &str,
        extra_deps: &[PathBuf],
    ) -> Option<(Deps, Vec<(String, Option<PathBuf>)>)> {
        let parsed: Value = serde_json::from_str(answer).ok()?;
        if parsed["known"].as_bool() != Some(true) {
            return None;
        }
        let found = parsed["found"].as_bool() == Some(true);
        let drawn = parsed["shader"].as_str().unwrap_or("");
        let selection = Selection::parse(shader).1;
        let fallback_suffix = selection.fallback_suffix();

        // Collect every shader name consulted by `Resolver::describe`: the shader itself, its
        // Fallback chain (up to depth 8), every UsePass target (up to depth 5), and the error
        // shader when used.
        let mut lookups = BTreeMap::<String, Option<PathBuf>>::new();
        let mut seen = HashSet::<(String, u32, u32)>::new();
        let mut queue = VecDeque::<(String, u32, u32)>::new();
        queue.push_back((shader.to_string(), 0, 0));
        if !found || drawn == unbound_shaders::materials::ERROR_SHADER_NAME {
            queue.push_back((
                unbound_shaders::materials::ERROR_SHADER_NAME.to_string(),
                8,
                0,
            ));
        }

        {
            let resolver = self.passes_resolver(inputs);
            resolver.set_pipeline(pipeline);
            while let Some((name, fb_depth, up_depth)) = queue.pop_front() {
                if !seen.insert((name.clone(), fb_depth, up_depth)) {
                    continue;
                }
                let lab = resolver.index.get(&name).cloned();
                lookups
                    .entry(name)
                    .or_insert_with(|| lab.as_ref().map(|l| l.path.clone()));
                let Some(lab) = lab else {
                    continue;
                };
                if fb_depth < 8
                    && let Some(fb) = &lab.fallback
                    && let Some(suf) = fallback_suffix.as_deref()
                {
                    queue.push_back((format!("{fb}{suf}"), fb_depth + 1, up_depth));
                }
                if up_depth < 5 {
                    for pass in lab
                        .subshaders
                        .iter()
                        .flat_map(|s| {
                            s.declared
                                .iter()
                                .chain(s.passes.iter())
                                .chain(s.dropped.iter())
                        })
                        .chain(lab.passes.iter())
                    {
                        if let Some(target) = &pass.use_pass
                            && let Some((target_shader, _)) = target.rsplit_once('/')
                        {
                            queue.push_back((target_shader.to_string(), 8, up_depth + 1));
                        }
                    }
                }
            }
        }

        let mut recorder = DepRecorder::default();
        for path in lookups.values().flatten().chain(extra_deps.iter()) {
            let (hash, stamp) = self.file_hashes.hash_file_with_stamp(path)?;
            recorder.record_resolved_hash_with_stamp(path.clone(), hash, stamp);
        }
        Some((recorder.into_deps(), lookups.into_iter().collect()))
    }

    fn shader_passes_cached(&mut self, inputs: &Inputs, shader: &str, pipeline: &str) -> String {
        let mem_key = (shader.to_string(), pipeline.to_string());
        if let Some(cached) = self.shader_passes_mem.get(&mem_key)
            && self.file_hashes.deps_valid(&cached.deps)
        {
            return cached.answer.clone();
        }
        let cache_path = self.cache_dir(inputs).map(|dir| {
            dir.join(format!(
                "sp-{}.bin",
                shader_passes_key(inputs, shader, pipeline)
            ))
        });
        if let Some(path) = &cache_path
            && let Some(cached) = read_cached_passes(path)
            && self.passes_entry_valid(inputs, pipeline, &cached)
        {
            let answer = cached.answer.clone();
            self.shader_passes_mem.insert(mem_key, cached);
            return answer;
        }
        let (answer, extra_deps) = {
            let resolver = self.passes_resolver(inputs);
            resolver.set_pipeline(pipeline);
            resolver.describe_with_deps(shader)
        };
        if let Some((deps, lookups)) =
            self.collect_passes_deps(inputs, shader, pipeline, &answer, &extra_deps)
        {
            let entry = CachedShaderPasses {
                deps,
                lookups,
                answer: answer.clone(),
            };
            if let Some(path) = &cache_path {
                write_cached_passes(path, &entry);
            }
            self.shader_passes_mem.insert(mem_key, entry);
        }
        answer
    }

    fn compute_kernel_threads(
        &mut self,
        inputs: &Inputs,
        file: &str,
        kernel: &str,
        keywords: &[String],
    ) -> Option<Result<[u32; 3], String>> {
        let path = PathBuf::from(file);
        let mem_key = (path.clone(), kernel.to_string(), keywords.to_vec());
        if let Some((size, deps)) = self.kernel_threads_mem.get(&mem_key).cloned()
            && self.file_hashes.deps_valid(&deps)
        {
            return Some(Ok(size));
        }
        let source = match std::fs::read_to_string(&path) {
            Ok(s) => s,
            Err(e) => return Some(Err(format!("reading {file}: {e}"))),
        };
        let program = unbound_shaders::compute::ComputeProgram {
            file: path.clone(),
            source,
        };
        let compiler = match self.compiler_mut(inputs) {
            Ok(c) => c,
            Err(_) => return None,
        };
        match compiler.kernel_workgroup_size_with_deps(&program, kernel, keywords) {
            Ok((size, include_deps)) => {
                let mut recorder = DepRecorder::default();
                recorder.record_resolved(path, program.source.as_bytes());
                recorder.merge(&include_deps);
                self.kernel_threads_mem
                    .insert(mem_key, (size, recorder.into_deps()));
                Some(Ok(size))
            }
            Err(e) => Some(Err(format!("{e:#}"))),
        }
    }

    /// A project shader hides a built-in one of the same name (as `Shader.Find` finds it).
    fn description(
        &mut self,
        inputs: &Inputs,
        name: &str,
        tracker: &mut EvalTracker,
    ) -> Description {
        if name.is_empty() {
            return Description::not_found(None);
        }
        if let Some(lab) = self.project_get_tracked(inputs, name, tracker) {
            return self.describe_project(inputs, &lab, tracker);
        }
        // A project shader that exists but cannot be read now: scan again next time.
        if self.project(inputs).names().iter().any(|n| n == name) {
            self.project = None;
            return Description::not_found(Some(Unknown::transient(
                "its source cannot be read or parsed",
            )));
        }
        let map = match self.builtin_tracked(inputs, tracker) {
            Ok(map) => map,
            Err(u) => return Description::not_found(Some(u)),
        };
        let Some(builtin) = map.get(name) else {
            return Description::not_found(None);
        };
        if inputs.rules.is_none() {
            let why = Unknown::fixed(format!(
                "SubShaders and keyword spaces of built-in shaders are not measured for Unity {}",
                inputs.release
            ));
            return Description {
                found: true,
                builtin: true,
                supported: true,
                serialized_subshader_count: None,
                serialized_subshaders: None,
                subshaders: Err(why.clone()),
                keywords: Err(why),
            };
        }
        let mut subshaders = builtin_subshaders(builtin);
        let serialized_count = subshaders.as_ref().ok().map(Vec::len);
        if let Ok(list) = &mut subshaders
            && let Err(u) = self.fallbacks(inputs, &builtin.fallback, list, 0, tracker)
        {
            subshaders = Err(u);
        }
        let keywords = builtin
            .keywords
            .iter()
            .map(|k| Declared {
                name: k.name.clone(),
                local: k.local,
                dynamic: k.dynamic,
            })
            .collect();
        Description {
            found: true,
            builtin: true,
            supported: true,
            serialized_subshader_count: serialized_count,
            serialized_subshaders: None,
            subshaders,
            keywords: Ok(keywords),
        }
    }

    fn describe_project(
        &mut self,
        inputs: &Inputs,
        lab: &ShaderLab,
        tracker: &mut EvalTracker,
    ) -> Description {
        let Some(_rules) = inputs.rules else {
            let why = Unknown::fixed(format!(
                "SubShaders and keyword spaces of project shaders are not measured for Unity {}",
                inputs.release
            ));
            return Description {
                found: true,
                builtin: false,
                supported: true,
                serialized_subshader_count: None,
                serialized_subshaders: None,
                subshaders: Err(why.clone()),
                keywords: Err(why),
            };
        };
        let mut has_mixed_measured = false;
        let mut has_mixed_unmeasured = false;
        for sub in &lab.subshaders {
            let dropped_use_pass = sub
                .passes
                .iter()
                .filter(|pass| {
                    pass.use_pass
                        .as_deref()
                        .is_some_and(|target| self.use_pass_dropped(inputs, target, tracker))
                })
                .count();
            let kept_passes = sub.passes.len() - dropped_use_pass;
            if (!sub.dropped.is_empty() || dropped_use_pass > 0) && kept_passes > 0 {
                if dropped_use_pass == 0 && sub.dropped.iter().all(dropped_pass_is_isolated_srp) {
                    has_mixed_measured = true;
                } else {
                    has_mixed_unmeasured = true;
                }
            }
        }
        let has_unsupported = lab.subshaders.iter().any(|sub| sub.unsupported);
        let serialized_count = Some(lab.subshaders.len());
        let serialized_subshaders = if has_mixed_unmeasured {
            Some(Err(Unknown::fixed(
                "serialized SubShader passes with mixed supported and renderer-excluded passes are not measured",
            )))
        } else if has_unsupported || has_mixed_measured {
            Some(self.subshader_list(inputs, lab, true, tracker))
        } else {
            None
        };
        // Collect device-supported own SubShaders, then the Fallback chain's. When neither yields
        // any supported SubShader (e.g. every own SubShader is excluded by `#pragma only_renderers`
        // / `exclude_renderers` and there is no Fallback), the shader falls back to the error
        // shader and reports `isSupported == false` (matches the Unity 6000.0.71f1 Editor,
        // tests/projects/shadersubselection `excluded.*`).
        let mut supported = true;
        let mut subshaders = self.subshaders(inputs, lab, tracker);
        if let (Ok(list), Some(fallback)) = (&mut subshaders, &lab.fallback)
            && let Err(u) = self.fallbacks(inputs, fallback, list, 0, tracker)
        {
            subshaders = Err(u);
        }
        if let Ok(list) = &mut subshaders
            && list.is_empty()
        {
            supported = false;
            match self.error_shader_subshaders(inputs, tracker) {
                Ok(err_subs) => *list = err_subs,
                Err(u) => subshaders = Err(u),
            }
        }
        // An unreadable Fallback invalidates the index for the NEXT question. A second walk
        // here would rescan immediately, forget that source, and publish/cache a partial answer.
        let keywords = match &subshaders {
            Err(u) if u.transient => Err(u.clone()),
            _ => self.project_keywords(inputs, lab, tracker),
        };
        Description {
            found: true,
            builtin: false,
            supported,
            serialized_subshader_count: serialized_count,
            serialized_subshaders,
            subshaders,
            keywords,
        }
    }

    /// The SubShaders of `Hidden/InternalErrorShader` from Unity's built-in shader resources.
    /// Preserves resource read failures rather than synthesizing a partial pass layout.
    fn error_shader_subshaders(
        &mut self,
        inputs: &Inputs,
        tracker: &mut EvalTracker,
    ) -> Result<Vec<Value>, Unknown> {
        let map = self.builtin_tracked(inputs, tracker)?;
        let err = map.get("Hidden/InternalErrorShader").ok_or_else(|| {
            Unknown::fixed("Hidden/InternalErrorShader is not in the built-in shader resources")
        })?;
        builtin_subshaders(err)
    }

    /// A project shader's keyword space: its own, then each keyword its Fallback chain declares
    /// that it does not, in the chain's order, as that shader declares it (a name it declares
    /// itself keeps its own flags). Matches the Unity 6000.0.71f1 Editor,
    /// tests/projects/graphicsgaps `keywords.*` (KwOwn, KwPlain, KwFall).
    fn project_keywords(
        &mut self,
        inputs: &Inputs,
        lab: &ShaderLab,
        tracker: &mut EvalTracker,
    ) -> Result<Vec<Declared>, Unknown> {
        let mut space = self.keywords(inputs, lab, tracker)?;
        let mut chain = Vec::new();
        self.fallback_keywords(
            inputs,
            lab.fallback.as_deref().unwrap_or(""),
            &mut chain,
            0,
            tracker,
        )?;
        for k in chain {
            if !space.iter().any(|own| own.name == k.name) {
                space.push(k);
            }
        }
        Ok(space)
    }

    fn fallback_keywords(
        &mut self,
        inputs: &Inputs,
        name: &str,
        out: &mut Vec<Declared>,
        depth: u32,
        tracker: &mut EvalTracker,
    ) -> Result<(), Unknown> {
        if name.is_empty() {
            return Ok(());
        }
        if depth > 8 {
            return Err(Unknown::fixed(format!(
                "its Fallback chain does not end ({name})"
            )));
        }
        let legacy = format!("Legacy Shaders/{name}");
        for candidate in [name, legacy.as_str()] {
            if let Some(lab) = self.project_get_tracked(inputs, candidate, tracker) {
                out.extend(self.keywords(inputs, &lab, tracker)?);
                return match &lab.fallback {
                    Some(next) => self.fallback_keywords(inputs, next, out, depth + 1, tracker),
                    None => Ok(()),
                };
            }
        }
        for candidate in [name, legacy.as_str()] {
            if self.project(inputs).names().iter().any(|n| n == candidate) {
                self.project = None;
                return Err(Unknown::transient(format!(
                    "its Fallback `{candidate}` cannot be read or parsed"
                )));
            }
        }
        let map = self.builtin_tracked(inputs, tracker).map_err(|u| {
            Unknown::transient(format!("its Fallback `{name}` is not known: {}", u.reason))
        })?;
        for candidate in [name, legacy.as_str()] {
            if let Some(b) = map.get(candidate) {
                out.extend(b.keywords.iter().map(|k| Declared {
                    name: k.name.clone(),
                    local: k.local,
                    dynamic: k.dynamic,
                }));
                return self.fallback_keywords(inputs, &b.fallback, out, depth + 1, tracker);
            }
        }
        Ok(())
    }

    /// A fallback's SubShaders (and its fallback's), by Unity's resolution of the name (the
    /// legacy shaders also answer to their old names, `VertexLit`). A fallback no shader answers
    /// to adds none.
    fn fallbacks(
        &mut self,
        inputs: &Inputs,
        name: &str,
        out: &mut Vec<Value>,
        depth: u32,
        tracker: &mut EvalTracker,
    ) -> Result<(), Unknown> {
        if name.is_empty() {
            return Ok(());
        }
        if depth > 8 {
            return Err(Unknown::fixed(format!(
                "its Fallback chain does not end ({name})"
            )));
        }
        let legacy = format!("Legacy Shaders/{name}");
        for candidate in [name, legacy.as_str()] {
            if let Some(lab) = self.project_get_tracked(inputs, candidate, tracker) {
                if inputs.rules.is_none() {
                    return Err(Unknown::fixed(format!(
                        "its Fallback `{candidate}` is a project shader, not described for Unity {}",
                        inputs.release
                    )));
                }
                let before = out.len();
                out.extend(self.subshaders(inputs, &lab, tracker)?);
                if let Some(f) = &lab.fallback {
                    self.fallbacks(inputs, f, out, depth + 1, tracker)?;
                }
                if out.len() == before {
                    // A Fallback shader that exists but has no device-supported SubShaders of its
                    // own or via its fallback chain contributes the error shader's SubShader
                    // (matches the Unity 6000.0.71f1 Editor, tests/projects/shadersubselection
                    // `excluded.ExclDeadFall.*`).
                    out.extend(self.error_shader_subshaders(inputs, tracker)?);
                }
                return Ok(());
            }
        }
        for candidate in [name, legacy.as_str()] {
            if self.project(inputs).names().iter().any(|n| n == candidate) {
                self.project = None;
                return Err(Unknown::transient(format!(
                    "its Fallback `{candidate}` cannot be read or parsed"
                )));
            }
        }
        let map = self.builtin_tracked(inputs, tracker).map_err(|u| {
            Unknown::transient(format!("its Fallback `{name}` is not known: {}", u.reason))
        })?;
        for candidate in [name, legacy.as_str()] {
            if let Some(builtin) = map.get(candidate) {
                out.extend(builtin_subshaders(builtin)?);
                let next = builtin.fallback.clone();
                return self.fallbacks(inputs, &next, out, depth + 1, tracker);
            }
        }
        Ok(())
    }

    /// All passes a `UsePass "Shader/PASS"` expands to. Under Unity 6000.0 (`inputs.rules` is
    /// `Some`), searches supported SubShaders of `Shader` in order (expanding chained `UsePass`
    /// entries within each SubShader before advancing) and returns all matching passes from the
    /// first matching SubShader with their exact `PassInfo`. Under unmeasured release families
    /// (`inputs.rules` is `None`), preserves the single-pass `declared_pass` lookup.
    fn use_pass_metas(
        &mut self,
        inputs: &Inputs,
        target: &str,
        depth: u32,
        tracker: &mut EvalTracker,
    ) -> Result<Vec<ResolvedUsePass>, Unknown> {
        let unresolved = || Unknown::fixed(format!("its UsePass \"{target}\" names no pass"));
        let (shader, pass) = target.rsplit_once('/').ok_or_else(unresolved)?;
        let measured = inputs.rules.is_some();
        if let Some(lab) = self.project_get_tracked(inputs, shader, tracker) {
            if measured {
                for sub in lab.subshaders.iter().filter(|s| !s.unsupported) {
                    let mut matched = Vec::new();
                    for candidate in &sub.passes {
                        if let Some(next) = &candidate.use_pass {
                            if depth >= 4 {
                                continue;
                            }
                            if let Ok(expanded) =
                                self.use_pass_metas(inputs, next, depth + 1, tracker)
                            {
                                for entry in expanded {
                                    if entry.name.eq_ignore_ascii_case(pass)
                                        && (sub.dropped.is_empty()
                                            || !unbound_shaders::shaderlab::pass_dropped_by_excluded_siblings(
                                                &sub.dropped,
                                                entry.effective_mode.as_deref(),
                                            ))
                                    {
                                        matched.push(entry);
                                    }
                                }
                            }
                        } else if candidate.name.eq_ignore_ascii_case(pass) {
                            matched.push(ResolvedUsePass {
                                name: candidate.name.clone(),
                                tags: canonical_tags_for_rules(candidate.own_tags.iter(), true),
                                effective_mode: pass_effective_light_mode(candidate),
                                pass: Some(candidate.clone()),
                            });
                        }
                    }
                    if !matched.is_empty() {
                        return Ok(matched);
                    }
                }
            }
            let found = lab.declared_pass(pass).cloned().ok_or_else(unresolved)?;
            return match &found.use_pass {
                Some(next) if depth < 4 => self.use_pass_metas(inputs, next, depth + 1, tracker),
                Some(_) => Err(unresolved()),
                None => Ok(vec![ResolvedUsePass {
                    name: found.name.clone(),
                    tags: canonical_tags_for_rules(found.own_tags.iter(), measured),
                    effective_mode: pass_effective_light_mode(&found),
                    pass: Some(found),
                }]),
            };
        }
        let map = self.builtin_tracked(inputs, tracker).map_err(|u| {
            Unknown::transient(format!(
                "its UsePass \"{target}\" is not known: {}",
                u.reason
            ))
        })?;
        let Some(b) = map.get(shader) else {
            return Err(unresolved());
        };
        if !measured {
            return b
                .subshaders
                .iter()
                .flat_map(|s| s.passes.iter())
                .find(|p| p.name.eq_ignore_ascii_case(pass))
                .map(|p| {
                    let effective_mode = p
                        .tags
                        .iter()
                        .find(|(k, _)| k.eq_ignore_ascii_case("LightMode"))
                        .map(|(_, v)| v.clone());
                    vec![ResolvedUsePass {
                        name: p.name.clone(),
                        tags: p.tags.clone(),
                        effective_mode,
                        pass: None,
                    }]
                })
                .ok_or_else(unresolved);
        }
        for sub in &b.subshaders {
            let matched: Vec<_> = sub
                .passes
                .iter()
                .filter(|p| p.name.eq_ignore_ascii_case(pass))
                .map(|p| {
                    let effective_mode = p
                        .tags
                        .iter()
                        .find(|(k, _)| k.eq_ignore_ascii_case("LightMode"))
                        .map(|(_, v)| v.clone());
                    ResolvedUsePass {
                        name: p.name.clone(),
                        tags: p.tags.clone(),
                        effective_mode,
                        pass: None,
                    }
                })
                .collect();
            if !matched.is_empty() {
                return Ok(matched);
            }
        }
        Err(unresolved())
    }

    /// All passes a `UsePass` names, with their programs: a project shader's, else one of Unity's
    /// built-in shader sources'. Uses the same SubShader-order and chained-`UsePass` resolution
    /// as [`State::use_pass_metas`] on measured releases, and preserves single-pass `declared_pass`
    /// lookup on unmeasured releases.
    fn use_pass_programs(
        &mut self,
        inputs: &Inputs,
        target: &str,
        depth: u32,
        tracker: &mut EvalTracker,
    ) -> Result<Vec<PassInfo>, Unknown> {
        let unresolved = || Unknown::fixed(format!("its UsePass \"{target}\" names no pass"));
        let (shader, pass) = target.rsplit_once('/').ok_or_else(unresolved)?;
        let measured = inputs.rules.is_some();
        let lab = match self.project_get_tracked(inputs, shader, tracker) {
            Some(lab) => lab,
            None => {
                let lab = {
                    let index = match self.sources_index(inputs) {
                        Ok(index) => index,
                        Err(u) => {
                            tracker.cacheable = false;
                            return Err(Unknown::transient(format!(
                                "its UsePass \"{target}\" is not known: {}",
                                u.reason
                            )));
                        }
                    };
                    match index.get(shader).cloned() {
                        Some(lab) => lab,
                        None => {
                            tracker.cacheable = false;
                            return Err(unresolved());
                        }
                    }
                };
                tracker.record_file(&lab.path, &mut self.file_hashes);
                lab
            }
        };
        if measured {
            for sub in lab.subshaders.iter().filter(|s| !s.unsupported) {
                let mut matched = Vec::new();
                for candidate in &sub.passes {
                    if let Some(next) = &candidate.use_pass {
                        if depth >= 4 {
                            continue;
                        }
                        if let Ok(expanded) =
                            self.use_pass_programs(inputs, next, depth + 1, tracker)
                        {
                            for p in expanded {
                                if p.name.eq_ignore_ascii_case(pass)
                                    && (sub.dropped.is_empty()
                                        || !unbound_shaders::shaderlab::pass_dropped_by_excluded_siblings(
                                            &sub.dropped,
                                            pass_effective_light_mode(&p).as_deref(),
                                        ))
                                {
                                    matched.push(p);
                                }
                            }
                        }
                    } else if candidate.name.eq_ignore_ascii_case(pass) {
                        matched.push(candidate.clone());
                    }
                }
                if !matched.is_empty() {
                    return Ok(matched);
                }
            }
        }
        let found = lab.declared_pass(pass).cloned().ok_or_else(unresolved)?;
        match &found.use_pass {
            Some(next) if depth < 4 => self.use_pass_programs(inputs, next, depth + 1, tracker),
            Some(_) => Err(unresolved()),
            None => Ok(vec![found]),
        }
    }

    /// Whether it is not known whether the device runs a pass it keeps: a `GLSLPROGRAM` (which
    /// devices run one is not measured), a program whose `#include_with_pragmas` files limit the
    /// devices or cannot be read ([`State::included_limits`]),
    /// or a `UsePass` of a project shader's pass that is one. A `UsePass` of a built-in shader's
    /// pass is taken as its SubShader is (run).
    fn pass_runs_unknown(
        &mut self,
        inputs: &Inputs,
        pass: &PassInfo,
        depth: u32,
        tracker: &mut EvalTracker,
    ) -> bool {
        if pass.glsl {
            return true;
        }
        if let Some(program) = &pass.program {
            return unread_pragmas(&program.code)
                && self.included_limits(inputs, pass, program, tracker);
        }
        let Some(target) = &pass.use_pass else {
            return false;
        };
        let Some((shader, name)) = target.rsplit_once('/') else {
            return true;
        };
        let found = self
            .project_get_tracked(inputs, shader, tracker)
            .and_then(|lab| lab.declared_pass(name).cloned());
        match found {
            Some(found) if depth < 4 => self.pass_runs_unknown(inputs, &found, depth + 1, tracker),
            Some(_) => true,
            None => false,
        }
    }

    /// Whether the pragmas a program's `#include_with_pragmas` files give it (the preprocessed
    /// program's, active branches only) may limit the devices it runs on (`only_renderers`,
    /// `exclude_renderers`), which the renderer does not apply; also where they cannot be read.
    /// URP's shaders take keyword and target pragmas that way, which limit no device.
    fn included_limits(
        &mut self,
        inputs: &Inputs,
        pass: &PassInfo,
        program: &PassProgram,
        tracker: &mut EvalTracker,
    ) -> bool {
        let p = unbound_shaders::Program {
            file: program.file.clone(),
            source: program.code.clone(),
            cg: program.cg,
            light_mode: pass.states.tags.get("LightMode").cloned(),
        };
        let limits =
            |kind: Option<&str>| matches!(kind, Some("only_renderers" | "exclude_renderers"));
        // The program's own limits (in any branch) are applied by the renderer; more in the
        // preprocessed program came from the included files.
        let own = program
            .code
            .lines()
            .filter(|line| {
                line.trim_start()
                    .strip_prefix('#')
                    .map(str::trim_start)
                    .and_then(|rest| rest.strip_prefix("pragma"))
                    .filter(|rest| rest.starts_with(char::is_whitespace))
                    .is_some_and(|rest| limits(rest.split_whitespace().next()))
            })
            .count();
        match self.pragma_lines_tracked(inputs, &p, tracker) {
            Ok(pragmas) => {
                pragmas
                    .iter()
                    .filter(|pragma| limits(pragma.words.first().map(String::as_str)))
                    .count()
                    > own
            }
            Err(_) => {
                tracker.cacheable = false;
                true
            }
        }
    }

    /// Whether a `UsePass` names a project shader's pass the device does not run.
    fn use_pass_dropped(
        &mut self,
        inputs: &Inputs,
        target: &str,
        tracker: &mut EvalTracker,
    ) -> bool {
        let Some((shader, name)) = target.rsplit_once('/') else {
            return false;
        };
        self.project_get_tracked(inputs, shader, tracker)
            .is_some_and(|lab| lab.drops_pass(name))
    }

    /// Whether every pass a runnable `UsePass` (project or built-in) expands to has an effective
    /// `LightMode` (including SubShader-inherited tags) dropped as a sibling of `dropped` under
    /// Unity 6000.0 rules.
    fn use_pass_dropped_as_sibling(
        &mut self,
        inputs: &Inputs,
        target: &str,
        dropped: &[PassInfo],
        tracker: &mut EvalTracker,
    ) -> bool {
        let Ok(entries) = self.use_pass_metas(inputs, target, 0, tracker) else {
            return false;
        };
        !entries.is_empty()
            && entries.iter().all(|entry| {
                unbound_shaders::shaderlab::pass_dropped_by_excluded_siblings(
                    dropped,
                    entry.effective_mode.as_deref(),
                )
            })
    }

    /// A project shader's own SubShaders: tags and passes (names and own tags as Unity stores
    /// them; a surface program stands for the passes Unity generates for it), their `LOD` and
    /// whether the device runs them (`runs`). The passes are the ones the device runs (a pass
    /// whose program excludes it, or a `UsePass` of such a pass, is not among them, as on the
    /// Editor's OpenGL Core device), and a SubShader the device runs no pass of is not among the
    /// SubShaders (tests/projects/graphicsgaps select.restricted.*, OpenGL Core and Vulkan) unless
    /// the device runs none of the shader's SubShaders (as a Fallback: all are kept, `runs` null,
    /// unmeasured); one
    /// whose passes have geometry or tessellation stages runs as the Editor's device runs them
    /// ([`unbound_shaders::shaderlab::SubShader::device_runs`]); `runs` is null where that is not
    /// known (unmeasured stages, [`State::pass_runs_unknown`], a SubShader left without passes by
    /// a dropped `UsePass`, which the renderer keeps).
    fn subshaders(
        &mut self,
        inputs: &Inputs,
        lab: &ShaderLab,
        tracker: &mut EvalTracker,
    ) -> Result<Vec<Value>, Unknown> {
        self.subshader_list(inputs, lab, false, tracker)
    }

    fn subshader_list(
        &mut self,
        inputs: &Inputs,
        lab: &ShaderLab,
        include_unsupported: bool,
        tracker: &mut EvalTracker,
    ) -> Result<Vec<Value>, Unknown> {
        let mut out = Vec::new();
        for sub in &lab.subshaders {
            // The device's shader drops SubShaders it runs none of the passes of
            // (tests/projects/graphicsgaps select.restricted.SelX/SelO.subshaderCount,
            // tests/projects/shadersubselection excluded.*); serialized own SubShaders keep them.
            if !include_unsupported && sub.unsupported {
                continue;
            }
            let mut passes = Vec::new();
            let mut surface_done = false;
            let mut kept = Vec::new();
            let mut dropped_use_pass_sibling = false;
            for pass in &sub.passes {
                match &pass.use_pass {
                    Some(target) if self.use_pass_dropped(inputs, target, tracker) => {}
                    Some(target)
                        if !include_unsupported
                            && inputs.rules.is_some()
                            && !sub.dropped.is_empty()
                            && self.use_pass_dropped_as_sibling(
                                inputs,
                                target,
                                &sub.dropped,
                                tracker,
                            ) =>
                    {
                        dropped_use_pass_sibling = true;
                    }
                    _ => kept.push(pass),
                }
            }
            if !include_unsupported && dropped_use_pass_sibling {
                if kept.len() == 1 && kept[0].grab.is_some() {
                    kept.clear();
                }
                if kept.is_empty() {
                    continue;
                }
            }
            let mut runs = if sub.unsupported || (kept.is_empty() && !sub.passes.is_empty()) {
                None
            } else {
                sub.device_runs(crate::graphics_device::get())
            };
            let listed: Vec<&PassInfo> = if include_unsupported || kept.is_empty() {
                sub.declared.iter().collect()
            } else {
                kept
            };
            for pass in listed {
                if runs == Some(true) && self.pass_runs_unknown(inputs, pass, 0, tracker) {
                    runs = None;
                }
                if let Some(program) = pass.program.as_ref().filter(|p| p.surface) {
                    let options = surface_options(&program.code);
                    if let Some(option) = options.iter().find(|o| {
                        o.as_str() != "noinstancing"
                            && !unbound_shaders::keywords::is_measured_surface_option(o)
                    }) {
                        return Err(Unknown::fixed(format!(
                            "surface shader option `{option}` is not measured"
                        )));
                    }
                    if !surface_done {
                        surface_done = true;
                        let surface_instancing = instancing(&program.code, true);
                        let deferred_lighting =
                            self.surface_deferred_lighting_tracked(inputs, program, tracker);
                        for generated in unbound_shaders::keywords::surface_passes_for_model(
                            &options,
                            deferred_lighting,
                        ) {
                            let tags = one_tag("LightMode", generated.light_mode);
                            passes.push(pass_json(
                                generated.name,
                                &tags,
                                Err(Unknown::fixed("surface variant choices are not read")),
                                procedural_instancing(&program.code),
                                surface_instancing,
                                false,
                                None,
                                None,
                                None,
                            ));
                        }
                    }
                    continue;
                }
                let is_grab = pass.grab.is_some();
                // A UsePass's program is another shader's: not followed here for instancing.
                let procedural = match (&pass.use_pass, &pass.program) {
                    (None, Some(program)) => procedural_instancing(&program.code),
                    (None, None) => Some(false),
                    (Some(_), _) => None,
                };
                let pass_instancing = match (&pass.use_pass, &pass.program) {
                    (None, Some(program)) => instancing(&program.code, false),
                    (None, None) => Some(false),
                    (Some(_), _) => None,
                };
                if is_grab {
                    let tags = one_tag("LightMode", "GrabPass");
                    let (choices, stage_keywords, stages, source_code) =
                        self.pass_program_metadata_direct(inputs, pass, tracker);
                    passes.push(pass_json(
                        "",
                        &tags,
                        choices,
                        procedural,
                        pass_instancing,
                        true,
                        source_code.as_deref(),
                        stages,
                        stage_keywords,
                    ));
                } else if let Some(target) = &pass.use_pass {
                    let entries = self.use_pass_metas(inputs, target, 0, tracker)?;
                    let entry_count = entries.len();
                    let needs_builtin_programs = entries.iter().any(|e| e.pass.is_none());
                    let builtin_programs = if needs_builtin_programs {
                        Some(self.use_pass_programs(inputs, target, 0, tracker))
                    } else {
                        None
                    };
                    for (idx, entry) in entries.into_iter().enumerate() {
                        if !include_unsupported
                            && inputs.rules.is_some()
                            && !sub.dropped.is_empty()
                            && unbound_shaders::shaderlab::pass_dropped_by_excluded_siblings(
                                &sub.dropped,
                                entry.effective_mode.as_deref(),
                            )
                        {
                            continue;
                        }
                        let (choices, stage_keywords, stages, source_code) = if let Some(
                            resolved_pass,
                        ) = &entry.pass
                        {
                            self.pass_program_metadata_direct(inputs, resolved_pass, tracker)
                        } else {
                            match builtin_programs.as_ref() {
                                Some(Ok(list)) if list.len() == entry_count => {
                                    self.pass_program_metadata_direct(inputs, &list[idx], tracker)
                                }
                                Some(Ok(list)) => (
                                    Err(Unknown::fixed(format!(
                                        "its UsePass \"{target}\" source pass count ({}) does not match serialized pass count ({entry_count})",
                                        list.len()
                                    ))),
                                    None,
                                    None,
                                    None,
                                ),
                                Some(Err(u)) => (Err(u.clone()), None, None, None),
                                None => unreachable!(),
                            }
                        };
                        passes.push(pass_json(
                            &entry.name,
                            &entry.tags,
                            choices,
                            procedural,
                            pass_instancing,
                            false,
                            source_code.as_deref(),
                            stages,
                            stage_keywords,
                        ));
                    }
                } else {
                    let tags =
                        canonical_tags_for_rules(pass.own_tags.iter(), inputs.rules.is_some());
                    let (choices, stage_keywords, stages, source_code) =
                        self.pass_program_metadata_direct(inputs, pass, tracker);
                    passes.push(pass_json(
                        &pass.name,
                        &tags,
                        choices,
                        procedural,
                        pass_instancing,
                        false,
                        source_code.as_deref(),
                        stages,
                        stage_keywords,
                    ));
                }
            }
            out.push(json!({
                "tags": tags_json(&canonical_tags_for_rules(sub.tags.iter(), inputs.rules.is_some())),
                "passes": passes,
                "lod": sub.lod,
                "runs": runs,
            }));
        }
        Ok(out)
    }

    /// Variant choices, per-stage keywords, declared shader stages, and source code of an
    /// already-resolved pass (not following `pass.use_pass`).
    fn pass_program_metadata_direct(
        &mut self,
        inputs: &Inputs,
        pass: &PassInfo,
        tracker: &mut EvalTracker,
    ) -> (
        Result<Vec<Vec<String>>, Unknown>,
        Option<Vec<(String, u8)>>,
        Option<u8>,
        Option<String>,
    ) {
        if pass.grab.is_some() {
            return (
                Err(Unknown::fixed("this pass's variant choices are not read")),
                Some(Vec::new()),
                Some(0),
                None,
            );
        }
        if pass.glsl {
            return (
                Err(Unknown::fixed("this pass's variant choices are not read")),
                None,
                None,
                None,
            );
        }
        let Some(program) = &pass.program else {
            return (
                Err(Unknown::fixed(
                    "fixed-function variant choices are not read",
                )),
                None,
                None,
                None,
            );
        };
        if program.surface {
            return (
                Err(Unknown::fixed("surface variant choices are not read")),
                None,
                None,
                None,
            );
        }
        let source_code = Some(program.code.clone());
        let p = unbound_shaders::Program {
            file: program.file.clone(),
            source: program.code.clone(),
            cg: program.cg,
            light_mode: pass.states.tags.get("LightMode").cloned(),
        };
        let pragmas = match self.pragma_lines_tracked(inputs, &p, tracker) {
            Ok(pr) => pr,
            Err(Ok(u)) => return (Err(u), None, None, source_code),
            Err(Err(e)) => {
                return (
                    Err(Unknown::fixed(format!(
                        "a pass's variant choices cannot be read: {e:#}"
                    ))),
                    None,
                    None,
                    source_code,
                );
            }
        };
        let stages = Some(stages_from_pragmas(&pragmas));
        let choices = unbound_shaders::keywords::variant_sets(&pragmas)
            .map_err(|e| Unknown::fixed(format!("{e:#}")));
        let stage_kws = unbound_shaders::keywords::pass_stage_keywords(&pragmas).ok();
        (choices, stage_kws, stages, source_code)
    }

    /// The keywords a project shader's own SubShaders declare, every declared pass's (the ones
    /// the device does not run included, as before passes were dropped; whether the space
    /// depends on the device is unmeasured) (an error: the space is unknown).
    fn keywords(
        &mut self,
        inputs: &Inputs,
        lab: &ShaderLab,
        tracker: &mut EvalTracker,
    ) -> Result<Vec<Declared>, Unknown> {
        let mut space = Space::shader();
        for sub in &lab.subshaders {
            let mut surface_done = false;
            for pass in &sub.declared {
                if pass.grab.is_some() {
                    continue;
                }
                let expanded_passes = match &pass.use_pass {
                    Some(target) => self.use_pass_programs(inputs, target, 0, tracker)?,
                    None => vec![pass.clone()],
                };
                for pass in expanded_passes {
                    if pass.glsl {
                        return Err(Unknown::fixed("a GLSLPROGRAM pass's keywords are not read"));
                    }
                    let Some(program) = &pass.program else {
                        let Some(fog_mode) = pass.states.fixed_fog_mode() else {
                            return Err(Unknown::fixed(
                                "a fixed-function pass with an unrecognized Fog Mode is not measured",
                            ));
                        };
                        if pass.states.fixed.lighting == Some(true) {
                            return Err(Unknown::fixed(
                                "a fixed-function pass with Lighting On is not measured",
                            ));
                        }
                        space.add_fixed_function_with_fog(fog_mode);
                        continue;
                    };
                    if program.surface && surface_done {
                        continue;
                    }
                    let p = unbound_shaders::Program {
                        file: program.file.clone(),
                        source: program.code.clone(),
                        cg: program.cg,
                        light_mode: pass.states.tags.get("LightMode").cloned(),
                    };
                    let pragmas = self.pragma_lines_tracked(inputs, &p, tracker).map_err(
                        |err| match err {
                            Ok(u) => u,
                            Err(e) => Unknown::fixed(format!(
                                "a pass's keyword declarations cannot be read: {e:#}"
                            )),
                        },
                    )?;
                    let added = if program.surface {
                        surface_done = true;
                        let deferred_lighting =
                            self.surface_deferred_lighting_tracked(inputs, program, tracker);
                        space.add_surface_with_deferred(
                            &pragmas,
                            &surface_options(&program.code),
                            deferred_lighting,
                        )
                    } else {
                        space.add_program(&pragmas)
                    };
                    added.map_err(|e| Unknown::fixed(format!("{e:#}")))?;
                }
            }
        }
        Ok(space.keywords)
    }

    fn compute_keywords(&mut self, inputs: &Inputs, file: &str) -> Result<Vec<Declared>, Unknown> {
        if inputs.rules.is_none() {
            return Err(Unknown::fixed(format!(
                "keyword spaces of compute shaders are not measured for Unity {}",
                inputs.release
            )));
        }
        let source = std::fs::read_to_string(file)
            .map_err(|e| Unknown::transient(format!("it cannot be read: {e}")))?;
        let program = unbound_shaders::compute::ComputeProgram {
            file: Path::new(file).to_path_buf(),
            source,
        };
        let compiler = self.compiler_mut(inputs)?;
        compiler
            .compute_keywords(&program)
            .map_err(|e| Unknown::fixed(format!("its keyword declarations cannot be read: {e:#}")))
    }
}

struct ResolvedUsePass {
    name: String,
    tags: Vec<(String, String)>,
    effective_mode: Option<String>,
    /// Exact project `PassInfo` when resolved from a project shader; `None` when resolved from
    /// Unity's serialized built-in declarations (whose source program is loaded lazily).
    pass: Option<PassInfo>,
}

fn pass_effective_light_mode(pass: &PassInfo) -> Option<String> {
    pass.states
        .tags
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case("LightMode"))
        .map(|(_, v)| v.clone())
}

/// A surface program's `#pragma surface` lighting model name (the 2nd word after `surface`,
/// ignoring `//` and `/* ... */` comments).
fn surface_model(code: &str) -> Option<String> {
    blank_comments(code).lines().find_map(|line| {
        let rest = line.trim().strip_prefix('#')?.trim_start();
        let mut words = rest.split_whitespace();
        if words.next()? != "pragma" || words.next()? != "surface" {
            return None;
        }
        words.next()?;
        words.next().map(String::from)
    })
}

/// A surface program's `#pragma surface` options: the words after its function and lighting
/// model (ignoring `//` and `/* ... */` comments).
fn surface_options(code: &str) -> Vec<String> {
    surface_options_stripped(&blank_comments(code))
}

fn surface_options_stripped(stripped: &str) -> Vec<String> {
    stripped
        .lines()
        .find_map(|line| {
            let rest = line.trim().strip_prefix('#')?.trim_start();
            let mut words = rest.split_whitespace();
            if words.next()? != "pragma" || words.next()? != "surface" {
                return None;
            }
            Some(words.skip(2).map(String::from).collect())
        })
        .unwrap_or_default()
}

#[cfg(test)]
mod tests;
