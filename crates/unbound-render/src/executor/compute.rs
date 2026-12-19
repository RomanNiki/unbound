//! Buffers and compute dispatches: GraphicsBuffer/ComputeBuffer storage, kernels compiled from
//! their `.compute` files (unbound-shaders), and each dispatch's bindings found by name among its
//! own properties, then the global ones.
use super::{Op, UnityRenderer};
use crate::protocol::{
    PropName,
    commands::{self, buffer},
    owned::PropertyValue,
};
use rustc_hash::FxHashMap;
use std::{collections::BTreeMap, sync::Arc};
#[cfg(feature = "runtime-shader-compile")]
use unbound_shaders::compute::ComputeProgram;
use unbound_shaders::{
    TextureDim, Uniform,
    compute::{CompiledKernel, ResourceKind},
};
use wgpu::util::DeviceExt;

pub struct GpuBuffer {
    pub buffer: wgpu::Buffer,
    pub size: u64,
    pub revision: u64,
    /// A constant buffer's bytes as written (draws copy them into their uniform blocks; what
    /// compute kernels write into it is not seen).
    pub shadow: Option<Vec<u8>>,
    /// The hidden counter of an Append or Counter buffer: one `u32`, bound where a kernel's
    /// `<name>@count` block (glslang's counter of `<name>`) is.
    pub counter: Option<wgpu::Buffer>,
    /// A dispatch has bound the counter: until then CopyCount writes nothing on the devices
    /// whose Editor does so (`DeviceConventions::copies_unused_counters`: all but Metal), while
    /// SetCounterValue still sets where the first dispatch starts.
    pub counter_used: bool,
}

pub struct DispatchOp {
    pub(super) pipeline: wgpu::ComputePipeline,
    pub(super) bind_group: wgpu::BindGroup,
    pub(super) groups: [u32; 3],
    /// Group counts read on the GPU: the arguments buffer and a byte offset.
    pub(super) indirect: Option<(wgpu::Buffer, u64)>,
}

/// A copy between buffers (or from a buffer's counter), encoded in order with the passes.
pub struct BufferCopyOp {
    source: wgpu::Buffer,
    source_offset: u64,
    destination: wgpu::Buffer,
    destination_offset: u64,
    size: u64,
}

/// The suffix of the int property holding the byte offset a constant buffer bound by a cbuffer's
/// name is read from (`ComputeShader.SetConstantBuffer`).
const CONSTANT_OFFSET_SUFFIX: &str = "@offset";

/// The suffix glslang gives the block holding a buffer's hidden counter.
pub(super) const COUNTER_SUFFIX: &str = "@count";

pub struct KernelGpu {
    kernel: Arc<CompiledKernel>,
    layout: wgpu::BindGroupLayout,
    pipeline: wgpu::ComputePipeline,
    sampler_defaults: Vec<Option<super::SamplerKey>>,
    /// Pre-interned names for each block and its uniforms (`blocks[i].name` and `uniforms[j].name`).
    block_names: Vec<PropName>,
    block_uniform_names: Vec<Vec<PropName>>,
    /// Pre-interned `(<block>@offset, <block>@size)` names for each block.
    constant_names: Vec<(PropName, PropName)>,
    /// Pre-interned names for `kernel.resources[i].name`.
    resource_names: Vec<PropName>,
    /// Pre-interned counter owner name when `resources[i].name` ends with `@count`.
    counter_owner_names: Vec<Option<PropName>>,
    /// Pre-interned `(texture, _<texture>)` names when `resources[i].kind` is a texture sampler.
    sampler_texture_names: Vec<Option<(PropName, PropName)>>,
}

#[derive(Clone, PartialEq, Eq, Hash)]
enum Bound {
    Buffer(wgpu::Buffer, u64, Option<std::num::NonZeroU64>),
    View(Option<wgpu::Texture>, wgpu::TextureView),
    Sampler(Option<wgpu::Texture>, super::SamplerKey),
}

struct UniformSlot {
    buffer: wgpu::Buffer,
    data: Vec<u8>,
}

// Keep recently used resource combinations and repeated-dispatch slots warm. Retirement bounds
// retained GPU objects by recent work, including workloads whose resource order changes each frame.
const BINDING_IDLE_FRAMES: u64 = 8;

struct ReuseSlots<T> {
    submission: u64,
    next: usize,
    slots: BTreeMap<usize, (u64, T)>,
}

impl<T> Default for ReuseSlots<T> {
    fn default() -> Self {
        Self {
            submission: 0,
            next: 0,
            slots: BTreeMap::new(),
        }
    }
}

impl<T> ReuseSlots<T> {
    fn claim(
        &mut self,
        submission: u64,
        frame: u64,
        distinct: bool,
        make: impl FnOnce() -> T,
    ) -> &mut T {
        if self.submission != submission {
            self.submission = submission;
            self.next = 0;
        }
        let index = if distinct {
            let index = self.next;
            self.next += 1;
            index
        } else {
            0
        };
        let slot = self.slots.entry(index).or_insert_with(|| (frame, make()));
        slot.0 = frame;
        &mut slot.1
    }

    fn retire(&mut self, cutoff: u64) -> bool {
        self.slots.retain(|_, (frame, _)| *frame >= cutoff);
        !self.slots.is_empty()
    }
}

struct DispatchSlot {
    uniforms: Vec<(usize, UniformSlot)>,
    group: wgpu::BindGroup,
}

/// A resource combination owns its uniform slots, independent of dispatch ordering. Repeated
/// dispatches within one submission need distinct contents; later submissions reuse those slots.
#[derive(Default)]
pub(super) struct BindingCache {
    submission: u64,
    frame: u64,
    groups: FxHashMap<
        wgpu::BindGroupLayout,
        hashbrown::HashMap<Vec<(u32, Bound)>, ReuseSlots<DispatchSlot>, rustc_hash::FxBuildHasher>,
    >,
    scratch: Vec<(u32, Bound)>,
    pub(super) formats: Vec<(usize, &'static str)>,
}

impl BindingCache {
    pub(super) fn begin(&mut self) {
        self.submission += 1;
    }

    pub(super) fn frame(&mut self, frame: u64) {
        self.frame = frame;
        let cutoff = frame.saturating_sub(BINDING_IDLE_FRAMES - 1);
        self.groups.retain(|_, groups| {
            groups.retain(|_, slots| slots.retire(cutoff));
            !groups.is_empty()
        });
    }

    #[allow(clippy::too_many_arguments)]
    fn group(
        &mut self,
        device: &wgpu::Device,
        pre_stage_uploads: &mut Vec<u8>,
        pre_stage_copies: &mut Vec<super::StageCopy>,
        gpu: &KernelGpu,
        bindings: &[(u32, Bound)],
        properties: &[(crate::protocol::PropName, PropertyValue)],
        globals: &[(crate::protocol::PropName, PropertyValue)],
        globals_index: &crate::protocol::owned::NameIndex,
        reversed_z: bool,
        vulkan_strict_shadow_compare: bool,
    ) -> wgpu::BindGroup {
        let groups = match self.groups.get_mut(&gpu.layout) {
            Some(g) => g,
            None => self.groups.entry(gpu.layout.clone()).or_default(),
        };
        let slots = match groups.get_mut(bindings) {
            Some(slots) => slots,
            None => groups.entry(bindings.to_vec()).or_default(),
        };
        let generated = |binding| !bindings.iter().any(|(index, _)| *index == binding);
        let distinct = gpu
            .kernel
            .blocks
            .iter()
            .any(|block| generated(block.binding));
        let slot = slots.claim(self.submission, self.frame, distinct, || {
            let uniforms: Vec<_> = gpu
                .kernel
                .blocks
                .iter()
                .enumerate()
                .filter(|(_, block)| generated(block.binding))
                .map(|(index, block)| {
                    let size = (block.size.max(16) as usize).next_multiple_of(4);
                    (
                        index,
                        UniformSlot {
                            buffer: device.create_buffer(&wgpu::BufferDescriptor {
                                label: Some("unbound kernel uniforms"),
                                size: size as u64,
                                usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
                                mapped_at_creation: false,
                            }),
                            data: vec![0; size],
                        },
                    )
                })
                .collect();
            // Samplers and binding groups are created only when a reusable slot is first needed.
            let samplers: Vec<_> = bindings
                .iter()
                .filter_map(|(_, binding)| match binding {
                    Bound::Sampler(_, key) => Some(super::super::resources::create_sampler(
                        device,
                        *key,
                        reversed_z,
                        vulkan_strict_shadow_compare,
                    )),
                    _ => None,
                })
                .collect();
            let mut samplers = samplers.iter();
            let mut entries: Vec<_> = bindings
                .iter()
                .map(|(binding, resource)| wgpu::BindGroupEntry {
                    binding: *binding,
                    resource: match resource {
                        Bound::Buffer(buffer, offset, size) => {
                            wgpu::BindingResource::Buffer(wgpu::BufferBinding {
                                buffer,
                                offset: *offset,
                                size: *size,
                            })
                        }
                        Bound::View(_, view) => wgpu::BindingResource::TextureView(view),
                        Bound::Sampler(_, _) => {
                            wgpu::BindingResource::Sampler(samplers.next().unwrap())
                        }
                    },
                })
                .collect();
            entries.extend(uniforms.iter().map(|(index, slot)| wgpu::BindGroupEntry {
                binding: gpu.kernel.blocks[*index].binding,
                resource: slot.buffer.as_entire_binding(),
            }));
            let group = device.create_bind_group(&wgpu::BindGroupDescriptor {
                label: Some("unbound kernel"),
                layout: &gpu.layout,
                entries: &entries,
            });
            DispatchSlot { uniforms, group }
        });
        for (index, uniform) in &mut slot.uniforms {
            uniform.data.fill(0);
            for (u, &u_name) in gpu.kernel.blocks[*index]
                .uniforms
                .iter()
                .zip(&gpu.block_uniform_names[*index])
            {
                if let Some(v) =
                    UnityRenderer::dispatch_value(properties, globals, globals_index, u_name)
                {
                    write_uniform(u, v, &mut uniform.data);
                }
            }
            let copy = super::StageCopy::append(
                pre_stage_uploads,
                &uniform.buffer,
                0,
                &uniform.data,
                uniform.data.len(),
            );
            pre_stage_copies.push(copy);
        }
        slot.group.clone()
    }

    pub(super) fn release_texture(&mut self, texture: &wgpu::Texture) {
        for groups in self.groups.values_mut() {
            groups.retain(|bindings, _| !bindings.iter().any(|(_, binding)| matches!(binding, Bound::View(Some(source), _) | Bound::Sampler(Some(source), _) if source == texture)));
        }
    }

    pub(super) fn release_sampler(&mut self, texture: &wgpu::Texture) {
        for groups in self.groups.values_mut() {
            groups.retain(|bindings, _| !bindings.iter().any(|(_, binding)| matches!(binding, Bound::Sampler(Some(source), _) if source == texture)));
        }
    }

