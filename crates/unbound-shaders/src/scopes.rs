//! HLSL scopes glslang does not read, rewritten into what it does (FXC and DXC, Unity's
//! compilers, read both):
//!
//! - namespaces (`namespace Threading { struct Wave ... }`, `Threading::Wave`): glslang neither
//!   finds a namespace's globals from its own functions nor reads a qualified type name. The
//!   namespaces are dropped and their qualifiers with them (two namespaces declaring one name
//!   then clash, which glslang reports).
//! - struct member functions declared in the struct and defined outside it
//!   (`uint Wave::GetIndex() { ... }`): glslang reads member functions defined in the struct
//!   only. Each definition replaces its declaration in the struct. Top-level declarations the
//!   moved bodies use that the struct comes before (a `groupshared` scratch array declared
//!   between the struct and its definitions) are moved up to the struct, with what they use in
//!   turn, unless they need the struct themselves.
//!
//! - calls of a struct's member functions from its own member functions without `this.`, which
//!   glslang resolves only when the arguments need no conversion (`And(v)` with a `bool` for
//!   `uint And(uint)` is "no matching overloaded function"): they are qualified with `this.`.
//!
//! core's Threading library (STP's compute kernels) uses all three.
//!
//! - `static` declarations in a cbuffer (`cbuffer UnityDOTSInstancing_X { uint M; static const
//!   int Mode = 1; }`): HLSL's compilers keep them out of the constant buffer, glslang makes them
//!   members of the block, which read zero. They move after the block, in their order. core's
//!   DOTS instancing macros declare each property's override mode so.
//! - duplicate top-level `cbuffer` blocks sharing a name (such as a shader that `#include`s a
//!   header declaring `CBUFFER_START(UnityPerMaterial)` and then opens another
//!   `CBUFFER_START(UnityPerMaterial)` block): glslang emits separate SPIR-V uniform blocks with
//!   the same type name, which later collide during cross-stage uniform block layout. Subsequent
//!   blocks are merged into the first in declaration order when safe (matching register clause, no
//!   `packoffset`, no dependency on intervening declarations), or disambiguated in place with
//!   [`DUP_CBUFFER_SUFFIX`] when they cannot move.

use std::collections::{BTreeSet, HashSet};
use std::ops::Range;

/// Suffix appended to a duplicate `cbuffer` block name when it cannot be merged into the first
/// declaration (for example due to `packoffset`, a different `register(...)`, or an intervening
/// type/constant dependency).
pub(crate) const DUP_CBUFFER_SUFFIX: &str = "__unbound_cb";

/// Returns the original `cbuffer` name before any [`DUP_CBUFFER_SUFFIX`] disambiguation suffix.
pub(crate) fn canonical_cbuffer_name(name: &str) -> &str {
    if let Some((prefix, rest)) = name.rsplit_once(DUP_CBUFFER_SUFFIX)
        && !prefix.is_empty()
        && !rest.is_empty()
        && rest.bytes().all(|b| b.is_ascii_digit())
    {
        return prefix;
    }
    name
}

/// The source with namespaces and out-of-line member function definitions rewritten.
#[cfg(test)]
pub(crate) fn flatten_scopes(source: &str) -> String {
    let mut text = std::borrow::Cow::Borrowed(source);
    let mut toks = None;
    flatten_scopes_with_tokens(&mut text, &mut toks);
    text.into_owned()
}

/// Applies all scope-flattening rewrites in place, lazily computing and reusing `toks` across
/// sub-passes that leave the source unchanged. Returns `true` when any rewrite that glslang
/// requires (cbuffer static hoisting, namespace flattening, or out-of-line member inlining)
/// modified the source.
pub(crate) fn flatten_scopes_with_tokens(
    source: &mut std::borrow::Cow<'_, str>,
    toks: &mut Option<Vec<Token>>,
) -> bool {
    let mut must_rewrite = false;
    if source.contains("cbuffer") && source.contains("static") {
        let t = toks.get_or_insert_with(|| tokens(source));
        if let Some(next) = hoist_cbuffer_statics_with_tokens(source, t) {
            *source = std::borrow::Cow::Owned(next);
            *toks = None;
            must_rewrite = true;
        }
    }
    if source.contains("namespace") {
        let t = toks.get_or_insert_with(|| tokens(source));
        if let Some(next) = flatten_namespaces_with_tokens(source, t) {
            *source = std::borrow::Cow::Owned(next);
            *toks = None;
            must_rewrite = true;
        }
    }
    if source
        .find("cbuffer")
        .is_some_and(|i| source[i + 7..].contains("cbuffer"))
    {
        let t = toks.get_or_insert_with(|| tokens(source));
        if let Some(next) = merge_duplicate_cbuffers_with_tokens(source, t) {
            *source = std::borrow::Cow::Owned(next);
            *toks = None;
            must_rewrite = true;
        }
    }
    if source.contains("::") {
        let t = toks.get_or_insert_with(|| tokens(source));
        if let Some(next) = inline_member_definitions_with_tokens(source, t) {
            *source = std::borrow::Cow::Owned(next);
            *toks = None;
            must_rewrite = true;
        }
    }
    if source.contains("struct") {
        let t = toks.get_or_insert_with(|| tokens(source));
        if let Some(next) = qualify_member_calls_with_tokens(source, t) {
            *source = std::borrow::Cow::Owned(next);
            *toks = None;
        }
    }
    must_rewrite
}

/// `static` declarations of cbuffers moved out of them, right after each block.
fn hoist_cbuffer_statics_with_tokens(source: &str, toks: &[Token]) -> Option<String> {
    let is = |k: usize, s: &str| toks.get(k).is_some_and(|t| text(source, t) == s);
    let mut removed = Vec::new();
    let mut inserts = Vec::new();
    let mut k = 0;
    while k < toks.len() {
        if !(is(k, "cbuffer") && toks.get(k + 1).is_some_and(|t| t.kind == Kind::Word)) {
            k += 1;
            continue;
        }
        // The block's `{`, after any register binding.
        let mut open = k + 2;
        while open < toks.len() && !is(open, "{") && !is(open, ";") {
            open += 1;
        }
        let Some(close) = is(open, "{")
            .then(|| matching(source, toks, open))
            .flatten()
        else {
            k = open + 1;
            continue;
        };
        let depth = toks[open].depth + 1;
        let mut moved = String::new();
        let mut m = open + 1;
        while m < close {
            // A member: its tokens up to its `;` at the block's depth.
            let mut end = m;
            while end < close && !(is(end, ";") && toks[end].depth == depth) {
                end += 1;
            }
            if is(m, "static") && end < close {
                removed.push(toks[m].start..toks[end].end);
                moved.push('\n');
                moved.push_str(&source[toks[m].start..toks[end].end]);
            }
            m = end + 1;
        }
        if !moved.is_empty() {
            // After the block and its optional `;`.
            let after = if is(close + 1, ";") { close + 1 } else { close };
            moved.push('\n');
            inserts.push((toks[after].end, moved));
        }
        k = close + 1;
    }
    if removed.is_empty() {
        return None;
    }
    Some(edit(source, removed, inserts))
}

struct CbufferDecl<'a> {
    name: &'a str,
    kw: usize,
    name_tok: usize,
    open: usize,
    close: usize,
    end: usize,
}

