//! The mixer: clips, AudioSources with their voices (the main one `Play` starts and the
//! one-shots), mixer groups and the listener, rendered block by block into the output.
//!
//! Every position is sample accurate: a voice starts and ends at the dsp frame it is scheduled
//! for, and the dsp clock is the number of frames rendered. Voices resample their clip by linear
//! interpolation (FMOD's default resampler) at `pitch × group pitch × doppler × clip rate /
//! output rate`; a negative rate plays backwards. Gains ramp across a block, so parameter
//! changes do not click.
use super::{
    capture,
    effects::{Effect, EffectKind, EffectSpec, GroupNode, GroupSpec},
    fft,
    plugin::{self, InstanceKind, PluginInstance, PluginRegistry},
    protocol::{
        AudioFilterDescriptor, AudioFramePacket, AudioSourceCommand, AudioSourcePacket,
        AudioSourceState, Callback, MAX_SOURCE_FILTERS, callback, command, filter_kind,
        filter_stage, source_flags, voice_state,
    },
    queue::invoke_callback,
    ramp::ParameterRamp,
    reverb::{SfxReverb, SfxReverbSpec},
    spatial::{self, Listener, SourceSpatial, SpeakerLayout},
};
use crate::Vector3;
use std::collections::{HashMap, HashSet};
use std::sync::{
    Arc, Mutex, RwLock,
    atomic::{AtomicBool, Ordering},
};

mod clip;
mod graph;
mod routing;
mod source;
#[cfg(test)]
mod tests;
mod voice_dsp;

pub use clip::{Clip, ClipStore, PreparedClipPcm, STREAM_CHUNK, StreamProvider, prepare_clip_pcm};
pub use routing::Group;
pub use source::{INPUT_UNSUPPORTED, Source, SourceParams};
pub use voice_dsp::decode_listener_filters;
pub(crate) use voice_dsp::{MAX_EXTRA_PAIRS, MAX_OUTPUT_CHANNELS};

use clip::*;
use graph::*;
use routing::*;
use source::*;
use voice_dsp::*;

/// Frames rendered at a time (scheduling stays sample accurate inside a block).
pub const BLOCK: usize = 256;
/// Frames of output kept for `GetOutputData`/`GetSpectrumData` (16384 covers the largest
/// spectrum, 8192 bins).
const RING_FRAMES: usize = 16384;

/// Recent stereo output.
#[derive(Debug)]
struct Ring {
    data: Vec<f32>,
    write: usize,
}

impl Ring {
    fn new() -> Self {
        Self {
            data: vec![0.0; RING_FRAMES * 2],
            write: 0,
        }
    }

    fn push(&mut self, stereo: &[f32]) {
        for frame in stereo.as_chunks::<2>().0 {
            self.data[self.write * 2] = frame[0];
            self.data[self.write * 2 + 1] = frame[1];
            self.write = (self.write + 1) % RING_FRAMES;
        }
    }

    /// The latest `out.len()` samples of `channel`, oldest first.
    fn latest(&self, channel: usize, out: &mut [f32]) {
        let n = out.len().min(RING_FRAMES);
        let skip = out.len() - n;
        out[..skip].fill(0.0);
        for (i, value) in out[skip..].iter_mut().enumerate() {
            let frame = (self.write + RING_FRAMES - n + i) % RING_FRAMES;
            *value = self.data[frame * 2 + channel.min(1)];
        }
    }
}

/// Snapshot of one live source exported from [`Mixer`] without holding [`ClipStore`] across
/// `PublishedState` locks.
#[derive(Clone, Copy, Debug)]
pub(crate) struct PublishedSourceSnapshot {
    pub handle: u64,
    pub state: AudioSourceState,
    pub active_main_clip: u64,
    pub active_multichannel_one_shot: bool,
    pub input_rejected: bool,
}

impl PublishedSourceSnapshot {
    pub(crate) fn same_as(&self, other: &Self) -> bool {
        self.handle == other.handle
            && self.state.main == other.state.main
            && self.state.one_shots == other.state.one_shots
            && self.state.is_virtual == other.state.is_virtual
            && self.state.has_channel == other.state.has_channel
            && self.state.position.to_bits() == other.state.position.to_bits()
            && self.active_main_clip == other.active_main_clip
            && self.active_multichannel_one_shot == other.active_multichannel_one_shot
            && self.input_rejected == other.input_rejected
    }
}

