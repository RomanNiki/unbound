//! Lowering of HLSL fixed-size array `.Length` compile-time properties to integer literals.
//!
//! FXC and DXC expose `.Length` on fixed-size HLSL arrays (for example `kOffsets.Length`,
//! `matrixArr[i].Length`, `s.weights.Length`, or inferred-size `static const float a[] = { ... };
//! a.Length`). glslang's HLSL front end rejects `.Length` with
//! `error: '.' : cannot apply to an array: Length`.
//!
//! This pass tracks lexical scopes, `struct` member tables, `cbuffer`/`tbuffer` globals, integer
//! `const`/`enum` values, and array dimensions (explicit constant expressions and initializer-
//! inferred outer dimensions) on [`crate::scopes::Token`] streams, rewriting only `.Length`
//! accesses whose receiver resolves to a fixed-size array while leaving struct fields named
//! `Length`, method calls `Length()`, comments, and string literals untouched.

use std::collections::HashMap;
use std::ops::Range;

#[cfg(test)]
use crate::scopes::tokens;
use crate::scopes::{Kind, Token, edit, matching, text};

/// Cheap pre-check before tokenizing a shader program.
pub(crate) fn array_length_may_apply(source: &str) -> bool {
    source.contains("Length")
}

#[cfg(test)]
pub(crate) fn array_length(source: &str) -> String {
    if !array_length_may_apply(source) {
        return source.to_string();
    }
    let toks = tokens(source);
    array_length_with_tokens(source, &toks).unwrap_or_else(|| source.to_string())
}

/// Lowers fixed-size HLSL array `.Length` accesses to their compile-time integer lengths.
/// Returns `None` when no array `.Length` access is rewritten.
pub(crate) fn array_length_with_tokens(source: &str, toks: &[Token]) -> Option<String> {
    if !has_dot_length(source, toks) {
        return None;
    }

    let mut state = Lowerer::new(source, toks);
    state.walk_range(0, toks.len(), false);
    if state.edits.is_empty() {
        return None;
    }

    // Sort outermost-first so nested `.Length` inside an outer array subscript (such as
    // `m[a.Length - 1].Length`) applies only the outer replacement without overlapping ranges.
    state
        .edits
        .sort_by(|a, b| a.0.cmp(&b.0).then_with(|| b.1.cmp(&a.1)));
    let mut removed: Vec<Range<usize>> = Vec::with_capacity(state.edits.len());
    let mut inserts: Vec<(usize, String)> = Vec::with_capacity(state.edits.len());
    let mut last_end = 0usize;
    for (start, end, replacement) in state.edits {
        if start < last_end {
            continue;
        }
        removed.push(start..end);
        inserts.push((start, replacement));
        last_end = end;
    }
    Some(edit(source, removed, inserts))
}

fn has_dot_length(source: &str, toks: &[Token]) -> bool {
    toks.windows(2).enumerate().any(|(i, w)| {
        w[0].kind == Kind::Punct
            && text(source, &w[0]) == "."
            && w[1].kind == Kind::Word
            && text(source, &w[1]) == "Length"
            && !toks
                .get(i + 2)
                .is_some_and(|t| t.kind == Kind::Punct && text(source, t) == "(")
    })
}

#[derive(Clone, Debug)]
struct VarInfo<'a> {
    /// Known array dimensions, outermost first (empty for non-array variables).
    dims: Vec<usize>,
    /// Declared base type name (used to resolve struct member arrays).
    type_name: &'a str,
}

#[derive(Default)]
struct Scope<'a> {
    vars: HashMap<&'a str, VarInfo<'a>>,
    consts: HashMap<&'a str, i64>,
}

struct Lowerer<'a> {
    source: &'a str,
    toks: &'a [Token],
    structs: HashMap<&'a str, HashMap<&'a str, VarInfo<'a>>>,
    scopes: Vec<Scope<'a>>,
    edits: Vec<(usize, usize, String)>,
}

impl<'a> Lowerer<'a> {
    fn new(source: &'a str, toks: &'a [Token]) -> Self {
        Self {
            source,
            toks,
            structs: HashMap::new(),
            scopes: vec![Scope::default()],
            edits: Vec::new(),
        }
    }

