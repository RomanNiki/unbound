//! Unity's AssetBundle archives (UnityFS, formats 6 to 8): the header, the blocks (uncompressed,
//! LZMA, LZ4) and the files they hold (serialized files, `.resS` and `.resource` streams), and the
//! documents of a serialized file in it as Unbound reads assets: references by pseudo GUID
//! (`bundle:CAB-…` for another bundle file, the built-in files' GUIDs), textures with their pixels
//! inline and block-compressed formats decoded to RGBA32.

use std::borrow::Cow;
use std::collections::{HashMap, HashSet, VecDeque};
use std::fs::File;
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock, RwLock};

use anyhow::{Context, Result, bail};
use unbound_yaml::{Map, Value};

use crate::serialized::{External, SerializedFile, SerializedFileIndex};

/// A file of an archive: its path (`CAB-…`, `CAB-….resS`, `BuildPlayer-Scene`, …) and bytes.
#[derive(Debug, Clone)]
pub struct BundleFile {
    pub path: String,
    pub flags: u32,
    pub data: Vec<u8>,
}

/// An AssetBundle archive, decompressed.
#[derive(Debug, Clone)]
pub struct Bundle {
    pub unity_version: String,
    pub files: Vec<BundleFile>,
}

/// A node flag: the file is a serialized file (not a stream).
pub const NODE_SERIALIZED: u32 = 4;

struct Reader<'a> {
    data: &'a [u8],
    at: usize,
}

impl<'a> Reader<'a> {
    fn bytes(&mut self, n: usize) -> Result<&'a [u8]> {
        let s = self
            .data
            .get(self.at..self.at + n)
            .context("truncated bundle")?;
        self.at += n;
        Ok(s)
    }
    fn u16(&mut self) -> Result<u16> {
        Ok(u16::from_be_bytes(self.bytes(2)?.try_into()?))
    }
    fn u32(&mut self) -> Result<u32> {
        Ok(u32::from_be_bytes(self.bytes(4)?.try_into()?))
    }
    fn i64(&mut self) -> Result<i64> {
        Ok(i64::from_be_bytes(self.bytes(8)?.try_into()?))
    }
    fn cstring(&mut self) -> Result<String> {
        let rest = self.data.get(self.at..).context("truncated bundle")?;
        let end = rest
            .iter()
            .position(|&b| b == 0)
            .context("unterminated string")?;
        let s = String::from_utf8_lossy(&rest[..end]).to_string();
        self.at += end + 1;
        Ok(s)
    }
    fn align(&mut self, to: usize) {
        self.at = self.at.div_ceil(to) * to;
    }
}

/// Decompresses an LZMA1 UnityFS block (`[5-byte props][raw stream]`) directly into `dst`.
#[cfg(feature = "native-lzma")]
fn decompress_lzma_into(data: &[u8], dst: &mut [u8]) -> Result<()> {
    use liblzma::stream::{Action, Status, Stream};

    if data.len() < 5 {
        bail!("an LZMA block does not decompress: truncated properties header");
    }
    let mut header = [0u8; 13];
    header[..5].copy_from_slice(&data[..5]);
    header[5..13].copy_from_slice(&(dst.len() as u64).to_le_bytes());

    let mut stream = Stream::new_lzma_decoder(u64::MAX)
        .map_err(|e| anyhow::anyhow!("an LZMA block does not decompress: {e}"))?;

    let mut hdr_pos = 0usize;
    let mut out_pos = 0usize;
    let mut dummy = [0u8; 1];
    while hdr_pos < header.len() {
        let before_in = stream.total_in();
        let before_out = stream.total_out();
        let out_slice: &mut [u8] = if dst.is_empty() {
            &mut dummy
        } else {
            &mut dst[out_pos..]
        };
        let status = stream
            .process(&header[hdr_pos..], out_slice, Action::Run)
            .map_err(|e| anyhow::anyhow!("an LZMA block does not decompress: {e}"))?;
        let consumed = (stream.total_in() - before_in) as usize;
        let produced = (stream.total_out() - before_out) as usize;
        hdr_pos += consumed;
        out_pos += produced;
        if status == Status::StreamEnd {
            if out_pos == dst.len() {
                return Ok(());
            }
            break;
        }
        if consumed == 0 && produced == 0 {
            bail!("an LZMA block does not decompress: stalled reading header");
        }
    }
    if dst.is_empty() {
        return Ok(());
    }

    let payload = &data[5..];
    let mut in_pos = 0usize;
    loop {
        let before_in = stream.total_in();
        let before_out = stream.total_out();
        let action = if in_pos >= payload.len() {
            Action::Finish
        } else {
            Action::Run
        };
        let status = stream
            .process(&payload[in_pos..], &mut dst[out_pos..], action)
            .map_err(|e| anyhow::anyhow!("an LZMA block does not decompress: {e}"))?;
        let consumed = (stream.total_in() - before_in) as usize;
        let produced = (stream.total_out() - before_out) as usize;
        in_pos += consumed;
        out_pos += produced;
        if status == Status::StreamEnd {
            break;
        }
        if out_pos == dst.len() {
            if consumed == 0 {
                break;
            }
            continue;
        }
        if consumed == 0 && produced == 0 {
            bail!(
                "an LZMA block does not decompress: truncated stream ({out_pos} of {} bytes decoded)",
                dst.len()
            );
        }
    }
    if out_pos != dst.len() {
        bail!(
            "an LZMA block does not decompress: expected {} bytes, got {out_pos}",
            dst.len()
        );
    }
    Ok(())
}

/// Pure-Rust LZMA1 UnityFS block fallback when `native-lzma` is disabled (lightweight/mobile builds).
#[cfg(not(feature = "native-lzma"))]
fn decompress_lzma_into(data: &[u8], dst: &mut [u8]) -> Result<()> {
    let mut out = Vec::with_capacity(dst.len());
    let options = lzma_rs::decompress::Options {
        unpacked_size: lzma_rs::decompress::UnpackedSize::UseProvided(Some(dst.len() as u64)),
        ..Default::default()
    };
    lzma_rs::lzma_decompress_with_options(&mut std::io::Cursor::new(data), &mut out, &options)
        .map_err(|e| anyhow::anyhow!("an LZMA block does not decompress: {e}"))?;
    if out.len() != dst.len() {
        bail!(
            "an LZMA block does not decompress: expected {} bytes, got {}",
            dst.len(),
            out.len()
        );
    }
    dst.copy_from_slice(&out);
    Ok(())
}

/// Decompresses a block by its compression (the low six flag bits: 0 none, 1 LZMA, 2 LZ4, 3 LZ4HC)
/// directly into `dst` (which must have length equal to the block's uncompressed size).
fn decompress_into(data: &[u8], compression: u32, dst: &mut [u8]) -> Result<()> {
    match compression {
        0 => {
            if data.len() != dst.len() {
                bail!(
                    "an uncompressed block has {} stored bytes, expected {}",
                    data.len(),
                    dst.len()
                );
            }
            dst.copy_from_slice(data);
            Ok(())
        }
        1 => decompress_lzma_into(data, dst),
        2 | 3 => {
            let written = lz4_flex::block::decompress_into(data, dst)
                .map_err(|e| anyhow::anyhow!("an LZ4 block does not decompress: {e}"))?;
            if written != dst.len() {
                bail!(
                    "an LZ4 block decompressed to {written} bytes, expected {}",
                    dst.len()
                );
            }
            Ok(())
        }
        other => bail!("blocks compressed with method {other} are not supported"),
    }
}

/// Decompresses a block into a newly allocated `Vec<u8>`.
fn decompress(data: &[u8], compression: u32, size: usize) -> Result<Vec<u8>> {
    if compression == 0 {
        if data.len() != size {
            bail!(
                "an uncompressed block has {} stored bytes, expected {size}",
                data.len()
            );
        }
        return Ok(data.to_vec());
    }
    let mut out = vec![0u8; size];
    decompress_into(data, compression, &mut out)?;
    Ok(out)
}

/// A block of an archive: its uncompressed and stored sizes and its flags (the low six bits are
/// the compression, 0x40 marks a streamed block).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Block {
    pub size: u32,
    pub stored: u32,
    pub flags: u16,
}

/// A file of an archive's directory: where it lies in the content, its flags and path.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Node {
    pub offset: i64,
    pub size: i64,
    pub flags: u32,
    pub path: String,
}

/// A UnityFS archive as stored: its header strings, its block and directory information and
/// where its data blocks start.
#[allow(dead_code)]
#[derive(Debug, Clone)]
pub struct Layout {
    pub version: u32,
    pub player: String,
    pub unity_version: String,
    /// The header's bytes, aligned as the format aligns it.
    pub header_size: usize,
    pub blocks: Vec<Block>,
    pub nodes: Vec<Node>,
    pub data_start: usize,
}

/// A nonzero CRC that does not match an archive's uncompressed content.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct CrcMismatch {
    pub expected: u32,
    pub actual: u32,
}

impl std::fmt::Display for CrcMismatch {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(
            f,
            "CRC mismatch: the AssetBundle's uncompressed content has CRC {}, not the expected {}",
            self.actual, self.expected
        )
    }
}

impl std::error::Error for CrcMismatch {}

struct ParsedHeader {
    version: u32,
    player: String,
    unity_version: String,
    compressed_info: usize,
    uncompressed_info: usize,
    flags: u32,
    header_size: usize,
    data_start: usize,
}

impl ParsedHeader {
    fn read(data: &[u8]) -> Result<Self> {
        let mut r = Reader { data, at: 0 };
        let signature = r.cstring()?;
        if signature != "UnityFS" {
            bail!(
                "not a UnityFS AssetBundle (signature {signature:?}; UnityWeb and UnityRaw bundles are not supported)"
            );
        }
        let version = r.u32()?;
        if !(6..=8).contains(&version) {
            bail!("UnityFS format {version} is not supported");
        }
        let player = r.cstring()?;
        let unity_version = r.cstring()?;
        let _size = r.i64()?;
        let compressed_info = r.u32()? as usize;
        let uncompressed_info = r.u32()? as usize;
        let flags = r.u32()?;
        if version >= 7 {
            r.align(16);
        }
        let header_size = r.at;
        let info_at_end = flags & 0x80 != 0;
        let mut data_start = if info_at_end {
            header_size
        } else {
            header_size
                .checked_add(compressed_info)
                .context("truncated bundle")?
        };
        if flags & 0x200 != 0 {
            data_start = data_start.div_ceil(16) * 16;
        }
        Ok(Self {
            version,
            player,
            unity_version,
            compressed_info,
            uncompressed_info,
            flags,
            header_size,
            data_start,
        })
    }
}

fn read_exact_at_offset(file: &File, offset: u64, buf: &mut [u8]) -> Result<()> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::FileExt;
        file.read_exact_at(buf, offset).map_err(|e| {
            if e.kind() == std::io::ErrorKind::UnexpectedEof {
                anyhow::anyhow!("truncated bundle")
            } else {
                e.into()
            }
        })
    }
    #[cfg(not(unix))]
    {
        use std::io::{Read, Seek, SeekFrom};
        let mut handle = file.try_clone()?;
        handle.seek(SeekFrom::Start(offset))?;
        handle.read_exact(buf).map_err(|e| {
            if e.kind() == std::io::ErrorKind::UnexpectedEof {
                anyhow::anyhow!("truncated bundle")
            } else {
                e.into()
            }
        })
    }
}

/// Minimum total uncompressed size before `Archive` uses lazy chunked reading instead of eager
/// single-buffer decoding (for tiny archives eager decoding avoids holding an open file descriptor).
const LAZY_ARCHIVE_THRESHOLD: u64 = 256 * 1024;
/// Maximum uncompressed bytes kept across ALL open chunked `Archive`s in the global bounded
/// decoded-block cache (prevents O(N_bundles * 16 MiB) RAM blowup with hundreds of Addressables).
const GLOBAL_CHUNK_CACHE_MAX_BYTES: usize = 16 * 1024 * 1024;
/// Maximum uncompressed bytes decompressed per streaming batch during chunked CRC verification.
const CRC_VERIFY_BATCH_BYTES: usize = 4 * 1024 * 1024;
/// Minimum blocks / uncompressed bytes before `Layout::content_from_blocks` fans out across rayon.
#[cfg(feature = "parallel")]
const PARALLEL_BLOCK_THRESHOLD: usize = 4;
#[cfg(feature = "parallel")]
const PARALLEL_BYTES_THRESHOLD: usize = 512 * 1024;

impl Layout {
    fn from_header_and_info(header: ParsedHeader, info_bytes: &[u8]) -> Result<Layout> {
        let info = decompress(info_bytes, header.flags & 0x3f, header.uncompressed_info)?;
        let mut ir = Reader {
            data: &info,
            at: 16,
        };
        let block_count = ir.u32()? as usize;
        let mut blocks = Vec::with_capacity(block_count.min(info.len()));
        for _ in 0..block_count {
            blocks.push(Block {
                size: ir.u32()?,
                stored: ir.u32()?,
                flags: ir.u16()?,
            });
        }
        let node_count = ir.u32()? as usize;
        let mut nodes = Vec::with_capacity(node_count.min(info.len()));
        for _ in 0..node_count {
            nodes.push(Node {
                offset: ir.i64()?,
                size: ir.i64()?,
                flags: ir.u32()?,
                path: ir.cstring()?,
            });
        }
        Ok(Layout {
            version: header.version,
            player: header.player,
            unity_version: header.unity_version,
            header_size: header.header_size,
            blocks,
            nodes,
            data_start: header.data_start,
        })
    }

    pub fn read(data: &[u8]) -> Result<Layout> {
        let header = ParsedHeader::read(data)?;
        let info_at_end = header.flags & 0x80 != 0;
        let info_bytes = if info_at_end {
            data.len()
                .checked_sub(header.compressed_info)
                .and_then(|start| data.get(start..))
                .context("truncated bundle")?
        } else {
            header
                .header_size
                .checked_add(header.compressed_info)
                .and_then(|end| data.get(header.header_size..end))
                .context("truncated bundle")?
        };
        Self::from_header_and_info(header, info_bytes)
    }

    /// Reads only the UnityFS header and block/directory info table from an open file at `offset`.
    pub fn read_from_file(file: &File, offset: u64, file_len: u64) -> Result<Layout> {
        let archive_len = file_len
            .checked_sub(offset)
            .context("the offset lies past the file's end")?;
        let head_len = (archive_len.min(4096)) as usize;
        let mut head = vec![0u8; head_len];
        if head_len > 0 {
            read_exact_at_offset(file, offset, &mut head)?;
        }
        let header = ParsedHeader::read(&head)?;
        let info_at_end = header.flags & 0x80 != 0;
        let compressed_info = header.compressed_info as u64;
        if info_at_end {
            let rel_start = archive_len
                .checked_sub(compressed_info)
                .context("truncated bundle")?;
            let mut info_buf = vec![0u8; header.compressed_info];
            if !info_buf.is_empty() {
                read_exact_at_offset(file, offset + rel_start, &mut info_buf)?;
            }
            Self::from_header_and_info(header, &info_buf)
        } else {
            let rel_start = header.header_size as u64;
            let rel_end = rel_start
                .checked_add(compressed_info)
                .filter(|&end| end <= archive_len)
                .context("truncated bundle")?;
            if rel_end <= head.len() as u64 {
                let start = header.header_size;
                Self::from_header_and_info(header, &head[start..rel_end as usize])
            } else {
                let mut info_buf = vec![0u8; header.compressed_info];
                if !info_buf.is_empty() {
                    read_exact_at_offset(file, offset + rel_start, &mut info_buf)?;
                }
                Self::from_header_and_info(header, &info_buf)
            }
        }
    }

    /// Whether the blocks can be read on demand by offset (LZ4/uncompressed blocks larger than
    /// [`LAZY_ARCHIVE_THRESHOLD`]). Nonzero CRC is verified via bounded streaming batches before
    /// constructing a chunked archive so CRC-checked Addressables stay lazy without retaining full
    /// uncompressed buffers in RAM.
    fn is_chunk_seekable(&self, total_uncompressed: u64) -> bool {
        total_uncompressed > LAZY_ARCHIVE_THRESHOLD
            && self
                .blocks
                .iter()
                .all(|b| matches!(b.flags & 0x3f, 0 | 2 | 3))
    }

    /// Validates block compression methods, stored byte bounds against `archive_len`, and
    /// directory node ranges, returning `(total_stored_bytes, total_uncompressed_bytes)`.
    pub fn validate(&self, archive_len: u64) -> Result<(u64, u64)> {
        let mut total_stored = 0u64;
        let mut total_uncompressed = 0u64;
        for block in &self.blocks {
            let compression = (block.flags & 0x3f) as u32;
            match compression {
                0 => {
                    if block.stored != block.size {
                        bail!(
                            "an uncompressed block has {} stored bytes, expected {}",
                            block.stored,
                            block.size
                        );
                    }
                }
                1..=3 => {}
                other => bail!("blocks compressed with method {other} are not supported"),
            }
            total_stored = total_stored
                .checked_add(u64::from(block.stored))
                .context("bundle size overflow")?;
            total_uncompressed = total_uncompressed
                .checked_add(u64::from(block.size))
                .context("bundle size overflow")?;
        }
        let blocks_end = (self.data_start as u64)
            .checked_add(total_stored)
            .context("truncated bundle")?;
        if blocks_end > archive_len {
            bail!("truncated bundle");
        }
        for node in &self.nodes {
            if node.offset < 0 || node.size < 0 {
                bail!("bundle file {} lies past the data", node.path);
            }
            let end = (node.offset as u64)
                .checked_add(node.size as u64)
                .with_context(|| format!("bundle file {} lies past the data", node.path))?;
            if end > total_uncompressed {
                bail!("bundle file {} lies past the data", node.path);
            }
        }
        Ok((total_stored, total_uncompressed))
    }

    /// The data blocks decompressed, in order. A nonzero `crc` is checked against them (CRC-32,
    /// IEEE, zlib's), as they decompress: no second pass, no extra copy.
    pub fn content(&self, data: &[u8], crc: u32) -> Result<Vec<u8>> {
        let blocks_slice = data.get(self.data_start..).context("truncated bundle")?;
        self.content_from_blocks(blocks_slice, crc)
    }

    /// Decompresses all blocks starting at offset 0 of `blocks_data` into one contiguous buffer,
    /// validating `crc` when nonzero. Multi-block archives parallelize decompression and per-block
    /// CRC-32 hashing (combined in block order via [`crc32fast::Hasher::combine`]) when the
    /// `parallel` feature is enabled.
    pub fn content_from_blocks(&self, blocks_data: &[u8], crc: u32) -> Result<Vec<u8>> {
        let mut total_uncompressed = 0usize;
        let mut total_stored = 0usize;
        for block in &self.blocks {
            total_uncompressed = total_uncompressed
                .checked_add(block.size as usize)
                .context("bundle size overflow")?;
            total_stored = total_stored
                .checked_add(block.stored as usize)
                .context("bundle size overflow")?;
        }
        if total_stored > blocks_data.len() {
            bail!("truncated bundle");
        }
        let mut stream = vec![0u8; total_uncompressed];

        #[cfg(feature = "parallel")]
        let use_parallel = self.blocks.len() >= PARALLEL_BLOCK_THRESHOLD
            && total_uncompressed >= PARALLEL_BYTES_THRESHOLD;
        #[cfg(not(feature = "parallel"))]
        let use_parallel = false;

        if use_parallel {
            #[cfg(feature = "parallel")]
            {
                use rayon::prelude::*;

                let mut tasks: Vec<(&[u8], u32, &mut [u8])> = Vec::with_capacity(self.blocks.len());
                let mut stored_at = 0usize;
                let mut rest = stream.as_mut_slice();
                for block in &self.blocks {
                    let stored_len = block.stored as usize;
                    let src = &blocks_data[stored_at..stored_at + stored_len];
                    stored_at += stored_len;
                    let (dst, tail) = rest.split_at_mut(block.size as usize);
                    rest = tail;
                    tasks.push((src, (block.flags & 0x3f) as u32, dst));
                }

                if crc == 0 {
                    tasks
                        .into_par_iter()
                        .try_for_each(|(src, comp, dst)| decompress_into(src, comp, dst))?;
                } else {
                    let hashers: Vec<crc32fast::Hasher> = tasks
                        .into_par_iter()
                        .map(|(src, comp, dst)| -> Result<crc32fast::Hasher> {
                            decompress_into(src, comp, dst)?;
                            let mut h = crc32fast::Hasher::new();
                            h.update(dst);
                            Ok(h)
                        })
                        .collect::<Result<Vec<_>>>()?;
                    let mut combined = crc32fast::Hasher::new();
                    for h in &hashers {
                        combined.combine(h);
                    }
                    let actual = combined.finalize();
                    if actual != crc {
                        return Err(CrcMismatch {
                            expected: crc,
                            actual,
                        }
                        .into());
                    }
                }
                return Ok(stream);
            }
        }

        let mut hasher = (crc != 0).then(crc32fast::Hasher::new);
        let mut stored_at = 0usize;
        let mut out_at = 0usize;
        for block in &self.blocks {
            let stored_len = block.stored as usize;
            let unpacked_len = block.size as usize;
            let bytes = blocks_data
                .get(stored_at..stored_at + stored_len)
                .context("truncated bundle")?;
            stored_at += stored_len;
            let dst = &mut stream[out_at..out_at + unpacked_len];
            decompress_into(bytes, (block.flags & 0x3f) as u32, dst)?;
            if let Some(hasher) = &mut hasher {
                hasher.update(dst);
            }
            out_at += unpacked_len;
        }
        if let Some(hasher) = hasher {
            let actual = hasher.finalize();
            if actual != crc {
                return Err(CrcMismatch {
                    expected: crc,
                    actual,
                }
                .into());
            }
        }
        Ok(stream)
    }
}

