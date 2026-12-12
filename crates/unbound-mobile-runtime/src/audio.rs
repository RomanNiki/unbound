//! Unified mobile audio runtime backed by the shared desktop `f32` [`unbound_audio::Engine`],
//! Symphonia + FSB5 clip decoding, lazy clip hydration, and C-ABI / JSON-RPC forwarding.
//!
//! Hardware output is provided via [`unbound_audio::DeviceOpener`]: Android registers `AAudio`
//! (`crates/unbound-android/src/audio.rs`) and iOS registers CoreAudio `AudioQueue`
//! (`crates/unbound-ios/src/audio.rs`). Both drive the full lock-free `f32` mixer with DSP
//! filters, reverb zones, windowed FFT `GetSpectrumData`, spatial rolloff curves, voice
//! virtualization, and `OnAudioFilterRead` callbacks.

use std::collections::HashMap;
use std::io::Cursor;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex, OnceLock};

use anyhow::{Context, Result, anyhow, bail};
use serde::Deserialize;
use serde_json::json;
use symphonia::core::{
    codecs::audio::AudioDecoderOptions,
    errors::Error as SymphoniaError,
    formats::{FormatOptions, TrackType, probe::Hint},
    io::MediaSourceStream,
    meta::MetadataOptions,
};

pub use unbound_audio::Vector3 as Vec3;
pub use unbound_audio::protocol::{
    AudioClipInfo, AudioFilterDescriptor, AudioFramePacket, AudioSourceCommand, AudioSourcePacket,
    AudioSourceState, AudioStatus, Callback as AudioCallback, command, frame_flags, source_flags,
    voice_state,
};
pub use unbound_audio::{AudioDevice, DeviceOpener, Engine, ProjectAudioSettings, RenderFn};

pub const DEFAULT_SAMPLE_RATE: u32 = 48_000;
pub const DEFAULT_DSP_BUFFER_SIZE: u32 = 1024;

/// Platform-specific hooks registered by `unbound-android` / `unbound-ios`.
#[derive(Clone, Copy)]
pub struct AudioPlatformHooks {
    pub resolve_project_clip: fn(&str) -> Option<PathBuf>,
    pub log_error: fn(&str),
    pub platform_tag: &'static str,
}

fn default_resolve_clip(_guid: &str) -> Option<PathBuf> {
    None
}

fn default_log_error(msg: &str) {
    eprintln!("[Unbound] {msg}");
}

fn platform_hooks() -> &'static Mutex<AudioPlatformHooks> {
    static HOOKS: OnceLock<Mutex<AudioPlatformHooks>> = OnceLock::new();
    HOOKS.get_or_init(|| {
        Mutex::new(AudioPlatformHooks {
            resolve_project_clip: default_resolve_clip,
            log_error: default_log_error,
            platform_tag: "mobile",
        })
    })
}

/// Installs platform-specific audio clip resolution and error logging hooks.
pub fn set_platform_hooks(hooks: AudioPlatformHooks) {
    let mut slot = platform_hooks()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    *slot = hooks;
}

fn current_hooks() -> AudioPlatformHooks {
    platform_hooks()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
        .to_owned()
}

#[derive(Debug, Clone)]
enum LazyClipSource {
    Fsb5 { bytes: Arc<[u8]>, subsound: usize },
    AssetGuid(String),
}

struct DecodedClip {
    frames: usize,
    channels: usize,
    frequency: u32,
    samples: Vec<f32>,
    lazy_source: Option<LazyClipSource>,
}

struct MobileAudioRuntime {
    engine: Engine,
    lazy_sources: Mutex<HashMap<u64, LazyClipSource>>,
    source_clips: Mutex<HashMap<u64, u64>>,
}

impl MobileAudioRuntime {
    fn new() -> Self {
        Self {
            engine: Engine::new(ProjectAudioSettings::default(), false),
            lazy_sources: Mutex::new(HashMap::new()),
            source_clips: Mutex::new(HashMap::new()),
        }
    }
}

fn runtime() -> &'static MobileAudioRuntime {
    static RUNTIME: OnceLock<MobileAudioRuntime> = OnceLock::new();
    RUNTIME.get_or_init(MobileAudioRuntime::new)
}

/// Returns a reference to the shared mobile [`unbound_audio::Engine`].
pub fn engine() -> &'static Engine {
    &runtime().engine
}

/// Installs the platform [`DeviceOpener`] (`AAudio` on Android, `AudioQueue` on iOS) and opens
/// the hardware output stream on the shared `f32` [`Engine`]. Returns `true` if a live hardware
/// device is active.
pub fn init_device_with_opener(opener: Arc<dyn DeviceOpener>) -> bool {
    unbound_audio::set_device_opener(opener);
    runtime().engine.open_device_if_needed()
}

