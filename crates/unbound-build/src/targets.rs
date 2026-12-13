//! Build target catalog and host availability probing shared by `unbound build` CLI and MCP.

use crate::build_android::AndroidToolchain;
use crate::build_ios::{IosSdk, IosToolchain};
use anyhow::{Result, bail};
use serde::{Deserialize, Serialize};

/// Canonical build target identifier accepted by `unbound build --target <id>` and MCP `build`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum BuildTargetId {
    Macos,
    Linux,
    Windows,
    Ios,
    IosSim,
    IosXcode,
    Android,
}

impl BuildTargetId {
    pub const ALL: &'static [Self] = &[
        Self::Macos,
        Self::Linux,
        Self::Windows,
        Self::Ios,
        Self::IosSim,
        Self::IosXcode,
        Self::Android,
    ];

    pub fn parse(raw: &str) -> Result<Self> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "macos" | "darwin" | "osx" | "mac" => Ok(Self::Macos),
            "linux" => Ok(Self::Linux),
            "windows" | "win" | "win64" => Ok(Self::Windows),
            "ios" | "ios-device" | "iphoneos" => Ok(Self::Ios),
            "ios-sim" | "ios-simulator" | "iossim" | "iphonesimulator" => Ok(Self::IosSim),
            "ios-xcode" | "ios-project" | "ios-export" | "xcode" => Ok(Self::IosXcode),
            "android" => Ok(Self::Android),
            other => bail!(
                "unsupported build target '{other}': expected one of macos, linux, windows, ios, ios-sim, ios-xcode, android"
            ),
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Macos => "macos",
            Self::Linux => "linux",
            Self::Windows => "windows",
            Self::Ios => "ios",
            Self::IosSim => "ios-sim",
            Self::IosXcode => "ios-xcode",
            Self::Android => "android",
        }
    }

    pub fn kind(self) -> &'static str {
        match self {
            Self::Macos | Self::Linux | Self::Windows => "desktop",
            Self::Ios | Self::IosSim | Self::IosXcode | Self::Android => "mobile",
        }
    }

    pub fn artifact_kind(self) -> &'static str {
        match self {
            Self::Macos => ".app",
            Self::Linux | Self::Windows => "directory",
            Self::Ios => ".ipa",
            Self::IosSim => ".app",
            Self::IosXcode => "xcodeproj",
            Self::Android => ".apk",
        }
    }
}

/// Availability and expected artifact metadata for a single build target on a given host OS.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BuildTargetInfo {
    pub target: String,
    pub kind: String,
    pub artifact_kind: String,
    pub available: bool,
    pub unavailable_reason: Option<String>,
}

/// Deterministic probe results for external mobile toolchains, separated from host inspection
/// so unit tests can exercise every OS and missing-SDK combination without mutating the machine.
#[derive(Debug, Clone, Default)]
pub struct HostToolchainProbes {
    pub ios_device_error: Option<String>,
    pub ios_sim_error: Option<String>,
    pub android_error: Option<String>,
}

impl HostToolchainProbes {
    /// Probes the local machine for installed iOS (Xcode) and Android (SDK/NDK/JDK) toolchains.
    pub fn probe_local(host_os: &str) -> Self {
        let (ios_device_error, ios_sim_error) = if host_os == "macos" {
            (
                IosToolchain::discover(IosSdk::Device)
                    .err()
                    .map(|e| e.to_string()),
                IosToolchain::discover(IosSdk::Simulator)
                    .err()
                    .map(|e| e.to_string()),
            )
        } else {
            (None, None)
        };
        let android_error = AndroidToolchain::discover(None, 24)
            .err()
            .map(|e| e.to_string());
        Self {
            ios_device_error,
            ios_sim_error,
            android_error,
        }
    }
}

/// Returns the canonical host OS name (`"macos"`, `"linux"`, `"windows"`, ...).
pub fn current_host_os() -> &'static str {
    std::env::consts::OS
}

