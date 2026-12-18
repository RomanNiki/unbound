//! Matrix `lerp(a, b, s)` lowered to per-row vector `lerp` calls.
//!
//! HLSL allows `lerp` on matrix types (for example `lerp(_GameVP, _GameVP_2, unity_StereoEyeIndex)`
//! in UI soft-mask shaders). glslang compiles a matrix `lerp` to `OpExtInst %matCxR GLSL.std.450
//! FMix`, which SPIR-V legalization rejects because `FMix` only accepts float scalar or vector
//! result types. Rewriting matrix-typed `lerp` calls to an overloaded `unbound_mat_lerp` helper
//! that applies `lerp` row by row produces valid SPIR-V with identical semantics and evaluates each
//! argument once.

use std::borrow::Cow;
use std::collections::HashMap;

use crate::matrix_casts::float_matrix;
#[cfg(test)]
use crate::scopes::tokens;
use crate::scopes::{Kind, Token, edit, text};

/// Single-precision / half-precision float scalar names accepted as `matrix<T, R, C>` elements
/// (excludes `double`, which does not match our `floatRxC` helper overloads).
fn is_supported_float_scalar(word: &str) -> bool {
    matches!(
        word,
        "float" | "half" | "min16float" | "min10float" | "real" | "fixed"
    )
}

/// Whether `word` names a single/half-precision float matrix type with `2..=4` rows and columns
/// (excluding `double`), i.e. the matrix shapes glslang represents as float `OpTypeMatrix`.
fn is_builtin_matrix_type_word(word: &str) -> bool {
    if word == "matrix" {
        return true;
    }
    if word.starts_with("double") || !float_matrix(word) {
        return false;
    }
    let bytes = word.as_bytes();
    let len = bytes.len();
    len >= 3 && bytes[len - 3] >= b'2' && bytes[len - 1] >= b'2'
}

/// Componentwise HLSL intrinsics whose result is matrix-typed if and only if at least one argument
/// is matrix-typed. Our HLSL preamble defines matrix-only overloads for intrinsics like `abs`
/// (since glslang's built-in `abs` covers scalars/vectors), so consulting `self.functions` alone
/// would otherwise misclassify scalar calls like `abs(scale)` as returning a matrix.
fn is_componentwise_intrinsic(word: &str) -> bool {
    matches!(
        word,
        "abs"
            | "sign"
            | "floor"
            | "ceil"
            | "round"
            | "trunc"
            | "frac"
            | "saturate"
            | "sqrt"
            | "rsqrt"
            | "rcp"
            | "sin"
            | "cos"
            | "tan"
            | "asin"
            | "acos"
            | "atan"
            | "atan2"
            | "sinh"
            | "cosh"
            | "tanh"
            | "exp"
            | "exp2"
            | "log"
            | "log2"
            | "radians"
            | "degrees"
            | "min"
            | "max"
            | "clamp"
            | "step"
            | "smoothstep"
            | "fmod"
            | "pow"
            | "mad"
    )
}

/// Whether `word` is an HLSL numeric literal (integer/float/hex/bool) — provably non-matrix.
fn is_numeric_or_bool_literal(word: &str) -> bool {
    matches!(word, "true" | "false") || word.as_bytes().first().is_some_and(|b| b.is_ascii_digit())
}

/// Built-in Unity shader matrix globals that may appear without an explicit declaration in snippets.
fn builtin_var_type(word: &str) -> Option<VarType<'static>> {
    match word {
        "UNITY_MATRIX_MVP"
        | "UNITY_MATRIX_MV"
        | "UNITY_MATRIX_V"
        | "UNITY_MATRIX_P"
        | "UNITY_MATRIX_VP"
        | "UNITY_MATRIX_T_MV"
        | "UNITY_MATRIX_IT_MV"
        | "unity_ObjectToWorld"
        | "unity_WorldToObject"
        | "unity_MatrixVP"
        | "unity_MatrixV"
        | "unity_MatrixInvV"
        | "glstate_matrix_projection"
        | "glstate_matrix_mvp"
        | "glstate_matrix_modelview0" => Some(VarType::Matrix),
        "unity_StereoMatrixP"
        | "unity_StereoMatrixV"
        | "unity_StereoMatrixInvV"
        | "unity_StereoMatrixVP"
        | "unity_StereoMatrixInvVP"
        | "unity_StereoWorldToCamera"
        | "unity_StereoCameraToWorld" => Some(VarType::MatrixArray),
        _ => None,
    }
}

/// Storage / precision / interpolation qualifiers that may precede a type name in HLSL.
fn is_type_qualifier(word: &str) -> bool {
    matches!(
        word,
        "uniform"
            | "const"
            | "static"
            | "extern"
            | "volatile"
            | "precise"
            | "globallycoherent"
            | "groupshared"
            | "in"
            | "out"
            | "inout"
            | "row_major"
            | "column_major"
            | "nointerpolation"
            | "linear"
            | "centroid"
            | "noperspective"
            | "sample"
            | "snorm"
            | "unorm"
    )
}

/// Keywords that can never start a variable/parameter type declaration.
fn is_control_keyword(word: &str) -> bool {
    matches!(
        word,
        "if" | "else"
            | "for"
            | "while"
            | "do"
            | "switch"
            | "case"
            | "default"
            | "return"
            | "break"
            | "continue"
            | "discard"
            | "struct"
            | "cbuffer"
            | "tbuffer"
            | "typedef"
            | "register"
            | "packoffset"
            | "namespace"
            | "class"
            | "interface"
            | "technique"
            | "pass"
            | "true"
            | "false"
    )
}

fn is_punct(source: &str, toks: &[Token], k: usize, p: &str) -> bool {
    toks.get(k)
        .is_some_and(|t| t.kind == Kind::Punct && text(source, t) == p)
}

fn is_word(source: &str, toks: &[Token], k: usize, w: &str) -> bool {
    toks.get(k)
        .is_some_and(|t| t.kind == Kind::Word && text(source, t) == w)
}

/// Index of the matching closing delimiter for `toks[open]` (`(`, `[`, or `{`).
fn match_delim(source: &str, toks: &[Token], open: usize) -> Option<usize> {
    let (up, down) = match text(source, &toks[open]) {
        "(" => ("(", ")"),
        "[" => ("[", "]"),
        "{" => ("{", "}"),
        _ => return None,
    };
    let mut depth = 0usize;
    for (i, t) in toks.iter().enumerate().skip(open) {
        if t.kind == Kind::Punct {
            let s = text(source, t);
            if s == up {
                depth += 1;
            } else if s == down {
                depth -= 1;
                if depth == 0 {
                    return Some(i);
                }
            }
        }
    }
    None
}

