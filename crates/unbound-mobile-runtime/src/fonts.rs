//! Pure-Rust TrueType/OpenType font loading, OpenType shaping (`GPOS`/`GSUB`/`kern`), synthetic
//! `FontStyle` Bold/Italic, color emoji (`COLR`/`CBDT`/`sbix`), and glyph rasterization
//! (`ab_glyph` + `ttf-parser`) shared by the Android and iOS runtimes, backing `UnityEngine.Font`,
//! uGUI `Text`, UI Toolkit, and dynamic `TextCore`/`TextMeshPro`.

use ab_glyph::{Font, FontVec, GlyphId, PxScale, ScaleFont, point};
use serde::Deserialize;
use serde_json::{Value, json};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, OnceLock};
use unbound_bundle::font_features::FontFeatures;

/// Unity `GlyphRenderMode` color flag bit (`COLOR = 69652`, `COLOR_HINTED = 69656`).
const GLYPH_RENDER_MODE_COLOR_BIT: i32 = 0x10000;
/// FreeType / TextCore `FT_LOAD_NO_SCALE` (`GlyphLoadFlags.LOAD_NO_SCALE`).
const GLYPH_LOAD_NO_SCALE: i32 = 0x1;

#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct GlyphInfo {
    pub advance: f32,
    pub left: i32,
    pub top: f32,
    pub width: i32,
    pub height: i32,
}

#[repr(C)]
#[derive(Debug, Clone, Copy, Default)]
pub struct TextCoreGlyphInfo {
    pub width: f32,
    pub height: f32,
    pub bearing_x: f32,
    pub bearing_y: f32,
    pub advance: f32,
    pub rect_width: i32,
    pub rect_height: i32,
    pub padding: i32,
}

struct LoadedFont {
    data: Arc<[u8]>,
    face_index: u32,
    font: FontVec,
    features: OnceLock<FontFeatures>,
    family: String,
    style: String,
    units_per_em: i32,
    ascender: i32,
    descender: i32,
    line_gap: i32,
    y_max: i32,
    y_min: i32,
    underline: (i16, i16),
    strikeout: (i16, i16),
    superscript: (i16, i16),
    subscript: (i16, i16),
    glyph_count: usize,
    face_count: u32,
    has_color: bool,
    is_bold: bool,
    is_italic: bool,
}

impl LoadedFont {
    fn ttf_face(&self) -> Option<ttf_parser::Face<'_>> {
        ttf_parser::Face::parse(&self.data, self.face_index).ok()
    }

    fn features(&self) -> Option<&FontFeatures> {
        let face = self.ttf_face()?;
        Some(self.features.get_or_init(|| FontFeatures::read(&face)))
    }
}

#[derive(Default)]
struct FontRegistry {
    next_handle: u64,
    faces: HashMap<u64, Arc<LoadedFont>>,
    data_cache: HashMap<(u64, u64, usize, u32), u64>,
}

fn hash_font_data_key(bytes: &[u8], face_index: u32) -> (u64, u64, usize, u32) {
    const FNV_OFFSET_A: u64 = 0xcbf29ce484222325;
    const FNV_OFFSET_B: u64 = 0x84222325cbf29ce4;
    const FNV_PRIME: u64 = 0x100000001b3;
    let mut h1 = FNV_OFFSET_A;
    for &b in bytes {
        h1 ^= u64::from(b);
        h1 = h1.wrapping_mul(FNV_PRIME);
    }
    let mut h2 = FNV_OFFSET_B;
    for &b in bytes.iter().rev() {
        h2 ^= u64::from(b);
        h2 = h2.wrapping_mul(FNV_PRIME);
    }
    (h1, h2, bytes.len(), face_index)
}

static REGISTRY: OnceLock<Mutex<FontRegistry>> = OnceLock::new();

fn registry() -> &'static Mutex<FontRegistry> {
    REGISTRY.get_or_init(|| Mutex::new(FontRegistry::default()))
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OpenRequest {
    #[serde(default)]
    pub guid: Option<String>,
    #[serde(default)]
    pub file: Option<String>,
    #[serde(default)]
    pub data: Option<String>,
    #[serde(default)]
    pub builtin: Option<String>,
    #[serde(default)]
    pub names: Option<Vec<String>>,
    #[serde(default)]
    pub face_index: u32,
}

const SYSTEM_FONT_DIRS: &[&str] = &[
    "/system/fonts",
    "/system/product/fonts",
    "/System/Library/Fonts/Core",
    "/System/Library/Fonts/CoreUI",
    "/System/Library/Fonts/CoreAddition",
    "/System/Library/Fonts/Supplemental",
    "/System/Library/Fonts",
    "/usr/share/fonts/truetype/dejavu",
    "/usr/share/fonts/truetype/liberation",
];

fn is_font_file_ext(path: &Path) -> bool {
    path.extension().and_then(|e| e.to_str()).is_some_and(|e| {
        e.eq_ignore_ascii_case("ttf")
            || e.eq_ignore_ascii_case("otf")
            || e.eq_ignore_ascii_case("ttc")
    })
}

fn find_system_font(preferred: &[String]) -> Option<PathBuf> {
    for want in preferred {
        let needle = want.to_ascii_lowercase().replace(' ', "");
        if needle.is_empty() {
            continue;
        }
        for dir in SYSTEM_FONT_DIRS {
            let Ok(entries) = std::fs::read_dir(dir) else {
                continue;
            };
            for entry in entries.flatten() {
                let path = entry.path();
                if !is_font_file_ext(&path) {
                    continue;
                }
                let stem = path
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .unwrap_or("")
                    .to_ascii_lowercase()
                    .replace(['-', '_', ' '], "");
                if stem.contains(&needle) {
                    return Some(path);
                }
            }
        }
    }
    for candidate in [
        "/system/fonts/Roboto-Regular.ttf",
        "/system/fonts/RobotoStatic-Regular.ttf",
        "/system/fonts/DroidSans.ttf",
        "/system/fonts/NotoSans-Regular.ttf",
        "/System/Library/Fonts/Core/Helvetica.ttc",
        "/System/Library/Fonts/Core/SFUI.ttf",
        "/System/Library/Fonts/CoreUI/SFUI.ttf",
        "/System/Library/Fonts/Supplemental/Arial.ttf",
        "/System/Library/Fonts/Helvetica.ttc",
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
    ] {
        let p = Path::new(candidate);
        if p.is_file() {
            return Some(p.to_path_buf());
        }
    }
    for dir in SYSTEM_FONT_DIRS {
        if let Ok(entries) = std::fs::read_dir(dir) {
            let mut fonts: Vec<PathBuf> = entries
                .flatten()
                .map(|e| e.path())
                .filter(|p| is_font_file_ext(p))
                .collect();
            fonts.sort();
            if let Some(first) = fonts.into_iter().next() {
                return Some(first);
            }
        }
    }
    None
}

fn decode_base64(input: &str) -> Option<Vec<u8>> {
    let mut out = Vec::with_capacity(input.len() * 3 / 4);
    let mut buf: u32 = 0;
    let mut bits: u32 = 0;
    for b in input.bytes() {
        let val = match b {
            b'A'..=b'Z' => (b - b'A') as u32,
            b'a'..=b'z' => (b - b'a' + 26) as u32,
            b'0'..=b'9' => (b - b'0' + 52) as u32,
            b'+' => 62,
            b'/' => 63,
            b'=' | b'\r' | b'\n' | b' ' | b'\t' => continue,
            _ => return None,
        };
        buf = (buf << 6) | val;
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push(((buf >> bits) & 0xFF) as u8);
        }
    }
    Some(out)
}

