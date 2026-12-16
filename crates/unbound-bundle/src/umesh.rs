//! Packed model container (`.umesh`) for standalone mobile builds.
//!
//! Stores a host-imported model's binary-encoded Unity documents (`unbound_scene::encode_documents`,
//! covering `GameObject`, `Transform`, `Mesh`, `Material`, `SkinnedMeshRenderer`, `AnimationClip`,
//! and `Avatar`) alongside LZ4-compressed `model-mesh` JSON payloads for O(1) indexed mesh lookup
//! at runtime without shipping `ufbx` or raw `.fbx`/`.obj` sources.

use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;

use anyhow::{Context, Result, bail};

pub const UMESH_MAGIC: &[u8; 4] = b"UMSH";
pub const UMESH_FORMAT_VERSION: u16 = 2;
const HEADER_LEN: usize = 24;
/// Upper bound on a single decompressed `model-mesh` JSON payload to prevent OOM aborts on
/// corrupted `.umesh` files.
const MAX_DECOMPRESSED_MESH_BYTES: usize = 128 * 1024 * 1024;
/// Upper bound on a decompressed `.umesh` `UYB2` document blob to prevent OOM aborts on
/// corrupted `.umesh` files.
const MAX_DECOMPRESSED_DOCS_BYTES: usize = 128 * 1024 * 1024;

/// Encodes a model's binary document blob and per-mesh JSON payloads into a `.umesh` buffer.
pub fn encode(main_file_id: i64, docs_blob: &[u8], mesh_jsons: &[Vec<u8>]) -> Result<Vec<u8>> {
    let compressed_docs = lz4_flex::compress_prepend_size(docs_blob);
    let docs_len: u32 = compressed_docs
        .len()
        .try_into()
        .context("umesh compressed docs blob exceeds 4 GiB")?;
    let mesh_count: u32 = mesh_jsons
        .len()
        .try_into()
        .context("umesh mesh count exceeds u32::MAX")?;

    let compressed: Vec<Vec<u8>> = mesh_jsons
        .iter()
        .map(|raw| lz4_flex::compress_prepend_size(raw))
        .collect();

    let dir_offset = HEADER_LEN
        .checked_add(compressed_docs.len())
        .context("umesh directory offset overflow")?;
    let dir_bytes = compressed
        .len()
        .checked_mul(8)
        .context("umesh directory size overflow")?;
    let payload_start = dir_offset
        .checked_add(dir_bytes)
        .context("umesh payload start overflow")?;
    let mut total_size = payload_start;
    for chunk in &compressed {
        total_size = total_size
            .checked_add(chunk.len())
            .context("umesh total size overflow")?;
    }

    let mut out = Vec::with_capacity(total_size);
    out.extend_from_slice(UMESH_MAGIC);
    out.extend_from_slice(&UMESH_FORMAT_VERSION.to_le_bytes());
    out.extend_from_slice(&0u16.to_le_bytes());
    out.extend_from_slice(&main_file_id.to_le_bytes());
    out.extend_from_slice(&docs_len.to_le_bytes());
    out.extend_from_slice(&mesh_count.to_le_bytes());
    out.extend_from_slice(&compressed_docs);

    let mut cursor = payload_start;
    for chunk in &compressed {
        let off: u32 = cursor
            .try_into()
            .context("umesh payload offset exceeds 4 GiB")?;
        let len: u32 = chunk
            .len()
            .try_into()
            .context("umesh compressed mesh exceeds 4 GiB")?;
        out.extend_from_slice(&off.to_le_bytes());
        out.extend_from_slice(&len.to_le_bytes());
        cursor = cursor
            .checked_add(chunk.len())
            .context("umesh payload cursor overflow")?;
    }
    for chunk in &compressed {
        out.extend_from_slice(chunk);
    }
    Ok(out)
}

/// Returns true when `bytes` begins with the `.umesh` magic header.
pub fn is_umesh(bytes: &[u8]) -> bool {
    bytes.len() >= 4 && &bytes[..4] == UMESH_MAGIC
}

struct Header {
    main_file_id: i64,
    docs_len: usize,
    mesh_count: usize,
}

