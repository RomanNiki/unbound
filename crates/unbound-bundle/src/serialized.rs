//! Unity's binary serialized files (the install's built-in resources, `unity_builtin_extra`):
//! the objects a file holds and, where the file carries type trees, each object's fields read
//! into the same value tree a YAML asset parses to.
use anyhow::{Context, Result, bail};
use std::borrow::Cow;
use std::collections::{HashMap, HashSet, VecDeque};
use unbound_yaml::{Map, Value};

/// A node of a type tree: a field (or array element) with its type, nesting level and flags.
#[derive(Debug, Clone)]
pub struct TypeNode {
    pub level: u8,
    pub type_name: String,
    pub name: String,
    pub byte_size: i32,
    pub meta_flag: u32,
}

/// An object of the file: where its data lies and its type.
#[derive(Debug, Clone, Copy)]
pub struct ObjectInfo {
    pub path_id: i64,
    pub offset: usize,
    pub size: usize,
    pub class_id: i32,
    type_index: usize,
}

pub struct SerializedFile<'a> {
    data: &'a [u8],
    pub version: u32,
    pub unity_version: String,
    /// Per type: its class and type tree (empty without type trees).
    types: Vec<(i32, Vec<TypeNode>)>,
    /// The types `[SerializeReference]` data is read with (empty without type trees).
    ref_types: Vec<RefType>,
    pub objects: Vec<ObjectInfo>,
    /// The files references with a nonzero `m_FileID` point to (`m_FileID` 1 is the first).
    pub externals: Vec<External>,
}

/// A type of the objects managed references hold: its class, namespace, assembly and type tree.
#[derive(Debug, Clone)]
struct RefType {
    class: String,
    namespace: String,
    assembly: String,
    nodes: Vec<TypeNode>,
}

/// A file another file references: by asset GUID (in a project) or by path (built-in files).
#[derive(Debug, Clone)]
pub struct External {
    pub guid: [u8; 16],
    pub path: String,
}

impl External {
    /// The GUID as a `.meta` writes it: each byte's nibbles swapped, low nibble first.
    pub fn guid_hex(&self) -> String {
        self.guid
            .iter()
            .map(|b| format!("{:x}{:x}", b & 0xf, b >> 4))
            .collect()
    }
}

/// A field aligns the stream to 4 bytes after it.
const ALIGN: u32 = 0x4000;

impl<'a> SerializedFile<'a> {
    /// Reads the header, the types and the object table (format 9 and later, little-endian data).
    pub fn parse(data: &'a [u8]) -> Result<Self> {
        let be32 = |o: usize| -> Result<u32> {
            Ok(u32::from_be_bytes(
                data.get(o..o + 4).context("truncated")?.try_into()?,
            ))
        };
        let be64 = |o: usize| -> Result<u64> {
            Ok(u64::from_be_bytes(
                data.get(o..o + 8).context("truncated")?.try_into()?,
            ))
        };
        let le32 = |o: usize| -> Result<u32> {
            Ok(u32::from_le_bytes(
                data.get(o..o + 4).context("truncated")?.try_into()?,
            ))
        };
        let le64 = |o: usize| -> Result<u64> {
            Ok(u64::from_le_bytes(
                data.get(o..o + 8).context("truncated")?.try_into()?,
            ))
        };
        let version = be32(8)?;
        if !(9..=30).contains(&version) {
            bail!("unsupported serialized file version {version}");
        }
        let (data_offset, big_endian, mut off) = if version >= 22 {
            (
                be64(32)? as usize,
                data.get(16).copied().unwrap_or(0) != 0,
                48,
            )
        } else {
            (
                be32(12)? as usize,
                data.get(16).copied().unwrap_or(0) != 0,
                20,
            )
        };
        if big_endian {
            bail!("big-endian serialized files are not supported");
        }
        let end = data[off..]
            .iter()
            .position(|&b| b == 0)
            .context("truncated")?;
        let unity_version = String::from_utf8_lossy(&data[off..off + end]).to_string();
        off += end + 1;
        off += 4; // target platform
        let type_trees = *data.get(off).context("truncated")? != 0;
        off += 1;
        let type_count = le32(off)? as usize;
        off += 4;
        let mut types = Vec::with_capacity(type_count);
        for _ in 0..type_count {
            let (class_id, nodes, _) = parse_type(data, version, type_trees, &mut off, false)?;
            types.push((class_id, nodes));
        }
        let object_count = le32(off)? as usize;
        off += 4;
        let mut objects = Vec::with_capacity(object_count);
        for _ in 0..object_count {
            off = (off + 3) & !3;
            let path_id = le64(off)? as i64;
            off += 8;
            let start = if version >= 22 {
                off += 8;
                le64(off - 8)? as usize
            } else {
                off += 4;
                le32(off - 4)? as usize
            };
            let size = le32(off)? as usize;
            let type_index = le32(off + 4)? as usize;
            off += 8;
            let class_id = types.get(type_index).map_or(0, |t| t.0);
            objects.push(ObjectInfo {
                path_id,
                offset: data_offset + start,
                size,
                class_id,
                type_index,
            });
        }
        let mut externals = Vec::new();
        if version >= 11 {
            let script_types = le32(off)? as usize;
            off += 4;
            for _ in 0..script_types {
                off += 4;
                if version >= 14 {
                    off = ((off + 3) & !3) + 8;
                } else {
                    off += 4;
                }
            }
        }
        let cstr = |o: usize| -> Result<(String, usize)> {
            let end = data[o..]
                .iter()
                .position(|&b| b == 0)
                .context("truncated")?;
            Ok((
                String::from_utf8_lossy(&data[o..o + end]).to_string(),
                o + end + 1,
            ))
        };
        if let Ok(count) = le32(off) {
            off += 4;
            for _ in 0..count {
                let (_, next) = cstr(off)?;
                off = next;
                let guid: [u8; 16] = data.get(off..off + 16).context("truncated")?.try_into()?;
                off += 16 + 4;
                let (path, next) = cstr(off)?;
                off = next;
                externals.push(External { guid, path });
            }
        }
        // The types of the objects `[SerializeReference]` fields hold (format 20 and later). A
        // table that does not read leaves the file's other objects readable: only reading a
        // managed reference's data then fails, naming its type.
        let ref_types = if version >= 20 {
            parse_ref_types(data, version, type_trees, off).unwrap_or_default()
        } else {
            Vec::new()
        };
        Ok(SerializedFile {
            data,
            version,
            unity_version,
            types,
            ref_types,
            objects,
            externals,
        })
    }

    pub fn info(&self, path_id: i64) -> Result<ObjectInfo> {
        self.objects
            .iter()
            .find(|o| o.path_id == path_id)
            .copied()
            .with_context(|| format!("no object {path_id}"))
    }

    /// The raw data of an object.
    pub fn object_data(&self, path_id: i64) -> Result<&'a [u8]> {
        let o = self.info(path_id)?;
        self.data
            .get(o.offset..o.offset + o.size)
            .context("the object lies outside the file")
    }

    /// An object's fields by its type tree: structs as maps, arrays as sequences, strings as
    /// scalars, byte arrays as hexadecimal scalars, references as `{m_FileID, m_PathID}`.
    pub fn read(&self, path_id: i64) -> Result<Value> {
        let o = self.info(path_id)?;
        let nodes = &self
            .types
            .get(o.type_index)
            .with_context(|| {
                format!(
                    "object {} has out-of-range type_index {}",
                    o.path_id, o.type_index
                )
            })?
            .1;
        if nodes.is_empty() {
            bail!("the file has no type tree for object {path_id}");
        }
        let type_children = children_table(nodes);
        let ref_children: Vec<Vec<Vec<usize>>> = self
            .ref_types
            .iter()
            .map(|r| children_table(&r.nodes))
            .collect();
        self.read_with_tables(o, &type_children, &ref_children)
    }

    fn read_with_tables(
        &self,
        o: ObjectInfo,
        type_children: &[Vec<usize>],
        ref_children: &[Vec<Vec<usize>>],
    ) -> Result<Value> {
        let nodes = &self
            .types
            .get(o.type_index)
            .with_context(|| {
                format!(
                    "object {} has out-of-range type_index {}",
                    o.path_id, o.type_index
                )
            })?
            .1;
        if nodes.is_empty() {
            bail!("the file has no type tree for object {}", o.path_id);
        }
        let slice = self
            .data
            .get(o.offset..o.offset + o.size)
            .context("the object lies outside the file")?;
        let mut r = Reader::new(slice);
        read_node(
            nodes,
            type_children,
            0,
            &mut r,
            &self.ref_types,
            ref_children,
        )
    }
}

/// The table of managed reference types at `off`: a count, then each type.
fn parse_ref_types(
    data: &[u8],
    version: u32,
    type_trees: bool,
    mut off: usize,
) -> Result<Vec<RefType>> {
    let count = u32::from_le_bytes(data.get(off..off + 4).context("truncated")?.try_into()?);
    off += 4;
    let mut types = Vec::new();
    for _ in 0..count {
        let (_, nodes, names) = parse_type(data, version, type_trees, &mut off, true)?;
        let (class, namespace, assembly) = names.unwrap_or_default();
        types.push(RefType {
            class,
            namespace,
            assembly,
            nodes,
        });
    }
    Ok(types)
}

/// A parsed type: its class, type tree and, for a managed reference's type, its class,
/// namespace and assembly names.
type ParsedType = (i32, Vec<TypeNode>, Option<(String, String, String)>);

