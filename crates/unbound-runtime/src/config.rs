//! Preparing a game to start: compile its code, make the module facades, and describe the project
//! to the managed engine (`GameConfig` in managed/Unbound.Host/Game.cs).
use anyhow::{Context, Result, bail};
use rayon::prelude::*;
use serde::Deserialize;
use serde_json::{Value as Json, json};
use std::{
    collections::{BTreeMap, BTreeSet, HashMap},
    path::{Path, PathBuf},
    time::Instant,
};
use unbound_compat::{CompileMode, MeasuredFamily};
use unbound_host::ManagedRuntime;
use unbound_project::{
    CodeOptimization, Project, assetdb::read_meta_guid, compile::CompileResponse,
};
use unbound_yaml::Value;

#[derive(Debug, Clone)]
pub struct GameOptions {
    /// Active build target group: `Standalone`, `Android`, `iOS`, ...
    pub target: String,
    pub mode: CompileMode,
    /// The scene to start with (`Assets/...`); the first enabled build scene when unset.
    pub scene: Option<String>,
    /// Turn the left mouse button into a touch, for mobile games.
    pub simulate_touch: bool,
    /// Start the Editor in Edit mode, as `unbound test` and virtual players do.
    /// Editor callbacks run while the scene waits for Play mode.
    pub edit_mode: bool,
    /// Start an interactive Edit-mode session (`unbound edit`) where the editor stays alive
    /// across Edit/Play transitions and accepts live control calls.
    pub interactive_edit_mode: bool,
    /// Optional opt-in in-memory RAM cache of decoded scene documents across Edit/Play transitions
    /// (OFF by default to avoid extra RAM usage).
    pub play_mode_ram_cache: bool,
    /// The Editor's command line as editor code reads it (`Environment.GetCommandLineArgs`):
    /// Unity's executable and options. Empty: just the executable.
    pub command_line: Vec<String>,
    /// How script assemblies are compiled: the Editor's Code Optimization mode.
    pub code_optimization: CodeOptimization,
    /// A PlayerPrefs file of the run's own instead of the Editor's.
    pub player_prefs: Option<PathBuf>,
    /// Application.persistentDataPath of the run's own instead of the Editor's.
    pub persistent_data_path: Option<PathBuf>,
    /// The Game view's size in rendering pixels (the window's, headless runs included), which
    /// scripts see from the first callback of Play mode on; None in `unbound test`'s Edit-mode
    /// runs, whose size before the first frame is unmeasured.
    pub screen: Option<(i32, i32)>,
    /// Multiplayer Play Mode virtual players requested via `--virtual-player` (names or 1-based
    /// indices) to activate via the package's own `UnityPlayer.Activate` path at startup.
    pub virtual_players: Vec<String>,
}

/// Where a Unity release's module facades are kept: they depend on the release alone, so they
/// live in the global cache, `<cache>/facades/<unity-version>/`.
pub fn facades_dir(project: &Project) -> PathBuf {
    unbound_project::cache_root()
        .join("facades")
        .join(project.version.to_string())
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct FacadeReport {
    pub output_dir: PathBuf,
    pub reused: bool,
    pub assemblies: u32,
    pub types: u32,
    pub milliseconds: u64,
}

pub fn ensure_facades(project: &Project, runtime: &ManagedRuntime) -> Result<FacadeReport> {
    runtime.call(
        "facades",
        &json!({
            "unityManagedEngineDir": project.install.managed_engine_dir(),
            "platformModules": project.install.platform_modules(),
            "outputDir": facades_dir(project),
        }),
    )
}

/// The plugin DLLs the game loads, as `view` names them, each with its asset GUID: every copy of
/// an assembly, since scripts are named through the GUID of the copy a scene or prefab used (the
/// managed side binds each assembly name to its highest version).
fn plugin_assemblies(
    plugins: &BTreeSet<PathBuf>,
    known_plugins: Option<&[unbound_project::plugins::Plugin]>,
    view: impl Fn(&Path) -> PathBuf,
) -> Vec<Json> {
    let known_guids: HashMap<&Path, Option<String>> = known_plugins
        .into_iter()
        .flatten()
        .map(|p| (p.file.as_path(), p.guid.map(|g| g.to_string())))
        .collect();
    plugins
        .iter()
        .filter_map(|plugin| {
            let name = plugin.file_stem()?.to_str()?;
            let guid = match known_guids.get(plugin.as_path()) {
                Some(guid) => guid.clone(),
                None => meta_guid(plugin),
            };
            Some(json!({
                "name": name,
                "dll": view(plugin),
                "pluginGuid": guid,
            }))
        })
        .collect()
}

fn meta_guid(file: &Path) -> Option<String> {
    read_meta_guid(Path::new(&format!("{}.meta", file.display()))).map(|g| g.to_string())
}

const SCRIPT_CLASS_CACHE_MAGIC: &[u8; 4] = b"USC1";
const SCRIPT_CLASS_CACHE_VERSION: u32 = 2;
const SCRIPT_CLASS_CACHE_FILE: &str = "script-classes-v1.bin";
const RACY_MTIME_MARGIN_NS: u128 = 2_000_000_000;

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct CachedScriptClass {
    pub(crate) mtime_ns: u128,
    pub(crate) len: u64,
    pub(crate) ino: u64,
    pub(crate) class: Option<(String, String)>,
}

pub(crate) struct ScriptClassCache {
    path: PathBuf,
    recorded_at_ns: u128,
    entries: HashMap<String, CachedScriptClass>,
    dirty: bool,
}

fn now_unix_ns() -> u128 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_or(0, |d| d.as_nanos())
}

pub(crate) fn script_file_stamp(file: &Path) -> Option<(u128, u64, u64)> {
    let stat = std::fs::metadata(file).ok()?;
    let mtime_ns = stat
        .modified()
        .ok()
        .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
        .map_or(0, |d| d.as_nanos());
    #[cfg(unix)]
    let ino = {
        use std::os::unix::fs::MetadataExt;
        stat.ino()
    };
    #[cfg(not(unix))]
    let ino = 0u64;
    (mtime_ns != 0).then_some((mtime_ns, stat.len(), ino))
}

impl ScriptClassCache {
    pub(crate) fn load(imports_dir: &Path) -> Self {
        let path = imports_dir.join(SCRIPT_CLASS_CACHE_FILE);
        let (recorded_at_ns, entries) = std::fs::read(&path)
            .ok()
            .and_then(|bytes| Self::decode(&bytes))
            .unwrap_or_default();
        Self {
            path,
            recorded_at_ns,
            entries,
            dirty: false,
        }
    }

    fn decode(bytes: &[u8]) -> Option<(u128, HashMap<String, CachedScriptClass>)> {
        fn take<'a>(cur: &mut &'a [u8], n: usize) -> Option<&'a [u8]> {
            if cur.len() < n {
                return None;
            }
            let (head, tail) = cur.split_at(n);
            *cur = tail;
            Some(head)
        }
        fn take_u32(cur: &mut &[u8]) -> Option<u32> {
            Some(u32::from_le_bytes(take(cur, 4)?.try_into().ok()?))
        }
        fn take_u64(cur: &mut &[u8]) -> Option<u64> {
            Some(u64::from_le_bytes(take(cur, 8)?.try_into().ok()?))
        }
        fn take_u128(cur: &mut &[u8]) -> Option<u128> {
            Some(u128::from_le_bytes(take(cur, 16)?.try_into().ok()?))
        }
        fn take_str(cur: &mut &[u8]) -> Option<String> {
            let len = take_u32(cur)? as usize;
            let raw = take(cur, len)?;
            std::str::from_utf8(raw).ok().map(str::to_string)
        }
        let mut cursor = bytes;

        if take(&mut cursor, 4)? != SCRIPT_CLASS_CACHE_MAGIC {
            return None;
        }
        if take_u32(&mut cursor)? != SCRIPT_CLASS_CACHE_VERSION {
            return None;
        }
        let recorded_at_ns = take_u128(&mut cursor)?;
        let count = take_u32(&mut cursor)? as usize;
        if count > 1_000_000 {
            return None;
        }
        let mut entries = HashMap::with_capacity(count.min(4096));
        for _ in 0..count {
            let key = take_str(&mut cursor)?;
            let mtime_ns = take_u128(&mut cursor)?;
            let len = take_u64(&mut cursor)?;
            let ino = take_u64(&mut cursor)?;
            let has_class = take(&mut cursor, 1)?[0];
            let class = match has_class {
                0 => None,
                1 => {
                    let ns = take_str(&mut cursor)?;
                    let name = take_str(&mut cursor)?;
                    Some((ns, name))
                }
                _ => return None,
            };
            entries.insert(
                key,
                CachedScriptClass {
                    mtime_ns,
                    len,
                    ino,
                    class,
                },
            );
        }
        cursor.is_empty().then_some((recorded_at_ns, entries))
    }

    pub(crate) fn lookup(
        &self,
        key: &str,
        stamp: (u128, u64, u64),
    ) -> Option<Option<(String, String)>> {
        let entry = self.entries.get(key)?;
        if entry.mtime_ns != stamp.0 || entry.len != stamp.1 || entry.ino != stamp.2 {
            return None;
        }
        if self.recorded_at_ns.saturating_sub(entry.mtime_ns) < RACY_MTIME_MARGIN_NS {
            return None;
        }
        Some(entry.class.clone())
    }

    pub(crate) fn insert(&mut self, key: String, entry: CachedScriptClass) {
        let racy = self.recorded_at_ns.saturating_sub(entry.mtime_ns) < RACY_MTIME_MARGIN_NS;
        if self.entries.get(&key) != Some(&entry) || racy {
            self.entries.insert(key, entry);
            self.dirty = true;
        }
    }

    pub(crate) fn save(&mut self) -> Result<()> {
        use std::sync::atomic::{AtomicU64, Ordering};
        static SAVE_SEQ: AtomicU64 = AtomicU64::new(0);
        if !self.dirty {
            return Ok(());
        }
        if let Some(parent) = self.path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let recorded_at_ns = now_unix_ns();
        let mut out = Vec::with_capacity(28 + self.entries.len() * 96);
        out.extend_from_slice(SCRIPT_CLASS_CACHE_MAGIC);
        out.extend_from_slice(&SCRIPT_CLASS_CACHE_VERSION.to_le_bytes());
        out.extend_from_slice(&recorded_at_ns.to_le_bytes());
        out.extend_from_slice(&(self.entries.len() as u32).to_le_bytes());
        let push_str = |buf: &mut Vec<u8>, s: &str| {
            buf.extend_from_slice(&(s.len() as u32).to_le_bytes());
            buf.extend_from_slice(s.as_bytes());
        };
        for (key, entry) in &self.entries {
            push_str(&mut out, key);
            out.extend_from_slice(&entry.mtime_ns.to_le_bytes());
            out.extend_from_slice(&entry.len.to_le_bytes());
            out.extend_from_slice(&entry.ino.to_le_bytes());
            match &entry.class {
                None => out.push(0),
                Some((ns, name)) => {
                    out.push(1);
                    push_str(&mut out, ns);
                    push_str(&mut out, name);
                }
            }
        }
        let seq = SAVE_SEQ.fetch_add(1, Ordering::Relaxed);
        let tmp = self
            .path
            .with_extension(format!("bin.tmp.{}.{seq}", std::process::id()));
        if let Err(err) =
            std::fs::write(&tmp, &out).and_then(|()| std::fs::rename(&tmp, &self.path))
        {
            let _ = std::fs::remove_file(&tmp);
            return Err(err.into());
        }
        self.recorded_at_ns = recorded_at_ns;
        self.dirty = false;
        Ok(())
    }
}

