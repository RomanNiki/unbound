//! Expanding prefab instances: the objects of each instance's source prefab (itself expanded) are
//! copied into the file under new file ids, then the instance's modifications, removals and
//! additions are applied, as the Editor merges a prefab instance. Each copied object keeps its
//! link as the Editor's merged objects do: `m_CorrespondingSourceObject` names the object of the
//! source prefab it comes from and `m_PrefabInstance` the file's PrefabInstance document, which
//! stays in the output (the source's own nested PrefabInstance documents do not: in the file,
//! the outermost instance stands for them).
use crate::path;
use anyhow::{Result, bail};
use std::{
    collections::{HashMap, HashSet},
    sync::Arc,
};
use unbound_yaml::{Document, Guid, Map, Value};

const PREFAB_INSTANCE: i32 = 1001;
const MONO_BEHAVIOUR: i32 = 114;
const TRANSFORM: i32 = 4;
const RECT_TRANSFORM: i32 = 224;
/// File ids of a prefab instance's objects: `(instance id ^ source id) & ID_MASK` when
/// nonzero and unused, otherwise a deterministic SplitMix64 fallback avoiding collisions.
const ID_MASK: i64 = 0x7fff_ffff_ffff_ffff;
/// SplitMix64 constants (Steele, Lea, Flood, OOPSLA 2014) for collision-avoiding fallback file IDs.
const SPLITMIX64_GAMMA: u64 = 0x9e37_79b9_7f4a_7c15;
const SPLITMIX64_MUL1: u64 = 0xbf58_476d_1ce4_e5b9;
const SPLITMIX64_MUL2: u64 = 0x94d0_49bb_1331_11eb;

/// The error of a prefab the project does not have (no asset has its GUID), or of a variant whose
/// parent is such a prefab: its instances are the Editor's missing-prefab instances. Any other
/// error of a source (an import Unbound cannot make) keeps the placeholders but is no missing
/// prefab for the game.
#[derive(Debug)]
pub struct MissingPrefab(pub String);

