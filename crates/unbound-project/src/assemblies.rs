//! The script assembly graph, derived the way the Editor derives it.
//!
//! * An `.asmdef` owns the `.cs` files of its folder and subfolders, up to folders that have an
//!   `.asmdef` or `.asmref` of their own; an `.asmref` adds its folder to the assembly it names.
//! * Scripts of `Assets/` outside every asmdef go to the predefined assemblies:
//!   `Assembly-CSharp-firstpass` (`Plugins`, `Standard Assets`, `Pro Standard Assets`),
//!   `Assembly-CSharp-Editor[-firstpass]` (an `Editor` folder) or `Assembly-CSharp`.
//!   Package scripts outside every asmdef are not compiled.
//! * An assembly builds for the Editor unless its platforms exclude it, and is dropped when its
//!   `defineConstraints` fail. Predefined assemblies reference every auto-referenced assembly
//!   (an Editor-only one included, where it builds);
//!   every assembly references the auto-referenced plugins unless `overrideReferences` is set,
//!   one per file name, the highest version of an assembly name first (see [`one_per_file_name`]).
//! * Each assembly takes its response file's options (see [`crate::response_files`]).
use crate::{
    assetdb::is_hidden,
    plugins::Plugin,
    response_files::{self, ResponseFile},
    semver,
    settings::Settings,
};
use anyhow::{Context, Result, bail};
use serde::Deserialize;
use std::{
    collections::{BTreeMap, HashMap, HashSet, hash_map::Entry},
    path::{Path, PathBuf},
};
use unbound_compat::{CompileMode, Feature, MeasuredFamily, Profile};

#[derive(Debug, Clone, Deserialize, Default)]
#[serde(default, rename_all = "camelCase")]
pub struct AsmdefJson {
    pub name: String,
    pub root_namespace: String,
    pub references: Vec<String>,
    pub include_platforms: Vec<String>,
    pub exclude_platforms: Vec<String>,
    pub allow_unsafe_code: bool,
    pub override_references: bool,
    pub precompiled_references: Vec<String>,
    #[serde(default = "yes")]
    pub auto_referenced: bool,
    pub define_constraints: Vec<String>,
    pub version_defines: Vec<VersionDefine>,
    pub no_engine_references: bool,
    pub optional_unity_references: Vec<String>,
}

impl AsmdefJson {
    fn is_editor_only(&self) -> bool {
        self.include_platforms == ["Editor"]
    }

    /// A test assembly: Unity compiles those of packages only when the manifest lists the package
    /// in `testables`.
    fn is_test(&self) -> bool {
        self.optional_unity_references
            .iter()
            .any(|r| r == "TestAssemblies")
            || self
                .define_constraints
                .iter()
                .any(|c| c.trim() == "UNITY_INCLUDE_TESTS")
    }
}

fn yes() -> bool {
    true
}

#[derive(Debug, Clone, Deserialize, Default)]
#[serde(default)]
pub struct VersionDefine {
    pub name: String,
    pub expression: String,
    pub define: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum Predefined {
    FirstPass,
    EditorFirstPass,
    Main,
    Editor,
}

impl Predefined {
    pub fn name(self) -> &'static str {
        match self {
            Predefined::FirstPass => "Assembly-CSharp-firstpass",
            Predefined::EditorFirstPass => "Assembly-CSharp-Editor-firstpass",
            Predefined::Main => "Assembly-CSharp",
            Predefined::Editor => "Assembly-CSharp-Editor",
        }
    }

    fn is_editor(self) -> bool {
        matches!(self, Predefined::EditorFirstPass | Predefined::Editor)
    }
}

/// One assembly to compile.
#[derive(Debug, Clone)]
pub struct ScriptAssembly {
    pub name: String,
    /// The asmdef, or `None` for a predefined assembly.
    pub asmdef: Option<PathBuf>,
    pub predefined: Option<Predefined>,
    /// Source files, sorted by their Unity path.
    pub sources: Vec<Source>,
    pub defines: Vec<String>,
    /// Script assemblies referenced, by name.
    pub references: Vec<String>,
    /// Precompiled plugin DLLs referenced (not counting the response file's references, which
    /// `CompilationPipeline` does not list).
    pub plugins: Vec<PathBuf>,
    pub analyzers: Vec<PathBuf>,
    /// Project files (`*.<Analyzer>.additionalfile`) given to the analyzers as additional files:
    /// see [`assign_additional_files`].
    pub additional_files: Vec<Source>,
    pub allow_unsafe: bool,
    pub no_engine_references: bool,
    /// Builds only for the Editor: Editor tooling, not loaded by the game.
    pub editor_only: bool,
    /// Compiles against the .NET Standard 2.1 class library.
    pub net_standard: bool,
    pub root_namespace: String,
    /// The response file whose options the assembly compiles with.
    pub response_file: Option<ResponseFile>,
}

#[derive(Debug, Clone)]
pub struct Source {
    pub file: PathBuf,
    /// `Assets/...` or `Packages/<name>/...`
    pub path: String,
}

/// A directory scanned for scripts: `Assets` or a package root.
pub struct ScriptRoot {
    pub dir: PathBuf,
    pub virtual_path: String,
    pub is_package: bool,
    /// Listed in the manifest's `testables`: its test assemblies build.
    pub testable: bool,
}

/// A script-graph input file discovered during an earlier project walk.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ScannedScriptKind {
    Asmdef,
    Asmref,
    Cs,
    /// `*.additionalfile`: an analyzer's additional file.
    AdditionalFile,
}

impl ScannedScriptKind {
    /// The kind of a script-graph input file, by its extension.
    pub fn of(extension: &str) -> Option<Self> {
        match extension {
            "asmdef" => Some(Self::Asmdef),
            "asmref" => Some(Self::Asmref),
            "cs" => Some(Self::Cs),
            ADDITIONAL_FILE_EXTENSION => Some(Self::AdditionalFile),
            _ => None,
        }
    }

    /// Whether the entry keeps its Unity virtual path (the others need only the file).
    pub fn has_virtual_path(self) -> bool {
        matches!(self, Self::Cs | Self::AdditionalFile)
    }
}

/// The extension of the files the Editor hands to analyzers and source generators as additional
/// files (`RoslynAdditionalFileImporter`).
pub const ADDITIONAL_FILE_EXTENSION: &str = "additionalfile";

/// Pre-walked `.asmdef`, `.asmref`, `.cs` or `.additionalfile` file in `WalkDir::sort_by_file_name()` order.
#[derive(Debug, Clone)]
pub struct ScannedScript {
    /// Index into `GraphInput::roots` (`0` = `Assets`, `1..` = packages in order).
    pub root_index: usize,
    pub file: PathBuf,
    /// Path relative to the root directory (determines `sort_by_file_name()` order).
    pub relative: PathBuf,
    /// Unity virtual path (`Assets/...` or `Packages/<name>/...`).
    pub virtual_path: String,
    pub kind: ScannedScriptKind,
}

pub struct GraphInput<'a> {
    pub roots: &'a [ScriptRoot],
    /// Pre-walked script files from [`crate::Project::scan_project`], avoiding a redundant
    /// `WalkDir` over `Assets/` and `Packages/`. When `None`, `build` walks `roots` directly.
    pub scanned: Option<&'a [ScannedScript]>,
    pub profile: &'a Profile,
    pub settings: &'a Settings,
    pub mode: CompileMode,
    /// `Android`, `Standalone`, `iOS`, ...
    pub target_group: &'a str,
    /// Package name → version, for `versionDefines`.
    pub package_versions: &'a BTreeMap<String, String>,
    pub plugins: &'a [Plugin],
    /// GUID of every asmdef, for `GUID:` references.
    pub asmdef_guid: &'a dyn Fn(&Path) -> Option<String>,
    /// Alias GUIDs mapped from `unbound-compat.json` `asmdefGuidMap`:
    /// `(lowercase_unity_guid, lowercase_target_virtual_path)`.
    pub asmdef_guid_aliases: &'a [(String, String)],
    /// File names of the class library references; a plugin of the same name is not referenced.
    pub bcl_names: &'a HashSet<String>,
    /// The target's API compatibility level is .NET Standard 2.1 (runtime assemblies only; the
    /// Editor builds Editor-only assemblies against .NET Framework either way).
    pub net_standard: bool,
    /// Whether the installation has an engine module assembly (`UnityEngine.IdentifiersModule`),
    /// for the profile's module defines.
    pub has_engine_module: &'a dyn Fn(&str) -> bool,
    /// The class library's directories, where a response file's `-r` names resolve.
    pub system_reference_dirs: &'a [PathBuf],
}

