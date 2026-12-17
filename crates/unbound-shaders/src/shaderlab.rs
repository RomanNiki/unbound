//! A reader for the parts of ShaderLab the renderer needs: a shader's name, its properties'
//! defaults, `Fallback`, and the passes of the SubShader the built-in render pipeline runs: each
//! one's render states (Blend, BlendOp, ZWrite, ZTest, Cull, ColorMask, Offset, Stencil, Tags),
//! its program (CG/HLSL, a surface shader's, or the fixed-function commands). State values may be
//! literals or `[_Property]` references, resolved per material.
pub use crate::fixed::{ColorValue, FixedFogMode, FixedFunction, LightingMaterial, TextureStage};
use std::{
    collections::HashMap,
    path::{Path, PathBuf},
};

/// Release-family ShaderLab selection rules (pass-exclusion, negative-LOD, and canonical tags),
/// selected by the compatibility profile (`unbound_compat::ShaderKeywordRules`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SelectionRules {
    /// Unity 6000.0 measured selection and pass-exclusion rules.
    Unity6000_0,
}

#[derive(Debug, Clone, PartialEq)]
enum Token {
    Word(String),
    Str(String),
    Num(f32),
    /// `[_Name]`
    Prop(String),
    Open,
    Close,
    LParen,
    RParen,
    Comma,
    Eq,
}

/// A program block's code (`CGPROGRAM` ... `ENDCG` and friends).
#[derive(Debug, Clone)]
struct Block {
    /// `CGINCLUDE`/`HLSLINCLUDE`: code for every program after it.
    include: bool,
    /// CG (`CGPROGRAM`, `CGINCLUDE`) rather than HLSL.
    cg: bool,
    /// `GLSLPROGRAM`: not compiled.
    glsl: bool,
    /// 1-based line number in the `.shader` file where this block's first code line starts.
    start_line: u32,
    code: String,
}

/// Placeholder words for program blocks in the stripped text.
const BLOCK_WORD: &str = "__unbound_block_";

const PROGRAM_OPEN: [&str; 5] = [
    "CGPROGRAM",
    "CGINCLUDE",
    "HLSLPROGRAM",
    "HLSLINCLUDE",
    "GLSLPROGRAM",
];
const PROGRAM_CLOSE: [&str; 3] = ["ENDCG", "ENDHLSL", "ENDGLSL"];

/// The first of `words` in `line` as a whole word (before a `//` comment when `code_only`):
/// its byte offset and the word.
fn find_word<'w>(line: &str, words: &[&'w str], code_only: bool) -> Option<(usize, &'w str)> {
    let end = if code_only {
        line.find("//").unwrap_or(line.len())
    } else {
        line.len()
    };
    let ident = |c: Option<char>| c.is_some_and(|c| c.is_ascii_alphanumeric() || c == '_');
    words
        .iter()
        .filter_map(|w| {
            let mut from = 0;
            while let Some(at) = line[from..end].find(w) {
                let at = from + at;
                if !ident(line[..at].chars().next_back())
                    && !ident(line[at + w.len()..].chars().next())
                {
                    return Some((at, *w));
                }
                from = at + w.len();
            }
            None
        })
        .min_by_key(|(at, _)| *at)
}

fn strip_blocks(source: &str) -> (String, Vec<Block>) {
    let mut out = String::with_capacity(source.len());
    let mut blocks: Vec<Block> = Vec::new();
    let mut in_program = false;
    let mut in_block_comment = false;

    for (line_idx, raw_line) in source.lines().enumerate() {
        let line_no = (line_idx + 1) as u32;
        let mut rest = raw_line;
        let mut opened_on_this_line = false;
        loop {
            if in_program {
                if rest.contains("END")
                    && let Some((at, close_kw)) = find_word(rest, &PROGRAM_CLOSE, false)
                {
                    let before = &rest[..at];
                    if !before.trim().is_empty()
                        && let Some(block) = blocks.last_mut()
                    {
                        if opened_on_this_line {
                            block.start_line = line_no;
                        }
                        block.code.push_str(before);
                        block.code.push('\n');
                    }
                    in_program = false;
                    opened_on_this_line = false;
                    rest = &rest[at + close_kw.len()..];
                    out.push(' ');
                    continue;
                }
                if let Some(block) = blocks.last_mut() {
                    if opened_on_this_line {
                        if !rest.trim().is_empty() {
                            block.start_line = line_no;
                            block.code.push_str(rest);
                            block.code.push('\n');
                        }
                    } else {
                        block.code.push_str(rest);
                        block.code.push('\n');
                    }
                }
                break;
            }

            let bytes = rest.as_bytes();
            let mut i = 0;
            let mut in_string = false;
            let mut opened: Option<(&'static str, usize)> = None;
            while i < bytes.len() {
                if in_block_comment {
                    if let Some(rel) = rest[i..].find("*/") {
                        in_block_comment = false;
                        out.push(' ');
                        i += rel + 2;
                    } else {
                        i = bytes.len();
                    }
                    continue;
                }
                let b = bytes[i];
                if in_string {
                    if let Some(rel) = rest[i..].find('"') {
                        out.push_str(&rest[i..i + rel + 1]);
                        in_string = false;
                        i += rel + 1;
                    } else {
                        out.push_str(&rest[i..]);
                        i = bytes.len();
                    }
                    continue;
                }
                if b == b'"' {
                    in_string = true;
                    out.push('"');
                    i += 1;
                    continue;
                }
                if i + 1 < bytes.len() && b == b'/' && bytes[i + 1] == b'/' {
                    break;
                }
                if i + 1 < bytes.len() && b == b'/' && bytes[i + 1] == b'*' {
                    in_block_comment = true;
                    i += 2;
                    continue;
                }
                if matches!(b, b'C' | b'H' | b'G') {
                    let prev_ident =
                        i > 0 && (bytes[i - 1].is_ascii_alphanumeric() || bytes[i - 1] == b'_');
                    if !prev_ident
                        && let Some(&kw) = PROGRAM_OPEN.iter().find(|&&kw| {
                            rest[i..].starts_with(kw)
                                && !bytes
                                    .get(i + kw.len())
                                    .is_some_and(|c| c.is_ascii_alphanumeric() || *c == b'_')
                        })
                    {
                        opened = Some((kw, i + kw.len()));
                        break;
                    }
                }
                let run_start = i;
                i += 1;
                while i < bytes.len() && !matches!(bytes[i], b'"' | b'/' | b'C' | b'H' | b'G') {
                    i += 1;
                }
                out.push_str(&rest[run_start..i]);
            }
            if let Some((kw, next_idx)) = opened {
                out.push_str(&format!(" {BLOCK_WORD}{} ", blocks.len()));
                blocks.push(Block {
                    include: kw.ends_with("INCLUDE"),
                    cg: kw.starts_with("CG"),
                    glsl: kw.starts_with("GLSL"),
                    start_line: line_no + 1,
                    code: String::new(),
                });
                in_program = true;
                opened_on_this_line = true;
                rest = &rest[next_idx..];
                continue;
            }
            break;
        }
        out.push('\n');
    }
    (out, blocks)
}

/// Keeps only uncommented `#pragma` lines from a program block so stripped ShaderLab files
/// preserve `#pragma surface`, `#pragma only_renderers`, `#pragma exclude_renderers`, and
/// stage pragmas without carrying full HLSL bodies on mobile.
fn pragma_lines_only(code: &str) -> String {
    let mut kept = String::new();
    let mut in_block_comment = false;
    for line in code.lines() {
        let mut s = line;
        if in_block_comment {
            if let Some(end) = s.find("*/") {
                in_block_comment = false;
                s = &s[end + 2..];
            } else {
                continue;
            }
        }
        // Strip `//` line comments before inspecting `/*` when `//` occurs earlier on the line,
        // so a comment like `// /*` does not enter block-comment mode and drop later pragmas.
        let line_comment = s.find("//");
        let block_start = s.find("/*");
        if let Some(lc) = line_comment
            && block_start.is_none_or(|bs| lc < bs)
        {
            s = &s[..lc];
        } else if let Some(start) = block_start {
            if let Some(end) = s[start + 2..].find("*/") {
                let before = s[..start].trim();
                let after = s[start + 2 + end + 2..]
                    .split("//")
                    .next()
                    .unwrap_or("")
                    .trim();
                if before.starts_with('#') || after.starts_with('#') {
                    let combined = format!("{before} {after}");
                    if let Some(rest) = combined.trim_start().strip_prefix('#')
                        && rest.trim_start().starts_with("pragma")
                    {
                        kept.push_str(combined.trim());
                        kept.push('\n');
                    }
                }
                continue;
            } else {
                in_block_comment = true;
                s = &s[..start];
            }
        }
        let code_part = s.split("//").next().unwrap_or("");
        let trimmed = code_part.trim();
        if let Some(rest) = trimmed.strip_prefix('#')
            && rest.trim_start().starts_with("pragma")
        {
            kept.push_str(trimmed);
            kept.push('\n');
        }
    }
    kept
}

/// Strips HLSL/CG program bodies from `source`, preserving all ShaderLab structure, render states,
/// tags, properties, and `#pragma` directives, and injecting `// __UNBOUND_PRECOMPILED__:<key>`
/// matching [`crate::bundle::program_key`] of each pass's full combined code.
pub(crate) fn strip_shaderlab_for_bundle(source: &str) -> String {
    let (stripped, blocks) = strip_blocks(source);
    if blocks.is_empty() {
        return stripped;
    }
    let mut out = String::with_capacity(stripped.len());
    let mut active_includes: Vec<(u32, usize)> = Vec::new();
    let mut depth = 0u32;
    let bytes = stripped.as_bytes();
    let mut i = 0usize;
    let mut in_string = false;

    while i < bytes.len() {
        if in_string {
            let ch = stripped[i..].chars().next().unwrap();
            out.push(ch);
            if ch == '"' {
                in_string = false;
            }
            i += ch.len_utf8();
            continue;
        }
        if bytes[i] == b'"' {
            in_string = true;
            out.push('"');
            i += 1;
            continue;
        }
        if bytes[i] == b'{' {
            depth = depth.saturating_add(1);
            out.push('{');
            i += 1;
            continue;
        }
        if bytes[i] == b'}' {
            active_includes.retain(|(d, _)| *d < depth);
            depth = depth.saturating_sub(1);
            out.push('}');
            i += 1;
            continue;
        }
        if stripped[i..].starts_with(BLOCK_WORD) {
            let num_start = i + BLOCK_WORD.len();
            let mut num_end = num_start;
            while num_end < bytes.len() && bytes[num_end].is_ascii_digit() {
                num_end += 1;
            }
            if let Ok(idx) = stripped[num_start..num_end].parse::<usize>()
                && let Some(block) = blocks.get(idx)
            {
                if block.glsl {
                    out.push_str("\nGLSLPROGRAM\nENDGLSL\n");
                } else if block.include {
                    active_includes.push((depth, idx));
                    let (open, close) = if block.cg {
                        ("CGINCLUDE", "ENDCG")
                    } else {
                        ("HLSLINCLUDE", "ENDHLSL")
                    };
                    out.push('\n');
                    out.push_str(open);
                    out.push('\n');
                    out.push_str(&pragma_lines_only(&block.code));
                    out.push_str(close);
                    out.push('\n');
                } else {
                    let mut combined = String::new();
                    for &(_, inc_idx) in &active_includes {
                        if blocks[inc_idx].cg == block.cg {
                            combined.push_str(&blocks[inc_idx].code);
                        }
                    }
                    combined.push_str(&block.code);
                    let key = crate::bundle::program_key(block.cg, &combined);
                    let (open, close) = if block.cg {
                        ("CGPROGRAM", "ENDCG")
                    } else {
                        ("HLSLPROGRAM", "ENDHLSL")
                    };
                    out.push('\n');
                    out.push_str(open);
                    out.push('\n');
                    out.push_str(&pragma_lines_only(&block.code));
                    out.push_str(crate::bundle::PRECOMPILED_MARKER);
                    out.push_str(&key);
                    out.push('\n');
                    out.push_str(close);
                    out.push('\n');
                }
                i = num_end;
                continue;
            }
        }
        let ch = stripped[i..].chars().next().unwrap();
        out.push(ch);
        i += ch.len_utf8();
    }
    out
}

fn tokenize_text(text: &str) -> Vec<Token> {
    let mut tokens = Vec::with_capacity((text.len() / 6).max(8));
    let bytes = text.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        let b = bytes[i];
        if b < 0x80 {
            match b {
                b if b.is_ascii_whitespace() => i += 1,
                b'{' => {
                    tokens.push(Token::Open);
                    i += 1;
                }
                b'}' => {
                    tokens.push(Token::Close);
                    i += 1;
                }
                b'(' => {
                    tokens.push(Token::LParen);
                    i += 1;
                }
                b')' => {
                    tokens.push(Token::RParen);
                    i += 1;
                }
                b',' => {
                    tokens.push(Token::Comma);
                    i += 1;
                }
                b'=' => {
                    tokens.push(Token::Eq);
                    i += 1;
                }
                b'"' => {
                    let start = i + 1;
                    let end = text[start..]
                        .find('"')
                        .map_or(bytes.len(), |rel| start + rel);
                    tokens.push(Token::Str(text[start..end].to_string()));
                    i = (end + 1).min(bytes.len());
                }
                b'[' => {
                    let start = i + 1;
                    let end = text[start..]
                        .find(']')
                        .map_or(bytes.len(), |rel| start + rel);
                    tokens.push(Token::Prop(text[start..end].trim().to_string()));
                    i = (end + 1).min(bytes.len());
                }
                b if b.is_ascii_digit() || matches!(b, b'-' | b'.' | b'+') => {
                    let start = i;
                    let mut j = i + 1;
                    while j < bytes.len()
                        && (bytes[j].is_ascii_alphanumeric()
                            || bytes[j] == b'.'
                            || bytes[j] == b'-')
                    {
                        j += 1;
                    }
                    let s = &text[start..j];
                    match s.parse::<f32>() {
                        Ok(n) => tokens.push(Token::Num(n)),
                        // `2D`, `3D`: property types.
                        Err(_) => tokens.push(Token::Word(s.to_string())),
                    }
                    i = j;
                }
                _ => {
                    let j = scan_word_end(text, i + 1);
                    tokens.push(Token::Word(text[i..j].to_string()));
                    i = j;
                }
            }
        } else {
            let ch = text[i..].chars().next().unwrap();
            if ch.is_whitespace() || ch == '\u{feff}' {
                i += ch.len_utf8();
                continue;
            }
            let j = scan_word_end(text, i + ch.len_utf8());
            tokens.push(Token::Word(text[i..j].to_string()));
            i = j;
        }
    }
    tokens
}

#[inline]
fn scan_word_end(text: &str, mut j: usize) -> usize {
    let bytes = text.as_bytes();
    while j < bytes.len() {
        let c = bytes[j];
        if c < 0x80 {
            if c.is_ascii_whitespace()
                || matches!(
                    c,
                    b'{' | b'}' | b'(' | b')' | b',' | b'=' | b'"' | b'[' | b']'
                )
            {
                break;
            }
            j += 1;
        } else {
            let ch = text[j..].chars().next().unwrap();
            if ch.is_whitespace() {
                break;
            }
            j += ch.len_utf8();
        }
    }
    j
}

/// A literal or a material property reference.
#[derive(Debug, Clone, PartialEq)]
pub enum Value {
    Word(String),
    Num(f32),
    Prop(String),
}

#[derive(Debug, Clone, PartialEq)]
pub enum PropertyDefault {
    Float(f32),
    Vector([f32; 4]),
    /// The default texture's name: `white`, `black`, `gray`, `bump`, `red`, ...
    Texture(String),
}

#[derive(Debug, Clone, Default, PartialEq)]
pub struct Stencil {
    pub reference: Option<Value>,
    /// Both faces' (`Comp`, `Pass`, `Fail`, `ZFail`).
    pub comp: Option<Value>,
    pub pass: Option<Value>,
    pub fail: Option<Value>,
    pub zfail: Option<Value>,
    /// One face's own (`CompFront`, ... and `CompBack`, ...): `[comp, pass, fail, zfail]`.
    pub front: [Option<Value>; 4],
    pub back: [Option<Value>; 4],
    pub read_mask: Option<Value>,
    pub write_mask: Option<Value>,
}

/// The render targets a pass can write (ShaderLab's target indices 0 to 7).
pub const MAX_TARGETS: usize = 8;

