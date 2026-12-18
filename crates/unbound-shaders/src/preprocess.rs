//! A C preprocessor for shader programs, as Unity's shader compiler preprocesses them:
//! `#include` (through a resolver), object- and function-like macros (with `#`, `##` and
//! `__VA_ARGS__`), `#if` expressions where undefined names are 0, and `#pragma` lines collected
//! for the caller. glslang's own preprocessor rejects some of what Unity's includes rely on (an
//! undefined name inside an `#if` expression), so programs reach glslang already preprocessed.
//!
//! Macro expansion follows Prosser's algorithm: every token carries the set of macros it came
//! from, which keeps self-referencing macros from recursing. Unlike C, an argument is expanded
//! before it is pasted with `##` too (as Unity's preprocessor does, measured on 6000.0.71f1:
//! with `#define A Name` and `#define CAT(a) a##Suffix`, `CAT(A)` is `NameSuffix`; URP's
//! instanced `UNITY_MATRIX_I_M` relies on it).
use anyhow::{Result, anyhow, bail};
use std::{
    collections::{HashMap, HashSet, VecDeque},
    fmt,
    ops::Deref,
    path::{Path, PathBuf},
    sync::Arc,
};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Kind {
    Ident,
    Number,
    /// A string or character literal.
    Str,
    Punct,
    Space,
    Newline,
}

/// Token text backed by either a static slice (for common keywords, operators, and whitespace) or
/// a shared `Arc<str>`, avoiding heap allocations and atomic refcount traffic on common tokens.
#[derive(Debug, Clone)]
pub(crate) enum TokText {
    Static(&'static str),
    Owned(Arc<str>),
}

impl TokText {
    #[inline]
    pub(crate) fn as_str(&self) -> &str {
        match self {
            TokText::Static(s) => s,
            TokText::Owned(s) => s,
        }
    }

    #[inline]
    fn to_arc(&self) -> Arc<str> {
        match self {
            TokText::Static(s) => Arc::from(*s),
            TokText::Owned(s) => s.clone(),
        }
    }
}

impl Deref for TokText {
    type Target = str;

    #[inline]
    fn deref(&self) -> &str {
        self.as_str()
    }
}

impl fmt::Display for TokText {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

impl PartialEq for TokText {
    #[inline]
    fn eq(&self, other: &Self) -> bool {
        self.as_str() == other.as_str()
    }
}

impl Eq for TokText {}

#[inline]
fn intern_tok_text(kind: Kind, text: &str) -> TokText {
    match kind {
        Kind::Space => TokText::Static(" "),
        Kind::Newline => TokText::Static("\n"),
        Kind::Punct => match text {
            "(" => TokText::Static("("),
            ")" => TokText::Static(")"),
            "{" => TokText::Static("{"),
            "}" => TokText::Static("}"),
            "[" => TokText::Static("["),
            "]" => TokText::Static("]"),
            "," => TokText::Static(","),
            ";" => TokText::Static(";"),
            "." => TokText::Static("."),
            "=" => TokText::Static("="),
            "+" => TokText::Static("+"),
            "-" => TokText::Static("-"),
            "*" => TokText::Static("*"),
            "/" => TokText::Static("/"),
            "%" => TokText::Static("%"),
            "<" => TokText::Static("<"),
            ">" => TokText::Static(">"),
            ":" => TokText::Static(":"),
            "?" => TokText::Static("?"),
            "!" => TokText::Static("!"),
            "&" => TokText::Static("&"),
            "|" => TokText::Static("|"),
            "^" => TokText::Static("^"),
            "~" => TokText::Static("~"),
            "#" => TokText::Static("#"),
            "##" => TokText::Static("##"),
            "&&" => TokText::Static("&&"),
            "||" => TokText::Static("||"),
            "==" => TokText::Static("=="),
            "!=" => TokText::Static("!="),
            "<=" => TokText::Static("<="),
            ">=" => TokText::Static(">="),
            "<<" => TokText::Static("<<"),
            ">>" => TokText::Static(">>"),
            "++" => TokText::Static("++"),
            "--" => TokText::Static("--"),
            "->" => TokText::Static("->"),
            "+=" => TokText::Static("+="),
            "-=" => TokText::Static("-="),
            "*=" => TokText::Static("*="),
            "/=" => TokText::Static("/="),
            "%=" => TokText::Static("%="),
            "&=" => TokText::Static("&="),
            "|=" => TokText::Static("|="),
            "^=" => TokText::Static("^="),
            "::" => TokText::Static("::"),
            "..." => TokText::Static("..."),
            "<<=" => TokText::Static("<<="),
            ">>=" => TokText::Static(">>="),
            _ => TokText::Owned(Arc::from(text)),
        },
        Kind::Number => match text {
            "0" => TokText::Static("0"),
            "1" => TokText::Static("1"),
            "2" => TokText::Static("2"),
            "3" => TokText::Static("3"),
            "4" => TokText::Static("4"),
            "0.0" => TokText::Static("0.0"),
            "1.0" => TokText::Static("1.0"),
            _ => TokText::Owned(Arc::from(text)),
        },
        Kind::Ident => match text {
            "float" => TokText::Static("float"),
            "float2" => TokText::Static("float2"),
            "float3" => TokText::Static("float3"),
            "float4" => TokText::Static("float4"),
            "float3x3" => TokText::Static("float3x3"),
            "float4x4" => TokText::Static("float4x4"),
            "half" => TokText::Static("half"),
            "half2" => TokText::Static("half2"),
            "half3" => TokText::Static("half3"),
            "half4" => TokText::Static("half4"),
            "real" => TokText::Static("real"),
            "real2" => TokText::Static("real2"),
            "real3" => TokText::Static("real3"),
            "real4" => TokText::Static("real4"),
            "int" => TokText::Static("int"),
            "uint" => TokText::Static("uint"),
            "bool" => TokText::Static("bool"),
            "void" => TokText::Static("void"),
            "return" => TokText::Static("return"),
            "if" => TokText::Static("if"),
            "else" => TokText::Static("else"),
            "for" => TokText::Static("for"),
            "struct" => TokText::Static("struct"),
            "const" => TokText::Static("const"),
            "static" => TokText::Static("static"),
            "in" => TokText::Static("in"),
            "out" => TokText::Static("out"),
            "inout" => TokText::Static("inout"),
            "uniform" => TokText::Static("uniform"),
            "cbuffer" => TokText::Static("cbuffer"),
            "defined" => TokText::Static("defined"),
            "true" => TokText::Static("true"),
            "false" => TokText::Static("false"),
            "Texture2D" => TokText::Static("Texture2D"),
            "SamplerState" => TokText::Static("SamplerState"),
            _ => TokText::Owned(Arc::from(text)),
        },
        Kind::Str => TokText::Owned(Arc::from(text)),
    }
}

type HideSet = Option<Arc<[Arc<str>]>>;

#[derive(Debug, Clone)]
pub(crate) struct Tok {
    pub(crate) kind: Kind,
    pub(crate) text: TokText,
    /// The macros this token was expanded from (Prosser's hide set); `None` when empty.
    hide: HideSet,
}

impl Tok {
    #[inline]
    fn new(kind: Kind, text: &str) -> Tok {
        Tok {
            kind,
            text: intern_tok_text(kind, text),
            hide: None,
        }
    }

    #[inline]
    fn new_static(kind: Kind, text: &'static str) -> Tok {
        Tok {
            kind,
            text: TokText::Static(text),
            hide: None,
        }
    }

    #[inline]
    pub(crate) fn is(&self, text: &str) -> bool {
        self.kind == Kind::Punct && self.text.as_str() == text
    }

    #[inline]
    pub(crate) fn blank(&self) -> bool {
        matches!(self.kind, Kind::Space | Kind::Newline)
    }

