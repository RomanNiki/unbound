//! Shared SPIR-V binary word-stream parser, constants, inspection helpers, and patch builder.
//!
//! Used by [`crate::fit`], [`crate::stages`], and [`crate::samplers`] so header validation,
//! instruction iteration, string literal decoding/encoding, opcode/decoration constants, and
//! stream patching live in one place with zero per-instruction allocations on walking paths.

use anyhow::{Result, bail};

/// SPIR-V binary magic number (word 0).
pub(crate) const MAGIC: u32 = 0x0723_0203;
/// Number of 32-bit words in a SPIR-V module header.
pub(crate) const HEADER_WORDS: usize = 5;
/// Index of the ID bound word in the 5-word SPIR-V header.
pub(crate) const BOUND_WORD: usize = 3;

/// SPIR-V instruction opcodes (SPIR-V 1.6 core grammar + `SPV_GOOGLE_hlsl_functionality1`).
pub(crate) mod op {
    pub(crate) const NAME: u32 = 5;
    pub(crate) const MEMBER_NAME: u32 = 6;
    pub(crate) const LINE: u32 = 8;
    pub(crate) const EXTENSION: u32 = 10;
    pub(crate) const EXT_INST_IMPORT: u32 = 11;
    pub(crate) const EXT_INST: u32 = 12;
    pub(crate) const ENTRY_POINT: u32 = 15;
    pub(crate) const EXECUTION_MODE: u32 = 16;
    pub(crate) const CAPABILITY: u32 = 17;
    pub(crate) const TYPE_VOID: u32 = 19;
    pub(crate) const TYPE_BOOL: u32 = 20;
    pub(crate) const TYPE_INT: u32 = 21;
    pub(crate) const TYPE_FLOAT: u32 = 22;
    pub(crate) const TYPE_VECTOR: u32 = 23;
    pub(crate) const TYPE_MATRIX: u32 = 24;
    pub(crate) const TYPE_IMAGE: u32 = 25;
    pub(crate) const TYPE_SAMPLER: u32 = 26;
    pub(crate) const TYPE_SAMPLED_IMAGE: u32 = 27;
    pub(crate) const TYPE_ARRAY: u32 = 28;
    pub(crate) const TYPE_RUNTIME_ARRAY: u32 = 29;
    pub(crate) const TYPE_STRUCT: u32 = 30;
    pub(crate) const TYPE_POINTER: u32 = 32;
    pub(crate) const TYPE_FORWARD_POINTER: u32 = 39;
    pub(crate) const CONSTANT: u32 = 43;
    pub(crate) const CONSTANT_COMPOSITE: u32 = 44;
    pub(crate) const FUNCTION: u32 = 54;
    pub(crate) const FUNCTION_PARAMETER: u32 = 55;
    pub(crate) const FUNCTION_END: u32 = 56;
    pub(crate) const FUNCTION_CALL: u32 = 57;
    pub(crate) const VARIABLE: u32 = 59;
    pub(crate) const IMAGE_TEXEL_POINTER: u32 = 60;
    pub(crate) const LOAD: u32 = 61;
    pub(crate) const STORE: u32 = 62;
    pub(crate) const COPY_MEMORY: u32 = 63;
    pub(crate) const COPY_MEMORY_SIZED: u32 = 64;
    pub(crate) const ACCESS_CHAIN: u32 = 65;
    pub(crate) const IN_BOUNDS_ACCESS_CHAIN: u32 = 66;
    pub(crate) const DECORATE: u32 = 71;
    pub(crate) const MEMBER_DECORATE: u32 = 72;
    pub(crate) const VECTOR_SHUFFLE: u32 = 79;
    pub(crate) const COMPOSITE_CONSTRUCT: u32 = 80;
    pub(crate) const COMPOSITE_EXTRACT: u32 = 81;
    pub(crate) const COMPOSITE_INSERT: u32 = 82;
    pub(crate) const COPY_OBJECT: u32 = 83;
    pub(crate) const SAMPLED_IMAGE: u32 = 86;
    pub(crate) const IMAGE_SAMPLE_DREF_IMPLICIT_LOD: u32 = 89;
    pub(crate) const IMAGE_SAMPLE_DREF_EXPLICIT_LOD: u32 = 90;
    pub(crate) const IMAGE_SAMPLE_PROJ_DREF_IMPLICIT_LOD: u32 = 93;
    pub(crate) const IMAGE_SAMPLE_PROJ_DREF_EXPLICIT_LOD: u32 = 94;
    pub(crate) const IMAGE_FETCH: u32 = 95;
    pub(crate) const IMAGE_DREF_GATHER: u32 = 97;
    pub(crate) const IMAGE_READ: u32 = 98;
    pub(crate) const IMAGE_WRITE: u32 = 99;
    pub(crate) const BITCAST: u32 = 124;
    pub(crate) const F_SUB: u32 = 131;
    pub(crate) const F_MUL: u32 = 133;
    pub(crate) const F_DIV: u32 = 136;
    pub(crate) const SELECT: u32 = 169;
    pub(crate) const ATOMIC_STORE: u32 = 228;
    pub(crate) const PHI: u32 = 245;
    pub(crate) const LOOP_MERGE: u32 = 246;
    pub(crate) const SELECTION_MERGE: u32 = 247;
    pub(crate) const LABEL: u32 = 248;
    pub(crate) const BRANCH: u32 = 249;
    pub(crate) const BRANCH_CONDITIONAL: u32 = 250;
    pub(crate) const SWITCH: u32 = 251;
    pub(crate) const KILL: u32 = 252;
    pub(crate) const RETURN: u32 = 253;
    pub(crate) const RETURN_VALUE: u32 = 254;
    pub(crate) const UNREACHABLE: u32 = 255;
    pub(crate) const LIFETIME_START: u32 = 256;
    pub(crate) const LIFETIME_STOP: u32 = 257;
    pub(crate) const IMAGE_SPARSE_SAMPLE_DREF_IMPLICIT_LOD: u32 = 307;
    pub(crate) const IMAGE_SPARSE_SAMPLE_DREF_EXPLICIT_LOD: u32 = 308;
    pub(crate) const IMAGE_SPARSE_DREF_GATHER: u32 = 315;
    pub(crate) const NO_LINE: u32 = 317;
    pub(crate) const IMAGE_SPARSE_READ: u32 = 320;
    pub(crate) const DECORATE_ID: u32 = 332;
    pub(crate) const DECORATE_STRING: u32 = 5632;
    pub(crate) const MEMBER_DECORATE_STRING: u32 = 5633;

