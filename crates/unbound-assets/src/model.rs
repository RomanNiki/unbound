//! The model importer: FBX (and OBJ) through `ufbx`, converted the way Unity's `ModelImporter`
//! does, into the data the runtime needs to instantiate the model prefab.
//!
//! **Coordinates.** Without "Bake Axis Conversion", the file is brought to right-handed, Y-up
//! space through the top-level transforms. Static improper-axis conversions use Unity's
//! measured positive-scale decomposition. The result is then
//! mirrored on X into Unity's left-handed space: positions `(-x, y, z)`, rotations
//! `(x, -y, -z, w)`, normals `(-x, y, z)`, tangents `(-x, y, z, -w)`, and every triangle's winding
//! reversed. Positions (vertices, node translations, bind-pose translations) are multiplied by
//! the import scale: `meshes.globalScale`, times the file's unit in metres when
//! `meshes.useFileScale` ("Convert Units") is set. Node scales are untouched.
//! "Bake Axis Conversion" instead maps geometry (including blend shapes and bind poses),
//! every local transform, and animation curves to Unity's axes (measured on Unity 6000.0.71f1:
//! `tests/projects/modelaxis`, `tests/projects/modelbakeaxis`).
//!
//! **Hierarchy.** The prefab root is a GameObject named after the file (`//RootNode` in the
//! fileID tables). When the file has a single top-level node and `preserveHierarchy` is off, that
//! node *is* the root (its transform and renderer move to the root), unless its default node
//! attribute (`DefaultAttributeIndex`) is a skeleton: a bone stays a child of the root (measured,
//! tests/projects/modeltoproot). An OBJ file's meshes are always children of the root, one per
//! `g` group and named after it (`obj_groups`; tests/projects/lightmapuvs Names). Node name
//! collisions are resolved according to `meshes.nodeNameCollisionStrategy` (either sibling-only
//! or global across the hierarchy, matching Unity 6000.0.71f1), and children are sorted by name
//! when `sortHierarchyByName` (the default) is set. Mesh assets and their file IDs are created
//! in the file's depth-first node order before hierarchy sorting.
//!
//! **Objects and fileIDs.** Each node has a GameObject and a Transform; a mesh node has a
//! MeshFilter + MeshRenderer, or a SkinnedMeshRenderer when skinned; each mesh node has its own
//! Mesh named after the node. IDs come from the meta's tables (see [`crate::meta`]). For objects
//! the tables do not list, Unity 2019.3+ derives IDs from a hash of the object's type and name
//! ([`crate::meta::hashed_file_id`]): meshes, materials and clips always, and with
//! `fileIdsGeneration: 1` the hierarchy's objects too (the root's under `//RootNode`). With
//! generation 2 a hierarchy object hashes its path instead of its name: a GameObject's path is
//! its parent's path, `/` and its name (the root's is `//RootNode/root`), a component's the path
//! of its GameObject, `/` and its class name (tests/projects/modelfileids).
//!
//! **Blend shapes.** Each blend channel of a mesh is a shape named after the channel, its
//! keyframes the frames (full weight × 100); a mesh with shapes gets a SkinnedMeshRenderer, whose
//! weights start at the channels' DeformPercent (`importBlendShapeDeformPercent`).
//!
//! **Lightmap UVs.** With `generateSecondaryUV`, UV2 comes from Unity's unwrap reproduced in
//! [`lightmap_uv`]; meshes it does not reproduce yet warn and keep the file's UV2.
//!
//! Not imported yet (reported in [`ImportedModel::warnings`] when the file uses them): cameras and
//! lights (imported as plain nodes), and normal recalculation by smoothing angle (file normals,
//! or ufbx-generated smooth normals, are used).
use crate::{
    Importer, asset_name,
    meta::{FileIdAllocator, FileIdSource, FileIdTable, boolean, class, float, importer, int},
};
use anyhow::{Result, anyhow};
use serde::{Deserialize, Serialize};
use std::{
    collections::{HashMap, HashSet},
    path::Path,
};
use unbound_compat::{EditorSort, MtlRules, UnityVersion};
use unbound_yaml::{ObjectRef, Value};

pub use descriptions::{
    AnimatedUserProperty, CameraDescription, LightDescription, ModelCamera, ModelLight,
    ModelTakeInfo, NodeDescription,
};
pub use materials::{MaterialDescription, TextureDescription};

/// File extensions Unity's ModelImporter handles that this importer reads.
pub const EXTENSIONS: &[&str] = &["fbx", "obj", "dae", "blend"];

/// Model formats the Editor's model importers take that this importer does not read, with why.
/// `.3ds` (the Editor's 3DS importer) is recorded (docs/COMPATIBILITY_GAPS.md) but not implemented;
/// `.dxf` is read by the Editor's FBX SDK too (unmeasured); `.max`, `.ma` and `.mb` the Editor
/// converts with an installed 3ds Max or Maya (3ds Max runs on Windows only).
const UNSUPPORTED_FORMATS: &[(&str, &str)] = &[
    ("3ds", "3DS (.3ds) models are not imported by Unbound yet"),
    (
        "dxf",
        "AutoCAD DXF (.dxf) models are not imported by Unbound yet",
    ),
    (
        "max",
        "3ds Max (.max) models are not imported on macOS or Linux (the Editor converts them with an installed 3ds Max, which runs on Windows only)",
    ),
    (
        "ma",
        "Maya (.ma) models are not imported by Unbound (the Editor converts them with an installed Maya)",
    ),
    (
        "mb",
        "Maya (.mb) models are not imported by Unbound (the Editor converts them with an installed Maya)",
    ),
];

/// Why a model file of a format the Editor imports is not imported here, for a clear failure
/// (`None` for every other file).
pub fn unsupported_format(source: &Path) -> Option<&'static str> {
    let extension = source.extension()?.to_str()?.to_ascii_lowercase();
    UNSUPPORTED_FORMATS
        .iter()
        .find(|(format, _)| *format == extension)
        .map(|(_, reason)| *reason)
}

/// Whether a (lower-case) extension is a model format of the Editor's model importers: one this
/// importer reads ([`EXTENSIONS`]) or one it reports ([`unsupported_format`]).
pub fn is_model_format(extension: &str) -> bool {
    EXTENSIONS.contains(&extension)
        || UNSUPPORTED_FORMATS
            .iter()
            .any(|(format, _)| *format == extension)
}

/// The name the fileID tables give the prefab root.
pub const ROOT_NODE_NAME: &str = "//RootNode";

/// The class ID of the legacy `Animation` component.
const ANIMATION: i32 = 111;

/// The newest `ModelImporter` serializedVersion whose metas still map a serialized `copyAvatar`
/// boolean into `avatarSetup` (`0 -> CreateFromThisModel (1)`, `1 -> CopyFromOther (2)`); newer
/// metas read `avatarSetup` directly (matches the Unity 6000.0.71f1 Editor).
const LAST_COPY_AVATAR_IMPORTER_VERSION: i64 = 26;

/// The newest `ModelImporter` serializedVersion whose metas, when they omit `fileIdsGeneration`,
/// keep name-hashed hierarchy ids (generation 1).
const LAST_NAME_HASH_IMPORTER_VERSION: i64 = 20100;

/// The newest `ModelImporter` serializedVersion whose metas, when they omit
/// `meshes.nodeNameCollisionStrategy`, default to global node-name collision resolution
/// (strategy 0); newer metas default to sibling-only resolution (strategy 1) (matches the
/// Unity 6000.0.71f1 Editor, tests/projects/modeldupsplit).
const LAST_GLOBAL_NAME_COLLISION_IMPORTER_VERSION: i64 = 21201;

/// The UV channels a Unity mesh has (`Mesh.uv` to `Mesh.uv8`).
const MESH_UV_CHANNELS: usize = 8;

/// The hierarchy path of the root GameObject under `fileIdsGeneration: 2`: the root takes part
/// as `root`, whatever the file is called, so every model's root objects share their IDs.
const STABLE_ROOT_PATH: &str = "//RootNode/root";

/// `tangentSpace.normalImportMode`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum NormalMode {
    Import,
    Calculate,
    None,
}

/// `tangentSpace.tangentImportMode`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum TangentMode {
    Import,
    /// Calculated: MikkTSpace on the final vertices (the legacy modes too, for now).
    Calculate,
    None,
}

/// `materials.materialImportMode`: how the importer makes the model's materials.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum MaterialImportMode {
    /// None: every slot gets the default material.
    None,
    /// "Standard (Legacy)": the importer's own conversion of the FBX material.
    Legacy,
    /// "Import via MaterialDescription": `AssetPostprocessor.OnPreprocessMaterialDescription`.
    Description,
}

/// `materials.materialLocation`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum MaterialLocation {
    /// Legacy: Material assets in a `Materials` folder, found by name (`materialName`,
    /// `materialSearch`).
    External,
    /// Sub-assets of the model.
    InPrefab,
}

/// The `ModelImporter` settings this importer applies or exposes.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ModelSettings {
    pub global_scale: f32,
    /// "Convert Units": apply the file's unit (centimetres in most FBX files).
    pub use_file_scale: bool,
    /// Bake the source coordinate axes into static geometry and node-local transforms.
    pub bake_axis_conversion: bool,
    pub import_blend_shapes: bool,
    /// `meshes.addColliders`: every mesh node gets a MeshCollider of its mesh.
    pub add_colliders: bool,
    /// `meshes.importBlendShapeDeformPercent`: renderers start at the file's shape weights.
    pub import_deform_percent: bool,
    pub swap_uv_channels: bool,
    pub normals: NormalMode,
    pub normal_smoothing_angle: f32,
    /// `tangentSpace.normalCalculationMode` (`ModelImporterNormalCalculationMode`).
    pub normal_calculation: i64,
    /// `tangentSpace.normalSmoothingSource` (`ModelImporterNormalSmoothingSource`).
    pub normal_smoothing_source: i64,
    /// `tangentSpace.blendShapeNormalImportMode`: the shapes' normals from the file, calculated
    /// (the default), or none.
    pub blend_shape_normals: NormalMode,
    pub tangents: TangentMode,
    pub material_import: MaterialImportMode,
    pub material_location: MaterialLocation,
    /// `materials.materialName`: 0 by texture name, 1 by material name, 2 model name + material
    /// name, 3 texture name or else model name + material name.
    pub material_name: i64,
    /// `materials.materialSearch`: 0 local `Materials` folder, 1 recursive up, 2 everywhere.
    pub material_search: i64,
    /// Legacy OBJ albedo values are gamma encoded when this option is disabled.
    pub use_srgb_material_color: bool,
    /// 0 None, 1 Legacy, 2 Generic, 3 Humanoid.
    pub animation_type: i32,
    /// `avatarSetup` (Generic/Humanoid): 0 `NoAvatar` (no Avatar, no Animator), 1
    /// `CreateFromThisModel` (creates an Avatar sub-asset and a root Animator), 2 `CopyFromOther`
    /// (uses `source_avatar` for clip conversion; emits neither an Avatar nor a root Animator).
    pub avatar_setup: i64,
    pub source_avatar: Option<ObjectRef>,
    pub import_animation: bool,
    pub sort_hierarchy_by_name: bool,
    pub preserve_hierarchy: bool,
    /// `Mesh.isReadable`.
    pub is_readable: bool,
    /// `meshes.fileIdsGeneration`: how the IDs of objects the meta does not list are derived.
    pub file_ids_generation: i64,
    /// `meshes.nodeNameCollisionStrategy`: 0 resolves duplicate node names globally across the
    /// model (default when omitted for importer `serializedVersion <= 21201`); 1 (default)
    /// resolves duplicates only among siblings under the same parent.
    #[serde(default = "default_node_name_collision_strategy")]
    pub node_name_collision_strategy: i64,
    /// `meshes.weldVertices`: control points at equal positions are merged (Unity's unwrap input).
    #[serde(default)]
    pub weld_vertices: bool,
    /// `meshes.meshOptimizationFlags` without `VertexOrder`: control points no face uses keep
    /// their vertices (measured, tests/projects/lightmapuvs: the Editor keeps them with flags 0
    /// and removes them with `Everything`, the default).
    #[serde(default)]
    pub keep_unused_vertices: bool,
    /// `meshes.meshOptimizationFlags` with `PolygonOrder`: each sub-mesh's triangles are reordered
    /// for the vertex cache (`mesh_order`).
    #[serde(default)]
    pub optimize_polygon_order: bool,
    /// `meshes.meshOptimizationFlags` with `VertexOrder`: vertices are renumbered in the order the
    /// triangles first use them (`mesh_order`).
    #[serde(default)]
    pub optimize_vertex_order: bool,
    /// `meshes.generateSecondaryUV` with its unwrap settings; `None` when off.
    #[serde(default)]
    pub secondary_uv: Option<SecondaryUvSettings>,
    /// `animations.optimizeGameObjects` (Optimize Game Objects): the model's prefab keeps only
    /// the transforms the Animator's optimization keeps (applied when the prefab is loaded, as
    /// `AnimatorUtility.OptimizeTransformHierarchy` does).
    #[serde(default)]
    pub optimize_game_objects: bool,
    /// `animations.extraExposedTransformPaths` (Extra Transforms to Expose): paths below the root
    /// whose transforms an optimized hierarchy keeps.
    #[serde(default)]
    pub extra_exposed_transform_paths: Vec<String>,
    /// `meshes.importCameras`: import FBX camera attributes as `Camera` components.
    #[serde(default = "default_true")]
    pub import_cameras: bool,
    /// `meshes.importLights`: import FBX light attributes as `Light` components.
    #[serde(default = "default_true")]
    pub import_lights: bool,
    /// `meshes.importPhysicalCameras`: enable physical camera properties for FocalLength cameras.
    #[serde(default = "default_true")]
    pub import_physical_cameras: bool,
    /// `animations.importAnimatedCustomProperties`: import animated FBX user properties.
    #[serde(default)]
    pub import_animated_custom_properties: bool,
    /// `animations.removeConstantScaleCurves`: drop `Lcl Scaling` curves whose keys all match the
    /// node's rest scale (measured: tests/projects/modelanimempty).
    #[serde(default)]
    pub remove_constant_scale_curves: bool,
    /// `autoGenerateAvatarMappingIfUnspecified`: when `animationType` is Humanoid (3) and
    /// `avatarSetup` creates an avatar from this model (1), automatically discover bones and
    /// build a T-pose skeleton if `humanDescription.human` or `humanDescription.skeleton` is
    /// empty (measured: tests/projects/humanmotionavatar).
    #[serde(default = "default_true")]
    pub auto_generate_avatar_mapping_if_unspecified: bool,
    /// `humanDescription.hasExtraRoot`: keep the model root wrapper above a single top-level node
    /// when creating an avatar (measured: tests/projects/humanmotionavatar).
    #[serde(default)]
    pub has_extra_root: bool,
    /// `addHumanoidExtraRootOnlyWhenUsingAvatar`: apply `has_extra_root` only when `avatarSetup`
    /// is non-zero (defaults to true for metas newer than serializedVersion 21099).
    #[serde(default = "default_true")]
    pub add_humanoid_extra_root_only_when_using_avatar: bool,
}

fn default_true() -> bool {
    true
}

fn default_node_name_collision_strategy() -> i64 {
    1
}

/// `meshes.secondaryUV*`: the lightmap UV unwrap settings (`ModelImporter.secondaryUV*`).
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct SecondaryUvSettings {
    /// Degrees: edges whose faces meet at a larger angle are always cut.
    pub hard_angle: f32,
    /// Percent of allowed angle distortion.
    pub angle_distortion: f32,
    /// Percent of allowed area distortion.
    pub area_distortion: f32,
    /// `secondaryUVMarginMethod`: 0 Manual (`pack_margin`), 1 Calculate (from the resolution and
    /// object scale below).
    pub margin_method: i64,
    /// Manual margin, in pixels of a 1024 texel map.
    pub pack_margin: f32,
    pub min_lightmap_resolution: f32,
    pub min_object_scale: f32,
}

impl SecondaryUvSettings {
    fn read(imp: &Value) -> Option<Self> {
        if !boolean(imp, "meshes.generateSecondaryUV").unwrap_or(false) {
            return None;
        }
        Some(Self {
            hard_angle: float(imp, "meshes.secondaryUVHardAngle").unwrap_or(88.0),
            angle_distortion: float(imp, "meshes.secondaryUVAngleDistortion").unwrap_or(8.0),
            area_distortion: float(imp, "meshes.secondaryUVAreaDistortion").unwrap_or(15.0),
            // Metas from before the margin method existed have only the manual margin
            // (unmeasured: the current default, Calculate, applies to metas that name it).
            margin_method: int(imp, "meshes.secondaryUVMarginMethod").unwrap_or(0),
            pack_margin: float(imp, "meshes.secondaryUVPackMargin").unwrap_or(4.0),
            min_lightmap_resolution: float(imp, "meshes.secondaryUVMinLightmapResolution")
                .unwrap_or(40.0),
            min_object_scale: float(imp, "meshes.secondaryUVMinObjectScale").unwrap_or(1.0),
        })
    }
}

impl ModelSettings {
    pub fn read(meta: &Value) -> Self {
        let imp = importer(meta, "ModelImporter");
        let serialized_version = int(imp, "serializedVersion");
        // Metas written since 2019.3 (serializedVersion 19300) take the current defaults for the
        // material settings they omit; older ones upgrade to legacy external materials
        // (measured: tests/projects/modelimport).
        let current = serialized_version.unwrap_or(0) >= 19300;
        let animation_type = int(imp, "animationType").unwrap_or(2) as i32;
        let mut source_avatar = imp
            .get("lastHumanDescriptionAvatarSource")
            .and_then(Value::as_ref)
            .filter(|r| !r.is_null())
            .or_else(|| {
                imp.get("sourceAvatar")
                    .and_then(Value::as_ref)
                    .filter(|r| !r.is_null())
            });
        // `avatarSetup` defaults to 0 (`NoAvatar`). Legacy metas (`serializedVersion <= 26`) with
        // an explicit `copyAvatar` boolean upgrade it to `CreateFromThisModel` (1) or
        // `CopyFromOther` (2). Humanoid rigs cannot keep `NoAvatar` (they promote to
        // `CopyFromOther` when a source avatar is referenced, else `CreateFromThisModel`), while
        // `None`/`Legacy` rigs clear `avatarSetup` to 0 and non-`CopyFromOther` rigs clear
        // `source_avatar` (matches the Unity 6000.0.71f1 Editor).
        let mut avatar_setup = int(imp, "avatarSetup").unwrap_or(0);
        if serialized_version.is_some_and(|v| v <= LAST_COPY_AVATAR_IMPORTER_VERSION)
            && let Some(copy_avatar) = boolean(imp, "copyAvatar")
        {
            avatar_setup = if copy_avatar { 2 } else { 1 };
        }
        if animation_type == 3 {
            if avatar_setup == 0 {
                avatar_setup = if source_avatar.is_some() { 2 } else { 1 };
            }
        } else if animation_type != 2 {
            avatar_setup = 0;
        }
        if avatar_setup != 2 {
            source_avatar = None;
        }
        Self {
            global_scale: float(imp, "meshes.globalScale").unwrap_or(1.0),
            use_file_scale: boolean(imp, "meshes.useFileScale").unwrap_or(true),
            bake_axis_conversion: boolean(imp, "meshes.bakeAxisConversion").unwrap_or(false),
            import_blend_shapes: boolean(imp, "meshes.importBlendShapes").unwrap_or(true),
            add_colliders: boolean(imp, "meshes.addColliders").unwrap_or(false),
            import_deform_percent: boolean(imp, "importBlendShapeDeformPercent").unwrap_or(true),
            swap_uv_channels: boolean(imp, "meshes.swapUVChannels").unwrap_or(false),
            normals: match int(imp, "tangentSpace.normalImportMode").unwrap_or(0) {
                1 => NormalMode::Calculate,
                2 => NormalMode::None,
                _ => NormalMode::Import,
            },
            normal_smoothing_angle: float(imp, "tangentSpace.normalSmoothAngle").unwrap_or(60.0),
            normal_calculation: int(imp, "tangentSpace.normalCalculationMode").unwrap_or(4),
            normal_smoothing_source: int(imp, "tangentSpace.normalSmoothingSource").unwrap_or(0),
            blend_shape_normals: match int(imp, "tangentSpace.blendShapeNormalImportMode")
                .unwrap_or(1)
            {
                0 => NormalMode::Import,
                2 => NormalMode::None,
                _ => NormalMode::Calculate,
            },
            // ModelImporterTangents: Import 0, CalculateLegacy 1, None 2, CalculateMikk 3,
            // CalculateLegacyWithSplitTangents 4.
            tangents: match int(imp, "tangentSpace.tangentImportMode").unwrap_or(3) {
                0 => TangentMode::Import,
                2 => TangentMode::None,
                _ => TangentMode::Calculate,
            },
            material_import: match int(imp, "materials.materialImportMode") {
                Some(0) => MaterialImportMode::None,
                Some(1) => MaterialImportMode::Legacy,
                Some(_) => MaterialImportMode::Description,
                None if boolean(imp, "materials.importMaterials") == Some(false) => {
                    MaterialImportMode::None
                }
                None if current => MaterialImportMode::Description,
                None => MaterialImportMode::Legacy,
            },
            material_location: match int(imp, "materials.materialLocation") {
                Some(0) => MaterialLocation::External,
                Some(_) => MaterialLocation::InPrefab,
                None if current => MaterialLocation::InPrefab,
                None => MaterialLocation::External,
            },
            material_name: int(imp, "materials.materialName").unwrap_or(0),
            material_search: int(imp, "materials.materialSearch").unwrap_or(1),
            use_srgb_material_color: boolean(imp, "meshes.useSRGBMaterialColor").unwrap_or(true),
            animation_type,
            avatar_setup,
            source_avatar,
            import_animation: boolean(imp, "importAnimation").unwrap_or(true),
            sort_hierarchy_by_name: boolean(imp, "meshes.sortHierarchyByName").unwrap_or(true),
            preserve_hierarchy: boolean(imp, "meshes.preserveHierarchy").unwrap_or(false),
            // Read/Write: older metas place `isReadable` under `meshes:` while 6000.0 metas write
            // it under `animations:`. An empty/unversioned section without `serializedVersion`
            // defaults to true (matches Unity 6000.0.71f1, tests/projects/metayamlresilience).
            is_readable: boolean(imp, "meshes.isReadable")
                .or_else(|| boolean(imp, "animations.isReadable"))
                .unwrap_or(int(imp, "serializedVersion").is_none()),
            // A meta without `fileIdsGeneration` hashes names (generation 1) when its importer
            // version is 20100 or older, else paths (measured: tests/projects/modelfileids OldMeta,
            // OldMetaGen2); a model without a meta is imported as new.
            file_ids_generation: int(imp, "meshes.fileIdsGeneration").unwrap_or(
                if int(imp, "serializedVersion")
                    .is_some_and(|v| v <= LAST_NAME_HASH_IMPORTER_VERSION)
                {
                    1
                } else {
                    2
                },
            ),
            node_name_collision_strategy: int(imp, "meshes.nodeNameCollisionStrategy").unwrap_or(
                if int(imp, "serializedVersion")
                    .is_some_and(|v| v <= LAST_GLOBAL_NAME_COLLISION_IMPORTER_VERSION)
                {
                    0
                } else {
                    1
                },
            ),
            weld_vertices: boolean(imp, "meshes.weldVertices").unwrap_or(true),
            keep_unused_vertices: mesh_optimization_flags(imp) & MESH_OPTIMIZATION_VERTEX_ORDER
                == 0,
            optimize_polygon_order: mesh_optimization_flags(imp) & MESH_OPTIMIZATION_POLYGON_ORDER
                != 0,
            optimize_vertex_order: mesh_optimization_flags(imp) & MESH_OPTIMIZATION_VERTEX_ORDER
                != 0,
            secondary_uv: SecondaryUvSettings::read(imp),
            optimize_game_objects: boolean(imp, "animations.optimizeGameObjects").unwrap_or(false),
            extra_exposed_transform_paths: imp
                .path("animations.extraExposedTransformPaths")
                .and_then(Value::as_seq)
                .unwrap_or_default()
                .iter()
                .filter_map(|v| v.as_str().map(str::to_string))
                .collect(),
            import_cameras: boolean(imp, "meshes.importCameras").unwrap_or(true),
            import_lights: boolean(imp, "meshes.importLights").unwrap_or(true),
            import_physical_cameras: boolean(imp, "meshes.importPhysicalCameras").unwrap_or(true),
            import_animated_custom_properties: boolean(
                imp,
                "animations.importAnimatedCustomProperties",
            )
            .unwrap_or(false),
            remove_constant_scale_curves: boolean(imp, "animations.removeConstantScaleCurves")
                .unwrap_or(false),
            auto_generate_avatar_mapping_if_unspecified: boolean(
                imp,
                "autoGenerateAvatarMappingIfUnspecified",
            )
            .unwrap_or(true),
            has_extra_root: boolean(imp, "humanDescription.hasExtraRoot").unwrap_or(false),
            add_humanoid_extra_root_only_when_using_avatar: boolean(
                imp,
                "addHumanoidExtraRootOnlyWhenUsingAvatar",
            )
            .unwrap_or_else(|| int(imp, "serializedVersion").is_none_or(|v| v > 21099)),
        }
    }
}

/// An object of the model with its fileID.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct FileId {
    pub id: i64,
    pub source: FileIdSource,
}

impl From<(i64, FileIdSource)> for FileId {
    fn from((id, source): (i64, FileIdSource)) -> Self {
        Self { id, source }
    }
}

/// A node: a GameObject with its Transform. `nodes[0]` is the root.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ModelNode {
    /// The GameObject's name (the file name for the root).
    pub name: String,
    pub parent: Option<u32>,
    pub children: Vec<u32>,
    /// Local transform in Unity's space.
    pub position: [f32; 3],
    /// `(x, y, z, w)`.
    pub rotation: [f32; 4],
    pub scale: [f32; 3],
    pub game_object: FileId,
    pub transform: FileId,
    pub renderer: Option<ModelRenderer>,
    #[serde(default)]
    pub camera: Option<ModelCamera>,
    #[serde(default)]
    pub light: Option<ModelLight>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum RendererKind {
    /// MeshFilter + MeshRenderer.
    Mesh,
    SkinnedMesh,
}

/// The renderer component(s) of a node.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ModelRenderer {
    pub kind: RendererKind,
    /// Index into [`ImportedModel::meshes`].
    pub mesh: u32,
    /// Per submesh, an index into [`ImportedModel::materials`] (`None`: no material assigned).
    pub materials: Vec<Option<u32>>,
    /// The MeshRenderer or SkinnedMeshRenderer.
    pub renderer: FileId,
    /// The MeshFilter (`RendererKind::Mesh` only).
    pub filter: Option<FileId>,
    /// The MeshCollider `addColliders` gives a mesh node (`RendererKind::Mesh` only).
    #[serde(default)]
    pub collider: Option<FileId>,
    /// Skinned: the bone nodes, in the order of the mesh's bone indices and bind poses.
    pub bones: Vec<u32>,
    pub root_bone: Option<u32>,
    /// Skinned: the blend shapes' initial weights (percent; the file's DeformPercent).
    #[serde(default)]
    pub blend_shape_weights: Vec<f32>,
    /// Skinned with a root bone: `localBounds` (centre, extents) in the root bone's space.
    #[serde(default)]
    pub local_bounds: Option<([f32; 3], [f32; 3])>,
    /// Skinned: `updateWhenOffscreen`, set when a sampled pose's root bone has no inverse.
    #[serde(default)]
    pub update_when_offscreen: bool,
}

/// A blend shape channel of a mesh: its frames by increasing weight.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ModelBlendShape {
    pub name: String,
    pub frames: Vec<ModelBlendFrame>,
}

/// A frame: its full weight (percent) and the deltas per mesh vertex (normals and tangents empty
/// when not imported or calculated).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ModelBlendFrame {
    pub weight: f32,
    pub vertices: Vec<[f32; 3]>,
    pub normals: Vec<[f32; 3]>,
    pub tangents: Vec<[f32; 3]>,
}

/// Up to four bone influences, heaviest first, weights summing to 1.
#[derive(Debug, Clone, Copy, PartialEq, Default, Serialize, Deserialize)]
pub struct BoneWeight {
    pub bones: [u16; 4],
    pub weights: [f32; 4],
}

