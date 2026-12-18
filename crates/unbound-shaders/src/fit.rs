//! A compiled program's SPIR-V fitted to the renderer's interface (see [`crate::Compiled`]):
//! vertex inputs moved to the renderer's locations by HLSL semantic, resources rebound by name,
//! the vertex color multiplied by the per-draw color, and the device's clip space turned into the
//! renderer's (wgpu's: y up, depth from 0 to w). OpenGL Core's is turned (naga negates y, so
//! targets are stored bottom-up; depth is remapped here from [-w, w] to [0, w]); Vulkan's is the
//! renderer's already (Unity's projection puts render textures' rows bottom-up itself).
use crate::spirv::{self, builtin, decoration, dim, op as spv_op, storage_class};
use crate::{
    BufferSlot, Compiled, InlineSampler, SampleKind, Scalar, StorageTextureSlot, TextureDim,
    TextureSlot, Uniform,
};
use anyhow::{Context, Result, anyhow, bail};
use naga::{
    AddressSpace, BinaryOperator, Binding, Expression, Handle, Literal, Module, ResourceBinding,
    Span, Statement, StructMember, Type, TypeInner, VectorSize,
};
use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};

const MAIN_TEXTURE: &str = "_MainTex";

/// What glslang's SPIR-V says that naga drops: HLSL semantics of the stage's inputs, by location.
pub(crate) struct Scanned {
    pub(crate) words: Vec<u32>,
    input_semantics: HashMap<u32, String>,
}

#[derive(Clone, Copy, PartialEq)]
pub(crate) enum Stage {
    Vertex,
    Fragment,
    Compute,
}

/// Where a fragment output with an HLSL semantic goes.
#[derive(Debug, Clone, Copy, PartialEq)]
enum FragmentOutput {
    /// The color target of an index (`SV_Target2`, `COLOR2`).
    Color(u32),
    /// The depth (`DEPTH`, which Unity's HLSLSupport.cginc spells `SV_Depth` as).
    Depth,
}

/// The output a fragment program's output semantic (in upper case) names, by the DX9 names as
/// by the `SV_` ones: glslang numbers the DX9 ones (`COLOR1`, `DEPTH`) as it meets them, after
/// the `SV_Target`s.
fn fragment_output(semantic: &str) -> Option<FragmentOutput> {
    if matches!(semantic, "DEPTH" | "DEPTH0") {
        return Some(FragmentOutput::Depth);
    }
    let index = semantic
        .strip_prefix("SV_TARGET")
        .or_else(|| semantic.strip_prefix("COLOR"))?;
    match index {
        "" => Some(FragmentOutput::Color(0)),
        _ => index.parse().ok().map(FragmentOutput::Color),
    }
}

/// Reads the semantics (SPV_GOOGLE_hlsl_functionality1) and strips them for naga. The DX9
/// position semantic (`POSITION` on a vertex output or fragment input, which Unity accepts for
/// `SV_POSITION`) becomes the position built-in, as glslang only does for `SV_POSITION`, and a
/// fragment program's outputs go where their semantics say ([`fragment_output`]).
pub(crate) fn scan(words: &[u32], stage: Stage) -> Result<Scanned> {
    // First the facts: semantics, locations, interface variables.
    let mut semantics: HashMap<u32, String> = HashMap::new();
    let mut locations: HashMap<u32, u32> = HashMap::new();
    let mut inputs: Vec<u32> = Vec::new();
    let mut outputs: Vec<u32> = Vec::new();
    for inst in spirv::iter_instructions(words)? {
        let inst = inst?;
        let w = inst.slice();
        match inst.op() {
            spv_op::DECORATE_STRING => {
                if let Some((id, sem)) = inst.as_hlsl_semantic() {
                    semantics.insert(id, sem);
                }
            }
            spv_op::DECORATE => {
                if let Some((id, decoration::LOCATION, lits)) = inst.as_decorate()
                    && !lits.is_empty()
                {
                    locations.insert(id, lits[0]);
                }
            }
            spv_op::VARIABLE if w.len() >= 4 && w[3] == storage_class::INPUT => inputs.push(w[2]),
            spv_op::VARIABLE if w.len() >= 4 && w[3] == storage_class::OUTPUT => outputs.push(w[2]),
            _ => {}
        }
    }
    let dx9_position = |id: &u32| {
        semantics
            .get(id)
            .is_some_and(|s| s == "POSITION" || s == "POSITION0")
    };
    let positions: Vec<u32> = match stage {
        Stage::Vertex => outputs
            .iter()
            .filter(|id| dx9_position(id))
            .copied()
            .collect(),
        Stage::Fragment => inputs
            .iter()
            .filter(|id| dx9_position(id))
            .copied()
            .collect(),
        Stage::Compute => Vec::new(),
    };
    // BuiltIn Position (0) on a vertex output, FragCoord (15) on a fragment input.
    let pos_builtin = if stage == Stage::Vertex {
        builtin::POSITION
    } else {
        builtin::FRAG_COORD
    };
    let fragment_outputs: HashMap<u32, FragmentOutput> = match stage {
        Stage::Fragment => outputs
            .iter()
            .filter_map(|id| Some((*id, fragment_output(semantics.get(id)?)?)))
            .collect(),
        _ => HashMap::new(),
    };
    let mut kept = spirv::ModuleBuilder::from_header(words, 0)?;
    for inst in spirv::iter_instructions(words)? {
        let inst = inst?;
        let w = inst.slice();
        match inst.op() {
            // OpExtension: the Google HLSL extensions naga does not know.
            spv_op::EXTENSION
                if inst
                    .as_extension()
                    .is_some_and(|ext| ext.starts_with("SPV_GOOGLE")) => {}
            // OpDecorateString / OpMemberDecorateString (UserSemantic, UserTypeGOOGLE).
            spv_op::DECORATE_STRING | spv_op::MEMBER_DECORATE_STRING => {}
            // OpDecorate Location of a DX9 position: OpDecorate BuiltIn instead.
            spv_op::DECORATE
                if w.len() >= 4 && w[2] == decoration::LOCATION && positions.contains(&w[1]) =>
            {
                kept.push_decorate(w[1], decoration::BUILTIN, &[pos_builtin]);
            }
            // OpDecorate Location of a fragment output: its semantic's target, or OpDecorate
            // BuiltIn FragDepth.
            spv_op::DECORATE
                if w.len() >= 4
                    && w[2] == decoration::LOCATION
                    && fragment_outputs.contains_key(&w[1]) =>
            {
                match fragment_outputs[&w[1]] {
                    FragmentOutput::Color(index) => {
                        kept.push_decorate(w[1], decoration::LOCATION, &[index]);
                    }
                    FragmentOutput::Depth => {
                        kept.push_decorate(w[1], decoration::BUILTIN, &[builtin::FRAG_DEPTH]);
                    }
                }
            }
            _ => kept.push_raw(w),
        }
    }
    let input_semantics = inputs
        .iter()
        .filter(|id| !positions.contains(id))
        .filter_map(|id| Some((*locations.get(id)?, semantics.get(id)?.clone())))
        .collect();
    Ok(Scanned {
        words: kept.finish(),
        input_semantics,
    })
}

/// SPIR-V without `RelaxedPrecision` decorations (glslang's for `min16float` and `half`): naga
/// does not know them and warns for each; everything runs at full precision anyway. Also without
/// `OpDecorateId`, which naga cannot read: glslang links a buffer to its counter block with one
/// (`HlslCounterBufferGOOGLE`), a reflection hint; the renderer finds the counter by its name.
pub(crate) fn strip_relaxed_precision(words: &[u32]) -> Vec<u32> {
    if words.len() < spirv::HEADER_WORDS {
        return words.to_vec();
    }
    let mut out = Vec::with_capacity(words.len());
    out.extend_from_slice(&words[..spirv::HEADER_WORDS]);
    let mut i = spirv::HEADER_WORDS;
    while i < words.len() {
        let count = spirv::word_count(words[i]).max(1);
        let end = (i + count).min(words.len());
        let inst = &words[i..end];
        let relaxed = match spirv::opcode(inst[0]) {
            spv_op::DECORATE => inst.len() == 3 && inst[2] == decoration::RELAXED_PRECISION,
            spv_op::MEMBER_DECORATE => inst.len() == 4 && inst[3] == decoration::RELAXED_PRECISION,
            spv_op::DECORATE_ID => true,
            _ => false,
        };
        if !relaxed {
            out.extend_from_slice(inst);
        }
        i = end;
    }
    out
}

/// Integer operations whose operands differ in signedness from the result (or, comparing, from
/// each other) get a bitcast first. SPIR-V allows them (glslang shifts a `uint` into an `int`
/// for byte address buffer loads); naga types the result as the operand and rejects the mix.
pub(crate) fn unify_int_signedness(words: &[u32]) -> Result<Vec<u32>> {
    // Integer types: id → (signed, components, scalar id).
    let mut ints: HashMap<u32, (bool, u32, u32)> = HashMap::new();
    for inst in spirv::iter_instructions(words)? {
        let inst = inst?;
        let w = inst.slice();
        match inst.op() {
            spv_op::TYPE_INT => {
                ints.insert(w[1], (w[3] == 1, 1, w[1]));
            }
            spv_op::TYPE_VECTOR => {
                if let Some(&(signed, _, scalar)) = ints.get(&w[2]) {
                    ints.insert(w[1], (signed, w[3], scalar));
                }
            }
            _ => {}
        }
    }
    // The integer type of every value: an instruction whose first operand is an integer type
    // has that result type (ids are unique, so no other operand can be one).
    let mut types: HashMap<u32, u32> = HashMap::new();
    for inst in spirv::iter_instructions(words)? {
        let inst = inst?;
        let code = inst.op();
        let w = inst.slice();
        let is_type_or_annotation = (19..=39).contains(&code) || matches!(code, 1..=8 | 71 | 72);
        if w.len() >= 3 && !is_type_or_annotation && ints.contains_key(&w[1]) {
            types.insert(w[2], w[1]);
        }
    }
    let arithmetic = [128, 130, 132, 134, 135, 137, 138, 139, 197, 198, 199];
    let comparison = 170..=179;
    let mut out = spirv::ModuleBuilder::from_header(words, 0)?;
    let mut changed = false;
    for inst in spirv::iter_instructions(words)? {
        let inst = inst?;
        let code = inst.op();
        let w = inst.slice();
        let shift = (194..=196).contains(&code);
        if w.len() == 5 && (arithmetic.contains(&code) || comparison.contains(&code) || shift) {
            let mut patched = [w[0], w[1], w[2], w[3], w[4]];
            // The type both operands must have: the result's, or (comparing) the first's.
            let want = if arithmetic.contains(&code) || shift {
                patched[1]
            } else {
                types.get(&patched[3]).copied().unwrap_or(0)
            };
            if let Some(&(signed, components, _)) = ints.get(&want) {
                // A shift's amount may be of either signedness; what it shifts is the result's.
                let operands: &[usize] = if shift { &[3] } else { &[3, 4] };
                for &k in operands {
                    let Some(&(s, c, _)) = types.get(&patched[k]).and_then(|t| ints.get(t)) else {
                        continue;
                    };
                    if s != signed && c == components {
                        let id = out.fresh_id();
                        out.push_op(spv_op::BITCAST, &[want, id, patched[k]]);
                        patched[k] = id;
                        changed = true;
                    }
                }
            }
            out.push_raw(&patched);
        } else {
            out.push_raw(w);
        }
    }
    if !changed {
        return Ok(words.to_vec());
    }
    Ok(out.finish())
}

/// Members of uniform blocks moved to the offsets WGSL's uniform layout requires: glslang packs a
/// cbuffer's `float _R[300]` right after a `float` (offset 68), and a `float3` there too, where WGSL
/// needs arrays, structs, matrices and 3- and 4-vectors 16-aligned (2-vectors 8-aligned) and an
/// array to take all its `count * stride` bytes. Every later member moves by as much; the
/// offsets the renderer fills come from this SPIR-V, so it writes them where the program reads.
pub(crate) fn align_uniform_members(words: &[u32]) -> Result<Vec<u32>> {
    let list = spirv::instructions(words)?;
    let op = |at: usize| spirv::opcode(words[at]);
    #[derive(Clone)]
    enum Ty {
        Scalar,
        Vector(u32),
        Matrix { column: u32, columns: u32 },
        Array { length: u32 },
        Struct(Vec<u32>),
    }
    let mut types: HashMap<u32, Ty> = HashMap::new();
    let mut constants: HashMap<u32, u32> = HashMap::new();
    let mut strides: HashMap<u32, u32> = HashMap::new();
    let mut blocks: BTreeSet<u32> = BTreeSet::new();
    let mut pointers: HashMap<u32, (u32, u32)> = HashMap::new();
    let mut uniform_structs: BTreeSet<u32> = BTreeSet::new();
    // (struct, member) → offset.
    let mut offsets: HashMap<(u32, u32), u32> = HashMap::new();
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        match op(at) {
            20..=22 => {
                types.insert(inst[1], Ty::Scalar);
            }
            23 => {
                types.insert(inst[1], Ty::Vector(inst[3]));
            }
            24 => {
                let column = match types.get(&inst[2]) {
                    Some(Ty::Vector(n)) => *n,
                    _ => 4,
                };
                types.insert(
                    inst[1],
                    Ty::Matrix {
                        column,
                        columns: inst[3],
                    },
                );
            }
            28 => {
                types.insert(inst[1], Ty::Array { length: 0 });
                // The length constant is read once all constants are known.
            }
            30 => {
                types.insert(inst[1], Ty::Struct(inst[2..].to_vec()));
            }
            43 if count == 4 => {
                constants.insert(inst[2], inst[3]);
            }
            32 => {
                pointers.insert(inst[1], (inst[2], inst[3]));
            }
            59 => {
                if let Some(&(class, pointee)) = pointers.get(&inst[1])
                    && inst[3] == 2
                    && class == 2
                {
                    uniform_structs.insert(pointee);
                }
            }
            71 if count >= 3 && inst[2] == 2 => {
                blocks.insert(inst[1]);
            }
            71 if count == 4 && inst[2] == 6 => {
                strides.insert(inst[1], inst[3]);
            }
            72 if count == 5 && inst[3] == 35 => {
                offsets.insert((inst[1], inst[2]), inst[4]);
            }
            _ => {}
        }
    }
    for &(at, count) in &list {
        if op(at) == 28 && count == 4 {
            let length = constants.get(&words[at + 3]).copied().unwrap_or(1);
            types.insert(words[at + 1], Ty::Array { length });
        }
    }
    // WGSL's uniform alignment and size of a type.
    fn layout(
        id: u32,
        types: &HashMap<u32, Ty>,
        strides: &HashMap<u32, u32>,
        offsets: &HashMap<(u32, u32), u32>,
    ) -> (u32, u32) {
        match types.get(&id) {
            Some(Ty::Vector(2)) => (8, 8),
            Some(Ty::Vector(n)) => (16, 4 * n),
            Some(Ty::Matrix { column, columns }) => {
                let a = if *column == 2 { 8 } else { 16 };
                (a, a * columns)
            }
            Some(Ty::Array { length }) => (16, length * strides.get(&id).copied().unwrap_or(16)),
            Some(Ty::Struct(members)) => {
                let end = members
                    .iter()
                    .enumerate()
                    .map(|(m, &t)| {
                        offsets.get(&(id, m as u32)).copied().unwrap_or(0)
                            + layout(t, types, strides, offsets).1
                    })
                    .max()
                    .unwrap_or(0);
                (16, end.div_ceil(16) * 16)
            }
            _ => (4, 4),
        }
    }
    let mut moved: HashMap<(u32, u32), u32> = HashMap::new();
    for &block in blocks.intersection(&uniform_structs) {
        let Some(Ty::Struct(members)) = types.get(&block) else {
            continue;
        };
        let mut order: Vec<(u32, u32)> = (0..members.len() as u32)
            .filter_map(|m| offsets.get(&(block, m)).map(|&o| (o, m)))
            .collect();
        order.sort();
        let (mut shift, mut end) = (0u32, 0u32);
        for (offset, m) in order {
            let (align, size) = layout(members[m as usize], &types, &strides, &offsets);
            let new = (offset + shift).max(end).div_ceil(align) * align;
            shift = new - offset;
            end = new + size;
            if new != offset {
                moved.insert((block, m), new);
            }
        }
    }
    if moved.is_empty() {
        return Ok(words.to_vec());
    }
    let mut out = words.to_vec();
    for &(at, count) in &list {
        if op(at) == 72
            && count == 5
            && out[at + 3] == 35
            && let Some(&new) = moved.get(&(out[at + 1], out[at + 2]))
        {
            out[at + 4] = new;
        }
    }
    Ok(out)
}

/// Arrays whose elements are smaller than their stride (`float _W[4]` in a cbuffer: 16 bytes per
/// float), which WGSL cannot write (its array stride is the element's size), get elements of a
/// struct padded to the stride, `{ float x; float pad...; }`; every access chain through such an
/// array steps into the struct's first member, so the program reads what it did.
pub(crate) fn pad_array_elements(words: &[u32]) -> Result<Vec<u32>> {
    let list = spirv::instructions(words)?;
    let op = |at: usize| spirv::opcode(words[at]);
    // Scalar and vector types (id → (byte size, component type, component count)).
    let mut sizes: HashMap<u32, (u32, u32, u32)> = HashMap::new();
    let mut strides: HashMap<u32, u32> = HashMap::new();
    let mut int_constants: HashMap<u32, u32> = HashMap::new();
    let mut int32: Option<u32> = None;
    let mut float32: Option<u32> = None;
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        match op(at) {
            21 if inst[2] == 32 => {
                sizes.insert(inst[1], (4, inst[1], 1));
                if inst[3] == 1 || int32.is_none() {
                    int32 = Some(inst[1]);
                }
            }
            22 if inst[2] == 32 => {
                sizes.insert(inst[1], (4, inst[1], 1));
                float32 = Some(inst[1]);
            }
            23 => {
                if let Some(&(size, _, _)) = sizes.get(&inst[2]) {
                    sizes.insert(inst[1], (size * inst[3], inst[2], inst[3]));
                }
            }
            43 if count == 4 => {
                int_constants.insert(inst[2], inst[3]);
            }
            71 if count == 4 && inst[2] == 6 => {
                strides.insert(inst[1], inst[3]);
            }
            _ => {}
        }
    }
    // The arrays to pad: (array id, element id, element size, stride).
    let mut padded: HashMap<u32, (u32, u32, u32)> = HashMap::new();
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        if op(at) == 28
            && let (Some(&stride), Some(&(size, _, _))) =
                (strides.get(&inst[1]), sizes.get(&inst[2]))
            && size < stride
            && stride % 4 == 0
            && stride <= 64
        {
            padded.insert(inst[1], (inst[2], size, stride));
        }
    }
    if padded.is_empty() {
        return Ok(words.to_vec());
    }
    let mut bound = words[3];
    let mut fresh = || {
        bound += 1;
        bound - 1
    };
    let int_type = match int32 {
        Some(t) => t,
        None => bail!("an array needs padding but the program has no 32-bit integer type"),
    };
    let zero = int_constants
        .iter()
        .find(|(_, v)| **v == 0)
        .map(|(id, _)| *id)
        .filter(|id| {
            // The constant must be of that integer type.
            list.iter().any(|&(at, count)| {
                op(at) == 43 && count == 4 && words[at + 2] == *id && words[at + 1] == int_type
            })
        });
    let (zero, zero_inst) = match zero {
        Some(z) => (z, None),
        None => {
            let z = fresh();
            (z, Some([(4 << 16) | 43, int_type, z, 0]))
        }
    };
    let pad_type = float32.unwrap_or(int_type);
    // Wrapper structs: the element, then 4-byte padding members up to the stride.
    let mut wrappers: HashMap<u32, (u32, Vec<u32>)> = HashMap::new();
    for (&array, &(element, size, stride)) in &padded {
        let wrapper = fresh();
        let mut inst = vec![0, wrapper, element];
        inst.extend(std::iter::repeat_n(
            pad_type,
            ((stride - size) / 4) as usize,
        ));
        inst[0] = ((inst.len() as u32) << 16) | 30;
        wrappers.insert(array, (wrapper, inst));
    }
    // Pointer and variable types, to follow access chains.
    let mut pointee: HashMap<u32, u32> = HashMap::new();
    let mut value_type: HashMap<u32, u32> = HashMap::new();
    let mut members: HashMap<u32, Vec<u32>> = HashMap::new();
    let mut elements: HashMap<u32, u32> = HashMap::new();
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        match op(at) {
            32 => {
                pointee.insert(inst[1], inst[3]);
            }
            59 | 65 | 66 => {
                value_type.insert(inst[2], inst[1]);
            }
            30 => {
                members.insert(inst[1], inst[2..].to_vec());
            }
            28 | 29 => {
                elements.insert(inst[1], inst[2]);
            }
            23 => {
                elements.insert(inst[1], inst[2]);
            }
            _ => {}
        }
    }
    let mut out = spirv::ModuleBuilder::from_header(words, 0)?;
    out.set_bound(bound);
    let mut decorated = false;
    let mut zero_emitted = zero_inst.is_none();
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        match op(at) {
            // Member offsets of the wrappers, with the other decorations.
            spv_op::DECORATE | spv_op::MEMBER_DECORATE if !decorated => {
                decorated = true;
                for (&array, &(wrapper, _)) in &wrappers {
                    let (_, size, stride) = padded[&array];
                    let pads = (stride - size) / 4;
                    for m in 0..=pads {
                        let offset = if m == 0 { 0 } else { size + 4 * (m - 1) };
                        out.push_member_decorate(wrapper, m, decoration::OFFSET, &[offset]);
                    }
                }
                out.push_raw(inst);
            }
            // The new zero constant right after its type.
            spv_op::TYPE_INT if inst[1] == int_type && !zero_emitted => {
                out.push_raw(inst);
                out.push_raw(&zero_inst.unwrap());
                zero_emitted = true;
            }
            spv_op::TYPE_ARRAY if wrappers.contains_key(&inst[1]) => {
                let (wrapper, wrapper_inst) = &wrappers[&inst[1]];
                out.push_raw(wrapper_inst);
                out.push_raw(&[inst[0], inst[1], *wrapper, inst[3]]);
            }
            spv_op::ACCESS_CHAIN | spv_op::IN_BOUNDS_ACCESS_CHAIN => {
                // Follow the chain from the base's type; after an index into a padded array,
                // step into the wrapper's element.
                let mut ty = value_type
                    .get(&inst[3])
                    .and_then(|p| pointee.get(p))
                    .copied();
                let mut chain = Vec::new();
                let mut changed = false;
                for &index in &inst[4..] {
                    chain.push(index);
                    let Some(t) = ty else { continue };
                    if padded.contains_key(&t) {
                        chain.push(zero);
                        changed = true;
                        ty = Some(padded[&t].0);
                    } else if let Some(m) = members.get(&t) {
                        ty = int_constants
                            .get(&index)
                            .and_then(|i| m.get(*i as usize))
                            .copied();
                    } else {
                        ty = elements.get(&t).copied();
                    }
                }
                if changed {
                    out.words_mut()
                        .push(spirv::encode_header(4 + chain.len(), op(at)));
                    out.push_raw(&inst[1..4]);
                    out.push_raw(&chain);
                } else {
                    out.push_raw(inst);
                }
            }
            _ => out.push_raw(inst),
        }
    }
    Ok(out.finish())
}

/// A fragment input with the `VFACE` semantic (a float: 1 on front faces, -1 on back ones), which
/// glslang leaves an ordinary input, becomes the front-facing built-in: the variable is a bool
/// `FrontFacing` and every load of it selects 1 or -1.
fn front_facing(words: &[u32]) -> Result<Vec<u32>> {
    let list = spirv::instructions(words)?;
    let op = |at: usize| spirv::opcode(words[at]);
    let mut vface = Vec::new();
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        if op(at) == spv_op::DECORATE_STRING
            && count >= 4
            && inst[2] == decoration::HLSL_SEMANTIC
            && spirv::decode_string(&inst[3..]).eq_ignore_ascii_case("VFACE")
        {
            vface.push(inst[1]);
        }
    }
    // Input variables only, with their pointer and float types.
    let mut pointer_of: HashMap<u32, u32> = HashMap::new();
    let mut pointee: HashMap<u32, u32> = HashMap::new();
    let mut bool_type = None;
    let mut bool_pointer = None;
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        match op(at) {
            20 => bool_type = Some(inst[1]),
            32 => {
                pointee.insert(inst[1], inst[3]);
                if inst[2] == 1 && Some(inst[3]) == bool_type {
                    bool_pointer = Some(inst[1]);
                }
            }
            59 if inst[3] == 1 => {
                pointer_of.insert(inst[2], inst[1]);
            }
            _ => {}
        }
    }
    vface.retain(|v| pointer_of.contains_key(v));
    if vface.is_empty() {
        return Ok(words.to_vec());
    }
    let mut bound = words[3];
    let mut fresh = || {
        bound += 1;
        bound - 1
    };
    let new_bool = bool_type.is_none();
    let bool_type = bool_type.unwrap_or_else(&mut fresh);
    let new_pointer = bool_pointer.is_none();
    let bool_pointer = bool_pointer.unwrap_or_else(&mut fresh);
    // Per float type: the 1 and -1 constants.
    let mut constants: HashMap<u32, (u32, u32)> = HashMap::new();
    for v in &vface {
        let float = pointee[&pointer_of[v]];
        constants.entry(float).or_insert_with(|| (fresh(), fresh()));
    }
    let mut out = words[..5].to_vec();
    let mut defined = false;
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        match op(at) {
            // The variable's Location becomes BuiltIn FrontFacing (17).
            spv_op::DECORATE
                if count >= 4 && inst[2] == decoration::LOCATION && vface.contains(&inst[1]) =>
            {
                out.extend_from_slice(&[
                    spirv::encode_header(4, spv_op::DECORATE),
                    inst[1],
                    decoration::BUILTIN,
                    builtin::FRONT_FACING,
                ]);
            }
            59 if vface.contains(&inst[2]) => {
                if !defined {
                    defined = true;
                    if new_bool {
                        out.extend_from_slice(&[(2 << 16) | 20, bool_type]);
                    }
                    if new_pointer {
                        out.extend_from_slice(&[(4 << 16) | 32, bool_pointer, 1, bool_type]);
                    }
                    for (float, (one, minus_one)) in &constants {
                        out.extend_from_slice(&[(4 << 16) | 43, *float, *one, 1.0f32.to_bits()]);
                        out.extend_from_slice(&[
                            (4 << 16) | 43,
                            *float,
                            *minus_one,
                            (-1.0f32).to_bits(),
                        ]);
                    }
                }
                out.extend_from_slice(&[inst[0], bool_pointer, inst[2], inst[3]]);
            }
            // A load: the bool, then 1 or -1.
            61 if vface.contains(&inst[3]) => {
                let float = inst[1];
                let (one, minus_one) = constants[&pointee[&pointer_of[&inst[3]]]];
                let flag = fresh();
                out.extend_from_slice(&[(4 << 16) | 61, bool_type, flag, inst[3]]);
                out.extend_from_slice(&[(6 << 16) | 169, float, inst[2], flag, one, minus_one]);
            }
            _ => out.extend_from_slice(inst),
        }
    }
    out[3] = bound;
    Ok(out)
}