    #[inline]
    fn hidden(&self, name: &str) -> bool {
        self.hide
            .as_deref()
            .is_some_and(|set| set.iter().any(|h| h.as_ref() == name))
    }
}

#[derive(Debug, Clone)]
struct Macro {
    /// `None` for an object-like macro.
    params: Option<Vec<String>>,
    variadic: bool,
    body: Vec<Tok>,
}

/// A `#pragma` line of the program (not of the files it includes).
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub struct Pragma {
    pub words: Vec<String>,
}

#[derive(Debug, Clone)]
enum IncludeTarget {
    Literal(Arc<str>),
    /// Pre-tokenized trimmed tokens into `ParsedInclude::tokens` for `#include MACRO`.
    Macro(u32, u32),
}

#[derive(Debug, Clone)]
enum PragmaDirective {
    Once,
    PackMatrix(Arc<str>),
    Other(Vec<String>),
}

#[derive(Debug, Clone)]
enum Directive {
    If {
        cond_start: u32,
        cond_end: u32,
        raw: Arc<str>,
    },
    Ifdef(Arc<str>),
    Ifndef(Arc<str>),
    Elif {
        cond_start: u32,
        cond_end: u32,
        raw: Arc<str>,
    },
    Else,
    Endif,
    Define(std::result::Result<(Arc<str>, Arc<Macro>), Arc<str>>),
    Undef(Arc<str>),
    Include {
        with_pragmas: bool,
        target: IncludeTarget,
    },
    Pragma(PragmaDirective),
    Error(Arc<str>),
    Other,
}

#[derive(Debug, Clone)]
enum ParsedLine {
    Empty,
    /// Byte/token range `[start..end)` into `ParsedInclude::tokens` (trailing newline not stored).
    Code(u32, u32),
    Directive(Directive),
}

/// A pre-split, pre-tokenized shader source or `#include` file, safe to share across variants
/// and stages.
#[derive(Debug)]
pub struct ParsedInclude {
    pub hash: String,
    lines: Vec<ParsedLine>,
    tokens: Vec<Tok>,
    /// 0-based indices into `lines` of directive lines only (for fast pragmas-only walks).
    directive_lines: Vec<usize>,
}

impl ParsedInclude {
    /// Parses a source file into pre-classified directives and pre-tokenized code lines.
    pub fn parse(source: &str, hash: String) -> Self {
        Self::parse_inner(source, hash, false)
    }

    /// Parses only `#` directives, skipping code-line tokenization (for pragma discovery on
    /// uncached top-level shader sources).
    pub(crate) fn parse_directives_only(source: &str) -> Self {
        Self::parse_inner(source, String::new(), true)
    }

    fn parse_inner(source: &str, hash: String, directives_only: bool) -> Self {
        let raw_lines = logical_lines(source);
        let mut lines = Vec::with_capacity(raw_lines.len());
        let mut tokens = Vec::new();
        let mut directive_lines = Vec::new();

        for (idx, line) in raw_lines.iter().enumerate() {
            let trimmed = line.trim_start();
            if let Some(directive) = trimmed.strip_prefix('#') {
                let directive = directive.trim_start();
                let (name, rest) = split_word(directive);
                let rest = rest.trim();
                let parsed = match name {
                    "if" => {
                        let start = tokens.len() as u32;
                        tokenize_into(rest, &mut tokens);
                        let end = tokens.len() as u32;
                        Directive::If {
                            cond_start: start,
                            cond_end: end,
                            raw: Arc::from(rest),
                        }
                    }
                    "ifdef" => Directive::Ifdef(Arc::from(split_word(rest).0)),
                    "ifndef" => Directive::Ifndef(Arc::from(split_word(rest).0)),
                    "elif" => {
                        let start = tokens.len() as u32;
                        tokenize_into(rest, &mut tokens);
                        let end = tokens.len() as u32;
                        Directive::Elif {
                            cond_start: start,
                            cond_end: end,
                            raw: Arc::from(rest),
                        }
                    }
                    "else" => Directive::Else,
                    "endif" => Directive::Endif,
                    "define" => Directive::Define(
                        parse_define_line(rest)
                            .map(|(n, m)| (n, Arc::new(m)))
                            .map_err(|e| Arc::from(e.to_string())),
                    ),
                    "undef" => Directive::Undef(Arc::from(split_word(rest).0)),
                    "include" | "include_with_pragmas" => {
                        let with_pragmas = name == "include_with_pragmas";
                        let target = if let Some(s) = rest.strip_prefix('"') {
                            IncludeTarget::Literal(Arc::from(
                                s.split('"').next().unwrap_or_default(),
                            ))
                        } else if let Some(s) = rest.strip_prefix('<') {
                            IncludeTarget::Literal(Arc::from(
                                s.split('>').next().unwrap_or_default(),
                            ))
                        } else {
                            let start = tokens.len() as u32;
                            let trimmed_toks = trim(tokenize(rest));
                            tokens.extend(trimmed_toks);
                            let end = tokens.len() as u32;
                            IncludeTarget::Macro(start, end)
                        };
                        Directive::Include {
                            with_pragmas,
                            target,
                        }
                    }
                    "pragma" => {
                        let words: Vec<String> =
                            rest.split_whitespace().map(str::to_string).collect();
                        let kind = match words.first().map(String::as_str) {
                            Some("once") => PragmaDirective::Once,
                            Some(w) if w.starts_with("pack_matrix") => {
                                PragmaDirective::PackMatrix(Arc::from(directive))
                            }
                            _ => PragmaDirective::Other(words),
                        };
                        Directive::Pragma(kind)
                    }
                    "error" => Directive::Error(Arc::from(rest)),
                    _ => Directive::Other,
                };
                directive_lines.push(idx);
                lines.push(ParsedLine::Directive(parsed));
            } else if directives_only || line.is_empty() {
                lines.push(ParsedLine::Empty);
            } else {
                let start = tokens.len() as u32;
                tokenize_into(line, &mut tokens);
                let end = tokens.len() as u32;
                lines.push(ParsedLine::Code(start, end));
            }
        }

        ParsedInclude {
            hash,
            lines,
            tokens,
            directive_lines,
        }
    }
}

/// Rejects absolute paths (POSIX leading `/` or Windows drive-letter prefixes such as `C:/...`).
pub(crate) fn is_absolute_include_path(name: &str) -> bool {
    if name.starts_with('/') || Path::new(name).is_absolute() {
        return true;
    }
    let bytes = name.as_bytes();
    bytes.len() >= 2 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':'
}

/// Lexically normalizes a path (collapsing `.` and resolving `..` against preceding normal
/// components) without touching the filesystem.
pub(crate) fn lexical_normalize(path: &Path) -> PathBuf {
    use std::path::Component;
    let mut out = PathBuf::new();
    let mut has_root = false;
    let mut normal_depth = 0usize;
    for comp in path.components() {
        match comp {
            Component::Prefix(p) => out.push(p.as_os_str()),
            Component::RootDir => {
                out.push(comp.as_os_str());
                has_root = true;
            }
            Component::CurDir => {}
            Component::Normal(seg) => {
                out.push(seg);
                normal_depth += 1;
            }
            Component::ParentDir => {
                if normal_depth > 0 {
                    out.pop();
                    normal_depth -= 1;
                } else if !has_root {
                    out.push(comp.as_os_str());
                }
            }
        }
    }
    out
}

/// Normalizes a relative `#include` path (with `/` separators) and ensures it never escapes its
/// base directory via leading `..` components. Returns `None` if empty, absolute, or escaping.
pub(crate) fn normalize_contained_relative(name: &str) -> Option<PathBuf> {
    if name.is_empty() || is_absolute_include_path(name) {
        return None;
    }
    let mut parts: Vec<&str> = Vec::new();
    for seg in name.split('/') {
        match seg {
            "" | "." => {}
            ".." => {
                parts.pop()?;
            }
            normal => parts.push(normal),
        }
    }
    if parts.is_empty() {
        return None;
    }
    let mut rel = PathBuf::new();
    for part in parts {
        rel.push(part);
    }
    Some(rel)
}

/// Returns whether `candidate` (already lexically normalized) stays within `norm_root` (also
/// lexically normalized). When `norm_root` is empty (e.g. `Path::new(".")` after normalization),
/// `candidate` must be non-empty, relative, and must not start with `..`.
pub(crate) fn path_within_root(candidate: &Path, norm_root: &Path) -> bool {
    use std::path::Component;
    if norm_root.as_os_str().is_empty() {
        return !candidate.as_os_str().is_empty()
            && !candidate.is_absolute()
            && !matches!(candidate.components().next(), Some(Component::ParentDir));
    }
    candidate.starts_with(norm_root)
}

/// Finds an included file: `(including file's directory, name)` → its path and text.
pub type Resolve<'a> = dyn Fn(Option<&Path>, &str) -> Option<(PathBuf, String)> + 'a;

/// Finds a pre-parsed included file: `(including file's directory, name)` → its path and parsed
/// representation.
pub type ResolveParsed<'a> =
    dyn Fn(Option<&Path>, &str) -> Option<(PathBuf, Arc<ParsedInclude>)> + 'a;

enum Resolver<'a> {
    Raw(&'a Resolve<'a>),
    Parsed(&'a ResolveParsed<'a>),
}

impl Resolver<'_> {
    fn resolve(&self, dir: Option<&Path>, name: &str) -> Option<(PathBuf, Arc<ParsedInclude>)> {
        match self {
            Resolver::Raw(f) => {
                let (path, text) = f(dir, name)?;
                Some((path, Arc::new(ParsedInclude::parse(&text, String::new()))))
            }
            Resolver::Parsed(f) => f(dir, name),
        }
    }
}

