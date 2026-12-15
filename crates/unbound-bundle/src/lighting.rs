//! Lighting data assets (`LightingDataAsset`, class 1120) and baked light probes (`LightProbes`,
//! class 258): shared pure-Rust decoder used by desktop (`unbound-assets`, `unbound-runtime`) and
//! mobile (`unbound-mobile-runtime`, `unbound-android`, `unbound-ios`) runtimes.
//!
//! Reads both Unity binary `SerializedFile` assets (the default format for `LightingData.asset`
//! and `unity_builtin_extra`) and Unity YAML (`%YAML`) documents into one typed representation and
//! encodes the engine's `lighting-data` JSON reply (preserving non-finite floats as named strings).
use crate::serialized::SerializedFile;
use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};
use serde_json::{Value as Json, json};
use unbound_yaml::Value;

/// Unity's class ID for `LightingDataAsset`.
pub const LIGHTING_DATA_ASSET_CLASS_ID: i32 = 1120;

/// Unity's class ID for `LightProbes`.
pub const LIGHT_PROBES_CLASS_ID: i32 = 258;

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct LightingData {
    pub name: String,
    pub lightmaps_mode: i32,
    /// `m_BakedAmbientProbeInLinear`: SphericalHarmonicsL2 coefficients, red then green then blue.
    pub ambient_probe: Vec<f32>,
    /// The skybox's reflection cubemap: the last of `m_BakedReflectionProbeCubemaps` when it
    /// has one more than there are probes (measured: tests/projects/baked, the probe's cubemap
    /// comes first).
    pub default_reflection: Option<ObjectPtr>,
    /// `m_BakedReflectionProbes` with their cubemaps (the first ones), in order.
    #[serde(default)]
    pub reflection_probes: Vec<(SceneObjectId, Option<ObjectPtr>)>,
    /// `m_Lightmaps`: per lightmap, its color, directional and shadowmask textures.
    pub lightmaps: Vec<[Option<ObjectPtr>; 3]>,
    /// `m_LightmappedRendererData` by `m_LightmappedRendererDataIDs`.
    pub renderers: Vec<RendererLighting>,
    /// `m_LightBakingOutputs` by `m_Lights`.
    pub lights: Vec<LightOutput>,
    /// The `LightProbes` object `m_LightProbes` names (when embedded in this file or resolved).
    pub probes: Option<LightProbeData>,
    /// External `LightProbes` reference when `m_LightProbes` points to another asset file.
    #[serde(default)]
    pub external_probes: Option<ObjectPtr>,
    /// Whether `m_EnlightenData` is non-empty (precomputed realtime GI payload present).
    #[serde(default)]
    pub has_realtime_gi: bool,
}

/// A reference out of a serialized file: `guid` None is the file itself.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct ObjectPtr {
    pub guid: Option<String>,
    pub path_id: i64,
}