/// One type of the file's type table at `off` (advanced past it); `is_ref` for the table of
/// managed reference types, whose entries name their type instead of listing dependencies.
fn parse_type(
    data: &[u8],
    version: u32,
    type_trees: bool,
    off: &mut usize,
    is_ref: bool,
) -> Result<ParsedType> {
    let le16 = |o: usize| -> Result<u16> {
        Ok(u16::from_le_bytes(
            data.get(o..o + 2).context("truncated")?.try_into()?,
        ))
    };
    let le32 = |o: usize| -> Result<u32> {
        Ok(u32::from_le_bytes(
            data.get(o..o + 4).context("truncated")?.try_into()?,
        ))
    };
    let cstr = |o: usize| -> Result<(String, usize)> {
        let rest = data.get(o..).context("truncated")?;
        let end = rest.iter().position(|&b| b == 0).context("truncated")?;
        Ok((
            String::from_utf8_lossy(&rest[..end]).to_string(),
            o + end + 1,
        ))
    };
    let class_id = le32(*off)? as i32;
    let script_index = le16(*off + 5)? as i16;
    *off += 4 + 1 + 2;
    // A script's hash: of a MonoBehaviour type, or of a referenced type that names its script.
    let has_script = if is_ref {
        script_index >= 0
    } else {
        class_id == 114 || class_id < 0
    };
    if has_script {
        *off += 16;
    }
    *off += 16;
    let mut nodes = Vec::new();
    let mut names = None;
    if type_trees {
        if version < 12 {
            bail!("serialized files with old-style type trees are not supported");
        }
        let count = le32(*off)? as usize;
        let strings_size = le32(*off + 4)? as usize;
        let node_size = if version >= 19 { 32 } else { 24 };
        let nodes_at = *off + 8;
        let strings_at = nodes_at + count * node_size;
        let strings = data
            .get(strings_at..strings_at + strings_size)
            .context("truncated type tree")?;
        let name = |offset: u32| -> String {
            if offset & 0x8000_0000 != 0 {
                common_string(offset & 0x7fff_ffff).to_string()
            } else {
                let s = &strings[(offset as usize).min(strings.len())..];
                let end = s.iter().position(|&b| b == 0).unwrap_or(s.len());
                String::from_utf8_lossy(&s[..end]).to_string()
            }
        };
        for k in 0..count {
            let n = nodes_at + k * node_size;
            let _ = le16(n)?;
            nodes.push(TypeNode {
                level: data[n + 2],
                type_name: name(le32(n + 4)?),
                name: name(le32(n + 8)?),
                byte_size: le32(n + 12)? as i32,
                meta_flag: le32(n + 20)?,
            });
        }
        *off = strings_at + strings_size;
        // Type trees end with the type's dependencies, or a referenced type's names (format 21).
        if version >= 21 {
            if is_ref {
                let (class, next) = cstr(*off)?;
                let (namespace, next) = cstr(next)?;
                let (assembly, next) = cstr(next)?;
                *off = next;
                names = Some((class, namespace, assembly));
            } else {
                let dependencies = le32(*off)? as usize;
                *off += 4 + 4 * dependencies;
            }
        }
    }
    Ok((class_id, nodes, names))
}

fn encode_hex(bytes: &[u8]) -> String {
    const HEX: &[u8; 16] = b"0123456789abcdef";
    let mut out = Vec::with_capacity(bytes.len() * 2);
    for &b in bytes {
        out.push(HEX[(b >> 4) as usize]);
        out.push(HEX[(b & 0x0f) as usize]);
    }
    String::from_utf8(out).expect("hex digits are valid UTF-8")
}

/// Precomputes direct child indices for every node in a type tree in O(n) time.
fn children_table(nodes: &[TypeNode]) -> Vec<Vec<usize>> {
    let mut table = vec![Vec::new(); nodes.len()];
    let mut stack: Vec<(u8, usize)> = Vec::new();
    for (i, node) in nodes.iter().enumerate() {
        while stack.last().is_some_and(|&(lvl, _)| lvl >= node.level) {
            stack.pop();
        }
        if let Some(&(parent_lvl, parent)) = stack.last()
            && parent_lvl + 1 == node.level
        {
            table[parent].push(i);
        }
        stack.push((node.level, i));
    }
    table
}

fn read_node(
    nodes: &[TypeNode],
    kids_table: &[Vec<usize>],
    i: usize,
    r: &mut Reader,
    refs: &[RefType],
    ref_children: &[Vec<Vec<usize>>],
) -> Result<Value> {
    let node = &nodes[i];
    let kids = &kids_table[i];
    let value = if node.type_name == "TypelessData" {
        // Raw bytes (texture image data): a count, then the bytes.
        let count = r.i32()?.max(0) as usize;
        Value::Scalar(encode_hex(r.bytes(count)?))
    } else if kids.is_empty() {
        read_leaf(&node.type_name, r)?
    } else if nodes[kids[0]].type_name == "Array" {
        let array = kids[0];
        let array_kids = &kids_table[array];
        let element = *array_kids
            .get(1)
            .context("an array without an element type")?;
        let count = r.i32()?.max(0) as usize;
        let element_type = nodes[element].type_name.as_str();
        let value = if kids_table[element].is_empty()
            && matches!(element_type, "char" | "UInt8" | "SInt8")
        {
            let bytes = r.bytes(count)?;
            if node.type_name == "string" {
                // A string that is not UTF-8 (a TextAsset of binary bytes) keeps its bytes.
                match std::str::from_utf8(bytes) {
                    Ok(text) => Value::Scalar(text.to_string()),
                    Err(_) => {
                        let mut raw = Map::default();
                        raw.0
                            .push(("_bytes".into(), Value::Scalar(encode_hex(bytes))));
                        Value::Map(raw)
                    }
                }
            } else {
                Value::Scalar(encode_hex(bytes))
            }
        } else {
            let mut items = Vec::with_capacity(count.min(1 << 16));
            for _ in 0..count {
                items.push(read_node(
                    nodes,
                    kids_table,
                    element,
                    r,
                    refs,
                    ref_children,
                )?);
            }
            Value::Seq(items)
        };
        if nodes[array].meta_flag & ALIGN != 0 {
            r.align();
        }
        value
    } else {
        let mut map = Map::default();
        map.0.reserve(kids.len());
        for &k in kids {
            let v = if nodes[k].type_name == REFERENCED_DATA {
                read_referenced(&map, &nodes[k], r, refs, ref_children)
            } else {
                read_node(nodes, kids_table, k, r, refs, ref_children)
            }
            .with_context(|| format!("field `{}` ({})", nodes[k].name, nodes[k].type_name))?;
            map.0.push((nodes[k].name.clone(), v));
        }
        Value::Map(map)
    };
    if node.meta_flag & ALIGN != 0 {
        r.align();
    }
    Ok(value)
}

/// The node type of a managed reference's data: its layout is its type's, which the entry's
/// `type` field (`class`, `ns`, `asm`, read before it) names.
const REFERENCED_DATA: &str = "ReferencedObjectData";
/// The node type of an object's managed reference registry.
const REGISTRY: &str = "ManagedReferencesRegistry";

/// A managed reference's data, read with the type tree of the type its entry names; a null
/// reference (an empty class) has none.
fn read_referenced(
    entry: &Map,
    node: &TypeNode,
    r: &mut Reader,
    refs: &[RefType],
    ref_children: &[Vec<Vec<usize>>],
) -> Result<Value> {
    let name = |key: &str| {
        entry
            .get("type")
            .and_then(|t| t.get(key))
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_string()
    };
    let (class, namespace, assembly) = (name("class"), name("ns"), name("asm"));
    let value = if class.is_empty() {
        Value::Null
    } else {
        let (ref_idx, ty) = refs
            .iter()
            .enumerate()
            .find(|(_, t)| t.class == class && t.namespace == namespace && t.assembly == assembly)
            .with_context(|| {
                format!("no type tree for the referenced type {namespace}.{class} ({assembly})")
            })?;
        if ty.nodes.is_empty() {
            bail!("no type tree for the referenced type {namespace}.{class} ({assembly})");
        }
        // A referenced type's tree ends with the registry of the object holding it, which its
        // data does not repeat.
        let kids_table = &ref_children[ref_idx];
        let mut map = Map::default();
        for &k in &kids_table[0] {
            if ty.nodes[k].type_name == REGISTRY {
                continue;
            }
            let v =
                read_node(&ty.nodes, kids_table, k, r, refs, ref_children).with_context(|| {
                    format!("field `{}` ({})", ty.nodes[k].name, ty.nodes[k].type_name)
                })?;
            map.0.push((ty.nodes[k].name.clone(), v));
        }
        if ty.nodes[0].meta_flag & ALIGN != 0 {
            r.align();
        }
        Value::Map(map)
    };
    if node.meta_flag & ALIGN != 0 {
        r.align();
    }
    Ok(value)
}

fn read_leaf(type_name: &str, r: &mut Reader) -> Result<Value> {
    let s = match type_name {
        "bool" => (r.bytes(1)?[0] != 0).to_string(),
        "UInt8" | "char" => r.bytes(1)?[0].to_string(),
        "SInt8" => (r.bytes(1)?[0] as i8).to_string(),
        "SInt16" | "short" => i16::from_le_bytes(r.bytes(2)?.try_into()?).to_string(),
        "UInt16" | "unsigned short" => u16::from_le_bytes(r.bytes(2)?.try_into()?).to_string(),
        "SInt32" | "int" | "Type*" => r.i32()?.to_string(),
        "UInt32" | "unsigned int" => (r.i32()? as u32).to_string(),
        "float" => format!("{:?}", r.f32()?),
        "SInt64" | "long long" => r.i64()?.to_string(),
        "UInt64" | "unsigned long long" | "FileSize" => (r.i64()? as u64).to_string(),
        "double" => format!("{:?}", f64::from_le_bytes(r.bytes(8)?.try_into()?)),
        other => bail!("unknown leaf type `{other}`"),
    };
    Ok(Value::Scalar(s))
}