/// Source of raw bytes for a stream inside a bundle (`.resS` / `.resource`).
trait StreamSource {
    fn stream_bytes(&self, path: &str, offset: usize, size: usize) -> Option<Cow<'_, [u8]>>;
}

impl StreamSource for Bundle {
    fn stream_bytes(&self, path: &str, offset: usize, size: usize) -> Option<Cow<'_, [u8]>> {
        self.stream(path, offset, size).map(Cow::Borrowed)
    }
}

enum ChunkSource {
    #[cfg(unix)]
    File {
        file: File,
        base_offset: u64,
    },
    Memory(Vec<u8>),
}

impl ChunkSource {
    #[cfg(unix)]
    fn read_exact_at(&self, rel_offset: u64, dst: &mut [u8]) -> Result<()> {
        match self {
            #[cfg(unix)]
            ChunkSource::File { file, base_offset } => {
                read_exact_at_offset(file, base_offset + rel_offset, dst)
            }
            ChunkSource::Memory(bytes) => {
                let start = usize::try_from(rel_offset).context("truncated bundle")?;
                let end = start.checked_add(dst.len()).context("truncated bundle")?;
                let src = bytes.get(start..end).context("truncated bundle")?;
                dst.copy_from_slice(src);
                Ok(())
            }
        }
    }
}

type BlockCacheKey = (u64, usize);

#[derive(Default)]
struct GlobalBlockCache {
    entries: HashMap<BlockCacheKey, Arc<[u8]>>,
    order: VecDeque<BlockCacheKey>,
    bytes: usize,
}

impl GlobalBlockCache {
    fn get(&self, key: BlockCacheKey) -> Option<Arc<[u8]>> {
        self.entries.get(&key).cloned()
    }

    fn insert(&mut self, key: BlockCacheKey, data: Arc<[u8]>) {
        if self.entries.contains_key(&key) || data.len() > GLOBAL_CHUNK_CACHE_MAX_BYTES {
            return;
        }
        while self.bytes + data.len() > GLOBAL_CHUNK_CACHE_MAX_BYTES {
            let Some(oldest) = self.order.pop_front() else {
                break;
            };
            if let Some(evicted) = self.entries.remove(&oldest) {
                self.bytes = self.bytes.saturating_sub(evicted.len());
            }
        }
        self.bytes += data.len();
        self.entries.insert(key, data);
        self.order.push_back(key);
    }

    fn purge_archive(&mut self, archive_id: u64) {
        let mut removed = false;
        self.entries.retain(|&(id, _), data| {
            if id == archive_id {
                self.bytes = self.bytes.saturating_sub(data.len());
                removed = true;
                false
            } else {
                true
            }
        });
        if removed {
            self.order.retain(|&(id, _)| id != archive_id);
        }
    }
}

fn global_block_cache() -> &'static Mutex<GlobalBlockCache> {
    static CACHE: OnceLock<Mutex<GlobalBlockCache>> = OnceLock::new();
    CACHE.get_or_init(|| Mutex::new(GlobalBlockCache::default()))
}

fn next_chunked_archive_id() -> u64 {
    static NEXT: AtomicU64 = AtomicU64::new(1);
    NEXT.fetch_add(1, Ordering::Relaxed)
}

struct ChunkedArchive {
    archive_id: u64,
    blocks: Vec<Block>,
    block_stored_offsets: Vec<u64>,
    block_uncompressed_offsets: Vec<u64>,
    total_uncompressed: u64,
    source: ChunkSource,
}

impl Drop for ChunkedArchive {
    fn drop(&mut self) {
        global_block_cache()
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .purge_archive(self.archive_id);
    }
}

impl ChunkedArchive {
    fn new(layout: &Layout, total_uncompressed: u64, source: ChunkSource) -> Self {
        let mut stored_offsets = Vec::with_capacity(layout.blocks.len());
        let mut unpacked_offsets = Vec::with_capacity(layout.blocks.len());
        let mut stored_cursor = layout.data_start as u64;
        let mut unpacked_cursor = 0u64;
        for block in &layout.blocks {
            stored_offsets.push(stored_cursor);
            unpacked_offsets.push(unpacked_cursor);
            stored_cursor += u64::from(block.stored);
            unpacked_cursor += u64::from(block.size);
        }
        Self {
            archive_id: next_chunked_archive_id(),
            blocks: layout.blocks.clone(),
            block_stored_offsets: stored_offsets,
            block_uncompressed_offsets: unpacked_offsets,
            total_uncompressed,
            source,
        }
    }

    fn decode_cached_block(&self, idx: usize) -> Result<Arc<[u8]>> {
        let key = (self.archive_id, idx);
        if let Some(hit) = global_block_cache()
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get(key)
        {
            return Ok(hit);
        }
        let block = self.blocks[idx];
        let mut decoded = vec![0u8; block.size as usize];
        let compression = (block.flags & 0x3f) as u32;
        match &self.source {
            ChunkSource::Memory(bytes) => {
                let start = self.block_stored_offsets[idx] as usize;
                let end = start + block.stored as usize;
                let src = bytes.get(start..end).context("truncated bundle")?;
                decompress_into(src, compression, &mut decoded)?;
            }
            #[cfg(unix)]
            ChunkSource::File { .. } => {
                if compression == 0 {
                    self.source
                        .read_exact_at(self.block_stored_offsets[idx], &mut decoded)?;
                } else {
                    let mut raw = vec![0u8; block.stored as usize];
                    self.source
                        .read_exact_at(self.block_stored_offsets[idx], &mut raw)?;
                    decompress_into(&raw, compression, &mut decoded)?;
                }
            }
        }
        let arc: Arc<[u8]> = Arc::from(decoded);
        global_block_cache()
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .insert(key, arc.clone());
        Ok(arc)
    }

    fn read_range(&self, offset: u64, size: usize) -> Result<Vec<u8>> {
        if size == 0 {
            return Ok(Vec::new());
        }
        let end = offset
            .checked_add(size as u64)
            .filter(|&e| e <= self.total_uncompressed)
            .context("bundle slice lies past the data")?;
        let first = self
            .block_uncompressed_offsets
            .partition_point(|&start| start <= offset)
            .saturating_sub(1);
        let last = self
            .block_uncompressed_offsets
            .partition_point(|&start| start < end)
            .saturating_sub(1);

        let span = last - first + 1;
        // Large contiguous reads (e.g. a multi-MB serialized CAB file or texture stream) read the
        // stored block span in one I/O and decompress across rayon without thrashing the block cache.
        if span >= 4 {
            let stored_start = self.block_stored_offsets[first];
            let stored_end = self.block_stored_offsets[last] + u64::from(self.blocks[last].stored);
            let raw_storage: Cow<'_, [u8]> = match &self.source {
                ChunkSource::Memory(bytes) => Cow::Borrowed(
                    bytes
                        .get(stored_start as usize..stored_end as usize)
                        .context("truncated bundle")?,
                ),
                #[cfg(unix)]
                ChunkSource::File { .. } => {
                    let stored_len = usize::try_from(stored_end - stored_start)
                        .context("bundle read size overflow")?;
                    let mut buf = vec![0u8; stored_len];
                    self.source.read_exact_at(stored_start, &mut buf)?;
                    Cow::Owned(buf)
                }
            };
            let raw_slice: &[u8] = &raw_storage;

            let mut out = vec![0u8; size];
            let first_block_start = self.block_uncompressed_offsets[first];
            let first_skip = (offset - first_block_start) as usize;
            let last_block_start = self.block_uncompressed_offsets[last];
            let last_take = (end - last_block_start) as usize;

            let first_len = self.blocks[first].size as usize - first_skip;
            let (first_dst, after_first) = out.split_at_mut(first_len);
            let last_is_full = last_take == self.blocks[last].size as usize;
            let (mid_dst, last_dst) = if last_is_full {
                (after_first, &mut [][..])
            } else {
                after_first.split_at_mut(after_first.len() - last_take)
            };

            // First block (possibly partial prefix).
            let mut cursor = 0usize;
            {
                let b = self.blocks[first];
                let src = &raw_slice[cursor..cursor + b.stored as usize];
                cursor += b.stored as usize;
                let comp = (b.flags & 0x3f) as u32;
                if first_skip == 0 {
                    decompress_into(src, comp, first_dst)?;
                } else {
                    let mut tmp = vec![0u8; b.size as usize];
                    decompress_into(src, comp, &mut tmp)?;
                    first_dst.copy_from_slice(&tmp[first_skip..]);
                }
            }

            // Full interior blocks (plus last block when it ends on a block boundary).
            let mid_end = if last_is_full { last + 1 } else { last };
            #[cfg(feature = "parallel")]
            {
                use rayon::prelude::*;
                let mut tasks: Vec<(&[u8], u32, &mut [u8])> =
                    Vec::with_capacity(mid_end - (first + 1));
                let mut rest = mid_dst;
                for b in &self.blocks[first + 1..mid_end] {
                    let src = &raw_slice[cursor..cursor + b.stored as usize];
                    cursor += b.stored as usize;
                    let (dst, tail) = rest.split_at_mut(b.size as usize);
                    rest = tail;
                    tasks.push((src, (b.flags & 0x3f) as u32, dst));
                }
                tasks
                    .into_par_iter()
                    .try_for_each(|(src, comp, dst)| decompress_into(src, comp, dst))?;
            }
            #[cfg(not(feature = "parallel"))]
            {
                let mut rest = mid_dst;
                for b in &self.blocks[first + 1..mid_end] {
                    let src = &raw_slice[cursor..cursor + b.stored as usize];
                    cursor += b.stored as usize;
                    let (dst, tail) = rest.split_at_mut(b.size as usize);
                    rest = tail;
                    decompress_into(src, (b.flags & 0x3f) as u32, dst)?;
                }
            }

            // Partial trailing block, if any.
            if !last_is_full {
                let b = self.blocks[last];
                let src = &raw_slice[cursor..cursor + b.stored as usize];
                let mut tmp = vec![0u8; b.size as usize];
                decompress_into(src, (b.flags & 0x3f) as u32, &mut tmp)?;
                last_dst.copy_from_slice(&tmp[..last_take]);
            }
            return Ok(out);
        }

        // Small read (1..3 blocks): use bounded FIFO block cache so neighboring stream slices reuse
        // already-decompressed 128 KiB blocks.
        let mut out = Vec::with_capacity(size);
        let mut remaining = size;
        let mut cur_offset = offset;
        for idx in first..=last {
            let block_start = self.block_uncompressed_offsets[idx];
            let block_data = self.decode_cached_block(idx)?;
            let in_block = (cur_offset - block_start) as usize;
            let take = remaining.min(block_data.len() - in_block);
            out.extend_from_slice(&block_data[in_block..in_block + take]);
            cur_offset += take as u64;
            remaining -= take;
        }
        Ok(out)
    }
}

enum ArchiveStorage {
    /// Single contiguous decompressed stream shared across all nodes with zero per-file copies.
    Eager(Vec<u8>),
    /// On-demand chunked UnityFS reader (LZ4/uncompressed, with streaming CRC verification when
    /// `crc != 0`) backed by a globally bounded decoded-block cache.
    Chunked(ChunkedArchive),
}

/// A runtime-opened UnityFS AssetBundle archive.
///
/// For chunk-based archives (uncompressed / LZ4 / LZ4HC), only the header and block/directory info
/// table are read at open time (with nonzero `crc` verified via bounded streaming batches); data
/// blocks decompress on demand through a globally bounded block cache. For LZMA or tiny archives,
/// blocks are decompressed once into a single contiguous buffer.
pub struct Archive {
    pub unity_version: String,
    pub nodes: Vec<Node>,
    storage: ArchiveStorage,
    serialized_indices: Mutex<HashMap<String, Arc<SerializedFileIndex>>>,
}

enum CrcSpanSource<'a> {
    Memory {
        data: &'a [u8],
        base: usize,
    },
    #[cfg(unix)]
    File {
        file: &'a File,
        blocks_base: u64,
    },
}

impl CrcSpanSource<'_> {
    fn read_span<'s>(&'s self, rel: u64, len: usize, scratch: &'s mut Vec<u8>) -> Result<&'s [u8]> {
        match self {
            Self::Memory { data, base } => {
                let start = *base + usize::try_from(rel).context("truncated bundle")?;
                let end = start.checked_add(len).context("truncated bundle")?;
                data.get(start..end).context("truncated bundle")
            }
            #[cfg(unix)]
            Self::File { file, blocks_base } => {
                if scratch.len() < len {
                    scratch.resize(len, 0);
                }
                if len > 0 {
                    read_exact_at_offset(file, *blocks_base + rel, &mut scratch[..len])?;
                }
                Ok(&scratch[..len])
            }
        }
    }
}

fn verify_crc_chunked_blocks(blocks: &[Block], source: &CrcSpanSource<'_>, crc: u32) -> Result<()> {
    if crc == 0 {
        return Ok(());
    }
    let mut combined = crc32fast::Hasher::new();
    let mut idx = 0usize;
    let mut stored_cursor = 0u64;
    let mut stored_scratch: Vec<u8> = Vec::new();
    let mut unpacked_scratch: Vec<u8> = Vec::new();
    while idx < blocks.len() {
        let batch_start = idx;
        let batch_stored_start = stored_cursor;
        let mut batch_stored = 0usize;
        let mut batch_unpacked = 0usize;
        while idx < blocks.len() {
            let b = blocks[idx];
            let next_unpacked = batch_unpacked.saturating_add(b.size as usize);
            if idx > batch_start && next_unpacked > CRC_VERIFY_BATCH_BYTES {
                break;
            }
            batch_stored = batch_stored
                .checked_add(b.stored as usize)
                .context("bundle size overflow")?;
            batch_unpacked = next_unpacked;
            stored_cursor += u64::from(b.stored);
            idx += 1;
        }
        let batch = &blocks[batch_start..idx];
        let raw_span = source.read_span(batch_stored_start, batch_stored, &mut stored_scratch)?;
        let all_uncompressed = batch.iter().all(|b| (b.flags & 0x3f) == 0);
        if all_uncompressed {
            combined.update(&raw_span);
            continue;
        }
        if unpacked_scratch.len() < batch_unpacked {
            unpacked_scratch.resize(batch_unpacked, 0);
        }
        let dst_slice = &mut unpacked_scratch[..batch_unpacked];

        #[cfg(feature = "parallel")]
        let use_parallel =
            batch.len() >= PARALLEL_BLOCK_THRESHOLD && batch_unpacked >= PARALLEL_BYTES_THRESHOLD;
        #[cfg(not(feature = "parallel"))]
        let use_parallel = false;

        if use_parallel {
            #[cfg(feature = "parallel")]
            {
                use rayon::prelude::*;
                let mut tasks: Vec<(&[u8], u32, &mut [u8])> = Vec::with_capacity(batch.len());
                let mut s_at = 0usize;
                let mut rest = dst_slice;
                for b in batch {
                    let s_len = b.stored as usize;
                    let src = &raw_span[s_at..s_at + s_len];
                    s_at += s_len;
                    let (dst, tail) = rest.split_at_mut(b.size as usize);
                    rest = tail;
                    tasks.push((src, (b.flags & 0x3f) as u32, dst));
                }
                let hashers: Vec<crc32fast::Hasher> = tasks
                    .into_par_iter()
                    .map(|(src, comp, dst)| -> Result<crc32fast::Hasher> {
                        decompress_into(src, comp, dst)?;
                        let mut h = crc32fast::Hasher::new();
                        h.update(dst);
                        Ok(h)
                    })
                    .collect::<Result<Vec<_>>>()?;
                for h in &hashers {
                    combined.combine(h);
                }
            }
        } else {
            let mut s_at = 0usize;
            let mut u_at = 0usize;
            for b in batch {
                let s_len = b.stored as usize;
                let u_len = b.size as usize;
                let src = &raw_span[s_at..s_at + s_len];
                s_at += s_len;
                let dst = &mut dst_slice[u_at..u_at + u_len];
                decompress_into(src, (b.flags & 0x3f) as u32, dst)?;
                combined.update(dst);
                u_at += u_len;
            }
        }
    }
    let actual = combined.finalize();
    if actual != crc {
        return Err(CrcMismatch {
            expected: crc,
            actual,
        }
        .into());
    }
    Ok(())
}

fn verify_crc_slice(content: &[u8], crc: u32) -> Result<()> {
    if crc == 0 {
        return Ok(());
    }
    #[cfg(feature = "parallel")]
    let actual = if content.len() >= 1024 * 1024 {
        use rayon::prelude::*;
        let chunk_size = (content.len() / rayon::current_num_threads().max(1)).max(256 * 1024);
        let hashers: Vec<crc32fast::Hasher> = content
            .par_chunks(chunk_size)
            .map(|chunk| {
                let mut h = crc32fast::Hasher::new();
                h.update(chunk);
                h
            })
            .collect();
        let mut combined = crc32fast::Hasher::new();
        for h in &hashers {
            combined.combine(h);
        }
        combined.finalize()
    } else {
        crc32fast::hash(content)
    };
    #[cfg(not(feature = "parallel"))]
    let actual = crc32fast::hash(content);
    if actual != crc {
        return Err(CrcMismatch {
            expected: crc,
            actual,
        }
        .into());
    }
    Ok(())
}

impl Archive {
    fn with_storage(unity_version: String, nodes: Vec<Node>, storage: ArchiveStorage) -> Self {
        Self {
            unity_version,
            nodes,
            storage,
            serialized_indices: Mutex::new(HashMap::new()),
        }
    }

    /// Opens a UnityFS archive from an owned byte buffer (`LoadFromMemory` / `LoadFromStream`).
    pub fn open_bytes(data: Vec<u8>, crc: u32) -> Result<Self> {
        let layout = Layout::read(&data)?;
        let (_, total_uncompressed) = layout.validate(data.len() as u64)?;
        let can_lazy = layout.is_chunk_seekable(total_uncompressed);
        if can_lazy {
            if crc != 0 {
                let source = CrcSpanSource::Memory {
                    data: &data,
                    base: layout.data_start,
                };
                verify_crc_chunked_blocks(&layout.blocks, &source, crc)?;
            }
            let chunked =
                ChunkedArchive::new(&layout, total_uncompressed, ChunkSource::Memory(data));
            return Ok(Self::with_storage(
                layout.unity_version,
                layout.nodes,
                ArchiveStorage::Chunked(chunked),
            ));
        }
        let stream = layout.content(&data, crc)?;
        Ok(Self::with_storage(
            layout.unity_version,
            layout.nodes,
            ArchiveStorage::Eager(stream),
        ))
    }

    /// Opens a UnityFS archive from a borrowed byte slice.
    pub fn open_slice(data: &[u8], crc: u32) -> Result<Self> {
        let layout = Layout::read(data)?;
        let (_, total_uncompressed) = layout.validate(data.len() as u64)?;
        let can_lazy = layout.is_chunk_seekable(total_uncompressed);
        if can_lazy {
            if crc != 0 {
                let source = CrcSpanSource::Memory {
                    data: &data,
                    base: layout.data_start,
                };
                verify_crc_chunked_blocks(&layout.blocks, &source, crc)?;
            }
            let owned: Vec<u8> = data.to_vec();
            let chunked =
                ChunkedArchive::new(&layout, total_uncompressed, ChunkSource::Memory(owned));
            return Ok(Self::with_storage(
                layout.unity_version,
                layout.nodes,
                ArchiveStorage::Chunked(chunked),
            ));
        }
        let stream = layout.content(data, crc)?;
        Ok(Self::with_storage(
            layout.unity_version,
            layout.nodes,
            ArchiveStorage::Eager(stream),
        ))
    }

