use alloc::{
    format,
    string::{String, ToString as _},
    sync::Arc,
    vec::Vec,
};
use core::{
    fmt,
    hash::{Hash, Hasher},
    sync::atomic::{AtomicBool, AtomicU64, Ordering},
};
use std::{
    io::Write as _,
    path::{Path, PathBuf},
    process::{Command, Stdio},
    sync::OnceLock,
    thread::{self, JoinHandle},
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

use hashbrown::{Equivalent, HashMap};
use objc2::{
    available,
    rc::{autoreleasepool, Retained},
    runtime::ProtocolObject,
};
use objc2_foundation::{NSArray, NSError, NSProcessInfo, NSString, NSURL};
use objc2_metal::{
    MTLBinaryArchive, MTLBinaryArchiveDescriptor, MTLCompileOptions, MTLComputePipelineDescriptor,
    MTLComputePipelineState, MTLDevice, MTLLanguageVersion, MTLLibrary,
    MTLMeshRenderPipelineDescriptor, MTLPipelineOption, MTLRenderPipelineDescriptor,
    MTLRenderPipelineState,
};
use parking_lot::{Condvar, Mutex, RwLock};

/// Maximum number of compiled `MTLLibrary` objects retained in memory per device.
const MAX_CACHED_LIBRARIES: usize = 2048;
/// Number of least-recently-used `MTLLibrary` entries evicted when the cache reaches capacity.
const LIBRARY_EVICT_BATCH: usize = 256;
/// Quiet period after the last archive miss before the background thread serializes a shard.
const FLUSH_DEBOUNCE: Duration = Duration::from_secs(5);
/// Maximum elapsed time from the first unflushed archive miss before serializing a shard even
/// during continuous shader compilation bursts.
const MAX_FLUSH_AGE: Duration = Duration::from_secs(20);
/// Maximum number of read-only `.binarchive` shard files retained per cache key directory.
const MAX_SHARD_FILES: usize = 16;
/// Maximum total bytes of `.binarchive` shards retained per cache key directory (128 MiB).
const MAX_SHARD_BYTES: u64 = 128 * 1024 * 1024;
/// File extension for serialized Metal binary archive shards.
const SHARD_EXTENSION: &str = "binarchive";
/// Subdirectory under a binary-archive cache key directory storing persisted `.mlib` libraries.
const LIB_CACHE_SUBDIR: &str = "msl-lib-v1";
/// Container format version for persisted compiled `MTLLibrary` payloads.
const LIB_CACHE_FORMAT_VERSION: u32 = 1;
/// Container header magic bytes (`UNBMLIB\0`).
const LIB_CACHE_MAGIC: [u8; 8] = *b"UNBMLIB\0";
/// Fixed binary container header length in bytes.
const LIB_CACHE_HEADER_LEN: usize = 48;
/// File extension for persisted compiled Metal shader libraries.
const LIB_CACHE_EXTENSION: &str = "mlib";
/// Maximum number of persisted `.mlib` files retained per cache key directory.
const MAX_LIB_CACHE_FILES: usize = 4096;
/// Maximum total bytes of persisted `.mlib` files retained per cache key directory (256 MiB).
const MAX_LIB_CACHE_BYTES: u64 = 256 * 1024 * 1024;

static SHARD_SEQ: AtomicU64 = AtomicU64::new(0);
static LIB_TMP_SEQ: AtomicU64 = AtomicU64::new(0);

/// Snapshot of Metal pipeline & shader library cache activity for diagnostics and tests.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct MetalPipelineCacheStats {
    pub binary_archive_enabled: bool,
    pub binary_archive_loaded_shards: u64,
    pub render_pso_hits: u64,
    pub render_pso_misses: u64,
    pub compute_pso_hits: u64,
    pub compute_pso_misses: u64,
    pub archive_additions: u64,
    pub archive_add_errors: u64,
    pub archive_flushes: u64,
    pub library_hits: u64,
    pub library_disk_hits: u64,
    pub library_misses: u64,
    pub render_pso_compile_ns: u64,
    pub compute_pso_compile_ns: u64,
    pub library_compile_ns: u64,
}

#[derive(Default)]
struct AtomicStats {
    binary_archive_enabled: AtomicBool,
    binary_archive_loaded_shards: AtomicU64,
    render_pso_hits: AtomicU64,
    render_pso_misses: AtomicU64,
    compute_pso_hits: AtomicU64,
    compute_pso_misses: AtomicU64,
    archive_additions: AtomicU64,
    archive_add_errors: AtomicU64,
    archive_flushes: AtomicU64,
    library_hits: AtomicU64,
    library_disk_hits: AtomicU64,
    library_misses: AtomicU64,
    render_pso_compile_ns: AtomicU64,
    compute_pso_compile_ns: AtomicU64,
    library_compile_ns: AtomicU64,
}

impl AtomicStats {
    fn snapshot(&self) -> MetalPipelineCacheStats {
        MetalPipelineCacheStats {
            binary_archive_enabled: self.binary_archive_enabled.load(Ordering::Relaxed),
            binary_archive_loaded_shards: self.binary_archive_loaded_shards.load(Ordering::Relaxed),
            render_pso_hits: self.render_pso_hits.load(Ordering::Relaxed),
            render_pso_misses: self.render_pso_misses.load(Ordering::Relaxed),
            compute_pso_hits: self.compute_pso_hits.load(Ordering::Relaxed),
            compute_pso_misses: self.compute_pso_misses.load(Ordering::Relaxed),
            archive_additions: self.archive_additions.load(Ordering::Relaxed),
            archive_add_errors: self.archive_add_errors.load(Ordering::Relaxed),
            archive_flushes: self.archive_flushes.load(Ordering::Relaxed),
            library_hits: self.library_hits.load(Ordering::Relaxed),
            library_disk_hits: self.library_disk_hits.load(Ordering::Relaxed),
            library_misses: self.library_misses.load(Ordering::Relaxed),
            render_pso_compile_ns: self.render_pso_compile_ns.load(Ordering::Relaxed),
            compute_pso_compile_ns: self.compute_pso_compile_ns.load(Ordering::Relaxed),
            library_compile_ns: self.library_compile_ns.load(Ordering::Relaxed),
        }
    }
}

#[derive(PartialEq, Eq)]
struct LibraryKey {
    msl_version: u64,
    preserve_invariance: bool,
    source: String,
}

impl Hash for LibraryKey {
    fn hash<H: Hasher>(&self, state: &mut H) {
        self.msl_version.hash(state);
        self.preserve_invariance.hash(state);
        self.source.as_str().hash(state);
    }
}

struct LibraryKeyRef<'a> {
    msl_version: u64,
    preserve_invariance: bool,
    source: &'a str,
}

impl Hash for LibraryKeyRef<'_> {
    fn hash<H: Hasher>(&self, state: &mut H) {
        self.msl_version.hash(state);
        self.preserve_invariance.hash(state);
        self.source.hash(state);
    }
}

impl Equivalent<LibraryKey> for LibraryKeyRef<'_> {
    fn equivalent(&self, key: &LibraryKey) -> bool {
        self.msl_version == key.msl_version
            && self.preserve_invariance == key.preserve_invariance
            && self.source == key.source.as_str()
    }
}

struct SendSyncLibrary(Retained<ProtocolObject<dyn MTLLibrary>>);

// SAFETY: `MTLLibrary` is immutable after creation and `newFunctionWithName:` is thread-safe.
unsafe impl Send for SendSyncLibrary {}
unsafe impl Sync for SendSyncLibrary {}

struct LibraryCacheEntry {
    library: SendSyncLibrary,
    last_used: u64,
}

#[derive(Default)]
struct LibraryCache {
    entries: HashMap<LibraryKey, LibraryCacheEntry>,
    tick: u64,
}

impl LibraryCache {
    fn get(
        &mut self,
        msl_version: u64,
        preserve_invariance: bool,
        source: &str,
    ) -> Option<Retained<ProtocolObject<dyn MTLLibrary>>> {
        let lookup = LibraryKeyRef {
            msl_version,
            preserve_invariance,
            source,
        };
        let entry = self.entries.get_mut(&lookup)?;
        self.tick = self.tick.wrapping_add(1);
        entry.last_used = self.tick;
        Some(entry.library.0.clone())
    }