/// Unity's shared type tree strings, by offset (a name offset with the high bit set).
pub fn common_string(offset: u32) -> &'static str {
    const COMMON: &str = "AABB\0AnimationClip\0AnimationCurve\0AnimationState\0Array\0Base\0BitField\0bitset\0bool\0char\0ColorRGBA\0Component\0data\0deque\0double\0dynamic_array\0FastPropertyName\0first\0float\0Font\0GameObject\0Generic Mono\0GradientNEW\0GUID\0GUIStyle\0int\0list\0long long\0map\0Matrix4x4f\0MdFour\0MonoBehaviour\0MonoScript\0m_ByteSize\0m_Curve\0m_EditorClassIdentifier\0m_EditorHideFlags\0m_Enabled\0m_ExtensionPtr\0m_GameObject\0m_Index\0m_IsArray\0m_IsStatic\0m_MetaFlag\0m_Name\0m_ObjectHideFlags\0m_PrefabInternal\0m_PrefabParentObject\0m_Script\0m_StaticEditorFlags\0m_Type\0m_Version\0Object\0pair\0PPtr<Component>\0PPtr<GameObject>\0PPtr<Material>\0PPtr<MonoBehaviour>\0PPtr<MonoScript>\0PPtr<Object>\0PPtr<Prefab>\0PPtr<Sprite>\0PPtr<TextAsset>\0PPtr<Texture>\0PPtr<Texture2D>\0PPtr<Transform>\0Prefab\0Quaternionf\0Rectf\0RectInt\0RectOffset\0second\0set\0short\0size\0SInt16\0SInt32\0SInt64\0SInt8\0staticvector\0string\0TextAsset\0TextMesh\0Texture\0Texture2D\0Transform\0TypelessData\0UInt16\0UInt32\0UInt64\0UInt8\0unsigned int\0unsigned long long\0unsigned short\0vector\0Vector2f\0Vector3f\0Vector4f\0m_ScriptingClassIdentifier\0Gradient\0Type*\0int2_storage\0int3_storage\0BoundsInt\0m_CorrespondingSourceObject\0m_PrefabInstance\0m_PrefabAsset\0FileSize\0Hash128\0RenderingLayerMask\0";
    let s = &COMMON[(offset as usize).min(COMMON.len())..];
    &s[..s.find('\0').unwrap_or(s.len())]
}

/// Fast prefix check for whether a file of length `file_size` starting with `head` (up to 64
/// bytes) has a valid Unity binary SerializedFile header, avoiding full-file reads on YAML assets.
pub fn looks_like_binary_header(head: &[u8], file_size: u64) -> bool {
    if head.starts_with(b"%YAML") || head.starts_with(b"\xef\xbb\xbf%YAML") || head.len() < 20 {
        return false;
    }
    let be32 = |o: usize| u32::from_be_bytes(head[o..o + 4].try_into().unwrap());
    let version = be32(8);
    if !(9..=30).contains(&version) || head[16] != 0 {
        return false;
    }
    if version >= 22 {
        if head.len() < 48 {
            return false;
        }
        let be64 = |o: usize| u64::from_be_bytes(head[o..o + 8].try_into().unwrap());
        let recorded_size = be64(24);
        let data_offset = be64(32);
        recorded_size == file_size && data_offset <= file_size
    } else {
        let recorded_size = be32(4) as u64;
        let data_offset = be32(12) as u64;
        recorded_size == file_size && data_offset <= file_size
    }
}

/// Whether a file is a binary serialized file rather than Unity's text serialization.
pub fn is_binary(data: &[u8]) -> bool {
    !data.starts_with(b"%YAML") && SerializedFile::parse(data).is_ok()
}

/// Format version of [`documents`] output. Bump whenever the YAML document shape produced from a
/// binary serialized file changes so cached encoded documents invalidate automatically.
pub const DOCUMENTS_FORMAT_VERSION: u32 = 1;

/// A binary asset file (one the Editor wrote with type trees, as `NavMesh.asset`) as the
/// documents its YAML form would hold: each object under its path id, its class's name and its
/// fields read by the type tree.
pub fn documents(data: &[u8]) -> Result<Vec<unbound_yaml::Document>> {
    documents_with(data, External::guid_hex)
}

/// The same, with the GUID a reference into another file gets from that file's external entry.
pub fn documents_with(
    data: &[u8],
    guid_of: impl Fn(&External) -> String,
) -> Result<Vec<unbound_yaml::Document>> {
    documents_with_filter(data, guid_of, |_| true)
}

/// Like [`documents_with`], but decodes only objects whose `class_id` satisfies `include_class`.
/// Useful when opening an AssetBundle to read its `AssetBundle` header (142) and `MonoScript`
/// entries (115) without decoding thousands of asset payloads until an asset is actually loaded.
pub fn documents_with_filter(
    data: &[u8],
    guid_of: impl Fn(&External) -> String,
    include_class: impl Fn(i32) -> bool,
) -> Result<Vec<unbound_yaml::Document>> {
    documents_with_object_filter(data, guid_of, |class_id, _| include_class(class_id))
}

impl<'a> SerializedFile<'a> {
    /// Decodes objects from this already-parsed serialized file whose `(class_id, path_id)`
    /// satisfies `include_object`, rewriting binary PPtrs into YAML `{fileID, guid, type}` maps.
    pub fn documents_with_object_filter(
        &self,
        guid_of: impl Fn(&External) -> String,
        include_object: impl Fn(i32, i64) -> bool,
    ) -> Result<Vec<unbound_yaml::Document>> {
        let type_children: Vec<Vec<Vec<usize>>> = self
            .types
            .iter()
            .map(|(_, nodes)| children_table(nodes))
            .collect();
        let ref_children: Vec<Vec<Vec<usize>>> = self
            .ref_types
            .iter()
            .map(|r| children_table(&r.nodes))
            .collect();
        let mut docs = Vec::new();
        for &o in &self.objects {
            if !include_object(o.class_id, o.path_id) {
                continue;
            }
            let type_name = self.types[o.type_index]
                .1
                .first()
                .map(|n| n.type_name.clone())
                .with_context(|| format!("object {} has no type tree", o.path_id))?;
            let mut body = self.read_with_tables(o, &type_children[o.type_index], &ref_children)?;
            yaml_references(&mut body, &self.externals, &guid_of);
            docs.push(unbound_yaml::Document {
                class_id: o.class_id,
                file_id: o.path_id,
                stripped: false,
                type_name,
                body,
            });
        }
        Ok(docs)
    }
}

/// Owned metadata index of a Unity binary serialized file (`header + type trees + object table +
/// externals + ref_types`, with zero raw payload bytes retained). Allows reading individual
/// objects or transitive local PPtr closures directly from a chunked AssetBundle without
/// decompressing the entire serialized file.
pub struct SerializedFileIndex {
    pub version: u32,
    pub unity_version: String,
    types: Vec<(i32, Vec<TypeNode>)>,
    type_children: Vec<Vec<Vec<usize>>>,
    ref_types: Vec<RefType>,
    ref_children: Vec<Vec<Vec<usize>>>,
    pub objects: Vec<ObjectInfo>,
    id_to_index: HashMap<i64, usize>,
    pub externals: Vec<External>,
}

impl SerializedFileIndex {
    /// Returns the byte length of the header + metadata prefix required by [`Self::parse`] given
    /// the first bytes (`>= 48` bytes when available) and total serialized file size.
    pub fn header_prefix_len(head: &[u8], file_size: usize) -> Result<usize> {
        let be32 = |o: usize| -> Result<u32> {
            Ok(u32::from_be_bytes(
                head.get(o..o + 4).context("truncated")?.try_into()?,
            ))
        };
        let be64 = |o: usize| -> Result<u64> {
            Ok(u64::from_be_bytes(
                head.get(o..o + 8).context("truncated")?.try_into()?,
            ))
        };
        let version = be32(8)?;
        if !(9..=30).contains(&version) {
            bail!("unsupported serialized file version {version}");
        }
        let (header_min, data_offset) = if version >= 22 {
            (48usize, usize::try_from(be64(32)?).unwrap_or(file_size))
        } else {
            (20usize, be32(12)? as usize)
        };
        if data_offset >= header_min && data_offset <= file_size {
            Ok(data_offset)
        } else {
            Ok(file_size)
        }
    }

    /// Parses the serialized file metadata from its header prefix (`0..header_prefix_len`).
    pub fn parse(header: &[u8]) -> Result<Self> {
        let parsed = SerializedFile::parse(header)?;
        let type_children: Vec<Vec<Vec<usize>>> = parsed
            .types
            .iter()
            .map(|(_, nodes)| children_table(nodes))
            .collect();
        let ref_children: Vec<Vec<Vec<usize>>> = parsed
            .ref_types
            .iter()
            .map(|r| children_table(&r.nodes))
            .collect();
        let mut id_to_index = HashMap::with_capacity(parsed.objects.len());
        for (idx, obj) in parsed.objects.iter().enumerate() {
            id_to_index.insert(obj.path_id, idx);
        }
        Ok(Self {
            version: parsed.version,
            unity_version: parsed.unity_version,
            types: parsed.types,
            type_children,
            ref_types: parsed.ref_types,
            ref_children,
            objects: parsed.objects,
            id_to_index,
            externals: parsed.externals,
        })
    }

    fn decode_object(
        &self,
        o: ObjectInfo,
        slice: &[u8],
        guid_of: &dyn Fn(&External) -> String,
        local_refs: Option<&mut Vec<i64>>,
    ) -> Result<unbound_yaml::Document> {
        let nodes = &self
            .types
            .get(o.type_index)
            .with_context(|| {
                format!(
                    "object {} has out-of-range type_index {}",
                    o.path_id, o.type_index
                )
            })?
            .1;
        if nodes.is_empty() {
            bail!("the file has no type tree for object {}", o.path_id);
        }
        let type_name = nodes
            .first()
            .map(|n| n.type_name.clone())
            .with_context(|| format!("object {} has no type tree", o.path_id))?;
        let mut r = Reader::new(slice);
        let mut body = read_node(
            nodes,
            &self.type_children[o.type_index],
            0,
            &mut r,
            &self.ref_types,
            &self.ref_children,
        )?;
        yaml_references_with_locals(&mut body, &self.externals, guid_of, local_refs);
        Ok(unbound_yaml::Document {
            class_id: o.class_id,
            file_id: o.path_id,
            stripped: false,
            type_name,
            body,
        })
    }

