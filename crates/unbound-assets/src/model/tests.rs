use super::*;
use crate::meta::hashed_file_id;

fn meta(text: &str) -> Value {
    unbound_yaml::parse_value(text).unwrap()
}

/// A Unity 2017-era meta (serializedVersion 19), trimmed.
const META_LEGACY: &str = r#"fileFormatVersion: 2
guid: 18cebb33057f53b81b1f178ea71dfa51
ModelImporter:
  serializedVersion: 19
  fileIDToRecycleName:
    100000: //RootNode
    100002: Box
    100004: Lid
    400000: //RootNode
    400002: Box
    400004: Lid
    2100000: red
    2300000: Box
    3300000: Box
    4300000: Box
    4300002: Lid
    9500000: //RootNode
  materials:
    importMaterials: 0
    materialName: 0
    materialSearch: 1
  animations:
    isReadable: 1
  meshes:
    globalScale: 100
    importBlendShapes: 0
    swapUVChannels: 0
    optimizeMeshForGPU: 0
    useFileUnits: 1
    useFileScale: 0
  tangentSpace:
    normalSmoothAngle: 60
    normalImportMode: 0
    tangentImportMode: 2
  importAnimation: 0
  copyAvatar: 0
  animationType: 2
"#;

#[test]
fn reads_legacy_settings() {
    let s = ModelSettings::read(&meta(META_LEGACY));
    assert_eq!(s.global_scale, 100.0);
    assert!(!s.use_file_scale);
    assert!(!s.import_blend_shapes);
    assert_eq!(s.material_import, MaterialImportMode::None);
    assert!(s.is_readable);
    assert_eq!(s.normals, NormalMode::Import);
    assert_eq!(s.tangents, TangentMode::None);
    assert_eq!(s.animation_type, 2);
    assert!(s.sort_hierarchy_by_name);
    assert!(!s.preserve_hierarchy);
}

#[test]
fn reads_6000_settings() {
    let s = ModelSettings::read(&meta(
        "ModelImporter:\n  materials:\n    materialImportMode: 2\n  meshes:\n    globalScale: 1\n    useFileScale: 1\n    isReadable: 0\n    sortHierarchyByName: 0\n    preserveHierarchy: 1\n  tangentSpace:\n    normalImportMode: 1\n    tangentImportMode: 3\n  animationType: 0\n",
    ));
    assert!(s.use_file_scale && !s.is_readable);
    assert_eq!(s.material_import, MaterialImportMode::Description);
    assert!(!s.sort_hierarchy_by_name && s.preserve_hierarchy);
    assert_eq!(s.normals, NormalMode::Calculate);
    assert_eq!(s.tangents, TangentMode::Calculate);
    assert_eq!(s.animation_type, 0);
}

#[test]
fn reads_is_readable_by_serialized_version_and_unversioned_default() {
    // Versioned meta omitting isReadable defaults to false; explicit animations.isReadable applies.
    assert!(
        !ModelSettings::read(&meta("ModelImporter:\n  serializedVersion: 21300\n")).is_readable
    );
    assert!(
        ModelSettings::read(&meta(
            "ModelImporter:\n  serializedVersion: 21300\n  animations:\n    isReadable: 1\n"
        ))
        .is_readable
    );
    // Legacy serializedVersion < 19300 honors meshes.isReadable.
    assert!(
        ModelSettings::read(&meta(
            "ModelImporter:\n  serializedVersion: 19200\n  meshes:\n    isReadable: 1\n"
        ))
        .is_readable
    );
    // Empty/unversioned meta without serializedVersion defaults to true.
    assert!(
        ModelSettings::read(&meta(
            "fileFormatVersion: 2\nguid: 00000000000000000000000000000001\nModelImporter: {}\n"
        ))
        .is_readable
    );
    assert!(ModelSettings::read(&unbound_yaml::Value::Null).is_readable);
}

/// Two groups, each also named as an object (which the importer does not read); the first a
/// triangle in the XY plane facing +Z.
const OBJ: &str = "o Shape
g Box
v 0 0 0
v 1 0 0
v 0 1 0
vn 0 0 1
usemtl red
f 1//1 2//1 3//1
o Shape
g Lid
v 0 0 1
v 1 0 1
v 0 1 1
f 4 5 6
";

#[test]
fn imports_an_obj_in_unity_space() {
    let model = ModelImporter::default()
        .import(
            Path::new("Assets/Shapes.obj"),
            OBJ.as_bytes(),
            &meta(META_LEGACY),
        )
        .unwrap();
    assert_eq!(model.name, "Shapes");
    assert_eq!(model.scale, 100.0);

    // A root named after the file with one child per group.
    let names: Vec<&str> = model.nodes.iter().map(|n| n.name.as_str()).collect();
    assert_eq!(names, ["Shapes", "Box", "Lid"]);
    assert_eq!(model.nodes[0].children, [1, 2]);
    assert_eq!(model.nodes[0].game_object.id, 100000);
    assert_eq!(model.nodes[0].transform.id, 400000);
    assert_eq!(model.nodes[2].game_object.id, 100004);
    assert_eq!(model.nodes[2].transform.id, 400004);
    assert_eq!(model.animator.unwrap().id, 9500000);
    assert_eq!(model.avatar.unwrap().id, 9000000);

    let renderer = model.nodes[1].renderer.as_ref().unwrap();
    assert_eq!(renderer.kind, RendererKind::Mesh);
    assert_eq!(renderer.renderer.id, 2300000);
    assert_eq!(renderer.filter.unwrap().id, 3300000);
    assert_eq!(renderer.materials, [Some(0)]);
    assert_eq!(model.materials[0].name, "red");
    assert_eq!(model.materials[0].file_id.id, 2100000);

    let mesh = &model.meshes[renderer.mesh as usize];
    assert_eq!(mesh.name, "Box");
    assert_eq!(mesh.file_id.id, 4300000);
    // Mirrored on X and scaled by 100, vertices in control point order; winding reversed.
    assert_eq!(
        mesh.positions,
        [[0.0, 0.0, 0.0], [-100.0, 0.0, 0.0], [0.0, 100.0, 0.0]]
    );
    assert_eq!(mesh.submeshes, [vec![0, 2, 1]]);
    assert_eq!(mesh.normals[0], [-0.0, 0.0, 1.0]);
    assert_eq!(mesh.bounds_min, [-100.0, 0.0, 0.0]);
    assert_eq!(mesh.bounds_max, [0.0, 100.0, 0.0]);

    // The second object: unlisted renderer components get free legacy IDs.
    let second = model.nodes[2].renderer.as_ref().unwrap();
    assert_eq!(model.meshes[second.mesh as usize].file_id.id, 4300002);
    assert_eq!(second.renderer.id, 2300002);
    assert_eq!(second.renderer.source, FileIdSource::Derived);
}

#[test]
fn an_obj_mesh_is_a_child_named_after_its_group() {
    // Measured: tests/projects/lightmapuvs Names. The object statement is not read, a file
    // without groups has the mesh `default`, and the mesh never moves to the root.
    let obj = "o Only\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n";
    let model = ModelImporter::default()
        .import(Path::new("Single.obj"), obj.as_bytes(), &Value::Null)
        .unwrap();
    let names: Vec<&str> = model.nodes.iter().map(|n| n.name.as_str()).collect();
    assert_eq!(names, ["Single", "default"]);
    // A new-format meta without tables: the root objects hash `//RootNode/root`, giving the IDs
    // every such model's root has in the Unity 6000.0.71f1 Editor.
    assert_eq!(model.nodes[0].game_object.id, 919_132_149_155_446_097);
    assert_eq!(model.nodes[0].transform.id, -8_679_921_383_154_817_045);
    // A child hashes its path below the root, its components their class after it.
    assert_eq!(
        model.nodes[1].game_object.id,
        hashed_file_id("GameObject", "//RootNode/root/default", 0)
    );
    let child = model.nodes[1].renderer.as_ref().unwrap();
    assert_eq!(
        child.renderer.id,
        hashed_file_id("MeshRenderer", "//RootNode/root/default/MeshRenderer", 0)
    );
    assert_eq!(
        child.filter.unwrap().id,
        hashed_file_id("MeshFilter", "//RootNode/root/default/MeshFilter", 0)
    );
    assert!(model.nodes[0].renderer.is_none());
    assert!(model.nodes[1].renderer.is_some());
    assert_eq!(model.meshes[0].name, "default");

    // A group that returns after another one is one mesh, in the order of its faces.
    let obj = "v 0 0 0\nv 1 0 0\nv 0 1 0\nv 0 0 1\ng First\nf 1 2 3\ng Second\nf 1 2 4\n\
               g First\nf 2 3 4\ng two words\nf 1 3 4\n";
    let model = import_obj("Groups.obj", obj, NO_OPTIMIZATION);
    assert!(model.warnings.is_empty(), "{:?}", model.warnings);
    let names: Vec<&str> = model.meshes.iter().map(|m| m.name.as_str()).collect();
    assert_eq!(names, ["First", "Second", "two_words"]);
    assert_eq!(model.meshes[0].submeshes[0].len(), 6);
    assert_eq!(model.meshes[1].submeshes[0].len(), 3);
}

/// tests/projects/lightmapuvs Names/OrderFbx's and Names/Ties' children in file order, and the
/// order the Unity 6000.0.71f1 Linux Editor gives them (the probe's reference), which every host
/// takes.
#[rustfmt::skip]
const SIBLING_ORDERS: [(&str, &[&str], &[&str]); 2] = [
    (
        "OrderFbx",
        &["10", "9", "A1", "Alpha", "B_0", "Beta", "Zed", "_under", "a01", "a10", "a1A", "a1b", "a2",
          "alpha", "b-2", "b.1"],
        &["9", "10", "_under", "a01", "A1", "a1A", "a1b", "a2", "a10", "Alpha", "alpha", "b-2", "b.1",
          "B_0", "Beta", "Zed"],
    ),
    (
        "Ties",
        &["Delta", "E01", "GAMMA", "Gamma", "K", "M00", "P10", "Q", "R", "S", "U0", "V", "W", "delta",
          "e001", "e1", "gamma", "k", "m0", "p10", "q", "r", "s", "u0", "v", "w", "x01y2", "x1y02"],
        &["Delta", "delta", "e001", "E01", "e1", "gamma", "GAMMA", "Gamma", "K", "k", "M00", "m0",
          "P10", "p10", "Q", "q", "R", "r", "S", "s", "U0", "u0", "V", "v", "W", "w", "x01y2", "x1y02"],
    ),
];

#[test]
fn siblings_sort_as_the_editor_sorts_them() {
    for (model, file, expected) in SIBLING_ORDERS {
        let mut names = file.to_vec();
        unbound_compat::EditorSort::LibStdCxx
            .sort_by(&mut names, |a, b| hierarchy_name_order(a, b).is_lt());
        assert_eq!(names, expected, "{model}");
    }
}

#[test]
fn imported_siblings_take_the_editors_order() {
    let probe = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/lightmapuvs");
    for (model, _, expected) in SIBLING_ORDERS {
        let path = probe.join(format!("Sources/Names/{model}.fbx"));
        let bytes = std::fs::read(&path).unwrap();
        let imported = ModelImporter::default()
            .import(&path, &bytes, &Value::Null)
            .unwrap();
        let names: Vec<&str> = imported.nodes[0]
            .children
            .iter()
            .map(|&c| imported.nodes[c as usize].name.as_str())
            .collect();
        assert_eq!(names, expected, "{model}");
    }
}

#[test]
fn sibling_names_compare_without_case_and_with_numbers_as_numbers() {
    use std::cmp::Ordering::*;
    let order = |a, b| hierarchy_name_order(a, b);
    // Letter case alone, or where leading zeros sit at the same length, do not order names.
    assert_eq!(order("Alpha", "alpha"), Equal);
    assert_eq!(order("x01y2", "x1y02"), Equal);
    // Otherwise the longer is first (`a01` before `A1`, `00` before `0`).
    assert_eq!(order("a01", "A1"), Less);
    assert_eq!(order("00", "0"), Less);
    // Punctuation up to `/`, then numbers, then `_`, then letters.
    assert_eq!(order("a-", "a1"), Less);
    assert_eq!(order("a9", "a_"), Less);
    assert_eq!(order("a_", "aa"), Less);
    // Unbound ranks bytes beyond ASCII by value, without case (not measured in the Editor).
    assert_eq!(order("\u{c4}", "\u{e4}"), Less);
    assert_eq!(order("z", "\u{e4}"), Less);
    // Outside the capture: numbers too long for an integer, and a name that is another's start.
    let mut names = [
        "x100000000000000000000000",
        "x99999999999999999999999",
        "x",
        "X1y",
        "x1",
        "x100000000000000000000001",
    ];
    names.sort_by(|a, b| hierarchy_name_order(a, b));
    assert_eq!(
        names,
        [
            "x",
            "x1",
            "X1y",
            "x99999999999999999999999",
            "x100000000000000000000000",
            "x100000000000000000000001",
        ]
    );
}

#[test]
fn mesh_optimization_reorders_triangles_and_vertices_by_its_flags() {
    // Two quads sharing an edge with a separate triangle listed between them, which the polygon
    // order draws first. Measured: tests/projects/lightmapuvs RawOff, OptPolygons, OptVertices
    // and Off.
    let obj = "g Strip\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nv 2 0 0\nv 2 1 0\nv 5 0 0\nv 6 0 0\nv 5 1 0\n\
               f 1 2 3 4\nf 7 8 9\nf 2 5 6 3\n";
    let with = |flags: &str| {
        let text = format!("ModelImporter:\n  meshes:\n{flags}");
        import_obj("Strip.obj", obj, &text)
    };
    let raw = with("    meshOptimizationFlags: 0\n");
    let polygons = with("    meshOptimizationFlags: 1\n");
    let vertices = with("    meshOptimizationFlags: 2\n");
    let both = with("    meshOptimizationFlags: -1\n");
    let triangles = |m: &ImportedModel| -> Vec<[[f32; 3]; 3]> {
        let mesh = &m.meshes[0];
        mesh.submeshes[0]
            .chunks(3)
            .map(|t| [0, 1, 2].map(|k| mesh.positions[t[k] as usize]))
            .collect()
    };
    let first_use = |m: &ImportedModel| {
        let mut seen = Vec::new();
        for &v in &m.meshes[0].submeshes[0] {
            if !seen.contains(&v) {
                seen.push(v);
            }
        }
        seen.iter().enumerate().all(|(i, &v)| i as u32 == v)
    };
    // Polygon order alone moves triangles, not vertices; vertex order alone the reverse.
    assert_ne!(triangles(&raw), triangles(&polygons));
    assert_eq!(raw.meshes[0].positions, polygons.meshes[0].positions);
    assert_eq!(triangles(&raw), triangles(&vertices));
    assert_ne!(raw.meshes[0].positions, vertices.meshes[0].positions);
    assert!(first_use(&vertices) && first_use(&both) && !first_use(&raw));
    assert_eq!(triangles(&polygons), triangles(&both));
    // No flags in the meta is everything; the setting before the flags is the vertex order
    // alone (lightmapuvs OldOptOff and OldOptOn).
    assert_eq!(with("    isReadable: 1\n").meshes[0], both.meshes[0]);
    assert_eq!(
        with("    optimizeMeshForGPU: 0\n").meshes[0],
        polygons.meshes[0]
    );
    assert_eq!(
        with("    optimizeMeshForGPU: 1\n").meshes[0],
        both.meshes[0]
    );
}

#[test]
fn bind_pose_conversion_mirrors_and_scales() {
    let builder_settings = ModelSettings::read(&Value::Null);
    let builder = Builder {
        settings: &builder_settings,
        scale: 2.0,
        obj: false,
        name: String::new(),
        legacy: false,
        model: ImportedModel {
            name: String::new(),
            nodes: Vec::new(),
            file_order: Vec::new(),
            meshes: Vec::new(),
            materials: Vec::new(),
            animator: None,
            avatar: None,
            human_description: None,
            lod_group: None,
            scale: 2.0,
            settings: builder_settings.clone(),
            warnings: Vec::new(),
            user_properties: Vec::new(),
            animated_user_properties: Vec::new(),
            takes: Vec::new(),
            root_node_name: None,
            file_id_table: Default::default(),
            read_error: None,
            clips: Vec::new(),
        },
        unique_names: HashMap::new(),
        node_index: HashMap::new(),
        sources: Vec::new(),
        reverse_winding: false,
        baked_axes: None,
        pivots: Vec::new(),
        offsets: HashMap::new(),
        material_index: HashMap::new(),
        obj_diffuse: None,
        obj_meshes: Vec::new(),
        obj_defaults: Vec::new(),
        fbx_smoothing: Vec::new(),
        mtl: ModelImporter::default().mtl,
        rest_pose: None,
    };
    // A translation by (1, 2, 3) and a rotation of 90° about Z (x → y).
    let m = ufbx::Matrix {
        m00: 0.0,
        m10: 1.0,
        m20: 0.0,
        m01: -1.0,
        m11: 0.0,
        m21: 0.0,
        m02: 0.0,
        m12: 0.0,
        m22: 1.0,
        m03: 1.0,
        m13: 2.0,
        m23: 3.0,
    };
    let c = builder.matrix(&m);
    // Translation mirrored on X and scaled.
    assert_eq!(&c[12..], &[-2.0, 4.0, 6.0, 1.0]);
    // In the mirrored space the rotation is about Z the other way: x → -y.
    assert_eq!(&c[0..3], &[0.0, -1.0, 0.0]);
    assert_eq!(&c[4..7], &[1.0, 0.0, 0.0]);
}

#[test]
fn unlisted_ids_are_unitys_hash_of_class_and_name() {
    use crate::meta::hashed_file_id;
    // Measured on the 6000.0 Editor (fileIdsGeneration 1 models: the root's objects; a material).
    assert_eq!(
        hashed_file_id("GameObject", ROOT_NODE_NAME, 0),
        -927_199_367_670_048_503
    );
    assert_eq!(
        hashed_file_id("Transform", ROOT_NODE_NAME, 0),
        -4_216_859_302_048_453_862
    );
    assert_eq!(
        hashed_file_id("MeshFilter", ROOT_NODE_NAME, 0),
        -5_178_661_895_559_278_292
    );
    assert_eq!(
        hashed_file_id("MeshRenderer", ROOT_NODE_NAME, 0),
        -1_504_981_713_932_161_579
    );
    assert_eq!(
        hashed_file_id("Material", "No Name", 0),
        670_224_309_865_224_971
    );
}

/// An ASCII FBX 7.4 with three nodes under the root: `Pivoted`, a triangle around (-50, 10, 0)
/// cm with its pivots there and `Lcl Translation` (50, -10, 0), `Unindexed`, the same without
/// `DefaultAttributeIndex`, and `Plain` beside them.
const PIVOTED_FBX: &str = r#"; FBX 7.4.0 project file
FBXHeaderExtension:  {
	FBXHeaderVersion: 1003
	FBXVersion: 7400
}
GlobalSettings:  {
	Version: 1000
	Properties70:  {
		P: "UpAxis", "int", "Integer", "",1
		P: "UpAxisSign", "int", "Integer", "",1
		P: "FrontAxis", "int", "Integer", "",2
		P: "FrontAxisSign", "int", "Integer", "",1
		P: "CoordAxis", "int", "Integer", "",0
		P: "CoordAxisSign", "int", "Integer", "",1
		P: "UnitScaleFactor", "double", "Number", "",1
	}
}
Objects:  {
	Geometry: 100, "Geometry::Pivoted", "Mesh" {
		Vertices: *9 {
			a: -51,9,0,-49,9,0,-50,11,0
		}
		PolygonVertexIndex: *3 {
			a: 0,1,-3
		}
	}
	Model: 200, "Model::Pivoted", "Mesh" {
		Version: 232
		Properties70:  {
			P: "RotationPivot", "Vector3D", "Vector", "",-50,10,0
			P: "ScalingPivot", "Vector3D", "Vector", "",-50,10,0
			P: "Lcl Translation", "Lcl Translation", "", "A",50,-10,0
			P: "DefaultAttributeIndex", "int", "Integer", "",0
		}
	}
	Geometry: 102, "Geometry::Unindexed", "Mesh" {
		Vertices: *9 {
			a: -51,9,0,-49,9,0,-50,11,0
		}
		PolygonVertexIndex: *3 {
			a: 0,1,-3
		}
	}
	Model: 202, "Model::Unindexed", "Mesh" {
		Version: 232
		Properties70:  {
			P: "RotationPivot", "Vector3D", "Vector", "",-50,10,0
			P: "ScalingPivot", "Vector3D", "Vector", "",-50,10,0
			P: "Lcl Translation", "Lcl Translation", "", "A",50,-10,0
		}
	}
	Geometry: 101, "Geometry::Plain", "Mesh" {
		Vertices: *9 {
			a: 1,0,0,2,0,0,1,1,0
		}
		PolygonVertexIndex: *3 {
			a: 0,1,-3
		}
	}
	Model: 201, "Model::Plain", "Mesh" {
		Version: 232
		Properties70:  {
			P: "Lcl Translation", "Lcl Translation", "", "A",0,5,0
		}
	}
}
Connections:  {
	C: "OO",200,0
	C: "OO",100,200
	C: "OO",201,0
	C: "OO",101,201
	C: "OO",202,0
	C: "OO",102,202
}
"#;

#[test]
fn a_node_moves_to_its_pivot_and_its_mesh_by_the_opposite() {
    // As in tests/projects/modelaxis (Pivots set, 6000.0.71f1): the node at local zero, its mesh
    // centred on the pivot. A node without pivots keeps its translation and vertices. Without
    // an attribute index the node still moves, but the mesh keeps its file vertices.
    let model = ModelImporter::default()
        .import(
            Path::new("Pivoted.fbx"),
            PIVOTED_FBX.as_bytes(),
            &Value::Null,
        )
        .unwrap();
    let node = |name: &str| model.nodes.iter().find(|n| n.name == name).unwrap();
    let centre = |name: &str| {
        let m = model.meshes.iter().find(|m| m.name == name).unwrap();
        let n = m.positions.len() as f32;
        (0..3)
            .map(|k| m.positions.iter().map(|p| p[k]).sum::<f32>() / n)
            .collect::<Vec<_>>()
    };
    let near = |a: &[f32], b: &[f32]| a.iter().zip(b).all(|(x, y)| (x - y).abs() < 1e-4);
    // Centimetres to metres, mirrored on X.
    assert!(
        near(&node("Pivoted").position, &[0.0, 0.0, 0.0]),
        "{:?}",
        node("Pivoted").position
    );
    let pivoted = centre("Pivoted");
    assert!(near(&pivoted[..2], &[0.0, -0.00333]), "{pivoted:?}");
    assert!(
        near(&node("Plain").position, &[0.0, 0.05, 0.0]),
        "{:?}",
        node("Plain").position
    );
    let plain = centre("Plain");
    assert!(near(&plain[..2], &[-0.01333, 0.00333]), "{plain:?}");
    assert!(near(&node("Unindexed").position, &[0.0, 0.0, 0.0]));
    let unindexed = centre("Unindexed");
    assert!(near(&unindexed[..2], &[0.5, 0.09667]), "{unindexed:?}");
}

#[test]
fn lod_levels_come_from_case_sensitive_suffixes() {
    assert_eq!(lod_level("Tree_LOD0"), Some(0));
    assert_eq!(lod_level("Gap_LOD12"), Some(12));
    assert_eq!(lod_level("Stone_lod0"), None);
    assert_eq!(lod_level("Plain"), None);
    assert_eq!(lod_level("Tree_LOD"), None);
    assert_eq!(lod_level("Tree_LOD1a"), None);
}

#[test]
fn omitted_settings_take_the_defaults_of_the_meta_version() {
    let current = ModelSettings::read(&meta("ModelImporter:\n  serializedVersion: 22200\n"));
    assert_eq!(current.material_import, MaterialImportMode::Description);
    assert_eq!(current.material_location, MaterialLocation::InPrefab);
    assert_eq!(current.avatar_setup, 0);
    let old = ModelSettings::read(&meta("ModelImporter:\n  serializedVersion: 19\n"));
    assert_eq!(old.material_import, MaterialImportMode::Legacy);
    assert_eq!(old.material_location, MaterialLocation::External);
    assert_eq!(old.avatar_setup, 0);
    let old_copy0 = ModelSettings::read(&meta(
        "ModelImporter:\n  serializedVersion: 19\n  copyAvatar: 0\n",
    ));
    assert_eq!(old_copy0.avatar_setup, 1);
    let old_copy1 = ModelSettings::read(&meta(
        "ModelImporter:\n  serializedVersion: 19\n  copyAvatar: 1\n",
    ));
    assert_eq!(old_copy1.avatar_setup, 2);
}

