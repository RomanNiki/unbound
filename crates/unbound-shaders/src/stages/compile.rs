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
use crate::{
    BlockRange, BufferSlot, Compiled, InlineSampler, SampleKind, Scalar, StorageTextureSlot,
    TextureDim, TextureSlot, UNIFORM_BINDING_ALIGN, UNIFORM_BINDING_BYTES, Uniform, UniformBinding,
};
use anyhow::{Result, anyhow, bail};
use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};

const MAIN_TEXTURE: &str = "_MainTex";

// SPIR-V opcodes
const OP_NAME: u32 = 5;
const OP_MEMBER_NAME: u32 = 6;
const OP_LINE: u32 = 8;
const OP_EXTENSION: u32 = 10;
const OP_EXT_INST: u32 = 12;
const OP_ENTRY_POINT: u32 = 15;
const OP_EXECUTION_MODE: u32 = 16;
const OP_CAPABILITY: u32 = 17;
const OP_TYPE_VOID: u32 = 19;
const OP_TYPE_BOOL: u32 = 20;
const OP_TYPE_INT: u32 = 21;
const OP_TYPE_FLOAT: u32 = 22;
const OP_TYPE_VECTOR: u32 = 23;
const OP_TYPE_MATRIX: u32 = 24;
const OP_TYPE_IMAGE: u32 = 25;
const OP_TYPE_SAMPLER: u32 = 26;
const OP_TYPE_SAMPLED_IMAGE: u32 = 27;
const OP_TYPE_ARRAY: u32 = 28;
const OP_TYPE_RUNTIME_ARRAY: u32 = 29;
const OP_TYPE_STRUCT: u32 = 30;
const OP_TYPE_POINTER: u32 = 32;
const OP_CONSTANT: u32 = 43;
const OP_FUNCTION: u32 = 54;
const OP_FUNCTION_PARAMETER: u32 = 55;
const OP_FUNCTION_END: u32 = 56;
const OP_FUNCTION_CALL: u32 = 57;
const OP_VARIABLE: u32 = 59;
const OP_IMAGE_TEXEL_POINTER: u32 = 60;
const OP_LOAD: u32 = 61;
const OP_STORE: u32 = 62;
const OP_COPY_MEMORY: u32 = 63;
const OP_COPY_MEMORY_SIZED: u32 = 64;
const OP_DECORATE: u32 = 71;
const OP_MEMBER_DECORATE: u32 = 72;
const OP_VECTOR_SHUFFLE: u32 = 79;
const OP_COMPOSITE_CONSTRUCT: u32 = 80;
const OP_COMPOSITE_EXTRACT: u32 = 81;
const OP_COMPOSITE_INSERT: u32 = 82;
const OP_COPY_OBJECT: u32 = 83;
const OP_SAMPLED_IMAGE: u32 = 86;
const OP_IMAGE_SAMPLE_DREF_IMPLICIT_LOD: u32 = 89;
const OP_IMAGE_SAMPLE_DREF_EXPLICIT_LOD: u32 = 90;
const OP_IMAGE_SAMPLE_PROJ_DREF_IMPLICIT_LOD: u32 = 93;
const OP_IMAGE_SAMPLE_PROJ_DREF_EXPLICIT_LOD: u32 = 94;
const OP_IMAGE_DREF_GATHER: u32 = 97;
const OP_IMAGE_READ: u32 = 98;
const OP_IMAGE_WRITE: u32 = 99;
const OP_SELECT: u32 = 169;
const OP_ATOMIC_STORE: u32 = 228;
const OP_PHI: u32 = 245;
const OP_LOOP_MERGE: u32 = 246;
const OP_SELECTION_MERGE: u32 = 247;
const OP_LABEL: u32 = 248;
const OP_BRANCH: u32 = 249;
const OP_BRANCH_CONDITIONAL: u32 = 250;
const OP_SWITCH: u32 = 251;
const OP_KILL: u32 = 252;
const OP_RETURN: u32 = 253;
const OP_RETURN_VALUE: u32 = 254;
const OP_UNREACHABLE: u32 = 255;
const OP_LIFETIME_START: u32 = 256;
const OP_LIFETIME_STOP: u32 = 257;
const OP_IMAGE_SPARSE_SAMPLE_DREF_IMPLICIT_LOD: u32 = 307;
const OP_IMAGE_SPARSE_SAMPLE_DREF_EXPLICIT_LOD: u32 = 308;
const OP_IMAGE_SPARSE_DREF_GATHER: u32 = 315;
const OP_NO_LINE: u32 = 317;
const OP_IMAGE_SPARSE_READ: u32 = 320;
const OP_DECORATE_STRING: u32 = 5632;
const OP_MEMBER_DECORATE_STRING: u32 = 5633;

// SPIR-V capabilities
const CAP_STORAGE_IMAGE_EXTENDED_FORMATS: u32 = 42;

// SPIR-V storage classes
const SC_UNIFORM_CONSTANT: u32 = 0;
const SC_INPUT: u32 = 1;
const SC_UNIFORM: u32 = 2;
const SC_OUTPUT: u32 = 3;
const SC_STORAGE_BUFFER: u32 = 12;

// SPIR-V decorations
const DEC_BLOCK: u32 = 2;
const DEC_BUFFER_BLOCK: u32 = 3;
const DEC_ARRAY_STRIDE: u32 = 6;
const DEC_MATRIX_STRIDE: u32 = 7;
const DEC_BUILTIN: u32 = 11;
const DEC_FLAT: u32 = 14;
const DEC_PATCH: u32 = 15;
const DEC_NON_WRITABLE: u32 = 24;
const DEC_NON_READABLE: u32 = 25;
const DEC_LOCATION: u32 = 30;
const DEC_BINDING: u32 = 33;
const DEC_DESCRIPTOR_SET: u32 = 34;
const DEC_OFFSET: u32 = 35;
const DEC_HLSL_SEMANTIC: u32 = 5635;

const BUILTIN_VERTEX_ID: u32 = 5;
const BUILTIN_INSTANCE_ID: u32 = 6;
const BUILTIN_TESS_COORD: u32 = 13;
const BUILTIN_FRAG_DEPTH: u32 = 22;
const BUILTIN_VERTEX_INDEX: u32 = 42;
const BUILTIN_INSTANCE_INDEX: u32 = 43;
// SPIR-V ExecutionMode enum values (verified against SPIR-V 1.6 core grammar).
const EXEC_MODE_SPACING_EQUAL: u32 = 1;
const EXEC_MODE_SPACING_FRACTIONAL_EVEN: u32 = 2;
const EXEC_MODE_SPACING_FRACTIONAL_ODD: u32 = 3;
const EXEC_MODE_VERTEX_ORDER_CW: u32 = 4;
const EXEC_MODE_VERTEX_ORDER_CCW: u32 = 5;
const EXEC_MODE_POINT_MODE: u32 = 10;
const EXEC_MODE_INPUT_POINTS: u32 = 19;
const EXEC_MODE_INPUT_LINES: u32 = 20;
const EXEC_MODE_INPUT_LINES_ADJACENCY: u32 = 21;
const EXEC_MODE_TRIANGLES: u32 = 22;
const EXEC_MODE_INPUT_TRIANGLES_ADJACENCY: u32 = 23;
const EXEC_MODE_QUADS: u32 = 24;
const EXEC_MODE_ISOLINES: u32 = 25;
const EXEC_MODE_OUTPUT_VERTICES: u32 = 26;

