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
use std::sync::Arc;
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

/// Unity class IDs for model sub-assets that may be materialized selectively without loading the
/// model's `GameObject`/`Transform` hierarchy (`Material`, `Mesh`, `AnimationClip`).
///
/// `Avatar` (class 90) is excluded because it always references local `m_UnboundRoot` and
/// `m_UnboundSkeletonOrder` hierarchy documents. `AnimationClip` (class 74) is standalone only
/// when it carries no local avatar/hierarchy references (see [`is_standalone_model_subasset_doc`]).
pub const STANDALONE_MODEL_SUBASSET_CLASSES: [i32; 3] = [21, 43, 74];

#[inline]
pub const fn is_standalone_model_subasset_class(class_id: i32) -> bool {
    matches!(class_id, 21 | 43 | 74)
}

fn is_non_null_local_ref(val: &Value, file_guid: Option<&str>) -> bool {
    let file_id = val.get("fileID").and_then(Value::as_i64).unwrap_or(0);
    if file_id == 0 {
        return false;
    }
    match val.get("guid").and_then(Value::as_str) {
        None | Some("") => true,
        Some(g) => file_guid.is_some_and(|fg| g.eq_ignore_ascii_case(fg)),
    }
}

/// Returns true when `doc` can be materialized selectively without loading the model's
/// `GameObject`/`Transform` hierarchy.
pub fn is_standalone_model_subasset_doc(doc: &Document, file_guid: Option<&str>) -> bool {
    if doc.stripped || !is_standalone_model_subasset_class(doc.class_id) {
        return false;
    }
    if doc.class_id == 74 {
        if doc.body.get("m_UnboundClipAvatar").is_some() {
            return false;
        }
        if let Some(avatar_ref) = doc.body.get("m_UnboundHumanAvatar")
            && is_non_null_local_ref(avatar_ref, file_guid)
        {
            return false;
        }
        if let Some(add_ref) = doc
            .body
            .get("m_AnimationClipSettings")
            .and_then(|s| s.get("m_AdditiveReferencePoseClip"))
            && is_non_null_local_ref(add_ref, file_guid)
            && add_ref.get("fileID").and_then(Value::as_i64) != Some(doc.file_id)
        {
            return false;
        }
    }
    true
}

/// Parses a selective single-document request key of the form `subdoc:<fileId>:<targetKey>`.
pub fn parse_subdoc_key(key: &str) -> Option<(i64, &str)> {
    let rest = key.strip_prefix("subdoc:")?;
    let colon = rest.find(':')?;
    let file_id = rest[..colon].parse::<i64>().ok()?;
    let target = &rest[colon + 1..];
    if target.is_empty() {
        return None;
    }
    Some((file_id, target))
}

/// Identifies the root `GameObject` (`class_id == 1`) of an expanded prefab document list,
/// returning `(file_id, m_Name)`. Prefers the `GameObject` whose `Transform`/`RectTransform` has
/// `m_Father.fileID == 0`, falling back to the first non-stripped `GameObject`.
pub fn prefab_root_game_object(docs: &[Document]) -> Option<(i64, &str)> {
    let mut game_objects: HashMap<i64, &str> = HashMap::new();
    let mut first_go: Option<(i64, &str)> = None;
    for d in docs {
        if d.stripped || d.class_id != 1 {
            continue;
        }
        let name = d.body.get("m_Name").and_then(Value::as_str).unwrap_or("");
        if first_go.is_none() {
            first_go = Some((d.file_id, name));
        }
        game_objects.insert(d.file_id, name);
    }
    if game_objects.len() <= 1 {
        return first_go;
    }
    for d in docs {
        if d.stripped || (d.class_id != 4 && d.class_id != 224) {
            continue;
        }
        let father_id = d
            .body
            .get("m_Father")
            .and_then(|v| v.get("fileID"))
            .and_then(Value::as_i64)
            .unwrap_or(0);
        if father_id != 0 {
            continue;
        }
        let owner_id = d
            .body
            .get("m_GameObject")
            .and_then(|v| v.get("fileID"))
            .and_then(Value::as_i64)
            .unwrap_or(0);
        if let Some(&name) = game_objects.get(&owner_id) {
            return Some((owner_id, name));
        }
    }
    first_go
}

/// Minimal valid `UYB2` payload representing zero documents.
pub fn empty_uyb2() -> Vec<u8> {
    let mut out = Vec::with_capacity(12);
    out.extend_from_slice(BINARY_MAGIC);
    out.extend_from_slice(&0u32.to_le_bytes());
    out.extend_from_slice(&0u32.to_le_bytes());
    out
}