fn read_name_entry(face: &ttf_parser::Face<'_>, id: u16) -> Option<String> {
    let mut fallback = None;
    for name in face.names() {
        if name.name_id != id {
            continue;
        }
        let Some(s) = name.to_string() else {
            continue;
        };
        if s.is_empty() {
            continue;
        }
        if name.platform_id == ttf_parser::PlatformId::Windows && name.language_id == 0x0409 {
            return Some(s);
        }
        if fallback.is_none() {
            fallback = Some(s);
        }
    }
    fallback
}

fn parse_and_register(
    bytes: Vec<u8>,
    face_index: u32,
    family_hint: String,
) -> Option<(u64, Arc<LoadedFont>)> {
    let data: Arc<[u8]> = Arc::from(bytes.clone());
    let font = FontVec::try_from_vec_and_index(bytes, face_index).ok()?;
    let ttf = ttf_parser::Face::parse(&data, face_index).ok()?;

    let upem = i32::from(ttf.units_per_em()).max(1);
    let ascender = i32::from(ttf.ascender());
    let descender = i32::from(ttf.descender());
    let line_gap = i32::from(ttf.line_gap());
    let bbox = ttf.global_bounding_box();
    let y_max = i32::from(bbox.y_max);
    let y_min = i32::from(bbox.y_min);
    let glyph_count = usize::from(ttf.number_of_glyphs());
    let face_count = ttf_parser::fonts_in_collection(&data).unwrap_or(1);

    let family = read_name_entry(&ttf, ttf_parser::name_id::TYPOGRAPHIC_FAMILY)
        .or_else(|| read_name_entry(&ttf, ttf_parser::name_id::FAMILY))
        .unwrap_or(family_hint);
    let style = read_name_entry(&ttf, ttf_parser::name_id::TYPOGRAPHIC_SUBFAMILY)
        .or_else(|| read_name_entry(&ttf, ttf_parser::name_id::SUBFAMILY))
        .unwrap_or_else(|| "Regular".to_string());

    let underline = ttf
        .underline_metrics()
        .map_or((-(upem / 10) as i16, (upem / 20).max(1) as i16), |m| {
            (m.position, m.thickness)
        });
    let strikeout = ttf
        .strikeout_metrics()
        .map_or((0, 0), |m| (m.position, m.thickness));
    let superscript = ttf
        .superscript_metrics()
        .map_or((0, 0), |m| (m.y_offset, m.y_size));
    let subscript = ttf
        .subscript_metrics()
        .map_or((0, 0), |m| (m.y_offset, m.y_size));

    let tables = ttf.tables();
    let has_color = tables.colr.is_some()
        || tables.cbdt.is_some()
        || tables.sbix.is_some()
        || tables.svg.is_some();
    let is_bold = ttf.is_bold();
    let is_italic = ttf.is_italic() || ttf.is_oblique();

    let loaded = Arc::new(LoadedFont {
        data,
        face_index,
        font,
        features: OnceLock::new(),
        family,
        style,
        units_per_em: upem,
        ascender,
        descender,
        line_gap,
        y_max,
        y_min,
        underline,
        strikeout,
        superscript,
        subscript,
        glyph_count,
        face_count,
        has_color,
        is_bold,
        is_italic,
    });
    let mut reg = registry().lock().unwrap_or_else(|e| e.into_inner());
    reg.next_handle = reg.next_handle.wrapping_add(1).max(1);
    let handle = reg.next_handle;
    reg.faces.insert(handle, loaded.clone());
    Some((handle, loaded))
}

/// Handles `Native.Call("font-open", ...)`.
pub fn open(
    request_json: &str,
    resolve_guid: impl Fn(&str) -> Option<PathBuf>,
    resolve_path: impl Fn(&str) -> Option<PathBuf>,
) -> Result<Value, String> {
    let req: OpenRequest = serde_json::from_str(request_json)
        .map_err(|e| format!("invalid font-open request: {e}"))?;

    let found = true;
    let mut data_cache_key: Option<(u64, u64, usize, u32)> = None;
    let (bytes, family_hint) = if let Some(ref b64) = req.data {
        let bytes = decode_base64(b64).ok_or_else(|| "invalid base64 font data".to_string())?;
        let key = hash_font_data_key(&bytes, req.face_index);
        if let Some((handle, face)) = {
            let reg = registry().lock().unwrap_or_else(|e| e.into_inner());
            reg.data_cache
                .get(&key)
                .copied()
                .and_then(|h| reg.faces.get(&h).cloned().map(|f| (h, f)))
        } {
            return Ok(json!({
                "handle": handle,
                "unitsPerEm": face.units_per_em,
                "ascender": face.ascender,
                "descender": face.descender,
                "lineGap": face.line_gap,
                "yMax": face.y_max,
                "yMin": face.y_min,
                "family": face.family,
                "style": face.style,
                "found": found,
            }));
        }
        data_cache_key = Some(key);
        (bytes, "Embedded".to_string())
    } else if let Some(ref guid) = req.guid {
        if let Some(path) = resolve_guid(guid) {
            let hint = path
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("Font")
                .to_string();
            let bytes =
                std::fs::read(&path).map_err(|e| format!("reading {}: {e}", path.display()))?;
            (bytes, hint)
        } else {
            return Err(format!("no font asset for guid {guid}"));
        }
    } else if let Some(ref file) = req.file {
        let path = if Path::new(file).is_file() {
            PathBuf::from(file)
        } else if let Some(p) = resolve_path(file) {
            p
        } else {
            return Err(format!("font file not found: {file}"));
        };
        let hint = path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("Font")
            .to_string();
        let bytes = std::fs::read(&path).map_err(|e| format!("reading {}: {e}", path.display()))?;
        (bytes, hint)
    } else {
        let preferred = req
            .names
            .clone()
            .unwrap_or_else(|| req.builtin.clone().map(|b| vec![b]).unwrap_or_default());
        let Some(path) = find_system_font(&preferred) else {
            return Err("no system font found".to_string());
        };
        let hint = path
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("System")
            .to_string();
        let bytes = std::fs::read(&path).map_err(|e| format!("reading {}: {e}", path.display()))?;
        (bytes, hint)
    };

    let (handle, face) = parse_and_register(bytes, req.face_index, family_hint)
        .ok_or_else(|| "failed to parse TrueType/OpenType font".to_string())?;
    if let Some(key) = data_cache_key {
        let mut reg = registry().lock().unwrap_or_else(|e| e.into_inner());
        reg.data_cache.insert(key, handle);
    }

    Ok(json!({
        "handle": handle,
        "unitsPerEm": face.units_per_em,
        "ascender": face.ascender,
        "descender": face.descender,
        "lineGap": face.line_gap,
        "yMax": face.y_max,
        "yMin": face.y_min,
        "family": face.family,
        "style": face.style,
        "found": found,
    }))
}

#[derive(Deserialize)]
struct KerningRequest {
    handle: u64,
    firsts: Option<Vec<u16>>,
    seconds: Option<Vec<u16>>,
}

#[derive(Deserialize)]
struct LegacyKerningRequest {
    handle: u64,
    pixels: i32,
    #[serde(default)]
    unscaled: bool,
}