/// A fragment program's position input as HLSL has it: its `w` is the clip-space w of the
/// fragment (Direct3D's `SV_Position.w`, which the Visual Effect Graph's soft particles take as
/// the fragment's eye depth), where SPIR-V's `FragCoord.w` (and so WGSL's position) is its
/// reciprocal. glslang leaves the reciprocal (its option for Direct3D's `w` is not reachable
/// through shaderc), so every load of the position built-in, and every load of its fourth
/// component through an access chain, divides one by `w` (tests/projects/vfx `draw-soft*`).
fn fragment_position_w(words: &[u32]) -> Result<Vec<u32>> {
    let list = spirv::instructions(words)?;
    let op = |at: usize| spirv::opcode(words[at]);
    let mut positions = Vec::new();
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        // OpDecorate <id> BuiltIn FragCoord.
        if op(at) == 71 && count >= 4 && inst[2] == 11 && inst[3] == 15 {
            positions.push(inst[1]);
        }
    }
    if positions.is_empty() {
        return Ok(words.to_vec());
    }
    let mut pointee: HashMap<u32, u32> = HashMap::new();
    let mut component_of: HashMap<u32, u32> = HashMap::new();
    let mut integers: HashMap<u32, u32> = HashMap::new();
    let mut int_types = Vec::new();
    let mut variable_type: HashMap<u32, u32> = HashMap::new();
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        match op(at) {
            21 => int_types.push(inst[1]),
            23 => {
                component_of.insert(inst[1], inst[2]);
            }
            32 => {
                pointee.insert(inst[1], inst[3]);
            }
            43 if count == 4 && int_types.contains(&inst[1]) => {
                integers.insert(inst[2], inst[3]);
            }
            59 => {
                variable_type.insert(inst[2], inst[1]);
            }
            _ => {}
        }
    }
    positions.retain(|v| variable_type.contains_key(v));
    // The float type of each position variable's components.
    let float_of = |variable: &u32| -> Option<u32> {
        component_of
            .get(pointee.get(variable_type.get(variable)?)?)
            .copied()
    };
    let mut bound = words[3];
    let mut fresh = || {
        bound += 1;
        bound - 1
    };
    let mut ones: HashMap<u32, u32> = HashMap::new();
    for v in &positions {
        if let Some(float) = float_of(v) {
            ones.entry(float).or_insert_with(&mut fresh);
        }
    }
    // Access chains to the fourth component.
    let mut fourth: Vec<u32> = Vec::new();
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        if op(at) == 65
            && count == 5
            && positions.contains(&inst[3])
            && integers.get(&inst[4]) == Some(&3)
        {
            fourth.push(inst[2]);
        }
    }
    let mut out = words[..5].to_vec();
    let mut defined = false;
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        match op(at) {
            // The constants one, before the first position variable.
            59 if positions.contains(&inst[2]) && !defined => {
                defined = true;
                for (float, one) in &ones {
                    out.extend_from_slice(&[(4 << 16) | 43, *float, *one, 1.0f32.to_bits()]);
                }
                out.extend_from_slice(inst);
            }
            // The whole position: loaded, its w divided into one and put back.
            61 if positions.contains(&inst[3]) => {
                let Some(float) = float_of(&inst[3]) else {
                    out.extend_from_slice(inst);
                    continue;
                };
                let (loaded, w, reciprocal) = (fresh(), fresh(), fresh());
                out.extend_from_slice(&[(count as u32) << 16 | 61, inst[1], loaded]);
                out.extend_from_slice(&inst[3..]);
                out.extend_from_slice(&[(5 << 16) | 81, float, w, loaded, 3]);
                out.extend_from_slice(&[(5 << 16) | 136, float, reciprocal, ones[&float], w]);
                out.extend_from_slice(&[(6 << 16) | 82, inst[1], inst[2], reciprocal, loaded, 3]);
            }
            // Its w alone.
            61 if fourth.contains(&inst[3]) => {
                let loaded = fresh();
                out.extend_from_slice(&[(count as u32) << 16 | 61, inst[1], loaded]);
                out.extend_from_slice(&inst[3..]);
                let one = *ones.get(&inst[1]).unwrap_or(&0);
                if one == 0 {
                    bail!(
                        "the fragment position's w is loaded as another type than its components"
                    );
                }
                out.extend_from_slice(&[(5 << 16) | 136, inst[1], inst[2], one, loaded]);
            }
            _ => out.extend_from_slice(inst),
        }
    }
    out[3] = bound;
    Ok(out)
}

/// Declares the integer `vec2`s that naga's SPIR-V reader looks up for the texel coordinate of a
/// 2D array image when it splits the array layer off an integer coordinate (`Load`, `RW` reads
/// and writes): it declares only the float one itself and panics when a program builds that
/// coordinate from scalars, so that no integer `vec2` of the coordinate's sign exists
/// (`_Array.Load(int4(x, 0, (int)_Layer, 0))`). Other arrayed images split a scalar off (1D) or
/// take float coordinates only (cube). A module without 2D arrays is returned as it is; in one
/// with them, the new types can renumber naga's names of the unnamed types after them.
fn image_coordinate_vectors(words: &[u32]) -> Result<Vec<u32>> {
    let mut array_2d = false;
    let mut integers = Vec::new();
    let mut vectors = std::collections::HashSet::new();
    for inst in spirv::iter_instructions(words)? {
        let inst = inst?;
        let i = inst.slice();
        let count = inst.len();
        match inst.op() {
            spv_op::TYPE_INT if count == 4 && i[2] == 32 => integers.push(i[1]),
            spv_op::TYPE_VECTOR if count == 4 && i[3] == 2 => {
                vectors.insert(i[2]);
            }
            spv_op::TYPE_IMAGE if count >= 9 && i[3] == dim::DIM_2D && i[5] != 0 => array_2d = true,
            _ => {}
        }
    }
    integers.retain(|int| !vectors.contains(int));
    if !array_2d || integers.is_empty() {
        return Ok(words.to_vec());
    }
    let mut out = spirv::ModuleBuilder::from_header(words, 4 * integers.len())?;
    for inst in spirv::iter_instructions(words)? {
        let inst = inst?;
        let i = inst.slice();
        out.push_raw(i);
        if inst.op() == spv_op::TYPE_INT && integers.contains(&i[1]) {
            let id = out.fresh_id();
            out.push_op(spv_op::TYPE_VECTOR, &[id, i[1], 2]);
        }
    }
    Ok(out.finish())
}

/// Strips redundant `OpSwitch` target pairs whose branch target equals the switch's `default`
/// label (e.g. HLSL `default: case 0:`). Naga 30.0.1's SPIR-V frontend assigns each explicit case
/// a fresh body and skips mapping its label when `default_id` already claimed it, leaving the
/// case empty so it falls through into the following case instead of executing `default`.
/// Removing `(literal, default_label)` pairs is semantically identical in SPIR-V and avoids the
/// miscompilation.
fn strip_redundant_switch_default_cases(words: &[u32]) -> Result<Vec<u32>> {
    let mut int64_types = std::collections::HashSet::new();
    let mut val_int64 = std::collections::HashSet::new();
    let mut any_redundant = false;
    for parsed in spirv::iter_instructions(words)? {
        let parsed = parsed?;
        let inst = parsed.slice();
        let count = parsed.len();
        let op = parsed.op();
        if op == spv_op::TYPE_INT && count >= 3 && inst[2] == 64 {
            int64_types.insert(inst[1]);
        } else if !matches!(op, 5 | 6 | 19..=40 | 71 | 72 | 332 | 5632 | 5633)
            && count >= 3
            && int64_types.contains(&inst[1])
        {
            val_int64.insert(inst[2]);
        } else if op == spv_op::SWITCH
            && count >= 5
            && !val_int64.contains(&inst[1])
            && (count - 3).is_multiple_of(2)
        {
            let default_label = inst[2];
            if inst[3..].chunks_exact(2).any(|p| p[1] == default_label) {
                any_redundant = true;
            }
        }
    }
    if !any_redundant {
        return Ok(words.to_vec());
    }
    let mut out = spirv::ModuleBuilder::from_header(words, 0)?;
    for parsed in spirv::iter_instructions(words)? {
        let parsed = parsed?;
        let inst = parsed.slice();
        let count = parsed.len();
        if parsed.op() == spv_op::SWITCH
            && count >= 5
            && !val_int64.contains(&inst[1])
            && (count - 3).is_multiple_of(2)
        {
            let default_label = inst[2];
            let words_out = out.words_mut();
            let header_at = words_out.len();
            words_out.push(0);
            words_out.push(inst[1]);
            words_out.push(default_label);
            for pair in inst[3..].chunks_exact(2) {
                if pair[1] != default_label {
                    words_out.push(pair[0]);
                    words_out.push(pair[1]);
                }
            }
            let new_count = words_out.len() - header_at;
            words_out[header_at] = spirv::encode_header(new_count, spv_op::SWITCH);
        } else {
            out.push_raw(inst);
        }
    }
    Ok(out.finish())
}

/// Fits SPIR-V storage buffers whose element type is a `vec3` or a struct with HLSL tight
/// packing (a `float3` occupies 12 bytes, not WGSL's 16-byte aligned `vec3`, and HLSL aligns
/// `StructuredBuffer` structs to 4 bytes rather than std430's 8/16-byte vector alignment).
/// Whenever a runtime-array element type's layout differs from WGSL std430, represent every
/// vector and nested struct inside it as 4-byte-aligned scalar twin structs, updating runtime
/// array strides and reconstructing/decomposing values on loads and stores while leaving local
/// struct/vector types, arithmetic, non-rewritten buffers and constant component accesses intact.
fn pack_storage_vectors(words: &[u32]) -> Result<Vec<u32>> {
    #[derive(Clone)]
    struct PackedStruct {
        id: u32,
        /// `(orig_member_ty, packed_member_ty, byte_offset, member_changed)`.
        members: Vec<(u32, u32, u32, bool)>,
        size: u32,
    }

    let list: Vec<&[u32]> = spirv::iter_instructions(words)?
        .map(|r| r.map(spirv::Inst::slice))
        .collect::<Result<_>>()?;
    let mut scalar32 = std::collections::HashSet::new();
    // vector_id -> (scalar_id, component_count)
    let mut vectors: HashMap<u32, (u32, u32)> = HashMap::new();
    let mut runtime_arrays: HashMap<u32, u32> = HashMap::new();
    let mut pointers: HashMap<u32, (u32, u32)> = HashMap::new();
    let mut structs: HashMap<u32, Vec<u32>> = HashMap::new();
    let mut block_structs = std::collections::HashSet::new();
    let mut member_offsets: HashMap<(u32, u32), u32> = HashMap::new();
    let mut array_strides: HashMap<u32, u32> = HashMap::new();
    let mut values: HashMap<u32, u32> = HashMap::new();
    let mut constants: HashMap<u32, u32> = HashMap::new();
    for i in &list {
        match i[0] & 0xffff {
            21 | 22 if i[2] == 32 => {
                scalar32.insert(i[1]);
            }
            23 if (2..=4).contains(&i[3]) && scalar32.contains(&i[2]) => {
                vectors.insert(i[1], (i[2], i[3]));
            }
            29 => {
                runtime_arrays.insert(i[1], i[2]);
            }
            32 => {
                pointers.insert(i[1], (i[2], i[3]));
            }
            30 => {
                structs.insert(i[1], i[2..].to_vec());
            }
            43 if i.len() == 4 => {
                constants.insert(i[2], i[3]);
            }
            55 | 59 | 65 | 66 => {
                values.insert(i[2], i[1]);
            }
            71 if i.len() >= 3 && (i[2] == 2 || i[2] == 3) => {
                block_structs.insert(i[1]);
            }
            71 if i.len() == 4 && i[2] == 6 => {
                array_strides.insert(i[1], i[3]);
            }
            72 if i.len() == 5 && i[3] == 35 => {
                member_offsets.insert((i[1], i[2]), i[4]);
            }
            _ => {}
        }
    }

    let mut bound = words[3];
    let next_id = |b: &mut u32| {
        let id = *b;
        *b += 1;
        id
    };

    // Packed scalar-struct twin for a vector type (e.g. vec3<f32> -> struct { f32, f32, f32 }).
    let mut packed_vecs: HashMap<u32, u32> = HashMap::new();
    // Packed twin struct for a storage-buffer struct type.
    let mut packed_structs: HashMap<u32, PackedStruct> = HashMap::new();
    // Runtime arrays whose element type is rewritten: array_id -> (packed_elem_ty, packed_stride).
    let mut rewritten_arrays: HashMap<u32, (u32, u32)> = HashMap::new();

    /// Returns `(tight_byte_size, wgsl_align, needs_packing)` if `ty` can be packed tightly to
    /// 4-byte scalar alignment (32-bit scalars, 2..=4 vectors of them, and non-block structs of
    /// them). `needs_packing` is true whenever WGSL std430 layout differs from HLSL tight layout
    /// (any member offset mismatches tight packing or WGSL alignment, or a struct's tight size is
    /// not a multiple of its WGSL alignment).
    fn analyze_member(
        ty: u32,
        scalar32: &std::collections::HashSet<u32>,
        vectors: &HashMap<u32, (u32, u32)>,
        structs: &HashMap<u32, Vec<u32>>,
        block_structs: &std::collections::HashSet<u32>,
        member_offsets: &HashMap<(u32, u32), u32>,
    ) -> Option<(u32, u32, bool)> {
        if scalar32.contains(&ty) {
            return Some((4, 4, false));
        }
        if let Some(&(_, count)) = vectors.get(&ty) {
            let align = if count == 2 { 8 } else { 16 };
            return Some((count * 4, align, false));
        }
        if !block_structs.contains(&ty)
            && let Some(fields) = structs.get(&ty)
        {
            let mut cur = 0u32;
            let mut max_align = 4u32;
            let mut needs = false;
            for (idx, &field_ty) in fields.iter().enumerate() {
                let (sz, align, child_needs) = analyze_member(
                    field_ty,
                    scalar32,
                    vectors,
                    structs,
                    block_structs,
                    member_offsets,
                )?;
                if member_offsets.get(&(ty, idx as u32)).copied() != Some(cur)
                    || !cur.is_multiple_of(align)
                {
                    needs = true;
                }
                needs |= child_needs;
                max_align = max_align.max(align);
                cur += sz;
            }
            if !cur.is_multiple_of(max_align) {
                needs = true;
            }
            return Some((cur, max_align, needs));
        }
        None
    }

    /// Unconditionally packs every `vec2`/`vec3`/`vec4` (and any nested struct containing one or
    /// having non-tight SPIR-V member offsets) inside a rewritten storage struct into 4-byte
    /// scalar-aligned twin structs, so WGSL alignment is always 4 and every vector member of a
    /// rewritten struct has consistent packedness.
    #[allow(clippy::too_many_arguments)]
    fn plan_packed(
        ty: u32,
        scalar32: &std::collections::HashSet<u32>,
        vectors: &HashMap<u32, (u32, u32)>,
        structs: &HashMap<u32, Vec<u32>>,
        block_structs: &std::collections::HashSet<u32>,
        member_offsets: &HashMap<(u32, u32), u32>,
        packed_vecs: &mut HashMap<u32, u32>,
        packed_structs: &mut HashMap<u32, PackedStruct>,
        fresh: &mut impl FnMut() -> u32,
    ) -> Option<(u32, u32, bool)> {
        if scalar32.contains(&ty) {
            return Some((ty, 4, false));
        }
        if let Some(&(_, count)) = vectors.get(&ty) {
            let p = *packed_vecs.entry(ty).or_insert_with(fresh);
            return Some((p, count * 4, true));
        }
        if !block_structs.contains(&ty)
            && let Some(fields) = structs.get(&ty)
        {
            if let Some(ps) = packed_structs.get(&ty) {
                return Some((ps.id, ps.size, true));
            }
            let mut cur = 0u32;
            let mut planned = Vec::with_capacity(fields.len());
            let mut any_changed = false;
            for (idx, &field_ty) in fields.iter().enumerate() {
                let (pt, sz, ch) = plan_packed(
                    field_ty,
                    scalar32,
                    vectors,
                    structs,
                    block_structs,
                    member_offsets,
                    packed_vecs,
                    packed_structs,
                    fresh,
                )?;
                if member_offsets.get(&(ty, idx as u32)).copied() != Some(cur) {
                    any_changed = true;
                }
                planned.push((field_ty, pt, cur, ch));
                any_changed |= ch;
                cur += sz;
            }
            if !any_changed {
                return Some((ty, cur, false));
            }
            let id = fresh();
            packed_structs.insert(
                ty,
                PackedStruct {
                    id,
                    members: planned,
                    size: cur,
                },
            );
            return Some((id, cur, true));
        }
        None
    }

    let mut array_ids: Vec<u32> = runtime_arrays.keys().copied().collect();
    array_ids.sort_unstable();
    for array_id in array_ids {
        let elem_ty = runtime_arrays[&array_id];
        if let Some(&(_, 3)) = vectors.get(&elem_ty) {
            let p = *packed_vecs
                .entry(elem_ty)
                .or_insert_with(|| next_id(&mut bound));
            rewritten_arrays.insert(array_id, (p, 12));
        } else if !block_structs.contains(&elem_ty)
            && structs.contains_key(&elem_ty)
            && let Some((tight_size, _, struct_needs)) = analyze_member(
                elem_ty,
                &scalar32,
                &vectors,
                &structs,
                &block_structs,
                &member_offsets,
            )
            && tight_size > 0
            && (struct_needs || array_strides.get(&array_id).copied() != Some(tight_size))
        {
            let mut fresh = || next_id(&mut bound);
            let (packed_elem_ty, size, _) = plan_packed(
                elem_ty,
                &scalar32,
                &vectors,
                &structs,
                &block_structs,
                &member_offsets,
                &mut packed_vecs,
                &mut packed_structs,
                &mut fresh,
            )
            .expect("analyze_member already verified packability");
            rewritten_arrays.insert(array_id, (packed_elem_ty, size));
        }
    }

    if rewritten_arrays.is_empty() {
        return Ok(words.to_vec());
    }

    let mut fresh = || next_id(&mut bound);

    // Unified map: orig_ty -> packed_ty (either packed vector or packed struct).
    let packed_of = |ty: u32| -> Option<u32> {
        packed_vecs
            .get(&ty)
            .copied()
            .or_else(|| packed_structs.get(&ty).map(|s| s.id))
    };

    let mut packed_pointers: HashMap<u32, u32> = HashMap::new();
    for (&id, &(storage, ty)) in &pointers {
        if (storage == 2 || storage == 12) && packed_of(ty).is_some() {
            packed_pointers.insert(id, fresh());
        }
    }

    fn emit_unpack(
        out: &mut Vec<u32>,
        fresh: &mut impl FnMut() -> u32,
        packed_val: u32,
        orig_ty: u32,
        result_id: u32,
        vectors: &HashMap<u32, (u32, u32)>,
        packed_vecs: &HashMap<u32, u32>,
        packed_structs: &HashMap<u32, PackedStruct>,
    ) {
        if packed_vecs.contains_key(&orig_ty) {
            let (scalar, count) = vectors[&orig_ty];
            let mut components = Vec::with_capacity(count as usize);
            for index in 0..count {
                let c = fresh();
                components.push(c);
                out.extend([(5 << 16) | 81, scalar, c, packed_val, index]);
            }
            out.extend([(((3 + count) << 16) | 80), orig_ty, result_id]);
            out.extend(components);
        } else if let Some(ps) = packed_structs.get(&orig_ty) {
            let mut members_out = Vec::with_capacity(ps.members.len());
            for (idx, &(orig_m, packed_m, _, changed)) in ps.members.iter().enumerate() {
                let raw = fresh();
                out.extend([(5 << 16) | 81, packed_m, raw, packed_val, idx as u32]);
                if changed {
                    let unpacked = fresh();
                    emit_unpack(
                        out,
                        fresh,
                        raw,
                        orig_m,
                        unpacked,
                        vectors,
                        packed_vecs,
                        packed_structs,
                    );
                    members_out.push(unpacked);
                } else {
                    members_out.push(raw);
                }
            }
            out.extend([
                (((3 + members_out.len() as u32) << 16) | 80),
                orig_ty,
                result_id,
            ]);
            out.extend(members_out);
        }
    }

    fn emit_pack(
        out: &mut Vec<u32>,
        fresh: &mut impl FnMut() -> u32,
        orig_val: u32,
        orig_ty: u32,
        vectors: &HashMap<u32, (u32, u32)>,
        packed_vecs: &HashMap<u32, u32>,
        packed_structs: &HashMap<u32, PackedStruct>,
    ) -> u32 {
        if let Some(&pv_ty) = packed_vecs.get(&orig_ty) {
            let (scalar, count) = vectors[&orig_ty];
            let mut components = Vec::with_capacity(count as usize);
            for index in 0..count {
                let c = fresh();
                components.push(c);
                out.extend([(5 << 16) | 81, scalar, c, orig_val, index]);
            }
            let value = fresh();
            out.extend([(((3 + count) << 16) | 80), pv_ty, value]);
            out.extend(components);
            value
        } else if let Some(ps) = packed_structs.get(&orig_ty) {
            let mut members_out = Vec::with_capacity(ps.members.len());
            for (idx, &(orig_m, _, _, changed)) in ps.members.iter().enumerate() {
                let raw = fresh();
                out.extend([(5 << 16) | 81, orig_m, raw, orig_val, idx as u32]);
                if changed {
                    let packed = emit_pack(
                        out,
                        fresh,
                        raw,
                        orig_m,
                        vectors,
                        packed_vecs,
                        packed_structs,
                    );
                    members_out.push(packed);
                } else {
                    members_out.push(raw);
                }
            }
            let value = fresh();
            out.extend([(((3 + members_out.len() as u32) << 16) | 80), ps.id, value]);
            out.extend(members_out);
            value
        } else {
            orig_val
        }
    }

    let mut packed_values: HashMap<u32, u32> = HashMap::new();
    let mut out = words[..5].to_vec();
    let mut decorated = false;
    for i in list {
        let op = i[0] & 0xffff;
        if !decorated && (op == 71 || op == 72) {
            decorated = true;
            for (&orig_vec, &pv_ty) in &packed_vecs {
                let count = vectors[&orig_vec].1;
                for m in 0..count {
                    out.extend([(5 << 16) | 72, pv_ty, m, 35, m * 4]);
                }
            }
            for ps in packed_structs.values() {
                for (m, &(_, _, off, _)) in ps.members.iter().enumerate() {
                    out.extend([(5 << 16) | 72, ps.id, m as u32, 35, off]);
                }
            }
        }
        match op {
            71 if i.len() == 4 && i[2] == 6 && rewritten_arrays.contains_key(&i[1]) => {
                out.extend([i[0], i[1], i[2], rewritten_arrays[&i[1]].1]);
            }
            23 if packed_vecs.contains_key(&i[1]) => {
                out.extend(i);
                let (scalar, count) = vectors[&i[1]];
                out.extend([(((2 + count) << 16) | 30), packed_vecs[&i[1]]]);
                for _ in 0..count {
                    out.push(scalar);
                }
            }
            30 if packed_structs.contains_key(&i[1]) => {
                out.extend(i);
                let ps = &packed_structs[&i[1]];
                out.extend([(((2 + ps.members.len() as u32) << 16) | 30), ps.id]);
                for &(_, packed_m, _, _) in &ps.members {
                    out.push(packed_m);
                }
            }
            29 if rewritten_arrays.contains_key(&i[1]) => {
                out.extend([i[0], i[1], rewritten_arrays[&i[1]].0]);
            }
            32 if packed_pointers.contains_key(&i[1]) => {
                out.extend(i);
                let pt = packed_of(i[3]).unwrap();
                out.extend([i[0], packed_pointers[&i[1]], i[2], pt]);
            }
            65 | 66 => {
                let mut ty = values.get(&i[3]).and_then(|p| pointers.get(p)).map(|p| p.1);
                let mut in_array = false;
                if let Some(&orig_ty) = packed_values.get(&i[3]) {
                    in_array = true;
                    ty = Some(orig_ty);
                }
                for index in &i[4..] {
                    if let Some(t) = ty {
                        if rewritten_arrays.contains_key(&t) {
                            in_array = true;
                            ty = Some(runtime_arrays[&t]);
                        } else if let Some(m) = structs.get(&t) {
                            ty = constants
                                .get(index)
                                .and_then(|x| m.get(*x as usize))
                                .copied();
                        } else if let Some(&(scalar, _)) = vectors.get(&t) {
                            if in_array
                                && packed_vecs.contains_key(&t)
                                && !constants.contains_key(index)
                            {
                                bail!(
                                    "dynamic component pointers into packed StructuredBuffer vectors are unsupported"
                                );
                            }
                            ty = Some(scalar);
                        } else {
                            ty = None;
                        }
                    }
                }
                if in_array && ty.is_some_and(|t| packed_of(t).is_some()) {
                    let pointer = packed_pointers
                        .get(&i[1])
                        .ok_or_else(|| anyhow!("unsupported packed storage pointer"))?;
                    packed_values.insert(i[2], ty.unwrap());
                    out.extend([i[0], *pointer]);
                    out.extend(&i[2..]);
                } else {
                    out.extend(i);
                }
            }
            61 if packed_values.contains_key(&i[3]) => {
                let orig_ty = packed_values[&i[3]];
                let packed_ty = packed_of(orig_ty).unwrap();
                let loaded = fresh();
                out.extend([i[0], packed_ty, loaded]);
                out.extend(&i[3..]);
                emit_unpack(
                    &mut out,
                    &mut fresh,
                    loaded,
                    orig_ty,
                    i[2],
                    &vectors,
                    &packed_vecs,
                    &packed_structs,
                );
            }
            62 if packed_values.contains_key(&i[1]) => {
                let orig_ty = packed_values[&i[1]];
                let packed_val = emit_pack(
                    &mut out,
                    &mut fresh,
                    i[2],
                    orig_ty,
                    &vectors,
                    &packed_vecs,
                    &packed_structs,
                );
                out.extend([i[0], i[1], packed_val]);
                out.extend(&i[3..]);
            }
            63 if packed_values.contains_key(&i[1]) || packed_values.contains_key(&i[2]) => {
                bail!("OpCopyMemory on packed StructuredBuffer element is unsupported");
            }
            57 if i[4..].iter().any(|arg| packed_values.contains_key(arg)) => {
                bail!(
                    "passing a packed StructuredBuffer element pointer to a function is unsupported"
                );
            }
            _ => out.extend(i),
        }
    }
    out[3] = bound;
    Ok(out)
}

