//! Runtime reader for packed project data inside APK `assets/unbound/`.
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::Path;

/// Manifest written by `unbound build android` to `assets/unbound/manifest.json`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct AndroidPackManifest {
    pub format_version: u32,
    /// Unique build stamp so reinstalled APKs refresh extracted runtime payloads cleanly.
    #[serde(default)]
    pub build_id: String,
    pub product_name: String,
    pub company_name: String,
    pub package_name: String,
    pub version_name: String,
    pub version_code: i32,
    pub unity_version: String,
    /// Preferred graphics APIs (`"Vulkan"`, `"OpenGLES3"`).
    pub graphics_apis: Vec<String>,
    /// Initial camera clear color `[r, g, b, a]` extracted from the startup scene.
    pub clear_color: [f32; 4],
    /// Packed build scenes relative to `assets/unbound/`.
    pub scenes: Vec<PackedSceneEntry>,
    /// CoreCLR runtime + trimmed BCL + `UnityEngine.CoreModule.dll` + `Unbound.AndroidHost.dll`
    /// paths relative to `assets/unbound/`.
    #[serde(default)]
    pub managed_assemblies: Vec<String>,
    /// Unity module facade DLL paths relative to `assets/unbound/`.
    #[serde(default)]
    pub managed_facades: Vec<String>,
    /// Compiled game & managed-plugin assemblies with script GUID metadata.
    #[serde(default)]
    pub game_assemblies: Vec<PackedAssemblyEntry>,
    /// Native plugin library names (e.g. `libmyplugin.so`) packaged in `lib/<abi>/`.
    pub native_plugins: Vec<String>,
    /// Native plugin library names marked `isPreloaded: 1` in `PluginImporter` `.meta`.
    #[serde(default)]
    pub preloaded_plugins: Vec<String>,
    /// Packed asset paths relative to `assets/unbound/`.
    pub assets: Vec<String>,
    /// Asset metadata index (`guid`, Unity path, pack path, kind) for Android `asset-info` and
    /// `Resources.Load` (`resources-find`).
    #[serde(default)]
    pub asset_index: Vec<PackedAssetEntry>,
    /// `PlayerSettings.preloadedAssets` (`guid`, `file_id`) loaded before the first scene starts.
    #[serde(default)]
    pub preloaded_assets: Vec<PackedPreloadedAsset>,
    #[serde(default)]
    pub tags: Vec<String>,
    #[serde(default)]
    pub layers: Vec<String>,
    #[serde(default)]
    pub sorting_layers: Vec<PackedSortingLayer>,
    #[serde(default = "default_fixed_delta_time")]
    pub fixed_delta_time: f32,
    #[serde(default = "default_maximum_delta_time")]
    pub maximum_delta_time: f32,
    #[serde(default = "default_time_scale")]
    pub time_scale: f32,
    #[serde(default)]
    pub color_space: i32,
    #[serde(default)]
    pub transparency_sort_mode: i32,
    #[serde(default = "default_transparency_sort_axis")]
    pub transparency_sort_axis: [f32; 3],
    /// Resolved `TierSettings.hdr` (`useHDR`) for Android `Tier1..Tier3` (defaults to `false` on
    /// Android unless overridden in `GraphicsSettings.asset` `m_TierSettings`).
    #[serde(default)]
    pub tier_use_hdr: [bool; 3],
    /// Built-in platform shader defines resolved for the Android build target (e.g.
    /// `SHADER_API_MOBILE`, `UNITY_NO_DXT5nm`, `UNITY_NO_SCREENSPACE_SHADOWS`).
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub shader_defines: Vec<String>,
    /// Compact ShaderLab pass/queue headers keyed by declared shader name (matching iOS `resources.json`).
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pub shader_headers: BTreeMap<String, String>,
    /// True when `runtime_initializers` was pre-baked at build time from ECMA-335 metadata.
    #[serde(default)]
    pub has_runtime_initializer_manifest: bool,
    /// Pre-baked `[RuntimeInitializeOnLoadMethod]` candidates across staged game/plugin DLLs.
    #[serde(default)]
    pub runtime_initializers: Vec<PackedRuntimeInitializer>,
}