    fn insert(
        &mut self,
        msl_version: u64,
        preserve_invariance: bool,
        source: String,
        library: Retained<ProtocolObject<dyn MTLLibrary>>,
    ) {
        if self.entries.len() >= MAX_CACHED_LIBRARIES {
            let mut ticks: Vec<u64> = self.entries.values().map(|e| e.last_used).collect();
            let target = LIBRARY_EVICT_BATCH.min(ticks.len().saturating_sub(1));
            let (_, threshold, _) = ticks.select_nth_unstable(target);
            let cutoff = *threshold;
            self.entries.retain(|_, v| v.last_used > cutoff);
        }
        self.tick = self.tick.wrapping_add(1);
        let key = LibraryKey {
            msl_version,
            preserve_invariance,
            source,
        };
        self.entries.insert(
            key,
            LibraryCacheEntry {
                library: SendSyncLibrary(library),
                last_used: self.tick,
            },
        );
    }
}

#[derive(Clone)]
struct SendSyncDevice(Retained<ProtocolObject<dyn MTLDevice>>);

// SAFETY: `MTLDevice` is thread-safe per Apple's Metal specification.
unsafe impl Send for SendSyncDevice {}
unsafe impl Sync for SendSyncDevice {}

#[derive(Clone)]
struct SendSyncBinaryArchive(Retained<ProtocolObject<dyn MTLBinaryArchive>>);

// SAFETY: Read-only shards are immutable after creation; the active write archive is synchronized
// by `RwLock<Option<WriteArchive>>` and swapped out exclusively before `serializeToURL:`.
unsafe impl Send for SendSyncBinaryArchive {}
unsafe impl Sync for SendSyncBinaryArchive {}

struct WriteArchive {
    device: SendSyncDevice,
    dir: PathBuf,
    archive: SendSyncBinaryArchive,
    entries_added: u64,
}

struct FlushSignal {
    dirty: bool,
    first_dirty: Option<Instant>,
    last_dirty: Instant,
    shutdown: bool,
}

fn next_flush_wait(
    first_dirty: Option<Instant>,
    last_dirty: Instant,
    now: Instant,
    debounce: Duration,
    max_age: Duration,
) -> Option<Duration> {
    let since_last = now.saturating_duration_since(last_dirty);
    let until_debounce = debounce.saturating_sub(since_last);
    if until_debounce.is_zero() {
        return None;
    }
    if let Some(first) = first_dirty {
        let since_first = now.saturating_duration_since(first);
        let until_max_age = max_age.saturating_sub(since_first);
        if until_max_age.is_zero() {
            return None;
        }
        return Some(until_debounce.min(until_max_age));
    }
    Some(until_debounce)
}

struct ProfileSamples {
    enabled: bool,
    render_pso_ns: Vec<u64>,
    compute_pso_ns: Vec<u64>,
    library_ns: Vec<u64>,
}

impl ProfileSamples {
    fn from_env() -> Self {
        let enabled = std::env::var("UNBOUND_METAL_PSO_PROFILE")
            .map(|v| matches!(v.trim(), "1" | "true" | "TRUE"))
            .unwrap_or(false);
        Self {
            enabled,
            render_pso_ns: Vec::new(),
            compute_pso_ns: Vec::new(),
            library_ns: Vec::new(),
        }
    }
}

fn percentile_ms(samples: &mut [u64], pct: f64) -> f64 {
    if samples.is_empty() {
        return 0.0;
    }
    samples.sort_unstable();
    let idx =
        (((pct / 100.0) * (samples.len() - 1) as f64).round() as usize).min(samples.len() - 1);
    samples[idx] as f64 / 1_000_000.0
}

fn new_empty_archive(
    device: &ProtocolObject<dyn MTLDevice>,
) -> Result<SendSyncBinaryArchive, String> {
    autoreleasepool(|_| {
        let desc = MTLBinaryArchiveDescriptor::new();
        desc.setUrl(None);
        device
            .newBinaryArchiveWithDescriptor_error(&desc)
            .map(SendSyncBinaryArchive)
            .map_err(|err| format!("creating empty Metal binary archive: {err}"))
    })
}

fn open_readonly_archive(
    device: &ProtocolObject<dyn MTLDevice>,
    path: &Path,
) -> Result<SendSyncBinaryArchive, String> {
    autoreleasepool(|_| {
        let desc = MTLBinaryArchiveDescriptor::new();
        let path_str = path.to_string_lossy();
        let url = NSURL::fileURLWithPath_isDirectory(&NSString::from_str(&path_str), false);
        desc.setUrl(Some(&url));
        device
            .newBinaryArchiveWithDescriptor_error(&desc)
            .map(SendSyncBinaryArchive)
            .map_err(|err| format!("{err}"))
    })
}

fn next_shard_paths(dir: &Path) -> (PathBuf, PathBuf) {
    let seq = SHARD_SEQ.fetch_add(1, Ordering::Relaxed);
    let pid = std::process::id();
    let millis = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_millis())
        .unwrap_or(0);
    let final_name = format!("shard-{millis:016x}-{pid}-{seq}.{SHARD_EXTENSION}");
    let tmp_name = format!(".{final_name}.tmp");
    (dir.join(tmp_name), dir.join(final_name))
}

fn prune_excess_files_by_ext(dir: &Path, ext: &str, max_files: usize, max_bytes: u64) {
    let Ok(read_dir) = std::fs::read_dir(dir) else {
        return;
    };
    let mut files: Vec<(SystemTime, u64, PathBuf)> = Vec::new();
    for entry in read_dir.flatten() {
        let path = entry.path();
        if path.extension().and_then(|e| e.to_str()) != Some(ext) {
            continue;
        }
        if let Ok(meta) = entry.metadata() {
            if !meta.is_file() {
                continue;
            }
            let modified = meta.modified().unwrap_or(UNIX_EPOCH);
            files.push((modified, meta.len(), path));
        }
    }
    // Keep newest files first (tie-broken by path descending); remove oldest once cap is exceeded.
    files.sort_by(|a, b| b.0.cmp(&a.0).then_with(|| b.2.cmp(&a.2)));
    let mut kept_bytes: u64 = 0;
    for (idx, (_, size, path)) in files.into_iter().enumerate() {
        if idx >= max_files || kept_bytes.saturating_add(size) > max_bytes {
            let _ = std::fs::remove_file(&path);
        } else {
            kept_bytes = kept_bytes.saturating_add(size);
        }
    }
}

fn prune_excess_shards(dir: &Path) {
    prune_excess_files_by_ext(dir, SHARD_EXTENSION, MAX_SHARD_FILES, MAX_SHARD_BYTES);
}

fn parse_disk_library_cache_env(value: Option<&str>) -> bool {
    match value {
        Some(val) => {
            let trimmed = val.trim();
            trimmed == "1" || trimmed.eq_ignore_ascii_case("true")
        }
        None => false,
    }
}

/// Whether the offline `metal` CLI `.mlib` disk cache is enabled.
///
/// Defaults to disabled: macOS's in-process `newLibraryWithSource` compiles ~100x faster than
/// spawning offline `metal` + `air-lld` subprocesses per cold stage, while `MTLBinaryArchive`
/// already persists compiled PSOs across launches. Set `UNBOUND_METAL_LIB_CACHE=1` to opt in.
pub(crate) fn disk_library_cache_enabled_env() -> bool {
    parse_disk_library_cache_env(std::env::var("UNBOUND_METAL_LIB_CACHE").ok().as_deref())
}

/// Deterministic 128-bit dual-lane FNV-1a / FNV-1 digest with length-prefixed framing.
fn compute_library_key_digest(
    format_version: u32,
    compiler_version: &str,
    msl_version: u64,
    preserve_invariance: bool,
    source: &str,
) -> [u8; 16] {
    const OFFSET_A: u64 = 0xcbf2_9ce4_8422_2325;
    const PRIME_A: u64 = 0x0000_0100_0000_01b3;
    const OFFSET_B: u64 = 0x8422_2325_cbf2_9ce4;
    const PRIME_B: u64 = 0x0000_0100_0000_0163;

    let mut a = OFFSET_A;
    let mut b = OFFSET_B;
    let mut feed = |bytes: &[u8]| {
        let len = (bytes.len() as u64).to_le_bytes();
        for &byte in len.iter().chain(bytes.iter()) {
            a ^= u64::from(byte);
            a = a.wrapping_mul(PRIME_A);
            b = b.wrapping_mul(PRIME_B);
            b ^= u64::from(byte);
        }
    };

    feed(&format_version.to_le_bytes());
    feed(compiler_version.as_bytes());
    feed(&msl_version.to_le_bytes());
    feed(&[u8::from(preserve_invariance)]);
    feed(source.as_bytes());

    let mut out = [0u8; 16];
    out[..8].copy_from_slice(&a.to_le_bytes());
    out[8..].copy_from_slice(&b.to_le_bytes());
    out
}

