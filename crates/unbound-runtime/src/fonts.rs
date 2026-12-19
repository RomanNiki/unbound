//! The faces behind the managed engine's `Font` objects, by handle: project font files, Unity's
//! built-in `LegacyRuntime.ttf` and OS fonts. The managed side lays text out and keeps the glyph
//! atlas; it asks here for face metrics (`font-open`) and rasterized glyphs (`font_glyph`,
//! TextCore's `font_render_glyph`).
use anyhow::{Context, Result, bail};
use rayon::prelude::*;
use serde::{Deserialize, Serialize};
use serde_json::{Value as Json, json};
use std::{
    collections::HashMap,
    path::{Path, PathBuf},
    sync::{Arc, Mutex, OnceLock, RwLock},
    time::SystemTime,
};
use unbound_assets::{
    AssetCache,
    font::{
        BuiltinFontImporter, FontFace, FontSettings, GlyphBitmap, LEGACY_RUNTIME_PATH_ID,
        TextCoreTile,
    },
};
use unbound_yaml::Guid;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct FileMetaStamp {
    len: u64,
    modified: Option<SystemTime>,
    #[cfg(unix)]
    ino: u64,
    #[cfg(unix)]
    dev: u64,
}

impl FileMetaStamp {
    fn of(path: &Path) -> Option<Self> {
        let meta = std::fs::metadata(path).ok()?;
        if !meta.is_file() {
            return None;
        }
        #[cfg(unix)]
        let (ino, dev) = {
            use std::os::unix::fs::MetadataExt;
            (meta.ino(), meta.dev())
        };
        Some(Self {
            len: meta.len(),
            modified: meta.modified().ok(),
            #[cfg(unix)]
            ino,
            #[cfg(unix)]
            dev,
        })
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum CacheStamp {
    Immutable,
    File(FileMetaStamp),
}

#[derive(Clone, Copy)]
struct OpenedEntry {
    handle: u64,
    stamp: CacheStamp,
}

static FACES: RwLock<Vec<Arc<FontFace>>> = RwLock::new(Vec::new());
/// Handles of loaded faces by `(source_key, face_index)`: each file/resource is read and parsed
/// once per unchanged metadata stamp.
static OPENED: OnceLock<Mutex<HashMap<(PathBuf, u32), OpenedEntry>>> = OnceLock::new();
/// Cached `.meta` font importer settings by meta file path and metadata stamp.
static META_SETTINGS: OnceLock<Mutex<HashMap<PathBuf, (Option<FileMetaStamp>, FontSettings)>>> =
    OnceLock::new();

fn opened_map() -> &'static Mutex<HashMap<(PathBuf, u32), OpenedEntry>> {
    OPENED.get_or_init(|| Mutex::new(HashMap::new()))
}

fn register(face: FontFace) -> u64 {
    let mut faces = FACES.write().unwrap();
    faces.push(Arc::new(face));
    faces.len() as u64
}

/// The face of a font source (a collection's `index`th), loaded once per unchanged `stamp`.
fn load_with_hinting(
    key: (PathBuf, u32),
    stamp: CacheStamp,
    colr_native_hinting: bool,
    data: impl FnOnce() -> Result<Vec<u8>>,
) -> Result<u64> {
    {
        let opened = opened_map().lock().unwrap();
        if let Some(entry) = opened.get(&key)
            && entry.stamp == stamp
        {
            return Ok(entry.handle);
        }
    }
    let face = FontFace::from_bytes_with_native_colr_hinting(data()?, key.1, colr_native_hinting)?;
    let mut opened = opened_map().lock().unwrap();
    if let Some(entry) = opened.get(&key)
        && entry.stamp == stamp
    {
        return Ok(entry.handle);
    }
    let handle = register(face);
    opened.insert(key, OpenedEntry { handle, stamp });
    Ok(handle)
}

fn load(key: (PathBuf, u32), data: impl FnOnce() -> Result<Vec<u8>>) -> Result<u64> {
    load_with_hinting(
        key,
        CacheStamp::Immutable,
        crate::state::state().font_colr_native_hinting,
        data,
    )
}

fn load_file_with_hinting(path: &Path, index: u32, colr_native_hinting: bool) -> Result<u64> {
    let key = (path.to_path_buf(), index);
    let Some(stamp) = FileMetaStamp::of(path) else {
        opened_map().lock().unwrap().remove(&key);
        let _ = std::fs::read(path).with_context(|| format!("reading {}", path.display()))?;
        bail!("reading {}: not a regular file", path.display());
    };
    load_with_hinting(key, CacheStamp::File(stamp), colr_native_hinting, || {
        std::fs::read(path).with_context(|| format!("reading {}", path.display()))
    })
}

fn load_file(path: &Path, index: u32) -> Result<u64> {
    load_file_with_hinting(path, index, crate::state::state().font_colr_native_hinting)
}

fn read_cached_font_settings(asset_file: &Path) -> FontSettings {
    let meta_path = PathBuf::from(format!("{}.meta", asset_file.display()));
    let stamp = FileMetaStamp::of(&meta_path);
    let cache = META_SETTINGS.get_or_init(|| Mutex::new(HashMap::new()));
    {
        let map = cache.lock().unwrap();
        if let Some((cached_stamp, settings)) = map.get(&meta_path)
            && *cached_stamp == stamp
        {
            return settings.clone();
        }
    }
    let meta = std::fs::read_to_string(&meta_path)
        .ok()
        .and_then(|text| unbound_yaml::parse_meta_value(&text).ok())
        .unwrap_or(unbound_yaml::Value::Null);
    let settings = FontSettings::read(&meta);
    cache
        .lock()
        .unwrap()
        .insert(meta_path, (stamp, settings.clone()));
    settings
}

fn face(handle: u64) -> Option<Arc<FontFace>> {
    let faces = FACES.read().unwrap();
    faces.get((handle as usize).checked_sub(1)?).cloned()
}

/// TextCore: glyph `glyph` of a face at `pixels` per em. With a render mode (a
/// `GlyphRenderMode`) it is rendered for an atlas, with `padding` around distance fields; with
/// render mode 0 only its metrics are loaded, with FreeType load `flags`.
pub fn textcore_glyph(
    handle: u64,
    glyph: u32,
    pixels: i32,
    flags: i32,
    render_mode: i32,
    padding: i32,
) -> Option<TextCoreTile> {
    let face = face(handle)?;
    if render_mode == 0 {
        let glyph = face.textcore_glyph(glyph, pixels, flags)?;
        return Some(TextCoreTile {
            glyph,
            padding: 0,
            pixels: Vec::new(),
        });
    }
    face.textcore_render(glyph, pixels, render_mode, padding)
}

/// TextCore: the strike a bitmap-only face uses for `pixels` per em, `{pointSize, ascender,
/// descender, lineHeight}` in pixels; null for a scalable face.
pub fn strike(handle: u64, pixels: i32) -> Result<Json> {
    let face = face(handle).context("no such face")?;
    Ok(match face.textcore_strike(pixels) {
        Some(s) => json!({
            "pointSize": s.ppem,
            "ascender": s.ascender,
            "descender": s.descender,
            "lineHeight": s.height,
        }),
        None => Json::Null,
    })
}

/// The glyph index of a code point in a face (0 when the face lacks it).
pub fn glyph_index(handle: u64, codepoint: u32) -> u32 {
    match (face(handle), char::from_u32(codepoint)) {
        (Some(face), Some(c)) => u32::from(face.glyph_index(c)),
        _ => 0,
    }
}

/// What TextCore's FaceInfo needs of a face, in font units.
pub fn describe(handle: u64) -> Result<Json> {
    let face = face(handle).context("no such face")?;
    let m = face.metrics();
    let d = face.details();
    Ok(json!({
        "unitsPerEm": m.units_per_em,
        "ascender": m.ascender,
        "descender": m.descender,
        "lineGap": m.line_gap,
        "family": m.family,
        "style": m.style,
        "underline": [d.underline.0, d.underline.1],
        "strikeout": [d.strikeout.0, d.strikeout.1],
        "superscript": [d.superscript.0, d.superscript.1],
        "subscript": [d.subscript.0, d.subscript.1],
        "glyphCount": face.glyph_count(),
        "faceCount": face.face_count(),
        "color": face.has_color(),
    }))
}

/// Kerning pairs from `firsts` to `seconds` (`None`: every glyph): `[[first, second, x advance in
/// font units], ...]`.
pub fn kerning(handle: u64, firsts: Option<&[u16]>, seconds: Option<&[u16]>) -> Result<Json> {
    let face = face(handle).context("no such face")?;
    let pairs = face.kerning(firsts, seconds);
    Ok(json!(
        pairs
            .iter()
            .map(|(a, b, v)| json!([a, b, v]))
            .collect::<Vec<_>>()
    ))
}

pub fn pair_adjustments(
    handle: u64,
    glyphs: Option<&[u32]>,
    lookup: Option<i32>,
    second: Option<u32>,
) -> Result<Json> {
    let face = face(handle).context("no such face")?;
    Ok(serde_json::to_value(
        face.pair_adjustments_to(glyphs, lookup, second),
    )?)
}

pub fn legacy_kerning(handle: u64, pixels: i32, unscaled: bool) -> Result<Json> {
    let face = face(handle).context("no such face")?;
    Ok(json!(if unscaled {
        face.legacy_kerning_units(pixels)
    } else {
        face.legacy_kerning(pixels)
    }))
}

/// A legacy dynamic-font glyph of a face at `size` pixels per em. `style` holds Unity's
/// `FontStyle` (1 bold, 2 italic) and, from bit 8, the requesting font's `FontRenderingMode`.
///
/// A styled request first looks for the installed face of the same family with that style (a
/// face that has the style itself is not synthesized again); without one, or when that face
/// lacks the character, the requested face is rendered with synthetic bold/italic.
pub fn glyph(handle: u64, codepoint: u32, size: f32, style: i32) -> Option<GlyphBitmap> {
    let c = char::from_u32(codepoint)?;
    let requested = face(handle)?;
    let font_style = style & 3;
    let (bold, italic, mode) = (style & 1 != 0, style & 2 != 0, (style >> 8) & 3);
    if font_style != 0
        && let Some(styled) = styled_face(handle, &requested, font_style)
        && let Some(glyph) =
            face(styled).and_then(|styled| styled.render_legacy(c, size, bold, italic, mode))
    {
        return Some(glyph);
    }
    requested.render_legacy(c, size, bold, italic, mode)
}

/// The face a styled request of `handle` renders from, when it is another face: an installed face
/// of the family with that style. Looked up once per face and style.
fn styled_face(handle: u64, requested: &FontFace, style: i32) -> Option<u64> {
    static STYLED: OnceLock<Mutex<HashMap<(u64, i32), Option<u64>>>> = OnceLock::new();
    let mut styled = STYLED.get_or_init(Default::default).lock().unwrap();
    *styled.entry((handle, style)).or_insert_with(|| {
        if requested.legacy_style() == style {
            return None;
        }
        let (path, index) = find_styled_os_font(&requested.metrics().family, style)?;
        load_file(&path, index)
            .map_err(|e| tracing::debug!("styled face {}: {e:#}", path.display()))
            .ok()
            .filter(|&found| found != handle)
    })
}

/// The installed face of `family` whose style name says `style` (1 bold, 2 italic): bold when a
/// word of it is "Bold", italic when one is "Italic" or "Oblique", as the faces' style flags
/// read for ordinary families. Among several (widths such as "Condensed Bold"), the shortest
/// style name.
fn find_styled_os_font(family: &str, style: i32) -> Option<(PathBuf, u32)> {
    pick_styled(os_fonts(), family, style).map(|font| (font.path.clone(), font.index))
}

fn pick_styled<'a>(fonts: &'a [OsFont], family: &str, style: i32) -> Option<&'a OsFont> {
    fonts
        .iter()
        .filter(|font| font.family.eq_ignore_ascii_case(family) && style_of(&font.style) == style)
        .min_by_key(|font| font.style.split_whitespace().count())
}