fn cbuffer_registers_equal(
    source: &str,
    toks: &[Token],
    a: &CbufferDecl<'_>,
    b: &CbufferDecl<'_>,
) -> bool {
    let ra = &toks[a.name_tok + 1..a.open];
    let rb = &toks[b.name_tok + 1..b.open];
    ra.len() == rb.len()
        && ra
            .iter()
            .zip(rb.iter())
            .all(|(ta, tb)| text(source, ta) == text(source, tb))
}

fn cbuffer_has_packoffset(source: &str, toks: &[Token], d: &CbufferDecl<'_>) -> bool {
    toks[d.open + 1..d.close]
        .iter()
        .any(|t| t.kind == Kind::Word && text(source, t) == "packoffset")
}

/// Merges duplicate top-level `cbuffer` declarations that share a name into the first declaration
/// (preserving member declaration order), or disambiguates a duplicate in place when merging would
/// violate `packoffset`, explicit `register(...)` slots, or intervening type/constant scope.
fn merge_duplicate_cbuffers_with_tokens(source: &str, toks: &[Token]) -> Option<String> {
    let is = |k: usize, s: &str| toks.get(k).is_some_and(|t| text(source, t) == s);
    let mut decls: Vec<CbufferDecl<'_>> = Vec::new();
    let mut has_duplicate = false;

    let mut k = 0usize;
    while k < toks.len() {
        if toks[k].depth != 0
            || !is(k, "cbuffer")
            || !toks.get(k + 1).is_some_and(|t| t.kind == Kind::Word)
        {
            k += 1;
            continue;
        }
        let name = text(source, &toks[k + 1]);
        let mut open = k + 2;
        while open < toks.len() && !(toks[open].depth == 0 && (is(open, "{") || is(open, ";"))) {
            open += 1;
        }
        let Some(close) = (open < toks.len() && is(open, "{"))
            .then(|| matching(source, toks, open))
            .flatten()
        else {
            k = open.min(toks.len());
            continue;
        };
        let end = if is(close + 1, ";") { close + 1 } else { close };
        if !has_duplicate && decls.iter().any(|d| d.name == name) {
            has_duplicate = true;
        }
        decls.push(CbufferDecl {
            name,
            kw: k,
            name_tok: k + 1,
            open,
            close,
            end,
        });
        k = end + 1;
    }

    if !has_duplicate {
        return None;
    }

    // Group declaration indices by cbuffer name in first-appearance order.
    let mut groups: Vec<(&str, Vec<usize>)> = Vec::new();
    for (idx, d) in decls.iter().enumerate() {
        if let Some((_, indices)) = groups.iter_mut().find(|(n, _)| *n == d.name) {
            indices.push(idx);
        } else {
            groups.push((d.name, vec![idx]));
        }
    }

    let mut all_words: Option<HashSet<&str>> = None;
    let mut used_generated: HashSet<String> = HashSet::new();
    let mut removed: Vec<Range<usize>> = Vec::new();
    let mut inserts: Vec<(usize, String)> = Vec::new();

    for (name, indices) in groups {
        if indices.len() < 2 {
            continue;
        }
        let first = &decls[indices[0]];
        let first_has_packoffset = cbuffer_has_packoffset(source, toks, first);
        let mut merged_bodies = String::new();
        let mut rename_idx = 0usize;

        for &dup_idx in &indices[1..] {
            let dup = &decls[dup_idx];
            let dup_is_empty = dup.open + 1 == dup.close;
            let same_register = cbuffer_registers_equal(source, toks, first, dup);
            let can_merge = same_register
                && (dup_is_empty
                    || (!first_has_packoffset
                        && !cbuffer_has_packoffset(source, toks, dup)
                        && !cbuffer_body_uses_intervening_decl(
                            source,
                            toks,
                            first.end + 1,
                            dup.kw,
                            dup.open + 1,
                            dup.close,
                        )));
            if can_merge {
                let raw_body = &source[toks[dup.open].end..toks[dup.close].start];
                if !dup_is_empty && !raw_body.trim().is_empty() {
                    merged_bodies.push('\n');
                    merged_bodies.push_str(raw_body);
                    merged_bodies.push('\n');
                }
                removed.push(toks[dup.kw].start..toks[dup.end].end);
            } else {
                let existing = all_words.get_or_insert_with(|| {
                    toks.iter()
                        .filter(|t| t.kind == Kind::Word)
                        .map(|t| text(source, t))
                        .collect()
                });
                let unique = loop {
                    rename_idx += 1;
                    let cand = format!("{name}{DUP_CBUFFER_SUFFIX}{rename_idx}");
                    if !existing.contains(cand.as_str()) && used_generated.insert(cand.clone()) {
                        break cand;
                    }
                };
                removed.push(toks[dup.name_tok].start..toks[dup.name_tok].end);
                inserts.push((toks[dup.name_tok].start, unique));
            }
        }

        if !merged_bodies.is_empty() {
            inserts.push((toks[first.close].start, merged_bodies));
        }
    }

    if removed.is_empty() && inserts.is_empty() {
        return None;
    }
    Some(edit(source, removed, inserts))
}

fn enum_body_uses_word(
    source: &str,
    toks: &[Token],
    open: usize,
    close: usize,
    body_words: &HashSet<&str>,
) -> bool {
    let enum_depth = toks[open].depth + 1;
    let mut expect_ident = true;
    for t in &toks[open + 1..close] {
        if t.depth == enum_depth {
            if expect_ident && t.kind == Kind::Word {
                if body_words.contains(text(source, t)) {
                    return true;
                }
                expect_ident = false;
            } else if text(source, t) == "," {
                expect_ident = true;
            }
        }
    }
    false
}