    #[inline]
    fn tok_text(&self, k: usize) -> &'a str {
        text(self.source, &self.toks[k])
    }

    #[inline]
    fn is_punct(&self, k: usize, end: usize, p: &str) -> bool {
        k < end && self.toks[k].kind == Kind::Punct && self.tok_text(k) == p
    }

    #[inline]
    fn is_word(&self, k: usize, end: usize, w: &str) -> bool {
        k < end && self.toks[k].kind == Kind::Word && self.tok_text(k) == w
    }

    #[inline]
    fn word_at(&self, k: usize, end: usize) -> Option<&'a str> {
        (k < end && self.toks[k].kind == Kind::Word).then(|| self.tok_text(k))
    }

    fn lookup_var(&self, name: &str) -> Option<&VarInfo<'a>> {
        self.scopes.iter().rev().find_map(|s| s.vars.get(name))
    }

    fn lookup_const(&self, name: &str) -> Option<i64> {
        for scope in self.scopes.iter().rev() {
            if let Some(&val) = scope.consts.get(name) {
                return Some(val);
            }
            if scope.vars.contains_key(name) {
                return None;
            }
        }
        None
    }

    fn insert_var(&mut self, global: bool, name: &'a str, info: VarInfo<'a>) {
        let scope = if global {
            &mut self.scopes[0]
        } else {
            self.scopes.last_mut().expect("global scope exists")
        };
        scope.vars.insert(name, info);
    }

    fn insert_const(&mut self, global: bool, name: &'a str, val: i64) {
        let scope = if global {
            &mut self.scopes[0]
        } else {
            self.scopes.last_mut().expect("global scope exists")
        };
        scope.consts.insert(name, val);
    }

    fn skip_attributes(&self, mut k: usize, end: usize) -> usize {
        while self.is_punct(k, end, "[") {
            let Some(close) = matching(self.source, self.toks, k).filter(|&c| c < end) else {
                break;
            };
            k = close + 1;
        }
        k
    }

    /// Walks statements/declarations in `toks[start..end]`. When `declare_in_global` is true
    /// (for `cbuffer`/`tbuffer` bodies), declarations are added to `scopes[0]`.
    fn walk_range(&mut self, start: usize, end: usize, declare_in_global: bool) {
        let mut k = start;
        while k < end {
            k = self.walk_item(k, end, declare_in_global);
        }
    }

    fn walk_item(&mut self, start: usize, end: usize, declare_in_global: bool) -> usize {
        let mut k = self.skip_attributes(start, end);
        if k >= end {
            return end;
        }
        if self.is_punct(k, end, ";") {
            return k + 1;
        }
        if self.is_punct(k, end, "{") {
            if let Some(close) = matching(self.source, self.toks, k).filter(|&c| c < end) {
                self.scopes.push(Scope::default());
                self.walk_range(k + 1, close, false);
                self.scopes.pop();
                return close + 1;
            }
            return k + 1;
        }

        if let Some(w) = self.word_at(k, end) {
            match w {
                "cbuffer" | "tbuffer" => {
                    return self.walk_cbuffer(k, end);
                }
                "struct" => {
                    if let Some(next) = self.try_walk_struct(k, end, declare_in_global) {
                        return next;
                    }
                    // Elaborated struct type in a variable declaration: `struct Foo x[4];`
                    k += 1;
                }
                "enum" => {
                    if let Some(next) = self.try_walk_enum(k, end, declare_in_global) {
                        return next;
                    }
                }
                "for" => {
                    return self.walk_for(k, end);
                }
                "if" | "while" | "switch" => {
                    return self.walk_paren_control(k, end);
                }
                "else" | "do" => {
                    return k + 1;
                }
                "case" => {
                    let mut cur = k + 1;
                    let mut depth = 0usize;
                    while cur < end {
                        if self.toks[cur].kind == Kind::Punct {
                            match self.tok_text(cur) {
                                "(" | "[" | "{" => depth += 1,
                                ")" | "]" | "}" => depth = depth.saturating_sub(1),
                                ":" if depth == 0 => break,
                                ";" if depth == 0 => break,
                                _ => {}
                            }
                        }
                        cur += 1;
                    }
                    self.scan_expr(k + 1, cur);
                    return (cur + 1).min(end);
                }
                "default" if self.is_punct(k + 1, end, ":") => {
                    return k + 2;
                }
                "typedef" => {
                    let semi = self.find_statement_end(k, end);
                    return (semi + 1).min(end);
                }
                _ => {
                    // Qualifier-prefixed inline struct declaration:
                    // `static struct Foo { ... } a;` or `static struct { ... } arr[4];`
                    let mut q = k;
                    while let Some(qw) = self.word_at(q, end) {
                        if is_type_qualifier(qw) {
                            q += 1;
                        } else {
                            break;
                        }
                    }
                    if q > k
                        && self.is_word(q, end, "struct")
                        && let Some(next) = self.try_walk_struct(q, end, declare_in_global)
                    {
                        return next;
                    }
                }
            }
        }

        // Function definition or variable declaration?
        if let Some(next) = self.try_walk_func_or_decl(k, end, declare_in_global) {
            return next;
        }

        // Plain statement / expression up to `;` (or `{` / `}` boundary).
        let stmt_end = self.find_statement_end(k, end);
        self.scan_expr(k, stmt_end);
        if stmt_end < end && self.is_punct(stmt_end, end, ";") {
            stmt_end + 1
        } else {
            stmt_end.max(k + 1)
        }
    }

    fn walk_cbuffer(&mut self, k: usize, end: usize) -> usize {
        let mut cur = k + 1;
        while cur < end && !self.is_punct(cur, end, "{") && !self.is_punct(cur, end, ";") {
            cur += 1;
        }
        if self.is_punct(cur, end, "{")
            && let Some(close) = matching(self.source, self.toks, cur).filter(|&c| c < end)
        {
            self.walk_range(cur + 1, close, true);
            let after = close + 1;
            return if self.is_punct(after, end, ";") {
                after + 1
            } else {
                after
            };
        }
        (cur + 1).min(end)
    }

    fn try_walk_struct(&mut self, k: usize, end: usize, declare_in_global: bool) -> Option<usize> {
        // `struct Name [: Base] { ... } [declarators];` or anonymous `struct { ... } vars;`
        let mut cur = k + 1;
        let struct_name = if let Some(name) = self.word_at(cur, end) {
            cur += 1;
            Some(name)
        } else {
            None
        };
        let mut base_name = None;
        if self.is_punct(cur, end, ":") {
            cur += 1;
            if let Some(base) = self.word_at(cur, end) {
                base_name = Some(base);
                cur += 1;
            }
        }
        if !self.is_punct(cur, end, "{") {
            return None;
        }
        let close = matching(self.source, self.toks, cur).filter(|&c| c < end)?;

        let mut members: HashMap<&'a str, VarInfo<'a>> = HashMap::new();
        if let Some(base) = base_name
            && let Some(base_members) = self.structs.get(base)
        {
            members.extend(base_members.iter().map(|(&n, info)| (n, info.clone())));
        }

        // First pass: collect member variable declarations so member functions declared earlier in
        // the struct can see fields declared later.
        let mut member_consts: HashMap<&'a str, i64> = HashMap::new();
        let mut member_funcs: Vec<(usize, usize, usize, usize)> = Vec::new();
        self.scopes.push(Scope::default());
        let mut m = cur + 1;
        while m < close {
            m = self.skip_attributes(m, close);
            if m >= close {
                break;
            }
            if self.is_punct(m, close, ";") {
                m += 1;
                continue;
            }
            if let Some(parsed) = self.parse_type_head(m, close) {
                let name_idx = parsed.after_type;
                if let Some(member_name) = self.word_at(name_idx, close)
                    && !is_control_keyword(member_name)
                {
                    if self.is_punct(name_idx + 1, close, "(")
                        && let Some(p_close) =
                            matching(self.source, self.toks, name_idx + 1).filter(|&c| c < close)
                    {
                        let mut body = p_close + 1;
                        while body < close
                            && !self.is_punct(body, close, "{")
                            && !self.is_punct(body, close, ";")
                        {
                            body += 1;
                        }
                        if self.is_punct(body, close, "{")
                            && let Some(b_close) =
                                matching(self.source, self.toks, body).filter(|&c| c < close)
                        {
                            member_funcs.push((name_idx + 1, p_close, body, b_close));
                            m = b_close + 1;
                            continue;
                        }
                        self.scan_expr(name_idx + 2, p_close);
                        m = (body + 1).min(close);
                        continue;
                    }
                    if self.is_declarator_follow(name_idx + 1, close) {
                        let next = self.parse_declarators(
                            name_idx,
                            close,
                            parsed.type_name,
                            parsed.is_const,
                            |this, var_name, info, const_val| {
                                members.insert(var_name, info.clone());
                                this.insert_var(false, var_name, info);
                                if let Some(v) = const_val {
                                    member_consts.insert(var_name, v);
                                    this.insert_const(false, var_name, v);
                                }
                            },
                        );
                        m = next;
                        continue;
                    }
                }
            }
            let stmt_end = self.find_statement_end(m, close);
            m = (stmt_end + 1).min(close);
        }
        self.scopes.pop();

        let type_key =
            struct_name.unwrap_or(&self.source[self.toks[k].start..self.toks[close].end]);
        self.structs.insert(type_key, members.clone());

        // Second pass: walk member function bodies with struct members and `this` in scope.
        for (p_open, p_close, b_open, b_close) in member_funcs {
            self.scopes.push(Scope::default());
            if let Some(scope) = self.scopes.last_mut() {
                for (&n, info) in &members {
                    scope.vars.insert(n, info.clone());
                }
                for (&n, &v) in &member_consts {
                    scope.consts.insert(n, v);
                }
                scope.vars.insert(
                    "this",
                    VarInfo {
                        dims: Vec::new(),
                        type_name: type_key,
                    },
                );
            }
            self.parse_param_list(p_open + 1, p_close);
            self.walk_range(b_open + 1, b_close, false);
            self.scopes.pop();
        }

        // Optional inline variable declarators after `}` before `;`
        // (e.g. `struct S { ... } a[2];` or anonymous `struct { float Length; } a;`).
        let after = close + 1;
        if self.is_punct(after, end, ";") {
            return Some(after + 1);
        }
        if self
            .word_at(after, end)
            .is_some_and(|w| !is_control_keyword(w))
        {
            let next =
                self.parse_declarators(after, end, type_key, false, |this, var_name, info, _| {
                    this.insert_var(declare_in_global, var_name, info);
                });
            return Some(next);
        }
        Some(after)
    }

    fn try_walk_enum(&mut self, k: usize, end: usize, declare_in_global: bool) -> Option<usize> {
        let mut cur = k + 1;
        if self.is_word(cur, end, "class") {
            cur += 1;
        }
        if self.word_at(cur, end).is_some() {
            cur += 1;
        }
        if self.is_punct(cur, end, ":") {
            cur += 1;
            if self.word_at(cur, end).is_some() {
                cur += 1;
            }
        }
        if !self.is_punct(cur, end, "{") {
            return None;
        }
        let close = matching(self.source, self.toks, cur).filter(|&c| c < end)?;
        let mut next_val: i64 = 0;
        let mut m = cur + 1;
        while m < close {
            let Some(name) = self.word_at(m, close) else {
                m += 1;
                continue;
            };
            m += 1;
            if self.is_punct(m, close, "=") {
                m += 1;
                let expr_start = m;
                let mut depth = 0usize;
                while m < close {
                    let t = self.tok_text(m);
                    if self.toks[m].kind == Kind::Punct {
                        match t {
                            "(" | "[" | "{" => depth += 1,
                            ")" | "]" | "}" => depth = depth.saturating_sub(1),
                            "," if depth == 0 => break,
                            _ => {}
                        }
                    }
                    m += 1;
                }
                self.scan_expr(expr_start, m);
                if let Some(v) = self.eval_const_expr(expr_start, m) {
                    next_val = v;
                }
            }
            self.insert_const(declare_in_global, name, next_val);
            next_val = next_val.saturating_add(1);
            if self.is_punct(m, close, ",") {
                m += 1;
            }
        }
        let mut after = close + 1;
        while after < end && !self.is_punct(after, end, ";") {
            after += 1;
        }
        Some((after + 1).min(end))
    }

    fn walk_for(&mut self, k: usize, end: usize) -> usize {
        if !self.is_punct(k + 1, end, "(") {
            return k + 1;
        }
        let Some(p_close) = matching(self.source, self.toks, k + 1).filter(|&c| c < end) else {
            return k + 1;
        };
        self.scopes.push(Scope::default());
        // Split header into init; cond; inc
        let mut cur = k + 2;
        let semi1 = self.find_at_depth_zero(cur, p_close, ";");
        if let Some(s1) = semi1 {
            // Init may be a declaration or an expression.
            if self.try_walk_func_or_decl(cur, s1 + 1, false).is_none() {
                self.scan_expr(cur, s1);
            }
            cur = s1 + 1;
            if let Some(s2) = self.find_at_depth_zero(cur, p_close, ";") {
                self.scan_expr(cur, s2);
                self.scan_expr(s2 + 1, p_close);
            } else {
                self.scan_expr(cur, p_close);
            }
        } else {
            self.scan_expr(cur, p_close);
        }
        // Body of `for`
        let body_next = self.walk_item(p_close + 1, end, false);
        self.scopes.pop();
        body_next
    }

    fn walk_paren_control(&mut self, k: usize, end: usize) -> usize {
        let is_if = self.is_word(k, end, "if");
        if self.is_punct(k + 1, end, "(")
            && let Some(p_close) = matching(self.source, self.toks, k + 1).filter(|&c| c < end)
        {
            self.scan_expr(k + 2, p_close);
            // `do { ... } while (cond);` ends with `;`; other controls have a body statement.
            if self.is_punct(p_close + 1, end, ";") {
                return p_close + 2;
            }
            let mut next = self.walk_item(p_close + 1, end, false);
            if is_if && self.is_word(next, end, "else") {
                next = self.walk_item(next + 1, end, false);
            }
            return next;
        }
        k + 1
    }

    fn try_walk_func_or_decl(
        &mut self,
        k: usize,
        end: usize,
        declare_in_global: bool,
    ) -> Option<usize> {
        let parsed = self.parse_type_head(k, end)?;
        let name_idx = parsed.after_type;
        let name = self.word_at(name_idx, end)?;
        if is_control_keyword(name) {
            return None;
        }

        // Function declaration or definition: `Type Name(params) [: sem] { ... }` or `;`
        if self.is_punct(name_idx + 1, end, "(")
            && let Some(p_close) =
                matching(self.source, self.toks, name_idx + 1).filter(|&c| c < end)
        {
            let mut cur = p_close + 1;
            // Skip optional `: SEMANTIC` or `const`
            while cur < end && !self.is_punct(cur, end, "{") && !self.is_punct(cur, end, ";") {
                if self.is_punct(cur, end, "(")
                    && let Some(c) = matching(self.source, self.toks, cur).filter(|&c| c < end)
                {
                    cur = c + 1;
                    continue;
                }
                cur += 1;
            }
            if self.is_punct(cur, end, "{")
                && let Some(b_close) = matching(self.source, self.toks, cur).filter(|&c| c < end)
            {
                self.scopes.push(Scope::default());
                self.parse_param_list(name_idx + 2, p_close);
                self.walk_range(cur + 1, b_close, false);
                self.scopes.pop();
                return Some(b_close + 1);
            }
            if self.is_punct(cur, end, ";") {
                self.scan_expr(name_idx + 2, p_close);
                return Some(cur + 1);
            }
            return None;
        }

        if !self.is_declarator_follow(name_idx + 1, end) {
            return None;
        }

        let next = self.parse_declarators(
            name_idx,
            end,
            parsed.type_name,
            parsed.is_const,
            |this, var_name, info, const_val| {
                this.insert_var(declare_in_global, var_name, info);
                if let Some(v) = const_val {
                    this.insert_const(declare_in_global, var_name, v);
                }
            },
        );
        Some(next)
    }

    fn parse_param_list(&mut self, start: usize, end: usize) {
        let mut k = start;
        while k < end {
            let comma = self.find_at_depth_zero(k, end, ",").unwrap_or(end);
            let p_start = self.skip_attributes(k, comma);
            if let Some(parsed) = self.parse_type_head(p_start, comma) {
                let name_idx = parsed.after_type;
                if let Some(name) = self.word_at(name_idx, comma)
                    && !is_control_keyword(name)
                {
                    let (mut dims, had_unsized_outer, after_dims) =
                        self.parse_array_dims(name_idx + 1, comma);
                    if had_unsized_outer {
                        dims.clear();
                    }
                    // Scan any default parameter expression after `=`
                    let mut scan = after_dims;
                    while scan < comma && !self.is_punct(scan, comma, "=") {
                        scan += 1;
                    }
                    if scan < comma {
                        self.scan_expr(scan + 1, comma);
                    }
                    self.insert_var(
                        false,
                        name,
                        VarInfo {
                            dims,
                            type_name: parsed.type_name,
                        },
                    );
                }
            }
            k = (comma + 1).min(end);
        }
    }

    fn parse_type_head(&self, start: usize, end: usize) -> Option<TypeHead<'a>> {
        let mut k = start;
        let mut is_const = false;
        while let Some(w) = self.word_at(k, end) {
            if is_type_qualifier(w) {
                if w == "const" {
                    is_const = true;
                }
                k += 1;
            } else {
                break;
            }
        }
        // Handle `struct Foo` elaborated type after qualifiers (`const struct Foo x;`).
        if self.is_word(k, end, "struct") {
            k += 1;
        }
        let type_name = self.word_at(k, end)?;
        if is_control_keyword(type_name) || is_numeric_literal_word(type_name) {
            return None;
        }
        k += 1;
        // Skip optional template arguments `< ... >` (e.g., `Texture2D<float4>`, `matrix<float,4,4>`).
        if self.is_punct(k, end, "<") {
            let close = self.match_angle(k, end)?;
            k = close + 1;
        }
        // Handle trailing `const` qualifier (`float const x = 1;`).
        while self.is_word(k, end, "const") {
            is_const = true;
            k += 1;
        }
        Some(TypeHead {
            type_name,
            is_const,
            after_type: k,
        })
    }

    fn is_declarator_follow(&self, k: usize, end: usize) -> bool {
        self.is_punct(k, end, "[")
            || self.is_punct(k, end, "=")
            || self.is_punct(k, end, ",")
            || self.is_punct(k, end, ";")
            || self.is_punct(k, end, ":")
    }

    /// Parses one or more comma-separated declarators ending at `;`.
    fn parse_declarators<F>(
        &mut self,
        start: usize,
        end: usize,
        type_name: &'a str,
        is_const: bool,
        mut on_decl: F,
    ) -> usize
    where
        F: FnMut(&mut Self, &'a str, VarInfo<'a>, Option<i64>),
    {
        let mut k = start;
        while k < end {
            let Some(var_name) = self.word_at(k, end) else {
                break;
            };
            k += 1;
            let (mut dims, had_unsized_outer, after_dims) = self.parse_array_dims(k, end);
            k = after_dims;

            // Skip optional `: SEMANTIC` or `: register(...)` or `: packoffset(...)`
            while self.is_punct(k, end, ":") {
                k += 1;
                if self.word_at(k, end).is_some() {
                    k += 1;
                    if self.is_punct(k, end, "(")
                        && let Some(c) = matching(self.source, self.toks, k).filter(|&c| c < end)
                    {
                        k = c + 1;
                    }
                }
            }

            let mut const_val = None;
            let mut inferred_ok = false;
            if self.is_punct(k, end, "=") {
                k += 1;
                let init_start = k;
                let init_end = self.find_declarator_end(init_start, end);
                if had_unsized_outer
                    && self.is_punct(init_start, init_end, "{")
                    && let Some(b_close) =
                        matching(self.source, self.toks, init_start).filter(|&c| c < init_end)
                    && let Some(inferred) =
                        self.infer_array_len(init_start, b_close, type_name, &dims)
                {
                    dims.insert(0, inferred);
                    inferred_ok = true;
                }
                self.scan_expr(init_start, init_end);
                if is_const && dims.is_empty() && !had_unsized_outer && is_integer_scalar(type_name)
                {
                    const_val = self.eval_const_expr(init_start, init_end);
                }
                k = init_end;
            }

            // If an unsized outer bracket could not be inferred, clear dims so we never report an
            // inner dimension as the outer `.Length` (still insert to shadow outer bindings).
            if had_unsized_outer && !inferred_ok {
                dims.clear();
            }
            on_decl(self, var_name, VarInfo { dims, type_name }, const_val);

            if self.is_punct(k, end, ",") {
                k += 1;
                continue;
            }
            if self.is_punct(k, end, ";") {
                return k + 1;
            }
            break;
        }
        let semi = self.find_statement_end(k, end);
        (semi + 1).min(end)
    }

    /// Parses zero or more `[dim]` suffixes after a declarator name.
    /// Returns `(dims, had_unsized_outer, next_index)`. When `had_unsized_outer` is true, `dims`
    /// holds the explicit inner dimensions (if any) and the caller prepends the inferred outer
    /// length from the initializer.
    fn parse_array_dims(&mut self, start: usize, end: usize) -> (Vec<usize>, bool, usize) {
        let mut k = start;
        let mut dims = Vec::new();
        let mut had_unsized_outer = false;
        let mut valid = true;
        let mut first = true;
        while self.is_punct(k, end, "[") {
            let Some(close) = matching(self.source, self.toks, k).filter(|&c| c < end) else {
                valid = false;
                break;
            };
            if close == k + 1 {
                if first {
                    had_unsized_outer = true;
                } else {
                    valid = false;
                }
            } else {
                self.scan_expr(k + 1, close);
                if let Some(val) = self
                    .eval_const_expr(k + 1, close)
                    .and_then(|v| usize::try_from(v).ok())
                    .filter(|&n| n > 0)
                {
                    dims.push(val);
                } else {
                    valid = false;
                }
            }
            first = false;
            k = close + 1;
        }
        if !valid {
            return (Vec::new(), false, k);
        }
        (dims, had_unsized_outer, k)
    }

    /// Infers the outer dimension of `T a[][d1]... = { ... };` from its brace initializer.
    fn infer_array_len(
        &self,
        brace_open: usize,
        brace_close: usize,
        type_name: &str,
        inner_dims: &[usize],
    ) -> Option<usize> {
        let mut items: Vec<(usize, usize)> = Vec::new();
        let mut cur = brace_open + 1;
        let mut item_start = cur;
        let mut depth = 0usize;
        while cur < brace_close {
            if self.toks[cur].kind == Kind::Punct {
                match self.tok_text(cur) {
                    "(" | "[" | "{" => depth += 1,
                    ")" | "]" | "}" => depth = depth.saturating_sub(1),
                    "," if depth == 0 => {
                        if item_start < cur {
                            items.push((item_start, cur));
                        }
                        item_start = cur + 1;
                    }
                    _ => {}
                }
            }
            cur += 1;
        }
        if item_start < brace_close {
            items.push((item_start, brace_close));
        }
        if items.is_empty() {
            return None;
        }

        let inner_product: usize = inner_dims
            .iter()
            .try_fold(1usize, |acc, &d| acc.checked_mul(d))?;
        let width = builtin_component_count(type_name);
        let is_composite = width > 1
            || matches!(type_name, "vector" | "matrix")
            || self.structs.contains_key(type_name);

        if inner_dims.is_empty() {
            // 1D array: check whether HLSL flattened scalar literals into vector/matrix elements
            // (e.g. `float2 k[] = { 1, 2, 3, 4 };` -> 2 elements).
            if width > 1
                && items
                    .iter()
                    .all(|&(s, e)| self.is_plain_scalar_literal(s, e))
            {
                return (items.len() % width == 0).then(|| items.len() / width);
            }
            if !is_composite
                || items
                    .iter()
                    .all(|&(s, e)| self.is_whole_element_init(s, e, type_name))
            {
                return Some(items.len());
            }
            // Conservatively refuse ambiguous flat initializers for composite types rather than
            // emitting a wrong out-of-bounds `.Length`.
            return None;
        }

        // Multidimensional array (`T m[][N] = { ... }`):
        if items.iter().all(|&(s, e)| self.is_punct(s, e, "{")) {
            return Some(items.len());
        }
        if items.iter().all(|&(s, e)| !self.is_punct(s, e, "{")) {
            let elem_count = if width > 1
                && items
                    .iter()
                    .all(|&(s, e)| self.is_plain_scalar_literal(s, e))
            {
                if items.len() % width != 0 {
                    return None;
                }
                items.len() / width
            } else if !is_composite
                || items
                    .iter()
                    .all(|&(s, e)| self.is_whole_element_init(s, e, type_name))
            {
                items.len()
            } else {
                return None;
            };
            if elem_count % inner_product == 0 && elem_count > 0 {
                return Some(elem_count / inner_product);
            }
        }
        None
    }

    /// Returns true when `toks[start..end]` is unambiguously a single whole element initializer
    /// for `type_name`: `{ ... }`, `type_name(...)`, or `(type_name)...`.
    fn is_whole_element_init(&self, start: usize, end: usize, type_name: &str) -> bool {
        if start >= end {
            return false;
        }
        if self.is_punct(start, end, "{") {
            return matching(self.source, self.toks, start) == Some(end - 1);
        }
        if self.is_word(start, end, type_name) && self.is_punct(start + 1, end, "(") {
            return matching(self.source, self.toks, start + 1) == Some(end - 1);
        }
        if self.is_punct(start, end, "(")
            && start + 3 < end
            && self.is_word(start + 1, end, type_name)
            && self.is_punct(start + 2, end, ")")
        {
            return true;
        }
        false
    }

    fn is_plain_scalar_literal(&self, start: usize, end: usize) -> bool {
        let mut k = start;
        while self.is_punct(k, end, "+") || self.is_punct(k, end, "-") {
            k += 1;
        }
        if k >= end {
            return false;
        }
        // Leading-dot float literal: `.5`, `.5f`, `.5e-3` -> `.`, `5e`, `-`, `3`
        if self.is_punct(k, end, ".") {
            if k + 2 == end {
                return self
                    .word_at(k + 1, end)
                    .is_some_and(is_numeric_literal_word);
            }
            if k + 4 == end
                && self.word_at(k + 1, end).is_some_and(|w| {
                    is_numeric_literal_word(w) && (w.ends_with('e') || w.ends_with('E'))
                })
                && (self.is_punct(k + 2, end, "+") || self.is_punct(k + 2, end, "-"))
                && self
                    .word_at(k + 3, end)
                    .is_some_and(is_numeric_literal_word)
            {
                return true;
            }
            return false;
        }
        let Some(first) = self.word_at(k, end) else {
            return false;
        };
        if !is_numeric_literal_word(first) {
            return false;
        }
        if k + 1 == end {
            return true;
        }
        if self.is_punct(k + 1, end, ".") {
            if k + 2 == end {
                return true;
            }
            if k + 3 == end
                && self
                    .word_at(k + 2, end)
                    .is_some_and(is_numeric_literal_word)
            {
                return true;
            }
            // Scientific notation with sign after exponent: `1.0e-3` -> `1`, `.`, `0e`, `-`, `3`
            if k + 5 == end
                && self
                    .word_at(k + 2, end)
                    .is_some_and(|w| w.ends_with('e') || w.ends_with('E'))
                && (self.is_punct(k + 3, end, "+") || self.is_punct(k + 3, end, "-"))
                && self
                    .word_at(k + 4, end)
                    .is_some_and(is_numeric_literal_word)
            {
                return true;
            }
        }
        // `1e-3` -> `1e`, `-`, `3`
        if k + 3 == end
            && (first.ends_with('e') || first.ends_with('E'))
            && (self.is_punct(k + 1, end, "+") || self.is_punct(k + 1, end, "-"))
            && self
                .word_at(k + 2, end)
                .is_some_and(is_numeric_literal_word)
        {
            return true;
        }
        false
    }

    fn scan_expr(&mut self, start: usize, end: usize) {
        let mut k = start;
        while k + 1 < end {
            if self.is_punct(k, end, ".")
                && self.is_word(k + 1, end, "Length")
                && !self.is_punct(k + 2, end, "(")
                && let Some((chain_start, len)) = self.resolve_dot_length(start, k)
            {
                let start_byte = self.toks[chain_start].start;
                let needs_space = start_byte > 0
                    && matches!(
                        self.source.as_bytes()[start_byte - 1],
                        b'a'..=b'z' | b'A'..=b'Z' | b'0'..=b'9' | b'_'
                    );
                let replacement = if needs_space {
                    format!(" {len}")
                } else {
                    len.to_string()
                };
                self.edits
                    .push((start_byte, self.toks[k + 1].end, replacement));
                k += 2;
                continue;
            }
            k += 1;
        }
    }

    /// Resolves `<postfix_expr>.Length` where `dot` is the index of `.` and `dot + 1` is `Length`.
    /// Returns `(chain_start_token_idx, compile_time_length)` if the receiver is a fixed-size array.
    fn resolve_dot_length(&self, floor: usize, dot: usize) -> Option<(usize, usize)> {
        if dot <= floor {
            return None;
        }
        let (chain_start, steps, root_idx) = self.parse_postfix_chain_backwards(floor, dot - 1)?;
        let root_name = self.word_at(root_idx, dot)?;
        let mut current = self.lookup_var(root_name)?.clone();
        let mut dim_idx = 0usize;

        for step in steps {
            match step {
                PostfixStep::Index => {
                    if dim_idx < current.dims.len() {
                        dim_idx += 1;
                    } else {
                        return None;
                    }
                }
                PostfixStep::Member(member) => {
                    if dim_idx < current.dims.len() {
                        return None;
                    }
                    let struct_members = self.structs.get(current.type_name)?;
                    current = struct_members.get(member)?.clone();
                    dim_idx = 0;
                }
            }
        }

        if dim_idx < current.dims.len() {
            Some((chain_start, current.dims[dim_idx]))
        } else {
            None
        }
    }

    /// Walks backwards from `last` to recover a postfix receiver chain (`ident`, `[...]`, `.field`,
    /// or simple parenthesized `(chain)`). Returns `(outermost_start_idx, forward_steps, root_word_idx)`.
    fn parse_postfix_chain_backwards(
        &self,
        floor: usize,
        mut cur: usize,
    ) -> Option<(usize, Vec<PostfixStep<'a>>, usize)> {
        let mut rev_steps: Vec<PostfixStep<'a>> = Vec::new();
        // Track outermost paren wrapper if the whole expression is `(arr).Length`.
        let mut outer_start = None;
        loop {
            if cur < floor {
                return None;
            }
            if self.toks[cur].kind == Kind::Punct && self.tok_text(cur) == ")" {
                // Only unwrap simple parenthesized postfix expressions (not function calls `f().Length`).
                let open = self.matching_backwards(floor, cur)?;
                if open > floor
                    && self.toks[open - 1].kind == Kind::Word
                    && !is_control_keyword(self.tok_text(open - 1))
                {
                    // Function call like `GetArr().Length` — cannot resolve statically.
                    return None;
                }
                if outer_start.is_none() {
                    outer_start = Some(open);
                }
                if cur == open + 1 {
                    return None;
                }
                // Continue parsing inside the parentheses, keeping `open + 1` as floor.
                let (inner_start, mut inner_steps, root) =
                    self.parse_postfix_chain_backwards(open + 1, cur - 1)?;
                if inner_start != open + 1 {
                    return None;
                }
                rev_steps.reverse();
                inner_steps.extend(rev_steps);
                return Some((outer_start.unwrap_or(open), inner_steps, root));
            }
            if self.toks[cur].kind == Kind::Punct && self.tok_text(cur) == "]" {
                let open = self.matching_backwards(floor, cur)?;
                rev_steps.push(PostfixStep::Index);
                if open == floor {
                    return None;
                }
                cur = open - 1;
                continue;
            }
            if self.toks[cur].kind == Kind::Word {
                let word = self.tok_text(cur);
                if is_numeric_literal_word(word) || is_control_keyword(word) {
                    return None;
                }
                if cur > floor
                    && self.toks[cur - 1].kind == Kind::Punct
                    && self.tok_text(cur - 1) == "."
                {
                    rev_steps.push(PostfixStep::Member(word));
                    if cur < floor + 2 {
                        return None;
                    }
                    cur -= 2;
                    continue;
                }
                // Reject qualified names we didn't flatten (`ns::arr`).
                if cur > floor
                    && self.toks[cur - 1].kind == Kind::Punct
                    && self.tok_text(cur - 1) == "::"
                {
                    return None;
                }
                rev_steps.reverse();
                return Some((outer_start.unwrap_or(cur), rev_steps, cur));
            }
            return None;
        }
    }

    fn matching_backwards(&self, floor: usize, close: usize) -> Option<usize> {
        let close_ch = self.tok_text(close);
        let open_ch = match close_ch {
            "]" => "[",
            ")" => "(",
            "}" => "{",
            _ => return None,
        };
        let mut depth = 0usize;
        let mut k = close;
        loop {
            if self.toks[k].kind == Kind::Punct {
                let s = self.tok_text(k);
                if s == close_ch {
                    depth += 1;
                } else if s == open_ch {
                    depth -= 1;
                    if depth == 0 {
                        return Some(k);
                    }
                }
            }
            if k == floor {
                return None;
            }
            k -= 1;
        }
    }

    fn match_angle(&self, open: usize, end: usize) -> Option<usize> {
        let mut depth = 0usize;
        for k in open..end {
            match self.toks[k].kind {
                Kind::Word => {}
                Kind::Text => return None,
                Kind::Punct => match self.tok_text(k) {
                    "<" => depth += 1,
                    ">" => {
                        depth -= 1;
                        if depth == 0 {
                            return Some(k);
                        }
                    }
                    "," | "+" | "-" | "*" | "/" | "(" | ")" | "::" => {}
                    _ => return None,
                },
            }
        }
        None
    }

    fn find_at_depth_zero(&self, start: usize, end: usize, target: &str) -> Option<usize> {
        let mut depth = 0usize;
        for k in start..end {
            if self.toks[k].kind == Kind::Punct {
                let s = self.tok_text(k);
                if depth == 0 && s == target {
                    return Some(k);
                }
                match s {
                    "(" | "[" | "{" => depth += 1,
                    ")" | "]" | "}" => depth = depth.saturating_sub(1),
                    _ => {}
                }
            }
        }
        None
    }

    fn find_declarator_end(&self, start: usize, end: usize) -> usize {
        let mut depth = 0usize;
        for k in start..end {
            if self.toks[k].kind == Kind::Punct {
                let s = self.tok_text(k);
                if depth == 0 && (s == "," || s == ";") {
                    return k;
                }
                match s {
                    "(" | "[" | "{" => depth += 1,
                    ")" | "]" | "}" => {
                        if depth == 0 {
                            return k;
                        }
                        depth -= 1;
                    }
                    _ => {}
                }
            }
        }
        end
    }

    fn find_statement_end(&self, start: usize, end: usize) -> usize {
        let mut depth = 0usize;
        for k in start..end {
            if self.toks[k].kind == Kind::Punct {
                let s = self.tok_text(k);
                if depth == 0 && s == ";" {
                    return k;
                }
                match s {
                    "(" | "[" | "{" => depth += 1,
                    ")" | "]" | "}" => {
                        if depth == 0 {
                            return k;
                        }
                        depth -= 1;
                    }
                    _ => {}
                }
            }
        }
        end
    }

    /// Evaluates an integer constant expression in `toks[start..end]`.
    fn eval_const_expr(&self, start: usize, end: usize) -> Option<i64> {
        let mut pos = start;
        let val = self.eval_ternary(&mut pos, end)?;
        (pos == end).then_some(val)
    }

    fn peek_two_punct(&self, pos: usize, end: usize, a: &str, b: &str) -> bool {
        pos + 1 < end
            && self.toks[pos].kind == Kind::Punct
            && self.toks[pos + 1].kind == Kind::Punct
            && self.toks[pos].end == self.toks[pos + 1].start
            && self.tok_text(pos) == a
            && self.tok_text(pos + 1) == b
    }

    fn eval_ternary(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let cond = self.eval_log_or(pos, end)?;
        if self.is_punct(*pos, end, "?") {
            *pos += 1;
            let then_v = self.eval_ternary(pos, end)?;
            if !self.is_punct(*pos, end, ":") {
                return None;
            }
            *pos += 1;
            let else_v = self.eval_ternary(pos, end)?;
            return Some(if cond != 0 { then_v } else { else_v });
        }
        Some(cond)
    }

    fn eval_log_or(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let mut lhs = self.eval_log_and(pos, end)?;
        while self.peek_two_punct(*pos, end, "|", "|") {
            *pos += 2;
            let rhs = self.eval_log_and(pos, end)?;
            lhs = i64::from(lhs != 0 || rhs != 0);
        }
        Some(lhs)
    }

    fn eval_log_and(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let mut lhs = self.eval_bit_or(pos, end)?;
        while self.peek_two_punct(*pos, end, "&", "&") {
            *pos += 2;
            let rhs = self.eval_bit_or(pos, end)?;
            lhs = i64::from(lhs != 0 && rhs != 0);
        }
        Some(lhs)
    }

    fn eval_bit_or(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let mut lhs = self.eval_bit_xor(pos, end)?;
        while self.is_punct(*pos, end, "|") && !self.peek_two_punct(*pos, end, "|", "|") {
            *pos += 1;
            let rhs = self.eval_bit_xor(pos, end)?;
            lhs |= rhs;
        }
        Some(lhs)
    }

    fn eval_bit_xor(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let mut lhs = self.eval_bit_and(pos, end)?;
        while self.is_punct(*pos, end, "^") {
            *pos += 1;
            let rhs = self.eval_bit_and(pos, end)?;
            lhs ^= rhs;
        }
        Some(lhs)
    }

    fn eval_bit_and(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let mut lhs = self.eval_equality(pos, end)?;
        while self.is_punct(*pos, end, "&") && !self.peek_two_punct(*pos, end, "&", "&") {
            *pos += 1;
            let rhs = self.eval_equality(pos, end)?;
            lhs &= rhs;
        }
        Some(lhs)
    }

    fn eval_equality(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let mut lhs = self.eval_relational(pos, end)?;
        loop {
            if self.peek_two_punct(*pos, end, "=", "=") {
                *pos += 2;
                let rhs = self.eval_relational(pos, end)?;
                lhs = i64::from(lhs == rhs);
            } else if self.peek_two_punct(*pos, end, "!", "=") {
                *pos += 2;
                let rhs = self.eval_relational(pos, end)?;
                lhs = i64::from(lhs != rhs);
            } else {
                break;
            }
        }
        Some(lhs)
    }

    fn eval_relational(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let mut lhs = self.eval_shift(pos, end)?;
        loop {
            if self.peek_two_punct(*pos, end, "<", "=") {
                *pos += 2;
                let rhs = self.eval_shift(pos, end)?;
                lhs = i64::from(lhs <= rhs);
            } else if self.peek_two_punct(*pos, end, ">", "=") {
                *pos += 2;
                let rhs = self.eval_shift(pos, end)?;
                lhs = i64::from(lhs >= rhs);
            } else if self.is_punct(*pos, end, "<") && !self.peek_two_punct(*pos, end, "<", "<") {
                *pos += 1;
                let rhs = self.eval_shift(pos, end)?;
                lhs = i64::from(lhs < rhs);
            } else if self.is_punct(*pos, end, ">") && !self.peek_two_punct(*pos, end, ">", ">") {
                *pos += 1;
                let rhs = self.eval_shift(pos, end)?;
                lhs = i64::from(lhs > rhs);
            } else {
                break;
            }
        }
        Some(lhs)
    }

    fn eval_shift(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let mut lhs = self.eval_add(pos, end)?;
        loop {
            if self.peek_two_punct(*pos, end, "<", "<") {
                *pos += 2;
                let rhs = self.eval_add(pos, end)?;
                let shift = u32::try_from(rhs).ok().filter(|&s| s < 64)?;
                lhs = lhs.checked_shl(shift)?;
            } else if self.peek_two_punct(*pos, end, ">", ">") {
                *pos += 2;
                let rhs = self.eval_add(pos, end)?;
                let shift = u32::try_from(rhs).ok().filter(|&s| s < 64)?;
                lhs = lhs.checked_shr(shift)?;
            } else {
                break;
            }
        }
        Some(lhs)
    }

    fn eval_add(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let mut lhs = self.eval_mul(pos, end)?;
        loop {
            if self.is_punct(*pos, end, "+") {
                *pos += 1;
                let rhs = self.eval_mul(pos, end)?;
                lhs = lhs.checked_add(rhs)?;
            } else if self.is_punct(*pos, end, "-") {
                *pos += 1;
                let rhs = self.eval_mul(pos, end)?;
                lhs = lhs.checked_sub(rhs)?;
            } else {
                break;
            }
        }
        Some(lhs)
    }

    fn eval_mul(&self, pos: &mut usize, end: usize) -> Option<i64> {
        let mut lhs = self.eval_unary(pos, end)?;
        loop {
            if self.is_punct(*pos, end, "*") {
                *pos += 1;
                let rhs = self.eval_unary(pos, end)?;
                lhs = lhs.checked_mul(rhs)?;
            } else if self.is_punct(*pos, end, "/") {
                *pos += 1;
                let rhs = self.eval_unary(pos, end)?;
                if rhs == 0 {
                    return None;
                }
                lhs = lhs.checked_div(rhs)?;
            } else if self.is_punct(*pos, end, "%") {
                *pos += 1;
                let rhs = self.eval_unary(pos, end)?;
                if rhs == 0 {
                    return None;
                }
                lhs = lhs.checked_rem(rhs)?;
            } else {
                break;
            }
        }
        Some(lhs)
    }

    fn eval_unary(&self, pos: &mut usize, end: usize) -> Option<i64> {
        if self.is_punct(*pos, end, "+") {
            *pos += 1;
            return self.eval_unary(pos, end);
        }
        if self.is_punct(*pos, end, "-") {
            *pos += 1;
            return self.eval_unary(pos, end)?.checked_neg();
        }
        if self.is_punct(*pos, end, "~") {
            *pos += 1;
            return Some(!self.eval_unary(pos, end)?);
        }
        if self.is_punct(*pos, end, "!") {
            *pos += 1;
            return Some(i64::from(self.eval_unary(pos, end)? == 0));
        }
        // C-style integer cast `(int)x` / `(uint)x`
        if self.is_punct(*pos, end, "(")
            && *pos + 2 < end
            && self.word_at(*pos + 1, end).is_some_and(is_integer_scalar)
            && self.is_punct(*pos + 2, end, ")")
        {
            *pos += 3;
            return self.eval_unary(pos, end);
        }
        self.eval_primary(pos, end)
    }

    fn eval_primary(&self, pos: &mut usize, end: usize) -> Option<i64> {
        if *pos >= end {
            return None;
        }
        if self.is_punct(*pos, end, "(") {
            let close = matching(self.source, self.toks, *pos).filter(|&c| c < end)?;
            *pos += 1;
            let val = self.eval_ternary(pos, close)?;
            if *pos != close {
                return None;
            }
            *pos = close + 1;
            return Some(val);
        }
        let w = self.word_at(*pos, end)?;
        if w == "true" {
            *pos += 1;
            return Some(1);
        }
        if w == "false" {
            *pos += 1;
            return Some(0);
        }
        if let Some(n) = parse_int_literal(w) {
            *pos += 1;
            return Some(n);
        }

        // Check for `<postfix_expr>.Length` inside a constant expression (e.g. `float b[a.Length];`).
        let expr_start = *pos;
        let mut scan = *pos + 1;
        loop {
            if self.is_punct(scan, end, "[")
                && let Some(close) = matching(self.source, self.toks, scan).filter(|&c| c < end)
            {
                scan = close + 1;
                continue;
            }
            if self.is_punct(scan, end, ".") && self.word_at(scan + 1, end).is_some() {
                if self.is_word(scan + 1, end, "Length") && !self.is_punct(scan + 2, end, "(") {
                    if let Some((chain_start, len)) = self.resolve_dot_length(expr_start, scan)
                        && chain_start == expr_start
                    {
                        *pos = scan + 2;
                        return i64::try_from(len).ok();
                    }
                    return None;
                }
                scan += 2;
                continue;
            }
            break;
        }

        let val = self.lookup_const(w)?;
        *pos += 1;
        Some(val)
    }
}

