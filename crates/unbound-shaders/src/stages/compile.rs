//! Multi-stage SPIR-V graphics shader fitting for passes that declare `#pragma geometry`,
//! `#pragma hull`, and/or `#pragma domain`.
//!
//! Ordinary vertex+fragment passes continue through [`crate::fit`] (naga -> WGSL). Passes with
//! geometry or tessellation stages compile each stage via glslang (`shaderc`) directly to SPIR-V
//! (Vulkan 1.1 SPIR-V for Vulkan, OpenGL 4.5 SPIR-V with combined image-samplers for OpenGL Core),
//! align vertex inputs, inter-stage varyings, fragment outputs, uniform blocks, textures/samplers,
//! and storage buffers to Unbound's exact pipeline layout, strip `SPV_GOOGLE_hlsl_functionality1`,
//! and attach the resulting SPIR-V blobs on [`crate::Compiled::native_stages`].

use super::{GeometryInput, NativeSpirv, NativeStages};
use crate::spirv::{self, builtin, cap, decoration, exec_mode, op as spv_op, storage_class};
use crate::{
    BlockRange, BufferSlot, Compiled, InlineSampler, SampleKind, Scalar, StorageTextureSlot,
    TextureDim, TextureSlot, UNIFORM_BINDING_ALIGN, UNIFORM_BINDING_BYTES, Uniform, UniformBinding,
};
use anyhow::{Result, anyhow, bail};
use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};

const MAIN_TEXTURE: &str = "_MainTex";

fn is_tess_eval_exec_mode(mode: u32) -> bool {
    matches!(
        mode,
        exec_mode::SPACING_EQUAL
            | exec_mode::SPACING_FRACTIONAL_EVEN
            | exec_mode::SPACING_FRACTIONAL_ODD
            | exec_mode::VERTEX_ORDER_CW
            | exec_mode::VERTEX_ORDER_CCW
            | exec_mode::POINT_MODE
            | exec_mode::TRIANGLES
            | exec_mode::QUADS
            | exec_mode::ISOLINES
    )
}

/// Stage kind in pipeline order.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum StageKind {
    Vertex,
    Hull,
    Domain,
    Geometry,
    Fragment,
}

impl StageKind {
    /// Whether non-Patch `Input` variables of this stage are wrapped in a per-vertex array
    /// (`InputPatch<T, N>` in hull, `OutputPatch<T, N>` in domain, primitive array in geometry).
    fn array_inputs(self) -> bool {
        matches!(self, Self::Hull | Self::Domain | Self::Geometry)
    }

    /// Whether non-Patch `Output` variables of this stage are wrapped in a per-vertex array
    /// (`OutputPatch<T, N>` in hull).
    fn array_outputs(self) -> bool {
        matches!(self, Self::Hull)
    }
}

#[derive(Debug, Clone)]
enum SpvType {
    Void,
    Bool,
    Int {
        width: u32,
        signed: bool,
    },
    Float {
        width: u32,
    },
    Vector {
        elem: u32,
        count: u32,
    },
    Matrix {
        col: u32,
        cols: u32,
    },
    Image {
        sampled_ty: u32,
        dim: u32,
        depth: u32,
        arrayed: u32,
        ms: u32,
        sampled: u32,
        format: u32,
    },
    Sampler,
    SampledImage {
        image_ty: u32,
    },
    Array {
        elem: u32,
        len_id: u32,
    },
    RuntimeArray,
    Struct {
        members: Vec<u32>,
    },
    Pointer {
        pointee: u32,
    },
}

struct ParsedStage {
    kind: StageKind,
    entry_point: String,
    words: Vec<u32>,
    names: HashMap<u32, String>,
    member_names: HashMap<(u32, u32), String>,
    semantics: HashMap<u32, String>,
    types: HashMap<u32, SpvType>,
    constants: HashMap<u32, u32>,
    variables: Vec<(u32, u32, u32)>, // (var_id, ptr_ty, storage_class)
    block_structs: HashSet<u32>,
    buffer_block_structs: HashSet<u32>,
    non_writable: HashSet<u32>,
    non_readable: HashSet<u32>,
    member_non_writable: HashSet<(u32, u32)>,
    image_read_vars: HashSet<u32>,
    dref_vars: HashSet<u32>,
    builtins: HashMap<u32, u32>,
    member_builtins: HashMap<(u32, u32), u32>,
    patches: HashSet<u32>,
    locations: HashMap<u32, u32>,
    member_offsets: HashMap<(u32, u32), u32>,
    array_strides: HashMap<u32, u32>,
    member_matrix_strides: HashMap<(u32, u32), u32>,
    entry_point_id: u32,
    exec_modes: Vec<u32>,
    output_vertices: Option<u32>,
    // Rewrite tables populated during fitting:
    strip_exec_modes: HashSet<u32>,
    add_exec_modes: Vec<u32>,
    new_locations: HashMap<u32, u32>,
    new_builtins: HashMap<u32, u32>,
    add_flat: HashSet<u32>,
    /// Rewritten byte offset for each `(struct_id, member_idx)` in top-level UBO blocks.
    member_new_offsets: HashMap<(u32, u32), u32>,
    /// Resource variable id -> (group, binding).
    resource_bindings: HashMap<u32, (u32, u32)>,
    /// Specialized SPIR-V `ImageFormat` for storage image variables (`var_id -> spv_format`).
    storage_image_formats: HashMap<u32, u32>,
}

