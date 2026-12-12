//! ASTC encoding and decoding through Arm astc-encoder 4.3.0; standard Fast LDR through the MIT-licensed ISPCTextureCompressor C interface packaged by
//! intel_tex_2. The dependency's Rust ASTC encoder is unfinished; its C interface is complete.
use super::BlockFormat;

#[repr(C)]
struct Surface {
    pixels: *const u8,
    width: i32,
    height: i32,
    stride: i32,
}

#[repr(C)]
struct Settings {
    block_width: i32,
    block_height: i32,
    channels: i32,
    fast_skip_threshold: i32,
    refine_iterations: i32,
}

unsafe extern "C" {
    #[link_name = "CompressBlocksASTC"]
    fn compress_blocks(surface: *const Surface, output: *mut u8, settings: *const Settings);
}

pub(super) fn compress(rgba: &[u8], width: u32, height: u32, format: BlockFormat) -> Vec<u8> {
    let (w, h) = (width.max(1) as usize, height.max(1) as usize);
    let side = format.footprint() as usize;
    let (pw, ph) = (w.next_multiple_of(side), h.next_multiple_of(side));
    // ASTC clamps padding, including sub-block mip levels (texturecompression q0 controls).
    let mut padded = vec![0; pw * ph * 4];
    for y in 0..ph {
        for x in 0..pw {
            let from = (y.min(h - 1) * w + x.min(w - 1)) * 4;
            padded[(y * pw + x) * 4..][..4].copy_from_slice(&rgba[from..][..4]);
        }
    }
    let opaque = rgba[..w * h * 4].chunks_exact(4).all(|p| p[3] == 255);
    let preset = if opaque {
        intel_tex_2::astc::opaque_fast_settings(side as u32, side as u32)
    } else {
        intel_tex_2::astc::alpha_fast_settings(side as u32, side as u32)
    };
    let settings = Settings {
        block_width: preset.block_width as i32,
        block_height: preset.block_height as i32,
        channels: preset.channels as i32,
        fast_skip_threshold: preset.fast_skip_threshold as i32,
        refine_iterations: preset.refine_iterations as i32,
    };
    let surface = Surface {
        pixels: padded.as_ptr(),
        width: pw as i32,
        height: ph as i32,
        stride: (pw * 4) as i32,
    };
    let mut output = vec![0; format.level_size(width, height)];
    // The padded surface contains whole blocks. The C interface writes exactly 16 bytes per
    // block; all working buffers and settings are local to this call.
    unsafe {
        compress_blocks(&surface, output.as_mut_ptr(), &settings);
    }
    output
}

// astc-encoder contexts have no thread affinity when access is synchronized across calls.
struct Context(std::ptr::NonNull<std::ffi::c_void>);
unsafe impl Send for Context {}

unsafe extern "C" {
    fn unbound_astc_context(
        side: u32,
        hdr: bool,
        quality: f32,
        decode: bool,
        thread_count: u32,
    ) -> *mut std::ffi::c_void;
    fn unbound_astc_free(context: *mut std::ffi::c_void);
    fn unbound_astc_encode(
        context: *mut std::ffi::c_void,
        pixels: *const std::ffi::c_void,
        hdr: bool,
        width: u32,
        height: u32,
        channel: u32,
        opaque: bool,
        output: *mut u8,
        size: usize,
    ) -> i32;
    fn unbound_astc_encode_slice(
        context: *mut std::ffi::c_void,
        pixels: *const std::ffi::c_void,
        hdr: bool,
        width: u32,
        height: u32,
        channel: u32,
        opaque: bool,
        output: *mut u8,
        size: usize,
        thread_index: u32,
    ) -> i32;
    fn unbound_astc_compress_reset(context: *mut std::ffi::c_void);
    fn unbound_astc_decode(
        context: *mut std::ffi::c_void,
        blocks: *const u8,
        size: usize,
        width: u32,
        height: u32,
        floats: bool,
        output: *mut std::ffi::c_void,
    ) -> i32;
    fn unbound_astc_decode_slice(
        context: *mut std::ffi::c_void,
        blocks: *const u8,
        size: usize,
        width: u32,
        height: u32,
        floats: bool,
        output: *mut std::ffi::c_void,
        thread_index: u32,
    ) -> i32;
    fn unbound_astc_decompress_reset(context: *mut std::ffi::c_void);
}

#[cfg(target_arch = "x86_64")]
unsafe extern "C" {
    fn unbound_astc_avx2_context(
        side: u32,
        hdr: bool,
        quality: f32,
        decode: bool,
        thread_count: u32,
    ) -> *mut std::ffi::c_void;
    fn unbound_astc_avx2_free(context: *mut std::ffi::c_void);
    fn unbound_astc_avx2_encode(
        context: *mut std::ffi::c_void,
        pixels: *const std::ffi::c_void,
        hdr: bool,
        width: u32,
        height: u32,
        channel: u32,
        opaque: bool,
        output: *mut u8,
        size: usize,
    ) -> i32;
    fn unbound_astc_avx2_encode_slice(
        context: *mut std::ffi::c_void,
        pixels: *const std::ffi::c_void,
        hdr: bool,
        width: u32,
        height: u32,
        channel: u32,
        opaque: bool,
        output: *mut u8,
        size: usize,
        thread_index: u32,
    ) -> i32;
    fn unbound_astc_avx2_compress_reset(context: *mut std::ffi::c_void);
    fn unbound_astc_avx2_decode(
        context: *mut std::ffi::c_void,
        blocks: *const u8,
        size: usize,
        width: u32,
        height: u32,
        floats: bool,
        output: *mut std::ffi::c_void,
    ) -> i32;
    fn unbound_astc_avx2_decode_slice(
        context: *mut std::ffi::c_void,
        blocks: *const u8,
        size: usize,
        width: u32,
        height: u32,
        floats: bool,
        output: *mut std::ffi::c_void,
        thread_index: u32,
    ) -> i32;
    fn unbound_astc_avx2_decompress_reset(context: *mut std::ffi::c_void);
}

#[cfg(target_arch = "x86_64")]
#[inline]
fn use_avx2() -> bool {
    static HAS_AVX2: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
    *HAS_AVX2.get_or_init(|| {
        std::arch::is_x86_feature_detected!("avx2")
            && std::arch::is_x86_feature_detected!("sse4.1")
            && std::arch::is_x86_feature_detected!("popcnt")
            && std::arch::is_x86_feature_detected!("f16c")
            && (!cfg!(target_env = "msvc")
                || (std::arch::is_x86_feature_detected!("bmi1")
                    && std::arch::is_x86_feature_detected!("bmi2")
                    && std::arch::is_x86_feature_detected!("fma")))
    })
}