#[derive(Debug, Default)]
pub struct Graph {
    /// In dependency order: every assembly after the assemblies it references.
    pub assemblies: Vec<ScriptAssembly>,
    pub warnings: Vec<String>,
    /// The engine module assemblies (`UnityEngine.<Name>Module`) the assemblies that are not
    /// Editor-only do not compile against: see [`crate::modules`].
    pub excluded_modules: std::collections::BTreeSet<String>,
    /// The modules of those a built-in package controls, which the project's packages leave out.
    pub disabled_modules: Vec<crate::modules::DisabledModule>,
}

impl Graph {
    pub fn get(&self, name: &str) -> Option<&ScriptAssembly> {
        self.assemblies.iter().find(|a| a.name == name)
    }
}

struct Definition {
    json: AsmdefJson,
    file: PathBuf,
    virtual_path: String,
    guid: Option<String>,
    sources: Vec<Source>,
    /// From a package not listed in `testables`.
    untestable_package: bool,
}

/// The assemblies of the uGUI package were engine assemblies once; Unity still references them
/// from every assembly but those of the packages they depend on.
const UGUI_RUNTIME: &str = "UnityEngine.UI";
const UGUI_EDITOR: &str = "UnityEditor.UI";
const TEST_RUNTIME: &str = "UnityEngine.TestRunner";
const TEST_EDITOR: &str = "UnityEditor.TestRunner";
const NUNIT: &str = "nunit.framework.dll";

enum Owner {
    Asmdef(usize),
    /// An asmref, by the reference it names.
    Asmref(String),
}

