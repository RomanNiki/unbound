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
        "model-messages" => Ok("{\"errors\":[]}".to_string()),
        "upload-model-mesh" => Ok("false".to_string()),
        "lighting-data" => unbound_mobile_runtime::lighting::lighting_data_request(
            request,
            crate::resources::resolve_asset_raw_guid,
        ),
        "realtime-gi-load" => Ok("null".to_string()),
        _ => Ok("{}".to_string()),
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
        assert!(handle_native_call("model-mesh", r#"{"guid":"../etc/passwd","index":0}"#).is_err());
        assert!(handle_native_call("model-mesh", r#"{"guid":"","index":0}"#).is_err());
    }
}