/// A Mesh object.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ModelMesh {
    pub name: String,
    pub file_id: FileId,
    pub positions: Vec<[f32; 3]>,
    /// Empty when normals are not imported.
    pub normals: Vec<[f32; 3]>,
    /// Empty unless imported from the file (see [`ModelSettings::tangents`]).
    pub tangents: Vec<[f32; 4]>,
    /// UV channels 0..=7 present in the file (`uvs[0]` is `Mesh.uv`).
    pub uvs: Vec<Vec<[f32; 2]>>,
    /// Empty when the file has no vertex colours.
    pub colors: Vec<[f32; 4]>,
    /// Triangle lists, one per submesh (material slot), clockwise front faces as in Unity.
    pub submeshes: Vec<Vec<u32>>,
    /// Per vertex, for skinned meshes (empty otherwise).
    pub bone_weights: Vec<BoneWeight>,
    /// Per bone: mesh space to bone space at bind time, column-major 4×4.
    pub bind_poses: Vec<[f32; 16]>,
    pub bounds_min: [f32; 3],
    pub bounds_max: [f32; 3],
    #[serde(default)]
    pub blend_shapes: Vec<ModelBlendShape>,
}

/// A material slot of the model. Which Material asset fills it (embedded, extracted, remapped
/// through `externalObjects`, or found by the legacy material search) is decided by the caller.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ModelMaterial {
    pub name: String,
    /// The FBX material as the importer describes it (empty for the legacy "No Name" material of
    /// slots without one).
    pub description: MaterialDescription,
    /// The embedded Material sub-asset's fileID.
    pub file_id: FileId,
    /// The Material assigned to this name in `externalObjects`, if any.
    pub remap: Option<ObjectRef>,
}

/// The LODGroup the importer adds to the root when node names end in `_LOD<n>`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ModelLodGroup {
    pub file_id: FileId,
    /// Per level, the nodes whose renderers it draws.
    pub lods: Vec<ModelLod>,
    /// The levels' bounds in the root's space: centre and largest extent.
    pub local_reference_point: [f32; 3],
    pub size: f32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ModelLod {
    pub screen_relative_height: f32,
    pub renderers: Vec<u32>,
}

/// A keyframe of a baked transform curve (seconds from the clip's start).
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct Key<const N: usize> {
    pub time: f32,
    #[serde(with = "serde_arrays")]
    pub value: [f32; N],
}

/// `[f32; N]` for serde (which derives only up to fixed sizes it knows).
mod serde_arrays {
    use serde::{Deserialize, Deserializer, Serialize, Serializer};

    pub fn serialize<S: Serializer, const N: usize>(
        value: &[f32; N],
        s: S,
    ) -> Result<S::Ok, S::Error> {
        value.as_slice().serialize(s)
    }

    pub fn deserialize<'de, D: Deserializer<'de>, const N: usize>(
        d: D,
    ) -> Result<[f32; N], D::Error> {
        let v = Vec::<f32>::deserialize(d)?;
        v.try_into()
            .map_err(|_| serde::de::Error::custom("wrong array length"))
    }
}

/// The animated transform of one node in a clip, in Unity's space (local position, rotation as
/// `(x, y, z, w)`, scale). Empty lists: the property is not animated.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NodeCurves {
    /// The node's path from the model root (`""` for the root), as clips bind it.
    pub path: String,
    pub positions: Vec<Key<3>>,
    pub rotations: Vec<Key<4>>,
    pub scales: Vec<Key<3>>,
    /// Per key of `positions`, `rotations` and `scales`, its slopes where the import sets them
    /// (keyframe-reduced clips keep each key's slopes from the every-frame curve; their rotation
    /// keys are already continuous); empty: derived from the keys (see the accessors).
    #[serde(default)]
    pub position_slopes: curves::Slopes<3>,
    #[serde(default)]
    pub rotation_slopes: curves::Slopes<4>,
    #[serde(default)]
    pub scale_slopes: curves::Slopes<3>,
}

impl NodeCurves {
    /// The keys moved `start` seconds earlier (see `take_key_time`).
    fn shift(&mut self, start: f32) {
        curves::shift_keys(&mut self.positions, start);
        curves::shift_keys(&mut self.rotations, start);
        curves::shift_keys(&mut self.scales, start);
    }

    /// A node's curves with slopes derived from their keys.
    pub fn new(
        path: String,
        positions: Vec<Key<3>>,
        rotations: Vec<Key<4>>,
        scales: Vec<Key<3>>,
    ) -> Self {
        Self {
            path,
            positions,
            rotations,
            scales,
            position_slopes: Vec::new(),
            rotation_slopes: Vec::new(),
            scale_slopes: Vec::new(),
        }
    }

    /// The position keys' slopes (derived: linear, see [`ModelClip::smooth`]).
    pub fn positions_slopes(&self) -> curves::Slopes<3> {
        explicit_or(&self.position_slopes, &self.positions, false)
    }

    /// The scale keys' slopes (derived: smooth when the clip is).
    pub fn scales_slopes(&self, smooth: bool) -> curves::Slopes<3> {
        explicit_or(&self.scale_slopes, &self.scales, smooth)
    }

    /// The rotation keys as the clip stores them, each in the previous one's hemisphere, and
    /// their slopes (derived: smooth when the clip is).
    pub fn rotation_track(&self, smooth: bool) -> (Vec<Key<4>>, curves::Slopes<4>) {
        if self.rotation_slopes.len() == self.rotations.len() && !self.rotations.is_empty() {
            return (self.rotations.clone(), self.rotation_slopes.clone());
        }
        let keys = curves::continuous_rotations(&self.rotations);
        let slopes = curves::key_slopes(&keys, smooth);
        (keys, slopes)
    }
}

/// `explicit` when it has a slope pair per key, else the keys' derived slopes.
fn explicit_or<const N: usize>(
    explicit: &curves::Slopes<N>,
    keys: &[Key<N>],
    smooth: bool,
) -> curves::Slopes<N> {
    if explicit.len() == keys.len() && !keys.is_empty() {
        explicit.clone()
    } else {
        curves::key_slopes(keys, smooth)
    }
}

/// An animated float of a component in a clip (a blend shape's weight: `blendShape.<name>` on
/// a SkinnedMeshRenderer).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct FloatCurve {
    pub path: String,
    pub attribute: String,
    pub class_id: i32,
    pub keys: Vec<Key<1>>,
    /// Per key, its slopes where the import sets them (blend shape weights: smooth on every
    /// frame, or those keyframe reduction keeps); empty: linear.
    #[serde(default)]
    pub slopes: curves::Slopes<1>,
}

impl FloatCurve {
    /// The keys' slopes (derived: linear).
    pub fn key_slopes(&self) -> curves::Slopes<1> {
        explicit_or(&self.slopes, &self.keys, false)
    }
}

/// An AnimationClip sub-asset: one take of the file, or a range of it from the meta's
/// `clipAnimations`, baked to keyframes at the file's frame rate (ufbx's baker).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ModelClip {
    pub name: String,
    pub file_id: FileId,
    /// Made for the legacy Animation component (`animationType` Legacy).
    pub legacy: bool,
    pub sample_rate: f32,
    /// Where the clip starts on its take, seconds in single precision: its keys' times are the
    /// take's less this (see `take_key_time`); a Humanoid clip's muscle conversion samples from it.
    #[serde(default)]
    pub take_start: f32,
    /// Seconds.
    pub length: f32,
    pub wrap_mode: i32,
    pub loop_time: bool,
    pub loop_blend: bool,
    pub cycle_offset: f32,
    pub curves: Vec<NodeCurves>,
    #[serde(default)]
    pub floats: Vec<FloatCurve>,
    /// The clip's animation events from the importer's settings, times in seconds.
    #[serde(default)]
    pub events: Vec<ClipEvent>,
    /// Curves of `clipAnimations[].curves`: float curves on the root's Animator, named after
    /// the parameter they drive, times in seconds.
    #[serde(default)]
    pub parameters: Vec<ParameterCurve>,
    /// Which transforms keep their curves (`maskType`, `transformMask`, `maskSource`).
    #[serde(default)]
    pub mask: ClipMask,
    #[serde(default)]
    pub additive_reference: AdditiveReference,
    #[serde(default)]
    pub settings: ClipSettings,
    /// The Editor's `__preview__<take>` clip of a whole take (HideInHierarchy).
    #[serde(default)]
    pub preview: bool,
    /// Keys on every frame, rotations and scales with smooth tangents (the mean of the slopes to
    /// the neighbouring keys) and positions linear, as animation compression Off makes them (measured,
    /// tests/projects/modelclips); else linear between the keys.
    #[serde(default)]
    pub smooth: bool,
    /// A Humanoid clip under a reducing animation compression: the error (a fraction, the
    /// importer's Position Error / 100) its muscle curves are reduced with once they are
    /// converted from these every-frame transform curves. The Editor reduces every curve of
    /// such a clip (body, goals, muscles) as a float curve with that one error, whatever the
    /// rotation and scale errors (matches the Unity 6000.0.71f1 Editor, tests/projects/modelclips
    /// HumanReduced, HumanOptimal). None: the keys stay on every frame.
    #[serde(default)]
    pub human_key_reduction: Option<f32>,
    /// A Humanoid clip: the paths of the nodes whose transform curves the clip has beside its
    /// muscle curves, if they turn out not to be bones of the human skeleton (which only the
    /// avatar knows): the nodes the take animates and the clip's mask leaves on. With mask type
    /// None there are none; an asset mask is applied where the model's documents are made.
    /// The curves of every node stay in `curves` for the conversion (matches the Unity
    /// 6000.0.71f1 Editor, tests/projects/modelclips HumanTwistNone, HumanTwistAll,
    /// HumanTwistPart). None for other rigs.
    #[serde(default)]
    pub human_transforms: Option<Vec<String>>,
    /// For a Humanoid clip, the kept transform-channel bitmask (bit 0 = position, bit 1 =
    /// rotation, bit 2 = scale) for each path in `human_transforms`, so non-humanoid extra bones
    /// retain only their animated channels while human skeleton nodes still pass full T/R/S into
    /// muscle conversion (matches the Unity 6000.0.71f1 Editor, `tests/projects/modelanimempty`).
    #[serde(default)]
    pub human_transform_channels: Vec<(String, u8)>,
    /// A Humanoid clip: the parts of the humanoid body its `bodyMask` turns off, one bit per
    /// part in AvatarMaskBodyPart order (Root, Body, Head, LeftLeg, RightLeg, LeftArm,
    /// RightArm, LeftFingers, RightFingers, LeftFootIK, RightFootIK, LeftHandIK, RightHandIK).
    /// The converted clip has no Animator curves of those parts. The Editor takes them from the
    /// meta's `bodyMask` whatever the mask type, also with a mask copied from another asset,
    /// whose own body parts are not read (matches the Unity 6000.0.71f1 Editor,
    /// tests/projects/modelclips HumanMaskBody, HumanMaskAsset, HumanMaskStale, HumanMaskNone,
    /// HumanMaskRest, HumanMaskRoot). 0 for other rigs.
    #[serde(default)]
    pub human_parts_off: u16,
    /// For a partial-take Humanoid clip (`firstFrame`/`lastFrame` differing from the take's full
    /// span), the clip's `(start, end)` time in seconds on the take (`firstFrame / fps`,
    /// `lastFrame / fps` in single precision). When `Some`, `curves` carries the whole take's
    /// transform curves shifted by `take_start` so muscle conversion and keyframe reduction run on
    /// the full take before slicing to `(start, end)` and offsetting body muscles.
    #[serde(default)]
    pub human_clip_range: Option<(f32, f32)>,
}

/// A clip's transform mask. The Editor removes the curves of transforms the mask leaves out
/// (weight 0, or not listed); the curves of their children stay.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub enum ClipMask {
    /// `maskType` None (3): every curve stays, whatever `transformMask` lists.
    #[default]
    None,
    /// `maskType` CreateFromThisModel (0): the meta's `transformMask` (path, weight).
    Paths(Vec<(String, f32)>),
    /// `maskType` CopyFromOther (1): the AvatarMask asset `maskSource` names. The Editor reads
    /// the asset, not the copy in `transformMask`.
    Asset { guid: String, file_id: i64 },
}

/// `hasAdditiveReferencePose` and `additiveReferencePoseFrame`: a frame within the clip refers to
/// the clip itself (time from its first frame); one outside it to the take's preview clip (time
/// from the take's start).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct AdditiveReference {
    pub enabled: bool,
    /// The fileID of the reference clip in this model.
    pub clip: Option<i64>,
    pub time: f32,
}

/// The clip settings the importer passes on unchanged (AnimationClipSettings).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ClipSettings {
    pub mirror: bool,
    pub orientation_offset_y: f32,
    pub level: f32,
    pub loop_blend_orientation: bool,
    pub loop_blend_position_y: bool,
    pub loop_blend_position_xz: bool,
    pub keep_original_orientation: bool,
    pub keep_original_position_y: bool,
    pub keep_original_position_xz: bool,
    pub height_from_feet: bool,
}

impl Default for ClipSettings {
    fn default() -> Self {
        Self {
            mirror: false,
            orientation_offset_y: 0.0,
            level: 0.0,
            loop_blend_orientation: false,
            loop_blend_position_y: false,
            loop_blend_position_xz: false,
            keep_original_orientation: false,
            keep_original_position_y: true,
            keep_original_position_xz: false,
            height_from_feet: false,
        }
    }
}

/// A float curve with its own tangents (a clip's parameter curve).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ParameterCurve {
    pub name: String,
    pub keys: Vec<CurveKey>,
    pub pre_infinity: i32,
    pub post_infinity: i32,
}

/// A Keyframe as Unity serializes it.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
pub struct CurveKey {
    pub time: f32,
    pub value: f32,
    pub in_slope: f32,
    pub out_slope: f32,
    pub tangent_mode: i32,
    pub weighted_mode: i32,
    pub in_weight: f32,
    pub out_weight: f32,
}

/// An AnimationEvent of an imported clip (`clipAnimations[].events`).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ClipEvent {
    pub time: f32,
    pub function_name: String,
    pub data: String,
    pub float_parameter: f32,
    pub int_parameter: i32,
    pub message_options: i32,
}

/// An imported model.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ImportedModel {
    /// The file name without extension: the root GameObject's name.
    pub name: String,
    /// Depth-first, parents before children; `nodes[0]` is the root.
    pub nodes: Vec<ModelNode>,
    /// The nodes depth first in the file's child order (before `sortHierarchyByName`): the
    /// order of the avatar the importer builds from the model (measured: deoptimizing a
    /// hierarchy recreates bones in this order, tests/projects/animoptimize).
    #[serde(default)]
    pub file_order: Vec<u32>,
    pub meshes: Vec<ModelMesh>,
    pub materials: Vec<ModelMaterial>,
    pub clips: Vec<ModelClip>,
    /// The root's Animator (Generic/Humanoid) or Animation (Legacy) component.
    pub animator: Option<FileId>,
    /// The Avatar sub-asset (Generic/Humanoid).
    pub avatar: Option<FileId>,
    /// A Humanoid avatar's `humanDescription` as the meta has it (bone mapping, T-pose skeleton,
    /// limits and parameters); the engine builds the human from it and the model's hierarchy.
    #[serde(default)]
    pub human_description: Option<Value>,
    /// The LODGroup of the root, when nodes are named as LOD levels.
    #[serde(default)]
    pub lod_group: Option<ModelLodGroup>,
    /// The effective position scale.
    pub scale: f32,
    pub settings: ModelSettings,
    /// Content of the file that was not imported.
    pub warnings: Vec<String>,
    /// The nodes with FBX user properties (`OnPostprocessGameObjectWithUserProperties`): the
    /// node's index and its properties in the file's order.
    #[serde(default)]
    pub user_properties: Vec<(u32, Vec<UserProperty>)>,
    /// Animated FBX user-defined property curves for `OnPostprocessGameObjectWithAnimatedUserProperties`.
    #[serde(default)]
    pub animated_user_properties: Vec<AnimatedUserProperty>,
    /// Animation takes present in the file (`ModelImporter.defaultClipAnimations`).
    #[serde(default)]
    pub takes: Vec<ModelTakeInfo>,
    /// The name of the file's single top-level node when it became the root (which is named
    /// after the file).
    #[serde(default)]
    pub root_node_name: Option<String>,
    /// The meta's fileID table, which [`ImportedModel::hierarchy_file_ids`] takes IDs from.
    #[serde(default)]
    pub file_id_table: FileIdTable,
    /// Why the file's content could not be read, when the Editor logs it: the model is then an
    /// empty file's (see `read_failure`), and its import logs [`ModelReadError::message`].
    #[serde(default)]
    pub read_error: Option<ModelReadError>,
}

/// A model file whose content does not read as a model. The Editor imports it as an empty root
/// and logs an error naming why (matches the Unity 6000.0.71f1 Editor, tests/projects/brokenmodel).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub enum ModelReadError {
    /// No reader recognises the file (no bytes, text or data that is no model).
    Unreadable,
    /// A binary FBX whose content does not read (cut short).
    Corrupted,
    /// A whole ASCII FBX the loader rejects (its reason), which the Editor may read: Unbound
    /// imports an empty root and says so (not measured).
    Unread(String),
}

impl ModelReadError {
    /// The error the import logs for the asset at project path `path`, whose file the project
    /// shows under the directory `root` (the parent of `Application.dataPath`).
    pub fn message(&self, root: &str, path: &str) -> String {
        let root = root.replace('\\', "/");
        let shown = format!("{}/{path}", root.trim_end_matches('/'));
        match self {
            ModelReadError::Unreadable => format!(
                "ImportFBX Errors:\nCouldn't read file {shown}.\nNone of the registered readers can process the file\n\n"
            ),
            ModelReadError::Corrupted => format!(
                "ImportFBX Errors:\nCouldn't import file {shown}.\nFile is corrupted: '{}'\n\n",
                path.rsplit('/').next().unwrap_or(path)
            ),
            ModelReadError::Unread(reason) => format!(
                "Unbound: '{path}' does not read as an FBX ({reason}); it imports as an empty root (the Editor's import of it is not measured)"
            ),
        }
    }
}

/// A user property of a node (an FBX property flagged as user-defined), with the value
/// `OnPostprocessGameObjectWithUserProperties` gets.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct UserProperty {
    pub name: String,
    pub value: UserValue,
}

/// A user property's value by its FBX type (matches the Unity 6000.0.71f1 Editor,
/// tests/projects/assetpostprocessors UserProps.fbx): a boolean, an integer, a number of any
/// precision as a float, a string, a vector as `(x, y, z, 0)` and a colour with each channel
/// rounded to 8 bits and alpha 1.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum UserValue {
    Bool(bool),
    Int(i32),
    Float(f32),
    String(String),
    Vector([f32; 4]),
    Color([f32; 4]),
}

/// An object of a model's hierarchy as a postprocessor left it, for its fileID.
pub struct HierarchyObject<'a> {
    pub class_id: i32,
    pub class_name: &'a str,
    /// Its GameObject's path below the root (`""` for the root).
    pub below_root: &'a str,
}

impl ImportedModel {
    /// The fileIDs the hierarchy objects get, in this order, as the import gives them after its
    /// postprocessors: by each object's final path and name (matches the Unity 6000.0.71f1
    /// Editor, tests/projects/assetpostprocessors fileid.*: a renamed node's objects and an added
    /// one hash their paths as they are then), the meta's table first. The objects of an
    /// unchanged hierarchy, given in its depth-first order, get the IDs the import gave them.
    pub fn hierarchy_file_ids(&self, objects: &[HierarchyObject]) -> Vec<i64> {
        let mut ids = FileIdAllocator::new(&self.file_id_table);
        let assets = self
            .meshes
            .iter()
            .map(|m| m.file_id.id)
            .chain(self.materials.iter().map(|m| m.file_id.id))
            .chain(self.clips.iter().map(|c| c.file_id.id))
            .chain(self.avatar.map(|a| a.id));
        for id in assets {
            ids.reserve(id);
        }
        objects
            .iter()
            .map(|o| {
                let (key, path) = if o.below_root.is_empty() {
                    (ROOT_NODE_NAME, STABLE_ROOT_PATH.to_string())
                } else {
                    let name = o.below_root.rsplit('/').next().unwrap_or(o.below_root);
                    (name, format!("{STABLE_ROOT_PATH}/{}", o.below_root))
                };
                hierarchy_id(
                    &mut ids,
                    self.file_id_table.legacy,
                    self.settings.file_ids_generation,
                    o.class_id,
                    o.class_name,
                    key,
                    &path,
                )
                .0
            })
            .collect()
    }

    /// The node whose GameObject or Transform has `file_id`.
    pub fn node_by_file_id(&self, file_id: i64) -> Option<(usize, &ModelNode)> {
        self.nodes
            .iter()
            .enumerate()
            .find(|(_, n)| n.game_object.id == file_id || n.transform.id == file_id)
    }

    /// The mesh with `file_id`.
    pub fn mesh_by_file_id(&self, file_id: i64) -> Option<&ModelMesh> {
        self.meshes.iter().find(|m| m.file_id.id == file_id)
    }
}

/// The normal of a vertex no face uses (measured: tests/projects/lightmapuvs).
const UNUSED_VERTEX_NORMAL: [f32; 3] = [1.0, 1.0, 1.0];

/// `meshes.meshOptimizationFlags`. A meta from before the flags has `optimizeMeshForGPU`, which
/// is the vertex order alone: the polygon order stays on with it off (measured: lightmapuvs
/// OldOptOff equals OptPolygons, OldOptOn's Cylinder and Multi equal Off). Without either, everything, the
/// importer's default.
fn mesh_optimization_flags(imp: &Value) -> i64 {
    int(imp, "meshes.meshOptimizationFlags").unwrap_or_else(|| {
        match boolean(imp, "meshes.optimizeMeshForGPU") {
            Some(false) => MESH_OPTIMIZATION_POLYGON_ORDER,
            _ => MESH_OPTIMIZATION_POLYGON_ORDER | MESH_OPTIMIZATION_VERTEX_ORDER,
        }
    })
}

/// `MeshOptimizationFlags.PolygonOrder`.
const MESH_OPTIMIZATION_POLYGON_ORDER: i64 = 1;
/// `MeshOptimizationFlags.VertexOrder`.
const MESH_OPTIMIZATION_VERTEX_ORDER: i64 = 2;

/// The model importer, with the release's reading of OBJ material libraries and the Editor
/// installation's Blender export script (see [`blend`]).
#[derive(Debug, Clone)]
pub struct ModelImporter {
    pub mtl: &'static MtlRules,
    /// The installation's `Tools/Unity-BlenderToFBX.py`, which converts `.blend` files.
    pub blender_script: Option<std::path::PathBuf>,
}

impl ModelImporter {
    pub fn for_release(version: &UnityVersion) -> Self {
        Self {
            mtl: MtlRules::of(version),
            blender_script: None,
        }
    }

    /// With the Blender export script of the installation whose data directory is `data`.
    pub fn with_installation(mut self, data: &Path) -> Self {
        self.blender_script = Some(data.join(blend::EXPORT_SCRIPT));
        self
    }
}

impl Default for ModelImporter {
    /// The importer of the default release (the 6000.0 family).
    fn default() -> Self {
        Self::for_release(&UnityVersion::new(6000, 0, 0))
    }
}

impl Importer for ModelImporter {
    type Output = ImportedModel;
    const KIND: &'static str = "models";
    // 60: `addColliders` gives every mesh node a MeshCollider.
    // 61: the nodes' FBX user properties, the root node's name and the fileID table are kept.
    // 62: OBJ bindings a missing or incomplete material library does not resolve are dropped.
    // (`.blend` files, imported since, had no entries before: their key also holds Blender's.)
    // 64: a file whose content does not read imports as an empty file of its format (`read_error`).
    // 65: `source_avatar` also reads Unity 6000.0 `lastHumanDescriptionAvatarSource`.
    // 66: FBX cameras, lights, CameraDescription/LightDescription, takes, and animated user properties.
    // 67: sliced native animated user-property curves and warnings for animated camera/light properties.
    // 68: sequential floating-point summation in lightmap UV parametrization, metrics, and chart packing.
    // 69: stop after the first opposite-winding neighbor per half-edge and guard fan walks on non-manifold meshes.
    // 70: drop empty/0-key/out-of-span AnimationCurveNodes, apply removeConstantScaleCurves, and use rest Lcl defaults for unkeyed translation/scale axes.
    // 71: humanoid auto-mapping and extra-root settings.
    // 72: match Unity 6000.0.71f1 nodeNameCollisionStrategy (0/1, empty names, 21201 boundary), file-order mesh asset IDs, pre-scale MikkTSpace + robust tangent normalization, and 8-bit vertex-color quantization before splitting.
    // 73: FBX Bake Axis Conversion for animations, skinning, and blend shapes; shared calculated blend-shape normals and MikkTSpace tangents; per-vertex blend-shape skinned bounds; unkeyed near-zero rest scale clamping during pivot/rotation-order conversion.
    // 74: load FBX smoothing groups when calculating blend-shape normals with imported base normals; normalize imported blend-shape normals before delta subtraction; scope zero-scale pivot conversion to node-local pivots and collapse keyed zero-scale rotations to identity; compute smooth slopes on MotionT/MotionQ curves.
    // 75: match Unity 6000.0.71f1 ModelImporter.isReadable serializedVersion >= 19300 and unversioned default.
    // 76: rescale mismatched humanDescription.skeleton positions against meshes.globalScale on import.
    // 77: remove stale humanoid retargeting warning; expand single-key FBX curves to a 1-frame span and match Unity 6000.0.71f1 0-frame take clip handling.
    // 78: upgrade legacy ModelImporter copyAvatar (serializedVersion <= 26) into avatarSetup, apply Humanoid/None/Legacy avatarSetup consistency, and only add root Animator when avatarSetup == 1 (CreateFromThisModel).
    // 79: retain normalized humanDescription for CopyFromOther (avatarSetup == 2) humanoid animation clips.
    // 80: support partial-take humanoid FBX clips via full-take muscle conversion and clip-range slicing.
    const VERSION: u32 = 80;

    fn dependencies(&self, source: &Path) -> Result<Vec<std::path::PathBuf>> {
        if !source
            .extension()
            .is_some_and(|e| e.eq_ignore_ascii_case("obj"))
        {
            return Ok(Vec::new());
        }
        let bytes = std::fs::read(source)?;
        Ok(obj_material_libraries(source, &bytes))
    }

    fn import(&self, source: &Path, bytes: &[u8], meta: &Value) -> Result<ImportedModel> {
        import_with(self, source, bytes, meta)
    }

    fn options_key(&self) -> String {
        self.mtl.name.to_string()
    }

    fn source_key(&self, source: &Path) -> Result<String> {
        Ok(if blend::is_blend(source) {
            blend::conversion_key(self.blender_script.as_deref())
        } else {
            String::new()
        })
    }
}

/// The order `sortHierarchyByName` gives sibling names (matches the Unity 6000.0.71f1 Editor,
/// tests/projects/lightmapuvs Names/Order, Names/OrderFbx and Names/Ties). Names compare byte by
/// byte: ASCII letters without case, other bytes above `9` by value, bytes up to `/` (space, most
/// punctuation) before numbers, and runs of digits as numbers: leading zeros skipped, more digits
/// first decide, then the value (in chunks of eight digits). After the end of either name, the
/// one with more bytes is first (`a01` before `A1`). Names that differ only in ASCII letter case
/// or in where leading zeros sit are equal; the sort leaves those where the Editor's `std::sort`
/// does (`unbound_compat::EditorSort`). Bytes outside ASCII are not measured.
/// The order a node's children take when the importer sorts the hierarchy by name
/// (`sortHierarchyByName`), as indices into `names`: what the importer does after the model's
/// postprocessors ran (matches the Unity 6000.0.71f1 Editor, tests/projects/assetpostprocessors
/// `*.children`: a child added in OnPostprocessModel sorts among the others, a renamed one by its
/// new name).
pub fn hierarchy_name_sort(names: &[&str]) -> Vec<usize> {
    let mut order: Vec<usize> = (0..names.len()).collect();
    EditorSort::LibStdCxx.sort_by(&mut order, |a, b| {
        hierarchy_name_order(names[*a], names[*b]).is_lt()
    });
    order
}