/// A hint for code that compiles for mobile targets only: the files of the first errors branch on
/// `UNITY_ANDROID` or `UNITY_IOS` while the target is Standalone (the default when the Editor's
/// active build target is not known).
fn mobile_target_hint(compiled: &CompileResponse, target: &str) -> Option<String> {
    if target != "Standalone" {
        return None;
    }
    let mut files: Vec<&str> = compiled
        .assemblies
        .iter()
        .filter(|a| a.status == "failed")
        .flat_map(|a| a.errors.iter().take(10))
        .filter_map(|e| e.file.as_deref())
        .collect();
    files.sort_unstable();
    files.dedup();
    let platforms: std::collections::BTreeSet<&str> = files
        .iter()
        .filter_map(|f| std::fs::read_to_string(f).ok())
        .flat_map(|text| {
            text.lines()
                .filter(|l| {
                    let l = l.trim_start();
                    l.starts_with("#if") || l.starts_with("#elif")
                })
                .flat_map(|l| {
                    ["UNITY_ANDROID", "UNITY_IOS"]
                        .into_iter()
                        .filter(|p| l.contains(p))
                        .collect::<Vec<_>>()
                })
                .collect::<Vec<_>>()
        })
        .collect();
    if platforms.is_empty() {
        return None;
    }
    let targets: Vec<&str> = platforms
        .iter()
        .map(|p| {
            if *p == "UNITY_ANDROID" {
                "--target Android"
            } else {
                "--target iOS"
            }
        })
        .collect();
    Some(format!(
        "\nhint: the failing code branches on {} and compiles here for the Standalone target (the \
         default: the Editor's active build target is not known without the project's Library); \
         try {}",
        platforms.iter().copied().collect::<Vec<_>>().join(" and "),
        targets.join(" or ")
    ))
}

/// Builds the managed `AssemblyConfig` entries for every assembly in `entries` (paired with
/// optional compiled `(dll, pdb)` paths) plus every referenced managed plugin assembly.
pub(crate) fn assembly_configs<'a>(
    project: &Project,
    graph: &unbound_project::Graph,
    entries: impl IntoIterator<Item = (&'a str, Option<&'a Path>, Option<&'a Path>)>,
    db: Option<&unbound_project::AssetDb>,
    known_plugins: Option<&[unbound_project::plugins::Plugin]>,
) -> Result<Vec<Json>> {
    let mut assemblies = Vec::new();
    let mut plugins: BTreeSet<PathBuf> = BTreeSet::new();
    let mut class_cache = ScriptClassCache::load(&project.unbound_dir().join("Imports"));
    let file_aliases = db.is_none().then(|| project.compat_guid_aliases_by_file());
    // A response file's `-r` may name a plugin no assembly references otherwise (one with Auto
    // Reference off): it loads like the others; class library references do not.
    let mut project_plugins: Option<BTreeSet<PathBuf>> =
        known_plugins.map(|list| list.iter().map(|p| p.file.clone()).collect());
    for (name, dll, pdb) in entries {
        let script = graph
            .get(name)
            .with_context(|| format!("assembly `{name}` is missing from the script graph"))?;
        plugins.extend(script.plugins.iter().cloned());
        if let Some(r) = script
            .response_file
            .as_ref()
            .filter(|r| !r.references.is_empty() || !r.aliased.is_empty())
        {
            let known = project_plugins
                .get_or_insert_with(|| project.plugins().into_iter().map(|p| p.file).collect());
            plugins.extend(
                r.references
                    .iter()
                    .chain(r.aliased.iter().map(|(_, p)| p))
                    .filter(|p| known.contains(*p))
                    .cloned(),
            );
        }
        let resolved: Vec<(Vec<Json>, Option<(String, CachedScriptClass)>)> = script
            .sources
            .par_iter()
            .filter_map(|s| {
                let stem = s.file.file_stem()?.to_str()?.to_string();
                let guid = db
                    .and_then(|db| db.by_path(&s.path))
                    .map(|a| a.guid.to_string())
                    .or_else(|| meta_guid(&s.file))?;
                let key = s.file.to_string_lossy();
                let stamp = script_file_stamp(&s.file);
                let (class, update) = if let Some(stamp) = stamp
                    && let Some(cached) = class_cache.lookup(key.as_ref(), stamp)
                {
                    (cached, None)
                } else {
                    // The class the file declares (named like it, else its first type): the
                    // script is that class.
                    let parsed = unbound_project::script_class::read_source_text(&s.file)
                        .and_then(|text| unbound_project::script_class::script_class(&text, &stem));
                    let update = stamp.map(|(mtime_ns, len, ino)| {
                        (
                            key.into_owned(),
                            CachedScriptClass {
                                mtime_ns,
                                len,
                                ino,
                                class: parsed.clone(),
                            },
                        )
                    });
                    (parsed, update)
                };
                let (namespace, class_name) = match class {
                    Some((namespace, name)) => (Some(namespace), name),
                    None => (None, stem.clone()),
                };
                // Emit `unbound-compat.json` alias GUIDs BEFORE the primary `.meta` GUID so
                // `GameDomain.IndexSourceScripts` registers both in `s_ScriptsByGuid` while
                // keeping the canonical `.meta` GUID in `guidByType`.
                let mut entries = Vec::with_capacity(1);
                if let Some(db) = db {
                    for alias in db.alias_guids_for_path(&s.path) {
                        let alias_str = alias.to_string();
                        if alias_str != guid {
                            entries.push(json!({
                                "fileName": stem,
                                "className": class_name,
                                "guid": alias_str,
                                "namespace": namespace
                            }));
                        }
                    }
                } else if let Some(aliases) = file_aliases.as_ref().and_then(|m| {
                    m.get(&s.file)
                        .or_else(|| m.get(&unbound_project::landing(&s.file)))
                }) {
                    for alias_str in aliases {
                        if alias_str != &guid {
                            entries.push(json!({
                                "fileName": stem,
                                "className": class_name,
                                "guid": alias_str,
                                "namespace": namespace
                            }));
                        }
                    }
                }
                entries.push(json!({
                    "fileName": stem,
                    "className": class_name,
                    "guid": guid,
                    "namespace": namespace
                }));
                Some((entries, update))
            })
            .collect();
        let mut scripts = Vec::with_capacity(resolved.len());
        for (entries, update) in resolved {
            scripts.extend(entries);
            if let Some((key, cached)) = update {
                class_cache.insert(key, cached);
            }
        }
        // What CompilationPipeline reports about it, with Unity's project-relative paths.
        let sources: Vec<&str> = script.sources.iter().map(|s| s.path.as_str()).collect();
        let compiled_references: Vec<String> = script
            .plugins
            .iter()
            .map(|p| crate::view::unity_path(project, p))
            .collect();
        assemblies.push(json!({
            "name": name,
            "dll": dll
                .map(|d| json!(crate::view::to_view(project, d)))
                .unwrap_or_else(|| json!("")),
            "pdb": pdb.map(|d| crate::view::to_view(project, d)),
            "pluginGuid": Json::Null,
            "scripts": scripts,
            "sourcePath": script.sources.first().map(|s| &s.file),
            "editor": script.editor_only,
            "sources": sources,
            "defines": script.defines,
            "references": script.references,
            "compiledReferences": compiled_references,
            "asmdef": script.asmdef.as_ref().map(|a| crate::view::unity_path(project, a)),
            "rootNamespace": script.root_namespace,
            "allowUnsafe": script.allow_unsafe,
            "responseFile": script
                .response_file
                .as_ref()
                .map(|r| crate::view::unity_path(project, &r.path)),
            "responseFileDefines": script.response_file.as_ref().map(|r| &r.defines),
        }));
    }
    if !project.open_options.read_only
        && let Err(err) = class_cache.save()
    {
        tracing::warn!("cannot save the script class cache: {err:#}");
    }
    assemblies.extend(plugin_assemblies(&plugins, known_plugins, |p| {
        crate::view::to_view(project, p)
    }));
    Ok(assemblies)
}