/// Leaf-locked recent stereo output ring, shared between the audio thread and `GetOutputData`.
#[derive(Clone, Debug)]
pub(crate) struct SharedRing(Arc<Mutex<Ring>>);

impl SharedRing {
    pub(crate) fn new() -> Self {
        let ring = Self(Arc::new(Mutex::new(Ring::new())));
        // Eagerly initialize the platform mutex on the control thread so the first RT push
        // performs zero allocations (e.g. macOS lazy `os_unfair_lock` boxing).
        drop(ring.0.lock());
        ring
    }

    pub(crate) fn push(&self, stereo: &[f32]) {
        self.0
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push(stereo);
    }

    pub(crate) fn latest(&self, channel: usize, out: &mut [f32]) {
        self.0
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .latest(channel, out);
    }
}

/// The configuration the mixer runs with.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct MixerConfig {
    pub sample_rate: u32,
    pub buffer_size: u32,
    /// `AudioSpeakerMode`.
    pub speaker_mode: i32,
    pub real_voices: usize,
    pub virtual_voices: usize,
    pub rolloff_scale: f32,
    pub doppler_factor: f32,
}

/// `AudioSpeakerMode` values.
pub mod speaker_mode {
    pub const MONO: i32 = 1;
    pub const STEREO: i32 = 2;
    pub const QUAD: i32 = 3;
    pub const SURROUND: i32 = 4;
    pub const MODE_5POINT1: i32 = 5;
    pub const MODE_7POINT1: i32 = 6;
    pub const PROLOGIC: i32 = 7;
}

impl MixerConfig {
    /// Channel pairs beyond the front pair: 1 in quad, 2 in 5.0 and 5.1, 3 in 7.1.
    pub fn extra_pairs(&self) -> usize {
        self.output_channels().saturating_sub(1) / 2
    }
    /// Output channels of an `AudioSpeakerMode`: Mono 1, Quad 4, Surround 5, Mode5point1 6,
    /// Mode7point1 8; Stereo and Prologic (an encoded stereo pair) 2.
    pub fn channels_for(mode: i32) -> usize {
        match mode {
            speaker_mode::MONO => 1,
            speaker_mode::QUAD => 4,
            speaker_mode::SURROUND => 5,
            speaker_mode::MODE_5POINT1 => 6,
            speaker_mode::MODE_7POINT1 => 8,
            _ => 2,
        }
    }
    /// Output channels of `speaker_mode` (`AudioSpeakerMode`), in AudioRenderer and
    /// `OnAudioFilterRead` order: Mono 1, Quad 4, Surround 5, Mode5point1 6, Mode7point1 8;
    /// Stereo and Prologic (an encoded stereo pair) 2.
    pub fn output_channels(&self) -> usize {
        Self::channels_for(self.speaker_mode)
    }
}

impl Default for MixerConfig {
    fn default() -> Self {
        Self {
            sample_rate: 48000,
            buffer_size: 1024,
            speaker_mode: 2,
            real_voices: 32,
            virtual_voices: 512,
            rolloff_scale: 1.0,
            doppler_factor: 1.0,
        }
    }
}