/// A scene object a lighting data entry is of: its file id in the scene, or (in a prefab
/// instance) its file id in the prefab and the instance's.
#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq)]
pub struct SceneObjectId {
    pub object: i64,
    pub prefab: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct RendererLighting {
    pub id: SceneObjectId,
    /// 0xFFFF: none (a renderer `lightmapIndex` of -1).
    pub lightmap_index: i32,
    pub lightmap_st: [f32; 4],
    pub lightmap_index_dynamic: i32,
    pub lightmap_st_dynamic: [f32; 4],
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct LightOutput {
    pub id: SceneObjectId,
    pub probe_occlusion_light_index: i32,
    pub occlusion_mask_channel: i32,
    pub lightmap_bake_type: i32,
    pub mixed_lighting_mode: i32,
    pub is_baked: bool,
}

/// Baked light probes: positions, their SphericalHarmonicsL2 coefficients (27 each, red then
/// green then blue; none for probes precomputed for realtime GI only) and the
/// tetrahedralization that interpolates them.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct LightProbeData {
    pub positions: Vec<[f32; 3]>,
    pub coefficients: Vec<[f32; 27]>,
    pub tetrahedra: Vec<Tetrahedron>,
    /// Per probe on the hull, the direction outer cells extend it in.
    pub hull_rays: Vec<[f32; 3]>,
    /// `m_BakedLightOcclusion`: per probe, how much of each of up to four mixed lights reaches it.
    pub occlusion: Vec<ProbeOcclusion>,
}

/// A probe's occlusion of up to four mixed lights: each light's probe occlusion index (-1: none),
/// its occlusion (0 shadowed .. 1 lit) and the shadow mask channel it was baked into (-1: none).
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct ProbeOcclusion {
    pub light_index: [i32; 4],
    pub occlusion: [f32; 4],
    pub mask_channel: [i32; 4],
}

/// A cell: four probes (an outer cell's fourth is -1: a hull triangle extended along its probes'
/// rays), the cells across the faces opposite each, and (inner cells) the matrix taking a point
/// less the fourth probe to the first three barycentric coordinates.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct Tetrahedron {
    pub indices: [i32; 4],
    pub neighbors: [i32; 4],
    pub matrix: [f32; 12],
}

fn scalar<T: std::str::FromStr>(v: &Value, key: &str) -> Option<T> {
    v.get(key)?.as_str()?.parse().ok()
}

fn vector<const N: usize>(v: &Value, keys: [&str; N]) -> Option<[f32; N]> {
    let mut out = [0.0; N];
    for (o, k) in out.iter_mut().zip(keys) {
        *o = scalar(v, k)?;
    }
    Some(out)
}

fn sh27(v: &Value) -> Option<[f32; 27]> {
    let mut out = [0.0; 27];
    for (k, o) in out.iter_mut().enumerate() {
        *o = scalar(v, &format!("sh[{k:2}]"))?;
    }
    Some(out)
}

fn seq<'v>(v: &'v Value, key: &str) -> &'v [Value] {
    v.get(key).and_then(Value::as_seq).unwrap_or_default()
}

fn is_yaml_bytes(bytes: &[u8]) -> bool {
    let stripped = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes);
    stripped.starts_with(b"%YAML")
}

/// Reads a `LightingDataAsset` (class 1120) from raw file bytes (either binary `SerializedFile`
/// or Unity YAML). Returns `Ok(None)` when the file has no `LightingDataAsset` with `path_id`.
/// Malformed or truncated data returns an error.
pub fn try_read_lighting_data_bytes(bytes: &[u8], path_id: i64) -> Result<Option<LightingData>> {
    if is_yaml_bytes(bytes) {
        let text = std::str::from_utf8(bytes).context("YAML lighting data is not valid UTF-8")?;
        let docs = unbound_yaml::parse_documents(text)?;
        let Some(doc) = docs
            .iter()
            .find(|d| d.file_id == path_id && d.class_id == LIGHTING_DATA_ASSET_CLASS_ID)
        else {
            return Ok(None);
        };
        let ptr = |v: &Value| -> Option<ObjectPtr> {
            let path_id: i64 = scalar(v, "fileID")?;
            if path_id == 0 {
                return None;
            }
            let guid = v
                .get("guid")
                .and_then(Value::as_str)
                .filter(|g| !g.is_empty())
                .map(str::to_ascii_lowercase);
            Some(ObjectPtr { guid, path_id })
        };
        let local_probes = |pid: i64, realtime_gi: bool| -> Result<LightProbeData> {
            let probe_doc = docs
                .iter()
                .find(|d| d.file_id == pid && d.class_id == LIGHT_PROBES_CLASS_ID)
                .with_context(|| format!("missing local LightProbes object {pid}"))?;
            read_light_probes(&probe_doc.body, realtime_gi)
        };
        return read_lighting_data_value(&doc.body, ptr, local_probes).map(Some);
    }
    let file = SerializedFile::parse(bytes)?;
    try_read_lighting_data(&file, path_id)
}

