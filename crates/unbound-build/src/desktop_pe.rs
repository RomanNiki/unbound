//! Pure-Rust Windows `.ico` encoder, `VS_VERSION_INFO` builder, and PE32+ `.rsrc` resource
//! injector + subsystem checker.
//!
//! Works identically on Linux, macOS, and Windows without `rc.exe`, Wine, or external tools so
//! cross-OS Windows standalone builds can embed the application icon (`RT_ICON` / `RT_GROUP_ICON`)
//! and Windows Explorer file metadata (`RT_VERSION` / `VS_VERSION_INFO`) directly into
//! `unbound-player.exe`.

use anyhow::{Context, Result, anyhow, bail};
use image::{DynamicImage, ImageEncoder, imageops::FilterType};
use std::collections::BTreeMap;
use std::io::Cursor;
use std::path::Path;

/// Standard Vista+ PNG-compressed icon dimensions embedded into Windows `.ico` and PE resources.
pub const STANDARD_ICO_SIZES: &[u32] = &[16, 32, 48, 64, 128, 256];

/// Win32 resource type IDs (`WinUser.h`).
pub const RT_ICON: u32 = 3;
pub const RT_GROUP_ICON: u32 = 14;
pub const RT_VERSION: u32 = 16;
pub const RT_MANIFEST: u32 = 24;

/// Default Windows resource language ID (`LANG_ENGLISH | SUBLANG_ENGLISH_US`).
pub const LANG_EN_US: u32 = 0x0409;

/// PE32+ optional header constants.
const PE32_PLUS_MAGIC: u16 = 0x020B;
const IMAGE_DIRECTORY_ENTRY_RESOURCE: usize = 2;
const IMAGE_DIRECTORY_ENTRY_SECURITY: usize = 4;
const IMAGE_SCN_CNT_INITIALIZED_DATA: u32 = 0x0000_0040;
const IMAGE_SCN_MEM_READ: u32 = 0x4000_0000;
const SECTION_HEADER_SIZE: usize = 40;
const PNG_SIGNATURE: [u8; 8] = [0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A];

/// Windows PE `OptionalHeader.Subsystem` values.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PeSubsystem {
    /// `IMAGE_SUBSYSTEM_WINDOWS_GUI` (2): graphical application with no console window.
    WindowsGui,
    /// `IMAGE_SUBSYSTEM_WINDOWS_CUI` (3): console application.
    WindowsCui,
    /// Any other subsystem code.
    Other(u16),
}

impl PeSubsystem {
    pub fn from_u16(code: u16) -> Self {
        match code {
            2 => Self::WindowsGui,
            3 => Self::WindowsCui,
            other => Self::Other(other),
        }
    }

    pub fn to_u16(self) -> u16 {
        match self {
            Self::WindowsGui => 2,
            Self::WindowsCui => 3,
            Self::Other(code) => code,
        }
    }
}

/// A single PNG-compressed icon entry inside a Windows `.ico` container.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct IcoEntry {
    /// Width in pixels (`1..=256`).
    pub width: u32,
    /// Height in pixels (`1..=256`).
    pub height: u32,
    /// Bits per pixel (32 for RGBA8 PNG).
    pub bit_count: u16,
    /// Raw PNG-encoded image bytes.
    pub png_data: Vec<u8>,
}

/// Metadata embedded into the PE `RT_VERSION` (`VS_VERSION_INFO`) resource.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PeVersionInfo {
    /// 4-part numeric file version `(major, minor, build, revision)`.
    pub file_version: [u16; 4],
    /// 4-part numeric product version `(major, minor, build, revision)`.
    pub product_version: [u16; 4],
    pub product_name: String,
    pub company_name: String,
    pub file_version_str: String,
    pub product_version_str: String,
    pub file_description: String,
    pub original_filename: Option<String>,
    pub internal_name: Option<String>,
    pub legal_copyright: Option<String>,
}

impl PeVersionInfo {
    /// Constructs a [`PeVersionInfo`] from product/company/version strings, parsing dotted
    /// numeric components for `VS_FIXEDFILEINFO`.
    pub fn new(
        product_name: impl Into<String>,
        company_name: impl Into<String>,
        version: impl Into<String>,
        file_description: impl Into<String>,
    ) -> Self {
        let product_name = product_name.into();
        let company_name = company_name.into();
        let version_str = version.into();
        let file_description = file_description.into();
        let parsed = parse_dotted_version(&version_str);
        Self {
            file_version: parsed,
            product_version: parsed,
            product_name,
            company_name,
            file_version_str: version_str.clone(),
            product_version_str: version_str,
            file_description,
            original_filename: None,
            internal_name: None,
            legal_copyright: None,
        }
    }
}

/// Parses a dotted version string (e.g. `"1.2.3"`, `"6.0.5-beta.1"`, `"2.4.1.9"`) into a
/// 4-part `[u16; 4]` tuple suitable for `VS_FIXEDFILEINFO`.
pub fn parse_dotted_version(raw: &str) -> [u16; 4] {
    let trimmed = raw.trim().trim_start_matches('v').trim_start_matches('V');
    let core = trimmed.split(['-', '+', ' ']).next().unwrap_or_default();
    let mut parts = [0u16; 4];
    for (slot, part) in parts.iter_mut().zip(core.split('.')) {
        if let Ok(val) = part.trim().parse::<u16>() {
            *slot = val;
        }
    }
    parts
}

/// Summary information parsed from a PE32+ executable.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PeInfo {
    pub machine: u16,
    pub subsystem: PeSubsystem,
    pub section_count: u16,
    pub section_alignment: u32,
    pub file_alignment: u32,
    pub size_of_image: u32,
    pub size_of_headers: u32,
    pub resource_dir_rva: u32,
    pub resource_dir_size: u32,
    pub stored_checksum: u32,
    pub computed_checksum: u32,
}

/// Options for patching a Windows PE32+ executable in one pass.
#[derive(Debug, Clone, Default)]
pub struct PePatchOptions {
    /// Pre-built `.ico` bytes to inject as `RT_GROUP_ICON` (#1) + `RT_ICON` (#1..N).
    pub ico_bytes: Option<Vec<u8>>,
    /// Version metadata to inject as `RT_VERSION` (#1).
    pub version_info: Option<PeVersionInfo>,
    /// Optional subsystem override (e.g. `Some(PeSubsystem::WindowsGui)`).
    pub subsystem: Option<PeSubsystem>,
}

// ---------------------------------------------------------------------------
// Pure-Rust `.ico` builder & parser
// ---------------------------------------------------------------------------

/// Encodes an RGBA8 image into a PNG byte buffer.
pub(crate) fn encode_rgba8_png(width: u32, height: u32, rgba: &[u8]) -> Result<Vec<u8>> {
    if width == 0 || height == 0 {
        bail!("icon image dimensions must be non-zero (got {width}x{height})");
    }
    let expected = (width as usize)
        .checked_mul(height as usize)
        .and_then(|n| n.checked_mul(4))
        .ok_or_else(|| anyhow!("icon dimensions {width}x{height} overflow"))?;
    if rgba.len() != expected {
        bail!(
            "RGBA8 buffer length {} does not match {width}x{height} ({expected} bytes)",
            rgba.len()
        );
    }
    let mut out = Vec::new();
    let encoder = image::codecs::png::PngEncoder::new(Cursor::new(&mut out));
    encoder
        .write_image(rgba, width, height, image::ExtendedColorType::Rgba8)
        .context("encoding PNG icon entry")?;
    Ok(out)
}

/// Builds a multi-resolution Vista+ PNG-compressed `.ico` file from a [`DynamicImage`].
pub fn build_ico_from_image(image: &DynamicImage, sizes: &[u32]) -> Result<Vec<u8>> {
    if image.width() == 0 || image.height() == 0 {
        bail!(
            "source icon image has empty dimensions {}x{}",
            image.width(),
            image.height()
        );
    }
    if sizes.is_empty() {
        bail!("at least one icon size is required");
    }
    let mut entries = Vec::with_capacity(sizes.len());
    for &size in sizes {
        if size == 0 || size > 256 {
            bail!("Windows .ico entry size {size} out of supported range 1..=256");
        }
        let resized = image
            .resize_exact(size, size, FilterType::Lanczos3)
            .to_rgba8();
        let png_data = encode_rgba8_png(size, size, resized.as_raw())?;
        entries.push(IcoEntry {
            width: size,
            height: size,
            bit_count: 32,
            png_data,
        });
    }
    build_ico_from_entries(&entries)
}

/// Builds a multi-resolution `.ico` file from raw RGBA8 pixels using [`STANDARD_ICO_SIZES`].
pub fn build_ico_from_rgba(width: u32, height: u32, rgba: &[u8]) -> Result<Vec<u8>> {
    let buf = image::RgbaImage::from_raw(width, height, rgba.to_vec())
        .ok_or_else(|| anyhow!("invalid RGBA8 image buffer for {width}x{height}"))?;
    build_ico_from_image(&DynamicImage::ImageRgba8(buf), STANDARD_ICO_SIZES)
}

/// Loads an image file (PNG, JPEG, BMP, TGA, GIF) and builds a multi-resolution `.ico`.
pub fn build_ico_from_path(src: &Path) -> Result<Vec<u8>> {
    let img = image::open(src).with_context(|| format!("opening icon image {}", src.display()))?;
    build_ico_from_image(&img, STANDARD_ICO_SIZES)
}

/// Serializes pre-encoded [`IcoEntry`] records into a valid `.ico` container.
pub fn build_ico_from_entries(entries: &[IcoEntry]) -> Result<Vec<u8>> {
    if entries.is_empty() {
        bail!("cannot build empty .ico");
    }
    let count = u16::try_from(entries.len()).context("too many .ico entries")?;
    let header_and_dir_size = 6usize
        .checked_add(
            entries
                .len()
                .checked_mul(16)
                .context(".ico size overflow")?,
        )
        .context(".ico size overflow")?;
    let total_payload: usize = entries.iter().try_fold(0usize, |acc, e| {
        acc.checked_add(e.png_data.len())
            .context(".ico payload overflow")
    })?;
    let total_size = header_and_dir_size
        .checked_add(total_payload)
        .context(".ico size overflow")?;

    let mut out = Vec::with_capacity(total_size);
    // ICONDIR
    out.extend_from_slice(&0u16.to_le_bytes()); // idReserved
    out.extend_from_slice(&1u16.to_le_bytes()); // idType = 1 (icon)
    out.extend_from_slice(&count.to_le_bytes()); // idCount

    let mut offset = header_and_dir_size;
    for entry in entries {
        if entry.width == 0 || entry.width > 256 || entry.height == 0 || entry.height > 256 {
            bail!(
                "invalid .ico dimensions {}x{} (must be 1..=256)",
                entry.width,
                entry.height
            );
        }
        let b_width = if entry.width == 256 {
            0
        } else {
            entry.width as u8
        };
        let b_height = if entry.height == 256 {
            0
        } else {
            entry.height as u8
        };
        let byte_len = u32::try_from(entry.png_data.len()).context(".ico entry exceeds u32")?;
        let off_u32 = u32::try_from(offset).context(".ico offset exceeds u32")?;

        // ICONDIRENTRY (16 bytes)
        out.push(b_width);
        out.push(b_height);
        out.push(0); // bColorCount
        out.push(0); // bReserved
        out.extend_from_slice(&1u16.to_le_bytes()); // wPlanes
        out.extend_from_slice(&entry.bit_count.to_le_bytes()); // wBitCount
        out.extend_from_slice(&byte_len.to_le_bytes()); // dwBytesInRes
        out.extend_from_slice(&off_u32.to_le_bytes()); // dwImageOffset

        offset = offset
            .checked_add(entry.png_data.len())
            .context(".ico offset overflow")?;
    }

    for entry in entries {
        out.extend_from_slice(&entry.png_data);
    }
    Ok(out)
}