#[derive(Clone, Copy, Debug)]
struct Uyb2DocSpan {
    class_id: i32,
    stripped: bool,
    type_idx: u32,
    body_start: usize,
    body_end: usize,
}

/// Byte-range index over a raw `UYB2` buffer enabling O(1) single-document extraction without
/// decoding unrelated documents or allocating UTF-8/UTF-16 strings for skipped entries.
pub struct Uyb2DocIndex {
    bytes: Vec<u8>,
    strings: Vec<(u32, u32)>,
    docs: HashMap<i64, Uyb2DocSpan>,
}

impl Uyb2DocIndex {
    const MAX_DEPTH: usize = 128;

    /// Scans `bytes` once to record string-table byte spans and per-document byte ranges.
    pub fn build(bytes: Vec<u8>) -> Result<Self> {
        let mut pos = 0usize;
        if bytes.get(0..4) != Some(BINARY_MAGIC.as_slice()) {
            bail!("invalid UYB2 magic");
        }
        pos += 4;
        let string_count = read_u32_at(&bytes, &mut pos)? as usize;
        let remaining = bytes.len().saturating_sub(pos);
        if string_count > remaining / 4 {
            bail!("UYB2 string count {string_count} exceeds remaining bytes");
        }
        let mut strings = Vec::with_capacity(string_count);
        for _ in 0..string_count {
            let len = read_u32_at(&bytes, &mut pos)? as usize;
            let start = pos;
            let end = pos
                .checked_add(len)
                .context("UYB2 string offset overflow")?;
            if end > bytes.len() {
                bail!("unexpected EOF in UYB2 string table");
            }
            strings.push((start as u32, len as u32));
            pos = end;
        }
        let doc_count = read_u32_at(&bytes, &mut pos)? as usize;
        let remaining = bytes.len().saturating_sub(pos);
        if doc_count > remaining / 17 {
            bail!("UYB2 document count {doc_count} exceeds remaining bytes");
        }
        let mut docs = HashMap::with_capacity(doc_count);
        for _ in 0..doc_count {
            let class_id = read_i32_at(&bytes, &mut pos)?;
            let file_id = read_i64_at(&bytes, &mut pos)?;
            let stripped = read_u8_at(&bytes, &mut pos)? != 0;
            let type_idx = read_u32_at(&bytes, &mut pos)?;
            if (type_idx as usize) >= strings.len() {
                bail!("UYB2 type name index {type_idx} out of range");
            }
            let body_start = pos;
            skip_value_at(&bytes, &mut pos, 0, Self::MAX_DEPTH)?;
            let body_end = pos;
            if !stripped {
                docs.entry(file_id).or_insert(Uyb2DocSpan {
                    class_id,
                    stripped: false,
                    type_idx,
                    body_start,
                    body_end,
                });
            }
        }
        Ok(Self {
            bytes,
            strings,
            docs,
        })
    }

    #[inline]
    pub fn byte_len(&self) -> usize {
        self.bytes.len()
    }