/// Compiles the game and builds the configuration the managed engine starts from.
pub fn prepare(
    project: &Project,
    runtime: &ManagedRuntime,
    options: &GameOptions,
    plugins: &[unbound_project::plugins::Plugin],
) -> Result<Json> {
    prepare_with_scan(project, runtime, options, plugins, None, None)
}

/// As [`prepare`], reusing an already-scanned [`unbound_project::AssetDb`] and pre-walked script
/// list to avoid redundant project directory walks and `.meta` reads.
pub fn prepare_with_scan(
    project: &Project,
    runtime: &ManagedRuntime,
    options: &GameOptions,
    plugins: &[unbound_project::plugins::Plugin],
    db: Option<&unbound_project::AssetDb>,
    scanned_scripts: Option<&[unbound_project::assemblies::ScannedScript]>,
) -> Result<Json> {
    let start = Instant::now();
    let graph = project.script_graph_with_plugins_and_scan(
        options.mode,
        &options.target,
        plugins,
        db,
        scanned_scripts,
    )?;
    // Play mode runs inside the Editor, which has every editor assembly loaded (importers, editor
    // windows, [InitializeOnLoad] code); a player has none.
    let editor = options.mode == CompileMode::EditorPlayMode;
    let mut request =
        project.compile_request(&graph, options.mode, editor, options.code_optimization);
    request.path_map = crate::view::compile_path_map(project);
    let compiled: CompileResponse = runtime.call("compile", &request)?;
    if compiled.failed > 0 {
        let mut message = String::new();
        for assembly in compiled.assemblies.iter().filter(|a| a.status == "failed") {
            message.push_str(&format!("\n{}:", assembly.name));
            for error in assembly.errors.iter().take(10) {
                message.push_str(&format!("\n  {error}"));
            }
        }
        if let Some(hint) = mobile_target_hint(&compiled, &options.target) {
            message.push_str(&hint);
        }
        bail!("the game's code does not compile (as in the Editor, it cannot be played):{message}");
    }
    tracing::info!(
        "compiled {} assemblies ({} compiled, {} cached) in {}ms",
        compiled.assemblies.len(),
        compiled.compiled,
        compiled.cached,
        compiled.milliseconds
    );
    let facades = ensure_facades(project, runtime)?;

    let assemblies = assembly_configs(
        project,
        &graph,
        compiled.assemblies.iter().map(|result| {
            (
                result.name.as_str(),
                result.dll.as_deref(),
                result.pdb.as_deref(),
            )
        }),
        db,
        Some(plugins),
    )?;

    let settings = &project.settings;
    let build_scenes: Vec<Json> = settings
        .build_scenes
        .iter()
        .filter(|s| s.enabled)
        .map(|s| json!({ "path": s.path, "guid": s.guid.to_string() }))
        .collect();
    let first_scene = options.scene.clone().or_else(|| {
        settings
            .build_scenes
            .iter()
            .find(|s| s.enabled)
            .map(|s| s.path.clone())
    });
    // Non-interactive Edit mode (`unbound test`) opens no scene unless asked; interactive
    // `unbound edit` opens `--scene` or falls back to the first enabled build scene if present.
    let first_scene = if options.interactive_edit_mode {
        first_scene.unwrap_or_default()
    } else if options.edit_mode {
        options.scene.clone().unwrap_or_default()
    } else {
        first_scene.context("no scene to start: the build settings list none; pass --scene")?
    };

    let company = if settings.company_name.is_empty() {
        "DefaultCompany"
    } else {
        &settings.company_name
    };
    let product = if settings.product_name.is_empty() {
        "Game"
    } else {
        &settings.product_name
    };
    // Application.persistentDataPath as the Editor of this OS has it.
    let persistent = if cfg!(target_os = "macos") {
        unbound_project::install::home().join("Library/Application Support")
    } else if cfg!(windows) {
        unbound_project::install::home().join("AppData/LocalLow")
    } else {
        unbound_project::install::home().join(".config/unity3d")
    }
    .join(company)
    .join(product);
    let persistent = options.persistent_data_path.clone().unwrap_or(persistent);
    let native_plugins = match db {
        Some(db) => project.native_plugin_libraries_from_db(db),
        None => project.native_plugin_libraries(),
    };

    let mut config = json!({
        // The game sees the project through its view (its working directory, see view.rs).
        "projectPath": crate::view::dir(project),
        "unityVersion": project.version.to_string(),
        // SystemInfo.graphicsDeviceType and everything that follows the device.
        "graphicsDevice": crate::graphics_device::get().name(),
        // The compatibility profile's behaviour switches the release has.
        "features": unbound_compat::Feature::ALL
            .iter()
            .filter(|f| project.profile.has(**f))
            .map(|f| f.name())
            .collect::<Vec<_>>(),
        "productName": product,
        "companyName": company,
        "productGuid": settings.product_guid,
        // As Unity: the active group's application identifier, else com.Company.Product.
        "identifier": settings
            .identifier_for(&options.target)
            .map(String::from)
            .unwrap_or_else(|| format!("com.{}.{}", company.replace(' ', ""), product.replace(' ', ""))),
        "bundleVersion": settings.bundle_version,
        "persistentDataPath": persistent,
        "facadeDir": facades.output_dir,
        "firstScene": first_scene,
        "editMode": options.edit_mode,
        "commandLine": options.command_line,
        "buildScenes": build_scenes,
        "assemblies": assemblies,
        "tags": project_tags(project),
        "renderingLayers": rendering_layers(project),
        "layers": settings.layers,
        "inputAxes": input_axes(project),
        "simulateTouch": options.simulate_touch,
        // Player Settings' active input handling: 0 Input Manager, 1 Input System, 2 both.
        "activeInputHandler": match settings.input_handling {
            unbound_compat::InputHandling::InputManager => 0,
            unbound_compat::InputHandling::InputSystem => 1,
            unbound_compat::InputHandling::Both => 2,
        },
        "executionOrders": execution_orders(project, &graph, db),
        "builtins": builtins(project),
        "builtinRemovedPaths": builtin_removed_paths(project),
        "sortingLayers": sorting_layers(project),
        "scriptingDefines": settings.defines_for(&options.target),
        "targetGroup": options.target,
        "shaderDefines": settings.shader_defines(&options.target, crate::graphics_device::get()),
        "tierSettings": tier_settings(settings),
        "preloadedAssets": settings.preloaded_assets.iter().map(|(guid, file_id)| json!({ "guid": guid.to_string(), "fileId": file_id })).collect::<Vec<_>>(),
        "editorScenes": settings.build_scenes.iter().map(|s| json!({ "path": s.path, "guid": s.guid.to_string(), "enabled": s.enabled })).collect::<Vec<_>>(),
        "configObjects": settings.config_objects.iter().map(|(name, (guid, file_id))| (name.clone(), json!({ "guid": guid.to_string(), "fileId": file_id }))).collect::<serde_json::Map<String, Json>>(),
        "nativePlugins": native_plugins.iter().map(|(p, _)| crate::view::to_view(project, p)).collect::<Vec<_>>(),
        "preloadedNativePlugins": native_plugins.iter().filter(|(_, preloaded)| *preloaded).map(|(p, _)| crate::view::to_view(project, p)).collect::<Vec<_>>(),
        "workingDirectory": crate::view::build(project)?,
        "packages": crate::view::package_infos(project),
        "unityDataPath": project.install.data,
        "frameworkDir": project.install.data.join("MonoBleedingEdge/lib/mono/4.5"),
        "vSyncCount": vsync_count(project, &options.target),
        "renderPipeline": render_pipeline(project, &options.target),

    });
    // The project's own folder and Unbound's directory for it, as resolved here: the managed
    // side asks no environment for them.
    config["projectRoot"] = json!(project.root);
    config["projectData"] = json!(project.unbound_dir());
    config
        .as_object_mut()
        .unwrap()
        .extend(time_and_color(project).as_object().unwrap().clone());
    if let Some(prefs) = &options.player_prefs {
        config["playerPrefsPath"] = json!(prefs);
    }
    // Outside the literal above, which is at json!'s recursion limit.
    config["interactiveEditMode"] = json!(options.interactive_edit_mode);
    config["playModeRamCache"] = json!(options.play_mode_ram_cache);
    // The release's build revision (InternalEditorUtility.GetFullUnityVersion), "" unknown.
    config["unityRevision"] = json!(project.revision().unwrap_or_default());
    // SystemInfo.renderingThreadingMode where -force-gfx-mt set it (else the device's own).
    if let Some(mode) = crate::graphics_device::forced_threading() {
        config["renderingThreadingMode"] = json!(mode.name());
    }
    config["codeOptimization"] = json!(options.code_optimization.name());
    // Every group's defines (PlayerSettings.GetScriptingDefineSymbols of any named target).
    config["scriptingDefinesByGroup"] = json!(settings.scripting_defines);
    // What CompilationPipeline reports of the release's compiler settings and the project's API
    // compatibility level (of the target, for every assembly).
    let profile = &project.profile.data;
    config["scriptCompiler"] = json!({
        "netStandard": settings.uses_net_standard(&options.target),
        "languageVersion": profile.language_version,
        "arguments": profile.compiler_options,
        "analyzers": profile
            .source_generators
            .iter()
            .map(|g| project.install.data.join(g))
            .collect::<Vec<_>>(),
    });
    if let Some((width, height)) = options.screen {
        config["screenWidth"] = json!(width);
        config["screenHeight"] = json!(height);
    }
    if !options.virtual_players.is_empty() {
        config["virtualPlayers"] = json!(options.virtual_players);
    }
    if project.open_options.read_only {
        config["readOnly"] = json!(true);
    }
    if let Some(session_state) = crate::game::take_inherited_session_state() {
        config["sessionState"] = json!(session_state);
    }
    // Retain the metadata in Edit mode too: a session may enter Play mode later.
    config["disabledModules"] = json!(
        graph
            .disabled_modules
            .iter()
            .map(|m| project
                .install
                .managed_engine_dir()
                .join(format!("{}.dll", m.assembly)))
            .collect::<Vec<_>>()
    );
    tracing::info!("prepared the game in {:.2?}", start.elapsed());
    Ok(config)
}