/// Parses a Windows `.ico` container into its [`IcoEntry`] list.
pub fn parse_ico(bytes: &[u8]) -> Result<Vec<IcoEntry>> {
    if bytes.len() < 6 {
        bail!(".ico data is truncated ({} bytes)", bytes.len());
    }
    let reserved = read_u16_le(bytes, 0)?;
    let kind = read_u16_le(bytes, 2)?;
    let count = read_u16_le(bytes, 4)? as usize;
    if reserved != 0 || kind != 1 {
        bail!("invalid .ico header (reserved={reserved}, type={kind})");
    }
    if count == 0 {
        bail!(".ico contains zero icon entries");
    }
    let dir_end = 6usize
        .checked_add(count.checked_mul(16).context(".ico directory overflow")?)
        .context(".ico directory overflow")?;
    if bytes.len() < dir_end {
        bail!(".ico directory truncated");
    }

    let mut entries = Vec::with_capacity(count);
    for i in 0..count {
        let base = 6 + i * 16;
        let width = match bytes[base] {
            0 => 256,
            v => u32::from(v),
        };
        let height = match bytes[base + 1] {
            0 => 256,
            v => u32::from(v),
        };
        let bit_count = read_u16_le(bytes, base + 6)?;
        let size = read_u32_le(bytes, base + 8)? as usize;
        let offset = read_u32_le(bytes, base + 12)? as usize;
        let end = offset
            .checked_add(size)
            .ok_or_else(|| anyhow!(".ico entry #{i} range overflow"))?;
        if end > bytes.len() || size == 0 {
            bail!(".ico entry #{i} out of bounds (offset={offset}, size={size})");
        }
        entries.push(IcoEntry {
            width,
            height,
            bit_count: if bit_count == 0 { 32 } else { bit_count },
            png_data: bytes[offset..end].to_vec(),
        });
    }
    Ok(entries)
}

/// Builds the `RT_GROUP_ICON` (`GRPICONDIR` + `GRPICONDIRENTRY[]`) payload referencing
/// `RT_ICON` resource IDs `base_icon_id .. base_icon_id + entries.len()`.
fn build_group_icon_payload(entries: &[IcoEntry], base_icon_id: u16) -> Result<Vec<u8>> {
    let count = u16::try_from(entries.len()).context("too many icon entries")?;
    let mut out = Vec::with_capacity(6 + entries.len() * 14);
    out.extend_from_slice(&0u16.to_le_bytes()); // idReserved
    out.extend_from_slice(&1u16.to_le_bytes()); // idType = 1
    out.extend_from_slice(&count.to_le_bytes()); // idCount
    for (idx, entry) in entries.iter().enumerate() {
        let icon_id = base_icon_id
            .checked_add(u16::try_from(idx).context("icon id overflow")?)
            .context("icon id overflow")?;
        let b_width = if entry.width >= 256 {
            0
        } else {
            entry.width as u8
        };
        let b_height = if entry.height >= 256 {
            0
        } else {
            entry.height as u8
        };
        let byte_len = u32::try_from(entry.png_data.len()).context("icon payload too large")?;

        // GRPICONDIRENTRY (14 bytes)
        out.push(b_width);
        out.push(b_height);
        out.push(0); // bColorCount
        out.push(0); // bReserved
        out.extend_from_slice(&1u16.to_le_bytes()); // wPlanes
        out.extend_from_slice(&entry.bit_count.to_le_bytes()); // wBitCount
        out.extend_from_slice(&byte_len.to_le_bytes()); // dwBytesInRes
        out.extend_from_slice(&icon_id.to_le_bytes()); // nId
    }
    Ok(out)
}

// ---------------------------------------------------------------------------
// Pure-Rust `VS_VERSION_INFO` (`RT_VERSION`) encoder
// ---------------------------------------------------------------------------

fn encode_utf16_nul(s: &str) -> Vec<u8> {
    let mut out = Vec::with_capacity((s.len() + 1) * 2);
    for unit in s.encode_utf16() {
        out.extend_from_slice(&unit.to_le_bytes());
    }
    out.extend_from_slice(&0u16.to_le_bytes());
    out
}

fn pad4(buf: &mut Vec<u8>) {
    while !buf.len().is_multiple_of(4) {
        buf.push(0);
    }
}

/// Encodes a single `String` child block inside `StringTable`.
fn encode_version_string_entry(key: &str, value: &str) -> Result<Vec<u8>> {
    let key_bytes = encode_utf16_nul(key);
    let val_units: Vec<u16> = value.encode_utf16().chain(std::iter::once(0)).collect();
    let val_word_len =
        u16::try_from(val_units.len()).context("VS_VERSION_INFO string value exceeds u16")?;

    let mut block = Vec::with_capacity(6 + key_bytes.len() + val_units.len() * 2 + 4);
    block.extend_from_slice(&0u16.to_le_bytes()); // wLength placeholder
    block.extend_from_slice(&val_word_len.to_le_bytes()); // wValueLength (in WCHARs for wType=1)
    block.extend_from_slice(&1u16.to_le_bytes()); // wType = 1 (text)
    block.extend_from_slice(&key_bytes);
    pad4(&mut block);
    for u in val_units {
        block.extend_from_slice(&u.to_le_bytes());
    }
    let total_len = u16::try_from(block.len()).context("VS_VERSION_INFO String block > 64 KiB")?;
    block[0..2].copy_from_slice(&total_len.to_le_bytes());
    Ok(block)
}

/// Encodes a `StringTable` block (`"040904B0"`) containing key/value strings.
fn encode_string_table(pairs: &[(&str, &str)]) -> Result<Vec<u8>> {
    let mut block = Vec::new();
    block.extend_from_slice(&0u16.to_le_bytes()); // wLength placeholder
    block.extend_from_slice(&0u16.to_le_bytes()); // wValueLength = 0
    block.extend_from_slice(&1u16.to_le_bytes()); // wType = 1
    block.extend_from_slice(&encode_utf16_nul("040904B0"));
    pad4(&mut block);

    for (idx, (k, v)) in pairs.iter().enumerate() {
        if idx > 0 {
            pad4(&mut block);
        }
        let child = encode_version_string_entry(k, v)?;
        block.extend_from_slice(&child);
    }

    let total_len = u16::try_from(block.len()).context("StringTable exceeds 64 KiB")?;
    block[0..2].copy_from_slice(&total_len.to_le_bytes());
    Ok(block)
}

fn encode_string_file_info(pairs: &[(&str, &str)]) -> Result<Vec<u8>> {
    let mut block = Vec::new();
    block.extend_from_slice(&0u16.to_le_bytes()); // wLength placeholder
    block.extend_from_slice(&0u16.to_le_bytes()); // wValueLength = 0
    block.extend_from_slice(&1u16.to_le_bytes()); // wType = 1
    block.extend_from_slice(&encode_utf16_nul("StringFileInfo"));
    pad4(&mut block);
    block.extend_from_slice(&encode_string_table(pairs)?);
    let total_len = u16::try_from(block.len()).context("StringFileInfo exceeds 64 KiB")?;
    block[0..2].copy_from_slice(&total_len.to_le_bytes());
    Ok(block)
}

fn encode_var_file_info() -> Result<Vec<u8>> {
    // Inner `Var` block: Translation = (0x0409, 0x04B0)
    let mut var_block = Vec::new();
    var_block.extend_from_slice(&0u16.to_le_bytes()); // wLength placeholder
    var_block.extend_from_slice(&4u16.to_le_bytes()); // wValueLength = 4 bytes (wType=0 binary)
    var_block.extend_from_slice(&0u16.to_le_bytes()); // wType = 0 (binary)
    var_block.extend_from_slice(&encode_utf16_nul("Translation"));
    pad4(&mut var_block);
    var_block.extend_from_slice(&0x0409u16.to_le_bytes());
    var_block.extend_from_slice(&0x04B0u16.to_le_bytes());
    let var_len = u16::try_from(var_block.len()).context("Var block overflow")?;
    var_block[0..2].copy_from_slice(&var_len.to_le_bytes());

    let mut block = Vec::new();
    block.extend_from_slice(&0u16.to_le_bytes()); // wLength placeholder
    block.extend_from_slice(&0u16.to_le_bytes()); // wValueLength = 0
    block.extend_from_slice(&1u16.to_le_bytes()); // wType = 1
    block.extend_from_slice(&encode_utf16_nul("VarFileInfo"));
    pad4(&mut block);
    block.extend_from_slice(&var_block);
    let total_len = u16::try_from(block.len()).context("VarFileInfo overflow")?;
    block[0..2].copy_from_slice(&total_len.to_le_bytes());
    Ok(block)
}

/// Serializes [`PeVersionInfo`] into a complete Win32 `VS_VERSIONINFO` binary resource payload.
pub fn build_version_info_resource(info: &PeVersionInfo) -> Result<Vec<u8>> {
    let mut out = Vec::new();
    out.extend_from_slice(&0u16.to_le_bytes()); // wLength placeholder
    out.extend_from_slice(&52u16.to_le_bytes()); // wValueLength = sizeof(VS_FIXEDFILEINFO)
    out.extend_from_slice(&0u16.to_le_bytes()); // wType = 0 (binary fixed info)
    out.extend_from_slice(&encode_utf16_nul("VS_VERSION_INFO"));
    pad4(&mut out);

    // VS_FIXEDFILEINFO (52 bytes)
    let file_ver_ms = ((info.file_version[0] as u32) << 16) | (info.file_version[1] as u32);
    let file_ver_ls = ((info.file_version[2] as u32) << 16) | (info.file_version[3] as u32);
    let prod_ver_ms = ((info.product_version[0] as u32) << 16) | (info.product_version[1] as u32);
    let prod_ver_ls = ((info.product_version[2] as u32) << 16) | (info.product_version[3] as u32);
    let fixed_fields: [u32; 13] = [
        0xFEEF_04BD, // dwSignature
        0x0001_0000, // dwStrucVersion
        file_ver_ms, // dwFileVersionMS
        file_ver_ls, // dwFileVersionLS
        prod_ver_ms, // dwProductVersionMS
        prod_ver_ls, // dwProductVersionLS
        0x0000_003F, // dwFileFlagsMask (VS_FFI_FILEFLAGSMASK)
        0x0000_0000, // dwFileFlags
        0x0004_0004, // dwFileOS (VOS_NT_WINDOWS32)
        0x0000_0001, // dwFileType (VFT_APP)
        0x0000_0000, // dwFileSubtype
        0x0000_0000, // dwFileDateMS
        0x0000_0000, // dwFileDateLS
    ];
    for field in fixed_fields {
        out.extend_from_slice(&field.to_le_bytes());
    }
    pad4(&mut out);

    let mut pairs: Vec<(&str, &str)> = vec![
        ("CompanyName", info.company_name.as_str()),
        ("FileDescription", info.file_description.as_str()),
        ("FileVersion", info.file_version_str.as_str()),
        ("ProductName", info.product_name.as_str()),
        ("ProductVersion", info.product_version_str.as_str()),
    ];
    if let Some(internal) = info.internal_name.as_deref() {
        pairs.push(("InternalName", internal));
    }
    if let Some(orig) = info.original_filename.as_deref() {
        pairs.push(("OriginalFilename", orig));
    }
    if let Some(copy) = info.legal_copyright.as_deref() {
        pairs.push(("LegalCopyright", copy));
    }

    out.extend_from_slice(&encode_string_file_info(&pairs)?);
    pad4(&mut out);
    out.extend_from_slice(&encode_var_file_info()?);

    let total_len = u16::try_from(out.len()).context("VS_VERSION_INFO exceeds 64 KiB")?;
    out[0..2].copy_from_slice(&total_len.to_le_bytes());
    Ok(out)
}