/// Reads a `LightProbes` (class 258) object from raw file bytes (either binary `SerializedFile`
/// or Unity YAML). Returns `Ok(None)` when no `LightProbes` object with `path_id` exists.
pub fn try_read_light_probes_bytes(
    bytes: &[u8],
    path_id: i64,
    realtime_gi: bool,
) -> Result<Option<LightProbeData>> {
    if is_yaml_bytes(bytes) {
        let text = std::str::from_utf8(bytes).context("YAML light probes is not valid UTF-8")?;
        let docs = unbound_yaml::parse_documents(text)?;
        let Some(doc) = docs
            .iter()
            .find(|d| d.file_id == path_id && d.class_id == LIGHT_PROBES_CLASS_ID)
        else {
            return Ok(None);
        };
        return read_light_probes(&doc.body, realtime_gi).map(Some);
    }
    let file = SerializedFile::parse(bytes)?;
    let Some(info) = file.objects.iter().find(|o| o.path_id == path_id) else {
        return Ok(None);
    };
    if info.class_id != LIGHT_PROBES_CLASS_ID {
        return Ok(None);
    }
    read_light_probes(&file.read(path_id)?, realtime_gi).map(Some)
}

/// A LightingDataAsset of a serialized file, or `None` when the file has no `LightingDataAsset`
/// object with `path_id` (e.g. a scene holding a stale sub-asset `fileID` after a re-bake).
/// Malformed or unsupported `LightingDataAsset` data still returns an error.
pub fn try_read_lighting_data(file: &SerializedFile, path_id: i64) -> Result<Option<LightingData>> {
    let Some(info) = file.objects.iter().find(|o| o.path_id == path_id) else {
        return Ok(None);
    };
    if info.class_id != LIGHTING_DATA_ASSET_CLASS_ID {
        return Ok(None);
    }
    read_lighting_data(file, path_id).map(Some)
}

/// A LightingDataAsset of a serialized file, its references resolved by the file's externals.
pub fn read_lighting_data(file: &SerializedFile, path_id: i64) -> Result<LightingData> {
    let object = file.read(path_id)?;
    let ptr = |v: &Value| -> Option<ObjectPtr> {
        let file_id: usize = scalar(v, "m_FileID")?;
        let path_id: i64 = scalar(v, "m_PathID")?;
        if path_id == 0 {
            return None;
        }
        let guid = match file_id {
            0 => None,
            k => Some(file.externals.get(k - 1)?.guid_hex()),
        };
        Some(ObjectPtr { guid, path_id })
    };
    let local_probes = |pid: i64, realtime_gi: bool| -> Result<LightProbeData> {
        read_light_probes(&file.read(pid)?, realtime_gi)
    };
    read_lighting_data_value(&object, ptr, local_probes)
}