/// Matching opening `[` for a closing `]` at `close` within `toks[start..=close]`.
fn match_open_bracket(source: &str, toks: &[Token], start: usize, close: usize) -> Option<usize> {
    if !is_punct(source, toks, close, "]") {
        return None;
    }
    let mut depth = 0usize;
    for i in (start..=close).rev() {
        if toks[i].kind == Kind::Punct {
            match text(source, &toks[i]) {
                "]" => depth += 1,
                "[" => {
                    depth -= 1;
                    if depth == 0 {
                        return Some(i);
                    }
                }
                _ => {}
            }
        }
    }
    None
}

/// Split the token slice inside `(...)` (exclusive of `(` and `)`) into top-level comma-separated
/// argument ranges `(start_tok, end_tok)`.
fn split_args(source: &str, toks: &[Token], open: usize, close: usize) -> Vec<(usize, usize)> {
    let mut args = Vec::new();
    let mut depth = 0usize;
    let mut start = open + 1;
    for i in (open + 1)..close {
        if toks[i].kind == Kind::Punct {
            match text(source, &toks[i]) {
                "(" | "[" | "{" => depth += 1,
                ")" | "]" | "}" => depth = depth.saturating_sub(1),
                "," if depth == 0 => {
                    args.push((start, i));
                    start = i + 1;
                }
                _ => {}
            }
        }
    }
    if start < close {
        args.push((start, close));
    }
    args
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum VarType<'a> {
    Matrix,
    MatrixArray,
    Struct(&'a str),
    StructArray(&'a str),
    NonMatrix,
}

impl<'a> VarType<'a> {
    fn as_array_1d(self) -> Self {
        match self {
            VarType::Matrix => VarType::MatrixArray,
            VarType::Struct(s) => VarType::StructArray(s),
            _ => VarType::NonMatrix,
        }
    }

    fn as_fn_return(self) -> FnReturn<'a> {
        match self {
            VarType::Matrix => FnReturn::Matrix,
            VarType::Struct(s) => FnReturn::Struct(s),
            _ => FnReturn::NonMatrix,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum FnReturn<'a> {
    Matrix,
    Struct(&'a str),
    NonMatrix,
    Ambiguous,
}

impl<'a> FnReturn<'a> {
    fn merge(self, other: Self) -> Self {
        if self == other {
            self
        } else {
            FnReturn::Ambiguous
        }
    }

    fn as_var_type(self) -> VarType<'a> {
        match self {
            FnReturn::Matrix => VarType::Matrix,
            FnReturn::Struct(s) => VarType::Struct(s),
            FnReturn::NonMatrix | FnReturn::Ambiguous => VarType::NonMatrix,
        }
    }
}

struct ScopeState<'a> {
    /// Lexical variable/parameter scopes (`frames[0]` holds globals/cbuffer members).
    frames: Vec<HashMap<&'a str, VarType<'a>>>,
    /// Top-level function return types (overloaded functions with mixed return types become
    /// `FnReturn::Ambiguous` and are never treated as matrix-returning).
    functions: HashMap<&'a str, FnReturn<'a>>,
    /// Per-struct field maps (`struct_name -> { field_name -> VarType }`).
    structs: HashMap<&'a str, HashMap<&'a str, VarType<'a>>>,
    /// Type aliases defined via `typedef <type> <alias>;`.
    typedefs: HashMap<&'a str, VarType<'a>>,
    /// Whether the translation unit declares a user-defined `lerp` function.
    has_user_lerp: bool,
}

impl<'a> ScopeState<'a> {
    fn new() -> Self {
        Self {
            frames: vec![HashMap::new()],
            functions: HashMap::new(),
            structs: HashMap::new(),
            typedefs: HashMap::new(),
            has_user_lerp: false,
        }
    }

    fn declare(&mut self, name: &'a str, ty: VarType<'a>) {
        if let Some(top) = self.frames.last_mut() {
            top.insert(name, ty);
        }
    }

    fn declare_global(&mut self, name: &'a str, ty: VarType<'a>) {
        self.frames[0].insert(name, ty);
    }

    fn declare_function(&mut self, name: &'a str, ret: FnReturn<'a>) {
        if name == "lerp" {
            self.has_user_lerp = true;
        }
        self.functions
            .entry(name)
            .and_modify(|existing| *existing = existing.merge(ret))
            .or_insert(ret);
    }

    fn lookup_var(&self, name: &str) -> Option<VarType<'a>> {
        for frame in self.frames.iter().rev() {
            if let Some(&ty) = frame.get(name) {
                return Some(ty);
            }
        }
        builtin_var_type(name)
    }

    fn is_matrix_var(&self, name: &str) -> bool {
        self.lookup_var(name) == Some(VarType::Matrix)
    }

    /// Parses a type specifier starting at `toks[start]` (no qualifiers), returning
    /// `(VarType, next_tok_idx)` if `toks[start]` is a valid type name.
    fn parse_type_spec(
        &self,
        source: &'a str,
        toks: &[Token],
        start: usize,
    ) -> Option<(VarType<'a>, usize)> {
        let ty_tok = toks.get(start)?;
        if ty_tok.kind != Kind::Word {
            return None;
        }
        let ty_name = text(source, ty_tok);
        if is_control_keyword(ty_name) {
            return None;
        }
        // HLSL `matrix<T, R, C>` template syntax: requires supported float scalar and R,C in 2..=4.
        if ty_name == "matrix" && is_punct(source, toks, start + 1, "<") {
            let mut idx = start + 1;
            let mut d = 0usize;
            let mut close = None;
            while idx < toks.len() {
                if is_punct(source, toks, idx, "<") {
                    d += 1;
                } else if is_punct(source, toks, idx, ">") {
                    d -= 1;
                    if d == 0 {
                        close = Some(idx);
                        break;
                    }
                }
                idx += 1;
            }
            let close = close?;
            let args = split_args(source, toks, start + 1, close);
            let is_supported = args.len() == 3
                && args[0].0 + 1 == args[0].1
                && args[1].0 + 1 == args[1].1
                && args[2].0 + 1 == args[2].1
                && toks[args[0].0].kind == Kind::Word
                && is_supported_float_scalar(text(source, &toks[args[0].0]))
                && matches!(text(source, &toks[args[1].0]), "2" | "3" | "4")
                && matches!(text(source, &toks[args[2].0]), "2" | "3" | "4");
            let vt = if is_supported {
                VarType::Matrix
            } else {
                VarType::NonMatrix
            };
            return Some((vt, close + 1));
        }

        let vt = if is_builtin_matrix_type_word(ty_name) {
            VarType::Matrix
        } else if let Some(&aliased) = self.typedefs.get(ty_name) {
            aliased
        } else if self.structs.contains_key(ty_name) {
            VarType::Struct(ty_name)
        } else {
            VarType::NonMatrix
        };
        Some((vt, start + 1))
    }

    /// Best-effort type resolution for the expression in `toks[start..end]`.
    fn expr_type(&self, source: &'a str, toks: &[Token], start: usize, end: usize) -> VarType<'a> {
        if start >= end {
            return VarType::NonMatrix;
        }
        // Strip outer balanced parentheses `(expr)`.
        if is_punct(source, toks, start, "(") && match_delim(source, toks, start) == Some(end - 1) {
            return self.expr_type(source, toks, start + 1, end - 1);
        }
        // Unary prefix `+` / `-`.
        if is_punct(source, toks, start, "+") || is_punct(source, toks, start, "-") {
            return self.expr_type(source, toks, start + 1, end);
        }
        // C-style cast `(Type)expr`.
        if is_punct(source, toks, start, "(")
            && let Some(close) = match_delim(source, toks, start)
            && close + 1 < end
            && let Some((cast_ty, next)) = self.parse_type_spec(source, toks, start + 1)
            && next == close
        {
            return cast_ty;
        }
        // Top-level ternary `cond ? a : b` or binary `+`, `-`, `*`, `/`.
        let mut depth = 0usize;
        let mut qmark = None;
        let mut colon = None;
        let mut binop_pos = None;
        for i in start..end {
            if toks[i].kind == Kind::Punct {
                match text(source, &toks[i]) {
                    "(" | "[" | "{" => depth += 1,
                    ")" | "]" | "}" => depth = depth.saturating_sub(1),
                    "?" if depth == 0 && qmark.is_none() => qmark = Some(i),
                    ":" if depth == 0 && qmark.is_some() && colon.is_none() => colon = Some(i),
                    "+" | "-" | "*" | "/" if depth == 0 && i > start => {
                        binop_pos = Some(i);
                    }
                    _ => {}
                }
            }
        }
        if let (Some(q), Some(c)) = (qmark, colon) {
            let lhs = self.expr_type(source, toks, q + 1, c);
            let rhs = self.expr_type(source, toks, c + 1, end);
            if lhs == VarType::Matrix || rhs == VarType::Matrix {
                return VarType::Matrix;
            }
            if matches!(lhs, VarType::Struct(_)) && lhs == rhs {
                return lhs;
            }
            return VarType::NonMatrix;
        }
        if let Some(op) = binop_pos {
            let lhs = self.expr_type(source, toks, start, op);
            let rhs = self.expr_type(source, toks, op + 1, end);
            return if lhs == VarType::Matrix || rhs == VarType::Matrix {
                VarType::Matrix
            } else {
                VarType::NonMatrix
            };
        }
        // Single identifier.
        if start + 1 == end && toks[start].kind == Kind::Word {
            return self
                .lookup_var(text(source, &toks[start]))
                .unwrap_or(VarType::NonMatrix);
        }
        // Trailing subscript `base[idx]`:
        // - `MatrixArray[i]` -> `Matrix`
        // - `StructArray(S)[i]` -> `Struct(S)`
        // - `Matrix[row]` -> row vector (`NonMatrix`)
        if end >= start + 3
            && is_punct(source, toks, end - 1, "]")
            && let Some(open) = match_open_bracket(source, toks, start, end - 1)
            && open > start
        {
            return match self.expr_type(source, toks, start, open) {
                VarType::MatrixArray => VarType::Matrix,
                VarType::StructArray(s) => VarType::Struct(s),
                _ => VarType::NonMatrix,
            };
        }
        // Trailing member access `base.field`: resolve `field` strictly within `base`'s struct type.
        if end >= start + 3
            && toks[end - 1].kind == Kind::Word
            && is_punct(source, toks, end - 2, ".")
        {
            if let VarType::Struct(sname) = self.expr_type(source, toks, start, end - 2)
                && let Some(fields) = self.structs.get(sname)
            {
                return fields
                    .get(text(source, &toks[end - 1]))
                    .copied()
                    .unwrap_or(VarType::NonMatrix);
            }
            return VarType::NonMatrix;
        }
        // Function call or matrix constructor `name(...)`.
        if toks[start].kind == Kind::Word
            && start + 2 < end
            && is_punct(source, toks, start + 1, "(")
            && match_delim(source, toks, start + 1) == Some(end - 1)
        {
            let callee = text(source, &toks[start]);
            if is_builtin_matrix_type_word(callee)
                || self.typedefs.get(callee) == Some(&VarType::Matrix)
            {
                return VarType::Matrix;
            }
            if callee == "transpose" {
                return VarType::Matrix;
            }
            if callee == "lerp" {
                let args = split_args(source, toks, start + 1, end - 1);
                if args.len() == 3
                    && (self.expr_type(source, toks, args[0].0, args[0].1) == VarType::Matrix
                        || self.expr_type(source, toks, args[1].0, args[1].1) == VarType::Matrix)
                {
                    return VarType::Matrix;
                }
                return VarType::NonMatrix;
            }
            if callee == "mul" {
                let args = split_args(source, toks, start + 1, end - 1);
                if args.len() == 2
                    && self.expr_type(source, toks, args[0].0, args[0].1) == VarType::Matrix
                    && self.expr_type(source, toks, args[1].0, args[1].1) == VarType::Matrix
                {
                    return VarType::Matrix;
                }
                return VarType::NonMatrix;
            }
            if is_componentwise_intrinsic(callee) {
                let args = split_args(source, toks, start + 1, end - 1);
                if args
                    .iter()
                    .any(|&(a, b)| self.expr_type(source, toks, a, b) == VarType::Matrix)
                {
                    return VarType::Matrix;
                }
                return VarType::NonMatrix;
            }
            if let Some(&ret) = self.functions.get(callee) {
                return ret.as_var_type();
            }
        }
        VarType::NonMatrix
    }

    /// Whether `toks[start..end]` is provably a non-matrix expression (numeric literal, known
    /// non-matrix variable/swizzle/call), used to guard `by_lhs` against rewriting scalar splats
    /// like `float4x4 res = lerp(0.0, 1.0, t);`.
    fn expr_is_known_non_matrix(
        &self,
        source: &'a str,
        toks: &[Token],
        start: usize,
        end: usize,
    ) -> bool {
        if start >= end {
            return true;
        }
        if is_punct(source, toks, start, "(") && match_delim(source, toks, start) == Some(end - 1) {
            return self.expr_is_known_non_matrix(source, toks, start + 1, end - 1);
        }
        if is_punct(source, toks, start, "+") || is_punct(source, toks, start, "-") {
            return self.expr_is_known_non_matrix(source, toks, start + 1, end);
        }
        // Numeric literal (`0`, `1.0`, `1.0f`, `.5`, `true`, `false`).
        if toks[start].kind == Kind::Word && is_numeric_or_bool_literal(text(source, &toks[start]))
        {
            return true;
        }
        if is_punct(source, toks, start, ".")
            && start + 1 < end
            && toks[start + 1].kind == Kind::Word
            && is_numeric_or_bool_literal(text(source, &toks[start + 1]))
        {
            return true;
        }
        // Single declared non-matrix identifier (local, param, or global).
        if start + 1 == end && toks[start].kind == Kind::Word {
            return matches!(
                self.lookup_var(text(source, &toks[start])),
                Some(VarType::NonMatrix | VarType::Struct(_) | VarType::StructArray(_))
            );
        }
        // Known scalar/vector constructor (`float4(...)`, `half2(...)`, etc.) or non-matrix function.
        if toks[start].kind == Kind::Word
            && start + 2 < end
            && is_punct(source, toks, start + 1, "(")
            && match_delim(source, toks, start + 1) == Some(end - 1)
        {
            let callee = text(source, &toks[start]);
            if self.expr_type(source, toks, start, end) == VarType::Matrix {
                return false;
            }
            if is_componentwise_intrinsic(callee) {
                let args = split_args(source, toks, start + 1, end - 1);
                return !args.is_empty()
                    && args
                        .iter()
                        .all(|&(a, b)| self.expr_is_known_non_matrix(source, toks, a, b));
            }
            if is_supported_float_scalar(callee)
                || matches!(
                    callee,
                    "float2"
                        | "float3"
                        | "float4"
                        | "half2"
                        | "half3"
                        | "half4"
                        | "fixed2"
                        | "fixed3"
                        | "fixed4"
                        | "real2"
                        | "real3"
                        | "real4"
                        | "int"
                        | "int2"
                        | "int3"
                        | "int4"
                        | "uint"
                        | "uint2"
                        | "uint3"
                        | "uint4"
                        | "bool"
                        | "bool2"
                        | "bool3"
                        | "bool4"
                )
                || matches!(
                    self.functions.get(callee),
                    Some(FnReturn::NonMatrix | FnReturn::Struct(_))
                )
            {
                return true;
            }
        }
        false
    }
}

/// Checks if `toks[k]` starts a type declaration `qual* TypeName Ident ...`, returning
/// `(base_var_type, first_ident_index)` if so.
fn parse_decl_head<'a>(
    source: &'a str,
    toks: &[Token],
    k: usize,
    state: &ScopeState<'a>,
) -> Option<(VarType<'a>, usize)> {
    let mut i = k;
    while i < toks.len() && toks[i].kind == Kind::Word && is_type_qualifier(text(source, &toks[i]))
    {
        i += 1;
    }
    // Optional leading `struct` keyword in `struct Pair p = ...;` (not `struct Pair { ... }`).
    if is_word(source, toks, i, "struct") {
        i += 1;
    }
    let (base_ty, ident_idx) = state.parse_type_spec(source, toks, i)?;
    let name_tok = toks.get(ident_idx)?;
    if name_tok.kind != Kind::Word || is_control_keyword(text(source, name_tok)) {
        return None;
    }
    // Distinguish declaration `Type name` from expression or statement continuation:
    // the token after `name` must be `;`, `,`, `=`, `(`, `[`, `:`, `)`.
    let after = toks.get(ident_idx + 1)?;
    if after.kind != Kind::Punct
        || !matches!(text(source, after), ";" | "," | "=" | "(" | "[" | ":" | ")")
    {
        return None;
    }
    Some((base_ty, ident_idx))
}

/// Adjusts `base_ty` when a declarator is followed by array brackets (`name[N]`).
/// Single-dimension `[...]` produces `MatrixArray` / `StructArray`; multi-dimensional `[][]`
/// falls back to `NonMatrix` conservatively.
fn apply_declarator_brackets<'a>(
    source: &str,
    toks: &[Token],
    name_idx: usize,
    base_ty: VarType<'a>,
) -> VarType<'a> {
    if !is_punct(source, toks, name_idx + 1, "[") {
        return base_ty;
    }
    let Some(close) = match_delim(source, toks, name_idx + 1) else {
        return VarType::NonMatrix;
    };
    if is_punct(source, toks, close + 1, "[") {
        VarType::NonMatrix
    } else {
        base_ty.as_array_1d()
    }
}

