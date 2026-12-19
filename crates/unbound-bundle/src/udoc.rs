//! Compressed binary Unity document container (`.udoc`) for standalone mobile builds.
//!
//! Wraps a `UYB2` binary document payload (`unbound_scene::encode_documents`) in an LZ4-compressed
//! envelope (`UDZ1`) whenever compression shrinks the file, while keeping raw `UYB2` passthrough
//! for tiny payloads and backward compatibility.
//!
//! Layout when compressed (`UDZ1`):
//! - `[0..4]`: magic `b"UDZ1"`
//! - `[4..8]`: `u32` little-endian uncompressed `UYB2` byte length
//! - `[8..]`: raw LZ4 block (`lz4_flex::block::compress`)

use anyhow::{Context, Result, bail};

pub const UDOC_RAW_MAGIC: &[u8; 4] = b"UYB2";
pub const UDOC_LZ4_MAGIC: &[u8; 4] = b"UDZ1";
/// Container format version (`1` = raw `UYB2`, `2` = optional `UDZ1` LZ4 envelope).
pub const UDOC_FORMAT_VERSION: u16 = 2;
const HEADER_LEN: usize = 8;
/// Upper bound on a single decompressed `.udoc` payload to guard against corrupt length headers.
const MAX_DECOMPRESSED_UDOC_BYTES: usize = 256 * 1024 * 1024;

/// Returns true when `bytes` starts with either a raw `UYB2` or compressed `UDZ1` `.udoc` header.
pub fn is_udoc(bytes: &[u8]) -> bool {
    bytes.len() >= 4 && (&bytes[..4] == UDOC_RAW_MAGIC || &bytes[..4] == UDOC_LZ4_MAGIC)
}

/// Encodes a `UYB2` document blob into a `.udoc` container, wrapping it in `UDZ1` LZ4 compression
/// whenever the compressed representation is strictly smaller than the raw `UYB2` bytes.
pub fn encode(uyb2: &[u8]) -> Result<Vec<u8>> {
    if uyb2.len() < 4 || &uyb2[..4] != UDOC_RAW_MAGIC {
        bail!("expected UYB2 payload when encoding .udoc");
    }
    let raw_len: u32 = uyb2
        .len()
        .try_into()
        .context(".udoc payload exceeds 4 GiB")?;
    let compressed = lz4_flex::block::compress(uyb2);
    if HEADER_LEN.saturating_add(compressed.len()) < uyb2.len() {
        let mut out = Vec::with_capacity(HEADER_LEN + compressed.len());
        out.extend_from_slice(UDOC_LZ4_MAGIC);
        out.extend_from_slice(&raw_len.to_le_bytes());
        out.extend_from_slice(&compressed);
        Ok(out)
    } else {
        Ok(uyb2.to_vec())
    }
}

/// Decodes a `.udoc` buffer (either raw `UYB2` or LZ4-compressed `UDZ1`) back into raw `UYB2`
/// bytes ready for `unbound_scene::decode_documents` or managed `YBinary` readers.
pub fn decode(bytes: &[u8]) -> Result<Vec<u8>> {
    if bytes.len() < 4 {
        bail!("truncated .udoc header ({} bytes)", bytes.len());
    }
    if &bytes[..4] == UDOC_RAW_MAGIC {
        return Ok(bytes.to_vec());
    }
    if &bytes[..4] != UDOC_LZ4_MAGIC {
        bail!("invalid .udoc magic");
    }
    if bytes.len() < HEADER_LEN {
        bail!("truncated UDZ1 .udoc header ({} bytes)", bytes.len());
    }
    let uncompressed_len = u32::from_le_bytes(bytes[4..8].try_into()?) as usize;
    if uncompressed_len < 4 {
        bail!("invalid UDZ1 .udoc uncompressed size {uncompressed_len}");
    }
    if uncompressed_len > MAX_DECOMPRESSED_UDOC_BYTES {
        bail!(
            "UDZ1 .udoc uncompressed size {uncompressed_len} exceeds limit {MAX_DECOMPRESSED_UDOC_BYTES}"
        );
    }
    let decoded = lz4_flex::block::decompress(&bytes[HEADER_LEN..], uncompressed_len)
        .map_err(|e| anyhow::anyhow!("decompressing UDZ1 .udoc payload: {e}"))?;
    if decoded.len() < 4 || &decoded[..4] != UDOC_RAW_MAGIC {
        bail!("decompressed UDZ1 .udoc payload is not valid UYB2");
    }
    Ok(decoded)
}