fn digest_hex(digest: &[u8; 16]) -> String {
    let mut out = String::with_capacity(32);
    for byte in digest {
        use core::fmt::Write as _;
        let _ = write!(out, "{byte:02x}");
    }
    out
}

fn payload_checksum32(payload: &[u8]) -> u32 {
    const OFFSET: u32 = 0x811c_9dc5;
    const PRIME: u32 = 0x0100_0193;
    let mut hash = OFFSET;
    for &byte in payload {
        hash ^= u32::from(byte);
        hash = hash.wrapping_mul(PRIME);
    }
    hash
}

fn encode_cached_library(
    msl_version: u64,
    preserve_invariance: bool,
    key_digest: &[u8; 16],
    metallib_payload: &[u8],
) -> Result<Vec<u8>, &'static str> {
    let payload_len =
        u32::try_from(metallib_payload.len()).map_err(|_| "metallib payload exceeds u32 length")?;
    let checksum = payload_checksum32(metallib_payload);
    let mut out = Vec::with_capacity(LIB_CACHE_HEADER_LEN + metallib_payload.len());
    out.extend_from_slice(&LIB_CACHE_MAGIC);
    out.extend_from_slice(&LIB_CACHE_FORMAT_VERSION.to_le_bytes());
    out.extend_from_slice(&msl_version.to_le_bytes());
    out.push(u8::from(preserve_invariance));
    out.extend_from_slice(&[0u8; 3]);
    out.extend_from_slice(key_digest);
    out.extend_from_slice(&payload_len.to_le_bytes());
    out.extend_from_slice(&checksum.to_le_bytes());
    debug_assert_eq!(out.len(), LIB_CACHE_HEADER_LEN);
    out.extend_from_slice(metallib_payload);
    Ok(out)
}

fn decode_cached_library<'a>(
    bytes: &'a [u8],
    expected_msl_version: u64,
    expected_preserve_invariance: bool,
    expected_key_digest: &[u8; 16],
) -> Result<&'a [u8], &'static str> {
    if bytes.len() < LIB_CACHE_HEADER_LEN {
        return Err("cached library file is truncated");
    }
    if bytes[0..8] != LIB_CACHE_MAGIC {
        return Err("cached library magic mismatch");
    }
    let format_version = u32::from_le_bytes(bytes[8..12].try_into().unwrap());
    if format_version != LIB_CACHE_FORMAT_VERSION {
        return Err("cached library format version mismatch");
    }
    let msl_version = u64::from_le_bytes(bytes[12..20].try_into().unwrap());
    if msl_version != expected_msl_version {
        return Err("cached library MSL version mismatch");
    }
    let preserve_invariance = match bytes[20] {
        0 => false,
        1 => true,
        _ => return Err("cached library preserve_invariance flag is invalid"),
    };
    if preserve_invariance != expected_preserve_invariance {
        return Err("cached library preserve_invariance mismatch");
    }
    if &bytes[24..40] != expected_key_digest {
        return Err("cached library key digest mismatch");
    }
    let payload_len = u32::from_le_bytes(bytes[40..44].try_into().unwrap()) as usize;
    let expected_checksum = u32::from_le_bytes(bytes[44..48].try_into().unwrap());
    let payload = &bytes[LIB_CACHE_HEADER_LEN..];
    if payload.len() != payload_len || payload.is_empty() {
        return Err("cached library payload length mismatch");
    }
    if payload_checksum32(payload) != expected_checksum {
        return Err("cached library payload checksum mismatch");
    }
    Ok(payload)
}

/// Converts a raw `MTLLanguageVersion` (`(major << 16) | minor`) to the `metal` CLI `-std=` flag.
fn msl_std_flag(msl_version_raw: u64) -> String {
    let major = (msl_version_raw >> 16) & 0xffff;
    let minor = msl_version_raw & 0xffff;
    if major >= 3 {
        format!("-std=metal{major}.{minor}")
    } else {
        format!("-std=macos-metal{major}.{minor}")
    }
}

#[derive(Clone)]
struct MetalCompilerToolchain {
    metal_bin: PathBuf,
    version: String,
}

impl MetalCompilerToolchain {
    #[cfg(target_os = "macos")]
    fn detect() -> Option<&'static Self> {
        static TOOLCHAIN: OnceLock<Option<MetalCompilerToolchain>> = OnceLock::new();
        TOOLCHAIN
            .get_or_init(|| {
                let find_out = Command::new("xcrun")
                    .args(["-sdk", "macosx", "-find", "metal"])
                    .stdin(Stdio::null())
                    .stdout(Stdio::piped())
                    .stderr(Stdio::null())
                    .output()
                    .ok()?;
                if !find_out.status.success() {
                    return None;
                }
                let bin_str = String::from_utf8(find_out.stdout).ok()?;
                let metal_bin = PathBuf::from(bin_str.trim());
                if !metal_bin.is_file() {
                    return None;
                }
                let ver_out = Command::new(&metal_bin)
                    .arg("--version")
                    .stdin(Stdio::null())
                    .stdout(Stdio::piped())
                    .stderr(Stdio::piped())
                    .output()
                    .ok()?;
                if !ver_out.status.success() {
                    return None;
                }
                let version = String::from_utf8_lossy(&ver_out.stdout)
                    .lines()
                    .next()
                    .unwrap_or("")
                    .trim()
                    .to_string();
                if version.is_empty() {
                    return None;
                }
                Some(MetalCompilerToolchain { metal_bin, version })
            })
            .as_ref()
    }

    #[cfg(not(target_os = "macos"))]
    fn detect() -> Option<&'static Self> {
        None
    }

    fn compile_to_metallib(
        &self,
        msl_version_raw: u64,
        preserve_invariance: bool,
        source: &str,
        tmp_metallib_path: &Path,
    ) -> Result<Vec<u8>, String> {
        let mut cmd = Command::new(&self.metal_bin);
        cmd.arg("-x")
            .arg("metal")
            .arg(msl_std_flag(msl_version_raw));
        if preserve_invariance {
            cmd.arg("-fpreserve-invariance");
        }
        cmd.arg("-o")
            .arg(tmp_metallib_path)
            .arg("-")
            .stdin(Stdio::piped())
            .stdout(Stdio::null())
            .stderr(Stdio::piped());

        let mut child = cmd
            .spawn()
            .map_err(|err| format!("spawning metal compiler: {err}"))?;
        if let Some(mut stdin) = child.stdin.take() {
            if let Err(err) = stdin.write_all(source.as_bytes()) {
                let _ = child.wait();
                let _ = std::fs::remove_file(tmp_metallib_path);
                return Err(format!("writing MSL to metal compiler stdin: {err}"));
            }
        }
        let output = child
            .wait_with_output()
            .map_err(|err| format!("waiting on metal compiler: {err}"))?;
        if !output.status.success() {
            let _ = std::fs::remove_file(tmp_metallib_path);
            let stderr = String::from_utf8_lossy(&output.stderr);
            return Err(format!(
                "metal compiler failed ({}): {}",
                output.status,
                stderr.trim()
            ));
        }
        let payload = std::fs::read(tmp_metallib_path).map_err(|err| {
            format!(
                "reading compiled metallib at {}: {err}",
                tmp_metallib_path.display()
            )
        });
        let _ = std::fs::remove_file(tmp_metallib_path);
        payload
    }
}

struct DiskLibraryStore {
    dir: PathBuf,
    toolchain: MetalCompilerToolchain,
    written_since_prune: AtomicU64,
}

impl DiskLibraryStore {
    fn open(dir: PathBuf, enabled: bool) -> Option<Arc<Self>> {
        if !enabled {
            return None;
        }
        let toolchain = MetalCompilerToolchain::detect()?.clone();
        if let Err(err) = std::fs::create_dir_all(&dir) {
            log::warn!(
                "failed to create Metal library cache directory {}: {err}",
                dir.display()
            );
            return None;
        }
        prune_excess_files_by_ext(
            &dir,
            LIB_CACHE_EXTENSION,
            MAX_LIB_CACHE_FILES,
            MAX_LIB_CACHE_BYTES,
        );

        Some(Arc::new(Self {
            dir,
            toolchain,
            written_since_prune: AtomicU64::new(0),
        }))
    }

    fn key_digest(
        &self,
        msl_version_raw: u64,
        preserve_invariance: bool,
        source: &str,
    ) -> [u8; 16] {
        compute_library_key_digest(
            LIB_CACHE_FORMAT_VERSION,
            &self.toolchain.version,
            msl_version_raw,
            preserve_invariance,
            source,
        )
    }

    fn entry_path(&self, digest: &[u8; 16]) -> PathBuf {
        self.dir
            .join(format!("{}.{LIB_CACHE_EXTENSION}", digest_hex(digest)))
    }