pub fn build(input: &GraphInput<'_>) -> Result<Graph> {
    let mut graph = Graph::default();
    let mut definitions: Vec<Definition> = Vec::new();
    let mut owners: HashMap<PathBuf, Owner> = HashMap::new();
    let mut scripts: Vec<(Source, bool)> = Vec::new(); // (source, in a package)
    let mut additional_files: Vec<Source> = Vec::new();

    let mut handle_entry = |file: &Path,
                            kind: ScannedScriptKind,
                            virtual_path: String,
                            root: &ScriptRoot|
     -> Result<()> {
        let dir = file.parent().unwrap().to_path_buf();
        match kind {
            ScannedScriptKind::Asmdef => {
                let text = std::fs::read_to_string(file)?;
                let json: AsmdefJson = parse_lenient_json(&text)
                    .with_context(|| format!("reading {}", file.display()))?;
                if owners.contains_key(&dir) {
                    graph.warnings.push(format!(
                        "{}: a folder can have one asmdef or asmref",
                        file.display()
                    ));
                    return Ok(());
                }
                let relative = file.strip_prefix(&root.dir).unwrap_or(file);
                let asmdef_virtual_path =
                    format!("{}/{}", root.virtual_path, crate::unity_path(relative));
                owners.insert(dir, Owner::Asmdef(definitions.len()));
                definitions.push(Definition {
                    guid: (input.asmdef_guid)(file),
                    json,
                    file: file.to_path_buf(),
                    virtual_path: asmdef_virtual_path,
                    sources: Vec::new(),
                    untestable_package: root.is_package && !root.testable,
                });
            }
            ScannedScriptKind::Asmref => {
                #[derive(Deserialize)]
                struct Asmref {
                    reference: String,
                }
                let text = std::fs::read_to_string(file)?;
                let asmref: Asmref = parse_lenient_json(&text)
                    .with_context(|| format!("reading {}", file.display()))?;
                owners.entry(dir).or_insert(Owner::Asmref(asmref.reference));
            }
            ScannedScriptKind::Cs => {
                scripts.push((
                    Source {
                        file: file.to_path_buf(),
                        path: virtual_path,
                    },
                    root.is_package,
                ));
            }
            ScannedScriptKind::AdditionalFile => additional_files.push(Source {
                file: file.to_path_buf(),
                path: virtual_path,
            }),
        }
        Ok(())
    };

    if let Some(scanned) = input.scanned {
        for entry in scanned {
            let Some(root) = input.roots.get(entry.root_index) else {
                continue;
            };
            handle_entry(&entry.file, entry.kind, entry.virtual_path.clone(), root)?;
        }
    } else {
        for root in input.roots {
            let walker = walkdir::WalkDir::new(&root.dir)
                .follow_links(true)
                .sort_by_file_name()
                .into_iter()
                .filter_entry(|e| e.depth() == 0 || !is_hidden(&e.file_name().to_string_lossy()));
            for entry in walker {
                let entry = entry?;
                if !entry.file_type().is_file() {
                    continue;
                }
                let file = entry.path();
                let Some(kind) = file
                    .extension()
                    .and_then(|e| e.to_str())
                    .and_then(ScannedScriptKind::of)
                else {
                    continue;
                };
                let virtual_path = if kind.has_virtual_path() {
                    let relative = file.strip_prefix(&root.dir).unwrap_or(file);
                    format!("{}/{}", root.virtual_path, crate::unity_path(relative))
                } else {
                    String::new()
                };
                handle_entry(file, kind, virtual_path, root)?;
            }
        }
    }

    let by_name: HashMap<String, usize> = definitions
        .iter()
        .enumerate()
        .map(|(i, d)| (d.json.name.clone(), i))
        .collect();
    let mut by_guid: HashMap<String, usize> = definitions
        .iter()
        .enumerate()
        .filter_map(|(i, d)| Some((d.guid.as_ref()?.to_ascii_lowercase(), i)))
        .collect();
    if !input.asmdef_guid_aliases.is_empty() {
        let by_virtual_path: HashMap<String, usize> = definitions
            .iter()
            .enumerate()
            .map(|(i, d)| (d.virtual_path.to_ascii_lowercase(), i))
            .collect();
        for (alias_guid, target_vpath) in input.asmdef_guid_aliases {
            let Some(&idx) = by_virtual_path.get(target_vpath) else {
                continue;
            };
            if let Some(&existing) = by_guid.get(alias_guid) {
                if existing != idx {
                    graph.warnings.push(format!(
                        "asmdef GUID alias {alias_guid} for '{}' collides with '{}'",
                        definitions[idx].virtual_path, definitions[existing].virtual_path
                    ));
                }
                continue;
            }
            by_guid.insert(alias_guid.clone(), idx);
        }
    }
    let resolve_reference = |reference: &str| -> Option<usize> {
        match reference.strip_prefix("GUID:") {
            Some(guid) => by_guid.get(&guid.to_ascii_lowercase()).copied(),
            None => by_name.get(reference).copied(),
        }
    };

    // Assign scripts to their owners.
    let mut predefined_sources: BTreeMap<Predefined, Vec<Source>> = BTreeMap::new();
    let roots: Vec<&Path> = input.roots.iter().map(|r| r.dir.as_path()).collect();
    for (source, in_package) in scripts {
        let mut dir = source.file.parent();
        let mut owner = None;
        while let Some(d) = dir {
            if let Some(o) = owners.get(d) {
                owner = Some(o);
                break;
            }
            if roots.contains(&d) {
                break;
            }
            dir = d.parent();
        }
        match owner {
            Some(Owner::Asmdef(i)) => definitions[*i].sources.push(source),
            Some(Owner::Asmref(reference)) => match resolve_reference(reference) {
                Some(i) => definitions[i].sources.push(source),
                None => graph.warnings.push(format!(
                    "{}: asmref names a missing assembly `{reference}`",
                    source.path
                )),
            },
            None if in_package => {}
            None => {
                let kind = predefined_for(&source.path);
                predefined_sources.entry(kind).or_default().push(source);
            }
        }
    }

    // Response files, read once each.
    let assets = input
        .roots
        .iter()
        .find(|r| !r.is_package && r.virtual_path == "Assets")
        .map(|r| r.dir.clone());
    let mut response_cache: HashMap<PathBuf, ResponseFile> = HashMap::new();
    let mut response_file =
        |folder: Option<&Path>, warnings: &mut Vec<String>| -> Option<ResponseFile> {
            let assets = assets.as_deref()?;
            let path = response_files::applying(assets, folder)?;
            if let Some(known) = response_cache.get(&path) {
                return Some(known.clone());
            }
            let project = assets.parent().unwrap_or(assets);
            let parsed = response_files::read(&path, project, input.system_reference_dirs);
            warnings.extend(parsed.errors.iter().cloned());
            response_cache.insert(path, parsed.clone());
            Some(parsed)
        };

    // Defines shared by every assembly.
    let project_defines = input.settings.defines_for(input.target_group);
    let base_defines = |editor_only: bool| {
        let mut d = input.profile.engine_defines(
            input.mode,
            input.target_group,
            editor_only,
            input.net_standard,
            input.settings.input_handling,
            input.has_engine_module,
        );
        d.extend(project_defines.iter().cloned());
        d
    };
    let unity_version = input.profile.version.to_string();
    let version_of = |name: &str| -> Option<&str> {
        if name == "Unity" {
            Some(unity_version.as_str())
        } else {
            input.package_versions.get(name).map(String::as_str)
        }
    };

    // Which asmdefs build, and with which defines.
    let platform_ok = |json: &AsmdefJson| -> bool {
        let platform = if input.mode == CompileMode::EditorPlayMode {
            "Editor"
        } else {
            player_platform(input.target_group)
        };
        if !json.include_platforms.is_empty() {
            json.include_platforms.iter().any(|p| p == platform)
        } else {
            !json.exclude_platforms.iter().any(|p| p == platform)
        }
    };
    let mut included = vec![false; definitions.len()];
    let mut defines_of: Vec<Vec<String>> = vec![Vec::new(); definitions.len()];
    let mut response_of: Vec<Option<ResponseFile>> = vec![None; definitions.len()];
    for (i, def) in definitions.iter().enumerate() {
        if def.sources.is_empty() || !platform_ok(&def.json) {
            continue;
        }
        if def.untestable_package && def.json.is_test() {
            continue;
        }
        let editor_only = def.json.is_editor_only();
        let mut defines = base_defines(editor_only);
        for vd in &def.json.version_defines {
            if vd.define.is_empty() {
                continue;
            }
            if version_of(&vd.name).is_some_and(|v| semver::matches(&vd.expression, v)) {
                defines.push(vd.define.clone());
            }
        }
        defines.extend(input.profile.language_defines().iter().cloned());
        dedup(&mut defines);
        // The response file's defines count for the constraints, not among the assembly's defines.
        let response = response_file(def.file.parent(), &mut graph.warnings);
        let mut constraint_defines = defines.clone();
        if let Some(r) = &response {
            constraint_defines.extend(r.defines.iter().cloned());
        }
        if !def
            .json
            .define_constraints
            .iter()
            .all(|c| constraint_holds(c, &constraint_defines))
        {
            continue;
        }
        included[i] = true;
        defines_of[i] = defines;
        response_of[i] = response;
    }
    // An assembly whose references are missing still builds (Unity warns); drop only references.

    let plugin_ok = |plugin: &Plugin, defines: &[String]| {
        let editor = input.mode == CompileMode::EditorPlayMode;
        let platform = if editor {
            "Editor"
        } else {
            plugin_player_platform(input.target_group)
        };
        plugin.compatible_with(platform)
            && (!editor || plugin.editor_machine_allowed())
            && !input.bcl_names.contains(plugin.file_name())
            && plugin
                .define_constraints
                .iter()
                .all(|c| constraint_holds(c, defines))
    };
    let editor_mode = input.mode == CompileMode::EditorPlayMode;
    let exists = |name: &str| by_name.get(name).is_some_and(|&i| included[i]);
    // The references Unity adds without an asmdef naming them.
    let implicit_references = |name: &str, editor_only: bool, test: bool| -> Vec<String> {
        let mut out = Vec::new();
        // IL post-processor assemblies (`*.CodeGen`) build apart, with only what they name.
        if name.ends_with(".CodeGen") {
            return out;
        }
        let is_ugui = name == UGUI_RUNTIME || name == UGUI_EDITOR;
        let is_test_runner = name == TEST_RUNTIME || name == TEST_EDITOR;
        if !is_ugui && !is_test_runner && input.profile.has(Feature::ImplicitUguiReferences) {
            out.push(UGUI_RUNTIME.to_string());
            if editor_mode {
                out.push(UGUI_EDITOR.to_string());
            }
        }
        if name == UGUI_EDITOR {
            out.push(UGUI_RUNTIME.to_string());
        }
        if !is_test_runner
            && (test || (editor_only && input.profile.has(Feature::ImplicitTestRunnerReferences)))
        {
            out.push(TEST_RUNTIME.to_string());
            if editor_mode {
                out.push(TEST_EDITOR.to_string());
            }
        }
        out.retain(|r| r != name && exists(r));
        out
    };
    let logged_duplicates = std::cell::RefCell::new(HashSet::new());
    let logged_unresolved_ties = std::cell::RefCell::new(HashSet::new());
    let measured_plugin_ties =
        input.profile.version.measured_family() == Some(MeasuredFamily::Unity6000_0);
    // The managed plugins an assembly with these defines may reference.
    let available = |defines: &[String]| -> Vec<&Plugin> {
        let (kept, ignored) = one_per_file_name(
            input
                .plugins
                .iter()
                .filter(|p| !p.analyzer && plugin_ok(p, defines)),
            measured_plugin_ties,
            |kept, other| {
                if logged_unresolved_ties
                    .borrow_mut()
                    .insert(other.file.clone())
                {
                    tracing::warn!(
                        "Managed plugins '{}' and '{}' have the same assembly name and version and lack distinct asset GUIDs. Keeping the existing reference selection for this tie.",
                        kept.path,
                        other.path
                    );
                }
            },
        );
        for (used, dropped) in ignored {
            if logged_duplicates.borrow_mut().insert(dropped.file.clone()) {
                log_ignored_duplicate(used, dropped);
            }
        }
        kept
    };
    let nunit = |editor_only: bool, test: bool, available: &[&Plugin]| -> Option<PathBuf> {
        if !(test || (editor_only && input.profile.has(Feature::ImplicitTestRunnerReferences))) {
            return None;
        }
        available
            .iter()
            .find(|p| p.file_name() == NUNIT)
            .map(|p| p.file.clone())
    };

    let mut assemblies: Vec<ScriptAssembly> = Vec::new();
    for (i, def) in definitions.iter().enumerate() {
        if !included[i] {
            continue;
        }
        let defines = &defines_of[i];
        let test = def
            .json
            .optional_unity_references
            .iter()
            .any(|r| r == "TestAssemblies");
        let mut references = implicit_references(&def.json.name, def.json.is_editor_only(), test);
        for reference in &def.json.references {
            match resolve_reference(reference) {
                Some(j) if included[j] => references.push(definitions[j].json.name.clone()),
                Some(_) => {}
                None => graph.warnings.push(format!(
                    "{}: reference `{reference}` matches no assembly",
                    def.json.name
                )),
            }
        }
        let available = available(defines);
        let mut plugins: Vec<PathBuf> = if def.json.override_references {
            def.json
                .precompiled_references
                .iter()
                .filter_map(|name| {
                    available
                        .iter()
                        .find(|p| p.file_name() == name)
                        .map(|p| p.file.clone())
                })
                .collect()
        } else {
            available
                .iter()
                .filter(|p| !p.explicitly_referenced)
                .map(|p| p.file.clone())
                .collect()
        };
        plugins.extend(nunit(def.json.is_editor_only(), test, &available));
        dedup_paths(&mut plugins);
        dedup(&mut references);
        let mut sources = def.sources.clone();
        sources.sort_by(|a, b| a.path.cmp(&b.path));
        assemblies.push(ScriptAssembly {
            name: def.json.name.clone(),
            asmdef: Some(def.file.clone()),
            predefined: None,
            sources,
            defines: defines.clone(),
            references,
            plugins,
            analyzers: Vec::new(),
            additional_files: Vec::new(),
            allow_unsafe: def.json.allow_unsafe_code,
            no_engine_references: def.json.no_engine_references,
            editor_only: def.json.is_editor_only(),
            net_standard: input.net_standard && !def.json.is_editor_only(),
            root_namespace: def.json.root_namespace.clone(),
            response_file: response_of[i].clone(),
        });
    }

    // Predefined assemblies reference every auto-referenced assembly that builds, the Editor-only
    // ones too when they build (for Play mode: runtime scripts use them under `#if UNITY_EDITOR`;
    // Unity 6000.0.71f1, tests/projects/compilesetup `assembly.Assembly-CSharp.references`).
    let auto: Vec<String> = definitions
        .iter()
        .enumerate()
        .filter(|(i, d)| included[*i] && d.json.auto_referenced)
        .map(|(_, d)| d.json.name.clone())
        .collect();
    for (kind, mut sources) in predefined_sources {
        if kind.is_editor() && input.mode == CompileMode::Player {
            continue;
        }
        let mut defines = base_defines(kind.is_editor());
        defines.extend(input.profile.language_defines().iter().cloned());
        dedup(&mut defines);
        let mut references = implicit_references(kind.name(), kind.is_editor(), false);
        references.extend(auto.iter().cloned());
        let earlier: &[Predefined] = match kind {
            Predefined::FirstPass => &[],
            Predefined::EditorFirstPass => &[Predefined::FirstPass],
            Predefined::Main => &[Predefined::FirstPass],
            Predefined::Editor => &[
                Predefined::FirstPass,
                Predefined::EditorFirstPass,
                Predefined::Main,
            ],
        };
        for e in earlier {
            if assemblies.iter().any(|a| a.predefined == Some(*e)) {
                references.push(e.name().to_string());
            }
        }
        let available = available(&defines);
        let mut plugins: Vec<PathBuf> = available
            .iter()
            .filter(|p| !p.explicitly_referenced)
            .map(|p| p.file.clone())
            .collect();
        plugins.extend(nunit(kind.is_editor(), false, &available));
        let response = response_file(None, &mut graph.warnings);
        dedup_paths(&mut plugins);
        dedup(&mut references);
        sources.sort_by(|a, b| a.path.cmp(&b.path));
        assemblies.push(ScriptAssembly {
            name: kind.name().to_string(),
            asmdef: None,
            predefined: Some(kind),
            sources,
            defines,
            references,
            plugins,
            analyzers: Vec::new(),
            additional_files: Vec::new(),
            allow_unsafe: input.settings.allow_unsafe_code,
            no_engine_references: false,
            editor_only: kind.is_editor(),
            net_standard: input.net_standard && !kind.is_editor(),
            root_namespace: String::new(),
            response_file: response,
        });
    }

    assign_analyzers(
        &mut assemblies,
        input,
        &owners,
        &definitions,
        &resolve_reference,
        &roots,
    );
    assign_additional_files(&mut assemblies, additional_files);
    graph.assemblies = topological(assemblies)?;
    Ok(graph)
}