pub struct Mixer {
    /// Accumulated startup gains, shared by all mixers using this DSP period.
    input_fade_curve: Vec<f32>,
    pub config: MixerConfig,
    /// The `AudioSpeakerMode` requested by `AudioSettings` before clamping to device capabilities.
    /// Unity 6000.0.71f1 passes its channel count as `UnityAudioAmbisonicData::ambisonicOutChannels`
    /// even when a narrower output device runs a stereo active layout (`tests/projects/audionativedsp`).
    pub requested_speaker_mode: i32,
    pub output_rules: unbound_compat::AudioOutputRules,
    /// The engine submits component voices at its audio update; direct DSP users may render
    /// immediately. Full AudioMixer graphs also require update-based submission.
    pub defer_voice_submission: bool,
    /// When true (`Engine`-owned mixer), `STREAM_VOICE_COMPLETED` tokens are buffered for the
    /// main thread to dispatch outside the mixer lock instead of invoking `self.callback` inline.
    pub defer_stream_completion_callbacks: bool,
    frames: u64,
    clip_store: Arc<RwLock<ClipStore>>,
    sources: HashMap<u64, Source>,
    /// Capacity grows only when a source is registered on the control thread.
    voice_priority: Vec<(u64, i32, f32)>,
    /// Main-thread scratch buffer of stream tokens retired during `update_suspension`.
    completed_stream_tokens: Vec<(u64, i32)>,
    /// Live + unreleased-completed voices with a non-zero `stream_token` across all sources.
    tracked_stream_tokens: usize,
    groups: HashMap<u64, Group>,
    group_nodes: HashMap<u64, GroupNode>,
    group_order: Vec<u64>,
    /// Root mixer handles (`handle == node.spec.mixer`) cached whenever group topology changes.
    root_mixers: Vec<u64>,
    /// Monotonic epoch bumped once per top-level render/advance call so sub-blocks reuse spatialization.
    spatial_epoch: u64,
    /// Signal sent to each Receive or Duck Volume unit (by unit id) in the current block.
    sidechains: HashMap<String, Vec<f32>>,
    activated_mixers: HashSet<u64>,
    active_roots: HashSet<u64>,
    capture_sinks: HashMap<u64, capture::Sink>,
    pub listener: Listener,
    /// Listener `Transform.worldToLocalMatrix` (column-major), for spatializer/ambisonic plugins.
    pub listener_matrix: [f32; 16],
    pub(crate) plugins: PluginRegistry,
    pub listener_volume: f32,
    pub listener_paused: bool,
    pub has_listener: bool,
    pub listener_filter: bool,
    /// The listener's filter components as last sent, and their state; they run on the final
    /// mix before the listener's OnAudioFilterRead scripts.
    listener_filters: Vec<AudioFilterDescriptor>,
    listener_chain: FilterChain,
    listener_rejected: bool,
    zone: Option<ZoneReverb>,
    /// The zone id whose non-finite parameters were reported (once).
    zone_rejected: Option<u64>,
    zone_input: Vec<f32>,
    zone_extra: Vec<f32>,
    pub(crate) surround_effects: bool,
    pub(crate) listener_chain_measured: bool,
    pub(crate) listener_plan: u64,
    /// Unrouted sources with `bypassListenerEffects`, joined after the measured listener filters.
    listener_bypass: Vec<f32>,
    /// The listener scripts' block in the output layout's channel count.
    listener_layout: Vec<f32>,
    /// The speakers of a layout wider than stereo (see [`spatial::surround`]).
    speakers: Option<SpeakerLayout>,
    /// Extra channel pairs of the final mix, the listener-bypass route and the source being
    /// mixed: `MAX_EXTRA_PAIRS` blocks each (see [`Lanes`]).
    mix_extra: Vec<f32>,
    listener_bypass_extra: Vec<f32>,
    source_extra: Vec<f32>,
    /// Per extra pair, the sidechain blocks that sends write and receives and ducks read.
    sidechain_lanes: Vec<HashMap<String, Vec<f32>>>,
    /// The listener's components on each extra pair.
    listener_lanes: Vec<FilterChain>,
    /// SFX Reverb on a surround layout was reported once.
    warned_surround_reverb: bool,
    listener_output: SharedRing,
    callback: Option<Callback>,
    capture_listener_batch: bool,
    /// Post-script returns for one complete offline DSP period, reserved on the control thread.
    capture_listener_return: Vec<f32>,
    capture_listener_return_used: bool,
    /// Nothing listens (the virtual device): voices only advance, unless their samples are
    /// asked for (filters, output data).
    pub discard_output: bool,
    /// Sources catch up without mixing ([`Mixer::advance_virtual`]).
    catching_up: bool,
    /// Frames the graph mixed (tests).
    #[cfg(test)]
    mixed_frames: u64,
    listener_output_wanted: Arc<AtomicBool>,
    meter_enabled: Arc<AtomicBool>,
    master_peak_left: f32,
    master_peak_right: f32,
    mix: Vec<f32>,
    source_buffer: Vec<f32>,
    /// True when any mixer group owns a native AudioMixer DSP plugin; renders full
    /// `config.buffer_size` blocks so native plugins run synchronously with zero block latency.
    has_native_mixer_plugin: bool,
    /// True when any mixer group is observed or holds effects beyond memoryless Attenuation.
    groups_need_mix: bool,
    dsp_mix: Vec<f32>,
    dsp_mix_extra: Vec<f32>,
    dsp_listener_bypass: Vec<f32>,
    dsp_listener_bypass_extra: Vec<f32>,
    dsp_zone_input: Vec<f32>,
    dsp_zone_extra: Vec<f32>,
    dsp_queue_pos: usize,
    dsp_queue_len: usize,
    dsp_deferred: DeferredListenerReturn,
    saved_voices: Vec<SavedVoiceState>,
    saved_frontiers: Vec<(u64, u64)>,
    saved_groups: Vec<SavedGroupState>,
    saved_effects: Vec<SavedEffectState>,
}

