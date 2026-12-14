//! Scene lighting data (`LightmapSettings.m_LightingDataAsset`): a project's baked LightingData
//! asset or the built-in one (`unity_builtin_extra`) that scenes without baked lighting use. Read
//! by their type trees, cached by content.
use anyhow::{Context, Result};
use serde_json::{Value as Json, json};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use unbound_assets::{
    AssetCache,
    lighting::{
        BuiltinLightingImporter, json_floats, lighting_data_to_json, try_read_light_probes_bytes,
    },
    serialized_mesh::SerializedMeshImporter,
    serialized_texture::SerializedTextureImporter,
    texture::unity_format,
};
use unbound_project::assetdb::AssetDb;
use unbound_yaml::Guid;

/// Unity's built-in resources (`unity_builtin_extra`, `unity default resources`).
const BUILTIN_EXTRA: &str = "0000000000000000f000000000000000";

/// The file a `{guid}` names: an asset of the project (or `None` if no asset in the project has
/// that valid GUID), or the install's built-in resources (also the routing of the `editor-resource`
/// op's built-in objects, `editor_resources::builtin_object`).
pub(crate) fn try_serialized_file(
    db: &AssetDb,
    unity_data: &Path,
    guid: &str,
) -> Result<Option<PathBuf>> {
    Ok(if guid.eq_ignore_ascii_case(BUILTIN_EXTRA) {
        Some(unity_data.join("Resources/unity_builtin_extra"))
    } else if guid.eq_ignore_ascii_case(crate::editor_resources::EDITOR_GUID) {
        Some(unity_data.join("Resources/unity editor resources"))
    } else if guid.eq_ignore_ascii_case(crate::editor_resources::DEFAULT_GUID) {
        Some(unity_data.join("Resources/unity default resources"))
    } else {
        let parsed = Guid::parse(guid).context("bad guid")?;
        db.by_guid(parsed).map(|entry| entry.file.clone())
    })
}

/// The file a `{guid}` names, failing when no asset in the project has that GUID.
pub(crate) fn serialized_file(db: &AssetDb, unity_data: &Path, guid: &str) -> Result<PathBuf> {
    try_serialized_file(db, unity_data, guid)?.with_context(|| format!("no asset with guid {guid}"))
}

/// Whether `{guid}` names one of the install's built-in resource files. They do not change while
/// the engine runs, so replies read from them are kept for the session instead of hashing the
/// file again for the content cache at every scene load.
pub(crate) fn is_builtin_file(guid: &str) -> bool {
    [
        BUILTIN_EXTRA,
        crate::editor_resources::EDITOR_GUID,
        crate::editor_resources::DEFAULT_GUID,
    ]
    .iter()
    .any(|builtin| guid.eq_ignore_ascii_case(builtin))
}

/// [`lighting_data`] replies of built-in files, by file and object.
static BUILTIN_LIGHTING: Mutex<Option<HashMap<(PathBuf, i64), Json>>> = Mutex::new(None);

fn meta_of(file: &Path) -> PathBuf {
    PathBuf::from(format!("{}.meta", file.display()))
}

/// The lighting data `{fileID, guid}` names, or `null` when the asset GUID is missing from the
/// project or the serialized file contains no `LightingDataAsset` with `fileID` (matching Unity
/// 6000.0.71f1's unresolved `PPtr<LightingDataAsset>` handling): `{ name, lightmapsMode,
/// ambientProbe: [27], defaultReflection, reflectionProbes: [{ object, prefab, cubemap }],
/// lightmaps: [{ color, dir, shadowMask }], renderers: [{ object, prefab,
/// index, st: [4], indexDynamic, stDynamic: [4] }], lights: [{ object, prefab,
/// probeOcclusionLightIndex, occlusionMaskChannel, lightmapBakeType, mixedLightingMode, isBaked }],
/// probes: { positions: [3n], coefficients: [27n], tetrahedra: [{ indices, neighbors, matrix }],
/// hullRays: [3n], occlusion: [{ lights: [4], values: [4], channels: [4] }] } | null }`, references as `{guid, fileId}` or null.
/// Floats are numbers, a non-finite one the string `"NaN"`, `"Infinity"` or `"-Infinity"` (JSON
/// has no literal for them; bakes hold them, see [`float`]).
pub fn lighting_data(db: &AssetDb, unity_data: &Path, guid: &str, file_id: i64) -> Result<Json> {
    let Some(file) = try_serialized_file(db, unity_data, guid)? else {
        return Ok(Json::Null);
    };
    if !is_builtin_file(guid) {
        return read_lighting_data(db, unity_data, &file, guid, file_id);
    }
    let key = (file, file_id);
    if let Some(reply) = BUILTIN_LIGHTING
        .lock()
        .unwrap()
        .as_ref()
        .and_then(|replies| replies.get(&key))
    {
        return Ok(reply.clone());
    }
    let reply = read_lighting_data(db, unity_data, &key.0, guid, file_id)?;
    BUILTIN_LIGHTING
        .lock()
        .unwrap()
        .get_or_insert_with(HashMap::new)
        .insert(key, reply.clone());
    Ok(reply)
}