/// Lists all supported build targets and whether each is available on `host_os`, probing local
/// mobile SDKs when `host_os` matches the current host.
pub fn list_available_build_targets(host_os: &str) -> Vec<BuildTargetInfo> {
    let normalized = normalize_host_os(host_os);
    let probes = if normalized == current_host_os() {
        HostToolchainProbes::probe_local(normalized)
    } else {
        HostToolchainProbes {
            ios_device_error: None,
            ios_sim_error: None,
            android_error: Some(format!(
                "Android toolchain not probed for non-local host '{normalized}'."
            )),
        }
    };
    list_available_build_targets_with_probes(normalized, &probes)
}

/// Lists all supported build targets for `host_os` using caller-supplied toolchain probe results.
pub fn list_available_build_targets_with_probes(
    host_os: &str,
    probes: &HostToolchainProbes,
) -> Vec<BuildTargetInfo> {
    let host = normalize_host_os(host_os);
    BuildTargetId::ALL
        .iter()
        .map(|&id| {
            let unavailable_reason = match id {
                BuildTargetId::Macos => (host != "macos").then(|| {
                    format!(
                        "Standalone macOS (.app) builds require a macOS host (current host: {host}); \
                         cross-building desktop players is not supported."
                    )
                }),
                BuildTargetId::Linux => (host != "linux").then(|| {
                    format!(
                        "Standalone Linux builds require a Linux host (current host: {host}); \
                         cross-building desktop players is not supported."
                    )
                }),
                BuildTargetId::Windows => (host != "windows").then(|| {
                    format!(
                        "Standalone Windows builds require a Windows host (current host: {host}); \
                         cross-building desktop players is not supported."
                    )
                }),
                BuildTargetId::Ios => {
                    if host != "macos" {
                        Some(format!(
                            "Compiling/signing iOS (.ipa) requires a macOS host with Xcode installed (current host: {host}). \
                             Use target 'ios-xcode' or `unbound build ios --export-xcode` to export a ready-to-build Xcode project from {host} and build it on macOS."
                        ))
                    } else {
                        probes.ios_device_error.clone()
                    }
                }
                BuildTargetId::IosSim => {
                    if host != "macos" {
                        Some(format!(
                            "Compiling iOS Simulator (.app) requires a macOS host with Xcode installed (current host: {host}). \
                             Use target 'ios-xcode' or `unbound build ios --export-xcode` to export a ready-to-build Xcode project from {host} and build it on macOS."
                        ))
                    } else {
                        probes.ios_sim_error.clone()
                    }
                }
                BuildTargetId::IosXcode => None,
                BuildTargetId::Android => probes.android_error.clone(),
            };
            BuildTargetInfo {
                target: id.as_str().to_string(),
                kind: id.kind().to_string(),
                artifact_kind: id.artifact_kind().to_string(),
                available: unavailable_reason.is_none(),
                unavailable_reason,
            }
        })
        .collect()
}