impl Mixer {
    fn listener_return_capacity(config: &MixerConfig) -> usize {
        // Offline output cannot render a DSP period larger than the capture resource limit.
        // Invalid periods must not reserve storage before the control path checks their size.
        (config.buffer_size.max(1) as usize)
            .checked_mul(config.output_channels())
            .filter(|&samples| samples <= capture::MAX_SAMPLES)
            .unwrap_or(0)
    }

    fn input_fade_curve(buffer: u32) -> Vec<f32> {
        let frames = buffer.max(1);
        let mut gain = ParameterRamp::new(0.0);
        (0..frames.min(unbound_compat::AudioOutputRules::MAXIMUM_BUFFER))
            .map(|_| gain.next(1.0, frames))
            .collect()
    }

    pub fn new(config: MixerConfig) -> Self {
        let clip_store = Arc::new(RwLock::new(ClipStore::default()));
        // Eagerly initialize platform RwLock and callback TLS on the control thread so the first
        // RT render performs zero allocations.
        drop(clip_store.read());
        let _ = super::queue::in_audio_callback();
        Self {
            input_fade_curve: Self::input_fade_curve(config.buffer_size),
            requested_speaker_mode: config.speaker_mode,
            config,
            output_rules: Default::default(),
            defer_voice_submission: false,
            defer_stream_completion_callbacks: false,
            frames: 0,
            clip_store,
            sources: HashMap::with_capacity(64),
            voice_priority: Vec::with_capacity(64),
            completed_stream_tokens: Vec::new(),
            tracked_stream_tokens: 0,
            groups: HashMap::with_capacity(32),
            group_nodes: HashMap::new(),
            group_order: Vec::new(),
            root_mixers: Vec::new(),
            spatial_epoch: 1,
            sidechains: HashMap::new(),
            activated_mixers: HashSet::new(),
            active_roots: HashSet::new(),
            capture_sinks: HashMap::new(),
            listener: Listener::default(),
            listener_matrix: plugin::IDENTITY_MATRIX,
            plugins: PluginRegistry::default(),
            listener_volume: 1.0,
            listener_paused: false,
            has_listener: true,
            listener_filter: false,
            listener_filters: Vec::new(),
            listener_chain: FilterChain::default(),
            listener_rejected: false,
            zone: None,
            zone_rejected: None,
            zone_input: vec![0.0; BLOCK * 2],
            zone_extra: vec![0.0; MAX_EXTRA_PAIRS * BLOCK * 2],
            surround_effects: false,
            listener_chain_measured: false,
            listener_plan: 0,
            listener_bypass: vec![0.0; BLOCK * 2],
            listener_layout: Vec::with_capacity(BLOCK * MAX_OUTPUT_CHANNELS),
            speakers: SpeakerLayout::of(config.output_channels()),
            mix_extra: vec![0.0; MAX_EXTRA_PAIRS * BLOCK * 2],
            listener_bypass_extra: vec![0.0; MAX_EXTRA_PAIRS * BLOCK * 2],
            source_extra: vec![0.0; MAX_EXTRA_PAIRS * BLOCK * 2],
            sidechain_lanes: (0..MAX_EXTRA_PAIRS).map(|_| HashMap::new()).collect(),
            listener_lanes: Vec::new(),
            warned_surround_reverb: false,
            listener_output: SharedRing::new(),
            callback: None,
            capture_listener_batch: false,
            capture_listener_return: vec![0.0; Self::listener_return_capacity(&config)],
            capture_listener_return_used: false,
            discard_output: false,
            catching_up: false,
            #[cfg(test)]
            mixed_frames: 0,
            listener_output_wanted: Arc::new(AtomicBool::new(false)),
            meter_enabled: Arc::new(AtomicBool::new(false)),
            master_peak_left: 0.0,
            master_peak_right: 0.0,
            mix: vec![0.0; BLOCK * 2],
            source_buffer: vec![0.0; BLOCK * 2],
            has_native_mixer_plugin: false,
            groups_need_mix: false,
            dsp_mix: Vec::new(),
            dsp_mix_extra: Vec::new(),
            dsp_listener_bypass: Vec::new(),
            dsp_listener_bypass_extra: Vec::new(),
            dsp_zone_input: Vec::new(),
            dsp_zone_extra: Vec::new(),
            dsp_queue_pos: 0,
            dsp_queue_len: 0,
            dsp_deferred: DeferredListenerReturn::default(),
            saved_voices: Vec::new(),
            saved_frontiers: Vec::new(),
            saved_groups: Vec::new(),
            saved_effects: Vec::new(),
        }
    }