fn read_settings(project: &Project, file: &str) -> Option<Value> {
    let docs =
        unbound_yaml::reads::read_documents(&project.root.join("ProjectSettings").join(file))
            .ok()?;
    docs.into_iter().next().map(|d| d.body)
}

/// Every graphics tier's settings (EditorGraphicsSettings.GetTierSettings) of the platform groups
/// with a tier rule of their own, of the groups the project sets by hand, and of
/// `TierSettings::OTHER_GROUP`, which stands for every other group.
fn tier_settings(settings: &unbound_project::settings::Settings) -> Vec<Json> {
    use unbound_project::settings::{TIER_RULE_GROUPS, TierSettings};
    let mut groups: Vec<i64> = std::iter::once(TierSettings::OTHER_GROUP)
        .chain(TIER_RULE_GROUPS)
        .chain(settings.tier_settings.keys().map(|&(group, _)| group))
        .collect();
    groups.sort_unstable();
    groups.dedup();
    let mut table = Vec::with_capacity(groups.len() * 3);
    for group in groups {
        for tier in 0..3 {
            let t = settings.tier_settings(group, tier);
            table.push(json!({
                "group": group,
                "tier": tier,
                "standardShaderQuality": t.standard_shader_quality,
                "hdrMode": t.hdr_mode,
                "reflectionProbeBoxProjection": t.box_projection,
                "reflectionProbeBlending": t.probe_blending,
                "hdr": t.hdr,
                "detailNormalMap": t.detail_normal_map,
                "cascadedShadowMaps": t.cascaded_shadow_maps,
                "prefer32BitShadowMaps": t.prefer_32bit_shadow_maps,
                "enableLPPV": t.light_probe_proxy_volume,
                "semitransparentShadows": t.dither_alpha_shadows,
                "renderingPath": t.rendering_path,
                "realtimeGICPUUsage": t.realtime_gi_cpu_usage,
            }));
        }
    }
    table
}

/// The quality levels the Editor offers with build target group `target` active (those whose
/// `excludedTargetPlatforms` do not name its platform, in order) and the index among them of the
/// level Play mode starts with: the current level (`m_CurrentQuality`) when it is offered, else the
/// first one; the platform's default level plays no part (measured in Unity 6000.0.71f1:
/// tests/projects/qualitystartup, Standalone and Android). Unmeasured: an offered current level after
/// an excluded one (renumbered among the offered levels, as names are); iOS and WebGL (their levels
/// exclude `iPhone` and `WebGL`, the names the Editor writes); with no level offered every level is,
/// as for a target no level excludes; a current level past the last level starts at the last offered
/// one, as SetQualityLevel clamps it.
fn offered_quality_levels<'a>(quality: &'a Value, target: &str) -> (Vec<&'a Value>, usize) {
    let platform = if target == "iOS" { "iPhone" } else { target };
    let levels: &[Value] = quality
        .get("m_QualitySettings")
        .and_then(Value::as_seq)
        .map_or(&[], |l| l);
    let current = quality
        .get("m_CurrentQuality")
        .and_then(Value::as_i64)
        .unwrap_or(0)
        .max(0) as usize;
    let offered = |level: &Value| {
        !level
            .get("excludedTargetPlatforms")
            .and_then(Value::as_seq)
            .is_some_and(|excluded| excluded.iter().any(|p| p.as_str() == Some(platform)))
    };
    let filtered: Vec<(usize, &Value)> = levels
        .iter()
        .enumerate()
        .filter(|(_, l)| offered(l))
        .collect();
    if filtered.is_empty() {
        if !levels.is_empty() {
            tracing::warn!(
                "every quality level excludes the {platform} platform; Unbound offers them all (the Editor's choice is not measured)"
            );
        }
        return (levels.iter().collect(), current);
    }
    let start = if current >= levels.len() {
        filtered.len() - 1
    } else {
        filtered
            .iter()
            .position(|(index, _)| *index == current)
            .unwrap_or(0)
    };
    (
        filtered.into_iter().map(|(_, level)| level).collect(),
        start,
    )
}

/// `vSyncCount` of the quality level Play mode starts with ([`offered_quality_levels`]); 1 without one.
fn vsync_count(project: &Project, target: &str) -> i64 {
    let Some(quality) = read_settings(project, "QualitySettings.asset") else {
        return 1;
    };
    let (levels, current) = offered_quality_levels(&quality, target);
    levels
        .get(current)
        .and_then(|level| level.get("vSyncCount"))
        .and_then(Value::as_i64)
        .unwrap_or(1)
}

/// An asset reference (`{fileID, guid}`) as the managed side loads it; null for none.
fn asset_ref(v: Option<&Value>) -> Json {
    let Some(v) = v else { return Json::Null };
    let file_id = v.get("fileID").and_then(Value::as_i64).unwrap_or(0);
    match v.get("guid").and_then(Value::as_guid) {
        Some(guid) if file_id != 0 => json!({ "guid": guid.to_string(), "fileId": file_id }),
        _ => Json::Null,
    }
}

/// Every quality level in `QualitySettings.asset` in original asset order, keeping its
/// `excludedTargetPlatforms` and `customRenderPipeline` so platform-specific queries
/// (`QualitySettings.GetActiveQualityLevelsForPlatform` / `InternalGetRenderPipelineAssetsForPlatform`)
/// see levels excluded from the host build target too.
fn all_quality_levels(quality: Option<&Value>) -> Vec<Json> {
    quality
        .and_then(|q| q.get("m_QualitySettings"))
        .and_then(Value::as_seq)
        .map_or(&[][..], |v| v)
        .iter()
        .map(|l| {
            let excluded: Vec<String> = l
                .get("excludedTargetPlatforms")
                .and_then(Value::as_seq)
                .map(|seq| {
                    seq.iter()
                        .filter_map(|p| p.as_str().map(str::to_string))
                        .collect()
                })
                .unwrap_or_default();
            json!({
                "name": l.get("name").and_then(Value::as_str).unwrap_or(""),
                "pipeline": asset_ref(l.get("customRenderPipeline")),
                "excludedTargetPlatforms": excluded,
            })
        })
        .collect()
}