    fn try_load(
        &self,
        device: &ProtocolObject<dyn MTLDevice>,
        msl_version_raw: u64,
        preserve_invariance: bool,
        digest: &[u8; 16],
    ) -> Option<Retained<ProtocolObject<dyn MTLLibrary>>> {
        let path = self.entry_path(digest);
        let bytes = match std::fs::read(&path) {
            Ok(bytes) => bytes,
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => return None,
            Err(err) => {
                log::warn!(
                    "failed to read cached Metal library at {}: {err}; removing entry",
                    path.display()
                );
                let _ = std::fs::remove_file(&path);
                return None;
            }
        };
        let payload =
            match decode_cached_library(&bytes, msl_version_raw, preserve_invariance, digest) {
                Ok(payload) => payload,
                Err(reason) => {
                    log::warn!(
                        "invalid cached Metal library at {} ({reason}); removing entry",
                        path.display()
                    );
                    let _ = std::fs::remove_file(&path);
                    return None;
                }
            };
        match super::library_from_metallib::new_library_from_metallib_bytes(device, payload) {
            Ok(library) => Some(library),
            Err(err) => {
                log::warn!(
                    "Metal rejected cached library at {}: {err}; removing entry",
                    path.display()
                );
                let _ = std::fs::remove_file(&path);
                return None;
            }
        }
    }

    /// Compiles `source` via the Metal offline compiler, persists the validated `.mlib` container
    /// atomically to disk, and loads the resulting `MTLLibrary` so its AIR identity matches
    /// subsequent warm disk loads for `MTLBinaryArchive` PSO hits.
    fn compile_persist_and_load(
        &self,
        device: &ProtocolObject<dyn MTLDevice>,
        digest: &[u8; 16],
        msl_version_raw: u64,
        preserve_invariance: bool,
        source: &str,
    ) -> Option<Retained<ProtocolObject<dyn MTLLibrary>>> {
        let seq = LIB_TMP_SEQ.fetch_add(1, Ordering::Relaxed);
        let pid = std::process::id();
        let hex = digest_hex(digest);
        let tmp_metallib = self.dir.join(format!(".{hex}.{pid}.{seq}.metallib.tmp"));
        let tmp_mlib = self.dir.join(format!(".{hex}.{pid}.{seq}.mlib.tmp"));
        let final_path = self.entry_path(digest);

        let payload = match self.toolchain.compile_to_metallib(
            msl_version_raw,
            preserve_invariance,
            source,
            &tmp_metallib,
        ) {
            Ok(payload) => payload,
            Err(err) => {
                log::debug!(
                    "Metal offline library compile failed; falling back to runtime compiler: {err}"
                );
                return None;
            }
        };

        let library = match super::library_from_metallib::new_library_from_metallib_bytes(
            device, &payload,
        ) {
            Ok(library) => library,
            Err(err) => {
                log::debug!(
                        "Metal rejected freshly compiled metallib; falling back to runtime compiler: {err}"
                    );
                return None;
            }
        };

        if let Ok(encoded) =
            encode_cached_library(msl_version_raw, preserve_invariance, digest, &payload)
        {
            if let Err(err) = std::fs::write(&tmp_mlib, &encoded) {
                let _ = std::fs::remove_file(&tmp_mlib);
                log::debug!(
                    "writing temp cached Metal library {}: {err}",
                    tmp_mlib.display()
                );
            } else if let Err(err) = std::fs::rename(&tmp_mlib, &final_path) {
                let _ = std::fs::remove_file(&tmp_mlib);
                log::debug!(
                    "renaming cached Metal library to {}: {err}",
                    final_path.display()
                );
            } else {
                self.written_since_prune.fetch_add(1, Ordering::Relaxed);
            }
        }

        Some(library)
    }

    fn prune_if_dirty(&self) {
        if self.written_since_prune.swap(0, Ordering::Relaxed) > 0 {
            prune_excess_files_by_ext(
                &self.dir,
                LIB_CACHE_EXTENSION,
                MAX_LIB_CACHE_FILES,
                MAX_LIB_CACHE_BYTES,
            );
        }
    }
}

struct MetalPipelineCacheInner {
    libraries: Mutex<LibraryCache>,
    library_cache_enabled: AtomicBool,
    /// Persistent content-hashed `.mlib` disk cache for compiled `MTLLibrary` payloads.
    disk_libs: RwLock<Option<Arc<DiskLibraryStore>>>,
    /// Immutable read-only `MTLBinaryArchive` shards loaded from disk (or freshly flushed).
    /// Swapped as a whole `Arc<Vec<_>>` so PSO lookups never block on disk serialization.
    read_archives: RwLock<Arc<Vec<SendSyncBinaryArchive>>>,
    /// Current session's fresh write archive (created with `url = None`). Swapped out under a
    /// brief lock before `serializeToURL:` so disk serialization never blocks frame compilation.
    write_archive: RwLock<Option<WriteArchive>>,
    /// Serializes concurrent callers of `flush_if_dirty` without blocking PSO lookups/compiles.
    flush_mutex: Mutex<()>,
    flush_signal: (Mutex<FlushSignal>, Condvar),
    stats: AtomicStats,
    profile: Mutex<ProfileSamples>,
}

impl MetalPipelineCacheInner {
    fn new() -> Self {
        Self {
            libraries: Mutex::new(LibraryCache::default()),
            library_cache_enabled: AtomicBool::new(true),
            disk_libs: RwLock::new(None),
            read_archives: RwLock::new(Arc::new(Vec::new())),
            write_archive: RwLock::new(None),
            flush_mutex: Mutex::new(()),
            flush_signal: (
                Mutex::new(FlushSignal {
                    dirty: false,
                    first_dirty: None,
                    last_dirty: Instant::now(),
                    shutdown: false,
                }),
                Condvar::new(),
            ),
            stats: AtomicStats::default(),
            profile: Mutex::new(ProfileSamples::from_env()),
        }
    }

    fn record_render_pso_ns(&self, ns: u64) {
        self.stats
            .render_pso_compile_ns
            .fetch_add(ns, Ordering::Relaxed);
        let mut p = self.profile.lock();
        if p.enabled {
            p.render_pso_ns.push(ns);
        }
    }

    fn record_compute_pso_ns(&self, ns: u64) {
        self.stats
            .compute_pso_compile_ns
            .fetch_add(ns, Ordering::Relaxed);
        let mut p = self.profile.lock();
        if p.enabled {
            p.compute_pso_ns.push(ns);
        }
    }

    fn record_library_ns(&self, ns: u64) {
        self.stats
            .library_compile_ns
            .fetch_add(ns, Ordering::Relaxed);
        let mut p = self.profile.lock();
        if p.enabled {
            p.library_ns.push(ns);
        }
    }

    fn signal_dirty(&self) {
        let (lock, cvar) = &self.flush_signal;
        let mut sig = lock.lock();
        let now = Instant::now();
        sig.first_dirty.get_or_insert(now);
        sig.last_dirty = now;
        sig.dirty = true;
        cvar.notify_one();
    }

    fn read_archives_snapshot(&self) -> Arc<Vec<SendSyncBinaryArchive>> {
        Arc::clone(&self.read_archives.read())
    }

    fn prepend_read_archive(&self, archive: SendSyncBinaryArchive) {
        let mut guard = self.read_archives.write();
        let mut next = (**guard).clone();
        next.insert(0, archive);
        next.truncate(MAX_SHARD_FILES);
        *guard = Arc::new(next);
    }

    /// Atomically swaps out the current dirty write archive (holding the write lock for only
    /// microseconds) and serializes it to a brand-new shard file completely outside any PSO lock.
    fn flush_if_dirty(&self) -> Result<bool, String> {
        let flush_guard = self.flush_mutex.lock();
        self.flush_if_dirty_locked(&flush_guard)
    }