    fn release_buffer(&mut self, buffer: &wgpu::Buffer) {
        for groups in self.groups.values_mut() {
            groups.retain(|bindings, _| !bindings.iter().any(|(_, binding)| matches!(binding, Bound::Buffer(source, _, _) if source == buffer)));
        }
    }
}

#[derive(Clone, Hash, PartialEq, Eq)]
pub(super) struct KernelKey {
    pub(super) file: String,
    pub(super) kernel: String,
    pub(super) keywords: Vec<String>,
    pub(super) formats: Vec<(String, String)>,
}

pub(super) struct KernelLookup<'a> {
    pub(super) file: &'a str,
    pub(super) kernel: &'a str,
    pub(super) keywords: &'a [crate::protocol::PropName],
    pub(super) formats: &'a [(usize, &'static str)],
    pub(super) properties: &'a [(crate::protocol::PropName, PropertyValue)],
}

impl std::hash::Hash for KernelLookup<'_> {
    fn hash<H: std::hash::Hasher>(&self, state: &mut H) {
        self.file.hash(state);
        self.kernel.hash(state);
        self.keywords.len().hash(state);
        for kw in self.keywords {
            kw.as_str().hash(state);
        }
        self.formats.len().hash(state);
        for (index, format) in self.formats {
            (self.properties[*index].0.as_str(), *format).hash(state);
        }
    }
}

impl hashbrown::Equivalent<KernelKey> for KernelLookup<'_> {
    fn equivalent(&self, key: &KernelKey) -> bool {
        key.file == self.file
            && key.kernel == self.kernel
            && key.keywords.len() == self.keywords.len()
            && key
                .keywords
                .iter()
                .zip(self.keywords)
                .all(|(a, b)| a.as_str() == b.as_str())
            && key.formats.len() == self.formats.len()
            && key
                .formats
                .iter()
                .zip(self.formats)
                .all(|((name, format), (index, expected))| {
                    name.as_str() == self.properties[*index].0.as_str() && format == expected
                })
    }
}

/// Compiled kernels by source, selected keywords and actual writable texture formats.
pub(super) type KernelCache = hashbrown::HashMap<KernelKey, Result<Arc<KernelGpu>, String>>;

/// naga's name of a texture format a kernel writes (its RW textures are compiled in it).
pub(crate) fn storage_format_name(format: wgpu::TextureFormat) -> Option<&'static str> {
    use wgpu::TextureFormat as F;
    Some(match format.remove_srgb_suffix() {
        F::R8Unorm => "R8Unorm",
        F::Rg8Unorm => "Rg8Unorm",
        F::R16Unorm => "R16Unorm",
        F::R16Float => "R16Float",
        F::R32Float => "R32Float",
        F::R32Uint => "R32Uint",
        F::R32Sint => "R32Sint",
        F::Rg16Unorm => "Rg16Unorm",
        F::Rg16Float => "Rg16Float",
        F::Rg32Float => "Rg32Float",
        F::Rgba8Unorm => "Rgba8Unorm",
        F::R8Snorm => "R8Snorm",
        F::Rg8Snorm => "Rg8Snorm",
        F::Rgba8Snorm => "Rgba8Snorm",
        F::R16Snorm => "R16Snorm",
        F::Rg16Snorm => "Rg16Snorm",
        F::Rgba16Snorm => "Rgba16Snorm",
        F::Rgb10a2Uint => "Rgb10a2Uint",
        F::Rgba16Unorm => "Rgba16Unorm",
        F::Rgba16Float => "Rgba16Float",
        F::Rgba32Float => "Rgba32Float",
        F::Rgb10a2Unorm => "Rgb10a2Unorm",
        F::Rg11b10Ufloat => "Rg11b10Ufloat",
        F::Rgba32Uint => "Rgba32Uint",
        F::Rgba32Sint => "Rgba32Sint",
        F::R8Uint => "R8Uint",
        F::R8Sint => "R8Sint",
        F::R16Uint => "R16Uint",
        F::R16Sint => "R16Sint",
        F::Rg8Uint => "Rg8Uint",
        F::Rg8Sint => "Rg8Sint",
        F::Rg16Uint => "Rg16Uint",
        F::Rg16Sint => "Rg16Sint",
        F::Rg32Uint => "Rg32Uint",
        F::Rg32Sint => "Rg32Sint",
        F::Rgba8Uint => "Rgba8Uint",
        F::Rgba8Sint => "Rgba8Sint",
        F::Rgba16Uint => "Rgba16Uint",
        F::Rgba16Sint => "Rgba16Sint",
        _ => return None,
    })
}

pub(crate) fn wgsl_storage_format_keyword(name: &str) -> Option<&'static str> {
    Some(match name {
        "R8Unorm" => "r8unorm",
        "Rg8Unorm" => "rg8unorm",
        "R16Unorm" => "r16unorm",
        "R16Float" => "r16float",
        "R32Float" => "r32float",
        "R32Uint" => "r32uint",
        "R32Sint" => "r32sint",
        "Rg16Unorm" => "rg16unorm",
        "Rg16Float" => "rg16float",
        "Rg32Float" => "rg32float",
        "Rgba8Unorm" => "rgba8unorm",
        "R8Snorm" => "r8snorm",
        "Rg8Snorm" => "rg8snorm",
        "Rgba8Snorm" => "rgba8snorm",
        "R16Snorm" => "r16snorm",
        "Rg16Snorm" => "rg16snorm",
        "Rgba16Snorm" => "rgba16snorm",
        "Rgb10a2Uint" => "rgb10a2uint",
        "Rgba16Unorm" => "rgba16unorm",
        "Rgba16Float" => "rgba16float",
        "Rgba32Float" => "rgba32float",
        "Rgb10a2Unorm" => "rgb10a2unorm",
        "Rg11b10Ufloat" => "rg11b10ufloat",
        "Rgba32Uint" => "rgba32uint",
        "Rgba32Sint" => "rgba32sint",
        "R8Uint" => "r8uint",
        "R8Sint" => "r8sint",
        "R16Uint" => "r16uint",
        "R16Sint" => "r16sint",
        "Rg8Uint" => "rg8uint",
        "Rg8Sint" => "rg8sint",
        "Rg16Uint" => "rg16uint",
        "Rg16Sint" => "rg16sint",
        "Rg32Uint" => "rg32uint",
        "Rg32Sint" => "rg32sint",
        "Rgba8Uint" => "rgba8uint",
        "Rgba8Sint" => "rgba8sint",
        "Rgba16Uint" => "rgba16uint",
        "Rgba16Sint" => "rgba16sint",
        "Bgra8Unorm" => "bgra8unorm",
        _ => return None,
    })
}

/// Specializes storage texture formats in a precompiled WGSL compute kernel to match the actual
/// bound `RenderTexture` formats on this dispatch without requiring a runtime HLSL recompile.
fn specialize_precompiled_kernel_formats(
    kernel: Arc<CompiledKernel>,
    formats: &[(String, String)],
) -> Arc<CompiledKernel> {
    if formats.is_empty() {
        return kernel;
    }
    let needs_change = kernel.resources.iter().any(|r| {
        matches!(&r.kind, ResourceKind::StorageTexture { format, .. }
            if formats.iter().any(|(n, f)| n == &r.name && f != format))
    });
    if !needs_change {
        return kernel;
    }

    let mut cloned = (*kernel).clone();
    for r in &mut cloned.resources {
        let ResourceKind::StorageTexture { format, .. } = &mut r.kind else {
            continue;
        };
        let Some((_, target_fmt)) = formats.iter().find(|(n, _)| n == &r.name) else {
            continue;
        };
        if target_fmt == format {
            continue;
        }
        let (Some(old_kw), Some(new_kw)) = (
            wgsl_storage_format_keyword(format),
            wgsl_storage_format_keyword(target_fmt),
        ) else {
            continue;
        };
        let binding_tag = format!("@binding({})", r.binding);
        let Some(tag_pos) = cloned.wgsl.find(&binding_tag) else {
            continue;
        };
        let rest = &cloned.wgsl[tag_pos..];
        let Some(semi_rel) = rest.find(';') else {
            continue;
        };
        let decl = &rest[..semi_rel];
        let Some(ts_rel) = decl.find("texture_storage_") else {
            continue;
        };
        let old_token = format!("<{old_kw},");
        let new_token = format!("<{new_kw},");
        if let Some(tok_rel) = decl[ts_rel..].find(&old_token) {
            let abs_start = tag_pos + ts_rel + tok_rel;
            let abs_end = abs_start + old_token.len();
            cloned.wgsl.replace_range(abs_start..abs_end, &new_token);
            *format = target_fmt.clone();
        }
    }
    Arc::new(cloned)
}

pub(crate) fn wgpu_storage_format(name: &str) -> wgpu::TextureFormat {
    use wgpu::TextureFormat as F;
    match name {
        "R8Unorm" => F::R8Unorm,
        "Rg8Unorm" => F::Rg8Unorm,
        "R16Unorm" => F::R16Unorm,
        "R16Float" => F::R16Float,
        "R32Float" => F::R32Float,
        "R32Uint" => F::R32Uint,
        "R32Sint" => F::R32Sint,
        "Rg16Unorm" => F::Rg16Unorm,
        "Rg16Float" => F::Rg16Float,
        "Rg32Float" => F::Rg32Float,
        "R8Snorm" => F::R8Snorm,
        "Rg8Snorm" => F::Rg8Snorm,
        "Rgba8Snorm" => F::Rgba8Snorm,
        "R16Snorm" => F::R16Snorm,
        "Rg16Snorm" => F::Rg16Snorm,
        "Rgba16Snorm" => F::Rgba16Snorm,
        "Rgb10a2Uint" => F::Rgb10a2Uint,
        "Rgba16Unorm" => F::Rgba16Unorm,
        "Rgba16Float" => F::Rgba16Float,
        "Rgba32Float" => F::Rgba32Float,
        "Rgba32Uint" => F::Rgba32Uint,
        "Rgba32Sint" => F::Rgba32Sint,
        "Rgb10a2Unorm" => F::Rgb10a2Unorm,
        "Rg11b10Ufloat" => F::Rg11b10Ufloat,
        "R8Uint" => F::R8Uint,
        "R8Sint" => F::R8Sint,
        "R16Uint" => F::R16Uint,
        "R16Sint" => F::R16Sint,
        "Rg8Uint" => F::Rg8Uint,
        "Rg8Sint" => F::Rg8Sint,
        "Rg16Uint" => F::Rg16Uint,
        "Rg16Sint" => F::Rg16Sint,
        "Rg32Uint" => F::Rg32Uint,
        "Rg32Sint" => F::Rg32Sint,
        "Rgba8Uint" => F::Rgba8Uint,
        "Rgba8Sint" => F::Rgba8Sint,
        "Rgba16Uint" => F::Rgba16Uint,
        "Rgba16Sint" => F::Rgba16Sint,
        _ => F::Rgba8Unorm,
    }
}