/// The precompiled plugins of `candidates` (enabled for the platform, define constraints met) an
/// assembly may reference, one per file name, as the Editor narrows them (Unity 6000.0.71f1,
/// tests/projects/compilesetup `plugins.*`, `assembly.Probe.Explicit*.plugins`): of the plugins
/// that declare one assembly name the highest version comes first, the others after every first
/// one (the Editor logs those of a lower version), and of several with one file name the first
/// is taken. Copies of one assembly under different file names are all referenced (the Editor
/// then fails with CS1704, as the compile here does). Both the Editor and Player graphs in
/// tests/projects/pluginties order asset GUIDs when file name, assembly name and version
/// match. Auto Reference determines which assemblies use that copy. Missing or shared GUIDs
/// preserve the existing selection with a diagnostic, since the Editor can allocate new GUIDs
/// on import. Returns the plugins and each lower version with the copy selected over it.
fn one_per_file_name<'p>(
    candidates: impl Iterator<Item = &'p Plugin>,
    measured_plugin_ties: bool,
    mut unresolved_tie: impl FnMut(&Plugin, &Plugin),
) -> (Vec<&'p Plugin>, Vec<(&'p Plugin, &'p Plugin)>) {
    let mut first: Vec<&Plugin> = Vec::new();
    let mut later: Vec<&Plugin> = Vec::new();
    let mut lower = Vec::new();
    let mut by_name: HashMap<&str, usize> = HashMap::new();
    for plugin in candidates {
        // A DLL whose identity cannot be read goes by its file name.
        let name = plugin
            .identity
            .as_ref()
            .map_or(plugin.file_name(), |i| i.name.as_str());
        let Some(&slot) = by_name.get(name) else {
            by_name.insert(name, first.len());
            first.push(plugin);
            continue;
        };
        let version = |p: &Plugin| p.identity.as_ref().map(|i| i.version);
        let (old, new) = (version(first[slot]), version(plugin));
        if new > old {
            lower.push((plugin, first[slot]));
            later.push(std::mem::replace(&mut first[slot], plugin));
        } else {
            if new < old {
                lower.push((first[slot], plugin));
            }
            later.push(plugin);
        }
    }
    let mut file_slots = HashMap::new();
    let mut equal_versions: HashMap<usize, Vec<&Plugin>> = HashMap::new();
    let mut plugins: Vec<&Plugin> = Vec::new();
    for plugin in first.into_iter().chain(later) {
        match file_slots.entry(plugin.file_name()) {
            Entry::Vacant(entry) => {
                entry.insert(plugins.len());
                plugins.push(plugin);
            }
            Entry::Occupied(entry) => {
                let slot = *entry.get();
                if measured_plugin_ties
                    && plugin.identity.is_some()
                    && plugin.identity == plugins[slot].identity
                {
                    equal_versions.entry(slot).or_default().push(plugin);
                }
            }
        }
    }
    if measured_plugin_ties {
        for (slot, selected) in plugins.iter_mut().enumerate() {
            if let Some(tied) = equal_versions.remove(&slot) {
                *selected = select_equal_version(*selected, &tied, &mut unresolved_tie);
            }
        }
        for (used, _) in &mut lower {
            let selected = plugins[file_slots[used.file_name()]];
            if selected.identity == used.identity {
                *used = selected;
            }
        }
    }
    (plugins, lower)
}

/// Select one precompiled managed plugin per file name for staging into a Player build, matching
/// the script assembly graph's selection (highest assembly version first, then asset GUID order
/// under [`MeasuredFamily::Unity6000_0`]).
///
/// When `graph` already resolved a copy for a file name (respecting per-assembly
/// `defineConstraints`), only copies referenced by `graph` remain eligible for that file name so
/// the staged player DLL always matches the assembly compiled against.
pub fn select_staged_plugins<'p>(
    candidates: impl IntoIterator<Item = &'p Plugin>,
    graph: &Graph,
    profile: &Profile,
) -> Vec<&'p Plugin> {
    let candidates: Vec<&'p Plugin> = candidates.into_iter().collect();
    let graph_paths: HashSet<&Path> = graph
        .assemblies
        .iter()
        .flat_map(|asm| asm.plugins.iter().map(PathBuf::as_path))
        .collect();
    let graph_names: HashSet<&str> = candidates
        .iter()
        .filter(|plugin| graph_paths.contains(plugin.file.as_path()))
        .map(|plugin| plugin.file_name())
        .collect();
    let measured_plugin_ties =
        profile.version.measured_family() == Some(MeasuredFamily::Unity6000_0);
    let (kept, _) = one_per_file_name(
        candidates.into_iter().filter(|plugin| {
            !graph_names.contains(plugin.file_name()) || graph_paths.contains(plugin.file.as_path())
        }),
        measured_plugin_ties,
        |_, _| {},
    );
    kept
}