    /// Opens a UnityFS archive from a file on disk starting at byte `offset`.
    pub fn open_file(path: &Path, offset: u64, crc: u32) -> Result<Self> {
        let file = File::open(path)
            .with_context(|| format!("Unable to open archive file: {}", path.display()))?;
        let file_len = file
            .metadata()
            .with_context(|| format!("Unable to open archive file: {}", path.display()))?
            .len();
        let archive_len = file_len
            .checked_sub(offset)
            .context("the offset lies past the file's end")?;
        let layout = Layout::read_from_file(&file, offset, file_len)?;
        let (total_stored, total_uncompressed) = layout.validate(archive_len)?;

        #[cfg(unix)]
        let can_lazy = layout.is_chunk_seekable(total_uncompressed);
        #[cfg(not(unix))]
        let can_lazy = {
            let _ = total_uncompressed;
            false
        };

        if can_lazy {
            #[cfg(unix)]
            {
                if crc != 0 {
                    let source = CrcSpanSource::File {
                        file: &file,
                        blocks_base: offset + layout.data_start as u64,
                    };
                    verify_crc_chunked_blocks(&layout.blocks, &source, crc)?;
                }
                let chunked = ChunkedArchive::new(
                    &layout,
                    total_uncompressed,
                    ChunkSource::File {
                        file,
                        base_offset: offset,
                    },
                );
                return Ok(Self::with_storage(
                    layout.unity_version,
                    layout.nodes,
                    ArchiveStorage::Chunked(chunked),
                ));
            }
        }

        // Eager path (LZMA or tiny <=256 KiB archive): read only the stored blocks starting at
        // `offset + layout.data_start` directly into one buffer.
        let stored_len = usize::try_from(total_stored).context("bundle size overflow")?;
        let mut raw_blocks = vec![0u8; stored_len];
        if stored_len > 0 {
            read_exact_at_offset(&file, offset + layout.data_start as u64, &mut raw_blocks)?;
        }
        let all_uncompressed = layout.blocks.iter().all(|b| (b.flags & 0x3f) == 0);
        let stream = if all_uncompressed {
            verify_crc_slice(&raw_blocks, crc)?;
            raw_blocks
        } else {
            layout.content_from_blocks(&raw_blocks, crc)?
        };
        Ok(Self::with_storage(
            layout.unity_version,
            layout.nodes,
            ArchiveStorage::Eager(stream),
        ))
    }

    /// Wraps an already-constructed in-memory [`Bundle`] as an [`Archive`].
    pub fn from_bundle(bundle: Bundle) -> Self {
        let total: usize = bundle.files.iter().map(|f| f.data.len()).sum();
        let mut content = Vec::with_capacity(total);
        let mut nodes = Vec::with_capacity(bundle.files.len());
        for f in bundle.files {
            let offset = content.len() as i64;
            let size = f.data.len() as i64;
            content.extend_from_slice(&f.data);
            nodes.push(Node {
                offset,
                size,
                flags: f.flags,
                path: f.path,
            });
        }
        Self::with_storage(bundle.unity_version, nodes, ArchiveStorage::Eager(content))
    }

    fn node(&self, path: &str) -> Option<&Node> {
        self.nodes.iter().find(|n| n.path == path)
    }

    /// Reads the bytes of a file entry inside this archive.
    pub fn file_bytes(&self, path: &str) -> Result<Cow<'_, [u8]>> {
        let node = self
            .node(path)
            .with_context(|| format!("the bundle has no file {path}"))?;
        let offset = node.offset as u64;
        let size = node.size as usize;
        self.slice_bytes(offset, size)
    }

    /// Reads a byte slice from a stream file (`archive:/CAB-…/CAB-….resS` or basename).
    pub fn stream(&self, path: &str, offset: usize, size: usize) -> Option<Cow<'_, [u8]>> {
        let name = path.rsplit('/').next().unwrap_or(path);
        let node = self.node(name)?;
        let node_size = node.size as usize;
        if offset.checked_add(size)? > node_size {
            return None;
        }
        let abs_offset = (node.offset as u64).checked_add(offset as u64)?;
        self.slice_bytes(abs_offset, size).ok()
    }

    fn slice_bytes(&self, offset: u64, size: usize) -> Result<Cow<'_, [u8]>> {
        match &self.storage {
            ArchiveStorage::Eager(content) => {
                let start = usize::try_from(offset).context("bundle slice out of range")?;
                let end = start
                    .checked_add(size)
                    .context("bundle slice out of range")?;
                Ok(Cow::Borrowed(
                    content
                        .get(start..end)
                        .context("bundle slice out of range")?,
                ))
            }
            ArchiveStorage::Chunked(chunked) => Ok(Cow::Owned(chunked.read_range(offset, size)?)),
        }
    }

    /// A serialized file's objects as documents, with texture/mesh/shader conversions applied.
    pub fn documents(&self, path: &str) -> Result<Vec<unbound_yaml::Document>> {
        self.documents_with_texture_mode(path, false)
    }

    /// Like [`documents`](Self::documents), but keeps plain block-compressed textures (DXT/BC/ETC/ASTC)
    /// as their compressed blocks in `image data` instead of expanding every mip to RGBA32 and
    /// duplicating `m_SourceTextureData`. Cuts peak memory by ~8-10x on mobile standalone builds
    /// whose `Texture2D.ReadSerializedBlocks` uploads compressed blocks directly to the GPU.
    pub fn documents_compact(&self, path: &str) -> Result<Vec<unbound_yaml::Document>> {
        self.documents_with_texture_mode(path, true)
    }

    fn documents_with_texture_mode(
        &self,
        path: &str,
        keep_compressed_blocks: bool,
    ) -> Result<Vec<unbound_yaml::Document>> {
        let data = self.file_bytes(path)?;
        let mut docs = crate::serialized::documents_with(&data, external_reference)?;
        prepare_documents_with_mode(self, &mut docs, keep_compressed_blocks)?;
        Ok(docs)
    }

    fn serialized_index(&self, path: &str) -> Result<(u64, usize, Arc<SerializedFileIndex>)> {
        let node = self
            .node(path)
            .with_context(|| format!("the bundle has no file {path}"))?;
        let node_offset = node.offset as u64;
        let node_size = node.size as usize;
        if let Some(hit) = self
            .serialized_indices
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .get(path)
            .cloned()
        {
            return Ok((node_offset, node_size, hit));
        }
        let probe_len = node_size.min(48);
        let probe = self.slice_bytes(node_offset, probe_len)?;
        let header_len = SerializedFileIndex::header_prefix_len(&probe, node_size)?;
        let header = self.slice_bytes(node_offset, header_len)?;
        let index = Arc::new(SerializedFileIndex::parse(&header)?);
        self.serialized_indices
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .insert(path.to_string(), index.clone());
        Ok((node_offset, node_size, index))
    }

    fn read_serialized_slice(
        &self,
        node_offset: u64,
        node_size: usize,
        rel_offset: usize,
        size: usize,
    ) -> Result<Cow<'_, [u8]>> {
        let end = rel_offset
            .checked_add(size)
            .filter(|&e| e <= node_size)
            .context("the object lies outside the file")?;
        let _ = end;
        self.slice_bytes(node_offset + rel_offset as u64, size)
    }

    /// Reads only the metadata objects (`AssetBundle` class 142 and `MonoScript` class 115) of a
    /// serialized file so opening a bundle avoids decoding every asset until one is requested.
    pub fn header_documents(&self, path: &str) -> Result<Vec<unbound_yaml::Document>> {
        let (node_offset, node_size, index) = self.serialized_index(path)?;
        index.documents_with_object_filter(
            |off, len| self.read_serialized_slice(node_offset, node_size, off, len),
            external_reference,
            |class_id, _| class_id == 142 || class_id == 115,
        )
    }

    /// Reads only the objects whose `path_id` is in `ids`, with texture/mesh/shader conversions
    /// applied, so `AssetBundle.LoadAsset` can load one asset and its preload closure without
    /// decoding every other asset in a large bundle.
    pub fn documents_for_ids(
        &self,
        path: &str,
        ids: &[i64],
    ) -> Result<Vec<unbound_yaml::Document>> {
        self.documents_for_ids_with_texture_mode(path, ids, false)
    }

    /// Like [`documents_for_ids`](Self::documents_for_ids), keeping plain block-compressed
    /// textures in their compressed block representation for direct GPU block upload.
    pub fn documents_for_ids_compact(
        &self,
        path: &str,
        ids: &[i64],
    ) -> Result<Vec<unbound_yaml::Document>> {
        self.documents_for_ids_with_texture_mode(path, ids, true)
    }

    fn documents_for_ids_with_texture_mode(
        &self,
        path: &str,
        ids: &[i64],
        keep_compressed_blocks: bool,
    ) -> Result<Vec<unbound_yaml::Document>> {
        if ids.is_empty() {
            return Ok(Vec::new());
        }
        let wanted: HashSet<i64> = ids.iter().copied().collect();
        let (node_offset, node_size, index) = self.serialized_index(path)?;
        let mut docs = index.documents_with_object_filter(
            |off, len| self.read_serialized_slice(node_offset, node_size, off, len),
            external_reference,
            |_, path_id| wanted.contains(&path_id),
        )?;
        prepare_documents_with_mode(self, &mut docs, keep_compressed_blocks)?;
        Ok(docs)
    }

    /// Reads the transitive local PPtr closure reachable from `seeds` (skipping IDs in `skip` and
    /// bundle header objects 142/115), applying texture/mesh/shader conversions without touching
    /// unrelated objects in the serialized file.
    pub fn documents_for_closure(
        &self,
        path: &str,
        seeds: &[i64],
        skip: &[i64],
    ) -> Result<Vec<unbound_yaml::Document>> {
        let skip_set: HashSet<i64> = skip.iter().copied().collect();
        self.documents_for_closure_with_skip_set(path, seeds, &skip_set)
    }

    /// Like [`documents_for_closure`](Self::documents_for_closure), accepting a pre-built skip set
    /// so callers tracking decoded IDs per open archive avoid rebuilding the set per call.
    pub fn documents_for_closure_with_skip_set(
        &self,
        path: &str,
        seeds: &[i64],
        skip: &HashSet<i64>,
    ) -> Result<Vec<unbound_yaml::Document>> {
        self.documents_for_closure_with_texture_mode(path, seeds, skip, false)
    }

    /// Like [`documents_for_closure`](Self::documents_for_closure), keeping plain block-compressed
    /// textures in their compressed block representation for direct GPU block upload.
    pub fn documents_for_closure_compact(
        &self,
        path: &str,
        seeds: &[i64],
        skip: &[i64],
    ) -> Result<Vec<unbound_yaml::Document>> {
        let skip_set: HashSet<i64> = skip.iter().copied().collect();
        self.documents_for_closure_compact_with_skip_set(path, seeds, &skip_set)
    }

    /// Like [`documents_for_closure_compact`](Self::documents_for_closure_compact), accepting a
    /// pre-built skip set.
    pub fn documents_for_closure_compact_with_skip_set(
        &self,
        path: &str,
        seeds: &[i64],
        skip: &HashSet<i64>,
    ) -> Result<Vec<unbound_yaml::Document>> {
        self.documents_for_closure_with_texture_mode(path, seeds, skip, true)
    }

    fn documents_for_closure_with_texture_mode(
        &self,
        path: &str,
        seeds: &[i64],
        skip: &HashSet<i64>,
        keep_compressed_blocks: bool,
    ) -> Result<Vec<unbound_yaml::Document>> {
        if seeds.is_empty() {
            return Ok(Vec::new());
        }
        let (node_offset, node_size, index) = self.serialized_index(path)?;
        let mut docs = index.documents_for_closure(
            |off, len| self.read_serialized_slice(node_offset, node_size, off, len),
            external_reference,
            seeds,
            skip,
        )?;
        prepare_documents_with_mode(self, &mut docs, keep_compressed_blocks)?;
        Ok(docs)
    }
}

/// Parsed mode for a `bundle:[header:|ids:|closure:]<id>/<file>[#...]` document request key.
#[derive(Debug, PartialEq, Eq)]
pub enum DocumentsRequest {
    Full,
    Header,
    Ids(Vec<i64>),
    Closure { seeds: Vec<i64>, skip: Vec<i64> },
}

/// Parses a bundle document request key (with or without a leading `bundle:` prefix) shared
/// between desktop (`unbound-runtime`) and mobile (`unbound-mobile-runtime`) bundle registries.
pub fn parse_documents_key(key: &str) -> Result<(u64, &str, DocumentsRequest)> {
    fn parse_id_list(text: &str) -> Result<Vec<i64>> {
        let mut ids = Vec::new();
        for part in text.split(',').filter(|s| !s.is_empty()) {
            ids.push(part.parse::<i64>().context("bad bundle object path_id")?);
        }
        Ok(ids)
    }
    let key = key.strip_prefix("bundle:").unwrap_or(key);
    let (mode, rest) = if let Some(rest) = key.strip_prefix("header:") {
        (DocumentsRequest::Header, rest)
    } else if let Some(rest) = key.strip_prefix("closure:") {
        let (target, spec) = rest
            .rsplit_once('#')
            .context("a bundle closure key is bundle:closure:<id>/<file>#<seeds>[|<skip>]")?;
        let (seeds_str, skip_str) = spec.split_once('|').unwrap_or((spec, ""));
        (
            DocumentsRequest::Closure {
                seeds: parse_id_list(seeds_str)?,
                skip: parse_id_list(skip_str)?,
            },
            target,
        )
    } else if let Some(rest) = key.strip_prefix("ids:") {
        let (target, ids_str) = rest
            .rsplit_once('#')
            .context("a bundle ids key is bundle:ids:<id>/<file>#<id1>,<id2>,...")?;
        (DocumentsRequest::Ids(parse_id_list(ids_str)?), target)
    } else {
        (DocumentsRequest::Full, key)
    };
    let (id_str, file) = rest
        .split_once('/')
        .context("a bundle document key is bundle:<id>/<file>")?;
    let id: u64 = id_str.parse().context("a bundle id is a number")?;
    Ok((id, file, mode))
}

/// An open [`Archive`] paired with per-file tracking of object IDs already returned by
/// `bundle:closure:` requests so incremental selective loads skip shared dependencies in O(1)
/// amortized work without re-serializing all loaded IDs across FFI on every call.
pub struct OpenBundle {
    pub archive: Arc<Archive>,
    closure_decoded: Mutex<HashMap<String, Arc<RwLock<HashSet<i64>>>>>,
}

impl OpenBundle {
    pub fn new(archive: Archive) -> Self {
        Self {
            archive: Arc::new(archive),
            closure_decoded: Mutex::new(HashMap::new()),
        }
    }

    pub fn documents_for_request(
        &self,
        file: &str,
        mode: DocumentsRequest,
        compact: bool,
    ) -> Result<Vec<unbound_yaml::Document>> {
        match mode {
            DocumentsRequest::Header => self.archive.header_documents(file),
            DocumentsRequest::Ids(ids) => {
                if compact {
                    self.archive.documents_for_ids_compact(file, &ids)
                } else {
                    self.archive.documents_for_ids(file, &ids)
                }
            }
            DocumentsRequest::Full => {
                if compact {
                    self.archive.documents_compact(file)
                } else {
                    self.archive.documents(file)
                }
            }
            DocumentsRequest::Closure { seeds, skip } => {
                if seeds.is_empty() {
                    return Ok(Vec::new());
                }
                let decoded_lock = {
                    let mut map = self
                        .closure_decoded
                        .lock()
                        .unwrap_or_else(|e| e.into_inner());
                    map.entry(file.to_string())
                        .or_insert_with(|| Arc::new(RwLock::new(HashSet::new())))
                        .clone()
                };
                let docs = {
                    let seen = decoded_lock.read().unwrap_or_else(|e| e.into_inner());
                    if skip.is_empty() {
                        if compact {
                            self.archive
                                .documents_for_closure_compact_with_skip_set(file, &seeds, &seen)?
                        } else {
                            self.archive
                                .documents_for_closure_with_skip_set(file, &seeds, &seen)?
                        }
                    } else {
                        let mut combined = HashSet::with_capacity(seen.len() + skip.len());
                        combined.extend(seen.iter().copied());
                        combined.extend(skip.iter().copied());
                        if compact {
                            self.archive.documents_for_closure_compact_with_skip_set(
                                file, &seeds, &combined,
                            )?
                        } else {
                            self.archive
                                .documents_for_closure_with_skip_set(file, &seeds, &combined)?
                        }
                    }
                };
                if !docs.is_empty() {
                    let mut seen = decoded_lock.write().unwrap_or_else(|e| e.into_inner());
                    for doc in &docs {
                        seen.insert(doc.file_id);
                    }
                }
                Ok(docs)
            }
        }
    }
}

impl StreamSource for Archive {
    fn stream_bytes(&self, path: &str, offset: usize, size: usize) -> Option<Cow<'_, [u8]>> {
        self.stream(path, offset, size)
    }
}

impl Bundle {
    pub fn parse(data: &[u8]) -> Result<Bundle> {
        Bundle::parse_with_crc(data, 0)
    }

    /// [`Bundle::parse`], checking the archive's uncompressed content against `crc` first when it
    /// is not 0 (the `crc` of AssetBundle.LoadFromFile, LoadFromMemory and LoadFromStream). The
    /// content is the data blocks decompressed, in order, without the header and the block and
    /// directory information: its CRC-32 (IEEE, zlib's) is the `CRC:` the Editor writes to the
    /// bundle's `.manifest`, the same for every compression. A mismatch fails with a
    /// [`CrcMismatch`] before any file of the archive is made.
    pub fn parse_with_crc(data: &[u8], crc: u32) -> Result<Bundle> {
        let layout = Layout::read(data)?;
        let stream = layout.content(data, crc)?;
        let files = layout
            .nodes
            .into_iter()
            .map(|node| {
                let (offset, size) = (node.offset as usize, node.size as usize);
                let data = offset
                    .checked_add(size)
                    .and_then(|end| stream.get(offset..end))
                    .with_context(|| format!("bundle file {} lies past the data", node.path))?
                    .to_vec();
                Ok(BundleFile {
                    path: node.path,
                    flags: node.flags,
                    data,
                })
            })
            .collect::<Result<Vec<_>>>()?;
        Ok(Bundle {
            unity_version: layout.unity_version,
            files,
        })
    }

    pub fn file(&self, path: &str) -> Option<&BundleFile> {
        self.files.iter().find(|f| f.path == path)
    }

    /// Serializes this archive as a UnityFS format 8 bundle (128 KiB LZ4 blocks, LZ4-compressed
    /// block and directory table at the end), readable by [`Bundle::parse`] and Unity 6000.0.
    pub fn write(&self) -> Vec<u8> {
        self.write_with_compression(2, false)
            .expect("LZ4 bundle serialization cannot fail")
            .0
    }