fn hierarchy_name_order(a: &str, b: &str) -> std::cmp::Ordering {
    /// Added to the rank of every byte above `9`, so that it ranks after every number: a number
    /// ranks as its value plus `0`, below 2^28 for any chunk of eight digits (also those after a
    /// long number's first, which keep a leading 1).
    const ABOVE_NUMBERS: i64 = 1 << 32;
    let (a, b) = (a.as_bytes(), b.as_bytes());
    let at = |s: &[u8], i: usize| s.get(i).copied().unwrap_or(0);
    // The next element of `s` from `*i`: its rank and, for a number, its count of digits; `long`
    // marks a number longer than eight digits whose next chunk follows.
    let token = |s: &[u8], i: &mut usize, long: &mut bool| -> (i64, i64) {
        let mut c = at(s, *i);
        if c <= b'/' || c > b'9' {
            *i += 1;
            *long = false;
            let rank = if c <= b'/' {
                c as i64
            } else {
                c.to_ascii_lowercase() as i64 + ABOVE_NUMBERS
            };
            return (rank, 0);
        }
        // A chunk after a long number's first keeps its leading zeros.
        let mut n: i64 = if *long { 1 } else { 0 };
        if !*long && c == b'0' {
            while at(s, *i) == b'0' {
                *i += 1;
            }
            c = at(s, *i);
            if !c.is_ascii_digit() {
                return (b'0' as i64, 0);
            }
        }
        let mut count = 0;
        loop {
            if count == 8 {
                let more = (0..)
                    .take_while(|&k| at(s, *i + 8 + k).is_ascii_digit())
                    .count();
                *i += 8;
                *long = true;
                return (n + b'0' as i64, 8 + more as i64);
            }
            n = n * 10 + (at(s, *i + count) - b'0') as i64;
            count += 1;
            if !at(s, *i + count).is_ascii_digit() {
                *i += count;
                *long = false;
                return (n + b'0' as i64, count as i64);
            }
        }
    };
    let (mut i, mut j, mut long_a, mut long_b) = (0, 0, false, false);
    let difference = loop {
        let (rank_a, digits_a) = token(a, &mut i, &mut long_a);
        let (rank_b, digits_b) = token(b, &mut j, &mut long_b);
        if digits_a != digits_b && digits_a != 0 && digits_b != 0 {
            break digits_a - digits_b;
        }
        if rank_a != rank_b {
            break rank_a - rank_b;
        }
        if digits_a != digits_b || rank_a == 0 {
            break j as i64 - i as i64;
        }
    };
    difference.cmp(&0)
}

/// The material libraries an OBJ file names, in order, for dependency hashing and loading: every
/// file of every `mtllib` statement (measured, tests/projects/objmissingmtl TwoLib1 and MultiLine1:
/// the Editor reads them all). A statement's files are separated by whitespace, unless the whole
/// rest of the line names a file that exists (a name with spaces; unmeasured).
fn obj_material_libraries(source: &Path, bytes: &[u8]) -> Vec<std::path::PathBuf> {
    let dir = source.parent().unwrap_or(Path::new("."));
    let text = String::from_utf8_lossy(bytes);
    let mut libraries = Vec::new();
    for (keyword, rest) in text.lines().filter_map(obj_statement) {
        if keyword != "mtllib" || rest.is_empty() {
            continue;
        }
        let whole = dir.join(rest.replace('\\', "/"));
        if whole.is_file() {
            libraries.push(whole);
            continue;
        }
        libraries.extend(
            rest.split_whitespace()
                .map(|name| dir.join(name.replace('\\', "/"))),
        );
    }
    libraries
}

/// The keyword of an OBJ or MTL statement and the rest of its line, without a trailing comment.
fn obj_statement(line: &str) -> Option<(&str, &str)> {
    let line = line.trim().trim_start_matches('\u{feff}');
    let (keyword, rest) = line.split_once(char::is_whitespace)?;
    let end = rest
        .char_indices()
        .find_map(|(i, c)| {
            (c == '#' && (i == 0 || rest[..i].ends_with(char::is_whitespace))).then_some(i)
        })
        .unwrap_or(rest.len());
    Some((keyword, rest[..end].trim()))
}

/// The material names `libraries` define (files that do not exist define none), each with the
/// text of its first definition: the Editor takes a name's first definition (measured,
/// tests/projects/objmissingmtl TwoLib1 and MultiLine1: Red keeps the first library's color).
fn obj_library_definitions(libraries: &[std::path::PathBuf]) -> Result<Vec<(String, String)>> {
    let mut definitions: Vec<(String, String)> = Vec::new();
    for library in libraries {
        let bytes = match std::fs::read(library) {
            Ok(bytes) => bytes,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => continue,
            Err(e) => {
                return Err(anyhow!(
                    "reading the material library {}: {e}",
                    library.display()
                ));
            }
        };
        let text = String::from_utf8_lossy(&bytes);
        let mut current: Option<usize> = None;
        for line in text.lines() {
            if let Some(("newmtl", name)) = obj_statement(line) {
                current = if definitions.iter().any(|(n, _)| n == name) {
                    None
                } else {
                    definitions.push((name.to_string(), String::new()));
                    Some(definitions.len() - 1)
                };
            }
            if let Some(index) = current {
                definitions[index].1.push_str(line);
                definitions[index].1.push('\n');
            }
        }
    }
    Ok(definitions)
}

/// Whether an OBJ file that names material libraries loses its material bindings: its faces bind
/// materials (`usemtl`) and its libraries (`defined`: the names they define) do not define every one
/// of them, a missing library defining none. The Unity 6000.0.71f1 Editor then imports every face
/// without a material, each mesh with its group's default material (tests/projects/objmissingmtl
/// Missing*, Derived, Undefined1; Mixed1: one undefined binding drops the defined one too; Groups1:
/// for every mesh of the file). Names that differ only in case are unmeasured; a file without a
/// library keeps its bindings (unmeasured).
fn obj_bindings_dropped(bytes: &[u8], defined: &[(String, String)]) -> bool {
    let text = String::from_utf8_lossy(bytes);
    text.lines()
        .filter_map(obj_statement)
        .filter(|(keyword, _)| *keyword == "usemtl")
        .any(|(_, name)| !defined.iter().any(|(n, _)| n == name))
}

/// An OBJ file's text with its `usemtl` statements made comments (lines and their places kept).
fn obj_without_bindings(bytes: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(bytes.len() + 64);
    for line in bytes.split_inclusive(|b| *b == b'\n') {
        let text = String::from_utf8_lossy(line);
        if obj_statement(&text).is_some_and(|(keyword, _)| keyword == "usemtl") {
            out.push(b'#');
        }
        out.extend_from_slice(line);
    }
    out
}

/// Imports a model with `mtl`'s rules, its siblings ordered as this OS's Editor orders them.
pub fn import_model(
    source: &Path,
    bytes: &[u8],
    meta: &Value,
    mtl: &'static MtlRules,
) -> Result<ImportedModel> {
    let importer = ModelImporter {
        mtl,
        blender_script: None,
    };
    import_with(&importer, source, bytes, meta)
}

fn import_with(
    rules: &ModelImporter,
    source: &Path,
    bytes: &[u8],
    meta: &Value,
) -> Result<ImportedModel> {
    let mtl = rules.mtl;
    // A `.blend` file is the FBX Blender writes for it (see `blend`); a `.dae` file is converted
    // from Collada XML to an in-memory FBX 7.4 document (see `collada`).
    let converted = if blend::is_blend(source) {
        Some(blend::convert(source, rules.blender_script.as_deref())?)
    } else if collada::is_dae(source) {
        collada::convert(bytes).ok()
    } else {
        None
    };
    let bytes = converted.as_deref().unwrap_or(bytes);
    let settings = ModelSettings::read(meta);
    let imp = importer(meta, "ModelImporter");
    let is_obj = source
        .extension()
        .is_some_and(|e| e.eq_ignore_ascii_case("obj"));
    let filename = source.to_string_lossy();
    // An OBJ file's material libraries (see `obj_material_libraries`); bindings they do not resolve
    // are dropped (see `obj_bindings_dropped`), decided on the file as written.
    let libraries = if is_obj {
        obj_material_libraries(source, bytes)
    } else {
        Vec::new()
    };
    let definitions = obj_library_definitions(&libraries)?;
    let unbound = (is_obj && !libraries.is_empty() && obj_bindings_dropped(bytes, &definitions))
        .then(|| obj_without_bindings(bytes));
    let bytes = unbound.as_deref().unwrap_or(bytes);
    // An OBJ file is read as the meshes its `g` statements name (see `obj_groups`).
    let (regrouped, group_warning) = if is_obj {
        let (text, warning) = obj_groups::regroup(bytes);
        (Some(text), warning)
    } else {
        (None, None)
    };
    let bytes = regrouped.as_deref().unwrap_or(bytes);
    // ufbx is given the libraries that exist: one by its path, as before; several as one text of
    // each name's first definition; none (or dropped bindings) as nothing to open.
    let existing: Vec<&std::path::PathBuf> = libraries.iter().filter(|l| l.is_file()).collect();
    let (library_name, library_data) = match existing.as_slice() {
        _ if unbound.is_some() => (None, None),
        [] => (None, None),
        [one] => (Some(one.to_string_lossy()), None),
        _ => (
            None,
            Some(
                definitions
                    .iter()
                    .map(|(_, text)| text.as_str())
                    .collect::<String>(),
            ),
        ),
    };
    // Calculated normals that honour smoothing groups need the FBX's own smoothing masks.
    let reads_fbx_smoothing = !is_obj
        && settings.normals != NormalMode::None
        && settings.normal_calculation != 0
        && settings.normal_smoothing_source < 2;
    let load = |bytes: &[u8], raw_axes, retain_dom| {
        ufbx::load_memory(
            bytes,
            ufbx::LoadOpts {
                target_axes: if raw_axes {
                    ufbx::CoordinateAxes::default()
                } else {
                    ufbx::CoordinateAxes::right_handed_y_up()
                },
                space_conversion: ufbx::SpaceConversion::AdjustTransforms,
                // Pivots and geometric transforms are baked as the Editor does (see `pivots`).
                geometry_transform_handling: ufbx::GeometryTransformHandling::Preserve,
                pivot_handling: ufbx::PivotHandling::Retain,
                // Missing normals are calculated as the importer does (see `normals`).
                generate_missing_normals: false,
                // The DOM identifies each geometry's smoothing layer (see `fbx_smoothing`) and
                // the file's order of user properties.
                retain_dom,
                filename: filename.as_ref().into(),
                // Explicit selection keeps the loader's inputs identical to the cache dependencies.
                obj_mtl_path: library_name.as_deref().unwrap_or("").into(),
                obj_mtl_data: library_data
                    .as_deref()
                    .map(str::as_bytes)
                    .unwrap_or(&[])
                    .into(),
                ..Default::default()
            },
        )
    };
    let baked = !is_obj && settings.bake_axis_conversion;
    // A file whose content does not read imports as an empty file of its format would.
    let (mut scene, bytes, read_error, read_warning) = match load(bytes, baked, reads_fbx_smoothing)
    {
        Ok(scene) => (scene, bytes, None, None),
        Err(error) => {
            let (read_error, warning) = read_failure(bytes, is_obj, &error)?;
            let empty = if is_obj { EMPTY_OBJ } else { EMPTY_FBX };
            let scene = load(empty, baked, reads_fbx_smoothing)
                .map_err(|e| anyhow!("{}", e.description))?;
            (scene, empty, read_error, warning)
        }
    };
    let static_geometry = scene.anim_stacks.is_empty()
        && scene.skin_deformers.is_empty()
        && scene.blend_deformers.is_empty()
        && scene.cache_deformers.is_empty();
    anyhow::ensure!(
        !baked || scene.cache_deformers.is_empty(),
        "{}: FBX Bake Axis Conversion for vertex cache deformers is not yet supported",
        source.display()
    );
    let conversion = if !is_obj && (baked || static_geometry) {
        // A file without axis metadata (FBX 6 without `GlobalSettings`) has the FBX default
        // system, Y up and right-handed (tests/projects/modelimport `smoothing.py` GroupsLegacy).
        let file_axes = if ufbx::coordinate_axes_valid(scene.settings.axes) {
            scene.settings.axes
        } else {
            ufbx::CoordinateAxes::right_handed_y_up()
        };
        let axes = axes::StaticAxes::new(file_axes, baked)?;
        (baked || axes.reverses_handedness()).then_some(axes)
    } else {
        None
    };
    // ufbx's decomposition of an improper axis conversion introduces negative node
    // scales. Static Unity imports retain positive source scales and use a different
    // top-level rotation. Read the original local transforms for that measured path.
    if conversion.is_some() && !baked {
        scene = load(bytes, true, reads_fbx_smoothing).map_err(|e| anyhow!("{}", e.description))?;
    }

    let file_unit = if is_obj || scene.settings.unit_meters <= 0.0 {
        1.0
    } else {
        scene.settings.unit_meters as f32
    };
    let scale = settings.global_scale
        * if settings.use_file_scale {
            file_unit
        } else {
            1.0
        };

    let mut warnings: Vec<String> = group_warning.into_iter().chain(read_warning).collect();
    let calc_shape_normals = settings.import_blend_shapes
        && settings.blend_shape_normals == NormalMode::Calculate
        && !scene.blend_deformers.is_empty();
    let fbx_smoothing = if reads_fbx_smoothing
        && (settings.normals == NormalMode::Calculate
            || calc_shape_normals
            || scene.meshes.iter().any(|m| !m.vertex_normal.exists))
    {
        fbx_smoothing::per_mesh(
            bytes,
            &scene,
            settings.normals == NormalMode::Import,
            calc_shape_normals,
            &mut warnings,
        )?
    } else {
        Vec::new()
    };
    let obj_meshes = if is_obj {
        obj_smoothing::meshes(bytes, &scene, &mut warnings)
    } else {
        Vec::new()
    };
    let table = FileIdTable::read(imp);
    let mut ids = FileIdAllocator::new(&table);
    let mut builder = Builder {
        settings: &settings,
        scale,
        reverse_winding: baked && conversion.as_ref().is_some_and(|c| c.reverses_handedness()),
        baked_axes: baked.then_some(conversion).flatten(),
        obj: scene.metadata.file_format == ufbx::FileFormat::Obj,
        name: asset_name(source),
        legacy: table.legacy,
        model: ImportedModel {
            name: asset_name(source),
            nodes: Vec::new(),
            file_order: Vec::new(),
            meshes: Vec::new(),
            materials: Vec::new(),
            clips: Vec::new(),
            animator: None,
            avatar: None,
            human_description: None,
            lod_group: None,
            scale,
            settings: settings.clone(),
            warnings,
            user_properties: Vec::new(),
            animated_user_properties: Vec::new(),
            takes: Vec::new(),
            root_node_name: None,
            file_id_table: table.clone(),
            read_error,
        },
        unique_names: HashMap::new(),
        node_index: HashMap::new(),
        sources: Vec::new(),
        pivots: Vec::new(),
        offsets: HashMap::new(),
        rest_pose: (settings.import_animation && settings.animation_type != 0)
            .then(|| scene.anim_stacks.first())
            .flatten()
            .map(|stack| (stack.as_ref(), take_span(&scene, stack).0)),
        material_index: HashMap::new(),
        obj_diffuse: is_obj
            .then(|| {
                scene
                    .materials
                    .iter()
                    .find_map(|m| m.fbx.diffuse_color.texture.as_deref())
            })
            .flatten(),
        obj_meshes,
        fbx_smoothing,
        mtl,
        obj_defaults: Vec::new(),
    };

    // The root: the single top-level node unless it is a bone, `preserveHierarchy` is set, or
    // Humanoid `humanDescription.hasExtraRoot` requests keeping the extra root wrapper.
    let keep_extra_root = settings.animation_type == 3
        && settings.has_extra_root
        && (!settings.add_humanoid_extra_root_only_when_using_avatar || settings.avatar_setup != 0);
    let root_node: &ufbx::Node = &scene.root_node;
    let root: &ufbx::Node = if !settings.preserve_hierarchy
        && !keep_extra_root
        && !is_obj
        && root_node.children.len() == 1
        && !default_attribute_is_bone(&root_node.children[0])
    {
        &root_node.children[0]
    } else {
        root_node
    };
    builder.assign_unique_names(root_node);
    builder.add_node(root, None, &mut ids);
    if !std::ptr::eq(root, root_node) {
        builder.model.root_node_name = Some(root.element.name.to_string());
    }
    // User properties in the file's order, which the DOM keeps (ufbx's are by name): the file
    // is read again with its DOM only when a node has some.
    let has_user_properties = builder.sources.iter().any(|n| {
        n.element
            .props
            .props
            .iter()
            .any(|p| (p.flags & ufbx::PropFlags::USER_DEFINED).any())
    });
    let mut prop_order_map: HashMap<u32, Vec<String>> = HashMap::new();
    if has_user_properties {
        let with_dom;
        let dom_scene = if reads_fbx_smoothing || is_obj {
            &scene
        } else {
            with_dom = load(bytes, false, true).map_err(|e| anyhow!("{}", e.description))?;
            &with_dom
        };
        prop_order_map = property_order(dom_scene);
        builder.model.user_properties = builder
            .sources
            .iter()
            .enumerate()
            .filter_map(|(index, node)| {
                let names = prop_order_map
                    .get(&node.element.element_id)
                    .map(Vec::as_slice);
                let properties = node_user_properties(node, names);
                (!properties.is_empty()).then_some((index as u32, properties))
            })
            .collect();
    }
    builder.model.file_order = builder.file_order(root);
    let unit_scale_factor = if is_obj || scene.settings.unit_meters <= 0.0 {
        1.0
    } else {
        (scene.settings.unit_meters * 100.0) as f32
    };
    builder.add_cameras_and_lights(&mut ids, unit_scale_factor);
    builder.add_renderers(&mut ids)?;
    if let Some(conversion) = conversion {
        for (node, source) in builder.model.nodes.iter_mut().zip(&builder.sources) {
            if baked {
                conversion.baked_node(node);
            } else if source.node_depth == 1 {
                conversion.unbaked_node(node);
            }
        }
        if baked {
            for mesh in &mut builder.model.meshes {
                conversion.mesh(mesh);
            }
        }
    }
    if !is_obj && (static_geometry || baked) {
        for node in &mut builder.model.nodes {
            axes::normalize_rotation(node);
        }
    }
    // Every node's final rotation, after any axis conversion, takes the importer's sign.
    for node in &mut builder.model.nodes {
        node.rotation = importer_sign(node.rotation);
    }
    builder.assign_material_ids(imp, &mut ids);

    // Source descriptions are consumed only after None/remap handling. A deferred MTL
    // feature must not reject geometry whose materials use authored replacements.
    if is_obj
        && settings.material_import != MaterialImportMode::None
        && builder.model.materials.iter().any(|material| {
            material.description.texture("DiffuseColor").is_some()
                && material
                    .remap
                    .as_ref()
                    .is_none_or(|reference| reference.is_null())
        })
    {
        let mut diffuse_paths = std::collections::HashSet::new();
        for material in scene.materials.iter() {
            if let Some(texture) = material.fbx.diffuse_color.texture.as_ref() {
                diffuse_paths.insert(texture.relative_filename.as_ref());
            }
        }
        anyhow::ensure!(
            diffuse_paths.len() <= 1,
            "{}: OBJ libraries with multiple diffuse texture maps are not yet supported",
            source.display()
        );
    }

    let animated_user_properties = if settings.import_animation
        && settings.animation_type != 0
        && settings.import_animated_custom_properties
    {
        descriptions::extract_animated_user_properties(
            &scene,
            &builder.sources,
            &builder.model.file_order,
            &prop_order_map,
        )
    } else {
        Vec::new()
    };
    let (clips, clip_warnings) = if settings.import_animation && settings.animation_type != 0 {
        builder.clips(&scene, imp, &mut ids, &animated_user_properties)
    } else {
        (Vec::new(), Vec::new())
    };
    let animator = match settings.animation_type {
        1 => Some(
            builder
                .hierarchy_id(
                    &mut ids,
                    ANIMATION,
                    "Animation",
                    ROOT_NODE_NAME,
                    STABLE_ROOT_PATH,
                )
                .into(),
        ),
        // Only models creating their own avatar (`avatarSetup == 1`, `CreateFromThisModel`) get an
        // Animator on the root; `NoAvatar` (0) and `CopyFromOther` (2) omit it (matches the
        // Unity 6000.0.71f1 Editor).
        2 | 3 if settings.avatar_setup == 1 => Some(
            builder
                .hierarchy_id(
                    &mut ids,
                    class::ANIMATOR,
                    "Animator",
                    ROOT_NODE_NAME,
                    STABLE_ROOT_PATH,
                )
                .into(),
        ),
        _ => None,
    };
    builder.lod_group(&mut ids);
    let mut paths: HashMap<String, Vec<u32>> = HashMap::new();
    for i in 0..builder.model.nodes.len() as u32 {
        paths.entry(builder.path_of(i)).or_default().push(i);
    }
    let mut model = builder.model;
    model.clips = clips;
    model.takes = descriptions::extract_takes(&scene);
    model.animated_user_properties = animated_user_properties;
    skinned_bounds::set_skinned_local_bounds(&mut model, &paths);
    // Legacy clips under Keyframe Reduction and Compression play their rotation curves as
    // stored packed, and under the value other rig types call Optimal too. The skinned bounds
    // above come from the curves before packing (measured: tests/projects/modelaxis Reduced,
    // where Packed and LegacyOptimal have the bounds of Default).
    if settings.animation_type == 1
        && int(imp, "animations.animationCompression")
            .is_some_and(|c| c >= ANIMATION_COMPRESSION_REDUCTION_AND_COMPRESSION)
    {
        for node in model.clips.iter_mut().flat_map(|clip| &mut clip.curves) {
            (node.rotations, node.rotation_slopes) =
                rotation_packing::stored(&node.rotations, &node.rotation_slopes);
        }
    }
    model.warnings.extend(clip_warnings);
    model.animator = animator;
    if matches!(settings.animation_type, 2 | 3) && settings.avatar_setup == 1 {
        model.avatar = Some(ids.id(class::AVATAR, ROOT_NODE_NAME, None).into());
    }
    if settings.animation_type == 3
        && (model.avatar.is_some()
            || (settings.avatar_setup == 2
                && !model.clips.is_empty()
                && imp
                    .get("humanDescription")
                    .is_some_and(has_human_bone_mapping)))
    {
        let mut hd = imp.get("humanDescription").cloned().unwrap_or(Value::Null);
        normalize_human_description_scale(&mut hd, settings.global_scale);
        model.human_description = Some(hd);
    }
    if scene
        .materials
        .iter()
        .any(|m| m.element.props.num_animated > 0)
    {
        model
            .warnings
            .push("material animation is not imported (the clips do not animate materials)".into());
    }
    if settings.import_cameras
        && scene
            .cameras
            .iter()
            .any(|c| c.element.props.num_animated > 0)
    {
        model.warnings.push(
            "camera property animation is not imported (the clips do not animate camera properties)"
                .into(),
        );
    }
    if settings.import_lights
        && scene
            .lights
            .iter()
            .any(|l| l.element.props.num_animated > 0)
    {
        model.warnings.push(
            "light property animation is not imported (the clips do not animate light properties)"
                .into(),
        );
    }
    Ok(model)
}

/// Returns whether a `humanDescription` YAML value defines at least one human bone mapping.
fn has_human_bone_mapping(hd: &Value) -> bool {
    hd.get("human")
        .and_then(Value::as_seq)
        .is_some_and(|bones| !bones.is_empty())
}

/// Rescales `humanDescription.skeleton[*].position` when `humanDescription.globalScale` disagrees
/// with `meshes.globalScale` on `.meta` load, matching the Unity 6000.0.71f1 `ModelImporter`
/// consistency check (before import, file scale defaults to 1.0, so a mismatched
/// `humanDescription.globalScale` is normalized to `meshes.globalScale`).
fn normalize_human_description_scale(hd: &mut Value, meshes_global_scale: f32) {
    const MIN_SCALE_CLAMP: f32 = -1e10;
    const MAX_SCALE_CLAMP: f32 = 1e10;
    const ZERO_SCALE_FALLBACK: f32 = 1e-4;
    const SCALE_EPSILON: f32 = 1e-6;

    let Value::Map(map) = hd else {
        return;
    };
    let mut target_scale = if meshes_global_scale.is_finite() {
        meshes_global_scale.clamp(MIN_SCALE_CLAMP, MAX_SCALE_CLAMP)
    } else {
        ZERO_SCALE_FALLBACK
    };
    if target_scale == 0.0 {
        target_scale = ZERO_SCALE_FALLBACK;
    }
    let current_scale = map
        .get("globalScale")
        .and_then(Value::as_f64)
        .map(|v| v as f32)
        .unwrap_or(1.0);
    if !current_scale.is_finite() {
        return;
    }
    if current_scale == 0.0 {
        map.insert("globalScale", Value::Scalar(target_scale.to_string()));
        return;
    }
    if (current_scale - target_scale).abs() <= SCALE_EPSILON {
        return;
    }
    let factor = target_scale / current_scale;
    if !factor.is_finite() {
        return;
    }
    if let Some((_, Value::Seq(skeleton))) = map.0.iter_mut().find(|(k, _)| k == "skeleton") {
        for bone in skeleton.iter_mut() {
            let Value::Map(bone_map) = bone else {
                continue;
            };
            let Some((_, Value::Map(pos_map))) =
                bone_map.0.iter_mut().find(|(k, _)| k == "position")
            else {
                continue;
            };
            for axis in ["x", "y", "z"] {
                if let Some((_, val)) = pos_map.0.iter_mut().find(|(k, _)| k == axis) {
                    if let Some(coord) = val.as_f64() {
                        *val = Value::Scalar(((coord as f32) * factor).to_string());
                    }
                }
            }
        }
    }
    map.insert("globalScale", Value::Scalar(target_scale.to_string()));
}

/// The signature a binary FBX file starts with.
const FBX_BINARY_SIGNATURE: &[u8] = b"Kaydara FBX Binary  \0";

/// What a model file whose content does not read is imported as: an FBX or an OBJ with nothing in
/// it, so that the root keeps what the importer's settings give it (an Animator and an Avatar, or a
/// Legacy Animation).
const EMPTY_FBX: &[u8] = b"; FBX 7.4.0 project file\nFBXHeaderExtension:  {\n\tFBXHeaderVersion: 1003\n\tFBXVersion: 7400\n}\n";
const EMPTY_OBJ: &[u8] = b"# empty\n";

/// Why the loader rejected a model file's content with `error`, and what Unbound says of it. The
/// Editor imports such a file as an empty root with what its settings add, and tells the file's
/// kind by its content (matches the Unity 6000.0.71f1 Editor, tests/projects/brokenmodel): a
/// binary FBX that does not read is corrupted (cut after its header or mid-file); an `.fbx` that
/// is no FBX at all is one no reader recognises (no bytes, a line of text, zero bytes, a Git LFS
/// pointer, an HTML page); an ASCII FBX cut short reads without an error up to the cut, keeping
/// the nodes connected to the root by then (cut in its header, inside a number, at a line end,
/// in its connections), of which Unbound imports nothing when the loader rejects it (said); a
/// whole ASCII FBX the loader rejects imports as an empty root with Unbound's error
/// ([`ModelReadError::Unread`]); an OBJ reads as an empty model without an error (no bytes,
/// text). The loader failing for
/// Unbound's own reasons (memory, I/O, its options) and a real FBX version it does not read
/// fail the import.
fn read_failure(
    bytes: &[u8],
    is_obj: bool,
    error: &ufbx::Error,
) -> Result<(Option<ModelReadError>, Option<String>)> {
    use ufbx::ErrorType as E;
    let content = matches!(
        error.type_,
        E::EmptyFile
            | E::UnrecognizedFileFormat
            | E::UnsupportedVersion
            | E::TruncatedFile
            | E::Unknown
            | E::InvalidUtf8
            | E::ZeroVertexSize
            | E::TruncatedVertexStream
            | E::BadNurbs
            | E::BadIndex
            | E::NodeDepthLimit
            | E::DuplicateOverride
    );
    // A version of 0: the file names none, so no reader recognises it; another is a real FBX.
    let named_version = error.type_ == E::UnsupportedVersion && error.info() != "0";
    anyhow::ensure!(
        content && !named_version,
        "{} ({})",
        error.description,
        error.info()
    );
    Ok(if is_obj {
        (None, None)
    } else if bytes.starts_with(FBX_BINARY_SIGNATURE) {
        (Some(ModelReadError::Corrupted), None)
    } else if is_ascii_fbx(bytes) && ascii_fbx_open_blocks(bytes) > 0 {
        (
            None,
            Some(format!(
                "the ASCII FBX is cut short ({}): nothing of it is imported (the Editor imports what is connected to the root before the cut)",
                error.description
            )),
        )
    } else if is_ascii_fbx(bytes) {
        (
            Some(ModelReadError::Unread(error.description.to_string())),
            None,
        )
    } else {
        (Some(ModelReadError::Unreadable), None)
    })
}