#[test]
fn clip_frames_start_and_end_off_the_take_frames() {
    let fps = 24.0;
    let times = frame_times(4.5 / fps, 7.5 / fps, fps);
    let frames: Vec<f64> = times
        .iter()
        .map(|t| (t * fps * 100.0).round() / 100.0)
        .collect();
    assert_eq!(frames, vec![4.5, 5.0, 6.0, 7.0, 7.5]);
    let whole = frame_times(0.0, 2.0 / fps, fps);
    assert_eq!(whole.len(), 3);
}

#[test]
fn reads_clip_masks_curves_and_references() {
    let item = meta(
        r#"name: Walk
takeName: Take 001
internalID: -623603649343465320
firstFrame: 6
lastFrame: 30
hasAdditiveReferencePose: 1
additiveReferencePoseFrame: 18
mirror: 1
keepOriginalPositionY: 0
curves:
- name: Speed
  curve:
    serializedVersion: 2
    curve:
    - serializedVersion: 3
      time: 0.5
      value: 2
      inSlope: 4
      outSlope: -2
      tangentMode: 0
      weightedMode: 0
      inWeight: 0
      outWeight: 0
    preInfinity: 2
    postInfinity: 1
transformMask:
- path: 
  weight: 1
- path: Hips/Spine
  weight: 0
maskType: 0
"#,
    );
    let range = ClipRange::read(&item);
    assert_eq!(range.internal_id, Some(-623603649343465320));
    assert_eq!(range.take, "Take 001");
    assert!(range.has_additive_reference);
    assert_eq!(range.additive_frame, Some(18.0));
    assert!(range.settings.mirror && !range.settings.keep_original_position_y);
    assert_eq!(range.parameters[0].name, "Speed");
    assert_eq!(range.parameters[0].keys[0].out_slope, -2.0);
    assert_eq!(range.parameters[0].post_infinity, 1);
    assert!(range.mask.keeps(""));
    assert!(!range.mask.keeps("Hips/Spine"));
    // Not listed while the mask lists others: left out.
    assert!(!range.mask.keeps("Hips"));
    let none = ClipRange::read(&meta(
        "name: A\nmaskType: 3\ntransformMask:\n- path: A\n  weight: 0\n",
    ));
    assert!(none.mask.keeps("A"));
}

#[test]
fn triangles_and_quads_split_like_unity() {
    // A kite whose short diagonal is 1-3: Unity still splits at 0-2 of the reversed corners,
    // giving (c0, c3, c2) and (c0, c2, c1) (measured: tests/projects/lightmapuvs).
    let obj = "o Kite\nv 0 0 0\nv 1 0 0\nv 3 3 0\nv 0 1 0\nv 5 0 0\nv 6 0 0\nv 5 1 0\nf 1 2 3 4\nf 5 6 7\n";
    let model = import_obj("Kite.obj", obj, NO_OPTIMIZATION);
    let mesh = &model.meshes[0];
    // Mirrored on X; vertices in control point order (an OBJ's first-use order).
    assert_eq!(
        mesh.positions,
        vec![
            [-0.0, 0.0, 0.0],
            [-1.0, 0.0, 0.0],
            [-3.0, 3.0, 0.0],
            [-0.0, 1.0, 0.0],
            [-5.0, 0.0, 0.0],
            [-6.0, 0.0, 0.0],
            [-5.0, 1.0, 0.0],
        ]
    );
    assert_eq!(mesh.submeshes, vec![vec![0, 3, 2, 0, 2, 1, 4, 6, 5]]);
}

#[test]
fn lightmap_uvs_read_their_settings_and_replace_uv2() {
    let obj = "o Quad\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nvt 0 0\nvt 1 0\nvt 1 1\nvt 0 1\nf 1/1 2/2 3/3 4/4\n";
    let on = meta(
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    generateSecondaryUV: 1\n    secondaryUVHardAngle: 30\n    secondaryUVMarginMethod: 1\n    secondaryUVMinLightmapResolution: 10\n",
    );
    let settings = ModelSettings::read(&on).secondary_uv.unwrap();
    assert_eq!(settings.hard_angle, 30.0);
    assert_eq!(
        (settings.angle_distortion, settings.area_distortion),
        (8.0, 15.0)
    );
    assert_eq!(settings.margin_method, 1);
    assert_eq!(settings.min_lightmap_resolution, 10.0);
    let model = ModelImporter::default()
        .import(Path::new("Quad.obj"), obj.as_bytes(), &on)
        .unwrap();
    assert!(model.warnings.is_empty(), "{:?}", model.warnings);
    let mesh = &model.meshes[0];
    assert_eq!(mesh.uvs.len(), 2);
    assert_eq!(mesh.uvs[1].len(), mesh.positions.len());
    // One chart filling the square up to the margin.
    for uv in &mesh.uvs[1] {
        assert!(
            (0.0..=1.0).contains(&uv[0]) && (0.0..=1.0).contains(&uv[1]),
            "{uv:?}"
        );
    }
    let unwelded =
        meta("ModelImporter:\n  meshes:\n    generateSecondaryUV: 1\n    weldVertices: 0\n");
    let model = ModelImporter::default()
        .import(Path::new("Quad.obj"), obj.as_bytes(), &unwelded)
        .unwrap();
    // Without welding the mesh is unwrapped as well (lightmapuvs NoWeld).
    assert!(model.warnings.is_empty(), "{:?}", model.warnings);
    assert_eq!(model.meshes[0].uvs.len(), 2);
    assert_eq!(
        model.meshes[0].uvs[1].len(),
        model.meshes[0].positions.len()
    );
    let off = meta("ModelImporter:\n  meshes:\n    generateSecondaryUV: 0\n");
    assert!(ModelSettings::read(&off).secondary_uv.is_none());
    let model = ModelImporter::default()
        .import(Path::new("Quad.obj"), obj.as_bytes(), &off)
        .unwrap();
    assert_eq!(model.meshes[0].uvs.len(), 1);
}

#[test]
fn lightmap_uvs_unwrap_polygons_of_more_than_four_corners() {
    let obj = "o Pentagon\nv 0 0 0\nv 1 0 0\nv 1.3 1 0\nv 0.5 1.6 0\nv -0.3 1 0\nf 1 2 3 4 5\n";
    let on =
        meta("ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    generateSecondaryUV: 1\n");
    let model = ModelImporter::default()
        .import(Path::new("Pentagon.obj"), obj.as_bytes(), &on)
        .unwrap();
    assert!(model.warnings.is_empty(), "{:?}", model.warnings);
    let mesh = &model.meshes[0];
    assert_eq!(mesh.submeshes[0].len(), 9);
    assert_eq!(mesh.uvs[1].len(), mesh.positions.len());
    assert!(
        mesh.uvs[1]
            .iter()
            .flatten()
            .all(|v| v.is_finite() && (0.0..=1.0).contains(v))
    );
}

#[test]
fn lightmap_uvs_unwrap_parts_of_more_than_a_hundred_triangles() {
    // A connected part of more than a hundred triangles (a 10×6 grid of quads).
    let mut obj = String::from("o Grid\n");
    for y in 0..7 {
        for x in 0..11 {
            obj += &format!("v {x} {y} 0\n");
        }
    }
    for y in 0..6 {
        for x in 0..10 {
            let a = y * 11 + x + 1;
            obj += &format!("f {} {} {} {}\n", a, a + 1, a + 12, a + 11);
        }
    }
    let on =
        meta("ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    generateSecondaryUV: 1\n");
    let model = ModelImporter::default()
        .import(Path::new("Grid.obj"), obj.as_bytes(), &on)
        .unwrap();
    assert!(
        !model.warnings.iter().any(|w| w.contains("lightmap UVs")),
        "{:?}",
        model.warnings
    );
    let mesh = &model.meshes[0];
    assert_eq!(mesh.uvs.len(), 2);
    for uv in &mesh.uvs[1] {
        assert!(
            (0.0..=1.0).contains(&uv[0]) && (0.0..=1.0).contains(&uv[1]),
            "{uv:?}"
        );
    }
}

#[test]
fn lightmap_uvs_are_generated_for_meshes_with_zero_area_and_stacked_faces() {
    // A quad, a triangle of three collinear corners on its top edge, and a third face on the
    // quad's right edge (an edge of three faces).
    let obj = "o Rough\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nv 0.3 1 0\nv 1.5 0 0.8\nv 1.5 1 0.8\n\
               v 1.5 0 -0.8\nv 1.5 1 -0.8\n\
               f 1 2 3 4\nf 4 3 5\nf 2 6 7 3\nf 2 8 9 3\n";
    let on = "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    generateSecondaryUV: 1\n";
    let model = import_obj("Rough.obj", obj, on);
    assert!(
        !model.warnings.iter().any(|w| w.contains("lightmap UVs")),
        "{:?}",
        model.warnings
    );
    let mesh = &model.meshes[0];
    // The zero-area triangle stays in the mesh.
    assert_eq!(mesh.submeshes[0].len(), 3 * 7);
    assert_eq!(mesh.uvs.len(), 2);
    assert_eq!(mesh.uvs[1].len(), mesh.positions.len());
    assert!(
        mesh.uvs[1]
            .iter()
            .flatten()
            .all(|v| v.is_finite() && (0.0..=1.0).contains(v))
    );

    // Nothing but zero-area faces: the unwrap has no triangle left and the mesh is imported
    // empty; without generated lightmap UVs the same faces stay.
    let obj = "o Flat\nv 0 0 0\nv 1 0 0\nv 2 0 0\nv 3 0 0\nf 1 2 3\nf 2 3 4\n";
    let model = import_obj("Flat.obj", obj, on);
    assert!(
        model
            .warnings
            .iter()
            .any(|w| w.contains("the mesh is imported empty")),
        "{:?}",
        model.warnings
    );
    let mesh = &model.meshes[0];
    assert_eq!(mesh.submeshes, vec![Vec::<u32>::new()]);
    assert!(mesh.positions.is_empty() && mesh.normals.is_empty());
    assert!(mesh.uvs.iter().all(|uv| uv.is_empty()));
    let off = "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    generateSecondaryUV: 0\n";
    let model = import_obj("Flat.obj", obj, off);
    assert_eq!(model.meshes[0].submeshes[0].len(), 6);
    assert!(model.warnings.is_empty(), "{:?}", model.warnings);
}

#[test]
fn lightmap_uvs_of_unwelded_points_at_one_position() {
    // Two triangles of a quad that name their shared corners through separate points: without
    // welding the mesh keeps six vertices, and the unwrap still joins the triangles into one
    // chart (their UV2 agree along the shared edge).
    let obj = "g Split\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 0 0\nv 1 1 0\nv 0 1 0\nf 1 2 3\nf 4 5 6\n";
    let text = |weld: u8| {
        format!(
            "ModelImporter:\n  meshes:\n    generateSecondaryUV: 1\n    weldVertices: {weld}\n    \
             meshOptimizationFlags: 0\n"
        )
    };
    let unwelded = import_obj("Split.obj", obj, &text(0));
    let welded = import_obj("Split.obj", obj, &text(1));
    assert!(unwelded.warnings.is_empty(), "{:?}", unwelded.warnings);
    let (a, b) = (&unwelded.meshes[0], &welded.meshes[0]);
    assert_eq!((a.positions.len(), b.positions.len()), (6, 4));
    let uv2_at = |mesh: &ModelMesh, position: [f32; 3]| -> Vec<[f32; 2]> {
        let mut uvs: Vec<[f32; 2]> = mesh
            .positions
            .iter()
            .zip(&mesh.uvs[1])
            .filter(|(p, _)| **p == position)
            .map(|(_, uv)| *uv)
            .collect();
        uvs.dedup();
        uvs
    };
    for corner in [[-0.0, 0.0, 0.0], [-1.0, 1.0, 0.0]] {
        // Both copies of a shared corner have one UV2, the welded mesh's.
        assert_eq!(uv2_at(a, corner).len(), 1, "{corner:?}");
        assert_eq!(uv2_at(a, corner), uv2_at(b, corner));
    }
}

#[test]
fn a_mesh_the_unwrap_cannot_take_keeps_its_faces_and_warns() {
    // A coordinate beyond the float range: the unwrap is not attempted, nothing else changes.
    let obj = "g Far\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 1e39 1 0\nf 1 2 3\nf 1 3 4\n";
    let on = "ModelImporter:\n  meshes:\n    generateSecondaryUV: 1\n";
    let off = "ModelImporter:\n  meshes:\n    generateSecondaryUV: 0\n";
    let (with, without) = (
        import_obj("Far.obj", obj, on),
        import_obj("Far.obj", obj, off),
    );
    assert!(
        with.warnings
            .iter()
            .any(|w| w.contains("lightmap UVs are not generated") && w.contains("not finite")),
        "{:?}",
        with.warnings
    );
    assert_eq!(with.meshes[0].submeshes, without.meshes[0].submeshes);
    assert_eq!(with.meshes[0].submeshes[0].len(), 6);
    assert_eq!(with.meshes[0].uvs, without.meshes[0].uvs);
}

#[test]
fn weld_vertices_can_preserve_coincident_authored_points() {
    // The Model tab documents that disabling welding preserves distinct source vertices.
    let obj =
        b"o Doubled\nv 0 0 0\nv 1 0 0\nv 0 1 0\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\nf 4 5 6\n";
    let settings = |enabled| {
        meta(&format!(
            "ModelImporter:\n  meshes:\n    weldVertices: {enabled}\n"
        ))
    };
    let welded = ModelImporter::default()
        .import(Path::new("Doubled.obj"), obj, &settings(1))
        .unwrap();
    let separate = ModelImporter::default()
        .import(Path::new("Doubled.obj"), obj, &settings(0))
        .unwrap();
    assert_eq!(welded.meshes[0].positions.len(), 3);
    assert_eq!(separate.meshes[0].positions.len(), 6);
}

fn import_obj(name: &str, obj: &str, meta_text: &str) -> ImportedModel {
    ModelImporter::default()
        .import(Path::new(name), obj.as_bytes(), &meta(meta_text))
        .unwrap()
}

const NO_OPTIMIZATION: &str = "ModelImporter:\n  meshes:\n    meshOptimizationFlags: 0\n";

#[test]
fn a_quad_collapsing_after_welding_keeps_its_valid_triangle() {
    // Corners 2 and 3 share a position: the quad becomes the triangle of its first three.
    let obj = "o Collapsed\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 1 1 0\nf 1 2 3 4\n";
    let model = import_obj("Collapsed.obj", obj, NO_OPTIMIZATION);
    assert_eq!(model.meshes[0].submeshes, vec![vec![0, 2, 1]]);
    // The same with the corner itself repeated, as some exporters write it.
    let obj = "o Repeated\nv 0 0 0\nv 1 0 0\nv 1 1 0\nf 1 2 3 3\n";
    let model = import_obj("Repeated.obj", obj, NO_OPTIMIZATION);
    assert_eq!(model.meshes[0].submeshes, vec![vec![0, 2, 1]]);
}

#[test]
fn faces_folded_by_welding_are_dropped_and_zero_area_faces_kept() {
    // A quad whose second and fourth corners weld, a triangle with two welded corners, and a
    // triangle and quad of collinear but distinct corners (measured: lightmapuvs WeldDiag,
    // WeldTri, FlatTri, FlatQuad).
    let obj = "o Faces\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nv 1 2 0\nv 1 1 0\nv 2 0 0\n\
               v 3 0 0\nv 4 0 0\nv 5 0 0\n\
               f 1 2 3 4\nf 4 3 5 6\nf 3 5 6\nf 7 8 9\nf 7 8 9 10\n";
    let model = import_obj("Faces.obj", obj, NO_OPTIMIZATION);
    let mesh = &model.meshes[0];
    let triangles: Vec<_> = mesh.submeshes[0].chunks(3).collect();
    // The base quad, then the collinear triangle and quad; nothing of the folded faces.
    assert_eq!(triangles.len(), 2 + 1 + 2, "{triangles:?}");
    // Ten control points, one welded; the folded quad's own point (1, 2) keeps an unused
    // vertex with mesh optimization off.
    assert_eq!(mesh.positions.len(), 9);
    let unused: Vec<_> = (0..9)
        .filter(|&v| mesh.normals[v] == UNUSED_VERTEX_NORMAL)
        .collect();
    assert_eq!(unused.len(), 1);
    assert_eq!(mesh.positions[unused[0]], [-1.0, 2.0, 0.0]);
}

#[test]
fn unused_points_keep_vertices_only_without_vertex_optimization() {
    // A pentagon of collinear corners has no triangles (lightmapuvs FlatPoly).
    let obj = "o Flat\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nv 0.25 1 0\nv 0.5 1 0\nv 0.75 1 0\n\
               f 1 2 3 4\nf 4 5 6 7 3\n";
    let raw = import_obj("Flat.obj", obj, NO_OPTIMIZATION);
    let mesh = &raw.meshes[0];
    assert_eq!(mesh.submeshes[0].len(), 6);
    assert_eq!(mesh.positions.len(), 7);
    assert_eq!(mesh.normals[4..], [UNUSED_VERTEX_NORMAL; 3]);
    assert_eq!(
        mesh.uvs.iter().map(|uv| uv.len()).collect::<Vec<_>>(),
        vec![7; mesh.uvs.len()]
    );
    let optimized = import_obj("Flat.obj", obj, "");
    assert_eq!(optimized.meshes[0].positions.len(), 4);
}

#[test]
fn polygons_with_coincident_corners_import() {
    // A square with a square hole bridged into one polygon, reusing its bridge corners: the
    // sweep merges them (lightmapuvs BridgeObj: eight triangles over eight vertices).
    let obj = "o Bridge\nv 0 0 0\nv 2 0 0\nv 2 2 0\nv 0 2 0\n\
               v 0.5 0.5 0\nv 0.5 1.5 0\nv 1.5 1.5 0\nv 1.5 0.5 0\nf 1 2 3 4 1 5 6 7 8 5\n";
    let model = import_obj("Bridge.obj", obj, NO_OPTIMIZATION);
    let mesh = &model.meshes[0];
    assert_eq!(mesh.positions.len(), 8);
    assert_eq!(mesh.submeshes[0].len(), 3 * 8);
    assert!(model.warnings.is_empty(), "{:?}", model.warnings);
}

#[test]
fn crossing_polygons_are_discarded_with_a_warning() {
    // A pentagram beside a valid quad: only the quad stays (lightmapuvs Cross).
    let mut obj = String::from("o Cross\nv 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\n");
    for k in 0..5 {
        let a = 4.0 * std::f32::consts::PI * k as f32 / 5.0;
        obj += &format!("v {} {} 0\n", 3.0 + a.sin(), a.cos());
    }
    obj += "f 1 2 3 4\nf 5 6 7 8 9\n";
    let model = import_obj("Cross.obj", &obj, NO_OPTIMIZATION);
    assert_eq!(model.meshes[0].submeshes[0].len(), 6);
    assert!(
        model
            .warnings
            .iter()
            .any(|w| w.contains("self-intersecting")),
        "{:?}",
        model.warnings
    );
}

fn assert_group_normals_match_reference(imported: &ImportedModel) {
    let reference = std::fs::read_to_string(
        Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/lightmapuvs/Reference/unity-6000.0.71f1.jsonl"),
    )
    .unwrap();
    let row: serde_json::Value = reference
        .lines()
        .map(|l| serde_json::from_str::<serde_json::Value>(l).unwrap())
        .find(|r| r["variant"] == "NormGroups" && r["mesh"] == "Groups/0")
        .unwrap();
    let mesh = &imported.meshes[0];
    let positions: Vec<[f32; 3]> = serde_json::from_value(row["vertices"].clone()).unwrap();
    let normals: Vec<[f32; 3]> = serde_json::from_value(row["normals"].clone()).unwrap();
    let indices: Vec<Vec<u32>> = serde_json::from_value(row["subMeshes"].clone()).unwrap();
    assert_eq!(mesh.positions, positions);
    assert_eq!(mesh.submeshes, indices);
    assert_eq!(mesh.normals.len(), normals.len());
    for (actual, expected) in mesh.normals.iter().zip(normals) {
        for i in 0..3 {
            assert!(
                (actual[i] - expected[i]).abs() <= 1.8e-7,
                "{actual:?} != {expected:?}"
            );
        }
    }
}

#[test]
fn fbx_group_normals_match_the_editor_reference() {
    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/lightmapuvs/Sources/Normals/Groups.fbx");
    let settings = meta(
        "ModelImporter:\n  meshes:\n    meshOptimizationFlags: 0\n  tangentSpace:\n    normalImportMode: 1\n    normalSmoothingSource: 1\n",
    );
    let imported = ModelImporter::default()
        .import(&source, &std::fs::read(&source).unwrap(), &settings)
        .unwrap();
    assert_group_normals_match_reference(&imported);
    assert!(
        !imported.warnings.iter().any(|w| w.contains("smoothing")),
        "{:?}",
        imported.warnings
    );
}

#[test]
fn edge_smoothing_with_unenclosed_sharp_edges_matches_the_editor_reference() {
    // Blender "mark sharp" edges that end inside the surface (Slit) and a sharp seam beside
    // enclosing cap rims (Seam), in every calculated-normal variant.
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/lightmapuvs");
    let reference =
        std::fs::read_to_string(root.join("Reference/unity-6000.0.71f1.jsonl")).unwrap();
    let rows: Vec<serde_json::Value> = reference
        .lines()
        .map(|l| serde_json::from_str(l).unwrap())
        .collect();
    for name in ["Edges", "Slit", "Seam"] {
        for variant in [
            "NormCalc",
            "NormGroups",
            "NormAngle",
            "NormArea",
            "NormUnweighted",
        ] {
            let source = root.join(format!("Assets/Resources/{variant}/{name}.fbx"));
            let meta = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
            let model = ModelImporter::default()
                .import(&source, &std::fs::read(&source).unwrap(), &meta)
                .unwrap();
            let row = rows
                .iter()
                .find(|r| r["variant"] == variant && r["mesh"] == format!("{name}/0"))
                .unwrap();
            let normals: Vec<[f32; 3]> = serde_json::from_value(row["normals"].clone()).unwrap();
            let indices: Vec<Vec<u32>> = serde_json::from_value(row["subMeshes"].clone()).unwrap();
            let mesh = &model.meshes[0];
            assert_eq!(mesh.submeshes, indices, "{variant}/{name}");
            assert_eq!(mesh.normals.len(), normals.len(), "{variant}/{name}");
            for (actual, expected) in mesh.normals.iter().zip(&normals) {
                for i in 0..3 {
                    assert!(
                        (actual[i] - expected[i]).abs() <= 1.8e-7,
                        "{variant}/{name}: {actual:?} != {expected:?}"
                    );
                }
            }
        }
    }
}

#[test]
fn unwelded_points_keep_the_group_normals() {
    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/lightmapuvs/Sources/Normals/Groups.fbx");
    let settings = meta(
        "ModelImporter:\n  meshes:\n    meshOptimizationFlags: 0\n    generateSecondaryUV: 0\n    weldVertices: 0\n  tangentSpace:\n    normalImportMode: 1\n    normalSmoothingSource: 1\n",
    );
    let imported = ModelImporter::default()
        .import(&source, &std::fs::read(&source).unwrap(), &settings)
        .unwrap();
    assert!(imported.warnings.is_empty(), "{:?}", imported.warnings);
    assert_group_normals_match_reference(&imported);
}

