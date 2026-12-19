//! Shared Editor build-callback preparation and invocation helpers for mobile and desktop builds
//! (`build_ios`, `build_android`, and `build_desktop`).
use anyhow::{Context, Result, bail};
use serde::Deserialize;
use serde_json::json;
use std::collections::{BTreeMap, HashSet};
use std::fs;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use unbound_compat::CompileMode;
use unbound_project::Project;
use unbound_yaml::Guid;

/// Process-lifetime native callback table registered with CoreCLR's static `Native.s_Api`,
/// matching `unbound_runtime::state::initialize`'s `'static` process lifetime so managed code
/// never holds a dangling pointer after `build_ios`/`build_android` returns.
static CALLBACK_NATIVE_API: OnceLock<unbound_runtime::native_api::NativeApi> = OnceLock::new();
static NATIVE_API_WIRED: Mutex<bool> = Mutex::new(false);

/// Common build-callback markers scanned in Editor C# source files and precompiled Editor `.dll`
/// plugins to decide whether Editor assemblies need to be compiled and loaded for build callbacks.
pub const COMMON_BUILD_CALLBACK_MARKERS: &[&str] = &[
    "BuildPlayerProcessor",
    "IPreprocessBuildWithReport",
    "IPreprocessBuild",
    "IPostprocessBuildWithReport",
    "IPostprocessBuild",
    "PostProcessBuild",
    "PostProcessBuildAttribute",
];

#[derive(Debug, Default)]
pub struct PreparedBuildCallbacks {
    pub preprocess_count: usize,
    pub post_generate_gradle_count: usize,
    pub postprocess_count: usize,
    pub excluded_plugins: Vec<String>,
}

impl PreparedBuildCallbacks {
    pub fn has_preprocess(&self) -> bool {
        self.preprocess_count > 0
    }

    pub fn has_post_generate_gradle(&self) -> bool {
        self.post_generate_gradle_count > 0
    }