fn read_lighting_data(
    db: &AssetDb,
    unity_data: &Path,
    file: &Path,
    guid: &str,
    file_id: i64,
) -> Result<Json> {
    let cache = AssetCache::new(unbound_project::cache_root().join("builtin"));
    let importer = BuiltinLightingImporter { path_id: file_id };
    let data = cache
        .get_or_import(&importer, file, &meta_of(file))
        .with_context(|| format!("reading lighting data {file_id} of {}", file.display()))?;
    if let Err(e) = cache.save() {
        tracing::debug!("saving the built-in cache index: {e:#}");
    }
    let Some(data) = data.as_ref() else {
        return Ok(Json::Null);
    };
    let external_probes = if data.probes.is_none()
        && let Some(ext) = &data.external_probes
        && let Some(ext_guid) = &ext.guid
        && let Some(ext_file) = try_serialized_file(db, unity_data, ext_guid)?
    {
        let bytes = std::fs::read(&ext_file).with_context(|| {
            format!(
                "reading external LightProbes {} of {}",
                ext.path_id,
                ext_file.display()
            )
        })?;
        try_read_light_probes_bytes(&bytes, ext.path_id, data.has_realtime_gi).with_context(
            || {
                format!(
                    "decoding external LightProbes {} of {}",
                    ext.path_id,
                    ext_file.display()
                )
            },
        )?
    } else {
        None
    };
    Ok(lighting_data_to_json(data, guid, external_probes.as_ref()))
}

/// A float of the lighting data and realtime GI replies: a number, or for a non-finite value its name, which
/// serde_json would write as null. Bakes hold such values: the lightmap scale and offset of a
/// renderer whose lightmap UVs have no area (infinite scale, NaN offset; tests/projects/lightingdatanan),
/// unused hull rays and matrix rows of light probe cells (NaN).
#[cfg(test)]
fn float(value: f32) -> Json {
    unbound_assets::lighting::json_float(value)
}

pub(crate) fn floats<'a>(values: impl IntoIterator<Item = &'a f32>) -> Json {
    json_floats(values)
}

/// Uploads a texture or cubemap of a serialized file under `handle`: `{ name, width, height,
/// format, mipCount, dimension, usageMode, linear }` (`usageMode`: its `m_LightmapFormat`), `format` the stored TextureFormat. RGBA32, RGB24
/// (opaque alpha added) and Alpha8 data (the install's built-in textures); another format is an
/// error naming it.
pub fn load_texture_object(
    db: &AssetDb,
    unity_data: &Path,
    guid: &str,
    file_id: i64,
    handle: u64,
    upload: impl FnOnce(u64, crate::render_protocol::owned::Texture),
) -> Result<Json> {
    let file = serialized_file(db, unity_data, guid)?;
    let cache = AssetCache::new(unbound_project::cache_root().join("builtin"));
    let t = cache
        .get_or_import(
            &SerializedTextureImporter { path_id: file_id },
            &file,
            &meta_of(&file),
        )
        .with_context(|| format!("reading texture {file_id} of {}", file.display()))?;
    if let Err(e) = cache.save() {
        tracing::debug!("saving the built-in cache index: {e:#}");
    }
    // Linear data samples as stored; gamma data may be read through an sRGB view.
    // m_ColorSpace 1 is colour data, sampled through an sRGB view (the built-in default
    // reflection's RGBM texels and the checker: measured against the Editor's mirror
    // sphere, tests/projects/ambient); 0 is linear data.
    let rgba = i32::from(t.color_space != 1);
    // RGBA32 as stored; RGB24 (the built-in checker) gets an opaque alpha, mip by mip; Alpha8
    // (the spot cookie, the font texture) keeps its one channel, sampled (0, 0, 0, a).
    let (format, data) = match t.format {
        unity_format::RGBA32 => (rgba, t.data.clone()),
        unity_format::RGB24 => (
            rgba,
            t.data
                .chunks_exact(3)
                .flat_map(|c| [c[0], c[1], c[2], 255])
                .collect(),
        ),
        unity_format::ALPHA8 => (
            crate::render_protocol::texture_format::ALPHA8,
            t.data.clone(),
        ),
        _ => anyhow::bail!(
            "texture `{}` has TextureFormat {}, which Unbound does not read from serialized files yet",
            t.name,
            t.format
        ),
    };
    upload(
        handle,
        crate::render_protocol::owned::Texture {
            width: t.width,
            height: t.height,
            format,
            mip_count: t.mip_count,
            data,
            filter_mode: t.filter_mode,
            wrap_u: t.wrap_u,
            wrap_v: t.wrap_v,
            wrap_w: 0,
            aniso_level: t.aniso,
            render_target: false,
            random_write: false,
            auto_generate_mips: false,
            defer_mips: false,
            retain_resolve: false,
            bind_ms: false,
            depth_compare: None,
            samples: 1,
            depth_bits: 0,
            layers: t.image_count,
            dimension: t.dimension,
            logical: None,
            screen_order: false,
            blue_first: false,
            packed: 0,
        },
    );
    Ok(json!({
        "name": t.name,
        "width": t.width,
        "height": t.height,
        "format": t.format,
        "mipCount": t.mip_count,
        "dimension": t.dimension,
        "usageMode": t.lightmap_format,
        "linear": t.color_space != 1,
    }))
}

