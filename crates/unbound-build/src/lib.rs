//! Standalone mobile player builders (Android APK/AAB and iOS Xcode/IPA) with unified asset
//! discovery and packing.

pub mod asset_discovery;
pub mod build_android;
pub mod build_android_gradle;
pub mod build_ios;
pub mod build_ios_assets;
pub mod il_passes;
pub mod shader_precompile;