    /// Decodes only objects whose `(class_id, path_id)` satisfies `include_object`, fetching only
    /// those objects' byte ranges through `read_slice`.
    pub fn documents_with_object_filter<'b>(
        &self,
        mut read_slice: impl FnMut(usize, usize) -> Result<Cow<'b, [u8]>>,
        guid_of: impl Fn(&External) -> String,
        include_object: impl Fn(i32, i64) -> bool,
    ) -> Result<Vec<unbound_yaml::Document>> {
        let mut docs = Vec::new();
        for &o in &self.objects {
            if !include_object(o.class_id, o.path_id) {
                continue;
            }
            let slice = read_slice(o.offset, o.size)?;
            docs.push(self.decode_object(o, &slice, &guid_of, None)?);
        }
        Ok(docs)
    }

    /// Decodes the transitive local PPtr closure reachable from `seeds` (skipping IDs in `skip`
    /// and bundle-header classes `142` `AssetBundle` / `115` `MonoScript`), reading only the
    /// visited objects' byte ranges and returning documents in original serialized object order.
    pub fn documents_for_closure<'b>(
        &self,
        mut read_slice: impl FnMut(usize, usize) -> Result<Cow<'b, [u8]>>,
        guid_of: impl Fn(&External) -> String,
        seeds: &[i64],
        skip: &HashSet<i64>,
    ) -> Result<Vec<unbound_yaml::Document>> {
        let mut visited = HashSet::with_capacity(seeds.len().saturating_mul(2));
        let mut queue = VecDeque::with_capacity(seeds.len());
        for &seed in seeds {
            if seed != 0 && !skip.contains(&seed) && visited.insert(seed) {
                queue.push_back(seed);
            }
        }
        let mut collected: Vec<(usize, unbound_yaml::Document)> = Vec::new();
        let mut local_refs = Vec::new();
        while let Some(path_id) = queue.pop_front() {
            let Some(&obj_idx) = self.id_to_index.get(&path_id) else {
                continue;
            };
            let o = self.objects[obj_idx];
            if o.class_id == 142 || o.class_id == 115 {
                continue;
            }
            let slice = read_slice(o.offset, o.size)?;
            local_refs.clear();
            let doc = self.decode_object(o, &slice, &guid_of, Some(&mut local_refs))?;
            for &dep in &local_refs {
                if dep != 0 && !skip.contains(&dep) && visited.insert(dep) {
                    queue.push_back(dep);
                }
            }
            collected.push((obj_idx, doc));
        }
        collected.sort_by_key(|(idx, _)| *idx);
        Ok(collected.into_iter().map(|(_, doc)| doc).collect())
    }
}

/// Like [`documents_with`], but decodes only objects whose `(class_id, path_id)` satisfies
/// `include_object`. Used both for header-only bundle opens and selective `LoadAsset` decoding.
pub fn documents_with_object_filter(
    data: &[u8],
    guid_of: impl Fn(&External) -> String,
    include_object: impl Fn(i32, i64) -> bool,
) -> Result<Vec<unbound_yaml::Document>> {
    SerializedFile::parse(data)?.documents_with_object_filter(guid_of, include_object)
}

/// References (`{m_FileID, m_PathID}`) as the YAML form writes them: `{fileID}` within the file,
/// `{fileID, guid, type: 2}` into another (by its GUID from the externals).
fn yaml_references(
    value: &mut Value,
    externals: &[External],
    guid_of: &dyn Fn(&External) -> String,
) {
    yaml_references_with_locals(value, externals, guid_of, None);
}

fn yaml_references_with_locals(
    value: &mut Value,
    externals: &[External],
    guid_of: &dyn Fn(&External) -> String,
    mut local_refs: Option<&mut Vec<i64>>,
) {
    match value {
        Value::Seq(items) => {
            for v in items.iter_mut() {
                yaml_references_with_locals(v, externals, guid_of, local_refs.as_deref_mut());
            }
        }
        Value::Map(map) => {
            let is_reference =
                map.0.len() == 2 && map.0[0].0 == "m_FileID" && map.0[1].0 == "m_PathID";
            if !is_reference {
                for (_, v) in map.0.iter_mut() {
                    yaml_references_with_locals(v, externals, guid_of, local_refs.as_deref_mut());
                }
                return;
            }
            let scalar = |v: &Value| match v {
                Value::Scalar(s) => s.parse::<i64>().unwrap_or(0),
                _ => 0,
            };
            let (file, path) = (scalar(&map.0[0].1), scalar(&map.0[1].1));
            let mut out = Map::default();
            out.0
                .push(("fileID".into(), Value::Scalar(path.to_string())));
            if file > 0 {
                let guid = externals
                    .get(file as usize - 1)
                    .map(guid_of)
                    .unwrap_or_else(|| "0".repeat(32));
                out.0.push(("guid".into(), Value::Scalar(guid)));
                out.0.push(("type".into(), Value::Scalar("2".into())));
            } else if path != 0
                && let Some(locals) = local_refs.as_deref_mut()
            {
                locals.push(path);
            }
            *map = out;
        }
        _ => {}
    }
}

/// The objects of a serialized file: path id → (offset, size) of its data.
pub fn objects(file: &[u8]) -> Result<Vec<(i64, usize, usize)>> {
    Ok(SerializedFile::parse(file)?
        .objects
        .iter()
        .map(|o| (o.path_id, o.offset, o.size))
        .collect())
}

/// The data of object `path_id`.
pub fn object(file: &[u8], path_id: i64) -> Result<&[u8]> {
    SerializedFile::parse(file)?.object_data(path_id)
}

/// Little-endian reads of an object's fields, 4-byte aligned as Unity writes them.
pub struct Reader<'a> {
    data: &'a [u8],
    pub at: usize,
}

impl<'a> Reader<'a> {
    pub fn new(data: &'a [u8]) -> Self {
        Reader { data, at: 0 }
    }

    pub fn bytes(&mut self, n: usize) -> Result<&'a [u8]> {
        let b = self
            .data
            .get(self.at..self.at + n)
            .context("the object ends early")?;
        self.at += n;
        Ok(b)
    }

    pub fn i32(&mut self) -> Result<i32> {
        Ok(i32::from_le_bytes(self.bytes(4)?.try_into()?))
    }

    pub fn i64(&mut self) -> Result<i64> {
        Ok(i64::from_le_bytes(self.bytes(8)?.try_into()?))
    }

    pub fn f32(&mut self) -> Result<f32> {
        Ok(f32::from_le_bytes(self.bytes(4)?.try_into()?))
    }

    pub fn align(&mut self) {
        self.at = (self.at + 3) & !3;
    }
}