impl ParsedStage {
    fn parse(kind: StageKind, entry_point: String, words: Vec<u32>) -> Result<Self> {
        let mut s = ParsedStage {
            kind,
            entry_point,
            words: Vec::new(),
            names: HashMap::new(),
            member_names: HashMap::new(),
            semantics: HashMap::new(),
            types: HashMap::new(),
            constants: HashMap::new(),
            variables: Vec::new(),
            block_structs: HashSet::new(),
            buffer_block_structs: HashSet::new(),
            non_writable: HashSet::new(),
            non_readable: HashSet::new(),
            member_non_writable: HashSet::new(),
            image_read_vars: HashSet::new(),
            dref_vars: HashSet::new(),
            builtins: HashMap::new(),
            member_builtins: HashMap::new(),
            patches: HashSet::new(),
            locations: HashMap::new(),
            member_offsets: HashMap::new(),
            array_strides: HashMap::new(),
            member_matrix_strides: HashMap::new(),
            entry_point_id: 0,
            exec_modes: Vec::new(),
            output_vertices: None,
            strip_exec_modes: HashSet::new(),
            add_exec_modes: Vec::new(),
            new_locations: HashMap::new(),
            new_builtins: HashMap::new(),
            add_flat: HashSet::new(),
            member_new_offsets: HashMap::new(),
            resource_bindings: HashMap::new(),
            storage_image_formats: HashMap::new(),
        };
        let mut load_src: HashMap<u32, u32> = HashMap::new();
        let mut sampled_img: HashMap<u32, (u32, u32)> = HashMap::new();
        for inst in spirv::iter_instructions(&words)? {
            let parsed = inst?;
            let inst = parsed.slice();
            let count = parsed.len();
            match parsed.op() {
                spv_op::NAME => {
                    if let Some((id, name)) = parsed.as_name()
                        && !name.is_empty()
                    {
                        s.names.insert(id, name);
                    }
                }
                spv_op::MEMBER_NAME => {
                    if let Some((struct_id, member, name)) = parsed.as_member_name() {
                        s.member_names.insert((struct_id, member), name);
                    }
                }
                spv_op::ENTRY_POINT => {
                    if let Some(ep) = parsed.as_entry_point() {
                        s.entry_point_id = ep.function_id;
                    }
                }
                spv_op::EXECUTION_MODE if count >= 3 => {
                    s.exec_modes.push(inst[2]);
                    if count >= 4 && inst[2] == exec_mode::OUTPUT_VERTICES {
                        s.output_vertices = Some(inst[3]);
                    }
                }
                spv_op::DECORATE_STRING => {
                    if let Some((id, sem)) = parsed.as_hlsl_semantic() {
                        s.semantics.insert(id, sem);
                    }
                }
                spv_op::DECORATE => {
                    if let Some((id, dec, lits)) = parsed.as_decorate() {
                        match dec {
                            decoration::BLOCK => {
                                s.block_structs.insert(id);
                            }
                            decoration::BUFFER_BLOCK => {
                                s.buffer_block_structs.insert(id);
                            }
                            decoration::NON_WRITABLE => {
                                s.non_writable.insert(id);
                            }
                            decoration::NON_READABLE => {
                                s.non_readable.insert(id);
                            }
                            decoration::PATCH => {
                                s.patches.insert(id);
                            }
                            decoration::BUILTIN if !lits.is_empty() => {
                                s.builtins.insert(id, lits[0]);
                            }
                            decoration::LOCATION if !lits.is_empty() => {
                                s.locations.insert(id, lits[0]);
                            }
                            decoration::ARRAY_STRIDE if !lits.is_empty() => {
                                s.array_strides.insert(id, lits[0]);
                            }
                            _ => {}
                        }
                    }
                }
                spv_op::MEMBER_DECORATE => {
                    if let Some((id, member, dec, lits)) = parsed.as_member_decorate() {
                        match dec {
                            decoration::OFFSET if !lits.is_empty() => {
                                s.member_offsets.insert((id, member), lits[0]);
                            }
                            decoration::BUILTIN if !lits.is_empty() => {
                                s.member_builtins.insert((id, member), lits[0]);
                            }
                            decoration::NON_WRITABLE => {
                                s.member_non_writable.insert((id, member));
                            }
                            decoration::MATRIX_STRIDE if !lits.is_empty() => {
                                s.member_matrix_strides.insert((id, member), lits[0]);
                            }
                            _ => {}
                        }
                    }
                }
                spv_op::TYPE_VOID if count >= 2 => {
                    s.types.insert(inst[1], SpvType::Void);
                }
                spv_op::TYPE_BOOL if count >= 2 => {
                    s.types.insert(inst[1], SpvType::Bool);
                }
                spv_op::TYPE_INT if count >= 4 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Int {
                            width: inst[2],
                            signed: inst[3] != 0,
                        },
                    );
                }
                spv_op::TYPE_FLOAT if count >= 3 => {
                    s.types.insert(inst[1], SpvType::Float { width: inst[2] });
                }
                spv_op::TYPE_VECTOR if count >= 4 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Vector {
                            elem: inst[2],
                            count: inst[3],
                        },
                    );
                }
                spv_op::TYPE_MATRIX if count >= 4 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Matrix {
                            col: inst[2],
                            cols: inst[3],
                        },
                    );
                }
                spv_op::TYPE_IMAGE if count >= 9 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Image {
                            sampled_ty: inst[2],
                            dim: inst[3],
                            depth: inst[4],
                            arrayed: inst[5],
                            ms: inst[6],
                            sampled: inst[7],
                            format: inst[8],
                        },
                    );
                }
                spv_op::TYPE_SAMPLER if count >= 2 => {
                    s.types.insert(inst[1], SpvType::Sampler);
                }
                spv_op::TYPE_SAMPLED_IMAGE if count >= 3 => {
                    s.types
                        .insert(inst[1], SpvType::SampledImage { image_ty: inst[2] });
                }
                spv_op::TYPE_ARRAY if count >= 4 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Array {
                            elem: inst[2],
                            len_id: inst[3],
                        },
                    );
                }
                spv_op::TYPE_RUNTIME_ARRAY if count >= 3 => {
                    s.types.insert(inst[1], SpvType::RuntimeArray);
                }
                spv_op::TYPE_STRUCT if count >= 2 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Struct {
                            members: inst[2..].to_vec(),
                        },
                    );
                }
                spv_op::TYPE_POINTER if count >= 4 => {
                    s.types
                        .insert(inst[1], SpvType::Pointer { pointee: inst[3] });
                }
                spv_op::CONSTANT if count >= 4 => {
                    s.constants.insert(inst[2], inst[3]);
                }
                spv_op::VARIABLE if count >= 4 => {
                    s.variables.push((inst[2], inst[1], inst[3]));
                }
                spv_op::LOAD if count >= 4 => {
                    load_src.insert(inst[2], inst[3]);
                }
                spv_op::SAMPLED_IMAGE if count >= 5 => {
                    sampled_img.insert(inst[2], (inst[3], inst[4]));
                }
                spv_op::IMAGE_READ | spv_op::IMAGE_SPARSE_READ if count >= 4 => {
                    let var = load_src.get(&inst[3]).copied().unwrap_or(inst[3]);
                    s.image_read_vars.insert(var);
                }
                spv_op::IMAGE_TEXEL_POINTER if count >= 4 => {
                    s.image_read_vars.insert(inst[3]);
                }
                spv_op::IMAGE_SAMPLE_DREF_IMPLICIT_LOD
                | spv_op::IMAGE_SAMPLE_DREF_EXPLICIT_LOD
                | spv_op::IMAGE_SAMPLE_PROJ_DREF_IMPLICIT_LOD
                | spv_op::IMAGE_SAMPLE_PROJ_DREF_EXPLICIT_LOD
                | spv_op::IMAGE_DREF_GATHER
                | spv_op::IMAGE_SPARSE_SAMPLE_DREF_IMPLICIT_LOD
                | spv_op::IMAGE_SPARSE_SAMPLE_DREF_EXPLICIT_LOD
                | spv_op::IMAGE_SPARSE_DREF_GATHER
                    if count >= 4 =>
                {
                    if let Some(&(img_val, samp_val)) = sampled_img.get(&inst[3]) {
                        let img_var = load_src.get(&img_val).copied().unwrap_or(img_val);
                        let samp_var = load_src.get(&samp_val).copied().unwrap_or(samp_val);
                        s.dref_vars.insert(img_var);
                        s.dref_vars.insert(samp_var);
                    } else if let Some(&var) = load_src.get(&inst[3]) {
                        s.dref_vars.insert(var);
                    }
                }
                _ => {}
            }
        }
        s.words = words;
        Ok(s)
    }

    fn pointee(&self, ptr_ty: u32) -> Option<u32> {
        match self.types.get(&ptr_ty) {
            Some(SpvType::Pointer { pointee, .. }) => Some(*pointee),
            _ => None,
        }
    }

    fn is_storage_image_type(&self, ty: u32) -> bool {
        match self.types.get(&ty) {
            Some(SpvType::Image { sampled: 2, .. }) => true,
            Some(SpvType::Pointer { pointee }) => self.is_storage_image_type(*pointee),
            Some(SpvType::Array { elem, .. }) => self.is_storage_image_type(*elem),
            _ => false,
        }
    }

    /// True if `var_id` is a BuiltIn variable or a BuiltIn block struct (or array thereof, such
    /// as `gl_in[]` / `gl_out[]`).
    fn is_builtin_var(&self, var_id: u32, ptr_ty: u32) -> bool {
        if self.builtins.contains_key(&var_id) {
            return true;
        }
        let Some(mut ty) = self.pointee(ptr_ty) else {
            return false;
        };
        if let Some(SpvType::Array { elem, .. }) = self.types.get(&ty) {
            ty = *elem;
        }
        if let Some(SpvType::Struct { members }) = self.types.get(&ty) {
            return (0..members.len() as u32).any(|m| self.member_builtins.contains_key(&(ty, m)));
        }
        false
    }

    /// True if the underlying scalar type of a varying is signed or unsigned integer (needs `Flat`
    /// in fragment shader inputs).
    fn is_integer_var(&self, ptr_ty: u32) -> bool {
        let Some(mut ty) = self.pointee(ptr_ty) else {
            return false;
        };
        loop {
            match self.types.get(&ty) {
                Some(SpvType::Array { elem, .. }) | Some(SpvType::Vector { elem, .. }) => {
                    ty = *elem;
                }
                Some(SpvType::Int { .. }) => return true,
                _ => return false,
            }
        }
    }

    /// Number of consecutive `Location` slots occupied by a varying variable.
    fn varying_slots(&self, ptr_ty: u32, unwrap_outer_array: bool) -> u32 {
        let Some(mut ty) = self.pointee(ptr_ty) else {
            return 1;
        };
        if unwrap_outer_array && let Some(SpvType::Array { elem, .. }) = self.types.get(&ty) {
            ty = *elem;
        }
        self.type_slots(ty).max(1)
    }

    fn type_slots(&self, ty: u32) -> u32 {
        match self.types.get(&ty) {
            Some(SpvType::Matrix { cols, .. }) => *cols,
            Some(SpvType::Array { elem, len_id }) => {
                let len = self.constants.get(len_id).copied().unwrap_or(1);
                self.type_slots(*elem) * len
            }
            Some(SpvType::Struct { members }) => members.iter().map(|&m| self.type_slots(m)).sum(),
            _ => 1,
        }
    }

    /// Scalar kind of a fragment output variable (Float, Sint, Uint).
    fn output_scalar(&self, ptr_ty: u32) -> Scalar {
        let Some(mut ty) = self.pointee(ptr_ty) else {
            return Scalar::Float;
        };
        if let Some(SpvType::Vector { elem, .. }) = self.types.get(&ty) {
            ty = *elem;
        }
        match self.types.get(&ty) {
            Some(SpvType::Int { signed: true, .. }) => Scalar::Int,
            Some(SpvType::Int { signed: false, .. }) => Scalar::Uint,
            _ => Scalar::Float,
        }
    }

    /// Byte size and uniform metadata of a UBO struct member type.
    fn describe_uniform_type(
        &self,
        ty: u32,
        struct_id: u32,
        member_idx: u32,
    ) -> Option<(Scalar, u32, u32, u32, u32, u32)> {
        // Returns (scalar, rows, columns, count, stride, total_byte_size)
        match self.types.get(&ty)? {
            SpvType::Float { .. } => Some((Scalar::Float, 1, 1, 1, 0, 4)),
            SpvType::Int { signed, .. } => Some((
                if *signed { Scalar::Int } else { Scalar::Uint },
                1,
                1,
                1,
                0,
                4,
            )),
            SpvType::Bool => Some((Scalar::Uint, 1, 1, 1, 0, 4)),
            SpvType::Vector { elem, count } => {
                let scalar = match self.types.get(elem)? {
                    SpvType::Float { .. } => Scalar::Float,
                    SpvType::Int { signed: true, .. } => Scalar::Int,
                    SpvType::Int { signed: false, .. } | SpvType::Bool => Scalar::Uint,
                    _ => return None,
                };
                Some((scalar, *count, 1, 1, 0, *count * 4))
            }
            SpvType::Matrix { col, cols } => {
                let (scalar, rows) = match self.types.get(col)? {
                    SpvType::Vector { elem, count } => {
                        let s = match self.types.get(elem)? {
                            SpvType::Float { .. } => Scalar::Float,
                            SpvType::Int { signed: true, .. } => Scalar::Int,
                            _ => Scalar::Uint,
                        };
                        (s, *count)
                    }
                    _ => return None,
                };
                let mat_stride = self
                    .member_matrix_strides
                    .get(&(struct_id, member_idx))
                    .copied()
                    .unwrap_or(16);
                Some((scalar, rows, *cols, 1, 0, mat_stride * *cols))
            }
            SpvType::Array { elem, len_id } => {
                let count = self.constants.get(len_id).copied().unwrap_or(1);
                let (scalar, rows, cols, _, _, elem_size) =
                    self.describe_uniform_type(*elem, struct_id, member_idx)?;
                let stride = self
                    .array_strides
                    .get(&ty)
                    .copied()
                    .unwrap_or_else(|| elem_size.div_ceil(16) * 16);
                Some((scalar, rows, cols, count, stride, stride * count))
            }
            _ => None,
        }
    }

    fn type_byte_size(&self, ty: u32) -> u32 {
        match self.types.get(&ty) {
            Some(SpvType::Float { .. } | SpvType::Int { .. } | SpvType::Bool) => 4,
            Some(SpvType::Vector { count, .. }) => count * 4,
            Some(SpvType::Matrix { cols, .. }) => cols * 16,
            Some(SpvType::Array { elem, len_id }) => {
                let len = self.constants.get(len_id).copied().unwrap_or(1);
                let stride = self
                    .array_strides
                    .get(&ty)
                    .copied()
                    .unwrap_or_else(|| self.type_byte_size(*elem).div_ceil(16) * 16);
                stride * len
            }
            Some(SpvType::Struct { members }) => {
                let mut max_end = 0u32;
                for (m, &m_ty) in members.iter().enumerate() {
                    let off = self
                        .member_offsets
                        .get(&(ty, m as u32))
                        .copied()
                        .unwrap_or(max_end);
                    max_end = max_end.max(off + self.type_byte_size(m_ty));
                }
                max_end.div_ceil(16) * 16
            }
            _ => 16,
        }
    }

    /// Emits rewritten SPIR-V binary: strips `SPV_GOOGLE_hlsl_functionality1` and string
    /// decorations, applies Location/BuiltIn/Flat/Offset/DescriptorSet/Binding updates,
    /// specializes storage image `OpTypeImage` formats, widens `< 4`-component `OpImageWrite`
    /// texels to 4 components (matching `fit.rs` / Unity 6000.0.71f1), and collects OpenGL
    /// `gl_binding_remaps` when `opengl_mode` is true.
    fn emit(&self, opengl_mode: bool) -> Result<NativeSpirv> {
        let mut out = spirv::ModuleBuilder::from_header(&self.words, 64)?;

        // 1) Plan storage image OpTypeImage format specialization.
        let mut img_ty_vars: BTreeMap<u32, Vec<(u32, u32, u32)>> = BTreeMap::new(); // img_ty -> [(var_id, ptr_ty, desired_fmt)]
        let mut img_ty_orig_fmt: HashMap<u32, u32> = HashMap::new();
        for &(var_id, ptr_ty, sc) in &self.variables {
            if sc != storage_class::UNIFORM_CONSTANT {
                continue;
            }
            let Some(img_ty) = self.pointee(ptr_ty) else {
                continue;
            };
            if let Some(&SpvType::Image {
                sampled: 2, format, ..
            }) = self.types.get(&img_ty)
            {
                let desired = self
                    .storage_image_formats
                    .get(&var_id)
                    .copied()
                    .unwrap_or(format);
                img_ty_orig_fmt.insert(img_ty, format);
                img_ty_vars
                    .entry(img_ty)
                    .or_default()
                    .push((var_id, ptr_ty, desired));
            }
        }
        let mut in_place_image_format: HashMap<u32, u32> = HashMap::new();
        let mut clone_image_types: HashMap<u32, Vec<(u32, u32)>> = HashMap::new();
        let mut clone_ptr_types: HashMap<u32, Vec<(u32, u32)>> = HashMap::new();
        let mut var_new_ptr_ty: HashMap<u32, u32> = HashMap::new();
        let mut var_new_img_ty: HashMap<u32, u32> = HashMap::new();
        let mut need_ext_storage_cap = false;

        for (img_ty, vars) in &img_ty_vars {
            let orig_fmt = img_ty_orig_fmt[img_ty];
            if vars.iter().all(|&(_, _, d)| d == orig_fmt) {
                continue;
            }
            let first = vars[0].2;
            if vars.iter().all(|&(_, _, d)| d == first) {
                in_place_image_format.insert(*img_ty, first);
                if needs_extended_storage_format_cap(first) {
                    need_ext_storage_cap = true;
                }
            } else {
                let mut per_fmt_img: HashMap<u32, u32> = HashMap::new();
                let mut per_ptr_fmt: HashMap<(u32, u32), u32> = HashMap::new();
                for &(var_id, ptr_ty, desired) in vars {
                    if desired == orig_fmt {
                        continue;
                    }
                    if needs_extended_storage_format_cap(desired) {
                        need_ext_storage_cap = true;
                    }
                    let new_img_ty = *per_fmt_img.entry(desired).or_insert_with(|| {
                        let id = out.fresh_id();
                        clone_image_types
                            .entry(*img_ty)
                            .or_default()
                            .push((id, desired));
                        id
                    });
                    let new_ptr_ty = *per_ptr_fmt.entry((ptr_ty, desired)).or_insert_with(|| {
                        let id = out.fresh_id();
                        clone_ptr_types
                            .entry(ptr_ty)
                            .or_default()
                            .push((id, new_img_ty));
                        id
                    });
                    var_new_ptr_ty.insert(var_id, new_ptr_ty);
                    var_new_img_ty.insert(var_id, new_img_ty);
                }
            }
        }

        // Reject storage image function parameters (matches `compute.rs`) and indirect uses of
        // storage image variables whose OpTypeImage had to be cloned for a distinct format.
        let mut in_function = false;
        let mut loaded_cloned_img: HashMap<u32, u32> = HashMap::new();
        for parsed in spirv::iter_instructions(&self.words)? {
            let parsed = parsed?;
            let inst = parsed.slice();
            let count = parsed.len();
            let op = parsed.op();
            if op == spv_op::FUNCTION {
                in_function = true;
                loaded_cloned_img.clear();
                continue;
            }
            if op == spv_op::FUNCTION_END {
                in_function = false;
                loaded_cloned_img.clear();
                continue;
            }
            if op == spv_op::FUNCTION_PARAMETER && count >= 3 && self.is_storage_image_type(inst[1])
            {
                bail!("RW textures passed to functions are not supported");
            }
            if !in_function || var_new_ptr_ty.is_empty() {
                continue;
            }
            if op == spv_op::LOAD && count >= 4 && var_new_img_ty.contains_key(&inst[3]) {
                loaded_cloned_img.insert(inst[2], inst[3]);
                continue;
            }
            if matches!(
                op,
                spv_op::VARIABLE
                    | spv_op::LOAD
                    | spv_op::IMAGE_TEXEL_POINTER
                    | spv_op::LINE
                    | spv_op::NO_LINE
                    | spv_op::LOOP_MERGE
                    | spv_op::SELECTION_MERGE
                    | spv_op::LABEL
                    | spv_op::BRANCH
                    | spv_op::BRANCH_CONDITIONAL
                    | spv_op::SWITCH
                    | spv_op::KILL
                    | spv_op::RETURN
                    | spv_op::UNREACHABLE
            ) {
                continue;
            }
            let id_operands: &[u32] = match op {
                spv_op::STORE
                | spv_op::COPY_MEMORY
                | spv_op::COPY_MEMORY_SIZED
                | spv_op::ATOMIC_STORE
                | spv_op::RETURN_VALUE => inst.get(1..).unwrap_or(&[]),
                spv_op::FUNCTION_CALL => inst.get(4..).unwrap_or(&[]),
                spv_op::EXT_INST => inst.get(5..).unwrap_or(&[]),
                spv_op::VECTOR_SHUFFLE => inst.get(3..5.min(count)).unwrap_or(&[]),
                spv_op::COMPOSITE_EXTRACT => inst.get(3..4.min(count)).unwrap_or(&[]),
                spv_op::COMPOSITE_INSERT => inst.get(3..5.min(count)).unwrap_or(&[]),
                spv_op::IMAGE_WRITE => inst.get(1..4.min(count)).unwrap_or(&[]),
                87..=98 | 305..=320 => inst.get(3..5.min(count)).unwrap_or(&[]),
                spv_op::LIFETIME_START | spv_op::LIFETIME_STOP => {
                    inst.get(1..2.min(count)).unwrap_or(&[])
                }
                _ => inst.get(3..).unwrap_or(&[]),
            };
            if let Some(&bad_var) = id_operands
                .iter()
                .find(|id| var_new_ptr_ty.contains_key(id))
            {
                let name = self
                    .names
                    .get(&bad_var)
                    .map(String::as_str)
                    .unwrap_or("<unnamed>");
                bail!(
                    "storage texture `{name}` cannot be specialized to a distinct format through indirect use"
                );
            }
            if matches!(
                op,
                spv_op::COPY_OBJECT
                    | spv_op::PHI
                    | spv_op::SELECT
                    | spv_op::RETURN_VALUE
                    | spv_op::FUNCTION_CALL
            ) && let Some(&bad_var) = id_operands.iter().find_map(|id| loaded_cloned_img.get(id))
            {
                let name = self
                    .names
                    .get(&bad_var)
                    .map(String::as_str)
                    .unwrap_or("<unnamed>");
                bail!(
                    "storage texture `{name}` cannot be specialized to a distinct format through indirect use"
                );
            }
        }

        // 2) Plan scalar/vec2/vec3 OpImageWrite texel widening to vec4 (v.xxxx, v.xyxx, v.xyzx),
        // matching `fit.rs::widen_image_writes` and Unity 6000.0.71f1 (`tests/projects/uavtextures`).
        let mut has_ext_storage_cap = false;
        let mut scalar_tys: HashSet<u32> = HashSet::new();
        let mut vec23_tys: HashMap<u32, (u32, u32)> = HashMap::new();
        let mut vec4_for: HashMap<u32, u32> = HashMap::new();
        for (&id, ty) in &self.types {
            match *ty {
                SpvType::Float { .. } | SpvType::Int { .. } => {
                    scalar_tys.insert(id);
                }
                SpvType::Vector { elem, count } if count == 2 || count == 3 => {
                    vec23_tys.insert(id, (elem, count));
                }
                SpvType::Vector { elem, count: 4 } => {
                    vec4_for.insert(elem, id);
                }
                _ => {}
            }
        }
        let mut val_narrow: HashMap<u32, (u32, u32)> = HashMap::new(); // val_id -> (scalar_ty, components)
        let mut new_vec4_after_scalar: HashMap<u32, u32> = HashMap::new();
        for parsed in spirv::iter_instructions(&self.words)? {
            let parsed = parsed?;
            let inst = parsed.slice();
            let count = parsed.len();
            let op = parsed.op();
            if op == spv_op::CAPABILITY
                && count >= 2
                && inst[1] == cap::STORAGE_IMAGE_EXTENDED_FORMATS
            {
                has_ext_storage_cap = true;
            }
            if op == spv_op::IMAGE_WRITE && count >= 4 {
                if let Some(&(scalar_ty, _)) = val_narrow.get(&inst[3])
                    && !vec4_for.contains_key(&scalar_ty)
                {
                    let id = out.fresh_id();
                    vec4_for.insert(scalar_ty, id);
                    new_vec4_after_scalar.insert(scalar_ty, id);
                }
                continue;
            }
            // Exclude non-value instructions so OpUndef (1), OpExtInst (12), OpAtomicLoad (227),
            // OpAtomicExchange (229), etc. still record their scalar/vec2/vec3 result types.
            if !matches!(
                op,
                0 | 2..=11
                    | 14..=17
                    | 19..=40
                    | 54
                    | 56
                    | 59
                    | 62..=64
                    | 71..=75
                    | 99
                    | 218..=226
                    | 228
                    | 246..=255
                    | 317
                    | 330..=332
                    | 5632
                    | 5633
            ) && count >= 3
            {
                if scalar_tys.contains(&inst[1]) {
                    val_narrow.insert(inst[2], (inst[1], 1));
                } else if let Some(&(elem, n)) = vec23_tys.get(&inst[1])
                    && scalar_tys.contains(&elem)
                {
                    val_narrow.insert(inst[2], (elem, n));
                }
            }
        }
        let emit_ext_storage_cap = need_ext_storage_cap && !has_ext_storage_cap;

        let mut inserted_ext_cap = false;
        let mut inserted_decs = false;
        let mut inserted_exec_modes = false;
        let mut emitted_locations: HashSet<u32> = HashSet::new();
        let mut emitted_builtins: HashSet<u32> = HashSet::new();
        let mut emitted_sets: HashSet<u32> = HashSet::new();
        let mut emitted_bindings: HashSet<u32> = HashSet::new();
        let mut emitted_flats: HashSet<u32> = HashSet::new();
        let mut gl_binding_remaps: Vec<(usize, u32, u32)> = Vec::new();

        let is_type_or_const_or_var = |op: u32| (19..=59).contains(&op) || op == 54;

        for parsed in spirv::iter_instructions(&self.words)? {
            let parsed = parsed?;
            let inst = parsed.slice();
            let count = parsed.len();
            let op = parsed.op();

            // Strip SPV_GOOGLE_hlsl_functionality1 extension & string decorations.
            if parsed.as_extension().as_deref() == Some("SPV_GOOGLE_hlsl_functionality1") {
                continue;
            }
            if op == spv_op::DECORATE_STRING || op == spv_op::MEMBER_DECORATE_STRING {
                continue;
            }
            if op == spv_op::CAPABILITY {
                out.push_raw(inst);
                if emit_ext_storage_cap && !inserted_ext_cap {
                    inserted_ext_cap = true;
                    out.push_op(spv_op::CAPABILITY, &[cap::STORAGE_IMAGE_EXTENDED_FORMATS]);
                }
                continue;
            }
            if op == spv_op::EXECUTION_MODE
                && count >= 3
                && self.strip_exec_modes.contains(&inst[2])
            {
                continue;
            }
            if op == spv_op::ENTRY_POINT && !inserted_exec_modes && !self.add_exec_modes.is_empty()
            {
                out.push_raw(inst);
                inserted_exec_modes = true;
                let ep = if self.entry_point_id != 0 {
                    self.entry_point_id
                } else if count >= 3 {
                    inst[2]
                } else {
                    0
                };
                if ep != 0 {
                    for &mode in &self.add_exec_modes {
                        out.push_op(spv_op::EXECUTION_MODE, &[ep, mode]);
                    }
                }
                continue;
            }

            // Before the first type/constant/global/function section, emit any missing decorations.
            if !inserted_decs && is_type_or_const_or_var(op) {
                inserted_decs = true;
                for (&id, &loc) in &self.new_locations {
                    if !emitted_locations.contains(&id) {
                        out.push_decorate(id, decoration::LOCATION, &[loc]);
                    }
                }
                for (&id, &bi) in &self.new_builtins {
                    if !emitted_builtins.contains(&id) {
                        out.push_decorate(id, decoration::BUILTIN, &[bi]);
                    }
                }
                for &id in &self.add_flat {
                    if !emitted_flats.contains(&id) {
                        out.push_decorate(id, decoration::FLAT, &[]);
                    }
                }
                for (&id, &(group, binding)) in &self.resource_bindings {
                    if !opengl_mode && !emitted_sets.contains(&id) {
                        out.push_decorate(id, decoration::DESCRIPTOR_SET, &[group]);
                    }
                    if !emitted_bindings.contains(&id) {
                        let word_idx = out.len() + 3;
                        out.push_decorate(id, decoration::BINDING, &[binding]);
                        if opengl_mode {
                            gl_binding_remaps.push((word_idx, group, binding));
                        }
                    }
                }
            }

            if let Some((id, dec, lits)) = parsed.as_decorate() {
                match dec {
                    decoration::LOCATION if !lits.is_empty() => {
                        if self.new_builtins.contains_key(&id) {
                            // Replaced with BuiltIn (e.g. DX9 DEPTH -> FragDepth).
                            continue;
                        }
                        let loc = self.new_locations.get(&id).copied().unwrap_or(lits[0]);
                        emitted_locations.insert(id);
                        out.push_decorate(id, decoration::LOCATION, &[loc]);
                        continue;
                    }
                    decoration::BUILTIN if !lits.is_empty() => {
                        let bi = self.new_builtins.get(&id).copied().unwrap_or(lits[0]);
                        emitted_builtins.insert(id);
                        out.push_decorate(id, decoration::BUILTIN, &[bi]);
                        continue;
                    }
                    decoration::FLAT => {
                        emitted_flats.insert(id);
                    }
                    decoration::PATCH => {
                        // glslang's HLSL frontend erroneously decorates SV_DomainLocation
                        // (`BuiltIn TessCoord`) with `Patch`, which breaks Vulkan tessellation
                        // codegen on NVIDIA (TessCoord is per-vertex, not per-patch).
                        if self.builtins.get(&id) == Some(&builtin::TESS_COORD) {
                            continue;
                        }
                    }
                    decoration::DESCRIPTOR_SET if !lits.is_empty() => {
                        if opengl_mode {
                            // OpenGL SPIR-V forbids DescriptorSet decorations.
                            continue;
                        }
                        if let Some(&(group, _)) = self.resource_bindings.get(&id) {
                            emitted_sets.insert(id);
                            out.push_decorate(id, decoration::DESCRIPTOR_SET, &[group]);
                            continue;
                        }
                    }
                    decoration::BINDING if !lits.is_empty() => {
                        if let Some(&(group, binding)) = self.resource_bindings.get(&id) {
                            emitted_bindings.insert(id);
                            let word_idx = out.len() + 3;
                            out.push_decorate(id, decoration::BINDING, &[binding]);
                            if opengl_mode {
                                gl_binding_remaps.push((word_idx, group, binding));
                            }
                            continue;
                        }
                    }
                    _ => {}
                }
            }

            if op == spv_op::MEMBER_DECORATE
                && count >= 5
                && inst[3] == decoration::OFFSET
                && let Some(&new_off) = self.member_new_offsets.get(&(inst[1], inst[2]))
            {
                out.push_patched(inst, 4, new_off);
                continue;
            }

            if (op == spv_op::TYPE_INT || op == spv_op::TYPE_FLOAT)
                && count >= 3
                && let Some(&v4) = new_vec4_after_scalar.get(&inst[1])
            {
                out.push_raw(inst);
                out.push_op(spv_op::TYPE_VECTOR, &[v4, inst[1], 4]);
                continue;
            }

            if op == spv_op::TYPE_IMAGE && count >= 9 {
                if let Some(&new_fmt) = in_place_image_format.get(&inst[1]) {
                    out.push_patched(inst, 8, new_fmt);
                } else {
                    out.push_raw(inst);
                }
                if let Some(clones) = clone_image_types.get(&inst[1]) {
                    for &(new_img_ty, new_fmt) in clones {
                        out.push_patched2(inst, 1, new_img_ty, 8, new_fmt);
                    }
                }
                continue;
            }

            if op == spv_op::TYPE_POINTER && count >= 4 {
                out.push_raw(inst);
                if let Some(clones) = clone_ptr_types.get(&inst[1]) {
                    for &(new_ptr_ty, new_img_ty) in clones {
                        out.push_op(spv_op::TYPE_POINTER, &[new_ptr_ty, inst[2], new_img_ty]);
                    }
                }
                continue;
            }

            if op == spv_op::VARIABLE
                && count >= 4
                && let Some(&new_ptr_ty) = var_new_ptr_ty.get(&inst[2])
            {
                out.push_patched(inst, 1, new_ptr_ty);
                continue;
            }

            if op == spv_op::LOAD
                && count >= 4
                && let Some(&new_img_ty) = var_new_img_ty.get(&inst[3])
            {
                out.push_patched(inst, 1, new_img_ty);
                continue;
            }

            if op == spv_op::IMAGE_WRITE
                && count >= 4
                && let Some(&(scalar_ty, n)) = val_narrow.get(&inst[3])
            {
                let v4 = vec4_for[&scalar_ty];
                let widened = out.fresh_id();
                if n == 1 {
                    out.push_op(
                        spv_op::COMPOSITE_CONSTRUCT,
                        &[v4, widened, inst[3], inst[3], inst[3], inst[3]],
                    );
                } else {
                    let third = if n == 3 { 2 } else { 0 };
                    out.push_op(
                        spv_op::VECTOR_SHUFFLE,
                        &[v4, widened, inst[3], inst[3], 0, 1, third, 0],
                    );
                }
                out.push_patched(inst, 3, widened);
                continue;
            }

            out.push_raw(inst);
        }

        Ok(NativeSpirv {
            words: out.finish(),
            entry_point: self.entry_point.clone(),
            gl_binding_remaps,
        })
    }
}