#[test]
fn obj_material_cache_tracks_library_content_and_missing_inputs() {
    use crate::cache::{AssetCache, Outcome};
    let root = std::env::var_os("XDG_CACHE_HOME")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(|| {
            std::path::PathBuf::from(std::env::var_os("HOME").unwrap()).join(".cache")
        })
        .join("unbound/validation")
        .join(format!("obj-cache-{}", std::process::id()));
    std::fs::create_dir_all(&root).unwrap();
    let source = root.join("Shape.obj");
    let library = root.join("color library.mtl");
    std::fs::write(&source, "mtllib color library.mtl # authored library\no Face\nv 0 0 0\nv 1 0 0\nv 0 1 0\nusemtl Paint\nf 1 2 3\n").unwrap();
    let cache = AssetCache::new(root.join("cache"));
    let load = || {
        cache.get_or_import_traced(
            &ModelImporter::default(),
            &source,
            &source.with_extension("obj.meta"),
        )
    };
    std::fs::write(&library, "newmtl Paint\nKd 0.2 0.4 0.8\nd 0.25\nTr 0.8\n").unwrap();
    let (model, outcome) = load().unwrap();
    assert_eq!(outcome, Outcome::Imported);
    assert_eq!(
        model.materials[0].description.vector("DiffuseColor"),
        Some([0.2, 0.4, 0.8, 1.0])
    );
    assert_eq!(
        model.materials[0].description.float("TransparencyFactor"),
        Some(0.75)
    );
    assert_eq!(load().unwrap().1, Outcome::Hit);
    std::fs::write(&library, "newmtl Paint\nKd 1 0 0\nTr 0.2\n").unwrap();
    let (model, outcome) = load().unwrap();
    assert_eq!(outcome, Outcome::Imported);
    assert_eq!(
        model.materials[0].description.vector("DiffuseColor"),
        Some([1.0, 0.0, 0.0, 1.0])
    );
    assert_eq!(
        model.materials[0].description.float("TransparencyFactor"),
        Some(0.2)
    );
    std::fs::remove_file(&library).unwrap();
    // A missing library drops the bindings (tests/projects/objmissingmtl): the face takes the
    // group's default material, not the cached colors.
    let (model, outcome) = load().unwrap();
    assert_eq!(
        outcome,
        Outcome::Imported,
        "missing authored MTL must not reuse the cached colors"
    );
    assert_eq!(
        model
            .materials
            .iter()
            .map(|m| m.name.as_str())
            .collect::<Vec<_>>(),
        ["defaultMat"]
    );
    assert_eq!(
        model.materials[0].description.vector("DiffuseColor"),
        Some([0.8, 0.8, 0.8, 1.0])
    );
    std::fs::write(&library, "newmtl Paint\nmap_Kd Tint.png\n").unwrap();
    let material = &load().unwrap().0.materials[0].description;
    assert!(
        material
            .texture("DiffuseColor")
            .unwrap()
            .relative_path
            .ends_with("Tint.png"),
        "{material:?}"
    );
    let mut obj = std::fs::read_to_string(&source).unwrap();
    obj.push_str("usemtl Other\nf 1 3 2\n");
    std::fs::write(&source, obj).unwrap();
    std::fs::write(
        &library,
        "newmtl Paint\nmap_Kd A.png\nnewmtl Other\nmap_Kd B.png\n",
    )
    .unwrap();
    assert!(
        load()
            .unwrap_err()
            .to_string()
            .contains("multiple diffuse texture maps")
    );
    let bytes = std::fs::read(&source).unwrap();
    let disabled = ModelImporter::default()
        .import(
            &source,
            &bytes,
            &meta("ModelImporter:\n  materials:\n    materialImportMode: 0\n"),
        )
        .unwrap();
    assert_eq!(disabled.meshes[0].submeshes.len(), 2);
    let remap_meta = |names: &[&str]| {
        let mut text =
            "ModelImporter:\n  materials:\n    materialImportMode: 2\n  externalObjects:\n"
                .to_string();
        for name in names {
            text.push_str(&format!("  - first:\n      type: UnityEngine:Material\n      name: {name}\n    second: {{fileID: 2100000, guid: 286abb58d380806380ef7374c960f5c6, type: 2}}\n"));
        }
        meta(&text)
    };
    let remapped = ModelImporter::default()
        .import(&source, &bytes, &remap_meta(&["Paint", "Other"]))
        .unwrap();
    assert_eq!(remapped.meshes[0].submeshes, disabled.meshes[0].submeshes);
    assert!(remapped.materials.iter().all(|material| {
        material
            .remap
            .as_ref()
            .is_some_and(|reference| !reference.is_null())
    }));
    assert!(
        ModelImporter::default()
            .import(&source, &bytes, &remap_meta(&["Paint"]))
            .unwrap_err()
            .to_string()
            .contains("multiple diffuse texture maps")
    );
    drop(cache);
    std::fs::remove_dir_all(root).unwrap();
}

#[test]
fn baked_axis_conversion_imports_deformers_and_animation() {
    let root = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelimport/Assets/Models");
    let settings = meta("ModelImporter:\n  meshes:\n    bakeAxisConversion: 1\n");
    assert!(ModelSettings::read(&settings).bake_axis_conversion);
    assert!(!ModelSettings::read(&Value::Null).bake_axis_conversion);
    for filename in ["Animated.fbx", "Skinned.fbx"] {
        let source = root.join(filename);
        let bytes = std::fs::read(&source).unwrap();
        let imported = ModelImporter::default()
            .import(&source, &bytes, &settings)
            .unwrap_or_else(|e| panic!("{filename}: {e}"));
        assert!(!imported.nodes.is_empty(), "{filename}: expected nodes");
    }

    // Verify Z-up baked vs unbaked skinned+blendshape+animated fixture imports cleanly
    // with distinct baked transforms, bind poses, blend shape deltas, and animation curves.
    let probe_root = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelbakeaxis/Assets/Resources/Models");
    let load_probe = |name: &str| {
        let fbx = probe_root.join(format!("{name}.fbx"));
        let meta_text =
            std::fs::read_to_string(probe_root.join(format!("{name}.fbx.meta"))).unwrap();
        let bytes = std::fs::read(&fbx).unwrap();
        ModelImporter::default()
            .import(&fbx, &bytes, &meta(&meta_text))
            .unwrap_or_else(|e| panic!("{name}: {e}"))
    };
    let unbaked = load_probe("ZupRh_Unbaked");
    let baked = load_probe("ZupRh_Baked");
    assert!(!baked.meshes[0].bind_poses.is_empty());
    assert!(!baked.meshes[0].blend_shapes.is_empty());
    assert!(!baked.clips.is_empty());
    assert_ne!(
        unbaked.meshes[0].bind_poses[0],
        baked.meshes[0].bind_poses[0]
    );
    assert_ne!(
        unbaked.meshes[0].blend_shapes[0].frames[1].vertices,
        baked.meshes[0].blend_shapes[0].frames[1].vertices
    );
    assert_ne!(
        unbaked.clips[0].curves[0].positions,
        baked.clips[0].curves[0].positions
    );

    // Blend shape tangents are omitted when blendShapeNormalImportMode is None, and calculated
    // from unsplit faces when blendShapeNormalImportMode is Calculate.
    assert!(baked.meshes[0].blend_shapes[0].frames[0].normals.is_empty());
    assert!(
        baked.meshes[0].blend_shapes[0].frames[0]
            .tangents
            .is_empty()
    );
    let shape_norm = load_probe("ZupRh_ShapeNorm_Baked");
    assert!(
        !shape_norm.meshes[0].blend_shapes[0].frames[0]
            .normals
            .is_empty()
    );
    assert!(
        !shape_norm.meshes[0].blend_shapes[0].frames[0]
            .tangents
            .is_empty()
    );

    // Imported blend shape normals (blendShapeNormalImportMode=Import) normalize base + delta
    // before subtracting the base normal (matches Unity 6000.0.71f1, tests/projects/modelbakeaxis).
    let shape_import = load_probe("ZupRh_ShapeImport_Baked");
    let si_mesh = &shape_import.meshes[0];
    let si_frame0 = &si_mesh.blend_shapes[0].frames[0];
    assert_eq!(si_frame0.normals.len(), si_mesh.normals.len());
    for (b, d) in si_mesh.normals.iter().zip(&si_frame0.normals) {
        let s = [b[0] + d[0], b[1] + d[1], b[2] + d[2]];
        let len = (s[0] * s[0] + s[1] * s[1] + s[2] * s[2]).sqrt();
        assert!((len - 1.0).abs() < 1e-5, "shaped normal not unit: {s:?}");
    }

    // Under axis-permuting Bake Axis Conversion (Z-up -> Y-up), rotation-order/pivot conversion
    // replaces unkeyed near-zero rest scale components with 1.0 when the node has no keyed TRS
    // curves, whereas an unbaked node without its own pivots keeps [0, 0, 0] even under a pivoted
    // parent, and a pivoted/converted node WITH keyed TRS curves keeps [0, 0, 0] and collapses
    // rotation to identity (matches Unity 6000.0.71f1, tests/projects/modelbakeaxis).
    fn find_tip(m: &ImportedModel) -> &ModelNode {
        m.nodes.iter().find(|n| n.name == "Tip").expect("Tip node")
    }
    let zero_baked = load_probe("ZupRh_ZeroBone_Baked");
    assert_eq!(find_tip(&zero_baked).scale, [1.0, 1.0, 1.0]);
    assert_ne!(zero_baked.meshes[0].bind_poses[2], [0.0; 16]);

    let zero_unbaked = load_probe("ZupRh_ZeroBone_Unbaked");
    assert_eq!(find_tip(&zero_unbaked).scale, [0.0, 0.0, 0.0]);
    assert_eq!(zero_unbaked.meshes[0].bind_poses[2], [0.0; 16]);

    let zero_nopivot_baked = load_probe("ZupRh_ZeroBoneNoPivot_Baked");
    assert_eq!(find_tip(&zero_nopivot_baked).scale, [1.0, 1.0, 1.0]);
    assert_ne!(zero_nopivot_baked.meshes[0].bind_poses[2], [0.0; 16]);

    let zero_nopivot_unbaked = load_probe("ZupRh_ZeroBoneNoPivot_Unbaked");
    assert_eq!(find_tip(&zero_nopivot_unbaked).scale, [0.0, 0.0, 0.0]);
    assert_eq!(zero_nopivot_unbaked.meshes[0].bind_poses[2], [0.0; 16]);

    for anim_name in ["ZupRh_ZeroBoneAnim_Unbaked", "ZupRh_ZeroBoneAnim_Baked"] {
        let zero_anim = load_probe(anim_name);
        let tip = find_tip(&zero_anim);
        assert_eq!(tip.scale, [0.0, 0.0, 0.0], "{anim_name}");
        assert_eq!(tip.rotation, [0.0, 0.0, 0.0, 1.0], "{anim_name}");
        assert_eq!(zero_anim.meshes[0].bind_poses[2], [0.0; 16], "{anim_name}");
    }
}

/// Take spans and clip ends as the importer derives them (tests/projects/modelimport
/// `smoothing.py` takes: keys at 0.25, 0.5 and 0.75 s).
#[test]
fn take_spans_follow_local_times_and_keys() {
    let take = |name: &str| -> Option<(f64, f64, bool)> {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join(format!(
            "../../tests/projects/modelimport/Assets/Resources/Smoothing/{name}.fbx"
        ));
        let scene = ufbx::load_file(path.to_str().unwrap(), ufbx::LoadOpts::default()).unwrap();
        let stack = &scene.anim_stacks[0];
        Take::new(&scene, stack).map(|t| (t.begin, t.end, t.empty))
    };
    let close = |a: Option<(f64, f64, bool)>, b: (f64, f64, bool)| {
        let a = a.expect("a clip");
        assert!(
            (a.0 - b.0).abs() < 1e-9 && (a.1 - b.1).abs() < 1e-9 && a.2 == b.2,
            "{a:?} != {b:?}"
        );
    };
    // Only a stop: from 0 to the last key before it.
    close(take("TakeStop"), (0.0, 0.75, false));
    close(take("TakeStopBetween"), (0.0, 0.6, false));
    // Only a start: from 0 to it.
    close(take("TakeStart"), (0.0, 0.5, false));
    // Start after stop: in order.
    close(take("TakeReversed"), (0.5, 0.75, false));
    // No span, an empty one or only the reference span: the keys' range.
    for name in ["TakeNone", "TakeEmpty", "TakeReference"] {
        close(take(name), (0.25, 0.75, false));
    }
    // A single key outside the (empty) span: an empty clip; no curves: no clip.
    close(take("TakeSingleKey"), (0.0, 0.0, true));
    assert!(take("TakeNoCurves").is_none() && take("TakeNoCurvesNoTime").is_none());
}

/// A model of tests/projects/modelaxis Reduced with its own meta.
fn reduced_probe_model(name: &str) -> ImportedModel {
    let source = Path::new(env!("CARGO_MANIFEST_DIR")).join(format!(
        "../../tests/projects/modelaxis/Assets/Resources/Reduced/{name}.fbx"
    ));
    let settings = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
    ModelImporter::default()
        .import(&source, &std::fs::read(&source).unwrap(), &settings)
        .unwrap()
}

/// The clip `clip` of tests/projects/<probe>/Assets/Resources/<model>.fbx, imported with its meta.
fn probe_clip_named(probe: &str, model: &str, clip: &str) -> ModelClip {
    let source = Path::new(env!("CARGO_MANIFEST_DIR")).join(format!(
        "../../tests/projects/{probe}/Assets/Resources/{model}.fbx"
    ));
    let settings = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
    ModelImporter::default()
        .import(&source, &std::fs::read(&source).unwrap(), &settings)
        .unwrap()
        .clips
        .into_iter()
        .find(|c| !c.preview && c.name == clip)
        .unwrap()
}

/// The take clip ("Scene") of a probe model without clips in its meta.
fn probe_clip(probe: &str, model: &str) -> ModelClip {
    probe_clip_named(probe, model, "Scene")
}

fn clip_node<'a>(model: &'a ImportedModel, path: &str) -> &'a NodeCurves {
    let clip = model.clips.iter().find(|c| !c.preview).unwrap();
    clip.curves.iter().find(|c| c.path == path).unwrap()
}

#[test]
fn legacy_clips_pack_rotations_under_reduction_and_compression() {
    let reduced = reduced_probe_model("Default");
    for name in ["Packed", "LegacyOptimal"] {
        let packed = reduced_probe_model(name);
        assert!(
            !packed.warnings.iter().any(|w| w.contains("not supported")),
            "{:?}",
            packed.warnings
        );
        for path in ["Rig/Hips/Spine", "Rig/Hips/Spine/Head"] {
            let (a, b) = (clip_node(&reduced, path), clip_node(&packed, path));
            // The same keys survive; packing moves them, by less than its steps allow.
            assert_eq!(a.rotations.len(), b.rotations.len());
            assert_ne!(a.rotations, b.rotations);
            for (a, b) in a.rotations.iter().zip(&b.rotations) {
                let hundredths = f64::from(b.time) * 100.0;
                assert!((hundredths - hundredths.round()).abs() < 1e-4, "{}", b.time);
                assert!(b.time <= a.time && a.time - b.time < 0.01);
                for c in 0..4 {
                    assert!((a.value[c] - b.value[c]).abs() < 0.006);
                }
            }
            // Positions and scales are not packed.
            assert_eq!(a.positions, b.positions);
            assert_eq!(a.scales, b.scales);
            assert_eq!(a.scale_slopes, b.scale_slopes);
        }
        // Skinned bounds come from the curves before packing.
        let bounds = |m: &ImportedModel| -> Vec<_> {
            let bounds = m
                .nodes
                .iter()
                .filter_map(|n| n.renderer.as_ref()?.local_bounds);
            bounds.collect()
        };
        assert!(!bounds(&packed).is_empty());
        assert_eq!(bounds(&packed), bounds(&reduced));
    }
    // Generic clips are not packed, whatever the compression.
    let generic = reduced_probe_model("GenericOptimal");
    assert_eq!(
        clip_node(&generic, "Rig/Hips/Spine").rotations,
        clip_node(&reduced, "Rig/Hips/Spine").rotations
    );
}

#[test]
fn legacy_clips_have_curves_for_animated_channels_only() {
    // The take moves Hips, turns and scales Spine, turns Head.
    let model = reduced_probe_model("Packed");
    let hips = clip_node(&model, "Rig/Hips");
    assert!(!hips.positions.is_empty() && hips.rotations.is_empty() && hips.scales.is_empty());
    let spine = clip_node(&model, "Rig/Hips/Spine");
    assert!(spine.positions.is_empty() && !spine.rotations.is_empty() && !spine.scales.is_empty());
    let head = clip_node(&model, "Rig/Hips/Spine/Head");
    assert!(head.positions.is_empty() && !head.rotations.is_empty() && head.scales.is_empty());
}

#[test]
fn key_times_are_frames_times_the_frame_length_in_single_precision() {
    // Three seconds at 30 frames a second: 90 frames of 1/30 s make 3.0000002, and the
    // 50-frame limit of the reduction keeps frame 49.
    let drift = reduced_probe_model("Drift");
    let spine = clip_node(&drift, "Rig/Hips/Spine");
    let times: Vec<f32> = spine.rotations.iter().map(|k| k.time).collect();
    assert_eq!(times, [0.0, 1.633_333_4, 3.000_000_2]);
    // Positions end at the range's end.
    let hips = clip_node(&drift, "Rig/Hips");
    let times: Vec<f32> = hips.positions.iter().map(|k| k.time).collect();
    assert_eq!(times, [0.0, 1.633_333_4, 3.0]);
    // Packed, the times are whole hundredths.
    let packed = reduced_probe_model("PackedDrift");
    let times: Vec<f32> = clip_node(&packed, "Rig/Hips/Spine")
        .rotations
        .iter()
        .map(|k| k.time)
        .collect();
    assert_eq!(times, [0.0, 1.63, 3.0]);
    // A time between frames is the time itself; a whole frame is its number times the frame
    // length, wherever the clip starts.
    assert_eq!(take_key_time(1.25, 30.0), 1.25);
    assert_eq!(take_key_time(31.0 / 30.0, 30.0), 31.0 * (1.0f32 / 30.0));
    assert_ne!(31.0 * (1.0f32 / 30.0), (31.0f64 / 30.0) as f32);
}

/// A clip whose take starts one frame into its file (tests/projects/modelclips `ShapesOff`,
/// `ShapesTight`, `ShapesLoose`: frames 1 to 31 at 30 fps, six blend shape weights easing between
/// their ends): the Editor samples and reduces the curves on the take's frame times and then
/// moves them to the clip's start. The key times, the smooth slopes (the mean of the slopes to
/// both neighbours) and the keys Keyframe Reduction keeps are the Editor's to the bit.
#[test]
fn a_clip_is_reduced_on_its_takes_frames_and_then_moved_to_its_start() {
    let curve = |model: &str, shape: &str| {
        let clip = probe_clip("modelclips", model);
        assert_eq!(clip.length, 1.000_000_1, "{model}");
        let attribute = format!("blendShape.{shape}");
        let curve = clip
            .floats
            .into_iter()
            .find(|f| f.attribute == attribute)
            .unwrap();
        let slopes = curve.key_slopes();
        (curve.keys, slopes)
    };
    // Compression Off: every frame, each time `frame * (1/30) - 1/30` in single precision.
    let (keys, slopes) = curve("ShapesOff", "DownZero");
    let frame = 1.0f32 / 30.0;
    let times: Vec<f32> = (1..=31).map(|f| f as f32 * frame - frame).collect();
    assert_eq!(keys.iter().map(|k| k.time).collect::<Vec<_>>(), times);
    assert_eq!(keys[2].time, 0.066_666_68);
    assert_eq!(keys[30].time, 1.000_000_1);
    // Smooth slopes, the mean of the slopes to both neighbours on the take's times (the
    // Editor's own keys are pinned in curves::tests; the values sampled here differ from the
    // Editor's in their last digits at some frames, which their slopes follow).
    let editor = [
        (0, -9.777831),
        (1, -19.11106),
        (2, -37.11113),
        (30, -9.777878),
    ];
    for (k, slope) in editor {
        assert_eq!(slopes[k], ([slope], [slope]), "key {k}");
    }
    // At a Position Error of 101% the key at frame 29 stays: the segment from the first key to
    // the last one does not hold the curve one frame length before its end, where it is float
    // noise past the error's zero (101% of 1e-5); from 102% on it holds.
    let (tight, _) = curve("ShapesTight", "DownZero");
    let at = |keys: &[Key<1>]| {
        keys.iter()
            .map(|k| (k.time, k.value[0]))
            .collect::<Vec<_>>()
    };
    assert_eq!(
        at(&tight),
        [
            (0.0, 100.0),
            (0.966_666_64, 0.325_930_12),
            (1.000_000_1, 0.0)
        ]
    );
    let (loose, loose_slopes) = curve("ShapesLoose", "DownZero");
    assert_eq!(at(&loose), [(0.0, 100.0), (1.000_000_1, 0.0)]);
    assert_eq!(
        loose_slopes,
        [([-9.777831], [-9.777831]), ([-9.777878], [-9.777878])]
    );
    // The control at half the scale holds at both errors, as in the Editor.
    let (half, _) = curve("ShapesTight", "HalfZero");
    assert_eq!(at(&half), [(0.0, 50.0), (1.000_000_1, 0.0)]);
    // A clip that starts at frame 40 of its take at 24 fps starts 1.1920929E-07 after its
    // start: frame 40 times 1/24 is one step above 40/24 (modelclips `clip.Rig.Beyond`).
    let beyond = probe_clip_named("modelclips", "Rig", "Beyond");
    let spin = beyond
        .curves
        .iter()
        .find(|c| c.path.ends_with("Spin"))
        .unwrap();
    assert_eq!(spin.rotations[0].time, 1.192_092_9e-7);
    assert_eq!(beyond.length, 0.333_333_37);
}

/// Normalized event and parameter curve times lie on the range's span, its end less its start:
/// frames 1 to 31 at 30 a second put events at normalized 0.5 and 1 at 0.5 and 1, where the last
/// rotation key is at 1.00000012, Humanoid and Generic alike (tests/projects/modelclips
/// events.HumanLateEvents, ends.HumanLateCurve, events.GenericLateCurve; the Generic clip stays
/// 1.00000012 long, its last key). A clip whose last event lies past its last key ends at the
/// event (Humanoid: HumanLateEvents; Generic: GenericEvents515, frames 5 to 15, whose span
/// 0.333333343 is one step past its last key, and GenericEventsBeyond, an event at normalized
/// 1.25 that ends the clip at 1.25).
#[test]
fn clip_events_lie_on_the_range_span_and_end_the_clip_past_its_last_key() {
    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelclips/Assets/Resources/HumanLateCurve.fbx");
    let text = std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap();
    assert!(text.contains("animationType: 3"));
    let bytes = std::fs::read(&source).unwrap();
    let clip = |text: &str| {
        let model = ModelImporter::default()
            .import(&source, &bytes, &meta(text))
            .unwrap();
        model.clips.into_iter().find(|c| !c.preview).unwrap()
    };
    let human = clip(&text);
    let times: Vec<f32> = human.events.iter().map(|e| e.time).collect();
    assert_eq!(times, [0.5, 1.0]);
    let speed = &human.parameters[0].keys;
    assert_eq!((speed[0].time, speed[1].time), (0.0, 1.0));
    let generic = clip(&text.replace("animationType: 3", "animationType: 2"));
    assert_eq!(generic.length, 1.000_000_1);
    let times: Vec<f32> = generic.events.iter().map(|e| e.time).collect();
    assert_eq!(times, [0.5, 1.0]);
    assert_eq!(generic.parameters[0].keys[1].time, 1.0);
    // An event past the last key: normalized 1.5 of the span ends the clip at 1.5 (the Editor's
    // GenericEventsBeyond: 1.25).
    let later = text.replacen("- time: 1\n", "- time: 1.5\n", 1);
    assert_ne!(later, text);
    let generic = clip(&later.replace("animationType: 3", "animationType: 2"));
    assert_eq!(generic.length, 1.5);
    // A Legacy model clip has no events, and its length is its span: frames 1 to 17 at 30 a
    // second are 0.533333361 long, where the difference of the ends in single precision is
    // 0.5333333 (modelclips events.LegacyEvents117, ends.LegacyEvents117).
    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelclips/Assets/Resources/LegacyEvents117.fbx");
    let model = ModelImporter::default()
        .import(
            &source,
            &std::fs::read(&source).unwrap(),
            &meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap()),
        )
        .unwrap();
    let legacy = model.clips.into_iter().find(|c| !c.preview).unwrap();
    assert!(legacy.events.is_empty());
    assert_eq!(legacy.length, 0.533_333_36);
    assert_ne!(
        legacy.length,
        (17.0f64 / 30.0) as f32 - (1.0f64 / 30.0) as f32
    );
}