/// How many blocks an ASCII FBX leaves open at its end (`{` and `}` outside strings and `;`
/// comments): more than none for a file cut short, none for a whole one.
fn ascii_fbx_open_blocks(bytes: &[u8]) -> i64 {
    let (mut depth, mut in_string, mut in_comment) = (0i64, false, false);
    for &b in bytes {
        match b {
            b'\n' => in_comment = false,
            _ if in_comment => {}
            b'"' => in_string = !in_string,
            _ if in_string => {}
            b';' => in_comment = true,
            b'{' => depth += 1,
            b'}' => depth -= 1,
            _ => {}
        }
    }
    depth
}

/// Whether `bytes` start as an ASCII FBX: after blank lines and `;` comments, the
/// `FBXHeaderExtension` block every ASCII FBX opens with.
fn is_ascii_fbx(bytes: &[u8]) -> bool {
    let bytes = bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(bytes);
    bytes
        .split(|&b| b == b'\n')
        .map(|line| line.trim_ascii())
        .find(|line| !line.is_empty() && !line.starts_with(b";"))
        .is_some_and(|line| line.starts_with(b"FBXHeaderExtension:"))
}

struct Builder<'a> {
    settings: &'a ModelSettings,
    scale: f32,
    /// Triangles are turned (see `build_mesh`) for a baked handedness-reversing conversion.
    reverse_winding: bool,
    /// Active baked axis conversion, applied to animation curves and root motion as well as
    /// imported nodes and meshes.
    baked_axes: Option<axes::StaticAxes>,
    /// The file is OBJ.
    obj: bool,
    name: String,
    legacy: bool,
    model: ImportedModel,
    /// ufbx node element id → unique GameObject name.
    unique_names: HashMap<u32, String>,
    /// ufbx node element id → index in `model.nodes`.
    node_index: HashMap<u32, u32>,
    /// The ufbx node of each of `model.nodes`.
    sources: Vec<&'a ufbx::Node>,
    /// Each of `model.nodes`' placement (see `pivots`).
    pivots: Vec<pivots::Placement>,
    /// ufbx mesh element id → the offset baked into it (its first node's).
    offsets: HashMap<u32, pivots::GeometryOffset>,
    /// ufbx material element id → index in `model.materials`.
    material_index: HashMap<u32, u32>,
    obj_diffuse: Option<&'a ufbx::Texture>,
    /// What an OBJ gives each mesh beyond the loader (`obj_smoothing`: smoothing groups, which
    /// ufbx keeps only as smooth or not, and the default material), by the mesh's typed ID.
    obj_meshes: Vec<obj_smoothing::ObjMesh>,
    /// FBX smoothing masks per face corner (`fbx_smoothing`), indexed by the mesh's typed ID.
    fbx_smoothing: Vec<Option<Vec<u32>>>,
    /// How the release reads MTL statements.
    mtl: &'static MtlRules,
    /// The OBJ default materials made so far, by name.
    obj_defaults: Vec<(String, u32)>,
    /// With animation import, nodes rest in the first take's pose at its start, not in the file's
    /// static transforms, which can hold another frame's pose (measured, tests/projects/modelclips
    /// and tests/projects/humanoid).
    rest_pose: Option<(&'a ufbx::AnimStack, f64)>,
}

/// The ID of a hierarchy object (`key`: `//RootNode` for the root, else the node's name;
/// `path`: its GameObject's stable path, see `Builder::stable_path`): the meta's, else by the
/// meta's layout and `fileIdsGeneration`.
fn hierarchy_id(
    ids: &mut FileIdAllocator,
    legacy: bool,
    generation: i64,
    class_id: i32,
    class_name: &str,
    key: &str,
    path: &str,
) -> (i64, FileIdSource) {
    if legacy {
        return ids.id(class_id, key, None);
    }
    if generation == 1 {
        return ids.hashed(class_id, class_name, key);
    }
    if class_id == class::GAME_OBJECT {
        ids.hashed(class_id, class_name, path)
    } else {
        ids.hashed(class_id, class_name, &format!("{path}/{class_name}"))
    }
}

/// The user properties of a node, in `order` (the names in the file's order) when given, else in
/// ufbx's (by name).
fn node_user_properties(node: &ufbx::Node, order: Option<&[String]>) -> Vec<UserProperty> {
    let mut properties: Vec<UserProperty> = node
        .element
        .props
        .props
        .iter()
        .filter(|p| (p.flags & ufbx::PropFlags::USER_DEFINED).any())
        .filter_map(|p| {
            let v = &p.value_vec4;
            // A colour channel as Unity stores it: rounded to 8 bits.
            let byte = |c: f64| ((c.clamp(0.0, 1.0) * 255.0 + 0.5).floor() / 255.0) as f32;
            let value = match p.type_ {
                ufbx::PropType::Boolean => UserValue::Bool(p.value_int != 0),
                ufbx::PropType::Integer => UserValue::Int(p.value_int as i32),
                ufbx::PropType::Number => UserValue::Float(v.x as f32),
                ufbx::PropType::String => UserValue::String(p.value_str.to_string()),
                ufbx::PropType::Vector
                | ufbx::PropType::Translation
                | ufbx::PropType::Rotation
                | ufbx::PropType::Scaling => {
                    UserValue::Vector([v.x as f32, v.y as f32, v.z as f32, 0.0])
                }
                ufbx::PropType::Color => UserValue::Color([byte(v.x), byte(v.y), byte(v.z), 1.0]),
                ufbx::PropType::ColorWithAlpha => {
                    UserValue::Color([byte(v.x), byte(v.y), byte(v.z), byte(v.w)])
                }
                // A type ufbx does not name (`float`): by the value the file gives.
                ufbx::PropType::Unknown => {
                    let has = |flag: ufbx::PropFlags| (p.flags & flag).any();
                    if has(ufbx::PropFlags::VALUE_STR) {
                        UserValue::String(p.value_str.to_string())
                    } else if has(ufbx::PropFlags::VALUE_VEC3) || has(ufbx::PropFlags::VALUE_VEC4) {
                        UserValue::Vector([v.x as f32, v.y as f32, v.z as f32, 0.0])
                    } else if has(ufbx::PropFlags::VALUE_REAL) {
                        UserValue::Float(v.x as f32)
                    } else if has(ufbx::PropFlags::VALUE_INT) {
                        UserValue::Int(p.value_int as i32)
                    } else {
                        return None;
                    }
                }
                _ => return None,
            };
            Some(UserProperty {
                name: p.name.to_string(),
                value,
            })
        })
        .collect();
    if let Some(order) = order {
        properties.sort_by_key(|p| {
            order
                .iter()
                .position(|n| *n == p.name)
                .unwrap_or(usize::MAX)
        });
    }
    properties
}

/// The names of each node's properties in the file's order, by element id (from the file's
/// DOM: a node's `Properties70` entries).
fn property_order(scene: &ufbx::Scene) -> HashMap<u32, Vec<String>> {
    let mut order = HashMap::new();
    for node in scene.nodes.iter() {
        let Some(dom) = node.element.dom_node.as_ref() else {
            continue;
        };
        let Some(props) = dom
            .children
            .iter()
            .find(|c| c.name.as_ref() == "Properties70")
        else {
            continue;
        };
        let names = props
            .children
            .iter()
            .filter_map(|p| p.values.first().map(|v| v.value_str.to_string()))
            .collect();
        order.insert(node.element.element_id, names);
    }
    order
}

impl<'a> Builder<'a> {
    /// The ID of a hierarchy object (see [`hierarchy_id`]).
    fn hierarchy_id(
        &self,
        ids: &mut FileIdAllocator,
        class_id: i32,
        class_name: &str,
        key: &str,
        path: &str,
    ) -> (i64, FileIdSource) {
        hierarchy_id(
            ids,
            self.legacy,
            self.settings.file_ids_generation,
            class_id,
            class_name,
            key,
            path,
        )
    }

    /// A node's hierarchy path under `fileIdsGeneration: 2`: [`STABLE_ROOT_PATH`], then the
    /// unique names of its ancestors below the root and its own, each after a `/`.
    fn stable_path(&self, index: u32) -> String {
        let below = self.path_of(index);
        if below.is_empty() {
            STABLE_ROOT_PATH.to_string()
        } else {
            format!("{STABLE_ROOT_PATH}/{below}")
        }
    }

    /// The ID of a named asset (mesh, material, clip): Unity's hash of its class and name.
    fn asset_id(
        &self,
        ids: &mut FileIdAllocator,
        class_id: i32,
        class_name: &str,
        name: &str,
    ) -> (i64, FileIdSource) {
        if self.legacy {
            ids.id(class_id, name, None)
        } else {
            ids.hashed(class_id, class_name, name)
        }
    }

    /// Resolves duplicate node names across the imported hierarchy before single-root collapsing
    /// and name sorting (matches the Unity 6000.0.71f1 Editor, tests/projects/modeldupsplit).
    ///
    /// - Strategy `0` (global, default when omitted for importer `serializedVersion <= 21201`):
    ///   repeatedly collects all nodes in depth-first file order, stable-sorts by
    ///   `(name, depth, parent_path)`, and appends ` 1`, ` 2`, ... to consecutive identical names
    ///   (starting from an empty initial previous name, so empty node names become `" 1"`, `" 2"`)
    ///   until no collisions remain.
    /// - Strategy `1` (sibling-only, default): replaces empty node names with `" "` and
    ///   deduplicates each parent's direct children independently; the first occurrence keeps its
    ///   name and later duplicates receive the lowest unused ` 1`, ` 2`, ... suffix in reverse
    ///   sibling order.
    fn assign_unique_names(&mut self, scene_root: &ufbx::Node) {
        if self.settings.node_name_collision_strategy == 0 {
            self.assign_unique_names_global(scene_root);
        } else {
            self.assign_unique_names_local(scene_root);
        }
    }

    fn assign_unique_names_local(&mut self, parent: &ufbx::Node) {
        fn local_base(node: &ufbx::Node) -> &str {
            let raw = node.element.name.as_ref();
            if raw.is_empty() { " " } else { raw }
        }
        if parent.children.len() < 2 {
            for child in parent.children.iter() {
                self.unique_names
                    .insert(child.element.element_id, local_base(child).to_string());
            }
        } else {
            let mut seen: HashSet<String> = HashSet::with_capacity(parent.children.len());
            let mut duplicates: Vec<&ufbx::Node> = Vec::new();
            for child in parent.children.iter() {
                let base = local_base(child).to_string();
                if seen.insert(base.clone()) {
                    self.unique_names.insert(child.element.element_id, base);
                } else {
                    duplicates.push(child.as_ref());
                }
            }
            if !duplicates.is_empty() {
                use std::fmt::Write as _;
                let mut next_suffix: HashMap<&str, usize> = HashMap::new();
                let mut candidate = String::new();
                for child in duplicates.into_iter().rev() {
                    let base = local_base(child);
                    let suffix = next_suffix.entry(base).or_insert(1);
                    loop {
                        candidate.clear();
                        let _ = write!(&mut candidate, "{base} {suffix}");
                        *suffix += 1;
                        if !seen.contains(candidate.as_str()) {
                            let chosen = candidate.clone();
                            seen.insert(chosen.clone());
                            self.unique_names.insert(child.element.element_id, chosen);
                            break;
                        }
                    }
                }
            }
        }
        for child in parent.children.iter() {
            self.assign_unique_names_local(child.as_ref());
        }
    }

    fn assign_unique_names_global(&mut self, scene_root: &ufbx::Node) {
        struct Entry {
            element_id: u32,
            parent: Option<usize>,
            depth: u32,
            name: String,
        }
        fn collect(
            children: &[ufbx::Ref<ufbx::Node>],
            parent: Option<usize>,
            depth: u32,
            out: &mut Vec<Entry>,
        ) {
            for child in children.iter() {
                let idx = out.len();
                out.push(Entry {
                    element_id: child.element.element_id,
                    parent,
                    depth,
                    name: child.element.name.to_string(),
                });
                collect(&child.children, Some(idx), depth + 1, out);
            }
        }
        let mut entries = Vec::new();
        collect(&scene_root.children, None, 0, &mut entries);
        if entries.is_empty() {
            return;
        }
        let mut parent_paths: Vec<String> = vec![String::new(); entries.len()];
        let mut order: Vec<usize> = Vec::with_capacity(entries.len());
        loop {
            for i in 0..entries.len() {
                if let Some(p) = entries[i].parent {
                    let (before, rest) = parent_paths.split_at_mut(i);
                    let path = &mut rest[0];
                    path.clear();
                    path.push_str(&before[p]);
                    path.push('/');
                    path.push_str(&entries[p].name);
                } else {
                    parent_paths[i].clear();
                }
            }
            order.clear();
            order.extend(0..entries.len());
            order.sort_by(|&a, &b| {
                entries[a]
                    .name
                    .as_bytes()
                    .cmp(entries[b].name.as_bytes())
                    .then_with(|| entries[a].depth.cmp(&entries[b].depth))
                    .then_with(|| parent_paths[a].as_bytes().cmp(parent_paths[b].as_bytes()))
            });
            let mut had_collision = false;
            let mut prev_name = String::new();
            let mut counter = 0usize;
            for &idx in &order {
                let collides = entries[idx].name == prev_name;
                prev_name.clear();
                prev_name.push_str(&entries[idx].name);
                if collides {
                    counter += 1;
                    use std::fmt::Write as _;
                    let _ = write!(&mut entries[idx].name, " {counter}");
                    had_collision = true;
                } else {
                    counter = 0;
                }
            }
            if !had_collision {
                break;
            }
        }
        for entry in entries {
            self.unique_names.insert(entry.element_id, entry.name);
        }
    }

    fn add_node(&mut self, node: &'a ufbx::Node, parent: Option<u32>, ids: &mut FileIdAllocator) {
        let is_root = parent.is_none();
        let (name, key) = if is_root {
            (self.name.clone(), ROOT_NODE_NAME.to_string())
        } else {
            let name = self.unique_names[&node.element.element_id].clone();
            (name.clone(), name)
        };
        let path = match parent {
            None => STABLE_ROOT_PATH.to_string(),
            Some(p) => format!("{}/{name}", self.stable_path(p)),
        };
        let game_object = self.hierarchy_id(ids, class::GAME_OBJECT, "GameObject", &key, &path);
        let transform = self.hierarchy_id(ids, class::TRANSFORM, "Transform", &key, &path);
        let evaluated;
        let t = match self.rest_pose {
            Some((stack, time)) => {
                evaluated = ufbx::evaluate_transform(&stack.anim, node, time);
                &evaluated
            }
            None => &node.local_transform,
        };
        let index = self.model.nodes.len() as u32;
        self.node_index.insert(node.element.element_id, index);
        self.sources.push(node);
        // Rig type None imports no skinning, so a skinned mesh's node is placed like any other
        // (measured: tests/projects/modelaxis Rigged NoneMeshRp).
        let placement = pivots::Placement::of(node, self.settings.animation_type != 0);
        self.pivots.push(placement);
        let parent_offset = parent.map_or(pivots::ZERO, |p| self.pivots[p as usize].offset());
        let mut scale = [t.scale.x as f32, t.scale.y as f32, t.scale.z as f32];
        let mut rotation = unity_rotation(t.rotation);
        // When FBX pivot or rotation-order conversion runs on a node (including axis-permuting
        // Bake Axis Conversion that changes XYZ to a non-XYZ Euler order before pivot reset):
        // - If the node has no keyed TRS curves in the rest-pose stack, near-zero rest scale
        //   components within 1e-6 of zero are replaced with 1.0 (matches Unity 6000.0.71f1,
        //   tests/projects/modelbakeaxis ZupRh_ZeroBone_Baked / ZupRh_ZeroBoneNoPivot_Baked).
        // - If the node has keyed TRS curves in the rest-pose stack, conversion resamples from
        //   the unclamped curves/defaults, so an all-zero scale stays zero and collapses the
        //   decomposed rotation to identity (ZupRh_ZeroBoneAnim_Unbaked / ZupRh_ZeroBoneAnim_Baked).
        if !self.obj && self.node_converts_pivots(node) {
            let has_keys = self
                .rest_pose
                .is_some_and(|(stack, _)| stack_has_trs_keys(stack, node));
            apply_pivot_zero_scale(has_keys, t.scale, &mut rotation, &mut scale);
        }
        self.model.nodes.push(ModelNode {
            name,
            parent,
            children: Vec::new(),
            position: self.position(placement.position(t, parent_offset)),
            rotation,
            scale,
            game_object: game_object.into(),
            transform: transform.into(),
            renderer: None,
            camera: None,
            light: None,
        });
        if let Some(parent) = parent {
            self.model.nodes[parent as usize].children.push(index);
        }
        let mut children: Vec<&'a ufbx::Node> = node.children.iter().map(|c| c.as_ref()).collect();
        if self.settings.sort_hierarchy_by_name {
            let names = &self.unique_names;
            EditorSort::LibStdCxx.sort_by(&mut children, |a, b| {
                hierarchy_name_order(&names[&a.element.element_id], &names[&b.element.element_id])
                    .is_lt()
            });
        }
        for child in children {
            self.add_node(child, Some(index), ids);
        }
    }

    /// Attaches imported `Camera` and `Light` components (and their descriptions) to nodes whose
    /// source FBX node carries a camera or light attribute, when the corresponding importer
    /// setting is enabled.
    fn add_cameras_and_lights(&mut self, ids: &mut FileIdAllocator, unit_scale_factor: f32) {
        for index in 0..self.sources.len() {
            let source = self.sources[index];
            let node = &self.model.nodes[index];
            let is_root = node.parent.is_none();
            let key = if is_root {
                ROOT_NODE_NAME.to_string()
            } else {
                node.name.clone()
            };
            let path = self.stable_path(index as u32);
            let camera = if self.settings.import_cameras {
                source.camera.as_deref().map(|cam| {
                    let fid = self.hierarchy_id(ids, class::CAMERA, "Camera", &key, &path);
                    descriptions::extract_camera(
                        cam,
                        self.scale,
                        unit_scale_factor,
                        self.settings.import_physical_cameras,
                        fid.into(),
                    )
                })
            } else {
                None
            };
            let light = if self.settings.import_lights {
                source.light.as_deref().map(|light| {
                    let fid = self.hierarchy_id(ids, class::LIGHT, "Light", &key, &path);
                    descriptions::extract_light(light, self.scale, fid.into())
                })
            } else {
                None
            };
            let node = &mut self.model.nodes[index];
            node.camera = camera;
            node.light = light;
        }
    }

    /// The imported nodes depth first in the file's child order.
    fn file_order(&self, root: &ufbx::Node) -> Vec<u32> {
        let mut order = Vec::with_capacity(self.model.nodes.len());
        let mut stack = vec![root];
        while let Some(node) = stack.pop() {
            let Some(&index) = self.node_index.get(&node.element.element_id) else {
                continue;
            };
            order.push(index);
            stack.extend(node.children.iter().rev().map(|c| c.as_ref()));
        }
        order
    }

    /// The path a clip binds a node by: the names below the root, joined by `/`.
    fn path_of(&self, index: u32) -> String {
        let mut names = Vec::new();
        let mut at = Some(index);
        while let Some(i) = at {
            let node = &self.model.nodes[i as usize];
            if node.parent.is_none() {
                break;
            }
            names.push(node.name.as_str());
            at = node.parent;
        }
        names.reverse();
        names.join("/")
    }