    /// Extracts a single non-stripped document matching `file_id` (and optional `allowed_classes`)
    /// into a self-contained 1-document `UYB2` payload with a minimal remapped string table.
    /// Returns `Ok(None)` when `file_id` is absent, stripped, or outside `allowed_classes`.
    pub fn extract_single_document(
        &self,
        file_id: i64,
        allowed_classes: Option<&[i32]>,
    ) -> Result<Option<Vec<u8>>> {
        let Some(&span) = self.docs.get(&file_id) else {
            return Ok(None);
        };
        if span.stripped {
            return Ok(None);
        }
        if let Some(allowed) = allowed_classes
            && !allowed.contains(&span.class_id)
        {
            return Ok(None);
        }

        let mut remap: HashMap<u32, u32> = HashMap::with_capacity(32);
        let mut used_strings: Vec<(u32, u32)> = Vec::with_capacity(32);
        let mut used_string_bytes = 0usize;
        let mut intern = |old_idx: u32| -> Result<u32> {
            if let Some(&new_idx) = remap.get(&old_idx) {
                return Ok(new_idx);
            }
            let &(start, len) = self
                .strings
                .get(old_idx as usize)
                .with_context(|| format!("UYB2 string index {old_idx} out of range"))?;
            let new_idx = used_strings.len() as u32;
            used_strings.push((start, len));
            used_string_bytes += 4 + len as usize;
            remap.insert(old_idx, new_idx);
            Ok(new_idx)
        };

        let mut body_out = Vec::with_capacity(span.body_end.saturating_sub(span.body_start) + 24);
        body_out.extend_from_slice(&span.class_id.to_le_bytes());
        body_out.extend_from_slice(&file_id.to_le_bytes());
        body_out.push(0u8);
        let new_type_idx = intern(span.type_idx)?;
        body_out.extend_from_slice(&new_type_idx.to_le_bytes());

        let mut pos = span.body_start;
        remap_value_at(
            &self.bytes,
            &mut pos,
            span.body_end,
            &mut body_out,
            &mut intern,
            0,
            Self::MAX_DEPTH,
        )?;

        let mut out = Vec::with_capacity(12 + used_string_bytes + body_out.len());
        out.extend_from_slice(BINARY_MAGIC);
        out.extend_from_slice(&(used_strings.len() as u32).to_le_bytes());
        for (start, len) in used_strings {
            out.extend_from_slice(&len.to_le_bytes());
            let s = start as usize;
            out.extend_from_slice(&self.bytes[s..s + len as usize]);
        }
        out.extend_from_slice(&1u32.to_le_bytes());
        out.extend_from_slice(&body_out);
        Ok(Some(out))
    }
}

/// Bounded MRU cache of [`Uyb2DocIndex`] tables so repeated selective sub-asset lookups into the
/// same `.umesh` / `.udoc` (for example loading dozens of `Mesh` sub-assets from a multi-mesh
/// model) avoid re-reading, re-decompressing, and re-scanning the underlying `UYB2` payload.
pub struct Uyb2DocIndexCache {
    max_entries: usize,
    max_bytes: usize,
    total_bytes: usize,
    entries: Vec<(String, Arc<Uyb2DocIndex>)>,
}

impl Uyb2DocIndexCache {
    pub fn new(max_entries: usize, max_bytes: usize) -> Self {
        Self {
            max_entries: max_entries.max(1),
            max_bytes,
            total_bytes: 0,
            entries: Vec::new(),
        }
    }

    pub fn get(&mut self, key: &str) -> Option<Arc<Uyb2DocIndex>> {
        let pos = self.entries.iter().position(|(k, _)| k == key)?;
        let entry = self.entries.remove(pos);
        let idx = Arc::clone(&entry.1);
        self.entries.push(entry);
        Some(idx)
    }

    pub fn insert(&mut self, key: String, index: Arc<Uyb2DocIndex>) {
        if let Some(pos) = self.entries.iter().position(|(k, _)| k == &key) {
            let removed = self.entries.remove(pos);
            self.total_bytes = self.total_bytes.saturating_sub(removed.1.byte_len());
        }
        let sz = index.byte_len();
        if sz > self.max_bytes {
            return;
        }
        while !self.entries.is_empty()
            && (self.entries.len() >= self.max_entries || self.total_bytes + sz > self.max_bytes)
        {
            let evicted = self.entries.remove(0);
            self.total_bytes = self.total_bytes.saturating_sub(evicted.1.byte_len());
        }
        self.total_bytes += sz;
        self.entries.push((key, index));
    }

    pub fn clear(&mut self) {
        self.entries.clear();
        self.total_bytes = 0;
    }
}

#[inline]
fn read_u8_at(bytes: &[u8], pos: &mut usize) -> Result<u8> {
    let b = *bytes.get(*pos).context("unexpected EOF in UYB2 buffer")?;
    *pos += 1;
    Ok(b)
}

#[inline]
fn read_u32_at(bytes: &[u8], pos: &mut usize) -> Result<u32> {
    let end = pos.checked_add(4).context("UYB2 offset overflow")?;
    let slice = bytes
        .get(*pos..end)
        .context("unexpected EOF in UYB2 buffer")?;
    *pos = end;
    Ok(u32::from_le_bytes(slice.try_into().unwrap()))
}

#[inline]
fn read_i32_at(bytes: &[u8], pos: &mut usize) -> Result<i32> {
    Ok(read_u32_at(bytes, pos)? as i32)
}

#[inline]
fn read_i64_at(bytes: &[u8], pos: &mut usize) -> Result<i64> {
    let end = pos.checked_add(8).context("UYB2 offset overflow")?;
    let slice = bytes
        .get(*pos..end)
        .context("unexpected EOF in UYB2 buffer")?;
    *pos = end;
    Ok(i64::from_le_bytes(slice.try_into().unwrap()))
}

