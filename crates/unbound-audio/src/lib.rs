//! Audio: the mixer the managed engine's AudioSources, AudioListener and AudioMixers drive, and
//! the output it renders to (see docs/AUDIO.md).
//!
//! The [`Mixer`] owns every voice; the managed side sends parameters and commands through the
//! native API and reads states back. Its dsp clock counts the frames rendered: with an output
//! device (`unbound run` in a window, see [`set_device_opener`]) the device's thread renders
//! continuously; without one (headless runs, no device, audio disabled) a virtual device renders
//! the frame's time in whole DSP buffers each frame, so playback, `time`, `isPlaying` and
//! scheduling behave the same, deterministically, without opening a device.
pub mod capture;
pub(crate) mod channels;
pub mod chorus;
pub mod compressor;
pub mod duck;
pub mod effects;
pub mod fft;
pub mod flange;
pub mod microphone;
pub mod mixer;
pub(crate) mod modulated_delay;
pub mod normalize;
pub mod pitch;
pub mod plugin;
pub mod protocol;
pub(crate) mod queue;
pub(crate) mod ramp;
pub mod reverb;
pub mod spatial;
pub(crate) mod wavetable;

use anyhow::Result;
pub use mixer::{
    Clip, ClipStore, Mixer, MixerConfig, PreparedClipPcm, SourceParams, StreamProvider,
};
use mixer::{PublishedSourceSnapshot, SharedRing};
use protocol::{
    AudioFramePacket, AudioSourceCommand, AudioSourceState, AudioStatus, Callback, callback,
    command, frame_flags, source_flags, voice_state,
};
use queue::{
    AudioCommand, FrameUpdate, LockFreeQueue, Pop, RetiredPayload, in_audio_callback,
    invoke_callback,
};
use serde::{Deserialize, Serialize};
use std::{
    collections::{HashMap, HashSet},
    path::Path,
    sync::{
        Arc, Mutex, MutexGuard, RwLock,
        atomic::{AtomicBool, AtomicI32, AtomicU32, AtomicU64, AtomicUsize, Ordering},
    },
};
use unbound_yaml::Value;

/// 3D vector in Unity's left-handed coordinate system, matching `UnityEngine.Vector3`.
#[repr(C)]
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct Vector3 {
    pub x: f32,
    pub y: f32,
    pub z: f32,
}

/// `ProjectSettings/AudioManager.asset`.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ProjectAudioSettings {
    /// Global volume: `AudioListener.volume` starts at it.
    pub volume: f32,
    pub rolloff_scale: f32,
    pub doppler_factor: f32,
    /// `AudioSpeakerMode`.
    pub speaker_mode: i32,
    /// 0: the device's rate.
    pub sample_rate: u32,
    pub dsp_buffer_size: u32,
    pub virtual_voices: u32,
    pub real_voices: u32,
    pub disable_audio: bool,
    pub spatializer_plugin: String,
    pub ambisonic_decoder_plugin: String,
}

impl Default for ProjectAudioSettings {
    fn default() -> Self {
        Self {
            volume: 1.0,
            rolloff_scale: 1.0,
            doppler_factor: 1.0,
            speaker_mode: 2,
            sample_rate: 0,
            dsp_buffer_size: 1024,
            virtual_voices: 512,
            real_voices: 32,
            disable_audio: false,
            spatializer_plugin: String::new(),
            ambisonic_decoder_plugin: String::new(),
        }
    }
}

impl ProjectAudioSettings {
    pub fn read(project_root: &Path) -> Self {
        let path = project_root.join("ProjectSettings/AudioManager.asset");
        let body = unbound_yaml::reads::read_documents(&path)
            .ok()
            .and_then(|docs| docs.into_iter().next())
            .map(|d| d.body);
        match body {
            Some(body) => Self::from_value(&body),
            None => Self::default(),
        }
    }

    pub fn from_value(v: &Value) -> Self {
        let d = Self::default();
        let f = |k: &str, default: f32| {
            v.get(k)
                .and_then(Value::as_f64)
                .map_or(default, |x| x as f32)
        };
        let i = |k: &str| v.get(k).and_then(Value::as_i64);
        let s = |k: &str| v.get(k).and_then(Value::as_str).unwrap_or("").to_string();
        // `m_RequestedDSPBufferSize` (2020+) is what the project asks for; 0 is the default.
        let buffer = i("m_RequestedDSPBufferSize")
            .or_else(|| i("m_DSPBufferSize"))
            .unwrap_or(0);
        Self {
            volume: f("m_Volume", d.volume),
            rolloff_scale: f("Rolloff Scale", d.rolloff_scale),
            doppler_factor: f("Doppler Factor", d.doppler_factor),
            speaker_mode: i("Default Speaker Mode").map_or(d.speaker_mode, |m| m as i32),
            sample_rate: i("m_SampleRate").unwrap_or(0).max(0) as u32,
            dsp_buffer_size: if buffer > 0 {
                buffer as u32
            } else {
                d.dsp_buffer_size
            },
            virtual_voices: i("m_VirtualVoiceCount").map_or(d.virtual_voices, |n| n.max(1) as u32),
            real_voices: i("m_RealVoiceCount").map_or(d.real_voices, |n| n.max(1) as u32),
            disable_audio: i("m_DisableAudio").unwrap_or(0) != 0,
            spatializer_plugin: s("m_SpatializerPlugin"),
            ambisonic_decoder_plugin: s("m_AmbisonicDecoderPlugin"),
        }
    }
}

/// Unity's `AudioConfiguration`.
#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AudioConfiguration {
    pub speaker_mode: i32,
    pub dsp_buffer_size: u32,
    pub sample_rate: u32,
    pub num_real_voices: u32,
    pub num_virtual_voices: u32,
}

/// An open output device; dropping it closes it.
pub trait AudioDevice: Send {
    fn sample_rate(&self) -> u32;
    /// The interleaved channels the device plays.
    fn channels(&self) -> usize;
    fn name(&self) -> String;
    /// Pauses hardware output (mobile suspend / audio interruption).
    fn pause(&mut self) {}
    /// Resumes hardware output; returns `false` if the stream was disconnected and must be reopened.
    fn resume(&mut self) -> bool {
        true
    }
    /// True if the platform reported that the stream disconnected and must be reopened.
    fn is_disconnected(&self) -> bool {
        false
    }
}

/// Renders interleaved frames for `channels` output channels; called on the device's thread.
pub type RenderFn = Box<dyn FnMut(&mut [f32], usize) + Send>;

/// Opens the platform's output device (`unbound-app` provides one).
pub trait DeviceOpener: Send + Sync {
    /// `sample_rate`: the rate to ask for (None: the device's own); `buffer_size`: frames per
    /// callback to ask for.
    fn open(
        &self,
        sample_rate: Option<u32>,
        buffer_size: u32,
        render: RenderFn,
    ) -> Result<Box<dyn AudioDevice>>;
}

static OPENER: RwLock<Option<Arc<dyn DeviceOpener>>> = RwLock::new(None);

/// Installs the output device opener; without one the virtual device is used. Call before the
/// game starts.
pub fn set_device_opener(opener: Arc<dyn DeviceOpener>) {
    *OPENER.write().unwrap() = Some(opener);
}

/// The dsp clock, readable without the mixer's lock (`AudioSettings.dspTime` is called from
/// `OnAudioFilterRead`, while the mixer is busy).
#[derive(Default)]
struct Clock {
    frames: AtomicU64,
    rate: AtomicU32,
}

impl Clock {
    fn store(&self, mixer: &Mixer) {
        self.rate.store(mixer.config.sample_rate, Ordering::Release);
        self.frames.store(mixer.frames(), Ordering::Release);
    }

    fn frames(&self) -> u64 {
        self.frames.load(Ordering::Acquire)
    }

    fn seconds(&self) -> f64 {
        let rate = self.rate.load(Ordering::Acquire).max(1);
        self.frames.load(Ordering::Acquire) as f64 / rate as f64
    }
}

/// Lock-free configuration & status counters mirrored from [`Mixer`] so queries and `AudioFrame`
/// never contend on the render lock.
struct ConfigSnapshot {
    sample_rate: AtomicU32,
    buffer_size: AtomicU32,
    speaker_mode: AtomicI32,
    real_voices: AtomicU32,
    playing_sources: AtomicUsize,
    has_multichannel_clips: AtomicBool,
    has_active_ambisonic: AtomicBool,
}

impl Default for ConfigSnapshot {
    fn default() -> Self {
        let cfg = MixerConfig::default();
        Self {
            sample_rate: AtomicU32::new(cfg.sample_rate),
            buffer_size: AtomicU32::new(cfg.buffer_size),
            speaker_mode: AtomicI32::new(cfg.speaker_mode),
            real_voices: AtomicU32::new(cfg.real_voices as u32),
            playing_sources: AtomicUsize::new(0),
            has_multichannel_clips: AtomicBool::new(false),
            has_active_ambisonic: AtomicBool::new(false),
        }
    }
}

impl ConfigSnapshot {
    fn store(&self, mixer: &Mixer) {
        self.sample_rate
            .store(mixer.config.sample_rate, Ordering::Release);
        self.buffer_size
            .store(mixer.config.buffer_size, Ordering::Release);
        self.speaker_mode
            .store(mixer.config.speaker_mode, Ordering::Release);
        self.real_voices
            .store(mixer.config.real_voices as u32, Ordering::Release);
        self.playing_sources
            .store(mixer.playing_sources(), Ordering::Release);
        self.has_active_ambisonic.store(
            mixer.plugins.active_ambisonic().is_some(),
            Ordering::Release,
        );
    }
}

const _: () = assert!(std::mem::size_of::<Option<Callback>>() == std::mem::size_of::<usize>());
const _: () = assert!(std::mem::align_of::<Option<Callback>>() == std::mem::align_of::<usize>());

/// Lock-free storage for the installed managed audio callback pointer.
#[derive(Default)]
struct AtomicCallback(AtomicUsize);

impl AtomicCallback {
    fn store(&self, cb: Option<Callback>) {
        self.0
            .store(cb.map_or(0, |f| f as usize), Ordering::Release);
    }

    fn load(&self) -> Option<Callback> {
        let raw = self.0.load(Ordering::Acquire);
        if raw == 0 {
            None
        } else {
            // SAFETY: `raw` was produced by `Callback as usize` in `store`.
            Some(unsafe { std::mem::transmute::<usize, Callback>(raw) })
        }
    }
}

#[derive(Default)]
struct PublishedSource {
    state: AudioSourceState,
    /// Queued commands for this source not yet drained into `Mixer`.
    in_flight: u32,
    clip: u64,
    /// Clip currently playing on the main voice (0 when idle or clipless generator).
    active_main_clip: u64,
    /// True if any active one-shot voice on this source plays a clip with >2 channels.
    active_multichannel_one_shot: bool,
    /// True if a render-time multichannel rejection is pending reporting.
    input_rejected: bool,
    flags: u32,
    pitch: f32,
    spatial_blend: f32,
    spatial_blend_scalar: Option<f32>,
    spatial_blend_curve_has_3d: bool,
    released: bool,
}

impl PublishedSource {
    fn is_two_d(&self) -> bool {
        self.spatial_blend <= 0.0
            && self.spatial_blend_scalar.is_none_or(|v| v <= 0.0)
            && !self.spatial_blend_curve_has_3d
    }

    fn as_admission_params(&self) -> SourceParams {
        SourceParams {
            clip: self.clip,
            flags: self.flags,
            pitch: self.pitch,
            spatial_blend: if self.is_two_d() { 0.0 } else { 1.0 },
            ..Default::default()
        }
    }
}

/// Leaf-locked snapshot of registered audio plugin metadata so queries (e.g. `AudioMixer.Build`
/// reading `mixer_effect_params`) never acquire `Engine::mixer` and cannot deadlock inside
/// audio callbacks.
#[derive(Default)]
struct PluginMetadataCache {
    spatializer_names: Vec<String>,
    spatializer_name: String,
    mixer_effect_names: Vec<String>,
    mixer_effect_params: HashMap<String, Vec<plugin::ParamDef>>,
    sidechain_targets: HashSet<String>,
}

impl PluginMetadataCache {
    fn from_registry(plugins: &plugin::PluginRegistry) -> Self {
        let mixer_effect_names = plugins.mixer_effect_names();
        let mut mixer_effect_params = HashMap::with_capacity(mixer_effect_names.len());
        let mut sidechain_targets = HashSet::new();
        for name in &mixer_effect_names {
            if let Some(defs) = plugins.effect_param_defs(name) {
                mixer_effect_params.insert(name.clone(), defs.to_vec());
            }
            if plugins.effect_can_be_sidechain_target(name) {
                sidechain_targets.insert(name.clone());
            }
        }
        Self {
            spatializer_names: plugins.spatializer_names(),
            spatializer_name: plugins.spatializer_name(),
            mixer_effect_names,
            mixer_effect_params,
            sidechain_targets,
        }
    }
}

/// Leaf-locked control/query snapshot shared between main thread, callbacks, and the audio thread.
///
/// Lock order invariant: NEVER held while acquiring `Engine::mixer` or `ClipStore` or while
/// invoking any managed callback.
struct PublishedState {
    sources: HashMap<u64, PublishedSource>,
    source_rings: HashMap<u64, SharedRing>,
    completed_stream_tokens: Vec<(u64, i32)>,
}

impl Default for PublishedState {
    fn default() -> Self {
        Self {
            sources: HashMap::with_capacity(64),
            source_rings: HashMap::with_capacity(16),
            completed_stream_tokens: Vec::with_capacity(64),
        }
    }
}

/// Reusable scratch buffers owned by a drainer so RT command drains and publishes allocate nothing
/// and never nest `ClipStore` inside `PublishedState`.
struct DrainScratch {
    in_flight: Vec<u64>,
    released: Vec<u64>,
    state_snapshot: Vec<PublishedSourceSnapshot>,
}

impl DrainScratch {
    fn new() -> Self {
        Self {
            in_flight: Vec::with_capacity(128),
            released: Vec::with_capacity(16),
            state_snapshot: Vec::with_capacity(64),
        }
    }
}

fn apply_frame_update(
    mixer: &mut Mixer,
    frame: FrameUpdate,
    retire: Option<&LockFreeQueue<RetiredPayload>>,
) {
    mixer.listener = frame.listener;
    mixer.listener_matrix = frame.listener_matrix;
    mixer.listener_volume = frame.listener_volume.max(0.0);
    mixer.has_listener = frame.flags & frame_flags::HAS_LISTENER != 0;
    mixer.listener_paused = frame.flags & frame_flags::PAUSED != 0;
    mixer.listener_filter = frame.flags & frame_flags::LISTENER_FILTER != 0;
    mixer.listener_plan = frame.listener_plan;
    mixer.surround_effects = frame.flags & frame_flags::SURROUND_EFFECTS != 0;
    mixer.listener_chain_measured = frame.flags & frame_flags::LISTENER_CHAIN != 0;
    let displaced = mixer.update_listener_filters_replacing(
        frame.listener_filters,
        frame.flags & frame_flags::EFFECT_TRANSITIONS != 0,
        frame.flags & frame_flags::SURROUND_EFFECTS != 0,
    );
    if let (Some(retire), Some(filters)) = (retire, displaced) {
        retire.push(RetiredPayload::Filters(filters));
    }
    mixer.update_zone(&frame.zone, frame.flags & frame_flags::ZONE_STARTUP != 0);
    mixer.update_suspension();
}

