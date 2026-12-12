//! DOTS instancing data of BatchRendererGroup draws (render command `DotsDraw`): what the
//! renderer writes into a program's uniform block for a draw command, as the
//! com.unity.render-pipelines.core shader library reads it (`UnityDOTSInstancing.hlsl`):
//! - each `unity_DOTSInstancing<type><bytes>_Metadata<name>` uniform of a
//!   `UnityDOTSInstancing_*` cbuffer is the batch's metadata value for the property `<name>`,
//!   zero when the batch has none (the Manual: "Any metadata value that the shader uses and not
//!   set here will be zero");
//! - `unity_DOTSVisibleInstances[i].x` (cbuffer `UnityInstancingDOTS_InstanceVisibility`) is
//!   the batch index of the draw's instance `i`; `.y` 0 (no indirect visible instances); the
//!   `.z` and `.w` of the first four elements hold the draw's header (rendering layer mask,
//!   flags, mesh bounds: `LoadDOTSInstancedData_RenderingLayer`, `_LightData`, ...);
//! - an indirect draw command has no visible instance indices: the first element's `.y` is its
//!   packed indirect visible offset, from which the shader library reads each instance's batch
//!   index in the `unity_DOTSInstancing_IndirectInstanceVisibility` buffer (`SV_InstanceID`
//!   past it), and the arguments buffer gives the instance count;
//! - in uniform buffer mode (OpenGL devices) the cbuffer `unity_DOTSInstanceData` is the window of
//!   the batch's buffer AddBatch gave, copied on the GPU into the draw's uniform block before its
//!   pass ([`window`]), so what compute kernels or copies wrote into the buffer is drawn as well as
//!   what scripts set; on the others `unity_DOTSInstanceData` is a byte address buffer, bound by
//!   name to the whole buffer.

use crate::commands::{DOTS_HEADER_WORDS, DotsDraw};
use crate::protocol::{PropName, owned::PropertyValue};
use unbound_shaders::Compiled;

/// The buffer an indirect command's visible instances are read from. A direct command leaves it
/// unset: the shader library reads it only for an indirect command (the first visible instance
/// element's `y`), so a direct draw binds zeros there without a warning, as the Editor logs none.
pub const INDIRECT_VISIBILITY_BUFFER: &str = "unity_DOTSInstancing_IndirectInstanceVisibility";

/// The prefix of a draw property carrying a metadata value (managed `BatchCulling.MetadataPrefix`).
pub const METADATA_PREFIX: &str = "<DOTS>";
const METADATA_UNIFORM: &str = "unity_DOTSInstancing";
const METADATA_MARK: &str = "_Metadata";
const VISIBILITY_BLOCK: &str = "UnityInstancingDOTS_InstanceVisibility";
const INSTANCE_DATA_BLOCK: &str = "unity_DOTSInstanceData";
/// The bytes of one `unity_DOTSVisibleInstances` element (a `uint4`).
const VISIBLE_STRIDE: usize = 16;

/// Where a program takes DOTS instancing data (none of it: an ordinary program).
#[derive(Debug, Default, Clone, PartialEq)]
pub struct DotsLayout {
    /// Each metadata uniform: its byte offset and the property name it is the metadata of.
    metadata: Vec<(u32, Box<str>)>,
    /// Pre-indexed metadata offsets keyed by interned `"<DOTS><property>"` for O(O) draw-time lookup.
    metadata_by_key: rustc_hash::FxHashMap<PropName, Vec<u32>>,
    /// The visible instance array's byte range.
    visibility: Option<(u32, u32)>,
    /// The instance data cbuffer's byte range (uniform buffer mode).
    instance_data: Option<(u32, u32)>,
}

impl DotsLayout {
    /// Whether the program draws DOTS instanced instances: it reads the visible instance array
    /// (a variant without DOTS instancing would draw every instance at the draw's own place).
    pub fn instanced(&self) -> bool {
        self.visibility.is_some()
    }

    /// Whether a cbuffer is written per draw by the DOTS instancing path (must stay per-draw).
    pub fn uses_block(name: &str) -> bool {
        name == VISIBILITY_BLOCK
            || name == INSTANCE_DATA_BLOCK
            || name.starts_with("UnityDOTSInstancing_")
    }

    /// Whether a cbuffer is the `UnityInstancingDOTS_InstanceVisibility` visibility array block.
    pub fn is_visibility_block(name: &str) -> bool {
        name == VISIBILITY_BLOCK
    }