fn style_of(name: &str) -> i32 {
    let words = || name.split(|c: char| c.is_whitespace() || c == '-');
    let bold = words().any(|w| w.eq_ignore_ascii_case("bold"));
    let italic =
        words().any(|w| w.eq_ignore_ascii_case("italic") || w.eq_ignore_ascii_case("oblique"));
    i32::from(bold) | (i32::from(italic) << 1)
}

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct OpenRequest {
    /// A project font asset.
    pub guid: Option<String>,
    /// A font file.
    pub file: Option<String>,
    /// A built-in font: `LegacyRuntime`.
    pub builtin: Option<String>,
    /// OS font family names, in order of preference.
    #[serde(default)]
    pub names: Vec<String>,
    /// A font file's bytes, base64 (FontEngine.LoadFontFace(byte[])).
    pub data: Option<String>,
    /// A font of the Editor's resources (`unity editor resources`), by path id.
    pub editor_resource: Option<i64>,
    /// The face of a collection.
    #[serde(default)]
    pub face_index: u32,
}

/// Loads a face and describes it: `{handle, unitsPerEm, ascender, ..., settings}`.
pub fn open(request: &OpenRequest, unity_data: &Path) -> Result<Json> {
    let s = crate::state::state();
    let mut settings = None;
    // An OS font request that found none of its names gets the built-in font instead.
    let mut found = true;
    let (handle, source) = if let Some(guid) = &request.guid {
        let guid = Guid::parse(guid).context("bad guid")?;
        let db = s.db();
        let asset = db.by_guid(guid).context("no such asset")?;
        settings = Some(read_cached_font_settings(&asset.file));
        (
            load_file(&asset.file, request.face_index)?,
            asset.file.clone(),
        )
    } else if let Some(file) = &request.file {
        (
            load_file(Path::new(file), request.face_index)?,
            PathBuf::from(file),
        )
    } else if let Some(data) = &request.data {
        let bytes = decode_base64(data).context("font data is not base64")?;
        let key = PathBuf::from(format!("memory:{}", blake3::hash(&bytes).to_hex()));
        (load((key.clone(), request.face_index), || Ok(bytes))?, key)
    } else if let Some(path_id) = request.editor_resource {
        let key = PathBuf::from(format!("editor-resource:{path_id}"));
        let cached = opened_map()
            .lock()
            .unwrap()
            .get(&(key.clone(), request.face_index))
            .filter(|entry| entry.stamp == CacheStamp::Immutable)
            .map(|entry| entry.handle);
        if let Some(handle) = cached {
            (handle, key)
        } else {
            let bytes = crate::editor_resources::font_data(unity_data, path_id)?;
            if bytes.is_empty() {
                // OS-referenced Editor fonts (e.g. System Warning, System Normal Bold) carry empty
                // m_FontData and list OS fallback families in m_FontNames.
                let names = if !request.names.is_empty() {
                    request.names.clone()
                } else {
                    crate::editor_resources::font_names(unity_data, path_id).unwrap_or_default()
                };
                if let Some((path, index)) = find_os_font(&names) {
                    (load_file(&path, index)?, path)
                } else {
                    found = false;
                    builtin_face(unity_data)?
                }
            } else {
                (load((key.clone(), request.face_index), || Ok(bytes))?, key)
            }
        }
    } else if let Some(name) = &request.builtin {
        if name != "LegacyRuntime" {
            bail!("unknown built-in font {name}");
        }
        builtin_face(unity_data)?
    } else if let Some((path, index)) = find_os_font(&request.names) {
        (load_file(&path, index)?, path)
    } else {
        found = false;
        builtin_face(unity_data)?
    };
    let m = face(handle).context("no such face")?.metrics().clone();
    tracing::debug!(
        "font {handle}: {} {} from {}",
        m.family,
        m.style,
        source.display()
    );
    let mut info = json!({
        "handle": handle,
        "unitsPerEm": m.units_per_em,
        "ascender": m.ascender,
        "descender": m.descender,
        "lineGap": m.line_gap,
        "yMax": m.y_max,
        "yMin": m.y_min,
        "family": m.family,
        "style": m.style,
        "path": source,
        "found": found,
    });
    if let Some(settings) = settings {
        info["settings"] = json!({
            "fontSize": settings.font_size,
            "textureCase": settings.texture_case,
            "characterSpacing": settings.character_spacing,
            "characterPadding": settings.character_padding,
            "fontNames": settings.font_names,
            "fallbackFonts": settings.fallback_fonts.iter().map(|g| g.to_string()).collect::<Vec<_>>(),
            "renderingMode": settings.rendering_mode,
            "ascentCalculationMode": settings.ascent_calculation_mode,
            "shouldRoundAdvanceValue": settings.should_round_advance_value,
        });
    }
    Ok(info)
}