/// Drains queued commands into `mixer` while holding `Engine::mixer`.
///
/// When `blocking_on_inconsistent` is `false` (real-time audio thread), an in-progress producer
/// swap stops draining after a short spin so the audio thread never stalls waiting on a preempted
/// producer; remaining items are picked up on the next render quantum, and displaced heap payloads
/// are sent to `retire` to be freed on the main thread.
#[allow(clippy::too_many_arguments)]
fn drain_commands_locked(
    mixer: &mut Mixer,
    queue: &LockFreeQueue<AudioCommand>,
    retire: Option<&LockFreeQueue<RetiredPayload>>,
    published: &RwLock<PublishedState>,
    config_snapshot: &ConfigSnapshot,
    clock: &Clock,
    scratch: &mut DrainScratch,
    blocking_on_inconsistent: bool,
) -> bool {
    if !queue.has_pending() {
        return false;
    }
    scratch.in_flight.clear();
    scratch.released.clear();
    let mut drained_any = false;
    let mut inconsistent_spins = 0u32;
    loop {
        // SAFETY: Caller holds `Engine::mixer`, guaranteeing single-consumer access to `queue`.
        match unsafe { queue.try_pop() } {
            Pop::Data(cmd) => {
                drained_any = true;
                inconsistent_spins = 0;
                match cmd {
                    AudioCommand::UpdateSource {
                        handle,
                        params,
                        output_ring,
                    } => {
                        if let Some(ring) = output_ring
                            && let Some(unused) =
                                mixer.attach_source_output_ring(handle, ring, true)
                            && let Some(retire) = retire
                        {
                            retire.push(RetiredPayload::Ring(unused));
                        }
                        let (_, displaced) = mixer.update_source_replacing(handle, params);
                        if let (Some(retire), Some(old_params)) = (retire, displaced) {
                            retire.push(RetiredPayload::Params(old_params));
                        }
                        scratch.in_flight.push(handle);
                    }
                    AudioCommand::SourceCommand { handle, command } => {
                        let _ = mixer.command(handle, &command);
                        scratch.in_flight.push(handle);
                    }
                    AudioCommand::ReleaseSource { handle } => {
                        let removed = mixer.release_source_returning(handle);
                        if let (Some(retire), Some(source)) = (retire, removed) {
                            retire.push(RetiredPayload::Source(source));
                        }
                        scratch.in_flight.push(handle);
                        scratch.released.push(handle);
                    }
                    AudioCommand::SourceSetSpatialize { handle, spatialize } => {
                        mixer.source_set_spatialize(handle, spatialize);
                    }
                    AudioCommand::AttachOutputRing { handle, ring } => {
                        if let Some(unused) = mixer.attach_source_output_ring(handle, ring, false)
                            && let Some(retire) = retire
                        {
                            retire.push(RetiredPayload::Ring(unused));
                        }
                    }
                    AudioCommand::UpdateGroup {
                        handle,
                        gain,
                        pitch,
                    } => {
                        mixer.update_group(handle, gain, pitch);
                    }
                    AudioCommand::Frame(frame) => {
                        apply_frame_update(mixer, frame, retire);
                    }
                    AudioCommand::SetCallback(cb) => {
                        mixer.set_callback(cb);
                    }
                }
            }
            Pop::Empty => break,
            Pop::Inconsistent => {
                inconsistent_spins += 1;
                if !blocking_on_inconsistent && inconsistent_spins >= 64 {
                    break;
                }
                if inconsistent_spins <= 64 {
                    std::hint::spin_loop();
                } else {
                    std::thread::yield_now();
                }
            }
        }
    }
    if drained_any {
        publish_after_mixer_update(
            mixer,
            published,
            config_snapshot,
            clock,
            scratch,
            true,
            retire,
            blocking_on_inconsistent,
        );
    }
    drained_any
}

/// Refreshes leaf-locked [`PublishedState`], [`ConfigSnapshot`], and [`Clock`] from `mixer`.
/// Snapshots source states under `ClipStore::read()` FIRST and drops it before acquiring
/// `PublishedState::write()`, preserving the strict non-nesting leaf-lock DAG.
/// When `allow_insert` is `false` (real-time audio thread and reset worker), does zero heap
/// allocations by only updating pre-registered source entries.
#[allow(clippy::too_many_arguments)]
fn publish_after_mixer_update(
    mixer: &mut Mixer,
    published: &RwLock<PublishedState>,
    config_snapshot: &ConfigSnapshot,
    clock: &Clock,
    scratch: &mut DrainScratch,
    apply_drained: bool,
    retire: Option<&LockFreeQueue<RetiredPayload>>,
    allow_insert: bool,
) {
    clock.store(mixer);
    config_snapshot
        .playing_sources
        .store(mixer.playing_sources(), Ordering::Release);
    mixer.snapshot_source_states(&mut scratch.state_snapshot);
    let mut pub_state = published.write().unwrap_or_else(|e| e.into_inner());
    if apply_drained {
        for &handle in &scratch.in_flight {
            if let Some(entry) = pub_state.sources.get_mut(&handle) {
                entry.in_flight = entry.in_flight.saturating_sub(1);
            }
        }
        for &handle in &scratch.released {
            let remove = pub_state
                .sources
                .get(&handle)
                .is_some_and(|e| e.in_flight == 0 && e.released);
            if remove {
                pub_state.sources.remove(&handle);
                if let Some(ring) = pub_state.source_rings.remove(&handle)
                    && let Some(retire) = retire
                {
                    retire.push(RetiredPayload::Ring(ring));
                }
            }
        }
    }
    mixer.drain_completed_stream_tokens(&mut pub_state.completed_stream_tokens);
    for snap in &scratch.state_snapshot {
        if let Some(entry) = pub_state.sources.get_mut(&snap.handle) {
            if entry.in_flight == 0 && !entry.released {
                entry.state = snap.state;
                entry.active_main_clip = snap.active_main_clip;
                entry.active_multichannel_one_shot = snap.active_multichannel_one_shot;
                entry.input_rejected = snap.input_rejected;
            }
        } else if allow_insert {
            pub_state.sources.insert(
                snap.handle,
                PublishedSource {
                    state: snap.state,
                    active_main_clip: snap.active_main_clip,
                    active_multichannel_one_shot: snap.active_multichannel_one_shot,
                    input_rejected: snap.input_rejected,
                    ..Default::default()
                },
            );
        }
    }
}

/// Dispatches any buffered `STREAM_VOICE_COMPLETED` tokens on the main thread outside all locks,
/// draining without dropping `completed_stream_tokens`'s pre-allocated capacity.
fn dispatch_completed_stream_tokens(published: &RwLock<PublishedState>, callback: &AtomicCallback) {
    let tokens: Vec<(u64, i32)> = {
        let mut pub_state = published.write().unwrap_or_else(|e| e.into_inner());
        if pub_state.completed_stream_tokens.is_empty() {
            return;
        }
        pub_state.completed_stream_tokens.drain(..).collect()
    };
    if let Some(cb) = callback.load() {
        for (handle, token) in tokens {
            invoke_callback(
                cb,
                callback::STREAM_VOICE_COMPLETED,
                handle,
                std::ptr::null_mut(),
                0,
                0,
                token as i64,
            );
        }
    }
}

static NEXT_RENDER_TOKEN: AtomicU64 = AtomicU64::new(1);

/// A reusable execution thread for the captured output that closes during reset.
/// Buffers are allocated and retired by the caller; the render uses the mixer's scratch storage.
struct ResetWorker {
    token: u64,
    mixer: Arc<Mutex<Mixer>>,
    #[cfg(test)]
    allocations: Arc<AtomicU64>,
    sender: Option<std::sync::mpsc::SyncSender<Vec<f32>>>,
    finished: std::sync::mpsc::Receiver<Vec<f32>>,
    thread: Option<std::thread::JoinHandle<()>>,
}

impl ResetWorker {
    fn new(
        mixer: Arc<Mutex<Mixer>>,
        clock: Arc<Clock>,
        published: Arc<RwLock<PublishedState>>,
        config_snapshot: Arc<ConfigSnapshot>,
    ) -> std::io::Result<Self> {
        let (sender, receiver) = std::sync::mpsc::sync_channel::<Vec<f32>>(0);
        let (finished, completion) = std::sync::mpsc::sync_channel(0);
        let token = NEXT_RENDER_TOKEN.fetch_add(1, Ordering::Relaxed);
        let worker_mixer = mixer.clone();
        #[cfg(test)]
        let allocations = Arc::new(AtomicU64::new(0));
        #[cfg(test)]
        let worker_allocations = allocations.clone();
        let thread = std::thread::Builder::new()
            .name("unbound-audio-reset".into())
            .spawn(move || {
                let mut scratch = DrainScratch::new();
                while let Ok(mut buffer) = receiver.recv() {
                    {
                        let mut mixer = worker_mixer.lock().unwrap_or_else(|e| e.into_inner());
                        mixer.capture_buffer_scope(token, true);
                        #[cfg(test)]
                        crate::tests::allocations::start();
                        mixer.render_capture_block(&mut buffer);
                        #[cfg(test)]
                        worker_allocations
                            .store(crate::tests::allocations::finish(), Ordering::Relaxed);
                        mixer.capture_buffer_scope(token, false);
                        publish_after_mixer_update(
                            &mut mixer,
                            &published,
                            &config_snapshot,
                            &clock,
                            &mut scratch,
                            false,
                            None,
                            false,
                        );
                    }
                    if finished.send(buffer).is_err() {
                        break;
                    }
                }
            })?;
        Ok(Self {
            token,
            mixer,
            #[cfg(test)]
            allocations,
            sender: Some(sender),
            finished: completion,
            thread: Some(thread),
        })
    }

    fn render(&self, buffer: Vec<f32>) -> Result<()> {
        self.sender
            .as_ref()
            .unwrap()
            .send(buffer)
            .map_err(|_| anyhow::anyhow!("audio reset worker stopped before processing"))?;
        // Return ownership to the caller so the audio thread does not retire the buffer.
        let _buffer = self
            .finished
            .recv()
            .map_err(|_| anyhow::anyhow!("audio reset worker stopped during processing"))?;
        self.mixer
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .release_capture_buffers(self.token);
        Ok(())
    }
}

impl Drop for ResetWorker {
    fn drop(&mut self) {
        self.sender.take();
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
        self.mixer
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .release_capture_buffers(self.token);
    }
}

/// The audio system of the running game.
pub struct Engine {
    mixer: Arc<Mutex<Mixer>>,
    clip_store: Arc<RwLock<ClipStore>>,
    listener_output: SharedRing,
    listener_output_wanted: Arc<AtomicBool>,
    cmd_queue: Arc<LockFreeQueue<AudioCommand>>,
    retire_queue: Arc<LockFreeQueue<RetiredPayload>>,
    retire_drain_lock: Mutex<()>,
    published: Arc<RwLock<PublishedState>>,
    plugin_meta: RwLock<PluginMetadataCache>,
    config_snapshot: Arc<ConfigSnapshot>,
    callback: Arc<AtomicCallback>,
    clock: Arc<Clock>,
    device: Mutex<Option<Box<dyn AudioDevice>>>,
    has_device_flag: AtomicBool,
    /// Seconds the virtual device still owes.
    owed: Mutex<f64>,
    pub settings: ProjectAudioSettings,
    configuration: Mutex<AudioConfiguration>,
    warned: AtomicBool,
    capturing: Arc<AtomicBool>,
    capture_pending: Mutex<f64>,
    reset_worker: Mutex<Option<ResetWorker>>,
    /// The output channels the virtual device stands for (see [`VIRTUAL_CHANNELS_VARIABLE`]).
    virtual_channels: usize,
    output_rules: unbound_compat::AudioOutputRules,
    microphone: microphone::Recorder,
}

/// Overrides the channel count of the virtual device that runs without an output device.
pub const VIRTUAL_CHANNELS_VARIABLE: &str = "UNBOUND_AUDIO_DEVICE_CHANNELS";
/// The virtual device's default: a stereo device, the usual output.
const VIRTUAL_CHANNELS: usize = 2;

/// `AudioSettings.driverCapabilities` of a device with `channels` output channels (Unity
/// 6000.0.71f1, tests/projects/audiopitch `device_*`): 4 channels report Quad, 6 report 5.1,
/// 8 report 7.1, every other count Stereo.
pub fn driver_capabilities(channels: usize) -> i32 {
    use mixer::speaker_mode::*;
    match channels {
        4 => QUAD,
        6 => MODE_5POINT1,
        8 => MODE_7POINT1,
        _ => STEREO,
    }
}

/// The layout the mixer runs for a requested speaker mode on a device of `device_channels`: a
/// request above the driver's capabilities runs at the capabilities, Prologic always runs, and
/// `AudioSettings.GetConfiguration` keeps the request (tests/projects/audiopitch `device_*`).
/// The Manual says only that the device may override a requested mode.
fn active_speaker_mode(requested: i32, device_channels: usize) -> i32 {
    let capabilities = driver_capabilities(device_channels);
    if requested != mixer::speaker_mode::PROLOGIC && capabilities < requested {
        capabilities
    } else {
        requested
    }
}

/// The virtual device's rate when the project leaves it to the device.
const VIRTUAL_SAMPLE_RATE: u32 = 48000;

impl Engine {
    /// Starts the audio system with the project's settings; `open_device`: try the installed
    /// output device (else the virtual one).
    pub fn new(settings: ProjectAudioSettings, open_device: bool) -> Self {
        Self::new_with_output_rules(settings, open_device, Default::default())
    }

    pub fn new_with_output_rules(
        settings: ProjectAudioSettings,
        open_device: bool,
        output_rules: unbound_compat::AudioOutputRules,
    ) -> Self {
        let virtual_channels = std::env::var(VIRTUAL_CHANNELS_VARIABLE)
            .ok()
            .and_then(|value| value.parse::<usize>().ok())
            .filter(|channels| (1..=mixer::MAX_OUTPUT_CHANNELS).contains(channels))
            .unwrap_or(VIRTUAL_CHANNELS);
        Self::with_virtual_channels_and_rules(settings, open_device, virtual_channels, output_rules)
    }

    /// [`Engine::new`] with the virtual device's channel count given.
    #[cfg(test)]
    fn with_virtual_channels(
        settings: ProjectAudioSettings,
        open_device: bool,
        virtual_channels: usize,
    ) -> Self {
        Self::with_virtual_channels_and_rules(
            settings,
            open_device,
            virtual_channels,
            Default::default(),
        )
    }