fn view_dimension(dim: TextureDim) -> wgpu::TextureViewDimension {
    super::super::compiled::view_dimension(dim)
}

/// Writes a uniform's value (floats as Unity stores them: matrices column-major) at its offset,
/// converted to its scalar type; arrays element by element at their stride.
fn write_uniform(u: &Uniform, value: &PropertyValue, out: &mut [u8]) {
    let mut put = |at: usize, v: f32, exact: Option<i32>| {
        if at + 4 > out.len() {
            return;
        }
        let bytes = match u.scalar {
            unbound_shaders::Scalar::Float => v.to_le_bytes(),
            unbound_shaders::Scalar::Int => exact.unwrap_or(v as i32).to_le_bytes(),
            unbound_shaders::Scalar::Uint => {
                (exact.map_or(v as i64, i64::from) as u32).to_le_bytes()
            }
        };
        out[at..at + 4].copy_from_slice(&bytes);
    };
    let (rows, columns) = (u.rows.max(1) as usize, u.columns.max(1) as usize);
    let element = |data: &[f32], base: usize, put: &mut dyn FnMut(usize, f32, Option<i32>)| {
        if columns > 1 {
            for c in 0..columns {
                for r in 0..rows {
                    if let Some(v) = data.get(c * 4 + r) {
                        put(base + c * 16 + r * 4, *v, None);
                    }
                }
            }
        } else {
            for r in 0..rows {
                if let Some(v) = data.get(r) {
                    put(base + r * 4, *v, None);
                }
            }
        }
    };
    let offset = u.offset as usize;
    match value {
        PropertyValue::Int(i) => put(offset, *i as f32, Some(*i)),
        PropertyValue::Float(f) => put(offset, *f, None),
        PropertyValue::Vector(v) => element(v, offset, &mut put),
        PropertyValue::Matrix(m) => element(m, offset, &mut put),
        // SetFloats/SetInts: consecutive values from the uniform's offset, as Unity copies them
        // into the constant buffer (array elements are 16 bytes apart there).
        PropertyValue::Array {
            components: 0,
            data,
        } => {
            for (i, v) in data.iter().enumerate() {
                put(offset + i * 4, *v, None);
            }
        }
        PropertyValue::Array { components, data } => {
            let n = (*components).max(1) as usize;
            let count = (u.count.max(1) as usize).min(data.len() / n);
            let stride = if u.count > 1 { u.stride as usize } else { 0 };
            for i in 0..count {
                element(&data[i * n..(i + 1) * n], offset + i * stride, &mut put);
            }
        }
        _ => {}
    }
}

