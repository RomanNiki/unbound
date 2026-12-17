//! Platform-neutral mobile engine runtime shared by `unbound-android` and `unbound-ios`.
//!
//! Owns software audio mixing & clip decoding, UnityFS AssetBundle & binary asset decoding,
//! multi-touch/safe-area/cutout input state, and lifecycle/message queues. Rendering lives in
//! the unified `unbound-render` crate.

pub mod assets;
pub mod audio;
pub mod bundles;
pub mod fonts;
pub mod input;
pub mod lifecycle;
pub mod lighting;
pub mod rpc;