/// Result of serializing documents into a Unity binary SerializedFile (format 22).
#[derive(Debug, Clone)]
pub struct WrittenSerializedFile {
    pub bytes: Vec<u8>,
    /// Per serialized object: `(path_id, absolute_byte_offset, byte_size)`.
    pub objects: Vec<(i64, u64, u64)>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
enum FieldSchema {
    Null,
    Bool,
    SInt32,
    SInt64,
    String,
    TypelessData,
    PPtr,
    RefData,
    Seq(Box<FieldSchema>),
    Map(Vec<(String, FieldSchema)>),
}

type RefTypeKey = (String, String, String);

fn is_pptr_map(map: &Map) -> bool {
    map.0.len() == 2 && map.0[0].0 == "m_FileID" && map.0[1].0 == "m_PathID"
}

fn ref_entry_type_key(map: &Map) -> Option<RefTypeKey> {
    let ty = map.get("type")?.as_map()?;
    let get_str = |k: &str| {
        ty.get(k)
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string()
    };
    if ty.get("class").is_some() && (map.get("rid").is_some() || map.get("data").is_some()) {
        Some((get_str("class"), get_str("ns"), get_str("asm")))
    } else {
        None
    }
}

fn merge_schema(a: FieldSchema, b: FieldSchema) -> FieldSchema {
    use FieldSchema::*;
    if a == b {
        return a;
    }
    match (a, b) {
        (Null, other) | (other, Null) => other,
        (Seq(ea), Seq(eb)) => Seq(Box::new(merge_schema(*ea, *eb))),
        (Map(mut ma), Map(mb)) => {
            for (k, vb) in mb {
                if let Some((_, va)) = ma.iter_mut().find(|(ka, _)| ka == &k) {
                    let prev = std::mem::replace(va, Null);
                    *va = merge_schema(prev, vb);
                } else {
                    ma.push((k, vb));
                }
            }
            Map(ma)
        }
        (PPtr, Map(m)) | (Map(m), PPtr) => {
            let pptr_map = vec![("m_FileID".into(), SInt32), ("m_PathID".into(), SInt64)];
            merge_schema(Map(pptr_map), Map(m))
        }
        (Bool | SInt32 | SInt64 | String, Bool | SInt32 | SInt64 | String) => String,
        // Preserve structured maps/seqs if mixed with a scalar/null fallback.
        (Map(m), _) | (_, Map(m)) => Map(m),
        (Seq(s), _) | (_, Seq(s)) => Seq(s),
        (_, other) => other,
    }
}

fn infer_schema(
    field_name: &str,
    value: &Value,
    ref_schemas: &mut Vec<(RefTypeKey, FieldSchema)>,
) -> FieldSchema {
    match value {
        Value::Null => FieldSchema::Null,
        Value::Scalar(_) => match field_name {
            "image data" | "m_FontData" | "m_IndexBuffer" => FieldSchema::TypelessData,
            "m_IsStreamedSceneAssetBundle" => FieldSchema::Bool,
            "m_PathFlags" | "preloadIndex" | "preloadSize" | "m_FileID" => FieldSchema::SInt32,
            "m_PathID" => FieldSchema::SInt64,
            _ => FieldSchema::String,
        },
        Value::Seq(items) => {
            let mut elem = FieldSchema::Null;
            for item in items {
                let s = infer_schema("data", item, ref_schemas);
                elem = merge_schema(elem, s);
            }
            if elem == FieldSchema::Null {
                elem = FieldSchema::String;
            }
            FieldSchema::Seq(Box::new(elem))
        }
        Value::Map(map) => {
            if is_pptr_map(map) {
                return FieldSchema::PPtr;
            }
            let ref_key = ref_entry_type_key(map);
            let mut saw_ref_data = false;
            let mut fields: Vec<(String, FieldSchema)> = Vec::with_capacity(map.0.len());
            for (k, v) in &map.0 {
                let child = if k == "data" && ref_key.is_some() {
                    saw_ref_data = true;
                    if let Some(ref key) = ref_key
                        && !key.0.is_empty()
                    {
                        let data_schema = infer_schema("Base", v, ref_schemas);
                        if let Some((_, existing)) =
                            ref_schemas.iter_mut().find(|(rk, _)| rk == key)
                        {
                            let prev = std::mem::replace(existing, FieldSchema::Null);
                            *existing = merge_schema(prev, data_schema);
                        } else {
                            ref_schemas.push((key.clone(), data_schema));
                        }
                    }
                    FieldSchema::RefData
                } else {
                    infer_schema(k, v, ref_schemas)
                };
                if let Some((_, existing)) = fields.iter_mut().find(|(ek, _)| ek == k) {
                    let prev = std::mem::replace(existing, FieldSchema::Null);
                    *existing = merge_schema(prev, child);
                } else {
                    fields.push((k.clone(), child));
                }
            }
            if !saw_ref_data
                && let Some(ref key) = ref_key
                && !key.0.is_empty()
                && !ref_schemas.iter().any(|(rk, _)| rk == key)
            {
                ref_schemas.push((key.clone(), FieldSchema::Map(Vec::new())));
            }
            FieldSchema::Map(fields)
        }
    }
}

fn build_type_nodes(
    root_type_name: &str,
    root_field_name: &str,
    schema: &FieldSchema,
    level: u8,
    out: &mut Vec<TypeNode>,
) {
    match schema {
        FieldSchema::Null | FieldSchema::String => {
            out.push(TypeNode {
                level,
                type_name: "string".to_string(),
                name: root_field_name.to_string(),
                byte_size: -1,
                meta_flag: 0,
            });
            out.push(TypeNode {
                level: level.saturating_add(1),
                type_name: "Array".to_string(),
                name: "Array".to_string(),
                byte_size: -1,
                meta_flag: ALIGN,
            });
            out.push(TypeNode {
                level: level.saturating_add(2),
                type_name: "int".to_string(),
                name: "size".to_string(),
                byte_size: 4,
                meta_flag: 0,
            });
            out.push(TypeNode {
                level: level.saturating_add(2),
                type_name: "char".to_string(),
                name: "data".to_string(),
                byte_size: 1,
                meta_flag: 0,
            });
        }
        FieldSchema::Bool => {
            out.push(TypeNode {
                level,
                type_name: "bool".to_string(),
                name: root_field_name.to_string(),
                byte_size: 1,
                meta_flag: ALIGN,
            });
        }
        FieldSchema::SInt32 => {
            out.push(TypeNode {
                level,
                type_name: "SInt32".to_string(),
                name: root_field_name.to_string(),
                byte_size: 4,
                meta_flag: 0,
            });
        }
        FieldSchema::SInt64 => {
            out.push(TypeNode {
                level,
                type_name: "SInt64".to_string(),
                name: root_field_name.to_string(),
                byte_size: 8,
                meta_flag: 0,
            });
        }
        FieldSchema::TypelessData => {
            out.push(TypeNode {
                level,
                type_name: "TypelessData".to_string(),
                name: root_field_name.to_string(),
                byte_size: -1,
                meta_flag: ALIGN,
            });
        }
        FieldSchema::PPtr => {
            out.push(TypeNode {
                level,
                type_name: "PPtr<Object>".to_string(),
                name: root_field_name.to_string(),
                byte_size: 12,
                meta_flag: 0,
            });
            out.push(TypeNode {
                level: level.saturating_add(1),
                type_name: "int".to_string(),
                name: "m_FileID".to_string(),
                byte_size: 4,
                meta_flag: 0,
            });
            out.push(TypeNode {
                level: level.saturating_add(1),
                type_name: "SInt64".to_string(),
                name: "m_PathID".to_string(),
                byte_size: 8,
                meta_flag: 0,
            });
        }
        FieldSchema::RefData => {
            out.push(TypeNode {
                level,
                type_name: REFERENCED_DATA.to_string(),
                name: root_field_name.to_string(),
                byte_size: -1,
                meta_flag: 0,
            });
        }
        FieldSchema::Seq(elem) => {
            out.push(TypeNode {
                level,
                type_name: "vector".to_string(),
                name: root_field_name.to_string(),
                byte_size: -1,
                meta_flag: 0,
            });
            out.push(TypeNode {
                level: level.saturating_add(1),
                type_name: "Array".to_string(),
                name: "Array".to_string(),
                byte_size: -1,
                meta_flag: 0,
            });
            out.push(TypeNode {
                level: level.saturating_add(2),
                type_name: "int".to_string(),
                name: "size".to_string(),
                byte_size: 4,
                meta_flag: 0,
            });
            build_type_nodes("Generic", "data", elem, level.saturating_add(2), out);
        }
        FieldSchema::Map(fields) => {
            if fields.is_empty() && level > 0 {
                // Unity represents an empty nested YAML map `{}` (e.g. AnimatorStateMachine
                // `m_StateMachineTransitions: {}`) as a 0-length `map` container rather than a
                // childless leaf node.
                out.push(TypeNode {
                    level,
                    type_name: "map".to_string(),
                    name: root_field_name.to_string(),
                    byte_size: -1,
                    meta_flag: 0,
                });
                out.push(TypeNode {
                    level: level.saturating_add(1),
                    type_name: "Array".to_string(),
                    name: "Array".to_string(),
                    byte_size: -1,
                    meta_flag: 0,
                });
                out.push(TypeNode {
                    level: level.saturating_add(2),
                    type_name: "int".to_string(),
                    name: "size".to_string(),
                    byte_size: 4,
                    meta_flag: 0,
                });
                out.push(TypeNode {
                    level: level.saturating_add(2),
                    type_name: "pair".to_string(),
                    name: "data".to_string(),
                    byte_size: -1,
                    meta_flag: 0,
                });
                build_type_nodes(
                    "Generic",
                    "first",
                    &FieldSchema::String,
                    level.saturating_add(3),
                    out,
                );
                build_type_nodes(
                    "Generic",
                    "second",
                    &FieldSchema::String,
                    level.saturating_add(3),
                    out,
                );
            } else {
                out.push(TypeNode {
                    level,
                    type_name: root_type_name.to_string(),
                    name: root_field_name.to_string(),
                    byte_size: -1,
                    meta_flag: 0,
                });
                for (k, child) in fields {
                    build_type_nodes("Generic", k, child, level.saturating_add(1), out);
                }
            }
        }
    }
}

fn align4(buf: &mut Vec<u8>) {
    while buf.len() & 3 != 0 {
        buf.push(0);
    }
}

fn write_hex_bytes(hex: &str) -> Vec<u8> {
    let raw = hex.as_bytes();
    let mut out = Vec::with_capacity(raw.len() / 2);
    let nib = |b: u8| match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    };
    for pair in raw.chunks_exact(2) {
        if let (Some(hi), Some(lo)) = (nib(pair[0]), nib(pair[1])) {
            out.push((hi << 4) | lo);
        }
    }
    out
}

fn write_value_by_schema(
    schema: &FieldSchema,
    value: &Value,
    ref_schemas: &[(RefTypeKey, FieldSchema)],
    is_root: bool,
    out: &mut Vec<u8>,
) {
    match schema {
        FieldSchema::Null | FieldSchema::String => {
            let s = match value {
                Value::Scalar(s) => s.as_bytes(),
                _ => &[],
            };
            out.extend_from_slice(&(s.len() as i32).to_le_bytes());
            out.extend_from_slice(s);
            align4(out);
        }
        FieldSchema::Bool => {
            let b = match value {
                Value::Scalar(s) => matches!(s.as_str(), "1" | "true" | "True"),
                _ => false,
            };
            out.push(u8::from(b));
            align4(out);
        }
        FieldSchema::SInt32 => {
            let v = match value {
                Value::Scalar(s) => s.parse::<i32>().unwrap_or(0),
                _ => 0,
            };
            out.extend_from_slice(&v.to_le_bytes());
        }
        FieldSchema::SInt64 => {
            let v = match value {
                Value::Scalar(s) => s.parse::<i64>().unwrap_or(0),
                _ => 0,
            };
            out.extend_from_slice(&v.to_le_bytes());
        }
        FieldSchema::TypelessData => {
            let bytes = match value {
                Value::Scalar(hex) => write_hex_bytes(hex),
                _ => Vec::new(),
            };
            out.extend_from_slice(&(bytes.len() as i32).to_le_bytes());
            out.extend_from_slice(&bytes);
            align4(out);
        }
        FieldSchema::PPtr => {
            let (file_id, path_id) = match value {
                Value::Map(m) => {
                    let f = m
                        .get("m_FileID")
                        .and_then(Value::as_str)
                        .and_then(|s| s.parse::<i32>().ok())
                        .unwrap_or(0);
                    let p = m
                        .get("m_PathID")
                        .and_then(Value::as_str)
                        .and_then(|s| s.parse::<i64>().ok())
                        .unwrap_or(0);
                    (f, p)
                }
                _ => (0, 0),
            };
            out.extend_from_slice(&file_id.to_le_bytes());
            out.extend_from_slice(&path_id.to_le_bytes());
        }
        FieldSchema::RefData => {
            // Handled by parent Map where sibling `type` gives the concrete RefTypeKey.
        }
        FieldSchema::Seq(elem_schema) => match value {
            Value::Seq(items) => {
                out.extend_from_slice(&(items.len() as i32).to_le_bytes());
                for item in items {
                    write_value_by_schema(elem_schema, item, ref_schemas, false, out);
                }
            }
            _ => {
                out.extend_from_slice(&0i32.to_le_bytes());
            }
        },
        FieldSchema::Map(fields) => {
            if fields.is_empty() && !is_root {
                out.extend_from_slice(&0i32.to_le_bytes());
                return;
            }
            let empty_map = Map::default();
            let map = match value {
                Value::Map(m) => m,
                _ => &empty_map,
            };
            let ref_key = ref_entry_type_key(map);
            for (k, child_schema) in fields {
                let child_val = map.get(k).unwrap_or(&Value::Null);
                if matches!(child_schema, FieldSchema::RefData) {
                    if let Some(ref key) = ref_key
                        && !key.0.is_empty()
                        && let Some((_, FieldSchema::Map(ref_fields))) =
                            ref_schemas.iter().find(|(rk, _)| rk == key)
                    {
                        let ref_map = match child_val {
                            Value::Map(m) => m,
                            _ => &empty_map,
                        };
                        for (rk, rf_schema) in ref_fields {
                            let rv = ref_map.get(rk).unwrap_or(&Value::Null);
                            write_value_by_schema(rf_schema, rv, ref_schemas, false, out);
                        }
                    }
                } else {
                    write_value_by_schema(child_schema, child_val, ref_schemas, false, out);
                }
            }
        }
    }
}