    /// The clips: those the meta's `clipAnimations` define (ranges of takes), or one per take;
    /// then the Editor's hidden `__preview__<take>` clip of every take.
    /// The model's clips, and warnings about content they do not reproduce.
    fn clips(
        &self,
        scene: &ufbx::Scene,
        imp: &Value,
        ids: &mut FileIdAllocator,
        animated_user_properties: &[AnimatedUserProperty],
    ) -> (Vec<ModelClip>, Vec<String>) {
        let fps = if scene.settings.frames_per_second > 0.0 {
            scene.settings.frames_per_second
        } else {
            30.0
        };
        let takes: Vec<Take> = scene
            .anim_stacks
            .iter()
            .filter_map(|s| Take::new(scene, s))
            .collect();
        let mut ranges = clip_ranges(imp);
        // Without clips in the meta, each take makes one of its default clip range (`begin..default_end`,
        // matching Unity 6000.0.71f1 where a take whose LocalStart == LocalStop yields a 0-frame default clip).
        let take_clips = ranges.is_empty();
        if take_clips {
            for take in &takes {
                let name = take.stack.element.name.to_string();
                ranges.push(ClipRange::take(
                    &name,
                    take.begin * fps,
                    take.default_end * fps,
                ));
            }
        }
        // IDs the meta gives clips (`internalID`) are taken first, so a hashed ID never collides.
        for range in &ranges {
            if let Some(id) = range.internal_id {
                ids.reserve(id);
            }
        }
        let previews: Vec<(String, i64)> = takes
            .iter()
            .map(|Take { stack, .. }| {
                let name = format!("__preview__{}", stack.element.name);
                let (id, _) = self.asset_id(ids, class::ANIMATION_CLIP, "AnimationClip", &name);
                (stack.element.name.to_string(), id)
            })
            .collect();
        // Blend channel element → the renderers' paths and the shape's name it drives.
        let mut shape_channels: HashMap<u32, Vec<(String, String)>> = HashMap::new();
        for (index, node) in self.sources.iter().enumerate() {
            let Some(mesh) = node.mesh.as_ref() else {
                continue;
            };
            for channel in self.blend_channels(mesh) {
                shape_channels
                    .entry(channel.element.element_id)
                    .or_default()
                    .push((self.path_of(index as u32), channel.element.name.to_string()));
            }
        }
        // Compression Off keeps a key on every frame from the clip's first one, with smooth
        // tangents; the reducing modes reduce those keys (measured: tests/projects/modelclips,
        // modelaxis Reduced).
        let every_frame = animation_compression_off(imp);
        // Humanoid clips become muscle curves converted from these transform curves; the
        // Editor reduces the muscle curves, not the transforms, so they keep every frame here
        // and the conversion reduces its curves (`ModelClip::human_key_reduction`).
        let human = self.settings.animation_type == 3;
        let reduction = (!every_frame && !human).then(|| Reduction::read(imp, fps));
        let human_key_reduction =
            (!every_frame && human).then(|| Reduction::read(imp, fps).position);
        // The root node of a generic avatar (`motionNodeName`): its motion relative to the model's
        // root becomes the clips' MotionT/MotionQ curves on the Animator, which root motion uses
        // (measured, tests/projects/modelroot). Without an avatar there is none. Humanoid clips
        // move the root through their body curves; a root node there is not supported.
        let motion_node = motion_node_name(imp)
            .filter(|name| !name.is_empty() && self.settings.avatar_setup != 0)
            .filter(|name| {
                let generic = self.settings.animation_type == 2;
                if !generic && self.settings.animation_type == 3 {
                    tracing::warn!("{}: the root node '{name}' of a Humanoid model is ignored (not supported)", self.name);
                }
                generic
            })
            .and_then(|name| {
                let found = (1..self.model.nodes.len() as u32)
                    .find(|&i| self.path_of(i) == name)
                    .or_else(|| (1..self.model.nodes.len() as u32).find(|&i| self.model.nodes[i as usize].name == name));
                if found.is_none() {
                    tracing::warn!("{}: the root node '{name}' is not in the model; its clips have no motion curves", self.name);
                }
                found
            });
        let mut clips = Vec::new();
        let mut warnings = Vec::new();
        // Per take and node, the signs of its rotations along the take.
        let mut take_signs: HashMap<(u32, u32), TakeSigns> = HashMap::new();
        // Per take, cached whole-take transform curves and per-node animated channel bitmasks
        // shared by partial-take humanoid clips cut from the same take.
        let mut whole_take_human: HashMap<u32, (Vec<NodeCurves>, Vec<(String, u8)>)> =
            HashMap::new();
        let preview_ranges = takes.iter().map(|take| {
            let name = take.stack.element.name.to_string();
            let mut range = ClipRange::take(&name, take.begin * fps, take.end * fps);
            range.name = format!("__preview__{name}");
            range.preview = true;
            range
        });
        for range in ranges.into_iter().chain(preview_ranges.collect::<Vec<_>>()) {
            let take = takes
                .iter()
                .find(|t| t.stack.element.name.to_string() == range.take)
                .or_else(|| takes.first());
            let Some(&Take {
                stack,
                begin: time_begin,
                end: time_end,
                empty,
                ..
            }) = take
            else {
                continue;
            };
            // A clip whose range has no frames (its last frame is its first — whether from
            // `clipAnimations` or from a take whose LocalStart == LocalStop) imports as an empty
            // clip, whatever the rig, with the Editor's warning (matches Unity 6000.0.71f1,
            // tests/projects/modelclips HumanSingle, GenericSingle, LegacySingle: no curves,
            // length 1; its events, parameter curves and root node motion curves are unmeasured).
            // A range ending before it starts is unmeasured and taken the same way.
            let no_frames = !range.preview && !(take_clips && empty) && range.last <= range.first;
            if no_frames && range.last == range.first {
                warnings.push(format!(
                    "Model '{}' contains animation clip '{}' which has length of 0 frames (start={}, end={}). It will result in empty animation.",
                    self.name, range.name, range.first as f32, range.last as f32
                ));
            } else if no_frames {
                warnings.push(format!(
                    "clip '{}' ends before it starts (first frame {}, last frame {}): imported as an empty clip (not measured)",
                    range.name, range.first, range.last
                ));
            }
            let empty = empty || no_frames;
            let opts = ufbx::BakeOpts {
                resample_rate: fps,
                minimum_sample_rate: fps,
                key_reduction_enabled: true,
                ..Default::default()
            };
            let Ok(baked) = ufbx::bake_anim(scene, &stack.anim, opts) else {
                continue;
            };
            // A range past the take's end ends with the take (its last key inside the span).
            let start = range.first / fps;
            let end = (range.last.max(range.first) / fps).min(time_end.max(start));
            let clip_start_f32 = (range.first as f32) / (fps as f32);
            let clip_end_f32 = (range.last as f32) / (fps as f32);
            let is_partial_human = human
                && !range.preview
                && !empty
                && ((clip_start_f32 - time_begin as f32).abs() > 1e-4
                    || (clip_end_f32 - time_end as f32).abs() > 1e-4);
            // Humanoid clips are converted to muscle curves from the take's transform curves (the
            // full take is converted and then sliced to `[clip_start_f32, clip_end_f32]` when the
            // clip covers only part of its take), with masked body parts dropped and extra
            // transform curves kept according to the clip's mask.
            if self.settings.animation_type == 3 && !range.preview && !empty {
                // The body parts are the meta's `bodyMask`, whatever the mask type (see
                // ModelClip::human_parts_off); an asset mask's transform list is read where the
                // model's documents are made, which warns when it turns transforms off.
                if matches!(&range.mask, ClipMask::Paths(paths) if paths.is_empty()) {
                    warnings.push(format!(
                        "humanoid clip '{}' has a mask made from the model without transforms: the transform curves it keeps are not measured (every animated transform keeps its curves)",
                        range.name
                    ));
                }
            }
            let mut human_transforms = human.then(Vec::new);
            let mut human_transform_channels = Vec::new();
            let mut curves = Vec::new();
            if is_partial_human {
                let (take_curves, take_channels) = whole_take_human
                    .entry(stack.element.element_id)
                    .or_insert_with(|| {
                        let mut take_curves = Vec::new();
                        let mut take_channels = Vec::new();
                        for node in baked.nodes.iter() {
                            let Some(&index) = self.node_index.get(&node.element_id) else {
                                continue;
                            };
                            let path = self.path_of(index);
                            let source = self.sources[index as usize];
                            let pivoted = self.pivoted(index);
                            let animated = animated_channels(
                                stack,
                                source,
                                time_begin,
                                time_end,
                                self.settings.remove_constant_scale_curves && !pivoted,
                            );
                            let extra = if pivoted && animated != [false; 3] {
                                [true; 3]
                            } else {
                                animated
                            };
                            if extra != [false; 3] {
                                let mask = (extra[0] as u8)
                                    | ((extra[1] as u8) << 1)
                                    | ((extra[2] as u8) << 2);
                                take_channels.push((path.clone(), mask));
                            }
                            let fallback = SingleLayerRestFallback::new(stack, source, pivoted);
                            let converts_pivots = !self.obj && self.node_converts_pivots(source);
                            let stack_keyed = converts_pivots && stack_has_trs_keys(stack, source);
                            let times = frame_times(time_begin, time_end, fps);
                            let mut positions = Vec::with_capacity(times.len());
                            let mut rotations = Vec::with_capacity(times.len());
                            let mut scales = Vec::with_capacity(times.len());
                            for time in times {
                                let mut t = ufbx::evaluate_transform(&stack.anim, source, time);
                                fallback.apply(source, time, &mut t);
                                let mut raw_rotation = unity_rotation(t.rotation);
                                let mut raw_scale =
                                    [t.scale.x as f32, t.scale.y as f32, t.scale.z as f32];
                                if converts_pivots {
                                    apply_pivot_zero_scale(
                                        stack_keyed,
                                        t.scale,
                                        &mut raw_rotation,
                                        &mut raw_scale,
                                    );
                                }
                                let frame_time = take_key_time(time, fps);
                                let position_time = if time == time_end {
                                    time_end as f32
                                } else {
                                    frame_time
                                };
                                positions.push(Key {
                                    time: position_time,
                                    value: self
                                        .baked_position(self.position(self.placed(index, &t))),
                                });
                                rotations.push(Key {
                                    time: frame_time,
                                    value: self.baked_rotation(raw_rotation),
                                });
                                scales.push(Key {
                                    time: frame_time,
                                    value: self.baked_scale(raw_scale),
                                });
                            }
                            if let Some(first) = rotations.first().map(|key| key.value) {
                                let signed = take_signs
                                    .entry((stack.element.element_id, index))
                                    .or_default()
                                    .at(
                                        &stack.anim,
                                        source,
                                        time_begin,
                                        time_begin,
                                        fps,
                                        self.baked_axes,
                                        stack_keyed,
                                    );
                                if dot(first, signed) < 0.0 {
                                    for key in &mut rotations {
                                        key.value = key.value.map(|v| -v);
                                    }
                                }
                            }
                            let mut node_curves =
                                NodeCurves::new(path, positions, rotations, scales);
                            node_curves.shift(time_begin as f32);
                            take_curves.push(node_curves);
                        }
                        take_curves.sort_by(|a, b| a.path.cmp(&b.path));
                        (take_curves, take_channels)
                    });
                curves = take_curves.clone();
                if let Some(kept) = &mut human_transforms {
                    for (path, mask) in take_channels.iter() {
                        if range.mask != ClipMask::None && range.mask.keeps(path) {
                            kept.push(path.clone());
                            human_transform_channels.push((path.clone(), *mask));
                        }
                    }
                }
            } else {
                for node in baked.nodes.iter().filter(|_| !empty) {
                    let Some(&index) = self.node_index.get(&node.element_id) else {
                        continue;
                    };
                    let path = self.path_of(index);
                    // A Humanoid clip's mask does not take a node out of the conversion: it says
                    // which other transforms keep their curves.
                    if !human && !range.mask.keeps(&path) {
                        continue;
                    }
                    // Every animated translation, rotation and scale gets its curves, constant ones
                    // too (measured with every animation compression, unless `removeConstantScaleCurves`
                    // drops a constant rest-scale curve); a node whose take has no keyed curves
                    // overlapping the take span (including empty or 0-key AnimationCurveNodes) gets
                    // none (tests/projects/modeltoproot, modelaxis Reduced, modelanimempty). Pivoted
                    // nodes with at least one animated channel keep all three channels because their
                    // position follows rotation and scale. Humanoid clips keep all three channels in
                    // `curves` for muscle conversion and record per-path animated channel masks in
                    // `human_transform_channels` so non-humanoid extra bones keep only animated ones.
                    let source = self.sources[index as usize];
                    let pivoted = self.pivoted(index);
                    let animated = animated_channels(
                        stack,
                        source,
                        time_begin,
                        time_end,
                        self.settings.remove_constant_scale_curves && !pivoted,
                    );
                    let channels = if human || (pivoted && animated != [false; 3]) {
                        [true; 3]
                    } else {
                        animated
                    };
                    if channels == [false; 3] {
                        continue;
                    }
                    if let Some(kept) = &mut human_transforms {
                        let extra = if pivoted && animated != [false; 3] {
                            [true; 3]
                        } else {
                            animated
                        };
                        if extra != [false; 3]
                            && range.mask != ClipMask::None
                            && range.mask.keeps(&path)
                        {
                            kept.push(path.clone());
                            let mask = (extra[0] as u8)
                                | ((extra[1] as u8) << 1)
                                | ((extra[2] as u8) << 2);
                            human_transform_channels.push((path.clone(), mask));
                        }
                    }
                    let fallback = SingleLayerRestFallback::new(stack, source, pivoted);
                    let converts_pivots = !self.obj && self.node_converts_pivots(source);
                    let stack_keyed = converts_pivots && stack_has_trs_keys(stack, source);
                    // Every frame of the range; a pivoted node's position follows its rotation and
                    // scale too, so it is evaluated as placed.
                    let times = frame_times(start, end, fps);
                    let mut positions =
                        Vec::with_capacity(if channels[0] { times.len() } else { 0 });
                    let mut rotations =
                        Vec::with_capacity(if channels[1] { times.len() } else { 0 });
                    let mut scales = Vec::with_capacity(if channels[2] { times.len() } else { 0 });
                    for time in times {
                        let mut t = ufbx::evaluate_transform(&stack.anim, source, time);
                        fallback.apply(source, time, &mut t);
                        let mut raw_rotation = unity_rotation(t.rotation);
                        let mut raw_scale = [t.scale.x as f32, t.scale.y as f32, t.scale.z as f32];
                        if converts_pivots {
                            apply_pivot_zero_scale(
                                stack_keyed,
                                t.scale,
                                &mut raw_rotation,
                                &mut raw_scale,
                            );
                        }
                        // On the take's times until the curves are made (see `take_key_time`). One
                        // rule for every rig type. A Humanoid clip's transform keys feed the
                        // muscle conversion, whose own sample times follow the same single-precision
                        // frame arithmetic (tests/projects/humanfirstpose, modelclips HumanReduced).
                        let frame_time = take_key_time(time, fps);
                        if channels[0] {
                            // Positions end exactly at the range's end, rotations and scales on its
                            // last frame's time (tests/projects/modelaxis Reduced: Drift, positions;
                            // tests/projects/modelclips ends.HumanTwistLate: frames 1 to 31 of a take
                            // at 30 a second, whose kept positions end at 0.99999994 and rotations and
                            // scales at 1.00000012).
                            let position_time = if time == end { end as f32 } else { frame_time };
                            positions.push(Key {
                                time: position_time,
                                value: self.baked_position(self.position(self.placed(index, &t))),
                            });
                        }
                        if channels[1] {
                            rotations.push(Key {
                                time: frame_time,
                                value: self.baked_rotation(raw_rotation),
                            });
                        }
                        if channels[2] {
                            scales.push(Key {
                                time: frame_time,
                                value: self.baked_scale(raw_scale),
                            });
                        }
                    }
                    // The first key takes the sign the take's rotations have there and the others
                    // keep theirs towards it (the track then puts each in the previous one's
                    // hemisphere).
                    if let Some(first) = rotations.first().map(|key| key.value) {
                        let signed = take_signs
                            .entry((stack.element.element_id, index))
                            .or_default()
                            .at(
                                &stack.anim,
                                source,
                                time_begin,
                                start,
                                fps,
                                self.baked_axes,
                                stack_keyed,
                            );
                        if dot(first, signed) < 0.0 {
                            for key in &mut rotations {
                                key.value = key.value.map(|v| -v);
                            }
                        }
                    }
                    let mut node = match &reduction {
                        None => NodeCurves::new(path, positions, rotations, scales),
                        Some(reduction) => reduction.node(path, &positions, &rotations, &scales),
                    };
                    node.shift(start as f32);
                    curves.push(node);
                }
                curves.sort_by(|a, b| a.path.cmp(&b.path));
            }
            // Blend shape weights: the channels' DeformPercent, on their meshes' renderers.
            let mut floats = Vec::new();
            for element in baked.elements.iter().filter(|_| !empty) {
                let Some(targets) = shape_channels.get(&element.element_id) else {
                    continue;
                };
                for prop in element.props.iter() {
                    if prop.name.to_string() != "DeformPercent" {
                        continue;
                    }
                    let source = &scene.elements[element.element_id as usize];
                    if !prop_animated(stack, source, "DeformPercent", time_begin, time_end) {
                        continue;
                    }
                    let keys: Vec<Key<1>> = frame_times(start, end, fps)
                        .into_iter()
                        .map(|time| Key {
                            time: take_key_time(time, fps),
                            value: [ufbx::evaluate_prop_flags(
                                &stack.anim,
                                source,
                                "DeformPercent",
                                time,
                                0,
                            )
                            .value_vec4
                            .x as f32],
                        })
                        .collect();
                    // Smooth slopes on every frame, as with Compression Off, before the keys
                    // are reduced and moved to the clip's times (tests/projects/modelclips
                    // `curvekeys.Shapes*`).
                    let (mut keys, slopes) = match &reduction {
                        None => {
                            let slopes = curves::key_slopes(&keys, true);
                            (keys, slopes)
                        }
                        Some(reduction) => reduction.float(&keys),
                    };
                    curves::shift_keys(&mut keys, start as f32);
                    for (path, name) in targets {
                        floats.push(FloatCurve {
                            path: path.clone(),
                            attribute: format!("blendShape.{name}"),
                            class_id: class::SKINNED_MESH_RENDERER,
                            keys: keys.clone(),
                            slopes: slopes.clone(),
                        });
                    }
                }
            }
            let file_id = match (range.preview, range.internal_id) {
                (true, _) => previews
                    .iter()
                    .find(|(take, _)| *take == range.take)
                    .map(|(_, id)| (*id, FileIdSource::Derived)),
                (false, Some(id)) => Some((id, FileIdSource::Meta)),
                (false, None) => None,
            }
            .unwrap_or_else(|| {
                self.asset_id(ids, class::ANIMATION_CLIP, "AnimationClip", &range.name)
            });
            // In single precision, as the Editor's clip length (a range from frame 40 to 48 at
            // 24 fps is 0.33333337 s). A Generic or Humanoid clip ends at the clip time of its last
            // frame: 31 frames at 30 a second are 1.0333334 s, one step past the range's 1.0333333
            // (tests/projects/modelclips HumanLong), and frames 1 to 31 of a take are 1.00000012 s
            // (`ShapesOff`); a Legacy clip at its range's span, its end less its start rounded
            // once to single precision (tests/projects/modelaxis Reduced: Drift, 3 s; modelclips
            // ends.LegacyEvents117: frames 1 to 17 at 30 a second, 0.533333361, one step past
            // the difference of the ends each in single precision). A Humanoid clip ends at its last key after its conversion into
            // muscle curves (managed `HumanClip`: `HumanLate` is 0.99999994 s long, its last
            // muscle key). A clip without keys has the range (0, 1) of an empty AnimationClip.
            let length = if empty {
                1.0
            } else if self.settings.animation_type == 1 {
                (end - start) as f32
            } else {
                take_key_time(end, fps) - start as f32
            };
            let additive_reference = match range.additive_frame {
                Some(frame) if range.has_additive_reference => {
                    let inside = frame >= range.first && frame <= range.last;
                    AdditiveReference {
                        enabled: true,
                        clip: if inside {
                            Some(file_id.0)
                        } else {
                            previews
                                .iter()
                                .find(|(take, _)| *take == stack.element.name.to_string())
                                .map(|(_, id)| *id)
                        },
                        time: if inside {
                            ((frame - range.first) / fps) as f32
                        } else {
                            (frame / fps - time_begin) as f32
                        },
                    }
                }
                // Without a reference pose the frame is kept as a time on the take.
                frame => AdditiveReference {
                    enabled: false,
                    clip: None,
                    time: frame.map_or(0.0, |f| (f / fps) as f32),
                },
            };
            if let Some(node) = motion_node.filter(|_| !no_frames) {
                floats.extend(self.motion_curves(node, stack, start, end, fps));
            }
            // Event and parameter curve times are normalized to the range's span, its end less
            // its start (frames 1 to 31 at 30 a second: 1, where the last rotation key is at
            // 1.00000012 and a Humanoid clip's last muscle key at 0.99999994;
            // tests/projects/modelclips events.HumanLateEvents, ends.HumanLateCurve,
            // events.GenericLateCurve), and a Generic or Humanoid clip ends at its last key or
            // event, whichever is later (a Humanoid clip's keys are its converted curves': managed
            // `HumanClip`). A Legacy clip's length is its span; a range of no frames keeps them on
            // its length of 1. A Legacy model clip has no events, whatever its settings list
            // (modelclips events.LegacyEvents117).
            let legacy = self.settings.animation_type == 1;
            let span = if empty || legacy {
                length
            } else {
                (end - start) as f32
            };
            let length = if empty || legacy {
                length
            } else {
                let events = range.events.iter().map(|e| e.time * span);
                let keys = range
                    .parameters
                    .iter()
                    .filter_map(|c| c.keys.last().map(|k| k.time * span));
                events.chain(keys).fold(length, f32::max)
            };
            let mut parameters: Vec<ParameterCurve> = range
                .parameters
                .iter()
                .map(|c| ParameterCurve {
                    keys: c
                        .keys
                        .iter()
                        .map(|k| CurveKey {
                            time: k.time * span,
                            in_slope: if span > 0.0 { k.in_slope / span } else { 0.0 },
                            out_slope: if span > 0.0 { k.out_slope / span } else { 0.0 },
                            ..*k
                        })
                        .collect(),
                    ..c.clone()
                })
                .collect();
            if !range.preview && !empty && !animated_user_properties.is_empty() {
                let take_name = stack.element.name.as_ref();
                let rel_start = (start - time_begin).max(0.0) as f32;
                let rel_end = (end - time_begin).max(rel_start as f64) as f32;
                for ap in animated_user_properties {
                    if ap.take != take_name {
                        continue;
                    }
                    let keys = descriptions::slice_curve_keys(&ap.keys, rel_start, rel_end);
                    if !keys.is_empty() {
                        parameters.push(ParameterCurve {
                            name: ap.name.clone(),
                            keys,
                            pre_infinity: 2,
                            post_infinity: 2,
                        });
                    }
                }
            }
            clips.push(ModelClip {
                file_id: file_id.into(),
                name: range.name,
                legacy,
                sample_rate: fps as f32,
                take_start: if is_partial_human {
                    time_begin as f32
                } else {
                    start as f32
                },
                length,
                wrap_mode: range.wrap_mode,
                loop_time: range.loop_time,
                loop_blend: range.loop_blend,
                cycle_offset: range.cycle_offset,
                curves,
                floats,
                events: range
                    .events
                    .iter()
                    .filter(|_| !legacy)
                    .map(|e| ClipEvent {
                        time: e.time * span,
                        ..e.clone()
                    })
                    .collect(),
                parameters,
                mask: range.mask.clone(),
                // A Humanoid clip's transform curves keep every frame under every compression.
                smooth: every_frame || human,
                human_key_reduction,
                human_transforms,
                human_transform_channels,
                human_parts_off: if human { range.body_parts_off } else { 0 },
                human_clip_range: is_partial_human.then_some((clip_start_f32, clip_end_f32)),
                additive_reference,
                settings: range.settings.clone(),
                preview: range.preview,
            });
        }
        (clips, warnings)
    }

    /// The MotionT (position) and MotionQ (rotation) curves of a root node: its pose relative to
    /// the model's root, at the clip's frames.
    fn motion_curves(
        &self,
        node: u32,
        stack: &ufbx::AnimStack,
        start: f64,
        end: f64,
        fps: f64,
    ) -> Vec<FloatCurve> {
        let mut chain = Vec::new();
        let mut at = Some(node);
        while let Some(i) = at {
            if self.model.nodes[i as usize].parent.is_none() {
                break;
            }
            chain.push(i);
            at = self.model.nodes[i as usize].parent;
        }
        chain.reverse();
        let chain_pivot_state: Vec<(bool, bool)> = chain
            .iter()
            .map(|&i| {
                let src = self.sources[i as usize];
                let converts = !self.obj && self.node_converts_pivots(src);
                (converts, converts && stack_has_trs_keys(stack, src))
            })
            .collect();
        let mut position: [Vec<Key<1>>; 3] = Default::default();
        let mut rotation: [Vec<Key<1>>; 4] = Default::default();
        let mut last: Option<[f32; 4]> = None;
        for time in frame_times(start, end, fps) {
            let (mut p, mut q, mut s) = ([0f32; 3], [0f32, 0.0, 0.0, 1.0], [1f32; 3]);
            for (&i, &(converts, keyed)) in chain.iter().zip(&chain_pivot_state) {
                let t = ufbx::evaluate_transform(&stack.anim, self.sources[i as usize], time);
                let mut raw_rot = unity_rotation(t.rotation);
                let mut raw_scale = [t.scale.x as f32, t.scale.y as f32, t.scale.z as f32];
                if converts {
                    apply_pivot_zero_scale(keyed, t.scale, &mut raw_rot, &mut raw_scale);
                }
                let lp = self.baked_position(self.position(self.placed(i, &t)));
                let lq = self.baked_rotation(raw_rot);
                let ls = self.baked_scale(raw_scale);
                let moved = rotate(q, [lp[0] * s[0], lp[1] * s[1], lp[2] * s[2]]);
                p = [p[0] + moved[0], p[1] + moved[1], p[2] + moved[2]];
                q = quat_mul(q, lq);
                s = [s[0] * ls[0], s[1] * ls[1], s[2] * ls[2]];
            }
            // In one hemisphere from key to key.
            if last.is_some_and(|l| (0..4).map(|c| l[c] * q[c]).sum::<f32>() < 0.0) {
                q = q.map(|v| -v);
            }
            last = Some(q);
            let time = (time - start) as f32;
            for c in 0..3 {
                position[c].push(Key {
                    time,
                    value: [p[c]],
                });
            }
            for c in 0..4 {
                rotation[c].push(Key {
                    time,
                    value: [q[c]],
                });
            }
        }
        let curve = |attribute: String, keys: Vec<Key<1>>| FloatCurve {
            path: String::new(),
            attribute,
            class_id: class::ANIMATOR,
            slopes: curves::key_slopes(&keys, true),
            keys,
        };
        let [px, py, pz] = position;
        let [qx, qy, qz, qw] = rotation;
        vec![
            curve("MotionT.x".into(), px),
            curve("MotionT.y".into(), py),
            curve("MotionT.z".into(), pz),
            curve("MotionQ.x".into(), qx),
            curve("MotionQ.y".into(), qy),
            curve("MotionQ.z".into(), qz),
            curve("MotionQ.w".into(), qw),
        ]
    }

    /// Node `index`'s GameObject position (FBX space) for its transform `t` (see `pivots`).
    fn placed(&self, index: u32, t: &ufbx::Transform) -> ufbx::Vec3 {
        let parent = self.model.nodes.get(index as usize).and_then(|n| n.parent);
        let parent = parent.map_or(pivots::ZERO, |p| self.pivots[p as usize].offset());
        self.pivots[index as usize].position(t, parent)
    }

    /// The node or its parent is placed away from its FBX origin, so its position depends on
    /// its rotation and scale as well as its translation.
    fn pivoted(&self, index: u32) -> bool {
        let parent = self.model.nodes[index as usize].parent;
        let has_scaling_pivot =
            ufbx::find_prop(&self.sources[index as usize].element.props, "ScalingPivot")
                .is_some_and(|p| {
                    p.value_vec4.x != 0.0 || p.value_vec4.y != 0.0 || p.value_vec4.z != 0.0
                });
        self.pivots[index as usize].moves()
            || has_scaling_pivot
            || parent.is_some_and(|p| self.pivots[p as usize].shifts_children())
    }

    /// A position in Unity's space, scaled.
    fn position(&self, v: ufbx::Vec3) -> [f32; 3] {
        [
            -v.x as f32 * self.scale,
            v.y as f32 * self.scale,
            v.z as f32 * self.scale,
        ]
    }

    fn baked_position(&self, p: [f32; 3]) -> [f32; 3] {
        match self.baked_axes {
            Some(conv) => conv.vector(p),
            None => p,
        }
    }

    fn baked_rotation(&self, q: [f32; 4]) -> [f32; 4] {
        match self.baked_axes {
            Some(conv) => axes::normalize_quat(conv.baked_rotation(q)),
            None => q,
        }
    }

    fn baked_scale(&self, s: [f32; 3]) -> [f32; 3] {
        match self.baked_axes {
            Some(conv) => conv.baked_scale(s),
            None => s,
        }
    }

    /// Whether FBX pivot or rotation-order matrix conversion runs on `node` itself during import
    /// preprocessing (parent pivot shifts only offset a child's translation and do not run matrix
    /// conversion on the child).
    fn node_converts_pivots(&self, node: &ufbx::Node) -> bool {
        if node.is_root {
            return false;
        }
        let rotation_active = ufbx::find_prop(&node.element.props, "RotationActive")
            .is_some_and(|p| p.value_int != 0);
        let converts_order = match self.baked_axes {
            Some(conv) => conv.converts_rotation_order(node.rotation_order, rotation_active),
            None => rotation_active && node.rotation_order != ufbx::RotationOrder::Xyz,
        };
        if converts_order {
            return true;
        }
        let has_vec = |name: &str| {
            ufbx::find_prop(&node.element.props, name).is_some_and(|p| {
                p.value_vec4.x != 0.0 || p.value_vec4.y != 0.0 || p.value_vec4.z != 0.0
            })
        };
        has_vec("RotationPivot")
            || has_vec("ScalingPivot")
            || has_vec("RotationOffset")
            || has_vec("ScalingOffset")
            || (rotation_active && (has_vec("PreRotation") || has_vec("PostRotation")))
    }

