use crate::ProjectArgs;
use anyhow::{Context, Result};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{
    collections::{BTreeMap, BTreeSet},
    path::{Path, PathBuf},
    time::Instant,
};
use unbound_compat::CompileMode;
use unbound_project::Project;

fn open(args: &ProjectArgs) -> Result<Project> {
    Project::open(&args.project)
}

/// The `Packages/packages-lock.json` the Package Manager writes when a project has none (unless
/// the manifest turns the lock off), when every package resolved: a lock missing one would hold
/// the project to what Unbound found.
fn write_package_lock(project: &Project) {
    let packages = project.root.join("Packages");
    let lock = packages.join("packages-lock.json");
    if lock.exists() || !packages.join("manifest.json").exists() {
        return;
    }
    let disabled = std::fs::read(packages.join("manifest.json"))
        .ok()
        .and_then(|bytes| serde_json::from_slice::<serde_json::Value>(&bytes).ok())
        .is_some_and(|manifest| manifest["enableLockFile"] == serde_json::Value::Bool(false));
    if disabled {
        return;
    }
    if !project.missing_packages.is_empty() || !project.inexact_packages.is_empty() {
        tracing::warn!(
            "Packages/packages-lock.json is not written: some packages did not resolve as the manifest asks"
        );
        return;
    }
    if project
        .packages
        .iter()
        .any(|p| p.source == unbound_project::PackageSource::Unbound)
        || !project.unreplaced_unity_packages.is_empty()
    {
        tracing::warn!(
            "Packages/packages-lock.json is not written: com.unbound.* package provider replacement is active"
        );
        return;
    }
    match unbound_project::packages::lock_text(
        &project.root,
        &project.packages,
        &project.package_feature_lock,
    ) {
        Ok(Some(text)) => {
            if let Err(e) = std::fs::write(&lock, text) {
                tracing::warn!("writing {}: {e}", lock.display());
            }
        }
        Ok(None) => tracing::warn!(
            "Packages/packages-lock.json is not written: Unbound does not record Git, tarball, or com.unbound.* packages there"
        ),
        Err(e) => tracing::warn!("Packages/packages-lock.json is not written: {e:#}"),
    }
}

/// The directory Unbound was started in: the game's host makes the process's working directory
/// the project view while the game runs.
static START_DIRECTORY: std::sync::OnceLock<PathBuf> = std::sync::OnceLock::new();

/// Records the directory Unbound was started in; call before any game runs.
pub(crate) fn remember_start_directory() {
    if let Ok(dir) = std::env::current_dir() {
        let _ = START_DIRECTORY.set(dir);
    }
}

fn start_directory() -> Result<PathBuf> {
    match START_DIRECTORY.get() {
        Some(dir) => Ok(dir.clone()),
        None => Ok(std::env::current_dir()?),
    }
}

/// A path given on the command line: a relative one is relative to the directory Unbound was
/// started in, not to the directory the game runs in.
fn from_current_dir(path: &Path) -> Result<PathBuf> {
    Ok(if path.is_absolute() {
        path.to_path_buf()
    } else {
        start_directory()?.join(path)
    })
}

/// Opens the project as the Editor opens it for editing or playing: what the Editor writes then
/// is written (the version file's build revision, a `.meta` for each new file and folder of the
/// project's own assets). Tools that only read the project (`info`, `doctor`, ...) use [`open`].
fn open_in_editor(args: &ProjectArgs) -> Result<Project> {
    open_in_editor_with_options(args, &unbound_project::OpenOptions::default())
}

fn open_in_editor_with_options(
    args: &ProjectArgs,
    options: &unbound_project::OpenOptions,
) -> Result<Project> {
    let total_start = Instant::now();
    let project = Project::open_with_options(&args.project, options)?;
    let open_elapsed = total_start.elapsed();
    if options.read_only {
        return Ok(project);
    }
    // What the Editor writes when it opens a project is measured for 6000.0 only.
    if unbound_compat::MeasuredFamily::of(project.version).is_none() {
        tracing::warn!(
            "Unity {} is not a measured release: Unbound writes no .meta, lock or version file for this project",
            project.version
        );
        return Ok(project);
    }
    if let Err(e) = project.complete_version_file() {
        tracing::warn!("ProjectSettings/ProjectVersion.txt is not completed: {e:#}");
    }
    write_package_lock(&project);
    let meta_start = Instant::now();
    let context = unbound_assets::new_meta::MetaContext::for_install(
        &unbound_project::install::playback_engines(&project.install.data),
    )
    .with_mode_2d(project.settings.tier_defaults.mode_2d);
    let imported = unbound_assets::new_meta::import_roots(
        &project.editable_roots(),
        &context,
        unbound_project::assetdb::is_hidden,
        // The project's ScriptedImporters are known once its scripts compile: their files' .meta
        // are written then (the runtime's scripted-importers).
        &unbound_assets::new_meta::no_project_importers,
    );
    let meta_elapsed = meta_start.elapsed();
    if !imported.written.is_empty() {
        tracing::info!(
            "imported {} new assets (their .meta files written)",
            imported.written.len()
        );
        unbound_runtime::state::record_startup_new_metas(
            imported
                .written
                .iter()
                .map(|meta| meta.with_extension(""))
                .collect(),
        );
    }
    tracing::info!(
        "opened project in {:.2?} (open={:.2?}, meta_scan={:.2?})",
        total_start.elapsed(),
        open_elapsed,
        meta_elapsed,
    );
    Ok(project)
}

pub(crate) fn mode(args: &ProjectArgs) -> CompileMode {
    if args.player {
        CompileMode::Player
    } else {
        CompileMode::EditorPlayMode
    }
}

/// How shaders compile and where they are: the project, its packages, then Unity's built-in
/// shaders (downloaded once; without them, built-in shaders draw with the error shader). Programs
/// are cached under the global cache.
fn shader_setup(
    project: &Project,
    target: &str,
) -> (unbound_shaders::Settings, Vec<PathBuf>, Vec<PathBuf>) {
    let v = project.version;
    let mut project_roots = vec![project.assets.clone()];
    project_roots.extend(project.packages.iter().map(|p| p.root.clone()));
    // ShaderLab that importers generate (Shader Graph) while the game runs.
    let generated = unbound_runtime::shader_declarations::generated_shaders(&project.root);
    let _ = std::fs::create_dir_all(&generated);
    project_roots.push(generated);
    let mut cg_includes = project.install.data.join("CGIncludes");
    let builtin_roots = match project.builtin_shaders() {
        Ok(builtin) => {
            if !cg_includes.join("UnityCG.cginc").is_file() {
                cg_includes = builtin.cg_includes();
            }
            let mut roots = builtin.shader_roots();
            // UI Toolkit's shaders, whose sources the archive lacks.
            match unbound_assets::builtin_shaders::write_generated(
                &project.install.data,
                &unbound_project::cache_root(),
                &v.to_string(),
            ) {
                Ok(dir) => roots.push(dir),
                Err(e) => tracing::warn!("UI Toolkit's built-in shaders are not available: {e:#}"),
            }
            roots
        }
        Err(e) => {
            tracing::warn!(
                "Unity's built-in shaders are not available, so materials using them draw with the error shader: {e:#}"
            );
            Vec::new()
        }
    };
    let settings = shader_settings(
        project,
        target,
        Some(cg_includes),
        Some(unbound_project::cache_root().join("shaders")),
    );
    (settings, project_roots, builtin_roots)
}

/// How the project's shader programs are preprocessed and compiled (reads nothing).
fn shader_settings(
    project: &Project,
    target: &str,
    cg_includes: Option<PathBuf>,
    cache_dir: Option<PathBuf>,
) -> unbound_shaders::Settings {
    unbound_runtime::shader_declarations::shader_settings(project, target, cg_includes, cache_dir)
}

/// Chooses the run's graphics device once, before anything compiles shaders or draws (see
/// `unbound_compat::graphics`): the forced one, the project's list, the Editor's default. A
/// windowed run tries each device's GPU backend; a headless one draws nothing and takes the
/// first candidate.
fn choose_graphics_device(
    project: &Project,
    forced: Option<unbound_compat::GraphicsDevice>,
    windowed: bool,
    force_gfx_mt: bool,
) -> Result<unbound_compat::GraphicsDevice> {
    let request = project.settings.device_request(forced);
    let os = unbound_compat::HostOs::current();
    if let Some(forced) = forced.filter(|_| !os.honours_device_requests()) {
        tracing::warn!(
            "the {forced} graphics device is not started: this OS's Editor runs {} whatever is forced",
            os.default_devices()[0]
        );
    }
    let device = unbound_compat::select_device(&request, os, |d| {
        let starts = !windowed || unbound_app::start_device_with_forced(d, forced == Some(d));
        if !starts {
            tracing::warn!("the {d} graphics device did not start; trying the next one");
        }
        starts
    })
    .map_err(anyhow::Error::msg)?;
    // `-force-gfx-mt`: what the measured Editor makes of it on this device, else a failure.
    let forced_threading = if force_gfx_mt {
        let (mode, warning) = unbound_compat::forced_multithreading(project.version, device)
            .map_err(anyhow::Error::msg)?;
        if let Some(warning) = warning {
            tracing::warn!("{warning}");
        }
        if windowed {
            tracing::warn!(
                "multithreaded rendering is measured for the batchmode Editor: this windowed run \
                 renders as it does"
            );
        }
        Some(mode)
    } else {
        None
    };
    unbound_runtime::graphics_device::set(device);
    if let Some(mode) = forced_threading {
        unbound_runtime::graphics_device::set_forced_threading(mode);
    }
    unbound_app::backend::set_forced_multithreading(
        forced_threading == Some(unbound_compat::RenderingThreadingMode::MultiThreaded),
    );
    unbound_app::provide_plugin_interfaces(device);
    match forced_threading {
        Some(mode) => tracing::info!(
            "graphics device: {device} (rendering threading mode {})",
            mode.name()
        ),
        None => tracing::info!("graphics device: {device}"),
    }
    Ok(device)
}

pub fn shaders(args: &ProjectArgs, builtin: bool) -> Result<()> {
    let start = Instant::now();
    let project = open(args)?;
    let target = args.resolved_target();
    let (settings, project_roots, builtin_roots) = shader_setup(&project, &target);
    let rules = unbound_runtime::shader_declarations::selection_rules(
        unbound_compat::ShaderKeywordRules::for_release(project.version),
    );
    let names = if builtin {
        let mut all = unbound_shaders::shaderlab::ShaderIndex::scan_with(
            &project_roots,
            rules,
            Some(unbound_project::is_unbound_dir),
        )
        .names();
        all.extend(
            unbound_shaders::shaderlab::ShaderIndex::scan_for(&builtin_roots, rules).names(),
        );
        all.sort();
        all.dedup();
        all
    } else {
        unbound_shaders::shaderlab::ShaderIndex::scan_with(
            &project_roots,
            rules,
            Some(unbound_project::is_unbound_dir),
        )
        .names()
    };
    let mut roots = project_roots;
    roots.extend(builtin_roots);
    let mut index = unbound_shaders::shaderlab::ShaderIndex::scan_with(
        &roots,
        rules,
        Some(unbound_project::is_unbound_dir),
    );
    let active_pipeline =
        unbound_build::shader_precompile::detect_active_pipeline_for_project(&project);
    if !active_pipeline.is_empty() {
        index.set_pipeline(&active_pipeline);
    }
    let mut resolver = unbound_shaders::materials::Resolver::new(index);
    let mut compiler = unbound_shaders::ShaderCompiler::new(settings)?;
    let (mut good, mut bad) = (0, 0);
    for name in &names {
        let material = unbound_runtime::render_protocol::owned::Material {
            shader: name.clone(),
            ..Default::default()
        };
        let resolved = resolver.resolve(&material);
        if resolved.shader != *name {
            println!("fallback  {name}: draws as `{}`", resolved.shader);
        }
        // The variant a material without keywords draws, per pass.
        let selected_passes = select_cli_passes(&resolved, &active_pipeline);
        if selected_passes.is_empty() {
            println!("nothing   {name}: no pass draws in forward rendering");
            continue;
        }
        let (summary, failures) = compile_resolved_passes(&mut compiler, &selected_passes);
        if failures.is_empty() {
            good += 1;
            println!("compiled  {name} ({})", summary.join("; "));
        } else {
            bad += 1;
            println!("FAILED    {name}: {}", failures.join("; "));
        }
    }
    println!(
        "{} shaders: {good} compile, {bad} do not ({:.2?})",
        names.len(),
        start.elapsed()
    );
    Ok(())
}

/// Selects the forward-rendering passes to validate in `unbound shaders`.
/// Built-in RP projects use `resolved.passes`; URP projects also include
/// `UniversalForward`, `UniversalForwardOnly`, `Universal2D`, and `SRPDefaultUnlit` passes.
fn select_cli_passes<'a>(
    resolved: &'a unbound_shaders::materials::ResolvedMaterial,
    active_pipeline: &str,
) -> Vec<&'a unbound_shaders::materials::ResolvedPass> {
    if active_pipeline != "UniversalPipeline" {
        return resolved.passes.iter().collect();
    }
    let mut out = Vec::new();
    for (info, pass) in resolved.lab.passes.iter().zip(&resolved.all) {
        let Ok(rp) = pass else { continue };
        let mode = info
            .states
            .tags
            .get("LightMode")
            .map(String::as_str)
            .unwrap_or("");
        let is_urp_draw = mode.is_empty()
            || mode.eq_ignore_ascii_case("UniversalForward")
            || mode.eq_ignore_ascii_case("UniversalForwardOnly")
            || mode.eq_ignore_ascii_case("Universal2D")
            || mode.eq_ignore_ascii_case("SRPDefaultUnlit")
            || mode.eq_ignore_ascii_case("ForwardBase");
        if is_urp_draw {
            out.push(rp);
        }
    }
    if out.is_empty() {
        out.extend(resolved.passes.iter());
    }
    out
}

