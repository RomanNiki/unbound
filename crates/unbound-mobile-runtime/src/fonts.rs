//! Pure-Rust TrueType/OpenType font loading and glyph rasterization (`ab_glyph`) shared by the
//! Android and iOS runtimes, backing `UnityEngine.Font`, uGUI `Text`, UI Toolkit, and dynamic
//! `TextCore`/`TextMeshPro`.

use ab_glyph::{Font, FontVec, GlyphId, PxScale, ScaleFont, point};
use serde::Deserialize;
use serde_json::{Value, json};
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, OnceLock};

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
    font: FontVec,
    family: String,
    style: String,
    units_per_em: i32,
    ascender: i32,
    descender: i32,
    line_gap: i32,
    y_max: i32,
    y_min: i32,
    glyph_count: usize,
}

#[derive(Default)]
struct FontRegistry {
    next_handle: u64,
    faces: HashMap<u64, Arc<LoadedFont>>,
    data_cache: HashMap<(u64, u64, usize, u32), u64>,
}

fn hash_font_data_key(bytes: &[u8], face_index: u32) -> (u64, u64, usize, u32) {
    // Two independent 64-bit FNV-1a passes (standard + reversed bytes) plus exact length and
    // face index avoid retaining a second copy of the raw font payload in RAM.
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
];

fn is_font_file_ext(path: &Path) -> bool {
    path.extension().and_then(|e| e.to_str()).is_some_and(|e| {
        e.eq_ignore_ascii_case("ttf")
            || e.eq_ignore_ascii_case("otf")
            || e.eq_ignore_ascii_case("ttc")
    })
}

fn find_system_font(preferred: &[String]) -> Option<PathBuf> {
    // Try preferred family name substring match first.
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
    // Fall back to standard Android / iOS / macOS sans-serif system fonts.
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
    ] {
        let p = Path::new(candidate);
        if p.is_file() {
            return Some(p.to_path_buf());
        }
    }
    // Last resort: first readable TTF/OTF/TTC in any standard system font directory.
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

fn parse_and_register(
    bytes: Vec<u8>,
    face_index: u32,
    family_hint: String,
) -> Option<(u64, Arc<LoadedFont>)> {
    let font = FontVec::try_from_vec_and_index(bytes, face_index).ok()?;
    let upem = font.units_per_em().unwrap_or(1000.0).round().max(1.0) as i32;
    let ascender = font.ascent_unscaled().round() as i32;
    let descender = font.descent_unscaled().round() as i32;
    let line_gap = font.line_gap_unscaled().round() as i32;
    let glyph_count = font.glyph_count();
    let loaded = Arc::new(LoadedFont {
        font,
        family: family_hint,
        style: "Regular".to_string(),
        units_per_em: upem,
        ascender,
        descender,
        line_gap,
        y_max: ascender,
        y_min: descender,
        glyph_count,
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
        "font-kerning"
        | "font-legacy-kerning"
        | "font-single-adjustments"
        | "font-marks"
        | "font-ligatures"
        | "font-pair-adjustments" => Some(Ok("[]".to_string())),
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
        "underline": [-(face.units_per_em / 10), (face.units_per_em / 20).max(1)],
        "glyphCount": face.glyph_count,
        "faceCount": 1,
        "color": false,
    }))
}

pub fn strike(handle: u64, _pixels: i32) -> Result<Value, String> {
    let _face = get_face(handle).ok_or_else(|| format!("unknown font handle {handle}"))?;
    // Scalable TrueType/OpenType faces have no fixed bitmap strike (matching desktop FreeType).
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
            let family = path
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("System")
                .to_string();
            let path_str = path.to_string_lossy().into_owned();
            if seen_names.insert(family.clone()) {
                names.push(family.clone());
            }
            paths.push(path_str.clone());
            faces.push(json!({
                "family": family,
                "style": "Regular",
                "path": path_str,
                "index": 0
            }));
        }
    }
    json!({ "names": names, "paths": paths, "faces": faces })
}

fn px_scale_for_em(font: &FontVec, em_size: f32) -> PxScale {
    let upem = font.units_per_em().unwrap_or(1000.0).max(1.0);
    let height = font.height_unscaled().max(1.0);
    PxScale::from(em_size.max(1.0) * (height / upem))
}