pub struct Output {
    pub text: String,
    /// `#pragma` lines of the top-level source, in order (active branches only).
    pub pragmas: Vec<Pragma>,
    /// 1-based line numbers and words of active `#pragma` lines in the top-level source file itself
    /// (excluding `#include_with_pragmas` files), for compiler diagnostics.
    pub top_pragmas: Vec<(u32, Vec<String>)>,
    /// Active instanced-property declarations, including those in included files.
    pub instanced_properties: HashSet<String>,
    pub instanced_buffer_sizes: HashMap<String, Option<u32>>,
}

pub struct Preprocessor<'a> {
    macros: HashMap<Arc<str>, Arc<Macro>>,
    resolve: Resolver<'a>,
    once: HashSet<PathBuf>,
    pragmas: Vec<Pragma>,
    top_pragmas: Vec<(u32, Vec<String>)>,
    instanced_properties: HashSet<String>,
    instanced_buffer_sizes: HashMap<String, Option<u32>>,
    instance_buffer: Option<String>,
    depth: usize,
    /// Expanding an `#if` expression: `defined` that macros produce is answered too (as GCC and
    /// Unity's compilers do; Unity's includes rely on it).
    in_condition: bool,
    /// `#error` does not fail the run ([`Preprocessor::defer_errors`]).
    defer_errors: bool,
    /// Only evaluate directives and collect `#pragma`s, skipping code-line expansion and emission.
    pragmas_only: bool,
    /// Macros the compiler provides ([`Preprocessor::provide`]): the program's own `#define`
    /// and `#undef` of them are ignored.
    provided: HashSet<Arc<str>>,
}

const MAX_INCLUDE_DEPTH: usize = 64;