    fn with_virtual_channels_and_rules(
        settings: ProjectAudioSettings,
        open_device: bool,
        virtual_channels: usize,
        output_rules: unbound_compat::AudioOutputRules,
    ) -> Self {
        let mut mixer = Mixer::new(MixerConfig::default());
        mixer.defer_voice_submission = true;
        mixer.defer_stream_completion_callbacks = true;
        mixer.output_rules = output_rules;
        mixer.plugins = plugin::PluginRegistry::new(
            settings.spatializer_plugin.clone(),
            settings.ambisonic_decoder_plugin.clone(),
        );
        let clip_store = mixer.clip_store();
        let listener_output = mixer.listener_output_ring();
        let listener_output_wanted = mixer.listener_output_wanted_flag();
        let configuration = AudioConfiguration {
            speaker_mode: settings.speaker_mode,
            dsp_buffer_size: settings.dsp_buffer_size,
            sample_rate: settings.sample_rate,
            num_real_voices: settings.real_voices,
            num_virtual_voices: settings.virtual_voices,
        };
        let plugin_meta = RwLock::new(PluginMetadataCache::from_registry(&mixer.plugins));
        let published = Arc::new(RwLock::new(PublishedState::default()));
        // Eagerly initialize platform RwLock on the control thread so RT publishes allocate nothing.
        drop(published.read());
        let engine = Self {
            mixer: Arc::new(Mutex::new(mixer)),
            clip_store,
            listener_output,
            listener_output_wanted,
            cmd_queue: Arc::new(LockFreeQueue::new()),
            retire_queue: Arc::new(LockFreeQueue::with_prealloc(32)),
            retire_drain_lock: Mutex::new(()),
            published,
            plugin_meta,
            config_snapshot: Arc::new(ConfigSnapshot::default()),
            callback: Arc::new(AtomicCallback::default()),
            clock: Arc::new(Clock::default()),
            device: Mutex::new(None),
            has_device_flag: AtomicBool::new(false),
            owed: Mutex::new(0.0),
            settings,
            configuration: Mutex::new(configuration),
            warned: AtomicBool::new(false),
            capturing: Arc::new(AtomicBool::new(false)),
            capture_pending: Mutex::new(0.0),
            reset_worker: Mutex::new(None),
            virtual_channels,
            output_rules,
            microphone: microphone::Recorder::new(),
        };
        engine
            .start(configuration, open_device)
            .expect("initial audio configuration has no mixer effects");
        engine
    }

