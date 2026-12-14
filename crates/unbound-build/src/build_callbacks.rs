//! Shared Editor build-callback preparation and invocation helpers for mobile builds
//! (`build_ios` and `build_android`).
use anyhow::{Context, Result, bail};
use serde::Deserialize;
use serde_json::json;
use std::collections::BTreeMap;
use std::fs;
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

/// Common build-callback markers scanned in Editor C# source files to decide whether Editor
/// assemblies need to be compiled and loaded for build callbacks.
pub const COMMON_BUILD_CALLBACK_MARKERS: &[&str] = &[
    "IPreprocessBuildWithReport",
    "IPreprocessBuild",
    "IPostprocessBuildWithReport",
    "IPostprocessBuild",
    "PostProcessBuild",
];

#[derive(Debug, Default)]
pub struct PreparedBuildCallbacks {
    pub preprocess_count: usize,
    pub post_generate_gradle_count: usize,
    pub postprocess_count: usize,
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
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RunBuildCallbacksResponse {
    #[serde(default)]
    invoked: Vec<String>,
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

/// Returns `true` if any source file in `graph` references a build callback interface/attribute
/// or uses Editor `[InitializeOnLoad]` / `[InitializeOnLoadMethod]` alongside `PluginImporter`
/// to dynamically configure platform plugins.
pub fn graph_mentions_build_callbacks(
    graph: &unbound_project::assemblies::Graph,
    extra_markers: &[&str],
) -> bool {
    let mut mentions_init_on_load = false;
    let mut mentions_plugin_importer = false;
    for asm in &graph.assemblies {
        for src in &asm.sources {
            if let Ok(content) = fs::read_to_string(&src.file) {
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
    graph: &unbound_project::assemblies::Graph,
) -> BTreeMap<String, Vec<serde_json::Value>> {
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
            let class = fs::read_to_string(&src.file)
                .ok()
                .and_then(|text| unbound_project::script_class::script_class(&text, stem));
            let (namespace, class_name) = match class {
                Some((ns, name)) => (Some(ns), name),
                None => (None, stem.to_string()),
            };
            entries.push(json!({
                "className": class_name,
                "guid": guid.to_string(),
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
                unbound_project::PackageSource::Registry => 1,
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
    let graph =
        project.script_graph_with_plugins(CompileMode::EditorPlayMode, platform, &plugins)?;
    if graph.assemblies.is_empty() {
        return Ok(PreparedBuildCallbacks::default());
    }

    if !run_build_callbacks && !graph_mentions_build_callbacks(&graph, extra_markers) {
        return Ok(PreparedBuildCallbacks::default());
    }

    let mut request = project.compile_request(
        &graph,
        CompileMode::EditorPlayMode,
        true,
        unbound_project::CodeOptimization::Debug,
    );
    request.path_map = unbound_runtime::view::compile_path_map(project);
    if request.assemblies.is_empty() {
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

    let scripts_by_asm = collect_scripts_by_assembly(&graph);
    let packages_json = collect_packages_json(project);
    let view_dir = unbound_runtime::view::build(project).ok();
    let (native_plugins, preloaded_native_plugins) = collect_native_plugin_view_paths(project);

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
            "scripts": scripts_by_asm,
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
    Ok(resp.invoked)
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
}
