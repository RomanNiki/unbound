//! The binary encoding the managed engine decodes (`YBinary` in UnityEngine.CoreModule):
//!
//! ```text
//! file  := "UYB2" u32:string_count str* u32:doc_count doc*
//! doc   := i32:classId i64:fileId u8:stripped u32:typeName_idx value
//! value := u8:0 (null)
//!        | u8:1 u32:str_idx (interned scalar)
//!        | u8:2 u32:n value*
//!        | u8:3 u32:n (u32:key_idx value)*
//!        | u8:4 u32:length utf8 (inline scalar)
//!        | u8:5 u32:length raw_bytes (compact binary blob decoded from lowercase hex)
//! str   := u32:length utf8
//! ```
//! Little endian. All type names, map keys, and scalars up to [`INTERN_MAX_BYTES`] bytes are
//! interned once in the leading string table so repeated YAML keys (`fileID`, `guid`, `x`, `y`,
//! ...) and short values are encoded and decoded once per buffer. Large lowercase hex blobs under
//! binary payload keys (`_typelessdata`, `m_IndexBuffer`, `image data`) are packed as raw bytes
//! (tag 5) so managed readers decode them directly into `byte[]` without intermediate UTF-16 hex
//! strings on the LOH.
use anyhow::{Context, Result, bail};
use std::collections::HashMap;
use unbound_yaml::{Document, Map, Value};

/// Magic header of the `YBinary` wire format (`encode_documents`).
pub const BINARY_MAGIC: &[u8; 4] = b"UYB2";
/// Bump whenever the `YBinary` encoding layout changes so cached encoded documents invalidate.
pub const BINARY_FORMAT_VERSION: u32 = 3;
/// Maximum byte length of a scalar value interned in the `UYB2` string table.
const INTERN_MAX_BYTES: usize = 64;
/// Minimum hex string length (32 raw bytes) required before packing a hex blob as tag 5.
const COMPACT_HEX_MIN_LEN: usize = 64;

struct StringTable<'a> {
    index: HashMap<&'a str, u32>,
    strings: Vec<&'a str>,
    total_bytes: usize,
}

impl<'a> StringTable<'a> {
    fn new() -> Self {
        Self {
            index: HashMap::with_capacity(256),
            strings: Vec::with_capacity(256),
            total_bytes: 0,
        }
    }

    fn intern(&mut self, s: &'a str) -> u32 {
        if let Some(&id) = self.index.get(s) {
            return id;
        }
        let id = self.strings.len() as u32;
        self.strings.push(s);
        self.index.insert(s, id);
        self.total_bytes += 4 + s.len();
        id
    }
}

pub fn encode_documents(docs: &[Document]) -> Vec<u8> {
    let mut table = StringTable::new();
    let mut body = Vec::with_capacity(docs.len() * 128);
    for doc in docs {
        body.extend_from_slice(&doc.class_id.to_le_bytes());
        body.extend_from_slice(&doc.file_id.to_le_bytes());
        body.push(doc.stripped as u8);
        let type_idx = table.intern(&doc.type_name);
        body.extend_from_slice(&type_idx.to_le_bytes());
        value_indexed(&mut body, &doc.body, &mut table);
    }
    let mut out = Vec::with_capacity(12 + table.total_bytes + body.len());
    out.extend_from_slice(BINARY_MAGIC);
    out.extend_from_slice(&(table.strings.len() as u32).to_le_bytes());
    for s in &table.strings {
        string(&mut out, s);
    }
    out.extend_from_slice(&(docs.len() as u32).to_le_bytes());
    out.extend_from_slice(&body);
    out
}

pub fn encode_value(v: &Value) -> Vec<u8> {
    let mut out = Vec::new();
    value(&mut out, v);
    out
}

fn string(out: &mut Vec<u8>, s: &str) {
    out.extend_from_slice(&(s.len() as u32).to_le_bytes());
    out.extend_from_slice(s.as_bytes());
}

fn is_compact_hex_key(key: &str) -> bool {
    matches!(
        key,
        "_typelessdata" | "m_IndexBuffer" | "image data" | "m_SourceTextureData"
    )
}

#[inline]
fn lower_hex_nibble(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        _ => None,
    }
}

fn is_lower_hex_blob(s: &str) -> bool {
    let bytes = s.as_bytes();
    bytes.len() >= COMPACT_HEX_MIN_LEN
        && bytes.len().is_multiple_of(2)
        && bytes.iter().all(|&b| lower_hex_nibble(b).is_some())
}