    /// Renderers and meshes, once all nodes exist (bones may come after the mesh node).
    ///
    /// Mesh file IDs and first-use materials are allocated in the file's depth-first node order
    /// (`self.model.file_order`), matching Unity's mesh creation pass before hierarchy name
    /// sorting; meshes and renderer components are stored in final hierarchy order.
    fn add_renderers(&mut self, ids: &mut FileIdAllocator) -> Result<()> {
        struct BuiltRenderer<'b> {
            mesh: ModelMesh,
            materials: Vec<Option<u32>>,
            skin: Option<&'b ufbx::SkinDeformer>,
            weights: Vec<f32>,
        }
        let mut built_renderers: Vec<Option<BuiltRenderer<'a>>> =
            (0..self.sources.len()).map(|_| None).collect();
        let file_order = self.model.file_order.clone();
        for index in file_order {
            let index = index as usize;
            let node = self.sources[index];
            let Some(mesh) = node.mesh.as_ref() else {
                continue;
            };
            if mesh.num_triangles == 0 {
                continue;
            }
            // Rig type None imports no skinning: the mesh keeps its file vertices under a
            // MeshRenderer (measured: tests/projects/modelaxis Rigged NoneSwing).
            let skin = mesh
                .skin_deformers
                .iter()
                .find(|s| !s.clusters.is_empty() && self.settings.animation_type != 0)
                .map(|s| s.as_ref());
            let pivot = self.pivots[index].offset();
            let offset = self
                .offsets
                .entry(mesh.element.element_id)
                .or_insert_with(|| pivots::GeometryOffset::of(node, pivot))
                .clone();
            let (built, slots, warning) = self.build_mesh(mesh, node, skin, &offset)?;
            // The node's own name, also where nodes share it (their GameObjects get unique
            // names, their meshes keep the name and hash with increasing indices in file order;
            // measured: tests/projects/modelfileids).
            let mesh_name = node.element.name.to_string();
            if let Some(warning) = warning {
                self.model
                    .warnings
                    .push(format!("mesh '{mesh_name}': {warning}"));
            }
            let mesh_id = self.asset_id(ids, class::MESH, "Mesh", &mesh_name);
            let model_mesh = ModelMesh {
                name: mesh_name,
                file_id: mesh_id.into(),
                ..built
            };
            let materials = slots
                .into_iter()
                .map(|m| match m {
                    Some(m) => Some(self.material(m)),
                    // An OBJ face without a material uses its mesh group's default one.
                    None if self.obj => {
                        let name = self
                            .obj_meshes
                            .get(mesh.element.typed_id as usize)
                            .map_or("defaultMat".to_string(), |o| o.default_material.clone());
                        Some(self.obj_default_material(name))
                    }
                    // The legacy importer gives a slot without material one named "No Name".
                    None if self.settings.material_import == MaterialImportMode::Legacy => {
                        Some(self.no_name_material())
                    }
                    None => None,
                })
                .collect();
            let weights: Vec<f32> = self
                .blend_channels(mesh)
                .iter()
                .map(|c| {
                    if self.settings.import_deform_percent {
                        (c.weight * 100.0) as f32
                    } else {
                        0.0
                    }
                })
                .collect();
            built_renderers[index] = Some(BuiltRenderer {
                mesh: model_mesh,
                materials,
                skin,
                weights,
            });
        }
        for (index, built) in built_renderers.into_iter().enumerate() {
            let Some(BuiltRenderer {
                mesh,
                materials,
                skin,
                weights,
            }) = built
            else {
                continue;
            };
            let mesh_index = self.model.meshes.len() as u32;
            self.model.meshes.push(mesh);
            let is_root = index == 0;
            let key = if is_root {
                ROOT_NODE_NAME.to_string()
            } else {
                self.model.nodes[index].name.clone()
            };
            let path = self.stable_path(index as u32);
            let renderer = if skin.is_some() || !weights.is_empty() {
                let bones: Vec<u32> = skin.map_or_else(Vec::new, |skin| {
                    skin.clusters
                        .iter()
                        .map(|c| {
                            c.bone_node
                                .as_ref()
                                .and_then(|b| self.node_index.get(&b.element.element_id).copied())
                                .unwrap_or(0)
                        })
                        .collect()
                });
                // The root bone: the first bone none of whose ancestors is a bone.
                let is_bone: HashSet<u32> = bones.iter().copied().collect();
                let root_bone = bones.iter().copied().find(|&b| {
                    let mut parent = self.model.nodes[b as usize].parent;
                    while let Some(p) = parent {
                        if is_bone.contains(&p) {
                            return false;
                        }
                        parent = self.model.nodes[p as usize].parent;
                    }
                    true
                });
                ModelRenderer {
                    kind: RendererKind::SkinnedMesh,
                    mesh: mesh_index,
                    materials,
                    renderer: self
                        .hierarchy_id(
                            ids,
                            class::SKINNED_MESH_RENDERER,
                            "SkinnedMeshRenderer",
                            &key,
                            &path,
                        )
                        .into(),
                    filter: None,
                    collider: None,
                    bones,
                    root_bone,
                    blend_shape_weights: weights,
                    local_bounds: None,
                    update_when_offscreen: false,
                }
            } else {
                ModelRenderer {
                    kind: RendererKind::Mesh,
                    mesh: mesh_index,
                    materials,
                    renderer: self
                        .hierarchy_id(ids, class::MESH_RENDERER, "MeshRenderer", &key, &path)
                        .into(),
                    filter: Some(
                        self.hierarchy_id(ids, class::MESH_FILTER, "MeshFilter", &key, &path)
                            .into(),
                    ),
                    collider: self.settings.add_colliders.then(|| {
                        self.hierarchy_id(ids, class::MESH_COLLIDER, "MeshCollider", &key, &path)
                            .into()
                    }),
                    bones: Vec::new(),
                    root_bone: None,
                    blend_shape_weights: Vec::new(),
                    local_bounds: None,
                    update_when_offscreen: false,
                }
            };
            self.model.nodes[index].renderer = Some(renderer);
        }
        Ok(())
    }

    /// The model material for a ufbx material, added on first use.
    fn material(&mut self, material: &ufbx::Material) -> u32 {
        if let Some(&index) = self.material_index.get(&material.element.element_id) {
            return index;
        }
        // Same-name source materials bind the first used embedded material, including
        // its properties (6000.0.71f1 SharedNames and SharedNamesReverse captures).
        if let Some(index) = self.model.materials.iter().position(|m| {
            m.name == material.element.name.as_ref()
                && m.description != MaterialDescription::default()
        }) {
            let index = index as u32;
            self.material_index
                .insert(material.element.element_id, index);
            return index;
        }
        let index = self.model.materials.len() as u32;
        self.material_index
            .insert(material.element.element_id, index);
        self.model.materials.push(ModelMaterial {
            name: material.element.name.to_string(),
            description: if self.obj {
                self.obj_description(Some(material))
            } else {
                materials::describe(material)
            },
            file_id: FileId {
                id: 0,
                source: FileIdSource::Derived,
            },
            remap: None,
        });
        index
    }

    /// One LODGroup on the root for every renderer node named `<anything>_LOD<n>` (case
    /// sensitive), level n. Level i < last switches at 0.25 / 2^i of the screen height, the last
    /// at 0.01; the group's bounds are the levels' renderers' in the root's space (measured:
    /// tests/projects/modelimport).
    fn lod_group(&mut self, ids: &mut FileIdAllocator) {
        let mut levels: Vec<Vec<u32>> = Vec::new();
        for (index, node) in self.model.nodes.iter().enumerate() {
            let Some(level) = lod_level(&node.name) else {
                continue;
            };
            if node.renderer.is_none() {
                continue;
            }
            if levels.len() <= level {
                levels.resize(level + 1, Vec::new());
            }
            levels[level].push(index as u32);
        }
        if levels.is_empty() {
            return;
        }
        let (mut min, mut max) = ([f32::MAX; 3], [f32::MIN; 3]);
        for &index in levels.iter().flatten() {
            let node = &self.model.nodes[index as usize];
            let mesh = &self.model.meshes[node.renderer.as_ref().unwrap().mesh as usize];
            for corner in 0..8 {
                let local = [0, 1, 2].map(|axis| {
                    if corner & (1 << axis) == 0 {
                        mesh.bounds_min[axis]
                    } else {
                        mesh.bounds_max[axis]
                    }
                });
                let p = self.to_root(index, local);
                for axis in 0..3 {
                    min[axis] = min[axis].min(p[axis]);
                    max[axis] = max[axis].max(p[axis]);
                }
            }
        }
        let count = levels.len();
        let lods = levels
            .into_iter()
            .enumerate()
            .map(|(i, renderers)| ModelLod {
                screen_relative_height: if i + 1 == count {
                    0.01
                } else {
                    0.25 / (1u32 << i) as f32
                },
                renderers,
            })
            .collect();
        let file_id = self
            .hierarchy_id(
                ids,
                class::LOD_GROUP,
                "LODGroup",
                ROOT_NODE_NAME,
                STABLE_ROOT_PATH,
            )
            .into();
        self.model.lod_group = Some(ModelLodGroup {
            file_id,
            lods,
            local_reference_point: [0, 1, 2].map(|a| (min[a] + max[a]) * 0.5),
            size: (0..3).map(|a| max[a] - min[a]).fold(0.0, f32::max),
        });
    }

    /// A point of node `index`'s space in the root's.
    fn to_root(&self, index: u32, mut p: [f32; 3]) -> [f32; 3] {
        let mut current = Some(index);
        while let Some(i) = current {
            let node = &self.model.nodes[i as usize];
            if node.parent.is_none() {
                break;
            }
            let scaled = [0, 1, 2].map(|a| p[a] * node.scale[a]);
            let rotated = rotate(node.rotation, scaled);
            p = [0, 1, 2].map(|a| rotated[a] + node.position[a]);
            current = node.parent;
        }
        p
    }

    /// An OBJ material's description (`None`: the class defaults); the legacy importer without
    /// sRGB material colors stores the diffuse color gamma-encoded.
    fn obj_description(&self, material: Option<&ufbx::Material>) -> MaterialDescription {
        let mut description = materials::describe_obj(material, self.obj_diffuse, self.mtl);
        if self.settings.material_import == MaterialImportMode::Legacy
            && self.obj_diffuse.is_none()
            && !self.settings.use_srgb_material_color
        {
            if let Some((_, color)) = description
                .vectors
                .iter_mut()
                .find(|(n, _)| n == "DiffuseColor")
            {
                for channel in &mut color[..3] {
                    *channel = if *channel <= 0.0031308 {
                        12.92 * *channel
                    } else {
                        1.055 * channel.powf(1.0 / 2.4) - 0.055
                    };
                }
            }
        }
        description
    }

    /// An OBJ mesh's material for faces without one (`obj_smoothing`): the class defaults, one
    /// per name.
    fn obj_default_material(&mut self, name: String) -> u32 {
        if let Some(index) = self
            .obj_defaults
            .iter()
            .find(|(n, _)| *n == name)
            .map(|(_, i)| *i)
        {
            return index;
        }
        let index = self.model.materials.len() as u32;
        self.model.materials.push(ModelMaterial {
            name: name.clone(),
            description: self.obj_description(None),
            file_id: FileId {
                id: 0,
                source: FileIdSource::Derived,
            },
            remap: None,
        });
        self.obj_defaults.push((name, index));
        index
    }

    /// The legacy importer's material for slots the file assigns none.
    fn no_name_material(&mut self) -> u32 {
        const NO_NAME: &str = "No Name";
        if let Some(index) = self
            .model
            .materials
            .iter()
            .position(|m| m.name == NO_NAME && m.description == MaterialDescription::default())
        {
            return index as u32;
        }
        self.model.materials.push(ModelMaterial {
            name: NO_NAME.into(),
            description: MaterialDescription::default(),
            file_id: FileId {
                id: 0,
                source: FileIdSource::Derived,
            },
            remap: None,
        });
        self.model.materials.len() as u32 - 1
    }

    /// Material fileIDs (by name) and `externalObjects` remaps.
    fn assign_material_ids(&mut self, imp: &Value, ids: &mut FileIdAllocator) {
        let remaps = material_remaps(imp);
        let legacy = self.legacy;
        for material in &mut self.model.materials {
            material.file_id = if legacy {
                ids.id(class::MATERIAL, &material.name, None)
            } else {
                ids.hashed(class::MATERIAL, "Material", &material.name)
            }
            .into();
            material.remap = remaps
                .iter()
                .find(|(name, _)| *name == material.name)
                .map(|(_, r)| *r);
        }
    }

    /// The mesh of a node, and the material of each submesh.
    fn build_mesh(
        &self,
        mesh: &'a ufbx::Mesh,
        node: &'a ufbx::Node,
        skin: Option<&ufbx::SkinDeformer>,
        offset: &pivots::GeometryOffset,
    ) -> Result<(ModelMesh, Vec<Option<&'a ufbx::Material>>, Option<String>)> {
        let settings = self.settings;
        let with_normals = settings.normals != NormalMode::None;
        // A mesh's eight UV channels, the file's first eight sets (matches the Unity 6000.0.71f1
        // Editor, tests/projects/meshreadable `layers.attributes`: eight sets, eight channels).
        let mut uv_sets: Vec<&ufbx::VertexVec2> = mesh
            .uv_sets
            .iter()
            .take(MESH_UV_CHANNELS)
            .map(|s| &s.vertex_uv)
            .collect();
        if settings.swap_uv_channels && uv_sets.len() >= 2 {
            uv_sets.swap(0, 1);
        }
        let with_colors = mesh.vertex_color.exists;

        let mut out = ModelMesh {
            name: String::new(),
            file_id: FileId {
                id: 0,
                source: FileIdSource::Derived,
            },
            positions: Vec::new(),
            normals: Vec::new(),
            tangents: Vec::new(),
            uvs: vec![Vec::new(); uv_sets.len()],
            colors: Vec::new(),
            submeshes: Vec::new(),
            bone_weights: Vec::new(),
            bind_poses: Vec::new(),
            bounds_min: [0.0; 3],
            bounds_max: [0.0; 3],
            blend_shapes: Vec::new(),
        };
        let channels = self.blend_channels(mesh);
        let order = self.face_order(mesh);
        // The control points with the node's geometric transform and pivot offset baked in.
        let vertices: std::borrow::Cow<[ufbx::Vec3]> = if offset.is_identity() {
            std::borrow::Cow::Borrowed(&*mesh.vertices)
        } else {
            mesh.vertices.iter().map(|&v| offset.point(v)).collect()
        };
        // Control points as the importer welds them: in file order (an OBJ's in first-use order),
        // equal positions with equal skin weights made one (with blend shapes, only the same point).
        let mut welded = vec![0u32; mesh.vertices.len()];
        let mut points: Vec<u32> = Vec::new();
        let mut file_positions: Vec<[f32; 3]> = Vec::new();
        {
            let mut first: HashMap<Vec<u32>, u32> = HashMap::new();
            let mut key = Vec::new();
            for v in self.control_point_order(mesh, &order) {
                // Mirrored into Unity's handedness, unscaled.
                let p = vertices[v as usize];
                let p = [-p.x as f32, p.y as f32, p.z as f32];
                key.clear();
                key.extend(p.map(|c| (c + 0.0).to_bits()));
                if let Some(skin) = skin {
                    let w = bone_weight(skin, v as usize);
                    key.extend(w.weights.map(f32::to_bits));
                    key.extend(w.bones.map(u32::from));
                }
                if !channels.is_empty() || !settings.weld_vertices {
                    key.push(v);
                }
                welded[v as usize] = *first.entry(key.clone()).or_insert_with(|| {
                    points.push(v);
                    file_positions.push(p);
                    points.len() as u32 - 1
                });
            }
        }

        // Lightmap UVs replace UV2 (measured: tests/projects/lightmapuvs).
        let mut warning = None;
        // Whether the unwrap had no triangle left: the mesh is then imported without geometry
        // (measured: lightmapuvs Repair/Lines against RepairOff/Lines, a mesh of one sub-mesh).
        let mut emptied = false;
        let lightmap = settings.secondary_uv.as_ref().and_then(|unwrap| {
            match self.lightmap_uvs(
                mesh,
                &order,
                &vertices,
                uv_sets.first().copied(),
                unwrap,
                &welded,
            ) {
                Ok(lightmap) => Some(lightmap),
                Err(lightmap_uv::Failure::NothingLeft) => {
                    emptied = true;
                    warning = Some(
                        "lightmap UVs are not generated: no triangles are left after the cleanup \
                         of degenerate geometry; the mesh is imported empty, as the Unity \
                         importer does"
                            .to_string(),
                    );
                    None
                }
                Err(lightmap_uv::Failure::Unsupported(error)) => {
                    warning = Some(format!(
                        "lightmap UVs are not generated: {error}; the mesh keeps the file's UV2, \
                         so baked lightmaps do not land on it (not supported)"
                    ));
                    None
                }
            }
        });
        if lightmap.is_some() && out.uvs.len() < 2 {
            out.uvs.resize(2, Vec::new());
        }
        // One submesh per used material, in first face-use order (measured on Unity
        // 6000.0.71f1: modelimport/material_slots.py, including per-instance bindings).
        // Keep this permutation shared by the face assignments and renderer slots;
        // sorting material names or traversing faces by material changes API answers.
        let mut part_of = vec![None; mesh.faces.len()];
        let mut materials = Vec::new();
        if mesh.material_parts.is_empty() {
            part_of.fill(Some(0));
            materials.push(None);
        } else {
            // First use in the importer's face order.
            let mut used = vec![false; mesh.material_parts.len()];
            let usage = order.iter().filter_map(|&f| {
                let part = mesh.face_material.get(f as usize).copied().unwrap_or(0) as usize;
                (part < used.len() && !std::mem::replace(&mut used[part], true)).then_some(part)
            });
            for part in usage.collect::<Vec<_>>() {
                let p = &mesh.material_parts[part];
                if p.num_triangles == 0 {
                    continue;
                }
                for &f in p.face_indices.iter() {
                    part_of[f as usize] = Some(materials.len());
                }
                // The node's material for the slot (instances may override the mesh's).
                materials.push(
                    node.materials
                        .get(p.index as usize)
                        .or_else(|| mesh.materials.get(p.index as usize))
                        .map(|m| m.as_ref()),
                );
            }
        }
        out.submeshes = vec![Vec::new(); materials.len()];

        // The faces' corners ("wedges") in face order: triangles and quads as they are (in Unity's
        // winding), larger polygons as triangles; degenerate faces are dropped (`face_pieces`).
        let mut wedges: Vec<Wedge> = Vec::new();
        let mut face_start: Vec<u32> = vec![0];
        let mut triangles: Vec<TriangleCorners> = Vec::new();
        let mut discarded = 0usize;
        let point = |c: u32| welded[mesh.vertex_indices[c as usize] as usize];
        for &face_index in order.iter().filter(|_| !emptied) {
            let face_index = face_index as usize;
            let face = &mesh.faces[face_index];
            let Some(part) = part_of[face_index] else {
                continue;
            };
            let face_pieces = face_pieces(mesh, &vertices, *face, point)?;
            discarded += face_pieces.discarded as usize;
            let pieces: Vec<&[u32]> = match &face_pieces.quad {
                Some(quad) => vec![&quad[..]],
                None => face_pieces.triangles.iter().map(|t| &t[..]).collect(),
            };
            for (t, piece) in pieces.into_iter().enumerate() {
                let p: Vec<u32> = piece.iter().map(|&c| point(c)).collect();
                let first = wedges.len();
                for (&c, &point) in piece.iter().zip(&p) {
                    wedges.push(Wedge {
                        corner: c as usize,
                        point,
                    });
                }
                face_start.push(wedges.len() as u32);
                // A quad becomes the triangles (0, 1, 2) and (0, 2, 3) after the normals.
                // When `reverse_winding` turns each triangle's corners back, reverse the quad's
                // two-triangle order as well so the split matches the un-reversed quad
                // (c0, c1, c2) then (c0, c2, c3) (measured: tests/projects/modelbakeaxis).
                let split: &[[usize; 3]] = if piece.len() == 4 {
                    if self.reverse_winding {
                        &[[0, 2, 3], [0, 1, 2]]
                    } else {
                        &[[0, 1, 2], [0, 2, 3]]
                    }
                } else {
                    &[[0, 1, 2]]
                };
                for (i, tri) in split.iter().enumerate() {
                    let uv_i = if piece.len() == 4 && self.reverse_winding {
                        1 - i
                    } else {
                        i
                    };
                    let t = t + uv_i;
                    triangles.push(TriangleCorners {
                        part,
                        wedges: tri.map(|k| first + k),
                        uv2: lightmap.as_ref().map(|l| l.uvs[l.first[face_index] + t]),
                    });
                }
            }
        }
        if discarded > 0 {
            let note = format!(
                "{discarded} self-intersecting polygon(s) of mesh '{}' are discarded, as the Unity \
                 importer does",
                mesh.element.name
            );
            warning = Some(match warning {
                Some(w) => format!("{w}; {note}"),
                None => note,
            });
        }
        let corners: Vec<u32> = wedges.iter().map(|w| w.point).collect();
        let need_calc_base_normals =
            with_normals && !(settings.normals == NormalMode::Import && mesh.vertex_normal.exists);
        let need_calc_shape_normals = with_normals
            && !channels.is_empty()
            && settings.blend_shape_normals == NormalMode::Calculate;
        // Smoothing groups per face corner of the file's polygons in the importer's face order
        // (before triangulation and winding changes), which the importer reads at a point's index
        // (`normals::calculate`): an OBJ's `s` groups, an FBX's smoothing layer.
        let smoothing: Option<std::borrow::Cow<[u32]>> =
            if need_calc_base_normals || need_calc_shape_normals {
                let obj = self.obj_meshes.get(mesh.element.typed_id as usize);
                match obj.map(|o| &o.groups) {
                    Some(groups) if obj_smoothing::smooths(groups) => Some(
                        order
                            .iter()
                            .flat_map(|&f| {
                                std::iter::repeat_n(
                                    groups[f as usize],
                                    mesh.faces[f as usize].num_indices as usize,
                                )
                            })
                            .collect::<Vec<u32>>()
                            .into(),
                    ),
                    _ if self.obj => None,
                    _ => self
                        .fbx_smoothing
                        .get(mesh.element.typed_id as usize)
                        .and_then(Option::as_deref)
                        .map(Into::into),
                }
            } else {
                None
            };

        // Normals per wedge (mirrored): the file's, or calculated (also when the file has none);
        // then scaled as the mesh is and renormalized.
        let normals: Vec<[f32; 3]> = if !with_normals {
            Vec::new()
        } else if !need_calc_base_normals {
            wedges
                .iter()
                .map(|w| {
                    let n = offset.direction(mesh.vertex_normal[w.corner]);
                    [-n.x as f32, n.y as f32, n.z as f32]
                })
                .collect()
        } else {
            normals::calculate(
                &file_positions,
                &normals::Faces {
                    corners: &corners,
                    start: &face_start,
                },
                normals::Weighting::from_mode(settings.normal_calculation),
                normals::SmoothingSource::from_mode(settings.normal_smoothing_source),
                settings.normal_smoothing_angle,
                smoothing.as_deref(),
            )
        };
        let uv = |set: usize, w: &Wedge| -> [f32; 2] {
            uv_sets.get(set).map_or([0.0; 2], |s| {
                let v = s[w.corner];
                [v.x as f32, v.y as f32]
            })
        };
        // Tangents per wedge before the mesh's scale transform: the file's (with imported normals),
        // or MikkTSpace on the unscaled file positions and normals.
        let wedge_uv0: Vec<[f32; 2]> =
            if with_normals && settings.tangents == TangentMode::Calculate {
                wedges.iter().map(|w| uv(0, w)).collect()
            } else {
                Vec::new()
            };
        let tangents: Vec<[f32; 4]> = match settings.tangents {
            _ if !with_normals => Vec::new(),
            TangentMode::Import
                if settings.normals == NormalMode::Import
                    && mesh.vertex_normal.exists
                    && mesh.vertex_tangent.exists
                    && mesh.vertex_bitangent.exists =>
            {
                wedges
                    .iter()
                    .map(|w| {
                        let n = offset.direction(mesh.vertex_normal[w.corner]);
                        let t = offset.direction(mesh.vertex_tangent[w.corner]);
                        let b = offset.direction(mesh.vertex_bitangent[w.corner]);
                        // Handedness of the source frame, flipped by the mirror.
                        let cross = [
                            n.y * t.z - n.z * t.y,
                            n.z * t.x - n.x * t.z,
                            n.x * t.y - n.y * t.x,
                        ];
                        let dot = cross[0] * b.x + cross[1] * b.y + cross[2] * b.z;
                        let w = if dot < 0.0 { 1.0 } else { -1.0 };
                        [-t.x as f32, t.y as f32, t.z as f32, w]
                    })
                    .collect()
            }
            TangentMode::Calculate => {
                let wedge_positions: Vec<[f32; 3]> = corners
                    .iter()
                    .map(|&p| file_positions[p as usize])
                    .collect();
                tangent_space::face_tangents(&wedge_positions, &normals, &wedge_uv0, &face_start)
            }
            _ => Vec::new(),
        };
        // Bring positions, normals, and tangents into the scaled mesh space before vertex
        // splitting: robust normalization turns zero tangents (for example from degenerate UVs)
        // into (0, 1, 0) while preserving handedness, so matching wedges weld together.
        let positions: Vec<[f32; 3]> = points
            .iter()
            .map(|&v| self.position(vertices[v as usize]))
            .collect();
        let inverse_scale = [1.0 / self.scale; 3];
        let normals: Vec<[f32; 3]> = normals
            .into_iter()
            .map(|n| normals::transform_normal(n, inverse_scale))
            .collect();
        let forward_scale = [self.scale; 3];
        let tangents: Vec<[f32; 4]> = tangents
            .into_iter()
            .map(|t| {
                let dir = normals::transform_normal([t[0], t[1], t[2]], forward_scale);
                [dir[0], dir[1], dir[2], t[3]]
            })
            .collect();
        let with_tangents = !tangents.is_empty();

        // Vertices: each control point's first wedge makes its vertex; a later wedge reuses the
        // newest vertex of its control point with the same attributes, or makes one after them.
        // Points no face uses are left out, unless vertex optimization is off.
        let mut used = vec![
            if settings.keep_unused_vertices && !self.obj {
                0
            } else {
                u32::MAX
            };
            points.len()
        ];
        // An OBJ file's points belong to no mesh: one has those its group's faces name, also the
        // faces that give no triangle, and not those of other groups or of no face (lightmapuvs
        // Names/RepeatGroup and Names/UnusedPoints).
        if settings.keep_unused_vertices && self.obj {
            for &index in mesh.vertex_indices.iter() {
                used[welded[index as usize] as usize] = 0;
            }
        }
        let mut used_points = Vec::new();
        for &p in &corners {
            if used[p as usize] == u32::MAX {
                used[p as usize] = 0;
            }
        }
        for (p, slot) in used.iter_mut().enumerate() {
            if *slot == 0 {
                *slot = used_points.len() as u32;
                used_points.push(p);
            }
        }
        let count = used_points.len();
        // Each vertex's control point (shapes move control points), each corner's vertex.
        let mut control_points: Vec<u32> = used_points.iter().map(|&p| points[p]).collect();
        out.positions = used_points.iter().map(|&p| positions[p]).collect();
        if with_normals {
            out.normals = vec![[0.0; 3]; count];
        }
        if with_tangents {
            out.tangents = vec![[0.0; 4]; count];
        }
        for uvs in &mut out.uvs {
            *uvs = vec![[0.0; 2]; count];
        }
        if with_colors {
            out.colors = vec![[0.0; 4]; count];
        }
        if let Some(skin) = skin {
            out.bone_weights = control_points
                .iter()
                .map(|&v| bone_weight(skin, v as usize))
                .collect();
        }
        let color = |w: &Wedge| {
            let v = mesh.vertex_color[w.corner];
            [
                quantize_vertex_color_channel(v.x),
                quantize_vertex_color_channel(v.y),
                quantize_vertex_color_channel(v.z),
                quantize_vertex_color_channel(v.w),
            ]
        };
        let threshold = normals::split_threshold();
        let mut splitter = normals::Splitter::new(count);
        let mut vertex_wedge = vec![usize::MAX; count];
        for triangle in &triangles {
            // A baked handedness-reversing axis conversion turns each triangle before its
            // corners make vertices, so split vertices follow the turned order (measured,
            // tests/projects/modelaxis MaxZupBake).
            let order = if self.reverse_winding {
                [0, 2, 1]
            } else {
                [0, 1, 2]
            };
            for k in order {
                let i = triangle.wedges[k];
                let w = &wedges[i];
                let wedge_color = with_colors.then(|| color(w));
                let uv = |set: usize, w: &Wedge| match (set, triangle.uv2) {
                    (1, Some(uv2)) => uv2[k],
                    _ => uv(set, w),
                };
                let p = used[w.point as usize];
                let fill = |out: &mut ModelMesh, vertex_wedge: &mut [usize], v: usize| {
                    vertex_wedge[v] = i;
                    if with_normals {
                        out.normals[v] = normals[i];
                    }
                    if with_tangents {
                        out.tangents[v] = tangents[i];
                    }
                    for (set, uvs) in out.uvs.iter_mut().enumerate() {
                        uvs[v] = uv(set, w);
                    }
                    if let Some(c) = wedge_color {
                        out.colors[v] = c;
                    }
                };
                let same = |v: u32| {
                    let v = v as usize;
                    let close = |a: [f32; 2], b: [f32; 2]| {
                        let d = [a[0] - b[0], a[1] - b[1]];
                        d[1] * d[1] + d[0] * d[0] <= normals::UV_WELD
                    };
                    (!with_normals || normals::dot(out.normals[v], normals[i]) >= threshold)
                        && wedge_color.is_none_or(|c| out.colors[v] == c)
                        && out
                            .uvs
                            .iter()
                            .enumerate()
                            .all(|(set, uvs)| close(uvs[v], uv(set, w)))
                        && (!with_tangents || {
                            let (a, b) = (out.tangents[v], tangents[i]);
                            normals::dot([a[0], a[1], a[2]], [b[0], b[1], b[2]]) >= threshold
                                && (b[3] - a[3]).abs() <= normals::W_WELD
                        })
                };
                let vertex = if splitter.is_new(p) {
                    fill(&mut out, &mut vertex_wedge, p as usize);
                    splitter.add(p, p);
                    p
                } else if let Some(v) = splitter.find(p, same) {
                    v
                } else {
                    let v = out.positions.len() as u32;
                    out.positions.push(out.positions[p as usize]);
                    control_points.push(control_points[p as usize]);
                    vertex_wedge.push(usize::MAX);
                    if with_normals {
                        out.normals.push([0.0; 3]);
                    }
                    if with_tangents {
                        out.tangents.push([0.0; 4]);
                    }
                    for uvs in &mut out.uvs {
                        uvs.push([0.0; 2]);
                    }
                    if with_colors {
                        out.colors.push([0.0; 4]);
                    }
                    if skin.is_some() {
                        out.bone_weights.push(out.bone_weights[p as usize]);
                    }
                    fill(&mut out, &mut vertex_wedge, v as usize);
                    splitter.add(p, v);
                    v
                };
                out.submeshes[triangle.part].push(vertex);
            }
        }
        // A kept point without a face has default attributes: zero UVs and colours, and this
        // normal (measured, tests/projects/lightmapuvs; tangents are not measured).
        if with_normals {
            for p in 0..count as u32 {
                if splitter.is_new(p) {
                    out.normals[p as usize] = UNUSED_VERTEX_NORMAL;
                }
            }
        }
        if !channels.is_empty() {
            self.add_blend_shapes(
                mesh,
                offset,
                &channels,
                &mut out,
                &points,
                &control_points,
                &wedges,
                &corners,
                &file_positions,
                &normals,
                &wedge_uv0,
                &face_start,
                &vertex_wedge,
                smoothing.as_deref(),
                with_normals,
            );
        }
        if let Some(skin) = skin {
            // A bone whose rest pose is singular (a zero scale on it or an ancestor, also from
            // a clip's first frame) gets an all-zero bind pose (measured: tests/projects/modelaxis
            // Rigged GenericZeroRoot, LegacyRootVanish).
            out.bind_poses = skin
                .clusters
                .iter()
                .map(|c| {
                    let bone = c.bone_node.as_ref();
                    match bone.and_then(|b| self.node_index.get(&b.element.element_id)) {
                        Some(&b) if self.singular_rest_pose(b) => [0.0; 16],
                        _ => self.matrix(&offset.bind(&c.geometry_to_bone)),
                    }
                })
                .collect();
        }
        // Mesh optimization orders the finished mesh (measured: lightmapuvs, every model with
        // both flags, either and neither).
        if settings.optimize_polygon_order {
            mesh_order::order_polygons(&mut out.submeshes);
        }
        if settings.optimize_vertex_order {
            mesh_order::order_vertices(&mut out);
        }
        // The bounds hold every blend shape frame's positions too (measured,
        // tests/projects/modelaxis Skinned set).
        if let Some(first) = out.positions.first() {
            let (mut min, mut max) = (*first, *first);
            let shaped = out
                .blend_shapes
                .iter()
                .flat_map(|s| &s.frames)
                .flat_map(|f| out.positions.iter().zip(&f.vertices))
                .map(|(p, d)| [p[0] + d[0], p[1] + d[1], p[2] + d[2]]);
            for p in out.positions.iter().copied().chain(shaped) {
                for i in 0..3 {
                    min[i] = min[i].min(p[i]);
                    max[i] = max[i].max(p[i]);
                }
            }
            out.bounds_min = min;
            out.bounds_max = max;
        }
        Ok((out, materials, warning))
    }

    /// The mesh's faces in the importer's order: the file's, an OBJ's ordered by smoothing group
    /// (`obj_smoothing`).
    fn face_order(&self, mesh: &ufbx::Mesh) -> Vec<u32> {
        match self.obj_meshes.get(mesh.element.typed_id as usize) {
            Some(obj) if self.obj && !obj.groups.is_empty() => {
                obj_smoothing::face_order(&obj.groups)
            }
            _ => (0..mesh.faces.len() as u32).collect(),
        }
    }

    /// The control points in the importer's order: the file's, an OBJ's in the order the faces'
    /// corners first use them.
    fn control_point_order(&self, mesh: &ufbx::Mesh, faces: &[u32]) -> Vec<u32> {
        if !self.obj {
            return (0..mesh.vertices.len() as u32).collect();
        }
        let mut seen = vec![false; mesh.vertices.len()];
        let mut order = Vec::with_capacity(mesh.vertices.len());
        for &f in faces {
            let face = mesh.faces[f as usize];
            for c in face.index_begin..face.index_begin + face.num_indices {
                let v = mesh.vertex_indices[c as usize];
                if !std::mem::replace(&mut seen[v as usize], true) {
                    order.push(v);
                }
            }
        }
        order.extend((0..mesh.vertices.len() as u32).filter(|&v| !seen[v as usize]));
        order
    }

    /// UV2 per triangle corner from the lightmap unwrap of the whole mesh. Unity unwraps the
    /// mesh as it holds it after triangulation and welding: the control points in file order (an
    /// OBJ's in the order the faces' corners first use them) with each position kept once, or
    /// every point as its own without `weldVertices` (lightmapuvs NoWeld), the
    /// triangles in face order, each its own source polygon (inferred; checked by the unwrap
    /// against tests/projects/lightmapuvs).
    fn lightmap_uvs(
        &self,
        mesh: &ufbx::Mesh,
        faces: &[u32],
        vertices: &[ufbx::Vec3],
        uv0: Option<&ufbx::VertexVec2>,
        settings: &SecondaryUvSettings,
        welded: &[u32],
    ) -> Result<LightmapUvs, lightmap_uv::Failure> {
        let points = self.control_point_order(mesh, faces);
        // Equal positions weld to the first (compared as floats: -0 and 0 weld); without
        // `weldVertices` every point stays its own.
        let mut index = vec![0u32; mesh.vertices.len()];
        let mut positions: Vec<[f32; 3]> = Vec::with_capacity(points.len());
        let mut first: HashMap<[u32; 3], u32> = HashMap::new();
        for &v in &points {
            let p = self.position(vertices[v as usize]);
            let mut own = || {
                positions.push(p);
                positions.len() as u32 - 1
            };
            index[v as usize] = if self.settings.weld_vertices {
                *first
                    .entry(p.map(|c| (c + 0.0).to_bits()))
                    .or_insert_with(own)
            } else {
                own()
            };
        }
        let mut triangles = Vec::new();
        let mut uvs = Vec::new();
        let mut first = vec![0; mesh.faces.len()];
        for &f in faces {
            let face = mesh.faces[f as usize];
            first[f as usize] = triangles.len();
            // The mesh's own triangles (over its welded points), numbered as `build_mesh` does.
            let pieces = face_pieces(mesh, vertices, face, |c| {
                welded[mesh.vertex_indices[c as usize] as usize]
            })
            .map_err(|e| e.to_string())?;
            let quad = pieces.quad.map(|[a, b, c, d]| [[a, b, c], [a, c, d]]);
            for t in quad.iter().flatten().chain(&pieces.triangles) {
                triangles
                    .push([0, 1, 2].map(|k| index[mesh.vertex_indices[t[k] as usize] as usize]));
                if let Some(uv) = uv0 {
                    uvs.push([0, 1, 2].map(|k| {
                        let v = uv[t[k] as usize];
                        [v.x as f32, v.y as f32]
                    }));
                }
            }
        }
        // Unused control points are dropped, in order.
        let mut used = vec![u32::MAX; positions.len()];
        let mut kept = Vec::with_capacity(positions.len());
        for t in &triangles {
            for &v in t {
                used[v as usize] = 0;
            }
        }
        for (v, slot) in used.iter_mut().enumerate() {
            if *slot == 0 {
                *slot = kept.len() as u32;
                kept.push(positions[v]);
            }
        }
        for t in &mut triangles {
            *t = t.map(|v| used[v as usize]);
        }
        let positions = kept;
        let polygons: Vec<u32> = (0..triangles.len() as u32).collect();
        let input = lightmap_uv::UnwrapInput {
            positions: &positions,
            triangles: &triangles,
            polygons: &polygons,
            uvs: uv0.map(|_| &uvs[..]),
            sort: EditorSort::LibStdCxx,
        };
        let uvs = lightmap_uv::generate(&input, settings)?;
        Ok(LightmapUvs { first, uvs })
    }

    /// The mesh's blend shapes: per frame the control points' offsets for each vertex, the
    /// normals' change (the file's, or calculated via [`normals::calculate_for_shape`]) and the
    /// tangents' (MikkTSpace on the shaped mesh when the frame has normals).
    #[allow(clippy::too_many_arguments)]
    fn add_blend_shapes(
        &self,
        mesh: &ufbx::Mesh,
        offset: &pivots::GeometryOffset,
        channels: &[&ufbx::BlendChannel],
        out: &mut ModelMesh,
        points: &[u32],
        control_points: &[u32],
        wedges: &[Wedge],
        corners: &[u32],
        file_positions: &[[f32; 3]],
        base_wedge_normals: &[[f32; 3]],
        wedge_uv0: &[[f32; 2]],
        face_start: &[u32],
        vertex_wedge: &[usize],
        smoothing: Option<&[u32]>,
        with_normals: bool,
    ) {
        let settings = self.settings;
        let use_face_tangents =
            settings.tangents == TangentMode::Calculate && !wedge_uv0.is_empty();
        let uv0 = if !use_face_tangents && !out.tangents.is_empty() {
            out.uvs.first().cloned().unwrap_or_default()
        } else {
            Vec::new()
        };
        let base_tangents = if !use_face_tangents
            && !out.tangents.is_empty()
            && with_normals
            && settings.blend_shape_normals != NormalMode::None
        {
            tangent_space::mikk_tangents(&out.positions, &out.normals, &uv0, &out.submeshes)
        } else {
            Vec::new()
        };
        let inverse_scale = [1.0 / self.scale; 3];
        let forward_scale = [self.scale; 3];
        for channel in channels {
            let mut frames = Vec::new();
            for key in channel.keyframes.iter() {
                let shape = &key.shape;
                let mut offsets = vec![[0f64; 3]; mesh.num_vertices];
                let mut normal_offsets = vec![[0f64; 3]; mesh.num_vertices];
                for (i, &v) in shape.offset_vertices.iter().enumerate() {
                    if let Some(&o) = shape.position_offsets.get(i)
                        && let Some(slot) = offsets.get_mut(v as usize)
                    {
                        let o = offset.delta(o);
                        *slot = [o.x, o.y, o.z];
                    }
                    if let Some(&n) = shape.normal_offsets.get(i)
                        && let Some(slot) = normal_offsets.get_mut(v as usize)
                    {
                        let n = offset.direction(n);
                        *slot = [n.x, n.y, n.z];
                    }
                }
                let to_unity = |o: [f64; 3]| {
                    self.position(ufbx::Vec3 {
                        x: o[0],
                        y: o[1],
                        z: o[2],
                    })
                };
                let vertices: Vec<[f32; 3]> = control_points
                    .iter()
                    .map(|&cp| to_unity(offsets[cp as usize]))
                    .collect();
                let mut shaped_file_positions: Vec<[f32; 3]> = Vec::new();
                let mut shaped_wedge_normals: Vec<[f32; 3]> = Vec::new();
                let normals: Vec<[f32; 3]> = match settings.blend_shape_normals {
                    _ if !with_normals => Vec::new(),
                    NormalMode::None => Vec::new(),
                    NormalMode::Import => {
                        shaped_wedge_normals = wedges
                            .iter()
                            .enumerate()
                            .map(|(i, w)| {
                                let base_n = base_wedge_normals[i];
                                let dn = normal_offsets[mesh.vertex_indices[w.corner] as usize];
                                normals::normalize_robust([
                                    base_n[0] - dn[0] as f32,
                                    base_n[1] + dn[1] as f32,
                                    base_n[2] + dn[2] as f32,
                                ])
                            })
                            .collect();
                        wedge_normal_deltas(
                            &shaped_wedge_normals,
                            vertex_wedge,
                            &out.normals,
                            inverse_scale,
                        )
                    }
                    NormalMode::Calculate => {
                        shaped_file_positions = points
                            .iter()
                            .zip(file_positions)
                            .map(|(&cp, &base_p)| {
                                let o = offsets[cp as usize];
                                [
                                    base_p[0] - o[0] as f32,
                                    base_p[1] + o[1] as f32,
                                    base_p[2] + o[2] as f32,
                                ]
                            })
                            .collect();
                        shaped_wedge_normals = normals::calculate_for_shape(
                            &shaped_file_positions,
                            file_positions,
                            &normals::Faces {
                                corners,
                                start: face_start,
                            },
                            normals::Weighting::from_mode(settings.normal_calculation),
                            normals::SmoothingSource::from_mode(settings.normal_smoothing_source),
                            settings.normal_smoothing_angle,
                            smoothing,
                        );
                        wedge_normal_deltas(
                            &shaped_wedge_normals,
                            vertex_wedge,
                            &out.normals,
                            inverse_scale,
                        )
                    }
                };
                // Blend shape tangents are computed only when the frame has normals (matches
                // Unity 6000.0.71f1, tests/projects/modelbakeaxis). For calculated tangents,
                // run MikkTSpace on the unsplit faces before vertex splitting, matching base
                // mesh tangent calculation.
                let tangents = if out.tangents.is_empty() || normals.is_empty() {
                    Vec::new()
                } else if use_face_tangents {
                    let shaped_positions: Vec<[f32; 3]> = if !shaped_file_positions.is_empty() {
                        corners
                            .iter()
                            .map(|&p| shaped_file_positions[p as usize])
                            .collect()
                    } else {
                        wedges
                            .iter()
                            .map(|w| {
                                let base_p = file_positions[w.point as usize];
                                let o = offsets[mesh.vertex_indices[w.corner] as usize];
                                [
                                    base_p[0] - o[0] as f32,
                                    base_p[1] + o[1] as f32,
                                    base_p[2] + o[2] as f32,
                                ]
                            })
                            .collect()
                    };
                    let shaped = tangent_space::face_tangents(
                        &shaped_positions,
                        &shaped_wedge_normals,
                        wedge_uv0,
                        face_start,
                    );
                    (0..out.positions.len())
                        .map(|v| {
                            let wi = vertex_wedge[v];
                            if wi == usize::MAX {
                                return [0.0; 3];
                            }
                            let t = shaped[wi];
                            let dir = normals::transform_normal([t[0], t[1], t[2]], forward_scale);
                            let b = out.tangents[v];
                            [dir[0] - b[0], dir[1] - b[1], dir[2] - b[2]]
                        })
                        .collect()
                } else {
                    let positions: Vec<[f32; 3]> = out
                        .positions
                        .iter()
                        .zip(&vertices)
                        .map(|(p, d)| [p[0] + d[0], p[1] + d[1], p[2] + d[2]])
                        .collect();
                    let shaped_normals: Vec<[f32; 3]> = out
                        .normals
                        .iter()
                        .enumerate()
                        .map(|(i, n)| {
                            let d = normals.get(i).copied().unwrap_or([0.0; 3]);
                            let v = [n[0] + d[0], n[1] + d[1], n[2] + d[2]];
                            let l = (v[0] * v[0] + v[1] * v[1] + v[2] * v[2]).sqrt().max(1e-20);
                            [v[0] / l, v[1] / l, v[2] / l]
                        })
                        .collect();
                    let shaped = tangent_space::mikk_tangents(
                        &positions,
                        &shaped_normals,
                        &uv0,
                        &out.submeshes,
                    );
                    shaped
                        .iter()
                        .zip(&base_tangents)
                        .map(|(t, b)| [t[0] - b[0], t[1] - b[1], t[2] - b[2]])
                        .collect()
                };
                frames.push(ModelBlendFrame {
                    weight: (key.target_weight * 100.0) as f32,
                    vertices,
                    normals,
                    tangents,
                });
            }
            out.blend_shapes.push(ModelBlendShape {
                name: channel.element.name.to_string(),
                frames,
            });
        }
    }

    /// The blend channels of a mesh that have frames, when blend shapes are imported.
    fn blend_channels(&self, mesh: &'a ufbx::Mesh) -> Vec<&'a ufbx::BlendChannel> {
        if !self.settings.import_blend_shapes {
            return Vec::new();
        }
        mesh.blend_deformers
            .iter()
            .flat_map(|d| d.channels.iter())
            .filter(|c| !c.keyframes.is_empty())
            .map(|c| c.as_ref())
            .collect()
    }

    /// An affine ufbx matrix in Unity's space (mirrored on X, translation scaled), column-major.
    /// The node's rest-pose world matrix has no inverse: a scale component of it or an ancestor
    /// is zero (a hierarchy of translations, rotations and scales is singular only so).
    fn singular_rest_pose(&self, index: u32) -> bool {
        let mut at = Some(index);
        while let Some(i) = at {
            let node = &self.model.nodes[i as usize];
            if node
                .scale
                .iter()
                .any(|&s| f64::from(s).abs() < f64::MIN_POSITIVE)
            {
                return true;
            }
            at = node.parent;
        }
        false
    }

    fn matrix(&self, m: &ufbx::Matrix) -> [f32; 16] {
        let s = self.scale as f64;
        // F·M·F with F = diag(-1, 1, 1): entries mixing x with y/z change sign.
        [
            m.m00,
            -m.m10,
            -m.m20,
            0.0, //
            -m.m01,
            m.m11,
            m.m21,
            0.0, //
            -m.m02,
            m.m12,
            m.m22,
            0.0, //
            -m.m03 * s,
            m.m13 * s,
            m.m23 * s,
            1.0,
        ]
        .map(|v| v as f32)
    }
}