fn default_fixed_delta_time() -> f32 {
    0.02
}
fn default_maximum_delta_time() -> f32 {
    0.33333334
}
fn default_time_scale() -> f32 {
    1.0
}
fn default_transparency_sort_axis() -> [f32; 3] {
    [0.0, 0.0, 1.0]
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PackedSortingLayer {
    pub name: String,
    pub id: i32,
    #[serde(default)]
    pub locked: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PackedPreloadedAsset {
    pub guid: String,
    pub file_id: i64,
}

fn is_zero_i64(v: &i64) -> bool {
    *v == 0
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct PackedAssetEntry {
    pub guid: String,
    pub unity_path: String,
    pub pack_path: String,
    pub kind: String,
    /// Precomputed main YAML/model/prefab fileID so startup never opens every packed asset to scan headers.
    #[serde(default, skip_serializing_if = "is_zero_i64")]
    pub main_file_id: i64,
    /// Optional root GameObject `m_Name` for `"prefab"` assets when it differs from the file stem,
    /// allowing deferred prefab root stubs to report exact `GameObject.name` without hydrating.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub main_name: Option<String>,
    /// Declared `Shader "<name>"` (or `Shader Graphs/<stem>`) for `"shader"` assets.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub shader_name: Option<String>,
    /// Optional pre-parsed `TextureImporter` metadata & sprites for `"texture"` assets.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub texture: Option<PackedTextureMeta>,
}

/// Compact `TextureImporter` settings packed into `manifest.json` so Android does not need to
/// extract `.meta` files at runtime to load textures and sliced sprites.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct PackedTextureMeta {
    pub srgb: bool,
    pub filter_mode: i32,
    pub wrap_u: i32,
    pub wrap_v: i32,
    pub wrap_w: i32,
    pub aniso_level: i32,
    pub readable: bool,
    #[serde(default)]
    pub alpha_is_transparency: bool,
    #[serde(default)]
    pub is_cubemap: bool,
    #[serde(default)]
    pub usage_mode: i32,
    #[serde(default)]
    pub ignore_mipmap_limit: bool,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub sprites: Vec<PackedSpriteMeta>,
}

/// Compact sprite slice metadata matching `AssetImporters.SpriteJson`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
pub struct PackedSpriteMeta {
    pub file_id: i64,
    pub name: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub sprite_id: String,
    pub rect: [f32; 4],
    pub pivot: [f32; 2],
    pub border: [f32; 4],
    pub pixels_per_unit: f32,
    pub mesh_type: i32,
    #[serde(default)]
    pub polygon: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PackedSceneEntry {
    pub build_index: usize,
    pub unity_path: String,
    pub pack_path: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PackedRuntimeInitializer {
    pub assembly_name: String,
    pub type_full_name: String,
    pub method_name: String,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PackedPluginScript {
    pub file_id: i64,
    pub type_full_name: String,
    #[serde(default)]
    pub is_script_class: bool,
    #[serde(default)]
    pub is_plugin_asset: bool,
    #[serde(default)]
    pub is_nested: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PackedAssemblyEntry {
    pub name: String,
    pub pack_path: String,
    #[serde(default)]
    pub plugin_guid: Option<String>,
    #[serde(default)]
    pub scripts: Vec<PackedScriptEntry>,
    #[serde(default)]
    pub identity_name: Option<String>,
    #[serde(default)]
    pub identity_version: Option<String>,
    #[serde(default)]
    pub is_reference_assembly: bool,
    #[serde(default)]
    pub has_prebaked_plugin_scripts: bool,
    #[serde(default)]
    pub plugin_scripts: Vec<PackedPluginScript>,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct PackedScriptEntry {
    pub file_name: String,
    #[serde(default)]
    pub class_name: Option<String>,
    pub guid: String,
    #[serde(default)]
    pub namespace: Option<String>,
    #[serde(default)]
    pub execution_order: i32,
}

impl Default for AndroidPackManifest {
    fn default() -> Self {
        Self {
            format_version: 3,
            build_id: String::new(),
            product_name: "UnboundPlayer".to_string(),
            company_name: "DefaultCompany".to_string(),
            package_name: "com.unbound.player".to_string(),
            version_name: "1.0".to_string(),
            version_code: 1,
            unity_version: unbound_compat::DEFAULT_RELEASE.to_string(),
            graphics_apis: vec!["Vulkan".to_string(), "OpenGLES3".to_string()],
            // Unity's default Camera background color (0.192, 0.302, 0.475, 0.0).
            clear_color: [0.19215687, 0.3019608, 0.4745098, 1.0],
            scenes: Vec::new(),
            managed_assemblies: Vec::new(),
            managed_facades: Vec::new(),
            game_assemblies: Vec::new(),
            native_plugins: Vec::new(),
            preloaded_plugins: Vec::new(),
            assets: Vec::new(),
            asset_index: Vec::new(),
            preloaded_assets: Vec::new(),
            tags: Vec::new(),
            layers: Vec::new(),
            sorting_layers: Vec::new(),
            fixed_delta_time: default_fixed_delta_time(),
            maximum_delta_time: default_maximum_delta_time(),
            time_scale: default_time_scale(),
            color_space: 0,
            transparency_sort_mode: 0,
            transparency_sort_axis: default_transparency_sort_axis(),
            tier_use_hdr: [false; 3],
            shader_defines: Vec::new(),
            shader_headers: BTreeMap::new(),
            has_runtime_initializer_manifest: false,
            runtime_initializers: Vec::new(),
        }
    }
}

impl AndroidPackManifest {
    pub fn from_json_bytes(bytes: &[u8]) -> anyhow::Result<Self> {
        let manifest: Self = serde_json::from_slice(bytes)?;
        Ok(manifest)
    }

    pub fn from_file(path: &Path) -> anyhow::Result<Self> {
        let bytes = std::fs::read(path)?;
        Self::from_json_bytes(&bytes)
    }
}

/// Reads a file from APK `assets/` using Android's `AAssetManager`.
#[cfg(target_os = "android")]
pub fn read_android_asset(
    app: &winit::platform::android::activity::AndroidApp,
    asset_path: &str,
) -> Option<Vec<u8>> {
    use std::ffi::CString;
    let c_path = CString::new(asset_path).ok()?;
    let mut asset = app.asset_manager().open(&c_path)?;
    asset.buffer().ok().map(|slice| slice.to_vec())
}

/// Streams a file from APK `assets/` to `dst` via a temporary sibling file and atomic rename,
/// avoiding large whole-file RAM buffers for multi-megabyte bundles.
#[cfg(target_os = "android")]
pub fn extract_android_asset_to_file(
    app: &winit::platform::android::activity::AndroidApp,
    asset_path: &str,
    dst: &Path,
) -> anyhow::Result<bool> {
    use std::ffi::CString;
    use std::sync::atomic::{AtomicU64, Ordering};
    static TMP_SEQ: AtomicU64 = AtomicU64::new(1);

    let Ok(c_path) = CString::new(asset_path) else {
        return Ok(false);
    };
    let Some(mut asset) = app.asset_manager().open(&c_path) else {
        return Ok(false);
    };
    if let Some(parent) = dst.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let seq = TMP_SEQ.fetch_add(1, Ordering::Relaxed);
    let tmp = dst.with_file_name(format!(
        ".{}.{}.{}.tmp",
        dst.file_name().and_then(|n| n.to_str()).unwrap_or("asset"),
        std::process::id(),
        seq
    ));
    let copy_res = (|| -> std::io::Result<()> {
        let mut out = std::io::BufWriter::with_capacity(64 * 1024, std::fs::File::create(&tmp)?);
        let mut buf = [0u8; 64 * 1024];
        loop {
            let n = std::io::Read::read(&mut asset, &mut buf)?;
            if n == 0 {
                break;
            }
            std::io::Write::write_all(&mut out, &buf[..n])?;
        }
        std::io::Write::flush(&mut out)?;
        Ok(())
    })();
    if let Err(err) = copy_res {
        let _ = std::fs::remove_file(&tmp);
        return Err(err.into());
    }
    if let Err(err) = std::fs::rename(&tmp, dst) {
        let _ = std::fs::remove_file(&tmp);
        if dst.is_file() {
            return Ok(true);
        }
        return Err(err.into());
    }
    Ok(true)
}

/// Fast direct extraction for initial bulk payload unpacking where `.build_stamp` is written last
/// to provide whole-payload atomicity. Assumes parent directories were pre-created and avoids
/// per-file `.tmp` + `rename` metadata syscalls.
#[cfg(target_os = "android")]
pub fn extract_android_asset_direct(
    app: &winit::platform::android::activity::AndroidApp,
    asset_path: &str,
    dst: &Path,
) -> anyhow::Result<bool> {
    use std::ffi::CString;
    let Ok(c_path) = CString::new(asset_path) else {
        return Ok(false);
    };
    let Some(mut asset) = app.asset_manager().open(&c_path) else {
        return Ok(false);
    };
    let len = asset.length();
    if len <= 4 * 1024 * 1024
        && let Ok(slice) = asset.buffer()
    {
        std::fs::write(dst, slice)?;
        return Ok(true);
    }
    let mut out = std::fs::File::create(dst)?;
    let mut buf = vec![0u8; 256 * 1024];
    loop {
        let n = std::io::Read::read(&mut asset, &mut buf)?;
        if n == 0 {
            break;
        }
        std::io::Write::write_all(&mut out, &buf[..n])?;
    }
    Ok(true)
}

/// Loads `assets/unbound/manifest.json` from the APK, falling back to defaults if absent.
#[cfg(target_os = "android")]
pub fn load_android_manifest(
    app: &winit::platform::android::activity::AndroidApp,
) -> AndroidPackManifest {
    match read_android_asset(app, "unbound/manifest.json") {
        Some(bytes) => match AndroidPackManifest::from_json_bytes(&bytes) {
            Ok(manifest) => manifest,
            Err(err) => {
                crate::android_log_error(&format!(
                    "Unbound: failed to parse unbound/manifest.json: {err:#}"
                ));
                AndroidPackManifest::default()
            }
        },
        None => {
            crate::android_log_info(
                "Unbound: unbound/manifest.json not found in APK assets; using defaults",
            );
            AndroidPackManifest::default()
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn manifest_round_trips_json() {
        let manifest = AndroidPackManifest {
            build_id: "test-123".into(),
            product_name: "DemoGame".into(),
            package_name: "com.example.demogame".into(),
            scenes: vec![PackedSceneEntry {
                build_index: 0,
                unity_path: "Assets/Scenes/Main.unity".into(),
                pack_path: "scenes/0.unity".into(),
            }],
            game_assemblies: vec![PackedAssemblyEntry {
                name: "Assembly-CSharp".into(),
                pack_path: "game/Assembly-CSharp.dll".into(),
                plugin_guid: None,
                scripts: vec![PackedScriptEntry {
                    file_name: "Spinner.cs".into(),
                    class_name: Some("Spinner".into()),
                    guid: "0123456789abcdef0123456789abcdef".into(),
                    namespace: None,
                    execution_order: -100,
                }],
                identity_name: Some("Assembly-CSharp".into()),
                identity_version: Some("0.0.0.0".into()),
                is_reference_assembly: false,
                has_prebaked_plugin_scripts: false,
                plugin_scripts: Vec::new(),
            }],
            has_runtime_initializer_manifest: true,
            runtime_initializers: vec![PackedRuntimeInitializer {
                assembly_name: "Assembly-CSharp".into(),
                type_full_name: "Spinner".into(),
                method_name: "Init".into(),
            }],
            native_plugins: vec!["libcustom.so".into()],
            preloaded_assets: vec![PackedPreloadedAsset {
                guid: "11111111222222223333333344444444".into(),
                file_id: 11400000,
            }],
            tier_use_hdr: [false, true, false],
            shader_defines: vec![
                "SHADER_API_MOBILE".into(),
                "UNITY_NO_DXT5nm".into(),
                "UNITY_NO_SCREENSPACE_SHADOWS".into(),
            ],
            ..AndroidPackManifest::default()
        };
        let json = serde_json::to_vec(&manifest).unwrap();
        let parsed = AndroidPackManifest::from_json_bytes(&json).unwrap();
        assert_eq!(parsed, manifest);
    }
}