#[derive(Deserialize)]
struct PairAdjustmentsRequest {
    handle: u64,
    glyphs: Option<Vec<u32>>,
    lookup: Option<i32>,
    second: Option<u32>,
}

#[derive(Deserialize)]
struct LigaturesRequest {
    handle: u64,
    glyphs: Option<Vec<u32>>,
    lookup: Option<i32>,
}

#[derive(Deserialize)]
struct SingleAdjustmentsRequest {
    handle: u64,
    glyphs: Vec<u32>,
    lookup: i32,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MarksRequest {
    handle: u64,
    glyphs: Option<Vec<u32>>,
    lookup: Option<i32>,
    #[serde(default)]
    mark_to_mark: bool,
    #[serde(default)]
    zero_terminated: bool,
    #[serde(default)]
    preserve_missing: bool,
}

/// Shared `NativeApi.Call` dispatcher for all `font-*` RPCs on Android and iOS.
pub fn handle_font_call(
    method: &str,
    request: &str,
    resolve_guid: impl Fn(&str) -> Option<PathBuf>,
    resolve_path: impl Fn(&str) -> Option<PathBuf>,
) -> Option<Result<String, String>> {
    match method {
        "font-open" => Some(open(request, resolve_guid, resolve_path).map(|v| v.to_string())),
        "font-face" => {
            let handle = serde_json::from_str::<Value>(request)
                .ok()
                .and_then(|v| v.get("handle").and_then(Value::as_u64))
                .unwrap_or(0);
            Some(describe(handle).map(|v| v.to_string()))
        }
        "font-strike" => {
            let parsed = serde_json::from_str::<Value>(request).ok();
            let handle = parsed
                .as_ref()
                .and_then(|v| v.get("handle").and_then(Value::as_u64))
                .unwrap_or(0);
            let pixels = parsed
                .as_ref()
                .and_then(|v| v.get("pixels").and_then(Value::as_i64))
                .unwrap_or(16) as i32;
            Some(strike(handle, pixels).map(|v| v.to_string()))
        }
        "font-has-character" => {
            let parsed = serde_json::from_str::<Value>(request).ok();
            let handle = parsed
                .as_ref()
                .and_then(|v| v.get("handle").and_then(Value::as_u64))
                .unwrap_or(0);
            let cp = parsed
                .as_ref()
                .and_then(|v| v.get("codepoint").and_then(Value::as_u64))
                .unwrap_or(0) as u32;
            Some(Ok(if has_char(handle, cp) {
                "true"
            } else {
                "false"
            }
            .to_string()))
        }
        "font-os-fonts" => Some(Ok(os_fonts().to_string())),
        "font-kerning" => Some(
            serde_json::from_str::<KerningRequest>(request)
                .map_err(|e| format!("invalid font-kerning request: {e}"))
                .and_then(|r| kerning(r.handle, r.firsts.as_deref(), r.seconds.as_deref()))
                .map(|v| v.to_string()),
        ),
        "font-legacy-kerning" => Some(
            serde_json::from_str::<LegacyKerningRequest>(request)
                .map_err(|e| format!("invalid font-legacy-kerning request: {e}"))
                .and_then(|r| legacy_kerning(r.handle, r.pixels, r.unscaled))
                .map(|v| v.to_string()),
        ),
        "font-pair-adjustments" => Some(
            serde_json::from_str::<PairAdjustmentsRequest>(request)
                .map_err(|e| format!("invalid font-pair-adjustments request: {e}"))
                .and_then(|r| pair_adjustments(r.handle, r.glyphs.as_deref(), r.lookup, r.second))
                .map(|v| v.to_string()),
        ),
        "font-ligatures" => Some(
            serde_json::from_str::<LigaturesRequest>(request)
                .map_err(|e| format!("invalid font-ligatures request: {e}"))
                .and_then(|r| ligatures(r.handle, r.glyphs.as_deref(), r.lookup))
                .map(|v| v.to_string()),
        ),
        "font-single-adjustments" => Some(
            serde_json::from_str::<SingleAdjustmentsRequest>(request)
                .map_err(|e| format!("invalid font-single-adjustments request: {e}"))
                .and_then(|r| single_adjustments(r.handle, &r.glyphs, r.lookup))
                .map(|v| v.to_string()),
        ),
        "font-marks" => Some(
            serde_json::from_str::<MarksRequest>(request)
                .map_err(|e| format!("invalid font-marks request: {e}"))
                .and_then(|r| {
                    marks(
                        r.handle,
                        r.glyphs.as_deref(),
                        r.lookup,
                        r.mark_to_mark,
                        r.zero_terminated,
                        r.preserve_missing,
                    )
                })
                .map(|v| v.to_string()),
        ),
        _ => None,
    }
}

fn get_face(handle: u64) -> Option<Arc<LoadedFont>> {
    registry()
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .faces
        .get(&handle)
        .cloned()
}

pub fn describe(handle: u64) -> Result<Value, String> {
    let face = get_face(handle).ok_or_else(|| format!("unknown font handle {handle}"))?;
    Ok(json!({
        "unitsPerEm": face.units_per_em,
        "ascender": face.ascender,
        "descender": face.descender,
        "lineGap": face.line_gap,
        "family": face.family,
        "style": face.style,
        "underline": [face.underline.0, face.underline.1],
        "strikeout": [face.strikeout.0, face.strikeout.1],
        "superscript": [face.superscript.0, face.superscript.1],
        "subscript": [face.subscript.0, face.subscript.1],
        "glyphCount": face.glyph_count,
        "faceCount": face.face_count,
        "color": face.has_color,
    }))
}

pub fn kerning(
    handle: u64,
    firsts: Option<&[u16]>,
    seconds: Option<&[u16]>,
) -> Result<Value, String> {
    let loaded = get_face(handle).ok_or_else(|| format!("unknown font handle {handle}"))?;
    let ttf = loaded
        .ttf_face()
        .ok_or_else(|| "font face unavailable".to_string())?;
    let pairs = unbound_bundle::font_features::kerning(&ttf, firsts, seconds);
    Ok(json!(
        pairs
            .iter()
            .map(|(a, b, v)| json!([a, b, v]))
            .collect::<Vec<_>>()
    ))
}

pub fn legacy_kerning(handle: u64, pixels: i32, unscaled: bool) -> Result<Value, String> {
    let loaded = get_face(handle).ok_or_else(|| format!("unknown font handle {handle}"))?;
    let ttf = loaded
        .ttf_face()
        .ok_or_else(|| "font face unavailable".to_string())?;
    let pairs = unbound_bundle::font_features::legacy_kerning(&ttf, pixels, unscaled);
    Ok(json!(pairs))
}

pub fn pair_adjustments(
    handle: u64,
    glyphs: Option<&[u32]>,
    lookup: Option<i32>,
    second: Option<u32>,
) -> Result<Value, String> {
    let loaded = get_face(handle).ok_or_else(|| format!("unknown font handle {handle}"))?;
    let ttf = loaded
        .ttf_face()
        .ok_or_else(|| "font face unavailable".to_string())?;
    let features = loaded
        .features()
        .ok_or_else(|| "font features unavailable".to_string())?;
    serde_json::to_value(features.pair_adjustments_to(&ttf, glyphs, lookup, second))
        .map_err(|e| e.to_string())
}

pub fn ligatures(
    handle: u64,
    glyphs: Option<&[u32]>,
    lookup: Option<i32>,
) -> Result<Value, String> {
    let loaded = get_face(handle).ok_or_else(|| format!("unknown font handle {handle}"))?;
    let features = loaded
        .features()
        .ok_or_else(|| "font features unavailable".to_string())?;
    serde_json::to_value(features.ligatures(glyphs, lookup)).map_err(|e| e.to_string())
}

pub fn single_adjustments(handle: u64, glyphs: &[u32], lookup: i32) -> Result<Value, String> {
    let loaded = get_face(handle).ok_or_else(|| format!("unknown font handle {handle}"))?;
    let features = loaded
        .features()
        .ok_or_else(|| "font features unavailable".to_string())?;
    serde_json::to_value(features.single_adjustments(glyphs, lookup)).map_err(|e| e.to_string())
}

pub fn marks(
    handle: u64,
    glyphs: Option<&[u32]>,
    lookup: Option<i32>,
    mark_to_mark: bool,
    zero_terminated: bool,
    preserve_missing: bool,
) -> Result<Value, String> {
    let loaded = get_face(handle).ok_or_else(|| format!("unknown font handle {handle}"))?;
    let features = loaded
        .features()
        .ok_or_else(|| "font features unavailable".to_string())?;
    serde_json::to_value(features.marks(
        glyphs,
        lookup,
        mark_to_mark,
        zero_terminated,
        preserve_missing,
    ))
    .map_err(|e| e.to_string())
}

pub fn strike(handle: u64, pixels: i32) -> Result<Value, String> {
    let loaded = get_face(handle).ok_or_else(|| format!("unknown font handle {handle}"))?;
    let Some(ttf) = loaded.ttf_face() else {
        return Ok(Value::Null);
    };
    // Bitmap-only fonts (no glyf/CFF outlines) with CBDT/sbix strikes report their nearest strike.
    let has_outlines =
        ttf.tables().glyf.is_some() || ttf.tables().cff.is_some() || ttf.tables().cff2.is_some();
    if !has_outlines && let Some(cbdt) = ttf.tables().cbdt {
        let _ = (cbdt, pixels);
        let ppem = pixels.max(1) as f32;
        let upem = f32::from(ttf.units_per_em().max(1));
        let scale = ppem / upem;
        let asc = f32::from(ttf.ascender()) * scale;
        let desc = f32::from(ttf.descender()) * scale;
        let height = (asc - desc + f32::from(ttf.line_gap()) * scale).max(ppem);
        return Ok(json!({
            "pointSize": ppem,
            "ascender": asc,
            "descender": desc,
            "lineHeight": height,
        }));
    }
    Ok(Value::Null)
}

pub fn has_char(handle: u64, codepoint: u32) -> bool {
    let Some(ch) = char::from_u32(codepoint) else {
        return false;
    };
    let Some(face) = get_face(handle) else {
        return false;
    };
    face.font.glyph_id(ch).0 != 0
}

pub fn glyph_index(handle: u64, codepoint: u32) -> u32 {
    let Some(ch) = char::from_u32(codepoint) else {
        return 0;
    };
    let Some(face) = get_face(handle) else {
        return 0;
    };
    u32::from(face.font.glyph_id(ch).0)
}

pub fn os_fonts() -> Value {
    let mut seen_names = std::collections::HashSet::new();
    let mut names = Vec::new();
    let mut paths = Vec::new();
    let mut faces = Vec::new();
    for dir in SYSTEM_FONT_DIRS {
        let Ok(entries) = std::fs::read_dir(dir) else {
            continue;
        };
        let mut files: Vec<PathBuf> = entries
            .flatten()
            .map(|e| e.path())
            .filter(|p| is_font_file_ext(p))
            .collect();
        files.sort();
        for path in files {
            let path_str = path.to_string_lossy().into_owned();
            let fallback_family = path
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("System")
                .to_string();
            let mut added_any = false;
            if let Ok(bytes) = std::fs::read(&path) {
                let count = ttf_parser::fonts_in_collection(&bytes).unwrap_or(1);
                for idx in 0..count {
                    if let Ok(ttf) = ttf_parser::Face::parse(&bytes, idx) {
                        let family = read_name_entry(&ttf, ttf_parser::name_id::TYPOGRAPHIC_FAMILY)
                            .or_else(|| read_name_entry(&ttf, ttf_parser::name_id::FAMILY))
                            .unwrap_or_else(|| fallback_family.clone());
                        let style =
                            read_name_entry(&ttf, ttf_parser::name_id::TYPOGRAPHIC_SUBFAMILY)
                                .or_else(|| read_name_entry(&ttf, ttf_parser::name_id::SUBFAMILY))
                                .unwrap_or_else(|| "Regular".to_string());
                        if seen_names.insert(family.clone()) {
                            names.push(family.clone());
                        }
                        if idx == 0 {
                            paths.push(path_str.clone());
                        }
                        faces.push(json!({
                            "family": family,
                            "style": style,
                            "path": path_str,
                            "index": idx
                        }));
                        added_any = true;
                    }
                }
            }
            if !added_any {
                if seen_names.insert(fallback_family.clone()) {
                    names.push(fallback_family.clone());
                }
                paths.push(path_str.clone());
                faces.push(json!({
                    "family": fallback_family,
                    "style": "Regular",
                    "path": path_str,
                    "index": 0
                }));
            }
        }
    }
    json!({ "names": names, "paths": paths, "faces": faces })
}

fn px_scale_for_em(font: &FontVec, em_size: f32) -> PxScale {
    let upem = font.units_per_em().unwrap_or(1000.0).max(1.0);
    let height = font.height_unscaled().max(1.0);
    PxScale::from(em_size.max(1.0) * (height / upem))
}

/// Applies synthetic italic horizontal shear (~12°, slope `0.2125566`, matching FreeType's
/// `0x0366A / 0x10000` oblique matrix) to a coverage bitmap around baseline `top`.
fn apply_synthetic_italic(
    src: &[u8],
    width: usize,
    height: usize,
    left: i32,
    top: f32,
) -> (Vec<u8>, usize, usize, i32) {
    if width == 0 || height == 0 {
        return (src.to_vec(), width, height, left);
    }
    const SLANT: f32 = 0.212_556_6;
    let y_top = top;
    let y_bot = top - (height as f32 - 1.0);
    let min_shift = (y_top * SLANT).min(y_bot * SLANT).floor() as i32;
    let max_shift = (y_top * SLANT).max(y_bot * SLANT).ceil() as i32;
    let extra_w = (max_shift - min_shift).max(0) as usize;
    let out_w = width + extra_w;
    let mut dst = vec![0u8; out_w * height];
    for y in 0..height {
        let y_above_base = top - y as f32;
        let shift = y_above_base * SLANT - min_shift as f32;
        for ox in 0..out_w {
            let sx = ox as f32 - shift;
            if sx < -1.0 || sx >= width as f32 {
                continue;
            }
            let x0 = sx.floor() as isize;
            let frac = sx - x0 as f32;
            let s0 = if x0 >= 0 && (x0 as usize) < width {
                f32::from(src[y * width + x0 as usize])
            } else {
                0.0
            };
            let s1 = if x0 + 1 >= 0 && ((x0 + 1) as usize) < width {
                f32::from(src[y * width + (x0 + 1) as usize])
            } else {
                0.0
            };
            dst[y * out_w + ox] = (s0 * (1.0 - frac) + s1 * frac).round().clamp(0.0, 255.0) as u8;
        }
    }
    (dst, out_w, height, left + min_shift)
}

/// Applies synthetic bold horizontal dilation matching FreeType `FT_GlyphSlot_Embolden` strength.
fn apply_synthetic_bold(
    src: &[u8],
    width: usize,
    height: usize,
    size: f32,
) -> (Vec<u8>, usize, usize, f32) {
    if width == 0 || height == 0 {
        return (src.to_vec(), width, height, 0.0);
    }
    let extra = ((size / 24.0).round() as usize).clamp(1, 4);
    let out_w = width + extra;
    let mut dst = vec![0u8; out_w * height];
    for y in 0..height {
        for x in 0..out_w {
            let mut m = 0u8;
            let x_start = x.saturating_sub(extra);
            let x_end = x.min(width - 1);
            for sx in x_start..=x_end {
                m = m.max(src[y * width + sx]);
            }
            dst[y * out_w + x] = m;
        }
    }
    (dst, out_w, height, extra as f32)
}

/// Rasterizes a legacy `UnityEngine.Font` glyph at `size` pixels-per-em, honoring `UnityEngine.FontStyle`
/// (`style & 1` = Bold, `style & 2` = Italic), returning top-row-first 8-bit coverage bytes and
/// baseline-relative metrics (`top` positive upward above baseline).
pub fn render_legacy_glyph(
    handle: u64,
    codepoint: u32,
    size: f32,
    style: i32,
) -> Option<(GlyphInfo, Vec<u8>)> {
    let ch = char::from_u32(codepoint)?;
    let face = get_face(handle)?;
    let gid = face.font.glyph_id(ch);
    if gid.0 == 0 && ch != '\0' {
        return None;
    }
    let synth_bold = (style & 1) != 0 && !face.is_bold;
    let synth_italic = (style & 2) != 0 && !face.is_italic;

    let scale = px_scale_for_em(&face.font, size);
    let scaled = face.font.as_scaled(scale);
    let mut advance = scaled.h_advance(gid);
    let glyph = gid.with_scale_and_position(scale, point(0.0, 0.0));
    let Some(outlined) = face.font.outline_glyph(glyph) else {
        return Some((
            GlyphInfo {
                advance,
                left: 0,
                top: 0.0,
                width: 0,
                height: 0,
            },
            Vec::new(),
        ));
    };
    let bb = outlined.px_bounds();
    let mut width = bb.width().ceil().max(0.0) as usize;
    let mut height = bb.height().ceil().max(0.0) as usize;
    let mut left = bb.min.x.floor() as i32;
    let top = -bb.min.y;
    let mut coverage = vec![0u8; width.saturating_mul(height)];
    if width > 0 && height > 0 {
        outlined.draw(|x, y, c| {
            let xi = x as usize;
            let yi = y as usize;
            if xi < width && yi < height {
                coverage[yi * width + xi] = (c.clamp(0.0, 1.0) * 255.0).round() as u8;
            }
        });
    }
    if synth_italic {
        let (slanted, nw, nh, nleft) = apply_synthetic_italic(&coverage, width, height, left, top);
        coverage = slanted;
        width = nw;
        height = nh;
        left = nleft;
    }
    if synth_bold {
        let (bolded, nw, nh, adv_delta) = apply_synthetic_bold(&coverage, width, height, size);
        coverage = bolded;
        width = nw;
        height = nh;
        advance += adv_delta;
    }
    Some((
        GlyphInfo {
            advance,
            left,
            top,
            width: width as i32,
            height: height as i32,
        },
        coverage,
    ))
}

/// Decodes a CBDT/sbix embedded PNG color glyph if present for `gid`, scaling to `pixel_size` and
/// returning premultiplied RGBA8 pixels (`width * height * 4`).
fn try_render_raster_color_glyph(
    loaded: &LoadedFont,
    ttf: &ttf_parser::Face<'_>,
    gid: u16,
    pixel_size: i32,
) -> Option<(TextCoreGlyphInfo, Vec<u8>)> {
    let ppem = u16::try_from(pixel_size.clamp(1, u16::MAX as i32)).ok()?;
    let raster = ttf.glyph_raster_image(ttf_parser::GlyphId(gid), ppem)?;
    if raster.format != ttf_parser::RasterImageFormat::PNG {
        return None;
    }
    let mut decoder = png::Decoder::new(std::io::Cursor::new(raster.data));
    decoder.set_transformations(png::Transformations::EXPAND | png::Transformations::STRIP_16);
    let mut reader = decoder.read_info().ok()?;
    let mut raw = vec![0u8; reader.output_buffer_size()?];
    let info = reader.next_frame(&mut raw).ok()?;
    let src_w = info.width as usize;
    let src_h = info.height as usize;
    if src_w == 0 || src_h == 0 {
        return None;
    }
    let bytes = &raw[..info.buffer_size()];
    let mut src_rgba = vec![0u8; src_w * src_h * 4];
    match info.color_type {
        png::ColorType::Rgba => src_rgba.copy_from_slice(&bytes[..src_w * src_h * 4]),
        png::ColorType::Rgb => {
            for i in 0..(src_w * src_h) {
                src_rgba[i * 4] = bytes[i * 3];
                src_rgba[i * 4 + 1] = bytes[i * 3 + 1];
                src_rgba[i * 4 + 2] = bytes[i * 3 + 2];
                src_rgba[i * 4 + 3] = 255;
            }
        }
        png::ColorType::GrayscaleAlpha => {
            for i in 0..(src_w * src_h) {
                let g = bytes[i * 2];
                src_rgba[i * 4] = g;
                src_rgba[i * 4 + 1] = g;
                src_rgba[i * 4 + 2] = g;
                src_rgba[i * 4 + 3] = bytes[i * 2 + 1];
            }
        }
        png::ColorType::Grayscale => {
            for i in 0..(src_w * src_h) {
                let g = bytes[i];
                src_rgba[i * 4] = g;
                src_rgba[i * 4 + 1] = g;
                src_rgba[i * 4 + 2] = g;
                src_rgba[i * 4 + 3] = 255;
            }
        }
        _ => return None,
    }
    const MAX_COLOR_GLYPH_DIM: usize = 4096;
    let strike_ppem = f32::from(raster.pixels_per_em.max(1));
    let scale = (pixel_size.max(1) as f32) / strike_ppem;
    let dst_w = ((src_w as f32 * scale).round() as usize).clamp(1, MAX_COLOR_GLYPH_DIM);
    let dst_h = ((src_h as f32 * scale).round() as usize).clamp(1, MAX_COLOR_GLYPH_DIM);
    let out_len = dst_w.checked_mul(dst_h)?.checked_mul(4)?;
    let mut out = vec![0u8; out_len];
    for y in 0..dst_h {
        let sy = ((y as f32 / scale) as usize).min(src_h - 1);
        for x in 0..dst_w {
            let sx = ((x as f32 / scale) as usize).min(src_w - 1);
            let s = &src_rgba[(sy * src_w + sx) * 4..][..4];
            let a = u16::from(s[3]);
            // Premultiply RGB by alpha (matching TextCore RGBA32 color glyph atlas contract).
            let off = (y * dst_w + x) * 4;
            out[off] = ((u16::from(s[0]) * a + 127) / 255) as u8;
            out[off + 1] = ((u16::from(s[1]) * a + 127) / 255) as u8;
            out[off + 2] = ((u16::from(s[2]) * a + 127) / 255) as u8;
            out[off + 3] = s[3];
        }
    }
    let adv_scale = px_scale_for_em(&loaded.font, pixel_size.max(1) as f32);
    let advance = loaded.font.as_scaled(adv_scale).h_advance(GlyphId(gid));
    let bearing_x = f32::from(raster.x) * scale;
    let bearing_y = (f32::from(raster.y) + src_h as f32) * scale;
    Some((
        TextCoreGlyphInfo {
            width: dst_w as f32,
            height: dst_h as f32,
            bearing_x,
            bearing_y,
            advance: if advance > 0.0 { advance } else { dst_w as f32 },
            rect_width: dst_w as i32,
            rect_height: dst_h as i32,
            padding: 0,
        },
        out,
    ))
}

struct ColrLayerCollector {
    layers: Vec<(u16, [u8; 4])>,
    pending_glyph: Option<u16>,
}

impl ttf_parser::colr::Painter<'_> for ColrLayerCollector {
    fn outline_glyph(&mut self, glyph_id: ttf_parser::GlyphId) {
        self.pending_glyph = Some(glyph_id.0);
    }
    fn paint(&mut self, paint: ttf_parser::colr::Paint<'_>) {
        if let Some(gid) = self.pending_glyph.take() {
            let rgba = match paint {
                ttf_parser::colr::Paint::Solid(c) => [c.red, c.green, c.blue, c.alpha],
                ttf_parser::colr::Paint::LinearGradient(g) => g
                    .stops(0, &[])
                    .next()
                    .map(|s| [s.color.red, s.color.green, s.color.blue, s.color.alpha])
                    .unwrap_or([255, 255, 255, 255]),
                ttf_parser::colr::Paint::RadialGradient(g) => g
                    .stops(0, &[])
                    .next()
                    .map(|s| [s.color.red, s.color.green, s.color.blue, s.color.alpha])
                    .unwrap_or([255, 255, 255, 255]),
                ttf_parser::colr::Paint::SweepGradient(g) => g
                    .stops(0, &[])
                    .next()
                    .map(|s| [s.color.red, s.color.green, s.color.blue, s.color.alpha])
                    .unwrap_or([255, 255, 255, 255]),
            };
            self.layers.push((gid, rgba));
        }
    }
    fn push_layer(&mut self, _mode: ttf_parser::colr::CompositeMode) {}
    fn pop_layer(&mut self) {}
    fn push_transform(&mut self, _transform: ttf_parser::Transform) {}
    fn pop_transform(&mut self) {}
    fn push_clip(&mut self) {}
    fn push_clip_box(&mut self, _clipbox: ttf_parser::colr::ClipBox) {}
    fn pop_clip(&mut self) {}
}

