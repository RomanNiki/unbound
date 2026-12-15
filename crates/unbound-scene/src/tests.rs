use super::*;
use std::{collections::HashSet, sync::Arc};
use unbound_yaml::{Value, parse_documents};

struct Fixture(HashMap<Guid, Vec<Document>>);

impl PrefabSource for Fixture {
    fn prefab(&self, guid: Guid, stack: &mut Vec<Guid>) -> anyhow::Result<Arc<Vec<Document>>> {
        let docs = self
            .0
            .get(&guid)
            .ok_or_else(|| MissingPrefab(format!("no asset has guid {guid}")))?;
        stack.push(guid);
        let out = flatten(docs, self, stack)?;
        stack.pop();
        // As DocumentLoader: a prefab whose root is a missing prefab's instance does not load.
        if root_is_missing_prefab(&out) {
            return Err(MissingPrefab(format!("the root of {guid} is missing")).into());
        }
        Ok(Arc::new(out))
    }
}

const PREFAB: &str = "%YAML 1.1
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Name: Enemy
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_LocalPosition: {x: 0, y: 0, z: 0}
  m_Children:
  - {fileID: 201}
  m_Father: {fileID: 0}
--- !u!114 &102
MonoBehaviour:
  m_GameObject: {fileID: 100}
  hp: 10
  target: {fileID: 201}
  items:
  - 1
--- !u!1 &200
GameObject:
  m_Component:
  - component: {fileID: 201}
  m_Name: Child
--- !u!4 &201
Transform:
  m_GameObject: {fileID: 200}
  m_Children: []
  m_Father: {fileID: 101}
";

const SCENE: &str = "%YAML 1.1
--- !u!1 &1
GameObject:
  m_Component:
  - component: {fileID: 2}
  m_Name: World
--- !u!4 &2
Transform:
  m_GameObject: {fileID: 1}
  m_Children:
  - {fileID: 9001}
  m_Father: {fileID: 0}
--- !u!1001 &50
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 2}
    m_Modifications:
    - target: {fileID: 100, guid: 0000000000000000000000000000abcd, type: 3}
      propertyPath: m_Name
      value: Boss
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000abcd, type: 3}
      propertyPath: hp
      value: 99
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000abcd, type: 3}
      propertyPath: items.Array.size
      value: 2
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000abcd, type: 3}
      propertyPath: items.Array.data[1]
      value: 7
      objectReference: {fileID: 0}
    m_RemovedComponents: []
    m_AddedComponents:
    - targetCorrespondingSourceObject: {fileID: 200, guid: 0000000000000000000000000000abcd, type: 3}
      insertIndex: -1
      addedObject: {fileID: 300}
  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000abcd, type: 3}
--- !u!4 &9001 stripped
Transform:
  m_CorrespondingSourceObject: {fileID: 101, guid: 0000000000000000000000000000abcd, type: 3}
  m_PrefabInstance: {fileID: 50}
--- !u!114 &300
MonoBehaviour:
  m_GameObject: {fileID: 7777}
  extra: 1
";

#[test]
fn expands_a_prefab_instance() {
    let guid = Guid::parse("0000000000000000000000000000abcd").unwrap();
    let fixture = Fixture([(guid, parse_documents(PREFAB).unwrap())].into());
    let scene = parse_documents(SCENE).unwrap();
    let docs = flatten(&scene, &fixture, &mut Vec::new()).unwrap();
    let by_id = |id: i64| docs.iter().find(|d| d.file_id == id).unwrap();

    // The stripped root transform keeps its id; other objects get instance ^ source.
    let root_transform = by_id(9001);
    assert_eq!(
        root_transform
            .body
            .path("m_Father.fileID")
            .unwrap()
            .as_i64(),
        Some(2)
    );
    let go = by_id(50 ^ 100);
    assert_eq!(go.body.get("m_Name").unwrap().as_str(), Some("Boss"));
    let behaviour = by_id(50 ^ 102);
    assert_eq!(behaviour.body.get("hp").unwrap().as_i64(), Some(99));
    let items = behaviour.body.get("items").unwrap().as_seq().unwrap();
    assert_eq!(items.len(), 2);
    assert_eq!(items[1].as_i64(), Some(7));
    // References inside the prefab follow its objects.
    assert_eq!(
        behaviour.body.path("target.fileID").unwrap().as_i64(),
        Some(50 ^ 201)
    );
    let child = by_id(50 ^ 201);
    assert_eq!(
        child.body.path("m_Father.fileID").unwrap().as_i64(),
        Some(9001)
    );
    // The added component is listed on its GameObject.
    let child_go = by_id(50 ^ 200);
    let components: Vec<i64> = child_go
        .body
        .get("m_Component")
        .unwrap()
        .as_seq()
        .unwrap()
        .iter()
        .map(|c| c.path("component.fileID").unwrap().as_i64().unwrap())
        .collect();
    assert!(components.contains(&300));
    // The world lists the instance root once.
    let world = by_id(2);
    let children = world.body.get("m_Children").unwrap().as_seq().unwrap();
    assert_eq!(children.len(), 1);
    assert!(docs.iter().all(|d| !d.stripped));
    let _ = Value::Null;
}

#[test]
fn instance_objects_keep_their_source_and_instance() {
    let guid = Guid::parse("0000000000000000000000000000abcd").unwrap();
    let fixture = Fixture([(guid, parse_documents(PREFAB).unwrap())].into());
    let scene = parse_documents(SCENE).unwrap();
    let docs = flatten(&scene, &fixture, &mut Vec::new()).unwrap();
    let by_id = |id: i64| docs.iter().find(|d| d.file_id == id).unwrap();
    for (object, source) in [
        (50 ^ 100, 100),
        (50 ^ 102, 102),
        (50 ^ 201, 201),
        (9001, 101),
    ] {
        let body = &by_id(object).body;
        assert_eq!(
            body.path("m_CorrespondingSourceObject.fileID")
                .unwrap()
                .as_i64(),
            Some(source)
        );
        assert_eq!(
            body.path("m_CorrespondingSourceObject.guid")
                .unwrap()
                .as_guid(),
            Some(guid)
        );
        assert_eq!(
            body.path("m_PrefabInstance.fileID").unwrap().as_i64(),
            Some(50)
        );
    }
    // The file's own PrefabInstance stays; the object the file adds is not part of it.
    assert_eq!(by_id(50).class_id, 1001);
    assert!(by_id(300).body.get("m_PrefabInstance").is_none());
}

/// A prefab nesting PREFAB: its own PrefabInstance stays in its documents, while an instance of it
/// in a scene links every object to the nesting prefab's objects under the scene's instance only.
#[test]
fn nested_instances_link_to_the_nearest_source() {
    let inner = Guid::parse("0000000000000000000000000000abcd").unwrap();
    let outer = Guid::parse("0000000000000000000000000000beef").unwrap();
    let outer_prefab = "%YAML 1.1
--- !u!1001 &60
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications: []
  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000abcd, type: 3}
";
    let scene = "%YAML 1.1
--- !u!1001 &70
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications: []
  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000beef, type: 3}
";
    let fixture = Fixture(
        [
            (inner, parse_documents(PREFAB).unwrap()),
            (outer, parse_documents(outer_prefab).unwrap()),
        ]
        .into(),
    );
    let asset = fixture.prefab(outer, &mut Vec::new()).unwrap();
    let nested = asset.iter().find(|d| d.file_id == 60 ^ 100).unwrap();
    assert_eq!(
        nested
            .body
            .path("m_CorrespondingSourceObject.guid")
            .unwrap()
            .as_guid(),
        Some(inner)
    );
    assert_eq!(
        nested
            .body
            .path("m_PrefabInstance.fileID")
            .unwrap()
            .as_i64(),
        Some(60)
    );
    assert!(asset.iter().any(|d| d.file_id == 60 && d.class_id == 1001));

    let docs = flatten(&parse_documents(scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    let object = docs.iter().find(|d| d.file_id == 70 ^ (60 ^ 100)).unwrap();
    assert_eq!(
        object
            .body
            .path("m_CorrespondingSourceObject.fileID")
            .unwrap()
            .as_i64(),
        Some(60 ^ 100)
    );
    assert_eq!(
        object
            .body
            .path("m_CorrespondingSourceObject.guid")
            .unwrap()
            .as_guid(),
        Some(outer)
    );
    assert_eq!(
        object
            .body
            .path("m_PrefabInstance.fileID")
            .unwrap()
            .as_i64(),
        Some(70)
    );
    let instances: Vec<i64> = docs
        .iter()
        .filter(|d| d.class_id == 1001)
        .map(|d| d.file_id)
        .collect();
    assert_eq!(instances, vec![70]);
}

#[test]
fn encodes_documents() {
    let docs = parse_documents(PREFAB).unwrap();
    let bytes = encode_documents(&docs);
    assert_eq!(&bytes[..4], b"UYB2");
    let string_count = u32::from_le_bytes(bytes[4..8].try_into().unwrap()) as usize;
    assert!(string_count > 0);
    let mut pos = 8usize;
    for _ in 0..string_count {
        let len = u32::from_le_bytes(bytes[pos..pos + 4].try_into().unwrap()) as usize;
        pos += 4 + len;
    }
    assert_eq!(
        u32::from_le_bytes(bytes[pos..pos + 4].try_into().unwrap()),
        docs.len() as u32
    );
}

/// An imported prefab (a ScriptedImporter's) names its import's meshes by the asset's own guid:
/// those stay references to the asset, while its own objects follow the instance.
#[test]
fn references_to_an_imports_assets_stay_external() {
    let guid = Guid::parse("0000000000000000000000000000beef").unwrap();
    let prefab = "%YAML 1.1
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Name: Tree
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!33 &102
MeshFilter:
  m_GameObject: {fileID: 100, guid: 0000000000000000000000000000beef, type: 3}
  m_Mesh: {fileID: 4443394430103177256, guid: 0000000000000000000000000000beef, type: 3}
";
    let scene = "%YAML 1.1
--- !u!1001 &60
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications: []
    m_RemovedComponents: []
  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000beef, type: 3}
";
    let fixture = Fixture([(guid, parse_documents(prefab).unwrap())].into());
    let docs = flatten(&parse_documents(scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    let filter = docs.iter().find(|d| d.file_id == 60 ^ 102).unwrap();
    // The GameObject is one of the prefab's documents: it follows the instance.
    assert_eq!(
        filter.body.path("m_GameObject.fileID").unwrap().as_i64(),
        Some(60 ^ 100)
    );
    assert!(filter.body.path("m_GameObject.guid").is_none());
    // The mesh is not: it stays the asset's.
    assert_eq!(
        filter.body.path("m_Mesh.fileID").unwrap().as_i64(),
        Some(4443394430103177256)
    );
    assert_eq!(
        filter.body.path("m_Mesh.guid").unwrap().as_guid(),
        Some(guid)
    );
}

const MISSING: &str = "0000000000000000000000000000dead";

/// A scene with an instance (60) of a missing prefab: its stripped objects (root GameObject 600
/// and Transform 601, a child's GameObject 650 and Transform 640, two BoxColliders, a script, a
/// RectTransform), an added child of the root and of the child, components added to the root and
/// the child, and a scene object referencing them.
fn missing_scene(root_modifications: bool) -> String {
    let mods = if root_modifications {
        format!(
            "    - target: {{fileID: 11, guid: {MISSING}, type: 3}}
      propertyPath: m_LocalPosition.x
      value: 2
      objectReference: {{fileID: 0}}
    - target: {{fileID: 10, guid: {MISSING}, type: 3}}
      propertyPath: m_Name
      value: Car
      objectReference: {{fileID: 0}}
    - target: {{fileID: 11, guid: {MISSING}, type: 3}}
      propertyPath: m_LocalRotation.w
      value: 1
      objectReference: {{fileID: 0}}
"
        )
    } else {
        String::new()
    };
    let stripped = |class: i32, name: &str, id: i64, source: i64, extra: &str| {
        format!(
            "--- !u!{class} &{id} stripped\n{name}:\n  m_CorrespondingSourceObject: {{fileID: {source}, guid: {MISSING}, type: 3}}\n  m_PrefabInstance: {{fileID: 60}}\n{extra}"
        )
    };
    let mut scene = format!(
        "%YAML 1.1
--- !u!1 &1
GameObject:
  m_Component:
  - component: {{fileID: 2}}
  - component: {{fileID: 3}}
  m_Name: Holder
--- !u!4 &2
Transform:
  m_GameObject: {{fileID: 1}}
  m_Children: []
  m_Father: {{fileID: 0}}
--- !u!114 &3
MonoBehaviour:
  m_GameObject: {{fileID: 1}}
  wheel: {{fileID: 650}}
  box: {{fileID: 630}}
--- !u!1001 &60
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 2}}
    m_Modifications:
{mods}    m_AddedGameObjects: []
    m_AddedComponents:
    - targetCorrespondingSourceObject: {{fileID: 10, guid: {MISSING}, type: 3}}
      insertIndex: -1
      addedObject: {{fileID: 700}}
    - targetCorrespondingSourceObject: {{fileID: 20, guid: {MISSING}, type: 3}}
      insertIndex: -1
      addedObject: {{fileID: 710}}
  m_SourcePrefab: {{fileID: 100100000, guid: {MISSING}, type: 3}}
"
    );
    scene += &stripped(
        114,
        "MonoBehaviour",
        610,
        24,
        "  m_GameObject: {fileID: 600}\n  m_Enabled: 1\n  m_Script: {fileID: 11500000, guid: 0000000000000000000000000000beef, type: 3}\n",
    );
    scene += &stripped(65, "BoxCollider", 630, 22, "");
    scene += &stripped(65, "BoxCollider", 620, 23, "");
    scene += &stripped(224, "RectTransform", 645, 25, "");
    scene += &stripped(4, "Transform", 640, 21, "");
    scene += &stripped(1, "GameObject", 650, 20, "");
    scene += &stripped(4, "Transform", 601, 11, "");
    scene += &stripped(1, "GameObject", 600, 10, "");
    scene += "--- !u!1 &800
GameObject:
  m_Component:
  - component: {fileID: 801}
  m_Name: Added
--- !u!4 &801
Transform:
  m_GameObject: {fileID: 800}
  m_Children: []
  m_Father: {fileID: 601}
--- !u!1 &810
GameObject:
  m_Component:
  - component: {fileID: 811}
  m_Name: Deep
--- !u!4 &811
Transform:
  m_GameObject: {fileID: 810}
  m_Children: []
  m_Father: {fileID: 640}
--- !u!135 &700
SphereCollider:
  m_GameObject: {fileID: 600}
--- !u!136 &710
CapsuleCollider:
  m_GameObject: {fileID: 650}
";
    scene
}