/// Render states as written; `None` keeps the enclosing (or Unity's default) state.
#[derive(Debug, Clone, Default, PartialEq)]
pub struct States {
    /// `Off` or `src dst [, src_alpha dst_alpha]`.
    pub blend: Option<Vec<Value>>,
    pub blend_op: Option<Vec<Value>>,
    pub zwrite: Option<Value>,
    pub ztest: Option<Value>,
    pub cull: Option<Value>,
    pub color_mask: Option<Value>,
    /// `ColorMask mask N` and `Blend N ...`: render target N's own states; the unindexed
    /// `ColorMask` and `Blend` are every target's.
    pub target_color_masks: [Option<Value>; MAX_TARGETS],
    pub target_blends: [Option<Vec<Value>>; MAX_TARGETS],
    pub stencil: Option<Stencil>,
    /// `Offset factor, units`.
    pub offset: Option<[Value; 2]>,
    /// `AlphaToMask On|Off` (or a property).
    pub alpha_to_mask: Option<Value>,
    /// `ZClip True|False` (or a property).
    pub zclip: Option<Value>,
    /// `Conservative True|False` (or a property).
    pub conservative: Option<Value>,
    /// `Fog { Mode ... }`, inherited across `Category`/`SubShader`/`Pass` and used by
    /// fixed-function keyword space and generated fixed-function programs
    /// (`tests/projects/fixedfunctionfog`).
    pub fog_mode: Option<Value>,
    pub tags: HashMap<String, String>,
    /// Fixed-function setup (used by passes without a program).
    pub fixed: FixedStates,
}

/// The fixed-function commands; SubShader-wide ones are inherited by its passes.
#[derive(Debug, Clone, Default, PartialEq)]
pub struct FixedStates {
    pub lighting: Option<bool>,
    pub material: Option<LightingMaterial>,
    pub separate_specular: Option<bool>,
    pub color_material: Option<String>,
    pub color: Option<ColorValue>,
    /// `AlphaTest Off` is `Some(None)`.
    pub alpha_test: Option<Option<(String, ColorValue)>>,
    pub bindings: Option<Vec<(String, String)>>,
    /// The pass's `SetTexture` stages.
    pub stages: Vec<TextureStage>,
}

impl States {
    /// `other` on top of `self`.
    fn overlay(&self, other: &States) -> States {
        let mut tags = self.tags.clone();
        tags.extend(other.tags.iter().map(|(k, v)| (k.clone(), v.clone())));
        let (a, b) = (&self.fixed, &other.fixed);
        States {
            blend: other.blend.clone().or_else(|| self.blend.clone()),
            blend_op: other.blend_op.clone().or_else(|| self.blend_op.clone()),
            zwrite: other.zwrite.clone().or_else(|| self.zwrite.clone()),
            ztest: other.ztest.clone().or_else(|| self.ztest.clone()),
            cull: other.cull.clone().or_else(|| self.cull.clone()),
            color_mask: other.color_mask.clone().or_else(|| self.color_mask.clone()),
            target_color_masks: std::array::from_fn(|i| {
                other.target_color_masks[i]
                    .clone()
                    .or_else(|| self.target_color_masks[i].clone())
            }),
            target_blends: std::array::from_fn(|i| {
                other.target_blends[i]
                    .clone()
                    .or_else(|| self.target_blends[i].clone())
            }),
            stencil: other.stencil.clone().or_else(|| self.stencil.clone()),
            offset: other.offset.clone().or_else(|| self.offset.clone()),
            alpha_to_mask: other
                .alpha_to_mask
                .clone()
                .or_else(|| self.alpha_to_mask.clone()),
            zclip: other.zclip.clone().or_else(|| self.zclip.clone()),
            conservative: other
                .conservative
                .clone()
                .or_else(|| self.conservative.clone()),
            fog_mode: other.fog_mode.clone().or_else(|| self.fog_mode.clone()),
            tags,
            fixed: FixedStates {
                lighting: b.lighting.or(a.lighting),
                material: b.material.clone().or_else(|| a.material.clone()),
                separate_specular: b.separate_specular.or(a.separate_specular),
                color_material: b
                    .color_material
                    .clone()
                    .or_else(|| a.color_material.clone()),
                color: b.color.clone().or_else(|| a.color.clone()),
                alpha_test: b.alpha_test.clone().or_else(|| a.alpha_test.clone()),
                bindings: b.bindings.clone().or_else(|| a.bindings.clone()),
                stages: if b.stages.is_empty() {
                    a.stages.clone()
                } else {
                    b.stages.clone()
                },
            },
        }
    }

    /// Parsed fixed-function `Fog { Mode ... }` value (`None` only for an unrecognized token).
    pub fn fixed_fog_mode(&self) -> Option<FixedFogMode> {
        match &self.fog_mode {
            None => Some(FixedFogMode::Global),
            Some(Value::Word(w)) => {
                if w.eq_ignore_ascii_case("Global") {
                    Some(FixedFogMode::Global)
                } else if w.eq_ignore_ascii_case("Off") {
                    Some(FixedFogMode::Off)
                } else if w.eq_ignore_ascii_case("Linear") {
                    Some(FixedFogMode::Linear)
                } else if w.eq_ignore_ascii_case("Exp") {
                    Some(FixedFogMode::Exp)
                } else if w.eq_ignore_ascii_case("Exp2") {
                    Some(FixedFogMode::Exp2)
                } else {
                    None
                }
            }
            Some(_) => None,
        }
    }

    /// The fixed-function program these states describe.
    pub fn fixed_function(&self) -> FixedFunction {
        let f = &self.fixed;
        FixedFunction {
            lighting: f.lighting.unwrap_or(false),
            material: f.material.clone().unwrap_or_default(),
            separate_specular: f.separate_specular.unwrap_or(false),
            color_material: f.color_material.clone(),
            color: f.color.clone(),
            alpha_test: f.alpha_test.clone().flatten(),
            stages: f.stages.clone(),
            bindings: f.bindings.clone().unwrap_or_default(),
            fog_mode: self.fixed_fog_mode().unwrap_or(FixedFogMode::Global),
        }
    }
}

#[derive(Debug, Clone, Default)]
pub struct PassInfo {
    /// `Name "..."` (empty when unnamed).
    pub name: String,
    /// The SubShader's states with the pass's on top.
    pub states: States,
    /// The pass's own tags (`Shader.FindPassTagValue`), without the SubShader's.
    pub own_tags: HashMap<String, String>,
    /// `UsePass "Shader/PASS"`: the pass is that one (resolved by [`ShaderIndex`]).
    pub use_pass: Option<String>,
    /// The pass's program (with the include blocks before it), when it has a CG or HLSL one;
    /// passes without one are fixed-function.
    pub program: Option<PassProgram>,
    /// A `GrabPass`: the texture it grabs into (`_GrabTexture` when it names none, grabbed
    /// for every object; a named one once a frame).
    pub grab: Option<String>,
    /// A `GLSLPROGRAM` pass (not compiled).
    pub glsl: bool,
}

/// A pass's program code.
#[derive(Debug, Clone, PartialEq)]
pub struct PassProgram {
    /// The `CGINCLUDE`/`HLSLINCLUDE` blocks in scope, then the program.
    pub code: String,
    /// `CGPROGRAM` (rather than `HLSLPROGRAM`).
    pub cg: bool,
    /// The `.shader` file it is in (a `UsePass` takes another shader's).
    pub file: PathBuf,
    /// A surface shader's program (Unity generates the pass from it).
    pub surface: bool,
    /// 1-based line number in the `.shader` file where this pass's program block starts
    /// (after any `CGINCLUDE`/`HLSLINCLUDE` prefix lines).
    pub start_line: u32,
    /// Number of lines prepended from `CGINCLUDE`/`HLSLINCLUDE` blocks before the pass body.
    pub include_lines: u32,
}

/// A program stage beside vertex and fragment that Unbound's renderer does not run.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum ProgramStage {
    /// `#pragma geometry` (Unity adds `#pragma require geometry`).
    Geometry,
    /// `#pragma hull` (Unity adds `#pragma require tessellation`).
    Hull,
    /// `#pragma domain` (Unity adds `#pragma require tessellation`).
    Domain,
}

impl ProgramStage {
    /// The pragma that declares it.
    pub fn pragma(self) -> &'static str {
        match self {
            Self::Geometry => "geometry",
            Self::Hull => "hull",
            Self::Domain => "domain",
        }
    }

    /// Whether the Editor's device runs the stage (None: not measured).
    pub fn editor_runs(self, device: unbound_graphics::GraphicsDevice) -> Option<bool> {
        match self {
            Self::Geometry => device.editor_runs_geometry_stages(),
            Self::Hull | Self::Domain => device.editor_runs_tessellation_stages(),
        }
    }
}

/// How a pass takes part in built-in forward rendering, by its `LightMode` tag.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LightMode {
    /// No tag, or `Always`.
    Always,
    ForwardBase,
    ForwardAdd,
    /// `Vertex` (legacy vertex lit): drawn when the SubShader has no forward passes.
    Vertex,
    /// Shadow casters, deferred, meta, lightmapped vertex lit, ...: not drawn.
    Other,
}

impl PassInfo {
    /// A generated pass with a stable public index whose program is not implemented yet.
    pub fn unsupported_surface_pass(&self) -> bool {
        self.program.as_ref().is_some_and(|p| p.surface)
            && !matches!(
                self.light_mode(),
                LightMode::ForwardBase | LightMode::ForwardAdd
            )
            && !self.states.tags.get("LightMode").is_some_and(|tag| {
                tag.eq_ignore_ascii_case("ShadowCaster")
                    || tag.eq_ignore_ascii_case("Deferred")
                    || tag.eq_ignore_ascii_case("Meta")
                    || tag.eq_ignore_ascii_case("MotionVectors")
            })
    }

    /// Whether the pass runs on the device its programs call `renderer` (`glcore`, `vulkan`,
    /// `metal`): not when a `#pragma exclude_renderers` of its program (include blocks in scope
    /// too) names it, or an `only_renderers` does not. Unity drops such a pass from its SubShader
    /// (Unity 6000.0.71f1 on OpenGL Core, tests/projects/speedtree9urp: the shader graph's GBuffer
    /// pass, `exclude_renderers gles3 glcore`, is not among the shader's passes). A pass without a
    /// program of its own (fixed-function, `UsePass`, `GrabPass`) and the pragmas of an
    /// `#include_with_pragmas` file (not read) leave it running. Unmeasured, Unbound's reading:
    /// a pragma inside a `/* */` comment counts, and every `only_renderers` line must name the
    /// device.
    pub fn runs_on(&self, renderer: &str) -> bool {
        let Some(program) = &self.program else {
            return true;
        };
        program.code.lines().all(|line| {
            let Some(rest) = line.trim_start().strip_prefix('#') else {
                return true;
            };
            let Some(rest) = rest.trim_start().strip_prefix("pragma") else {
                return true;
            };
            if !rest.starts_with(char::is_whitespace) {
                return true;
            }
            let mut words = rest.split_whitespace();
            let kind = words.next();
            let mut names = words.take_while(|w| !w.starts_with("//"));
            match kind {
                Some("exclude_renderers") => !names.any(|w| w == renderer),
                Some("only_renderers") => names.any(|w| w == renderer),
                _ => true,
            }
        })
    }

    /// The geometry and tessellation stages the pass's program declares (`#pragma geometry`,
    /// `#pragma hull`, `#pragma domain`) that Unbound's renderer for `renderer` does not run, in
    /// order of their first pragma. OpenGL Core (`glcore`) and Vulkan (`vulkan`) run all three;
    /// Metal (`metal`) does not.
    pub fn unsupported_stages_for(&self, renderer: &str) -> Vec<ProgramStage> {
        if matches!(renderer, "glcore" | "vulkan") {
            return Vec::new();
        }
        self.unsupported_stages()
    }

    /// The geometry and tessellation stages the pass's program declares (`#pragma geometry`,
    /// `#pragma hull`, `#pragma domain`), in order of their first pragma.
    pub fn unsupported_stages(&self) -> Vec<ProgramStage> {
        let mut stages = Vec::new();
        let Some(program) = &self.program else {
            return stages;
        };
        for line in program.code.lines() {
            let Some(rest) = line.trim_start().strip_prefix('#') else {
                continue;
            };
            let Some(rest) = rest.trim_start().strip_prefix("pragma") else {
                continue;
            };
            if !rest.starts_with(char::is_whitespace) {
                continue;
            }
            let stage = match rest.split_whitespace().next() {
                Some("geometry") => ProgramStage::Geometry,
                Some("hull") => ProgramStage::Hull,
                Some("domain") => ProgramStage::Domain,
                _ => continue,
            };
            if !stages.contains(&stage) {
                stages.push(stage);
            }
        }
        stages
    }

    pub fn light_mode(&self) -> LightMode {
        match self.states.tags.get("LightMode") {
            None => {
                let name = self
                    .use_pass
                    .as_deref()
                    .unwrap_or(&self.name)
                    .to_ascii_uppercase();
                if name.ends_with("CASTER") || name.ends_with("META") {
                    LightMode::Other
                } else {
                    LightMode::Always
                }
            }
            Some(mode) => match mode.to_ascii_lowercase().as_str() {
                "always" | "" => LightMode::Always,
                "forwardbase" => LightMode::ForwardBase,
                "forwardadd" => LightMode::ForwardAdd,
                "vertex" => LightMode::Vertex,
                _ => LightMode::Other,
            },
        }
    }
}

/// How excluding a pass (by `#pragma only_renderers` / `exclude_renderers`) affects the rest of
/// its SubShader, matching the Unity 6000.0.71f1 Editor (tests/projects/shadersubselection
/// `excluded.Mixed*`). Scoped to the combinations measured in that fixture.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum PassDropRule {
    /// Untagged (no `LightMode` tag on the pass or enclosing SubShader) or VertexLit (`Vertex`,
    /// `VertexLM`, `VertexLMRGBM`): excluding this pass rejects the entire SubShader
    /// (`MixedUntagged`, `MixedVertex`, `MixedVertexLM`, `MixedVertexLMRGBM`).
    RejectSubShader,
    /// Measured built-in `LightMode`: excluding this pass also drops remaining passes sharing the
    /// same `mode` bit or the same render `path` bit (`ForwardBase`/`ForwardAdd` in `MixedForward`;
    /// same-mode siblings for `ShadowCaster`, `Always`, `Deferred`, `Meta`, `MotionVectors`,
    /// `PrepassBase`, `PrepassFinal` in `MixedShadow*`/`MixedAlways`/`MixedDeferred`/`MixedMeta`/
    /// `MixedMotionVectors`/`MixedPrepass*`).
    DropModeAndPath { mode: u16, path: u8 },
    /// Custom/SRP `LightMode` (including `SRPDefaultUnlit` or empty `""`): excluding this pass
    /// drops only that pass (`MixedSrp`, `MixedSrpDefaultUnlit`).
    DropPassOnly,
}

fn pass_light_mode(pass: &PassInfo) -> Option<&str> {
    // Unity inherits a SubShader's `LightMode` tag into untagged passes during exclusion
    // classification (tests/projects/shadersubselection `excluded.MixedSubTagConflict`).
    pass.states
        .tags
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case("LightMode"))
        .map(|(_, v)| v.as_str())
}

fn pass_drop_rule(pass: &PassInfo) -> PassDropRule {
    pass_drop_rule_for_mode(pass_light_mode(pass))
}

fn pass_drop_rule_for_mode(mode: Option<&str>) -> PassDropRule {
    let Some(mode) = mode else {
        return PassDropRule::RejectSubShader;
    };
    if mode.eq_ignore_ascii_case("Vertex")
        || mode.eq_ignore_ascii_case("VertexLM")
        || mode.eq_ignore_ascii_case("VertexLMRGBM")
    {
        PassDropRule::RejectSubShader
    } else if mode.eq_ignore_ascii_case("ForwardBase") {
        PassDropRule::DropModeAndPath {
            mode: 1 << 0,
            path: 1 << 0,
        }
    } else if mode.eq_ignore_ascii_case("ForwardAdd") {
        PassDropRule::DropModeAndPath {
            mode: 1 << 1,
            path: 1 << 0,
        }
    } else if mode.eq_ignore_ascii_case("ShadowCaster") {
        PassDropRule::DropModeAndPath {
            mode: 1 << 2,
            path: 0,
        }
    } else if mode.eq_ignore_ascii_case("Always") {
        PassDropRule::DropModeAndPath {
            mode: 1 << 3,
            path: 0,
        }
    } else if mode.eq_ignore_ascii_case("Deferred") {
        PassDropRule::DropModeAndPath {
            mode: 1 << 4,
            path: 0,
        }
    } else if mode.eq_ignore_ascii_case("Meta") {
        PassDropRule::DropModeAndPath {
            mode: 1 << 5,
            path: 0,
        }
    } else if mode.eq_ignore_ascii_case("MotionVectors") {
        PassDropRule::DropModeAndPath {
            mode: 1 << 6,
            path: 0,
        }
    } else if mode.eq_ignore_ascii_case("PrepassBase") {
        PassDropRule::DropModeAndPath {
            mode: 1 << 7,
            path: 0,
        }
    } else if mode.eq_ignore_ascii_case("PrepassFinal") {
        PassDropRule::DropModeAndPath {
            mode: 1 << 8,
            path: 0,
        }
    } else {
        PassDropRule::DropPassOnly
    }
}