impl<'a> Preprocessor<'a> {
    pub fn new(resolve: &'a Resolve<'a>) -> Preprocessor<'a> {
        Self::with_resolver(Resolver::Raw(resolve))
    }

    pub fn new_parsed(resolve: &'a ResolveParsed<'a>) -> Preprocessor<'a> {
        Self::with_resolver(Resolver::Parsed(resolve))
    }

    fn with_resolver(resolve: Resolver<'a>) -> Preprocessor<'a> {
        Preprocessor {
            macros: HashMap::new(),
            resolve,
            once: HashSet::new(),
            pragmas: Vec::new(),
            top_pragmas: Vec::new(),
            instanced_properties: HashSet::new(),
            instanced_buffer_sizes: HashMap::new(),
            instance_buffer: None,
            depth: 0,
            in_condition: false,
            defer_errors: false,
            pragmas_only: false,
            provided: HashSet::new(),
        }
    }

    /// Defines a macro as the compiler provides it (a `#define` line's text, function-like
    /// macros too): the program's own definitions of the name do not replace it.
    pub fn provide(&mut self, definition: &str) -> Result<()> {
        let (name, mac) = parse_define_line(definition)?;
        if !self.provided.contains(&name) {
            self.macros.insert(name.clone(), Arc::new(mac));
        }
        self.provided.insert(name);
        Ok(())
    }

    /// Skips active `#error` lines instead of failing: for reading a program's pragmas, whose
    /// `#pragma target` decides `SHADER_TARGET` for code that tests it before (compiling the
    /// variant then fails on an `#error` that is still active).
    pub fn defer_errors(&mut self) {
        self.defer_errors = true;
    }

    /// Skips code-line macro expansion and text emission, evaluating only directives (`#if`,
    /// `#define`, `#undef`, `#include`, `#pragma`, `#error`) to discover active pragmas.
    pub fn pragmas_only(&mut self) {
        self.pragmas_only = true;
    }

    /// `#define name value` before the source.
    pub fn define(&mut self, name: &str, value: &str) {
        self.macros.insert(
            Arc::from(name),
            Arc::new(Macro {
                params: None,
                variadic: false,
                body: trim(tokenize(value)),
            }),
        );
    }

    pub fn run(mut self, source: &str, file: Option<&Path>) -> Result<Output> {
        if self.pragmas_only {
            let parsed = ParsedInclude::parse_directives_only(source);
            self.file_directives_only(&parsed, file, true)?;
            return Ok(Output {
                text: String::new(),
                pragmas: self.pragmas,
                top_pragmas: self.top_pragmas,
                instanced_properties: self.instanced_properties,
                instanced_buffer_sizes: self.instanced_buffer_sizes,
            });
        }
        let parsed = ParsedInclude::parse(source, String::new());
        let mut out = String::with_capacity(source.len() * 4);
        self.file_parsed(&parsed, file, true, &mut out)?;
        Ok(Output {
            text: out,
            pragmas: self.pragmas,
            top_pragmas: self.top_pragmas,
            instanced_properties: self.instanced_properties,
            instanced_buffer_sizes: self.instanced_buffer_sizes,
        })
    }

    /// Evaluates one parsed preprocessor directive, updating `conds`, macros, pragmas, and
    /// `#include` recursion. When `out` is `Some`, emits `#pragma pack_matrix(...)` and full
    /// included bodies; when `None`, runs in directives-only pragma discovery mode.
    #[allow(clippy::too_many_arguments)]
    fn eval_directive(
        &mut self,
        dir_kind: &Directive,
        parsed: &ParsedInclude,
        number: usize,
        file: Option<&Path>,
        top: bool,
        conds: &mut Vec<(bool, bool, bool)>,
        out: Option<&mut String>,
    ) -> Result<()> {
        let on = conds.last().is_none_or(|t| t.0);
        let context = || {
            let where_ = file.map_or("<program>".to_string(), |f| f.display().to_string());
            format!("{where_}:{}", number + 1)
        };
        match dir_kind {
            Directive::If {
                cond_start,
                cond_end,
                raw,
            } => {
                let value = on
                    && self
                        .condition_tokens(
                            &parsed.tokens[*cond_start as usize..*cond_end as usize],
                            raw,
                        )
                        .map_err(|e| anyhow!("{}: {e}", context()))?;
                conds.push((value, value, on));
            }
            Directive::Ifdef(name) => {
                let defined = self.macros.contains_key(name.as_ref());
                let value = on && defined;
                conds.push((value, value, on));
            }
            Directive::Ifndef(name) => {
                let defined = self.macros.contains_key(name.as_ref());
                let value = on && !defined;
                conds.push((value, value, on));
            }
            Directive::Elif {
                cond_start,
                cond_end,
                raw,
            } => {
                let Some(top_cond) = conds.last().copied() else {
                    bail!("{}: #elif without #if", context());
                };
                let value = top_cond.2
                    && !top_cond.1
                    && self
                        .condition_tokens(
                            &parsed.tokens[*cond_start as usize..*cond_end as usize],
                            raw,
                        )
                        .map_err(|e| anyhow!("{}: {e}", context()))?;
                *conds.last_mut().unwrap() = (value, top_cond.1 || value, top_cond.2);
            }
            Directive::Else => {
                let Some(top_cond) = conds.last().copied() else {
                    bail!("{}: #else without #if", context());
                };
                let value = top_cond.2 && !top_cond.1;
                *conds.last_mut().unwrap() = (value, true, top_cond.2);
            }
            Directive::Endif => {
                if conds.pop().is_none() {
                    bail!("{}: #endif without #if", context());
                }
            }
            _ if !on => {}
            Directive::Define(res) => match res {
                Ok((name, mac)) => {
                    if !self.provided.contains(name.as_ref()) {
                        self.macros.insert(name.clone(), mac.clone());
                    }
                }
                Err(e) => bail!("{}: {e}", context()),
            },
            Directive::Undef(name) => {
                if !self.provided.contains(name.as_ref()) {
                    self.macros.remove(name.as_ref());
                }
            }
            Directive::Include {
                with_pragmas,
                target,
            } => {
                let include = self
                    .resolve_include_target(target, &parsed.tokens)
                    .map_err(|e| anyhow!("{}: {e}", context()))?;
                let dir = file.and_then(Path::parent);
                let Some((path, inc_parsed)) = self.resolve.resolve(dir, &include) else {
                    bail!("{}: cannot find include file \"{include}\"", context());
                };
                if !self.once.contains(&path) {
                    if self.depth >= MAX_INCLUDE_DEPTH {
                        bail!("{}: includes nested too deep", context());
                    }
                    self.depth += 1;
                    // `#include_with_pragmas` makes the file's pragmas the program's.
                    let pragmas = *with_pragmas && top;
                    match out {
                        Some(out_buf) => {
                            self.file_parsed(&inc_parsed, Some(&path), pragmas, out_buf)?
                        }
                        None => self.file_directives_only(&inc_parsed, Some(&path), pragmas)?,
                    }
                    self.depth -= 1;
                }
            }
            Directive::Pragma(kind) => match kind {
                PragmaDirective::Once => {
                    if let Some(f) = file {
                        self.once.insert(f.to_path_buf());
                    }
                }
                // Matrix packing changes code generation: glslang applies it.
                PragmaDirective::PackMatrix(directive) => {
                    if let Some(out_buf) = out {
                        out_buf.push('#');
                        out_buf.push_str(directive);
                    }
                }
                PragmaDirective::Other(words) => {
                    if top {
                        if self.depth == 0 {
                            self.top_pragmas.push(((number + 1) as u32, words.clone()));
                        }
                        self.pragmas.push(Pragma {
                            words: words.clone(),
                        });
                    }
                }
            },
            Directive::Error(_) if self.defer_errors => {}
            Directive::Error(rest) => bail!("{}: #error {rest}", context()),
            Directive::Other => {}
        }
        Ok(())
    }

    fn file_directives_only(
        &mut self,
        parsed: &ParsedInclude,
        file: Option<&Path>,
        top: bool,
    ) -> Result<()> {
        let where_ = || file.map_or("<program>".to_string(), |f| f.display().to_string());
        // (active, a branch was taken, the enclosing region is active)
        let mut conds: Vec<(bool, bool, bool)> = Vec::new();
        for &number in &parsed.directive_lines {
            let ParsedLine::Directive(dir_kind) = &parsed.lines[number] else {
                continue;
            };
            self.eval_directive(dir_kind, parsed, number, file, top, &mut conds, None)?;
        }
        if !conds.is_empty() {
            bail!("{}: unterminated #if", where_());
        }
        Ok(())
    }

    fn file_parsed(
        &mut self,
        parsed: &ParsedInclude,
        file: Option<&Path>,
        top: bool,
        out: &mut String,
    ) -> Result<()> {
        let where_ = || file.map_or("<program>".to_string(), |f| f.display().to_string());
        // (active, a branch was taken, the enclosing region is active)
        let mut conds: Vec<(bool, bool, bool)> = Vec::new();
        let mut pending: VecDeque<Tok> = VecDeque::new();
        let active = |c: &Vec<(bool, bool, bool)>| c.last().is_none_or(|t| t.0);
        for (number, line) in parsed.lines.iter().enumerate() {
            match line {
                ParsedLine::Directive(dir_kind) => {
                    // Text before the directive is expanded first: a macro call cannot span it.
                    if !pending.is_empty() {
                        self.emit(std::mem::take(&mut pending), out)?;
                    }
                    self.eval_directive(
                        dir_kind,
                        parsed,
                        number,
                        file,
                        top,
                        &mut conds,
                        Some(out),
                    )?;
                    out.push('\n');
                }
                ParsedLine::Empty => {
                    if pending.is_empty() {
                        out.push('\n');
                    } else {
                        pending.push_back(Tok::new_static(Kind::Newline, "\n"));
                    }
                }
                ParsedLine::Code(start, end) => {
                    if active(&conds) {
                        pending.extend(
                            parsed.tokens[*start as usize..*end as usize]
                                .iter()
                                .cloned(),
                        );
                        pending.push_back(Tok::new_static(Kind::Newline, "\n"));
                    } else if pending.is_empty() {
                        // Dropped, but the line count holds.
                        out.push('\n');
                    } else {
                        pending.push_back(Tok::new_static(Kind::Newline, "\n"));
                    }
                }
            }
        }
        if !pending.is_empty() {
            self.emit(pending, out)?;
        }
        if !conds.is_empty() {
            bail!("{}: unterminated #if", where_());
        }
        Ok(())
    }

    fn emit(&mut self, tokens: VecDeque<Tok>, out: &mut String) -> Result<()> {
        let mut previous: Option<Kind> = None;
        self.expand_into(tokens, |t| {
            // A character literal is an integer to Unity's compiler; glslang, whose lexer has
            // none, would read `'N'` as the name `N` (URP's mipmap debug legend is an array of
            // them). It is written as a number, and spaced as one.
            let literal = if t.kind == Kind::Str {
                char_literal(&t)
            } else {
                None
            };
            let kind = if literal.is_some() {
                Kind::Number
            } else {
                t.kind
            };
            // Tokens that came from different places must not merge into one.
            if let Some(p) = previous
                && needs_space(p, kind)
            {
                out.push(' ');
            }
            match literal {
                Some(value) => {
                    use std::fmt::Write;
                    let _ = write!(out, "{value}");
                }
                None => out.push_str(t.text.as_str()),
            }
            previous = Some(kind);
        })
    }

    fn resolve_include_target(&mut self, target: &IncludeTarget, tokens: &[Tok]) -> Result<String> {
        match target {
            IncludeTarget::Literal(s) => Ok(s.to_string()),
            IncludeTarget::Macro(start, end) => {
                let input: VecDeque<Tok> = tokens[*start as usize..*end as usize]
                    .iter()
                    .cloned()
                    .collect();
                let expanded = self.expand(input)?;
                let mut text = String::new();
                for t in &expanded {
                    text.push_str(t.text.as_str());
                }
                let text = text.trim();
                Ok(text
                    .trim_matches(|c| c == '"' || c == '<' || c == '>')
                    .to_string())
            }
        }
    }

    /// Evaluates an `#if`/`#elif` expression from pre-tokenized tokens.
    fn condition_tokens(&mut self, tokens: &[Tok], raw_text: &str) -> Result<bool> {
        // `defined X` and `defined(X)` are answered before expansion.
        let mut resolved = VecDeque::with_capacity(tokens.len());
        let mut i = 0;
        while i < tokens.len() {
            let t = &tokens[i];
            if t.kind == Kind::Ident && t.text.as_str() == "defined" {
                let mut j = i + 1;
                while tokens.get(j).is_some_and(Tok::blank) {
                    j += 1;
                }
                let paren = tokens.get(j).is_some_and(|t| t.is("("));
                if paren {
                    j += 1;
                    while tokens.get(j).is_some_and(Tok::blank) {
                        j += 1;
                    }
                }
                let Some(name) = tokens.get(j).filter(|t| t.kind == Kind::Ident) else {
                    bail!("`defined` without a name");
                };
                let value = self.macros.contains_key(name.text.as_str());
                j += 1;
                if paren {
                    while tokens.get(j).is_some_and(Tok::blank) {
                        j += 1;
                    }
                    if !tokens.get(j).is_some_and(|t| t.is(")")) {
                        bail!("`defined(` without `)`");
                    }
                    j += 1;
                }
                resolved.push_back(Tok::new_static(Kind::Number, if value { "1" } else { "0" }));
                i = j;
                continue;
            }
            resolved.push_back(t.clone());
            i += 1;
        }
        self.in_condition = true;
        let expanded = self.expand(resolved);
        self.in_condition = false;
        let expanded: Vec<Tok> = expanded?.into_iter().filter(|t| !t.blank()).collect();
        let mut eval = Eval { t: &expanded, i: 0 };
        let value = eval.ternary()?;
        if eval.i != expanded.len() {
            bail!(
                "unexpected `{}` in #if expression `{raw_text}`",
                expanded[eval.i].text
            );
        }
        Ok(value != 0)
    }

    /// Expands macros in a token sequence (Prosser's algorithm).
    fn expand(&mut self, input: VecDeque<Tok>) -> Result<Vec<Tok>> {
        let mut out = Vec::with_capacity(input.len());
        self.expand_into(input, |t| out.push(t))?;
        Ok(out)
    }

    /// Expands macros in a token sequence, streaming each finalized token to `sink`.
    fn expand_into(&mut self, mut input: VecDeque<Tok>, mut sink: impl FnMut(Tok)) -> Result<()> {
        let mut guard = 0usize;
        while let Some(t) = input.pop_front() {
            guard += 1;
            if guard > 10_000_000 {
                bail!("macro expansion does not terminate");
            }
            if self.in_condition && t.kind == Kind::Ident && t.text.as_str() == "defined" {
                // `defined X` / `defined(X)` from a macro's body.
                let next = |input: &mut VecDeque<Tok>| {
                    while input.front().is_some_and(Tok::blank) {
                        input.pop_front();
                    }
                    input.pop_front()
                };
                let mut name = next(&mut input);
                let paren = name.as_ref().is_some_and(|t| t.is("("));
                if paren {
                    name = next(&mut input);
                }
                let Some(name) = name.filter(|t| t.kind == Kind::Ident) else {
                    bail!("`defined` without a name");
                };
                if paren && !next(&mut input).is_some_and(|t| t.is(")")) {
                    bail!("`defined(` without `)`");
                }
                let value = self.macros.contains_key(name.text.as_str());
                sink(Tok::new_static(Kind::Number, if value { "1" } else { "0" }));
                continue;
            }
            if t.kind != Kind::Ident || t.hidden(t.text.as_str()) {
                sink(t);
                continue;
            }
            let Some(m) = self.macros.get(t.text.as_str()).cloned() else {
                sink(t);
                continue;
            };
            match &m.params {
                None => {
                    let name = t.text.to_arc();
                    let hide = append_hide(&t.hide, name);
                    let body = self.paste(m.body.iter().map(|b| with_hide(b, &hide)).collect())?;
                    for b in body.into_iter().rev() {
                        input.push_front(b);
                    }
                }
                Some(params) => {
                    // The call's `(`, possibly on a later line.
                    let mut j = 0;
                    while input.get(j).is_some_and(Tok::blank) {
                        j += 1;
                    }
                    if !input.get(j).is_some_and(|t| t.is("(")) {
                        sink(t);
                        continue;
                    }
                    let name = t.text.to_arc();
                    let mut newlines = input
                        .iter()
                        .take(j)
                        .filter(|t| t.kind == Kind::Newline)
                        .count();
                    input.drain(..=j);
                    let (args, rparen, consumed_newlines) = collect_args(&mut input)
                        .ok_or_else(|| anyhow!("unterminated call of macro {name}"))?;
                    newlines += consumed_newlines;
                    let args = match fit_args(args.clone(), params.len(), m.variadic) {
                        Some(args) => args,
                        None => self
                            .resplit_args(&args, params.len(), m.variadic)?
                            .ok_or_else(|| {
                                anyhow!("macro {name} takes {} arguments", params.len())
                            })?,
                    };
                    if !self.in_condition && args.len() == 1 {
                        if &*name == "UNITY_INSTANCING_BUFFER_START" {
                            let buffer = self.expand(args[0].clone().into())?;
                            let buffer = buffer
                                .iter()
                                .filter(|t| !t.blank())
                                .map(|t| t.text.as_str())
                                .collect::<String>();
                            self.instanced_buffer_sizes
                                .entry(buffer.clone())
                                .or_insert(Some(0));
                            self.instance_buffer = Some(buffer);
                        } else if &*name == "UNITY_INSTANCING_BUFFER_END" {
                            self.instance_buffer = None;
                        }
                    }
                    if &*name == "UNITY_DEFINE_INSTANCED_PROP"
                        && !self.in_condition
                        && args.len() == 2
                    {
                        let property = self.expand(args[1].clone().into())?;
                        let property: String = property
                            .iter()
                            .filter(|t| !t.blank())
                            .map(|t| t.text.as_str())
                            .collect();
                        self.instanced_properties.insert(property);
                        if let Some(buffer) = self.instance_buffer.clone() {
                            let ty = self.expand(args[0].clone().into())?;
                            let ty = ty
                                .iter()
                                .filter(|t| !t.blank())
                                .map(|t| t.text.as_str())
                                .collect::<String>();
                            let size = self.instanced_buffer_sizes.get_mut(&buffer).unwrap();
                            *size = size.and_then(|offset| instance_member_end(offset, &ty));
                        }
                    }
                    let hide = intersect_and_append_hide(&t.hide, &rparen.hide, name);
                    let body = self.substitute(&m, params, &args, &hide)?;
                    for b in body.into_iter().rev() {
                        input.push_front(b);
                    }
                    // Lines the call spanned: kept after it so line numbers hold.
                    for _ in 0..newlines {
                        sink(Tok::new_static(Kind::Newline, "\n"));
                    }
                }
            }
        }
        Ok(())
    }

    /// A function-like macro's body with its arguments in place.
    fn substitute(
        &mut self,
        m: &Macro,
        params: &[String],
        args: &[Vec<Tok>],
        hide: &Arc<[Arc<str>]>,
    ) -> Result<Vec<Tok>> {
        let index = |t: &Tok| {
            if t.kind != Kind::Ident {
                return None;
            }
            params.iter().position(|p| p.as_str() == t.text.as_str())
        };
        let body = &m.body;
        let mut result: Vec<Tok> = Vec::with_capacity(body.len());
        let mut i = 0;
        while i < body.len() {
            let t = &body[i];
            // `# param`: the argument as a string literal.
            if t.is("#") {
                let mut j = i + 1;
                while body.get(j).is_some_and(Tok::blank) {
                    j += 1;
                }
                if let Some(p) = body.get(j).and_then(index) {
                    result.push(with_hide(&Tok::new(Kind::Str, &stringify(&args[p])), hide));
                    i = j + 1;
                    continue;
                }
            }
            if let Some(p) = index(t) {
                // Fully expanded, an operand of `##` too (see the module documentation).
                let next_paste = body[i + 1..]
                    .iter()
                    .find(|t| !t.blank())
                    .is_some_and(|t| t.is("##"));
                let prev_paste = body[..i]
                    .iter()
                    .rev()
                    .find(|t| !t.blank())
                    .is_some_and(|t| t.is("##"));
                let arg = self.expand(args[p].clone().into())?;
                if arg.is_empty() && (next_paste || prev_paste) {
                    result.push(Tok::new_static(Kind::Space, "")); // a placemarker
                }
                result.extend(arg.iter().map(|a| with_hide(a, hide)));
                i += 1;
                continue;
            }
            result.push(with_hide(t, hide));
            i += 1;
        }
        self.paste(result)
    }

    /// Applies `##` operators.
    fn paste(&mut self, tokens: Vec<Tok>) -> Result<Vec<Tok>> {
        if !tokens.iter().any(|t| t.is("##")) {
            return Ok(tokens);
        }
        let mut out: Vec<Tok> = Vec::with_capacity(tokens.len());
        let mut i = 0;
        while i < tokens.len() {
            let t = &tokens[i];
            if t.is("##") {
                while out
                    .last()
                    .is_some_and(|t| t.kind == Kind::Space && !t.text.is_empty())
                {
                    out.pop();
                }
                let mut j = i + 1;
                while tokens
                    .get(j)
                    .is_some_and(|t| t.kind == Kind::Space && !t.text.is_empty())
                {
                    j += 1;
                }
                let left = out.pop();
                let right = tokens.get(j).cloned();
                let left_s = left.as_ref().map_or("", |t| t.text.as_str());
                let right_s = right.as_ref().map_or("", |t| t.text.as_str());
                let mut text = String::with_capacity(left_s.len() + right_s.len());
                text.push_str(left_s);
                text.push_str(right_s);
                let hide = left
                    .as_ref()
                    .or(right.as_ref())
                    .and_then(|t| t.hide.clone());
                let mut joined = tokenize(&text);
                for tok in &mut joined {
                    tok.hide = hide.clone();
                }
                out.extend(joined);
                i = j + 1;
                continue;
            }
            out.push(t.clone());
            i += 1;
        }
        Ok(out)
    }
}

