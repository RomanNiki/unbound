//! Lighting data assets: a scene's baked `LightingData` (lightmaps, per-renderer lightmap
//! placement, light probes, what each light was baked into), or the built-in one
//! (`unity_builtin_extra`) a scene without baked lighting points at, which holds the default
//! skybox's ambient probe.
use crate::Importer;
use anyhow::Result;
use std::path::Path;
pub use unbound_bundle::lighting::{
    LIGHT_PROBES_CLASS_ID, LIGHTING_DATA_ASSET_CLASS_ID, LightOutput, LightProbeData, LightingData,
    ObjectPtr, ProbeOcclusion, RendererLighting, SceneObjectId, Tetrahedron, json_float,
    json_floats, lighting_data_to_json, read_light_probes, read_lighting_data,
    resolve_external_probes, try_read_light_probes_bytes, try_read_lighting_data,
    try_read_lighting_data_bytes,
};
use unbound_yaml::Value;

/// The LightingDataAsset `path_id` of a serialized file (`unity_builtin_extra` or a project's
/// `LightingData.asset`, binary or YAML).
pub struct BuiltinLightingImporter {
    pub path_id: i64,
}

impl Importer for BuiltinLightingImporter {
    type Output = Option<LightingData>;
    const KIND: &'static str = "builtin-lighting";
    const VERSION: u32 = 9;

    fn import(&self, _source: &Path, bytes: &[u8], _meta: &Value) -> Result<Option<LightingData>> {
        try_read_lighting_data_bytes(bytes, self.path_id)
    }