impl UnityRenderer {
    /// A new zeroed buffer (replacing one of the same handle).
    pub(super) fn create_buffer(&mut self, handle: u64, size: u64, usage: u32) {
        self.release_buffer(handle);
        let mut flags = wgpu::BufferUsages::STORAGE
            | wgpu::BufferUsages::COPY_DST
            | wgpu::BufferUsages::COPY_SRC;
        if usage & buffer::VERTEX != 0 {
            flags |= wgpu::BufferUsages::VERTEX;
        }
        // Any buffer can be read as indices (RenderPrimitivesIndexed's documented example binds a
        // Structured one) or hold indirect arguments when the adapter supports INDIRECT_EXECUTION;
        // the managed side checks what Unity allows.
        flags |= wgpu::BufferUsages::INDEX;
        if self.gpu.indirect_execution {
            flags |= wgpu::BufferUsages::INDIRECT;
        }
        if usage & buffer::CONSTANT != 0 {
            flags |= wgpu::BufferUsages::UNIFORM;
        }
        let size = size.max(4).next_multiple_of(4);
        let buffer = self.gpu.device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("unbound buffer"),
            size,
            usage: flags,
            mapped_at_creation: false,
        });
        let shadow = (usage & buffer::CONSTANT != 0).then(|| vec![0u8; size as usize]);
        let counter = (usage & (buffer::APPEND | buffer::COUNTER) != 0).then(|| {
            self.gpu.device.create_buffer(&wgpu::BufferDescriptor {
                label: Some("unbound buffer counter"),
                size: 4,
                usage: wgpu::BufferUsages::STORAGE
                    | wgpu::BufferUsages::COPY_DST
                    | wgpu::BufferUsages::COPY_SRC,
                mapped_at_creation: false,
            })
        });
        let has_shadow = shadow.is_some();
        let prev = self.resources.buffers.insert(
            handle,
            GpuBuffer {
                revision: 0,
                buffer,
                size,
                shadow,
                counter,
                counter_used: false,
            },
        );
        if prev.as_ref().is_some_and(|b| b.shadow.is_some()) {
            self.shader_state.shadow_buffer_count =
                self.shader_state.shadow_buffer_count.saturating_sub(1);
        }
        if has_shadow {
            self.shader_state.shadow_buffer_count += 1;
        }
        self.refresh_has_global_shadow_buffer();
    }

    /// Sets an Append or Counter buffer's hidden counter in exact stream order using coalesced
    /// staging copies rather than forcing a queue submission.
    pub(super) fn set_counter_staged(
        &mut self,
        handle: u64,
        value: u32,
        passes: &mut Vec<Op>,
        open: &mut bool,
    ) {
        let counter = match self
            .resources
            .buffers
            .get(&handle)
            .map(|b| b.counter.clone())
        {
            Some(Some(counter)) => counter,
            Some(None) => {
                self.warn_once(super::WarnKey::One(super::WarnKind::NoCounter, handle), || {
                    format!("buffer {handle} has no counter (not an Append or Counter buffer): its counter value is not set")
                });
                return;
            }
            None => {
                self.warn_once(
                    super::WarnKey::One(super::WarnKind::UnknownBuffer, handle),
                    || format!("a counter value for unknown buffer {handle}: dropped"),
                );
                return;
            }
        };
        let bytes = value.to_le_bytes();
        let hazard = self.batch.pending_buffer_handles.contains(&handle);
        let staged_bytes = self.batch.pre_stage_uploads.len() + self.batch.staging_uploads.len();
        if !hazard && staged_bytes + bytes.len() <= super::MAX_STAGING_BATCH_BYTES {
            let copy = super::StageCopy::append(
                &mut self.batch.pre_stage_uploads,
                &counter,
                0,
                &bytes,
                bytes.len(),
            );
            self.batch.pre_stage_copies.push(copy);
            self.batch.pre_stage_buffer_handles.insert(handle);
            return;
        }
        if !hazard {
            if self.batch.pre_stage_buffer_handles.contains(&handle) {
                self.flush_ops(passes, open);
            }
            self.gpu.queue.write_buffer(&counter, 0, &bytes);
            return;
        }
        if staged_bytes + bytes.len() > super::MAX_STAGING_BATCH_BYTES {
            self.flush_ops(passes, open);
            let copy = super::StageCopy::append(
                &mut self.batch.pre_stage_uploads,
                &counter,
                0,
                &bytes,
                bytes.len(),
            );
            self.batch.pre_stage_copies.push(copy);
            self.batch.pre_stage_buffer_handles.insert(handle);
            return;
        }
        let copy = super::StageCopy::append(
            &mut self.batch.staging_uploads,
            &counter,
            0,
            &bytes,
            bytes.len(),
        );
        passes.push(Op::StageCopy(copy));
        *open = false;
    }

    /// A copy of `size` bytes between buffers, or `None` (logged) when it cannot be made: the
    /// buffers must exist, the ranges fit and offsets be multiples of 4. A partial final word
    /// uses the padding present in both backing allocations.
    pub(super) fn plan_buffer_copy(
        &mut self,
        source: u64,
        source_offset: u64,
        destination: u64,
        destination_offset: u64,
        size: u64,
    ) -> Option<BufferCopyOp> {
        let (Some(s), Some(d)) = (
            self.resources.buffers.get(&source),
            self.resources.buffers.get(&destination),
        ) else {
            self.warn_once(super::WarnKey::Two(super::WarnKind::CopyBufMissing, source, destination), || {
                format!("a copy between buffers {source} and {destination}, one of which does not exist: skipped")
            });
            return None;
        };
        if source == destination {
            // Unity copies a buffer onto itself as nothing; wgpu refuses the same buffer twice.
            if source_offset != destination_offset {
                self.warn_once(super::WarnKey::One(super::WarnKind::CopyBufSelf, source), || {
                    format!("a copy within buffer {source} between different offsets is not supported: skipped")
                });
            }
            return None;
        }
        let Some(copy_size) = size.checked_add(3).map(|n| n & !3) else {
            self.warn_once(
                super::WarnKey::Two(super::WarnKind::CopyBufRange, source, destination),
                || "a buffer copy size exceeds the supported range: skipped".into(),
            );
            return None;
        };
        let fits = source_offset
            .checked_add(copy_size)
            .is_some_and(|e| e <= s.size)
            && destination_offset
                .checked_add(copy_size)
                .is_some_and(|e| e <= d.size);
        if !fits || (source_offset | destination_offset) % 4 != 0 {
            self.warn_once(super::WarnKey::Two(super::WarnKind::CopyBufRange, source, destination), || {
                format!("a copy of {size} bytes from buffer {source} at {source_offset} to buffer {destination} at {destination_offset} does not fit or is not 4-byte aligned: skipped")
            });
            return None;
        }
        Some(BufferCopyOp {
            source: s.buffer.clone(),
            source_offset,
            destination: d.buffer.clone(),
            destination_offset,
            size: copy_size,
        })
    }

    /// The copy of an Append or Counter buffer's counter into another buffer at byte `offset`:
    /// a buffer copy, or at an offset that is not a multiple of 4 (which Unity writes too) a
    /// one-thread pass that merges the counter's bytes into the two words it spans.
    pub(super) fn plan_counter_copy(
        &mut self,
        source: u64,
        destination: u64,
        offset: u32,
    ) -> Option<Op> {
        let counter = self
            .resources
            .buffers
            .get(&source)
            .map(|b| (b.counter.clone(), b.counter_used));
        let copies_unused = self.gpu.conventions.copies_unused_counters;
        let counter = match counter {
            Some((Some(counter), used)) if used || copies_unused => counter,
            // A counter no dispatch has used yet: nothing is written, as on the Editor's
            // OpenGL Core device (`DeviceConventions::copies_unused_counters`).
            Some((Some(_), _)) => return None,
            _ => {
                self.warn_once(super::WarnKey::One(super::WarnKind::NoCounter, source), || {
                    format!("buffer {source} has no counter (not an Append or Counter buffer): its count is not copied")
                });
                return None;
            }
        };
        let Some(d) = self.resources.buffers.get(&destination) else {
            self.warn_once(
                super::WarnKey::One(super::WarnKind::UnknownBuffer, destination),
                || format!("a count copied into unknown buffer {destination}: dropped"),
            );
            return None;
        };
        let destination_buffer = d.buffer.clone();
        let offset = offset as u64;
        if offset + 4 > d.size {
            self.warn_once(super::WarnKey::One(super::WarnKind::CopyCountRange, destination), || {
                format!("a count copied into buffer {destination} at byte {offset}, past its end: skipped")
            });
            return None;
        }
        if offset % 4 == 0 {
            return Some(Op::BufferCopy(BufferCopyOp {
                source: counter,
                source_offset: 0,
                destination: destination_buffer,
                destination_offset: offset,
                size: 4,
            }));
        }
        let (pipeline, layout) = self.unaligned_count_pipeline();
        let parameters = self
            .gpu
            .device
            .create_buffer_init(&wgpu::util::BufferInitDescriptor {
                label: Some("unbound unaligned count"),
                contents: &[offset as u32, 0, 0, 0].map(u32::to_le_bytes).concat(),
                usage: wgpu::BufferUsages::UNIFORM,
            });
        let bind_group = self
            .gpu
            .device
            .create_bind_group(&wgpu::BindGroupDescriptor {
                label: Some("unbound unaligned count"),
                layout: &layout,
                entries: &[
                    wgpu::BindGroupEntry {
                        binding: 0,
                        resource: counter.as_entire_binding(),
                    },
                    wgpu::BindGroupEntry {
                        binding: 1,
                        resource: destination_buffer.as_entire_binding(),
                    },
                    wgpu::BindGroupEntry {
                        binding: 2,
                        resource: parameters.as_entire_binding(),
                    },
                ],
            });
        Some(Op::Dispatch(DispatchOp {
            pipeline,
            bind_group,
            groups: [1, 1, 1],
            indirect: None,
        }))
    }

    fn unaligned_count_pipeline(&mut self) -> (wgpu::ComputePipeline, wgpu::BindGroupLayout) {
        if let Some((pipeline, layout)) = &self.shaders.unaligned_count {
            return (pipeline.clone(), layout.clone());
        }
        const SOURCE: &str = r#"
@group(0) @binding(0) var<storage, read> counter: array<u32>;
@group(0) @binding(1) var<storage, read_write> destination: array<u32>;
struct Parameters { offset: u32 }
@group(0) @binding(2) var<uniform> parameters: Parameters;
@compute @workgroup_size(1)
fn main() {
    let value = counter[0];
    let word = parameters.offset / 4u;
    let shift = (parameters.offset % 4u) * 8u;
    let low = (1u << shift) - 1u;
    destination[word] = (destination[word] & low) | (value << shift);
    destination[word + 1u] = (destination[word + 1u] & ~low) | (value >> (32u - shift));
}
"#;
        let storage = |binding, read_only| wgpu::BindGroupLayoutEntry {
            binding,
            visibility: wgpu::ShaderStages::COMPUTE,
            ty: wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Storage { read_only },
                has_dynamic_offset: false,
                min_binding_size: None,
            },
            count: None,
        };
        let layout = self
            .gpu
            .device
            .create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
                label: Some("unbound unaligned count"),
                entries: &[
                    storage(0, true),
                    storage(1, false),
                    wgpu::BindGroupLayoutEntry {
                        binding: 2,
                        visibility: wgpu::ShaderStages::COMPUTE,
                        ty: wgpu::BindingType::Buffer {
                            ty: wgpu::BufferBindingType::Uniform,
                            has_dynamic_offset: false,
                            min_binding_size: None,
                        },
                        count: None,
                    },
                ],
            });
        let pipeline_layout =
            self.gpu
                .device
                .create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
                    label: Some("unbound unaligned count"),
                    bind_group_layouts: &[Some(&layout)],
                    immediate_size: 0,
                });
        let _pso_scope = crate::stage_profile::scope_pso();
        let module = self
            .gpu
            .device
            .create_shader_module(wgpu::ShaderModuleDescriptor {
                label: Some("unbound unaligned count"),
                source: wgpu::ShaderSource::Wgsl(SOURCE.into()),
            });
        let pipeline =
            self.gpu
                .device
                .create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
                    label: Some("unbound unaligned count"),
                    layout: Some(&pipeline_layout),
                    module: &module,
                    entry_point: Some("main"),
                    compilation_options: Default::default(),
                    cache: self.gpu.pipeline_cache.as_deref().map(
                        crate::vulkan_pipeline_cache::VulkanPipelineCache::wgpu_cache_for_create,
                    ),
                });
        drop(_pso_scope);
        self.shaders.unaligned_count = Some((pipeline.clone(), layout.clone()));
        (pipeline, layout)
    }

    /// Writes `data` into buffer `handle` at `offset` in exact stream order using coalesced
    /// staging copies rather than forcing a queue submission per write.
    pub(super) fn write_buffer_staged(
        &mut self,
        handle: u64,
        offset: u64,
        data: &[u8],
        passes: &mut Vec<Op>,
        open: &mut bool,
    ) {
        let Some(b) = self.resources.buffers.get_mut(&handle) else {
            self.warn_once(
                super::WarnKey::One(super::WarnKind::UnknownBuffer, handle),
                || format!("data for unknown buffer {handle}: dropped"),
            );
            return;
        };
        let end = (offset + data.len() as u64).min(b.size);
        if end <= offset {
            return;
        }
        let aligned_offset = (offset / 4) * 4;
        if aligned_offset != offset {
            self.warn_once(super::WarnKey::One(super::WarnKind::BufAlign, handle), || {
                "a buffer write at an offset that is not a multiple of 4 bytes is not supported: dropped".into()
            });
            return;
        }
        let raw_len = (end - offset) as usize;
        let padded_len = raw_len.next_multiple_of(4).min((b.size - offset) as usize);
        if let Some(shadow) = &mut b.shadow {
            let at = offset as usize;
            shadow[at..at + raw_len].copy_from_slice(&data[..raw_len]);
            if padded_len > raw_len {
                shadow[at + raw_len..at + padded_len].fill(0);
            }
        }
        b.revision = b.revision.wrapping_add(1);
        let dst = b.buffer.clone();
        let slice = &data[..raw_len];
        let hazard = self.batch.pending_buffer_handles.contains(&handle);
        let staged_bytes = self.batch.pre_stage_uploads.len() + self.batch.staging_uploads.len();
        if padded_len <= super::MAX_COALESCED_UPLOAD_BYTES {
            if staged_bytes + padded_len > super::MAX_STAGING_BATCH_BYTES {
                self.flush_ops(passes, open);
                let copy = super::StageCopy::append(
                    &mut self.batch.pre_stage_uploads,
                    &dst,
                    offset,
                    slice,
                    padded_len,
                );
                self.batch.pre_stage_copies.push(copy);
                self.batch.pre_stage_buffer_handles.insert(handle);
                return;
            }
            if hazard {
                let copy = super::StageCopy::append(
                    &mut self.batch.staging_uploads,
                    &dst,
                    offset,
                    slice,
                    padded_len,
                );
                passes.push(Op::StageCopy(copy));
                *open = false;
            } else {
                let copy = super::StageCopy::append(
                    &mut self.batch.pre_stage_uploads,
                    &dst,
                    offset,
                    slice,
                    padded_len,
                );
                self.batch.pre_stage_copies.push(copy);
                self.batch.pre_stage_buffer_handles.insert(handle);
            }
            return;
        } else if hazard || self.batch.pre_stage_buffer_handles.contains(&handle) {
            // Oversized upload (> MAX_COALESCED_UPLOAD_BYTES) with prior in-batch or pre-stage
            // references: flush queued work first so direct `queue.write_buffer` stays strictly
            // ordered after them.
            self.flush_ops(passes, open);
        }
        if padded_len == raw_len {
            self.gpu.queue.write_buffer(&dst, offset, slice);
        } else {
            let mut bytes = Vec::with_capacity(padded_len);
            bytes.extend_from_slice(slice);
            bytes.resize(padded_len, 0);
            self.gpu.queue.write_buffer(&dst, offset, &bytes);
        }
    }

    pub(super) fn release_buffer(&mut self, handle: u64) {
        self.evict_buffer_groups(handle);
        self.batch.indirect_args.cache.retain(|k, _| k.0 != handle);
        if let Some(buffer) = self.resources.buffers.remove(&handle) {
            if buffer.shadow.is_some() {
                self.shader_state.shadow_buffer_count =
                    self.shader_state.shadow_buffer_count.saturating_sub(1);
                self.refresh_has_global_shadow_buffer();
            }
            self.shaders.compute_bindings.release_buffer(&buffer.buffer);
            if let Some(counter) = buffer.counter {
                self.shaders.compute_bindings.release_buffer(&counter);
            }
        }
    }

    /// A buffer's bytes after everything queued.
    pub fn read_buffer(&mut self, handle: u64, offset: u64, size: u64) -> Option<Vec<u8>> {
        self.flush_deferred();
        let b = self.resources.buffers.get(&handle)?;
        let start = (offset / 4) * 4;
        let end = offset
            .saturating_add(size)
            .min(b.size)
            .next_multiple_of(4)
            .min(b.size);
        if end <= start {
            return Some(Vec::new());
        }
        let source = b.buffer.clone();
        self.read_gpu_data(
            end - start,
            "unbound read buffer",
            |encoder, staging| {
                encoder.copy_buffer_to_buffer(&source, start, staging, 0, end - start)
            },
            |data| {
                let skip = (offset - start) as usize;
                let take = (size as usize).min(data.len().saturating_sub(skip));
                Some(data[skip..skip + take].to_vec())
            },
        )
    }

    /// Enqueues an asynchronous GPU buffer copy in strict command-stream order without blocking.
    pub(super) fn enqueue_buffer_readback(&mut self, id: u64, handle: u64, offset: u64, size: u64) {
        let Some(b) = self.resources.buffers.get(&handle) else {
            self.resources.readback_hub.finish_immediate(id, None);
            return;
        };
        let start = (offset / 4) * 4;
        let end = offset
            .saturating_add(size)
            .min(b.size)
            .next_multiple_of(4)
            .min(b.size);
        if end <= start {
            self.resources
                .readback_hub
                .finish_immediate(id, Some(Vec::new()));
            return;
        }
        let copy_len = end - start;
        let source = b.buffer.clone();
        let Some(staging) = self
            .resources
            .readback_hub
            .acquire_staging(copy_len, self.frame.frame_number)
        else {
            self.resources.readback_hub.finish_immediate(id, None);
            return;
        };
        self.batch.pending_buffer_handles.insert(handle);
        self.batch.deferred_open = false;
        self.batch.deferred_passes.push(Op::AsyncReadback(Some(
            super::readback::PendingReadback {
                id,
                copy: super::readback::PendingCopy::Buffer { source, start },
                staging,
                copy_len,
                decode: super::readback::ReadbackDecode::Buffer {
                    skip: (offset - start) as usize,
                    size: size as usize,
                },
            },
        )));
        if self.exceeds_pending_budget(&self.batch.deferred_passes) {
            self.flush_deferred();
        }
    }

    /// Marker callbacks track GPU completion without retaining one allocation per fence.
    pub fn graphics_fence(&mut self, insert: bool) -> Result<u64, String> {
        use std::sync::atomic::Ordering;
        if insert {
            let had_pending = self.has_pending_work();
            self.flush_deferred();
            self.gpu.fence_issued += 1;
            let sequence = self.gpu.fence_issued;
            self.signal_graphics_fence(sequence, !had_pending);
            Ok(sequence)
        } else {
            self.gpu
                .device
                .poll(wgpu::PollType::Poll)
                .map_err(|e| e.to_string())?;
            Ok(self.gpu.fence_completed.load(Ordering::Acquire))
        }
    }

    /// A shader's passes under the active pipeline (see [`crate::materials::Resolver::describe`]).
    pub fn shader_passes(&mut self, shader: &str) -> String {
        self.shaders.resolver.describe(shader)
    }

    /// A kernel's thread group size.
    pub fn kernel_threads(
        &mut self,
        file: &str,
        kernel: &str,
        keywords: &[String],
    ) -> Result<[u32; 3], String> {
        let interned: Vec<crate::protocol::PropName> = keywords
            .iter()
            .map(|k| crate::protocol::PropName::intern(k))
            .collect();
        Ok(self
            .kernel(file, kernel, &interned, &[], &[])?
            .kernel
            .workgroup_size)
    }

    fn kernel(
        &mut self,
        file: &str,
        kernel: &str,
        keywords: &[crate::protocol::PropName],
        formats: &[(usize, &'static str)],
        properties: &[(crate::protocol::PropName, PropertyValue)],
    ) -> Result<Arc<KernelGpu>, String> {
        let lookup = KernelLookup {
            file,
            kernel,
            keywords,
            formats,
            properties,
        };
        if let Some(found) = self.shaders.kernels.get(&lookup) {
            return found.clone();
        }
        let owned_keywords: Vec<String> = keywords.iter().map(|k| k.as_str().to_string()).collect();
        let key = KernelKey {
            file: file.into(),
            kernel: kernel.into(),
            keywords: owned_keywords,
            formats: formats
                .iter()
                .map(|(index, format)| {
                    (properties[*index].0.as_str().to_string(), (*format).into())
                })
                .collect(),
        };
        let built = self.build_kernel(file, kernel, &key.keywords, &key.formats);
        if let Err(e) = &built {
            tracing::error!("compute kernel `{kernel}` of {file} cannot run: {e}");
        }
        self.shaders.kernels.insert(key, built.clone());
        built
    }

    fn build_kernel(
        &mut self,
        file: &str,
        kernel: &str,
        keywords: &[String],
        formats: &[(String, String)],
    ) -> Result<Arc<KernelGpu>, String> {
        let compiled = if let Some(bundle) = self.shaders.compiled.precompiled()
            && let Some(hit) = bundle.lookup_compute(file, kernel, keywords)
        {
            specialize_precompiled_kernel_formats(hit, formats)
        } else {
            #[cfg(feature = "runtime-shader-compile")]
            {
                let source =
                    std::fs::read_to_string(file).map_err(|e| format!("reading {file}: {e}"))?;
                let program = ComputeProgram {
                    file: file.into(),
                    source,
                };
                let compiler = self
                    .shaders
                    .compiled
                    .compiler()
                    .ok_or("shaders cannot be compiled on this machine")?;
                compiler
                    .compile_kernel(&program, kernel, keywords, formats)
                    .map_err(|e| format!("{e:#}"))?
            }
            #[cfg(not(feature = "runtime-shader-compile"))]
            {
                let _ = formats;
                return Err(format!(
                    "precompiled compute kernel `{file}`::{kernel} not found in bundle"
                ));
            }
        };
        Ok(build_kernel_gpu(
            &self.gpu.device,
            self.gpu.pipeline_cache.as_deref(),
            file,
            kernel,
            compiled,
        ))
    }

    /// A property of a dispatch: its own, else the global one (via O(1) `globals_index`).
    #[inline]
    fn dispatch_value<'a>(
        properties: &'a [(PropName, PropertyValue)],
        globals: &'a [(PropName, PropertyValue)],
        globals_index: &crate::protocol::owned::NameIndex,
        name: PropName,
    ) -> Option<&'a PropertyValue> {
        if let Some((_, v)) = properties.iter().find(|(n, _)| *n == name) {
            return Some(v);
        }
        globals_index.find(globals, name)
    }

    /// The pipeline and bindings of a dispatch, or `None` (logged) when it cannot run.
    pub(super) fn plan_dispatch(
        &mut self,
        d: &commands::Dispatch,
        keywords: &[crate::protocol::PropName],
        properties: &[(crate::protocol::PropName, PropertyValue)],
    ) -> Option<Op> {
        if self.shader_state.globals_index_revision != self.shader_state.globals_revision {
            self.shader_state
                .globals_index
                .refresh(&self.shader_state.globals);
            self.shader_state.globals_index_revision = self.shader_state.globals_revision;
        }
        // RW textures compile in the formats of the textures bound to them.
        let mut formats = std::mem::take(&mut self.shaders.compute_bindings.formats);
        collect_dispatch_formats(&self.resources.textures, properties, &mut formats);
        let gpu = self.kernel(
            d.file.as_str(),
            d.kernel.as_str(),
            keywords,
            &formats,
            properties,
        );
        self.shaders.compute_bindings.formats = formats;
        let gpu = gpu.ok()?;
        let space = self.targets.color_space;
        let mut bound = std::mem::take(&mut self.shaders.compute_bindings.scratch);
        bound.clear();
        let result = (|| {
            for ((block, &block_name), &(offset_name, size_name)) in gpu
                .kernel
                .blocks
                .iter()
                .zip(&gpu.block_names)
                .zip(&gpu.constant_names)
            {
                // Bind the original GPU buffer so earlier GPU writes remain ordered and visible.
                if let Some(PropertyValue::Buffer(handle)) = Self::dispatch_value(
                    properties,
                    &self.shader_state.globals,
                    &self.shader_state.globals_index,
                    block_name,
                ) {
                    let integer = |name: PropName| match Self::dispatch_value(
                        properties,
                        &self.shader_state.globals,
                        &self.shader_state.globals_index,
                        name,
                    ) {
                        Some(PropertyValue::Int(value)) => (*value).max(0) as u64,
                        _ => 0,
                    };
                    let offset = integer(offset_name);
                    let size = integer(size_name);
                    let valid = self.resources.buffers.get(handle).filter(|b| {
                        b.buffer.usage().contains(wgpu::BufferUsages::UNIFORM)
                            && offset.is_multiple_of(
                                self.gpu.device.limits().min_uniform_buffer_offset_alignment as u64,
                            )
                            && size >= block.size.max(16) as u64
                            && offset.checked_add(size).is_some_and(|end| end <= b.size)
                    });
                    let Some(buffer) = valid else {
                        self.warn_once(
                            super::WarnKey::NamedTwo(
                                super::WarnKind::KernelConstant,
                                d.kernel,
                                PropName::intern(&block.name),
                            ),
                            || format!("kernel `{}`: constant buffer `{}` is missing, too small, unaligned or lacks Constant usage: the dispatch is skipped", d.kernel, block.name),
                        );
                        return None;
                    };
                    self.batch.pending_buffer_handles.insert(*handle);
                    bound.push((
                        block.binding,
                        Bound::Buffer(buffer.buffer.clone(), offset, wgpu::BufferSize::new(size)),
                    ));
                    continue;
                }
            }
            for (resource_index, r) in gpu.kernel.resources.iter().enumerate() {
                let value = Self::dispatch_value(
                    properties,
                    &self.shader_state.globals,
                    &self.shader_state.globals_index,
                    gpu.resource_names[resource_index],
                );
                match &r.kind {
                    ResourceKind::Buffer { .. }
                        if gpu.counter_owner_names[resource_index].is_some() =>
                    {
                        // The hidden counter of the buffer bound to the name before the suffix.
                        let owner_prop = gpu.counter_owner_names[resource_index].unwrap();
                        let owner = owner_prop.as_str();
                        let bound_to = match Self::dispatch_value(
                            properties,
                            &self.shader_state.globals,
                            &self.shader_state.globals_index,
                            owner_prop,
                        ) {
                            Some(PropertyValue::Buffer(h)) => Some(*h),
                            _ => None,
                        };
                        let counter = bound_to
                            .and_then(|h| self.resources.buffers.get_mut(&h))
                            .and_then(|b| {
                                b.counter_used |= b.counter.is_some();
                                b.counter.clone()
                            });
                        let Some(counter) = counter else {
                            self.warn_once(
                                super::WarnKey::NamedTwo(super::WarnKind::KernelCount, d.kernel, owner_prop),
                                || {
                            format!(
                                "kernel `{}` uses the counter of buffer `{owner}`, which is not set or not an Append or Counter buffer: the dispatch is skipped",
                                d.kernel
                            )
                        });
                            return None;
                        };
                        if let Some(h) = bound_to {
                            self.batch.pending_buffer_handles.insert(h);
                        }
                        bound.push((r.binding, Bound::Buffer(counter, 0, None)));
                    }
                    ResourceKind::Buffer { read_only } => {
                        let buf_handle = match value {
                            Some(PropertyValue::Buffer(h)) => Some(*h),
                            _ => None,
                        };
                        let Some(b) = buf_handle.and_then(|h| self.resources.buffers.get_mut(&h))
                        else {
                            self.warn_once(
                                super::WarnKey::NamedTwo(
                                    super::WarnKind::KernelBuf,
                                    d.kernel,
                                    gpu.resource_names[resource_index],
                                ),
                                || {
                                format!(
                                    "kernel `{}`: buffer `{}` is not set: the dispatch is skipped",
                                    d.kernel, r.name
                                )
                            });
                            return None;
                        };
                        if !read_only {
                            b.revision = b.revision.wrapping_add(1);
                        }
                        let gpu_buf = b.buffer.clone();
                        if let Some(h) = buf_handle {
                            self.batch.pending_buffer_handles.insert(h);
                        }
                        bound.push((r.binding, Bound::Buffer(gpu_buf, 0, None)));
                    }
                    ResourceKind::Texture {
                        dim,
                        sample,
                        multisampled,
                    } => {
                        let raw_handle = match value {
                            Some(PropertyValue::Texture { handle, .. }) => *handle,
                            Some(PropertyValue::Image { handle, .. }) => *handle,
                            _ => 0,
                        };
                        let (handle, element) = crate::protocol::handle::split_element(raw_handle);
                        self.mark_pending_texture(handle);
                        if *multisampled {
                            let kind = match sample.as_str() {
                                "sint" => unbound_shaders::SampleKind::Sint,
                                "uint" => unbound_shaders::SampleKind::Uint,
                                "depth" => unbound_shaders::SampleKind::Depth,
                                _ => unbound_shaders::SampleKind::Float,
                            };
                            let view = if element == crate::protocol::handle::Element::Stencil
                                && sample == "uint"
                                && *dim == TextureDim::D2
                            {
                                self.stencil_element_view(handle, true)
                            } else {
                                self.multisampled_view(raw_handle, *dim, kind, space)
                            };
                            let Some(view) = view else {
                                self.warn_once(
                                    super::WarnKey::NamedTwo(
                                        super::WarnKind::KernelMultisampled,
                                        d.kernel,
                                        gpu.resource_names[resource_index],
                                    ),
                                    || format!(
                                    "kernel `{}`: multisampled texture `{}` requires a compatible 2D bindTextureMS render texture: the dispatch is skipped", d.kernel, r.name));
                                return None;
                            };
                            bound
                                .push((r.binding, Bound::View(Some(view.texture().clone()), view)));
                            continue;
                        }
                        if element == crate::protocol::handle::Element::Stencil {
                            if sample == "uint" && *dim == TextureDim::D2 {
                                let (source, view) = match self.stencil_element_view(handle, false)
                                {
                                    Some(view) => (Some(view.texture().clone()), view),
                                    None => (None, self.integer_default(false)),
                                };
                                bound.push((r.binding, Bound::View(source, view)));
                                continue;
                            }
                            let view = match sample.as_str() {
                                "sint" | "uint" if *dim == TextureDim::D2 => {
                                    self.integer_default(sample == "sint")
                                }
                                "sint" | "uint" => {
                                    self.warn_once(
                                        super::WarnKey::NamedTwo(
                                            super::WarnKind::KernelIntDim,
                                            d.kernel,
                                            gpu.resource_names[resource_index],
                                        ),
                                        || format!("kernel `{}`: missing or incompatible integer texture `{}` ({dim:?}): the dispatch is skipped", d.kernel, r.name),
                                    );
                                    return None;
                                }
                                "depth" if matches!(*dim, TextureDim::D2 | TextureDim::Cube) => {
                                    self.depth_default(*dim == TextureDim::Cube)
                                }
                                "depth" => {
                                    self.warn_once(
                                        super::WarnKey::NamedTwo(
                                            super::WarnKind::KernelDepthArray,
                                            d.kernel,
                                            gpu.resource_names[resource_index],
                                        ),
                                        || format!("kernel `{}`: depth texture `{}` ({dim:?}) has no depth texture of its shape: the dispatch is skipped", d.kernel, r.name),
                                    );
                                    return None;
                                }
                                _ => self.dim_default(*dim, "white"),
                            };
                            bound.push((r.binding, Bound::View(None, view)));
                            continue;
                        }
                        // A depth slot (compared, or read as depth): the texture's depth buffer when
                        // its shape is the slot's, else a far-plane default, as graphics programs
                        // read one (the float copy of a depth target is not a depth texture).
                        if sample == "depth" {
                            let cube_slot = *dim == TextureDim::Cube;
                            let depth = self
                                .resources
                                .textures
                                .get(&handle)
                                .filter(|t| texture_dimension(t) == *dim)
                                .and_then(|t| Some((t.texture.clone(), t.depth_sample.clone()?)));
                            let (source, view) = match depth {
                                Some((texture, view)) => (Some(texture), view),
                                // The far-plane default is 2D or a cube: an array slot without a
                                // depth texture of its shape is skipped.
                                None if !matches!(*dim, TextureDim::D2 | TextureDim::Cube) => {
                                    self.warn_once(
                                        super::WarnKey::NamedTwo(
                                            super::WarnKind::KernelDepthArray,
                                            d.kernel,
                                            gpu.resource_names[resource_index],
                                        ),
                                        || format!("kernel `{}`: depth texture `{}` ({dim:?}) has no depth texture of its shape: the dispatch is skipped", d.kernel, r.name),
                                    );
                                    return None;
                                }
                                None => {
                                    if handle != 0 {
                                        self.warn_once(
                                            super::WarnKey::NamedTwoHandle(
                                                super::WarnKind::KernelDepth,
                                                d.kernel,
                                                gpu.resource_names[resource_index],
                                                handle,
                                            ),
                                            || format!("kernel `{}`: depth texture `{}` is given render texture {handle}, which has no depth buffer of the slot's shape: it reads the far plane", d.kernel, r.name),
                                        );
                                    }
                                    (None, self.depth_default(cube_slot))
                                }
                            };
                            bound.push((r.binding, Bound::View(source, view)));
                            continue;
                        }
                        if element == crate::protocol::handle::Element::Depth {
                            if sample != "sint" && sample != "uint" && *dim == TextureDim::D2 {
                                let created = self.fill_depth_copy(handle);
                                if let Some(view) = self.depth_element_view(handle) {
                                    let dirty = self
                                        .resources
                                        .textures
                                        .get(&handle)
                                        .is_some_and(|t| t.depth_copy_dirty);
                                    if created || dirty {
                                        self.batch.depth_reads.remove(&handle);
                                        if !self.batch.dispatch_fills.contains(&handle) {
                                            self.batch.dispatch_fills.push(handle);
                                        }
                                    }
                                    bound.push((
                                        r.binding,
                                        Bound::View(Some(view.texture().clone()), view),
                                    ));
                                    continue;
                                }
                            }
                            let view = match sample.as_str() {
                                "sint" | "uint" if *dim == TextureDim::D2 => {
                                    self.integer_default(sample == "sint")
                                }
                                "sint" | "uint" => {
                                    self.warn_once(
                                        super::WarnKey::NamedTwo(
                                            super::WarnKind::KernelIntDim,
                                            d.kernel,
                                            gpu.resource_names[resource_index],
                                        ),
                                        || format!("kernel `{}`: missing or incompatible integer texture `{}` ({dim:?}): the dispatch is skipped", d.kernel, r.name),
                                    );
                                    return None;
                                }
                                _ => self.dim_default(*dim, "white"),
                            };
                            bound.push((r.binding, Bound::View(None, view)));
                            continue;
                        }
                        // Integer textures are read by 2D integer slots of their signedness; any
                        // other pairing with an integer slot or texture reads the slot's default.
                        let wanted = match sample.as_str() {
                            "sint" => Some(wgpu::TextureSampleType::Sint),
                            "uint" => Some(wgpu::TextureSampleType::Uint),
                            _ => None,
                        };
                        let has = self
                            .resources
                            .textures
                            .get(&handle)
                            .and_then(|t| t.texture.format().sample_type(None, None))
                            .filter(|t| {
                                matches!(
                                    t,
                                    wgpu::TextureSampleType::Sint | wgpu::TextureSampleType::Uint
                                )
                            });
                        // A depth-only target read as floats reads its filled copy: create it if
                        // missing and queue a lazy depth copy only when depth has been modified
                        // since the last copy.
                        if wanted.is_none() && *dim == TextureDim::D2 {
                            let created = self.fill_depth_copy(handle);
                            let dirty = self.resources.textures.get(&handle).is_some_and(|t| {
                                t.format == 5 && t.depth_copy.is_some() && t.depth_copy_dirty
                            });
                            if created || dirty {
                                self.batch.depth_reads.remove(&handle);
                                if !self.batch.dispatch_fills.contains(&handle) {
                                    self.batch.dispatch_fills.push(handle);
                                }
                            }
                        }
                        let actual = self
                            .resources
                            .textures
                            .get(&handle)
                            .filter(|t| texture_dimension(t) == *dim);
                        let (source, view) = if let Some(texture) = actual.filter(|_| wanted == has)
                        {
                            (
                                Some(texture.texture.clone()),
                                self.sampled_texture_view(texture, space),
                            )
                        } else {
                            if handle != 0 && (wanted.is_some() || has.is_some()) {
                                self.warn_once(
                                    super::WarnKey::NamedTwoHandle(
                                        super::WarnKind::KernelInt,
                                        d.kernel,
                                        gpu.resource_names[resource_index],
                                        handle,
                                    ),
                                    || format!("kernel `{}`: texture `{}` ({sample}) cannot read render texture {handle} of another texel type: it reads its default", d.kernel, r.name),
                                );
                            }
                            let view = match wanted {
                                Some(w) if *dim == TextureDim::D2 => {
                                    self.integer_default(w == wgpu::TextureSampleType::Sint)
                                }
                                Some(_) => {
                                    self.warn_once(
                                        super::WarnKey::NamedTwo(
                                            super::WarnKind::KernelIntDim,
                                            d.kernel,
                                            gpu.resource_names[resource_index],
                                        ),
                                        || format!("kernel `{}`: missing or incompatible integer texture `{}` ({dim:?}): the dispatch is skipped", d.kernel, r.name),
                                    );
                                    return None;
                                }
                                None if *dim == TextureDim::D2 => {
                                    self.texture_or_default(0, "white").view_for(space).clone()
                                }
                                None => self.dim_default(*dim, "white"),
                            };
                            (None, view)
                        };
                        bound.push((r.binding, Bound::View(source, view)));
                    }
                    ResourceKind::StorageTexture { dim, format, .. } => {
                        let (handle, mip) = match value {
                            Some(PropertyValue::Image { handle, mip }) => (*handle, *mip),
                            Some(PropertyValue::Texture { handle, .. }) => (*handle, 0),
                            _ => (0, 0),
                        };
                        self.mark_pending_texture(handle);
                        let Some(t) = self.resources.textures.get(&handle) else {
                            self.warn_once(
                                super::WarnKey::NamedTwo(
                                    super::WarnKind::KernelTex,
                                    d.kernel,
                                    gpu.resource_names[resource_index],
                                ),
                                || {
                            format!(
                                "kernel `{}`: RW texture `{}` is not set: the dispatch is skipped",
                                d.kernel, r.name
                            )
                        });
                            return None;
                        };
                        if !t.random_write {
                            self.warn_once(super::WarnKey::One(super::WarnKind::KernelUav, handle), || {
                            format!(
                                "kernel `{}` writes texture `{}`, which is not a random-write target (RenderTexture.enableRandomWrite): skipped",
                                d.kernel, r.name
                            )
                        });
                            return None;
                        }
                        let actual_fmt = t.texture.format();
                        let expected_fmt = wgpu_storage_format(format);
                        if actual_fmt.remove_srgb_suffix() != expected_fmt {
                            self.warn_once(
                                super::WarnKey::NamedTwoHandle(
                                    super::WarnKind::KernelUavDim,
                                    d.kernel,
                                    gpu.resource_names[resource_index],
                                    handle,
                                ),
                                || {
                                    format!(
                                        "kernel `{}`: RW texture `{}` format {:?} does not match storage binding {:?}: the dispatch is skipped",
                                        d.kernel, r.name, actual_fmt, expected_fmt,
                                    )
                                },
                            );
                            return None;
                        }
                        let dimension = if t.volume {
                            TextureDim::D3
                        } else if t.layers > 1 {
                            TextureDim::D2Array
                        } else {
                            TextureDim::D2
                        };
                        if mip < 0 || dimension != *dim || mip as usize >= t.storage_views.len() {
                            self.warn_once(
                                super::WarnKey::Three(
                                    super::WarnKind::KernelUavDim,
                                    handle,
                                    mip as u64,
                                    *dim as u64,
                                ),
                                || format!("kernel `{}`: RW texture `{}` has an incompatible dimension or mip {mip}: the dispatch is skipped", d.kernel, r.name),
                            );
                            return None;
                        }
                        bound.push((
                            r.binding,
                            Bound::View(
                                Some(t.texture.clone()),
                                t.storage_views[mip as usize].clone(),
                            ),
                        ));
                    }
                    ResourceKind::Sampler {
                        comparison,
                        unfiltered,
                        ..
                    } => {
                        let texture = gpu.sampler_texture_names[resource_index].and_then(
                            |(tex_name, alt_name)| match Self::dispatch_value(
                                properties,
                                &self.shader_state.globals,
                                &self.shader_state.globals_index,
                                tex_name,
                            )
                            .or_else(|| {
                                Self::dispatch_value(
                                    properties,
                                    &self.shader_state.globals,
                                    &self.shader_state.globals_index,
                                    alt_name,
                                )
                            }) {
                                Some(
                                    PropertyValue::Texture { handle, .. }
                                    | PropertyValue::Image { handle, .. },
                                ) => self
                                    .resources
                                    .textures
                                    .get(&crate::protocol::handle::split(*handle).0),
                                _ => None,
                            },
                        );
                        let source = texture.map(|texture| texture.texture.clone());
                        let key = texture
                            .map(|texture| texture.sampler_key)
                            .unwrap_or_else(|| {
                                gpu.sampler_defaults[resource_index].expect("sampler fallback")
                            });
                        // A comparison sampler compares less-or-equal through the texture's state,
                        // as a graphics program's does (mirrored with a reversed depth buffer).
                        let key = if *comparison {
                            let state = texture
                                .filter(|t| t.depth_texture.is_some())
                                .and_then(|t| t.depth_compare);
                            let compare = super::resources::depth_comparison_mode(
                                state,
                                texture.is_none(),
                                self.gpu.conventions.compute_depth_sampler_state
                                    && self.gpu.stored_depth_reads,
                            );
                            if self.gpu.conventions.compute_depth_sampler_state
                                && !self.gpu.stored_depth_reads
                                && state == Some(false)
                                && texture.is_some()
                            {
                                self.warn_once(
                                    super::WarnKey::Tag(super::WarnKind::StoredDepthCompare),
                                    super::resources::stored_depth_warning,
                                );
                            }
                            super::SamplerKey { compare, ..key }
                        } else {
                            key
                        };
                        // One sampling an integer texture reads texels unfiltered.
                        let key = if *unfiltered {
                            super::SamplerKey {
                                filter: 0,
                                aniso: 1,
                                ..key
                            }
                        } else {
                            key
                        };
                        bound.push((r.binding, Bound::Sampler(source, key)));
                    }
                }
            }
            bound.sort_by_key(|(binding, _)| *binding);
            let indirect = match d.indirect {
                None => None,
                Some((args, offset)) => {
                    if !self.gpu.indirect_execution {
                        self.warn_once(
                            super::WarnKey::One(super::WarnKind::IndirectUnsupported, 1),
                            || {
                                "indirect compute dispatch skipped: adapter lacks INDIRECT_EXECUTION support"
                                    .to_string()
                            },
                        );
                        return None;
                    }
                    let fits = self
                        .resources
                        .buffers
                        .get(&args)
                        .map(|b| (b.buffer.clone(), offset as u64 + 12 <= b.size));
                    match fits {
                        Some((buffer, true)) if offset % 4 == 0 => {
                            self.batch.pending_buffer_handles.insert(args);
                            Some((buffer, offset as u64))
                        }
                        _ => {
                            self.warn_once(super::WarnKey::One(super::WarnKind::KernelArgs, args), || {
                            format!(
                                "kernel `{}`: the indirect arguments at byte {offset} of buffer {args} do not exist, fit or align to 4 bytes: the dispatch is skipped",
                                d.kernel
                            )
                        });
                            return None;
                        }
                    }
                }
            };
            let bind_group = self.shaders.compute_bindings.group(
                &self.gpu.device,
                &mut self.batch.pre_stage_uploads,
                &mut self.batch.pre_stage_copies,
                &gpu,
                &bound,
                properties,
                &self.shader_state.globals,
                &self.shader_state.globals_index,
                self.gpu.conventions.reversed_z,
                self.gpu.vulkan_strict_shadow_compare,
            );
            Some(Op::Dispatch(DispatchOp {
                pipeline: gpu.pipeline.clone(),
                bind_group,
                groups: d.groups,
                indirect,
            }))
        })();
        self.shaders.compute_bindings.scratch = bound;
        result
    }
}