/// How the device's clip space becomes the renderer's.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum ClipSpace {
    /// OpenGL's: y negated (targets stored bottom-up) and depth remapped from [-w, w].
    OpenGl,
    /// The renderer's own (y up, depth from 0 to w): Vulkan's as Unity's projection uses it.
    Renderer,
}

impl ClipSpace {
    pub(crate) fn of(conventions: unbound_graphics::Conventions) -> Self {
        if conventions.clip_depth_zero_to_one {
            ClipSpace::Renderer
        } else {
            ClipSpace::OpenGl
        }
    }
}

/// Float constants that are not a number (`asfloat(~0u)`: the Visual Effect Graph's vertex
/// programs put one in the clip position of a particle they do not draw), which glslang folds
/// into constants and WGSL cannot hold, are made where they are used instead: each function
/// that uses one keeps its bits in a variable and casts what it loads from it. The uses known
/// to take a value are replaced (stores, constructions, selections, merges of branches,
/// arithmetic, calls, returns). The constant itself stays declared: read into a module, one
/// that nothing uses any more is dropped with the module's other unused constants
/// ([`parse`]), and one still used another way is reported by the validator.
///
/// A float zero that divides (`x / 0.0`: the Visual Effect Graph writes a volume factor over
/// a thickness that a graph's constants make zero) is made the same way where it divides:
/// glslang keeps such a quotient of constants as it is written, and WGSL refuses one it can
/// evaluate to no number. Only a scalar divisor is; a vector of zeros stays as it is.
fn runtime_nans(words: &[u32]) -> Result<Vec<u32>> {
    /// The place of OpFDiv's divisor among its words.
    const FDIV_DIVISOR: usize = 4;
    let list = spirv::instructions(words)?;
    let op = |at: usize| spirv::opcode(words[at]);
    let mut floats = HashSet::new();
    let (mut uint, mut pointer) = (None, None);
    // The constants: id → (its float type, its bits). A NaN is made at run time wherever it
    // is a value, a zero where it divides.
    let mut made_constants: HashMap<u32, (u32, u32)> = HashMap::new();
    let mut zeros: HashSet<u32> = HashSet::new();
    for &(at, count) in &list {
        let inst = &words[at..at + count];
        match op(at) {
            spv_op::TYPE_FLOAT if inst[2] == 32 => {
                floats.insert(inst[1]);
            }
            spv_op::TYPE_INT if inst[2] == 32 && inst[3] == 0 => uint = Some(inst[1]),
            spv_op::TYPE_POINTER if inst[2] == storage_class::FUNCTION && Some(inst[3]) == uint => {
                pointer = Some(inst[1])
            }
            spv_op::CONSTANT if count == 4 && floats.contains(&inst[1]) => {
                if f32::from_bits(inst[3]).is_nan() {
                    made_constants.insert(inst[2], (inst[1], inst[3]));
                } else if f32::from_bits(inst[3]) == 0.0 {
                    made_constants.insert(inst[2], (inst[1], inst[3]));
                    zeros.insert(inst[2]);
                }
            }
            _ => {}
        }
    }
    if made_constants.is_empty() {
        return Ok(words.to_vec());
    }
    // The operands of an instruction that are values (never literals), by its opcode: the
    // first, one past the last, and the step from one to the next.
    let values = |code: u32, count: usize| -> std::iter::StepBy<std::ops::Range<usize>> {
        let (operands, step) = match code {
            // OpStore's object, OpReturnValue's value, OpCompositeInsert's object.
            spv_op::STORE => (2..3, 1),
            spv_op::RETURN_VALUE => (1..2, 1),
            spv_op::COMPOSITE_INSERT => (3..4, 1),
            // OpCompositeConstruct's constituents, OpFunctionCall's arguments, OpExtInst's.
            spv_op::COMPOSITE_CONSTRUCT => (3..count, 1),
            spv_op::FUNCTION_CALL => (4..count, 1),
            spv_op::EXT_INST => (5..count, 1),
            // OpSelect's two objects; negation, arithmetic and comparisons of floats.
            spv_op::SELECT => (4..6, 1),
            126 | 127 => (3..4, 1),
            129 | 131 | 133 | spv_op::F_DIV | 141 | 142 | 143 | 180..=191 => (3..5, 1),
            // OpPhi's values, each followed by the block it comes from.
            spv_op::PHI => (3..count, 2),
            _ => (0..0, 1),
        };
        operands.step_by(step)
    };
    // Whether the constant, as that operand of an instruction, is made at run time.
    let at_run_time = |code: u32, operand: usize, id: u32| -> bool {
        made_constants.contains_key(&id)
            && (!zeros.contains(&id) || (code == spv_op::F_DIV && operand == FDIV_DIVISOR))
    };
    // Each function's instructions, and the constants its body uses as values (in the order
    // first used).
    let mut functions: Vec<(usize, usize, Vec<u32>)> = Vec::new();
    let mut k = 0;
    while k < list.len() {
        if op(list[k].0) != spv_op::FUNCTION {
            k += 1;
            continue;
        }
        let end = (k..list.len())
            .find(|&e| op(list[e].0) == spv_op::FUNCTION_END)
            .context("a function without its end")?;
        let mut used = Vec::new();
        for &(at, count) in &list[k..end] {
            for operand in values(op(at), count) {
                let id = words[at + operand];
                if at_run_time(op(at), operand, id) && !used.contains(&id) {
                    used.push(id);
                }
            }
        }
        functions.push((k, end, used));
        k = end + 1;
    }
    if functions.iter().all(|(_, _, used)| used.is_empty()) {
        return Ok(words.to_vec());
    }
    let mut out = spirv::ModuleBuilder::from_header(words, 32)?;
    let first = functions[0].0;
    for &(at, count) in &list[..first] {
        out.push_raw(&words[at..at + count]);
    }
    // Before the first function (types and constants end there): the types the variables
    // need, where the module has none, and each used constant's bits.
    let uint_type = uint.unwrap_or_else(|| {
        let id = out.fresh_id();
        out.push_op(spv_op::TYPE_INT, &[id, 32, 0]);
        id
    });
    let pointer_type = pointer.unwrap_or_else(|| {
        let id = out.fresh_id();
        out.push_op(
            spv_op::TYPE_POINTER,
            &[id, storage_class::FUNCTION, uint_type],
        );
        id
    });
    let mut declared: HashMap<u32, u32> = HashMap::new();
    for (_, _, used) in &functions {
        for &id in used {
            declared.entry(id).or_insert_with(|| {
                let bits = out.fresh_id();
                out.push_op(spv_op::CONSTANT, &[uint_type, bits, made_constants[&id].1]);
                bits
            });
        }
    }
    for &(k, end, ref used) in &functions {
        if used.is_empty() {
            for &(at, count) in &list[k..=end] {
                out.push_raw(&words[at..at + count]);
            }
            continue;
        }
        let label = (k..end)
            .find(|&e| op(list[e].0) == spv_op::LABEL)
            .context("a function without a block")?;
        // A block's variables come first: ours after the label, the casts after the last
        // one. The first block dominates every use, a merge of branches included.
        let body = (label + 1..end)
            .find(|&e| op(list[e].0) != spv_op::VARIABLE)
            .unwrap_or(end);
        let variables: Vec<u32> = used.iter().map(|_| out.fresh_id()).collect();
        let mut made: HashMap<u32, u32> = HashMap::new();
        for (e, &(at, count)) in list.iter().enumerate().take(end + 1).skip(k) {
            if e == body {
                for (&id, &variable) in used.iter().zip(&variables) {
                    let (loaded, value) = (out.fresh_id(), out.fresh_id());
                    out.push_op(spv_op::LOAD, &[uint_type, loaded, variable]);
                    out.push_op(spv_op::BITCAST, &[made_constants[&id].0, value, loaded]);
                    made.insert(id, value);
                }
            }
            let start = out.len();
            out.push_raw(&words[at..at + count]);
            for operand in values(op(at), count) {
                let id = out.words_mut()[start + operand];
                if let Some(&value) = made.get(&id).filter(|_| at_run_time(op(at), operand, id)) {
                    out.words_mut()[start + operand] = value;
                }
            }
            if e == label {
                for (&id, &variable) in used.iter().zip(&variables) {
                    out.push_op(
                        spv_op::VARIABLE,
                        &[
                            pointer_type,
                            variable,
                            storage_class::FUNCTION,
                            declared[&id],
                        ],
                    );
                }
            }
        }
    }
    // What follows the last function (nothing, in a module glslang writes).
    let last = functions[functions.len() - 1].1;
    for &(at, count) in &list[last + 1..] {
        out.push_raw(&words[at..at + count]);
    }
    Ok(out.finish())
}

/// Widens 2- and 3-channel SPIR-V `OpImageWrite` texel values (`vec2`, `vec3`) to 4-channel
/// vectors by replicating channel `x` (`v.xyxx`, `v.xyzx`), matching Unity 6000.0.71f1's measured
/// behavior on both OpenGL Core and Vulkan in both fragment and compute programs
/// (`tests/projects/uavtextures`). Scalar `OpImageWrite` values are already splatted to `v.xxxx`
/// by naga's SPIR-V frontend, whereas naga's `parse_image_write` otherwise replicates the last
/// component (`v.xyyy` / `v.xyzz`) for `vec2` and `vec3`.
fn widen_image_writes(words: &[u32]) -> Result<Vec<u32>> {
    // vec2/vec3 type_id -> (scalar_id, count)
    let mut vec23: HashMap<u32, (u32, u32)> = HashMap::new();
    // scalar_id -> existing vec4 type_id
    let mut vec4_for: HashMap<u32, u32> = HashMap::new();
    // value_id -> vec2/vec3 type_id
    let mut val_vec23: HashMap<u32, u32> = HashMap::new();
    let mut any_write = false;
    for parsed in spirv::iter_instructions(words)? {
        let parsed = parsed?;
        let i = parsed.slice();
        let op = parsed.op();
        if op == spv_op::TYPE_VECTOR && i.len() == 4 {
            match i[3] {
                2 | 3 => {
                    vec23.insert(i[1], (i[2], i[3]));
                }
                4 => {
                    vec4_for.insert(i[2], i[1]);
                }
                _ => {}
            }
            continue;
        }
        if op == spv_op::IMAGE_WRITE && i.len() >= 4 {
            if val_vec23.contains_key(&i[3]) {
                any_write = true;
            }
            continue;
        }
        if !matches!(op, 5 | 6 | 19..=40 | 71 | 72 | 332 | 5632 | 5633)
            && i.len() >= 3
            && vec23.contains_key(&i[1])
        {
            val_vec23.insert(i[2], i[1]);
        }
    }
    if !any_write {
        return Ok(words.to_vec());
    }
    let mut out = spirv::ModuleBuilder::from_header(words, 32)?;
    // Ensure a vec4 type exists for every scalar kind used by a widened OpImageWrite.
    let mut new_vec4: HashMap<u32, u32> = HashMap::new();
    for parsed in spirv::iter_instructions(words)? {
        let parsed = parsed?;
        let i = parsed.slice();
        if parsed.op() == spv_op::IMAGE_WRITE
            && i.len() >= 4
            && let Some(&vty) = val_vec23.get(&i[3])
        {
            let scalar = vec23[&vty].0;
            if !vec4_for.contains_key(&scalar) && !new_vec4.contains_key(&scalar) {
                let id = out.fresh_id();
                vec4_for.insert(scalar, id);
                new_vec4.insert(scalar, id);
            }
        }
    }
    for parsed in spirv::iter_instructions(words)? {
        let parsed = parsed?;
        let i = parsed.slice();
        let op = parsed.op();
        if (op == spv_op::TYPE_INT || op == spv_op::TYPE_FLOAT)
            && i.len() >= 3
            && let Some(&v4) = new_vec4.get(&i[1])
        {
            out.push_raw(i);
            out.push_op(spv_op::TYPE_VECTOR, &[v4, i[1], 4]);
            continue;
        }
        if op == spv_op::IMAGE_WRITE
            && i.len() >= 4
            && let Some(&vty) = val_vec23.get(&i[3])
        {
            let (scalar, count) = vec23[&vty];
            let v4 = vec4_for[&scalar];
            let widened = out.fresh_id();
            let third = if count == 3 { 2 } else { 0 };
            // OpVectorShuffle (79): vec4(v.x, v.y, v.x, v.x) or vec4(v.x, v.y, v.z, v.x)
            out.push_op(
                spv_op::VECTOR_SHUFFLE,
                &[v4, widened, i[3], i[3], 0, 1, third, 0],
            );
            out.push_patched(i, 3, widened);
            continue;
        }
        out.push_raw(i);
    }
    Ok(out.finish())
}

fn run_spv_parser_guarded<F>(f: F) -> Result<Module>
where
    F: FnOnce() -> std::result::Result<Module, naga::front::spv::Error> + std::panic::UnwindSafe,
{
    std::panic::catch_unwind(f)
        .map_err(|payload| {
            let msg = payload
                .downcast_ref::<&str>()
                .copied()
                .or_else(|| payload.downcast_ref::<String>().map(String::as_str))
                .unwrap_or("unknown panic");
            anyhow!("reading SPIR-V: naga parser panicked: {msg}")
        })?
        .map_err(|e| anyhow!("reading SPIR-V: {e:?}"))
}

/// Rewrites `GLSL.std.450 SmoothStep(edge0, edge1, x)` to HLSL's explicit Hermite formula:
/// `t = clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0); result = t * t * (3.0 - 2.0 * t)`.
///
/// HLSL/Cg `smoothstep(min, max, x)` is well-defined for inverted edges (`edge0 > edge1`,
/// e.g. Toony Colors Pro specular `smoothstep(size + smooth, size - smooth, 1 - ndh)`), whereas
/// WGSL/MSL/GLSL `smoothstep` declares `edge0 >= edge1` undefined behavior and Apple Metal's
/// `metal::smoothstep` evaluates inverted edges to garbage/zero. Lowering in SPIR-V covers
/// graphics and compute shaders uniformly without needing naga IR emit-range surgery.
fn lower_hlsl_smoothstep(words: &[u32]) -> Result<Vec<u32>> {
    const GLSL_STD_450_FCLAMP: u32 = 43;
    const GLSL_STD_450_SMOOTHSTEP: u32 = 49;

    let mut glsl_ext_id: Option<u32> = None;
    let mut float_types: HashMap<u32, u32> = HashMap::new(); // type_id -> bit width
    let mut vec_types: HashMap<u32, (u32, u32)> = HashMap::new(); // type_id -> (elem_type_id, count)
    let mut used_types: HashSet<u32> = HashSet::new();

    for parsed in spirv::iter_instructions(words)? {
        let parsed = parsed?;
        let i = parsed.slice();
        match parsed.op() {
            spv_op::EXT_INST_IMPORT if i.len() >= 3 => {
                if spirv::decode_string(&i[2..]) == "GLSL.std.450" {
                    glsl_ext_id = Some(i[1]);
                }
            }
            spv_op::TYPE_FLOAT if i.len() >= 3 => {
                float_types.insert(i[1], i[2]);
            }
            spv_op::TYPE_VECTOR if i.len() >= 4 => {
                vec_types.insert(i[1], (i[2], i[3]));
            }
            spv_op::EXT_INST
                if i.len() >= 8 && glsl_ext_id == Some(i[3]) && i[4] == GLSL_STD_450_SMOOTHSTEP =>
            {
                let ty = i[1];
                let width = float_types.get(&ty).copied().or_else(|| {
                    vec_types
                        .get(&ty)
                        .and_then(|(s, _)| float_types.get(s).copied())
                });
                if width == Some(32) {
                    used_types.insert(ty);
                }
            }
            _ => {}
        }
    }

    let Some(ext_id) = glsl_ext_id else {
        return Ok(words.to_vec());
    };
    if used_types.is_empty() {
        return Ok(words.to_vec());
    }

    let mut out = spirv::ModuleBuilder::from_header(words, 64)?;
    // Determine which f32 scalar type IDs need scalar constants (0, 1, 2, 3) and which vector
    // types need composite constants.
    let mut scalar_consts: HashMap<u32, [u32; 4]> = HashMap::new();
    let mut type_consts: HashMap<u32, [u32; 4]> = HashMap::new();
    let mut sorted_types: Vec<u32> = used_types.into_iter().collect();
    sorted_types.sort_unstable();
    for ty in sorted_types {
        if let Some(&(scalar_ty, _)) = vec_types.get(&ty) {
            let _ = *scalar_consts.entry(scalar_ty).or_insert_with(|| {
                [
                    out.fresh_id(),
                    out.fresh_id(),
                    out.fresh_id(),
                    out.fresh_id(),
                ]
            });
            type_consts.insert(
                ty,
                [
                    out.fresh_id(),
                    out.fresh_id(),
                    out.fresh_id(),
                    out.fresh_id(),
                ],
            );
        } else {
            let ids = *scalar_consts.entry(ty).or_insert_with(|| {
                [
                    out.fresh_id(),
                    out.fresh_id(),
                    out.fresh_id(),
                    out.fresh_id(),
                ]
            });
            type_consts.insert(ty, ids);
        }
    }

    // Emit constants right after the defining OpTypeFloat / OpTypeVector so every constant is
    // declared in the global types-and-constants section before any function body.
    let mut emitted_scalars: HashSet<u32> = HashSet::new();
    for parsed in spirv::iter_instructions(words)? {
        let parsed = parsed?;
        let i = parsed.slice();
        let op = parsed.op();
        if op == spv_op::TYPE_FLOAT
            && i.len() >= 3
            && let Some(&[c0, c1, c2, c3]) = scalar_consts.get(&i[1])
            && emitted_scalars.insert(i[1])
        {
            out.push_raw(i);
            let ty = i[1];
            out.push_op(spv_op::CONSTANT, &[ty, c0, 0.0f32.to_bits()]);
            out.push_op(spv_op::CONSTANT, &[ty, c1, 1.0f32.to_bits()]);
            out.push_op(spv_op::CONSTANT, &[ty, c2, 2.0f32.to_bits()]);
            out.push_op(spv_op::CONSTANT, &[ty, c3, 3.0f32.to_bits()]);
            continue;
        }
        if op == spv_op::TYPE_VECTOR
            && i.len() >= 4
            && let Some(&[v0, v1, v2, v3]) = type_consts.get(&i[1])
            && let Some(&(scalar_ty, count)) = vec_types.get(&i[1])
            && let Some(&[s0, s1, s2, s3]) = scalar_consts.get(&scalar_ty)
        {
            out.push_raw(i);
            let ty = i[1];
            let count = count as usize;
            let mut ops = Vec::with_capacity(2 + count);
            for (vid, sid) in [(v0, s0), (v1, s1), (v2, s2), (v3, s3)] {
                ops.clear();
                ops.push(ty);
                ops.push(vid);
                ops.extend(std::iter::repeat_n(sid, count));
                out.push_op(spv_op::CONSTANT_COMPOSITE, &ops);
            }
            continue;
        }
        if op == spv_op::EXT_INST
            && i.len() >= 8
            && i[3] == ext_id
            && i[4] == GLSL_STD_450_SMOOTHSTEP
            && let Some(&[c0, c1, c2, c3]) = type_consts.get(&i[1])
        {
            let ty = i[1];
            let res = i[2];
            let edge0 = i[5];
            let edge1 = i[6];
            let x = i[7];
            let num = out.fresh_id();
            let den = out.fresh_id();
            let raw_t = out.fresh_id();
            let t = out.fresh_id();
            let t2 = out.fresh_id();
            let two_t = out.fresh_id();
            let three_minus_2t = out.fresh_id();
            // num = x - edge0; den = edge1 - edge0; raw_t = num / den
            out.push_op(spv_op::F_SUB, &[ty, num, x, edge0]);
            out.push_op(spv_op::F_SUB, &[ty, den, edge1, edge0]);
            out.push_op(spv_op::F_DIV, &[ty, raw_t, num, den]);
            // t = clamp(raw_t, 0.0, 1.0)
            out.push_op(
                spv_op::EXT_INST,
                &[ty, t, ext_id, GLSL_STD_450_FCLAMP, raw_t, c0, c1],
            );
            // res = (t * t) * (3.0 - 2.0 * t)
            out.push_op(spv_op::F_MUL, &[ty, t2, t, t]);
            out.push_op(spv_op::F_MUL, &[ty, two_t, c2, t]);
            out.push_op(spv_op::F_SUB, &[ty, three_minus_2t, c3, two_t]);
            out.push_op(spv_op::F_MUL, &[ty, res, t2, three_minus_2t]);
            continue;
        }
        out.push_raw(i);
    }
    Ok(out.finish())
}

pub(crate) fn parse(words: &[u32], clip: ClipSpace) -> Result<Module> {
    let switched = strip_redundant_switch_default_cases(words)?;
    let smoothed = lower_hlsl_smoothstep(&switched)?;
    let widened = widen_image_writes(&smoothed)?;
    let fitted = image_coordinate_vectors(&pack_storage_vectors(&widened)?)?;
    let words = runtime_nans(&fitted)?;
    let made_nans = words.len() != fitted.len();
    let bytes = spirv::words_to_le_bytes(&words);
    let options = naga::front::spv::Options {
        adjust_coordinate_space: clip == ClipSpace::OpenGl,
        strict_capabilities: false,
        block_ctx_dump_prefix: None,
    };
    let mut module = run_spv_parser_guarded(std::panic::AssertUnwindSafe(|| {
        naga::front::spv::parse_u8_slice(&bytes, &options)
    }))?;
    finite_float_literals(&mut module);
    vector_logical_operators(&mut module);
    for function in module_functions(&mut module) {
        cases_that_leave(&mut function.body);
    }
    if made_nans {
        // The constants whose uses were made at run time are left without one: unused, they
        // go (declared, each would still be a literal of the module). Functions, variables
        // and named types stay as they were read.
        naga::compact::compact(&mut module, naga::compact::KeepUnused::Yes);
    }
    Ok(module)
}

/// Infinite float constants (`asfloat(0x7F800000)`, core's `FLT_INF`, STP's sign tests
/// `saturate(x * INF)`), which glslang folds into literals and WGSL cannot hold, become the
/// largest finite float of their sign: the same in comparisons with finite values and in
/// saturated products (`0 * INF` is NaN, which saturates to 0, as `0 * FLT_MAX` is); `isinf` of
/// them differs. NaN literals are made at run time before this ([`runtime_nans`]); one that is
/// still read stays (the validator reports it).
fn finite_float_literals(module: &mut Module) {
    fn finite(e: &mut Expression) {
        match e {
            Expression::Literal(Literal::F32(v)) if v.is_infinite() => {
                *v = f32::MAX.copysign(*v);
            }
            Expression::Literal(Literal::F64(v)) if v.is_infinite() => {
                *v = f64::MAX.copysign(*v);
            }
            _ => {}
        }
    }
    for (_, e) in module.global_expressions.iter_mut() {
        finite(e);
    }
    for (_, f) in module.functions.iter_mut() {
        for (_, e) in f.expressions.iter_mut() {
            finite(e);
        }
    }
    for entry in &mut module.entry_points {
        for (_, e) in entry.function.expressions.iter_mut() {
            finite(e);
        }
    }
}