/// Returns whether a hardware audio output stream is currently active.
pub fn has_device() -> bool {
    runtime().engine.has_device()
}

/// Pauses hardware output (called when Android/iOS backgrounds or interrupts the app).
pub fn pause_device() {
    runtime().engine.pause_device();
}

/// Resumes (or reopens if disconnected) hardware output.
pub fn resume_device() -> bool {
    runtime().engine.resume_device()
}

/// Stops and closes hardware output on application shutdown.
pub fn shutdown_device() {
    runtime().engine.shutdown_device();
}

// ============================================================================
// Clip decoding: Symphonia (WAV/OGG/MP3/FLAC/AIFF) + AssetBundle FSB5 -> f32
// ============================================================================

fn decode_with_symphonia(bytes: Vec<u8>, ext_hint: Option<&str>) -> Result<DecodedClip> {
    let mss = MediaSourceStream::new(Box::new(Cursor::new(bytes)), Default::default());
    let mut hint = Hint::new();
    if let Some(ext) = ext_hint {
        hint.with_extension(ext);
    }
    let mut format = symphonia::default::get_probe()
        .probe(
            &hint,
            mss,
            FormatOptions::default(),
            MetadataOptions::default(),
        )
        .map_err(|e| anyhow!("probing audio container: {e}"))?;
    let track = format
        .default_track(TrackType::Audio)
        .ok_or_else(|| anyhow!("no audio track found"))?;
    let track_id = track.id;
    let codec_params = track
        .codec_params
        .as_ref()
        .and_then(|cp| cp.audio())
        .ok_or_else(|| anyhow!("audio track missing codec parameters"))?
        .clone();
    let mut sample_rate = codec_params.sample_rate;
    let mut channels = codec_params.channels.as_ref().map(|c| c.count());
    let mut decoder = symphonia::default::get_codecs()
        .make_audio_decoder(&codec_params, &AudioDecoderOptions::default())
        .map_err(|e| anyhow!("creating audio decoder: {e}"))?;

    let mut samples: Vec<f32> = Vec::new();
    let mut chunk: Vec<f32> = Vec::new();
    loop {
        let packet = match format.next_packet() {
            Ok(Some(p)) => p,
            Ok(None) => break,
            Err(SymphoniaError::ResetRequired) => {
                decoder.reset();
                continue;
            }
            Err(SymphoniaError::IoError(ref e))
                if e.kind() == std::io::ErrorKind::UnexpectedEof =>
            {
                break;
            }
            Err(err) => return Err(anyhow!("reading audio packet: {err}")),
        };
        if packet.track_id != track_id {
            continue;
        }
        let decoded = match decoder.decode(&packet) {
            Ok(buf) => buf,
            Err(SymphoniaError::DecodeError(_)) => continue,
            Err(err) => return Err(anyhow!("decoding audio packet: {err}")),
        };
        let spec = decoded.spec();
        channels.get_or_insert(spec.channels().count());
        sample_rate.get_or_insert(spec.rate());
        decoded.copy_to_vec_interleaved(&mut chunk);
        samples.extend_from_slice(&chunk);
    }
    let (Some(channels), Some(sample_rate)) = (channels, sample_rate) else {
        bail!("decoded audio clip missing channels or sample rate");
    };
    if channels == 0 {
        bail!("decoded audio clip has zero channels");
    }
    let frames = samples.len() / channels;
    samples.truncate(frames * channels);
    Ok(DecodedClip {
        frames,
        channels,
        frequency: sample_rate,
        samples,
        lazy_source: None,
    })
}

fn parse_bundle_clip_key(key: &str) -> Result<(u64, &str, usize, usize, usize)> {
    let stripped = key
        .strip_prefix("bundle:")
        .context("not a bundle audio clip key")?;
    let without_tag = stripped.strip_suffix("#ambisonic").unwrap_or(stripped);
    let (id_str, rest) = without_tag
        .split_once('/')
        .context("malformed bundle audio key (missing '/')")?;
    let bundle_id: u64 = id_str.parse().context("invalid bundle id in audio key")?;
    let (rest, subsound_str) = rest
        .rsplit_once(':')
        .context("malformed bundle audio key (missing subsound)")?;
    let (rest, size_str) = rest
        .rsplit_once(':')
        .context("malformed bundle audio key (missing size)")?;
    let (stream_name, offset_str) = rest
        .rsplit_once(':')
        .context("malformed bundle audio key (missing offset)")?;
    let offset: usize = offset_str.parse().context("invalid stream offset")?;
    let size: usize = size_str.parse().context("invalid stream size")?;
    let subsound: usize = subsound_str.parse().context("invalid subsound index")?;
    Ok((bundle_id, stream_name, offset, size, subsound))
}

