//! Matrix `lerp(a, b, s)` lowered to per-row vector `lerp` calls.
//!
//! HLSL allows `lerp` on matrix types (for example `lerp(_GameVP, _GameVP_2, unity_StereoEyeIndex)`
//! in UI soft-mask shaders). glslang compiles a matrix `lerp` to `OpExtInst %matCxR GLSL.std.450
//! FMix`, which SPIR-V legalization rejects because `FMix` only accepts float scalar or vector
//! result types. Rewriting matrix-typed `lerp` calls to an overloaded `unbound_mat_lerp` helper
//! that applies `lerp` row by row produces valid SPIR-V with identical semantics and evaluates each
//! argument once.

use std::borrow::Cow;
use std::collections::{HashMap, HashSet};

use crate::matrix_casts::float_matrix;
use crate::scopes::{Kind, Token, edit, text, tokens};

/// Whether `word` names a float matrix type with at least 2 rows and 2 columns (or HLSL `matrix`),
/// i.e. the matrix shapes glslang represents as `OpTypeMatrix`.
fn is_matrix_type(word: &str, typedefs: &HashSet<&str>) -> bool {
    if word == "matrix" || typedefs.contains(word) {
        return true;
    }
    if !float_matrix(word) {
        return false;
    }
    let bytes = word.as_bytes();
    let len = bytes.len();
    len >= 3 && bytes[len - 3] >= b'2' && bytes[len - 1] >= b'2'
}

/// Built-in Unity shader matrix globals that may appear without an explicit declaration in snippets.
fn is_builtin_matrix(word: &str) -> bool {
    matches!(
        word,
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
            | "glstate_matrix_modelview0"
    )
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

struct ScopeState<'a> {
    /// Lexical variable/function scopes (`true` = matrix type, `false` = non-matrix type).
    frames: Vec<HashMap<&'a str, bool>>,
    /// Struct field names known to have matrix type.
    matrix_fields: HashSet<&'a str>,
    /// Type aliases defined via `typedef <matrix> <alias>;`.
    typedefs: HashSet<&'a str>,
}

impl<'a> ScopeState<'a> {
    fn new() -> Self {
        Self {
            frames: vec![HashMap::new()],
            matrix_fields: HashSet::new(),
            typedefs: HashSet::new(),
        }
    }

    fn declare(&mut self, name: &'a str, is_mat: bool) {
        if let Some(top) = self.frames.last_mut() {
            top.insert(name, is_mat);
        }
    }

    fn declare_global(&mut self, name: &'a str, is_mat: bool) {
        self.frames[0].insert(name, is_mat);
    }

    fn is_matrix_ident(&self, name: &str) -> bool {
        for frame in self.frames.iter().rev() {
            if let Some(&is_mat) = frame.get(name) {
                return is_mat;
            }
        }
        is_builtin_matrix(name)
    }

    /// Best-effort check whether the expression in `toks[start..end]` evaluates to a float matrix.
    fn expr_is_matrix(&self, source: &'a str, toks: &[Token], start: usize, end: usize) -> bool {
        if start >= end {
            return false;
        }
        // Strip outer balanced parentheses `(expr)`.
        if is_punct(source, toks, start, "(") && match_delim(source, toks, start) == Some(end - 1) {
            return self.expr_is_matrix(source, toks, start + 1, end - 1);
        }
        // Unary prefix `+` / `-`.
        if is_punct(source, toks, start, "+") || is_punct(source, toks, start, "-") {
            return self.expr_is_matrix(source, toks, start + 1, end);
        }
        // C-style matrix cast `(float4x4)expr`.
        if is_punct(source, toks, start, "(")
            && start + 3 <= end
            && toks[start + 1].kind == Kind::Word
            && is_matrix_type(text(source, &toks[start + 1]), &self.typedefs)
            && is_punct(source, toks, start + 2, ")")
        {
            return true;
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
            return self.expr_is_matrix(source, toks, q + 1, c)
                || self.expr_is_matrix(source, toks, c + 1, end);
        }
        if let Some(op) = binop_pos {
            return self.expr_is_matrix(source, toks, start, op)
                || self.expr_is_matrix(source, toks, op + 1, end);
        }
        // Single identifier.
        if start + 1 == end && toks[start].kind == Kind::Word {
            return self.is_matrix_ident(text(source, &toks[start]));
        }
        // Trailing subscript `base[idx]`: indexing a matrix yields a row vector, not a matrix!
        // Only treat `base[idx]` as matrix when `base` is an array of matrices (we conservatively
        // avoid claiming `mat[i]` is a matrix; array-of-matrix indexing is still caught when the
        // LHS or sibling arg is a matrix).
        // Trailing member access `base.field`:
        if end >= start + 2
            && toks[end - 1].kind == Kind::Word
            && is_punct(source, toks, end - 2, ".")
        {
            return self.matrix_fields.contains(text(source, &toks[end - 1]));
        }
        // Function call or matrix constructor `name(...)`.
        if toks[start].kind == Kind::Word
            && start + 2 < end
            && is_punct(source, toks, start + 1, "(")
            && match_delim(source, toks, start + 1) == Some(end - 1)
        {
            let callee = text(source, &toks[start]);
            if is_matrix_type(callee, &self.typedefs) || self.is_matrix_ident(callee) {
                return true;
            }
            if callee == "transpose" {
                return true;
            }
            if callee == "lerp" {
                let args = split_args(source, toks, start + 1, end - 1);
                if args.len() == 3 {
                    return self.expr_is_matrix(source, toks, args[0].0, args[0].1)
                        || self.expr_is_matrix(source, toks, args[1].0, args[1].1);
                }
            }
            if callee == "mul" {
                let args = split_args(source, toks, start + 1, end - 1);
                if args.len() == 2 {
                    return self.expr_is_matrix(source, toks, args[0].0, args[0].1)
                        && self.expr_is_matrix(source, toks, args[1].0, args[1].1);
                }
            }
        }
        false
    }
}

