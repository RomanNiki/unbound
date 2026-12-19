//! `unbound doctor`: what in the project Unbound does not support. It lists the Unity classes
//! of the objects in the project's scenes, prefabs and YAML assets that the engine does not read
//! (each also warns when it loads), with the files that hold them.
#[path = "doctor_fields.rs"]
mod fields;
#[path = "doctor_lighting.rs"]
mod lighting;

use crate::ProjectArgs;
use anyhow::{Context, Result};
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::{
    collections::{BTreeMap, BTreeSet},
    time::Instant,
};
use unbound_project::Project;

const RENDERING_LIMITATIONS: &[&str] = &[
    "Editor asynchronous shader-compilation startup delays are not reproduced; the FlareLayer probe controls compilation synchronously.",
    "Game-view Gizmos.DrawGUITexture is not supported; Scene-view rendering is not available.",
];

const ASSET_WRITE_LIMITATIONS: &[&str] = &[
    "A prefab loaded when a prefab its nesting reaches (a variant of it, a prefab nesting it, through every file between them) is saved in the same session is not written again in that session, its own changes since included, and neither is a prefab holding instances of such a prefab whose refresh kept what the Editor's load from its file drops (objects or instances added and not saved, unsaved changes outside its instances): the Editor loads such prefabs again from their files, Unbound refreshes them in place (it warns at each refresh that keeps something and at each save it skips).",
];

const AUDIO_LIMITATIONS: &[&str] = &[
    "3D AudioDistortionFilter and AudioChorusFilter are measured only for the Unity 6000.0 release family (measured on 6000.0.71f1); other families reject these placements.",
    "AudioListener script/component interleaving is measured only for the Unity 6000.0 release family (measured on 6000.0.71f1); sharing the listener GameObject with an AudioSource is unsupported.",
    "Multichannel voice playback on the measured audio profile supports clips of up to eight channels; wider clips, streamed downloads and spatial voices in Prologic output are unsupported.",
];

/// The keys whose referenced object turns an ignored scene settings class into an unread one
/// (`ClassCoverage.s_IgnoredWithoutData` on the managed side).
const DATA_KEYS: &[&str] = &["m_OcclusionCullingData", "m_NavMeshData"];

/// Classes whose documents the managed side checks value by value (`ClassCoverage.Report`):
/// Sprite (213) layouts. Lighting Settings are checked together with scenes by the field audit.
const CHECKED_CLASSES: &[i32] = &[213, VISUAL_EFFECT_CLASS];

/// VisualEffect components: listed while the engine does not simulate their systems.
const VISUAL_EFFECT_CLASS: i32 = 2083052967;