fn parse_header_bytes(header: &[u8; HEADER_LEN], total_len: u64) -> Result<Header> {
    if &header[..4] != UMESH_MAGIC {
        bail!("invalid .umesh magic");
    }
    let version = u16::from_le_bytes([header[4], header[5]]);
    if version != UMESH_FORMAT_VERSION {
        bail!("unsupported .umesh format version {version}");
    }
    let main_file_id = i64::from_le_bytes(header[8..16].try_into()?);
    let docs_len = u32::from_le_bytes(header[16..20].try_into()?) as usize;
    let mesh_count = u32::from_le_bytes(header[20..24].try_into()?) as usize;
    let dir_bytes = mesh_count
        .checked_mul(8)
        .context("umesh directory size overflow")?;
    let dir_end = (HEADER_LEN as u64)
        .checked_add(docs_len as u64)
        .and_then(|n| n.checked_add(dir_bytes as u64))
        .context("umesh header size overflow")?;
    if total_len < dir_end {
        bail!("truncated .umesh body");
    }
    Ok(Header {
        main_file_id,
        docs_len,
        mesh_count,
    })
}

fn parse_header(bytes: &[u8]) -> Result<Header> {
    if bytes.len() < HEADER_LEN {
        bail!("truncated .umesh header ({} bytes)", bytes.len());
    }
    let header: &[u8; HEADER_LEN] = bytes[..HEADER_LEN].try_into()?;
    parse_header_bytes(header, bytes.len() as u64)
}

fn decompress_mesh_chunk(compressed: &[u8], index: usize) -> Result<Vec<u8>> {
    if compressed.len() < 4 {
        bail!("truncated .umesh compressed mesh {index}");
    }
    let uncompressed_len = u32::from_le_bytes(compressed[..4].try_into()?) as usize;
    if uncompressed_len > MAX_DECOMPRESSED_MESH_BYTES {
        bail!(
            ".umesh mesh {index} uncompressed size {uncompressed_len} exceeds limit {MAX_DECOMPRESSED_MESH_BYTES}"
        );
    }
    lz4_flex::decompress_size_prepended(compressed)
        .map_err(|e| anyhow::anyhow!("decompressing .umesh mesh {index}: {e}"))
}

fn decompress_docs_blob(compressed: &[u8]) -> Result<Vec<u8>> {
    if compressed.len() < 4 {
        bail!("truncated .umesh compressed docs blob");
    }
    let uncompressed_len = u32::from_le_bytes(compressed[..4].try_into()?) as usize;
    if uncompressed_len > MAX_DECOMPRESSED_DOCS_BYTES {
        bail!(
            ".umesh docs blob uncompressed size {uncompressed_len} exceeds limit {MAX_DECOMPRESSED_DOCS_BYTES}"
        );
    }
    lz4_flex::decompress_size_prepended(compressed)
        .map_err(|e| anyhow::anyhow!("decompressing .umesh docs blob: {e}"))
}

/// Reads the main sub-asset `fileID` recorded in the `.umesh` header.
pub fn read_main_file_id(bytes: &[u8]) -> Result<i64> {
    Ok(parse_header(bytes)?.main_file_id)
}

/// Reads only the 24-byte header from a `.umesh` file on disk to obtain its `main_file_id`.
pub fn read_main_file_id_from_file(path: &Path) -> Result<i64> {
    let mut file = File::open(path)?;
    let total_len = file.metadata()?.len();
    let mut header = [0u8; HEADER_LEN];
    file.read_exact(&mut header)?;
    Ok(parse_header_bytes(&header, total_len)?.main_file_id)
}

/// Reads and decompresses the pre-encoded `unbound_scene` document blob from a `.umesh` buffer.
pub fn read_docs_blob(bytes: &[u8]) -> Result<Vec<u8>> {
    let h = parse_header(bytes)?;
    decompress_docs_blob(&bytes[HEADER_LEN..HEADER_LEN + h.docs_len])
}

/// Reads and decompresses only the header and document blob from a `.umesh` file on disk.
pub fn read_docs_blob_from_file(path: &Path) -> Result<Vec<u8>> {
    let mut file = File::open(path)?;
    let total_len = file.metadata()?.len();
    let mut header = [0u8; HEADER_LEN];
    file.read_exact(&mut header)?;
    let h = parse_header_bytes(&header, total_len)?;
    let mut docs = vec![0u8; h.docs_len];
    file.read_exact(&mut docs)?;
    decompress_docs_blob(&docs)
}

/// Decompresses and returns the `model-mesh` JSON bytes for mesh `index`.
pub fn read_mesh_json(bytes: &[u8], index: usize) -> Result<Vec<u8>> {
    let h = parse_header(bytes)?;
    if index >= h.mesh_count {
        bail!("no such mesh {index} (umesh has {} mesh(es))", h.mesh_count);
    }
    let entry_off = HEADER_LEN + h.docs_len + index * 8;
    let off = u32::from_le_bytes(bytes[entry_off..entry_off + 4].try_into()?) as usize;
    let len = u32::from_le_bytes(bytes[entry_off + 4..entry_off + 8].try_into()?) as usize;
    let end = off.checked_add(len).context("umesh mesh slice overflow")?;
    let compressed = bytes
        .get(off..end)
        .context("truncated .umesh mesh payload")?;
    decompress_mesh_chunk(compressed, index)
}