    /// Whether a cbuffer is a `UnityDOTSInstancing_*` metadata block.
    pub fn is_metadata_block(name: &str) -> bool {
        name.starts_with("UnityDOTSInstancing_")
    }

    /// Writes only the metadata uniforms belonging to the byte range
    /// `[binding_offset .. binding_offset + binding_size)` into `out`, zeroing any metadata slots
    /// inside that range not present in `overrides`.
    pub fn write_metadata_in_binding(
        &self,
        binding_offset: u32,
        binding_size: u32,
        overrides: &[(PropName, PropertyValue)],
        out: &mut [u8],
    ) {
        if self.metadata.is_empty() {
            return;
        }
        let end = binding_offset.saturating_add(binding_size);
        for &(offset, _) in &self.metadata {
            if offset >= binding_offset && offset + 4 <= end {
                let local = (offset - binding_offset) as usize;
                if let Some(slot) = out.get_mut(local..local + 4) {
                    slot.copy_from_slice(&[0u8; 4]);
                }
            }
        }
        for (name, value) in overrides {
            if let PropertyValue::Int(v) = value
                && let Some(offsets) = self.metadata_by_key.get(name)
            {
                let bytes = (*v as u32).to_le_bytes();
                for &offset in offsets {
                    if offset >= binding_offset && offset + 4 <= end {
                        let local = (offset - binding_offset) as usize;
                        if let Some(slot) = out.get_mut(local..local + 4) {
                            slot.copy_from_slice(&bytes);
                        }
                    }
                }
            }
        }
    }

    /// Whether a uniform name is written per draw by the DOTS metadata path (must stay per-draw).
    pub fn is_metadata_uniform(name: &str) -> bool {
        metadata_property(name).is_some()
    }

    fn index_metadata(metadata: &[(u32, Box<str>)]) -> rustc_hash::FxHashMap<PropName, Vec<u32>> {
        let mut by_key: rustc_hash::FxHashMap<PropName, Vec<u32>> = Default::default();
        for (offset, prop) in metadata {
            let mut key = String::with_capacity(METADATA_PREFIX.len() + prop.len());
            key.push_str(METADATA_PREFIX);
            key.push_str(prop);
            by_key
                .entry(PropName::intern(&key))
                .or_default()
                .push(*offset);
        }
        by_key
    }

    pub fn of(program: &Compiled) -> DotsLayout {
        let metadata: Vec<(u32, Box<str>)> = program
            .uniforms
            .iter()
            .filter(|u| u.count == 1 && u.rows * u.columns == 1)
            .filter_map(|u| Some((u.offset, metadata_property(&u.name)?.into())))
            .collect();
        let metadata_by_key = Self::index_metadata(&metadata);
        let block = |name: &str| {
            program
                .blocks
                .iter()
                .find(|b| b.name == name)
                .map(|b| (b.offset, b.size))
        };
        DotsLayout {
            metadata,
            metadata_by_key,
            visibility: block(VISIBILITY_BLOCK),
            instance_data: block(INSTANCE_DATA_BLOCK),
        }
    }
}

/// The property a metadata uniform's name is the metadata of: `<name>` of
/// `unity_DOTSInstancing<type><bytes>_Metadata<name>`.
fn metadata_property(uniform: &str) -> Option<&str> {
    let rest = uniform.strip_prefix(METADATA_UNIFORM)?;
    let at = rest.find(METADATA_MARK)?;
    let spec = &rest[..at];
    // The type letter and the size in bytes (F64, H8, I4, U16, SH's F128).
    let mut chars = spec.chars();
    let kind = chars.next()?;
    if !matches!(kind, 'F' | 'H' | 'I' | 'U')
        || !chars.as_str().bytes().all(|b| b.is_ascii_digit())
        || spec.len() < 2
    {
        return None;
    }
    let name = &rest[at + METADATA_MARK.len()..];
    (!name.is_empty()).then_some(name)
}

/// Write-only byte sink supporting both CPU `&mut [u8]` slices and mapped GPU staging buffers.
pub(crate) trait ByteWriter {
    fn byte_len(&self) -> usize;
    fn write_at(&mut self, offset: usize, bytes: &[u8]);
    fn fill_zero(&mut self, offset: usize, len: usize);
}

impl ByteWriter for [u8] {
    #[inline]
    fn byte_len(&self) -> usize {
        self.len()
    }

    #[inline]
    fn write_at(&mut self, offset: usize, bytes: &[u8]) {
        if let Some(slot) = self.get_mut(offset..offset + bytes.len()) {
            slot.copy_from_slice(bytes);
        }
    }