/// Collects sorted `(property_index, storage_format_name)` pairs for every RW texture bound on a
/// compute dispatch so `KernelLookup` and `KernelKey` specialize kernels identically.
pub(super) fn collect_dispatch_formats(
    textures: &FxHashMap<u64, crate::resources::GpuTexture>,
    properties: &[(PropName, PropertyValue)],
    out: &mut Vec<(usize, &'static str)>,
) {
    out.clear();
    for (index, (_, value)) in properties.iter().enumerate() {
        if let PropertyValue::Image { handle, .. } = value
            && let Some(t) = textures.get(handle)
            && let Some(f) = storage_format_name(t.texture.format())
        {
            out.push((index, f));
        }
    }
    if out.len() > 1 {
        out.sort_unstable_by(|(a, af), (b, bf)| {
            (properties[*a].0.as_str(), af).cmp(&(properties[*b].0.as_str(), bf))
        });
    }
}

/// Builds a [`KernelGpu`] (bind group layout, shader module, compute pipeline, and interned
/// resource names) from a compiled compute kernel. Shared by synchronous dispatch execution and
/// parallel batch pre-compilation.
pub(super) fn build_kernel_gpu(
    device: &wgpu::Device,
    pipeline_cache: Option<&crate::vulkan_pipeline_cache::VulkanPipelineCache>,
    file: &str,
    kernel: &str,
    compiled: Arc<CompiledKernel>,
) -> Arc<KernelGpu> {
    let mut entries: Vec<wgpu::BindGroupLayoutEntry> = Vec::new();
    let entry = |binding: u32, ty: wgpu::BindingType| wgpu::BindGroupLayoutEntry {
        binding,
        visibility: wgpu::ShaderStages::COMPUTE,
        ty,
        count: None,
    };
    for block in &compiled.blocks {
        entries.push(entry(
            block.binding,
            wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Uniform,
                has_dynamic_offset: false,
                min_binding_size: None,
            },
        ));
    }
    for r in &compiled.resources {
        let ty = match &r.kind {
            ResourceKind::Buffer { read_only } => wgpu::BindingType::Buffer {
                ty: wgpu::BufferBindingType::Storage {
                    read_only: *read_only,
                },
                has_dynamic_offset: false,
                min_binding_size: None,
            },
            ResourceKind::Texture {
                dim,
                sample,
                multisampled,
            } => wgpu::BindingType::Texture {
                sample_type: match sample.as_str() {
                    "sint" => wgpu::TextureSampleType::Sint,
                    "uint" => wgpu::TextureSampleType::Uint,
                    "depth" => wgpu::TextureSampleType::Depth,
                    _ => wgpu::TextureSampleType::Float {
                        filterable: !multisampled,
                    },
                },
                view_dimension: view_dimension(*dim),
                multisampled: *multisampled,
            },
            ResourceKind::StorageTexture {
                dim,
                format,
                write_only,
            } => wgpu::BindingType::StorageTexture {
                access: if *write_only {
                    wgpu::StorageTextureAccess::WriteOnly
                } else {
                    wgpu::StorageTextureAccess::ReadWrite
                },
                format: wgpu_storage_format(format),
                view_dimension: view_dimension(*dim),
            },
            ResourceKind::Sampler {
                comparison,
                unfiltered,
                ..
            } => wgpu::BindingType::Sampler(if *comparison {
                wgpu::SamplerBindingType::Comparison
            } else if *unfiltered {
                wgpu::SamplerBindingType::NonFiltering
            } else {
                wgpu::SamplerBindingType::Filtering
            }),
        };
        entries.push(entry(r.binding, ty));
    }
    entries.sort_by_key(|e| e.binding);
    let layout = device.create_bind_group_layout(&wgpu::BindGroupLayoutDescriptor {
        label: Some("unbound kernel"),
        entries: &entries,
    });
    let pipeline_layout = device.create_pipeline_layout(&wgpu::PipelineLayoutDescriptor {
        label: Some("unbound kernel"),
        bind_group_layouts: &[Some(&layout)],
        immediate_size: 0,
    });
    let _pso_scope = crate::stage_profile::scope_pso();
    // SAFETY: Compute kernels are compiled from trusted project HLSL sources by
    // `unbound-shaders` using `compiled::shader_runtime_checks()`.
    let module = unsafe {
        device.create_shader_module_trusted(
            wgpu::ShaderModuleDescriptor {
                label: Some(kernel),
                source: wgpu::ShaderSource::Wgsl(compiled.wgsl.clone().into()),
            },
            crate::compiled::shader_runtime_checks(),
        )
    };
    let pipeline = device.create_compute_pipeline(&wgpu::ComputePipelineDescriptor {
        label: Some(kernel),
        layout: Some(&pipeline_layout),
        module: &module,
        entry_point: Some(&compiled.entry),
        compilation_options: Default::default(),
        cache: pipeline_cache
            .map(crate::vulkan_pipeline_cache::VulkanPipelineCache::wgpu_cache_for_create),
    });
    drop(_pso_scope);
    tracing::info!(
        "compute kernel `{kernel}` of {file}: compiled ({})",
        if compiled.keywords.is_empty() {
            "no keywords".to_string()
        } else {
            compiled.keywords.join(" ")
        }
    );
    let sampler_defaults = compiled
        .resources
        .iter()
        .map(|resource| match &resource.kind {
            ResourceKind::Sampler { comparison, .. } => {
                let key = match unbound_shaders::InlineSampler::parse(&resource.name) {
                    Ok(Some(state)) => super::SamplerKey::inline(state),
                    Ok(None) => super::SamplerKey::LINEAR_CLAMP,
                    Err(wrong) => {
                        tracing::error!(
                            "compute kernel `{kernel}` of {file}: {wrong}; the sampler is bilinear and clamped unless a texture's state replaces it"
                        );
                        super::SamplerKey::LINEAR_CLAMP
                    }
                };
                Some(super::SamplerKey {
                    compare: if *comparison { 4 } else { 0 },
                    ..key
                })
            }
            _ => None,
        })
        .collect();
    let block_names: Vec<PropName> = compiled
        .blocks
        .iter()
        .map(|b| PropName::intern(&b.name))
        .collect();
    let block_uniform_names: Vec<Vec<PropName>> = compiled
        .blocks
        .iter()
        .map(|b| {
            b.uniforms
                .iter()
                .map(|u| PropName::intern(&u.name))
                .collect()
        })
        .collect();
    let constant_names: Vec<(PropName, PropName)> = compiled
        .blocks
        .iter()
        .map(|block| {
            (
                PropName::intern(&format!("{}{}", block.name, CONSTANT_OFFSET_SUFFIX)),
                PropName::intern(&format!("{}@size", block.name)),
            )
        })
        .collect();
    let resource_names: Vec<PropName> = compiled
        .resources
        .iter()
        .map(|r| PropName::intern(&r.name))
        .collect();
    let counter_owner_names: Vec<Option<PropName>> = compiled
        .resources
        .iter()
        .map(|r| r.name.strip_suffix(COUNTER_SUFFIX).map(PropName::intern))
        .collect();
    let sampler_texture_names: Vec<Option<(PropName, PropName)>> = compiled
        .resources
        .iter()
        .map(|resource| match &resource.kind {
            ResourceKind::Sampler {
                texture: Some(name),
                ..
            } => Some((
                PropName::intern(name),
                PropName::intern(&format!("_{name}")),
            )),
            _ => None,
        })
        .collect();
    Arc::new(KernelGpu {
        sampler_defaults,
        block_names,
        block_uniform_names,
        constant_names,
        resource_names,
        counter_owner_names,
        sampler_texture_names,
        kernel: compiled,
        layout,
        pipeline,
    })
}