unsafe fn astc_context(
    side: u32,
    hdr: bool,
    quality: f32,
    decode: bool,
    thread_count: u32,
) -> *mut std::ffi::c_void {
    #[cfg(target_arch = "x86_64")]
    if use_avx2() {
        return unsafe { unbound_astc_avx2_context(side, hdr, quality, decode, thread_count) };
    }
    unsafe { unbound_astc_context(side, hdr, quality, decode, thread_count) }
}

unsafe fn astc_free(context: *mut std::ffi::c_void) {
    #[cfg(target_arch = "x86_64")]
    if use_avx2() {
        unsafe { unbound_astc_avx2_free(context) };
        return;
    }
    unsafe { unbound_astc_free(context) }
}

#[allow(clippy::too_many_arguments)]
unsafe fn astc_encode(
    context: *mut std::ffi::c_void,
    pixels: *const std::ffi::c_void,
    hdr: bool,
    width: u32,
    height: u32,
    channel: u32,
    opaque: bool,
    output: *mut u8,
    size: usize,
) -> i32 {
    #[cfg(target_arch = "x86_64")]
    if use_avx2() {
        return unsafe {
            unbound_astc_avx2_encode(
                context, pixels, hdr, width, height, channel, opaque, output, size,
            )
        };
    }
    unsafe {
        unbound_astc_encode(
            context, pixels, hdr, width, height, channel, opaque, output, size,
        )
    }
}

#[allow(clippy::too_many_arguments)]
unsafe fn astc_encode_slice(
    context: *mut std::ffi::c_void,
    pixels: *const std::ffi::c_void,
    hdr: bool,
    width: u32,
    height: u32,
    channel: u32,
    opaque: bool,
    output: *mut u8,
    size: usize,
    thread_index: u32,
) -> i32 {
    #[cfg(target_arch = "x86_64")]
    if use_avx2() {
        return unsafe {
            unbound_astc_avx2_encode_slice(
                context,
                pixels,
                hdr,
                width,
                height,
                channel,
                opaque,
                output,
                size,
                thread_index,
            )
        };
    }
    unsafe {
        unbound_astc_encode_slice(
            context,
            pixels,
            hdr,
            width,
            height,
            channel,
            opaque,
            output,
            size,
            thread_index,
        )
    }
}

unsafe fn astc_compress_reset(context: *mut std::ffi::c_void) {
    #[cfg(target_arch = "x86_64")]
    if use_avx2() {
        unsafe { unbound_astc_avx2_compress_reset(context) };
        return;
    }
    unsafe { unbound_astc_compress_reset(context) }
}

unsafe fn astc_decode(
    context: *mut std::ffi::c_void,
    blocks: *const u8,
    size: usize,
    width: u32,
    height: u32,
    floats: bool,
    output: *mut std::ffi::c_void,
) -> i32 {
    #[cfg(target_arch = "x86_64")]
    if use_avx2() {
        return unsafe {
            unbound_astc_avx2_decode(context, blocks, size, width, height, floats, output)
        };
    }
    unsafe { unbound_astc_decode(context, blocks, size, width, height, floats, output) }
}

#[allow(clippy::too_many_arguments)]
unsafe fn astc_decode_slice(
    context: *mut std::ffi::c_void,
    blocks: *const u8,
    size: usize,
    width: u32,
    height: u32,
    floats: bool,
    output: *mut std::ffi::c_void,
    thread_index: u32,
) -> i32 {
    #[cfg(target_arch = "x86_64")]
    if use_avx2() {
        return unsafe {
            unbound_astc_avx2_decode_slice(
                context,
                blocks,
                size,
                width,
                height,
                floats,
                output,
                thread_index,
            )
        };
    }
    unsafe {
        unbound_astc_decode_slice(
            context,
            blocks,
            size,
            width,
            height,
            floats,
            output,
            thread_index,
        )
    }
}

unsafe fn astc_decompress_reset(context: *mut std::ffi::c_void) {
    #[cfg(target_arch = "x86_64")]
    if use_avx2() {
        unsafe { unbound_astc_avx2_decompress_reset(context) };
        return;
    }
    unsafe { unbound_astc_decompress_reset(context) }
}

impl Context {
    fn new(format: BlockFormat, quality: f32, decode: bool, thread_count: u32) -> Self {
        // Only supported square footprints reach this boundary. The codec reports allocation
        // failure by null; malformed block data is handled by the decoder itself.
        let ptr = unsafe {
            astc_context(
                format.footprint(),
                format.is_astc_hdr(),
                quality,
                decode,
                thread_count,
            )
        };
        Self(std::ptr::NonNull::new(ptr).expect("ASTC context allocation failed"))
    }
}
impl Drop for Context {
    fn drop(&mut self) {
        unsafe { astc_free(self.0.as_ptr()) };
    }
}

/// Effort presets matching Unity 6000.0.71f1's measured quality boundaries (Fast, Thorough,
/// Exhaustive).
const EFFORT_LEVELS: [f32; 3] = [10.0, 60.0, 98.0];
/// Minimum ASTC block count before dispatching across the multi-threaded encoder pool.
const MT_BLOCK_THRESHOLD: usize = 64;
/// Minimum ASTC block count before dispatching across the multi-threaded decoder pool.
const MT_DECODE_BLOCK_THRESHOLD: usize = 256;
/// Total cached encoder slots: 6 footprints * 2 (LDR/HDR) * 3 effort levels.
const ENCODER_SLOTS: usize = 36;
/// Total cached decoder slots: 6 footprints * 2 (LDR/HDR).
const DECODER_SLOTS: usize = 12;

/// Tracks concurrent ASTC encodes so parallel texture-import batches (each saturating a core on its
/// own texture) avoid oversubscribing the CPU by also waking the multi-threaded slice pool.
static ACTIVE_ASTC_ENCODES: std::sync::atomic::AtomicUsize = std::sync::atomic::AtomicUsize::new(0);

struct ActiveAstcEncodeGuard;
impl ActiveAstcEncodeGuard {
    fn enter() -> (Self, usize) {
        let active = ACTIVE_ASTC_ENCODES.fetch_add(1, std::sync::atomic::Ordering::AcqRel) + 1;
        (Self, active)
    }
}
impl Drop for ActiveAstcEncodeGuard {
    fn drop(&mut self) {
        ACTIVE_ASTC_ENCODES.fetch_sub(1, std::sync::atomic::Ordering::AcqRel);
    }
}