/// Whether a runnable pass with the given effective `LightMode` tag (`None` if untagged) is
/// dropped as a sibling of any device-excluded pass in `dropped` under Unity 6000.0 rules
/// (shared between `UsePass` resolution in rendering and declaration queries).
pub fn pass_dropped_by_excluded_siblings(dropped: &[PassInfo], light_mode: Option<&str>) -> bool {
    let mut reject_all = false;
    let mut dropped_modes: u16 = 0;
    let mut dropped_paths: u8 = 0;
    for pass in dropped {
        if pass.use_pass.is_some() {
            continue;
        }
        match pass_drop_rule(pass) {
            PassDropRule::RejectSubShader => reject_all = true,
            PassDropRule::DropModeAndPath { mode, path } => {
                dropped_modes |= mode;
                dropped_paths |= path;
            }
            PassDropRule::DropPassOnly => {}
        }
    }
    if reject_all {
        return true;
    }
    if dropped_modes == 0 && dropped_paths == 0 {
        return false;
    }
    match pass_drop_rule_for_mode(light_mode) {
        PassDropRule::DropModeAndPath { mode, path } => {
            (mode & dropped_modes) != 0 || (path & dropped_paths) != 0
        }
        _ => false,
    }
}

/// How a SubShader is picked besides the render pipeline: a maximum LOD (`Shader.maximumLOD`,
/// `Shader.globalMaximumLOD`) or a replacement tag. The managed side names such a selection by
/// suffixes of the shader's name: `Name|lod=200`, `Name|tag=RenderType=Opaque`.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct Selection {
    pub max_lod: Option<i32>,
    pub tag: Option<(String, String)>,
    /// The Vertex Lit rendering path's pick (`Name|vertexlit`): the first SubShader with a pass
    /// it draws (`Vertex` or untagged), else the fallback's.
    pub vertex_lit: bool,
}

impl Selection {
    /// Splits `Name|lod=N|tag=K=V` into the shader's name and the selection. The suffixes are
    /// read from the end, and what is none of them belongs to the name: a shader's own name may
    /// hold the separator (a Visual Effect Graph output's does, `…/Output Particle|Unlit Quad`).
    /// So a part that is no suffix (`A|junk|lod=5`, `A|tag=K`, a trailing `A|`) ends the
    /// reading and stays in the name with what precedes it, and a tag's value cannot hold the
    /// separator (`A|tag=K=a|b` is a name: no tag the pipelines replace by has one).
    pub fn parse(name: &str) -> (&str, Selection) {
        let mut base = name;
        let mut selection = Selection::default();
        while let Some((head, part)) = base.rsplit_once('|') {
            if let Some(lod) = part.strip_prefix("lod=") {
                // Of two, the last one written counts.
                selection.max_lod.get_or_insert(
                    lod.parse::<i64>()
                        .unwrap_or(0)
                        .clamp(i32::MIN as i64, i32::MAX as i64) as i32,
                );
            } else if let Some(tag) = part.strip_prefix("tag=")
                && let Some((key, value)) = tag.split_once('=')
            {
                selection
                    .tag
                    .get_or_insert_with(|| (key.to_string(), value.to_string()));
            } else if part == "vertexlit" {
                selection.vertex_lit = true;
            } else {
                break;
            }
            base = head;
        }
        (base, selection)
    }

    /// The suffix a fallback shader is looked up with: the same maximum LOD (a replacement does
    /// not fall back).
    pub fn fallback_suffix(&self) -> Option<String> {
        if self.tag.is_some() {
            return None;
        }
        let mut suffix = match self.max_lod {
            Some(lod) => format!("|lod={lod}"),
            None => String::new(),
        };
        if self.vertex_lit {
            suffix.push_str("|vertexlit");
        }
        Some(suffix)
    }
}

#[derive(Debug, Clone, Default)]
pub struct ShaderLab {
    pub name: String,
    pub properties: Vec<(String, PropertyDefault)>,
    /// Every pass of the SubShader the active render pipeline uses ([`ShaderLab::select`]; the
    /// built-in one's when parsed); surface shaders: their generated forward pass.
    pub passes: Vec<PassInfo>,
    /// Device-excluded passes of the selected SubShader (used when expanding `UsePass` entries
    /// under Unity 6000.0 sibling-exclusion rules).
    pub(crate) selected_dropped: Vec<PassInfo>,
    /// That SubShader's tags.
    pub tags: HashMap<String, String>,
    /// Whether a SubShader was found for the render pipeline.
    pub has_subshader: bool,
    /// Every SubShader, in order.
    pub subshaders: Vec<SubShader>,
    /// `Fallback "Name"`.
    pub fallback: Option<String>,
    /// `Dependency "Name" = "Shader"` lines (terrain shaders' add pass and base map shaders).
    pub dependencies: Vec<(String, String)>,
    /// Properties whose defaults convert to linear: non-HDR Color, or `[Gamma]`.
    pub colors: std::collections::HashSet<String>,
    /// Float and color properties marked `[Gamma]`.
    pub gamma: std::collections::HashSet<String>,
    /// The `.shader` file.
    pub path: PathBuf,
    /// Whether this shader uses the Unity 6000.0 measured SubShader selection and pass-exclusion
    /// rules ([`SelectionRules`]). Unmeasured release families
    /// retain the earlier unmeasured behavior.
    pub measured_selection: bool,
}

impl ShaderLab {
    pub fn property(&self, name: &str) -> Option<&PropertyDefault> {
        self.properties
            .iter()
            .find(|(n, _)| n == name)
            .map(|(_, v)| v)
    }

    /// Picks the SubShader a render pipeline runs: the first that runs under the pipeline's tag
    /// (`Shader.globalRenderPipeline`, [`runs_under`]); the built-in pipeline (empty tag) runs
    /// only untagged ones.
    pub fn select(&mut self, pipeline: &str) {
        self.select_with(pipeline, &Selection::default());
    }

    /// [`ShaderLab::select`] under a maximum LOD (SubShaders above it are skipped) or for a
    /// replacement tag (the first SubShader whose tag has the value; none: no SubShader).
    pub fn select_with(&mut self, pipeline: &str, selection: &Selection) {
        // The screen-space shadow collector's SubShaders, one per filter (`ShadowmapFilter`), are
        // all available, as passes in order: the engine picks hard or soft by pass.
        if self.shadow_collector() {
            self.has_subshader = true;
            self.tags = self.subshaders[0].tags.clone();
            self.passes = self
                .subshaders
                .iter()
                .flat_map(|sub| sub.passes.clone())
                .collect();
            self.selected_dropped.clear();
            return;
        }
        match self.renderer_pick(pipeline, selection) {
            Some(i) => {
                let sub = &self.subshaders[i];
                self.has_subshader = true;
                self.tags = sub.tags.clone();
                self.passes = sub.passes.clone();
                self.selected_dropped = sub.dropped.clone();
            }
            None => {
                self.has_subshader = false;
                self.tags = HashMap::new();
                self.passes = Vec::new();
                self.selected_dropped.clear();
            }
        }
    }

    /// The screen-space shadow collector: every SubShader is one filter (`ShadowmapFilter`).
    fn shadow_collector(&self) -> bool {
        !self.subshaders.is_empty()
            && self
                .subshaders
                .iter()
                .all(|sub| sub.tags.contains_key("ShadowmapFilter"))
    }

    /// Whether a SubShader is one the selection may pick, whatever its stages.
    fn matches(&self, sub: &SubShader, pipeline: &str, selection: &Selection) -> bool {
        let runs = runs_under(sub.tags.get("RenderPipeline").map(String::as_str), pipeline);
        let vertex_lit = !selection.vertex_lit
            || sub
                .passes
                .iter()
                .any(|p| matches!(p.light_mode(), LightMode::Vertex | LightMode::Always));
        runs && vertex_lit
            && !sub.unsupported
            && selection.max_lod.is_none_or(|max| {
                if self.measured_selection {
                    (sub.lod as i64) <= (max as i64)
                } else {
                    sub.lod <= max.max(0) as u32
                }
            })
            && selection
                .tag
                .as_ref()
                .is_none_or(|(key, value)| sub.tags.get(key).is_some_and(|v| v == value))
    }

    /// The SubShader the renderer draws: the first matching one whose passes use only the stages
    /// it runs (vertex/fragment), else the first matching one (its working passes still draw and
    /// its geometry/tessellation passes fail loudly when compiled, rather than silently taking
    /// the Fallback).
    fn renderer_pick(&self, pipeline: &str, selection: &Selection) -> Option<usize> {
        let matching = || {
            self.subshaders
                .iter()
                .enumerate()
                .filter(|(_, sub)| self.matches(sub, pipeline, selection))
        };
        matching()
            .find(|(_, sub)| !sub.uses_unsupported_stage())
            .or_else(|| matching().next())
            .map(|(i, _)| i)
    }

    /// Where the renderer's SubShader ([`ShaderLab::select_with`]) is not the one the Editor's
    /// `device` draws, or where that is not measured: the Editor draws the first matching
    /// SubShader its device runs (Unity adds `#pragma require geometry` for a geometry stage and
    /// `tessellation` for hull/domain ones and runs a program only where the device supports what
    /// it requires; with none, the Fallback), while the renderer passes over SubShaders with
    /// stages it does not run. Where it is not measured whether the device runs a SubShader's
    /// stage, both of the Editor's possible picks are given (it draws that SubShader, or passes
    /// over it), even where one is the renderer's. None where both pick the same, measured.
    pub fn substitution(
        &self,
        pipeline: &str,
        selection: &Selection,
        device: unbound_graphics::GraphicsDevice,
    ) -> Option<Substitution> {
        self.substitution_with(pipeline, selection, &|stage| stage.editor_runs(device))
    }

    /// [`ShaderLab::substitution`] on a device that runs each stage as `runs_stage` says.
    fn substitution_with(
        &self,
        pipeline: &str,
        selection: &Selection,
        runs_stage: &dyn Fn(ProgramStage) -> Option<bool>,
    ) -> Option<Substitution> {
        if self.shadow_collector() {
            return None;
        }
        let drawn = self.renderer_pick(pipeline, selection);
        // The Editor's pick where it draws each SubShader whose stages it is not measured to run
        // (`runs`), and where it passes over each.
        let pick = |runs: &dyn Fn(Option<bool>) -> bool| {
            self.subshaders
                .iter()
                .enumerate()
                .find(|(_, sub)| {
                    self.matches(sub, pipeline, selection) && runs(sub.editor_runs(runs_stage))
                })
                .map(|(i, _)| i)
        };
        let drawing = pick(&|runs| runs != Some(false));
        let passing = pick(&|runs| runs == Some(true));
        if drawing != passing {
            // `drawing` is a SubShader whose stages are not all measured.
            let i = drawing?;
            return Some(Substitution {
                drawn,
                editor: drawing,
                passed_over: Some(passing),
                subshader: i,
                stage: self.subshaders[i].deciding_stage(runs_stage)?,
            });
        }
        if drawing == drawn {
            return None;
        }
        // The SubShader with the stage: the Editor's when the renderer passes over it, else the
        // renderer's, which the Editor passes over.
        let i = match (drawing, drawn) {
            (Some(e), Some(d)) => e.min(d),
            (Some(e), None) => e,
            (None, d) => d?,
        };
        Some(Substitution {
            drawn,
            editor: drawing,
            passed_over: None,
            subshader: i,
            stage: self.subshaders[i].deciding_stage(runs_stage)?,
        })
    }

    /// The first pass any SubShader declares by this name (compared case-insensitively), one the
    /// device does not run included.
    pub fn declared_pass(&self, name: &str) -> Option<&PassInfo> {
        self.subshaders
            .iter()
            .flat_map(|s| s.declared.iter())
            .find(|p| p.name.eq_ignore_ascii_case(name))
    }

    /// The first pass by this name (compared case-insensitively) in a device-supported SubShader,
    /// matching Unity's `UsePass` lookup (searches supported SubShaders in order for the first one
    /// containing the named pass).
    pub fn supported_pass(&self, name: &str) -> Option<&PassInfo> {
        self.subshaders
            .iter()
            .filter(|s| !s.unsupported)
            .flat_map(|s| s.passes.iter())
            .find(|p| p.name.eq_ignore_ascii_case(name))
    }

    /// Whether a pass by this name (compared case-insensitively) is one the device does not run
    /// and no SubShader runs one by the name.
    pub fn drops_pass(&self, name: &str) -> bool {
        let named = |p: &PassInfo| p.name.eq_ignore_ascii_case(name);
        self.subshaders.iter().any(|s| s.dropped.iter().any(named))
            && !self.subshaders.iter().any(|s| s.passes.iter().any(named))
    }

    /// The pass a renderer list draws for a `LightMode` tag: the first whose tag it is (an
    /// untagged pass is `SRPDefaultUnlit`).
    pub fn tagged_pass(&self, light_mode: &str) -> Option<usize> {
        self.passes.iter().position(|p| {
            if p.unsupported_surface_pass() {
                return false;
            }
            if p.grab.is_some() {
                return false;
            }
            match p.states.tags.get("LightMode") {
                Some(tag) => tag == light_mode,
                None => light_mode == "SRPDefaultUnlit",
            }
        })
    }

    pub fn parse(source: &str) -> Option<ShaderLab> {
        Self::parse_file(source, Path::new(""))
    }

    /// Parses the shader in `path` (whose programs' includes resolve from its directory) for the
    /// run's graphics device.
    pub fn parse_file(source: &str, path: &Path) -> Option<ShaderLab> {
        Self::parse_file_for(
            source,
            path,
            unbound_graphics::current_device().pragma_renderer(),
        )
    }

    /// [`ShaderLab::parse_file`] for the device whose renderer pragma name is `renderer`.
    pub fn parse_file_for(source: &str, path: &Path, renderer: &str) -> Option<ShaderLab> {
        Self::parse_file_for_rules(source, path, renderer, Some(SelectionRules::Unity6000_0))
    }

    /// [`ShaderLab::parse_file_for`] gated by `rules` ([`SelectionRules`]):
    /// measured families apply the 6000.0 pass-exclusion and negative-LOD rules; `None` keeps the
    /// prior unmeasured behavior.
    pub fn parse_file_for_rules(
        source: &str,
        path: &Path,
        renderer: &str,
        rules: Option<SelectionRules>,
    ) -> Option<ShaderLab> {
        let measured_selection = rules.is_some();
        let (text, blocks) = strip_blocks(source);
        let tokens = tokenize_text(&text);
        let mut p = Parser {
            t: &tokens,
            i: 0,
            blocks: &blocks,
            includes: Vec::new(),
            path,
            renderer,
            measured_selection,
        };
        // `Shader "Name" {` (case-insensitive, as Unity's ShaderLab reads keywords)
        loop {
            match p.next()? {
                Token::Word(w) if w.eq_ignore_ascii_case("Shader") => break,
                _ => continue,
            }
        }
        let Token::Str(name) = p.next()? else {
            return None;
        };
        if p.next()? != Token::Open {
            return None;
        }
        let mut shader = ShaderLab {
            name,
            path: path.to_path_buf(),
            measured_selection,
            ..Default::default()
        };
        p.body(&mut shader, &States::default());
        Some(shader)
    }