fn parse_define_line(rest: &str) -> Result<(Arc<str>, Macro)> {
    let tokens = tokenize(rest);
    let mut i = 0;
    let Some(name_tok) = tokens.first().filter(|t| t.kind == Kind::Ident) else {
        bail!("#define without a name");
    };
    let name = name_tok.text.to_arc();
    i += 1;
    let mut params = None;
    let mut variadic = false;
    // A function-like macro's `(` follows its name directly.
    if tokens.get(i).is_some_and(|t| t.is("(")) {
        i += 1;
        let mut list = Vec::new();
        loop {
            match tokens.get(i) {
                None => bail!("#define {name}: unterminated parameter list"),
                Some(t) if t.is(")") => {
                    i += 1;
                    break;
                }
                Some(t) if t.is("...") => {
                    variadic = true;
                    list.push("__VA_ARGS__".to_string());
                }
                Some(t) if t.kind == Kind::Ident => list.push(t.text.to_string()),
                _ => {}
            }
            i += 1;
        }
        params = Some(list);
    }
    let body = trim(tokens[i..].to_vec());
    Ok((
        name,
        Macro {
            params,
            variadic,
            body,
        },
    ))
}

#[inline]
fn append_hide(existing: &HideSet, name: Arc<str>) -> Arc<[Arc<str>]> {
    match existing {
        None => Arc::from([name]),
        Some(set) => {
            let mut out = Vec::with_capacity(set.len() + 1);
            out.extend(set.iter().cloned());
            out.push(name);
            Arc::from(out)
        }
    }
}