fn footprint_index(format: BlockFormat) -> usize {
    match format.footprint() {
        4 => 0,
        5 => 1,
        6 => 2,
        8 => 3,
        10 => 4,
        12 => 5,
        _ => unreachable!(),
    }
}

fn encoder_slot(format: BlockFormat, effort_idx: usize) -> usize {
    (footprint_index(format) + usize::from(format.is_astc_hdr()) * 6) * 3 + effort_idx
}

fn decoder_slot(format: BlockFormat) -> usize {
    footprint_index(format) + usize::from(format.is_astc_hdr()) * 6
}

thread_local! {
    // At most 36 single-threaded encoder contexts per participating thread, allocated lazily.
    static ENCODERS_1T: std::cell::RefCell<[Option<Context>; ENCODER_SLOTS]> = const {
        std::cell::RefCell::new([const { None }; ENCODER_SLOTS])
    };
}

fn with_single_thread_encoder<R>(
    format: BlockFormat,
    effort_idx: usize,
    f: impl FnOnce(&Context) -> R,
) -> R {
    let slot = encoder_slot(format, effort_idx);
    ENCODERS_1T.with(|cache| {
        let mut cache = cache.borrow_mut();
        f(cache[slot]
            .get_or_insert_with(|| Context::new(format, EFFORT_LEVELS[effort_idx], false, 1)))
    })
}

#[derive(Clone, Copy)]
enum AstcMtJob {
    Encode {
        ctx: usize,
        pixels: usize,
        hdr: bool,
        width: u32,
        height: u32,
        channel: u32,
        opaque: bool,
        output: usize,
        size: usize,
    },
    Decode {
        ctx: usize,
        blocks: usize,
        size: usize,
        width: u32,
        height: u32,
        floats: bool,
        output: usize,
    },
}

struct AstcDispatch {
    state: std::sync::Mutex<(u64, Option<AstcMtJob>)>,
    start_cv: std::sync::Condvar,
    done_cv: std::sync::Condvar,
    worker_count: std::sync::atomic::AtomicUsize,
    completed: std::sync::atomic::AtomicUsize,
    error: std::sync::atomic::AtomicI32,
}

struct AstcMtPool {
    threads: usize,
    dispatch: std::sync::Arc<AstcDispatch>,
    /// Serializes use of the shared worker pool across both encode and decode jobs.
    contexts: std::sync::Mutex<(
        [Option<Context>; ENCODER_SLOTS],
        [Option<Context>; DECODER_SLOTS],
    )>,
}

impl AstcMtPool {
    fn global() -> &'static Self {
        static POOL: std::sync::OnceLock<AstcMtPool> = std::sync::OnceLock::new();
        POOL.get_or_init(|| {
            let target_threads = std::thread::available_parallelism()
                .map_or(4, |n| n.get().saturating_sub(2).clamp(1, 12));
            let dispatch = std::sync::Arc::new(AstcDispatch {
                state: std::sync::Mutex::new((0, None)),
                start_cv: std::sync::Condvar::new(),
                done_cv: std::sync::Condvar::new(),
                worker_count: std::sync::atomic::AtomicUsize::new(0),
                completed: std::sync::atomic::AtomicUsize::new(0),
                error: std::sync::atomic::AtomicI32::new(0),
            });
            let mut spawned = 0usize;
            for thread_index in 1..target_threads {
                let d = dispatch.clone();
                let res = std::thread::Builder::new()
                    .name(format!("unbound-astc-{thread_index}"))
                    .spawn(move || {
                        let mut seen_epoch = 0u64;
                        loop {
                            let job = {
                                let mut guard = d.state.lock().unwrap_or_else(|e| e.into_inner());
                                while guard.0 == seen_epoch {
                                    guard =
                                        d.start_cv.wait(guard).unwrap_or_else(|e| e.into_inner());
                                }
                                seen_epoch = guard.0;
                                guard.1
                            };
                            let Some(job) = job else {
                                continue;
                            };
                            let status = match job {
                                AstcMtJob::Encode {
                                    ctx,
                                    pixels,
                                    hdr,
                                    width,
                                    height,
                                    channel,
                                    opaque,
                                    output,
                                    size,
                                } => unsafe {
                                    astc_encode_slice(
                                        ctx as *mut std::ffi::c_void,
                                        pixels as *const std::ffi::c_void,
                                        hdr,
                                        width,
                                        height,
                                        channel,
                                        opaque,
                                        output as *mut u8,
                                        size,
                                        thread_index as u32,
                                    )
                                },
                                AstcMtJob::Decode {
                                    ctx,
                                    blocks,
                                    size,
                                    width,
                                    height,
                                    floats,
                                    output,
                                } => unsafe {
                                    astc_decode_slice(
                                        ctx as *mut std::ffi::c_void,
                                        blocks as *const u8,
                                        size,
                                        width,
                                        height,
                                        floats,
                                        output as *mut std::ffi::c_void,
                                        thread_index as u32,
                                    )
                                },
                            };
                            if status != 0 {
                                d.error.store(status, std::sync::atomic::Ordering::Relaxed);
                            }
                            let expected =
                                d.worker_count.load(std::sync::atomic::Ordering::Acquire);
                            if d.completed
                                .fetch_add(1, std::sync::atomic::Ordering::AcqRel)
                                + 1
                                == expected
                            {
                                let _guard = d.state.lock().unwrap_or_else(|e| e.into_inner());
                                d.done_cv.notify_one();
                            }
                        }
                    });
                if res.is_ok() {
                    spawned += 1;
                } else {
                    break;
                }
            }
            dispatch
                .worker_count
                .store(spawned, std::sync::atomic::Ordering::Release);
            AstcMtPool {
                threads: spawned + 1,
                dispatch,
                contexts: std::sync::Mutex::new((
                    [const { None }; ENCODER_SLOTS],
                    [const { None }; DECODER_SLOTS],
                )),
            }
        })
    }

    fn run_job(&self, job: AstcMtJob, run_main: impl FnOnce() -> i32) -> i32 {
        self.dispatch
            .completed
            .store(0, std::sync::atomic::Ordering::Relaxed);
        self.dispatch
            .error
            .store(0, std::sync::atomic::Ordering::Relaxed);
        {
            let mut guard = self
                .dispatch
                .state
                .lock()
                .unwrap_or_else(|e| e.into_inner());
            guard.1 = Some(job);
            guard.0 = guard.0.wrapping_add(1);
            self.dispatch.start_cv.notify_all();
        }
        let main_status = run_main();
        {
            let mut guard = self
                .dispatch
                .state
                .lock()
                .unwrap_or_else(|e| e.into_inner());
            while self
                .dispatch
                .completed
                .load(std::sync::atomic::Ordering::Acquire)
                < self.threads - 1
            {
                guard = self
                    .dispatch
                    .done_cv
                    .wait(guard)
                    .unwrap_or_else(|e| e.into_inner());
            }
            guard.1 = None;
        }
        let worker_status = self
            .dispatch
            .error
            .load(std::sync::atomic::Ordering::Relaxed);
        if main_status != 0 {
            main_status
        } else {
            worker_status
        }
    }

    /// Tries to encode one mip level using all `self.threads` workers without blocking if another
    /// texture is already using the multi-threaded pool. Returns `Some(status)` when executed here
    /// or `None` when the caller should fall back to its thread-local single-threaded context.
    #[allow(clippy::too_many_arguments)]
    fn try_encode(
        &self,
        format: BlockFormat,
        effort_idx: usize,
        source: *const std::ffi::c_void,
        hdr: bool,
        width: u32,
        height: u32,
        channel: u32,
        opaque: bool,
        output: &mut [u8],
    ) -> Option<i32> {
        if self.threads <= 1 {
            return None;
        }
        let Ok(mut contexts) = self.contexts.try_lock() else {
            return None;
        };
        let slot = encoder_slot(format, effort_idx);
        let ctx_ptr = contexts.0[slot]
            .get_or_insert_with(|| {
                Context::new(
                    format,
                    EFFORT_LEVELS[effort_idx],
                    false,
                    self.threads as u32,
                )
            })
            .0
            .as_ptr();
        let job = AstcMtJob::Encode {
            ctx: ctx_ptr as usize,
            pixels: source as usize,
            hdr,
            width,
            height,
            channel,
            opaque,
            output: output.as_mut_ptr() as usize,
            size: output.len(),
        };
        let status = self.run_job(job, || unsafe {
            astc_encode_slice(
                ctx_ptr,
                source,
                hdr,
                width,
                height,
                channel,
                opaque,
                output.as_mut_ptr(),
                output.len(),
                0,
            )
        });
        unsafe { astc_compress_reset(ctx_ptr) };
        Some(status)
    }

    /// Tries to decode one mip level using all `self.threads` workers without blocking if the pool
    /// is busy. Returns `Some(status)` when executed here or `None` for single-threaded fallback.
    fn try_decode(
        &self,
        format: BlockFormat,
        blocks: &[u8],
        width: u32,
        height: u32,
        floats: bool,
        output: *mut std::ffi::c_void,
    ) -> Option<i32> {
        if self.threads <= 1 {
            return None;
        }
        let Ok(mut contexts) = self.contexts.try_lock() else {
            return None;
        };
        let slot = decoder_slot(format);
        let ctx_ptr = contexts.1[slot]
            .get_or_insert_with(|| Context::new(format, 0.0, true, self.threads as u32))
            .0
            .as_ptr();
        let job = AstcMtJob::Decode {
            ctx: ctx_ptr as usize,
            blocks: blocks.as_ptr() as usize,
            size: blocks.len(),
            width,
            height,
            floats,
            output: output as usize,
        };
        let status = self.run_job(job, || unsafe {
            astc_decode_slice(
                ctx_ptr,
                blocks.as_ptr(),
                blocks.len(),
                width,
                height,
                floats,
                output,
                0,
            )
        });
        unsafe { astc_decompress_reset(ctx_ptr) };
        Some(status)
    }
}