fn read_lighting_data_value(
    object: &Value,
    ptr: impl Fn(&Value) -> Option<ObjectPtr>,
    local_probes: impl Fn(i64, bool) -> Result<LightProbeData>,
) -> Result<LightingData> {
    let name = object
        .get("m_Name")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string();
    let lightmaps_mode = scalar(object, "m_LightmapsMode").unwrap_or(0);
    let ambient_probe = sh27(
        object
            .get("m_BakedAmbientProbeInLinear")
            .context("lighting data without an ambient probe")?,
    )
    .context("the ambient probe has fewer than 27 coefficients")?
    .to_vec();
    let cubemaps = seq(object, "m_BakedReflectionProbeCubemaps");
    let probe_ids = seq(object, "m_BakedReflectionProbes");
    let with_sky = cubemaps.len() == probe_ids.len() + 1;
    let default_reflection = with_sky.then(|| cubemaps.last().and_then(&ptr)).flatten();
    let reflection_probes = probe_ids
        .iter()
        .enumerate()
        .map(|(k, i)| {
            (
                SceneObjectId {
                    object: scalar(i, "targetObject").unwrap_or(0),
                    prefab: scalar(i, "targetPrefab").unwrap_or(0),
                },
                cubemaps.get(k).and_then(&ptr),
            )
        })
        .collect();
    let lightmaps = seq(object, "m_Lightmaps")
        .iter()
        .map(|m| ["m_Lightmap", "m_DirLightmap", "m_ShadowMask"].map(|k| m.get(k).and_then(&ptr)))
        .collect();
    let id = |v: &Value| SceneObjectId {
        object: scalar(v, "targetObject").unwrap_or(0),
        prefab: scalar(v, "targetPrefab").unwrap_or(0),
    };
    let xyzw = |v: Option<&Value>| {
        v.and_then(|v| vector(v, ["x", "y", "z", "w"]))
            .unwrap_or([1.0, 1.0, 0.0, 0.0])
    };
    let renderers = seq(object, "m_LightmappedRendererData")
        .iter()
        .zip(seq(object, "m_LightmappedRendererDataIDs"))
        .map(|(d, i)| RendererLighting {
            id: id(i),
            lightmap_index: scalar(d, "lightmapIndex").unwrap_or(0xFFFF),
            lightmap_st: xyzw(d.get("lightmapST")),
            lightmap_index_dynamic: scalar(d, "lightmapIndexDynamic").unwrap_or(0xFFFF),
            lightmap_st_dynamic: xyzw(d.get("lightmapSTDynamic")),
        })
        .collect();
    let lights = seq(object, "m_LightBakingOutputs")
        .iter()
        .zip(seq(object, "m_Lights"))
        .map(|(o, i)| {
            let mode = o.get("lightmapBakeMode");
            LightOutput {
                id: id(i),
                probe_occlusion_light_index: scalar(o, "probeOcclusionLightIndex").unwrap_or(-1),
                occlusion_mask_channel: scalar(o, "occlusionMaskChannel").unwrap_or(-1),
                lightmap_bake_type: mode
                    .and_then(|m| scalar(m, "lightmapBakeType"))
                    .unwrap_or(4),
                mixed_lighting_mode: mode
                    .and_then(|m| scalar(m, "mixedLightingMode"))
                    .unwrap_or(0),
                is_baked: matches!(o.get("isBaked").and_then(Value::as_str), Some("true" | "1")),
            }
        })
        .collect();
    // The precomputed realtime GI payload (a bundle of per-system data; empty without it).
    let has_realtime_gi = object
        .get("m_EnlightenData")
        .and_then(Value::as_str)
        .is_some_and(|bytes| !bytes.is_empty());
    let (probes, external_probes) = match object.get("m_LightProbes").and_then(&ptr) {
        Some(ObjectPtr {
            guid: None,
            path_id,
        }) => (Some(local_probes(path_id, has_realtime_gi)?), None),
        Some(ext) => (None, Some(ext)),
        None => (None, None),
    };
    Ok(LightingData {
        name,
        lightmaps_mode,
        ambient_probe,
        default_reflection,
        reflection_probes,
        lightmaps,
        renderers,
        lights,
        probes,
        external_probes,
        has_realtime_gi,
    })
}

/// A fixed array of four numbers: a sequence, or (SInt8 elements) the bytes as hex.
fn four<T: std::str::FromStr + Default + Copy + From<i8>>(v: &Value, key: &str) -> Result<[T; 4]> {
    let field = v
        .get(key)
        .with_context(|| format!("a probe occlusion without {key}"))?;
    let mut out = [T::default(); 4];
    if let Some(items) = field.as_seq() {
        anyhow::ensure!(
            items.len() == 4,
            "{key} has {} elements, not 4",
            items.len()
        );
        for (o, item) in out.iter_mut().zip(items) {
            *o = item
                .as_str()
                .and_then(|s| s.parse().ok())
                .with_context(|| format!("a malformed {key}"))?;
        }
    } else {
        let hex = field
            .as_str()
            .with_context(|| format!("a malformed {key}"))?;
        anyhow::ensure!(
            hex.is_ascii() && hex.len() == 8,
            "{key} must be 8 ASCII hex digits"
        );
        for (k, o) in out.iter_mut().enumerate() {
            let byte = u8::from_str_radix(&hex[2 * k..2 * k + 2], 16)
                .with_context(|| format!("a malformed {key}"))?;
            *o = T::from(byte as i8);
        }
    }
    Ok(out)
}