fn ids(doc: &Document, list: &str, key: Option<&str>) -> Vec<i64> {
    doc.body
        .get(list)
        .and_then(Value::as_seq)
        .unwrap_or_default()
        .iter()
        .map(|item| {
            let item = match key {
                Some(k) => item.get(k).unwrap(),
                None => item,
            };
            item.get("fileID").unwrap().as_i64().unwrap()
        })
        .collect()
}

fn name_of(docs: &[Document], transform: i64) -> String {
    let t = docs.iter().find(|d| d.file_id == transform).unwrap();
    let go = t
        .body
        .path("m_GameObject.fileID")
        .unwrap()
        .as_i64()
        .unwrap();
    let go = docs.iter().find(|d| d.file_id == go).unwrap();
    go.body.get("m_Name").unwrap().as_str().unwrap().to_string()
}

#[test]
fn a_missing_prefabs_stripped_objects_become_the_editors_placeholders() {
    let scene = parse_documents(&missing_scene(true)).unwrap();
    let docs = flatten(&scene, &Fixture(HashMap::new()), &mut Vec::new()).unwrap();
    let by_id = |id: i64| docs.iter().find(|d| d.file_id == id).unwrap();
    // The root: the stripped GameObject and Transform the m_Name and position modifications
    // target, named after the instance, with the root modifications and the added component.
    let root = by_id(600);
    assert_eq!(
        root.body.get("m_Name").unwrap().as_str(),
        Some(format!("Car (Missing Prefab with guid: {MISSING})").as_str())
    );
    assert_eq!(ids(root, "m_Component", Some("component")), [601, 700]);
    let root_t = by_id(601);
    assert_eq!(
        root_t.body.path("m_LocalPosition.x").unwrap().as_i64(),
        Some(2)
    );
    assert_eq!(
        root_t.body.path("m_Father.fileID").unwrap().as_i64(),
        Some(2)
    );
    // Its children: the added child first, then a placeholder per other stripped object in class
    // id then file id order, numbered by the root's child count.
    let children = ids(root_t, "m_Children", None);
    let names: Vec<String> = children.iter().map(|&t| name_of(&docs, t)).collect();
    assert_eq!(
        names,
        [
            "Added",
            "Placeholder for referenced GameObject in Prefab instance (2)",
            "Placeholder for referenced Transform in Prefab instance (3)",
            "Placeholder for referenced BoxCollider in Prefab instance (4)",
            "Placeholder for referenced BoxCollider in Prefab instance (5)",
            "Placeholder for referenced MonoBehaviour in Prefab instance (6)",
            "Placeholder for referenced RectTransform in Prefab instance (7)",
        ]
    );
    assert_eq!(children[0], 801);
    assert_eq!(children[2], 640);
    assert_eq!(by_id(645).class_id, 224);
    // A stripped GameObject gets a Transform, then what the instance adds to it.
    let wheel = by_id(650);
    let wheel_components = ids(wheel, "m_Component", Some("component"));
    assert_eq!(wheel_components.len(), 2);
    assert_eq!(wheel_components[1], 710);
    assert_eq!(wheel_components[0], children[1]);
    // A stripped component gets a GameObject and a Transform; the referenced objects exist.
    let box_a = by_id(620);
    assert!(!box_a.stripped);
    let owner = box_a
        .body
        .path("m_GameObject.fileID")
        .unwrap()
        .as_i64()
        .unwrap();
    assert_eq!(ids(by_id(owner), "m_Component", Some("component"))[1], 620);
    assert_eq!(
        children[3],
        ids(by_id(owner), "m_Component", Some("component"))[0]
    );
    let script = by_id(610);
    assert_eq!(
        script.body.path("m_Script.guid").unwrap().as_str(),
        Some("0000000000000000000000000000beef")
    );
    assert_ne!(
        script.body.path("m_GameObject.fileID").unwrap().as_i64(),
        Some(600)
    );
    // An added child of a stripped child stays under that child's placeholder.
    assert_eq!(ids(by_id(640), "m_Children", None), [811]);
    // The instance is marked with its root's name for the scene load's error.
    let instance = by_id(60);
    assert_eq!(
        instance.body.get(MISSING_PREFAB_NAME).unwrap().as_str(),
        root.body.get("m_Name").unwrap().as_str()
    );
    assert_eq!(
        instance
            .body
            .path(&format!("{MISSING_PREFAB_ROOT}.fileID"))
            .unwrap()
            .as_i64(),
        Some(600)
    );
    let unique: HashSet<i64> = docs.iter().map(|d| d.file_id).collect();
    assert_eq!(unique.len(), docs.len());
}

#[test]
fn without_root_modifications_a_missing_prefabs_root_is_new_and_unmodified() {
    let scene = parse_documents(&missing_scene(false)).unwrap();
    let docs = flatten(&scene, &Fixture(HashMap::new()), &mut Vec::new()).unwrap();
    let instance = docs.iter().find(|d| d.file_id == 60).unwrap();
    let name = format!("Missing Prefab with guid: {MISSING}");
    assert_eq!(
        instance.body.get(MISSING_PREFAB_NAME).unwrap().as_str(),
        Some(name.as_str())
    );
    let root = docs
        .iter()
        .find(|d| d.class_id == 1 && d.body.get("m_Name").and_then(Value::as_str) == Some(&name))
        .unwrap();
    assert!(![600, 650].contains(&root.file_id));
    let root_t = ids(root, "m_Component", Some("component"))[0];
    let root_t = docs.iter().find(|d| d.file_id == root_t).unwrap();
    assert_eq!(
        root_t.body.path("m_LocalPosition.x").unwrap().as_i64(),
        Some(0)
    );
    // The stripped root objects are placeholders like the others; the added child of the
    // stripped root transform now sits under that transform's placeholder.
    let names: Vec<String> = ids(root_t, "m_Children", None)
        .iter()
        .map(|&t| name_of(&docs, t))
        .collect();
    assert_eq!(
        names[0],
        "Placeholder for referenced GameObject in Prefab instance (1)"
    );
    assert_eq!(
        names[1],
        "Placeholder for referenced GameObject in Prefab instance (2)"
    );
    assert_eq!(names.len(), 8);
    assert_eq!(
        ids(
            docs.iter().find(|d| d.file_id == 601).unwrap(),
            "m_Children",
            None
        ),
        [801]
    );
}