    /// Serializes this archive as a UnityFS format 8 bundle using the requested Unity
    /// `CompressionType` (`0` = None, `1` = LZMA, `2` = LZ4, `3` = LZ4HC) and optional
    /// `strip_unity_version` (`0.0.0`). Returns `(archive_bytes, uncompressed_content_crc32)`.
    pub fn write_with_compression(
        &self,
        compression_type: u32,
        strip_unity_version: bool,
    ) -> Result<(Vec<u8>, u32)> {
        const VERSION: u32 = 8;
        const CHUNK: usize = 128 * 1024;
        const COMP_NONE: u16 = 0;
        const COMP_LZMA: u16 = 1;
        const COMP_LZ4: u16 = 2;
        const COMP_LZ4HC: u16 = 3;
        const FLAGS_INFO_AT_END_NONE: u32 = 0x40 | 0x80;
        const FLAGS_INFO_AT_END_LZ4: u32 = 0x02 | 0x40 | 0x80;

        // Concatenate all files into a contiguous uncompressed stream and record directory nodes.
        let mut nodes = Vec::with_capacity(self.files.len());
        let mut stream = Vec::new();
        for f in &self.files {
            let offset = stream.len() as i64;
            let size = f.data.len() as i64;
            stream.extend_from_slice(&f.data);
            nodes.push((offset, size, f.flags, f.path.as_str()));
        }
        let crc = crc32fast::hash(&stream);

        let mut blocks = Vec::new();
        let mut body = Vec::new();
        match compression_type {
            0 => {
                // Uncompressed (single block or 128 KiB chunks).
                if stream.is_empty() {
                    blocks.push((0u32, 0u32, COMP_NONE));
                } else {
                    for chunk in stream.chunks(CHUNK) {
                        blocks.push((chunk.len() as u32, chunk.len() as u32, COMP_NONE));
                        body.extend_from_slice(chunk);
                    }
                }
            }
            1 => {
                // LZMA1 UnityFS single block: [5-byte props][raw LZMA1 stream] (no 8-byte size).
                if stream.is_empty() {
                    blocks.push((0u32, 0u32, COMP_NONE));
                } else {
                    let mut lzma_out = Vec::new();
                    lzma_rs::lzma_compress(&mut std::io::Cursor::new(&stream), &mut lzma_out)
                        .map_err(|e| anyhow::anyhow!("LZMA bundle compression failed: {e}"))?;
                    if lzma_out.len() >= 13 && (lzma_out.len() - 8) < stream.len() {
                        let mut unity_lzma = Vec::with_capacity(lzma_out.len() - 8);
                        unity_lzma.extend_from_slice(&lzma_out[..5]);
                        unity_lzma.extend_from_slice(&lzma_out[13..]);
                        blocks.push((stream.len() as u32, unity_lzma.len() as u32, COMP_LZMA));
                        body.extend_from_slice(&unity_lzma);
                    } else {
                        blocks.push((stream.len() as u32, stream.len() as u32, COMP_NONE));
                        body.extend_from_slice(&stream);
                    }
                }
            }
            2 | 3 => {
                // Chunked 128 KiB LZ4 / LZ4HC blocks.
                let comp_flag = if compression_type == 3 {
                    COMP_LZ4HC
                } else {
                    COMP_LZ4
                };
                if stream.is_empty() {
                    blocks.push((0u32, 0u32, COMP_NONE));
                } else {
                    for chunk in stream.chunks(CHUNK) {
                        let compressed = compress_lz4_chunk(chunk, compression_type == 3);
                        if compressed.len() < chunk.len() {
                            blocks.push((chunk.len() as u32, compressed.len() as u32, comp_flag));
                            body.extend_from_slice(&compressed);
                        } else {
                            blocks.push((chunk.len() as u32, chunk.len() as u32, COMP_NONE));
                            body.extend_from_slice(chunk);
                        }
                    }
                }
            }
            other => bail!("unsupported bundle compression type {other}"),
        }

        // Build block and directory info table.
        let mut info = Vec::new();
        info.extend_from_slice(&[0u8; 16]);
        info.extend_from_slice(&(blocks.len() as u32).to_be_bytes());
        for &(size, stored, flags) in &blocks {
            info.extend_from_slice(&size.to_be_bytes());
            info.extend_from_slice(&stored.to_be_bytes());
            info.extend_from_slice(&flags.to_be_bytes());
        }
        info.extend_from_slice(&(nodes.len() as u32).to_be_bytes());
        for &(offset, size, flags, path) in &nodes {
            info.extend_from_slice(&offset.to_be_bytes());
            info.extend_from_slice(&size.to_be_bytes());
            info.extend_from_slice(&flags.to_be_bytes());
            info.extend_from_slice(path.as_bytes());
            info.push(0);
        }
        let (stored_info, header_flags) = if compression_type == 0 {
            (info.clone(), FLAGS_INFO_AT_END_NONE)
        } else {
            let compressed_info = lz4_flex::block::compress(&info);
            if compressed_info.len() < info.len() {
                (compressed_info, FLAGS_INFO_AT_END_LZ4)
            } else {
                (info.clone(), FLAGS_INFO_AT_END_NONE)
            }
        };

        // Write header, 16-byte align, data blocks, then info table at end.
        let unity_ver = if strip_unity_version {
            "0.0.0"
        } else {
            self.unity_version.as_str()
        };
        let mut out = Vec::new();
        out.extend_from_slice(b"UnityFS\0");
        out.extend_from_slice(&VERSION.to_be_bytes());
        out.extend_from_slice(b"5.x.x\0");
        out.extend_from_slice(unity_ver.as_bytes());
        out.push(0);
        let size_at = out.len();
        out.extend_from_slice(&[0u8; 8]);
        out.extend_from_slice(&(stored_info.len() as u32).to_be_bytes());
        out.extend_from_slice(&(info.len() as u32).to_be_bytes());
        out.extend_from_slice(&header_flags.to_be_bytes());
        out.resize(out.len().next_multiple_of(16), 0);
        out.extend_from_slice(&body);
        out.extend_from_slice(&stored_info);
        let total = out.len() as i64;
        out[size_at..size_at + 8].copy_from_slice(&total.to_be_bytes());
        Ok((out, crc))
    }

    /// The serialized files (CAB files and built scenes).
    pub fn serialized_files(&self) -> impl Iterator<Item = &BundleFile> {
        self.files
            .iter()
            .filter(|f| f.flags & NODE_SERIALIZED != 0 || SerializedFile::parse(&f.data).is_ok())
    }

    /// The bytes a stream reference (`archive:/CAB-…/CAB-….resS`) names in this bundle.
    pub fn stream(&self, path: &str, offset: usize, size: usize) -> Option<&[u8]> {
        let name = path.rsplit('/').next().unwrap_or(path);
        self.file(name)?.data.get(offset..offset + size)
    }

    /// A serialized file's objects as documents (see the module's documentation).
    pub fn documents(&self, path: &str) -> Result<Vec<unbound_yaml::Document>> {
        let mut docs = self.raw_documents(path)?;
        self.prepare_documents(&mut docs)?;
        Ok(docs)
    }

    /// Decoded serialized input, before stream data is inlined. Diagnostics use these paths
    /// while capturing reads from the same conversion used by `documents`.
    pub fn raw_documents(&self, path: &str) -> Result<Vec<unbound_yaml::Document>> {
        let file = self
            .file(path)
            .with_context(|| format!("the bundle has no file {path}"))?;
        crate::serialized::documents_with(&file.data, external_reference)
    }

    /// Apply the bundle's texture, mesh and shader conversions to decoded documents.
    pub fn prepare_documents(&self, docs: &mut [unbound_yaml::Document]) -> Result<()> {
        prepare_documents_with(self, docs)
    }
}

fn compress_lz4_chunk(chunk: &[u8], hc: bool) -> Vec<u8> {
    #[cfg(feature = "lz4-hc")]
    if hc {
        let bound = unsafe { lz4_sys::LZ4_compressBound(chunk.len() as i32) };
        if bound > 0 {
            let mut out = vec![0u8; bound as usize];
            let written = unsafe {
                lz4_sys::LZ4_compress_HC(
                    chunk.as_ptr() as *const std::ffi::c_char,
                    out.as_mut_ptr() as *mut std::ffi::c_char,
                    chunk.len() as i32,
                    bound,
                    9,
                )
            };
            if written > 0 {
                out.truncate(written as usize);
                return out;
            }
        }
    }
    #[cfg(not(feature = "lz4-hc"))]
    let _ = hc;
    lz4_flex::block::compress(chunk)
}

fn prepare_documents_with(
    source: &impl StreamSource,
    docs: &mut [unbound_yaml::Document],
) -> Result<()> {
    prepare_documents_with_mode(source, docs, false)
}

fn prepare_documents_with_mode(
    source: &impl StreamSource,
    docs: &mut [unbound_yaml::Document],
    keep_compressed_blocks: bool,
) -> Result<()> {
    for doc in docs {
        if doc.class_id == 28 {
            inline_texture_with_mode(source, &mut doc.body, keep_compressed_blocks)
                .with_context(|| format!("texture {}", doc.file_id))?;
        }
        if doc.class_id == 89 {
            inline_cubemap(source, &mut doc.body)
                .with_context(|| format!("cubemap {}", doc.file_id))?;
        }
        if doc.class_id == 43 {
            inline_mesh(source, &mut doc.body);
        }
        if doc.class_id == 48 {
            slim_shader(&mut doc.body);
        }
        if doc.class_id == 213 {
            inline_sprite(&mut doc.body);
        }
    }
    Ok(())
}

/// The pseudo GUID a reference to another file uses: a bundle file's `bundle:<name>`, a built-in
/// file's GUID, else the external's own GUID.
fn external_reference(external: &External) -> String {
    let lower = external.path.to_ascii_lowercase();
    if lower.ends_with("unity default resources") {
        return "0000000000000000e000000000000000".into();
    }
    if lower.ends_with("unity_builtin_extra") {
        return "0000000000000000f000000000000000".into();
    }
    if lower.starts_with("archive:/") {
        let name = external.path.rsplit('/').next().unwrap_or(&external.path);
        return format!("bundle:{name}");
    }
    external.guid_hex()
}

fn scalar_i64(map: &Map, key: &str) -> Option<i64> {
    match map.get(key)? {
        Value::Scalar(s) => s.parse().ok(),
        _ => None,
    }
}

fn set(map: &mut Map, key: &str, value: Value) {
    match map.0.iter_mut().find(|(k, _)| k == key) {
        Some(slot) => slot.1 = value,
        None => map.0.push((key.to_string(), value)),
    }
}

fn hex(bytes: &[u8]) -> String {
    const LUT: &[u8; 16] = b"0123456789abcdef";
    let mut out = Vec::with_capacity(bytes.len() * 2);
    for &b in bytes {
        out.push(LUT[(b >> 4) as usize]);
        out.push(LUT[(b & 0xf) as usize]);
    }
    // SAFETY: `LUT` contains only ASCII bytes.
    unsafe { String::from_utf8_unchecked(out) }
}