/// A LightProbes object's probes and tetrahedralization; `realtime_gi`: the lighting data holds
/// precomputed realtime GI, whose probes may have no baked coefficients.
pub fn read_light_probes(object: &Value, realtime_gi: bool) -> Result<LightProbeData> {
    let data = object.get("m_Data").context("light probes without data")?;
    let xyz = |v: &Value| vector(v, ["x", "y", "z"]).context("a malformed vector");
    let positions = seq(data, "m_Positions")
        .iter()
        .map(xyz)
        .collect::<Result<Vec<_>>>()?;
    let coefficients = seq(object, "m_BakedCoefficients")
        .iter()
        .map(|v| sh27(v).context("a probe with fewer than 27 coefficients"))
        .collect::<Result<Vec<_>>>()?;
    // Probes precomputed for realtime GI only have positions and no baked coefficients
    // (LightProbes.bakedProbes is empty: tests/projects/realtimegi).
    let realtime_only = realtime_gi && coefficients.is_empty();
    if !realtime_only && coefficients.len() != positions.len() {
        anyhow::bail!(
            "{} light probe positions but {} baked probes",
            positions.len(),
            coefficients.len()
        );
    }
    let tetrahedralization = data
        .get("m_Tetrahedralization")
        .context("light probes without cells")?;
    let tetrahedra = seq(tetrahedralization, "m_Tetrahedra")
        .iter()
        .map(|t| {
            let four = |name: &str| -> Result<[i32; 4]> {
                let mut out = [0; 4];
                for (k, o) in out.iter_mut().enumerate() {
                    *o = scalar(t, &format!("{name}[{k}]")).context("a malformed cell")?;
                }
                Ok(out)
            };
            let m = t.get("matrix").context("a cell without a matrix")?;
            let mut matrix = [0.0; 12];
            for (k, o) in matrix.iter_mut().enumerate() {
                *o = scalar(m, &format!("e{}{}", k / 4, k % 4))
                    .context("a malformed cell matrix")?;
            }
            Ok(Tetrahedron {
                indices: four("indices")?,
                neighbors: four("neighbors")?,
                matrix,
            })
        })
        .collect::<Result<Vec<_>>>()?;
    let hull_rays = seq(tetrahedralization, "m_HullRays")
        .iter()
        .map(xyz)
        .collect::<Result<Vec<_>>>()?;
    let occlusion = seq(object, "m_BakedLightOcclusion")
        .iter()
        .map(|o| {
            Ok(ProbeOcclusion {
                light_index: four(o, "m_ProbeOcclusionLightIndex")?,
                occlusion: four(o, "m_Occlusion")?,
                mask_channel: four(o, "m_OcclusionMaskChannel")?,
            })
        })
        .collect::<Result<Vec<_>>>()?;
    if !occlusion.is_empty() && occlusion.len() != positions.len() {
        anyhow::bail!(
            "{} light probe positions but {} probe occlusions",
            positions.len(),
            occlusion.len()
        );
    }
    Ok(LightProbeData {
        positions,
        coefficients,
        tetrahedra,
        hull_rays,
        occlusion,
    })
}