    /// Depth-reference sampling opcodes (`OpImageSampleDref*`, `OpImageSampleProjDref*`,
    /// `OpImageDrefGather`).
    pub(crate) const DEPTH_REFERENCE_SAMPLING: [u32; 5] = [
        IMAGE_SAMPLE_DREF_IMPLICIT_LOD,
        IMAGE_SAMPLE_DREF_EXPLICIT_LOD,
        IMAGE_SAMPLE_PROJ_DREF_IMPLICIT_LOD,
        IMAGE_SAMPLE_PROJ_DREF_EXPLICIT_LOD,
        IMAGE_DREF_GATHER,
    ];
}

/// SPIR-V capability values.
pub(crate) mod cap {
    pub(crate) const STORAGE_IMAGE_EXTENDED_FORMATS: u32 = 42;
}

/// SPIR-V storage class values.
pub(crate) mod storage_class {
    pub(crate) const UNIFORM_CONSTANT: u32 = 0;
    pub(crate) const INPUT: u32 = 1;
    pub(crate) const UNIFORM: u32 = 2;
    pub(crate) const OUTPUT: u32 = 3;
    pub(crate) const FUNCTION: u32 = 7;
    pub(crate) const STORAGE_BUFFER: u32 = 12;
}

/// SPIR-V decoration values.
pub(crate) mod decoration {
    pub(crate) const RELAXED_PRECISION: u32 = 0;
    pub(crate) const BLOCK: u32 = 2;
    pub(crate) const BUFFER_BLOCK: u32 = 3;
    pub(crate) const ARRAY_STRIDE: u32 = 6;
    pub(crate) const MATRIX_STRIDE: u32 = 7;
    pub(crate) const BUILTIN: u32 = 11;
    pub(crate) const FLAT: u32 = 14;
    pub(crate) const PATCH: u32 = 15;
    pub(crate) const NON_WRITABLE: u32 = 24;
    pub(crate) const NON_READABLE: u32 = 25;
    pub(crate) const LOCATION: u32 = 30;
    pub(crate) const BINDING: u32 = 33;
    pub(crate) const DESCRIPTOR_SET: u32 = 34;
    pub(crate) const OFFSET: u32 = 35;
    pub(crate) const HLSL_SEMANTIC: u32 = 5635;
}