fn probe_bundle_clip(key: &str) -> Result<DecodedClip> {
    let (bundle_id, stream_name, offset, size, subsound) = parse_bundle_clip_key(key)?;
    let fsb_bytes = crate::bundles::read_stream_slice(bundle_id, stream_name, offset, size)?;
    let sound = unbound_bundle::fsb5::parse(&fsb_bytes, subsound)
        .with_context(|| format!("probing FSB5 clip from {stream_name}@{offset}+{size}"))?;
    Ok(DecodedClip {
        frames: sound.frames,
        channels: sound.channels,
        frequency: sound.rate,
        samples: Vec::new(),
        lazy_source: Some(LazyClipSource::Fsb5 {
            bytes: Arc::from(fsb_bytes),
            subsound,
        }),
    })
}

static LOGGED_FIRST_DECODE: AtomicBool = AtomicBool::new(false);
static LOGGED_FIRST_PLAY: AtomicBool = AtomicBool::new(false);

fn decode_fsb5_bytes(fsb_bytes: &[u8], subsound: usize) -> Result<DecodedClip> {
    let decoded = unbound_bundle::fsb5::decode(fsb_bytes, subsound)
        .with_context(|| format!("decoding FSB5 subsound {subsound}"))?;
    let frames = if decoded.channels > 0 {
        decoded.samples.len() / decoded.channels
    } else {
        0
    };
    if !LOGGED_FIRST_DECODE.swap(true, Ordering::Relaxed) {
        let tag = current_hooks().platform_tag;
        eprintln!(
            "[Unbound] Decoded first {tag} f32 audio clip (FSB5): frames={frames} ch={} rate={} Hz",
            decoded.channels, decoded.rate
        );
    }
    Ok(DecodedClip {
        frames,
        channels: decoded.channels,
        frequency: decoded.rate,
        samples: decoded.samples,
        lazy_source: None,
    })
}

fn decode_project_clip_by_guid(guid: &str) -> Result<DecodedClip> {
    let hooks = current_hooks();
    let path = (hooks.resolve_project_clip)(guid).with_context(|| {
        format!(
            "audio asset guid '{guid}' not found in {} pack",
            hooks.platform_tag
        )
    })?;
    let ext = Path::new(&path)
        .extension()
        .and_then(|e| e.to_str())
        .map(|s| s.to_ascii_lowercase());
    let bytes = std::fs::read(&path)
        .with_context(|| format!("reading packed audio file {}", path.display()))?;
    let mut clip = decode_with_symphonia(bytes, ext.as_deref())?;
    if !LOGGED_FIRST_DECODE.swap(true, Ordering::Relaxed) {
        eprintln!(
            "[Unbound] Decoded first {} f32 audio clip (project): frames={} ch={} rate={} Hz",
            hooks.platform_tag, clip.frames, clip.channels, clip.frequency
        );
    }
    clip.lazy_source = Some(LazyClipSource::AssetGuid(guid.to_string()));
    Ok(clip)
}

fn ensure_clip_decoded(handle: u64) -> bool {
    if handle == 0 {
        return false;
    }
    let rt = runtime();
    if rt.engine.clip_backing_if_unloaded(handle).is_none() {
        return true;
    }
    let source = rt
        .lazy_sources
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .get(&handle)
        .cloned();
    let Some(source) = source else {
        return true;
    };
    let decoded = match &source {
        LazyClipSource::Fsb5 { bytes, subsound } => decode_fsb5_bytes(bytes, *subsound),
        LazyClipSource::AssetGuid(guid) => decode_project_clip_by_guid(guid),
    };
    match decoded {
        Ok(clip) => {
            let pcm = unbound_audio::mixer::prepare_clip_pcm(clip.samples);
            let (installed, displaced) = rt.engine.set_clip_pcm(handle, pcm);
            drop(displaced);
            installed
        }
        Err(err) => {
            (current_hooks().log_error)(&format!(
                "lazy audio decode for clip {handle} failed: {err:#}"
            ));
            rt.lazy_sources
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .remove(&handle);
            false
        }
    }
}

fn hint_for_unity_audio_type(audio_type: i32) -> Option<&'static str> {
    match audio_type {
        2 => Some("aiff"),
        13 => Some("mp3"),
        14 => Some("ogg"),
        20 => Some("wav"),
        _ => None,
    }
}

// ============================================================================
// JSON RPC handlers (`audio-*`, matching desktop `unbound-runtime::state`)
// ============================================================================