fn texture_dimension(texture: &super::super::resources::GpuTexture) -> TextureDim {
    if texture.volume {
        TextureDim::D3
    } else if texture.cube_array {
        TextureDim::CubeArray
    } else if texture.cube {
        TextureDim::Cube
    } else if texture.layers > 1 {
        TextureDim::D2Array
    } else {
        TextureDim::D2
    }
}

/// Encodes a contiguous run of planned dispatches into a single compute pass, skipping redundant
/// pipeline and bind-group switches while preserving wgpu's per-dispatch resource barriers.
pub(super) fn encode_batch<'a>(
    encoder: &mut wgpu::CommandEncoder,
    dispatches: impl IntoIterator<Item = &'a DispatchOp>,
    timestamp_writes: Option<wgpu::ComputePassTimestampWrites<'_>>,
) {
    let mut pass = encoder.begin_compute_pass(&wgpu::ComputePassDescriptor {
        label: Some("unbound dispatch"),
        timestamp_writes,
    });
    let mut current_pipeline: Option<&wgpu::ComputePipeline> = None;
    let mut current_group: Option<&wgpu::BindGroup> = None;
    for d in dispatches {
        if current_pipeline != Some(&d.pipeline) {
            pass.set_pipeline(&d.pipeline);
            current_pipeline = Some(&d.pipeline);
        }
        if current_group != Some(&d.bind_group) {
            pass.set_bind_group(0, &d.bind_group, &[]);
            current_group = Some(&d.bind_group);
        }
        match &d.indirect {
            Some((buffer, offset)) => pass.dispatch_workgroups_indirect(buffer, *offset),
            None => {
                let [x, y, z] = d.groups;
                pass.dispatch_workgroups(x, y, z);
            }
        }
    }
}