    fn flush_if_dirty_locked(
        &self,
        _flush_guard: &parking_lot::MutexGuard<'_, ()>,
    ) -> Result<bool, String> {
        autoreleasepool(|_| {
            // Check quickly if there is anything to flush before creating a replacement archive.
            let (device_clone, dir_clone) = {
                let guard = self.write_archive.read();
                let Some(ref active) = *guard else {
                    return Ok(false);
                };
                if active.entries_added == 0 {
                    return Ok(false);
                }
                (active.device.clone(), active.dir.clone())
            };

            // Pre-allocate the fresh replacement archive outside any lock.
            let replacement = new_empty_archive(&device_clone.0)?;

            // Swap out the dirty write archive under a brief write lock.
            let old_archive = {
                let mut guard = self.write_archive.write();
                let Some(ref mut active) = *guard else {
                    return Ok(false);
                };
                if active.entries_added == 0 {
                    return Ok(false);
                }
                active.entries_added = 0;
                core::mem::replace(&mut active.archive, replacement)
            };

            // Serialize the exclusively-owned archive completely outside `write_archive` / `read_archives`!
            std::fs::create_dir_all(&dir_clone).map_err(|e| {
                format!(
                    "creating Metal binary archive directory {}: {e}",
                    dir_clone.display()
                )
            })?;
            let (tmp_path, final_path) = next_shard_paths(&dir_clone);
            let tmp_str = tmp_path.to_string_lossy();
            let url = NSURL::fileURLWithPath_isDirectory(&NSString::from_str(&tmp_str), false);
            let serialize_res: Result<(), String> = old_archive
                .0
                .serializeToURL_error(&url)
                .map_err(|err| format!("{err}"));
            if let Err(err) = serialize_res {
                let _ = std::fs::remove_file(&tmp_path);
                log::warn!(
                    "failed to serialize Metal binary archive shard to {}: {err}",
                    tmp_path.display()
                );
                return Err(err);
            }
            if let Err(err) = std::fs::rename(&tmp_path, &final_path) {
                let _ = std::fs::remove_file(&tmp_path);
                log::warn!(
                    "failed to atomically replace Metal binary archive shard at {}: {err}",
                    final_path.display()
                );
                return Err(format!("{err}"));
            }

            // Reopen the newly persisted shard as a read-only archive for subsequent lookups in this run.
            if let Ok(reopened) = open_readonly_archive(&device_clone.0, &final_path) {
                self.prepend_read_archive(reopened);
            }
            prune_excess_shards(&dir_clone);
            self.stats.archive_flushes.fetch_add(1, Ordering::Relaxed);
            Ok(true)
        })
    }

    fn run_flusher_loop(self: Arc<Self>) {
        let (lock, cvar) = &self.flush_signal;
        loop {
            let should_flush = {
                let mut sig = lock.lock();
                while !sig.dirty && !sig.shutdown {
                    cvar.wait(&mut sig);
                }
                if sig.shutdown {
                    let dirty = sig.dirty;
                    sig.dirty = false;
                    sig.first_dirty = None;
                    if dirty {
                        drop(sig);
                        let _ = self.flush_if_dirty();
                    }
                    return;
                }
                match next_flush_wait(
                    sig.first_dirty,
                    sig.last_dirty,
                    Instant::now(),
                    FLUSH_DEBOUNCE,
                    MAX_FLUSH_AGE,
                ) {
                    Some(wait) => {
                        cvar.wait_for(&mut sig, wait);
                        false
                    }
                    None => {
                        sig.dirty = false;
                        sig.first_dirty = None;
                        true
                    }
                }
            };
            if should_flush {
                let _ = self.flush_if_dirty();
            }
        }
    }
}

/// Per-device Metal shader library deduplication cache and persistent sharded `MTLBinaryArchive`.
pub(crate) struct MetalPipelineCache {
    inner: Arc<MetalPipelineCacheInner>,
    flusher: Mutex<Option<JoinHandle<()>>>,
}

impl fmt::Debug for MetalPipelineCache {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("MetalPipelineCache")
            .field("stats", &self.inner.stats.snapshot())
            .finish()
    }
}

impl Default for MetalPipelineCache {
    fn default() -> Self {
        Self::new()
    }
}

impl Drop for MetalPipelineCache {
    fn drop(&mut self) {
        {
            let (lock, cvar) = &self.inner.flush_signal;
            let mut sig = lock.lock();
            sig.shutdown = true;
            cvar.notify_all();
        }
        if let Some(handle) = self.flusher.lock().take() {
            let _ = handle.join();
        }
        let _ = self.inner.flush_if_dirty();
        if let Some(store) = self.inner.disk_libs.write().take() {
            store.prune_if_dirty();
        }
    }
}

impl MetalPipelineCache {
    pub(crate) fn new() -> Self {
        Self {
            inner: Arc::new(MetalPipelineCacheInner::new()),
            flusher: Mutex::new(None),
        }
    }

    pub(crate) fn stats(&self) -> MetalPipelineCacheStats {
        self.inner.stats.snapshot()
    }

    pub(crate) fn set_library_cache_enabled(&self, enabled: bool) {
        self.inner
            .library_cache_enabled
            .store(enabled, Ordering::Relaxed);
    }

    pub(crate) fn profile_summary(&self) -> Option<String> {
        let mut p = self.inner.profile.lock();
        if !p.enabled {
            return None;
        }
        let s = self.inner.stats.snapshot();
        let r_n = p.render_pso_ns.len();
        let r_p50 = percentile_ms(&mut p.render_pso_ns, 50.0);
        let r_p95 = percentile_ms(&mut p.render_pso_ns, 95.0);
        let r_max = percentile_ms(&mut p.render_pso_ns, 100.0);
        let c_n = p.compute_pso_ns.len();
        let c_p50 = percentile_ms(&mut p.compute_pso_ns, 50.0);
        let c_p95 = percentile_ms(&mut p.compute_pso_ns, 95.0);
        let c_max = percentile_ms(&mut p.compute_pso_ns, 100.0);
        let l_n = p.library_ns.len();
        let l_p50 = percentile_ms(&mut p.library_ns, 50.0);
        let l_p95 = percentile_ms(&mut p.library_ns, 95.0);
        let l_max = percentile_ms(&mut p.library_ns, 100.0);
        Some(format!(
            "Metal PSO profile: render(n={r_n} p50={r_p50:.2}ms p95={r_p95:.2}ms max={r_max:.2}ms total={:.1}ms) compute(n={c_n} p50={c_p50:.2}ms p95={c_p95:.2}ms max={c_max:.2}ms total={:.1}ms) msl_lib(n={l_n} disk_hits={} p50={l_p50:.2}ms p95={l_p95:.2}ms max={l_max:.2}ms total={:.1}ms)",
            s.render_pso_compile_ns as f64 / 1_000_000.0,
            s.compute_pso_compile_ns as f64 / 1_000_000.0,
            s.library_disk_hits,
            s.library_compile_ns as f64 / 1_000_000.0,
        ))
    }

    /// Returns the host macOS/Apple OS version string (including build number) for cache keying.
    pub(crate) fn os_version_string() -> String {
        autoreleasepool(|_| {
            NSProcessInfo::processInfo()
                .operatingSystemVersionString()
                .to_string()
        })
    }

    /// Attaches a persistent disk-backed sharded `MTLBinaryArchive` store rooted at `dir`.
    /// Loads any valid existing `.binarchive` shard files as immutable read-only archives,
    /// removes corrupt/incompatible shards gracefully, and opens a fresh write archive for new
    /// PSOs compiled in this session. Returns the number of persisted shards loaded from disk.
    pub(crate) fn configure_binary_archive(
        &self,
        device: &Retained<ProtocolObject<dyn MTLDevice>>,
        dir: PathBuf,
    ) -> Result<usize, String> {
        self.configure_binary_archive_with_disk_libs(device, dir, disk_library_cache_enabled_env())
    }