pub fn handle_audio_call(method: &str, request: &str) -> Option<Result<String>> {
    let eng = &runtime().engine;
    match method {
        "audio-settings" => Some(Ok(json!({
            "project": eng.settings,
            "configuration": eng.configuration(),
            "device": eng.has_device(),
            "driverCapabilities": unbound_audio::driver_capabilities(eng.device_channels()),
            "activeSpeakerMode": eng.active_speaker_mode(),
        })
        .to_string())),
        "audio-mixer-group" => Some(
            serde_json::from_str::<unbound_audio::effects::GroupSpec>(request)
                .map_err(anyhow::Error::from)
                .and_then(|group| {
                    eng.configure_group(group)?;
                    Ok("{}".to_string())
                }),
        ),
        "audio-load-clip" => {
            let ok = serde_json::from_str::<serde_json::Value>(request)
                .ok()
                .and_then(|v| v.get("handle").and_then(|x| x.as_u64()))
                .map_or(true, ensure_clip_decoded);
            Some(Ok(json!({ "ok": ok }).to_string()))
        }
        "audio-unload-clip" => {
            let unloaded = serde_json::from_str::<serde_json::Value>(request)
                .ok()
                .and_then(|v| v.get("handle").and_then(|x| x.as_u64()))
                .is_some_and(|h| {
                    let (unloaded, freed) = eng.unload_clip_samples(h);
                    drop(freed);
                    unloaded
                });
            Some(Ok(json!({ "unloaded": unloaded }).to_string()))
        }
        "audio-reset" => {
            #[derive(Deserialize)]
            #[serde(rename_all = "camelCase")]
            struct Request {
                #[serde(flatten)]
                configuration: unbound_audio::AudioConfiguration,
                #[serde(default)]
                finish_capture_buffer: bool,
            }
            Some(
                serde_json::from_str::<Request>(request)
                    .map_err(anyhow::Error::from)
                    .map(|r| {
                        let ok =
                            eng.reset_with_capture_tail(r.configuration, r.finish_capture_buffer);
                        json!({ "ok": ok }).to_string()
                    }),
            )
        }
        "audio-renderer-start" => Some(Ok(json!(eng.capture_start()).to_string())),
        "audio-renderer-stop" => Some(Ok(json!(eng.capture_stop()).to_string())),
        "audio-renderer-count" => Some(
            serde_json::from_str::<f32>(request)
                .map_err(anyhow::Error::from)
                .map(|dt| json!(eng.capture_sample_count(dt)).to_string()),
        ),
        "audio-renderer-render" => {
            #[derive(Deserialize)]
            struct Request {
                length: usize,
                sinks: Vec<unbound_audio::capture::SinkRequest>,
                #[serde(rename = "deltaTime")]
                delta_time: f32,
            }
            Some(
                serde_json::from_str::<Request>(request)
                    .map_err(anyhow::Error::from)
                    .and_then(|r| {
                        let out = eng.capture_render(r.length, r.sinks, r.delta_time)?;
                        Ok(serde_json::to_string(&out)?)
                    }),
            )
        }
        _ => None,
    }
}

// ============================================================================
// Shared C-ABI audio operation implementations (wrapped by Android & iOS exports)
// ============================================================================

/// # Safety
/// `guid` must point to `guid_len` UTF-8 bytes and `out_info` must be a valid writable pointer.
pub unsafe fn ffi_import_clip(
    handle: u64,
    guid: *const u8,
    guid_len: i32,
    out_info: *mut AudioClipInfo,
) -> i32 {
    if handle == 0 || guid.is_null() || guid_len <= 0 || out_info.is_null() {
        return -1;
    }
    let key =
        match std::str::from_utf8(unsafe { std::slice::from_raw_parts(guid, guid_len as usize) }) {
            Ok(s) => s,
            Err(_) => return -1,
        };
    let ambisonic = key.ends_with("#ambisonic");
    let clean_key = key.strip_suffix("#ambisonic").unwrap_or(key);
    let decoded = if clean_key.starts_with("bundle:") {
        probe_bundle_clip(key)
    } else {
        decode_project_clip_by_guid(&clean_key.to_ascii_lowercase())
    };
    match decoded {
        Ok(decoded) => {
            let info = AudioClipInfo {
                frames: decoded.frames.min(i32::MAX as usize) as i32,
                channels: decoded.channels.min(i32::MAX as usize) as i32,
                frequency: decoded.frequency.min(i32::MAX as u32) as i32,
                load_type: 0,
                preload: 1,
                load_in_background: 0,
                ambisonic: i32::from(ambisonic),
                compression_format: 0,
                is_tracker: 0,
            };
            let rt = runtime();
            let mut clip = unbound_audio::Clip::unloaded(
                decoded.channels.max(1),
                decoded.frequency.max(1),
                decoded.frames,
            );
            clip.ambisonic = ambisonic;
            if let Some(lazy) = decoded.lazy_source {
                rt.lazy_sources
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .insert(handle, lazy);
                rt.engine
                    .add_backed_clip(handle, clip, clean_key.to_string());
                if !decoded.samples.is_empty() {
                    let pcm = unbound_audio::mixer::prepare_clip_pcm(decoded.samples);
                    let (_, displaced) = rt.engine.set_clip_pcm(handle, pcm);
                    drop(displaced);
                }
            } else {
                let pcm = unbound_audio::mixer::prepare_clip_pcm(decoded.samples);
                rt.engine.add_clip_pcm(handle, clip, pcm);
            }
            unsafe {
                *out_info = info;
            }
            0
        }
        Err(err) => {
            (current_hooks().log_error)(&format!("audio_import_clip('{key}') failed: {err:#}"));
            -1
        }
    }
}