fn skip_value_at(bytes: &[u8], pos: &mut usize, depth: usize, max_depth: usize) -> Result<()> {
    if depth > max_depth {
        bail!("UYB2 value nesting exceeds maximum depth ({max_depth})");
    }
    match read_u8_at(bytes, pos)? {
        0 => Ok(()),
        1 => {
            let _ = read_u32_at(bytes, pos)?;
            Ok(())
        }
        2 => {
            let count = read_u32_at(bytes, pos)? as usize;
            let remaining = bytes.len().saturating_sub(*pos);
            if count > remaining {
                bail!("UYB2 sequence count {count} exceeds remaining bytes {remaining}");
            }
            for _ in 0..count {
                skip_value_at(bytes, pos, depth + 1, max_depth)?;
            }
            Ok(())
        }
        3 => {
            let count = read_u32_at(bytes, pos)? as usize;
            let remaining = bytes.len().saturating_sub(*pos);
            if count > remaining / 5 {
                bail!("UYB2 map count {count} exceeds remaining bytes {remaining}");
            }
            for _ in 0..count {
                let _ = read_u32_at(bytes, pos)?;
                skip_value_at(bytes, pos, depth + 1, max_depth)?;
            }
            Ok(())
        }
        4 | 5 => {
            let len = read_u32_at(bytes, pos)? as usize;
            let end = pos.checked_add(len).context("UYB2 offset overflow")?;
            if end > bytes.len() {
                bail!("unexpected EOF in UYB2 inline value");
            }
            *pos = end;
            Ok(())
        }
        tag => bail!("unknown UYB2 value tag {tag}"),
    }
}

