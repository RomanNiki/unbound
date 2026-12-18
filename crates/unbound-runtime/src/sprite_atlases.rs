//! Sprite atlases packed for Play mode, as the Unity 6000.0.71f1 Editor packs them before it enters
//! Play mode when the project's Sprite Packer mode says so (tests/projects/spriteatlas): each
//! atlas of the mode's kind becomes page textures, and its sprites draw and report from them.
//! A sprite larger than its atlas's page cancels the packing of every atlas, as in the Editor.
use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};
use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use unbound_assets::{
    AssetCache, AssetKind, Importer, SpriteDef,
    sprite_atlas::{self, PackSettings, PackSprite, definition::AtlasDefinition},
    texture::{ImportedTexture, TextureImporter},
};
use unbound_project::AssetDb;
use unbound_yaml::{Guid, Value};

/// The file id of a texture's Texture2D, which stands for all its sprites as a packable.
const TEXTURE_FILE_ID: i64 = 2800000;

/// Extensions of files whose sprites scripted importers make (PSD Importer, Vector Graphics,
/// Aseprite Importer): such packables are not packed.
const SCRIPTED_SPRITE_EXTENSIONS: &[&str] = &["psb", "svg", "aseprite", "ase"];

/// How the managed side names an atlas page to import: `atlas:<atlas guid>:<page>`.
pub const PAGE_KEY_PREFIX: &str = "atlas:";
/// Between a page and the shader property of one of its secondary pages, in their keys and in
/// the names the Editor gives secondary pages (`<page name>?_NormalMap`).
const SECONDARY_SEPARATOR: char = '?';
/// Cache directory kind for lazily loaded sprite atlas page textures.
const PAGE_BLOB_KIND: &str = "sprite-atlas-pages";
/// Format version hashed into cached page blob keys.
const PAGE_BLOB_VERSION: u32 = 2;
/// Maximum number of sprite atlases packed concurrently.
///
/// Packing an atlas holds its uncompressed member textures and working page buffers in RAM at
/// once; bounding concurrency keeps peak RSS low on high-core hosts while staying parallel.
pub(crate) const MAX_PACK_CONCURRENCY: usize = 4;

/// The atlases packed for Play mode, by asset path.
#[derive(Debug, Default)]
pub struct AtlasSet {
    pub atlases: Vec<(Guid, PackedAtlas)>,
    /// The Editor's error when a sprite larger than a V1 atlas's page cancelled V1 packing.
    pub cancelled: Option<String>,
    /// Atlases whose pack attempt failed (import error or V2 oversize), recorded so lazy callers
    /// do not re-attempt them on every sprite load until invalidated.
    pub failed: HashSet<Guid>,
}

impl AtlasSet {
    /// Merges newly packed atlases into this set, replacing existing entries with the same GUID
    /// and preserving all unrelated atlases.
    pub fn merge(&mut self, other: &AtlasSet) {
        if other.cancelled.is_some() {
            return;
        }
        self.cancelled = None;
        for &guid in &other.failed {
            self.failed.insert(guid);
        }
        for (guid, atlas) in &other.atlases {
            self.failed.remove(guid);
            if let Some(existing) = self.atlases.iter_mut().find(|(g, _)| g == guid) {
                existing.1 = atlas.clone();
            } else {
                self.atlases.push((*guid, atlas.clone()));
            }
        }
    }

    /// Merges lazily packed Play-mode atlases into this set. An oversize V1 cancellation cancels
    /// V1 Play-mode packing, matching Unity's Editor behaviour.
    pub fn merge_play_mode(&mut self, other: AtlasSet) {
        if self.cancelled.is_some() {
            return;
        }
        if let Some(reason) = other.cancelled {
            self.cancelled = Some(reason);
            self.atlases.clear();
            self.failed.clear();
            return;
        }
        for guid in other.failed {
            self.failed.insert(guid);
        }
        for (guid, atlas) in other.atlases {
            self.failed.remove(&guid);
            if let Some(existing) = self.atlases.iter_mut().find(|(g, _)| *g == guid) {
                existing.1 = atlas;
            } else {
                self.atlases.push((guid, atlas));
            }
        }
    }

    pub fn contains(&self, guid: Guid) -> bool {
        self.atlases.iter().any(|(g, _)| *g == guid)
    }

    /// Whether `guid` has already been resolved (either packed or failed on an earlier attempt).
    pub fn is_resolved(&self, guid: Guid) -> bool {
        self.contains(guid) || self.failed.contains(&guid)
    }
}

/// Lightweight metadata entry for one Play-mode sprite atlas, built from YAML and `.meta`
/// definitions without decoding images or compressing atlas pages.
#[derive(Debug, Clone)]
pub struct IndexedAtlas {
    pub guid: Guid,
    pub path: String,
    pub is_v1: bool,
    pub master: Option<Guid>,
    /// Unique member texture GUIDs packed by this atlas (a variant inherits its master's).
    pub textures: Vec<Guid>,
}

/// Lightweight index of Play-mode sprite atlases for on-demand packing and targeted scene prefetch.
#[derive(Debug, Default, Clone)]
pub struct AtlasIndex {
    pub atlases: Vec<IndexedAtlas>,
    pub by_guid: HashMap<Guid, usize>,
    pub by_texture: HashMap<Guid, Vec<usize>>,
    pub v1_guids: Vec<Guid>,
}

impl AtlasIndex {
    /// Returns the atlas GUIDs (in index order, including masters of referenced variants) that
    /// are either directly in `guids` or pack any texture GUID in `guids`.
    pub fn referenced_by(&self, guids: &HashSet<Guid>) -> Vec<Guid> {
        if self.atlases.is_empty() || guids.is_empty() {
            return Vec::new();
        }
        let mut seen = HashSet::new();
        let mut out = Vec::new();
        let mut include = |idx: usize| {
            let entry = &self.atlases[idx];
            if let Some(master) = entry.master
                && let Some(&m_idx) = self.by_guid.get(&master)
                && seen.insert(master)
            {
                out.push(self.atlases[m_idx].guid);
            }
            if seen.insert(entry.guid) {
                out.push(entry.guid);
            }
        };
        if guids.len() < self.atlases.len() {
            let mut matched_indices: Vec<usize> = guids
                .iter()
                .filter_map(|g| self.by_guid.get(g).copied())
                .collect();
            matched_indices.sort_unstable();
            for idx in matched_indices {
                include(idx);
            }
        } else {
            for (idx, entry) in self.atlases.iter().enumerate() {
                if guids.contains(&entry.guid) {
                    include(idx);
                }
            }
        }
        for g in guids {
            if let Some(indices) = self.by_texture.get(g) {
                for &idx in indices {
                    include(idx);
                }
            }
        }
        out
    }

    /// Expands `guids` to include the master atlas of any variant in `guids` (when present in the
    /// index), returning deduplicated asset paths in deterministic order.
    pub fn expand_paths(
        &self,
        guids: impl IntoIterator<Item = Guid>,
        mut skip: impl FnMut(Guid) -> bool,
    ) -> Vec<String> {
        let mut seen = HashSet::new();
        let mut paths = Vec::new();
        for guid in guids {
            let Some(&idx) = self.by_guid.get(&guid) else {
                continue;
            };
            let entry = &self.atlases[idx];
            if let Some(master) = entry.master
                && let Some(&m_idx) = self.by_guid.get(&master)
                && !skip(master)
                && seen.insert(master)
            {
                paths.push(self.atlases[m_idx].path.clone());
            }
            if !skip(guid) && seen.insert(guid) {
                paths.push(entry.path.clone());
            }
        }
        paths
    }
}

/// Resolves the unique texture GUIDs referenced by an atlas's `packables` (including folder
/// packables) using a pre-sorted `(asset_path, guid)` table of all texture assets in `AssetDb`
/// (`O(log T + K)` per folder packable instead of scanning the full database).
fn resolve_packable_texture_guids_indexed(
    db: &AssetDb,
    textures_by_path: &[(&str, Guid)],
    packables: &[(Guid, i64)],
) -> Vec<Guid> {
    let mut seen = HashSet::new();
    let mut out = Vec::new();
    let mut prefix = String::new();
    for &(guid, _) in packables {
        let Some(asset) = db.by_guid(guid) else {
            continue;
        };
        if asset.is_folder {
            prefix.clear();
            prefix.push_str(&asset.path);
            prefix.push('/');
            let start = textures_by_path.partition_point(|(p, _)| *p < prefix.as_str());
            for &(path, tex_guid) in &textures_by_path[start..] {
                if !path.starts_with(prefix.as_str()) {
                    break;
                }
                if seen.insert(tex_guid) {
                    out.push(tex_guid);
                }
            }
        } else if AssetKind::from_path(&asset.file) == Some(AssetKind::Texture)
            && seen.insert(asset.guid)
        {
            out.push(asset.guid);
        }
    }
    out
}

/// Builds a lightweight [`AtlasIndex`] for `paths` by reading only atlas YAML definitions in
/// parallel (skipping `.spriteatlasv2.meta` since `m_IsVariant`, `m_MasterAtlas`, and `packables`
/// live in the atlas file itself, and never decoding images or compressing atlas pages).
pub fn build_index(paths: &[String], db: &AssetDb) -> AtlasIndex {
    use rayon::prelude::*;
    if paths.is_empty() {
        return AtlasIndex::default();
    }
    let mut textures_by_path: Vec<(&str, Guid)> = db
        .iter()
        .filter(|a| !a.is_folder && AssetKind::from_path(&a.file) == Some(AssetKind::Texture))
        .map(|a| (a.path.as_str(), a.guid))
        .collect();
    textures_by_path.sort_unstable_by(|a, b| a.0.cmp(b.0));

    let parse_one = |path: &String| -> Option<IndexedAtlas> {
        let asset = db.by_path(path)?;
        let is_v1 = !asset
            .file
            .extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("spriteatlasv2"));
        // For both V1 and V2, `m_IsVariant`, `m_MasterAtlas`, and `packables` live in the atlas
        // document itself (not `.meta`), so passing `Value::Null` skips reading/parsing `.meta`.
        let parsed = std::fs::read(&asset.file)
            .ok()
            .and_then(|bytes| definition(&asset.file, &bytes, &Value::Null).ok());
        let (master, textures) = match parsed {
            Some(def) => {
                let master = def.variant.map(|(m, _)| m);
                let textures = if master.is_some() || def.variant_without_master {
                    Vec::new()
                } else {
                    resolve_packable_texture_guids_indexed(db, &textures_by_path, &def.packables)
                };
                (master, textures)
            }
            None => (None, Vec::new()),
        };
        Some(IndexedAtlas {
            guid: asset.guid,
            path: path.clone(),
            is_v1,
            master,
            textures,
        })
    };

    let entries: Vec<IndexedAtlas> = if paths.len() >= 2 {
        paths.par_iter().filter_map(parse_one).collect()
    } else {
        paths.iter().filter_map(parse_one).collect()
    };

    let mut index = AtlasIndex {
        atlases: Vec::with_capacity(entries.len()),
        by_guid: HashMap::with_capacity(entries.len()),
        by_texture: HashMap::new(),
        v1_guids: Vec::new(),
    };
    for entry in entries {
        let idx = index.atlases.len();
        index.by_guid.insert(entry.guid, idx);
        if entry.is_v1 {
            index.v1_guids.push(entry.guid);
        }
        index.atlases.push(entry);
    }
    // Variants inherit their master's member textures so loading a sprite from the master's
    // textures discovers and packs the variant as well.
    let mut resolved_variant_textures: Vec<(usize, Vec<Guid>)> = Vec::new();
    for idx in 0..index.atlases.len() {
        let entry = &index.atlases[idx];
        let Some(master_guid) = entry.master else {
            continue;
        };
        if master_guid == entry.guid {
            continue;
        }
        let textures = if let Some(&m_idx) = index.by_guid.get(&master_guid) {
            if index.atlases[m_idx].master.is_none() {
                index.atlases[m_idx].textures.clone()
            } else {
                Vec::new()
            }
        } else if let Some(master_asset) = db.by_guid(master_guid)
            && let Ok(bytes) = std::fs::read(&master_asset.file)
        {
            definition(&master_asset.file, &bytes, &Value::Null)
                .ok()
                .filter(|d| d.variant.is_none() && !d.variant_without_master)
                .map(|d| {
                    resolve_packable_texture_guids_indexed(db, &textures_by_path, &d.packables)
                })
                .unwrap_or_default()
        } else {
            Vec::new()
        };
        if !textures.is_empty() {
            resolved_variant_textures.push((idx, textures));
        }
    }
    for (idx, textures) in resolved_variant_textures {
        index.atlases[idx].textures = textures;
    }
    for (idx, entry) in index.atlases.iter().enumerate() {
        for &tex in &entry.textures {
            index.by_texture.entry(tex).or_default().push(idx);
        }
    }
    index
}

/// Serializes [`AtlasIndex`] directly to JSON without building an intermediate `serde_json::Value`.
pub fn index_to_json_string(index: &AtlasIndex) -> String {
    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct IndexAtlasDto {
        guid: String,
        is_v1: bool,
        master: Option<String>,
        textures: Vec<String>,
    }
    #[derive(Serialize)]
    struct IndexDto {
        atlases: Vec<IndexAtlasDto>,
    }
    let dto = IndexDto {
        atlases: index
            .atlases
            .iter()
            .map(|a| IndexAtlasDto {
                guid: guid_text(a.guid.0),
                is_v1: a.is_v1,
                master: a.master.map(|m| guid_text(m.0)),
                textures: a.textures.iter().map(|t| guid_text(t.0)).collect(),
            })
            .collect(),
    };
    serde_json::to_string(&dto).unwrap_or_else(|_| "{\"atlases\":[]}".into())
}

/// Lightweight JSON view of [`AtlasIndex`] for unit tests.
#[cfg(test)]
pub fn index_to_json(index: &AtlasIndex) -> serde_json::Value {
    serde_json::from_str(&index_to_json_string(index)).expect("valid atlas index json")
}

fn pack_concurrency(atlas_count: usize) -> usize {
    if atlas_count <= 1 {
        return atlas_count;
    }
    rayon::current_num_threads()
        .clamp(1, MAX_PACK_CONCURRENCY)
        .min(atlas_count)
}

fn atlas_pack_pool() -> Option<&'static rayon::ThreadPool> {
    static POOL: std::sync::OnceLock<Option<rayon::ThreadPool>> = std::sync::OnceLock::new();
    POOL.get_or_init(|| {
        match rayon::ThreadPoolBuilder::new()
            .num_threads(MAX_PACK_CONCURRENCY)
            .thread_name(|i| format!("unbound-atlas-pack-{i}"))
            .build()
        {
            Ok(pool) => Some(pool),
            Err(e) => {
                tracing::warn!("Unbound: falling back to sequential sprite atlas packing: {e}");
                None
            }
        }
    })
    .as_ref()
}