impl std::fmt::Display for MissingPrefab {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for MissingPrefab {}

/// Supplies the expanded documents of the prefab a GUID names.
pub trait PrefabSource {
    fn prefab(&self, guid: Guid, stack: &mut Vec<Guid>) -> Result<Arc<Vec<Document>>>;
}

fn is_transform(class_id: i32) -> bool {
    class_id == TRANSFORM || class_id == RECT_TRANSFORM
}

fn file_id(value: Option<&Value>) -> i64 {
    value
        .and_then(|v| v.get("fileID"))
        .and_then(Value::as_i64)
        .unwrap_or(0)
}

fn guid_of(value: Option<&Value>) -> Guid {
    value
        .and_then(|v| v.get("guid"))
        .and_then(Value::as_guid)
        .unwrap_or_default()
}

fn instance_source(body: &Value) -> Guid {
    guid_of(body.get("m_SourcePrefab"))
}

fn instance_modification(body: &Value) -> &Value {
    body.get("m_Modification").unwrap_or(&Value::Null)
}

/// Collect the prefab input declarations using the same decoder as flattening, without
/// resolving referenced prefabs or importing models. The destination stays empty.
pub fn read_prefab_inputs(docs: &[Document]) {
    for instance in docs
        .iter()
        .filter(|d| d.class_id == PREFAB_INSTANCE && !d.stripped)
    {
        let _ = instance_source(&instance.body);
        apply_instance(
            &mut Vec::new(),
            instance_modification(&instance.body),
            &|id| id,
            None,
        );
        // The fields a modification sets, which apply_instance reads only for present targets.
        let mut scratch = Value::Map(Map::default());
        for m in modifications(&instance.body) {
            apply_modification(&mut scratch, m);
        }
    }
}

fn object_ref(file_id: i64) -> Value {
    Value::Map(Map::from(vec![(
        "fileID".into(),
        Value::Scalar(file_id.to_string()),
    )]))
}

/// Picks the flattened file ID for `source_id` inside `instance_id`: `(instance_id ^ source_id) &
/// ID_MASK` when nonzero and unused, otherwise a deterministic SplitMix64 fallback so expanded
/// prefab objects never collide with scene-owned documents, stripped stand-ins, or other instances.
pub(crate) fn alloc_instance_id(instance_id: i64, source_id: i64, used: &mut HashSet<i64>) -> i64 {
    let preferred = (instance_id ^ source_id) & ID_MASK;
    if preferred != 0 && used.insert(preferred) {
        return preferred;
    }
    let mut state = (instance_id as u64).wrapping_mul(SPLITMIX64_GAMMA)
        ^ (source_id as u64).wrapping_mul(SPLITMIX64_MUL1);
    loop {
        state = state.wrapping_add(SPLITMIX64_GAMMA);
        let mut z = state;
        z = (z ^ (z >> 30)).wrapping_mul(SPLITMIX64_MUL1);
        z = (z ^ (z >> 27)).wrapping_mul(SPLITMIX64_MUL2);
        z ^= z >> 31;
        let candidate = (z as i64) & ID_MASK;
        if candidate != 0 && used.insert(candidate) {
            return candidate;
        }
    }
}

/// Whether a document of a source prefab is an instantiated scene-hierarchy object (`GameObject`
/// or `Component`, which owns an `m_GameObject` reference) rather than a persistent sub-asset
/// (`Mesh`, `Material`, `AnimationClip`, `Avatar`, embedded `ScriptableObject`, etc.). Unity
/// instantiates only `GameObject`s and `Component`s into each `PrefabInstance`; sub-assets stay
/// owned by the source asset and are referenced by `(fileID, guid, type: 3)`.
fn is_instance_object(d: &Document) -> bool {
    d.class_id == 1 || (d.class_id != PREFAB_INSTANCE && file_id(d.body.get("m_GameObject")) != 0)
}

/// Rewrites references local to the source prefab (no guid, or the source's own guid) to the
/// ids its objects get in the instance. A local reference to a sub-asset of the source
/// (`subasset_ids`) becomes an external reference to the source asset (`guid`, `type: 3`) so
/// every instance shares the persistent sub-asset instead of cloning it into the scene; a
/// reference that already carries the source's guid to an object outside `id_map` stays as it is
/// (a ScriptedImporter's meshes and materials). A dangling local reference (no guid, target
/// absent from both `id_map` and `subasset_ids`) clears to 0 so it cannot alias an unrelated
/// document in the outer file.
fn remap_refs(
    value: &mut Value,
    source: Guid,
    source_guid_str: &str,
    id_map: &HashMap<i64, i64>,
    subasset_ids: &HashSet<i64>,
) {
    match value {
        Value::Map(m) => {
            if m.len() <= 3
                && let Some(file) = m.get("fileID").and_then(Value::as_i64)
                && file != 0
            {
                let guid = m.get("guid").and_then(Value::as_guid).unwrap_or_default();
                if let Some(&mapped) = id_map.get(&file)
                    && (guid.is_zero() || guid == source)
                {
                    m.insert("fileID", Value::Scalar(mapped.to_string()));
                    if m.len() > 1 {
                        m.remove("guid");
                        m.remove("type");
                    }
                    return;
                }
                if guid.is_zero() {
                    if subasset_ids.contains(&file) {
                        m.insert("guid", Value::Scalar(source_guid_str.to_string()));
                        m.insert("type", Value::Scalar("3".into()));
                    } else {
                        m.insert("fileID", Value::Scalar("0".into()));
                    }
                    return;
                }
            }
            for (_, v) in m.0.iter_mut() {
                remap_refs(v, source, source_guid_str, id_map, subasset_ids);
            }
        }
        Value::Seq(items) => {
            for v in items.iter_mut() {
                remap_refs(v, source, source_guid_str, id_map, subasset_ids);
            }
        }
        _ => {}
    }
}

/// Expands every prefab instance of a file's documents.
pub fn flatten(
    docs: &[Document],
    prefabs: &dyn PrefabSource,
    stack: &mut Vec<Guid>,
) -> Result<Vec<Document>> {
    flatten_owned(docs.to_vec(), prefabs, stack)
}

/// Expands every prefab instance of a file's documents, taking ownership of `docs` so non-stripped
/// scene documents are moved rather than cloned during expansion.
pub fn flatten_owned(
    docs: Vec<Document>,
    prefabs: &dyn PrefabSource,
    stack: &mut Vec<Guid>,
) -> Result<Vec<Document>> {
    let mut out: Vec<Document> = Vec::with_capacity(docs.len());
    let mut stripped_docs: Vec<Document> = Vec::new();

    // Ids the file gave instance objects it references (legacy files keep explicit ones),
    // grouped by PrefabInstance id so instances without stripped entries avoid hashing per ref.
    let mut stripped: HashMap<i64, HashMap<i64, i64>> = HashMap::new();
    let mut stripped_go_instance: HashMap<i64, i64> = HashMap::new();
    let mut has_prefab_instance = false;
    for d in docs {
        if d.stripped {
            let instance = file_id(d.body.get("m_PrefabInstance"));
            let source = file_id(d.body.get("m_CorrespondingSourceObject"));
            if instance != 0 && source != 0 {
                stripped
                    .entry(instance)
                    .or_default()
                    .insert(source, d.file_id);
                if d.class_id == 1 {
                    stripped_go_instance.insert(d.file_id, instance);
                }
            }
            stripped_docs.push(d);
        } else {
            if d.class_id == PREFAB_INSTANCE {
                has_prefab_instance = true;
            }
            out.push(d);
        }
    }

    if !has_prefab_instance {
        link_children(&mut out);
        return Ok(out);
    }

    let initial_len = out.len();
    // Legacy prefabs and scenes (predating `m_AddedComponents`) store components added to a
    // `PrefabInstance` as standalone component documents whose `m_GameObject` targets a stripped
    // `GameObject` of the instance. Index them once per `PrefabInstance` and stripped `GameObject`
    // so only affected instances pay lookup work in `apply_instance` (matches the Unity 6000.0.71f1
    // Editor).
    let mut legacy_added_by_instance: HashMap<i64, HashMap<i64, Vec<i64>>> = HashMap::new();
    if !stripped_go_instance.is_empty() {
        for d in &out[..initial_len] {
            if d.class_id == 1 || d.class_id == PREFAB_INSTANCE || is_transform(d.class_id) {
                continue;
            }
            let owner = file_id(d.body.get("m_GameObject"));
            if let Some(&instance) = stripped_go_instance.get(&owner) {
                legacy_added_by_instance
                    .entry(instance)
                    .or_default()
                    .entry(owner)
                    .or_default()
                    .push(d.file_id);
            }
        }
    }
    let mut used_ids: HashSet<i64> = HashSet::with_capacity(out.len() + stripped_docs.len());
    for d in &out {
        used_ids.insert(d.file_id);
    }
    for d in &stripped_docs {
        used_ids.insert(d.file_id);
    }
    // Built at the first instance whose source does not load.
    let mut index: Option<PlaceholderIndex<'_>> = None;
    let mut id_map: HashMap<i64, i64> = HashMap::new();
    let mut subasset_ids: HashSet<i64> = HashSet::new();
    for idx in 0..initial_len {
        if out[idx].class_id != PREFAB_INSTANCE {
            continue;
        }
        let p = out[idx].file_id;
        let source_guid = instance_source(&out[idx].body);
        if source_guid.is_zero() {
            continue;
        }
        if stack.contains(&source_guid) {
            bail!("prefab {source_guid} contains an instance of itself");
        }
        let source = match prefabs.prefab(source_guid, stack) {
            Ok(source) => source,
            Err(error) => {
                if error.chain().any(|e| e.is::<crate::NeedsMainThread>()) {
                    return Err(error);
                }
                let missing = error.downcast_ref::<MissingPrefab>().is_some();
                let index = index.get_or_insert_with(|| {
                    PlaceholderIndex::new(&out[..initial_len], &stripped_docs)
                });
                let name = if missing {
                    tracing::warn!("prefab instance {p}: {error:#}");
                    missing_instance_name(&out[idx].body, source_guid)
                } else {
                    // Not the Editor's missing prefab: the source exists, Unbound could not load it.
                    tracing::error!(
                        "prefab instance {p}: {error:#}; its objects are placeholders (unsupported content)"
                    );
                    first_target(&out[idx].body, |path| path == "m_Name")
                        .and_then(|m| m.get("value"))
                        .and_then(Value::as_str)
                        .map(String::from)
                        .unwrap_or_else(|| format!("Unloaded Prefab with guid: {source_guid}"))
                };
                let placeholders =
                    missing_prefab_placeholder(&out[idx], index, source_guid, &name, &mut used_ids);
                if missing
                    && let Some(map) = index
                        .instances
                        .get(&p)
                        .and_then(|&i| out[i].body.as_map_mut())
                {
                    map.insert(MISSING_PREFAB_NAME, Value::Scalar(name));
                    map.insert(MISSING_PREFAB_ROOT, object_ref(placeholders[0].file_id));
                }
                out.extend(placeholders);
                continue;
            }
        };
        let instance_stripped = stripped.get(&p);
        id_map.clear();
        subasset_ids.clear();
        id_map.reserve(source.len());
        for d in source.iter().filter(|d| d.class_id != PREFAB_INSTANCE) {
            if !is_instance_object(d) {
                subasset_ids.insert(d.file_id);
                continue;
            }
            let s = d.file_id;
            id_map.entry(s).or_insert_with(|| {
                instance_stripped
                    .and_then(|m| m.get(&s).copied())
                    .filter(|&sid| sid != 0)
                    .unwrap_or_else(|| alloc_instance_id(p, s, &mut used_ids))
            });
        }
        let map_id = |s: i64| id_map.get(&s).copied().unwrap_or(0);
        let source_guid_str = source_guid.to_string();
        let instance_str = p.to_string();
        let mut objects: Vec<Document> = Vec::with_capacity(id_map.len());
        for d in source.iter().filter(|d| is_instance_object(d)) {
            let mut d = d.clone();
            let source_id = d.file_id;
            d.file_id = map_id(source_id);
            remap_refs(
                &mut d.body,
                source_guid,
                &source_guid_str,
                &id_map,
                &subasset_ids,
            );
            link_to_source(&mut d.body, source_id, &source_guid_str, &instance_str);
            objects.push(d);
        }
        apply_instance(
            &mut objects,
            instance_modification(&out[idx].body),
            &map_id,
            legacy_added_by_instance.get(&p),
        );
        out.extend(objects);
    }

    link_children(&mut out);
    Ok(out)
}

/// Whether the prefab these expanded documents make has, as its root, an instance of a missing
/// prefab (a variant whose parent is missing): the Unity 6000.0 Editor fails such a prefab's
/// import, so it has no objects and its own instances are missing too
/// (tests/projects/missingprefab).
pub fn root_is_missing_prefab(docs: &[Document]) -> bool {
    docs.iter().any(|d| {
        d.class_id == PREFAB_INSTANCE
            && d.body.get(MISSING_PREFAB_NAME).is_some()
            && file_id(instance_modification(&d.body).get("m_TransformParent")) == 0
    })
}

/// Records where an instance's object comes from: the source prefab's object and the instance.
fn link_to_source(body: &mut Value, source_id: i64, source_guid: &str, instance_id: &str) {
    let Some(map) = body.as_map_mut() else { return };
    map.insert(
        "m_CorrespondingSourceObject",
        Value::Map(Map::from(vec![
            ("fileID".into(), Value::Scalar(source_id.to_string())),
            ("guid".into(), Value::Scalar(source_guid.to_string())),
            ("type".into(), Value::Scalar("3".into())),
        ])),
    );
    map.insert(
        "m_PrefabInstance",
        Value::Map(Map::from(vec![(
            "fileID".into(),
            Value::Scalar(instance_id.to_string()),
        )])),
    );
}

/// The prefix of the name of the placeholder for a stripped object of a missing prefab's instance.
const PLACEHOLDER_NAME: &str = "Placeholder for referenced";
/// Mixed into an instance's file id for the ids of the objects its placeholders add.
const PLACEHOLDER_ID_SALT: i64 = 0x4d50_0000_0000_0000;
/// The Unbound-only field a missing instance's PrefabInstance document gets: the name its root
/// shows (read by the managed scene load, which logs the Editor's error for it).
pub const MISSING_PREFAB_NAME: &str = "m_UnboundMissingPrefabName";
/// The Unbound-only field naming a missing instance's root GameObject (beside
/// [`MISSING_PREFAB_NAME`]): the scene load names a missing prefab after its first instance in
/// hierarchy order.
pub const MISSING_PREFAB_ROOT: &str = "m_UnboundMissingPrefabRoot";
/// The Unbound-only field on a flattened GameObject recording each `PrefabInstance` layer's
/// `m_AddedComponents` (a sequence of per-layer sequences, innermost first; each entry is either
/// `{component: {fileID: ...}, insertIndex: ...}` for a live added component or
/// `{removed: 1, classId, typeName, m_Script}` for an inner added component pruned by an outer
/// `m_RemovedComponents`): the managed loader uses it to resolve conflicting unique /
/// `[DisallowMultipleComponent]` components added over a prefab (Unity 6000.0.71f1,
/// tests/projects/prefabdupcomp).
pub const ADDED_COMPONENT_LAYERS: &str = "m_UnboundAddedComponentLayers";
/// The Unbound-only field on a flattened `MonoBehaviour` recording the `PrefabInstance` override
/// layer and modification order (`(layer << 32) | pos`) for each modified `propertyPath`, so the
/// managed reader applies `[FormerlySerializedAs]` overrides only when they come from a newer
/// prefab layer than the current field name (matching Unity 6000.0.71f1, where current-name
/// overrides take precedence over former-name overrides within the same `PrefabInstance`).
pub const MODIFICATION_LAYERS: &str = "m_UnboundModificationLayers";
const MODIFICATION_LAYER_COUNTER: &str = "layer";
const MODIFICATION_LAYER_FIELDS: &str = "fields";
/// Property paths whose first modification names the instance's root Transform.
const ROOT_TRANSFORM_PROPERTIES: [&str; 3] = [
    "m_LocalPosition",
    "m_LocalRotation",
    "m_LocalEulerAnglesHint",
];

fn modifications(instance: &Value) -> &[Value] {
    instance_modification(instance)
        .get("m_Modifications")
        .and_then(Value::as_seq)
        .unwrap_or_default()
}

/// The source object the first modification of a property matching `matches` targets.
fn first_target(instance: &Value, matches: impl Fn(&str) -> bool) -> Option<&Value> {
    modifications(instance).iter().find(|m| {
        m.get("propertyPath")
            .and_then(Value::as_str)
            .is_some_and(&matches)
    })
}

/// The name a missing prefab's instance root shows: the instance's first `m_Name` modification
/// with the missing GUID, as the Unity 6000.0 Editor names it (tests/projects/missingprefab).
fn missing_instance_name(instance: &Value, source: Guid) -> String {
    let name = first_target(instance, |p| p == "m_Name")
        .and_then(|m| m.get("value"))
        .and_then(Value::as_str)
        .unwrap_or_default();
    if name.is_empty() {
        format!("Missing Prefab with guid: {source}")
    } else {
        format!("{name} (Missing Prefab with guid: {source})")
    }
}

fn source_file_id(doc: &Document) -> i64 {
    file_id(doc.body.get("m_CorrespondingSourceObject"))
}

/// A file's documents as the placeholders of its instances look them up.
struct PlaceholderIndex<'a> {
    /// Stripped documents by their PrefabInstance, in class id then file id order.
    stripped: HashMap<i64, Vec<&'a Document>>,
    /// Transforms of the file's own objects by their parent, in file order.
    children: HashMap<i64, Vec<i64>>,
    /// The GameObject of each of the file's own components.
    owners: HashMap<i64, i64>,
    /// The position of each PrefabInstance document among the file's own documents.
    instances: HashMap<i64, usize>,
}