/// Checks if `toks[k]` starts a type declaration `qual* TypeName Ident ...`, returning
/// `(is_matrix, type_tok_index, first_ident_index)` if so.
fn parse_decl_head(
    source: &str,
    toks: &[Token],
    k: usize,
    typedefs: &HashSet<&str>,
) -> Option<(bool, usize, usize)> {
    let mut i = k;
    while i < toks.len() && toks[i].kind == Kind::Word && is_type_qualifier(text(source, &toks[i]))
    {
        i += 1;
    }
    let ty_tok = toks.get(i)?;
    if ty_tok.kind != Kind::Word {
        return None;
    }
    let ty_name = text(source, ty_tok);
    if is_control_keyword(ty_name) {
        return None;
    }
    let mut ident_idx = i + 1;
    // Handle HLSL `matrix<float, 4, 4>` template syntax.
    if ty_name == "matrix" && is_punct(source, toks, ident_idx, "<") {
        let mut d = 0usize;
        while ident_idx < toks.len() {
            if is_punct(source, toks, ident_idx, "<") {
                d += 1;
            } else if is_punct(source, toks, ident_idx, ">") {
                d -= 1;
                if d == 0 {
                    ident_idx += 1;
                    break;
                }
            }
            ident_idx += 1;
        }
    }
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
    let is_mat = is_matrix_type(ty_name, typedefs);
    Some((is_mat, i, ident_idx))
}