pub fn has_char(handle: u64, codepoint: u32) -> bool {
    match (face(handle), char::from_u32(codepoint)) {
        (Some(face), Some(c)) => face.has_char(c),
        _ => false,
    }
}

/// Extracts `LegacyRuntime.ttf` bytes from an installed Unity player's resources (used by
/// standalone builders to bake the built-in font into `<Data>/Resources/LegacyRuntime.ttf` so
/// standalone players never depend on a host Unity installation).
pub fn extract_builtin_legacy_runtime_ttf(unity_data: &Path) -> Option<Vec<u8>> {
    let bundled = unity_data.join("Resources").join("LegacyRuntime.ttf");
    if bundled.is_file()
        && let Ok(bytes) = std::fs::read(&bundled)
        && !bytes.is_empty()
    {
        return Some(bytes);
    }
    let cache = AssetCache::new(unbound_project::cache_root().join("builtin"));
    let importer = BuiltinFontImporter {
        path_id: LEGACY_RUNTIME_PATH_ID,
    };
    for file in default_resource_files(unity_data) {
        let meta = file.with_file_name("unity default resources.meta");
        if let Ok(font) = cache.get_or_import(&importer, &file, &meta) {
            let _ = cache.save();
            return Some(font.data.clone());
        }
    }
    None
}