impl<'a> PlaceholderIndex<'a> {
    fn new(live_docs: &[Document], stripped_docs: &'a [Document]) -> Self {
        let mut index = Self {
            stripped: HashMap::new(),
            children: HashMap::new(),
            owners: HashMap::new(),
            instances: HashMap::new(),
        };
        for d in stripped_docs {
            let instance = file_id(d.body.get("m_PrefabInstance"));
            index.stripped.entry(instance).or_default().push(d);
        }
        for (i, d) in live_docs.iter().enumerate() {
            if d.class_id == PREFAB_INSTANCE {
                index.instances.insert(d.file_id, i);
            }
            if is_transform(d.class_id) {
                let father = file_id(d.body.get("m_Father"));
                index.children.entry(father).or_default().push(d.file_id);
            }
            let owner = file_id(d.body.get("m_GameObject"));
            if owner != 0 {
                index.owners.insert(d.file_id, owner);
            }
        }
        for list in index.stripped.values_mut() {
            list.sort_by_key(|d| (d.class_id, d.file_id));
        }
        index
    }
}

/// The objects standing for an instance whose prefab is missing, as the Unity 6000.0 Editor makes
/// them (tests/projects/missingprefab): a root GameObject named `name` (see [`missing_instance_name`])
/// under the instance's parent, whose Transform takes the instance's modifications of the root
/// Transform, and for every other stripped object of the instance (what the file references),
/// in class id then file id order, a child of the root named "Placeholder for referenced
/// <class> in Prefab instance (<n>)", n counting the root's children: a stripped GameObject gets a
/// Transform, a stripped Transform a GameObject, a stripped component a GameObject and a
/// Transform. The root is the stripped GameObject the instance's first `m_Name` modification
/// targets, its Transform the stripped Transform the first position, rotation or Euler hint
/// modification targets; without both modifications the root is new and unmodified. Objects the
/// instance adds keep their parents and owners among these (added children of the root come first).
fn missing_prefab_placeholder(
    instance: &Document,
    index: &PlaceholderIndex,
    source: Guid,
    name: &str,
    used: &mut HashSet<i64>,
) -> Vec<Document> {
    let p = instance.file_id;
    let body = &instance.body;
    let modification = instance_modification(body);
    let root_go_source =
        first_target(body, |path| path == "m_Name").map(|m| file_id(m.get("target")));
    let root_t_source = first_target(body, |path| {
        ROOT_TRANSFORM_PROPERTIES
            .iter()
            .any(|prefix| path.starts_with(prefix))
    })
    .map(|m| file_id(m.get("target")));
    let known = root_go_source.is_some_and(|s| s != 0) && root_t_source.is_some_and(|s| s != 0);
    let stripped: &[&Document] = index.stripped.get(&p).map_or(&[], Vec::as_slice);
    let find = |source: Option<i64>, class: &dyn Fn(i32) -> bool| {
        source
            .filter(|_| known)
            .and_then(|s| {
                stripped
                    .iter()
                    .find(|d| class(d.class_id) && source_file_id(d) == s)
            })
            .copied()
    };
    let root_go = find(root_go_source, &|c| c == 1);
    let root_t = find(root_t_source, &is_transform);
    let mut next_id: i64 = 0;
    let mut new_id = || loop {
        next_id = next_id.wrapping_add(1);
        let candidate = (p ^ PLACEHOLDER_ID_SALT.wrapping_add(next_id)) & ID_MASK;
        if candidate != 0 && used.insert(candidate) {
            return candidate;
        }
    };
    let go_id = root_go.map_or_else(&mut new_id, |d| d.file_id);
    let transform_id = root_t.map_or_else(&mut new_id, |d| d.file_id);
    let parse = |yaml: String| unbound_yaml::parse_value(&yaml).unwrap_or_default();
    let link = |doc: Option<&Document>| match doc {
        Some(d) => format!(
            "m_CorrespondingSourceObject: {{fileID: {}, guid: {source}, type: 3}}\nm_PrefabInstance: {{fileID: {p}}}\n",
            source_file_id(d)
        ),
        None => format!("m_PrefabInstance: {{fileID: {p}}}\n"),
    };
    let game_object = |id: i64, name: &str, transform: i64, from: Option<&Document>| Document {
        class_id: 1,
        file_id: id,
        stripped: false,
        type_name: "GameObject".into(),
        body: parse(format!(
            "{}m_Component:\n- component: {{fileID: {transform}}}\nm_Name: '{}'\nm_IsActive: 1\n",
            link(from),
            name.replace('\'', "''")
        )),
    };
    let transform = |id: i64, go: i64, parent: i64, from: Option<&Document>| Document {
        class_id: from.map_or(TRANSFORM, |d| d.class_id),
        file_id: id,
        stripped: false,
        type_name: from.map_or("Transform".into(), |d| d.type_name.clone()),
        body: parse(format!(
            "{}m_GameObject: {{fileID: {go}}}\nm_LocalRotation: {{x: 0, y: 0, z: 0, w: 1}}\nm_LocalPosition: {{x: 0, y: 0, z: 0}}\nm_LocalScale: {{x: 1, y: 1, z: 1}}\nm_Children: []\nm_Father: {{fileID: {parent}}}\n",
            link(from)
        )),
    };

    let mut root = transform(
        transform_id,
        go_id,
        file_id(modification.get("m_TransformParent")),
        root_t,
    );
    if known {
        let target = root_t_source.unwrap_or_default();
        for m in modifications(body)
            .iter()
            .filter(|m| file_id(m.get("target")) == target)
        {
            apply_modification(&mut root.body, m);
        }
    }
    let mut out = vec![game_object(go_id, name, transform_id, root_go), root];
    // The instance's added children of the root, then the placeholders.
    let mut children: Vec<i64> = index
        .children
        .get(&transform_id)
        .cloned()
        .unwrap_or_default();
    for &d in stripped {
        if root_go.is_some_and(|r| r.file_id == d.file_id)
            || root_t.is_some_and(|r| r.file_id == d.file_id)
        {
            continue;
        }
        let n = children.len() + 1;
        let class = if d.class_id == 1 {
            "GameObject"
        } else {
            d.type_name.as_str()
        };
        let label = format!("{PLACEHOLDER_NAME} {class} in Prefab instance ({n})");
        let (go, t) = match d.class_id {
            1 => (d.file_id, new_id()),
            c if is_transform(c) => (new_id(), d.file_id),
            _ => (new_id(), new_id()),
        };
        let go_idx = out.len();
        out.push(game_object(go, &label, t, (d.class_id == 1).then_some(d)));
        out.push(transform(
            t,
            go,
            transform_id,
            is_transform(d.class_id).then_some(d),
        ));
        if d.class_id != 1 && !is_transform(d.class_id) {
            let mut component = d.clone();
            component.stripped = false;
            if let Some(map) = component.body.as_map_mut() {
                map.insert("m_GameObject", object_ref(go));
            }
            insert_ref(
                &mut out[go_idx].body,
                "m_Component",
                Some("component"),
                d.file_id,
                -1,
            );
            out.push(component);
        }
        children.push(t);
    }
    if let Some(map) = out[1].body.as_map_mut() {
        map.insert(
            "m_Children",
            Value::Seq(children.into_iter().map(object_ref).collect()),
        );
    }
    // Components the instance adds, on the objects they name as their GameObject.
    let added_components = modification
        .get("m_AddedComponents")
        .and_then(Value::as_seq)
        .unwrap_or_default();
    if !added_components.is_empty() {
        let mut go_index: HashMap<i64, usize> = HashMap::new();
        for (i, o) in out.iter().enumerate() {
            if o.class_id == 1 {
                go_index.entry(o.file_id).or_insert(i);
            }
        }
        let mut added_by_go: HashMap<usize, Vec<(i64, i64)>> = HashMap::new();
        for added in added_components {
            let id = file_id(added.get("addedObject"));
            let Some(&owner) = index.owners.get(&id) else {
                continue;
            };
            if let Some(&go_idx) = go_index.get(&owner) {
                added_by_go.entry(go_idx).or_default().push((id, -1));
            }
        }
        for (go_idx, entries) in added_by_go {
            insert_refs_batch(
                &mut out[go_idx].body,
                "m_Component",
                Some("component"),
                entries.iter().copied(),
            );
        }
    }
    out
}