#[test]
fn a_variant_of_a_missing_prefab_does_not_load_and_its_instances_are_missing() {
    let variant_guid = Guid::parse("0000000000000000000000000000cafe").unwrap();
    let variant = format!(
        "%YAML 1.1
--- !u!1001 &5
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications:
    - target: {{fileID: 10, guid: {MISSING}, type: 3}}
      propertyPath: m_Name
      value: Variant
      objectReference: {{fileID: 0}}
  m_SourcePrefab: {{fileID: 100100000, guid: {MISSING}, type: 3}}
"
    );
    let variant = parse_documents(&variant).unwrap();
    let expanded = flatten(&variant, &Fixture(HashMap::new()), &mut Vec::new()).unwrap();
    assert!(root_is_missing_prefab(&expanded));
    // A prefab whose missing instance has a parent is not a variant of it: it still loads.
    let scene = parse_documents(&missing_scene(true)).unwrap();
    let docs = flatten(&scene, &Fixture(HashMap::new()), &mut Vec::new()).unwrap();
    assert!(!root_is_missing_prefab(&docs));

    let scene = format!(
        "%YAML 1.1
--- !u!1001 &70
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications:
    - target: {{fileID: 7, guid: {variant_guid}, type: 3}}
      propertyPath: m_Name
      value: V
      objectReference: {{fileID: 0}}
  m_SourcePrefab: {{fileID: 100100000, guid: {variant_guid}, type: 3}}
"
    );
    let fixture = Fixture([(variant_guid, variant)].into());
    let docs = flatten(&parse_documents(&scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    let instance = docs.iter().find(|d| d.file_id == 70).unwrap();
    assert_eq!(
        instance.body.get(MISSING_PREFAB_NAME).unwrap().as_str(),
        Some(format!("V (Missing Prefab with guid: {variant_guid})").as_str())
    );
}

/// A source that exists but does not load (an import Unbound cannot make).
struct Broken;

impl PrefabSource for Broken {
    fn prefab(&self, guid: Guid, _: &mut Vec<Guid>) -> anyhow::Result<Arc<Vec<Document>>> {
        anyhow::bail!("importing {guid}: unsupported")
    }
}

#[test]
fn a_source_that_fails_to_load_keeps_placeholders_but_is_no_missing_prefab() {
    let scene = parse_documents(&missing_scene(true)).unwrap();
    let docs = flatten(&scene, &Broken, &mut Vec::new()).unwrap();
    let by_id = |id: i64| docs.iter().find(|d| d.file_id == id).unwrap();
    // References still resolve, but the instance is not marked: no missing-prefab error, no
    // MissingAsset status, and a variant of it would still load.
    assert!(!by_id(650).stripped && !by_id(630).stripped);
    assert_eq!(by_id(600).body.get("m_Name").unwrap().as_str(), Some("Car"));
    assert!(by_id(60).body.get(MISSING_PREFAB_NAME).is_none());
    assert!(!root_is_missing_prefab(&docs));
}

#[test]
fn the_first_name_modification_names_and_picks_the_root_even_of_a_child() {
    // A child's rename listed before the root's (the Editor lists modifications by target): that
    // child's stripped GameObject becomes the root, as in the Editor
    // (tests/projects/missingprefab `W2`); the real root GameObject becomes a placeholder.
    let scene = missing_scene(true).replacen(
        "    m_Modifications:\n",
        &format!(
            "    m_Modifications:\n    - target: {{fileID: 20, guid: {MISSING}, type: 3}}\n      propertyPath: m_Name\n      value: Wheel\n      objectReference: {{fileID: 0}}\n"
        ),
        1,
    );
    let docs = flatten(
        &parse_documents(&scene).unwrap(),
        &Fixture(HashMap::new()),
        &mut Vec::new(),
    )
    .unwrap();
    let by_id = |id: i64| docs.iter().find(|d| d.file_id == id).unwrap();
    assert_eq!(
        by_id(650).body.get("m_Name").unwrap().as_str(),
        Some(format!("Wheel (Missing Prefab with guid: {MISSING})").as_str())
    );
    assert_eq!(
        ids(by_id(650), "m_Component", Some("component")),
        [601, 710]
    );
    assert_eq!(
        by_id(600).body.get("m_Name").unwrap().as_str(),
        Some("Placeholder for referenced GameObject in Prefab instance (2)")
    );
    // The component added to the real root stays on it.
    assert_eq!(ids(by_id(600), "m_Component", Some("component"))[1], 700);
}

#[test]
fn postprocessed_prefabs_are_what_instances_expand_and_the_raw_documents_stay() {
    let dir =
        std::env::temp_dir().join(format!("unbound-scene-postprocess-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    let prefab = dir.join("Enemy.prefab");
    let scene = dir.join("World.unity");
    std::fs::write(&prefab, PREFAB).unwrap();
    std::fs::write(&scene, SCENE).unwrap();
    let guid = Guid::parse("0000000000000000000000000000abcd").unwrap();
    let located = prefab.clone();
    let loader = DocumentLoader::new(move |g| (g == guid).then(|| located.clone()))
        .with_postprocessor(Box::new(|_, file, docs| {
            file.extension()?;
            let mut docs = docs.to_vec();
            let go = docs.iter_mut().find(|d| d.file_id == 100)?;
            if let Value::Map(map) = &mut go.body {
                map.insert("m_Postprocessed", Value::Scalar("1".into()));
            }
            Some(Ok(docs))
        }));
    let postprocessed = |docs: &[Document], id: i64| {
        docs.iter()
            .find(|d| d.file_id == id)
            .and_then(|d| d.body.get("m_Postprocessed"))
            .is_some()
    };
    assert!(postprocessed(
        &loader.prefab(guid, &mut Vec::new()).unwrap(),
        100
    ));
    assert!(!postprocessed(
        &loader.prefab_unprocessed(guid).unwrap(),
        100
    ));
    // A scene's instance expands the postprocessed prefab, its modifications over it.
    let world = loader.load(&scene).unwrap();
    assert!(postprocessed(&world, 50 ^ 100));
    let boss = world.iter().find(|d| d.file_id == 50 ^ 100).unwrap();
    assert_eq!(boss.body.get("m_Name").unwrap().as_str(), Some("Boss"));
    std::fs::remove_dir_all(&dir).ok();
}

#[test]
fn flattens_packed_hex_array_prefab_and_variant_overrides() {
    let base_guid = Guid::parse("00000000000000000000000000001111").unwrap();
    let variant_guid = Guid::parse("00000000000000000000000000002222").unwrap();
    let base = "%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Name: LightBase
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Father: {fileID: 0}
--- !u!114 &102
MonoBehaviour:
  m_GameObject: {fileID: 100}
  m_ApplyToSortingLayers: 05df62fb
";
    let variant = "%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1001 &20
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications:
    - target: {fileID: 102, guid: 00000000000000000000000000001111, type: 3}
      propertyPath: m_ApplyToSortingLayers.Array.size
      value: 2
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 00000000000000000000000000001111, type: 3}
      propertyPath: m_ApplyToSortingLayers.Array.data[1]
      value: 456875869
      objectReference: {fileID: 0}
  m_SourcePrefab: {fileID: 100100000, guid: 00000000000000000000000000001111, type: 3}
--- !u!4 &201 stripped
Transform:
  m_CorrespondingSourceObject: {fileID: 101, guid: 00000000000000000000000000001111, type: 3}
  m_PrefabInstance: {fileID: 20}
";
    let scene = "%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1001 &50
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications:
    - target: {fileID: 114, guid: 00000000000000000000000000002222, type: 3}
      propertyPath: m_ApplyToSortingLayers.Array.size
      value: 3
      objectReference: {fileID: 0}
    - target: {fileID: 114, guid: 00000000000000000000000000002222, type: 3}
      propertyPath: m_ApplyToSortingLayers.Array.data[2]
      value: 777
      objectReference: {fileID: 0}
  m_SourcePrefab: {fileID: 100100000, guid: 00000000000000000000000000002222, type: 3}
--- !u!4 &501 stripped
Transform:
  m_CorrespondingSourceObject: {fileID: 101, guid: 00000000000000000000000000001111, type: 3}
  m_PrefabInstance: {fileID: 50}
";
    let fixture = Fixture(
        [
            (base_guid, parse_documents(base).unwrap()),
            (variant_guid, parse_documents(variant).unwrap()),
        ]
        .into(),
    );
    let docs = flatten(&parse_documents(scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    let mb = docs.iter().find(|d| d.class_id == 114).unwrap();
    let layers = mb.body.get("m_ApplyToSortingLayers").unwrap();
    assert_eq!(
        layers.get(crate::path::HEX_BASE_KEY).unwrap().as_str(),
        Some("05df62fb")
    );
    let ops = layers
        .get(crate::path::HEX_OPS_KEY)
        .unwrap()
        .as_seq()
        .unwrap();
    assert_eq!(ops.len(), 4);
    assert_eq!(ops[0].get("size").unwrap().as_i64(), Some(2));
    assert_eq!(ops[1].get("index").unwrap().as_i64(), Some(1));
    assert_eq!(ops[1].get("value").unwrap().as_i64(), Some(456875869));
    assert_eq!(ops[2].get("size").unwrap().as_i64(), Some(3));
    assert_eq!(ops[3].get("index").unwrap().as_i64(), Some(2));
    assert_eq!(ops[3].get("value").unwrap().as_i64(), Some(777));
}

#[test]
fn added_component_layers_record_nested_additions_and_prune_removals() {
    let base_guid = Guid::parse("0000000000000000000000000000abcd").unwrap();
    let variant_guid = Guid::parse("0000000000000000000000000000beef").unwrap();
    let variant = "%YAML 1.1
--- !u!1001 &60
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications: []
    m_RemovedComponents: []
    m_AddedComponents:
    - targetCorrespondingSourceObject: {fileID: 100, guid: 0000000000000000000000000000abcd, type: 3}
      insertIndex: -1
      addedObject: {fileID: 610}
    - targetCorrespondingSourceObject: {fileID: 100, guid: 0000000000000000000000000000abcd, type: 3}
      insertIndex: -1
      addedObject: {fileID: 611}
  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000abcd, type: 3}
--- !u!114 &610
MonoBehaviour:
  m_GameObject: {fileID: 600}
--- !u!114 &611
MonoBehaviour:
  m_GameObject: {fileID: 600}
--- !u!1 &600 stripped
GameObject:
  m_CorrespondingSourceObject: {fileID: 100, guid: 0000000000000000000000000000abcd, type: 3}
  m_PrefabInstance: {fileID: 60}
";
    let scene = "%YAML 1.1
--- !u!1001 &70
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications: []
    m_RemovedComponents:
    - {fileID: 611, guid: 0000000000000000000000000000beef, type: 3}
    m_AddedComponents:
    - targetCorrespondingSourceObject: {fileID: 600, guid: 0000000000000000000000000000beef, type: 3}
      insertIndex: -1
      addedObject: {fileID: 720}
  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000beef, type: 3}
--- !u!114 &720
MonoBehaviour:
  m_GameObject: {fileID: 700}
--- !u!1 &700 stripped
GameObject:
  m_CorrespondingSourceObject: {fileID: 600, guid: 0000000000000000000000000000beef, type: 3}
  m_PrefabInstance: {fileID: 70}
";
    let fixture = Fixture(
        [
            (base_guid, parse_documents(PREFAB).unwrap()),
            (variant_guid, parse_documents(variant).unwrap()),
        ]
        .into(),
    );
    let docs = flatten(&parse_documents(scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    let go = docs.iter().find(|d| d.file_id == 700).unwrap();
    let layers: Vec<Vec<(Option<i64>, Option<i64>, Option<i32>)>> = go
        .body
        .get(ADDED_COMPONENT_LAYERS)
        .unwrap()
        .as_seq()
        .unwrap()
        .iter()
        .map(|layer| {
            layer
                .as_seq()
                .unwrap()
                .iter()
                .map(|r| {
                    let cid = r.path("component.fileID").and_then(Value::as_i64);
                    let at = r.path("insertIndex").and_then(Value::as_i64);
                    let removed_class = r
                        .path("removed")
                        .and_then(Value::as_i64)
                        .filter(|&v| v != 0)
                        .and_then(|_| r.path("classId").and_then(Value::as_i64).map(|v| v as i32));
                    (cid, at, removed_class)
                })
                .collect()
        })
        .collect();
    // Layer 0 keeps the variant's surviving added component (70 ^ 610) and a tombstone for 611
    // (removed by m_RemovedComponents, preserving its classId so conflict drops are not
    // resurrected); layer 1 is the scene's own added component.
    assert_eq!(
        layers,
        vec![
            vec![(Some(70 ^ 610), Some(-1), None), (None, None, Some(114))],
            vec![(Some(720), Some(-1), None)],
        ]
    );
}

#[test]
fn prefab_array_overrides_ignore_oob_dedup_sizes_and_order_nested_sizes() {
    let base_guid = Guid::parse("0000000000000000000000000000cafe").unwrap();
    let prefab = "%YAML 1.1
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Name: ShapeLight
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!114 &102
MonoBehaviour:
  m_GameObject: {fileID: 100}
  m_ShapePath:
  - {x: 1, y: 2, z: 3}
  - {x: 4, y: 5, z: 6}
  - {x: 7, y: 8, z: 9}
  dup:
  - {x: 10, y: 20, z: 30}
  - {x: 40, y: 50, z: 60}
  groups:
  - title: g0
    points:
    - {x: 1, y: 2, z: 3}
";
    let scene = "%YAML 1.1
--- !u!1001 &50
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications:
    - target: {fileID: 102, guid: 0000000000000000000000000000cafe, type: 3}
      propertyPath: m_ShapePath.Array.size
      value: 3
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000cafe, type: 3}
      propertyPath: m_ShapePath.Array.data[0].x
      value: 11
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000cafe, type: 3}
      propertyPath: m_ShapePath.Array.data[3].x
      value: 99
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000cafe, type: 3}
      propertyPath: dup.Array.size
      value: 1
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000cafe, type: 3}
      propertyPath: dup.Array.size
      value: 3
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000cafe, type: 3}
      propertyPath: dup.Array.data[2].x
      value: 70
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000cafe, type: 3}
      propertyPath: groups.Array.data[1].points.Array.data[1].x
      value: 99
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000cafe, type: 3}
      propertyPath: groups.Array.data[1].points.Array.size
      value: 2
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000cafe, type: 3}
      propertyPath: groups.Array.size
      value: 2
      objectReference: {fileID: 0}
    - target: {fileID: 102, guid: 0000000000000000000000000000cafe, type: 3}
      propertyPath: groups.Array.data[2].points.Array.size
      value: 5
      objectReference: {fileID: 0}
    m_RemovedComponents: []
    m_AddedComponents: []
  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000cafe, type: 3}
