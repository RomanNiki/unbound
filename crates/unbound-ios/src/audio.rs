//! iOS CoreAudio (`AudioToolbox` `AudioQueue`) [`DeviceOpener`] backend and C-ABI audio exports
//! backed by the unified `f32` `unbound-audio` engine (`unbound_mobile_runtime::audio`).

use std::path::PathBuf;
#[cfg(target_os = "ios")]
use std::sync::Arc;

use unbound_mobile_runtime::audio::{self as shared_audio, AudioPlatformHooks};
pub use unbound_mobile_runtime::audio::{
    AudioCallback, AudioClipInfo, AudioFilterDescriptor, AudioFramePacket, AudioSourceCommand,
    AudioSourcePacket, AudioSourceState, AudioStatus, Vec3, handle_audio_call,
};

fn find_packed_audio_file(guid: &str) -> Option<PathBuf> {
    let base = crate::resources::bundle_data_dir();
    let audio_dir = base.join("unbound/audio");
    let lower = guid.to_ascii_lowercase();
    for ext in ["wav", "ogg", "mp3", "flac", "aif", "aiff"] {
        let candidate = audio_dir.join(format!("{lower}.{ext}"));
        if candidate.is_file() {
            return Some(candidate);
        }
    }
    None
}

/// Registers iOS clip lookup & logging hooks with the shared mobile audio engine.
pub fn register_platform_hooks() {
    shared_audio::set_platform_hooks(AudioPlatformHooks {
        resolve_project_clip: find_packed_audio_file,
        log_error: crate::ios_log_error,
        platform_tag: "iOS",
    });
}

#[cfg(target_os = "ios")]
mod audio_queue {
    use anyhow::{Result, bail};
    use std::cell::UnsafeCell;
    use std::ffi::c_void;
    use std::sync::atomic::{AtomicBool, Ordering};
    use unbound_mobile_runtime::audio::{
        AudioDevice, DEFAULT_DSP_BUFFER_SIZE, DEFAULT_SAMPLE_RATE, DeviceOpener, RenderFn,
    };

    const AUDIO_FORMAT_LINEAR_PCM: u32 = 0x6C70_636D; // 'lpcm'
    const AUDIO_FORMAT_FLAG_IS_FLOAT: u32 = 1 << 0;
    const AUDIO_FORMAT_FLAG_IS_PACKED: u32 = 1 << 3;
    const BUFFER_COUNT: usize = 3;
    const CHANNELS: u32 = 2;

    #[repr(C)]
    #[derive(Clone, Copy)]
    struct AudioStreamBasicDescription {
        m_sample_rate: f64,
        m_format_id: u32,
        m_format_flags: u32,
        m_bytes_per_packet: u32,
        m_frames_per_packet: u32,
        m_bytes_per_frame: u32,
        m_channels_per_frame: u32,
        m_bits_per_channel: u32,
        m_reserved: u32,
    }

    #[repr(C)]
    struct AudioQueueBuffer {
        m_audio_data_bytes_capacity: u32,
        m_audio_data: *mut c_void,
        m_audio_data_byte_size: u32,
        m_user_data: *mut c_void,
        m_packet_description_capacity: u32,
        m_packet_descriptions: *mut c_void,
        m_packet_description_count: u32,
    }

    type AudioQueueRef = *mut c_void;
    type AudioQueueOutputCallback =
        unsafe extern "C" fn(*mut c_void, AudioQueueRef, *mut AudioQueueBuffer);