/// One encoder for a texture's mip chain; channel 0 RGBA, 1 Single Channel red, 2 alpha.
pub(super) struct Encoder {
    format: BlockFormat,
    channel: u32,
    effort_idx: usize,
    fast: bool,
}
impl Encoder {
    pub(super) fn new(format: BlockFormat, quality: i32, channel: u32) -> Self {
        let fast = quality == 0 && channel == 0 && !format.is_astc_hdr() && format.footprint() <= 8;
        // The measured importer quality boundaries select Arm's Fast, Thorough and Exhaustive
        // search settings (10, 60 and 98). See texturecompression's quality controls.
        let effort_idx = if quality < 50 {
            0
        } else if quality == 50 {
            1
        } else {
            2
        };
        Self {
            format,
            channel,
            effort_idx,
            fast,
        }
    }

    pub(super) fn compress(&self, pixels: &[u8], width: u32, height: u32) -> Vec<u8> {
        if self.fast {
            return compress(pixels, width, height, self.format);
        }
        let hdr = self.format.is_astc_hdr();
        let w = width.max(1);
        let h = height.max(1);
        let count = w as usize * h as usize * 4;
        assert!(pixels.len() >= count * if hdr { 4 } else { 1 });
        // HDR compression consumes half-float texels, including non-finite and negative inputs.
        // A typed buffer guarantees the C interface's alignment and is shared by every block.
        let half: Vec<u16> = if hdr {
            pixels[..count * 4]
                .chunks_exact(4)
                .map(|p| crate::texture::bcn::f32_to_f16(f32::from_le_bytes(p.try_into().unwrap())))
                .collect()
        } else {
            Vec::new()
        };
        let source = if hdr {
            half.as_ptr().cast()
        } else {
            pixels.as_ptr().cast()
        };
        let opaque = !hdr && pixels[..count].chunks_exact(4).all(|p| p[3] == 255);
        let mut output = vec![0; self.format.level_size(width, height)];
        let (_active_guard, active) = ActiveAstcEncodeGuard::enter();
        let side = self.format.footprint() as usize;
        let block_count = (w as usize).div_ceil(side) * (h as usize).div_ceil(side);
        let status = if block_count >= MT_BLOCK_THRESHOLD && active <= 2 {
            AstcMtPool::global().try_encode(
                self.format,
                self.effort_idx,
                source,
                hdr,
                w,
                h,
                self.channel,
                opaque,
                &mut output,
            )
        } else {
            None
        }
        .unwrap_or_else(|| {
            // The source contains the full level; the codec clamps partial edge blocks. It writes
            // exactly the allocated block count and resets its image state before the next mip.
            with_single_thread_encoder(self.format, self.effort_idx, |context| unsafe {
                astc_encode(
                    context.0.as_ptr(),
                    source,
                    hdr,
                    w,
                    h,
                    self.channel,
                    opaque,
                    output.as_mut_ptr(),
                    output.len(),
                )
            })
        });
        assert_eq!(status, 0, "ASTC encoding failed");
        output
    }
}