/// `LegacyRuntime.ttf`: checks a bundled `<unity_data>/Resources/LegacyRuntime.ttf` first
/// (standalone players), then extracts from an installed Unity player's resources, falling back
/// to a metrically compatible OS font.
fn builtin_face(unity_data: &Path) -> Result<(u64, PathBuf)> {
    static BUILTIN: OnceLock<Result<(Vec<u8>, PathBuf), String>> = OnceLock::new();
    let found = BUILTIN.get_or_init(|| {
        let bundled = unity_data.join("Resources").join("LegacyRuntime.ttf");
        if bundled.is_file() {
            match std::fs::read(&bundled) {
                Ok(bytes) if !bytes.is_empty() => return Ok((bytes, bundled)),
                Ok(_) => {}
                Err(e) => return Err(format!("{}: {e}", bundled.display())),
            }
        }
        let cache = AssetCache::new(unbound_project::cache_root().join("builtin"));
        let importer = BuiltinFontImporter {
            path_id: LEGACY_RUNTIME_PATH_ID,
        };
        let mut errors = Vec::new();
        for file in default_resource_files(unity_data) {
            let meta = file.with_file_name("unity default resources.meta");
            match cache.get_or_import(&importer, &file, &meta) {
                Ok(font) => {
                    if let Err(e) = cache.save() {
                        tracing::debug!("saving the built-in cache index: {e:#}");
                    }
                    return Ok((font.data.clone(), file));
                }
                Err(e) => errors.push(format!("{}: {e:#}", file.display())),
            }
        }
        Err(errors.join("; "))
    });
    match found {
        Ok((data, file)) => {
            let key = (PathBuf::from("builtin:LegacyRuntime"), 0);
            Ok((load(key, || Ok(data.clone()))?, file.clone()))
        }
        Err(errors) => {
            // No player module installed: an OS font with the same metrics, if there is one.
            let names = ["Liberation Sans", "Arial", "Arimo", "DejaVu Sans"].map(String::from);
            if let Some((found, index)) = find_os_font(&names) {
                static WARNED: OnceLock<()> = OnceLock::new();
                WARNED.get_or_init(|| {
                    tracing::warn!(
                        "LegacyRuntime.ttf is in no installed player's resources ({errors}); using {}",
                        found.display()
                    )
                });
                return Ok((load_file(&found, index)?, found));
            }
            bail!(
                "LegacyRuntime.ttf is not available: no installed Unity player module holds it ({errors})"
            )
        }
    }
}

/// The `unity default resources` files of an install: players first (they hold font data).
fn default_resource_files(unity_data: &Path) -> Vec<PathBuf> {
    let mut files: Vec<PathBuf> = unbound_project::install::playback_engines(unity_data)
        .into_iter()
        .flat_map(|dir| walkdir::WalkDir::new(dir).max_depth(8))
        .filter_map(|e| e.ok())
        .filter(|e| e.file_type().is_file() && e.file_name() == "unity default resources")
        .map(|e| e.into_path())
        .collect();
    files.sort();
    files.push(unity_data.join("Resources/unity default resources"));
    files
}

/// An installed font: family, style, file and face index in the file.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct OsFont {
    pub family: String,
    pub style: String,
    pub path: PathBuf,
    pub index: u32,
}