/// The module's functions, its entry points' included.
fn functions(module: &Module) -> impl Iterator<Item = &naga::Function> {
    module
        .functions
        .iter()
        .map(|(_, f)| f)
        .chain(module.entry_points.iter().map(|e| &e.function))
}

/// [`functions`], to change.
fn module_functions(module: &mut Module) -> impl Iterator<Item = &mut naga::Function> {
    module
        .functions
        .iter_mut()
        .map(|(_, f)| f)
        .chain(module.entry_points.iter_mut().map(|e| &mut e.function))
}

/// `||` and `&&` of bool vectors (HLSL's `any(offset == 0 || offset == size - 1)`, URP's
/// debug display), which glslang writes as SPIR-V's component-wise logical operators and naga
/// allows only on single bools, become `|` and `&`: the same values, since HLSL evaluates both
/// operands of a vector operator anyway.
fn vector_logical_operators(module: &mut Module) {
    let types = &module.types;
    let mut found: Vec<(bool, usize, Handle<Expression>)> = Vec::new();
    for (index, function) in functions(module).enumerate() {
        let context = naga::proc::ResolveContext::with_locals(
            module,
            &function.local_variables,
            &function.arguments,
        );
        // Resolved in order, as naga's typifier does, except that a vector logical operator
        // (which the typifier refuses) has its operands' type.
        let mut resolved: Vec<naga::proc::TypeResolution> = Vec::new();
        for (handle, expression) in function.expressions.iter() {
            let resolution = match *expression {
                Expression::Binary {
                    op: op @ (BinaryOperator::LogicalOr | BinaryOperator::LogicalAnd),
                    left,
                    ..
                } if resolved.get(left.index()).is_some_and(|r| {
                    matches!(
                        r.inner_with(types),
                        TypeInner::Vector { scalar, .. } if scalar.kind == naga::ScalarKind::Bool
                    )
                }) =>
                {
                    found.push((op == BinaryOperator::LogicalOr, index, handle));
                    resolved[left.index()].clone()
                }
                _ => match context.resolve(expression, |h| {
                    resolved
                        .get(h.index())
                        // An expression read before it is made: not typed, so left alone.
                        .ok_or(naga::proc::ResolveError::InvalidAccess {
                            expr: h,
                            indexed: false,
                        })
                }) {
                    Ok(resolution) => resolution,
                    // A program naga cannot type is left as it is (validation says why).
                    Err(_) => break,
                },
            };
            resolved.push(resolution);
        }
    }
    let mut functions: Vec<&mut naga::Function> = module_functions(module).collect();
    for (or, index, handle) in found {
        if let Expression::Binary { op, .. } = &mut functions[index].expressions[handle] {
            *op = match or {
                true => BinaryOperator::InclusiveOr,
                false => BinaryOperator::And,
            };
        }
    }
}

/// Switch cases marked to fall through whose code leaves the switch on every path (naga's
/// SPIR-V reader marks so a case that ends in an `if` whose branches both leave, as glslang
/// writes HLSL's `case A: case B: { if (..) return x; else return y; }` in an inlined
/// function, URP's full-screen debug views): they never reach the next case, and WGSL has no
/// way to write a case with code that falls through.
fn cases_that_leave(block: &mut naga::Block) {
    for statement in block.iter_mut() {
        match statement {
            Statement::Block(inner) => cases_that_leave(inner),
            Statement::If { accept, reject, .. } => {
                cases_that_leave(accept);
                cases_that_leave(reject);
            }
            Statement::Loop {
                body, continuing, ..
            } => {
                cases_that_leave(body);
                cases_that_leave(continuing);
            }
            Statement::Switch { cases, .. } => {
                for case in cases.iter_mut() {
                    cases_that_leave(&mut case.body);
                    if case.fall_through && leaves(&case.body) {
                        case.fall_through = false;
                    }
                }
            }
            _ => {}
        }
    }
}

/// Whether a block's code, run to its end, leaves the switch or loop around it (or the
/// function) on every path. A nested loop or switch counts as not leaving: a `break` there
/// leaves only it.
fn leaves(block: &naga::Block) -> bool {
    match block.last() {
        Some(
            Statement::Return { .. } | Statement::Kill | Statement::Break | Statement::Continue,
        ) => true,
        Some(Statement::Block(inner)) => leaves(inner),
        Some(Statement::If { accept, reject, .. }) => leaves(accept) && leaves(reject),
        _ => false,
    }
}

/// A texture variable's dimension.
pub(crate) fn texture_dim(
    name: &str,
    dim: naga::ImageDimension,
    arrayed: bool,
) -> Result<TextureDim> {
    use naga::ImageDimension as D;
    Ok(match (dim, arrayed) {
        (D::D2, false) => TextureDim::D2,
        (D::D2, true) => TextureDim::D2Array,
        (D::Cube, false) => TextureDim::Cube,
        (D::Cube, true) => TextureDim::CubeArray,
        (D::D3, false) => TextureDim::D3,
        _ => bail!("texture `{name}` ({dim:?}, arrayed: {arrayed}) is not supported"),
    })
}

/// The first vertex location of the extra channels (`TEXCOORD4..7`), which come from a second
/// vertex buffer.
pub const FIRST_EXTRA_LOCATION: u32 = 8;

/// The renderer's vertex location for an HLSL input semantic.
fn vertex_slot(semantic: &str) -> Option<u32> {
    let s = semantic.trim_end_matches('0');
    Some(match s {
        "POSITION" | "SV_POSITION" => 0,
        "NORMAL" => 1,
        "TANGENT" => 2,
        "COLOR" => 3,
        "TEXCOORD" => 4,
        "TEXCOORD1" => 5,
        "TEXCOORD2" => 6,
        "TEXCOORD3" => 7,
        "TEXCOORD4" => 8,
        "TEXCOORD5" => 9,
        "TEXCOORD6" => 10,
        "TEXCOORD7" => 11,
        _ => return None,
    })
}

/// A texture or sampler variable's texture property: `_MainTex.t` / `_MainTex.s` (a
/// `sampler2D`), `_MainTex` / `sampler_MainTex` (separate objects).
pub(crate) fn texture_property(name: &str, sampler: bool) -> Option<String> {
    if let Some(p) = name.strip_suffix(".t").or_else(|| name.strip_suffix(".s")) {
        return Some(p.to_string());
    }
    if sampler {
        return name
            .strip_prefix("sampler")
            .filter(|p| !p.is_empty())
            .map(str::to_string);
    }
    Some(name.to_string())
}

/// `uav_registers`: the UAV registers the fragment source declares, by buffer name;
/// `named_samplers`: how the device checks the samplers a program names, None where it samples
/// a texture through the texture's own sampler state (`GraphicsDevice::named_samplers`,
/// `samples_through_texture_state`); `opengl_shading_language`: the program
/// is drawn as OpenGL shading language (`Settings::opengl_shading_language`).
pub(crate) fn fit(
    vertex: &[u32],
    fragment: &[u32],
    uav_registers: &HashMap<String, u32>,
    uav_texture_formats: &[(u32, String)],
    clip: ClipSpace,
    named_samplers: Option<unbound_graphics::NamedSamplers>,
    opengl_shading_language: bool,
) -> Result<Compiled> {
    let own = |stage: &[u32]| match named_samplers {
        None => crate::samplers::own_samplers(stage),
        Some(_) => Ok(stage.to_vec()),
    };
    let (vertex, fragment) = if named_samplers.is_none() {
        let (v, f) = rayon::join(|| own(vertex), || own(fragment));
        (v?, f?)
    } else {
        (own(vertex)?, own(fragment)?)
    };
    // Drawn as OpenGL shading language, a texture the program still samples through several
    // samplers has a variable for each, the same in both stages (OpenGL's combined units).
    // Other backends bind textures and samplers apart: a texture is one binding whatever
    // samplers it is sampled through.
    let primary = match opengl_shading_language {
        true => {
            let mut pairs = crate::samplers::sampled_pairs(&vertex)?;
            pairs.extend(crate::samplers::sampled_pairs(&fragment)?);
            crate::samplers::primary_samplers(&pairs)
        }
        false => HashMap::new(),
    };
    let (v_parsed, f_parsed) = rayon::join(
        || -> Result<(Scanned, Module)> {
            let v = unify_int_signedness(&pad_array_elements(&align_uniform_members(
                &strip_relaxed_precision(&crate::samplers::one_sampler_per_texture(
                    &vertex, &primary,
                )?),
            )?)?)?;
            let vertex_scan = scan(&v, Stage::Vertex)?;
            let module = parse(&vertex_scan.words, clip).context("vertex program")?;
            Ok((vertex_scan, module))
        },
        || -> Result<Module> {
            let f = front_facing(&unify_int_signedness(&pad_array_elements(
                &align_uniform_members(&strip_relaxed_precision(
                    &crate::samplers::one_sampler_per_texture(&fragment, &primary)?,
                ))?,
            )?)?)?;
            let mut fragment_scan = scan(&f, Stage::Fragment)?;
            fragment_scan.words = fragment_position_w(&fragment_scan.words)?;
            parse(&fragment_scan.words, clip).context("fragment program")
        },
    );
    let (vertex_scan, mut vertex) = v_parsed?;
    let mut fragment = f_parsed?;
    pad_fragment_outputs(&mut fragment);
    if opengl_shading_language {
        loads_no_compared_texture(&vertex)?;
        loads_no_compared_texture(&fragment)?;
    }
    flat_integer_varyings(&mut vertex, naga::ShaderStage::Vertex);
    flat_integer_varyings(&mut fragment, naga::ShaderStage::Fragment);

    // Textures of both stages, bound alike: a slot for each property and kind ([`SlotKey`]).
    let mut names: BTreeSet<SlotKey> = BTreeSet::new();
    let mut dims: HashMap<SlotKey, TextureDim> = HashMap::new();
    let mut slots: HashMap<SlotKey, TextureSlot> = HashMap::new();
    // The further variables of textures sampled through several samplers: name and slot.
    let mut further: BTreeMap<String, SlotKey> = BTreeMap::new();
    for module in [&vertex, &fragment] {
        let used = sampled_through(module);
        for (_, g) in module.global_variables.iter() {
            if g.space != AddressSpace::Handle {
                continue;
            }
            if matches!(
                module.types[g.ty].inner,
                TypeInner::Image {
                    class: naga::ImageClass::Storage { .. },
                    ..
                }
            ) {
                continue;
            }
            let variable = g.name.clone().unwrap_or_default();
            let sampler = matches!(module.types[g.ty].inner, TypeInner::Sampler { .. });
            // A further variable of a texture is its texture's slot again.
            let name = match sampler {
                true => variable.as_str(),
                false => crate::samplers::variable_texture(&variable),
            };
            let property = slot_property(name, sampler).ok_or_else(|| {
                anyhow!("sampler `{name}` is neither a texture's nor an inline sampler state")
            })?;
            let key: SlotKey = (property, compares(&module.types[g.ty].inner));
            if !sampler && name != variable {
                further.insert(variable.clone(), key.clone());
            }
            let slot = slots.entry(key.clone()).or_default();
            slot.comparison = key.1;
            match module.types[g.ty].inner {
                TypeInner::Image {
                    dim,
                    arrayed,
                    class,
                } => {
                    let dimension = texture_dim(name, dim, arrayed)?;
                    let multisampled = matches!(
                        class,
                        naga::ImageClass::Sampled { multi: true, .. }
                            | naga::ImageClass::Depth { multi: true }
                    );
                    if multisampled && dimension != TextureDim::D2 {
                        bail!("multisampled texture `{name}` must be two-dimensional");
                    }
                    if dims.contains_key(&key) && slot.multisampled != multisampled {
                        bail!("texture `{name}` has different sample counts across stages");
                    }
                    slot.multisampled = multisampled;
                    dims.insert(key.clone(), dimension);
                    let sample = match class {
                        naga::ImageClass::Depth { .. } => SampleKind::Depth,
                        naga::ImageClass::Sampled {
                            kind: naga::ScalarKind::Sint,
                            ..
                        } => SampleKind::Sint,
                        naga::ImageClass::Sampled {
                            kind: naga::ScalarKind::Uint,
                            ..
                        } => SampleKind::Uint,
                        _ => SampleKind::Float,
                    };
                    // Both stages declare a texture alike.
                    if slot.sample == SampleKind::Float {
                        slot.sample = sample;
                    } else if sample != SampleKind::Float && sample != slot.sample {
                        bail!("texture `{}` is declared with different texel types", key.0);
                    }
                }
                TypeInner::Sampler { .. } => {
                    // A sampler the program declares and never samples through binds nothing.
                    slot.sampler |= used.contains(&variable);
                    // The device that refuses no wrongly spelt name reads it leniently.
                    let read = |n: &str| match named_samplers {
                        Some(rule) if !rule.refuses_misspelt_inline => {
                            InlineSampler::read_leniently(n)
                        }
                        _ => InlineSampler::from_name(n),
                    };
                    if key.0 == name {
                        slot.inline = read(name);
                    } else if !textures_named(module, &key.0) {
                        slot.inline = read(&key.0);
                    }
                }
                _ => {}
            }
            names.insert(key);
        }
    }
    match named_samplers {
        Some(rule) if rule.per_stage => {
            named_samplers_resolve(&[&vertex], rule)?;
            named_samplers_resolve(&[&fragment], rule)?;
        }
        Some(rule) => named_samplers_resolve(&[&vertex, &fragment], rule)?,
        None => {}
    }
    // A main texture that is compared too or has further variables is a slot of the
    // program's, like a typed one; so is one the program never samples through its own sampler
    // (only through another sampler, or only loaded): the renderer's main group would bind a
    // sampler nothing uses, which counts against the device's samplers of a stage.
    let main = (MAIN_TEXTURE.to_string(), false);
    let main_texture = dims.get(&main).copied().unwrap_or(TextureDim::D2) == TextureDim::D2
        && slots.get(&main).is_some_and(|slot| {
            slot.sample == SampleKind::Float && !slot.multisampled && slot.sampler
        })
        && !names.contains(&(MAIN_TEXTURE.to_string(), true))
        && !further.values().any(|key| key.0 == MAIN_TEXTURE)
        && names.remove(&main);
    let keys: Vec<SlotKey> = names.into_iter().collect();
    let slot_of = |key: &SlotKey| {
        keys.iter()
            .position(|k| k == key)
            .map(|k| k as u32)
            .ok_or_else(|| anyhow!("texture `{}`", key.0))
    };
    let texture_aliases = further
        .values()
        .map(slot_of)
        .collect::<Result<Vec<u32>>>()?;
    let further: Vec<String> = further.into_keys().collect();

    // Structured (and byte address) buffers of both stages, bound alike: read-only unless the
    // fragment program writes one (a vertex program cannot).
    let mut buffers: Vec<BufferSlot> = Vec::new();
    for (stage, module) in [("vertex", &vertex), ("fragment", &fragment)] {
        for (_, g) in module.global_variables.iter() {
            let AddressSpace::Storage { access } = g.space else {
                continue;
            };
            let name = block_name(module, g);
            let read_only = !access.contains(naga::StorageAccess::STORE);
            if !read_only && stage == "vertex" {
                bail!(
                    "buffer `{name}` is written by the vertex program, which wgpu does not allow"
                );
            }
            let register = (!read_only)
                .then(|| uav_registers.get(&name).copied())
                .flatten();
            match buffers.iter_mut().find(|b| b.name == name) {
                Some(b) => {
                    b.read_only &= read_only;
                    b.register = b.register.or(register);
                }
                None => buffers.push(BufferSlot {
                    name,
                    read_only,
                    register,
                }),
            }
        }
    }
    // Collect explicit fragment `RWTexture*` registers before auto-assigning unnumbered buffers
    // so an unnumbered buffer never collides with an explicit `RWTexture* : register(uN)`.
    let explicit_storage_texture_registers: std::collections::HashSet<u32> = fragment
        .global_variables
        .iter()
        .filter_map(|(_, g)| {
            if g.space == AddressSpace::Handle
                && matches!(
                    fragment.types[g.ty].inner,
                    TypeInner::Image {
                        class: naga::ImageClass::Storage { .. },
                        ..
                    }
                )
            {
                let name = g.name.as_deref().unwrap_or_default();
                uav_registers.get(name).copied()
            } else {
                None
            }
        })
        .collect();
    // A written buffer without a register takes the next free one after the render targets,
    // as FXC assigns it (measured: with one target, Unity binds the random write target at 1).
    let mut next = fragment_targets(&fragment);
    for k in 0..buffers.len() {
        // A hidden counter (`<name>@count`) is part of its buffer's UAV, with no register.
        if buffers[k].read_only
            || buffers[k].register.is_some()
            || buffers[k].name.ends_with("@count")
        {
            continue;
        }
        while buffers.iter().any(|b| b.register == Some(next))
            || explicit_storage_texture_registers.contains(&next)
        {
            next += 1;
        }
        buffers[k].register = Some(next);
    }
    for b in buffers.iter().filter(|b| !b.read_only) {
        if vertex.global_variables.iter().any(|(_, g)| {
            matches!(g.space, AddressSpace::Storage { .. }) && block_name(&vertex, g) == b.name
        }) {
            bail!(
                "buffer `{}` is written by the fragment program and read by the vertex program, which wgpu does not allow",
                b.name
            );
        }
    }

    // Storage textures (`RWTexture*`) of the fragment program (bound in group 3 after `buffers`).
    for (_, g) in vertex.global_variables.iter() {
        if g.space == AddressSpace::Handle
            && matches!(
                vertex.types[g.ty].inner,
                TypeInner::Image {
                    class: naga::ImageClass::Storage { .. },
                    ..
                }
            )
        {
            let name = g.name.clone().unwrap_or_default();
            bail!(
                "storage texture `{name}` is used by the vertex program, which wgpu does not allow"
            );
        }
    }
    let loaded_frag = crate::compute::loaded_images(&fragment);
    let mut storage_textures: Vec<StorageTextureSlot> = Vec::new();
    let frag_handles: Vec<_> = fragment.global_variables.iter().map(|(h, _)| h).collect();
    for h in frag_handles {
        let g = &fragment.global_variables[h];
        if g.space != AddressSpace::Handle {
            continue;
        }
        let TypeInner::Image {
            dim,
            arrayed,
            class: naga::ImageClass::Storage { format, .. },
        } = fragment.types[g.ty].inner
        else {
            continue;
        };
        let name = g.name.clone().unwrap_or_default();
        let tex_dim = texture_dim(&name, dim, arrayed)?;
        let register = match uav_registers.get(&name).copied() {
            Some(r) => r,
            None => {
                while buffers.iter().any(|b| b.register == Some(next))
                    || explicit_storage_texture_registers.contains(&next)
                    || storage_textures.iter().any(|t| t.register == next)
                {
                    next += 1;
                }
                let r = next;
                next += 1;
                r
            }
        };
        let new_format = uav_texture_formats
            .iter()
            .find(|(r, _)| *r == register)
            .and_then(|(_, f)| crate::compute::storage_format(f))
            .unwrap_or(format);
        let write_only = !loaded_frag.contains(&h);
        let access = if write_only {
            naga::StorageAccess::STORE
        } else {
            naga::StorageAccess::LOAD | naga::StorageAccess::STORE
        };
        let ty = fragment.types.insert(
            Type {
                name: None,
                inner: TypeInner::Image {
                    dim,
                    arrayed,
                    class: naga::ImageClass::Storage {
                        format: new_format,
                        access,
                    },
                },
            },
            Span::UNDEFINED,
        );
        fragment.global_variables[h].ty = ty;
        storage_textures.push(StorageTextureSlot {
            name,
            dim: tex_dim,
            format: format!("{new_format:?}"),
            write_only,
            register,
        });
    }
    if !storage_textures.is_empty() {
        crate::compute::reject_storage_texture_params(&fragment)?;
    }
    let texture_dims: Vec<TextureDim> = keys
        .iter()
        .map(|t| dims.get(t).copied().unwrap_or(TextureDim::D2))
        .collect();
    let texture_slots: Vec<TextureSlot> = keys
        .iter()
        .map(|t| slots.get(t).copied().unwrap_or_default())
        .collect();

    // The program's cbuffers packed into uniform bindings, laid out alike in both stages.
    let read_uniforms = read_uniform_names(&[&vertex, &fragment]);
    let layout = block_layout(&[&vertex, &fragment], Some(&read_uniforms));
    merge_blocks(&mut vertex, &layout)?;
    merge_blocks(&mut fragment, &layout)?;
    pad_member_gaps(&mut vertex)?;
    pad_member_gaps(&mut fragment)?;

    let vertex_uniforms = rebind(&mut vertex, &layout, &keys, &further, &buffers, &[])?;
    let fragment_uniforms = rebind(
        &mut fragment,
        &layout,
        &keys,
        &further,
        &buffers,
        &storage_textures,
    )?;
    let textures: Vec<String> = keys.into_iter().map(|(property, _)| property).collect();
    fit_vertex(&mut vertex, &vertex_scan.input_semantics, clip)?;
    let extra_vertex_inputs = vertex.entry_points.iter().any(|e| {
        e.function.arguments.iter().any(|a| {
            matches!(a.binding, Some(Binding::Location { location, .. }) if location >= FIRST_EXTRA_LOCATION)
        })
    });
    let vertex_inputs = vertex.entry_points.iter().any(|e| {
        e.function
            .arguments
            .iter()
            .any(|a| matches!(a.binding, Some(Binding::Location { .. })))
    });

    let mut uniforms = vertex_uniforms.clone();
    for u in &fragment_uniforms {
        match uniforms.iter().find(|v| v.name == u.name) {
            Some(v) if v.offset != u.offset => {
                bail!(
                    "uniform `{}` is at offset {} in the vertex program and {} in the fragment program",
                    u.name,
                    v.offset,
                    u.offset
                )
            }
            Some(_) => {}
            None => uniforms.push(u.clone()),
        }
    }
    for u in &mut uniforms {
        u.unread = !read_uniforms.contains(&u.name);
    }
    let uniform_size = [&vertex, &fragment]
        .iter()
        .filter_map(|m| uniform_block(m).map(|(_, span)| span))
        .max()
        .unwrap_or(0)
        .max(if layout.bases.len() > 1 {
            layout.size
        } else {
            0
        });
    // A program's only block is its binding, as large as either stage declares it.
    let uniform_bindings = match layout.bases.len() {
        0 => Vec::new(),
        1 => vec![crate::UniformBinding {
            offset: 0,
            size: uniform_size,
        }],
        _ => layout.bindings.clone(),
    };

    let (v_out, f_out) = rayon::join(
        || -> Result<(String, String)> {
            promote_readonly_const_locals(&mut vertex);
            name_deep_expressions(&mut vertex);
            order_types(&mut vertex);
            to_wgsl_with_entry(&vertex, naga::ShaderStage::Vertex).context("vertex program")
        },
        || -> Result<(String, String)> {
            promote_readonly_const_locals(&mut fragment);
            name_deep_expressions(&mut fragment);
            order_types(&mut fragment);
            to_wgsl_with_entry(&fragment, naga::ShaderStage::Fragment).context("fragment program")
        },
    );
    let (vertex_wgsl, vertex_entry) = v_out?;
    let (fragment_wgsl, fragment_entry) = f_out?;
    let fragment_without_depth = if fragment_wgsl.contains("frag_depth") {
        without_depth_output(&fragment_wgsl).ok().flatten()
    } else {
        None
    };
    Ok(Compiled {
        vertex: vertex_wgsl,
        fragment: fragment_wgsl,
        vertex_entry,
        fragment_entry,
        uniforms,
        instanced_properties: Vec::new(),
        mesh_instance_stride: Some(0),
        mesh_instance_uniform_scaling: false,
        mesh_instance_max_count: None,
        uniform_size,
        uniform_bindings,
        textures,
        texture_dims,
        main_texture,
        keywords: Vec::new(),
        texture_slots,
        texture_aliases,
        buffers,
        storage_textures,
        blocks: layout
            .bases
            .iter()
            .zip(&layout.spans)
            .map(|((name, offset), size)| crate::BlockRange {
                name: name.clone(),
                offset: *offset,
                size: *size,
            })
            .collect(),
        extra_vertex_inputs,
        vertex_inputs,
        framebuffer_fetch: 0,
        native_stages: None,
        native_fragment_outputs: 0,
        native_fragment_output_kinds: Vec::new(),
        fragment_without_depth,
    })
}

/// WGSL emission renames identifiers reserved by WGSL, including entry points named `array`.
/// Pipeline metadata must use the emitted name rather than the original HLSL pragma.
pub(crate) fn wgsl_entry(source: &str, stage: naga::ShaderStage) -> Result<String> {
    let module = naga::front::wgsl::parse_str(source)
        .map_err(|e| anyhow!("reading emitted WGSL: {}", e.emit_to_string(source)))?;
    module
        .entry_points
        .iter()
        .find(|e| e.stage == stage)
        .map(|e| e.name.clone())
        .ok_or_else(|| anyhow!("emitted WGSL has no {stage:?} entry point"))
}