fn hex_nibble(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

fn unhex(text: &str) -> Vec<u8> {
    let raw = text.as_bytes();
    let mut out = Vec::with_capacity(raw.len() / 2);
    for pair in raw.chunks_exact(2) {
        if let (Some(hi), Some(lo)) = (hex_nibble(pair[0]), hex_nibble(pair[1])) {
            out.push((hi << 4) | lo);
        }
    }
    out
}

/// A texture's pixels from its stream (a `.resS` file) into `image data`; every block-compressed mip
/// decoded to RGBA32 (`m_TextureFormat` 4; `m_SourceTextureFormat` keeps the bundle's).
#[cfg(test)]
fn inline_texture(bundle: &impl StreamSource, body: &mut Value) -> Result<()> {
    inline_texture_with_mode(bundle, body, false)
}

/// Extracts raw texture/cubemap bytes from `m_StreamData` (clearing the stream descriptor) or
/// falls back to inline `image data`.
fn take_stream_or_image_data(bundle: &impl StreamSource, map: &mut Map) -> Result<Vec<u8>> {
    let streamed = match map.get("m_StreamData") {
        Some(Value::Map(stream)) => {
            let path = match stream.get("path") {
                Some(Value::Scalar(p)) => p.clone(),
                _ => String::new(),
            };
            let offset = scalar_i64(stream, "offset").unwrap_or(0) as usize;
            let size = scalar_i64(stream, "size").unwrap_or(0) as usize;
            (!path.is_empty() && size > 0).then(|| (path, offset, size))
        }
        _ => None,
    };
    let pixels = match &streamed {
        Some((path, offset, size)) => bundle
            .stream_bytes(path, *offset, *size)
            .with_context(|| format!("its stream {path} is not in the bundle"))?
            .into_owned(),
        None => match map.get("image data") {
            Some(Value::Scalar(h)) => unhex(h),
            _ => Vec::new(),
        },
    };
    if let Some(Value::Map(stream)) = map
        .0
        .iter_mut()
        .find(|(k, _)| k == "m_StreamData")
        .map(|(_, v)| v)
    {
        set(stream, "path", Value::Scalar(String::new()));
        set(stream, "size", Value::Scalar("0".into()));
    }
    Ok(pixels)
}

fn inline_texture_with_mode(
    bundle: &impl StreamSource,
    body: &mut Value,
    keep_compressed_blocks: bool,
) -> Result<()> {
    let Value::Map(map) = body else { return Ok(()) };
    let mut pixels = take_stream_or_image_data(bundle, map)?;
    let format = scalar_i64(map, "m_TextureFormat").unwrap_or(4) as i32;
    let width = scalar_i64(map, "m_Width").unwrap_or(0).max(0) as usize;
    let height = scalar_i64(map, "m_Height").unwrap_or(0).max(0) as usize;
    let mips = scalar_i64(map, "m_MipCount").unwrap_or(1).max(1) as usize;
    let is_readable = scalar_i64(map, "m_IsReadable").unwrap_or(0) != 0;
    let kept_compressed = if keep_compressed_blocks && !is_readable {
        if let Some(total) = compressed_mip_chain_len(format, &pixels, width, height, mips)? {
            pixels.truncate(total);
            set(map, "m_TextureFormat", Value::Scalar(format.to_string()));
            set(map, "m_MipCount", Value::Scalar(mips.to_string()));
            true
        } else {
            false
        }
    } else {
        false
    };
    if !kept_compressed
        && let Some(decoded) = decode_texture_mips(format, &pixels, width, height, mips)?
    {
        // Preserve `m_SourceTextureFormat` and `m_SourceMipCount` so `Texture2D.format` /
        // `graphicsFormat` reflect the asset's original format; omit `m_SourceTextureData` only in
        // compact non-readable mobile mode to save memory.
        set(
            map,
            "m_SourceTextureFormat",
            Value::Scalar(format.to_string()),
        );
        set(map, "m_SourceMipCount", Value::Scalar(mips.to_string()));
        if !keep_compressed_blocks || is_readable {
            set(map, "m_SourceTextureData", Value::Scalar(hex(&pixels)));
        }
        pixels = decoded;
        set(map, "m_TextureFormat", Value::Scalar("4".into()));
        set(map, "m_MipCount", Value::Scalar(mips.to_string()));
    }
    set(map, "image data", Value::Scalar(hex(&pixels)));
    Ok(())
}

/// Inlines a streamed/compressed `Cubemap` (class 89) from an AssetBundle: 6 sequential face mip
/// chains decoded to RGBA32 (`m_TextureFormat` 4) so `Cubemap.ReadSerialized` can upload them.
fn inline_cubemap(bundle: &impl StreamSource, body: &mut Value) -> Result<()> {
    let Value::Map(map) = body else {
        return Ok(());
    };
    let mut pixels = take_stream_or_image_data(bundle, map)?;
    let format = scalar_i64(map, "m_TextureFormat").unwrap_or(4) as i32;
    let width = scalar_i64(map, "m_Width").unwrap_or(0).max(0) as usize;
    let height = scalar_i64(map, "m_Height").unwrap_or(0).max(0) as usize;
    let mips = scalar_i64(map, "m_MipCount").unwrap_or(1).max(1) as usize;
    let face_count = scalar_i64(map, "m_ImageCount").unwrap_or(6).max(1) as usize;
    if !pixels.is_empty() && width > 0 && height > 0 && face_count == 6 {
        let per_face_size = match compressed_mip_chain_len(format, &pixels, width, height, mips)? {
            Some(len) => Some(len),
            None => pvrtc_mip_chain_len(format, width, height, mips)?,
        };
        if let Some(face_bytes) = per_face_size {
            let total_needed = face_bytes
                .checked_mul(6)
                .ok_or_else(|| anyhow::anyhow!("cubemap format {format}: size overflow"))?;
            anyhow::ensure!(
                pixels.len() >= total_needed,
                "cubemap format {format}: truncated face data ({} < {total_needed} bytes)",
                pixels.len()
            );
            let mut decoded_faces = Vec::new();
            for face in 0..6 {
                let start = face * face_bytes;
                let slice = &pixels[start..start + face_bytes];
                let face_rgba = decode_texture_mips(format, slice, width, height, mips)
                    .with_context(|| format!("cubemap face {face} (format {format})"))?
                    .ok_or_else(|| {
                        anyhow::anyhow!(
                            "cubemap face {face}: decoder returned no data for format {format}"
                        )
                    })?;
                decoded_faces.extend(face_rgba);
            }
            pixels = decoded_faces;
            set(map, "m_TextureFormat", Value::Scalar("4".into()));
            set(map, "m_MipCount", Value::Scalar(mips.to_string()));
        }
    }
    set(map, "image data", Value::Scalar(hex(&pixels)));
    Ok(())
}

/// Validates a plain block-compressed mip chain and returns its total byte length, or `None` when
/// `format` is not a plain block-compressed format handled by [`compressed_mip_size`].
fn compressed_mip_chain_len(
    format: i32,
    data: &[u8],
    width: usize,
    height: usize,
    mips: usize,
) -> Result<Option<usize>> {
    if compressed_mip_size(format, width, height).is_none() {
        return Ok(None);
    }
    let full_chain = usize::BITS - width.max(height).leading_zeros();
    anyhow::ensure!(
        width > 0 && height > 0 && mips > 0 && mips <= full_chain as usize,
        "compressed texture format {format}: invalid {width}x{height} / {mips} mip levels"
    );
    let mut offset = 0usize;
    for mip in 0..mips {
        let w = (width >> mip).max(1);
        let h = (height >> mip).max(1);
        let size = compressed_mip_size(format, w, h).unwrap();
        anyhow::ensure!(
            offset
                .checked_add(size)
                .is_some_and(|end| end <= data.len()),
            "compressed texture format {format}: missing data for mip {mip} ({w}x{h})"
        );
        offset += size;
    }
    Ok(Some(offset))
}

/// The compressed size of a mip, including the padding of sub-block levels.
fn compressed_mip_size(format: i32, width: usize, height: usize) -> Option<usize> {
    let (block, bytes) = match format {
        10 | 26 | 34 | 41 | 45 | 46 => (4, 8),
        12 | 24 | 25 | 27 | 43 | 47 => (4, 16),
        48 | 66 => (4, 16),
        49 | 67 => (5, 16),
        50 | 68 => (6, 16),
        51 | 69 => (8, 16),
        52 | 70 => (10, 16),
        53 | 71 => (12, 16),
        _ => return None,
    };
    Some(width.div_ceil(block).max(1) * height.div_ceil(block).max(1) * bytes)
}

fn is_crunch_format(format: i32) -> bool {
    matches!(format, 28 | 29 | 64 | 65)
}

/// Byte size of one PVRTC mip level (Unity pads sub-minimum levels to 2x2 blocks = 32 bytes).
fn pvrtc_mip_size(format: i32, width: usize, height: usize) -> Option<usize> {
    let (min_w, block_w) = match format {
        30 | 31 => (16usize, 8usize),
        32 | 33 => (8usize, 4usize),
        _ => return None,
    };
    width
        .max(min_w)
        .div_ceil(block_w)
        .checked_mul(height.max(8).div_ceil(4))?
        .checked_mul(8)
}

fn pvrtc_mip_chain_len(
    format: i32,
    width: usize,
    height: usize,
    mips: usize,
) -> Result<Option<usize>> {
    if !matches!(format, 30..=33) {
        return Ok(None);
    }
    let full_chain = usize::BITS - width.max(height).leading_zeros();
    anyhow::ensure!(
        width > 0 && height > 0 && mips > 0 && mips <= full_chain as usize,
        "PVRTC texture format {format}: invalid {width}x{height} / {mips} mip levels"
    );
    let mut total = 0usize;
    for mip in 0..mips {
        let w = (width >> mip).max(1);
        let h = (height >> mip).max(1);
        let size = pvrtc_mip_size(format, w, h).ok_or_else(|| {
            anyhow::anyhow!("PVRTC texture format {format}: mip {mip} ({w}x{h}) size overflow")
        })?;
        total = total.checked_add(size).ok_or_else(|| {
            anyhow::anyhow!("PVRTC texture format {format}: mip chain size overflow")
        })?;
    }
    Ok(Some(total))
}

fn decode_pvrtc_to_rgba8(format: i32, data: &[u8], width: usize, height: usize) -> Option<Vec<u8>> {
    use texture2ddecoder as t;
    let is_2bpp = match format {
        30 | 31 => true,
        32 | 33 => false,
        _ => return None,
    };
    let opaque = matches!(format, 30 | 32);
    if width == 0 || height == 0 {
        return None;
    }
    let min_w = if is_2bpp { 16 } else { 8 };
    let block_w = if is_2bpp { 8 } else { 4 };
    let pw = width.max(min_w);
    let ph = height.max(8);
    // PVRTC requires exact power-of-two padded dimensions (and block-aligned multiples).
    if !pw.is_power_of_two() || !ph.is_power_of_two() {
        return None;
    }
    let blocks_x = pw / block_w;
    let blocks_y = ph / 4;
    let required_bytes = blocks_x.checked_mul(blocks_y)?.checked_mul(8)?;
    if data.len() < required_bytes {
        return None;
    }
    let padded_pixels = pw.checked_mul(ph)?;
    let mut image = vec![0u32; padded_pixels];
    let res = if is_2bpp {
        t::decode_pvrtc_2bpp(data, pw, ph, &mut image)
    } else {
        t::decode_pvrtc_4bpp(data, pw, ph, &mut image)
    };
    res.ok()?;
    let rgba_len = width.checked_mul(height)?.checked_mul(4)?;
    let mut out = Vec::with_capacity(rgba_len);
    for y in 0..height {
        let row = &image[y * pw..y * pw + width];
        for &p in row {
            let [b, g, r, a] = p.to_le_bytes();
            out.extend_from_slice(&[r, g, b, if opaque { 255 } else { a }]);
        }
    }
    Some(out)
}

fn downsample_rgba8_2x2(prev: &[u8], width: usize, height: usize) -> (Vec<u8>, usize, usize) {
    let nw = (width >> 1).max(1);
    let nh = (height >> 1).max(1);
    let mut out = Vec::with_capacity(nw * nh * 4);
    for y in 0..nh {
        let sy0 = (y * 2).min(height - 1);
        let sy1 = (sy0 + 1).min(height - 1);
        for x in 0..nw {
            let sx0 = (x * 2).min(width - 1);
            let sx1 = (sx0 + 1).min(width - 1);
            let i00 = (sy0 * width + sx0) * 4;
            let i10 = (sy0 * width + sx1) * 4;
            let i01 = (sy1 * width + sx0) * 4;
            let i11 = (sy1 * width + sx1) * 4;
            for c in 0..4 {
                let sum = u32::from(prev[i00 + c])
                    + u32::from(prev[i10 + c])
                    + u32::from(prev[i01 + c])
                    + u32::from(prev[i11 + c]);
                out.push(((sum + 2) >> 2) as u8);
            }
        }
    }
    (out, nw, nh)
}

fn decode_crunch_base_rgba8(
    format: i32,
    data: &[u8],
    width: usize,
    height: usize,
) -> Option<Vec<u8>> {
    use texture2ddecoder as t;
    if !is_crunch_format(format) || width == 0 || height == 0 || data.is_empty() {
        return None;
    }
    let pixel_count = width.checked_mul(height)?;
    let rgba_len = pixel_count.checked_mul(4)?;
    let mut image = vec![0u32; pixel_count];
    t::decode_unity_crunch(data, width, height, &mut image)
        .or_else(|_| t::decode_crunch(data, width, height, &mut image))
        .ok()?;
    // Only ETC_RGB4Crunched (64) is strictly RGB-only; DXT1Crunched (28) preserves BC1 1-bit alpha.
    let opaque = format == 64;
    let mut out = Vec::with_capacity(rgba_len);
    for p in image {
        let [b, g, r, a] = p.to_le_bytes();
        out.extend_from_slice(&[r, g, b, if opaque { 255 } else { a }]);
    }
    Some(out)
}

fn decode_texture_mips(
    format: i32,
    data: &[u8],
    width: usize,
    height: usize,
    mips: usize,
) -> Result<Option<Vec<u8>>> {
    if is_crunch_format(format) {
        if data.is_empty() || width == 0 || height == 0 {
            return Ok(None);
        }
        let full_chain = usize::BITS - width.max(height).leading_zeros();
        anyhow::ensure!(
            mips > 0 && mips <= full_chain as usize,
            "crunched texture format {format}: invalid {width}x{height} / {mips} mip levels"
        );
        let mut cur = decode_crunch_base_rgba8(format, data, width, height).with_context(|| {
            format!("crunched texture format {format}: decoding {width}x{height} failed")
        })?;
        let mut out = Vec::with_capacity(cur.len().saturating_mul(4) / 3 + 16);
        out.extend_from_slice(&cur);
        let mut cw = width;
        let mut ch = height;
        for _ in 1..mips {
            let (next, nw, nh) = downsample_rgba8_2x2(&cur, cw, ch);
            out.extend_from_slice(&next);
            cur = next;
            cw = nw;
            ch = nh;
        }
        return Ok(Some(out));
    }
    if pvrtc_mip_size(format, width, height).is_some() {
        if data.is_empty() || width == 0 || height == 0 {
            return Ok(None);
        }
        let full_chain = usize::BITS - width.max(height).leading_zeros();
        anyhow::ensure!(
            mips > 0 && mips <= full_chain as usize,
            "PVRTC texture format {format}: invalid {width}x{height} / {mips} mip levels"
        );
        let mut out = Vec::new();
        let mut offset = 0usize;
        for mip in 0..mips {
            let w = (width >> mip).max(1);
            let h = (height >> mip).max(1);
            let size = pvrtc_mip_size(format, w, h).ok_or_else(|| {
                anyhow::anyhow!("PVRTC texture format {format}: mip {mip} ({w}x{h}) size overflow")
            })?;
            let end = offset.checked_add(size).ok_or_else(|| {
                anyhow::anyhow!("PVRTC texture format {format}: offset overflow at mip {mip}")
            })?;
            let bytes = data.get(offset..end).with_context(|| {
                format!("PVRTC texture format {format}: missing data for mip {mip} ({w}x{h})")
            })?;
            let decoded = decode_pvrtc_to_rgba8(format, bytes, w, h).with_context(|| {
                format!("PVRTC texture format {format}: decoding mip {mip} ({w}x{h}) failed")
            })?;
            out.extend(decoded);
            offset = end;
        }
        return Ok(Some(out));
    }
    if compressed_mip_size(format, width, height).is_none() {
        return Ok(None);
    }
    let full_chain = usize::BITS - width.max(height).leading_zeros();
    anyhow::ensure!(
        width > 0 && height > 0 && mips > 0 && mips <= full_chain as usize,
        "compressed texture format {format}: invalid {width}x{height} / {mips} mip levels"
    );
    let mut out = Vec::new();
    let mut offset = 0;
    for mip in 0..mips {
        let w = (width >> mip).max(1);
        let h = (height >> mip).max(1);
        let size = compressed_mip_size(format, w, h).unwrap();
        let bytes = data.get(offset..offset + size).with_context(|| {
            format!("compressed texture format {format}: missing data for mip {mip} ({w}x{h})")
        })?;
        let decoded = decode_texture(format, bytes, w, h).with_context(|| {
            format!("compressed texture format {format}: decoding mip {mip} failed")
        })?;
        out.extend(decoded);
        offset += size;
    }
    Ok(Some(out))
}

/// One compressed level as RGBA32 bytes (None for unsupported formats or malformed data).
pub fn decode_unity_blocks_to_rgba8(
    format: i32,
    data: &[u8],
    width: usize,
    height: usize,
) -> Option<Vec<u8>> {
    use texture2ddecoder as t;
    if width == 0 || height == 0 {
        return None;
    }
    if is_crunch_format(format) {
        return decode_crunch_base_rgba8(format, data, width, height);
    }
    if pvrtc_mip_size(format, width, height).is_some() {
        return decode_pvrtc_to_rgba8(format, data, width, height);
    }
    let pixel_count = width.checked_mul(height)?;
    let rgba_len = pixel_count.checked_mul(4)?;
    let mut image = vec![0u32; pixel_count];
    let result = match format {
        10 => t::decode_bc1(data, width, height, &mut image),
        12 => t::decode_bc3(data, width, height, &mut image),
        26 => t::decode_bc4(data, width, height, &mut image),
        27 => t::decode_bc5(data, width, height, &mut image),
        24 => t::decode_bc6_unsigned(data, width, height, &mut image),
        25 => t::decode_bc7(data, width, height, &mut image),
        34 => t::decode_etc1(data, width, height, &mut image),
        45 => t::decode_etc2_rgb(data, width, height, &mut image),
        46 => t::decode_etc2_rgba1(data, width, height, &mut image),
        47 => t::decode_etc2_rgba8(data, width, height, &mut image),
        41 => t::decode_eacr(data, width, height, &mut image),
        43 => t::decode_eacrg(data, width, height, &mut image),
        48 | 54 | 66 => t::decode_astc_4_4(data, width, height, &mut image),
        49 | 55 | 67 => t::decode_astc_5_5(data, width, height, &mut image),
        50 | 56 | 68 => t::decode_astc_6_6(data, width, height, &mut image),
        51 | 57 | 69 => t::decode_astc_8_8(data, width, height, &mut image),
        52 | 58 | 70 => t::decode_astc_10_10(data, width, height, &mut image),
        53 | 59 | 71 => t::decode_astc_12_12(data, width, height, &mut image),
        _ => return None,
    };
    result.ok()?;
    // The decoder's pixels are B, G, R, A in memory.
    let mut out = Vec::with_capacity(rgba_len);
    for p in image {
        let [b, g, r, a] = p.to_le_bytes();
        out.extend_from_slice(&[r, g, b, a]);
    }
    Some(out)
}

/// Decodes BC6H (unsigned `signed == false` or signed `signed == true`) compressed blocks into
/// tightly packed RGBA32F little-endian bytes (`width * height * 16` bytes, alpha = `1.0`),
/// preserving unclamped HDR values `> 1.0` (and negative values when `signed == true`).
pub fn decode_bc6h_to_rgba_f32(
    blocks: &[u8],
    width: usize,
    height: usize,
    signed: bool,
) -> Result<Vec<u8>> {
    if width == 0 || height == 0 {
        bail!("BC6H decode: empty dimensions {width}x{height}");
    }
    let bx = width.div_ceil(4);
    let by = height.div_ceil(4);
    let expected = bx
        .checked_mul(by)
        .and_then(|n| n.checked_mul(16))
        .ok_or_else(|| anyhow::anyhow!("BC6H decode: block count overflow"))?;
    if blocks.len() < expected {
        bail!(
            "BC6H decode: truncated input ({} bytes, need {expected} for {width}x{height})",
            blocks.len()
        );
    }
    let pixel_count = width
        .checked_mul(height)
        .ok_or_else(|| anyhow::anyhow!("BC6H decode: pixel count overflow"))?;
    let out_bytes = pixel_count
        .checked_mul(16)
        .ok_or_else(|| anyhow::anyhow!("BC6H decode: output size overflow"))?;
    let mut out = vec![0u8; out_bytes];
    let mut rgb = [0.0f32; 16 * 3];
    for ty in 0..by {
        for tx in 0..bx {
            let block_idx = ty * bx + tx;
            let block = &blocks[block_idx * 16..(block_idx + 1) * 16];
            bcdec_rs::bc6h_float(block, &mut rgb, 4 * 3, signed);
            let max_y = 4.min(height - ty * 4);
            let max_x = 4.min(width - tx * 4);
            for y in 0..max_y {
                let dst_row = ((ty * 4 + y) * width + tx * 4) * 16;
                for x in 0..max_x {
                    let src = (y * 4 + x) * 3;
                    let off = dst_row + x * 16;
                    out[off..off + 4].copy_from_slice(&rgb[src].to_le_bytes());
                    out[off + 4..off + 8].copy_from_slice(&rgb[src + 1].to_le_bytes());
                    out[off + 8..off + 12].copy_from_slice(&rgb[src + 2].to_le_bytes());
                    out[off + 12..off + 16].copy_from_slice(&1.0f32.to_le_bytes());
                }
            }
        }
    }
    Ok(out)
}

/// Decodes one HDR block-compressed Unity `TextureFormat` level (`BC6H` = 24, `ASTC_HDR_4x4..12x12`
/// = 66..=71) into tightly packed RGBA32F little-endian bytes (`width * height * 16`), preserving
/// HDR radiance above `1.0`.
pub fn decode_unity_blocks_to_rgba_f32(
    format: i32,
    blocks: &[u8],
    width: usize,
    height: usize,
) -> Result<Vec<u8>> {
    match format {
        24 => decode_bc6h_to_rgba_f32(blocks, width, height, false),
        66 => crate::astc_hdr::decode_astc_hdr_to_rgba_f32(blocks, width, height, 4, 4),
        67 => crate::astc_hdr::decode_astc_hdr_to_rgba_f32(blocks, width, height, 5, 5),
        68 => crate::astc_hdr::decode_astc_hdr_to_rgba_f32(blocks, width, height, 6, 6),
        69 => crate::astc_hdr::decode_astc_hdr_to_rgba_f32(blocks, width, height, 8, 8),
        70 => crate::astc_hdr::decode_astc_hdr_to_rgba_f32(blocks, width, height, 10, 10),
        71 => crate::astc_hdr::decode_astc_hdr_to_rgba_f32(blocks, width, height, 12, 12),
        other => bail!("unsupported HDR block format {other} for float decoding"),
    }
}

/// Decodes one unsigned EAC (`EAC_R` = 41 or `EAC_RG` = 43) level into normalized RGBA `f32`
/// little-endian bytes (`[r, g, 0.0, 1.0]` per texel), matching `unbound-assets::texture::etc`'s
/// 11-bit EAC GPU upload precision.
pub fn decode_eac_norm_rgba_f32(
    format: i32,
    blocks: &[u8],
    width: usize,
    height: usize,
    measured: bool,
) -> Option<Vec<u8>> {
    const EAC_TABLES: [[i32; 4]; 16] = [
        [-3, -6, -9, -15],
        [-3, -7, -10, -13],
        [-2, -5, -8, -13],
        [-2, -4, -6, -13],
        [-3, -6, -8, -12],
        [-3, -7, -9, -11],
        [-4, -7, -8, -11],
        [-3, -5, -8, -11],
        [-2, -6, -8, -10],
        [-2, -5, -8, -10],
        [-2, -4, -8, -10],
        [-2, -5, -7, -10],
        [-3, -4, -7, -10],
        [-1, -2, -3, -10],
        [-4, -6, -8, -9],
        [-3, -5, -7, -9],
    ];
    let channels = match format {
        41 => 1usize, // TextureFormat.EAC_R
        43 => 2usize, // TextureFormat.EAC_RG
        _ => return None,
    };
    if width == 0 || height == 0 {
        return None;
    }
    let block_bytes = channels * 8;
    let columns = width.div_ceil(4);
    let rows = height.div_ceil(4);
    if blocks.len() < columns.checked_mul(rows)?.checked_mul(block_bytes)? {
        return None;
    }
    let eac_11 = |block: &[u8], x: usize, y: usize| -> u16 {
        let table = usize::from(block[1] & 0x0f);
        let multiplier = i32::from(block[1] >> 4);
        let bits = u64::from_be_bytes([
            0, 0, block[2], block[3], block[4], block[5], block[6], block[7],
        ]);
        let index = ((bits >> ((15 - (x * 4 + y)) * 3)) & 7) as usize;
        let neg = EAC_TABLES[table];
        let modifier = if index < 4 {
            neg[index]
        } else {
            -neg[index - 4] - 1
        };
        let base = i32::from(block[0]);
        let raw = (base * 8 + 4 + modifier * if multiplier == 0 { 1 } else { multiplier * 8 })
            .clamp(0, 2047) as u32;
        if measured {
            const SCALE_NUMERATOR: u32 = 65567;
            const SCALE_DENOMINATOR: u32 = 2048;
            ((raw * SCALE_NUMERATOR + SCALE_DENOMINATOR / 2) / SCALE_DENOMINATOR) as u16
        } else {
            ((raw * 65535 + 1023) / 2047) as u16
        }
    };

    let pixel_count = width.checked_mul(height)?;
    let mut out = vec![0u8; pixel_count.checked_mul(16)?];
    for (i, block) in blocks.chunks_exact(block_bytes).enumerate() {
        let bx = (i % columns) * 4;
        let by = (i / columns) * 4;
        if by >= height {
            break;
        }
        for y in 0..4.min(height - by) {
            for x in 0..4.min(width - bx) {
                let red = f32::from(eac_11(&block[0..8], x, y)) / 65535.0;
                let green = if channels == 2 {
                    f32::from(eac_11(&block[8..16], x, y)) / 65535.0
                } else {
                    0.0
                };
                let at = ((by + y) * width + bx + x) * 16;
                out[at..at + 4].copy_from_slice(&red.to_le_bytes());
                out[at + 4..at + 8].copy_from_slice(&green.to_le_bytes());
                out[at + 8..at + 12].copy_from_slice(&0.0f32.to_le_bytes());
                out[at + 12..at + 16].copy_from_slice(&1.0f32.to_le_bytes());
            }
        }
    }
    Some(out)
}

fn decode_texture(format: i32, data: &[u8], width: usize, height: usize) -> Option<Vec<u8>> {
    decode_unity_blocks_to_rgba8(format, data, width, height)
}

/// A mesh's vertex bytes where the YAML form keeps them (`m_VertexData._typelessdata`, its size
/// in `m_DataSize`), from its stream (a `.resS` file) when it has one.
fn inline_mesh(bundle: &impl StreamSource, body: &mut Value) {
    let Value::Map(map) = body else { return };
    let streamed = match map.get("m_StreamData") {
        Some(Value::Map(stream)) => match stream.get("path") {
            Some(Value::Scalar(p)) if !p.is_empty() => {
                let offset = scalar_i64(stream, "offset").unwrap_or(0) as usize;
                let size = scalar_i64(stream, "size").unwrap_or(0) as usize;
                bundle.stream_bytes(p, offset, size).map(|b| hex(&b))
            }
            _ => None,
        },
        _ => None,
    };
    if let Some(Value::Map(vertex)) = map
        .0
        .iter_mut()
        .find(|(k, _)| k == "m_VertexData")
        .map(|(_, v)| v)
    {
        let bytes = match streamed {
            Some(b) => b,
            None => match vertex.get("m_DataSize") {
                Some(Value::Scalar(h)) => h.clone(),
                _ => String::new(),
            },
        };
        set(
            vertex,
            "m_DataSize",
            Value::Scalar((bytes.len() / 2).to_string()),
        );
        set(vertex, "_typelessdata", Value::Scalar(bytes));
    }
}

/// Normalizes a binary-bundle `Sprite` (class 213) to the YAML layout `Sprite.ReadSerialized`
/// reads: moves `m_RD.m_VertexData.m_DataSize` hex bytes into `_typelessdata` with a byte count
/// in `m_DataSize` (just like `inline_mesh`), and populates YAML-only `serializedVersion` fields
/// omitted by binary TypeTree serialization.
fn inline_sprite(body: &mut Value) {
    let Value::Map(map) = body else { return };
    if let Some(Value::Scalar(poly)) = get_mut(map, "m_IsPolygon") {
        if poly == "false" {
            *poly = "0".into();
        } else if poly == "true" {
            *poly = "1".into();
        }
    }
    if let Some(Value::Map(rect)) = get_mut(map, "m_Rect") {
        set_if_missing(rect, "serializedVersion", Value::Scalar("2".into()));
    }
    if let Some(Value::Seq(bones)) = get_mut(map, "m_Bones") {
        for bone in bones {
            if let Value::Map(bmap) = bone
                && let Some(Value::Map(color)) = get_mut(bmap, "color")
            {
                set_if_missing(color, "serializedVersion", Value::Scalar("2".into()));
            }
        }
    }
    if let Some(Value::Map(rd)) = get_mut(map, "m_RD") {
        let rd_ver = if rd.get("m_SourceSkin").is_some() {
            "2"
        } else {
            "3"
        };
        set_if_missing(rd, "serializedVersion", Value::Scalar(rd_ver.into()));
        if let Some(Value::Map(trect)) = get_mut(rd, "textureRect") {
            set_if_missing(trect, "serializedVersion", Value::Scalar("2".into()));
        }
        if let Some(Value::Seq(submeshes)) = get_mut(rd, "m_SubMeshes") {
            for sub in submeshes {
                if let Value::Map(smap) = sub {
                    set_if_missing(smap, "serializedVersion", Value::Scalar("2".into()));
                }
            }
        }
        if let Some(Value::Map(vertex)) = get_mut(rd, "m_VertexData") {
            set_if_missing(vertex, "serializedVersion", Value::Scalar("3".into()));
            if vertex.get("_typelessdata").is_none() {
                let bytes = match vertex.get("m_DataSize") {
                    Some(Value::Scalar(h)) => h.clone(),
                    _ => String::new(),
                };
                set(
                    vertex,
                    "m_DataSize",
                    Value::Scalar((bytes.len() / 2).to_string()),
                );
                set(vertex, "_typelessdata", Value::Scalar(bytes));
            }
        }
    }
}

fn get_mut<'a>(map: &'a mut Map, key: &str) -> Option<&'a mut Value> {
    map.0.iter_mut().find(|(k, _)| k == key).map(|(_, v)| v)
}

fn set_if_missing(map: &mut Map, key: &str, value: Value) {
    if map.get(key).is_none() {
        map.0.push((key.to_string(), value));
    }
}

/// A built shader's name only (`m_ParsedForm.m_Name`, falling back to top-level `m_Name`):
/// Unbound compiles shaders from their sources by name and leaves the built programs alone.
fn slim_shader(body: &mut Value) {
    let name = match body {
        Value::Map(map) => map
            .get("m_ParsedForm")
            .and_then(|v| match v {
                Value::Map(parsed) => parsed.get("m_Name"),
                _ => None,
            })
            .and_then(|v| match v {
                Value::Scalar(n) if !n.is_empty() => Some(n.clone()),
                _ => None,
            })
            .or_else(|| match map.get("m_Name") {
                Some(Value::Scalar(n)) if !n.is_empty() => Some(n.clone()),
                _ => None,
            })
            .unwrap_or_default(),
        _ => String::new(),
    };
    let mut slim = Map::default();
    slim.0.push(("m_Name".into(), Value::Scalar(name)));
    *body = Value::Map(slim);
}

#[cfg(test)]
mod texture_mip_tests {
    use super::*;