    #[inline]
    fn fill_zero(&mut self, offset: usize, len: usize) {
        if let Some(slot) = self.get_mut(offset..offset + len) {
            slot.fill(0);
        }
    }
}

impl ByteWriter for wgpu::WriteOnly<'_, [u8]> {
    #[inline]
    fn byte_len(&self) -> usize {
        self.len()
    }

    #[inline]
    fn write_at(&mut self, offset: usize, bytes: &[u8]) {
        let end = offset.saturating_add(bytes.len());
        if end <= self.len() {
            self.slice(offset..end).copy_from_slice(bytes);
        }
    }

    #[inline]
    fn fill_zero(&mut self, offset: usize, len: usize) {
        let end = offset.saturating_add(len);
        if end <= self.len() {
            self.slice(offset..end).fill(0);
        }
    }
}

#[inline]
fn put<W: ByteWriter + ?Sized>(out: &mut W, at: usize, value: u32) {
    out.write_at(at, &value.to_le_bytes());
}

/// The part of a batch buffer a draw's uniform block reads in uniform buffer mode: the block's
/// byte offset of the instance data cbuffer, the buffer's byte offset and the bytes copied. The
/// cbuffer reads the window, zeros past it and past the buffer's end ([`write`] zeros the whole
/// cbuffer); the copy covers whole 4-byte words (`wgpu::COPY_BUFFER_ALIGNMENT`), so a window size
/// that is not a multiple of 4 reads its last partial word as zeros (the shader library reads
/// whole float4s). None without such a cbuffer or bytes to read.
pub fn window(layout: &DotsLayout, draw: &DotsDraw, buffer_size: u64) -> Option<(u64, u64, u64)> {
    window_mapped(layout, draw, buffer_size, |offset| Some(offset as usize))
}

/// Like [`window`], mapping the cbuffer's logical byte offset to its physical offset in the
/// frame's uniform buffer.
pub fn window_mapped(
    layout: &DotsLayout,
    draw: &DotsDraw,
    buffer_size: u64,
    map: impl Fn(u32) -> Option<usize>,
) -> Option<(u64, u64, u64)> {
    let (offset, size) = layout.instance_data?;
    let dest = map(offset)? as u64;
    let start = u64::from(draw.window_offset);
    let mut bytes = u64::from(size).min(buffer_size.saturating_sub(start));
    if draw.window_size > 0 {
        bytes = bytes.min(u64::from(draw.window_size));
    }
    let bytes = bytes / wgpu::COPY_BUFFER_ALIGNMENT * wgpu::COPY_BUFFER_ALIGNMENT;
    (bytes > 0 && start % wgpu::COPY_BUFFER_ALIGNMENT == 0).then_some((dest, start, bytes))
}

/// Writes a draw command's DOTS instancing data into a program's uniform block (`out`, filled
/// for the draw otherwise); the instance data cbuffer is zeroed for its [`window`] copy.
pub fn write(
    layout: &DotsLayout,
    draw: &DotsDraw,
    visible: &[u32],
    overrides: &[(PropName, PropertyValue)],
    out: &mut [u8],
) {
    write_mapped(layout, draw, visible, overrides, out, |offset| {
        Some(offset as usize)
    });
}

/// Like [`write`], mapping each logical byte offset to its physical offset in `out`.
pub fn write_mapped(
    layout: &DotsLayout,
    draw: &DotsDraw,
    visible: &[u32],
    overrides: &[(PropName, PropertyValue)],
    out: &mut [u8],
    map: impl Fn(u32) -> Option<usize>,
) {
    write_mapped_to(layout, draw, visible, overrides, false, out, map);
}