/// One entry of the meta's `clipAnimations`, or a whole take.
struct ClipRange {
    name: String,
    take: String,
    internal_id: Option<i64>,
    /// Frames on the take's timeline.
    first: f64,
    last: f64,
    wrap_mode: i32,
    loop_time: bool,
    loop_blend: bool,
    cycle_offset: f32,
    has_additive_reference: bool,
    additive_frame: Option<f64>,
    /// Times normalized to the clip's length, as the importer stores them.
    events: Vec<ClipEvent>,
    /// Times normalized to the clip's length.
    parameters: Vec<ParameterCurve>,
    mask: ClipMask,
    /// The parts of the humanoid body `bodyMask` turns off (see [`ModelClip::human_parts_off`]).
    body_parts_off: u16,
    settings: ClipSettings,
    preview: bool,
}

impl ClipRange {
    fn take(name: &str, first: f64, last: f64) -> Self {
        Self {
            name: name.to_string(),
            take: name.to_string(),
            internal_id: None,
            first,
            last,
            wrap_mode: 0,
            loop_time: false,
            loop_blend: false,
            cycle_offset: 0.0,
            has_additive_reference: false,
            additive_frame: None,
            events: Vec::new(),
            parameters: Vec::new(),
            mask: ClipMask::None,
            body_parts_off: 0,
            settings: ClipSettings::default(),
            preview: false,
        }
    }

    fn read(item: &Value) -> Self {
        let name = item
            .get("name")
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string();
        let flag = |key: &str, default: bool| boolean(item, key).unwrap_or(default);
        let defaults = ClipSettings::default();
        let mask = match int(item, "maskType").unwrap_or(3) {
            0 => ClipMask::Paths(
                item.get("transformMask")
                    .and_then(Value::as_seq)
                    .unwrap_or_default()
                    .iter()
                    .map(|e| {
                        (
                            e.get("path")
                                .and_then(Value::as_str)
                                .unwrap_or_default()
                                .to_string(),
                            float(e, "weight").unwrap_or(1.0),
                        )
                    })
                    .collect(),
            ),
            1 => {
                let source = item.get("maskSource");
                let guid = source.and_then(|s| s.get("guid")).and_then(Value::as_str);
                match guid {
                    Some(guid) => ClipMask::Asset {
                        guid: guid.to_string(),
                        file_id: source.and_then(|s| int(s, "fileID")).unwrap_or(0),
                    },
                    None => ClipMask::None,
                }
            }
            _ => ClipMask::None,
        };
        Self {
            take: item
                .get("takeName")
                .and_then(Value::as_str)
                .map_or_else(|| name.clone(), str::to_string),
            internal_id: int(item, "internalID").filter(|&id| id != 0),
            first: float(item, "firstFrame").unwrap_or(0.0) as f64,
            last: float(item, "lastFrame").unwrap_or(0.0) as f64,
            wrap_mode: int(item, "wrapMode").unwrap_or(0) as i32,
            loop_time: flag("loopTime", false),
            loop_blend: flag("loopBlend", false),
            cycle_offset: float(item, "cycleOffset").unwrap_or(0.0),
            has_additive_reference: flag("hasAdditiveReferencePose", false),
            additive_frame: float(item, "additiveReferencePoseFrame").map(f64::from),
            events: item
                .get("events")
                .and_then(Value::as_seq)
                .unwrap_or_default()
                .iter()
                .map(|e| ClipEvent {
                    time: float(e, "time").unwrap_or(0.0),
                    function_name: e
                        .get("functionName")
                        .and_then(Value::as_str)
                        .unwrap_or_default()
                        .to_string(),
                    data: e
                        .get("data")
                        .and_then(Value::as_str)
                        .unwrap_or_default()
                        .to_string(),
                    float_parameter: float(e, "floatParameter").unwrap_or(0.0),
                    int_parameter: int(e, "intParameter").unwrap_or(0) as i32,
                    message_options: int(e, "messageOptions").unwrap_or(0) as i32,
                })
                .collect(),
            parameters: item
                .get("curves")
                .and_then(Value::as_seq)
                .unwrap_or_default()
                .iter()
                .map(|c| {
                    let curve = c.get("curve");
                    let keys = curve
                        .and_then(|v| v.get("curve"))
                        .and_then(Value::as_seq)
                        .unwrap_or_default();
                    ParameterCurve {
                        name: c
                            .get("name")
                            .and_then(Value::as_str)
                            .unwrap_or_default()
                            .to_string(),
                        keys: keys
                            .iter()
                            .map(|k| CurveKey {
                                time: float(k, "time").unwrap_or(0.0),
                                value: float(k, "value").unwrap_or(0.0),
                                in_slope: float(k, "inSlope").unwrap_or(0.0),
                                out_slope: float(k, "outSlope").unwrap_or(0.0),
                                tangent_mode: int(k, "tangentMode").unwrap_or(0) as i32,
                                weighted_mode: int(k, "weightedMode").unwrap_or(0) as i32,
                                in_weight: float(k, "inWeight").unwrap_or(1.0 / 3.0),
                                out_weight: float(k, "outWeight").unwrap_or(1.0 / 3.0),
                            })
                            .collect(),
                        pre_infinity: curve.and_then(|v| int(v, "preInfinity")).unwrap_or(2) as i32,
                        post_infinity: curve.and_then(|v| int(v, "postInfinity")).unwrap_or(2)
                            as i32,
                    }
                })
                .collect(),
            mask,
            body_parts_off: body_parts_off(item.get("bodyMask").and_then(Value::as_str)),
            settings: ClipSettings {
                mirror: flag("mirror", defaults.mirror),
                orientation_offset_y: float(item, "orientationOffsetY").unwrap_or(0.0),
                level: float(item, "level").unwrap_or(0.0),
                loop_blend_orientation: flag("loopBlendOrientation", false),
                loop_blend_position_y: flag("loopBlendPositionY", false),
                loop_blend_position_xz: flag("loopBlendPositionXZ", false),
                keep_original_orientation: flag("keepOriginalOrientation", false),
                keep_original_position_y: flag("keepOriginalPositionY", true),
                keep_original_position_xz: flag("keepOriginalPositionXZ", false),
                height_from_feet: flag("heightFromFeet", false),
            },
            name,
            preview: false,
        }
    }
}

impl ClipMask {
    /// Whether the curves of the transform at `path` stay. Listed with weight 0, or not listed
    /// when the mask lists any, the curves go. An asset mask is applied where the model's documents
    /// are made (it is another asset); here it keeps everything.
    pub fn keeps(&self, path: &str) -> bool {
        match self {
            ClipMask::Paths(paths) => mask_keeps(paths, path),
            ClipMask::None | ClipMask::Asset { .. } => true,
        }
    }
}

/// The parts of the humanoid body a clip's `bodyMask` turns off, one bit per part (see
/// [`ModelClip::human_parts_off`]): the meta's string of thirteen 32-bit values, one per part,
/// low byte first, a part off when its value is zero. A missing or malformed mask turns none off.
fn body_parts_off(mask: Option<&str>) -> u16 {
    /// The parts of the humanoid body (AvatarMaskBodyPart.LastBodyPart).
    const PARTS: usize = 13;
    let Some(mask) = mask.filter(|m| m.len() % 8 == 0 && m.bytes().all(|b| b.is_ascii_hexdigit()))
    else {
        return 0;
    };
    mask.as_bytes()
        .chunks(8)
        .take(PARTS)
        .enumerate()
        .filter(|(_, part)| part.iter().all(|&digit| digit == b'0'))
        .fold(0, |off, (i, _)| off | 1 << i)
}

/// The paths of [`ModelClip::human_transforms`] an asset mask's transform list leaves on (all
/// of them without one).
pub fn human_transforms_kept(listed: &[String], mask: Option<&[(String, f32)]>) -> Vec<String> {
    listed
        .iter()
        .filter(|path| mask.is_none_or(|mask| mask_keeps(mask, path)))
        .cloned()
        .collect()
}

/// An AvatarMask's transform list: a path stays when listed with a weight above one half, or
/// when the list is empty.
pub fn mask_keeps(paths: &[(String, f32)], path: &str) -> bool {
    paths.is_empty() || paths.iter().any(|(p, w)| p == path && *w > 0.5)
}

/// A take as its clips use it: the span from [`take_span`], ending at the span's end or at the
/// last key of the curves that overlap it, whichever is earlier. A curve with a single keyframe
/// at `t` spans `[t, t + 1/fps]` (one frame at the scene's frame rate), matching Unity 6000.0.71f1.
#[derive(Clone, Copy)]
struct Take<'a> {
    stack: &'a ufbx::AnimStack,
    begin: f64,
    /// End of the take's curves (used for `__preview__` clips and clamping `clipAnimations`).
    end: f64,
    /// End of the default clip generated when `clipAnimations` is empty (`begin` when the take's
    /// own span has zero duration, else `end`).
    default_end: f64,
    /// No curve has keys inside the span: the take's clips have no curves.
    empty: bool,
}

impl<'a> Take<'a> {
    /// The importer keeps a property's keys where they overlap the span, so the take ends at the
    /// span's end or the last key of the overlapping curves, whichever is earlier; keys all
    /// outside leave the clip empty, and a take without keys makes no clip (matches the Unity
    /// 6000.0.71f1 Editor, tests/projects/modelimport `smoothing.py` takes, TakeTwoLayers: the
    /// span's fallback reads the last layer, the end counts the curves of every layer).
    /// A single-keyframe curve overlapping the span extends by one frame (`1 / fps`), so both
    /// preview clips and non-zero clip ranges (from the take span or `clipAnimations`) receive
    /// a 1-frame constant clip while a zero-duration take without `clipAnimations` produces a
    /// 0-frame empty default clip.
    fn new(scene: &ufbx::Scene, stack: &'a ufbx::AnimStack) -> Option<Self> {
        let (begin, span_end) = take_span(scene, stack);
        let fps = if scene.settings.frames_per_second > 0.0 {
            scene.settings.frames_per_second
        } else {
            30.0
        };
        let frame = 1.0 / fps;
        let mut elements = node_elements(scene);
        elements.extend(scene.blend_channels.iter().map(|c| c.element.element_id));
        let mut keyed = false;
        let mut last: Option<f64> = None;
        let curves = stack
            .layers
            .iter()
            .flat_map(|layer| layer.anim_props.iter())
            .filter(|prop| elements.contains(&prop.element.element_id))
            .flat_map(|prop| prop.anim_value.curves.iter().flatten());
        for curve in curves {
            let (first, raw_last, extended_last) = match curve.keyframes.as_ref() {
                [first, .., last] => (first.time, last.time, last.time),
                [only] => (only.time, only.time, only.time + frame),
                [] => continue,
            };
            keyed = true;
            if first <= span_end && begin <= raw_last {
                last = Some(last.map_or(extended_last, |l: f64| l.max(extended_last)));
            }
        }
        keyed.then(|| {
            let zero_span = span_end <= begin;
            let end = match last {
                None => begin,
                Some(l) if zero_span => l.min(begin + frame),
                Some(l) => l.min(span_end),
            };
            Self {
                stack,
                begin,
                end,
                default_end: if zero_span { begin } else { end },
                empty: last.is_none(),
            }
        })
    }
}

/// The scene's nodes and their attributes (cameras, lights, meshes, ...).
fn node_elements(scene: &ufbx::Scene) -> HashSet<u32> {
    scene
        .nodes
        .iter()
        .flat_map(|n| {
            std::iter::once(n.element.element_id).chain(n.all_attribs.iter().map(|a| a.element_id))
        })
        .collect()
}

/// A take's time span in seconds as the importer reads it (matches the Unity 6000.0.71f1 Editor,
/// tests/projects/modelimport `smoothing.py` takes): the stack's `LocalStart` and `LocalStop`
/// (0 where missing; `ReferenceStart`/`ReferenceStop` are not used), earlier first. A span shorter
/// than [`MIN_TAKE_SPAN`] is replaced by the keys of the stack's last layer on the scene's nodes and
/// their attributes (curves of two keys or more); without such keys it stays as it is.
fn take_span(scene: &ufbx::Scene, stack: &ufbx::AnimStack) -> (f64, f64) {
    let second = scene.metadata.ktime_second.max(1) as f64;
    let time = |name: &str| {
        stack
            .element
            .props
            .find_prop(name)
            .map_or(0.0, |p| p.value_int as f64 / second)
    };
    let (a, b) = (time("LocalStart"), time("LocalStop"));
    let span = (a.min(b), a.max(b));
    if span.1 - span.0 >= MIN_TAKE_SPAN {
        return span;
    }
    let Some(layer) = stack.layers.last() else {
        return span;
    };
    let animated = node_elements(scene);
    let mut keys = (f64::INFINITY, f64::NEG_INFINITY);
    for prop in layer.anim_props.iter() {
        if !animated.contains(&prop.element.element_id) {
            continue;
        }
        for curve in prop.anim_value.curves.iter().flatten() {
            if let [first, .., last] = curve.keyframes.as_ref() {
                keys = (keys.0.min(first.time), keys.1.max(last.time));
            }
        }
    }
    if keys.0 <= keys.1 { keys } else { span }
}

/// Spans shorter than this (single precision's epsilon, in seconds) fall back to the keys.
const MIN_TAKE_SPAN: f64 = f32::EPSILON as f64;

/// The times a clip is resampled at: its start, every frame of the take after it, and its end
/// (a range from frame 4.5 has keys at 4.5, 5, 6, ...; measured, tests/projects/modelclips).
fn frame_times(start: f64, end: f64, fps: f64) -> Vec<f64> {
    let mut times = vec![start];
    let first = whole_frame(start, fps) + 1;
    times.extend(
        (first..)
            .map(|frame| frame as f64 / fps)
            .take_while(|&t| t < end - FRAME_EPSILON),
    );
    if end > start + FRAME_EPSILON {
        times.push(end);
    }
    times
}

/// How close a time must be to a whole frame to count as on it: in frames for a frame count
/// (`time * fps`), and the same margin in seconds where [`frame_times`] compares times.
const FRAME_EPSILON: f64 = 1e-6;

/// The last whole frame at or before `time` (a time within [`FRAME_EPSILON`] below a frame
/// counts as on it).
fn whole_frame(time: f64, fps: f64) -> i64 {
    (time * fps + FRAME_EPSILON).floor() as i64
}

/// A resampled key's time on its take, in single precision: a whole frame of the take is that
/// frame's number times one frame's length, other times (a range that starts or ends between
/// frames) the time itself. The importer reduces a clip's curves on these times and then moves
/// every key by the clip's start, `key - start` in single precision ([`NodeCurves::shift`],
/// [`curves::shift_keys`]): matches the Unity 6000.0.71f1 Editor's key times, tests/projects/modelaxis
/// Reduced at 30, 60 and 120 frames a second (three seconds at 30 give 3.0000002),
/// tests/projects/modelclips `Beyond` (frames 40 to 48 at 24 fps: its first key is 1.1920929E-07)
/// and `curvekeys.Shapes*` (frames 1 to 31 at 30 fps: 0.0333333351, 0.06666668, ...,
/// 1.00000012, and the keys Keyframe Reduction keeps at Position Errors of 101% and 102%).
/// A Humanoid clip's transform keys are measured only through its converted curves
/// (tests/projects/humanoid, humanfirstpose, modelclips `HumanLate`). Unmeasured: frame rates whose
/// single-precision frame length is below the true one (25 and 50 a second), where a clip that
/// starts on some frames gets a first key a step below 0.
fn take_key_time(time: f64, fps: f64) -> f32 {
    let frames = time * fps;
    if (frames - frames.round()).abs() < FRAME_EPSILON {
        frames.round() as f32 * (1.0 / fps as f32)
    } else {
        time as f32
    }
}

/// A node's rotation (`x, y, z, w`, Unity's axes) in a take at `time`, with the sign ufbx
/// gives it.
fn take_rotation(
    anim: &ufbx::Anim,
    node: &ufbx::Node,
    time: f64,
    baked_axes: Option<axes::StaticAxes>,
    collapse_zero_scale: bool,
) -> [f32; 4] {
    let t = ufbx::evaluate_transform(anim, node, time);
    let q = if collapse_zero_scale && is_zero_scale(t.scale) {
        [0.0, 0.0, 0.0, 1.0]
    } else {
        unity_rotation(t.rotation)
    };
    match baked_axes {
        Some(conv) => axes::normalize_quat(conv.baked_rotation(q)),
        None => q,
    }
}