/// Packs the atlases at `paths` (asset paths) with bounded concurrency, through the import cache.
/// Atlases that fail to read or import are reported and left out; a sprite larger than a V1
/// atlas's page cancels V1 packing with the Editor's error, while an oversize V2 atlas logs the
/// same error and fails individually without discarding already-packed V2 atlases.
pub fn pack_all(
    paths: &[String],
    db: &AssetDb,
    textures: &TextureImporter,
    cache: &AssetCache,
) -> AtlasSet {
    use rayon::prelude::*;
    enum PackOutcome {
        Packed(Guid, bool, PackedAtlas),
        Failed(Guid),
    }
    let importer = AtlasImporter {
        db,
        textures,
        cache,
    };
    let pack_one = |path: &String| -> Option<PackOutcome> {
        let asset = db.by_path(path)?;
        let is_v1 = !asset
            .file
            .extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("spriteatlasv2"));
        match cache.get_or_import(&importer, &asset.file, &meta_path(&asset.file)) {
            Ok(atlas) => Some(PackOutcome::Packed(
                asset.guid,
                is_v1,
                std::sync::Arc::try_unwrap(atlas).unwrap_or_else(|shared| (*shared).clone()),
            )),
            Err(e) => {
                tracing::error!("Unbound: sprite atlas {path} is not packed: {e:#}");
                Some(PackOutcome::Failed(asset.guid))
            }
        }
    };
    // Always run inside the dedicated atlas pack pool when available (even for a single atlas)
    // so inner `rayon` calls (such as dependency hashing) never execute on a caller's rayon pool
    // and work-steal another task that tries to re-enter `atlas_pack_lock`.
    let outcomes: Vec<_> = if let Some(pool) = atlas_pack_pool() {
        if pack_concurrency(paths.len()) <= 1 {
            pool.install(|| paths.iter().filter_map(pack_one).collect())
        } else {
            pool.install(|| paths.par_iter().filter_map(pack_one).collect())
        }
    } else {
        paths.iter().filter_map(pack_one).collect()
    };
    const ATLAS_INDEX_SAVE_THRESHOLD: usize = 64;
    if cache.dirty_updates() >= ATLAS_INDEX_SAVE_THRESHOLD
        && let Err(e) = cache.save()
    {
        tracing::warn!("cannot save the import cache index: {e:#}");
    }
    let mut set = AtlasSet::default();
    let mut packed = Vec::with_capacity(outcomes.len());
    for outcome in outcomes {
        match outcome {
            PackOutcome::Failed(guid) => {
                set.failed.insert(guid);
            }
            PackOutcome::Packed(guid, is_v1, atlas) => {
                for warning in &atlas.warnings {
                    tracing::warn!("Unbound: {warning}");
                }
                if let Some(needed) = atlas.oversize {
                    let error = format!(
                        "Packing Error: Sprite Atlas ({}) contain sprite(s) larger than its max texture \
                         size. It needs at least {needed}.",
                        atlas.name
                    );
                    if is_v1 {
                        if set.cancelled.is_none() {
                            set.cancelled = Some(error);
                        }
                    } else {
                        tracing::error!("{error}");
                        set.failed.insert(guid);
                    }
                    continue;
                }
                packed.push((guid, atlas));
            }
        }
    }
    if let Some(error) = &set.cancelled {
        tracing::error!("{error}");
        set.failed.clear();
        return set;
    }
    set.atlases = packed;
    set
}

/// Partitions `paths` into `(masters, variants)` by inspecting only each atlas's own header
/// definition in parallel (skipping folder-packable expansion against `db`), so upfront
/// pre-warming can pack master atlases before variants in O(atlases) time.
pub(crate) fn partition_masters_and_variants(
    paths: &[String],
    db: &AssetDb,
) -> (Vec<String>, Vec<String>) {
    use rayon::prelude::*;
    let classified: Vec<(String, bool)> = paths
        .par_iter()
        .filter_map(|path| {
            let asset = db.by_path(path)?;
            let is_variant = std::fs::read(&asset.file)
                .ok()
                .and_then(|bytes| definition(&asset.file, &bytes, &Value::Null).ok())
                .is_some_and(|def| def.variant.is_some());
            Some((path.clone(), is_variant))
        })
        .collect();
    let mut masters = Vec::new();
    let mut variants = Vec::new();
    for (path, is_variant) in classified {
        if is_variant {
            variants.push(path);
        } else {
            masters.push(path);
        }
    }
    (masters, variants)
}

/// Pre-warms a single Play-mode sprite atlas into `cache` without retaining its packed buffers in
/// RAM. Returns `(Outcome::Hit, 0)` when the atlas cache entry is already present on disk, or
/// `(Outcome::Imported, bytes_cached)` after packing and caching it.
pub(crate) fn prewarm_one(
    path: &str,
    db: &AssetDb,
    textures: &TextureImporter,
    cache: &AssetCache,
) -> Result<(unbound_assets::cache::Outcome, u64)> {
    let asset = db
        .by_path(path)
        .with_context(|| format!("sprite atlas {path} not found in asset database"))?;
    let meta = meta_path(&asset.file);
    let importer = AtlasImporter {
        db,
        textures,
        cache,
    };
    let key = cache.entry_key(&importer, &asset.file, &meta)?;
    if cache.has_blob(AtlasImporter::KIND, &key) {
        return Ok((unbound_assets::cache::Outcome::Hit, 0));
    }
    let (packed, outcome) = cache.get_or_import_traced(&importer, &asset.file, &meta)?;
    let mut bytes = cache.blob_size(AtlasImporter::KIND, &key).unwrap_or(0);
    for page in &packed.pages {
        bytes = bytes.saturating_add(cache.blob_size(PAGE_BLOB_KIND, &page.blob).unwrap_or(0));
        for sec in &page.secondary {
            bytes = bytes.saturating_add(cache.blob_size(PAGE_BLOB_KIND, &sec.blob).unwrap_or(0));
        }
    }
    drop(packed);
    Ok((outcome, bytes))
}

/// Resolves an atlas page key (`<atlas guid>:<page>` or `<atlas guid>:<page>?<property>`) to its
/// cached page blob key without performing disk I/O.
pub fn page_blob(set: &AtlasSet, key: &str) -> Result<String> {
    let (guid, page) = key.split_once(':').context("bad atlas page key")?;
    let guid = Guid::parse(guid).context("bad atlas guid")?;
    let (page, secondary) = match page.split_once(SECONDARY_SEPARATOR) {
        Some((page, name)) => (page, Some(name)),
        None => (page, None),
    };
    let page: usize = page.parse().context("bad atlas page")?;
    let (_, atlas) = set
        .atlases
        .iter()
        .find(|(g, _)| *g == guid)
        .context("no such packed atlas")?;
    let packed_page = atlas.pages.get(page).context("no such atlas page")?;
    match secondary {
        None => Ok(packed_page.blob.clone()),
        Some(name) => packed_page
            .secondary
            .iter()
            .find(|sec| sec.property == name)
            .map(|sec| sec.blob.clone())
            .context("no such secondary atlas page"),
    }
}

/// Loads one packed atlas page texture from `cache` by its blob key.
pub fn load_page(cache: &AssetCache, blob: &str) -> Result<ImportedTexture> {
    cache
        .get_blob(PAGE_BLOB_KIND, blob)
        .with_context(|| format!("loading cached sprite atlas page {blob}"))
}

/// Loads an atlas page by its key (`<atlas guid>:<page>` or `<atlas guid>:<page>?<property>`).
pub fn page(set: &AtlasSet, cache: &AssetCache, key: &str) -> Result<ImportedTexture> {
    let blob = page_blob(set, key)?;
    load_page(cache, &blob)
}

fn guid_text(guid: u128) -> String {
    format!("{guid:032x}")
}

/// Parsed JSON view of [`to_json_string`] for unit tests.
#[cfg(test)]
pub fn to_json(set: &AtlasSet) -> serde_json::Value {
    serde_json::from_str(&to_json_string(set)).expect("valid atlas json")
}

/// Parsed JSON view of [`to_json_subset_string`] for unit tests.
#[cfg(test)]
pub fn to_json_subset(set: &AtlasSet, only: &HashSet<Guid>) -> serde_json::Value {
    serde_json::from_str(&to_json_subset_string(set, only)).expect("valid atlas subset json")
}

/// Serializes `set` directly to JSON without building an intermediate `serde_json::Value` DOM.
pub fn to_json_string(set: &AtlasSet) -> String {
    to_json_filtered_string(set, None)
}

/// Serializes only the atlases in `only` directly to JSON without intermediate DOM allocations.
pub fn to_json_subset_string(set: &AtlasSet, only: &HashSet<Guid>) -> String {
    to_json_filtered_string(set, Some(only))
}

fn to_json_filtered_string(set: &AtlasSet, only: Option<&HashSet<Guid>>) -> String {
    #[derive(Serialize)]
    struct SecondaryDto<'a> {
        property: &'a str,
        key: String,
        name: &'a str,
    }
    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct PageDto<'a> {
        key: String,
        name: &'a str,
        width: u32,
        height: u32,
        uv_width: u32,
        uv_height: u32,
        secondary: Vec<SecondaryDto<'a>>,
    }
    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct SpriteDto<'a> {
        texture: String,
        file_id: i64,
        name: &'a str,
        page: u32,
        rect: [f32; 4],
        uv_transform: [f32; 4],
        rotation: u8,
        secondary: &'a [String],
    }
    #[derive(Serialize)]
    #[serde(rename_all = "camelCase")]
    struct AtlasDto<'a> {
        guid: String,
        name: &'a str,
        tag: &'a str,
        include_in_build: bool,
        complete: bool,
        tight: bool,
        master: Option<String>,
        scale: f32,
        pages: Vec<PageDto<'a>>,
        sprites: Vec<SpriteDto<'a>>,
    }
    #[derive(Serialize)]
    struct ResponseDto<'a> {
        cancelled: Option<&'a str>,
        atlases: Vec<AtlasDto<'a>>,
    }

    let atlases: Vec<AtlasDto<'_>> = set
        .atlases
        .iter()
        .filter(|(guid, _)| only.is_none_or(|wanted| wanted.contains(guid)))
        .map(|(guid, atlas)| {
            let guid_str = guid_text(guid.0);
            let pages = atlas
                .pages
                .iter()
                .enumerate()
                .map(|(i, page)| PageDto {
                    key: format!("{PAGE_KEY_PREFIX}{guid_str}:{i}"),
                    name: &page.name,
                    width: page.width,
                    height: page.height,
                    uv_width: page.uv_size[0],
                    uv_height: page.uv_size[1],
                    secondary: page
                        .secondary
                        .iter()
                        .map(|sec| SecondaryDto {
                            property: &sec.property,
                            key: format!(
                                "{PAGE_KEY_PREFIX}{guid_str}:{i}{SECONDARY_SEPARATOR}{}",
                                sec.property
                            ),
                            name: &sec.name,
                        })
                        .collect(),
                })
                .collect();
            let sprites = atlas
                .sprites
                .iter()
                .map(|s| SpriteDto {
                    texture: guid_text(s.texture),
                    file_id: s.file_id,
                    name: &s.name,
                    page: s.page,
                    rect: s.texture_rect,
                    uv_transform: s.uv_transform,
                    rotation: s.rotation,
                    secondary: &s.secondary,
                })
                .collect();
            AtlasDto {
                guid: guid_str,
                name: &atlas.name,
                tag: &atlas.tag,
                include_in_build: atlas.include_in_build,
                complete: atlas.complete,
                tight: atlas.tight,
                master: atlas.master.map(guid_text),
                scale: atlas.scale,
                pages,
                sprites,
            }
        })
        .collect();
    let resp = ResponseDto {
        cancelled: set.cancelled.as_deref(),
        atlases,
    };
    serde_json::to_string(&resp).unwrap_or_else(|_| "{\"cancelled\":null,\"atlases\":[]}".into())
}

/// Metadata and cached pixel blob key for one packed atlas page (no pixel buffers kept in RAM).
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedPage {
    /// Page texture name, as the Editor names it (with Unbound's own hash).
    pub name: String,
    pub width: u32,
    pub height: u32,
    /// The page size the sprites' rects and UVs refer to (a variant's is its master's).
    pub uv_size: [u32; 2],
    /// Whether the stored page texture carries block-compressed or crunched data.
    pub compressed: bool,
    /// Content-addressed key of the cached [`ImportedTexture`] blob in [`AssetCache`].
    pub blob: String,
    /// This page's secondary pages: the sprites' secondary textures (`_NormalMap`, `_MaskTex`,
    /// ...) laid out as the page lays out the sprites, by the shader property they bind.
    #[serde(default)]
    pub secondary: Vec<PackedSecondaryPage>,
}

/// Metadata and cached pixel blob key for one secondary atlas page.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedSecondaryPage {
    pub property: String,
    pub name: String,
    pub blob: String,
}

/// A packed atlas (or why it was not packed), retaining only lightweight metadata in RAM while
/// page textures live on disk in the import cache.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedAtlas {
    pub name: String,
    pub tag: String,
    pub include_in_build: bool,
    pub tight: bool,
    /// A variant's master atlas: its sprites are the master's, its pages the master's scaled.
    pub master: Option<u128>,
    /// The variant's scale (1 for other atlases): `Sprite.spriteAtlasTextureScale` of its clones.
    pub scale: f32,
    pub pages: Vec<PackedPage>,
    /// In `SpriteAtlas.GetSprites` order.
    pub sprites: Vec<PackedSprite>,
    /// A sprite is larger than the page: the size the atlas would need.
    pub oversize: Option<u32>,
    /// What could not be packed as the Editor packs it.
    pub warnings: Vec<String>,
    /// Every sprite of the atlas's packables was packed: no packable, texture or master was left
    /// out (an incomplete pack is not stored into the atlas's file).
    pub complete: bool,
}

/// A sprite's place in its atlas.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackedSprite {
    pub texture: u128,
    pub file_id: i64,
    /// The sprite's name, as the atlas lists it (`m_PackedSpriteNamesToIndex`).
    pub name: String,
    pub page: u32,
    pub texture_rect: [f32; 4],
    pub uv_transform: [f32; 4],
    pub rotation: u8,
    /// The shader properties of the sprite's secondary textures its page's secondary pages hold.
    #[serde(default)]
    pub secondary: Vec<String>,
}

/// Packs one atlas asset (`.spriteatlas` or `.spriteatlasv2`) through the import cache.
pub struct AtlasImporter<'a> {
    pub db: &'a AssetDb,
    pub textures: &'a TextureImporter,
    pub cache: &'a AssetCache,
}

fn meta_path(file: &Path) -> PathBuf {
    PathBuf::from(format!("{}.meta", file.display()))
}

fn definition(source: &Path, bytes: &[u8], meta: &Value) -> Result<AtlasDefinition> {
    let text = std::str::from_utf8(bytes).context("the sprite atlas is not UTF-8")?;
    let v2 = source
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("spriteatlasv2"));
    if v2 {
        let stem = source
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or_default();
        sprite_atlas::definition::read_v2(text, meta, stem)
    } else {
        sprite_atlas::definition::read_v1(text)
    }
}