";
    let fixture = Fixture([(base_guid, parse_documents(prefab).unwrap())].into());
    let docs = flatten(&parse_documents(scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    let mb = docs.iter().find(|d| d.file_id == (50 ^ 102)).unwrap();

    // Stale data[3].x after size=3 does not grow m_ShapePath past 3.
    let shape_path = mb.body.get("m_ShapePath").unwrap().as_seq().unwrap();
    assert_eq!(shape_path.len(), 3);
    assert_eq!(shape_path[0].get("x").unwrap().as_i64(), Some(11));

    // Duplicate Array.size (1 then 3) keeps last without intermediate truncation of element 1,
    // and newly grown element 2 only gets its overridden field (no copy of element 1).
    let dup = mb.body.get("dup").unwrap().as_seq().unwrap();
    assert_eq!(dup.len(), 3);
    assert_eq!(dup[1].get("x").unwrap().as_i64(), Some(40));
    assert_eq!(dup[2].get("x").unwrap().as_i64(), Some(70));
    assert!(dup[2].get("y").is_none());

    // Out-of-order nested Array.size applies outer before inner, while OOB outer index 2 is ignored.
    let groups = mb.body.get("groups").unwrap().as_seq().unwrap();
    assert_eq!(groups.len(), 2);
    let inner_pts = groups[1].get("points").unwrap().as_seq().unwrap();
    assert_eq!(inner_pts.len(), 2);
    assert!(matches!(inner_pts[0], Value::Null));
    assert_eq!(inner_pts[1].get("x").unwrap().as_i64(), Some(99));
}

#[test]
fn flatten_preserves_exact_order_and_semantics_across_removals_additions_and_nesting() {
    let leaf_guid = Guid::parse("0000000000000000000000000000a001").unwrap();
    let mid_guid = Guid::parse("0000000000000000000000000000a002").unwrap();

    // Leaf prefab: root (100/101) -> branch_a (200/201) -> child_a (300/301 + comp 302)
    //                             -> branch_b (400/401 + comp 402)
    let leaf = "%YAML 1.1
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  m_Name: LeafRoot
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children:
  - {fileID: 201}
  - {fileID: 401}
  m_Father: {fileID: 0}
--- !u!1 &200
GameObject:
  m_Component:
  - component: {fileID: 201}
  - component: {fileID: 202}
  m_Name: BranchA
--- !u!4 &201
Transform:
  m_GameObject: {fileID: 200}
  m_Children:
  - {fileID: 301}
  m_Father: {fileID: 101}
--- !u!114 &202
MonoBehaviour:
  m_GameObject: {fileID: 200}
  val: 1
--- !u!1 &300
GameObject:
  m_Component:
  - component: {fileID: 301}
  - component: {fileID: 302}
  m_Name: ChildA
--- !u!4 &301
Transform:
  m_GameObject: {fileID: 300}
  m_Children: []
  m_Father: {fileID: 201}
--- !u!114 &302
MonoBehaviour:
  m_GameObject: {fileID: 300}
  val: 2
--- !u!1 &400
GameObject:
  m_Component:
  - component: {fileID: 401}
  - component: {fileID: 402}
  m_Name: BranchB
--- !u!4 &401
Transform:
  m_GameObject: {fileID: 400}
  m_Children: []
  m_Father: {fileID: 101}
--- !u!114 &402
MonoBehaviour:
  m_GameObject: {fileID: 400}
  val: 3
";

    // Variant adds a component (610) to root (100) and a child (621) under root transform (101).
    let mid = "%YAML 1.1
--- !u!1001 &60
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications:
    - target: {fileID: 400, guid: 0000000000000000000000000000a001, type: 3}
      propertyPath: m_Name
      value: BranchBRenamed
      objectReference: {fileID: 0}
    m_RemovedComponents: []
    m_RemovedGameObjects: []
    m_AddedGameObjects:
    - targetCorrespondingSourceObject: {fileID: 101, guid: 0000000000000000000000000000a001, type: 3}
      insertIndex: 0
      addedObject: {fileID: 621}
    m_AddedComponents:
    - targetCorrespondingSourceObject: {fileID: 100, guid: 0000000000000000000000000000a001, type: 3}
      insertIndex: -1
      addedObject: {fileID: 610}
  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000a001, type: 3}
--- !u!1 &600 stripped
GameObject:
  m_CorrespondingSourceObject: {fileID: 100, guid: 0000000000000000000000000000a001, type: 3}
  m_PrefabInstance: {fileID: 60}
--- !u!4 &601 stripped
Transform:
  m_CorrespondingSourceObject: {fileID: 101, guid: 0000000000000000000000000000a001, type: 3}
  m_PrefabInstance: {fileID: 60}
--- !u!114 &610
MonoBehaviour:
  m_GameObject: {fileID: 600}
  layerVal: 10
--- !u!1 &620
GameObject:
  m_Component:
  - component: {fileID: 621}
  m_Name: MidAdded
--- !u!4 &621
Transform:
  m_GameObject: {fileID: 620}
  m_Children: []
  m_Father: {fileID: 601}
";

    // Scene instantiates mid, removes overlapping BranchA + ChildA + nonexistent GO, removes
    // inner added component 610, and adds 20 children (including explicit insertIndex & duplicate)
    // and 20 components (including duplicate) to exercise hashed dedup paths.
    let mut scene = String::from(
        "%YAML 1.1
--- !u!1 &1
GameObject:
  m_Component:
  - component: {fileID: 2}
  m_Name: SceneRoot
--- !u!4 &2
Transform:
  m_GameObject: {fileID: 1}
  m_Children:
  - {fileID: 999999}
  m_Father: {fileID: 0}
--- !u!1001 &70
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 2}
    m_Modifications:
    - target: {fileID: 600, guid: 0000000000000000000000000000a002, type: 3}
      propertyPath: m_Name
      value: SceneLeafRoot
      objectReference: {fileID: 0}
    m_RemovedComponents:
    - {fileID: 610, guid: 0000000000000000000000000000a002, type: 3}
    m_RemovedGameObjects:
    - {fileID: 244, guid: 0000000000000000000000000000a002, type: 3}
    - {fileID: 272, guid: 0000000000000000000000000000a002, type: 3}
    - {fileID: 888888, guid: 0000000000000000000000000000a002, type: 3}
    m_AddedGameObjects:
",
    );
    // Note: in mid, BranchA is 60 ^ 200 = 244, ChildA is 60 ^ 300 = 272.
    for i in 0..20 {
        let tid = 2000 + i * 2 + 1;
        let idx = if i == 0 { 0 } else { -1 };
        scene.push_str(&format!(
            "    - targetCorrespondingSourceObject: {{fileID: 601, guid: 0000000000000000000000000000a002, type: 3}}\n      insertIndex: {idx}\n      addedObject: {{fileID: {tid}}}\n"
        ));
    }
    // Duplicate entry for the first added child must not create a duplicate in m_Children.
    scene.push_str(
        "    - targetCorrespondingSourceObject: {fileID: 601, guid: 0000000000000000000000000000a002, type: 3}\n      insertIndex: -1\n      addedObject: {fileID: 2001}\n",
    );
    scene.push_str("    m_AddedComponents:\n");
    for i in 0..20 {
        let cid = 3000 + i;
        scene.push_str(&format!(
            "    - targetCorrespondingSourceObject: {{fileID: 600, guid: 0000000000000000000000000000a002, type: 3}}\n      insertIndex: -1\n      addedObject: {{fileID: {cid}}}\n"
        ));
    }
    // Duplicate added component must be deduplicated in both m_Component and ADDED_COMPONENT_LAYERS.
    scene.push_str(
        "    - targetCorrespondingSourceObject: {fileID: 600, guid: 0000000000000000000000000000a002, type: 3}\n      insertIndex: -1\n      addedObject: {fileID: 3000}\n",
    );
    scene.push_str(
        "  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000a002, type: 3}\n",
    );
    for i in 0..20 {
        let gid = 2000 + i * 2;
        let tid = gid + 1;
        let root_t = 70 ^ 601;
        scene.push_str(&format!(
            "--- !u!1 &{gid}\nGameObject:\n  m_Component:\n  - component: {{fileID: {tid}}}\n  m_Name: AddedChild_{i}\n--- !u!4 &{tid}\nTransform:\n  m_GameObject: {{fileID: {gid}}}\n  m_Children: []\n  m_Father: {{fileID: {root_t}}}\n"
        ));
    }
    for i in 0..20 {
        let cid = 3000 + i;
        let root_go = 70 ^ 600;
        scene.push_str(&format!(
            "--- !u!114 &{cid}\nMonoBehaviour:\n  m_GameObject: {{fileID: {root_go}}}\n  idx: {i}\n"
        ));
    }

    let fixture = Fixture(
        [
            (leaf_guid, parse_documents(leaf).unwrap()),
            (mid_guid, parse_documents(mid).unwrap()),
        ]
        .into(),
    );
    let docs = flatten(&parse_documents(&scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    let by_id = |id: i64| docs.iter().find(|d| d.file_id == id);

    // BranchA (70 ^ 236), ChildA (70 ^ 344), and all their components are completely removed.
    for removed_id in [
        70 ^ (60 ^ 200),
        70 ^ (60 ^ 201),
        70 ^ (60 ^ 202),
        70 ^ (60 ^ 300),
        70 ^ (60 ^ 301),
        70 ^ (60 ^ 302),
        70 ^ 610,
    ] {
        assert!(by_id(removed_id).is_none(), "expected {removed_id} removed");
    }

    // BranchB survives with its variant rename.
    let branch_b = by_id(70 ^ (60 ^ 400)).unwrap();
    assert_eq!(
        branch_b.body.get("m_Name").and_then(Value::as_str),
        Some("BranchBRenamed")
    );

    // SceneRoot's m_Children drops dangling 999999 and lists the instance root transform once.
    assert_eq!(ids(by_id(2).unwrap(), "m_Children", None), vec![70 ^ 601]);

    // Instance root transform m_Children order:
    // index 0 inserted AddedChild_0 (2001), then MidAdded (70 ^ 621), then BranchB (70 ^ (60 ^ 401)),
    // then AddedChild_1..19 (2003..2039), with no duplicate 2001 and no removed BranchA.
    let mut expected_children = vec![2001, 70 ^ 621, 70 ^ (60 ^ 401)];
    expected_children.extend((1..20).map(|i| 2000 + i * 2 + 1));
    assert_eq!(
        ids(by_id(70 ^ 601).unwrap(), "m_Children", None),
        expected_children
    );

    // Instance root GameObject m_Component has root transform + 20 unique added components.
    let root_go = by_id(70 ^ 600).unwrap();
    assert_eq!(
        root_go.body.get("m_Name").and_then(Value::as_str),
        Some("SceneLeafRoot")
    );
    let mut expected_comps = vec![70 ^ 601];
    expected_comps.extend(3000..3020);
    assert_eq!(
        ids(root_go, "m_Component", Some("component")),
        expected_comps
    );

    // ADDED_COMPONENT_LAYERS keeps tombstone for removed inner 610 in layer 0 and 20 unique ids in layer 1.
    let layers = root_go
        .body
        .get(ADDED_COMPONENT_LAYERS)
        .unwrap()
        .as_seq()
        .unwrap();
    assert_eq!(layers.len(), 2);
    assert_eq!(layers[0].as_seq().unwrap().len(), 1);
    assert_eq!(
        layers[0].as_seq().unwrap()[0]
            .get("removed")
            .and_then(Value::as_i64),
        Some(1)
    );
    assert_eq!(layers[1].as_seq().unwrap().len(), 20);
}

#[test]
fn collect_subtree_terminates_on_cyclic_children() {
    let guid = Guid::parse("0000000000000000000000000000c0de").unwrap();
    // Malformed prefab where transform 201 and 301 form a cycle in m_Children.
    let prefab = "%YAML 1.1
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  m_Name: Root
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children:
  - {fileID: 201}
  m_Father: {fileID: 0}
--- !u!1 &200
GameObject:
  m_Component:
  - component: {fileID: 201}
  m_Name: CycleA
--- !u!4 &201
Transform:
  m_GameObject: {fileID: 200}
  m_Children:
  - {fileID: 301}
  m_Father: {fileID: 101}
--- !u!1 &300
GameObject:
  m_Component:
  - component: {fileID: 301}
  m_Name: CycleB
--- !u!4 &301
Transform:
  m_GameObject: {fileID: 300}
  m_Children:
  - {fileID: 201}
  m_Father: {fileID: 201}
";
    let scene = "%YAML 1.1
--- !u!1001 &50
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications: []
    m_RemovedComponents: []
    m_RemovedGameObjects:
    - {fileID: 200, guid: 0000000000000000000000000000c0de, type: 3}
    m_AddedGameObjects: []
    m_AddedComponents: []
  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000c0de, type: 3}
";
    let fixture = Fixture([(guid, parse_documents(prefab).unwrap())].into());
    let docs = flatten(&parse_documents(scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    let remaining_gos: Vec<i64> = docs
        .iter()
        .filter(|d| d.class_id == 1)
        .map(|d| d.file_id)
        .collect();
    assert_eq!(remaining_gos, vec![50 ^ 100]);
    let root_t = docs.iter().find(|d| d.file_id == (50 ^ 101)).unwrap();
    assert!(ids(root_t, "m_Children", None).is_empty());
}

#[test]
fn collect_subtree_ignores_child_transform_with_null_owner() {
    let guid = Guid::parse("0000000000000000000000000000c0df").unwrap();
    // Malformed child transform (301) has m_GameObject: {fileID: 0}; removing 200 must not remove
    // unrelated GameObjects (100, 400) that have no m_GameObject field of their own.
    let prefab = "%YAML 1.1
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  m_Name: Root
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children:
  - {fileID: 201}
  - {fileID: 401}
  m_Father: {fileID: 0}
--- !u!1 &200
GameObject:
  m_Component:
  - component: {fileID: 201}
  m_Name: Removed
--- !u!4 &201
Transform:
  m_GameObject: {fileID: 200}
  m_Children:
  - {fileID: 301}
  m_Father: {fileID: 101}
--- !u!4 &301
Transform:
  m_GameObject: {fileID: 0}
  m_Children: []
  m_Father: {fileID: 201}
--- !u!1 &400
GameObject:
  m_Component:
  - component: {fileID: 401}
  m_Name: Survivor
--- !u!4 &401
Transform:
  m_GameObject: {fileID: 400}
  m_Children: []
  m_Father: {fileID: 101}
";
    let scene = "%YAML 1.1
--- !u!1001 &50
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications: []
    m_RemovedComponents: []
    m_RemovedGameObjects:
    - {fileID: 200, guid: 0000000000000000000000000000c0df, type: 3}
    m_AddedGameObjects: []
    m_AddedComponents: []
  m_SourcePrefab: {fileID: 100100000, guid: 0000000000000000000000000000c0df, type: 3}
";
    let fixture = Fixture([(guid, parse_documents(prefab).unwrap())].into());
    let docs = flatten(&parse_documents(scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    let remaining_gos: Vec<i64> = docs
        .iter()
        .filter(|d| d.class_id == 1)
        .map(|d| d.file_id)
        .collect();
    assert_eq!(remaining_gos, vec![50 ^ 100, 50 ^ 400]);
}

#[test]
fn large_scene_flattening_scales_linearly() {
    let leaf_guid = Guid::parse("0000000000000000000000000000f001").unwrap();
    let big_guid = Guid::parse("0000000000000000000000000000f002").unwrap();

    // Small shared leaf prefab (2 GOs + 2 Transforms + 1 MonoBehaviour = 5 docs).
    let leaf_docs = parse_documents(PREFAB).unwrap();

    // Large composition prefab: 1 root + 2,500 child GameObjects + 1,000 nested leaf instances
    // (4,501 GameObjects / 12,502 expanded documents before scene-level additions).
    let mut big_yaml = String::from(
        "%YAML 1.1
--- !u!1 &10
GameObject:
  m_Component:
  - component: {fileID: 11}
  m_Name: CompositionRoot
--- !u!4 &11
Transform:
  m_GameObject: {fileID: 10}
  m_Children: []
  m_Father: {fileID: 0}
",
    );
    let direct_children = 2500i64;
    for i in 0..direct_children {
        let go_id = 10_000 + i * 3;
        let t_id = go_id + 1;
        let c_id = go_id + 2;
        big_yaml.push_str(&format!(
            "--- !u!1 &{go_id}\nGameObject:\n  m_Component:\n  - component: {{fileID: {t_id}}}\n  - component: {{fileID: {c_id}}}\n  m_Name: Node_{i}\n--- !u!4 &{t_id}\nTransform:\n  m_GameObject: {{fileID: {go_id}}}\n  m_Children: []\n  m_Father: {{fileID: 11}}\n--- !u!114 &{c_id}\nMonoBehaviour:\n  m_GameObject: {{fileID: {go_id}}}\n  idx: {i}\n"
        ));
    }
    let nested_instances = 1000i64;
    for i in 0..nested_instances {
        let pid = 500_000 + i * 1024;
        big_yaml.push_str(&format!(
            "--- !u!1001 &{pid}\nPrefabInstance:\n  m_Modification:\n    m_TransformParent: {{fileID: 11}}\n    m_Modifications: []\n    m_RemovedComponents: []\n    m_RemovedGameObjects: []\n    m_AddedGameObjects: []\n    m_AddedComponents: []\n  m_SourcePrefab: {{fileID: 100100000, guid: {leaf_guid}, type: 3}}\n"
        ));
    }

    // Scene instantiates the big composition prefab (5,502 total GOs pre-removal), removes 1,000
    // direct children + 500 nested leaf roots (1,500 subtrees / 5,500 documents removed!), and
    // adds 1,000 scene GameObjects under the composition root.
    let mut scene_yaml = String::from(
        "%YAML 1.1
--- !u!1 &1
GameObject:
  m_Component:
  - component: {fileID: 2}
  m_Name: World
--- !u!4 &2
Transform:
  m_GameObject: {fileID: 1}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!1001 &9000000
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 2}
    m_Modifications: []
    m_RemovedComponents: []
    m_RemovedGameObjects:
",
    );
    for i in 0..1000i64 {
        let go_id = 10_000 + i * 3;
        scene_yaml.push_str(&format!(
            "    - {{fileID: {go_id}, guid: {big_guid}, type: 3}}\n"
        ));
    }
    for i in 0..500i64 {
        let pid = 500_000 + i * 1024;
        let nested_root_go = pid ^ 100;
        scene_yaml.push_str(&format!(
            "    - {{fileID: {nested_root_go}, guid: {big_guid}, type: 3}}\n"
        ));
    }
    scene_yaml.push_str("    m_AddedGameObjects:\n");
    let added_count = 1000i64;
    for i in 0..added_count {
        let t_id = 20_000_000 + i * 2 + 1;
        scene_yaml.push_str(&format!(
            "    - targetCorrespondingSourceObject: {{fileID: 11, guid: {big_guid}, type: 3}}\n      insertIndex: -1\n      addedObject: {{fileID: {t_id}}}\n"
        ));
    }
    scene_yaml.push_str(&format!(
        "    m_AddedComponents: []\n  m_SourcePrefab: {{fileID: 100100000, guid: {big_guid}, type: 3}}\n"
    ));
    let comp_root_t = 9_000_000i64 ^ 11;
    for i in 0..added_count {
        let go_id = 20_000_000 + i * 2;
        let t_id = go_id + 1;
        scene_yaml.push_str(&format!(
            "--- !u!1 &{go_id}\nGameObject:\n  m_Component:\n  - component: {{fileID: {t_id}}}\n  m_Name: SceneAdded_{i}\n--- !u!4 &{t_id}\nTransform:\n  m_GameObject: {{fileID: {go_id}}}\n  m_Children: []\n  m_Father: {{fileID: {comp_root_t}}}\n"
        ));
    }

    let fixture = Fixture(
        [
            (leaf_guid, leaf_docs),
            (big_guid, parse_documents(&big_yaml).unwrap()),
        ]
        .into(),
    );
    let scene_docs = parse_documents(&scene_yaml).unwrap();

    let start = std::time::Instant::now();
    let flattened = flatten(&scene_docs, &fixture, &mut Vec::new()).unwrap();
    let elapsed = start.elapsed();

    // Surviving GameObjects: World (1) + SceneAdded (1000) + CompositionRoot (1)
    // + surviving direct children (1500) + surviving nested leaf instances (500 * 2 = 1000) = 3502.
    let go_count = flattened.iter().filter(|d| d.class_id == 1).count();
    assert_eq!(go_count, 3502);

    // CompositionRoot transform has 1500 direct + 500 nested + 1000 scene-added = 3000 children.
    let root_t = flattened.iter().find(|d| d.file_id == comp_root_t).unwrap();
    assert_eq!(ids(root_t, "m_Children", None).len(), 3000);

    assert!(
        elapsed.as_secs_f64() < 5.0,
        "large scene flattening regressed to super-linear time: {elapsed:?}"
    );
}

#[test]
fn uyb2_deduplicates_short_strings_and_inlines_long_scalars() {
    let long_scalar = "x".repeat(128);
    let yaml = format!(
        "%YAML 1.1\n\
--- !u!1 &10\n\
GameObject:\n  m_Name: Hero\n  m_TagString: Hero\n  m_Payload: {long_scalar}\n  m_EmptySeq: []\n  m_EmptyMap: {{}}\n\
--- !u!1 &11\n\
GameObject:\n  m_Name: Hero\n  m_TagString: Hero\n"
    );
    let docs = parse_documents(&yaml).unwrap();
    let encoded = crate::encode_documents(&docs);
    assert_eq!(&encoded[..4], crate::BINARY_MAGIC);
    // String table count comes right after magic (u32 LE).
    let string_count = u32::from_le_bytes(encoded[4..8].try_into().unwrap()) as usize;
    // Unique interned strings: GameObject, m_Name, Hero, m_TagString, m_Payload, m_EmptySeq, m_EmptyMap (7).
    // The 128-byte payload is encoded inline (not added to the string table).
    assert_eq!(string_count, 7);
    let mut pos = 8;
    let mut table = Vec::with_capacity(string_count);
    for _ in 0..string_count {
        let len = u32::from_le_bytes(encoded[pos..pos + 4].try_into().unwrap()) as usize;
        pos += 4;
        table.push(std::str::from_utf8(&encoded[pos..pos + len]).unwrap());
        pos += len;
    }
    assert!(table.contains(&"GameObject"));
    assert!(table.contains(&"m_Name"));
    assert!(table.contains(&"Hero"));
    assert!(!table.contains(&long_scalar.as_str()));
    // Document count follows the string table.
    let doc_count = u32::from_le_bytes(encoded[pos..pos + 4].try_into().unwrap());
    assert_eq!(doc_count, 2);
}

#[test]
fn try_load_with_deps_off_main_bails_without_placeholders_and_succeeds_when_cached() {
    use std::sync::atomic::{AtomicUsize, Ordering};
    let dir = std::env::temp_dir().join(format!(
        "unbound-offmain-test-{}-{}",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos()
    ));
    std::fs::create_dir_all(&dir).unwrap();
    let prefab_guid = Guid::parse("0000000000000000000000000000abcd").unwrap();
    let prefab_path = dir.join("Leaf.prefab");
    let scene_path = dir.join("Level.unity");
    std::fs::write(&prefab_path, PREFAB).unwrap();
    std::fs::write(&scene_path, SCENE).unwrap();

    let postprocess_calls = std::sync::Arc::new(AtomicUsize::new(0));
    let pp_clone = postprocess_calls.clone();
    let prefab_for_locator = prefab_path.clone();
    let loader = crate::DocumentLoader::new(move |g| {
        if g == prefab_guid {
            Some(prefab_for_locator.clone())
        } else {
            None
        }
    })
    .with_postprocessor(Box::new(move |_g, _f, _docs| {
        pp_clone.fetch_add(1, Ordering::SeqCst);
        None
    }));

    // Uncached prefab rejected by predicate: bails cleanly with Ok(None), never calls postprocessor.
    let off_main = loader
        .try_load_with_deps_off_main(&scene_path, &|_g, _f| false)
        .unwrap();
    assert!(off_main.is_none());
    assert_eq!(postprocess_calls.load(Ordering::SeqCst), 0);
    assert!(!loader.is_prefab_cached(prefab_guid));

    // Main-thread load populates PrefabCache and invokes postprocessor once.
    let (main_docs, main_deps) = loader.load_with_deps(&scene_path).unwrap();
    assert_eq!(postprocess_calls.load(Ordering::SeqCst), 1);
    assert!(loader.is_prefab_cached(prefab_guid));
    assert_eq!(main_deps, vec![prefab_guid]);

    // Now that the prefab is cached in RAM, off-main succeeds without invoking any callback.
    let (cached_docs, cached_deps) = loader
        .try_load_with_deps_off_main(&scene_path, &|_g, _f| false)
        .unwrap()
        .expect("cached prefab should expand off main thread");
    assert_eq!(postprocess_calls.load(Ordering::SeqCst), 1);
    assert_eq!(cached_deps, main_deps);
    assert_eq!(cached_docs.len(), main_docs.len());

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn prefab_instance_avoids_file_id_collisions_with_scene_objects_and_other_instances() {
    let prefab_a_guid = Guid::parse("0000000000000000000000000000c001").unwrap();
    let prefab_b_guid = Guid::parse("0000000000000000000000000000c002").unwrap();
    // Instance ID and prefab object IDs share high bits, so `p ^ s` lands on small scene IDs
    // (308, 309) and 0 (`p ^ p`).
    let p_a: i64 = 6_966_201_273_671_299_470;
    let s_root_go: i64 = p_a ^ 741;
    let s_root_t: i64 = p_a ^ 3066;
    let s_mb: i64 = p_a ^ 4703;
    let s_container_go: i64 = p_a ^ 308; // collides with scene MonoBehaviour &308
    let s_container_t: i64 = p_a ^ 2635;
    let s_zero_go: i64 = p_a; // p_a ^ s_zero_go == 0
    let s_zero_t: i64 = p_a ^ 2636;
    let s_dangling: i64 = p_a ^ 309; // not in prefab; p_a ^ s_dangling == 309 (scene doc)

    let prefab_a = format!(
        "%YAML 1.1
--- !u!1 &{s_root_go}
GameObject:
  m_Component:
  - component: {{fileID: {s_root_t}}}
  - component: {{fileID: {s_mb}}}
  m_Name: Panel
--- !u!4 &{s_root_t}
Transform:
  m_GameObject: {{fileID: {s_root_go}}}
  m_Children:
  - {{fileID: {s_container_t}}}
  - {{fileID: {s_zero_t}}}
  m_Father: {{fileID: 0}}
--- !u!114 &{s_mb}
MonoBehaviour:
  m_GameObject: {{fileID: {s_root_go}}}
  container: {{fileID: {s_container_go}}}
  zeroXorContainer: {{fileID: {s_zero_go}}}
  danglingRef: {{fileID: {s_dangling}}}
--- !u!1 &{s_container_go}
GameObject:
  m_Component:
  - component: {{fileID: {s_container_t}}}
  m_Name: Container
--- !u!4 &{s_container_t}
Transform:
  m_GameObject: {{fileID: {s_container_go}}}
  m_Children: []
  m_Father: {{fileID: {s_root_t}}}
--- !u!1 &{s_zero_go}
GameObject:
  m_Component:
  - component: {{fileID: {s_zero_t}}}
  m_Name: ZeroXor
--- !u!4 &{s_zero_t}
Transform:
  m_GameObject: {{fileID: {s_zero_go}}}
  m_Children: []
  m_Father: {{fileID: {s_root_t}}}
"
    );

    // Second instance whose `(p_b ^ s_b)` equals `p_a ^ s_root_go == 741` (cross-instance collision).
    let p_b: i64 = 6_966_201_273_671_299_471;
    let s_b_go: i64 = p_b ^ 741;
    let s_b_t: i64 = p_b ^ 742;
    let prefab_b = format!(
        "%YAML 1.1
--- !u!1 &{s_b_go}
GameObject:
  m_Component:
  - component: {{fileID: {s_b_t}}}
  m_Name: PeerPrefab
--- !u!4 &{s_b_t}
Transform:
  m_GameObject: {{fileID: {s_b_go}}}
  m_Children: []
  m_Father: {{fileID: 0}}
"
    );

    let scene = format!(
        "%YAML 1.1
--- !u!1 &292
GameObject:
  m_Component:
  - component: {{fileID: 293}}
  - component: {{fileID: 308}}
  - component: {{fileID: 309}}
  m_Name: SceneOwner
--- !u!4 &293
Transform:
  m_GameObject: {{fileID: 292}}
  m_Children: []
  m_Father: {{fileID: 0}}
--- !u!114 &308
MonoBehaviour:
  m_GameObject: {{fileID: 292}}
  marker: scene308
--- !u!114 &309
MonoBehaviour:
  m_GameObject: {{fileID: 292}}
  marker: scene309
--- !u!4 &3066 stripped
Transform:
  m_CorrespondingSourceObject: {{fileID: {s_root_t}, guid: {prefab_a_guid}, type: 3}}
  m_PrefabInstance: {{fileID: {p_a}}}
--- !u!1001 &{p_a}
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 293}}
    m_Modifications: []
    m_RemovedComponents: []
    m_RemovedGameObjects: []
    m_AddedGameObjects: []
    m_AddedComponents: []
  m_SourcePrefab: {{fileID: 100100000, guid: {prefab_a_guid}, type: 3}}
--- !u!1001 &{p_b}
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 293}}
    m_Modifications: []
    m_RemovedComponents: []
    m_RemovedGameObjects: []
    m_AddedGameObjects: []
    m_AddedComponents: []
  m_SourcePrefab: {{fileID: 100100000, guid: {prefab_b_guid}, type: 3}}
"
    );

    let fixture = Fixture(
        [
            (prefab_a_guid, parse_documents(&prefab_a).unwrap()),
            (prefab_b_guid, parse_documents(&prefab_b).unwrap()),
        ]
        .into(),
    );
    let docs = flatten(&parse_documents(&scene).unwrap(), &fixture, &mut Vec::new()).unwrap();

    // Every flattened document must have a unique, non-zero fileID.
    let mut seen = HashSet::new();
    for d in &docs {
        assert_ne!(d.file_id, 0, "document {} got fileID 0", d.type_name);
        assert!(
            seen.insert(d.file_id),
            "duplicate flattened fileID {} on {}",
            d.file_id,
            d.type_name
        );
    }

    let by_id = |id: i64| docs.iter().find(|d| d.file_id == id).unwrap();

    // Scene's own MonoBehaviour &308 is preserved untouched.
    let scene_mb = by_id(308);
    assert_eq!(scene_mb.class_id, 114);
    assert_eq!(
        scene_mb.body.get("marker").and_then(Value::as_str),
        Some("scene308")
    );

    // Stripped root transform keeps its explicit stripped ID 3066.
    let root_t = by_id(3066);
    assert_eq!(root_t.class_id, 4);

    // Prefab MonoBehaviour's GameObject refs resolve to the real remapped GameObjects, not 308 or 0.
    let mb = by_id(p_a ^ s_mb);
    let container_id = mb.body.path("container.fileID").unwrap().as_i64().unwrap();
    assert_ne!(container_id, 0);
    assert_ne!(container_id, 308);
    let container_go = by_id(container_id);
    assert_eq!(container_go.class_id, 1);
    assert_eq!(
        container_go.body.get("m_Name").and_then(Value::as_str),
        Some("Container")
    );
    let container_t = by_id(p_a ^ s_container_t);
    assert_eq!(
        container_t
            .body
            .path("m_GameObject.fileID")
            .unwrap()
            .as_i64(),
        Some(container_id)
    );

    let zero_id = mb
        .body
        .path("zeroXorContainer.fileID")
        .unwrap()
        .as_i64()
        .unwrap();
    assert_ne!(zero_id, 0);
    let zero_go = by_id(zero_id);
    assert_eq!(zero_go.class_id, 1);
    assert_eq!(
        zero_go.body.get("m_Name").and_then(Value::as_str),
        Some("ZeroXor")
    );

    // Dangling local reference inside the prefab clears to 0 rather than aliasing scene doc 309.
    assert_eq!(
        mb.body.path("danglingRef.fileID").unwrap().as_i64(),
        Some(0)
    );

    // Cross-instance collision: both Panel (741) and PeerPrefab exist with distinct fileIDs.
    let panel_go = by_id(741);
    assert_eq!(
        panel_go.body.get("m_Name").and_then(Value::as_str),
        Some("Panel")
    );
    let peer_go = docs
        .iter()
        .find(|d| {
            d.class_id == 1 && d.body.get("m_Name").and_then(Value::as_str) == Some("PeerPrefab")
        })
        .expect("PeerPrefab GameObject must survive cross-instance collision");
    assert_ne!(peer_go.file_id, 741);
}