    pub fn has_postprocess(&self) -> bool {
        self.postprocess_count > 0
    }
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct BuildCallbacksPrepareResponse {
    failed: usize,
    #[serde(default)]
    errors: Vec<String>,
    #[serde(default)]
    initialized_count: usize,
    #[serde(default)]
    preprocess_count: usize,
    #[serde(default)]
    post_generate_gradle_count: usize,
    #[serde(default)]
    postprocess_count: usize,
    #[serde(default)]
    excluded_plugins: Vec<String>,
}

#[derive(Debug, Clone, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct AdditionalStreamingAsset {
    pub source_path: PathBuf,
    #[serde(default)]
    pub target_relative_path: String,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PreloadedAssetRef {
    #[serde(default)]
    pub guid: String,
    #[serde(default)]
    pub file_id: i64,
}

#[derive(Debug, Default)]
pub struct InvokeBuildCallbacksResult {
    pub invoked: Vec<String>,
    pub additional_streaming_assets: Vec<AdditionalStreamingAsset>,
    pub excluded_plugins: Vec<String>,
    pub preloaded_assets: Vec<PreloadedAssetRef>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RunBuildCallbacksResponse {
    #[serde(default)]
    invoked: Vec<String>,
    #[serde(default)]
    additional_streaming_assets: Vec<AdditionalStreamingAsset>,
    #[serde(default)]
    excluded_plugins: Vec<String>,
    #[serde(default)]
    preloaded_assets: Vec<PreloadedAssetRef>,
}

/// Returns `true` if `content` mentions Unity's Editor `InitializeOnLoad` /
/// `InitializeOnLoadMethod` attribute rather than `RuntimeInitializeOnLoadMethod`.
fn mentions_editor_initialize_on_load(content: &str) -> bool {
    const NEEDLE: &str = "InitializeOnLoad";
    let bytes = content.as_bytes();
    let mut start = 0;
    while let Some(rel) = content[start..].find(NEEDLE) {
        let idx = start + rel;
        let preceded_by_ident = idx > 0 && {
            let prev = bytes[idx - 1];
            prev.is_ascii_alphanumeric() || prev == b'_'
        };
        if !preceded_by_ident {
            return true;
        }
        start = idx + NEEDLE.len();
    }
    false
}

fn le_u16(b: &[u8], at: usize) -> Option<u16> {
    Some(u16::from_le_bytes(b.get(at..at + 2)?.try_into().ok()?))
}

fn le_u32(b: &[u8], at: usize) -> Option<u32> {
    Some(u32::from_le_bytes(b.get(at..at + 4)?.try_into().ok()?))
}

/// Reads the ECMA-335 `#Strings` metadata heap from a managed PE/CLI `.dll` without loading it.
/// Returns `None` for non-PE files, native DLLs without a CLI header, or malformed metadata.
fn read_cli_strings_heap(file: &Path) -> Option<Vec<u8>> {
    let mut f = fs::File::open(file).ok()?;
    let mut at = |offset: u64, len: usize| -> Option<Vec<u8>> {
        // Bound single metadata reads to 32 MiB to prevent malformed headers from over-allocating.
        if len > 32 * 1024 * 1024 {
            return None;
        }
        let mut buf = vec![0u8; len];
        f.seek(SeekFrom::Start(offset)).ok()?;
        f.read_exact(&mut buf).ok()?;
        Some(buf)
    };
    let dos = at(0, 64)?;
    if &dos[..2] != b"MZ" {
        return None;
    }
    let pe = le_u32(&dos, 60)? as u64;
    let coff = at(pe, 24)?;
    if &coff[..4] != b"PE\0\0" {
        return None;
    }
    let sections = le_u16(&coff, 6)? as usize;
    let optional_size = le_u16(&coff, 20)? as usize;
    let optional = at(pe + 24, optional_size)?;
    let directories = match le_u16(&optional, 0)? {
        0x10b => 96,
        0x20b => 112,
        _ => return None,
    };
    let cli_rva = le_u32(&optional, directories + 14 * 8)?;
    if cli_rva == 0 {
        return None;
    }
    let table = at(pe + 24 + optional_size as u64, sections * 40)?;
    let to_offset = |rva: u32| -> Option<u64> {
        (0..sections).find_map(|i| {
            let s = &table[i * 40..i * 40 + 40];
            let (virt_size, address, raw_size, raw) = (
                le_u32(s, 8)?,
                le_u32(s, 12)?,
                le_u32(s, 16)?,
                le_u32(s, 20)?,
            );
            let span = virt_size.max(raw_size);
            (rva >= address && rva < address.saturating_add(span))
                .then(|| u64::from(raw) + u64::from(rva - address))
        })
    };
    let cli = at(to_offset(cli_rva)?, 72)?;
    let (meta_rva, meta_size) = (le_u32(&cli, 8)?, le_u32(&cli, 12)?);
    if meta_rva == 0 || meta_size < 20 {
        return None;
    }
    let meta_offset = to_offset(meta_rva)?;
    let meta_head = at(meta_offset, (meta_size as usize).min(4096))?;
    if meta_head.get(..4)? != b"BSJB" {
        return None;
    }
    let ver_len = le_u32(&meta_head, 12)? as usize;
    let mut off = 16usize.checked_add(ver_len)?;
    // Version string is padded to 4-byte boundary in ECMA-335 II.24.2.1.
    off = (off + 3) & !3;
    let stream_count = le_u16(&meta_head, off + 2)? as usize;
    off += 4;
    for _ in 0..stream_count {
        let s_offset = le_u32(&meta_head, off)?;
        let s_size = le_u32(&meta_head, off + 4)?;
        off += 8;
        let name_start = off;
        let nul = meta_head.get(name_start..)?.iter().position(|&b| b == 0)?;
        let name = &meta_head[name_start..name_start + nul];
        off = name_start + ((nul + 4) & !3);
        if name == b"#Strings" {
            let abs = meta_offset.checked_add(u64::from(s_offset))?;
            return at(abs, s_size as usize);
        }
    }
    None
}

/// Returns `true` if a precompiled managed `.dll`'s CLI `#Strings` heap contains an exact
/// NUL-terminated identifier for any build-callback interface/attribute, or updates the shared
/// `InitializeOnLoad` + `PluginImporter` flags.
pub fn dll_mentions_build_callbacks(
    path: &Path,
    extra_markers: &[&str],
    mentions_init_on_load: &mut bool,
    mentions_plugin_importer: &mut bool,
) -> bool {
    let Some(heap) = read_cli_strings_heap(path) else {
        return false;
    };
    for raw in heap.split(|&b| b == 0) {
        if raw.is_empty() {
            continue;
        }
        let Ok(token) = std::str::from_utf8(raw) else {
            continue;
        };
        if COMMON_BUILD_CALLBACK_MARKERS
            .iter()
            .chain(extra_markers.iter())
            .any(|&m| token == m)
        {
            return true;
        }
        if matches!(
            token,
            "InitializeOnLoadAttribute" | "InitializeOnLoadMethodAttribute"
        ) {
            *mentions_init_on_load = true;
        } else if token == "PluginImporter" {
            *mentions_plugin_importer = true;
        }
        if *mentions_init_on_load && *mentions_plugin_importer {
            return true;
        }
    }
    false
}

/// Returns `true` if any source file or precompiled plugin `.dll` in `graph` references a build
/// callback interface/attribute or uses Editor `[InitializeOnLoad]` / `[InitializeOnLoadMethod]`
/// alongside `PluginImporter` to dynamically configure platform plugins.
pub fn graph_mentions_build_callbacks(
    graph: &unbound_project::assemblies::Graph,
    extra_markers: &[&str],
) -> bool {
    let mut mentions_init_on_load = false;
    let mut mentions_plugin_importer = false;
    let mut scanned_dlls: HashSet<&Path> = HashSet::new();
    for asm in &graph.assemblies {
        for src in &asm.sources {
            if let Some(content) = unbound_project::script_class::read_source_text(&src.file) {
                if COMMON_BUILD_CALLBACK_MARKERS
                    .iter()
                    .chain(extra_markers.iter())
                    .any(|m| content.contains(m))
                {
                    return true;
                }
                if mentions_editor_initialize_on_load(&content) {
                    mentions_init_on_load = true;
                }
                if content.contains("PluginImporter") {
                    mentions_plugin_importer = true;
                }
                if mentions_init_on_load && mentions_plugin_importer {
                    return true;
                }
            }
        }
        for plugin_dll in &asm.plugins {
            if !scanned_dlls.insert(plugin_dll.as_path()) {
                continue;
            }
            if dll_mentions_build_callbacks(
                plugin_dll,
                extra_markers,
                &mut mentions_init_on_load,
                &mut mentions_plugin_importer,
            ) {
                return true;
            }
        }
    }
    false
}

/// Returns `true` if any Editor-compatible precompiled plugin `.dll` in `plugins` mentions a build
/// callback interface/attribute (or `InitializeOnLoad` + `PluginImporter`).
pub fn editor_plugins_mention_build_callbacks(
    plugins: &[unbound_project::plugins::Plugin],
    extra_markers: &[&str],
) -> bool {
    let mut mentions_init_on_load = false;
    let mut mentions_plugin_importer = false;
    let mut scanned: HashSet<&Path> = HashSet::new();
    for p in plugins {
        if p.analyzer || !p.compatible_with("Editor") {
            continue;
        }
        if !scanned.insert(p.file.as_path()) {
            continue;
        }
        if dll_mentions_build_callbacks(
            &p.file,
            extra_markers,
            &mut mentions_init_on_load,
            &mut mentions_plugin_importer,
        ) {
            return true;
        }
    }
    false
}

pub fn ensure_managed_runtime(
    slot: &mut Option<unbound_host::ManagedRuntime>,
) -> Result<&unbound_host::ManagedRuntime> {
    if slot.is_none() {
        *slot = Some(unbound_host::ManagedRuntime::start()?);
    }
    Ok(slot.as_ref().expect("managed runtime initialized"))
}

fn parse_meta_guid(meta_text: &str) -> Option<Guid> {
    for line in meta_text.lines() {
        if let Some(rest) = line.trim().strip_prefix("guid:") {
            return Guid::parse(rest.trim());
        }
    }
    None
}

fn collect_scripts_by_assembly(
    project: &Project,
    graph: &unbound_project::assemblies::Graph,
) -> BTreeMap<String, Vec<serde_json::Value>> {
    let file_aliases = project.compat_guid_aliases_by_file();
    let mut scripts_by_asm: BTreeMap<String, Vec<serde_json::Value>> = BTreeMap::new();
    for graph_asm in &graph.assemblies {
        let mut entries = Vec::new();
        for src in &graph_asm.sources {
            let Some(stem) = src.file.file_stem().and_then(|s| s.to_str()) else {
                continue;
            };
            let meta_path = PathBuf::from(format!("{}.meta", src.file.display()));
            let Some(guid) = fs::read_to_string(&meta_path)
                .ok()
                .and_then(|t| parse_meta_guid(&t))
            else {
                continue;
            };
            let class = unbound_project::script_class::read_source_text(&src.file)
                .and_then(|text| unbound_project::script_class::script_class(&text, stem));
            let (namespace, class_name) = match class {
                Some((ns, name)) => (Some(ns), name),
                None => (None, stem.to_string()),
            };
            let primary_guid = guid.to_string();
            if let Some(aliases) = file_aliases
                .get(&src.file)
                .or_else(|| file_aliases.get(&unbound_project::landing(&src.file)))
            {
                for alias in aliases {
                    if alias != &primary_guid {
                        entries.push(json!({
                            "className": class_name,
                            "guid": alias,
                            "namespace": namespace,
                            "fileName": stem,
                        }));
                    }
                }
            }
            entries.push(json!({
                "className": class_name,
                "guid": primary_guid,
                "namespace": namespace,
                "fileName": stem,
            }));
        }
        scripts_by_asm.insert(graph_asm.name.clone(), entries);
    }
    scripts_by_asm
}

fn collect_packages_json(project: &Project) -> Vec<serde_json::Value> {
    project
        .packages
        .iter()
        .map(|p| {
            let source = match p.source {
                unbound_project::PackageSource::Registry
                | unbound_project::PackageSource::Unbound => 1,
                unbound_project::PackageSource::BuiltIn => 2,
                unbound_project::PackageSource::Embedded => 3,
                unbound_project::PackageSource::Local => 4,
                unbound_project::PackageSource::Git => 5,
                unbound_project::PackageSource::LocalTarball => 6,
            };
            json!({
                "name": p.name,
                "version": p.version,
                "source": source,
                "resolvedPath": p.root,
            })
        })
        .collect()
}

fn collect_native_plugin_view_paths(project: &Project) -> (Vec<PathBuf>, Vec<PathBuf>) {
    let libraries = project.native_plugin_libraries();
    let native_plugins = libraries
        .iter()
        .map(|(p, _)| unbound_runtime::view::to_view(project, p))
        .collect();
    let preloaded_native_plugins = libraries
        .iter()
        .filter(|(_, preloaded)| *preloaded)
        .map(|(p, _)| unbound_runtime::view::to_view(project, p))
        .collect();
    (native_plugins, preloaded_native_plugins)
}

#[allow(clippy::too_many_arguments)]
pub fn prepare_editor_build_callbacks(
    project: &Project,
    platform: &str,
    ios_sdk: Option<&str>,
    extra_markers: &[&str],
    run_build_callbacks: bool,
    no_build_callbacks: bool,
    skip_scripts: bool,
    runtime_slot: &mut Option<unbound_host::ManagedRuntime>,
) -> Result<PreparedBuildCallbacks> {
    if no_build_callbacks || (skip_scripts && !run_build_callbacks) {
        return Ok(PreparedBuildCallbacks::default());
    }

    let plugins = unbound_runtime::prepare_plugins(project);
    let graph_platform = match platform {
        "StandaloneWindows" => "StandaloneWindows64",
        other => other,
    };
    let graph =
        project.script_graph_with_plugins(CompileMode::EditorPlayMode, graph_platform, &plugins)?;
    let editor_plugin_dlls: Vec<PathBuf> = plugins
        .iter()
        .filter(|p| !p.analyzer && p.compatible_with("Editor"))
        .map(|p| p.file.clone())
        .collect();
    if graph.assemblies.is_empty() && editor_plugin_dlls.is_empty() {
        return Ok(PreparedBuildCallbacks::default());
    }

    if !run_build_callbacks
        && !graph_mentions_build_callbacks(&graph, extra_markers)
        && !editor_plugins_mention_build_callbacks(&plugins, extra_markers)
    {
        return Ok(PreparedBuildCallbacks::default());
    }

    let mut request = project.compile_request(
        &graph,
        CompileMode::EditorPlayMode,
        true,
        unbound_project::CodeOptimization::Debug,
    );
    request.path_map = unbound_runtime::view::compile_path_map(project);
    if request.assemblies.is_empty() && editor_plugin_dlls.is_empty() {
        return Ok(PreparedBuildCallbacks::default());
    }

    println!(
        "Discovering Editor {platform} build callbacks across {} assemblies...",
        request.assemblies.len()
    );
    let runtime = ensure_managed_runtime(runtime_slot)?;
    {
        let mut wired = NATIVE_API_WIRED
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        if !*wired {
            let _runtime_state = unbound_runtime::state::initialize(project)?;
            let api = CALLBACK_NATIVE_API.get_or_init(unbound_runtime::native_api::api);
            type InitNativeFn =
                unsafe extern "C" fn(*const unbound_runtime::native_api::NativeApi) -> i32;
            let init_fn: InitNativeFn = unsafe {
                runtime.function(
                    "Unbound.Host.BuildCallbacksHost, Unbound.Host",
                    "InitializeNative",
                )?
            };
            let rc = unsafe { init_fn(api as *const _) };
            if rc != 0 {
                bail!("BuildCallbacksHost.InitializeNative failed with code {rc}");
            }
            *wired = true;
        }
    }

    let facade_dir = unbound_project::cache_root()
        .join("facades")
        .join(project.version.to_string());
    let facades: serde_json::Value = runtime.call(
        "facades",
        &json!({
            "unityManagedEngineDir": project.install.managed_engine_dir(),
            "platformModules": project.install.platform_modules(),
            "outputDir": facade_dir,
        }),
    )?;

    let scripts_by_asm = collect_scripts_by_assembly(project, &graph);
    let packages_json = collect_packages_json(project);
    let view_dir = unbound_runtime::view::build(project).ok();
    let (native_plugins, preloaded_native_plugins) = collect_native_plugin_view_paths(project);

    let mut assembly_meta: BTreeMap<String, serde_json::Value> = BTreeMap::new();
    for graph_asm in &graph.assemblies {
        let unity_sources: Vec<String> = graph_asm
            .sources
            .iter()
            .map(|s| unbound_runtime::view::unity_path(project, &s.file))
            .collect();
        assembly_meta.insert(
            graph_asm.name.clone(),
            json!({
                "asmdef": graph_asm.asmdef.as_ref().map(|a| unbound_runtime::view::unity_path(project, a)),
                "editor": graph_asm.editor_only,
                "sources": unity_sources,
                "defines": graph_asm.defines,
                "references": graph_asm.references,
                "rootNamespace": graph_asm.root_namespace,
                "allowUnsafe": graph_asm.allow_unsafe,
                "responseFile": graph_asm.response_file.as_ref().map(|r| unbound_runtime::view::unity_path(project, &r.path)),
                "responseFileDefines": graph_asm.response_file.as_ref().map(|r| &r.defines),
            }),
        );
    }

    let prep: BuildCallbacksPrepareResponse = runtime.call(
        "prepare-build-callbacks",
        &json!({
            "compilation": request,
            "release": project.version.to_string(),
            "facadeDir": facades["outputDir"],
            "unboundDir": project.unbound_dir(),
            "workingDirectory": view_dir,
            "platform": platform,
            "iosSdk": ios_sdk,
            "nativePlugins": native_plugins,
            "preloadedNativePlugins": preloaded_native_plugins,
            "extraPlugins": editor_plugin_dlls,
            "scripts": scripts_by_asm,
            "assemblyMeta": assembly_meta,
            "packages": packages_json,
        }),
    )?;
    if prep.failed > 0 {
        for err in &prep.errors {
            eprintln!("  {err}");
        }
        bail!(
            "{} Editor assembly(s) failed to compile while preparing {platform} build callbacks",
            prep.failed
        );
    }

    if prep.initialized_count > 0
        || prep.preprocess_count > 0
        || prep.post_generate_gradle_count > 0
        || prep.postprocess_count > 0
    {
        println!(
            "Discovered Editor {platform} build callbacks: init_on_load={}, preprocess={}, post_generate_gradle={}, postprocess={}",
            prep.initialized_count,
            prep.preprocess_count,
            prep.post_generate_gradle_count,
            prep.postprocess_count
        );
    }

    Ok(PreparedBuildCallbacks {
        preprocess_count: prep.preprocess_count,
        post_generate_gradle_count: prep.post_generate_gradle_count,
        postprocess_count: prep.postprocess_count,
        excluded_plugins: prep.excluded_plugins,
    })
}

#[allow(clippy::too_many_arguments)]
pub fn invoke_build_callbacks_detailed(
    runtime: &unbound_host::ManagedRuntime,
    phase: &str,
    platform: &str,
    ios_sdk: Option<&str>,
    output_path: &Path,
    gradle_path: Option<&Path>,
    release: bool,
    aab: bool,
    total_size: u64,
    elapsed_ms: f64,
    succeeded: bool,
) -> Result<InvokeBuildCallbacksResult> {
    let resp: RunBuildCallbacksResponse = runtime
        .call(
            "run-build-callbacks",
            &json!({
                "phase": phase,
                "platform": platform,
                "iosSdk": ios_sdk,
                "outputPath": output_path,
                "gradlePath": gradle_path,
                "release": release,
                "aab": aab,
                "totalSize": total_size,
                "elapsedMs": elapsed_ms,
                "succeeded": succeeded,
            }),
        )
        .with_context(|| format!("invoking {platform} build callbacks ({phase})"))?;
    Ok(InvokeBuildCallbacksResult {
        invoked: resp.invoked,
        additional_streaming_assets: resp.additional_streaming_assets,
        excluded_plugins: resp.excluded_plugins,
        preloaded_assets: resp.preloaded_assets,
    })
}

#[allow(clippy::too_many_arguments)]
pub fn invoke_build_callbacks(
    runtime: &unbound_host::ManagedRuntime,
    phase: &str,
    platform: &str,
    ios_sdk: Option<&str>,
    output_path: &Path,
    gradle_path: Option<&Path>,
    release: bool,
    aab: bool,
    total_size: u64,
    elapsed_ms: f64,
    succeeded: bool,
) -> Result<Vec<String>> {
    Ok(invoke_build_callbacks_detailed(
        runtime,
        phase,
        platform,
        ios_sdk,
        output_path,
        gradle_path,
        release,
        aab,
        total_size,
        elapsed_ms,
        succeeded,
    )?
    .invoked)
}

/// Copies all additional StreamingAssets registered by `BuildPlayerProcessor.PrepareForBuild`
/// (`BuildPlayerContext.AddAdditionalPathToStreamingAssets`) into `streaming_assets_root`
/// (skipping `.meta` files and `AddressablesLink/`). Returns the number of files copied.
pub fn stage_additional_streaming_assets(
    entries: &[AdditionalStreamingAsset],
    streaming_assets_root: &Path,
) -> Result<usize> {
    let mut copied = 0usize;
    for entry in entries {
        if !entry.source_path.exists() {
            continue;
        }
        let target_base = if entry.target_relative_path.is_empty() {
            streaming_assets_root.to_path_buf()
        } else {
            let normalized = entry.target_relative_path.replace('\\', "/");
            let rel = Path::new(&normalized);
            let mut safe = true;
            for comp in rel.components() {
                if !matches!(
                    comp,
                    std::path::Component::Normal(_) | std::path::Component::CurDir
                ) {
                    safe = false;
                    break;
                }
            }
            if !safe {
                continue;
            }
            streaming_assets_root.join(rel)
        };
        if entry.source_path.is_file() {
            let dst = if entry.target_relative_path.is_empty() {
                match entry.source_path.file_name() {
                    Some(name) => target_base.join(name),
                    None => continue,
                }
            } else {
                target_base
            };
            if let Some(parent) = dst.parent() {
                fs::create_dir_all(parent)?;
            }
            fs::copy(&entry.source_path, &dst)?;
            copied += 1;
        } else if entry.source_path.is_dir() {
            for item in walkdir::WalkDir::new(&entry.source_path)
                .into_iter()
                .filter_map(|e| e.ok())
            {
                if !item.file_type().is_file() {
                    continue;
                }
                let p = item.path();
                if p.file_name()
                    .and_then(|n| n.to_str())
                    .is_some_and(|n| n.ends_with(".meta"))
                {
                    continue;
                }
                let Ok(rel) = p.strip_prefix(&entry.source_path) else {
                    continue;
                };
                let rel_str = rel.to_string_lossy().replace('\\', "/");
                if rel_str.starts_with("AddressablesLink/") {
                    continue;
                }
                let dst = target_base.join(rel);
                if let Some(parent) = dst.parent() {
                    fs::create_dir_all(parent)?;
                }
                fs::copy(p, &dst)?;
                copied += 1;
            }
        }
    }
    Ok(copied)
}

#[cfg(test)]
mod tests {
    use super::*;
    use unbound_project::assemblies::{Graph, ScriptAssembly, Source};