/// Keep the original selection if the equal-version group has an unresolved GUID.
fn select_equal_version<'p>(
    first: &'p Plugin,
    tied: &[&'p Plugin],
    unresolved_tie: &mut impl FnMut(&Plugin, &Plugin),
) -> &'p Plugin {
    let mut owners = HashMap::new();
    let mut lowest = first;
    let mut lowest_order = None;
    let mut ambiguous = false;
    for candidate in std::iter::once(first).chain(tied.iter().copied()) {
        let Some(guid) = candidate.guid else {
            let other = if std::ptr::eq(candidate, first) {
                tied[0]
            } else {
                first
            };
            unresolved_tie(other, candidate);
            ambiguous = true;
            continue;
        };
        if let Some(owner) = owners.insert(guid, candidate) {
            unresolved_tie(owner, candidate);
            ambiguous = true;
        }
        // Each textual pair spells the low hex digit before the high one
        // for the ordering measured by tests/projects/pluginties.
        let order = crate::plugins::guid_order_bytes(guid);
        if lowest_order.is_none_or(|current| order < current) {
            lowest = candidate;
            lowest_order = Some(order);
        }
    }
    if ambiguous { first } else { lowest }
}

#[cfg(test)]
mod plugin_tie_tests {
    use super::*;
    use crate::{assembly_identity::AssemblyIdentity, plugins::plugin_from_meta};

    fn plugin(path: &str, guid: &str) -> Plugin {
        let meta = unbound_yaml::parse_value(&format!("guid: {guid}")).unwrap();
        let mut plugin = plugin_from_meta(Path::new(path), path.to_owned(), &meta);
        plugin.identity = Some(AssemblyIdentity {
            name: "Plugin".into(),
            version: [1, 0, 0, 0],
        });
        plugin
    }

    #[test]
    fn plugin_tie_preserves_path_order_when_unmeasured() {
        let asset = plugin("Assets/Plugin.dll", "20000000000000000000000000000000");
        let package = plugin(
            "Packages/example/Plugin.dll",
            "10000000000000000000000000000000",
        );
        let candidates = [&asset, &package];
        let (selected, _) = one_per_file_name(candidates.into_iter(), false, |_, _| unreachable!());
        assert_eq!(selected[0].path, asset.path);
        let (selected, _) = one_per_file_name(candidates.into_iter(), true, |_, _| unreachable!());
        assert_eq!(selected[0].path, package.path);
    }

    #[test]
    fn plugin_tie_keeps_path_order_when_any_eligible_copy_has_an_unresolved_guid() {
        let ambiguous = "20000000000000000000000000000000";
        let first = plugin("Assets/A/Plugin.dll", ambiguous);
        let lower = plugin("Assets/B/Plugin.dll", "10000000000000000000000000000000");
        for last in [
            plugin("Assets/C/Plugin.dll", ambiguous),
            plugin("Assets/C/Plugin.dll", "00000000000000000000000000000000"),
        ] {
            let mut diagnosed = Vec::new();
            let (selected, _) =
                one_per_file_name([&first, &lower, &last].into_iter(), true, |kept, other| {
                    diagnosed.push((kept.path.clone(), other.path.clone()));
                });
            assert_eq!(diagnosed, [(first.path.clone(), last.path.clone())]);
            assert_eq!(selected[0].path, first.path);
        }
    }

    #[test]
    fn plugin_tie_diagnoses_a_shared_guid_across_reference_modes() {
        let guid = "20000000000000000000000000000000";
        let first = plugin("Assets/A/Plugin.dll", guid);
        let second = plugin("Assets/B/Plugin.dll", "10000000000000000000000000000000");
        let mut explicit = plugin("Packages/example/Plugin.dll", guid);
        explicit.explicitly_referenced = true;
        let mut diagnosed = Vec::new();
        let (selected, _) = one_per_file_name(
            [&first, &second, &explicit].into_iter(),
            true,
            |first, other| {
                diagnosed.push((first.path.clone(), other.path.clone()));
            },
        );
        assert_eq!(diagnosed, [(first.path.clone(), explicit.path.clone())]);
        assert_eq!(selected[0].path, first.path);
    }

    #[test]
    fn plugin_tie_diagnoses_an_unresolved_pair() {
        let guid = "10000000000000000000000000000000";
        let asset = plugin("Assets/Plugin.dll", guid);
        for package in [
            plugin("Packages/example/Plugin.dll", guid),
            plugin(
                "Packages/example/Plugin.dll",
                "00000000000000000000000000000000",
            ),
        ] {
            let mut diagnosed = false;
            let (selected, ignored) =
                one_per_file_name([&asset, &package].into_iter(), true, |kept, other| {
                    assert_eq!(kept.path, asset.path);
                    assert_eq!(other.path, package.path);
                    diagnosed = true;
                });
            assert!(diagnosed);
            assert_eq!(selected[0].path, asset.path);
            assert!(ignored.is_empty());
        }
    }

    fn plugin_with_importer(path: &str, guid: &str, importer: &str) -> Plugin {
        let meta =
            unbound_yaml::parse_value(&format!("fileFormatVersion: 2\nguid: {guid}\n{importer}"))
                .unwrap();
        let mut plugin = plugin_from_meta(Path::new(path), path.to_owned(), &meta);
        plugin.identity = Some(AssemblyIdentity {
            name: "TiePlugin".into(),
            version: [1, 0, 0, 0],
        });
        plugin
    }

    fn build_player_graph(
        version: &str,
        mode: CompileMode,
        target_group: &str,
        plugins: &[Plugin],
    ) -> Graph {
        let profile = Profile::for_version(version.parse().unwrap()).unwrap();
        let settings = Settings::default();
        let roots = [ScriptRoot {
            dir: PathBuf::from("Assets"),
            virtual_path: "Assets".into(),
            is_package: false,
            testable: true,
        }];
        let scanned = [ScannedScript {
            root_index: 0,
            file: PathBuf::from("Assets/Game.cs"),
            relative: PathBuf::from("Game.cs"),
            virtual_path: "Assets/Game.cs".into(),
            kind: ScannedScriptKind::Cs,
        }];
        let package_versions = BTreeMap::new();
        let bcl_names = HashSet::new();
        build(&GraphInput {
            roots: &roots,
            scanned: Some(&scanned),
            profile: &profile,
            settings: &settings,
            mode,
            target_group,
            package_versions: &package_versions,
            plugins,
            asmdef_guid: &|_| None,
            asmdef_guid_aliases: &[],
            bcl_names: &bcl_names,
            net_standard: true,
            has_engine_module: &|_| false,
            system_reference_dirs: &[],
        })
        .unwrap()
    }