fn write_compact_hex_blob(out: &mut Vec<u8>, s: &str) {
    let raw_len = s.len() / 2;
    out.push(5);
    out.extend_from_slice(&(raw_len as u32).to_le_bytes());
    out.reserve(raw_len);
    for pair in s.as_bytes().chunks_exact(2) {
        let hi = lower_hex_nibble(pair[0]).unwrap_or(0);
        let lo = lower_hex_nibble(pair[1]).unwrap_or(0);
        out.push((hi << 4) | lo);
    }
}

fn encode_lower_hex(raw: &[u8]) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut out = String::with_capacity(raw.len() * 2);
    for &b in raw {
        out.push(HEX[(b >> 4) as usize] as char);
        out.push(HEX[(b & 0x0f) as usize] as char);
    }
    out
}

fn value_indexed<'a>(out: &mut Vec<u8>, v: &'a Value, table: &mut StringTable<'a>) {
    match v {
        Value::Null => out.push(0),
        Value::Scalar(s) => {
            if s.len() <= INTERN_MAX_BYTES {
                out.push(1);
                let idx = table.intern(s);
                out.extend_from_slice(&idx.to_le_bytes());
            } else {
                out.push(4);
                string(out, s);
            }
        }
        Value::Seq(items) => {
            out.push(2);
            out.extend_from_slice(&(items.len() as u32).to_le_bytes());
            for item in items {
                value_indexed(out, item, table);
            }
        }
        Value::Map(map) => {
            out.push(3);
            out.extend_from_slice(&(map.len() as u32).to_le_bytes());
            for (k, item) in map.iter() {
                let key_idx = table.intern(k);
                out.extend_from_slice(&key_idx.to_le_bytes());
                if is_compact_hex_key(k)
                    && let Value::Scalar(s) = item
                    && is_lower_hex_blob(s)
                {
                    write_compact_hex_blob(out, s);
                } else {
                    value_indexed(out, item, table);
                }
            }
        }
    }
}

fn value(out: &mut Vec<u8>, v: &Value) {
    match v {
        Value::Null => out.push(0),
        Value::Scalar(s) => {
            out.push(1);
            string(out, s);
        }
        Value::Seq(items) => {
            out.push(2);
            out.extend_from_slice(&(items.len() as u32).to_le_bytes());
            for item in items {
                value(out, item);
            }
        }
        Value::Map(map) => {
            out.push(3);
            out.extend_from_slice(&(map.len() as u32).to_le_bytes());
            for (k, item) in map.iter() {
                string(out, k);
                value(out, item);
            }
        }
    }
}