#[inline]
fn intersect_and_append_hide(left: &HideSet, right: &HideSet, name: Arc<str>) -> Arc<[Arc<str>]> {
    match (left, right) {
        (Some(l), Some(r)) => {
            let mut out = Vec::with_capacity(l.len().min(r.len()) + 1);
            for h in l.iter() {
                if r.contains(h) {
                    out.push(h.clone());
                }
            }
            out.push(name);
            Arc::from(out)
        }
        _ => Arc::from([name]),
    }
}

#[inline]
fn with_hide(t: &Tok, hide: &Arc<[Arc<str>]>) -> Tok {
    match &t.hide {
        None => Tok {
            kind: t.kind,
            text: t.text.clone(),
            hide: Some(hide.clone()),
        },
        Some(existing) => {
            if existing.iter().all(|h| hide.contains(h)) {
                return Tok {
                    kind: t.kind,
                    text: t.text.clone(),
                    hide: Some(hide.clone()),
                };
            }
            let mut set = Vec::with_capacity(hide.len() + existing.len());
            set.extend(hide.iter().cloned());
            for h in existing.iter() {
                if !set.contains(h) {
                    set.push(h.clone());
                }
            }
            Tok {
                kind: t.kind,
                text: t.text.clone(),
                hide: Some(Arc::from(set)),
            }
        }
    }
}

/// Arguments of a call whose `(` was consumed: each argument's tokens, the `)` and how many
/// newlines the call spanned.
fn collect_args(input: &mut VecDeque<Tok>) -> Option<(Vec<Vec<Tok>>, Tok, usize)> {
    let mut args = vec![Vec::new()];
    let mut depth = 0;
    let mut newlines = 0;
    while let Some(t) = input.pop_front() {
        if t.kind == Kind::Newline {
            newlines += 1;
            args.last_mut()
                .unwrap()
                .push(Tok::new_static(Kind::Space, " "));
            continue;
        }
        if t.is("(") {
            depth += 1;
        } else if t.is(")") {
            if depth == 0 {
                let args = args.into_iter().map(trim).collect();
                return Some((args, t, newlines));
            }
            depth -= 1;
        } else if t.is(",") && depth == 0 {
            args.push(Vec::new());
            continue;
        }
        args.last_mut().unwrap().push(t);
    }
    None
}

impl Preprocessor<'_> {
    /// A call with fewer arguments than its macro's parameters, as HLSL's preprocessor (FXC,
    /// which Unity's follows) takes it: the arguments expanded, then split again at the commas
    /// their expansions give. com.unity.render-pipelines.core's DOTS instancing lightmaps rely on
    /// it (`SAMPLE_TEXTURE2D_LIGHTMAP(tex, sampler, LIGHTMAP_EXTRA_ARGS_USE)`, the last argument
    /// `uv, slice`, into the four parameters of `SAMPLE_TEXTURE2D_ARRAY`). None when that does
    /// not give the parameters either.
    fn resplit_args(
        &mut self,
        args: &[Vec<Tok>],
        count: usize,
        variadic: bool,
    ) -> Result<Option<Vec<Vec<Tok>>>> {
        if args.len() >= count {
            return Ok(None);
        }
        let mut joined = VecDeque::new();
        for (k, arg) in args.iter().enumerate() {
            if k > 0 {
                joined.push_back(Tok::new_static(Kind::Punct, ","));
            }
            joined.extend(self.expand(arg.clone().into())?);
        }
        joined.push_back(Tok::new_static(Kind::Punct, ")"));
        Ok(collect_args(&mut joined).and_then(|(split, _, _)| fit_args(split, count, variadic)))
    }
}

/// Matches a call's arguments to the parameters (variadic ones joined with commas).
fn fit_args(mut args: Vec<Vec<Tok>>, count: usize, variadic: bool) -> Option<Vec<Vec<Tok>>> {
    // `F()` passes one empty argument; a macro without parameters takes none.
    if count == 0 && args.len() == 1 && args[0].is_empty() {
        return Some(Vec::new());
    }
    if variadic && args.len() >= count {
        let rest = args.split_off(count - 1);
        let mut joined = Vec::new();
        for (k, a) in rest.into_iter().enumerate() {
            if k > 0 {
                joined.push(Tok::new_static(Kind::Punct, ","));
            }
            joined.extend(a);
        }
        args.push(joined);
        return Some(args);
    }
    if variadic && args.len() + 1 == count {
        args.push(Vec::new());
        return Some(args);
    }
    (args.len() == count).then_some(args)
}

fn stringify(tokens: &[Tok]) -> String {
    let mut s = String::from("\"");
    let mut space = false;
    for t in tokens {
        if t.blank() {
            space = true;
            continue;
        }
        if space && s.len() > 1 {
            s.push(' ');
        }
        space = false;
        for c in t.text.chars() {
            if t.kind == Kind::Str && (c == '"' || c == '\\') {
                s.push('\\');
            }
            s.push(c);
        }
    }
    s.push('"');
    s
}

fn trim(mut tokens: Vec<Tok>) -> Vec<Tok> {
    while tokens.last().is_some_and(Tok::blank) {
        tokens.pop();
    }
    let start = tokens
        .iter()
        .position(|t| !t.blank())
        .unwrap_or(tokens.len());
    tokens.drain(..start);
    tokens
}

#[inline]
fn needs_space(previous: Kind, next: Kind) -> bool {
    let word = |k: Kind| matches!(k, Kind::Ident | Kind::Number);
    (word(previous) && word(next)) || (previous == Kind::Punct && next == Kind::Punct)
}

fn split_word(s: &str) -> (&str, &str) {
    let bytes = s.as_bytes();
    let mut end = 0;
    while end < bytes.len() && (bytes[end].is_ascii_alphanumeric() || bytes[end] == b'_') {
        end += 1;
    }
    (&s[..end], &s[end..])
}