    #[test]
    fn player_mode_resolves_equal_version_plugin_ties_by_guid_order() {
        let any_platform = "PluginImporter:\n  platformData:\n    Any:\n      enabled: 1\n";
        // Package copy has an earlier GUID (low nibble 0 < 6) than the Assets copy, reversing path order.
        let assets_late = plugin_with_importer(
            "Assets/Plugins/TiePlugin.dll",
            "d6000000000000000000000000000000",
            any_platform,
        );
        let package_early = plugin_with_importer(
            "Packages/com.example.pkg/TiePlugin.dll",
            "70000000000000000000000000000000",
            any_platform,
        );
        let plugins = [assets_late.clone(), package_early.clone()];

        for target in ["Android", "iOS", "Standalone"] {
            let graph = build_player_graph("6000.0.71f1", CompileMode::Player, target, &plugins);
            assert_eq!(
                graph.get("Assembly-CSharp").unwrap().plugins,
                [PathBuf::from("Packages/com.example.pkg/TiePlugin.dll")],
                "Player build for {target} should pick the earlier-GUID copy on 6000.0"
            );
        }

        // Control: reversing the GUIDs flips the winner back to Assets/.
        let assets_early = plugin_with_importer(
            "Assets/Plugins/TiePlugin.dll",
            "70000000000000000000000000000000",
            any_platform,
        );
        let package_late = plugin_with_importer(
            "Packages/com.example.pkg/TiePlugin.dll",
            "d6000000000000000000000000000000",
            any_platform,
        );
        let reversed = [assets_early, package_late];
        let graph = build_player_graph("6000.0.71f1", CompileMode::Player, "Android", &reversed);
        assert_eq!(
            graph.get("Assembly-CSharp").unwrap().plugins,
            [PathBuf::from("Assets/Plugins/TiePlugin.dll")]
        );

        // Control: unmeasured release family preserves path order in Player mode.
        let unmeasured = build_player_graph("6000.3.0f1", CompileMode::Player, "Android", &plugins);
        assert_eq!(
            unmeasured.get("Assembly-CSharp").unwrap().plugins,
            [PathBuf::from("Assets/Plugins/TiePlugin.dll")]
        );
    }

    #[test]
    fn player_mode_platform_eligibility_and_shared_guid_fallback() {
        let editor_only = "PluginImporter:\n  platformData:\n    Any:\n      enabled: 0\n    Editor:\n      enabled: 1\n";
        let android_only = "PluginImporter:\n  platformData:\n    Any:\n      enabled: 0\n    Android:\n      enabled: 1\n";
        let any_platform = "PluginImporter:\n  platformData:\n    Any:\n      enabled: 1\n";

        // Platform eligibility must filter before GUID tie-breaking: earlier GUID is Editor-only.
        let editor_early = plugin_with_importer(
            "Packages/com.example.pkg/TiePlugin.dll",
            "10000000000000000000000000000000",
            editor_only,
        );
        let android_late = plugin_with_importer(
            "Assets/Plugins/TiePlugin.dll",
            "ff000000000000000000000000000000",
            android_only,
        );
        let plugins = [android_late, editor_early];
        let android_graph =
            build_player_graph("6000.0.71f1", CompileMode::Player, "Android", &plugins);
        assert_eq!(
            android_graph.get("Assembly-CSharp").unwrap().plugins,
            [PathBuf::from("Assets/Plugins/TiePlugin.dll")]
        );
        let editor_graph = build_player_graph(
            "6000.0.71f1",
            CompileMode::EditorPlayMode,
            "Android",
            &plugins,
        );
        assert_eq!(
            editor_graph.get("Assembly-CSharp").unwrap().plugins,
            [PathBuf::from("Packages/com.example.pkg/TiePlugin.dll")]
        );

        // Shared GUID fallback in Player mode preserves the first-by-path copy.
        let shared = "20000000000000000000000000000000";
        let first = plugin_with_importer("Assets/A/TiePlugin.dll", shared, any_platform);
        let second = plugin_with_importer(
            "Packages/com.example.pkg/TiePlugin.dll",
            shared,
            any_platform,
        );
        let shared_graph =
            build_player_graph("6000.0.71f1", CompileMode::Player, "iOS", &[first, second]);
        assert_eq!(
            shared_graph.get("Assembly-CSharp").unwrap().plugins,
            [PathBuf::from("Assets/A/TiePlugin.dll")]
        );
    }
}

/// The line the Editor logs for a plugin it leaves out for a newer one of the same name.
fn log_ignored_duplicate(used: &Plugin, dropped: &Plugin) {
    let describe = |p: &Plugin| {
        let identity = p.identity.as_ref();
        format!(
            "{}, AssemblyName={}, Version={}, Culture=neutral",
            p.path,
            identity.map_or("", |i| i.name.as_str()),
            identity.map_or_else(String::new, |i| i.version_text())
        )
    };
    tracing::info!(
        "Duplicate assembly '{}' with different versions detected, using '{}' and ignoring '{}'.",
        used.file_name(),
        describe(used),
        describe(dropped)
    );
}

/// Roslyn analyzers and source generators of plugins (labelled `RoslynAnalyzer`), scoped as the
/// Editor scopes them: one in an assembly definition's folder (or a folder of one of its asmrefs)
/// runs on that assembly and on every assembly that references it, directly or not; one outside
/// any assembly definition runs on every assembly.
fn assign_analyzers(
    assemblies: &mut [ScriptAssembly],
    input: &GraphInput<'_>,
    owners: &HashMap<PathBuf, Owner>,
    definitions: &[Definition],
    resolve_reference: &dyn Fn(&str) -> Option<usize>,
    roots: &[&Path],
) {
    let owner_of = |file: &Path| -> Option<String> {
        let mut dir = file.parent();
        while let Some(d) = dir {
            match owners.get(d) {
                Some(Owner::Asmdef(i)) => return Some(definitions[*i].json.name.clone()),
                Some(Owner::Asmref(reference)) => {
                    return resolve_reference(reference).map(|i| definitions[i].json.name.clone());
                }
                None => {}
            }
            if roots.contains(&d) {
                return None;
            }
            dir = d.parent();
        }
        None
    };
    let analyzers: Vec<(Option<String>, PathBuf)> = input
        .plugins
        .iter()
        .filter(|p| p.analyzer)
        .map(|p| (owner_of(&p.file), p.file.clone()))
        .collect();
    if analyzers.is_empty() {
        return;
    }
    let index: HashMap<String, usize> = assemblies
        .iter()
        .enumerate()
        .map(|(i, a)| (a.name.clone(), i))
        .collect();
    fn collect(
        i: usize,
        assemblies: &[ScriptAssembly],
        index: &HashMap<String, usize>,
        analyzers: &[(Option<String>, PathBuf)],
        memo: &mut HashMap<usize, Vec<PathBuf>>,
        visiting: &mut HashSet<usize>,
    ) -> Vec<PathBuf> {
        if let Some(done) = memo.get(&i) {
            return done.clone();
        }
        if !visiting.insert(i) {
            return Vec::new();
        }
        let mut out = Vec::new();
        for reference in &assemblies[i].references {
            if let Some(&j) = index.get(reference) {
                out.extend(collect(j, assemblies, index, analyzers, memo, visiting));
            }
        }
        for (owner, file) in analyzers {
            if owner.is_none() || owner.as_deref() == Some(assemblies[i].name.as_str()) {
                out.push(file.clone());
            }
        }
        dedup_paths(&mut out);
        visiting.remove(&i);
        memo.insert(i, out.clone());
        out
    }
    let mut memo = HashMap::new();
    let mut visiting = HashSet::new();
    let sets: Vec<Vec<PathBuf>> = (0..assemblies.len())
        .map(|i| collect(i, assemblies, &index, &analyzers, &mut memo, &mut visiting))
        .collect();
    for (assembly, set) in assemblies.iter_mut().zip(sets) {
        assembly.analyzers = set;
    }
}

/// The additional files of each assembly, as the Editor hands them out (Unity 6000.0,
/// `RoslynAdditionalFileImporter`): `<name>.<Analyzer>.additionalfile` goes to the analyzers of
/// every assembly that runs the analyzer assembly `<Analyzer>.dll`, wherever the file is (Assets
/// or a package). The Editor's Bee record lists them per assembly as `AdditionalFiles`.
fn assign_additional_files(assemblies: &mut [ScriptAssembly], mut files: Vec<Source>) {
    if files.is_empty() {
        return;
    }
    files.sort_by(|a, b| a.path.cmp(&b.path));
    let target = |file: &Source| -> Option<String> {
        let name = file.file.file_name()?.to_str()?;
        let stem = name
            .strip_suffix(ADDITIONAL_FILE_EXTENSION)?
            .strip_suffix('.')?;
        let (_, analyzer) = stem.rsplit_once('.')?;
        (!analyzer.is_empty()).then(|| analyzer.to_string())
    };
    let targeted: Vec<(String, &Source)> =
        files.iter().filter_map(|f| Some((target(f)?, f))).collect();
    for assembly in assemblies.iter_mut() {
        if assembly.analyzers.is_empty() {
            continue;
        }
        let names: HashSet<&str> = assembly
            .analyzers
            .iter()
            .filter_map(|a| a.file_stem()?.to_str())
            .collect();
        assembly.additional_files = targeted
            .iter()
            .filter(|(analyzer, _)| names.contains(analyzer.as_str()))
            .map(|(_, f)| (*f).clone())
            .collect();
    }
}

