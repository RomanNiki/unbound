//! Shared UnityFS AssetBundle registry, `.umesh` model container reader, and base64/path helpers
//! used by both `unbound-android` and `unbound-ios`.

use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock};

use anyhow::{Context, Result, bail};
use serde_json::json;
use unbound_bundle::bundle::{
    Archive, CrcMismatch, NODE_SERIALIZED, OpenBundle, cache_form, parse_documents_key,
};

fn bundles() -> &'static Mutex<HashMap<u64, Arc<OpenBundle>>> {
    static BUNDLES: OnceLock<Mutex<HashMap<u64, Arc<OpenBundle>>>> = OnceLock::new();
    BUNDLES.get_or_init(|| Mutex::new(HashMap::new()))
}

fn next_id() -> u64 {
    static NEXT: AtomicU64 = AtomicU64::new(1);
    NEXT.fetch_add(1, Ordering::Relaxed)
}

fn register_archive(archive: Archive) -> String {
    let files: Vec<_> = archive
        .nodes
        .iter()
        .map(|f| {
            json!({
                "path": f.path,
                "serialized": (f.flags & NODE_SERIALIZED) != 0,
            })
        })
        .collect();
    let id = next_id();
    let version = archive.unity_version.clone();
    bundles()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .insert(id, Arc::new(OpenBundle::new(archive)));
    json!({ "id": id, "files": files, "unityVersion": version }).to_string()
}

/// Opens a UnityFS archive from bytes, registers it under a fresh handle id, and returns the
/// JSON response expected by `UnityEngine.AssetBundle` (`id`, `files`, `unityVersion`).
pub fn open(data: &[u8], crc: u32) -> Result<String> {
    let archive = Archive::open_slice(data, crc)?;
    Ok(register_archive(archive))
}

/// Opens a UnityFS archive from owned bytes without copying when lazy chunked storage is selected.
pub fn open_owned(data: Vec<u8>, crc: u32) -> Result<String> {
    let archive = Archive::open_bytes(data, crc)?;
    Ok(register_archive(archive))
}

/// Normalizes a bundle path passed by C# (`file://...` URIs, backslashes, or extracted-dir
/// relative paths).
pub fn resolve_bundle_path(raw: &str, data_dir: Option<&Path>) -> PathBuf {
    let stripped = raw
        .strip_prefix("file://localhost/")
        .map(|rest| format!("/{rest}"))
        .unwrap_or_else(|| raw.strip_prefix("file://").unwrap_or(raw).to_string());
    let cleaned = stripped.replace('\\', "/");
    let decoded = percent_decode(&cleaned);
    let candidates = [Some(cleaned.as_str()), decoded.as_deref()];

    for cand in candidates.into_iter().flatten() {
        let direct = PathBuf::from(cand);
        if direct.is_file() {
            return direct;
        }
        if let Some(dir) = data_dir {
            let rel = cand.trim_start_matches('/');
            let local = dir.join(rel);
            if local.is_file() {
                return local;
            }
            let assets_local = dir.join("assets").join(rel);
            if assets_local.is_file() {
                return assets_local;
            }
        }
    }
    PathBuf::from(decoded.unwrap_or(cleaned))
}

