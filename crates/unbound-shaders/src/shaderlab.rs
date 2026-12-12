//! A reader for the parts of ShaderLab the renderer needs: a shader's name, its properties'
//! defaults, `Fallback`, and the passes of the SubShader the built-in render pipeline runs: each
//! one's render states (Blend, BlendOp, ZWrite, ZTest, Cull, ColorMask, Offset, Stencil, Tags),
//! its program (CG/HLSL, a surface shader's, or the fixed-function commands). State values may be
//! literals or `[_Property]` references, resolved per material.
pub use crate::fixed::{ColorValue, FixedFunction, LightingMaterial, TextureStage};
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
    /// `Fog { Mode ... }`, retained for declaration metadata; rendering is unchanged.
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
    let mut states = States::default();
    states.blend = Some(if fade {
        vec![word("SrcAlpha"), word("One")]
    } else {
        vec![word("One"), word("One")]
    });
    states.zwrite = Some(word("Off"));
    states.tags.insert("LightMode".into(), "ForwardAdd".into());
    Some(states)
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
                            let options: Vec<String> = surface_words.into_iter().skip(2).collect();
                            // Preserve generated passes in their public index space, including
                            // passes that this renderer cannot execute yet.
                            program.surface = true;
                            for generated in crate::keywords::surface_passes(&options) {
                                let mut states = match generated.light_mode {
                                    "ForwardBase" => surface_states(&program.code),
                                    "ForwardAdd" => {
                                        surface_add_states(&program.code).unwrap_or_default()
                                    }
                                    _ => States::default(),
                                };
                                states
                                    .tags
                                    .insert("LightMode".into(), generated.light_mode.into());
                                passes.push(PassInfo {
                                    name: generated.name.into(),
                                    states,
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
                    "Pass" => passes.push(self.pass()),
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
                            ..Default::default()
                        });
                    }
                    other => self.state(other, &mut states),
                },
                _ => {}
            }
        }
        self.includes.truncate(scope);
        // States set after a pass apply to it too: ShaderLab states are SubShader-wide.
        sub.tags = states.tags.clone();
        sub.declared = passes
            .into_iter()
            .map(|mut pass| {
                if pass.use_pass.is_none() {
                    pass.own_tags = pass.states.tags.clone();
                    pass.states = states.overlay(&pass.states);
                }
                pass
            })
            .collect();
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
            ..Default::default()
        };
        for root in roots {
            if index.is_generated_root(root) {
                index.scan_generated(root);
                index.live.push((root.clone(), modified(root)));
            } else {
                scan_dir(root, &mut index.files);
            }
        }
        tracing::debug!("indexed {} project shaders", index.files.len());
        index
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
        let mut index = ShaderIndex {
            files: self.files.clone(),
            aliases: self.aliases.clone(),
            parsed: HashMap::new(),
            raw_parsed: std::sync::Mutex::new(HashMap::new()),
            pipeline: String::new(),
            live: self.live.clone(),
            rules: self.rules,
            is_unbound_dir: self.is_unbound_dir,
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

fn scan_files(dir: &Path, files: &mut HashMap<String, PathBuf>, content_keys: bool) {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    // In name order: of files that declare one name, the first by path keeps the plain name
    // (deterministic; which one Unity takes there is not measured).
    let mut entries: Vec<_> = entries.flatten().collect();
    entries.sort_by_key(|e| e.file_name());
    for entry in entries {
        let path = entry.path();
        let Ok(kind) = entry.file_type() else {
            continue;
        };
        if kind.is_dir() {
            let name = entry.file_name();
            let name = name.to_string_lossy();
            // Unity ignores hidden folders and `~` folders.
            if name.starts_with('.') || name.ends_with('~') {
                continue;
            }
            scan_files(&path, files, content_keys);
        } else if path.extension().is_some_and(|e| e == "shader")
            && let Ok(bytes) = std::fs::read(&path)
            && let Some(name) = shader_name(&String::from_utf8_lossy(&bytes))
        {
            if content_keys {
                files
                    .entry(content_key(&name, &bytes))
                    .or_insert(path.clone());
            }
            files.entry(name).or_insert(path);
        }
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
mod tests {

    /// The managed queries' rule (ShaderDeclarations.RunsUnder), canonical
    /// tests/projects/graphicsgaps `select.*`.
    #[test]
    fn pipeline_tags_match_by_name() {
        for (tag, pipeline, runs) in [
            (None, "", true),
            (Some(""), "Foo", true),
            (Some("UniversalPipeline"), "", false),
            (Some("UniversalPipeline"), "UniversalPipeline,Foo", true),
            (Some("UniversalPipeline"), "Foo, UniversalPipeline", false),
            (Some(" UniversalPipeline"), "Foo, UniversalPipeline", true),
            (Some("universalpipeline"), "UniversalPipeline", true),
            (Some("UniversalPipeline"), "universalpipeline", false),
            (
                Some("UniversalPipeline,HDRenderPipeline"),
                "HDRenderPipeline",
                true,
            ),
            (Some("foo"), "Foo", false),
            (Some(" "), "", false),
        ] {
            assert_eq!(
                runs_under(tag, pipeline),
                runs,
                "{tag:?} under {pipeline:?}"
            );
        }
        let mut lab = ShaderLab::parse(
            r#"Shader "T" { SubShader { Tags { "RenderPipeline"="HDRenderPipeline,UniversalPipeline" } Pass { ColorMask R } } SubShader { Pass { ColorMask G } } }"#,
        )
        .unwrap();
        lab.select("UniversalPipeline");
        assert_eq!(
            lab.tags.get("RenderPipeline").map(String::as_str),
            Some("HDRenderPipeline,UniversalPipeline")
        );
        lab.select(" UniversalPipeline");
        assert!(lab.tags.get("RenderPipeline").is_none());
    }
    use super::*;

    #[test]
    fn a_pass_whose_program_excludes_the_device_is_dropped() {
        let source = "Shader \"R\" { SubShader { \
            Pass { Name \"Forward\" Tags { \"LightMode\"=\"UniversalForward\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } \
            Pass { Name \"GBuffer\" Tags { \"LightMode\"=\"UniversalGBuffer\" } HLSLPROGRAM\n#pragma exclude_renderers gles3 glcore\n#pragma vertex v\nENDHLSL } \
            Pass { Name \"D3DOnly\" Tags { \"LightMode\"=\"CustomD3D\" } HLSLPROGRAM\n  #  pragma only_renderers d3d11 // tessellation\nENDHLSL } \
            Pass { Name \"Comment\" Tags { \"LightMode\"=\"UniversalForward\" } HLSLPROGRAM\n// #pragma exclude_renderers glcore\nENDHLSL } } \
            SubShader { Pass { Name \"Fallback\" } } }";
        let names = |lab: &ShaderLab| {
            lab.passes
                .iter()
                .map(|p| p.name.clone())
                .collect::<Vec<_>>()
        };

        // On OpenGL Core and Vulkan a SubShader with a geometry-shader pass runs directly;
        // on Metal it is skipped for a fallback SubShader.
        let geom = "Shader \"G\" { SubShader { \
            Pass { Name \"Terrain\" HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } \
            Pass { Name \"Mesh\" HLSLPROGRAM\n#pragma vertex v\n#pragma geometry g\n#pragma fragment f\nENDHLSL } } \
            SubShader { \
            Pass { Name \"Terrain\" HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } \
            Pass { Name \"MeshFallback\" HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } } }";
        for renderer in ["glcore", "vulkan"] {
            let lab = ShaderLab::parse_file_for(geom, Path::new(""), renderer).unwrap();
            assert!(!lab.subshaders[0].unsupported);
            assert!(!lab.subshaders[0].uses_unsupported_stage());
            assert_eq!(names(&lab), vec!["Terrain", "Mesh"]);
        }
        let lab_metal = ShaderLab::parse_file_for(geom, Path::new(""), "metal").unwrap();
        assert!(!lab_metal.subshaders[0].unsupported);
        assert!(lab_metal.subshaders[0].uses_unsupported_stage());
        assert!(!lab_metal.subshaders[1].uses_unsupported_stage());
        assert_eq!(names(&lab_metal), vec!["Terrain", "MeshFallback"]);

        let names = |lab: &ShaderLab| {
            lab.passes
                .iter()
                .map(|p| p.name.clone())
                .collect::<Vec<_>>()
        };
        let glcore = ShaderLab::parse_file_for(source, Path::new(""), "glcore").unwrap();
        assert_eq!(names(&glcore), ["Forward", "Comment"]);
        let vulkan = ShaderLab::parse_file_for(source, Path::new(""), "vulkan").unwrap();
        assert_eq!(names(&vulkan), ["Forward", "GBuffer", "Comment"]);
        let d3d = ShaderLab::parse_file_for(source, Path::new(""), "d3d11").unwrap();
        assert_eq!(names(&d3d), ["Forward", "GBuffer", "D3DOnly", "Comment"]);
        // A SubShader whose every pass the device drops is passed over.
        let only = "Shader \"O\" { SubShader { Pass { Name \"A\" HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } } \
            SubShader { Pass { Name \"B\" } } }";
        let lab = ShaderLab::parse_file_for(only, Path::new(""), "glcore").unwrap();
        assert!(lab.subshaders[0].unsupported);
        assert_eq!(names(&lab), ["B"]);
        let lab = ShaderLab::parse_file_for(only, Path::new(""), "d3d11").unwrap();
        assert_eq!(names(&lab), ["A"]);
    }

    #[test]
    fn mixed_pass_exclusion_rules_and_negative_lod_match_unity() {
        let names = |lab: &ShaderLab| {
            lab.passes
                .iter()
                .map(|p| p.name.clone())
                .collect::<Vec<_>>()
        };
        // Untagged excluded pass rejects the entire SubShader.
        let untagged = "Shader \"U\" { SubShader { \
            Pass { Name \"DropUntagged\" HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } \
            Pass { Name \"KeepCustom\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } \
            SubShader { Pass { Name \"Sub1\" } } }";
        let lab = ShaderLab::parse_file_for(untagged, Path::new(""), "glcore").unwrap();
        assert!(lab.subshaders[0].unsupported);
        assert_eq!(names(&lab), ["Sub1"]);

        // Vertex / VertexLM / VertexLMRGBM excluded passes reject the entire SubShader (measured 6000.0).
        for mode in ["Vertex", "VertexLM", "VertexLMRGBM"] {
            let v = format!(
                "Shader \"V\" {{ SubShader {{ \
                Pass {{ Name \"DropV\" Tags {{ \"LightMode\"=\"{mode}\" }} HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL }} \
                Pass {{ Name \"KeepC\" Tags {{ \"LightMode\"=\"CustomMode\" }} HLSLPROGRAM\n#pragma vertex v\nENDHLSL }} }} \
                SubShader {{ Pass {{ Name \"Sub1\" }} }} }}"
            );
            let lab = ShaderLab::parse_file_for(&v, Path::new(""), "glcore").unwrap();
            assert!(lab.subshaders[0].unsupported, "{mode}");
            assert_eq!(names(&lab), ["Sub1"], "{mode}");
        }

        // Excluded Always / Deferred / Meta / MotionVectors / PrepassBase / PrepassFinal drop
        // same-mode siblings while keeping other modes and custom passes (measured 6000.0).
        for mode in [
            "Always",
            "Deferred",
            "Meta",
            "MotionVectors",
            "PrepassBase",
            "PrepassFinal",
        ] {
            let s = format!(
                "Shader \"M\" {{ SubShader {{ \
                Pass {{ Name \"Drop0\" Tags {{ \"LightMode\"=\"{mode}\" }} HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL }} \
                Pass {{ Name \"Sib1\" Tags {{ \"LightMode\"=\"{mode}\" }} HLSLPROGRAM\n#pragma vertex v\nENDHLSL }} \
                Pass {{ Name \"KeepC\" Tags {{ \"LightMode\"=\"CustomMode\" }} HLSLPROGRAM\n#pragma vertex v\nENDHLSL }} }} }}"
            );
            let lab = ShaderLab::parse_file_for(&s, Path::new(""), "glcore").unwrap();
            assert!(!lab.subshaders[0].unsupported, "{mode}");
            assert_eq!(names(&lab), ["KeepC"], "{mode}");
        }

        // SubShader-level LightMode is inherited by an untagged excluded pass (measured 6000.0).
        let sub_tag_conflict = "Shader \"ST\" { SubShader { Tags { \"LightMode\"=\"Meta\" } \
            Pass { Name \"DropUntagged\" HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } \
            Pass { Name \"KeepCustom\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } \
            SubShader { Pass { Name \"Sub1\" } } }";
        let lab = ShaderLab::parse_file_for(sub_tag_conflict, Path::new(""), "glcore").unwrap();
        assert!(!lab.subshaders[0].unsupported);
        assert_eq!(names(&lab), ["KeepCustom"]);

        // Excluded SRPDefaultUnlit drops only the excluded pass, keeping same-mode and custom siblings.
        let srp_unlit = "Shader \"SU\" { SubShader { \
            Pass { Name \"Drop0\" Tags { \"LightMode\"=\"SRPDefaultUnlit\" } HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } \
            Pass { Name \"Sib1\" Tags { \"LightMode\"=\"SRPDefaultUnlit\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } \
            Pass { Name \"KeepC\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } }";
        let lab = ShaderLab::parse_file_for(srp_unlit, Path::new(""), "glcore").unwrap();
        assert!(!lab.subshaders[0].unsupported);
        assert_eq!(names(&lab), ["Sib1", "KeepC"]);

        // Excluded ForwardAdd also drops sibling ForwardBase in the same render path (measured 6000.0),
        // while an unmeasured release family (`rules = None`) preserves ForwardBase.
        let fwd = "Shader \"F\" { SubShader { \
            Pass { Name \"FwdBase\" Tags { \"LightMode\"=\"ForwardBase\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } \
            Pass { Name \"FwdAdd\" Tags { \"LightMode\"=\"ForwardAdd\" } HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } } \
            SubShader { Pass { Name \"Sub1\" } } }";
        let lab = ShaderLab::parse_file_for(fwd, Path::new(""), "glcore").unwrap();
        assert!(lab.subshaders[0].unsupported);
        assert_eq!(names(&lab), ["Sub1"]);
        let unm = ShaderLab::parse_file_for_rules(fwd, Path::new(""), "glcore", None).unwrap();
        assert!(!unm.subshaders[0].unsupported);
        assert_eq!(names(&unm), ["FwdBase"]);

        // Excluded ShadowCaster drops sibling ShadowCaster passes and keeps ForwardBase.
        let shadow = "Shader \"S\" { SubShader { \
            Pass { Name \"Shadow0\" Tags { \"LightMode\"=\"ShadowCaster\" } HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } \
            Pass { Name \"Shadow1\" Tags { \"LightMode\"=\"ShadowCaster\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } \
            Pass { Name \"FwdBase\" Tags { \"LightMode\"=\"ForwardBase\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } \
            SubShader { Pass { Name \"Sub1\" } } }";
        let lab = ShaderLab::parse_file_for(shadow, Path::new(""), "glcore").unwrap();
        assert!(!lab.subshaders[0].unsupported);
        assert_eq!(names(&lab), ["FwdBase"]);

        // Excluded custom SRP LightMode drops only that pass, keeping siblings with the same mode.
        let srp = "Shader \"C\" { SubShader { \
            Pass { Name \"Drop0\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } \
            Pass { Name \"Keep1\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } \
            Pass { Name \"Keep2\" Tags { \"LightMode\"=\"OtherMode\" } HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } }";
        let lab = ShaderLab::parse_file_for(srp, Path::new(""), "glcore").unwrap();
        assert!(!lab.subshaders[0].unsupported);
        assert_eq!(names(&lab), ["Keep1", "Keep2"]);

        // Lone remaining GrabPass after dropping other passes makes the SubShader unsupported.
        let grab = "Shader \"G\" { SubShader { \
            GrabPass {} \
            Pass { Name \"Drop0\" Tags { \"LightMode\"=\"CustomMode\" } HLSLPROGRAM\n#pragma only_renderers d3d11\nENDHLSL } } \
            SubShader { Pass { Name \"Sub1\" } } }";
        let lab = ShaderLab::parse_file_for(grab, Path::new(""), "glcore").unwrap();
        assert!(lab.subshaders[0].unsupported);
        assert_eq!(names(&lab), ["Sub1"]);

        // Negative LOD limits are preserved as signed i32 and reject LOD 0 SubShaders.
        let (base, sel) = Selection::parse("Probe/Neg|lod=-2");
        assert_eq!((base, sel.max_lod), ("Probe/Neg", Some(-2)));
        let mut lod_lab = ShaderLab::parse(
            "Shader \"Probe/Neg\" { SubShader { LOD 200 Pass { Name \"A\" } } SubShader { LOD 0 Pass { Name \"B\" } } }",
        )
        .unwrap();
        lod_lab.select_with("", &sel);
        assert!(!lod_lab.has_subshader);
        lod_lab.select_with("", &Selection::parse("Probe/Neg|lod=0").1);
        assert!(lod_lab.has_subshader);
        assert_eq!(names(&lod_lab), ["B"]);

        // Unmeasured release family (`rules = None`): clamps negative LOD to 0 as before.
        let mut unm_lod = ShaderLab::parse_file_for_rules(
            "Shader \"Probe/Neg\" { SubShader { LOD 200 Pass { Name \"A\" } } SubShader { LOD 0 Pass { Name \"B\" } } }",
            Path::new(""),
            "glcore",
            None,
        )
        .unwrap();
        unm_lod.select_with("", &sel);
        assert!(unm_lod.has_subshader);
        assert_eq!(names(&unm_lod), ["B"]);
    }

    #[test]
    fn project_shaders_of_one_name_answer_to_their_content_keys() {
        let root =
            std::env::temp_dir().join(format!("unbound-content-keys-{}", std::process::id()));
        let (a, b) = (root.join("A"), root.join("B"));
        std::fs::create_dir_all(&a).unwrap();
        std::fs::create_dir_all(&b).unwrap();
        let first = "Shader \"Unbound/Dup\" { SubShader { Pass { Name \"First\" } } }";
        let second = "Shader \"Unbound/Dup\" { SubShader { Pass { Name \"Second\" } } }";
        std::fs::write(a.join("Dup.shader"), first).unwrap();
        std::fs::write(b.join("Dup.shader"), second).unwrap();
        // A file whose comment is not UTF-8 is found by its key and loads.
        let latin = b"// caf\xe9\nShader \"Unbound/Latin\" { SubShader { Pass { Name \"L\" } } }";
        std::fs::write(a.join("Latin.shader"), latin).unwrap();
        let mut index = ShaderIndex::scan(std::slice::from_ref(&root));
        let latin_key = content_key("Unbound/Latin", latin);
        assert_eq!(index.get(&latin_key).unwrap().passes[0].name, "L");
        // Keys are not listed as names of their own; the first file by path keeps the name.
        assert_eq!(index.names(), ["Unbound/Dup", "Unbound/Latin"]);
        let key = content_key("Unbound/Dup", second.as_bytes());
        // The known FNV-1a 64 value of the empty input, as the managed side computes it.
        assert_eq!(content_key("N", b""), "N#cbf29ce484222325");
        assert_eq!(content_key("N", b"a"), "N#af63dc4c8601ec8c");
        let lab = index.get(&key).unwrap();
        assert_eq!(lab.passes[0].name, "Second");
        assert_eq!(lab.name, key);
        assert!(index.get(&format!("{key}|lod=100")).is_some());
        let plain = index.get("Unbound/Dup").unwrap();
        assert_eq!(plain.name, "Unbound/Dup");
        assert_eq!(plain.passes[0].name, "First");
        let _ = std::fs::remove_dir_all(&root);
    }

    /// The generated shaders' root is known wherever Unbound's directory was asked to be, not
    /// by the default name: only then is it scanned by key and scanned again as shaders arrive.
    #[test]
    fn the_generated_shaders_root_follows_the_place_of_unbounds_directory() {
        let default = |dir: &Path| dir.ends_with(Path::new("UnboundData"));
        let outside = |dir: &Path| dir == Path::new("/elsewhere/data");
        let nested = |dir: &Path| dir.ends_with(Path::new("Build/Data"));
        assert!(is_generated_shaders_of(
            Path::new("/p/UnboundData/GeneratedShaders"),
            default
        ));
        assert!(!is_generated_shaders_of(
            Path::new("/p/Other/GeneratedShaders"),
            default
        ));
        assert!(!is_generated_shaders_of(
            Path::new("/p/Assets/GeneratedShaders"),
            default
        ));
        assert!(is_generated_shaders_of(
            Path::new("/elsewhere/data/GeneratedShaders"),
            outside
        ));
        assert!(!is_generated_shaders_of(
            Path::new("/p/UnboundData/GeneratedShaders"),
            outside
        ));
        assert!(is_generated_shaders_of(
            Path::new("/p/Build/Data/GeneratedShaders"),
            nested
        ));
        assert!(!is_generated_shaders_of(
            Path::new("/p/Build/Data/Other"),
            nested
        ));
    }

    fn test_unbound_dir(dir: &Path) -> bool {
        dir.file_name().is_some_and(|n| n == "UnboundData")
    }

    #[test]
    fn generated_shaders_answer_to_their_key_and_their_newest_plain_name() {
        let root =
            std::env::temp_dir().join(format!("unbound-generated-index-{}", std::process::id()));
        let generated = generated_shaders_in(&root.join("UnboundData"));
        let assets = root.join("Assets");
        std::fs::create_dir_all(&generated).unwrap();
        std::fs::create_dir_all(&assets).unwrap();
        let write = |dir: &Path, file: &str, name: &str| {
            std::fs::write(
                dir.join(file),
                format!("Shader \"{name}\" {{ SubShader {{ Pass {{ Name \"P\" }} }} }}"),
            )
            .unwrap();
            std::thread::sleep(std::time::Duration::from_millis(20));
        };
        let a = "Hidden/VFX/Twin/System/Output Particle|Unlit Quad#0123456789abcdef";
        let b = "Hidden/VFX/Twin/System/Output Particle|Unlit Quad#fedcba9876543210";
        write(
            &generated,
            "old.shader",
            "Hidden/VFX/Twin/System/Output Particle|Unlit Quad",
        );
        write(&generated, "a.shader", a);
        write(&generated, "b.shader", b);
        write(
            &generated,
            "graph.shader",
            "Shader Graphs/Mine#00000000000000aa",
        );
        write(&assets, "mine.shader", "Shader Graphs/Mine");
        let mut index = ShaderIndex::scan_with(
            &[assets.clone(), generated.clone()],
            Some(SelectionRules::Unity6000_0),
            Some(test_unbound_dir),
        );
        // Each keyed source answers to its own name, also with a selection after it.
        assert_eq!(index.files[a], generated.join("a.shader"));
        assert_eq!(index.files[b], generated.join("b.shader"));
        assert!(index.get(&format!("{b}|lod=200")).is_some());
        // The plain name: the newest generated file, not the one written before keys.
        assert_eq!(
            index.files["Hidden/VFX/Twin/System/Output Particle|Unlit Quad"],
            generated.join("b.shader")
        );
        // A project shader of the name keeps it.
        assert_eq!(
            index.files["Shader Graphs/Mine"],
            assets.join("mine.shader")
        );
        assert_eq!(
            generated_base(a),
            Some("Hidden/VFX/Twin/System/Output Particle|Unlit Quad")
        );
        assert_eq!(generated_base("Plain"), None);
        assert_eq!(generated_base("#0123456789abcdef"), None);
        assert_eq!(generated_base("A#0123456789abcdeg"), None);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn a_selection_leaves_separators_of_the_name_itself() {
        let own = "Hidden/VFX/Graph/System (1)/Output Particle|Unlit Quad";
        assert_eq!(Selection::parse(own), (own, Selection::default()));
        let suffixed = format!("{own}|lod=200|vertexlit");
        let (name, selection) = Selection::parse(&suffixed);
        assert_eq!(name, own);
        assert_eq!((selection.max_lod, selection.vertex_lit), (Some(200), true));
        let (name, selection) = Selection::parse("A|B|tag=RenderType=Opaque");
        assert_eq!(name, "A|B");
        assert_eq!(
            selection.tag,
            Some(("RenderType".to_string(), "Opaque".to_string()))
        );
        // Of two maximum LODs the last counts, as before.
        assert_eq!(Selection::parse("A|lod=100|lod=300").1.max_lod, Some(300));
    }

    #[test]
    fn program_keywords_share_lines() {
        let lab = ShaderLab::parse(
            "Shader \"S\" { SubShader { Pass { CGPROGRAM\n#pragma vertex v\nfloat4 v() : SV_POSITION { return 0; }\nENDCG }\n Pass { CGPROGRAM // x\n#pragma vertex w\nENDCG } } }",
        )
        .unwrap();
        assert_eq!(lab.passes.len(), 2);
        assert!(
            lab.passes[0]
                .program
                .as_ref()
                .unwrap()
                .code
                .contains("#pragma vertex v")
        );
        assert!(
            lab.passes[1]
                .program
                .as_ref()
                .unwrap()
                .code
                .contains("#pragma vertex w")
        );
        let lod = ShaderLab::parse("Shader \"L\" { SubShader { LOD 300 Pass { } } SubShader { LOD 100 Tags { \"RenderType\"=\"Opaque\" } Pass { } } Fallback \"F\" }").unwrap();
        assert_eq!(lod.subshaders[0].lod, 300);
        assert_eq!(lod.subshaders[1].lod, 100);
        let mut picked = lod.clone();
        picked.select_with(
            "",
            &Selection {
                max_lod: Some(200),
                ..Default::default()
            },
        );
        assert!(picked.has_subshader && picked.tags.get("RenderType").is_some());
        picked.select_with(
            "",
            &Selection {
                max_lod: Some(50),
                ..Default::default()
            },
        );
        assert!(!picked.has_subshader);
        let (name, selection) = Selection::parse("A/B|tag=RenderType=TransparentCutout");
        assert_eq!(name, "A/B");
        assert_eq!(
            selection.tag,
            Some(("RenderType".to_string(), "TransparentCutout".to_string()))
        );
        picked.select_with("", &Selection::parse("L|tag=RenderType=Opaque").1);
        assert!(picked.has_subshader);
    }

    #[test]
    fn color_transfer_flags_match_native_material_defaults() {
        let lab = ShaderLab::parse(
            r#"Shader "S" { Properties {
            _C("C",Color)=(2,0.5,-0.25,3)
            [HDR] _H("H",Color)=(2,0.5,-0.25,3)
            _V("V",Vector)=(2,0.5,-0.25,3)
            [Gamma][HDR] _GH("GH",Color)=(2,0.5,-0.25,3)
            [Gamma] _GV("GV",Vector)=(2,0.5,-0.25,3)
            [Gamma] _GF("GF",Float)=2
        } SubShader { Pass {} } }"#,
        )
        .unwrap();
        for name in ["_C", "_GH", "_GV", "_GF"] {
            assert!(lab.colors.contains(name), "{name}");
        }
        for name in ["_H", "_V"] {
            assert!(!lab.colors.contains(name), "{name}");
        }
    }

    #[test]
    fn passes_keep_their_programs_with_includes_in_scope() {
        let source = r#"Shader "P" {
            Properties { _Tint ("Tint", Color) = (1,1,1,1) [Gamma] _Raw ("Raw", Color) = (0,0,0,0) _V ("V", Vector) = (1,2,3,4) }
            CGINCLUDE
            float shared;
            ENDCG
            SubShader {
                Pass { Tags { "LightMode"="ShadowCaster" }
                    CGPROGRAM
                    #pragma vertex shadow
                    ENDCG
                }
                Pass { Name "MAIN"
                    HLSLINCLUDE
                    float hlsl_only;
                    ENDHLSL
                    CGPROGRAM
                    #pragma vertex vert
                    ENDCG
                    Blend One One
                }
            }
        }"#;
        let lab = ShaderLab::parse_file(source, Path::new("/p/P.shader")).unwrap();
        assert_eq!(lab.forward_passes(), vec![1]);
        let main = &lab.passes[1];
        assert_eq!(main.name, "MAIN");
        let program = main.program.as_ref().unwrap();
        assert!(program.cg && program.file == Path::new("/p/P.shader"));
        // The shader's CGINCLUDE, not the HLSL one, then the program.
        assert!(
            program.code.contains("float shared;") && program.code.contains("#pragma vertex vert")
        );
        assert!(!program.code.contains("hlsl_only") && !program.code.contains("shadow"));
        // States still parse around the program block.
        assert!(main.states.blend.is_some());
        assert!(
            lab.colors.contains("_Tint")
                && lab.colors.contains("_Raw")
                && !lab.colors.contains("_V")
        );
    }

    const TMP_LIKE: &str = r#"
// comment
Shader "TextMeshPro/Mobile/Distance Field" {
Properties {
    _FaceColor ("Face Color", Color) = (1,1,1,1)
    [HideInInspector] _StencilComp ("Stencil Comparison", Float) = 8
    _MainTex ("Font Atlas", 2D) = "white" {}
    _Ratio ("R", Range(-1,1)) = -0.5
}
SubShader {
    Tags { "Queue"="Transparent" "IgnoreProjector"="True" }
    Stencil { Ref [_Stencil] Comp [_StencilComp] Pass [_StencilOp] }
    Cull [_CullMode]
    ZWrite Off
    ZTest [unity_GUIZTestMode]
    Blend One OneMinusSrcAlpha
    ColorMask [_ColorMask]
    Pass {
        CGPROGRAM
        #pragma vertex VertShader
        float4 x = { 1, 2 };
        ENDCG
    }
    Pass {
        Tags { "LightMode"="ShadowCaster" }
        ZWrite On
    }
}
Fallback "Other"
}
"#;

    #[test]
    fn grab_passes_name_their_texture() {
        let s = ShaderLab::parse(
            r#"Shader "G" { SubShader {
                GrabPass { }
                GrabPass { "_Behind" }
                GrabPass { Name "NAMED" Tags { "LightMode" = "Always" } "_Tagged" }
                Pass { }
            } }"#,
        )
        .unwrap();
        let grabs: Vec<Option<&str>> = s.passes.iter().map(|p| p.grab.as_deref()).collect();
        assert_eq!(
            grabs,
            [Some(""), Some("_Behind"), Some("_Tagged"), None],
            "{:?}",
            s.passes
        );
        // The forward renderer runs them in order with the passes.
        assert_eq!(s.forward_passes(), [0, 1, 2, 3]);
    }

    #[test]
    fn parses_states_and_properties() {
        let s = ShaderLab::parse(TMP_LIKE).unwrap();
        assert_eq!(s.name, "TextMeshPro/Mobile/Distance Field");
        assert_eq!(
            s.property("_FaceColor"),
            Some(&PropertyDefault::Vector([1.0; 4]))
        );
        assert_eq!(
            s.property("_StencilComp"),
            Some(&PropertyDefault::Float(8.0))
        );
        assert_eq!(
            s.property("_MainTex"),
            Some(&PropertyDefault::Texture("white".into()))
        );
        assert_eq!(s.property("_Ratio"), Some(&PropertyDefault::Float(-0.5)));
        assert_eq!(s.fallback.as_deref(), Some("Other"));
        assert_eq!(s.forward_passes(), vec![0]);
        let states = &s.passes[0].states;
        assert_eq!(states.zwrite, Some(Value::Word("Off".into())));
        assert_eq!(
            states.blend,
            Some(vec![
                Value::Word("One".into()),
                Value::Word("OneMinusSrcAlpha".into())
            ])
        );
        assert_eq!(states.ztest, Some(Value::Prop("unity_GUIZTestMode".into())));
        assert_eq!(s.tags.get("Queue").map(String::as_str), Some("Transparent"));
        let stencil = states.stencil.clone().unwrap();
        assert_eq!(stencil.comp, Some(Value::Prop("_StencilComp".into())));
        // The shadow caster pass writes depth (its own state on the SubShader's).
        assert_eq!(s.passes[1].states.zwrite, Some(Value::Word("On".into())));
    }

    #[test]
    fn categories_and_fixed_function_passes() {
        let s = ShaderLab::parse(
            r#"Shader "Mobile/Particles/Additive" {
            Properties { _MainTex ("Particle Texture", 2D) = "white" {} }
            Category {
                Tags { "Queue"="Transparent" }
                Blend SrcAlpha One, Zero One
                ColorMask RGB
                Cull Off Lighting Off ZWrite Off Fog { Color (0,0,0,0) }
                BindChannels { Bind "Color", color Bind "Vertex", vertex Bind "TexCoord", texcoord }
                SubShader { Pass {
                    AlphaTest Greater [_Cutoff]
                    SetTexture [_MainTex] { constantColor (1, 0.5, 0, 1) combine texture * primary Double, texture }
                } }
            }
            }"#,
        )
        .unwrap();
        let states = &s.passes[0].states;
        assert_eq!(states.blend.as_ref().map(Vec::len), Some(4));
        assert_eq!(states.color_mask, Some(Value::Word("RGB".into())));
        assert_eq!(states.cull, Some(Value::Word("Off".into())));
        assert_eq!(states.zwrite, Some(Value::Word("Off".into())));
        let ff = states.fixed_function();
        assert!(!ff.lighting);
        assert_eq!(ff.bindings.len(), 3);
        assert_eq!(
            ff.alpha_test,
            Some(("Greater".into(), ColorValue::Property("_Cutoff".into())))
        );
        assert_eq!(ff.stages.len(), 1);
        assert_eq!(ff.stages[0].texture, "_MainTex");
        assert_eq!(
            ff.stages[0].combine.trim(),
            "texture * primary Double , texture"
        );
        assert_eq!(
            ff.stages[0].constant,
            Some(ColorValue::Literal([1.0, 0.5, 0.0, 1.0]))
        );
    }

    #[test]
    fn surface_generated_slots_preserve_the_later_pass_indices() {
        let shader = ShaderLab::parse(
            r#"Shader "S" { SubShader {
CGPROGRAM
#pragma surface surf Lambert addshadow
ENDCG
Pass { Name "TAIL" Tags { "LightMode"="Always" } }
} }"#,
        )
        .unwrap();
        assert_eq!(
            shader
                .passes
                .iter()
                .map(|p| p.name.as_str())
                .collect::<Vec<_>>(),
            [
                "FORWARD",
                "FORWARD",
                "DEFERRED",
                "ShadowCaster",
                "Meta",
                "TAIL"
            ]
        );
        assert_eq!(shader.forward_passes(), [0, 5]);
        assert!(!shader.passes[0].unsupported_surface_pass());
        assert!(!shader.passes[1].unsupported_surface_pass());
        assert!(
            shader.passes[2..5]
                .iter()
                .all(PassInfo::unsupported_surface_pass)
        );
        assert!(!shader.passes[5].unsupported_surface_pass());
        let later = ShaderLab::parse(
            r#"Shader "S" { SubShader {
CGPROGRAM
#pragma surface surf Lambert
ENDCG
Pass { Name "CUSTOM" Tags { "LightMode"="Deferred" } }
} }"#,
        )
        .unwrap();
        assert_eq!(later.tagged_pass("Deferred"), Some(4));
        let shader = ShaderLab::parse(
            r#"Shader "S" { SubShader {
CGPROGRAM
#pragma surface surf Lambert exclude_path:forward nometa
ENDCG
Pass { Name "TAIL" }
} }"#,
        )
        .unwrap();
        assert_eq!(
            shader
                .passes
                .iter()
                .map(|p| p.name.as_str())
                .collect::<Vec<_>>(),
            ["DEFERRED", "TAIL"]
        );
        assert_eq!(shader.forward_passes(), [1]);
    }

    #[test]
    fn passes_subshaders_and_surface_shaders() {
        let s = ShaderLab::parse(
            r#"Shader "Outline" {
            SubShader {
                Tags { "RenderPipeline"="UniversalPipeline" }
                Pass { Name "URP" }
            }
            SubShader {
                Cull Off ZWrite Off Blend One OneMinusSrcAlpha
                Pass { Name "Outline" Blend SrcAlpha One }
                Pass { Name "Normal" }
                Pass { Name "Caster" Tags { "LightMode"="ShadowCaster" } }
            }}"#,
        )
        .unwrap();
        // The URP SubShader is skipped; both drawing passes draw, in order.
        assert_eq!(s.passes.len(), 3);
        assert_eq!(s.forward_passes(), vec![0, 1]);
        assert_eq!(
            s.passes[0].states.blend.as_ref().unwrap()[1],
            Value::Word("One".into())
        );
        assert_eq!(
            s.passes[1].states.blend.as_ref().unwrap()[1],
            Value::Word("OneMinusSrcAlpha".into())
        );
        let surface = ShaderLab::parse(
            "Shader \"S\" { SubShader { Tags { \"Queue\"=\"Transparent\" }\nCGPROGRAM\n#pragma surface surf Lambert alpha:fade\nENDCG\n} }",
        )
        .unwrap();
        assert_eq!(surface.forward_passes(), vec![0]);
        let pass = &surface.passes[0];
        assert!(pass.program.as_ref().unwrap().surface);
        assert_eq!(pass.light_mode(), LightMode::ForwardBase);
        assert_eq!(
            pass.states.blend,
            Some(vec![
                Value::Word("SrcAlpha".into()),
                Value::Word("OneMinusSrcAlpha".into())
            ])
        );
        assert_eq!(pass.states.zwrite, Some(Value::Word("Off".into())));
        // Vertex-lit passes draw only without forward ones.
        let vertex_lit = ShaderLab::parse(
            r#"Shader "V" { SubShader {
                Pass { Tags { "LightMode"="Vertex" } }
                Pass { Tags { "LightMode"="VertexLM" } }
            } }"#,
        )
        .unwrap();
        assert_eq!(vertex_lit.forward_passes(), vec![0]);
    }

    #[test]
    fn a_use_pass_of_a_pass_the_device_does_not_run_goes_with_it() {
        let dir = std::env::temp_dir().join(format!("unbound-usepass-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        // The tests run for the OS's default device (OpenGL Core on Linux, Metal on macOS).
        let renderer = unbound_graphics::current_device().pragma_renderer();
        std::fs::write(
            dir.join("Source.shader"),
            format!(
                "Shader \"Tests/Source\" {{ SubShader {{ Pass {{ Name \"KEPT\" Tags {{ \"LightMode\"=\"CustomKept\" }} }} \
                 Pass {{ Name \"GONE\" Tags {{ \"LightMode\"=\"CustomGone\" }} HLSLPROGRAM\n#pragma exclude_renderers {renderer}\nENDHLSL }} }} }}"
            ),
        )
        .unwrap();
        std::fs::write(
            dir.join("User.shader"),
            "Shader \"Tests/User\" { SubShader { UsePass \"Tests/Source/KEPT\" UsePass \"Tests/Source/GONE\" } }",
        )
        .unwrap();
        let mut index = ShaderIndex::scan(std::slice::from_ref(&dir));
        let names: Vec<String> = index
            .get("Tests/User")
            .unwrap()
            .passes
            .iter()
            .map(|p| p.name.clone())
            .collect();
        std::fs::remove_dir_all(&dir).ok();
        assert_eq!(names, ["KEPT"]);

        // On Unity 6000.0, a runnable UsePass importing a pass with the same built-in LightMode as
        // a device-excluded pass in the same SubShader is also dropped.
        let dir2 =
            std::env::temp_dir().join(format!("unbound-usepass-sibling-{}", std::process::id()));
        std::fs::create_dir_all(&dir2).unwrap();
        std::fs::write(
            dir2.join("Donor.shader"),
            "Shader \"Tests/Donor\" { \
             SubShader { Pass { Name \"UNRELATED\" Tags { \"LightMode\"=\"CustomOther\" } } } \
             SubShader { Pass { Name \"PB\" Tags { \"LightMode\"=\"PrepassBase\" } } } }",
        )
        .unwrap();
        std::fs::write(
            dir2.join("Mixed.shader"),
            format!(
                "Shader \"Tests/MixedUp\" {{ SubShader {{ \
                 Pass {{ Name \"DropPB\" Tags {{ \"LightMode\"=\"PrepassBase\" }} HLSLPROGRAM\n#pragma exclude_renderers {renderer}\nENDHLSL }} \
                 UsePass \"Tests/Donor/PB\" \
                 Pass {{ Name \"KeepPF\" Tags {{ \"LightMode\"=\"PrepassFinal\" }} }} }} }}"
            ),
        )
        .unwrap();
        std::fs::write(
            dir2.join("DirectUse.shader"),
            "Shader \"Tests/DirectUse\" { SubShader { UsePass \"Tests/Donor/PB\" } }",
        )
        .unwrap();
        let mut idx_meas = ShaderIndex::scan(std::slice::from_ref(&dir2));
        let meas_names: Vec<String> = idx_meas
            .get("Tests/MixedUp")
            .unwrap()
            .passes
            .iter()
            .map(|p| p.name.clone())
            .collect();
        let direct_names: Vec<String> = idx_meas
            .get("Tests/DirectUse")
            .unwrap()
            .passes
            .iter()
            .map(|p| p.name.clone())
            .collect();
        let mut idx_unm = ShaderIndex::scan_for(std::slice::from_ref(&dir2), None);
        let unm_names: Vec<String> = idx_unm
            .get("Tests/MixedUp")
            .unwrap()
            .passes
            .iter()
            .map(|p| p.name.clone())
            .collect();
        std::fs::remove_dir_all(&dir2).ok();
        assert_eq!(meas_names, ["KeepPF"]);
        assert_eq!(direct_names, ["PB"]);
        // Unmeasured release preserves the pre-P024 selected-SubShader-only UsePass lookup
        // (Donor SubShader 0 lacks PB, leaving the UsePass placeholder unresolved with empty name).
        assert_eq!(unm_names, ["", "KeepPF"]);

        // Duplicate matching passes in one SubShader are all imported in declaration order, and a
        // chained UsePass in SubShader 0 takes precedence over a direct pass in SubShader 1.
        let dir3 =
            std::env::temp_dir().join(format!("unbound-usepass-order-{}", std::process::id()));
        std::fs::create_dir_all(&dir3).unwrap();
        std::fs::write(
            dir3.join("DupDonor.shader"),
            "Shader \"Tests/DupDonor\" { SubShader { \
             Pass { Name \"DUP\" Tags { \"LightMode\"=\"First\" } } \
             Pass { Name \"DUP\" Tags { \"LightMode\"=\"Second\" } } } }",
        )
        .unwrap();
        std::fs::write(
            dir3.join("DupUser.shader"),
            "Shader \"Tests/DupUser\" { SubShader { UsePass \"Tests/DupDonor/DUP\" } }",
        )
        .unwrap();
        std::fs::write(
            dir3.join("Leaf.shader"),
            "Shader \"Tests/ChainLeaf\" { SubShader { Pass { Name \"CH\" Tags { \"LightMode\"=\"FromLeaf\" } } } }",
        )
        .unwrap();
        std::fs::write(
            dir3.join("Mid.shader"),
            "Shader \"Tests/ChainMid\" { \
             SubShader { UsePass \"Tests/ChainLeaf/CH\" } \
             SubShader { Pass { Name \"CH\" Tags { \"LightMode\"=\"FromSub1\" } } } }",
        )
        .unwrap();
        std::fs::write(
            dir3.join("Top.shader"),
            "Shader \"Tests/ChainTop\" { SubShader { UsePass \"Tests/ChainMid/CH\" } }",
        )
        .unwrap();
        let mut idx3 = ShaderIndex::scan(std::slice::from_ref(&dir3));
        let dup_modes: Vec<Option<String>> = idx3
            .get("Tests/DupUser")
            .unwrap()
            .passes
            .iter()
            .map(|p| p.states.tags.get("LightMode").cloned())
            .collect();
        let chain_modes: Vec<Option<String>> = idx3
            .get("Tests/ChainTop")
            .unwrap()
            .passes
            .iter()
            .map(|p| p.states.tags.get("LightMode").cloned())
            .collect();
        std::fs::remove_dir_all(&dir3).ok();
        assert_eq!(dup_modes, [Some("First".into()), Some("Second".into())]);
        assert_eq!(chain_modes, [Some("FromLeaf".into())]);

        // Mixed LightMode duplicates: when a UsePass imports two same-named passes and only one
        // shares an excluded built-in LightMode, the renderer drops only the excluded sibling so
        // pass indices match declarations; unmeasured releases keep the pre-P024 single-pass path.
        let dir4 =
            std::env::temp_dir().join(format!("unbound-usepass-mixed-dup-{}", std::process::id()));
        std::fs::create_dir_all(&dir4).unwrap();
        std::fs::write(
            dir4.join("MixedDupDonor.shader"),
            "Shader \"Tests/MixedDupDonor\" { SubShader { \
             Pass { Name \"MIX\" Tags { \"LightMode\"=\"PrepassBase\" } } \
             Pass { Name \"MIX\" Tags { \"LightMode\"=\"CustomKeep\" } } } }",
        )
        .unwrap();
        std::fs::write(
            dir4.join("MixedDupUser.shader"),
            format!(
                "Shader \"Tests/MixedDupUser\" {{ SubShader {{ \
                 Pass {{ Name \"DropPB\" Tags {{ \"LightMode\"=\"PrepassBase\" }} HLSLPROGRAM\n#pragma exclude_renderers {renderer}\nENDHLSL }} \
                 UsePass \"Tests/MixedDupDonor/MIX\" }} }}"
            ),
        )
        .unwrap();
        let mut idx4_meas = ShaderIndex::scan(std::slice::from_ref(&dir4));
        let mixed_dup_modes: Vec<Option<String>> = idx4_meas
            .get("Tests/MixedDupUser")
            .unwrap()
            .passes
            .iter()
            .map(|p| p.states.tags.get("LightMode").cloned())
            .collect();
        let mut idx4_unm = ShaderIndex::scan_for(std::slice::from_ref(&dir4), None);
        let unm_dup_modes: Vec<Option<String>> = idx4_unm
            .get("Tests/MixedDupUser")
            .unwrap()
            .passes
            .iter()
            .map(|p| p.states.tags.get("LightMode").cloned())
            .collect();
        std::fs::remove_dir_all(&dir4).ok();
        assert_eq!(mixed_dup_modes, [Some("CustomKeep".into())]);
        assert_eq!(unm_dup_modes, [Some("PrepassBase".into())]);
    }

    /// Every shader of a real project parses: `UNBOUND_TEST_PROJECT=<unity project> cargo test`.
    #[test]
    fn parses_project_shaders() {
        let Some(root) = std::env::var_os("UNBOUND_TEST_PROJECT") else {
            return;
        };
        let root = PathBuf::from(root);
        let mut index = ShaderIndex::scan(&[root.join("Assets"), root.join("Packages")]);
        let names: Vec<String> = index.files.keys().cloned().collect();
        assert!(!names.is_empty());
        for name in names {
            let lab = index
                .get(&name)
                .unwrap_or_else(|| panic!("{name} does not parse"));
            eprintln!("{name}: passes {:?}", lab.forward_passes());
        }
    }

    #[test]
    fn fog_mode_metadata_inherits_and_pass_modes_override_it() {
        let s = ShaderLab::parse(
            r#"Shader "Tests/FogMetadata" {
            Category { Fog { Mode Off } SubShader {
                Pass { Color (1,1,1,1) }
                Pass { Fog { Mode Global } Color (1,1,1,1) }
            } }
        }"#,
        )
        .unwrap();
        assert_eq!(s.passes[0].states.fog_mode, Some(Value::Word("Off".into())));
        assert_eq!(
            s.passes[1].states.fog_mode,
            Some(Value::Word("Global".into()))
        );
        assert_eq!(
            s.passes[0].states.fixed_function(),
            s.passes[1].states.fixed_function()
        );
    }

    #[test]
    fn subshader_with_geometry_stage_runs_on_glcore_vulkan_and_falls_back_on_metal() {
        let multi_src = r#"Shader "Tests/GeomMulti" {
                SubShader {
                    Tags { "RenderType"="Geom" }
                    Pass {
                        Name "GeomPass"
                        HLSLPROGRAM
                        #pragma vertex v
                        #pragma geometry g
                        #pragma fragment f
                        ENDHLSL
                    }
                }
                SubShader {
                    Tags { "RenderType"="Fallback" }
                    Pass {
                        Name "FallbackPass"
                        HLSLPROGRAM
                        #pragma vertex v
                        #pragma fragment f
                        ENDHLSL
                    }
                }
            }"#;
        // OpenGL Core and Vulkan run geometry stages directly and select SubShader 0.
        for renderer in ["glcore", "vulkan"] {
            let multi = ShaderLab::parse_file_for(multi_src, Path::new(""), renderer).unwrap();
            assert!(multi.has_subshader);
            assert_eq!(multi.passes.len(), 1);
            assert_eq!(multi.passes[0].name, "GeomPass");
            assert!(!multi.subshaders[0].uses_unsupported_stage());
        }
        // Metal does not run geometry stages: prefers the vertex/fragment fallback SubShader.
        let multi_metal = ShaderLab::parse_file_for(multi_src, Path::new(""), "metal").unwrap();
        assert!(multi_metal.has_subshader);
        assert_eq!(multi_metal.passes.len(), 1);
        assert_eq!(multi_metal.passes[0].name, "FallbackPass");
        assert!(multi_metal.subshaders[0].uses_unsupported_stage());
        assert!(!multi_metal.subshaders[1].uses_unsupported_stage());

        // Single-SubShader on Metal with a working sibling pass + a geometry pass (and Fallback "Diffuse"):
        // must keep the SubShader selected so Pass 0 still renders and Pass 1 fails loudly at
        // compile time instead of silently following Fallback "Diffuse".
        let single = ShaderLab::parse_file_for(
            r#"Shader "Tests/GeomSingle" {
                SubShader {
                    Pass {
                        Name "WorkingPass"
                        HLSLPROGRAM
                        #pragma vertex v
                        #pragma fragment f
                        ENDHLSL
                    }
                    Pass {
                        Name "GeomPass"
                        HLSLPROGRAM
                        #pragma vertex v
                        #pragma geometry g
                        #pragma fragment f
                        ENDHLSL
                    }
                }
                Fallback "Diffuse"
            }"#,
            Path::new(""),
            "metal",
        )
        .unwrap();
        assert!(single.has_subshader);
        assert_eq!(single.passes.len(), 2);
        assert_eq!(single.passes[0].name, "WorkingPass");
        assert_eq!(single.passes[1].name, "GeomPass");
    }

    /// A SubShader passed over for its stage where the Editor's device would draw it is named:
    /// Linux OpenGL Core and Vulkan run geometry and tessellation directly (no substitution),
    /// while Metal still substitutes and reports unmeasured picks.
    #[test]
    fn a_subshader_passed_over_for_its_stage_is_a_substitution() {
        use unbound_graphics::GraphicsDevice::{Metal, OpenGLCore, Vulkan};
        let source = |stage: &str| {
            format!(
                "Shader \"Tests/Stage\" {{ \
                 SubShader {{ Tags {{ \"RenderPipeline\"=\"UniversalPipeline\" }} \
                   Pass {{ Name \"A\" HLSLPROGRAM\n#pragma vertex v\n#pragma {stage} s\n#pragma fragment f\nENDHLSL }} }} \
                 SubShader {{ Tags {{ \"RenderPipeline\"=\"UniversalPipeline\" }} \
                   Pass {{ Name \"B\" HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL }} }} \
                 SubShader {{ Pass {{ Name \"C\" HLSLPROGRAM\n#pragma vertex v\n#pragma {stage} s\n#pragma fragment f\nENDHLSL }} }} \
                 Fallback \"Diffuse\" }}"
            )
        };
        let urp = "UniversalPipeline";
        let none = Selection::default();
        // OpenGL Core and Vulkan run SubShader 0 directly: no substitution.
        for device in [OpenGLCore, Vulkan] {
            for stage in ["geometry", "hull"] {
                let lab = ShaderLab::parse_file_for(
                    &source(stage),
                    Path::new(""),
                    device.pragma_renderer(),
                )
                .unwrap();
                assert_eq!(lab.substitution(urp, &none, device), None);
                assert_eq!(lab.substitution("", &none, device), None);
            }
        }
        // On Metal, geometry and hull/domain stages are not run by Unbound's renderer:
        // whether the macOS Editor draws them or passes over them is unmeasured.
        let geometry =
            ShaderLab::parse_file_for(&source("geometry"), Path::new(""), "metal").unwrap();
        let hull = ShaderLab::parse_file_for(&source("hull"), Path::new(""), "metal").unwrap();
        for (lab, stage) in [
            (&geometry, ProgramStage::Geometry),
            (&hull, ProgramStage::Hull),
        ] {
            let s = lab.substitution(urp, &none, Metal).unwrap();
            assert_eq!(
                s,
                Substitution {
                    drawn: Some(1),
                    editor: Some(0),
                    passed_over: Some(Some(1)),
                    subshader: 0,
                    stage,
                }
            );
            assert!(s.unmeasured());
        }
        // Under the built-in pipeline only SubShader 2 matches: on Metal the Editor may pass over it
        // and take the Fallback (not measured).
        assert_eq!(
            geometry.substitution("", &none, Metal),
            Some(Substitution {
                drawn: Some(2),
                editor: Some(2),
                passed_over: Some(None),
                subshader: 2,
                stage: ProgramStage::Geometry,
            })
        );
        // A device without the stage: the Editor passes over SubShader 0 and draws 1 as the
        // renderer does; where SubShader 2 is the only match it takes the Fallback.
        let without = |stage: ProgramStage| Some(stage != ProgramStage::Geometry);
        assert_eq!(geometry.substitution_with(urp, &none, &without), None);
        assert_eq!(
            geometry.substitution_with("", &none, &without),
            Some(Substitution {
                drawn: Some(2),
                editor: None,
                passed_over: None,
                subshader: 2,
                stage: ProgramStage::Geometry,
            })
        );
        assert_eq!(
            hull.substitution_with(urp, &none, &without)
                .map(|s| s.editor),
            Some(Some(0))
        );
        let metal = geometry.substitution("", &none, Metal).unwrap().message(
            &geometry.name,
            Some(""),
            Metal,
        );
        assert_eq!(
            metal,
            "shader `Tests/Stage` under the built-in render pipeline: SubShader 2 has a geometry \
             stage (`#pragma geometry`), which Unbound's renderer does not run; Unbound draws \
             SubShader 2 where it is not measured whether the Unity Editor on Metal draws \
             SubShader 2 or passes over it and draws its Fallback (the error shader without one)"
        );
        // A replacement tag no SubShader has: neither draws any.
        let tagged = Selection::parse("X|tag=RenderType=Nope").1;
        assert_eq!(geometry.substitution(urp, &tagged, Metal), None);

        // Warned once per process.
        let unique = format!("{metal} (test {:?})", std::thread::current().id());
        assert!(first_substitution_warning(&unique));
        assert!(!first_substitution_warning(&unique));
    }

    /// Loading a substituted shader warns once on Metal (and selects SubShader 0 without warning
    /// on OpenGL Core / Vulkan).
    #[test]
    fn loading_a_substituted_shader_warns_once() {
        #[derive(Clone, Default)]
        struct Captured(std::sync::Arc<std::sync::Mutex<Vec<u8>>>);
        impl std::io::Write for Captured {
            fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
                self.0.lock().unwrap().extend_from_slice(bytes);
                Ok(bytes.len())
            }
            fn flush(&mut self) -> std::io::Result<()> {
                Ok(())
            }
        }
        let dir = std::env::temp_dir().join(format!(
            "unbound-substitution-warning-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(
            dir.join("Warned.shader"),
            "Shader \"Tests/WarnedOnce\" { \
             SubShader { Tags { \"RenderPipeline\"=\"UniversalPipeline\" } \
               Pass { Name \"Geom\" HLSLPROGRAM\n#pragma vertex v\n#pragma geometry g\n#pragma fragment f\nENDHLSL } } \
             SubShader { Pass { Name \"Fallback\" HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } } }",
        )
        .unwrap();
        let captured = Captured::default();
        let writer = captured.clone();
        let subscriber = tracing_subscriber::fmt()
            .with_writer(move || writer.clone())
            .with_ansi(false)
            .finish();
        let device = unbound_graphics::current_device();
        let mut selected_pass = String::new();
        tracing::subscriber::with_default(subscriber, || {
            let mut index = ShaderIndex::scan(std::slice::from_ref(&dir));
            // The built-in pipeline: SubShader 1 is the only match, nothing to warn.
            assert!(index.get("Tests/WarnedOnce").is_some());
            index.set_pipeline("UniversalPipeline");
            let lab = index.get("Tests/WarnedOnce").unwrap();
            assert_eq!(lab.passes.len(), 1);
            selected_pass = lab.passes[0].name.clone();
            assert!(index.get("Tests/WarnedOnce|lod=900").is_some());
            index.set_pipeline("");
            index.set_pipeline("UniversalPipeline");
            assert!(index.get("Tests/WarnedOnce").is_some());
        });
        std::fs::remove_dir_all(&dir).ok();
        let text = String::from_utf8(captured.0.lock().unwrap().clone()).unwrap();
        let warned: Vec<&str> = text
            .lines()
            .filter(|l| l.contains("Tests/WarnedOnce"))
            .collect();
        if device == unbound_graphics::GraphicsDevice::Metal {
            assert_eq!(selected_pass, "Fallback");
            assert_eq!(warned.len(), 1, "{text}");
            assert!(warned[0].contains("WARN"), "{text}");
            assert!(
                warned[0].contains(
                    "shader `Tests/WarnedOnce` under render pipeline `UniversalPipeline`: SubShader 0 \
                     has a geometry stage (`#pragma geometry`), which Unbound's renderer does not run; \
                     Unbound draws SubShader 1 where it is not measured whether the Unity Editor on Metal \
                     draws SubShader 0 or passes over it and draws SubShader 1"
                ),
                "{text}"
            );
        } else {
            assert_eq!(selected_pass, "Geom");
            assert!(warned.is_empty(), "{text}");
        }
    }

    /// The doctor's list: each substituted shader of an index once per pipeline (empty on
    /// OpenGL Core and Vulkan where geometry/tessellation run; listed on Metal).
    #[test]
    fn the_index_lists_substitutions() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-substitutions-{}-{:?}",
            std::process::id(),
            std::thread::current().id()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(
            dir.join("Stage.shader"),
            "Shader \"Tests/Listed\" { \
             SubShader { Tags { \"RenderPipeline\"=\"universalpipeline\" } \
               Pass { HLSLPROGRAM\n#pragma vertex v\n#pragma domain d\n#pragma fragment f\nENDHLSL } } \
             SubShader { Pass { HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } } }",
        )
        .unwrap();
        std::fs::write(
            dir.join("Untagged.shader"),
            "Shader \"Tests/Untagged\" { \
             SubShader { Pass { HLSLPROGRAM\n#pragma vertex v\n#pragma geometry g\n#pragma fragment f\nENDHLSL } } \
             SubShader { Pass { HLSLPROGRAM\n#pragma vertex v\n#pragma fragment f\nENDHLSL } } }",
        )
        .unwrap();
        std::fs::write(
            dir.join("Plain.shader"),
            "Shader \"Tests/Plain\" { SubShader { Pass { HLSLPROGRAM\n#pragma vertex v\nENDHLSL } } }",
        )
        .unwrap();
        let index = ShaderIndex::scan(std::slice::from_ref(&dir));
        assert!(
            index
                .substitutions(unbound_graphics::GraphicsDevice::OpenGLCore)
                .is_empty()
        );
        assert!(
            index
                .substitutions(unbound_graphics::GraphicsDevice::Vulkan)
                .is_empty()
        );
        let listed: Vec<String> = index
            .substitutions(unbound_graphics::GraphicsDevice::Metal)
            .into_iter()
            .map(|(message, unmeasured)| {
                assert!(unmeasured);
                message
            })
            .collect();
        std::fs::remove_dir_all(&dir).ok();
        assert_eq!(
            listed,
            [
                "shader `Tests/Listed` under render pipeline `UniversalPipeline`: SubShader 0 has \
                 a domain stage (`#pragma domain`), which Unbound's renderer does not run; \
                 Unbound draws SubShader 1 where it is not measured whether the Unity Editor on Metal \
                 draws SubShader 0 or passes over it and draws SubShader 1",
                "shader `Tests/Untagged` under every render pipeline: SubShader 0 has a geometry \
                 stage (`#pragma geometry`), which Unbound's renderer does not run; Unbound draws \
                 SubShader 1 where it is not measured whether the Unity Editor on Metal draws \
                 SubShader 0 or passes over it and draws SubShader 1",
            ]
        );
    }

    #[test]
    fn syntax_errors_reports_unknown_directive_and_accepts_valid_shaderlab() {
        let valid = r#"Shader "Tests/Valid"
{
    Properties { _Color ("Color", Color) = (1,1,1,1) }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        LOD 100
        Cull Off
        Blend SrcAlpha OneMinusSrcAlpha
        Pass
        {
            Name "Forward"
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            ENDCG
        }
    }
    Fallback "Diffuse"
    CustomEditor "MyEditor"
}"#;
        assert!(ShaderLab::syntax_errors(valid).is_empty());

        let broken = "Shader \"Tests/Broken\"\n{\n    SubShader\n    {\n        InvalidDirectiveXYZ 123\n        Pass { Color (1,0,0,1) }\n    }\n}\n";
        let errs = ShaderLab::syntax_errors(broken);
        assert_eq!(errs.len(), 1);
        assert_eq!(errs[0].0, 5);
        assert!(errs[0].1.contains("InvalidDirectiveXYZ"));

        let unclosed = "Shader \"Tests/Unclosed\" {\n    SubShader {\n        Pass {\n            CGPROGRAM\n            void v() {}\n";
        let errs = ShaderLab::syntax_errors(unclosed);
        assert_eq!(errs.len(), 1);
        assert_eq!(errs[0].0, 4);

        let missing_brace =
            "Shader \"Tests/MissingBrace\" {\n    SubShader {\n        Tags foo\n    }\n}\n";
        let errs = ShaderLab::syntax_errors(missing_brace);
        assert_eq!(errs.len(), 1);
        assert_eq!(errs[0].0, 3);
        assert!(errs[0].1.contains("expected '{'"));

        let missing_props_brace = "Shader \"Tests/MissingProps\" {\n    Properties\n}\n";
        let errs = ShaderLab::syntax_errors(missing_props_brace);
        assert_eq!(errs.len(), 1);
        assert!(errs[0].1.contains("expected '{'"));

        let multiline = "Shader \"Tests/Multiline\" {\n    SubShader {\n        Blend SrcAlpha\n            OneMinusSrcAlpha\n        Pass {\n            Color (\n                1, 0, 0, 1\n            )\n        }\n    }\n}\n";
        assert!(ShaderLab::syntax_errors(multiline).is_empty());

        let case_insensitive_top = "Shader \"Tests/CaseInsensitiveTop\" {\n    SubShader { Pass { Color (1,1,1,1) } }\n    dependency \"BaseMapShader\" = \"Hidden/Base\"\n    customeditorforrenderpipeline \"MyEditor\" \"MyPipeline\"\n}\n";
        assert!(ShaderLab::syntax_errors(case_insensitive_top).is_empty());

        let trailing_junk = "Shader \"Tests/Junk\" {\n    SubShader {\n        Cull Off\n        BogusNextLine\n    }\n}\n";
        let errs = ShaderLab::syntax_errors(trailing_junk);
        assert_eq!(errs.len(), 1);
        assert_eq!(errs[0].0, 4);
        assert!(errs[0].1.contains("BogusNextLine"));
    }

    #[test]
    fn block_and_line_comments_hide_program_blocks_and_strings_keep_keywords() {
        let source = r#"Shader "Tests/CommentedPass" {
    CGINCLUDE
    float sharedVal() { return 1.0; }
    ENDCG
    SubShader {
        // CGPROGRAM
        /* CGPROGRAM
           #pragma vertex bogus
           ENDCG */
        Pass {
            Name "CGPROGRAM"
            // /* not a block comment
            /* // */ CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            half4 frag() : SV_Target { return sharedVal(); }
            ENDCG
        }
        /*Pass {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            CGPROGRAM
            #pragma vertex vertShadowCaster
            #pragma fragment fragShadowCaster
            float4 vertShadowCaster(float4 p : POSITION) : SV_POSITION { return p; }
            half4 fragShadowCaster() : SV_Target { return 1; }
            ENDCG
        }*/
    }
}"#;
        assert!(ShaderLab::syntax_errors(source).is_empty());
        let lab = ShaderLab::parse(source).unwrap();
        assert!(lab.has_subshader);
        assert_eq!(lab.subshaders.len(), 1);
        assert!(!lab.subshaders[0].unsupported);
        assert_eq!(lab.passes.len(), 1);
        assert_eq!(lab.passes[0].name, "CGPROGRAM");
        let prog = lab.passes[0].program.as_ref().unwrap();
        assert!(!prog.surface);
        assert!(prog.code.contains("float sharedVal()"));
        assert!(prog.code.contains("#pragma vertex vert"));
        assert!(!prog.code.contains("vertShadowCaster"));
    }

    #[test]
    fn subshader_program_without_surface_pragma_does_not_panic_and_reports_error() {
        let no_surface = r#"Shader "Tests/SubNoSurface" {
    SubShader {
        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag
        float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
        half4 frag() : SV_Target { return 1; }
        ENDCG
    }
}"#;
        let lab = ShaderLab::parse(no_surface).unwrap();
        assert!(!lab.has_subshader);
        assert!(lab.passes.is_empty());
        assert!(lab.subshaders[0].unsupported);
        let errs = ShaderLab::syntax_errors(no_surface);
        assert_eq!(errs.len(), 1);
        assert!(errs[0].1.contains("#pragma surface"));

        // A commented-out `#pragma surface` in a SubShader block is also not a surface shader.
        let commented_surface = r#"Shader "Tests/CommentedSurface" {
    SubShader {
        Pass {
            Name "P0"
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
            half4 frag() : SV_Target { return 1; }
            ENDCG
        }
        CGPROGRAM
        /* #pragma surface surf Standard */
        // #pragma surface surf Lambert
        #pragma vertex vert
        ENDCG
    }
}"#;
        let lab = ShaderLab::parse(commented_surface).unwrap();
        assert!(!lab.has_subshader);
        assert!(lab.passes.is_empty());
        assert!(lab.subshaders[0].unsupported);
        assert!(!ShaderLab::syntax_errors(commented_surface).is_empty());

        // Valid surface shader with a commented-out earlier `#pragma surface` still generates passes.
        let live_surface = r#"Shader "Tests/LiveSurface" {
    SubShader {
        CGPROGRAM
        //#pragma surface surf Standard alpha:fade
        #pragma surface surf Lambert noforwardadd // trailing comment
        void surf() {}
        ENDCG
    }
}"#;
        assert!(ShaderLab::syntax_errors(live_surface).is_empty());
        let lab = ShaderLab::parse(live_surface).unwrap();
        assert!(lab.has_subshader);
        assert!(!lab.subshaders[0].unsupported);
        assert!(
            lab.passes
                .iter()
                .all(|p| p.states.tags.get("LightMode").map(String::as_str) != Some("ForwardAdd"))
        );
    }

    #[test]
    fn path_of_and_clone_with_extra_roots_match_get_without_parsing() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-shaderindex-pathof-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let proj = dir.join("proj");
        let generated = generated_shaders_in(&dir.join("UnboundData"));
        let extra = dir.join("extra");
        std::fs::create_dir_all(&proj).unwrap();
        std::fs::create_dir_all(&generated).unwrap();
        std::fs::create_dir_all(&extra).unwrap();

        let proj_shared = proj.join("Shared.shader");
        let extra_shared = extra.join("Shared.shader");
        let extra_legacy = extra.join("VertexLit.shader");
        let extra_shadowed = extra.join("Shadowed.shader");
        std::fs::write(
            &proj_shared,
            "Shader \"Custom/Shared\" { SubShader { Pass {} } }\n",
        )
        .unwrap();
        std::fs::write(
            &extra_shared,
            "Shader \"Custom/Shared\" { SubShader { Pass {} } }\n",
        )
        .unwrap();
        std::fs::write(
            &extra_legacy,
            "Shader \"Legacy Shaders/VertexLit\" { SubShader { Pass {} } }\n",
        )
        .unwrap();
        std::fs::write(
            &extra_shadowed,
            "Shader \"Custom/Shadowed\" { SubShader { Pass {} } }\n",
        )
        .unwrap();

        let mut base = ShaderIndex::scan_with(
            &[proj.clone(), generated.clone()],
            Some(SelectionRules::Unity6000_0),
            Some(test_unbound_dir),
        );
        assert_eq!(base.live.len(), 1);
        // Simulate a newly written shader appearing in the live GeneratedShaders root after the
        // initial project scan, before `clone_scanned_with_extra_roots` adds lower-priority roots.
        let gen_shadowed = generated.join("Shadowed.shader");
        std::fs::write(
            &gen_shadowed,
            "Shader \"Custom/Shadowed#0123456789abcdef\" { SubShader { Pass {} } }\n",
        )
        .unwrap();
        for (_, seen) in &mut base.live {
            *seen = Some(std::time::SystemTime::UNIX_EPOCH);
        }
        let mut combined = base.clone_scanned_with_extra_roots(&[extra.clone()]);

        // Earlier project root and refreshed live GeneratedShaders root win over extra roots,
        // legacy fallback resolves, and nothing is parsed.
        assert_eq!(combined.path_of("Custom/Shared"), Some(&proj_shared));
        assert_eq!(combined.path_of("Custom/Shadowed"), Some(&gen_shadowed));
        assert_eq!(combined.path_of("VertexLit"), Some(&extra_legacy));
        assert_eq!(combined.path_of("Missing/Shader"), None);
        assert!(combined.parsed.is_empty());

        // `get()` resolves the exact same paths.
        assert_eq!(
            combined.get("Custom/Shared").map(|l| &l.path),
            Some(&proj_shared)
        );
        assert_eq!(
            combined.get("Custom/Shadowed").map(|l| &l.path),
            Some(&gen_shadowed)
        );
        assert_eq!(
            combined.get("VertexLit").map(|l| &l.path),
            Some(&extra_legacy)
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn shader_name_fast_path_handles_comments_bom_and_fallback() {
        assert_eq!(
            shader_name("\u{feff}// lead comment\n/* block\ncomment */ Shader /* mid */ \"URP/Fast\" {\nSubShader { Pass { HLSLPROGRAM\nENDHLSL } }\n}").as_deref(),
            Some("URP/Fast")
        );
        assert_eq!(
            shader_name("CGINCLUDE\n// Shader \"Wrong\"\nENDCG\nShader \"AfterBlock\" {}")
                .as_deref(),
            Some("AfterBlock")
        );
        assert_eq!(
            shader_name("shader \"Lower/Case\" {}").as_deref(),
            Some("Lower/Case")
        );
        assert_eq!(
            shader_name("SHADER \"Upper/Case\" {}").as_deref(),
            Some("Upper/Case")
        );
        assert_eq!(shader_name("/* only comment */"), None);
    }

    #[test]
    fn lowercase_and_mixed_case_shaderlab_keywords_parse_and_index() {
        let source = r#"
            // leading comment
            shader "Custom/LowerCase" {
                properties {
                    _Tint ("Tint", color) = (0.25, 0.5, 0.75, 1)
                    _Scale ("Scale", float) = 0.5
                }
                subshader {
                    tags { "Queue" = "Transparent" }
                    pass {
                        name "MAIN"
                        material {
                            diffuse (0.1, 0.2, 0.3, 1)
                            ambient (0.4, 0.5, 0.6, 1)
                            specular (0.7, 0.8, 0.9, 1)
                            emission (0.2, 0.3, 0.4, 1)
                            shininess 0.5
                        }
                        bindchannels {
                            bind "vertex", vertex
                        }
                    }
                }
                fallback "Custom/Fallback"
                customeditor "CustomInspector"
            }
        "#;
        let lab = ShaderLab::parse(source).expect("lowercase shader header must parse");
        assert_eq!(lab.name, "Custom/LowerCase");
        assert_eq!(lab.fallback.as_deref(), Some("Custom/Fallback"));
        assert_eq!(lab.properties.len(), 2);
        assert!(lab.colors.contains("_Tint"));
        assert_eq!(lab.passes.len(), 1);
        assert_eq!(lab.passes[0].name, "MAIN");
        assert_eq!(
            lab.passes[0].states.tags.get("Queue").map(String::as_str),
            Some("Transparent")
        );
        let mat = lab.passes[0]
            .states
            .fixed
            .material
            .as_ref()
            .expect("lowercase Material block must parse");
        assert!(mat.diffuse.is_some());
        assert!(mat.ambient.is_some());
        assert!(mat.specular.is_some());
        assert!(mat.emission.is_some());
        assert!(mat.shininess.is_some());
        assert_eq!(
            lab.passes[0].states.fixed.bindings.as_deref(),
            Some(&[("vertex".to_string(), "vertex".to_string())][..])
        );
        assert!(ShaderLab::syntax_errors(source).is_empty());

        // ShaderIndex scans and loads lowercase `shader "..."` files from disk.
        let dir = std::env::temp_dir().join(format!(
            "unbound-shaderlab-lower-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("Lower.shader");
        std::fs::write(&file, source).unwrap();
        let mut index = ShaderIndex::scan(&[dir.clone()]);
        assert_eq!(index.path_of("Custom/LowerCase"), Some(&file));
        assert_eq!(
            index.get("Custom/LowerCase").map(|l| l.name.as_str()),
            Some("Custom/LowerCase")
        );
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn strip_shaderlab_preserves_utf8_and_pragma_after_line_comment_slash_star() {
        let src = r#"Shader "Custom/Тест — 日本語" {
            Properties {
                _Color ("Цвет — カラー", Color) = (1,1,1,1)
            }
            SubShader {
                Pass {
                    HLSLPROGRAM
                    // comment containing /* should not swallow following pragmas
                    #pragma vertex vert
                    #pragma fragment frag
                    float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                    float4 frag() : SV_Target { return 1; }
                    ENDHLSL
                }
            }
        }"#;
        let stripped = strip_shaderlab_for_bundle(src);
        assert!(stripped.contains("Custom/Тест — 日本語"));
        assert!(stripped.contains("Цвет — カラー"));
        assert!(stripped.contains("#pragma vertex vert"));
        assert!(stripped.contains("#pragma fragment frag"));
        let parsed =
            ShaderLab::parse_file(&stripped, Path::new("Utf8.shader")).expect("parse stripped");
        assert_eq!(parsed.name, "Custom/Тест — 日本語");
        assert_eq!(parsed.passes.len(), 1);
    }
}