    /// Validates ShaderLab structure and returns `(1-based line, message)` syntax errors
    /// (such as missing `Shader` header, unclosed blocks/braces, or unknown directives inside
    /// `Shader`/`Category`/`SubShader`/`Pass` blocks).
    pub fn syntax_errors(source: &str) -> Vec<(u32, String)> {
        let mut tokens: Vec<(Token, u32)> = Vec::new();
        let mut blocks: Vec<Block> = Vec::new();
        let mut in_program: Option<(&'static str, u32)> = None;
        let mut in_block_comment = false;
        let mut last_line = 1u32;

        for (idx, raw_line) in source.lines().enumerate() {
            let line_no = (idx + 1) as u32;
            last_line = line_no;
            let mut rest = raw_line;
            let mut opened_on_this_line = false;
            loop {
                if let Some((_kw, _start)) = in_program {
                    if let Some((at, close_kw)) = find_word(rest, &PROGRAM_CLOSE, false) {
                        let before = &rest[..at];
                        if !before.trim().is_empty()
                            && let Some(block) = blocks.last_mut()
                        {
                            block.code.push_str(before);
                            block.code.push('\n');
                        }
                        in_program = None;
                        opened_on_this_line = false;
                        rest = &rest[at + close_kw.len()..];
                        continue;
                    }
                    if let Some(block) = blocks.last_mut()
                        && (!opened_on_this_line || !rest.trim().is_empty())
                    {
                        block.code.push_str(rest);
                        block.code.push('\n');
                    }
                    break;
                }
                // Strip comments outside program blocks and split on program openings.
                let mut code_buf = String::new();
                let mut opened: Option<(&'static str, usize)> = None;
                let bytes = rest.as_bytes();
                let mut i = 0;
                let mut in_str = false;
                while i < bytes.len() {
                    if in_block_comment {
                        if i + 1 < bytes.len() && bytes[i] == b'*' && bytes[i + 1] == b'/' {
                            in_block_comment = false;
                            code_buf.push(' ');
                            i += 2;
                        } else {
                            i += 1;
                        }
                        continue;
                    }
                    let b = bytes[i];
                    if in_str {
                        let ch = rest[i..].chars().next().unwrap();
                        code_buf.push(ch);
                        if b == b'"' {
                            in_str = false;
                        }
                        i += ch.len_utf8();
                        continue;
                    }
                    if b == b'"' {
                        in_str = true;
                        code_buf.push('"');
                        i += 1;
                        continue;
                    }
                    if i + 1 < bytes.len() && b == b'/' && bytes[i + 1] == b'/' {
                        break;
                    }
                    if i + 1 < bytes.len() && b == b'/' && bytes[i + 1] == b'*' {
                        in_block_comment = true;
                        i += 2;
                        continue;
                    }
                    // Check if a program opening keyword starts right here as a whole word.
                    let prev_ident =
                        i > 0 && (bytes[i - 1].is_ascii_alphanumeric() || bytes[i - 1] == b'_');
                    if !prev_ident {
                        if let Some(&kw) = PROGRAM_OPEN.iter().find(|&&kw| {
                            rest[i..].starts_with(kw)
                                && !rest
                                    .as_bytes()
                                    .get(i + kw.len())
                                    .is_some_and(|c| c.is_ascii_alphanumeric() || *c == b'_')
                        }) {
                            opened = Some((kw, i + kw.len()));
                            break;
                        }
                    }
                    let ch = rest[i..].chars().next().unwrap();
                    code_buf.push(ch);
                    i += ch.len_utf8();
                }
                for tok in tokenize_text(&code_buf) {
                    tokens.push((tok, line_no));
                }
                if let Some((kw, next_idx)) = opened {
                    let block_idx = blocks.len();
                    blocks.push(Block {
                        include: kw.ends_with("INCLUDE"),
                        cg: kw.starts_with("CG"),
                        glsl: kw.starts_with("GLSL"),
                        start_line: line_no + 1,
                        code: String::new(),
                    });
                    tokens.push((Token::Word(format!("{BLOCK_WORD}{block_idx}")), line_no));
                    in_program = Some((kw, line_no));
                    opened_on_this_line = true;
                    rest = &rest[next_idx..];
                    continue;
                }
                break;
            }
        }

        if let Some((kw, start_line)) = in_program {
            return vec![(start_line, format!("Parse error: unclosed {kw} block"))];
        }

        struct SyntaxChecker<'a> {
            t: &'a [(Token, u32)],
            blocks: &'a [Block],
            includes: Vec<usize>,
            i: usize,
            errors: Vec<(u32, String)>,
            last_line: u32,
        }

        impl<'a> SyntaxChecker<'a> {
            fn peek(&self) -> Option<&'a (Token, u32)> {
                self.t.get(self.i)
            }
            fn next(&mut self) -> Option<&'a (Token, u32)> {
                let x = self.t.get(self.i);
                if x.is_some() {
                    self.i += 1;
                }
                x
            }
            fn skip_balanced_braces(&mut self) -> bool {
                match self.next() {
                    Some((Token::Open, open_line)) => {
                        let open_line = *open_line;
                        let mut depth = 1usize;
                        while let Some((tok, _)) = self.next() {
                            match tok {
                                Token::Open => depth += 1,
                                Token::Close => {
                                    depth -= 1;
                                    if depth == 0 {
                                        return true;
                                    }
                                }
                                _ => {}
                            }
                        }
                        self.errors
                            .push((open_line, "Parse error: unclosed '{' block".into()));
                        false
                    }
                    Some((_, line)) => {
                        self.errors
                            .push((*line, "Parse error: syntax error, expected '{'".into()));
                        false
                    }
                    None => {
                        self.errors.push((
                            self.last_line,
                            "Parse error: syntax error, expected '{'".into(),
                        ));
                        false
                    }
                }
            }
            fn skip_value(&mut self) -> Option<&'a Token> {
                match self.peek() {
                    Some((
                        tok @ (Token::Word(_) | Token::Num(_) | Token::Prop(_) | Token::Str(_)),
                        _,
                    )) => {
                        self.i += 1;
                        Some(tok)
                    }
                    _ => None,
                }
            }
            fn skip_paren_group(&mut self) -> bool {
                let Some((Token::LParen, open_line)) = self.next() else {
                    return false;
                };
                let open_line = *open_line;
                let mut depth = 1usize;
                while let Some((tok, _)) = self.next() {
                    match tok {
                        Token::LParen => depth += 1,
                        Token::RParen => {
                            depth -= 1;
                            if depth == 0 {
                                return true;
                            }
                        }
                        _ => {}
                    }
                }
                self.errors
                    .push((open_line, "Parse error: unclosed '('".into()));
                false
            }
            fn skip_inline_args(&mut self, canonical: &str) {
                match canonical {
                    "Color" => {
                        if matches!(self.peek(), Some((Token::LParen, _))) {
                            self.skip_paren_group();
                        } else {
                            self.skip_value();
                        }
                    }
                    "Blend" => {
                        if matches!(self.peek(), Some((Token::Num(_), _)))
                            && matches!(
                                self.t.get(self.i + 1),
                                Some((Token::Word(_) | Token::Prop(_), _))
                            )
                        {
                            self.i += 1;
                        }
                        let off = matches!(
                            self.skip_value(),
                            Some(Token::Word(w)) if w.eq_ignore_ascii_case("off")
                        );
                        if !off {
                            self.skip_value();
                            if matches!(self.peek(), Some((Token::Comma, _))) {
                                self.i += 1;
                                self.skip_value();
                                self.skip_value();
                            }
                        }
                    }
                    "BlendOp" => {
                        if matches!(self.peek(), Some((Token::Num(_), _)))
                            && matches!(
                                self.t.get(self.i + 1),
                                Some((Token::Word(_) | Token::Prop(_), _))
                            )
                        {
                            self.i += 1;
                        }
                        self.skip_value();
                        if matches!(self.peek(), Some((Token::Comma, _))) {
                            self.i += 1;
                            self.skip_value();
                        }
                    }
                    "Offset" => {
                        self.skip_value();
                        if matches!(self.peek(), Some((Token::Comma, _))) {
                            self.i += 1;
                        }
                        self.skip_value();
                    }
                    "ColorMask" => {
                        self.skip_value();
                        if matches!(self.peek(), Some((Token::Num(_), _))) {
                            self.i += 1;
                        }
                    }
                    "AlphaTest" => {
                        let off = matches!(
                            self.skip_value(),
                            Some(Token::Word(w)) if w.eq_ignore_ascii_case("off")
                        );
                        if !off && matches!(self.peek(), Some((Token::Num(_) | Token::Prop(_), _)))
                        {
                            self.i += 1;
                        }
                    }
                    "Dependency" => {
                        self.skip_value();
                        if matches!(self.peek(), Some((Token::Eq, _))) {
                            self.i += 1;
                        }
                        self.skip_value();
                    }
                    "CustomEditorForRenderPipeline" => {
                        self.skip_value();
                        self.skip_value();
                    }
                    _ => {
                        self.skip_value();
                    }
                }
            }
            fn check_block(&mut self, scope: u8) {
                // scope: 0 = Shader/Category, 1 = SubShader, 2 = Pass
                let Some((Token::Open, open_line)) = self.next() else {
                    let line = self.peek().map_or(self.last_line, |(_, l)| *l);
                    self.errors
                        .push((line, "Parse error: syntax error, expected '{'".into()));
                    return;
                };
                let open_line = *open_line;
                let include_scope = self.includes.len();
                while let Some((tok, line)) = self.next() {
                    let line = *line;
                    match tok {
                        Token::Close => {
                            self.includes.truncate(include_scope);
                            return;
                        }
                        Token::Word(w) if w.starts_with(BLOCK_WORD) => {
                            if let Some(idx) = w
                                .strip_prefix(BLOCK_WORD)
                                .and_then(|n| n.parse::<usize>().ok())
                                && let Some(block) = self.blocks.get(idx)
                            {
                                if block.include {
                                    self.includes.push(idx);
                                } else if scope == 1 && !block.glsl {
                                    let mut combined = String::new();
                                    for &inc in &self.includes {
                                        if self.blocks[inc].cg == block.cg {
                                            combined.push_str(&self.blocks[inc].code);
                                            combined.push('\n');
                                        }
                                    }
                                    combined.push_str(&block.code);
                                    if surface_pragma_words(&combined).is_none() {
                                        self.errors.push((
                                            line,
                                            "Parse error: SubShader program block requires #pragma surface"
                                                .into(),
                                        ));
                                        self.includes.truncate(include_scope);
                                        return;
                                    }
                                }
                            }
                        }
                        Token::Word(w) => {
                            let canonical = command(w);
                            if canonical.eq_ignore_ascii_case("Properties") && scope == 0 {
                                if !self.skip_balanced_braces() {
                                    return;
                                }
                            } else if canonical.eq_ignore_ascii_case("SubShader") && scope == 0 {
                                self.check_block(1);
                                if !self.errors.is_empty() {
                                    return;
                                }
                            } else if canonical.eq_ignore_ascii_case("Category") && scope == 0 {
                                self.check_block(0);
                                if !self.errors.is_empty() {
                                    return;
                                }
                            } else if canonical.eq_ignore_ascii_case("Pass") && scope == 1 {
                                self.check_block(2);
                                if !self.errors.is_empty() {
                                    return;
                                }
                            } else if canonical.eq_ignore_ascii_case("GrabPass") && scope == 1 {
                                if !self.skip_balanced_braces() {
                                    return;
                                }
                            } else if canonical.eq_ignore_ascii_case("UsePass") && scope == 1 {
                                if matches!(self.peek(), Some((Token::Str(_), _))) {
                                    self.i += 1;
                                }
                            } else if canonical.eq_ignore_ascii_case("Fallback") && scope == 0 {
                                self.skip_inline_args("Fallback");
                            } else if canonical.eq_ignore_ascii_case("Dependency") && scope == 0 {
                                self.skip_inline_args("Dependency");
                            } else if (canonical.eq_ignore_ascii_case("CustomEditor")
                                || canonical.eq_ignore_ascii_case("CustomEditorForRenderPipeline"))
                                && scope == 0
                            {
                                self.skip_inline_args(canonical);
                            } else if canonical.eq_ignore_ascii_case("PackageRequirements") {
                                if !self.skip_balanced_braces() {
                                    return;
                                }
                            } else if canonical.eq_ignore_ascii_case("Tags")
                                || canonical.eq_ignore_ascii_case("Stencil")
                                || canonical.eq_ignore_ascii_case("Material")
                                || canonical.eq_ignore_ascii_case("BindChannels")
                                || canonical.eq_ignore_ascii_case("Fog")
                            {
                                if !self.skip_balanced_braces() {
                                    return;
                                }
                            } else if canonical.eq_ignore_ascii_case("SetTexture") {
                                while let Some((t, _)) = self.peek() {
                                    if matches!(t, Token::Open | Token::Close) {
                                        break;
                                    }
                                    self.i += 1;
                                }
                                if !self.skip_balanced_braces() {
                                    return;
                                }
                            } else if is_shaderlab_inline_command(canonical) {
                                self.skip_inline_args(canonical);
                                if !self.errors.is_empty() {
                                    return;
                                }
                            } else {
                                self.errors.push((
                                    line,
                                    format!("Parse error: syntax error, unexpected {w}"),
                                ));
                                return;
                            }
                        }
                        other => {
                            self.errors.push((
                                line,
                                format!("Parse error: syntax error, unexpected {other:?}"),
                            ));
                            return;
                        }
                    }
                }
                self.includes.truncate(include_scope);
                self.errors
                    .push((open_line, "Parse error: unclosed '{' block".into()));
            }
        }

        let mut checker = SyntaxChecker {
            t: &tokens,
            blocks: &blocks,
            includes: Vec::new(),
            i: 0,
            errors: Vec::new(),
            last_line,
        };
        match checker.next() {
            Some((Token::Word(w), _)) if w.eq_ignore_ascii_case("Shader") => {}
            Some((_, line)) => {
                return vec![(*line, "Parse error: syntax error, expected 'Shader'".into())];
            }
            None => {
                return vec![(1, "Parse error: empty shader source".into())];
            }
        }
        match checker.next() {
            Some((Token::Str(_), _)) => {}
            Some((_, line)) => {
                return vec![(*line, "Parse error: expected shader name string".into())];
            }
            None => {
                return vec![(last_line, "Parse error: expected shader name string".into())];
            }
        }
        checker.check_block(0);
        checker.errors
    }

    /// The passes drawn in built-in forward rendering, in order: `Always` and `ForwardBase`
    /// passes (`Vertex` ones when there are no forward passes). `ForwardAdd` passes draw per
    /// additional pixel light, which Unbound does not have.
    pub fn forward_passes(&self) -> Vec<usize> {
        let forward = self.passes.iter().any(|p| {
            matches!(
                p.light_mode(),
                LightMode::ForwardBase | LightMode::ForwardAdd
            )
        });
        self.passes
            .iter()
            .enumerate()
            .filter(|(_, p)| match p.light_mode() {
                LightMode::Always | LightMode::ForwardBase => true,
                LightMode::Vertex => !forward,
                _ => false,
            })
            .map(|(i, _)| i)
            .collect()
    }
}

/// Words after `#pragma surface` on the first uncommented `#pragma surface` line of `code`
/// (`[surf, model, options...]`), or `None` when absent.
fn surface_pragma_words(code: &str) -> Option<Vec<String>> {
    let mut in_block_comment = false;
    for raw_line in code.lines() {
        let mut clean = String::with_capacity(raw_line.len());
        let bytes = raw_line.as_bytes();
        let mut i = 0;
        while i < bytes.len() {
            if in_block_comment {
                if i + 1 < bytes.len() && bytes[i] == b'*' && bytes[i + 1] == b'/' {
                    in_block_comment = false;
                    clean.push(' ');
                    i += 2;
                } else {
                    i += 1;
                }
                continue;
            }
            if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'/' {
                break;
            }
            if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'*' {
                in_block_comment = true;
                i += 2;
                continue;
            }
            let ch = raw_line[i..].chars().next().unwrap();
            clean.push(ch);
            i += ch.len_utf8();
        }
        if let Some(rest) = clean.trim().strip_prefix('#') {
            let mut words = rest.trim_start().split_whitespace();
            if words.next() == Some("pragma") && words.next() == Some("surface") {
                return Some(words.map(String::from).collect());
            }
        }
    }
    None
}