/// SPIR-V BuiltIn decoration operand values.
pub(crate) mod builtin {
    pub(crate) const POSITION: u32 = 0;
    pub(crate) const VERTEX_ID: u32 = 5;
    pub(crate) const INSTANCE_ID: u32 = 6;
    pub(crate) const TESS_COORD: u32 = 13;
    pub(crate) const FRAG_COORD: u32 = 15;
    pub(crate) const FRONT_FACING: u32 = 17;
    pub(crate) const FRAG_DEPTH: u32 = 22;
    pub(crate) const VERTEX_INDEX: u32 = 42;
    pub(crate) const INSTANCE_INDEX: u32 = 43;
}

/// SPIR-V `OpTypeImage` Dim values.
pub(crate) mod dim {
    pub(crate) const DIM_2D: u32 = 1;
}

/// SPIR-V ExecutionMode values (SPIR-V 1.6 core grammar).
pub(crate) mod exec_mode {
    pub(crate) const SPACING_EQUAL: u32 = 1;
    pub(crate) const SPACING_FRACTIONAL_EVEN: u32 = 2;
    pub(crate) const SPACING_FRACTIONAL_ODD: u32 = 3;
    pub(crate) const VERTEX_ORDER_CW: u32 = 4;
    pub(crate) const VERTEX_ORDER_CCW: u32 = 5;
    pub(crate) const POINT_MODE: u32 = 10;
    pub(crate) const INPUT_POINTS: u32 = 19;
    pub(crate) const INPUT_LINES: u32 = 20;
    pub(crate) const INPUT_LINES_ADJACENCY: u32 = 21;
    pub(crate) const TRIANGLES: u32 = 22;
    pub(crate) const INPUT_TRIANGLES_ADJACENCY: u32 = 23;
    pub(crate) const QUADS: u32 = 24;
    pub(crate) const ISOLINES: u32 = 25;
    pub(crate) const OUTPUT_VERTICES: u32 = 26;
}

/// Decoded 5-word SPIR-V binary header.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Header {
    pub(crate) version: u32,
    pub(crate) generator: u32,
    pub(crate) bound: u32,
    pub(crate) schema: u32,
}

/// Decoded `OpEntryPoint` instruction view.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(crate) struct EntryPoint<'a> {
    pub(crate) execution_model: u32,
    pub(crate) function_id: u32,
    pub(crate) name: String,
    pub(crate) interface: &'a [u32],
}

/// Extracts the 16-bit opcode from an instruction's first word.
#[inline]
pub(crate) const fn opcode(first_word: u32) -> u32 {
    first_word & 0xffff
}

/// Extracts the 16-bit word count from an instruction's first word.
#[inline]
pub(crate) const fn word_count(first_word: u32) -> usize {
    (first_word >> 16) as usize
}

/// Packs `(word_count, opcode)` into a SPIR-V instruction header word.
#[inline]
pub(crate) const fn encode_header(count: usize, op: u32) -> u32 {
    ((count as u32) << 16) | (op & 0xffff)
}

/// Validates a SPIR-V binary's 5-word header.
pub(crate) fn validate_header(words: &[u32]) -> Result<Header> {
    if words.len() < HEADER_WORDS {
        bail!("empty SPIR-V");
    }
    if words[0] != MAGIC {
        bail!("malformed SPIR-V: invalid magic 0x{:08x}", words[0]);
    }
    if words[4] != 0 {
        bail!("malformed SPIR-V: unsupported schema {}", words[4]);
    }
    Ok(Header {
        version: words[1],
        generator: words[2],
        bound: words[BOUND_WORD],
        schema: words[4],
    })
}

/// Decodes a NUL-terminated UTF-8 SPIR-V literal string from little-endian 32-bit words.
pub(crate) fn decode_string(words: &[u32]) -> String {
    let mut bytes = Vec::with_capacity(words.len() * 4);
    for &w in words {
        let le = w.to_le_bytes();
        if let Some(nul) = le.iter().position(|&b| b == 0) {
            bytes.extend_from_slice(&le[..nul]);
            break;
        }
        bytes.extend_from_slice(&le);
    }
    match String::from_utf8(bytes) {
        Ok(s) => s,
        Err(e) => String::from_utf8_lossy(e.as_bytes()).into_owned(),
    }
}

/// Counts how many 32-bit words a NUL-terminated SPIR-V string literal consumes in `words`,
/// returning `None` if no NUL terminator appears within `words`.
pub(crate) fn string_word_len(words: &[u32]) -> Option<usize> {
    for (idx, &w) in words.iter().enumerate() {
        if w.to_le_bytes().contains(&0) {
            return Some(idx + 1);
        }
    }
    None
}