/// Sets the property one `m_Modifications` entry names on an object's body.
fn apply_modification(body: &mut Value, m: &Value) -> bool {
    let Some(property) = m.get("propertyPath").and_then(Value::as_str) else {
        return false;
    };
    let reference = m.get("objectReference").unwrap_or(&Value::Null);
    let reference_set = reference.as_ref().is_some_and(|r| r.file_id != 0);
    let use_reference = reference_set
        || path::get(body, property)
            .and_then(Value::as_map)
            .is_some_and(|m| m.get("fileID").is_some());
    let value = if use_reference {
        reference.clone()
    } else {
        match m.get("value") {
            Some(Value::Scalar(s)) => Value::Scalar(s.clone()),
            _ => Value::Scalar(String::new()),
        }
    };
    path::set_applied(body, property, value)
}

/// Mirrors an `Array.size` modification onto an existing `m_UnboundModificationLayers.fields`
/// sequence so shrinking an array truncates stale element stamps beyond the new length.
fn resize_modification_layer(body: &mut Value, property: &str, m: &Value) {
    let Some(array_path) = property.strip_suffix(".Array.size") else {
        return;
    };
    let Some(size_val) = m.get("value").cloned() else {
        return;
    };
    let Some(fields) = body
        .as_map_mut()
        .and_then(|map| map.get_mut(MODIFICATION_LAYERS))
        .and_then(Value::as_map_mut)
        .and_then(|layers| layers.get_mut(MODIFICATION_LAYER_FIELDS))
    else {
        return;
    };
    if path::get(fields, array_path).is_some_and(|v| v.as_seq().is_some()) {
        path::set(fields, property, size_val);
    }
}