    pub(crate) fn configure_binary_archive_with_disk_libs(
        &self,
        device: &Retained<ProtocolObject<dyn MTLDevice>>,
        dir: PathBuf,
        enable_disk_libs: bool,
    ) -> Result<usize, String> {
        if !available!(macos = 11.0, ios = 14.0, tvos = 14.0, visionos = 1.0) {
            return Ok(0);
        }

        // Hold `flush_mutex` across the pre-switch flush and directory swap so the background
        // flusher cannot race and prepend an old directory's shard into the new `read_archives`.
        let flush_guard = self.inner.flush_mutex.lock();
        let _ = self.inner.flush_if_dirty_locked(&flush_guard);

        std::fs::create_dir_all(&dir).map_err(|err| {
            format!(
                "creating Metal binary archive directory {}: {err}",
                dir.display()
            )
        })?;
        prune_excess_shards(&dir);

        // Collect existing shard files newest-first so most recently written archives match first.
        let mut shard_paths: Vec<(SystemTime, PathBuf)> = Vec::new();
        if let Ok(entries) = std::fs::read_dir(&dir) {
            for entry in entries.flatten() {
                let path = entry.path();
                if path.extension().and_then(|e| e.to_str()) != Some(SHARD_EXTENSION) {
                    continue;
                }
                if let Ok(meta) = entry.metadata() {
                    if meta.is_file() {
                        shard_paths.push((meta.modified().unwrap_or(UNIX_EPOCH), path));
                    }
                }
            }
        }
        shard_paths.sort_by(|a, b| b.0.cmp(&a.0).then_with(|| b.1.cmp(&a.1)));

        let mut loaded: Vec<SendSyncBinaryArchive> = Vec::new();
        for (_, path) in shard_paths.into_iter().take(MAX_SHARD_FILES) {
            match open_readonly_archive(device, &path) {
                Ok(archive) => loaded.push(archive),
                Err(err) => {
                    log::warn!(
                        "failed to load Metal binary archive shard at {}: {err}; removing corrupt shard",
                        path.display()
                    );
                    let _ = std::fs::remove_file(&path);
                }
            }
        }
        let loaded_count = loaded.len();

        let write = new_empty_archive(device)?;
        let lib_dir = dir.join(LIB_CACHE_SUBDIR);
        let new_disk_libs = DiskLibraryStore::open(lib_dir, enable_disk_libs);
        let prev_disk_libs = autoreleasepool(|_| {
            *self.inner.read_archives.write() = Arc::new(loaded);
            *self.inner.write_archive.write() = Some(WriteArchive {
                device: SendSyncDevice(device.clone()),
                dir,
                archive: write,
                entries_added: 0,
            });
            core::mem::replace(&mut *self.inner.disk_libs.write(), new_disk_libs)
        });
        drop(flush_guard);
        if let Some(prev) = prev_disk_libs {
            prev.prune_if_dirty();
        }

        self.inner
            .stats
            .binary_archive_enabled
            .store(true, Ordering::Relaxed);
        self.inner
            .stats
            .binary_archive_loaded_shards
            .store(loaded_count as u64, Ordering::Relaxed);

        let mut flusher = self.flusher.lock();
        if flusher.is_none() {
            let inner = Arc::clone(&self.inner);
            match thread::Builder::new()
                .name("unbound-metal-pso-flush".into())
                .spawn(move || inner.run_flusher_loop())
            {
                Ok(handle) => *flusher = Some(handle),
                Err(err) => {
                    log::warn!("failed to spawn Metal binary archive flush thread: {err}");
                }
            }
        }

        Ok(loaded_count)
    }

    /// Synchronously serializes any newly compiled PSOs in the active write archive to a new
    /// atomic shard file on disk and prunes excess persisted shader libraries if needed.
    pub(crate) fn flush_binary_archive(&self) -> Result<bool, String> {
        let flushed = self.inner.flush_if_dirty();
        if let Some(store) = self.inner.disk_libs.read().clone() {
            store.prune_if_dirty();
        }
        flushed
    }

    /// Returns a cached `MTLLibrary` for `(msl_version, preserve_invariance, source)` from memory
    /// or the persistent disk cache, or compiles and caches it.
    pub(crate) fn get_or_compile_library(
        &self,
        device: &ProtocolObject<dyn MTLDevice>,
        msl_version: MTLLanguageVersion,
        preserve_invariance: bool,
        source: &str,
    ) -> Result<Retained<ProtocolObject<dyn MTLLibrary>>, Retained<NSError>> {
        let version_raw = msl_version.0 as u64;
        let cache_enabled = self.inner.library_cache_enabled.load(Ordering::Relaxed);
        if cache_enabled {
            if let Some(cached) =
                self.inner
                    .libraries
                    .lock()
                    .get(version_raw, preserve_invariance, source)
            {
                self.inner
                    .stats
                    .library_hits
                    .fetch_add(1, Ordering::Relaxed);
                return Ok(cached);
            }
        }

        let disk_store = if cache_enabled {
            self.inner.disk_libs.read().clone()
        } else {
            None
        };
        let disk_digest = disk_store
            .as_ref()
            .map(|store| store.key_digest(version_raw, preserve_invariance, source));

        if let (Some(store), Some(digest)) = (&disk_store, disk_digest) {
            let start = Instant::now();
            if let Some(library) = store.try_load(device, version_raw, preserve_invariance, &digest)
            {
                let elapsed_ns = start.elapsed().as_nanos() as u64;
                self.inner.record_library_ns(elapsed_ns);
                self.inner
                    .stats
                    .library_hits
                    .fetch_add(1, Ordering::Relaxed);
                self.inner
                    .stats
                    .library_disk_hits
                    .fetch_add(1, Ordering::Relaxed);
                self.inner.libraries.lock().insert(
                    version_raw,
                    preserve_invariance,
                    alloc::borrow::ToOwned::to_owned(source),
                    library.clone(),
                );
                return Ok(library);
            }
        }

        let start = Instant::now();
        let offline_library = if let (Some(store), Some(digest)) = (&disk_store, disk_digest) {
            store.compile_persist_and_load(
                device,
                &digest,
                version_raw,
                preserve_invariance,
                source,
            )
        } else {
            None
        };

        let library = match offline_library {
            Some(library) => Ok(library),
            None => {
                let options = MTLCompileOptions::new();
                options.setLanguageVersion(msl_version);
                if preserve_invariance
                    && available!(macos = 11.0, ios = 13.0, tvos = 14.0, visionos = 1.0)
                {
                    options.setPreserveInvariance(true);
                }
                device
                    .newLibraryWithSource_options_error(&NSString::from_str(source), Some(&options))
            }
        };
        let elapsed_ns = start.elapsed().as_nanos() as u64;
        self.inner.record_library_ns(elapsed_ns);

        let library = library?;
        self.inner
            .stats
            .library_misses
            .fetch_add(1, Ordering::Relaxed);
        if cache_enabled {
            self.inner.libraries.lock().insert(
                version_raw,
                preserve_invariance,
                alloc::borrow::ToOwned::to_owned(source),
                library.clone(),
            );
        }
        Ok(library)
    }

    /// Creates a standard `MTLRenderPipelineState`, consulting read-only shards first (lock-free),
    /// then the active write archive, and adding misses to the fresh session write archive.
    pub(crate) fn create_render_pipeline_state(
        &self,
        device: &ProtocolObject<dyn MTLDevice>,
        descriptor: &MTLRenderPipelineDescriptor,
    ) -> Result<Retained<ProtocolObject<dyn MTLRenderPipelineState>>, Retained<NSError>> {
        let start = Instant::now();
        let archive_enabled = self
            .inner
            .stats
            .binary_archive_enabled
            .load(Ordering::Relaxed);

        if archive_enabled {
            // Phase 1: Lock-free lookup across immutable read-only shards.
            let readonly = self.inner.read_archives_snapshot();
            if !readonly.is_empty() {
                let refs: Vec<&ProtocolObject<dyn MTLBinaryArchive>> =
                    readonly.iter().map(|a| a.0.as_ref()).collect();
                let archives = NSArray::from_slice(&refs);
                descriptor.setBinaryArchives(Some(&archives));
                if let Ok(pso) = device
                    .newRenderPipelineStateWithDescriptor_options_reflection_error(
                        descriptor,
                        MTLPipelineOption::FailOnBinaryArchiveMiss,
                        None,
                    )
                {
                    let elapsed_ns = start.elapsed().as_nanos() as u64;
                    self.inner
                        .stats
                        .render_pso_hits
                        .fetch_add(1, Ordering::Relaxed);
                    self.inner.record_render_pso_ns(elapsed_ns);
                    return Ok(pso);
                }
                descriptor.setBinaryArchives(None);
            }

            // Phase 2: Check the current session's write archive (never locked by disk I/O).
            {
                let guard = self.inner.write_archive.read();
                if let Some(ref active) = *guard {
                    if active.entries_added > 0 {
                        let archives = NSArray::from_slice(&[active.archive.0.as_ref()]);
                        descriptor.setBinaryArchives(Some(&archives));
                        if let Ok(pso) = device
                            .newRenderPipelineStateWithDescriptor_options_reflection_error(
                                descriptor,
                                MTLPipelineOption::FailOnBinaryArchiveMiss,
                                None,
                            )
                        {
                            let elapsed_ns = start.elapsed().as_nanos() as u64;
                            self.inner
                                .stats
                                .render_pso_hits
                                .fetch_add(1, Ordering::Relaxed);
                            self.inner.record_render_pso_ns(elapsed_ns);
                            return Ok(pso);
                        }
                        descriptor.setBinaryArchives(None);
                    }
                }
            }
        }

        // Phase 3: Compile normally with NO locks held.
        let pso = device.newRenderPipelineStateWithDescriptor_error(descriptor)?;
        self.inner
            .stats
            .render_pso_misses
            .fetch_add(1, Ordering::Relaxed);

        if archive_enabled {
            let mut guard = self.inner.write_archive.write();
            if let Some(ref mut active) = *guard {
                match active
                    .archive
                    .0
                    .addRenderPipelineFunctionsWithDescriptor_error(descriptor)
                {
                    Ok(()) => {
                        active.entries_added += 1;
                        self.inner
                            .stats
                            .archive_additions
                            .fetch_add(1, Ordering::Relaxed);
                        self.inner.signal_dirty();
                    }
                    Err(err) => {
                        self.inner
                            .stats
                            .archive_add_errors
                            .fetch_add(1, Ordering::Relaxed);
                        log::debug!(
                            "MTLBinaryArchive addRenderPipelineFunctionsWithDescriptor failed: {err}"
                        );
                    }
                }
            }
        }

        let elapsed_ns = start.elapsed().as_nanos() as u64;
        self.inner.record_render_pso_ns(elapsed_ns);
        Ok(pso)
    }