/// Whether `node` has at least one keyed `Lcl Translation`, `Lcl Rotation`, or `Lcl Scaling`
/// curve in `stack`.
fn stack_has_trs_keys(stack: &ufbx::AnimStack, node: &ufbx::Node) -> bool {
    for layer in stack.layers.iter() {
        for prop in ["Lcl Translation", "Lcl Rotation", "Lcl Scaling"] {
            if let Some(anim_prop) = ufbx::find_anim_prop(layer, &node.element, prop)
                && anim_prop
                    .anim_value
                    .curves
                    .iter()
                    .any(|c| c.as_deref().is_some_and(|c| !c.keyframes.is_empty()))
            {
                return true;
            }
        }
    }
    false
}

/// Whether all three scale components are within 1e-6 of zero (a singular zero linear matrix).
fn is_zero_scale(s: ufbx::Vec3) -> bool {
    s.x.abs() <= 1e-6 && s.y.abs() <= 1e-6 && s.z.abs() <= 1e-6
}

/// Applies Unity 6000.0.71f1's zero-scale pivot/rotation-order conversion behavior:
/// unkeyed nodes replace near-zero rest scale components (`|s| <= 1e-6`) with `1.0`;
/// nodes with keyed TRS curves keep the unclamped scale and collapse rotation to identity
/// when all three scale components are zero (`tests/projects/modelbakeaxis`).
fn apply_pivot_zero_scale(
    stack_keyed: bool,
    source_scale: ufbx::Vec3,
    rotation: &mut [f32; 4],
    scale: &mut [f32; 3],
) {
    if stack_keyed {
        if is_zero_scale(source_scale) {
            *rotation = [0.0, 0.0, 0.0, 1.0];
        }
    } else {
        for value in scale.iter_mut() {
            if value.abs() <= 1e-6 {
                *value = 1.0;
            }
        }
    }
}

/// Transforms per-wedge shaped normals by `inverse_scale` and subtracts `base_normals` per split
/// output vertex.
fn wedge_normal_deltas(
    shaped_wedge_normals: &[[f32; 3]],
    vertex_wedge: &[usize],
    base_normals: &[[f32; 3]],
    inverse_scale: [f32; 3],
) -> Vec<[f32; 3]> {
    let mut deltas = vec![[0f32; 3]; base_normals.len()];
    for (v, &wi) in vertex_wedge.iter().enumerate() {
        if wi == usize::MAX {
            continue;
        }
        let sn = normals::transform_normal(shaped_wedge_normals[wi], inverse_scale);
        let base_normal = base_normals[v];
        deltas[v] = [
            sn[0] - base_normal[0],
            sn[1] - base_normal[1],
            sn[2] - base_normal[2],
        ];
    }
    deltas
}

/// A ufbx rotation in Unity's axes (the X reflection), with the sign ufbx gives it.
fn unity_rotation(q: ufbx::Quat) -> [f32; 4] {
    [q.x as f32, -q.y as f32, -q.z as f32, q.w as f32]
}

fn dot(a: [f32; 4], b: [f32; 4]) -> f32 {
    (0..4).map(|c| a[c] * b[c]).sum()
}

/// The signs of one node's rotations along a take, as the Editor's model importer has them:
/// the rotation at the take's start takes [`importer_sign`], and each frame after it lies in
/// the hemisphere of the frame before, so a clip that starts later in the take starts with the
/// sign the take has reached there, not with the sign its own first rotation would take.
/// Matches the Unity 6000.0.71f1 Editor, tests/projects/modelclips: `clip.Rig.Beyond`, a range
/// from frame 40 of a take whose `Spin` node has turned past half a turn by then, starts with
/// a negative w and a negative y and z, where its own matrix's sign would have them positive;
/// the clips from the take's start (`clip.HumanTwistGeneric.Scene`) start with
/// [`importer_sign`]. A turn of half a revolution or more between two frames is unmeasured,
/// as is a range that starts before its take (it takes the take's first frame's hemisphere).
#[derive(Default)]
struct TakeSigns {
    /// Per frame of [`frame_times`] from the take's start: whether the rotation there is the
    /// negation of [`take_rotation`]'s.
    negated: Vec<bool>,
    /// The signed rotation at the last of those frames.
    last: [f32; 4],
}

impl TakeSigns {
    /// The time of frame `k` after the take's start, as [`frame_times`] has them: the start
    /// itself, then whole frames.
    fn frame_time(begin: f64, fps: f64, k: usize) -> f64 {
        if k == 0 {
            begin
        } else {
            (whole_frame(begin, fps) + k as i64) as f64 / fps
        }
    }

    /// The node's rotation at `time`, with the take's sign there. A time before the take's
    /// start takes the hemisphere of the take's first frame (unmeasured).
    fn at(
        &mut self,
        anim: &ufbx::Anim,
        node: &ufbx::Node,
        begin: f64,
        time: f64,
        fps: f64,
        baked_axes: Option<axes::StaticAxes>,
        collapse_zero_scale: bool,
    ) -> [f32; 4] {
        let towards = |q: [f32; 4], previous: [f32; 4]| {
            if dot(q, previous) < 0.0 {
                q.map(|v| -v)
            } else {
                q
            }
        };
        if self.negated.is_empty() {
            let raw = take_rotation(anim, node, begin, baked_axes, collapse_zero_scale);
            self.last = importer_sign(raw);
            self.negated.push(self.last != raw);
        }
        // The last frame at or before `time`.
        let frame = (whole_frame(time, fps) - whole_frame(begin, fps)).max(0) as usize;
        while self.negated.len() <= frame {
            let raw = take_rotation(
                anim,
                node,
                Self::frame_time(begin, fps, self.negated.len()),
                baked_axes,
                collapse_zero_scale,
            );
            self.last = towards(raw, self.last);
            self.negated.push(self.last != raw);
        }
        let raw = take_rotation(
            anim,
            node,
            Self::frame_time(begin, fps, frame),
            baked_axes,
            collapse_zero_scale,
        );
        let signed = if self.negated[frame] {
            raw.map(|v| -v)
        } else {
            raw
        };
        towards(
            take_rotation(anim, node, time, baked_axes, collapse_zero_scale),
            signed,
        )
    }
}

/// A rotation (`x, y, z, w`) with the sign the Editor's model importer gives a node's final
/// rotation and its rotation at the start of a take: the sign a rotation matrix gives its quaternion, w
/// positive while the matrix's trace is not negative (|w| at least 1/2), else the component of the
/// largest diagonal element positive. Matches the Unity 6000.0.71f1 Editor,
/// tests/projects/modelclips `nodes.HumanTwistGeneric` and the rotation curves of
/// `clip.HumanTwistGeneric.Scene` (a Generic import: 20 node rotations and 19 curves, four of
/// each with a negative w). The Humanoid clip conversion applies the same rule to what it
/// samples (managed `HumanClipImport.ImporterSign`). Legacy imports take it too
/// (`nodes.HumanTwistLegacy`, `clip.HumanTwistLegacy.Scene`), and so do the nodes of a static
/// model whose axes are converted, after the conversion (`nodes.AxisSigned/*`, modelaxis' Signed
/// set). On a tie x decides against y or z and z against y (the root of `AxisSigned/U2S1B0H0`,
/// whose y and z elements are equal, takes z positive); a trace of exactly zero takes w positive
/// (`nodes.AxisTies/*`: the axis conversions of all 48 axis systems an FBX file can name, among
/// them half turns about the diagonals of two axes and turns of a third about the diagonals of
/// all three; recorded with the macOS Editor). The MotionQ curves of a root node keep the sign
/// of their product (unmeasured). A rotation that is zero or not a number stays as it is.
fn importer_sign(q: [f32; 4]) -> [f32; 4] {
    let [x, y, z, w] = q;
    let (xx, yy, zz) = (x * x, y * y, z * z);
    // The diagonal of the rotation's matrix, scaled by the squared length.
    let n = xx + yy + zz + w * w;
    let (m00, m11, m22) = (
        n - 2.0 * (yy + zz),
        n - 2.0 * (xx + zz),
        n - 2.0 * (xx + yy),
    );
    let deciding = if m00 + m11 + m22 >= 0.0 {
        w
    } else if m00 >= m11 && m00 >= m22 {
        x
    } else if m11 > m22 {
        y
    } else {
        z
    };
    if deciding < 0.0 { q.map(|v| -v) } else { q }
}

/// The level of a node named `<name>_LOD<n>`.
fn lod_level(name: &str) -> Option<usize> {
    let (_, digits) = name.rsplit_once("_LOD")?;
    if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    digits.parse().ok()
}

/// `v` rotated by the unit quaternion `q` (`x, y, z, w`).
fn quat_mul(a: [f32; 4], b: [f32; 4]) -> [f32; 4] {
    let [x1, y1, z1, w1] = a;
    let [x2, y2, z2, w2] = b;
    [
        w1 * x2 + x1 * w2 + y1 * z2 - z1 * y2,
        w1 * y2 - x1 * z2 + y1 * w2 + z1 * x2,
        w1 * z2 + x1 * y2 - y1 * x2 + z1 * w2,
        w1 * w2 - x1 * x2 - y1 * y2 - z1 * z2,
    ]
}

fn rotate(q: [f32; 4], v: [f32; 3]) -> [f32; 3] {
    let u = [q[0], q[1], q[2]];
    let cross = |a: [f32; 3], b: [f32; 3]| {
        [
            a[1] * b[2] - a[2] * b[1],
            a[2] * b[0] - a[0] * b[2],
            a[0] * b[1] - a[1] * b[0],
        ]
    };
    let t = cross(u, v).map(|c| 2.0 * c);
    let c = cross(u, t);
    [0, 1, 2].map(|a| v[a] + q[3] * t[a] + c[a])
}

/// A mesh's lightmap UVs: per face its first triangle, per triangle UV2 at its corners.
struct LightmapUvs {
    first: Vec<usize>,
    uvs: Vec<[[f32; 2]; 3]>,
}

/// A face as the importer keeps it: file corners in Unity's winding (mirroring X reverses the
/// corners after the first), as one quad split (0, 1, 2) and (0, 2, 3) after the normals, or as
/// triangles; nothing when the face is dropped.
#[derive(Debug, Default, PartialEq)]
struct FacePieces {
    quad: Option<[u32; 4]>,
    triangles: Vec<[u32; 3]>,
    /// The polygon's edges cross, so the importer discards it.
    discarded: bool,
}

/// The pieces of `face` over welded control points (`point` of a file corner), as the Unity
/// 6000.0.71f1 Editor makes them (tests/projects/lightmapuvs):
/// - triangles and quads first lose corners that repeat the previous corner's point (the
///   first of a run stays); three corners left make a triangle, four a quad, and a face left
///   with fewer, or still repeating a point (a quad folded onto its diagonal), is dropped.
///   Zero-area faces with distinct points stay.
/// - larger polygons are swept over their mirrored float32 positions (`triangulation`):
///   coincident corners merge, zero-area polygons give no triangles, crossing ones are
///   discarded. A triangle repeating a welded point is dropped.
fn face_pieces(
    mesh: &ufbx::Mesh,
    vertices: &[ufbx::Vec3],
    face: ufbx::Face,
    point: impl Fn(u32) -> u32,
) -> Result<FacePieces> {
    let (b, n) = (face.index_begin, face.num_indices);
    let mut pieces = FacePieces::default();
    if n < 3 {
        return Ok(pieces);
    }
    if n <= 4 {
        let mut kept: Vec<u32> = Vec::with_capacity(4);
        for c in b..b + n {
            if kept.last().is_none_or(|&k| point(k) != point(c)) {
                kept.push(c);
            }
        }
        if kept.len() > 1 && point(kept[0]) == point(kept[kept.len() - 1]) {
            kept.pop();
        }
        let points: Vec<u32> = kept.iter().map(|&c| point(c)).collect();
        if (0..points.len()).any(|i| points[i + 1..].contains(&points[i])) {
            return Ok(pieces);
        }
        match kept[..] {
            [c0, c1, c2] => pieces.triangles.push([c0, c2, c1]),
            [c0, c1, c2, c3] => pieces.quad = Some([c0, c3, c2, c1]),
            _ => {}
        }
        return Ok(pieces);
    }
    let positions: Vec<[f32; 3]> = (b..b + n)
        .map(|c| vertices[mesh.vertex_indices[c as usize] as usize])
        .map(|p| [-p.x as f32, p.y as f32, p.z as f32])
        .collect();
    let Some(indices) = triangulation::polygon(&positions)? else {
        pieces.discarded = true;
        return Ok(pieces);
    };
    for t in indices.chunks_exact(3) {
        let t = [b + t[0], b + t[1], b + t[2]];
        let p = t.map(&point);
        if p[0] != p[1] && p[1] != p[2] && p[0] != p[2] {
            pieces.triangles.push(t);
        }
    }
    Ok(pieces)
}

/// A face corner: its file corner and welded control point.
struct Wedge {
    corner: usize,
    point: u32,
}

/// A triangle of the final mesh: its submesh, its face corners and generated UV2.
struct TriangleCorners {
    part: usize,
    wedges: [usize; 3],
    uv2: Option<[[f32; 2]; 3]>,
}

/// Quantizes an imported vertex-color channel to 8-bit `Color32` precision and back to
/// normalized `f32`, matching Unity's importer (`Color32` equality during vertex splitting).
fn quantize_vertex_color_channel(c: f64) -> f32 {
    let v = c as f32;
    let byte = if v >= 0.0 {
        (v.min(1.0) * 255.0 + 0.5) as u8
    } else {
        0
    };
    f32::from(byte) / 255.0
}

/// The four heaviest influences on a skin vertex, renormalized.
fn bone_weight(skin: &ufbx::SkinDeformer, vertex: usize) -> BoneWeight {
    let mut out = BoneWeight::default();
    let Some(v) = skin.vertices.get(vertex) else {
        return out;
    };
    let mut influences: Vec<(u32, f64)> = (v.weight_begin..v.weight_begin + v.num_weights)
        .map(|i| {
            let w = &skin.weights[i as usize];
            (w.cluster_index, w.weight)
        })
        .filter(|&(_, w)| w > 0.0)
        .collect();
    influences.sort_by(|a, b| b.1.total_cmp(&a.1));
    influences.truncate(4);
    let total: f64 = influences.iter().map(|i| i.1).sum();
    if total <= 0.0 {
        return out;
    }
    for (slot, (bone, weight)) in influences.into_iter().enumerate() {
        out.bones[slot] = bone as u16;
        out.weights[slot] = (weight / total) as f32;
    }
    out
}

mod axes;
pub mod blend;
mod collada;
pub mod curves;
mod descriptions;
mod fbx_smoothing;
pub mod lightmap_uv;
mod materials;
mod mesh_order;
mod normals;
mod obj_groups;
mod obj_smoothing;
mod pivots;
mod rotation_packing;
mod skinned_bounds;
mod tangent_space;
mod triangulation;

#[cfg(test)]
mod tests;
#[cfg(test)]
mod version_guard;

fn clip_ranges(imp: &Value) -> Vec<ClipRange> {
    imp.path("animations.clipAnimations")
        .and_then(Value::as_seq)
        .unwrap_or_default()
        .iter()
        .map(ClipRange::read)
        .collect()
}

fn material_remaps(imp: &Value) -> Vec<(String, ObjectRef)> {
    imp.get("externalObjects")
        .and_then(Value::as_seq)
        .unwrap_or_default()
        .iter()
        .filter_map(|e| {
            let first = e.get("first")?;
            let ty = first.get("type")?.as_str()?;
            if !ty.ends_with("Material") {
                return None;
            }
            Some((
                first.get("name")?.as_str()?.to_string(),
                e.get("second")?.as_ref()?,
            ))
        })
        .collect()
}

pub(crate) fn read_metadata_inputs(imp: &Value) {
    let _ = FileIdTable::read(imp);
    let _ = clip_ranges(imp);
    let _ = material_remaps(imp);
    let _ = animation_compression_off(imp);
    let _ = motion_node_name(imp);
}

/// Whether the node's default attribute (the one `DefaultAttributeIndex` selects, none when it is
/// absent or -1) is a skeleton. The FBX SDK reads a node's type from it; a node can have attributes
/// without a default one.
fn default_attribute_is_bone(node: &ufbx::Node) -> bool {
    let index = node
        .element
        .props
        .find_prop("DefaultAttributeIndex")
        .map_or(-1, |p| p.value_int);
    usize::try_from(index)
        .ok()
        .and_then(|i| node.all_attribs.get(i))
        .is_some_and(|attrib| attrib.type_ == ufbx::ElementType::Bone)
}

/// Whether `curve`'s keyframe span overlaps `[begin, end]`.
fn curve_overlaps_span(curve: &ufbx::AnimCurve, begin: f64, end: f64) -> bool {
    match curve.keyframes.as_ref() {
        [first, .., last] => first.time <= end && begin <= last.time,
        [only] => only.time <= end && begin <= only.time,
        [] => false,
    }
}

/// Whether `prop` on `element` is animated in `stack` over `[begin, end]`.
///
/// On a single-layer stack, a property is animated only when at least one connected
/// `AnimationCurve` has keyframes overlapping `[begin, end]`: an `AnimationCurveNode` with no
/// connected curves, only 0-key curves, or keys strictly outside the take span emits no curve
/// (matches the Unity 6000.0.71f1 Editor, `tests/projects/modelanimempty`). Multi-layer stacks
/// bake layers before importing, so any `AnimationCurveNode` on any layer produces a curve.
fn prop_animated(
    stack: &ufbx::AnimStack,
    element: &ufbx::Element,
    prop: &str,
    begin: f64,
    end: f64,
) -> bool {
    if stack.layers.len() > 1 {
        return stack
            .layers
            .iter()
            .any(|layer| ufbx::find_anim_prop(layer, element, prop).is_some());
    }
    stack.layers.first().is_some_and(|layer| {
        ufbx::find_anim_prop(layer, element, prop).is_some_and(|anim_prop| {
            anim_prop
                .anim_value
                .curves
                .iter()
                .flatten()
                .any(|curve| curve_overlaps_span(curve, begin, end))
        })
    })
}

/// Whether `node`'s `Lcl Scaling` keyframe values on `layer` all equal its rest `Lcl Scaling`
/// property (`removeConstantScaleCurves`, matches the Unity 6000.0.71f1 Editor,
/// `tests/projects/modelanimempty`: `ConstScaleNonUnitSame`, `ConstScaleNonUnitToOne`,
/// `CubicScalePulse`).
fn is_constant_rest_scale(layer: &ufbx::AnimLayer, node: &ufbx::Node) -> bool {
    let Some(anim_prop) = ufbx::find_anim_prop(layer, &node.element, "Lcl Scaling") else {
        return false;
    };
    let rest = node
        .element
        .props
        .find_prop("Lcl Scaling")
        .map_or([1.0, 1.0, 1.0], |p| {
            [p.value_vec4.x, p.value_vec4.y, p.value_vec4.z]
        });
    anim_prop
        .anim_value
        .curves
        .iter()
        .enumerate()
        .all(|(axis, curve)| {
            curve.as_deref().is_none_or(|c| {
                c.keyframes
                    .iter()
                    .all(|kf| kf.value as f32 == rest[axis] as f32)
            })
        })
}

/// Which of the node's local translation, rotation and scale the take animates (matches the Unity
/// 6000.0.71f1 Editor, `tests/projects/modeltoproot`, `modelaxis` Reduced, `modelclips`,
/// `modelanimempty`).
fn animated_channels(
    stack: &ufbx::AnimStack,
    node: &ufbx::Node,
    begin: f64,
    end: f64,
    remove_constant_scale: bool,
) -> [bool; 3] {
    let mut channels = ["Lcl Translation", "Lcl Rotation", "Lcl Scaling"]
        .map(|prop| prop_animated(stack, &node.element, prop, begin, end));
    if channels[2]
        && remove_constant_scale
        && let [layer] = stack.layers.as_ref()
        && is_constant_rest_scale(layer, node)
    {
        channels[2] = false;
    }
    channels
}

/// Applies `ufbx`'s node adjust transform and mirror axis to a raw local translation vector.
fn adjust_translation(node: &ufbx::Node, mut v: ufbx::Vec3) -> ufbx::Vec3 {
    if node.has_adjust_transform {
        let rotated = ufbx::quat_rotate_vec3(node.adjust_pre_rotation, v);
        let scale = node.adjust_pre_scale * node.adjust_translation_scale;
        v = ufbx::Vec3 {
            x: rotated.x * scale,
            y: rotated.y * scale,
            z: rotated.z * scale,
        };
    }
    match node.adjust_mirror_axis {
        ufbx::MirrorAxis::X => v.x = -v.x,
        ufbx::MirrorAxis::Y => v.y = -v.y,
        ufbx::MirrorAxis::Z => v.z = -v.z,
        _ => {}
    }
    v
}

/// Per-node correction for non-pivoted single-layer stacks where `Lcl Translation` or
/// `Lcl Scaling` has a partial `AnimationCurveNode` whose unkeyed axes carry a `d|X/Y/Z` default
/// differing from the node's rest `Lcl` property.
///
/// On non-pivoted single-layer takes, Unity 6000.0.71f1 fills unkeyed `Lcl Translation` and
/// `Lcl Scaling` axes from the node's rest `Lcl` property rather than the curve node's channel
/// defaults (while unkeyed `Lcl Rotation` axes and pivoted nodes keep the curve node's channel
/// defaults; `tests/projects/modelanimempty` `SingleAxisConst`, `SingleAxisVary`,
/// `SingleAxisScale`, `ScalePivotPartial`).
enum TranslationFallback<'a> {
    None,
    Delta(ufbx::Vec3),
    /// Used when an unkeyed `d|X/Y/Z` default is non-finite so adding `rest - default` would
    /// produce NaN; evaluates the raw `Lcl Translation` curves directly with `rest` on unkeyed axes.
    Reevaluate {
        anim_prop: &'a ufbx::AnimProp,
        rest: [f64; 3],
    },
}

struct SingleLayerRestFallback<'a> {
    translation: TranslationFallback<'a>,
    scale_override: [Option<f64>; 3],
}

impl<'a> SingleLayerRestFallback<'a> {
    fn new(stack: &'a ufbx::AnimStack, node: &'a ufbx::Node, pivoted: bool) -> Self {
        let [layer] = stack.layers.as_ref() else {
            return Self {
                translation: TranslationFallback::None,
                scale_override: [None; 3],
            };
        };
        if pivoted {
            return Self {
                translation: TranslationFallback::None,
                scale_override: [None; 3],
            };
        }
        let translation = ufbx::find_anim_prop(layer, &node.element, "Lcl Translation").map_or(
            TranslationFallback::None,
            |anim_prop| {
                let rest = node
                    .element
                    .props
                    .find_prop("Lcl Translation")
                    .map_or([0.0; 3], |p| {
                        [p.value_vec4.x, p.value_vec4.y, p.value_vec4.z]
                    });
                let default = [
                    anim_prop.anim_value.default_value.x,
                    anim_prop.anim_value.default_value.y,
                    anim_prop.anim_value.default_value.z,
                ];
                let mut delta = [0.0; 3];
                let mut any = false;
                let mut non_finite = false;
                for c in 0..3 {
                    let missing = anim_prop.anim_value.curves[c]
                        .as_deref()
                        .is_none_or(|curve| curve.keyframes.is_empty());
                    if missing && default[c] != rest[c] {
                        any = true;
                        if !default[c].is_finite() {
                            non_finite = true;
                        } else {
                            delta[c] = rest[c] - default[c];
                        }
                    }
                }
                if !any {
                    TranslationFallback::None
                } else if non_finite {
                    TranslationFallback::Reevaluate { anim_prop, rest }
                } else {
                    TranslationFallback::Delta(adjust_translation(
                        node,
                        ufbx::Vec3 {
                            x: delta[0],
                            y: delta[1],
                            z: delta[2],
                        },
                    ))
                }
            },
        );

        let mut scale_override = [None; 3];
        if let Some(anim_prop) = ufbx::find_anim_prop(layer, &node.element, "Lcl Scaling") {
            let rest = node
                .element
                .props
                .find_prop("Lcl Scaling")
                .map_or([1.0; 3], |p| {
                    [p.value_vec4.x, p.value_vec4.y, p.value_vec4.z]
                });
            let default = [
                anim_prop.anim_value.default_value.x,
                anim_prop.anim_value.default_value.y,
                anim_prop.anim_value.default_value.z,
            ];
            let adj = if node.has_adjust_transform {
                node.adjust_post_scale * node.adjust_pre_scale
            } else {
                1.0
            };
            for c in 0..3 {
                let missing = anim_prop.anim_value.curves[c]
                    .as_deref()
                    .is_none_or(|curve| curve.keyframes.is_empty());
                if missing && default[c] != rest[c] {
                    scale_override[c] = Some(rest[c] * adj);
                }
            }
        }
        Self {
            translation,
            scale_override,
        }
    }

    fn apply(&self, node: &ufbx::Node, time: f64, t: &mut ufbx::Transform) {
        match &self.translation {
            TranslationFallback::None => {}
            TranslationFallback::Delta(d) => {
                t.translation.x += d.x;
                t.translation.y += d.y;
                t.translation.z += d.z;
            }
            TranslationFallback::Reevaluate { anim_prop, rest } => {
                let mut raw = [0.0; 3];
                for c in 0..3 {
                    raw[c] = match anim_prop.anim_value.curves[c].as_deref() {
                        Some(curve) if !curve.keyframes.is_empty() => {
                            ufbx::evaluate_curve(curve, time, rest[c])
                        }
                        _ => rest[c],
                    };
                }
                t.translation = adjust_translation(
                    node,
                    ufbx::Vec3 {
                        x: raw[0],
                        y: raw[1],
                        z: raw[2],
                    },
                );
            }
        }
        if let Some(x) = self.scale_override[0] {
            t.scale.x = x;
        }
        if let Some(y) = self.scale_override[1] {
            t.scale.y = y;
        }
        if let Some(z) = self.scale_override[2] {
            t.scale.z = z;
        }
    }
}

/// The keyframe reduction of the reducing animation compressions (Keyframe Reduction, Keyframe
/// Reduction and Compression, Optimal): the meta's errors applied to every-frame curves by
/// [`curves::reduce`], positions with linear and rotations, scales and floats with smooth
/// slopes (measured: tests/projects/modelaxis Reduced, tests/projects/blendshapes clip).
struct Reduction {
    /// One frame, seconds.
    step: f32,
    /// Degrees.
    rotation: f32,
    /// Fractions (the meta's percentages / 100); float curves take the position error.
    position: f32,
    scale: f32,
}

/// `ModelImporterAnimationCompression.KeyframeReductionAndCompression`.
const ANIMATION_COMPRESSION_REDUCTION_AND_COMPRESSION: i64 = 2;

impl Reduction {
    /// The meta's errors default to 0.5 (degrees, percent).
    fn read(imp: &Value, fps: f64) -> Self {
        let error = |key| float(imp, key).unwrap_or(0.5) as f32;
        Self {
            step: 1.0 / fps as f32,
            rotation: error("animations.animationRotationError"),
            position: error("animations.animationPositionError") / 100.0,
            scale: error("animations.animationScaleError") / 100.0,
        }
    }

    fn node(
        &self,
        path: String,
        positions: &[Key<3>],
        rotations: &[Key<4>],
        scales: &[Key<3>],
    ) -> NodeCurves {
        let (positions, position_slopes) = curves::reduce(
            positions,
            &curves::key_slopes(positions, false),
            self.step,
            curves::vector_within(self.position),
        );
        let rotations = curves::continuous_rotations(rotations);
        let (rotations, rotation_slopes) = curves::reduce(
            &rotations,
            &curves::key_slopes(&rotations, true),
            self.step,
            curves::rotation_within(self.rotation),
        );
        let (scales, scale_slopes) = curves::reduce(
            scales,
            &curves::key_slopes(scales, true),
            self.step,
            curves::vector_within(self.scale),
        );
        NodeCurves {
            path,
            positions,
            rotations,
            scales,
            position_slopes,
            rotation_slopes,
            scale_slopes,
        }
    }

    fn float(&self, keys: &[Key<1>]) -> (Vec<Key<1>>, curves::Slopes<1>) {
        curves::reduce(
            keys,
            &curves::key_slopes(keys, true),
            self.step,
            curves::float_within(self.position),
        )
    }
}

fn animation_compression_off(imp: &Value) -> bool {
    int(imp, "animations.animationCompression") == Some(0)
}

fn motion_node_name(imp: &Value) -> Option<&str> {
    imp.path("animations.motionNodeName")
        .and_then(Value::as_str)
}