    fn chain() -> Vec<u8> {
        // BC1 endpoints in RGB565, every selector zero. The 8x4 top level has two blocks;
        // all three smaller levels have one complete block, even below 4x4.
        [0xf800u16, 0xf800, 0x07e0, 0x001f, 0xffff]
            .into_iter()
            .flat_map(|color| [color as u8, (color >> 8) as u8, 0, 0, 0, 0, 0, 0])
            .collect()
    }

    #[test]
    fn every_compressed_mip_is_decoded_in_order() {
        let decoded = decode_texture_mips(10, &chain(), 8, 4, 4).unwrap().unwrap();
        let expected: Vec<u8> = [
            ([255, 0, 0, 255], 32),
            ([0, 255, 0, 255], 8),
            ([0, 0, 255, 255], 2),
            ([255, 255, 255, 255], 1),
        ]
        .into_iter()
        .flat_map(|(color, count)| std::iter::repeat_n(color, count).flatten())
        .collect();
        assert_eq!(decoded, expected);
        let incomplete = chain();
        let error = decode_texture_mips(10, &incomplete[..39], 8, 4, 4).unwrap_err();
        assert!(error.to_string().contains("mip 3"));
        assert!(decode_texture_mips(10, &incomplete, 8, 4, 5).is_err());
        assert!(decode_texture_mips(10, &incomplete, 0, 4, 3).is_err());
    }

    #[test]
    fn inlining_keeps_the_mip_count_and_original_format() {
        let mut body = Value::Map(Map::from(vec![
            ("m_Width".into(), Value::Scalar("8".into())),
            ("m_Height".into(), Value::Scalar("4".into())),
            ("m_TextureFormat".into(), Value::Scalar("10".into())),
            ("m_MipCount".into(), Value::Scalar("4".into())),
            ("image data".into(), Value::Scalar(hex(&chain()))),
        ]));
        inline_texture(
            &Bundle {
                unity_version: "6000.0.71f1".into(),
                files: Vec::new(),
            },
            &mut body,
        )
        .unwrap();
        let Value::Map(map) = body else {
            panic!("texture map")
        };
        assert_eq!(scalar_i64(&map, "m_MipCount"), Some(4));
        assert_eq!(scalar_i64(&map, "m_SourceMipCount"), Some(4));
        assert_eq!(scalar_i64(&map, "m_SourceTextureFormat"), Some(10));
        assert_eq!(scalar_i64(&map, "m_TextureFormat"), Some(4));
        assert_eq!(
            map.get("m_SourceTextureData"),
            Some(&Value::Scalar(hex(&chain())))
        );
        let Some(Value::Scalar(data)) = map.get("image data") else {
            panic!("texture data")
        };
        assert_eq!(data.len(), 172 * 2);
        assert!(data.ends_with("ffffffff"));
    }

    #[test]
    fn compact_inlining_keeps_compressed_blocks_without_rgba_expansion() {
        let raw = chain();
        let mut padded = raw.clone();
        padded.extend_from_slice(&[0xAA, 0xBB, 0xCC, 0xDD]);
        let mut body = Value::Map(Map::from(vec![
            ("m_Width".into(), Value::Scalar("8".into())),
            ("m_Height".into(), Value::Scalar("4".into())),
            ("m_TextureFormat".into(), Value::Scalar("10".into())),
            ("m_MipCount".into(), Value::Scalar("4".into())),
            ("image data".into(), Value::Scalar(hex(&padded))),
        ]));
        inline_texture_with_mode(
            &Bundle {
                unity_version: "6000.0.71f1".into(),
                files: Vec::new(),
            },
            &mut body,
            true,
        )
        .unwrap();
        let Value::Map(map) = body else {
            panic!("texture map")
        };
        assert_eq!(scalar_i64(&map, "m_TextureFormat"), Some(10));
        assert_eq!(scalar_i64(&map, "m_MipCount"), Some(4));
        assert!(map.get("m_SourceTextureFormat").is_none());
        assert!(map.get("m_SourceTextureData").is_none());
        assert_eq!(map.get("image data"), Some(&Value::Scalar(hex(&raw))));

        // Truncated mip chain still fails loudly in compact mode.
        let mut truncated = Value::Map(Map::from(vec![
            ("m_Width".into(), Value::Scalar("8".into())),
            ("m_Height".into(), Value::Scalar("4".into())),
            ("m_TextureFormat".into(), Value::Scalar("10".into())),
            ("m_MipCount".into(), Value::Scalar("4".into())),
            ("image data".into(), Value::Scalar(hex(&raw[..39]))),
        ]));
        let err = inline_texture_with_mode(
            &Bundle {
                unity_version: "6000.0.71f1".into(),
                files: Vec::new(),
            },
            &mut truncated,
            true,
        )
        .unwrap_err();
        assert!(err.to_string().contains("mip 3"));
    }

    #[test]
    fn compact_inlining_decodes_pvrtc_mips_and_preserves_source_format() {
        // 8x8 PVRTC_RGB4 (32) with 4 mips: 8x8 (32B), 4x4 (32B), 2x2 (32B), 1x1 (32B) = 128 bytes.
        let pvrtc_bytes = vec![0u8; 32 * 4];
        let mut body = Value::Map(Map::from(vec![
            ("m_Width".into(), Value::Scalar("8".into())),
            ("m_Height".into(), Value::Scalar("8".into())),
            ("m_TextureFormat".into(), Value::Scalar("32".into())),
            ("m_MipCount".into(), Value::Scalar("4".into())),
            ("m_IsReadable".into(), Value::Scalar("0".into())),
            ("image data".into(), Value::Scalar(hex(&pvrtc_bytes))),
        ]));
        inline_texture_with_mode(
            &Bundle {
                unity_version: "6000.0.71f1".into(),
                files: Vec::new(),
            },
            &mut body,
            true,
        )
        .unwrap();
        let Value::Map(map) = body else {
            panic!("texture map")
        };
        assert_eq!(scalar_i64(&map, "m_TextureFormat"), Some(4));
        assert_eq!(scalar_i64(&map, "m_SourceTextureFormat"), Some(32));
        assert_eq!(scalar_i64(&map, "m_MipCount"), Some(4));
        assert!(map.get("m_SourceTextureData").is_none());
        let Some(Value::Scalar(data_hex)) = map.get("image data") else {
            panic!("decoded hex")
        };
        let rgba = unhex(data_hex);
        // 8*8 + 4*4 + 2*2 + 1*1 = 85 pixels = 340 bytes; RGB4 forces alpha = 255.
        assert_eq!(rgba.len(), 85 * 4);
        assert!(rgba.chunks_exact(4).all(|px| px[3] == 255));
    }

    #[test]
    fn pvrtc_rejects_npot_dimensions_and_overflow_mip_counts() {
        // 13x8 is NPOT (13 > min_w 8 and !13.is_power_of_two()) -> must return None.
        assert!(decode_pvrtc_to_rgba8(32, &[0u8; 256], 13, 8).is_none());
        // Excessive mip count (>= 64) must return an error instead of shifting/panicking.
        assert!(pvrtc_mip_chain_len(32, 8, 8, 100).is_err());
    }

    #[test]
    fn inline_cubemap_decodes_multi_mip_pvrtc_and_errors_on_truncation() {
        // 8x8 PVRTC_RGB4 (32) with 2 mips: 8x8 (32B) + 4x4 (32B) = 64B/face, 6 faces = 384B.
        let six_faces = vec![0u8; 64 * 6];
        let mut body = Value::Map(Map::from(vec![
            ("m_Width".into(), Value::Scalar("8".into())),
            ("m_Height".into(), Value::Scalar("8".into())),
            ("m_TextureFormat".into(), Value::Scalar("32".into())),
            ("m_MipCount".into(), Value::Scalar("2".into())),
            ("m_ImageCount".into(), Value::Scalar("6".into())),
            ("image data".into(), Value::Scalar(hex(&six_faces))),
        ]));
        inline_cubemap(
            &Bundle {
                unity_version: "6000.0.71f1".into(),
                files: Vec::new(),
            },
            &mut body,
        )
        .unwrap();
        let Value::Map(map) = body else {
            panic!("cubemap map")
        };
        assert_eq!(scalar_i64(&map, "m_TextureFormat"), Some(4));
        let Some(Value::Scalar(data_hex)) = map.get("image data") else {
            panic!("decoded cubemap hex")
        };
        let rgba = unhex(data_hex);
        // 6 faces * (8*8 + 4*4) pixels * 4 bytes = 1920 bytes.
        assert_eq!(rgba.len(), 6 * (64 + 16) * 4);

        // Truncated cubemap must fail loudly rather than leaving compressed bytes untouched.
        let mut truncated = Value::Map(Map::from(vec![
            ("m_Width".into(), Value::Scalar("8".into())),
            ("m_Height".into(), Value::Scalar("8".into())),
            ("m_TextureFormat".into(), Value::Scalar("32".into())),
            ("m_MipCount".into(), Value::Scalar("2".into())),
            ("m_ImageCount".into(), Value::Scalar("6".into())),
            ("image data".into(), Value::Scalar(hex(&vec![0u8; 64 * 5]))),
        ]));
        assert!(
            inline_cubemap(
                &Bundle {
                    unity_version: "6000.0.71f1".into(),
                    files: Vec::new(),
                },
                &mut truncated,
            )
            .is_err()
        );
    }

    #[test]
    fn inline_cubemap_decodes_six_compressed_astc_faces_to_rgba32() {
        // 4x4 ASTC 6x6 (format 50) void-extent block encoding constant RGBA=(0xFF, 0x80, 0x40, 0xFF).
        let astc_void: [u8; 16] = [
            0xFC, 0xFD, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x80, 0x80, 0x40, 0x40,
            0xFF, 0xFF,
        ];
        let mut six_faces = Vec::with_capacity(16 * 6);
        for _ in 0..6 {
            six_faces.extend_from_slice(&astc_void);
        }
        let mut body = Value::Map(Map::from(vec![
            ("m_Width".into(), Value::Scalar("4".into())),
            ("m_Height".into(), Value::Scalar("4".into())),
            ("m_TextureFormat".into(), Value::Scalar("50".into())),
            ("m_MipCount".into(), Value::Scalar("1".into())),
            ("m_ImageCount".into(), Value::Scalar("6".into())),
            ("image data".into(), Value::Scalar(hex(&six_faces))),
        ]));
        inline_cubemap(
            &Bundle {
                unity_version: "6000.0.71f1".into(),
                files: Vec::new(),
            },
            &mut body,
        )
        .unwrap();
        let Value::Map(map) = body else {
            panic!("cubemap map")
        };
        assert_eq!(scalar_i64(&map, "m_TextureFormat"), Some(4));
        let Some(Value::Scalar(data_hex)) = map.get("image data") else {
            panic!("decoded cubemap hex")
        };
        let rgba = unhex(data_hex);
        assert_eq!(rgba.len(), 6 * 4 * 4 * 4);
        assert_eq!(&rgba[0..4], &[0xFF, 0x80, 0x40, 0xFF]);
    }
}

/// The uncompressed size of each block of a rewritten AssetBundle cache archive.
const CACHE_BLOCK_SIZE: usize = 128 * 1024;
/// Block flags: compression (low six bits) and streamed block bit.
const CACHE_COMPRESSION_MASK: u16 = 0x3f;
const CACHE_LZ4: u16 = 2;
const CACHE_STREAMED: u16 = 0x40;
/// Header flags of a rewritten archive with pure-Rust LZ4 block/directory info:
/// LZ4 (2), stored together (0x40), after the blocks (0x80).
pub const CACHE_REWRITTEN_FLAGS_LZ4: u32 = 0x2 | 0x40 | 0x80;
/// Header flags of a rewritten archive with reference LZ4HC block/directory info:
/// LZ4HC (3), stored together (0x40), after the blocks (0x80).
pub const CACHE_REWRITTEN_FLAGS_LZ4HC: u32 = 0x3 | 0x40 | 0x80;
/// The LZ4HC level of a rewritten archive's block/directory information: the highest.
#[cfg(feature = "lz4-hc")]
const CACHE_INFO_LEVEL: i32 = 12;
/// The hash bytes preceding the block count in UnityFS block information.
const CACHE_INFO_HASH: usize = 16;

/// Compression backend for rewritten AssetBundle cache archives.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CacheCompression {
    /// Pure-Rust LZ4 (`lz4_flex`) for both content blocks and block/directory info
    /// (header flags [`CACHE_REWRITTEN_FLAGS_LZ4`]). Used by lightweight/mobile players.
    Lz4Flex,
    /// Reference `liblz4` default compression for content blocks and LZ4HC level 12 for
    /// block/directory info (header flags [`CACHE_REWRITTEN_FLAGS_LZ4HC`]), matching the
    /// Unity 6000.0.71f1 Editor (`tests/projects/networkcaching`).
    #[cfg(feature = "lz4-hc")]
    ReferenceLz4Hc,
}

/// An archive prepared for the AssetBundle cache.
pub struct CacheForm {
    /// The archive the cache stores.
    pub data: Vec<u8>,
    /// Whether it was rewritten (else it is the download itself).
    pub rewritten: bool,
    /// The room the cache must have free for it.
    pub required_space: u64,
}

/// Whether an archive with these blocks must be rewritten to be kept LZ4 (`compress`) or
/// uncompressed.
fn cache_needs_rewrite(blocks: &[Block], compress: bool) -> bool {
    // LZ4 (2) and LZ4HC (3).
    let lz4 = |flags: u16| flags & (CACHE_COMPRESSION_MASK & !1) == CACHE_LZ4;
    if compress && blocks.iter().any(|b| lz4(b.flags)) {
        return false;
    }
    blocks.iter().any(|b| {
        let compression = b.flags & CACHE_COMPRESSION_MASK;
        if b.flags & CACHE_STREAMED != 0 && compression != 0 {
            return true;
        }
        if compress {
            !lz4(b.flags)
        } else {
            compression != 0
        }
    })
}

/// The size of an archive with this layout uncompressed.
fn cache_uncompressed_size(layout: &Layout) -> u64 {
    let blocks_info = CACHE_INFO_HASH + 4 + 10 * layout.blocks.len();
    let directory: usize = 4 + layout
        .nodes
        .iter()
        .map(|n| 8 + 8 + 4 + n.path.len() + 1)
        .sum::<usize>();
    let content: u64 = layout.blocks.iter().map(|b| u64::from(b.size)).sum();
    (layout.header_size + blocks_info + directory) as u64 + content
}

#[cfg(feature = "lz4-hc")]
fn lz4_sys_bound(len: usize) -> Result<(i32, usize)> {
    let len = i32::try_from(len).context("an archive block is too large for LZ4")?;
    let bound = unsafe { lz4_sys::LZ4_compressBound(len) };
    anyhow::ensure!(bound > 0, "an archive block is too large for LZ4");
    Ok((len, bound as usize))
}

/// Appends `src` compressed as one LZ4 block (the reference library's default compression).
#[cfg(feature = "lz4-hc")]
fn lz4_sys_block(src: &[u8], out: &mut Vec<u8>) -> Result<()> {
    let (len, bound) = lz4_sys_bound(src.len())?;
    let start = out.len();
    out.resize(start + bound, 0);
    // SAFETY: `src` has `len` readable bytes and `out[start..]` has `bound` writable bytes.
    let written = unsafe {
        lz4_sys::LZ4_compress_default(
            src.as_ptr().cast(),
            out[start..].as_mut_ptr().cast(),
            len,
            bound as i32,
        )
    };
    anyhow::ensure!(written > 0 || src.is_empty(), "LZ4 compression failed");
    out.truncate(start + written.max(0) as usize);
    Ok(())
}

/// Appends `src` compressed as one LZ4HC block at [`CACHE_INFO_LEVEL`].
#[cfg(feature = "lz4-hc")]
fn lz4_sys_hc_block(src: &[u8], out: &mut Vec<u8>) -> Result<()> {
    let (len, bound) = lz4_sys_bound(src.len())?;
    let start = out.len();
    out.resize(start + bound, 0);
    // SAFETY: `src` has `len` readable bytes and `out[start..]` has `bound` writable bytes.
    let written = unsafe {
        lz4_sys::LZ4_compress_HC(
            src.as_ptr().cast(),
            out[start..].as_mut_ptr().cast(),
            len,
            bound as i32,
            CACHE_INFO_LEVEL,
        )
    };
    anyhow::ensure!(written > 0 || src.is_empty(), "LZ4HC compression failed");
    out.truncate(start + written.max(0) as usize);
    Ok(())
}

/// Pure-Rust cache-form conversion (LZ4 when `compress` is true, uncompressed streamed blocks
/// otherwise), using [`CacheCompression::Lz4Flex`] for lightweight/mobile players.
pub fn cache_form(data: &[u8], compress: bool) -> Result<CacheForm> {
    cache_form_with(data, compress, CacheCompression::Lz4Flex)
}

/// Prepares a downloaded AssetBundle archive for the AssetBundle cache using the selected
/// [`CacheCompression`] backend, keeping LZ4 archives when `compress` is true and uncompressed
/// archives otherwise.
pub fn cache_form_with(
    data: &[u8],
    compress: bool,
    compression: CacheCompression,
) -> Result<CacheForm> {
    let layout = Layout::read(data)?;
    if !cache_needs_rewrite(&layout.blocks, compress) {
        return Ok(CacheForm {
            data: data.to_vec(),
            rewritten: false,
            required_space: data.len() as u64,
        });
    }

    let content = layout.content(data, 0)?;
    let mut blocks = Vec::new();
    let mut stored = Vec::with_capacity(if compress {
        content.len() / 2
    } else {
        content.len()
    });
    for chunk in content.chunks(CACHE_BLOCK_SIZE) {
        let start = stored.len();
        if compress {
            match compression {
                CacheCompression::Lz4Flex => {
                    stored.extend_from_slice(&lz4_flex::block::compress(chunk));
                }
                #[cfg(feature = "lz4-hc")]
                CacheCompression::ReferenceLz4Hc => {
                    lz4_sys_block(chunk, &mut stored)?;
                }
            }
        } else {
            stored.extend_from_slice(chunk);
        }
        blocks.push(Block {
            size: chunk.len() as u32,
            stored: (stored.len() - start) as u32,
            flags: if compress { CACHE_LZ4 } else { CACHE_STREAMED },
        });
    }
    let mut info = vec![0u8; CACHE_INFO_HASH];
    info.extend((blocks.len() as u32).to_be_bytes());
    for block in &blocks {
        info.extend(block.size.to_be_bytes());
        info.extend(block.stored.to_be_bytes());
        info.extend(block.flags.to_be_bytes());
    }
    info.extend((layout.nodes.len() as u32).to_be_bytes());
    for node in &layout.nodes {
        info.extend(node.offset.to_be_bytes());
        info.extend(node.size.to_be_bytes());
        info.extend(node.flags.to_be_bytes());
        info.extend(node.path.as_bytes());
        info.push(0);
    }
    let (packed_info, rewritten_flags) = match compression {
        CacheCompression::Lz4Flex => (lz4_flex::block::compress(&info), CACHE_REWRITTEN_FLAGS_LZ4),
        #[cfg(feature = "lz4-hc")]
        CacheCompression::ReferenceLz4Hc => {
            let mut packed = Vec::new();
            lz4_sys_hc_block(&info, &mut packed)?;
            (packed, CACHE_REWRITTEN_FLAGS_LZ4HC)
        }
    };

    let mut out = b"UnityFS\0".to_vec();
    out.extend(layout.version.to_be_bytes());
    out.extend(layout.player.as_bytes());
    out.push(0);
    out.extend(layout.unity_version.as_bytes());
    out.push(0);
    let size_at = out.len();
    out.extend(0i64.to_be_bytes());
    out.extend((packed_info.len() as u32).to_be_bytes());
    out.extend((info.len() as u32).to_be_bytes());
    out.extend(rewritten_flags.to_be_bytes());
    if layout.version >= 7 {
        out.resize(out.len().div_ceil(16) * 16, 0);
    }
    out.extend(&stored);
    out.extend(&packed_info);
    let total = out.len() as i64;
    out[size_at..size_at + 8].copy_from_slice(&total.to_be_bytes());

    Ok(CacheForm {
        data: out,
        rewritten: true,
        required_space: cache_uncompressed_size(&layout),
    })
}

#[cfg(test)]
mod crc_tests {
    use super::*;

