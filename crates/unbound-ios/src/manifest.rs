//! Runtime manifest (`Data/unbound/manifest.json`) packed by `unbound build ios`.
use serde::{Deserialize, Serialize};
use std::path::Path;

/// Compact manifest describing a built iOS player bundle.
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct IosPackManifest {
    pub product_name: String,
    pub bundle_identifier: String,
    pub version_name: String,
    pub build_number: String,
    #[serde(default)]
    pub unity_version: String,
    pub deployment_target: String,
    #[serde(default = "default_clear_color")]
    pub clear_color: [f32; 4],
    #[serde(default)]
    pub orientation: String,
    #[serde(default)]
    pub scenes: Vec<String>,
    #[serde(default)]
    pub managed_assemblies: Vec<String>,
    #[serde(default)]
    pub native_plugins: Vec<String>,
}

fn default_clear_color() -> [f32; 4] {
    // Unity's default camera background color (#314D79).
    [0.192, 0.302, 0.475, 1.0]
}

impl Default for IosPackManifest {
    fn default() -> Self {
        Self {
            product_name: "UnboundApp".to_string(),
            bundle_identifier: "com.unbound.app".to_string(),
            version_name: "1.0.0".to_string(),
            build_number: "1".to_string(),
            unity_version: String::new(),
            deployment_target: "15.0".to_string(),
            clear_color: default_clear_color(),
            orientation: "AutoRotation".to_string(),
            scenes: Vec::new(),
            managed_assemblies: Vec::new(),
            native_plugins: Vec::new(),
        }
    }
}

/// Loads `manifest.json` from `<bundle_data_dir>/unbound/manifest.json` (or `<bundle_data_dir>/manifest.json`).
pub fn load_from_data_dir(data_dir: &Path) -> IosPackManifest {
    let candidates = [
        data_dir.join("unbound").join("manifest.json"),
        data_dir.join("manifest.json"),
    ];
    for path in candidates {
        if let Ok(text) = std::fs::read_to_string(&path)
            && let Ok(manifest) = serde_json::from_str::<IosPackManifest>(&text)
        {
            return manifest;
        }
    }
    IosPackManifest::default()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn manifest_roundtrip_and_fallback() {
        let original = IosPackManifest {
            product_name: "SampleIosGame".into(),
            bundle_identifier: "com.example.sampleios".into(),
            version_name: "2.1.0".into(),
            build_number: "42".into(),
            unity_version: "6000.0.71f1".into(),
            deployment_target: "15.0".into(),
            clear_color: [0.1, 0.2, 0.3, 1.0],
            orientation: "Portrait".into(),
            scenes: vec!["scenes/0.unity".into()],
            managed_assemblies: vec!["managed/Assembly-CSharp.dll".into()],
            native_plugins: vec!["SamplePlugin.mm".into()],
        };
        let json = serde_json::to_string(&original).unwrap();
        let parsed: IosPackManifest = serde_json::from_str(&json).unwrap();
        assert_eq!(parsed.product_name, "SampleIosGame");
        assert_eq!(parsed.bundle_identifier, "com.example.sampleios");
        assert_eq!(parsed.build_number, "42");
        assert_eq!(parsed.unity_version, "6000.0.71f1");
        assert_eq!(parsed.scenes, vec!["scenes/0.unity"]);

        let missing = load_from_data_dir(Path::new("/nonexistent/unbound/ios/data"));
        assert_eq!(missing.product_name, "UnboundApp");
    }
}