fn predefined_for(path: &str) -> Predefined {
    let relative = path.strip_prefix("Assets/").unwrap_or(path);
    let mut parts = relative.split('/');
    let first = parts.next().unwrap_or_default();
    let folders: Vec<&str> = relative.split('/').collect();
    let folders = &folders[..folders.len().saturating_sub(1)];
    let editor = folders.iter().any(|p| *p == "Editor");
    let firstpass =
        folders.len() > 0 && matches!(first, "Plugins" | "Standard Assets" | "Pro Standard Assets");
    match (firstpass, editor) {
        (true, true) => Predefined::EditorFirstPass,
        (true, false) => Predefined::FirstPass,
        (false, true) => Predefined::Editor,
        (false, false) => Predefined::Main,
    }
}

/// The asmdef platform name of a Player of a build target group.
fn player_platform(group: &str) -> &str {
    match group {
        "Standalone" | "StandaloneLinux64" => "LinuxStandalone64",
        "StandaloneWindows64" => "WindowsStandalone64",
        "StandaloneOSX" => "macOSStandalone",
        "iPhone" => "iOS",
        other => other,
    }
}

fn plugin_player_platform(group: &str) -> &str {
    match group {
        "Standalone" | "StandaloneLinux64" => "Linux64",
        "StandaloneWindows64" => "Win64",
        "StandaloneOSX" => "OSXUniversal",
        "iPhone" => "iOS",
        other => other,
    }
}

/// `A`, `!A`, `A || B || !C`.
pub fn constraint_holds(constraint: &str, defines: &[String]) -> bool {
    constraint.split("||").any(|term| {
        let term = term.trim();
        match term.strip_prefix('!') {
            Some(symbol) => !defines.iter().any(|d| d == symbol.trim()),
            None => term.is_empty() || defines.iter().any(|d| d == term),
        }
    })
}

fn dedup_paths(list: &mut Vec<PathBuf>) {
    let mut seen = HashSet::new();
    list.retain(|item| seen.insert(item.clone()));
}

fn dedup(list: &mut Vec<String>) {
    let mut seen = HashSet::new();
    list.retain(|item| seen.insert(item.clone()));
}

fn topological(assemblies: Vec<ScriptAssembly>) -> Result<Vec<ScriptAssembly>> {
    let index: HashMap<String, usize> = assemblies
        .iter()
        .enumerate()
        .map(|(i, a)| (a.name.clone(), i))
        .collect();
    let mut state = vec![0u8; assemblies.len()]; // 0 new, 1 visiting, 2 done
    let mut order = Vec::with_capacity(assemblies.len());
    fn visit(
        i: usize,
        assemblies: &[ScriptAssembly],
        index: &HashMap<String, usize>,
        state: &mut [u8],
        order: &mut Vec<usize>,
    ) -> Result<()> {
        match state[i] {
            2 => return Ok(()),
            1 => bail!("assembly reference cycle through {}", assemblies[i].name),
            _ => {}
        }
        state[i] = 1;
        for r in &assemblies[i].references {
            if let Some(&j) = index.get(r) {
                visit(j, assemblies, index, state, order)?;
            }
        }
        state[i] = 2;
        order.push(i);
        Ok(())
    }
    let mut sorted: Vec<usize> = (0..assemblies.len()).collect();
    sorted.sort_by(|&a, &b| assemblies[a].name.cmp(&assemblies[b].name));
    for i in sorted {
        visit(i, &assemblies, &index, &mut state, &mut order)?;
    }
    let mut slots: Vec<Option<ScriptAssembly>> = assemblies.into_iter().map(Some).collect();
    Ok(order
        .into_iter()
        .map(|i| slots[i].take().unwrap())
        .collect())
}

/// asmdef files are JSON that Unity reads leniently: comments and trailing commas occur, and a
/// key may repeat (the first one wins: Input System's TestFixture asmdef names `versionDefines`
/// twice and the Editor applies the first).
fn parse_lenient_json<T: serde::de::DeserializeOwned>(text: &str) -> Result<T> {
    let text = text.trim_start_matches('\u{feff}');
    let value: FirstWins = match serde_json::from_str(text) {
        Ok(v) => v,
        Err(_) => serde_json::from_str(&strip_json_comments(text))?,
    };
    Ok(serde_json::from_value(value.0)?)
}

/// A JSON value whose objects keep the first of repeated keys.
struct FirstWins(serde_json::Value);

impl<'de> serde::Deserialize<'de> for FirstWins {
    fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        use serde_json::Value;
        struct Visitor;
        impl<'de> serde::de::Visitor<'de> for Visitor {
            type Value = FirstWins;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("JSON")
            }
            fn visit_bool<E>(self, v: bool) -> Result<FirstWins, E> {
                Ok(FirstWins(Value::Bool(v)))
            }
            fn visit_i64<E>(self, v: i64) -> Result<FirstWins, E> {
                Ok(FirstWins(v.into()))
            }
            fn visit_u64<E>(self, v: u64) -> Result<FirstWins, E> {
                Ok(FirstWins(v.into()))
            }
            fn visit_f64<E>(self, v: f64) -> Result<FirstWins, E> {
                Ok(FirstWins(v.into()))
            }
            fn visit_str<E>(self, v: &str) -> Result<FirstWins, E> {
                Ok(FirstWins(Value::String(v.to_owned())))
            }
            fn visit_string<E>(self, v: String) -> Result<FirstWins, E> {
                Ok(FirstWins(Value::String(v)))
            }
            fn visit_unit<E>(self) -> Result<FirstWins, E> {
                Ok(FirstWins(Value::Null))
            }
            fn visit_seq<A: serde::de::SeqAccess<'de>>(
                self,
                mut seq: A,
            ) -> Result<FirstWins, A::Error> {
                let mut out = Vec::new();
                while let Some(FirstWins(v)) = seq.next_element()? {
                    out.push(v);
                }
                Ok(FirstWins(Value::Array(out)))
            }
            fn visit_map<A: serde::de::MapAccess<'de>>(
                self,
                mut map: A,
            ) -> Result<FirstWins, A::Error> {
                let mut out = serde_json::Map::new();
                while let Some((key, FirstWins(v))) = map.next_entry::<String, FirstWins>()? {
                    out.entry(key).or_insert(v);
                }
                Ok(FirstWins(Value::Object(out)))
            }
        }
        deserializer.deserialize_any(Visitor)
    }
}