/// Appends a NUL-terminated, 4-byte-padded SPIR-V literal string directly into `out`.
pub(crate) fn encode_string_words(text: &str, out: &mut Vec<u32>) {
    let bytes = text.as_bytes();
    let mut chunks = bytes.chunks_exact(4);
    for chunk in &mut chunks {
        out.push(u32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]));
    }
    let rem = chunks.remainder();
    let mut tail = [0u8; 4];
    tail[..rem.len()].copy_from_slice(rem);
    out.push(u32::from_le_bytes(tail));
}

/// Appends an `OpName <id> <name>` instruction directly into `out`.
pub(crate) fn push_name_instruction(id: u32, name: &str, out: &mut Vec<u32>) {
    let start = out.len();
    out.push(0);
    out.push(id);
    encode_string_words(name, out);
    let count = out.len() - start;
    out[start] = encode_header(count, op::NAME);
}

/// Converts a SPIR-V word slice to little-endian bytes with a single pre-sized allocation.
pub(crate) fn words_to_le_bytes(words: &[u32]) -> Vec<u8> {
    let mut bytes = Vec::with_capacity(words.len() * 4);
    for &w in words {
        bytes.extend_from_slice(&w.to_le_bytes());
    }
    bytes
}

/// A borrowed view of a single validated SPIR-V instruction within a module word slice.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Inst<'a> {
    pub(crate) offset: usize,
    pub(crate) words: &'a [u32],
}

impl<'a> Inst<'a> {
    #[inline]
    pub(crate) fn op(self) -> u32 {
        opcode(self.words[0])
    }

    #[inline]
    pub(crate) fn len(self) -> usize {
        self.words.len()
    }

    #[inline]
    pub(crate) fn slice(self) -> &'a [u32] {
        self.words
    }

    /// Parses `OpName <target> <literal_string>`.
    pub(crate) fn as_name(self) -> Option<(u32, String)> {
        (self.op() == op::NAME && self.len() >= 3)
            .then(|| (self.words[1], decode_string(&self.words[2..])))
    }

    /// Parses `OpMemberName <struct_id> <member> <literal_string>`.
    pub(crate) fn as_member_name(self) -> Option<(u32, u32, String)> {
        (self.op() == op::MEMBER_NAME && self.len() >= 4).then(|| {
            (
                self.words[1],
                self.words[2],
                decode_string(&self.words[3..]),
            )
        })
    }

    /// Parses `OpExtension <name>`.
    pub(crate) fn as_extension(self) -> Option<String> {
        (self.op() == op::EXTENSION && self.len() >= 2).then(|| decode_string(&self.words[1..]))
    }

    /// Parses `OpEntryPoint <execution_model> <entry_point> <name> [<interface>...]`.
    pub(crate) fn as_entry_point(self) -> Option<EntryPoint<'a>> {
        if self.op() != op::ENTRY_POINT || self.len() < 4 {
            return None;
        }
        let name_words = string_word_len(&self.words[3..])?;
        let name = decode_string(&self.words[3..3 + name_words]);
        let interface = &self.words[3 + name_words..];
        Some(EntryPoint {
            execution_model: self.words[1],
            function_id: self.words[2],
            name,
            interface,
        })
    }

    /// Parses `OpDecorate <target> <decoration> [<literals>...]`.
    #[inline]
    pub(crate) fn as_decorate(self) -> Option<(u32, u32, &'a [u32])> {
        (self.op() == op::DECORATE && self.len() >= 3)
            .then(|| (self.words[1], self.words[2], &self.words[3..]))
    }

    /// Parses `OpMemberDecorate <struct_id> <member> <decoration> [<literals>...]`.
    #[inline]
    pub(crate) fn as_member_decorate(self) -> Option<(u32, u32, u32, &'a [u32])> {
        (self.op() == op::MEMBER_DECORATE && self.len() >= 4).then(|| {
            (
                self.words[1],
                self.words[2],
                self.words[3],
                &self.words[4..],
            )
        })
    }

    /// Parses `OpDecorateString <target> HlslSemanticGOOGLE <literal_string>`, uppercasing the
    /// semantic name.
    pub(crate) fn as_hlsl_semantic(self) -> Option<(u32, String)> {
        (self.op() == op::DECORATE_STRING
            && self.len() >= 4
            && self.words[2] == decoration::HLSL_SEMANTIC)
            .then(|| {
                (
                    self.words[1],
                    decode_string(&self.words[3..]).to_ascii_uppercase(),
                )
            })
    }
}

/// Zero-allocation cursor over instructions in a validated SPIR-V word stream.
pub(crate) struct InstIter<'a> {
    words: &'a [u32],
    offset: usize,
}

impl<'a> Iterator for InstIter<'a> {
    type Item = Result<Inst<'a>>;