struct TypeHead<'a> {
    type_name: &'a str,
    is_const: bool,
    after_type: usize,
}

#[derive(Clone, Copy)]
enum PostfixStep<'a> {
    Index,
    Member(&'a str),
}

fn parse_int_literal(word: &str) -> Option<i64> {
    if !word.as_bytes().first().is_some_and(u8::is_ascii_digit) {
        return None;
    }
    let trimmed = word.trim_end_matches(['u', 'U', 'l', 'L']);
    if trimmed.is_empty() {
        return None;
    }
    if let Some(hex) = trimmed
        .strip_prefix("0x")
        .or_else(|| trimmed.strip_prefix("0X"))
    {
        return i64::from_str_radix(hex, 16).ok();
    }
    if let Some(bin) = trimmed
        .strip_prefix("0b")
        .or_else(|| trimmed.strip_prefix("0B"))
    {
        return i64::from_str_radix(bin, 2).ok();
    }
    if trimmed.len() > 1 && trimmed.starts_with('0') {
        return i64::from_str_radix(&trimmed[1..], 8).ok();
    }
    trimmed.parse::<i64>().ok()
}

fn is_numeric_literal_word(word: &str) -> bool {
    word.as_bytes().first().is_some_and(u8::is_ascii_digit)
}

fn is_integer_scalar(word: &str) -> bool {
    matches!(
        word,
        "int"
            | "uint"
            | "dword"
            | "min16int"
            | "min16uint"
            | "min12int"
            | "int16_t"
            | "uint16_t"
            | "int32_t"
            | "uint32_t"
            | "int64_t"
            | "uint64_t"
    )
}