    fn graph_with_sources(dir: &Path, files: &[(&str, &str)]) -> Graph {
        fs::create_dir_all(dir).unwrap();
        let mut sources = Vec::new();
        for (name, body) in files {
            let p = dir.join(name);
            fs::write(&p, body).unwrap();
            sources.push(Source {
                file: p,
                path: format!("Assets/Editor/{name}"),
            });
        }
        Graph {
            assemblies: vec![ScriptAssembly {
                name: "Assembly-CSharp-Editor".to_string(),
                asmdef: None,
                predefined: None,
                sources,
                defines: Vec::new(),
                references: Vec::new(),
                plugins: Vec::new(),
                analyzers: Vec::new(),
                additional_files: Vec::new(),
                allow_unsafe: false,
                no_engine_references: false,
                editor_only: true,
                net_standard: false,
                root_namespace: String::new(),
                response_file: None,
            }],
            ..Graph::default()
        }
    }

    #[test]
    fn graph_mentions_build_callbacks_detects_preprocess_and_init_on_load_plugin_activators() {
        let dir =
            std::env::temp_dir().join(format!("unbound-build-cb-markers-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);

        let g_pre = graph_with_sources(
            &dir.join("pre"),
            &[("Pre.cs", "class Pre : IPreprocessBuildWithReport {}")],
        );
        assert!(graph_mentions_build_callbacks(&g_pre, &[]));

        let g_init_plugin = graph_with_sources(
            &dir.join("init_plugin"),
            &[
                ("Act.cs", "[InitializeOnLoad] class Act {}"),
                ("Helper.cs", "class H { void F(PluginImporter p) {} }"),
            ],
        );
        assert!(graph_mentions_build_callbacks(&g_init_plugin, &[]));

        // Negative control: plain [InitializeOnLoad] without PluginImporter or build callbacks.
        let g_init_only = graph_with_sources(
            &dir.join("init_only"),
            &[("Plain.cs", "[InitializeOnLoad] class Plain {}")],
        );
        assert!(!graph_mentions_build_callbacks(&g_init_only, &[]));

        // Negative control: [RuntimeInitializeOnLoadMethod] must NOT match Editor InitializeOnLoad.
        let g_runtime_init_and_plugin = graph_with_sources(
            &dir.join("runtime_init_plugin"),
            &[
                (
                    "RuntimeInit.cs",
                    "[RuntimeInitializeOnLoadMethod] static void Boot() {}",
                ),
                ("Helper.cs", "class H { void F(PluginImporter p) {} }"),
            ],
        );
        assert!(!graph_mentions_build_callbacks(
            &g_runtime_init_and_plugin,
            &[]
        ));

        let g_gradle = graph_with_sources(
            &dir.join("gradle"),
            &[(
                "Gradle.cs",
                "class G : IPostGenerateGradleAndroidProject {}",
            )],
        );
        assert!(!graph_mentions_build_callbacks(&g_gradle, &[]));
        assert!(graph_mentions_build_callbacks(
            &g_gradle,
            &["IPostGenerateGradleAndroidProject"]
        ));

        let _ = fs::remove_dir_all(&dir);
    }

    /// Builds a minimal valid PE32 (or PE32+ when `pe64`) managed DLL whose CLI `#Strings` heap
    /// contains `strings` as NUL-terminated UTF-8 entries.
    fn write_test_managed_dll(path: &Path, pe64: bool, strings: &[&str]) {
        let mut heap = vec![0u8];
        for s in strings {
            heap.extend_from_slice(s.as_bytes());
            heap.push(0);
        }

        // Metadata root ("BSJB") with one "#Strings" stream right after header.
        let mut meta = Vec::new();
        meta.extend_from_slice(b"BSJB");
        meta.extend_from_slice(&1u16.to_le_bytes()); // major
        meta.extend_from_slice(&1u16.to_le_bytes()); // minor
        meta.extend_from_slice(&0u32.to_le_bytes()); // reserved
        let ver = b"v4.0.30319\0\0"; // 12 bytes, already 4-byte aligned
        meta.extend_from_slice(&(ver.len() as u32).to_le_bytes());
        meta.extend_from_slice(ver);
        meta.extend_from_slice(&0u16.to_le_bytes()); // flags
        meta.extend_from_slice(&1u16.to_le_bytes()); // 1 stream
        // Stream header: offset (4) + size (4) + "#Strings\0" padded to 12 bytes = 20 bytes
        let strings_offset = (meta.len() + 20) as u32;
        meta.extend_from_slice(&strings_offset.to_le_bytes());
        meta.extend_from_slice(&(heap.len() as u32).to_le_bytes());
        meta.extend_from_slice(b"#Strings\0\0\0\0");
        meta.extend_from_slice(&heap);

        let pe_offset: usize = 0x80;
        let optional_size: usize = if pe64 { 240 } else { 224 };
        let section_raw: u32 = 0x200;
        let section_rva: u32 = 0x2000;
        let cli_rva: u32 = section_rva;
        let meta_rva: u32 = section_rva + 72;

        let mut section_data = vec![0u8; 72];
        section_data[0..4].copy_from_slice(&72u32.to_le_bytes()); // cb
        section_data[8..12].copy_from_slice(&meta_rva.to_le_bytes());
        section_data[12..16].copy_from_slice(&(meta.len() as u32).to_le_bytes());
        section_data.extend_from_slice(&meta);

        let mut pe = vec![0u8; section_raw as usize + section_data.len()];
        pe[0..2].copy_from_slice(b"MZ");
        pe[60..64].copy_from_slice(&(pe_offset as u32).to_le_bytes());
        pe[pe_offset..pe_offset + 4].copy_from_slice(b"PE\0\0");
        pe[pe_offset + 6..pe_offset + 8].copy_from_slice(&1u16.to_le_bytes()); // 1 section
        pe[pe_offset + 20..pe_offset + 22].copy_from_slice(&(optional_size as u16).to_le_bytes());

        let opt = pe_offset + 24;
        let magic: u16 = if pe64 { 0x20b } else { 0x10b };
        let dir_offset: usize = if pe64 { 112 } else { 96 };
        pe[opt..opt + 2].copy_from_slice(&magic.to_le_bytes());
        let cli_dir = opt + dir_offset + 14 * 8;
        pe[cli_dir..cli_dir + 4].copy_from_slice(&cli_rva.to_le_bytes());
        pe[cli_dir + 4..cli_dir + 8].copy_from_slice(&72u32.to_le_bytes());

        let sec_hdr = opt + optional_size;
        pe[sec_hdr..sec_hdr + 5].copy_from_slice(b".text");
        pe[sec_hdr + 8..sec_hdr + 12].copy_from_slice(&(section_data.len() as u32).to_le_bytes());
        pe[sec_hdr + 12..sec_hdr + 16].copy_from_slice(&section_rva.to_le_bytes());
        pe[sec_hdr + 16..sec_hdr + 20].copy_from_slice(&(section_data.len() as u32).to_le_bytes());
        pe[sec_hdr + 20..sec_hdr + 24].copy_from_slice(&section_raw.to_le_bytes());

        pe[section_raw as usize..].copy_from_slice(&section_data);
        fs::write(path, &pe).unwrap();
    }

    #[test]
    fn dll_mentions_build_callbacks_scans_precompiled_editor_dlls() {
        let dir = std::env::temp_dir().join(format!("unbound-build-cb-dll-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();

        let proc_dll = dir.join("EditorProcessor.dll");
        write_test_managed_dll(
            &proc_dll,
            false,
            &["MyCustomProcessor", "BuildPlayerProcessor"],
        );
        let mut init = false;
        let mut plugin = false;
        assert!(dll_mentions_build_callbacks(
            &proc_dll,
            &[],
            &mut init,
            &mut plugin
        ));

        let pre_dll = dir.join("Preprocess64.dll");
        write_test_managed_dll(&pre_dll, true, &["IPreprocessBuildWithReport"]);
        assert!(dll_mentions_build_callbacks(
            &pre_dll,
            &[],
            &mut init,
            &mut plugin
        ));

        let attr_dll = dir.join("PostAttr.dll");
        write_test_managed_dll(&attr_dll, false, &["PostProcessBuildAttribute"]);
        assert!(dll_mentions_build_callbacks(
            &attr_dll,
            &[],
            &mut init,
            &mut plugin
        ));

        let gradle_dll = dir.join("GradleOnly.dll");
        write_test_managed_dll(&gradle_dll, false, &["IPostGenerateGradleAndroidProject"]);
        assert!(!dll_mentions_build_callbacks(
            &gradle_dll,
            &[],
            &mut init,
            &mut plugin
        ));
        assert!(dll_mentions_build_callbacks(
            &gradle_dll,
            &["IPostGenerateGradleAndroidProject"],
            &mut init,
            &mut plugin
        ));

        // Positive control: InitializeOnLoadAttribute + PluginImporter in a precompiled DLL.
        let init_plugin_dll = dir.join("PluginActivator.dll");
        write_test_managed_dll(
            &init_plugin_dll,
            false,
            &["InitializeOnLoadAttribute", "PluginImporter"],
        );
        let mut g_dll = Graph::default();
        g_dll.assemblies.push(ScriptAssembly {
            name: "Assembly-CSharp-Editor".to_string(),
            asmdef: None,
            predefined: None,
            sources: Vec::new(),
            defines: Vec::new(),
            references: Vec::new(),
            plugins: vec![init_plugin_dll.clone()],
            analyzers: Vec::new(),
            additional_files: Vec::new(),
            allow_unsafe: false,
            no_engine_references: false,
            editor_only: true,
            net_standard: false,
            root_namespace: String::new(),
            response_file: None,
        });
        assert!(graph_mentions_build_callbacks(&g_dll, &[]));

        // Negative controls: plain DLL, non-PE bytes, RuntimeInitializeOnLoadMethodAttribute + PluginImporter,
        // and InitializeOnLoadAttribute without PluginImporter.
        let plain_dll = dir.join("Plain.dll");
        write_test_managed_dll(&plain_dll, false, &["SomeHelper", "MyWindow"]);
        let not_pe = dir.join("Native.dll");
        fs::write(&not_pe, b"not a PE image at all").unwrap();
        let runtime_init_dll = dir.join("RuntimeInit.dll");
        write_test_managed_dll(
            &runtime_init_dll,
            false,
            &["RuntimeInitializeOnLoadMethodAttribute", "PluginImporter"],
        );
        let init_only_dll = dir.join("InitOnly.dll");
        write_test_managed_dll(&init_only_dll, false, &["InitializeOnLoadAttribute"]);

        for neg in [&plain_dll, &not_pe, &runtime_init_dll, &init_only_dll] {
            g_dll.assemblies[0].plugins = vec![neg.clone()];
            assert!(
                !graph_mentions_build_callbacks(&g_dll, &[]),
                "expected negative control {} not to match",
                neg.display()
            );
        }

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn stage_additional_streaming_assets_copies_directories_and_rejects_traversal() {
        let dir = std::env::temp_dir().join(format!("unbound-stage-sa-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        let src_aa = dir.join("src_aa");
        let dst_sa = dir.join("dst_sa");
        fs::create_dir_all(src_aa.join("Android")).unwrap();
        fs::write(src_aa.join("settings.json"), b"{\"ok\":true}").unwrap();
        fs::write(src_aa.join("Android/test.bundle"), b"UnityFS").unwrap();

        let copied = stage_additional_streaming_assets(
            &[
                AdditionalStreamingAsset {
                    source_path: src_aa.clone(),
                    target_relative_path: "aa".to_string(),
                },
                AdditionalStreamingAsset {
                    source_path: src_aa.join("settings.json"),
                    target_relative_path: r"win\sub\settings.json".to_string(),
                },
                AdditionalStreamingAsset {
                    source_path: src_aa.clone(),
                    target_relative_path: "../escape".to_string(),
                },
                AdditionalStreamingAsset {
                    source_path: src_aa.clone(),
                    target_relative_path: r"..\escape_win".to_string(),
                },
            ],
            &dst_sa,
        )
        .unwrap();
        assert_eq!(copied, 3);
        assert!(dst_sa.join("aa/settings.json").is_file());
        assert!(dst_sa.join("aa/Android/test.bundle").is_file());
        assert!(dst_sa.join("win/sub/settings.json").is_file());
        assert!(!dir.join("escape").exists());
        assert!(!dir.join("escape_win").exists());
        assert!(!dst_sa.join(r"..\escape_win").exists());

        let _ = fs::remove_dir_all(&dir);
    }
}