/// Fast substring guard to skip tokenizing shaders that cannot possibly contain a matrix `lerp`.
pub(crate) fn matrix_lerp_may_apply(source: &str) -> bool {
    source.contains("lerp")
        && (source.contains("2x")
            || source.contains("3x")
            || source.contains("4x")
            || source.contains("matrix")
            || source.contains("UNITY_MATRIX_")
            || source.contains("unity_")
            || source.contains("glstate_matrix_"))
}

/// Rewrites matrix-typed `lerp(a, b, s)` calls to `unbound_mat_lerp(a, b, s)` and prepends the
/// per-row helper overloads. Returns `Cow::Borrowed` without allocating when no matrix `lerp` is
/// present.
#[cfg(test)]
fn matrix_lerp_cow(source: &str) -> Cow<'_, str> {
    if !matrix_lerp_may_apply(source) {
        return Cow::Borrowed(source);
    }
    let toks = tokens(source);
    matrix_lerp_with_tokens(source, &toks)
}

/// Same as [`matrix_lerp_cow`], reusing a precomputed token slice from [`crate::scopes::tokens`].
pub(crate) fn matrix_lerp_with_tokens<'a>(source: &'a str, toks: &[Token]) -> Cow<'a, str> {
    if !matrix_lerp_may_apply(source) {
        return Cow::Borrowed(source);
    }

    let mut state = ScopeState::new();
    let mut rewrites: Vec<usize> = Vec::new();
    // Pending parameters to inject into the next `{` (function body).
    let mut pending_params: Vec<(&'a str, VarType<'a>)> = Vec::new();
    // Track block kind per `{` so `struct`, `cbuffer`, `for`, and normal blocks behave accurately.
    #[derive(Clone, Copy, PartialEq, Eq)]
    enum BlockKind<'a> {
        Normal { pop_extra_for_frame: bool },
        Struct(Option<&'a str>),
        CBuffer,
        FnBody { returns_matrix: bool },
    }
    let mut block_stack: Vec<BlockKind<'a>> = Vec::new();
    let mut next_block_kind = BlockKind::Normal {
        pop_extra_for_frame: false,
    };
    // Active `for (` header close indices so we know when the header ends and the loop body starts.
    let mut for_header_closes: Vec<usize> = Vec::new();
    // Set right after a `for (...)` closing `)` until the loop body (`{...}` or single statement) ends.
    let mut pending_for_body_frame = false;
    let mut stmt_start = true;
    let mut k = 0usize;

    while k < toks.len() {
        let t = &toks[k];

        // Leading HLSL attributes `[earlydepthstencil]`, `[numthreads(8, 8, 1)]`, `[unroll]`, etc.
        // preserve `stmt_start = true` so the following declaration/function is parsed normally.
        if stmt_start
            && t.kind == Kind::Punct
            && text(source, t) == "["
            && let Some(close) = match_delim(source, toks, k)
        {
            k = close + 1;
            continue;
        }

        // Closing `)` of a `for (init; cond; step)` header: the next token starts the loop body.
        if for_header_closes.last() == Some(&k) {
            for_header_closes.pop();
            pending_for_body_frame = true;
            stmt_start = true;
            k += 1;
            continue;
        }

        if t.kind == Kind::Punct {
            let p = text(source, t);
            match p {
                "{" => {
                    let mut bk = next_block_kind;
                    next_block_kind = BlockKind::Normal {
                        pop_extra_for_frame: false,
                    };
                    if pending_for_body_frame && matches!(bk, BlockKind::Normal { .. }) {
                        bk = BlockKind::Normal {
                            pop_extra_for_frame: true,
                        };
                        pending_for_body_frame = false;
                    }
                    block_stack.push(bk);
                    if !matches!(bk, BlockKind::CBuffer) {
                        state.frames.push(HashMap::new());
                    }
                    if matches!(bk, BlockKind::FnBody { .. }) {
                        for (pname, pty) in pending_params.drain(..) {
                            state.declare(pname, pty);
                        }
                    } else {
                        pending_params.clear();
                    }
                    stmt_start = true;
                    k += 1;
                    continue;
                }
                "}" => {
                    if let Some(bk) = block_stack.pop() {
                        if !matches!(bk, BlockKind::CBuffer) && state.frames.len() > 1 {
                            state.frames.pop();
                        }
                        if matches!(
                            bk,
                            BlockKind::Normal {
                                pop_extra_for_frame: true
                            }
                        ) && state.frames.len() > 1
                        {
                            state.frames.pop();
                        }
                    }
                    stmt_start = true;
                    k += 1;
                    continue;
                }
                ";" => {
                    pending_params.clear();
                    next_block_kind = BlockKind::Normal {
                        pop_extra_for_frame: false,
                    };
                    if pending_for_body_frame && state.frames.len() > 1 {
                        state.frames.pop();
                        pending_for_body_frame = false;
                    }
                    stmt_start = true;
                    k += 1;
                    continue;
                }
                _ => {}
            }
        }

        // `for (` opens a scoped frame for the init declaration and sets `stmt_start = true`.
        if stmt_start
            && is_word(source, toks, k, "for")
            && is_punct(source, toks, k + 1, "(")
            && let Some(close) = match_delim(source, toks, k + 1)
        {
            state.frames.push(HashMap::new());
            for_header_closes.push(close);
            stmt_start = true;
            k += 2;
            continue;
        }

        // `else` begins a new statement (e.g. `else float4x4 m = ...;` or `else return lerp(...);`).
        if is_word(source, toks, k, "else") {
            stmt_start = true;
            k += 1;
            continue;
        }

        // `case <expr>:` / `default:` begins a new statement after `:`.
        if stmt_start && (is_word(source, toks, k, "case") || is_word(source, toks, k, "default")) {
            let mut j = k + 1;
            while j < toks.len()
                && !is_punct(source, toks, j, ":")
                && !is_punct(source, toks, j, ";")
            {
                j += 1;
            }
            if is_punct(source, toks, j, ":") {
                stmt_start = true;
                k = j + 1;
                continue;
            }
        }

        // `typedef <type> <alias>;`
        if stmt_start && is_word(source, toks, k, "typedef") {
            let mut j = k + 1;
            while j < toks.len()
                && toks[j].kind == Kind::Word
                && is_type_qualifier(text(source, &toks[j]))
            {
                j += 1;
            }
            if is_word(source, toks, j, "struct") {
                j += 1;
            }
            if let Some((base_ty, alias_idx)) = state.parse_type_spec(source, toks, j)
                && let Some(alias_tok) = toks.get(alias_idx)
                && alias_tok.kind == Kind::Word
            {
                let alias_ty = apply_declarator_brackets(source, toks, alias_idx, base_ty);
                state.typedefs.insert(text(source, alias_tok), alias_ty);
            }
            stmt_start = false;
            k += 1;
            continue;
        }

        // `struct Name { ... }` / `cbuffer Name { ... }`
        if stmt_start && is_word(source, toks, k, "struct") {
            let sname = toks
                .get(k + 1)
                .filter(|tok| tok.kind == Kind::Word)
                .map(|tok| text(source, tok));
            let mut j = k + 1;
            let mut is_def = false;
            while j < toks.len() && !is_punct(source, toks, j, ";") {
                if is_punct(source, toks, j, "{") {
                    is_def = true;
                    break;
                }
                j += 1;
            }
            if is_def {
                if let Some(name) = sname {
                    state.structs.entry(name).or_default();
                }
                next_block_kind = BlockKind::Struct(sname);
                stmt_start = false;
                k += 1;
                continue;
            }
            // Otherwise fall through so `struct Pair p = ...;` is parsed as a variable declaration.
        }
        if stmt_start
            && (is_word(source, toks, k, "cbuffer") || is_word(source, toks, k, "tbuffer"))
        {
            next_block_kind = BlockKind::CBuffer;
            stmt_start = false;
            k += 1;
            continue;
        }

        // Declarations at statement start (or inside `for (` init).
        let current_struct = match block_stack.last() {
            Some(BlockKind::Struct(s)) => Some(*s),
            _ => None,
        };
        let in_cbuffer = block_stack.last() == Some(&BlockKind::CBuffer);
        if stmt_start && let Some((base_ty, ident_idx)) = parse_decl_head(source, toks, k, &state) {
            let name = text(source, &toks[ident_idx]);
            if is_punct(source, toks, ident_idx + 1, "(") {
                // Function declaration or definition: record return type & parse parameters.
                if let Some(close) = match_delim(source, toks, ident_idx + 1) {
                    state.declare_function(name, base_ty.as_fn_return());
                    pending_params.clear();
                    for (ps, pe) in split_args(source, toks, ident_idx + 1, close) {
                        if let Some((pbase, pidx)) = parse_decl_head(source, toks, ps, &state)
                            && pidx < pe
                        {
                            let pty = apply_declarator_brackets(source, toks, pidx, pbase);
                            pending_params.push((text(source, &toks[pidx]), pty));
                        }
                    }
                    // Advance past optional `: SEMANTIC` to see if `{` follows.
                    let mut after = close + 1;
                    if is_punct(source, toks, after, ":") {
                        after += 2;
                    }
                    if is_punct(source, toks, after, "{") {
                        next_block_kind = BlockKind::FnBody {
                            returns_matrix: base_ty == VarType::Matrix,
                        };
                    } else {
                        pending_params.clear();
                    }
                    stmt_start = false;
                    k = close + 1;
                    continue;
                }
            } else {
                // Variable / field / cbuffer declaration (possibly comma-separated).
                let mut cur = ident_idx;
                loop {
                    if cur >= toks.len() || toks[cur].kind != Kind::Word {
                        break;
                    }
                    let vname = text(source, &toks[cur]);
                    let vty = apply_declarator_brackets(source, toks, cur, base_ty);
                    if let Some(opt_sname) = current_struct {
                        if let Some(sname) = opt_sname {
                            state.structs.entry(sname).or_default().insert(vname, vty);
                        }
                    } else if in_cbuffer {
                        state.declare_global(vname, vty);
                    } else {
                        state.declare(vname, vty);
                    }
                    // Scan past `[...]` / `: SEMANTIC` / `= init` up to `,` or `;`.
                    cur += 1;
                    let mut d = 0usize;
                    let mut found_comma = false;
                    while cur < toks.len() {
                        if toks[cur].kind == Kind::Punct {
                            match text(source, &toks[cur]) {
                                "(" | "[" | "{" => d += 1,
                                ")" | "]" | "}" => {
                                    if d == 0 {
                                        break;
                                    }
                                    d -= 1;
                                }
                                "," if d == 0 => {
                                    found_comma = true;
                                    cur += 1;
                                    break;
                                }
                                ";" if d == 0 => break,
                                _ => {}
                            }
                        }
                        cur += 1;
                    }
                    if !found_comma {
                        break;
                    }
                }
                // Continue scanning the initializer tokens for `lerp(...)` calls!
                stmt_start = false;
                k = ident_idx + 1;
                continue;
            }
        }

        // Check for a `lerp(...)` call.
        if t.kind == Kind::Word
            && text(source, t) == "lerp"
            && is_punct(source, toks, k + 1, "(")
            && !(k > 0 && is_punct(source, toks, k - 1, "."))
            && let Some(close) = match_delim(source, toks, k + 1)
        {
            let args = split_args(source, toks, k + 1, close);
            if args.len() == 3 {
                let by_args = state.expr_type(source, toks, args[0].0, args[0].1)
                    == VarType::Matrix
                    || state.expr_type(source, toks, args[1].0, args[1].1) == VarType::Matrix;
                let expr_terminated = toks.get(close + 1).is_some_and(|nt| {
                    nt.kind == Kind::Punct && matches!(text(source, nt), ";" | ",")
                });
                let arg_known_non_matrix = state
                    .expr_is_known_non_matrix(source, toks, args[0].0, args[0].1)
                    || state.expr_is_known_non_matrix(source, toks, args[1].0, args[1].1);
                let by_lhs = if !expr_terminated || arg_known_non_matrix {
                    false
                } else if k >= 2
                    && is_punct(source, toks, k - 1, "=")
                    && !(k >= 3 && is_punct(source, toks, k - 3, "."))
                {
                    toks[k - 2].kind == Kind::Word
                        && state.is_matrix_var(text(source, &toks[k - 2]))
                } else if k >= 1
                    && is_word(source, toks, k - 1, "return")
                    && is_punct(source, toks, close + 1, ";")
                {
                    block_stack.iter().rev().any(|b| {
                        matches!(
                            b,
                            BlockKind::FnBody {
                                returns_matrix: true
                            }
                        )
                    })
                } else {
                    false
                };
                if by_args || by_lhs {
                    rewrites.push(k);
                }
            }
        }

        stmt_start = t.kind == Kind::Punct && matches!(text(source, t), ";" | "{" | "}");
        k += 1;
    }

    if state.has_user_lerp || rewrites.is_empty() {
        return Cow::Borrowed(source);
    }

    let mut removed = Vec::with_capacity(rewrites.len());
    let mut inserts = Vec::with_capacity(rewrites.len() + 1);
    inserts.push((0usize, helpers()));
    for idx in rewrites {
        removed.push(toks[idx].start..toks[idx].end);
        inserts.push((toks[idx].start, "unbound_mat_lerp".to_string()));
    }
    Cow::Owned(edit(source, removed, inserts))
}