    /// A UnityFS format 8 archive: uncompressed block and directory information after the header
    /// (flags 0x240, as the Editor's bundles here), then `blocks` (uncompressed bytes, compression
    /// 0 none or 2 LZ4) whose content holds `nodes` (offset, size, path). Also each block's start.
    fn archive(blocks: &[(&[u8], u32)], nodes: &[(usize, usize, &str)]) -> (Vec<u8>, Vec<usize>) {
        let packed: Vec<Vec<u8>> = blocks
            .iter()
            .map(|(bytes, compression)| match compression {
                0 => bytes.to_vec(),
                2 => lz4_flex::block::compress(bytes),
                other => panic!("compression {other}"),
            })
            .collect();
        let mut info = vec![0u8; 16];
        info.extend((blocks.len() as u32).to_be_bytes());
        for ((bytes, compression), stored) in blocks.iter().zip(&packed) {
            info.extend((bytes.len() as u32).to_be_bytes());
            info.extend((stored.len() as u32).to_be_bytes());
            info.extend((*compression as u16).to_be_bytes());
        }
        info.extend((nodes.len() as u32).to_be_bytes());
        for (offset, size, path) in nodes {
            info.extend((*offset as i64).to_be_bytes());
            info.extend((*size as i64).to_be_bytes());
            info.extend(NODE_SERIALIZED.to_be_bytes());
            info.extend(path.as_bytes());
            info.push(0);
        }
        let mut out = b"UnityFS\0".to_vec();
        out.extend(8u32.to_be_bytes());
        out.extend(b"5.x.x\06000.0.71f1\0");
        let size_at = out.len();
        out.extend(0i64.to_be_bytes());
        out.extend((info.len() as u32).to_be_bytes());
        out.extend((info.len() as u32).to_be_bytes());
        out.extend(0x240u32.to_be_bytes());
        out.resize(out.len().div_ceil(16) * 16, 0);
        out.extend(&info);
        out.resize(out.len().div_ceil(16) * 16, 0);
        let mut starts = Vec::new();
        for stored in &packed {
            starts.push(out.len());
            out.extend(stored);
        }
        let total = out.len() as i64;
        out[size_at..size_at + 8].copy_from_slice(&total.to_be_bytes());
        (out, starts)
    }

    fn pattern(seed: u8, len: usize) -> Vec<u8> {
        (0..len).map(|i| seed.wrapping_add((i % 7) as u8)).collect()
    }

    /// Three blocks (LZ4, none, LZ4) holding two files with ten unowned bytes between them.
    fn three_blocks() -> (Vec<u8>, Vec<usize>, Vec<u8>) {
        let (a, b, c) = (pattern(1, 40), pattern(60, 24), pattern(120, 50));
        let content = [a.as_slice(), b.as_slice(), c.as_slice()].concat();
        let (data, starts) = archive(
            &[(a.as_slice(), 2), (b.as_slice(), 0), (c.as_slice(), 2)],
            &[(0, 30, "CAB-a"), (40, 74, "CAB-a.resS")],
        );
        (data, starts, content)
    }

    fn same_files(a: &Bundle, b: &Bundle) {
        let files = |x: &Bundle| -> Vec<(String, u32, Vec<u8>)> {
            x.files
                .iter()
                .map(|f| (f.path.clone(), f.flags, f.data.clone()))
                .collect()
        };
        assert_eq!(files(a), files(b));
    }

    fn mismatch(result: Result<Bundle>) -> String {
        let error = format!("{:#}", result.err().expect("a CRC mismatch"));
        assert!(error.contains("CRC mismatch"), "{error}");
        error
    }

    #[test]
    fn the_checksum_is_ieee_crc32_and_streams_across_blocks() {
        // CRC-32/ISO-HDLC's published check values, independent of any bundle.
        assert_eq!(crc32fast::hash(b"123456789"), 0xcbf4_3926);
        assert_eq!(
            crc32fast::hash(b"The quick brown fox jumps over the lazy dog"),
            0x414f_a339
        );
        assert_eq!(crc32fast::hash(b""), 0);
        let mut split = crc32fast::Hasher::new();
        split.update(b"1234");
        split.update(b"");
        split.update(b"56789");
        assert_eq!(split.finalize(), 0xcbf4_3926);
    }

    /// The Editor's bundles of `tests/projects/assetbundles` and the `CRC:` of their `.manifest`
    /// files, uncompressed, LZ4 (the scene's in six blocks) and LZMA.
    #[test]
    fn editor_bundles_match_their_manifest_crc_in_every_compression() {
        let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles");
        let mut things = Vec::new();
        for compression in ["none", "lz4", "lzma"] {
            for name in ["things", "scene"] {
                let path = root.join(compression).join(name);
                let data = std::fs::read(&path).unwrap();
                let manifest = std::fs::read_to_string(path.with_extension("manifest")).unwrap();
                let crc: u32 = manifest
                    .lines()
                    .find_map(|l| l.strip_prefix("CRC: "))
                    .expect("a CRC line")
                    .trim()
                    .parse()
                    .unwrap();
                assert_ne!(crc, 0);
                let checked = Bundle::parse_with_crc(&data, crc)
                    .unwrap_or_else(|e| panic!("{compression}/{name}: {e:#}"));
                same_files(&checked, &Bundle::parse(&data).unwrap());
                let error = mismatch(Bundle::parse_with_crc(&data, crc ^ 1));
                assert!(error.contains(&crc.to_string()), "{error}");
                if name == "things" {
                    things.push(crc);
                }
            }
        }
        // The same content, whatever its compression.
        assert_eq!(things, [things[0]; 3]);
    }

    #[test]
    fn the_checksum_covers_every_block_and_the_bytes_between_files() {
        let (data, starts, content) = three_blocks();
        let crc = crc32fast::hash(&content);
        let checked = Bundle::parse_with_crc(&data, crc).unwrap();
        same_files(&checked, &Bundle::parse(&data).unwrap());
        assert_eq!(checked.files[0].data, content[..30]);
        assert_eq!(checked.files[1].data, content[40..]);
        // Not the files alone, one block, the stored (compressed) bytes or the whole archive.
        let files = [&content[..30], &content[40..]].concat();
        for wrong in [
            crc32fast::hash(&files),
            crc32fast::hash(&content[64..]),
            crc32fast::hash(&data[starts[0]..]),
            crc32fast::hash(&data),
        ] {
            assert_ne!(wrong, crc);
            mismatch(Bundle::parse_with_crc(&data, wrong));
        }
    }

    #[test]
    fn a_zero_crc_skips_the_check_and_damaged_archives_fail() {
        let (data, starts, content) = three_blocks();
        let crc = crc32fast::hash(&content);
        // A changed byte of the uncompressed block: only a check notices.
        let mut changed = data.clone();
        changed[starts[1] + 5] ^= 0x55;
        let unchecked = Bundle::parse_with_crc(&changed, 0).unwrap();
        assert_ne!(unchecked.files[1].data, content[40..]);
        mismatch(Bundle::parse_with_crc(&changed, crc));
        // A damaged LZ4 block either does not decompress or does not match.
        let mut damaged = data.clone();
        damaged[starts[2] + 1] ^= 0xff;
        assert!(Bundle::parse_with_crc(&damaged, crc).is_err());
        // Truncated archives fail with and without a check.
        for end in [data.len() - 1, starts[1], 20] {
            assert!(Bundle::parse_with_crc(&data[..end], crc).is_err(), "{end}");
            assert!(Bundle::parse_with_crc(&data[..end], 0).is_err(), "{end}");
        }
        // Other archive kinds stay unsupported.
        let error = Bundle::parse_with_crc(b"UnityWeb\0\0\0\0\x03", crc).unwrap_err();
        assert!(format!("{error:#}").contains("not a UnityFS AssetBundle"));
    }

    #[test]
    fn written_bundles_round_trip_with_crc() {
        let cases = [
            Bundle {
                unity_version: "6000.0.71f1".into(),
                files: Vec::new(),
            },
            Bundle {
                unity_version: "6000.0.71f1".into(),
                files: vec![
                    BundleFile {
                        path: "4d/4d00.caw".into(),
                        flags: 0,
                        data: b"small".to_vec(),
                    },
                    BundleFile {
                        path: "4d/4d00.rsc.ref".into(),
                        flags: 0,
                        data: (0..300_000usize).map(|i| ((i * 7) % 251) as u8).collect(),
                    },
                    BundleFile {
                        path: "4d/4d00.iws.ref".into(),
                        flags: 4,
                        data: vec![0xAB; 200_000],
                    },
                ],
            },
        ];
        for bundle in cases {
            let bytes = bundle.write();
            let content: Vec<u8> = bundle
                .files
                .iter()
                .flat_map(|f| f.data.iter().copied())
                .collect();
            let crc = crc32fast::hash(&content);
            let parsed = Bundle::parse_with_crc(&bytes, crc).unwrap();
            assert_eq!(parsed.unity_version, bundle.unity_version);
            same_files(&parsed, &bundle);
        }
    }

    #[test]
    fn cache_form_lz4_flex_uses_lz4_info_flags_and_preserves_content() {
        let body: Vec<u8> = (0..150_000usize).map(|i| ((i * 13) % 251) as u8).collect();
        let (raw_bundle, _) = archive(&[(&body, 0)], &[(0, body.len(), "CAB-a")]);
        let kept = cache_form(&raw_bundle, false).unwrap();
        assert!(!kept.rewritten);
        assert_eq!(kept.data, raw_bundle);
        assert_eq!(kept.required_space, raw_bundle.len() as u64);

        let compressed = cache_form(&raw_bundle, true).unwrap();
        assert!(compressed.rewritten);
        let flags = u32::from_be_bytes(compressed.data[46..50].try_into().unwrap());
        assert_eq!(flags, CACHE_REWRITTEN_FLAGS_LZ4);
        let parsed = Bundle::parse(&compressed.data).unwrap();
        assert_eq!(parsed.files.len(), 1);
        assert_eq!(parsed.files[0].data, body);

        let uncompressed = cache_form(&compressed.data, false).unwrap();
        assert!(uncompressed.rewritten);
        let flags = u32::from_be_bytes(uncompressed.data[46..50].try_into().unwrap());
        assert_eq!(flags, CACHE_REWRITTEN_FLAGS_LZ4);
        let parsed = Bundle::parse(&uncompressed.data).unwrap();
        assert_eq!(parsed.files[0].data, body);
    }

    #[cfg(feature = "lz4-hc")]
    #[test]
    fn cache_form_reference_lz4hc_uses_lz4hc_info_flags_and_preserves_content() {
        let body: Vec<u8> = (0..150_000usize).map(|i| ((i * 13) % 251) as u8).collect();
        let (raw_bundle, _) = archive(&[(&body, 0)], &[(0, body.len(), "CAB-a")]);
        let compressed =
            cache_form_with(&raw_bundle, true, CacheCompression::ReferenceLz4Hc).unwrap();
        assert!(compressed.rewritten);
        let flags = u32::from_be_bytes(compressed.data[46..50].try_into().unwrap());
        assert_eq!(flags, CACHE_REWRITTEN_FLAGS_LZ4HC);
        let parsed = Bundle::parse(&compressed.data).unwrap();
        assert_eq!(parsed.files.len(), 1);
        assert_eq!(parsed.files[0].data, body);
    }