/// Resolves external `LightProbes` referenced by `data.external_probes` when no embedded probes
/// were decoded from `LightingDataAsset`.
pub fn resolve_external_probes(
    data: &LightingData,
    read_guid: impl FnOnce(&str) -> Result<Option<Vec<u8>>>,
) -> Result<Option<LightProbeData>> {
    if data.probes.is_some() {
        return Ok(None);
    }
    let Some(ext) = &data.external_probes else {
        return Ok(None);
    };
    let Some(ext_guid) = &ext.guid else {
        return Ok(None);
    };
    let Some(bytes) = read_guid(ext_guid)? else {
        return Ok(None);
    };
    try_read_light_probes_bytes(&bytes, ext.path_id, data.has_realtime_gi)
        .with_context(|| format!("decoding external LightProbes {} ({ext_guid})", ext.path_id))
}

/// Encodes a single float for the `lighting-data` JSON reply: a number, or for a non-finite value
/// its name (`"NaN"`, `"Infinity"`, `"-Infinity"`), which `serde_json` would otherwise write as
/// `null`.
pub fn json_float(value: f32) -> Json {
    if value.is_finite() {
        Json::from(value)
    } else if value.is_nan() {
        Json::from("NaN")
    } else if value > 0.0 {
        Json::from("Infinity")
    } else {
        Json::from("-Infinity")
    }
}

/// Encodes an iterator of floats using [`json_float`].
pub fn json_floats<'a>(values: impl IntoIterator<Item = &'a f32>) -> Json {
    Json::Array(values.into_iter().map(|&v| json_float(v)).collect())
}