/// Encodes a planned buffer copy.
pub(super) fn encode_copy(encoder: &mut wgpu::CommandEncoder, c: &BufferCopyOp) {
    encoder.copy_buffer_to_buffer(
        &c.source,
        c.source_offset,
        &c.destination,
        c.destination_offset,
        c.size,
    );
}

#[cfg(test)]
mod tests {

    #[test]
    fn dispatch_slots_reuse_resources_when_order_rotates() {
        let mut pools: FxHashMap<usize, ReuseSlots<usize>> = FxHashMap::default();
        let mut allocations = 0;
        for frame in 1..=256 {
            for position in 0..256 {
                let resource = (position + frame as usize) % 256;
                let slot = pools
                    .entry(resource)
                    .or_default()
                    .claim(frame, frame, true, || {
                        allocations += 1;
                        resource
                    });
                assert_eq!(*slot, resource);
            }
        }
        assert_eq!(allocations, 256);
        assert_eq!(
            pools.values().map(|pool| pool.slots.len()).sum::<usize>(),
            256
        );
    }

    #[test]
    fn dispatch_slots_preserve_submission_contents_and_retire_idle_slots() {
        let mut pool = ReuseSlots::default();
        for index in 0..4 {
            assert_eq!(*pool.claim(1, 1, true, || index), index);
        }
        assert_eq!(*pool.claim(2, 2, true, || 99), 0);
        assert_eq!(*pool.claim(2, 2, false, || 99), 0);
        assert!(pool.retire(2));
        assert_eq!(pool.slots.len(), 1);
        assert!(!pool.retire(3));
    }