/// Records the prefab override layer and order stamp for `property` on a flattened `MonoBehaviour`.
fn record_modification_layer(body: &mut Value, property: &str, layer: u64, pos: usize) {
    let Some(map) = body.as_map_mut() else {
        return;
    };
    if map.get(MODIFICATION_LAYERS).is_none() {
        map.insert(MODIFICATION_LAYERS, Value::Map(Map::default()));
    }
    let Some(Value::Map(layers)) = map.get_mut(MODIFICATION_LAYERS) else {
        return;
    };
    if layers.get(MODIFICATION_LAYER_FIELDS).is_none() {
        layers.insert(MODIFICATION_LAYER_FIELDS, Value::Map(Map::default()));
    }
    let Some(fields) = layers.get_mut(MODIFICATION_LAYER_FIELDS) else {
        return;
    };
    let stamp = (layer << 32) | (pos as u64 & 0xffff_ffff);
    path::set_creating_seqs(fields, property, Value::Scalar(stamp.to_string()));
}

/// Advances and returns the per-object prefab override layer counter stored in
/// [`MODIFICATION_LAYERS`] once per `apply_instance` pass.
fn advance_modification_layer(body: &mut Value) -> u64 {
    let Some(map) = body.as_map_mut() else {
        return 1;
    };
    if map.get(MODIFICATION_LAYERS).is_none() {
        map.insert(MODIFICATION_LAYERS, Value::Map(Map::default()));
    }
    let Some(Value::Map(layers)) = map.get_mut(MODIFICATION_LAYERS) else {
        return 1;
    };
    let next = layers
        .get(MODIFICATION_LAYER_COUNTER)
        .and_then(Value::as_i64)
        .and_then(|v| u64::try_from(v).ok())
        .unwrap_or(0)
        + 1;
    layers.insert(MODIFICATION_LAYER_COUNTER, Value::Scalar(next.to_string()));
    next
}

fn build_file_id_index(objects: &[Document]) -> HashMap<i64, usize> {
    let mut index = HashMap::with_capacity(objects.len());
    for (i, d) in objects.iter().enumerate() {
        index.insert(d.file_id, i);
    }
    index
}

/// Indexed view of an instance's objects for O(N) subtree collection across `m_RemovedGameObjects`.
struct SubtreeIndex {
    /// Indices into `objects` grouped by `m_GameObject.fileID`.
    by_owner: HashMap<i64, Vec<usize>>,
    /// First document's `m_GameObject.fileID` for each document `file_id`.
    owner_by_id: HashMap<i64, i64>,
}

impl SubtreeIndex {
    fn new(objects: &[Document]) -> Self {
        let mut by_owner: HashMap<i64, Vec<usize>> = HashMap::new();
        let mut owner_by_id: HashMap<i64, i64> = HashMap::with_capacity(objects.len());
        for (i, d) in objects.iter().enumerate() {
            let owner = file_id(d.body.get("m_GameObject"));
            if owner != 0 {
                by_owner.entry(owner).or_default().push(i);
                owner_by_id.entry(d.file_id).or_insert(owner);
            }
        }
        Self {
            by_owner,
            owner_by_id,
        }
    }