/// A Humanoid clip's transform keys take the frame times of every other rig type: the frame
/// count times one frame's length in single precision, positions ending at the take's end and
/// rotations and scales on its last frame's time. The Editor shows these keys through the
/// converted curves (tests/projects/humanoid, humanfirstpose), through the clip's length, which
/// is its last key's time (tests/projects/modelclips HumanLong: 31 frames at 30 a second are
/// 1.03333342 s, one step past the take's 1.0333333; HumanB's 20 frames are the control where
/// both agree), and through the transform curves a mask keeps (ends.HumanTwistLate: positions
/// end at 0.99999994, rotations and scales at 1.00000012). Frames 3, 6 and 7 are among those
/// where the plain difference of the times rounds to another value.
#[test]
fn a_humanoid_clips_transform_keys_take_the_shared_frame_times() {
    let import = |path: &str| {
        let source = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects")
            .join(path);
        let settings = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
        let model = ModelImporter::default()
            .import(&source, &std::fs::read(&source).unwrap(), &settings)
            .unwrap();
        model.clips.into_iter().find(|c| !c.preview).unwrap()
    };
    let frame = 1.0f32 / 30.0;
    for (path, count) in [
        ("humanoid/Assets/Resources/HumanB.fbx", 20usize),
        ("modelclips/Assets/Resources/HumanLong.fbx", 31),
    ] {
        let clip = import(path);
        let frames: Vec<f32> = (0..=count).map(|k| k as f32 * frame).collect();
        let end = (count as f64 / 30.0) as f32;
        assert!(!clip.curves.is_empty());
        for node in &clip.curves {
            for keys in [
                &node.rotations.iter().map(|k| k.time).collect::<Vec<f32>>(),
                &node.scales.iter().map(|k| k.time).collect(),
            ] {
                assert_eq!(*keys, frames, "{}", node.path);
            }
            let positions: Vec<f32> = node.positions.iter().map(|k| k.time).collect();
            assert_eq!(positions[..count], frames[..count], "{}", node.path);
            assert_eq!(positions[count], end, "{}", node.path);
        }
        assert_eq!(clip.length, frames[count], "{path}");
        // The longer clip is the one whose last key lies past the take's end.
        assert_eq!(frames[count] > end, count == 31, "{path}");
        for k in [3, 6, 7] {
            assert_ne!(frames[k], (k as f64 / 30.0) as f32, "frame {k}");
        }
    }
    // A Legacy clip's length stays the difference of its range's ends, whatever its last key.
    let legacy = import("modelaxis/Assets/Resources/Reduced/Drift.fbx");
    assert_eq!(legacy.length, 3.0);
    // Another frame rate, where other frames differ (24 a second: frame 5).
    assert_eq!(take_key_time(5.0 / 24.0, 24.0), 5.0 * (1.0f32 / 24.0));
    assert_ne!(5.0 * (1.0f32 / 24.0), (5.0f64 / 24.0) as f32);
}

/// Node rotations and the first keys of rotation curves take the sign a rotation matrix gives
/// its quaternion (tests/projects/modelclips HumanTwistGeneric, a Generic import: the Editor's
/// 20 node rotations and 19 rotation curves, four of each with a negative w). The four measured
/// negative ones are checked by value; every other node and curve by the rule, and each key
/// lies in the hemisphere of the one before it.
#[test]
fn rotations_take_the_sign_of_their_matrix() {
    // The rule itself: w positive from a third of a turn's cosine (|w| at least 1/2), else the
    // largest diagonal element's component; a zero rotation and one that is not a number stay.
    let h = std::f32::consts::FRAC_1_SQRT_2;
    assert_eq!(importer_sign([0.0, 0.0, -h, -h]), [0.0, 0.0, h, h]);
    assert_eq!(importer_sign([0.0, 0.0, h, h]), [0.0, 0.0, h, h]);
    // 200 degrees about x: the trace is negative and x decides, so w stays negative.
    let (sin, cos) = 100f32.to_radians().sin_cos();
    assert_eq!(importer_sign([sin, 0.0, 0.0, cos]), [sin, 0.0, 0.0, cos]);
    assert_eq!(importer_sign([-sin, 0.0, 0.0, -cos]), [sin, 0.0, 0.0, cos]);
    assert_eq!(importer_sign([0.1, -sin, 0.0, -cos]), [-0.1, sin, 0.0, cos]);
    assert_eq!(importer_sign([0.1, 0.0, -sin, -cos]), [-0.1, 0.0, sin, cos]);
    // Not of unit length: the same sign as the unit rotation.
    assert_eq!(
        importer_sign([-2.0 * sin, 0.0, 0.0, -2.0 * cos]),
        [2.0 * sin, 0.0, 0.0, 2.0 * cos]
    );
    assert_eq!(importer_sign([0.0; 4]), [0.0; 4]);
    assert!(importer_sign([f32::NAN; 4]).iter().all(|v| v.is_nan()));
    // A tie between the y and z elements goes to z (tests/projects/modelclips
    // nodes.AxisSigned/U2S1B0H0's root); the control without the tie goes to the larger one.
    let (a, b) = (0.183_012_71_f32, 0.683_012_7_f32);
    assert_eq!(importer_sign([-a, b, -b, a]), [a, -b, b, -a]);
    assert_eq!(importer_sign([a, -b, b, -a]), [a, -b, b, -a]);
    assert_eq!(importer_sign([-a, -0.69, 0.68, a])[1], 0.69);
    // A tie of x with y or z goes to x, and a trace of exactly zero (a third of a turn about a
    // diagonal of all three axes) to w (tests/projects/modelclips nodes.AxisTies/*: U0nF2pC1n,
    // U1nF0pC2p, U0nF1pC2p, U2nF0pC1p); the controls without the tie go to the larger element.
    assert_eq!(importer_sign([-h, h, 0.0, 0.0]), [h, -h, 0.0, 0.0]);
    assert_eq!(importer_sign([-h, 0.0, h, 0.0]), [h, 0.0, -h, 0.0]);
    assert_eq!(importer_sign([-0.69, 0.72, 0.0, 0.0])[1], 0.72);
    assert_eq!(importer_sign([-0.72, 0.0, 0.69, 0.0])[0], 0.72);
    assert_eq!(
        importer_sign([0.5, -0.5, 0.5, -0.5]),
        [-0.5, 0.5, -0.5, 0.5]
    );
    assert_eq!(
        importer_sign([0.5, 0.5, 0.5, -0.5]),
        [-0.5, -0.5, -0.5, 0.5]
    );
    assert_eq!(importer_sign([0.5, 0.5, 0.52, -0.48])[2], 0.52);

    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelclips/Assets/Resources/HumanTwistGeneric.fbx");
    let settings = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
    let model = ModelImporter::default()
        .import(&source, &std::fs::read(&source).unwrap(), &settings)
        .unwrap();
    let path = |mut index: u32| {
        let mut parts = Vec::new();
        while let Some(parent) = model.nodes[index as usize].parent {
            parts.push(model.nodes[index as usize].name.clone());
            index = parent;
        }
        parts.reverse();
        parts.join("/")
    };
    // The Editor's values (nodes.HumanTwistGeneric).
    let measured: [(&str, [f32; 4]); 4] = [
        (
            "Root/Hips/LeftUpperLeg",
            [-0.173610568, -0.00361531437, 0.9845943, -0.0205034558],
        ),
        (
            "Root/Hips/SpineHelper/Spine/LeftUpperArm",
            [0.8492892, -0.4019245, 0.3161406, -0.131223962],
        ),
        (
            "Root/Hips/SpineHelper/Spine/RightUpperArm/RightLowerArm",
            [0.0173410885, 0.9229305, -0.0418650843, -0.3822905],
        ),
        (
            "Root/Hips/SpineHelper/Spine/RightUpperArm/RightLowerArm/RightHand",
            [0.0418650769, 0.922930539, -0.01734109, -0.382290244],
        ),
    ];
    let close = |a: [f32; 4], b: [f32; 4]| (0..4).all(|c| (a[c] - b[c]).abs() < 2e-4);
    let mut negative = 0;
    for (index, node) in model.nodes.iter().enumerate() {
        assert_eq!(importer_sign(node.rotation), node.rotation, "{}", node.name);
        negative += usize::from(node.rotation[3] < 0.0);
        if let Some((_, q)) = measured.iter().find(|(p, _)| *p == path(index as u32)) {
            assert!(
                close(node.rotation, *q),
                "{} {:?}",
                node.name,
                node.rotation
            );
        }
    }
    assert_eq!(negative, measured.len());
    let clip = model.clips.iter().find(|c| !c.preview).unwrap();
    let mut negative = 0;
    for curves in &clip.curves {
        let (keys, _) = curves.rotation_track(clip.smooth);
        let Some(first) = keys.first() else { continue };
        assert_eq!(importer_sign(first.value), first.value, "{}", curves.path);
        negative += usize::from(first.value[3] < 0.0);
        for pair in keys.windows(2) {
            let dot: f32 = (0..4).map(|c| pair[0].value[c] * pair[1].value[c]).sum();
            assert!(dot >= 0.0, "{}", curves.path);
        }
    }
    assert_eq!(negative, measured.len());

    // A clip from the middle of a take starts with the sign the take has reached there: the
    // Editor's first key of `Spin` in the range from frame 40 (clip.Rig.Beyond), whose own
    // matrix's sign would be the opposite one. Control: the take's first clip starts with the
    // matrix's sign.
    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelclips/Assets/Resources/Rig.fbx");
    let settings = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
    let model = ModelImporter::default()
        .import(&source, &std::fs::read(&source).unwrap(), &settings)
        .unwrap();
    let first_key = |clip: &str| {
        let clip = model.clips.iter().find(|c| c.name == clip).unwrap();
        let spin = clip.curves.iter().find(|c| c.path == "Spin").unwrap();
        spin.rotation_track(clip.smooth).0[0].value
    };
    let beyond = first_key("Beyond");
    assert!(
        close(
            beyond,
            [0.353553355, -0.6123725, -0.612372339, -0.353553444]
        ),
        "{beyond:?}"
    );
    assert_ne!(importer_sign(beyond), beyond);
    let whole = first_key("__preview__Scene");
    assert_eq!(importer_sign(whole), whole);
}

/// The sign rule holds for a node's final rotation, after the axis conversion of a static
/// model too (tests/projects/modelaxis Axis, Signed and Pivots: static files in several up and
/// front axes, with and without Bake Axis Conversion, among them `Signed/U2S1B0H0`,
/// `Signed/U2S1B0H1` and `Pivots/MaxZup`, whose converted rotations change sign; the Editor
/// reference records bases only, so this sign is the rule applied, unmeasured).
#[test]
fn axis_converted_static_nodes_take_the_sign_of_their_matrix() {
    let resources = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelaxis/Assets/Resources");
    let mut files = Vec::new();
    for set in ["Axis", "Signed", "Pivots"] {
        for entry in std::fs::read_dir(resources.join(set)).unwrap() {
            let source = entry.unwrap().path();
            if source.extension().is_some_and(|e| e == "fbx") {
                files.push(source);
            }
        }
    }
    for set in ["Signed/U2S1B0H0", "Signed/U2S1B0H1", "Pivots/MaxZup"] {
        assert!(
            files.contains(&resources.join(set).with_extension("fbx")),
            "{set}"
        );
    }
    for source in &files {
        let settings = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
        let model = ModelImporter::default()
            .import(source, &std::fs::read(source).unwrap(), &settings)
            .unwrap();
        for node in &model.nodes {
            assert_eq!(
                importer_sign(node.rotation),
                node.rotation,
                "{} {}",
                source.display(),
                node.name
            );
        }
    }
}

/// The transforms whose curves a Humanoid clip keeps beside its muscle curves: the nodes the
/// take animates and the clip's mask leaves on, none with mask type None (tests/projects/modelclips
/// HumanTwistNone, HumanTwistAll, HumanTwistPart: the take also animates the two twist bones,
/// which are not human bones). The importer lists the candidates, the human bones among them,
/// which the avatar takes out; every node's curves stay for the conversion whatever the mask.
/// Control: a Generic rig lists nothing and its mask removes curves.
#[test]
fn a_humanoid_clip_lists_the_transforms_its_mask_keeps() {
    let import = |path: &str| {
        let source = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/modelclips/Assets/Resources")
            .join(path);
        let meta = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
        let model = ModelImporter::default()
            .import(&source, &std::fs::read(&source).unwrap(), &meta)
            .unwrap();
        // The measured shapes import without a word about the clip.
        assert!(
            !model
                .warnings
                .iter()
                .any(|w| w.starts_with("humanoid clip '")),
            "{:?}",
            model.warnings
        );
        model.clips.into_iter().find(|c| !c.preview).unwrap()
    };
    let left = "Root/Hips/SpineHelper/Spine/LeftUpperArm/LeftUpperArmTwist";
    let right = "Root/Hips/SpineHelper/Spine/RightUpperArm/RightUpperArmTwist";
    let none = import("HumanTwistNone.fbx");
    let all = import("HumanTwistAll.fbx");
    let part = import("HumanTwistPart.fbx");
    assert_eq!(none.human_transforms.as_deref(), Some(&[][..]));
    let listed = all.human_transforms.clone().unwrap();
    assert!(listed.iter().any(|p| p == left) && listed.iter().any(|p| p == right));
    // The model's root, which the take does not animate, is not a candidate; the bones are
    // (the exporter keys every bone), the human ones too.
    assert!(!listed.iter().any(|p| p.is_empty()));
    assert!(listed.iter().any(|p| p == "Root/Hips"));
    let listed = part.human_transforms.clone().unwrap();
    assert!(!listed.iter().any(|p| p == left) && listed.iter().any(|p| p == right));
    // The curves themselves are the same under every mask: the conversion needs each node.
    let paths =
        |clip: &ModelClip| -> Vec<String> { clip.curves.iter().map(|c| c.path.clone()).collect() };
    assert_eq!(paths(&none), paths(&all));
    assert_eq!(paths(&none), paths(&part));
    assert!(paths(&part).iter().any(|p| p == left));

    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelclips/Assets/Resources/Rig.fbx");
    let settings = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
    let generic = ModelImporter::default()
        .import(&source, &std::fs::read(&source).unwrap(), &settings)
        .unwrap();
    assert!(generic.clips.iter().all(|c| c.human_transforms.is_none()));

    // A mask from another asset leaves on the listed paths its transform list keeps.
    let listed = vec![left.to_string(), right.to_string()];
    assert_eq!(human_transforms_kept(&listed, None), listed);
    let asset = [(left.to_string(), 0.0), (right.to_string(), 1.0)];
    assert_eq!(
        human_transforms_kept(&listed, Some(&asset)),
        [right.to_string()]
    );
    assert_eq!(human_transforms_kept(&listed, Some(&[])), listed);
}

/// A Humanoid clip carries the body parts its meta's `bodyMask` turns off, whatever the mask
/// type, one bit per part (tests/projects/modelclips HumanMask*); a malformed or missing mask
/// turns none off. A mask made from the model without transforms is not measured and says so;
/// the measured shapes (mask None, a mask with transforms, body parts off) and a mask from
/// another asset (whose transform list is read where the documents are made) do not warn here.
#[test]
fn humanoid_clips_carry_their_body_parts_off() {
    let off = |parts: &[usize]| -> String {
        (0..13)
            .map(|i| {
                if parts.contains(&i) {
                    "00000000"
                } else {
                    "01000000"
                }
            })
            .collect()
    };
    assert_eq!(body_parts_off(None), 0);
    assert_eq!(body_parts_off(Some(&off(&[]))), 0);
    assert_eq!(body_parts_off(Some(&off(&[5]))), 1 << 5);
    assert_eq!(body_parts_off(Some(&off(&[0, 12]))), 1 | 1 << 12);
    assert_eq!(body_parts_off(Some("0100000")), 0);
    assert_eq!(body_parts_off(Some(&"0000000g".repeat(13))), 0);

    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelclips/Assets/Resources/HumanTwistAll.fbx");
    let bytes = std::fs::read(&source).unwrap();
    let text = std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap();
    let import = |text: &str| {
        ModelImporter::default()
            .import(&source, &bytes, &meta(text))
            .unwrap()
    };
    let warnings = |text: &str| -> Vec<String> {
        import(text)
            .warnings
            .into_iter()
            .filter(|w| w.starts_with("humanoid clip '"))
            .collect()
    };
    let parts_off = |text: &str| -> Vec<u16> {
        import(text)
            .clips
            .iter()
            .filter(|c| !c.preview)
            .map(|c| c.human_parts_off)
            .collect()
    };
    assert!(warnings(&text).is_empty(), "{:?}", warnings(&text));
    assert_eq!(parts_off(&text), [0]);

    let all_on = off(&[]);
    assert!(text.contains(&all_on));
    let part_off = text.replace(&all_on, &off(&[2, 5, 7, 11]));
    assert!(warnings(&part_off).is_empty(), "{:?}", warnings(&part_off));
    assert_eq!(parts_off(&part_off), [1 << 2 | 1 << 5 | 1 << 7 | 1 << 11]);
    let none = part_off.replace("      maskType: 0", "      maskType: 3");
    assert_eq!(parts_off(&none), [1 << 2 | 1 << 5 | 1 << 7 | 1 << 11]);

    let start = text.find("      transformMask:").unwrap();
    let end = text.find("      maskType: 0").unwrap();
    let empty = format!(
        "{}      transformMask: []\n{}",
        &text[..start],
        &text[end..]
    );
    assert!(
        warnings(&empty)
            .iter()
            .any(|w| w.contains("without transforms"))
    );

    let asset = empty
        .replace("      maskType: 0", "      maskType: 1")
        .replace(
            "maskSource: {instanceID: 0}",
            "maskSource: {fileID: 31900000, guid: 0123456789abcdef0123456789abcdef, type: 2}",
        );
    // An asset mask's transform list is read where the model's documents are made.
    assert!(
        !warnings(&asset)
            .iter()
            .any(|w| w.contains("another asset") || w.contains("AvatarMask")),
        "{:?}",
        warnings(&asset)
    );
    // With a mask from another asset the parts are the meta's copy's (HumanMaskStale).
    let asset_copy = part_off
        .replace("      maskType: 0", "      maskType: 1")
        .replace(
            "maskSource: {instanceID: 0}",
            "maskSource: {fileID: 31900000, guid: 0123456789abcdef0123456789abcdef, type: 2}",
        );
    assert_eq!(parts_off(&asset_copy), [1 << 2 | 1 << 5 | 1 << 7 | 1 << 11]);
    // A Generic rig's clips carry none.
    let generic = part_off.replace("  animationType: 3", "  animationType: 2");
    assert_ne!(generic, part_off);
    assert_eq!(parts_off(&generic), [0]);
}

/// A Humanoid clip under a reducing compression keeps its transform keys on every frame, as
/// with compression Off, and carries the Position Error its muscle curves are reduced with
/// (tests/projects/modelclips HumanReduced: Keyframe Reduction with rotation and scale errors
/// of 5 and the default position error; HumanOptimal: Optimal with a position error of 5).
/// Controls: compression Off carries none, and a generic rig's reduced clip loses keys here.
#[test]
fn a_humanoid_clip_keeps_every_frame_and_carries_its_key_reduction() {
    let import = |path: &str| {
        let source = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects")
            .join(path);
        let meta = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
        let model = ModelImporter::default()
            .import(&source, &std::fs::read(&source).unwrap(), &meta)
            .unwrap();
        model.clips.into_iter().find(|c| !c.preview).unwrap()
    };
    let keys = |clip: &ModelClip| -> usize { clip.curves.iter().map(|c| c.rotations.len()).sum() };
    let off = import("humanoid/Assets/Resources/HumanB.fbx");
    let reduced = import("modelclips/Assets/Resources/HumanReduced.fbx");
    let optimal = import("modelclips/Assets/Resources/HumanOptimal.fbx");
    assert_eq!(off.human_key_reduction, None);
    assert_eq!(reduced.human_key_reduction, Some(0.5 / 100.0));
    assert_eq!(optimal.human_key_reduction, Some(5.0 / 100.0));
    assert!(off.smooth && reduced.smooth && optimal.smooth);
    assert!(keys(&off) > 0);
    assert_eq!(keys(&off), keys(&reduced));
    assert_eq!(keys(&off), keys(&optimal));

    let generic_off = import("modelclips/Assets/Resources/RigDefault.fbx");
    let generic = import("modelclips/Assets/Resources/RigReduced.fbx");
    assert_eq!(generic.human_key_reduction, None);
    assert!(keys(&generic) < keys(&generic_off));
}

/// A clip of the meta whose range has no frames imports as an empty clip of length 1 with the
/// Editor's warning, whatever the rig (6000.0.71f1, tests/projects/modelclips HumanSingle,
/// GenericSingle, LegacySingle: frames 5 to 5 of HumanLong's take). Controls: the same meta with
/// the range one frame longer keeps its curves, without the warning.
#[test]
fn a_clip_range_of_no_frames_is_an_empty_clip() {
    let dir = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelclips/Assets/Resources");
    let import = |name: &str, meta_text: &str| {
        let source = dir.join(format!("{name}.fbx"));
        ModelImporter::default()
            .import(&source, &std::fs::read(&source).unwrap(), &meta(meta_text))
            .unwrap()
    };
    let warning =
        "which has length of 0 frames (start=5, end=5). It will result in empty animation.";
    for name in ["HumanSingle", "GenericSingle", "LegacySingle"] {
        let text = std::fs::read_to_string(dir.join(format!("{name}.fbx.meta"))).unwrap();
        let model = import(name, &text);
        let clip = model.clips.iter().find(|c| !c.preview).unwrap();
        assert!(clip.curves.is_empty() && clip.floats.is_empty(), "{name}");
        assert_eq!(clip.length, 1.0, "{name}");
        assert!(
            model.warnings.iter().any(|w| w
                .starts_with(&format!("Model '{name}' contains animation clip 'Scene' "))
                && w.ends_with(warning)),
            "{name}: {:?}",
            model.warnings
        );
        // A range ending before it starts: also empty, with a warning that it is not measured.
        let reversed = import(name, &text.replace("lastFrame: 5", "lastFrame: 4"));
        let clip = reversed.clips.iter().find(|c| !c.preview).unwrap();
        assert!(clip.curves.is_empty(), "{name}");
        assert!(
            reversed
                .warnings
                .iter()
                .any(|w| w.contains("ends before it starts")),
            "{name}: {:?}",
            reversed.warnings
        );
        let longer = import(name, &text.replace("lastFrame: 5", "lastFrame: 6"));
        let clip = longer.clips.iter().find(|c| !c.preview).unwrap();
        assert!(!clip.curves.is_empty(), "{name}");
        assert!(
            !longer
                .warnings
                .iter()
                .any(|w| w.ends_with("It will result in empty animation.")),
            "{name}"
        );
    }
}

#[test]
fn old_importer_versions_without_a_generation_hash_hierarchy_names() {
    // Measured: tests/projects/modelfileids OldMeta (importer serializedVersion 20100 without
    // fileIdsGeneration), OldMetaGen2 (19301 with fileIdsGeneration 2) and Nested (22200, 2).
    // Not measured: a meta of 20101 without the field and one of 22200 setting generation 1.
    let obj = "g Box\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n";
    let import = |version: u32, generation: Option<u32>| {
        let meshes = generation.map_or(String::new(), |g| {
            format!("  meshes:\n    fileIdsGeneration: {g}\n")
        });
        let text = format!(
            "fileFormatVersion: 2\nModelImporter:\n  serializedVersion: {version}\n{meshes}"
        );
        ModelImporter::default()
            .import(Path::new("Box.obj"), obj.as_bytes(), &meta(&text))
            .unwrap()
    };
    let old = import(20100, None);
    assert_eq!(
        old.nodes[0].game_object.id,
        hashed_file_id("GameObject", "//RootNode", 0)
    );
    assert_eq!(
        old.nodes[1].game_object.id,
        hashed_file_id("GameObject", "Box", 0)
    );
    let path = hashed_file_id("GameObject", "//RootNode/root/Box", 0);
    assert_eq!(import(19301, Some(2)).nodes[1].game_object.id, path);
    assert_eq!(import(20101, None).nodes[1].game_object.id, path);
    assert_eq!(
        import(22200, Some(1)).nodes[1].game_object.id,
        hashed_file_id("GameObject", "Box", 0)
    );
}