/// Seeks directly to the directory entry and compressed chunk for mesh `index` on disk.
pub fn read_mesh_json_from_file(path: &Path, index: usize) -> Result<Vec<u8>> {
    let mut file = File::open(path)?;
    let total_len = file.metadata()?.len();
    let mut header = [0u8; HEADER_LEN];
    file.read_exact(&mut header)?;
    let h = parse_header_bytes(&header, total_len)?;
    if index >= h.mesh_count {
        bail!("no such mesh {index} (umesh has {} mesh(es))", h.mesh_count);
    }
    let entry_off = (HEADER_LEN as u64) + (h.docs_len as u64) + (index as u64) * 8;
    file.seek(SeekFrom::Start(entry_off))?;
    let mut entry = [0u8; 8];
    file.read_exact(&mut entry)?;
    let off = u32::from_le_bytes(entry[0..4].try_into()?) as u64;
    let len = u32::from_le_bytes(entry[4..8].try_into()?) as usize;
    let end = off
        .checked_add(len as u64)
        .context("umesh mesh slice overflow")?;
    if end > total_len {
        bail!("truncated .umesh mesh payload");
    }
    file.seek(SeekFrom::Start(off))?;
    let mut compressed = vec![0u8; len];
    file.read_exact(&mut compressed)?;
    decompress_mesh_chunk(&compressed, index)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn umesh_round_trips_docs_and_indexed_meshes() {
        let docs = b"binary-encoded-docs-payload";
        let m0 = br#"{"name":"MeshA","vertexCount":3,"readable":false}"#.to_vec();
        let m1 = br#"{"name":"MeshB","vertexCount":6,"readable":true}"#.to_vec();
        let encoded = encode(919132149155446097, docs, &[m0.clone(), m1.clone()]).unwrap();

        assert!(is_umesh(&encoded));
        assert_eq!(read_main_file_id(&encoded).unwrap(), 919132149155446097);
        assert_eq!(read_docs_blob(&encoded).unwrap(), docs);
        assert_eq!(read_mesh_json(&encoded, 0).unwrap(), m0);
        assert_eq!(read_mesh_json(&encoded, 1).unwrap(), m1);
        assert!(read_mesh_json(&encoded, 2).is_err());

        let tmp =
            std::env::temp_dir().join(format!("unbound_umesh_test_{}.umesh", std::process::id()));
        std::fs::write(&tmp, &encoded).unwrap();
        assert_eq!(
            read_main_file_id_from_file(&tmp).unwrap(),
            919132149155446097
        );
        assert_eq!(read_docs_blob_from_file(&tmp).unwrap(), docs);
        assert_eq!(read_mesh_json_from_file(&tmp, 0).unwrap(), m0);
        assert_eq!(read_mesh_json_from_file(&tmp, 1).unwrap(), m1);
        assert!(read_mesh_json_from_file(&tmp, 2).is_err());
        let _ = std::fs::remove_file(&tmp);
    }

    #[test]
    fn umesh_rejects_bad_magic_version_and_oversized_decompression() {
        assert!(!is_umesh(b"NOT!"));
        assert!(read_docs_blob(b"NOT!").is_err());
        let mut bad = encode(1, b"x", &[b"{}".to_vec()]).unwrap();
        bad[4] = 99;
        assert!(read_docs_blob(&bad).is_err());

        // Corrupt prepended LZ4 uncompressed size for docs blob to exceed MAX_DECOMPRESSED_DOCS_BYTES.
        let mut huge_docs = encode(1, b"x", &[b"{}".to_vec()]).unwrap();
        huge_docs[HEADER_LEN..HEADER_LEN + 4].copy_from_slice(&u32::MAX.to_le_bytes());
        assert!(read_docs_blob(&huge_docs).is_err());

        // Corrupt prepended LZ4 uncompressed size for mesh payload to exceed MAX_DECOMPRESSED_MESH_BYTES.
        let mut huge = encode(1, b"x", &[b"{}".to_vec()]).unwrap();
        let docs_len = u32::from_le_bytes(huge[16..20].try_into().unwrap()) as usize;
        let off = u32::from_le_bytes(
            huge[HEADER_LEN + docs_len..HEADER_LEN + docs_len + 4]
                .try_into()
                .unwrap(),
        ) as usize;
        huge[off..off + 4].copy_from_slice(&u32::MAX.to_le_bytes());
        assert!(read_mesh_json(&huge, 0).is_err());
    }

    #[test]
    fn umesh_compresses_repetitive_docs_blob() {
        let mut docs = b"UYB2".to_vec();
        for _ in 0..512 {
            docs.extend_from_slice(b"AnimationClip\0m_RotationCurves\0m_PositionCurves\0");
        }
        let encoded = encode(100000, &docs, &[]).unwrap();
        assert!(
            encoded.len() < docs.len() / 4,
            "expected >4x docs compression in .umesh v2, got {} -> {}",
            docs.len(),
            encoded.len()
        );
        assert_eq!(read_docs_blob(&encoded).unwrap(), docs);
    }

    #[test]
    fn umesh_preserves_normals_bone_weights_and_bindposes() {
        let docs = b"skinned-model-docs";
        let payload = br#"{
            "name": "HeroMesh",
            "vertexCount": 2,
            "positions": "AAAAAAAAAAAAAAAAAACAPwAAAAAAAAAA",
            "normals": "AAAAAAAAgD8AAAAAAAAAAAAAgD8AAAAA",
            "boneWeights": "AAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAACAPwAAAAAAAAAAAAAA",
            "bindPoses": "AACAPwAAAAAAAAAAAAAAAAAAAAAAAIA/AAAAAAAAAAAAAAAAAAAAAAAAgD8AAAAAAAAAAAAAAAAAAAAAAACAPw==",
            "readable": false
        }"#
        .to_vec();
        let encoded = encode(123456, docs, &[payload.clone()]).unwrap();
        let decoded = read_mesh_json(&encoded, 0).unwrap();
        assert_eq!(decoded, payload);
        let parsed: serde_json::Value = serde_json::from_slice(&decoded).unwrap();
        assert_eq!(parsed["name"], "HeroMesh");
        assert!(!parsed["normals"].as_str().unwrap().is_empty());
        assert!(!parsed["boneWeights"].as_str().unwrap().is_empty());
        assert!(!parsed["bindPoses"].as_str().unwrap().is_empty());
    }

    #[test]
    fn umesh_preserves_tangents_uv0_to_uv7_blendshapes_and_submeshes() {
        let docs = b"full-featured-model-docs";
        let payload = br#"{
            "name": "FullMesh",
            "vertexCount": 3,
            "positions": "AAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAgD8AAAAAAAAA",
            "normals": "AAAAAAAAgD8AAAAAAAAAAAAAgD8AAAAAAAAAAAAAgD8AAAAA",
            "tangents": "AACAPwAAAAAAAAAAAACAPwAAgD8AAAAAAAAAAAAAgD8AAIA/AAAAAAAAAAAAgD8=",
            "uvs": [
                "AAAAAAAAAACAPwAAAAAAAAAAAACAPwAA",
                "AACAPwAAAAAAAAAAAAAAgD8AAAAAAAAA",
                "AAAAAAAAgD8AAAAAAAAAAAAAgD8AAAAA",
                "AACAPwAAgD8AAAAAAACAPwAAgD8AAAAA",
                "AAAAAAAAAAAAAAAAAACAPwAAAAAAAAAA",
                "AAAAAAAAAACAPwAAAAAAAAAAAAAAgD8A",
                "AACAPwAAAAAAAAAAAACAPwAAAAAAAAAA",
                "AAAAAAAAgD8AAAAAAACAPwAAgD8AAAAA"
            ],
            "submeshes": [[0, 1, 2], [2, 1, 0]],
            "blendShapes": [
                {
                    "name": "Smile",
                    "frames": [{"weight": 100.0, "deltaVertices": "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}]
                }
            ],
            "readable": true
        }"#
        .to_vec();
        let encoded = encode(4300000, docs, &[payload.clone()]).unwrap();
        let decoded = read_mesh_json(&encoded, 0).unwrap();
        assert_eq!(decoded, payload);
        let parsed: serde_json::Value = serde_json::from_slice(&decoded).unwrap();
        assert!(!parsed["tangents"].as_str().unwrap().is_empty());
        assert_eq!(parsed["uvs"].as_array().unwrap().len(), 8);
        assert_eq!(parsed["submeshes"].as_array().unwrap().len(), 2);
        assert_eq!(parsed["blendShapes"][0]["name"], "Smile");
    }
}
