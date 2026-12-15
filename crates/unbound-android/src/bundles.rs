//! Android UnityFS AssetBundle loader re-exported from `unbound_mobile_runtime::bundles`.

pub use unbound_mobile_runtime::bundles::{
    cache_form_request, close, close_request, decode_base64, documents, open, open_file,
    open_owned, open_request, read_stream_slice,
};

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use std::path::{Path, PathBuf};

    fn fixture_bundle_path() -> PathBuf {
        Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles/lz4/things")
    }

    fn fixture_crc(path: &Path) -> u32 {
        let manifest = std::fs::read_to_string(path.with_extension("manifest")).unwrap();
        manifest
            .lines()
            .find_map(|l| l.strip_prefix("CRC: "))
            .expect("CRC line in manifest")
            .trim()
            .parse()
            .unwrap()
    }

    #[test]
    fn open_file_reads_documents_and_closes_cleanly() {
        let path = fixture_bundle_path();
        if !path.is_file() {
            return;
        }
        let crc = fixture_crc(&path);
        let req = json!({
            "path": path.to_string_lossy(),
            "crc": crc,
            "reportCrc": true,
        })
        .to_string();
        let resp: serde_json::Value =
            serde_json::from_str(&open_request(&req, None).unwrap()).unwrap();
        let id = resp["id"].as_u64().unwrap();
        let file_path = resp["files"][0]["path"].as_str().unwrap();
        let docs = documents(&format!("bundle:{id}/{file_path}")).unwrap();
        assert!(!docs.is_empty());
        close(id);
        assert!(documents(&format!("bundle:{id}/{file_path}")).is_err());
    }
}