    fn group_buffer_frames(&self) -> usize {
        if self.has_native_mixer_plugin {
            (self.config.buffer_size as usize).max(BLOCK)
        } else {
            BLOCK
        }
    }

    /// Pre-allocates whole-DSP-block staging buffers on the control thread whenever any mixer
    /// group holds a native AudioMixer DSP plugin, so audio rendering performs zero allocations.
    fn ensure_dsp_buffers(&mut self) {
        self.has_native_mixer_plugin = self.group_nodes.values().any(GroupNode::has_native_plugin);
        self.groups_need_mix =
            self.has_native_mixer_plugin || self.group_nodes.values().any(GroupNode::needs_mix);
        if !self.has_native_mixer_plugin {
            self.dsp_queue_pos = 0;
            self.dsp_queue_len = 0;
            self.dsp_deferred = DeferredListenerReturn::default();
            return;
        }
        let cap = (self.config.buffer_size as usize).max(BLOCK);
        let front = cap * 2;
        let extra = MAX_EXTRA_PAIRS * front;
        for buf in [
            &mut self.dsp_mix,
            &mut self.dsp_listener_bypass,
            &mut self.dsp_zone_input,
        ] {
            if buf.len() < front {
                buf.resize(front, 0.0);
            }
        }
        for buf in [
            &mut self.dsp_mix_extra,
            &mut self.dsp_listener_bypass_extra,
            &mut self.dsp_zone_extra,
        ] {
            if buf.len() < extra {
                buf.resize(extra, 0.0);
            }
        }
        for node in self.group_nodes.values_mut() {
            node.ensure_buffer_frames(cap);
        }
        for sc in self.sidechains.values_mut() {
            if sc.len() < front {
                sc.resize(front, 0.0);
            }
        }
        for lane in &mut self.sidechain_lanes {
            for sc in lane.values_mut() {
                if sc.len() < front {
                    sc.resize(front, 0.0);
                }
            }
        }
    }

    /// Frames rendered so far: the dsp clock.
    pub fn frames(&self) -> u64 {
        self.frames
    }

    pub fn dsp_time(&self) -> f64 {
        self.frames as f64 / self.config.sample_rate.max(1) as f64
    }

    /// Switches to another configuration (`AudioSettings.Reset`): every voice stops, the dsp
    /// clock keeps its time in seconds.
    pub fn validate_configuration(&self, config: &MixerConfig) -> anyhow::Result<()> {
        for node in self.group_nodes.values() {
            for effect in &node.spec.effects {
                effect.validate_in_group_with_plugins(
                    config,
                    node.spec.bypass,
                    Some(&self.plugins),
                )?;
            }
        }
        for source in self.sources.values() {
            FilterChain::validate(
                &source.params.filters,
                config.sample_rate,
                config.buffer_size,
            )?;
        }
        Ok(())
    }