/// The scriptable render pipeline settings: GraphicsSettings' default pipeline, each quality
/// level the Editor offers with build target group `target` active, its override, the level Play
/// mode starts with ([`offered_quality_levels`]) and the pipelines' global settings assets.
fn render_pipeline(project: &Project, target: &str) -> Json {
    let graphics = read_settings(project, "GraphicsSettings.asset");
    let quality = read_settings(project, "QualitySettings.asset");
    let (offered, current) = quality
        .as_ref()
        .map_or((Vec::new(), 0), |q| offered_quality_levels(q, target));
    let levels: Vec<Json> = offered
        .iter()
        .map(|l| {
            json!({
                "name": l.get("name").and_then(Value::as_str).unwrap_or(""),
                "pipeline": asset_ref(l.get("customRenderPipeline")),
                "settings": level_settings(l),
            })
        })
        .collect();
    let all_levels = all_quality_levels(quality.as_ref());
    let global_settings: serde_json::Map<String, Json> = graphics
        .as_ref()
        .and_then(|g| g.get("m_RenderPipelineGlobalSettingsMap"))
        .and_then(Value::as_map)
        .map(|m| {
            m.iter()
                .map(|(k, v)| (k.to_string(), asset_ref(Some(v))))
                .collect()
        })
        .unwrap_or_default();
    let flag = |name: &str| {
        graphics
            .as_ref()
            .and_then(|g| g.get(name))
            .and_then(Value::as_i64)
            .unwrap_or(0)
            != 0
    };
    // `m_TransparencySortAxis: {x: 0, y: 1, z: 0}`.
    let sort_axis: Vec<f64> = graphics
        .as_ref()
        .and_then(|g| g.get("m_TransparencySortAxis"))
        .map(|a| {
            ["x", "y", "z"]
                .iter()
                .map(|k| {
                    a.get(k)
                        .and_then(Value::as_str)
                        .and_then(|s| s.parse().ok())
                        .unwrap_or(0.0)
                })
                .collect()
        })
        .unwrap_or_else(|| vec![0.0, 0.0, 1.0]);
    // Each built-in shader's mode and shader by its setting (`m_Deferred: {m_Mode: 1, m_Shader: ...}`).
    let shader_settings: Vec<(String, i64, Json)> = graphics
        .as_ref()
        .and_then(Value::as_map)
        .map(|m| {
            m.iter()
                .filter_map(|(k, v)| {
                    let mode = v.get("m_Mode").and_then(Value::as_i64)?;
                    Some((k.to_string(), mode, asset_ref(v.get("m_Shader"))))
                })
                .collect()
        })
        .unwrap_or_default();
    let shader_modes: serde_json::Map<String, Json> = shader_settings
        .iter()
        .map(|(k, mode, _)| (k.clone(), json!(mode)))
        .collect();
    let shader_refs: serde_json::Map<String, Json> = shader_settings
        .into_iter()
        .map(|(k, _, shader)| (k, shader))
        .collect();
    let mipmap_limit_groups: Vec<String> = quality
        .as_ref()
        .and_then(|q| q.get("m_TextureMipmapLimitGroupNames"))
        .and_then(Value::as_seq)
        .map(|seq| {
            seq.iter()
                .filter_map(|v| v.as_str().map(str::to_string))
                .collect()
        })
        .unwrap_or_default();
    json!({
        "default": asset_ref(graphics.as_ref().and_then(|g| g.get("m_CustomRenderPipeline"))),
        "shaderModes": shader_modes,
        "shaderRefs": shader_refs,
        "transparencySortMode": graphics.as_ref().and_then(|g| g.get("m_TransparencySortMode")).and_then(Value::as_i64).unwrap_or(0),
        "transparencySortAxis": sort_axis,
        "defaultRenderingPath": graphics.as_ref().and_then(|g| g.get("m_DefaultRenderingPath")).and_then(Value::as_i64).unwrap_or(1),
        "lightProbeOutsideHullStrategy": graphics.as_ref().and_then(|g| g.get("m_LightProbeOutsideHullStrategy")).and_then(Value::as_i64).unwrap_or(1),
        "lightsUseLinearIntensity": flag("m_LightsUseLinearIntensity"),
        "lightsUseColorTemperature": flag("m_LightsUseColorTemperature"),
        "qualityLevels": levels,
        "allQualityLevels": all_levels,
        "currentQuality": current,
        "globalSettings": global_settings,
        "textureMipmapLimitGroupNames": mipmap_limit_groups,
    })
}

/// A quality level's numeric settings (`pixelLightCount`, `shadowDistance`, ...) by name; a
/// vector (`shadowCascade4Split`) as `[x, y, z]`; `textureMipmapLimitSettings` as an array of
/// `{ limitBiasMode, limitBias }` objects.
fn level_settings(level: &Value) -> Json {
    let number = |v: &Value| v.as_str().and_then(|s| s.parse::<f64>().ok());
    let mut out = serde_json::Map::new();
    for (key, value) in level.as_map().map(|m| m.iter()).into_iter().flatten() {
        if key == "textureMipmapLimitSettings" {
            if let Some(seq) = value.as_seq() {
                let items: Vec<Json> = seq
                    .iter()
                    .map(|entry| {
                        let mode = entry
                            .get("limitBiasMode")
                            .and_then(Value::as_i64)
                            .unwrap_or(0);
                        let bias = entry.get("limitBias").and_then(Value::as_i64).unwrap_or(0);
                        json!({ "limitBiasMode": mode, "limitBias": bias })
                    })
                    .collect();
                out.insert(key.to_string(), Json::Array(items));
            }
            continue;
        }
        if let Some(n) = number(value) {
            out.insert(key.to_string(), json!(n));
        } else if let Some(m) = value.as_map() {
            let parts: Option<Vec<f64>> = m.iter().map(|(_, v)| number(v)).collect();
            if let Some(parts) = parts.filter(|p| !p.is_empty()) {
                out.insert(key.to_string(), json!(parts));
            }
        }
    }
    Json::Object(out)
}

/// The built-in resource tables of the profile (file id → class, name, path), without their
/// description and removed paths.
fn builtins(project: &Project) -> Json {
    let mut table: Json =
        serde_json::from_str(project.profile.builtin_resources()).unwrap_or(Json::Null);
    if let Some(map) = table.as_object_mut() {
        map.remove("source");
        map.remove("removed");
    }
    table
}

/// The paths the release no longer registers and looks up under another one, with the message the
/// lookup throws (`Arial.ttf` in 6000.0): path → `{ replacement, message }`.
fn builtin_removed_paths(project: &Project) -> Json {
    let table: Json =
        serde_json::from_str(project.profile.builtin_resources()).unwrap_or(Json::Null);
    table.get("removed").cloned().unwrap_or_else(|| json!({}))
}

/// `m_SortingLayers` of TagManager.asset: names and unique ids, in order.
fn sorting_layers(project: &Project) -> Vec<Json> {
    let Ok(Some(tags)) =
        unbound_project::settings::read_tag_manager(&project.root, Some(project.version))
    else {
        return vec![json!({ "name": "Default", "id": 0, "locked": false })];
    };
    let layers: Vec<Json> = tags
        .body
        .get("m_SortingLayers")
        .and_then(Value::as_seq)
        .unwrap_or_default()
        .iter()
        .map(|l| {
            json!({
                "name": l.get("name").and_then(Value::as_str).unwrap_or(""),
                // Written unsigned; Unity reads the 32 bits as a signed id.
                "id": l.get("uniqueID").and_then(Value::as_i64).unwrap_or(0) as u32 as i32,
                "locked": l.get("locked").and_then(Value::as_i64).unwrap_or(0) != 0,
            })
        })
        .collect();
    if layers.is_empty() {
        vec![json!({ "name": "Default", "id": 0, "locked": false })]
    } else {
        layers
    }
}

fn project_tags(project: &Project) -> Vec<String> {
    project
        .settings
        .tags
        .iter()
        .filter(|t| !t.is_empty())
        .cloned()
        .collect()
}

/// The rendering layer names (TagManager's `m_RenderingLayers`; undefined layers empty).
fn rendering_layers(project: &Project) -> Vec<String> {
    let mut layers: Vec<String> =
        unbound_project::settings::read_tag_manager(&project.root, Some(project.version))
            .ok()
            .flatten()
            .and_then(|t| {
                t.body
                    .get("m_RenderingLayers")
                    .and_then(Value::as_seq)
                    .map(|seq| {
                        seq.iter()
                            .map(|v| v.as_str().unwrap_or("").to_string())
                            .collect()
                    })
            })
            .unwrap_or_default();
    if layers.is_empty() {
        layers.push("Default".to_string());
    } else if project.version.measured_family() == Some(MeasuredFamily::Unity6000_0) {
        layers[0] = "Default".to_string();
    }
    layers
}

fn input_axes(project: &Project) -> Vec<Json> {
    // A project without the file has the Editor's default axes (written when it opened, where
    // that was possible).
    let Some(input) = read_settings(project, "InputManager.asset").or_else(|| {
        unbound_yaml::parse_documents(project.profile.default_input_manager())
            .ok()?
            .into_iter()
            .next()
            .map(|d| d.body)
    }) else {
        return Vec::new();
    };
    let mut axes = Vec::new();
    for axis in input
        .get("m_Axes")
        .and_then(Value::as_seq)
        .unwrap_or_default()
    {
        let s = |k: &str| {
            axis.get(k)
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string()
        };
        let f = |k: &str| axis.get(k).and_then(Value::as_f64).unwrap_or(0.0);
        let i = |k: &str| axis.get(k).and_then(Value::as_i64).unwrap_or(0);
        axes.push(json!({
            "name": s("m_Name"),
            "negative": s("negativeButton"),
            "positive": s("positiveButton"),
            "altNegative": s("altNegativeButton"),
            "altPositive": s("altPositiveButton"),
            "gravity": f("gravity"),
            "dead": f("dead"),
            "sensitivity": f("sensitivity"),
            "snap": i("snap") != 0,
            "invert": i("invert") != 0,
            "type": i("type"),
            "axis": i("axis"),
            "joyNum": i("joyNum"),
        }));
    }
    axes
}