/// Returns true if any identifier in `toks[body_start..body_end]` matches a top-level type,
/// enum/enumerator, typedef, or variable/constant declared in `toks[between_start..between_end]`.
fn cbuffer_body_uses_intervening_decl(
    source: &str,
    toks: &[Token],
    between_start: usize,
    between_end: usize,
    body_start: usize,
    body_end: usize,
) -> bool {
    if between_start >= between_end || body_start >= body_end {
        return false;
    }
    let body_words: HashSet<&str> = toks[body_start..body_end]
        .iter()
        .filter(|t| t.kind == Kind::Word)
        .map(|t| text(source, t))
        .collect();
    if body_words.is_empty() {
        return false;
    }
    let is = |k: usize, s: &str| toks.get(k).is_some_and(|t| text(source, t) == s);
    let mut k = between_start;
    while k < between_end {
        if toks[k].depth != 0 || is(k, ";") {
            k += 1;
            continue;
        }
        if is(k, "struct") || is(k, "class") || is(k, "interface") {
            if let Some(name_tok) = toks.get(k + 1).filter(|t| t.kind == Kind::Word)
                && body_words.contains(text(source, name_tok))
            {
                return true;
            }
            let mut j = k + 1;
            while j < between_end && !(toks[j].depth == 0 && (is(j, "{") || is(j, ";"))) {
                j += 1;
            }
            if j < between_end && is(j, "{") {
                k = matching(source, toks, j).map_or(j + 1, |c| c + 1);
            } else {
                k = (j + 1).min(between_end);
            }
            continue;
        }
        if is(k, "enum") {
            let mut j = k + 1;
            if j < between_end && is(j, "class") {
                j += 1;
            }
            if j < between_end
                && toks[j].kind == Kind::Word
                && body_words.contains(text(source, &toks[j]))
            {
                return true;
            }
            while j < between_end && !(toks[j].depth == 0 && (is(j, "{") || is(j, ";"))) {
                j += 1;
            }
            if j < between_end
                && is(j, "{")
                && let Some(close) = matching(source, toks, j)
            {
                if enum_body_uses_word(source, toks, j, close, &body_words) {
                    return true;
                }
                k = (close + 1).min(between_end);
            } else {
                k = (j + 1).min(between_end);
            }
            continue;
        }
        if is(k, "cbuffer") || is(k, "tbuffer") {
            let mut j = k + 1;
            while j < between_end && !(toks[j].depth == 0 && (is(j, "{") || is(j, ";"))) {
                j += 1;
            }
            if j < between_end && is(j, "{") {
                k = matching(source, toks, j).map_or(j + 1, |c| c + 1);
            } else {
                k = (j + 1).min(between_end);
            }
            continue;
        }
        if is(k, "typedef") {
            let mut j = k + 1;
            let mut bracket_depth = 0usize;
            while j < between_end && !(toks[j].depth == 0 && is(j, ";")) {
                if toks[j].depth == 0 {
                    if is(j, "enum") {
                        let mut ej = j + 1;
                        if ej < between_end && is(ej, "class") {
                            ej += 1;
                        }
                        if ej < between_end
                            && toks[ej].kind == Kind::Word
                            && body_words.contains(text(source, &toks[ej]))
                        {
                            return true;
                        }
                        while ej < between_end
                            && !(toks[ej].depth == 0 && (is(ej, "{") || is(ej, ";")))
                        {
                            ej += 1;
                        }
                        if ej < between_end
                            && is(ej, "{")
                            && let Some(close) = matching(source, toks, ej)
                        {
                            if enum_body_uses_word(source, toks, ej, close, &body_words) {
                                return true;
                            }
                            j = close + 1;
                            continue;
                        }
                    } else if (is(j, "struct") || is(j, "class") || is(j, "interface"))
                        && let Some(tag) = toks.get(j + 1).filter(|t| t.kind == Kind::Word)
                        && body_words.contains(text(source, tag))
                    {
                        return true;
                    }
                    if is(j, "[") {
                        if bracket_depth == 0
                            && j > k + 1
                            && toks[j - 1].kind == Kind::Word
                            && body_words.contains(text(source, &toks[j - 1]))
                        {
                            return true;
                        }
                        bracket_depth += 1;
                    } else if is(j, "]") {
                        bracket_depth = bracket_depth.saturating_sub(1);
                    } else if is(j, ",")
                        && bracket_depth == 0
                        && j > k + 1
                        && toks[j - 1].kind == Kind::Word
                        && body_words.contains(text(source, &toks[j - 1]))
                    {
                        return true;
                    }
                }
                j += 1;
            }
            if j < between_end
                && j > k + 1
                && toks[j - 1].kind == Kind::Word
                && body_words.contains(text(source, &toks[j - 1]))
            {
                return true;
            }
            k = (j + 1).min(between_end);
            continue;
        }
        // Other top-level item: either a function or a variable/const declaration.
        // Track `(`/`[` nesting so default parameter values (`float x = 1.0`) or attributes
        // (`[attr(1)]`) do not confuse function bodies with variable initializers.
        let mut j = k;
        let mut paren = 0usize;
        let mut bracket = 0usize;
        let mut saw_eq = false;
        let mut is_func = false;
        let mut item_end = between_end;
        while j < between_end {
            if toks[j].depth == 0 {
                if is(j, "(") {
                    if paren == 0 && bracket == 0 && !saw_eq {
                        is_func = true;
                    }
                    paren += 1;
                } else if is(j, ")") {
                    paren = paren.saturating_sub(1);
                } else if is(j, "[") {
                    bracket += 1;
                } else if is(j, "]") {
                    bracket = bracket.saturating_sub(1);
                } else if paren == 0 && bracket == 0 {
                    if is(j, ";") {
                        item_end = j + 1;
                        break;
                    }
                    if is(j, "=") {
                        if !is_func {
                            saw_eq = true;
                        }
                    } else if is(j, "{") {
                        if let Some(close) = matching(source, toks, j) {
                            if is_func || (!saw_eq && !is(close + 1, ";")) {
                                is_func = true;
                                let after = if is(close + 1, ";") {
                                    close + 2
                                } else {
                                    close + 1
                                };
                                item_end = after.min(between_end);
                                break;
                            }
                            j = close;
                        } else {
                            break;
                        }
                    }
                }
            }
            j += 1;
        }
        if !is_func {
            // Collect declared variable/const names in `toks[k..item_end]` outside initializers and
            // bracket/paren expressions.
            let mut paren = 0usize;
            let mut bracket = 0usize;
            let mut in_init = false;
            let mut m = k;
            while m < item_end {
                if toks[m].depth == 0 {
                    if is(m, "(") {
                        paren += 1;
                    } else if is(m, ")") {
                        paren = paren.saturating_sub(1);
                    } else if is(m, "[") {
                        if paren == 0
                            && bracket == 0
                            && !in_init
                            && m > k
                            && toks[m - 1].kind == Kind::Word
                            && body_words.contains(text(source, &toks[m - 1]))
                        {
                            return true;
                        }
                        bracket += 1;
                    } else if is(m, "]") {
                        bracket = bracket.saturating_sub(1);
                    } else if paren == 0 && bracket == 0 {
                        if is(m, "=") || is(m, ":") {
                            if !in_init
                                && m > k
                                && toks[m - 1].kind == Kind::Word
                                && body_words.contains(text(source, &toks[m - 1]))
                            {
                                return true;
                            }
                            if is(m, "=") {
                                in_init = true;
                            }
                        } else if is(m, ",") {
                            if !in_init
                                && m > k
                                && toks[m - 1].kind == Kind::Word
                                && body_words.contains(text(source, &toks[m - 1]))
                            {
                                return true;
                            }
                            in_init = false;
                        } else if is(m, ";")
                            && !in_init
                            && m > k
                            && toks[m - 1].kind == Kind::Word
                            && body_words.contains(text(source, &toks[m - 1]))
                        {
                            return true;
                        }
                    }
                }
                m += 1;
            }
        }
        k = item_end.max(k + 1);
    }
    false
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Kind {
    /// An identifier or a number.
    Word,
    /// One punctuation byte, or `::`.
    Punct,
    /// A string literal.
    Text,
}

#[derive(Debug, Clone, Copy)]
pub(crate) struct Token {
    pub(crate) kind: Kind,
    pub(crate) start: usize,
    pub(crate) end: usize,
    /// Brace depth before the token.
    pub(crate) depth: u32,
}

fn is_word_byte(b: u8) -> bool {
    b.is_ascii_alphanumeric() || b == b'_'
}

/// Tokens of the source, skipping whitespace, comments and preprocessor lines (glslang's
/// expanded text keeps `#line` lines).
pub(crate) fn tokens(source: &str) -> Vec<Token> {
    let bytes = source.as_bytes();
    let mut out = Vec::new();
    let (mut i, mut depth, mut line_start) = (0usize, 0u32, true);
    while i < bytes.len() {
        let b = bytes[i];
        if b == b'\n' {
            line_start = true;
            i += 1;
            continue;
        }
        if b.is_ascii_whitespace() {
            i += 1;
            continue;
        }
        if line_start && b == b'#' {
            while i < bytes.len() && bytes[i] != b'\n' {
                i += 1;
            }
            continue;
        }
        line_start = false;
        if bytes[i..].starts_with(b"//") {
            while i < bytes.len() && bytes[i] != b'\n' {
                i += 1;
            }
            continue;
        }
        if bytes[i..].starts_with(b"/*") {
            i = source[i + 2..]
                .find("*/")
                .map_or(bytes.len(), |e| i + 2 + e + 2);
            continue;
        }
        let start = i;
        let kind = if is_word_byte(b) {
            while i < bytes.len() && is_word_byte(bytes[i]) {
                i += 1;
            }
            Kind::Word
        } else if b == b'"' {
            i += 1;
            while i < bytes.len() && bytes[i] != b'"' && bytes[i] != b'\n' {
                i += if bytes[i] == b'\\' { 2 } else { 1 };
            }
            i = (i + 1).min(bytes.len());
            Kind::Text
        } else if bytes[i..].starts_with(b"::") {
            i += 2;
            Kind::Punct
        } else {
            // One character (a multi-byte one whole).
            i += source[i..].chars().next().map_or(1, char::len_utf8);
            Kind::Punct
        };
        if b == b'}' {
            depth = depth.saturating_sub(1);
        }
        out.push(Token {
            kind,
            start,
            end: i,
            depth,
        });
        if b == b'{' {
            depth += 1;
        }
    }
    out
}

pub(crate) fn text<'a>(source: &'a str, t: &Token) -> &'a str {
    &source[t.start..t.end]
}

