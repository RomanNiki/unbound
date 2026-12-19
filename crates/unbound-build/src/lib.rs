//! Standalone desktop (`macos`, `linux`, `windows`) and mobile (`android`, `ios`, `ios-sim`)
//! player builders with unified asset discovery, packaging, and host target availability checks.

pub mod asset_discovery;
pub mod build_android;
pub mod build_android_gradle;
pub(crate) mod build_callbacks;
pub mod build_desktop;
pub mod build_ios;
pub mod build_ios_assets;
pub mod desktop_icns;
pub(crate) mod desktop_pack_helpers;
pub mod desktop_pe;
pub mod desktop_templates;
pub mod execute_method;
pub mod il_passes;
pub mod package_gate;
pub mod shader_precompile;
pub mod targets;