/// Normalizes an HLSL semantic for matching across stages (`TEXCOORD` -> `TEXCOORD0`, etc.).
fn normalize_semantic(sem: &str) -> String {
    let s = sem.trim().to_ascii_uppercase();
    if s.ends_with(|c: char| c.is_ascii_digit()) {
        s
    } else if matches!(
        s.as_str(),
        "POSITION"
            | "NORMAL"
            | "TANGENT"
            | "BINORMAL"
            | "COLOR"
            | "TEXCOORD"
            | "BLENDWEIGHT"
            | "BLENDINDICES"
            | "PSIZE"
            | "FOG"
            | "TESSFACTOR"
            | "INTERNALTESSPOS"
            | "SV_TARGET"
    ) {
        format!("{s}0")
    } else {
        s
    }
}

/// Vertex buffer location for a vertex input HLSL semantic (matches [`crate::fit`]).
fn vertex_input_location(sem: &str) -> Option<u32> {
    match normalize_semantic(sem).as_str() {
        "POSITION0" => Some(0),
        "NORMAL0" => Some(1),
        "TANGENT0" => Some(2),
        "COLOR0" => Some(3),
        s => s
            .strip_prefix("TEXCOORD")
            .and_then(|n| n.parse::<u32>().ok())
            .filter(|&n| n < 8)
            .map(|n| 4 + n),
    }
}