thread_local! {
    // At most twelve contexts per participating thread, one per footprint and LDR/HDR profile.
    static DECODERS: std::cell::RefCell<[Option<Context>; 12]> = const {
        std::cell::RefCell::new([const { None }; 12])
    };
}

fn with_decoder<R>(format: BlockFormat, f: impl FnOnce(&Context) -> R) -> R {
    let index = footprint_index(format) + usize::from(format.is_astc_hdr()) * 6;
    DECODERS.with(|cache| {
        let mut cache = cache.borrow_mut();
        f(cache[index].get_or_insert_with(|| Context::new(format, 0.0, true, 1)))
    })
}

/// Decodes one HDR block into caller-owned storage without allocating per pixel read.
pub fn decode_hdr_block(format: BlockFormat, block: &[u8; 16], output: &mut [f32]) -> bool {
    format.is_astc_hdr() && decode_block_into(format, block, output)
}

pub(super) fn decode_byte_block(format: BlockFormat, block: &[u8; 16], output: &mut [u8]) -> bool {
    format.is_astc() && !format.is_astc_hdr() && decode_block_into(format, block, output)
}

fn decode_block_into<T: Pixel>(format: BlockFormat, block: &[u8; 16], output: &mut [T]) -> bool {
    let side = format.footprint();
    if output.len() != (side * side * 4) as usize {
        return false;
    }
    with_decoder(format, |context| {
        // Input is one complete block and output holds its full footprint in the declared type.
        unsafe {
            astc_decode(
                context.0.as_ptr(),
                block.as_ptr(),
                block.len(),
                side,
                side,
                T::FLOATS,
                output.as_mut_ptr().cast(),
            ) == 0
        }
    })
}

trait Pixel: Default + Copy {
    const FLOATS: bool;
}
impl Pixel for u8 {
    const FLOATS: bool = false;
}
impl Pixel for f32 {
    const FLOATS: bool = true;
}

fn decode_into<T: Pixel>(blocks: &[u8], width: u32, height: u32, format: BlockFormat) -> Vec<T> {
    let (w, h) = (width.max(1) as usize, height.max(1) as usize);
    let side = format.footprint() as usize;
    let mut output = vec![T::default(); w * h * 4];
    let size = format.level_size(width, height);
    let block_count = w.div_ceil(side) * h.div_ceil(side);
    if blocks.len() >= size
        && block_count >= MT_DECODE_BLOCK_THRESHOLD
        && let Some(status) = AstcMtPool::global().try_decode(
            format,
            &blocks[..size],
            w as u32,
            h as u32,
            T::FLOATS,
            output.as_mut_ptr().cast(),
        )
    {
        assert_eq!(status, 0, "ASTC decoding failed");
        return output;
    }
    with_decoder(format, |context| {
        let decode = |bytes: &[u8], w: usize, h: usize, into: &mut [T]| {
            // The byte and float entry points supply an output element type matching `floats`.
            // Input and output are disjoint, and the thread owns this codec context exclusively.
            let status = unsafe {
                astc_decode(
                    context.0.as_ptr(),
                    bytes.as_ptr(),
                    bytes.len(),
                    w as u32,
                    h as u32,
                    T::FLOATS,
                    into.as_mut_ptr().cast(),
                )
            };
            assert_eq!(status, 0, "ASTC decoding failed");
        };
        if blocks.len() >= size {
            decode(&blocks[..size], w, h, &mut output);
        } else {
            // Internal callers may provide a truncated level; retain transparent zero for
            // missing blocks without letting the codec read beyond the supplied bytes.
            let across = w.div_ceil(side);
            let mut texels = [T::default(); 12 * 12 * 4];
            for (i, block) in blocks.chunks_exact(16).enumerate() {
                decode(block, side, side, &mut texels[..side * side * 4]);
                let (bx, by) = (i % across * side, i / across * side);
                for y in 0..side.min(h - by) {
                    let len = side.min(w - bx) * 4;
                    output[((by + y) * w + bx) * 4..][..len]
                        .copy_from_slice(&texels[y * side * 4..][..len]);
                }
            }
        }
    });
    output
}

pub(super) fn decode(blocks: &[u8], width: u32, height: u32, format: BlockFormat) -> Vec<u8> {
    decode_into(blocks, width, height, format)
}