/// Decodes a `UYB2` buffer produced by [`encode_documents`] back into [`Document`]s.
pub fn decode_documents(bytes: &[u8]) -> Result<Vec<Document>> {
    const MAX_DEPTH: usize = 128;

    struct Cursor<'a> {
        bytes: &'a [u8],
        pos: usize,
    }

    impl<'a> Cursor<'a> {
        fn read_bytes(&mut self, n: usize) -> Result<&'a [u8]> {
            let end = self.pos.checked_add(n).context("UYB2 offset overflow")?;
            let slice = self
                .bytes
                .get(self.pos..end)
                .context("unexpected EOF in UYB2 buffer")?;
            self.pos = end;
            Ok(slice)
        }

        fn read_u8(&mut self) -> Result<u8> {
            Ok(self.read_bytes(1)?[0])
        }

        fn read_u32(&mut self) -> Result<u32> {
            Ok(u32::from_le_bytes(self.read_bytes(4)?.try_into()?))
        }

        fn read_i32(&mut self) -> Result<i32> {
            Ok(i32::from_le_bytes(self.read_bytes(4)?.try_into()?))
        }

        fn read_i64(&mut self) -> Result<i64> {
            Ok(i64::from_le_bytes(self.read_bytes(8)?.try_into()?))
        }

        fn read_str(&mut self) -> Result<&'a str> {
            let len = self.read_u32()? as usize;
            let raw = self.read_bytes(len)?;
            std::str::from_utf8(raw).context("invalid UTF-8 in UYB2 string")
        }

        fn read_value(&mut self, table: &[&'a str], depth: usize) -> Result<Value> {
            if depth > MAX_DEPTH {
                bail!("UYB2 value nesting exceeds maximum depth ({MAX_DEPTH})");
            }
            match self.read_u8()? {
                0 => Ok(Value::Null),
                1 => {
                    let idx = self.read_u32()? as usize;
                    let s = *table
                        .get(idx)
                        .with_context(|| format!("UYB2 string index {idx} out of range"))?;
                    Ok(Value::Scalar(s.to_owned()))
                }
                2 => {
                    let count = self.read_u32()? as usize;
                    let remaining = self.bytes.len().saturating_sub(self.pos);
                    if count > remaining {
                        bail!("UYB2 sequence count {count} exceeds remaining bytes {remaining}");
                    }
                    let mut items = Vec::with_capacity(count);
                    for _ in 0..count {
                        items.push(self.read_value(table, depth + 1)?);
                    }
                    Ok(Value::Seq(items))
                }
                3 => {
                    let count = self.read_u32()? as usize;
                    let remaining = self.bytes.len().saturating_sub(self.pos);
                    if count > remaining / 5 {
                        bail!("UYB2 map count {count} exceeds remaining bytes {remaining}");
                    }
                    let mut entries = Vec::with_capacity(count);
                    for _ in 0..count {
                        let key_idx = self.read_u32()? as usize;
                        let key = *table.get(key_idx).with_context(|| {
                            format!("UYB2 map key index {key_idx} out of range")
                        })?;
                        let val = self.read_value(table, depth + 1)?;
                        entries.push((key.to_owned(), val));
                    }
                    Ok(Value::Map(Map::from(entries)))
                }
                4 => Ok(Value::Scalar(self.read_str()?.to_owned())),
                5 => {
                    let len = self.read_u32()? as usize;
                    let raw = self.read_bytes(len)?;
                    Ok(Value::Scalar(encode_lower_hex(raw)))
                }
                tag => bail!("unknown UYB2 value tag {tag}"),
            }
        }
    }

    let mut cur = Cursor { bytes, pos: 0 };
    if cur.read_bytes(4)? != BINARY_MAGIC {
        bail!("invalid UYB2 magic");
    }
    let string_count = cur.read_u32()? as usize;
    let remaining = bytes.len().saturating_sub(cur.pos);
    if string_count > remaining / 4 {
        bail!("UYB2 string count {string_count} exceeds remaining bytes");
    }
    let mut table = Vec::with_capacity(string_count);
    for _ in 0..string_count {
        table.push(cur.read_str()?);
    }
    let doc_count = cur.read_u32()? as usize;
    let remaining = bytes.len().saturating_sub(cur.pos);
    if doc_count > remaining / 17 {
        bail!("UYB2 document count {doc_count} exceeds remaining bytes");
    }
    let mut docs = Vec::with_capacity(doc_count);
    for _ in 0..doc_count {
        let class_id = cur.read_i32()?;
        let file_id = cur.read_i64()?;
        let stripped = cur.read_u8()? != 0;
        let type_idx = cur.read_u32()? as usize;
        let type_name = (*table
            .get(type_idx)
            .with_context(|| format!("UYB2 type name index {type_idx} out of range"))?)
        .to_owned();
        let body = cur.read_value(&table, 0)?;
        docs.push(Document {
            class_id,
            file_id,
            stripped,
            type_name,
            body,
        });
    }
    Ok(docs)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn encode_decode_documents_round_trips() {
        let long_scalar = "x".repeat(128);
        let docs = vec![Document {
            class_id: 1,
            file_id: 100000,
            stripped: false,
            type_name: "GameObject".into(),
            body: Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("Root".into())),
                ("m_Long".into(), Value::Scalar(long_scalar)),
                (
                    "m_Items".into(),
                    Value::Seq(vec![Value::Null, Value::Scalar("1".into())]),
                ),
            ])),
        }];
        let encoded = encode_documents(&docs);
        let decoded = decode_documents(&encoded).unwrap();
        assert_eq!(decoded, docs);
    }

    #[test]
    fn compact_binary_hex_blobs_halve_payload_and_round_trip() {
        let hex_blob = "0123456789abcdef".repeat(32); // 512 hex chars -> 256 raw bytes
        let uppercase_hex = "0123456789ABCDEF".repeat(8); // uppercase under compact key must stay string
        let docs = vec![Document {
            class_id: 28,
            file_id: 2800000,
            stripped: false,
            type_name: "Texture2D".into(),
            body: Value::Map(Map::from(vec![
                ("image data".into(), Value::Scalar("256".into())),
                ("_typelessdata".into(), Value::Scalar(hex_blob.clone())),
                ("m_IndexBuffer".into(), Value::Scalar(hex_blob.clone())),
                ("m_SourceTextureData".into(), Value::Scalar(uppercase_hex)),
            ])),
        }];
        let encoded = encode_documents(&docs);
        // Compact binary encoding saves ~512 bytes across the two 512-char hex fields.
        assert!(
            encoded.len() < hex_blob.len() * 2,
            "expected compact binary encoding smaller than raw hex strings, got {}",
            encoded.len()
        );
        let decoded = decode_documents(&encoded).unwrap();
        assert_eq!(decoded, docs);
    }
}