/// Like [`write_mapped`], writing into any [`ByteWriter`] (CPU slice or mapped GPU staging buffer).
/// When `skip_metadata` is true, standalone metadata bindings were already written/cached during
/// uniform packing and only visibility / instance-data blocks are written here.
pub(crate) fn write_mapped_to<W: ByteWriter + ?Sized>(
    layout: &DotsLayout,
    draw: &DotsDraw,
    visible: &[u32],
    overrides: &[(PropName, PropertyValue)],
    skip_metadata: bool,
    out: &mut W,
    map: impl Fn(u32) -> Option<usize>,
) {
    if !skip_metadata && !layout.metadata.is_empty() {
        for (offset, _) in &layout.metadata {
            if let Some(at) = map(*offset) {
                put(out, at, 0);
            }
        }
        // Forward scan overwrites earlier duplicates, matching last-wins semantics in O(O).
        for (name, value) in overrides {
            if let PropertyValue::Int(v) = value
                && let Some(offsets) = layout.metadata_by_key.get(name)
            {
                for &offset in offsets {
                    if let Some(at) = map(offset) {
                        put(out, at, *v as u32);
                    }
                }
            }
        }
    }
    if let Some((offset, size)) = layout.visibility
        && let Some(offset) = map(offset)
    {
        let size = size as usize;
        let elements = size / VISIBLE_STRIDE;
        if draw.indirect != 0 && elements > 0 {
            put(out, offset, 0);
            put(out, offset + 4, draw.indirect);
        }
        for (i, index) in visible.iter().take(elements).enumerate() {
            let at = offset + i * VISIBLE_STRIDE;
            let words = [*index, 0, 0, 0];
            out.write_at(at, bytemuck::cast_slice(&words));
        }
        // The header in the z and w of the first elements.
        for (k, word) in draw
            .header
            .iter()
            .enumerate()
            .take(DOTS_HEADER_WORDS.min(elements * 2))
        {
            put(
                out,
                offset + (k / 2) * VISIBLE_STRIDE + 8 + (k % 2) * 4,
                *word,
            );
        }
    }
    if let Some((offset, size)) = layout.instance_data
        && let Some(offset) = map(offset)
    {
        out.fill_zero(offset, size as usize);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn metadata_names() {
        assert_eq!(
            metadata_property("unity_DOTSInstancingF64_Metadataunity_ObjectToWorld"),
            Some("unity_ObjectToWorld")
        );
        assert_eq!(
            metadata_property("unity_DOTSInstancingF16_Metadata_BaseColor"),
            Some("_BaseColor")
        );
        assert_eq!(
            metadata_property("unity_DOTSInstancingF128_Metadataunity_SHCoefficients"),
            Some("unity_SHCoefficients")
        );
        assert_eq!(
            metadata_property("unity_DOTSInstancingH8_Metadata_Color"),
            Some("_Color")
        );
        assert_eq!(metadata_property("unity_DOTSInstanceDataRaw"), None);
        assert_eq!(metadata_property("unity_DOTSInstancingX4_Metadata_A"), None);
        assert_eq!(metadata_property("unity_DOTSInstancingF_Metadata_A"), None);
        assert_eq!(metadata_property("unity_DOTSInstancingF16_Metadata"), None);
        assert_eq!(metadata_property("_BaseColor"), None);
    }

    fn layout() -> DotsLayout {
        let metadata: Vec<(u32, Box<str>)> = vec![
            (0, "unity_ObjectToWorld".into()),
            (4, "_BaseColor".into()),
            (8, "_Missing".into()),
        ];
        let metadata_by_key = DotsLayout::index_metadata(&metadata);
        DotsLayout {
            metadata,
            metadata_by_key,
            visibility: Some((16, 32)),
            instance_data: Some((48, 32)),
        }
    }

    #[test]
    fn writes_metadata_visibility_and_window() {
        let overrides = vec![
            (
                PropName::from("<DOTS>unity_ObjectToWorld"),
                PropertyValue::Int(0x8000_0060u32 as i32),
            ),
            (
                PropName::from("<DOTS>_BaseColor"),
                PropertyValue::Int(0x8000_0420u32 as i32),
            ),
            // A material property of the same name is no metadata.
            (PropName::from("_Missing"), PropertyValue::Int(7)),
        ];
        let draw = DotsDraw {
            header: [3, 0x11, 10, 11, 12, 13, 14, 15],
            window_offset: 16,
            window_size: 24,
            indirect: 0,
            visible: Default::default(),
        };
        let mut out = vec![0xAAu8; 80];
        write(&layout(), &draw, &[5, 9, 11], &overrides, &mut out);
        let word = |at: usize| u32::from_le_bytes(out[at..at + 4].try_into().unwrap());
        assert_eq!(word(0), 0x8000_0060, "exact metadata past 2^24");
        assert_eq!(word(4), 0x8000_0420);
        assert_eq!(word(8), 0, "missing metadata is zero");
        // Two elements fit the 32-byte block: the third index is left out, and so is the header
        // past their z and w.
        assert_eq!([word(16), word(20), word(24), word(28)], [5, 0, 3, 0x11]);
        assert_eq!([word(32), word(36), word(40), word(44)], [9, 0, 10, 11]);
        // The instance data cbuffer is zero until its window is copied in.
        assert!(out[48..80].iter().all(|b| *b == 0));
        // The window: 24 bytes from byte 16 into the cbuffer at 48 (the rest stays zero).
        assert_eq!(window(&layout(), &draw, 64), Some((48, 16, 24)));
    }

    #[test]
    fn windows_end_at_the_cbuffer_and_the_buffer() {
        let draw = |window_offset, window_size| DotsDraw {
            header: [0; DOTS_HEADER_WORDS],
            window_offset,
            window_size,
            indirect: 0,
            visible: Default::default(),
        };
        // No window size: the cbuffer's 32 bytes, or what the buffer holds past the offset.
        assert_eq!(window(&layout(), &draw(0, 0), 64), Some((48, 0, 32)));
        assert_eq!(window(&layout(), &draw(60, 0), 64), Some((48, 60, 4)));
        // A window larger than the cbuffer copies the cbuffer's bytes.
        assert_eq!(window(&layout(), &draw(16, 4096), 8192), Some((48, 16, 32)));
        // At or past the buffer's end, or a partial word: nothing (the cbuffer reads zeros).
        assert_eq!(window(&layout(), &draw(64, 0), 64), None);
        assert_eq!(window(&layout(), &draw(80, 16), 64), None);
        assert_eq!(window(&layout(), &draw(16, 3), 64), None);
        // A program without the cbuffer (raw buffer devices) copies nothing.
        assert_eq!(window(&DotsLayout::default(), &draw(0, 0), 64), None);
    }

    #[test]
    fn indirect_draws_take_their_packed_offset() {
        let draw = DotsDraw {
            header: [3, 0x11, 10, 11, 12, 13, 14, 15],
            window_offset: 0,
            window_size: 0,
            indirect: 0x8000_0007,
            visible: Default::default(),
        };
        let mut out = vec![0xAAu8; 80];
        write(&layout(), &draw, &[], &[], &mut out);
        let word = |at: usize| u32::from_le_bytes(out[at..at + 4].try_into().unwrap());
        assert_eq!(
            [word(16), word(20), word(24), word(28)],
            [0, 0x8000_0007, 3, 0x11]
        );
        assert_eq!([word(40), word(44)], [10, 11]);
    }

    #[test]
    fn ordinary_programs_take_nothing() {
        let plain = DotsLayout::default();
        assert!(!plain.instanced());
        assert!(layout().instanced());
        let mut out = vec![0xAAu8; 16];
        write(&plain, &DotsDraw::default(), &[], &[], &mut out);
        assert!(out.iter().all(|b| *b == 0xAA));
    }

    #[test]
    fn mapped_write_and_window_follow_non_contiguous_binding_offsets() {
        assert!(DotsLayout::uses_block(VISIBILITY_BLOCK));
        assert!(DotsLayout::uses_block(INSTANCE_DATA_BLOCK));
        assert!(DotsLayout::uses_block(
            "UnityDOTSInstancing_MaterialPropertyMetadata"
        ));
        assert!(!DotsLayout::uses_block("urp_TileBuffer"));
        let draw = DotsDraw {
            header: [3, 0x11, 10, 11, 12, 13, 14, 15],
            window_offset: 16,
            window_size: 24,
            indirect: 0,
            visible: Default::default(),
        };
        // Logical 0..48 mapped to physical 256..304; logical 48..80 mapped to physical 512..544.
        let map = |logical: u32| {
            if logical < 48 {
                Some(256 + logical as usize)
            } else {
                Some(512 + (logical - 48) as usize)
            }
        };
        let mut out = vec![0xAAu8; 600];
        write_mapped(&layout(), &draw, &[5, 9], &[], &mut out, map);
        let word = |at: usize| u32::from_le_bytes(out[at..at + 4].try_into().unwrap());
        assert_eq!([word(256 + 16), word(256 + 24)], [5, 3]);
        assert!(out[512..544].iter().all(|&b| b == 0));
        assert_eq!(
            window_mapped(&layout(), &draw, 64, map),
            Some((512, 16, 24))
        );
    }

    #[test]
    fn write_metadata_in_binding_zeroes_omitted_slots() {
        let layout = layout();
        let overrides = vec![(
            PropName::from("<DOTS>unity_ObjectToWorld"),
            PropertyValue::Int(0x1234_5678),
        )];
        let mut out = [0xFFu8; 16];
        layout.write_metadata_in_binding(0, 16, &overrides, &mut out);
        let word = |at: usize| u32::from_le_bytes(out[at..at + 4].try_into().unwrap());
        assert_eq!(word(0), 0x1234_5678);
        assert_eq!(word(4), 0);
        assert_eq!(word(8), 0);
        assert_eq!(word(12), 0xFFFF_FFFF);
    }
}