/// HDR texels as four full-precision floats, including alpha and values above one.
pub fn decode_f32(blocks: &[u8], width: u32, height: u32, format: BlockFormat) -> Vec<f32> {
    assert!(format.is_astc_hdr());
    decode_into(blocks, width, height, format)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn mixed_quality_contexts_keep_their_own_search_settings() {
        const CHILD: &str = "UNBOUND_ASTC_QUALITY_CONTROL";
        if std::env::var_os(CHILD).is_none() {
            // A separate test process makes the first encoder quality independent of the
            // test harness's scheduling. The reference control follows a different quality.
            let status = std::process::Command::new(std::env::current_exe().unwrap())
                .args([
                    "--exact",
                    "texture::astc::tests::mixed_quality_contexts_keep_their_own_search_settings",
                ])
                .env(CHILD, "1")
                .status()
                .unwrap();
            assert!(status.success());
            return;
        }
        let source = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/texturecompression/Assets/Textures/SoftSourceRGBA32.png");
        let mut image =
            super::super::decode(&source, &std::fs::read(&source).unwrap(), false, true).unwrap();
        image.flip_rows();
        let format = BlockFormat::Astc6x6;
        let rgba = &image.data;
        Encoder::new(format, 100, 0).compress(rgba, 64, 64);
        let expected = [
            162, 130, 211, 99, 28, 132, 101, 0, 176, 229, 2, 91, 33, 240, 155, 206,
        ];
        for _ in 0..2 {
            let blocks = Encoder::new(format, 50, 0).compress(rgba, 64, 64);
            // Unity 6000.0.71f1, texturecompression SoftASTC6Q50, top-level block 111.
            assert_eq!(&blocks[111 * 16..112 * 16], &expected);
            Encoder::new(format, 100, 0).compress(rgba, 64, 64);
        }
    }

    #[test]
    fn hdr_constants_keep_radiance_and_alpha_in_partial_blocks() {
        let block = [
            252, 255, 255, 255, 255, 255, 255, 255, 0, 62, 128, 64, 0, 67, 0, 56,
        ];
        for format in [
            BlockFormat::AstcHdr4x4,
            BlockFormat::AstcHdr5x5,
            BlockFormat::AstcHdr6x6,
            BlockFormat::AstcHdr8x8,
            BlockFormat::AstcHdr10x10,
            BlockFormat::AstcHdr12x12,
        ] {
            let blocks = block.repeat(format.level_size(13, 7) / 16);
            assert!(
                decode_f32(&blocks, 13, 7, format)
                    .chunks_exact(4)
                    .all(|p| p == [1.5, 2.25, 3.5, 0.5])
            );
            assert!(
                decode(&blocks, 13, 7, format)
                    .chunks_exact(4)
                    .all(|p| p == [255, 255, 255, 128])
            );
            let mut pixel_block = [0.0; 12 * 12 * 4];
            let size = (format.footprint() * format.footprint() * 4) as usize;
            assert!(decode_hdr_block(format, &block, &mut pixel_block[..size]));
            assert!(
                pixel_block[..size]
                    .chunks_exact(4)
                    .all(|p| p == [1.5, 2.25, 3.5, 0.5])
            );
            assert!(!decode_hdr_block(
                format,
                &block,
                &mut pixel_block[..size - 1]
            ));
        }
    }

    #[test]
    fn hdr_encoding_tolerates_non_finite_and_negative_inputs() {
        let mut values = [1.5f32, 2.25, 3.5, 0.5].repeat(3 * 7);
        values[..4].copy_from_slice(&[f32::NAN, f32::INFINITY, f32::NEG_INFINITY, -0.5]);
        let pixels: Vec<_> = values.into_iter().flat_map(f32::to_le_bytes).collect();
        for quality in [0, 50, 100] {
            let format = BlockFormat::AstcHdr6x6;
            let blocks = Encoder::new(format, quality, 0).compress(&pixels, 3, 7);
            assert_eq!(blocks.len(), format.level_size(3, 7));
            let decoded = decode_f32(&blocks, 3, 7, format);
            assert_eq!(decoded.len(), 3 * 7 * 4);
            assert!(decoded.iter().all(|v| v.is_finite()));
            assert!(decoded.chunks_exact(4).any(|p| p[0] > 1.0));
        }
    }

    #[test]
    fn malformed_payloads_do_not_abort_raw_block_operations() {
        for format in [
            BlockFormat::Astc4x4,
            BlockFormat::Astc5x5,
            BlockFormat::Astc6x6,
            BlockFormat::Astc8x8,
        ] {
            let side = format.footprint();
            // Invalid LDR ASTC blocks decode to opaque white (Unity 6000.0.71f1,
            // tests/projects/texturecompression AndroidASTC write.*).
            assert_eq!(
                decode(&[167; 16], side, side, format),
                [255, 255, 255, 255].repeat((side * side) as usize)
            );
            assert_eq!(
                decode(&[0; 16], side, side, format),
                [255, 255, 255, 255].repeat((side * side) as usize)
            );
            let mut seed = 31u64;
            for _ in 0..4096 {
                let mut block = [0u8; 16];
                for byte in &mut block {
                    seed = seed.wrapping_mul(6364136223846793005).wrapping_add(1);
                    *byte = (seed >> 32) as u8;
                }
                assert_eq!(
                    decode(&block, side, side, format).len(),
                    (side * side * 4) as usize
                );
            }
        }
    }
    #[test]
    fn encoded_rectangles_decode_without_error_colour() {
        let rgba: Vec<u8> = (0..9)
            .flat_map(|y| {
                (0..13).flat_map(move |x| {
                    [
                        (x * 17) as u8,
                        (y * 23) as u8,
                        ((x ^ y) * 11) as u8,
                        (x * y * 39) as u8,
                    ]
                })
            })
            .collect();
        for format in [
            BlockFormat::Astc4x4,
            BlockFormat::Astc5x5,
            BlockFormat::Astc6x6,
            BlockFormat::Astc8x8,
        ] {
            let encoded = compress(&rgba, 13, 9, format);
            assert!(
                decode(&encoded, 13, 9, format)
                    .chunks_exact(4)
                    .any(|p| p != [255, 255, 255, 255])
            );
        }
    }
    #[test]
    fn fast_rgba_block_matches_the_reference() {
        let rgba = [
            81, 234, 124, 196, 213, 15, 76, 226, 113, 35, 178, 174, 17, 227, 79, 39, 134, 230, 98,
            198, 92, 118, 21, 216, 31, 168, 187, 47, 11, 70, 196, 92, 198, 253, 52, 69, 174, 186,
            137, 9, 89, 201, 47, 172, 82, 5, 102, 77, 19, 49, 242, 64, 205, 218, 170, 118, 31, 134,
            16, 37, 228, 32, 51, 251,
        ];
        assert_eq!(
            compress(&rgba, 4, 4, BlockFormat::Astc4x4),
            [
                67, 132, 99, 156, 201, 37, 190, 35, 144, 187, 172, 40, 169, 29, 98, 51
            ]
        );
    }
    #[test]
    fn tiny_reference_uses_clamped_six_by_six_padding() {
        let rgba = [
            49, 161, 205, 19, 190, 18, 237, 66, 108, 78, 116, 146, 19, 37, 34, 46,
        ];
        assert_eq!(
            compress(&rgba, 2, 2, BlockFormat::Astc6x6),
            [
                98, 132, 249, 128, 12, 250, 32, 144, 32, 176, 34, 144, 32, 176, 238, 78
            ]
        );
    }
    #[test]
    fn small_and_rectangular_levels_keep_whole_blocks() {
        for format in [
            BlockFormat::Astc4x4,
            BlockFormat::Astc5x5,
            BlockFormat::Astc6x6,
            BlockFormat::Astc8x8,
        ] {
            assert!(!format.is_bc());
            assert_eq!(
                BlockFormat::from_unity_format(format.unity_format()),
                Some(format)
            );
            let rgba = [70, 130, 90, 61].repeat(3 * 7);
            let blocks = compress(&rgba, 3, 7, format);
            assert_eq!(blocks.len(), format.level_size(3, 7));
            assert_eq!(decode(&blocks, 3, 7, format).len(), rgba.len());
            assert_eq!(decode(&[], 3, 7, format), vec![0; rgba.len()]);
        }
    }

    #[test]
    fn multithreaded_astc_matches_single_threaded_bit_for_bit() {
        let (w, h) = (96u32, 96u32);
        let ldr: Vec<u8> = (0..w * h)
            .flat_map(|i| {
                let x = i % w;
                let y = i / w;
                [
                    ((x * 13 + y * 7) & 0xff) as u8,
                    ((x * 5 ^ y * 19) & 0xff) as u8,
                    ((x * 29 + y * 3) & 0xff) as u8,
                    if i % 5 == 0 { 96 } else { 255 },
                ]
            })
            .collect();
        for format in [
            BlockFormat::Astc4x4,
            BlockFormat::Astc5x5,
            BlockFormat::Astc6x6,
            BlockFormat::Astc8x8,
            BlockFormat::Astc10x10,
            BlockFormat::Astc12x12,
        ] {
            for quality in [0, 50, 100] {
                let enc = Encoder::new(format, quality, 0);
                let mt = enc.compress(&ldr, w, h);
                if enc.fast {
                    continue;
                }
                let mut st = vec![0u8; format.level_size(w, h)];
                let status = with_single_thread_encoder(format, enc.effort_idx, |ctx| unsafe {
                    astc_encode(
                        ctx.0.as_ptr(),
                        ldr.as_ptr().cast(),
                        false,
                        w,
                        h,
                        0,
                        false,
                        st.as_mut_ptr(),
                        st.len(),
                    )
                });
                assert_eq!(status, 0);
                assert_eq!(mt, st, "Arm ASTC {format:?} q={quality} diverged");
            }
        }

        // HDR control (multi-threaded vs single-threaded).
        let hdr: Vec<u8> = (0..w * h)
            .flat_map(|i| {
                let f = [
                    (i % w) as f32 * 0.04,
                    (i / w) as f32 * 0.03,
                    ((i % 17) as f32) * 0.2,
                    0.75f32,
                ];
                f.into_iter().flat_map(f32::to_le_bytes)
            })
            .collect();
        let format = BlockFormat::AstcHdr6x6;
        let enc = Encoder::new(format, 50, 0);
        let mt = enc.compress(&hdr, w, h);
        let half: Vec<u16> = hdr
            .chunks_exact(4)
            .map(|p| crate::texture::bcn::f32_to_f16(f32::from_le_bytes(p.try_into().unwrap())))
            .collect();
        let mut st = vec![0u8; format.level_size(w, h)];
        let status = with_single_thread_encoder(format, enc.effort_idx, |ctx| unsafe {
            astc_encode(
                ctx.0.as_ptr(),
                half.as_ptr().cast(),
                true,
                w,
                h,
                0,
                false,
                st.as_mut_ptr(),
                st.len(),
            )
        });
        assert_eq!(status, 0);
        assert_eq!(mt, st, "HDR ASTC diverged");
    }

    #[test]
    fn multithreaded_astc_edge_cases_and_contention_match_single_threaded() {
        // Non-multiple-of-footprint dimensions (97x83) across channel modes (0, 1, 2) and footprints.
        let (w, h) = (97u32, 83u32);
        let ldr: Vec<u8> = (0..w * h)
            .flat_map(|i| {
                let x = i % w;
                let y = i / w;
                [
                    ((x * 17 + y * 11) & 0xff) as u8,
                    ((x * 3 ^ y * 23) & 0xff) as u8,
                    ((x * 31 + y * 5) & 0xff) as u8,
                    ((x + y * 7) & 0xff) as u8,
                ]
            })
            .collect();
        for (format, channel) in [
            (BlockFormat::Astc4x4, 0),
            (BlockFormat::Astc5x5, 1),
            (BlockFormat::Astc6x6, 2),
            (BlockFormat::Astc8x8, 0),
            (BlockFormat::Astc10x10, 1),
            (BlockFormat::Astc12x12, 2),
        ] {
            let enc = Encoder::new(format, 50, channel);
            let mt = enc.compress(&ldr, w, h);
            let mut st = vec![0u8; format.level_size(w, h)];
            let status = with_single_thread_encoder(format, enc.effort_idx, |ctx| unsafe {
                astc_encode(
                    ctx.0.as_ptr(),
                    ldr.as_ptr().cast(),
                    false,
                    w,
                    h,
                    channel,
                    false,
                    st.as_mut_ptr(),
                    st.len(),
                )
            });
            assert_eq!(status, 0);
            assert_eq!(
                mt, st,
                "Arm ASTC {format:?} ch={channel} ({w}x{h}) diverged"
            );
        }

        // HDR edge values: NaN, +Inf, -Inf, negative finite values on non-multiple dimensions.
        let hdr: Vec<u8> = (0..w * h)
            .flat_map(|i| {
                let f = match i % 7 {
                    0 => [f32::NAN, -1.5, 0.25, 1.0],
                    1 => [f32::INFINITY, f32::NEG_INFINITY, 0.0, 0.5],
                    2 => [-10.0, 42.0, -0.0, f32::NAN],
                    _ => [
                        (i % w) as f32 * 0.05,
                        (i / w) as f32 * 0.04,
                        ((i % 13) as f32) * 0.15,
                        0.8,
                    ],
                };
                f.into_iter().flat_map(f32::to_le_bytes)
            })
            .collect();
        let hdr_format = BlockFormat::AstcHdr6x6;
        let hdr_enc = Encoder::new(hdr_format, 50, 0);
        let hdr_mt = hdr_enc.compress(&hdr, w, h);
        let half: Vec<u16> = hdr
            .chunks_exact(4)
            .map(|p| crate::texture::bcn::f32_to_f16(f32::from_le_bytes(p.try_into().unwrap())))
            .collect();
        let mut hdr_st = vec![0u8; hdr_format.level_size(w, h)];
        let status = with_single_thread_encoder(hdr_format, hdr_enc.effort_idx, |ctx| unsafe {
            astc_encode(
                ctx.0.as_ptr(),
                half.as_ptr().cast(),
                true,
                w,
                h,
                0,
                false,
                hdr_st.as_mut_ptr(),
                hdr_st.len(),
            )
        });
        assert_eq!(status, 0);
        assert_eq!(hdr_mt, hdr_st, "HDR edge-value ASTC diverged");

        // Concurrent multi-threaded callers exercising AstcMtPool contention fallback to ENCODERS_1T.
        let expected = Encoder::new(BlockFormat::Astc6x6, 50, 0).compress(&ldr, w, h);
        std::thread::scope(|s| {
            let handles: Vec<_> = (0..4)
                .map(|_| {
                    let pixels = &ldr;
                    s.spawn(move || {
                        Encoder::new(BlockFormat::Astc6x6, 50, 0).compress(pixels, w, h)
                    })
                })
                .collect();
            for handle in handles {
                assert_eq!(handle.join().unwrap(), expected);
            }
        });
    }

    #[test]
    fn multithreaded_decode_matches_single_threaded_bit_for_bit() {
        let (w, h) = (131u32, 97u32);
        let ldr: Vec<u8> = (0..w * h)
            .flat_map(|i| {
                let x = i % w;
                let y = i / w;
                [
                    ((x * 7 + y * 3) & 0xff) as u8,
                    ((x * 5 + y * 11) & 0xff) as u8,
                    ((x * 13 + y * 2) & 0xff) as u8,
                    if i % 5 == 0 { 96 } else { 255 },
                ]
            })
            .collect();
        for format in [BlockFormat::Astc4x4, BlockFormat::Astc6x6] {
            let blocks = Encoder::new(format, 50, 0).compress(&ldr, w, h);
            let mt = decode(&blocks, w, h, format);
            let mut st = vec![0u8; (w * h * 4) as usize];
            let status = with_decoder(format, |ctx| unsafe {
                astc_decode(
                    ctx.0.as_ptr(),
                    blocks.as_ptr(),
                    blocks.len(),
                    w,
                    h,
                    false,
                    st.as_mut_ptr().cast(),
                )
            });
            assert_eq!(status, 0);
            assert_eq!(mt, st, "MT decode diverged for {format:?} ({w}x{h})");
        }

        let hdr: Vec<u8> = (0..w * h)
            .flat_map(|i| {
                let f = [
                    (i % w) as f32 * 0.04,
                    (i / w) as f32 * 0.03,
                    ((i % 17) as f32) * 0.1,
                    1.0f32,
                ];
                f.into_iter().flat_map(f32::to_le_bytes)
            })
            .collect();
        let hdr_format = BlockFormat::AstcHdr4x4;
        let hdr_blocks = Encoder::new(hdr_format, 50, 0).compress(&hdr, w, h);
        let mt_f32 = decode_f32(&hdr_blocks, w, h, hdr_format);
        let mut st_f32 = vec![0.0f32; (w * h * 4) as usize];
        let status = with_decoder(hdr_format, |ctx| unsafe {
            astc_decode(
                ctx.0.as_ptr(),
                hdr_blocks.as_ptr(),
                hdr_blocks.len(),
                w,
                h,
                true,
                st_f32.as_mut_ptr().cast(),
            )
        });
        assert_eq!(status, 0);
        assert_eq!(
            mt_f32.iter().map(|v| v.to_bits()).collect::<Vec<_>>(),
            st_f32.iter().map(|v| v.to_bits()).collect::<Vec<_>>(),
            "HDR MT decode diverged"
        );
    }

    #[cfg(target_arch = "x86_64")]
    #[test]
    fn avx2_and_sse2_produce_equivalent_outputs() {
        if !use_avx2() {
            return;
        }
        let (w, h) = (96u32, 64u32);
        let ldr: Vec<u8> = (0..w * h)
            .flat_map(|i| {
                let x = i % w;
                let y = i / w;
                [
                    ((x * 11 + y * 5) & 0xff) as u8,
                    ((x * 3 + y * 13) & 0xff) as u8,
                    ((x * 7 + y * 17) & 0xff) as u8,
                    if i % 9 == 0 { 128 } else { 255 },
                ]
            })
            .collect();
        let format = BlockFormat::Astc6x6;
        let mut sse_blocks = vec![0u8; format.level_size(w, h)];
        let mut avx_blocks = vec![0u8; format.level_size(w, h)];
        unsafe {
            let sctx = unbound_astc_context(format.footprint(), false, 60.0, false, 1);
            assert!(!sctx.is_null());
            assert_eq!(
                unbound_astc_encode(
                    sctx,
                    ldr.as_ptr().cast(),
                    false,
                    w,
                    h,
                    0,
                    false,
                    sse_blocks.as_mut_ptr(),
                    sse_blocks.len(),
                ),
                0
            );
            unbound_astc_free(sctx);

            let actx = unbound_astc_avx2_context(format.footprint(), false, 60.0, false, 1);
            assert!(!actx.is_null());
            assert_eq!(
                unbound_astc_avx2_encode(
                    actx,
                    ldr.as_ptr().cast(),
                    false,
                    w,
                    h,
                    0,
                    false,
                    avx_blocks.as_mut_ptr(),
                    avx_blocks.len(),
                ),
                0
            );
            unbound_astc_avx2_free(actx);

            // Decode the same blocks with both SSE2 and AVX2 and verify bit-identical pixels.
            let mut sse_px = vec![0u8; (w * h * 4) as usize];
            let mut avx_px = vec![0u8; (w * h * 4) as usize];
            let sdctx = unbound_astc_context(format.footprint(), false, 0.0, true, 1);
            let adctx = unbound_astc_avx2_context(format.footprint(), false, 0.0, true, 1);
            assert_eq!(
                unbound_astc_decode(
                    sdctx,
                    avx_blocks.as_ptr(),
                    avx_blocks.len(),
                    w,
                    h,
                    false,
                    sse_px.as_mut_ptr().cast(),
                ),
                0
            );
            assert_eq!(
                unbound_astc_avx2_decode(
                    adctx,
                    avx_blocks.as_ptr(),
                    avx_blocks.len(),
                    w,
                    h,
                    false,
                    avx_px.as_mut_ptr().cast(),
                ),
                0
            );
            unbound_astc_free(sdctx);
            unbound_astc_avx2_free(adctx);
            assert_eq!(sse_px, avx_px, "AVX2 and SSE2 decoders diverged");
            // Verify AVX2 encoded blocks match SSE2 encoded blocks bit-for-bit or within tiny error.
            let mut sse_from_sse = vec![0u8; (w * h * 4) as usize];
            let sdctx2 = unbound_astc_context(format.footprint(), false, 0.0, true, 1);
            assert_eq!(
                unbound_astc_decode(
                    sdctx2,
                    sse_blocks.as_ptr(),
                    sse_blocks.len(),
                    w,
                    h,
                    false,
                    sse_from_sse.as_mut_ptr().cast(),
                ),
                0
            );
            unbound_astc_free(sdctx2);
            let mean_abs: f64 = sse_from_sse
                .iter()
                .zip(&avx_px)
                .map(|(&a, &b)| (a as i32 - b as i32).abs() as f64)
                .sum::<f64>()
                / sse_from_sse.len() as f64;
            assert!(
                mean_abs < 1.0,
                "AVX2 vs SSE2 encoded output differed too much: mean_abs={mean_abs}"
            );
        }
    }
}