/// Encodes a decoded [`LightingData`] (with optional already-resolved external `probes_override`)
/// into the JSON reply shape consumed by managed `RenderSettings.ReadLightingData` /
/// `BakedLighting.Read`.
pub fn lighting_data_to_json(
    data: &LightingData,
    self_guid: &str,
    probes_override: Option<&LightProbeData>,
) -> Json {
    let reference = |p: &Option<ObjectPtr>| match p {
        Some(p) => json!({ "guid": p.guid.as_deref().unwrap_or(self_guid), "fileId": p.path_id }),
        None => Json::Null,
    };
    let probes = probes_override.or(data.probes.as_ref()).map(|p| {
        json!({
            "positions": json_floats(p.positions.iter().flatten()),
            "coefficients": json_floats(p.coefficients.iter().flatten()),
            "tetrahedra": p.tetrahedra.iter().map(|t| json!({
                "indices": t.indices,
                "neighbors": t.neighbors,
                "matrix": json_floats(&t.matrix),
            })).collect::<Vec<_>>(),
            "hullRays": json_floats(p.hull_rays.iter().flatten()),
            "occlusion": p.occlusion.iter().map(|o| json!({
                "lights": o.light_index,
                "values": json_floats(&o.occlusion),
                "channels": o.mask_channel,
            })).collect::<Vec<_>>(),
        })
    });
    json!({
        "name": data.name,
        "lightmapsMode": data.lightmaps_mode,
        "ambientProbe": json_floats(&data.ambient_probe),
        "defaultReflection": reference(&data.default_reflection),
        "reflectionProbes": data.reflection_probes.iter().map(|(id, cubemap)| json!({
            "object": id.object,
            "prefab": id.prefab,
            "cubemap": reference(cubemap),
        })).collect::<Vec<_>>(),
        "lightmaps": data.lightmaps.iter().map(|[color, dir, mask]| json!({
            "color": reference(color),
            "dir": reference(dir),
            "shadowMask": reference(mask),
        })).collect::<Vec<_>>(),
        "renderers": data.renderers.iter().map(|r| json!({
            "object": r.id.object,
            "prefab": r.id.prefab,
            "index": r.lightmap_index,
            "st": json_floats(&r.lightmap_st),
            "indexDynamic": r.lightmap_index_dynamic,
            "stDynamic": json_floats(&r.lightmap_st_dynamic),
        })).collect::<Vec<_>>(),
        "lights": data.lights.iter().map(|l| json!({
            "object": l.id.object,
            "prefab": l.id.prefab,
            "probeOcclusionLightIndex": l.probe_occlusion_light_index,
            "occlusionMaskChannel": l.occlusion_mask_channel,
            "lightmapBakeType": l.lightmap_bake_type,
            "mixedLightingMode": l.mixed_lighting_mode,
            "isBaked": l.is_baked,
        })).collect::<Vec<_>>(),
        "probes": probes,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn yaml_lighting_data_with_embedded_probes_parses_and_encodes() {
        let mut sh_lines = String::new();
        for k in 0..27 {
            sh_lines.push_str(&format!("    sh[{k:2}]: {}\n", (k as f32) * 0.05));
        }
        let mut probe_sh_lines = String::new();
        for k in 0..27 {
            let prefix = if k == 0 { "  - " } else { "    " };
            probe_sh_lines.push_str(&format!("{prefix}sh[{k:2}]: {}\n", (k as f32) * 0.05));
        }
        let yaml = format!(
            "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!1120 &112000000\n\
LightingDataAsset:\n\
{ind}m_Name: TestYamlLighting\n\
{ind}m_LightmapsMode: 1\n\
{ind}m_BakedAmbientProbeInLinear:\n\
{sh_lines}\
{ind}m_Lightmaps:\n\
{ind}- m_Lightmap: {{fileID: 2800000, guid: aabbccddeeff00112233445566778899, type: 2}}\n\
{ind}  m_DirLightmap: {{fileID: 0}}\n\
{ind}  m_ShadowMask: {{fileID: 0}}\n\
{ind}m_LightmappedRendererData:\n\
{ind}- lightmapIndex: 0\n\
{ind}  lightmapST: {{x: 0.5, y: 0.5, z: 0.25, w: 0.25}}\n\
{ind}  lightmapIndexDynamic: 65535\n\
{ind}  lightmapSTDynamic: {{x: 1, y: 1, z: 0, w: 0}}\n\
{ind}m_LightmappedRendererDataIDs:\n\
{ind}- targetObject: 12345\n\
{ind}  targetPrefab: 67890\n\
{ind}m_Lights:\n\
{ind}- targetObject: 555\n\
{ind}  targetPrefab: 0\n\
{ind}m_LightBakingOutputs:\n\
{ind}- probeOcclusionLightIndex: 0\n\
{ind}  occlusionMaskChannel: 0\n\
{ind}  lightmapBakeMode:\n\
{ind}    lightmapBakeType: 1\n\
{ind}    mixedLightingMode: 2\n\
{ind}  isBaked: 1\n\
{ind}m_LightProbes: {{fileID: 25800002}}\n\
--- !u!258 &25800002\n\
LightProbes:\n\
{ind}m_Data:\n\
{ind}  m_Positions:\n\
{ind}  - {{x: 0, y: 1, z: 2}}\n\
{ind}  m_Tetrahedralization:\n\
{ind}    m_Tetrahedra: []\n\
{ind}    m_HullRays: []\n\
{ind}m_BakedCoefficients:\n\
{probe_sh_lines}\
{ind}m_BakedLightOcclusion:\n\
{ind}- m_ProbeOcclusionLightIndex: [0, -1, -1, -1]\n\
{ind}  m_Occlusion: [0.75, 0, 0, 0]\n\
{ind}  m_OcclusionMaskChannel: 00ffffff\n",
            ind = "  "
        );
        let ld = try_read_lighting_data_bytes(yaml.as_bytes(), 112000000)
            .unwrap()
            .expect("YAML LightingDataAsset parses");
        assert_eq!(ld.name, "TestYamlLighting");
        assert_eq!(ld.lightmaps_mode, 1);
        assert_eq!(ld.ambient_probe.len(), 27);
        assert!((ld.ambient_probe[2] - 0.1).abs() < 1e-6);
        assert_eq!(ld.lightmaps.len(), 1);
        assert_eq!(
            ld.lightmaps[0][0],
            Some(ObjectPtr {
                guid: Some("aabbccddeeff00112233445566778899".into()),
                path_id: 2800000,
            })
        );
        assert_eq!(ld.renderers.len(), 1);
        assert_eq!(ld.renderers[0].id.object, 12345);
        assert_eq!(ld.renderers[0].id.prefab, 67890);
        assert_eq!(ld.lights.len(), 1);
        assert!(ld.lights[0].is_baked);
        let probes = ld.probes.as_ref().expect("embedded YAML LightProbes");
        assert_eq!(probes.positions, vec![[0.0, 1.0, 2.0]]);
        assert_eq!(probes.occlusion[0].mask_channel, [0, -1, -1, -1]);

        let reply = lighting_data_to_json(&ld, "11111111111111111111111111111111", None);
        assert_eq!(reply["name"], "TestYamlLighting");
        assert_eq!(reply["probes"]["positions"], json!([0.0, 1.0, 2.0]));
    }

    #[test]
    fn external_light_probes_pointer_is_preserved_for_caller_resolution() {
        let mut sh_lines = String::new();
        for k in 0..27 {
            sh_lines.push_str(&format!("    sh[{k:2}]: 0\n"));
        }
        let yaml = format!(
            "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!1120 &112000000\n\
LightingDataAsset:\n\
{ind}m_Name: ExternalProbes\n\
{ind}m_BakedAmbientProbeInLinear:\n\
{sh_lines}\
{ind}m_LightProbes: {{fileID: 25800002, guid: 0123456789abcdef0123456789abcdef, type: 2}}\n",
            ind = "  "
        );
        let ld = try_read_lighting_data_bytes(yaml.as_bytes(), 112000000)
            .unwrap()
            .expect("parses with external probes");
        assert!(ld.probes.is_none());
        assert_eq!(
            ld.external_probes,
            Some(ObjectPtr {
                guid: Some("0123456789abcdef0123456789abcdef".into()),
                path_id: 25800002,
            })
        );
    }

    #[test]
    fn corrupt_or_incomplete_lighting_data_errors_without_panicking() {
        // Truncated/corrupt binary bytes fail cleanly.
        assert!(try_read_lighting_data_bytes(b"\x00\x00\x00\x20bad-header", 112000000).is_err());
        // Old-version/incomplete YAML missing m_BakedAmbientProbeInLinear fails cleanly.
        let incomplete_yaml = "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!1120 &112000000\n\
LightingDataAsset:\n\
  m_Name: LegacyIncomplete\n\
  m_LightmapsMode: 0\n";
        let err = try_read_lighting_data_bytes(incomplete_yaml.as_bytes(), 112000000)
            .unwrap_err()
            .to_string();
        assert!(err.contains("ambient probe"), "{err}");
        // Non-ASCII 8-byte string in m_OcclusionMaskChannel must return Err without panicking.
        let mut sh_lines = String::new();
        for k in 0..27 {
            let prefix = if k == 0 { "  - " } else { "    " };
            sh_lines.push_str(&format!("{prefix}sh[{k:2}]: 0\n"));
        }
        let non_ascii_probes = format!(
            "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!258 &25800002\n\
LightProbes:\n\
  m_Data:\n\
    m_Positions:\n\
    - {{x: 0, y: 0, z: 0}}\n\
    m_Tetrahedralization:\n\
      m_Tetrahedra: []\n\
      m_HullRays: []\n\
  m_BakedCoefficients:\n\
{sh_lines}\
  m_BakedLightOcclusion:\n\
  - m_ProbeOcclusionLightIndex: [0, -1, -1, -1]\n\
    m_Occlusion: [1, 0, 0, 0]\n\
    m_OcclusionMaskChannel: \u{00E9}\u{00E9}\u{00E9}\u{00E9}\n"
        );
        assert!(try_read_light_probes_bytes(non_ascii_probes.as_bytes(), 25800002, false).is_err());
    }
}