/// The samplers a module samples through: the sampler variables its entry points reach. The
/// SPIR-V reader gives every function an expression of every global, and a sample redirected to
/// another sampler ([`crate::samplers::own_samplers`]) leaves its old sampler's load behind, so
/// what the functions merely mention is more: the module's compacted copy keeps what they use.
fn sampled_through(module: &Module) -> HashSet<String> {
    let mut used = module.clone();
    naga::compact::compact(&mut used, naga::compact::KeepUnused::No);
    used.global_variables
        .iter()
        .filter(|(_, g)| matches!(used.types[g.ty].inner, TypeInner::Sampler { .. }))
        .filter_map(|(_, g)| g.name.clone())
        .collect()
}

/// The global variables a module's functions read.
fn referenced(module: &Module) -> HashSet<Handle<naga::GlobalVariable>> {
    module
        .functions
        .iter()
        .map(|(_, f)| f)
        .chain(module.entry_points.iter().map(|e| &e.function))
        .flat_map(|f| f.expressions.iter())
        .filter_map(|(_, e)| match e {
            Expression::GlobalVariable(g) => Some(*g),
            _ => None,
        })
        .collect()
}

/// Where a program samples through the samplers it names, each sampler `stages` use is one of a
/// texture they use, or an inline state: the Vulkan Editor (both stages together) and the
/// Metal one (each stage alone) refuse a program with any other, in these words
/// (tests/projects/samplerstates `Shapes`, where the program declares the sampler's texture
/// and does not use it, and `Used*`, where it uses it); a wrongly spelt inline state is refused
/// where `rule` says so (Vulkan).
fn named_samplers_resolve(stages: &[&Module], rule: unbound_graphics::NamedSamplers) -> Result<()> {
    let used: Vec<(&Module, HashSet<Handle<naga::GlobalVariable>>)> =
        stages.iter().map(|m| (*m, referenced(m))).collect();
    let variables = |sampler: bool| {
        used.iter().flat_map(move |(module, used)| {
            module
                .global_variables
                .iter()
                .filter(move |(h, g)| {
                    used.contains(h)
                        && g.space == AddressSpace::Handle
                        && sampler == matches!(module.types[g.ty].inner, TypeInner::Sampler { .. })
                })
                .filter_map(|(_, g)| g.name.as_deref())
        })
    };
    let textures: HashSet<String> = variables(false)
        .filter_map(|name| texture_property(crate::samplers::variable_texture(name), false))
        .collect();
    for name in variables(true) {
        if texture_property(name, true).is_some_and(|p| textures.contains(&p)) {
            continue;
        }
        // The Editor names a sampler in lower case, and one that does not start with
        // `sampler` with that word before it.
        let lower = name.to_ascii_lowercase();
        let named = match lower.starts_with("sampler") {
            true => lower,
            false => format!("sampler{lower}"),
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
    Ok(())
}

/// Whether a module has a texture (image) variable for a property.
fn textures_named(module: &Module, property: &str) -> bool {
    module.global_variables.iter().any(|(_, g)| {
        matches!(module.types[g.ty].inner, TypeInner::Image { .. })
            && g.name
                .as_deref()
                .and_then(|n| texture_property(n, false))
                .as_deref()
                == Some(property)
    })
}

/// A texture slot of a program: its texture property (or inline sampler's name), and whether
/// it is the property's comparing one. A texture a program samples with and without
/// comparisons is a slot of each kind, as glslang declares it a variable of each: the depth
/// texture with the sampler its comparisons go through, and the texture as its other samples
/// read it with their sampler.
type SlotKey = (String, bool);

/// Whether a texture or sampler variable of this type is of its property's comparing slot: a
/// depth texture (one sampled with comparisons), a comparison sampler.
fn compares(ty: &TypeInner) -> bool {
    matches!(
        ty,
        TypeInner::Image {
            class: naga::ImageClass::Depth { .. },
            ..
        } | TypeInner::Sampler { comparison: true }
    )
}

/// A texture or sampler variable's slot: its texture property, or (a sampler named like no
/// texture's, such as `my_point_clamp_sampler`) its own name when it spells an inline state.
fn slot_property(name: &str, sampler: bool) -> Option<String> {
    match texture_property(name, sampler) {
        Some(p) => Some(p),
        // A wrongly spelt state is a slot too: only the devices that read the name refuse it
        // ([`named_samplers_resolve`]).
        None if sampler && InlineSampler::parse(name) != Ok(None) => Some(name.to_string()),
        None => None,
    }
}

/// The program's uniform blocks (cbuffers) by name: each one's offset in the draw's uniform
/// data (each 16-byte aligned), in the order the vertex then the fragment program declare them,
/// except that blocks given standalone bindings follow the others ([`binding_layout`]), and the
/// uniform bindings they are packed into.
struct BlockLayout {
    bases: Vec<(String, u32)>,
    /// Each block's size, by `bases` index.
    spans: Vec<u32>,
    /// Each block's binding, by `bases` index.
    binding_of: Vec<usize>,
    bindings: Vec<crate::UniformBinding>,
    size: u32,
}

impl BlockLayout {
    /// The binding a uniform block variable (named after its cbuffer) is packed into.
    fn binding(&self, block: &str) -> Option<usize> {
        let k = self.bases.iter().position(|(n, _)| n == block)?;
        Some(self.binding_of[k])
    }
}

/// The name of the merged variable of uniform binding `k` ([`merge_blocks`]).
fn binding_variable(k: usize) -> String {
    match k {
        0 => "UnboundUniforms".to_string(),
        k => format!("UnboundUniforms{k}"),
    }
}

fn block_name(module: &Module, g: &naga::GlobalVariable) -> String {
    // glslang's cbuffer variables are anonymous; their struct type has the cbuffer's name.
    g.name
        .clone()
        .filter(|n| !n.is_empty())
        .or_else(|| module.types[g.ty].name.clone())
        .unwrap_or_default()
}

/// Collects the names of uniform struct members actually read by any stage in `modules`.
///
/// Walks only functions reachable from entry points and expressions reachable from non-`Emit`
/// statements, avoiding cloning and compacting each module. Any uniform global referenced outside
/// a direct `AccessIndex` (such as a whole-block load, dynamic `Access`, or passing the block
/// pointer to a call) conservatively marks all of its struct's members as read.
fn read_uniform_names(modules: &[&Module]) -> HashSet<String> {
    fn collect_block_roots(
        block: &naga::Block,
        roots: &mut Vec<Handle<Expression>>,
        calls: &mut Vec<Handle<naga::Function>>,
        hit_ray_pipeline: &mut bool,
    ) {
        for stmt in block.iter() {
            match stmt {
                naga::Statement::Block(b) => {
                    collect_block_roots(b, roots, calls, hit_ray_pipeline);
                }
                naga::Statement::If {
                    condition,
                    accept,
                    reject,
                } => {
                    roots.push(*condition);
                    collect_block_roots(accept, roots, calls, hit_ray_pipeline);
                    collect_block_roots(reject, roots, calls, hit_ray_pipeline);
                }
                naga::Statement::Switch { selector, cases } => {
                    roots.push(*selector);
                    for c in cases {
                        collect_block_roots(&c.body, roots, calls, hit_ray_pipeline);
                    }
                }
                naga::Statement::Loop {
                    body,
                    continuing,
                    break_if,
                } => {
                    collect_block_roots(body, roots, calls, hit_ray_pipeline);
                    collect_block_roots(continuing, roots, calls, hit_ray_pipeline);
                    if let Some(b) = break_if {
                        roots.push(*b);
                    }
                }
                naga::Statement::Return { value } => {
                    if let Some(v) = value {
                        roots.push(*v);
                    }
                }
                naga::Statement::Store { pointer, value } => {
                    roots.push(*pointer);
                    roots.push(*value);
                }
                naga::Statement::ImageStore {
                    image,
                    coordinate,
                    array_index,
                    value,
                } => {
                    roots.push(*image);
                    roots.push(*coordinate);
                    if let Some(a) = array_index {
                        roots.push(*a);
                    }
                    roots.push(*value);
                }
                naga::Statement::Call {
                    function,
                    arguments,
                    ..
                } => {
                    calls.push(*function);
                    roots.extend_from_slice(arguments);
                }
                naga::Statement::Atomic {
                    pointer,
                    value,
                    fun,
                    ..
                } => {
                    roots.push(*pointer);
                    roots.push(*value);
                    if let naga::AtomicFunction::Exchange { compare: Some(cmp) } = fun {
                        roots.push(*cmp);
                    }
                }
                naga::Statement::WorkGroupUniformLoad { pointer, .. } => roots.push(*pointer),
                naga::Statement::RayQuery { query, fun } => {
                    roots.push(*query);
                    if let naga::RayQueryFunction::Initialize {
                        acceleration_structure,
                        descriptor,
                    } = fun
                    {
                        roots.push(*acceleration_structure);
                        roots.push(*descriptor);
                    }
                }
                naga::Statement::SubgroupBallot { predicate, .. } => {
                    if let Some(p) = predicate {
                        roots.push(*p);
                    }
                }
                naga::Statement::SubgroupCollectiveOperation { argument, .. } => {
                    roots.push(*argument);
                }
                naga::Statement::SubgroupGather { argument, mode, .. } => {
                    roots.push(*argument);
                    match mode {
                        naga::GatherMode::BroadcastFirst => {}
                        naga::GatherMode::Broadcast(i)
                        | naga::GatherMode::Shuffle(i)
                        | naga::GatherMode::ShuffleDown(i)
                        | naga::GatherMode::ShuffleUp(i)
                        | naga::GatherMode::ShuffleXor(i)
                        | naga::GatherMode::QuadBroadcast(i) => roots.push(*i),
                        naga::GatherMode::QuadSwap(_) => {}
                    }
                }
                naga::Statement::ImageAtomic {
                    image,
                    coordinate,
                    array_index,
                    value,
                    fun,
                } => {
                    roots.push(*image);
                    roots.push(*coordinate);
                    if let Some(a) = array_index {
                        roots.push(*a);
                    }
                    roots.push(*value);
                    if let naga::AtomicFunction::Exchange { compare: Some(cmp) } = fun {
                        roots.push(*cmp);
                    }
                }
                naga::Statement::RayPipelineFunction(_) => {
                    *hit_ray_pipeline = true;
                }
                naga::Statement::CooperativeStore { target, data } => {
                    roots.push(*target);
                    roots.push(data.pointer);
                    roots.push(data.stride);
                }
                naga::Statement::Emit(_)
                | naga::Statement::Break
                | naga::Statement::Continue
                | naga::Statement::Kill
                | naga::Statement::ControlBarrier(_)
                | naga::Statement::MemoryBarrier(_) => {}
            }
        }
    }

    fn visit_non_field_access_children(expr: &Expression, mut f: impl FnMut(Handle<Expression>)) {
        match expr {
            Expression::Access { base, index } => {
                f(*base);
                f(*index);
            }
            Expression::AccessIndex { base, .. } => f(*base),
            Expression::Splat { value, .. } => f(*value),
            Expression::Swizzle { vector, .. } => f(*vector),
            Expression::Compose { components, .. } => {
                for &c in components {
                    f(c);
                }
            }
            Expression::Load { pointer } => f(*pointer),
            Expression::ImageSample {
                image,
                sampler,
                coordinate,
                array_index,
                level,
                depth_ref,
                ..
            } => {
                f(*image);
                f(*sampler);
                f(*coordinate);
                if let Some(a) = array_index {
                    f(*a);
                }
                match level {
                    naga::SampleLevel::Auto | naga::SampleLevel::Zero => {}
                    naga::SampleLevel::Exact(e) | naga::SampleLevel::Bias(e) => f(*e),
                    naga::SampleLevel::Gradient { x, y } => {
                        f(*x);
                        f(*y);
                    }
                }
                if let Some(d) = depth_ref {
                    f(*d);
                }
            }
            Expression::ImageLoad {
                image,
                coordinate,
                array_index,
                sample,
                level,
            } => {
                f(*image);
                f(*coordinate);
                if let Some(a) = array_index {
                    f(*a);
                }
                if let Some(s) = sample {
                    f(*s);
                }
                if let Some(l) = level {
                    f(*l);
                }
            }
            Expression::ImageQuery { image, query } => {
                f(*image);
                if let naga::ImageQuery::Size { level: Some(l) } = query {
                    f(*l);
                }
            }
            Expression::Unary { expr, .. } => f(*expr),
            Expression::Binary { left, right, .. } => {
                f(*left);
                f(*right);
            }
            Expression::Select {
                condition,
                accept,
                reject,
            } => {
                f(*condition);
                f(*accept);
                f(*reject);
            }
            Expression::Derivative { expr, .. } => f(*expr),
            Expression::Relational { argument, .. } => f(*argument),
            Expression::Math {
                arg,
                arg1,
                arg2,
                arg3,
                ..
            } => {
                f(*arg);
                if let Some(a) = arg1 {
                    f(*a);
                }
                if let Some(a) = arg2 {
                    f(*a);
                }
                if let Some(a) = arg3 {
                    f(*a);
                }
            }
            Expression::As { expr, .. } => f(*expr),
            Expression::ArrayLength(e) => f(*e),
            Expression::RayQueryGetIntersection { query, .. }
            | Expression::RayQueryVertexPositions { query, .. } => f(*query),
            Expression::CooperativeLoad { data, .. } => {
                f(data.pointer);
                f(data.stride);
            }
            Expression::CooperativeMultiplyAdd { a, b, c } => {
                f(*a);
                f(*b);
                f(*c);
            }
            Expression::RayQueryProceedResult
            | Expression::Literal(_)
            | Expression::Constant(_)
            | Expression::Override(_)
            | Expression::ZeroValue(_)
            | Expression::FunctionArgument(_)
            | Expression::GlobalVariable(_)
            | Expression::LocalVariable(_)
            | Expression::CallResult(_)
            | Expression::AtomicResult { .. }
            | Expression::WorkGroupUniformLoadResult { .. }
            | Expression::SubgroupOperationResult { .. }
            | Expression::SubgroupBallotResult => {}
        }
    }

    let mut read_names: HashSet<String> = HashSet::new();
    for &module in modules {
        let mut member_reads: HashMap<Handle<naga::GlobalVariable>, HashSet<u32>> = HashMap::new();
        let mut all_read: HashSet<Handle<naga::GlobalVariable>> = HashSet::new();
        let mut worklist: Vec<Handle<Expression>> = Vec::new();
        let mut expr_seen: Vec<bool> = Vec::new();

        let mut scan_func = |func: &naga::Function, out_calls: &mut Vec<Handle<naga::Function>>| {
            worklist.clear();
            for (_, local) in func.local_variables.iter() {
                if let Some(init) = local.init {
                    worklist.push(init);
                }
            }
            let mut hit_ray = false;
            collect_block_roots(&func.body, &mut worklist, out_calls, &mut hit_ray);
            if hit_ray {
                for (_, expr) in func.expressions.iter() {
                    if let Expression::GlobalVariable(g) = *expr
                        && module.global_variables[g].space == AddressSpace::Uniform
                    {
                        all_read.insert(g);
                    }
                }
            }
            let has_uniform_global = func.expressions.iter().any(|(_, expr)| {
                matches!(
                    *expr,
                    Expression::GlobalVariable(g)
                        if module.global_variables[g].space == AddressSpace::Uniform
                )
            });
            if !has_uniform_global {
                return;
            }
            expr_seen.clear();
            expr_seen.resize(func.expressions.len(), false);
            while let Some(eh) = worklist.pop() {
                let idx = eh.index();
                if expr_seen[idx] {
                    continue;
                }
                expr_seen[idx] = true;
                match &func.expressions[eh] {
                    Expression::GlobalVariable(g)
                        if module.global_variables[*g].space == AddressSpace::Uniform =>
                    {
                        all_read.insert(*g);
                    }
                    Expression::AccessIndex { base, index } => {
                        if let Expression::GlobalVariable(g) = func.expressions[*base]
                            && module.global_variables[g].space == AddressSpace::Uniform
                        {
                            member_reads.entry(g).or_default().insert(*index);
                        } else if !expr_seen[base.index()] {
                            worklist.push(*base);
                        }
                    }
                    other => {
                        visit_non_field_access_children(other, |child| {
                            if !expr_seen[child.index()] {
                                worklist.push(child);
                            }
                        });
                    }
                }
            }
        };

        let mut pending_calls: Vec<Handle<naga::Function>> = Vec::new();
        let mut visited_funcs = vec![false; module.functions.len()];
        for ep in &module.entry_points {
            scan_func(&ep.function, &mut pending_calls);
        }
        let mut cursor = 0usize;
        while cursor < pending_calls.len() {
            let fh = pending_calls[cursor];
            cursor += 1;
            if visited_funcs[fh.index()] {
                continue;
            }
            visited_funcs[fh.index()] = true;
            scan_func(&module.functions[fh], &mut pending_calls);
        }

        let insert_member = |module: &Module,
                             is_instancing_block: bool,
                             m: &naga::StructMember,
                             read_names: &mut HashSet<String>| {
            if let Some(name) = &m.name {
                read_names.insert(name.clone());
            }
            if is_instancing_block
                && let TypeInner::Array { base, .. } = &module.types[m.ty].inner
                && let TypeInner::Struct {
                    members: fields, ..
                } = &module.types[*base].inner
            {
                for f in fields {
                    if let Some(fname) = &f.name
                        && !fname.starts_with("unbound_pad")
                    {
                        read_names.insert(fname.clone());
                    }
                }
            }
        };
        for (g_handle, g) in module.global_variables.iter() {
            if g.space != AddressSpace::Uniform {
                continue;
            }
            let TypeInner::Struct { members, .. } = &module.types[g.ty].inner else {
                continue;
            };
            let is_instancing_block = block_name(module, g).starts_with("UnityInstancing_");
            if all_read.contains(&g_handle) {
                for m in members {
                    insert_member(module, is_instancing_block, m, &mut read_names);
                }
            } else if let Some(indices) = member_reads.get(&g_handle) {
                for &idx in indices {
                    if let Some(m) = members.get(idx as usize) {
                        insert_member(module, is_instancing_block, m, &mut read_names);
                    }
                }
            }
        }
    }
    read_names
}

/// Whether a cbuffer holds per-draw or per-material uniforms (as opposed to pass-wide/global
/// state) and should be packed separately from shared global cbuffers when within budget.
fn is_per_draw_block(
    name: &str,
    members: &[naga::StructMember],
    read_uniforms: Option<&HashSet<String>>,
) -> bool {
    let name = crate::scopes::canonical_cbuffer_name(name);
    name == "UnityPerDraw"
        || name == "UnityPerMaterial"
        || name == "PerInstance"
        || name == "UnityDrawCallInfo"
        || name.starts_with("UnityInstancing_")
        || name == "UnityInstancingDOTS_InstanceVisibility"
        || name == "unity_DOTSInstanceData"
        || name.starts_with("UnityDOTSInstancing_")
        || members.iter().any(|m| {
            let Some(member_name) = m.name.as_deref() else {
                return false;
            };
            if read_uniforms.is_some_and(|used| !used.contains(member_name)) {
                return false;
            }
            matches!(
                member_name,
                "unity_ObjectToWorld"
                    | "unity_WorldToObject"
                    | "glstate_matrix_modelview0"
                    | "glstate_matrix_transpose_modelview0"
                    | "glstate_matrix_invtrans_modelview0"
                    | "unity_WorldTransformParams"
                    | "unity_LODFade"
                    | "unity_LightData"
                    | "unity_ProbesOcclusion"
                    | "unity_RenderingLayer"
                    | "_GizmoBatchColor"
                    | "unity_SpriteColor"
                    | "_TextureSampleAdd"
            )
        })
}

fn block_layout(modules: &[&Module], read_uniforms: Option<&HashSet<String>>) -> BlockLayout {
    let mut blocks: Vec<(String, u32, bool)> = Vec::new();
    for module in modules {
        for (_, g) in module.global_variables.iter() {
            if g.space != AddressSpace::Uniform {
                continue;
            }
            let TypeInner::Struct { members, span } = &module.types[g.ty].inner else {
                continue;
            };
            let name = block_name(module, g);
            let per_draw = is_per_draw_block(&name, members, read_uniforms);
            if let Some(existing) = blocks.iter_mut().find(|(n, _, _)| *n == name) {
                existing.2 |= per_draw;
            } else {
                blocks.push((name, *span, per_draw));
            }
        }
    }
    binding_layout(blocks)
}

/// Minimum size of a cbuffer given its own uniform binding when the split fits the binding budget:
/// large cbuffers (such as Forward+ tile/z-bin tables bound via `SetGlobalConstantBuffer`) then
/// avoid being merged with per-draw uniforms and can be shared across draws without copying.
const STANDALONE_CBUFFER_BYTES: u32 = 16384;

/// Minimum combined size of shared (non-per-draw) cbuffers before separating them from per-draw
/// cbuffers into their own uniform binding so the renderer can cache and reuse them across draws.
const SHARED_SPLIT_MIN_BYTES: u32 = 1024;

/// Maximum uniform bindings created by splitting per-draw, shared, and large standalone cbuffers.
/// Leaves room for the renderer's per-draw uniform within WebGPU's default 8 dynamic uniform
/// buffers per layout.
const MAX_SPLIT_BINDINGS: usize = 6;

/// Packs a program's cbuffers (name, size, and whether they hold per-draw/per-material state, in
/// declaration order) into uniform bindings, each at most [`crate::UNIFORM_BINDING_BYTES`] long:
/// Unity binds every cbuffer as a uniform buffer of its own, which a device limits to that size
/// (URP's Forward+ cbuffers together take more, its tile buffer alone that much), and to a handful
/// per stage, which a program's cbuffers can outnumber. Large cbuffers
/// ([`STANDALONE_CBUFFER_BYTES`] or more) get their own aligned binding, and non-per-draw cbuffers
/// totaling at least [`SHARED_SPLIT_MIN_BYTES`] are separated from per-draw cbuffers into their own
/// binding(s) when the split stays within [`MAX_SPLIT_BINDINGS`], so both bound constant buffers
/// and pass-wide globals can be shared across draws without repacking or copying them per draw. A
/// cbuffer otherwise starts the next binding when it does not fit the current one's rest; every
/// binding after the first starts [`crate::UNIFORM_BINDING_ALIGN`]-aligned. A program whose
/// cbuffers fit one binding without large standalone blocks or large shared globals keeps the
/// layout of a single block: each cbuffer 16-byte aligned after the one before. A cbuffer over the
/// size is a binding of its own, which the renderer refuses by name on a device that does not take
/// it.
fn binding_layout(blocks: Vec<(String, u32, bool)>) -> BlockLayout {
    fn pack_sequential(
        items: &[(String, u32)],
        bases: &mut Vec<(String, u32)>,
        spans: &mut Vec<u32>,
        binding_of: &mut Vec<usize>,
        bindings: &mut Vec<crate::UniformBinding>,
        size: &mut u32,
    ) {
        let first_binding = bindings.len();
        for (name, span) in items {
            let span = *span;
            let next = size.div_ceil(16) * 16;
            let has_current = bindings.len() > first_binding;
            let base = match bindings.last_mut() {
                Some(b)
                    if has_current && next + span - b.offset <= crate::UNIFORM_BINDING_BYTES =>
                {
                    next
                }
                _ => {
                    let base =
                        size.div_ceil(crate::UNIFORM_BINDING_ALIGN) * crate::UNIFORM_BINDING_ALIGN;
                    bindings.push(crate::UniformBinding {
                        offset: base,
                        size: 0,
                    });
                    base
                }
            };
            let binding = bindings.last_mut().unwrap();
            binding.size = (base + span - binding.offset).div_ceil(16) * 16;
            binding_of.push(bindings.len() - 1);
            bases.push((name.clone(), base));
            spans.push(span);
            *size = base + span;
        }
    }

    fn sequential_binding_count(items: &[(String, u32)]) -> usize {
        let mut count = 0usize;
        let mut binding_start = 0u32;
        let mut size = 0u32;
        for (_, span) in items {
            let next = size.div_ceil(16) * 16;
            let base = if count > 0 && next + *span - binding_start <= crate::UNIFORM_BINDING_BYTES
            {
                next
            } else {
                count += 1;
                let base =
                    size.div_ceil(crate::UNIFORM_BINDING_ALIGN) * crate::UNIFORM_BINDING_ALIGN;
                binding_start = base;
                base
            };
            size = base + *span;
        }
        count
    }

    let mut bases = Vec::with_capacity(blocks.len());
    let mut spans = Vec::with_capacity(blocks.len());
    let mut binding_of = Vec::with_capacity(blocks.len());
    let mut bindings: Vec<crate::UniformBinding> = Vec::new();
    let mut size = 0u32;

    let mut per_draw = Vec::new();
    let mut shared = Vec::new();
    let mut large = Vec::new();
    for (name, span, is_draw) in &blocks {
        if *span >= STANDALONE_CBUFFER_BYTES {
            large.push((name.clone(), *span));
        } else if *is_draw {
            per_draw.push((name.clone(), *span));
        } else {
            shared.push((name.clone(), *span));
        }
    }

    let shared_total: u32 = shared.iter().map(|(_, s)| *s).sum();
    let per_draw_bins = sequential_binding_count(&per_draw);
    let shared_bins = sequential_binding_count(&shared);
    let split_per_draw = !per_draw.is_empty()
        && !shared.is_empty()
        && shared_total >= SHARED_SPLIT_MIN_BYTES
        && per_draw_bins + shared_bins + large.len() <= MAX_SPLIT_BINDINGS;

    let pack_large = |large: Vec<(String, u32)>,
                      bases: &mut Vec<(String, u32)>,
                      spans: &mut Vec<u32>,
                      binding_of: &mut Vec<usize>,
                      bindings: &mut Vec<crate::UniformBinding>,
                      size: &mut u32| {
        for (name, span) in large {
            let base = size.div_ceil(crate::UNIFORM_BINDING_ALIGN) * crate::UNIFORM_BINDING_ALIGN;
            bindings.push(crate::UniformBinding {
                offset: base,
                size: span.div_ceil(16) * 16,
            });
            binding_of.push(bindings.len() - 1);
            bases.push((name, base));
            spans.push(span);
            *size = base + span;
        }
    };

    if split_per_draw {
        pack_sequential(
            &per_draw,
            &mut bases,
            &mut spans,
            &mut binding_of,
            &mut bindings,
            &mut size,
        );
        pack_sequential(
            &shared,
            &mut bases,
            &mut spans,
            &mut binding_of,
            &mut bindings,
            &mut size,
        );
        pack_large(
            large,
            &mut bases,
            &mut spans,
            &mut binding_of,
            &mut bindings,
            &mut size,
        );
    } else {
        let small: Vec<(String, u32)> = blocks
            .iter()
            .filter(|(_, span, _)| *span < STANDALONE_CBUFFER_BYTES)
            .map(|(n, s, _)| (n.clone(), *s))
            .collect();
        let small_bins = sequential_binding_count(&small);
        if blocks.len() >= 2 && !large.is_empty() && small_bins + large.len() <= MAX_SPLIT_BINDINGS
        {
            pack_sequential(
                &small,
                &mut bases,
                &mut spans,
                &mut binding_of,
                &mut bindings,
                &mut size,
            );
            pack_large(
                large,
                &mut bases,
                &mut spans,
                &mut binding_of,
                &mut bindings,
                &mut size,
            );
        } else {
            let flat: Vec<(String, u32)> = blocks.into_iter().map(|(n, s, _)| (n, s)).collect();
            pack_sequential(
                &flat,
                &mut bases,
                &mut spans,
                &mut binding_of,
                &mut bindings,
                &mut size,
            );
        }
    }

    BlockLayout {
        bases,
        spans,
        binding_of,
        bindings,
        size: size.div_ceil(16) * 16,
    }
}

/// Puts a module's uniform blocks into one per uniform binding at the layout's offsets (relative
/// to the binding's start): the first block's variable of each binding becomes the merged one
/// ([`binding_variable`]), member accesses of the others are redirected to it, and unused
/// variables are dropped.
fn merge_blocks(module: &mut Module, layout: &BlockLayout) -> Result<()> {
    let blocks: Vec<Handle<naga::GlobalVariable>> = module
        .global_variables
        .iter()
        .filter(|(_, g)| {
            g.space == AddressSpace::Uniform
                && matches!(module.types[g.ty].inner, TypeInner::Struct { .. })
        })
        .map(|(h, _)| h)
        .collect();
    // One block in the whole program stays as it is; else every block moves to its offset (also
    // a stage's only block, so both stages agree).
    if blocks.is_empty() || layout.bases.len() < 2 {
        return Ok(());
    }
    // A gap before a block (one the other stage has) is a padding member: WGSL cannot place a
    // member after an unexplained gap.
    let vec4 = module.types.insert(
        Type {
            name: None,
            inner: TypeInner::Vector {
                size: VectorSize::Quad,
                scalar: naga::Scalar::F32,
            },
        },
        Span::UNDEFINED,
    );
    // Each block's merged variable and the index of its first member there.
    let mut moved: HashMap<Handle<naga::GlobalVariable>, (Handle<naga::GlobalVariable>, u32)> =
        HashMap::new();
    for (k, binding) in layout.bindings.iter().enumerate() {
        let mut order: Vec<(u32, Handle<naga::GlobalVariable>)> = blocks
            .iter()
            .filter_map(|h| {
                let name = block_name(module, &module.global_variables[*h]);
                if layout.binding(&name) != Some(k) {
                    return None;
                }
                let (_, base) = layout.bases.iter().find(|(n, _)| *n == name)?;
                Some((base - binding.offset, *h))
            })
            .collect();
        if order.is_empty() {
            continue;
        }
        order.sort_by_key(|(base, _)| *base);
        let mut members = Vec::new();
        let mut end = 0u32;
        let merged = order[0].1;
        for (base, h) in &order {
            let TypeInner::Struct {
                members: block_members,
                span,
            } = module.types[module.global_variables[*h].ty].inner.clone()
            else {
                continue;
            };
            let pad_start = end.div_ceil(16) * 16;
            if *base > pad_start {
                let count = (base - pad_start) / 16;
                let array = module.types.insert(
                    Type {
                        name: None,
                        inner: TypeInner::Array {
                            base: vec4,
                            size: naga::ArraySize::Constant(
                                std::num::NonZeroU32::new(count).unwrap(),
                            ),
                            stride: 16,
                        },
                    },
                    Span::UNDEFINED,
                );
                members.push(StructMember {
                    name: Some(format!("unbound_pad{}", members.len())),
                    ty: array,
                    binding: None,
                    offset: pad_start,
                });
            }
            end = base + span;
            moved.insert(*h, (merged, members.len() as u32));
            for m in block_members {
                members.push(StructMember {
                    name: m.name.clone(),
                    ty: m.ty,
                    binding: None,
                    offset: base + m.offset,
                });
            }
        }
        let name = binding_variable(k);
        let merged_ty = module.types.insert(
            Type {
                name: Some(name.clone()),
                inner: TypeInner::Struct {
                    members,
                    span: binding.size,
                },
            },
            Span::UNDEFINED,
        );
        module.global_variables[merged].ty = merged_ty;
        module.global_variables[merged].name = Some(name);
    }
    let redirect = |exprs: &mut naga::Arena<Expression>| -> Result<()> {
        // Member accesses: their index moves by the block's first member.
        let handles: Vec<Handle<Expression>> = exprs.iter().map(|(h, _)| h).collect();
        let mut bumps = Vec::new();
        for &e in &handles {
            if let Expression::AccessIndex { base, index } = exprs[e] {
                if let Expression::GlobalVariable(g) = exprs[base] {
                    if let Some((_, first)) = moved.get(&g) {
                        bumps.push((e, index + first));
                    }
                }
            }
        }
        for (e, index) in bumps {
            if let Expression::AccessIndex { index: i, .. } = &mut exprs[e] {
                *i = index;
            }
        }
        for &e in &handles {
            if let Expression::GlobalVariable(g) = &mut exprs[e] {
                if let Some((merged, _)) = moved.get(g) {
                    *g = *merged;
                }
            }
        }
        Ok(())
    };
    for (_, f) in module.functions.iter_mut() {
        redirect(&mut f.expressions)?;
    }
    for ep in module.entry_points.iter_mut() {
        redirect(&mut ep.function.expressions)?;
    }
    naga::compact::compact(module, naga::compact::KeepUnused::No);
    Ok(())
}

/// Fills the gaps between a uniform block's members with padding members: the WGSL writer gives
/// no offsets, so a member placed after a gap (a cbuffer array starts on a 16-byte register, after
/// a `float` that ends at 68) would be read back at its natural offset. Member accesses of the
/// block move to the members' new indices.
fn pad_member_gaps(module: &mut Module) -> Result<()> {
    let blocks: Vec<Handle<naga::GlobalVariable>> = module
        .global_variables
        .iter()
        .filter(|(_, g)| {
            g.space == AddressSpace::Uniform
                && matches!(module.types[g.ty].inner, TypeInner::Struct { .. })
        })
        .map(|(h, _)| h)
        .collect();
    let f32_ty = module.types.insert(
        Type {
            name: None,
            inner: TypeInner::Scalar(naga::Scalar::F32),
        },
        Span::UNDEFINED,
    );
    let vec4 = module.types.insert(
        Type {
            name: None,
            inner: TypeInner::Vector {
                size: VectorSize::Quad,
                scalar: naga::Scalar::F32,
            },
        },
        Span::UNDEFINED,
    );
    let mut layouter = naga::proc::Layouter::default();
    layouter
        .update(module.to_ctx())
        .map_err(|e| anyhow!("laying out the uniform block: {e}"))?;
    let mut renumbered: HashMap<Handle<naga::GlobalVariable>, Vec<u32>> = HashMap::new();
    for h in blocks {
        let ty = module.global_variables[h].ty;
        let TypeInner::Struct { members, span } = module.types[ty].inner.clone() else {
            continue;
        };
        let mut out: Vec<StructMember> = Vec::new();
        let mut indices = Vec::new();
        let mut end = 0u32;
        for m in members {
            let layout = layouter[m.ty];
            let natural = layout.alignment.round_up(end);
            if m.offset < natural {
                bail!(
                    "uniform `{}` at offset {} overlaps the member before it (ends at {})",
                    m.name.as_deref().unwrap_or("?"),
                    m.offset,
                    end
                );
            }
            let mut at = end;
            while at < m.offset {
                let left = m.offset - at;
                let (ty, size) = if at % 16 == 0 && left >= 16 {
                    let count = left / 16;
                    let array = module.types.insert(
                        Type {
                            name: None,
                            inner: TypeInner::Array {
                                base: vec4,
                                size: naga::ArraySize::Constant(
                                    std::num::NonZeroU32::new(count).unwrap(),
                                ),
                                stride: 16,
                            },
                        },
                        Span::UNDEFINED,
                    );
                    (array, count * 16)
                } else {
                    (f32_ty, 4)
                };
                out.push(StructMember {
                    name: Some(format!("unbound_pad{}", out.len())),
                    ty,
                    binding: None,
                    offset: at,
                });
                at += size;
            }
            indices.push(out.len() as u32);
            end = m.offset + layout.size;
            out.push(m);
        }
        if out.len() == indices.len() {
            continue;
        }
        module.types.replace(
            ty,
            Type {
                name: module.types[ty].name.clone(),
                inner: TypeInner::Struct { members: out, span },
            },
        );
        renumbered.insert(h, indices);
    }
    if renumbered.is_empty() {
        return Ok(());
    }
    let renumber = |exprs: &mut naga::Arena<Expression>| {
        let handles: Vec<Handle<Expression>> = exprs.iter().map(|(h, _)| h).collect();
        let mut moves = Vec::new();
        for &e in &handles {
            if let Expression::AccessIndex { base, index } = exprs[e]
                && let Expression::GlobalVariable(g) = exprs[base]
                && let Some(indices) = renumbered.get(&g)
            {
                moves.push((e, indices[index as usize]));
            }
        }
        for (e, index) in moves {
            if let Expression::AccessIndex { index: i, .. } = &mut exprs[e] {
                *i = index;
            }
        }
    };
    for (_, f) in module.functions.iter_mut() {
        renumber(&mut f.expressions);
    }
    for ep in module.entry_points.iter_mut() {
        renumber(&mut ep.function.expressions);
    }
    Ok(())
}

/// The uniform block's type handle and size.
fn uniform_block(module: &Module) -> Option<(Handle<Type>, u32)> {
    module
        .global_variables
        .iter()
        .find(|(_, g)| {
            g.space == AddressSpace::Uniform
                && g.binding
                    == Some(ResourceBinding {
                        group: 0,
                        binding: 0,
                    })
        })
        .and_then(|(_, g)| match &module.types[g.ty].inner {
            TypeInner::Struct { span, .. } => Some((g.ty, *span)),
            _ => None,
        })
}

/// The group-0 binding of uniform binding `k`: binding 1 is the renderer's per-draw uniform.
pub(crate) fn uniform_binding_slot(k: usize) -> u32 {
    if k == 0 { 0 } else { k as u32 + 1 }
}

/// The struct types of a module's group-0 uniform blocks, by binding.
fn uniform_blocks(module: &Module) -> impl Iterator<Item = Handle<Type>> + '_ {
    let mut blocks: Vec<(u32, Handle<Type>)> = module
        .global_variables
        .iter()
        .filter_map(
            |(_, g)| match (g.space, g.binding, &module.types[g.ty].inner) {
                (
                    AddressSpace::Uniform,
                    Some(ResourceBinding { group: 0, binding }),
                    TypeInner::Struct { .. },
                ) if binding != 1 => Some((binding, g.ty)),
                _ => None,
            },
        )
        .collect();
    blocks.sort_by_key(|(binding, _)| *binding);
    blocks.into_iter().map(|(_, ty)| ty)
}

/// Binds the uniform blocks and textures to the renderer's slots; returns the blocks' members, at
/// their offsets in the draw's uniform data.
fn rebind(
    module: &mut Module,
    layout: &BlockLayout,
    textures: &[SlotKey],
    further: &[String],
    buffers: &[BufferSlot],
    storage_textures: &[StorageTextureSlot],
) -> Result<Vec<Uniform>> {
    // Each uniform block variable and where its binding starts in the uniform data.
    let mut blocks = Vec::new();
    let handles: Vec<_> = module.global_variables.iter().map(|(h, _)| h).collect();
    for h in handles {
        let g = &module.global_variables[h];
        match g.space {
            AddressSpace::Uniform => {
                // A program's only block keeps its own name; merged ones are named by binding.
                let name = block_name(module, g);
                let k = match layout.bases.len() {
                    0 | 1 => 0,
                    _ => (0..layout.bindings.len())
                        .find(|&k| binding_variable(k) == name)
                        .ok_or_else(|| anyhow!("uniform block `{name}` is in no binding"))?,
                };
                blocks.push((h, layout.bindings.get(k).map_or(0, |b| b.offset)));
                module.global_variables[h].binding = Some(ResourceBinding {
                    group: 0,
                    binding: uniform_binding_slot(k),
                });
            }
            AddressSpace::Handle => {
                let name = g.name.clone().unwrap_or_default();
                if matches!(
                    module.types[g.ty].inner,
                    TypeInner::Image {
                        class: naga::ImageClass::Storage { .. },
                        ..
                    }
                ) {
                    let j = storage_textures
                        .iter()
                        .position(|t| t.name == name)
                        .ok_or_else(|| anyhow!("storage texture `{name}`"))?;
                    module.global_variables[h].binding = Some(ResourceBinding {
                        group: 3,
                        binding: (buffers.len() + j) as u32,
                    });
                    continue;
                }
                let sampler = match &module.types[g.ty].inner {
                    TypeInner::Sampler { .. } => true,
                    TypeInner::Image {
                        class: naga::ImageClass::Sampled { .. } | naga::ImageClass::Depth { .. },
                        ..
                    } => false,
                    other => {
                        bail!(
                            "texture `{name}` ({other:?}) is not supported: only sampled textures are"
                        )
                    }
                };
                let key: SlotKey = (
                    slot_property(&name, sampler).unwrap_or_default(),
                    compares(&module.types[g.ty].inner),
                );
                let binding = if let Some(j) = further.iter().position(|v| *v == name) {
                    // A further variable of a texture, after the slots.
                    ResourceBinding {
                        group: 1,
                        binding: (2 * textures.len() + j) as u32,
                    }
                } else if key.0 == MAIN_TEXTURE && !textures.contains(&key) {
                    ResourceBinding {
                        group: 2,
                        binding: sampler as u32,
                    }
                } else {
                    let k = textures
                        .iter()
                        .position(|t| *t == key)
                        .ok_or_else(|| anyhow!("texture `{}`", key.0))?
                        as u32;
                    ResourceBinding {
                        group: 1,
                        binding: 2 * k + sampler as u32,
                    }
                };
                module.global_variables[h].binding = Some(binding);
            }
            AddressSpace::Storage { .. } => {
                let name = block_name(module, g);
                let k = buffers
                    .iter()
                    .position(|b| b.name == name)
                    .ok_or_else(|| anyhow!("buffer `{name}`"))?;
                // A buffer both stages share is read-only in each when either only reads it.
                if buffers[k].read_only
                    && let AddressSpace::Storage { access } = &mut module.global_variables[h].space
                {
                    *access = naga::StorageAccess::LOAD;
                }
                module.global_variables[h].binding = Some(ResourceBinding {
                    group: 3,
                    binding: k as u32,
                });
            }
            _ => {}
        }
    }
    let mut uniforms = Vec::new();
    for (block, base) in blocks {
        let g = &module.global_variables[block];
        let ty = g.ty;
        let TypeInner::Struct { members, .. } = &module.types[ty].inner else {
            bail!("the uniform block is not a struct");
        };
        for m in members {
            let Some(name) = m.name.clone() else { continue };
            if name.starts_with("unbound_pad") {
                continue;
            }
            let abs_offset = base + m.offset;
            let in_instancing_block =
                layout
                    .bases
                    .iter()
                    .zip(layout.spans.iter())
                    .any(|((bname, bstart), &bspan)| {
                        bname.starts_with("UnityInstancing_")
                            && abs_offset >= *bstart
                            && abs_offset < *bstart + bspan
                    });
            if in_instancing_block
                && expand_instancing_struct_array(module, m.ty, abs_offset, &mut uniforms)
            {
                continue;
            }
            if let Some(u) = uniform(module, &name, m.ty, abs_offset) {
                uniforms.push(u);
            }
        }
    }
    Ok(uniforms)
}

fn expand_instancing_struct_array(
    module: &Module,
    ty: Handle<Type>,
    offset: u32,
    out: &mut Vec<Uniform>,
) -> bool {
    let TypeInner::Array {
        base: element,
        size: naga::ArraySize::Constant(count),
        stride,
    } = &module.types[ty].inner
    else {
        return false;
    };
    let TypeInner::Struct { members, .. } = &module.types[*element].inner else {
        return false;
    };
    let mut expanded = false;
    for field in members {
        let Some(fname) = &field.name else { continue };
        if fname.starts_with("unbound_pad") {
            continue;
        }
        if let Some(mut u) = uniform(module, fname, field.ty, offset + field.offset)
            && u.count == 1
        {
            u.count = count.get();
            u.stride = *stride;
            out.push(u);
            expanded = true;
        } else {
            // Preserve unsupported struct-array members (nested arrays/structs) as a 0x0 sentinel
            // so `GpuInstancingLayout` detects them and falls back to per-instance replay rather
            // than silently dropping the field.
            out.push(Uniform {
                name: fname.clone(),
                offset: offset + field.offset,
                scalar: Scalar::Float,
                rows: 0,
                columns: 0,
                count: count.get(),
                stride: *stride,
                unread: false,
            });
            expanded = true;
        }
    }
    expanded
}

pub(crate) fn uniform(
    module: &Module,
    name: &str,
    ty: Handle<Type>,
    offset: u32,
) -> Option<Uniform> {
    let scalar = |s: naga::Scalar| match s.kind {
        naga::ScalarKind::Float => Some(Scalar::Float),
        naga::ScalarKind::Sint => Some(Scalar::Int),
        naga::ScalarKind::Uint | naga::ScalarKind::Bool => Some(Scalar::Uint),
        _ => None,
    };
    let base = |inner: &TypeInner| -> Option<(Scalar, u32, u32)> {
        match *inner {
            TypeInner::Scalar(s) => Some((scalar(s)?, 1, 1)),
            TypeInner::Vector { size, scalar: s } => Some((scalar(s)?, size as u32, 1)),
            TypeInner::Matrix {
                columns,
                rows,
                scalar: s,
            } => Some((scalar(s)?, rows as u32, columns as u32)),
            _ => None,
        }
    };
    let name = name.to_string();
    match &module.types[ty].inner {
        TypeInner::Array {
            base: element,
            size: naga::ArraySize::Constant(count),
            stride,
        } => {
            // A padded element: its first member (see `pad_array_elements`).
            let element = match &module.types[*element].inner {
                TypeInner::Struct { members, .. } => members.first()?.ty,
                _ => *element,
            };
            let (scalar, rows, columns) = base(&module.types[element].inner)?;
            Some(Uniform {
                name,
                offset,
                scalar,
                rows,
                columns,
                count: count.get(),
                stride: *stride,
                unread: false,
            })
        }
        inner => {
            let (scalar, rows, columns) = base(inner)?;
            Some(Uniform {
                name,
                offset,
                scalar,
                rows,
                columns,
                count: 1,
                stride: 0,
                unread: false,
            })
        }
    }
}

/// Vertex inputs at the renderer's locations, the per-draw color applied, OpenGL's depth
/// remapped.
fn fit_vertex(
    module: &mut Module,
    semantics: &HashMap<u32, String>,
    clip: ClipSpace,
) -> Result<()> {
    let span = Span::UNDEFINED;
    let vec4 = module.types.insert(
        Type {
            name: None,
            inner: TypeInner::Vector {
                size: VectorSize::Quad,
                scalar: naga::Scalar::F32,
            },
        },
        span,
    );
    let mat4 = module.types.insert(
        Type {
            name: None,
            inner: TypeInner::Matrix {
                columns: VectorSize::Quad,
                rows: VectorSize::Quad,
                scalar: naga::Scalar::F32,
            },
        },
        span,
    );
    // The renderer's per-draw uniform, up to its color (see `Draw` in unity.wgsl).
    let member = |name: &str, ty, offset| StructMember {
        name: Some(name.into()),
        ty,
        binding: None,
        offset,
    };
    let draw_ty = module.types.insert(
        Type {
            name: Some("UnboundDraw".into()),
            inner: TypeInner::Struct {
                members: vec![
                    member("model", mat4, 0),
                    member("view", mat4, 64),
                    member("proj", mat4, 128),
                    member("color", vec4, 192),
                ],
                span: 208,
            },
        },
        span,
    );
    let draw = module.global_variables.append(
        naga::GlobalVariable {
            name: Some("unbound_draw".into()),
            space: AddressSpace::Uniform,
            binding: Some(ResourceBinding {
                group: 0,
                binding: 1,
            }),
            ty: draw_ty,
            init: None,
            memory_decorations: Default::default(),
        },
        span,
    );

    let [entry] = module.entry_points.as_mut_slice() else {
        bail!(
            "the vertex program has {} entry points",
            module.entry_points.len()
        );
    };
    let function = &mut entry.function;
    let mut color_argument = None;
    let mut used = HashMap::new();
    for (index, argument) in function.arguments.iter_mut().enumerate() {
        let Some(Binding::Location { location, .. }) = &mut argument.binding else {
            continue;
        };
        let semantic = semantics
            .get(location)
            .ok_or_else(|| anyhow!("vertex input at location {location} has no semantic"))?;
        let slot = vertex_slot(semantic)
            .ok_or_else(|| anyhow!("vertex input semantic {semantic} is not supported"))?;
        if let Some(other) = used.insert(slot, semantic.clone()) {
            bail!("vertex inputs {other} and {semantic} read the same data");
        }
        *location = slot;
        if slot == 3 {
            color_argument = Some((index as u32, argument.ty));
        }
    }

    // The color input times the draw's color, where the entry point stores it for the program.
    if let Some((index, ty)) = color_argument {
        let size = match module.types[ty].inner {
            TypeInner::Vector { size, .. } => size,
            _ => bail!("the COLOR input is not a vector"),
        };
        let argument = function
            .expressions
            .iter()
            .find(|(_, e)| matches!(e, Expression::FunctionArgument(i) if *i == index))
            .map(|(h, _)| h);
        if let Some(argument) = argument {
            let position = function
                .body
                .iter()
                .position(|s| matches!(s, Statement::Store { value, .. } if *value == argument));
            if let Some(position) = position {
                let e = &mut function.expressions;
                let global = e.append(Expression::GlobalVariable(draw), span);
                let access = e.append(
                    Expression::AccessIndex {
                        base: global,
                        index: 3,
                    },
                    span,
                );
                let load = e.append(Expression::Load { pointer: access }, span);
                let color = if size == VectorSize::Quad {
                    load
                } else {
                    use naga::SwizzleComponent::*;
                    e.append(
                        Expression::Swizzle {
                            size,
                            vector: load,
                            pattern: [X, Y, Z, W],
                        },
                        span,
                    )
                };
                let product = e.append(
                    Expression::Binary {
                        op: BinaryOperator::Multiply,
                        left: argument,
                        right: color,
                    },
                    span,
                );
                let emit = Statement::Emit(naga::Range::new_from_bounds(access, product));
                let Statement::Store { pointer, .. } = function.body[position].clone() else {
                    unreachable!()
                };
                function.body.splice(
                    position..position + 1,
                    naga::Block::from_vec(vec![
                        emit,
                        Statement::Store {
                            pointer,
                            value: product,
                        },
                    ]),
                );
            }
        }
    }

    if clip == ClipSpace::Renderer {
        return Ok(());
    }
    // Depth from OpenGL's [-w, w] to [0, w], right after naga's y flip (`p.y = -p.y`).
    let flip = function.body.iter().position(|s| {
        let Statement::Store { value, .. } = s else {
            return false;
        };
        matches!(
            function.expressions[*value],
            Expression::Unary {
                op: naga::UnaryOperator::Negate,
                ..
            }
        )
    });
    let Some(flip) = flip else {
        bail!("the vertex program writes no SV_POSITION");
    };
    let Statement::Store { pointer, .. } = function.body[flip].clone() else {
        unreachable!()
    };
    let Expression::AccessIndex {
        base: position,
        index: 1,
    } = function.expressions[pointer]
    else {
        bail!("unexpected SV_POSITION store");
    };
    let e = &mut function.expressions;
    let half = e.append(Expression::Literal(Literal::F32(0.5)), span);
    let z = e.append(
        Expression::AccessIndex {
            base: position,
            index: 2,
        },
        span,
    );
    let w = e.append(
        Expression::AccessIndex {
            base: position,
            index: 3,
        },
        span,
    );
    let z_value = e.append(Expression::Load { pointer: z }, span);
    let w_value = e.append(Expression::Load { pointer: w }, span);
    let z_half = e.append(
        Expression::Binary {
            op: BinaryOperator::Multiply,
            left: z_value,
            right: half,
        },
        span,
    );
    let w_half = e.append(
        Expression::Binary {
            op: BinaryOperator::Multiply,
            left: w_value,
            right: half,
        },
        span,
    );
    let sum = e.append(
        Expression::Binary {
            op: BinaryOperator::Add,
            left: z_half,
            right: w_half,
        },
        span,
    );
    function.body.splice(
        flip + 1..flip + 1,
        naga::Block::from_vec(vec![
            Statement::Emit(naga::Range::new_from_bounds(z, sum)),
            Statement::Store {
                pointer: z,
                value: sum,
            },
        ]),
    );
    Ok(())
}

/// Promotes read-only constant-array local variables into deduplicated named module constants.
///
/// Unoptimized HLSL-to-SPIR-V emits a separate function-scope `OpVariable` and `OpStore` of the
/// entire `OpConstantComposite` for every inlined lookup of a `static const` array (for example
/// URP's `DebugMipmapStreaming.hlsl` 30x32 legend table in `FinalPost (DEBUG_DISPLAY)`). Leaving
/// those copies as local `var`s causes Metal's MSL backend to allocate dozens of multi-kilobyte
/// `thread` stack arrays inside one fragment function, exceeding Apple Silicon AGX stack space.
/// Named module `const` arrays lower to Metal's read-only `constant` address space with zero
/// stack footprint.
pub(crate) fn promote_readonly_const_locals(module: &mut Module) {
    let mut const_by_key: HashMap<(Handle<Type>, Handle<Expression>), Handle<naga::Constant>> =
        HashMap::new();
    let mut existing_names: HashSet<String> = HashSet::new();
    for (handle, constant) in module.constants.iter() {
        if let Some(name) = &constant.name {
            existing_names.insert(name.clone());
            const_by_key
                .entry((constant.ty, constant.init))
                .or_insert(handle);
        }
    }
    let mut next_const_id: usize = 0;

    let mut promote_fn = |function: &mut naga::Function,
                          types: &naga::UniqueArena<Type>,
                          constants: &mut naga::Arena<naga::Constant>| {
        // Step 1: Identify candidate constant-sized array local variables.
        let mut eligible: HashSet<Handle<naga::LocalVariable>> = HashSet::new();
        for (lv_handle, lv) in function.local_variables.iter() {
            if matches!(
                types[lv.ty].inner,
                TypeInner::Array {
                    size: naga::ArraySize::Constant(_),
                    ..
                }
            ) {
                eligible.insert(lv_handle);
            }
        }
        if eligible.is_empty() {
            return;
        }

        // Step 2: Trace pointer roots through Access/AccessIndex chains and disqualify any local
        // whose pointer escapes into anything other than Access/AccessIndex/Load.
        let expr_len = function.expressions.len();
        let mut ptr_root: Vec<Option<Handle<naga::LocalVariable>>> = vec![None; expr_len];
        for (handle, expr) in function.expressions.iter() {
            let root = match *expr {
                Expression::LocalVariable(lv) if eligible.contains(&lv) => Some(lv),
                Expression::Access { base, .. } | Expression::AccessIndex { base, .. } => {
                    ptr_root[base.index()]
                }
                _ => None,
            };
            ptr_root[handle.index()] = root;
        }

        let mut disqualified: HashSet<Handle<naga::LocalVariable>> = HashSet::new();
        let mut check_non_ptr_operand = |h: Handle<Expression>| {
            if let Some(lv) = ptr_root[h.index()] {
                disqualified.insert(lv);
            }
        };
        for (_, expr) in function.expressions.iter() {
            match *expr {
                Expression::LocalVariable(_) => {}
                Expression::Access { base: _, index } => check_non_ptr_operand(index),
                Expression::AccessIndex { .. } => {}
                Expression::Load { .. } => {}
                Expression::Compose { ref components, .. } => {
                    for &c in components {
                        check_non_ptr_operand(c);
                    }
                }
                Expression::Splat { value, .. } => check_non_ptr_operand(value),
                Expression::Swizzle { vector, .. } => check_non_ptr_operand(vector),
                Expression::ImageSample {
                    image,
                    sampler,
                    coordinate,
                    array_index,
                    offset,
                    level,
                    depth_ref,
                    ..
                } => {
                    check_non_ptr_operand(image);
                    check_non_ptr_operand(sampler);
                    check_non_ptr_operand(coordinate);
                    if let Some(a) = array_index {
                        check_non_ptr_operand(a);
                    }
                    if let Some(o) = offset {
                        check_non_ptr_operand(o);
                    }
                    match level {
                        naga::SampleLevel::Exact(e) | naga::SampleLevel::Bias(e) => {
                            check_non_ptr_operand(e);
                        }
                        naga::SampleLevel::Gradient { x, y } => {
                            check_non_ptr_operand(x);
                            check_non_ptr_operand(y);
                        }
                        naga::SampleLevel::Auto | naga::SampleLevel::Zero => {}
                    }
                    if let Some(d) = depth_ref {
                        check_non_ptr_operand(d);
                    }
                }
                Expression::ImageLoad {
                    image,
                    coordinate,
                    array_index,
                    sample,
                    level,
                } => {
                    check_non_ptr_operand(image);
                    check_non_ptr_operand(coordinate);
                    if let Some(a) = array_index {
                        check_non_ptr_operand(a);
                    }
                    if let Some(s) = sample {
                        check_non_ptr_operand(s);
                    }
                    if let Some(l) = level {
                        check_non_ptr_operand(l);
                    }
                }
                Expression::ImageQuery { image, query } => {
                    check_non_ptr_operand(image);
                    if let naga::ImageQuery::Size { level: Some(l) } = query {
                        check_non_ptr_operand(l);
                    }
                }
                Expression::Unary { expr, .. }
                | Expression::As { expr, .. }
                | Expression::Derivative { expr, .. }
                | Expression::Relational { argument: expr, .. }
                | Expression::ArrayLength(expr) => check_non_ptr_operand(expr),
                Expression::Binary { left, right, .. } => {
                    check_non_ptr_operand(left);
                    check_non_ptr_operand(right);
                }
                Expression::Select {
                    condition,
                    accept,
                    reject,
                } => {
                    check_non_ptr_operand(condition);
                    check_non_ptr_operand(accept);
                    check_non_ptr_operand(reject);
                }
                Expression::Math {
                    arg,
                    arg1,
                    arg2,
                    arg3,
                    ..
                } => {
                    check_non_ptr_operand(arg);
                    if let Some(a) = arg1 {
                        check_non_ptr_operand(a);
                    }
                    if let Some(a) = arg2 {
                        check_non_ptr_operand(a);
                    }
                    if let Some(a) = arg3 {
                        check_non_ptr_operand(a);
                    }
                }
                Expression::AtomicResult { .. }
                | Expression::WorkGroupUniformLoadResult { .. }
                | Expression::CallResult(_)
                | Expression::SubgroupOperationResult { .. }
                | Expression::SubgroupBallotResult
                | Expression::RayQueryProceedResult
                | Expression::RayQueryGetIntersection { .. }
                | Expression::RayQueryVertexPositions { .. }
                | Expression::CooperativeLoad { .. }
                | Expression::CooperativeMultiplyAdd { .. }
                | Expression::Literal(_)
                | Expression::Constant(_)
                | Expression::Override(_)
                | Expression::ZeroValue(_)
                | Expression::FunctionArgument(_)
                | Expression::GlobalVariable(_) => {}
            }
        }

        // Step 3: Walk structured statements to find each candidate's single whole-variable
        // constant store (or `init`) and record every read-site AST ancestor stack.
        #[derive(Clone, Copy)]
        struct StoreInfo {
            block_id: usize,
            stmt_idx: usize,
            const_handle: Handle<naga::Constant>,
        }
        struct ScanState {
            next_block_id: usize,
            stores: HashMap<Handle<naga::LocalVariable>, StoreInfo>,
            reads: HashMap<Handle<naga::LocalVariable>, Vec<Vec<(usize, usize)>>>,
            disqualified: HashSet<Handle<naga::LocalVariable>>,
        }
        let mut scan = ScanState {
            next_block_id: 0,
            stores: HashMap::new(),
            reads: HashMap::new(),
            disqualified,
        };
        let mut init_consts: HashMap<Handle<naga::LocalVariable>, Handle<naga::Constant>> =
            HashMap::new();
        for &lv_handle in &eligible {
            if let Some(init_expr) = function.local_variables[lv_handle].init {
                if let Expression::Constant(c) = function.expressions[init_expr]
                    && constants[c].ty == function.local_variables[lv_handle].ty
                {
                    init_consts.insert(lv_handle, c);
                } else {
                    scan.disqualified.insert(lv_handle);
                }
            }
        }

        #[allow(clippy::too_many_arguments)]
        fn scan_block(
            block: &naga::Block,
            ancestors: &mut Vec<(usize, usize)>,
            function: &naga::Function,
            constants: &naga::Arena<naga::Constant>,
            ptr_root: &[Option<Handle<naga::LocalVariable>>],
            init_consts: &HashMap<Handle<naga::LocalVariable>, Handle<naga::Constant>>,
            scan: &mut ScanState,
        ) {
            let block_id = scan.next_block_id;
            scan.next_block_id += 1;
            let disqualify_if_ptr = |h: Handle<Expression>, scan: &mut ScanState| {
                if let Some(lv) = ptr_root[h.index()] {
                    scan.disqualified.insert(lv);
                }
            };
            for (stmt_idx, stmt) in block.iter().enumerate() {
                ancestors.push((block_id, stmt_idx));
                match stmt {
                    Statement::Emit(range) => {
                        for expr_h in range.clone() {
                            let target_lv = match function.expressions[expr_h] {
                                Expression::Load { pointer } => ptr_root[pointer.index()],
                                Expression::Access { .. } | Expression::AccessIndex { .. } => {
                                    ptr_root[expr_h.index()]
                                }
                                _ => None,
                            };
                            if let Some(lv) = target_lv {
                                scan.reads.entry(lv).or_default().push(ancestors.clone());
                            }
                        }
                    }
                    Statement::Block(b) => {
                        scan_block(
                            b,
                            ancestors,
                            function,
                            constants,
                            ptr_root,
                            init_consts,
                            scan,
                        );
                    }
                    Statement::If {
                        condition,
                        accept,
                        reject,
                    } => {
                        disqualify_if_ptr(*condition, scan);
                        scan_block(
                            accept,
                            ancestors,
                            function,
                            constants,
                            ptr_root,
                            init_consts,
                            scan,
                        );
                        scan_block(
                            reject,
                            ancestors,
                            function,
                            constants,
                            ptr_root,
                            init_consts,
                            scan,
                        );
                    }
                    Statement::Switch { selector, cases } => {
                        disqualify_if_ptr(*selector, scan);
                        for case in cases {
                            scan_block(
                                &case.body,
                                ancestors,
                                function,
                                constants,
                                ptr_root,
                                init_consts,
                                scan,
                            );
                        }
                    }
                    Statement::Loop {
                        body,
                        continuing,
                        break_if,
                    } => {
                        scan_block(
                            body,
                            ancestors,
                            function,
                            constants,
                            ptr_root,
                            init_consts,
                            scan,
                        );
                        scan_block(
                            continuing,
                            ancestors,
                            function,
                            constants,
                            ptr_root,
                            init_consts,
                            scan,
                        );
                        if let Some(b) = break_if {
                            disqualify_if_ptr(*b, scan);
                        }
                    }
                    Statement::Store { pointer, value } => {
                        disqualify_if_ptr(*value, scan);
                        if let Some(lv) = ptr_root[pointer.index()] {
                            let whole_var = matches!(function.expressions[*pointer], Expression::LocalVariable(v) if v == lv);
                            let const_val = match function.expressions[*value] {
                                Expression::Constant(c)
                                    if constants[c].ty == function.local_variables[lv].ty =>
                                {
                                    Some(c)
                                }
                                _ => None,
                            };
                            if !whole_var
                                || init_consts.contains_key(&lv)
                                || scan.stores.contains_key(&lv)
                            {
                                scan.disqualified.insert(lv);
                            } else if let Some(const_handle) = const_val {
                                scan.stores.insert(
                                    lv,
                                    StoreInfo {
                                        block_id,
                                        stmt_idx,
                                        const_handle,
                                    },
                                );
                            } else {
                                scan.disqualified.insert(lv);
                            }
                        }
                    }
                    Statement::Call { arguments, .. } => {
                        for &arg in arguments {
                            disqualify_if_ptr(arg, scan);
                        }
                    }
                    Statement::Atomic {
                        pointer,
                        value,
                        fun,
                        ..
                    } => {
                        disqualify_if_ptr(*pointer, scan);
                        disqualify_if_ptr(*value, scan);
                        if let naga::AtomicFunction::Exchange { compare: Some(cmp) } = fun {
                            disqualify_if_ptr(*cmp, scan);
                        }
                    }
                    Statement::WorkGroupUniformLoad { pointer, .. } => {
                        disqualify_if_ptr(*pointer, scan);
                    }
                    Statement::ImageStore {
                        image,
                        coordinate,
                        array_index,
                        value,
                    } => {
                        disqualify_if_ptr(*image, scan);
                        disqualify_if_ptr(*coordinate, scan);
                        if let Some(a) = array_index {
                            disqualify_if_ptr(*a, scan);
                        }
                        disqualify_if_ptr(*value, scan);
                    }
                    Statement::ImageAtomic {
                        image,
                        coordinate,
                        array_index,
                        value,
                        ..
                    } => {
                        disqualify_if_ptr(*image, scan);
                        disqualify_if_ptr(*coordinate, scan);
                        if let Some(a) = array_index {
                            disqualify_if_ptr(*a, scan);
                        }
                        disqualify_if_ptr(*value, scan);
                    }
                    Statement::Return { value: Some(v) } => disqualify_if_ptr(*v, scan),
                    Statement::RayQuery { query, .. } => disqualify_if_ptr(*query, scan),
                    Statement::SubgroupBallot {
                        predicate: Some(p), ..
                    } => disqualify_if_ptr(*p, scan),
                    Statement::SubgroupCollectiveOperation { argument, .. } => {
                        disqualify_if_ptr(*argument, scan);
                    }
                    Statement::SubgroupGather { argument, .. } => {
                        disqualify_if_ptr(*argument, scan);
                    }
                    Statement::CooperativeStore { target, .. } => {
                        disqualify_if_ptr(*target, scan);
                    }
                    Statement::Return { value: None }
                    | Statement::Break
                    | Statement::Continue
                    | Statement::Kill
                    | Statement::ControlBarrier(_)
                    | Statement::MemoryBarrier(_)
                    | Statement::SubgroupBallot {
                        predicate: None, ..
                    }
                    | Statement::RayPipelineFunction(_) => {}
                }
                ancestors.pop();
            }
        }

        let mut ancestors = Vec::new();
        scan_block(
            &function.body,
            &mut ancestors,
            function,
            constants,
            &ptr_root,
            &init_consts,
            &mut scan,
        );

        // Step 4: Verify dominance and assign deduplicated named module constants in
        // deterministic local-variable arena order.
        let mut promoted: HashMap<Handle<naga::LocalVariable>, Handle<naga::Constant>> =
            HashMap::new();
        for (lv, _) in function.local_variables.iter() {
            if !eligible.contains(&lv) || scan.disqualified.contains(&lv) {
                continue;
            }
            let const_handle = if let Some(&c) = init_consts.get(&lv) {
                c
            } else if let Some(store) = scan.stores.get(&lv) {
                let dominated = scan.reads.get(&lv).is_none_or(|stacks| {
                    stacks.iter().all(|stack| {
                        stack
                            .iter()
                            .any(|&(b, idx)| b == store.block_id && idx > store.stmt_idx)
                    })
                });
                if !dominated {
                    continue;
                }
                store.const_handle
            } else {
                continue;
            };
            let key = (constants[const_handle].ty, constants[const_handle].init);
            let named = *const_by_key.entry(key).or_insert_with(|| {
                if constants[const_handle].name.is_none() {
                    loop {
                        let candidate = format!("unbound_const_{next_const_id}_");
                        next_const_id += 1;
                        if existing_names.insert(candidate.clone()) {
                            constants[const_handle].name = Some(candidate);
                            break;
                        }
                    }
                }
                const_handle
            });
            promoted.insert(lv, named);
        }
        if promoted.is_empty() {
            return;
        }

        // Step 5: Replace `LocalVariable(lv)` with `Constant(named)` and bypass `Load`s rooted at
        // promoted locals.
        let mut load_replace: HashMap<Handle<Expression>, Handle<Expression>> = HashMap::new();
        let mut promoted_lv_exprs: HashSet<Handle<Expression>> = HashSet::new();
        for (handle, expr) in function.expressions.iter() {
            match *expr {
                Expression::LocalVariable(lv) if promoted.contains_key(&lv) => {
                    promoted_lv_exprs.insert(handle);
                }
                Expression::Load { pointer }
                    if ptr_root[pointer.index()].is_some_and(|lv| promoted.contains_key(&lv)) =>
                {
                    load_replace.insert(handle, pointer);
                }
                _ => {}
            }
        }
        let resolve = |mut h: Handle<Expression>| -> Handle<Expression> {
            while let Some(&next) = load_replace.get(&h) {
                h = next;
            }
            h
        };

        for &h in &promoted_lv_exprs {
            if let Expression::LocalVariable(lv) = function.expressions[h] {
                let named = promoted[&lv];
                function.expressions[h] = Expression::Constant(named);
            }
        }
        for &h in load_replace.keys() {
            function.expressions[h] = Expression::Literal(Literal::Bool(false));
            function.named_expressions.shift_remove(&h);
        }

        // Substitute replaced `Load` handles across all expressions.
        let remap = |h: &mut Handle<Expression>| {
            *h = resolve(*h);
        };
        for (_, expr) in function.expressions.iter_mut() {
            match expr {
                Expression::Compose { components, .. } => {
                    for c in components {
                        remap(c);
                    }
                }
                Expression::Access { base, index } => {
                    remap(base);
                    remap(index);
                }
                Expression::AccessIndex { base, .. } => remap(base),
                Expression::Splat { value, .. } => remap(value),
                Expression::Swizzle { vector, .. } => remap(vector),
                Expression::Load { pointer } => remap(pointer),
                Expression::ImageSample {
                    image,
                    sampler,
                    coordinate,
                    array_index,
                    offset,
                    level,
                    depth_ref,
                    ..
                } => {
                    remap(image);
                    remap(sampler);
                    remap(coordinate);
                    if let Some(a) = array_index {
                        remap(a);
                    }
                    if let Some(o) = offset {
                        remap(o);
                    }
                    match level {
                        naga::SampleLevel::Exact(e) | naga::SampleLevel::Bias(e) => remap(e),
                        naga::SampleLevel::Gradient { x, y } => {
                            remap(x);
                            remap(y);
                        }
                        naga::SampleLevel::Auto | naga::SampleLevel::Zero => {}
                    }
                    if let Some(d) = depth_ref {
                        remap(d);
                    }
                }
                Expression::ImageLoad {
                    image,
                    coordinate,
                    array_index,
                    sample,
                    level,
                } => {
                    remap(image);
                    remap(coordinate);
                    if let Some(a) = array_index {
                        remap(a);
                    }
                    if let Some(s) = sample {
                        remap(s);
                    }
                    if let Some(l) = level {
                        remap(l);
                    }
                }
                Expression::ImageQuery { image, query } => {
                    remap(image);
                    if let naga::ImageQuery::Size { level: Some(l) } = query {
                        remap(l);
                    }
                }
                Expression::Unary { expr, .. }
                | Expression::As { expr, .. }
                | Expression::Derivative { expr, .. }
                | Expression::Relational { argument: expr, .. }
                | Expression::ArrayLength(expr) => remap(expr),
                Expression::Binary { left, right, .. } => {
                    remap(left);
                    remap(right);
                }
                Expression::Select {
                    condition,
                    accept,
                    reject,
                } => {
                    remap(condition);
                    remap(accept);
                    remap(reject);
                }
                Expression::Math {
                    arg,
                    arg1,
                    arg2,
                    arg3,
                    ..
                } => {
                    remap(arg);
                    if let Some(a) = arg1 {
                        remap(a);
                    }
                    if let Some(a) = arg2 {
                        remap(a);
                    }
                    if let Some(a) = arg3 {
                        remap(a);
                    }
                }
                Expression::RayQueryGetIntersection { query, .. }
                | Expression::RayQueryVertexPositions { query, .. } => remap(query),
                Expression::CooperativeLoad { data, .. } => {
                    remap(&mut data.pointer);
                    remap(&mut data.stride);
                }
                Expression::CooperativeMultiplyAdd { a, b, c } => {
                    remap(a);
                    remap(b);
                    remap(c);
                }
                Expression::Literal(_)
                | Expression::Constant(_)
                | Expression::Override(_)
                | Expression::ZeroValue(_)
                | Expression::FunctionArgument(_)
                | Expression::GlobalVariable(_)
                | Expression::LocalVariable(_)
                | Expression::CallResult(_)
                | Expression::AtomicResult { .. }
                | Expression::WorkGroupUniformLoadResult { .. }
                | Expression::SubgroupBallotResult
                | Expression::SubgroupOperationResult { .. }
                | Expression::RayQueryProceedResult => {}
            }
        }

        // Step 6: Strip promoted `Store`s, exclude replaced `Load` handles from `Emit` ranges,
        // and substitute replaced `Load` handles in all statements.
        fn rewrite_block(
            block: &mut naga::Block,
            promoted_lv_exprs: &HashSet<Handle<Expression>>,
            load_replace: &HashMap<Handle<Expression>, Handle<Expression>>,
        ) {
            let resolve = |mut h: Handle<Expression>| -> Handle<Expression> {
                while let Some(&next) = load_replace.get(&h) {
                    h = next;
                }
                h
            };
            let old = std::mem::take(block);
            for (mut stmt, span) in old.span_into_iter() {
                match &mut stmt {
                    Statement::Store { pointer, value } => {
                        if promoted_lv_exprs.contains(pointer) {
                            continue;
                        }
                        *pointer = resolve(*pointer);
                        *value = resolve(*value);
                        block.push(stmt, span);
                    }
                    Statement::Emit(range) => {
                        let mut run_start: Option<Handle<Expression>> = None;
                        let mut run_end: Option<Handle<Expression>> = None;
                        for h in range.clone() {
                            if load_replace.contains_key(&h) {
                                if let (Some(s), Some(e)) = (run_start.take(), run_end.take()) {
                                    block.push(
                                        Statement::Emit(naga::Range::new_from_bounds(s, e)),
                                        span,
                                    );
                                }
                            } else {
                                if run_start.is_none() {
                                    run_start = Some(h);
                                }
                                run_end = Some(h);
                            }
                        }
                        if let (Some(s), Some(e)) = (run_start, run_end) {
                            block.push(Statement::Emit(naga::Range::new_from_bounds(s, e)), span);
                        }
                    }
                    Statement::Block(b) => {
                        rewrite_block(b, promoted_lv_exprs, load_replace);
                        block.push(stmt, span);
                    }
                    Statement::If {
                        condition,
                        accept,
                        reject,
                    } => {
                        *condition = resolve(*condition);
                        rewrite_block(accept, promoted_lv_exprs, load_replace);
                        rewrite_block(reject, promoted_lv_exprs, load_replace);
                        block.push(stmt, span);
                    }
                    Statement::Switch { selector, cases } => {
                        *selector = resolve(*selector);
                        for case in cases {
                            rewrite_block(&mut case.body, promoted_lv_exprs, load_replace);
                        }
                        block.push(stmt, span);
                    }
                    Statement::Loop {
                        body,
                        continuing,
                        break_if,
                    } => {
                        rewrite_block(body, promoted_lv_exprs, load_replace);
                        rewrite_block(continuing, promoted_lv_exprs, load_replace);
                        if let Some(b) = break_if {
                            *b = resolve(*b);
                        }
                        block.push(stmt, span);
                    }
                    Statement::Return { value } => {
                        if let Some(v) = value {
                            *v = resolve(*v);
                        }
                        block.push(stmt, span);
                    }
                    Statement::Call { arguments, .. } => {
                        for a in arguments {
                            *a = resolve(*a);
                        }
                        block.push(stmt, span);
                    }
                    Statement::ImageStore {
                        image,
                        coordinate,
                        array_index,
                        value,
                    } => {
                        *image = resolve(*image);
                        *coordinate = resolve(*coordinate);
                        if let Some(a) = array_index {
                            *a = resolve(*a);
                        }
                        *value = resolve(*value);
                        block.push(stmt, span);
                    }
                    Statement::Atomic {
                        pointer,
                        value,
                        fun,
                        ..
                    } => {
                        *pointer = resolve(*pointer);
                        *value = resolve(*value);
                        if let naga::AtomicFunction::Exchange { compare: Some(cmp) } = fun {
                            *cmp = resolve(*cmp);
                        }
                        block.push(stmt, span);
                    }
                    Statement::ImageAtomic {
                        image,
                        coordinate,
                        array_index,
                        value,
                        ..
                    } => {
                        *image = resolve(*image);
                        *coordinate = resolve(*coordinate);
                        if let Some(a) = array_index {
                            *a = resolve(*a);
                        }
                        *value = resolve(*value);
                        block.push(stmt, span);
                    }
                    Statement::WorkGroupUniformLoad { pointer, .. } => {
                        *pointer = resolve(*pointer);
                        block.push(stmt, span);
                    }
                    Statement::SubgroupBallot { predicate, .. } => {
                        if let Some(p) = predicate {
                            *p = resolve(*p);
                        }
                        block.push(stmt, span);
                    }
                    Statement::SubgroupCollectiveOperation { argument, .. } => {
                        *argument = resolve(*argument);
                        block.push(stmt, span);
                    }
                    Statement::SubgroupGather { argument, mode, .. } => {
                        *argument = resolve(*argument);
                        match mode {
                            naga::GatherMode::BroadcastFirst => {}
                            naga::GatherMode::Broadcast(idx)
                            | naga::GatherMode::Shuffle(idx)
                            | naga::GatherMode::ShuffleDown(idx)
                            | naga::GatherMode::ShuffleUp(idx)
                            | naga::GatherMode::ShuffleXor(idx)
                            | naga::GatherMode::QuadBroadcast(idx) => *idx = resolve(*idx),
                            naga::GatherMode::QuadSwap(_) => {}
                        }
                        block.push(stmt, span);
                    }
                    Statement::RayQuery { query, fun } => {
                        *query = resolve(*query);
                        if let naga::RayQueryFunction::Initialize {
                            acceleration_structure,
                            descriptor,
                        } = fun
                        {
                            *acceleration_structure = resolve(*acceleration_structure);
                            *descriptor = resolve(*descriptor);
                        }
                        block.push(stmt, span);
                    }
                    Statement::CooperativeStore { target, data } => {
                        *target = resolve(*target);
                        data.pointer = resolve(data.pointer);
                        data.stride = resolve(data.stride);
                        block.push(stmt, span);
                    }
                    Statement::Break
                    | Statement::Continue
                    | Statement::Kill
                    | Statement::ControlBarrier(_)
                    | Statement::MemoryBarrier(_)
                    | Statement::RayPipelineFunction(_) => {
                        block.push(stmt, span);
                    }
                }
            }
        }

        rewrite_block(&mut function.body, &promoted_lv_exprs, &load_replace);

        // Step 7: Rebuild `local_variables` without the promoted locals and remap remaining handles.
        let old_locals = std::mem::take(&mut function.local_variables);
        let mut lv_remap: HashMap<Handle<naga::LocalVariable>, Handle<naga::LocalVariable>> =
            HashMap::new();
        for (old_h, lv) in old_locals.iter() {
            if !promoted.contains_key(&old_h) {
                let new_h = function
                    .local_variables
                    .append(lv.clone(), old_locals.get_span(old_h));
                lv_remap.insert(old_h, new_h);
            }
        }
        for (_, expr) in function.expressions.iter_mut() {
            if let Expression::LocalVariable(lv) = expr {
                *lv = lv_remap[lv];
            }
        }
    };

    for (_, function) in module.functions.iter_mut() {
        promote_fn(function, &module.types, &mut module.constants);
    }
    for entry in &mut module.entry_points {
        promote_fn(&mut entry.function, &module.types, &mut module.constants);
    }
}

/// Expressions nested deeper than WGSL parsers recurse (naga's, in wgpu as well, stops at 200
/// levels: an unrolled 256-step `max` loop is one expression) get a name every so many levels,
/// which the WGSL writer turns into a `let`.
fn name_deep_expressions(module: &mut Module) {
    const EVERY: u32 = 16;
    fn name(function: &mut naga::Function) {
        let mut depth: Vec<u32> = Vec::with_capacity(function.expressions.len());
        for (handle, expression) in function.expressions.iter() {
            let mut max_child: Option<u32> = None;
            let mut consider = |c: Handle<Expression>| {
                if c.index() < depth.len() && !function.named_expressions.contains_key(&c) {
                    let cd = depth[c.index()];
                    max_child = Some(max_child.map_or(cd, |m| m.max(cd)));
                }
            };
            match *expression {
                Expression::Binary { left, right, .. } => {
                    consider(left);
                    consider(right);
                }
                Expression::Unary { expr, .. }
                | Expression::As { expr, .. }
                | Expression::Load { pointer: expr }
                | Expression::Splat { value: expr, .. }
                | Expression::Swizzle { vector: expr, .. }
                | Expression::AccessIndex { base: expr, .. }
                | Expression::Derivative { expr, .. }
                | Expression::Relational { argument: expr, .. } => consider(expr),
                Expression::Access { base, index } => {
                    consider(base);
                    consider(index);
                }
                Expression::Select {
                    condition,
                    accept,
                    reject,
                } => {
                    consider(condition);
                    consider(accept);
                    consider(reject);
                }
                Expression::Math {
                    arg,
                    arg1,
                    arg2,
                    arg3,
                    ..
                } => {
                    consider(arg);
                    if let Some(a) = arg1 {
                        consider(a);
                    }
                    if let Some(a) = arg2 {
                        consider(a);
                    }
                    if let Some(a) = arg3 {
                        consider(a);
                    }
                }
                Expression::Compose { ref components, .. } => {
                    for &c in components {
                        consider(c);
                    }
                }
                _ => {}
            }
            let d = max_child.map_or(0, |m| m + 1);
            if d >= EVERY && !expression.needs_pre_emit() {
                function
                    .named_expressions
                    .insert(handle, format!("deep{}", handle.index()));
                depth.push(0);
            } else {
                depth.push(d);
            }
        }
    }
    for (_, function) in module.functions.iter_mut() {
        name(function);
    }
    for entry in &mut module.entry_points {
        name(&mut entry.function);
    }
}

/// Puts the module's types in dependency order when a fitting pass made one refer to a later one
/// (a uniform block padded with an array type inserted after the block): naga requires every type
/// to come after the types it uses. Every type handle in the module is remapped; a module already
/// in order is left as it is.
pub(crate) fn order_types(module: &mut Module) {
    let deps = |inner: &TypeInner| -> Vec<Handle<Type>> {
        match *inner {
            TypeInner::Pointer { base, .. }
            | TypeInner::Array { base, .. }
            | TypeInner::BindingArray { base, .. } => vec![base],
            TypeInner::Struct { ref members, .. } => members.iter().map(|m| m.ty).collect(),
            _ => Vec::new(),
        }
    };
    if module
        .types
        .iter()
        .all(|(h, ty)| deps(&ty.inner).iter().all(|d| d.index() < h.index()))
    {
        return;
    }
    // Depth first, each type after the types it uses, otherwise in the original order.
    let count = module.types.len();
    let mut order = Vec::with_capacity(count);
    let mut state = vec![0u8; count]; // 0 unvisited, 1 on the stack, 2 placed
    fn visit(
        h: Handle<Type>,
        types: &naga::UniqueArena<Type>,
        deps: &dyn Fn(&TypeInner) -> Vec<Handle<Type>>,
        state: &mut [u8],
        order: &mut Vec<Handle<Type>>,
    ) {
        if state[h.index()] != 0 {
            return;
        }
        state[h.index()] = 1;
        for d in deps(&types[h].inner) {
            visit(d, types, deps, state, order);
        }
        state[h.index()] = 2;
        order.push(h);
    }
    let handles: Vec<Handle<Type>> = module.types.iter().map(|(h, _)| h).collect();
    for &h in &handles {
        visit(h, &module.types, &deps, &mut state, &mut order);
    }
    let mut map: Vec<Option<Handle<Type>>> = vec![None; count];
    let mut types = naga::UniqueArena::new();
    for old in order {
        let mut ty = module.types[old].clone();
        let remap = |h: &mut Handle<Type>| *h = map[h.index()].expect("dependency placed first");
        match ty.inner {
            TypeInner::Pointer { ref mut base, .. }
            | TypeInner::Array { ref mut base, .. }
            | TypeInner::BindingArray { ref mut base, .. } => remap(base),
            TypeInner::Struct {
                ref mut members, ..
            } => members.iter_mut().for_each(|m| remap(&mut m.ty)),
            _ => {}
        }
        let span = module.types.get_span(old);
        map[old.index()] = Some(types.insert(ty, span));
    }
    module.types = types;
    let m = |h: &mut Handle<Type>| *h = map[h.index()].unwrap();
    let expressions = |exprs: &mut naga::Arena<Expression>| {
        for (_, e) in exprs.iter_mut() {
            match e {
                Expression::ZeroValue(ty)
                | Expression::Compose { ty, .. }
                | Expression::AtomicResult { ty, .. }
                | Expression::WorkGroupUniformLoadResult { ty }
                | Expression::SubgroupOperationResult { ty } => m(ty),
                _ => {}
            }
        }
    };
    let function = |f: &mut naga::Function| {
        f.arguments.iter_mut().for_each(|a| m(&mut a.ty));
        if let Some(r) = f.result.as_mut() {
            m(&mut r.ty);
        }
        for (_, l) in f.local_variables.iter_mut() {
            m(&mut l.ty);
        }
        expressions(&mut f.expressions);
    };
    for (_, c) in module.constants.iter_mut() {
        m(&mut c.ty);
    }
    for (_, o) in module.overrides.iter_mut() {
        m(&mut o.ty);
    }
    for (_, g) in module.global_variables.iter_mut() {
        m(&mut g.ty);
    }
    expressions(&mut module.global_expressions);
    for (_, f) in module.functions.iter_mut() {
        function(f);
    }
    for e in module.entry_points.iter_mut() {
        function(&mut e.function);
        if let Some(mesh) = e.mesh_info.as_mut() {
            m(&mut mesh.vertex_output_type);
            m(&mut mesh.primitive_output_type);
        }
    }
    let special = &mut module.special_types;
    for h in [
        &mut special.ray_desc,
        &mut special.ray_intersection,
        &mut special.ray_vertex_return,
        &mut special.external_texture_params,
        &mut special.external_texture_transfer_function,
    ]
    .into_iter()
    .flatten()
    {
        m(h);
    }
    for (_, h) in special.predeclared_types.iter_mut() {
        m(h);
    }
    if let Some(docs) = module.doc_comments.as_mut() {
        docs.types = std::mem::take(&mut docs.types)
            .into_iter()
            .map(|(mut h, v)| {
                m(&mut h);
                (h, v)
            })
            .collect();
        docs.struct_members = std::mem::take(&mut docs.struct_members)
            .into_iter()
            .map(|((mut h, i), v)| {
                m(&mut h);
                ((h, i), v)
            })
            .collect();
    }
}

/// What a fitted program may use beyond the validator's defaults: half floats kept in floats
/// (HLSL's `f16tof32` and `f32tof16`, WGSL's `unpack2x16float` and `pack2x16float`), which
/// desktop devices have. The Visual Effect Graph's curve sampling unpacks a curve's scale and
/// start with them, in any program that samples a curve: an output's vertex program too.
fn fitted_capabilities() -> naga::valid::Capabilities {
    naga::valid::Capabilities::default() | naga::valid::Capabilities::SHADER_FLOAT16_IN_FLOAT32
}

/// WGSL for a fitted module, checked by reading it back: validation, and the uniform block at
/// the offsets the uniforms are filled at.
fn to_wgsl_checked(module: &Module) -> Result<(String, Module)> {
    let info =
        naga::valid::Validator::new(naga::valid::ValidationFlags::all(), fitted_capabilities())
            .validate(module)
            .map_err(|e| anyhow!("invalid after fitting: {}", e.emit_to_string("")))?;
    let wgsl =
        naga::back::wgsl::write_string(module, &info, naga::back::wgsl::WriterFlags::empty())
            .map_err(|e| anyhow!("writing WGSL: {e}"))?;
    let back = naga::front::wgsl::parse_str(&wgsl).map_err(|e| {
        if let Some(dir) = std::env::var_os("UNBOUND_SHADER_DUMP") {
            let _ = std::fs::create_dir_all(&dir);
            let _ = std::fs::write(std::path::Path::new(&dir).join("unread.wgsl"), &wgsl);
        }
        anyhow!("reading the WGSL back: {}", e.emit_to_string(&wgsl))
    })?;
    naga::valid::Validator::new(naga::valid::ValidationFlags::all(), fitted_capabilities())
        .validate(&back)
        .map_err(|e| anyhow!("the WGSL does not validate: {}", e.emit_to_string(&wgsl)))?;
    // Members keep their order (the WGSL writer may rename them: `x0` becomes `x0_`).
    for (ours, theirs) in uniform_blocks(module).zip(uniform_blocks(&back)) {
        let (
            TypeInner::Struct { members: ours, .. },
            TypeInner::Struct {
                members: theirs, ..
            },
        ) = (&module.types[ours].inner, &back.types[theirs].inner)
        else {
            unreachable!()
        };
        for (a, b) in ours.iter().zip(theirs) {
            if a.offset != b.offset {
                bail!(
                    "WGSL cannot keep uniform `{}` at offset {} (it puts it at {})",
                    a.name.as_deref().unwrap_or("?"),
                    a.offset,
                    b.offset
                );
            }
        }
    }
    Ok((wgsl, back))
}

#[cfg(test)]
fn to_wgsl(module: &Module) -> Result<String> {
    to_wgsl_checked(module).map(|(wgsl, _)| wgsl)
}

fn to_wgsl_with_entry(module: &Module, stage: naga::ShaderStage) -> Result<(String, String)> {
    let (wgsl, back) = to_wgsl_checked(module)?;
    let entry = back
        .entry_points
        .iter()
        .find(|e| e.stage == stage)
        .map(|e| e.name.clone())
        .ok_or_else(|| anyhow!("no {stage:?} entry point in emitted WGSL"))?;
    Ok((wgsl, entry))
}

/// Integer varyings (vertex outputs and fragment inputs at locations) interpolate flat, as HLSL
/// defines them (`uint primitiveID : TEXCOORD2;` in Unity's UnityCustomRenderTexture.cginc);
/// glslang leaves them unqualified and naga requires the qualifier. A program that had such a
/// varying failed validation before, so no program that compiled changes.
fn flat_integer_varyings(module: &mut Module, stage: naga::ShaderStage) {
    let integer = |types: &naga::UniqueArena<Type>, ty: Handle<Type>| match types[ty].inner {
        TypeInner::Scalar(s) | TypeInner::Vector { scalar: s, .. } => {
            matches!(s.kind, naga::ScalarKind::Sint | naga::ScalarKind::Uint)
        }
        _ => false,
    };
    let flatten = |binding: &mut Option<Binding>| {
        if let Some(Binding::Location {
            interpolation,
            sampling,
            ..
        }) = binding
            && *interpolation != Some(naga::Interpolation::Flat)
        {
            *interpolation = Some(naga::Interpolation::Flat);
            *sampling = None;
        }
    };
    let mut structs = Vec::new();
    for e in 0..module.entry_points.len() {
        if module.entry_points[e].stage != stage {
            continue;
        }
        let function = &module.entry_points[e].function;
        // The varyings: a vertex program's result, a fragment program's arguments.
        let count = match stage {
            naga::ShaderStage::Vertex => usize::from(function.result.is_some()),
            naga::ShaderStage::Fragment => function.arguments.len(),
            _ => 0,
        };
        for i in 0..count {
            let function = &mut module.entry_points[e].function;
            let (ty, binding) = match stage {
                naga::ShaderStage::Vertex => {
                    let result = function.result.as_mut().unwrap();
                    (result.ty, &mut result.binding)
                }
                _ => {
                    let argument = &mut function.arguments[i];
                    (argument.ty, &mut argument.binding)
                }
            };
            match module.types[ty].inner {
                TypeInner::Struct { .. } => {
                    if !structs.contains(&ty) {
                        structs.push(ty);
                    }
                }
                _ if integer(&module.types, ty) => flatten(binding),
                _ => {}
            }
        }
    }
    for ty in structs {
        let TypeInner::Struct { members, span } = &module.types[ty].inner else {
            continue;
        };
        let (mut members, span) = (members.clone(), *span);
        let mut changed = false;
        for m in members.iter_mut() {
            if integer(&module.types, m.ty) {
                let before = m.binding.clone();
                flatten(&mut m.binding);
                changed |= before != m.binding;
            }
        }
        if changed {
            module.types.replace(
                ty,
                Type {
                    name: module.types[ty].name.clone(),
                    inner: TypeInner::Struct { members, span },
                },
            );
        }
    }
}

/// How many render targets the fragment program writes (its outputs at locations).
fn fragment_targets(module: &Module) -> u32 {
    let location = |b: &Option<Binding>| matches!(b, Some(Binding::Location { .. }));
    module
        .entry_points
        .iter()
        .filter(|e| e.stage == naga::ShaderStage::Fragment)
        .filter_map(|e| e.function.result.as_ref())
        .map(|r| match &module.types[r.ty].inner {
            TypeInner::Struct { members, .. } => {
                members.iter().filter(|m| location(&m.binding)).count() as u32
            }
            _ => u32::from(location(&r.binding)),
        })
        .max()
        .unwrap_or(0)
}

/// What a fragment entry's wrapper does with one output of the program.
#[derive(Clone, Copy, PartialEq)]
enum Rewrap {
    Keep,
    /// A scalar or a short vector (its scalar and width): four components, the missing ones 0.
    Pad(naga::Scalar, u32),
    Drop,
}

/// Replaces each fragment entry by one that calls the program's (kept as an ordinary function
/// named `<entry><suffix>`) and returns its outputs as `plan` says for each (its binding and
/// type). An entry whose outputs are all kept stays as it is.
fn rewrap_fragment_outputs(
    module: &mut Module,
    suffix: &str,
    plan: impl Fn(&Module, &Option<Binding>, Handle<Type>) -> Rewrap,
) {
    for e in 0..module.entry_points.len() {
        if module.entry_points[e].stage != naga::ShaderStage::Fragment {
            continue;
        }
        let Some(result) = module.entry_points[e].function.result.clone() else {
            continue;
        };
        let members: Option<Vec<StructMember>> = match &module.types[result.ty].inner {
            TypeInner::Struct { members, .. } => Some(members.clone()),
            _ => None,
        };
        let plans: Vec<Rewrap> = match &members {
            Some(ms) => ms.iter().map(|m| plan(module, &m.binding, m.ty)).collect(),
            None => vec![plan(module, &result.binding, result.ty)],
        };
        if plans.iter().all(|p| *p == Rewrap::Keep) {
            continue;
        }
        let vec4 = |module: &mut Module, scalar: naga::Scalar| {
            module.types.insert(
                Type {
                    name: None,
                    inner: TypeInner::Vector {
                        size: VectorSize::Quad,
                        scalar,
                    },
                },
                Span::UNDEFINED,
            )
        };
        // The original body as an ordinary function.
        let mut inner = module.entry_points[e].function.clone();
        for a in inner.arguments.iter_mut() {
            a.binding = None;
        }
        if let Some(r) = inner.result.as_mut() {
            r.binding = None;
        }
        inner.name = Some(format!("{}{suffix}", module.entry_points[e].name));
        let arguments = module.entry_points[e].function.arguments.clone();
        let inner = module.functions.append(inner, Span::UNDEFINED);
        // The result with its outputs as planned: none when all are dropped.
        let new_result = match &members {
            Some(ms) => {
                let mut kept = Vec::new();
                for (m, plan) in ms.iter().zip(&plans) {
                    let ty = match plan {
                        Rewrap::Drop => continue,
                        Rewrap::Pad(scalar, _) => vec4(module, *scalar),
                        Rewrap::Keep => m.ty,
                    };
                    kept.push(StructMember {
                        name: m.name.clone(),
                        ty,
                        binding: m.binding.clone(),
                        offset: 16 * kept.len() as u32,
                    });
                }
                let span = 16 * kept.len() as u32;
                (!kept.is_empty()).then(|| naga::FunctionResult {
                    ty: module.types.insert(
                        Type {
                            name: Some("UnboundFragmentOutput".into()),
                            inner: TypeInner::Struct {
                                members: kept,
                                span,
                            },
                        },
                        Span::UNDEFINED,
                    ),
                    binding: None,
                })
            }
            None => match plans[0] {
                Rewrap::Drop => None,
                Rewrap::Pad(scalar, _) => Some(naga::FunctionResult {
                    ty: vec4(module, scalar),
                    binding: result.binding.clone(),
                }),
                Rewrap::Keep => Some(result.clone()),
            },
        };
        let mut f = naga::Function {
            name: Some(module.entry_points[e].name.clone()),
            arguments,
            result: new_result.clone(),
            ..Default::default()
        };
        let args: Vec<Handle<Expression>> = (0..f.arguments.len() as u32)
            .map(|i| {
                f.expressions
                    .append(Expression::FunctionArgument(i), Span::UNDEFINED)
            })
            .collect();
        let zeros: Vec<Option<Handle<Expression>>> = plans
            .iter()
            .map(|p| match p {
                Rewrap::Pad(scalar, _) => {
                    let literal = match scalar.kind {
                        naga::ScalarKind::Sint => Literal::I32(0),
                        naga::ScalarKind::Uint => Literal::U32(0),
                        _ => Literal::F32(0.0),
                    };
                    Some(
                        f.expressions
                            .append(Expression::Literal(literal), Span::UNDEFINED),
                    )
                }
                _ => None,
            })
            .collect();
        let call = f
            .expressions
            .append(Expression::CallResult(inner), Span::UNDEFINED);
        f.body.push(
            Statement::Call {
                function: inner,
                arguments: args,
                result: Some(call),
            },
            Span::UNDEFINED,
        );
        let start = f.expressions.len();
        let mut parts = Vec::new();
        for (i, p) in plans.iter().enumerate() {
            if *p == Rewrap::Drop {
                continue;
            }
            let value = if members.is_some() {
                f.expressions.append(
                    Expression::AccessIndex {
                        base: call,
                        index: i as u32,
                    },
                    Span::UNDEFINED,
                )
            } else {
                call
            };
            let value = match (p, zeros[i]) {
                (Rewrap::Pad(scalar, n), Some(z)) => {
                    let mut components = vec![value];
                    components.extend(std::iter::repeat_n(z, (4 - n) as usize));
                    let ty = vec4(module, *scalar);
                    f.expressions
                        .append(Expression::Compose { ty, components }, Span::UNDEFINED)
                }
                _ => value,
            };
            parts.push(value);
        }
        let value = new_result.map(|r| match members.is_some() {
            true => f.expressions.append(
                Expression::Compose {
                    ty: r.ty,
                    components: parts,
                },
                Span::UNDEFINED,
            ),
            false => parts[0],
        });
        let end = f.expressions.len();
        if end > start {
            f.body.push(
                Statement::Emit(f.expressions.range_from(start)),
                Span::UNDEFINED,
            );
        }
        f.body.push(Statement::Return { value }, Span::UNDEFINED);
        module.entry_points[e].function = f;
    }
}

/// Refuses a program that reads a texture it also compares with `Load`: glslang reads it from
/// the depth texture, which OpenGL's shading language cannot (the other devices read it).
pub(crate) fn loads_no_compared_texture(module: &Module) -> Result<()> {
    let functions = module
        .functions
        .iter()
        .map(|(_, f)| f)
        .chain(module.entry_points.iter().map(|e| &e.function));
    for f in functions {
        for (_, e) in f.expressions.iter() {
            let Expression::ImageLoad { image, .. } = e else {
                continue;
            };
            let Expression::GlobalVariable(g) = f.expressions[*image] else {
                continue;
            };
            let g = &module.global_variables[g];
            if compares(&module.types[g.ty].inner) {
                bail!(
                    "texture `{}` is compared and read with Load, which OpenGL's shading language cannot",
                    g.name.as_deref().unwrap_or("?")
                );
            }
        }
    }
    Ok(())
}

/// Color outputs of fewer than four components are widened with zeros (Unity writes them into
/// any target, the missing channels undefined; wgpu wants the target's four).
fn pad_fragment_outputs(module: &mut Module) {
    rewrap_fragment_outputs(module, "_unpadded", |module, binding, ty| {
        let short = match module.types[ty].inner {
            TypeInner::Scalar(s) => Some((s, 1)),
            TypeInner::Vector { size, scalar } if (size as u32) < 4 => Some((scalar, size as u32)),
            _ => None,
        };
        match (binding, short) {
            (Some(Binding::Location { .. }), Some((scalar, width))) => Rewrap::Pad(scalar, width),
            _ => Rewrap::Keep,
        }
    });
}

/// A fitted fragment program (its WGSL) without its depth output, and its entry point: None
/// for a program that writes no depth.
pub(crate) fn without_depth_output(wgsl: &str) -> Result<Option<(String, String)>> {
    let mut module = naga::front::wgsl::parse_str(wgsl)
        .map_err(|e| anyhow!("reading the WGSL: {}", e.emit_to_string(wgsl)))?;
    let depth = |binding: &Option<Binding>| {
        matches!(binding, Some(Binding::BuiltIn(naga::BuiltIn::FragDepth)))
    };
    let writes = module.entry_points.iter().any(|e| {
        e.stage == naga::ShaderStage::Fragment
            && e.function
                .result
                .as_ref()
                .is_some_and(|r| match &module.types[r.ty].inner {
                    TypeInner::Struct { members, .. } => members.iter().any(|m| depth(&m.binding)),
                    _ => depth(&r.binding),
                })
    });
    if !writes {
        return Ok(None);
    }
    rewrap_fragment_outputs(&mut module, "_with_depth", |_, binding, _| {
        match depth(binding) {
            true => Rewrap::Drop,
            false => Rewrap::Keep,
        }
    });
    let (wgsl, entry) = to_wgsl_with_entry(&module, naga::ShaderStage::Fragment)?;
    Ok(Some((wgsl, entry)))
}

#[cfg(test)]
#[path = "fit_tests.rs"]
mod tests;