/// The source without the byte ranges given (sorted, not overlapping), with `inserts` (byte
/// offset, text) added.
pub(crate) fn edit(
    source: &str,
    mut removed: Vec<Range<usize>>,
    mut inserts: Vec<(usize, String)>,
) -> String {
    removed.sort_by_key(|r| r.start);
    inserts.sort_by_key(|(at, _)| *at);
    let mut out = String::with_capacity(source.len());
    let mut at = 0usize;
    let mut inserts = inserts.into_iter().peekable();
    for r in removed {
        while let Some((i, _)) = inserts.peek().filter(|(i, _)| *i <= r.start) {
            out.push_str(&source[at.min(*i)..*i]);
            at = at.max(*i);
            out.push_str(&inserts.next().unwrap().1);
        }
        if r.start >= at {
            out.push_str(&source[at..r.start]);
        }
        at = at.max(r.end);
    }
    for (i, s) in inserts {
        if i >= at {
            out.push_str(&source[at..i]);
            at = i;
        }
        out.push_str(&s);
    }
    out.push_str(&source[at..]);
    out
}

/// Drops `namespace N {` with its closing brace, `using namespace N;` and every `N::`
/// qualifier of a namespace the source declares.
fn flatten_namespaces_with_tokens(source: &str, toks: &[Token]) -> Option<String> {
    let word = |k: usize, w: &str| {
        toks.get(k)
            .is_some_and(|t| t.kind == Kind::Word && text(source, t) == w)
    };
    let punct = |k: usize, p: &str| {
        toks.get(k)
            .is_some_and(|t| t.kind == Kind::Punct && text(source, t) == p)
    };
    let mut names = HashSet::new();
    for k in 0..toks.len() {
        if word(k, "namespace")
            && toks.get(k + 1).is_some_and(|t| t.kind == Kind::Word)
            && punct(k + 2, "{")
        {
            names.insert(text(source, &toks[k + 1]));
        }
    }
    if names.is_empty() {
        return None;
    }
    let mut removed = Vec::new();
    // Per open brace: whether it opens a namespace.
    let mut braces: Vec<bool> = Vec::new();
    let mut k = 0;
    while k < toks.len() {
        let t = toks[k];
        if word(k, "namespace") && punct(k + 2, "{") && names.contains(text(source, &toks[k + 1])) {
            removed.push(t.start..toks[k + 2].end);
            braces.push(true);
            k += 3;
            continue;
        }
        if word(k, "using") && word(k + 1, "namespace") && punct(k + 3, ";") {
            removed.push(t.start..toks[k + 3].end);
            k += 4;
            continue;
        }
        if t.kind == Kind::Word && names.contains(text(source, &t)) && punct(k + 1, "::") {
            // `A::B::x`: each namespace qualifier; a struct's (`Wave::Init`) stays.
            removed.push(t.start..toks[k + 1].end);
            k += 2;
            continue;
        }
        if punct(k, "{") {
            braces.push(false);
        } else if punct(k, "}") && braces.pop() == Some(true) {
            removed.push(t.start..t.end);
        }
        k += 1;
    }
    Some(edit(source, removed, Vec::new()))
}

/// A top-level struct definition: its name and the token indices of its braces.
struct StructDef<'a> {
    name: &'a str,
    /// The token that starts the struct's top-level item (`struct`, or an attribute before it).
    item: usize,
    open: usize,
    close: usize,
}

/// The index of the token closing the bracket opened at `open`.
pub(crate) fn matching(source: &str, toks: &[Token], open: usize) -> Option<usize> {
    let (o, c) = match text(source, &toks[open]) {
        "(" => ("(", ")"),
        "[" => ("[", "]"),
        "{" => ("{", "}"),
        _ => return None,
    };
    let mut depth = 0i32;
    for (k, t) in toks.iter().enumerate().skip(open) {
        if t.kind != Kind::Punct {
            continue;
        }
        let s = text(source, t);
        if s == o {
            depth += 1;
        } else if s == c {
            depth -= 1;
            if depth == 0 {
                return Some(k);
            }
        }
    }
    None
}

/// The first token of the item that ends before token `k` at `depth` (after the previous `;`,
/// `{` or `}` at that depth).
pub(crate) fn item_start(source: &str, toks: &[Token], k: usize, depth: u32) -> usize {
    let mut j = k;
    while j > 0 {
        let t = &toks[j - 1];
        if t.kind == Kind::Punct
            && matches!(text(source, t), ";" | "}" | "{")
            && (t.depth == depth || (text(source, t) == "{" && t.depth + 1 == depth))
        {
            break;
        }
        j -= 1;
    }
    j
}