    /// Collects a GameObject, its components, and every descendant's by the transform hierarchy.
    fn collect_subtree(
        &self,
        objects: &[Document],
        root_go: i64,
        visited_gos: &mut HashSet<i64>,
        into: &mut HashSet<i64>,
    ) {
        let mut stack = vec![root_go];
        while let Some(go) = stack.pop() {
            if !visited_gos.insert(go) {
                continue;
            }
            into.insert(go);
            let Some(component_indices) = self.by_owner.get(&go) else {
                continue;
            };
            for &idx in component_indices {
                let doc = &objects[idx];
                into.insert(doc.file_id);
                if is_transform(doc.class_id)
                    && let Some(children) = doc.body.get("m_Children").and_then(Value::as_seq)
                {
                    for child in children {
                        let child_transform = file_id(Some(child));
                        if let Some(&owner) = self.owner_by_id.get(&child_transform) {
                            stack.push(owner);
                        }
                    }
                }
            }
        }
    }
}

fn apply_instance<F: Fn(i64) -> i64>(
    objects: &mut Vec<Document>,
    modification: &Value,
    map_id: &F,
    legacy_added_by_go: Option<&HashMap<i64, Vec<i64>>>,
) {
    // Property modifications: deduplicate by (target, propertyPath) keeping the last entry, then
    // apply Array.size modifications outermost-first before element/property values, matching
    // Unity 6000.0.71f1 (`tests/projects/prefabarrayoverride`).
    let mods = modification
        .get("m_Modifications")
        .and_then(Value::as_seq)
        .unwrap_or_default();
    let mut index: Option<HashMap<i64, usize>> = None;
    if !mods.is_empty() {
        let mut last_by_key: HashMap<(i64, &str), usize> = HashMap::with_capacity(mods.len());
        let mut resolved: Vec<(i64, &str, &Value)> = Vec::with_capacity(mods.len());
        for m in mods {
            let target = map_id(file_id(m.get("target")));
            let Some(property) = m.get("propertyPath").and_then(Value::as_str) else {
                continue;
            };
            let pos = resolved.len();
            last_by_key.insert((target, property), pos);
            resolved.push((target, property, m));
        }
        if !resolved.is_empty() && !objects.is_empty() {
            let idx_map = index.get_or_insert_with(|| build_file_id_index(objects));
            let mut ref_decls: Vec<(i64, &Value)> = Vec::new();
            let mut sizes: Vec<(usize, i64, &str, &Value)> = Vec::new();
            let mut others: Vec<(usize, i64, &str, &Value)> = Vec::new();
            for (pos, (target, property, m)) in resolved.into_iter().enumerate() {
                if last_by_key.get(&(target, property)) != Some(&pos) {
                    continue;
                }
                if path::is_managed_reference_decl(property) {
                    ref_decls.push((target, m));
                } else if path::is_array_size(property) {
                    sizes.push((path::array_depth(property), target, property, m));
                } else {
                    others.push((pos, target, property, m));
                }
            }
            for (target, m) in ref_decls {
                if let Some(&i) = idx_map.get(&target) {
                    apply_modification(&mut objects[i].body, m);
                }
            }
            sizes.sort_by_key(|&(depth, _, _, _)| depth);
            for (_, target, property, m) in sizes {
                if let Some(&i) = idx_map.get(&target) {
                    apply_modification(&mut objects[i].body, m);
                    if objects[i].class_id == MONO_BEHAVIOUR {
                        resize_modification_layer(&mut objects[i].body, property, m);
                    }
                }
            }
            let mut object_layers: HashMap<usize, u64> = HashMap::new();
            for (pos, target, property, m) in others {
                if let Some(&i) = idx_map.get(&target) {
                    let applied = apply_modification(&mut objects[i].body, m);
                    if applied && objects[i].class_id == MONO_BEHAVIOUR {
                        let layer = *object_layers
                            .entry(i)
                            .or_insert_with(|| advance_modification_layer(&mut objects[i].body));
                        record_modification_layer(&mut objects[i].body, property, layer, pos);
                    }
                }
            }
        }
    }

    // Removed components and GameObjects.
    let mut removed: HashSet<i64> = HashSet::new();
    for r in modification
        .get("m_RemovedComponents")
        .and_then(Value::as_seq)
        .unwrap_or_default()
    {
        let id = map_id(file_id(Some(r)));
        if id != 0 {
            removed.insert(id);
        }
    }
    let removed_gos = modification
        .get("m_RemovedGameObjects")
        .and_then(Value::as_seq)
        .unwrap_or_default();
    if !removed_gos.is_empty() {
        if objects.is_empty() {
            for r in removed_gos {
                let id = map_id(file_id(Some(r)));
                if id != 0 {
                    removed.insert(id);
                }
            }
        } else {
            let subtree_index = SubtreeIndex::new(objects);
            let mut visited_gos: HashSet<i64> = HashSet::new();
            for r in removed_gos {
                let go = map_id(file_id(Some(r)));
                if go != 0 {
                    subtree_index.collect_subtree(objects, go, &mut visited_gos, &mut removed);
                }
            }
        }
    }
    if !removed.is_empty() && !objects.is_empty() {
        let any_added_layers = objects
            .iter()
            .any(|d| !removed.contains(&d.file_id) && d.body.get(ADDED_COMPONENT_LAYERS).is_some());
        let removed_meta: HashMap<i64, (i32, String, Option<Value>)> = if any_added_layers {
            objects
                .iter()
                .filter(|d| removed.contains(&d.file_id))
                .map(|d| {
                    (
                        d.file_id,
                        (
                            d.class_id,
                            d.type_name.clone(),
                            d.body.get("m_Script").cloned(),
                        ),
                    )
                })
                .collect()
        } else {
            HashMap::new()
        };
        let before_len = objects.len();
        objects.retain(|d| !removed.contains(&d.file_id));
        if objects.len() != before_len {
            index = None;
        }
        for d in objects.iter_mut() {
            prune_refs(&mut d.body, "m_Component", "component", &removed);
            prune_list(&mut d.body, "m_Children", &removed);
            if any_added_layers {
                prune_added_component_layers(&mut d.body, &removed, &removed_meta);
            }
        }
    }

    // The instance root goes under the transform the file names.
    let parent = file_id(modification.get("m_TransformParent"));
    if let Some(root) = objects
        .iter_mut()
        .find(|d| is_transform(d.class_id) && file_id(d.body.get("m_Father")) == 0)
        && let Some(map) = root.body.as_map_mut()
    {
        map.insert("m_Father", object_ref(parent));
    }

    // Objects the file adds inside the instance, at their recorded positions.
    let added_children: Vec<(i64, i64, i64)> = modification
        .get("m_AddedGameObjects")
        .and_then(Value::as_seq)
        .unwrap_or_default()
        .iter()
        .map(|a| {
            (
                map_id(file_id(a.get("targetCorrespondingSourceObject"))),
                file_id(a.get("addedObject")),
                a.get("insertIndex").and_then(Value::as_i64).unwrap_or(-1),
            )
        })
        .collect();
    let added_components: Vec<(i64, i64, i64)> = modification
        .get("m_AddedComponents")
        .and_then(Value::as_seq)
        .unwrap_or_default()
        .iter()
        .map(|a| {
            (
                map_id(file_id(a.get("targetCorrespondingSourceObject"))),
                file_id(a.get("addedObject")),
                a.get("insertIndex").and_then(Value::as_i64).unwrap_or(-1),
            )
        })
        .collect();
    let has_legacy_added = legacy_added_by_go.is_some_and(|m| !m.is_empty());
    if (!added_children.is_empty() || !added_components.is_empty() || has_legacy_added)
        && !objects.is_empty()
    {
        let idx_map = index.get_or_insert_with(|| build_file_id_index(objects));
        if !added_children.is_empty() {
            let mut children_by_target: HashMap<usize, Vec<(i64, i64)>> = HashMap::new();
            for (target, added, at) in added_children {
                if let Some(&i) = idx_map.get(&target) {
                    children_by_target.entry(i).or_default().push((added, at));
                }
            }
            for (i, entries) in children_by_target {
                insert_refs_batch(
                    &mut objects[i].body,
                    "m_Children",
                    None,
                    entries.iter().copied(),
                );
            }
        }
        if !added_components.is_empty() || has_legacy_added {
            let mut comps_by_target: HashMap<usize, Vec<(i64, i64)>> = HashMap::new();
            let mut added_by_target: HashMap<usize, (Vec<(i64, i64)>, HashSet<i64>)> =
                HashMap::new();
            for (target, added, at) in added_components {
                if let Some(&i) = idx_map.get(&target) {
                    comps_by_target.entry(i).or_default().push((added, at));
                    if added != 0 {
                        let (layer, seen) = added_by_target.entry(i).or_default();
                        if seen.insert(added) {
                            layer.push((added, at));
                        }
                    }
                }
            }
            if let Some(by_go) = legacy_added_by_go {
                for (&go_id, cids) in by_go {
                    let Some(&i) = idx_map.get(&go_id) else {
                        continue;
                    };
                    if objects[i].class_id != 1 {
                        continue;
                    }
                    for &cid in cids {
                        if cid == 0 {
                            continue;
                        }
                        let (layer, seen) = added_by_target.entry(i).or_default();
                        if seen.insert(cid) {
                            comps_by_target.entry(i).or_default().push((cid, -1));
                            layer.push((cid, -1));
                        }
                    }
                }
            }
            for (i, entries) in comps_by_target {
                insert_refs_batch(
                    &mut objects[i].body,
                    "m_Component",
                    Some("component"),
                    entries.iter().copied(),
                );
            }
            for (i, (layer, _)) in added_by_target {
                append_added_component_layer(&mut objects[i].body, &layer);
            }
        }
    }
}