fn is_tess_eval_exec_mode(mode: u32) -> bool {
    matches!(
        mode,
        EXEC_MODE_SPACING_EQUAL
            | EXEC_MODE_SPACING_FRACTIONAL_EVEN
            | EXEC_MODE_SPACING_FRACTIONAL_ODD
            | EXEC_MODE_VERTEX_ORDER_CW
            | EXEC_MODE_VERTEX_ORDER_CCW
            | EXEC_MODE_POINT_MODE
            | EXEC_MODE_TRIANGLES
            | EXEC_MODE_QUADS
            | EXEC_MODE_ISOLINES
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

fn decode_str(words: &[u32]) -> String {
    let bytes: Vec<u8> = words.iter().flat_map(|w| w.to_le_bytes()).collect();
    let end = bytes.iter().position(|&b| b == 0).unwrap_or(bytes.len());
    String::from_utf8_lossy(&bytes[..end]).into_owned()
}

impl ParsedStage {
    fn parse(kind: StageKind, entry_point: String, words: Vec<u32>) -> Result<Self> {
        let list = crate::fit::instructions(&words)?;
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
        for &(at, count) in &list {
            let inst = &words[at..at + count];
            let op = inst[0] & 0xffff;
            match op {
                OP_NAME if count >= 3 => {
                    let name = decode_str(&inst[2..]);
                    if !name.is_empty() {
                        s.names.insert(inst[1], name);
                    }
                }
                OP_MEMBER_NAME if count >= 4 => {
                    s.member_names
                        .insert((inst[1], inst[2]), decode_str(&inst[3..]));
                }
                OP_ENTRY_POINT if count >= 4 => {
                    s.entry_point_id = inst[2];
                }
                OP_EXECUTION_MODE if count >= 3 => {
                    s.exec_modes.push(inst[2]);
                    if count >= 4 && inst[2] == EXEC_MODE_OUTPUT_VERTICES {
                        s.output_vertices = Some(inst[3]);
                    }
                }
                OP_DECORATE_STRING if count >= 4 && inst[2] == DEC_HLSL_SEMANTIC => {
                    s.semantics
                        .insert(inst[1], decode_str(&inst[3..]).to_ascii_uppercase());
                }
                OP_DECORATE if count >= 3 => match inst[2] {
                    DEC_BLOCK => {
                        s.block_structs.insert(inst[1]);
                    }
                    DEC_BUFFER_BLOCK => {
                        s.buffer_block_structs.insert(inst[1]);
                    }
                    DEC_NON_WRITABLE => {
                        s.non_writable.insert(inst[1]);
                    }
                    DEC_NON_READABLE => {
                        s.non_readable.insert(inst[1]);
                    }
                    DEC_PATCH => {
                        s.patches.insert(inst[1]);
                    }
                    DEC_BUILTIN if count >= 4 => {
                        s.builtins.insert(inst[1], inst[3]);
                    }
                    DEC_LOCATION if count >= 4 => {
                        s.locations.insert(inst[1], inst[3]);
                    }
                    DEC_ARRAY_STRIDE if count >= 4 => {
                        s.array_strides.insert(inst[1], inst[3]);
                    }
                    _ => {}
                },
                OP_MEMBER_DECORATE if count >= 4 => match inst[3] {
                    DEC_OFFSET if count >= 5 => {
                        s.member_offsets.insert((inst[1], inst[2]), inst[4]);
                    }
                    DEC_BUILTIN if count >= 5 => {
                        s.member_builtins.insert((inst[1], inst[2]), inst[4]);
                    }
                    DEC_NON_WRITABLE => {
                        s.member_non_writable.insert((inst[1], inst[2]));
                    }
                    DEC_MATRIX_STRIDE if count >= 5 => {
                        s.member_matrix_strides.insert((inst[1], inst[2]), inst[4]);
                    }
                    _ => {}
                },
                OP_TYPE_VOID if count >= 2 => {
                    s.types.insert(inst[1], SpvType::Void);
                }
                OP_TYPE_BOOL if count >= 2 => {
                    s.types.insert(inst[1], SpvType::Bool);
                }
                OP_TYPE_INT if count >= 4 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Int {
                            width: inst[2],
                            signed: inst[3] != 0,
                        },
                    );
                }
                OP_TYPE_FLOAT if count >= 3 => {
                    s.types.insert(inst[1], SpvType::Float { width: inst[2] });
                }
                OP_TYPE_VECTOR if count >= 4 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Vector {
                            elem: inst[2],
                            count: inst[3],
                        },
                    );
                }
                OP_TYPE_MATRIX if count >= 4 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Matrix {
                            col: inst[2],
                            cols: inst[3],
                        },
                    );
                }
                OP_TYPE_IMAGE if count >= 9 => {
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
                OP_TYPE_SAMPLER if count >= 2 => {
                    s.types.insert(inst[1], SpvType::Sampler);
                }
                OP_TYPE_SAMPLED_IMAGE if count >= 3 => {
                    s.types
                        .insert(inst[1], SpvType::SampledImage { image_ty: inst[2] });
                }
                OP_TYPE_ARRAY if count >= 4 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Array {
                            elem: inst[2],
                            len_id: inst[3],
                        },
                    );
                }
                OP_TYPE_RUNTIME_ARRAY if count >= 3 => {
                    s.types.insert(inst[1], SpvType::RuntimeArray);
                }
                OP_TYPE_STRUCT if count >= 2 => {
                    s.types.insert(
                        inst[1],
                        SpvType::Struct {
                            members: inst[2..].to_vec(),
                        },
                    );
                }
                OP_TYPE_POINTER if count >= 4 => {
                    s.types
                        .insert(inst[1], SpvType::Pointer { pointee: inst[3] });
                }
                OP_CONSTANT if count >= 4 => {
                    s.constants.insert(inst[2], inst[3]);
                }
                OP_VARIABLE if count >= 4 => {
                    s.variables.push((inst[2], inst[1], inst[3]));
                }
                OP_LOAD if count >= 4 => {
                    load_src.insert(inst[2], inst[3]);
                }
                OP_SAMPLED_IMAGE if count >= 5 => {
                    sampled_img.insert(inst[2], (inst[3], inst[4]));
                }
                OP_IMAGE_READ | OP_IMAGE_SPARSE_READ if count >= 4 => {
                    let var = load_src.get(&inst[3]).copied().unwrap_or(inst[3]);
                    s.image_read_vars.insert(var);
                }
                OP_IMAGE_TEXEL_POINTER if count >= 4 => {
                    s.image_read_vars.insert(inst[3]);
                }
                OP_IMAGE_SAMPLE_DREF_IMPLICIT_LOD
                | OP_IMAGE_SAMPLE_DREF_EXPLICIT_LOD
                | OP_IMAGE_SAMPLE_PROJ_DREF_IMPLICIT_LOD
                | OP_IMAGE_SAMPLE_PROJ_DREF_EXPLICIT_LOD
                | OP_IMAGE_DREF_GATHER
                | OP_IMAGE_SPARSE_SAMPLE_DREF_IMPLICIT_LOD
                | OP_IMAGE_SPARSE_SAMPLE_DREF_EXPLICIT_LOD
                | OP_IMAGE_SPARSE_DREF_GATHER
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
        let list = crate::fit::instructions(&self.words)?;
        let mut bound = self.words[3];

        // 1) Plan storage image OpTypeImage format specialization.
        let mut img_ty_vars: BTreeMap<u32, Vec<(u32, u32, u32)>> = BTreeMap::new(); // img_ty -> [(var_id, ptr_ty, desired_fmt)]
        let mut img_ty_orig_fmt: HashMap<u32, u32> = HashMap::new();
        for &(var_id, ptr_ty, sc) in &self.variables {
            if sc != SC_UNIFORM_CONSTANT {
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
                        let id = bound;
                        bound += 1;
                        clone_image_types
                            .entry(*img_ty)
                            .or_default()
                            .push((id, desired));
                        id
                    });
                    let new_ptr_ty = *per_ptr_fmt.entry((ptr_ty, desired)).or_insert_with(|| {
                        let id = bound;
                        bound += 1;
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
        for &(at, count) in &list {
            let inst = &self.words[at..at + count];
            let op = inst[0] & 0xffff;
            if op == OP_FUNCTION {
                in_function = true;
                loaded_cloned_img.clear();
                continue;
            }
            if op == OP_FUNCTION_END {
                in_function = false;
                loaded_cloned_img.clear();
                continue;
            }
            if op == OP_FUNCTION_PARAMETER && count >= 3 && self.is_storage_image_type(inst[1]) {
                bail!("RW textures passed to functions are not supported");
            }
            if !in_function || var_new_ptr_ty.is_empty() {
                continue;
            }
            if op == OP_LOAD && count >= 4 && var_new_img_ty.contains_key(&inst[3]) {
                loaded_cloned_img.insert(inst[2], inst[3]);
                continue;
            }
            if matches!(
                op,
                OP_VARIABLE
                    | OP_LOAD
                    | OP_IMAGE_TEXEL_POINTER
                    | OP_LINE
                    | OP_NO_LINE
                    | OP_LOOP_MERGE
                    | OP_SELECTION_MERGE
                    | OP_LABEL
                    | OP_BRANCH
                    | OP_BRANCH_CONDITIONAL
                    | OP_SWITCH
                    | OP_KILL
                    | OP_RETURN
                    | OP_UNREACHABLE
            ) {
                continue;
            }
            let id_operands: &[u32] = match op {
                OP_STORE | OP_COPY_MEMORY | OP_COPY_MEMORY_SIZED | OP_ATOMIC_STORE
                | OP_RETURN_VALUE => inst.get(1..).unwrap_or(&[]),
                OP_FUNCTION_CALL => inst.get(4..).unwrap_or(&[]),
                OP_EXT_INST => inst.get(5..).unwrap_or(&[]),
                OP_VECTOR_SHUFFLE => inst.get(3..5.min(count)).unwrap_or(&[]),
                OP_COMPOSITE_EXTRACT => inst.get(3..4.min(count)).unwrap_or(&[]),
                OP_COMPOSITE_INSERT => inst.get(3..5.min(count)).unwrap_or(&[]),
                OP_IMAGE_WRITE => inst.get(1..4.min(count)).unwrap_or(&[]),
                87..=98 | 305..=320 => inst.get(3..5.min(count)).unwrap_or(&[]),
                OP_LIFETIME_START | OP_LIFETIME_STOP => inst.get(1..2.min(count)).unwrap_or(&[]),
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
                OP_COPY_OBJECT | OP_PHI | OP_SELECT | OP_RETURN_VALUE | OP_FUNCTION_CALL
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
        for &(at, count) in &list {
            let inst = &self.words[at..at + count];
            let op = inst[0] & 0xffff;
            if op == OP_CAPABILITY && count >= 2 && inst[1] == CAP_STORAGE_IMAGE_EXTENDED_FORMATS {
                has_ext_storage_cap = true;
            }
            if op == OP_IMAGE_WRITE && count >= 4 {
                if let Some(&(scalar_ty, _)) = val_narrow.get(&inst[3])
                    && !vec4_for.contains_key(&scalar_ty)
                {
                    let id = bound;
                    bound += 1;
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

        let mut out: Vec<u32> = Vec::with_capacity(self.words.len() + 64);
        out.extend_from_slice(&self.words[..5]);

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

        for &(at, count) in &list {
            let inst = &self.words[at..at + count];
            let op = inst[0] & 0xffff;

            // Strip SPV_GOOGLE_hlsl_functionality1 extension & string decorations.
            if op == OP_EXTENSION && decode_str(&inst[1..]) == "SPV_GOOGLE_hlsl_functionality1" {
                continue;
            }
            if op == OP_DECORATE_STRING || op == OP_MEMBER_DECORATE_STRING {
                continue;
            }
            if op == OP_CAPABILITY {
                out.extend_from_slice(inst);
                if emit_ext_storage_cap && !inserted_ext_cap {
                    inserted_ext_cap = true;
                    out.extend_from_slice(&[
                        (2 << 16) | OP_CAPABILITY,
                        CAP_STORAGE_IMAGE_EXTENDED_FORMATS,
                    ]);
                }
                continue;
            }
            if op == OP_EXECUTION_MODE && count >= 3 && self.strip_exec_modes.contains(&inst[2]) {
                continue;
            }
            if op == OP_ENTRY_POINT && !inserted_exec_modes && !self.add_exec_modes.is_empty() {
                out.extend_from_slice(inst);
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
                        out.extend_from_slice(&[(3 << 16) | OP_EXECUTION_MODE, ep, mode]);
                    }
                }
                continue;
            }

            // Before the first type/constant/global/function section, emit any missing decorations.
            if !inserted_decs && is_type_or_const_or_var(op) {
                inserted_decs = true;
                for (&id, &loc) in &self.new_locations {
                    if !emitted_locations.contains(&id) {
                        out.extend_from_slice(&[(4 << 16) | OP_DECORATE, id, DEC_LOCATION, loc]);
                    }
                }
                for (&id, &bi) in &self.new_builtins {
                    if !emitted_builtins.contains(&id) {
                        out.extend_from_slice(&[(4 << 16) | OP_DECORATE, id, DEC_BUILTIN, bi]);
                    }
                }
                for &id in &self.add_flat {
                    if !emitted_flats.contains(&id) {
                        out.extend_from_slice(&[(3 << 16) | OP_DECORATE, id, DEC_FLAT]);
                    }
                }
                for (&id, &(group, binding)) in &self.resource_bindings {
                    if !opengl_mode && !emitted_sets.contains(&id) {
                        out.extend_from_slice(&[
                            (4 << 16) | OP_DECORATE,
                            id,
                            DEC_DESCRIPTOR_SET,
                            group,
                        ]);
                    }
                    if !emitted_bindings.contains(&id) {
                        let word_idx = out.len() + 3;
                        out.extend_from_slice(&[(4 << 16) | OP_DECORATE, id, DEC_BINDING, binding]);
                        if opengl_mode {
                            gl_binding_remaps.push((word_idx, group, binding));
                        }
                    }
                }
            }

            if op == OP_DECORATE && count >= 3 {
                let id = inst[1];
                let dec = inst[2];
                match dec {
                    DEC_LOCATION if count >= 4 => {
                        if self.new_builtins.contains_key(&id) {
                            // Replaced with BuiltIn (e.g. DX9 DEPTH -> FragDepth).
                            continue;
                        }
                        let loc = self.new_locations.get(&id).copied().unwrap_or(inst[3]);
                        emitted_locations.insert(id);
                        out.extend_from_slice(&[(4 << 16) | OP_DECORATE, id, DEC_LOCATION, loc]);
                        continue;
                    }
                    DEC_BUILTIN if count >= 4 => {
                        let bi = self.new_builtins.get(&id).copied().unwrap_or(inst[3]);
                        emitted_builtins.insert(id);
                        out.extend_from_slice(&[(4 << 16) | OP_DECORATE, id, DEC_BUILTIN, bi]);
                        continue;
                    }
                    DEC_FLAT => {
                        emitted_flats.insert(id);
                    }
                    DEC_PATCH => {
                        // glslang's HLSL frontend erroneously decorates SV_DomainLocation
                        // (`BuiltIn TessCoord`) with `Patch`, which breaks Vulkan tessellation
                        // codegen on NVIDIA (TessCoord is per-vertex, not per-patch).
                        if self.builtins.get(&id) == Some(&BUILTIN_TESS_COORD) {
                            continue;
                        }
                    }
                    DEC_DESCRIPTOR_SET if count >= 4 => {
                        if opengl_mode {
                            // OpenGL SPIR-V forbids DescriptorSet decorations.
                            continue;
                        }
                        if let Some(&(group, _)) = self.resource_bindings.get(&id) {
                            emitted_sets.insert(id);
                            out.extend_from_slice(&[
                                (4 << 16) | OP_DECORATE,
                                id,
                                DEC_DESCRIPTOR_SET,
                                group,
                            ]);
                            continue;
                        }
                    }
                    DEC_BINDING if count >= 4 => {
                        if let Some(&(group, binding)) = self.resource_bindings.get(&id) {
                            emitted_bindings.insert(id);
                            let word_idx = out.len() + 3;
                            out.extend_from_slice(&[
                                (4 << 16) | OP_DECORATE,
                                id,
                                DEC_BINDING,
                                binding,
                            ]);
                            if opengl_mode {
                                gl_binding_remaps.push((word_idx, group, binding));
                            }
                            continue;
                        }
                    }
                    _ => {}
                }
            }

            if op == OP_MEMBER_DECORATE
                && count >= 5
                && inst[3] == DEC_OFFSET
                && let Some(&new_off) = self.member_new_offsets.get(&(inst[1], inst[2]))
            {
                let mut patched = inst.to_vec();
                patched[4] = new_off;
                out.extend_from_slice(&patched);
                continue;
            }

            if (op == OP_TYPE_INT || op == OP_TYPE_FLOAT)
                && count >= 3
                && let Some(&v4) = new_vec4_after_scalar.get(&inst[1])
            {
                out.extend_from_slice(inst);
                out.extend_from_slice(&[(4 << 16) | OP_TYPE_VECTOR, v4, inst[1], 4]);
                continue;
            }

            if op == OP_TYPE_IMAGE && count >= 9 {
                if let Some(&new_fmt) = in_place_image_format.get(&inst[1]) {
                    let mut patched = inst.to_vec();
                    patched[8] = new_fmt;
                    out.extend_from_slice(&patched);
                } else {
                    out.extend_from_slice(inst);
                }
                if let Some(clones) = clone_image_types.get(&inst[1]) {
                    for &(new_img_ty, new_fmt) in clones {
                        let mut patched = inst.to_vec();
                        patched[1] = new_img_ty;
                        patched[8] = new_fmt;
                        out.extend_from_slice(&patched);
                    }
                }
                continue;
            }

            if op == OP_TYPE_POINTER && count >= 4 {
                out.extend_from_slice(inst);
                if let Some(clones) = clone_ptr_types.get(&inst[1]) {
                    for &(new_ptr_ty, new_img_ty) in clones {
                        out.extend_from_slice(&[
                            (4 << 16) | OP_TYPE_POINTER,
                            new_ptr_ty,
                            inst[2],
                            new_img_ty,
                        ]);
                    }
                }
                continue;
            }

            if op == OP_VARIABLE
                && count >= 4
                && let Some(&new_ptr_ty) = var_new_ptr_ty.get(&inst[2])
            {
                let mut patched = inst.to_vec();
                patched[1] = new_ptr_ty;
                out.extend_from_slice(&patched);
                continue;
            }

            if op == OP_LOAD
                && count >= 4
                && let Some(&new_img_ty) = var_new_img_ty.get(&inst[3])
            {
                let mut patched = inst.to_vec();
                patched[1] = new_img_ty;
                out.extend_from_slice(&patched);
                continue;
            }

            if op == OP_IMAGE_WRITE
                && count >= 4
                && let Some(&(scalar_ty, n)) = val_narrow.get(&inst[3])
            {
                let v4 = vec4_for[&scalar_ty];
                let widened = bound;
                bound += 1;
                if n == 1 {
                    out.extend_from_slice(&[
                        (7 << 16) | OP_COMPOSITE_CONSTRUCT,
                        v4,
                        widened,
                        inst[3],
                        inst[3],
                        inst[3],
                        inst[3],
                    ]);
                } else {
                    let third = if n == 3 { 2 } else { 0 };
                    out.extend_from_slice(&[
                        (9 << 16) | OP_VECTOR_SHUFFLE,
                        v4,
                        widened,
                        inst[3],
                        inst[3],
                        0,
                        1,
                        third,
                        0,
                    ]);
                }
                out.push(inst[0]);
                out.push(inst[1]);
                out.push(inst[2]);
                out.push(widened);
                out.extend_from_slice(&inst[4..]);
                continue;
            }

            out.extend_from_slice(inst);
        }

        out[3] = bound;

        Ok(NativeSpirv {
            words: out,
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
        Some("tri") => Some(EXEC_MODE_TRIANGLES),
        Some("quad") => Some(EXEC_MODE_QUADS),
        Some("isoline") => Some(EXEC_MODE_ISOLINES),
        _ => None,
    };
    let spacing = match find_attr("partitioning").as_deref() {
        Some("integer") | Some("pow2") => Some(EXEC_MODE_SPACING_EQUAL),
        Some("fractional_even") => Some(EXEC_MODE_SPACING_FRACTIONAL_EVEN),
        Some("fractional_odd") => Some(EXEC_MODE_SPACING_FRACTIONAL_ODD),
        _ => None,
    };
    let winding = match find_attr("outputtopology").as_deref() {
        Some("triangle_cw") => Some(EXEC_MODE_VERTEX_ORDER_CW),
        Some("triangle_ccw") => Some(EXEC_MODE_VERTEX_ORDER_CCW),
        Some("point") => Some(EXEC_MODE_POINT_MODE),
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
                EXEC_MODE_TRIANGLES | EXEC_MODE_QUADS | EXEC_MODE_ISOLINES => hs_domain = Some(m),
                EXEC_MODE_SPACING_EQUAL
                | EXEC_MODE_SPACING_FRACTIONAL_EVEN
                | EXEC_MODE_SPACING_FRACTIONAL_ODD => hs_spacing = Some(m),
                EXEC_MODE_VERTEX_ORDER_CW | EXEC_MODE_VERTEX_ORDER_CCW | EXEC_MODE_POINT_MODE => {
                    hs_winding = Some(m)
                }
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
                EXEC_MODE_TRIANGLES | EXEC_MODE_QUADS | EXEC_MODE_ISOLINES
            )
        });
        let has_spacing = ds.exec_modes.iter().any(|&m| {
            matches!(
                m,
                EXEC_MODE_SPACING_EQUAL
                    | EXEC_MODE_SPACING_FRACTIONAL_EVEN
                    | EXEC_MODE_SPACING_FRACTIONAL_ODD
            )
        });
        let ds_winding = ds.exec_modes.iter().copied().find(|&m| {
            matches!(
                m,
                EXEC_MODE_VERTEX_ORDER_CW | EXEC_MODE_VERTEX_ORDER_CCW | EXEC_MODE_POINT_MODE
            )
        });
        // Hull attributes override any default tessellation modes glslang emitted on Domain
        // (e.g., standalone Domain compiles emit SpacingEqual + VertexOrderCw by default).
        if let Some(m) = hs_domain {
            ds.strip_exec_modes.insert(EXEC_MODE_TRIANGLES);
            ds.strip_exec_modes.insert(EXEC_MODE_QUADS);
            ds.strip_exec_modes.insert(EXEC_MODE_ISOLINES);
            ds.add_exec_modes.push(m);
        } else if !has_domain {
            ds.add_exec_modes.push(EXEC_MODE_TRIANGLES);
        }
        if let Some(m) = hs_spacing {
            ds.strip_exec_modes.insert(EXEC_MODE_SPACING_EQUAL);
            ds.strip_exec_modes
                .insert(EXEC_MODE_SPACING_FRACTIONAL_EVEN);
            ds.strip_exec_modes.insert(EXEC_MODE_SPACING_FRACTIONAL_ODD);
            ds.add_exec_modes.push(m);
        } else if !has_spacing {
            ds.add_exec_modes.push(EXEC_MODE_SPACING_EQUAL);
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
                EXEC_MODE_VERTEX_ORDER_CW => EXEC_MODE_VERTEX_ORDER_CCW,
                EXEC_MODE_VERTEX_ORDER_CCW => EXEC_MODE_VERTEX_ORDER_CW,
                other => other,
            }
        };
        let effective_winding = hs_winding
            .or(ds_winding)
            .unwrap_or(EXEC_MODE_VERTEX_ORDER_CW);
        ds.strip_exec_modes.insert(EXEC_MODE_VERTEX_ORDER_CW);
        ds.strip_exec_modes.insert(EXEC_MODE_VERTEX_ORDER_CCW);
        ds.strip_exec_modes.insert(EXEC_MODE_POINT_MODE);
        ds.add_exec_modes.push(map_winding(effective_winding));
    }

    let geometry_input = stages
        .iter()
        .find(|s| s.kind == StageKind::Geometry)
        .and_then(|gs| {
            gs.exec_modes.iter().find_map(|&m| match m {
                EXEC_MODE_INPUT_POINTS => Some(GeometryInput::Points),
                EXEC_MODE_INPUT_LINES | EXEC_MODE_INPUT_LINES_ADJACENCY => {
                    Some(GeometryInput::Lines)
                }
                EXEC_MODE_TRIANGLES | EXEC_MODE_INPUT_TRIANGLES_ADJACENCY => {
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
                    if sc != SC_INPUT || hs.is_builtin_var(id, ptr) || hs.patches.contains(&id) {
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
                    BUILTIN_VERTEX_INDEX => {
                        vs.new_builtins.insert(id, BUILTIN_VERTEX_ID);
                    }
                    BUILTIN_INSTANCE_INDEX => {
                        vs.new_builtins.insert(id, BUILTIN_INSTANCE_ID);
                    }
                    _ => {}
                }
            }
        }
        let vars: Vec<_> = vs.variables.clone();
        for (id, ptr, sc) in vars {
            if sc != SC_INPUT || vs.is_builtin_var(id, ptr) {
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
                if sc != SC_OUTPUT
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
                if sc != SC_INPUT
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
            if sc != SC_OUTPUT {
                continue;
            }
            if fs.builtins.get(&id) == Some(&BUILTIN_FRAG_DEPTH) {
                continue;
            }
            if fs.is_builtin_var(id, ptr) {
                continue;
            }
            let sem = fs.semantics.get(&id).map(String::as_str).unwrap_or("");
            if matches!(sem, "DEPTH" | "DEPTH0" | "SV_DEPTH") {
                fs.new_builtins.insert(id, BUILTIN_FRAG_DEPTH);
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
            if sc != SC_UNIFORM {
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
            if sc != SC_UNIFORM_CONSTANT {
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
            if sc == SC_STORAGE_BUFFER
                || (sc == SC_UNIFORM && stage.buffer_block_structs.contains(&ty_id))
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
            if sc != SC_UNIFORM_CONSTANT {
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
mod tests {
    use super::*;

    #[test]
    fn parses_input_patch_control_point_count() {
        assert_eq!(
            parse_input_patch_count(
                "CP hull(InputPatch<CP, 3> p, uint id : SV_OutputControlPointID)"
            ),
            Some(3)
        );
        assert_eq!(
            parse_input_patch_count("CP hull(InputPatch<MyType<float4>, 4> p)"),
            Some(4)
        );
        assert_eq!(parse_input_patch_count("void vert() {}"), None);
    }

    #[test]
    fn compiles_and_fits_geometry_and_tessellation_for_vulkan_and_opengl() {
        let geom_src = r#"
            cbuffer _Globals { float _HalfSize; float4x4 _MVP; };
            Texture2D _DataTex;
            SamplerState sampler_DataTex;
            StructuredBuffer<float4> _Colors;
            struct app { float4 vertex : POSITION; float2 uv : TEXCOORD0; };
            struct v2g { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct g2f { float4 pos : SV_POSITION; float4 col : COLOR0; };
            v2g vert(app v) { v2g o; o.pos = v.vertex; o.uv = v.uv; return o; }
            [maxvertexcount(4)]
            void geom(point v2g input[1], uint pid : SV_PrimitiveID, inout TriangleStream<g2f> stream) {
                float4 tc = _DataTex.SampleLevel(sampler_DataTex, input[0].uv, 0);
                float4 bc = _Colors[pid];
                for (int i = 0; i < 4; i++) {
                    g2f o;
                    o.pos = mul(_MVP, input[0].pos + float4(_HalfSize, 0, 0, 0));
                    o.col = tc * bc;
                    stream.Append(o);
                }
            }
            float4 frag(g2f i) : SV_Target { return i.col; }
        "#;
        let compiler = shaderc::Compiler::new().unwrap();
        for opengl in [false, true] {
            let compile = |kind: shaderc::ShaderKind, entry: &str, invert_y: bool| -> Vec<u32> {
                let mut o = shaderc::CompileOptions::new().unwrap();
                o.set_source_language(shaderc::SourceLanguage::HLSL);
                o.set_auto_bind_uniforms(true);
                o.set_auto_map_locations(true);
                o.set_hlsl_functionality1(true);
                o.set_hlsl_io_mapping(true);
                if opengl {
                    o.set_target_env(
                        shaderc::TargetEnv::OpenGL,
                        shaderc::EnvVersion::OpenGL4_5 as u32,
                    );
                    o.set_auto_combined_image_sampler(true);
                } else {
                    o.set_target_env(
                        shaderc::TargetEnv::Vulkan,
                        shaderc::EnvVersion::Vulkan1_1 as u32,
                    );
                    if invert_y {
                        o.set_invert_y(true);
                    }
                }
                compiler
                    .compile_into_spirv(geom_src, kind, "g.hlsl", entry, Some(&o))
                    .unwrap()
                    .as_binary()
                    .to_vec()
            };
            let vs = compile(shaderc::ShaderKind::Vertex, "vert", false);
            let gs = compile(shaderc::ShaderKind::Geometry, "geom", true);
            let fs = compile(shaderc::ShaderKind::Fragment, "frag", false);
            let compiled = fit_stages(
                (&vs, "vert"),
                None,
                None,
                Some((&gs, "geom")),
                (&fs, "frag"),
                &HashMap::new(),
                &[],
                None,
                opengl,
            )
            .unwrap();
            assert!(compiled.native_stages.is_some());
            assert!(compiled.vertex_inputs);
            assert_eq!(compiled.native_fragment_outputs, 1);
            assert!(compiled.uniforms.iter().any(|u| u.name == "_HalfSize"));
            assert!(compiled.uniforms.iter().any(|u| u.name == "_MVP"));
            assert!(compiled.textures.iter().any(|t| t == "_DataTex"));
            let data_tex_idx = compiled
                .textures
                .iter()
                .position(|t| t == "_DataTex")
                .unwrap();
            assert!(!compiled.texture_slots[data_tex_idx].comparison);
            assert_eq!(
                compiled.texture_slots[data_tex_idx].sample,
                SampleKind::Float
            );
            assert!(
                compiled
                    .buffers
                    .iter()
                    .any(|b| b.name == "_Colors" && b.read_only)
            );
            let ns = compiled.native_stages.unwrap();
            assert!(ns.geometry.is_some());
            assert_eq!(ns.patch_control_points, 0);
            if opengl {
                assert!(!ns.geometry.unwrap().gl_binding_remaps.is_empty());
                assert!(!ns.gl_sampler_pairs.is_empty());
            }
        }
    }

    #[test]
    fn remaps_opengl_vertex_id_and_tessellation_execution_modes_and_sampler2d() {
        let compiler = shaderc::Compiler::new().unwrap();
        let compile =
            |src: &str, kind: shaderc::ShaderKind, entry: &str, opengl: bool| -> Vec<u32> {
                let mut o = shaderc::CompileOptions::new().unwrap();
                o.set_source_language(shaderc::SourceLanguage::HLSL);
                o.set_auto_bind_uniforms(true);
                o.set_auto_map_locations(true);
                o.set_hlsl_functionality1(true);
                o.set_hlsl_io_mapping(true);
                o.set_optimization_level(shaderc::OptimizationLevel::Zero);
                if opengl {
                    o.set_target_env(
                        shaderc::TargetEnv::OpenGL,
                        shaderc::EnvVersion::OpenGL4_5 as u32,
                    );
                    o.set_auto_combined_image_sampler(true);
                } else {
                    o.set_target_env(
                        shaderc::TargetEnv::Vulkan,
                        shaderc::EnvVersion::Vulkan1_1 as u32,
                    );
                }
                compiler
                    .compile_into_spirv(src, kind, "t.hlsl", entry, Some(&o))
                    .unwrap()
                    .as_binary()
                    .to_vec()
            };

        // 1) SV_VertexID / SV_InstanceID remap to OpenGL BuiltIn VertexId (5) / InstanceId (6).
        let proc_src = r#"
            struct v2g { float4 pos : POSITION; float4 col : COLOR0; };
            struct g2f { float4 pos : SV_POSITION; float4 col : COLOR0; };
            v2g vert(uint vid : SV_VertexID, uint iid : SV_InstanceID) {
                v2g o;
                o.pos = float4((float)vid, (float)iid, 0, 1);
                o.col = float4(1, 0, 0, 1);
                return o;
            }
            [maxvertexcount(3)]
            void geom(point v2g input[1], inout TriangleStream<g2f> stream) {
                g2f o; o.pos = input[0].pos; o.col = input[0].col;
                stream.Append(o); stream.Append(o); stream.Append(o);
            }
            float4 frag(g2f i) : SV_Target { return i.col; }
        "#;
        let vs_gl = compile(proc_src, shaderc::ShaderKind::Vertex, "vert", true);
        let gs_gl = compile(proc_src, shaderc::ShaderKind::Geometry, "geom", true);
        let fs_gl = compile(proc_src, shaderc::ShaderKind::Fragment, "frag", true);
        let fitted = fit_stages(
            (&vs_gl, "vert"),
            None,
            None,
            Some((&gs_gl, "geom")),
            (&fs_gl, "frag"),
            &HashMap::new(),
            &[],
            None,
            true,
        )
        .unwrap();
        let emitted_vs = ParsedStage::parse(
            StageKind::Vertex,
            "vert".into(),
            fitted.native_stages.unwrap().vertex.words,
        )
        .unwrap();
        assert!(
            emitted_vs
                .builtins
                .values()
                .any(|&b| b == BUILTIN_VERTEX_ID)
        );
        assert!(
            emitted_vs
                .builtins
                .values()
                .any(|&b| b == BUILTIN_INSTANCE_ID)
        );
        assert!(
            !emitted_vs
                .builtins
                .values()
                .any(|&b| b == BUILTIN_VERTEX_INDEX)
        );
        assert!(
            !emitted_vs
                .builtins
                .values()
                .any(|&b| b == BUILTIN_INSTANCE_INDEX)
        );

        // 2) Hull [partitioning("fractional_odd")] + [outputtopology("triangle_ccw")] override
        // Domain's default SpacingEqual / VertexOrderCw on both Vulkan and OpenGL.
        let tess_src = r#"
            struct sampler2D_f { Texture2D<float4> t; SamplerState s; };
            #define tex2Dlod(x, v) ((x).t.SampleLevel((x).s, (v).xy, (v).w))
            sampler2D_f _DispTex;
            struct CP { float4 pos : INTERNALTESSPOS; float2 uv : TEXCOORD0; };
            struct Factors { float edge[3] : SV_TessFactor; float inside : SV_InsideTessFactor; };
            struct d2f { float4 pos : SV_POSITION; float4 col : COLOR0; };
            CP vert(float4 p : POSITION, float2 uv : TEXCOORD0) { CP o; o.pos = p; o.uv = uv; return o; }
            Factors pc(InputPatch<CP, 3> p) {
                Factors f; f.edge[0]=2.5; f.edge[1]=2.5; f.edge[2]=2.5; f.inside=2.5; return f;
            }
            [domain("tri")]
            [partitioning("fractional_odd")]
            [outputtopology("triangle_ccw")]
            [patchconstantfunc("pc")]
            [outputcontrolpoints(3)]
            CP hull(InputPatch<CP, 3> p, uint id : SV_OutputControlPointID) { return p[id]; }
            [domain("tri")]
            d2f domain(Factors f, OutputPatch<CP, 3> p, float3 b : SV_DomainLocation) {
                d2f o;
                o.pos = p[0].pos * b.x + p[1].pos * b.y + p[2].pos * b.z;
                o.col = tex2Dlod(_DispTex, float4(p[0].uv, 0, 0));
                return o;
            }
            float4 frag(d2f i) : SV_Target { return i.col; }
        "#;
        for opengl in [false, true] {
            let vs = compile(tess_src, shaderc::ShaderKind::Vertex, "vert", opengl);
            let hs = compile(tess_src, shaderc::ShaderKind::TessControl, "hull", opengl);
            let ds = compile(
                tess_src,
                shaderc::ShaderKind::TessEvaluation,
                "domain",
                opengl,
            );
            let fs = compile(tess_src, shaderc::ShaderKind::Fragment, "frag", opengl);
            let compiled = fit_stages(
                (&vs, "vert"),
                Some((&hs, "hull", tess_src)),
                Some((&ds, "domain")),
                None,
                (&fs, "frag"),
                &HashMap::new(),
                &[],
                None,
                opengl,
            )
            .unwrap();
            assert_eq!(compiled.textures, vec!["_DispTex".to_string()]);
            let ns = compiled.native_stages.unwrap();
            assert_eq!(ns.patch_control_points, 3);
            let emitted_ds =
                ParsedStage::parse(StageKind::Domain, "domain".into(), ns.domain.unwrap().words)
                    .unwrap();
            assert!(emitted_ds.exec_modes.contains(&EXEC_MODE_TRIANGLES));
            assert!(
                emitted_ds
                    .exec_modes
                    .contains(&EXEC_MODE_SPACING_FRACTIONAL_ODD)
            );
            let expected_winding = if opengl {
                EXEC_MODE_VERTEX_ORDER_CW
            } else {
                EXEC_MODE_VERTEX_ORDER_CCW
            };
            let unexpected_winding = if opengl {
                EXEC_MODE_VERTEX_ORDER_CCW
            } else {
                EXEC_MODE_VERTEX_ORDER_CW
            };
            assert!(emitted_ds.exec_modes.contains(&expected_winding));
            assert!(!emitted_ds.exec_modes.contains(&EXEC_MODE_SPACING_EQUAL));
            assert!(!emitted_ds.exec_modes.contains(&unexpected_winding));
            assert!(
                !emitted_ds
                    .patches
                    .iter()
                    .any(|id| emitted_ds.builtins.get(id) == Some(&BUILTIN_TESS_COORD))
            );
            let emitted_hs =
                ParsedStage::parse(StageKind::Hull, "hull".into(), ns.hull.unwrap().words).unwrap();
            assert!(emitted_hs.exec_modes.contains(&EXEC_MODE_OUTPUT_VERTICES));
            assert!(
                !emitted_hs
                    .exec_modes
                    .iter()
                    .any(|&m| is_tess_eval_exec_mode(m))
            );
        }
    }

    #[test]
    fn merges_shared_stage_uniforms_inline_and_comparison_samplers_uavs_and_geom_input() {
        let compiler = shaderc::Compiler::new().unwrap();
        let compile =
            |src: &str, kind: shaderc::ShaderKind, entry: &str, opengl: bool| -> Vec<u32> {
                let mut o = shaderc::CompileOptions::new().unwrap();
                o.set_source_language(shaderc::SourceLanguage::HLSL);
                o.set_auto_bind_uniforms(true);
                o.set_auto_map_locations(true);
                o.set_hlsl_functionality1(true);
                o.set_hlsl_io_mapping(true);
                o.set_optimization_level(shaderc::OptimizationLevel::Zero);
                if opengl {
                    o.set_target_env(
                        shaderc::TargetEnv::OpenGL,
                        shaderc::EnvVersion::OpenGL4_5 as u32,
                    );
                    o.set_auto_combined_image_sampler(true);
                } else {
                    o.set_target_env(
                        shaderc::TargetEnv::Vulkan,
                        shaderc::EnvVersion::Vulkan1_1 as u32,
                    );
                }
                compiler
                    .compile_into_spirv(src, kind, "r.hlsl", entry, Some(&o))
                    .unwrap()
                    .as_binary()
                    .to_vec()
            };

        // 1) Differing $Globals per stage sharing `_Color`, plus inline sampler, comparison
        // sampler without "compare" in its name, write-only & read-write RWTexture2D, and
        // unnumbered RWStructuredBuffer.
        let src = r#"
            float4 _VsOnly;
            float4 _Color;
            float4 _FsOnly;
            Texture2D _Albedo;
            SamplerState sampler_linear_clamp;
            Texture2D _ShadowMap;
            SamplerComparisonState sampler_ShadowMap;
            RWStructuredBuffer<float4> _OutBuf;
            RWTexture2D<float4> _OutWoTex;
            RWTexture2D<float4> _OutRwTex;
            struct v2g { float4 pos : POSITION; float2 uv : TEXCOORD0; };
            struct g2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; float4 col : COLOR0; };
            v2g vert(float4 p : POSITION, float2 uv : TEXCOORD0) {
                v2g o;
                o.pos = p + _VsOnly + _Color;
                o.uv = uv;
                return o;
            }
            [maxvertexcount(3)]
            void geom(line v2g input[2], inout TriangleStream<g2f> stream) {
                for (int i = 0; i < 3; i++) {
                    g2f o;
                    o.pos = input[i % 2].pos;
                    o.uv = input[i % 2].uv;
                    o.col = _Color;
                    stream.Append(o);
                }
            }
            float4 frag(g2f i) : SV_Target {
                float4 a = _Albedo.Sample(sampler_linear_clamp, i.uv);
                float sh = _ShadowMap.SampleCmpLevelZero(sampler_ShadowMap, i.uv, 0.5);
                _OutBuf[0] = i.col + _FsOnly;
                _OutWoTex[int2(0, 0)] = a;
                float4 prev = _OutRwTex[int2(0, 0)];
                _OutRwTex[int2(0, 0)] = prev + _Color;
                return (a * sh + _Color + _FsOnly);
            }
        "#;
        let vs = compile(src, shaderc::ShaderKind::Vertex, "vert", false);
        let gs = compile(src, shaderc::ShaderKind::Geometry, "geom", false);
        let fs = compile(src, shaderc::ShaderKind::Fragment, "frag", false);
        let compiled = fit_stages(
            (&vs, "vert"),
            None,
            None,
            Some((&gs, "geom")),
            (&fs, "frag"),
            &HashMap::new(),
            &[],
            None,
            false,
        )
        .unwrap();

        // Shared `_Color` appears exactly once in `uniforms` and at the same UBO offset in VS, GS, FS.
        let color_uniforms: Vec<_> = compiled
            .uniforms
            .iter()
            .filter(|u| u.name == "_Color")
            .collect();
        assert_eq!(
            color_uniforms.len(),
            1,
            "shared uniform must be deduplicated"
        );
        let expected_color_offset = color_uniforms[0].offset;
        let ns = compiled.native_stages.as_ref().unwrap();
        assert_eq!(ns.geometry_input, Some(GeometryInput::Lines));
        for (kind, spv) in [
            (StageKind::Vertex, &ns.vertex.words),
            (StageKind::Geometry, &ns.geometry.as_ref().unwrap().words),
            (StageKind::Fragment, &ns.fragment.words),
        ] {
            let parsed = ParsedStage::parse(kind, "ep".into(), spv.clone()).unwrap();
            let member = parsed
                .member_names
                .iter()
                .find(|&(_, name)| name == "_Color")
                .map(|(&key, _)| key)
                .expect("_Color member in stage UBO");
            assert_eq!(
                parsed.member_offsets.get(&member).copied(),
                Some(expected_color_offset),
                "stage {kind:?} must read `_Color` at the shared merged offset"
            );
        }

        // Inline sampler `sampler_linear_clamp` resolves its inline state.
        let inline_idx = compiled
            .textures
            .iter()
            .position(|t| t == "_linear_clamp")
            .expect("inline sampler slot");
        let inline_slot = compiled.texture_slots[inline_idx];
        assert!(inline_slot.sampler);
        assert_eq!(
            inline_slot.inline,
            Some(InlineSampler {
                filter: 1,
                wrap: [1, 1, 1],
                aniso: 1,
            })
        );

        // `SamplerComparisonState sampler_ShadowMap` merges into ONE comparison slot with `_ShadowMap`.
        let shadow_indices: Vec<_> = compiled
            .textures
            .iter()
            .enumerate()
            .filter(|&(_, t)| t == "_ShadowMap")
            .map(|(i, _)| i)
            .collect();
        assert_eq!(
            shadow_indices.len(),
            1,
            "comparison image+sampler must share one slot"
        );
        let shadow_slot = compiled.texture_slots[shadow_indices[0]];
        assert!(shadow_slot.comparison);
        assert!(shadow_slot.sampler);
        assert_eq!(shadow_slot.sample, SampleKind::Depth);

        // UAVs: unnumbered buffer + two RWTextures auto-assign non-colliding registers >= 1,
        // PascalCase storage format names, and accurate write_only detection.
        assert_eq!(compiled.buffers.len(), 1);
        assert_eq!(compiled.buffers[0].register, Some(1));
        assert_eq!(compiled.storage_textures.len(), 2);
        let wo = compiled
            .storage_textures
            .iter()
            .find(|s| s.name == "_OutWoTex")
            .unwrap();
        let rw = compiled
            .storage_textures
            .iter()
            .find(|s| s.name == "_OutRwTex")
            .unwrap();
        assert!(wo.write_only, "write-only RWTexture must be detected");
        assert!(!rw.write_only, "read-write RWTexture must be detected");
        assert_eq!(wo.format, "Rgba32Float");
        assert_eq!(rw.format, "Rgba32Float");
        assert_ne!(wo.register, rw.register);
        assert!(wo.register >= 2 && rw.register >= 2);

        // Bracket anchor in `parse_hull_tess_modes`: non-attribute identifiers do not falsely match.
        let (d, sp, w) = parse_hull_tess_modes(
            "float my_domain(string s) { return my_domain(\"quad\"); }\n\
             [ domain(\"tri\") ] [outputtopology(\"triangle_ccw\")]",
        );
        assert_eq!(d, Some(EXEC_MODE_TRIANGLES));
        assert_eq!(sp, None);
        assert_eq!(w, Some(EXEC_MODE_VERTEX_ORDER_CCW));

        // Storage format names match PascalCase wgpu StorageFormat names.
        assert_eq!(storage_format_name(1), "Rgba32Float");
        assert_eq!(storage_format_name(2), "Rgba16Float");
        assert_eq!(storage_format_name(3), "R32Float");
        assert_eq!(storage_format_name(4), "Rgba8Unorm");
        assert_eq!(storage_format_name(8), "Rg11b10Ufloat");
        assert_eq!(storage_format_name(11), "Rgb10a2Unorm");
        assert_eq!(storage_format_name(33), "R32Uint");
    }

    #[test]
    fn named_cbuffer_compare_texture_and_inline_sampler_rules() {
        let compiler = shaderc::Compiler::new().unwrap();
        let compile = |src: &str, kind: shaderc::ShaderKind, entry: &str| -> Vec<u32> {
            let mut o = shaderc::CompileOptions::new().unwrap();
            o.set_source_language(shaderc::SourceLanguage::HLSL);
            o.set_auto_bind_uniforms(true);
            o.set_auto_map_locations(true);
            o.set_hlsl_functionality1(true);
            o.set_hlsl_io_mapping(true);
            o.set_optimization_level(shaderc::OptimizationLevel::Zero);
            o.set_target_env(
                shaderc::TargetEnv::Vulkan,
                shaderc::EnvVersion::Vulkan1_1 as u32,
            );
            compiler
                .compile_into_spirv(src, kind, "test.hlsl", entry, Some(&o))
                .unwrap()
                .as_binary()
                .to_vec()
        };

        let source = r#"
cbuffer MyBuf {
    float _A;
    float _B;
};
float4 _LooseColor;
Texture2D _CompareTex;
SamplerState sampler_CompareTex;

struct v2g { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
struct g2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };

v2g vert(float4 v : POSITION, float2 uv : TEXCOORD0) {
    v2g o;
    o.pos = v + float4(_A, _B, 0, 0) + _LooseColor * 0.01;
    o.uv = uv;
    return o;
}

[maxvertexcount(3)]
void geom(triangle v2g inp[3], inout TriangleStream<g2f> stream) {
    for (int i = 0; i < 3; i++) {
        g2f o;
        o.pos = inp[i].pos + float4(_B, _A, 0, 0);
        o.uv = inp[i].uv;
        stream.Append(o);
    }
}

float4 frag(g2f i) : SV_Target {
    return _CompareTex.Sample(sampler_CompareTex, i.uv) * _LooseColor + float4(_A, _B, 0, 0);
}
"#;
        let strict_rule = unbound_graphics::NamedSamplers {
            per_stage: false,
            refuses_misspelt_inline: true,
        };
        let vs = compile(source, shaderc::ShaderKind::Vertex, "vert");
        let gs = compile(source, shaderc::ShaderKind::Geometry, "geom");
        let fs = compile(source, shaderc::ShaderKind::Fragment, "frag");
        let compiled = fit_stages(
            (&vs, "vert"),
            None,
            None,
            Some((&gs, "geom")),
            (&fs, "frag"),
            &HashMap::new(),
            &[],
            Some(strict_rule),
            false,
        )
        .expect("named cbuffer + _CompareTex compile");

        // 1) Named cbuffer `MyBuf` stays distinct from `$Global` and keeps packed offsets [0, 4].
        let my_buf = compiled
            .blocks
            .iter()
            .find(|b| b.name == "MyBuf")
            .expect("MyBuf preserved in compiled.blocks");
        assert!(
            compiled.blocks.iter().any(|b| b.name == "$Global"),
            "loose globals stay in $Global: {:?}",
            compiled.blocks
        );
        let u_a = compiled
            .uniforms
            .iter()
            .find(|u| u.name == "_A")
            .expect("_A uniform");
        let u_b = compiled
            .uniforms
            .iter()
            .find(|u| u.name == "_B")
            .expect("_B uniform");
        assert_eq!(u_a.offset - my_buf.offset, 0);
        assert_eq!(u_b.offset - my_buf.offset, 4);

        // 2) Ordinary `_CompareTex` + `sampler_CompareTex` merge into one non-comparison slot.
        let cmp_indices: Vec<_> = compiled
            .textures
            .iter()
            .enumerate()
            .filter(|&(_, t)| t == "_CompareTex")
            .map(|(i, _)| i)
            .collect();
        assert_eq!(
            cmp_indices.len(),
            1,
            "_CompareTex and sampler_CompareTex must merge into one slot: {:?}",
            compiled.textures
        );
        let cmp_slot = compiled.texture_slots[cmp_indices[0]];
        assert!(!cmp_slot.comparison);
        assert!(cmp_slot.sampler);
        assert_eq!(cmp_slot.sample, SampleKind::Float);
        assert_eq!(cmp_slot.inline, None);

        // 3) Misspelt inline samplers: strict Vulkan rejects `sampler_PointLinearClamp`,
        // while lenient mode accepts `my_point_clamp_aniso3_sampler`.
        let make_inline_source = |sampler_name: &str| {
            format!(
                r#"
Texture2D _Tex;
SamplerState {sampler_name};
struct v2g {{ float4 pos : SV_POSITION; float2 uv : TEXCOORD0; }};
v2g vert(float4 v : POSITION, float2 uv : TEXCOORD0) {{
    v2g o; o.pos = v; o.uv = uv; return o;
}}
[maxvertexcount(3)]
void geom(triangle v2g inp[3], inout TriangleStream<v2g> stream) {{
    for (int i = 0; i < 3; i++) stream.Append(inp[i]);
}}
float4 frag(v2g i) : SV_Target {{
    return _Tex.Sample({sampler_name}, i.uv);
}}
"#
            )
        };

        let strict_src = make_inline_source("sampler_PointLinearClamp");
        let s_vs = compile(&strict_src, shaderc::ShaderKind::Vertex, "vert");
        let s_gs = compile(&strict_src, shaderc::ShaderKind::Geometry, "geom");
        let s_fs = compile(&strict_src, shaderc::ShaderKind::Fragment, "frag");
        let strict_err = fit_stages(
            (&s_vs, "vert"),
            None,
            None,
            Some((&s_gs, "geom")),
            (&s_fs, "frag"),
            &HashMap::new(),
            &[],
            Some(strict_rule),
            false,
        );
        assert!(
            strict_err.is_err(),
            "Vulkan strict named_samplers must reject misspelt inline sampler"
        );

        let lenient_src = make_inline_source("my_point_clamp_aniso3_sampler");
        let l_vs = compile(&lenient_src, shaderc::ShaderKind::Vertex, "vert");
        let l_gs = compile(&lenient_src, shaderc::ShaderKind::Geometry, "geom");
        let l_fs = compile(&lenient_src, shaderc::ShaderKind::Fragment, "frag");
        let lenient_rule = unbound_graphics::NamedSamplers {
            per_stage: false,
            refuses_misspelt_inline: false,
        };
        let lenient_compiled = fit_stages(
            (&l_vs, "vert"),
            None,
            None,
            Some((&l_gs, "geom")),
            (&l_fs, "frag"),
            &HashMap::new(),
            &[],
            Some(lenient_rule),
            false,
        )
        .expect("lenient named_samplers must accept my_point_clamp_aniso3_sampler");
        let idx = lenient_compiled
            .textures
            .iter()
            .position(|t| t == "my_point_clamp_aniso3_sampler")
            .expect("lenient inline sampler slot");
        assert_eq!(
            lenient_compiled.texture_slots[idx].inline,
            Some(InlineSampler {
                filter: 0,
                wrap: [1, 1, 1],
                aniso: 1,
            })
        );
    }

    #[test]
    fn specializes_storage_image_formats_and_widens_narrow_image_writes() {
        // Round-trip every SPIR-V ImageFormat 1..=39 through name <-> (spv_fmt, scalar).
        for fmt in 1..=39u32 {
            let name = storage_format_name(fmt);
            let (roundtrip, _) = spv_storage_format(name)
                .unwrap_or_else(|| panic!("missing inverse mapping for format {fmt} ({name})"));
            assert_eq!(roundtrip, fmt, "format {fmt} ({name}) round-trip mismatch");
        }

        let compiler = shaderc::Compiler::new().unwrap();
        let compile =
            |src: &str, kind: shaderc::ShaderKind, entry: &str, opengl: bool| -> Vec<u32> {
                let mut o = shaderc::CompileOptions::new().unwrap();
                o.set_source_language(shaderc::SourceLanguage::HLSL);
                o.set_auto_bind_uniforms(true);
                o.set_auto_map_locations(true);
                o.set_hlsl_functionality1(true);
                o.set_hlsl_io_mapping(true);
                o.set_optimization_level(shaderc::OptimizationLevel::Zero);
                if opengl {
                    o.set_target_env(
                        shaderc::TargetEnv::OpenGL,
                        shaderc::EnvVersion::OpenGL4_5 as u32,
                    );
                    o.set_auto_combined_image_sampler(true);
                } else {
                    o.set_target_env(
                        shaderc::TargetEnv::Vulkan,
                        shaderc::EnvVersion::Vulkan1_1 as u32,
                    );
                }
                compiler
                    .compile_into_spirv(src, kind, "vox.hlsl", entry, Some(&o))
                    .unwrap()
                    .as_binary()
                    .to_vec()
            };

        // 1) Single RWTexture3D<float> : register(u4) specialized to Rgba16Float (APV voxelizer
        // pattern): OpTypeImage must become Rgba16f (2) and scalar OpImageWrite must widen to
        // vec4 via OpCompositeConstruct (v.xxxx) on both OpenGL Core and Vulkan.
        let vox_src = r#"
RWTexture3D<float> _Output : register(u4);
struct v2g { float4 vertex : SV_POSITION; float3 pos01 : TEXCOORD0; };
v2g vert(float4 v : POSITION) {
    v2g o;
    o.vertex = v;
    o.pos01 = v.xyz * 0.5 + 0.5;
    return o;
}
[maxvertexcount(3)]
void geom(triangle v2g inp[3], inout TriangleStream<v2g> stream) {
    for (int i = 0; i < 3; i++) stream.Append(inp[i]);
}
float4 frag(v2g i) : SV_Target {
    _Output[uint3(i.pos01 * 4.0)] = 1.0;
    return float4(i.pos01, 1.0);
}
"#;
        let mut regs = HashMap::new();
        regs.insert("_Output".to_string(), 4);
        for opengl in [false, true] {
            let vs = compile(vox_src, shaderc::ShaderKind::Vertex, "vert", opengl);
            let gs = compile(vox_src, shaderc::ShaderKind::Geometry, "geom", opengl);
            let fs = compile(vox_src, shaderc::ShaderKind::Fragment, "frag", opengl);
            let compiled = fit_stages(
                (&vs, "vert"),
                None,
                None,
                Some((&gs, "geom")),
                (&fs, "frag"),
                &regs,
                &[(4, "Rgba16Float".to_string())],
                None,
                opengl,
            )
            .unwrap();
            assert_eq!(compiled.storage_textures.len(), 1);
            assert_eq!(compiled.storage_textures[0].format, "Rgba16Float");
            let fs_words = &compiled.native_stages.as_ref().unwrap().fragment.words;
            let parsed =
                ParsedStage::parse(StageKind::Fragment, "frag".into(), fs_words.clone()).unwrap();
            let img_fmt = parsed
                .types
                .values()
                .find_map(|t| match *t {
                    SpvType::Image {
                        sampled: 2, format, ..
                    } => Some(format),
                    _ => None,
                })
                .expect("storage OpTypeImage");
            assert_eq!(
                img_fmt, 2,
                "opengl={opengl}: OpTypeImage format must be specialized to Rgba16f (2)"
            );
            // Verify OpImageWrite writes a 4-component float vector built by OpCompositeConstruct.
            let list = crate::fit::instructions(fs_words).unwrap();
            let mut val_type: HashMap<u32, u32> = HashMap::new();
            let mut construct_ids: HashSet<u32> = HashSet::new();
            let mut write_texel = None;
            for &(at, count) in &list {
                let inst = &fs_words[at..at + count];
                let op = inst[0] & 0xffff;
                if op == OP_COMPOSITE_CONSTRUCT && count == 7 {
                    construct_ids.insert(inst[2]);
                    val_type.insert(inst[2], inst[1]);
                } else if op == OP_IMAGE_WRITE && count >= 4 {
                    write_texel = Some(inst[3]);
                } else if !matches!(op, 0..=40 | 54 | 56 | 59 | 62..=64 | 71..=76 | 99)
                    && count >= 3
                {
                    val_type.insert(inst[2], inst[1]);
                }
            }
            let texel = write_texel.expect("OpImageWrite");
            assert!(
                construct_ids.contains(&texel),
                "opengl={opengl}: scalar OpImageWrite texel must be widened via OpCompositeConstruct"
            );
            let texel_ty = val_type[&texel];
            assert!(
                matches!(
                    parsed.types.get(&texel_ty),
                    Some(SpvType::Vector { count: 4, .. })
                ),
                "opengl={opengl}: widened OpImageWrite texel must be vec4"
            );
        }

        // 2) Two RWTexture2D<float> globals sharing one OpTypeImage specialized to distinct
        // formats (Rgba16Float + extended R16Float), plus RWTexture2D<float2> (.xyxx),
        // RWTexture2D<float3> (.xyzx), RWTexture2D<uint> (.xxxx into Rgba32Uint), and a
        // RWTexture2D<float4> control (no redundant shuffle/construct).
        let multi_src = r#"
RWTexture2D<float> _OutA : register(u1);
RWTexture2D<float> _OutB : register(u2);
RWTexture2D<float2> _Out2 : register(u3);
RWTexture2D<float3> _Out3 : register(u4);
RWTexture2D<uint> _OutU : register(u5);
RWTexture2D<float4> _Out4 : register(u6);
float4 _Val;
uint _UVal;
struct v2g { float4 vertex : SV_POSITION; };
v2g vert(float4 v : POSITION) { v2g o; o.vertex = v; return o; }
[maxvertexcount(3)]
void geom(triangle v2g inp[3], inout TriangleStream<v2g> stream) {
    for (int i = 0; i < 3; i++) stream.Append(inp[i]);
}
float4 frag(v2g i) : SV_Target {
    _OutA[uint2(0, 0)] = _Val.x;
    _OutB[uint2(0, 0)] = _Val.y;
    _Out2[uint2(0, 0)] = _Val.xy;
    _Out3[uint2(0, 0)] = _Val.xyz;
    _OutU[uint2(0, 0)] = _UVal;
    _Out4[uint2(0, 0)] = _Val;
    return _Val;
}
"#;
        let mut multi_regs = HashMap::new();
        for (name, reg) in [
            ("_OutA", 1),
            ("_OutB", 2),
            ("_Out2", 3),
            ("_Out3", 4),
            ("_OutU", 5),
            ("_Out4", 6),
        ] {
            multi_regs.insert(name.to_string(), reg);
        }
        let vs = compile(multi_src, shaderc::ShaderKind::Vertex, "vert", false);
        let gs = compile(multi_src, shaderc::ShaderKind::Geometry, "geom", false);
        let fs = compile(multi_src, shaderc::ShaderKind::Fragment, "frag", false);
        let compiled = fit_stages(
            (&vs, "vert"),
            None,
            None,
            Some((&gs, "geom")),
            (&fs, "frag"),
            &multi_regs,
            &[
                (1, "Rgba16Float".to_string()),
                (2, "R16Float".to_string()),
                (3, "Rgba16Float".to_string()),
                (4, "Rgba16Float".to_string()),
                (5, "Rgba32Uint".to_string()),
                (6, "Rgba16Float".to_string()),
            ],
            None,
            false,
        )
        .unwrap();
        let fs_words = &compiled.native_stages.as_ref().unwrap().fragment.words;
        let parsed =
            ParsedStage::parse(StageKind::Fragment, "frag".into(), fs_words.clone()).unwrap();
        let var_fmt = |name: &str| -> u32 {
            let &(var_id, ptr_ty, _) = parsed
                .variables
                .iter()
                .find(|&&(id, _, _)| parsed.names.get(&id).map(String::as_str) == Some(name))
                .unwrap_or_else(|| panic!("missing variable {name}"));
            let _ = var_id;
            let img_ty = parsed.pointee(ptr_ty).unwrap();
            match parsed.types.get(&img_ty) {
                Some(&SpvType::Image { format, .. }) => format,
                other => panic!("unexpected image type for {name}: {other:?}"),
            }
        };
        assert_eq!(var_fmt("_OutA"), 2, "_OutA must specialize to Rgba16f (2)");
        assert_eq!(var_fmt("_OutB"), 9, "_OutB must clone to R16f (9)");
        assert_eq!(var_fmt("_Out2"), 2, "_Out2 must specialize to Rgba16f (2)");
        assert_eq!(var_fmt("_Out3"), 2, "_Out3 must specialize to Rgba16f (2)");
        assert_eq!(
            var_fmt("_OutU"),
            30,
            "_OutU must specialize to Rgba32ui (30)"
        );
        assert_eq!(var_fmt("_Out4"), 2, "_Out4 must specialize to Rgba16f (2)");

        // R16Float (9) requires OpCapability StorageImageExtendedFormats (42).
        let list = crate::fit::instructions(fs_words).unwrap();
        let has_ext_cap = list.iter().any(|&(at, count)| {
            let inst = &fs_words[at..at + count];
            (inst[0] & 0xffff) == OP_CAPABILITY
                && count >= 2
                && inst[1] == CAP_STORAGE_IMAGE_EXTENDED_FORMATS
        });
        assert!(
            has_ext_cap,
            "specializing to R16Float must emit OpCapability StorageImageExtendedFormats"
        );
        // Verify exact shuffle masks: .xyxx (0,1,0,0) for float2 and .xyzx (0,1,2,0) for float3.
        let shuffles: Vec<[u32; 4]> = list
            .iter()
            .filter_map(|&(at, count)| {
                let inst = &fs_words[at..at + count];
                ((inst[0] & 0xffff) == OP_VECTOR_SHUFFLE && count == 9)
                    .then(|| [inst[5], inst[6], inst[7], inst[8]])
            })
            .collect();
        assert!(
            shuffles.contains(&[0, 1, 0, 0]),
            "expected .xyxx shuffle for float2 store, got {shuffles:?}"
        );
        assert!(
            shuffles.contains(&[0, 1, 2, 0]),
            "expected .xyzx shuffle for float3 store, got {shuffles:?}"
        );
        // 3) OpExtInst results (saturate/abs -> GLSL.std.450 FClamp/FAbs) written directly to
        // narrow RWTexture2D<float> / RWTexture2D<float2> must also widen to vec4.
        let ext_src = r#"
RWTexture2D<float> _OutExt1 : register(u1);
RWTexture2D<float2> _OutExt2 : register(u2);
float4 _Val;
struct v2g { float4 vertex : SV_POSITION; };
v2g vert(float4 v : POSITION) { v2g o; o.vertex = v; return o; }
[maxvertexcount(3)]
void geom(triangle v2g inp[3], inout TriangleStream<v2g> stream) {
    for (int i = 0; i < 3; i++) stream.Append(inp[i]);
}
float4 frag(v2g i) : SV_Target {
    _OutExt1[uint2(0, 0)] = saturate(_Val.x);
    _OutExt2[uint2(0, 0)] = abs(_Val.xy);
    return _Val;
}
"#;
        let mut ext_regs = HashMap::new();
        ext_regs.insert("_OutExt1".to_string(), 1);
        ext_regs.insert("_OutExt2".to_string(), 2);
        let vs_e = compile(ext_src, shaderc::ShaderKind::Vertex, "vert", false);
        let gs_e = compile(ext_src, shaderc::ShaderKind::Geometry, "geom", false);
        let fs_e = compile(ext_src, shaderc::ShaderKind::Fragment, "frag", false);
        let ext_compiled = fit_stages(
            (&vs_e, "vert"),
            None,
            None,
            Some((&gs_e, "geom")),
            (&fs_e, "frag"),
            &ext_regs,
            &[
                (1, "Rgba16Float".to_string()),
                (2, "Rgba16Float".to_string()),
            ],
            None,
            false,
        )
        .unwrap();
        let ext_words = &ext_compiled.native_stages.as_ref().unwrap().fragment.words;
        let ext_list = crate::fit::instructions(ext_words).unwrap();
        let mut ext_inst_ids: HashSet<u32> = HashSet::new();
        let mut ext_construct_from_ext = false;
        let mut ext_shuffle_from_ext = false;
        let mut ext_write_texels: Vec<u32> = Vec::new();
        let mut construct_res: HashSet<u32> = HashSet::new();
        let mut shuffle_res: HashSet<u32> = HashSet::new();
        for &(at, count) in &ext_list {
            let inst = &ext_words[at..at + count];
            let op = inst[0] & 0xffff;
            if op == OP_EXT_INST && count >= 5 {
                ext_inst_ids.insert(inst[2]);
            } else if op == OP_COMPOSITE_CONSTRUCT && count == 7 {
                construct_res.insert(inst[2]);
                if ext_inst_ids.contains(&inst[3]) {
                    ext_construct_from_ext = true;
                }
            } else if op == OP_VECTOR_SHUFFLE
                && count == 9
                && [inst[5], inst[6], inst[7], inst[8]] == [0, 1, 0, 0]
            {
                shuffle_res.insert(inst[2]);
                if ext_inst_ids.contains(&inst[3]) {
                    ext_shuffle_from_ext = true;
                }
            } else if op == OP_IMAGE_WRITE && count >= 4 {
                ext_write_texels.push(inst[3]);
            }
        }
        assert!(
            !ext_inst_ids.is_empty(),
            "test control: saturate/abs must emit OpExtInst in SPIR-V"
        );
        assert!(
            ext_construct_from_ext,
            "scalar OpExtInst result must widen via OpCompositeConstruct"
        );
        assert!(
            ext_shuffle_from_ext,
            "float2 OpExtInst result must widen via OpVectorShuffle [0, 1, 0, 0]"
        );
        assert_eq!(ext_write_texels.len(), 2);
        assert!(
            ext_write_texels
                .iter()
                .all(|t| construct_res.contains(t) || shuffle_res.contains(t)),
            "both OpImageWrite texels from OpExtInst must be widened: {ext_write_texels:?}"
        );

        // 4) Passing an RWTexture to a helper function fails loudly (matching `compute.rs`), and
        // indirect use of a cloned storage image variable fails loudly rather than emitting
        // type-mismatched SPIR-V. (shaderc's HLSL legalizer inlines simple HLSL helpers, so test
        // both guards directly on SPIR-V emitted with an uninlined OpFunctionParameter /
        // OpCopyObject.)
        {
            let mut fn_stage =
                ParsedStage::parse(StageKind::Fragment, "frag".into(), fs_e.clone()).unwrap();
            let &(var_id, ptr_ty, _) = fn_stage
                .variables
                .iter()
                .find(|&&(id, _, _)| {
                    fn_stage.names.get(&id).map(String::as_str) == Some("_OutExt1")
                })
                .unwrap();
            let _ = var_id;
            let void_ty = fn_stage
                .types
                .iter()
                .find_map(|(&id, ty)| matches!(ty, SpvType::Void).then_some(id))
                .unwrap();
            let b = fn_stage.words[3];
            let helper_fn_ty = b;
            let helper_fn_id = b + 1;
            let helper_param_id = b + 2;
            let helper_label = b + 3;
            fn_stage.words[3] = b + 4;
            // Insert OpTypeFunction before the first OpFunction, and append a helper function with
            // OpFunctionParameter taking a pointer to the storage OpTypeImage.
            let first_fn_at = crate::fit::instructions(&fn_stage.words)
                .unwrap()
                .into_iter()
                .find(|&(at, _)| (fn_stage.words[at] & 0xffff) == OP_FUNCTION)
                .unwrap()
                .0;
            let mut patched = Vec::with_capacity(fn_stage.words.len() + 20);
            patched.extend_from_slice(&fn_stage.words[..first_fn_at]);
            patched.extend_from_slice(&[(4 << 16) | 33, helper_fn_ty, void_ty, ptr_ty]); // OpTypeFunction
            patched.extend_from_slice(&fn_stage.words[first_fn_at..]);
            patched.extend_from_slice(&[
                (5 << 16) | OP_FUNCTION,
                void_ty,
                helper_fn_id,
                0,
                helper_fn_ty,
                (3 << 16) | OP_FUNCTION_PARAMETER,
                ptr_ty,
                helper_param_id,
                (2 << 16) | OP_LABEL,
                helper_label,
                (1 << 16) | OP_RETURN,
                (1 << 16) | OP_FUNCTION_END,
            ]);
            let parsed_fn =
                ParsedStage::parse(StageKind::Fragment, "frag".into(), patched).unwrap();
            let fn_err = parsed_fn
                .emit(false)
                .expect_err("OpFunctionParameter with storage image type must fail loudly");
            assert!(
                format!("{fn_err:#}").contains("RW textures passed to functions are not supported"),
                "unexpected error: {fn_err:#}"
            );

            // Indirect use (OpCopyObject) of a storage image variable whose shared OpTypeImage
            // must be cloned to a distinct format fails loudly.
            let mut ind_stage =
                ParsedStage::parse(StageKind::Fragment, "frag".into(), fs.clone()).unwrap();
            let &(out_a_id, out_a_ptr_ty, _) = ind_stage
                .variables
                .iter()
                .find(|&&(id, _, _)| ind_stage.names.get(&id).map(String::as_str) == Some("_OutA"))
                .unwrap();
            let &(out_b_id, _, _) = ind_stage
                .variables
                .iter()
                .find(|&&(id, _, _)| ind_stage.names.get(&id).map(String::as_str) == Some("_OutB"))
                .unwrap();
            let copy_id = ind_stage.words[3];
            ind_stage.words[3] = copy_id + 1;
            let first_label_end = crate::fit::instructions(&ind_stage.words)
                .unwrap()
                .into_iter()
                .find(|&(at, _)| (ind_stage.words[at] & 0xffff) == OP_LABEL)
                .map(|(at, count)| at + count)
                .unwrap();
            let mut ind_words = Vec::with_capacity(ind_stage.words.len() + 4);
            ind_words.extend_from_slice(&ind_stage.words[..first_label_end]);
            ind_words.extend_from_slice(&[
                (4 << 16) | OP_COPY_OBJECT,
                out_a_ptr_ty,
                copy_id,
                out_a_id,
            ]);
            ind_words.extend_from_slice(&ind_stage.words[first_label_end..]);
            let mut parsed_ind =
                ParsedStage::parse(StageKind::Fragment, "frag".into(), ind_words).unwrap();
            parsed_ind.storage_image_formats.insert(out_a_id, 2); // Rgba16f
            parsed_ind.storage_image_formats.insert(out_b_id, 9); // R16f
            let ind_err = parsed_ind
                .emit(false)
                .expect_err("indirect use of cloned storage image variable must fail loudly");
            assert!(
                format!("{ind_err:#}").contains("cannot be specialized to a distinct format"),
                "unexpected error: {ind_err:#}"
            );
        }

        // 5) Controls: mismatched scalar kind (Uint format on RWTexture3D<float>) and unrecognized
        // format name both keep BOTH StorageTextureSlot.format ("R32Float") and OpTypeImage (3)
        // in sync rather than letting bind-group layout and SPIR-V diverge.
        for bad_fmt in ["Rgba32Uint", "BogusFormat"] {
            let vs_c = compile(vox_src, shaderc::ShaderKind::Vertex, "vert", false);
            let gs_c = compile(vox_src, shaderc::ShaderKind::Geometry, "geom", false);
            let fs_c = compile(vox_src, shaderc::ShaderKind::Fragment, "frag", false);
            let fallback = fit_stages(
                (&vs_c, "vert"),
                None,
                None,
                Some((&gs_c, "geom")),
                (&fs_c, "frag"),
                &regs,
                &[(4, bad_fmt.to_string())],
                None,
                false,
            )
            .unwrap();
            assert_eq!(
                fallback.storage_textures[0].format, "R32Float",
                "{bad_fmt}: StorageTextureSlot.format must fall back to R32Float"
            );
            let parsed_m = ParsedStage::parse(
                StageKind::Fragment,
                "frag".into(),
                fallback.native_stages.unwrap().fragment.words,
            )
            .unwrap();
            let kept_fmt = parsed_m
                .types
                .values()
                .find_map(|t| match *t {
                    SpvType::Image {
                        sampled: 2, format, ..
                    } => Some(format),
                    _ => None,
                })
                .unwrap();
            assert_eq!(
                kept_fmt, 3,
                "{bad_fmt}: OpTypeImage must stay R32f (3) to match StorageTextureSlot.format"
            );
        }
    }
}