/// Compiles each selected pass for `unbound shaders`, skipping `GrabPass` entries
/// (which copy the framebuffer rather than running a shader program).
fn compile_resolved_passes(
    compiler: &mut unbound_shaders::ShaderCompiler,
    passes: &[&unbound_shaders::materials::ResolvedPass],
) -> (Vec<String>, Vec<String>) {
    let mut summary = Vec::new();
    let mut failures = Vec::new();
    for (i, pass) in passes.iter().enumerate() {
        if let Some(grab) = &pass.grab {
            summary.push(format!("grab {grab}"));
            continue;
        }
        match compiler.compile(&pass.program, &[], false) {
            Ok(program) => summary.push(format!(
                "{} uniforms, {} textures",
                program.uniforms.len(),
                program.textures.len() + program.main_texture as usize
            )),
            Err(e) => {
                // glslang's messages follow on their own lines.
                let reason = format!("{e:#}").replace('\n', "\n            ");
                failures.push(format!("pass {i}: {reason}"));
            }
        }
    }
    (summary, failures)
}

pub fn info(args: &ProjectArgs) -> Result<()> {
    let start = Instant::now();
    let project = Project::open_with_options(
        &args.project,
        &unbound_project::OpenOptions {
            allow_unreplaced_unity: true,
            ..Default::default()
        },
    )?;
    println!("project   {}", project.root.display());
    println!("unity     {}", project.version);
    println!(
        "profile   {}{}",
        project.profile.data.family,
        if project.profile.approximate {
            " (nearest)"
        } else {
            ""
        }
    );
    println!("install   {}", project.install.data.display());
    // The installation's platform modules, by the names a texture's settings give them: which
    // per-platform entries the Editor and Unbound write into a texture's .meta.
    let modules = unbound_assets::new_meta::MetaContext::for_install(
        &unbound_project::install::playback_engines(&project.install.data),
    )
    .platforms;
    println!("modules   {}", modules.join(","));
    println!("provider  {}", project.package_policy.provider);
    if !project.package_policy.overrides.is_empty() {
        let list = unbound_project::PackagePolicy::format_overrides_list(
            &project.package_policy.overrides,
        );
        println!("overrides {list}");
    }
    println!(
        "packages  {} resolved, {} missing",
        project.packages.len(),
        project.missing_packages.len()
    );
    for pkg in &project.packages {
        if let Some(orig) = &pkg.replaces {
            let asked = pkg
                .replaced_requested_version
                .as_deref()
                .unwrap_or_else(|| pkg.compat_version_or_version());
            println!("  {orig} ({asked}) -> {} ({})", pkg.name, pkg.version);
        }
    }
    for unreplaced in &project.unreplaced_unity_packages {
        println!(
            "  unreplaced {} ({}, major.minor {}): {}",
            unreplaced.name,
            unreplaced.requested_version,
            unreplaced.requested_major_minor,
            unreplaced.reason
        );
    }
    for (name, version, source) in &project.missing_packages {
        println!("  missing {name} {version} ({source})");
    }
    let db = project.asset_db();
    println!("assets    {} ({} problems)", db.len(), db.problems.len());
    for problem in db.problems.iter().take(10) {
        println!("  {problem}");
    }
    println!(
        "scenes    {}",
        project
            .settings
            .build_scenes
            .iter()
            .map(|s| s.path.as_str())
            .collect::<Vec<_>>()
            .join(", ")
    );
    println!("took      {:.2?}", start.elapsed());
    Ok(())
}

pub fn graph(args: &ProjectArgs, as_json: bool, compare_bee: Option<&Path>) -> Result<()> {
    let start = Instant::now();
    let project = open(args)?;
    let target = args.resolved_target();
    let graph = project.script_graph(mode(args), &target)?;
    let took = start.elapsed();
    for warning in &graph.warnings {
        tracing::warn!("{warning}");
    }
    if as_json {
        let list: Vec<Value> = graph
            .assemblies
            .iter()
            .map(|a| {
                json!({
                    "name": a.name,
                    "editorOnly": a.editor_only,
                    "sources": a.sources.iter().map(|s| &s.path).collect::<Vec<_>>(),
                    "defines": a.defines,
                    "references": a.references,
                    "plugins": a.plugins,
                })
            })
            .collect();
        println!("{}", serde_json::to_string_pretty(&list)?);
    } else if compare_bee.is_none() {
        for a in &graph.assemblies {
            println!(
                "{:<60} {:>5} files {:>3} refs {:>3} plugins{}",
                a.name,
                a.sources.len(),
                a.references.len(),
                a.plugins.len(),
                if a.editor_only { "  [editor]" } else { "" }
            );
        }
        let files: usize = graph.assemblies.iter().map(|a| a.sources.len()).sum();
        println!(
            "{} assemblies, {files} files in {took:.2?}",
            graph.assemblies.len()
        );
    }
    if let Some(bee) = compare_bee {
        compare_with_bee(&project, &graph, bee)?;
    }
    Ok(())
}