/// A parameter list's types, for matching a declaration with its definition: per parameter its
/// tokens without input modifiers, default value, semantic and name.
fn parameter_types(source: &str, toks: &[Token], open: usize, close: usize) -> Vec<Vec<String>> {
    const MODIFIERS: [&str; 8] = [
        "in",
        "out",
        "inout",
        "uniform",
        "const",
        "precise",
        "row_major",
        "column_major",
    ];
    let mut params = Vec::new();
    let mut current: Vec<&Token> = Vec::new();
    let mut nesting = 0i32;
    let mut finish = |current: &mut Vec<&Token>| {
        let mut words: Vec<String> = Vec::new();
        let mut skip = false;
        for t in current.drain(..) {
            let s = text(source, t);
            if s == "=" || s == ":" {
                skip = true;
            }
            if skip || MODIFIERS.contains(&s) {
                continue;
            }
            words.push(s.to_string());
        }
        // A trailing array size belongs to the type; the name before it does not.
        let dims = words.iter().position(|w| w == "[").unwrap_or(words.len());
        let (head, tail) = words.split_at(dims);
        let mut head = head.to_vec();
        if head.len() >= 2 && head.last().is_some_and(|w| w.bytes().all(is_word_byte)) {
            head.pop();
        }
        head.extend_from_slice(tail);
        if !head.is_empty() {
            params.push(head);
        }
    };
    for t in &toks[open + 1..close] {
        let s = text(source, t);
        match s {
            "(" | "[" | "<" => nesting += 1,
            ")" | "]" | ">" => nesting -= 1,
            "," if nesting == 0 => {
                finish(&mut current);
                continue;
            }
            _ => {}
        }
        current.push(t);
    }
    finish(&mut current);
    params
}

/// A member function defined outside its struct: `ret S::m(params) { body }`.
struct OutOfLine<'a> {
    owner: &'a str,
    method: &'a str,
    /// Tokens: the item's first, the method name's, the parameter list's parentheses, the body's
    /// closing brace.
    item: usize,
    name: usize,
    open: usize,
    close: usize,
    end: usize,
}

/// A top-level declaration (variable, function, struct, cbuffer) between two positions.
#[derive(Clone, Copy)]
struct TopItem<'a> {
    first: usize,
    last: usize,
    name: Option<&'a str>,
}

/// Moves every member function defined outside its struct into the struct, in place of its
/// declaration, and moves the declarations those bodies use up to the struct.
fn inline_member_definitions_with_tokens(source: &str, toks: &[Token]) -> Option<String> {
    let is = |k: usize, s: &str| toks.get(k).is_some_and(|t| text(source, t) == s);
    let word_at = |k: usize| {
        toks.get(k)
            .filter(|t| t.kind == Kind::Word)
            .map(|t| text(source, t))
    };

    let mut structs: Vec<StructDef> = Vec::new();
    for k in 0..toks.len() {
        if toks[k].depth == 0
            && is(k, "struct")
            && let Some(name) = word_at(k + 1)
            && is(k + 2, "{")
            && let Some(close) = matching(source, toks, k + 2)
        {
            structs.push(StructDef {
                name,
                item: item_start(source, toks, k, 0),
                open: k + 2,
                close,
            });
        }
    }
    let mut definitions: Vec<OutOfLine> = Vec::new();
    let mut k = 0;
    while k + 3 < toks.len() {
        if toks[k].depth == 0
            && let Some(owner) = word_at(k)
            && structs.iter().any(|s| s.name == owner)
            && is(k + 1, "::")
            && let Some(method) = word_at(k + 2)
            && is(k + 3, "(")
            && let Some(close) = matching(source, toks, k + 3)
        {
            // An optional semantic, then the body.
            let mut body = close + 1;
            while body < toks.len() && !is(body, "{") && !is(body, ";") {
                body += 1;
            }
            if is(body, "{")
                && let Some(end) = matching(source, toks, body)
            {
                definitions.push(OutOfLine {
                    owner,
                    method,
                    item: item_start(source, toks, k, 0),
                    name: k + 2,
                    open: k + 3,
                    close,
                    end,
                });
                k = end + 1;
                continue;
            }
        }
        k += 1;
    }
    if definitions.is_empty() {
        return None;
    }

    let mut removed: Vec<Range<usize>> = Vec::new();
    let mut inserts: Vec<(usize, String)> = Vec::new();
    let mut moved_any = false;
    // Per struct that receives bodies: the identifiers they use, and the last definition moved.
    let mut uses: Vec<(usize, BTreeSet<&str>, usize)> = Vec::new();
    for (s_index, s) in structs.iter().enumerate() {
        // The struct's member declarations: `ret m(params) [: semantic];`.
        let member_depth = toks[s.open].depth + 1;
        let mut declarations: Vec<(usize, usize, usize, usize)> = Vec::new();
        for m in s.open + 1..s.close {
            if toks[m].depth == member_depth
                && toks[m].kind == Kind::Word
                && is(m + 1, "(")
                && let Some(close) = matching(source, &toks, m + 1)
            {
                let mut end = close + 1;
                while end < s.close
                    && !is(end, ";")
                    && !is(end, "{")
                    && toks[end].depth == member_depth
                {
                    end += 1;
                }
                if is(end, ";") {
                    declarations.push((item_start(source, &toks, m, member_depth), m, close, end));
                }
            }
        }
        let mut used: BTreeSet<&str> = BTreeSet::new();
        let mut last = 0usize;
        for d in definitions.iter().filter(|d| d.owner == s.name) {
            let types = parameter_types(source, &toks, d.open, d.close);
            let Some(&(first, _, _, semi)) = declarations.iter().find(|(_, m, close, _)| {
                text(source, &toks[*m]) == d.method
                    && parameter_types(source, &toks, m + 1, *close) == types
            }) else {
                continue;
            };
            // The return type (and modifiers): what comes before `S::`.
            let ret = &source[toks[d.item].start..toks[d.name - 2].start];
            let member = format!("{ret}{}", &source[toks[d.name].start..toks[d.end].end]);
            removed.push(toks[first].start..toks[semi].end);
            inserts.push((toks[first].start, member));
            removed.push(toks[d.item].start..toks[d.end].end);
            for t in &toks[d.open..d.end] {
                if t.kind == Kind::Word {
                    used.insert(text(source, t));
                }
            }
            last = last.max(d.end);
            moved_any = true;
        }
        if !used.is_empty() {
            uses.push((s_index, used, last));
        }
    }
    if !moved_any {
        return None;
    }

    // Top-level declarations between each struct and its last moved definition that the moved
    // bodies use (directly or through other moved declarations), unless they name a struct
    // that receives bodies: moved up, in order, before the first such struct.
    let receiving: HashSet<&str> = uses.iter().map(|(s, ..)| structs[*s].name).collect();
    let mut hoisted: BTreeSet<usize> = BTreeSet::new();
    let mut hoist_items: Vec<(usize, TopItem)> = Vec::new();
    for (s_index, used, last) in &uses {
        let s = &structs[*s_index];
        let items = top_items(source, toks, s.close + 1, *last, &definitions);
        let mut wanted: BTreeSet<&str> = used.clone();
        loop {
            let mut grew = false;
            for item in &items {
                let Some(name) = item.name else { continue };
                if !wanted.contains(name) || hoisted.contains(&item.first) {
                    continue;
                }
                let words: Vec<&str> = toks[item.first..=item.last]
                    .iter()
                    .filter(|t| t.kind == Kind::Word)
                    .map(|t| text(source, t))
                    .collect();
                if words.iter().any(|w| receiving.contains(w)) {
                    continue;
                }
                hoisted.insert(item.first);
                hoist_items.push((s.item, *item));
                for w in words {
                    grew |= wanted.insert(w);
                }
            }
            if !grew {
                break;
            }
        }
    }
    hoist_items.sort_by_key(|(_, item)| item.first);
    for (at, item) in hoist_items {
        let range = toks[item.first].start..toks[item.last].end;
        inserts.push((toks[at].start, format!("{}\n", &source[range.clone()])));
        removed.push(range);
    }
    Some(edit(source, removed, inserts))
}