/// `addColliders` gives every mesh node a MeshCollider of its own (tests/projects/assetpostprocessors
/// Materials.fbx, set by a preprocessor), with an id beside its renderer's; off, none.
#[test]
fn add_colliders_gives_every_mesh_node_a_mesh_collider() {
    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelimport/Assets/Models/Materials.fbx");
    let bytes = std::fs::read(&source).unwrap();
    let import = |text: &str| {
        ModelImporter::default()
            .import(&source, &bytes, &meta(text))
            .unwrap()
    };
    let with = import("ModelImporter:\n  meshes:\n    addColliders: 1\n");
    let renderers: Vec<_> = with
        .nodes
        .iter()
        .filter_map(|n| n.renderer.as_ref())
        .collect();
    assert_eq!(renderers.len(), 9);
    let mut ids = std::collections::HashSet::new();
    for renderer in &renderers {
        let collider = renderer.collider.expect("a mesh node's collider");
        assert_ne!(collider.id, 0);
        assert!(ids.insert(collider.id), "collider ids are distinct");
        assert_ne!(Some(collider.id), renderer.filter.map(|f| f.id));
        assert_ne!(collider.id, renderer.renderer.id);
    }
    let without = import("ModelImporter:\n  meshes:\n    addColliders: 0\n");
    assert!(
        without
            .nodes
            .iter()
            .filter_map(|n| n.renderer.as_ref())
            .all(|r| r.collider.is_none())
    );
    // The other components keep their ids.
    let ids_of = |m: &ImportedModel| -> Vec<(i64, Option<i64>)> {
        m.nodes
            .iter()
            .filter_map(|n| n.renderer.as_ref())
            .map(|r| (r.renderer.id, r.filter.map(|f| f.id)))
            .collect()
    };
    assert_eq!(ids_of(&with), ids_of(&without));
}

fn postprocessor_probe_model(name: &str) -> ImportedModel {
    let source = Path::new(env!("CARGO_MANIFEST_DIR")).join(format!(
        "../../tests/projects/assetpostprocessors/Assets/Models/{name}.fbx"
    ));
    let settings = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
    ModelImporter::default()
        .import(&source, &std::fs::read(&source).unwrap(), &settings)
        .unwrap()
}

#[test]
fn user_properties_keep_the_files_order_and_unitys_types() {
    // tests/projects/assetpostprocessors UserProps.fbx: what
    // OnPostprocessGameObjectWithUserProperties got for Tagged, Group and Inner in the Editor.
    let model = postprocessor_probe_model("UserProps");
    let of = |name: &str| {
        let index = model.nodes.iter().position(|n| n.name == name).unwrap() as u32;
        model
            .user_properties
            .iter()
            .find(|(node, _)| *node == index)
            .map(|(_, p)| p.clone())
    };
    let tagged = of("Tagged").unwrap();
    let names: Vec<&str> = tagged.iter().map(|p| p.name.as_str()).collect();
    assert_eq!(
        names,
        [
            "collider",
            "count",
            "weight",
            "label",
            "offset",
            "tint",
            "animatedWeight",
            "UDP3DSMAX"
        ]
    );
    let values: Vec<&UserValue> = tagged.iter().map(|p| &p.value).collect();
    assert_eq!(
        values,
        [
            &UserValue::Bool(true),
            &UserValue::Int(3),
            &UserValue::Float(2.5),
            &UserValue::String("hello".into()),
            &UserValue::Vector([1.0, 2.0, 3.0, 0.0]),
            &UserValue::Color([64.0 / 255.0, 128.0 / 255.0, 191.0 / 255.0, 1.0]),
            &UserValue::Float(0.75),
            &UserValue::String("key = value".into()),
        ]
    );
    assert_eq!(
        of("Inner").unwrap(),
        [
            UserProperty {
                name: "speed".into(),
                value: UserValue::Float(1.5)
            },
            UserProperty {
                name: "collider".into(),
                value: UserValue::Bool(false)
            },
        ]
    );
    assert!(of("Group").is_some());
    assert!(of("Bare").is_none());
    // Three top-level nodes: the root is the file's own.
    assert_eq!(model.root_node_name, None);
}

#[test]
fn hierarchy_ids_follow_the_paths_postprocessors_leave() {
    let model = postprocessor_probe_model("UserProps");
    // The unchanged hierarchy gets the IDs the import gave it.
    let paths: Vec<String> = (0..model.nodes.len())
        .map(|i| {
            let mut names = Vec::new();
            let mut at = Some(i as u32);
            while let Some(n) = at {
                let node = &model.nodes[n as usize];
                if node.parent.is_none() {
                    break;
                }
                names.push(node.name.clone());
                at = node.parent;
            }
            names.reverse();
            names.join("/")
        })
        .collect();
    let mut objects = Vec::new();
    for path in &paths {
        objects.push(HierarchyObject {
            class_id: class::GAME_OBJECT,
            class_name: "GameObject",
            below_root: path,
        });
        objects.push(HierarchyObject {
            class_id: class::TRANSFORM,
            class_name: "Transform",
            below_root: path,
        });
    }
    let expected: Vec<i64> = model
        .nodes
        .iter()
        .flat_map(|n| [n.game_object.id, n.transform.id])
        .collect();
    assert_eq!(model.hierarchy_file_ids(&objects), expected);
    // A renamed node and an added collider: the Editor's IDs (fileid.Assets/Models/UserProps.fbx).
    let renamed = [
        HierarchyObject {
            class_id: class::GAME_OBJECT,
            class_name: "GameObject",
            below_root: "BareRenamed",
        },
        HierarchyObject {
            class_id: class::TRANSFORM,
            class_name: "Transform",
            below_root: "BareRenamed",
        },
        HierarchyObject {
            class_id: 136,
            class_name: "CapsuleCollider",
            below_root: "BareRenamed",
        },
        HierarchyObject {
            class_id: 135,
            class_name: "SphereCollider",
            below_root: "Tagged",
        },
    ];
    assert_eq!(
        model.hierarchy_file_ids(&renamed),
        [
            -466_619_223_825_046_069,
            3_410_639_666_948_554_835,
            2_355_874_359_483_130_142,
            8_393_032_865_733_188_997
        ]
    );
}