/// `executionOrder` of every script `.meta` (MonoImporter), by script GUID (including
/// `unbound-compat.json` `guidMap` aliases).
pub(crate) fn execution_orders(
    project: &Project,
    graph: &unbound_project::Graph,
    db: Option<&unbound_project::AssetDb>,
) -> BTreeMap<String, i64> {
    let mut orders = BTreeMap::new();
    let file_aliases = db.is_none().then(|| project.compat_guid_aliases_by_file());
    for assembly in &graph.assemblies {
        for source in &assembly.sources {
            if let Some(db) = db
                && let Some(asset) = db.by_path(&source.path)
            {
                if asset.execution_order != 0 {
                    orders.insert(asset.guid.to_string(), asset.execution_order);
                    for alias in db.alias_guids_for_path(&source.path) {
                        orders.insert(alias.to_string(), asset.execution_order);
                    }
                }
                continue;
            }
            let meta = format!("{}.meta", source.file.display());
            let Ok(text) = std::fs::read_to_string(&meta) else {
                continue;
            };
            let Some(order) = unbound_yaml::parse_meta_value(&text)
                .ok()
                .and_then(|meta| execution_order(&meta))
            else {
                continue;
            };
            if order != 0
                && let Some(guid) = meta_guid(&source.file)
            {
                orders.insert(guid, order);
                if let Some(aliases) = file_aliases.as_ref().and_then(|m| {
                    m.get(&source.file)
                        .or_else(|| m.get(&unbound_project::landing(&source.file)))
                }) {
                    for alias in aliases {
                        orders.insert(alias.clone(), order);
                    }
                }
            }
        }
    }
    orders
}

/// TimeManager's fixed timestep: a plain number in older releases, a count of ticks at a rate
/// (`m_Count` over `m_Rate`, 141120000 ticks a second) since Unity 2022; the default 0.02 is
/// stored as 2822399 ticks, a little under 0.02. The flag says whether it was stored as ticks:
/// the managed side keeps that duration as it is and converts a plain number like the setter.
fn fixed_timestep(value: &Value) -> Option<(f64, bool)> {
    if let Some(v) = value.as_f64() {
        return Some((v, false));
    }
    let count = value.get("m_Count")?.as_f64()?;
    let rate = value.get("m_Rate")?;
    let numerator = rate.get("m_Numerator")?.as_f64()?;
    let denominator = rate
        .get("m_Denominator")
        .and_then(Value::as_f64)
        .unwrap_or(1.0);
    (numerator > 0.0).then(|| (count * denominator / numerator, true))
}

fn time_and_color(project: &Project) -> Json {
    let time = read_settings(project, "TimeManager.asset");
    let (fixed_step, fixed_step_ticks) = time
        .as_ref()
        .and_then(|t| t.get("Fixed Timestep"))
        .and_then(fixed_timestep)
        .unwrap_or((0.02, false));
    json!({
        "fixedDeltaTime": fixed_step,
        "fixedDeltaTimeTicks": fixed_step_ticks,
        "maximumParticleDeltaTime": time.as_ref().and_then(|t| t.get("Maximum Particle Timestep")).and_then(Value::as_f64).unwrap_or(0.03),
        "maximumDeltaTime": time.as_ref().and_then(|t| t.get("Maximum Allowed Timestep")).and_then(Value::as_f64).unwrap_or(1.0 / 3.0),
        "timeScale": time.as_ref().and_then(|t| t.get("m_TimeScale")).and_then(Value::as_f64).unwrap_or(1.0),
        "colorSpace": read_settings(project, "ProjectSettings.asset")
            .and_then(|p| p.get("m_ActiveColorSpace").and_then(Value::as_i64)).unwrap_or(0),
    })
}

/// Run startup's data readers without compiling scripts, creating a game or writing a view.
pub fn read_settings_inputs(project: &Project) {
    let _ = time_and_color(project);
    let _ = render_pipeline(project, "Standalone");
    let _ = vsync_count(project, "Standalone");
    let _ = sorting_layers(project);
    let _ = rendering_layers(project);
    let _ = input_axes(project);
    let _ = crate::audio::ProjectAudioSettings::read(&project.root);
}

/// Populates all `ProjectSettings`-backed fields of a [`crate::standalone_pack::DesktopBootConfig`]
/// using the exact same readers as normal engine startup so desktop standalone builds stay in
/// parity with Editor/Play mode without duplicating YAML parsing logic.
pub fn populate_desktop_boot_config(
    project: &Project,
    target_group: &str,
    device: unbound_graphics::GraphicsDevice,
    cfg: &mut crate::standalone_pack::DesktopBootConfig,
) {
    let settings = &project.settings;
    cfg.unity_version = project.version.to_string();
    cfg.unity_revision = project.revision().unwrap_or_default();
    cfg.graphics_device = device.name().to_string();
    cfg.features = unbound_compat::Feature::ALL
        .iter()
        .filter(|f| project.profile.has(**f))
        .map(|f| f.name().to_string())
        .collect();

    cfg.company_name = if settings.company_name.is_empty() {
        "DefaultCompany".to_string()
    } else {
        settings.company_name.clone()
    };
    cfg.product_guid = settings.product_guid.clone();
    let (def_w, def_h) = settings.default_screen_for(target_group);
    cfg.default_screen_width = def_w.max(1);
    cfg.default_screen_height = def_h.max(1);
    cfg.fullscreen_mode = settings.fullscreen_mode;
    cfg.resizable_window = settings.resizable_window;
    cfg.default_is_native_resolution = settings.default_is_native_resolution;
    cfg.run_in_background = read_settings(project, "ProjectSettings.asset")
        .and_then(|p| p.get("runInBackground").and_then(Value::as_i64))
        .is_none_or(|v| v != 0);

    cfg.tags = project_tags(project);
    cfg.layers = settings.layers.clone();
    cfg.rendering_layers = rendering_layers(project);
    cfg.sorting_layers = sorting_layers(project)
        .into_iter()
        .map(|v| {
            let name = v
                .get("name")
                .and_then(Json::as_str)
                .unwrap_or("Default")
                .to_string();
            let id = v.get("id").and_then(Json::as_i64).unwrap_or(0) as i32;
            let locked = v.get("locked").and_then(Json::as_bool).unwrap_or(false);
            (name, id, locked)
        })
        .collect();

    let tc = time_and_color(project);
    cfg.fixed_delta_time = tc
        .get("fixedDeltaTime")
        .and_then(Json::as_f64)
        .unwrap_or(0.02);
    cfg.fixed_delta_time_ticks = tc
        .get("fixedDeltaTimeTicks")
        .and_then(Json::as_bool)
        .unwrap_or(false);
    cfg.maximum_particle_delta_time = tc
        .get("maximumParticleDeltaTime")
        .and_then(Json::as_f64)
        .unwrap_or(0.03) as f32;
    cfg.maximum_delta_time = tc
        .get("maximumDeltaTime")
        .and_then(Json::as_f64)
        .unwrap_or(1.0 / 3.0) as f32;
    cfg.time_scale = tc.get("timeScale").and_then(Json::as_f64).unwrap_or(1.0) as f32;
    cfg.color_space = tc.get("colorSpace").and_then(Json::as_i64).unwrap_or(0) as i32;
    cfg.vsync_count = vsync_count(project, target_group) as i32;

    cfg.active_input_handler = match settings.input_handling {
        unbound_compat::InputHandling::InputManager => 0,
        unbound_compat::InputHandling::InputSystem => 1,
        unbound_compat::InputHandling::Both => 2,
    };
    cfg.input_axes = input_axes(project)
        .into_iter()
        .map(|v| crate::standalone_pack::DesktopInputAxis {
            name: v
                .get("name")
                .and_then(Json::as_str)
                .unwrap_or("")
                .to_string(),
            negative: v
                .get("negative")
                .and_then(Json::as_str)
                .unwrap_or("")
                .to_string(),
            positive: v
                .get("positive")
                .and_then(Json::as_str)
                .unwrap_or("")
                .to_string(),
            alt_negative: v
                .get("altNegative")
                .and_then(Json::as_str)
                .unwrap_or("")
                .to_string(),
            alt_positive: v
                .get("altPositive")
                .and_then(Json::as_str)
                .unwrap_or("")
                .to_string(),
            gravity: v.get("gravity").and_then(Json::as_f64).unwrap_or(0.0) as f32,
            dead: v.get("dead").and_then(Json::as_f64).unwrap_or(0.0) as f32,
            sensitivity: v.get("sensitivity").and_then(Json::as_f64).unwrap_or(0.0) as f32,
            snap: v.get("snap").and_then(Json::as_bool).unwrap_or(false),
            invert: v.get("invert").and_then(Json::as_bool).unwrap_or(false),
            axis_type: v.get("type").and_then(Json::as_i64).unwrap_or(0) as i32,
            axis: v.get("axis").and_then(Json::as_i64).unwrap_or(0) as i32,
            joy_num: v.get("joyNum").and_then(Json::as_i64).unwrap_or(0) as i32,
        })
        .collect();

    let rp = render_pipeline(project, target_group);
    cfg.transparency_sort_mode = rp
        .get("transparencySortMode")
        .and_then(Json::as_i64)
        .unwrap_or(0) as i32;
    if let Some(axis) = rp.get("transparencySortAxis").and_then(Json::as_array)
        && axis.len() >= 3
    {
        cfg.transparency_sort_axis = [
            axis[0].as_f64().unwrap_or(0.0) as f32,
            axis[1].as_f64().unwrap_or(0.0) as f32,
            axis[2].as_f64().unwrap_or(1.0) as f32,
        ];
    }
    cfg.render_pipeline_json = serde_json::to_string(&rp).unwrap_or_default();

    // Standalone group id = 1 in Unity BuildTargetGroup.
    cfg.tier_use_hdr = [
        settings.tier_settings(1, 0).hdr,
        settings.tier_settings(1, 1).hdr,
        settings.tier_settings(1, 2).hdr,
    ];
    cfg.shader_defines = settings
        .shader_defines(target_group, device)
        .into_iter()
        .map(str::to_string)
        .collect();
    cfg.scripting_defines = settings.defines_for(target_group).to_vec();
    cfg.preloaded_assets = settings
        .preloaded_assets
        .iter()
        .map(|(guid, file_id)| (guid.to_string(), *file_id))
        .collect();

    cfg.builtins.clear();
    if let Some(map) = builtins(project).as_object() {
        for (table_name, rows) in map {
            let Some(obj) = rows.as_object() else {
                continue;
            };
            let mut entries = Vec::with_capacity(obj.len());
            for (id_str, item) in obj {
                let Ok(file_id) = id_str.parse::<i64>() else {
                    continue;
                };
                let class_id = item.get("class").and_then(Json::as_i64).unwrap_or(0) as i32;
                let name = item
                    .get("name")
                    .and_then(Json::as_str)
                    .unwrap_or("")
                    .to_string();
                let path = item
                    .get("path")
                    .and_then(Json::as_str)
                    .unwrap_or("")
                    .to_string();
                entries.push(crate::standalone_pack::DesktopBuiltinEntry {
                    file_id,
                    class_id,
                    name,
                    path,
                });
            }
            entries.sort_by_key(|e| e.file_id);
            cfg.builtins.insert(table_name.clone(), entries);
        }
    }

    cfg.builtin_removed_paths.clear();
    if let Some(map) = builtin_removed_paths(project).as_object() {
        for (path, info) in map {
            let replacement = info
                .get("replacement")
                .and_then(Json::as_str)
                .unwrap_or("")
                .to_string();
            let message = info
                .get("message")
                .and_then(Json::as_str)
                .unwrap_or("")
                .to_string();
            cfg.builtin_removed_paths
                .push(crate::standalone_pack::DesktopRemovedBuiltinPath {
                    path: path.clone(),
                    replacement,
                    message,
                });
        }
    }
}