    /// Creates a mesh `MTLRenderPipelineState`, consulting and populating the binary archive.
    pub(crate) fn create_mesh_render_pipeline_state(
        &self,
        device: &ProtocolObject<dyn MTLDevice>,
        descriptor: &MTLMeshRenderPipelineDescriptor,
    ) -> Result<Retained<ProtocolObject<dyn MTLRenderPipelineState>>, Retained<NSError>> {
        let start = Instant::now();
        let archive_enabled = self
            .inner
            .stats
            .binary_archive_enabled
            .load(Ordering::Relaxed);

        if archive_enabled {
            let readonly = self.inner.read_archives_snapshot();
            if !readonly.is_empty() {
                let refs: Vec<&ProtocolObject<dyn MTLBinaryArchive>> =
                    readonly.iter().map(|a| a.0.as_ref()).collect();
                let archives = NSArray::from_slice(&refs);
                descriptor.setBinaryArchives(Some(&archives));
                if let Ok(pso) = device
                    .newRenderPipelineStateWithMeshDescriptor_options_reflection_error(
                        descriptor,
                        MTLPipelineOption::FailOnBinaryArchiveMiss,
                        None,
                    )
                {
                    let elapsed_ns = start.elapsed().as_nanos() as u64;
                    self.inner
                        .stats
                        .render_pso_hits
                        .fetch_add(1, Ordering::Relaxed);
                    self.inner.record_render_pso_ns(elapsed_ns);
                    return Ok(pso);
                }
                descriptor.setBinaryArchives(None);
            }

            {
                let guard = self.inner.write_archive.read();
                if let Some(ref active) = *guard {
                    if active.entries_added > 0 {
                        let archives = NSArray::from_slice(&[active.archive.0.as_ref()]);
                        descriptor.setBinaryArchives(Some(&archives));
                        if let Ok(pso) = device
                            .newRenderPipelineStateWithMeshDescriptor_options_reflection_error(
                                descriptor,
                                MTLPipelineOption::FailOnBinaryArchiveMiss,
                                None,
                            )
                        {
                            let elapsed_ns = start.elapsed().as_nanos() as u64;
                            self.inner
                                .stats
                                .render_pso_hits
                                .fetch_add(1, Ordering::Relaxed);
                            self.inner.record_render_pso_ns(elapsed_ns);
                            return Ok(pso);
                        }
                        descriptor.setBinaryArchives(None);
                    }
                }
            }
        }

        let pso = device.newRenderPipelineStateWithMeshDescriptor_options_reflection_error(
            descriptor,
            MTLPipelineOption::empty(),
            None,
        )?;
        self.inner
            .stats
            .render_pso_misses
            .fetch_add(1, Ordering::Relaxed);

        if archive_enabled {
            let mut guard = self.inner.write_archive.write();
            if let Some(ref mut active) = *guard {
                match active
                    .archive
                    .0
                    .addMeshRenderPipelineFunctionsWithDescriptor_error(descriptor)
                {
                    Ok(()) => {
                        active.entries_added += 1;
                        self.inner
                            .stats
                            .archive_additions
                            .fetch_add(1, Ordering::Relaxed);
                        self.inner.signal_dirty();
                    }
                    Err(err) => {
                        self.inner
                            .stats
                            .archive_add_errors
                            .fetch_add(1, Ordering::Relaxed);
                        log::debug!(
                            "MTLBinaryArchive addMeshRenderPipelineFunctionsWithDescriptor failed: {err}"
                        );
                    }
                }
            }
        }

        let elapsed_ns = start.elapsed().as_nanos() as u64;
        self.inner.record_render_pso_ns(elapsed_ns);
        Ok(pso)
    }