fn prune_refs(body: &mut Value, list: &str, key: &str, removed: &HashSet<i64>) {
    if let Some(Value::Seq(items)) = body.as_map_mut().and_then(|m| m.get_mut(list)) {
        items.retain(|item| !removed.contains(&file_id(item.get(key))));
    }
}

fn prune_list(body: &mut Value, list: &str, removed: &HashSet<i64>) {
    if let Some(Value::Seq(items)) = body.as_map_mut().and_then(|m| m.get_mut(list)) {
        items.retain(|item| !removed.contains(&file_id(Some(item))));
    }
}

fn append_added_component_layer(body: &mut Value, layer: &[(i64, i64)]) {
    if layer.is_empty() {
        return;
    }
    let Some(map) = body.as_map_mut() else { return };
    if map.get(ADDED_COMPONENT_LAYERS).is_none() {
        map.insert(ADDED_COMPONENT_LAYERS, Value::Seq(Vec::new()));
    }
    if let Some(Value::Seq(layers)) = map.get_mut(ADDED_COMPONENT_LAYERS) {
        layers.push(Value::Seq(
            layer
                .iter()
                .map(|&(id, at)| {
                    Value::Map(Map::from(vec![
                        ("component".into(), object_ref(id)),
                        ("insertIndex".into(), Value::Scalar(at.to_string())),
                    ]))
                })
                .collect(),
        ));
    }
}

fn prune_added_component_layers(
    body: &mut Value,
    removed: &HashSet<i64>,
    removed_meta: &HashMap<i64, (i32, String, Option<Value>)>,
) {
    let Some(map) = body.as_map_mut() else { return };
    let empty = if let Some(Value::Seq(layers)) = map.get_mut(ADDED_COMPONENT_LAYERS) {
        for layer in layers.iter_mut() {
            if let Value::Seq(items) = layer {
                let mut i = 0;
                while i < items.len() {
                    let cid = file_id(items[i].get("component"));
                    if cid != 0 && removed.contains(&cid) {
                        if let Some((class_id, type_name, script)) = removed_meta.get(&cid) {
                            let mut fields = vec![
                                ("removed".into(), Value::Scalar("1".into())),
                                ("classId".into(), Value::Scalar(class_id.to_string())),
                                ("typeName".into(), Value::Scalar(type_name.clone())),
                            ];
                            if let Some(s) = script {
                                fields.push(("m_Script".into(), s.clone()));
                            }
                            items[i] = Value::Map(Map::from(fields));
                            i += 1;
                        } else {
                            items.remove(i);
                        }
                    } else {
                        i += 1;
                    }
                }
            }
        }
        layers.retain(|layer| !matches!(layer, Value::Seq(items) if items.is_empty()));
        layers.is_empty()
    } else {
        return;
    };
    if empty {
        map.remove(ADDED_COMPONENT_LAYERS);
    }
}

/// Threshold below which linear membership checks avoid allocating a `HashSet`.
const LINEAR_REF_DEDUP_THRESHOLD: usize = 16;

fn make_ref_entry(key: Option<&str>, id: i64) -> Value {
    match key {
        Some(k) => Value::Map(Map::from(vec![(k.to_string(), object_ref(id))])),
        None => object_ref(id),
    }
}