/// Format version of `<cache_root>/os-fonts-v1.json`. Bumped whenever the scan rules or schema change.
const OS_FONTS_CACHE_VERSION: u32 = 1;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
struct DirMtimeStamp {
    path: PathBuf,
    modified_secs: Option<u64>,
    modified_nanos: Option<u32>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
struct CachedOsFonts {
    version: u32,
    roots: Vec<PathBuf>,
    dirs: Vec<DirMtimeStamp>,
    fonts: Vec<OsFont>,
}

fn dir_mtime_stamp(path: &Path) -> Option<DirMtimeStamp> {
    let meta = std::fs::metadata(path).ok()?;
    if !meta.is_dir() {
        return None;
    }
    let (modified_secs, modified_nanos) = meta
        .modified()
        .ok()
        .and_then(|t| t.duration_since(SystemTime::UNIX_EPOCH).ok())
        .map_or((None, None), |d| {
            (Some(d.as_secs()), Some(d.subsec_nanos()))
        });
    Some(DirMtimeStamp {
        path: path.to_path_buf(),
        modified_secs,
        modified_nanos,
    })
}

fn platform_font_dirs() -> Vec<PathBuf> {
    let home = unbound_project::install::home();
    if cfg!(target_os = "macos") {
        vec![
            PathBuf::from("/System/Library/Fonts"),
            PathBuf::from("/Library/Fonts"),
            home.join("Library/Fonts"),
        ]
    } else if cfg!(windows) {
        let mut dirs = vec![
            std::env::var_os("WINDIR")
                .filter(|v| !v.is_empty())
                .map(|dir| PathBuf::from(dir).join("Fonts"))
                .unwrap_or_else(|| PathBuf::from(r"C:\Windows\Fonts")),
        ];
        if let Some(local) = std::env::var_os("LOCALAPPDATA").filter(|v| !v.is_empty()) {
            dirs.push(PathBuf::from(local).join(r"Microsoft\Windows\Fonts"));
        }
        dirs
    } else {
        vec![
            PathBuf::from("/usr/share/fonts"),
            PathBuf::from("/usr/local/share/fonts"),
            home.join(".local/share/fonts"),
            home.join(".fonts"),
        ]
    }
}

fn os_fonts_cache_path() -> PathBuf {
    unbound_project::cache_root().join(format!("os-fonts-v{OS_FONTS_CACHE_VERSION}.json"))
}

fn read_os_fonts_cache(cache_path: &Path, expected_roots: &[PathBuf]) -> Option<Vec<OsFont>> {
    let text = std::fs::read_to_string(cache_path).ok()?;
    let cached: CachedOsFonts = serde_json::from_str(&text).ok()?;
    if cached.version != OS_FONTS_CACHE_VERSION || cached.roots != expected_roots {
        return None;
    }
    // Verify that every root that currently exists was recorded, and every recorded directory's
    // mtime is unchanged (so adding/removing/replacing a font file or subdirectory invalidates).
    for root in expected_roots {
        if root.is_dir() && !cached.dirs.iter().any(|d| d.path == *root) {
            return None;
        }
    }
    for stamp in &cached.dirs {
        let current = dir_mtime_stamp(&stamp.path)?;
        if current != *stamp {
            return None;
        }
    }
    Some(cached.fonts)
}

fn write_os_fonts_cache(
    cache_path: &Path,
    roots: &[PathBuf],
    dirs: &[DirMtimeStamp],
    fonts: &[OsFont],
) {
    if let Some(parent) = cache_path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let payload = CachedOsFonts {
        version: OS_FONTS_CACHE_VERSION,
        roots: roots.to_vec(),
        dirs: dirs.to_vec(),
        fonts: fonts.to_vec(),
    };
    let Ok(bytes) = serde_json::to_vec(&payload) else {
        return;
    };
    let tmp = cache_path.with_extension(format!("{}.tmp", std::process::id()));
    if std::fs::write(&tmp, &bytes).is_err() || std::fs::rename(&tmp, cache_path).is_err() {
        let _ = std::fs::remove_file(&tmp);
    }
}

fn load_or_scan_font_dirs(roots: &[PathBuf], cache_path: &Path) -> Vec<OsFont> {
    if let Some(cached) = read_os_fonts_cache(cache_path, roots) {
        return cached;
    }
    let (mut fonts, dirs) = scan_font_dirs_in(roots);
    fonts.sort_by(|a, b| {
        a.family
            .cmp(&b.family)
            .then(a.path.cmp(&b.path))
            .then(a.index.cmp(&b.index))
    });
    write_os_fonts_cache(cache_path, roots, &dirs, &fonts);
    fonts
}

/// The OS's fonts, listed once: on macOS every face in its font directories, named as FreeType
/// names them, as the macOS Editor lists them (a fontconfig a package manager installed there
/// would add other directories and localized names); elsewhere fontconfig when available, else
/// the font directories.
pub fn os_fonts() -> &'static [OsFont] {
    static FONTS: OnceLock<Vec<OsFont>> = OnceLock::new();
    FONTS.get_or_init(|| {
        let mut fonts = if cfg!(target_os = "macos") {
            load_or_scan_font_dirs(&platform_font_dirs(), &os_fonts_cache_path())
        } else {
            fontconfig_list().unwrap_or_else(|| {
                load_or_scan_font_dirs(&platform_font_dirs(), &os_fonts_cache_path())
            })
        };
        fonts.sort_by(|a, b| {
            a.family
                .cmp(&b.family)
                .then(a.path.cmp(&b.path))
                .then(a.index.cmp(&b.index))
        });
        fonts
    })
}

fn is_regular_style(style: &str) -> bool {
    style.eq_ignore_ascii_case("regular")
        || style.eq_ignore_ascii_case("book")
        || style.eq_ignore_ascii_case("normal")
        || style.eq_ignore_ascii_case("roman")
}

/// Builds a case-insensitive family -> preferred `(path, index)` lookup table matching the OS
/// font lookup precedence: first Regular/Book/Normal/Roman face of the family, else the first
/// listed face of the family.
fn build_os_font_index(fonts: &[OsFont]) -> HashMap<String, (PathBuf, u32)> {
    let mut index: HashMap<String, (PathBuf, u32, bool)> = HashMap::with_capacity(fonts.len() / 2);
    for font in fonts {
        let key = font.family.to_ascii_lowercase();
        let regular = is_regular_style(&font.style);
        match index.get_mut(&key) {
            None => {
                index.insert(key, (font.path.clone(), font.index, regular));
            }
            Some(entry) if !entry.2 && regular => {
                *entry = (font.path.clone(), font.index, true);
            }
            _ => {}
        }
    }
    index
        .into_iter()
        .map(|(k, (path, idx, _))| (k, (path, idx)))
        .collect()
}

fn os_font_index() -> &'static HashMap<String, (PathBuf, u32)> {
    static INDEX: OnceLock<HashMap<String, (PathBuf, u32)>> = OnceLock::new();
    INDEX.get_or_init(|| build_os_font_index(os_fonts()))
}

