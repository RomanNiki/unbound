//! Unity releases and the compatibility profiles that select per-release behaviour.
mod audio;
mod family;
mod gamepads;
mod input_manager;
mod lighting;
mod mtl;
mod packages;
mod profile;
mod shader_keywords;
mod sort;
mod texture;
mod threading;
mod version;

pub use audio::AudioOutputRules;
pub use family::{DEFAULT_FAMILY, DEFAULT_RELEASE, MeasuredFamily};
pub use gamepads::sdl_controller_overrides;
pub use lighting::{HdrEncoding, LightingEncodings};
pub use mtl::{MtlColor, MtlRules, MtlTransparency};
pub use packages::PackageResolutionRules;
pub use profile::{CompileMode, Feature, InputHandling, Profile, ProfileData};
pub use shader_keywords::ShaderKeywordRules;
pub use sort::EditorSort;
pub use texture::TextureCompressionRules;
pub use threading::{RenderingThreadingMode, forced_multithreading};
pub use unbound_graphics::{
    Conventions, DeviceRequest, GraphicsDevice, HostOs, candidates, decode_rgb9e5,
    forced_by_option, parse_api_list, select as select_device,
};
pub use version::{Stage, UnityVersion};
