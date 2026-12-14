//! Shared mobile `"lighting-data"` RPC handler for Android (`unbound-android`) and iOS
//! (`unbound-ios`).
//!
//! Resolves a scene's `m_LightingDataAsset` `{ guid, fileId }` through the platform's packed asset
//! index and decodes binary or YAML `LightingDataAsset` (class 1120) and `LightProbes` (class 258)
//! using [`unbound_bundle::lighting`].
use anyhow::{Context, Result};
use serde::Deserialize;
use std::path::PathBuf;
use unbound_bundle::lighting::{
    lighting_data_to_json, try_read_light_probes_bytes, try_read_lighting_data_bytes,
};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LightingDataRequest {
    guid: Option<String>,
    file_id: i64,
}

/// Handles the `"lighting-data"` native RPC on mobile runtimes.
///
/// Returns `"null"` when `guid` is absent/unknown (including an unpacked built-in resource file)
/// or when the referenced file contains no `LightingDataAsset` with `fileId`.
pub fn lighting_data_request(
    request: &str,
    resolve_guid: impl Fn(&str) -> Option<PathBuf>,
) -> Result<String> {
    let req: LightingDataRequest =
        serde_json::from_str(request).context("invalid lighting-data request")?;
    let Some(guid) = req.guid.as_deref().filter(|g| !g.is_empty()) else {
        return Ok("null".to_string());
    };
    let Some(path) = resolve_guid(guid) else {
        return Ok("null".to_string());
    };
    let bytes = std::fs::read(&path)
        .with_context(|| format!("reading packed lighting data {}", path.display()))?;
    let Some(data) = try_read_lighting_data_bytes(&bytes, req.file_id).with_context(|| {
        format!(
            "decoding lighting data {} of {}",
            req.file_id,
            path.display()
        )
    })?
    else {
        return Ok("null".to_string());
    };
    let external_probes = if data.probes.is_none()
        && let Some(ext) = &data.external_probes
        && let Some(ext_guid) = &ext.guid
        && let Some(ext_path) = resolve_guid(ext_guid)
    {
        let ext_bytes = std::fs::read(&ext_path).with_context(|| {
            format!(
                "reading external LightProbes {} of {}",
                ext.path_id,
                ext_path.display()
            )
        })?;
        try_read_light_probes_bytes(&ext_bytes, ext.path_id, data.has_realtime_gi).with_context(
            || {
                format!(
                    "decoding external LightProbes {} of {}",
                    ext.path_id,
                    ext_path.display()
                )
            },
        )?
    } else {
        None
    };
    Ok(lighting_data_to_json(&data, guid, external_probes.as_ref()).to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::path::Path;

    #[test]
    fn lighting_data_request_decodes_binary_baked_asset_and_handles_missing() {
        let asset = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/baked/Assets/Scenes/Baked/LightingData.asset");
        let guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        let resolver = |g: &str| {
            if g.eq_ignore_ascii_case(guid) {
                Some(asset.clone())
            } else {
                None
            }
        };

        let reply = lighting_data_request(
            &format!(r#"{{"guid":"{guid}","fileId":112000000}}"#),
            resolver,
        )
        .unwrap();
        let val: serde_json::Value = serde_json::from_str(&reply).unwrap();
        assert_eq!(val["ambientProbe"].as_array().unwrap().len(), 27);
        assert_eq!(val["lightmaps"].as_array().unwrap().len(), 1);
        assert_eq!(val["renderers"].as_array().unwrap().len(), 3);
        assert_eq!(val["lights"].as_array().unwrap().len(), 2);
        assert_eq!(val["probes"]["positions"].as_array().unwrap().len(), 18 * 3);
        assert_eq!(
            val["probes"]["coefficients"].as_array().unwrap().len(),
            18 * 27
        );
        assert_eq!(val["probes"]["tetrahedra"].as_array().unwrap().len(), 56);

        // Missing fileId or unknown GUID returns "null" cleanly.
        assert_eq!(
            lighting_data_request(
                &format!(r#"{{"guid":"{guid}","fileId":112000099}}"#),
                resolver,
            )
            .unwrap(),
            "null"
        );
        assert_eq!(
            lighting_data_request(
                r#"{"guid":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","fileId":112000000}"#,
                resolver,
            )
            .unwrap(),
            "null"
        );
    }
}