    #[test]
    fn archive_lazy_chunked_file_and_memory_match_eager_across_block_boundaries() {
        // 6 mixed blocks (LZ4, uncompressed, LZ4, 0-size, LZ4, LZ4) > LAZY_ARCHIVE_THRESHOLD.
        let b0 = pattern(11, 128 * 1024);
        let b1 = pattern(29, 128 * 1024);
        let b2 = pattern(47, 128 * 1024);
        let b3: Vec<u8> = Vec::new();
        let b4 = pattern(83, 128 * 1024);
        let b5 = pattern(101, 90_000);
        let content = [
            b0.as_slice(),
            b1.as_slice(),
            b2.as_slice(),
            b3.as_slice(),
            b4.as_slice(),
            b5.as_slice(),
        ]
        .concat();
        let crc = crc32fast::hash(&content);
        let cab_len = 140_000usize; // crosses block 0 -> block 1
        let ress_off = cab_len;
        let ress_len = content.len() - cab_len - 50_000; // crosses blocks 1..=5 (>=4 blocks!)
        let audio_off = ress_off + ress_len;
        let audio_len = 50_000usize;
        let (raw_archive, _) = archive(
            &[(&b0, 2), (&b1, 0), (&b2, 2), (&b3, 0), (&b4, 2), (&b5, 2)],
            &[
                (0, cab_len, "CAB-lazy"),
                (ress_off, ress_len, "CAB-lazy.resS"),
                (audio_off, audio_len, "CAB-lazy.resource"),
            ],
        );

        let dir = std::env::temp_dir().join(format!(
            "unbound-archive-lazy-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        std::fs::create_dir_all(&dir).unwrap();
        let offset = 13u64;
        let mut with_prefix = vec![0xEEu8; offset as usize];
        with_prefix.extend_from_slice(&raw_archive);
        let file_path = dir.join("offset.bundle");
        std::fs::write(&file_path, &with_prefix).unwrap();

        let lazy_file = Archive::open_file(&file_path, offset, 0).unwrap();
        let crc_file = Archive::open_file(&file_path, offset, crc).unwrap();
        let lazy_mem = Archive::open_bytes(raw_archive.clone(), 0).unwrap();
        let crc_mem = Archive::open_bytes(raw_archive.clone(), crc).unwrap();
        #[cfg(unix)]
        {
            assert!(matches!(lazy_file.storage, ArchiveStorage::Chunked(_)));
            assert!(matches!(crc_file.storage, ArchiveStorage::Chunked(_)));
        }
        #[cfg(not(unix))]
        {
            assert!(matches!(lazy_file.storage, ArchiveStorage::Eager(_)));
            assert!(matches!(crc_file.storage, ArchiveStorage::Eager(_)));
        }
        assert!(matches!(lazy_mem.storage, ArchiveStorage::Chunked(_)));
        assert!(matches!(crc_mem.storage, ArchiveStorage::Chunked(_)));

        // Unlinking the backing file on Unix leaves an open lazy Archive completely readable.
        #[cfg(unix)]
        std::fs::remove_file(&file_path).unwrap();

        for arch in [&lazy_file, &crc_file, &lazy_mem, &crc_mem] {
            assert_eq!(
                arch.file_bytes("CAB-lazy").unwrap().as_ref(),
                &content[..cab_len]
            );
            // Large multi-block span (>= 4 blocks) with partial start and partial end.
            assert_eq!(
                arch.file_bytes("CAB-lazy.resS").unwrap().as_ref(),
                &content[ress_off..ress_off + ress_len]
            );
            assert_eq!(
                arch.file_bytes("CAB-lazy.resource").unwrap().as_ref(),
                &content[audio_off..audio_off + audio_len]
            );
            // Small stream reads crossing 1 and 2 block boundaries (repeated to exercise LRU cache).
            for _ in 0..2 {
                assert_eq!(
                    arch.stream("archive:/CAB-lazy/CAB-lazy.resS", 100, 2000)
                        .unwrap()
                        .as_ref(),
                    &content[ress_off + 100..ress_off + 2100]
                );
                let cross_off = 128 * 1024 - 500;
                assert_eq!(
                    arch.stream("CAB-lazy.resS", cross_off, 1000)
                        .unwrap()
                        .as_ref(),
                    &content[ress_off + cross_off..ress_off + cross_off + 1000]
                );
            }
        }

        // Wrong CRC fails with CrcMismatch on both LZ4 multi-block and >1 MiB uncompressed paths.
        std::fs::write(&file_path, &with_prefix).unwrap();
        let err = Archive::open_file(&file_path, offset, crc ^ 1)
            .err()
            .expect("mismatch");
        let mm = err.downcast_ref::<CrcMismatch>().unwrap();
        assert_eq!((mm.expected, mm.actual), (crc ^ 1, crc));

        let big_raw = pattern(7, 1_500_000);
        let big_crc = crc32fast::hash(&big_raw);
        let (uncomp_archive, _) = archive(&[(&big_raw, 0)], &[(0, big_raw.len(), "CAB-raw")]);
        let uncomp_path = dir.join("uncomp.bundle");
        std::fs::write(&uncomp_path, &uncomp_archive).unwrap();
        let ok_uncomp = Archive::open_file(&uncomp_path, 0, big_crc).unwrap();
        assert_eq!(
            ok_uncomp.file_bytes("CAB-raw").unwrap().as_ref(),
            big_raw.as_slice()
        );
        let bad_uncomp = Archive::open_file(&uncomp_path, 0, big_crc ^ 1)
            .err()
            .expect("mismatch");
        assert_eq!(
            bad_uncomp.downcast_ref::<CrcMismatch>().unwrap().actual,
            big_crc
        );

        // Truncated archive fails even when crc == 0.
        let trunc_path = dir.join("trunc.bundle");
        std::fs::write(&trunc_path, &raw_archive[..raw_archive.len() - 1]).unwrap();
        assert!(Archive::open_file(&trunc_path, 0, 0).is_err());
        assert!(Archive::open_slice(&raw_archive[..raw_archive.len() - 1], 0).is_err());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn hex_and_unhex_round_trip_all_byte_values() {
        let all: Vec<u8> = (0..=255u8).collect();
        let encoded = hex(&all);
        assert_eq!(encoded.len(), 512);
        assert_eq!(unhex(&encoded), all);
        assert_eq!(unhex(&encoded.to_ascii_uppercase()), all);
        assert!(hex(&[]).is_empty());
        assert!(unhex("").is_empty());
    }

    #[test]
    fn lzma_truncated_blocks_fail_cleanly_and_editor_lzma_archive_opens() {
        let mut dst = [0u8; 16];
        assert!(decompress_into(&[0u8; 4], 1, &mut dst).is_err());
        assert!(decompress_into(&[0x5d, 0, 0, 0x10, 0, 0, 1, 2], 1, &mut dst).is_err());

        let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles/lzma");
        for name in ["things", "scene"] {
            let path = root.join(name);
            let manifest = std::fs::read_to_string(path.with_extension("manifest")).unwrap();
            let crc: u32 = manifest
                .lines()
                .find_map(|l| l.strip_prefix("CRC: "))
                .unwrap()
                .trim()
                .parse()
                .unwrap();
            let arch = Archive::open_file(&path, 0, crc).unwrap();
            let bundle = Bundle::parse_with_crc(&std::fs::read(&path).unwrap(), crc).unwrap();
            assert_eq!(arch.nodes.len(), bundle.files.len());
            for f in &bundle.files {
                assert_eq!(
                    arch.file_bytes(&f.path).unwrap().as_ref(),
                    f.data.as_slice()
                );
            }
        }
    }

    #[test]
    fn header_documents_and_documents_for_ids_decode_only_requested_objects() {
        let base = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles");
        for kind in ["lz4", "lzma"] {
            let path = base.join(kind).join("things");
            let arch = Archive::open_file(&path, 0, 0).unwrap();
            let serialized = arch
                .nodes
                .iter()
                .find(|n| n.flags & NODE_SERIALIZED != 0)
                .expect("serialized node");
            let full = arch.documents(&serialized.path).unwrap();
            assert!(full.len() > 2, "expected multiple objects in {kind}/things");

            // header_documents decodes strictly AssetBundle (142) and MonoScript (115) objects.
            let headers = arch.header_documents(&serialized.path).unwrap();
            assert!(!headers.is_empty());
            assert!(
                headers
                    .iter()
                    .all(|d| d.class_id == 142 || d.class_id == 115)
            );
            let expected_header_ids: Vec<i64> = full
                .iter()
                .filter(|d| d.class_id == 142 || d.class_id == 115)
                .map(|d| d.file_id)
                .collect();
            let actual_header_ids: Vec<i64> = headers.iter().map(|d| d.file_id).collect();
            assert_eq!(actual_header_ids, expected_header_ids);

            // Empty id list returns empty vec without error.
            assert!(
                arch.documents_for_ids(&serialized.path, &[])
                    .unwrap()
                    .is_empty()
            );

            // Single non-header id and multi-id subset decode exact matching documents.
            let non_header: Vec<i64> = full
                .iter()
                .filter(|d| d.class_id != 142 && d.class_id != 115)
                .take(2)
                .map(|d| d.file_id)
                .collect();
            assert!(!non_header.is_empty());
            let single = arch
                .documents_for_ids(&serialized.path, &non_header[..1])
                .unwrap();
            assert_eq!(single.len(), 1);
            assert_eq!(single[0].file_id, non_header[0]);

            let subset = arch
                .documents_for_ids(&serialized.path, &non_header)
                .unwrap();
            let subset_ids: Vec<i64> = subset.iter().map(|d| d.file_id).collect();
            assert_eq!(subset_ids, non_header);
            for doc in &subset {
                let full_doc = full.iter().find(|d| d.file_id == doc.file_id).unwrap();
                assert_eq!(doc.class_id, full_doc.class_id);
                assert_eq!(doc.type_name, full_doc.type_name);
            }
        }
    }

    #[test]
    fn documents_for_closure_follows_local_refs_and_respects_skip_and_crc() {
        let base = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles");
        for kind in ["lz4", "lzma"] {
            let path = base.join(kind).join("things");
            let arch = Archive::open_file(&path, 0, 0).unwrap();
            let serialized = arch
                .nodes
                .iter()
                .find(|n| n.flags & NODE_SERIALIZED != 0)
                .expect("serialized node");
            let full = arch.documents(&serialized.path).unwrap();
            let go = full
                .iter()
                .find(|d| d.class_id == 1)
                .expect("GameObject in things bundle");
            let closure = arch
                .documents_for_closure(&serialized.path, &[go.file_id], &[])
                .unwrap();
            // A GameObject's transitive closure includes itself and at least its Transform (class 4)
            // while excluding bundle header objects (142/115) and unrelated assets in the file.
            assert!(closure.iter().any(|d| d.file_id == go.file_id));
            assert!(
                closure.iter().any(|d| d.class_id == 4),
                "expected Transform in GameObject closure for {kind}/things"
            );
            assert!(
                closure
                    .iter()
                    .all(|d| d.class_id != 142 && d.class_id != 115),
                "closure must exclude AssetBundle/MonoScript header objects"
            );
            assert!(
                closure.len() < full.len(),
                "closure ({}) should decode fewer objects than full file ({}) for {kind}/things",
                closure.len(),
                full.len()
            );

            // Passing a dependency in `skip` prevents re-decoding it while still returning `go`.
            let transform_id = closure.iter().find(|d| d.class_id == 4).unwrap().file_id;
            let skipped = arch
                .documents_for_closure(&serialized.path, &[go.file_id], &[transform_id])
                .unwrap();
            assert!(skipped.iter().any(|d| d.file_id == go.file_id));
            assert!(!skipped.iter().any(|d| d.file_id == transform_id));

            // Empty seeds returns empty without error.
            assert!(
                arch.documents_for_closure(&serialized.path, &[], &[])
                    .unwrap()
                    .is_empty()
            );
        }

        // Control: chunked LZ4 archive (>4 MiB, exercising both rayon parallel Hasher::combine and
        // multi-batch streaming CRC verification) validates cleanly via open_bytes, open_slice, and
        // open_file, and rejects a mismatched CRC cleanly.
        let mut payload = vec![0u8; 4 * 1024 * 1024 + 512 * 1024];
        for (i, b) in payload.iter_mut().enumerate() {
            *b = ((i * 29 + 11) & 0xff) as u8;
        }
        let bundle = Bundle {
            unity_version: "6000.0.71f1".into(),
            files: vec![BundleFile {
                path: "CAB-crc-ctrl".into(),
                flags: 0,
                data: payload,
            }],
        };
        let (bytes, crc) = bundle.write_with_compression(2, false).unwrap();
        assert_ne!(crc, 0);
        let ok = Archive::open_bytes(bytes.clone(), crc).unwrap();
        assert!(matches!(ok.storage, ArchiveStorage::Chunked(_)));
        let ok_slice = Archive::open_slice(&bytes, crc).unwrap();
        assert!(matches!(ok_slice.storage, ArchiveStorage::Chunked(_)));
        let tmp_dir =
            std::env::temp_dir().join(format!("unbound-crc-multi-batch-{}", std::process::id()));
        let _ = std::fs::create_dir_all(&tmp_dir);
        let tmp_path = tmp_dir.join("multi.bundle");
        std::fs::write(&tmp_path, &bytes).unwrap();
        let ok_file = Archive::open_file(&tmp_path, 0, crc).unwrap();
        #[cfg(unix)]
        assert!(matches!(ok_file.storage, ArchiveStorage::Chunked(_)));
        let err_file = Archive::open_file(&tmp_path, 0, crc ^ 1)
            .err()
            .expect("bad file CRC must fail");
        assert!(err_file.downcast_ref::<CrcMismatch>().is_some());
        let _ = std::fs::remove_dir_all(&tmp_dir);
        let err = Archive::open_bytes(bytes, crc ^ 1)
            .err()
            .expect("bad CRC must fail");
        assert!(err.downcast_ref::<CrcMismatch>().is_some());
    }

    #[test]
    fn global_block_cache_enforces_cap_and_purges_archive() {
        let mut cache = GlobalBlockCache::default();
        let half = GLOBAL_CHUNK_CACHE_MAX_BYTES / 2;
        cache.insert((1, 0), Arc::from(vec![1u8; half]));
        cache.insert((1, 1), Arc::from(vec![2u8; half]));
        assert_eq!(cache.bytes, half * 2);
        // Inserting another half-cap block evicts the oldest entry to stay within the global cap.
        cache.insert((2, 0), Arc::from(vec![3u8; half]));
        assert!(cache.bytes <= GLOBAL_CHUNK_CACHE_MAX_BYTES);
        assert!(cache.get((1, 0)).is_none());
        assert!(cache.get((1, 1)).is_some());
        assert!(cache.get((2, 0)).is_some());

        // Purging archive 1 reclaims its remaining bytes while preserving archive 2.
        cache.purge_archive(1);
        assert!(cache.get((1, 1)).is_none());
        assert!(cache.get((2, 0)).is_some());
        assert_eq!(cache.bytes, half);
    }

    #[test]
    fn inline_sprite_normalizes_binary_sprite_layout() {
        let mut rect = Map::default();
        rect.0.push(("x".into(), Value::Scalar("0".into())));
        rect.0.push(("width".into(), Value::Scalar("64".into())));

        let mut color = Map::default();
        color
            .0
            .push(("rgba".into(), Value::Scalar("4294967295".into())));
        let mut bone = Map::default();
        bone.0.push(("color".into(), Value::Map(color)));

        let mut trect = Map::default();
        trect.0.push(("x".into(), Value::Scalar("0".into())));
        let mut sub = Map::default();
        sub.0.push(("indexCount".into(), Value::Scalar("6".into())));
        let mut vd = Map::default();
        vd.0.push(("m_VertexCount".into(), Value::Scalar("4".into())));
        vd.0.push(("m_DataSize".into(), Value::Scalar("001122334455".into())));

        let mut rd = Map::default();
        rd.0.push(("textureRect".into(), Value::Map(trect)));
        rd.0.push(("m_SubMeshes".into(), Value::Seq(vec![Value::Map(sub)])));
        rd.0.push(("m_VertexData".into(), Value::Map(vd)));

        let mut body = Map::default();
        body.0
            .push(("m_IsPolygon".into(), Value::Scalar("false".into())));
        body.0.push(("m_Rect".into(), Value::Map(rect)));
        body.0
            .push(("m_Bones".into(), Value::Seq(vec![Value::Map(bone)])));
        body.0.push(("m_RD".into(), Value::Map(rd)));
        let mut val = Value::Map(body);

        inline_sprite(&mut val);

        let Value::Map(m) = &val else {
            panic!("expected map")
        };
        assert_eq!(m.get("m_IsPolygon"), Some(&Value::Scalar("0".into())));
        let Value::Map(r) = m.get("m_Rect").unwrap() else {
            panic!()
        };
        assert_eq!(r.get("serializedVersion"), Some(&Value::Scalar("2".into())));
        let Value::Seq(bones) = m.get("m_Bones").unwrap() else {
            panic!()
        };
        let Value::Map(b0) = &bones[0] else { panic!() };
        let Value::Map(c0) = b0.get("color").unwrap() else {
            panic!()
        };
        assert_eq!(
            c0.get("serializedVersion"),
            Some(&Value::Scalar("2".into()))
        );
        let Value::Map(rd_m) = m.get("m_RD").unwrap() else {
            panic!()
        };
        assert_eq!(
            rd_m.get("serializedVersion"),
            Some(&Value::Scalar("3".into()))
        );
        let Value::Map(tr) = rd_m.get("textureRect").unwrap() else {
            panic!()
        };
        assert_eq!(
            tr.get("serializedVersion"),
            Some(&Value::Scalar("2".into()))
        );
        let Value::Seq(subs) = rd_m.get("m_SubMeshes").unwrap() else {
            panic!()
        };
        let Value::Map(s0) = &subs[0] else { panic!() };
        assert_eq!(
            s0.get("serializedVersion"),
            Some(&Value::Scalar("2".into()))
        );
        let Value::Map(vd_m) = rd_m.get("m_VertexData").unwrap() else {
            panic!()
        };
        assert_eq!(
            vd_m.get("serializedVersion"),
            Some(&Value::Scalar("3".into()))
        );
        assert_eq!(vd_m.get("m_DataSize"), Some(&Value::Scalar("6".into())));
        assert_eq!(
            vd_m.get("_typelessdata"),
            Some(&Value::Scalar("001122334455".into()))
        );

        // Idempotent when called twice.
        inline_sprite(&mut val);
        let Value::Map(m2) = &val else { panic!() };
        let Value::Map(rd2) = m2.get("m_RD").unwrap() else {
            panic!()
        };
        let Value::Map(vd2) = rd2.get("m_VertexData").unwrap() else {
            panic!()
        };
        assert_eq!(vd2.get("m_DataSize"), Some(&Value::Scalar("6".into())));
        assert_eq!(
            vd2.get("_typelessdata"),
            Some(&Value::Scalar("001122334455".into()))
        );

        let mut true_body = Map::default();
        true_body
            .0
            .push(("m_IsPolygon".into(), Value::Scalar("true".into())));
        let mut v2_rd = Map::default();
        v2_rd
            .0
            .push(("m_SourceSkin".into(), Value::Seq(Vec::new())));
        true_body.0.push(("m_RD".into(), Value::Map(v2_rd)));
        let mut true_val = Value::Map(true_body);
        inline_sprite(&mut true_val);
        let Value::Map(tm) = &true_val else { panic!() };
        assert_eq!(tm.get("m_IsPolygon"), Some(&Value::Scalar("1".into())));
        let Value::Map(trd) = tm.get("m_RD").unwrap() else {
            panic!()
        };
        assert_eq!(
            trd.get("serializedVersion"),
            Some(&Value::Scalar("2".into()))
        );
    }

    #[test]
    fn write_with_compression_round_trips_all_modes_crc_and_version_stripping() {
        let payload_a: Vec<u8> = (0..180_000).map(|i| ((i * 31 + 7) % 251) as u8).collect();
        let payload_b = b"stream-resource-payload-1234567890".to_vec();
        let bundle = Bundle {
            unity_version: "6000.0.71f1".to_string(),
            files: vec![
                BundleFile {
                    path: "CAB-test0001".to_string(),
                    flags: NODE_SERIALIZED,
                    data: payload_a.clone(),
                },
                BundleFile {
                    path: "CAB-test0001.resS".to_string(),
                    flags: 0,
                    data: payload_b.clone(),
                },
            ],
        };

        let mut expected_crc = None;
        for compression in [0u32, 1, 2, 3] {
            let (bytes, crc) = bundle
                .write_with_compression(compression, false)
                .unwrap_or_else(|e| panic!("compression {compression} failed: {e}"));
            if let Some(prev) = expected_crc {
                assert_eq!(crc, prev, "CRC must be identical across compression modes");
            } else {
                expected_crc = Some(crc);
            }

            let parsed = Bundle::parse_with_crc(&bytes, crc)
                .unwrap_or_else(|e| panic!("parse_with_crc compression {compression}: {e}"));
            assert_eq!(parsed.unity_version, "6000.0.71f1");
            assert_eq!(parsed.files.len(), 2);
            assert_eq!(parsed.files[0].path, "CAB-test0001");
            assert_eq!(parsed.files[0].flags, NODE_SERIALIZED);
            assert_eq!(parsed.files[0].data, payload_a);
            assert_eq!(parsed.files[1].path, "CAB-test0001.resS");
            assert_eq!(parsed.files[1].data, payload_b);

            // Wrong CRC must be rejected.
            assert!(Bundle::parse_with_crc(&bytes, crc ^ 1).is_err());

            // Archive::open_slice must also read every file cleanly.
            let arch = Archive::open_slice(&bytes, crc)
                .unwrap_or_else(|e| panic!("Archive::open_slice compression {compression}: {e}"));
            assert_eq!(
                arch.file_bytes("CAB-test0001").unwrap().as_ref(),
                payload_a.as_slice()
            );
            assert_eq!(
                arch.file_bytes("CAB-test0001.resS").unwrap().as_ref(),
                payload_b.as_slice()
            );
        }

        // strip_unity_version writes 0.0.0 in the UnityFS header.
        let (stripped, crc) = bundle.write_with_compression(2, true).unwrap();
        let parsed = Bundle::parse_with_crc(&stripped, crc).unwrap();
        assert_eq!(parsed.unity_version, "0.0.0");
    }

    /// An editor-made LZMA bundle (one block for the whole content) goes the eager way: the block
    /// cannot be looked up by offset, so its content has to be materialized next to the input.
    #[test]
    fn an_editor_lzma_bundle_is_read_in_one_go() {
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/assetbundles/Reference/bundles/lzma/things");
        let arch = Archive::open_bytes(std::fs::read(&path).unwrap(), 0).unwrap();
        assert!(matches!(arch.storage, ArchiveStorage::Eager(_)));
        assert!(!arch.nodes.is_empty());
    }

    #[test]
    fn slim_shader_reads_parsed_form_and_falls_back_to_top_level_name() {
        let mut standard = Value::Map(Map::from(vec![
            ("m_Name".into(), Value::Scalar("StemFallback".into())),
            (
                "m_ParsedForm".into(),
                Value::Map(Map::from(vec![(
                    "m_Name".into(),
                    Value::Scalar("TextMeshPro/Mobile/Distance Field".into()),
                )])),
            ),
        ]));
        slim_shader(&mut standard);
        assert_eq!(
            standard.get("m_Name").and_then(Value::as_str),
            Some("TextMeshPro/Mobile/Distance Field")
        );

        let mut top_level_only = Value::Map(Map::from(vec![
            (
                "m_Name".into(),
                Value::Scalar("TextMeshPro/Distance Field".into()),
            ),
            (
                "m_Script".into(),
                Value::Scalar("Shader \"ignored\" {}".into()),
            ),
        ]));
        slim_shader(&mut top_level_only);
        assert_eq!(
            top_level_only.get("m_Name").and_then(Value::as_str),
            Some("TextMeshPro/Distance Field")
        );
        assert!(top_level_only.get("m_Script").is_none());

        let mut empty_parsed = Value::Map(Map::from(vec![
            ("m_Name".into(), Value::Scalar("Custom/Fallback".into())),
            (
                "m_ParsedForm".into(),
                Value::Map(Map::from(vec![(
                    "m_Name".into(),
                    Value::Scalar(String::new()),
                )])),
            ),
        ]));
        slim_shader(&mut empty_parsed);
        assert_eq!(
            empty_parsed.get("m_Name").and_then(Value::as_str),
            Some("Custom/Fallback")
        );

        let mut missing = Value::Map(Map::default());
        slim_shader(&mut missing);
        assert_eq!(missing.get("m_Name").and_then(Value::as_str), Some(""));
    }

    #[test]
    fn compact_mode_keeps_non_readable_blocks_compact_and_decodes_readable_blocks() {
        let make_etc2_tex = |readable: i64| {
            // 4x4 ETC2_RGB4 (format 45) = 8 bytes (one compressed block)
            Value::Map(Map::from(vec![
                ("m_Name".into(), Value::Scalar("Compressed".into())),
                ("m_Width".into(), Value::Scalar("4".into())),
                ("m_Height".into(), Value::Scalar("4".into())),
                ("m_MipCount".into(), Value::Scalar("1".into())),
                ("m_TextureFormat".into(), Value::Scalar("45".into())),
                ("m_IsReadable".into(), Value::Scalar(readable.to_string())),
                (
                    "image data".into(),
                    Value::Scalar("0000000000000000".into()),
                ),
            ]))
        };
        let empty = Archive {
            unity_version: String::new(),
            nodes: Vec::new(),
            storage: ArchiveStorage::Eager(Vec::new()),
            serialized_indices: Mutex::new(HashMap::new()),
        };

        let mut non_readable = make_etc2_tex(0);
        inline_texture_with_mode(&empty, &mut non_readable, true).unwrap();
        assert_eq!(
            non_readable.get("m_TextureFormat").and_then(Value::as_str),
            Some("45"),
            "non-readable compressed texture should stay compact"
        );
        assert_eq!(
            non_readable
                .get("image data")
                .and_then(Value::as_str)
                .map(str::len),
            Some(16),
            "8 compressed bytes = 16 hex chars"
        );

        let mut readable = make_etc2_tex(1);
        inline_texture_with_mode(&empty, &mut readable, true).unwrap();
        assert_eq!(
            readable.get("m_TextureFormat").and_then(Value::as_str),
            Some("4"),
            "readable compressed texture must decode to RGBA32 so CPU GetPixel/GetPixels work"
        );
        assert_eq!(
            readable
                .get("image data")
                .and_then(Value::as_str)
                .map(str::len),
            Some(4 * 4 * 4 * 2),
        );
    }

    #[test]
    fn decode_eac_norm_rgba_f32_handles_eac_r_rg_measured_control_npot_and_errors() {
        let to_f32s = |bytes: Vec<u8>| -> Vec<f32> {
            assert_eq!(bytes.len() % 4, 0);
            bytes
                .chunks_exact(4)
                .map(|c| f32::from_le_bytes([c[0], c[1], c[2], c[3]]))
                .collect()
        };
        // EAC_R block: base=136 (0x88), multiplier=0 (effective 1), table=2, index=0 (modifier=-2)
        // -> raw = 136*8 + 4 - 2 = 1090, where measured ((1090*65567+1024)/2048 = 34896) differs
        // from unmeasured ((1090*65535+1023)/2047 = 34897) by 1 LSB.
        let r_block = [0x88u8, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        let measured = to_f32s(decode_eac_norm_rgba_f32(41, &r_block, 3, 2, true).unwrap());
        let unmeasured = to_f32s(decode_eac_norm_rgba_f32(41, &r_block, 3, 2, false).unwrap());
        assert_eq!(measured.len(), 3 * 2 * 4);
        assert_eq!(unmeasured.len(), 3 * 2 * 4);
        // R channel is decoded; G=0, B=0, A=1 for EAC_R.
        assert_eq!(measured[0], 34896.0 / 65535.0);
        assert_eq!(unmeasured[0], 34897.0 / 65535.0);
        assert_eq!(measured[1], 0.0);
        assert_eq!(measured[2], 0.0);
        assert_eq!(measured[3], 1.0);
        // Compat control: measured and unmeasured formulas produce distinct values at raw=1090.
        assert_ne!(measured[0], unmeasured[0]);

        // EAC_RG (43) decodes both R and G channels with B=0, A=1.
        let mut rg_block = [0u8; 16];
        rg_block[0] = 0x80;
        rg_block[1] = 0x10;
        rg_block[8] = 0x40;
        rg_block[9] = 0x10;
        let rg = to_f32s(decode_eac_norm_rgba_f32(43, &rg_block, 4, 4, true).unwrap());
        assert_eq!(rg.len(), 4 * 4 * 4);
        assert!(rg[0] > rg[1] && rg[1] > 0.0);
        assert_eq!(rg[2], 0.0);
        assert_eq!(rg[3], 1.0);

        // Short buffers and unsupported formats fail explicitly.
        assert!(decode_eac_norm_rgba_f32(41, &r_block[..4], 4, 4, true).is_none());
        assert!(decode_eac_norm_rgba_f32(43, &r_block, 4, 4, true).is_none());
        assert!(decode_eac_norm_rgba_f32(45, &rg_block, 4, 4, true).is_none());
    }
}

#[cfg(test)]
mod storage_tests {
    use super::*;

    /// What `open_bytes` keeps for the archive it returns: the caller's buffer with blocks read on
    /// demand, or the buffer plus the whole unpacked content. Only LZ4/uncompressed blocks larger
    /// than `LAZY_ARCHIVE_THRESHOLD` can be found by offset; nonzero CRC is verified via streaming
    /// batches while still keeping the archive chunked.
    #[test]
    fn only_chunked_lz4_above_threshold_is_seekable() {
        let layout = |compressions: &[u16]| Layout {
            version: 8,
            player: String::new(),
            unity_version: String::new(),
            header_size: 0,
            blocks: compressions
                .iter()
                .map(|&flags| Block {
                    size: 128 * 1024,
                    stored: 128 * 1024,
                    flags,
                })
                .collect(),
            nodes: Vec::new(),
            data_start: 0,
        };
        let above_threshold = 2 * (128 * 1024) + 1;
        assert!(
            layout(&[2, 3]).is_chunk_seekable(above_threshold),
            "LZ4 chunks"
        );
        assert!(
            layout(&[0, 2]).is_chunk_seekable(above_threshold),
            "uncompressed and LZ4 blocks"
        );
        assert!(
            !layout(&[1]).is_chunk_seekable(above_threshold),
            "an LZMA block is one stream, not a table of chunks"
        );
        assert!(
            !layout(&[0, 2]).is_chunk_seekable(128 * 1024),
            "a tiny archive is decoded eagerly"
        );
    }
}