    pub fn mixer(&self) -> MutexGuard<'_, Mixer> {
        let mut guard = self.mixer.lock().unwrap_or_else(|e| e.into_inner());
        if self.cmd_queue.has_pending() {
            let mut scratch = DrainScratch::new();
            drain_commands_locked(
                &mut guard,
                &self.cmd_queue,
                None,
                &self.published,
                &self.config_snapshot,
                &self.clock,
                &mut scratch,
                true,
            );
        }
        guard
    }

    /// Frees any heap payloads retired off the real-time audio thread; called on the main thread.
    fn reclaim_retired_payloads(&self) {
        if !self.retire_queue.has_pending() {
            return;
        }
        let Ok(_guard) = self.retire_drain_lock.try_lock() else {
            return;
        };
        loop {
            // SAFETY: `retire_drain_lock` guarantees single-consumer access to `retire_queue`.
            match unsafe { self.retire_queue.try_pop() } {
                Pop::Data(payload) => drop(payload),
                Pop::Empty | Pop::Inconsistent => break,
            }
        }
        self.retire_queue.reclaim_overflow();
    }

    /// The mixer configuration for `requested` on a device of `device_channels` (None: the
    /// virtual device).
    fn mixer_config(
        &self,
        requested: AudioConfiguration,
        rate: u32,
        device_channels: Option<usize>,
    ) -> MixerConfig {
        let device_channels = device_channels.unwrap_or(self.virtual_channels);
        MixerConfig {
            sample_rate: rate,
            buffer_size: self.output_rules.buffer_size(requested.dsp_buffer_size),
            speaker_mode: active_speaker_mode(requested.speaker_mode, device_channels),
            real_voices: requested.num_real_voices.max(1) as usize,
            virtual_voices: requested.num_virtual_voices.max(1) as usize,
            rolloff_scale: self.settings.rolloff_scale,
            doppler_factor: self.settings.doppler_factor,
        }
    }

    fn build_render_fn(&self) -> RenderFn {
        let mixer = self.mixer.clone();
        let cmd_queue = self.cmd_queue.clone();
        let retire_queue = self.retire_queue.clone();
        let published = self.published.clone();
        let config_snapshot = self.config_snapshot.clone();
        let clock = self.clock.clone();
        let capturing = self.capturing.clone();
        let mut drain_scratch = DrainScratch::new();
        Box::new(move |out, channels| {
            let mut mixer = mixer.lock().unwrap_or_else(|e| e.into_inner());
            if capturing.load(Ordering::Acquire) {
                out.fill(0.0);
                return;
            }
            drain_commands_locked(
                &mut mixer,
                &cmd_queue,
                Some(&retire_queue),
                &published,
                &config_snapshot,
                &clock,
                &mut drain_scratch,
                false,
            );
            mixer.render(out, channels);
            publish_after_mixer_update(
                &mut mixer,
                &published,
                &config_snapshot,
                &clock,
                &mut drain_scratch,
                false,
                Some(&retire_queue),
                false,
            );
        })
    }

    /// Opens the device (or not) and configures the mixer for it.
    fn start(&self, requested: AudioConfiguration, open_device: bool) -> Result<()> {
        let mut rate = if requested.sample_rate > 0 {
            requested.sample_rate
        } else {
            VIRTUAL_SAMPLE_RATE
        };
        let buffer = self.output_rules.buffer_size(requested.dsp_buffer_size);
        let opener = OPENER.read().unwrap().clone();
        let mut device = None;
        if open_device && !self.settings.disable_audio {
            if let Some(opener) = opener {
                let render = self.build_render_fn();
                let wanted = (requested.sample_rate > 0).then_some(requested.sample_rate);
                match opener.open(wanted, buffer, render) {
                    Ok(opened) => {
                        rate = opened.sample_rate();
                        tracing::info!("audio output: {} at {rate} Hz", opened.name());
                        device = Some(opened);
                    }
                    Err(error) => {
                        if !self.warned.swap(true, Ordering::SeqCst) {
                            tracing::warn!(
                                "no audio output device ({error:#}); audio runs on a virtual clock"
                            );
                        }
                    }
                }
            }
        } else if self.settings.disable_audio && open_device {
            tracing::info!("audio is disabled in the project settings; it runs on a virtual clock");
        }
        {
            let mut mixer = self.mixer();
            let device_channels = device.as_ref().map(|d| d.channels());
            mixer.reconfigure(self.mixer_config(requested, rate, device_channels))?;
            mixer.requested_speaker_mode = requested.speaker_mode;
            mixer.discard_output = device.is_none();
            self.config_snapshot.store(&mixer);
            let mut scratch = DrainScratch::new();
            publish_after_mixer_update(
                &mut mixer,
                &self.published,
                &self.config_snapshot,
                &self.clock,
                &mut scratch,
                false,
                None,
                true,
            );
        }
        let prev = {
            let mut slot = self.device.lock().unwrap_or_else(|e| e.into_inner());
            self.has_device_flag
                .store(device.is_some(), Ordering::Release);
            std::mem::replace(&mut *slot, device)
        };
        drop(prev);
        Ok(())
    }

    /// Opens the hardware output device via the registered [`DeviceOpener`] if one is not already
    /// open, preserving active voices unless the hardware sample rate or channel layout changed.
    pub fn open_device_if_needed(&self) -> bool {
        if self.has_device() {
            return true;
        }
        if self.settings.disable_audio {
            return false;
        }
        let opener = OPENER.read().unwrap_or_else(|e| e.into_inner()).clone();
        let Some(opener) = opener else {
            return false;
        };
        let requested = *self.configuration.lock().unwrap_or_else(|e| e.into_inner());
        let buffer = self.output_rules.buffer_size(requested.dsp_buffer_size);
        let wanted = (requested.sample_rate > 0).then_some(requested.sample_rate);
        {
            // Clear discard_output before opening so the first RT callback does not drop output.
            let mut mixer = self.mixer();
            mixer.discard_output = false;
        }
        let render = self.build_render_fn();
        match opener.open(wanted, buffer, render) {
            Ok(opened) => {
                let rate = opened.sample_rate();
                let channels = opened.channels();
                tracing::info!("audio output: {} at {rate} Hz", opened.name());
                {
                    let mut mixer = self.mixer();
                    let next_cfg = self.mixer_config(requested, rate, Some(channels));
                    if mixer.config.sample_rate != next_cfg.sample_rate
                        || mixer.config.speaker_mode != next_cfg.speaker_mode
                    {
                        if let Err(err) = mixer.reconfigure(next_cfg) {
                            tracing::warn!("audio reconfigure for opened device failed: {err:#}");
                        }
                    }
                    mixer.requested_speaker_mode = requested.speaker_mode;
                    mixer.discard_output = false;
                    self.config_snapshot.store(&mixer);
                    let mut scratch = DrainScratch::new();
                    publish_after_mixer_update(
                        &mut mixer,
                        &self.published,
                        &self.config_snapshot,
                        &self.clock,
                        &mut scratch,
                        false,
                        None,
                        true,
                    );
                }
                let prev = {
                    let mut slot = self.device.lock().unwrap_or_else(|e| e.into_inner());
                    self.has_device_flag.store(true, Ordering::Release);
                    slot.replace(opened)
                };
                // Drop any prior device outside all locks so callback joins cannot deadlock.
                drop(prev);
                true
            }
            Err(error) => {
                if !self.has_device() {
                    let mut mixer = self.mixer();
                    mixer.discard_output = true;
                }
                if !self.warned.swap(true, Ordering::SeqCst) {
                    tracing::warn!(
                        "no audio output device ({error:#}); audio runs on a virtual clock"
                    );
                }
                false
            }
        }
    }

    /// Pauses the active hardware output device (e.g. mobile app backgrounded / interrupted).
    pub fn pause_device(&self) {
        if let Some(dev) = self
            .device
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .as_mut()
        {
            dev.pause();
        }
    }

    /// Resumes the hardware output device, reopening it through [`DeviceOpener`] if the platform
    /// stream was disconnected or failed to resume.
    pub fn resume_device(&self) -> bool {
        let needs_reopen = {
            let mut slot = self.device.lock().unwrap_or_else(|e| e.into_inner());
            if let Some(dev) = slot.as_mut() {
                if !dev.is_disconnected() && dev.resume() {
                    return true;
                }
                let old = slot.take();
                self.has_device_flag.store(false, Ordering::Release);
                drop(slot);
                drop(old);
                true
            } else {
                true
            }
        };
        if needs_reopen {
            self.open_device_if_needed()
        } else {
            true
        }
    }

    /// Stops and closes the active hardware output device, falling back to virtual output.
    pub fn shutdown_device(&self) {
        let old = {
            let mut slot = self.device.lock().unwrap_or_else(|e| e.into_inner());
            self.has_device_flag.store(false, Ordering::Release);
            slot.take()
        };
        drop(old);
        let mut mixer = self.mixer();
        mixer.discard_output = true;
    }

    /// The output channels of the open device, else of the virtual device.
    pub fn device_channels(&self) -> usize {
        self.device
            .lock()
            .unwrap()
            .as_ref()
            .map_or(self.virtual_channels, |d| d.channels())
    }

    pub fn has_device(&self) -> bool {
        self.has_device_flag.load(Ordering::Acquire)
    }

    pub fn active_speaker_mode(&self) -> i32 {
        self.config_snapshot.speaker_mode.load(Ordering::Acquire)
    }

    /// `AudioSettings.GetConfiguration`: the configuration in use (the device's sample rate).
    pub fn configuration(&self) -> AudioConfiguration {
        let mut configuration = *self.configuration.lock().unwrap();
        configuration.sample_rate = self.config_snapshot.sample_rate.load(Ordering::Acquire);
        configuration.dsp_buffer_size = self.config_snapshot.buffer_size.load(Ordering::Acquire);
        configuration
    }

    /// `AudioSettings.Reset`: restarts the output with another configuration; every voice stops.
    pub fn reset(&self, configuration: AudioConfiguration) -> bool {
        self.reset_with_capture_tail(configuration, false)
    }

    pub fn reset_with_capture_tail(
        &self,
        configuration: AudioConfiguration,
        finish_capture_buffer: bool,
    ) -> bool {
        if in_audio_callback() {
            return false;
        }
        let rate = if configuration.sample_rate > 0 {
            configuration.sample_rate
        } else {
            VIRTUAL_SAMPLE_RATE
        };
        let device_channels = self.device.lock().unwrap().as_ref().map(|d| d.channels());
        let config = self.mixer_config(configuration, rate, device_channels);
        if let Err(error) = self.mixer().validate_configuration(&config) {
            tracing::warn!("audio reset rejected: {error:#}");
            return false;
        }
        let tail = if finish_capture_buffer && self.capturing.load(Ordering::Acquire) {
            let samples = {
                let mixer = self.mixer();
                mixer.config.buffer_size.max(1) as usize * mixer.config.output_channels()
            };
            if samples > capture::MAX_SAMPLES {
                tracing::warn!(
                    "audio reset rejected: closing capture buffer exceeds the supported allocation limit"
                );
                return false;
            }
            let mut buffer = Vec::new();
            if buffer.try_reserve_exact(samples).is_err() {
                tracing::warn!("audio reset rejected: cannot allocate closing capture buffer");
                return false;
            }
            buffer.resize(samples, 0.0);
            Some(buffer)
        } else {
            None
        };
        if let Some(buffer) = tail {
            // Finish the old output on an audio thread before configuration notification.
            // Unity 6000.0.71f1, tests/projects/mixersuspend reset delivery controls.
            let mut worker = self.reset_worker.lock().unwrap();
            if worker.is_none() {
                match ResetWorker::new(
                    self.mixer.clone(),
                    self.clock.clone(),
                    self.published.clone(),
                    self.config_snapshot.clone(),
                ) {
                    Ok(created) => *worker = Some(created),
                    Err(error) => {
                        tracing::warn!(
                            "audio reset rejected: cannot start closing output thread: {error}"
                        );
                        return false;
                    }
                }
            }
            let preparation = self
                .mixer()
                .prepare_capture_block(worker.as_ref().unwrap().token);
            if let Err(error) = preparation {
                self.mixer()
                    .release_capture_buffers(worker.as_ref().unwrap().token);
                tracing::warn!("audio reset rejected: cannot prepare closing output: {error:#}");
                return false;
            }
            if let Err(error) = worker.as_ref().unwrap().render(buffer) {
                tracing::warn!("audio reset failed: {error:#}");
                return false;
            }
        }
        let had_device = self.device.lock().unwrap().take().is_some();
        self.has_device_flag.store(false, Ordering::Release);
        let open = had_device || OPENER.read().unwrap().is_some();
        if let Err(error) = self.start(configuration, open) {
            tracing::warn!("audio reset failed: {error:#}");
            return false;
        }
        // Reset stops active microphone recordings (tests/projects/audiomic reset.after.*).
        self.microphone.stop_all();
        *self.configuration.lock().unwrap() = configuration;
        self.capturing.store(false, Ordering::Release);
        true
    }

    // ------------------------------------------------------------------ clips (leaf ClipStore)

    pub fn add_clip(&self, handle: u64, clip: Clip) {
        if clip.channels > 2 {
            self.config_snapshot
                .has_multichannel_clips
                .store(true, Ordering::Release);
        }
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .add_clip(handle, clip);
    }

    pub fn add_clip_pcm(&self, handle: u64, clip: Clip, pcm: PreparedClipPcm) {
        if clip.channels > 2 {
            self.config_snapshot
                .has_multichannel_clips
                .store(true, Ordering::Release);
        }
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .add_clip_pcm(handle, clip, pcm);
    }

    pub fn add_backed_clip(&self, handle: u64, clip: Clip, backing: String) {
        if clip.channels > 2 {
            self.config_snapshot
                .has_multichannel_clips
                .store(true, Ordering::Release);
        }
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .add_backed_clip(handle, clip, backing);
    }

    pub fn set_clip_provider(&self, handle: u64, provider: StreamProvider) -> bool {
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .set_clip_provider(handle, provider)
    }

    pub fn clip_memory(&self) -> (usize, usize) {
        self.clip_store
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .clip_memory()
    }

    pub fn clip_backing_if_unloaded(&self, handle: u64) -> Option<String> {
        self.clip_store
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .clip_backing_if_unloaded(handle)
    }

    pub fn set_clip_pcm(
        &self,
        handle: u64,
        pcm: PreparedClipPcm,
    ) -> (bool, Option<PreparedClipPcm>) {
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .set_clip_pcm(handle, pcm)
    }

    pub fn unload_clip_samples(&self, handle: u64) -> (bool, Option<PreparedClipPcm>) {
        if in_audio_callback() {
            return (false, None);
        }
        self.mixer().unload_clip_samples(handle)
    }

    pub fn clip_data(&self, handle: u64, offset: usize, data: &mut [f32], write: bool) -> bool {
        if write {
            self.clip_store
                .write()
                .unwrap_or_else(|e| e.into_inner())
                .clip_data_write(handle, offset, data)
        } else {
            self.clip_store
                .read()
                .unwrap_or_else(|e| e.into_inner())
                .clip_data_read(handle, offset, data)
        }
    }

    pub fn release_clip(&self, handle: u64) {
        // Stop any microphone recording targeting this clip BEFORE touching clip storage.
        self.microphone.on_clip_released(handle);
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .release_clip(handle);
    }

    // ------------------------------------------------------------------ lock-free source & group ops

    pub fn update_source(&self, handle: u64, params: SourceParams) -> i32 {
        let has_multichannel = self
            .config_snapshot
            .has_multichannel_clips
            .load(Ordering::Acquire);
        if has_multichannel && !self.has_device() && !in_audio_callback() {
            let mut mixer = self.mixer();
            let result = mixer.update_source(handle, params);
            let ring = mixer.source_output_ring(handle);
            {
                let mut pub_state = self.published.write().unwrap_or_else(|e| e.into_inner());
                let entry = pub_state.sources.entry(handle).or_default();
                if let Some(src) = mixer.source(handle) {
                    entry.clip = src.params.clip;
                    entry.flags = src.params.flags;
                    entry.pitch = src.params.pitch;
                    entry.spatial_blend = src.params.spatial_blend;
                    entry.spatial_blend_scalar = src.params.spatial_blend_scalar;
                    entry.spatial_blend_curve_has_3d =
                        src.params.spatial_blend_curve.iter().any(|v| !(*v <= 0.0));
                    entry.released = false;
                }
                if let Some(ring) = ring {
                    pub_state.source_rings.insert(handle, ring);
                }
            }
            let mut scratch = DrainScratch::new();
            publish_after_mixer_update(
                &mut mixer,
                &self.published,
                &self.config_snapshot,
                &self.clock,
                &mut scratch,
                false,
                None,
                true,
            );
            drop(mixer);
            dispatch_completed_stream_tokens(&self.published, &self.callback);
            return result;
        }
        // Only reject actively playing multichannel voices or a prior render-time rejection,
        // matching `Mixer::update_source` (idle sources with a multichannel clip return 0).
        let mut rejected = false;
        if has_multichannel && self.output_rules.multichannel_voices {
            let (active_main_clip, active_mc_one_shot, prior_rejected) = {
                let pub_state = self.published.read().unwrap_or_else(|e| e.into_inner());
                pub_state
                    .sources
                    .get(&handle)
                    .map_or((0, false, false), |e| {
                        let main_clip = if e.state.main != voice_state::NONE {
                            e.active_main_clip
                        } else {
                            0
                        };
                        (
                            main_clip,
                            e.state.one_shots > 0 && e.active_multichannel_one_shot,
                            e.input_rejected,
                        )
                    })
            };
            rejected = prior_rejected;
            if !rejected && (active_main_clip != 0 || active_mc_one_shot) {
                let speaker_mode = self.config_snapshot.speaker_mode.load(Ordering::Acquire);
                let has_active_ambi = self
                    .config_snapshot
                    .has_active_ambisonic
                    .load(Ordering::Acquire);
                let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
                if active_main_clip != 0
                    && Mixer::input_mode_rejects_clip(
                        &params,
                        true,
                        speaker_mode,
                        has_active_ambi,
                        store.clip(active_main_clip),
                    )
                {
                    rejected = true;
                } else if active_mc_one_shot {
                    // Any 3+ channel non-ambisonic one-shot is rejected whenever the mode is
                    // Unsupported (3D in Prologic).
                    let probe_clip = Clip {
                        channels: 4,
                        ..Default::default()
                    };
                    if Mixer::input_mode_rejects_clip(
                        &params,
                        true,
                        speaker_mode,
                        false,
                        Some(&probe_clip),
                    ) {
                        rejected = true;
                    }
                }
            }
        }
        {
            let mut pub_state = self.published.write().unwrap_or_else(|e| e.into_inner());
            let entry = pub_state.sources.entry(handle).or_default();
            entry.in_flight += 1;
            entry.clip = params.clip;
            entry.flags = params.flags;
            entry.pitch = params.pitch;
            entry.spatial_blend = params.spatial_blend;
            entry.spatial_blend_scalar = params.spatial_blend_scalar;
            let was_released = entry.released;
            entry.spatial_blend_curve_has_3d =
                params.spatial_blend_curve.iter().any(|v| !(*v <= 0.0));
            entry.released = false;
            entry.input_rejected = false;
            let output_ring = if params.has(source_flags::KEEP_OUTPUT)
                && (was_released || !pub_state.source_rings.contains_key(&handle))
            {
                let ring = SharedRing::new();
                if let Some(old_ring) = pub_state.source_rings.insert(handle, ring.clone())
                    && in_audio_callback()
                {
                    self.retire_queue.push(RetiredPayload::Ring(old_ring));
                }
                Some(ring)
            } else {
                if was_released
                    && let Some(old_ring) = pub_state.source_rings.remove(&handle)
                    && in_audio_callback()
                {
                    self.retire_queue.push(RetiredPayload::Ring(old_ring));
                }
                None
            };
            // Push while holding `published.write()` so PublishedState order == cmd_queue FIFO order.
            self.cmd_queue.push(AudioCommand::UpdateSource {
                handle,
                params,
                output_ring,
            });
        }
        if rejected {
            mixer::INPUT_UNSUPPORTED
        } else {
            0
        }
    }

    pub fn source_command(&self, handle: u64, cmd: AudioSourceCommand) -> i32 {
        if !self.has_device() && !in_audio_callback() {
            let mut mixer = self.mixer();
            let error = mixer.command_error(handle, &cmd);
            if error != 0 {
                return error;
            }
            let admitted = mixer.command(handle, &cmd);
            {
                let mut pub_state = self.published.write().unwrap_or_else(|e| e.into_inner());
                let entry = pub_state.sources.entry(handle).or_default();
                entry.released = false;
                if let Some(src) = mixer.source(handle) {
                    entry.clip = src.params.clip;
                    entry.flags = src.params.flags;
                    entry.pitch = src.params.pitch;
                    entry.spatial_blend = src.params.spatial_blend;
                    entry.spatial_blend_scalar = src.params.spatial_blend_scalar;
                    entry.spatial_blend_curve_has_3d =
                        src.params.spatial_blend_curve.iter().any(|v| !(*v <= 0.0));
                }
            }
            let mut scratch = DrainScratch::new();
            publish_after_mixer_update(
                &mut mixer,
                &self.published,
                &self.config_snapshot,
                &self.clock,
                &mut scratch,
                false,
                None,
                true,
            );
            return i32::from(admitted);
        }
        // Lock-free path for real-time audio mode and re-entrant audio callbacks:
        // validate admission against ClipStore + PublishedState (without nesting locks), update
        // optimistic state, and enqueue onto `cmd_queue` atomically under `published.write()`.
        let speaker_mode = self.config_snapshot.speaker_mode.load(Ordering::Acquire);
        let has_active_ambi = self
            .config_snapshot
            .has_active_ambisonic
            .load(Ordering::Acquire);
        let rate = self
            .config_snapshot
            .sample_rate
            .load(Ordering::Acquire)
            .max(1);
        let now = self.clock.frames();
        loop {
            let (admission_params, main_clip) = {
                let pub_state = self.published.read().unwrap_or_else(|e| e.into_inner());
                match pub_state.sources.get(&handle) {
                    Some(entry) if !entry.released => (entry.as_admission_params(), entry.clip),
                    _ => (SourceParams::default(), 0),
                }
            };
            let target_clip = match cmd.kind {
                command::PLAY_ONE_SHOT => cmd.clip,
                command::PLAY | command::SEEK | command::UNPAUSE => main_clip,
                _ => 0,
            };
            let (clip_exists, clip_frames, clip_channels, clip_rejected) = if target_clip != 0 {
                let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
                let clip = store.clip(target_clip);
                let rejected = match cmd.kind {
                    command::PLAY | command::PLAY_ONE_SHOT | command::UNPAUSE => {
                        Mixer::input_mode_rejects_clip(
                            &admission_params,
                            self.output_rules.multichannel_voices,
                            speaker_mode,
                            has_active_ambi,
                            clip,
                        )
                    }
                    _ => false,
                };
                (
                    clip.is_some(),
                    clip.map_or(0, |c| c.frames),
                    clip.map_or(0, |c| c.channels),
                    rejected,
                )
            } else {
                (false, 0, 0, false)
            };
            let mut pub_state = self.published.write().unwrap_or_else(|e| e.into_inner());
            // Re-verify `clip` / 2D status did not change between `ClipStore` read and `published.write()`.
            let current_clip = pub_state
                .sources
                .get(&handle)
                .filter(|e| !e.released)
                .map_or(0, |e| e.clip);
            let current_two_d = pub_state
                .sources
                .get(&handle)
                .filter(|e| !e.released)
                .is_none_or(PublishedSource::is_two_d);
            let clip_changed = matches!(cmd.kind, command::PLAY | command::SEEK | command::UNPAUSE)
                && current_clip != main_clip;
            let two_d_changed = matches!(
                cmd.kind,
                command::PLAY | command::PLAY_ONE_SHOT | command::SEEK | command::UNPAUSE
            ) && current_two_d != (admission_params.spatial_blend <= 0.0);
            if clip_changed || two_d_changed {
                drop(pub_state);
                continue;
            }
            if clip_rejected {
                return mixer::INPUT_UNSUPPORTED;
            }
            let entry = pub_state.sources.entry(handle).or_default();
            let admitted = match cmd.kind {
                command::PLAY => {
                    entry.state.main == voice_state::PAUSED
                        || (entry.clip == 0 && (entry.flags & source_flags::FILTER) != 0)
                        || clip_exists
                }
                command::PLAY_ONE_SHOT => clip_exists,
                command::STOP
                | command::STOP_MAIN
                | command::PAUSE
                | command::UNPAUSE
                | command::SEEK
                | command::SET_SCHEDULED_START
                | command::SET_SCHEDULED_END
                | command::RESET_COMPONENTS => true,
                _ => false,
            };
            entry.in_flight += 1;
            entry.released = false;
            match cmd.kind {
                command::PLAY if admitted => {
                    if entry.state.main == voice_state::PAUSED {
                        entry.state.main = voice_state::PLAYING;
                    } else {
                        let start_at = if cmd.time < 0.0 {
                            now + self.output_rules.scheduled_frame(-cmd.time, rate)
                        } else {
                            self.output_rules.scheduled_frame(cmd.time, rate).max(now)
                        };
                        entry.state.main = if start_at > now {
                            voice_state::SCHEDULED
                        } else {
                            voice_state::PLAYING
                        };
                        entry.state.has_channel = 1;
                        entry.state.is_virtual = 0;
                        entry.active_main_clip = entry.clip;
                    }
                }
                command::PLAY => {
                    entry.state.main = voice_state::NONE;
                    entry.state.has_channel = 0;
                    entry.active_main_clip = 0;
                }
                command::STOP => {
                    entry.state.main = voice_state::NONE;
                    entry.state.one_shots = 0;
                    entry.state.has_channel = 0;
                    entry.state.position = 0.0;
                    entry.active_main_clip = 0;
                    entry.active_multichannel_one_shot = false;
                }
                command::STOP_MAIN => {
                    entry.state.main = voice_state::NONE;
                    entry.state.has_channel = 0;
                    entry.state.position = 0.0;
                    entry.active_main_clip = 0;
                }
                command::PAUSE => {
                    if entry.state.main == voice_state::PLAYING
                        || entry.state.main == voice_state::SCHEDULED
                    {
                        entry.state.main = voice_state::PAUSED;
                    }
                }
                command::UNPAUSE => {
                    if entry.state.main == voice_state::PAUSED {
                        entry.state.main = voice_state::PLAYING;
                    }
                }
                command::PLAY_ONE_SHOT if admitted => {
                    entry.state.one_shots += 1;
                    entry.state.is_virtual = 0;
                    if clip_channels > 2 {
                        entry.active_multichannel_one_shot = true;
                    }
                }
                command::SEEK => {
                    let pos = cmd.time.clamp(0.0, clip_frames as f64);
                    entry.state.position = pos;
                }
                _ => {}
            }
            // Push while holding `published.write()` so PublishedState order == cmd_queue FIFO order.
            self.cmd_queue.push(AudioCommand::SourceCommand {
                handle,
                command: cmd,
            });
            return i32::from(admitted);
        }
    }

    pub fn source_state(&self, handle: u64) -> AudioSourceState {
        if !self.has_device() && !in_audio_callback() {
            return self.mixer().source_state(handle);
        }
        let pub_state = self.published.read().unwrap_or_else(|e| e.into_inner());
        pub_state
            .sources
            .get(&handle)
            .filter(|e| !e.released)
            .map_or_else(AudioSourceState::default, |e| e.state)
    }

    pub fn release_source(&self, handle: u64) {
        let mut pub_state = self.published.write().unwrap_or_else(|e| e.into_inner());
        let entry = pub_state.sources.entry(handle).or_default();
        entry.in_flight += 1;
        entry.released = true;
        entry.state = AudioSourceState::default();
        entry.active_main_clip = 0;
        entry.active_multichannel_one_shot = false;
        entry.input_rejected = false;
        // Push while holding `published.write()` so PublishedState order == cmd_queue FIFO order.
        self.cmd_queue.push(AudioCommand::ReleaseSource { handle });
    }

    pub fn configure_group(&self, spec: effects::GroupSpec) -> Result<()> {
        if in_audio_callback() {
            anyhow::bail!("AudioMixer group topology cannot be configured from an audio callback");
        }
        self.mixer().configure_group(spec)
    }

    pub fn update_group(&self, handle: u64, gain: f32, pitch: f32) {
        self.cmd_queue.push(AudioCommand::UpdateGroup {
            handle,
            gain,
            pitch,
        });
    }

    pub fn output_data(&self, handle: u64, channel: usize, out: &mut [f32], window: i32) -> bool {
        if handle == 0 {
            self.listener_output_wanted.store(true, Ordering::Release);
            Mixer::output_data_from_ring(&self.listener_output, channel, out, window);
            return true;
        }
        if !self.has_device() && !in_audio_callback() {
            let mut mixer = self.mixer();
            let ok = mixer.output_data(handle, channel, out, window);
            if ok && let Some(ring) = mixer.source_output_ring(handle) {
                self.published
                    .write()
                    .unwrap_or_else(|e| e.into_inner())
                    .source_rings
                    .entry(handle)
                    .or_insert(ring);
            }
            return ok;
        }
        let ring = {
            let pub_state = self.published.read().unwrap_or_else(|e| e.into_inner());
            if !pub_state.sources.get(&handle).is_some_and(|e| !e.released) {
                return false;
            }
            pub_state.source_rings.get(&handle).cloned()
        };
        let ring = match ring {
            Some(ring) => ring,
            None => {
                let mut pub_state = self.published.write().unwrap_or_else(|e| e.into_inner());
                if !pub_state.sources.get(&handle).is_some_and(|e| !e.released) {
                    return false;
                }
                if let Some(existing) = pub_state.source_rings.get(&handle) {
                    existing.clone()
                } else {
                    let ring = SharedRing::new();
                    pub_state.source_rings.insert(handle, ring.clone());
                    self.cmd_queue.push(AudioCommand::AttachOutputRing {
                        handle,
                        ring: ring.clone(),
                    });
                    ring
                }
            }
        };
        Mixer::output_data_from_ring(&ring, channel, out, window);
        true
    }

    pub fn microphone_devices(&self) -> Vec<String> {
        if self.settings.disable_audio {
            return Vec::new();
        }
        self.microphone.devices()
    }

    pub fn microphone_caps(&self, device_name: Option<&str>) -> (i32, i32) {
        if self.settings.disable_audio {
            return (0, 0);
        }
        self.microphone.device_caps(device_name)
    }

    pub fn microphone_start(
        &self,
        device_name: Option<&str>,
        looping: bool,
        length_sec: i32,
        frequency: i32,
        clip_handle: u64,
    ) -> Result<microphone::StartedRecording, String> {
        if self.settings.disable_audio {
            return Err(format!(
                "Couldn't acquire device ID for device name {}",
                device_name.unwrap_or("")
            ));
        }
        self.microphone.start(
            device_name,
            looping,
            length_sec,
            frequency,
            clip_handle,
            self.clip_store.clone(),
        )
    }

    pub fn microphone_end(&self, device_name: Option<&str>) {
        self.microphone.end(device_name);
    }

    pub fn microphone_is_recording(&self, device_name: Option<&str>) -> bool {
        if self.settings.disable_audio {
            return false;
        }
        self.microphone.is_recording(device_name)
    }

    pub fn microphone_is_any_recording(&self) -> bool {
        if self.settings.disable_audio {
            return false;
        }
        self.microphone.is_any_recording()
    }

    pub fn microphone_position(&self, device_name: Option<&str>) -> i32 {
        if self.settings.disable_audio {
            return 0;
        }
        self.microphone.position(device_name)
    }

    /// Registers a native library's `UnityGetAudioEffectDefinitions` export.
    ///
    /// # Safety
    /// `get_defs` must be a valid `UnityGetAudioEffectDefinitions` function pointer.
    pub unsafe fn register_audio_plugin(&self, get_defs: *const std::ffi::c_void) -> usize {
        if in_audio_callback() {
            return 0;
        }
        let mut mixer = self.mixer();
        let count = unsafe { mixer.register_audio_plugin(get_defs) };
        self.config_snapshot.store(&mixer);
        let meta = PluginMetadataCache::from_registry(&mixer.plugins);
        drop(mixer);
        *self.plugin_meta.write().unwrap_or_else(|e| e.into_inner()) = meta;
        count
    }

    pub fn spatializer_plugin_names(&self) -> Vec<String> {
        self.plugin_meta
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .spatializer_names
            .clone()
    }

    pub fn spatializer_plugin_name(&self) -> String {
        self.plugin_meta
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .spatializer_name
            .clone()
    }

    pub fn set_spatializer_plugin_name(&self, name: &str) -> bool {
        if in_audio_callback() {
            return false;
        }
        let mut mixer = self.mixer();
        let ok = mixer.set_spatializer_plugin_name(name);
        self.config_snapshot.store(&mixer);
        let meta = PluginMetadataCache::from_registry(&mixer.plugins);
        drop(mixer);
        *self.plugin_meta.write().unwrap_or_else(|e| e.into_inner()) = meta;
        ok
    }

    pub fn source_set_spatialize(&self, handle: u64, spatialize: bool) {
        self.cmd_queue
            .push(AudioCommand::SourceSetSpatialize { handle, spatialize });
    }

    pub fn set_spatializer_float(&self, handle: u64, index: i32, value: f32) -> bool {
        if in_audio_callback() {
            return false;
        }
        self.mixer().set_spatializer_float(handle, index, value)
    }

    pub fn get_spatializer_float(&self, handle: u64, index: i32) -> Option<f32> {
        if in_audio_callback() {
            return None;
        }
        self.mixer().get_spatializer_float(handle, index)
    }

    pub fn set_ambisonic_float(&self, handle: u64, index: i32, value: f32) -> bool {
        if in_audio_callback() {
            return false;
        }
        self.mixer().set_ambisonic_float(handle, index, value)
    }

    pub fn get_ambisonic_float(&self, handle: u64, index: i32) -> Option<f32> {
        if in_audio_callback() {
            return None;
        }
        self.mixer().get_ambisonic_float(handle, index)
    }

    pub fn mixer_effect_names(&self) -> Vec<String> {
        self.plugin_meta
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .mixer_effect_names
            .clone()
    }

    pub fn mixer_effect_params(&self, name: &str) -> Option<Vec<plugin::ParamDef>> {
        self.plugin_meta
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .mixer_effect_params
            .get(name)
            .cloned()
    }

    pub fn mixer_effect_can_be_sidechain_target(&self, name: &str) -> bool {
        self.plugin_meta
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .sidechain_targets
            .contains(name)
    }

    pub fn mixer_effect_get_float_buffer_into(
        &self,
        group_handle: u64,
        effect_id: &str,
        name: &str,
        out: &mut [f32],
    ) -> bool {
        if in_audio_callback() {
            return false;
        }
        self.mixer()
            .effect_get_float_buffer(group_handle, effect_id, name, out)
    }

    pub fn dsp_time(&self) -> f64 {
        self.clock.seconds()
    }

    pub fn set_callback(&self, callback: Option<Callback>) {
        self.callback.store(callback);
        if !self.has_device() && !in_audio_callback() {
            self.mixer().set_callback(callback);
        } else {
            self.cmd_queue.push(AudioCommand::SetCallback(callback));
        }
    }

    pub fn capture_start(&self) -> bool {
        if in_audio_callback() {
            return false;
        }
        // Finish any device block, including its clock update, before handing the mixer to capture.
        let _mixer = self.mixer();
        let started = !self.capturing.swap(true, Ordering::AcqRel);
        if started {
            *self.capture_pending.lock().unwrap() = 0.0;
        }
        started
    }

    pub fn capture_stop(&self) -> bool {
        self.capturing.swap(false, Ordering::AcqRel)
    }

    pub fn capture_sample_count(&self, delta_time: f32) -> u32 {
        if !self.capturing.load(Ordering::Acquire) {
            return 0;
        }
        let pending = *self.capture_pending.lock().unwrap();
        let buffer_size = self.config_snapshot.buffer_size.load(Ordering::Acquire);
        let sample_rate = self.config_snapshot.sample_rate.load(Ordering::Acquire);
        let block = buffer_size.max(1) as f64;
        (((pending + sample_rate as f64 * delta_time as f64).max(0.0) / block).floor() * block)
            as u32
    }

    pub fn capture_render(
        &self,
        length: usize,
        sinks: Vec<capture::SinkRequest>,
        delta_time: f32,
    ) -> Result<capture::Output> {
        if in_audio_callback() || !self.capturing.load(Ordering::Acquire) {
            return Ok(capture::Output::default());
        }
        let mut mixer = self.mixer();
        let output = mixer.capture(length, sinks)?;
        let mut pending = self.capture_pending.lock().unwrap();
        *pending = (*pending + mixer.config.sample_rate as f64 * delta_time as f64).max(0.0)
            - (length / mixer.config.output_channels()) as f64;
        let mut scratch = DrainScratch::new();
        publish_after_mixer_update(
            &mut mixer,
            &self.published,
            &self.config_snapshot,
            &self.clock,
            &mut scratch,
            false,
            None,
            true,
        );
        Ok(output)
    }

    /// The virtual device's time at the start of a frame: the real time since the last frame
    /// began, in whole dsp buffers (the rest is owed to the next one), so that the frame's
    /// scripts read a dsp clock that has already counted it, as the Editor's audio thread has
    /// (tests/projects/dspclock). A real device keeps its own time; capture stops the clock.
    pub fn advance(&self, delta_time: f64) {
        if in_audio_callback() || self.has_device() || self.capturing.load(Ordering::Acquire) {
            return;
        }
        let mut mixer = self.mixer();
        let rate = mixer.config.sample_rate as f64;
        let buffer = mixer.config.buffer_size.max(1) as usize;
        let mut owed = self.owed.lock().unwrap();
        *owed += delta_time.max(0.0);
        let buffers = (*owed * rate / buffer as f64).floor() as usize;
        if buffers > 0 {
            mixer.advance_virtual(buffers * buffer);
            *owed -= (buffers * buffer) as f64 / rate;
        }
        let mut scratch = DrainScratch::new();
        publish_after_mixer_update(
            &mut mixer,
            &self.published,
            &self.config_snapshot,
            &self.clock,
            &mut scratch,
            false,
            None,
            true,
        );
    }

    /// Once per frame: the listener (the virtual device's time is [`Engine::advance`]'s).
    pub fn frame(&self, packet: &AudioFramePacket) -> AudioStatus {
        let virtual_device = !self.has_device();
        // SAFETY: native_api passes a packet whose pointers are valid for this call.
        let listener_filters =
            unsafe { mixer::decode_listener_filters(packet) }.map_err(|e| format!("{e:#}"));
        let update = FrameUpdate {
            listener: spatial::Listener {
                position: packet.listener_position,
                forward: packet.listener_forward,
                up: packet.listener_up,
                velocity: packet.listener_velocity,
            },
            listener_matrix: packet.listener_matrix,
            listener_volume: packet.listener_volume.max(0.0),
            flags: packet.flags,
            listener_plan: u64::from(packet.listener_plan),
            listener_filters,
            zone: packet.zone,
        };
        if virtual_device && !in_audio_callback() {
            let status = {
                let mut mixer = self.mixer();
                apply_frame_update(&mut mixer, update, None);
                let mut scratch = DrainScratch::new();
                publish_after_mixer_update(
                    &mut mixer,
                    &self.published,
                    &self.config_snapshot,
                    &self.clock,
                    &mut scratch,
                    false,
                    None,
                    true,
                );
                AudioStatus {
                    dsp_time: mixer.dsp_time(),
                    sample_rate: mixer.config.sample_rate as i32,
                    buffer_size: mixer.config.buffer_size as i32,
                    speaker_mode: mixer.config.speaker_mode,
                    device: 0,
                    real_voices: mixer.config.real_voices as i32,
                    playing_sources: mixer.playing_sources() as i32,
                }
            };
            self.cmd_queue.reclaim_overflow();
            self.reclaim_retired_payloads();
            dispatch_completed_stream_tokens(&self.published, &self.callback);
            return status;
        }
        self.cmd_queue.push(AudioCommand::Frame(update));
        if !in_audio_callback() {
            self.cmd_queue.reclaim_overflow();
            self.reclaim_retired_payloads();
            dispatch_completed_stream_tokens(&self.published, &self.callback);
        }
        AudioStatus {
            dsp_time: self.clock.seconds(),
            sample_rate: self.config_snapshot.sample_rate.load(Ordering::Acquire) as i32,
            buffer_size: self.config_snapshot.buffer_size.load(Ordering::Acquire) as i32,
            speaker_mode: self.config_snapshot.speaker_mode.load(Ordering::Acquire),
            device: (!virtual_device) as i32,
            real_voices: self.config_snapshot.real_voices.load(Ordering::Acquire) as i32,
            playing_sources: self.config_snapshot.playing_sources.load(Ordering::Acquire) as i32,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use protocol::{AudioSourceCommand, command, voice_state};

    pub(super) mod allocations {
        use std::{
            alloc::{GlobalAlloc, Layout, System},
            cell::Cell,
        };
        thread_local! {
            static COUNT: Cell<Option<u64>> = const { Cell::new(None) };
        }
        struct Allocator;
        #[global_allocator]
        static ALLOCATOR: Allocator = Allocator;
        unsafe impl GlobalAlloc for Allocator {
            unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
                let _ = COUNT.try_with(|count| {
                    if let Some(n) = count.get() {
                        count.set(Some(n + 1));
                    }
                });
                unsafe { System.alloc(layout) }
            }
            unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
                unsafe { System.dealloc(ptr, layout) }
            }
            unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, size: usize) -> *mut u8 {
                let _ = COUNT.try_with(|count| {
                    if let Some(n) = count.get() {
                        count.set(Some(n + 1));
                    }
                });
                unsafe { System.realloc(ptr, layout, size) }
            }
        }
        pub fn start() {
            COUNT.with(|count| count.set(Some(0)));
        }
        pub fn finish() -> u64 {
            COUNT.with(|count| count.replace(None).unwrap())
        }
    }

    #[test]
    fn first_and_repeated_reset_renders_allocate_nothing_with_routing_and_filters() {
        static FILTERS: AtomicU32 = AtomicU32::new(0);
        static GROUPS: AtomicU32 = AtomicU32::new(0);
        extern "C" fn callback(kind: i32, _: u64, data: *mut f32, _: i32, _: i32, _: i64) {
            if kind == protocol::callback::PREPARE_RENDER_BUFFER {
                // SAFETY: preparation lends one writable success value on the caller.
                unsafe {
                    *data = 1.0;
                }
            }
            if kind == protocol::callback::SOURCE_FILTER {
                FILTERS.fetch_add(1, Ordering::Relaxed);
            }
            if kind == protocol::callback::GROUP_OUTPUT {
                GROUPS.fetch_add(1, Ordering::Relaxed);
            }
        }
        // Mono and 5.1 also lend the scripts layout-sized buffers (on an eight-channel device).
        for speaker_mode in [
            mixer::speaker_mode::STEREO,
            mixer::speaker_mode::MONO,
            mixer::speaker_mode::MODE_5POINT1,
        ] {
            let engine = Engine::with_virtual_channels(
                ProjectAudioSettings {
                    dsp_buffer_size: 2048,
                    speaker_mode,
                    ..Default::default()
                },
                false,
                mixer::MAX_OUTPUT_CHANNELS,
            );
            assert_eq!(engine.mixer().config.speaker_mode, speaker_mode);
            for iteration in 0..3 {
                let before_filters = FILTERS.load(Ordering::Relaxed);
                let before_groups = GROUPS.load(Ordering::Relaxed);
                {
                    let mut mixer = engine.mixer();
                    mixer.set_callback(Some(callback));
                    mixer.listener_filter = true;
                    mixer.configure_group(serde_json::from_value(serde_json::json!({
                    "handle": 4, "mixer": 4, "parent": 0, "muted": false, "bypass": false, "observe": true, "effects": []
                })).unwrap()).unwrap();
                    mixer.add_clip(1, Clip::new(1, 48000, vec![0.125; 48000]));
                    mixer.update_source(
                        9,
                        SourceParams {
                            clip: 1,
                            group: 4,
                            flags: protocol::source_flags::FILTER | protocol::source_flags::LOOP,
                            ..Default::default()
                        },
                    );
                    mixer.command(
                        9,
                        &AudioSourceCommand {
                            kind: command::PLAY,
                            ..Default::default()
                        },
                    );
                    mixer.add_clip(
                        2,
                        Clip {
                            channels: 1,
                            rate: 48000,
                            frames: 5000,
                            stream: true,
                            ..Default::default()
                        },
                    );
                    mixer.update_source(
                        10,
                        SourceParams {
                            clip: 2,
                            group: 4,
                            pitch: -3.0,
                            flags: protocol::source_flags::LOOP,
                            ..Default::default()
                        },
                    );
                    mixer.command(
                        10,
                        &AudioSourceCommand {
                            kind: command::PLAY,
                            ..Default::default()
                        },
                    );
                    mixer.update_source(
                        11,
                        SourceParams {
                            group: 4,
                            flags: protocol::source_flags::FILTER,
                            ..Default::default()
                        },
                    );
                    mixer.command(
                        11,
                        &AudioSourceCommand {
                            kind: command::PLAY,
                            ..Default::default()
                        },
                    );
                    mixer.update_suspension();
                    if iteration == 2 {
                        mixer.add_clip(3, Clip::new(1, 48000, vec![0.25]));
                        for _ in 0..4 {
                            mixer.command(
                                9,
                                &AudioSourceCommand {
                                    kind: command::PLAY_ONE_SHOT,
                                    clip: 3,
                                    volume_scale: 1.0,
                                    ..Default::default()
                                },
                            );
                        }
                        mixer.update_suspension();
                        mixer.render(&mut [0.0; 512], 2);
                        mixer.command(
                            9,
                            &AudioSourceCommand {
                                kind: command::PLAY_ONE_SHOT,
                                clip: 3,
                                volume_scale: 1.0,
                                ..Default::default()
                            },
                        );
                        mixer.update_suspension();
                    }
                }
                assert!(engine.capture_start());
                assert!(engine.reset_with_capture_tail(engine.configuration(), true));
                assert!(FILTERS.load(Ordering::Relaxed) > before_filters);
                assert!(GROUPS.load(Ordering::Relaxed) > before_groups);
                let worker = engine.reset_worker.lock().unwrap();
                assert_eq!(
                    worker.as_ref().unwrap().allocations.load(Ordering::Relaxed),
                    0,
                    "speaker mode {speaker_mode}"
                );
            }
        }
    }

    #[test]
    fn managed_preparation_failure_preserves_capture_clock_and_playback() {
        static ALLOW: AtomicBool = AtomicBool::new(false);
        static DELIVERED: AtomicU32 = AtomicU32::new(0);
        extern "C" fn callback(kind: i32, _: u64, data: *mut f32, _: i32, _: i32, _: i64) {
            if kind == protocol::callback::PREPARE_RENDER_BUFFER && ALLOW.load(Ordering::Relaxed) {
                // SAFETY: preparation lends one writable success value on the caller.
                unsafe {
                    *data = 1.0;
                }
            }
            if kind == protocol::callback::LISTENER_FILTER {
                DELIVERED.fetch_add(1, Ordering::Relaxed);
            }
        }
        let engine = Engine::new(ProjectAudioSettings::default(), false);
        {
            let mut mixer = engine.mixer();
            mixer.set_callback(Some(callback));
            mixer.listener_filter = true;
            mixer.add_clip(1, Clip::new(1, 48000, vec![0.125; 48000]));
            mixer.update_source(
                9,
                SourceParams {
                    clip: 1,
                    ..Default::default()
                },
            );
            mixer.command(
                9,
                &AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                },
            );
            mixer.update_suspension();
        }
        let before = engine.configuration();
        let requested = AudioConfiguration {
            sample_rate: 44100,
            ..before
        };
        assert!(engine.capture_start());
        assert!(!engine.reset_with_capture_tail(requested, true));
        assert_eq!(engine.configuration(), before);
        assert_eq!(engine.dsp_time(), 0.0);
        assert!(engine.capturing.load(Ordering::Acquire));
        assert_eq!(engine.mixer().source_state(9).main, voice_state::PLAYING);
        assert_eq!(DELIVERED.load(Ordering::Relaxed), 0);
        ALLOW.store(true, Ordering::Relaxed);
        assert!(engine.reset_with_capture_tail(requested, true));
        assert_eq!(engine.configuration(), requested);
        assert!(!engine.capturing.load(Ordering::Acquire));
        assert_eq!(engine.mixer().source_state(9).main, voice_state::NONE);
        assert_eq!(DELIVERED.load(Ordering::Relaxed), 1);
    }

    #[test]
    fn capture_start_waits_for_the_in_flight_mixer_and_clock_update() {
        use std::{sync::mpsc, time::Duration};

        let engine = Arc::new(Engine::new(ProjectAudioSettings::default(), false));
        let mut mixer = engine.mixer();
        let (entered_tx, entered_rx) = mpsc::channel();
        let (started_tx, started_rx) = mpsc::channel();
        let capture = engine.clone();
        let thread = std::thread::spawn(move || {
            entered_tx.send(()).unwrap();
            let started = capture.capture_start();
            started_tx.send((started, capture.dsp_time())).unwrap();
        });
        entered_rx.recv_timeout(Duration::from_secs(5)).unwrap();
        let early = started_rx.recv_timeout(Duration::from_millis(100));
        let flag_during_device_block = engine.capturing.load(Ordering::Acquire);
        mixer.render(&mut vec![0.0; 2048], 2);
        engine.clock.store(&mixer);
        let completed_device_time = engine.dsp_time();
        drop(mixer);
        let started = match early {
            Ok(value) => value,
            Err(_) => started_rx.recv_timeout(Duration::from_secs(5)).unwrap(),
        };
        thread.join().unwrap();
        assert!(
            early.is_err(),
            "capture returned while the device still owned the mixer"
        );
        assert!(!flag_during_device_block);
        assert!(started.0);
        assert!(completed_device_time > 0.0);
        assert_eq!(started.1, completed_device_time);
    }

    #[test]
    fn offline_capture_preserves_native_partial_buffers_and_pending_sample_counts() {
        let reference = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/mixerfilters/Reference/unity-6000.0.71f1/renderer-api");
        let header: serde_json::Value =
            serde_json::from_slice(&std::fs::read(reference.join("capture.json")).unwrap())
                .unwrap();
        let engine = Engine::new(
            ProjectAudioSettings {
                sample_rate: 48000,
                ..Default::default()
            },
            false,
        );
        assert!(!engine.capture_stop());
        assert!(engine.capture_start());
        assert!(!engine.capture_start());
        // The measured property round trip truncates the requested duration at the existing
        // rational-time tick rate. Keep the exact float passed to AudioRenderer after that view.
        let ticks = ((1024.0f32 / 48000.0) as f64 * 141120000.0) as i64;
        let duration = (ticks as f64 / 141120000.0) as f32;
        let restored_ticks = (duration as f64 * 141120000.0) as i64;
        let duration = (restored_ticks as f64 / 141120000.0) as f32;
        assert_eq!(
            engine.capture_sample_count(duration),
            header["count.started"].as_u64().unwrap() as u32
        );
        for length in [0, 1, 2, 2046, 2047, 2048, 2049, 2050, 4096] {
            let mut actual = vec![123.0; length];
            let output = engine.capture_render(length, Vec::new(), duration).unwrap();
            assert!(output.ok);
            actual[..output.samples.len()].copy_from_slice(&output.samples);
            let expected = std::fs::read(reference.join(format!("render_{length}.f32"))).unwrap();
            let failures: Vec<_> = expected
                .chunks_exact(4)
                .zip(actual)
                .enumerate()
                .filter_map(|(i, (bytes, value))| {
                    let native = f32::from_le_bytes(bytes.try_into().unwrap());
                    (value != native).then_some((i, native, value))
                })
                .collect();
            assert!(
                failures.is_empty(),
                "length {length}, every failing (sample, Native, engine): {failures:?}"
            );
            assert_eq!(
                engine.capture_sample_count(duration),
                header[format!("count.{length}")].as_u64().unwrap() as u32
            );
        }
        assert!(engine.capture_stop());
        assert!(!engine.capture_stop());
    }

    #[test]
    fn requests_above_the_driver_capabilities_run_at_them() {
        use mixer::speaker_mode::*;
        let modes = [
            MONO,
            STEREO,
            QUAD,
            SURROUND,
            MODE_5POINT1,
            MODE_7POINT1,
            PROLOGIC,
        ];
        // Device channels -> (capabilities, active layout per requested mode), as recorded.
        for (device, capabilities, active) in [
            (1, STEREO, [1, 2, 2, 2, 2, 2, 7]),
            (2, STEREO, [1, 2, 2, 2, 2, 2, 7]),
            (3, STEREO, [1, 2, 2, 2, 2, 2, 7]),
            (4, QUAD, [1, 2, 3, 3, 3, 3, 7]),
            (5, STEREO, [1, 2, 2, 2, 2, 2, 7]),
            (6, MODE_5POINT1, [1, 2, 3, 4, 5, 5, 7]),
            (7, STEREO, [1, 2, 2, 2, 2, 2, 7]),
            (8, MODE_7POINT1, [1, 2, 3, 4, 5, 6, 7]),
        ] {
            assert_eq!(driver_capabilities(device), capabilities);
            for (requested, active) in modes.into_iter().zip(active) {
                assert_eq!(
                    active_speaker_mode(requested, device),
                    active,
                    "{device} {requested}"
                );
            }
        }
    }

    #[test]
    fn reads_the_audio_manager() {
        let text = "AudioManager:\n  m_Volume: 0.5\n  Rolloff Scale: 2\n  Doppler Factor: 0\n  Default Speaker Mode: 1\n  m_SampleRate: 44100\n  m_DSPBufferSize: 1024\n  m_VirtualVoiceCount: 64\n  m_RealVoiceCount: 8\n  m_DisableAudio: 1\n  m_RequestedDSPBufferSize: 256\n";
        let value = unbound_yaml::parse_value(text).unwrap();
        let s = ProjectAudioSettings::from_value(value.get("AudioManager").unwrap());
        assert_eq!(s.volume, 0.5);
        assert_eq!(s.rolloff_scale, 2.0);
        assert_eq!(s.doppler_factor, 0.0);
        assert_eq!(s.speaker_mode, 1);
        assert_eq!(s.sample_rate, 44100);
        assert_eq!(s.dsp_buffer_size, 256);
        assert_eq!((s.virtual_voices, s.real_voices), (64, 8));
        assert!(s.disable_audio);
    }

    #[test]
    fn the_virtual_device_advances_in_whole_buffers() {
        let engine = Engine::new(
            ProjectAudioSettings {
                sample_rate: 1000,
                dsp_buffer_size: 100,
                ..ProjectAudioSettings::default()
            },
            false,
        );
        let packet = AudioFramePacket {
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            ..Default::default()
        };
        // Each frame's real time as it starts, in whole buffers, owing the rest to the next one.
        engine.advance(0.15);
        assert_eq!(engine.dsp_time(), 0.1);
        engine.advance(0.06);
        assert_eq!(engine.dsp_time(), 0.2);
        // The frame's audio update adds nothing, whatever its packet says.
        assert_eq!(
            engine
                .frame(&AudioFramePacket {
                    delta_time: 5.0,
                    ..packet
                })
                .dsp_time,
            0.2
        );
        engine.advance(0.25);
        assert_eq!(engine.dsp_time(), 0.4);
        engine.advance(0.06);
        assert_eq!(engine.dsp_time(), 0.5);
        engine.advance(-1.0);
        assert_eq!(engine.dsp_time(), 0.5);

        // A clip ends on the virtual clock.
        {
            let mut mixer = engine.mixer();
            mixer.add_clip(1, Clip::new(1, 1000, vec![0.0; 250]));
            mixer.update_source(
                9,
                SourceParams {
                    clip: 1,
                    ..SourceParams::default()
                },
            );
            mixer.command(
                9,
                &AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                },
            );
        }
        // Frames as the player loop runs them: the audio update of the frame that played it, then
        // the clock as each next frame starts and its audio update at its end.
        engine.frame(&packet);
        engine.advance(0.2);
        engine.frame(&packet);
        assert_eq!(engine.mixer().source_state(9).main, voice_state::PLAYING);
        engine.advance(0.1);
        engine.frame(&packet);
        assert_eq!(engine.mixer().source_state(9).main, voice_state::NONE);
    }

    #[test]
    fn measured_buffer_requests_survive_startup_and_reset() {
        let settings = ProjectAudioSettings {
            dsp_buffer_size: 32,
            ..Default::default()
        };
        let legacy = Engine::new(settings.clone(), false);
        assert_eq!(legacy.configuration().dsp_buffer_size, 64);
        let measured = Engine::new_with_output_rules(
            settings,
            false,
            unbound_compat::AudioOutputRules::for_version(unbound_compat::UnityVersion::new(
                6000, 0, 71,
            )),
        );
        assert_eq!(measured.configuration().dsp_buffer_size, 32);
        for size in [340, 8192, 32, 97] {
            let mut config = measured.configuration();
            config.dsp_buffer_size = size;
            assert!(measured.reset(config));
            assert_eq!(measured.configuration().dsp_buffer_size, size);
        }
    }

    #[test]
    fn reset_keeps_the_clock_and_stops_voices() {
        let engine = Engine::new(
            ProjectAudioSettings {
                sample_rate: 1000,
                dsp_buffer_size: 100,
                ..ProjectAudioSettings::default()
            },
            false,
        );
        engine.advance(1.0);
        let mut configuration = engine.configuration();
        assert_eq!(configuration.sample_rate, 1000);
        assert!(engine.capture_start());
        configuration.sample_rate = 2000;
        assert!(engine.reset(configuration));
        assert!(!engine.capturing.load(Ordering::Acquire));
        assert_eq!(engine.configuration().sample_rate, 2000);
        assert_eq!(engine.dsp_time(), 1.0);
    }

    #[test]
    fn reset_finishes_the_captured_old_buffer_before_reconfiguring() {
        static CALLER: Mutex<Option<std::thread::ThreadId>> = Mutex::new(None);
        static SAME_THREAD: AtomicBool = AtomicBool::new(true);
        *CALLER.lock().unwrap() = Some(std::thread::current().id());
        static FRAMES: AtomicU32 = AtomicU32::new(0);
        static SAMPLE: AtomicU32 = AtomicU32::new(0);
        extern "C" fn callback(kind: i32, _: u64, data: *mut f32, frames: i32, _: i32, _: i64) {
            if kind == protocol::callback::PREPARE_RENDER_BUFFER {
                // SAFETY: preparation lends one writable success value on the caller.
                unsafe {
                    *data = 1.0;
                }
            }
            if kind == protocol::callback::LISTENER_FILTER {
                SAME_THREAD.store(
                    *CALLER.lock().unwrap() == Some(std::thread::current().id()),
                    Ordering::Relaxed,
                );
                FRAMES.fetch_add(frames as u32, Ordering::Relaxed);
                // SAFETY: the mixer lends the complete output buffer for this callback.
                SAMPLE.store(
                    unsafe { *data.add((frames as usize - 1) * 2) }.to_bits(),
                    Ordering::Relaxed,
                );
            }
        }
        let engine = Engine::new(
            ProjectAudioSettings {
                sample_rate: 1000,
                dsp_buffer_size: 100,
                ..Default::default()
            },
            false,
        );
        {
            let mut mixer = engine.mixer();
            mixer.listener_filter = true;
            mixer.set_callback(Some(callback));
            mixer.add_clip(1, Clip::new(2, 1000, vec![0.125; 2000]));
            mixer.update_source(
                9,
                SourceParams {
                    clip: 1,
                    ..Default::default()
                },
            );
            mixer.command(
                9,
                &AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                },
            );
            mixer.update_suspension();
        }
        FRAMES.store(0, Ordering::Relaxed);
        SAMPLE.store(0, Ordering::Relaxed);
        assert!(engine.capture_start());
        let configuration = AudioConfiguration {
            sample_rate: 2000,
            ..engine.configuration()
        };
        assert!(engine.reset_with_capture_tail(configuration, true));
        assert!(!SAME_THREAD.load(Ordering::Relaxed));
        assert_eq!(FRAMES.load(Ordering::Relaxed), 100);
        assert_eq!(f32::from_bits(SAMPLE.load(Ordering::Relaxed)), 0.125);
        assert_eq!(engine.dsp_time(), 0.1);
        assert_eq!(engine.mixer().source_state(9).main, voice_state::NONE);
        assert!(!engine.capturing.load(Ordering::Acquire));
        // An ordinary reset has no captured output to finish.
        assert!(engine.reset_with_capture_tail(configuration, true));
        assert_eq!(FRAMES.load(Ordering::Relaxed), 100);
        assert_eq!(engine.dsp_time(), 0.1);
    }

    #[test]
    fn reset_rejects_oversized_chorus_before_changing_the_configuration() {
        let engine = Engine::new(ProjectAudioSettings::default(), false);
        engine
            .mixer()
            .configure_group(
                serde_json::from_value(serde_json::json!({
                    "handle": 1, "parent": 0, "muted": false, "bypass": false,
                    "effects": [{ "id": "chorus", "kind": "Chorus", "chorus": {
                        "dry": 0.5, "wet1": 0.5, "wet2": 0.5, "wet3": 0.5,
                        "delay": 40.0, "rate": 0.8, "depth": 0.03 } }]
                }))
                .unwrap(),
            )
            .unwrap();
        let before = engine.configuration();
        assert!(engine.capture_start());
        assert!(!engine.reset(AudioConfiguration {
            sample_rate: i32::MAX as u32,
            ..before
        }));
        assert_eq!(engine.configuration(), before);
        assert!(engine.capturing.load(Ordering::Acquire));
    }

    #[test]
    fn rejected_reset_buffer_preserves_capture_and_does_not_process_the_old_output() {
        let engine = Engine::new(ProjectAudioSettings::default(), false);
        engine
            .mixer()
            .configure_group(
                serde_json::from_value(serde_json::json!({
                    "handle": 1, "parent": 0, "muted": false, "bypass": false,
                    "effects": [{ "id": "chorus", "kind": "Chorus", "chorus": {
                        "dry": 0.5, "wet1": 0.5, "wet2": 0.5, "wet3": 0.5,
                        "delay": 40.0, "rate": 0.8, "depth": 0.03 } }]
                }))
                .unwrap(),
            )
            .unwrap();
        let before = engine.configuration();
        assert!(engine.capture_start());
        assert!(!engine.reset_with_capture_tail(
            AudioConfiguration {
                dsp_buffer_size: u32::MAX,
                ..before
            },
            true
        ));
        assert_eq!(engine.configuration(), before);
        assert_eq!(engine.dsp_time(), 0.0);
        assert!(engine.capturing.load(Ordering::Acquire));
    }

    #[test]
    fn oversized_closing_buffer_fails_without_allocating_or_changing_capture() {
        let engine = Engine::new(
            ProjectAudioSettings {
                dsp_buffer_size: u32::MAX,
                ..Default::default()
            },
            false,
        );
        assert!(engine.capture_start());
        let before = engine.configuration();
        let valid = AudioConfiguration {
            dsp_buffer_size: 1024,
            ..before
        };
        assert!(!engine.reset_with_capture_tail(valid, true));
        assert_eq!(engine.configuration(), before);
        assert_eq!(engine.dsp_time(), 0.0);
        assert!(engine.capturing.load(Ordering::Acquire));
        assert!(engine.capture_stop());
        assert!(engine.reset_with_capture_tail(valid, true));
        assert_eq!(engine.configuration().dsp_buffer_size, 1024);
    }

    #[test]
    fn reset_rejects_oversized_echo_before_changing_the_configuration() {
        let engine = Engine::new(ProjectAudioSettings::default(), false);
        for delay in [500.0, 5000.0] {
            let spec = serde_json::from_value(serde_json::json!({
                "handle": 1, "parent": 0, "muted": false, "bypass": false,
                "effects": [{ "id": "echo", "kind": "Echo", "delay": delay }]
            }))
            .unwrap();
            engine.mixer().configure_group(spec).unwrap();
            let before = engine.configuration();
            if !engine.capturing.load(Ordering::Acquire) {
                assert!(engine.capture_start());
            }
            assert!(!engine.reset(AudioConfiguration {
                sample_rate: i32::MAX as u32,
                ..before
            }));
            assert_eq!(engine.configuration(), before);
            assert!(engine.capturing.load(Ordering::Acquire));
        }
        assert!(engine.reset(AudioConfiguration {
            sample_rate: 44100,
            ..engine.configuration()
        }));
        assert_eq!(engine.configuration().sample_rate, 44100);
    }

    // ------------------------------------------------------------------ RT lock-free & re-entrancy tests

    static REENTRANT_TEST_LOCK: Mutex<()> = Mutex::new(());
    static REENTRANT_ENGINE: RwLock<Option<Arc<Engine>>> = RwLock::new(None);
    static REENTRANT_FILTER_CALLS: AtomicU32 = AtomicU32::new(0);
    static REENTRANT_PCM_CALLS: AtomicU32 = AtomicU32::new(0);
    static REENTRANT_SAW_PLAYING: AtomicBool = AtomicBool::new(false);
    static REENTRANT_RELEASE_ON_CALL: AtomicBool = AtomicBool::new(false);
    static REENTRANT_SLEEP_MS: AtomicU64 = AtomicU64::new(0);

    extern "C" fn reentrant_test_callback(
        kind: i32,
        handle: u64,
        data: *mut f32,
        frames: i32,
        channels: i32,
        _arg: i64,
    ) {
        let sleep_ms = REENTRANT_SLEEP_MS.load(Ordering::Acquire);
        if sleep_ms > 0 && kind == callback::SOURCE_FILTER {
            std::thread::sleep(std::time::Duration::from_millis(sleep_ms));
        }
        let engine = REENTRANT_ENGINE
            .read()
            .unwrap()
            .as_ref()
            .cloned()
            .expect("test engine installed");
        match kind {
            callback::SOURCE_FILTER => {
                let call = REENTRANT_FILTER_CALLS.fetch_add(1, Ordering::Relaxed);
                let _dsp = engine.dsp_time();
                let state = engine.source_state(handle);
                if state.main == voice_state::PLAYING {
                    REENTRANT_SAW_PLAYING.store(true, Ordering::Release);
                }
                // Re-entrantly mutate volume, pitch, group gain, clip data, and seek.
                let new_vol = if call % 2 == 0 { 0.5 } else { 0.25 };
                let _ = engine.update_source(
                    handle,
                    SourceParams {
                        clip: 1,
                        group: 5,
                        volume: new_vol,
                        pitch: 1.25,
                        flags: source_flags::FILTER
                            | source_flags::LOOP
                            | source_flags::KEEP_OUTPUT,
                        ..Default::default()
                    },
                );
                engine.update_group(5, 0.75, 1.0);
                let mut clip_sample = [0.0f32; 2];
                let _ = engine.clip_data(1, 0, &mut clip_sample, false);
                clip_sample[0] = 0.25;
                let _ = engine.clip_data(1, 0, &mut clip_sample, true);
                let mut out_probe = [0.0f32; 8];
                let _ = engine.output_data(handle, 0, &mut out_probe, -1);
                let _ = engine.output_data(0, 0, &mut out_probe, -1);
                let _ = engine.frame(&AudioFramePacket {
                    listener_volume: 1.0,
                    flags: frame_flags::HAS_LISTENER,
                    ..Default::default()
                });
                if REENTRANT_RELEASE_ON_CALL.load(Ordering::Acquire) {
                    engine.release_source(handle);
                    engine.release_clip(1);
                }
                if !data.is_null() && frames > 0 && channels > 0 {
                    let slice = unsafe {
                        std::slice::from_raw_parts_mut(data, (frames * channels) as usize)
                    };
                    for sample in slice {
                        *sample += 0.125;
                    }
                }
            }
            callback::PCM_READ => {
                REENTRANT_PCM_CALLS.fetch_add(1, Ordering::Relaxed);
                let _dsp = engine.dsp_time();
                let st = engine.source_state(10);
                if st.main == voice_state::PLAYING {
                    REENTRANT_SAW_PLAYING.store(true, Ordering::Release);
                }
                let _ = engine.update_source(
                    10,
                    SourceParams {
                        clip: handle,
                        group: 5,
                        volume: 0.8,
                        pitch: 1.0,
                        flags: source_flags::LOOP,
                        ..Default::default()
                    },
                );
                let _ = engine.source_command(
                    10,
                    AudioSourceCommand {
                        kind: command::SEEK,
                        time: 16.0,
                        ..Default::default()
                    },
                );
                engine.update_group(5, 0.9, 1.0);
                if REENTRANT_RELEASE_ON_CALL.load(Ordering::Acquire) {
                    engine.release_source(10);
                    engine.release_clip(handle);
                }
                if !data.is_null() && frames > 0 && channels > 0 {
                    let slice = unsafe {
                        std::slice::from_raw_parts_mut(data, (frames * channels) as usize)
                    };
                    slice.fill(0.2);
                }
            }
            _ => {}
        }
    }

    #[test]
    fn reentrant_source_filter_and_pcm_reader_callbacks_never_deadlock_realtime_or_virtual() {
        let _serial = REENTRANT_TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        for realtime_mode in [false, true] {
            REENTRANT_FILTER_CALLS.store(0, Ordering::Release);
            REENTRANT_PCM_CALLS.store(0, Ordering::Release);
            REENTRANT_SAW_PLAYING.store(false, Ordering::Release);
            REENTRANT_RELEASE_ON_CALL.store(false, Ordering::Release);
            REENTRANT_SLEEP_MS.store(0, Ordering::Release);

            let engine = Arc::new(Engine::new(
                ProjectAudioSettings {
                    sample_rate: 48000,
                    dsp_buffer_size: 256,
                    ..Default::default()
                },
                false,
            ));
            if realtime_mode {
                engine.has_device_flag.store(true, Ordering::Release);
                engine.mixer().discard_output = false;
            }
            *REENTRANT_ENGINE.write().unwrap() = Some(engine.clone());
            engine.set_callback(Some(reentrant_test_callback));
            engine.add_clip(1, Clip::new(1, 48000, vec![0.25; 48000]));
            engine.add_clip(
                2,
                Clip {
                    channels: 1,
                    rate: 48000,
                    frames: 8192,
                    stream: true,
                    ..Default::default()
                },
            );
            assert_eq!(
                engine.update_source(
                    9,
                    SourceParams {
                        clip: 1,
                        group: 5,
                        volume: 1.0,
                        pitch: 1.0,
                        flags: source_flags::FILTER
                            | source_flags::LOOP
                            | source_flags::KEEP_OUTPUT,
                        ..Default::default()
                    },
                ),
                0
            );
            assert_eq!(
                engine.update_source(
                    10,
                    SourceParams {
                        clip: 2,
                        group: 5,
                        volume: 1.0,
                        pitch: 1.0,
                        flags: source_flags::LOOP,
                        ..Default::default()
                    },
                ),
                0
            );
            assert_eq!(
                engine.source_command(
                    9,
                    AudioSourceCommand {
                        kind: command::PLAY,
                        ..Default::default()
                    },
                ),
                1
            );
            assert_eq!(
                engine.source_command(
                    10,
                    AudioSourceCommand {
                        kind: command::PLAY,
                        ..Default::default()
                    },
                ),
                1
            );
            // Submit voices via frame update.
            let _ = engine.frame(&AudioFramePacket {
                listener_volume: 1.0,
                flags: frame_flags::HAS_LISTENER,
                ..Default::default()
            });
            assert_eq!(engine.source_state(9).main, voice_state::PLAYING);
            assert_eq!(engine.source_state(10).main, voice_state::PLAYING);

            if realtime_mode {
                let mut render = engine.build_render_fn();
                let handle = std::thread::spawn(move || {
                    let mut out = vec![0.0f32; 512 * 2];
                    for _ in 0..4 {
                        render(&mut out, 2);
                    }
                    out
                });
                let out = handle.join().expect("RT render thread must not deadlock");
                assert!(out.iter().any(|&s| s.abs() > 0.01));
            } else {
                engine.advance(0.05);
            }

            assert!(REENTRANT_FILTER_CALLS.load(Ordering::Acquire) > 0);
            assert!(REENTRANT_PCM_CALLS.load(Ordering::Acquire) > 0);
            assert!(REENTRANT_SAW_PLAYING.load(Ordering::Acquire));
            assert!(engine.dsp_time() > 0.0);

            *REENTRANT_ENGINE.write().unwrap() = None;
        }
    }

    #[test]
    fn callback_releasing_source_and_clip_mid_render_resumes_safely() {
        let _serial = REENTRANT_TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        REENTRANT_FILTER_CALLS.store(0, Ordering::Release);
        REENTRANT_PCM_CALLS.store(0, Ordering::Release);
        REENTRANT_RELEASE_ON_CALL.store(true, Ordering::Release);
        REENTRANT_SLEEP_MS.store(0, Ordering::Release);

        let engine = Arc::new(Engine::new(
            ProjectAudioSettings {
                sample_rate: 48000,
                dsp_buffer_size: 256,
                ..Default::default()
            },
            false,
        ));
        engine.has_device_flag.store(true, Ordering::Release);
        engine.mixer().discard_output = false;
        *REENTRANT_ENGINE.write().unwrap() = Some(engine.clone());
        engine.set_callback(Some(reentrant_test_callback));
        engine.add_clip(1, Clip::new(1, 48000, vec![0.25; 48000]));
        engine.add_clip(
            2,
            Clip {
                channels: 1,
                rate: 48000,
                frames: 8192,
                stream: true,
                ..Default::default()
            },
        );
        engine.update_source(
            9,
            SourceParams {
                clip: 1,
                flags: source_flags::FILTER | source_flags::LOOP,
                ..Default::default()
            },
        );
        engine.update_source(
            10,
            SourceParams {
                clip: 2,
                flags: source_flags::LOOP,
                ..Default::default()
            },
        );
        engine.source_command(
            9,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        engine.source_command(
            10,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        let _ = engine.frame(&AudioFramePacket {
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            ..Default::default()
        });

        let mut render = engine.build_render_fn();
        let mut out = vec![0.0f32; 256 * 2];
        // First render triggers callbacks which release both sources and clips mid-render.
        render(&mut out, 2);
        assert!(REENTRANT_FILTER_CALLS.load(Ordering::Acquire) > 0);
        assert!(REENTRANT_PCM_CALLS.load(Ordering::Acquire) > 0);
        // Subsequent render drains the queued releases and produces clean silence with no panic.
        out.fill(99.0);
        render(&mut out, 2);
        assert!(out.iter().all(|&s| s == 0.0));
        assert_eq!(engine.source_state(9).main, voice_state::NONE);
        assert_eq!(engine.source_state(10).main, voice_state::NONE);

        REENTRANT_RELEASE_ON_CALL.store(false, Ordering::Release);
        *REENTRANT_ENGINE.write().unwrap() = None;
    }

    #[test]
    fn concurrent_main_thread_and_rt_audio_thread_stress_and_gc_stall_isolation() {
        let _serial = REENTRANT_TEST_LOCK
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        REENTRANT_FILTER_CALLS.store(0, Ordering::Release);
        REENTRANT_PCM_CALLS.store(0, Ordering::Release);
        REENTRANT_RELEASE_ON_CALL.store(false, Ordering::Release);
        REENTRANT_SLEEP_MS.store(0, Ordering::Release);

        let engine = Arc::new(Engine::new(
            ProjectAudioSettings {
                sample_rate: 48000,
                dsp_buffer_size: 256,
                ..Default::default()
            },
            false,
        ));
        engine.has_device_flag.store(true, Ordering::Release);
        engine.mixer().discard_output = false;
        *REENTRANT_ENGINE.write().unwrap() = Some(engine.clone());
        engine.set_callback(Some(reentrant_test_callback));
        engine.add_clip(1, Clip::new(1, 48000, vec![0.25; 48000]));
        engine.add_clip(
            2,
            Clip {
                channels: 1,
                rate: 48000,
                frames: 8192,
                stream: true,
                ..Default::default()
            },
        );
        engine.update_source(
            9,
            SourceParams {
                clip: 1,
                group: 5,
                flags: source_flags::FILTER | source_flags::LOOP | source_flags::KEEP_OUTPUT,
                ..Default::default()
            },
        );
        engine.update_source(
            10,
            SourceParams {
                clip: 2,
                group: 5,
                flags: source_flags::LOOP,
                ..Default::default()
            },
        );
        engine.source_command(
            9,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        engine.source_command(
            10,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        let _ = engine.frame(&AudioFramePacket {
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            ..Default::default()
        });

        let stop = Arc::new(AtomicBool::new(false));
        let rt_stop = stop.clone();
        let mut render = engine.build_render_fn();
        let rt_thread = std::thread::spawn(move || {
            let mut out = vec![0.0f32; 256 * 2];
            let mut blocks = 0u64;
            while !rt_stop.load(Ordering::Acquire) {
                render(&mut out, 2);
                blocks += 1;
            }
            blocks
        });

        // Concurrent main-thread + peer-thread mutations and queries against live RT thread.
        for i in 0..500u32 {
            engine.update_source(
                9,
                SourceParams {
                    clip: 1,
                    group: 5,
                    volume: (i % 10) as f32 * 0.1,
                    pitch: 0.5 + (i % 5) as f32 * 0.25,
                    flags: source_flags::FILTER | source_flags::LOOP | source_flags::KEEP_OUTPUT,
                    ..Default::default()
                },
            );
            engine.update_group(5, 0.5 + (i % 4) as f32 * 0.1, 1.0);
            let _ = engine.source_state(9);
            let _ = engine.source_state(10);
            let mut probe = [0.0f32; 16];
            let _ = engine.output_data(9, 0, &mut probe, -1);
            let _ = engine.clip_data(1, 0, &mut probe[..4], false);
            if i % 25 == 0 {
                let _ = engine.source_command(
                    9,
                    AudioSourceCommand {
                        kind: command::PAUSE,
                        ..Default::default()
                    },
                );
                assert_eq!(engine.source_state(9).main, voice_state::PAUSED);
                let _ = engine.source_command(
                    9,
                    AudioSourceCommand {
                        kind: command::UNPAUSE,
                        ..Default::default()
                    },
                );
                assert_eq!(engine.source_state(9).main, voice_state::PLAYING);
            }
            if i % 50 == 0 {
                let _ = engine.frame(&AudioFramePacket {
                    listener_volume: 1.0,
                    flags: frame_flags::HAS_LISTENER,
                    ..Default::default()
                });
            }
        }

        // Simulate a 40ms CoreCLR GC pause inside OnAudioFilterRead and prove the main thread
        // does not stall on the mixer render mutex.
        REENTRANT_SLEEP_MS.store(40, Ordering::Release);
        let before_calls = REENTRANT_FILTER_CALLS.load(Ordering::Acquire);
        let wait_start = std::time::Instant::now();
        while REENTRANT_FILTER_CALLS.load(Ordering::Acquire) == before_calls
            && wait_start.elapsed() < std::time::Duration::from_secs(2)
        {
            std::thread::yield_now();
        }
        let main_start = std::time::Instant::now();
        for _ in 0..50 {
            engine.update_source(
                9,
                SourceParams {
                    clip: 1,
                    group: 5,
                    volume: 0.75,
                    flags: source_flags::FILTER | source_flags::LOOP | source_flags::KEEP_OUTPUT,
                    ..Default::default()
                },
            );
            engine.update_group(5, 1.0, 1.0);
            let _ = engine.source_state(9);
            let _ = engine.dsp_time();
            let _ = engine.frame(&AudioFramePacket {
                listener_volume: 1.0,
                flags: frame_flags::HAS_LISTENER,
                ..Default::default()
            });
        }
        let main_elapsed = main_start.elapsed();
        REENTRANT_SLEEP_MS.store(0, Ordering::Release);
        stop.store(true, Ordering::Release);
        let blocks = rt_thread.join().unwrap();
        assert!(blocks > 0);
        assert!(
            main_elapsed < std::time::Duration::from_millis(25),
            "main thread stalled for {main_elapsed:?} during a 40ms audio callback pause"
        );

        *REENTRANT_ENGINE.write().unwrap() = None;
    }

    #[test]
    fn rt_command_drain_and_render_allocates_nothing_in_steady_state() {
        let engine = Engine::new(
            ProjectAudioSettings {
                sample_rate: 48000,
                dsp_buffer_size: 256,
                ..Default::default()
            },
            false,
        );
        engine.has_device_flag.store(true, Ordering::Release);
        engine.mixer().discard_output = false;
        engine.add_clip(1, Clip::new(1, 48000, vec![0.5; 48000]));
        engine.update_source(
            7,
            SourceParams {
                clip: 1,
                group: 2,
                volume: 0.8,
                flags: source_flags::LOOP | source_flags::KEEP_OUTPUT,
                ..Default::default()
            },
        );
        engine.update_group(2, 0.9, 1.0);
        engine.source_command(
            7,
            AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        let _ = engine.frame(&AudioFramePacket {
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            ..Default::default()
        });

        let mut render = engine.build_render_fn();
        let mut out = vec![0.0f32; 256 * 2];
        // Warmup first render to install source/group entries.
        render(&mut out, 2);

        // Enqueue steady-state mutations and verify RT drain + render allocates 0 bytes.
        for step in 0..8 {
            engine.update_source(
                7,
                SourceParams {
                    clip: 1,
                    group: 2,
                    volume: 0.25 + step as f32 * 0.05,
                    flags: source_flags::LOOP | source_flags::KEEP_OUTPUT,
                    ..Default::default()
                },
            );
            engine.update_group(2, 0.8, 1.0);
            engine.source_command(
                7,
                AudioSourceCommand {
                    kind: command::SEEK,
                    time: (step * 100) as f64,
                    ..Default::default()
                },
            );
            let _ = engine.frame(&AudioFramePacket {
                listener_volume: 1.0,
                flags: frame_flags::HAS_LISTENER,
                ..Default::default()
            });
            allocations::start();
            render(&mut out, 2);
            let allocs = allocations::finish();
            assert_eq!(allocs, 0, "step {step} allocated on RT audio thread");
            assert!(out.iter().any(|&s| s != 0.0));
        }
    }

    #[test]
    fn rt_idle_multichannel_source_is_not_rejected_until_playing_in_prologic_mode() {
        let engine = Engine::new_with_output_rules(
            ProjectAudioSettings {
                sample_rate: 48000,
                dsp_buffer_size: 256,
                speaker_mode: mixer::speaker_mode::PROLOGIC,
                ..Default::default()
            },
            false,
            unbound_compat::AudioOutputRules {
                multichannel_voices: true,
                ..Default::default()
            },
        );
        engine.has_device_flag.store(true, Ordering::Release);
        engine.mixer().discard_output = false;
        engine.add_clip(1, Clip::new(4, 48000, vec![0.25; 4 * 4800]));
        let params_3d = SourceParams {
            clip: 1,
            volume: 1.0,
            pitch: 1.0,
            spatial_blend: 1.0,
            spatial_blend_scalar: Some(1.0),
            flags: source_flags::LOOP,
            ..Default::default()
        };
        let params_2d = SourceParams {
            spatial_blend: 0.0,
            spatial_blend_scalar: Some(0.0),
            ..params_3d.clone()
        };
        // Idle 3D multichannel source in Prologic mode must not be rejected on update_source.
        assert_eq!(engine.update_source(11, params_3d.clone()), 0);
        // Attempting to PLAY a 3D multichannel source in Prologic mode is rejected.
        assert_eq!(
            engine.source_command(
                11,
                AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                },
            ),
            mixer::INPUT_UNSUPPORTED
        );

        // Start playback in 2D (supported in Prologic), render so the voice is active,
        // then switching the playing multichannel voice to 3D must return INPUT_UNSUPPORTED.
        assert_eq!(engine.update_source(11, params_2d), 0);
        assert_eq!(
            engine.source_command(
                11,
                AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                },
            ),
            1
        );
        let _ = engine.frame(&AudioFramePacket {
            listener_volume: 1.0,
            flags: frame_flags::HAS_LISTENER,
            ..Default::default()
        });
        let mut render = engine.build_render_fn();
        let mut out = vec![0.0f32; 256 * 2];
        render(&mut out, 2);
        assert_eq!(
            engine.update_source(11, params_3d),
            mixer::INPUT_UNSUPPORTED
        );
    }

    #[test]
    fn rt_output_data_after_release_does_not_resurrect_source() {
        let engine = Engine::new(
            ProjectAudioSettings {
                sample_rate: 48000,
                dsp_buffer_size: 256,
                ..Default::default()
            },
            false,
        );
        engine.has_device_flag.store(true, Ordering::Release);
        engine.mixer().discard_output = false;
        engine.add_clip(1, Clip::new(1, 48000, vec![0.5; 4800]));
        assert_eq!(
            engine.update_source(
                42,
                SourceParams {
                    clip: 1,
                    volume: 1.0,
                    flags: source_flags::KEEP_OUTPUT,
                    ..Default::default()
                },
            ),
            0
        );
        let mut render = engine.build_render_fn();
        let mut out = vec![0.0f32; 256 * 2];
        render(&mut out, 2);

        // Release source, then immediately query output_data before the next RT drain:
        // even with a previously installed KEEP_OUTPUT ring, output_data must return false.
        engine.release_source(42);
        let mut probe = [0.0f32; 8];
        assert!(!engine.output_data(42, 0, &mut probe, -1));
        render(&mut out, 2);

        assert!(engine.mixer().source(42).is_none());
        assert_eq!(engine.source_state(42).main, voice_state::NONE);
    }

    #[test]
    fn plugin_metadata_and_buffer_queries_do_not_deadlock_inside_audio_callback() {
        let engine = Arc::new(Engine::new(ProjectAudioSettings::default(), false));
        // Hold the mixer mutex while another thread executes callback-safe queries.
        let _mixer_guard = engine.mixer();
        let engine_ref = engine.clone();
        let handle = std::thread::spawn(move || {
            let _guard = queue::AudioCallbackGuard::enter();
            let _ = engine_ref.spatializer_plugin_names();
            let _ = engine_ref.spatializer_plugin_name();
            let _ = engine_ref.mixer_effect_names();
            assert!(engine_ref.mixer_effect_params("NonExistent").is_none());
            assert!(!engine_ref.mixer_effect_can_be_sidechain_target("NonExistent"));
            let mut buf = [0.0f32; 4];
            assert!(!engine_ref.mixer_effect_get_float_buffer_into(
                1,
                "NonExistent",
                "buf",
                &mut buf
            ));
        });
        handle
            .join()
            .expect("plugin queries must never deadlock on mixer mutex");
    }

    #[test]
    fn deterministic_offline_rendering_remains_bit_exact_through_command_queue() {
        let run = || {
            let engine = Engine::new(
                ProjectAudioSettings {
                    sample_rate: 48000,
                    dsp_buffer_size: 256,
                    ..Default::default()
                },
                false,
            );
            assert!(engine.capture_start());
            engine.add_clip(1, Clip::new(1, 48000, vec![0.375; 48000]));
            engine.update_source(
                3,
                SourceParams {
                    clip: 1,
                    group: 1,
                    volume: 0.6,
                    pitch: 1.1,
                    flags: source_flags::LOOP,
                    ..Default::default()
                },
            );
            engine.update_group(1, 0.85, 1.0);
            assert_eq!(
                engine.source_command(
                    3,
                    AudioSourceCommand {
                        kind: command::PLAY,
                        ..Default::default()
                    },
                ),
                1
            );
            let _ = engine.frame(&AudioFramePacket {
                listener_volume: 0.9,
                flags: frame_flags::HAS_LISTENER,
                ..Default::default()
            });
            let first = engine
                .capture_render(256 * 2, Vec::new(), 256.0 / 48000.0)
                .unwrap();
            engine.update_source(
                3,
                SourceParams {
                    clip: 1,
                    group: 1,
                    volume: 0.3,
                    pitch: 0.9,
                    flags: source_flags::LOOP,
                    ..Default::default()
                },
            );
            let second = engine
                .capture_render(256 * 2, Vec::new(), 256.0 / 48000.0)
                .unwrap();
            (first.samples, second.samples)
        };
        let (a1, a2) = run();
        let (b1, b2) = run();
        assert_eq!(
            a1.iter().map(|v| v.to_bits()).collect::<Vec<_>>(),
            b1.iter().map(|v| v.to_bits()).collect::<Vec<_>>()
        );
        assert_eq!(
            a2.iter().map(|v| v.to_bits()).collect::<Vec<_>>(),
            b2.iter().map(|v| v.to_bits()).collect::<Vec<_>>()
        );
        assert!(a1.iter().any(|&v| v != 0.0));
    }
}