// ---------------------------------------------------------------------------
// PE32+ Header & Section Parsing
// ---------------------------------------------------------------------------

#[derive(Debug, Clone)]
struct PeSection {
    header_offset: usize,
    name: [u8; 8],
    virtual_size: u32,
    virtual_address: u32,
    size_of_raw_data: u32,
    pointer_to_raw_data: u32,
}

impl PeSection {
    fn rva_to_file_offset(&self, rva: u32) -> Option<usize> {
        let span = self.virtual_size.max(self.size_of_raw_data);
        let end = self.virtual_address.checked_add(span)?;
        if rva < self.virtual_address || rva >= end {
            return None;
        }
        let delta = rva - self.virtual_address;
        if delta >= self.size_of_raw_data {
            return None;
        }
        (self.pointer_to_raw_data as usize).checked_add(delta as usize)
    }
}

#[derive(Debug, Clone)]
struct ParsedPe {
    coff_offset: usize,
    opt_offset: usize,
    sec_table_offset: usize,
    machine: u16,
    section_alignment: u32,
    file_alignment: u32,
    size_of_image: u32,
    size_of_headers: u32,
    checksum_offset: usize,
    stored_checksum: u32,
    subsystem_offset: usize,
    subsystem: PeSubsystem,
    num_data_dirs: u32,
    data_dirs_offset: usize,
    resource_rva: u32,
    resource_size: u32,
    sections: Vec<PeSection>,
}

impl ParsedPe {
    fn parse(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < 0x40 {
            bail!(
                "file too small to be a PE executable ({} bytes)",
                bytes.len()
            );
        }
        if &bytes[0..2] != b"MZ" {
            bail!("missing DOS 'MZ' header");
        }
        let pe_offset = read_u32_le(bytes, 0x3C)? as usize;
        let coff_offset = pe_offset
            .checked_add(4)
            .ok_or_else(|| anyhow!("PE offset overflow"))?;
        let opt_offset = coff_offset
            .checked_add(20)
            .ok_or_else(|| anyhow!("COFF header overflow"))?;
        if opt_offset > bytes.len() {
            bail!("PE header at 0x{pe_offset:x} is out of bounds");
        }
        if &bytes[pe_offset..coff_offset] != b"PE\0\0" {
            bail!("missing 'PE\\0\\0' signature at 0x{pe_offset:x}");
        }

        let machine = read_u16_le(bytes, coff_offset)?;
        let num_sections = read_u16_le(bytes, coff_offset + 2)?;
        let size_of_optional_header = read_u16_le(bytes, coff_offset + 16)?;
        if (size_of_optional_header as usize) < 112 {
            bail!("optional header too small ({size_of_optional_header} bytes)");
        }
        let sec_table_offset = opt_offset
            .checked_add(size_of_optional_header as usize)
            .ok_or_else(|| anyhow!("section table offset overflow"))?;
        let sec_table_end = sec_table_offset
            .checked_add((num_sections as usize) * SECTION_HEADER_SIZE)
            .ok_or_else(|| anyhow!("section table size overflow"))?;
        if sec_table_end > bytes.len() {
            bail!("PE section table extends beyond end of file");
        }

        let magic = read_u16_le(bytes, opt_offset)?;
        if magic != PE32_PLUS_MAGIC {
            bail!(
                "unsupported PE optional header magic 0x{magic:04x} (only PE32+ / 64-bit 0x020B is supported)"
            );
        }

        let section_alignment = read_u32_le(bytes, opt_offset + 32)?;
        let file_alignment = read_u32_le(bytes, opt_offset + 36)?;
        if section_alignment == 0
            || file_alignment == 0
            || !section_alignment.is_power_of_two()
            || !file_alignment.is_power_of_two()
            || section_alignment < file_alignment
        {
            bail!(
                "invalid PE alignments (section_alignment=0x{section_alignment:x}, file_alignment=0x{file_alignment:x})"
            );
        }

        let size_of_image = read_u32_le(bytes, opt_offset + 56)?;
        let size_of_headers = read_u32_le(bytes, opt_offset + 60)?;
        let checksum_offset = opt_offset + 64;
        let stored_checksum = read_u32_le(bytes, checksum_offset)?;
        let subsystem_offset = opt_offset + 68;
        let subsystem = PeSubsystem::from_u16(read_u16_le(bytes, subsystem_offset)?);
        let num_data_dirs = read_u32_le(bytes, opt_offset + 108)?;
        let data_dirs_offset = opt_offset + 112;

        let dirs_bytes = (num_data_dirs as usize)
            .checked_mul(8)
            .ok_or_else(|| anyhow!("data directory table overflow"))?;
        if 112usize
            .checked_add(dirs_bytes)
            .is_none_or(|n| n > size_of_optional_header as usize)
        {
            bail!("PE data directories exceed SizeOfOptionalHeader");
        }

        let (resource_rva, resource_size) =
            if (num_data_dirs as usize) > IMAGE_DIRECTORY_ENTRY_RESOURCE {
                let off = data_dirs_offset + IMAGE_DIRECTORY_ENTRY_RESOURCE * 8;
                (read_u32_le(bytes, off)?, read_u32_le(bytes, off + 4)?)
            } else {
                (0, 0)
            };

        let mut sections = Vec::with_capacity(num_sections as usize);
        for i in 0..(num_sections as usize) {
            let off = sec_table_offset + i * SECTION_HEADER_SIZE;
            let mut name = [0u8; 8];
            name.copy_from_slice(&bytes[off..off + 8]);
            sections.push(PeSection {
                header_offset: off,
                name,
                virtual_size: read_u32_le(bytes, off + 8)?,
                virtual_address: read_u32_le(bytes, off + 12)?,
                size_of_raw_data: read_u32_le(bytes, off + 16)?,
                pointer_to_raw_data: read_u32_le(bytes, off + 20)?,
            });
        }

        Ok(Self {
            coff_offset,
            opt_offset,
            sec_table_offset,
            machine,
            section_alignment,
            file_alignment,
            size_of_image,
            size_of_headers,
            checksum_offset,
            stored_checksum,
            subsystem_offset,
            subsystem,
            num_data_dirs,
            data_dirs_offset,
            resource_rva,
            resource_size,
            sections,
        })
    }

    fn find_section_for_rva(&self, rva: u32) -> Option<(usize, &PeSection)> {
        self.sections
            .iter()
            .enumerate()
            .find(|(_, sec)| sec.rva_to_file_offset(rva).is_some())
    }
}

/// Computes the standard Windows PE checksum (`CheckSumMappedFile` algorithm), skipping the 4-byte
/// `OptionalHeader.CheckSum` field at `checksum_offset`.
pub fn compute_pe_checksum(bytes: &[u8], checksum_offset: usize) -> u32 {
    let mut sum: u64 = 0;
    let mut i = 0usize;
    while i < bytes.len() {
        let b0 = if (checksum_offset..checksum_offset + 4).contains(&i) {
            0u8
        } else {
            bytes[i]
        };
        let b1 = if i + 1 < bytes.len() {
            if (checksum_offset..checksum_offset + 4).contains(&(i + 1)) {
                0u8
            } else {
                bytes[i + 1]
            }
        } else {
            0u8
        };
        sum += u16::from_le_bytes([b0, b1]) as u64;
        sum = (sum & 0xFFFF) + (sum >> 16);
        i += 2;
    }
    sum = (sum & 0xFFFF) + (sum >> 16);
    (sum as u32).wrapping_add(bytes.len() as u32)
}

/// Inspects a PE32+ executable header, subsystem, resource directory, and checksum.
pub fn inspect_pe(bytes: &[u8]) -> Result<PeInfo> {
    let parsed = ParsedPe::parse(bytes)?;
    let computed_checksum = compute_pe_checksum(bytes, parsed.checksum_offset);
    Ok(PeInfo {
        machine: parsed.machine,
        subsystem: parsed.subsystem,
        section_count: parsed.sections.len() as u16,
        section_alignment: parsed.section_alignment,
        file_alignment: parsed.file_alignment,
        size_of_image: parsed.size_of_image,
        size_of_headers: parsed.size_of_headers,
        resource_dir_rva: parsed.resource_rva,
        resource_dir_size: parsed.resource_size,
        stored_checksum: parsed.stored_checksum,
        computed_checksum,
    })
}

/// Updates `OptionalHeader.Subsystem` in-place, clears any invalidated Authenticode security
/// directory entry, and recomputes the PE checksum.
pub fn set_pe_subsystem(bytes: &mut [u8], subsystem: PeSubsystem) -> Result<()> {
    let parsed = ParsedPe::parse(bytes)?;
    bytes[parsed.subsystem_offset..parsed.subsystem_offset + 2]
        .copy_from_slice(&subsystem.to_u16().to_le_bytes());
    if (parsed.num_data_dirs as usize) > IMAGE_DIRECTORY_ENTRY_SECURITY {
        let sec_dir_off = parsed.data_dirs_offset + IMAGE_DIRECTORY_ENTRY_SECURITY * 8;
        bytes[sec_dir_off..sec_dir_off + 8].fill(0);
    }
    let checksum = compute_pe_checksum(bytes, parsed.checksum_offset);
    bytes[parsed.checksum_offset..parsed.checksum_offset + 4]
        .copy_from_slice(&checksum.to_le_bytes());
    Ok(())
}

// ---------------------------------------------------------------------------
// 3-Level PE Resource Tree (Type -> Name/ID -> Language -> Leaf Data)
// ---------------------------------------------------------------------------