/// # Safety
/// `data` must point to `len` readable bytes and `out_info` must be a valid writable pointer.
pub unsafe fn ffi_decode_clip(
    handle: u64,
    data: *const u8,
    len: i32,
    audio_type: i32,
    header_only: i32,
    out_info: *mut AudioClipInfo,
) -> i32 {
    if handle == 0 || data.is_null() || len <= 0 || out_info.is_null() {
        return -1;
    }
    let slice = unsafe { std::slice::from_raw_parts(data, len as usize) };
    let decoded = if slice.len() >= 4 && &slice[..4] == b"FSB5" {
        if header_only != 0 {
            unbound_bundle::fsb5::parse(slice, 0).map(|s| DecodedClip {
                frames: s.frames,
                channels: s.channels,
                frequency: s.rate,
                samples: Vec::new(),
                lazy_source: None,
            })
        } else {
            decode_fsb5_bytes(slice, 0)
        }
    } else {
        decode_with_symphonia(slice.to_vec(), hint_for_unity_audio_type(audio_type))
    };
    match decoded {
        Ok(decoded) => {
            let info = AudioClipInfo {
                frames: decoded.frames.min(i32::MAX as usize) as i32,
                channels: decoded.channels.min(i32::MAX as usize) as i32,
                frequency: decoded.frequency.min(i32::MAX as u32) as i32,
                load_type: 0,
                preload: 1,
                load_in_background: 0,
                ambisonic: 0,
                compression_format: 0,
                is_tracker: 0,
            };
            if header_only == 0 {
                let clip = unbound_audio::Clip::unloaded(
                    decoded.channels.max(1),
                    decoded.frequency.max(1),
                    decoded.frames,
                );
                let pcm = unbound_audio::mixer::prepare_clip_pcm(decoded.samples);
                let rt = runtime();
                rt.lazy_sources
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .remove(&handle);
                rt.engine.add_clip_pcm(handle, clip, pcm);
            }
            unsafe {
                *out_info = info;
            }
            0
        }
        Err(err) => {
            (current_hooks().log_error)(&format!("audio_decode_clip failed: {err:#}"));
            -1
        }
    }
}

pub fn ffi_create_clip(handle: u64, frames: i32, channels: i32, frequency: i32, stream: i32) {
    if handle == 0 || frames < 0 || channels <= 0 || frequency <= 0 {
        return;
    }
    let channels = channels as usize;
    let frames = frames as usize;
    let clip = if stream != 0 {
        unbound_audio::Clip {
            channels,
            rate: frequency as u32,
            frames,
            samples: Vec::new(),
            stream: true,
            ambisonic: false,
            disallows_negative_pitch: false,
            provider: None,
        }
    } else {
        unbound_audio::Clip::new(channels, frequency as u32, vec![0.0; frames * channels])
    };
    let rt = runtime();
    rt.lazy_sources
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .remove(&handle);
    rt.engine.add_clip(handle, clip);
}

/// # Safety
/// `data` must point to `len` valid `f32` elements.
pub unsafe fn ffi_clip_data(
    handle: u64,
    offset_frames: i32,
    data: *mut f32,
    len: i32,
    write: i32,
) -> i32 {
    if handle == 0 || data.is_null() || len <= 0 || offset_frames < 0 {
        return 0;
    }
    ensure_clip_decoded(handle);
    let slice = unsafe { std::slice::from_raw_parts_mut(data, len as usize) };
    runtime()
        .engine
        .clip_data(handle, offset_frames as usize, slice, write != 0) as i32
}

pub fn ffi_release_clip(handle: u64) {
    if handle == 0 {
        return;
    }
    let rt = runtime();
    rt.lazy_sources
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .remove(&handle);
    rt.engine.release_clip(handle);
}

/// # Safety
/// `packet` must be a valid readable pointer when non-null.
pub unsafe fn ffi_update_source(handle: u64, packet: *const AudioSourcePacket) -> i32 {
    if handle == 0 || packet.is_null() {
        return 0;
    }
    let params = unsafe { unbound_audio::SourceParams::from_packet(&*packet) };
    let rt = runtime();
    rt.source_clips
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .insert(handle, params.clip);
    rt.engine.update_source(handle, params)
}