/// Renders a COLR v0 (and solid/first-stop COLR v1) layered color glyph by rasterizing each
/// layer with `ab_glyph` and alpha-compositing into a premultiplied RGBA8 bitmap (`width * height * 4`).
/// Note: COLR v1 per-layer affine transforms and clip boxes are not yet raster-warped.
fn try_render_colr_glyph(
    loaded: &LoadedFont,
    ttf: &ttf_parser::Face<'_>,
    gid: u16,
    pixel_size: i32,
) -> Option<(TextCoreGlyphInfo, Vec<u8>)> {
    let mut collector = ColrLayerCollector {
        layers: Vec::new(),
        pending_glyph: None,
    };
    ttf.paint_color_glyph(
        ttf_parser::GlyphId(gid),
        0,
        ttf_parser::RgbaColor::new(255, 255, 255, 255),
        &mut collector,
    )?;
    if collector.layers.is_empty() {
        return None;
    }
    let scale = px_scale_for_em(&loaded.font, pixel_size.max(1) as f32);
    let advance = loaded.font.as_scaled(scale).h_advance(GlyphId(gid));

    let mut min_x = f32::INFINITY;
    let mut min_y = f32::INFINITY;
    let mut max_x = f32::NEG_INFINITY;
    let mut max_y = f32::NEG_INFINITY;
    let mut outlined_layers = Vec::with_capacity(collector.layers.len());
    for (layer_gid, color) in collector.layers {
        let g = GlyphId(layer_gid).with_scale_and_position(scale, point(0.0, 0.0));
        if let Some(outlined) = loaded.font.outline_glyph(g) {
            let bb = outlined.px_bounds();
            min_x = min_x.min(bb.min.x);
            min_y = min_y.min(bb.min.y);
            max_x = max_x.max(bb.max.x);
            max_y = max_y.max(bb.max.y);
            outlined_layers.push((outlined, color));
        }
    }
    if outlined_layers.is_empty() || !min_x.is_finite() {
        return None;
    }
    const MAX_COLOR_GLYPH_DIM: usize = 4096;
    let origin_x = min_x.floor();
    let origin_y = min_y.floor();
    let gw = (max_x.ceil() - origin_x).max(1.0) as usize;
    let gh = (max_y.ceil() - origin_y).max(1.0) as usize;
    if gw > MAX_COLOR_GLYPH_DIM || gh > MAX_COLOR_GLYPH_DIM {
        return None;
    }
    let buf_len = gw.checked_mul(gh)?.checked_mul(4)?;
    let mut rgba = vec![0.0f32; buf_len];
    for (outlined, color) in outlined_layers {
        let bb = outlined.px_bounds();
        let ox = (bb.min.x - origin_x).round() as isize;
        let oy = (bb.min.y - origin_y).round() as isize;
        let cr = f32::from(color[0]) / 255.0;
        let cg = f32::from(color[1]) / 255.0;
        let cb = f32::from(color[2]) / 255.0;
        let ca = f32::from(color[3]) / 255.0;
        outlined.draw(|x, y, cov| {
            let dx = ox + x as isize;
            let dy = oy + y as isize;
            if dx < 0 || dy < 0 || (dx as usize) >= gw || (dy as usize) >= gh {
                return;
            }
            let sa = (cov.clamp(0.0, 1.0) * ca).clamp(0.0, 1.0);
            if sa <= 0.0 {
                return;
            }
            let off = (dy as usize * gw + dx as usize) * 4;
            let inv = 1.0 - sa;
            rgba[off] = cr * sa + rgba[off] * inv;
            rgba[off + 1] = cg * sa + rgba[off + 1] * inv;
            rgba[off + 2] = cb * sa + rgba[off + 2] * inv;
            rgba[off + 3] = sa + rgba[off + 3] * inv;
        });
    }
    let mut out = Vec::with_capacity(gw * gh * 4);
    for ch in rgba {
        out.push((ch.clamp(0.0, 1.0) * 255.0).round() as u8);
    }
    Some((
        TextCoreGlyphInfo {
            width: gw as f32,
            height: gh as f32,
            bearing_x: origin_x,
            bearing_y: -origin_y,
            advance,
            rect_width: gw as i32,
            rect_height: gh as i32,
            padding: 0,
        },
        out,
    ))
}