    #[link(name = "AudioToolbox", kind = "framework")]
    unsafe extern "C" {
        fn AudioQueueNewOutput(
            in_format: *const AudioStreamBasicDescription,
            in_callback_proc: AudioQueueOutputCallback,
            in_user_data: *mut c_void,
            in_callback_run_loop: *mut c_void,
            in_callback_run_loop_mode: *mut c_void,
            in_flags: u32,
            out_aq: *mut AudioQueueRef,
        ) -> i32;
        fn AudioQueueAllocateBuffer(
            in_aq: AudioQueueRef,
            in_buffer_byte_size: u32,
            out_buffer: *mut *mut AudioQueueBuffer,
        ) -> i32;
        fn AudioQueueEnqueueBuffer(
            in_aq: AudioQueueRef,
            in_buffer: *mut AudioQueueBuffer,
            in_num_packet_descs: u32,
            in_packet_descs: *const c_void,
        ) -> i32;
        fn AudioQueueStart(in_aq: AudioQueueRef, in_start_time: *const c_void) -> i32;
        fn AudioQueuePause(in_aq: AudioQueueRef) -> i32;
        fn AudioQueueStop(in_aq: AudioQueueRef, in_immediate: u8) -> i32;
        fn AudioQueueDispose(in_aq: AudioQueueRef, in_immediate: u8) -> i32;
    }

    struct CallbackState {
        // Accessed exclusively on AudioQueue's serialized output callback thread until
        // `AudioQueueDispose(queue, 1)` synchronously completes in `AudioQueueDevice::drop`.
        render: UnsafeCell<RenderFn>,
        running: AtomicBool,
    }

    unsafe impl Send for CallbackState {}
    unsafe impl Sync for CallbackState {}

    unsafe extern "C" fn output_callback(
        user_data: *mut c_void,
        queue: AudioQueueRef,
        buffer: *mut AudioQueueBuffer,
    ) {
        if user_data.is_null() || queue.is_null() || buffer.is_null() {
            return;
        }
        let state = unsafe { &*user_data.cast::<CallbackState>() };
        if !state.running.load(Ordering::Acquire) {
            return;
        }
        let buf = unsafe { &mut *buffer };
        if buf.m_audio_data.is_null() {
            return;
        }
        let capacity_bytes = buf.m_audio_data_bytes_capacity as usize;
        let sample_count = capacity_bytes / std::mem::size_of::<f32>();
        let frame_count = sample_count / (CHANNELS as usize);
        let used_samples = frame_count * (CHANNELS as usize);
        if used_samples == 0 {
            return;
        }
        let out =
            unsafe { std::slice::from_raw_parts_mut(buf.m_audio_data.cast::<f32>(), used_samples) };
        let render = unsafe { &mut *state.render.get() };
        render(out, CHANNELS as usize);
        buf.m_audio_data_byte_size = (used_samples * std::mem::size_of::<f32>()) as u32;
        unsafe {
            let _ = AudioQueueEnqueueBuffer(queue, buffer, 0, std::ptr::null());
        }
    }

    pub struct AudioQueueOpener;

    struct AudioQueueDevice {
        queue: AudioQueueRef,
        state: *mut CallbackState,
        sample_rate: u32,
        channels: usize,
        paused: bool,
    }

    // SAFETY: `AudioQueueRef` is thread-safe per Apple AudioToolbox documentation and `state` is
    // freed only after `AudioQueueDispose(queue, 1)` synchronously drains all callbacks.
    unsafe impl Send for AudioQueueDevice {}

    impl AudioDevice for AudioQueueDevice {
        fn sample_rate(&self) -> u32 {
            self.sample_rate
        }

        fn channels(&self) -> usize {
            self.channels
        }

        fn name(&self) -> String {
            "iOS CoreAudio AudioQueue".to_string()
        }

        fn pause(&mut self) {
            if !self.queue.is_null() && !self.paused {
                let rc = unsafe { AudioQueuePause(self.queue) };
                if rc == 0 {
                    self.paused = true;
                }
            }
        }

        fn resume(&mut self) -> bool {
            if self.queue.is_null() {
                return false;
            }
            if !self.paused {
                return true;
            }
            let ok = unsafe { AudioQueueStart(self.queue, std::ptr::null()) == 0 };
            if ok {
                self.paused = false;
            }
            ok
        }
    }

    impl Drop for AudioQueueDevice {
        fn drop(&mut self) {
            if !self.state.is_null() {
                unsafe {
                    (*self.state).running.store(false, Ordering::Release);
                }
            }
            if !self.queue.is_null() {
                unsafe {
                    let _ = AudioQueueStop(self.queue, 1);
                    let _ = AudioQueueDispose(self.queue, 1);
                }
                self.queue = std::ptr::null_mut();
            }
            if !self.state.is_null() {
                let _ = unsafe { Box::from_raw(self.state) };
                self.state = std::ptr::null_mut();
            }
        }
    }