/// Parses `N` from `InputPatch<..., N>` in a hull shader source.
fn parse_input_patch_count(source: &str) -> Option<u32> {
    let bytes = source.as_bytes();
    let mut pos = 0usize;
    while let Some(rel) = source[pos..].find("InputPatch") {
        let start = pos + rel;
        let before_ok =
            start == 0 || !(bytes[start - 1].is_ascii_alphanumeric() || bytes[start - 1] == b'_');
        let after = start + "InputPatch".len();
        pos = after;
        if !before_ok {
            continue;
        }
        let rest = source[after..].trim_start();
        let Some(inner) = rest.strip_prefix('<') else {
            continue;
        };
        let mut depth = 1i32;
        let mut last_comma = None;
        let mut end = None;
        for (i, ch) in inner.char_indices() {
            match ch {
                '<' => depth += 1,
                '>' => {
                    depth -= 1;
                    if depth == 0 {
                        end = Some(i);
                        break;
                    }
                }
                ',' if depth == 1 => last_comma = Some(i),
                _ => {}
            }
        }
        if let (Some(comma), Some(end)) = (last_comma, end) {
            let num = inner[comma + 1..end].trim();
            if let Ok(n) = num.parse::<u32>()
                && (1..=32).contains(&n)
            {
                return Some(n);
            }
        }
    }
    None
}

fn spv_texture_dim(name: &str, dim: u32, arrayed: u32) -> Result<TextureDim> {
    // SPIR-V Dim: 0=1D, 1=2D, 2=3D, 3=Cube
    match (dim, arrayed != 0) {
        (0 | 1, false) => Ok(TextureDim::D2),
        (0 | 1, true) => Ok(TextureDim::D2Array),
        (2, false) => Ok(TextureDim::D3),
        (3, false) => Ok(TextureDim::Cube),
        (3, true) => Ok(TextureDim::CubeArray),
        _ => bail!("texture `{name}` has unsupported SPIR-V dimension ({dim}, arrayed={arrayed})"),
    }
}

fn slot_property(name: &str, is_sampler: bool) -> Option<String> {
    if !is_sampler {
        return Some(name.strip_suffix(".t").unwrap_or(name).to_string());
    }
    if let Some(tex) = name.strip_suffix(".s")
        && !tex.is_empty()
    {
        return Some(tex.to_string());
    }
    if let Some(tex) = name.strip_prefix("sampler")
        && !tex.is_empty()
    {
        return Some(tex.to_string());
    }
    if InlineSampler::parse(name) != Ok(None) {
        return Some(name.to_string());
    }
    None
}

/// Parses HLSL hull shader tessellation attributes (`[domain(...)]`, `[partitioning(...)]`,
/// `[outputtopology(...)]`) into SPIR-V `OpExecutionMode` values for the domain shader.
fn parse_hull_tess_modes(source: &str) -> (Option<u32>, Option<u32>, Option<u32>) {
    let bytes = source.as_bytes();
    let find_attr = |attr: &str| -> Option<String> {
        let mut pos = 0;
        while let Some(rel) = source[pos..].find(attr) {
            let attr_start = pos + rel;
            let start = attr_start + attr.len();
            pos = start;
            // Require an HLSL attribute bracket `[` immediately before `attr` (modulo whitespace).
            let mut b = attr_start;
            while b > 0 && bytes[b - 1].is_ascii_whitespace() {
                b -= 1;
            }
            if b == 0 || bytes[b - 1] != b'[' {
                continue;
            }
            let rest = source[start..].trim_start();
            let Some(rest) = rest.strip_prefix('(') else {
                continue;
            };
            let rest = rest.trim_start();
            let Some(rest) = rest.strip_prefix('"') else {
                continue;
            };
            if let Some(end) = rest.find('"') {
                return Some(rest[..end].to_ascii_lowercase());
            }
        }
        None
    };
    let domain = match find_attr("domain").as_deref() {
        Some("tri") => Some(exec_mode::TRIANGLES),
        Some("quad") => Some(exec_mode::QUADS),
        Some("isoline") => Some(exec_mode::ISOLINES),
        _ => None,
    };
    let spacing = match find_attr("partitioning").as_deref() {
        Some("integer") | Some("pow2") => Some(exec_mode::SPACING_EQUAL),
        Some("fractional_even") => Some(exec_mode::SPACING_FRACTIONAL_EVEN),
        Some("fractional_odd") => Some(exec_mode::SPACING_FRACTIONAL_ODD),
        _ => None,
    };
    let winding = match find_attr("outputtopology").as_deref() {
        Some("triangle_cw") => Some(exec_mode::VERTEX_ORDER_CW),
        Some("triangle_ccw") => Some(exec_mode::VERTEX_ORDER_CCW),
        Some("point") => Some(exec_mode::POINT_MODE),
        _ => None,
    };
    (domain, spacing, winding)
}