fn write_type_entry(
    meta: &mut Vec<u8>,
    class_id: i32,
    script_index: i16,
    nodes: &[TypeNode],
    ref_names: Option<&RefTypeKey>,
) {
    meta.extend_from_slice(&class_id.to_le_bytes());
    meta.push(0); // is_stripped_type
    meta.extend_from_slice(&script_index.to_le_bytes());
    let is_ref = ref_names.is_some();
    let has_script = if is_ref {
        script_index >= 0
    } else {
        class_id == 114 || class_id < 0
    };
    if has_script {
        meta.extend_from_slice(&[0u8; 16]);
    }
    meta.extend_from_slice(&[0u8; 16]); // old_type_hash

    // Build local string buffer for this type tree.
    let mut strings = Vec::new();
    let mut offsets: Vec<(u32, u32)> = Vec::with_capacity(nodes.len());
    let mut intern = |s: &str| -> u32 {
        let off = strings.len() as u32;
        strings.extend_from_slice(s.as_bytes());
        strings.push(0);
        off
    };
    for node in nodes {
        let t_off = intern(&node.type_name);
        let n_off = intern(&node.name);
        offsets.push((t_off, n_off));
    }

    meta.extend_from_slice(&(nodes.len() as u32).to_le_bytes());
    meta.extend_from_slice(&(strings.len() as u32).to_le_bytes());
    for (k, (node, &(t_off, n_off))) in nodes.iter().zip(offsets.iter()).enumerate() {
        let type_flags: u8 = u8::from(node.type_name == "Array");
        meta.extend_from_slice(&1u16.to_le_bytes()); // version
        meta.push(node.level);
        meta.push(type_flags);
        meta.extend_from_slice(&t_off.to_le_bytes());
        meta.extend_from_slice(&n_off.to_le_bytes());
        meta.extend_from_slice(&node.byte_size.to_le_bytes());
        meta.extend_from_slice(&(k as i32).to_le_bytes());
        meta.extend_from_slice(&node.meta_flag.to_le_bytes());
        meta.extend_from_slice(&0u64.to_le_bytes()); // ref_type_hash (version >= 19)
    }
    meta.extend_from_slice(&strings);
    if let Some((class, ns, asm)) = ref_names {
        meta.extend_from_slice(class.as_bytes());
        meta.push(0);
        meta.extend_from_slice(ns.as_bytes());
        meta.push(0);
        meta.extend_from_slice(asm.as_bytes());
        meta.push(0);
    } else {
        meta.extend_from_slice(&0u32.to_le_bytes()); // type_dependencies_count
    }
}

fn is_yaml_kv_map_field(field_name: &str) -> bool {
    matches!(
        field_name,
        "m_TexEnvs" | "m_Floats" | "m_Ints" | "m_Colors" | "m_RenderDataMap"
    )
}

/// Converts Unity YAML map-as-sequence entries (`- _MainTex: { ... }`, `- _Color: { ... }`)
/// into Unity's canonical binary `pair { first, second }` entries so `infer_schema` does not
/// merge distinct property keys into one multi-key struct.
fn normalize_yaml_maps_for_binary(field_name: &str, value: &Value) -> Value {
    match value {
        Value::Map(map) => Value::Map(Map::from(
            map.0
                .iter()
                .map(|(k, v)| (k.clone(), normalize_yaml_maps_for_binary(k, v)))
                .collect::<Vec<_>>(),
        )),
        Value::Seq(items) => {
            let all_single_key = !items.is_empty()
                && items.iter().all(
                    |item| matches!(item, Value::Map(m) if m.0.len() == 1 && m.0[0].0 != "first"),
                );
            let distinct_keys = if all_single_key && items.len() >= 2 {
                let first_key = match &items[0] {
                    Value::Map(m) => m.0[0].0.as_str(),
                    _ => "",
                };
                items[1..].iter().any(|item| match item {
                    Value::Map(m) => m.0[0].0.as_str() != first_key,
                    _ => false,
                })
            } else {
                false
            };
            if all_single_key && (distinct_keys || is_yaml_kv_map_field(field_name)) {
                Value::Seq(
                    items
                        .iter()
                        .map(|item| match item {
                            Value::Map(m) => {
                                let (k, v) = &m.0[0];
                                Value::Map(Map::from(vec![
                                    ("first".to_string(), Value::Scalar(k.clone())),
                                    (
                                        "second".to_string(),
                                        normalize_yaml_maps_for_binary("second", v),
                                    ),
                                ]))
                            }
                            other => other.clone(),
                        })
                        .collect(),
                )
            } else {
                Value::Seq(
                    items
                        .iter()
                        .map(|item| normalize_yaml_maps_for_binary("data", item))
                        .collect(),
                )
            }
        }
        other => other.clone(),
    }
}