#[inline]
fn newline_len(bytes: &[u8], i: usize) -> usize {
    if bytes[i] == b'\n' {
        1
    } else if bytes[i] == b'\r' && bytes.get(i + 1) == Some(&b'\n') {
        2
    } else {
        0
    }
}

/// Source lines with continuations joined and comments replaced by a space (a block comment's
/// newlines move after the line, so each line keeps its number).
fn logical_lines(source: &str) -> Vec<String> {
    // A byte order mark starts some files (it is not part of the first line).
    let source = source.strip_prefix('\u{feff}').unwrap_or(source);
    let bytes = source.as_bytes();
    let mut lines = Vec::with_capacity((bytes.len() / 40).max(8));
    let mut current = String::new();
    let mut in_block = false;
    let mut carried = 0usize;
    let mut in_string: Option<u8> = None;
    let mut i = 0usize;

    while i < bytes.len() {
        if in_block {
            if bytes[i] == b'*' && bytes.get(i + 1) == Some(&b'/') {
                i += 2;
                in_block = false;
                current.push(' ');
            } else {
                let nl = newline_len(bytes, i);
                if nl > 0 {
                    carried += 1;
                    i += nl;
                } else {
                    i += 1;
                }
            }
            continue;
        }
        if let Some(q) = in_string {
            let nl = newline_len(bytes, i);
            if nl > 0 {
                // A literal left open ends with its line (an apostrophe in an `#error` text):
                // the line ends here like any other.
                in_string = None;
                lines.push(std::mem::take(&mut current));
                for _ in 0..carried {
                    lines.push(String::new());
                }
                carried = 0;
                i += nl;
                continue;
            }
            if bytes[i] == b'\\' {
                current.push('\\');
                i += 1;
                if i < bytes.len() {
                    let nl2 = newline_len(bytes, i);
                    if nl2 > 0 {
                        current.push('\n');
                        i += nl2;
                    } else if bytes[i] < 0x80 {
                        current.push(bytes[i] as char);
                        i += 1;
                    } else {
                        let ch = source[i..].chars().next().unwrap();
                        current.push(ch);
                        i += ch.len_utf8();
                    }
                }
                continue;
            }
            if bytes[i] == q {
                current.push(q as char);
                in_string = None;
                i += 1;
                continue;
            }
            let start = i;
            while i < bytes.len()
                && bytes[i] != q
                && bytes[i] != b'\\'
                && bytes[i] != b'\n'
                && !(bytes[i] == b'\r' && bytes.get(i + 1) == Some(&b'\n'))
            {
                i += 1;
            }
            current.push_str(&source[start..i]);
            continue;
        }
        let b = bytes[i];
        match b {
            b'\\' if i + 1 < bytes.len() && newline_len(bytes, i + 1) > 0 => {
                i += 1 + newline_len(bytes, i + 1);
                carried += 1;
            }
            b'/' if bytes.get(i + 1) == Some(&b'/') => {
                // To the end of the line (continuations included).
                i += 2;
                while i < bytes.len() {
                    if newline_len(bytes, i) > 0 {
                        break;
                    }
                    if bytes[i] == b'\\' && i + 1 < bytes.len() && newline_len(bytes, i + 1) > 0 {
                        i += 1 + newline_len(bytes, i + 1);
                        carried += 1;
                    } else {
                        i += 1;
                    }
                }
            }
            b'/' if bytes.get(i + 1) == Some(&b'*') => {
                i += 2;
                in_block = true;
            }
            b'"' | b'\'' => {
                in_string = Some(b);
                current.push(b as char);
                i += 1;
            }
            b'\n' => {
                lines.push(std::mem::take(&mut current));
                for _ in 0..carried {
                    lines.push(String::new());
                }
                carried = 0;
                i += 1;
            }
            b'\r' if bytes.get(i + 1) == Some(&b'\n') => {
                lines.push(std::mem::take(&mut current));
                for _ in 0..carried {
                    lines.push(String::new());
                }
                carried = 0;
                i += 2;
            }
            _ => {
                let start = i;
                i += 1;
                while i < bytes.len() {
                    let c = bytes[i];
                    if matches!(c, b'\\' | b'/' | b'"' | b'\'' | b'\n' | b'\r') {
                        break;
                    }
                    i += 1;
                }
                current.push_str(&source[start..i]);
            }
        }
    }
    lines.push(current);
    lines
}

#[inline]
fn punct_len(bytes: &[u8], i: usize) -> usize {
    let b0 = bytes[i];
    if i + 2 < bytes.len() {
        let b1 = bytes[i + 1];
        let b2 = bytes[i + 2];
        if (b0 == b'.' && b1 == b'.' && b2 == b'.')
            || (b0 == b'<' && b1 == b'<' && b2 == b'=')
            || (b0 == b'>' && b1 == b'>' && b2 == b'=')
        {
            return 3;
        }
    }
    if i + 1 < bytes.len() {
        let b1 = bytes[i + 1];
        let two = matches!(
            (b0, b1),
            (b'#', b'#')
                | (b'&', b'&')
                | (b'|', b'|')
                | (b'=', b'=')
                | (b'!', b'=')
                | (b'<', b'=')
                | (b'>', b'=')
                | (b'<', b'<')
                | (b'>', b'>')
                | (b'+', b'+')
                | (b'-', b'-')
                | (b'-', b'>')
                | (b'+', b'=')
                | (b'-', b'=')
                | (b'*', b'=')
                | (b'/', b'=')
                | (b'%', b'=')
                | (b'&', b'=')
                | (b'|', b'=')
                | (b'^', b'=')
                | (b':', b':')
        );
        if two {
            return 2;
        }
    }
    1
}

/// A line's (or a whole preprocessed text's) tokens, blanks included.
pub(crate) fn tokenize(line: &str) -> Vec<Tok> {
    let mut tokens = Vec::with_capacity((line.len() / 4).max(4));
    tokenize_into(line, &mut tokens);
    tokens
}

fn tokenize_into(line: &str, tokens: &mut Vec<Tok>) {
    let bytes = line.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        let b = bytes[i];
        let start = i;
        if b == b'\n' {
            i += 1;
            tokens.push(Tok::new_static(Kind::Newline, "\n"));
            continue;
        }
        if b < 0x80 {
            if b.is_ascii_whitespace() {
                i += 1;
                while i < bytes.len() {
                    let c = bytes[i];
                    if c < 0x80 {
                        if c.is_ascii_whitespace() && c != b'\n' {
                            i += 1;
                        } else {
                            break;
                        }
                    } else {
                        let ch = line[i..].chars().next().unwrap();
                        if (ch.is_whitespace() && ch != '\n') || ch == '\u{feff}' {
                            i += ch.len_utf8();
                        } else {
                            break;
                        }
                    }
                }
                tokens.push(Tok::new_static(Kind::Space, " "));
                continue;
            }
            if b.is_ascii_alphabetic() || b == b'_' {
                i += 1;
                while i < bytes.len() && (bytes[i].is_ascii_alphanumeric() || bytes[i] == b'_') {
                    i += 1;
                }
                tokens.push(Tok::new(Kind::Ident, &line[start..i]));
                continue;
            }
            if b.is_ascii_digit() || (b == b'.' && bytes.get(i + 1).is_some_and(u8::is_ascii_digit))
            {
                // A pp-number: digits, letters, dots and signed exponents.
                i += 1;
                while i < bytes.len() {
                    let d = bytes[i];
                    let sign = (d == b'+' || d == b'-')
                        && matches!(bytes[i - 1], b'e' | b'E' | b'p' | b'P');
                    if !(sign || d.is_ascii_alphanumeric() || d == b'.' || d == b'_') {
                        break;
                    }
                    i += 1;
                }
                tokens.push(Tok::new(Kind::Number, &line[start..i]));
                continue;
            }
            if b == b'"' || b == b'\'' {
                i += 1;
                while i < bytes.len() && bytes[i] != b {
                    if bytes[i] == b'\\' {
                        i += 1;
                        if i < bytes.len() {
                            i += if bytes[i] < 0x80 {
                                1
                            } else {
                                line[i..].chars().next().map_or(1, char::len_utf8)
                            };
                        }
                        continue;
                    }
                    i += if bytes[i] < 0x80 {
                        1
                    } else {
                        line[i..].chars().next().map_or(1, char::len_utf8)
                    };
                }
                if i < bytes.len() {
                    i += 1;
                }
                tokens.push(Tok::new(Kind::Str, &line[start..i]));
                continue;
            }
            let len = punct_len(bytes, i);
            i += len;
            tokens.push(Tok::new(Kind::Punct, &line[start..i]));
        } else {
            let ch = line[i..].chars().next().unwrap();
            if (ch.is_whitespace() && ch != '\n') || ch == '\u{feff}' {
                i += ch.len_utf8();
                while i < bytes.len() {
                    let c = bytes[i];
                    if c < 0x80 {
                        if c.is_ascii_whitespace() && c != b'\n' {
                            i += 1;
                        } else {
                            break;
                        }
                    } else {
                        let ch2 = line[i..].chars().next().unwrap();
                        if (ch2.is_whitespace() && ch2 != '\n') || ch2 == '\u{feff}' {
                            i += ch2.len_utf8();
                        } else {
                            break;
                        }
                    }
                }
                tokens.push(Tok::new_static(Kind::Space, " "));
            } else {
                i += ch.len_utf8();
                tokens.push(Tok::new(Kind::Punct, &line[start..i]));
            }
        }
    }
}

