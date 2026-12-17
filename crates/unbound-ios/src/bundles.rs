//! Thin iOS AssetBundle and `.umesh` dispatch adapter backed by `unbound_mobile_runtime::bundles`.

use anyhow::Result;

pub use unbound_mobile_runtime::bundles::{close, decode_base64, open, read_stream_slice};

/// Dispatches an iOS native control call (`bundle-open`, `bundle-close`, `bundle-cache-form`,
/// `model-mesh`, `model-messages`, `upload-model-mesh`, and `audio-*`).
pub fn handle_native_call(method: &str, request: &str) -> Result<String> {
    if let Some(audio_res) = crate::audio::handle_audio_call(method, request) {
        return audio_res;
    }
    let data_dir = crate::resources::bundle_data_dir();
    match method {
        "bundle-open" => unbound_mobile_runtime::bundles::open_request(request, Some(&data_dir)),
        "bundle-close" => unbound_mobile_runtime::bundles::close_request(request),
        "bundle-cache-form" => unbound_mobile_runtime::bundles::cache_form_request(request),
        "model-mesh" => {
            let models_dir = data_dir.join("unbound/assets/models");
            unbound_mobile_runtime::bundles::model_mesh_request(request, &models_dir)
        }
        "upload-model-mesh" => {
            #[derive(serde::Deserialize)]
            struct UploadModelMeshReq {
                handle: u64,
                guid: String,
                #[serde(default)]
                index: usize,
            }
            let models_dir = data_dir.join("unbound/assets/models");
            let uploaded = serde_json::from_str::<UploadModelMeshReq>(request)
                .map_err(anyhow::Error::from)
                .and_then(|r| {
                    let mesh_req = serde_json::json!({
                        "guid": r.guid,
                        "index": r.index,
                    })
                    .to_string();
                    let mesh_json = unbound_mobile_runtime::bundles::model_mesh_request(
                        &mesh_req,
                        &models_dir,
                    )?;
                    let owned = unbound_render::ffi::parse_umesh_json_to_owned_mesh(
                        mesh_json.as_bytes(),
                        unbound_mobile_runtime::bundles::decode_base64,
                    )?;
                    crate::unified_render::upload_imported_mesh(r.handle, owned);
                    Ok(())
                });
            match uploaded {
                Ok(()) => Ok("{}".to_string()),
                Err(err) => {
                    crate::ios_log_error(&format!("upload-model-mesh fallback ({err:#})"));
                    Ok("false".to_string())
                }
            }
        }
        "lighting-data" => unbound_mobile_runtime::lighting::lighting_data_request(
            request,
            crate::resources::resolve_asset_raw_guid,
        ),
        other => {
            if let Some(common_res) =
                unbound_mobile_runtime::rpc::handle_common_mobile_call(other, request)
            {
                return common_res;
            }
            crate::ios_log_error(&format!("unsupported iOS native RPC method: {other}"));
            anyhow::bail!("unsupported iOS native RPC method: {other}")
        }
    }
}

/// Opens an AssetBundle from a file path starting at byte `offset`.
pub fn open_file(path: &str, offset: u64, crc: u32) -> Result<String> {
    let data_dir = crate::resources::bundle_data_dir();
    unbound_mobile_runtime::bundles::open_file(path, offset, crc, Some(&data_dir))
}