    #[test]
    fn dispatch_slots_bound_rotating_repetition_history() {
        let mut pools: FxHashMap<usize, ReuseSlots<()>> = FxHashMap::default();
        for frame in 1u64..=256 {
            let resource = frame as usize % 64;
            for _ in 0..64 {
                pools
                    .entry(resource)
                    .or_default()
                    .claim(frame, frame, true, || ());
            }
            let cutoff = frame.saturating_sub(BINDING_IDLE_FRAMES - 1);
            pools.retain(|_, pool| pool.retire(cutoff));
            assert!(
                pools.values().map(|pool| pool.slots.len()).sum::<usize>()
                    <= BINDING_IDLE_FRAMES as usize * 64
            );
        }
    }

    #[test]
    fn kernel_lookup_uses_names_and_formats_independently_of_property_order() {
        let mut cache = hashbrown::HashMap::new();
        cache.insert(
            KernelKey {
                file: "volume.compute".into(),
                kernel: "Fill".into(),
                keywords: vec!["QUALITY".into()],
                formats: vec![("Target".into(), "R32Float".into())],
            },
            17,
        );
        let keywords = vec![crate::protocol::PropName::from("QUALITY")];
        let first = vec![
            (
                crate::protocol::PropName::from("Bias"),
                PropertyValue::Float(1.0),
            ),
            (
                crate::protocol::PropName::from("Target"),
                PropertyValue::Image { handle: 3, mip: 0 },
            ),
        ];
        let second = vec![
            (
                crate::protocol::PropName::from("Target"),
                PropertyValue::Image { handle: 9, mip: 1 },
            ),
            (
                crate::protocol::PropName::from("Bias"),
                PropertyValue::Float(2.0),
            ),
        ];
        for (properties, index) in [(&first, 1), (&second, 0)] {
            let formats = [(index, "R32Float")];
            let lookup = KernelLookup {
                file: "volume.compute",
                kernel: "Fill",
                keywords: &keywords,
                formats: &formats,
                properties,
            };
            assert_eq!(cache.get(&lookup), Some(&17));
            let changed = [(index, "Rgba32Float")];
            assert_eq!(
                cache.get(&KernelLookup {
                    formats: &changed,
                    ..lookup
                }),
                None
            );
        }
    }
    use super::*;

    /// A kernel's RW texture of a normalized 16-bit format binds in that format, not RGBA8, so the
    /// bind group matches the texture the renderer stores.
    #[test]
    fn normalized_16_bit_storage_formats_round_trip() {
        use wgpu::TextureFormat as F;
        for (format, name) in [
            (F::R16Unorm, "R16Unorm"),
            (F::Rg16Unorm, "Rg16Unorm"),
            (F::Rgba16Unorm, "Rgba16Unorm"),
            (F::R16Snorm, "R16Snorm"),
            (F::Rg16Snorm, "Rg16Snorm"),
            (F::Rgba16Snorm, "Rgba16Snorm"),
            (F::Rgb10a2Uint, "Rgb10a2Uint"),
        ] {
            assert_eq!(storage_format_name(format), Some(name));
            assert_eq!(wgpu_storage_format(name), format);
        }
        // Every named format binds as itself.
        for format in [
            F::R8Unorm,
            F::Rg8Unorm,
            F::R16Float,
            F::R32Float,
            F::R32Uint,
            F::R32Sint,
            F::Rg16Float,
            F::Rg32Float,
            F::Rgba8Unorm,
            F::Rgba16Float,
            F::Rgba32Float,
            F::Rgb10a2Unorm,
            F::Rg11b10Ufloat,
        ] {
            let name = storage_format_name(format).unwrap();
            assert_eq!(wgpu_storage_format(name), format, "{name}");
            assert!(wgsl_storage_format_keyword(name).is_some(), "{name}");
        }
    }

    #[test]
    fn specialize_precompiled_kernel_rewrites_matching_storage_binding_only() {
        let base = Arc::new(CompiledKernel {
            wgsl: "@group(0) @binding(12)\nvar _Other: texture_storage_2d<rgba32float, write>;\n@group(0) @binding(13)\nvar _Out: texture_storage_2d<rgba32float, write>;\n".into(),
            entry: "main".into(),
            workgroup_size: [8, 8, 1],
            blocks: Vec::new(),
            resources: vec![
                unbound_shaders::compute::KernelResource {
                    name: "_Other".into(),
                    binding: 12,
                    kind: ResourceKind::StorageTexture {
                        dim: TextureDim::D2,
                        format: "Rgba32Float".into(),
                        write_only: true,
                    },
                },
                unbound_shaders::compute::KernelResource {
                    name: "_Out".into(),
                    binding: 13,
                    kind: ResourceKind::StorageTexture {
                        dim: TextureDim::D2,
                        format: "Rgba32Float".into(),
                        write_only: true,
                    },
                },
            ],
            keywords: Vec::new(),
        });
        let specialized =
            specialize_precompiled_kernel_formats(base, &[("_Out".into(), "Rgb10a2Unorm".into())]);
        assert!(
            specialized
                .wgsl
                .contains("var _Other: texture_storage_2d<rgba32float, write>;")
        );
        assert!(
            specialized
                .wgsl
                .contains("var _Out: texture_storage_2d<rgb10a2unorm, write>;")
        );
        match &specialized.resources[1].kind {
            ResourceKind::StorageTexture { format, .. } => assert_eq!(format, "Rgb10a2Unorm"),
            other => panic!("unexpected resource kind: {other:?}"),
        }
    }
}