fn storage_format_name(spv_fmt: u32) -> &'static str {
    // SPIR-V ImageFormat -> PascalCase Naga/wgpu StorageFormat name (matches compute::wgpu_storage_format).
    match spv_fmt {
        1 => "Rgba32Float",
        2 => "Rgba16Float",
        3 => "R32Float",
        4 => "Rgba8Unorm",
        5 => "Rgba8Snorm",
        6 => "Rg32Float",
        7 => "Rg16Float",
        8 => "Rg11b10Ufloat",
        9 => "R16Float",
        10 => "Rgba16Unorm",
        11 => "Rgb10a2Unorm",
        12 => "Rg16Unorm",
        13 => "Rg8Unorm",
        14 => "R16Unorm",
        15 => "R8Unorm",
        16 => "Rgba16Snorm",
        17 => "Rg16Snorm",
        18 => "Rg8Snorm",
        19 => "R16Snorm",
        20 => "R8Snorm",
        21 => "Rgba32Sint",
        22 => "Rgba16Sint",
        23 => "Rgba8Sint",
        24 => "R32Sint",
        25 => "Rg32Sint",
        26 => "Rg16Sint",
        27 => "Rg8Sint",
        28 => "R16Sint",
        29 => "R8Sint",
        30 => "Rgba32Uint",
        31 => "Rgba16Uint",
        32 => "Rgba8Uint",
        33 => "R32Uint",
        34 => "Rgb10a2Uint",
        35 => "Rg32Uint",
        36 => "Rg16Uint",
        37 => "Rg8Uint",
        38 => "R16Uint",
        39 => "R8Uint",
        _ => "Rgba8Unorm",
    }
}

/// Inverse of [`storage_format_name`]: maps a PascalCase `StorageFormat` name to its SPIR-V
/// `ImageFormat` operand and compatible `OpTypeImage` sampled scalar kind.
fn spv_storage_format(name: &str) -> Option<(u32, Scalar)> {
    Some(match name {
        "Rgba32Float" => (1, Scalar::Float),
        "Rgba16Float" => (2, Scalar::Float),
        "R32Float" => (3, Scalar::Float),
        "Rgba8Unorm" => (4, Scalar::Float),
        "Rgba8Snorm" => (5, Scalar::Float),
        "Rg32Float" => (6, Scalar::Float),
        "Rg16Float" => (7, Scalar::Float),
        "Rg11b10Ufloat" => (8, Scalar::Float),
        "R16Float" => (9, Scalar::Float),
        "Rgba16Unorm" => (10, Scalar::Float),
        "Rgb10a2Unorm" => (11, Scalar::Float),
        "Rg16Unorm" => (12, Scalar::Float),
        "Rg8Unorm" => (13, Scalar::Float),
        "R16Unorm" => (14, Scalar::Float),
        "R8Unorm" => (15, Scalar::Float),
        "Rgba16Snorm" => (16, Scalar::Float),
        "Rg16Snorm" => (17, Scalar::Float),
        "Rg8Snorm" => (18, Scalar::Float),
        "R16Snorm" => (19, Scalar::Float),
        "R8Snorm" => (20, Scalar::Float),
        "Rgba32Sint" => (21, Scalar::Int),
        "Rgba16Sint" => (22, Scalar::Int),
        "Rgba8Sint" => (23, Scalar::Int),
        "R32Sint" => (24, Scalar::Int),
        "Rg32Sint" => (25, Scalar::Int),
        "Rg16Sint" => (26, Scalar::Int),
        "Rg8Sint" => (27, Scalar::Int),
        "R16Sint" => (28, Scalar::Int),
        "R8Sint" => (29, Scalar::Int),
        "Rgba32Uint" => (30, Scalar::Uint),
        "Rgba16Uint" => (31, Scalar::Uint),
        "Rgba8Uint" => (32, Scalar::Uint),
        "R32Uint" => (33, Scalar::Uint),
        "Rgb10a2Uint" => (34, Scalar::Uint),
        "Rg32Uint" => (35, Scalar::Uint),
        "Rg16Uint" => (36, Scalar::Uint),
        "Rg8Uint" => (37, Scalar::Uint),
        "R16Uint" => (38, Scalar::Uint),
        "R8Uint" => (39, Scalar::Uint),
        _ => return None,
    })
}

/// True if SPIR-V `ImageFormat` requires `OpCapability StorageImageExtendedFormats`.
fn needs_extended_storage_format_cap(spv_fmt: u32) -> bool {
    !matches!(spv_fmt, 0..=5 | 21..=24 | 30..=33)
}