/// The objects of one class in the project's files.
#[derive(Default)]
struct Found {
    type_name: String,
    objects: usize,
    files: BTreeSet<String>,
    keys: BTreeSet<String>,
    referenced: BTreeSet<String>,
    /// The documents of a [`CHECKED_CLASSES`] class, by file.
    documents: BTreeMap<String, String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct FoundRequest<'a> {
    class_id: i32,
    type_name: &'a str,
    keys: &'a BTreeSet<String>,
    referenced: &'a BTreeSet<String>,
    documents: &'a BTreeMap<String, String>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct Entry {
    class_id: i32,
    type_name: String,
    reading: String,
    detail: String,
    unity_name: Option<String>,
    #[serde(default)]
    inspect_fields: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Coverage {
    has_table: bool,
    classes: Vec<Entry>,
    unread_in_release: Vec<Entry>,
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct UnsupportedMessage {
    file: String,
    line: usize,
    #[serde(rename = "type")]
    type_name: String,
    message: String,
}

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase")]
struct MessageCoverage {
    messages: Vec<UnsupportedMessage>,
    failed_assemblies: Vec<String>,
    /// Legacy JSON field retained for report schema compatibility (SpeedTree 7 `.spm` assets are
    /// now imported, so this list is empty).
    #[serde(default)]
    unimported_speed_trees: Vec<String>,
}

fn message_coverage(
    project: &Project,
    args: &ProjectArgs,
    target: &str,
    runtime: &unbound_host::ManagedRuntime,
) -> Result<MessageCoverage> {
    let mode = crate::commands::mode(args);
    let graph = project.script_graph(mode, target)?;
    for warning in &graph.warnings {
        tracing::warn!("{warning}");
    }
    // Editor Play mode runs the editor assemblies too (AssetPostprocessors' messages included).
    let mut request = project.compile_request(
        &graph,
        mode,
        mode == unbound_compat::CompileMode::EditorPlayMode,
        unbound_project::CodeOptimization::at_startup(&[]),
    );
    request.path_map = unbound_runtime::view::compile_path_map(project);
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
    let _: serde_json::Value = runtime.call(
        "prepare-field-coverage",
        &json!({
            "compilation": request, "release": project.version.to_string(), "facadeDir": facades["outputDir"],
        }),
    )?;
    let mut coverage: MessageCoverage = runtime
        .call(
            "message-coverage",
            &json!({ "compilation": request, "assetFiles": [] }),
        )
        .context("checking the project's unsupported script messages")?;
    for message in &mut coverage.messages {
        if let Ok(relative) = std::path::Path::new(&message.file).strip_prefix(&project.root) {
            message.file = unbound_project::unity_path(relative);
        }
    }
    Ok(coverage)
}

fn message_line(message: &UnsupportedMessage) -> String {
    format!(
        "{}:{}: {}.{}",
        message.file, message.line, message.type_name, message.message
    )
}

/// Adds the non-stripped documents of one Unity YAML file to `found`: class id, the type name
/// (the document's single top-level key), its keys, and which of [`DATA_KEYS`] reference an
/// object. Not a full parse: document headers and the first indentation level only.
fn scan(text: &str, path: &str, found: &mut BTreeMap<i32, Found>) {
    let mut current: Option<i32> = None;
    let mut expect_name = false;
    let mut checked_doc: Option<String> = None;
    let flush_checked = |current: Option<i32>,
                         checked_doc: &mut Option<String>,
                         found: &mut BTreeMap<i32, Found>| {
        if let (Some(id), Some(buf)) = (current, checked_doc.take()) {
            found
                .entry(id)
                .or_default()
                .documents
                .entry(path.to_string())
                .or_default()
                .push_str(&buf);
        }
    };
    for line in text.lines() {
        if let Some(header) = line.strip_prefix("--- !u!") {
            flush_checked(current, &mut checked_doc, found);
            let mut parts = header.split_whitespace();
            let class_id = parts.next().and_then(|id| id.parse::<i32>().ok());
            let stripped = parts.any(|p| p == "stripped");
            current = class_id.filter(|_| !stripped);
            expect_name = current.is_some();
            if let Some(id) = current {
                let entry = found.entry(id).or_default();
                entry.objects += 1;
                if !entry.files.contains(path) {
                    entry.files.insert(path.to_string());
                }
                if CHECKED_CLASSES.contains(&id) {
                    let mut buf = String::with_capacity(header.len() + 64);
                    buf.push_str("--- !u!");
                    buf.push_str(header);
                    buf.push('\n');
                    checked_doc = Some(buf);
                }
            }
            continue;
        }
        let Some(id) = current else { continue };
        if let Some(buf) = &mut checked_doc {
            buf.push_str(line);
            buf.push('\n');
        }
        if expect_name {
            if let Some(name) = line.strip_suffix(':').filter(|n| !n.starts_with(' ')) {
                let entry = found.entry(id).or_default();
                if entry.type_name.is_empty() {
                    entry.type_name = name.to_string();
                }
                expect_name = false;
            }
            continue;
        }
        // `  m_Key: value`: a key of the object itself.
        let Some(rest) = line.strip_prefix("  ") else {
            continue;
        };
        if rest.starts_with([' ', '-']) {
            continue;
        }
        let Some((key, value)) = rest.split_once(':') else {
            continue;
        };
        let entry = found.entry(id).or_default();
        if !entry.keys.contains(key) {
            entry.keys.insert(key.to_string());
        }
        if DATA_KEYS.contains(&key) {
            let value = value.trim();
            let null = value.starts_with("{fileID: 0}") || value.starts_with("{fileID: 0,");
            if value.starts_with("{fileID:") && !null && !entry.referenced.contains(key) {
                entry.referenced.insert(key.to_string());
            }
        }
    }
    flush_checked(current, &mut checked_doc, found);
}

/// The same class inventory for binary documents after the shared serialized-file decoder.
fn scan_binary(documents: &[unbound_yaml::Document], path: &str, found: &mut BTreeMap<i32, Found>) {
    for doc in documents.iter().filter(|d| !d.stripped) {
        let entry = found.entry(doc.class_id).or_default();
        if entry.type_name.is_empty() {
            entry.type_name = doc.type_name.clone();
        }
        entry.objects += 1;
        if !entry.files.contains(path) {
            entry.files.insert(path.into());
        }
        if let unbound_yaml::Value::Map(map) = &doc.body {
            for (key, value) in map.iter() {
                if !entry.keys.contains(key) {
                    entry.keys.insert(key.into());
                }
                if DATA_KEYS.contains(&key)
                    && value.as_ref().is_some_and(|r| !r.is_null())
                    && !entry.referenced.contains(key)
                {
                    entry.referenced.insert(key.into());
                }
            }
        }
    }
}

fn merge_found(target: &mut BTreeMap<i32, Found>, chunk: BTreeMap<i32, Found>) {
    for (class_id, incoming) in chunk {
        let entry = target.entry(class_id).or_default();
        if entry.type_name.is_empty() && !incoming.type_name.is_empty() {
            entry.type_name = incoming.type_name;
        }
        entry.objects += incoming.objects;
        entry.files.extend(incoming.files);
        entry.keys.extend(incoming.keys);
        entry.referenced.extend(incoming.referenced);
        for (path, docs) in incoming.documents {
            entry.documents.entry(path).or_default().push_str(&docs);
        }
    }
}

/// `a, b, c +4`: the first files.
fn some_files(files: &BTreeSet<String>, shown: usize) -> String {
    let mut text = files
        .iter()
        .take(shown)
        .map(String::as_str)
        .collect::<Vec<_>>()
        .join(", ");
    if files.len() > shown {
        text.push_str(&format!(" +{}", files.len() - shown));
    }
    text
}

pub fn doctor(
    args: &ProjectArgs,
    all: bool,
    as_json: bool,
    check_unbound_ready: bool,
) -> Result<()> {
    let start = Instant::now();
    let project = Project::open_with_options(
        &args.project,
        &unbound_project::OpenOptions {
            allow_unreplaced_unity: true,
            ..Default::default()
        },
    )?;
    let unbound_readiness = (check_unbound_ready
        || project.package_policy.provider == unbound_project::PackageProvider::Unbound)
        .then(|| unbound_build::package_gate::audit_unbound_readiness(&project));
    let project_seconds = start.elapsed().as_secs_f64();
    let db = project.asset_db();
    let database_seconds = start.elapsed().as_secs_f64() - project_seconds;
    let non_folders: Vec<&unbound_project::assetdb::Asset> =
        db.iter().filter(|a| !a.is_folder).collect();
    let chunks: Vec<_> = non_folders
        .par_chunks(128)
        .enumerate()
        .map(|(chunk_idx, assets)| {
            let base = chunk_idx * 128;
            let mut local_found = BTreeMap::new();
            let mut local_files = 0usize;
            let mut local_serialized = Vec::new();
            let mut local_warnings = Vec::new();
            for (offset, asset) in assets.iter().enumerate() {
                // Unity serialized files only (YAML, binary serialized, UnityFS bundles);
                // imported source files are not objects here.
                let Some(classified) = fields::read_serialized_file(&asset.file) else {
                    continue;
                };
                local_serialized.push(base + offset);
                local_files += 1;
                match classified {
                    Ok((fields::SerializedKind::Yaml, bytes)) => {
                        let slice = bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes);
                        let text = String::from_utf8_lossy(slice);
                        scan(&text, &asset.path, &mut local_found);
                    }
                    Ok((kind, bytes)) => match fields::parse_non_yaml(kind, &bytes) {
                        Ok(documents) => scan_binary(&documents, &asset.path, &mut local_found),
                        Err(error) => local_warnings
                            .push(format!("serialized scan {}: {error:#}", asset.path)),
                    },
                    Err(error) => {
                        local_warnings.push(format!("serialized scan {}: {error:#}", asset.path))
                    }
                }
            }
            (local_found, local_files, local_serialized, local_warnings)
        })
        .collect();
    let mut found = BTreeMap::new();
    let mut files = 0usize;
    let mut serialized_assets = Vec::new();
    for (local_found, local_files, local_serialized, local_warnings) in chunks {
        for warning in local_warnings {
            tracing::warn!("{warning}");
        }
        merge_found(&mut found, local_found);
        files += local_files;
        serialized_assets.extend(local_serialized.into_iter().map(|i| non_folders[i]));
    }
    serialized_assets.sort_by(|a, b| a.path.cmp(&b.path));
    let play_mode_atlases = project
        .settings
        .play_mode_atlases(non_folders.iter().map(|asset| asset.path.as_str()));
    let inventory_seconds = start.elapsed().as_secs_f64();
    let message_start = Instant::now();
    let request: Vec<FoundRequest> = found
        .iter()
        .map(|(&class_id, f)| FoundRequest {
            class_id,
            type_name: &f.type_name,
            keys: &f.keys,
            referenced: &f.referenced,
            documents: &f.documents,
        })
        .collect();
    let release = project.version.to_string();
    let runtime = unbound_host::ManagedRuntime::start()?;
    let coverage: Coverage = runtime
        .call(
            "class-coverage",
            &json!({ "release": release, "classes": request }),
        )
        .context("classifying the project's classes")?;
    let target = args.resolved_target();
    let messages = message_coverage(&project, args, &target, &runtime)?;
    let message_seconds = message_start.elapsed().as_secs_f64();
    // Model files of formats Unbound does not import, with why; one whose .meta names a
    // ScriptedImporter or overrides its importer with one may be imported by a project's
    // importer and is left out.
    let unimported_models: Vec<(String, &str)> = non_folders
        .iter()
        .filter_map(|asset| {
            let reason = unbound_assets::model::unsupported_format(&asset.file)?;
            let scripted = unbound_assets::meta::scripted_importer_of(&asset.file).is_some()
                || unbound_assets::meta::importer_override_hash(&asset.file).is_some();
            (!scripted).then(|| (asset.path.clone(), reason))
        })
        .collect();
    let unimported_textures = collect_unimported_textures(&non_folders);
    let fields_start = Instant::now();
    let field_coverage = fields::report(
        &project,
        &db,
        &serialized_assets,
        &runtime,
        &coverage
            .classes
            .iter()
            .filter(|e| e.inspect_fields)
            .map(|e| e.class_id)
            .collect(),
    )?;
    let fields_seconds = fields_start.elapsed().as_secs_f64();
    let settings_start = Instant::now();
    let settings_coverage = fields::settings_report(&project, &db, &runtime, &target)?;
    let shaders_start = Instant::now();
    let (shader_device, shader_substitutions) = shader_substitutions(&project)?;
    let shaders_seconds = shaders_start.elapsed().as_secs_f64();
    if as_json {
        let classes: Vec<_> = coverage
            .classes
            .iter()
            .map(|e| {
                let f = &found[&e.class_id];
                json!({ "class": e, "objects": f.objects, "files": f.files })
            })
            .collect();
        let report = json!({
            "release": release,
            "target": target,
            "packageProvider": project.package_policy.provider.as_str(),
            "packageOverrides": project.package_policy.overrides,
            "unboundReadiness": unbound_readiness,
            "analysisSeconds": {"project": project_seconds, "database": database_seconds, "inventory": inventory_seconds, "messages": message_seconds, "serializedFields": fields_seconds, "settings": settings_start.elapsed().as_secs_f64() - shaders_seconds, "shaders": shaders_seconds, "total": start.elapsed().as_secs_f64()},
            "hasTable": coverage.has_table,
            "classes": classes,
            "realtimeGI": field_coverage.realtime_gi,
            "serializedFields": field_coverage,
            "importerFields": settings_coverage.importer_fields,
            "projectSettingsFields": settings_coverage.project_settings_fields,
            "unreadInRelease": coverage.unread_in_release,
            "renderingLimitations": RENDERING_LIMITATIONS,
            "shaderSubstitutions": {
                "device": shader_device.name(),
                "shaders": shader_substitutions
                    .iter()
                    .map(|(message, unmeasured)| json!({"message": message, "unmeasured": unmeasured}))
                    .collect::<Vec<_>>(),
            },
            "audioLimitations": AUDIO_LIMITATIONS,
            "assetWriteLimitations": ASSET_WRITE_LIMITATIONS,
            "playModeSpriteAtlases": play_mode_atlases.as_ref().map(|a| json!({"mode": a.mode, "atlases": a.paths})),
            "unsupportedMessages": messages.messages,
            "messageAnalysisFailedAssemblies": messages.failed_assemblies,
            "unimportedSpeedTrees": messages.unimported_speed_trees,
            "unimportedModels": unimported_models
                .iter()
                .map(|(path, reason)| json!({"path": path, "reason": reason}))
                .collect::<Vec<_>>(),
            "unimportedTextures": unimported_textures
                .iter()
                .map(|(path, reason)| json!({"path": path, "reason": reason}))
                .collect::<Vec<_>>(),
        });
        println!("{}", serde_json::to_string_pretty(&report)?);
        return Ok(());
    }

    let mut by_reading: BTreeMap<&str, Vec<&Entry>> = BTreeMap::new();
    for entry in &coverage.classes {
        by_reading.entry(&entry.reading).or_default().push(entry);
    }
    println!(
        "{} classes in {} serialized files of {} ({:.2?})",
        coverage.classes.len(),
        files,
        project.root.display(),
        start.elapsed()
    );
    println!("Package provider: {}", project.package_policy.provider);
    if !project.package_policy.overrides.is_empty() {
        println!(
            "Package overrides: {}",
            unbound_project::PackagePolicy::format_overrides_list(
                &project.package_policy.overrides
            )
        );
    }
    if let Some(readiness) = &unbound_readiness {
        println!(
            "\nUnbound package readiness ({} replaced, {} runtime missing, {} editor-only missing):",
            readiness.replaced.len(),
            readiness.missing_runtime.len(),
            readiness.missing_editor_only.len()
        );
        for rep in &readiness.replaced {
            println!(
                "  replaced: {} ({}) -> {} ({})",
                rep.unity_name, rep.requested_version, rep.unbound_name, rep.unbound_version
            );
        }
        if !readiness.missing_runtime.is_empty() {
            println!("  Runtime com.unity.* packages lacking com.unbound.* replacement:");
            for entry in &readiness.missing_runtime {
                println!(
                    "    - {} (requested {}, major.minor {}): {}",
                    entry.name, entry.requested_version, entry.requested_major_minor, entry.reason
                );
            }
        }
        if !readiness.missing_editor_only.is_empty() {
            println!("  Editor-only com.unity.* packages lacking com.unbound.* replacement:");
            for entry in &readiness.missing_editor_only {
                println!(
                    "    - {} (requested {}, major.minor {}): {}",
                    entry.name, entry.requested_version, entry.requested_major_minor, entry.reason
                );
            }
        }
    }
    let not_in_release = |e: &Entry| {
        if coverage.has_table && e.unity_name.is_none() {
            format!(" (not a class of Unity {release})")
        } else {
            String::new()
        }
    };
    for (reading, title) in [
        (
            "Unsupported",
            "with content Unbound rejects or does not draw",
        ),
        ("Unread", "not read: they load with default settings"),
        ("Unknown", "no engine class: their objects are skipped"),
        ("Ignored", "ignored on purpose"),
    ] {
        let Some(entries) = by_reading.get(reading) else {
            continue;
        };
        println!("\n{} classes {title}:", entries.len());
        for e in entries {
            let f = &found[&e.class_id];
            println!(
                "  {} (class {}){}: {}",
                e.type_name,
                e.class_id,
                not_in_release(e),
                e.detail
            );
            if reading != "Ignored" {
                println!(
                    "    {} objects in {} files: {}",
                    f.objects,
                    f.files.len(),
                    some_files(&f.files, 3)
                );
            }
        }
    }
    println!("\nAudio limitations:");
    for limitation in AUDIO_LIMITATIONS {
        println!("  {limitation}");
    }
    println!("\nAsset write limitations:");
    for limitation in ASSET_WRITE_LIMITATIONS {
        println!("  {limitation}");
    }
    field_coverage.print();
    settings_coverage.print();
    println!(
        "\n{} script messages Unbound does not deliver:",
        messages.messages.len()
    );
    for message in &messages.messages {
        println!("  {}", message_line(message));
    }
    if !messages.failed_assemblies.is_empty() {
        println!(
            "  incomplete analysis: assemblies failed to compile: {}",
            messages.failed_assemblies.join(", ")
        );
    }
    if !messages.unimported_speed_trees.is_empty() {
        println!(
            "\n{} SpeedTree 7 assets Unbound does not import: {}",
            messages.unimported_speed_trees.len(),
            some_files(
                &messages.unimported_speed_trees.iter().cloned().collect(),
                3
            )
        );
    }
    print_unimported_assets("model", &unimported_models);
    print_unimported_assets("texture", &unimported_textures);
    println!("\nRendering limitations:");
    for limitation in RENDERING_LIMITATIONS {
        println!("  {limitation}");
    }
    let unmeasured = shader_substitutions.iter().filter(|(_, u)| *u).count();
    println!(
        "\n{} SubShader substitutions (a shader under a render pipeline) against the Unity Editor on {shader_device}{}:",
        shader_substitutions.len(),
        if unmeasured > 0 {
            format!(", {unmeasured} of them not measured")
        } else {
            String::new()
        }
    );
    for (substitution, _) in &shader_substitutions {
        println!("  {substitution}");
    }
    if let Some(atlases) = &play_mode_atlases {
        println!("\nSprite atlases:\n  {}", atlases.doctor_message());
    }
    let read =
        by_reading.get("Read").map_or(0, Vec::len) + by_reading.get("Loader").map_or(0, Vec::len);
    println!("\n{read} classes read");
    if !coverage.has_table {
        println!("no class table for Unity {release} (tests/projects/classids records one)");
    } else if all {
        println!(
            "\n{} concrete runtime classes of Unity {release} without a reader of their serialized data (imported assets such as shaders and video clips are made by their importers instead):",
            coverage.unread_in_release.len()
        );
        for e in &coverage.unread_in_release {
            println!("  {} (class {}): {}", e.type_name, e.class_id, e.detail);
        }
    } else {
        println!(
            "{} concrete runtime classes of Unity {release} have no reader (--all lists them)",
            coverage.unread_in_release.len()
        );
    }
    Ok(())
}

fn print_unimported_assets(kind: &str, entries: &[(String, &str)]) {
    if entries.is_empty() {
        return;
    }
    println!("\n{} {kind} files Unbound does not import:", entries.len());
    let mut reasons: Vec<&str> = entries.iter().map(|(_, r)| *r).collect();
    reasons.sort();
    reasons.dedup();
    for reason in reasons {
        let files: BTreeSet<String> = entries
            .iter()
            .filter(|(_, r)| *r == reason)
            .map(|(path, _)| path.clone())
            .collect();
        println!("  {reason}: {}", some_files(&files, 3));
    }
}

/// Texture files (both `TextureImporter` and `IHVImageFormatImporter` sources) with invalid headers
/// or unpulled Git LFS pointers, excluding special default-imported folders (`StreamingAssets`,
/// `WebGLTemplates`, `WebPlayerTemplates`) and assets claimed by a ScriptedImporter or importer
/// override. Header inspection runs before `.meta` reads so valid textures incur zero `.meta` I/O.
fn collect_unimported_textures(
    assets: &[&unbound_project::assetdb::Asset],
) -> Vec<(String, &'static str)> {
    const REASON_LFS: &str = "Git LFS pointer (run `git lfs pull`)";
    const REASON_INVALID: &str = "unrecognized or empty image header";

    let mut found: Vec<(String, &'static str)> = assets
        .par_iter()
        .filter_map(|asset| {
            if unbound_project::assetdb::is_special_default_imported_folder(&asset.path) {
                return None;
            }
            let reason = if unbound_assets::AssetKind::from_path(&asset.file)
                == Some(unbound_assets::AssetKind::Texture)
            {
                match unbound_assets::texture::inspect_image_header(&asset.file) {
                    unbound_assets::texture::ImageHeaderKind::Valid => return None,
                    unbound_assets::texture::ImageHeaderKind::GitLfsPointer => REASON_LFS,
                    unbound_assets::texture::ImageHeaderKind::Invalid => REASON_INVALID,
                }
            } else if unbound_assets::texture::ihv::is_source(&asset.file) {
                if unbound_assets::texture::inspect_image_header(&asset.file)
                    == unbound_assets::texture::ImageHeaderKind::GitLfsPointer
                {
                    REASON_LFS
                } else if unbound_assets::texture::ihv::peek_shape(&asset.file).is_some() {
                    return None;
                } else {
                    REASON_INVALID
                }
            } else {
                return None;
            };
            let scripted = unbound_assets::meta::scripted_importer_of(&asset.file).is_some()
                || unbound_assets::meta::importer_override_hash(&asset.file).is_some();
            (!scripted).then(|| (asset.path.clone(), reason))
        })
        .collect();
    found.sort_by(|a, b| a.0.cmp(&b.0));
    found
}

/// The project's shaders (its Assets, packages and generated shaders) whose SubShader the
/// renderer substitutes ([`unbound_shaders::shaderlab::ShaderLab::substitution`]) on the graphics
/// device a run of the project starts (the OS's Editor's choice from the project's API list).
fn shader_substitutions(
    project: &Project,
) -> Result<(unbound_compat::GraphicsDevice, Vec<(String, bool)>)> {
    let device = unbound_compat::select_device(
        &project.settings.device_request(None),
        unbound_compat::HostOs::current(),
        |_| true,
    )
    .map_err(anyhow::Error::msg)?;
    let mut roots = vec![project.assets.clone()];
    roots.extend(project.packages.iter().map(|p| p.root.clone()));
    roots.push(unbound_runtime::shader_declarations::generated_shaders(
        &project.root,
    ));
    let index = unbound_shaders::shaderlab::ShaderIndex::scan_with(
        &roots,
        unbound_runtime::shader_declarations::selection_rules(
            unbound_compat::ShaderKeywordRules::for_release(project.version),
        ),
        Some(unbound_project::is_unbound_dir),
    );
    Ok((device, index.substitutions(device)))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn shared_runtime() -> &'static unbound_host::ManagedRuntime {
        static RUNTIME: std::sync::OnceLock<unbound_host::ManagedRuntime> =
            std::sync::OnceLock::new();
        RUNTIME.get_or_init(|| unbound_host::ManagedRuntime::start().unwrap())
    }

    #[test]
    fn q67_classification_and_real_reader_consumption() {
        let runtime = shared_runtime();
        let coverage: Coverage = runtime
            .call(
                "class-coverage",
                &json!({
                    "release": "6000.0.71f1", "classes": [
                        {"classId": 81, "typeName": "AudioListener", "keys": ["m_Enabled"]},
                        {"classId": 124, "typeName": "FlareLayer", "keys": ["m_Enabled"]},
                        {"classId": 92, "typeName": "GUILayer", "keys": ["m_Enabled"]},
                        {"classId": 181963792, "typeName": "Preset", "keys": ["m_Properties"]}
                    ]
                }),
            )
            .unwrap();
        let reading: Vec<_> = coverage
            .classes
            .iter()
            .map(|e| e.reading.as_str())
            .collect();
        assert_eq!(reading, ["Read", "Read", "Ignored", "Read"]);
        assert!(
            !coverage
                .unread_in_release
                .iter()
                .any(|e| matches!(e.class_id, 81 | 124 | 181963792))
        );
        assert!(
            coverage
                .classes
                .iter()
                .find(|entry| entry.class_id == 124)
                .unwrap()
                .detail
                .contains("requires Camera")
        );
        let dependencies: serde_json::Value = runtime.call("field-coverage", &json!([
            {"classId": 124, "fileId": 1, "typeName": "FlareLayer", "body": {"m_GameObject": {"fileID": "10"}, "m_Enabled": "1"}},
            {"classId": 124, "fileId": 2, "typeName": "FlareLayer", "body": {"m_GameObject": {"fileID": "20"}, "m_Enabled": "1"}},
            {"classId": 20, "fileId": 3, "typeName": "Camera", "body": {"m_GameObject": {"fileID": "20"}, "m_Enabled": "false"}},
            {"context": "projectSettings", "classId": 55, "fileId": 4, "typeName": "PhysicsManager", "body": {"m_Gravity": {"x": "0", "y": "-9.81", "z": "0", "ignored": "0"}, "ignored": "0"}},
            {"classId": 1, "fileId": 10, "typeName": "GameObject", "body": {}},
            {"classId": 1, "fileId": 20, "typeName": "GameObject", "body": {}},
            {"context": "projectSettings", "classId": 126, "fileId": 5, "typeName": "NavMeshProjectSettings", "body": {"areas": [{"name":"Walkable", "cost":"1", "unread":"0"}], "m_Settings":[{"agentRadius":"0.5", "unread":"0"}], "m_SettingNames":["Humanoid"], "unread":"0"}}
        ])).unwrap();
        assert!(
            dependencies[0]["dependency"]
                .as_str()
                .unwrap()
                .contains("Camera missing")
        );
        assert!(
            dependencies[1]["dependency"]
                .as_str()
                .unwrap()
                .contains("Camera disabled")
        );
        let settings_reads = dependencies[3]["consumed"].as_array().unwrap();
        assert!(settings_reads.contains(&json!("m_Gravity.y")));
        assert!(!settings_reads.contains(&json!("m_Gravity.ignored")));
        assert!(!settings_reads.contains(&json!("ignored")));
        let nav_reads = dependencies[6]["consumed"].as_array().unwrap();
        for path in [
            "areas[].name",
            "areas[].cost",
            "m_Settings[].agentRadius",
            "m_SettingNames[]",
        ] {
            assert!(nav_reads.contains(&json!(path)), "{dependencies}");
        }
        for path in ["unread", "areas[].unread", "m_Settings[].unread"] {
            assert!(!nav_reads.contains(&json!(path)), "{dependencies}");
        }
        let read: serde_json::Value = runtime
            .call(
                "field-coverage",
                &json!([{
                    "classId": 4, "fileId": 1, "typeName": "Transform", "body": {
                        "m_LocalPosition": {"x": "0", "y": "1", "z": "2", "extra": "3"},
                        "notRead": "0"
                    }
                }]),
            )
            .unwrap();
        assert!(read[0].get("error").is_none(), "{read}");
        let consumed = read[0]["consumed"].as_array().unwrap();
        assert!(consumed.contains(&json!("m_LocalPosition.x")));
        assert!(!consumed.contains(&json!("m_LocalPosition.extra")));
        assert!(!consumed.contains(&json!("notRead")));
    }

    #[test]
    fn message_report_preserves_file_type_and_message() {
        let coverage: MessageCoverage = serde_json::from_value(json!({
            "messages": [{"file": "Assets/IK.cs", "line": 17, "type": "Game.IK", "message": "OnStateIK"}],
            "failedAssemblies": ["Broken"]
        })).unwrap();
        assert_eq!(
            message_line(&coverage.messages[0]),
            "Assets/IK.cs:17: Game.IK.OnStateIK"
        );
        assert_eq!(coverage.failed_assemblies, ["Broken"]);
        assert!(coverage.unimported_speed_trees.is_empty());
        let value = serde_json::to_value(&coverage.messages[0]).unwrap();
        assert_eq!(value["type"], "Game.IK");
        assert_eq!(value["message"], "OnStateIK");
    }

    #[test]
    fn scans_classes_keys_and_baked_data() {
        let text = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!196 &4\nNavMeshSettings:\n  serializedVersion: 2\n  m_BuildSettings:\n    agentRadius: 0.5\n  m_NavMeshData: {fileID: 23800000, guid: 0123, type: 2}\n--- !u!29 &1\nOcclusionCullingSettings:\n  m_OcclusionCullingData: {fileID: 0}\n--- !u!84 &2 stripped\nRenderTexture:\n  m_Width: 4\n--- !u!84 &3\nRenderTexture:\n  m_Name: rt\n  m_Width: 4\n  - item\n";
        let mut found = BTreeMap::new();
        scan(text, "Assets/a.unity", &mut found);
        assert_eq!(found.len(), 3);
        let nav = &found[&196];
        assert_eq!(nav.type_name, "NavMeshSettings");
        assert!(nav.keys.contains("m_BuildSettings") && !nav.keys.contains("agentRadius"));
        assert!(nav.referenced.contains("m_NavMeshData"));
        assert!(found[&29].referenced.is_empty());
        let rt = &found[&84];
        assert_eq!((rt.objects, rt.type_name.as_str()), (1, "RenderTexture"));
        assert_eq!(rt.keys, BTreeSet::from(["m_Name".into(), "m_Width".into()]));
        assert_eq!(rt.files, BTreeSet::from(["Assets/a.unity".into()]));
    }

    #[test]
    fn keeps_only_non_stripped_checked_documents() {
        let first = "--- !u!213 &12\nSprite:\n  m_RD:\n    settingsRaw: 64\n";
        let second = "--- !u!213 &14\nSprite:\n  m_RD:\n    settingsRaw: 1\n";
        let text = format!(
            "%YAML 1.1\n{first}--- !u!28 &13\nTexture2D:\n  m_Width: 64\n{second}--- !u!213 &15 stripped\nSprite:\n  m_Name: ignored\n"
        );
        let mut found = BTreeMap::new();
        scan(&text, "Assets/sprites.asset", &mut found);
        assert_eq!(found[&213].objects, 2);
        assert_eq!(
            found[&213].documents["Assets/sprites.asset"],
            format!("{first}{second}")
        );
        let lighting = "--- !u!850595691 &4890085278179872738\nLightingSettings:\n  m_EnableRealtimeLightmaps: 1\n";
        let mut found = BTreeMap::new();
        scan(
            &format!("%YAML 1.1\n{lighting}--- !u!28 &13\nTexture2D:\n  m_Width: 64\n"),
            "Assets/a.lighting",
            &mut found,
        );
        assert!(found[&850595691].documents.is_empty());
        assert!(found[&850595691].keys.contains("m_EnableRealtimeLightmaps"));
        assert!(found[&28].documents.is_empty());
    }

    #[test]
    fn merge_found_preserves_first_type_name_and_accumulates_chunks() {
        let mut a = BTreeMap::new();
        scan(
            "%YAML 1.1\n--- !u!213 &1\nSprite:\n  m_Name: first\n--- !u!196 &2\nNavMeshSettings:\n  m_NavMeshData: {fileID: 0}\n",
            "Assets/a.asset",
            &mut a,
        );
        let mut b = BTreeMap::new();
        scan(
            "%YAML 1.1\n--- !u!213 &3\nSpriteAlt:\n  m_Rect: 1\n--- !u!196 &4\nNavMeshSettings:\n  m_NavMeshData: {fileID: 5, guid: 0123, type: 2}\n",
            "Assets/b.asset",
            &mut b,
        );
        merge_found(&mut a, b);
        let sprite = &a[&213];
        assert_eq!(sprite.type_name, "Sprite");
        assert_eq!(sprite.objects, 2);
        assert_eq!(
            sprite.files,
            BTreeSet::from(["Assets/a.asset".into(), "Assets/b.asset".into()])
        );
        assert_eq!(
            sprite.keys,
            BTreeSet::from(["m_Name".into(), "m_Rect".into()])
        );
        assert!(sprite.documents.contains_key("Assets/a.asset"));
        assert!(sprite.documents.contains_key("Assets/b.asset"));
        assert!(a[&196].referenced.contains("m_NavMeshData"));
    }

    #[test]
    fn worker_threads_prepare_signal_stack_before_managed_calls() {
        let runtime = shared_runtime();
        let handles: Vec<_> = (0..4)
            .map(|idx| {
                std::thread::spawn(move || {
                    #[cfg(unix)]
                    let before = unsafe {
                        let mut stack: libc::stack_t = std::mem::zeroed();
                        assert_eq!(libc::sigaltstack(std::ptr::null(), &mut stack), 0);
                        stack
                    };
                    let result: serde_json::Value = runtime
                        .call(
                            "field-coverage",
                            &json!([
                                {
                                    "classId": 4,
                                    "fileId": idx + 1,
                                    "typeName": "Transform",
                                    "body": {"m_LocalPosition": {"x": "0", "y": "1", "z": "2"}}
                                },
                                {
                                    "classId": 114,
                                    "fileId": idx + 101,
                                    "typeName": "MonoBehaviour",
                                    "body": {"m_Script": {"fileID": "0"}}
                                }
                            ]),
                        )
                        .unwrap();
                    assert!(result[0].get("error").is_none(), "{result}");
                    assert!(result[1]["error"].is_string(), "{result}");
                    #[cfg(unix)]
                    unsafe {
                        let mut after: libc::stack_t = std::mem::zeroed();
                        assert_eq!(libc::sigaltstack(std::ptr::null(), &mut after), 0);
                        assert!(
                            (after.ss_flags & libc::SS_DISABLE) != 0
                                || after.ss_sp != before.ss_sp
                                || after.ss_size != before.ss_size,
                            "worker thread kept Rust's initial sigaltstack"
                        );
                    }
                })
            })
            .collect();
        for handle in handles {
            handle.join().unwrap();
        }
    }

    #[test]
    fn collect_unimported_textures_flags_lfs_and_corrupt_and_skips_valid_or_scripted() {
        let root = std::env::temp_dir().join(format!("unbound-doctor-tex-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let assets = root.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let write_meta = |path: &std::path::Path, guid: &str, body: &str| {
            std::fs::write(
                format!("{}.meta", path.display()),
                format!("fileFormatVersion: 2\nguid: {guid}\n{body}"),
            )
            .unwrap();
        };

        let valid = assets.join("Valid.png");
        std::fs::write(&valid, b"\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR").unwrap();
        write_meta(
            &valid,
            "40000000000000000000000000000001",
            "TextureImporter:\n",
        );

        let lfs = assets.join("Pointer.png");
        std::fs::write(
            &lfs,
            b"version https://git-lfs.github.com/spec/v1\noid sha256:0000000000000000000000000000000000000000000000000000000000000000\nsize 123\n",
        )
        .unwrap();
        write_meta(
            &lfs,
            "40000000000000000000000000000002",
            "TextureImporter:\n",
        );

        let corrupt = assets.join("Corrupt.png");
        std::fs::write(&corrupt, b"NOTAPNG").unwrap();
        write_meta(
            &corrupt,
            "40000000000000000000000000000003",
            "TextureImporter:\n",
        );

        let scripted = assets.join("Scripted.png");
        std::fs::write(
            &scripted,
            b"version https://git-lfs.github.com/spec/v1\noid sha256:0000000000000000000000000000000000000000000000000000000000000000\nsize 123\n",
        )
        .unwrap();
        write_meta(
            &scripted,
            "40000000000000000000000000000004",
            "ScriptedImporter:\n  script: {fileID: 11500000, guid: 99999999999999999999999999999999, type: 3}\n",
        );

        // Control: files under StreamingAssets import as DefaultAsset and are never flagged.
        let streaming = assets.join("StreamingAssets");
        std::fs::create_dir_all(&streaming).unwrap();
        let streaming_png = streaming.join("Packed.png");
        std::fs::write(&streaming_png, b"CUSTOM_PACKED_DATA").unwrap();
        write_meta(
            &streaming_png,
            "40000000000000000000000000000005",
            "DefaultImporter:\n",
        );

        // IHV (.dds): valid DDS is omitted; LFS pointer and corrupt DDS are flagged.
        let valid_dds = assets.join("Valid.dds");
        let mut dds_header = [0u8; 128];
        dds_header[..4].copy_from_slice(b"DDS ");
        dds_header[80..84].copy_from_slice(&0x40u32.to_le_bytes()); // DDPF_RGB
        std::fs::write(&valid_dds, dds_header).unwrap();
        write_meta(
            &valid_dds,
            "40000000000000000000000000000006",
            "IHVImageFormatImporter:\n",
        );

        let lfs_dds = assets.join("Pointer.dds");
        std::fs::write(
            &lfs_dds,
            b"version https://git-lfs.github.com/spec/v1\noid sha256:0000000000000000000000000000000000000000000000000000000000000000\nsize 456\n",
        )
        .unwrap();
        write_meta(
            &lfs_dds,
            "40000000000000000000000000000007",
            "IHVImageFormatImporter:\n",
        );

        let corrupt_dds = assets.join("Corrupt.dds");
        std::fs::write(&corrupt_dds, b"NOTADDS").unwrap();
        write_meta(
            &corrupt_dds,
            "40000000000000000000000000000008",
            "IHVImageFormatImporter:\n",
        );

        let db = unbound_project::AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let non_folders: Vec<&unbound_project::assetdb::Asset> =
            db.iter().filter(|a| !a.is_folder).collect();
        let reported = collect_unimported_textures(&non_folders);
        assert_eq!(
            reported,
            vec![
                (
                    "Assets/Corrupt.dds".to_string(),
                    "unrecognized or empty image header"
                ),
                (
                    "Assets/Corrupt.png".to_string(),
                    "unrecognized or empty image header"
                ),
                (
                    "Assets/Pointer.dds".to_string(),
                    "Git LFS pointer (run `git lfs pull`)"
                ),
                (
                    "Assets/Pointer.png".to_string(),
                    "Git LFS pointer (run `git lfs pull`)"
                ),
            ]
        );

        let _ = std::fs::remove_dir_all(&root);
    }
}