pub fn percent_decode(input: &str) -> Option<String> {
    if !input.contains('%') {
        return None;
    }
    let bytes = input.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%'
            && i + 2 < bytes.len()
            && let Ok(hex) = std::str::from_utf8(&bytes[i + 1..i + 3])
            && let Ok(val) = u8::from_str_radix(hex, 16)
        {
            out.push(val);
            i += 3;
            continue;
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8(out).ok()
}

/// Opens an AssetBundle from a file path starting at byte `offset` using lazy chunked storage
/// when supported (LZ4/uncompressed blocks above threshold, with streaming CRC verification when
/// `crc != 0`).
pub fn open_file(path: &str, offset: u64, crc: u32, data_dir: Option<&Path>) -> Result<String> {
    let resolved = resolve_bundle_path(path, data_dir);
    let archive = Archive::open_file(&resolved, offset, crc)?;
    Ok(register_archive(archive))
}

/// Unloads an open AssetBundle by id.
pub fn close(id: u64) {
    bundles()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .remove(&id);
}

/// Copies a byte range `[offset..offset+size]` from an entry inside an open AssetBundle (used for
/// FSB5 `.resource` / `.resS` audio streams referenced by `AudioClip.ReadSerialized`).
pub fn read_stream_slice(
    bundle_id: u64,
    stream_name: &str,
    offset: usize,
    size: usize,
) -> Result<Vec<u8>> {
    let bundle = bundles()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .get(&bundle_id)
        .cloned()
        .with_context(|| format!("AssetBundle {bundle_id} is not open"))?;
    let bytes = bundle
        .archive
        .stream(stream_name, offset, size)
        .with_context(|| {
        format!(
            "stream '{stream_name}' slice {offset}..{} out of bounds in AssetBundle {bundle_id}",
            offset.saturating_add(size)
        )
    })?;
    Ok(bytes.into_owned())
}

/// Handles `Native.Call("bundle-open", request)`.
pub fn open_request(request: &str, data_dir: Option<&Path>) -> Result<String> {
    #[derive(serde::Deserialize)]
    #[serde(rename_all = "camelCase")]
    struct Request {
        #[serde(default)]
        path: Option<String>,
        #[serde(default)]
        offset: u64,
        #[serde(default)]
        data: Option<String>,
        #[serde(default)]
        crc: u32,
        #[serde(default)]
        report_crc: bool,
    }
    let r: Request = serde_json::from_str(request)?;
    let opened = match (r.path, r.data) {
        (Some(path), _) => open_file(&path, r.offset, r.crc, data_dir),
        (None, Some(data)) => {
            let bytes = decode_base64(&data).context("bundle data is not valid base64")?;
            open_owned(bytes, r.crc)
        }
        _ => bail!("bundle-open needs a path or data"),
    };
    match opened {
        Err(error) if r.report_crc => match error.downcast_ref::<CrcMismatch>() {
            Some(m) => Ok(json!({
                "crcMismatch": { "expected": m.expected, "actual": m.actual }
            })
            .to_string()),
            None => Err(error),
        },
        other => other,
    }
}

/// Handles `Native.Call("bundle-close", request)`.
pub fn close_request(request: &str) -> Result<String> {
    let id = serde_json::from_str::<serde_json::Value>(request)
        .ok()
        .and_then(|v| v.get("id").and_then(|x| x.as_u64()))
        .unwrap_or(0);
    if id != 0 {
        close(id);
    }
    Ok("{}".to_string())
}

/// Handles `Native.Call("bundle-cache-form", request)`: writes the downloaded archive to `dest`
/// in cache form (LZ4 when `compress` is true, uncompressed otherwise) and reports required bytes
/// and whether it was rewritten.
pub fn cache_form_request(request: &str) -> Result<String> {
    #[derive(serde::Deserialize)]
    struct Request {
        source: String,
        dest: String,
        #[serde(default)]
        compress: bool,
    }
    let r: Request = serde_json::from_str(request)?;
    let data = std::fs::read(&r.source)
        .with_context(|| format!("reading downloaded bundle {}", r.source))?;
    let form = cache_form(&data, r.compress)?;
    if let Some(parent) = Path::new(&r.dest).parent() {
        std::fs::create_dir_all(parent)?;
    }
    std::fs::write(&r.dest, &form.data)
        .with_context(|| format!("writing cached bundle {}", r.dest))?;
    Ok(json!({ "required": form.required_space, "rewritten": form.rewritten }).to_string())
}

/// Handles `Native.Call("model-mesh", request)` against `<models_dir>/<guid>.umesh`.
pub fn model_mesh_request(request: &str, models_dir: &Path) -> Result<String> {
    #[derive(serde::Deserialize)]
    struct Request {
        guid: String,
        #[serde(default)]
        index: usize,
    }
    let r: Request = serde_json::from_str(request)?;
    let guid = r.guid.trim().to_ascii_lowercase();
    if guid.is_empty()
        || !guid
            .bytes()
            .all(|b| b.is_ascii_hexdigit() || b == b'-' || b == b'_')
    {
        bail!("invalid model-mesh guid");
    }
    let path = models_dir.join(format!("{guid}.umesh"));
    let json_bytes =
        unbound_bundle::umesh::read_mesh_json_from_file(&path, r.index).with_context(|| {
            format!(
                "reading model-mesh {guid}[{}] from {}",
                r.index,
                path.display()
            )
        })?;
    String::from_utf8(json_bytes).context("model-mesh payload is not valid UTF-8")
}

/// Loads `YBinary` encoded documents from a packed `.umesh` file (`umesh:<rel_path>`).
pub fn load_umesh_documents(key: &str, unbound_dir: &Path) -> Result<Vec<u8>> {
    let rel = key
        .strip_prefix("umesh:")
        .context("expected umesh:<rel_path> key")?;
    let clean = rel.trim_start_matches('/');
    if clean.contains("..") {
        bail!("invalid umesh path");
    }
    let path = unbound_dir.join(clean);
    unbound_bundle::umesh::read_docs_blob_from_file(&path)
        .with_context(|| format!("reading packed model documents from {}", path.display()))
}

/// Loads and binary-encodes the documents of a serialized file inside an open bundle.
/// Supports `bundle:<id>/<file>` (full), `bundle:header:<id>/<file>` (`AssetBundle` 142 and
/// `MonoScript` 115 only), `bundle:ids:<id>/<file>#id1,id2,...` (selective object decode), and
/// `bundle:closure:<id>/<file>#seed1,seed2,...[|skip1,skip2,...]` (transitive local PPtr closure)
/// matching desktop `unbound-runtime::bundles`.
pub fn documents(key: &str) -> Result<Vec<u8>> {
    let (id, file, mode) = parse_documents_key(key)?;
    let bundle = bundles()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .get(&id)
        .cloned()
        .with_context(|| format!("bundle {id} is not loaded"))?;
    let docs = bundle.documents_for_request(file, mode, true)?;
    Ok(unbound_scene::encode_documents(&docs))
}

/// Strict standard base64 decoder shared across mobile bundle & font loaders.
pub fn decode_base64(input: &str) -> Result<Vec<u8>> {
    let mut out = Vec::with_capacity(input.len() * 3 / 4);
    let mut buf = [0u8; 4];
    let mut count = 0usize;
    let mut pad = 0usize;
    let mut finished = false;
    for b in input.bytes() {
        if b.is_ascii_whitespace() {
            continue;
        }
        if finished {
            bail!("trailing data after base64 padding");
        }
        let val = match b {
            b'A'..=b'Z' => {
                if pad > 0 {
                    bail!("invalid base64 data after padding");
                }
                b - b'A'
            }
            b'a'..=b'z' => {
                if pad > 0 {
                    bail!("invalid base64 data after padding");
                }
                b - b'a' + 26
            }
            b'0'..=b'9' => {
                if pad > 0 {
                    bail!("invalid base64 data after padding");
                }
                b - b'0' + 52
            }
            b'+' => {
                if pad > 0 {
                    bail!("invalid base64 data after padding");
                }
                62
            }
            b'/' => {
                if pad > 0 {
                    bail!("invalid base64 data after padding");
                }
                63
            }
            b'=' => {
                if count < 2 {
                    bail!("invalid base64 padding position");
                }
                pad += 1;
                0
            }
            _ => bail!("invalid base64 byte 0x{b:02x}"),
        };
        buf[count] = val;
        count += 1;
        if count == 4 {
            let n = (u32::from(buf[0]) << 18)
                | (u32::from(buf[1]) << 12)
                | (u32::from(buf[2]) << 6)
                | u32::from(buf[3]);
            out.push(((n >> 16) & 0xff) as u8);
            if pad < 2 {
                out.push(((n >> 8) & 0xff) as u8);
            }
            if pad == 0 {
                out.push((n & 0xff) as u8);
            } else {
                finished = true;
            }
            count = 0;
            pad = 0;
        }
    }
    if count != 0 {
        bail!("truncated base64 input");
    }
    Ok(out)
}

/// Standard base64 encoder.
pub fn base64_encode(input: &[u8]) -> String {
    const TABLE: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut out = String::with_capacity(input.len().div_ceil(3) * 4);
    for chunk in input.chunks(3) {
        let b0 = chunk[0] as u32;
        let b1 = if chunk.len() > 1 { chunk[1] as u32 } else { 0 };
        let b2 = if chunk.len() > 2 { chunk[2] as u32 } else { 0 };
        let n = (b0 << 16) | (b1 << 8) | b2;
        out.push(TABLE[((n >> 18) & 0x3F) as usize] as char);
        out.push(TABLE[((n >> 12) & 0x3F) as usize] as char);
        out.push(if chunk.len() > 1 {
            TABLE[((n >> 6) & 0x3F) as usize] as char
        } else {
            '='
        });
        out.push(if chunk.len() > 2 {
            TABLE[(n & 0x3F) as usize] as char
        } else {
            '='
        });
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn base64_roundtrip_and_invalid_rejected() {
        for sample in [
            b"".as_slice(),
            b"a",
            b"Hello",
            b"foobar",
            b"\x00\xff\x7f\x80",
        ] {
            let enc = base64_encode(sample);
            let dec = decode_base64(&enc).unwrap();
            assert_eq!(dec, sample);
        }
        assert!(decode_base64("SGVsbG8").is_err());
        assert!(decode_base64("===").is_err());
    }

    #[test]
    fn model_mesh_rejects_path_traversal() {
        let dir = Path::new("/nonexistent");
        assert!(model_mesh_request(r#"{"guid":"../etc/passwd","index":0}"#, dir).is_err());
        assert!(model_mesh_request(r#"{"guid":"","index":0}"#, dir).is_err());
    }

    #[test]
    fn bundle_header_and_ids_selective_documents_work() {
        let path = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles/lz4/things");
        if !path.is_file() {
            return;
        }
        let resp_str = open_file(&path.to_string_lossy(), 0, 0, None).unwrap();
        let resp: serde_json::Value = serde_json::from_str(&resp_str).unwrap();
        let id = resp["id"].as_u64().unwrap();
        let file_path = resp["files"]
            .as_array()
            .unwrap()
            .iter()
            .find(|f| f["serialized"].as_bool() == Some(true))
            .unwrap()["path"]
            .as_str()
            .unwrap()
            .to_string();

        let header_bytes = documents(&format!("bundle:header:{id}/{file_path}")).unwrap();
        let full_bytes = documents(&format!("bundle:{id}/{file_path}")).unwrap();
        assert!(!header_bytes.is_empty());
        assert!(
            header_bytes.len() <= full_bytes.len(),
            "header documents should not exceed full bundle documents"
        );

        let empty_ids = documents(&format!("bundle:ids:{id}/{file_path}#")).unwrap();
        assert!(!empty_ids.is_empty());
        assert!(documents(&format!("bundle:ids:{id}/{file_path}")).is_err());

        // Closure routing: malformed keys fail cleanly, valid closure decodes fewer bytes than
        // full, and repeating the same closure seed automatically skips already-decoded objects.
        assert!(documents(&format!("bundle:closure:{id}/{file_path}")).is_err());
        assert!(documents(&format!("bundle:closure:{id}/{file_path}#notanid")).is_err());
        assert!(documents(&format!("bundle:closure:{id}/{file_path}#1|badskip")).is_err());
        let arch = Archive::open_file(&path, 0, 0).unwrap();
        let full_docs = arch.documents(&file_path).unwrap();
        let go_id = full_docs.iter().find(|d| d.class_id == 1).unwrap().file_id;
        let first_closure = documents(&format!("bundle:closure:{id}/{file_path}#{go_id}")).unwrap();
        assert!(first_closure.len() < full_bytes.len());
        let repeat_closure =
            documents(&format!("bundle:closure:{id}/{file_path}#{go_id}")).unwrap();
        assert!(
            repeat_closure.len() < first_closure.len(),
            "repeating the same closure seed should skip already-decoded objects natively"
        );
        // Explicit `|skip` syntax is also accepted and honored.
        let explicit_skip =
            documents(&format!("bundle:closure:{id}/{file_path}#{go_id}|{go_id}")).unwrap();
        assert_eq!(explicit_skip, repeat_closure);

        close(id);
        assert!(documents(&format!("bundle:header:{id}/{file_path}")).is_err());
    }
}