    /// Creates a `MTLComputePipelineState`, consulting read-only shards first (lock-free),
    /// then the active write archive, and adding misses to the fresh session write archive.
    pub(crate) fn create_compute_pipeline_state(
        &self,
        device: &ProtocolObject<dyn MTLDevice>,
        descriptor: &MTLComputePipelineDescriptor,
    ) -> Result<Retained<ProtocolObject<dyn MTLComputePipelineState>>, Retained<NSError>> {
        let start = Instant::now();
        let archive_enabled = self
            .inner
            .stats
            .binary_archive_enabled
            .load(Ordering::Relaxed);

        if archive_enabled {
            let readonly = self.inner.read_archives_snapshot();
            if !readonly.is_empty() {
                let refs: Vec<&ProtocolObject<dyn MTLBinaryArchive>> =
                    readonly.iter().map(|a| a.0.as_ref()).collect();
                let archives = NSArray::from_slice(&refs);
                descriptor.setBinaryArchives(Some(&archives));
                if let Ok(pso) = device
                    .newComputePipelineStateWithDescriptor_options_reflection_error(
                        descriptor,
                        MTLPipelineOption::FailOnBinaryArchiveMiss,
                        None,
                    )
                {
                    let elapsed_ns = start.elapsed().as_nanos() as u64;
                    self.inner
                        .stats
                        .compute_pso_hits
                        .fetch_add(1, Ordering::Relaxed);
                    self.inner.record_compute_pso_ns(elapsed_ns);
                    return Ok(pso);
                }
                descriptor.setBinaryArchives(None);
            }

            {
                let guard = self.inner.write_archive.read();
                if let Some(ref active) = *guard {
                    if active.entries_added > 0 {
                        let archives = NSArray::from_slice(&[active.archive.0.as_ref()]);
                        descriptor.setBinaryArchives(Some(&archives));
                        if let Ok(pso) = device
                            .newComputePipelineStateWithDescriptor_options_reflection_error(
                                descriptor,
                                MTLPipelineOption::FailOnBinaryArchiveMiss,
                                None,
                            )
                        {
                            let elapsed_ns = start.elapsed().as_nanos() as u64;
                            self.inner
                                .stats
                                .compute_pso_hits
                                .fetch_add(1, Ordering::Relaxed);
                            self.inner.record_compute_pso_ns(elapsed_ns);
                            return Ok(pso);
                        }
                        descriptor.setBinaryArchives(None);
                    }
                }
            }
        }

        let pso = device.newComputePipelineStateWithDescriptor_options_reflection_error(
            descriptor,
            MTLPipelineOption::empty(),
            None,
        )?;
        self.inner
            .stats
            .compute_pso_misses
            .fetch_add(1, Ordering::Relaxed);

        if archive_enabled {
            let mut guard = self.inner.write_archive.write();
            if let Some(ref mut active) = *guard {
                match active
                    .archive
                    .0
                    .addComputePipelineFunctionsWithDescriptor_error(descriptor)
                {
                    Ok(()) => {
                        active.entries_added += 1;
                        self.inner
                            .stats
                            .archive_additions
                            .fetch_add(1, Ordering::Relaxed);
                        self.inner.signal_dirty();
                    }
                    Err(err) => {
                        self.inner
                            .stats
                            .archive_add_errors
                            .fetch_add(1, Ordering::Relaxed);
                        log::debug!(
                            "MTLBinaryArchive addComputePipelineFunctionsWithDescriptor failed: {err}"
                        );
                    }
                }
            }
        }

        let elapsed_ns = start.elapsed().as_nanos() as u64;
        self.inner.record_compute_pso_ns(elapsed_ns);
        Ok(pso)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    struct TempDir(PathBuf);

    impl TempDir {
        fn new(label: &str) -> Self {
            let seq = LIB_TMP_SEQ.fetch_add(1, Ordering::Relaxed);
            let dir = std::env::temp_dir().join(format!(
                "unbound-wgpu-hal-metal-lib-cache-{label}-{}-{seq}",
                std::process::id()
            ));
            let _ = std::fs::remove_dir_all(&dir);
            std::fs::create_dir_all(&dir).expect("create temp dir");
            Self(dir)
        }
    }

    impl Drop for TempDir {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn library_key_digest_isolates_version_compiler_msl_invariance_and_source() {
        let base = compute_library_key_digest(1, "Apple metal 1.0", 0x30200, true, "shader_a");
        assert_eq!(
            base,
            compute_library_key_digest(1, "Apple metal 1.0", 0x30200, true, "shader_a")
        );
        assert_ne!(
            base,
            compute_library_key_digest(2, "Apple metal 1.0", 0x30200, true, "shader_a")
        );
        assert_ne!(
            base,
            compute_library_key_digest(1, "Apple metal 2.0", 0x30200, true, "shader_a")
        );
        assert_ne!(
            base,
            compute_library_key_digest(1, "Apple metal 1.0", 0x40000, true, "shader_a")
        );
        assert_ne!(
            base,
            compute_library_key_digest(1, "Apple metal 1.0", 0x30200, false, "shader_a")
        );
        assert_ne!(
            base,
            compute_library_key_digest(1, "Apple metal 1.0", 0x30200, true, "shader_b")
        );
    }

    #[test]
    fn msl_std_flag_formats_legacy_and_modern_versions() {
        assert_eq!(msl_std_flag((2 << 16) | 4), "-std=macos-metal2.4");
        assert_eq!(msl_std_flag((3 << 16) | 0), "-std=metal3.0");
        assert_eq!(msl_std_flag((3 << 16) | 1), "-std=metal3.1");
        assert_eq!(msl_std_flag((3 << 16) | 2), "-std=metal3.2");
        assert_eq!(msl_std_flag((4 << 16) | 0), "-std=metal4.0");
    }

    #[test]
    fn container_roundtrip_and_corruption_rejection() {
        let msl_ver = (3 << 16) | 2;
        let digest = compute_library_key_digest(
            LIB_CACHE_FORMAT_VERSION,
            "test-compiler",
            msl_ver,
            true,
            "fragment float4 f() { return 0; }",
        );
        let payload = b"fake-metallib-payload-bytes";
        let encoded = encode_cached_library(msl_ver, true, &digest, payload).expect("encode");
        assert_eq!(
            decode_cached_library(&encoded, msl_ver, true, &digest).expect("valid decode"),
            payload
        );

        // Truncated header.
        assert!(decode_cached_library(&encoded[..10], msl_ver, true, &digest).is_err());

        // Bad magic.
        let mut bad_magic = encoded.clone();
        bad_magic[0] ^= 0xff;
        assert!(decode_cached_library(&bad_magic, msl_ver, true, &digest).is_err());

        // Wrong format version.
        let mut bad_ver = encoded.clone();
        bad_ver[8..12].copy_from_slice(&(LIB_CACHE_FORMAT_VERSION + 1).to_le_bytes());
        assert!(decode_cached_library(&bad_ver, msl_ver, true, &digest).is_err());

        // Wrong MSL version.
        assert!(decode_cached_library(&encoded, msl_ver + 1, true, &digest).is_err());

        // Wrong invariance flag.
        assert!(decode_cached_library(&encoded, msl_ver, false, &digest).is_err());

        // Wrong key digest.
        let mut wrong_digest = digest;
        wrong_digest[0] ^= 1;
        assert!(decode_cached_library(&encoded, msl_ver, true, &wrong_digest).is_err());

        // Corrupted payload byte triggers checksum failure.
        let mut flipped = encoded.clone();
        *flipped.last_mut().unwrap() ^= 0x01;
        assert!(decode_cached_library(&flipped, msl_ver, true, &digest).is_err());

        // Truncated payload triggers length failure.
        assert!(
            decode_cached_library(&encoded[..encoded.len() - 1], msl_ver, true, &digest).is_err()
        );
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn disk_library_cache_roundtrip_and_corrupt_fallback() {
        let Some(device) = objc2_metal::MTLCreateSystemDefaultDevice() else {
            return;
        };
        let Some(toolchain) = MetalCompilerToolchain::detect() else {
            return;
        };

        let tmp = TempDir::new("roundtrip");
        let msl_version = MTLLanguageVersion::Version3_0;
        let msl_src = r#"
#include <metal_stdlib>
using namespace metal;
vertex float4 vs_cache_test(uint vid [[vertex_id]]) {
    return float4(float(vid), 0.0, 0.0, 1.0);
}
"#;

        // Cold cache: compiles via offline metal toolchain, persists .mlib atomically, and loads AIR.
        {
            let cache = MetalPipelineCache::new();
            cache
                .configure_binary_archive_with_disk_libs(&device, tmp.0.clone(), true)
                .expect("configure archive");
            let lib = cache
                .get_or_compile_library(&device, msl_version, true, msl_src)
                .expect("cold compile");
            assert!(lib
                .newFunctionWithName(&NSString::from_str("vs_cache_test"))
                .is_some());
            let _ = cache.flush_binary_archive();
            let stats = cache.stats();
            assert_eq!(stats.library_misses, 1);
            assert_eq!(stats.library_disk_hits, 0);
        }

        let digest = compute_library_key_digest(
            LIB_CACHE_FORMAT_VERSION,
            &toolchain.version,
            msl_version.0 as u64,
            true,
            msl_src,
        );
        let entry_path = tmp
            .0
            .join(LIB_CACHE_SUBDIR)
            .join(format!("{}.{LIB_CACHE_EXTENSION}", digest_hex(&digest)));
        assert!(entry_path.is_file(), "persisted .mlib should exist on disk");

        // Warm cache: fresh MetalPipelineCache hits disk without calling newLibraryWithSource.
        {
            let cache = MetalPipelineCache::new();
            cache
                .configure_binary_archive_with_disk_libs(&device, tmp.0.clone(), true)
                .expect("configure warm archive");
            let lib = cache
                .get_or_compile_library(&device, msl_version, true, msl_src)
                .expect("warm disk load");
            assert!(lib
                .newFunctionWithName(&NSString::from_str("vs_cache_test"))
                .is_some());
            let stats = cache.stats();
            assert_eq!(stats.library_misses, 0);
            assert_eq!(stats.library_hits, 1);
            assert_eq!(stats.library_disk_hits, 1);
        }

        // Corrupt the persisted file: cache removes it, falls back cleanly, and rebuilds on flush.
        std::fs::write(&entry_path, b"corrupt-mlib-payload").expect("write corrupt entry");
        {
            let cache = MetalPipelineCache::new();
            cache
                .configure_binary_archive_with_disk_libs(&device, tmp.0.clone(), true)
                .expect("configure corrupt archive");
            let lib = cache
                .get_or_compile_library(&device, msl_version, true, msl_src)
                .expect("fallback compile after corruption");
            assert!(lib
                .newFunctionWithName(&NSString::from_str("vs_cache_test"))
                .is_some());
            let stats = cache.stats();
            assert_eq!(stats.library_misses, 1);
            assert_eq!(stats.library_disk_hits, 0);
            let _ = cache.flush_binary_archive();
        }
        assert!(entry_path.is_file(), "rebuilt .mlib should exist on disk");
    }

    #[test]
    fn disk_library_cache_env_is_opt_in() {
        assert!(!parse_disk_library_cache_env(None));
        assert!(!parse_disk_library_cache_env(Some("")));
        assert!(!parse_disk_library_cache_env(Some("0")));
        assert!(!parse_disk_library_cache_env(Some("false")));
        assert!(parse_disk_library_cache_env(Some("1")));
        assert!(parse_disk_library_cache_env(Some("true")));
        assert!(parse_disk_library_cache_env(Some(" TRUE ")));
    }

    #[test]
    fn next_flush_wait_honors_debounce_and_max_dirty_age() {
        let t0 = Instant::now();
        let debounce = Duration::from_secs(5);
        let max_age = Duration::from_secs(20);

        // Fresh dirty signal waits for debounce.
        assert_eq!(
            next_flush_wait(Some(t0), t0, t0 + Duration::from_secs(2), debounce, max_age),
            Some(Duration::from_secs(3))
        );
        // Quiet period elapsed triggers flush.
        assert_eq!(
            next_flush_wait(Some(t0), t0, t0 + Duration::from_secs(5), debounce, max_age),
            None
        );
        // Continuous burst (last_dirty updated 1s ago) is capped by remaining max_age.
        assert_eq!(
            next_flush_wait(
                Some(t0),
                t0 + Duration::from_secs(17),
                t0 + Duration::from_secs(18),
                debounce,
                max_age,
            ),
            Some(Duration::from_secs(2))
        );
        // Once max_age expires, flushes immediately even if last_dirty was just updated.
        assert_eq!(
            next_flush_wait(
                Some(t0),
                t0 + Duration::from_secs(20),
                t0 + Duration::from_secs(20),
                debounce,
                max_age,
            ),
            None
        );
    }
}