/// `this.` before each call of a struct's member function in the bodies of its member functions.
fn qualify_member_calls_with_tokens(source: &str, toks: &[Token]) -> Option<String> {
    let is = |k: usize, s: &str| toks.get(k).is_some_and(|t| text(source, t) == s);
    let mut inserts = Vec::new();
    let mut k = 0;
    while k < toks.len() {
        let Some(close) = (is(k, "struct")
            && toks.get(k + 1).is_some_and(|t| t.kind == Kind::Word)
            && is(k + 2, "{"))
        .then(|| matching(source, toks, k + 2))
        .flatten() else {
            k += 1;
            continue;
        };
        let member_depth = toks[k + 2].depth + 1;
        // The member functions: their names, and their bodies' token ranges.
        let mut methods: HashSet<&str> = HashSet::new();
        let mut bodies: Vec<(usize, usize)> = Vec::new();
        let mut m = k + 3;
        while m < close {
            if toks[m].depth == member_depth
                && toks[m].kind == Kind::Word
                && is(m + 1, "(")
                && let Some(params) = matching(source, toks, m + 1)
            {
                let mut end = params + 1;
                while end < close && !is(end, ";") && !is(end, "{") {
                    end += 1;
                }
                // A static member function has no `this`: neither its body nor calls of it are
                // qualified.
                let first = item_start(source, toks, m, member_depth);
                if toks[first..m].iter().any(|t| text(source, t) == "static") {
                    m = if is(end, "{") {
                        matching(source, toks, end).map_or(end + 1, |b| b + 1)
                    } else {
                        end + 1
                    };
                    continue;
                }
                methods.insert(text(source, &toks[m]));
                if is(end, "{")
                    && let Some(body) = matching(source, toks, end)
                {
                    bodies.push((end, body));
                    m = body + 1;
                    continue;
                }
                m = end + 1;
                continue;
            }
            m += 1;
        }
        for (open, end) in bodies {
            for c in open + 1..end {
                let t = &toks[c];
                if t.kind == Kind::Word
                    && methods.contains(text(source, t))
                    && is(c + 1, "(")
                    && !(is(c - 1, ".") || is(c - 1, "::"))
                {
                    inserts.push((t.start, "this.".to_string()));
                }
            }
        }
        k = close + 1;
    }
    if inserts.is_empty() {
        return None;
    }
    Some(edit(source, Vec::new(), inserts))
}

/// The top-level items whose first token is in `from..to`, other than out-of-line member
/// definitions, with the name each declares.
fn top_items<'a>(
    source: &'a str,
    toks: &[Token],
    from: usize,
    to: usize,
    definitions: &[OutOfLine],
) -> Vec<TopItem<'a>> {
    let mut items = Vec::new();
    let mut k = from;
    while k < to.min(toks.len()) {
        if toks[k].depth != 0 || text(source, &toks[k]) == ";" {
            k += 1;
            continue;
        }
        // The item runs to its `;` at the top level, or to the brace closing its body (a
        // function, struct or cbuffer; `struct S { } s;` and initializer lists end at `;`).
        let mut j = k;
        let mut last = None;
        let mut name = None;
        while j < toks.len() {
            let s = text(source, &toks[j]);
            if s == ";" && toks[j].depth == 0 {
                last = Some(j);
                break;
            }
            if s == "(" && name.is_none() && j > k && toks[j - 1].kind == Kind::Word {
                name = Some(text(source, &toks[j - 1]));
            }
            if s == "{" && toks[j].depth == 0 {
                let Some(close) = matching(source, toks, j) else {
                    break;
                };
                let initializer = toks[k..j].iter().any(|t| text(source, t) == "=");
                if !initializer && toks.get(close + 1).is_none_or(|t| text(source, t) != ";") {
                    last = Some(close);
                    break;
                }
                j = close;
            }
            if matches!(s, "[" | "=" | ":")
                && name.is_none()
                && j > k
                && toks[j - 1].kind == Kind::Word
            {
                name = Some(text(source, &toks[j - 1]));
            }
            j += 1;
        }
        let Some(last) = last else { break };
        if name.is_none() && last > k {
            // `groupshared uint x;`: the word before the `;`.
            name = toks[k..last]
                .iter()
                .rev()
                .find(|t| t.kind == Kind::Word)
                .map(|t| text(source, t));
        }
        if !definitions.iter().any(|d| d.item == k) {
            items.push(TopItem {
                first: k,
                last,
                name,
            });
        }
        k = last + 1;
    }
    items
}

#[cfg(test)]
fn hoist_cbuffer_statics(source: &str) -> String {
    if !source.contains("cbuffer") || !source.contains("static") {
        return source.to_string();
    }
    let toks = tokens(source);
    hoist_cbuffer_statics_with_tokens(source, &toks).unwrap_or_else(|| source.to_string())
}

#[cfg(test)]
fn flatten_namespaces(source: &str) -> String {
    if !source.contains("namespace") {
        return source.to_string();
    }
    let toks = tokens(source);
    flatten_namespaces_with_tokens(source, &toks).unwrap_or_else(|| source.to_string())
}

#[cfg(test)]
fn inline_member_definitions(source: &str) -> String {
    if !source.contains("::") {
        return source.to_string();
    }
    let toks = tokens(source);
    inline_member_definitions_with_tokens(source, &toks).unwrap_or_else(|| source.to_string())
}