fn find_os_font(names: &[String]) -> Option<(PathBuf, u32)> {
    let index = os_font_index();
    for name in names {
        if let Some(found) = index.get(&name.to_ascii_lowercase()) {
            return Some(found.clone());
        }
    }
    None
}

fn fontconfig_list() -> Option<Vec<OsFont>> {
    let output = std::process::Command::new("fc-list")
        .args(["--format", "%{family[0]}\t%{style[0]}\t%{index}\t%{file}\n"])
        .output()
        .ok()?;
    if !output.status.success() {
        return None;
    }
    let text = String::from_utf8_lossy(&output.stdout);
    let fonts: Vec<OsFont> = text
        .lines()
        .filter_map(|line| {
            let mut parts = line.split('\t');
            let family = parts.next()?.to_string();
            let style = parts.next()?.to_string();
            let index = parts.next()?.parse().unwrap_or(0);
            let path = PathBuf::from(parts.next()?);
            let ext = path.extension()?.to_str()?.to_ascii_lowercase();
            matches!(ext.as_str(), "ttf" | "otf" | "ttc").then_some(OsFont {
                family,
                style,
                path,
                index,
            })
        })
        .collect();
    (!fonts.is_empty()).then_some(fonts)
}

/// Every face of the font files (collections included) under `dirs`, scanned in parallel, together
/// with directory mtime stamps for cache validation. Files are mapped, so only the tables naming
/// each face are read.
fn scan_font_dirs_in(dirs: &[PathBuf]) -> (Vec<OsFont>, Vec<DirMtimeStamp>) {
    let mut font_paths = Vec::new();
    let mut dir_stamps = Vec::new();
    for dir in dirs {
        for entry in walkdir::WalkDir::new(dir)
            .into_iter()
            .filter_map(|e| e.ok())
        {
            let path = entry.path();
            if entry.file_type().is_dir() {
                if let Some(stamp) = dir_mtime_stamp(path) {
                    dir_stamps.push(stamp);
                }
                continue;
            }
            let ext = path
                .extension()
                .and_then(|e| e.to_str())
                .map(str::to_ascii_lowercase);
            if matches!(ext.as_deref(), Some("ttf" | "otf" | "ttc" | "otc")) {
                font_paths.push(path.to_path_buf());
            }
        }
    }
    let fonts: Vec<OsFont> = font_paths
        .into_par_iter()
        .flat_map_iter(|path| {
            let mut out = Vec::new();
            let Ok(file) = std::fs::File::open(&path) else {
                return out;
            };
            // SAFETY: the map is read while the file is open; OS font files are not rewritten in place.
            let Ok(data) = (unsafe { memmap2::Mmap::map(&file) }) else {
                return out;
            };
            for index in 0..unbound_assets::font::face_count(&data) {
                if let Some((family, style)) = unbound_assets::font::face_family_style(&data, index)
                {
                    out.push(OsFont {
                        family,
                        style,
                        path: path.clone(),
                        index,
                    });
                }
            }
            out
        })
        .collect();
    (fonts, dir_stamps)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn style_names_map_to_font_styles() {
        assert_eq!(style_of("Regular"), 0);
        assert_eq!(style_of("Book"), 0);
        assert_eq!(style_of("SemiBold"), 0);
        assert_eq!(style_of("Bold"), 1);
        assert_eq!(style_of("Condensed Bold"), 1);
        assert_eq!(style_of("Italic"), 2);
        assert_eq!(style_of("Oblique"), 2);
        assert_eq!(style_of("Bold Oblique"), 3);
        assert_eq!(style_of("Bold-Italic"), 3);
    }

    #[test]
    fn a_styled_request_picks_the_plain_width_of_its_family() {
        let font = |family: &str, style: &str, path: &str| OsFont {
            family: family.into(),
            style: style.into(),
            path: path.into(),
            index: 0,
        };
        let fonts = [
            font("DejaVu Sans", "Condensed Bold", "condensed-bold"),
            font("DejaVu Sans", "Bold", "bold"),
            font("DejaVu Sans", "Book", "book"),
            font("DejaVu Sans", "Bold Oblique", "bold-oblique"),
            font("FreeSans", "Bold", "other-family"),
        ];
        let pick = |family, style| pick_styled(&fonts, family, style).map(|f| f.path.clone());
        assert_eq!(pick("dejavu sans", 1), Some("bold".into()));
        assert_eq!(pick("DejaVu Sans", 3), Some("bold-oblique".into()));
        assert_eq!(pick("DejaVu Sans", 2), None);
        assert_eq!(pick("Liberation Sans", 1), None);
    }

    #[test]
    fn handles_start_at_one() {
        assert!(face(0).is_none());
        assert!(glyph(0, 'A' as u32, 12.0, 0).is_none());
    }

    #[test]
    fn finds_the_builtin_font_in_an_install() {
        let Some(data) = unbound_project::install::installed_data("6000.0.71f1") else {
            return;
        };
        if unbound_project::install::playback_engines(&data).is_empty() {
            return;
        }
        let files = default_resource_files(&data);
        assert!(
            files
                .last()
                .unwrap()
                .ends_with("Resources/unity default resources")
        );
    }

    #[test]
    fn os_font_index_prefers_regular_and_preserves_first_fallback() {
        let font = |family: &str, style: &str, path: &str, index: u32| OsFont {
            family: family.into(),
            style: style.into(),
            path: path.into(),
            index,
        };
        let fonts = [
            font("Alpha", "Bold", "/fonts/alpha-bold.ttf", 0),
            font("Alpha", "Regular", "/fonts/alpha-reg.ttf", 1),
            font("Alpha", "Italic", "/fonts/alpha-ital.ttf", 2),
            font("Beta", "Bold", "/fonts/beta-bold.ttf", 0),
            font("Beta", "Italic", "/fonts/beta-ital.ttf", 1),
            font("Gamma", "Book", "/fonts/gamma-book.ttf", 0),
        ];
        let idx = build_os_font_index(&fonts);
        assert_eq!(
            idx.get("alpha"),
            Some(&(PathBuf::from("/fonts/alpha-reg.ttf"), 1))
        );
        assert_eq!(
            idx.get("beta"),
            Some(&(PathBuf::from("/fonts/beta-bold.ttf"), 0))
        );
        assert_eq!(
            idx.get("gamma"),
            Some(&(PathBuf::from("/fonts/gamma-book.ttf"), 0))
        );
        assert_eq!(idx.get("missing"), None);
    }

    #[test]
    fn load_file_dedups_same_face_keeps_distinct_indices_and_reloads_on_edit() {
        let all = os_fonts();
        let Some(ttc) = all
            .iter()
            .find(|f| f.path.extension().and_then(|e| e.to_str()) == Some("ttc") && f.index > 0)
        else {
            return;
        };
        let h0_a = load_file_with_hinting(&ttc.path, 0, false).unwrap();
        let h0_b = load_file_with_hinting(&ttc.path, 0, false).unwrap();
        let h1 = load_file_with_hinting(&ttc.path, ttc.index, false).unwrap();
        assert_eq!(
            h0_a, h0_b,
            "repeat open of same (file, index) must reuse handle"
        );
        assert_ne!(h0_a, h1, "distinct face_index must load distinct handle");

        let Some(ttf) = all
            .iter()
            .find(|f| f.path.extension().and_then(|e| e.to_str()) == Some("ttf"))
        else {
            return;
        };
        let tmp_dir =
            std::env::temp_dir().join(format!("unbound-font-dedup-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&tmp_dir);
        let copy_path = tmp_dir.join("test-font.ttf");
        let bytes = std::fs::read(&ttf.path).unwrap();
        std::fs::write(&copy_path, &bytes).unwrap();
        let h_first = load_file_with_hinting(&copy_path, 0, false).unwrap();
        let h_repeat = load_file_with_hinting(&copy_path, 0, false).unwrap();
        assert_eq!(h_first, h_repeat);

        // Appending a byte changes file length and invalidates the cached handle cleanly.
        let mut modified = bytes;
        modified.push(0);
        std::fs::write(&copy_path, &modified).unwrap();
        let h_reloaded = load_file_with_hinting(&copy_path, 0, false).unwrap();
        assert_ne!(
            h_first, h_reloaded,
            "modified font file on disk must reload"
        );

        // Deleting a cached font file must fail instead of returning a stale handle.
        std::fs::remove_file(&copy_path).unwrap();
        assert!(
            load_file_with_hinting(&copy_path, 0, false).is_err(),
            "deleted font file must not return a stale cached handle"
        );

        let _ = std::fs::remove_dir_all(&tmp_dir);
    }

    #[test]
    fn os_fonts_disk_cache_hits_and_invalidates_when_directory_changes() {
        let all = os_fonts();
        let Some(ttf) = all
            .iter()
            .find(|f| f.path.extension().and_then(|e| e.to_str()) == Some("ttf"))
        else {
            return;
        };
        let tmp_dir =
            std::env::temp_dir().join(format!("unbound-os-fonts-cache-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&tmp_dir);
        let fonts_dir = tmp_dir.join("Fonts");
        let cache_file = tmp_dir.join("os-fonts-cache.json");
        std::fs::create_dir_all(&fonts_dir).unwrap();
        std::fs::copy(&ttf.path, fonts_dir.join("first.ttf")).unwrap();

        let roots = vec![fonts_dir.clone()];
        let first = load_or_scan_font_dirs(&roots, &cache_file);
        assert_eq!(first.len(), 1);
        assert!(cache_file.is_file());

        let hit = read_os_fonts_cache(&cache_file, &roots).expect("cache should hit");
        assert_eq!(hit, first);

        // Adding another font file updates directory mtime -> cache invalidates cleanly.
        let second_path = fonts_dir.join("second.ttf");
        std::fs::copy(&ttf.path, &second_path).unwrap();
        let cur_stamp = dir_mtime_stamp(&fonts_dir).unwrap();
        let mut raw: CachedOsFonts =
            serde_json::from_str(&std::fs::read_to_string(&cache_file).unwrap()).unwrap();
        if raw.dirs[0] == cur_stamp {
            raw.dirs[0].modified_secs = raw.dirs[0].modified_secs.map(|s| s.saturating_sub(5));
            std::fs::write(&cache_file, serde_json::to_vec(&raw).unwrap()).unwrap();
        }
        assert!(
            read_os_fonts_cache(&cache_file, &roots).is_none(),
            "changed directory mtime must invalidate os-fonts cache"
        );
        let rescanned = load_or_scan_font_dirs(&roots, &cache_file);
        assert_eq!(rescanned.len(), 2);

        let _ = std::fs::remove_dir_all(&tmp_dir);
    }

    #[test]
    #[ignore]
    fn bench_fonts_scan_and_open() {
        use std::time::Instant;
        let tmp_cache = std::env::temp_dir().join(format!(
            "unbound-bench-os-fonts-{}.json",
            std::process::id()
        ));
        let _ = std::fs::remove_file(&tmp_cache);
        let roots = platform_font_dirs();

        let t_cold_scan = Instant::now();
        let scanned = load_or_scan_font_dirs(&roots, &tmp_cache);
        let cold_scan_ms = t_cold_scan.elapsed().as_secs_f64() * 1000.0;

        let t_warm_cache = Instant::now();
        let cached = load_or_scan_font_dirs(&roots, &tmp_cache);
        let warm_cache_ms = t_warm_cache.elapsed().as_secs_f64() * 1000.0;
        assert_eq!(scanned.len(), cached.len());
        let _ = std::fs::remove_file(&tmp_cache);

        let all = os_fonts();
        let sample_ttf = all
            .iter()
            .find(|f| f.path.extension().and_then(|e| e.to_str()) == Some("ttf"))
            .map(|f| f.path.clone());
        let sample_ttc = all
            .iter()
            .find(|f| f.path.extension().and_then(|e| e.to_str()) == Some("ttc") && f.index > 0)
            .map(|f| f.path.clone());

        let fallback_names = [
            "Arial",
            "Arial Unicode MS",
            "Helvetica Neue",
            "Microsoft Sans Serif",
            "Microsoft YaHei",
            "Malgun Gothic",
            "Gulim",
            "MS Gothic",
            "Nirmala UI",
            "FreeSans",
            "Droid Sans",
            "DejaVu Sans",
            "Liberation Sans",
            "WenQuanYi Micro Hei",
            "HYSong",
            "NanumGothic",
            "TakaoGothic",
            "Noto Sans CJK JP",
            "Noto Sans CJK KR",
            "Noto Sans CJK SC",
            "Noto Sans CJK TC",
            "Droid Sans Fallback",
            "Noto Color Emoji",
            "LastResort",
        ];

        let _ = os_font_index();
        let t_find = Instant::now();
        let mut found_fb = 0usize;
        for _ in 0..10 {
            for name in fallback_names {
                if find_os_font(&[name.to_string()]).is_some() {
                    found_fb += 1;
                }
            }
        }
        let find_240_ms = t_find.elapsed().as_secs_f64() * 1000.0;

        let run_cached_104 = || -> usize {
            let mut ok = 0usize;
            for name in fallback_names {
                if let Some((path, index)) = find_os_font(&[name.to_string()])
                    && load_file_with_hinting(&path, index, false).is_ok()
                {
                    ok += 1;
                }
            }
            if let Some(ref p) = sample_ttf {
                for _ in 0..40 {
                    if load_file_with_hinting(p, 0, false).is_ok() {
                        ok += 1;
                    }
                }
            }
            if let Some(ref p) = sample_ttc {
                for i in 0..20 {
                    if load_file_with_hinting(p, (i % 4) as u32, false).is_ok() {
                        ok += 1;
                    }
                }
            }
            for _ in 0..20 {
                if let Some((path, index)) = find_os_font(&["Arial".to_string()])
                    && load_file_with_hinting(&path, index, false).is_ok()
                {
                    ok += 1;
                }
            }
            ok
        };

        let t_first_104 = Instant::now();
        let ok_first = run_cached_104();
        let first_104_ms = t_first_104.elapsed().as_secs_f64() * 1000.0;

        let t_warm_104 = Instant::now();
        let ok_warm = run_cached_104();
        let warm_104_ms = t_warm_104.elapsed().as_secs_f64() * 1000.0;

        eprintln!(
            "BENCH fonts (scanned={} faces): cold_parallel_scan={:.2} ms | warm_disk_cache={:.2} ms | find_os_font_240={:.3} ms (found={found_fb}) | cached_open_104_first={:.2} ms (ok={ok_first}) | cached_open_104_warm={:.3} ms (ok={ok_warm})",
            scanned.len(),
            cold_scan_ms,
            warm_cache_ms,
            find_240_ms,
            first_104_ms,
            warm_104_ms,
        );
    }
}

pub(crate) fn decode_base64(text: &str) -> Option<Vec<u8>> {
    let mut out = Vec::with_capacity(text.len() * 3 / 4);
    let (mut buffer, mut bits) = (0u32, 0u32);
    for c in text.bytes() {
        let v = match c {
            b'A'..=b'Z' => c - b'A',
            b'a'..=b'z' => c - b'a' + 26,
            b'0'..=b'9' => c - b'0' + 52,
            b'+' => 62,
            b'/' => 63,
            b'=' | b'\n' | b'\r' => continue,
            _ => return None,
        };
        buffer = (buffer << 6) | u32::from(v);
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push((buffer >> bits) as u8);
        }
    }
    Some(out)
}

/// GSUB ligatures of the selected face, in lookup and subtable order.
pub fn ligatures(handle: u64, glyphs: Option<&[u32]>, lookup: Option<i32>) -> Result<Json> {
    let face = face(handle).context("no such face")?;
    Ok(serde_json::to_value(face.ligatures(glyphs, lookup))?)
}

/// A mark query's list and null-anchor conventions are selected by the managed API overload.
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MarkRequest {
    handle: u64,
    glyphs: Option<Vec<u32>>,
    lookup: Option<i32>,
    mark_to_mark: bool,
    zero_terminated: bool,
    preserve_missing: bool,
}
pub fn marks(request: &MarkRequest) -> Result<Json> {
    let face = face(request.handle).context("no such face")?;
    Ok(serde_json::to_value(face.marks(
        request.glyphs.as_deref(),
        request.lookup,
        request.mark_to_mark,
        request.zero_terminated,
        request.preserve_missing,
    ))?)
}

#[derive(Deserialize)]
pub struct SingleAdjustmentRequest {
    handle: u64,
    glyphs: Vec<u32>,
    lookup: i32,
}
pub fn single_adjustments(request: &SingleAdjustmentRequest) -> Result<Json> {
    let face = face(request.handle).context("no such face")?;
    Ok(serde_json::to_value(
        face.single_adjustments(&request.glyphs, request.lookup),
    )?)
}