impl AtlasImporter<'_> {
    /// Packables Unbound does not pack: neither textures nor folders (scripted importers'
    /// sprites, `.psb`, `.svg`, ...), and such files inside folder packables.
    fn skipped(&self, packables: &[(Guid, i64)]) -> Vec<(String, PathBuf)> {
        let mut out = Vec::new();
        for &(guid, _) in packables {
            let Some(asset) = self.db.by_guid(guid) else {
                continue;
            };
            if asset.is_folder {
                let prefix = format!("{}/", asset.path);
                out.extend(
                    self.db
                        .iter()
                        .filter(|a| !a.is_folder && a.path.starts_with(&prefix))
                        .filter(|a| {
                            a.file
                                .extension()
                                .and_then(|e| e.to_str())
                                .is_some_and(|e| {
                                    SCRIPTED_SPRITE_EXTENSIONS
                                        .contains(&e.to_ascii_lowercase().as_str())
                                })
                        })
                        .map(|a| (a.path.clone(), a.file.clone())),
                );
            } else if AssetKind::from_path(&asset.file) != Some(AssetKind::Texture) {
                out.push((asset.path.clone(), asset.file.clone()));
            }
        }
        out
    }

    /// The textures a packable stands for, with the sprite it names (`None`: all of them).
    fn textures(&self, packables: &[(Guid, i64)]) -> Vec<(Guid, PathBuf, Option<i64>)> {
        let mut out = Vec::new();
        for &(guid, file_id) in packables {
            let Some(asset) = self.db.by_guid(guid) else {
                continue;
            };
            if asset.is_folder {
                let prefix = format!("{}/", asset.path);
                let mut inside: Vec<_> = self
                    .db
                    .iter()
                    .filter(|a| !a.is_folder && a.path.starts_with(&prefix))
                    .filter(|a| AssetKind::from_path(&a.file) == Some(AssetKind::Texture))
                    .collect();
                inside.sort_by(|a, b| a.path.cmp(&b.path));
                out.extend(inside.into_iter().map(|a| (a.guid, a.file.clone(), None)));
            } else if AssetKind::from_path(&asset.file) == Some(AssetKind::Texture) {
                let sprite = (file_id != TEXTURE_FILE_ID).then_some(file_id);
                out.push((asset.guid, asset.file.clone(), sprite));
            }
        }
        out
    }
}

/// A sprite's render mesh in units from its pivot: the importer's Tight mesh, an authored one,
/// else its rect's quad.
fn render_mesh(sprite: &SpriteDef) -> (Vec<[f32; 2]>, Vec<u16>) {
    let ppu = sprite.texture_pixels_per_unit;
    let r = sprite.texture_rect;
    let pivot = [sprite.pivot[0] * r.width, sprite.pivot[1] * r.height];
    if let Some(mesh) = &sprite.mesh
        && !mesh.triangles.is_empty()
    {
        return (mesh.vertices.clone(), mesh.triangles.clone());
    }
    if !sprite.vertices.is_empty() && !sprite.indices.is_empty() {
        let vertices = sprite
            .vertices
            .iter()
            .map(|v| [(v[0] - pivot[0]) / ppu, (v[1] - pivot[1]) / ppu])
            .collect();
        return (vertices, sprite.indices.iter().map(|&i| i as u16).collect());
    }
    let corner = |x: f32, y: f32| [(x - pivot[0]) / ppu, (y - pivot[1]) / ppu];
    (
        vec![
            corner(0.0, r.height),
            corner(r.width, r.height),
            corner(0.0, 0.0),
            corner(r.width, 0.0),
        ],
        vec![0, 1, 2, 2, 1, 3],
    )
}

/// The secondary textures a texture's `.meta` names (its sprite sheet's `secondaryTextures`).
/// Returns `true` only when `text` provably declares no secondary textures without needing a full
/// YAML parse: either `secondaryTextures` never appears at all, or every occurrence is a plain
/// unquoted `secondaryTextures: []` key followed only by spaces/tabs/comment to end of line.
/// Any quoted key, whitespace before `:`, comment/value occurrence, or non-empty value returns
/// `false` so the caller falls back to full YAML parsing.
fn has_only_empty_secondary_textures(text: &str) -> bool {
    let needle = "secondaryTextures";
    let bytes = text.as_bytes();
    let mut offset = 0usize;
    while let Some(rel) = text[offset..].find(needle) {
        let pos = offset + rel;
        let line_start = text[..pos].rfind('\n').map_or(0, |i| i + 1);
        let before = &text[line_start..pos];
        if !before.bytes().all(|b| b == b' ' || b == b'\t') {
            return false;
        }
        let after = &text[pos + needle.len()..];
        let Some(after_colon) = after.strip_prefix(':') else {
            return false;
        };
        let rest_of_line = after_colon
            .split(['\n', '\r'])
            .next()
            .unwrap_or(after_colon);
        let trimmed = rest_of_line.trim_start_matches([' ', '\t']);
        let Some(after_brackets) = trimmed.strip_prefix("[]") else {
            return false;
        };
        let trailing = after_brackets.trim_start_matches([' ', '\t']);
        if !trailing.is_empty() && !trailing.starts_with('#') {
            return false;
        }
        offset = pos + needle.len();
        if offset >= bytes.len() {
            break;
        }
    }
    true
}

fn secondary_guids(meta: &Path) -> Vec<Guid> {
    let Ok(text) = std::fs::read_to_string(meta) else {
        return Vec::new();
    };
    if has_only_empty_secondary_textures(&text) {
        return Vec::new();
    }
    let Ok(value) = unbound_yaml::parse_meta_value(&text) else {
        return Vec::new();
    };
    value
        .get("TextureImporter")
        .and_then(|i| i.get("spriteSheet"))
        .and_then(|s| s.get("secondaryTextures"))
        .and_then(Value::as_seq)
        .into_iter()
        .flatten()
        .filter_map(|t| Guid::parse(t.get("texture")?.get("guid")?.as_str()?))
        .collect()
}

/// The packer's key for a sprite's set of secondary textures (0 without any).
fn secondary_hash(textures: &[unbound_assets::sprite::SecondaryTextureDef], guid: Guid) -> u64 {
    sprite_atlas::secondary_hash(textures.iter().map(|t| t.name.as_str()), guid.0)
}

/// The format part of a page's name: the Editor's for the measured formats, else the Unity
/// TextureFormat number.
fn compression_name(texture: &ImportedTexture) -> String {
    match texture.reported_format() {
        None | Some(4) => "Uncompressed".into(),
        Some(12) => "DXT5|BC3".into(),
        Some(format) => format!("Format{format}"),
    }
}

/// Only the fields of a member texture needed during atlas packing (mip 0 pixels and sprite
/// metadata), discarding mip tails and compressed GPU blocks immediately after import.
struct PackSourceTexture {
    name: String,
    width: u32,
    height: u32,
    format: unbound_assets::texture::TextureFormat,
    sprites: Vec<SpriteDef>,
    mip0: Vec<u8>,
}

/// Only the fields of a secondary texture needed during atlas packing.
struct SecondarySourceTexture {
    name: String,
    width: u32,
    height: u32,
    format: unbound_assets::texture::TextureFormat,
    srgb: bool,
    has_gpu_channel: bool,
    mip0: Vec<u8>,
}

impl AtlasImporter<'_> {
    /// A variant: the master's sprites on the master's pages scaled by `scale` (the importer's
    /// Mitchell filter (matches the Unity 6000.0.71f1 Editor, tests/projects/spriteatlas); the size rounds down, unmeasured for scales
    /// that do not divide it), stored with the variant's own texture settings.
    fn variant(
        &self,
        source: &Path,
        mut packed: PackedAtlas,
        def: &AtlasDefinition,
        master: Guid,
        scale: f32,
    ) -> Result<PackedAtlas> {
        let Some(asset) = self.db.by_guid(master).filter(|a| a.file != source) else {
            packed.warnings.push(format!(
                "variant atlas {}: its master atlas is missing (or itself); it is not packed",
                def.name
            ));
            packed.complete = false;
            return Ok(packed);
        };
        let master = self
            .cache
            .get_or_import(self, &asset.file, &meta_path(&asset.file))
            .with_context(|| format!("packing the master of variant atlas {}", def.name))?;
        if master.master.is_some() {
            packed.warnings.push(format!(
                "variant atlas {}: its master is a variant; it is not packed",
                def.name
            ));
            packed.complete = false;
            return Ok(packed);
        }
        packed.oversize = master.oversize;
        packed.complete = master.complete;
        packed.scale = scale;
        packed.sprites = master.sprites.clone();
        for sprite in &mut packed.sprites {
            sprite.secondary.clear();
        }
        let mut settings = self.textures.settings(&def.texture_meta);
        settings.format_alpha = Some(true);
        if master.pages.iter().any(|p| p.compressed) {
            packed.warnings.push(format!(
                "variant atlas {}: its master's pages are compressed; it scales their decoded \
                 texels (unmeasured)",
                def.name
            ));
        }
        let master_has_secondary = master.pages.iter().any(|p| !p.secondary.is_empty());
        for (i, master_page) in master.pages.iter().enumerate() {
            let page = load_page(self.cache, &master_page.blob)
                .with_context(|| format!("loading page {i} of master atlas {}", master.name))?;
            let (w, h) = (page.width, page.height);
            let size = |v: u32| ((v as f32 * scale) as u32).max(1);
            let (sw, sh) = (size(w), size(h));
            let texels = unbound_assets::texture::resize_pixels(w, h, &page.mips[0].data, sw, sh);
            drop(page);
            let mut page_settings = settings.clone();
            page_settings.max_size = page_settings.max_size.max(sw.max(sh));
            let mut texture =
                unbound_assets::texture::import_pixels(&def.name, sw, sh, texels, page_settings);
            self.textures.store(&mut texture)?;
            if i == 0 && master_has_secondary {
                packed.warnings.push(format!(
                    "variant atlas {}: its master's secondary pages are not scaled (its sprites keep \
                     their own secondary textures)",
                    def.name
                ));
            }
            let name = format!("{}-var-{scale:.2}-#{}", master_page.name, i + 1);
            texture.name = name.clone();
            let compressed = texture.is_compressed();
            let width = texture.width;
            let height = texture.height;
            let blob = self
                .cache
                .put_blob(PAGE_BLOB_KIND, PAGE_BLOB_VERSION, &texture)?;
            drop(texture);
            packed.pages.push(PackedPage {
                name,
                width,
                height,
                uv_size: master_page.uv_size,
                compressed,
                blob,
                secondary: Vec::new(),
            });
        }
        Ok(packed)
    }
}