    impl DeviceOpener for AudioQueueOpener {
        fn open(
            &self,
            sample_rate: Option<u32>,
            buffer_size: u32,
            render: RenderFn,
        ) -> Result<Box<dyn AudioDevice>> {
            let sample_rate = sample_rate.unwrap_or(DEFAULT_SAMPLE_RATE).max(8000);
            let buffer_frames = if buffer_size > 0 {
                buffer_size
            } else {
                DEFAULT_DSP_BUFFER_SIZE
            };
            let bytes_per_frame = CHANNELS * std::mem::size_of::<f32>() as u32;
            let asbd = AudioStreamBasicDescription {
                m_sample_rate: f64::from(sample_rate),
                m_format_id: AUDIO_FORMAT_LINEAR_PCM,
                m_format_flags: AUDIO_FORMAT_FLAG_IS_FLOAT | AUDIO_FORMAT_FLAG_IS_PACKED,
                m_bytes_per_packet: bytes_per_frame,
                m_frames_per_packet: 1,
                m_bytes_per_frame: bytes_per_frame,
                m_channels_per_frame: CHANNELS,
                m_bits_per_channel: 32,
                m_reserved: 0,
            };

            let state_ptr = Box::into_raw(Box::new(CallbackState {
                render: UnsafeCell::new(render),
                running: AtomicBool::new(true),
            }));

            let mut queue: AudioQueueRef = std::ptr::null_mut();
            let status = unsafe {
                AudioQueueNewOutput(
                    &asbd,
                    output_callback,
                    state_ptr.cast(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    0,
                    &mut queue,
                )
            };
            if status != 0 || queue.is_null() {
                let _ = unsafe { Box::from_raw(state_ptr) };
                bail!("AudioQueueNewOutput failed (OSStatus={status})");
            }

            let buffer_bytes = buffer_frames * bytes_per_frame;
            for _ in 0..BUFFER_COUNT {
                let mut buf: *mut AudioQueueBuffer = std::ptr::null_mut();
                let alloc_status =
                    unsafe { AudioQueueAllocateBuffer(queue, buffer_bytes, &mut buf) };
                if alloc_status != 0 || buf.is_null() {
                    unsafe {
                        (*state_ptr).running.store(false, Ordering::Release);
                        let _ = AudioQueueDispose(queue, 1);
                        let _ = Box::from_raw(state_ptr);
                    }
                    bail!("AudioQueueAllocateBuffer failed (OSStatus={alloc_status})");
                }
                unsafe {
                    let b = &mut *buf;
                    if !b.m_audio_data.is_null() {
                        std::ptr::write_bytes(
                            b.m_audio_data.cast::<u8>(),
                            0,
                            buffer_bytes as usize,
                        );
                    }
                    b.m_audio_data_byte_size = buffer_bytes;
                    let enq_status = AudioQueueEnqueueBuffer(queue, buf, 0, std::ptr::null());
                    if enq_status != 0 {
                        (*state_ptr).running.store(false, Ordering::Release);
                        let _ = AudioQueueDispose(queue, 1);
                        let _ = Box::from_raw(state_ptr);
                        bail!("AudioQueueEnqueueBuffer failed (OSStatus={enq_status})");
                    }
                }
            }

            let start_status = unsafe { AudioQueueStart(queue, std::ptr::null()) };
            if start_status != 0 {
                unsafe {
                    (*state_ptr).running.store(false, Ordering::Release);
                    let _ = AudioQueueDispose(queue, 1);
                    let _ = Box::from_raw(state_ptr);
                }
                bail!("AudioQueueStart failed (OSStatus={start_status})");
            }

            Ok(Box::new(AudioQueueDevice {
                queue,
                state: state_ptr,
                sample_rate,
                channels: CHANNELS as usize,
                paused: false,
            }))
        }
    }
}

/// Initializes the real-time iOS `AudioQueue` `DeviceOpener` on the unified `f32` engine
/// (idempotent).
pub fn init_device() {
    register_platform_hooks();
    #[cfg(target_os = "ios")]
    {
        if shared_audio::init_device_with_opener(Arc::new(audio_queue::AudioQueueOpener)) {
            let cfg = shared_audio::engine().configuration();
            crate::ios_log_info(&format!(
                "Unbound iOS: unified f32 AudioQueue output active ({} Hz, {} ch, {} frames)",
                cfg.sample_rate,
                shared_audio::engine().device_channels(),
                cfg.dsp_buffer_size,
            ));
        } else {
            crate::ios_log_error(
                "Unbound iOS: AudioQueue unavailable; unified f32 mixer running on virtual audio clock",
            );
        }
    }
}

/// Pauses the iOS `AudioQueue` output stream (called on background / audio interruption).
pub fn pause_device() {
    shared_audio::pause_device();
}

/// Resumes the iOS `AudioQueue` output stream, recreating it if interrupted/disposed.
pub fn resume_device() {
    let _ = shared_audio::resume_device();
}

/// Stops and disposes the iOS `AudioQueue` output stream on application shutdown.
pub fn shutdown_device() {
    shared_audio::shutdown_device();
}

// ============================================================================
// C ABI exports matching `managed/UnityEngine/Audio/AudioProtocol.cs`
// ============================================================================

#[unsafe(no_mangle)]
pub extern "C" fn unbound_ios_audio_set_paused(paused: i32) {
    if paused != 0 {
        pause_device();
    } else {
        resume_device();
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_import_clip(
    handle: u64,
    guid: *const u8,
    guid_len: i32,
    out_info: *mut AudioClipInfo,
) -> i32 {
    register_platform_hooks();
    unsafe { shared_audio::ffi_import_clip(handle, guid, guid_len, out_info) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_decode_clip(
    handle: u64,
    data: *const u8,
    len: i32,
    audio_type: i32,
    header_only: i32,
    out_info: *mut AudioClipInfo,
) -> i32 {
    register_platform_hooks();
    unsafe { shared_audio::ffi_decode_clip(handle, data, len, audio_type, header_only, out_info) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_create_clip(
    handle: u64,
    frames: i32,
    channels: i32,
    frequency: i32,
    stream: i32,
) {
    shared_audio::ffi_create_clip(handle, frames, channels, frequency, stream);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_clip_data(
    handle: u64,
    offset_frames: i32,
    data: *mut f32,
    len: i32,
    write: i32,
) -> i32 {
    unsafe { shared_audio::ffi_clip_data(handle, offset_frames, data, len, write) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_release_clip(handle: u64) {
    shared_audio::ffi_release_clip(handle);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_update_source(
    handle: u64,
    packet: *const AudioSourcePacket,
) -> i32 {
    unsafe { shared_audio::ffi_update_source(handle, packet) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_source_command(
    handle: u64,
    cmd: *const AudioSourceCommand,
) -> i32 {
    unsafe { shared_audio::ffi_source_command(handle, cmd) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_source_state(
    handle: u64,
    out_state: *mut AudioSourceState,
) {
    unsafe { shared_audio::ffi_source_state(handle, out_state) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_release_source(handle: u64) {
    shared_audio::ffi_release_source(handle);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_update_group(handle: u64, gain: f32, pitch: f32) {
    shared_audio::ffi_update_group(handle, gain, pitch);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_frame(
    packet: *const AudioFramePacket,
    out_status: *mut AudioStatus,
) {
    unsafe { shared_audio::ffi_frame(packet, out_status) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_dsp_time() -> f64 {
    shared_audio::ffi_dsp_time()
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_advance(real_delta: f64) {
    shared_audio::ffi_advance(real_delta);
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_output_data(
    handle: u64,
    channel: i32,
    data: *mut f32,
    len: i32,
    window: i32,
) -> i32 {
    unsafe { shared_audio::ffi_output_data(handle, channel, data, len, window) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_ios_audio_set_callback(cb: Option<AudioCallback>) {
    shared_audio::ffi_set_callback(cb);
}