/// Serializes `docs` and `externals` into a Unity format-22 little-endian binary `SerializedFile`
/// with full type trees (including polymorphic `[SerializeReference]` ref types), readable by
/// [`SerializedFile::parse`] and [`documents_with`].
pub fn write_serialized_file(
    unity_version: &str,
    target_platform: i32,
    docs: &[unbound_yaml::Document],
    externals: &[External],
) -> Result<WrittenSerializedFile> {
    const VERSION: u32 = 22;

    let normalized_bodies: Vec<Value> = docs
        .iter()
        .map(|doc| normalize_yaml_maps_for_binary("Base", &doc.body))
        .collect();

    let mut ref_schemas: Vec<(RefTypeKey, FieldSchema)> = Vec::new();
    let mut doc_schemas: Vec<FieldSchema> = Vec::with_capacity(docs.len());
    for body in &normalized_bodies {
        let mut schema = infer_schema("Base", body, &mut ref_schemas);
        if !matches!(schema, FieldSchema::Map(ref f) if !f.is_empty()) {
            schema = FieldSchema::Map(vec![("m_Name".to_string(), FieldSchema::String)]);
        }
        doc_schemas.push(schema);
    }

    // Deduplicate identical (class_id, type_name, schema) entries to keep metadata compact.
    let mut types: Vec<(i32, String, FieldSchema, Vec<TypeNode>)> = Vec::new();
    let mut doc_type_indices: Vec<usize> = Vec::with_capacity(docs.len());
    for (doc, schema) in docs.iter().zip(doc_schemas.iter()) {
        if let Some(idx) = types.iter().position(|(cid, tname, s, _)| {
            *cid == doc.class_id && tname == &doc.type_name && s == schema
        }) {
            doc_type_indices.push(idx);
        } else {
            let mut nodes = Vec::new();
            build_type_nodes(&doc.type_name, "Base", schema, 0, &mut nodes);
            let idx = types.len();
            types.push((doc.class_id, doc.type_name.clone(), schema.clone(), nodes));
            doc_type_indices.push(idx);
        }
    }

    // Encode each object's binary payload with 8-byte alignment between objects.
    let mut data_section = Vec::new();
    let mut obj_entries: Vec<(i64, u64, u32, u32)> = Vec::with_capacity(docs.len());
    for (idx, doc) in docs.iter().enumerate() {
        while data_section.len() & 7 != 0 {
            data_section.push(0);
        }
        let start = data_section.len() as u64;
        write_value_by_schema(
            &doc_schemas[idx],
            &normalized_bodies[idx],
            &ref_schemas,
            true,
            &mut data_section,
        );
        let size = (data_section.len() as u64 - start) as u32;
        obj_entries.push((doc.file_id, start, size, doc_type_indices[idx] as u32));
    }

    // Build metadata section.
    let mut meta = Vec::new();
    meta.extend_from_slice(unity_version.as_bytes());
    meta.push(0);
    meta.extend_from_slice(&target_platform.to_le_bytes());
    meta.push(1); // enable_type_tree = true

    meta.extend_from_slice(&(types.len() as u32).to_le_bytes());
    let mut next_script_idx: i16 = 0;
    for (class_id, _, _, nodes) in &types {
        let script_idx = if *class_id == 114 {
            let s = next_script_idx;
            next_script_idx = next_script_idx.wrapping_add(1);
            s
        } else {
            -1
        };
        write_type_entry(&mut meta, *class_id, script_idx, nodes, None);
    }

    meta.extend_from_slice(&(obj_entries.len() as u32).to_le_bytes());
    for &(path_id, byte_start, byte_size, type_index) in &obj_entries {
        align4(&mut meta);
        meta.extend_from_slice(&path_id.to_le_bytes());
        meta.extend_from_slice(&byte_start.to_le_bytes());
        meta.extend_from_slice(&byte_size.to_le_bytes());
        meta.extend_from_slice(&type_index.to_le_bytes());
    }

    // Script types table (empty).
    meta.extend_from_slice(&0u32.to_le_bytes());

    // External file references.
    meta.extend_from_slice(&(externals.len() as u32).to_le_bytes());
    for ext in externals {
        meta.push(0); // temp_empty
        meta.extend_from_slice(&ext.guid);
        meta.extend_from_slice(&0i32.to_le_bytes()); // external type
        meta.extend_from_slice(ext.path.as_bytes());
        meta.push(0);
    }

    // Managed reference types (`[SerializeReference]`).
    meta.extend_from_slice(&(ref_schemas.len() as u32).to_le_bytes());
    for (key, schema) in &ref_schemas {
        let mut nodes = Vec::new();
        let root_schema = if matches!(schema, FieldSchema::Map(_)) {
            schema.clone()
        } else {
            FieldSchema::Map(Vec::new())
        };
        build_type_nodes(&key.0, "Base", &root_schema, 0, &mut nodes);
        write_type_entry(&mut meta, -2, -1, &nodes, Some(key));
    }

    meta.push(0); // user_information

    let metadata_size = meta.len() as u32;
    let header_and_meta = 48usize + meta.len();
    let data_offset = header_and_meta.next_multiple_of(16) as u64;
    let file_size = data_offset + data_section.len() as u64;

    let mut out = Vec::with_capacity(file_size as usize);
    out.extend_from_slice(&0u32.to_be_bytes()); // legacy metadata_size
    out.extend_from_slice(&0u32.to_be_bytes()); // legacy file_size
    out.extend_from_slice(&VERSION.to_be_bytes());
    out.extend_from_slice(&0u32.to_be_bytes()); // legacy data_offset
    out.push(0); // big_endian = false
    out.extend_from_slice(&[0u8; 3]); // reserved
    out.extend_from_slice(&metadata_size.to_be_bytes());
    out.extend_from_slice(&file_size.to_be_bytes());
    out.extend_from_slice(&data_offset.to_be_bytes());
    out.extend_from_slice(&0u64.to_be_bytes()); // unknown
    out.extend_from_slice(&meta);
    out.resize(data_offset as usize, 0);
    out.extend_from_slice(&data_section);

    let objects = obj_entries
        .into_iter()
        .map(|(path_id, start, size, _)| (path_id, data_offset + start, u64::from(size)))
        .collect();

    Ok(WrittenSerializedFile {
        bytes: out,
        objects,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn encode_hex_matches_lowercase_byte_formatting() {
        let all_bytes: Vec<u8> = (0u8..=255).collect();
        let expected: String = all_bytes.iter().map(|b| format!("{b:02x}")).collect();
        assert_eq!(encode_hex(&all_bytes), expected);
        assert_eq!(encode_hex(&[]), "");
        let large = vec![0xab; 65_536];
        let hex = encode_hex(&large);
        assert_eq!(hex.len(), large.len() * 2);
        assert!(hex.starts_with("abababab"));
        assert!(hex.ends_with("abababab"));
    }

    #[test]
    fn children_table_matches_nested_levels_and_level_gaps() {
        let node = |level: u8| TypeNode {
            level,
            type_name: String::new(),
            name: String::new(),
            byte_size: 0,
            meta_flag: 0,
        };
        let nodes = vec![
            node(0), // 0: root -> children [1, 4, 6]
            node(1), // 1 -> children [2, 3]
            node(2), // 2
            node(2), // 3
            node(1), // 4 -> level jump to 3 (skipped), child [5] is not direct
            node(3), // 5
            node(1), // 6 -> child [7]
            node(2), // 7
        ];
        let table = children_table(&nodes);
        assert_eq!(table[0], vec![1, 4, 6]);
        assert_eq!(table[1], vec![2, 3]);
        assert!(table[2].is_empty());
        assert!(table[3].is_empty());
        assert!(table[4].is_empty());
        assert!(table[5].is_empty());
        assert_eq!(table[6], vec![7]);
        assert!(table[7].is_empty());
        assert!(children_table(&[]).is_empty());
    }

    #[test]
    fn write_serialized_file_round_trips_objects_externals_typeless_data_and_managed_references() {
        let ab_doc = unbound_yaml::Document {
            class_id: 142,
            file_id: 1,
            type_name: "AssetBundle".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("test_bundle".into())),
                (
                    "m_Container".into(),
                    Value::Seq(vec![Value::Map(Map::from(vec![
                        ("first".into(), Value::Scalar("assets/demo.asset".into())),
                        (
                            "second".into(),
                            Value::Map(Map::from(vec![
                                ("preloadIndex".into(), Value::Scalar("0".into())),
                                ("preloadSize".into(), Value::Scalar("1".into())),
                                (
                                    "asset".into(),
                                    Value::Map(Map::from(vec![
                                        ("m_FileID".into(), Value::Scalar("0".into())),
                                        ("m_PathID".into(), Value::Scalar("200".into())),
                                    ])),
                                ),
                            ])),
                        ),
                    ]))]),
                ),
            ])),
            stripped: false,
        };

        let script_doc = unbound_yaml::Document {
            class_id: 115,
            file_id: 100,
            type_name: "MonoScript".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("SampleAsset".into())),
                ("m_ClassName".into(), Value::Scalar("SampleAsset".into())),
                ("m_Namespace".into(), Value::Scalar("Demo".into())),
                (
                    "m_AssemblyName".into(),
                    Value::Scalar("Assembly-CSharp.dll".into()),
                ),
            ])),
            stripped: false,
        };

        // MonoBehaviour with polymorphic [SerializeReference] ManagedReferencesRegistry and external PPtr.
        let mb_doc = unbound_yaml::Document {
            class_id: 114,
            file_id: 200,
            type_name: "MonoBehaviour".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("DemoData".into())),
                ("m_Enabled".into(), Value::Scalar("1".into())),
                (
                    "m_Script".into(),
                    Value::Map(Map::from(vec![
                        ("m_FileID".into(), Value::Scalar("0".into())),
                        ("m_PathID".into(), Value::Scalar("100".into())),
                    ])),
                ),
                (
                    "externalRef".into(),
                    Value::Map(Map::from(vec![
                        ("m_FileID".into(), Value::Scalar("1".into())),
                        ("m_PathID".into(), Value::Scalar("999".into())),
                    ])),
                ),
                ("m_EmptyTransitions".into(), Value::Map(Map::default())),
                (
                    "references".into(),
                    Value::Map(Map::from(vec![
                        ("version".into(), Value::Scalar("2".into())),
                        (
                            "RefIds".into(),
                            Value::Seq(vec![Value::Map(Map::from(vec![
                                ("rid".into(), Value::Scalar("7".into())),
                                (
                                    "type".into(),
                                    Value::Map(Map::from(vec![
                                        ("class".into(), Value::Scalar("Payload".into())),
                                        ("ns".into(), Value::Scalar("Demo".into())),
                                        ("asm".into(), Value::Scalar("Assembly-CSharp".into())),
                                    ])),
                                ),
                                (
                                    "data".into(),
                                    Value::Map(Map::from(vec![
                                        ("label".into(), Value::Scalar("hello".into())),
                                        ("count".into(), Value::Scalar("42".into())),
                                    ])),
                                ),
                            ]))]),
                        ),
                    ])),
                ),
            ])),
            stripped: false,
        };

        // Texture2D with TypelessData hex image payload.
        let tex_doc = unbound_yaml::Document {
            class_id: 28,
            file_id: 300,
            type_name: "Texture2D".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("Pixel".into())),
                ("m_Width".into(), Value::Scalar("1".into())),
                ("m_Height".into(), Value::Scalar("1".into())),
                ("image data".into(), Value::Scalar("ff0080ff".into())),
            ])),
            stripped: false,
        };

        // Second Texture2D with identical schema to verify type deduplication.
        let tex_doc2 = unbound_yaml::Document {
            class_id: 28,
            file_id: 301,
            type_name: "Texture2D".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("Pixel2".into())),
                ("m_Width".into(), Value::Scalar("2".into())),
                ("m_Height".into(), Value::Scalar("2".into())),
                ("image data".into(), Value::Scalar("01020304".into())),
            ])),
            stripped: false,
        };

        let externals = vec![External {
            guid: [0x11; 16],
            path: "archive:/CAB-shared/CAB-shared".to_string(),
        }];

        let written = write_serialized_file(
            "6000.0.71f1",
            13,
            &[ab_doc, script_doc, mb_doc, tex_doc, tex_doc2],
            &externals,
        )
        .expect("write_serialized_file");

        assert_eq!(written.objects.len(), 5);
        for &(pid, offset, size) in &written.objects {
            assert!(pid > 0);
            assert!(offset as usize + size as usize <= written.bytes.len());
            assert!(size > 0);
        }

        let parsed = SerializedFile::parse(&written.bytes).expect("SerializedFile::parse");
        assert_eq!(parsed.unity_version, "6000.0.71f1");
        assert_eq!(parsed.objects.len(), 5);
        // 5 objects across 4 distinct schemas -> Texture2D deduplicated.
        assert_eq!(parsed.types.len(), 4);
        assert_eq!(parsed.externals.len(), 1);
        assert_eq!(parsed.externals[0].path, "archive:/CAB-shared/CAB-shared");

        let decoded =
            documents_with(&written.bytes, |ext| ext.path.clone()).expect("documents_with");
        assert_eq!(decoded.len(), 5);

        let mb = decoded.iter().find(|d| d.file_id == 200).unwrap();
        assert_eq!(mb.class_id, 114);
        let mb_map = mb.body.as_map().unwrap();
        assert_eq!(mb_map.get("m_Name").unwrap().as_str(), Some("DemoData"));
        let ext_ref = mb_map.get("externalRef").unwrap().as_map().unwrap();
        assert_eq!(
            ext_ref.get("guid").unwrap().as_str(),
            Some("archive:/CAB-shared/CAB-shared")
        );
        let ref_ids = mb_map
            .get("references")
            .unwrap()
            .as_map()
            .unwrap()
            .get("RefIds")
            .unwrap()
            .as_seq()
            .unwrap();
        assert_eq!(ref_ids.len(), 1);
        let entry = ref_ids[0].as_map().unwrap();
        assert_eq!(entry.get("rid").unwrap().as_i64(), Some(7));
        let data = entry.get("data").unwrap().as_map().unwrap();
        assert_eq!(data.get("label").unwrap().as_str(), Some("hello"));
        assert_eq!(data.get("count").unwrap().as_i64(), Some(42));

        let tex = decoded.iter().find(|d| d.file_id == 300).unwrap();
        assert_eq!(
            tex.body
                .as_map()
                .unwrap()
                .get("image data")
                .unwrap()
                .as_str(),
            Some("ff0080ff")
        );
    }

    #[test]
    fn write_serialized_file_handles_empty_and_missing_serialize_reference_data() {
        let doc = unbound_yaml::Document {
            class_id: 114,
            file_id: 42,
            stripped: false,
            type_name: "MonoBehaviour".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".to_string(), Value::Scalar("RefEdgeCases".into())),
                (
                    "references".to_string(),
                    Value::Map(Map::from(vec![(
                        "RefIds".to_string(),
                        Value::Seq(vec![
                            // Entry with Null data (empty YAML `data:`).
                            Value::Map(Map::from(vec![
                                ("rid".to_string(), Value::Scalar("1".into())),
                                (
                                    "type".to_string(),
                                    Value::Map(Map::from(vec![
                                        ("class".to_string(), Value::Scalar("EmptyPayload".into())),
                                        ("ns".to_string(), Value::Scalar("Game".into())),
                                        (
                                            "asm".to_string(),
                                            Value::Scalar("Assembly-CSharp".into()),
                                        ),
                                    ])),
                                ),
                                ("data".to_string(), Value::Null),
                            ])),
                            // Entry with omitted `data` key sharing a type that has fields.
                            Value::Map(Map::from(vec![
                                ("rid".to_string(), Value::Scalar("2".into())),
                                (
                                    "type".to_string(),
                                    Value::Map(Map::from(vec![
                                        (
                                            "class".to_string(),
                                            Value::Scalar("SharedPayload".into()),
                                        ),
                                        ("ns".to_string(), Value::Scalar("Game".into())),
                                        (
                                            "asm".to_string(),
                                            Value::Scalar("Assembly-CSharp".into()),
                                        ),
                                    ])),
                                ),
                            ])),
                            // Second entry of SharedPayload with populated `data`.
                            Value::Map(Map::from(vec![
                                ("rid".to_string(), Value::Scalar("3".into())),
                                (
                                    "type".to_string(),
                                    Value::Map(Map::from(vec![
                                        (
                                            "class".to_string(),
                                            Value::Scalar("SharedPayload".into()),
                                        ),
                                        ("ns".to_string(), Value::Scalar("Game".into())),
                                        (
                                            "asm".to_string(),
                                            Value::Scalar("Assembly-CSharp".into()),
                                        ),
                                    ])),
                                ),
                                (
                                    "data".to_string(),
                                    Value::Map(Map::from(vec![(
                                        "tag".to_string(),
                                        Value::Scalar("ok".into()),
                                    )])),
                                ),
                            ])),
                        ]),
                    )])),
                ),
                // Trailing field to confirm stream alignment is preserved.
                ("m_Trailing".to_string(), Value::Scalar("after-refs".into())),
            ])),
        };

        let written =
            write_serialized_file("6000.0.71f1", 19, &[doc], &[]).expect("write_serialized_file");
        let decoded =
            documents_with(&written.bytes, |ext| ext.path.clone()).expect("documents_with");
        assert_eq!(decoded.len(), 1);
        let body = decoded[0].body.as_map().unwrap();
        assert_eq!(body.get("m_Trailing").unwrap().as_str(), Some("after-refs"));
        let ref_ids = body
            .get("references")
            .unwrap()
            .as_map()
            .unwrap()
            .get("RefIds")
            .unwrap()
            .as_seq()
            .unwrap();
        assert_eq!(ref_ids.len(), 3);
        assert_eq!(
            ref_ids[0].as_map().unwrap().get("rid").unwrap().as_i64(),
            Some(1)
        );
        assert_eq!(
            ref_ids[1].as_map().unwrap().get("rid").unwrap().as_i64(),
            Some(2)
        );
        assert_eq!(
            ref_ids[2].as_map().unwrap().get("rid").unwrap().as_i64(),
            Some(3)
        );
        assert_eq!(
            ref_ids[2]
                .as_map()
                .unwrap()
                .get("data")
                .unwrap()
                .as_map()
                .unwrap()
                .get("tag")
                .unwrap()
                .as_str(),
            Some("ok")
        );
    }

    #[test]
    fn write_serialized_file_normalizes_material_maps_and_mesh_index_buffer() {
        let mat_doc = unbound_yaml::Document {
            class_id: 21,
            file_id: 10,
            stripped: false,
            type_name: "Material".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".to_string(), Value::Scalar("SampleFontMat".into())),
                (
                    "m_SavedProperties".to_string(),
                    Value::Map(Map::from(vec![
                        (
                            "m_TexEnvs".to_string(),
                            Value::Seq(vec![
                                Value::Map(Map::from(vec![(
                                    "_MainTex".to_string(),
                                    Value::Map(Map::from(vec![
                                        (
                                            "m_Texture".to_string(),
                                            Value::Map(Map::from(vec![
                                                ("m_FileID".to_string(), Value::Scalar("0".into())),
                                                (
                                                    "m_PathID".to_string(),
                                                    Value::Scalar("42".into()),
                                                ),
                                            ])),
                                        ),
                                        (
                                            "m_Scale".to_string(),
                                            Value::Map(Map::from(vec![
                                                ("x".to_string(), Value::Scalar("1".into())),
                                                ("y".to_string(), Value::Scalar("1".into())),
                                            ])),
                                        ),
                                    ])),
                                )])),
                                Value::Map(Map::from(vec![(
                                    "_FaceTex".to_string(),
                                    Value::Map(Map::from(vec![
                                        (
                                            "m_Texture".to_string(),
                                            Value::Map(Map::from(vec![
                                                ("m_FileID".to_string(), Value::Scalar("0".into())),
                                                ("m_PathID".to_string(), Value::Scalar("0".into())),
                                            ])),
                                        ),
                                        (
                                            "m_Scale".to_string(),
                                            Value::Map(Map::from(vec![
                                                ("x".to_string(), Value::Scalar("2".into())),
                                                ("y".to_string(), Value::Scalar("2".into())),
                                            ])),
                                        ),
                                    ])),
                                )])),
                            ]),
                        ),
                        (
                            "m_Floats".to_string(),
                            Value::Seq(vec![
                                Value::Map(Map::from(vec![(
                                    "_GradientScale".to_string(),
                                    Value::Scalar("10".into()),
                                )])),
                                Value::Map(Map::from(vec![(
                                    "_ScaleRatioA".to_string(),
                                    Value::Scalar("0.9".into()),
                                )])),
                            ]),
                        ),
                        (
                            "m_Colors".to_string(),
                            Value::Seq(vec![Value::Map(Map::from(vec![(
                                "_FaceColor".to_string(),
                                Value::Map(Map::from(vec![
                                    ("r".to_string(), Value::Scalar("1".into())),
                                    ("g".to_string(), Value::Scalar("0.5".into())),
                                    ("b".to_string(), Value::Scalar("0.25".into())),
                                    ("a".to_string(), Value::Scalar("1".into())),
                                ])),
                            )]))]),
                        ),
                    ])),
                ),
            ])),
        };
        let mesh_doc = unbound_yaml::Document {
            class_id: 43,
            file_id: 11,
            stripped: false,
            type_name: "Mesh".to_string(),
            body: Value::Map(Map::from(vec![
                ("m_Name".to_string(), Value::Scalar("Tri".into())),
                ("m_IndexFormat".to_string(), Value::Scalar("0".into())),
                (
                    "m_IndexBuffer".to_string(),
                    Value::Scalar("000001000200".into()),
                ),
            ])),
        };

        let written = write_serialized_file("6000.0.71f1", 13, &[mat_doc, mesh_doc], &[])
            .expect("write_serialized_file");
        let decoded =
            documents_with(&written.bytes, |ext| ext.path.clone()).expect("documents_with");
        assert_eq!(decoded.len(), 2);

        let saved = decoded[0].body.get("m_SavedProperties").unwrap();
        let tex_envs = saved.get("m_TexEnvs").and_then(Value::as_seq).unwrap();
        assert_eq!(tex_envs.len(), 2);
        assert_eq!(
            tex_envs[0].get("first").and_then(Value::as_str),
            Some("_MainTex")
        );
        assert_eq!(
            tex_envs[0]
                .get("second")
                .and_then(|s| s.get("m_Texture"))
                .and_then(|r| r.get("fileID"))
                .and_then(Value::as_str),
            Some("42")
        );
        assert_eq!(
            tex_envs[1].get("first").and_then(Value::as_str),
            Some("_FaceTex")
        );
        let floats = saved.get("m_Floats").and_then(Value::as_seq).unwrap();
        assert_eq!(
            floats[0].get("first").and_then(Value::as_str),
            Some("_GradientScale")
        );
        assert_eq!(floats[0].get("second").and_then(Value::as_str), Some("10"));
        assert_eq!(
            floats[1].get("first").and_then(Value::as_str),
            Some("_ScaleRatioA")
        );
        assert_eq!(floats[1].get("second").and_then(Value::as_str), Some("0.9"));
        let colors = saved.get("m_Colors").and_then(Value::as_seq).unwrap();
        assert_eq!(colors.len(), 1);
        assert_eq!(
            colors[0].get("first").and_then(Value::as_str),
            Some("_FaceColor")
        );
        assert_eq!(
            colors[0]
                .get("second")
                .and_then(|c| c.get("g"))
                .and_then(Value::as_str),
            Some("0.5")
        );
        assert_eq!(
            decoded[1].body.get("m_IndexBuffer").and_then(Value::as_str),
            Some("000001000200")
        );
    }
}