impl Importer for AtlasImporter<'_> {
    type Output = PackedAtlas;
    const KIND: &'static str = "sprite-atlases";
    // 2: warnings for skipped packables and compressed variant masters.
    // 3: compressed pages keep their block format (the size fallback resolves per page).
    // 4: each packed sprite keeps its name.
    // 5: an atlas tells whether its pack is complete.
    // 6: a variant without a master is not packed (its pack is incomplete).
    // 7: secondary textures are packed into secondary pages.
    // 8: sprites with secondary textures pack by area before their set.
    // 9: secondary-texture packing order hashes property names and texture GUID; variants clear
    //    secondary page bindings; single-channel secondary textures are not packed.
    // 10: atlas entries store metadata and per-page blob keys; page textures load lazily on demand.
    // 11: atlas page blobs encode deferred mobile block format metadata for desktop rendering bypasses.
    // 12: unreadable member textures are warned and skipped instead of aborting the whole atlas.
    const VERSION: u32 = 12;

    fn is_cache_valid(&self, output: &PackedAtlas) -> bool {
        output.pages.iter().all(|page| {
            self.cache.has_blob(PAGE_BLOB_KIND, &page.blob)
                && page
                    .secondary
                    .iter()
                    .all(|sec| self.cache.has_blob(PAGE_BLOB_KIND, &sec.blob))
        })
    }

    fn dependencies(&self, source: &Path) -> Result<Vec<PathBuf>> {
        let bytes = std::fs::read(source)?;
        let meta = std::fs::read_to_string(meta_path(source))
            .ok()
            .and_then(|t| unbound_yaml::parse_meta_value(&t).ok())
            .unwrap_or_default();
        let def = definition(source, &bytes, &meta)?;
        let mut files = Vec::new();
        // A variant packs its master's sprites (one level: a variant of a variant is not packed).
        let mut packables = def.packables.clone();
        if let Some(master) = def.variant.and_then(|(m, _)| self.db.by_guid(m)) {
            files.push(meta_path(&master.file));
            files.push(master.file.clone());
            let master_meta = std::fs::read_to_string(meta_path(&master.file))
                .ok()
                .and_then(|t| unbound_yaml::parse_meta_value(&t).ok())
                .unwrap_or_default();
            if let Ok(master_def) =
                definition(&master.file, &std::fs::read(&master.file)?, &master_meta)
            {
                packables.extend(master_def.packables);
            }
        }
        for (_, file, _) in self.textures(&packables) {
            // The secondary textures the texture's sprites name are packed too.
            for guid in secondary_guids(&meta_path(&file)) {
                if let Some(asset) = self.db.by_guid(guid) {
                    files.push(meta_path(&asset.file));
                    files.push(asset.file.clone());
                }
            }
            files.push(meta_path(&file));
            files.push(file);
        }
        // The skipped packables are reported: adding or removing one changes the result.
        files.extend(
            self.skipped(&def.packables)
                .into_iter()
                .map(|(_, file)| file),
        );
        Ok(files)
    }

    fn options_key(&self) -> String {
        format!(
            "textures{}:{}:{}",
            TextureImporter::VERSION,
            self.textures.options_key(),
            unbound_source_identity::SPRITE_ATLASES,
        )
    }

    fn import(&self, source: &Path, bytes: &[u8], meta: &Value) -> Result<PackedAtlas> {
        let def = definition(source, bytes, meta)?;
        let mut packed = PackedAtlas {
            name: def.name.clone(),
            tag: def.tag.clone(),
            include_in_build: def.include_in_build,
            tight: def.tight,
            master: def.variant.map(|(m, _)| m.0),
            scale: 1.0,
            pages: Vec::new(),
            sprites: Vec::new(),
            oversize: None,
            warnings: Vec::new(),
            complete: true,
        };
        if let Some((master, scale)) = def.variant {
            return self.variant(source, packed, &def, master, scale);
        }
        // A variant without a master has nothing to pack, and its pack is not stored into its
        // file (matches the Unity 6000.0.71f1 Editor, tests/projects/spriteatlaseditor
        // v1wholewritecrlf: such a file is not written at the Play-mode entry).
        if def.variant_without_master {
            packed.warnings.push(format!(
                "variant atlas {}: it has no master atlas; it is not packed",
                def.name
            ));
            packed.complete = false;
            return Ok(packed);
        }
        let skipped = self.skipped(&def.packables);
        if !skipped.is_empty() {
            packed.complete = false;
            packed.warnings.push(format!(
                "atlas {}: packables that are not textures are not packed (their sprites keep their \
                 own textures, and the other sprites are laid out without them): {}",
                def.name,
                skipped
                    .iter()
                    .map(|(path, _)| path.as_str())
                    .collect::<Vec<_>>()
                    .join(", ")
            ));
        }
        if def.alpha_splitting {
            packed.warnings.push(format!(
                "atlas {}: alpha splitting is not made (Android ETC1 builds only)",
                def.name
            ));
        }
        // The member textures, imported as the build target imports them. Deduplicate by GUID
        // within an atlas so multiple sprites from one sheet share a single mip-0 buffer, import
        // distinct textures in parallel, and decode only mip 0 (discarding mip tails and
        // compressed GPU blocks immediately).
        let packable_entries = self.textures(&def.packables);
        let mut unique_sources: Vec<(Guid, PathBuf)> = Vec::new();
        let mut seen_guids: HashSet<Guid> = HashSet::new();
        for (guid, file, _) in &packable_entries {
            if seen_guids.insert(*guid) {
                unique_sources.push((*guid, file.clone()));
            }
        }
        let import_member = |(guid, file): &(Guid, PathBuf)| -> (
            Guid,
            PathBuf,
            Result<std::sync::Arc<PackSourceTexture>>,
        ) {
            let result = (|| -> Result<std::sync::Arc<PackSourceTexture>> {
                let imported = self
                    .cache
                    .get_or_import_shallow(self.textures, file, &meta_path(file))
                    .with_context(|| format!("importing {}", file.display()))?;
                let mip0 = if imported.format == unbound_assets::texture::TextureFormat::Rgba8
                    && !imported.sprites.is_empty()
                {
                    imported
                        .decode_mip0(self.cache)
                        .with_context(|| format!("decoding mip 0 of {}", file.display()))?
                        .map(std::borrow::Cow::into_owned)
                        .unwrap_or_default()
                } else {
                    Vec::new()
                };
                Ok(std::sync::Arc::new(PackSourceTexture {
                    name: imported.name.clone(),
                    width: imported.width,
                    height: imported.height,
                    format: imported.format,
                    sprites: imported.sprites.clone(),
                    mip0,
                }))
            })();
            (*guid, file.clone(), result)
        };
        let loaded_results: Vec<(Guid, PathBuf, Result<std::sync::Arc<PackSourceTexture>>)> =
            if unique_sources.len() >= 2 {
                use rayon::prelude::*;
                unique_sources.par_iter().map(import_member).collect()
            } else {
                unique_sources.iter().map(import_member).collect()
            };
        let mut loaded_textures: HashMap<Guid, std::sync::Arc<PackSourceTexture>> =
            HashMap::with_capacity(unique_sources.len());
        let mut first_member_error: Option<anyhow::Error> = None;
        for (guid, file, res) in loaded_results {
            match res {
                Ok(tex) => {
                    loaded_textures.insert(guid, tex);
                }
                Err(err) => {
                    let label = self
                        .db
                        .by_guid(guid)
                        .map(|a| a.path.clone())
                        .unwrap_or_else(|| file.display().to_string());
                    packed.complete = false;
                    packed.warnings.push(format!(
                        "atlas {}: skipping unreadable texture {label} ({err:#})",
                        def.name
                    ));
                    if first_member_error.is_none() {
                        first_member_error = Some(err);
                    }
                }
            }
        }
        if loaded_textures.is_empty()
            && let Some(err) = first_member_error
        {
            return Err(err);
        }
        let mut textures: Vec<(Guid, std::sync::Arc<PackSourceTexture>, Option<i64>)> =
            Vec::with_capacity(packable_entries.len());
        for (guid, _, sprite) in packable_entries {
            if let Some(texture) = loaded_textures.get(&guid) {
                textures.push((guid, texture.clone(), sprite));
            }
        }
        drop(loaded_textures);
        // The sprites, each once (O(N) deduplication by `(texture_guid, file_id)`).
        let mut chosen: Vec<(usize, usize)> = Vec::new();
        let mut seen_sprites: HashSet<(Guid, i64)> = HashSet::new();
        for (t, (guid, texture, only)) in textures.iter().enumerate() {
            if texture.format != unbound_assets::texture::TextureFormat::Rgba8 {
                if !texture.sprites.is_empty() {
                    packed.complete = false;
                    packed.warnings.push(format!(
                        "atlas {}: the sprites of floating-point texture {} are not packed",
                        def.name, texture.name
                    ));
                }
                continue;
            }
            for (s, sprite) in texture.sprites.iter().enumerate() {
                if only.is_some_and(|id| id != sprite.file_id) {
                    continue;
                }
                if seen_sprites.insert((*guid, sprite.file_id)) {
                    chosen.push((t, s));
                }
            }
        }
        // The sprites' secondary textures, imported as the build target imports them (each texture
        // once): packed into secondary pages laid out as the main pages (matches the Unity
        // 6000.0.71f1 Editor, tests/projects/spriteatlassecondary). A texture that is missing, does
        // not import, or differs in size or kind from its sprite's texture is not packed: the
        // sprite keeps its own for that property.
        if def.secondary_settings {
            packed.warnings.push(format!(
                "atlas {}: its per-property secondary texture settings are not applied (the \
                 secondary pages take the atlas's settings and their textures' colour space)",
                def.name
            ));
        }
        let mut imported: std::collections::HashMap<
            Guid,
            Option<std::sync::Arc<SecondarySourceTexture>>,
        > = std::collections::HashMap::new();
        let mut secondary: Vec<Vec<(String, std::sync::Arc<SecondarySourceTexture>)>> = Vec::new();
        for &(t, s) in &chosen {
            let texture = &textures[t].1;
            let mut own = Vec::new();
            for sec in &texture.sprites[s].secondary_textures {
                let guid = Guid::parse(&sec.guid);
                let found = match guid {
                    Some(guid) => imported
                        .entry(guid)
                        .or_insert_with(|| {
                            let Some(asset) = self.db.by_guid(guid) else {
                                packed.warnings.push(format!(
                                    "atlas {}: secondary texture {} of {} is missing; it is not \
                                     packed",
                                    def.name, sec.name, texture.name
                                ));
                                return None;
                            };
                            match self.cache.get_or_import(
                                self.textures,
                                &asset.file,
                                &meta_path(&asset.file),
                            ) {
                                Ok(texture) => {
                                    let texture = std::sync::Arc::try_unwrap(texture)
                                        .unwrap_or_else(|shared| (*shared).clone());
                                    let has_gpu_channel = texture.gpu_channel().is_some();
                                    let mip0 = if texture.format
                                        == unbound_assets::texture::TextureFormat::Rgba8
                                        && !has_gpu_channel
                                    {
                                        texture
                                            .mips
                                            .into_iter()
                                            .next()
                                            .map(|m| m.data)
                                            .unwrap_or_default()
                                    } else {
                                        Vec::new()
                                    };
                                    Some(std::sync::Arc::new(SecondarySourceTexture {
                                        name: texture.name,
                                        width: texture.width,
                                        height: texture.height,
                                        format: texture.format,
                                        srgb: texture.srgb,
                                        has_gpu_channel,
                                        mip0,
                                    }))
                                }
                                Err(e) => {
                                    packed.warnings.push(format!(
                                        "atlas {}: secondary texture {} does not import ({e:#}); \
                                         it is not packed",
                                        def.name,
                                        asset.file.display()
                                    ));
                                    None
                                }
                            }
                        })
                        .clone(),
                    None => None,
                };
                let Some(found) = found else {
                    // Reported once per texture (when first looked up); an unreadable GUID per sprite.
                    if guid.is_none() {
                        packed.warnings.push(format!(
                            "atlas {}: secondary texture {} of {} names no asset; it is not packed",
                            def.name, sec.name, texture.name
                        ));
                    }
                    continue;
                };
                if found.width != texture.width
                    || found.height != texture.height
                    || found.format != unbound_assets::texture::TextureFormat::Rgba8
                    || found.has_gpu_channel
                {
                    packed.warnings.push(format!(
                        "atlas {}: secondary texture {} ({}) of {} is not the size or an RGBA \
                         byte format of its texture; it is not packed",
                        def.name, sec.name, found.name, texture.name
                    ));
                    continue;
                }
                own.push((sec.name.clone(), found));
            }
            secondary.push(own);
        }
        drop(imported);
        let meshes: Vec<_> = chosen
            .iter()
            .map(|&(t, s)| render_mesh(&textures[t].1.sprites[s]))
            .collect();
        let target_settings = self.textures.settings(&def.texture_meta);
        // The Editor checks the sprites' rects against the page size before packing.
        let needed = sprite_atlas::needed_size(
            chosen.iter().map(|&(t, s)| {
                let r = textures[t].1.sprites[s].texture_rect;
                [r.width, r.height]
            }),
            target_settings.max_size,
        );
        if needed != target_settings.max_size {
            packed.oversize = Some(needed);
            return Ok(packed);
        }
        let settings = PackSettings {
            max_size: target_settings.max_size,
            padding: def.padding,
            block_offset: def.block_offset,
            allow_rotation: def.allow_rotation,
            tight: def.tight,
            // PVRTC needs square textures: iOS's PVRTC formats (TextureImporterFormat 30-33).
            square: matches!(target_settings.explicit_format, Some(30..=33)),
            alpha_dilation: def.alpha_dilation,
        };
        let names: Vec<String> = chosen
            .iter()
            .map(|&(t, s)| textures[t].1.sprites[s].name.clone())
            .collect();
        let inputs: Vec<PackSprite> = chosen
            .iter()
            .zip(&meshes)
            .zip(&names)
            .map(|((&(t, s), (vertices, indices)), name)| {
                let texture = &textures[t].1;
                let sprite = &texture.sprites[s];
                let r = sprite.texture_rect;
                let rect = sprite
                    .texture_rect_bounds
                    .unwrap_or([r.x, r.y, r.width, r.height]);
                let ppu = sprite.texture_pixels_per_unit;
                PackSprite {
                    name,
                    texture_guid: textures[t].0.0,
                    texture: t,
                    secondary_hash: secondary_hash(
                        &textures[t].1.sprites[s].secondary_textures,
                        textures[t].0,
                    ),
                    texture_size: [texture.width, texture.height],
                    rect,
                    uv_transform: [
                        ppu,
                        r.x + sprite.pivot[0] * r.width,
                        ppu,
                        r.y + sprite.pivot[1] * r.height,
                    ],
                    vertices,
                    indices,
                }
            })
            .collect();
        let layout = match sprite_atlas::layout(&inputs, &settings) {
            Ok(layout) => layout,
            Err(sprite_atlas::PackError::Oversize { needed }) => {
                packed.oversize = Some(needed);
                return Ok(packed);
            }
        };
        let hash = blake3::hash(bytes).to_hex();
        let build_page =
            |(page, &[w, h]): (usize, &[u32; 2])| -> Result<(PackedPage, Vec<String>)> {
                let mut page_warnings = Vec::new();
                let texels = layout.page_pixels(page as u32, &settings, |i| {
                    textures[chosen[i].0].1.mip0.as_slice()
                });
                let mut page_settings = target_settings.clone();
                // Pages store alpha whatever their texels (an opaque page is unmeasured).
                page_settings.format_alpha = Some(true);
                page_settings.max_size = page_settings.max_size.max(w.max(h));
                let mut texture = unbound_assets::texture::import_pixels(
                    &def.name,
                    w,
                    h,
                    texels,
                    page_settings.clone(),
                );
                self.textures.store(&mut texture)?;
                let page_name = format!(
                    "sactx-{page}-{w}x{h}-{}-{}-{}",
                    compression_name(&texture),
                    def.name,
                    &hash[..8]
                );
                texture.name = page_name.clone();
                let compressed = texture.is_compressed();
                let width = texture.width;
                let height = texture.height;
                let blob = self
                    .cache
                    .put_blob(PAGE_BLOB_KIND, PAGE_BLOB_VERSION, &texture)?;
                drop(texture);
                // The page's secondary pages, one per shader property its sprites have (in the order
                // the sprites list them); a sprite without one leaves its place empty. A page takes the
                // atlas's settings and the colour space of its first texture (measured: a linear mask
                // makes a linear page, an sRGB texture under `_NormalMap` an sRGB one; textures of
                // both kinds in one page are unmeasured).
                let mut properties: Vec<(&str, bool)> = Vec::new();
                for (i, own) in secondary.iter().enumerate() {
                    if layout.placements[i].page != page as u32 {
                        continue;
                    }
                    for (property, texture) in own {
                        match properties.iter().find(|(p, _)| p == property) {
                        None => properties.push((property, texture.srgb)),
                        Some(&(_, srgb)) if srgb != texture.srgb => page_warnings.push(format!(
                            "atlas {}: the {property} textures of page {page} are not all in one \
                             colour space; the page takes the first's (unmeasured)",
                            def.name
                        )),
                        Some(_) => {}
                    }
                    }
                }
                if !properties.is_empty() && (def.alpha_dilation || page_settings.mipmaps) {
                    page_warnings.push(format!(
                    "atlas {}: its secondary pages are made with {} as its page is (unmeasured: \
                     the fill leaves a normal map's x empty, the mipmaps filter plain texels)",
                    def.name,
                    match (def.alpha_dilation, page_settings.mipmaps) {
                        (true, true) => "alpha dilation and mipmaps",
                        (true, false) => "alpha dilation",
                        _ => "mipmaps",
                    }
                ));
                }
                let mut secondary_pages = Vec::new();
                for (property, srgb) in properties {
                    let texels = layout.page_pixels(page as u32, &settings, |i| {
                        secondary[i]
                            .iter()
                            .find(|(p, _)| p == property)
                            .map_or(&[][..], |(_, t)| t.mip0.as_slice())
                    });
                    let mut own_settings = page_settings.clone();
                    own_settings.srgb = srgb;
                    own_settings.srgb_flag = srgb;
                    let mut texture = unbound_assets::texture::import_pixels(
                        &def.name,
                        w,
                        h,
                        texels,
                        own_settings,
                    );
                    self.textures.store(&mut texture)?;
                    let sec_name = format!("{page_name}{SECONDARY_SEPARATOR}{property}");
                    texture.name = sec_name.clone();
                    let sec_blob =
                        self.cache
                            .put_blob(PAGE_BLOB_KIND, PAGE_BLOB_VERSION, &texture)?;
                    drop(texture);
                    secondary_pages.push(PackedSecondaryPage {
                        property: property.to_string(),
                        name: sec_name,
                        blob: sec_blob,
                    });
                }
                Ok((
                    PackedPage {
                        name: page_name,
                        width,
                        height,
                        uv_size: [w, h],
                        compressed,
                        blob,
                        secondary: secondary_pages,
                    },
                    page_warnings,
                ))
            };
        let page_results: Vec<Result<(PackedPage, Vec<String>)>> = if layout.pages.len() >= 2 {
            use rayon::prelude::*;
            layout
                .pages
                .par_iter()
                .enumerate()
                .map(build_page)
                .collect()
        } else {
            layout.pages.iter().enumerate().map(build_page).collect()
        };
        for res in page_results {
            let (page, page_warnings) = res?;
            packed.pages.push(page);
            packed.warnings.extend(page_warnings);
        }
        for i in sprite_atlas::texture_order(&inputs) {
            let (t, s) = chosen[i];
            let sprite = &textures[t].1.sprites[s];
            let p = layout.placements[i];
            packed.sprites.push(PackedSprite {
                texture: textures[t].0.0,
                file_id: sprite.file_id,
                name: sprite.name.clone(),
                page: p.page,
                texture_rect: layout.texture_rect(i, inputs[i].rect),
                uv_transform: layout.uv_transform(i, inputs[i].uv_transform),
                rotation: p.rotation,
                secondary: secondary[i].iter().map(|(p, _)| p.clone()).collect(),
            });
        }
        Ok(packed)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn write_tga(path: &Path, w: u16, h: u16, rgba: [u8; 4]) {
        let mut bytes = Vec::with_capacity(18 + w as usize * h as usize * 4);
        bytes.extend_from_slice(&[
            0,
            0,
            2,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            0,
            (w & 0xff) as u8,
            (w >> 8) as u8,
            (h & 0xff) as u8,
            (h >> 8) as u8,
            32,
            8,
        ]);
        for _ in 0..w as usize * h as usize {
            bytes.extend_from_slice(&[rgba[2], rgba[1], rgba[0], rgba[3]]);
        }
        std::fs::write(path, bytes).unwrap();
    }

    fn sprite(mesh: Option<unbound_assets::sprite_mesh::SpriteMesh>) -> SpriteDef {
        let mut def: SpriteDef = serde_json::from_value(serde_json::json!({
            "file_id": 21300000, "file_id_source": "Fixed", "name": "S",
            "rect": {"x": 0.0, "y": 0.0, "width": 40.0, "height": 20.0},
            "texture_rect": {"x": 4.0, "y": 6.0, "width": 40.0, "height": 20.0},
            "alignment": 0, "pivot": [0.25, 0.5], "border": [0.0, 0.0, 0.0, 0.0],
            "pixels_per_unit": 100.0, "texture_pixels_per_unit": 100.0, "mesh_type": "Tight",
            "extrude": 1, "generate_physics_shape": false, "outline": [], "physics_shape": [],
            "sprite_id": ""
        }))
        .unwrap();
        def.mesh = mesh;
        def
    }

    #[test]
    fn secondary_sets_key_whole_sets_and_none_packs_first() {
        use unbound_assets::sprite::SecondaryTextureDef as Def;
        let def = |name: &str, guid: &str| Def {
            name: name.into(),
            guid: guid.into(),
        };
        let tex_a = Guid::parse("c66d2bec041d41acb50e331ae0be99be").unwrap();
        let tex_d = Guid::parse("004ce611c288474f8da7ca878b03b9db").unwrap();
        let normal = def("_NormalMap", "11111111111111111111111111111111");
        let mask = def("_MaskTex", "22222222222222222222222222222222");
        // No secondary textures sorts before any set.
        assert_eq!(secondary_hash(&[], tex_a), 0);
        let both = secondary_hash(&[normal.clone(), mask.clone()], tex_a);
        assert!(both > 0);
        // A set is the same whatever order the sprite lists it in.
        assert_eq!(secondary_hash(&[mask.clone(), normal.clone()], tex_a), both);
        // Another texture with the same property set shares the high 32 bits and differs in low 32 bits.
        let both_d = secondary_hash(&[normal.clone(), mask], tex_d);
        assert_eq!(both_d >> 32, both >> 32);
        assert_ne!(both_d, both);
        // One property fewer is another set (different high 32 bits).
        let single = secondary_hash(&[normal], tex_a);
        assert_ne!(single >> 32, both >> 32);
        assert_ne!(single, both);
    }

    #[test]
    fn render_mesh_is_the_import_mesh_or_the_rect_quad() {
        let (vertices, indices) = render_mesh(&sprite(None));
        // The quad in units from the pivot (10, 10): the Editor's quad order.
        assert_eq!(
            vertices,
            [[-0.1, 0.1], [0.3, 0.1], [-0.1, -0.1], [0.3, -0.1]]
        );
        assert_eq!(indices, [0, 1, 2, 2, 1, 3]);
        let mesh = unbound_assets::sprite_mesh::SpriteMesh {
            vertices: vec![[0.0, 0.0], [0.1, 0.0], [0.0, 0.1]],
            uv: vec![[0.0, 0.0]; 3],
            triangles: vec![0, 1, 2],
        };
        assert_eq!(render_mesh(&sprite(Some(mesh.clone()))).0, mesh.vertices);
    }

    #[test]
    fn page_keys_resolve_only_packed_atlases() {
        let root = std::env::temp_dir().join(format!("unbound-atlas-keys-{}", std::process::id()));
        let cache = AssetCache::new(root.join("cache"));
        let set = AtlasSet::default();
        assert!(page(&set, &cache, "0123456789abcdef0123456789abcdef:0").is_err());
        assert!(page(&set, &cache, "not-a-key").is_err());
        let json = to_json(&AtlasSet {
            atlases: Vec::new(),
            cancelled: Some("Packing Error".into()),
            failed: HashSet::new(),
        });
        assert_eq!(json["cancelled"], "Packing Error");
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn skipped_packables_are_reported_and_keyed() {
        let root =
            std::env::temp_dir().join(format!("unbound-atlas-skipped-{}", std::process::id()));
        let assets = root.join("Assets");
        std::fs::create_dir_all(assets.join("F/Nested")).unwrap();
        let meta = |path: &Path, guid: &str| {
            std::fs::write(
                format!("{}.meta", path.display()),
                format!("fileFormatVersion: 2\nguid: {guid}\n"),
            )
            .unwrap()
        };
        meta(&assets.join("F"), "f0000000000000000000000000000000");
        meta(&assets.join("F/Nested"), "f1000000000000000000000000000000");
        std::fs::write(assets.join("F/a.png"), b"").unwrap();
        meta(&assets.join("F/a.png"), "a0000000000000000000000000000000");
        let atlas = assets.join("A.spriteatlas");
        std::fs::write(&atlas, "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: A\n  m_EditorData:\n    packables:\n    - {fileID: 102900000, guid: f0000000000000000000000000000000, type: 3}\n").unwrap();
        meta(&atlas, "c0000000000000000000000000000000");
        let textures = TextureImporter::default();
        let cache = AssetCache::new(root.join("cache"));
        let scan = || {
            AssetDb::scan(&[unbound_project::assetdb::Root {
                dir: &assets,
                virtual_path: "Assets".into(),
            }])
        };
        let db = scan();
        let importer = AtlasImporter {
            db: &db,
            textures: &textures,
            cache: &cache,
        };
        let before = importer.dependencies(&atlas).unwrap();
        assert!(before.iter().any(|p| p.ends_with("a.png")));
        // A scripted importer's file in the folder: reported, and part of the key.
        std::fs::write(assets.join("F/Nested/b.psb"), b"").unwrap();
        meta(
            &assets.join("F/Nested/b.psb"),
            "b0000000000000000000000000000000",
        );
        let db = scan();
        let importer = AtlasImporter {
            db: &db,
            textures: &textures,
            cache: &cache,
        };
        let skipped = importer.skipped(&[(
            Guid::parse("f0000000000000000000000000000000").unwrap(),
            102900000,
        )]);
        assert_eq!(
            skipped.iter().map(|(p, _)| p.as_str()).collect::<Vec<_>>(),
            ["Assets/F/Nested/b.psb"]
        );
        let after = importer.dependencies(&atlas).unwrap();
        assert!(after.iter().any(|p| p.ends_with("b.psb")) && after.len() == before.len() + 1);
        std::fs::remove_dir_all(&root).ok();
    }

    #[test]
    fn a_pack_that_leaves_packables_out_is_incomplete() {
        let root =
            std::env::temp_dir().join(format!("unbound-atlas-incomplete-{}", std::process::id()));
        let assets = root.join("Assets");
        std::fs::create_dir_all(assets.join("F")).unwrap();
        std::fs::create_dir_all(assets.join("E")).unwrap();
        let meta = |path: &Path, guid: &str| {
            std::fs::write(
                format!("{}.meta", path.display()),
                format!("fileFormatVersion: 2\nguid: {guid}\n"),
            )
            .unwrap()
        };
        meta(&assets.join("F"), "f0000000000000000000000000000000");
        meta(&assets.join("E"), "e0000000000000000000000000000000");
        std::fs::write(assets.join("F/b.psb"), b"").unwrap();
        meta(&assets.join("F/b.psb"), "b0000000000000000000000000000000");
        let atlas = |name: &str, folder: &str, guid: &str| {
            let file = assets.join(format!("{name}.spriteatlas"));
            std::fs::write(&file, format!("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: {name}\n  m_EditorData:\n    packables:\n    - {{fileID: 102900000, guid: {folder}, type: 3}}\n")).unwrap();
            meta(&file, guid);
            file
        };
        let scripted = atlas(
            "S",
            "f0000000000000000000000000000000",
            "c0000000000000000000000000000000",
        );
        let empty = atlas(
            "N",
            "e0000000000000000000000000000000",
            "d0000000000000000000000000000000",
        );
        let db = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let textures = TextureImporter::default();
        let cache = AssetCache::new(root.join("cache"));
        let importer = AtlasImporter {
            db: &db,
            textures: &textures,
            cache: &cache,
        };
        let import = |file: &Path| {
            let bytes = std::fs::read(file).unwrap();
            let meta =
                unbound_yaml::parse_value(&std::fs::read_to_string(meta_path(file)).unwrap())
                    .unwrap();
            importer.import(file, &bytes, &meta).unwrap()
        };
        // A scripted importer's file left out: incomplete; nothing to pack: complete.
        assert!(!import(&scripted).complete);
        assert!(import(&empty).complete);
        // A variant without a master: not packed, incomplete (its pack is not stored).
        let orphan = assets.join("V.spriteatlas");
        std::fs::write(&orphan, "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: V\n  m_EditorData:\n    variantMultiplier: 2\n    packables: []\n  m_MasterAtlas: {fileID: 0}\n  m_IsVariant: 1\n").unwrap();
        meta(&orphan, "a1000000000000000000000000000000");
        let packed = import(&orphan);
        assert!(!packed.complete);
        assert!(
            packed
                .warnings
                .iter()
                .any(|w| w.contains("has no master atlas")),
            "{:?}",
            packed.warnings
        );
        std::fs::remove_dir_all(&root).ok();
    }

    #[test]
    fn atlas_set_merge_replaces_matching_guid_and_preserves_others() {
        let g1 = Guid::parse("10000000000000000000000000000001").unwrap();
        let g2 = Guid::parse("20000000000000000000000000000002").unwrap();
        let g3 = Guid::parse("30000000000000000000000000000003").unwrap();
        let make = |name: &str| PackedAtlas {
            name: name.into(),
            tag: name.into(),
            include_in_build: true,
            tight: true,
            master: None,
            scale: 1.0,
            pages: Vec::new(),
            sprites: Vec::new(),
            oversize: None,
            warnings: Vec::new(),
            complete: true,
        };
        let mut set = AtlasSet {
            atlases: vec![(g1, make("A")), (g2, make("B"))],
            cancelled: None,
            failed: HashSet::new(),
        };
        let update = AtlasSet {
            atlases: vec![(g2, make("B-updated")), (g3, make("C"))],
            cancelled: None,
            failed: HashSet::new(),
        };
        set.merge(&update);
        assert_eq!(set.atlases.len(), 3);
        assert_eq!(set.atlases[0].1.name, "A");
        assert_eq!(set.atlases[1].1.name, "B-updated");
        assert_eq!(set.atlases[2].1.name, "C");

        // A cancelled pack leaves the existing set untouched.
        let cancelled = AtlasSet {
            atlases: vec![(g1, make("A-bad"))],
            cancelled: Some("oversize".into()),
            failed: HashSet::new(),
        };
        set.merge(&cancelled);
        assert_eq!(set.atlases[0].1.name, "A");
    }

    #[test]
    fn secondary_textures_dependencies_pages_warnings_and_variant_clearing() {
        let root =
            std::env::temp_dir().join(format!("unbound-atlas-secondary-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let assets = root.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let sprite_meta = |guid: &str, name: &str, w: u32, h: u32, secs: &[(&str, &str)]| {
            let mut sec_yaml = String::new();
            if secs.is_empty() {
                sec_yaml.push_str("    secondaryTextures: []\n");
            } else {
                sec_yaml.push_str("    secondaryTextures:\n");
                for (prop, sguid) in secs {
                    sec_yaml.push_str(&format!(
                        "    - name: {prop}\n      texture: {{fileID: 2800000, guid: {sguid}, type: 3}}\n"
                    ));
                }
            }
            format!(
                "fileFormatVersion: 2\nguid: {guid}\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  isReadable: 1\n  textureCompression: 0\n  spritePixelsToUnits: 100\n  spriteSheet:\n    sprites:\n    - name: {name}\n      rect:\n        x: 0\n        y: 0\n        width: {w}\n        height: {h}\n      alignment: 0\n      pivot: {{x: 0.5, y: 0.5}}\n      internalID: 21300000\n{sec_yaml}"
            )
        };
        let tex_meta = |guid: &str, texture_type: i32, explicit_format: Option<i32>| {
            let platform = match explicit_format {
                Some(fmt) => format!(
                    "  platformSettings:\n  - buildTarget: Standalone\n    textureFormat: {fmt}\n    overridden: 1\n"
                ),
                None => String::new(),
            };
            format!(
                "fileFormatVersion: 2\nguid: {guid}\nTextureImporter:\n  textureType: {texture_type}\n  isReadable: 1\n  textureCompression: 0\n{platform}"
            )
        };

        let g_main = "11111111111111111111111111111111";
        let g_norm = "22222222222222222222222222222222";
        let g_wrong_size = "33333333333333333333333333333333";
        let g_alpha8 = "44444444444444444444444444444444";
        let g_missing = "55555555555555555555555555555555";
        let g_atlas = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        let g_var = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        write_tga(&assets.join("Main.tga"), 8, 8, [255, 255, 255, 255]);
        std::fs::write(
            assets.join("Main.tga.meta"),
            sprite_meta(
                g_main,
                "Main",
                8,
                8,
                &[
                    ("_NormalMap", g_norm),
                    ("_WrongSize", g_wrong_size),
                    ("_SingleChan", g_alpha8),
                    ("_Missing", g_missing),
                    ("_BadGuid", "not-a-guid"),
                ],
            ),
        )
        .unwrap();
        write_tga(&assets.join("Norm.tga"), 8, 8, [128, 128, 255, 255]);
        std::fs::write(assets.join("Norm.tga.meta"), tex_meta(g_norm, 0, None)).unwrap();
        write_tga(&assets.join("WrongSize.tga"), 4, 4, [10, 20, 30, 255]);
        std::fs::write(
            assets.join("WrongSize.tga.meta"),
            tex_meta(g_wrong_size, 0, None),
        )
        .unwrap();
        write_tga(&assets.join("Alpha8.tga"), 8, 8, [255, 255, 255, 200]);
        // TextureImporterFormat::Alpha8 = 1 (one-channel GPU format).
        std::fs::write(
            assets.join("Alpha8.tga.meta"),
            tex_meta(g_alpha8, 0, Some(1)),
        )
        .unwrap();

        let atlas = assets.join("M.spriteatlas");
        std::fs::write(
            &atlas,
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: M\n  m_EditorData:\n    textureSettings:\n      readable: 1\n      textureCompression: 0\n    packingSettings:\n      padding: 2\n      enableRotation: 0\n      enableTightPacking: 0\n    packables:\n    - {{fileID: 2800000, guid: {g_main}, type: 3}}\n    secondaryTextureSettings:\n      _NormalMap:\n        sRGB: 0\n    bindAsDefault: 1\n  m_MasterAtlas: {{fileID: 0}}\n  m_Tag: M\n  m_IsVariant: 0\n"
            ),
        )
        .unwrap();
        std::fs::write(
            assets.join("M.spriteatlas.meta"),
            format!("fileFormatVersion: 2\nguid: {g_atlas}\n"),
        )
        .unwrap();

        let variant = assets.join("V.spriteatlas");
        std::fs::write(
            &variant,
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: V\n  m_EditorData:\n    textureSettings:\n      readable: 1\n      textureCompression: 0\n    variantMultiplier: 0.5\n    bindAsDefault: 1\n  m_MasterAtlas: {{fileID: 687078895, guid: {g_atlas}, type: 2}}\n  m_Tag: M\n  m_IsVariant: 1\n"
            ),
        )
        .unwrap();
        std::fs::write(
            assets.join("V.spriteatlas.meta"),
            format!("fileFormatVersion: 2\nguid: {g_var}\n"),
        )
        .unwrap();

        let db = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let textures = TextureImporter::default();
        let cache = AssetCache::new(root.join("cache"));
        let importer = AtlasImporter {
            db: &db,
            textures: &textures,
            cache: &cache,
        };

        // secondary_guids + dependencies() include secondary textures and their .meta files.
        let sguids = secondary_guids(&assets.join("Main.tga.meta"));
        assert!(sguids.contains(&Guid::parse(g_norm).unwrap()));
        let deps = importer.dependencies(&atlas).unwrap();
        assert!(deps.iter().any(|p| p.ends_with("Norm.tga")));
        assert!(deps.iter().any(|p| p.ends_with("Norm.tga.meta")));

        // Import master: _NormalMap packs; wrong size, single-channel, missing, bad GUID, and
        // secondary_settings each emit warnings.
        let bytes = std::fs::read(&atlas).unwrap();
        let meta = unbound_yaml::parse_value(&std::fs::read_to_string(meta_path(&atlas)).unwrap())
            .unwrap();
        let packed = importer.import(&atlas, &bytes, &meta).unwrap();
        assert_eq!(packed.sprites.len(), 1);
        assert_eq!(packed.sprites[0].secondary, ["_NormalMap"]);
        assert_eq!(packed.pages.len(), 1);
        assert_eq!(packed.pages[0].secondary.len(), 1);
        assert_eq!(packed.pages[0].secondary[0].property, "_NormalMap");
        let has_warn = |needle: &str| packed.warnings.iter().any(|w| w.contains(needle));
        assert!(has_warn("per-property secondary texture settings"));
        assert!(has_warn("_Missing"));
        assert!(has_warn("_BadGuid"));
        assert!(has_warn("_WrongSize"));
        assert!(has_warn("_SingleChan"));

        // page() resolves `?property` for packed secondary pages and errors for unknown ones.
        let set = AtlasSet {
            atlases: vec![(Guid::parse(g_atlas).unwrap(), packed)],
            cancelled: None,
            failed: HashSet::new(),
        };
        let main_tex = page(&set, &cache, &format!("{g_atlas}:0")).unwrap();
        assert_eq!(main_tex.width, set.atlases[0].1.pages[0].width);
        let sec_tex = page(&set, &cache, &format!("{g_atlas}:0?_NormalMap")).unwrap();
        assert_eq!(sec_tex.name, set.atlases[0].1.pages[0].secondary[0].name);
        assert!(page(&set, &cache, &format!("{g_atlas}:0?_NoSuchProp")).is_err());

        // Variant clears sprites' secondary bindings and warns that secondary pages are not scaled.
        let vbytes = std::fs::read(&variant).unwrap();
        let vmeta =
            unbound_yaml::parse_value(&std::fs::read_to_string(meta_path(&variant)).unwrap())
                .unwrap();
        let vpacked = importer.import(&variant, &vbytes, &vmeta).unwrap();
        assert_eq!(vpacked.pages.len(), 1);
        assert!(vpacked.pages[0].secondary.is_empty());
        assert_eq!(vpacked.sprites.len(), 1);
        assert!(vpacked.sprites[0].secondary.is_empty());
        assert!(
            vpacked
                .warnings
                .iter()
                .any(|w| w.contains("secondary pages are not scaled"))
        );

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn lazy_pages_reload_missing_blobs_and_invalidate_on_source_change() {
        let root = std::env::temp_dir().join(format!("unbound-atlas-lazy-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let assets = root.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let g_tex = "12121212121212121212121212121212";
        let g_sec = "34343434343434343434343434343434";
        let g_atlas = "56565656565656565656565656565656";
        let g_var = "78787878787878787878787878787878";

        write_tga(&assets.join("Icon.tga"), 8, 8, [200, 40, 20, 255]);
        std::fs::write(
            assets.join("Icon.tga.meta"),
            format!(
                "fileFormatVersion: 2\nguid: {g_tex}\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  isReadable: 1\n  textureCompression: 0\n  spritePixelsToUnits: 100\n  spriteSheet:\n    sprites:\n    - name: Icon\n      rect:\n        x: 0\n        y: 0\n        width: 8\n        height: 8\n      alignment: 0\n      pivot: {{x: 0.5, y: 0.5}}\n      internalID: 21300000\n    secondaryTextures:\n    - name: _MaskTex\n      texture: {{fileID: 2800000, guid: {g_sec}, type: 3}}\n"
            ),
        )
        .unwrap();
        write_tga(&assets.join("Mask.tga"), 8, 8, [10, 220, 30, 255]);
        std::fs::write(
            assets.join("Mask.tga.meta"),
            format!("fileFormatVersion: 2\nguid: {g_sec}\nTextureImporter:\n  textureType: 0\n  isReadable: 1\n  textureCompression: 0\n"),
        )
        .unwrap();
        std::fs::write(
            assets.join("Master.spriteatlas"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: Master\n  m_EditorData:\n    textureSettings:\n      readable: 1\n      textureCompression: 0\n    packingSettings:\n      padding: 2\n      enableRotation: 0\n      enableTightPacking: 0\n    packables:\n    - {{fileID: 2800000, guid: {g_tex}, type: 3}}\n    bindAsDefault: 1\n  m_MasterAtlas: {{fileID: 0}}\n  m_Tag: Master\n  m_IsVariant: 0\n"
            ),
        )
        .unwrap();
        std::fs::write(
            assets.join("Master.spriteatlas.meta"),
            format!("fileFormatVersion: 2\nguid: {g_atlas}\n"),
        )
        .unwrap();
        std::fs::write(
            assets.join("Var.spriteatlas"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: Var\n  m_EditorData:\n    textureSettings:\n      readable: 1\n      textureCompression: 0\n    variantMultiplier: 0.5\n    bindAsDefault: 1\n  m_MasterAtlas: {{fileID: 687078895, guid: {g_atlas}, type: 2}}\n  m_Tag: Master\n  m_IsVariant: 1\n"
            ),
        )
        .unwrap();
        std::fs::write(
            assets.join("Var.spriteatlas.meta"),
            format!("fileFormatVersion: 2\nguid: {g_var}\n"),
        )
        .unwrap();

        let db = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let textures = TextureImporter::default();
        let cache = AssetCache::new(root.join("cache"));
        let paths = vec![
            "Assets/Master.spriteatlas".to_string(),
            "Assets/Var.spriteatlas".to_string(),
        ];

        // Pack and verify metadata-only AtlasSet + lazy loading of main, secondary, and variant pages.
        let set = pack_all(&paths, &db, &textures, &cache);
        assert!(set.cancelled.is_none());
        assert_eq!(set.atlases.len(), 2);
        let json = to_json(&set);
        assert_eq!(json["atlases"].as_array().unwrap().len(), 2);

        let master_page = page(&set, &cache, &format!("{g_atlas}:0")).unwrap();
        assert_eq!(&master_page.mips[0].data[..4], &[200, 40, 20, 255]);
        let sec_page = page(&set, &cache, &format!("{g_atlas}:0?_MaskTex")).unwrap();
        assert_eq!(&sec_page.mips[0].data[..4], &[10, 220, 30, 255]);
        let var_page = page(&set, &cache, &format!("{g_var}:0")).unwrap();
        assert_eq!(var_page.width, master_page.width / 2);
        assert_eq!(var_page.height, master_page.height / 2);

        // Missing/invalid page indices and secondary properties fail cleanly.
        assert!(page(&set, &cache, &format!("{g_atlas}:9")).is_err());
        assert!(page(&set, &cache, &format!("{g_atlas}:0?_Missing")).is_err());
        assert!(load_page(&cache, "not-a-valid-blob-key").is_err());

        // Deleting a page blob on disk causes load failure on the old handle, while re-packing
        // detects the missing auxiliary blob via `is_cache_valid` and restores it.
        let blob_key = set.atlases[0].1.pages[0].blob.clone();
        let blob_file = root
            .join("cache")
            .join(PAGE_BLOB_KIND)
            .join(&blob_key[..2])
            .join(format!("{blob_key}.bin"));
        assert!(blob_file.is_file());
        std::fs::remove_file(&blob_file).unwrap();
        assert!(page(&set, &cache, &format!("{g_atlas}:0")).is_err());

        let repacked = pack_all(&paths, &db, &textures, &cache);
        assert!(blob_file.is_file());
        let restored = page(&repacked, &cache, &format!("{g_atlas}:0")).unwrap();
        assert_eq!(&restored.mips[0].data[..4], &[200, 40, 20, 255]);

        // Updating the source texture invalidates the atlas cache entry and yields new page pixels.
        write_tga(&assets.join("Icon.tga"), 8, 8, [15, 35, 240, 255]);
        let updated = pack_all(&paths, &db, &textures, &cache);
        assert_ne!(updated.atlases[0].1.pages[0].blob, blob_key);
        let updated_page = page(&updated, &cache, &format!("{g_atlas}:0")).unwrap();
        assert_eq!(&updated_page.mips[0].data[..4], &[15, 35, 240, 255]);

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn pack_all_bounded_concurrency_is_deterministic_and_cancels_on_oversize() {
        let root = std::env::temp_dir().join(format!("unbound-atlas-conc-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let assets = root.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let mut paths = Vec::new();
        for i in 0..6u8 {
            let t_guid = format!("{:032x}", 0x1000u128 + i as u128);
            let a_guid = format!("{:032x}", 0x2000u128 + i as u128);
            let t_path = assets.join(format!("T{i}.tga"));
            write_tga(&t_path, 8, 8, [20 * (i + 1), 100, 180, 255]);
            std::fs::write(
                format!("{}.meta", t_path.display()),
                format!(
                    "fileFormatVersion: 2\nguid: {t_guid}\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  isReadable: 1\n  textureCompression: 0\n  spritePixelsToUnits: 100\n  spriteSheet:\n    sprites:\n    - name: T{i}\n      rect:\n        x: 0\n        y: 0\n        width: 8\n        height: 8\n      alignment: 0\n      pivot: {{x: 0.5, y: 0.5}}\n      internalID: 21300000\n"
                ),
            )
            .unwrap();
            let a_path = assets.join(format!("A{i}.spriteatlas"));
            std::fs::write(
                &a_path,
                format!(
                    "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: A{i}\n  m_EditorData:\n    textureSettings:\n      readable: 1\n      textureCompression: 0\n    packingSettings:\n      padding: 2\n      enableRotation: 0\n      enableTightPacking: 0\n    packables:\n    - {{fileID: 2800000, guid: {t_guid}, type: 3}}\n    bindAsDefault: 1\n  m_MasterAtlas: {{fileID: 0}}\n  m_Tag: A{i}\n  m_IsVariant: 0\n"
                ),
            )
            .unwrap();
            std::fs::write(
                format!("{}.meta", a_path.display()),
                format!("fileFormatVersion: 2\nguid: {a_guid}\n"),
            )
            .unwrap();
            paths.push(format!("Assets/A{i}.spriteatlas"));
        }

        // Concurrency helper stays bounded and handles edge sizes cleanly.
        assert_eq!(pack_concurrency(0), 0);
        assert_eq!(pack_concurrency(1), 1);
        assert!((1..=MAX_PACK_CONCURRENCY).contains(&pack_concurrency(6)));

        let db = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let textures = TextureImporter::default();
        let cache = AssetCache::new(root.join("cache"));

        let cold = pack_all(&paths, &db, &textures, &cache);
        let warm = pack_all(&paths, &db, &textures, &cache);
        assert!(cold.cancelled.is_none());
        assert_eq!(cold.atlases.len(), 6);
        assert_eq!(to_json(&cold), to_json(&warm));
        let names: Vec<_> = cold.atlases.iter().map(|(_, a)| a.name.as_str()).collect();
        assert_eq!(names, ["A0", "A1", "A2", "A3", "A4", "A5"]);

        // An oversize atlas cancels every atlas in the batch with the Editor's message.
        let big_tex_guid = "30000000000000000000000000000001";
        let big_atlas_guid = "30000000000000000000000000000002";
        write_tga(&assets.join("Big.tga"), 64, 64, [255, 0, 0, 255]);
        std::fs::write(
            assets.join("Big.tga.meta"),
            format!(
                "fileFormatVersion: 2\nguid: {big_tex_guid}\nTextureImporter:\n  textureType: 8\n  spriteMode: 1\n  isReadable: 1\n  textureCompression: 0\n  spritePixelsToUnits: 100\n  spriteSheet:\n    sprites:\n    - name: Big\n      rect:\n        x: 0\n        y: 0\n        width: 64\n        height: 64\n      alignment: 0\n      pivot: {{x: 0.5, y: 0.5}}\n      internalID: 21300000\n"
            ),
        )
        .unwrap();
        std::fs::write(
            assets.join("Over.spriteatlas"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: Over\n  m_EditorData:\n    platformSettings:\n    - m_BuildTarget: DefaultTexturePlatform\n      m_MaxTextureSize: 32\n      m_TextureCompression: 0\n    textureSettings:\n      readable: 1\n    packingSettings:\n      padding: 2\n      enableRotation: 0\n      enableTightPacking: 0\n    packables:\n    - {{fileID: 2800000, guid: {big_tex_guid}, type: 3}}\n    bindAsDefault: 1\n  m_MasterAtlas: {{fileID: 0}}\n  m_Tag: Over\n  m_IsVariant: 0\n"
            ),
        )
        .unwrap();
        std::fs::write(
            assets.join("Over.spriteatlas.meta"),
            format!("fileFormatVersion: 2\nguid: {big_atlas_guid}\n"),
        )
        .unwrap();
        paths.push("Assets/Over.spriteatlas".to_string());
        let db = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let cancelled = pack_all(&paths, &db, &textures, &cache);
        assert!(cancelled.atlases.is_empty());
        assert!(
            cancelled
                .cancelled
                .as_deref()
                .is_some_and(|m| m.contains("Sprite Atlas (Over)") && m.contains("64")),
            "{:?}",
            cancelled.cancelled
        );

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn lazy_atlas_index_maps_v1_v2_variants_and_packs_only_referenced_atlases() {
        let root = std::env::temp_dir().join(format!(
            "unbound-atlas-lazy-index-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let assets = root.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();
        let meta = |path: &Path, guid: &str, extra: &str| {
            std::fs::write(
                format!("{}.meta", path.display()),
                format!("fileFormatVersion: 2\nguid: {guid}\n{extra}"),
            )
            .unwrap()
        };
        let sprite_meta = "TextureImporter:\n  spriteMode: 1\n  textureType: 8\n  isReadable: 1\n  mipmapEnabled: 0\n  textureCompression: 0\n";
        let t1 = "11111111111111111111111111111111";
        let t2 = "22222222222222222222222222222222";
        let t3 = "33333333333333333333333333333333";
        write_tga(&assets.join("t1.tga"), 16, 16, [255, 0, 0, 255]);
        meta(&assets.join("t1.tga"), t1, sprite_meta);
        write_tga(&assets.join("t2.tga"), 16, 16, [0, 255, 0, 255]);
        meta(&assets.join("t2.tga"), t2, sprite_meta);
        // Deliberately write a corrupt image for t3 (only referenced by unused V2 atlas):
        // building the index and packing used atlases must never decode t3.
        std::fs::write(assets.join("t3.tga"), b"not-a-valid-image").unwrap();
        meta(&assets.join("t3.tga"), t3, sprite_meta);

        let g_v1 = "a1000000000000000000000000000001";
        let g_v2_used = "a2000000000000000000000000000002";
        let g_v2_var = "a3000000000000000000000000000003";
        let g_v2_unused = "a4000000000000000000000000000004";

        std::fs::write(
            assets.join("V1.spriteatlas"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &1\nSpriteAtlas:\n  m_Name: V1\n  m_EditorData:\n    textureSettings:\n      readable: 1\n      textureCompression: 0\n    packingSettings:\n      padding: 2\n      enableRotation: 0\n      enableTightPacking: 0\n    packables:\n    - {{fileID: 2800000, guid: {t1}, type: 3}}\n    bindAsDefault: 1\n  m_MasterAtlas: {{fileID: 0}}\n  m_Tag: V1\n  m_IsVariant: 0\n"
            ),
        )
        .unwrap();
        meta(&assets.join("V1.spriteatlas"), g_v1, "");

        let v2_meta = "SpriteAtlasImporter:\n  platformSettings: []\n  textureSettings:\n    readable: 1\n    textureCompression: 0\n  packingSettings:\n    padding: 2\n    enableRotation: 0\n    enableTightPacking: 0\n  bindAsDefault: 1\n";
        std::fs::write(
            assets.join("UsedV2.spriteatlasv2"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!612988286 &1\nSpriteAtlasAsset:\n  m_Name: UsedV2\n  m_ImporterData:\n    packables:\n    - {{fileID: 2800000, guid: {t2}, type: 3}}\n  m_MasterAtlas: {{fileID: 0}}\n  m_IsVariant: 0\n"
            ),
        )
        .unwrap();
        meta(&assets.join("UsedV2.spriteatlasv2"), g_v2_used, v2_meta);

        std::fs::write(
            assets.join("VarV2.spriteatlasv2"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!612988286 &1\nSpriteAtlasAsset:\n  m_Name: VarV2\n  m_ImporterData:\n    packables: []\n  m_MasterAtlas: {{fileID: 612988286, guid: {g_v2_used}, type: 2}}\n  m_IsVariant: 1\n"
            ),
        )
        .unwrap();
        meta(
            &assets.join("VarV2.spriteatlasv2"),
            g_v2_var,
            &format!("{v2_meta}  variantMultiplier: 0.5\n"),
        );

        std::fs::write(
            assets.join("UnusedV2.spriteatlasv2"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!612988286 &1\nSpriteAtlasAsset:\n  m_Name: UnusedV2\n  m_ImporterData:\n    packables:\n    - {{fileID: 2800000, guid: {t3}, type: 3}}\n  m_MasterAtlas: {{fileID: 0}}\n  m_IsVariant: 0\n"
            ),
        )
        .unwrap();
        meta(&assets.join("UnusedV2.spriteatlasv2"), g_v2_unused, v2_meta);

        let db = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let all_paths = vec![
            "Assets/V1.spriteatlas".to_string(),
            "Assets/UsedV2.spriteatlasv2".to_string(),
            "Assets/VarV2.spriteatlasv2".to_string(),
            "Assets/UnusedV2.spriteatlasv2".to_string(),
        ];
        let index = build_index(&all_paths, &db);
        assert_eq!(index.atlases.len(), 4);
        assert_eq!(index.v1_guids, vec![Guid::parse(g_v1).unwrap()]);

        // Loading t2 discovers BOTH its master UsedV2 and its variant VarV2, never UnusedV2.
        let t2_set: HashSet<Guid> = [Guid::parse(t2).unwrap()].into_iter().collect();
        let refs = index.referenced_by(&t2_set);
        assert!(refs.contains(&Guid::parse(g_v2_used).unwrap()));
        assert!(refs.contains(&Guid::parse(g_v2_var).unwrap()));
        assert!(!refs.contains(&Guid::parse(g_v2_unused).unwrap()));

        // Packing only referenced atlases succeeds without ever touching UnusedV2's corrupt t3.
        let cache = AssetCache::new(root.join("cache"));
        let textures = TextureImporter::default();
        let mut set = AtlasSet::default();
        let v1_paths = index.expand_paths(index.v1_guids.iter().copied(), |g| set.contains(g));
        set.merge_play_mode(pack_all(&v1_paths, &db, &textures, &cache));
        assert!(set.contains(Guid::parse(g_v1).unwrap()));
        assert!(!set.contains(Guid::parse(g_v2_used).unwrap()));
        assert!(!set.contains(Guid::parse(g_v2_unused).unwrap()));

        let var_only = vec![Guid::parse(g_v2_var).unwrap()];
        let expanded = index.expand_paths(var_only, |g| set.contains(g));
        // Requesting only the variant expands to include its master first.
        assert_eq!(
            expanded,
            vec!["Assets/UsedV2.spriteatlasv2", "Assets/VarV2.spriteatlasv2"]
        );
        set.merge_play_mode(pack_all(&expanded, &db, &textures, &cache));
        assert!(set.contains(Guid::parse(g_v2_used).unwrap()));
        assert!(set.contains(Guid::parse(g_v2_var).unwrap()));
        assert!(!set.contains(Guid::parse(g_v2_unused).unwrap()));

        // Packing an invalid V2 atlas (corrupt texture) records it as failed so lazy callers do
        // not re-attempt it, while leaving already-packed V2 atlases intact.
        let unused_guid = Guid::parse(g_v2_unused).unwrap();
        let unused_paths = index.expand_paths([unused_guid], |g| set.is_resolved(g));
        set.merge_play_mode(pack_all(&unused_paths, &db, &textures, &cache));
        assert!(set.cancelled.is_none());
        assert!(set.is_resolved(unused_guid));
        assert!(!set.contains(unused_guid));
        assert!(set.contains(Guid::parse(g_v2_used).unwrap()));
        assert!(
            index
                .expand_paths([unused_guid], |g| set.is_resolved(g))
                .is_empty()
        );

        // A V2 atlas with an oversize sprite fails individually without wiping already-packed V2 atlases.
        let g_v2_over = "66666666666666666666666666666666";
        std::fs::write(
            assets.join("OverV2.spriteatlasv2"),
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!612988286 &1\nSpriteAtlasAsset:\n  m_Name: OverV2\n  m_ImporterData:\n    packables:\n    - {{fileID: 2800000, guid: {t2}, type: 3}}\n  m_MasterAtlas: {{fileID: 0}}\n  m_IsVariant: 0\n"
            ),
        )
        .unwrap();
        let over_v2_meta = "SpriteAtlasImporter:\n  textureSettings:\n    maxTextureSize: 8\n    readable: 1\n    textureCompression: 0\n  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    maxTextureSize: 8\n    textureCompression: 0\n  packingSettings:\n    padding: 2\n    enableRotation: 0\n    enableTightPacking: 0\n  bindAsDefault: 1\n";
        meta(
            &assets.join("OverV2.spriteatlasv2"),
            g_v2_over,
            over_v2_meta,
        );
        let db2 = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        set.merge_play_mode(pack_all(
            &["Assets/OverV2.spriteatlasv2".to_string()],
            &db2,
            &textures,
            &cache,
        ));
        let over_guid = Guid::parse(g_v2_over).unwrap();
        assert!(set.cancelled.is_none());
        assert!(set.is_resolved(over_guid));
        assert!(!set.contains(over_guid));
        assert!(set.contains(Guid::parse(g_v2_used).unwrap()));
        assert!(set.contains(Guid::parse(g_v2_var).unwrap()));

        // V1 oversize cancellation clears previously merged Play-mode atlases.
        set.merge_play_mode(AtlasSet {
            atlases: Vec::new(),
            cancelled: Some("Packing Error: oversize".into()),
            failed: HashSet::new(),
        });
        assert!(set.cancelled.is_some());
        assert!(set.atlases.is_empty());

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn secondary_guids_fast_path_handles_unusual_yaml_formatting() {
        let root = std::env::temp_dir().join(format!(
            "unbound-secondary-guids-test-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&root);
        std::fs::create_dir_all(&root).unwrap();
        let g1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        let expected = vec![Guid::parse(g1).unwrap()];

        // 1. Plain Unity default `secondaryTextures: []` uses fast path -> empty.
        let plain_empty = root.join("empty.meta");
        let empty_yaml = "fileFormatVersion: 2\nguid: 00000000000000000000000000000001\nTextureImporter:\n  spriteSheet:\n    secondaryTextures: []\n";
        std::fs::write(&plain_empty, empty_yaml).unwrap();
        assert!(has_only_empty_secondary_textures(empty_yaml));
        assert!(secondary_guids(&plain_empty).is_empty());

        // 2. Quoted key `"secondaryTextures":` falls back to YAML parser and extracts GUID.
        let quoted = root.join("quoted.meta");
        let quoted_yaml = format!(
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000002\nTextureImporter:\n  spriteSheet:\n    \"secondaryTextures\":\n    - name: _NormalMap\n      texture: {{fileID: 2800000, guid: {g1}, type: 3}}\n"
        );
        std::fs::write(&quoted, &quoted_yaml).unwrap();
        assert!(!has_only_empty_secondary_textures(&quoted_yaml));
        assert_eq!(secondary_guids(&quoted), expected);

        // 3. Space before colon `secondaryTextures :` must not be skipped by the fast path.
        let spaced_yaml = format!(
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000003\nTextureImporter:\n  spriteSheet:\n    secondaryTextures :\n    - name: _NormalMap\n      texture: {{fileID: 2800000, guid: {g1}, type: 3}}\n"
        );
        assert!(!has_only_empty_secondary_textures(&spaced_yaml));

        // 4. Earlier comment `# secondaryTextures: []` or userData before real entries must NOT short-circuit.
        let commented = root.join("commented.meta");
        let commented_yaml = format!(
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000004\n# secondaryTextures: []\nTextureImporter:\n  userData: \"secondaryTextures: []\"\n  spriteSheet:\n    secondaryTextures:\n    - name: _NormalMap\n      texture: {{fileID: 2800000, guid: {g1}, type: 3}}\n"
        );
        std::fs::write(&commented, &commented_yaml).unwrap();
        assert!(!has_only_empty_secondary_textures(&commented_yaml));
        assert_eq!(secondary_guids(&commented), expected);

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn build_index_folder_prefix_boundary_parallel_and_json_string_equivalence() {
        let root =
            std::env::temp_dir().join(format!("unbound-atlas-index-prefix-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let sprites_dir = root.join("Assets/Sprites");
        let sibling_dir = root.join("Assets/SpritesExtra");
        let atlases_dir = root.join("Assets/Atlases");
        std::fs::create_dir_all(&sprites_dir).unwrap();
        std::fs::create_dir_all(&sibling_dir).unwrap();
        std::fs::create_dir_all(&atlases_dir).unwrap();

        let g_folder = "10000000000000000000000000000001";
        let g_sibling = "10000000000000000000000000000002";
        let g_tex_a = "20000000000000000000000000000001";
        let g_tex_b = "20000000000000000000000000000002";
        let g_tex_extra = "20000000000000000000000000000003";
        let g_atlas_1 = "30000000000000000000000000000001";
        let g_atlas_2 = "30000000000000000000000000000002";

        std::fs::write(
            root.join("Assets/Sprites.meta"),
            format!("fileFormatVersion: 2\nguid: {g_folder}\nfolderAsset: yes\n"),
        )
        .unwrap();
        std::fs::write(
            root.join("Assets/SpritesExtra.meta"),
            format!("fileFormatVersion: 2\nguid: {g_sibling}\nfolderAsset: yes\n"),
        )
        .unwrap();

        let write_tex = |dir: &Path, name: &str, guid: &str| {
            let p = dir.join(name);
            write_tga(&p, 8, 8, [255, 0, 0, 255]);
            std::fs::write(
                meta_path(&p),
                format!("fileFormatVersion: 2\nguid: {guid}\nTextureImporter:\n  spriteMode: 1\n"),
            )
            .unwrap();
        };
        write_tex(&sprites_dir, "A.tga", g_tex_a);
        write_tex(&sprites_dir, "B.tga", g_tex_b);
        write_tex(&sibling_dir, "Extra.tga", g_tex_extra);

        let v2_body = format!(
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!612988286 &1\nSpriteAtlasAsset:\n  m_Name: FolderAtlas\n  m_ImporterData:\n    packables:\n    - {{fileID: 102900000, guid: {g_folder}, type: 3}}\n  m_MasterAtlas: {{fileID: 0}}\n  m_IsVariant: 0\n"
        );
        let a1 = atlases_dir.join("FolderAtlas.spriteatlasv2");
        std::fs::write(&a1, &v2_body).unwrap();
        std::fs::write(
            meta_path(&a1),
            format!("fileFormatVersion: 2\nguid: {g_atlas_1}\nSpriteAtlasImporter:\n"),
        )
        .unwrap();

        let v2_var = format!(
            "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!612988286 &1\nSpriteAtlasAsset:\n  m_Name: FolderVariant\n  m_ImporterData:\n    packables: []\n  m_MasterAtlas: {{fileID: 100100200, guid: {g_atlas_1}, type: 3}}\n  m_IsVariant: 1\n"
        );
        let a2 = atlases_dir.join("FolderVariant.spriteatlasv2");
        std::fs::write(&a2, &v2_var).unwrap();
        std::fs::write(
            meta_path(&a2),
            format!("fileFormatVersion: 2\nguid: {g_atlas_2}\nSpriteAtlasImporter:\n"),
        )
        .unwrap();

        let assets_root = root.join("Assets");
        let db = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets_root,
            virtual_path: "Assets".into(),
        }]);
        let paths = vec![
            "Assets/Atlases/FolderAtlas.spriteatlasv2".to_string(),
            "Assets/Atlases/FolderVariant.spriteatlasv2".to_string(),
        ];
        let index = build_index(&paths, &db);
        assert_eq!(index.atlases.len(), 2);
        // Folder prefix "Assets/Sprites/" must match A.tga and B.tga in sorted path order and
        // MUST NOT include sibling "Assets/SpritesExtra/Extra.tga".
        let expected_tex = vec![Guid::parse(g_tex_a).unwrap(), Guid::parse(g_tex_b).unwrap()];
        assert_eq!(index.atlases[0].textures, expected_tex);
        assert_eq!(index.atlases[1].textures, expected_tex);
        assert!(
            !index
                .by_texture
                .contains_key(&Guid::parse(g_tex_extra).unwrap())
        );

        // Direct string serialization produces the exact expected schema and values.
        let via_str: serde_json::Value =
            serde_json::from_str(&index_to_json_string(&index)).unwrap();
        assert_eq!(
            via_str,
            serde_json::json!({
                "atlases": [
                    {
                        "guid": g_atlas_1,
                        "isV1": false,
                        "master": null,
                        "textures": [g_tex_a, g_tex_b],
                    },
                    {
                        "guid": g_atlas_2,
                        "isV1": false,
                        "master": g_atlas_1,
                        "textures": [g_tex_a, g_tex_b],
                    },
                ]
            })
        );

        let set = AtlasSet {
            atlases: vec![(
                Guid::parse(g_atlas_1).unwrap(),
                PackedAtlas {
                    name: "FolderAtlas".into(),
                    tag: "FolderAtlas".into(),
                    include_in_build: true,
                    tight: false,
                    master: None,
                    scale: 1.0,
                    pages: vec![PackedPage {
                        name: "p0".into(),
                        width: 64,
                        height: 64,
                        uv_size: [64, 64],
                        compressed: false,
                        blob: "blob0".into(),
                        secondary: vec![PackedSecondaryPage {
                            property: "_NormalMap".into(),
                            name: "p0?_NormalMap".into(),
                            blob: "sec0".into(),
                        }],
                    }],
                    sprites: vec![PackedSprite {
                        texture: Guid::parse(g_tex_a).unwrap().0,
                        file_id: 21300000,
                        name: "A".into(),
                        page: 0,
                        texture_rect: [0.0, 0.0, 8.0, 8.0],
                        uv_transform: [100.0, 4.0, 100.0, 4.0],
                        rotation: 0,
                        secondary: vec!["_NormalMap".into()],
                    }],
                    oversize: None,
                    warnings: Vec::new(),
                    complete: true,
                },
            )],
            cancelled: None,
            failed: HashSet::new(),
        };
        let expected_set = serde_json::json!({
            "cancelled": null,
            "atlases": [
                {
                    "guid": g_atlas_1,
                    "name": "FolderAtlas",
                    "tag": "FolderAtlas",
                    "includeInBuild": true,
                    "complete": true,
                    "tight": false,
                    "master": null,
                    "scale": 1.0,
                    "pages": [
                        {
                            "key": format!("{PAGE_KEY_PREFIX}{g_atlas_1}:0"),
                            "name": "p0",
                            "width": 64,
                            "height": 64,
                            "uvWidth": 64,
                            "uvHeight": 64,
                            "secondary": [
                                {
                                    "property": "_NormalMap",
                                    "key": format!("{PAGE_KEY_PREFIX}{g_atlas_1}:0{SECONDARY_SEPARATOR}_NormalMap"),
                                    "name": "p0?_NormalMap",
                                }
                            ],
                        }
                    ],
                    "sprites": [
                        {
                            "texture": g_tex_a,
                            "fileId": 21300000,
                            "name": "A",
                            "page": 0,
                            "rect": [0.0, 0.0, 8.0, 8.0],
                            "uvTransform": [100.0, 4.0, 100.0, 4.0],
                            "rotation": 0,
                            "secondary": ["_NormalMap"],
                        }
                    ],
                }
            ]
        });
        let set_str: serde_json::Value = serde_json::from_str(&to_json_string(&set)).unwrap();
        assert_eq!(set_str, expected_set);

        let only: HashSet<Guid> = [Guid::parse(g_atlas_1).unwrap()].into_iter().collect();
        let sub_str: serde_json::Value =
            serde_json::from_str(&to_json_subset_string(&set, &only)).unwrap();
        assert_eq!(sub_str, expected_set);

        let empty_only: HashSet<Guid> = [Guid::parse(g_atlas_2).unwrap()].into_iter().collect();
        let empty_str: serde_json::Value =
            serde_json::from_str(&to_json_subset_string(&set, &empty_only)).unwrap();
        assert_eq!(
            empty_str,
            serde_json::json!({ "cancelled": null, "atlases": [] })
        );

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn multipage_parallel_atlas_packing_preserves_page_order_and_blobs() {
        let root =
            std::env::temp_dir().join(format!("unbound-multipage-atlas-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let assets = root.join("Assets");
        std::fs::create_dir_all(&assets).unwrap();

        let write_meta = |path: &Path, guid: &str, extra: &str| {
            std::fs::write(
                format!("{}.meta", path.display()),
                format!("fileFormatVersion: 2\nguid: {guid}\n{extra}"),
            )
            .unwrap();
        };
        let sprite_meta = "TextureImporter:\n  spriteMode: 1\n  textureType: 8\n  isReadable: 1\n  mipmapEnabled: 0\n  textureCompression: 0\n";
        let g1 = "10101010101010101010101010101011";
        let g2 = "10101010101010101010101010101012";
        let g3 = "10101010101010101010101010101013";
        let g_atlas = "20202020202020202020202020202020";
        write_tga(&assets.join("s1.tga"), 48, 48, [255, 0, 0, 255]);
        write_meta(&assets.join("s1.tga"), g1, sprite_meta);
        write_tga(&assets.join("s2.tga"), 48, 48, [0, 255, 0, 255]);
        write_meta(&assets.join("s2.tga"), g2, sprite_meta);
        write_tga(&assets.join("s3.tga"), 48, 48, [0, 0, 255, 255]);
        write_meta(&assets.join("s3.tga"), g3, sprite_meta);

        let atlas_path = assets.join("Multi.spriteatlas");
        std::fs::write(
            &atlas_path,
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!687078895 &4343727234628468602\n\
                 SpriteAtlas:\n  m_Name: Multi\n  m_EditorData:\n    textureSettings:\n      \
                 maxTextureSize: 64\n      textureCompression: 0\n      generateMipMaps: 0\n    \
                 packingSettings:\n      padding: 4\n      enableRotation: 0\n      \
                 enableTightPacking: 0\n    packables:\n    \
                 - {{fileID: 2800000, guid: {g1}, type: 3}}\n    \
                 - {{fileID: 2800000, guid: {g2}, type: 3}}\n    \
                 - {{fileID: 2800000, guid: {g3}, type: 3}}\n    bindAsDefault: 1\n"
            ),
        )
        .unwrap();
        write_meta(&atlas_path, g_atlas, "");

        let db = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let cache = AssetCache::new(root.join("cache"));
        let textures = TextureImporter::default();
        let set = pack_all(
            &["Assets/Multi.spriteatlas".to_string()],
            &db,
            &textures,
            &cache,
        );
        let packed = set
            .atlases
            .iter()
            .find(|(g, _)| *g == Guid::parse(g_atlas).unwrap())
            .map(|(_, a)| a)
            .expect("multi-page atlas should be packed");
        assert_eq!(packed.pages.len(), 3);
        for (idx, page) in packed.pages.iter().enumerate() {
            assert!(
                page.name.starts_with(&format!("sactx-{idx}-")),
                "page {idx} name out of order: {}",
                page.name
            );
            let loaded = load_page(&cache, &page.blob).unwrap();
            assert_eq!(loaded.width, page.width);
            assert_eq!(loaded.height, page.height);
        }
        assert_eq!(packed.sprites.len(), 3);

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn unreadable_member_texture_warns_and_skips_instead_of_aborting_atlas() {
        let root = std::env::temp_dir().join(format!(
            "unbound-atlas-unreadable-member-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&root);
        let assets = root.join("Assets");
        let folder = assets.join("Sprites");
        std::fs::create_dir_all(&folder).unwrap();

        let write_meta = |path: &Path, guid: &str, extra: &str| {
            std::fs::write(
                format!("{}.meta", path.display()),
                format!("fileFormatVersion: 2\nguid: {guid}\n{extra}"),
            )
            .unwrap();
        };
        let sprite_meta = "TextureImporter:\n  spriteMode: 1\n  textureType: 8\n  isReadable: 1\n  mipmapEnabled: 0\n  textureCompression: 0\n";
        let g_folder = "30303030303030303030303030303001";
        let g_valid = "30303030303030303030303030303002";
        let g_lfs = "30303030303030303030303030303003";
        let g_atlas = "30303030303030303030303030303004";
        write_meta(&folder, g_folder, "folderAsset: yes\nDefaultImporter:\n");

        let valid_path = folder.join("ValidIcon.tga");
        let lfs_path = folder.join("StubIcon.tga");
        write_tga(&valid_path, 32, 32, [0, 200, 100, 255]);
        write_meta(&valid_path, g_valid, sprite_meta);
        std::fs::write(
            &lfs_path,
            b"version https://git-lfs.github.com/spec/v1\noid sha256:0000000000000000000000000000000000000000000000000000000000000000\nsize 2048\n",
        )
        .unwrap();
        write_meta(&lfs_path, g_lfs, sprite_meta);

        let atlas_path = assets.join("MixedLate.spriteatlasv2");
        std::fs::write(
            &atlas_path,
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!612988286 &1\n\
                 SpriteAtlasAsset:\n  m_Name:\n  serializedVersion: 2\n  m_MasterAtlas: {{fileID: 0}}\n  \
                 m_ImporterData:\n    packables:\n    - {{fileID: 102900000, guid: {g_folder}, type: 3}}\n  m_IsVariant: 0\n"
            ),
        )
        .unwrap();
        write_meta(
            &atlas_path,
            g_atlas,
            "SpriteAtlasImporter:\n  textureSettings:\n    maxTextureSize: 256\n    textureCompression: 0\n    generateMipMaps: 0\n  packingSettings:\n    padding: 4\n    enableRotation: 0\n    enableTightPacking: 0\n  bindAsDefault: 0\n",
        );

        let db = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let cache = AssetCache::new(root.join("cache"));
        let textures = TextureImporter::default();
        let set = pack_all(
            &["Assets/MixedLate.spriteatlasv2".to_string()],
            &db,
            &textures,
            &cache,
        );
        assert!(
            set.failed.is_empty(),
            "atlas with one unreadable member should still pack valid sprites"
        );
        let packed = set
            .atlases
            .iter()
            .find(|(g, _)| *g == Guid::parse(g_atlas).unwrap())
            .map(|(_, a)| a)
            .expect("mixed late-bound atlas should be packed");
        assert!(!packed.include_in_build);
        assert!(!packed.complete);
        assert_eq!(packed.pages.len(), 1);
        assert_eq!(packed.sprites.len(), 1);
        assert_eq!(packed.sprites[0].name, "ValidIcon");
        assert!(
            packed
                .warnings
                .iter()
                .any(|w| w.contains("Assets/Sprites/StubIcon.tga") && w.contains("git lfs pull")),
            "expected actionable warning for LFS member, got: {:?}",
            packed.warnings
        );

        // Control: once the LFS stub is replaced by real image data, both sprites pack cleanly
        // and the atlas is complete with no warnings.
        write_tga(&lfs_path, 32, 32, [255, 80, 0, 255]);
        let set_fixed = pack_all(
            &["Assets/MixedLate.spriteatlasv2".to_string()],
            &db,
            &textures,
            &cache,
        );
        let packed_fixed = set_fixed
            .atlases
            .iter()
            .find(|(g, _)| *g == Guid::parse(g_atlas).unwrap())
            .map(|(_, a)| a)
            .expect("fixed atlas should pack");
        assert!(packed_fixed.complete);
        assert!(
            packed_fixed.warnings.is_empty(),
            "{:?}",
            packed_fixed.warnings
        );
        assert_eq!(packed_fixed.sprites.len(), 2);

        // Edge case: an atlas whose every member texture is unreadable fails individually
        // (preserving lazy failure caching) with an actionable Git LFS error.
        let g_all_bad = "30303030303030303030303030303005";
        let g_bad_only = "30303030303030303030303030303006";
        let bad_only_path = assets.join("OnlyLfs.png");
        std::fs::write(
            &bad_only_path,
            b"version https://git-lfs.github.com/spec/v1\noid sha256:0000000000000000000000000000000000000000000000000000000000000000\nsize 512\n",
        )
        .unwrap();
        write_meta(&bad_only_path, g_bad_only, sprite_meta);
        let all_bad_atlas = assets.join("AllBad.spriteatlasv2");
        std::fs::write(
            &all_bad_atlas,
            format!(
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!612988286 &1\n\
                 SpriteAtlasAsset:\n  m_Name:\n  serializedVersion: 2\n  m_MasterAtlas: {{fileID: 0}}\n  \
                 m_ImporterData:\n    packables:\n    - {{fileID: 2800000, guid: {g_bad_only}, type: 3}}\n  m_IsVariant: 0\n"
            ),
        )
        .unwrap();
        write_meta(
            &all_bad_atlas,
            g_all_bad,
            "SpriteAtlasImporter:\n  textureSettings:\n    maxTextureSize: 256\n    textureCompression: 0\n    generateMipMaps: 0\n  packingSettings:\n    padding: 4\n    enableRotation: 0\n    enableTightPacking: 0\n  bindAsDefault: 0\n",
        );
        let db2 = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let set_all_bad = pack_all(
            &["Assets/AllBad.spriteatlasv2".to_string()],
            &db2,
            &textures,
            &cache,
        );
        let all_bad_guid = Guid::parse(g_all_bad).unwrap();
        assert!(set_all_bad.failed.contains(&all_bad_guid));
        assert!(!set_all_bad.contains(all_bad_guid));
        let direct_err = AtlasImporter {
            db: &db2,
            textures: &textures,
            cache: &cache,
        }
        .import(
            &all_bad_atlas,
            &std::fs::read(&all_bad_atlas).unwrap(),
            &unbound_yaml::parse_value(
                &std::fs::read_to_string(meta_path(&all_bad_atlas)).unwrap(),
            )
            .unwrap(),
        )
        .unwrap_err();
        assert!(
            unbound_assets::texture::is_git_lfs_pointer_error(&direct_err),
            "expected GitLfsPointerError for all-LFS atlas, got: {direct_err:#}"
        );

        let _ = std::fs::remove_dir_all(&root);
    }
}