/// Rewrites matrix-typed `lerp(a, b, s)` calls to `unbound_mat_lerp(a, b, s)` and prepends the
/// per-row helper overloads. Returns `Cow::Borrowed` without allocating when no matrix `lerp` is
/// present.
pub(crate) fn matrix_lerp_cow(source: &str) -> Cow<'_, str> {
    if !source.contains("lerp") {
        return Cow::Borrowed(source);
    }
    if !(source.contains("2x")
        || source.contains("3x")
        || source.contains("4x")
        || source.contains("matrix"))
    {
        return Cow::Borrowed(source);
    }

    let toks = tokens(source);
    let mut state = ScopeState::new();
    let mut rewrites: Vec<usize> = Vec::new();
    // Pending parameters to inject into the next `{` (function body).
    let mut pending_params: Vec<(&str, bool)> = Vec::new();
    // Track block kind per `{` so `struct` vs `cbuffer` vs normal block behave accurately.
    #[derive(Clone, Copy, PartialEq, Eq)]
    enum BlockKind {
        Normal,
        Struct,
        CBuffer,
        FnBody { returns_matrix: bool },
    }
    let mut block_stack: Vec<BlockKind> = Vec::new();
    let mut next_block_kind = BlockKind::Normal;
    let mut stmt_start = true;
    let mut k = 0usize;

    while k < toks.len() {
        let t = &toks[k];
        if t.kind == Kind::Punct {
            let p = text(source, t);
            match p {
                "{" => {
                    let bk = next_block_kind;
                    next_block_kind = BlockKind::Normal;
                    block_stack.push(bk);
                    if !matches!(bk, BlockKind::CBuffer) {
                        state.frames.push(HashMap::new());
                    }
                    if matches!(bk, BlockKind::FnBody { .. }) {
                        for (pname, is_mat) in pending_params.drain(..) {
                            state.declare(pname, is_mat);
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
                    }
                    stmt_start = true;
                    k += 1;
                    continue;
                }
                ";" => {
                    pending_params.clear();
                    next_block_kind = BlockKind::Normal;
                    stmt_start = true;
                    k += 1;
                    continue;
                }
                _ => {}
            }
        }

        // `typedef <type> <alias>;`
        if stmt_start && is_word(source, &toks, k, "typedef") {
            let mut j = k + 1;
            while j < toks.len()
                && toks[j].kind == Kind::Word
                && is_type_qualifier(text(source, &toks[j]))
            {
                j += 1;
            }
            if j + 1 < toks.len()
                && toks[j].kind == Kind::Word
                && toks[j + 1].kind == Kind::Word
                && is_matrix_type(text(source, &toks[j]), &state.typedefs)
            {
                state.typedefs.insert(text(source, &toks[j + 1]));
            }
            stmt_start = false;
            k += 1;
            continue;
        }

        // `struct Name { ... }` / `cbuffer Name { ... }`
        if stmt_start && is_word(source, &toks, k, "struct") {
            // Only mark next `{` as Struct if this is a struct definition (has `{` before `;`).
            let mut j = k + 1;
            while j < toks.len() && !is_punct(source, &toks, j, ";") {
                if is_punct(source, &toks, j, "{") {
                    next_block_kind = BlockKind::Struct;
                    break;
                }
                j += 1;
            }
            stmt_start = false;
            k += 1;
            continue;
        }
        if stmt_start
            && (is_word(source, &toks, k, "cbuffer") || is_word(source, &toks, k, "tbuffer"))
        {
            next_block_kind = BlockKind::CBuffer;
            stmt_start = false;
            k += 1;
            continue;
        }

        // Declarations at statement start (or inside `for (` init).
        let in_struct = block_stack.last() == Some(&BlockKind::Struct);
        let in_cbuffer = block_stack.last() == Some(&BlockKind::CBuffer);
        if stmt_start {
            if let Some((is_mat, _ty_idx, ident_idx)) =
                parse_decl_head(source, &toks, k, &state.typedefs)
            {
                let name = text(source, &toks[ident_idx]);
                if is_punct(source, &toks, ident_idx + 1, "(") {
                    // Function declaration or definition: record return type & parse parameters.
                    if let Some(close) = match_delim(source, &toks, ident_idx + 1) {
                        state.declare_global(name, is_mat);
                        pending_params.clear();
                        for (ps, pe) in split_args(source, &toks, ident_idx + 1, close) {
                            if let Some((pmat, _, pidx)) =
                                parse_decl_head(source, &toks, ps, &state.typedefs)
                            {
                                if pidx < pe {
                                    pending_params.push((text(source, &toks[pidx]), pmat));
                                }
                            }
                        }
                        // Advance past optional `: SEMANTIC` to see if `{` follows.
                        let mut after = close + 1;
                        if is_punct(source, &toks, after, ":") {
                            after += 2;
                        }
                        if is_punct(source, &toks, after, "{") {
                            next_block_kind = BlockKind::FnBody {
                                returns_matrix: is_mat,
                            };
                        } else {
                            pending_params.clear();
                        }
                        stmt_start = false;
                        k = close + 1;
                        continue;
                    }
                } else {
                    // Variable / field / cbuffer declaration (possibly comma-separated: `float4x4 a, b = ...;`).
                    let mut cur = ident_idx;
                    loop {
                        if cur >= toks.len() || toks[cur].kind != Kind::Word {
                            break;
                        }
                        let vname = text(source, &toks[cur]);
                        if in_struct {
                            if is_mat {
                                state.matrix_fields.insert(vname);
                            }
                        } else if in_cbuffer {
                            state.declare_global(vname, is_mat);
                        } else {
                            state.declare(vname, is_mat);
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
        }

        // Check for a `lerp(...)` call.
        if t.kind == Kind::Word
            && text(source, t) == "lerp"
            && is_punct(source, &toks, k + 1, "(")
            && !(k > 0 && is_punct(source, &toks, k - 1, "."))
        {
            if let Some(close) = match_delim(source, &toks, k + 1) {
                let args = split_args(source, &toks, k + 1, close);
                if args.len() == 3 {
                    let by_args = state.expr_is_matrix(source, &toks, args[0].0, args[0].1)
                        || state.expr_is_matrix(source, &toks, args[1].0, args[1].1);
                    let by_lhs = if k >= 2 && is_punct(source, &toks, k - 1, "=") {
                        // `matVar = lerp(...)` or `float4x4 matVar = lerp(...)`
                        toks[k - 2].kind == Kind::Word
                            && state.is_matrix_ident(text(source, &toks[k - 2]))
                    } else if k >= 1 && is_word(source, &toks, k - 1, "return") {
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
        }

        // After `for (` or `)` or `:` (case/label), a new statement/decl may begin.
        stmt_start = t.kind == Kind::Punct && matches!(text(source, t), ";" | "{" | "}");
        k += 1;
    }

    if rewrites.is_empty() {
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
    fn handles_cbuffer_struct_fields_and_typedefs() {
        let src = r#"
typedef float3x4 Mat34;
cbuffer PerView {
    float4x4 _VP0;
    float4x4 _VP1;
};
struct Pair {
    half2x2 a;
    half2x2 b;
};
Mat34 blend34(Mat34 x, Mat34 y, float s) {
    return lerp(x, y, s);
}
half2x2 blend_struct(Pair p, float s) {
    return lerp(p.a, p.b, s);
}
float4x4 blend_cb(float s) {
    return lerp(_VP0, _VP1, s);
}
"#;
        let out = matrix_lerp_cow(src);
        assert!(out.contains("return unbound_mat_lerp(x, y, s);"));
        assert!(out.contains("return unbound_mat_lerp(p.a, p.b, s);"));
        assert!(out.contains("return unbound_mat_lerp(_VP0, _VP1, s);"));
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
}