/// Aligns and fits a multi-stage SPIR-V shader program (VS + optional HS/DS/GS + FS) to
/// Unbound's renderer interface and produces a [`Compiled`] record with `native_stages: Some(...)`.
#[allow(clippy::too_many_arguments)]
pub(crate) fn fit_stages(
    vertex: (&[u32], &str),
    hull: Option<(&[u32], &str, &str)>, // (spv, entry, preprocessed_source)
    domain: Option<(&[u32], &str)>,
    geometry: Option<(&[u32], &str)>,
    fragment: (&[u32], &str),
    uav_registers: &HashMap<String, u32>,
    uav_texture_formats: &[(u32, String)],
    named_samplers: Option<unbound_graphics::NamedSamplers>,
    opengl_shading_language: bool,
) -> Result<Compiled> {
    if hull.is_some() != domain.is_some() {
        bail!("tessellation requires both #pragma hull and #pragma domain");
    }

    let own = |words: &[u32]| -> Result<Vec<u32>> {
        if !opengl_shading_language && named_samplers.is_none() {
            crate::samplers::own_samplers(words)
        } else {
            Ok(words.to_vec())
        }
    };

    let mut stages: Vec<ParsedStage> = Vec::with_capacity(5);
    stages.push(ParsedStage::parse(
        StageKind::Vertex,
        vertex.1.to_string(),
        own(vertex.0)?,
    )?);
    let hull_source = hull.map(|(_, _, src)| src);
    if let Some((spv, entry, _)) = hull {
        stages.push(ParsedStage::parse(
            StageKind::Hull,
            entry.to_string(),
            own(spv)?,
        )?);
    }
    if let Some((spv, entry)) = domain {
        stages.push(ParsedStage::parse(
            StageKind::Domain,
            entry.to_string(),
            own(spv)?,
        )?);
    }
    if let Some((spv, entry)) = geometry {
        stages.push(ParsedStage::parse(
            StageKind::Geometry,
            entry.to_string(),
            own(spv)?,
        )?);
    }
    stages.push(ParsedStage::parse(
        StageKind::Fragment,
        fragment.1.to_string(),
        own(fragment.0)?,
    )?);

    // 1) Patch control points & tessellation execution modes (Hull -> Domain).
    // In HLSL, `[partitioning(...)]` and `[outputtopology(...)]` live on the hull shader, while
    // SPIR-V requires Spacing*/VertexOrder*/Triangles/Quads/Isolines on the domain (tessellation
    // evaluation) shader and forbids them on the hull (tessellation control) shader.
    if let (Some(hs_idx), Some(ds_idx)) = (
        stages.iter().position(|s| s.kind == StageKind::Hull),
        stages.iter().position(|s| s.kind == StageKind::Domain),
    ) {
        let mut hs_domain = None;
        let mut hs_spacing = None;
        let mut hs_winding = None;
        let hs_modes = stages[hs_idx].exec_modes.clone();
        for m in hs_modes {
            if is_tess_eval_exec_mode(m) {
                stages[hs_idx].strip_exec_modes.insert(m);
            }
            match m {
                exec_mode::TRIANGLES | exec_mode::QUADS | exec_mode::ISOLINES => {
                    hs_domain = Some(m)
                }
                exec_mode::SPACING_EQUAL
                | exec_mode::SPACING_FRACTIONAL_EVEN
                | exec_mode::SPACING_FRACTIONAL_ODD => hs_spacing = Some(m),
                exec_mode::VERTEX_ORDER_CW
                | exec_mode::VERTEX_ORDER_CCW
                | exec_mode::POINT_MODE => hs_winding = Some(m),
                _ => {}
            }
        }
        if let Some(src) = hull_source {
            let (d, sp, w) = parse_hull_tess_modes(src);
            hs_domain = hs_domain.or(d);
            hs_spacing = hs_spacing.or(sp);
            hs_winding = hs_winding.or(w);
        }
        let ds = &mut stages[ds_idx];
        let has_domain = ds.exec_modes.iter().any(|&m| {
            matches!(
                m,
                exec_mode::TRIANGLES | exec_mode::QUADS | exec_mode::ISOLINES
            )
        });
        let has_spacing = ds.exec_modes.iter().any(|&m| {
            matches!(
                m,
                exec_mode::SPACING_EQUAL
                    | exec_mode::SPACING_FRACTIONAL_EVEN
                    | exec_mode::SPACING_FRACTIONAL_ODD
            )
        });
        let ds_winding = ds.exec_modes.iter().copied().find(|&m| {
            matches!(
                m,
                exec_mode::VERTEX_ORDER_CW | exec_mode::VERTEX_ORDER_CCW | exec_mode::POINT_MODE
            )
        });
        // Hull attributes override any default tessellation modes glslang emitted on Domain
        // (e.g., standalone Domain compiles emit SpacingEqual + VertexOrderCw by default).
        if let Some(m) = hs_domain {
            ds.strip_exec_modes.insert(exec_mode::TRIANGLES);
            ds.strip_exec_modes.insert(exec_mode::QUADS);
            ds.strip_exec_modes.insert(exec_mode::ISOLINES);
            ds.add_exec_modes.push(m);
        } else if !has_domain {
            ds.add_exec_modes.push(exec_mode::TRIANGLES);
        }
        if let Some(m) = hs_spacing {
            ds.strip_exec_modes.insert(exec_mode::SPACING_EQUAL);
            ds.strip_exec_modes
                .insert(exec_mode::SPACING_FRACTIONAL_EVEN);
            ds.strip_exec_modes
                .insert(exec_mode::SPACING_FRACTIONAL_ODD);
            ds.add_exec_modes.push(m);
        } else if !has_spacing {
            ds.add_exec_modes.push(exec_mode::SPACING_EQUAL);
        }
        // On OpenGL Core, render targets keep unflipped projection Y (bottom-up) while
        // `pipelines.rs` sets `FrontFace::Ccw` for Unity's CW front faces, so OpenGL tessellation
        // requires inverted `VertexOrderCw` <-> `VertexOrderCcw`. On Vulkan, `GL.GetGPUProjectionMatrix`
        // negates row 1 (flipping Y once before wgpu's negative-height viewport), so `VertexOrderCw`
        // directly produces front-facing `VK_FRONT_FACE_COUNTER_CLOCKWISE` triangles.
        let map_winding = |m: u32| -> u32 {
            if !opengl_shading_language {
                return m;
            }
            match m {
                exec_mode::VERTEX_ORDER_CW => exec_mode::VERTEX_ORDER_CCW,
                exec_mode::VERTEX_ORDER_CCW => exec_mode::VERTEX_ORDER_CW,
                other => other,
            }
        };
        let effective_winding = hs_winding
            .or(ds_winding)
            .unwrap_or(exec_mode::VERTEX_ORDER_CW);
        ds.strip_exec_modes.insert(exec_mode::VERTEX_ORDER_CW);
        ds.strip_exec_modes.insert(exec_mode::VERTEX_ORDER_CCW);
        ds.strip_exec_modes.insert(exec_mode::POINT_MODE);
        ds.add_exec_modes.push(map_winding(effective_winding));
    }

    let geometry_input = stages
        .iter()
        .find(|s| s.kind == StageKind::Geometry)
        .and_then(|gs| {
            gs.exec_modes.iter().find_map(|&m| match m {
                exec_mode::INPUT_POINTS => Some(GeometryInput::Points),
                exec_mode::INPUT_LINES | exec_mode::INPUT_LINES_ADJACENCY => {
                    Some(GeometryInput::Lines)
                }
                exec_mode::TRIANGLES | exec_mode::INPUT_TRIANGLES_ADJACENCY => {
                    Some(GeometryInput::Triangles)
                }
                _ => None,
            })
        });

    let patch_control_points = if let Some(hs) = stages.iter().find(|s| s.kind == StageKind::Hull) {
        hull_source
            .and_then(parse_input_patch_count)
            .or_else(|| {
                hs.variables.iter().find_map(|&(id, ptr, sc)| {
                    if sc != storage_class::INPUT
                        || hs.is_builtin_var(id, ptr)
                        || hs.patches.contains(&id)
                    {
                        return None;
                    }
                    let ty = hs.pointee(ptr)?;
                    if let Some(SpvType::Array { len_id, .. }) = hs.types.get(&ty) {
                        hs.constants
                            .get(len_id)
                            .copied()
                            .filter(|&n| (1..=32).contains(&n))
                    } else {
                        None
                    }
                })
            })
            .or(hs.output_vertices)
            .unwrap_or(3)
    } else {
        0
    };

    // 2) Vertex input locations by HLSL semantic, plus OpenGL SPIR-V BuiltIn remapping.
    // glslang's HLSL frontend emits Vulkan's VertexIndex (42) / InstanceIndex (43) even under
    // TargetEnv::OpenGL, whereas GL_ARB_gl_spirv requires VertexId (5) / InstanceId (6).
    let mut vertex_inputs = false;
    let mut extra_vertex_inputs = false;
    {
        let vs = &mut stages[0];
        if opengl_shading_language {
            for (&id, &bi) in &vs.builtins {
                match bi {
                    builtin::VERTEX_INDEX => {
                        vs.new_builtins.insert(id, builtin::VERTEX_ID);
                    }
                    builtin::INSTANCE_INDEX => {
                        vs.new_builtins.insert(id, builtin::INSTANCE_ID);
                    }
                    _ => {}
                }
            }
        }
        let vars: Vec<_> = vs.variables.clone();
        for (id, ptr, sc) in vars {
            if sc != storage_class::INPUT || vs.is_builtin_var(id, ptr) {
                continue;
            }
            let Some(sem) = vs.semantics.get(&id) else {
                continue;
            };
            if let Some(loc) = vertex_input_location(sem) {
                vs.new_locations.insert(id, loc);
                vertex_inputs = true;
                if loc >= 8 {
                    extra_vertex_inputs = true;
                }
            }
        }
    }

    // 3) Inter-stage varying location alignment across adjacent stages.
    for pair in 0..stages.len() - 1 {
        let (left, right) = stages.split_at_mut(pair + 1);
        let prod = &mut left[pair];
        let cons = &mut right[0];
        let prod_arr = prod.kind.array_outputs();
        let cons_arr = cons.kind.array_inputs();
        let cons_is_frag = cons.kind == StageKind::Fragment;

        for is_patch in [false, true] {
            let mut prod_outs: Vec<(u32, u32, String)> = Vec::new();
            for &(id, ptr, sc) in &prod.variables {
                if sc != storage_class::OUTPUT
                    || prod.is_builtin_var(id, ptr)
                    || prod.patches.contains(&id) != is_patch
                {
                    continue;
                }
                let sem = prod
                    .semantics
                    .get(&id)
                    .map(|s| normalize_semantic(s))
                    .unwrap_or_else(|| {
                        format!("__LOC_{}", prod.locations.get(&id).copied().unwrap_or(0))
                    });
                prod_outs.push((id, ptr, sem));
            }
            let mut cons_ins: Vec<(u32, u32, String)> = Vec::new();
            for &(id, ptr, sc) in &cons.variables {
                if sc != storage_class::INPUT
                    || cons.is_builtin_var(id, ptr)
                    || cons.patches.contains(&id) != is_patch
                {
                    continue;
                }
                let sem = cons
                    .semantics
                    .get(&id)
                    .map(|s| normalize_semantic(s))
                    .unwrap_or_else(|| {
                        format!("__LOC_{}", cons.locations.get(&id).copied().unwrap_or(0))
                    });
                cons_ins.push((id, ptr, sem));
            }

            let mut next_loc = 0u32;
            let mut matched_prod: HashSet<u32> = HashSet::new();
            for &(cid, cptr, ref csem) in &cons_ins {
                let slots = cons.varying_slots(cptr, cons_arr && !is_patch);
                cons.new_locations.insert(cid, next_loc);
                if cons_is_frag && cons.is_integer_var(cptr) {
                    cons.add_flat.insert(cid);
                }
                if let Some(&(pid, _, _)) = prod_outs.iter().find(|(_, _, psem)| psem == csem) {
                    prod.new_locations.insert(pid, next_loc);
                    matched_prod.insert(pid);
                }
                next_loc += slots;
            }
            for &(pid, pptr, _) in &prod_outs {
                if !matched_prod.contains(&pid) {
                    let slots = prod.varying_slots(pptr, prod_arr && !is_patch);
                    prod.new_locations.insert(pid, next_loc);
                    next_loc += slots;
                }
            }
        }
    }

    // 4) Fragment outputs.
    let mut native_fragment_outputs: u8 = 0;
    let mut native_fragment_output_kinds: Vec<(u32, Scalar)> = Vec::new();
    {
        let fs = stages.last_mut().unwrap();
        let vars: Vec<_> = fs.variables.clone();
        for (id, ptr, sc) in vars {
            if sc != storage_class::OUTPUT {
                continue;
            }
            if fs.builtins.get(&id) == Some(&builtin::FRAG_DEPTH) {
                continue;
            }
            if fs.is_builtin_var(id, ptr) {
                continue;
            }
            let sem = fs.semantics.get(&id).map(String::as_str).unwrap_or("");
            if matches!(sem, "DEPTH" | "DEPTH0" | "SV_DEPTH") {
                fs.new_builtins.insert(id, builtin::FRAG_DEPTH);
                continue;
            }
            let target_idx = sem
                .strip_prefix("SV_TARGET")
                .or_else(|| sem.strip_prefix("COLOR"))
                .and_then(|s| {
                    if s.is_empty() {
                        Some(0)
                    } else {
                        s.parse().ok()
                    }
                })
                .or_else(|| fs.locations.get(&id).copied())
                .unwrap_or(0);
            fs.new_locations.insert(id, target_idx);
            if target_idx < 8 {
                native_fragment_outputs |= 1u8 << target_idx;
            }
            native_fragment_output_kinds.push((target_idx, fs.output_scalar(ptr)));
        }
        native_fragment_output_kinds.sort_by_key(|&(loc, _)| loc);
    }

    // 5) Uniform buffers across all stages (packed into group 0 bindings 0, 2, 3, ...).
    // Binding 1 in group 0 is reserved for `_UnboundDraw`.
    // Merge blocks sharing a name (especially `$Globals`) across stages so every uniform name
    // appears once at a single shared offset, rewriting per-member `OpMemberDecorate Offset` in
    // every stage's SPIR-V.
    #[derive(Clone)]
    struct StageBlockOcc {
        stage_idx: usize,
        var_id: u32,
        struct_id: u32,
        members: Vec<StageMember>,
    }
    #[derive(Clone)]
    struct StageMember {
        member_idx: u32,
        name: Option<String>,
        orig_offset: u32,
        size: u32,
        desc: Option<(Scalar, u32, u32, u32, u32)>,
    }
    let mut block_order: Vec<String> = Vec::new();
    let mut blocks_by_name: HashMap<String, Vec<StageBlockOcc>> = HashMap::new();
    for (stage_idx, stage) in stages.iter().enumerate() {
        for &(var_id, ptr_ty, sc) in &stage.variables {
            if sc != storage_class::UNIFORM {
                continue;
            }
            let Some(struct_id) = stage.pointee(ptr_ty) else {
                continue;
            };
            if stage.buffer_block_structs.contains(&struct_id)
                || !stage.block_structs.contains(&struct_id)
            {
                continue;
            }
            let Some(SpvType::Struct { members }) = stage.types.get(&struct_id) else {
                continue;
            };
            let raw_name = stage
                .names
                .get(&var_id)
                .filter(|n| !n.is_empty())
                .or_else(|| stage.names.get(&struct_id).filter(|n| !n.is_empty()))
                .cloned()
                .unwrap_or_else(|| "$Global".to_string());
            let block_name = if raw_name.is_empty() {
                "$Global".to_string()
            } else {
                raw_name
            };
            let mut stage_members = Vec::with_capacity(members.len());
            for (m_idx, &m_ty) in members.iter().enumerate() {
                let name = stage
                    .member_names
                    .get(&(struct_id, m_idx as u32))
                    .filter(|n| !n.is_empty())
                    .cloned();
                let orig_offset = stage
                    .member_offsets
                    .get(&(struct_id, m_idx as u32))
                    .copied()
                    .unwrap_or(0);
                let described = stage.describe_uniform_type(m_ty, struct_id, m_idx as u32);
                let size = described
                    .map(|x| x.5)
                    .unwrap_or_else(|| stage.type_byte_size(m_ty));
                let desc = described.map(|(s, r, c, cnt, st, _)| (s, r, c, cnt, st));
                stage_members.push(StageMember {
                    member_idx: m_idx as u32,
                    name,
                    orig_offset,
                    size,
                    desc,
                });
            }
            if !blocks_by_name.contains_key(&block_name) {
                block_order.push(block_name.clone());
            }
            blocks_by_name
                .entry(block_name)
                .or_default()
                .push(StageBlockOcc {
                    stage_idx,
                    var_id,
                    struct_id,
                    members: stage_members,
                });
        }
    }

    let mut uniforms: Vec<Uniform> = Vec::new();
    let mut blocks: Vec<BlockRange> = Vec::new();
    let mut uniform_bindings: Vec<UniformBinding> = Vec::new();
    let mut cur_binding_idx: u32 = 0; // logical index: 0 -> binding 0, k>=1 -> binding k+1
    let mut cur_binding_start: u32 = 0;
    let mut cur_offset: u32 = 0;
    let mut emitted_uniform_names: HashSet<String> = HashSet::new();

    for block_name in block_order {
        let occs = blocks_by_name.remove(&block_name).unwrap_or_default();
        if occs.is_empty() {
            continue;
        }
        // Check if every stage occurrence agrees on original offsets (e.g., a named cbuffer used
        // with `SetConstantBuffer`), with no conflicting offsets for the same name and no two
        // distinct members overlapping in byte range.
        let mut consistent_offsets = true;
        let mut named_orig_offset: HashMap<String, (u32, u32)> = HashMap::new();
        let mut ranges: Vec<(u32, u32, Option<String>)> = Vec::new();
        'check: for occ in &occs {
            for m in &occ.members {
                if let Some(ref name) = m.name {
                    if let Some(&(prev_off, prev_sz)) = named_orig_offset.get(name) {
                        if prev_off != m.orig_offset || prev_sz != m.size {
                            consistent_offsets = false;
                            break 'check;
                        }
                        continue;
                    }
                    named_orig_offset.insert(name.clone(), (m.orig_offset, m.size));
                } else if occs.len() > 1 {
                    consistent_offsets = false;
                    break 'check;
                }
                let start = m.orig_offset;
                let end = start + m.size;
                for &(r_start, r_end, ref r_name) in &ranges {
                    if r_name != &m.name && start < r_end && r_start < end {
                        consistent_offsets = false;
                        break 'check;
                    }
                }
                ranges.push((start, end, m.name.clone()));
            }
        }

        // Compute each member's merged block-local offset.
        // Key for named members: name; key for unnamed members: (occ_idx, member_idx).
        let mut merged_named_offset: HashMap<String, u32> = HashMap::new();
        let mut merged_unnamed_offset: HashMap<(usize, u32), u32> = HashMap::new();
        let mut merged_uniforms: Vec<(String, u32, (Scalar, u32, u32, u32, u32))> = Vec::new();
        let block_size: u32;

        if consistent_offsets {
            let mut max_end = 0u32;
            for (occ_idx, occ) in occs.iter().enumerate() {
                for m in &occ.members {
                    max_end = max_end.max(m.orig_offset + m.size);
                    if let Some(ref name) = m.name {
                        if !merged_named_offset.contains_key(name) {
                            merged_named_offset.insert(name.clone(), m.orig_offset);
                            if let Some(desc) = m.desc {
                                merged_uniforms.push((name.clone(), m.orig_offset, desc));
                            }
                        }
                    } else {
                        merged_unnamed_offset.insert((occ_idx, m.member_idx), m.orig_offset);
                    }
                }
            }
            block_size = max_end.max(16).div_ceil(16) * 16;
        } else {
            // Merge distinct members sequentially at 16-byte-aligned offsets (valid std140 for
            // every scalar, vector, matrix, array, and nested struct).
            let mut named_max_size: HashMap<String, u32> = HashMap::new();
            let mut named_desc: HashMap<String, (Scalar, u32, u32, u32, u32)> = HashMap::new();
            let mut named_order: Vec<String> = Vec::new();
            for occ in &occs {
                for m in &occ.members {
                    if let Some(ref name) = m.name {
                        if !named_max_size.contains_key(name) {
                            named_order.push(name.clone());
                        }
                        let entry = named_max_size.entry(name.clone()).or_insert(0);
                        *entry = (*entry).max(m.size);
                        if let Some(desc) = m.desc {
                            named_desc.entry(name.clone()).or_insert(desc);
                        }
                    }
                }
            }
            let mut cursor = 0u32;
            for name in named_order {
                let sz = named_max_size[&name];
                merged_named_offset.insert(name.clone(), cursor);
                if let Some(desc) = named_desc.get(&name).copied() {
                    merged_uniforms.push((name, cursor, desc));
                }
                cursor += sz.max(4).div_ceil(16) * 16;
            }
            for (occ_idx, occ) in occs.iter().enumerate() {
                for m in &occ.members {
                    if m.name.is_none() {
                        merged_unnamed_offset.insert((occ_idx, m.member_idx), cursor);
                        cursor += m.size.max(4).div_ceil(16) * 16;
                    }
                }
            }
            block_size = cursor.max(16).div_ceil(16) * 16;
        }

        if cur_offset - cur_binding_start + block_size > UNIFORM_BINDING_BYTES
            && cur_offset > cur_binding_start
        {
            let size = (cur_offset - cur_binding_start).div_ceil(16) * 16;
            uniform_bindings.push(UniformBinding {
                offset: cur_binding_start,
                size,
            });
            cur_offset = cur_offset.div_ceil(UNIFORM_BINDING_ALIGN) * UNIFORM_BINDING_ALIGN;
            cur_binding_start = cur_offset;
            cur_binding_idx += 1;
        }

        let g0_binding = if cur_binding_idx == 0 {
            0
        } else {
            cur_binding_idx + 1
        };
        let block_global_offset = cur_offset;
        let delta_in_binding = block_global_offset - cur_binding_start;
        cur_offset += block_size;

        blocks.push(BlockRange {
            name: block_name,
            offset: block_global_offset,
            size: block_size,
        });
        for (name, local_off, (scalar, rows, columns, count, stride)) in merged_uniforms {
            if emitted_uniform_names.insert(name.clone()) {
                uniforms.push(Uniform {
                    name,
                    offset: block_global_offset + local_off,
                    scalar,
                    rows,
                    columns,
                    count,
                    stride,
                    unread: false,
                });
            }
        }
        for (occ_idx, occ) in occs.iter().enumerate() {
            let stage = &mut stages[occ.stage_idx];
            stage.resource_bindings.insert(occ.var_id, (0, g0_binding));
            for m in &occ.members {
                let local_off = match &m.name {
                    Some(name) => merged_named_offset[name],
                    None => merged_unnamed_offset[&(occ_idx, m.member_idx)],
                };
                stage
                    .member_new_offsets
                    .insert((occ.struct_id, m.member_idx), delta_in_binding + local_off);
            }
        }
    }
    if cur_offset > cur_binding_start {
        uniform_bindings.push(UniformBinding {
            offset: cur_binding_start,
            size: (cur_offset - cur_binding_start).div_ceil(16) * 16,
        });
    }
    let uniform_size = uniform_bindings.last().map_or(0, |b| b.offset + b.size);

    // 6) Textures, samplers, storage buffers, and storage textures across all stages.
    type SlotKey = (String, bool); // (property_name, is_comparison)
    let mut tex_names: BTreeSet<SlotKey> = BTreeSet::new();
    let mut tex_dims: HashMap<SlotKey, TextureDim> = HashMap::new();
    let mut tex_slots: HashMap<SlotKey, TextureSlot> = HashMap::new();
    let mut buffers: Vec<BufferSlot> = Vec::new();
    let mut storage_textures: Vec<StorageTextureSlot> = Vec::new();
    let mut var_slot_keys: Vec<HashMap<u32, (SlotKey, bool)>> = vec![HashMap::new(); stages.len()];
    let mut var_buf_idx: Vec<HashMap<u32, u32>> = vec![HashMap::new(); stages.len()];
    let mut var_stex_idx: Vec<HashMap<u32, (u32, Option<Scalar>)>> =
        vec![HashMap::new(); stages.len()];

    // Pre-pass: collect sampled texture property names (with comparison vs non-comparison) and
    // explicit RWTexture* UAV registers so samplers can distinguish inline samplers / comparison
    // samplers and unnumbered buffers/RWTextures never collide on register numbers.
    let mut image_props: HashSet<String> = HashSet::new();
    let mut comparison_image_props: HashSet<String> = HashSet::new();
    let mut non_comparison_image_props: HashSet<String> = HashSet::new();
    let mut explicit_storage_texture_registers: HashSet<u32> = HashSet::new();
    for stage in &stages {
        for &(var_id, ptr_ty, sc) in &stage.variables {
            if sc != storage_class::UNIFORM_CONSTANT {
                continue;
            }
            let Some(ty_id) = stage.pointee(ptr_ty) else {
                continue;
            };
            let var_name = stage.names.get(&var_id).cloned().unwrap_or_default();
            match stage.types.get(&ty_id) {
                Some(SpvType::Image { depth, sampled, .. }) => {
                    if *sampled == 2 {
                        if let Some(&reg) = uav_registers.get(&var_name) {
                            explicit_storage_texture_registers.insert(reg);
                        }
                    } else {
                        let prop =
                            slot_property(&var_name, false).unwrap_or_else(|| var_name.clone());
                        let is_cmp = *depth == 1 || stage.dref_vars.contains(&var_id);
                        image_props.insert(prop.clone());
                        if is_cmp {
                            comparison_image_props.insert(prop);
                        } else {
                            non_comparison_image_props.insert(prop);
                        }
                    }
                }
                Some(SpvType::SampledImage { image_ty }) => {
                    if let Some(SpvType::Image { depth, .. }) = stage.types.get(image_ty) {
                        let stripped = var_name
                            .strip_prefix("sampler")
                            .filter(|s| !s.is_empty() && s.starts_with('_'))
                            .unwrap_or(&var_name);
                        let prop = stripped
                            .strip_suffix(".t")
                            .or_else(|| stripped.strip_suffix(".s"))
                            .unwrap_or(stripped)
                            .to_string();
                        let is_cmp = *depth == 1 || stage.dref_vars.contains(&var_id);
                        image_props.insert(prop.clone());
                        if is_cmp {
                            comparison_image_props.insert(prop);
                        } else {
                            non_comparison_image_props.insert(prop);
                        }
                    }
                }
                _ => {}
            }
        }
    }

    // Collect buffers first so we can auto-assign unnumbered UAV registers after fragment outputs,
    // matching `fit.rs`.
    struct PendingStorageTex {
        stage_idx: usize,
        var_id: u32,
        name: String,
        dim: TextureDim,
        spv_format: u32,
        sampled_scalar_32: Option<Scalar>,
        write_only: bool,
    }
    let mut pending_stex: Vec<PendingStorageTex> = Vec::new();

    for (s_idx, stage) in stages.iter().enumerate() {
        for &(var_id, ptr_ty, sc) in &stage.variables {
            let Some(ty_id) = stage.pointee(ptr_ty) else {
                continue;
            };
            if sc == storage_class::STORAGE_BUFFER
                || (sc == storage_class::UNIFORM && stage.buffer_block_structs.contains(&ty_id))
            {
                let name = stage
                    .names
                    .get(&var_id)
                    .filter(|n| !n.is_empty())
                    .or_else(|| stage.names.get(&ty_id).filter(|n| !n.is_empty()))
                    .cloned()
                    .unwrap_or_default();
                let mut read_only = stage.non_writable.contains(&var_id);
                if !read_only && let Some(SpvType::Struct { members }) = stage.types.get(&ty_id) {
                    read_only = !members.is_empty()
                        && (0..members.len() as u32)
                            .all(|m| stage.member_non_writable.contains(&(ty_id, m)));
                }
                let register = (!read_only)
                    .then(|| uav_registers.get(&name).copied())
                    .flatten();
                let idx = match buffers.iter().position(|b| b.name == name) {
                    Some(i) => {
                        buffers[i].read_only &= read_only;
                        buffers[i].register = buffers[i].register.or(register);
                        i as u32
                    }
                    None => {
                        let i = buffers.len() as u32;
                        buffers.push(BufferSlot {
                            name,
                            read_only,
                            register,
                        });
                        i
                    }
                };
                var_buf_idx[s_idx].insert(var_id, idx);
                continue;
            }
            if sc != storage_class::UNIFORM_CONSTANT {
                continue;
            }
            let var_name = stage.names.get(&var_id).cloned().unwrap_or_default();
            match stage.types.get(&ty_id).cloned() {
                Some(SpvType::Image {
                    sampled_ty,
                    dim,
                    depth,
                    arrayed,
                    ms,
                    sampled,
                    format,
                }) => {
                    if sampled == 2 {
                        let dimension = spv_texture_dim(&var_name, dim, arrayed)?;
                        let write_only = stage.non_readable.contains(&var_id)
                            || !stage.image_read_vars.contains(&var_id);
                        let sampled_scalar_32 = match stage.types.get(&sampled_ty) {
                            Some(SpvType::Float { width: 32 }) => Some(Scalar::Float),
                            Some(SpvType::Int {
                                width: 32,
                                signed: true,
                            }) => Some(Scalar::Int),
                            Some(SpvType::Int {
                                width: 32,
                                signed: false,
                            }) => Some(Scalar::Uint),
                            _ => None,
                        };
                        pending_stex.push(PendingStorageTex {
                            stage_idx: s_idx,
                            var_id,
                            name: var_name,
                            dim: dimension,
                            spv_format: format,
                            sampled_scalar_32,
                            write_only,
                        });
                        continue;
                    }
                    let prop = slot_property(&var_name, false).unwrap_or_else(|| var_name.clone());
                    let is_cmp = depth == 1 || stage.dref_vars.contains(&var_id);
                    let key = (prop.clone(), is_cmp);
                    let dimension = spv_texture_dim(&prop, dim, arrayed)?;
                    let slot = tex_slots.entry(key.clone()).or_default();
                    slot.comparison = key.1;
                    slot.multisampled = ms != 0;
                    slot.sample = if is_cmp {
                        SampleKind::Depth
                    } else {
                        match stage.types.get(&sampled_ty) {
                            Some(SpvType::Int { signed: true, .. }) => SampleKind::Sint,
                            Some(SpvType::Int { signed: false, .. }) => SampleKind::Uint,
                            _ => SampleKind::Float,
                        }
                    };
                    tex_dims.insert(key.clone(), dimension);
                    tex_names.insert(key.clone());
                    var_slot_keys[s_idx].insert(var_id, (key, false));
                }
                Some(SpvType::SampledImage { image_ty }) => {
                    // OpenGL combined image-sampler (`sampler2D`, or auto-combined `Texture2D + SamplerState`).
                    let Some(SpvType::Image {
                        sampled_ty,
                        dim,
                        depth,
                        arrayed,
                        ms,
                        ..
                    }) = stage.types.get(&image_ty).cloned()
                    else {
                        continue;
                    };
                    let stripped = var_name
                        .strip_prefix("sampler")
                        .filter(|s| !s.is_empty() && s.starts_with('_'))
                        .unwrap_or(&var_name);
                    let prop = stripped
                        .strip_suffix(".t")
                        .or_else(|| stripped.strip_suffix(".s"))
                        .unwrap_or(stripped)
                        .to_string();
                    let is_cmp = depth == 1 || stage.dref_vars.contains(&var_id);
                    let key = (prop.clone(), is_cmp);
                    let dimension = spv_texture_dim(&prop, dim, arrayed)?;
                    let slot = tex_slots.entry(key.clone()).or_default();
                    slot.comparison = key.1;
                    slot.multisampled = ms != 0;
                    slot.sampler = true;
                    slot.sample = if is_cmp {
                        SampleKind::Depth
                    } else {
                        match stage.types.get(&sampled_ty) {
                            Some(SpvType::Int { signed: true, .. }) => SampleKind::Sint,
                            Some(SpvType::Int { signed: false, .. }) => SampleKind::Uint,
                            _ => SampleKind::Float,
                        }
                    };
                    tex_dims.insert(key.clone(), dimension);
                    tex_names.insert(key.clone());
                    var_slot_keys[s_idx].insert(var_id, (key, false));
                }
                Some(SpvType::Sampler) => {
                    let property = slot_property(&var_name, true).ok_or_else(|| {
                        anyhow!(
                            "sampler `{var_name}` is neither a texture's nor an inline sampler state"
                        )
                    })?;
                    let is_inline_only = property == var_name || !image_props.contains(&property);
                    let comparison = stage.dref_vars.contains(&var_id)
                        || (is_inline_only && var_name.to_ascii_lowercase().contains("compare"))
                        || (comparison_image_props.contains(&property)
                            && !non_comparison_image_props.contains(&property));
                    let key = (property.clone(), comparison);
                    let slot = tex_slots.entry(key.clone()).or_default();
                    slot.comparison = comparison;
                    slot.sampler = true;
                    if is_inline_only {
                        if let Some(rule) = named_samplers {
                            let lower = var_name.to_ascii_lowercase();
                            let named = if lower.starts_with("sampler") {
                                lower
                            } else {
                                format!("sampler{lower}")
                            };
                            match InlineSampler::parse(&named) {
                                Ok(Some(_)) => {}
                                Ok(None) => bail!(
                                    "Unrecognized sampler '{named}' - does not match any texture and is not a recognized inline name (should contain filter and wrap modes)"
                                ),
                                Err(wrong) if rule.refuses_misspelt_inline => bail!("{wrong}"),
                                Err(_) => {}
                            }
                        }
                        let read_inline = |n: &str| match named_samplers {
                            Some(rule) if !rule.refuses_misspelt_inline => {
                                InlineSampler::read_leniently(n)
                            }
                            _ => InlineSampler::from_name(n),
                        };
                        slot.inline = if property == var_name {
                            read_inline(&var_name)
                        } else {
                            read_inline(&property).or_else(|| read_inline(&var_name))
                        };
                    }
                    tex_names.insert(key.clone());
                    var_slot_keys[s_idx].insert(var_id, (key, true));
                }
                _ => {}
            }
        }
    }

    // Auto-assign UAV registers for unnumbered writable buffers and storage textures starting
    // past the fragment color targets, skipping explicit registers (matches `fit.rs`).
    let mut next_uav_register = native_fragment_outputs.count_ones();
    for k in 0..buffers.len() {
        if buffers[k].read_only
            || buffers[k].register.is_some()
            || buffers[k].name.ends_with("@count")
        {
            continue;
        }
        while buffers
            .iter()
            .any(|b| b.register == Some(next_uav_register))
            || explicit_storage_texture_registers.contains(&next_uav_register)
        {
            next_uav_register += 1;
        }
        buffers[k].register = Some(next_uav_register);
        next_uav_register += 1;
    }
    let mut stex_specialized: Vec<Option<(u32, Scalar)>> = Vec::new();
    for st in pending_stex {
        let idx = match storage_textures.iter().position(|x| x.name == st.name) {
            Some(i) => {
                storage_textures[i].write_only &= st.write_only;
                i as u32
            }
            None => {
                let register = match uav_registers.get(&st.name).copied() {
                    Some(r) => r,
                    None => {
                        while buffers
                            .iter()
                            .any(|b| b.register == Some(next_uav_register))
                            || explicit_storage_texture_registers.contains(&next_uav_register)
                            || storage_textures
                                .iter()
                                .any(|t| t.register == next_uav_register)
                        {
                            next_uav_register += 1;
                        }
                        let r = next_uav_register;
                        next_uav_register += 1;
                        r
                    }
                };
                let (fmt, specialized) = uav_texture_formats
                    .iter()
                    .find(|(r, _)| *r == register)
                    .and_then(|(_, f)| {
                        let (spv_fmt, expected_scalar) = spv_storage_format(f)?;
                        (st.sampled_scalar_32 == Some(expected_scalar))
                            .then(|| (f.clone(), Some((spv_fmt, expected_scalar))))
                    })
                    .unwrap_or_else(|| (storage_format_name(st.spv_format).to_string(), None));
                let i = storage_textures.len() as u32;
                storage_textures.push(StorageTextureSlot {
                    name: st.name,
                    dim: st.dim,
                    format: fmt,
                    write_only: st.write_only,
                    register,
                });
                stex_specialized.push(specialized);
                i
            }
        };
        var_stex_idx[st.stage_idx].insert(st.var_id, (idx, st.sampled_scalar_32));
    }

    let main_key = (MAIN_TEXTURE.to_string(), false);
    let main_texture = tex_dims.get(&main_key).copied().unwrap_or(TextureDim::D2) == TextureDim::D2
        && tex_slots
            .get(&main_key)
            .is_some_and(|s| s.sample == SampleKind::Float && !s.multisampled && s.sampler)
        && !tex_names.contains(&(MAIN_TEXTURE.to_string(), true))
        && tex_names.remove(&main_key);
    let keys: Vec<SlotKey> = tex_names.into_iter().collect();

    let mut gl_sampler_pairs: Vec<(u32, u32, u32, u32)> = Vec::new();
    if opengl_shading_language {
        if main_texture {
            gl_sampler_pairs.push((2, 0, 2, 1));
        }
        for (k, key) in keys.iter().enumerate() {
            if tex_slots.get(key).is_some_and(|s| s.sampler) {
                gl_sampler_pairs.push((1, 2 * k as u32, 1, 2 * k as u32 + 1));
            }
        }
    }

    // Assign (group, binding) to every texture, sampler, buffer, and storage texture variable.
    let buf_count = buffers.len() as u32;
    for (s_idx, stage) in stages.iter_mut().enumerate() {
        for (&var_id, (key, is_sampler)) in &var_slot_keys[s_idx] {
            if main_texture && *key == main_key {
                stage
                    .resource_bindings
                    .insert(var_id, (2, if *is_sampler { 1 } else { 0 }));
            } else if let Some(k) = keys.iter().position(|x| x == key) {
                stage
                    .resource_bindings
                    .insert(var_id, (1, 2 * k as u32 + if *is_sampler { 1 } else { 0 }));
            }
        }
        for (&var_id, &idx) in &var_buf_idx[s_idx] {
            stage.resource_bindings.insert(var_id, (3, idx));
        }
        for (&var_id, &(idx, sampled_scalar_32)) in &var_stex_idx[s_idx] {
            stage.resource_bindings.insert(var_id, (3, buf_count + idx));
            if let Some((spv_fmt, expected_scalar)) = stex_specialized[idx as usize]
                && sampled_scalar_32 == Some(expected_scalar)
            {
                stage.storage_image_formats.insert(var_id, spv_fmt);
            }
        }
    }

    // Emit rewritten SPIR-V binaries for every active stage.
    let mut emitted_vs = None;
    let mut emitted_hs = None;
    let mut emitted_ds = None;
    let mut emitted_gs = None;
    let mut emitted_fs = None;
    for stage in &stages {
        let spv = stage.emit(opengl_shading_language)?;
        match stage.kind {
            StageKind::Vertex => emitted_vs = Some(spv),
            StageKind::Hull => emitted_hs = Some(spv),
            StageKind::Domain => emitted_ds = Some(spv),
            StageKind::Geometry => emitted_gs = Some(spv),
            StageKind::Fragment => emitted_fs = Some(spv),
        }
    }

    let textures: Vec<String> = keys.iter().map(|(n, _)| n.clone()).collect();
    let texture_dims: Vec<TextureDim> = keys
        .iter()
        .map(|k| tex_dims.get(k).copied().unwrap_or(TextureDim::D2))
        .collect();
    let texture_slots: Vec<TextureSlot> = keys
        .iter()
        .map(|k| tex_slots.get(k).copied().unwrap_or_default())
        .collect();

    let native_stages = NativeStages {
        vertex: emitted_vs.expect("vertex stage"),
        hull: emitted_hs,
        domain: emitted_ds,
        geometry: emitted_gs,
        fragment: emitted_fs.expect("fragment stage"),
        patch_control_points,
        geometry_input,
        gl_sampler_pairs,
    };

    Ok(Compiled {
        vertex: String::new(),
        fragment: String::new(),
        vertex_entry: vertex.1.to_string(),
        fragment_entry: fragment.1.to_string(),
        uniforms,
        instanced_properties: Vec::new(),
        mesh_instance_stride: None,
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size,
        uniform_bindings,
        textures,
        texture_dims,
        main_texture,
        keywords: Vec::new(),
        texture_slots,
        texture_aliases: Vec::new(),
        blocks,
        buffers,
        storage_textures,
        extra_vertex_inputs,
        vertex_inputs,
        framebuffer_fetch: 0,
        native_stages: Some(native_stages),
        native_fragment_outputs,
        native_fragment_output_kinds,
        fragment_without_depth: None,
    })
}

#[cfg(test)]
#[path = "../stages_tests.rs"]
mod tests;