/// Script execution order, shared by startup and importer diagnostics.
pub fn execution_order(meta: &Value) -> Option<i64> {
    meta.get("MonoImporter")?.get("executionOrder")?.as_i64()
}

#[cfg(test)]
mod quality_level_tests {
    use super::*;

    /// Six levels; `excluded` names, per level, the platforms it excludes.
    fn quality(current: i64, excluded: [&[&str]; 6]) -> Value {
        let mut text = format!("m_CurrentQuality: {current}\nm_QualitySettings:\n");
        for (index, platforms) in excluded.iter().enumerate() {
            text += &format!("- name: L{index}\n  vSyncCount: {index}\n");
            if platforms.is_empty() {
                text += "  excludedTargetPlatforms: []\n";
            } else {
                text += "  excludedTargetPlatforms:\n";
                for p in *platforms {
                    text += &format!("  - {p}\n");
                }
            }
        }
        unbound_yaml::parse_value(&text).unwrap()
    }

    fn offered(quality: &Value, target: &str) -> (Vec<String>, usize) {
        let (levels, current) = offered_quality_levels(quality, target);
        (
            levels
                .iter()
                .map(|l| l.get("name").and_then(Value::as_str).unwrap().to_string())
                .collect(),
            current,
        )
    }

    /// tests/projects/qualitystartup: levels excluding the active platform are not offered, the
    /// current level keeps its place among the others, an excluded current level gives way to the
    /// first offered one (not its neighbour), and a level excluding another platform stays.
    #[test]
    fn levels_excluding_the_target_are_not_offered() {
        let none: &[&str] = &[];
        let standalone: &[&str] = &["Standalone"];
        let q = quality(1, [none, none, none, none, none, none]);
        assert_eq!(
            offered(&q, "Standalone"),
            (
                vec!["L0", "L1", "L2", "L3", "L4", "L5"]
                    .into_iter()
                    .map(String::from)
                    .collect(),
                1
            )
        );
        let q = quality(1, [none, standalone, none, standalone, none, none]);
        assert_eq!(
            offered(&q, "Standalone"),
            (
                vec!["L0", "L2", "L4", "L5"]
                    .into_iter()
                    .map(String::from)
                    .collect(),
                0
            )
        );
        assert_eq!(offered(&q, "Android").1, 1);
        let q = quality(3, [standalone, none, none, standalone, none, none]);
        assert_eq!(
            offered(&q, "Standalone"),
            (
                vec!["L1", "L2", "L4", "L5"]
                    .into_iter()
                    .map(String::from)
                    .collect(),
                0
            )
        );
        let q = quality(4, [none, none, standalone, none, none, none]);
        assert_eq!(offered(&q, "Standalone").1, 3);
        // iOS levels are excluded as iPhone, the name the Editor writes.
        let q = quality(0, [&["iPhone"], none, none, none, none, none]);
        assert_eq!(offered(&q, "iOS").0.len(), 5);
        // Unmeasured: every level excluded offers them all; a current level past the end, the last.
        let q = quality(
            2,
            [
                standalone, standalone, standalone, standalone, standalone, standalone,
            ],
        );
        assert_eq!(offered(&q, "Standalone").0.len(), 6);
        let q = quality(9, [none, none, none, none, none, standalone]);
        assert_eq!(offered(&q, "Standalone").1, 4);
    }

    #[test]
    fn all_quality_levels_preserves_excluded_platforms_and_pipelines() {
        let docs = unbound_yaml::parse_documents(
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!47 &1\nQualitySettings:\n  m_CurrentQuality: 0\n  m_QualitySettings:\n  - name: L0\n    excludedTargetPlatforms:\n    - Standalone\n    - tvOS\n    customRenderPipeline: {fileID: 11400000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 2}\n  - name: L1\n    excludedTargetPlatforms: []\n    customRenderPipeline: {fileID: 0}\n",
        )
        .unwrap();
        let all = all_quality_levels(Some(&docs[0].body));
        assert_eq!(all.len(), 2);
        assert_eq!(all[0]["name"], "L0");
        assert_eq!(
            all[0]["excludedTargetPlatforms"],
            json!(["Standalone", "tvOS"])
        );
        assert_eq!(
            all[0]["pipeline"]["guid"],
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        );
        assert_eq!(all[0]["pipeline"]["fileId"], 11400000);
        assert_eq!(all[1]["name"], "L1");
        assert_eq!(all[1]["excludedTargetPlatforms"], json!([]));
        assert!(all[1]["pipeline"].is_null());
        assert!(all_quality_levels(None).is_empty());
    }
}

#[cfg(test)]
mod plugin_list_tests {
    use super::*;

    /// Two copies of one assembly (ProbeAlias 1.0.0.0 and 2.0.0.0 under another file name) are
    /// both listed with their GUIDs: scripts named through either copy resolve.
    #[test]
    fn every_copy_of_a_plugin_assembly_is_listed_with_its_guid() {
        let probe = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/compilesetup");
        let v1 = probe.join("Assets/Plugins/Alias/ProbeAlias.dll");
        let v2 = probe.join("Packages/com.probe.setup/Plugins/ProbeAliasNew.dll");
        let plugins: BTreeSet<PathBuf> = [v1.clone(), v2.clone()].into_iter().collect();
        let listed = plugin_assemblies(&plugins, None, Path::to_path_buf);
        let entries: Vec<(String, Option<String>)> = listed
            .iter()
            .map(|e| {
                (
                    e["name"].as_str().unwrap().to_string(),
                    e["pluginGuid"].as_str().map(String::from),
                )
            })
            .collect();
        assert_eq!(
            entries,
            [
                ("ProbeAlias".to_string(), meta_guid(&v1)),
                ("ProbeAliasNew".to_string(), meta_guid(&v2)),
            ]
        );
        assert!(entries.iter().all(|(_, guid)| guid.is_some()));
    }
}

#[cfg(test)]
mod mobile_hint_tests {
    use super::*;
    use unbound_project::compile::{AssemblyResult, DiagnosticInfo};

    fn failed(file: &std::path::Path) -> CompileResponse {
        CompileResponse {
            failed: 1,
            assemblies: vec![AssemblyResult {
                name: "Assembly-CSharp".into(),
                status: "failed".into(),
                errors: vec![DiagnosticInfo {
                    id: "CS0161".into(),
                    file: Some(file.display().to_string()),
                    ..Default::default()
                }],
                ..Default::default()
            }],
            ..Default::default()
        }
    }