fn ref_item_id(item: &Value, key: Option<&str>) -> i64 {
    match key {
        Some(k) => file_id(item.get(k)),
        None => file_id(Some(item)),
    }
}

fn insert_ref(body: &mut Value, list: &str, key: Option<&str>, id: i64, at: i64) {
    insert_refs_batch(body, list, key, std::iter::once((id, at)));
}

fn insert_refs_batch<I>(body: &mut Value, list: &str, key: Option<&str>, entries: I)
where
    I: ExactSizeIterator<Item = (i64, i64)>,
{
    let entry_count = entries.len();
    if entry_count == 0 {
        return;
    }
    let Some(map) = body.as_map_mut() else { return };
    if map.get(list).is_none() {
        map.insert(list, Value::Seq(Vec::new()));
    }
    let Some(Value::Seq(items)) = map.get_mut(list) else {
        return;
    };
    if items.len() + entry_count <= LINEAR_REF_DEDUP_THRESHOLD {
        for (id, at) in entries {
            if items.iter().any(|item| ref_item_id(item, key) == id) {
                continue;
            }
            let entry = make_ref_entry(key, id);
            if at >= 0 && (at as usize) <= items.len() {
                items.insert(at as usize, entry);
            } else {
                items.push(entry);
            }
        }
        return;
    }
    let mut existing: HashSet<i64> = HashSet::with_capacity(items.len() + entry_count);
    for item in items.iter() {
        existing.insert(ref_item_id(item, key));
    }
    for (id, at) in entries {
        if !existing.insert(id) {
            continue;
        }
        let entry = make_ref_entry(key, id);
        if at >= 0 && (at as usize) <= items.len() {
            items.insert(at as usize, entry);
        } else {
            items.push(entry);
        }
    }
}

/// Every transform with a parent is listed in that parent's `m_Children`, once.
fn link_children(docs: &mut [Document]) {
    let mut index: HashMap<i64, usize> = HashMap::with_capacity(docs.len());
    for (i, d) in docs.iter().enumerate() {
        index.insert(d.file_id, i);
    }
    let mut pending: HashMap<usize, Vec<i64>> = HashMap::new();
    let mut fathers: HashMap<i64, i64> = HashMap::new();
    for d in docs.iter() {
        if !is_transform(d.class_id) {
            continue;
        }
        let father = file_id(d.body.get("m_Father"));
        fathers.insert(d.file_id, father);
        if let Some(&parent) = index.get(&father) {
            pending.entry(parent).or_default().push(d.file_id);
        }
    }
    for (parent, children) in pending {
        insert_refs_batch(
            &mut docs[parent].body,
            "m_Children",
            None,
            children.iter().map(|&id| (id, -1)),
        );
    }
    // Drop children entries that point at objects no longer present or parented elsewhere.
    for d in docs.iter_mut().filter(|d| is_transform(d.class_id)) {
        let me = d.file_id;
        if let Some(Value::Seq(items)) = d.body.as_map_mut().and_then(|m| m.get_mut("m_Children")) {
            items.retain(|item| fathers.get(&file_id(Some(item))) == Some(&me));
        }
    }
}

#[cfg(test)]
mod field_tests {
    use super::*;

    #[test]
    fn prefab_declarations_read_reference_parts_without_a_source_or_destination() {
        let mut body = unbound_yaml::parse_value(
            "m_SourcePrefab: {fileID: 100100000, guid: 11111111111111111111111111111111, type: 3}\nm_Modification:\n  m_Modifications:\n  - target: {fileID: 4}\n    propertyPath: m_LocalPosition.x\n    value: 3\n    objectReference: {fileID: 0}\n  - target: {fileID: 4}\n    propertyPath: m_Reference\n    value: unused\n    objectReference: {fileID: 5, guid: 22222222222222222222222222222222, type: 3, extra: 0}\n  m_AddedComponents:\n  - targetCorrespondingSourceObject: {fileID: 1}\n    addedObject: {fileID: 9}\n    insertIndex: 2\n",
        ).unwrap();
        let reads = unbound_yaml::reads::FieldReads::default();
        reads.track(&mut body);
        read_prefab_inputs(&[Document {
            class_id: PREFAB_INSTANCE,
            file_id: 10,
            stripped: false,
            type_name: "PrefabInstance".into(),
            body: body.clone(),
        }]);
        let paths = reads.paths();
        for field in [
            "value",
            "objectReference.fileID",
            "objectReference.guid",
            "objectReference.type",
        ] {
            assert!(
                paths.contains(&format!("m_Modification.m_Modifications[].{field}")),
                "{paths:?}"
            );
        }
        assert!(paths.contains("m_Modification.m_AddedComponents[].insertIndex"));
        assert!(!paths.contains("m_Modification.m_Modifications[].objectReference.extra"));

        let mut objects = vec![Document {
            class_id: TRANSFORM,
            file_id: 4,
            stripped: false,
            type_name: "Transform".into(),
            body: unbound_yaml::parse_value("m_LocalPosition: {x: 0}\n").unwrap(),
        }];
        apply_instance(&mut objects, instance_modification(&body), &|id| id, None);
        assert_eq!(
            objects[0]
                .body
                .get("m_LocalPosition")
                .unwrap()
                .get("x")
                .unwrap()
                .as_i64(),
            Some(3)
        );
        let reference = objects[0].body.get("m_Reference").unwrap();
        let decoded = reference.as_ref().unwrap();
        assert_eq!(decoded.file_id, 5);
        assert_eq!(
            decoded.guid,
            Guid::parse("22222222222222222222222222222222").unwrap()
        );
        assert_eq!(decoded.kind, 3);
        assert_eq!(reference.get("extra").unwrap().as_i64(), Some(0));
    }

    #[test]
    fn missing_targets_and_malformed_reference_ids_keep_their_existing_result() {
        let modification = unbound_yaml::parse_value("m_Modifications:\n- target: {fileID: 99}\n  propertyPath: missing\n  value: 7\n  objectReference: {fileID: 5}\n- target: {fileID: 4}\n  propertyPath: number\n  value: 6\n  objectReference: {fileID: invalid, guid: invalid, type: invalid}\n").unwrap();
        let mut objects = vec![Document {
            class_id: TRANSFORM,
            file_id: 4,
            stripped: false,
            type_name: "Transform".into(),
            body: unbound_yaml::parse_value("number: 1\n").unwrap(),
        }];
        apply_instance(&mut objects, &modification, &|id| id, None);
        assert_eq!(objects.len(), 1);
        assert_eq!(objects[0].body.get("number").unwrap().as_i64(), Some(6));
        assert!(objects[0].body.get("missing").is_none());
    }
}
