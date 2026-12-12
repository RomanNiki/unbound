//! Compute shader (`.compute`) metadata types and (under the `compile` feature) kernel
//! compilation to WGSL compute programs.

use crate::{TextureDim, Uniform};
use serde::{Deserialize, Serialize};
use std::path::PathBuf;

#[cfg(feature = "compile")]
mod compile;
#[cfg(feature = "compile")]
pub(crate) use compile::{loaded_images, reject_storage_texture_params, storage_format};

/// A `.compute` file.
#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct ComputeProgram {
    pub file: PathBuf,
    pub source: String,
}

/// A kernel a `#pragma kernel` declares, with the defines it adds.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Kernel {
    pub name: String,
    pub defines: Vec<(String, String)>,
}

/// What a compute file declares: its kernels in order and its keyword sets.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct ComputePragmas {
    pub kernels: Vec<Kernel>,
    pub keyword_sets: Vec<(Vec<String>, bool)>,
}

/// A uniform block (a `cbuffer`, or `$Globals` for loose uniforms), filled by member name.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct UniformBlock {
    pub name: String,
    pub binding: u32,
    pub size: u32,
    pub uniforms: Vec<Uniform>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub enum ResourceKind {
    /// A structured or byte-address buffer.
    Buffer { read_only: bool },
    /// A sampled texture: `sample` is `float`, `sint`, `uint` or `depth`.
    Texture {
        dim: TextureDim,
        sample: String,
        multisampled: bool,
    },
    /// A RW texture: its format (naga's name, e.g. `Rgba8Unorm`) and whether it is only written.
    StorageTexture {
        dim: TextureDim,
        format: String,
        write_only: bool,
    },
    /// A sampler: of the texture `sampler_<name>` pairs with, or an inline state its name spells
    /// (`linear`/`point`/`trilinear`, `clamp`/`repeat`/`mirror`/`mirroronce`). `unfiltered`: it
    /// samples (gathers) an integer texture, which no filtering sampler may.
    Sampler {
        texture: Option<String>,
        comparison: bool,
        unfiltered: bool,
    },
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct KernelResource {
    pub name: String,
    pub binding: u32,
    pub kind: ResourceKind,
}

/// A kernel compiled for the renderer: group 0 holds its uniform blocks and resources at the
/// bindings listed.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct CompiledKernel {
    pub wgsl: String,
    pub entry: String,
    pub workgroup_size: [u32; 3],
    pub blocks: Vec<UniformBlock>,
    pub resources: Vec<KernelResource>,
    pub keywords: Vec<String>,
}