/// Rasterizes a TextCore glyph by glyph index at `pixel_size` for dynamic `TextMeshPro` / TextCore.
/// Supports `GlyphLoadFlags` (including `LOAD_NO_SCALE`), SDF, monochrome bitmap, and 4-byte-per-pixel
/// premultiplied RGBA color modes (`COLOR` / `COLOR_HINTED`) for COLR/CBDT/sbix color emoji.
pub fn render_textcore_glyph(
    handle: u64,
    glyph_id: u32,
    pixel_size: i32,
    load_flags: i32,
    render_mode: i32,
    padding: i32,
) -> Option<(TextCoreGlyphInfo, Vec<u8>)> {
    let face = get_face(handle)?;
    let gid_u16 = u16::try_from(glyph_id).ok()?;
    let gid = GlyphId(gid_u16);
    let is_color_mode = (render_mode & GLYPH_RENDER_MODE_COLOR_BIT) != 0;

    if render_mode == 0 && (load_flags & GLYPH_LOAD_NO_SCALE) != 0 {
        let ttf = face.ttf_face()?;
        let t_gid = ttf_parser::GlyphId(gid_u16);
        let advance = f32::from(ttf.glyph_hor_advance(t_gid).unwrap_or(0));
        if let Some(bb) = ttf.glyph_bounding_box(t_gid) {
            return Some((
                TextCoreGlyphInfo {
                    width: f32::from(bb.x_max - bb.x_min).max(0.0),
                    height: f32::from(bb.y_max - bb.y_min).max(0.0),
                    bearing_x: f32::from(bb.x_min),
                    bearing_y: f32::from(bb.y_max),
                    advance,
                    rect_width: 0,
                    rect_height: 0,
                    padding: 0,
                },
                Vec::new(),
            ));
        }
        return Some((
            TextCoreGlyphInfo {
                advance,
                ..TextCoreGlyphInfo::default()
            },
            Vec::new(),
        ));
    }

    if is_color_mode && let Some(ttf) = face.ttf_face() {
        if let Some(colr) = try_render_colr_glyph(&face, &ttf, gid_u16, pixel_size) {
            return Some(colr);
        }
        if let Some(raster) = try_render_raster_color_glyph(&face, &ttf, gid_u16, pixel_size) {
            return Some(raster);
        }
    }

    let scale = px_scale_for_em(&face.font, pixel_size.max(1) as f32);
    let scaled = face.font.as_scaled(scale);
    let advance = scaled.h_advance(gid);
    let glyph = gid.with_scale_and_position(scale, point(0.0, 0.0));
    let Some(outlined) = face.font.outline_glyph(glyph) else {
        // Check raster bitmap glyph metrics when outline is absent (e.g., CBDT/sbix emoji).
        if let Some(ttf) = face.ttf_face()
            && let Some((info, pixels)) =
                try_render_raster_color_glyph(&face, &ttf, gid_u16, pixel_size)
        {
            if render_mode == 0 {
                return Some((info, Vec::new()));
            }
            if is_color_mode {
                return Some((info, pixels));
            }
            let alpha: Vec<u8> = pixels.chunks_exact(4).map(|p| p[3]).collect();
            return Some((info, alpha));
        }
        return Some((
            TextCoreGlyphInfo {
                width: 0.0,
                height: 0.0,
                bearing_x: 0.0,
                bearing_y: 0.0,
                advance,
                rect_width: 0,
                rect_height: 0,
                padding: 0,
            },
            Vec::new(),
        ));
    };
    let bb = outlined.px_bounds();
    let gw = bb.width().ceil().max(0.0) as usize;
    let gh = bb.height().ceil().max(0.0) as usize;
    let info_base = TextCoreGlyphInfo {
        width: gw as f32,
        height: gh as f32,
        bearing_x: bb.min.x.floor(),
        bearing_y: -bb.min.y,
        advance,
        rect_width: gw as i32,
        rect_height: gh as i32,
        padding: 0,
    };
    if render_mode == 0 || gw == 0 || gh == 0 {
        return Some((info_base, Vec::new()));
    }
    let mut bitmap = vec![0u8; gw * gh];
    outlined.draw(|x, y, c| {
        let xi = x as usize;
        let yi = y as usize;
        if xi < gw && yi < gh {
            bitmap[yi * gw + xi] = (c.clamp(0.0, 1.0) * 255.0).round() as u8;
        }
    });
    if is_color_mode {
        // Monochrome glyph requested in COLOR mode: premultiplied white RGBA8 (`gw * gh * 4`).
        let mut rgba = Vec::with_capacity(gw * gh * 4);
        for a in bitmap {
            rgba.extend_from_slice(&[a, a, a, a]);
        }
        return Some((info_base, rgba));
    }
    // Unity GlyphRenderMode sets bit 0x10 (16) on bitmap/color modes; SDF modes (SDF, SDF8/16/32,
    // SDFAA, SDFAA_HINTED) leave bit 0x10 clear.
    let is_sdf = (render_mode & 0x10) == 0;
    if !is_sdf || padding <= 0 {
        return Some((info_base, bitmap));
    }
    let pad = padding.clamp(1, 32) as usize;
    let out_w = gw + pad * 2;
    let out_h = gh + pad * 2;
    let spread = pad as f32;
    let mut sdf = vec![0u8; out_w * out_h];
    for oy in 0..out_h {
        for ox in 0..out_w {
            let sx = ox as isize - pad as isize;
            let sy = oy as isize - pad as isize;
            let inside = sx >= 0
                && sy >= 0
                && (sx as usize) < gw
                && (sy as usize) < gh
                && bitmap[sy as usize * gw + sx as usize] >= 128;
            let mut min_d2 = spread * spread;
            if inside {
                let edge_dist = (sx + 1)
                    .min(gw as isize - sx)
                    .min(sy + 1)
                    .min(gh as isize - sy) as f32;
                min_d2 = min_d2.min(edge_dist * edge_dist);
            }
            let y0 = (sy - pad as isize).max(0) as usize;
            let y1 = ((sy + pad as isize + 1).min(gh as isize)).max(0) as usize;
            let x0 = (sx - pad as isize).max(0) as usize;
            let x1 = ((sx + pad as isize + 1).min(gw as isize)).max(0) as usize;
            for ny in y0..y1 {
                for nx in x0..x1 {
                    let n_inside = bitmap[ny * gw + nx] >= 128;
                    if n_inside != inside {
                        let dx = (nx as isize - sx) as f32;
                        let dy = (ny as isize - sy) as f32;
                        let d2 = dx * dx + dy * dy;
                        if d2 < min_d2 {
                            min_d2 = d2;
                        }
                    }
                }
            }
            let dist = min_d2.sqrt();
            let signed = if inside { dist } else { -dist };
            let norm = (0.5 + 0.5 * (signed / spread)).clamp(0.0, 1.0);
            sdf[oy * out_w + ox] = (norm * 255.0).round() as u8;
        }
    }
    Some((
        TextCoreGlyphInfo {
            padding: pad as i32,
            ..info_base
        },
        sdf,
    ))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn hash_font_data_key_distinguishes_payloads_and_face_index() {
        let a = hash_font_data_key(b"OTTO\x00\x01fontA", 0);
        let a_again = hash_font_data_key(b"OTTO\x00\x01fontA", 0);
        let a_face1 = hash_font_data_key(b"OTTO\x00\x01fontA", 1);
        let b = hash_font_data_key(b"OTTO\x00\x01fontB", 0);
        assert_eq!(a, a_again);
        assert_ne!(a, a_face1);
        assert_ne!(a, b);
    }

    #[test]
    fn opentype_kerning_pairs_ligatures_marks_and_styles_work_on_mobile() {
        let pair_font = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/fontpairs/Assets/Fonts/PairOnly.ttf");
        if pair_font.is_file() {
            let req = json!({ "file": pair_font.to_string_lossy() }).to_string();
            let opened = open(&req, |_| None, |_| None).expect("open PairOnly.ttf");
            let handle = opened["handle"].as_u64().unwrap();

            // GPOS pair adjustments must return non-empty real records (NOT "[]").
            let pairs_json = handle_font_call(
                "font-pair-adjustments",
                &json!({ "handle": handle }).to_string(),
                |_| None,
                |_| None,
            )
            .unwrap()
            .unwrap();
            let pairs: Value = serde_json::from_str(&pairs_json).unwrap();
            assert_eq!(pairs.as_array().unwrap().len(), 12);

            // Kerning RPC must also return non-empty pairs.
            let kern_json = handle_font_call(
                "font-kerning",
                &json!({ "handle": handle }).to_string(),
                |_| None,
                |_| None,
            )
            .unwrap()
            .unwrap();
            let kerns: Value = serde_json::from_str(&kern_json).unwrap();
            assert!(!kerns.as_array().unwrap().is_empty());

            // describe() must expose real underline/strikeout/faceCount/color fields.
            let desc = describe(handle).unwrap();
            assert!(desc["faceCount"].as_u64().unwrap() >= 1);
            assert!(desc.get("strikeout").is_some());
        }

        // Real GSUB ligature font from tests/projects/fontfeatures.
        let lig_font = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/fontfeatures/Assets/Fonts/Controlled.ttf");
        assert!(lig_font.is_file(), "missing Controlled.ttf fixture");
        {
            let req = json!({ "file": lig_font.to_string_lossy() }).to_string();
            let opened = open(&req, |_| None, |_| None).expect("open Controlled.ttf");
            let handle = opened["handle"].as_u64().unwrap();
            let ligs_json = handle_font_call(
                "font-ligatures",
                &json!({ "handle": handle }).to_string(),
                |_| None,
                |_| None,
            )
            .unwrap()
            .unwrap();
            let ligs: Value = serde_json::from_str(&ligs_json).unwrap();
            assert!(!ligs.as_array().unwrap().is_empty());
        }

        // Real GPOS single adjustments font from tests/projects/fontsingles.
        let singles_font = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/fontsingles/Assets/Fonts/Singles.ttf");
        assert!(singles_font.is_file(), "missing Singles.ttf fixture");
        {
            let req = json!({ "file": singles_font.to_string_lossy() }).to_string();
            let opened = open(&req, |_| None, |_| None).expect("open Singles.ttf");
            let handle = opened["handle"].as_u64().unwrap();
            let ids: Vec<u32> = ['A', 'f', 'i', 'l', 't']
                .into_iter()
                .map(|c| glyph_index(handle, c as u32))
                .collect();
            let singles_json = handle_font_call(
                "font-single-adjustments",
                &json!({ "handle": handle, "glyphs": ids, "lookup": 0 }).to_string(),
                |_| None,
                |_| None,
            )
            .unwrap()
            .unwrap();
            let singles: Value = serde_json::from_str(&singles_json).unwrap();
            assert_eq!(singles.as_array().unwrap().len(), 2);
            assert_eq!(singles[0]["values"], json!([11, -12, 13, -14]));
        }

        // Real GPOS mark-to-base/mark-to-mark font from tests/projects/fontmarks.
        let marks_font = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/fontmarks/Assets/Fonts/Marks.ttf");
        assert!(marks_font.is_file(), "missing Marks.ttf fixture");
        {
            let req = json!({ "file": marks_font.to_string_lossy() }).to_string();
            let opened = open(&req, |_| None, |_| None).expect("open Marks.ttf");
            let handle = opened["handle"].as_u64().unwrap();
            let marks_json = handle_font_call(
                "font-marks",
                &json!({ "handle": handle, "markToMark": false, "preserveMissing": true })
                    .to_string(),
                |_| None,
                |_| None,
            )
            .unwrap()
            .unwrap();
            let marks: Value = serde_json::from_str(&marks_json).unwrap();
            assert_eq!(marks.as_array().unwrap().len(), 8);
            assert_eq!(marks[0]["baseAnchor"], json!([300, 700]));
            assert_eq!(marks[0]["markAnchor"], json!([20, 120]));
            assert_eq!(marks[5]["missingAnchor"], true);
        }

        // System font test for synthetic Bold, Italic, BoldAndItalic, COLOR mode, and LOAD_NO_SCALE.
        let Some(font_path) = find_system_font(&[]) else {
            return;
        };
        let req = json!({ "file": font_path.to_string_lossy() }).to_string();
        let opened = open(&req, |_| None, |_| None).expect("open system font");
        let handle = opened["handle"].as_u64().expect("font handle");
        assert!(handle > 0);
        assert!(has_char(handle, 'A' as u32));
        let gid = glyph_index(handle, 'A' as u32);
        assert!(gid > 0);

        let (reg_info, reg_cov) =
            render_legacy_glyph(handle, 'A' as u32, 32.0, 0).expect("render regular 'A'");
        let (bold_info, bold_cov) =
            render_legacy_glyph(handle, 'A' as u32, 32.0, 1).expect("render bold 'A'");
        let (ital_info, ital_cov) =
            render_legacy_glyph(handle, 'A' as u32, 32.0, 2).expect("render italic 'A'");
        let (bi_info, bi_cov) =
            render_legacy_glyph(handle, 'A' as u32, 32.0, 3).expect("render bold-italic 'A'");

        assert!(bold_info.width > reg_info.width && bold_info.advance > reg_info.advance);
        assert_ne!(bold_cov, reg_cov);
        assert_ne!(ital_cov, reg_cov);
        assert!(ital_info.width >= reg_info.width);
        assert!(bi_info.width > ital_info.width && bi_cov != bold_cov);

        // TextCore SDF contract.
        let (tc_info, sdf) =
            render_textcore_glyph(handle, gid, 64, 0, 4165 /* SDFAA */, 9).expect("render SDF 'A'");
        assert!(tc_info.rect_width > 0 && tc_info.rect_height > 0);
        assert_eq!(tc_info.padding, 9);
        let expected_w = (tc_info.rect_width + tc_info.padding * 2) as usize;
        let expected_h = (tc_info.rect_height + tc_info.padding * 2) as usize;
        assert_eq!(sdf.len(), expected_w * expected_h);
        assert!(sdf.iter().any(|&v| v > 128));
        assert!(sdf.iter().any(|&v| v < 64));

        // TextCore COLOR mode (69652) must emit 4-byte-per-pixel premultiplied RGBA8.
        let (color_info, color_px) =
            render_textcore_glyph(handle, gid, 32, 0, 69652 /* COLOR */, 0)
                .expect("render COLOR 'A'");
        assert_eq!(color_info.padding, 0);
        assert_eq!(
            color_px.len(),
            (color_info.rect_width * color_info.rect_height * 4) as usize
        );
        assert!(color_px.chunks_exact(4).any(|p| p[3] > 128));

        // LOAD_NO_SCALE (0x1) with render_mode == 0 returns unscaled font-unit metrics.
        let (unscaled_info, empty_px) =
            render_textcore_glyph(handle, gid, 16, GLYPH_LOAD_NO_SCALE, 0, 0)
                .expect("unscaled metrics");
        assert!(empty_px.is_empty());
        assert!(unscaled_info.advance > 100.0);
    }
}