/// # Safety
/// `cmd` must be a valid readable pointer when non-null.
pub unsafe fn ffi_source_command(handle: u64, cmd: *const AudioSourceCommand) -> i32 {
    if handle == 0 || cmd.is_null() {
        return 0;
    }
    let c = unsafe { *cmd };
    let rt = runtime();
    match c.kind {
        command::PLAY | command::SET_SCHEDULED_START => {
            let clip_handle = if c.clip != 0 {
                c.clip
            } else {
                rt.source_clips
                    .lock()
                    .unwrap_or_else(|e| e.into_inner())
                    .get(&handle)
                    .copied()
                    .unwrap_or(0)
            };
            if clip_handle != 0 {
                ensure_clip_decoded(clip_handle);
                if !LOGGED_FIRST_PLAY.swap(true, Ordering::Relaxed) {
                    let tag = current_hooks().platform_tag;
                    eprintln!(
                        "[Unbound] Started first {tag} voice on unified f32 unbound-audio mixer: source={handle} clip={clip_handle}"
                    );
                }
            }
        }
        command::PLAY_ONE_SHOT => {
            if c.clip != 0 {
                ensure_clip_decoded(c.clip);
                if !LOGGED_FIRST_PLAY.swap(true, Ordering::Relaxed) {
                    let tag = current_hooks().platform_tag;
                    eprintln!(
                        "[Unbound] Started first {tag} one-shot on unified f32 unbound-audio mixer: source={handle} clip={}",
                        c.clip
                    );
                }
            }
        }
        _ => {}
    }
    rt.engine.source_command(handle, c)
}

/// # Safety
/// `out_state` must be a valid writable pointer when non-null.
pub unsafe fn ffi_source_state(handle: u64, out_state: *mut AudioSourceState) {
    if out_state.is_null() {
        return;
    }
    let state = if handle != 0 {
        runtime().engine.source_state(handle)
    } else {
        AudioSourceState::default()
    };
    unsafe {
        *out_state = state;
    }
}

pub fn ffi_release_source(handle: u64) {
    if handle == 0 {
        return;
    }
    let rt = runtime();
    rt.source_clips
        .lock()
        .unwrap_or_else(|e| e.into_inner())
        .remove(&handle);
    rt.engine.release_source(handle);
}

pub fn ffi_update_group(handle: u64, gain: f32, pitch: f32) {
    if handle != 0 {
        runtime().engine.update_group(handle, gain, pitch);
    }
}

/// # Safety
/// `packet` and `out_status` must be valid pointers when non-null.
pub unsafe fn ffi_frame(packet: *const AudioFramePacket, out_status: *mut AudioStatus) {
    if packet.is_null() {
        return;
    }
    let status = runtime().engine.frame(unsafe { &*packet });
    if !out_status.is_null() {
        unsafe {
            *out_status = status;
        }
    }
}

pub fn ffi_dsp_time() -> f64 {
    runtime().engine.dsp_time()
}

pub fn ffi_advance(real_delta: f64) {
    if real_delta.is_finite() && real_delta > 0.0 {
        runtime().engine.advance(real_delta);
    }
}

/// `GetOutputData` (`window < 0`) or windowed FFT `GetSpectrumData` (`window >= 0`).
///
/// # Safety
/// `data` must point to `len` writable `f32` elements.
pub unsafe fn ffi_output_data(
    handle: u64,
    channel: i32,
    data: *mut f32,
    len: i32,
    window: i32,
) -> i32 {
    if data.is_null() || len <= 0 {
        return 0;
    }
    let slice = unsafe { std::slice::from_raw_parts_mut(data, len as usize) };
    runtime()
        .engine
        .output_data(handle, channel.max(0) as usize, slice, window) as i32
}