/// Key at any level of a PE `.rsrc` resource directory.
///
/// Ordering follows Microsoft's PE/COFF resource directory invariant: named entries come first
/// (sorted case-insensitively by UTF-16 code units), followed by integer ID entries sorted in
/// ascending numeric order.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ResourceKey {
    Name(String),
    Id(u32),
}

impl Ord for ResourceKey {
    fn cmp(&self, other: &Self) -> std::cmp::Ordering {
        match (self, other) {
            (Self::Name(a), Self::Name(b)) => a
                .to_uppercase()
                .encode_utf16()
                .cmp(b.to_uppercase().encode_utf16())
                .then_with(|| a.cmp(b)),
            (Self::Name(_), Self::Id(_)) => std::cmp::Ordering::Less,
            (Self::Id(_), Self::Name(_)) => std::cmp::Ordering::Greater,
            (Self::Id(a), Self::Id(b)) => a.cmp(b),
        }
    }
}

impl PartialOrd for ResourceKey {
    fn partial_cmp(&self, other: &Self) -> Option<std::cmp::Ordering> {
        Some(self.cmp(other))
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ResourceLeaf {
    pub code_page: u32,
    pub data: Vec<u8>,
}

/// Complete 3-level resource tree: `Type -> Name/ID -> Language -> Data`.
pub type ResourceTree =
    BTreeMap<ResourceKey, BTreeMap<ResourceKey, BTreeMap<ResourceKey, ResourceLeaf>>>;

/// Extracts the existing 3-level resource tree from a PE32+ executable (empty if no `.rsrc`).
pub fn parse_pe_resources(bytes: &[u8]) -> Result<ResourceTree> {
    let parsed = ParsedPe::parse(bytes)?;
    if parsed.resource_rva == 0 || parsed.resource_size == 0 {
        return Ok(ResourceTree::new());
    }
    let (_, sec) = parsed
        .find_section_for_rva(parsed.resource_rva)
        .ok_or_else(|| {
            anyhow!(
                "PE resource directory RVA 0x{:x} does not map to any section",
                parsed.resource_rva
            )
        })?;
    let rsrc_file_off = sec
        .rva_to_file_offset(parsed.resource_rva)
        .ok_or_else(|| anyhow!("resource directory RVA outside raw section data"))?;
    let max_avail = bytes.len().saturating_sub(rsrc_file_off);
    let rsrc_len = (parsed.resource_size as usize).min(max_avail);
    let rsrc_slice = &bytes[rsrc_file_off..rsrc_file_off + rsrc_len];

    let mut tree = ResourceTree::new();
    let level1 = read_resource_dir_entries(rsrc_slice, 0)?;
    for (type_key, type_val, type_is_dir) in level1 {
        if !type_is_dir {
            bail!("malformed PE .rsrc: level-1 entry is a data leaf instead of a directory");
        }
        let level2 = read_resource_dir_entries(rsrc_slice, type_val)?;
        let type_map = tree.entry(type_key).or_default();
        for (name_key, name_val, name_is_dir) in level2 {
            if !name_is_dir {
                bail!("malformed PE .rsrc: level-2 entry is a data leaf instead of a directory");
            }
            let level3 = read_resource_dir_entries(rsrc_slice, name_val)?;
            let name_map = type_map.entry(name_key).or_default();
            for (lang_key, data_entry_off, lang_is_dir) in level3 {
                if lang_is_dir {
                    bail!("malformed PE .rsrc: level-3 entry is a subdirectory (depth > 3)");
                }
                let data_entry_end = data_entry_off
                    .checked_add(16)
                    .ok_or_else(|| anyhow!("resource data entry offset overflow"))?;
                if data_entry_end > rsrc_slice.len() {
                    bail!("resource data entry at 0x{data_entry_off:x} out of bounds");
                }
                let data_rva = read_u32_le(rsrc_slice, data_entry_off)?;
                let data_size = read_u32_le(rsrc_slice, data_entry_off + 4)? as usize;
                let code_page = read_u32_le(rsrc_slice, data_entry_off + 8)?;

                let (_, data_sec) = parsed.find_section_for_rva(data_rva).ok_or_else(|| {
                    anyhow!("resource leaf RVA 0x{data_rva:x} does not map to any section")
                })?;
                let data_off = data_sec
                    .rva_to_file_offset(data_rva)
                    .ok_or_else(|| anyhow!("resource leaf RVA 0x{data_rva:x} outside raw data"))?;
                let data_end = data_off
                    .checked_add(data_size)
                    .ok_or_else(|| anyhow!("resource leaf size overflow"))?;
                if data_end > bytes.len() {
                    bail!("resource leaf payload at RVA 0x{data_rva:x} truncated");
                }
                name_map.insert(
                    lang_key,
                    ResourceLeaf {
                        code_page,
                        data: bytes[data_off..data_end].to_vec(),
                    },
                );
            }
        }
    }
    Ok(tree)
}

fn read_resource_dir_entries(
    rsrc: &[u8],
    dir_offset: usize,
) -> Result<Vec<(ResourceKey, usize, bool)>> {
    let header_end = dir_offset
        .checked_add(16)
        .ok_or_else(|| anyhow!("resource directory header overflow"))?;
    if header_end > rsrc.len() {
        bail!("resource directory header at 0x{dir_offset:x} out of bounds");
    }
    let num_named = read_u16_le(rsrc, dir_offset + 12)? as usize;
    let num_id = read_u16_le(rsrc, dir_offset + 14)? as usize;
    let total = num_named
        .checked_add(num_id)
        .ok_or_else(|| anyhow!("resource directory entry count overflow"))?;
    let entries_end = header_end
        .checked_add(total.checked_mul(8).ok_or_else(|| anyhow!("overflow"))?)
        .ok_or_else(|| anyhow!("overflow"))?;
    if entries_end > rsrc.len() {
        bail!("resource directory entries at 0x{dir_offset:x} out of bounds");
    }

    let mut out = Vec::with_capacity(total);
    for i in 0..total {
        let entry_off = header_end + i * 8;
        let name_or_id = read_u32_le(rsrc, entry_off)?;
        let offset_to_data = read_u32_le(rsrc, entry_off + 4)?;
        let key = if (name_or_id & 0x8000_0000) != 0 {
            let str_off = (name_or_id & 0x7FFF_FFFF) as usize;
            let len_end = str_off
                .checked_add(2)
                .ok_or_else(|| anyhow!("resource string offset overflow"))?;
            if len_end > rsrc.len() {
                bail!("resource string at 0x{str_off:x} out of bounds");
            }
            let char_len = read_u16_le(rsrc, str_off)? as usize;
            let byte_len = char_len
                .checked_mul(2)
                .ok_or_else(|| anyhow!("resource string length overflow"))?;
            let str_end = len_end
                .checked_add(byte_len)
                .ok_or_else(|| anyhow!("resource string end overflow"))?;
            if str_end > rsrc.len() {
                bail!("resource string data at 0x{str_off:x} out of bounds");
            }
            let units: Vec<u16> = (0..char_len)
                .map(|j| u16::from_le_bytes([rsrc[len_end + j * 2], rsrc[len_end + j * 2 + 1]]))
                .collect();
            ResourceKey::Name(String::from_utf16_lossy(&units))
        } else {
            ResourceKey::Id(name_or_id)
        };
        let is_dir = (offset_to_data & 0x8000_0000) != 0;
        let target_off = (offset_to_data & 0x7FFF_FFFF) as usize;
        out.push((key, target_off, is_dir));
    }
    Ok(out)
}

/// Serializes a 3-level [`ResourceTree`] into a complete `.rsrc` section image targeted at
/// virtual address `section_rva`.
fn serialize_resource_tree(tree: &ResourceTree, section_rva: u32) -> Result<Vec<u8>> {
    // 1. Pre-compute deterministic section-relative layout offsets:
    //    [Dir Tables] -> [Data Entries] -> [UTF-16 Strings] -> [Leaf Blobs]
    let mut dir_cursor = 16 + tree.len() * 8;
    let mut type_dir_offsets: Vec<usize> = Vec::with_capacity(tree.len());
    let mut name_dir_offsets: Vec<Vec<usize>> = Vec::with_capacity(tree.len());
    let mut total_leaves = 0usize;

    for type_map in tree.values() {
        type_dir_offsets.push(dir_cursor);
        dir_cursor += 16 + type_map.len() * 8;
        let mut inner = Vec::with_capacity(type_map.len());
        for name_map in type_map.values() {
            inner.push(0); // placeholder filled below
            total_leaves += name_map.len();
        }
        name_dir_offsets.push(inner);
    }
    for (ti, type_map) in tree.values().enumerate() {
        for (ni, name_map) in type_map.values().enumerate() {
            name_dir_offsets[ti][ni] = dir_cursor;
            dir_cursor += 16 + name_map.len() * 8;
        }
    }

    let data_entries_start = align_up_usize(dir_cursor, 4);
    let strings_start = data_entries_start + total_leaves * 16;

    // Collect unique named keys into the string table.
    let mut string_offsets: BTreeMap<String, usize> = BTreeMap::new();
    let mut string_bytes: Vec<u8> = Vec::new();
    // Pre-intern all names in deterministic traversal order so `strings_end` is finalized.
    {
        let mut intern_key = |key: &ResourceKey| -> Result<()> {
            if let ResourceKey::Name(name) = key
                && !string_offsets.contains_key(name)
            {
                if !string_bytes.len().is_multiple_of(2) {
                    string_bytes.push(0);
                }
                let off = strings_start + string_bytes.len();
                let units: Vec<u16> = name.encode_utf16().collect();
                let len_u16 =
                    u16::try_from(units.len()).context("resource name exceeds u16 length")?;
                string_bytes.extend_from_slice(&len_u16.to_le_bytes());
                for u in units {
                    string_bytes.extend_from_slice(&u.to_le_bytes());
                }
                string_offsets.insert(name.clone(), off);
            }
            Ok(())
        };
        for (tk, type_map) in tree {
            intern_key(tk)?;
            for (nk, name_map) in type_map {
                intern_key(nk)?;
                for lk in name_map.keys() {
                    intern_key(lk)?;
                }
            }
        }
    }

    let lookup_key = |key: &ResourceKey| -> Result<u32> {
        match key {
            ResourceKey::Id(id) => Ok(*id),
            ResourceKey::Name(name) => {
                let off = *string_offsets
                    .get(name)
                    .ok_or_else(|| anyhow!("missing interned resource name '{name}'"))?;
                let off_u32 = u32::try_from(off).context("resource string offset overflow")?;
                Ok(0x8000_0000 | off_u32)
            }
        }
    };

    let blobs_start = align_up_usize(strings_start + string_bytes.len(), 4);

    // Emit everything into one buffer.
    let mut out = Vec::with_capacity(blobs_start);

    // Helper to write a directory header + entries.
    let write_dir_header = |buf: &mut Vec<u8>, named: usize, id: usize| -> Result<()> {
        buf.extend_from_slice(&0u32.to_le_bytes()); // Characteristics
        buf.extend_from_slice(&0u32.to_le_bytes()); // TimeDateStamp
        buf.extend_from_slice(&0u16.to_le_bytes()); // MajorVersion
        buf.extend_from_slice(&0u16.to_le_bytes()); // MinorVersion
        buf.extend_from_slice(&u16::try_from(named)?.to_le_bytes());
        buf.extend_from_slice(&u16::try_from(id)?.to_le_bytes());
        Ok(())
    };

    // Level 1: Root (Types)
    let root_named = tree
        .keys()
        .filter(|k| matches!(k, ResourceKey::Name(_)))
        .count();
    write_dir_header(&mut out, root_named, tree.len() - root_named)?;
    for (ti, tk) in tree.keys().enumerate() {
        let name_or_id = lookup_key(tk)?;
        let sub_off = 0x8000_0000 | u32::try_from(type_dir_offsets[ti])?;
        out.extend_from_slice(&name_or_id.to_le_bytes());
        out.extend_from_slice(&sub_off.to_le_bytes());
    }

    // Level 2: Names/IDs under each Type
    for (ti, type_map) in tree.values().enumerate() {
        debug_assert_eq!(out.len(), type_dir_offsets[ti]);
        let named = type_map
            .keys()
            .filter(|k| matches!(k, ResourceKey::Name(_)))
            .count();
        write_dir_header(&mut out, named, type_map.len() - named)?;
        for (ni, nk) in type_map.keys().enumerate() {
            let name_or_id = lookup_key(nk)?;
            let sub_off = 0x8000_0000 | u32::try_from(name_dir_offsets[ti][ni])?;
            out.extend_from_slice(&name_or_id.to_le_bytes());
            out.extend_from_slice(&sub_off.to_le_bytes());
        }
    }

    // Level 3: Languages under each Name/ID -> points to IMAGE_RESOURCE_DATA_ENTRY
    let mut leaf_index = 0usize;
    let mut leaves: Vec<&ResourceLeaf> = Vec::with_capacity(total_leaves);
    for (ti, type_map) in tree.values().enumerate() {
        for (ni, name_map) in type_map.values().enumerate() {
            debug_assert_eq!(out.len(), name_dir_offsets[ti][ni]);
            let named = name_map
                .keys()
                .filter(|k| matches!(k, ResourceKey::Name(_)))
                .count();
            write_dir_header(&mut out, named, name_map.len() - named)?;
            for (lk, leaf) in name_map {
                let name_or_id = lookup_key(lk)?;
                let data_entry_off = u32::try_from(data_entries_start + leaf_index * 16)?;
                out.extend_from_slice(&name_or_id.to_le_bytes());
                out.extend_from_slice(&data_entry_off.to_le_bytes());
                leaves.push(leaf);
                leaf_index += 1;
            }
        }
    }

    // Pad to data_entries_start
    out.resize(data_entries_start, 0);

    // Emit IMAGE_RESOURCE_DATA_ENTRY structs and track leaf offsets.
    let mut blob_cursor = blobs_start;
    for leaf in &leaves {
        let leaf_rva = section_rva
            .checked_add(u32::try_from(blob_cursor).context("resource blob offset overflow")?)
            .context("resource leaf RVA overflow")?;
        let leaf_size = u32::try_from(leaf.data.len()).context("resource leaf size overflow")?;
        out.extend_from_slice(&leaf_rva.to_le_bytes());
        out.extend_from_slice(&leaf_size.to_le_bytes());
        out.extend_from_slice(&leaf.code_page.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes()); // Reserved
        blob_cursor = align_up_usize(blob_cursor + leaf.data.len(), 4);
    }

    debug_assert_eq!(out.len(), strings_start);
    out.extend_from_slice(&string_bytes);
    out.resize(blobs_start, 0);

    // Emit leaf blobs (4-byte aligned).
    for leaf in &leaves {
        out.extend_from_slice(&leaf.data);
        pad4(&mut out);
    }

    Ok(out)
}

// ---------------------------------------------------------------------------
// PE32+ Resource Injection & Invariant Validation
// ---------------------------------------------------------------------------

/// Patches a Windows PE32+ executable with icon resources (`RT_ICON` / `RT_GROUP_ICON`),
/// version info (`RT_VERSION` / `VS_VERSION_INFO`), and/or subsystem override.
///
/// Existing unrelated resources (such as `RT_MANIFEST`) are preserved cleanly.
pub fn patch_pe_resources(pe_bytes: &[u8], options: &PePatchOptions) -> Result<Vec<u8>> {
    let parsed = ParsedPe::parse(pe_bytes)?;
    let mut out = pe_bytes.to_vec();

    // Update subsystem first if requested.
    if let Some(sub) = options.subsystem {
        out[parsed.subsystem_offset..parsed.subsystem_offset + 2]
            .copy_from_slice(&sub.to_u16().to_le_bytes());
    }

    let modifying_resources = options.ico_bytes.is_some() || options.version_info.is_some();
    let modified = modifying_resources || options.subsystem.is_some();

    // Clear any existing Authenticode security directory whenever the PE image is modified.
    if modified {
        clear_authenticode_directory(&mut out, &parsed)?;
    }

    if modifying_resources {
        if (parsed.num_data_dirs as usize) <= IMAGE_DIRECTORY_ENTRY_RESOURCE {
            bail!(
                "PE optional header has only {} data directories; cannot write resource table",
                parsed.num_data_dirs
            );
        }

        // Parse and merge existing resources so RT_MANIFEST etc. survive intact.
        let mut tree = parse_pe_resources(&out)?;

        if let Some(ico_bytes) = options.ico_bytes.as_deref() {
            let entries = parse_ico(ico_bytes).context("parsing .ico for PE injection")?;
            let group_payload = build_group_icon_payload(&entries, 1)?;

            let mut icon_map = BTreeMap::new();
            for (idx, entry) in entries.iter().enumerate() {
                let id = u32::try_from(idx + 1).context("icon resource ID overflow")?;
                let mut langs = BTreeMap::new();
                langs.insert(
                    ResourceKey::Id(LANG_EN_US),
                    ResourceLeaf {
                        code_page: 0,
                        data: entry.png_data.clone(),
                    },
                );
                icon_map.insert(ResourceKey::Id(id), langs);
            }
            tree.insert(ResourceKey::Id(RT_ICON), icon_map);

            let mut group_langs = BTreeMap::new();
            group_langs.insert(
                ResourceKey::Id(LANG_EN_US),
                ResourceLeaf {
                    code_page: 0,
                    data: group_payload,
                },
            );
            let mut group_map = BTreeMap::new();
            group_map.insert(ResourceKey::Id(1), group_langs);
            tree.insert(ResourceKey::Id(RT_GROUP_ICON), group_map);
        }

        if let Some(ver) = options.version_info.as_ref() {
            let ver_payload = build_version_info_resource(ver)?;
            let mut ver_langs = BTreeMap::new();
            ver_langs.insert(
                ResourceKey::Id(LANG_EN_US),
                ResourceLeaf {
                    code_page: 0,
                    data: ver_payload,
                },
            );
            let mut ver_map = BTreeMap::new();
            ver_map.insert(ResourceKey::Id(1), ver_langs);
            tree.insert(ResourceKey::Id(RT_VERSION), ver_map);
        }

        write_resource_section(&mut out, &parsed, &tree)?;
    }

    // Recompute PE checksum after all edits.
    let final_checksum = compute_pe_checksum(&out, parsed.checksum_offset);
    out[parsed.checksum_offset..parsed.checksum_offset + 4]
        .copy_from_slice(&final_checksum.to_le_bytes());

    validate_pe_invariants(&out)?;
    Ok(out)
}

/// Clears `DataDirectory[IMAGE_DIRECTORY_ENTRY_SECURITY]` and safely trims the trailing
/// Authenticode certificate blob if it lies strictly past all section raw data at EOF.
fn clear_authenticode_directory(out: &mut Vec<u8>, parsed: &ParsedPe) -> Result<()> {
    if (parsed.num_data_dirs as usize) <= IMAGE_DIRECTORY_ENTRY_SECURITY {
        return Ok(());
    }
    let sec_dir_off = parsed.data_dirs_offset + IMAGE_DIRECTORY_ENTRY_SECURITY * 8;
    let cert_off = read_u32_le(out, sec_dir_off)? as usize;
    let cert_size = read_u32_le(out, sec_dir_off + 4)? as usize;
    if cert_off != 0 && cert_size != 0 {
        out[sec_dir_off..sec_dir_off + 8].fill(0);
        let max_section_raw_end = parsed
            .sections
            .iter()
            .filter_map(|s| {
                (s.pointer_to_raw_data as usize).checked_add(s.size_of_raw_data as usize)
            })
            .max()
            .unwrap_or(parsed.size_of_headers as usize);
        if cert_off >= max_section_raw_end && cert_off.checked_add(cert_size) == Some(out.len()) {
            out.truncate(cert_off);
        }
    }
    Ok(())
}

/// Returns `true` if any PE data directory other than `RESOURCE` (and file-offset `SECURITY`)
/// points into `sec`, meaning `sec` is shared and must not be overwritten in place.
fn section_has_other_data_directories(bytes: &[u8], parsed: &ParsedPe, sec: &PeSection) -> bool {
    for idx in 0..(parsed.num_data_dirs as usize) {
        if idx == IMAGE_DIRECTORY_ENTRY_RESOURCE || idx == IMAGE_DIRECTORY_ENTRY_SECURITY {
            continue;
        }
        let off = parsed.data_dirs_offset + idx * 8;
        let Ok(rva) = read_u32_le(bytes, off) else {
            continue;
        };
        let Ok(size) = read_u32_le(bytes, off + 4) else {
            continue;
        };
        if rva != 0 && size != 0 && sec.rva_to_file_offset(rva).is_some() {
            return true;
        }
    }
    false
}

fn write_resource_section(out: &mut Vec<u8>, parsed: &ParsedPe, tree: &ResourceTree) -> Result<()> {
    let sec_align = parsed.section_alignment;
    let file_align = parsed.file_alignment;

    // Check if an existing resource section can be updated in place.
    let existing_rsrc_idx = if parsed.resource_rva != 0 {
        parsed
            .find_section_for_rva(parsed.resource_rva)
            .map(|(idx, _)| idx)
    } else {
        None
    };

    // Case 1: Dedicated `.rsrc` section starting at `resource_rva` with no unrelated data
    // directories sharing it.
    if let Some(idx) = existing_rsrc_idx {
        let sec = &parsed.sections[idx];
        let is_last_section = idx + 1 == parsed.sections.len();
        let raw_end = (sec.pointer_to_raw_data as usize)
            .checked_add(sec.size_of_raw_data as usize)
            .ok_or_else(|| anyhow!("section raw range overflow"))?;
        let is_dedicated_rsrc = &sec.name == b".rsrc\0\0\0"
            && sec.virtual_address == parsed.resource_rva
            && !section_has_other_data_directories(out, parsed, sec);
        let is_highest_va = parsed
            .sections
            .iter()
            .enumerate()
            .all(|(i, s)| i == idx || s.virtual_address < sec.virtual_address);

        if is_dedicated_rsrc {
            let new_rsrc = serialize_resource_tree(tree, sec.virtual_address)?;
            let new_virtual_size =
                u32::try_from(new_rsrc.len()).context("resource section exceeds u32")?;
            let new_raw_size = align_up_u32(new_virtual_size, file_align)?;

            // Case 1a: Fits within existing raw & virtual allocation (works even if not last!).
            let existing_va_span =
                align_up_u32(sec.virtual_size.max(sec.size_of_raw_data), sec_align)?;
            let new_va_span = align_up_u32(new_virtual_size, sec_align)?;
            if new_raw_size <= sec.size_of_raw_data && new_va_span <= existing_va_span {
                let start = sec.pointer_to_raw_data as usize;
                let end = start + sec.size_of_raw_data as usize;
                if end > out.len() {
                    bail!("existing .rsrc section raw data exceeds file length");
                }
                out[start..start + new_rsrc.len()].copy_from_slice(&new_rsrc);
                out[start + new_rsrc.len()..end].fill(0);
                write_u32_le(out, sec.header_offset + 8, new_virtual_size);
                update_resource_data_dir(out, parsed, sec.virtual_address, new_virtual_size);
                return Ok(());
            }

            // Case 1b: Last section at EOF -> grow/shrink in place cleanly.
            if is_last_section && is_highest_va && raw_end == out.len() {
                let start = sec.pointer_to_raw_data as usize;
                out.truncate(start);
                out.extend_from_slice(&new_rsrc);
                out.resize(start + new_raw_size as usize, 0);

                write_u32_le(out, sec.header_offset + 8, new_virtual_size);
                write_u32_le(out, sec.header_offset + 16, new_raw_size);

                let new_size_of_image = align_up_u32(
                    sec.virtual_address
                        .checked_add(new_virtual_size)
                        .ok_or_else(|| anyhow!("SizeOfImage overflow"))?,
                    sec_align,
                )?;
                write_u32_le(out, parsed.opt_offset + 56, new_size_of_image);
                update_size_of_initialized_data(out, parsed, sec.size_of_raw_data, new_raw_size);
                update_resource_data_dir(out, parsed, sec.virtual_address, new_virtual_size);
                return Ok(());
            }
        }
    }

    // Case 2: Append a brand-new `.rsrc` section at the end of the PE file.
    let new_sec_header_off = parsed
        .sec_table_offset
        .checked_add(parsed.sections.len() * SECTION_HEADER_SIZE)
        .ok_or_else(|| anyhow!("section table offset overflow"))?;
    let new_sec_header_end = new_sec_header_off
        .checked_add(SECTION_HEADER_SIZE)
        .ok_or_else(|| anyhow!("section header end overflow"))?;
    let first_raw_offset = parsed
        .sections
        .iter()
        .filter(|s| s.pointer_to_raw_data > 0)
        .map(|s| s.pointer_to_raw_data as usize)
        .min()
        .unwrap_or(parsed.size_of_headers as usize);
    let header_limit = (parsed.size_of_headers as usize).min(first_raw_offset);
    if new_sec_header_end > header_limit {
        bail!(
            "PE header has insufficient space to append a .rsrc section header \
             (need end=0x{new_sec_header_end:x}, limit=0x{header_limit:x})"
        );
    }
    if !out[new_sec_header_off..new_sec_header_end]
        .iter()
        .all(|&b| b == 0)
    {
        bail!(
            "PE header slack at 0x{new_sec_header_off:x}..0x{new_sec_header_end:x} is non-zero; \
             refusing to overwrite header-resident data with a new .rsrc section header"
        );
    }

    // Rename any superseded `.rsrc` section to `.orsrc` so section names remain unambiguous.
    if let Some(old_idx) = existing_rsrc_idx {
        let old = &parsed.sections[old_idx];
        if &old.name == b".rsrc\0\0\0" {
            out[old.header_offset..old.header_offset + 8].copy_from_slice(b".orsrc\0\0");
        }
    }

    let max_va_end = parsed
        .sections
        .iter()
        .try_fold(parsed.size_of_headers, |acc, s| {
            let span = s.virtual_size.max(s.size_of_raw_data);
            let end = s
                .virtual_address
                .checked_add(span)
                .ok_or_else(|| anyhow!("section VA overflow"))?;
            Ok::<u32, anyhow::Error>(acc.max(end))
        })?;
    let new_va = align_up_u32(max_va_end, sec_align)?;

    let new_rsrc = serialize_resource_tree(tree, new_va)?;
    let new_virtual_size = u32::try_from(new_rsrc.len()).context("resource section exceeds u32")?;
    let new_raw_size = align_up_u32(new_virtual_size, file_align)?;

    let raw_pos = align_up_usize(out.len(), file_align as usize);
    let new_raw_ptr = u32::try_from(raw_pos).context("PE file size exceeds u32")?;
    out.resize(raw_pos, 0);
    out.extend_from_slice(&new_rsrc);
    out.resize(raw_pos + new_raw_size as usize, 0);

    // Write the 40-byte IMAGE_SECTION_HEADER for `.rsrc`.
    let mut header = [0u8; SECTION_HEADER_SIZE];
    header[0..8].copy_from_slice(b".rsrc\0\0\0");
    header[8..12].copy_from_slice(&new_virtual_size.to_le_bytes());
    header[12..16].copy_from_slice(&new_va.to_le_bytes());
    header[16..20].copy_from_slice(&new_raw_size.to_le_bytes());
    header[20..24].copy_from_slice(&new_raw_ptr.to_le_bytes());
    let chars = IMAGE_SCN_CNT_INITIALIZED_DATA | IMAGE_SCN_MEM_READ;
    header[36..40].copy_from_slice(&chars.to_le_bytes());
    out[new_sec_header_off..new_sec_header_end].copy_from_slice(&header);

    // Update COFF NumberOfSections, OptionalHeader.SizeOfImage, SizeOfInitializedData, and DataDirectory[2].
    let new_num_sections =
        u16::try_from(parsed.sections.len() + 1).context("PE section count exceeds u16")?;
    out[parsed.coff_offset + 2..parsed.coff_offset + 4]
        .copy_from_slice(&new_num_sections.to_le_bytes());

    let new_size_of_image = align_up_u32(
        new_va
            .checked_add(new_virtual_size)
            .ok_or_else(|| anyhow!("SizeOfImage overflow"))?,
        sec_align,
    )?;
    write_u32_le(out, parsed.opt_offset + 56, new_size_of_image);
    update_size_of_initialized_data(out, parsed, 0, new_raw_size);
    update_resource_data_dir(out, parsed, new_va, new_virtual_size);

    Ok(())
}

fn update_resource_data_dir(out: &mut [u8], parsed: &ParsedPe, rva: u32, size: u32) {
    let dir_off = parsed.data_dirs_offset + IMAGE_DIRECTORY_ENTRY_RESOURCE * 8;
    write_u32_le(out, dir_off, rva);
    write_u32_le(out, dir_off + 4, size);
}

fn update_size_of_initialized_data(out: &mut [u8], parsed: &ParsedPe, old_raw: u32, new_raw: u32) {
    if let Ok(cur) = read_u32_le(out, parsed.opt_offset + 8) {
        let updated = cur.saturating_sub(old_raw).saturating_add(new_raw);
        write_u32_le(out, parsed.opt_offset + 8, updated);
    }
}

/// Validates structural invariants of a PE32+ executable: headers, section alignments and bounds,
/// `SizeOfImage`, `DataDirectory[IMAGE_DIRECTORY_ENTRY_RESOURCE]` tree integrity, and PE checksum.
pub fn validate_pe_invariants(bytes: &[u8]) -> Result<()> {
    let parsed = ParsedPe::parse(bytes)?;

    if !parsed
        .size_of_image
        .is_multiple_of(parsed.section_alignment)
    {
        bail!(
            "SizeOfImage (0x{:x}) is not a multiple of SectionAlignment (0x{:x})",
            parsed.size_of_image,
            parsed.section_alignment
        );
    }
    if !parsed.size_of_headers.is_multiple_of(parsed.file_alignment) {
        bail!(
            "SizeOfHeaders (0x{:x}) is not a multiple of FileAlignment (0x{:x})",
            parsed.size_of_headers,
            parsed.file_alignment
        );
    }

    let mut max_va_end = parsed.size_of_headers;
    for (i, sec) in parsed.sections.iter().enumerate() {
        if !sec.virtual_address.is_multiple_of(parsed.section_alignment) {
            bail!(
                "section #{i} VirtualAddress (0x{:x}) is not aligned to SectionAlignment (0x{:x})",
                sec.virtual_address,
                parsed.section_alignment
            );
        }
        if sec.size_of_raw_data > 0 {
            if !sec
                .pointer_to_raw_data
                .is_multiple_of(parsed.file_alignment)
            {
                bail!(
                    "section #{i} PointerToRawData (0x{:x}) is not aligned to FileAlignment (0x{:x})",
                    sec.pointer_to_raw_data,
                    parsed.file_alignment
                );
            }
            if !sec.size_of_raw_data.is_multiple_of(parsed.file_alignment) {
                bail!(
                    "section #{i} SizeOfRawData (0x{:x}) is not aligned to FileAlignment (0x{:x})",
                    sec.size_of_raw_data,
                    parsed.file_alignment
                );
            }
            let raw_end = (sec.pointer_to_raw_data as usize)
                .checked_add(sec.size_of_raw_data as usize)
                .ok_or_else(|| anyhow!("section #{i} raw end overflow"))?;
            if raw_end > bytes.len() {
                bail!(
                    "section #{i} raw data extends past EOF (0x{raw_end:x} > 0x{:x})",
                    bytes.len()
                );
            }
        }
        let va_end = sec
            .virtual_address
            .checked_add(sec.virtual_size.max(sec.size_of_raw_data))
            .ok_or_else(|| anyhow!("section #{i} virtual range overflow"))?;
        max_va_end = max_va_end.max(va_end);
    }

    let required_image_size = align_up_u32(max_va_end, parsed.section_alignment)?;
    if parsed.size_of_image < required_image_size {
        bail!(
            "SizeOfImage (0x{:x}) is smaller than required aligned section end (0x{:x})",
            parsed.size_of_image,
            required_image_size
        );
    }

    let computed = compute_pe_checksum(bytes, parsed.checksum_offset);
    if parsed.stored_checksum != 0 && parsed.stored_checksum != computed {
        bail!(
            "PE checksum mismatch: header has 0x{:08x}, computed 0x{:08x}",
            parsed.stored_checksum,
            computed
        );
    }

    // Verify the resource directory tree parses completely without out-of-bounds offsets/RVAs.
    if parsed.resource_rva != 0 || parsed.resource_size != 0 {
        let _ = parse_pe_resources(bytes)?;
    }

    Ok(())
}

// ---------------------------------------------------------------------------
// Low-level integer & alignment helpers
// ---------------------------------------------------------------------------

fn read_u16_le(bytes: &[u8], offset: usize) -> Result<u16> {
    let end = offset
        .checked_add(2)
        .ok_or_else(|| anyhow!("u16 offset overflow"))?;
    if end > bytes.len() {
        bail!("unexpected EOF reading u16 at 0x{offset:x}");
    }
    Ok(u16::from_le_bytes([bytes[offset], bytes[offset + 1]]))
}

fn read_u32_le(bytes: &[u8], offset: usize) -> Result<u32> {
    let end = offset
        .checked_add(4)
        .ok_or_else(|| anyhow!("u32 offset overflow"))?;
    if end > bytes.len() {
        bail!("unexpected EOF reading u32 at 0x{offset:x}");
    }
    Ok(u32::from_le_bytes([
        bytes[offset],
        bytes[offset + 1],
        bytes[offset + 2],
        bytes[offset + 3],
    ]))
}

fn write_u32_le(bytes: &mut [u8], offset: usize, value: u32) {
    bytes[offset..offset + 4].copy_from_slice(&value.to_le_bytes());
}

fn align_up_u32(val: u32, align: u32) -> Result<u32> {
    debug_assert!(align > 0 && align.is_power_of_two());
    let mask = align - 1;
    val.checked_add(mask)
        .map(|v| v & !mask)
        .ok_or_else(|| anyhow!("alignment overflow for 0x{val:x} align 0x{align:x}"))
}

fn align_up_usize(val: usize, align: usize) -> usize {
    debug_assert!(align > 0 && align.is_power_of_two());
    let mask = align - 1;
    (val + mask) & !mask
}

/// Checks whether a byte slice starts with the 8-byte PNG signature.
pub fn is_png_signature(bytes: &[u8]) -> bool {
    bytes.len() >= 8 && bytes[..8] == PNG_SIGNATURE
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    /// Builds a valid minimal PE32+ (AMD64) executable fixture with a `.text` section
    /// (and optionally an existing `.rsrc` or trailing `.reloc` section).
    pub(crate) fn build_minimal_pe32_plus(
        subsystem: PeSubsystem,
        with_existing_manifest: bool,
        with_trailing_reloc: bool,
    ) -> Vec<u8> {
        let sec_align: u32 = 0x1000;
        let file_align: u32 = 0x0200;
        let size_of_headers: u32 = 0x0400; // Room for several 40-byte section headers.

        let pe_offset: usize = 0x80;
        let coff_offset = pe_offset + 4;
        let opt_offset = coff_offset + 20;
        let num_data_dirs: u32 = 16;
        let size_of_opt: u16 = (112 + num_data_dirs * 8) as u16; // 240 bytes
        let sec_table_offset = opt_offset + size_of_opt as usize;

        let mut buf = vec![0u8; size_of_headers as usize];
        // DOS Header
        buf[0..2].copy_from_slice(b"MZ");
        write_u32_le(&mut buf, 0x3C, pe_offset as u32);
        // PE Signature
        buf[pe_offset..pe_offset + 4].copy_from_slice(b"PE\0\0");
        // COFF Header
        buf[coff_offset..coff_offset + 2].copy_from_slice(&0x8664u16.to_le_bytes()); // AMD64
        buf[coff_offset + 16..coff_offset + 18].copy_from_slice(&size_of_opt.to_le_bytes());
        buf[coff_offset + 18..coff_offset + 20].copy_from_slice(&0x0022u16.to_le_bytes()); // EXEC | LARGE_ADDRESS

        // Optional Header (PE32+)
        buf[opt_offset..opt_offset + 2].copy_from_slice(&PE32_PLUS_MAGIC.to_le_bytes());
        write_u32_le(&mut buf, opt_offset + 32, sec_align);
        write_u32_le(&mut buf, opt_offset + 36, file_align);
        write_u32_le(&mut buf, opt_offset + 60, size_of_headers);
        buf[opt_offset + 68..opt_offset + 70].copy_from_slice(&subsystem.to_u16().to_le_bytes());
        write_u32_le(&mut buf, opt_offset + 108, num_data_dirs);

        let mut sections: Vec<([u8; 8], u32, Vec<u8>, u32)> = Vec::new();
        // .text section
        sections.push((
            *b".text\0\0\0",
            0x1000,
            vec![0xC3; 16], // ret
            0x6000_0020,    // CODE | EXEC | READ
        ));

        let mut next_va = 0x2000u32;
        let mut rsrc_va = 0u32;
        let mut rsrc_size = 0u32;
        if with_existing_manifest {
            let mut tree = ResourceTree::new();
            let mut langs = BTreeMap::new();
            langs.insert(
                ResourceKey::Id(LANG_EN_US),
                ResourceLeaf {
                    code_page: 65001,
                    data: b"<assembly xmlns=\"urn:schemas-microsoft-com:asm.v1\"/>".to_vec(),
                },
            );
            let mut names = BTreeMap::new();
            names.insert(ResourceKey::Id(1), langs);
            tree.insert(ResourceKey::Id(RT_MANIFEST), names);
            let rsrc_data = serialize_resource_tree(&tree, next_va).unwrap();
            rsrc_va = next_va;
            rsrc_size = rsrc_data.len() as u32;
            sections.push((
                *b".rsrc\0\0\0",
                next_va,
                rsrc_data,
                IMAGE_SCN_CNT_INITIALIZED_DATA | IMAGE_SCN_MEM_READ,
            ));
            next_va += sec_align;
        }

        if with_trailing_reloc {
            sections.push((
                *b".reloc\0\0",
                next_va,
                vec![0u8; 12],
                0x4200_0040, // INITIALIZED_DATA | DISCARDABLE | READ
            ));
            next_va += sec_align;
        }

        let num_sections = sections.len() as u16;
        buf[coff_offset + 2..coff_offset + 4].copy_from_slice(&num_sections.to_le_bytes());
        write_u32_le(&mut buf, opt_offset + 56, next_va);

        if rsrc_va != 0 {
            let dir_off = opt_offset + 112 + IMAGE_DIRECTORY_ENTRY_RESOURCE * 8;
            write_u32_le(&mut buf, dir_off, rsrc_va);
            write_u32_le(&mut buf, dir_off + 4, rsrc_size);
        }

        for (i, (name, va, payload, chars)) in sections.into_iter().enumerate() {
            let raw_ptr = buf.len() as u32;
            let vsize = payload.len() as u32;
            let raw_size = align_up_u32(vsize, file_align).unwrap();
            buf.extend_from_slice(&payload);
            buf.resize(raw_ptr as usize + raw_size as usize, 0);

            let off = sec_table_offset + i * SECTION_HEADER_SIZE;
            buf[off..off + 8].copy_from_slice(&name);
            write_u32_le(&mut buf, off + 8, vsize);
            write_u32_le(&mut buf, off + 12, va);
            write_u32_le(&mut buf, off + 16, raw_size);
            write_u32_le(&mut buf, off + 20, raw_ptr);
            write_u32_le(&mut buf, off + 36, chars);
        }

        let checksum = compute_pe_checksum(&buf, opt_offset + 64);
        write_u32_le(&mut buf, opt_offset + 64, checksum);
        buf
    }

    fn sample_rgba_image(size: u32) -> DynamicImage {
        let mut img = image::RgbaImage::new(size, size);
        for (x, y, px) in img.enumerate_pixels_mut() {
            *px = image::Rgba([
                ((x * 255) / size.max(1)) as u8,
                ((y * 255) / size.max(1)) as u8,
                180,
                255,
            ]);
        }
        DynamicImage::ImageRgba8(img)
    }

    #[test]
    fn ico_builder_round_trips_all_standard_sizes() {
        let src = sample_rgba_image(256);
        let ico = build_ico_from_image(&src, STANDARD_ICO_SIZES).unwrap();
        let parsed = parse_ico(&ico).unwrap();
        assert_eq!(parsed.len(), STANDARD_ICO_SIZES.len());
        for (entry, &expected_size) in parsed.iter().zip(STANDARD_ICO_SIZES.iter()) {
            assert_eq!(entry.width, expected_size);
            assert_eq!(entry.height, expected_size);
            assert_eq!(entry.bit_count, 32);
            assert!(is_png_signature(&entry.png_data));
            let decoded = image::load_from_memory(&entry.png_data).unwrap();
            assert_eq!(decoded.width(), expected_size);
            assert_eq!(decoded.height(), expected_size);
        }
    }

    #[test]
    fn version_info_binary_layout_matches_win32_spec() {
        let mut info = PeVersionInfo::new(
            "Skybell",
            "Unbound Studio",
            "1.4.2-rc1",
            "Skybell Standalone Player",
        );
        info.original_filename = Some("Skybell.exe".into());
        info.internal_name = Some("Skybell".into());
        info.legal_copyright = Some("Copyright 2026".into());

        let bytes = build_version_info_resource(&info).unwrap();
        let root_len = read_u16_le(&bytes, 0).unwrap() as usize;
        assert_eq!(root_len, bytes.len());
        assert_eq!(read_u16_le(&bytes, 2).unwrap(), 52); // sizeof(VS_FIXEDFILEINFO)
        assert_eq!(read_u16_le(&bytes, 4).unwrap(), 0); // binary
        // VS_FIXEDFILEINFO starts at 4-byte aligned offset 40 (6 + 32 + 2 pad).
        assert_eq!(read_u32_le(&bytes, 40).unwrap(), 0xFEEF_04BD);
        assert_eq!(read_u32_le(&bytes, 44).unwrap(), 0x0001_0000);
        // Version 1.4.2.0 -> MS = (1<<16)|4, LS = (2<<16)|0
        assert_eq!(read_u32_le(&bytes, 48).unwrap(), (1 << 16) | 4);
        assert_eq!(read_u32_le(&bytes, 52).unwrap(), 2 << 16);

        // Verify UTF-16LE key/value strings are encoded cleanly inside the payload.
        let as_utf16: Vec<u16> = bytes
            .chunks_exact(2)
            .map(|c| u16::from_le_bytes([c[0], c[1]]))
            .collect();
        let text = String::from_utf16_lossy(&as_utf16);
        assert!(text.contains("VS_VERSION_INFO"));
        assert!(text.contains("StringFileInfo"));
        assert!(text.contains("040904B0"));
        assert!(text.contains("Skybell"));
        assert!(text.contains("Unbound Studio"));
        assert!(text.contains("Skybell Standalone Player"));
        assert!(text.contains("VarFileInfo"));
        assert!(text.contains("Translation"));
    }

    #[test]
    fn pe_injection_appends_rsrc_and_preserves_invariants_and_subsystem() {
        let pe = build_minimal_pe32_plus(PeSubsystem::WindowsCui, false, false);
        validate_pe_invariants(&pe).unwrap();
        let before = inspect_pe(&pe).unwrap();
        assert_eq!(before.subsystem, PeSubsystem::WindowsCui);
        assert_eq!(before.section_count, 1);
        assert_eq!(before.resource_dir_rva, 0);

        let ico = build_ico_from_image(&sample_rgba_image(128), STANDARD_ICO_SIZES).unwrap();
        let ver = PeVersionInfo::new("TestGame", "Acme Corp", "2.3.4.5", "TestGame Player");
        let patched = patch_pe_resources(
            &pe,
            &PePatchOptions {
                ico_bytes: Some(ico),
                version_info: Some(ver),
                subsystem: Some(PeSubsystem::WindowsGui),
            },
        )
        .unwrap();

        validate_pe_invariants(&patched).unwrap();
        let after = inspect_pe(&patched).unwrap();
        assert_eq!(after.subsystem, PeSubsystem::WindowsGui);
        assert_eq!(after.section_count, 2);
        assert_eq!(after.resource_dir_rva, 0x2000);
        assert!(after.resource_dir_size > 0);
        assert_eq!(after.stored_checksum, after.computed_checksum);
        assert_ne!(after.stored_checksum, 0);

        let tree = parse_pe_resources(&patched).unwrap();
        assert_eq!(
            tree[&ResourceKey::Id(RT_ICON)].len(),
            STANDARD_ICO_SIZES.len()
        );
        assert!(tree[&ResourceKey::Id(RT_GROUP_ICON)].contains_key(&ResourceKey::Id(1)));
        assert!(tree[&ResourceKey::Id(RT_VERSION)].contains_key(&ResourceKey::Id(1)));

        // Verify GRPICONDIR header inside RT_GROUP_ICON (#1).
        let grp = &tree[&ResourceKey::Id(RT_GROUP_ICON)][&ResourceKey::Id(1)]
            [&ResourceKey::Id(LANG_EN_US)]
            .data;
        assert_eq!(grp.len(), 6 + STANDARD_ICO_SIZES.len() * 14);
        assert_eq!(
            read_u16_le(grp, 4).unwrap() as usize,
            STANDARD_ICO_SIZES.len()
        );
    }

    #[test]
    fn pe_injection_preserves_existing_manifest_for_both_in_place_and_trailing_reloc() {
        // Case A: Existing `.rsrc` is last section -> grows cleanly in-place without adding section.
        let pe_last = build_minimal_pe32_plus(PeSubsystem::WindowsGui, true, false);
        let ico = build_ico_from_image(&sample_rgba_image(64), &[16, 32, 64]).unwrap();
        let ver = PeVersionInfo::new("InPlaceApp", "Unbound", "1.0.0", "InPlace");
        let patched_a = patch_pe_resources(
            &pe_last,
            &PePatchOptions {
                ico_bytes: Some(ico.clone()),
                version_info: Some(ver.clone()),
                subsystem: None,
            },
        )
        .unwrap();
        validate_pe_invariants(&patched_a).unwrap();
        let info_a = inspect_pe(&patched_a).unwrap();
        assert_eq!(info_a.section_count, 2, "last .rsrc should resize in place");
        let tree_a = parse_pe_resources(&patched_a).unwrap();
        assert!(tree_a.contains_key(&ResourceKey::Id(RT_MANIFEST)));
        assert_eq!(tree_a[&ResourceKey::Id(RT_ICON)].len(), 3);
        assert!(tree_a.contains_key(&ResourceKey::Id(RT_VERSION)));

        // Case B: Existing `.rsrc` is followed by `.reloc` -> appends new `.rsrc` after `.reloc`
        // and preserves `RT_MANIFEST` from the original `.rsrc`.
        let pe_mid = build_minimal_pe32_plus(PeSubsystem::WindowsGui, true, true);
        let patched_b = patch_pe_resources(
            &pe_mid,
            &PePatchOptions {
                ico_bytes: Some(ico),
                version_info: Some(ver),
                subsystem: None,
            },
        )
        .unwrap();
        validate_pe_invariants(&patched_b).unwrap();
        let info_b = inspect_pe(&patched_b).unwrap();
        assert_eq!(info_b.section_count, 4);
        assert_eq!(info_b.resource_dir_rva, 0x4000);
        let tree_b = parse_pe_resources(&patched_b).unwrap();
        let manifest = &tree_b[&ResourceKey::Id(RT_MANIFEST)][&ResourceKey::Id(1)]
            [&ResourceKey::Id(LANG_EN_US)]
            .data;
        assert!(std::str::from_utf8(manifest).unwrap().contains("<assembly"));
        assert_eq!(tree_b[&ResourceKey::Id(RT_ICON)].len(), 3);
        assert!(tree_b.contains_key(&ResourceKey::Id(RT_VERSION)));
    }

    #[test]
    fn set_pe_subsystem_updates_flag_and_checksum() {
        let mut pe = build_minimal_pe32_plus(PeSubsystem::WindowsCui, false, false);
        set_pe_subsystem(&mut pe, PeSubsystem::WindowsGui).unwrap();
        validate_pe_invariants(&pe).unwrap();
        let info = inspect_pe(&pe).unwrap();
        assert_eq!(info.subsystem, PeSubsystem::WindowsGui);
        assert_eq!(info.stored_checksum, info.computed_checksum);
    }

    #[test]
    fn rejects_invalid_and_corrupted_pe_inputs() {
        assert!(inspect_pe(b"NOT_A_PE").is_err());
        let mut pe = build_minimal_pe32_plus(PeSubsystem::WindowsGui, false, false);
        // Corrupt checksum
        let info = inspect_pe(&pe).unwrap();
        let parsed = ParsedPe::parse(&pe).unwrap();
        write_u32_le(&mut pe, parsed.checksum_offset, info.stored_checksum ^ 1);
        assert!(validate_pe_invariants(&pe).is_err());
    }

    #[test]
    fn named_resource_keys_and_authenticode_strip_round_trip() {
        let mut pe = build_minimal_pe32_plus(PeSubsystem::WindowsGui, true, false);
        // Inject a named resource alongside RT_MANIFEST, and simulate a trailing Authenticode cert.
        let mut parsed = ParsedPe::parse(&pe).unwrap();
        let mut tree = parse_pe_resources(&pe).unwrap();
        let mut langs = BTreeMap::new();
        langs.insert(
            ResourceKey::Id(LANG_EN_US),
            ResourceLeaf {
                code_page: 0,
                data: b"CUSTOM_DATA".to_vec(),
            },
        );
        let mut names = BTreeMap::new();
        names.insert(ResourceKey::Name("APP_CONFIG".into()), langs);
        tree.insert(ResourceKey::Name("CUSTOM_TYPE".into()), names);

        // Write modified tree + fake trailing Authenticode cert at EOF.
        write_resource_section(&mut pe, &parsed, &tree).unwrap();
        let cert_off = pe.len() as u32;
        pe.extend_from_slice(&[0xAA; 64]);
        let sec_dir_off = parsed.data_dirs_offset + IMAGE_DIRECTORY_ENTRY_SECURITY * 8;
        write_u32_le(&mut pe, sec_dir_off, cert_off);
        write_u32_le(&mut pe, sec_dir_off + 4, 64);
        parsed = ParsedPe::parse(&pe).unwrap();
        let cksum = compute_pe_checksum(&pe, parsed.checksum_offset);
        write_u32_le(&mut pe, parsed.checksum_offset, cksum);

        let ico = build_ico_from_image(&sample_rgba_image(32), &[16, 32]).unwrap();
        let patched = patch_pe_resources(
            &pe,
            &PePatchOptions {
                ico_bytes: Some(ico),
                version_info: Some(PeVersionInfo::new("SignedApp", "Org", "1.2.3", "Desc")),
                subsystem: None,
            },
        )
        .unwrap();
        validate_pe_invariants(&patched).unwrap();

        // Authenticode security directory must be zeroed after modifying the binary.
        let p_after = ParsedPe::parse(&patched).unwrap();
        let sec_dir_after = p_after.data_dirs_offset + IMAGE_DIRECTORY_ENTRY_SECURITY * 8;
        assert_eq!(read_u32_le(&patched, sec_dir_after).unwrap(), 0);
        assert_eq!(read_u32_le(&patched, sec_dir_after + 4).unwrap(), 0);

        // Named custom resource and RT_MANIFEST both survive intact.
        let tree_after = parse_pe_resources(&patched).unwrap();
        assert_eq!(
            tree_after[&ResourceKey::Name("CUSTOM_TYPE".into())]
                [&ResourceKey::Name("APP_CONFIG".into())][&ResourceKey::Id(LANG_EN_US)]
                .data,
            b"CUSTOM_DATA"
        );
        assert!(tree_after.contains_key(&ResourceKey::Id(RT_MANIFEST)));
        assert_eq!(tree_after[&ResourceKey::Id(RT_ICON)].len(), 2);

        // Control: subsystem-only edit on a signed PE also clears Authenticode directory.
        let sub_only = patch_pe_resources(
            &pe,
            &PePatchOptions {
                ico_bytes: None,
                version_info: None,
                subsystem: Some(PeSubsystem::WindowsCui),
            },
        )
        .unwrap();
        validate_pe_invariants(&sub_only).unwrap();
        let p_sub = ParsedPe::parse(&sub_only).unwrap();
        let sec_dir_sub = p_sub.data_dirs_offset + IMAGE_DIRECTORY_ENTRY_SECURITY * 8;
        assert_eq!(read_u32_le(&sub_only, sec_dir_sub).unwrap(), 0);
        assert_eq!(read_u32_le(&sub_only, sec_dir_sub + 4).unwrap(), 0);
        assert_eq!(
            inspect_pe(&sub_only).unwrap().subsystem,
            PeSubsystem::WindowsCui
        );

        // Control: empty 0x0 image is explicitly rejected by build_ico_from_rgba.
        assert!(build_ico_from_rgba(0, 0, &[]).is_err());
    }

    #[test]
    fn patched_pe_parses_cleanly_with_objdump_when_installed() {
        let pe = build_minimal_pe32_plus(PeSubsystem::WindowsCui, true, true);
        let ico = build_ico_from_image(&sample_rgba_image(64), STANDARD_ICO_SIZES).unwrap();
        let ver = PeVersionInfo::new("ObjdumpCheck", "Unbound", "6.0.5", "ObjdumpCheck Player");
        let patched = patch_pe_resources(
            &pe,
            &PePatchOptions {
                ico_bytes: Some(ico),
                version_info: Some(ver),
                subsystem: Some(PeSubsystem::WindowsGui),
            },
        )
        .unwrap();

        let tmp = std::env::temp_dir().join(format!(
            "unbound-ds02-pe-objdump-{}.exe",
            std::process::id()
        ));
        std::fs::write(&tmp, &patched).unwrap();
        let result = std::process::Command::new("objdump")
            .args(["-p", "-h"])
            .arg(&tmp)
            .output();
        let _ = std::fs::remove_file(&tmp);

        let Ok(output) = result else {
            // `objdump` not installed on this host (e.g. macOS/Windows).
            return;
        };
        let stdout = String::from_utf8_lossy(&output.stdout);
        let stderr = String::from_utf8_lossy(&output.stderr);
        assert!(
            output.status.success(),
            "objdump failed on patched PE32+: stdout={stdout}\nstderr={stderr}"
        );
        assert!(
            stdout.contains(".rsrc"),
            "objdump output missing .rsrc section:\n{stdout}"
        );
        assert!(
            stdout.contains("Subsystem") && stdout.contains("00000002"),
            "objdump output missing WINDOWS_GUI subsystem:\n{stdout}"
        );
        assert!(
            stdout.contains("Resource Directory"),
            "objdump output missing Resource Directory entry:\n{stdout}"
        );
    }
}