fn strip_json_comments(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    let bytes = text.as_bytes();
    let mut i = 0;
    let mut in_string = false;
    while i < bytes.len() {
        let c = bytes[i];
        if in_string {
            out.push(c as char);
            if c == b'\\' && i + 1 < bytes.len() {
                out.push(bytes[i + 1] as char);
                i += 1;
            } else if c == b'"' {
                in_string = false;
            }
        } else if c == b'"' {
            in_string = true;
            out.push('"');
        } else if c == b'/' && bytes.get(i + 1) == Some(&b'/') {
            while i < bytes.len() && bytes[i] != b'\n' {
                i += 1;
            }
            continue;
        } else if c == b'/' && bytes.get(i + 1) == Some(&b'*') {
            i += 2;
            while i + 1 < bytes.len() && !(bytes[i] == b'*' && bytes[i + 1] == b'/') {
                i += 1;
            }
            i += 2;
            continue;
        } else if c == b',' {
            // Drop a trailing comma before `}` or `]`.
            let rest = text[i + 1..].trim_start();
            if !(rest.starts_with('}') || rest.starts_with(']')) {
                out.push(',');
            }
        } else {
            out.push(c as char);
        }
        i += 1;
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn assembly_with_analyzers(name: &str, analyzers: &[&str]) -> ScriptAssembly {
        ScriptAssembly {
            name: name.into(),
            asmdef: None,
            predefined: None,
            sources: Vec::new(),
            defines: Vec::new(),
            references: Vec::new(),
            plugins: Vec::new(),
            analyzers: analyzers.iter().map(PathBuf::from).collect(),
            additional_files: Vec::new(),
            allow_unsafe: false,
            no_engine_references: false,
            editor_only: false,
            net_standard: false,
            root_namespace: String::new(),
            response_file: None,
        }
    }

    fn additional(path: &str) -> Source {
        Source {
            file: PathBuf::from("/project").join(path),
            path: path.into(),
        }
    }

    #[test]
    fn additional_files_go_to_the_assemblies_running_their_analyzer() {
        let mut assemblies = vec![
            assembly_with_analyzers("Uses", &["Packages/gen/Libraries/MyGenerator.dll"]),
            assembly_with_analyzers("Other", &["Packages/other/OtherGenerator.dll"]),
            assembly_with_analyzers("None", &[]),
        ];
        assign_additional_files(
            &mut assemblies,
            vec![
                additional("Packages/com.example/Data/Keys.MyGenerator.additionalfile"),
                additional("Assets/Gen/B.MyGenerator.additionalfile"),
                additional("Assets/Gen/A.MyGenerator.additionalfile"),
                // Named for no analyzer of the assembly, or for none at all.
                additional("Assets/Gen/C.Unknown.additionalfile"),
                additional("Assets/Gen/MyGenerator.additionalfile"),
            ],
        );
        fn paths(a: &ScriptAssembly) -> Vec<&str> {
            a.additional_files.iter().map(|f| f.path.as_str()).collect()
        }
        assert_eq!(
            paths(&assemblies[0]),
            [
                "Assets/Gen/A.MyGenerator.additionalfile",
                "Assets/Gen/B.MyGenerator.additionalfile",
                "Packages/com.example/Data/Keys.MyGenerator.additionalfile",
            ]
        );
        assert!(paths(&assemblies[1]).is_empty());
        assert!(paths(&assemblies[2]).is_empty());
    }

    #[test]
    fn additional_file_kind_by_extension() {
        assert_eq!(
            ScannedScriptKind::of("additionalfile"),
            Some(ScannedScriptKind::AdditionalFile)
        );
        assert!(ScannedScriptKind::AdditionalFile.has_virtual_path());
        assert!(!ScannedScriptKind::Asmdef.has_virtual_path());
        assert_eq!(ScannedScriptKind::of("txt"), None);
    }

    #[test]
    fn predefined_assignment() {
        assert_eq!(predefined_for("Assets/Scripts/A.cs"), Predefined::Main);
        assert_eq!(predefined_for("Assets/Plugins/A.cs"), Predefined::FirstPass);
        assert_eq!(
            predefined_for("Assets/Plugins/X/Editor/A.cs"),
            Predefined::EditorFirstPass
        );
        assert_eq!(
            predefined_for("Assets/Scripts/Editor/A.cs"),
            Predefined::Editor
        );
        assert_eq!(predefined_for("Assets/A.cs"), Predefined::Main);
    }

    #[test]
    fn constraints() {
        let defines = vec!["UNITY_EDITOR".to_string(), "A".to_string()];
        assert!(constraint_holds("UNITY_EDITOR", &defines));
        assert!(!constraint_holds("!A", &defines));
        assert!(constraint_holds("B || A", &defines));
        assert!(constraint_holds("!B", &defines));
    }

    #[test]
    fn lenient_json() {
        let v: AsmdefJson = parse_lenient_json(
            "{\n // c\n \"name\": \"X\", /* y */\n \"references\": [\"A\",],\n}",
        )
        .unwrap();
        assert_eq!(v.name, "X");
        assert_eq!(v.references, ["A"]);
        assert!(v.auto_referenced);
    }

    #[test]
    fn repeated_key_keeps_the_first() {
        let v: AsmdefJson =
            parse_lenient_json("{\"name\": \"X\", \"references\": [\"A\"], \"references\": []}")
                .unwrap();
        assert_eq!(v.references, ["A"]);
    }

    #[test]
    fn select_staged_plugins_prefers_higher_version_then_measured_guid_then_graph_choice() {
        use crate::{assembly_identity::AssemblyIdentity, plugins::plugin_from_meta};
        use unbound_compat::UnityVersion;

        let make_plugin = |path: &str, guid_hex: &str, ver: [u16; 4]| {
            let meta = unbound_yaml::parse_value(&format!(
                "fileFormatVersion: 2\nguid: {guid_hex}\nPluginImporter:\n  platformData:\n    Any:\n      enabled: 1\n"
            ))
            .unwrap();
            let mut plugin = plugin_from_meta(Path::new(path), path.to_string(), &meta);
            plugin.identity = Some(AssemblyIdentity {
                name: Path::new(path)
                    .file_stem()
                    .unwrap()
                    .to_string_lossy()
                    .into_owned(),
                version: ver,
            });
            plugin
        };

        // 1. Higher version wins regardless of discovery order.
        let low_ver = make_plugin(
            "Assets/Plugins/Ver.dll",
            "00000000000000000000000000000001",
            [1, 0, 0, 0],
        );
        let high_ver = make_plugin(
            "Packages/com.example/Ver.dll",
            "ffffffffffffffffffffffffffffffff",
            [2, 0, 0, 0],
        );

        // 2. Equal-version tie breaks by measured GUID order on 6000.0, keeping first-seen on an
        //    unmeasured release family.
        let higher_guid = make_plugin(
            "Assets/Plugins/Tied.dll",
            "7b07d1f0000000000000000000000000",
            [0, 0, 0, 0],
        );
        let lower_guid = make_plugin(
            "Library/PackageCache/com.example/Tied.dll",
            "700aed09000000000000000000000000",
            [0, 0, 0, 0],
        );

        // 3. When the compiled graph explicitly referenced a specific copy (e.g. via
        //    defineConstraints), staging preserves that exact copy.
        let graph_copy = make_plugin(
            "Assets/Plugins/Constrained.dll",
            "ffffffffffffffffffffffffffffffff",
            [1, 0, 0, 0],
        );
        let other_copy = make_plugin(
            "Packages/com.example/Constrained.dll",
            "00000000000000000000000000000001",
            [2, 0, 0, 0],
        );

        let graph = Graph {
            assemblies: vec![ScriptAssembly {
                name: "Game".into(),
                asmdef: None,
                predefined: Some(Predefined::Main),
                sources: Vec::new(),
                defines: Vec::new(),
                references: Vec::new(),
                plugins: vec![graph_copy.file.clone()],
                analyzers: Vec::new(),
                additional_files: Vec::new(),
                allow_unsafe: false,
                no_engine_references: false,
                editor_only: false,
                net_standard: false,
                root_namespace: String::new(),
                response_file: None,
            }],
            ..Graph::default()
        };

        let measured = Profile::for_version(UnityVersion::new(6000, 0, 71)).unwrap();
        let selected = select_staged_plugins(
            [
                &low_ver,
                &high_ver,
                &higher_guid,
                &lower_guid,
                &other_copy,
                &graph_copy,
            ],
            &graph,
            &measured,
        );
        let paths: Vec<&str> = selected.iter().map(|p| p.path.as_str()).collect();
        assert_eq!(
            paths,
            vec![
                "Packages/com.example/Ver.dll",
                "Library/PackageCache/com.example/Tied.dll",
                "Assets/Plugins/Constrained.dll",
            ]
        );

        let unmeasured = Profile::for_version(UnityVersion::new(6000, 3, 0)).unwrap();
        let selected_unmeasured =
            select_staged_plugins([&higher_guid, &lower_guid], &Graph::default(), &unmeasured);
        assert_eq!(selected_unmeasured.len(), 1);
        assert_eq!(selected_unmeasured[0].path, "Assets/Plugins/Tied.dll");
    }
}