    pub fn reconfigure(&mut self, config: MixerConfig) -> anyhow::Result<()> {
        self.validate_configuration(&config)?;
        let seconds = self.dsp_time();
        if self.config.buffer_size != config.buffer_size {
            self.input_fade_curve = Self::input_fade_curve(config.buffer_size);
        }
        self.capture_listener_return
            .resize(Self::listener_return_capacity(&config), 0.0);
        self.config = config;
        self.requested_speaker_mode = config.speaker_mode;
        self.speakers = SpeakerLayout::of(config.output_channels());
        // Channels of the previous layout must not reach the new one.
        for buffer in [
            &mut self.mix_extra,
            &mut self.listener_bypass_extra,
            &mut self.source_extra,
        ] {
            buffer.fill(0.0);
        }
        self.frames = frame_of(seconds, config.sample_rate);
        self.dsp_queue_pos = 0;
        self.dsp_queue_len = 0;
        self.dsp_deferred = DeferredListenerReturn::default();
        for node in self.group_nodes.values_mut() {
            node.rendered = 0;
            node.suspended = false;
            node.last_active = self.frames;
            node.energy = 0.0;
            node.effects.clear();
            node.update(node.spec.clone(), &config, Some(&self.plugins))?;
        }
        self.ensure_dsp_buffers();
        self.listener_chain
            .reconfigure(config.sample_rate, config.buffer_size)?;
        self.listener_lanes.clear();
        sync_lanes(
            &mut self.listener_lanes,
            &self.listener_chain,
            config.extra_pairs(),
            &config,
        )?;
        configure_chains(
            &mut self.listener_chain,
            &mut self.listener_lanes,
            &config,
            self.surround_effects,
        );
        self.warn_surround_reverb();
        // The next frame packet sets the zone up again at the new rate.
        self.zone = None;
        self.tracked_stream_tokens = 0;
        for source in self.sources.values_mut() {
            source.main = None;
            source.state_may_have_changed = true;
            source.one_shots.clear();
            source.completed_shots.clear();
            source.completed_main = None;
            source.pending_position = 0.0;
            source.saved_seek_position = 0.0;
            source.generator = GeneratorState::restarted(std::mem::take(&mut source.generator));
            source.generator_gain = None;
            if !source.bypass_dry.is_empty() {
                source
                    .bypass_dry
                    .resize(config.buffer_size.max(BLOCK as u32) as usize * 2, 0.0);
                source.reserve_buffers(&config);
            }
            source.chain_tail = None;
            source.filtered.clear();
            source.filtered_offset = 0;
            source.filter_started = false;
            source.filter_paused = false;
            source.spatializer_dsp = None;
            source.ambisonic_dsp = None;
            source.spatializer_failed = None;
            source.ambisonic_failed = None;
            source
                .chain
                .reconfigure(config.sample_rate, config.buffer_size)?;
            source.lanes.clear();
            sync_lanes(
                &mut source.lanes,
                &source.chain,
                config.extra_pairs(),
                &config,
            )?;
            configure_chains(
                &mut source.chain,
                &mut source.lanes,
                &config,
                source.params.has(source_flags::SURROUND_EFFECTS),
            );
        }
        Ok(())
    }

    pub fn set_callback(&mut self, callback: Option<Callback>) {
        self.callback = callback;
    }

    // ------------------------------------------------------------------ audio plugins

    /// Registers a native library's `UnityGetAudioEffectDefinitions` export.
    ///
    /// # Safety
    /// `get_defs` must be a valid `UnityGetAudioEffectDefinitions` function pointer.
    pub unsafe fn register_audio_plugin(&mut self, get_defs: *const std::ffi::c_void) -> usize {
        unsafe { self.plugins.register_from_export(get_defs) }
    }

    /// Selects the active spatializer plugin by name and lets sources retry a failed `create`.
    pub fn set_spatializer_plugin_name(&mut self, name: &str) -> bool {
        if !self.plugins.set_spatializer_name(name) {
            return false;
        }
        for source in self.sources.values_mut() {
            source.spatializer_failed = None;
        }
        true
    }

    pub(crate) fn listener_output_ring(&self) -> SharedRing {
        self.listener_output.clone()
    }

    pub(crate) fn listener_output_wanted_flag(&self) -> Arc<AtomicBool> {
        self.listener_output_wanted.clone()
    }

    pub(crate) fn meter_enabled_flag(&self) -> Arc<AtomicBool> {
        self.meter_enabled.clone()
    }

    /// Reads the latest master & per-group linear peak amplitudes `(master_l, master_r, [(handle, l, r)])`.
    pub fn read_meter_peaks(&self) -> (f32, f32, Vec<(u64, f32, f32)>) {
        let mut groups = Vec::with_capacity(self.group_nodes.len());
        for (&handle, node) in &self.group_nodes {
            groups.push((handle, node.peak_left, node.peak_right));
        }
        (self.master_peak_left, self.master_peak_right, groups)
    }
}
