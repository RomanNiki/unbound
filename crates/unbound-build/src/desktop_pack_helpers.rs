//! Helper routines for desktop standalone asset packing:
//! - Extracting the minimal UI Toolkit default theme (`unity-theme://default`) subset from
//!   `unity editor resources` so standalone players need no installed Unity Editor.
//! - Scanning `.tss`, `.uss`, and `.uxml` text assets for `@import`, `url(...)`, and `src="..."`
//!   references not visible to YAML GUID discovery.
//! - Reloading `PlayerSettings.preloadedAssets` after `IPreprocessBuildWithReport` callbacks and
//!   staging newly registered assets (e.g. `LocalizationSettings`) + their transitive references.
//! - Merging post-preprocess `preloadedAssets` and fallback `RenderPipelineGlobalSettings` into
//!   the binary `UBC1` desktop boot configuration.

use crate::asset_discovery::DiscoveredAssets;
use crate::build_desktop::{
    DesktopPackResult, is_desktop_shader_source, scan_yaml_guid_references,
    stage_desktop_asset_entry,
};
use anyhow::{Context, Result};
use serde::Deserialize;
use std::collections::{BTreeSet, HashMap, VecDeque};
use std::fs;
use std::path::{Path, PathBuf};
use unbound_project::settings::Settings as ProjectSettings;
use unbound_project::{AssetDb, Project};
use unbound_runtime::standalone_pack::{DesktopBootConfig, DesktopPackedAsset};
use unbound_yaml::Guid;

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct BakedSicoAsset {
    #[serde(default)]
    pub(crate) guid: String,
    #[serde(default)]
    pub(crate) sico_path: String,
    #[serde(default)]
    pub(crate) hierarchy_path: String,
    #[serde(default)]
    pub(crate) main_file_id: i64,
    #[serde(default)]
    pub(crate) external_guids: Vec<String>,
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct SynthesizedRpGlobal {
    #[serde(default)]
    pub(crate) pipeline_type: String,
    #[serde(default)]
    pub(crate) guid: String,
    #[serde(default)]
    pub(crate) file_id: i64,
    #[serde(default)]
    pub(crate) output_path: String,
}

/// Returns all custom `RenderPipelineAsset` GUIDs configured in `GraphicsSettings.asset`
/// (`m_CustomRenderPipeline`) and `QualitySettings.asset` (`m_QualitySettings[*].customRenderPipeline`).
pub(crate) fn collect_custom_render_pipeline_guids(project: &Project) -> Vec<String> {
    let mut out = BTreeSet::new();
    let extract = |node: Option<&unbound_yaml::Value>| -> Option<String> {
        node.and_then(|v| v.get("guid"))
            .and_then(unbound_yaml::Value::as_str)
            .map(|s| s.trim().to_ascii_lowercase())
            .filter(|g| g.len() == 32 && g.bytes().all(|b| b.is_ascii_hexdigit()))
    };

    let graphics_path = project.root.join("ProjectSettings/GraphicsSettings.asset");
    if let Ok(docs) = unbound_scene::read_documents(&graphics_path) {
        for doc in &docs {
            if let Some(g) = extract(doc.body.get("m_CustomRenderPipeline")) {
                out.insert(g);
            }
        }
    }
    let quality_path = project.root.join("ProjectSettings/QualitySettings.asset");
    if let Ok(docs) = unbound_scene::read_documents(&quality_path) {
        for doc in &docs {
            if let Some(levels) = doc
                .body
                .get("m_QualitySettings")
                .and_then(unbound_yaml::Value::as_seq)
            {
                for level in levels {
                    if let Some(g) = extract(level.get("customRenderPipeline")) {
                        out.insert(g);
                    }
                }
            }
        }
    }
    out.into_iter().collect()
}

/// Returns true when `GraphicsSettings.asset` or any quality level in `QualitySettings.asset`
/// references a custom `RenderPipelineAsset` (URP/HDRP/custom SRP).
pub(crate) fn project_uses_custom_render_pipeline(project: &Project) -> bool {
    !collect_custom_render_pipeline_guids(project).is_empty()
}

/// Stages a set of seed GUIDs (and any GUIDs transitively referenced inside their YAML/prefab
/// documents) into `pack_result.assets` and `extra_shader_files`. Returns the number of newly
/// staged assets.
pub(crate) fn stage_transitive_guids(
    project: &Project,
    asset_db: &AssetDb,
    discovered: &DiscoveredAssets,
    data_dir: &Path,
    seed_guids: impl IntoIterator<Item = String>,
    pack_result: &mut DesktopPackResult,
    extra_shader_files: &mut Vec<PathBuf>,
) -> Result<usize> {
    let mut seen_guids: BTreeSet<String> = pack_result
        .assets
        .iter()
        .map(|a| a.guid.to_ascii_lowercase())
        .collect();
    let standalone_lighting = project.settings.lighting_encodings("Standalone");
    let mut queue: VecDeque<String> = seed_guids
        .into_iter()
        .map(|g| g.to_ascii_lowercase())
        .collect();
    let mut staged = 0usize;

    while let Some(guid_str) = queue.pop_front() {
        if seen_guids.contains(&guid_str) {
            continue;
        }
        let Some(parsed) = Guid::parse(&guid_str) else {
            continue;
        };
        let Some(disk_path) = discovered
            .guid_to_path
            .get(&parsed)
            .or_else(|| asset_db.by_guid(parsed).map(|a| &a.file))
        else {
            continue;
        };
        if stage_desktop_asset_entry(
            project,
            discovered,
            disk_path,
            data_dir,
            standalone_lighting,
            &mut seen_guids,
            pack_result,
        )? {
            staged += 1;
            if is_desktop_shader_source(disk_path)
                && !extra_shader_files.iter().any(|p| p == disk_path)
            {
                extra_shader_files.push(disk_path.to_path_buf());
            }
            if let Some(last) = pack_result.assets.last()
                && matches!(last.kind.as_str(), "yaml" | "prefab")
                && !last.pack_path.is_empty()
                && let Ok(yaml) = fs::read_to_string(data_dir.join(&last.pack_path))
            {
                for ref_guid in scan_yaml_guid_references(&yaml) {
                    if !seen_guids.contains(&ref_guid) {
                        queue.push_back(ref_guid);
                    }
                }
            }
        }
    }
    Ok(staged)
}

/// Registers synthesized fallback `RenderPipelineGlobalSettings` YAML assets written by
/// `bake-rp-global-settings` into `pack_result.assets`, stages all their transitive YAML GUID
/// references (shaders, textures, resources), and returns `(pipeline_type, guid, file_id)` pairs
/// for injection into `boot.ubc`.
pub(crate) fn stage_synthesized_rp_globals(
    project: &Project,
    asset_db: &AssetDb,
    discovered: &DiscoveredAssets,
    data_dir: &Path,
    synthesized: &[SynthesizedRpGlobal],
    pack_result: &mut DesktopPackResult,
    extra_shader_files: &mut Vec<PathBuf>,
) -> Result<Vec<(String, String, i64)>> {
    let mut overrides = Vec::new();
    let mut ref_guids = Vec::new();

    for item in synthesized {
        let lower_guid = item.guid.trim().to_ascii_lowercase();
        if lower_guid.len() != 32 || item.pipeline_type.trim().is_empty() {
            continue;
        }
        let disk_path = PathBuf::from(&item.output_path);
        if !disk_path.is_file() {
            continue;
        }
        let rel_pack = disk_path
            .strip_prefix(data_dir)
            .ok()
            .map(|p| p.to_string_lossy().replace('\\', "/"))
            .unwrap_or_else(|| {
                format!("assets/UnboundGenerated/RPGlobalSettings/{lower_guid}.asset")
            });
        let target_path = data_dir.join(&rel_pack);
        if target_path != disk_path {
            if let Some(parent) = target_path.parent() {
                fs::create_dir_all(parent)?;
            }
            fs::copy(&disk_path, &target_path)?;
        }
        if let Ok(yaml) = fs::read_to_string(&target_path) {
            ref_guids.extend(scan_yaml_guid_references(&yaml));
        }
        if !pack_result
            .assets
            .iter()
            .any(|a| a.guid.eq_ignore_ascii_case(&lower_guid))
        {
            let short_name = item.pipeline_type.rsplit('.').next().unwrap_or(&lower_guid);
            let file_id = if item.file_id != 0 {
                item.file_id
            } else {
                11400000
            };
            pack_result.assets.push(DesktopPackedAsset {
                guid: lower_guid.clone(),
                unity_path: format!("Assets/UnboundGenerated/RPGlobalSettings/{short_name}.asset"),
                pack_path: rel_pack,
                kind: "yaml".to_string(),
                main_file_id: file_id,
                main_name: None,
                shader_name: None,
                texture: None,
            });
        }
        overrides.push((
            item.pipeline_type.clone(),
            lower_guid,
            if item.file_id != 0 {
                item.file_id
            } else {
                11400000
            },
        ));
    }

    let extra_staged = stage_transitive_guids(
        project,
        asset_db,
        discovered,
        data_dir,
        ref_guids,
        pack_result,
        extra_shader_files,
    )?;
    if !overrides.is_empty() || extra_staged > 0 {
        pack_result
            .assets
            .sort_by(|a, b| a.unity_path.cmp(&b.unity_path));
        println!(
            "Synthesized {} fallback RenderPipelineGlobalSettings asset(s) (+{} resource(s)) for desktop player",
            overrides.len(),
            extra_staged
        );
    }
    Ok(overrides)
}

/// Reconciles `.shadergraph` asset entries and `shader_guids` against the real content-hashed
/// shader names precompiled into `shaders.ushader` (e.g. `"Universal Render Pipeline/Nature/SpeedTree9_URP#f5b301367069f906"`),
/// removing any unhashed placeholder stub header that would shadow the compiled shader at runtime.
pub(crate) fn reconcile_shadergraph_entries(pack_result: &mut DesktopPackResult) {
    let compiled_keys: Vec<String> = pack_result.shader_headers.keys().cloned().collect();
    let mut base_to_hashed: HashMap<String, String> = HashMap::new();
    for key in &compiled_keys {
        if let Some((base, hash)) = key.rsplit_once('#')
            && hash.len() == 16
            && hash.bytes().all(|b| b.is_ascii_hexdigit())
        {
            base_to_hashed
                .entry(base.to_string())
                .or_insert_with(|| key.clone());
        }
    }
    if base_to_hashed.is_empty() {
        return;
    }

    let mut stubs_to_remove: Vec<String> = Vec::new();
    for entry in pack_result.assets.iter_mut() {
        if !entry
            .unity_path
            .to_ascii_lowercase()
            .ends_with(".shadergraph")
        {
            continue;
        }
        let Some(current_name) = entry.shader_name.as_deref() else {
            continue;
        };
        if let Some(compiled_name) = base_to_hashed.get(current_name) {
            let old = current_name.to_string();
            entry.shader_name = Some(compiled_name.clone());
            entry.main_name = Some(compiled_name.clone());
            pack_result
                .shader_guids
                .insert(entry.guid.to_ascii_lowercase(), compiled_name.clone());
            stubs_to_remove.push(old);
        }
    }
    for stub in stubs_to_remove {
        pack_result.shader_headers.remove(&stub);
    }
}

/// Applies baked `SICO`/`SICZ` ScriptedImporter results onto `pack_result.assets`, stages any
/// newly referenced external GUIDs, and returns a map of `Guid -> hierarchy_yaml_path` for
/// Prefab Variant flattening in `bake_desktop_yaml_documents`.
pub(crate) fn apply_baked_sico_assets(
    project: &Project,
    asset_db: &AssetDb,
    discovered: &DiscoveredAssets,
    data_dir: &Path,
    baked_sico: &[BakedSicoAsset],
    pack_result: &mut DesktopPackResult,
    extra_shader_files: &mut Vec<PathBuf>,
) -> Result<HashMap<Guid, PathBuf>> {
    let mut hierarchy_overrides = HashMap::new();
    let mut external_seeds = Vec::new();
    let mut applied = 0usize;

    let by_guid: HashMap<String, &BakedSicoAsset> = baked_sico
        .iter()
        .map(|b| (b.guid.trim().to_ascii_lowercase(), b))
        .collect();

    for entry in pack_result.assets.iter_mut() {
        let lower = entry.guid.to_ascii_lowercase();
        let Some(sico) = by_guid.get(&lower) else {
            continue;
        };
        let sico_disk = PathBuf::from(&sico.sico_path);
        if !sico_disk.is_file() {
            continue;
        }
        let Ok(rel) = sico_disk.strip_prefix(data_dir) else {
            continue;
        };
        let new_pack = rel.to_string_lossy().replace('\\', "/");
        let old_pack = entry.pack_path.clone();
        if !old_pack.is_empty() && old_pack != new_pack {
            let _ = fs::remove_file(data_dir.join(&old_pack));
        }
        entry.pack_path = new_pack;
        entry.kind = "sico".to_string();
        entry.main_file_id = sico.main_file_id;
        applied += 1;

        if !sico.hierarchy_path.is_empty()
            && let Some(parsed) = Guid::parse(&lower)
        {
            let hpath = PathBuf::from(&sico.hierarchy_path);
            if hpath.is_file() {
                hierarchy_overrides.insert(parsed, hpath);
            }
        }
        for ext in &sico.external_guids {
            external_seeds.push(ext.clone());
        }
    }

    let extra_staged = stage_transitive_guids(
        project,
        asset_db,
        discovered,
        data_dir,
        external_seeds,
        pack_result,
        extra_shader_files,
    )?;
    if extra_staged > 0 {
        pack_result
            .assets
            .sort_by(|a, b| a.unity_path.cmp(&b.unity_path));
    }
    if applied > 0 {
        println!(
            "Baked {applied} binary SICO ScriptedImporter asset(s) ({} prefab hierarchy override(s), +{extra_staged} external ref(s))",
            hierarchy_overrides.len()
        );
    }
    Ok(hierarchy_overrides)
}

const DEFAULT_UI_THEME_PATH: &str = "StyleSheets/Generated/Default.tss.asset";

/// Stages the baked UI Toolkit default theme (`Resources/ui_default_theme.bin`) whenever the
/// standalone pack contains UI Toolkit assets (`.tss`, `.uss`, `.uxml`, or `PanelSettings`).
pub(crate) fn stage_ui_default_theme(
    project: &Project,
    assets: &[DesktopPackedAsset],
    data_dir: &Path,
) -> Result<bool> {
    let uses_uitk = assets.iter().any(|a| {
        let lower = a.unity_path.to_ascii_lowercase();
        lower.ends_with(".tss")
            || lower.ends_with(".uss")
            || lower.ends_with(".uxml")
            || lower.contains("panelsettings")
    });
    if !uses_uitk {
        return Ok(false);
    }
    let editor_res = project
        .install
        .data
        .join("Resources/unity editor resources");
    if !editor_res.is_file() {
        tracing::warn!(
            "skipping baked UI Toolkit default theme: {} not found",
            editor_res.display()
        );
        return Ok(false);
    }
    let bytes = unbound_runtime::editor_resources::export_baked_subset(
        &project.install.data,
        &[DEFAULT_UI_THEME_PATH],
    )
    .context("exporting baked UI Toolkit default theme subset")?;
    let dest = data_dir.join(unbound_runtime::editor_resources::BAKED_UI_THEME_REL_PATH);
    if let Some(parent) = dest.parent() {
        fs::create_dir_all(parent)?;
    }
    fs::write(&dest, &bytes).with_context(|| format!("writing {}", dest.display()))?;
    println!(
        "Baked UI Toolkit default theme subset ({:.1} KB)",
        bytes.len() as f64 / 1024.0
    );
    Ok(true)
}

/// Scans all staged `.tss`, `.uss`, and `.uxml` assets for `@import`, `url(...)`, and `src="..."`
/// references, resolves them against the project's `AssetDb`, and stages them (transitively,
/// including any YAML GUID references) before `.udoc` / `.utex` baking.
pub(crate) fn stage_ui_toolkit_text_references(
    project: &Project,
    asset_db: &AssetDb,
    discovered: &DiscoveredAssets,
    data_dir: &Path,
    pack_result: &mut DesktopPackResult,
    extra_shader_files: &mut Vec<PathBuf>,
) -> Result<usize> {
    let mut unity_path_to_file: HashMap<String, PathBuf> = HashMap::new();
    for (disk_path, unity_path) in &discovered.path_to_unity {
        unity_path_to_file.insert(unity_path.to_ascii_lowercase(), disk_path.clone());
    }
    for asset in asset_db.iter() {
        unity_path_to_file
            .entry(asset.path.replace('\\', "/").to_ascii_lowercase())
            .or_insert_with(|| asset.file.clone());
    }

    let mut seen_guids: BTreeSet<String> = pack_result
        .assets
        .iter()
        .map(|a| a.guid.to_ascii_lowercase())
        .collect();
    let standalone_lighting = project.settings.lighting_encodings("Standalone");

    let mut ui_queue: VecDeque<(String, PathBuf)> = VecDeque::new();
    let mut yaml_queue: VecDeque<PathBuf> = VecDeque::new();
    for a in &pack_result.assets {
        if is_ui_toolkit_text_path(&a.unity_path) && !a.pack_path.is_empty() {
            ui_queue.push_back((a.unity_path.clone(), data_dir.join(&a.pack_path)));
        }
    }

    let mut staged_count = 0usize;
    let enqueue_staged = |disk_path: &Path,
                          pack_result: &mut DesktopPackResult,
                          seen_guids: &mut BTreeSet<String>,
                          ui_queue: &mut VecDeque<(String, PathBuf)>,
                          yaml_queue: &mut VecDeque<PathBuf>,
                          extra_shader_files: &mut Vec<PathBuf>,
                          staged_count: &mut usize|
     -> Result<()> {
        if stage_desktop_asset_entry(
            project,
            discovered,
            disk_path,
            data_dir,
            standalone_lighting,
            seen_guids,
            pack_result,
        )? {
            *staged_count += 1;
            if is_desktop_shader_source(disk_path)
                && !extra_shader_files.iter().any(|p| p == disk_path)
            {
                extra_shader_files.push(disk_path.to_path_buf());
            }
            if let Some(last) = pack_result.assets.last() {
                if is_ui_toolkit_text_path(&last.unity_path) && !last.pack_path.is_empty() {
                    ui_queue.push_back((last.unity_path.clone(), data_dir.join(&last.pack_path)));
                } else if matches!(last.kind.as_str(), "yaml" | "prefab")
                    && !last.pack_path.is_empty()
                {
                    yaml_queue.push_back(data_dir.join(&last.pack_path));
                }
            }
        }
        Ok(())
    };

    while !ui_queue.is_empty() || !yaml_queue.is_empty() {
        while let Some((unity_path, file_path)) = ui_queue.pop_front() {
            let Ok(text) = fs::read_to_string(&file_path) else {
                continue;
            };
            for target in scan_ui_toolkit_text_references(&text, &unity_path) {
                if let Some(guid) = target.guid {
                    if !seen_guids.contains(&guid)
                        && let Some(parsed) = Guid::parse(&guid)
                        && let Some(disk_path) = discovered
                            .guid_to_path
                            .get(&parsed)
                            .or_else(|| asset_db.by_guid(parsed).map(|a| &a.file))
                    {
                        enqueue_staged(
                            disk_path,
                            pack_result,
                            &mut seen_guids,
                            &mut ui_queue,
                            &mut yaml_queue,
                            extra_shader_files,
                            &mut staged_count,
                        )?;
                        continue;
                    }
                }
                if let Some(ref resolved_path) = target.unity_path {
                    let key = resolved_path.to_ascii_lowercase();
                    if let Some(disk_path) = unity_path_to_file.get(&key) {
                        enqueue_staged(
                            disk_path,
                            pack_result,
                            &mut seen_guids,
                            &mut ui_queue,
                            &mut yaml_queue,
                            extra_shader_files,
                            &mut staged_count,
                        )?;
                    }
                }
            }
        }

        while let Some(yaml_file) = yaml_queue.pop_front() {
            let Ok(text) = fs::read_to_string(&yaml_file) else {
                continue;
            };
            for ref_guid in scan_yaml_guid_references(&text) {
                if seen_guids.contains(&ref_guid) {
                    continue;
                }
                let Some(parsed) = Guid::parse(&ref_guid) else {
                    continue;
                };
                let Some(disk_path) = discovered
                    .guid_to_path
                    .get(&parsed)
                    .or_else(|| asset_db.by_guid(parsed).map(|a| &a.file))
                else {
                    continue;
                };
                enqueue_staged(
                    disk_path,
                    pack_result,
                    &mut seen_guids,
                    &mut ui_queue,
                    &mut yaml_queue,
                    extra_shader_files,
                    &mut staged_count,
                )?;
            }
        }
    }

    if staged_count > 0 {
        pack_result
            .assets
            .sort_by(|a, b| a.unity_path.cmp(&b.unity_path));
        println!("Staged {staged_count} additional UI Toolkit text-referenced asset(s)");
    }
    Ok(staged_count)
}

/// Re-reads `ProjectSettings/ProjectSettings.asset` after `IPreprocessBuildWithReport` callbacks
/// and unions it with any in-memory `PlayerSettings.GetPreloadedAssets()` snapshot captured
/// immediately after preprocess callbacks (e.g. `LocalizationBuildPlayer` registering
/// `LocalizationSettings` without flushing `ProjectSettings.asset` to disk), stages any newly
/// registered preloaded assets + their transitive YAML GUID dependencies, and returns the updated
/// `(guid, file_id)` list for `boot.ubc`.
pub(crate) fn stage_post_preprocess_preloaded_assets(
    project: &Project,
    asset_db: &AssetDb,
    discovered: &DiscoveredAssets,
    data_dir: &Path,
    callback_preloaded: &[(String, i64)],
    pack_result: &mut DesktopPackResult,
    extra_shader_files: &mut Vec<PathBuf>,
) -> Result<Vec<(String, i64)>> {
    let mut preloaded: Vec<(String, i64)> = Vec::new();
    let mut seen_pairs: BTreeSet<(String, i64)> = BTreeSet::new();
    for (g, fid) in callback_preloaded {
        let lower = g.trim().to_ascii_lowercase();
        if lower.len() == 32 && *fid != 0 && seen_pairs.insert((lower.clone(), *fid)) {
            preloaded.push((lower, *fid));
        }
    }
    if let Ok(fresh) = ProjectSettings::read(&project.root) {
        for (g, fid) in &fresh.preloaded_assets {
            let key = (g.to_string().to_ascii_lowercase(), *fid);
            if seen_pairs.insert(key.clone()) {
                preloaded.push(key);
            }
        }
    }
    if preloaded.is_empty() {
        return Ok(preloaded);
    }

    let staged = stage_transitive_guids(
        project,
        asset_db,
        discovered,
        data_dir,
        preloaded.iter().map(|(g, _)| g.clone()),
        pack_result,
        extra_shader_files,
    )?;

    if staged > 0 {
        pack_result
            .assets
            .sort_by(|a, b| a.unity_path.cmp(&b.unity_path));
        println!("Staged {staged} additional asset(s) from post-preprocess preloadedAssets");
    }
    Ok(preloaded)
}

/// Applies post-preprocess `preloadedAssets` and any synthesized fallback
/// `RenderPipelineGlobalSettings` entries onto the binary `DesktopBootConfig`.
pub(crate) fn apply_post_preprocess_boot_overrides(
    post_preprocess_preloaded: &[(String, i64)],
    synthesized_rp_globals: &[(String, String, i64)],
    boot_cfg: &mut DesktopBootConfig,
) -> Result<()> {
    if !post_preprocess_preloaded.is_empty() {
        let mut seen: BTreeSet<(String, i64)> = boot_cfg
            .preloaded_assets
            .iter()
            .map(|(g, f)| (g.to_ascii_lowercase(), *f))
            .collect();
        for (g, f) in post_preprocess_preloaded {
            let lower = g.to_ascii_lowercase();
            if seen.insert((lower.clone(), *f)) {
                boot_cfg.preloaded_assets.push((lower, *f));
            }
        }
    }

    if !synthesized_rp_globals.is_empty() {
        let mut rp_val: serde_json::Value = serde_json::from_str(&boot_cfg.render_pipeline_json)
            .unwrap_or_else(|_| serde_json::json!({}));
        if let Some(obj) = rp_val.as_object_mut() {
            let globals = obj
                .entry("globalSettings")
                .or_insert_with(|| serde_json::json!({}));
            if let Some(map) = globals.as_object_mut() {
                for (rp_type, guid, file_id) in synthesized_rp_globals {
                    if map.get(rp_type).is_none_or(serde_json::Value::is_null) {
                        map.insert(
                            rp_type.clone(),
                            serde_json::json!({ "guid": guid, "fileId": file_id }),
                        );
                    }
                }
            }
        }
        boot_cfg.render_pipeline_json = rp_val.to_string();
    }
    Ok(())
}

fn is_ui_toolkit_text_path(unity_path: &str) -> bool {
    let lower = unity_path.to_ascii_lowercase();
    lower.ends_with(".tss") || lower.ends_with(".uss") || lower.ends_with(".uxml")
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct UiTextRef {
    pub(crate) unity_path: Option<String>,
    pub(crate) guid: Option<String>,
}

/// Extracts asset references from a `.tss`, `.uss`, or `.uxml` text file (`@import`, `url(...)`,
/// and `src="..."`), resolving relative paths against `source_unity_path`.
pub(crate) fn scan_ui_toolkit_text_references(
    text: &str,
    source_unity_path: &str,
) -> Vec<UiTextRef> {
    let mut raw_refs: Vec<String> = Vec::new();
    let bytes = text.as_bytes();
    let mut i = 0usize;

    while i < bytes.len() {
        // Skip CSS block comments /* ... */
        if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'*' {
            i += 2;
            while i + 1 < bytes.len() && !(bytes[i] == b'*' && bytes[i + 1] == b'/') {
                i += 1;
            }
            i = (i + 2).min(bytes.len());
            continue;
        }
        // `url(...)` (case-insensitive)
        if i + 4 <= bytes.len()
            && bytes[i..i + 4].eq_ignore_ascii_case(b"url(")
            && (i == 0 || !bytes[i - 1].is_ascii_alphanumeric())
        {
            if let Some((val, next_i)) = extract_paren_arg(text, i + 4) {
                raw_refs.push(val);
                i = next_i;
                continue;
            }
        }
        // `@import "..."` / `@import '...'` / `@import path;` (when not `@import url(...)`)
        if i + 7 <= bytes.len() && bytes[i..i + 7].eq_ignore_ascii_case(b"@import") {
            let mut j = i + 7;
            while j < bytes.len() && bytes[j].is_ascii_whitespace() {
                j += 1;
            }
            if j + 4 <= bytes.len() && bytes[j..j + 4].eq_ignore_ascii_case(b"url(") {
                if let Some((val, next_i)) = extract_paren_arg(text, j + 4) {
                    raw_refs.push(val);
                    i = next_i;
                    continue;
                }
            } else if j < bytes.len() && (bytes[j] == b'"' || bytes[j] == b'\'') {
                if let Some((val, next_i)) = extract_quoted(text, j) {
                    raw_refs.push(val);
                    i = next_i;
                    continue;
                }
            } else if j < bytes.len() {
                let start = j;
                while j < bytes.len() && !matches!(bytes[j], b';' | b'\r' | b'\n') {
                    j += 1;
                }
                let raw = text[start..j].trim();
                if !raw.is_empty() {
                    raw_refs.push(raw.to_string());
                }
                i = j;
                continue;
            }
        }
        // UXML `src="..."` or `src='...'`
        if i + 4 <= bytes.len()
            && bytes[i..i + 4].eq_ignore_ascii_case(b"src=")
            && (i == 0 || bytes[i - 1].is_ascii_whitespace())
        {
            let j = i + 4;
            if j < bytes.len() && (bytes[j] == b'"' || bytes[j] == b'\'') {
                if let Some((val, next_i)) = extract_quoted(text, j) {
                    raw_refs.push(val);
                    i = next_i;
                    continue;
                }
            }
        }
        i += 1;
    }

    let source_dir = source_unity_path
        .replace('\\', "/")
        .rsplit_once('/')
        .map(|(d, _)| d.to_string())
        .unwrap_or_default();

    let mut out = Vec::new();
    let mut seen: BTreeSet<(Option<String>, Option<String>)> = BTreeSet::new();
    for raw in raw_refs {
        if let Some(parsed) = normalize_ui_ref(&raw, &source_dir) {
            let key = (parsed.unity_path.clone(), parsed.guid.clone());
            if seen.insert(key) {
                out.push(parsed);
            }
        }
    }
    out
}

fn extract_quoted(text: &str, quote_pos: usize) -> Option<(String, usize)> {
    let bytes = text.as_bytes();
    let quote = bytes[quote_pos];
    let mut j = quote_pos + 1;
    while j < bytes.len() && bytes[j] != quote {
        j += 1;
    }
    if j >= bytes.len() {
        return None;
    }
    Some((text[quote_pos + 1..j].to_string(), j + 1))
}

fn extract_paren_arg(text: &str, start: usize) -> Option<(String, usize)> {
    let bytes = text.as_bytes();
    let mut j = start;
    while j < bytes.len() && bytes[j].is_ascii_whitespace() {
        j += 1;
    }
    if j >= bytes.len() {
        return None;
    }
    if bytes[j] == b'"' || bytes[j] == b'\'' {
        let (val, after_quote) = extract_quoted(text, j)?;
        let mut k = after_quote;
        while k < bytes.len() && bytes[k] != b')' {
            k += 1;
        }
        return Some((val, (k + 1).min(bytes.len())));
    }
    // Handle HTML-escaped quotes inside UXML inline styles: url(&apos;...&apos;) or url(&quot;...&quot;)
    let rest = &text[j..];
    for entity in ["&apos;", "&quot;"] {
        if let Some(after_open) = rest.strip_prefix(entity)
            && let Some(close_idx) = after_open.find(entity)
        {
            let val = after_open[..close_idx].to_string();
            let mut k = j + entity.len() + close_idx + entity.len();
            while k < bytes.len() && bytes[k] != b')' {
                k += 1;
            }
            return Some((val, (k + 1).min(bytes.len())));
        }
    }
    let val_start = j;
    while j < bytes.len() && bytes[j] != b')' {
        j += 1;
    }
    if j >= bytes.len() {
        return None;
    }
    Some((text[val_start..j].trim().to_string(), j + 1))
}

fn normalize_ui_ref(raw: &str, source_dir: &str) -> Option<UiTextRef> {
    let unescaped = raw
        .trim()
        .replace("&amp;", "&")
        .replace("&quot;", "\"")
        .replace("&apos;", "'");
    let s = unescaped.trim();
    if s.is_empty() {
        return None;
    }
    let lower = s.to_ascii_lowercase();
    if lower.starts_with("unity-theme://")
        || lower.starts_with("http://")
        || lower.starts_with("https://")
        || lower.starts_with("data:")
        || lower.starts_with("resource:")
    {
        return None;
    }

    // Extract optional `guid=<32hex>` query parameter before stripping `?` and `#`.
    let mut guid: Option<String> = None;
    if let Some((_, query_and_frag)) = s.split_once('?') {
        let query = query_and_frag.split('#').next().unwrap_or("");
        for part in query.split('&') {
            if let Some(g) = part.strip_prefix("guid=")
                && g.len() == 32
                && g.bytes().all(|b| b.is_ascii_hexdigit())
            {
                guid = Some(g.to_ascii_lowercase());
            }
        }
    }

    let without_scheme = s
        .strip_prefix("project://database/")
        .or_else(|| s.strip_prefix("project://Database/"))
        .unwrap_or(s);
    let path_only = without_scheme
        .split('?')
        .next()
        .unwrap_or("")
        .split('#')
        .next()
        .unwrap_or("")
        .replace('\\', "/");
    let decoded = percent_decode(&path_only);
    let trimmed = decoded.trim();
    if trimmed.is_empty() {
        return guid.map(|g| UiTextRef {
            unity_path: None,
            guid: Some(g),
        });
    }

    let resolved = if let Some(abs) = trimmed.strip_prefix('/') {
        normalize_dot_segments(abs)
    } else if trimmed.starts_with("Assets/")
        || trimmed.starts_with("Packages/")
        || trimmed.starts_with("assets/")
        || trimmed.starts_with("packages/")
    {
        normalize_dot_segments(trimmed)
    } else if !source_dir.is_empty() {
        normalize_dot_segments(&format!("{source_dir}/{trimmed}"))
    } else {
        normalize_dot_segments(trimmed)
    };

    Some(UiTextRef {
        unity_path: (!resolved.is_empty()).then_some(resolved),
        guid,
    })
}

fn normalize_dot_segments(path: &str) -> String {
    let mut parts: Vec<&str> = Vec::new();
    for seg in path.split('/') {
        match seg {
            "" | "." => {}
            ".." => {
                parts.pop();
            }
            other => parts.push(other),
        }
    }
    parts.join("/")
}

fn percent_decode(input: &str) -> String {
    let bytes = input.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%'
            && i + 2 < bytes.len()
            && let (Some(hi), Some(lo)) = (hex_val(bytes[i + 1]), hex_val(bytes[i + 2]))
        {
            out.push((hi << 4) | lo);
            i += 3;
            continue;
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn hex_val(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scans_tss_uss_and_uxml_text_references() {
        let tss = r#"
@import url("unity-theme://default");
@import url("RuntimeTheme-Default.tss");
@import url("/Assets/UI/Uss/ThemeStyles/Landscape/MenuBar-Landscape.uss");
@import "../Shared/Colors.uss";
/* @import url("IgnoredComment.uss"); */
:root {
    -unity-font: url('project://database/Assets/Game/Fonts/Curse%20Casual.ttf');
    background-image: url('project://database/Assets/Game/Art/Sprite_Target.png#Sprite_Target');
}
"#;
        let refs =
            scan_ui_toolkit_text_references(tss, "Assets/UI/Themes/RuntimeTheme-Landscape.tss");
        let paths: Vec<&str> = refs
            .iter()
            .filter_map(|r| r.unity_path.as_deref())
            .collect();
        assert_eq!(
            paths,
            vec![
                "Assets/UI/Themes/RuntimeTheme-Default.tss",
                "Assets/UI/Uss/ThemeStyles/Landscape/MenuBar-Landscape.uss",
                "Assets/UI/Shared/Colors.uss",
                "Assets/Game/Fonts/Curse Casual.ttf",
                "Assets/Game/Art/Sprite_Target.png",
            ]
        );
    }

    #[test]
    fn scans_uxml_style_src_and_inline_html_escaped_urls() {
        let uxml = r#"
<ui:UXML xmlns:ui="UnityEngine.UIElements">
    <Style src="project://database/Assets/UI/Main.uss?fileID=7433441132597879392&amp;guid=59b1a0b3477344945ae509fbe8d014a6&amp;type=3#Main" />
    <ui:VisualElement style="background-image: url(&apos;project://database/Assets/Art/Main%20Logo.png?fileID=21300000&amp;guid=ba20239b830641c438e669230d818c7a&amp;type=3#Main Logo&apos;);" />
</ui:UXML>
"#;
        let refs = scan_ui_toolkit_text_references(uxml, "Assets/UI/Main.uxml");
        assert_eq!(refs.len(), 2);
        assert_eq!(refs[0].unity_path.as_deref(), Some("Assets/UI/Main.uss"));
        assert_eq!(
            refs[0].guid.as_deref(),
            Some("59b1a0b3477344945ae509fbe8d014a6")
        );
        assert_eq!(
            refs[1].unity_path.as_deref(),
            Some("Assets/Art/Main Logo.png")
        );
        assert_eq!(
            refs[1].guid.as_deref(),
            Some("ba20239b830641c438e669230d818c7a")
        );
    }

    #[test]
    fn boot_overrides_merge_preloaded_and_synthesized_rp_globals_without_clobbering_existing() {
        let mut cfg = DesktopBootConfig {
            preloaded_assets: vec![("11111111111111111111111111111111".to_string(), 11400000)],
            render_pipeline_json: serde_json::json!({
                "globalSettings": {
                    "ExistingRP": { "guid": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "fileId": 11400000 },
                    "NullRP": null
                }
            })
            .to_string(),
            ..Default::default()
        };
        apply_post_preprocess_boot_overrides(
            &[
                ("11111111111111111111111111111111".to_string(), 11400000),
                ("22222222222222222222222222222222".to_string(), 11400000),
            ],
            &[
                (
                    "ExistingRP".to_string(),
                    "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb".to_string(),
                    11400000,
                ),
                (
                    "NullRP".to_string(),
                    "cccccccccccccccccccccccccccccccc".to_string(),
                    11400000,
                ),
                (
                    "UnityEngine.Rendering.Universal.UniversalRenderPipeline".to_string(),
                    "dddddddddddddddddddddddddddddddd".to_string(),
                    11400000,
                ),
            ],
            &mut cfg,
        )
        .unwrap();

        assert_eq!(cfg.preloaded_assets.len(), 2);
        let rp: serde_json::Value = serde_json::from_str(&cfg.render_pipeline_json).unwrap();
        let globals = rp["globalSettings"].as_object().unwrap();
        assert_eq!(
            globals["ExistingRP"]["guid"].as_str(),
            Some("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
        );
        assert_eq!(
            globals["NullRP"]["guid"].as_str(),
            Some("cccccccccccccccccccccccccccccccc")
        );
        assert_eq!(
            globals["UnityEngine.Rendering.Universal.UniversalRenderPipeline"]["guid"].as_str(),
            Some("dddddddddddddddddddddddddddddddd")
        );
    }

    #[test]
    fn reconcile_shadergraph_entries_rewrites_custom_path_to_hashed_compiled_shader() {
        let mut pack = DesktopPackResult {
            scenes: Vec::new(),
            assets: vec![DesktopPackedAsset {
                guid: "cbd3e1cc4ae141c42a30e33b4d666a61".to_string(),
                unity_path: "Packages/com.unity.render-pipelines.universal/Shaders/Nature/SpeedTree9_URP.shadergraph".to_string(),
                pack_path: String::new(),
                kind: "shader".to_string(),
                main_file_id: 4800000,
                main_name: Some("Universal Render Pipeline/Nature/SpeedTree9_URP".to_string()),
                shader_name: Some("Universal Render Pipeline/Nature/SpeedTree9_URP".to_string()),
                texture: None,
            }],
            shader_guids: [(
                "cbd3e1cc4ae141c42a30e33b4d666a61".to_string(),
                "Universal Render Pipeline/Nature/SpeedTree9_URP".to_string(),
            )]
            .into_iter()
            .collect(),
            shader_headers: [
                (
                    "Universal Render Pipeline/Nature/SpeedTree9_URP".to_string(),
                    "Shader \"Universal Render Pipeline/Nature/SpeedTree9_URP\" { SubShader {} }"
                        .to_string(),
                ),
                (
                    "Universal Render Pipeline/Nature/SpeedTree9_URP#f5b301367069f906".to_string(),
                    "Shader \"Universal Render Pipeline/Nature/SpeedTree9_URP#f5b301367069f906\" { Properties {} }"
                        .to_string(),
                ),
            ]
            .into_iter()
            .collect(),
        };

        reconcile_shadergraph_entries(&mut pack);
        assert_eq!(
            pack.assets[0].shader_name.as_deref(),
            Some("Universal Render Pipeline/Nature/SpeedTree9_URP#f5b301367069f906")
        );
        assert_eq!(
            pack.shader_guids
                .get("cbd3e1cc4ae141c42a30e33b4d666a61")
                .map(String::as_str),
            Some("Universal Render Pipeline/Nature/SpeedTree9_URP#f5b301367069f906")
        );
        assert!(
            !pack
                .shader_headers
                .contains_key("Universal Render Pipeline/Nature/SpeedTree9_URP")
        );
        assert!(
            pack.shader_headers
                .contains_key("Universal Render Pipeline/Nature/SpeedTree9_URP#f5b301367069f906")
        );
    }
}