/// Rasterizes a legacy `UnityEngine.Font` glyph at `size` pixels-per-em, returning top-row-first
/// 8-bit coverage bytes and baseline-relative metrics (`top` positive upward above baseline).
pub fn render_legacy_glyph(
    handle: u64,
    codepoint: u32,
    size: f32,
    _style: i32,
) -> Option<(GlyphInfo, Vec<u8>)> {
    let ch = char::from_u32(codepoint)?;
    let face = get_face(handle)?;
    let gid = face.font.glyph_id(ch);
    if gid.0 == 0 && ch != '\0' {
        return None;
    }
    let scale = px_scale_for_em(&face.font, size);
    let scaled = face.font.as_scaled(scale);
    let advance = scaled.h_advance(gid);
    let glyph = gid.with_scale_and_position(scale, point(0.0, 0.0));
    let Some(outlined) = face.font.outline_glyph(glyph) else {
        // Whitespace / empty glyph (e.g. ' '): valid metrics, empty bitmap.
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
    let width = bb.width().ceil().max(0.0) as usize;
    let height = bb.height().ceil().max(0.0) as usize;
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
    Some((
        GlyphInfo {
            advance,
            left: bb.min.x.floor() as i32,
            top: -bb.min.y,
            width: width as i32,
            height: height as i32,
        },
        coverage,
    ))
}

/// Rasterizes a TextCore glyph by glyph index at `pixel_size` for dynamic `TextMeshPro` / TextCore.
pub fn render_textcore_glyph(
    handle: u64,
    glyph_id: u32,
    pixel_size: i32,
    _load_flags: i32,
    render_mode: i32,
    padding: i32,
) -> Option<(TextCoreGlyphInfo, Vec<u8>)> {
    let face = get_face(handle)?;
    let gid = GlyphId(u16::try_from(glyph_id).ok()?);
    let scale = px_scale_for_em(&face.font, pixel_size.max(1) as f32);
    let scaled = face.font.as_scaled(scale);
    let advance = scaled.h_advance(gid);
    let glyph = gid.with_scale_and_position(scale, point(0.0, 0.0));
    let Some(outlined) = face.font.outline_glyph(glyph) else {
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
                // Pixels outside [0, gw) x [0, gh) are exterior, so clamp interior distance
                // against the nearest bounding-box edge.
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
    // `rect_width`/`rect_height` stay the unpadded glyph dimensions; `FontEngine.Place` expands
    // the tile by `padding * 2` on each axis when blitting `sdf` into the atlas.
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
    fn open_system_font_and_rasterize_ascii_glyph() {
        let Some(font_path) = find_system_font(&[]) else {
            return;
        };
        let req = json!({ "file": font_path.to_string_lossy() }).to_string();
        let opened = open(&req, |_| None, |_| None).expect("open system font");
        let handle = opened["handle"].as_u64().expect("font handle");
        assert!(handle > 0);
        assert!(has_char(handle, 'A' as u32));
        assert!(glyph_index(handle, 'A' as u32) > 0);
        let (info, cov) = render_legacy_glyph(handle, 'A' as u32, 32.0, 0).expect("render 'A'");
        assert!(info.width > 0 && info.height > 0);
        assert!(info.top > 0.0);
        assert!(info.advance > 0.0);
        assert_eq!(cov.len(), (info.width * info.height) as usize);
        assert!(cov.iter().any(|&v| v > 128));

        // TextCore SDF contract: rect_width/rect_height are unpadded; pixel buffer is
        // (rect_width + 2*padding) * (rect_height + 2*padding).
        let gid = glyph_index(handle, 'A' as u32);
        let (tc_info, sdf) =
            render_textcore_glyph(handle, gid, 64, 0, 4165 /* SDFAA */, 9).expect("render SDF 'A'");
        assert!(tc_info.rect_width > 0 && tc_info.rect_height > 0);
        assert_eq!(tc_info.padding, 9);
        let expected_w = (tc_info.rect_width + tc_info.padding * 2) as usize;
        let expected_h = (tc_info.rect_height + tc_info.padding * 2) as usize;
        assert_eq!(sdf.len(), expected_w * expected_h);
        // SDF values > 128 are strictly inside the glyph; values < 64 are outside.
        assert!(sdf.iter().any(|&v| v > 128));
        assert!(sdf.iter().any(|&v| v < 64));

        // Bitmap render mode (bit 0x10 set) stays unpadded with padding == 0.
        let (bmp_info, bmp) =
            render_textcore_glyph(handle, gid, 64, 0, 4122 /* RASTER_HINTED */, 9)
                .expect("render bitmap 'A'");
        assert_eq!(bmp_info.padding, 0);
        assert_eq!(
            bmp.len(),
            (bmp_info.rect_width * bmp_info.rect_height) as usize
        );
    }
}
