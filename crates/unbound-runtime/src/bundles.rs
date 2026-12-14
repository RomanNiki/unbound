//! Loaded AssetBundles (AssetBundle.LoadFromFile / LoadFromMemory): opened archives held by id
//! until the managed side unloads them (`Archive` keeps chunked LZ4/uncompressed bundles lazy when
//! `crc == 0`, and shares a single contiguous buffer across files when eager); their serialized
//! files' documents load through [`crate::state::load_documents`] with the key `bundle:<id>/<file>`,
//! their clips' audio through [`crate::state::import_audio`] with the key
//! `bundle:<id>/<stream>:<offset>:<size>:<sound>`.

use std::collections::HashMap;
use std::path::Path;
use std::sync::{Arc, Mutex, OnceLock};

use anyhow::{Context, Result};
use serde_json::json;
use unbound_assets::bundle::Archive;

fn bundles() -> &'static Mutex<HashMap<u64, Arc<Archive>>> {
    static BUNDLES: OnceLock<Mutex<HashMap<u64, Arc<Archive>>>> = OnceLock::new();
    BUNDLES.get_or_init(|| Mutex::new(HashMap::new()))
}

fn next_id() -> u64 {
    static NEXT: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(1);
    NEXT.fetch_add(1, std::sync::atomic::Ordering::Relaxed)
}

fn register_archive(archive: Archive) -> String {
    let files: Vec<_> = archive
        .nodes
        .iter()
        .map(|f| {
            json!({
                "path": f.path,
                "serialized": f.flags & unbound_assets::bundle::NODE_SERIALIZED != 0
            })
        })
        .collect();
    let id = next_id();
    let version = archive.unity_version.clone();
    bundles().lock().unwrap().insert(id, Arc::new(archive));
    json!({ "id": id, "files": files, "unityVersion": version }).to_string()
}

/// Opens an archive from its bytes: its id and files (path, whether serialized). A nonzero `crc` is
/// checked against its uncompressed content first ([`Archive::open_slice`]): a mismatch fails
/// before anything is registered.
pub fn open(data: &[u8], crc: u32) -> Result<String> {
    let archive = Archive::open_slice(data, crc)?;
    Ok(register_archive(archive))
}

/// Opens an archive from owned bytes without copying when lazy chunked storage is selected.
pub fn open_owned(data: Vec<u8>, crc: u32) -> Result<String> {
    let archive = Archive::open_bytes(Arc::from(data), crc)?;
    Ok(register_archive(archive))
}

pub fn open_file(path: &str, offset: u64, crc: u32) -> Result<String> {
    let archive = Archive::open_file(Path::new(path), offset, crc)?;
    Ok(register_archive(archive))
}

pub fn close(id: u64) {
    bundles().lock().unwrap().remove(&id);
}

/// The documents of a serialized file of a loaded archive, encoded for the managed side.
/// Prefixing `key` with `header:` decodes only `AssetBundle` (142) and `MonoScript` (115)
/// objects so opening an archive does not eagerly decode every asset payload; prefixing with
/// `ids:` and suffixing `#id1,id2,...` decodes only those `path_id` objects.
pub fn documents(key: &str) -> Result<Vec<u8>> {
    enum Mode {
        Full,
        Header,
        Ids(Vec<i64>),
    }
    let (mode, rest) = if let Some(rest) = key.strip_prefix("header:") {
        (Mode::Header, rest)
    } else if let Some(rest) = key.strip_prefix("ids:") {
        let (target, ids_str) = rest
            .rsplit_once('#')
            .context("a bundle ids key is bundle:ids:<id>/<file>#<id1>,<id2>,...")?;
        let mut ids = Vec::new();
        for part in ids_str.split(',').filter(|s| !s.is_empty()) {
            ids.push(part.parse::<i64>().context("bad bundle object path_id")?);
        }
        (Mode::Ids(ids), target)
    } else {
        (Mode::Full, key)
    };
    let (id, file) = rest
        .split_once('/')
        .context("a bundle document key is bundle:<id>/<file>")?;
    let id: u64 = id.parse().context("a bundle id is a number")?;
    let bundle = bundles()
        .lock()
        .unwrap()
        .get(&id)
        .cloned()
        .with_context(|| format!("bundle {id} is not loaded"))?;
    let docs = match mode {
        Mode::Header => bundle.header_documents(file)?,
        Mode::Ids(ids) => bundle.documents_for_ids(file, &ids)?,
        Mode::Full => bundle.documents(file)?,
    };
    Ok(unbound_scene::encode_documents(&docs))
}