#[cfg(test)]
fn qualify_member_calls(source: &str) -> String {
    if !source.contains("struct") {
        return source.to_string();
    }
    let toks = tokens(source);
    qualify_member_calls_with_tokens(source, &toks).unwrap_or_else(|| source.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cbuffer_statics_move_after_the_block() {
        let source = "cbuffer UnityDOTSInstancing_Props : register(b2) {\n    uint Meta_A;\n    static const int Mode_A = 1;\n    uint Meta_B;\n    static const int Mode_B = Mode_A + 1;\n};\nfloat4 f() { return Mode_B; }\n";
        let fixed = hoist_cbuffer_statics(source);
        let block = &fixed[..fixed.find('}').unwrap()];
        assert!(
            block.contains("uint Meta_A;") && block.contains("uint Meta_B;"),
            "{fixed}"
        );
        assert!(!block.contains("static"), "{fixed}");
        let after = &fixed[fixed.find("};").unwrap()..];
        let (a, b) = (
            after.find("Mode_A = 1").unwrap(),
            after.find("Mode_B = Mode_A + 1").unwrap(),
        );
        assert!(a < b, "{fixed}");
        // glslang then reads the constant (2), not a block member (0): the fragment program
        // compiles to a constant colour.
        let members = |source: &str| -> Vec<String> {
            let program = format!("{source}float4 frag() : SV_Target {{ return f() + Meta_A; }}\n");
            let compiler = shaderc::Compiler::new().unwrap();
            let mut o = shaderc::CompileOptions::new().unwrap();
            o.set_source_language(shaderc::SourceLanguage::HLSL);
            let spirv = compiler
                .compile_into_spirv(
                    &program,
                    shaderc::ShaderKind::Fragment,
                    "t",
                    "frag",
                    Some(&o),
                )
                .unwrap();
            let module =
                naga::front::spv::parse_u8_slice(spirv.as_binary_u8(), &Default::default())
                    .unwrap();
            let block = module
                .global_variables
                .iter()
                .find_map(|(_, v)| match &module.types[v.ty].inner {
                    naga::TypeInner::Struct { members, .. } => Some(members.clone()),
                    _ => None,
                })
                .unwrap();
            block.iter().filter_map(|m| m.name.clone()).collect()
        };
        let simple = "cbuffer P { uint Meta_A; static const int Mode_A = 1; };\nfloat4 f() { return Mode_A; }\n";
        assert!(
            members(simple).iter().any(|m| m == "Mode_A"),
            "glslang now keeps statics out of cbuffers: the rewrite may be unnecessary"
        );
        assert_eq!(members(&fixed), ["Meta_A", "Meta_B"]);
        // Unchanged: a source without statics in a block.
        let plain = "cbuffer C { float4 x; };\nstatic const float k = 1;\n";
        assert_eq!(hoist_cbuffer_statics(plain), plain);
    }

    fn squash(s: &str) -> String {
        s.split_whitespace().collect::<Vec<_>>().join(" ")
    }

    #[test]
    fn namespaces_and_their_qualifiers_are_dropped() {
        let source = "namespace A { struct S { uint x; }; groupshared uint g[4]; uint f() { return g[0]; } }\n\
                      using namespace A;\n\
                      uint h(A::S s) { A::S t = (A::S)0; return A::f() + s.x + t.x; }";
        assert_eq!(
            squash(&flatten_namespaces(source)),
            squash(
                "struct S { uint x; }; groupshared uint g[4]; uint f() { return g[0]; }\n\
                 uint h(S s) { S t = (S)0; return f() + s.x + t.x; }"
            )
        );
        // Nested namespaces, and a source without any, are read alike.
        assert_eq!(
            squash(&flatten_namespaces(
                "namespace A { namespace B { int k; } } int m() { return A::B::k; }"
            )),
            "int k; int m() { return k; }"
        );
        let plain = "struct S { uint x; }; // namespace in a comment {\n";
        assert_eq!(flatten_namespaces(plain), plain);
    }

    #[test]
    fn member_definitions_move_into_their_struct() {
        let source = "struct Wave { uint i; uint Get(); void Init(uint g); uint Sum(uint v); int Sum(int v); };\n\
                      groupshared uint g_Scratch[8];\n\
                      static const uint K = 2;\n\
                      uint Twice(uint v) { return v * K; }\n\
                      uint Wave::Get() { return i; }\n\
                      void Wave::Init(uint groupIndex) { i = groupIndex; }\n\
                      int Wave::Sum(int v) { return v; }\n\
                      uint Wave::Sum(uint v) { return Twice(g_Scratch[v]); }\n\
                      uint Other(Wave w) { return w.Get(); }";
        let out = squash(&inline_member_definitions(source));
        assert_eq!(
            out,
            squash(
                "groupshared uint g_Scratch[8];\nstatic const uint K = 2;\nuint Twice(uint v) { return v * K; }\n\
                 struct Wave { uint i; uint Get() { return i; } void Init(uint groupIndex) { i = groupIndex; } \
                 uint Sum(uint v) { return Twice(g_Scratch[v]); } int Sum(int v) { return v; } };\n\
                 uint Other(Wave w) { return w.Get(); }"
            )
        );
    }

    /// Calls between member functions are qualified (in moved and in-struct bodies alike); a
    /// call of another object's member, a free function and a declaration are not.
    #[test]
    fn member_calls_are_qualified() {
        let source = "uint Free(uint v) { return v; }\n\
                      struct S { uint x; uint And(uint v) { return v & x; } \
                      bool All(bool v) { S o = (S)0; return And(v) != o.And(v) + Free(x); } };";
        assert_eq!(
            squash(&qualify_member_calls(source)),
            squash(
                "uint Free(uint v) { return v; }\n\
                 struct S { uint x; uint And(uint v) { return v & x; } \
                 bool All(bool v) { S o = (S)0; return this.And(v) != o.And(v) + Free(x); } };"
            )
        );
        // Static member functions have no `this`.
        let statics = "struct T { static uint One() { return 1u; } static uint Two() { return One() + One(); } };";
        assert_eq!(qualify_member_calls(statics), statics);
    }

    /// A declaration the bodies use that needs the struct stays where it is; declarations the
    /// bodies do not use stay too.
    #[test]
    fn declarations_needing_the_struct_stay() {
        let source = "struct S { uint x; uint F(); };\n\
                      uint Unused() { return 1; }\n\
                      uint Uses(S s) { return s.x; }\n\
                      uint S::F() { return Uses(this); }";
        let out = squash(&inline_member_definitions(source));
        assert_eq!(
            out,
            squash(
                "struct S { uint x; uint F() { return Uses(this); } };\n\
                 uint Unused() { return 1; }\nuint Uses(S s) { return s.x; }"
            )
        );
    }

    /// Glslang reads the result: Threading's shape (namespace, out-of-line members, scratch
    /// memory declared after the struct, a struct parameter of semantics for the kernel).
    #[test]
    fn glslang_reads_the_rewritten_threading_shape() {
        let source = r#"
#line 1 "Threading.hlsl"
namespace Threading
{
    struct Wave
    {
        uint indexG;
        uint GetIndex();
        void Init(uint groupIndex);
        uint Sum(uint v);
        float Sum(float v);
        uint And(uint v);
        bool AllTrue(bool v);
    };
    struct Group
    {
        uint groupIndex : SV_GroupIndex;
        uint3 groupID : SV_GroupID;
        Wave GetWave() { Wave wave = (Wave)0; wave.Init(groupIndex); return wave; }
        uint GetWaveCount();
    };
}
#line 1 "ThreadingEmuImpl.hlsl"
namespace Threading
{
    groupshared uint g_Scratch[64];
    uint Wave::GetIndex() { return indexG; }
    void Wave::Init(uint groupIndex) { indexG = groupIndex; }
    uint Wave::Sum(uint v) { GroupMemoryBarrierWithGroupSync(); g_Scratch[indexG] = v; GroupMemoryBarrierWithGroupSync(); return g_Scratch[0]; }
    float Wave::Sum(float v) { return asfloat(Sum(asuint(v))); }
    uint Wave::And(uint v) { return v & indexG; }
    bool Wave::AllTrue(bool v) { return And(v) != 0u; }
    uint Group::GetWaveCount() { return 2u; }
}
RWStructuredBuffer<uint> o;
[numthreads(64, 1, 1)]
void Kernel(Threading::Group group)
{
    Threading::Wave wave = group.GetWave();
    o[group.groupIndex] = wave.Sum(wave.GetIndex()) + group.GetWaveCount() + wave.AllTrue(true);
}
"#;
        let fixed = flatten_scopes(source);
        let compiler = shaderc::Compiler::new().unwrap();
        let mut o = shaderc::CompileOptions::new().unwrap();
        o.set_source_language(shaderc::SourceLanguage::HLSL);
        assert!(
            compiler
                .compile_into_spirv(
                    source,
                    shaderc::ShaderKind::Compute,
                    "t",
                    "Kernel",
                    Some(&o)
                )
                .is_err(),
            "glslang now reads namespaces: the rewrite may be unnecessary"
        );
        if let Err(e) = compiler.compile_into_spirv(
            &fixed,
            shaderc::ShaderKind::Compute,
            "t",
            "Kernel",
            Some(&o),
        ) {
            panic!("{e}\n{fixed}");
        }
    }

    fn merge_duplicate_cbuffers(source: &str) -> String {
        if !source.contains("cbuffer") {
            return source.to_string();
        }
        let toks = tokens(source);
        merge_duplicate_cbuffers_with_tokens(source, &toks).unwrap_or_else(|| source.to_string())
    }

    #[test]
    fn duplicate_cbuffers_merge_preserving_declaration_order() {
        let source = "\
cbuffer UnityPerMaterial {
    float4 _BaseMap_ST;
    float4 _BaseColor;
    float _Cutoff;
};
float4 HelperColor() { return _BaseColor; }
cbuffer UnityPerMaterial {
    float4 _AdditionalMap_ST;
    float _IgnoreFog;
};
cbuffer UnityPerMaterial {
    float _ExtraFlag;
};
";
        let fixed = merge_duplicate_cbuffers(source);
        assert_eq!(
            fixed.matches("cbuffer UnityPerMaterial").count(),
            1,
            "{fixed}"
        );
        let open = fixed.find('{').unwrap();
        let close = fixed.find('}').unwrap();
        let body = &fixed[open..close];
        let p_base = body.find("_BaseMap_ST").unwrap();
        let p_cutoff = body.find("_Cutoff").unwrap();
        let p_add = body.find("_AdditionalMap_ST").unwrap();
        let p_fog = body.find("_IgnoreFog").unwrap();
        let p_extra = body.find("_ExtraFlag").unwrap();
        assert!(
            p_base < p_cutoff && p_cutoff < p_add && p_add < p_fog && p_fog < p_extra,
            "{fixed}"
        );
        assert!(fixed.contains("HelperColor()"), "{fixed}");

        // Control: distinct cbuffers are left completely untouched.
        let distinct =
            "cbuffer UnityPerDraw { float4x4 m; };\ncbuffer UnityPerMaterial { float4 c; };\n";
        assert_eq!(merge_duplicate_cbuffers(distinct), distinct);
    }

    #[test]
    fn duplicate_cbuffers_disambiguate_when_unsafe_to_merge() {
        // 1. Intervening struct used by second block -> cannot move above struct, disambiguated in place.
        let with_struct = "\
cbuffer UnityPerMaterial { float4 _BaseColor; };
struct ExtraParams { float4 tint; };
cbuffer UnityPerMaterial { ExtraParams _Extra; };
";
        let fixed_struct = merge_duplicate_cbuffers(with_struct);
        assert!(
            fixed_struct.contains("cbuffer UnityPerMaterial {"),
            "{fixed_struct}"
        );
        assert!(
            fixed_struct.contains("cbuffer UnityPerMaterial__unbound_cb1 {"),
            "{fixed_struct}"
        );
        assert_eq!(
            canonical_cbuffer_name("UnityPerMaterial__unbound_cb1"),
            "UnityPerMaterial"
        );
        assert_eq!(
            canonical_cbuffer_name("UnityPerMaterial"),
            "UnityPerMaterial"
        );

        // 2. Intervening static const array length used by second block -> disambiguated in place.
        let with_const = "\
cbuffer MyBuf { float4 _A; };
static const int COUNT = 4;
cbuffer MyBuf { float4 _Arr[COUNT]; };
";
        let fixed_const = merge_duplicate_cbuffers(with_const);
        assert!(
            fixed_const.contains("cbuffer MyBuf__unbound_cb1 {"),
            "{fixed_const}"
        );

        // 3. packoffset present -> disambiguated rather than colliding registers.
        let with_pack = "\
cbuffer MyBuf { float4 _A : packoffset(c0); };
cbuffer MyBuf { float4 _B : packoffset(c0); };
";
        let fixed_pack = merge_duplicate_cbuffers(with_pack);
        assert!(
            fixed_pack.contains("cbuffer MyBuf__unbound_cb1 {"),
            "{fixed_pack}"
        );

        // 4. Conflicting explicit register bindings -> disambiguated.
        let diff_reg = "\
cbuffer MyBuf : register(b0) { float4 _A; };
cbuffer MyBuf : register(b1) { float4 _B; };
";
        let fixed_reg = merge_duplicate_cbuffers(diff_reg);
        assert!(
            fixed_reg.contains("cbuffer MyBuf__unbound_cb1 : register(b1)"),
            "{fixed_reg}"
        );

        // 5. Identical explicit register bindings -> merged cleanly.
        let same_reg = "\
cbuffer MyBuf : register(b2) { float4 _A; };
cbuffer MyBuf : register(b2) { float4 _B; };
";
        let fixed_same = merge_duplicate_cbuffers(same_reg);
        assert_eq!(
            fixed_same.matches("cbuffer MyBuf").count(),
            1,
            "{fixed_same}"
        );
        assert!(
            fixed_same.contains("_A") && fixed_same.contains("_B"),
            "{fixed_same}"
        );

        // 6. Empty duplicate cbuffer -> removed cleanly.
        let with_empty = "\
cbuffer UnityPerMaterial { float4 _A; };
cbuffer UnityPerMaterial { };
";
        let fixed_empty = merge_duplicate_cbuffers(with_empty);
        assert_eq!(
            fixed_empty.matches("cbuffer UnityPerMaterial").count(),
            1,
            "{fixed_empty}"
        );

        // 7. Function with default parameter value (`= 1.0` inside `(...)`) followed by struct,
        //    static const, attributed const, or typedef enum -> declarations after the function
        //    must still be detected so the second block is disambiguated rather than hoisted above.
        let after_default_param_fn = "\
cbuffer UnityPerMaterial { float4 _BaseColor; };
float4 Helper(float x = 1.0) { return _BaseColor * x; }
struct CustomParams { float4 tint; };
cbuffer UnityPerMaterial { CustomParams _Extra; };
";
        let fixed_fn_struct = merge_duplicate_cbuffers(after_default_param_fn);
        assert!(
            fixed_fn_struct.contains("cbuffer UnityPerMaterial__unbound_cb1 {"),
            "{fixed_fn_struct}"
        );

        let after_default_param_const = "\
cbuffer MyBuf { float4 _A; };
float Helper(float x = 0.5) { return x; }
[allow_uav_condition] static const int COUNT = 4;
cbuffer MyBuf { float4 _Arr[COUNT]; };
";
        let fixed_fn_const = merge_duplicate_cbuffers(after_default_param_const);
        assert!(
            fixed_fn_const.contains("cbuffer MyBuf__unbound_cb1 {"),
            "{fixed_fn_const}"
        );

        let with_typedef_enum = "\
cbuffer MyBuf { float4 _A; };
typedef enum { ENUM_COUNT = 4 } MyEnum;
cbuffer MyBuf { float4 _Arr[ENUM_COUNT]; };
";
        let fixed_td_enum = merge_duplicate_cbuffers(with_typedef_enum);
        assert!(
            fixed_td_enum.contains("cbuffer MyBuf__unbound_cb1 {"),
            "{fixed_td_enum}"
        );
    }
}