/// The states a surface shader's `#pragma surface` options give its generated forward pass:
/// alpha blending (premultiplied with physically based lighting), decals.
fn surface_states(code: &str) -> States {
    let mut states = States::default();
    let Some(words) = surface_pragma_words(code) else {
        return states;
    };
    let model = words.get(1).map(String::as_str).unwrap_or("");
    let physical = model.starts_with("Standard");
    let word = |w: &str| Value::Word(w.into());
    let fade = vec![word("SrcAlpha"), word("OneMinusSrcAlpha")];
    let premul = vec![word("One"), word("OneMinusSrcAlpha")];
    for option in words.iter().skip(2).map(String::as_str) {
        let blend = match option {
            "alpha" | "alpha:auto" if physical => Some(premul.clone()),
            "alpha" | "alpha:auto" | "alpha:fade" | "alpha:blend" | "decal:blend" => {
                Some(fade.clone())
            }
            "alpha:premul" => Some(premul.clone()),
            "decal:add" => Some(vec![word("One"), word("One")]),
            _ => None,
        };
        if let Some(blend) = blend {
            // Unity's generated pass: `ZWrite Off Blend ... ColorMask RGB`.
            states.blend = Some(blend);
            states.zwrite = Some(word("Off"));
            states.color_mask = Some(word("RGB"));
            if option.starts_with("decal") {
                states.offset = Some([Value::Num(-1.0), Value::Num(-1.0)]);
            }
        } else if option
            .strip_prefix("alphatest:")
            .is_some_and(|v| !v.is_empty())
        {
            // Unity 6000.0.71f1's generated cutout pass preserves destination alpha
            // (`ColorMask RGB`), even when combined with `keepalpha`.
            states.color_mask = Some(word("RGB"));
        }
    }
    states.tags.insert("LightMode".into(), "ForwardBase".into());
    states
}

/// The states of a surface shader's generated forward add pass (None with `noforwardadd`):
/// additive (`Blend One One`, `SrcAlpha One` when alpha fades), no depth writes.
fn surface_add_states(code: &str) -> Option<States> {
    let words = surface_pragma_words(code)?;
    if words.iter().skip(2).any(|w| w == "noforwardadd") {
        return None;
    }
    let model = words.get(1).map(String::as_str).unwrap_or("");
    let physical = model.starts_with("Standard");
    let word = |w: &str| Value::Word(w.into());
    let fade = words.iter().skip(2).any(|w| {
        matches!(w.as_str(), "alpha:fade" | "alpha:blend" | "decal:blend")
            || (!physical && matches!(w.as_str(), "alpha" | "alpha:auto"))
    });
    let rgb_mask = words.iter().skip(2).any(|w| {
        matches!(
            w.as_str(),
            "alpha"
                | "alpha:auto"
                | "alpha:fade"
                | "alpha:blend"
                | "alpha:premul"
                | "decal:blend"
                | "decal:add"
        ) || w.strip_prefix("alphatest:").is_some_and(|v| !v.is_empty())
    });
    let mut states = States::default();
    states.blend = Some(if fade {
        vec![word("SrcAlpha"), word("One")]
    } else {
        vec![word("One"), word("One")]
    });
    states.zwrite = Some(word("Off"));
    if rgb_mask {
        states.color_mask = Some(word("RGB"));
    }
    states.tags.insert("LightMode".into(), "ForwardAdd".into());
    Some(states)
}

/// The states of a surface shader's generated `ShadowCaster` pass (`addshadow`): depth writes on
/// and `LEqual` depth test, matching Unity 6000.0.71f1 even when the SubShader sets `ZWrite Off`.
fn surface_shadow_states() -> States {
    let word = |w: &str| Value::Word(w.into());
    let mut states = States::default();
    states.zwrite = Some(word("On"));
    states.ztest = Some(word("LEqual"));
    states
        .tags
        .insert("LightMode".into(), "ShadowCaster".into());
    states
}

/// The states of a surface shader's generated `Deferred` pass: opaque G-buffer fill.
fn surface_deferred_states() -> States {
    let mut states = States::default();
    states.tags.insert("LightMode".into(), "Deferred".into());
    states
}

/// The states of a surface shader's generated `Meta` pass: lightmap/GI baking uses `Cull Off`.
fn surface_meta_states() -> States {
    let word = |w: &str| Value::Word(w.into());
    let mut states = States::default();
    states.cull = Some(word("Off"));
    states.tags.insert("LightMode".into(), "Meta".into());
    states
}

/// The states of a surface shader's generated `MotionVectors` pass: writes velocity without depth writes.
fn surface_motion_vectors_states() -> States {
    let word = |w: &str| Value::Word(w.into());
    let mut states = States::default();
    states.zwrite = Some(word("Off"));
    states
        .tags
        .insert("LightMode".into(), "MotionVectors".into());
    states
}

/// A ShaderLab command as Unbound matches it: Unity reads them case-insensitively (the screen-space
/// shadow collector writes `Subshader`).
fn command(word: &str) -> &str {
    const KNOWN: [&str; 33] = [
        "Properties",
        "SubShader",
        "Category",
        "Fallback",
        "Dependency",
        "Pass",
        "UsePass",
        "GrabPass",
        "Tags",
        "Blend",
        "BlendOp",
        "ZWrite",
        "ZTest",
        "Cull",
        "Offset",
        "ColorMask",
        "Stencil",
        "Lighting",
        "SeparateSpecular",
        "ColorMaterial",
        "Color",
        "AlphaTest",
        "Material",
        "BindChannels",
        "SetTexture",
        "Fog",
        "Name",
        "LOD",
        "ZClip",
        "AlphaToMask",
        "Conservative",
        "CustomEditor",
        "CustomEditorForRenderPipeline",
    ];
    KNOWN
        .iter()
        .find(|k| k.eq_ignore_ascii_case(word))
        .copied()
        .unwrap_or(word)
}

/// A `Stencil` block's setting as Unbound matches it, case-insensitively like the commands
/// (Unity's deferred shading final pass writes `ref`, `readmask`, `compback`, `compfront`).
fn stencil_setting(word: &str) -> &str {
    const KNOWN: [&str; 15] = [
        "Ref",
        "Comp",
        "Pass",
        "Fail",
        "ZFail",
        "CompFront",
        "PassFront",
        "FailFront",
        "ZFailFront",
        "CompBack",
        "PassBack",
        "FailBack",
        "ZFailBack",
        "ReadMask",
        "WriteMask",
    ];
    KNOWN
        .iter()
        .find(|k| k.eq_ignore_ascii_case(word))
        .copied()
        .unwrap_or(word)
}

fn is_shaderlab_inline_command(word: &str) -> bool {
    matches!(
        word,
        "Blend"
            | "BlendOp"
            | "ZWrite"
            | "ZTest"
            | "Cull"
            | "Offset"
            | "ColorMask"
            | "Lighting"
            | "SeparateSpecular"
            | "ColorMaterial"
            | "Color"
            | "AlphaTest"
            | "Name"
            | "LOD"
            | "ZClip"
            | "AlphaToMask"
            | "Conservative"
    )
}

/// A tag's name as Unbound looks it up: Unity's tag names are case-insensitive (the legacy
/// VertexLit shader writes `"LIGHTMODE"`).
fn canonical_tag(name: String) -> String {
    const KNOWN: [&str; 9] = [
        "LightMode",
        "Queue",
        "RenderType",
        "RenderPipeline",
        "IgnoreProjector",
        "DisableBatching",
        "ForceNoShadowCasting",
        "CanUseSpriteAtlas",
        "PreviewType",
    ];
    KNOWN
        .iter()
        .find(|k| k.eq_ignore_ascii_case(&name))
        .map(|k| k.to_string())
        .unwrap_or(name)
}

struct Parser<'a> {
    t: &'a [Token],
    i: usize,
    blocks: &'a [Block],
    /// Include blocks in scope (the shader's, then the SubShader's).
    includes: Vec<usize>,
    path: &'a Path,
    /// The device's name in the programs' renderer pragmas.
    renderer: &'a str,
    /// Whether the Unity 6000.0 measured SubShader pass-exclusion rules apply.
    measured_selection: bool,
}

/// A parsed SubShader, before one is chosen.
/// A SubShader: its tags and passes.
#[derive(Debug, Clone, Default)]
pub struct SubShader {
    pub tags: HashMap<String, String>,
    /// The passes that run on the device ([`PassInfo::runs_on`]).
    pub passes: Vec<PassInfo>,
    /// `LOD n` (0 when it has none).
    pub lod: u32,
    /// The passes it declares that the device does not run, in order.
    pub dropped: Vec<PassInfo>,
    /// Every pass it declares, the dropped ones included, in order.
    pub declared: Vec<PassInfo>,
    /// Every pass it has is one the device does not run, so it is not chosen: the device's
    /// shader has no such SubShader, while one that lost a pass among others keeps the rest
    /// (Unity 6000.0.71f1 on OpenGL Core, tests/projects/graphicsgaps select.restricted.*).
    pub unsupported: bool,
    /// The geometry and tessellation stages its kept passes declare ([`PassInfo::
    /// unsupported_stages`]), in order: the renderer passes it over when another matching
    /// SubShader runs without them ([`ShaderLab::substitution`] says when that is not the
    /// Editor's pick).
    pub unsupported_stages: Vec<ProgramStage>,
}

impl SubShader {
    pub fn uses_unsupported_stage(&self) -> bool {
        !self.unsupported_stages.is_empty()
    }

    /// Whether the Editor's `device` runs it as far as its geometry and tessellation stages go
    /// (None: not measured); one without them runs.
    pub fn device_runs(&self, device: unbound_graphics::GraphicsDevice) -> Option<bool> {
        self.editor_runs(&|stage| stage.editor_runs(device))
    }

    /// Whether the Editor's device runs it as far as its stages go, given whether the device runs
    /// each stage: false when it does not run one of them, None when that is not measured for
    /// one.
    fn editor_runs(&self, runs_stage: &dyn Fn(ProgramStage) -> Option<bool>) -> Option<bool> {
        let mut runs = Some(true);
        for &stage in &self.unsupported_stages {
            match runs_stage(stage) {
                Some(false) => return Some(false),
                None => runs = None,
                Some(true) => {}
            }
        }
        runs
    }

    /// The first of its stages the device does not run, else the first not measured, else the
    /// first.
    fn deciding_stage(
        &self,
        runs_stage: &dyn Fn(ProgramStage) -> Option<bool>,
    ) -> Option<ProgramStage> {
        let stages = &self.unsupported_stages;
        stages
            .iter()
            .find(|&&s| runs_stage(s) == Some(false))
            .or_else(|| stages.iter().find(|&&s| runs_stage(s).is_none()))
            .or_else(|| stages.first())
            .copied()
    }
}

/// A SubShader pick of the renderer that differs from the Editor's device's, or whose agreement
/// is not measured ([`ShaderLab::substitution`]). A pick of None is the shader's Fallback (no
/// SubShader of its own).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Substitution {
    /// The SubShader the renderer draws.
    pub drawn: Option<usize>,
    /// The SubShader the Editor's device draws; where that is not measured, its pick if it draws
    /// [`Substitution::subshader`].
    pub editor: Option<usize>,
    /// Where it is not measured whether the Editor's device draws [`Substitution::subshader`] or
    /// passes over it: its pick if it passes over it.
    pub passed_over: Option<Option<usize>>,
    /// The SubShader whose stage decides the difference, and that stage.
    pub subshader: usize,
    pub stage: ProgramStage,
}

impl Substitution {
    /// Whether the Editor's pick is not measured.
    pub fn unmeasured(&self) -> bool {
        self.passed_over.is_some()
    }

    /// The warning the renderer gives once per shader, under the active `pipeline` (None: the
    /// same under every pipeline, the shader's SubShaders being untagged).
    pub fn message(
        &self,
        shader: &str,
        pipeline: Option<&str>,
        device: unbound_graphics::GraphicsDevice,
    ) -> String {
        let pick = |i: Option<usize>| match i {
            Some(i) => format!("SubShader {i}"),
            None => "its Fallback (the error shader without one)".to_string(),
        };
        let under = match pipeline {
            None => "every render pipeline".to_string(),
            Some("") => "the built-in render pipeline".to_string(),
            Some(pipeline) => format!("render pipeline `{pipeline}`"),
        };
        let stage = self.stage.pragma();
        let editor = match self.passed_over {
            Some(passed_over) => format!(
                "it is not measured whether the Unity Editor on {device} draws SubShader {} or \
                 passes over it and draws {}",
                self.subshader,
                pick(passed_over)
            ),
            None => format!("the Unity Editor on {device} draws {}", pick(self.editor)),
        };
        format!(
            "shader `{shader}` under {under}: SubShader {} has a {stage} stage (`#pragma {stage}`), \
             which Unbound's renderer does not run; Unbound draws {} where {editor}",
            self.subshader,
            pick(self.drawn),
        )
    }
}