pub fn ffi_set_callback(cb: Option<AudioCallback>) {
    runtime().engine.set_callback(cb);
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::f32::consts::TAU;
    use std::mem::{align_of, offset_of, size_of};
    use std::sync::atomic::AtomicUsize;

    #[test]
    fn audio_abi_structs_match_managed_protocol_layout() {
        assert_eq!(size_of::<AudioClipInfo>(), 36);
        assert_eq!(offset_of!(AudioSourcePacket, volume), 40);
        assert_eq!(offset_of!(AudioSourcePacket, flags), 84);
        assert_eq!(offset_of!(AudioSourcePacket, rolloff_curve), 96);
        assert_eq!(offset_of!(AudioSourcePacket, spread_curve), 112);
        assert_eq!(offset_of!(AudioSourcePacket, filter_count), 120);
        assert_eq!(offset_of!(AudioSourcePacket, filters), 128);
        assert_eq!(size_of::<AudioSourcePacket>(), 248);
        assert_eq!(offset_of!(AudioSourcePacket, listener_position), 136);
        assert_eq!(offset_of!(AudioSourcePacket, source_matrix), 184);
        assert_eq!(size_of::<AudioFilterDescriptor>(), 96);
        assert_eq!(align_of::<AudioFilterDescriptor>(), 8);
        assert_eq!(size_of::<AudioSourceCommand>(), 32);
        assert_eq!(size_of::<AudioSourceState>(), 24);
        assert_eq!(size_of::<AudioFramePacket>(), 240);
        assert_eq!(offset_of!(AudioFramePacket, filter_count), 64);
        assert_eq!(offset_of!(AudioFramePacket, zone), 80);
        assert_eq!(offset_of!(AudioFramePacket, listener_matrix), 176);
        assert_eq!(size_of::<AudioStatus>(), 32);
    }

    #[test]
    fn spectrum_data_computes_real_windowed_fft_peak_at_expected_bin() {
        let eng = Engine::new(ProjectAudioSettings::default(), false);
        let rate = eng.configuration().sample_rate;
        let n = 512usize;
        let target_bin = 16usize;
        let freq = target_bin as f32 * rate as f32 / (2 * n) as f32;
        let clip_frames = 4096usize;
        let samples: Vec<f32> = (0..clip_frames)
            .map(|i| (TAU * freq * i as f32 / rate as f32).sin())
            .collect();
        eng.add_clip(1, unbound_audio::Clip::new(1, rate, samples));

        let mut params = unbound_audio::SourceParams::default();
        params.clip = 1;
        params.volume = 1.0;
        params.pitch = 1.0;
        params.flags = source_flags::LOOP;
        eng.update_source(10, params);

        let frame = AudioFramePacket {
            delta_time: 1.0 / 60.0,
            listener_position: Vec3::default(),
            listener_forward: Vec3 {
                x: 0.0,
                y: 0.0,
                z: 1.0,
            },
            listener_up: Vec3 {
                x: 0.0,
                y: 1.0,
                z: 0.0,
            },
            listener_velocity: Vec3::default(),
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            filter_count: 0,
            listener_plan: 0,
            filters: std::ptr::null(),
            zone: AudioFilterDescriptor::default(),
            listener_matrix: unbound_audio::plugin::IDENTITY_MATRIX,
        };
        eng.frame(&frame);
        let mut dummy = vec![0.0f32; n];
        // Prime the listener output ring capture.
        assert!(eng.output_data(0, 0, &mut dummy, -1));

        let play = AudioSourceCommand {
            kind: command::PLAY,
            ..Default::default()
        };
        eng.source_command(10, play);
        eng.frame(&frame);
        eng.advance(0.1);

        let mut rect = vec![0.0f32; n];
        assert!(eng.output_data(0, 0, &mut rect, 0)); // Rectangular FFT
        let (peak_bin, &peak_val) = rect
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.total_cmp(b.1))
            .unwrap();
        assert_eq!(
            peak_bin, target_bin,
            "FFT peak should land on bin {target_bin}, got {peak_bin}"
        );
        assert!(peak_val > 0.2, "FFT peak magnitude too low: {peak_val}");
        assert!(
            rect.iter().all(|&v| v >= 0.0),
            "FFT spectrum magnitudes must be non-negative (not raw signed waveform samples)"
        );

        // Control: Hanning window (window=3) widens the main lobe onto adjacent bins compared to
        // Rectangular (window=0), which has near-zero leakage on an exact bin-centered sine.
        let mut hann = vec![0.0f32; n];
        assert!(eng.output_data(0, 0, &mut hann, 3));
        let (hann_peak_bin, _) = hann
            .iter()
            .enumerate()
            .max_by(|a, b| a.1.total_cmp(b.1))
            .unwrap();
        assert_eq!(hann_peak_bin, target_bin);
        assert!(
            rect[target_bin + 1] < 0.01 && hann[target_bin + 1] > 0.25,
            "FFTWindow must apply the requested window (rect[k+1]={}, hann[k+1]={})",
            rect[target_bin + 1],
            hann[target_bin + 1]
        );
    }

    #[test]
    fn spatial_rolloff_and_lowpass_filter_affect_mobile_engine_output() {
        let eng = Engine::new(ProjectAudioSettings::default(), false);
        let rate = eng.configuration().sample_rate;
        let clip_frames = 4096usize;
        // High-frequency 8 kHz tone so a 500 Hz low-pass filter strongly attenuates it.
        let samples: Vec<f32> = (0..clip_frames)
            .map(|i| (TAU * 8_000.0 * i as f32 / rate as f32).sin())
            .collect();
        eng.add_clip(2, unbound_audio::Clip::new(1, rate, samples));

        let frame = AudioFramePacket {
            delta_time: 1.0 / 60.0,
            listener_position: Vec3::default(),
            listener_forward: Vec3 {
                x: 0.0,
                y: 0.0,
                z: 1.0,
            },
            listener_up: Vec3 {
                x: 0.0,
                y: 1.0,
                z: 0.0,
            },
            listener_velocity: Vec3::default(),
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            filter_count: 0,
            listener_plan: 0,
            filters: std::ptr::null(),
            zone: AudioFilterDescriptor::default(),
            listener_matrix: unbound_audio::plugin::IDENTITY_MATRIX,
        };
        eng.frame(&frame);
        let mut scratch = vec![0.0f32; 512];
        eng.output_data(0, 0, &mut scratch, -1);

        let rms = |buf: &[f32]| -> f32 {
            (buf.iter().map(|s| s * s).sum::<f32>() / buf.len().max(1) as f32).sqrt()
        };

        // 1. Near 3D source (linear rolloff, min=1, max=10, dist=1 -> gain ~1.0), unfiltered.
        let mut near = unbound_audio::SourceParams::default();
        near.clip = 2;
        near.volume = 1.0;
        near.pitch = 1.0;
        near.spatial_blend = 1.0;
        near.min_distance = 1.0;
        near.max_distance = 10.0;
        near.rolloff_mode = unbound_audio::spatial::LINEAR;
        near.position = Vec3 {
            x: 0.0,
            y: 0.0,
            z: 1.0,
        };
        near.flags = source_flags::LOOP;
        eng.update_source(20, near.clone());
        eng.source_command(
            20,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        eng.frame(&frame);
        eng.advance(0.08);
        eng.output_data(0, 0, &mut scratch, -1);
        let near_rms = rms(&scratch);
        assert!(
            near_rms > 0.3,
            "expected strong near 3D signal, got {near_rms}"
        );

        // 2. Move source to far edge of linear rolloff (dist=9 -> ~11% gain).
        let mut far = near.clone();
        far.position = Vec3 {
            x: 0.0,
            y: 0.0,
            z: 9.0,
        };
        eng.update_source(20, far);
        eng.frame(&frame);
        eng.advance(0.08);
        eng.output_data(0, 0, &mut scratch, -1);
        let far_rms = rms(&scratch);
        assert!(
            far_rms < near_rms * 0.35,
            "spatial linear rolloff should attenuate far source (near={near_rms}, far={far_rms})"
        );

        // 3. Move back near, attach 500 Hz LowPass DSP filter -> 8 kHz tone strongly attenuated.
        let mut filtered = near;
        filtered.filters = vec![AudioFilterDescriptor {
            id: 1,
            kind: unbound_audio::protocol::filter_kind::LOWPASS,
            stage: 0,
            cutoff: 500.0,
            resonance: 1.0,
            ..Default::default()
        }];
        eng.update_source(20, filtered);
        eng.frame(&frame);
        eng.advance(0.08);
        eng.output_data(0, 0, &mut scratch, -1);
        let lp_rms = rms(&scratch);
        assert!(
            lp_rms < near_rms * 0.15,
            "500 Hz low-pass filter should strongly attenuate 8 kHz tone (dry={near_rms}, lp={lp_rms})"
        );
    }

    #[test]
    fn on_audio_filter_read_callback_invoked_on_unified_engine() {
        static CALLBACK_CALLS: AtomicUsize = AtomicUsize::new(0);
        extern "C" fn test_cb(
            kind: i32,
            _id: u64,
            data: *mut f32,
            samples: i32,
            _channels: i32,
            _seq: i64,
        ) {
            if kind == unbound_audio::protocol::callback::SOURCE_FILTER
                && !data.is_null()
                && samples > 0
            {
                CALLBACK_CALLS.fetch_add(1, Ordering::Relaxed);
            }
        }
        CALLBACK_CALLS.store(0, Ordering::Relaxed);
        let eng = Engine::new(ProjectAudioSettings::default(), false);
        eng.set_callback(Some(test_cb));
        let rate = eng.configuration().sample_rate;
        eng.add_clip(3, unbound_audio::Clip::new(1, rate, vec![0.25; 4096]));

        let mut params = unbound_audio::SourceParams::default();
        params.clip = 3;
        params.volume = 1.0;
        params.pitch = 1.0;
        params.flags = source_flags::LOOP | source_flags::FILTER;
        let frame = AudioFramePacket {
            delta_time: 1.0 / 60.0,
            listener_position: Vec3::default(),
            listener_forward: Vec3 {
                x: 0.0,
                y: 0.0,
                z: 1.0,
            },
            listener_up: Vec3 {
                x: 0.0,
                y: 1.0,
                z: 0.0,
            },
            listener_velocity: Vec3::default(),
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            filter_count: 0,
            listener_plan: 0,
            filters: std::ptr::null(),
            zone: AudioFilterDescriptor::default(),
            listener_matrix: unbound_audio::plugin::IDENTITY_MATRIX,
        };
        eng.update_source(30, params);
        eng.source_command(
            30,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        eng.frame(&frame);
        eng.advance(0.08);
        assert!(
            CALLBACK_CALLS.load(Ordering::Relaxed) > 0,
            "OnAudioFilterRead script filter callback must run on unified engine"
        );
    }
}
