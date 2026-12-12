//! Multi-stage SPIR-V graphics shader payload types and (under the `compile` feature) fitting
//! for passes that declare `#pragma geometry`, `#pragma hull`, and/or `#pragma domain`.

use serde::{Deserialize, Serialize};

#[cfg(feature = "compile")]
mod compile;
#[cfg(feature = "compile")]
pub(crate) use compile::fit_stages;

/// Input primitive topology class declared by a geometry shader.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum GeometryInput {
    Points,
    Lines,
    Triangles,
}

/// One compiled SPIR-V graphics stage.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NativeSpirv {
    pub words: Vec<u32>,
    pub entry_point: String,
    /// OpenGL-only (`GL_ARB_gl_spirv`): `(word_index, group, binding)` of every `OpDecorate <id>
    /// Binding <n>` operand word in `words` to remap onto the OpenGL layout's flat resource slot.
    #[serde(default)]
    pub gl_binding_remaps: Vec<(usize, u32, u32)>,
}

/// Complete multi-stage SPIR-V payload stored inside [`crate::Compiled::native_stages`].
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct NativeStages {
    pub vertex: NativeSpirv,
    pub hull: Option<NativeSpirv>,
    pub domain: Option<NativeSpirv>,
    pub geometry: Option<NativeSpirv>,
    pub fragment: NativeSpirv,
    /// Input patch control point count when tessellation stages (`hull` + `domain`) are active;
    /// 0 for non-tessellated pipelines.
    pub patch_control_points: u32,
    /// Input primitive class declared by the geometry stage (when present), used to constrain
    /// `ShaderVariantCollection.WarmUp` to compatible input-assembly topologies.
    #[serde(default)]
    pub geometry_input: Option<GeometryInput>,
    /// OpenGL-only: `(tex_group, tex_binding, samp_group, samp_binding)` pairs used to populate
    /// `sampler_map[tex_slot] = Some(samp_slot)`.
    #[serde(default)]
    pub gl_sampler_pairs: Vec<(u32, u32, u32, u32)>,
}