impl Parser<'_> {
    /// The program block a placeholder word stands for.
    fn block(&self, word: &str) -> Option<usize> {
        word.strip_prefix(BLOCK_WORD)?
            .parse()
            .ok()
            .filter(|&i| i < self.blocks.len())
    }

    /// A pass's program: the include blocks in scope, then the program block.
    fn program(&self, index: usize) -> Option<PassProgram> {
        let block = &self.blocks[index];
        if block.glsl || block.include {
            return None;
        }
        let mut code = String::new();
        let mut include_lines = 0u32;
        for &i in &self.includes {
            if self.blocks[i].cg == block.cg {
                code.push_str(&self.blocks[i].code);
                include_lines =
                    include_lines.saturating_add(self.blocks[i].code.lines().count() as u32);
            }
        }
        code.push_str(&block.code);
        Some(PassProgram {
            code,
            cg: block.cg,
            file: self.path.to_path_buf(),
            surface: false,
            start_line: block.start_line,
            include_lines,
        })
    }

    fn next(&mut self) -> Option<Token> {
        let t = self.t.get(self.i).cloned();
        self.i += 1;
        t
    }

    fn peek(&self) -> Option<&Token> {
        self.t.get(self.i)
    }

    /// Skips a `{ ... }` block whose `{` is next.
    fn skip_block(&mut self) {
        if self.peek() != Some(&Token::Open) {
            return;
        }
        let mut depth = 0;
        while let Some(t) = self.next() {
            match t {
                Token::Open => depth += 1,
                Token::Close => {
                    depth -= 1;
                    if depth == 0 {
                        return;
                    }
                }
                _ => {}
            }
        }
    }

    fn value(&mut self) -> Option<Value> {
        match self.peek()? {
            Token::Word(w) => {
                let v = Value::Word(w.clone());
                self.i += 1;
                Some(v)
            }
            Token::Num(n) => {
                let v = Value::Num(*n);
                self.i += 1;
                Some(v)
            }
            Token::Prop(p) => {
                let v = Value::Prop(p.clone());
                self.i += 1;
                Some(v)
            }
            _ => None,
        }
    }

    /// A fixed-function color: `(r, g, b, a)`, `[_Prop]` or a number.
    fn color_value(&mut self) -> Option<ColorValue> {
        match self.peek()? {
            Token::Prop(p) => {
                let v = ColorValue::Property(p.clone());
                self.i += 1;
                Some(v)
            }
            Token::Num(n) => {
                let v = ColorValue::Literal([*n; 4]);
                self.i += 1;
                Some(v)
            }
            Token::LParen => {
                self.i += 1;
                let mut v = [0.0f32, 0.0, 0.0, 1.0];
                let mut k = 0;
                while let Some(t) = self.next() {
                    match t {
                        Token::RParen => break,
                        Token::Num(n) if k < 4 => {
                            v[k] = n;
                            k += 1;
                        }
                        _ => {}
                    }
                }
                Some(ColorValue::Literal(v))
            }
            _ => None,
        }
    }

    /// The shader's (or a Category's) body up to its closing brace.
    fn body(&mut self, shader: &mut ShaderLab, outer: &States) {
        let mut states = outer.clone();
        while let Some(t) = self.next() {
            match t {
                Token::Close => return,
                Token::Open => {
                    self.i -= 1;
                    self.skip_block();
                }
                Token::Word(w) if self.block(&w).is_some_and(|b| self.blocks[b].include) => {
                    self.includes.push(self.block(&w).unwrap());
                }
                Token::Word(w) => match command(&w) {
                    "Properties" => self.properties(shader),
                    "SubShader" => {
                        let sub = self.subshader(&states);
                        shader.subshaders.push(sub);
                        shader.select("");
                    }
                    "Category" => {
                        if self.peek() == Some(&Token::Open) {
                            self.i += 1;
                            self.body(shader, &states);
                        }
                    }
                    "Fallback" => match self.next() {
                        Some(Token::Str(name)) => shader.fallback = Some(name),
                        // `Fallback Off`
                        _ => shader.fallback = None,
                    },
                    // `Dependency "AddPassShader" = "Hidden/..."`
                    "Dependency" => {
                        if let Some(Token::Str(key)) = self.next() {
                            if self.peek() == Some(&Token::Eq) {
                                self.i += 1;
                            }
                            if let Some(Token::Str(value)) = self.next() {
                                shader.dependencies.push((key, value));
                            }
                        }
                    }
                    other => {
                        self.state(other, &mut states);
                    }
                },
                _ => {}
            }
        }
    }

    fn properties(&mut self, shader: &mut ShaderLab) {
        if self.next() != Some(Token::Open) {
            return;
        }
        let mut gamma = false;
        let mut hdr = false;
        loop {
            let Some(t) = self.next() else { return };
            match t {
                Token::Close => return,
                // Attributes: `[HideInInspector]`, `[Toggle(X)]` (tokenized as one Prop).
                Token::Prop(attribute) => {
                    gamma |= attribute.eq_ignore_ascii_case("gamma");
                    hdr |= attribute.eq_ignore_ascii_case("hdr");
                    continue;
                }
                Token::Word(name) => {
                    // `(` "Display" `,` Type [`(` a `,` b `)`] `)` `=` default
                    if self.peek() != Some(&Token::LParen) {
                        continue;
                    }
                    self.i += 1;
                    let mut depth = 1;
                    let mut kind = String::new();
                    let mut after_comma = false;
                    while let Some(t) = self.next() {
                        match t {
                            Token::LParen => depth += 1,
                            Token::RParen => {
                                depth -= 1;
                                if depth == 0 {
                                    break;
                                }
                            }
                            Token::Comma if depth == 1 => after_comma = true,
                            Token::Word(w) if after_comma && kind.is_empty() => kind = w,
                            _ => {}
                        }
                    }
                    let is_gamma = std::mem::take(&mut gamma);
                    let is_hdr = std::mem::take(&mut hdr);
                    if self.peek() != Some(&Token::Eq) {
                        continue;
                    }
                    self.i += 1;
                    let kind = kind.to_ascii_lowercase();
                    if (kind == "color" && !is_hdr) || is_gamma {
                        shader.colors.insert(name.clone());
                    }
                    if is_gamma {
                        shader.gamma.insert(name.clone());
                    }
                    let default = match self.peek() {
                        Some(Token::Num(n)) => {
                            let n = *n;
                            self.i += 1;
                            Some(PropertyDefault::Float(n))
                        }
                        Some(Token::LParen) => {
                            self.i += 1;
                            let mut v = [0.0f32; 4];
                            let mut k = 0;
                            while let Some(t) = self.next() {
                                match t {
                                    Token::RParen => break,
                                    Token::Num(n) if k < 4 => {
                                        v[k] = n;
                                        k += 1;
                                    }
                                    _ => {}
                                }
                            }
                            Some(PropertyDefault::Vector(v))
                        }
                        Some(Token::Str(s)) => {
                            let s = s.clone();
                            self.i += 1;
                            if self.peek() == Some(&Token::Open) {
                                self.skip_block();
                            }
                            Some(PropertyDefault::Texture(s))
                        }
                        _ => None,
                    };
                    if let Some(mut d) = default {
                        if (kind == "color" || kind == "vector")
                            && let PropertyDefault::Float(f) = d
                        {
                            d = PropertyDefault::Vector([f, f, f, f]);
                        }
                        shader.properties.push((name, d));
                    }
                }
                _ => {}
            }
        }
    }

    fn subshader(&mut self, outer: &States) -> SubShader {
        let mut sub = SubShader {
            tags: HashMap::new(),
            passes: Vec::new(),
            lod: 0,
            dropped: Vec::new(),
            declared: Vec::new(),
            unsupported: false,
            unsupported_stages: Vec::new(),
        };
        if self.next() != Some(Token::Open) {
            return sub;
        }
        let mut states = outer.clone();
        let scope = self.includes.len();
        let mut passes: Vec<PassInfo> = Vec::new();
        let mut invalid_subshader = false;
        while let Some(t) = self.next() {
            match t {
                Token::Close => break,
                Token::Open => {
                    self.i -= 1;
                    self.skip_block();
                }
                Token::Word(w) if self.block(&w).is_some() => {
                    let b = self.block(&w).unwrap();
                    if self.blocks[b].include {
                        self.includes.push(b);
                    } else if let Some(mut program) = self.program(b) {
                        if let Some(surface_words) = surface_pragma_words(&program.code) {
                            let model = surface_words.get(1).map(String::as_str).unwrap_or("");
                            let deferred_lighting =
                                crate::keywords::source_has_deferred_lighting(&program.code, model);
                            let options: Vec<String> = surface_words.into_iter().skip(2).collect();
                            // Preserve generated passes in their public index space, including
                            // passes that this renderer cannot execute yet.
                            program.surface = true;
                            for generated in crate::keywords::surface_passes_for_model(
                                &options,
                                deferred_lighting,
                            ) {
                                let mut pass_states = match generated.light_mode {
                                    "ForwardBase" => surface_states(&program.code),
                                    "ForwardAdd" => {
                                        surface_add_states(&program.code).unwrap_or_default()
                                    }
                                    "Deferred" => surface_deferred_states(),
                                    "ShadowCaster" => surface_shadow_states(),
                                    "Meta" => surface_meta_states(),
                                    "MotionVectors" => surface_motion_vectors_states(),
                                    _ => States::default(),
                                };
                                pass_states
                                    .tags
                                    .insert("LightMode".into(), generated.light_mode.into());
                                let own_tags = pass_states.tags.clone();
                                let merged = states.overlay(&pass_states);
                                passes.push(PassInfo {
                                    name: generated.name.into(),
                                    states: merged,
                                    own_tags,
                                    program: Some(program.clone()),
                                    ..Default::default()
                                });
                            }
                        } else {
                            // A SubShader-level CGPROGRAM/HLSLPROGRAM without `#pragma surface`
                            // is rejected by Unity 6000.0.71f1: mark the SubShader unsupported
                            // rather than synthesizing surface passes.
                            invalid_subshader = true;
                        }
                    }
                }
                Token::Word(w) => match command(&w) {
                    "LOD" => {
                        if let Some(Token::Num(n)) = self.peek() {
                            sub.lod = n.max(0.0) as u32;
                            self.i += 1;
                        }
                    }
                    "Pass" => {
                        let mut pass = self.pass();
                        pass.own_tags = pass.states.tags.clone();
                        pass.states = states.overlay(&pass.states);
                        passes.push(pass);
                    }
                    "UsePass" => {
                        if let Some(Token::Str(target)) = self.peek() {
                            let target = target.clone();
                            self.i += 1;
                            passes.push(PassInfo {
                                use_pass: Some(target),
                                ..Default::default()
                            });
                        }
                    }
                    "GrabPass" => {
                        let start = self.i;
                        self.skip_block();
                        // The texture: a string of the block's own (not a `Name` or a tag).
                        let mut depth = 0;
                        let mut name = None;
                        let block = &self.t[start..self.i];
                        for (k, t) in block.iter().enumerate() {
                            match t {
                                Token::Open => depth += 1,
                                Token::Close => depth -= 1,
                                Token::Str(s)
                                    if depth == 1
                                        && !matches!(block.get(k.wrapping_sub(1)),
                                            Some(Token::Word(w)) if w.eq_ignore_ascii_case("Name")) =>
                                {
                                    name = Some(s.clone());
                                }
                                _ => {}
                            }
                        }
                        passes.push(PassInfo {
                            grab: Some(name.unwrap_or_default()),
                            states: states.clone(),
                            ..Default::default()
                        });
                    }
                    other => self.state(other, &mut states),
                },
                _ => {}
            }
        }
        self.includes.truncate(scope);
        // SubShader-level render states apply in declaration order to passes that follow them;
        // each pass already inherited the state active where it was declared.
        sub.tags = states.tags.clone();
        sub.declared = passes;
        if !self.measured_selection {
            (sub.passes, sub.dropped) = sub
                .declared
                .iter()
                .cloned()
                .partition(|pass| pass.runs_on(self.renderer));
            sub.unsupported = !sub.declared.is_empty() && sub.passes.is_empty();
        } else {
            let mut kept = Vec::new();
            let mut dropped = Vec::new();
            let mut reject_all = false;
            let mut dropped_modes: u16 = 0;
            let mut dropped_paths: u8 = 0;
            for pass in sub.declared.iter().cloned() {
                if pass.runs_on(self.renderer) {
                    kept.push(pass);
                } else {
                    match pass_drop_rule(&pass) {
                        PassDropRule::RejectSubShader => reject_all = true,
                        PassDropRule::DropModeAndPath { mode, path } => {
                            dropped_modes |= mode;
                            dropped_paths |= path;
                        }
                        PassDropRule::DropPassOnly => {}
                    }
                    dropped.push(pass);
                }
            }
            if reject_all {
                dropped.extend(kept.drain(..));
            } else if dropped_modes != 0 || dropped_paths != 0 {
                let mut still_kept = Vec::with_capacity(kept.len());
                for pass in kept {
                    let drop_sibling = match pass_drop_rule(&pass) {
                        PassDropRule::DropModeAndPath { mode, path } => {
                            (mode & dropped_modes) != 0 || (path & dropped_paths) != 0
                        }
                        _ => false,
                    };
                    if drop_sibling {
                        dropped.push(pass);
                    } else {
                        still_kept.push(pass);
                    }
                }
                kept = still_kept;
            }
            if kept.len() == 1 && kept[0].grab.is_some() {
                dropped.extend(kept.drain(..));
            }
            sub.passes = kept;
            sub.dropped = dropped;
            sub.unsupported = !sub.declared.is_empty() && sub.passes.is_empty();
        }
        if invalid_subshader {
            sub.passes.clear();
            sub.unsupported = true;
        }
        for stage in sub
            .passes
            .iter()
            .flat_map(|pass| pass.unsupported_stages_for(self.renderer))
        {
            if !sub.unsupported_stages.contains(&stage) {
                sub.unsupported_stages.push(stage);
            }
        }
        sub
    }

    fn pass(&mut self) -> PassInfo {
        let mut pass = PassInfo::default();
        if self.next() != Some(Token::Open) {
            return pass;
        }
        let scope = self.includes.len();
        while let Some(t) = self.next() {
            match t {
                Token::Close => break,
                Token::Open => {
                    self.i -= 1;
                    self.skip_block();
                }
                Token::Word(w) if w.eq_ignore_ascii_case("Name") => {
                    if let Some(Token::Str(n)) = self.peek() {
                        pass.name = n.clone();
                        self.i += 1;
                    }
                }
                Token::Word(w) if self.block(&w).is_some() => {
                    let b = self.block(&w).unwrap();
                    if self.blocks[b].include {
                        self.includes.push(b);
                    } else if self.blocks[b].glsl {
                        pass.glsl = true;
                    } else {
                        pass.program = self.program(b);
                    }
                }
                Token::Word(w) => self.state(&w, &mut pass.states),
                _ => {}
            }
        }
        self.includes.truncate(scope);
        pass
    }

    /// One render state command, its keyword already read. Unknown commands are skipped: their
    /// arguments are words or numbers the caller's loop passes over, and their blocks are skipped.
    fn state(&mut self, keyword: &str, states: &mut States) {
        let keyword = command(keyword);
        let on = |v: Option<Value>| match v {
            Some(Value::Word(w)) => w.eq_ignore_ascii_case("on"),
            Some(Value::Num(n)) => n != 0.0,
            _ => false,
        };
        match keyword {
            "Tags" => {
                if self.next() != Some(Token::Open) {
                    return;
                }
                while let Some(t) = self.next() {
                    match t {
                        Token::Close => break,
                        Token::Str(k) if self.peek() == Some(&Token::Eq) => {
                            self.i += 1;
                            if let Some(Token::Str(v)) = self.next() {
                                states.tags.insert(canonical_tag(k), v);
                            }
                        }
                        _ => {}
                    }
                }
            }
            "Blend" => {
                // An optional render target index comes first: `Blend 1 One Zero`.
                let mut target = None;
                if let Some(&Token::Num(n)) = self.peek()
                    && matches!(
                        self.t.get(self.i + 1),
                        Some(Token::Word(_) | Token::Prop(_))
                    )
                {
                    target = Some(n as usize);
                    self.i += 1;
                }
                let mut values = Vec::new();
                if let Some(first) = self.value() {
                    let off = matches!(&first, Value::Word(w) if w.eq_ignore_ascii_case("off"));
                    values.push(first);
                    if !off {
                        values.extend(self.value());
                        if self.peek() == Some(&Token::Comma) {
                            self.i += 1;
                            values.extend(self.value());
                            values.extend(self.value());
                        }
                    }
                }
                match target {
                    Some(t) if t < MAX_TARGETS => states.target_blends[t] = Some(values),
                    Some(_) => {}
                    None => states.blend = Some(values),
                }
            }
            "BlendOp" => {
                let mut values = Vec::new();
                if let Some(v) = self.value() {
                    values.push(v);
                }
                if self.peek() == Some(&Token::Comma) {
                    self.i += 1;
                    if let Some(v) = self.value() {
                        values.push(v);
                    }
                }
                states.blend_op = Some(values);
            }
            "ZWrite" => states.zwrite = self.value(),
            "AlphaToMask" => states.alpha_to_mask = self.value(),
            "ZClip" => states.zclip = self.value(),
            "Conservative" => states.conservative = self.value(),
            "ZTest" => states.ztest = self.value(),
            "Cull" => states.cull = self.value(),
            "Offset" => {
                let factor = self.value();
                if self.peek() == Some(&Token::Comma) {
                    self.i += 1;
                }
                let units = self.value();
                if let (Some(f), Some(u)) = (factor, units) {
                    states.offset = Some([f, u]);
                }
            }
            "ColorMask" => {
                let mask = self.value();
                // An optional render target index follows: `ColorMask 0 1`, `ColorMask RGB 2`.
                let mut target = None;
                if let Some(&Token::Num(n)) = self.peek() {
                    target = Some(n as usize);
                    self.i += 1;
                }
                match target {
                    Some(t) if t < MAX_TARGETS => states.target_color_masks[t] = mask,
                    Some(_) => {}
                    None => states.color_mask = mask,
                }
            }
            "Stencil" => {
                if self.next() != Some(Token::Open) {
                    return;
                }
                let mut s = Stencil::default();
                while let Some(t) = self.next() {
                    match t {
                        Token::Close => break,
                        Token::Word(w) => {
                            let v = self.value();
                            match stencil_setting(&w) {
                                "Ref" => s.reference = v,
                                "Comp" => s.comp = v,
                                "Pass" => s.pass = v,
                                "Fail" => s.fail = v,
                                "ZFail" => s.zfail = v,
                                "CompFront" => s.front[0] = v,
                                "PassFront" => s.front[1] = v,
                                "FailFront" => s.front[2] = v,
                                "ZFailFront" => s.front[3] = v,
                                "CompBack" => s.back[0] = v,
                                "PassBack" => s.back[1] = v,
                                "FailBack" => s.back[2] = v,
                                "ZFailBack" => s.back[3] = v,
                                "ReadMask" => s.read_mask = v,
                                "WriteMask" => s.write_mask = v,
                                _ => {}
                            }
                        }
                        _ => {}
                    }
                }
                states.stencil = Some(s);
            }
            // Fixed function.
            "Lighting" => states.fixed.lighting = Some(on(self.value())),
            "SeparateSpecular" => states.fixed.separate_specular = Some(on(self.value())),
            "ColorMaterial" => {
                if let Some(Value::Word(w)) = self.value() {
                    states.fixed.color_material = Some(w);
                }
            }
            "Color" => states.fixed.color = self.color_value(),
            "AlphaTest" => match self.value() {
                Some(Value::Word(w)) if w.eq_ignore_ascii_case("off") => {
                    states.fixed.alpha_test = Some(None)
                }
                Some(Value::Word(comparison)) => {
                    let reference = self.color_value().unwrap_or(ColorValue::Literal([0.0; 4]));
                    states.fixed.alpha_test = Some(Some((comparison, reference)));
                }
                _ => {}
            },
            "Material" => {
                if self.next() != Some(Token::Open) {
                    return;
                }
                let mut m = LightingMaterial::default();
                while let Some(t) = self.next() {
                    match t {
                        Token::Close => break,
                        Token::Word(w) => {
                            let v = self.color_value();
                            if w.eq_ignore_ascii_case("Diffuse") {
                                m.diffuse = v;
                            } else if w.eq_ignore_ascii_case("Ambient") {
                                m.ambient = v;
                            } else if w.eq_ignore_ascii_case("Specular") {
                                m.specular = v;
                            } else if w.eq_ignore_ascii_case("Emission") {
                                m.emission = v;
                            } else if w.eq_ignore_ascii_case("Shininess") {
                                m.shininess = v;
                            }
                        }
                        _ => {}
                    }
                }
                states.fixed.material = Some(m);
            }
            "BindChannels" => {
                if self.next() != Some(Token::Open) {
                    return;
                }
                let mut bindings = Vec::new();
                while let Some(t) = self.next() {
                    match t {
                        Token::Close => break,
                        Token::Word(w) if w.eq_ignore_ascii_case("Bind") => {
                            if let Some(Token::Str(source)) = self.next() {
                                if self.peek() == Some(&Token::Comma) {
                                    self.i += 1;
                                }
                                if let Some(Token::Word(target)) = self.next() {
                                    bindings.push((source, target));
                                }
                            }
                        }
                        _ => {}
                    }
                }
                states.fixed.bindings = Some(bindings);
            }
            "SetTexture" => {
                let Some(Token::Prop(texture)) = self.next() else {
                    self.skip_block();
                    return;
                };
                if self.next() != Some(Token::Open) {
                    return;
                }
                let mut stage = TextureStage {
                    texture,
                    combine: String::new(),
                    constant: None,
                };
                let mut in_combine = false;
                while let Some(t) = self.next() {
                    match t {
                        Token::Close => break,
                        Token::Word(w) if w.eq_ignore_ascii_case("combine") => in_combine = true,
                        Token::Word(w) if w.eq_ignore_ascii_case("constantColor") => {
                            in_combine = false;
                            stage.constant = self.color_value();
                        }
                        Token::Word(w) if w.eq_ignore_ascii_case("matrix") => {
                            in_combine = false;
                            self.value();
                        }
                        t if in_combine => {
                            let text = match t {
                                Token::Word(w) => w,
                                Token::Num(n) => n.to_string(),
                                Token::Prop(p) => p,
                                Token::LParen => "(".into(),
                                Token::RParen => ")".into(),
                                Token::Comma => ",".into(),
                                _ => String::new(),
                            };
                            stage.combine.push_str(&text);
                            stage.combine.push(' ');
                        }
                        _ => {}
                    }
                }
                if stage.combine.trim().is_empty() {
                    stage.combine = "texture".into();
                }
                states.fixed.stages.push(stage);
            }
            "Fog" => {
                if self.next() != Some(Token::Open) {
                    return;
                }
                while let Some(t) = self.next() {
                    match t {
                        Token::Close => break,
                        Token::Word(w) if w.eq_ignore_ascii_case("Mode") => {
                            states.fog_mode = self.value()
                        }
                        _ => {}
                    }
                }
            }
            _ => {}
        }
    }
}