/// Reports every difference between our graph and the Editor's own record of the same project.
fn compare_with_bee(project: &Project, graph: &unbound_project::Graph, bee: &Path) -> Result<()> {
    let data: Value =
        serde_json::from_slice(&std::fs::read(bee).context("reading the Bee record")?)?;
    let data = &data["ScriptCompilationBuildProgram.Data.ScriptCompilationData"];
    let assemblies = data["Assemblies"].as_array().context("no Assemblies")?;
    let names: Vec<&str> = assemblies
        .iter()
        .map(|a| a["Name"].as_str().unwrap_or(""))
        .collect();
    let theirs: BTreeMap<&str, &Value> = names.iter().copied().zip(assemblies.iter()).collect();
    let ours: BTreeMap<&str, &unbound_project::ScriptAssembly> = graph
        .assemblies
        .iter()
        .map(|a| (a.name.as_str(), a))
        .collect();

    let mut differences = 0;
    for name in theirs.keys() {
        if !ours.contains_key(name) {
            println!("only in Unity: {name}");
            differences += 1;
        }
    }
    for name in ours.keys() {
        if !theirs.contains_key(name) {
            println!("only in Unbound: {name}");
            differences += 1;
        }
    }
    let file_name = |p: &str| p.rsplit('/').next().unwrap_or(p).to_string();
    let engine_modules: Vec<String> =
        unbound_project::compile::glob_dlls(&project.install.managed_engine_dir(), "UnityEngine")
            .iter()
            .map(|p| file_name(&p.to_string_lossy()))
            .collect();
    for (name, unity) in &theirs {
        let Some(ours) = ours.get(name) else { continue };
        let their_sources: BTreeSet<String> = unity["SourceFiles"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(Value::as_str)
            .map(String::from)
            .collect();
        let our_sources: BTreeSet<String> = ours.sources.iter().map(|s| s.path.clone()).collect();
        report(
            name,
            "source",
            &their_sources,
            &our_sources,
            &mut differences,
        );

        let their_defines: BTreeSet<String> = unity["Defines"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(Value::as_str)
            .map(String::from)
            .collect();
        let our_defines: BTreeSet<String> = ours.defines.iter().cloned().collect();
        report(
            name,
            "define",
            &their_defines,
            &our_defines,
            &mut differences,
        );

        let their_refs: BTreeSet<String> = unity["References"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(|i| names.get(i.as_u64()? as usize).map(|s| s.to_string()))
            .collect();
        let our_refs: BTreeSet<String> = ours.references.iter().cloned().collect();
        report(name, "reference", &their_refs, &our_refs, &mut differences);

        // Plugins: Unity lists engine and BCL references too; compare the project's DLLs only.
        let root = project.root.to_string_lossy().to_string();
        let their_plugins: BTreeSet<String> = unity["PrebuiltReferences"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(Value::as_str)
            .filter(|p| {
                p.starts_with("Assets/") || p.starts_with("Packages/") || p.starts_with(&root)
            })
            .map(file_name)
            .collect();
        let our_plugins: BTreeSet<String> = ours
            .plugins
            .iter()
            .map(|p| file_name(&p.to_string_lossy()))
            .collect();
        report(
            name,
            "plugin",
            &their_plugins,
            &our_plugins,
            &mut differences,
        );

        // Engine modules (`Managed/UnityEngine/UnityEngine*.dll`): every one for an Editor-only
        // assembly, else the ones the build target and the project's packages have.
        let is_engine_module = |p: &str| {
            p.contains("/Managed/UnityEngine/") && file_name(p).starts_with("UnityEngine")
        };
        let their_modules: BTreeSet<String> = unity["PrebuiltReferences"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(Value::as_str)
            .filter(|p| is_engine_module(p))
            .map(file_name)
            .collect();
        let our_modules: BTreeSet<String> = if ours.no_engine_references {
            BTreeSet::new()
        } else {
            engine_modules
                .iter()
                .filter(|m| {
                    ours.editor_only || !graph.excluded_modules.contains(m.trim_end_matches(".dll"))
                })
                .cloned()
                .collect()
        };
        report(
            name,
            "engine module",
            &their_modules,
            &our_modules,
            &mut differences,
        );

        // Analyzers: the Editor's own source generators come from the profile; compare the
        // project's (package and Assets) ones.
        let their_analyzers: BTreeSet<String> = unity["Analyzers"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(Value::as_str)
            .filter(|p| {
                p.starts_with("Assets/")
                    || p.starts_with("Packages/")
                    || p.starts_with("Library/")
                    || p.starts_with(&root)
            })
            .map(file_name)
            .collect();
        let our_analyzers: BTreeSet<String> = ours
            .analyzers
            .iter()
            .map(|p| file_name(&p.to_string_lossy()))
            .collect();
        report(
            name,
            "analyzer",
            &their_analyzers,
            &our_analyzers,
            &mut differences,
        );

        // Additional files: the Editor lists them by project path (`Assets/...`, `Packages/...`).
        let their_additional: BTreeSet<String> = unity["AdditionalFiles"]
            .as_array()
            .into_iter()
            .flatten()
            .filter_map(Value::as_str)
            .map(String::from)
            .collect();
        let our_additional: BTreeSet<String> = ours
            .additional_files
            .iter()
            .map(|f| f.path.clone())
            .collect();
        report(
            name,
            "additional file",
            &their_additional,
            &our_additional,
            &mut differences,
        );
    }
    println!(
        "{} assemblies in Unity, {} in Unbound, {differences} differences",
        theirs.len(),
        ours.len()
    );
    Ok(())
}

fn report(
    name: &str,
    what: &str,
    theirs: &BTreeSet<String>,
    ours: &BTreeSet<String>,
    count: &mut usize,
) {
    let missing: Vec<_> = theirs.difference(ours).collect();
    let extra: Vec<_> = ours.difference(theirs).collect();
    if !missing.is_empty() {
        *count += 1;
        println!(
            "{name}: {} {what}s only in Unity: {:?}",
            missing.len(),
            missing.iter().take(8).collect::<Vec<_>>()
        );
    }
    if !extra.is_empty() {
        *count += 1;
        println!(
            "{name}: {} {what}s only in Unbound: {:?}",
            extra.len(),
            extra.iter().take(8).collect::<Vec<_>>()
        );
    }
}

pub fn compile(args: &ProjectArgs, editor_assemblies: bool, repeat: u32) -> Result<()> {
    let start = Instant::now();
    let project = open(args)?;
    let target = args.resolved_target();
    let plugins = unbound_runtime::prepare_plugins(&project);
    let graph = project.script_graph_with_plugins(mode(args), &target, &plugins)?;
    let mut request = project.compile_request(
        &graph,
        mode(args),
        editor_assemblies,
        unbound_project::CodeOptimization::at_startup(&[]),
    );
    request.path_map = unbound_runtime::view::compile_path_map(&project);
    let prepared = start.elapsed();
    let runtime = unbound_host::ManagedRuntime::start()?;
    let started = start.elapsed();
    println!(
        "{} assemblies; graph {prepared:.2?}, runtime start {:.2?}",
        request.assemblies.len(),
        started - prepared
    );
    let mut failed = 0;
    for round in 0..repeat.max(1) {
        let before = Instant::now();
        let response: unbound_project::compile::CompileResponse =
            runtime.call("compile", &request)?;
        failed = response.failed;
        for assembly in &response.assemblies {
            if assembly.status == "failed" {
                println!(
                    "FAILED {} ({} errors)",
                    assembly.name,
                    assembly.errors.len()
                );
                for error in assembly.errors.iter() {
                    println!("  {error}");
                }
            } else if assembly.status == "skipped" {
                println!(
                    "skipped {}: {}",
                    assembly.name,
                    assembly
                        .errors
                        .first()
                        .map(|e| e.message.as_str())
                        .unwrap_or("")
                );
            }
        }
        let mut slowest: Vec<_> = response
            .assemblies
            .iter()
            .filter(|a| a.status == "compiled")
            .collect();
        slowest.sort_by_key(|a| std::cmp::Reverse(a.milliseconds));
        println!(
            "round {}: {} compiled, {} cached, {} failed in {:.2?} (slowest: {})",
            round + 1,
            response.compiled,
            response.cached,
            response.failed,
            before.elapsed(),
            slowest
                .iter()
                .take(3)
                .map(|a| format!("{} {}ms", a.name, a.milliseconds))
                .collect::<Vec<_>>()
                .join(", ")
        );
    }
    if failed > 0 {
        anyhow::bail!("{failed} assemblies failed to compile");
    }
    Ok(())
}

/// Where a Unity release's module facades are kept: they depend on the release alone, so they live
/// in the global cache, `<cache>/facades/<unity-version>/`.
fn facades_dir(project: &Project) -> PathBuf {
    unbound_project::cache_root()
        .join("facades")
        .join(project.version.to_string())
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FacadeReport {
    output_dir: PathBuf,
    reused: bool,
    assemblies: u32,
    types: u32,
    milliseconds: u64,
}

pub fn facades(args: &ProjectArgs) -> Result<()> {
    let start = Instant::now();
    let project = open(args)?;
    let runtime = unbound_host::ManagedRuntime::start()?;
    let report: FacadeReport = runtime.call(
        "facades",
        &json!({
            "unityManagedEngineDir": project.install.managed_engine_dir(),
            "platformModules": project.install.platform_modules(),
            "outputDir": facades_dir(&project),
        }),
    )?;
    println!("unity     {}", project.version);
    println!("facades   {}", report.output_dir.display());
    println!(
        "{} {} facades forwarding {} types in {}ms (total {:.2?})",
        if report.reused { "reused" } else { "generated" },
        report.assemblies,
        report.types,
        report.milliseconds,
        start.elapsed()
    );
    Ok(())
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StubReport {
    output_dir: PathBuf,
    modules: Vec<StubModuleReport>,
    new_types: u64,
    extended_types: u64,
    members: u64,
    skipped: Vec<String>,
    conflicts: Vec<String>,
    errors: Vec<String>,
    changed_files: u64,
    milliseconds: u64,
}

impl StubReport {
    fn ensure_complete(&self) -> Result<()> {
        if !self.errors.is_empty() {
            anyhow::bail!(
                "cannot generate complete compatibility stubs:\n{}",
                self.errors.join("\n")
            );
        }
        Ok(())
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StubModuleReport {
    name: String,
    new_types: u64,
    extended_types: u64,
    members: u64,
}

/// The hand-written implementation built alone, for `gen-stubs` and `api-check`.
struct NoStubsBuild {
    /// `managed/UnityEngine`
    source: PathBuf,
    /// Its `UnityEngine.CoreModule.dll` built with `-p:UnboundNoStubs=true`.
    dll: PathBuf,
    /// `managed/UnityEditor`, when split out.
    editor_source: Option<PathBuf>,
    /// Its `UnityEditor.CoreModule.dll` built with `-p:UnboundNoStubs=true`.
    editor_dll: Option<PathBuf>,
}

/// Build products belong to the source checkout, independently of the loaded runtime bundle.
fn api_build_target(source: &Path, configured: Option<PathBuf>) -> Result<PathBuf> {
    let checkout = source
        .parent()
        .and_then(Path::parent)
        .context("the managed implementation has no checkout root")?;
    Ok(match configured {
        Some(path) if path.is_absolute() => path,
        Some(path) => checkout.join(path),
        None => checkout.join("target"),
    })
}

/// Builds `managed/UnityEngine` (and `managed/UnityEditor` when present) without stubs
/// (`-p:UnboundNoStubs=true`, own intermediate directories so normal builds stay incremental)
/// into `target/managed-nostubs`.
fn build_without_stubs(family: &str) -> Result<NoStubsBuild> {
    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../managed/UnityEngine")
        .canonicalize()
        .context("the managed/UnityEngine sources (this command runs from a Unbound checkout)")?;
    let target = api_build_target(
        &source,
        std::env::var_os("CARGO_TARGET_DIR")
            .filter(|value| !value.is_empty())
            .map(PathBuf::from),
    )?;
    let dotnet = unbound_host::dotnet_sdk_root()?.join(unbound_host::DOTNET_EXE);
    let managed_build = target.join("managed-build");
    let no_stubs = target.join("managed-nostubs");
    let build_one = |csproj: &Path, dir_name: &str, out_dir: &Path| -> Result<()> {
        let project_name = csproj.file_stem().unwrap_or_default().to_string_lossy();
        let output = std::process::Command::new(&dotnet)
            .env_remove("Platform")
            .args([
                "build",
                "-c",
                "Debug",
                "-v",
                "q",
                "-nologo",
                "-clp:ErrorsOnly",
            ])
            .arg("-p:UnboundNoStubs=true")
            .arg(format!("-p:UnboundNoStubsProject={project_name}"))
            .arg(format!("-p:UnboundNoStubsDirName={dir_name}"))
            .arg(format!("-p:UnboundStubFamily={family}"))
            // Its own managed-build target + obj dir so the normal build and Unbound.StubGen stay isolated.
            .arg(format!("-p:UnboundTarget={}/", managed_build.display()))
            .arg("-o")
            .arg(out_dir)
            .arg(csproj)
            .output()
            .context("running dotnet build")?;
        eprint!(
            "{}{}",
            String::from_utf8_lossy(&output.stdout),
            String::from_utf8_lossy(&output.stderr)
        );
        if !output.status.success() {
            anyhow::bail!(
                "building {} without stubs failed",
                csproj.file_name().unwrap_or_default().to_string_lossy()
            );
        }
        Ok(())
    };

    build_one(
        &source.join("UnityEngine.csproj"),
        "UnityEngine-nostubs-cli",
        &no_stubs,
    )?;

    let editor_dir = source
        .parent()
        .map(|managed| managed.join("UnityEditor"))
        .filter(|dir| dir.join("UnityEditor.csproj").is_file());
    let (editor_source, editor_dll) = if let Some(ed) = editor_dir {
        let editor_no_stubs = target.join("managed-nostubs-editor");
        build_one(
            &ed.join("UnityEditor.csproj"),
            "UnityEditor-nostubs-cli",
            &editor_no_stubs,
        )?;
        (
            Some(ed),
            Some(editor_no_stubs.join("UnityEditor.CoreModule.dll")),
        )
    } else {
        (None, None)
    };

    Ok(NoStubsBuild {
        dll: no_stubs.join("UnityEngine.CoreModule.dll"),
        source,
        editor_source,
        editor_dll,
    })
}

/// Regenerates the release's compatibility stubs: builds the hand-written implementation alone
/// (`-p:UnboundNoStubs=true`, into `target/managed-nostubs`), then has the managed generator write
/// what Unity's modules have and it lacks into `target/managed-build/generated-stubs/<family>/`.
/// Unity's modules are the release's API reference (`UnityInstall::api_reference`), so the output
/// is the same on every machine.
pub fn gen_stubs(args: &ProjectArgs) -> Result<()> {
    let start = Instant::now();
    let project = open(args)?;
    let family = project.profile.data.family.clone();
    let reference = project.install.api_reference()?;
    let build_start = Instant::now();
    let NoStubsBuild {
        source,
        dll,
        editor_source,
        editor_dll,
    } = build_without_stubs(&family)?;
    let built = build_start.elapsed();
    let checkout = source
        .parent()
        .and_then(Path::parent)
        .context("the managed implementation has no checkout root")?;
    let split = editor_source.is_some() && editor_dll.is_some();
    let output_dir = checkout
        .join("target/managed-build/generated-stubs")
        .join(&family);

    let runtime = unbound_host::ManagedRuntime::start()?;
    let mut report: StubReport = runtime.call(
        "gen-stubs",
        &json!({
            "unityManagedEngineDir": reference.managed_engine_dir,
            "platformModules": reference.platform_modules,
            "implAssembly": dll,
            "outputDir": output_dir,
            "releaseFamily": family,
            "implSourceDir": source,
            "scope": if split { "engine" } else { "all" },
        }),
    )?;
    report.ensure_complete()?;
    if let (Some(ed_src), Some(ed_dll)) = (editor_source, editor_dll) {
        let editor_output_dir = checkout
            .join("target/managed-build/generated-stubs")
            .join(format!("{family}-editor"));
        let engine_with_stubs = unbound_host::managed_dir()?.join("UnityEngine.CoreModule.dll");
        let ref_impl = if engine_with_stubs.is_file() {
            vec![engine_with_stubs]
        } else {
            vec![dll.clone()]
        };
        let editor_report: StubReport = runtime.call(
            "gen-stubs",
            &json!({
                "unityManagedEngineDir": reference.managed_engine_dir,
                "platformModules": reference.platform_modules,
                "implAssembly": ed_dll,
                "referenceImplAssemblies": ref_impl,
                "outputDir": editor_output_dir,
                "releaseFamily": family,
                "implSourceDir": ed_src,
                "extraSourceDirs": [&source],
                "scope": "editor",
            }),
        )?;
        editor_report.ensure_complete()?;
        report.modules.extend(editor_report.modules);
        report.new_types += editor_report.new_types;
        report.extended_types += editor_report.extended_types;
        report.members += editor_report.members;
        report.changed_files += editor_report.changed_files;
        report.skipped.extend(editor_report.skipped);
        report.conflicts.extend(editor_report.conflicts);
        report.milliseconds += editor_report.milliseconds;
    }
    println!(
        "{:<48} {:>6} {:>8} {:>8}",
        "module", "types", "extended", "members"
    );
    for module in &report.modules {
        println!(
            "{:<48} {:>6} {:>8} {:>8}",
            module.name, module.new_types, module.extended_types, module.members
        );
    }
    println!(
        "{} new types, {} hand-written types extended, {} members; {} files changed in {}",
        report.new_types,
        report.extended_types,
        report.members,
        report.changed_files,
        report.output_dir.display()
    );
    println!(
        "{} skipped (signatures naming types from assemblies the modules do not ship):",
        report.skipped.len()
    );
    for skipped in report.skipped.iter().take(10) {
        println!("  {skipped}");
    }
    println!(
        "{} conflicts with hand-written code:",
        report.conflicts.len()
    );
    for conflict in &report.conflicts {
        println!("  {conflict}");
    }
    println!(
        "built without stubs in {built:.2?}, generated in {}ms; total {:.2?}.\nRebuild with `cargo build`; run `unbound api-check` to find hand-written signatures that differ from Unity's (they suppress stubs).",
        report.milliseconds,
        start.elapsed()
    );
    Ok(())
}

#[derive(serde::Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ApiCheckReport {
    #[serde(default)]
    counts: BTreeMap<String, u64>,
    #[serde(default)]
    allowed: Vec<serde_json::Value>,
    errors: Vec<ApiCheckError>,
    checked_types: u64,
    milliseconds: u64,
}

#[derive(serde::Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ApiCheckError {
    category: String,
    #[serde(rename = "type")]
    type_name: String,
    message: String,
}

/// Checks the hand-written implementation against the release's Unity modules: members named like
/// Unity's with other signatures, public types Unity does not have, enum values, accessibility and
/// struct layouts. Fails (for CI) when there are errors.
pub fn api_check(args: &ProjectArgs, json_output: bool) -> Result<()> {
    let start = Instant::now();
    let project = open(args)?;
    let reference = project.install.api_reference()?;
    let NoStubsBuild {
        dll,
        source,
        editor_dll,
        editor_source,
    } = build_without_stubs(&project.profile.data.family)?;
    let additional_impls: Vec<PathBuf> = editor_dll.into_iter().collect();
    let additional_sources: Vec<PathBuf> = editor_source.into_iter().collect();
    let runtime = unbound_host::ManagedRuntime::start()?;
    let report: ApiCheckReport = runtime.call(
        "api-check",
        &json!({
            "unityManagedEngineDir": reference.managed_engine_dir,
            "platformModules": reference.platform_modules,
            "implAssembly": dll,
            "additionalImplAssemblies": additional_impls,
            "implSourceDir": source,
            "additionalImplSourceDirs": additional_sources,
            "release": project.version.to_string(),
        }),
    )?;
    if json_output {
        println!("{}", serde_json::to_string_pretty(&report)?);
    }
    if !json_output {
        for (category, count) in &report.counts {
            println!("{category}: {count} raw differences");
        }
        println!("{} exact release exceptions", report.allowed.len());
        let mut by_category: BTreeMap<&str, BTreeMap<&str, Vec<&str>>> = BTreeMap::new();
        for error in &report.errors {
            by_category
                .entry(&error.category)
                .or_default()
                .entry(&error.type_name)
                .or_default()
                .push(&error.message);
        }
        for (category, types) in &by_category {
            let count: usize = types.values().map(Vec::len).sum();
            println!("{category} ({count})");
            for (type_name, messages) in types {
                println!("  {type_name}");
                for message in messages {
                    println!("    {message}");
                }
            }
        }
        println!(
            "{} errors in {} hand-written types checked against Unity {} ({}ms; total {:.2?})",
            report.errors.len(),
            report.checked_types,
            project.version,
            report.milliseconds,
            start.elapsed()
        );
    }
    if !report.errors.is_empty() {
        anyhow::bail!(
            "{} hand-written API errors: fix them to match Unity's signatures exactly",
            report.errors.len()
        );
    }
    Ok(())
}

/// Inventories hand-written types for release Editor default-state captures and compares literal
/// managed constructor stores, against the same Unity declarations as `api-check`. The JSON retains
/// undecidable and unmatched coverage counts.
pub fn api_defaults(args: &ProjectArgs) -> Result<()> {
    let project = open(args)?;
    let reference = project.install.api_reference()?;
    let NoStubsBuild {
        dll, editor_dll, ..
    } = build_without_stubs(&project.profile.data.family)?;
    let additional_impls: Vec<PathBuf> = editor_dll.into_iter().collect();
    let runtime = unbound_host::ManagedRuntime::start()?;
    let mut report: serde_json::Value = runtime.call(
        "api-defaults",
        &json!({
            "unityManagedEngineDir": reference.managed_engine_dir,
            "platformModules": reference.platform_modules,
            "implAssembly": dll,
            "additionalImplAssemblies": additional_impls,
        }),
    )?;
    report["release"] = json!(project.version.to_string());
    println!("{}", serde_json::to_string_pretty(&report)?);
    Ok(())
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct GapReport {
    assemblies: Vec<String>,
    skipped: Vec<String>,
    types: Coverage,
    members: Coverage,
    missing_types: Vec<MissingType>,
    missing_members: Vec<MissingMemberGroup>,
    milliseconds: u64,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Coverage {
    referenced: u64,
    satisfied: u64,
    uses: u64,
    satisfied_uses: u64,
    /// Missing items that exist as generated stubs.
    #[serde(default)]
    stubbed: u64,
}

impl std::fmt::Display for Coverage {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        let percent = |part: u64, whole: u64| {
            if whole == 0 {
                100.0
            } else {
                100.0 * part as f64 / whole as f64
            }
        };
        write!(
            f,
            "{:.1}% ({}/{}), {:.1}% of uses ({}/{}), {} of the missing stubbed",
            percent(self.satisfied, self.referenced),
            self.satisfied,
            self.referenced,
            percent(self.satisfied_uses, self.uses),
            self.satisfied_uses,
            self.uses,
            self.stubbed
        )
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MissingType {
    name: String,
    module: String,
    #[serde(default)]
    stub: bool,
    uses: u64,
    assemblies: Vec<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MissingMemberGroup {
    #[serde(rename = "type")]
    type_name: String,
    members: Vec<MissingMember>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MissingMember {
    kind: String,
    signature: String,
    #[serde(default)]
    stub: bool,
    uses: u64,
    assemblies: Vec<String>,
}

/// `A, B +3`: the first assemblies using an item.
fn users(assemblies: &[String]) -> String {
    let shown = assemblies
        .iter()
        .take(2)
        .map(String::as_str)
        .collect::<Vec<_>>()
        .join(", ");
    if assemblies.len() > 2 {
        format!("{shown} +{}", assemblies.len() - 2)
    } else {
        shown
    }
}

pub fn api_gaps(args: &ProjectArgs, top: usize, as_json: bool) -> Result<()> {
    let start = Instant::now();
    let project = open(args)?;
    let target = args.resolved_target();
    let graph = project.script_graph(mode(args), &target)?;
    for warning in &graph.warnings {
        tracing::warn!("{warning}");
    }
    // The runtime assemblies, compiled as `compile` does (cached, so usually instant).
    let mut request = project.compile_request(
        &graph,
        mode(args),
        false,
        unbound_project::CodeOptimization::at_startup(&[]),
    );
    request.path_map = unbound_runtime::view::compile_path_map(&project);
    let runtime = unbound_host::ManagedRuntime::start()?;
    let compiled: unbound_project::compile::CompileResponse = runtime.call("compile", &request)?;
    for assembly in &compiled.assemblies {
        if assembly.dll.is_none() {
            tracing::warn!(
                "{} did not compile ({}); its code is not analyzed",
                assembly.name,
                assembly.status
            );
        }
    }
    let mut game: BTreeSet<PathBuf> = compiled
        .assemblies
        .iter()
        .filter_map(|a| a.dll.clone())
        .collect();
    // The precompiled plugins those assemblies reference run too, and call the engine as well.
    for assembly in &request.assemblies {
        game.extend(assembly.plugins.iter().cloned());
    }
    let managed_dir = unbound_host::managed_dir()?;
    let implementation = managed_dir.join("UnityEngine.CoreModule.dll");
    let editor_impl = managed_dir.join("UnityEditor.CoreModule.dll");
    let additional_impls: Vec<PathBuf> = editor_impl
        .is_file()
        .then_some(editor_impl)
        .into_iter()
        .collect();
    let (major, minor) = project.version.family();
    let gaps_request = json!({
        "gameAssemblies": game,
        "implAssembly": implementation,
        "additionalImplAssemblies": additional_impls,
        "unityManagedEngineDir": project.install.managed_engine_dir(),
        "platformModules": project.install.platform_modules(),
        "releaseFamily": format!("{major}.{minor}"),
    });
    let response = runtime.call_raw("api-gaps", &serde_json::to_vec(&gaps_request)?)?;
    if as_json {
        let report: Value = serde_json::from_slice(&response)?;
        println!("{}", serde_json::to_string_pretty(&report)?);
        return Ok(());
    }
    let report: GapReport =
        serde_json::from_slice(&response).context("decoding the api-gaps report")?;

    println!(
        "{} assemblies analyzed in {}ms ({} skipped); total {:.2?}",
        report.assemblies.len(),
        report.milliseconds,
        report.skipped.len(),
        start.elapsed()
    );
    for skipped in &report.skipped {
        println!("  skipped {skipped}");
    }

    println!(
        "\nmissing types: top {} of {}",
        top.min(report.missing_types.len()),
        report.missing_types.len()
    );
    for t in report.missing_types.iter().take(top) {
        println!(
            "{:>7}  {:<60} {:<32} {}{}",
            t.uses,
            t.name,
            t.module,
            users(&t.assemblies),
            if t.stub { "  (stub)" } else { "" }
        );
    }

    let mut members: Vec<(&str, &MissingMember)> = report
        .missing_members
        .iter()
        .flat_map(|g| g.members.iter().map(move |m| (g.type_name.as_str(), m)))
        .collect();
    members.sort_by_key(|m| std::cmp::Reverse(m.1.uses));
    println!(
        "\nmissing members: top {} of {} (in {} types)",
        top.min(members.len()),
        members.len(),
        report.missing_members.len()
    );
    for (type_name, m) in members.iter().take(top) {
        let mut kind = if m.kind == "method" {
            String::new()
        } else {
            format!(" [{}]", m.kind)
        };
        if m.stub {
            kind.push_str(" (stub)");
        }
        println!(
            "{:>7}  {type_name}::{}{kind}  ({})",
            m.uses,
            m.signature,
            users(&m.assemblies)
        );
    }

    // Stubs count as missing: they exist so that code binds, but do nothing yet.
    println!(
        "\ncoverage: members {}; types {}",
        report.members, report.types
    );
    Ok(())
}

fn parse_size(size: &str) -> Result<(i32, i32)> {
    let (w, h) = size.split_once('x').context("size is WIDTHxHEIGHT")?;
    Ok((w.trim().parse()?, h.trim().parse()?))
}

pub struct RunArgs {
    pub scene: Option<String>,
    pub headless: Option<u32>,
    pub size: Option<String>,
    pub simulate_touch: bool,
    pub player_prefs: Option<PathBuf>,
    pub persistent_data_path: Option<PathBuf>,
    pub screenshot: Option<std::path::PathBuf>,
    pub frames: Option<u32>,
    /// Mid-run screenshots, `FRAME:PATH`.
    pub snapshots: Vec<String>,
    /// Fixed game time per frame, as frames per second.
    pub fixed_fps: Option<f64>,
    /// Hot-reload edits made while the game runs.
    pub watch: bool,
    /// Scripted taps, `FRAME:X,Y`.
    pub taps: Vec<String>,
    /// Scripted typing, `FRAME:TEXT`.
    pub typing: Vec<String>,
    /// Scripted pointer moves, `FRAME:X,Y`.
    pub moves: Vec<String>,
    /// Scripted key and button presses and releases, `FRAME:KEY`.
    pub presses: Vec<String>,
    pub releases: Vec<String>,
    /// Scripted presses and releases in order within a frame, `FRAME:+KEY,-KEY,...`.
    pub keys: Vec<String>,
    /// Scripted wheel turns, `FRAME:DY` or `FRAME:DX,DY`.
    pub scrolls: Vec<String>,
    /// Scripted relative pointer motions, `FRAME:DX,DY`.
    pub motions: Vec<String>,
    /// Scripted focus changes, `FRAME:on|off`.
    pub focus: Vec<String>,
    /// Remote play: the listener's address.
    pub remote: Option<String>,
    /// `webrtc` or `websocket`.
    pub remote_transport: String,
    /// The graphics device `--force-vulkan` / `--force-glcore` asks for.
    pub forced_device: Option<unbound_compat::GraphicsDevice>,
    /// `--force-gfx-mt`: multithreaded rendering, as the Editor's `-force-gfx-mt` asks for it.
    pub force_gfx_mt: bool,
    /// `--virtual-player`: Multiplayer Play Mode virtual players to activate at startup (1-based
    /// index or player name).
    pub virtual_players: Vec<String>,
    /// The Editor's arguments after `--` (a virtual player's): its command line as editor code
    /// reads it, after the Editor's executable.
    pub editor_args: Vec<String>,
}

fn parse_taps(taps: &[String]) -> Result<Vec<(u64, f32, f32)>> {
    taps.iter()
        .map(|tap| {
            let (frame, at) = tap
                .split_once(':')
                .with_context(|| format!("--tap {tap}: expected FRAME:X,Y"))?;
            let (x, y) = at
                .split_once(',')
                .with_context(|| format!("--tap {tap}: expected FRAME:X,Y"))?;
            Ok((frame.trim().parse()?, x.trim().parse()?, y.trim().parse()?))
        })
        .collect()
}

/// The run's scripted input changes, in frame order (at one frame: moves, presses, releases,
/// key sequences, scrolls, motions, focus changes).
fn parse_script(run: &RunArgs) -> Result<Vec<(u64, unbound_runtime::ScriptedInput)>> {
    let mut script = Vec::new();
    for (kind, entries) in [
        ("move", &run.moves),
        ("press", &run.presses),
        ("release", &run.releases),
        ("scroll", &run.scrolls),
        ("motion", &run.motions),
        ("focus", &run.focus),
    ] {
        for entry in entries {
            script.push(unbound_runtime::ScriptedInput::parse(kind, entry)?);
        }
        if kind == "release" {
            for entry in &run.keys {
                script.extend(unbound_runtime::scripted::parse_keys(entry)?);
            }
        }
    }
    script.sort_by_key(|(frame, _)| *frame);
    Ok(script)
}

fn parse_snapshots(snapshots: &[String]) -> Result<Vec<(u32, std::path::PathBuf)>> {
    snapshots
        .iter()
        .map(|entry| {
            let (frame, path) = entry
                .split_once(':')
                .with_context(|| format!("--snapshot {entry}: expected FRAME:PATH"))?;
            Ok((frame.trim().parse()?, from_current_dir(Path::new(path))?))
        })
        .collect()
}

fn parse_typing(typing: &[String]) -> Result<Vec<(u64, String)>> {
    typing
        .iter()
        .map(|entry| {
            let (frame, text) = entry
                .split_once(':')
                .with_context(|| format!("--type {entry}: expected FRAME:TEXT"))?;
            let text = text.replace("\\n", "\n").replace("\\b", "\u{8}");
            Ok((frame.trim().parse()?, text))
        })
        .collect()
}

pub struct TestArgs {
    pub platform: String,
    pub results: Option<PathBuf>,
    pub filter: Option<String>,
    pub category: Option<String>,
    pub assembly_names: Option<String>,
    /// The session has a graphics device (a window).
    pub graphics: bool,
    pub unity_args: Vec<String>,
}

/// A game in the windowed app that keeps the exit code it quits with for the command.
struct Session {
    game: unbound_runtime::Game,
    exit: std::sync::Arc<std::sync::Mutex<Option<i32>>>,
}

impl unbound_app::FrameDriver for Session {
    fn frame(&mut self, input: &unbound_runtime::FrameInput) -> bool {
        let goes_on = unbound_app::FrameDriver::frame(&mut self.game, input);
        if !goes_on {
            *self.exit.lock().unwrap() = self.game.exit_code();
        }
        goes_on
    }

    fn shutdown(&mut self) {
        unbound_app::FrameDriver::shutdown(&mut self.game);
    }

    fn is_wall_clock_paced(&self) -> bool {
        unbound_app::FrameDriver::is_wall_clock_paced(&self.game)
    }
}

/// `unbound test`: the Editor starts in Edit mode with the command line `-runTests` gives it, so
/// the Test Framework package runs the tests itself (its `TestStarter` reads the command line),
/// then quits with its exit code.
pub fn test(args: &ProjectArgs, test: TestArgs) -> Result<()> {
    let platform = match test.platform.to_ascii_lowercase().as_str() {
        "editmode" | "editor" => "EditMode",
        "playmode" => "PlayMode",
        other => anyhow::bail!("--platform {other}: expected EditMode or PlayMode"),
    };
    let project = open_in_editor(args)?;
    // The game's launches of the Editor's executable (crate::editor_launch).
    crate::editor_launch::install(&project.install.editor_executable());
    let results = match test.results {
        Some(path) => from_current_dir(&path)?,
        None => project
            .unbound_dir()
            .join("TestResults")
            .join(format!("{platform}.xml")),
    };
    if let Some(dir) = results.parent() {
        std::fs::create_dir_all(dir)?;
    }
    let mut command_line: Vec<String> = vec![
        crate::editor_launch::normalized(&project.install.editor_executable()),
        "-batchmode".into(),
        "-projectPath".into(),
        project.root.display().to_string(),
        "-runTests".into(),
        "-testPlatform".into(),
        platform.into(),
        "-testResults".into(),
        results.display().to_string(),
    ];
    for (option, value) in [
        ("-testFilter", &test.filter),
        ("-testCategory", &test.category),
        ("-assemblyNames", &test.assembly_names),
    ] {
        if let Some(value) = value {
            command_line.push(option.into());
            command_line.push(value.clone());
        }
    }
    command_line.extend(test.unity_args);
    let target = args.resolved_target();
    let options = unbound_runtime::GameOptions {
        target: target.clone(),
        mode: mode(args),
        scene: None,
        simulate_touch: false,
        edit_mode: true,
        interactive_edit_mode: false,
        play_mode_ram_cache: false,
        code_optimization: unbound_project::CodeOptimization::at_startup(&command_line),
        command_line,
        player_prefs: None,
        persistent_data_path: None,
        screen: None,
        virtual_players: Vec::new(),
    };
    let (width, height) = project.settings.default_screen_for(&target);
    // The Editor's own `-force-vulkan` / `-force-glcore` among the test arguments.
    let forced = options
        .command_line
        .iter()
        .rev()
        .find_map(|a| unbound_compat::forced_by_option(a));
    let force_gfx_mt = options
        .command_line
        .iter()
        .any(|a| a.trim_start_matches('-') == "force-gfx-mt");
    choose_graphics_device(&project, forced, test.graphics, force_gfx_mt)?;
    let exit = if test.graphics {
        // In a window, as a run: the renderer is installed before the session starts.
        unbound_app::initialize_display();
        if project.version.measured_family() == Some(unbound_compat::MeasuredFamily::Unity6000_0) {
            unbound_app::initialize_keyboard();
        }
        let (width, height) = unbound_app::fitted_window_size(width, height);
        let (shader_compiler, mut shader_roots, builtin_roots) = shader_setup(&project, &target);
        shader_roots.extend(builtin_roots);
        let backend = std::sync::Arc::new(
            unbound_app::backend::GpuBackend::with_shader_roots_and_rules(
                shader_roots.clone(),
                unbound_compat::ShaderKeywordRules::for_release(project.version),
            ),
        );
        let ime_supported = ime_supported_for(project.version);
        if ime_supported {
            unbound_app::initialize_ime();
        }
        let game =
            unbound_runtime::Game::start_with_backend(&project, &options, Some(backend.clone()))?;
        if unbound_runtime::restart_requested() {
            None
        } else {
            let exit = std::sync::Arc::new(std::sync::Mutex::new(None));
            unbound_app::run(
                Box::new(Session {
                    game,
                    exit: exit.clone(),
                }),
                backend,
                unbound_app::AppOptions {
                    title: "Unbound".to_string(),
                    width: width.max(1) as u32,
                    height: height.max(1) as u32,
                    screenshot: None,
                    frames: None,
                    snapshots: Vec::new(),
                    shader_roots,
                    shader_compiler: Some(shader_compiler),
                    remote: None,
                    mac_warp_measured: project.version.measured_family()
                        == Some(unbound_compat::MeasuredFamily::Unity6000_0),
                    mac_pen_measured: project.version.measured_family()
                        == Some(unbound_compat::MeasuredFamily::Unity6000_0),
                    linux_warp_measured: project.version.measured_family()
                        == Some(unbound_compat::MeasuredFamily::Unity6000_0),
                    ime_supported,
                    metal_packed_measured: project.version.measured_family()
                        == Some(unbound_compat::MeasuredFamily::Unity6000_0),
                    ..Default::default()
                },
            )?;
            let code = *exit.lock().unwrap();
            code
        }
    } else {
        if ime_supported_for(project.version) {
            // macOS and Linux 6000.0.71f1 batchmode keep composition empty and imeIsSelected false
            // without warnings, with no windowed IME backend attached.
            unbound_runtime::ime::attach_silent_unavailable();
        }
        let mut game = unbound_runtime::Game::start(&project, &options)?;
        if unbound_runtime::restart_requested() {
            None
        } else {
            game.run_headless(u32::MAX, width, height);
            game.exit_code()
        }
    };
    let code = exit.unwrap_or(3);
    // A reload of the scripts outside the Test Framework's lock (at their load, or in a Play Mode
    // run, which holds no lock: a compilation they asked for, new scripting defines) runs the tests
    // again from the start in a relaunched session, as `run` does; a run that keeps asking stops
    // with an error instead of relaunching without end. A reload the lock deferred is not done in
    // an Edit-mode session, whose run exits with its results (Unbound's choice; unmeasured).
    if unbound_runtime::restart_requested() && exit.is_none() {
        let relaunches: u32 = std::env::var(TEST_RELAUNCHES_VARIABLE)
            .ok()
            .and_then(|v| v.parse().ok())
            .unwrap_or(0);
        if relaunches >= MAX_TEST_RELAUNCHES {
            anyhow::bail!(
                "the scripts asked for a reload in {MAX_TEST_RELAUNCHES} test sessions in a row; stopping"
            );
        }
        return relaunch_with(&[(TEST_RELAUNCHES_VARIABLE, (relaunches + 1).to_string())]);
    }
    println!("test results: {}", results.display());
    std::process::exit(code);
}

pub fn run(args: &ProjectArgs, run: RunArgs) -> Result<()> {
    run_session(args, run)?;
    if unbound_runtime::restart_requested() {
        return relaunch();
    }
    Ok(())
}

/// How many times `unbound test` relaunched in a row for a reload of the scripts.
const TEST_RELAUNCHES_VARIABLE: &str = "UNBOUND_TEST_RELAUNCHES";
/// More reloads in a row than any test setup needs: scripts that ask for one on every load.
const MAX_TEST_RELAUNCHES: u32 = 8;

/// Starts this command again in place of the process: an edit stopped the game because it could
/// not be patched in, and the new session compiles and plays the edited code (the compile cache
/// keeps the restart short).
fn relaunch() -> Result<()> {
    relaunch_with(&[])
}

/// Writes the serialized `UnityEditor.SessionState` snapshot to a private temporary file for the
/// relaunched process (which reads and unlinks it once at startup).
fn write_session_state_file(snapshot: &str) -> Result<PathBuf> {
    use std::io::Write;
    let dir = std::env::temp_dir();
    let pid = std::process::id();
    let nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    for attempt in 0u32..64 {
        let path = dir.join(format!(
            "unbound-session-state-{pid}-{nanos}-{attempt}.json"
        ));
        let mut options = std::fs::OpenOptions::new();
        options.write(true).create_new(true);
        #[cfg(unix)]
        {
            use std::os::unix::fs::OpenOptionsExt;
            options.mode(0o600);
        }
        match options.open(&path) {
            Ok(mut file) => {
                if let Err(error) = file
                    .write_all(snapshot.as_bytes())
                    .and_then(|()| file.flush())
                {
                    let _ = std::fs::remove_file(&path);
                    return Err(error.into());
                }
                return Ok(path);
            }
            Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => continue,
            Err(error) => return Err(error.into()),
        }
    }
    anyhow::bail!("could not allocate temporary SessionState handoff file")
}

/// Moves the current process out of `ProjectView` before spawning a restarted child on non-Unix
/// hosts so the child can clear and rebuild `ProjectView` without hitting a Windows sharing
/// violation (os error 32).
fn leave_directory_for_relaunch(target: &Path) -> Result<()> {
    std::env::set_current_dir(target)
        .with_context(|| format!("restoring working directory to {}", target.display()))
}

/// [`relaunch`] with more environment variables for the new session.
fn relaunch_with(env: &[(&str, String)]) -> Result<()> {
    let exe = std::env::current_exe()?;
    let args: Vec<_> = std::env::args_os().skip(1).collect();
    let start = start_directory()?;
    tracing::info!("restarting the game with the edited code");
    let mut command = std::process::Command::new(exe);
    command.args(args);
    // Relative paths among the arguments name what they named for the first session.
    command.current_dir(&start);
    // The new session continues the edited scripts' reload: the old one raised beforeAssemblyReload.
    // A pre-Play-mode startup compilation restart leaves SCRIPT_RELOAD_VARIABLE unset so the
    // relaunched session runs its full startup import pass once with the updated defines, while
    // bounding consecutive startup relaunches.
    if unbound_runtime::startup_compile_restart_requested() {
        let count: u32 = std::env::var(unbound_runtime::STARTUP_COMPILE_RELAUNCHES_VARIABLE)
            .ok()
            .and_then(|v| v.parse().ok())
            .unwrap_or(0);
        command.env(
            unbound_runtime::STARTUP_COMPILE_RELAUNCHES_VARIABLE,
            (count + 1).to_string(),
        );
        command.env_remove(unbound_runtime::SCRIPT_RELOAD_VARIABLE);
    } else {
        command.env(unbound_runtime::SCRIPT_RELOAD_VARIABLE, "1");
        command.env_remove(unbound_runtime::STARTUP_COMPILE_RELAUNCHES_VARIABLE);
    }
    if unbound_runtime::restart_in_debug() {
        command.env("UNBOUND_CODE_OPTIMIZATION", "debug");
    }
    // Scripting defines scripts set stay set (the project's files are not written).
    if let Some(defines) = unbound_runtime::scripting_define_overrides() {
        command.env(unbound_runtime::DEFINES_VARIABLE, defines);
    }
    let session_state_file = match unbound_runtime::take_session_state_snapshot() {
        Some(snapshot) => Some(write_session_state_file(&snapshot)?),
        None => None,
    };
    if let Some(ref path) = session_state_file {
        command.env(unbound_runtime::SESSION_STATE_FILE_VARIABLE, path);
    } else {
        command.env_remove(unbound_runtime::SESSION_STATE_FILE_VARIABLE);
    }
    for (name, value) in env {
        command.env(name, value);
    }
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        let error = command.exec();
        if let Some(path) = session_state_file {
            let _ = std::fs::remove_file(path);
        }
        Err(error.into())
    }
    #[cfg(not(unix))]
    {
        // Leave ProjectView before spawning the child so Windows does not hold a directory handle
        // on ProjectView while the restarted child clears and rebuilds it.
        if let Err(err) = leave_directory_for_relaunch(&start) {
            if let Some(path) = session_state_file {
                let _ = std::fs::remove_file(path);
            }
            return Err(err);
        }
        let status = command.status();
        if let Some(path) = session_state_file {
            let _ = std::fs::remove_file(path);
        }
        let status = status?;
        std::process::exit(status.code().unwrap_or(1));
    }
}

fn run_session(args: &ProjectArgs, run: RunArgs) -> Result<()> {
    if let Some(fps) = run.fixed_fps
        && !(fps.is_finite() && fps > 0.0)
    {
        anyhow::bail!("--fixed-fps {fps}: expected a positive number of frames per second");
    }
    if !run.virtual_players.is_empty() && args.player {
        anyhow::bail!("--virtual-player requires Editor Play mode (cannot be used with --player)");
    }
    #[cfg(not(target_os = "linux"))]
    if !run.virtual_players.is_empty() {
        anyhow::bail!(
            "--virtual-player is only supported on Linux until Editor launch interception is implemented on this OS"
        );
    }
    let virtual_clone = run
        .editor_args
        .iter()
        .any(|argument| argument == "--virtual-project-clone");
    if !run.virtual_players.is_empty() && virtual_clone {
        anyhow::bail!("--virtual-player cannot be used inside a virtual project clone");
    }
    let script = parse_script(&run)?;
    let open_options = unbound_project::OpenOptions::from_command_line(&run.editor_args)?;
    let project = open_in_editor_with_options(args, &open_options)?;
    // The game's launches of the Editor's executable (crate::editor_launch).
    crate::editor_launch::install(&project.install.editor_executable());
    let command_line: Vec<String> = if run.editor_args.is_empty() {
        Vec::new()
    } else {
        std::iter::once(crate::editor_launch::normalized(
            &project.install.editor_executable(),
        ))
        .chain(run.editor_args.iter().cloned())
        .collect()
    };
    let target = args.resolved_target();
    let (width, height) = match &run.size {
        Some(size) => parse_size(size)?,
        None => project.settings.default_screen_for(&target),
    };
    // A window the host would shrink starts at its shrunk size (headless runs have no window).
    let (width, height) = if run.headless.is_none() {
        unbound_app::fitted_window_size(width, height)
    } else {
        (width, height)
    };
    let options = unbound_runtime::GameOptions {
        target: target.clone(),
        mode: mode(args),
        scene: run.scene,
        simulate_touch: run.simulate_touch,
        edit_mode: !args.player
            && virtual_clone
            && project.version.virtual_player_edit_mode()
            && run
                .editor_args
                .windows(2)
                .any(|pair| pair[0] == "-editor-mode" && pair[1] == "com.unity.mppm.clone"),
        interactive_edit_mode: false,
        play_mode_ram_cache: false,
        code_optimization: unbound_project::CodeOptimization::at_startup(&command_line),
        command_line,
        player_prefs: run
            .player_prefs
            .as_deref()
            .map(from_current_dir)
            .transpose()?,
        persistent_data_path: run
            .persistent_data_path
            .as_deref()
            .map(from_current_dir)
            .transpose()?,
        screen: Some((width, height)),
        virtual_players: run.virtual_players,
    };
    choose_graphics_device(
        &project,
        run.forced_device,
        run.headless.is_none(),
        run.force_gfx_mt,
    )?;
    let interactive_desktop_play = run.headless.is_none()
        && run.frames.is_none()
        && run.screenshot.is_none()
        && run.snapshots.is_empty();
    unbound_app::configure_desktop_mobile_texture_bypass(interactive_desktop_play);
    unbound_app::initialize_display();
    if run.headless.is_none()
        && project.version.measured_family() == Some(unbound_compat::MeasuredFamily::Unity6000_0)
    {
        unbound_app::initialize_keyboard();
    }
    if let Some(frames) = run.headless {
        if !run.snapshots.is_empty() {
            anyhow::bail!("--snapshot needs a window; it cannot be used with --headless");
        }
        if ime_supported_for(project.version) {
            // macOS and Linux 6000.0.71f1 batchmode keep composition empty and imeIsSelected false
            // without warnings, with no windowed IME backend attached.
            unbound_runtime::ime::attach_silent_unavailable();
        }
        let mut game = unbound_runtime::Game::start(&project, &options)?;
        if unbound_runtime::restart_requested() {
            return Ok(());
        }
        if run.watch {
            game.watch()?;
        }
        game.script_taps(parse_taps(&run.taps)?);
        game.script_typing(parse_typing(&run.typing)?);
        game.script_input(script.clone());
        if let Some(fps) = run.fixed_fps {
            game.fix_frame_rate(fps);
        }
        game.run_headless(frames, width, height);
        return Ok(());
    }
    // Remote play: the session is the audio output (installed before the game opens it).
    let remote = match &run.remote {
        Some(listen) => {
            let options = unbound_remote::Options {
                listen: listen
                    .parse()
                    .with_context(|| format!("--remote {listen}: expected ADDRESS:PORT"))?,
                transport: match run.remote_transport.as_str() {
                    "webrtc" => unbound_remote::Transport::WebRtc,
                    "websocket" => unbound_remote::Transport::WebSocket,
                    other => {
                        anyhow::bail!("--remote-transport {other}: expected webrtc or websocket")
                    }
                },
                ..Default::default()
            };
            let session = std::sync::Arc::new(
                unbound_remote::Session::start(options)
                    .map_err(|e| anyhow::anyhow!("remote play: {e}"))?,
            );
            unbound_runtime::audio::set_device_opener(std::sync::Arc::new(
                unbound_app::remote::RemoteAudio(session.clone()),
            ));
            let url = session.url();
            tracing::info!("remote play: open {url}");
            println!("\nremote play: {url}\n");
            Some(session)
        }
        None => None,
    };
    // The window: the renderer is installed before the game starts so the first scene's
    // uploads reach it.
    let (shader_compiler, mut shader_roots, builtin_roots) = shader_setup(&project, &target);
    shader_roots.extend(builtin_roots);
    // Shader queries of the first frame's scripts are answered before the GPU is up.
    let backend = std::sync::Arc::new(
        unbound_app::backend::GpuBackend::with_shader_roots_and_rules(
            shader_roots.clone(),
            unbound_compat::ShaderKeywordRules::for_release(project.version),
        ),
    );
    let ime_supported = ime_supported_for(project.version);
    if ime_supported && remote.is_none() {
        unbound_app::initialize_ime();
    }
    let mut game =
        unbound_runtime::Game::start_with_backend(&project, &options, Some(backend.clone()))?;
    if unbound_runtime::restart_requested() {
        return Ok(());
    }
    if run.watch {
        game.watch()?;
    }
    game.script_taps(parse_taps(&run.taps)?);
    game.script_typing(parse_typing(&run.typing)?);
    game.script_input(script);
    if let Some(fps) = run.fixed_fps {
        game.fix_frame_rate(fps);
    }
    let title = if project.settings.product_name.is_empty() {
        "Unbound".to_string()
    } else {
        project.settings.product_name.clone()
    };
    let frames = match (run.frames, &run.screenshot) {
        (None, Some(_)) => Some(5),
        (frames, _) => frames,
    };
    unbound_app::run(
        Box::new(game),
        backend,
        unbound_app::AppOptions {
            title,
            width: width.max(1) as u32,
            height: height.max(1) as u32,
            screenshot: run
                .screenshot
                .as_deref()
                .map(from_current_dir)
                .transpose()?,
            frames,
            snapshots: parse_snapshots(&run.snapshots)?,
            shader_roots,
            shader_compiler: Some(shader_compiler),
            remote,
            mac_warp_measured: project.version.measured_family()
                == Some(unbound_compat::MeasuredFamily::Unity6000_0),
            mac_pen_measured: project.version.measured_family()
                == Some(unbound_compat::MeasuredFamily::Unity6000_0),
            linux_warp_measured: project.version.measured_family()
                == Some(unbound_compat::MeasuredFamily::Unity6000_0),
            ime_supported,
            metal_packed_measured: project.version.measured_family()
                == Some(unbound_compat::MeasuredFamily::Unity6000_0),
            ..Default::default()
        },
    )
}

pub struct EditArgs {
    pub scene: Option<String>,
    pub size: Option<String>,
    pub headless: bool,
    pub mcp_stdio: bool,
    pub mcp_http: Option<String>,
    pub mcp_auth_token: Option<String>,
    pub mcp_tools: Option<String>,
    pub watch: bool,
    pub fixed_fps: Option<f64>,
    pub player_prefs: Option<PathBuf>,
    pub persistent_data_path: Option<PathBuf>,
    pub forced_device: Option<unbound_compat::GraphicsDevice>,
    pub force_gfx_mt: bool,
    pub hub: bool,
    pub theme: Option<String>,
    pub screenshot: Option<PathBuf>,
    pub frames: Option<u32>,
    pub play_mode_ram_cache: bool,
    pub no_prewarm: bool,
}

pub struct PrewarmArgs {
    pub project: PathBuf,
    pub target: String,
    pub no_prewarm: bool,
    pub no_atlases: bool,
    pub jobs: Option<usize>,
    pub json: bool,
}

fn env_flag(name: &str) -> bool {
    std::env::var(name).is_ok_and(|v| {
        let trimmed = v.trim();
        trimmed == "1"
            || trimmed.eq_ignore_ascii_case("true")
            || trimmed.eq_ignore_ascii_case("yes")
    })
}

fn make_stderr_progress_printer(
    is_tty: bool,
) -> std::sync::Arc<dyn Fn(&unbound_runtime::prewarm::PrewarmProgress) + Send + Sync> {
    use std::io::Write;
    use std::sync::Mutex;
    struct PrinterState {
        last_print: Option<Instant>,
        last_phase: u8,
        printed_inline: bool,
    }
    let state = Mutex::new(PrinterState {
        last_print: None,
        last_phase: u8::MAX,
        printed_inline: false,
    });
    std::sync::Arc::new(
        move |progress: &unbound_runtime::prewarm::PrewarmProgress| {
            let snap = progress.snapshot();
            let phase_id = snap.phase as u8;
            let now = Instant::now();
            let is_terminal = matches!(
                snap.phase,
                unbound_runtime::prewarm::PrewarmPhase::Done
                    | unbound_runtime::prewarm::PrewarmPhase::Cancelled
            );
            let mut st = state.lock().unwrap_or_else(|p| p.into_inner());
            let phase_changed = st.last_phase != phase_id;
            let interval = if is_tty {
                std::time::Duration::from_millis(100)
            } else {
                std::time::Duration::from_millis(1000)
            };
            if !is_terminal
                && !phase_changed
                && st
                    .last_print
                    .is_some_and(|last| now.duration_since(last) < interval)
            {
                return;
            }
            st.last_print = Some(now);
            st.last_phase = phase_id;

            let elapsed_s = (snap.elapsed_ms as f64) / 1000.0;
            let rate = if elapsed_s > 0.001 {
                (snap.completed as f64) / elapsed_s
            } else {
                0.0
            };
            let mb = (snap.bytes_cached as f64) / (1024.0 * 1024.0);
            let label = snap.phase.label();
            let line = if snap.total > 0 {
                if snap.deferred > 0 {
                    format!(
                        "[prewarm] {label}: {}/{} ({} cached, {} imported, {} deferred, {} failed, {:.1} MB, {:.0}/s, {:.2}s)",
                        snap.completed,
                        snap.total,
                        snap.skipped_cached,
                        snap.imported,
                        snap.deferred,
                        snap.failed,
                        mb,
                        rate,
                        elapsed_s,
                    )
                } else {
                    format!(
                        "[prewarm] {label}: {}/{} ({} cached, {} imported, {} failed, {:.1} MB, {:.0}/s, {:.2}s)",
                        snap.completed,
                        snap.total,
                        snap.skipped_cached,
                        snap.imported,
                        snap.failed,
                        mb,
                        rate,
                        elapsed_s,
                    )
                }
            } else {
                format!("[prewarm] {label} ({:.2}s)", elapsed_s)
            };
            let mut err = std::io::stderr().lock();
            if is_tty && !is_terminal {
                let _ = write!(err, "\r\x1b[2K{line}");
                let _ = err.flush();
                st.printed_inline = true;
            } else {
                if st.printed_inline {
                    let _ = write!(err, "\r\x1b[2K");
                    st.printed_inline = false;
                }
                let _ = writeln!(err, "{line}");
                let _ = err.flush();
            }
        },
    )
}

/// Shared desktop mobile texture bypass setup for `unbound prewarm` and `unbound edit` so both
/// commands skip CPU software ASTC/ETC2 compression by default (honoring
/// `UNBOUND_EXACT_MOBILE_COMPRESSION=1` and `UNBOUND_FAST_MOBILE_TEXTURES=0`) and produce
/// identical texture cache keys.
fn configure_editor_mobile_texture_bypass() {
    unbound_app::configure_desktop_mobile_texture_bypass(true);
}

/// CLI entrypoint for `unbound prewarm <project> [--target <target>] [--no-prewarm]`.
pub fn prewarm(args: PrewarmArgs) -> Result<()> {
    if args.no_prewarm || env_flag("UNBOUND_NO_PREWARM") {
        if args.json {
            println!(
                "{}",
                serde_json::to_string_pretty(&unbound_runtime::prewarm::PrewarmReport::default())?
            );
        } else {
            eprintln!("[prewarm] skipped (--no-prewarm / UNBOUND_NO_PREWARM)");
        }
        return Ok(());
    }
    configure_editor_mobile_texture_bypass();
    let project = Project::open_with_options(
        &args.project,
        &unbound_project::OpenOptions {
            read_only: true,
            ..Default::default()
        },
    )?;
    let device = unbound_compat::select_device(
        &project.settings.device_request(None),
        unbound_compat::HostOs::current(),
        |_| true,
    )
    .unwrap_or_else(|_| unbound_compat::HostOs::current().default_devices()[0]);
    let mut options = unbound_runtime::prewarm::PrewarmOptions::for_target(&args.target);
    options.graphics_device = device;
    options.pack_sprite_atlases = !args.no_atlases;
    options.max_threads = args.jobs;

    let is_tty = std::io::IsTerminal::is_terminal(&std::io::stderr());
    let printer = make_stderr_progress_printer(is_tty);
    let report = unbound_runtime::prewarm::prewarm_project(&project, options, Some(printer))?;
    if !report.sample_errors.is_empty() {
        tracing::warn!(
            "prewarm completed with {} asset import error(s); first sample: {}",
            report.failed,
            report.sample_errors[0]
        );
    }
    if args.json {
        println!("{}", serde_json::to_string_pretty(&report)?);
    }
    Ok(())
}

fn run_startup_prewarm(
    project: &Project,
    target: &str,
    scene: Option<&str>,
    gpu_bc: bool,
    mcp_stdio: bool,
) -> Result<()> {
    let mut options = unbound_runtime::prewarm::PrewarmOptions::for_target(target);
    options.gpu_bc = gpu_bc;
    options.graphics_device = unbound_runtime::graphics_device::get();
    if let Some(scene) = scene {
        options.priority_scenes.push(scene.to_string());
    }
    let is_tty = !mcp_stdio && std::io::IsTerminal::is_terminal(&std::io::stderr());
    let printer = make_stderr_progress_printer(is_tty);
    let report = unbound_runtime::prewarm::prewarm_project(project, options, Some(printer))?;
    tracing::info!(
        "upfront prewarm finished in {:.2}s: {}/{} assets ({} cached, {} imported, {} deferred, {} failed, {:.1} MB)",
        (report.elapsed_ms as f64) / 1000.0,
        report.skipped_cached + report.imported + report.deferred + report.failed,
        report.total_assets,
        report.skipped_cached,
        report.imported,
        report.deferred,
        report.failed,
        (report.bytes_cached as f64) / (1024.0 * 1024.0),
    );
    Ok(())
}

/// Background prewarm worker owned by GUI `unbound edit` so the Editor window opens immediately
/// with a live progress modal and always cancels/joins cleanly on exit.
struct BackgroundPrewarm {
    progress: unbound_runtime::prewarm::PrewarmProgressHandle,
    join: Option<std::thread::JoinHandle<()>>,
}

impl Drop for BackgroundPrewarm {
    fn drop(&mut self) {
        self.progress.cancel();
        if let Some(join) = self.join.take() {
            let _ = join.join();
        }
    }
}

fn spawn_gui_prewarm(
    project: &Project,
    target: &str,
    scene: Option<&str>,
    gpu_bc: bool,
    existing_db: Option<std::sync::Arc<unbound_project::AssetDb>>,
) -> Option<BackgroundPrewarm> {
    let mut options = unbound_runtime::prewarm::PrewarmOptions::for_target(target);
    options.gpu_bc = gpu_bc;
    options.graphics_device = unbound_runtime::graphics_device::get();
    options.existing_db = existing_db;
    if let Some(scene) = scene {
        options.priority_scenes.push(scene.to_string());
    }
    let progress = unbound_runtime::prewarm::PrewarmProgress::new();
    let thread_progress = progress.clone();
    let project_owned = project.clone();
    let (done_tx, done_rx) = std::sync::mpsc::sync_channel::<()>(1);

    let join = match std::thread::Builder::new()
        .name("unbound-prewarm-driver".into())
        .spawn(move || {
            struct FinishGuard(unbound_runtime::prewarm::PrewarmProgressHandle);
            impl Drop for FinishGuard {
                fn drop(&mut self) {
                    let phase = self.0.phase();
                    if !matches!(
                        phase,
                        unbound_runtime::prewarm::PrewarmPhase::Done
                            | unbound_runtime::prewarm::PrewarmPhase::Cancelled
                    ) {
                        let terminal = if self.0.is_cancelled() {
                            unbound_runtime::prewarm::PrewarmPhase::Cancelled
                        } else {
                            unbound_runtime::prewarm::PrewarmPhase::Done
                        };
                        self.0
                            .phase
                            .store(terminal as u8, std::sync::atomic::Ordering::Release);
                    }
                }
            }
            let _finish_guard = FinishGuard(thread_progress.clone());
            let result = unbound_runtime::prewarm::PrewarmEngine::new(&project_owned, options)
                .with_progress(thread_progress)
                .run();
            match result {
                Ok(report) => {
                    tracing::info!(
                        "upfront prewarm {} in {:.2}s: {}/{} assets ({} cached, {} imported, {} deferred, {} failed, {:.1} MB)",
                        if report.cancelled { "cancelled" } else { "finished" },
                        (report.elapsed_ms as f64) / 1000.0,
                        report.skipped_cached + report.imported + report.deferred + report.failed,
                        report.total_assets,
                        report.skipped_cached,
                        report.imported,
                        report.deferred,
                        report.failed,
                        (report.bytes_cached as f64) / (1024.0 * 1024.0),
                    );
                }
                Err(err) => {
                    tracing::warn!("upfront prewarm failed ({err:#}); continuing");
                }
            }
            let _ = done_tx.try_send(());
        }) {
        Ok(handle) => handle,
        Err(err) => {
            tracing::warn!("cannot spawn background prewarm thread ({err:#}); skipping prewarm");
            return None;
        }
    };

    // Wait briefly (matching the modal's anti-flash delay) so warm projects with 0 uncached
    // assets finish completely before opening the Editor window with zero modal flash.
    if done_rx
        .recv_timeout(unbound_editor_ui::panels::prewarm_modal::DEFAULT_MODAL_SHOW_DELAY)
        .is_ok()
    {
        let _ = join.join();
        return None;
    }

    Some(BackgroundPrewarm {
        progress,
        join: Some(join),
    })
}

/// Launches the standalone Unbound Hub (project launcher) GUI. If the user selects or creates
/// a project, spawns the full Editor on that project cleanly.
pub fn launch_hub(
    theme: Option<String>,
    screenshot: Option<PathBuf>,
    frames: Option<u32>,
) -> Result<()> {
    let initial_theme = theme
        .as_deref()
        .and_then(unbound_editor_ui::ThemePreset::from_name)
        .unwrap_or(unbound_editor_ui::ThemePreset::Noir);
    let outcome = unbound_editor_ui::run_launcher(unbound_editor_ui::LauncherOptions {
        initial_theme,
        screenshot,
        frames,
        dotnet_checker: Some(std::sync::Arc::new(|| {
            unbound_host::dotnet_root().map_err(|e| format!("{e:#}"))
        })),
    })?;
    if let Some(unbound_editor_ui::LauncherOutcome::OpenProject {
        path,
        unity_override,
    }) = outcome
    {
        let project_path = unbound_editor_ui::launcher::strip_windows_verbatim(&path);
        let exe = std::env::current_exe().context("locate unbound executable")?;
        let mut cmd = std::process::Command::new(exe);
        cmd.arg("edit").arg("-p").arg(&project_path);
        if let Some(unity) = unity_override {
            let unity = unbound_editor_ui::launcher::strip_windows_verbatim(&unity);
            cmd.arg("--unity").arg(unity);
        }
        if let Some(t) = theme {
            cmd.arg("--theme").arg(t);
        }
        let status = cmd
            .status()
            .context("launching Unbound Editor for selected project")?;
        if !status.success() {
            let code = status.code().unwrap_or(1);
            anyhow::bail!("Unbound Editor exited with status {code}");
        }
    }
    Ok(())
}

pub fn edit(args: &ProjectArgs, edit: EditArgs) -> Result<()> {
    let screenshot = edit
        .screenshot
        .as_deref()
        .map(from_current_dir)
        .transpose()?;
    let frames = crate::edit_session::resolve_edit_frame_limit(edit.frames, screenshot.as_deref());

    // Open Unbound Hub when explicitly requested or when invoked without a project in a non-Unity folder.
    let should_open_hub = edit.hub
        || (!edit.headless
            && !edit.mcp_stdio
            && edit.mcp_http.is_none()
            && args.project == std::path::Path::new(".")
            && !unbound_editor_ui::launcher::is_valid_unity_project(&args.project));
    if should_open_hub {
        return launch_hub(edit.theme, screenshot, frames);
    }

    // Redirect OS fd 1 -> stderr BEFORE any project/GPU/CoreCLR startup so `--mcp-stdio`
    // carries 100% pure JSON-RPC 2.0 frames even if managed code or plugins write to stdout.
    let stdio_out = if edit.mcp_stdio {
        Some(unbound_mcp::StdioTransport::redirect_stdout_to_stderr()?)
    } else {
        None
    };

    let http_addr = match &edit.mcp_http {
        Some(addr) => Some(
            addr.parse::<std::net::SocketAddr>()
                .with_context(|| format!("--mcp-http {addr}: expected ADDRESS:PORT"))?,
        ),
        None => None,
    };

    let mcp_tools_env = std::env::var("UNBOUND_MCP_TOOLS").ok();
    let mcp_tools_mode =
        unbound_mcp::McpToolsMode::resolve(edit.mcp_tools.as_deref(), mcp_tools_env.as_deref())
            .map_err(|msg| anyhow::anyhow!("{msg}"))?;

    let project = open_in_editor(args)?;
    let target = args.resolved_target();
    crate::editor_launch::install(&project.install.editor_executable());

    let (width, height) = match &edit.size {
        Some(size) => parse_size(size)?,
        None if edit.headless => project.settings.default_screen_for(&target),
        None => (2560, 1500),
    };
    let (width, height) = if edit.headless {
        (width.max(64), height.max(64))
    } else {
        unbound_app::fitted_window_size(width, height)
    };

    let initial_snapshot = unbound_mcp::StatusSnapshot {
        phase: unbound_mcp::SessionPhase::Starting,
        mode: "Starting".into(),
        is_playing: false,
        is_paused: false,
        session_generation: 1,
        project_path: project.root.display().to_string(),
        unity_version: project.version.to_string(),
        viewport_width: width.max(1) as u32,
        viewport_height: height.max(1) as u32,
        headless: edit.headless,
        ..Default::default()
    };

    let mcp_auth_token = edit.mcp_auth_token.or_else(|| {
        std::env::var("UNBOUND_MCP_AUTH_TOKEN")
            .ok()
            .filter(|v| !v.is_empty())
    });
    let mcp_config = unbound_mcp::McpConfig {
        enable_stdio: edit.mcp_stdio,
        http_addr,
        http_auth_token: mcp_auth_token,
        http_session_file: http_addr.map(|_| {
            project
                .unbound_dir()
                .join("EditSession")
                .join("mcp-http.json")
        }),
        initial_snapshot,
        shutdown_on_stdio_eof: Some(edit.mcp_stdio && http_addr.is_none() && edit.headless),
        tools_mode: mcp_tools_mode,
    };
    let mcp = unbound_mcp::McpServer::start_with_stdio_file(mcp_config, stdio_out)?;
    if let Some(url) = mcp.http_url() {
        eprintln!("MCP HTTP listening on {url}");
        if let Some(session_file) = mcp.http_session_file() {
            eprintln!("MCP HTTP session file: {}", session_file.display());
        }
        tracing::info!("MCP HTTP listening on {url}");
    }
    crate::edit_session::install_console_sink(mcp.shared().clone());

    let command_line = vec![
        crate::editor_launch::normalized(&project.install.editor_executable()),
        "-projectPath".into(),
        project.root.display().to_string(),
    ];

    let play_mode_ram_cache = edit.play_mode_ram_cache || env_flag("UNBOUND_PLAY_MODE_RAM_CACHE");
    let skip_prewarm = edit.no_prewarm || env_flag("UNBOUND_NO_PREWARM");

    let options = unbound_runtime::GameOptions {
        target: target.clone(),
        mode: mode(args),
        scene: edit.scene.clone(),
        simulate_touch: false,
        edit_mode: true,
        interactive_edit_mode: true,
        play_mode_ram_cache,
        code_optimization: unbound_project::CodeOptimization::Debug,
        command_line,
        player_prefs: edit
            .player_prefs
            .as_deref()
            .map(from_current_dir)
            .transpose()?,
        persistent_data_path: edit
            .persistent_data_path
            .as_deref()
            .map(from_current_dir)
            .transpose()?,
        screen: Some((width, height)),
        virtual_players: Vec::new(),
    };

    let gpu_started = choose_graphics_device(&project, edit.forced_device, true, edit.force_gfx_mt);
    configure_editor_mobile_texture_bypass();
    if let Err(e) = &gpu_started {
        if !edit.headless {
            return Err(anyhow::anyhow!("{e:#}"));
        }
        if screenshot.is_some() {
            return Err(anyhow::anyhow!(
                "headless edit --screenshot requires an available GPU device: {e:#}"
            ));
        }
        tracing::warn!(
            "headless edit mode could not start GPU device ({e:#}); continuing without GPU screenshots"
        );
    }
    unbound_app::initialize_display();
    if !edit.headless
        && project.version.measured_family() == Some(unbound_compat::MeasuredFamily::Unity6000_0)
    {
        unbound_app::initialize_keyboard();
    }

    let (shader_compiler, mut shader_roots, builtin_roots) = shader_setup(&project, &target);
    shader_roots.extend(builtin_roots);
    let backend = std::sync::Arc::new(
        unbound_app::backend::GpuBackend::with_shader_roots_and_rules(
            shader_roots.clone(),
            unbound_compat::ShaderKeywordRules::for_release(project.version),
        ),
    );
    let ime_supported = ime_supported_for(project.version);
    if edit.headless {
        if ime_supported {
            unbound_runtime::ime::attach_silent_unavailable();
        }
        let headless_renderer = if gpu_started.is_ok() {
            Some(unbound_app::init_headless_renderer(
                &backend,
                &shader_roots,
                Some(shader_compiler),
                project.version.measured_family()
                    == Some(unbound_compat::MeasuredFamily::Unity6000_0),
            )?)
        } else {
            None
        };
        if !skip_prewarm {
            let gpu_bc = headless_renderer
                .as_ref()
                .is_some_and(|_| unbound_runtime::state::gpu_bc7());
            if let Err(err) = run_startup_prewarm(
                &project,
                &target,
                edit.scene.as_deref(),
                gpu_bc,
                edit.mcp_stdio,
            ) {
                tracing::warn!("upfront prewarm failed ({err:#}); continuing startup");
            }
        }
        let mut game = unbound_runtime::Game::start_with_backend(
            &project,
            &options,
            if headless_renderer.is_some() {
                Some(backend.clone())
            } else {
                None
            },
        )?;
        if edit.watch {
            let _ = game.watch();
        }
        if let Some(fps) = edit.fixed_fps {
            game.fix_frame_rate(fps);
        }
        let (headless_bridge, headless_overlay): (
            Option<std::sync::Arc<unbound_editor_ui::EditorBridge>>,
            Option<Box<dyn unbound_app::overlay::EditorOverlay>>,
        ) = if screenshot.is_some() {
            let initial_theme = edit
                .theme
                .as_deref()
                .and_then(unbound_editor_ui::ThemePreset::from_name)
                .unwrap_or(unbound_editor_ui::ThemePreset::Noir);
            let gui_bridge = unbound_editor_ui::EditorBridge::new(mcp.shared().clone());
            let reopen_hub_flag = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
            let editor_overlay = unbound_editor_ui::EditorApp::new_headless(
                gui_bridge.clone(),
                initial_theme,
                reopen_hub_flag,
            );
            (Some(gui_bridge), Some(Box::new(editor_overlay)))
        } else {
            (None, None)
        };
        let session = crate::edit_session::EditSession::new(
            game,
            mcp,
            project.root.clone(),
            project.unbound_dir(),
            target.clone(),
            edit.watch,
            width,
            height,
            headless_renderer,
            headless_bridge,
        );
        return session.run_headless_loop(frames, screenshot, headless_overlay);
    }

    // Record opened project in Unbound Hub's recent projects store.
    unbound_editor_ui::launcher::record_recent_project(&project.root);

    if ime_supported {
        unbound_app::initialize_ime();
    }
    let mut game =
        unbound_runtime::Game::start_with_backend(&project, &options, Some(backend.clone()))?;
    if edit.watch {
        let _ = game.watch();
    }
    if let Some(fps) = edit.fixed_fps {
        game.fix_frame_rate(fps);
    }

    // Launch upfront pre-warming on a background thread (reusing the already-scanned AssetDb)
    // so warm projects finish inside the 150ms anti-flash window with zero modal, while cold
    // projects immediately show the interactive "Importing Assets" progress modal with Cancel.
    let bg_prewarm = if !skip_prewarm {
        let gpu_bc = std::env::var_os("UNBOUND_NO_TEXTURE_COMPRESSION").is_none();
        spawn_gui_prewarm(
            &project,
            &target,
            edit.scene.as_deref(),
            gpu_bc,
            unbound_runtime::state::current_db(),
        )
    } else {
        None
    };

    let title = if project.settings.product_name.is_empty() {
        "Unbound Editor".to_string()
    } else {
        format!("{} — Unbound Editor", project.settings.product_name)
    };
    let initial_theme = edit
        .theme
        .as_deref()
        .and_then(unbound_editor_ui::ThemePreset::from_name)
        .unwrap_or(unbound_editor_ui::ThemePreset::Noir);
    let gui_bridge = unbound_editor_ui::EditorBridge::new(mcp.shared().clone());
    let reopen_hub_flag = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));
    let editor_overlay = unbound_editor_ui::EditorApp::new(
        gui_bridge.clone(),
        initial_theme,
        reopen_hub_flag.clone(),
    )
    .with_prewarm_progress(bg_prewarm.as_ref().map(|bg| bg.progress.clone()));
    let session = crate::edit_session::EditSession::new(
        game,
        mcp,
        project.root.clone(),
        project.unbound_dir(),
        target,
        edit.watch,
        width,
        height,
        None,
        Some(gui_bridge),
    )
    .with_prewarm_progress(bg_prewarm.as_ref().map(|bg| bg.progress.clone()));
    unbound_app::run_with_overlay(
        Box::new(session),
        backend,
        unbound_app::AppOptions {
            title,
            width: width.max(1) as u32,
            height: height.max(1) as u32,
            screenshot,
            frames,
            snapshots: Vec::new(),
            shader_roots,
            shader_compiler: Some(shader_compiler),
            remote: None,
            mac_warp_measured: project.version.measured_family()
                == Some(unbound_compat::MeasuredFamily::Unity6000_0),
            mac_pen_measured: project.version.measured_family()
                == Some(unbound_compat::MeasuredFamily::Unity6000_0),
            linux_warp_measured: project.version.measured_family()
                == Some(unbound_compat::MeasuredFamily::Unity6000_0),
            ime_supported,
            metal_packed_measured: project.version.measured_family()
                == Some(unbound_compat::MeasuredFamily::Unity6000_0),
            ..Default::default()
        },
        Box::new(editor_overlay),
    )?;
    drop(bg_prewarm);
    if reopen_hub_flag.load(std::sync::atomic::Ordering::SeqCst) {
        let exe = std::env::current_exe().context("locate unbound executable")?;
        let mut cmd = std::process::Command::new(exe);
        cmd.arg("edit").arg("--hub");
        if let Some(t) = edit.theme {
            cmd.arg("--theme").arg(t);
        }
        let _ = cmd.status();
    }
    Ok(())
}

#[cfg(test)]
mod command_line_path_tests {
    use super::*;

    /// `--player-prefs prefs.xml` names a file of the directory Unbound was started in: the game
    /// runs in the project view, which every run builds anew.
    #[test]
    fn a_relative_path_is_relative_to_the_start_directory() {
        // The recorded start directory, not the working directory, is the base (the game's host
        // moves the working directory while the game runs).
        let recorded = std::env::temp_dir().join("unbound-start-directory");
        let _ = START_DIRECTORY.set(recorded);
        let start = START_DIRECTORY.get().unwrap().clone();
        assert_ne!(start, std::env::current_dir().unwrap());
        assert_eq!(
            from_current_dir(Path::new("prefs.xml")).unwrap(),
            start.join("prefs.xml")
        );
        assert_eq!(
            from_current_dir(Path::new("saves/data")).unwrap(),
            start.join("saves/data")
        );
        let absolute = std::env::temp_dir().join("elsewhere.xml");
        assert_eq!(from_current_dir(&absolute).unwrap(), absolute);
    }
}

#[cfg(test)]
mod stub_generation_tests {
    use super::*;

    #[test]
    fn api_build_outputs_do_not_depend_on_runtime_location() {
        let source = Path::new("/checkout/managed/UnityEngine");
        assert_eq!(
            api_build_target(source, None).unwrap(),
            Path::new("/checkout/target")
        );
        assert_eq!(
            api_build_target(source, Some("/private/build".into())).unwrap(),
            Path::new("/private/build")
        );
        assert_eq!(
            api_build_target(source, Some("isolated".into())).unwrap(),
            Path::new("/checkout/isolated")
        );
        assert!(api_build_target(Path::new("/"), None).is_err());
    }

    fn report(errors: &[&str]) -> StubReport {
        serde_json::from_value(json!({
            "outputDir": "arbitrary-output", "modules": [], "newTypes": 0, "extendedTypes": 0,
            "members": 0, "skipped": [], "conflicts": [], "errors": errors,
            "changedFiles": 0, "milliseconds": 0
        }))
        .unwrap()
    }

    #[test]
    fn uncovered_types_fail_the_generator_command() {
        let error = report(&["UnityEngine.JointSpring: the hand-written type is not partial"])
            .ensure_complete()
            .unwrap_err()
            .to_string();
        assert!(error.contains("JointSpring") && error.contains("not partial"));
    }

    #[test]
    fn stale_and_mistyped_table_entries_fail_the_generator_command() {
        for reason in [
            "absent from the reference assemblies",
            "invalid expression for float",
        ] {
            let diagnostic = format!("stub default UnityEngine.Missing.value: {reason}");
            assert!(
                report(&[&diagnostic])
                    .ensure_complete()
                    .unwrap_err()
                    .to_string()
                    .contains(&diagnostic)
            );
        }
        assert!(report(&[]).ensure_complete().is_ok());
    }

    #[test]
    fn session_state_handoff_file_writes_unique_private_snapshot() {
        let payload = r#"{"version":1,"typed":true,"ints":{"guard":1}}"#;
        let path_a = super::write_session_state_file(payload).unwrap();
        let path_b = super::write_session_state_file(payload).unwrap();
        assert_ne!(path_a, path_b);
        assert_eq!(std::fs::read_to_string(&path_a).unwrap(), payload);
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let mode = std::fs::metadata(&path_a).unwrap().permissions().mode() & 0o777;
            assert_eq!(mode, 0o600);
        }
        let _ = std::fs::remove_file(path_a);
        let _ = std::fs::remove_file(path_b);
    }

    #[test]
    fn leave_directory_for_relaunch_restores_working_directory_outside_project_view() {
        const CHILD_ENV: &str = "UNBOUND_TEST_RELAUNCH_CWD_CHILD";
        if std::env::var_os(CHILD_ENV).is_none() {
            // Run in an isolated child process so mutating process-global CWD never races
            // sibling unit tests running concurrently in this test binary.
            let exe = std::env::current_exe().unwrap();
            let status = std::process::Command::new(exe)
                .env(CHILD_ENV, "1")
                .args([
                    "--exact",
                    "commands::stub_generation_tests::leave_directory_for_relaunch_restores_working_directory_outside_project_view",
                    "--nocapture",
                ])
                .status()
                .unwrap();
            assert!(status.success(), "child CWD test failed: {status}");
            return;
        }

        struct RestoreCwd(PathBuf);
        impl Drop for RestoreCwd {
            fn drop(&mut self) {
                let _ = std::env::set_current_dir(&self.0);
            }
        }

        let _restore = RestoreCwd(std::env::current_dir().unwrap());
        let base =
            std::env::temp_dir().join(format!("unbound-relaunch-cwd-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let view = base.join("ProjectView");
        std::fs::create_dir_all(&view).unwrap();
        let start = base.join("start");
        std::fs::create_dir_all(&start).unwrap();

        std::env::set_current_dir(&view).unwrap();
        super::leave_directory_for_relaunch(&start).unwrap();
        assert_eq!(
            std::env::current_dir().unwrap().canonicalize().unwrap(),
            start.canonicalize().unwrap()
        );
        // Removing ProjectView succeeds once CWD has moved outside it.
        std::fs::remove_dir_all(&view).unwrap();

        drop(_restore);
        let _ = std::fs::remove_dir_all(&base);
    }

    #[test]
    fn shaders_command_skips_grab_pass_without_vertex_program() {
        let dir =
            std::env::temp_dir().join(format!("unbound_grab_pass_cmd_test_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let shader_path = dir.join("GrabTest.shader");
        std::fs::write(
            &shader_path,
            r#"Shader "Tests/GrabPassZero" {
    SubShader {
        GrabPass {
            Name "BASE"
            Tags { "LightMode" = "Always" }
        }
        Pass {
            Name "BASE"
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            Texture2D _GrabTexture;
            SamplerState sampler_GrabTexture;
            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            float4 frag(float4 p : SV_POSITION) : SV_Target {
                return _GrabTexture.Sample(sampler_GrabTexture, float2(0.5, 0.5));
            }
            ENDHLSL
        }
    }
}
"#,
        )
        .unwrap();
        let index = unbound_shaders::shaderlab::ShaderIndex::scan_for(
            std::slice::from_ref(&dir),
            Some(unbound_shaders::shaderlab::SelectionRules::Unity6000_0),
        );
        let mut resolver = unbound_shaders::materials::Resolver::new(index);
        let material = unbound_shaders::materials::Material {
            shader: "Tests/GrabPassZero".into(),
            ..Default::default()
        };
        let resolved = resolver.resolve(&material);
        assert_eq!(resolved.passes.len(), 2);
        assert_eq!(resolved.passes[0].grab.as_deref(), Some("_GrabTexture"));
        let mut compiler =
            unbound_shaders::ShaderCompiler::new(unbound_shaders::Settings::default()).unwrap();
        let passes = super::select_cli_passes(&resolved, "");
        let (summary, failures) = super::compile_resolved_passes(&mut compiler, &passes);
        assert!(failures.is_empty(), "unexpected failures: {failures:?}");
        assert_eq!(summary.len(), 2);
        assert_eq!(summary[0], "grab _GrabTexture");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn select_cli_passes_includes_urp_forward_and_2d_passes() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_urp_cli_passes_test_{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let shader_path = dir.join("UrpForwardAnd2D.shader");
        std::fs::write(
            &shader_path,
            r#"Shader "Tests/UrpForwardAnd2D" {
    SubShader {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Pass {
            Tags { "LightMode"="UniversalForward" }
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            float4 frag() : SV_Target { return float4(1, 1, 1, 1); }
            ENDHLSL
        }
        Pass {
            Tags { "LightMode"="Universal2D" }
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            float4 frag() : SV_Target { return float4(0, 1, 0, 1); }
            ENDHLSL
        }
        Pass {
            Tags { "LightMode"="ShadowCaster" }
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            float4 frag() : SV_Target { return float4(0, 0, 0, 1); }
            ENDHLSL
        }
    }
}"#,
        )
        .unwrap();

        let mut index = unbound_shaders::shaderlab::ShaderIndex::scan(&[dir.clone()]);
        index.set_pipeline("UniversalPipeline");
        let mut resolver = unbound_shaders::materials::Resolver::new(index);
        let material = unbound_runtime::render_protocol::owned::Material {
            shader: "Tests/UrpForwardAnd2D".to_string(),
            ..Default::default()
        };
        let resolved = resolver.resolve(&material);
        assert!(resolved.passes.is_empty());
        let urp_passes = super::select_cli_passes(&resolved, "UniversalPipeline");
        assert_eq!(
            urp_passes.len(),
            2,
            "expected UniversalForward + Universal2D, excluding ShadowCaster"
        );
        let builtin_passes = super::select_cli_passes(&resolved, "");
        assert!(builtin_passes.is_empty());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn prewarm_and_edit_share_identical_android_texture_cache_keys() {
        use unbound_assets::{Importer, TextureImporter, texture};

        let saved = texture::desktop_mobile_compression_bypass();

        // Simulate a cold standalone `unbound prewarm` process starting from NONE.
        texture::set_desktop_mobile_compression_bypass(texture::MobileCompressionBypass::NONE);
        let exact_importer = TextureImporter {
            build_target: "Android".into(),
            compress: true,
            gamma: false,
            normal_maps_xyz: false,
            mobile_compression_bypass: None,
            ..TextureImporter::default()
        };
        let exact_key = exact_importer.options_key();

        // Both `commands::prewarm` and `commands::edit` call `configure_editor_mobile_texture_bypass`.
        super::configure_editor_mobile_texture_bypass();
        let prewarm_bypass = texture::desktop_mobile_compression_bypass();
        let prewarm_key = exact_importer.options_key();

        // Re-apply as `commands::edit` does; the resulting bypass and cache key must be identical.
        super::configure_editor_mobile_texture_bypass();
        let edit_bypass = texture::desktop_mobile_compression_bypass();
        let edit_key = exact_importer.options_key();

        // Restore prior process-wide setting before asserting.
        texture::set_desktop_mobile_compression_bypass(saved);

        assert_eq!(prewarm_bypass, edit_bypass);
        assert_eq!(prewarm_key, edit_key);
        if std::env::var_os("UNBOUND_EXACT_MOBILE_COMPRESSION").is_none()
            && std::env::var_os("UNBOUND_FAST_MOBILE_TEXTURES").is_none()
        {
            assert_ne!(
                prewarm_key, exact_key,
                "default desktop prewarm must enable mobile texture bypass so cache keys match `unbound edit`"
            );
            assert!(
                prewarm_key.contains("+bypass-astc-hdr"),
                "expected mobile bypass suffix in options key, got {prewarm_key}"
            );
        }
    }
}

fn ime_supported_for(version: unbound_compat::UnityVersion) -> bool {
    (cfg!(target_os = "macos") || cfg!(target_os = "linux"))
        && version.measured_family() == Some(unbound_compat::MeasuredFamily::Unity6000_0)
}

/// `unbound dump`: a binary serialized file's objects as JSON, one per line of the array.
pub fn dump(file: &std::path::Path) -> anyhow::Result<()> {
    use anyhow::Context;
    let data = std::fs::read(file).with_context(|| format!("reading {}", file.display()))?;
    anyhow::ensure!(
        unbound_assets::serialized::is_binary(&data),
        "{}: not a binary serialized file",
        file.display()
    );
    fn json(value: &unbound_yaml::Value) -> serde_json::Value {
        match value {
            unbound_yaml::Value::Null => serde_json::Value::Null,
            unbound_yaml::Value::Scalar(s) => serde_json::Value::String(s.clone()),
            unbound_yaml::Value::Seq(items) => items.iter().map(json).collect(),
            unbound_yaml::Value::Map(map) => serde_json::Value::Object(
                map.iter().map(|(k, v)| (k.to_string(), json(v))).collect(),
            ),
        }
    }
    let objects: Vec<serde_json::Value> = unbound_assets::serialized::documents(&data)?
        .iter()
        .map(|doc| {
            serde_json::json!({
                "classId": doc.class_id, "fileId": doc.file_id, "type": doc.type_name,
                "fields": json(&doc.body),
            })
        })
        .collect();
    println!("{}", serde_json::to_string_pretty(&objects)?);
    Ok(())
}