fn remap_value_at<F>(
    bytes: &[u8],
    pos: &mut usize,
    limit: usize,
    out: &mut Vec<u8>,
    intern: &mut F,
    depth: usize,
    max_depth: usize,
) -> Result<()>
where
    F: FnMut(u32) -> Result<u32>,
{
    if depth > max_depth {
        bail!("UYB2 value nesting exceeds maximum depth ({max_depth})");
    }
    if *pos >= limit {
        bail!("unexpected EOF in UYB2 document span");
    }
    let tag = read_u8_at(bytes, pos)?;
    out.push(tag);
    match tag {
        0 => Ok(()),
        1 => {
            let old_idx = read_u32_at(bytes, pos)?;
            let new_idx = intern(old_idx)?;
            out.extend_from_slice(&new_idx.to_le_bytes());
            Ok(())
        }
        2 => {
            let count = read_u32_at(bytes, pos)?;
            out.extend_from_slice(&count.to_le_bytes());
            for _ in 0..count {
                remap_value_at(bytes, pos, limit, out, intern, depth + 1, max_depth)?;
            }
            Ok(())
        }
        3 => {
            let count = read_u32_at(bytes, pos)?;
            out.extend_from_slice(&count.to_le_bytes());
            for _ in 0..count {
                let old_key = read_u32_at(bytes, pos)?;
                let new_key = intern(old_key)?;
                out.extend_from_slice(&new_key.to_le_bytes());
                remap_value_at(bytes, pos, limit, out, intern, depth + 1, max_depth)?;
            }
            Ok(())
        }
        4 | 5 => {
            let len = read_u32_at(bytes, pos)? as usize;
            let end = pos.checked_add(len).context("UYB2 offset overflow")?;
            if end > limit {
                bail!("unexpected EOF in UYB2 inline payload");
            }
            out.extend_from_slice(&(len as u32).to_le_bytes());
            out.extend_from_slice(&bytes[*pos..end]);
            *pos = end;
            Ok(())
        }
        other => bail!("unknown UYB2 value tag {other}"),
    }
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

    #[test]
    fn uyb2_doc_index_extracts_single_standalone_document_and_remaps_strings() {
        let hex_blob = "0123456789abcdef".repeat(8);
        let long_scalar = "z".repeat(96);
        let docs = vec![
            Document {
                class_id: 1,
                file_id: 100000,
                stripped: false,
                type_name: "GameObject".into(),
                body: Value::Map(Map::from(vec![
                    ("m_Name".into(), Value::Scalar("RigRoot".into())),
                    ("m_TagString".into(), Value::Scalar("Untagged".into())),
                ])),
            },
            Document {
                class_id: 43,
                file_id: 4300000,
                stripped: false,
                type_name: "Mesh".into(),
                body: Value::Map(Map::from(vec![
                    ("m_Name".into(), Value::Scalar("RoadMesh".into())),
                    ("_typelessdata".into(), Value::Scalar(hex_blob)),
                    ("m_Extra".into(), Value::Scalar(long_scalar)),
                    (
                        "m_Sub".into(),
                        Value::Seq(vec![Value::Null, Value::Scalar("42".into())]),
                    ),
                ])),
            },
            Document {
                class_id: 74,
                file_id: 7400000,
                stripped: true,
                type_name: "AnimationClip".into(),
                body: Value::Map(Map::from(vec![(
                    "m_Name".into(),
                    Value::Scalar("Stripped".into()),
                )])),
            },
            Document {
                class_id: 90,
                file_id: 9000000,
                stripped: false,
                type_name: "Avatar".into(),
                body: Value::Map(Map::from(vec![
                    ("m_Name".into(), Value::Scalar("RigAvatar".into())),
                    (
                        "m_UnboundRoot".into(),
                        Value::Map(Map::from(vec![(
                            "fileID".into(),
                            Value::Scalar("100000".into()),
                        )])),
                    ),
                ])),
            },
        ];
        let encoded = encode_documents(&docs);
        let index = Uyb2DocIndex::build(encoded).unwrap();

        // GameObject (class 1) is rejected by standalone model sub-asset filter.
        assert!(
            index
                .extract_single_document(100000, Some(&STANDALONE_MODEL_SUBASSET_CLASSES))
                .unwrap()
                .is_none()
        );
        // Avatar (class 90) references local hierarchy nodes and is rejected by standalone filter.
        assert!(
            index
                .extract_single_document(9000000, Some(&STANDALONE_MODEL_SUBASSET_CLASSES))
                .unwrap()
                .is_none()
        );
        // Stripped documents are never returned.
        assert!(
            index
                .extract_single_document(7400000, Some(&STANDALONE_MODEL_SUBASSET_CLASSES))
                .unwrap()
                .is_none()
        );
        // Missing file_id returns None.
        assert!(
            index
                .extract_single_document(9999999, Some(&STANDALONE_MODEL_SUBASSET_CLASSES))
                .unwrap()
                .is_none()
        );
        // Mesh (class 43) extracts cleanly and round-trips identically with a minimal string table.
        let extracted = index
            .extract_single_document(4300000, Some(&STANDALONE_MODEL_SUBASSET_CLASSES))
            .unwrap()
            .expect("mesh document should extract");
        let decoded = decode_documents(&extracted).unwrap();
        assert_eq!(decoded, vec![docs[1].clone()]);
    }

    #[test]
    fn standalone_model_subasset_doc_rejects_avatar_and_local_humanoid_clips() {
        let model_guid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        let other_guid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        let mesh = Document {
            class_id: 43,
            file_id: 4300000,
            stripped: false,
            type_name: "Mesh".into(),
            body: Value::Map(Map::from(vec![(
                "m_Name".into(),
                Value::Scalar("M".into()),
            )])),
        };
        assert!(is_standalone_model_subasset_doc(&mesh, Some(model_guid)));

        let avatar = Document {
            class_id: 90,
            file_id: 9000000,
            stripped: false,
            type_name: "Avatar".into(),
            body: Value::Map(Map::from(vec![(
                "m_Name".into(),
                Value::Scalar("A".into()),
            )])),
        };
        assert!(!is_standalone_model_subasset_doc(&avatar, Some(model_guid)));

        let generic_clip = Document {
            class_id: 74,
            file_id: 7400000,
            stripped: false,
            type_name: "AnimationClip".into(),
            body: Value::Map(Map::from(vec![(
                "m_Name".into(),
                Value::Scalar("Generic".into()),
            )])),
        };
        assert!(is_standalone_model_subasset_doc(
            &generic_clip,
            Some(model_guid)
        ));

        let external_human_clip = Document {
            class_id: 74,
            file_id: 7400001,
            stripped: false,
            type_name: "AnimationClip".into(),
            body: Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("ExtHuman".into())),
                (
                    "m_UnboundHumanAvatar".into(),
                    Value::Map(Map::from(vec![
                        ("fileID".into(), Value::Scalar("9000000".into())),
                        ("guid".into(), Value::Scalar(other_guid.into())),
                    ])),
                ),
            ])),
        };
        assert!(is_standalone_model_subasset_doc(
            &external_human_clip,
            Some(model_guid)
        ));

        let local_human_clip = Document {
            class_id: 74,
            file_id: 7400002,
            stripped: false,
            type_name: "AnimationClip".into(),
            body: Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("LocalHuman".into())),
                (
                    "m_UnboundHumanAvatar".into(),
                    Value::Map(Map::from(vec![(
                        "fileID".into(),
                        Value::Scalar("9000000".into()),
                    )])),
                ),
            ])),
        };
        assert!(!is_standalone_model_subasset_doc(
            &local_human_clip,
            Some(model_guid)
        ));

        let inline_avatar_clip = Document {
            class_id: 74,
            file_id: 7400003,
            stripped: false,
            type_name: "AnimationClip".into(),
            body: Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("InlineHuman".into())),
                (
                    "m_UnboundClipAvatar".into(),
                    Value::Map(Map::from(vec![(
                        "m_UnboundRoot".into(),
                        Value::Map(Map::from(vec![(
                            "fileID".into(),
                            Value::Scalar("100000".into()),
                        )])),
                    )])),
                ),
            ])),
        };
        assert!(!is_standalone_model_subasset_doc(
            &inline_avatar_clip,
            Some(model_guid)
        ));

        let local_additive_clip = Document {
            class_id: 74,
            file_id: 7400004,
            stripped: false,
            type_name: "AnimationClip".into(),
            body: Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("Additive".into())),
                (
                    "m_AnimationClipSettings".into(),
                    Value::Map(Map::from(vec![(
                        "m_AdditiveReferencePoseClip".into(),
                        Value::Map(Map::from(vec![(
                            "fileID".into(),
                            Value::Scalar("7400000".into()),
                        )])),
                    )])),
                ),
            ])),
        };
        assert!(!is_standalone_model_subasset_doc(
            &local_additive_clip,
            Some(model_guid)
        ));
    }

    #[test]
    fn parse_subdoc_key_parses_valid_and_rejects_malformed() {
        assert_eq!(
            parse_subdoc_key("subdoc:4300000:abcdef0123456789abcdef0123456789"),
            Some((4300000, "abcdef0123456789abcdef0123456789"))
        );
        assert_eq!(
            parse_subdoc_key("subdoc:-123:Assets/Foo.fbx"),
            Some((-123, "Assets/Foo.fbx"))
        );
        assert_eq!(parse_subdoc_key("subdoc:notanint:abc"), None);
        assert_eq!(parse_subdoc_key("subdoc:4300000:"), None);
        assert_eq!(parse_subdoc_key("other:4300000:abc"), None);
    }

    #[test]
    fn prefab_root_game_object_picks_unparented_transform_owner() {
        let docs = vec![
            Document {
                class_id: 1,
                file_id: 10,
                stripped: false,
                type_name: "GameObject".into(),
                body: Value::Map(Map::from(vec![(
                    "m_Name".into(),
                    Value::Scalar("Child".into()),
                )])),
            },
            Document {
                class_id: 1,
                file_id: 20,
                stripped: false,
                type_name: "GameObject".into(),
                body: Value::Map(Map::from(vec![(
                    "m_Name".into(),
                    Value::Scalar("Root".into()),
                )])),
            },
            Document {
                class_id: 4,
                file_id: 11,
                stripped: false,
                type_name: "Transform".into(),
                body: Value::Map(Map::from(vec![
                    (
                        "m_GameObject".into(),
                        Value::Map(Map::from(vec![(
                            "fileID".into(),
                            Value::Scalar("10".into()),
                        )])),
                    ),
                    (
                        "m_Father".into(),
                        Value::Map(Map::from(vec![(
                            "fileID".into(),
                            Value::Scalar("21".into()),
                        )])),
                    ),
                ])),
            },
            Document {
                class_id: 4,
                file_id: 21,
                stripped: false,
                type_name: "Transform".into(),
                body: Value::Map(Map::from(vec![
                    (
                        "m_GameObject".into(),
                        Value::Map(Map::from(vec![(
                            "fileID".into(),
                            Value::Scalar("20".into()),
                        )])),
                    ),
                    (
                        "m_Father".into(),
                        Value::Map(Map::from(vec![(
                            "fileID".into(),
                            Value::Scalar("0".into()),
                        )])),
                    ),
                ])),
            },
        ];
        assert_eq!(prefab_root_game_object(&docs), Some((20, "Root")));
    }
}