/// Shaders by name (the project's Assets and packages, then Unity's built-in ones), parsed on
/// first use.
#[derive(Default)]
pub struct ShaderIndex {
    files: HashMap<String, PathBuf>,
    /// Generated shaders by their ShaderLab name without their source key (see
    /// [`generated_base`]): the most recently written file of that name, which answers to the
    /// name where no project or package shader does (a `Fallback`, `UsePass` or lookup by name).
    aliases: HashMap<String, (PathBuf, Option<std::time::SystemTime>)>,
    parsed: HashMap<String, Option<ShaderLab>>,
    /// Unselected parsed `ShaderLab` cache keyed by `(file_path, pragma_renderer)`, avoiding
    /// repeated disk reads and full ShaderLab re-parsing across `UsePass` resolution and
    /// `set_pipeline` switches.
    raw_parsed: std::sync::Mutex<HashMap<(PathBuf, &'static str), Option<ShaderLab>>>,
    /// The active render pipeline's tag (empty: built-in): which SubShader shaders run.
    pipeline: String,
    /// Roots that gain shaders while the game runs (the ShaderLab importers generate, Shader
    /// Graph's: `Library/Unbound/GeneratedShaders`), with the modification time last scanned.
    live: Vec<(PathBuf, Option<std::time::SystemTime>)>,
    /// Compatibility rules for the project's Unity release (`None` for unmeasured families).
    rules: Option<SelectionRules>,
    /// Recognizes a project's per-project Unbound directory (`unbound_project::is_unbound_dir`)
    /// so its [`GENERATED_SHADERS`] child is scanned and refreshed as a live generated root.
    is_unbound_dir: Option<fn(&Path) -> bool>,
    /// Roots originally passed to [`Self::scan_with`], retained so live asset refreshes can
    /// re-index added, modified, or removed `.shader` files without restarting the process.
    roots: Vec<PathBuf>,
    /// In-memory stripped ShaderLab texts loaded from a precompiled mobile shader bundle.
    in_memory: HashMap<PathBuf, String>,
}

/// The substitution warnings given so far: each once per process (a shader is loaded again for
/// every pipeline change, `UsePass` and selection).
static SUBSTITUTIONS_WARNED: std::sync::Mutex<std::collections::BTreeSet<String>> =
    std::sync::Mutex::new(std::collections::BTreeSet::new());

/// Whether a substitution warning is given for the first time in this process (and records it).
fn first_substitution_warning(message: &str) -> bool {
    SUBSTITUTIONS_WARNED
        .lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
        .insert(message.to_string())
}

/// Warns of a SubShader substitution unless the same was warned before.
fn warn_substitution_once(message: &str) {
    if first_substitution_warning(message) {
        tracing::warn!("{message}");
    }
}

/// The folder of Unbound's project directory where the managed side writes the ShaderLab source
/// importers generate (`ShaderUtil.CreateShaderAsset`).
pub const GENERATED_SHADERS: &str = "GeneratedShaders";

/// That folder inside Unbound's per-project directory (`unbound_project::unbound_dir`).
pub fn generated_shaders_in(unbound_dir: &Path) -> PathBuf {
    unbound_dir.join(GENERATED_SHADERS)
}

/// Whether `root` is a project's folder of generated shaders under an Unbound directory
/// recognized by `is_unbound_dir`.
pub fn is_generated_shaders_of(root: &Path, is_unbound_dir: impl Fn(&Path) -> bool) -> bool {
    root.file_name().is_some_and(|n| n == GENERATED_SHADERS)
        && root.parent().is_some_and(is_unbound_dir)
}

impl ShaderIndex {
    /// Indexes every `.shader` file below the roots (an earlier root's shader wins a name) using
    /// the measured Unity 6000.0 selection rules.
    pub fn scan(roots: &[PathBuf]) -> ShaderIndex {
        Self::scan_with(roots, Some(SelectionRules::Unity6000_0), None)
    }

    /// Indexes every `.shader` file below the roots under `rules` (`None` preserves unmeasured
    /// release-family behavior).
    pub fn scan_for(roots: &[PathBuf], rules: Option<SelectionRules>) -> ShaderIndex {
        Self::scan_with(roots, rules, None)
    }

    /// Indexes every `.shader` file below the roots under `rules`, treating any root matching
    /// [`is_generated_shaders_of`] with `is_unbound_dir` as a live generated-shaders directory.
    pub fn scan_with(
        roots: &[PathBuf],
        rules: Option<SelectionRules>,
        is_unbound_dir: Option<fn(&Path) -> bool>,
    ) -> ShaderIndex {
        let mut index = ShaderIndex {
            rules,
            is_unbound_dir,
            roots: roots.to_vec(),
            ..Default::default()
        };
        index.scan_configured_roots();
        tracing::debug!("indexed {} project shaders", index.files.len());
        index
    }

    /// Rescans all configured disk roots and clears parsed ShaderLab caches so newly imported,
    /// replaced, or deleted `.shader` files take effect immediately in a running session.
    pub fn reload(&mut self) {
        if self.roots.is_empty() && !self.in_memory.is_empty() {
            return;
        }
        self.files.clear();
        self.aliases.clear();
        self.parsed.clear();
        self.raw_parsed
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .clear();
        self.live.clear();
        self.scan_configured_roots();
        tracing::debug!("reloaded {} project shaders", self.files.len());
    }

    fn scan_configured_roots(&mut self) {
        let roots = self.roots.clone();
        for root in &roots {
            if self.is_generated_root(root) {
                self.scan_generated(root);
                self.live.push((root.clone(), modified(root)));
            } else {
                scan_dir(root, &mut self.files);
            }
        }
    }

    /// Builds an in-memory shader index from `(shader_name, virtual_path, stripped_shaderlab)`
    /// entries (e.g. from a precompiled `shaders.ushader` bundle on mobile).
    pub fn from_in_memory(
        entries: Vec<(String, PathBuf, String)>,
        rules: Option<SelectionRules>,
    ) -> ShaderIndex {
        let mut index = ShaderIndex {
            rules,
            ..Default::default()
        };
        for (name, path, source) in entries {
            index.files.entry(name).or_insert_with(|| path.clone());
            index.in_memory.insert(path, source);
        }
        tracing::debug!(
            "indexed {} in-memory precompiled shaders",
            index.files.len()
        );
        index
    }

    fn is_generated_root(&self, root: &Path) -> bool {
        self.is_unbound_dir
            .is_some_and(|check| is_generated_shaders_of(root, check))
    }

    /// Indexes the generated shaders below `dir`: each by the keyed name its file declares, and
    /// by its plain ShaderLab name the most recently written of that name (unless a project or
    /// package shader has the name). Files that declare no key were written before keys and are
    /// passed over: a graph's current source always has a file of its own.
    fn scan_generated(&mut self, dir: &Path) {
        let mut found = HashMap::new();
        scan_files(dir, &mut found, false);
        for (name, path) in found {
            let Some(base) = generated_base(&name) else {
                continue;
            };
            let written = std::fs::metadata(&path).and_then(|m| m.modified()).ok();
            let newer = match self.aliases.get(base) {
                Some((known, when)) => known != &path && written > *when,
                None => true,
            };
            if newer && (!self.files.contains_key(base) || self.aliases.contains_key(base)) {
                self.files.insert(base.to_string(), path.clone());
                self.aliases
                    .insert(base.to_string(), (path.clone(), written));
                self.parsed.retain(|key, _| Selection::parse(key).0 != base);
            }
            self.raw_parsed
                .lock()
                .unwrap_or_else(std::sync::PoisonError::into_inner)
                .retain(|(p, _), _| p != &path);
            self.files.entry(name).or_insert(path);
        }
    }

    /// Picks up shaders generated since the last look (a name not found, or found missing).
    fn rescan_live(&mut self) -> bool {
        let mut changed = false;
        let live = std::mem::take(&mut self.live);
        let mut kept = Vec::with_capacity(live.len());
        for (root, seen) in live {
            let now = modified(&root);
            if now != seen {
                self.scan_generated(&root);
                changed = true;
            }
            kept.push((root, now));
        }
        self.live = kept;
        if changed {
            self.parsed.retain(|_, lab| lab.is_some());
        }
        changed
    }

    /// The number of shader names indexed (keys a shader is also known by not counted).
    pub fn len(&self) -> usize {
        self.files
            .keys()
            .filter(|n| generated_base(n).is_none())
            .count()
    }

    /// Every indexed shader's name, sorted, without the keys shaders are also known by (each
    /// shader once).
    pub fn names(&self) -> Vec<String> {
        let mut names: Vec<String> = self
            .files
            .keys()
            .filter(|n| generated_base(n).is_none())
            .cloned()
            .collect();
        names.sort();
        names
    }

    pub fn is_empty(&self) -> bool {
        self.files.is_empty()
    }

    /// Whether the Unity 6000.0 measured SubShader selection rules are enabled for this index.
    pub fn measured_selection(&self) -> bool {
        self.rules.is_some()
    }

    /// Clones the scanned file index (`files`, `aliases`, `live`, `rules`) and indexes additional
    /// lower-priority roots (`extra_roots`) without re-walking the original roots.
    pub fn clone_scanned_with_extra_roots(&self, extra_roots: &[PathBuf]) -> ShaderIndex {
        let mut roots = self.roots.clone();
        roots.extend_from_slice(extra_roots);
        let mut index = ShaderIndex {
            files: self.files.clone(),
            aliases: self.aliases.clone(),
            parsed: HashMap::new(),
            raw_parsed: std::sync::Mutex::new(HashMap::new()),
            pipeline: String::new(),
            live: self.live.clone(),
            rules: self.rules,
            is_unbound_dir: self.is_unbound_dir,
            roots,
            in_memory: self.in_memory.clone(),
        };
        // Refresh live GeneratedShaders roots before scanning lower-priority extra roots so a
        // newly generated shader takes precedence over a same-named shader in extra_roots.
        index.rescan_live();
        for root in extra_roots {
            if index.is_generated_root(root) {
                index.scan_generated(root);
                index.live.push((root.clone(), modified(root)));
            } else {
                scan_dir(root, &mut index.files);
            }
        }
        index
    }

    /// Resolves the `.shader` file path that [`Self::get`] would load for `name` without reading
    /// or parsing the shader file.
    pub fn path_of(&mut self, name: &str) -> Option<&PathBuf> {
        let base = Selection::parse(name).0;
        if !self.live.is_empty()
            && (!self.files.contains_key(base) || self.aliases.contains_key(base))
        {
            self.rescan_live();
        }
        self.files
            .get(base)
            .or_else(|| generated_base(base).and_then(|plain| self.files.get(plain)))
            .or_else(|| self.files.get(&format!("Legacy Shaders/{base}")))
    }

    pub fn get(&mut self, name: &str) -> Option<&ShaderLab> {
        let base = Selection::parse(name).0;
        if !self.live.is_empty() && !self.files.contains_key(base) {
            self.rescan_live();
        }
        if !self.parsed.contains_key(name) {
            let mut parsed = self.load(name);
            if let Some(lab) = &mut parsed {
                self.resolve_use_passes(lab, 0);
            }
            self.parsed.insert(name.to_string(), parsed);
        }
        self.parsed.get(name).and_then(Option::as_ref)
    }

    /// The shader's first device-supported SubShader ignoring `RenderPipeline` and `LOD`
    /// (preferring one whose stages the renderer runs, as [`ShaderLab::renderer_pick`] does),
    /// with `UsePass` resolved. Used for explicit-pass draws when no SubShader matched the
    /// active pipeline or LOD limit (matching the Unity 6000.0.71f1 Editor,
    /// tests/projects/shadersubselection `pipeline.*`/`negLod.*` and tests/projects/graphicsgaps
    /// `select.lod10.drawn`).
    pub fn first_supported_subshader(&mut self, name: &str) -> Option<ShaderLab> {
        let base = Selection::parse(name).0;
        let mut lab = self.get(base)?.clone();
        let supported = || {
            lab.subshaders
                .iter()
                .enumerate()
                .filter(|(_, sub)| !sub.unsupported)
        };
        let picked = supported()
            .find(|(_, sub)| !sub.uses_unsupported_stage())
            .or_else(|| supported().next())
            .map(|(i, _)| i)?;
        let sub = &lab.subshaders[picked];
        lab.has_subshader = true;
        lab.tags = sub.tags.clone();
        lab.passes = sub.passes.clone();
        lab.selected_dropped = sub.dropped.clone();
        self.resolve_use_passes(&mut lab, 0);
        Some(lab)
    }

    /// All source SubShaders, independent of the current pipeline and maximum LOD.
    /// This cold path is used by global shader preparation; ordinary draws keep their selection.
    pub fn warmup_sources(&mut self, name: &str) -> Option<(Vec<ShaderLab>, Option<String>)> {
        let mut lab = self.get(name)?.clone();
        let fallback = lab.fallback.clone();
        let subs = std::mem::take(&mut lab.subshaders);
        let mut sources = Vec::with_capacity(subs.len());
        for sub in subs {
            let mut selected = lab.clone();
            selected.passes = sub.passes;
            selected.selected_dropped = sub.dropped;
            selected.tags = sub.tags;
            selected.has_subshader = true;
            self.resolve_use_passes(&mut selected, 0);
            sources.push(selected);
        }
        Some((sources, fallback))
    }

    /// The shader a name stands for, its SubShader picked under the active pipeline and the
    /// name's [`Selection`].
    fn load(&self, name: &str) -> Option<ShaderLab> {
        self.load_at(name, 0)
    }