/// tests/projects/objmissingmtl: every file of every `mtllib` statement is a library; a name's first
/// definition is taken; bindings the libraries (missing ones defining nothing) leave undefined drop
/// every binding; a file without bindings keeps its (missing) libraries out of ufbx.
#[test]
fn obj_bindings_a_library_does_not_resolve_are_dropped() {
    let dir = std::env::temp_dir().join(format!("unbound-objbind-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();
    std::fs::write(
        dir.join("Lib.mtl"),
        "newmtl Red\nKd 1 0 0\nnewmtl Green # a comment\n",
    )
    .unwrap();
    std::fs::write(
        dir.join("Other.mtl"),
        "newmtl Red\nKd 0.5 0 0\nnewmtl Blue\nKd 0 0 1\n",
    )
    .unwrap();
    std::fs::write(dir.join("with space.mtl"), "newmtl Red\n").unwrap();
    let source = dir.join("Model.obj");
    let libraries = |text: &str| obj_material_libraries(&source, text.as_bytes());
    assert_eq!(
        libraries("mtllib Lib.mtl\nmtllib Other.mtl Absent.mtl # c\n"),
        [
            dir.join("Lib.mtl"),
            dir.join("Other.mtl"),
            dir.join("Absent.mtl")
        ]
    );
    assert_eq!(
        libraries("mtllib with space.mtl\n"),
        [dir.join("with space.mtl")]
    );
    let two = obj_library_definitions(&libraries("mtllib Lib.mtl Other.mtl Absent.mtl\n")).unwrap();
    assert_eq!(
        two.iter().map(|(n, _)| n.as_str()).collect::<Vec<_>>(),
        ["Red", "Green", "Blue"]
    );
    assert_eq!(two[0].1, "newmtl Red\nKd 1 0 0\n");
    let lib = obj_library_definitions(&libraries("mtllib Lib.mtl\n")).unwrap();
    let missing = obj_library_definitions(&libraries("mtllib Absent.mtl\n")).unwrap();
    assert!(missing.is_empty());
    let obj = b"usemtl Red\nf 1 2 3\nusemtl Green\nf 1 3 4\n";
    let undefined = b"usemtl Red\nf 1 2 3\nusemtl Blue\nf 1 3 4\n";
    assert!(!obj_bindings_dropped(obj, &lib));
    assert!(obj_bindings_dropped(undefined, &lib));
    assert!(!obj_bindings_dropped(undefined, &two));
    assert!(obj_bindings_dropped(obj, &missing));
    assert!(!obj_bindings_dropped(b"f 1 2 3\n", &missing));
    assert_eq!(
        obj_without_bindings(b"o A\r\nusemtl Red\r\nf 1 2 3\n  usemtl Green\nf 1 3 4"),
        b"o A\r\n#usemtl Red\r\nf 1 2 3\n#  usemtl Green\nf 1 3 4".to_vec()
    );
    std::fs::remove_dir_all(&dir).unwrap();
}

#[test]
fn model_formats_not_imported_say_why() {
    let reason = |name: &str| unsupported_format(Path::new(name));
    assert!(reason("Assets/Box.3DS").unwrap().contains("3DS"));
    assert!(reason("Assets/Box.max").unwrap().contains("Windows only"));
    for imported in [
        "Assets/Box.fbx",
        "Assets/Box.obj",
        "Assets/Box.dae",
        "Assets/Scene.blend",
        "Assets/Box.prefab",
    ] {
        assert_eq!(reason(imported), None, "{imported}");
    }
}

#[test]
fn the_model_kinds_formats_are_imported_or_reported() {
    for format in [
        "fbx", "obj", "blend", "dae", "3ds", "dxf", "max", "ma", "mb",
    ] {
        assert!(is_model_format(format), "{format}");
        let file = format!("Assets/Model.{format}");
        assert_eq!(
            EXTENSIONS.contains(&format),
            unsupported_format(Path::new(&file)).is_none(),
            "{format}"
        );
    }
    assert!(!is_model_format("prefab"));
}

/// A meta of a new model (`fileIdsGeneration: 2`) with the rig `animation_type`/`avatar_setup`.
fn new_model(animation_type: i32, avatar_setup: i32) -> Value {
    meta(&format!(
        "ModelImporter:\n  serializedVersion: 22200\n  fileIdsGeneration: 2\n  animationType: {animation_type}\n  avatarSetup: {avatar_setup}\n"
    ))
}

/// A file of tests/projects/brokenmodel/Assets/Models.
fn broken_model(name: &str) -> Vec<u8> {
    let path = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/brokenmodel/Assets/Models")
        .join(name);
    std::fs::read(&path).unwrap_or_else(|e| panic!("{}: {e}", path.display()))
}

#[test]
fn a_file_that_does_not_read_imports_as_an_empty_root() {
    // tests/projects/brokenmodel: the Editor imports such a file as an empty root named after
    // it, never failing the import, and tells by its content what to log.
    use ModelReadError::{Corrupted, Unreadable};
    let cases: [(&str, Option<ModelReadError>); 13] = [
        ("Garbage.fbx", Some(Unreadable)),
        ("Empty.fbx", Some(Unreadable)),
        ("Zeros.fbx", Some(Unreadable)),
        ("Lfs.fbx", Some(Unreadable)),
        ("Html.fbx", Some(Unreadable)),
        ("Truncated.fbx", Some(Corrupted)),
        ("CutBinary.fbx", Some(Corrupted)),
        ("CutAscii.fbx", None),
        ("CutToken.fbx", None),
        ("Empty.obj", None),
        ("Garbage.obj", None),
        // Files the loader reads, for the control.
        ("CutLine.fbx", None),
        ("Tri.obj", None),
    ];
    // A model with one node: its root takes the same ids (the Editor's: brokenmodel */fileids).
    let tri = ModelImporter::default()
        .import(
            Path::new("Tri.obj"),
            &broken_model("Tri.obj"),
            &new_model(2, 0),
        )
        .unwrap();
    for (name, expected) in cases {
        let model = ModelImporter::default()
            .import(Path::new(name), &broken_model(name), &new_model(2, 0))
            .unwrap_or_else(|e| panic!("{name}: {e:#}"));
        assert_eq!(model.read_error, expected, "{name}");
        let root = &model.nodes[0];
        assert_eq!(root.name, name.split('.').next().unwrap());
        assert_eq!(root.game_object.id, tri.nodes[0].game_object.id, "{name}");
        assert_eq!(root.transform.id, tri.nodes[0].transform.id, "{name}");
        if matches!(name, "CutLine.fbx" | "Tri.obj") {
            continue;
        }
        assert_eq!(model.nodes.len(), 1, "{name}");
        assert!(root.renderer.is_none() && root.children.is_empty());
        assert_eq!(
            (root.position, root.rotation, root.scale),
            ([0.0; 3], [0.0, 0.0, 0.0, 1.0], [1.0; 3]),
            "{name}"
        );
        assert!(model.meshes.is_empty() && model.materials.is_empty() && model.clips.is_empty());
        assert_eq!((model.animator, model.avatar), (None, None), "{name}");
        // Only an ASCII FBX the loader rejects says that nothing of it is imported.
        assert_eq!(
            model.warnings.len(),
            usize::from(matches!(name, "CutAscii.fbx" | "CutToken.fbx")),
            "{name}: {:?}",
            model.warnings
        );
    }
}

#[test]
fn a_real_fbx_version_the_loader_does_not_read_still_fails_the_import() {
    // A whole binary FBX naming version 8000: a file of a version the Editor may read, not
    // content that does not read.
    let mut bytes = broken_model("CutBinary.fbx");
    bytes.truncate(23);
    let whole = std::fs::read(
        Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/lightmapuvs/Assets/Resources/Repair/Lines.fbx"),
    )
    .unwrap();
    bytes.extend_from_slice(&8000u32.to_le_bytes());
    bytes.extend_from_slice(&whole[27..]);
    let error = ModelImporter::default()
        .import(Path::new("Future.fbx"), &bytes, &new_model(2, 0))
        .unwrap_err();
    assert!(format!("{error:#}").contains("8000"), "{error:#}");
}

#[test]
fn a_whole_ascii_fbx_the_loader_rejects_says_so() {
    // A whole file (no block left open) is not one cut short: the Editor may read it, so its
    // empty root comes with Unbound's error, not silently (not measured).
    let whole = std::fs::read(
        Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetpostprocessors/Assets/Models/UserProps.fbx"),
    )
    .unwrap();
    let mut bom = b"\xEF\xBB\xBF".to_vec();
    bom.extend_from_slice(&whole);
    let text = String::from_utf8(whole).unwrap();
    let bad_token = text.replacen("\t\t\ta: 0,2,3,-2", "\t\t @@@ \ta: 0,2,3,-2", 1);
    assert_ne!(bad_token, text);
    for (name, bytes) in [("Bom.fbx", bom), ("BadToken.fbx", bad_token.into_bytes())] {
        let model = ModelImporter::default()
            .import(Path::new(name), &bytes, &new_model(2, 0))
            .unwrap_or_else(|e| panic!("{name}: {e:#}"));
        let Some(error @ ModelReadError::Unread(_)) = &model.read_error else {
            panic!("{name}: {:?}", model.read_error);
        };
        assert!(
            error
                .message("/p", "Assets/X.fbx")
                .starts_with("Unbound: 'Assets/X.fbx'")
        );
        assert_eq!(model.nodes.len(), 1, "{name}");
        assert!(model.warnings.is_empty(), "{name}: {:?}", model.warnings);
    }
}

#[test]
fn an_ascii_fbx_cut_short_leaves_blocks_open() {
    // tests/projects/brokenmodel's cuts, and a whole file.
    for (name, open) in [
        ("CutAscii.fbx", 2),
        ("CutToken.fbx", 3),
        ("CutLine.fbx", 1),
        ("CutModel.fbx", 1),
    ] {
        assert_eq!(ascii_fbx_open_blocks(&broken_model(name)), open, "{name}");
    }
    assert_eq!(
        ascii_fbx_open_blocks(b"; a { comment\nA:  {\n\tB: \"}\"\n}\n"),
        0
    );
}

#[test]
fn an_ascii_fbx_starts_with_its_header_block() {
    assert!(is_ascii_fbx(
        b"; FBX 7.4.0 project file\n; ---\n\nFBXHeaderExtension:  {\n"
    ));
    assert!(is_ascii_fbx(b"\xEF\xBB\xBFFBXHeaderExtension:  {\n"));
    assert!(!is_ascii_fbx(b"; FBX 7.4.0 project file\n"));
    assert!(!is_ascii_fbx(
        b"version https://git-lfs.github.com/spec/v1\n"
    ));
    assert!(!is_ascii_fbx(b""));
}

#[test]
fn a_file_that_does_not_read_keeps_what_its_rig_adds_to_the_root() {
    // tests/projects/brokenmodel RigGeneric, RigHumanoid (Animator and Avatar), RigLegacy
    // (Animation).
    for (animation_type, avatar_setup, animator, avatar) in [
        (2, 1, true, true),
        (3, 1, true, true),
        (1, 0, true, false),
        (2, 0, false, false),
    ] {
        let model = ModelImporter::default()
            .import(
                Path::new("Rig.fbx"),
                b"not a model\n",
                &new_model(animation_type, avatar_setup),
            )
            .unwrap();
        assert_eq!(model.read_error, Some(ModelReadError::Unreadable));
        assert_eq!(
            (model.animator.is_some(), model.avatar.is_some()),
            (animator, avatar),
            "animationType {animation_type}"
        );
    }
}

#[test]
fn a_model_read_error_names_the_file_as_the_editor_logs_it() {
    assert_eq!(
        ModelReadError::Unreadable.message("/project/", "Assets/Models/Garbage.fbx"),
        "ImportFBX Errors:\nCouldn't read file /project/Assets/Models/Garbage.fbx.\nNone of the registered readers can process the file\n\n"
    );
    assert_eq!(
        ModelReadError::Corrupted.message("/project", "Assets/Models/Garbage.fbx"),
        "ImportFBX Errors:\nCouldn't import file /project/Assets/Models/Garbage.fbx.\nFile is corrupted: 'Garbage.fbx'\n\n"
    );
}

#[test]
fn model_settings_reads_last_human_description_avatar_source() {
    let modern = meta(
        "ModelImporter:\n  serializedVersion: 22200\n  avatarSetup: 2\n  lastHumanDescriptionAvatarSource: {fileID: 9000000, guid: a27eba44c20c79374a4695b6683fbfc6, type: 3}\n",
    );
    let settings = ModelSettings::read(&modern);
    assert_eq!(settings.avatar_setup, 2);
    let src = settings
        .source_avatar
        .expect("source_avatar should be parsed");
    assert_eq!(src.file_id, 9000000);
    assert_eq!(src.guid.to_string(), "a27eba44c20c79374a4695b6683fbfc6");

    let null_ref = meta(
        "ModelImporter:\n  serializedVersion: 22200\n  lastHumanDescriptionAvatarSource: {instanceID: 0}\n",
    );
    assert!(ModelSettings::read(&null_ref).source_avatar.is_none());
}

#[test]
fn fbx_cameras_lights_and_animated_user_properties_import_as_measured() {
    let dir = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/assetpostprocessors2/Assets/Models");
    let fbx = std::fs::read(dir.join("FullModel.fbx")).expect("FullModel.fbx");
    let full_meta =
        meta(&std::fs::read_to_string(dir.join("FullModel.fbx.meta")).expect("FullModel.fbx.meta"));
    let model = ModelImporter::default()
        .import(Path::new("Assets/Models/FullModel.fbx"), &fbx, &full_meta)
        .expect("import FullModel.fbx");

    // Perspective physical camera (ACam)
    let acam = model
        .nodes
        .iter()
        .find(|n| n.name == "ACam")
        .and_then(|n| n.camera.as_ref())
        .expect("ACam camera");
    assert!(!acam.orthographic);
    assert!(acam.use_physical_properties);
    assert!((acam.near_clip_plane - 50.0).abs() < 1e-3);
    assert!((acam.far_clip_plane - 25000.0).abs() < 1e-1);
    assert!((acam.field_of_view - 37.8493).abs() < 1e-3);
    assert!((acam.orthographic_size - 3.4286).abs() < 1e-3);
    assert!((acam.focal_length - 35.0).abs() < 1e-3);
    assert!((acam.sensor_size[0] - 36.0).abs() < 1e-2);
    assert!((acam.sensor_size[1] - 24.0).abs() < 1e-2);
    assert!((acam.lens_shift[0] - 0.0706).abs() < 1e-3);
    assert!((acam.lens_shift[1] - -0.0529).abs() < 1e-3);
    assert!((acam.focus_distance - 12.5).abs() < 1e-3);
    assert_eq!(acam.gate_fit, 1);

    // Orthographic camera (OrthoCam)
    let ortho = model
        .nodes
        .iter()
        .find(|n| n.name == "OrthoCam")
        .and_then(|n| n.camera.as_ref())
        .expect("OrthoCam camera");
    assert!(ortho.orthographic);
    assert!(!ortho.use_physical_properties);
    assert!((ortho.near_clip_plane - 25.0).abs() < 1e-3);
    assert!((ortho.far_clip_plane - 10000.0).abs() < 1e-1);
    assert!((ortho.orthographic_size - 5.7735).abs() < 1e-3);

    // Spot, Directional, and Point lights
    let spot = model
        .nodes
        .iter()
        .find(|n| n.name == "BLight")
        .and_then(|n| n.light.as_ref())
        .expect("BLight");
    assert_eq!(spot.light_type, 0);
    assert!((spot.intensity - 2.0).abs() < 1e-4);
    assert!((spot.range - 15.0).abs() < 1e-4);
    assert!((spot.spot_angle - 40.0).abs() < 1e-4);
    assert_eq!(spot.shadows, 1);

    let dir_light = model
        .nodes
        .iter()
        .find(|n| n.name == "DirLight")
        .and_then(|n| n.light.as_ref())
        .expect("DirLight");
    assert_eq!(dir_light.light_type, 1);
    assert!((dir_light.intensity - 1.5).abs() < 1e-4);
    assert_eq!(dir_light.shadows, 0);

    let point = model
        .nodes
        .iter()
        .find(|n| n.name == "PointLight")
        .and_then(|n| n.light.as_ref())
        .expect("PointLight");
    assert_eq!(point.light_type, 2);
    assert!((point.intensity - 0.5).abs() < 1e-4);
    assert!((point.range - 12.0).abs() < 1e-4);
    assert_eq!(point.shadows, 1);

    // Animated user properties: only A+U properties are extracted, never A-only non-user props.
    let anim_names: Vec<&str> = model
        .animated_user_properties
        .iter()
        .map(|p| p.name.as_str())
        .collect();
    assert_eq!(anim_names, vec!["animWeight", "animRetarget"]);
    assert_eq!(model.takes.len(), 1);
    assert_eq!(model.takes[0].name, "Take001");

    // Control: disabling importCameras / importLights / importAnimatedCustomProperties omits them.
    let disabled_meta = meta(
        &std::fs::read_to_string(dir.join("NoCamLight.fbx.meta")).expect("NoCamLight.fbx.meta"),
    );
    let disabled = ModelImporter::default()
        .import(
            Path::new("Assets/Models/NoCamLight.fbx"),
            &fbx,
            &disabled_meta,
        )
        .expect("import NoCamLight.fbx");
    assert!(disabled.nodes.iter().all(|n| n.camera.is_none()));
    assert!(disabled.nodes.iter().all(|n| n.light.is_none()));
    assert!(disabled.animated_user_properties.is_empty());

    // Trimmed/split clip slices and time-shifts default animated user property curves natively.
    let split_meta = meta(
        "ModelImporter:\n  serializedVersion: 22200\n  importAnimation: 1\n  animationType: 2\n  animations:\n    importAnimatedCustomProperties: 1\n    clipAnimations:\n    - name: SecondHalf\n      takeName: Take001\n      firstFrame: 15\n      lastFrame: 30\n",
    );
    let split = ModelImporter::default()
        .import(Path::new("Assets/Models/FullModel.fbx"), &fbx, &split_meta)
        .expect("import split clip");
    let clip = split
        .clips
        .iter()
        .find(|c| c.name == "SecondHalf")
        .expect("SecondHalf clip");
    let weight = clip
        .parameters
        .iter()
        .find(|p| p.name == "animWeight")
        .expect("animWeight parameter curve");
    assert_eq!(weight.keys.len(), 2);
    assert!((weight.keys[0].time - 0.0).abs() < 1e-4);
    assert!((weight.keys[0].value - 1.0).abs() < 1e-4);
    assert!((weight.keys[1].time - 0.5).abs() < 1e-4);
    assert!((weight.keys[1].value - 0.5).abs() < 1e-4);
}

#[test]
fn fbx_empty_animation_curve_nodes_and_remove_constant_scale_curves() {
    let dir = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/modelanimempty/Assets/Resources/Models");
    let import_model = |name: &str| {
        let fbx = std::fs::read(dir.join(format!("{name}.fbx"))).expect("read fbx");
        let m = meta(
            &std::fs::read_to_string(dir.join(format!("{name}.fbx.meta"))).expect("read meta"),
        );
        ModelImporter::default()
            .import(&dir.join(format!("{name}.fbx")), &fbx, &m)
            .expect("import model")
    };
    let channel_summary = |clip: &ModelClip| -> Vec<(String, [bool; 3])> {
        clip.curves
            .iter()
            .map(|c| {
                (
                    c.path.clone(),
                    [
                        !c.positions.is_empty(),
                        !c.rotations.is_empty(),
                        !c.scales.is_empty(),
                    ],
                )
            })
            .collect()
    };

    fn non_preview(model: &ImportedModel) -> Vec<&ModelClip> {
        model.clips.iter().filter(|c| !c.preview).collect()
    }

    // Single-layer Generic (Off, KeyframeReduction, Optimal) and Legacy (Off, Optimal):
    // empty curve nodes (matching or differing defaults), 0-key curves, and out-of-span curves
    // emit nothing; single-axis and constant keyed curves are preserved.
    let expected_channels = vec![
        ("ConstDiffer".to_string(), [true, true, true]),
        ("ConstMatch".to_string(), [true, true, true]),
        ("ConstScaleNonUnitSame".to_string(), [false, false, true]),
        ("ConstScaleNonUnitToOne".to_string(), [false, false, true]),
        ("CubicScalePulse".to_string(), [false, false, true]),
        ("Driver".to_string(), [true, false, false]),
        ("SingleAxisConst".to_string(), [true, false, false]),
        ("SingleAxisScale".to_string(), [false, false, true]),
        ("SingleAxisVary".to_string(), [false, true, false]),
    ];
    for name in [
        "ChannelsGenericOff",
        "ChannelsGenericReduced",
        "ChannelsGenericOptimal",
        "ChannelsLegacyOff",
        "ChannelsLegacyOptimal",
    ] {
        let model = import_model(name);
        let clips = non_preview(&model);
        assert_eq!(clips.len(), 1, "{name}: clip count");
        assert_eq!(
            channel_summary(clips[0]),
            expected_channels,
            "{name}: emitted channels"
        );
    }

    // Unkeyed translation and scale axes on a non-pivoted single-layer stack use the node's rest
    // Lcl property rather than the curve node's d|X/Y/Z default, whereas unkeyed rotation axes
    // keep the curve node's d|X/Y/Z default (measured: tests/projects/modelanimempty).
    let generic_off = import_model("ChannelsGenericOff");
    let generic_off_clip = non_preview(&generic_off)[0];
    let single_const = generic_off_clip
        .curves
        .iter()
        .find(|c| c.path == "SingleAxisConst")
        .expect("SingleAxisConst");
    // Rest Lcl Translation = (10, 20, 30) cm -> (-0.1, 0.2, 0.3) m; curve node had d|Y=999.
    let p = single_const.positions[0].value;
    assert!((p[0] - -0.1).abs() < 1e-4, "keyed X: {p:?}");
    assert!((p[1] - 0.2).abs() < 1e-4, "rest Y: {p:?}");
    assert!((p[2] - 0.3).abs() < 1e-4, "rest Z: {p:?}");

    let single_scale = generic_off_clip
        .curves
        .iter()
        .find(|c| c.path == "SingleAxisScale")
        .expect("SingleAxisScale");
    // Rest Lcl Scaling = (2, 3, 4); curve node had d|Y=50, d|Z=60, only d|X keyed to 2.5.
    let ss = single_scale.scales[0].value;
    assert!((ss[0] - 2.5).abs() < 1e-4, "keyed X scale: {ss:?}");
    assert!((ss[1] - 3.0).abs() < 1e-4, "rest Y scale: {ss:?}");
    assert!((ss[2] - 4.0).abs() < 1e-4, "rest Z scale: {ss:?}");

    let single_vary = generic_off_clip
        .curves
        .iter()
        .find(|c| c.path == "SingleAxisVary")
        .expect("SingleAxisVary");
    // Lcl Rotation: rest X=10 deg, curve node d|X=85 deg (unkeyed), Y keyed 0->45 deg.
    // At t=0, Euler(85, 0, 0) in FBX -> Unity quaternion x=sin(42.5°), w=cos(42.5°).
    let r = single_vary.rotations[0].value;
    let half_85 = 42.5_f32.to_radians();
    assert!(
        (r[0].abs() - half_85.sin()).abs() < 1e-3,
        "rot default X: {r:?}"
    );
    assert!(
        (r[3].abs() - half_85.cos()).abs() < 1e-3,
        "rot default W: {r:?}"
    );

    // CubicScalePulse bows to 2.5 at t=0.5 when removeConstantScaleCurves is off.
    let cubic_pulse = generic_off_clip
        .curves
        .iter()
        .find(|c| c.path == "CubicScalePulse")
        .expect("CubicScalePulse");
    let mid_scale = cubic_pulse.scales[15].value;
    assert!(
        (mid_scale[0] - 2.5).abs() < 1e-3,
        "cubic pulse mid X: {mid_scale:?}"
    );

    // removeConstantScaleCurves: 1 drops ConstMatch's scale, ConstScaleNonUnitSame, and
    // CubicScalePulse while keeping ConstDiffer's scale, ConstScaleNonUnitToOne, SingleAxisScale,
    // and ConstMatch's translation/rotation on Generic and Legacy.
    let expected_no_const_scale = vec![
        ("ConstDiffer".to_string(), [true, true, true]),
        ("ConstMatch".to_string(), [true, true, false]),
        ("ConstScaleNonUnitToOne".to_string(), [false, false, true]),
        ("Driver".to_string(), [true, false, false]),
        ("SingleAxisConst".to_string(), [true, false, false]),
        ("SingleAxisScale".to_string(), [false, false, true]),
        ("SingleAxisVary".to_string(), [false, true, false]),
    ];
    for name in [
        "ChannelsGenericRemoveConstScale",
        "ChannelsLegacyRemoveConstScale",
    ] {
        let model = import_model(name);
        let clips = non_preview(&model);
        assert_eq!(clips.len(), 1, "{name}: clip count");
        assert_eq!(
            channel_summary(clips[0]),
            expected_no_const_scale,
            "{name}: removeConstantScaleCurves"
        );
    }

    // Non-dyadic decimal rest scale (0.1) is recognized as constant rest scale in f32, and
    // unkeyed Lcl Scaling axes use rest Lcl Scaling rather than the curve node's d|Y/Z defaults.
    let decimal_scale_fbx = b"; FBX 7.4.0 project file
FBXHeaderExtension:  {
    FBXHeaderVersion: 1003
    FBXVersion: 7400
}
GlobalSettings:  {
    Version: 1000
    Properties70:  {
        P: \"UpAxis\", \"int\", \"Integer\", \"\",1
        P: \"UpAxisSign\", \"int\", \"Integer\", \"\",1
        P: \"FrontAxis\", \"int\", \"Integer\", \"\",2
        P: \"FrontAxisSign\", \"int\", \"Integer\", \"\",1
        P: \"CoordAxis\", \"int\", \"Integer\", \"\",0
        P: \"CoordAxisSign\", \"int\", \"Integer\", \"\",1
        P: \"UnitScaleFactor\", \"double\", \"Number\", \"\",100
        P: \"TimeMode\", \"enum\", \"\", \"\",6
    }
}
Objects:  {
    Model: 10, \"Model::Root\", \"Null\" {
        Version: 232
        Properties70:  {
            P: \"Lcl Scaling\", \"Lcl Scaling\", \"\", \"A\",0.1,0.1,0.1
        }
    }
    Model: 11, \"Model::Child\", \"Null\" {
        Version: 232
        Properties70:  {
            P: \"Lcl Scaling\", \"Lcl Scaling\", \"\", \"A\",0.1,0.1,0.1
        }
    }
    Model: 12, \"Model::PartialScale\", \"Null\" {
        Version: 232
        Properties70:  {
            P: \"Lcl Scaling\", \"Lcl Scaling\", \"\", \"A\",2,3,4
        }
    }
    AnimationStack: 20, \"AnimStack::Take 001\", \"\" {
        Properties70:  {
            P: \"LocalStart\", \"KTime\", \"Time\", \"\",0
            P: \"LocalStop\", \"KTime\", \"Time\", \"\",46186158000
        }
    }
    AnimationLayer: 21, \"AnimLayer::BaseLayer\", \"\" {
    }
    AnimationCurveNode: 30, \"AnimCurveNode::S\", \"\" {
        Properties70:  {
            P: \"d|X\", \"Number\", \"\", \"A\",0.1
            P: \"d|Y\", \"Number\", \"\", \"A\",0.1
            P: \"d|Z\", \"Number\", \"\", \"A\",0.1
        }
    }
    AnimationCurve: 31, \"AnimCurve::\", \"\" {
        Default: 0.1
        KeyVer: 4008
        KeyTime: *2 { a: 0,46186158000 }
        KeyValueFloat: *2 { a: 0.1,0.1 }
        KeyAttrFlags: *1 { a: 24836 }
        KeyAttrDataFloat: *4 { a: 0,0,0,0 }
        KeyAttrRefCount: *1 { a: 2 }
    }
    AnimationCurveNode: 40, \"AnimCurveNode::T\", \"\" {
        Properties70:  {
            P: \"d|X\", \"Number\", \"\", \"A\",0
            P: \"d|Y\", \"Number\", \"\", \"A\",0
            P: \"d|Z\", \"Number\", \"\", \"A\",0
        }
    }
    AnimationCurve: 41, \"AnimCurve::\", \"\" {
        Default: 0
        KeyVer: 4008
        KeyTime: *2 { a: 0,46186158000 }
        KeyValueFloat: *2 { a: 0,1 }
        KeyAttrFlags: *1 { a: 24836 }
        KeyAttrDataFloat: *4 { a: 0,0,0,0 }
        KeyAttrRefCount: *1 { a: 2 }
    }
    AnimationCurveNode: 50, \"AnimCurveNode::S\", \"\" {
        Properties70:  {
            P: \"d|X\", \"Number\", \"\", \"A\",2
            P: \"d|Y\", \"Number\", \"\", \"A\",50
            P: \"d|Z\", \"Number\", \"\", \"A\",0
        }
    }
    AnimationCurve: 51, \"AnimCurve::\", \"\" {
        Default: 2.5
        KeyVer: 4008
        KeyTime: *2 { a: 0,46186158000 }
        KeyValueFloat: *2 { a: 2.5,2.5 }
        KeyAttrFlags: *1 { a: 24836 }
        KeyAttrDataFloat: *4 { a: 0,0,0,0 }
        KeyAttrRefCount: *1 { a: 2 }
    }
}
Connections:  {
    C: \"OO\",10,0
    C: \"OO\",11,10
    C: \"OO\",12,10
    C: \"OO\",21,20
    C: \"OO\",30,21
    C: \"OP\",30,11,\"Lcl Scaling\"
    C: \"OP\",31,30,\"d|X\"
    C: \"OO\",40,21
    C: \"OP\",40,11,\"Lcl Translation\"
    C: \"OP\",41,40,\"d|X\"
    C: \"OO\",50,21
    C: \"OP\",50,12,\"Lcl Scaling\"
    C: \"OP\",51,50,\"d|X\"
}
";
    let remove_scale_meta = meta(
        "ModelImporter:\n  serializedVersion: 22200\n  importAnimation: 1\n  animationType: 2\n  animations:\n    removeConstantScaleCurves: 1\n",
    );
    let dec = ModelImporter::default()
        .import(
            Path::new("Assets/Models/DecimalScale.fbx"),
            decimal_scale_fbx,
            &remove_scale_meta,
        )
        .expect("import DecimalScale.fbx");
    let dec_clip = non_preview(&dec)[0];
    assert_eq!(
        channel_summary(dec_clip),
        vec![
            ("Child".to_string(), [true, false, false]),
            ("PartialScale".to_string(), [false, false, true]),
        ]
    );
    let partial_s = dec_clip
        .curves
        .iter()
        .find(|c| c.path == "PartialScale")
        .expect("PartialScale")
        .scales[0]
        .value;
    assert!(
        (partial_s[0] - 2.5).abs() < 1e-4,
        "keyed X scale: {partial_s:?}"
    );
    assert!(
        (partial_s[1] - 3.0).abs() < 1e-4,
        "rest Y scale: {partial_s:?}"
    );
    assert!(
        (partial_s[2] - 4.0).abs() < 1e-4,
        "rest Z scale (zero default): {partial_s:?}"
    );

    // Multi-layer AnimStack: layers are baked so all curve-node bones emit position curves,
    // and a 0-key custom user property curve on layer 0 does not shadow layer 1's keyed curve.
    let multi = import_model("MultiLayer");
    let multi_clip = non_preview(&multi)[0];
    assert_eq!(
        channel_summary(multi_clip),
        vec![
            ("Driver".to_string(), [true, false, false]),
            ("EmptyBothLayers".to_string(), [true, false, false]),
            ("EmptyThenKeyed".to_string(), [true, false, false]),
            ("KeyedThenEmpty".to_string(), [true, false, false]),
            ("ZeroKeyThenKeyed".to_string(), [true, false, false]),
        ]
    );
    assert_eq!(
        multi_clip
            .parameters
            .iter()
            .map(|p| p.name.as_str())
            .collect::<Vec<_>>(),
        vec!["CustomVal"]
    );

    // Pivoted nodes: unreferenced or empty curve node emits nothing; keyed rotation or scale
    // emits T/R/S evaluated from the full FBX transform (ScalePivotPartial keeps d|Y=50, d|Z=60).
    let pivoted = import_model("Pivoted");
    let pivoted_clip = non_preview(&pivoted)[0];
    assert_eq!(
        channel_summary(pivoted_clip),
        vec![
            ("Driver".to_string(), [true, false, false]),
            ("PivotKeyedRot".to_string(), [true, true, true]),
            ("ScalePivotPartial".to_string(), [true, true, true]),
        ]
    );
    let sp = pivoted_clip
        .curves
        .iter()
        .find(|c| c.path == "ScalePivotPartial")
        .expect("ScalePivotPartial");
    assert!(
        (sp.scales[0].value[1] - 50.0).abs() < 1e-4,
        "pivoted scale Y"
    );
    assert!(
        (sp.scales[0].value[2] - 60.0).abs() < 1e-4,
        "pivoted scale Z"
    );
    assert!(
        (sp.positions[0].value[1] - -19.4).abs() < 1e-3,
        "pivoted position Y: {:?}",
        sp.positions[0].value
    );

    // Blendshapes and custom user properties: empty and 0-key curves are dropped; keyed stay.
    let extras = import_model("Extras");
    let extras_clip = non_preview(&extras)[0];
    assert_eq!(
        extras_clip
            .floats
            .iter()
            .map(|f| f.attribute.as_str())
            .collect::<Vec<_>>(),
        vec!["blendShape.ShapeKeyed"]
    );
    assert_eq!(
        extras_clip
            .parameters
            .iter()
            .map(|p| p.name.as_str())
            .collect::<Vec<_>>(),
        vec!["UserKeyed"]
    );

    // Humanoid: all nodes in baked.nodes keep full T/R/S in `curves` for muscle conversion,
    // while `human_transforms` / `human_transform_channels` restrict non-humanoid extra bones to
    // only their animated channels (MaskNone keeps none; MaskModel keeps ExtraKeyed position only,
    // not ExtraEmpty).
    let human_none = import_model("HumanMaskNone");
    let human_none_clip = non_preview(&human_none)[0];
    assert_eq!(human_none_clip.human_transforms.as_deref(), Some(&[][..]));
    assert!(human_none_clip.human_transform_channels.is_empty());
    let human_model = import_model("HumanMaskModel");
    let human_model_clip = non_preview(&human_model)[0];
    let hips = human_model_clip
        .curves
        .iter()
        .find(|c| c.path == "Hips")
        .expect("Hips conversion curve");
    assert!(!hips.positions.is_empty());
    assert!(!hips.rotations.is_empty());
    assert!(!hips.scales.is_empty());
    assert!(
        human_model_clip
            .human_transforms
            .as_ref()
            .is_some_and(|t| t.iter().any(|p| p == "Hips/Spine/ExtraKeyed")
                && t.iter().all(|p| p != "Hips/Spine/ExtraEmpty"))
    );
    assert_eq!(
        human_model_clip
            .human_transform_channels
            .iter()
            .find(|(p, _)| p == "Hips/Spine/ExtraKeyed")
            .map(|&(_, bits)| bits),
        Some(1)
    );

    // Take with only empty AnimationCurveNodes imports no clips.
    let all_empty = import_model("AllEmptyTake");
    assert!(all_empty.clips.is_empty());
}

#[test]
fn reads_humanoid_auto_mapping_and_extra_root_settings() {
    let defaults = ModelSettings::read(&meta("ModelImporter:\n  animationType: 3\n"));
    assert!(defaults.auto_generate_avatar_mapping_if_unspecified);
    assert!(!defaults.has_extra_root);
    assert!(defaults.add_humanoid_extra_root_only_when_using_avatar);

    let legacy = ModelSettings::read(&meta(
        "ModelImporter:\n  serializedVersion: 20200\n  animationType: 3\n  avatarSetup: 1\n  autoGenerateAvatarMappingIfUnspecified: 0\n  humanDescription:\n    hasExtraRoot: 1\n",
    ));
    assert!(!legacy.auto_generate_avatar_mapping_if_unspecified);
    assert!(legacy.has_extra_root);
    assert!(!legacy.add_humanoid_extra_root_only_when_using_avatar);

    let explicit = ModelSettings::read(&meta(
        "ModelImporter:\n  serializedVersion: 20200\n  animationType: 3\n  avatarSetup: 1\n  autoGenerateAvatarMappingIfUnspecified: 1\n  addHumanoidExtraRootOnlyWhenUsingAvatar: 1\n  humanDescription:\n    hasExtraRoot: 1\n",
    ));
    assert!(explicit.auto_generate_avatar_mapping_if_unspecified);
    assert!(explicit.has_extra_root);
    assert!(explicit.add_humanoid_extra_root_only_when_using_avatar);
}

fn import_fbx_text(name: &str, fbx: &str, meta_text: &str) -> ImportedModel {
    ModelImporter::default()
        .import(Path::new(name), fbx.as_bytes(), &meta(meta_text))
        .expect("import ASCII FBX")
}

