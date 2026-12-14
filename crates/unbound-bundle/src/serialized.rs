//! Unity's binary serialized files (the install's built-in resources, `unity_builtin_extra`):
//! the objects a file holds and, where the file carries type trees, each object's fields read
//! into the same value tree a YAML asset parses to.
use anyhow::{Context, Result, bail};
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
        let nodes = &self.types[o.type_index].1;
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
        let nodes = &self.types[o.type_index].1;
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

/// Like [`documents_with`], but decodes only objects whose `(class_id, path_id)` satisfies
/// `include_object`. Used both for header-only bundle opens and selective `LoadAsset` decoding.
pub fn documents_with_object_filter(
    data: &[u8],
    guid_of: impl Fn(&External) -> String,
    include_object: impl Fn(i32, i64) -> bool,
) -> Result<Vec<unbound_yaml::Document>> {
    let file = SerializedFile::parse(data)?;
    let type_children: Vec<Vec<Vec<usize>>> = file
        .types
        .iter()
        .map(|(_, nodes)| children_table(nodes))
        .collect();
    let ref_children: Vec<Vec<Vec<usize>>> = file
        .ref_types
        .iter()
        .map(|r| children_table(&r.nodes))
        .collect();
    let mut docs = Vec::new();
    for &o in &file.objects {
        if !include_object(o.class_id, o.path_id) {
            continue;
        }
        let type_name = file.types[o.type_index]
            .1
            .first()
            .map(|n| n.type_name.clone())
            .with_context(|| format!("object {} has no type tree", o.path_id))?;
        let mut body = file.read_with_tables(o, &type_children[o.type_index], &ref_children)?;
        yaml_references(&mut body, &file.externals, &guid_of);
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

/// References (`{m_FileID, m_PathID}`) as the YAML form writes them: `{fileID}` within the file,
/// `{fileID, guid, type: 2}` into another (by its GUID from the externals).
fn yaml_references(
    value: &mut Value,
    externals: &[External],
    guid_of: &dyn Fn(&External) -> String,
) {
    match value {
        Value::Seq(items) => items
            .iter_mut()
            .for_each(|v| yaml_references(v, externals, guid_of)),
        Value::Map(map) => {
            let is_reference =
                map.0.len() == 2 && map.0[0].0 == "m_FileID" && map.0[1].0 == "m_PathID";
            if !is_reference {
                map.0
                    .iter_mut()
                    .for_each(|(_, v)| yaml_references(v, externals, guid_of));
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
}