/// Decodes a serialized file inside a loaded AssetBundle (or a packed `.umesh` model container
/// when `key` begins with `"umesh:"`) into `YBinary` encoded documents.
pub fn load_documents(key: &str) -> Result<Vec<u8>> {
    if key.starts_with("umesh:") {
        let unbound_dir = crate::resources::bundle_data_dir().join("unbound");
        return unbound_mobile_runtime::bundles::load_umesh_documents(key, &unbound_dir);
    }
    unbound_mobile_runtime::bundles::documents(key)
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn bundle_open_load_documents_and_close_lz4_and_lzma() {
        let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles");
        for kind in ["lz4", "lzma"] {
            let path = root.join(kind).join("things");
            if !path.is_file() {
                continue;
            }
            let req = json!({ "path": path.to_string_lossy() }).to_string();
            let resp_str = handle_native_call("bundle-open", &req).unwrap();
            let resp: serde_json::Value = serde_json::from_str(&resp_str).unwrap();
            let id = resp["id"].as_u64().unwrap();
            let files = resp["files"].as_array().unwrap();
            let serialized = files
                .iter()
                .find(|f| f["serialized"].as_bool() == Some(true))
                .expect("at least one serialized file");
            let file_path = serialized["path"].as_str().unwrap();
            let doc_bytes = load_documents(&format!("bundle:{id}/{file_path}")).unwrap();
            assert!(!doc_bytes.is_empty());
            let close_req = json!({ "id": id }).to_string();
            handle_native_call("bundle-close", &close_req).unwrap();
            assert!(load_documents(&format!("bundle:{id}/{file_path}")).is_err());
        }
    }

    #[test]
    fn model_messages_and_umesh_validation_contracts() {
        let msg = handle_native_call("model-messages", r#"{"guid":"abc"}"#).unwrap();
        let val: serde_json::Value = serde_json::from_str(&msg).unwrap();
        assert!(val.is_object());
        assert_eq!(val["errors"].as_array().map(Vec::len), Some(0));
        assert_eq!(val["warnings"].as_array().map(Vec::len), Some(0));
        assert!(handle_native_call("model-mesh", r#"{"guid":"../etc/passwd","index":0}"#).is_err());
        assert!(handle_native_call("model-mesh", r#"{"guid":"","index":0}"#).is_err());
    }

    #[test]
    fn unknown_ios_rpc_fails_explicitly_and_clipboard_and_upload_model_mesh_work() {
        let err = handle_native_call("nonexistent-ios-rpc", "{}").unwrap_err();
        assert!(
            err.to_string().contains("unsupported iOS native RPC"),
            "unexpected error: {err:#}"
        );

        handle_native_call("clipboard-set", r#"{"text":"ios-clip"}"#).unwrap();
        let clip: serde_json::Value =
            serde_json::from_str(&handle_native_call("clipboard-get", "{}").unwrap()).unwrap();
        assert_eq!(clip["text"], "ios-clip");

        // Valid .umesh upload returns "{}" instead of hardcoded "false".
        let _guard = crate::resources::TEST_INDEX_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let dir = std::env::temp_dir().join(format!("unbound-ios-umesh-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let models_dir = dir.join("unbound/assets/models");
        std::fs::create_dir_all(&models_dir).unwrap();
        let guid = "1234567890abcdef1234567890abcdef";
        let pos: Vec<u8> = [0.0f32, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0, 0.0]
            .iter()
            .flat_map(|f| f.to_le_bytes())
            .collect();
        let idx: Vec<u8> = [0u32, 1, 2].iter().flat_map(|i| i.to_le_bytes()).collect();
        let mesh_json = serde_json::json!({
            "positions": unbound_mobile_runtime::bundles::base64_encode(&pos),
            "submeshes": [unbound_mobile_runtime::bundles::base64_encode(&idx)],
        })
        .to_string();
        let umesh_bytes =
            unbound_bundle::umesh::encode(100000, &[0u8; 4], &[mesh_json.into_bytes()]).unwrap();
        std::fs::write(models_dir.join(format!("{guid}.umesh")), umesh_bytes).unwrap();
        crate::resources::load_from_data_dir(&dir, "6000.0.71f1");

        let uploaded = handle_native_call(
            "upload-model-mesh",
            &serde_json::json!({ "handle": 7, "guid": guid, "index": 0 }).to_string(),
        )
        .unwrap();
        assert_eq!(uploaded, "{}");

        let _ = std::fs::remove_dir_all(&dir);
    }
}