    fn load_at(&self, name: &str, depth: u32) -> Option<ShaderLab> {
        let (base, selection) = Selection::parse(name);
        // Unity still answers to the legacy shaders' old names (`Fallback "VertexLit"`).
        // A key no file has (a source changed since the scan) falls back to its plain name.
        let path = self
            .files
            .get(base)
            .or_else(|| generated_base(base).and_then(|plain| self.files.get(plain)))
            .or_else(|| self.files.get(&format!("Legacy Shaders/{base}")))?;
        let renderer = unbound_graphics::current_device().pragma_renderer();
        let mut lab = self.load_raw_parsed(path, renderer)?;
        // Found by its content key: known by that name (what the renderer reports drawing).
        if lab.name != base && generated_base(base) == Some(lab.name.as_str()) {
            lab.name = base.to_string();
        }
        if self.measured_selection() && depth <= 4 {
            self.filter_use_pass_siblings(&mut lab, renderer, depth);
        }
        lab.select_with(&self.pipeline, &selection);
        let device = unbound_graphics::current_device();
        if let Some(substitution) = lab.substitution(&self.pipeline, &selection, device) {
            warn_substitution_once(&substitution.message(&lab.name, Some(&self.pipeline), device));
        }
        Some(lab)
    }

    fn load_raw_parsed(&self, path: &Path, renderer: &'static str) -> Option<ShaderLab> {
        let key = (path.to_path_buf(), renderer);
        if let Some(hit) = self
            .raw_parsed
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .get(&key)
        {
            return hit.clone();
        }
        // Read as the scan reads it: bytes that are not UTF-8 (in comments) do not hide it.
        let parsed = if let Some(text) = self.in_memory.get(path) {
            ShaderLab::parse_file_for_rules(text, path, renderer, self.rules)
        } else {
            std::fs::read(path).ok().and_then(|bytes| {
                let text = String::from_utf8_lossy(&bytes);
                ShaderLab::parse_file_for_rules(&text, path, renderer, self.rules)
            })
        };
        self.raw_parsed
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
            .insert(key, parsed.clone());
        parsed
    }

    /// Drops runnable `UsePass` entries whose resolved target shares a dropped built-in
    /// `LightMode` or render path with a device-excluded pass in the same SubShader (matches the
    /// Unity 6000.0.71f1 Editor, tests/projects/shadersubselection `excluded.MixedPrepassUsePass`).
    fn filter_use_pass_siblings(&self, lab: &mut ShaderLab, renderer: &str, depth: u32) {
        let mut drop_indices: Vec<(usize, Vec<usize>)> = Vec::new();
        for (sub_idx, sub) in lab.subshaders.iter().enumerate() {
            if sub.dropped.is_empty() || sub.passes.iter().all(|p| p.use_pass.is_none()) {
                continue;
            }
            let mut dropped_here = Vec::new();
            for (pass_idx, pass) in sub.passes.iter().enumerate() {
                let Some((shader, pass_name)) =
                    pass.use_pass.as_deref().and_then(|t| t.rsplit_once('/'))
                else {
                    continue;
                };
                if let Some(resolved) =
                    self.resolve_use_pass_targets(Some(lab), shader, pass_name, depth + 1)
                    && resolved.iter().all(|p| {
                        pass_dropped_by_excluded_siblings(&sub.dropped, pass_light_mode(p))
                    })
                {
                    dropped_here.push(pass_idx);
                }
            }
            if !dropped_here.is_empty() {
                drop_indices.push((sub_idx, dropped_here));
            }
        }
        for (sub_idx, dropped_here) in drop_indices {
            let sub = &mut lab.subshaders[sub_idx];
            let mut kept = Vec::with_capacity(sub.passes.len());
            for (i, pass) in std::mem::take(&mut sub.passes).into_iter().enumerate() {
                if dropped_here.contains(&i) {
                    sub.dropped.push(pass);
                } else {
                    kept.push(pass);
                }
            }
            if kept.len() == 1 && kept[0].grab.is_some() {
                sub.dropped.extend(kept.drain(..));
            }
            sub.passes = kept;
            sub.unsupported = !sub.declared.is_empty() && sub.passes.is_empty();
            sub.unsupported_stages.clear();
            for stage in sub
                .passes
                .iter()
                .flat_map(|pass| pass.unsupported_stages_for(renderer))
            {
                if !sub.unsupported_stages.contains(&stage) {
                    sub.unsupported_stages.push(stage);
                }
            }
        }
    }

    /// Resolves `UsePass "shader/pass_name"` by searching supported SubShaders of `shader` in
    /// order for the first one containing any matching pass (resolving chained `UsePass` entries
    /// within each SubShader before advancing, up to depth 4) and returning all matching passes
    /// from that SubShader in declaration order (matches the Unity 6000.0.71f1 Editor,
    /// tests/projects/shadersubselection `excluded.UsePassDupUser`/`UsePassChainUser`). Shared by
    /// sibling exclusion filtering and rendering `UsePass` expansion.
    fn resolve_use_pass_targets(
        &self,
        current: Option<&ShaderLab>,
        shader: &str,
        pass_name: &str,
        depth: u32,
    ) -> Option<Vec<PassInfo>> {
        if depth > 4 {
            return None;
        }
        let owned;
        let target_lab = if let Some(cur) = current.filter(|c| c.name == shader) {
            cur
        } else {
            owned = self.load_at(shader, depth)?;
            if owned.drops_pass(pass_name) {
                return None;
            }
            &owned
        };
        for sub in target_lab.subshaders.iter().filter(|s| !s.unsupported) {
            let mut matched = Vec::new();
            for pass in &sub.passes {
                if let Some(next) = &pass.use_pass {
                    let Some((next_shader, next_pass)) = next.rsplit_once('/') else {
                        continue;
                    };
                    if let Some(expanded) = self.resolve_use_pass_targets(
                        Some(target_lab),
                        next_shader,
                        next_pass,
                        depth + 1,
                    ) {
                        for p in expanded {
                            if p.name.eq_ignore_ascii_case(pass_name)
                                && (sub.dropped.is_empty()
                                    || !pass_dropped_by_excluded_siblings(
                                        &sub.dropped,
                                        pass_light_mode(&p),
                                    ))
                            {
                                matched.push(p);
                            }
                        }
                    }
                } else if pass.name.eq_ignore_ascii_case(pass_name) {
                    matched.push(pass.clone());
                }
            }
            if !matched.is_empty() {
                return Some(matched);
            }
        }
        None
    }

    /// Every SubShader substitution of the indexed shaders ([`ShaderLab::substitution`]) on
    /// `device`, under the built-in pipeline and each pipeline a SubShader is tagged for: one
    /// warning text each, sorted, and whether the Editor's pick is not measured (what `unbound
    /// doctor` lists).
    pub fn substitutions(&self, device: unbound_graphics::GraphicsDevice) -> Vec<(String, bool)> {
        let mut paths: Vec<&PathBuf> = self.files.values().collect();
        paths.sort();
        paths.dedup();
        let mut found = std::collections::BTreeSet::new();
        for path in paths {
            let Ok(bytes) = std::fs::read(path) else {
                continue;
            };
            let text = String::from_utf8_lossy(&bytes);
            let Some(lab) =
                ShaderLab::parse_file_for_rules(&text, path, device.pragma_renderer(), self.rules)
            else {
                continue;
            };
            if lab.subshaders.iter().all(|s| !s.uses_unsupported_stage()) {
                continue;
            }
            let mut pipelines = vec![String::new()];
            for sub in &lab.subshaders {
                if let Some(tag) = sub.tags.get("RenderPipeline") {
                    for name in pipeline_tag_names(tag) {
                        if !pipelines.iter().any(|p| p == name) {
                            pipelines.push(name.to_string());
                        }
                    }
                }
            }
            let tagged = pipelines.len() > 1;
            for pipeline in &pipelines {
                if let Some(s) = lab.substitution(pipeline, &Selection::default(), device) {
                    found.insert((
                        s.message(&lab.name, tagged.then_some(pipeline.as_str()), device),
                        s.unmeasured(),
                    ));
                }
            }
        }
        found.into_iter().collect()
    }

    /// The active render pipeline's tag. Returns whether it changed (shaders then select their
    /// SubShaders again).
    pub fn set_pipeline(&mut self, tag: &str) -> bool {
        if self.pipeline == tag {
            return false;
        }
        self.pipeline = tag.to_string();
        self.parsed.clear();
        true
    }

    pub fn pipeline(&self) -> &str {
        &self.pipeline
    }

    pub fn roots(&self) -> &[PathBuf] {
        &self.roots
    }

    /// Replaces `UsePass` passes by the named passes (`"Shader/PASS"`, pass names compared
    /// case-insensitively as Unity does); one naming a pass the device does not run goes with
    /// it.
    fn resolve_use_passes(&self, lab: &mut ShaderLab, depth: u32) {
        if depth > 4 || lab.passes.iter().all(|p| p.use_pass.is_none()) {
            return;
        }
        let passes = std::mem::take(&mut lab.passes);
        for mut pass in passes {
            let target = pass
                .use_pass
                .as_deref()
                .and_then(|t| t.rsplit_once('/'))
                .map(|(shader, name)| (shader.to_string(), name.to_string()));
            if let Some((shader, pass_name)) = target
                && let Some(mut other) = self.load_at(&shader, depth + 1)
            {
                if other.drops_pass(&pass_name) {
                    continue;
                }
                if self.measured_selection() {
                    if let Some(found_list) =
                        self.resolve_use_pass_targets(Some(&other), &shader, &pass_name, depth + 1)
                    {
                        let use_pass = pass.use_pass.take();
                        for mut found in found_list {
                            if !lab.selected_dropped.is_empty()
                                && pass_dropped_by_excluded_siblings(
                                    &lab.selected_dropped,
                                    pass_light_mode(&found),
                                )
                            {
                                continue;
                            }
                            found.use_pass = use_pass.clone();
                            lab.passes.push(found);
                        }
                        continue;
                    }
                } else {
                    self.resolve_use_passes(&mut other, depth + 1);
                    if let Some(found) = other
                        .passes
                        .iter()
                        .find(|p| p.name.eq_ignore_ascii_case(&pass_name))
                    {
                        // The pass itself, its name included (a UsePass pass keeps the target's name).
                        let use_pass = pass.use_pass.take();
                        pass = found.clone();
                        pass.use_pass = use_pass;
                    }
                }
            }
            lab.passes.push(pass);
        }
    }
}

fn modified(dir: &Path) -> Option<std::time::SystemTime> {
    std::fs::metadata(dir).and_then(|m| m.modified()).ok()
}

/// Indexes the `.shader` files below `dir` by the name each declares (the first found keeps a
/// name) and by their content key (see [`content_key`]), which a project shader's material
/// names it by.
fn scan_dir(dir: &Path, files: &mut HashMap<String, PathBuf>) {
    scan_files(dir, files, true);
}

fn collect_shader_paths(dir: &Path) -> Vec<PathBuf> {
    use rayon::prelude::*;

    let Ok(entries) = std::fs::read_dir(dir) else {
        return Vec::new();
    };
    let mut items: Vec<(std::ffi::OsString, PathBuf, bool)> = Vec::new();
    for entry in entries.flatten() {
        let Ok(kind) = entry.file_type() else {
            continue;
        };
        if kind.is_dir() {
            let name = entry.file_name();
            let lossy = name.to_string_lossy();
            // Unity ignores hidden folders and `~` folders.
            if lossy.starts_with('.') || lossy.ends_with('~') {
                continue;
            }
            items.push((name, entry.path(), true));
        } else {
            let path = entry.path();
            if path.extension().is_some_and(|e| e == "shader") {
                items.push((entry.file_name(), path, false));
            }
        }
    }
    if items.is_empty() {
        return Vec::new();
    }
    // In name order: of files that declare one name, the first by path keeps the plain name
    // (deterministic; which one Unity takes there is not measured).
    items.sort_by(|a, b| a.0.cmp(&b.0));

    let dir_count = items.iter().filter(|(_, _, is_dir)| *is_dir).count();
    if dir_count >= 2 {
        // Rayon `into_par_iter().flat_map()` preserves exact sorted item order.
        items
            .into_par_iter()
            .flat_map(|(_, path, is_dir)| {
                if is_dir {
                    collect_shader_paths(&path)
                } else {
                    vec![path]
                }
            })
            .collect()
    } else {
        let mut out = Vec::new();
        for (_, path, is_dir) in items {
            if is_dir {
                out.extend(collect_shader_paths(&path));
            } else {
                out.push(path);
            }
        }
        out
    }
}

fn scan_files(dir: &Path, files: &mut HashMap<String, PathBuf>, content_keys: bool) {
    use rayon::prelude::*;

    let paths = collect_shader_paths(dir);
    if paths.is_empty() {
        return;
    }
    let read_entry = |path: PathBuf| -> Option<(String, Option<String>, PathBuf)> {
        let bytes = std::fs::read(&path).ok()?;
        let name = match std::str::from_utf8(&bytes) {
            Ok(text) => shader_name(text)?,
            Err(_) => shader_name(&String::from_utf8_lossy(&bytes))?,
        };
        let key = content_keys.then(|| content_key(&name, &bytes));
        Some((name, key, path))
    };
    let parsed: Vec<_> = if paths.len() >= 4 {
        paths.into_par_iter().filter_map(read_entry).collect()
    } else {
        paths.into_iter().filter_map(read_entry).collect()
    };
    for (name, key, path) in parsed {
        if let Some(key) = key {
            files.entry(key).or_insert_with(|| path.clone());
        }
        files.entry(name).or_insert(path);
    }
}

/// The name a project or package shader file is known by to the renderer: its declared name
/// joined with the FNV-1a 64-bit hash of its bytes (the managed side's `Shader.ContentKey`), so
/// files that share a name each draw their own source, as Unity draws each material with its
/// own shader (tests/projects/shadernames).
pub fn content_key(name: &str, bytes: &[u8]) -> String {
    let mut hash: u64 = 0xcbf2_9ce4_8422_2325;
    for &b in bytes {
        hash ^= u64::from(b);
        hash = hash.wrapping_mul(0x0000_0100_0000_01b3);
    }
    format!("{name}#{hash:016x}")
}

/// The ShaderLab name of a generated shader's keyed name (`Name#` and 16 hexadecimal digits of
/// its source's hash, as the managed side's GeneratedShaders writes it); None for other names.
pub fn generated_base(name: &str) -> Option<&str> {
    const KEY: usize = 16;
    let at = name.len().checked_sub(KEY + 1)?;
    let (base, key) = name.split_at(at);
    let digits = key.strip_prefix('#')?;
    (!base.is_empty() && digits.len() == KEY && digits.bytes().all(|b| b.is_ascii_hexdigit()))
        .then_some(base)
}

/// The `Shader "Name"` declaration of a file (case-insensitive).
fn shader_name(text: &str) -> Option<String> {
    crate::shader_tags::declared_shader_name(text).map(str::to_string)
}

/// The render pipelines' own shader tags (URP's and HDRP's `renderPipelineShaderTag`). The
/// Editor keeps one spelling per tag name whatever the case, the first it reads; with URP
/// installed its tag is read before a project's shaders (measured), HDRP's or URP's without the
/// package is not measured.
const PIPELINE_TAGS: [&str; 2] = ["UniversalPipeline", "HDRenderPipeline"];

/// The pipelines a `RenderPipeline` tag names: its comma-separated parts, a render pipeline's
/// own tag in another case reading as its spelling ([`PIPELINE_TAGS`]).
fn pipeline_tag_names(tag: &str) -> impl Iterator<Item = &str> {
    tag.split(',').filter(|p| !p.is_empty()).map(|part| {
        PIPELINE_TAGS
            .iter()
            .find(|t| t.eq_ignore_ascii_case(part))
            .copied()
            .unwrap_or(part)
    })
}

/// Whether a SubShader with this `RenderPipeline` tag runs under the pipeline tag: one without
/// the tag, or whose tag lists no name, runs under any; otherwise a comma-separated name of the
/// tag must equal a comma-separated name of the pipeline tag as written (no trimming, in case),
/// a render pipeline's own tag in another case reading as its spelling ([`PIPELINE_TAGS`]).
/// Matches the Unity 6000.0.71f1 Editor, tests/projects/graphicsgaps `select.*` (the managed
/// queries' `ShaderDeclarations.RunsUnder` is the same rule).
pub fn runs_under(tag: Option<&str>, pipeline: &str) -> bool {
    let Some(tag) = tag else { return true };
    let mut named = false;
    for name in pipeline_tag_names(tag) {
        named = true;
        if pipeline
            .split(',')
            .any(|active| !active.is_empty() && active == name)
        {
            return true;
        }
    }
    !named
}

#[cfg(test)]
#[path = "shaderlab_tests.rs"]
mod tests;