/// Scalar component count of built-in HLSL vector/matrix types (1 for scalar or user types).
fn builtin_component_count(type_name: &str) -> usize {
    const PREFIXES: &[&str] = &[
        "float",
        "half",
        "fixed",
        "real",
        "double",
        "int",
        "uint",
        "bool",
        "min16float",
        "min10float",
        "min16int",
        "min16uint",
        "min12int",
    ];
    for prefix in PREFIXES {
        let Some(suffix) = type_name.strip_prefix(prefix) else {
            continue;
        };
        let bytes = suffix.as_bytes();
        if bytes.len() == 1 && (b'1'..=b'4').contains(&bytes[0]) {
            return (bytes[0] - b'0') as usize;
        }
        if bytes.len() == 3
            && (b'1'..=b'4').contains(&bytes[0])
            && bytes[1] == b'x'
            && (b'1'..=b'4').contains(&bytes[2])
        {
            return ((bytes[0] - b'0') as usize) * ((bytes[2] - b'0') as usize);
        }
    }
    1
}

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
            | "unsigned"
            | "signed"
            | "inline"
            | "export"
    )
}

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
            | "enum"
            | "namespace"
            | "using"
            | "technique"
            | "pass"
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn compile_hlsl(source: &str, entry: &str) -> Result<(), String> {
        let compiler = shaderc::Compiler::new().unwrap();
        let mut o = shaderc::CompileOptions::new().unwrap();
        o.set_source_language(shaderc::SourceLanguage::HLSL);
        compiler
            .compile_into_spirv(source, shaderc::ShaderKind::Fragment, "t", entry, Some(&o))
            .map(|_| ())
            .map_err(|e| e.to_string())
    }

    #[test]
    fn lowers_explicit_inferred_const_multidim_and_preserves_struct_field_length() {
        let source = r#"
static const int MY_N = 4;
static const float2 kOffsets[8] = {
    float2(1, 0), float2(2, 0), float2(3, 0), float2(4, 0),
    float2(5, 0), float2(6, 0), float2(7, 0), float2(8, 0)
};
static const float kInferred[] = { 1.0, 2.0, 3.0 };
static const float kConstExpr[MY_N * 2 - 2] = { 1, 2, 3, 4, 5, 6 };
static const float k2D[2][3] = { { 1, 2, 3 }, { 4, 5, 6 } };
cbuffer Props {
    float4 _Palette[5];
};
struct Foo {
    float Length;
    float weights[7];
};

float4 frag() : SV_Target {
    // Comment with kOffsets.Length must stay untouched.
    float localArr[5] = { 1, 2, 3, 4, 5 };
    Foo f;
    f.Length = 0.5;
    Foo items[3];
    items[0].Length = 0.25;
    float s = 0;
    for (int i = 0; i < kOffsets.Length; i++) {
        s += kOffsets[i].x;
    }
    s += kInferred.Length;
    s += kConstExpr.Length;
    s += localArr.Length;
    s += k2D.Length + k2D[0].Length;
    s += _Palette.Length;
    s += f.Length + f.weights.Length;
    s += items.Length + items[0].Length + items[0].weights.Length;
    return float4(s, 0, 0, 1);
}
"#;
        // Raw source fails in glslang because of `.Length` on arrays.
        assert!(
            compile_hlsl(source, "frag").is_err(),
            "glslang unexpectedly accepted raw array.Length"
        );

        let lowered = array_length(source);
        assert!(
            lowered.contains("// Comment with kOffsets.Length must stay untouched."),
            "{lowered}"
        );
        assert!(lowered.contains("for (int i = 0; i < 8; i++)"), "{lowered}");
        assert!(lowered.contains("s += 3;"), "{lowered}");
        assert!(lowered.contains("s += 6;"), "{lowered}");
        assert!(lowered.contains("s += 5;"), "{lowered}");
        assert!(lowered.contains("s += 2 + 3;"), "{lowered}");
        assert!(lowered.contains("s += 5;"), "{lowered}");
        // Control: struct field `Length` on non-array `f` and array element `items[0]` untouched!
        assert!(lowered.contains("f.Length = 0.5;"), "{lowered}");
        assert!(lowered.contains("items[0].Length = 0.25;"), "{lowered}");
        assert!(lowered.contains("s += f.Length + 7;"), "{lowered}");
        assert!(
            lowered.contains("s += 3 + items[0].Length + 7;"),
            "{lowered}"
        );

        if let Err(e) = compile_hlsl(&lowered, "frag") {
            panic!("lowered HLSL failed to compile: {e}\n{lowered}");
        }
    }

    #[test]
    fn shadowing_and_function_parameters_and_nested_length() {
        let source = r#"
static const float a[8] = { 1, 2, 3, 4, 5, 6, 7, 8 };
static const float m[2][3] = { {1, 2, 3}, {4, 5, 6} };
struct Foo { float Length; };

float helper(float p[4], Foo a) {
    float x = p.Length + a.Length;
    {
        float p[2] = { 1, 2 };
        x += p.Length;
    }
    return x + p.Length;
}

float4 frag() : SV_Target {
    Foo f;
    f.Length = 1.0;
    float r = a.Length + m[a.Length - 7].Length;
    float p[4] = { 1, 2, 3, 4 };
    return float4(r + helper(p, f), 0, 0, 1);
}
"#;
        let lowered = array_length(source);
        // `a` inside `helper` is `Foo`, NOT the global `float a[8]`.
        assert!(
            lowered.contains("float x = 4 + a.Length;"),
            "shadowed parameter must not be rewritten:\n{lowered}"
        );
        // Inner block `p[2]` shadows parameter `p[4]`, then restores `p[4]` after `}`.
        assert!(lowered.contains("x += 2;"), "{lowered}");
        assert!(lowered.contains("return x + 4;"), "{lowered}");
        // Nested `.Length` inside subscript (`m[a.Length - 7].Length`) lowers cleanly to `3`.
        assert!(lowered.contains("float r = 8 + 3;"), "{lowered}");
        if let Err(e) = compile_hlsl(&lowered, "frag") {
            panic!("lowered HLSL failed to compile: {e}\n{lowered}");
        }
    }

    #[test]
    fn preserves_strings_and_non_array_length_unchanged() {
        let plain = r#"
struct S { float Length; float Length(); };
float4 frag() : SV_Target {
    S s;
    s.Length = 1.0;
    // foo.Length
    /* bar.Length */
    return float4(s.Length, 0, 0, 1);
}
"#;
        assert_eq!(array_length(plain), plain);
    }

    #[test]
    fn inferred_vector_and_multidim_and_trailing_comma_and_length_in_dim() {
        let source = r#"
static const float2 kVecs[] = {
    float2(1, 0),
    float2(0, 1),
};
static const float2 kFlatVecs[] = { 1, 0, 0, 1, 1, 1 };
static const float k2DInferred[][3] = { {1, 2, 3}, {4, 5, 6} };
static const int kDerived = kVecs.Length * 2;
float4 frag() : SV_Target {
    float b[kVecs.Length + 1];
    b[0] = 1.0;
    return float4(kVecs.Length + kFlatVecs.Length + k2DInferred.Length + k2DInferred[0].Length + kDerived + b.Length, b[0], 0, 1);
}
"#;
        let lowered = array_length(source);
        assert!(
            lowered.contains("static const int kDerived = 2 * 2;"),
            "{lowered}"
        );
        assert!(lowered.contains("float b[2 + 1];"), "{lowered}");
        assert!(
            lowered.contains("return float4(2 + 3 + 2 + 3 + kDerived + 3, b[0], 0, 1);"),
            "{lowered}"
        );
    }

    #[test]
    fn switch_case_shadowing_struct_consts_unsized_param_and_return_paren() {
        let source = r#"
static const float a[8] = { 1, 2, 3, 4, 5, 6, 7, 8 };
struct Foo { float Length; };
struct Holder {
    static const int N = 4;
    float vals[N];
    int Count() {
        return(vals).Length + this.vals.Length;
    }
};

float unsized_param(float m[][3]) {
    // Unsized outer bracket must not misreport inner dim 3 as m.Length.
    return m[0][0];
}

float4 frag(int mode : TEXCOORD0) : SV_Target {
    Holder h = (Holder)0;
    float s = h.Count();
    switch (mode) {
    case 0:
        Foo a;
        a.Length = 0.75;
        s += a.Length;
        break;
    default:
        s += a.Length;
        break;
    }
    return float4(s, 0, 0, 1);
}
"#;
        let lowered = array_length(source);
        // `return(vals).Length` inserts a space so it never token-pastes into `return4`.
        assert!(lowered.contains("return 4 + 4;"), "{lowered}");
        // `case 0:` declaration shadows global `a[8]` with `Foo a`, leaving `a.Length` untouched.
        assert!(lowered.contains("s += a.Length;"), "{lowered}");
        // `default:` sees global `a[8]`? Wait: `case 0:` declared `Foo a` in the switch block's
        // scope (just like C/HLSL). Verify `a.Length` in `case 0:` is untouched.
        assert!(lowered.contains("a.Length = 0.75;"), "{lowered}");
        // Separate unsized parameter check: never rewrites `m.Length` to inner dimension `3`.
        let unsized_check = "int f(float m[][3]) { return m.Length; }";
        assert_eq!(array_length(unsized_check), unsized_check);
    }

    #[test]
    fn review_edge_cases_composite_inferred_anonymous_struct_angles_prototypes_and_const_shadowing()
    {
        // 1. Flat vector with `.5e-3` literal infers length 2; ambiguous non-literal flat
        //    vector or brace-elided struct array conservatively refuses rather than emitting 4.
        let flat_sci =
            "static const float2 k[] = { .5e-3, 0.0, 0.0, .5e-3 }; int f() { return k.Length; }";
        assert_eq!(
            array_length(flat_sci),
            "static const float2 k[] = { .5e-3, 0.0, 0.0, .5e-3 }; int f() { return 2; }"
        );
        let flat_ambig = "static const float2 k[] = { 1.0 / 2.0, 0.0, 0.0, 1.0 / 2.0 }; int f() { return k.Length; }";
        assert_eq!(array_length(flat_ambig), flat_ambig);

        let struct_elided = "struct Pair { float a; float b; }; static const Pair k[] = { 1.0, 2.0, 3.0, 4.0 }; int f() { return k.Length; }";
        assert_eq!(array_length(struct_elided), struct_elided);

        let struct_braced = "struct Pair { float a; float b; }; static const Pair k[] = { {1.0, 2.0}, {3.0, 4.0} }; int f() { return k.Length; }";
        assert!(array_length(struct_braced).contains("return 2;"));

        // 2. Anonymous struct and qualifier-prefixed struct inline declarators shadow globals
        //    and resolve member/array lengths.
        let anon = r#"
static const float a[8] = { 1, 2, 3, 4, 5, 6, 7, 8 };
static struct { float w[4]; } g_s;
static struct { float x; } g_arr[3];
float f() {
    struct { float Length; } a;
    a.Length = 1.0;
    return a.Length + g_s.w.Length + g_arr.Length;
}
"#;
        let anon_out = array_length(anon);
        assert!(anon_out.contains("a.Length = 1.0;"), "{anon_out}");
        assert!(anon_out.contains("return a.Length + 4 + 3;"), "{anon_out}");

        // 3. `< ... >` in boolean comparison is NOT misparsed as a template variable declaration.
        let cmp = r#"
static const float arr[5] = { 1, 2, 3, 4, 5 };
void f(int a, int c, int d) {
    a < arr.Length && c > d;
}
"#;
        assert!(array_length(cmp).contains("a < 5 && c > d;"));

        // 4. Function forward declarations scan their parameter lists for `.Length`.
        let proto = r#"
static const float kOffsets[8] = { 1, 2, 3, 4, 5, 6, 7, 8 };
void helper(float x[kOffsets.Length]);
float f() { return kOffsets.Length; }
"#;
        let proto_out = array_length(proto);
        assert!(
            proto_out.contains("void helper(float x[8]);"),
            "{proto_out}"
        );

        // 5. Inner non-const variable shadows outer `const int N = 4;`.
        let const_shadow = r#"
static const int N = 4;
int f() {
    int N = 2;
    float arr[N];
    return arr.Length;
}
"#;
        assert_eq!(array_length(const_shadow), const_shadow);
    }
}