#[test]
fn prefab_instance_collision_control_override_null_and_remap() {
    let prefab_guid = Guid::parse("0000000000000000000000000000c003").unwrap();
    let p_null: i64 = 6_966_201_273_671_299_470;
    let p_remap: i64 = 6_966_201_273_671_299_472;
    let s_root_go: i64 = p_null ^ 741;
    let s_root_t: i64 = p_null ^ 3066;
    let s_mb: i64 = p_null ^ 4703;
    let s_container_go: i64 = p_null ^ 308; // collides with scene doc &308 in p_null
    let s_container_t: i64 = p_null ^ 2635;

    let prefab = format!(
        "%YAML 1.1
--- !u!1 &{s_root_go}
GameObject:
  m_Component:
  - component: {{fileID: {s_root_t}}}
  - component: {{fileID: {s_mb}}}
  m_Name: Panel
--- !u!4 &{s_root_t}
Transform:
  m_GameObject: {{fileID: {s_root_go}}}
  m_Children:
  - {{fileID: {s_container_t}}}
  m_Father: {{fileID: 0}}
--- !u!114 &{s_mb}
MonoBehaviour:
  m_GameObject: {{fileID: {s_root_go}}}
  container: {{fileID: {s_container_go}}}
--- !u!1 &{s_container_go}
GameObject:
  m_Component:
  - component: {{fileID: {s_container_t}}}
  m_Name: Container
--- !u!4 &{s_container_t}
Transform:
  m_GameObject: {{fileID: {s_container_go}}}
  m_Children: []
  m_Father: {{fileID: {s_root_t}}}
"
    );

    let scene = format!(
        "%YAML 1.1
--- !u!1 &900
GameObject:
  m_Component:
  - component: {{fileID: 901}}
  - component: {{fileID: 308}}
  m_Name: OverrideTarget
--- !u!4 &901
Transform:
  m_GameObject: {{fileID: 900}}
  m_Children: []
  m_Father: {{fileID: 0}}
--- !u!114 &308
MonoBehaviour:
  m_GameObject: {{fileID: 900}}
  m_Name: SceneComp308
--- !u!1001 &{p_null}
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications:
    - target: {{fileID: {s_mb}, guid: {prefab_guid}, type: 3}}
      propertyPath: container
      value: 
      objectReference: {{fileID: 0}}
    - target: {{fileID: {s_container_go}, guid: {prefab_guid}, type: 3}}
      propertyPath: m_Name
      value: RenamedContainer
      objectReference: {{fileID: 0}}
    m_RemovedComponents: []
    m_RemovedGameObjects: []
    m_AddedGameObjects: []
    m_AddedComponents: []
  m_SourcePrefab: {{fileID: 100100000, guid: {prefab_guid}, type: 3}}
--- !u!1001 &{p_remap}
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications:
    - target: {{fileID: {s_mb}, guid: {prefab_guid}, type: 3}}
      propertyPath: container
      value: 
      objectReference: {{fileID: 900}}
    m_RemovedComponents: []
    m_RemovedGameObjects: []
    m_AddedGameObjects: []
    m_AddedComponents: []
  m_SourcePrefab: {{fileID: 100100000, guid: {prefab_guid}, type: 3}}
"
    );

    let fixture = Fixture([(prefab_guid, parse_documents(&prefab).unwrap())].into());
    let docs = flatten(&parse_documents(&scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    let by_id = |id: i64| docs.iter().find(|d| d.file_id == id).unwrap();

    // Control 1: explicit override to {fileID: 0} clears container to null.
    let mb_null = by_id(p_null ^ s_mb);
    assert_eq!(
        mb_null.body.path("container.fileID").unwrap().as_i64(),
        Some(0)
    );

    // Modification targeting the collision-remapped child GameObject renames that GameObject,
    // not the scene's own MonoBehaviour &308.
    let scene_comp = by_id(308);
    assert_eq!(
        scene_comp.body.get("m_Name").and_then(Value::as_str),
        Some("SceneComp308")
    );
    let renamed = docs
        .iter()
        .find(|d| {
            d.class_id == 1
                && d.body.get("m_Name").and_then(Value::as_str) == Some("RenamedContainer")
        })
        .expect("collision-remapped child GameObject must receive m_Modifications");
    assert_ne!(renamed.file_id, 308);

    // Control 2: explicit override to scene GameObject {fileID: 900} remaps container to 900.
    let mb_remap = by_id(p_remap ^ s_mb);
    assert_eq!(
        mb_remap.body.path("container.fileID").unwrap().as_i64(),
        Some(900)
    );
}

/// Shared exact vectors pinned identically in `PrefabInstanceFileIdCollisionTests` on the managed
/// side (`PrefabAssets.AllocInstanceId`) to prevent SplitMix64 drift between Rust and C#.
#[test]
fn alloc_instance_id_matches_managed_parity_vectors() {
    use crate::flatten::alloc_instance_id;
    let p: i64 = 6_966_201_273_671_299_470;
    assert_eq!(
        alloc_instance_id(p, p ^ 308, &mut HashSet::from([308])),
        2_223_871_859_468_663_325
    );
    assert_eq!(
        alloc_instance_id(p, p, &mut HashSet::new()),
        6_815_921_201_850_307_161
    );
    assert_eq!(
        alloc_instance_id(-42, -42, &mut HashSet::new()),
        2_674_679_057_018_897_444
    );
    assert_eq!(
        alloc_instance_id(-42, (-42) ^ 7, &mut HashSet::from([7])),
        1_524_751_698_004_519_490
    );
}

#[test]
fn flatten_records_monobehaviour_modification_layers_across_nested_prefabs() {
    let base_guid = Guid::parse("0000000000000000000000000000d001").unwrap();
    let variant_guid = Guid::parse("0000000000000000000000000000d002").unwrap();
    let base = "\
%YAML 1.1
--- !u!1 &10
GameObject:
  m_Name: Root
  m_Component:
  - component: {fileID: 11}
  - component: {fileID: 12}
--- !u!4 &11
Transform:
  m_GameObject: {fileID: 10}
  m_Father: {fileID: 0}
  m_Children: []
--- !u!114 &12
MonoBehaviour:
  m_GameObject: {fileID: 10}
  currentRef: {fileID: 0}
  pair:
    a: 1
    b: 2
";
    let variant = format!(
        "\
%YAML 1.1
--- !u!1001 &200
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications:
    - target: {{fileID: 12, guid: {base_guid}, type: 3}}
      propertyPath: oldRef
      value: 
      objectReference: {{fileID: 101}}
    - target: {{fileID: 12, guid: {base_guid}, type: 3}}
      propertyPath: oldPair.b
      value: 5
      objectReference: {{fileID: 0}}
    m_RemovedComponents: []
  m_SourcePrefab: {{fileID: 100100000, guid: {base_guid}, type: 3}}
"
    );
    let variant_go = 200 ^ 10;
    let variant_mb = 200 ^ 12;
    let scene = format!(
        "\
%YAML 1.1
--- !u!1001 &300
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications:
    - target: {{fileID: {variant_go}, guid: {variant_guid}, type: 3}}
      propertyPath: m_Name
      value: SceneRoot
      objectReference: {{fileID: 0}}
    - target: {{fileID: {variant_mb}, guid: {variant_guid}, type: 3}}
      propertyPath: currentRef
      value: 
      objectReference: {{fileID: 202}}
    - target: {{fileID: {variant_mb}, guid: {variant_guid}, type: 3}}
      propertyPath: olderRef
      value: 
      objectReference: {{fileID: 303}}
    m_RemovedComponents: []
  m_SourcePrefab: {{fileID: 100100000, guid: {variant_guid}, type: 3}}
"
    );
    let source = Fixture(HashMap::from([
        (base_guid, parse_documents(base).unwrap()),
        (variant_guid, parse_documents(&variant).unwrap()),
    ]));
    let docs = flatten(&parse_documents(&scene).unwrap(), &source, &mut Vec::new()).unwrap();

    // Non-MonoBehaviour (GameObject) does not carry modification layer metadata.
    let go = docs.iter().find(|d| d.class_id == 1).unwrap();
    assert!(go.body.get(crate::MODIFICATION_LAYERS).is_none());

    let mb = docs.iter().find(|d| d.class_id == 114).unwrap();
    let fields = mb
        .body
        .get(crate::MODIFICATION_LAYERS)
        .and_then(|l| l.get("fields"))
        .expect("modified MonoBehaviour must record modification layers");
    let stamp = |path: &str| -> u64 {
        crate::path::get(fields, path)
            .and_then(Value::as_str)
            .and_then(|s| s.parse::<u64>().ok())
            .unwrap()
    };
    let old_ref = stamp("oldRef");
    let old_pair_b = stamp("oldPair.b");
    let cur_ref = stamp("currentRef");
    let older_ref = stamp("olderRef");
    // Inner variant modifications are layer 1; outer scene modifications are layer 2.
    assert_eq!(old_ref >> 32, 1);
    assert_eq!(old_pair_b >> 32, 1);
    assert_eq!(cur_ref >> 32, 2);
    assert_eq!(older_ref >> 32, 2);
    // Order within a layer is preserved in the low 32 bits.
    assert!(cur_ref < older_ref);
}

#[test]
fn flatten_records_array_element_and_composite_array_modification_layers() {
    let base_guid = Guid::parse("0000000000000000000000000000d011").unwrap();
    let variant_guid = Guid::parse("0000000000000000000000000000d012").unwrap();
    let base = "\
%YAML 1.1
--- !u!1 &10
GameObject:
  m_Name: Root
  m_Component:
  - component: {fileID: 11}
  - component: {fileID: 12}
--- !u!4 &11
Transform:
  m_GameObject: {fileID: 10}
  m_Father: {fileID: 0}
  m_Children: []
--- !u!114 &12
MonoBehaviour:
  m_GameObject: {fileID: 10}
  __layer: 0
  list:
  - 1
  - 2
  - 3
  entries:
  - target: {fileID: 1}
  - target: {fileID: 2}
";
    let variant = format!(
        "\
%YAML 1.1
--- !u!1001 &200
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications:
    - target: {{fileID: 12, guid: {base_guid}, type: 3}}
      propertyPath: oldList.Array.size
      value: 2
      objectReference: {{fileID: 0}}
    - target: {{fileID: 12, guid: {base_guid}, type: 3}}
      propertyPath: oldList.Array.data[1]
      value: 9
      objectReference: {{fileID: 0}}
    - target: {{fileID: 12, guid: {base_guid}, type: 3}}
      propertyPath: entries.Array.data[0].target
      value: 
      objectReference: {{fileID: 10}}
    - target: {{fileID: 12, guid: {base_guid}, type: 3}}
      propertyPath: entries.Array.data[0].oldTarget
      value: 
      objectReference: {{fileID: 20}}
    - target: {{fileID: 12, guid: {base_guid}, type: 3}}
      propertyPath: __layer
      value: 7
      objectReference: {{fileID: 0}}
    m_RemovedComponents: []
  m_SourcePrefab: {{fileID: 100100000, guid: {base_guid}, type: 3}}
"
    );
    let variant_mb = 200 ^ 12;
    let scene = format!(
        "\
%YAML 1.1
--- !u!1001 &300
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications:
    - target: {{fileID: {variant_mb}, guid: {variant_guid}, type: 3}}
      propertyPath: oldList.Array.size
      value: 1
      objectReference: {{fileID: 0}}
    - target: {{fileID: {variant_mb}, guid: {variant_guid}, type: 3}}
      propertyPath: entries.Array.data[1].oldTarget
      value: 
      objectReference: {{fileID: 30}}
    m_RemovedComponents: []
  m_SourcePrefab: {{fileID: 100100000, guid: {variant_guid}, type: 3}}
"
    );
    let source = Fixture(HashMap::from([
        (base_guid, parse_documents(base).unwrap()),
        (variant_guid, parse_documents(&variant).unwrap()),
    ]));

    // Layer 1 alone: renamed array element stamp and nested composite-array stamps are recorded.
    let v_docs = flatten(
        &parse_documents(&variant).unwrap(),
        &source,
        &mut Vec::new(),
    )
    .unwrap();
    let v_mb = v_docs.iter().find(|d| d.class_id == 114).unwrap();
    let v_fields = v_mb
        .body
        .get(crate::MODIFICATION_LAYERS)
        .and_then(|l| l.get("fields"))
        .unwrap();
    let v_old_list = v_fields.get("oldList").and_then(Value::as_seq).unwrap();
    assert_eq!(v_old_list.len(), 2);
    assert!(matches!(v_old_list[0], Value::Null));
    let old_list_1: u64 = v_old_list[1].as_str().unwrap().parse().unwrap();
    assert_eq!(old_list_1 >> 32, 1);

    let e0_target: u64 = crate::path::get(v_fields, "entries.Array.data[0].target")
        .and_then(Value::as_str)
        .unwrap()
        .parse()
        .unwrap();
    let e0_old: u64 = crate::path::get(v_fields, "entries.Array.data[0].oldTarget")
        .and_then(Value::as_str)
        .unwrap()
        .parse()
        .unwrap();
    assert_eq!(e0_target >> 32, 1);
    assert_eq!(e0_old >> 32, 1);
    assert!(e0_target < e0_old);

    // A script field named `__layer` does not collide with the layer counter.
    let user_layer_field: u64 = crate::path::get(v_fields, "__layer")
        .and_then(Value::as_str)
        .unwrap()
        .parse()
        .unwrap();
    assert_eq!(user_layer_field >> 32, 1);

    // Layer 2 shrinks oldList to 1 (truncating stale stamp at index 1) and stamps entries[1].oldTarget at layer 2.
    let s_docs = flatten(&parse_documents(&scene).unwrap(), &source, &mut Vec::new()).unwrap();
    let s_mb = s_docs.iter().find(|d| d.class_id == 114).unwrap();
    let s_layers = s_mb.body.get(crate::MODIFICATION_LAYERS).unwrap();
    assert_eq!(s_layers.get("layer").and_then(Value::as_i64), Some(2));
    let s_fields = s_layers.get("fields").unwrap();
    let s_old_list = s_fields.get("oldList").and_then(Value::as_seq).unwrap();
    assert_eq!(s_old_list.len(), 1);
    let e1_old: u64 = crate::path::get(s_fields, "entries.Array.data[1].oldTarget")
        .and_then(Value::as_str)
        .unwrap()
        .parse()
        .unwrap();
    assert_eq!(e1_old >> 32, 2);
}

#[test]
fn legacy_added_components_without_m_added_components_record_layer_and_avoid_modern_duplication() {
    let model_guid = Guid::parse("a1111111111111111111111111111111").unwrap();
    let variant_guid = Guid::parse("b2222222222222222222222222222222").unwrap();

    // Base model prefab with an Animator (9500000) on root GameObject (100000).
    let model = r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100000
GameObject:
  m_Component:
  - component: {fileID: 400000}
  - component: {fileID: 9500000}
  m_Name: DriverModel
--- !u!4 &400000
Transform:
  m_GameObject: {fileID: 100000}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!95 &9500000
Animator:
  m_GameObject: {fileID: 100000}
  m_Controller: {fileID: 0}
"#;

    // Legacy prefab (NO m_AddedComponents) adding a standalone Animator (222222) and BoxCollider (333333)
    // onto the stripped root GameObject (111111).
    let legacy_variant = format!(
        r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1001 &100100000
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications: []
    m_RemovedComponents: []
  m_SourcePrefab: {{fileID: 100100000, guid: {model_guid}, type: 3}}
--- !u!1 &111111 stripped
GameObject:
  m_CorrespondingSourceObject: {{fileID: 100000, guid: {model_guid}, type: 3}}
  m_PrefabInstance: {{fileID: 100100000}}
--- !u!95 &222222
Animator:
  m_GameObject: {{fileID: 111111}}
  m_Controller: {{fileID: 9100000, guid: c3333333333333333333333333333333, type: 2}}
--- !u!65 &333333
BoxCollider:
  m_GameObject: {{fileID: 111111}}
"#
    );

    // Outer scene instantiating the legacy variant.
    let outer_scene = format!(
        r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1001 &7001
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications: []
    m_RemovedComponents: []
    m_AddedComponents: []
  m_SourcePrefab: {{fileID: 100100000, guid: {variant_guid}, type: 3}}
"#
    );

    // Modern control: same Animator already listed in m_AddedComponents must not be duplicated.
    let modern_scene = format!(
        r#"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1001 &100100000
PrefabInstance:
  m_Modification:
    m_TransformParent: {{fileID: 0}}
    m_Modifications: []
    m_RemovedComponents: []
    m_AddedComponents:
    - targetCorrespondingSourceObject: {{fileID: 100000, guid: {model_guid}, type: 3}}
      insertIndex: -1
      addedObject: {{fileID: 222222}}
  m_SourcePrefab: {{fileID: 100100000, guid: {model_guid}, type: 3}}
--- !u!1 &111111 stripped
GameObject:
  m_CorrespondingSourceObject: {{fileID: 100000, guid: {model_guid}, type: 3}}
  m_PrefabInstance: {{fileID: 100100000}}
--- !u!95 &222222
Animator:
  m_GameObject: {{fileID: 111111}}
"#
    );

    let source = Fixture(HashMap::from([
        (model_guid, parse_documents(model).unwrap()),
        (variant_guid, parse_documents(&legacy_variant).unwrap()),
    ]));

    // 1) Flattening the legacy prefab attaches both standalone components and records ADDED_COMPONENT_LAYERS.
    let v_docs = flatten(
        &parse_documents(&legacy_variant).unwrap(),
        &source,
        &mut Vec::new(),
    )
    .unwrap();
    let v_go = v_docs
        .iter()
        .find(|d| d.class_id == 1 && d.file_id == 111111)
        .unwrap();
    let v_comps: Vec<i64> = v_go
        .body
        .get("m_Component")
        .and_then(Value::as_seq)
        .unwrap()
        .iter()
        .filter_map(|c| {
            c.get("component")
                .and_then(Value::as_ref)
                .map(|r| r.file_id)
        })
        .collect();
    assert!(
        v_comps.contains(&222222),
        "legacy Animator attached: {v_comps:?}"
    );
    assert!(
        v_comps.contains(&333333),
        "legacy BoxCollider attached: {v_comps:?}"
    );
    let v_layers = v_go
        .body
        .get(ADDED_COMPONENT_LAYERS)
        .and_then(Value::as_seq)
        .expect("ADDED_COMPONENT_LAYERS recorded for legacy prefab");
    assert_eq!(v_layers.len(), 1);
    let layer0: Vec<i64> = v_layers[0]
        .as_seq()
        .unwrap()
        .iter()
        .filter_map(|e| {
            e.get("component")
                .and_then(Value::as_ref)
                .map(|r| r.file_id)
        })
        .collect();
    assert_eq!(layer0, vec![222222, 333333]);

    // 2) Flattening an outer scene over the legacy variant preserves the remapped ADDED_COMPONENT_LAYERS.
    let s_docs = flatten(
        &parse_documents(&outer_scene).unwrap(),
        &source,
        &mut Vec::new(),
    )
    .unwrap();
    let s_go = s_docs.iter().find(|d| d.class_id == 1).unwrap();
    let s_layers = s_go
        .body
        .get(ADDED_COMPONENT_LAYERS)
        .and_then(Value::as_seq)
        .expect("nested legacy layer preserved in outer scene");
    assert_eq!(s_layers.len(), 1);
    assert_eq!(s_layers[0].as_seq().unwrap().len(), 2);

    // 3) Modern control: m_AddedComponents entry is NOT duplicated by legacy collection.
    let m_docs = flatten(
        &parse_documents(&modern_scene).unwrap(),
        &source,
        &mut Vec::new(),
    )
    .unwrap();
    let m_go = m_docs
        .iter()
        .find(|d| d.class_id == 1 && d.file_id == 111111)
        .unwrap();
    let m_layer0: Vec<i64> = m_go
        .body
        .get(ADDED_COMPONENT_LAYERS)
        .and_then(Value::as_seq)
        .unwrap()[0]
        .as_seq()
        .unwrap()
        .iter()
        .filter_map(|e| {
            e.get("component")
                .and_then(Value::as_ref)
                .map(|r| r.file_id)
        })
        .collect();
    assert_eq!(m_layer0, vec![222222]);
}

#[test]
fn prefab_instance_keeps_model_subassets_as_external_references_across_nested_prefabs() {
    let model_guid = Guid::parse("11111111111111111111111111111111").unwrap();
    let env_guid = Guid::parse("22222222222222222222222222222222").unwrap();

    // Synthesized model asset with Mesh (43), Material (21), AnimationClip (74), and Avatar (90)
    // referenced locally without a GUID, plus a GameObject + Transform + MeshFilter + MeshRenderer.
    let model_prefab = "%YAML 1.1
--- !u!43 &4300000
Mesh:
  m_Name: FloorMesh
--- !u!21 &2100000
Material:
  m_Name: FloorMat
--- !u!74 &7400000
AnimationClip:
  m_Name: Idle
--- !u!90 &9000000
Avatar:
  m_Name: RigAvatar
--- !u!1 &100000
GameObject:
  m_Component:
  - component: {fileID: 400000}
  - component: {fileID: 3300000}
  - component: {fileID: 2300000}
  m_Name: Floor
  m_IsActive: 1
--- !u!4 &400000
Transform:
  m_GameObject: {fileID: 100000}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!33 &3300000
MeshFilter:
  m_GameObject: {fileID: 100000}
  m_Mesh: {fileID: 4300000}
--- !u!23 &2300000
MeshRenderer:
  m_GameObject: {fileID: 100000}
  m_Materials:
  - {fileID: 2100000}
  m_DanglingLocal: {fileID: 999999}
";
    let env_prefab = "%YAML 1.1
--- !u!1 &10
GameObject:
  m_Component:
  - component: {fileID: 11}
  m_Name: EnvRoot
  m_IsActive: 1
--- !u!4 &11
Transform:
  m_GameObject: {fileID: 10}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!1001 &20
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 11}
    m_Modifications: []
    m_RemovedComponents: []
  m_SourcePrefab: {fileID: 100100000, guid: 11111111111111111111111111111111, type: 3}
";
    let scene = "%YAML 1.1
--- !u!1001 &60
PrefabInstance:
  m_Modification:
    m_TransformParent: {fileID: 0}
    m_Modifications: []
    m_RemovedComponents: []
  m_SourcePrefab: {fileID: 100100000, guid: 22222222222222222222222222222222, type: 3}
";

    let fixture = Fixture(
        [
            (model_guid, parse_documents(model_prefab).unwrap()),
            (env_guid, parse_documents(env_prefab).unwrap()),
        ]
        .into(),
    );

    // 1) Outer prefab nesting the model prefab must not duplicate Mesh/Material/Clip/Avatar docs.
    let env_docs = fixture.prefab(env_guid, &mut Vec::new()).unwrap();
    assert!(
        !env_docs
            .iter()
            .any(|d| matches!(d.class_id, 43 | 21 | 74 | 90)),
        "sub-assets must not be cloned into outer prefab"
    );
    let env_filter = env_docs.iter().find(|d| d.class_id == 33).unwrap();
    assert_eq!(
        env_filter
            .body
            .path("m_Mesh.fileID")
            .and_then(Value::as_i64),
        Some(4300000)
    );
    assert_eq!(
        env_filter.body.path("m_Mesh.guid").and_then(Value::as_guid),
        Some(model_guid)
    );
    assert_eq!(
        env_filter.body.path("m_Mesh.type").and_then(Value::as_i64),
        Some(3)
    );

    // 2) Scene nesting the outer prefab keeps the exact same model sub-asset GUID references
    //    without cloning sub-assets into scene-local objects.
    let scene_docs = flatten(&parse_documents(scene).unwrap(), &fixture, &mut Vec::new()).unwrap();
    assert!(
        !scene_docs
            .iter()
            .any(|d| matches!(d.class_id, 43 | 21 | 74 | 90)),
        "sub-assets must not be cloned into scene"
    );
    let scene_filter = scene_docs.iter().find(|d| d.class_id == 33).unwrap();
    assert_eq!(
        scene_filter
            .body
            .path("m_Mesh.fileID")
            .and_then(Value::as_i64),
        Some(4300000)
    );
    assert_eq!(
        scene_filter
            .body
            .path("m_Mesh.guid")
            .and_then(Value::as_guid),
        Some(model_guid)
    );
    assert_eq!(
        scene_filter
            .body
            .path("m_Mesh.type")
            .and_then(Value::as_i64),
        Some(3)
    );

    let scene_renderer = scene_docs.iter().find(|d| d.class_id == 23).unwrap();
    let mat_ref = &scene_renderer
        .body
        .get("m_Materials")
        .unwrap()
        .as_seq()
        .unwrap()[0];
    assert_eq!(mat_ref.get("fileID").and_then(Value::as_i64), Some(2100000));
    assert_eq!(
        mat_ref.get("guid").and_then(Value::as_guid),
        Some(model_guid)
    );
    assert_eq!(mat_ref.get("type").and_then(Value::as_i64), Some(3));

    // Control: dangling local ref (absent from both id_map and subasset_ids) still clears to 0.
    assert_eq!(
        scene_renderer
            .body
            .path("m_DanglingLocal.fileID")
            .and_then(Value::as_i64),
        Some(0)
    );
    assert!(scene_renderer.body.path("m_DanglingLocal.guid").is_none());
}