/// Generates `unbound_mat_lerp` overloads for every `OpTypeMatrix` float shape (`2x2`..`4x4`) with
/// either a scalar or same-shape matrix blend factor `s`, delegating row-by-row to vector `lerp`.
fn helpers() -> String {
    let mut out = String::with_capacity(2048);
    for rows in 2..=4 {
        for cols in 2..=4 {
            let mat = format!("float{rows}x{cols}");
            // Scalar blend factor `s` (also accepts `int`/`uint`/`half`/`bool` via HLSL conversion).
            out.push_str(&format!(
                "{mat} unbound_mat_lerp({mat} a, {mat} b, float s) {{ return {mat}("
            ));
            for r in 0..rows {
                if r > 0 {
                    out.push_str(", ");
                }
                out.push_str(&format!("lerp(a[{r}], b[{r}], s)"));
            }
            out.push_str("); }\n");

            // Matrix blend factor `s`.
            out.push_str(&format!(
                "{mat} unbound_mat_lerp({mat} a, {mat} b, {mat} s) {{ return {mat}("
            ));
            for r in 0..rows {
                if r > 0 {
                    out.push_str(", ");
                }
                out.push_str(&format!("lerp(a[{r}], b[{r}], s[{r}])"));
            }
            out.push_str("); }\n");
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rewrites_softmask_matrix_lerp_and_leaves_vector_lerp_untouched() {
        let src = r#"
uniform float4x4 _GameVP;
uniform float4x4 _GameVP_2;
uniform float4x4 _GameTVP;
uniform float4x4 _GameTVP_2;
float2 WorldToUv(float4 worldPos, float offset, uint eyeIndex) {
    float4x4 gameVp = lerp(_GameVP, _GameVP_2, eyeIndex);
    float4x4 gameTvp = lerp(_GameTVP, _GameTVP_2, eyeIndex);
    float4 c = mul(gameVp, worldPos);
    float4 g = mul(gameTvp, worldPos);
    return lerp(c.xy, g.xy, offset);
}
"#;
        let out = matrix_lerp_cow(src);
        assert!(out.contains("unbound_mat_lerp(_GameVP, _GameVP_2, eyeIndex)"));
        assert!(out.contains("unbound_mat_lerp(_GameTVP, _GameTVP_2, eyeIndex)"));
        assert!(out.contains("return lerp(c.xy, g.xy, offset);"));
        assert!(!out.contains("unbound_mat_lerp(c.xy"));
    }

    #[test]
    fn respects_lexical_shadowing_and_nested_matrix_lerp() {
        let src = r#"
uniform float4x4 m;
float scalar_fn(float a, float b, float t) {
    float m = a;
    return lerp(m, b, t);
}
float4x4 nested_fn(float4x4 a, float4x4 b, float4x4 c, float t) {
    return lerp(lerp(a, b, t), c, t);
}
"#;
        let out = matrix_lerp_cow(src);
        assert!(out.contains("return lerp(m, b, t);"));
        assert!(out.contains("unbound_mat_lerp(unbound_mat_lerp(a, b, t), c, t)"));
    }

    #[test]
    fn handles_cbuffer_struct_fields_and_typedefs_without_swizzle_false_positives() {
        let src = r#"
typedef float3x4 Mat34;
typedef matrix<float, 4, 4> Mat44;
typedef matrix<float, 1, 4> RowVec4;
cbuffer PerView {
    float4x4 _VP0;
    float4x4 _VP1;
};
struct Pair {
    half2x2 a;
    half2x2 b;
};
struct Other {
    float4 a;
    float4 b;
};
Mat34 blend34(Mat34 x, Mat34 y, float s) {
    return lerp(x, y, s);
}
Mat44 blend44(Mat44 x, Mat44 y, float s) {
    return lerp(x, y, s);
}
RowVec4 blend_row(RowVec4 x, RowVec4 y, float s) {
    return lerp(x, y, s);
}
half2x2 blend_struct(Pair p, float s) {
    return lerp(p.a, p.b, s);
}
float blend_swizzle_and_other_struct(float4 color1, float4 color2, Other o, float s) {
    float alpha = lerp(color1.a, color2.a, s);
    float4 vec = lerp(o.a, o.b, s);
    return alpha + vec.x;
}
float4x4 blend_cb(float s) {
    return lerp(_VP0, _VP1, s);
}
"#;
        let out = matrix_lerp_cow(src);
        assert!(out.contains(
            "Mat34 blend34(Mat34 x, Mat34 y, float s) {\n    return unbound_mat_lerp(x, y, s);"
        ));
        assert!(out.contains(
            "Mat44 blend44(Mat44 x, Mat44 y, float s) {\n    return unbound_mat_lerp(x, y, s);"
        ));
        assert!(out.contains(
            "RowVec4 blend_row(RowVec4 x, RowVec4 y, float s) {\n    return lerp(x, y, s);"
        ));
        assert!(out.contains("return unbound_mat_lerp(p.a, p.b, s);"));
        assert!(out.contains("float alpha = lerp(color1.a, color2.a, s);"));
        assert!(out.contains("float4 vec = lerp(o.a, o.b, s);"));
        assert!(out.contains("return unbound_mat_lerp(_VP0, _VP1, s);"));
    }

    #[test]
    fn guards_by_lhs_against_compound_rhs_member_assign_and_scalar_splat() {
        let src = r#"
uniform float4x4 m;
struct Out { float4 m; };
float4x4 compound_rhs(float s1, float s2, float t) {
    float4x4 res = lerp(s1, s2, t) * m;
    return lerp(s1, s2, t) * res;
}
Out member_assign(float4 v1, float4 v2, float t) {
    Out o;
    o.m = lerp(v1, v2, t);
    return o;
}
float4x4 scalar_splat(float t) {
    float4x4 res = lerp(0.0, 1.0, t);
    return res;
}
"#;
        assert!(matches!(matrix_lerp_cow(src), Cow::Borrowed(_)));
    }

    #[test]
    fn handles_attributes_for_loop_shadowing_else_and_overloaded_functions() {
        let src = r#"
uniform float4x4 m;
float4 Foo(float x) { return float4(x, x, x, x); }
float4x4 Foo(int i) { return m; }
[earlydepthstencil]
float4 frag(float4 m, float4 c, float t) : SV_Target {
    float4 r = lerp(m, c, t);
    for (float m = 0.0; m < 1.0; m += 0.5) {
        r += lerp(m, t, 0.5);
    }
    return lerp(Foo(0.5), r, t);
}
"#;
        assert!(matches!(matrix_lerp_cow(src), Cow::Borrowed(_)));
    }

    #[test]
    fn handles_matrix_arrays_builtins_double_and_user_lerp() {
        let arr_src = r#"
uniform float4x4 _VP[2];
float4 apply_arr(float4 p, float t) {
    float4x4 vp = lerp(_VP[0], _VP[1], t);
    float4x4 st = lerp(unity_StereoMatrixVP[0], unity_StereoMatrixVP[1], t);
    float4 row = lerp(vp[0], st[0], t);
    return mul(vp, p) + row;
}
"#;
        let arr_out = matrix_lerp_cow(arr_src);
        assert!(arr_out.contains("unbound_mat_lerp(_VP[0], _VP[1], t)"));
        assert!(
            arr_out
                .contains("unbound_mat_lerp(unity_StereoMatrixVP[0], unity_StereoMatrixVP[1], t)")
        );
        assert!(arr_out.contains("float4 row = lerp(vp[0], st[0], t);"));

        // Standalone snippet with built-in Unity matrices (no `4x4` substring in source).
        let builtin_src = r#"
float4 apply_builtin(float4 p, float t) {
    return mul(lerp(UNITY_MATRIX_V, UNITY_MATRIX_P, t), p);
}
"#;
        let builtin_out = matrix_lerp_cow(builtin_src);
        assert!(builtin_out.contains("unbound_mat_lerp(UNITY_MATRIX_V, UNITY_MATRIX_P, t)"));

        // `double4x4` and `matrix<float, 1, 4>` are excluded from float2x2..4x4 lowering.
        let excl_src = r#"
double4x4 dbl(double4x4 a, double4x4 b, double t) { return lerp(a, b, t); }
matrix<float, 1, 4> row4(matrix<float, 1, 4> a, matrix<float, 1, 4> b, float t) { return lerp(a, b, t); }
"#;
        assert!(matches!(matrix_lerp_cow(excl_src), Cow::Borrowed(_)));

        // User-defined `lerp` function prevents rewriting.
        let user_lerp_src = r#"
float4x4 lerp(float4x4 a, float4x4 b, float t) { return a; }
float4x4 use_it(float4x4 a, float4x4 b, float t) { return lerp(a, b, t); }
"#;
        assert!(matches!(matrix_lerp_cow(user_lerp_src), Cow::Borrowed(_)));
    }

    #[test]
    fn borrowed_when_no_matrix_lerp_present() {
        let src = "float4 frag(float4 a, float4 b, float t) { return lerp(a, b, t); }";
        assert!(matches!(matrix_lerp_cow(src), Cow::Borrowed(_)));
    }

    #[test]
    fn compiles_matrix_lerp_variants_to_valid_spirv_and_wgsl() {
        // Control: raw glslang/shaderc rejects matrix lerp (`GLSL.std.450 FMix` on `%mat4v4float`).
        let raw_frag = r#"
float4x4 _GameVP;
float4x4 _GameVP_2;
uint _EyeIndex;
float4 frag(float4 pos : SV_POSITION) : SV_Target {
    float4x4 vp = lerp(_GameVP, _GameVP_2, _EyeIndex);
    return mul(vp, pos);
}
"#;
        let sc = shaderc::Compiler::new().unwrap();
        let mut opts = shaderc::CompileOptions::new().unwrap();
        opts.set_source_language(shaderc::SourceLanguage::HLSL);
        opts.set_auto_bind_uniforms(true);
        opts.set_auto_map_locations(true);
        opts.set_optimization_level(shaderc::OptimizationLevel::Zero);
        opts.set_target_env(
            shaderc::TargetEnv::Vulkan,
            shaderc::EnvVersion::Vulkan1_1 as u32,
        );
        let raw_err = sc
            .compile_into_spirv(
                raw_frag,
                shaderc::ShaderKind::Fragment,
                "raw.hlsl",
                "frag",
                Some(&opts),
            )
            .err()
            .expect("raw glslang must fail on matrix FMix without rewrite");
        assert!(
            raw_err.to_string().contains("FMix"),
            "unexpected raw error: {raw_err}"
        );

        let mut compiler = crate::ShaderCompiler::new(crate::Settings::default()).unwrap();
        let cases = [
            (
                "float4x4_scalar_uint",
                r#"
#pragma vertex vert
#pragma fragment frag
float4x4 _GameVP;
float4x4 _GameVP_2;
uint _EyeIndex;
struct v2f { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
v2f vert(float4 v : POSITION) {
    v2f o;
    float4x4 vp = lerp(_GameVP, _GameVP_2, _EyeIndex);
    o.pos = mul(vp, v);
    o.uv = v.xy;
    return o;
}
float4 frag(v2f i) : SV_Target {
    float4x4 vp = lerp(_GameVP, _GameVP_2, _EyeIndex);
    return mul(vp, float4(i.uv, 0, 1));
}
"#,
            ),
            (
                "float4x4_matrix_weight",
                r#"
#pragma vertex vert
#pragma fragment frag
float4x4 _A;
float4x4 _B;
float4x4 _W;
float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
float4 frag(float4 p : SV_POSITION) : SV_Target {
    float4x4 m = lerp(_A, _B, _W);
    return mul(m, p);
}
"#,
            ),
            (
                "matrix_array_and_struct_swizzle_control",
                r#"
#pragma vertex vert
#pragma fragment frag
float4x4 _VP[2];
struct Pair { half2x2 a; half2x2 b; };
float _T;
float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
float4 frag(float4 p : SV_POSITION) : SV_Target {
    float4x4 vp = lerp(_VP[0], _VP[1], _T);
    float4 q = mul(vp, p);
    float alpha = lerp(q.a, p.a, _T);
    return float4(q.rgb, alpha);
}
"#,
            ),
            (
                "non_square_and_2x2_local",
                r#"
#pragma vertex vert
#pragma fragment frag
float _T;
float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
float4 frag(float4 p : SV_POSITION) : SV_Target {
    float3x4 a = float3x4(1,0,0,0, 0,1,0,0, 0,0,1,0);
    float3x4 b = float3x4(0,1,0,0, 0,0,1,0, 1,0,0,0);
    float3x4 m34 = lerp(a, b, _T);
    float2x2 c = float2x2(1,0, 0,1);
    float2x2 d = float2x2(0,1, 1,0);
    float2x2 m22 = lerp(c, d, _T);
    float3 q = mul(m34, p);
    float2 r = mul(m22, p.xy);
    return float4(lerp(q.xy, r, _T), q.z, 1.0);
}
"#,
            ),
        ];
        for (label, src) in cases {
            let program = crate::Program {
                file: std::path::PathBuf::from(format!("{label}.shader")),
                source: src.into(),
                cg: false,
                light_mode: None,
            };
            let compiled = compiler
                .compile(&program, &[], true)
                .unwrap_or_else(|e| panic!("case {label} failed: {e:#}"));
            assert!(!compiled.vertex.is_empty(), "{label} vertex empty");
            assert!(!compiled.fragment.is_empty(), "{label} fragment empty");
        }
    }

    #[test]
    fn componentwise_intrinsic_scalar_call_not_misclassified_as_matrix_despite_preamble_overload() {
        // Preamble defines matrix-only overloads like `float4x4 abs(float4x4 m)`. A scalar call
        // `abs(scale)` inside `lerp(...)` must stay scalar, while `abs(matA)` inside `lerp(...)`
        // must still rewrite to `unbound_mat_lerp`.
        let scalar_src = r#"
float4x4 abs(float4x4 m) { return m; }
float _PerspectiveFilter;
float vert_scale(float scale, float dotVal) {
    return lerp(abs(scale) * (1.0 - _PerspectiveFilter), scale, abs(dotVal));
}
"#;
        assert!(
            matches!(matrix_lerp_cow(scalar_src), Cow::Borrowed(_)),
            "scalar lerp(abs(scale), ...) must not be rewritten to unbound_mat_lerp"
        );

        // Control: matrix argument to `abs(...)` inside `lerp(...)` MUST rewrite.
        let matrix_src = r#"
float4x4 abs(float4x4 m) { return m; }
float4x4 blend_abs(float4x4 a, float4x4 b, float t) {
    return lerp(abs(a), b, t);
}
"#;
        let rewritten = matrix_lerp_cow(matrix_src);
        assert!(
            rewritten.contains("unbound_mat_lerp(abs(a), b, t)"),
            "matrix lerp(abs(a), b, t) must rewrite to unbound_mat_lerp: {rewritten}"
        );

        // End-to-end compilation with full preamble (which defines matrix `abs` overloads).
        let mut compiler = crate::ShaderCompiler::new(crate::Settings::default()).unwrap();
        let prog = crate::Program {
            file: std::path::PathBuf::from("ScalarAbsLerp.shader"),
            source: r#"
#pragma vertex vert
#pragma fragment frag
uniform float4x4 _RootViewMatrix;
float _PerspectiveFilter;
float4 vert(float4 p : POSITION) : SV_Position {
    float scale = length(p.xyz);
    float s = lerp(abs(scale) * (1.0 - _PerspectiveFilter), scale, saturate(p.x));
    return mul(_RootViewMatrix, p) * s;
}
float4 frag() : SV_Target { return float4(1, 1, 1, 1); }
"#
            .into(),
            cg: false,
            light_mode: None,
        };
        let compiled = compiler
            .compile(&prog, &[], true)
            .expect("scalar lerp(abs(scale), ...) alongside matrix uniforms must compile");
        assert!(!compiled.vertex.is_empty());
        assert!(!compiled.fragment.is_empty());
    }
}