    #[test]
    fn mobile_only_branches_get_a_target_hint() {
        let dir = std::env::temp_dir().join(format!("unbound-mobile-hint-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let mobile = dir.join("Mobile.cs");
        std::fs::write(
            &mobile,
            "int F() {\n#if UNITY_ANDROID\n return 1;\n#elif UNITY_IOS\n return 2;\n#endif\n}\n",
        )
        .unwrap();
        let plain = dir.join("Plain.cs");
        std::fs::write(&plain, "int F() { } // UNITY_ANDROID in a comment\n").unwrap();
        let hint = mobile_target_hint(&failed(&mobile), "Standalone").unwrap();
        assert!(hint.contains("UNITY_ANDROID and UNITY_IOS"), "{hint}");
        assert!(hint.contains("--target Android or --target iOS"), "{hint}");
        assert_eq!(mobile_target_hint(&failed(&mobile), "Android"), None);
        assert_eq!(mobile_target_hint(&failed(&plain), "Standalone"), None);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn sorting_layers_carries_locked_flag_from_tag_manager() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-sorting-layers-locked-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("Assets")).unwrap();
        std::fs::create_dir_all(dir.join("Packages")).unwrap();
        std::fs::create_dir_all(dir.join("ProjectSettings")).unwrap();
        std::fs::write(
            dir.join("Packages/manifest.json"),
            "{\"dependencies\":{}}\n",
        )
        .unwrap();
        std::fs::write(
            dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();
        std::fs::write(
            dir.join("ProjectSettings/TagManager.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!78 &1\nTagManager:\n  m_SortingLayers:\n  - name: Default\n    uniqueID: 0\n    locked: 0\n  - name: LockedLayer\n    uniqueID: 1001\n    locked: 1\n  - name: OmittedLocked\n    uniqueID: 1002\n",
        )
        .unwrap();
        let project = Project::open(&dir).unwrap();
        let layers = sorting_layers(&project);
        assert_eq!(layers.len(), 3);
        assert_eq!(
            layers[0],
            json!({ "name": "Default", "id": 0, "locked": false })
        );
        assert_eq!(
            layers[1],
            json!({ "name": "LockedLayer", "id": 1001, "locked": true })
        );
        assert_eq!(
            layers[2],
            json!({ "name": "OmittedLocked", "id": 1002, "locked": false })
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn render_pipeline_reads_light_probe_outside_hull_strategy() {
        let dir =
            std::env::temp_dir().join(format!("unbound-lp-hull-strategy-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("Assets")).unwrap();
        std::fs::create_dir_all(dir.join("Packages")).unwrap();
        std::fs::create_dir_all(dir.join("ProjectSettings")).unwrap();
        std::fs::write(
            dir.join("Packages/manifest.json"),
            "{\"dependencies\":{}}\n",
        )
        .unwrap();
        std::fs::write(
            dir.join("ProjectSettings/ProjectVersion.txt"),
            "m_EditorVersion: 6000.0.71f1\n",
        )
        .unwrap();

        // Missing GraphicsSettings.asset defaults to kLightProbeUseAmbientProbe (1).
        let project = Project::open(&dir).unwrap();
        assert_eq!(
            render_pipeline(&project, "Standalone")["lightProbeOutsideHullStrategy"],
            json!(1)
        );

        // Explicit kLightProbeSearchTetrahedralHull (0).
        std::fs::write(
            dir.join("ProjectSettings/GraphicsSettings.asset"),
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!30 &1\nGraphicsSettings:\n  m_LightProbeOutsideHullStrategy: 0\n",
        )
        .unwrap();
        assert_eq!(
            render_pipeline(&project, "Standalone")["lightProbeOutsideHullStrategy"],
            json!(0)
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn script_class_cache_persists_invalidates_and_recovers_from_corruption() {
        let dir =
            std::env::temp_dir().join(format!("unbound-script-class-cache-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let imports = dir.join("Imports");
        std::fs::create_dir_all(&imports).unwrap();
        let script = dir.join("Player.cs");
        std::fs::write(&script, "namespace Demo { public class Player {} }\n").unwrap();
        let key = script.to_string_lossy().into_owned();
        let stamp = script_file_stamp(&script).unwrap();

        let mut cache = ScriptClassCache::load(&imports);
        assert!(cache.lookup(&key, stamp).is_none());
        cache.insert(
            key.clone(),
            CachedScriptClass {
                mtime_ns: stamp.0,
                len: stamp.1,
                ino: stamp.2,
                class: Some(("Demo".into(), "Player".into())),
            },
        );
        cache.save().unwrap();

        // Freshly written file is within the racy-mtime window, so reload misses and re-inserting
        // the same verified entry marks the cache dirty so `recorded_at_ns` advances on save.
        let mut reloaded = ScriptClassCache::load(&imports);
        assert!(reloaded.lookup(&key, stamp).is_none());
        assert!(!reloaded.dirty);
        reloaded.insert(
            key.clone(),
            CachedScriptClass {
                mtime_ns: stamp.0,
                len: stamp.1,
                ino: stamp.2,
                class: Some(("Demo".into(), "Player".into())),
            },
        );
        assert!(reloaded.dirty);
        reloaded.recorded_at_ns = reloaded
            .recorded_at_ns
            .saturating_add(RACY_MTIME_MARGIN_NS + 1_000_000_000);
        assert_eq!(
            reloaded.lookup(&key, stamp),
            Some(Some(("Demo".into(), "Player".into())))
        );

        // Editing the script changes its stamp and invalidates the cached entry.
        std::fs::write(
            &script,
            "namespace Demo.V2 { public class PlayerController {} }\n",
        )
        .unwrap();
        let edited_stamp = script_file_stamp(&script).unwrap();
        assert!(reloaded.lookup(&key, edited_stamp).is_none());

        // Corrupted cache file falls back cleanly to an empty cache.
        std::fs::write(imports.join(SCRIPT_CLASS_CACHE_FILE), b"BAD!truncated").unwrap();
        let recovered = ScriptClassCache::load(&imports);
        assert!(recovered.entries.is_empty());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn assembly_configs_and_execution_orders_emit_compat_guid_aliases_before_primary() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-config-guid-alias-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        let assets = dir.join("Assets");
        let pkg_root = dir.join("unbound-store/com.unbound.sample");
        std::fs::create_dir_all(&assets).unwrap();
        std::fs::create_dir_all(pkg_root.join("Runtime")).unwrap();

        std::fs::write(
            pkg_root.join("package.json"),
            r#"{"name":"com.unbound.sample","version":"2.0.0"}"#,
        )
        .unwrap();
        std::fs::write(
            pkg_root.join("Runtime/Unity.Sample.asmdef"),
            r#"{"name":"Unity.Sample"}"#,
        )
        .unwrap();
        std::fs::write(
            pkg_root.join("Runtime/Unity.Sample.asmdef.meta"),
            "fileFormatVersion: 2\nguid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\nAssemblyDefinitionImporter:\n",
        )
        .unwrap();
        std::fs::write(
            pkg_root.join("Runtime/Widget.cs"),
            "namespace SamplePkg { public class Widget {} }\n",
        )
        .unwrap();
        std::fs::write(
            pkg_root.join("Runtime/Widget.cs.meta"),
            "fileFormatVersion: 2\nguid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\nMonoImporter:\n  executionOrder: -75\n",
        )
        .unwrap();

        let mut guid_map = BTreeMap::new();
        guid_map.insert(
            "11111111111111111111111111111111".to_string(),
            "Runtime/Widget.cs".to_string(),
        );
        let version = unbound_compat::UnityVersion::new(6000, 0, 71);
        let install_data = dir.join("UnityEditor/Data");
        std::fs::create_dir_all(install_data.join("Managed/UnityEngine")).unwrap();
        let project = Project {
            root: dir.clone(),
            assets,
            packages_root: dir.clone(),
            library_redirect: None,
            open_options: unbound_project::OpenOptions::default(),
            version,
            profile: unbound_compat::Profile::for_version(version).unwrap(),
            install: unbound_project::UnityInstall {
                data: install_data,
                version,
            },
            settings: unbound_project::Settings::default(),
            packages: vec![unbound_project::Package {
                name: "com.unbound.sample".into(),
                version: "2.0.0".into(),
                source: unbound_project::PackageSource::Unbound,
                root: pkg_root,
                testable: false,
                replaces: Some("com.unity.sample".into()),
                replaced_requested_version: Some("2.0.0".into()),
                compat_version: Some("2.0.0".into()),
                compat: Some(unbound_project::UnboundCompat {
                    schema_version: 1,
                    replaces: "com.unity.sample".into(),
                    compat_version: "2.0.0".into(),
                    supported_versions: ">=2.0.0 <3.0.0".into(),
                    virtual_path_alias: true,
                    asmdef_guid_map: BTreeMap::new(),
                    guid_map,
                }),
            }],
            missing_packages: Vec::new(),
            inexact_packages: Vec::new(),
            package_policy: unbound_project::PackagePolicy::default(),
            unreplaced_unity_packages: Vec::new(),
            package_feature_lock: Default::default(),
        };

        let db = project.asset_db();
        let graph = project
            .script_graph(unbound_compat::CompileMode::Player, "Standalone")
            .unwrap();
        let configs = assembly_configs(
            &project,
            &graph,
            [("Unity.Sample", None, None)],
            Some(&db),
            Some(&[]),
        )
        .unwrap();
        let scripts = configs[0]["scripts"].as_array().unwrap();
        let guids: Vec<&str> = scripts
            .iter()
            .map(|s| s["guid"].as_str().unwrap())
            .collect();
        // Alias GUID must precede primary `.meta` GUID so GameDomain keeps primary in guidByType.
        assert_eq!(
            guids,
            vec![
                "11111111111111111111111111111111",
                "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
            ]
        );
        assert_eq!(scripts[0]["className"], "Widget");
        assert_eq!(scripts[0]["namespace"], "SamplePkg");

        let orders = execution_orders(&project, &graph, Some(&db));
        assert_eq!(
            orders.get("11111111111111111111111111111111").copied(),
            Some(-75)
        );
        assert_eq!(
            orders.get("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb").copied(),
            Some(-75)
        );

        let _ = std::fs::remove_dir_all(&dir);
    }
}