/// `#if` expression evaluation over expanded tokens (blanks removed).
struct Eval<'a> {
    t: &'a [Tok],
    i: usize,
}

impl Eval<'_> {
    fn peek(&self) -> Option<&Tok> {
        self.t.get(self.i)
    }

    fn eat(&mut self, punct: &str) -> bool {
        if self.peek().is_some_and(|t| t.is(punct)) {
            self.i += 1;
            true
        } else {
            false
        }
    }

    fn ternary(&mut self) -> Result<i64> {
        let c = self.binary(0)?;
        if self.eat("?") {
            let a = self.ternary()?;
            if !self.eat(":") {
                bail!("`?` without `:` in #if expression");
            }
            let b = self.ternary()?;
            return Ok(if c != 0 { a } else { b });
        }
        Ok(c)
    }

    fn binary(&mut self, min: u8) -> Result<i64> {
        let mut left = self.unary()?;
        while let Some(op) = self
            .peek()
            .filter(|t| t.kind == Kind::Punct)
            .map(|t| t.text.clone())
        {
            let Some(prec) = precedence(op.as_str()) else {
                break;
            };
            if prec < min {
                break;
            }
            self.i += 1;
            let right = self.binary(prec + 1)?;
            left = match op.as_str() {
                "||" => ((left != 0) || (right != 0)) as i64,
                "&&" => ((left != 0) && (right != 0)) as i64,
                "|" => left | right,
                "^" => left ^ right,
                "&" => left & right,
                "==" => (left == right) as i64,
                "!=" => (left != right) as i64,
                "<" => (left < right) as i64,
                ">" => (left > right) as i64,
                "<=" => (left <= right) as i64,
                ">=" => (left >= right) as i64,
                "<<" => left.wrapping_shl(right as u32),
                ">>" => left.wrapping_shr(right as u32),
                "+" => left.wrapping_add(right),
                "-" => left.wrapping_sub(right),
                "*" => left.wrapping_mul(right),
                "/" => {
                    if right == 0 {
                        bail!("division by zero in #if expression");
                    }
                    left / right
                }
                "%" => {
                    if right == 0 {
                        bail!("division by zero in #if expression");
                    }
                    left % right
                }
                _ => unreachable!(),
            };
        }
        Ok(left)
    }

    fn unary(&mut self) -> Result<i64> {
        let Some(t) = self.peek().cloned() else {
            bail!("incomplete #if expression");
        };
        self.i += 1;
        Ok(match t.kind {
            Kind::Punct => match t.text.as_str() {
                "(" => {
                    let v = self.ternary()?;
                    if !self.eat(")") {
                        bail!("`(` without `)` in #if expression");
                    }
                    v
                }
                "!" => (self.unary()? == 0) as i64,
                "~" => !self.unary()?,
                "-" => self.unary()?.wrapping_neg(),
                "+" => self.unary()?,
                other => bail!("unexpected `{other}` in #if expression"),
            },
            Kind::Number => number(t.text.as_str())?,
            // A name no macro defines is 0 (`true` too, as in C).
            Kind::Ident => 0,
            Kind::Str => char_literal(&t).unwrap_or(0),
            _ => bail!("unexpected `{}` in #if expression", t.text),
        })
    }
}

/// The value of a character literal token (`'N'`, `'\n'`, `'\x41'`, `'\101'`): its one
/// character's code, as in C; None for any other token, an empty or a multi-character literal.
fn char_literal(t: &Tok) -> Option<i64> {
    let body = t.text.as_str().strip_prefix('\'')?.strip_suffix('\'')?;
    let mut chars = body.chars();
    let value = match chars.next()? {
        '\\' => match chars.next()? {
            'n' => '\n' as i64,
            't' => '\t' as i64,
            'r' => '\r' as i64,
            'a' => 7,
            'b' => 8,
            'f' => 12,
            'v' => 11,
            'x' => {
                let digits = chars.as_str();
                chars = "".chars();
                i64::from_str_radix(digits, 16).ok()?
            }
            // Up to three octal digits, as in C.
            d @ '0'..='7' => {
                let mut value = d as i64 - '0' as i64;
                for _ in 0..2 {
                    match chars.clone().next() {
                        Some(o @ '0'..='7') => {
                            chars.next();
                            value = value * 8 + (o as i64 - '0' as i64);
                        }
                        _ => break,
                    }
                }
                value
            }
            other => other as i64,
        },
        c => c as i64,
    };
    chars.next().is_none().then_some(value)
}

fn precedence(op: &str) -> Option<u8> {
    Some(match op {
        "||" => 1,
        "&&" => 2,
        "|" => 3,
        "^" => 4,
        "&" => 5,
        "==" | "!=" => 6,
        "<" | ">" | "<=" | ">=" => 7,
        "<<" | ">>" => 8,
        "+" | "-" => 9,
        "*" | "/" | "%" => 10,
        _ => return None,
    })
}

fn number(text: &str) -> Result<i64> {
    let t = text.trim_end_matches(['u', 'U', 'l', 'L']);
    let parsed = if let Some(hex) = t.strip_prefix("0x").or_else(|| t.strip_prefix("0X")) {
        i64::from_str_radix(hex, 16).ok()
    } else if t.len() > 1 && t.starts_with('0') && t.chars().all(|c| c.is_ascii_digit()) {
        i64::from_str_radix(&t[1..], 8).ok()
    } else if let Ok(v) = t.parse::<i64>() {
        Some(v)
    } else {
        // Shader code compares floats in #if (`#if SHADER_TARGET > 3.0`): truncated.
        t.trim_end_matches(['f', 'F', 'h', 'H'])
            .parse::<f64>()
            .ok()
            .map(|f| f as i64)
    };
    parsed.ok_or_else(|| anyhow!("`{text}` is not a number"))
}

// GLCore constant-buffer struct packing. Unknown user-defined types remain unknown;
// replay must refuse them instead of guessing an ID batch boundary.
fn instance_member_end(offset: u32, ty: &str) -> Option<u32> {
    let suffix = ["float", "half", "fixed", "int", "uint", "bool"]
        .iter()
        .find_map(|prefix| ty.strip_prefix(prefix))?;
    let (align, size) = if suffix.is_empty() {
        (4, 4)
    } else if let Ok(n @ 1..=4) = suffix.parse::<u32>() {
        (if n == 3 { 16 } else { n * 4 }, n * 4)
    } else {
        let (rows, cols) = suffix.split_once('x')?;
        let rows: u32 = rows.parse().ok()?;
        let cols: u32 = cols.parse().ok()?;
        if !(2..=4).contains(&rows) || !(2..=4).contains(&cols) {
            return None;
        }
        (16, cols * 16)
    };
    Some(offset.div_ceil(align) * align + size)
}

#[cfg(test)]
#[path = "preprocess_tests.rs"]
mod tests;