fn normalize_host_os(host_os: &str) -> &str {
    match host_os.trim() {
        "darwin" | "osx" => "macos",
        other => other,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn target_id_parsing_and_metadata() {
        assert_eq!(BuildTargetId::parse("macos").unwrap(), BuildTargetId::Macos);
        assert_eq!(
            BuildTargetId::parse("Darwin").unwrap(),
            BuildTargetId::Macos
        );
        assert_eq!(BuildTargetId::parse("linux").unwrap(), BuildTargetId::Linux);
        assert_eq!(
            BuildTargetId::parse("windows").unwrap(),
            BuildTargetId::Windows
        );
        assert_eq!(BuildTargetId::parse("ios").unwrap(), BuildTargetId::Ios);
        assert_eq!(
            BuildTargetId::parse("ios-sim").unwrap(),
            BuildTargetId::IosSim
        );
        assert_eq!(
            BuildTargetId::parse("ios-xcode").unwrap(),
            BuildTargetId::IosXcode
        );
        assert_eq!(
            BuildTargetId::parse("xcode").unwrap(),
            BuildTargetId::IosXcode
        );
        assert_eq!(
            BuildTargetId::parse("android").unwrap(),
            BuildTargetId::Android
        );
        assert!(BuildTargetId::parse("webgl").is_err());
    }

    #[test]
    fn list_targets_on_macos_with_missing_sdks() {
        let probes = HostToolchainProbes {
            ios_device_error: Some("Xcode iphoneos SDK not installed".into()),
            ios_sim_error: None,
            android_error: Some("Android NDK not found".into()),
        };
        let list = list_available_build_targets_with_probes("macos", &probes);
        assert_eq!(list.len(), 7);

        let by_name = |name: &str| list.iter().find(|t| t.target == name).unwrap();
        assert!(by_name("macos").available);
        assert_eq!(by_name("macos").artifact_kind, ".app");
        assert!(by_name("macos").unavailable_reason.is_none());

        assert!(!by_name("linux").available);
        assert_eq!(by_name("linux").artifact_kind, "directory");
        assert!(
            by_name("linux")
                .unavailable_reason
                .as_deref()
                .unwrap()
                .contains("Linux host")
        );

        assert!(!by_name("windows").available);
        assert_eq!(by_name("windows").artifact_kind, "directory");
        assert!(
            by_name("windows")
                .unavailable_reason
                .as_deref()
                .unwrap()
                .contains("Windows host")
        );

        assert!(by_name("ios-sim").available);
        assert_eq!(by_name("ios-sim").artifact_kind, ".app");

        assert!(by_name("ios-xcode").available);
        assert_eq!(by_name("ios-xcode").artifact_kind, "xcodeproj");
        assert!(by_name("ios-xcode").unavailable_reason.is_none());

        assert!(!by_name("ios").available);
        assert_eq!(by_name("ios").artifact_kind, ".ipa");
        assert!(
            by_name("ios")
                .unavailable_reason
                .as_deref()
                .unwrap()
                .contains("Xcode")
        );

        assert!(!by_name("android").available);
        assert_eq!(by_name("android").artifact_kind, ".apk");
        assert!(
            by_name("android")
                .unavailable_reason
                .as_deref()
                .unwrap()
                .contains("Android NDK")
        );
    }

    #[test]
    fn list_targets_on_linux_enables_ios_xcode_and_guides_ios_compile() {
        let probes = HostToolchainProbes {
            ios_device_error: None,
            ios_sim_error: None,
            android_error: None,
        };
        let list = list_available_build_targets_with_probes("linux", &probes);
        assert_eq!(list.len(), 7);
        let by_name = |name: &str| list.iter().find(|t| t.target == name).unwrap();
        assert!(by_name("linux").available);
        assert!(!by_name("macos").available);
        assert!(!by_name("windows").available);
        assert!(!by_name("ios").available);
        assert!(
            by_name("ios")
                .unavailable_reason
                .as_deref()
                .unwrap()
                .contains("ios-xcode")
        );
        assert!(!by_name("ios-sim").available);
        assert!(
            by_name("ios-sim")
                .unavailable_reason
                .as_deref()
                .unwrap()
                .contains("--export-xcode")
        );
        assert!(by_name("ios-xcode").available);
        assert_eq!(by_name("ios-xcode").artifact_kind, "xcodeproj");
        assert!(by_name("ios-xcode").unavailable_reason.is_none());
        assert!(by_name("android").available);
    }

    #[test]
    fn list_targets_on_windows_enables_windows_and_ios_xcode() {
        let probes = HostToolchainProbes {
            ios_device_error: None,
            ios_sim_error: None,
            android_error: Some("Android SDK not found".into()),
        };
        let list = list_available_build_targets_with_probes("windows", &probes);
        assert_eq!(list.len(), 7);
        let by_name = |name: &str| list.iter().find(|t| t.target == name).unwrap();
        assert!(by_name("windows").available);
        assert!(!by_name("macos").available);
        assert!(!by_name("linux").available);
        assert!(!by_name("ios").available);
        assert!(!by_name("ios-sim").available);
        assert!(by_name("ios-xcode").available);
        assert_eq!(by_name("ios-xcode").artifact_kind, "xcodeproj");
        assert!(!by_name("android").available);
    }
}