/// A mesh of a serialized file (the install's built-in meshes): its vertex channels (flat
/// arrays), indices, submeshes `[firstIndex, indexCount, baseVertex, topology]` and whether it
/// is readable.
pub fn mesh_object(db: &AssetDb, unity_data: &Path, guid: &str, file_id: i64) -> Result<Json> {
    let file = serialized_file(db, unity_data, guid)?;
    let cache = AssetCache::new(unbound_project::cache_root().join("builtin"));
    let m = cache
        .get_or_import(
            &SerializedMeshImporter { path_id: file_id },
            &file,
            &meta_of(&file),
        )
        .with_context(|| format!("reading mesh {file_id} of {}", file.display()))?;
    if let Err(e) = cache.save() {
        tracing::debug!("saving the built-in cache index: {e:#}");
    }
    let flat = |v: Vec<f32>| Json::from(v);
    Ok(json!({
        "name": m.name,
        "positions": flat(m.positions.iter().flatten().copied().collect()),
        "normals": flat(m.normals.iter().flatten().copied().collect()),
        "tangents": flat(m.tangents.iter().flatten().copied().collect()),
        "colors": flat(m.colors.iter().flatten().copied().collect()),
        "uvs": m.uvs.iter().map(|uv| flat(uv.iter().flatten().copied().collect())).collect::<Vec<_>>(),
        "indices": m.indices,
        "submeshes": m.submeshes,
        "readable": m.readable,
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn non_finite_floats_are_named() {
        assert_eq!(
            floats(&[0.25, f32::INFINITY, f32::NEG_INFINITY, f32::NAN, -0.0]),
            json!([0.25, "Infinity", "-Infinity", "NaN", -0.0])
        );
        // A finite value reads back as the same single.
        let value = float(0.543_080_03);
        assert_eq!(value.as_f64().unwrap() as f32, 0.543_080_03);
    }

    #[test]
    fn missing_guid_or_missing_object_returns_null_while_bad_guid_fails() {
        let assets =
            Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/baked/Assets");
        let db = AssetDb::scan(&[unbound_project::assetdb::Root {
            dir: &assets,
            virtual_path: "Assets".into(),
        }]);
        let unity_data = Path::new("/nonexistent");
        // Valid GUID that does not exist in the project resolves to Json::Null.
        let missing_guid = lighting_data(
            &db,
            unity_data,
            "76b58b6562eeb1c4bbc486f87e53d147",
            112000001,
        )
        .unwrap();
        assert_eq!(missing_guid, Json::Null);

        // Existing LightingData.asset whose object table holds 112000000 (not 112000002):
        // resolves to Json::Null without error; 112000000 itself still loads.
        let entry = db
            .by_path("Assets/Scenes/Baked/LightingData.asset")
            .expect("baked project has LightingData.asset");
        let guid = entry.guid.to_string();
        let missing_obj = lighting_data(&db, unity_data, &guid, 112000002).unwrap();
        assert_eq!(missing_obj, Json::Null);
        let valid = lighting_data(&db, unity_data, &guid, 112000000).unwrap();
        assert!(valid.is_object(), "{valid}");

        // Malformed GUID string still fails loudly.
        assert!(lighting_data(&db, unity_data, "not-a-guid", 112000000).is_err());
    }
}