#[test]
fn duplicate_node_names_match_collision_strategies_and_file_order_mesh_ids() {
    // ZParent precedes AParent in FBX file order, each owning a mesh node named `Part` with
    // distinct triangle counts; Triples owns three sibling `Dup` nodes at x = 1, 2, 3;
    // Chained owns `Box`, `Box 1`, `Box` at x = 10, 20, 30.
    let fbx = r#"; FBX 7.4.0 project file
FBXHeaderExtension:  {
	FBXHeaderVersion: 1003
	FBXVersion: 7400
}
GlobalSettings:  {
	Version: 1000
	Properties70:  {
		P: "UpAxis", "int", "Integer", "",1
		P: "UpAxisSign", "int", "Integer", "",1
		P: "FrontAxis", "int", "Integer", "",2
		P: "FrontAxisSign", "int", "Integer", "",1
		P: "CoordAxis", "int", "Integer", "",0
		P: "CoordAxisSign", "int", "Integer", "",1
		P: "UnitScaleFactor", "double", "Number", "",100
	}
}
Objects:  {
	Geometry: 100, "Geometry::PartZ", "Mesh" {
		Vertices: *9 { a: 0,0,0, 1,0,0, 0,1,0 }
		PolygonVertexIndex: *3 { a: 0,1,-3 }
	}
	Geometry: 101, "Geometry::PartA", "Mesh" {
		Vertices: *12 { a: 0,0,0, 1,0,0, 1,1,0, 0,1,0 }
		PolygonVertexIndex: *4 { a: 0,1,2,-4 }
	}
	Geometry: 102, "Geometry::Unit", "Mesh" {
		Vertices: *9 { a: 0,0,0, 1,0,0, 0,1,0 }
		PolygonVertexIndex: *3 { a: 0,1,-3 }
	}
	Model: 200, "Model::ZParent", "Null" { Version: 232 }
	Model: 201, "Model::Part", "Mesh" { Version: 232 }
	Model: 202, "Model::AParent", "Null" { Version: 232 }
	Model: 203, "Model::Part", "Mesh" { Version: 232 }
	Model: 204, "Model::Triples", "Null" { Version: 232 }
	Model: 205, "Model::Dup", "Mesh" {
		Version: 232
		Properties70: { P: "Lcl Translation", "Lcl Translation", "", "A",-1,0,0 }
	}
	Model: 206, "Model::Dup", "Mesh" {
		Version: 232
		Properties70: { P: "Lcl Translation", "Lcl Translation", "", "A",-2,0,0 }
	}
	Model: 207, "Model::Dup", "Mesh" {
		Version: 232
		Properties70: { P: "Lcl Translation", "Lcl Translation", "", "A",-3,0,0 }
	}
	Model: 208, "Model::Chained", "Null" { Version: 232 }
	Model: 209, "Model::Box", "Null" {
		Version: 232
		Properties70: { P: "Lcl Translation", "Lcl Translation", "", "A",-10,0,0 }
	}
	Model: 210, "Model::Box 1", "Null" {
		Version: 232
		Properties70: { P: "Lcl Translation", "Lcl Translation", "", "A",-20,0,0 }
	}
	Model: 211, "Model::Box", "Null" {
		Version: 232
		Properties70: { P: "Lcl Translation", "Lcl Translation", "", "A",-30,0,0 }
	}
}
Connections:  {
	C: "OO",200,0
	C: "OO",201,200
	C: "OO",100,201
	C: "OO",202,0
	C: "OO",203,202
	C: "OO",101,203
	C: "OO",204,0
	C: "OO",205,204
	C: "OO",102,205
	C: "OO",206,204
	C: "OO",102,206
	C: "OO",207,204
	C: "OO",102,207
	C: "OO",208,0
	C: "OO",209,208
	C: "OO",210,208
	C: "OO",211,208
}
"#;
    let node_path = |model: &ImportedModel, idx: usize| -> String {
        let mut parts = Vec::new();
        let mut cur = Some(idx as u32);
        while let Some(i) = cur {
            let n = &model.nodes[i as usize];
            if n.parent.is_none() {
                break;
            }
            parts.push(n.name.as_str());
            cur = n.parent;
        }
        parts.reverse();
        parts.join("/")
    };
    let find = |model: &ImportedModel, path: &str| -> usize {
        (0..model.nodes.len())
            .find(|&i| node_path(model, i) == path)
            .unwrap_or_else(|| panic!("missing node {path}"))
    };
    let mesh_fid = |model: &ImportedModel, path: &str| -> i64 {
        let r = model.nodes[find(model, path)].renderer.as_ref().unwrap();
        model.meshes[r.mesh as usize].file_id.id
    };
    let part_fid_0 = hashed_file_id("Mesh", "Part", 0);
    let part_fid_1 = hashed_file_id("Mesh", "Part", 1);

    // Strategy 1 (default for serializedVersion > 21201) + sortHierarchyByName: 1.
    let local_sorted = import_fbx_text(
        "Cross.fbx",
        fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    nodeNameCollisionStrategy: 1\n    sortHierarchyByName: 1\n",
    );
    assert_eq!(local_sorted.settings.node_name_collision_strategy, 1);
    // Cross-parent nodes keep their name; mesh fileIDs follow FBX file order (ZParent first).
    assert_eq!(mesh_fid(&local_sorted, "ZParent/Part"), part_fid_0);
    assert_eq!(mesh_fid(&local_sorted, "AParent/Part"), part_fid_1);
    // Top-level children are sorted alphabetically (AParent before ZParent).
    let top_sorted: Vec<&str> = local_sorted.nodes[0]
        .children
        .iter()
        .map(|&c| local_sorted.nodes[c as usize].name.as_str())
        .collect();
    assert_eq!(top_sorted, vec!["AParent", "Chained", "Triples", "ZParent"]);
    // Strategy 1 assigns suffixes to duplicate siblings in reverse order (3rd gets " 1", 2nd " 2").
    assert_eq!(
        local_sorted.nodes[find(&local_sorted, "Triples/Dup")].position[0],
        1.0
    );
    assert_eq!(
        local_sorted.nodes[find(&local_sorted, "Triples/Dup 1")].position[0],
        3.0
    );
    assert_eq!(
        local_sorted.nodes[find(&local_sorted, "Triples/Dup 2")].position[0],
        2.0
    );
    // Chained sibling collision skips existing "Box 1".
    assert_eq!(
        local_sorted.nodes[find(&local_sorted, "Chained/Box")].position[0],
        10.0
    );
    assert_eq!(
        local_sorted.nodes[find(&local_sorted, "Chained/Box 1")].position[0],
        20.0
    );
    assert_eq!(
        local_sorted.nodes[find(&local_sorted, "Chained/Box 2")].position[0],
        30.0
    );

    // Control: sortHierarchyByName: 0 keeps file order in hierarchy, same mesh fileIDs.
    let local_unsorted = import_fbx_text(
        "Cross.fbx",
        fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    nodeNameCollisionStrategy: 1\n    sortHierarchyByName: 0\n",
    );
    let top_unsorted: Vec<&str> = local_unsorted.nodes[0]
        .children
        .iter()
        .map(|&c| local_unsorted.nodes[c as usize].name.as_str())
        .collect();
    assert_eq!(
        top_unsorted,
        vec!["ZParent", "AParent", "Triples", "Chained"]
    );
    assert_eq!(mesh_fid(&local_unsorted, "ZParent/Part"), part_fid_0);
    assert_eq!(mesh_fid(&local_unsorted, "AParent/Part"), part_fid_1);

    // Strategy 0 (global): AParent/Part precedes ZParent/Part by parent path ("/AParent" < "/ZParent"),
    // so ZParent/Part is renamed "Part 1" while STILL receiving mesh fileID index 0 (file order).
    let global_sorted = import_fbx_text(
        "Cross.fbx",
        fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    nodeNameCollisionStrategy: 0\n    sortHierarchyByName: 1\n",
    );
    assert_eq!(global_sorted.settings.node_name_collision_strategy, 0);
    assert_eq!(mesh_fid(&global_sorted, "ZParent/Part 1"), part_fid_0);
    assert_eq!(mesh_fid(&global_sorted, "AParent/Part"), part_fid_1);
    // Strategy 0 keeps file order among duplicate siblings: 1st="Dup", 2nd="Dup 1", 3rd="Dup 2".
    assert_eq!(
        global_sorted.nodes[find(&global_sorted, "Triples/Dup")].position[0],
        1.0
    );
    assert_eq!(
        global_sorted.nodes[find(&global_sorted, "Triples/Dup 1")].position[0],
        2.0
    );
    assert_eq!(
        global_sorted.nodes[find(&global_sorted, "Triples/Dup 2")].position[0],
        3.0
    );
    // Chained collision in Strategy 0: first pass turns second "Box" into "Box 1", second pass
    // collides with existing "Box 1" and turns the later one into "Box 1 1".
    assert_eq!(
        global_sorted.nodes[find(&global_sorted, "Chained/Box")].position[0],
        10.0
    );
    assert_eq!(
        global_sorted.nodes[find(&global_sorted, "Chained/Box 1")].position[0],
        20.0
    );
    assert_eq!(
        global_sorted.nodes[find(&global_sorted, "Chained/Box 1 1")].position[0],
        30.0
    );

    // Legacy serializedVersion <= 21201 defaults to Strategy 0 when omitted, while explicit
    // nodeNameCollisionStrategy: 1 is respected; serializedVersion 21202 defaults to Strategy 1
    // when omitted (matches tests/projects/modeldupsplit).
    let legacy_omitted = import_fbx_text(
        "Cross.fbx",
        fbx,
        "ModelImporter:\n  serializedVersion: 21201\n",
    );
    assert_eq!(legacy_omitted.settings.node_name_collision_strategy, 0);
    assert_eq!(mesh_fid(&legacy_omitted, "ZParent/Part 1"), part_fid_0);
    assert_eq!(mesh_fid(&legacy_omitted, "AParent/Part"), part_fid_1);

    let legacy_explicit = import_fbx_text(
        "Cross.fbx",
        fbx,
        "ModelImporter:\n  serializedVersion: 21201\n  meshes:\n    nodeNameCollisionStrategy: 1\n",
    );
    assert_eq!(legacy_explicit.settings.node_name_collision_strategy, 1);
    assert_eq!(mesh_fid(&legacy_explicit, "ZParent/Part"), part_fid_0);
    assert_eq!(mesh_fid(&legacy_explicit, "AParent/Part"), part_fid_1);

    let v21202_omitted = import_fbx_text(
        "Cross.fbx",
        fbx,
        "ModelImporter:\n  serializedVersion: 21202\n",
    );
    assert_eq!(v21202_omitted.settings.node_name_collision_strategy, 1);
    assert_eq!(mesh_fid(&v21202_omitted, "ZParent/Part"), part_fid_0);
    assert_eq!(mesh_fid(&v21202_omitted, "AParent/Part"), part_fid_1);

    // Empty node names: Strategy 0 produces " 1", " 2"; Strategy 1 maps "" -> " " then "  1"
    // (matches tests/projects/modeldupsplit EmptyNameGlobal and EmptyNameLocal).
    let empty_fbx = r#"; FBX 7.4.0 project file
FBXHeaderExtension:  { FBXHeaderVersion: 1003 FBXVersion: 7400 }
Objects:  {
	Model: 300, "Model::", "Null" {
		Version: 232
		Properties70: { P: "Lcl Translation", "Lcl Translation", "", "A",-1,0,0 }
	}
	Model: 301, "Model::", "Null" {
		Version: 232
		Properties70: { P: "Lcl Translation", "Lcl Translation", "", "A",-2,0,0 }
	}
}
Connections:  {
	C: "OO",300,0
	C: "OO",301,0
}
"#;
    let empty_global = import_fbx_text(
        "Empty.fbx",
        empty_fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    nodeNameCollisionStrategy: 0\n",
    );
    assert_eq!(empty_global.nodes[1].name, " 1");
    assert_eq!(empty_global.nodes[2].name, " 2");
    let empty_local = import_fbx_text(
        "Empty.fbx",
        empty_fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    nodeNameCollisionStrategy: 1\n",
    );
    assert_eq!(empty_local.nodes[1].name, " ");
    assert_eq!(empty_local.nodes[2].name, "  1");

    // Single-root collapsing control: unique naming runs before the single top-level node
    // becomes the root, so a child sharing the top-level node's name collides under Strategy 0
    // and keeps its name under Strategy 1.
    let single_fbx = r#"; FBX 7.4.0 project file
FBXHeaderExtension:  { FBXHeaderVersion: 1003 FBXVersion: 7400 }
Objects:  {
	Model: 300, "Model::Same", "Null" { Version: 232 }
	Model: 301, "Model::Same", "Null" { Version: 232 }
}
Connections:  {
	C: "OO",300,0
	C: "OO",301,300
}
"#;
    let single_global = import_fbx_text(
        "Single.fbx",
        single_fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    nodeNameCollisionStrategy: 0\n",
    );
    assert_eq!(single_global.nodes[1].name, "Same 1");
    let single_local = import_fbx_text(
        "Single.fbx",
        single_fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    nodeNameCollisionStrategy: 1\n",
    );
    assert_eq!(single_local.nodes[1].name, "Same");
}

#[test]
fn calculated_tangents_normalize_zero_and_fallback_before_splitting() {
    // Matches tests/projects/modeldupsplit SplitCalc (Unity 6000.0.71f1):
    // - Horizontal floor quad (0..3) with valid UVs
    // - Vertical wall quad (0,1,4,5) with collinear top-down UVs (fallback tangent (1,0,0,-1))
    // - Separate degenerate zero-area collinear triangle (6,7,8): vertices 6 and 8 get zero
    //   MikkTSpace tangents normalized robustly to (0,1,0,-1); vertex 7 gets (-1,0,0,-1).
    let fbx = r#"; FBX 7.4.0 project file
FBXHeaderExtension:  { FBXHeaderVersion: 1003 FBXVersion: 7400 }
GlobalSettings:  {
	Version: 1000
	Properties70:  {
		P: "UpAxis", "int", "Integer", "",1
		P: "UpAxisSign", "int", "Integer", "",1
		P: "FrontAxis", "int", "Integer", "",2
		P: "FrontAxisSign", "int", "Integer", "",1
		P: "CoordAxis", "int", "Integer", "",0
		P: "CoordAxisSign", "int", "Integer", "",1
		P: "UnitScaleFactor", "double", "Number", "",1
	}
}
Objects:  {
	Geometry: 100, "Geometry::DegenUv", "Mesh" {
		Vertices: *30 {
			a: 0,0,0, 100,0,0, 100,0,100, 0,0,100,
			   100,-100,0, 0,-100,0,
			   200,0,0, 250,0,0, 300,0,0, 350,0,0
		}
		PolygonVertexIndex: *21 {
			a: 0,1,-3, 0,2,-4, 0,4,-2, 0,5,-5, 6,7,-9, 6,7,-9, 6,8,-10
		}
		LayerElementUV: 0 {
			Version: 101
			Name: "map1"
			MappingInformationType: "ByPolygonVertex"
			ReferenceInformationType: "Direct"
			UV: *42 {
				a: 0,0, 1,0, 1,1,
				   0,0, 1,1, 0,1,
				   0,0, 1,0, 1,0,
				   0,0, 0,0, 1,0,
				   0,0, 1,0, 0,1,
				   0,0, 1,0, 0,1,
				   0,0, 0,1, 1,0
			}
		}
		Layer: 0 {
			Version: 100
			LayerElement: { Type: "LayerElementUV" TypedIndex: 0 }
		}
	}
	Model: 200, "Model::DegenUv", "Mesh" { Version: 232 }
}
Connections:  {
	C: "OO",200,0
	C: "OO",100,200
}
"#;
    let model = import_fbx_text(
        "DegenUv.fbx",
        fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    meshOptimizationFlags: 0\n  tangentSpace:\n    normalImportMode: 1\n    normalSmoothAngle: 60\n    tangentImportMode: 3\n",
    );
    let mesh = &model.meshes[0];
    // Repeated degenerate triangle (6,7,8) shares zero-tangent wedges at v6 and v8 with the same
    // handedness (w=-1): robust normalization to (0,1,0,-1) welds them (14 vertices total; would
    // split to 16 without robust tangent normalization), while (6,8,9) flips handedness (w=+1)
    // and splits v6/v8 into v12/v13, matching tests/projects/modeldupsplit SplitCalc.
    assert_eq!(mesh.positions.len(), 14);
    // Collinear-UV wall corners get fallback tangent (1, 0, 0, -1).
    assert_eq!(mesh.tangents[4], [1.0, 0.0, 0.0, -1.0]);
    assert_eq!(mesh.tangents[5], [1.0, 0.0, 0.0, -1.0]);
    assert_eq!(mesh.tangents[10], [1.0, 0.0, 0.0, -1.0]);
    assert_eq!(mesh.tangents[11], [1.0, 0.0, 0.0, -1.0]);
    // Zero-area collinear triangle endpoints get zero tangents robust-normalized to (0, 1, 0, ±1).
    assert_eq!(mesh.tangents[6], [0.0, 1.0, 0.0, -1.0]);
    assert_eq!(mesh.tangents[8], [0.0, 1.0, 0.0, -1.0]);
    assert_eq!(mesh.tangents[9], [0.0, 1.0, 0.0, 1.0]);
    assert_eq!(mesh.tangents[12], [0.0, 1.0, 0.0, 1.0]);

    // Control: normalSmoothAngle splits a 45-degree fold at 0 deg and welds it at 180 deg.
    let bent_fbx = r#"; FBX 7.4.0 project file
FBXHeaderExtension:  { FBXHeaderVersion: 1003 FBXVersion: 7400 }
Objects:  {
	Geometry: 100, "Geometry::Bent", "Mesh" {
		Vertices: *12 { a: 0,0,0, 1,0,0, 1,1,0, 0,1,1 }
		PolygonVertexIndex: *6 { a: 0,1,-3, 0,2,-4 }
	}
	Model: 200, "Model::Bent", "Mesh" { Version: 232 }
}
Connections:  {
	C: "OO",200,0
	C: "OO",100,200
}
"#;
    let hard = import_fbx_text(
        "Bent.fbx",
        bent_fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  tangentSpace:\n    normalImportMode: 1\n    normalSmoothAngle: 0\n    tangentImportMode: 3\n",
    );
    let smooth = import_fbx_text(
        "Bent.fbx",
        bent_fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  tangentSpace:\n    normalImportMode: 1\n    normalSmoothAngle: 180\n    tangentImportMode: 3\n",
    );
    assert_eq!(hard.meshes[0].positions.len(), 6);
    assert_eq!(smooth.meshes[0].positions.len(), 4);
}

#[test]
fn vertex_colors_quantize_to_color32_before_splitting() {
    assert_eq!(quantize_vertex_color_channel(f64::NAN), 0.0);
    assert_eq!(quantize_vertex_color_channel(-0.5), 0.0);
    assert_eq!(quantize_vertex_color_channel(1.5), 1.0);
    assert_eq!(quantize_vertex_color_channel(0.5), 128.0 / 255.0);
    assert_eq!(
        quantize_vertex_color_channel(0.500),
        quantize_vertex_color_channel(0.501)
    );
    assert_ne!(
        quantize_vertex_color_channel(0.500),
        quantize_vertex_color_channel(0.506)
    );

    // Two coplanar triangles sharing vertices 0 and 2:
    // - vertex 0 has R=0.500 and R=0.501 (both quantize to 128/255) -> welds;
    // - vertex 2 has R=0.500 (128/255) and R=0.506 (129/255) -> splits.
    let fbx = r#"; FBX 7.4.0 project file
FBXHeaderExtension:  { FBXHeaderVersion: 1003 FBXVersion: 7400 }
Objects:  {
	Geometry: 100, "Geometry::Colors", "Mesh" {
		Vertices: *12 { a: 0,0,0, 1,0,0, 1,1,0, 0,1,0 }
		PolygonVertexIndex: *6 { a: 0,1,-3, 0,2,-4 }
		LayerElementColor: 0 {
			Version: 101
			Name: "col"
			MappingInformationType: "ByPolygonVertex"
			ReferenceInformationType: "Direct"
			Colors: *24 {
				a: 0.500,0.25,0.75,1.0,  0.500,0.25,0.75,1.0,  0.500,0.25,0.75,1.0,
				   0.501,0.25,0.75,1.0,  0.506,0.25,0.75,1.0,  0.500,0.25,0.75,1.0
			}
		}
		Layer: 0 {
			Version: 100
			LayerElement: { Type: "LayerElementColor" TypedIndex: 0 }
		}
	}
	Model: 200, "Model::Colors", "Mesh" { Version: 232 }
}
Connections:  {
	C: "OO",200,0
	C: "OO",100,200
}
"#;
    let model = import_fbx_text(
        "Colors.fbx",
        fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  tangentSpace:\n    normalImportMode: 1\n    tangentImportMode: 3\n",
    );
    // 4 control points + 1 split at vertex 2 = 5 vertices (would be 6 without Color32 quantization).
    assert_eq!(model.meshes[0].positions.len(), 5);
}

#[test]
fn calculated_blend_shape_normals_honor_fbx_smoothing_groups_with_imported_base_normals() {
    // Two triangles folded at ~90 degrees sharing vertices 0 and 2, with authored base vertex
    // normals AND LayerElementSmoothing putting both faces in smoothing group 1.
    // With normalImportMode=Import (0), blendShapeNormalImportMode=Calculate (1), and
    // normalSmoothingSource=FromSmoothingGroups (1), the calculated blend shape normals must
    // smooth across the shared edge (matching group 1) instead of falling back to hard faces.
    let fbx = r#"; FBX 7.4.0 project file
FBXHeaderExtension:  { FBXHeaderVersion: 1003 FBXVersion: 7400 }
Objects:  {
	Geometry: 100, "Geometry::Fold", "Mesh" {
		Vertices: *12 { a: 0,0,0, 1,0,0, 0,1,0, 0,0,1 }
		PolygonVertexIndex: *6 { a: 0,1,-3, 0,2,-4 }
		LayerElementNormal: 0 {
			Version: 101
			Name: ""
			MappingInformationType: "ByPolygonVertex"
			ReferenceInformationType: "Direct"
			Normals: *18 {
				a: 0,0,1, 0,0,1, 0,0,1,
				   1,0,0, 1,0,0, 1,0,0
			}
		}
		LayerElementSmoothing: 0 {
			Version: 102
			Name: ""
			MappingInformationType: "ByPolygon"
			ReferenceInformationType: "Direct"
			Smoothing: *2 { a: 1,1 }
		}
		Layer: 0 {
			Version: 100
			LayerElement: { Type: "LayerElementNormal" TypedIndex: 0 }
			LayerElement: { Type: "LayerElementSmoothing" TypedIndex: 0 }
		}
	}
	Deformer: 450, "Deformer::BlendShape", "BlendShape" { Version: 100 }
	Deformer: 451, "SubDeformer::Lift", "BlendShapeChannel" {
		Version: 100
		DeformPercent: 0
		FullWeights: *1 { a: 100 }
	}
	Geometry: 452, "Geometry::LiftShape", "Shape" {
		Version: 100
		Indexes: *1 { a: 3 }
		Vertices: *3 { a: 0,0,0.5 }
	}
	Model: 200, "Model::Fold", "Mesh" { Version: 232 }
}
Connections:  {
	C: "OO",200,0
	C: "OO",100,200
	C: "OO",450,100
	C: "OO",451,450
	C: "OO",452,451
}
"#;
    let model = import_fbx_text(
        "Fold.fbx",
        fbx,
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    importBlendShapes: 1\n  tangentSpace:\n    normalImportMode: 0\n    blendShapeNormalImportMode: 1\n    normalSmoothingSource: 1\n    normalCalculationMode: 4\n    tangentImportMode: 2\n",
    );
    let mesh = &model.meshes[0];
    let frame = &mesh.blend_shapes[0].frames[0];
    assert_eq!(frame.normals.len(), mesh.positions.len());
    // Vertices at control point 0 (origin) belong to both faces; because both faces share
    // smoothing group 1, the shaped normal at origin is averaged across both faces (non-zero
    // components on both X and Z) instead of being flat-shaded per face.
    let origin_shaped: Vec<[f32; 3]> = mesh
        .positions
        .iter()
        .enumerate()
        .filter(|(_, p)| p[0].abs() < 1e-5 && p[1].abs() < 1e-5 && p[2].abs() < 1e-5)
        .map(|(i, _)| {
            [
                mesh.normals[i][0] + frame.normals[i][0],
                mesh.normals[i][1] + frame.normals[i][1],
                mesh.normals[i][2] + frame.normals[i][2],
            ]
        })
        .collect();
    assert_eq!(origin_shaped.len(), 2);
    for n in &origin_shaped {
        assert!(
            n[0].abs() > 0.3 && n[2].abs() > 0.3,
            "expected smooth blend-shape normal across smoothing group 1, got {n:?}"
        );
    }
    for c in 0..3 {
        assert!(
            (origin_shaped[0][c] - origin_shaped[1][c]).abs() < 1e-5,
            "shared smooth-group edge vertices should share shaped normal: {origin_shaped:?}"
        );
    }
}

#[test]
fn normalize_human_description_scale_rescales_mismatched_skeleton_positions() {
    let mut hd = unbound_yaml::parse_value(
        "skeleton:\n- name: Root\n  position: {x: 0, y: 0, z: 0}\n- name: Hips\n  position: {x: 0.01, y: 0.020728184, z: -0.005}\n  rotation: {x: 0, y: 0, z: 0, w: 1}\n  scale: {x: 1, y: 1, z: 1}\nglobalScale: 0.06\n",
    )
    .expect("parse humanDescription");
    normalize_human_description_scale(&mut hd, 6.0);

    let gs = hd.get("globalScale").and_then(Value::as_f64).unwrap();
    assert!(
        (gs - 6.0).abs() < 1e-5,
        "expected globalScale 6.0, got {gs}"
    );
    let hips = &hd.get("skeleton").and_then(Value::as_seq).unwrap()[1];
    let pos = hips.get("position").unwrap();
    assert!((pos.get("x").and_then(Value::as_f64).unwrap() - 1.0).abs() < 1e-4);
    assert!((pos.get("y").and_then(Value::as_f64).unwrap() - 2.0728184).abs() < 1e-4);
    assert!((pos.get("z").and_then(Value::as_f64).unwrap() - -0.5).abs() < 1e-4);
    // Bone scale and rotation are untouched.
    assert!(
        (hips
            .get("scale")
            .unwrap()
            .get("y")
            .and_then(Value::as_f64)
            .unwrap()
            - 1.0)
            .abs()
            < 1e-6
    );

    // Control: matching globalScale leaves positions unchanged.
    let mut matching = unbound_yaml::parse_value(
        "skeleton:\n- name: Hips\n  position: {x: 1, y: 2, z: 3}\nglobalScale: 6\n",
    )
    .expect("parse matching humanDescription");
    normalize_human_description_scale(&mut matching, 6.0);
    let mpos = matching.get("skeleton").and_then(Value::as_seq).unwrap()[0]
        .get("position")
        .unwrap();
    assert!((mpos.get("y").and_then(Value::as_f64).unwrap() - 2.0).abs() < 1e-6);

    // Edge case: zero humanDescription.globalScale adopts meshes globalScale without scaling or NaN.
    let mut zero_hd = unbound_yaml::parse_value(
        "skeleton:\n- name: Hips\n  position: {x: 1, y: 2, z: 3}\nglobalScale: 0\n",
    )
    .expect("parse zero humanDescription");
    normalize_human_description_scale(&mut zero_hd, 6.0);
    let zgs = zero_hd.get("globalScale").and_then(Value::as_f64).unwrap();
    assert!((zgs - 6.0).abs() < 1e-5);
    let zpos = zero_hd.get("skeleton").and_then(Value::as_seq).unwrap()[0]
        .get("position")
        .unwrap();
    assert!((zpos.get("y").and_then(Value::as_f64).unwrap() - 2.0).abs() < 1e-6);

    // Edge case: zero meshes globalScale clamps to 1e-4 instead of zeroing or producing NaN.
    let mut zero_mesh = unbound_yaml::parse_value(
        "skeleton:\n- name: Hips\n  position: {x: 1, y: 2, z: 3}\nglobalScale: 1\n",
    )
    .expect("parse zero-mesh humanDescription");
    normalize_human_description_scale(&mut zero_mesh, 0.0);
    let zmgs = zero_mesh
        .get("globalScale")
        .and_then(Value::as_f64)
        .unwrap();
    assert!((zmgs - 1e-4).abs() < 1e-8);
    let zmpos = zero_mesh.get("skeleton").and_then(Value::as_seq).unwrap()[0]
        .get("position")
        .unwrap();
    assert!(zmpos.get("y").and_then(Value::as_f64).unwrap().is_finite());
    assert!((zmpos.get("y").and_then(Value::as_f64).unwrap() - 2e-4).abs() < 1e-7);
}