/// Compresses an arbitrary byte slice into a `[magic (4B) | uncompressed_len (u32 LE) | lz4_block]`
/// envelope for compact standalone data bundles.
pub fn compress_lz4_envelope(magic: &[u8; 4], payload: &[u8]) -> Result<Vec<u8>> {
    let raw_len: u32 = payload
        .len()
        .try_into()
        .context("LZ4 envelope payload exceeds 4 GiB")?;
    let compressed = lz4_flex::block::compress(payload);
    let mut out = Vec::with_capacity(HEADER_LEN + compressed.len());
    out.extend_from_slice(magic);
    out.extend_from_slice(&raw_len.to_le_bytes());
    out.extend_from_slice(&compressed);
    Ok(out)
}

/// Decompresses a `[magic (4B) | uncompressed_len (u32 LE) | lz4_block]` envelope written by
/// [`compress_lz4_envelope`], validating magic and `max_bytes`.
pub fn decompress_lz4_envelope(magic: &[u8; 4], bytes: &[u8], max_bytes: usize) -> Result<Vec<u8>> {
    if bytes.len() < HEADER_LEN {
        bail!("truncated LZ4 envelope header ({} bytes)", bytes.len());
    }
    if &bytes[..4] != magic {
        bail!("invalid LZ4 envelope magic");
    }
    let uncompressed_len = u32::from_le_bytes(bytes[4..8].try_into()?) as usize;
    if uncompressed_len > max_bytes {
        bail!("LZ4 envelope uncompressed size {uncompressed_len} exceeds limit {max_bytes}");
    }
    lz4_flex::block::decompress(&bytes[HEADER_LEN..], uncompressed_len)
        .map_err(|e| anyhow::anyhow!("decompressing LZ4 envelope payload: {e}"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn udoc_compresses_repetitive_uyb2_and_round_trips() {
        let mut raw = b"UYB2".to_vec();
        for _ in 0..256 {
            raw.extend_from_slice(b"m_LocalPosition\0m_LocalRotation\0m_LocalScale\0Transform\0");
        }
        let encoded = encode(&raw).unwrap();
        assert!(is_udoc(&encoded));
        assert_eq!(&encoded[..4], UDOC_LZ4_MAGIC);
        assert!(
            encoded.len() < raw.len() / 4,
            "expected >4x compression on repetitive UYB2, got {} -> {}",
            raw.len(),
            encoded.len()
        );
        let decoded = decode(&encoded).unwrap();
        assert_eq!(decoded, raw);
    }

    #[test]
    fn udoc_keeps_tiny_uyb2_uncompressed_and_decodes_raw_uyb2() {
        let tiny = b"UYB2\0\0\0\0\0\0\0\0";
        let encoded = encode(tiny).unwrap();
        assert_eq!(encoded, tiny);
        assert!(is_udoc(&encoded));
        assert_eq!(decode(&encoded).unwrap(), tiny);
    }

    #[test]
    fn udoc_rejects_invalid_magic_non_uyb2_and_oversized_headers() {
        assert!(!is_udoc(b"NOPE"));
        assert!(encode(b"NOPE1234").is_err());
        assert!(decode(b"NOPE1234").is_err());
        assert!(decode(b"UDZ1").is_err());

        let mut huge = Vec::new();
        huge.extend_from_slice(UDOC_LZ4_MAGIC);
        huge.extend_from_slice(&u32::MAX.to_le_bytes());
        huge.extend_from_slice(&[0u8; 8]);
        assert!(decode(&huge).is_err());

        // Compressed payload that does not start with UYB2 must be rejected.
        let bad_payload = b"NOT_UYB2_DATA_NOT_UYB2_DATA_NOT_UYB2_DATA";
        let comp = lz4_flex::block::compress(bad_payload);
        let mut bad = Vec::new();
        bad.extend_from_slice(UDOC_LZ4_MAGIC);
        bad.extend_from_slice(&(bad_payload.len() as u32).to_le_bytes());
        bad.extend_from_slice(&comp);
        assert!(decode(&bad).is_err());
    }
}