    #[inline]
    fn next(&mut self) -> Option<Self::Item> {
        if self.offset >= self.words.len() {
            return None;
        }
        let at = self.offset;
        let count = word_count(self.words[at]);
        if count == 0 || at + count > self.words.len() {
            self.offset = self.words.len();
            return Some(Err(anyhow::anyhow!("malformed SPIR-V")));
        }
        self.offset = at + count;
        Some(Ok(Inst {
            offset: at,
            words: &self.words[at..at + count],
        }))
    }
}

/// Validates the SPIR-V header and returns a zero-allocation iterator over every instruction.
pub(crate) fn iter_instructions(words: &[u32]) -> Result<InstIter<'_>> {
    validate_header(words)?;
    Ok(InstIter {
        words,
        offset: HEADER_WORDS,
    })
}

/// Validates a SPIR-V module and returns each instruction's `(word_offset, word_count)`.
pub(crate) fn instructions(words: &[u32]) -> Result<Vec<(usize, usize)>> {
    let iter = iter_instructions(words)?;
    let mut list = Vec::with_capacity((words.len() - HEADER_WORDS) / 3);
    for inst in iter {
        let inst = inst?;
        list.push((inst.offset, inst.len()));
    }
    Ok(list)
}

/// Patch builder for emitting rewritten SPIR-V modules while tracking the ID bound.
pub(crate) struct ModuleBuilder {
    words: Vec<u32>,
    bound: u32,
}

impl ModuleBuilder {
    /// Copies the validated 5-word header from `source` and reserves `source.len() + extra_words`.
    pub(crate) fn from_header(source: &[u32], extra_words: usize) -> Result<Self> {
        let header = validate_header(source)?;
        let mut words = Vec::with_capacity(source.len() + extra_words);
        words.extend_from_slice(&source[..HEADER_WORDS]);
        Ok(Self {
            words,
            bound: header.bound,
        })
    }

    #[inline]
    pub(crate) fn set_bound(&mut self, bound: u32) {
        self.bound = bound;
    }

    #[inline]
    pub(crate) fn fresh_id(&mut self) -> u32 {
        let id = self.bound;
        self.bound += 1;
        id
    }

    #[inline]
    pub(crate) fn len(&self) -> usize {
        self.words.len()
    }

    #[inline]
    pub(crate) fn push_raw(&mut self, inst: &[u32]) {
        self.words.extend_from_slice(inst);
    }

    /// Copies `inst` and overwrites word `index` in place with `value` (zero extra allocations).
    #[inline]
    pub(crate) fn push_patched(&mut self, inst: &[u32], index: usize, value: u32) {
        let start = self.words.len();
        self.words.extend_from_slice(inst);
        self.words[start + index] = value;
    }

    /// Copies `inst` and overwrites two word slots in place (zero extra allocations).
    #[inline]
    pub(crate) fn push_patched2(
        &mut self,
        inst: &[u32],
        index1: usize,
        value1: u32,
        index2: usize,
        value2: u32,
    ) {
        let start = self.words.len();
        self.words.extend_from_slice(inst);
        self.words[start + index1] = value1;
        self.words[start + index2] = value2;
    }

    #[inline]
    pub(crate) fn push_op(&mut self, opcode: u32, operands: &[u32]) {
        self.words.push(encode_header(1 + operands.len(), opcode));
        self.words.extend_from_slice(operands);
    }

    #[inline]
    pub(crate) fn push_decorate(&mut self, target: u32, dec: u32, operands: &[u32]) {
        self.words
            .push(encode_header(3 + operands.len(), op::DECORATE));
        self.words.push(target);
        self.words.push(dec);
        self.words.extend_from_slice(operands);
    }

    #[inline]
    pub(crate) fn push_member_decorate(
        &mut self,
        target: u32,
        member: u32,
        dec: u32,
        operands: &[u32],
    ) {
        self.words
            .push(encode_header(4 + operands.len(), op::MEMBER_DECORATE));
        self.words.push(target);
        self.words.push(member);
        self.words.push(dec);
        self.words.extend_from_slice(operands);
    }

    #[inline]
    pub(crate) fn push_name(&mut self, target: u32, name: &str) {
        push_name_instruction(target, name, &mut self.words);
    }

    #[inline]
    pub(crate) fn words_mut(&mut self) -> &mut Vec<u32> {
        &mut self.words
    }

    /// Updates the header ID bound word and returns the finished SPIR-V module.
    #[inline]
    pub(crate) fn finish(mut self) -> Vec<u32> {
        self.words[BOUND_WORD] = self.bound;
        self.words
    }
}

#[cfg(test)]
#[path = "spirv_tests.rs"]
mod tests;