#[test]
fn humanoid_model_does_not_emit_stale_no_retargeting_warning() {
    let source = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/humanoid/Assets/Resources/HumanB.fbx");
    let settings = meta(&std::fs::read_to_string(source.with_extension("fbx.meta")).unwrap());
    let model = ModelImporter::default()
        .import(&source, &std::fs::read(&source).unwrap(), &settings)
        .unwrap();
    assert!(!model.clips.is_empty());
    assert!(
        !model
            .warnings
            .iter()
            .any(|w| w.contains("humanoid clips play as generic") || w.contains("no retargeting")),
        "stale humanoid warning still emitted: {:?}",
        model.warnings
    );
    assert!(model.warnings.is_empty(), "{:?}", model.warnings);
}

/// Builds a minimal ASCII FBX with one animated bone having a single rotation keyframe at
/// `key_time_sec` and an AnimStack spanning `local_start_sec..local_stop_sec` at `time_mode`
/// (FBX GlobalSettings TimeMode: 6 = 30 fps, 11 = 24 fps).
fn single_keyframe_fbx_with_mode(
    local_start_sec: f64,
    local_stop_sec: f64,
    key_time_sec: f64,
    time_mode: u32,
) -> Vec<u8> {
    const KTIME_SEC: f64 = 46_186_158_000.0;
    let ls = (local_start_sec * KTIME_SEC).round() as i64;
    let le = (local_stop_sec * KTIME_SEC).round() as i64;
    let kt = (key_time_sec * KTIME_SEC).round() as i64;
    format!(
        r#"; FBX 7.4.0 project file
FBXHeaderExtension:  {{
	FBXHeaderVersion: 1003
	FBXVersion: 7400
	Creator: "Unbound single-keyframe test"
}}
GlobalSettings:  {{
	Version: 1000
	Properties70:  {{
		P: "UpAxis", "int", "Integer", "",1
		P: "UpAxisSign", "int", "Integer", "",1
		P: "FrontAxis", "int", "Integer", "",2
		P: "FrontAxisSign", "int", "Integer", "",1
		P: "CoordAxis", "int", "Integer", "",0
		P: "CoordAxisSign", "int", "Integer", "",1
		P: "UnitScaleFactor", "double", "Number", "",100
		P: "TimeMode", "enum", "", "",{time_mode}
	}}
}}
Definitions:  {{
	Version: 100
	Count: 5
	ObjectType: "Model" {{ Count: 2 }}
	ObjectType: "AnimationStack" {{ Count: 1 }}
	ObjectType: "AnimationLayer" {{ Count: 1 }}
	ObjectType: "AnimationCurveNode" {{ Count: 1 }}
	ObjectType: "AnimationCurve" {{ Count: 1 }}
}}
Objects:  {{
	Model: 1000, "Model::Root", "LimbNode" {{
		Version: 232
		Properties70:  {{
			P: "Lcl Translation", "Lcl Translation", "", "A",0,0,0
			P: "Lcl Rotation", "Lcl Rotation", "", "A",0,0,0
			P: "Lcl Scaling", "Lcl Scaling", "", "A",1,1,1
		}}
	}}
	Model: 1001, "Model::Spine", "LimbNode" {{
		Version: 232
		Properties70:  {{
			P: "Lcl Translation", "Lcl Translation", "", "A",0,1,0
			P: "Lcl Rotation", "Lcl Rotation", "", "A",0,0,0
			P: "Lcl Scaling", "Lcl Scaling", "", "A",1,1,1
		}}
	}}
	AnimationStack: 5000, "AnimStack::Pose", "" {{
		Properties70:  {{
			P: "LocalStart", "KTime", "Time", "",{ls}
			P: "LocalStop", "KTime", "Time", "",{le}
		}}
	}}
	AnimationLayer: 5001, "AnimLayer::BaseLayer", "" {{
	}}
	AnimationCurveNode: 6000, "AnimCurveNode::R", "" {{
		Properties70:  {{
			P: "d|X", "Number", "", "A",0
			P: "d|Y", "Number", "", "A",0
			P: "d|Z", "Number", "", "A",0
		}}
	}}
	AnimationCurve: 6001, "AnimCurve::", "" {{
		Default: 0
		KeyVer: 4009
		KeyTime: *1 {{ a: {kt} }}
		KeyValueFloat: *1 {{ a: 45 }}
		KeyAttrFlags: *1 {{ a: 24836 }}
		KeyAttrDataFloat: *4 {{ a: 0,0,218434821,0 }}
		KeyAttrRefCount: *1 {{ a: 1 }}
	}}
}}
Connections:  {{
	C: "OO",1000,0
	C: "OO",1001,1000
	C: "OO",5001,5000
	C: "OO",6000,5001
	C: "OP",6000,1001, "Lcl Rotation"
	C: "OP",6001,6000, "d|X"
}}
"#
    )
    .into_bytes()
}

fn single_keyframe_fbx(local_start_sec: f64, local_stop_sec: f64, key_time_sec: f64) -> Vec<u8> {
    single_keyframe_fbx_with_mode(local_start_sec, local_stop_sec, key_time_sec, 6)
}

/// Single-keyframe FBX takes match Unity 6000.0.71f1:
/// - a non-zero take span (1 frame or 30 frames) or explicit `clipAnimations` range produces a
///   1-frame constant clip of 2 keys `(0, 1/fps)` without warnings, for both Humanoid and Generic;
/// - a zero-duration take (`LocalStart == LocalStop`) without `clipAnimations` emits the 0-frame
///   empty-animation warning and an empty clip of length 1, while `__preview__<take>` retains its
///   2-key 1-frame curves.
#[test]
fn single_keyframe_fbx_take_span_and_clip_range_match_unity() {
    let one_frame = 1.0f32 / 30.0;

    // 1) 1 key at t=0 with 1-frame take span (Humanoid and Generic): 2 keys, length 1/30, no warnings.
    for anim_type in [2, 3] {
        let bytes = single_keyframe_fbx(0.0, 1.0 / 30.0, 0.0);
        let model = ModelImporter::default()
            .import(Path::new("PoseSpan1.fbx"), &bytes, &new_model(anim_type, 1))
            .unwrap();
        let clip = model.clips.iter().find(|c| !c.preview).unwrap();
        assert_eq!(clip.length, one_frame, "anim_type={anim_type}");
        let spine = clip.curves.iter().find(|c| c.path == "Spine").unwrap();
        assert_eq!(spine.rotations.len(), 2, "anim_type={anim_type}");
        assert_eq!(spine.rotations[0].time, 0.0);
        assert_eq!(spine.rotations[1].time, one_frame);
        assert!(
            model.warnings.is_empty(),
            "anim_type={anim_type}: {:?}",
            model.warnings
        );
    }

    // 2) 1 key at t=0 with 30-frame take span: clamped to the single-key curve's 1-frame span.
    let span30 = ModelImporter::default()
        .import(
            Path::new("PoseSpan30.fbx"),
            &single_keyframe_fbx(0.0, 1.0, 0.0),
            &new_model(3, 1),
        )
        .unwrap();
    let clip30 = span30.clips.iter().find(|c| !c.preview).unwrap();
    assert_eq!(clip30.length, one_frame);
    assert_eq!(
        clip30
            .curves
            .iter()
            .find(|c| c.path == "Spine")
            .unwrap()
            .rotations
            .len(),
        2
    );
    assert!(span30.warnings.is_empty(), "{:?}", span30.warnings);

    // 3) 1 key at t=0 with zero-duration take span + explicit clipAnimations (0, 1) and (0, 5):
    // produces a 1-frame constant clip of 2 keys without warning.
    for last_frame in [1, 5] {
        let m = meta(&format!(
            "ModelImporter:\n  serializedVersion: 22200\n  animationType: 3\n  avatarSetup: 1\n  animations:\n    clipAnimations:\n    - name: Pose\n      takeName: Pose\n      firstFrame: 0\n      lastFrame: {last_frame}\n"
        ));
        let model = ModelImporter::default()
            .import(
                Path::new("PoseClip.fbx"),
                &single_keyframe_fbx(0.0, 0.0, 0.0),
                &m,
            )
            .unwrap();
        let clip = model.clips.iter().find(|c| !c.preview).unwrap();
        assert_eq!(clip.length, one_frame, "last_frame={last_frame}");
        assert_eq!(
            clip.curves
                .iter()
                .find(|c| c.path == "Spine")
                .unwrap()
                .rotations
                .len(),
            2,
            "last_frame={last_frame}"
        );
        assert!(
            model.warnings.is_empty(),
            "last_frame={last_frame}: {:?}",
            model.warnings
        );
    }

    // 4) Zero-duration take span (at frame 0 and frame 10) without clipAnimations: empty clip of
    // length 1 with Unity's 0-frame warning, while __preview__Pose keeps 2 keys.
    for (frame, time) in [(0, 0.0), (10, 10.0 / 30.0)] {
        let model = ModelImporter::default()
            .import(
                Path::new("PoseSpan0.fbx"),
                &single_keyframe_fbx(time, time, time),
                &new_model(3, 1),
            )
            .unwrap();
        let clip = model.clips.iter().find(|c| !c.preview).unwrap();
        assert!(clip.curves.is_empty(), "frame={frame}");
        assert_eq!(clip.length, 1.0, "frame={frame}");
        assert!(
            model.warnings.iter().any(|w| w.contains(&format!(
                "which has length of 0 frames (start={frame}, end={frame}). It will result in empty animation."
            ))),
            "frame={frame}: {:?}",
            model.warnings
        );
        let preview = model.clips.iter().find(|c| c.preview).unwrap();
        let spine = preview.curves.iter().find(|c| c.path == "Spine").unwrap();
        assert_eq!(spine.rotations.len(), 2, "frame={frame}");
    }

    // 5) Non-30fps control (24 fps, TimeMode=11): single key at t=0 expands to 1/24 s.
    let one_frame_24 = 1.0f32 / 24.0;
    let model_24 = ModelImporter::default()
        .import(
            Path::new("Pose24.fbx"),
            &single_keyframe_fbx_with_mode(0.0, 1.0 / 24.0, 0.0, 11),
            &new_model(3, 1),
        )
        .unwrap();
    let clip_24 = model_24.clips.iter().find(|c| !c.preview).unwrap();
    assert_eq!(clip_24.sample_rate, 24.0);
    assert_eq!(clip_24.length, one_frame_24);
    assert_eq!(
        clip_24
            .curves
            .iter()
            .find(|c| c.path == "Spine")
            .unwrap()
            .rotations
            .len(),
        2
    );
    assert!(model_24.warnings.is_empty(), "{:?}", model_24.warnings);

    // 6) CopyFromOther avatar (avatarSetup: 2): imports 2-key 1-frame clip without stale warning.
    let copy_meta = meta(
        "ModelImporter:\n  serializedVersion: 22200\n  animationType: 3\n  avatarSetup: 2\n  lastHumanDescriptionAvatarSource: {fileID: 9000000, guid: a27eba44c20c79374a4695b6683fbfc6, type: 3}\n",
    );
    let copy_model = ModelImporter::default()
        .import(
            Path::new("PoseCopyAvatar.fbx"),
            &single_keyframe_fbx(0.0, 1.0 / 30.0, 0.0),
            &copy_meta,
        )
        .unwrap();
    assert!(copy_model.avatar.is_none());
    assert!(copy_model.animator.is_none());
    assert!(copy_model.settings.source_avatar.is_some());
    let copy_clip = copy_model.clips.iter().find(|c| !c.preview).unwrap();
    assert_eq!(copy_clip.length, one_frame);
    assert!(copy_model.warnings.is_empty(), "{:?}", copy_model.warnings);

    // 7) Single key at t = 5/30 inside LocalStart=0..LocalStop=10/30: extends to 6/30 (t + 1/fps).
    let mid_model = ModelImporter::default()
        .import(
            Path::new("PoseMid.fbx"),
            &single_keyframe_fbx(0.0, 10.0 / 30.0, 5.0 / 30.0),
            &new_model(3, 1),
        )
        .unwrap();
    let mid_clip = mid_model.clips.iter().find(|c| !c.preview).unwrap();
    assert!(
        (mid_clip.length - 6.0 / 30.0).abs() < 1e-6,
        "{}",
        mid_clip.length
    );
    assert!(mid_model.warnings.is_empty(), "{:?}", mid_model.warnings);

    // 8) Explicit 0-frame clipAnimations on an empty take (key outside span) still emits the
    // 0-frame warning, and whole-frame zero-span takes (e.g. frame 31) format cleanly without
    // f64 roundoff noise.
    let empty_take_clip_meta = meta(
        "ModelImporter:\n  serializedVersion: 22200\n  animationType: 3\n  avatarSetup: 1\n  animations:\n    clipAnimations:\n    - name: ZeroOnEmpty\n      takeName: Pose\n      firstFrame: 5\n      lastFrame: 5\n",
    );
    let empty_take = ModelImporter::default()
        .import(
            Path::new("EmptyTakeZeroClip.fbx"),
            &single_keyframe_fbx(0.0, 0.0, 0.25),
            &empty_take_clip_meta,
        )
        .unwrap();
    assert!(
        empty_take.warnings.iter().any(|w| w.contains(
            "contains animation clip 'ZeroOnEmpty' which has length of 0 frames (start=5, end=5). It will result in empty animation."
        )),
        "{:?}",
        empty_take.warnings
    );

    let frame31 = ModelImporter::default()
        .import(
            Path::new("PoseFrame31.fbx"),
            &single_keyframe_fbx(31.0 / 30.0, 31.0 / 30.0, 31.0 / 30.0),
            &new_model(3, 1),
        )
        .unwrap();
    assert!(
        frame31.warnings.iter().any(|w| w.contains(
            "which has length of 0 frames (start=31, end=31). It will result in empty animation."
        )),
        "{:?}",
        frame31.warnings
    );
}

#[test]
fn legacy_copy_avatar_and_avatar_setup_rules() {
    let src_ref = "{fileID: 9000000, guid: a27eba44c20c79374a4695b6683fbfc6, type: 3}";
    let fbx = single_keyframe_fbx(0.0, 1.0 / 30.0, 0.0);

    // 1) Legacy meta (serializedVersion <= 26, no avatarSetup) with copyAvatar: 1 -> CopyFromOther (2),
    // no self-generated Avatar or Animator, and source_avatar preserved.
    let legacy_copy1_meta = meta(&format!(
        "ModelImporter:\n  serializedVersion: 23\n  animationType: 3\n  copyAvatar: 1\n  lastHumanDescriptionAvatarSource: {src_ref}\n"
    ));
    let legacy_copy1 = ModelImporter::default()
        .import(Path::new("LegacyCopy1.fbx"), &fbx, &legacy_copy1_meta)
        .unwrap();
    assert_eq!(legacy_copy1.settings.avatar_setup, 2);
    assert!(legacy_copy1.avatar.is_none());
    assert!(legacy_copy1.animator.is_none());
    assert!(legacy_copy1.human_description.is_none());
    let src = legacy_copy1
        .settings
        .source_avatar
        .expect("source_avatar preserved for legacy copyAvatar: 1");
    assert_eq!(src.file_id, 9000000);
    assert_eq!(src.guid.to_string(), "a27eba44c20c79374a4695b6683fbfc6");

    // 2) Control: legacy meta (serializedVersion <= 26, no avatarSetup) with copyAvatar: 0 ->
    // CreateFromThisModel (1), own Avatar and Animator generated, source_avatar cleared.
    let legacy_copy0_meta = meta(&format!(
        "ModelImporter:\n  serializedVersion: 23\n  animationType: 3\n  copyAvatar: 0\n  lastHumanDescriptionAvatarSource: {src_ref}\n"
    ));
    let legacy_copy0 = ModelImporter::default()
        .import(Path::new("LegacyCopy0.fbx"), &fbx, &legacy_copy0_meta)
        .unwrap();
    assert_eq!(legacy_copy0.settings.avatar_setup, 1);
    assert!(legacy_copy0.avatar.is_some());
    assert!(legacy_copy0.animator.is_some());
    assert!(legacy_copy0.human_description.is_some());
    assert!(legacy_copy0.settings.source_avatar.is_none());

    // 3) Version boundary: serializedVersion 26 honors copyAvatar, 27 ignores it (Generic stays NoAvatar).
    let v26 = ModelSettings::read(&meta(&format!(
        "ModelImporter:\n  serializedVersion: 26\n  animationType: 2\n  copyAvatar: 1\n  lastHumanDescriptionAvatarSource: {src_ref}\n"
    )));
    assert_eq!(v26.avatar_setup, 2);
    assert!(v26.source_avatar.is_some());
    let v27 = ModelSettings::read(&meta(&format!(
        "ModelImporter:\n  serializedVersion: 27\n  animationType: 2\n  copyAvatar: 1\n  lastHumanDescriptionAvatarSource: {src_ref}\n"
    )));
    assert_eq!(v27.avatar_setup, 0);
    assert!(v27.source_avatar.is_none());

    // 4) Control: modern meta (fileIdsGeneration: 2) with explicit avatarSetup takes precedence over copyAvatar.
    let modern_setup1 = ModelImporter::default()
        .import(
            Path::new("ModernSetup1.fbx"),
            &fbx,
            &meta(&format!(
                "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    fileIdsGeneration: 2\n  animationType: 3\n  avatarSetup: 1\n  copyAvatar: 1\n  lastHumanDescriptionAvatarSource: {src_ref}\n"
            )),
        )
        .unwrap();
    assert_eq!(modern_setup1.settings.avatar_setup, 1);
    assert!(modern_setup1.avatar.is_some());
    assert!(modern_setup1.animator.is_some());
    assert!(modern_setup1.settings.source_avatar.is_none());

    let modern_generic_setup0 = ModelSettings::read(&meta(&format!(
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    fileIdsGeneration: 2\n  animationType: 2\n  avatarSetup: 0\n  copyAvatar: 1\n  lastHumanDescriptionAvatarSource: {src_ref}\n"
    )));
    assert_eq!(modern_generic_setup0.avatar_setup, 0);
    assert!(modern_generic_setup0.source_avatar.is_none());

    // 5) Humanoid consistency: avatarSetup 0 promotes to CopyFromOther when source_avatar is set,
    // else CreateFromThisModel; None/Legacy animationType forces avatarSetup 0.
    let human_promoted_copy = ModelSettings::read(&meta(&format!(
        "ModelImporter:\n  serializedVersion: 22200\n  animationType: 3\n  avatarSetup: 0\n  lastHumanDescriptionAvatarSource: {src_ref}\n"
    )));
    assert_eq!(human_promoted_copy.avatar_setup, 2);
    assert!(human_promoted_copy.source_avatar.is_some());
    let human_promoted_create = ModelSettings::read(&meta(
        "ModelImporter:\n  serializedVersion: 22200\n  animationType: 3\n  avatarSetup: 0\n",
    ));
    assert_eq!(human_promoted_create.avatar_setup, 1);
    let none_rig = ModelSettings::read(&meta(
        "ModelImporter:\n  serializedVersion: 23\n  animationType: 0\n  copyAvatar: 0\n",
    ));
    assert_eq!(none_rig.avatar_setup, 0);

    // 6) Generic CopyFromOther (avatarSetup: 2) also omits Avatar and Animator.
    let generic_copy = ModelImporter::default()
        .import(
            Path::new("GenericCopy.fbx"),
            &fbx,
            &meta(&format!(
                "ModelImporter:\n  serializedVersion: 22200\n  animationType: 2\n  avatarSetup: 2\n  lastHumanDescriptionAvatarSource: {src_ref}\n"
            )),
        )
        .unwrap();
    assert_eq!(generic_copy.settings.avatar_setup, 2);
    assert!(generic_copy.avatar.is_none());
    assert!(generic_copy.animator.is_none());
}

#[test]
fn copy_from_other_humanoid_retains_normalized_human_description_for_clips() {
    let src_ref = "{fileID: 9000000, guid: a27eba44c20c79374a4695b6683fbfc6, type: 3}";
    let fbx = single_keyframe_fbx(0.0, 1.0 / 30.0, 0.0);

    // Populated humanDescription on CopyFromOther (avatarSetup: 2) with clips:
    // retained and rescaled to this model's meshes.globalScale without emitting Avatar/Animator.
    let populated_meta = meta(&format!(
        "ModelImporter:\n  serializedVersion: 22200\n  meshes:\n    globalScale: 2\n  animationType: 3\n  avatarSetup: 2\n  lastHumanDescriptionAvatarSource: {src_ref}\n  humanDescription:\n    human:\n    - boneName: Hips\n      humanName: Hips\n    skeleton:\n    - name: Hips\n      position: {{x: 0, y: 0.5, z: 0}}\n      rotation: {{x: 0, y: 0, z: 0, w: 1}}\n      scale: {{x: 1, y: 1, z: 1}}\n    globalScale: 1\n"
    ));
    let populated = ModelImporter::default()
        .import(Path::new("CopyClipWithHuman.fbx"), &fbx, &populated_meta)
        .unwrap();
    assert!(populated.avatar.is_none());
    assert!(populated.animator.is_none());
    let hd = populated
        .human_description
        .as_ref()
        .expect("CopyFromOther clip model with human mapping should retain humanDescription");
    let gs = hd.get("globalScale").and_then(Value::as_f64).unwrap();
    assert!(
        (gs - 2.0).abs() < 1e-5,
        "expected globalScale 2.0, got {gs}"
    );
    let hips_y = hd.get("skeleton").unwrap().as_seq().unwrap()[0]
        .get("position")
        .unwrap()
        .get("y")
        .unwrap()
        .as_f64()
        .unwrap();
    assert!(
        (hips_y - 1.0).abs() < 1e-5,
        "expected rescaled Hips.y 1.0, got {hips_y}"
    );

    // Control: CopyFromOther with empty human mapping does not retain human_description.
    let empty_meta = meta(&format!(
        "ModelImporter:\n  serializedVersion: 22200\n  animationType: 3\n  avatarSetup: 2\n  lastHumanDescriptionAvatarSource: {src_ref}\n  humanDescription:\n    human: []\n    skeleton: []\n    globalScale: 1\n"
    ));
    let empty = ModelImporter::default()
        .import(Path::new("CopyClipEmptyHuman.fbx"), &fbx, &empty_meta)
        .unwrap();
    assert!(empty.avatar.is_none());
    assert!(empty.human_description.is_none());
}

#[test]
fn partial_take_humanoid_clips_import_full_take_curves_and_clip_range_without_warning() {
    let fbx_path = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/humanpartial/Assets/Resources/PartialOff.fbx");
    let meta_path = fbx_path.with_extension("fbx.meta");
    let bytes = std::fs::read(&fbx_path).unwrap();
    let meta_doc = meta(&std::fs::read_to_string(&meta_path).unwrap());
    let imported = ModelImporter::default()
        .import(&fbx_path, &bytes, &meta_doc)
        .unwrap();

    assert!(
        !imported
            .warnings
            .iter()
            .any(|w| w.contains("muscle curves are not measured")),
        "unexpected partial-take warnings: {:?}",
        imported.warnings
    );

    let clip = |name: &str| {
        imported
            .clips
            .iter()
            .find(|c| c.name == name)
            .unwrap_or_else(|| panic!("missing clip {name}"))
    };
    let whole = clip("Whole");
    let mid = clip("Mid");
    let frac = clip("Frac");

    assert_eq!(whole.human_clip_range, None);
    let (mid_start, mid_end) = mid.human_clip_range.expect("Mid should carry clip range");
    assert!((mid_start - 5.0 / 30.0).abs() < 1e-5);
    assert!((mid_end - 15.0 / 30.0).abs() < 1e-5);
    let (frac_start, frac_end) = frac
        .human_clip_range
        .expect("Frac should carry fractional clip range");
    assert!((frac_start - 4.5 / 30.0).abs() < 1e-5);
    assert!((frac_end - 14.5 / 30.0).abs() < 1e-5);

    // Partial-take humanoid clips retain the whole take's transform curves so muscle conversion
    // matches Unity 6000.0.71f1's full-take conversion followed by clip-range slicing.
    assert_eq!(mid.curves.len(), whole.curves.len());
    assert_eq!(mid.take_start, whole.take_start);
    assert!(
        (mid.length - 10.0 / 30.0).abs() < 1e-4,
        "unexpected Mid length: {}",
        mid.length
    );
}