    fn options_key(&self) -> String {
        self.path_id.to_string()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The built-in LightingData of the installed 6000.0.71f1 (skipped without it): the probe the
    /// Editor reports for a scene with the default skybox (tests/projects/urp CapsProbe).
    #[test]
    fn the_builtin_lighting_data_holds_the_default_ambient_probe() {
        let Some(data) = unbound_project::install::installed_data("6000.0.71f1") else {
            eprintln!("no 6000.0.71f1 install: skipped");
            return;
        };
        let file = data.join("Resources/unity_builtin_extra");
        let Ok(bytes) = std::fs::read(&file) else {
            eprintln!("no 6000.0.71f1 install: skipped");
            return;
        };
        let data = BuiltinLightingImporter { path_id: 20201 }
            .import(&file, &bytes, &Value::Null)
            .unwrap()
            .expect("built-in lighting data object 20201 exists");
        assert_eq!(data.name, "LightingData");
        assert_eq!(data.ambient_probe.len(), 27);
        assert!((data.ambient_probe[0] - 0.180283785).abs() < 1e-7);
        assert!((data.ambient_probe[18] - 0.306922853).abs() < 1e-7);
        assert_eq!(
            data.default_reflection,
            Some(ObjectPtr {
                guid: None,
                path_id: 20200
            })
        );
        let cube = crate::serialized_texture::SerializedTextureImporter { path_id: 20200 }
            .import(&file, &bytes, &Value::Null)
            .unwrap();
        assert_eq!(
            (cube.width, cube.image_count, cube.mip_count, cube.format),
            (128, 6, 8, 4)
        );
        assert_eq!(cube.data.len(), 87380 * 6);
    }

    /// tests/projects/baked's bake (6000.0.71f1): three lightmapped renderers on one lightmap, two
    /// baked lights, an 18-probe grid (the Editor's own readings are in its Reference/).
    #[test]
    fn a_baked_scenes_lighting_data() {
        let file = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/baked/Assets/Scenes/Baked/LightingData.asset");
        let bytes = std::fs::read(&file).unwrap();
        let data = BuiltinLightingImporter { path_id: 112000000 }
            .import(&file, &bytes, &Value::Null)
            .unwrap()
            .expect("baked lighting data object 112000000 exists");
        let lightmap = ObjectPtr {
            guid: Some("96a7994b4d6074e308ed29be6a522349".into()),
            path_id: 2800000,
        };
        assert_eq!(data.lightmaps, vec![[Some(lightmap), None, None]]);
        assert_eq!(data.renderers.len(), 3);
        let plane = &data.renderers[1];
        assert_eq!((plane.id.object, plane.lightmap_index), (1156501550, 0));
        assert_eq!(plane.lightmap_st, [0.625, 0.625, 0.0, 0.0]);
        assert_eq!(data.lights.len(), 2);
        assert!(
            data.lights
                .iter()
                .all(|l| l.is_baked && l.lightmap_bake_type == 2)
        );
        let probes = data.probes.unwrap();
        assert_eq!(
            (probes.positions.len(), probes.coefficients.len()),
            (18, 18)
        );
        assert_eq!(probes.tetrahedra.len(), 56);
        assert_eq!(probes.tetrahedra[0].indices, [7, 11, 17, 10]);
        assert!((probes.coefficients[0][0] - 0.86758685).abs() < 1e-7);
        // Baked lights only: no mixed light to occlude.
        assert!(probes.occlusion.iter().all(|o| o.light_index == [-1; 4]));
        // The probe's cubemap first, the skybox's last.
        assert_eq!(
            data.default_reflection,
            Some(ObjectPtr {
                guid: Some("44b272d6c5192f376997a44ae02d8475".into()),
                path_id: 8900000
            })
        );
        assert_eq!(
            data.reflection_probes,
            vec![(
                SceneObjectId {
                    object: 538947108,
                    prefab: 0
                },
                Some(ObjectPtr {
                    guid: Some("1cbc0731a65fa6ec6ae504d72ab33e05".into()),
                    path_id: 8900000
                })
            )]
        );
    }

    #[test]
    fn realtime_only_probes_have_no_baked_coefficients() {
        // Precomputed for realtime GI only: the probes have positions and cells but no baked
        // coefficients; the renderers have realtime lightmap indices and no baked ones.
        let file = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/realtimegi/Assets/Scenes/Room/LightingData.asset");
        let bytes = std::fs::read(&file).unwrap();
        let data = BuiltinLightingImporter { path_id: 112000000 }
            .import(&file, &bytes, &Value::Null)
            .unwrap()
            .expect("realtimegi lighting data object 112000000 exists");
        let probes = data.probes.unwrap();
        assert_eq!((probes.positions.len(), probes.coefficients.len()), (9, 0));
        assert!(!probes.tetrahedra.is_empty());
        assert_eq!(data.renderers.len(), 7);
        assert!(
            data.renderers
                .iter()
                .all(|r| r.lightmap_index == 0xFFFF && r.lightmap_index_dynamic == 0)
        );
    }

    #[test]
    fn probes_without_coefficients_fail_without_realtime_gi() {
        // The same probes read as if the lighting data held no precomputed realtime GI: missing
        // baked coefficients are an error, as before.
        let file = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/realtimegi/Assets/Scenes/Room/LightingData.asset");
        let bytes = std::fs::read(&file).unwrap();
        let serialized = crate::serialized::SerializedFile::parse(&bytes).unwrap();
        let probes = serialized.read(25800002).unwrap();
        assert!(read_light_probes(&probes, true).is_ok());
        let error = read_light_probes(&probes, false).unwrap_err().to_string();
        assert!(
            error.contains("9 light probe positions but 0 baked probes"),
            "{error}"
        );
    }

    /// tests/projects/lightprobes' Main bake (6000.0.71f1, Shadowmask): its probes' occlusion.
    #[test]
    fn a_shadowmask_bakes_probe_occlusion() {
        let file = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/lightprobes/Assets/Scenes/Main/LightingData.asset");
        let bytes = std::fs::read(&file).unwrap();
        let data = BuiltinLightingImporter { path_id: 112000000 }
            .import(&file, &bytes, &Value::Null)
            .unwrap()
            .expect("lightprobes lighting data object 112000000 exists");
        let probes = data.probes.unwrap();
        assert_eq!(probes.occlusion.len(), probes.positions.len());
        // The sun (probe occlusion light 1) is baked into channel 0, the lamp (0) into 1.
        assert_eq!(
            probes.occlusion[0],
            ProbeOcclusion {
                light_index: [1, 0, -1, -1],
                occlusion: [1.0, 1.0, 0.0, 0.0],
                mask_channel: [0, 1, -1, -1],
            }
        );
    }

    #[test]
    fn missing_or_wrong_class_path_id_returns_none_while_corrupt_data_still_fails() {
        let file = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/baked/Assets/Scenes/Baked/LightingData.asset");
        let bytes = std::fs::read(&file).unwrap();
        // Stale sub-asset fileID (e.g. a multi-scene bake overwritten by a single-scene bake):
        // the file only holds 112000000 and 25800002, so 112000002 resolves to None.
        let missing = BuiltinLightingImporter { path_id: 112000002 }
            .import(&file, &bytes, &Value::Null)
            .unwrap();
        assert!(missing.is_none());
        // Object 25800002 exists in the file but is a LightProbes (class 258), not a LightingDataAsset (1120).
        let wrong_class = BuiltinLightingImporter { path_id: 25800002 }
            .import(&file, &bytes, &Value::Null)
            .unwrap();
        assert!(wrong_class.is_none());
        // Truncated/corrupt serialized bytes still fail loudly.
        let corrupt = BuiltinLightingImporter { path_id: 112000000 }.import(
            &file,
            &bytes[..64],
            &Value::Null,
        );
        assert!(corrupt.is_err());
    }
}