/// The audio of a clip in a loaded archive: the FSB5 bank at `offset` (`size` bytes) of the stream
/// file, its sound `sound`, decoded.
pub fn audio(key: &str) -> Result<unbound_assets::fsb5::Decoded> {
    let key = key.strip_prefix("bundle:").unwrap_or(key);
    let (id, rest) = key
        .split_once('/')
        .context("a bundle audio key is bundle:<id>/<stream>:<offset>:<size>:<sound>")?;
    let mut parts = rest.rsplitn(4, ':');
    let (sound, size, offset, stream) = (parts.next(), parts.next(), parts.next(), parts.next());
    let (Some(sound), Some(size), Some(offset), Some(stream)) = (sound, size, offset, stream)
    else {
        anyhow::bail!("a bundle audio key is bundle:<id>/<stream>:<offset>:<size>:<sound>");
    };
    let id: u64 = id.parse().context("a bundle id is a number")?;
    let bundle = bundles()
        .lock()
        .unwrap()
        .get(&id)
        .cloned()
        .with_context(|| format!("bundle {id} is not loaded"))?;
    let bytes = bundle
        .stream(stream, offset.parse()?, size.parse()?)
        .with_context(|| {
            format!("the bundle has no audio data at {stream}:{offset} ({size} bytes)")
        })?;
    unbound_assets::fsb5::decode(&bytes, sound.parse()?)
}

#[cfg(test)]
mod tests {
    use super::*;
    use unbound_assets::bundle::Bundle;

    /// A mismatching CRC leaves no archive of those files loaded; the matching one registers it.
    #[test]
    fn a_crc_mismatch_registers_nothing() {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles/lz4/things");
        let manifest = std::fs::read_to_string(path.with_extension("manifest")).unwrap();
        let crc: u32 = manifest
            .lines()
            .find_map(|l| l.strip_prefix("CRC: "))
            .expect("a CRC line")
            .trim()
            .parse()
            .unwrap();
        let data = std::fs::read(&path).unwrap();
        let names: Vec<String> = Bundle::parse(&data)
            .unwrap()
            .files
            .into_iter()
            .map(|f| f.path)
            .collect();
        // Other tests open other archives concurrently: look for these files only.
        let loaded = || {
            bundles()
                .lock()
                .unwrap()
                .values()
                .filter(|b| b.nodes.iter().any(|f| names.contains(&f.path)))
                .count()
        };
        assert_eq!(loaded(), 0);
        let error = open(&data, crc ^ 1).unwrap_err();
        assert!(format!("{error:#}").contains("CRC mismatch"));
        assert_eq!(loaded(), 0);
        let info: serde_json::Value = serde_json::from_str(&open(&data, crc).unwrap()).unwrap();
        assert_eq!(loaded(), 1);
        close(info["id"].as_u64().unwrap());
        assert_eq!(loaded(), 0);
    }

    #[test]
    fn non_fsb5_tracker_bytes_fail_loudly() {
        let xm = std::fs::read(
            std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
                .join("../../tests/projects/audiotracker/Assets/Audio/tone.xm"),
        )
        .unwrap();
        let len = xm.len();
        let id = next_id();
        bundles().lock().unwrap().insert(
            id,
            Arc::new(Archive::from_bundle(Bundle {
                unity_version: "6000.0.71f1".to_string(),
                files: vec![unbound_assets::bundle::BundleFile {
                    path: "tracker.resS".to_string(),
                    flags: 0,
                    data: xm,
                }],
            })),
        );
        let result = audio(&format!("bundle:{id}/tracker.resS:0:{len}:0"));
        close(id);
        assert!(result.is_err());
    }
}
