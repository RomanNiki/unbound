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

/// Said once: a clipless generator source keeps playing without its spatializer.
static GENERATOR_SPATIALIZER_SAID: AtomicBool = AtomicBool::new(false);
/// Said once: where a plugin source sends to the reverb zones is not measured.
static PLUGIN_ZONE_SEND_SAID: AtomicBool = AtomicBool::new(false);

/// Says once that a spatialized clipless generator keeps playing without its spatializer.
fn say_generator_spatializer(source: &Source) {
    if source.spatializer_dsp.is_some()
        && source.filter_only()
        && !GENERATOR_SPATIALIZER_SAID.swap(true, Ordering::Relaxed)
    {
        tracing::warn!(
            "Unbound: a spatialized AudioSource without a clip whose OnAudioFilterRead \
             generates its sound plays without the spatializer plugin (not measured \
             against Unity)"
        );
    }
}

/// Says once that a source run through a spatializer or ambisonic decoder plugin sends to the
/// reverb zones after the plugin (Unbound's choice; the plain voices' send is measured).
fn say_plugin_zone_send(source: &Source) {
    if source.params.reverb_zone_mix > 0.0
        && (source.spatializer_dsp.is_some() || source.ambisonic_dsp.is_some())
        && !PLUGIN_ZONE_SEND_SAID.swap(true, Ordering::Relaxed)
    {
        tracing::warn!(
            "Unbound: an AudioSource run through a spatializer or ambisonic decoder plugin sends \
             to the reverb zones after the plugin (not measured against Unity)"
        );
    }
}

/// Frames rendered at a time (scheduling stays sample accurate inside a block).
pub const BLOCK: usize = 256;
/// Frames of output kept for `GetOutputData`/`GetSpectrumData` (16384 covers the largest
/// spectrum, 8192 bins).
const RING_FRAMES: usize = 16384;
/// Frames a streamed clip's PCM reader is asked for at a time.
pub const STREAM_CHUNK: usize = 4096;
/// Source gain changes accumulate for 64 samples, then reach the exact target.
/// Measured by tests/projects/audiodistortion at both output rates.
const VOICE_GAIN_RAMP_FRAMES: u32 = 64;
/// The widest clip whose decoded inputs reach the output through a per-voice matrix.
const MAX_INPUT_CHANNELS: usize = 8;
/// Playback was refused because multichannel rendering is outside its measured context.
pub const INPUT_UNSUPPORTED: i32 = -1;

/// How a clip of more than two channels plays.
#[derive(Clone, Copy, PartialEq, Eq)]
enum InputMode {
    /// Other releases: the first two inputs, unmeasured.
    Legacy,
    /// Every decoded input reaches the layout through [`input_matrix`].
    Measured,
    Unsupported,
}

impl InputMode {
    /// `speaker_mode`: the active output layout. Spatial voices in Prologic output are
    /// unmeasured.
    fn of(params: &SourceParams, measured: bool, speaker_mode: i32) -> Self {
        if !measured {
            Self::Legacy
        } else if speaker_mode != speaker_mode::PROLOGIC || two_d(params) {
            Self::Measured
        } else {
            Self::Unsupported
        }
    }

    fn rejects(self, clip: Option<&Clip>) -> bool {
        clip.is_some_and(|clip| {
            clip.channels > 2
                && self != Self::Legacy
                && (self != Self::Measured || clip.channels > MAX_INPUT_CHANNELS)
        })
    }
}

/// No spatial blend at any distance.
fn two_d(params: &SourceParams) -> bool {
    params.spatial_blend <= 0.0
        && params.spatial_blend_scalar.is_none_or(|v| v <= 0.0)
        && params.spatial_blend_curve.iter().all(|value| *value <= 0.0)
}

/// The pan balance side that scales a 2D gain: `panStereo`'s left or right gain, or none.
#[derive(Clone, Copy, PartialEq, Debug)]
enum Side {
    L,
    R,
    C,
}

/// One decoded input's 2D gain into one output channel.
#[derive(Clone, Copy, PartialEq, Debug)]
struct InputGain {
    gain: f32,
    side: Side,
}

type InputRow = [InputGain; MAX_INPUT_CHANNELS];

/// The 2D gains of a clip of `width` channels (3 to 8) into each output channel of `mode`, as
/// `[output][input]`, each scaled by its side's balance. A clip of an odd width other than
/// one reaches only LFE, from its fourth input; Prologic uses the Stereo gains. Unity
/// 6000.0.71f1, tests/projects/audiopitch SIX_LAYOUTS.md, ENCODING.md and INPUT_CONTEXTS.md.
/// The Mono output has one row; its graph carries it on both lanes.
fn input_layout(width: usize, mode: i32) -> &'static [InputRow] {
    use Side::{C, L, R};
    const NONE: InputRow = [InputGain { gain: 0.0, side: C }; MAX_INPUT_CHANNELS];
    const fn row(entries: &[(usize, f32, Side)]) -> InputRow {
        let mut row = NONE;
        let mut index = 0;
        while index < entries.len() {
            let (input, gain, side) = entries[index];
            row[input] = InputGain { gain, side };
            index += 1;
        }
        row
    }
    // Prologic, and any other mode the layouts do not list, take the Stereo gains.
    let mode = match mode {
        speaker_mode::MONO
        | speaker_mode::QUAD
        | speaker_mode::SURROUND
        | speaker_mode::MODE_5POINT1
        | speaker_mode::MODE_7POINT1 => mode,
        _ => speaker_mode::STEREO,
    };
    match (width, mode) {
        (3, speaker_mode::MONO) => {
            const GAINS: &[InputRow] = &[NONE];
            GAINS
        }
        (3, speaker_mode::STEREO) => {
            const GAINS: &[InputRow] = &[NONE, NONE];
            GAINS
        }
        (3, speaker_mode::QUAD) => {
            const GAINS: &[InputRow] = &[NONE, NONE, NONE, NONE];
            GAINS
        }
        (3, speaker_mode::SURROUND) => {
            const GAINS: &[InputRow] = &[NONE, NONE, NONE, NONE, NONE];
            GAINS
        }
        (3, speaker_mode::MODE_5POINT1) => {
            const GAINS: &[InputRow] = &[NONE, NONE, NONE, NONE, NONE, NONE];
            GAINS
        }
        (3, speaker_mode::MODE_7POINT1) => {
            const GAINS: &[InputRow] = &[NONE, NONE, NONE, NONE, NONE, NONE, NONE, NONE];
            GAINS
        }
        (4, speaker_mode::MONO) => {
            const GAINS: &[InputRow] = &[row(&[(0, 1.0, L), (2, 0.5, L)])];
            GAINS
        }
        (4, speaker_mode::STEREO) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L), (2, 0.5, L)]),
                row(&[(1, 1.0, R), (3, 0.5, R)]),
            ];
            GAINS
        }
        (4, speaker_mode::QUAD) => {
            const GAINS: &[InputRow] = &[row(&[(0, 1.0, L)]), row(&[(1, 1.0, R)]), NONE, NONE];
            GAINS
        }
        (4, speaker_mode::SURROUND) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L)]),
                row(&[(1, 1.0, R)]),
                row(&[(0, 0.5, C), (1, 0.5, C)]),
                row(&[(3, 1.0, R)]),
                NONE,
            ];
            GAINS
        }
        (4, speaker_mode::MODE_5POINT1) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L)]),
                row(&[(1, 1.0, R)]),
                row(&[(0, 0.5, C), (1, 0.5, C)]),
                row(&[(3, 1.0, C)]),
                row(&[(2, 1.0, L)]),
                row(&[(3, 1.0, R)]),
            ];
            GAINS
        }
        (4, speaker_mode::MODE_7POINT1) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L)]),
                row(&[(1, 1.0, R)]),
                row(&[(0, 0.5, C), (1, 0.5, C)]),
                row(&[(3, 1.0, C)]),
                row(&[(2, 0.5, L)]),
                row(&[(3, 0.5, R)]),
                row(&[(2, 0.5, L)]),
                row(&[(3, 0.5, R)]),
            ];
            GAINS
        }
        (5, speaker_mode::MONO) => {
            const GAINS: &[InputRow] = &[NONE];
            GAINS
        }
        (5, speaker_mode::STEREO) => {
            const GAINS: &[InputRow] = &[NONE, NONE];
            GAINS
        }
        (5, speaker_mode::QUAD) => {
            const GAINS: &[InputRow] = &[NONE, NONE, NONE, NONE];
            GAINS
        }
        (5, speaker_mode::SURROUND) => {
            const GAINS: &[InputRow] = &[NONE, NONE, NONE, NONE, NONE];
            GAINS
        }
        (5, speaker_mode::MODE_5POINT1) => {
            const GAINS: &[InputRow] = &[NONE, NONE, NONE, row(&[(3, 1.0, C)]), NONE, NONE];
            GAINS
        }
        (5, speaker_mode::MODE_7POINT1) => {
            const GAINS: &[InputRow] = &[
                NONE,
                NONE,
                NONE,
                row(&[(3, 1.0, C)]),
                NONE,
                NONE,
                NONE,
                NONE,
            ];
            GAINS
        }
        (6, speaker_mode::MONO) => {
            const GAINS: &[InputRow] = &[row(&[
                (0, 1.0, L),
                (1, 1.0, R),
                (2, 1.0, C),
                (3, 1.0, C),
                (4, 1.0, L),
                (5, 1.0, R),
            ])];
            GAINS
        }
        (6, speaker_mode::STEREO) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L), (2, 0.5, C), (3, 0.5, C), (4, 0.5, L)]),
                row(&[(1, 1.0, R), (2, 0.5, C), (3, 0.5, C), (5, 0.5, R)]),
            ];
            GAINS
        }
        (6, speaker_mode::QUAD) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L), (2, 0.5, C), (3, 0.25, C)]),
                row(&[(1, 1.0, R), (2, 0.5, C), (3, 0.25, C)]),
                NONE,
                NONE,
            ];
            GAINS
        }
        (6, speaker_mode::SURROUND) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L)]),
                row(&[(1, 1.0, R)]),
                row(&[(2, 1.0, C)]),
                row(&[(5, 1.0, R)]),
                NONE,
            ];
            GAINS
        }
        (6, speaker_mode::MODE_5POINT1) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L)]),
                row(&[(1, 1.0, R)]),
                row(&[(2, 1.0, C)]),
                row(&[(3, 1.0, C)]),
                row(&[(4, 1.0, L)]),
                row(&[(5, 1.0, R)]),
            ];
            GAINS
        }
        (6, speaker_mode::MODE_7POINT1) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L)]),
                row(&[(1, 1.0, R)]),
                row(&[(2, 1.0, C)]),
                row(&[(3, 1.0, C)]),
                row(&[(4, 1.0, L)]),
                row(&[(5, 1.0, R)]),
                row(&[(4, 1.0, L)]),
                row(&[(5, 1.0, R)]),
            ];
            GAINS
        }
        (7, speaker_mode::MONO) => {
            const GAINS: &[InputRow] = &[NONE];
            GAINS
        }
        (7, speaker_mode::STEREO) => {
            const GAINS: &[InputRow] = &[NONE, NONE];
            GAINS
        }
        (7, speaker_mode::QUAD) => {
            const GAINS: &[InputRow] = &[NONE, NONE, NONE, NONE];
            GAINS
        }
        (7, speaker_mode::SURROUND) => {
            const GAINS: &[InputRow] = &[NONE, NONE, NONE, NONE, NONE];
            GAINS
        }
        (7, speaker_mode::MODE_5POINT1) => {
            const GAINS: &[InputRow] = &[NONE, NONE, NONE, row(&[(3, 1.0, C)]), NONE, NONE];
            GAINS
        }
        (7, speaker_mode::MODE_7POINT1) => {
            const GAINS: &[InputRow] = &[
                NONE,
                NONE,
                NONE,
                row(&[(3, 1.0, C)]),
                NONE,
                NONE,
                NONE,
                NONE,
            ];
            GAINS
        }
        (8, speaker_mode::MONO) => {
            const GAINS: &[InputRow] = &[row(&[
                (0, 1.0, L),
                (1, 1.0, R),
                (2, 1.0, C),
                (3, 1.0, C),
                (4, 1.0, L),
                (5, 1.0, R),
                (6, 1.0, L),
                (7, 1.0, R),
            ])];
            GAINS
        }
        (8, speaker_mode::STEREO) => {
            const GAINS: &[InputRow] = &[
                row(&[
                    (0, 1.0, L),
                    (2, 0.5, C),
                    (3, 0.5, C),
                    (4, 0.5, L),
                    (6, 0.75, L),
                ]),
                row(&[
                    (1, 1.0, R),
                    (2, 0.5, C),
                    (3, 0.5, C),
                    (5, 0.5, R),
                    (7, 0.75, R),
                ]),
            ];
            GAINS
        }
        (8, speaker_mode::QUAD) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L), (2, 0.5, C), (3, 0.25, C)]),
                row(&[(1, 1.0, R), (2, 0.5, C), (3, 0.25, C)]),
                NONE,
                NONE,
            ];
            GAINS
        }
        (8, speaker_mode::SURROUND) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L)]),
                row(&[(1, 1.0, R)]),
                row(&[(2, 1.0, C)]),
                row(&[(5, 1.0, R), (7, 1.0, R)]),
                NONE,
            ];
            GAINS
        }
        (8, speaker_mode::MODE_5POINT1) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L)]),
                row(&[(1, 1.0, R)]),
                row(&[(2, 1.0, C)]),
                row(&[(3, 1.0, C)]),
                row(&[(4, 1.0, L), (6, 1.0, L)]),
                row(&[(5, 1.0, R), (7, 1.0, R)]),
            ];
            GAINS
        }
        (8, speaker_mode::MODE_7POINT1) => {
            const GAINS: &[InputRow] = &[
                row(&[(0, 1.0, L)]),
                row(&[(1, 1.0, R)]),
                row(&[(2, 1.0, C)]),
                row(&[(3, 1.0, C)]),
                row(&[(4, 1.0, L)]),
                row(&[(5, 1.0, R)]),
                row(&[(6, 1.0, L)]),
                row(&[(7, 1.0, R)]),
            ];
            GAINS
        }
        _ => &[],
    }
}

/// A multichannel voice's `[output * width + input]` gains into the layout of `mode`, and the
/// entries in use. The 2D part is [`input_layout`] with each gain's side balanced by `pan`; the
/// 3D part pans each input on its own turned direction ([`spatial::input_levels_3d`]). The
/// spatial blend mixes both parts' speaker levels, then the blended attenuation and `volume`
/// scale them. Unity 6000.0.71f1, tests/projects/audiopitch SIX_LAYOUTS.md, SIX_SPATIAL.md
/// and INPUT_CONTEXTS.md.
fn input_matrix(
    width: usize,
    mode: i32,
    speakers: Option<&SpeakerLayout>,
    panning: &spatial::Panning,
    pan: f32,
    volume: f32,
) -> (Matrix, usize) {
    let layout = input_layout(width, mode);
    let mut matrix = [0.0; MATRIX_ENTRIES];
    // The Mono output's graph carries its single speaker on both lanes.
    let lanes = if mode == speaker_mode::MONO {
        2
    } else {
        layout.len()
    };
    let entries = lanes * width;
    let [left, right] = spatial::balance(pan);
    let balance = |side| match side {
        Side::L => left,
        Side::R => right,
        Side::C => 1.0,
    };
    let row = |output: usize| &layout[output.min(layout.len().saturating_sub(1))];
    if layout.is_empty() {
        return (matrix, 0);
    }
    if panning.blend <= 0.0 {
        for output in 0..lanes {
            for (input, gain) in row(output)[..width].iter().enumerate() {
                matrix[output * width + input] = gain.gain * (balance(gain.side) * volume);
            }
        }
        return (matrix, entries);
    }
    let three_d = match (mode, speakers) {
        (speaker_mode::MONO, _) => spatial::Speakers::Mono,
        (_, Some(layout)) => spatial::Speakers::Surround(layout),
        _ => spatial::Speakers::Stereo,
    };
    let (flat, blend) = (1.0 - panning.blend, panning.blend);
    let scale = panning.volume * volume;
    let turns = spatial::input_turns(width);
    let mut levels = [0.0; 8];
    for (input, turn) in turns[..width].iter().enumerate() {
        spatial::input_levels_3d(three_d, panning, *turn, &mut levels);
        for output in 0..lanes {
            let gain = row(output)[input];
            let level = if mode == speaker_mode::MONO {
                levels[0]
            } else {
                levels[output]
            };
            matrix[output * width + input] =
                (flat * (gain.gain * balance(gain.side)) + blend * level) * scale;
        }
    }
    (matrix, entries)
}

/// A streamed clip's data from the native side (a video's audio track): fills interleaved frames
/// in place of the managed PCM reader.
#[derive(Clone)]
pub struct StreamProvider(pub std::sync::Arc<dyn Fn(&mut [f32]) + Send + Sync>);

impl std::fmt::Debug for StreamProvider {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("StreamProvider")
    }
}

/// Decoded (or user-made) audio data.
#[derive(Debug, Clone, Default)]
pub struct Clip {
    pub channels: usize,
    pub rate: u32,
    pub frames: usize,
    /// Interleaved; empty for a streamed clip, whose data comes from its PCM reader.
    pub samples: Vec<f32>,
    pub stream: bool,
    /// A streamed clip's native source of data, read instead of its PCM reader.
    pub provider: Option<StreamProvider>,
    /// Whether the clip's `AudioImporter` marked it as ambisonic (`AudioClip.ambisonic`).
    pub ambisonic: bool,
    /// Compressed asset not decompressed on load: negative source pitch plays forward at +1x.
    pub disallows_negative_pitch: bool,
}

impl Clip {
    pub fn new(channels: usize, rate: u32, samples: Vec<f32>) -> Self {
        let channels = channels.max(1);
        Self {
            frames: samples.len() / channels,
            channels,
            rate,
            samples,
            stream: false,
            provider: None,
            ambisonic: false,
            disallows_negative_pitch: false,
        }
    }

    /// Metadata-only clip shell holding 0 bytes of decoded PCM until hydrated on demand.
    pub fn unloaded(channels: usize, rate: u32, frames: usize) -> Self {
        Self {
            frames,
            channels: channels.max(1),
            rate,
            samples: Vec::new(),
            stream: false,
            provider: None,
            ambisonic: false,
            disallows_negative_pitch: false,
        }
    }

    /// The requested input lanes of frame `i`; mono feeds both stereo inputs.
    fn frame<const CHANNELS: usize>(&self, i: usize, pcm16: Option<&[i16]>) -> [f32; CHANNELS] {
        let base = i * self.channels;
        let mut frame = [0.0; CHANNELS];
        if let Some(samples) = pcm16.and_then(|s| s.get(base..base + self.channels)) {
            if self.channels == 1 {
                frame.fill(samples[0] as f32 * PCM16_INV_SCALE);
            } else {
                for (out, &sample) in frame.iter_mut().zip(samples) {
                    *out = sample as f32 * PCM16_INV_SCALE;
                }
            }
        } else if let Some(samples) = self.samples.get(base..base + self.channels) {
            if self.channels == 1 {
                frame.fill(samples[0]);
            } else {
                for (out, sample) in frame.iter_mut().zip(samples) {
                    *out = *sample;
                }
            }
        }
        frame
    }
}

/// Exact inverse of `32768.0` (a power of two, so `i16 as f32 * PCM16_INV_SCALE` is bit-identical
/// to `i16 as f32 / 32768.0` for all 65,536 `i16` values).
const PCM16_INV_SCALE: f32 = 1.0 / 32768.0;

#[inline]
fn f32_to_exact_pcm16(sample: f32) -> Option<i16> {
    if !sample.is_finite() {
        return None;
    }
    let scaled = sample * 32768.0;
    if scaled < i16::MIN as f32 || scaled > i16::MAX as f32 {
        return None;
    }
    let q = scaled.round() as i16;
    if ((q as f32) * PCM16_INV_SCALE).to_bits() == sample.to_bits() {
        Some(q)
    } else {
        None
    }
}

/// Prepared PCM storage for a clip, compacted outside the mixer lock so audio rendering is
/// never stalled by scanning, allocation, or deallocation.
pub enum PreparedClipPcm {
    Empty,
    F32(Vec<f32>),
    I16(Vec<i16>),
}

/// Validates and compacts `samples` into bit-exact 16-bit PCM iff every sample round-trips
/// bit-identically through `i16`. Probes all samples before allocating `Vec<i16>` so non-16-bit
/// clips never allocate a transient buffer.
pub fn prepare_clip_pcm(samples: Vec<f32>) -> PreparedClipPcm {
    if samples.is_empty() {
        return PreparedClipPcm::Empty;
    }
    if samples.iter().all(|&s| f32_to_exact_pcm16(s).is_some()) {
        let mut compact = Vec::with_capacity(samples.len());
        for &s in &samples {
            compact.push(f32_to_exact_pcm16(s).unwrap());
        }
        PreparedClipPcm::I16(compact)
    } else {
        PreparedClipPcm::F32(samples)
    }
}

/// An AudioSource's parameters (a copy of its packet with the curves).
#[derive(Debug, Clone)]
pub struct SourceParams {
    pub clip: u64,
    pub group: u64,
    pub position: Vector3,
    pub velocity: Vector3,
    pub listener_snapshot: Option<(Listener, Vector3)>,
    pub volume: f32,
    pub pitch: f32,
    pub pan_stereo: f32,
    pub spatial_blend: f32,
    pub spread: f32,
    pub doppler_level: f32,
    pub min_distance: f32,
    pub max_distance: f32,
    /// The linear send gain into the reverb zones.
    pub reverb_zone_mix: f32,
    pub rolloff_mode: i32,
    pub priority: i32,
    pub flags: u32,
    pub rolloff_curve: Vec<f32>,
    pub spatial_blend_curve: Vec<f32>,
    pub spread_curve: Vec<f32>,
    /// Single-sample inline curves from measured per-frame evaluation (`curve_length == 1`),
    /// avoiding per-frame heap allocations in `SourceParams::from_packet`.
    pub rolloff_scalar: Option<f32>,
    pub spatial_blend_scalar: Option<f32>,
    pub spread_scalar: Option<f32>,
    /// The enabled filter components of the source's GameObject, in component order.
    pub filters: Vec<AudioFilterDescriptor>,
    /// Why the packet's filter descriptors were refused; the source then keeps its chain.
    pub filters_rejected: Option<String>,
    /// Source `Transform.localToWorldMatrix` (column-major), for spatializer/ambisonic plugins.
    pub source_matrix: [f32; 16],
}

impl Default for SourceParams {
    fn default() -> Self {
        Self {
            clip: 0,
            group: 0,
            position: Vector3::default(),
            velocity: Vector3::default(),
            listener_snapshot: None,
            volume: 1.0,
            pitch: 1.0,
            pan_stereo: 0.0,
            spatial_blend: 0.0,
            spread: 0.0,
            doppler_level: 1.0,
            min_distance: 1.0,
            max_distance: 500.0,
            reverb_zone_mix: 1.0,
            rolloff_mode: spatial::LOGARITHMIC,
            priority: 128,
            flags: 0,
            rolloff_curve: Vec::new(),
            spatial_blend_curve: Vec::new(),
            spread_curve: Vec::new(),
            rolloff_scalar: None,
            spatial_blend_scalar: None,
            spread_scalar: None,
            filters: Vec::new(),
            filters_rejected: None,
            source_matrix: plugin::IDENTITY_MATRIX,
        }
    }
}

/// Copies a packet's filter descriptors into owned memory and checks them.
///
/// # Safety
/// With a count in range, `filters` must be null or point at `filter_count` descriptors.
unsafe fn decode_filters(p: &AudioSourcePacket) -> anyhow::Result<Vec<AudioFilterDescriptor>> {
    // A clipless OnAudioFilterRead source plays its first script as the clip; what a component
    // above that script receives is unmeasured.
    let generator = p.clip == 0 && p.flags & source_flags::FILTER != 0;
    unsafe { decode_descriptors(p.filter_count, p.filters, generator, false) }
}

/// The listener's component descriptors; placement/release validation is on the managed side.
///
/// # Safety
/// As [`decode_filters`], for the frame packet's `filters`.
pub unsafe fn decode_listener_filters(
    p: &AudioFramePacket,
) -> anyhow::Result<Vec<AudioFilterDescriptor>> {
    unsafe { decode_descriptors(p.filter_count, p.filters, false, true) }
}

unsafe fn decode_descriptors(
    count: i32,
    pointer: *const AudioFilterDescriptor,
    generator: bool,
    listener: bool,
) -> anyhow::Result<Vec<AudioFilterDescriptor>> {
    anyhow::ensure!(
        (0..=MAX_SOURCE_FILTERS).contains(&count),
        "AudioSource filter count {count} is outside 0..={MAX_SOURCE_FILTERS}"
    );
    if count == 0 {
        return Ok(Vec::new());
    }
    anyhow::ensure!(
        !pointer.is_null(),
        "AudioSource filter descriptors are null"
    );
    anyhow::ensure!(
        pointer.is_aligned(),
        "AudioSource filter descriptors are misaligned"
    );
    // Copied before returning: the managed array is pinned for this call only.
    let filters = unsafe { std::slice::from_raw_parts(pointer, count as usize) }.to_vec();
    for (i, f) in filters.iter().enumerate() {
        if listener && i > 0 {
            anyhow::ensure!(
                filter_stage::position(filters[i - 1].stage) <= filter_stage::position(f.stage),
                "listener filter script positions are out of order"
            );
        }
        anyhow::ensure!(
            filter_kind::supported(f.kind),
            "unsupported AudioSource filter kind {}",
            f.kind
        );
        anyhow::ensure!(
            if listener {
                filter_stage::valid_listener(f.stage)
            } else {
                f.stage & !(filter_stage::AFTER_SCRIPTS | filter_stage::BYPASSED) == 0
            },
            "invalid audio filter stage {}",
            f.stage
        );
        anyhow::ensure!(
            !(generator && f.stage == filter_stage::BEFORE_SCRIPTS),
            "an AudioSource filter component above a clipless OnAudioFilterRead generator is unsupported"
        );
        anyhow::ensure!(
            [
                f.cutoff,
                f.resonance,
                f.delay,
                f.decay,
                f.dry_mix,
                f.wet_mix
            ]
            .iter()
            .chain(&f.reverb)
            .all(|v| v.is_finite()),
            "AudioSource filter parameters must be finite"
        );
        anyhow::ensure!(
            filters[..i].iter().all(|other| other.id != f.id),
            "duplicate AudioSource filter component {}",
            f.id
        );
    }
    Ok(filters)
}

/// The mixer kernel a filter component reuses: the AudioMixer effect of the same kind. The
/// reverb filter is the SFX Reverb without wet mixing (tests/projects/audioreverb).
fn effect_spec(d: &AudioFilterDescriptor) -> EffectSpec {
    let r = d.reverb;
    EffectSpec {
        id: d.id.to_string(),
        kind: match d.kind {
            filter_kind::LOWPASS => "Lowpass",
            filter_kind::HIGHPASS => "Highpass",
            filter_kind::REVERB => "SFX Reverb",
            filter_kind::DISTORTION => "Distortion",
            filter_kind::CHORUS => "Chorus",
            _ => "Echo",
        }
        .into(),
        bypass: d.stage & filter_stage::BYPASSED != 0,
        gain: 0.0,
        gain_immediate: false,
        gain_ramp_measured: false,
        cutoff: d.cutoff,
        resonance: d.resonance,
        delay: d.delay,
        decay: d.decay,
        max_channels: 0.0,
        dry_mix: d.dry_mix,
        wet_mix: d.wet_mix,
        sfx: (d.kind == filter_kind::REVERB).then(|| sfx_spec(&r)),
        mix_level: None,
        slot_wet_measured: false,
        effect_transitions_measured: false,
        surround_effects_measured: false,
        slot_wet_transitions_measured: false,
        mix_audible: true,
        duck: None,
        send_target: None,
        send_level: 0.0,
        compressor: None,
        eq: None,
        distortion: (d.kind == filter_kind::DISTORTION).then(|| d.cutoff.clamp(0.0, 1.0)),
        flange: None,
        normalize: None,
        pitch_shifter: None,
        native_plugin: None,
        chorus: (d.kind == filter_kind::CHORUS).then(|| super::chorus::ChorusSpec {
            dry: r[0].clamp(0.0, 1.0),
            wet1: r[1].clamp(0.0, 1.0),
            wet2: r[2].clamp(0.0, 1.0),
            wet3: r[3].clamp(0.0, 1.0),
            delay: (r[4] <= 100.0).then_some(r[4].max(0.0)),
            rate: r[5].clamp(0.0, 20.0),
            depth: r[6].clamp(0.0, 1.0),
        }),
    }
}

/// A reverb descriptor's 14 parameters in [`SfxReverbSpec`]'s field order.
fn sfx_spec(r: &[f32; 14]) -> SfxReverbSpec {
    SfxReverbSpec {
        dry_level: r[0],
        room: r[1],
        room_hf: r[2],
        decay_time: r[3],
        decay_hf_ratio: r[4],
        reflections: r[5],
        reflect_delay: r[6],
        reverb: r[7],
        reverb_delay: r[8],
        diffusion: r[9],
        density: r[10],
        hf_reference: r[11],
        room_lf: r[12],
        lf_reference: r[13],
    }
}

/// The reverb zones' SFX Reverb (`AudioReverbZone`; tests/projects/audioreverb). Every source
/// sends its output at its `reverbZoneMix` level; the reverb's output joins the final mix and
/// outlives the sources. The frame's identity retains its histories until the managed zone
/// lifetime ends, as measured by the lifecycle controls.
struct ZoneReverb {
    id: u64,
    measured_startup: bool,
    spec: SfxReverbSpec,
    reverb: SfxReverb,
}

struct SourceFilter {
    id: u64,
    kind: i32,
    stage: i32,
    effect: Effect,
}

enum ListenerStep {
    Scripts(std::ops::Range<usize>),
    Components(std::ops::Range<usize>),
}

/// A source's filter components, each with its own channel histories: no state is shared with
/// another source (or another mixer source of the same GameObject).
#[derive(Default)]
struct FilterChain {
    filters: Vec<SourceFilter>,
    /// Samples went through since the last reset.
    primed: bool,
}

impl std::fmt::Debug for FilterChain {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("FilterChain")
            .field("filters", &self.filters.len())
            .field("primed", &self.primed)
            .finish()
    }
}

impl FilterChain {
    /// Checks every component at `rate` (the Echo history bound) without changing anything.
    fn validate(filters: &[AudioFilterDescriptor], rate: u32, buffer: u32) -> anyhow::Result<()> {
        filters
            .iter()
            .try_for_each(|d| effect_spec(d).validate(rate, buffer))
    }

    /// Matches the components by identity and kind: an unchanged one keeps its histories, a
    /// changed one keeps them and ramps to its new parameters, a new one starts empty. Call
    /// after [`FilterChain::validate`]; a failed allocation then leaves the chain empty.
    fn apply(
        &mut self,
        filters: &[AudioFilterDescriptor],
        rate: u32,
        buffer: u32,
        transitions: bool,
    ) -> anyhow::Result<()> {
        let mut old = std::mem::take(&mut self.filters);
        let mut chain = Vec::with_capacity(filters.len());
        for d in filters {
            let spec = EffectSpec {
                effect_transitions_measured: transitions,
                ..effect_spec(d)
            };
            let effect = match old.iter().position(|f| f.id == d.id && f.kind == d.kind) {
                Some(index) => {
                    let mut effect = old.remove(index).effect;
                    effect.update(spec, rate, buffer)?;
                    if d.stage & filter_stage::RECREATED != 0 {
                        effect.reset();
                    } else if d.stage & filter_stage::RECONNECTED != 0 {
                        effect.restart();
                    }
                    effect
                }
                None => Effect::new(spec, rate, buffer)?,
            };
            chain.push(SourceFilter {
                id: d.id,
                kind: d.kind,
                stage: filter_stage::position(d.stage),
                effect,
            });
        }
        self.filters = chain;
        Ok(())
    }

    fn set_layout(&mut self, config: &MixerConfig, measured: bool, offset: usize) {
        for filter in &mut self.filters {
            filter.effect.set_layout(config.output_channels());
            filter.effect.set_channel_offset(offset);
            filter.effect.spec.surround_effects_measured = measured;
        }
    }

    /// Runs each component across the complete layout before advancing to the next component.
    /// A shared reverb network sees every speaker; other effects retain per-pair histories.
    fn process_layout(
        &mut self,
        lanes: &mut [FilterChain],
        samples: &mut [f32],
        extra: Option<&mut Lanes<'_>>,
        stage: Option<i32>,
        bypass: bool,
        last: bool,
    ) {
        let range = if last {
            self.filters
                .iter()
                .rposition(|f| stage.is_none_or(|s| f.stage == s))
                .map_or(0..0, |index| index..index + 1)
        } else {
            0..self.filters.len()
        };
        self.process_range_layout(lanes, samples, extra, range, stage, bypass);
    }

    fn process_range_layout(
        &mut self,
        lanes: &mut [FilterChain],
        samples: &mut [f32],
        extra: Option<&mut Lanes<'_>>,
        range: std::ops::Range<usize>,
        stage: Option<i32>,
        bypass: bool,
    ) {
        let frames = samples.len() / 2;
        let mut blocks = extra.map(|e| e.pairs(frames));
        let first = range.start;
        for (offset, filter) in self.filters[range].iter_mut().enumerate() {
            let index = first + offset;
            if stage.is_some_and(|s| filter.stage != s) {
                continue;
            }
            if let Some(blocks) = blocks
                .as_mut()
                .filter(|_| !lanes.is_empty() && filter.effect.links_channels())
            {
                filter
                    .effect
                    .process_shared_reverb(samples, &mut blocks[..lanes.len()], bypass);
            } else {
                filter.effect.process(samples, bypass);
                if let Some(blocks) = blocks.as_mut() {
                    for (pair, chain) in lanes.iter_mut().enumerate() {
                        chain.filters[index].effect.process(blocks[pair], bypass);
                    }
                }
            }
            self.primed |= !bypass;
            for lane in lanes.iter_mut() {
                lane.primed |= !bypass;
            }
        }
    }

    /// Runs the components of `stage` on the front pair alone.
    #[cfg(test)]
    fn process(&mut self, samples: &mut [f32], stage: Option<i32>, bypass: bool) {
        self.process_layout(&mut [], samples, None, stage, bypass, false);
    }

    /// A chain of the same components with the same parameters, each starting empty: the
    /// chain of another channel pair.
    fn mirrored(&self, rate: u32, buffer: u32) -> anyhow::Result<Self> {
        let filters = self
            .filters
            .iter()
            .map(|f| {
                Ok(SourceFilter {
                    id: f.id,
                    kind: f.kind,
                    stage: f.stage,
                    effect: f.effect.mirror(rate, buffer)?,
                })
            })
            .collect::<anyhow::Result<_>>()?;
        Ok(Self {
            filters,
            primed: false,
        })
    }

    /// The chain reconnected: each component restarts empty (see [`Effect::restart`]).
    fn restart(&mut self) {
        self.filters.iter_mut().for_each(|f| f.effect.restart());
    }

    /// Clears every history (the source stopped or went idle); the components stay.
    fn reset(&mut self) {
        if self.primed {
            self.filters.iter_mut().for_each(|f| f.effect.reset());
            self.primed = false;
        }
    }

    /// A new output rate (`AudioSettings.Reset`): the components restart empty at it.
    fn reconfigure(&mut self, rate: u32, buffer: u32) -> anyhow::Result<()> {
        for filter in &mut self.filters {
            let spec = filter.effect.spec.clone();
            filter.effect.update(spec, rate, buffer)?;
            filter.effect.reset();
        }
        self.primed = false;
        Ok(())
    }
}

/// One chain per extra channel pair, mirroring `main`: kept when the count is unchanged.
fn sync_lanes(
    lanes: &mut Vec<FilterChain>,
    main: &FilterChain,
    pairs: usize,
    config: &MixerConfig,
) -> anyhow::Result<()> {
    if lanes.len() != pairs {
        lanes.clear();
        for _ in 0..pairs {
            lanes.push(main.mirrored(config.sample_rate, config.buffer_size)?);
        }
    }
    Ok(())
}

/// Assigns the actual layout and global speaker offsets to a component chain and its lanes.
fn configure_chains(
    chain: &mut FilterChain,
    lanes: &mut [FilterChain],
    config: &MixerConfig,
    measured: bool,
) {
    chain.set_layout(config, measured, 0);
    for (pair, lane) in lanes.iter_mut().enumerate() {
        lane.set_layout(config, measured, (pair + 1) * 2);
    }
}

impl SourceParams {
    /// # Safety
    /// The packet's curve pointers must be null or point at `curve_length` floats; its filter
    /// pointer must be null or point at `filter_count` descriptors.
    pub unsafe fn from_packet(p: &AudioSourcePacket) -> Self {
        let curve = |ptr: *const f32| -> (Vec<f32>, Option<f32>) {
            if ptr.is_null() || p.curve_length <= 0 {
                (Vec::new(), None)
            } else if p.curve_length == 1 {
                // SAFETY: caller guarantees `ptr` points at `curve_length` floats.
                (Vec::new(), Some(unsafe { *ptr }))
            } else {
                (
                    unsafe { std::slice::from_raw_parts(ptr, p.curve_length as usize) }.to_vec(),
                    None,
                )
            }
        };
        let (rolloff_curve, rolloff_scalar) = curve(p.rolloff_curve);
        let (spatial_blend_curve, spatial_blend_scalar) = curve(p.spatial_blend_curve);
        let (spread_curve, spread_scalar) = curve(p.spread_curve);
        let (filters, filters_rejected) = match unsafe { decode_filters(p) } {
            Ok(filters) => (filters, None),
            Err(error) => (Vec::new(), Some(format!("{error:#}"))),
        };
        Self {
            clip: p.clip,
            group: p.group,
            position: p.position,
            velocity: p.velocity,
            listener_snapshot: (p.flags & source_flags::LISTENER_SNAPSHOT != 0).then_some((
                Listener {
                    position: p.listener_position,
                    forward: p.listener_forward,
                    up: p.listener_up,
                    velocity: Vector3::default(),
                },
                p.doppler_listener_position,
            )),
            volume: p.volume,
            pitch: p.pitch,
            pan_stereo: p.pan_stereo,
            spatial_blend: p.spatial_blend,
            spread: p.spread,
            doppler_level: p.doppler_level,
            min_distance: p.min_distance,
            max_distance: p.max_distance,
            reverb_zone_mix: p.reverb_zone_mix,
            rolloff_mode: p.rolloff_mode,
            priority: p.priority,
            flags: p.flags,
            rolloff_curve,
            spatial_blend_curve,
            spread_curve,
            rolloff_scalar,
            spatial_blend_scalar,
            spread_scalar,
            filters,
            filters_rejected,
            source_matrix: p.source_matrix,
        }
    }

    pub(crate) fn has(&self, flag: u32) -> bool {
        self.flags & flag != 0
    }
}

/// A streamed clip's data read ahead from its PCM reader. The voice's position counts frames
/// played since `origin`, the clip frame it started (or was sought) at.
#[derive(Debug, Default)]
struct StreamState {
    /// Interleaved frames from played frame `base` on.
    buffer: Vec<f32>,
    base: u64,
    /// The clip frame the next read starts at.
    cursor: usize,
    origin: usize,
}

impl StreamState {
    fn at(origin: usize) -> Self {
        Self {
            cursor: origin,
            origin,
            ..Self::default()
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
struct CompletedVoice {
    end: u64,
    stream_token: i32,
    stream_released: bool,
    rejected: bool,
}

#[derive(Debug)]
struct Voice {
    clip: u64,
    /// In clip frames; for a streamed clip, frames played since it started.
    position: f64,
    start_at: u64,
    end_at: u64,
    paused: bool,
    submitted: bool,
    /// The audio update has not yet published the initial scheduled start.
    start_pending: bool,
    volume_scale: f32,
    /// Non-zero monotonic token tracking a streamed clip's buffer ownership.
    stream_token: i32,
    /// The previous gain matrix, indexed by output and the voice's input width.
    matrix: Matrix,
    fresh: bool,
    /// Startup and measured parameter changes use the same 64-sample gain ramp.
    fade_frames: u32,
    /// Target minus the gain at the start of the current ramp.
    fade_delta: Matrix,
    /// Accumulated gain for the next sample.
    fade_matrix: Matrix,
    stream: Option<StreamState>,
    zone_send: ZoneSendState,
    /// Set after the first rendered frame; gain changes do not make a voice new again.
    rendered: bool,
}

impl Voice {
    fn new(clip: u64, position: f64, start_at: u64, volume_scale: f32) -> Self {
        Self {
            clip,
            position,
            start_at,
            end_at: u64::MAX,
            paused: false,
            submitted: true,
            start_pending: false,
            volume_scale,
            stream_token: 0,
            matrix: [0.0; MATRIX_ENTRIES],
            fresh: true,
            fade_frames: 0,
            fade_delta: [0.0; MATRIX_ENTRIES],
            fade_matrix: [0.0; MATRIX_ENTRIES],
            stream: None,
            zone_send: ZoneSendState::default(),
            rendered: false,
        }
    }

    /// The voice's clip-frame position at completion, including a script stream's origin.
    fn completion_position(&self, clip: Option<&Clip>) -> f64 {
        match (&self.stream, clip) {
            (Some(stream), Some(clip)) if clip.frames > 0 => {
                (stream.origin as f64 + self.position).min(clip.frames as f64)
            }
            (Some(stream), _) => stream.origin as f64 + self.position,
            _ => self.position,
        }
    }

    /// Advances the gain ramp of the first `entries` matrix entries.
    fn advance_fade(&mut self, measured: bool, entries: usize) {
        if self.fade_frames < VOICE_GAIN_RAMP_FRAMES {
            for i in 0..entries {
                self.fade_matrix[i] += self.fade_delta[i] / VOICE_GAIN_RAMP_FRAMES as f32;
            }
            self.fade_frames += 1;
            if measured && self.fade_frames == VOICE_GAIN_RAMP_FRAMES {
                self.fade_matrix = self.matrix;
            }
        }
    }

    /// Advances the gain ramp by `count` frames in O(1) once complete, preserving bit-exact
    /// per-frame ramp accumulation over the remaining ramp window (at most 64 frames).
    fn advance_fade_by(&mut self, count: u64, measured: bool, entries: usize) {
        if count == 0 || self.fade_frames >= VOICE_GAIN_RAMP_FRAMES {
            return;
        }
        let remaining = (VOICE_GAIN_RAMP_FRAMES - self.fade_frames) as u64;
        if measured && count >= remaining {
            self.fade_frames = VOICE_GAIN_RAMP_FRAMES;
            self.fade_matrix = self.matrix;
            return;
        }
        for _ in 0..count.min(remaining) {
            self.advance_fade(measured, entries);
        }
    }
}

/// Thread-safe leaf storage for AudioClip metadata and PCM buffers, shared between the mixer and
/// control/microphone threads without contending on the mixer render lock or holding locks across
/// managed audio callbacks.
#[derive(Default)]
pub struct ClipStore {
    pub(crate) clips: HashMap<u64, Clip>,
    /// Lossless bit-exact 16-bit PCM storage for hydrated backed clips whose samples round-trip
    /// identically through `i16` (`clip.samples` stays empty while resident here, halving RAM).
    pub(crate) clip_pcm16: HashMap<u64, Vec<i16>>,
    /// Backing asset GUID for project clips whose PCM can be loaded lazily
    /// and freed on `UnloadAudioData()` or stream completion.
    pub(crate) clip_backings: HashMap<u64, String>,
}

impl ClipStore {
    pub fn add_clip(&mut self, handle: u64, clip: Clip) {
        self.clip_backings.remove(&handle);
        self.clip_pcm16.remove(&handle);
        self.clips.insert(handle, clip);
    }

    pub fn add_clip_pcm(&mut self, handle: u64, mut clip: Clip, pcm: PreparedClipPcm) {
        self.clip_backings.remove(&handle);
        match pcm {
            PreparedClipPcm::Empty => {
                self.clip_pcm16.remove(&handle);
                clip.samples = Vec::new();
            }
            PreparedClipPcm::F32(samples) => {
                self.clip_pcm16.remove(&handle);
                clip.frames = samples.len() / clip.channels.max(1);
                clip.samples = samples;
            }
            PreparedClipPcm::I16(samples) => {
                clip.frames = samples.len() / clip.channels.max(1);
                clip.samples = Vec::new();
                self.clip_pcm16.insert(handle, samples);
            }
        }
        self.clips.insert(handle, clip);
    }

    pub fn add_backed_clip(&mut self, handle: u64, clip: Clip, backing: String) {
        self.clip_pcm16.remove(&handle);
        self.clip_backings.insert(handle, backing);
        self.clips.insert(handle, clip);
    }

    pub fn set_clip_provider(&mut self, handle: u64, provider: StreamProvider) -> bool {
        match self.clips.get_mut(&handle) {
            Some(clip) if clip.stream => {
                clip.provider = Some(provider);
                true
            }
            _ => false,
        }
    }

    pub fn clip_memory(&self) -> (usize, usize) {
        let f32_bytes: usize = self
            .clips
            .values()
            .map(|c| c.samples.len() * std::mem::size_of::<f32>())
            .sum();
        let i16_bytes: usize = self
            .clip_pcm16
            .values()
            .map(|s| s.len() * std::mem::size_of::<i16>())
            .sum();
        (self.clips.len(), f32_bytes + i16_bytes)
    }

    pub fn clip(&self, handle: u64) -> Option<&Clip> {
        self.clips.get(&handle)
    }

    pub fn clip_mut(&mut self, handle: u64) -> Option<&mut Clip> {
        self.clips.get_mut(&handle)
    }

    pub fn release_clip(&mut self, handle: u64) {
        self.clip_backings.remove(&handle);
        self.clip_pcm16.remove(&handle);
        self.clips.remove(&handle);
    }

    pub fn clip_backing_if_unloaded(&self, handle: u64) -> Option<String> {
        let clip = self.clips.get(&handle)?;
        let has_pcm16 = self.clip_pcm16.get(&handle).is_some_and(|s| !s.is_empty());
        if clip.stream || !clip.samples.is_empty() || has_pcm16 || clip.frames == 0 {
            return None;
        }
        self.clip_backings.get(&handle).cloned()
    }

    pub fn set_clip_pcm(
        &mut self,
        handle: u64,
        pcm: PreparedClipPcm,
    ) -> (bool, Option<PreparedClipPcm>) {
        let Some(clip) = self.clips.get_mut(&handle) else {
            return (false, Some(pcm));
        };
        let has_pcm16 = self.clip_pcm16.get(&handle).is_some_and(|s| !s.is_empty());
        if !clip.samples.is_empty() || has_pcm16 {
            return (true, Some(pcm));
        }
        let channels = clip.channels.max(1);
        match pcm {
            PreparedClipPcm::Empty => {
                clip.frames = 0;
                clip.samples = Vec::new();
                self.clip_pcm16.remove(&handle);
            }
            PreparedClipPcm::F32(samples) => {
                clip.frames = samples.len() / channels;
                self.clip_pcm16.remove(&handle);
                clip.samples = samples;
            }
            PreparedClipPcm::I16(samples) => {
                clip.frames = samples.len() / channels;
                clip.samples = Vec::new();
                self.clip_pcm16.insert(handle, samples);
            }
        }
        (true, None)
    }

    pub fn unload_clip_samples_unchecked(
        &mut self,
        handle: u64,
    ) -> (bool, Option<PreparedClipPcm>) {
        if !self.clip_backings.contains_key(&handle) {
            return (false, None);
        }
        let Some(clip) = self.clips.get_mut(&handle) else {
            return (false, None);
        };
        if !clip.samples.is_empty() {
            let old = std::mem::take(&mut clip.samples);
            return (true, Some(PreparedClipPcm::F32(old)));
        }
        if let Some(old) = self.clip_pcm16.remove(&handle) {
            return (true, Some(PreparedClipPcm::I16(old)));
        }
        (true, None)
    }

    /// Read-only `GetData` under a shared read lock (concurrent with the audio render thread).
    pub fn clip_data_read(&self, handle: u64, offset: usize, data: &mut [f32]) -> bool {
        let Some(clip) = self.clips.get(&handle) else {
            return false;
        };
        if clip.stream {
            return false;
        }
        if let Some(pcm16) = self.clip_pcm16.get(&handle) {
            let total = pcm16.len();
            if total == 0 {
                return false;
            }
            let start = (offset % clip.frames.max(1)) * clip.channels;
            for (i, value) in data.iter_mut().enumerate() {
                let at = (start + i) % total;
                *value = (pcm16[at] as f32) * PCM16_INV_SCALE;
            }
            return true;
        }
        let total = clip.samples.len();
        if total == 0 {
            return false;
        }
        let start = (offset % clip.frames.max(1)) * clip.channels;
        for (i, value) in data.iter_mut().enumerate() {
            let at = (start + i) % total;
            *value = clip.samples[at];
        }
        true
    }

    /// Mutable `SetData` under an exclusive write lock.
    pub fn clip_data_write(&mut self, handle: u64, offset: usize, data: &[f32]) -> bool {
        let Some(clip) = self.clips.get_mut(&handle) else {
            return false;
        };
        if clip.stream {
            return false;
        }
        if let Some(pcm16) = self.clip_pcm16.get_mut(&handle) {
            let total = pcm16.len();
            if total == 0 {
                return false;
            }
            let start = (offset % clip.frames.max(1)) * clip.channels;
            if data.iter().all(|&v| f32_to_exact_pcm16(v).is_some()) {
                for (i, &value) in data.iter().enumerate() {
                    let at = (start + i) % total;
                    pcm16[at] = f32_to_exact_pcm16(value).unwrap();
                }
                return true;
            }
            let promoted: Vec<f32> = pcm16
                .iter()
                .map(|&s| (s as f32) * PCM16_INV_SCALE)
                .collect();
            self.clip_pcm16.remove(&handle);
            clip.samples = promoted;
        }
        let total = clip.samples.len();
        if total == 0 {
            return false;
        }
        let start = (offset % clip.frames.max(1)) * clip.channels;
        for (i, &value) in data.iter().enumerate() {
            let at = (start + i) % total;
            clip.samples[at] = value;
        }
        true
    }
}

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

#[derive(Debug, Default)]
pub struct Source {
    pub params: SourceParams,
    /// Computed once per render chunk and reused while mixing this source's voices.
    spatial: spatial::Spatialized,
    /// Mixer spatial epoch for which `spatial` is valid (0 = dirty).
    cached_spatial_epoch: u64,
    main: Option<Voice>,
    one_shots: Vec<Voice>,
    /// Where the next `Play` starts (`time` set while stopped).
    pending_position: f64,
    /// Last explicit seek position, restored on natural/scheduled completion (6000.0).
    saved_seek_position: f64,
    is_virtual: bool,
    output: Option<SharedRing>,
    generator: GeneratorState,
    generator_gain: Option<ParameterRamp>,
    played: bool,
    // Processing survives natural voice completion; explicit Stop tears it down.
    filter_started: bool,
    filter_paused: bool,
    filtered: Vec<f32>,
    /// The scripts' buffer in the output layout's channel count (see [`call_in_layout`]).
    layout_scratch: Vec<f32>,
    bypass_dry: Vec<f32>,
    filtered_offset: usize,
    component_playback: bool,
    completed_shots: Vec<CompletedVoice>,
    completed_main: Option<CompletedVoice>,
    /// A render-side admission failure awaiting a control-thread diagnostic.
    input_rejected: bool,
    completion_frontier: u64,
    /// Its filter components (`params.filters`), with this source's own state.
    chain: FilterChain,
    /// The same components on each extra channel pair of the output layout.
    lanes: Vec<FilterChain>,
    /// The extra channel pairs of `filtered` and `bypass_dry`, one buffer length per pair.
    filtered_extra: Vec<f32>,
    bypass_extra: Vec<f32>,
    /// The mixer frame up to which the components still run after the last voice ended.
    chain_tail: Option<u64>,
    /// Explicit Stop freezes component histories until playback resumes.
    components_stopped: bool,
    /// Native audio spatializer DSP instance (owned per source while `spatialize` is enabled).
    spatializer_dsp: Option<PluginInstance>,
    /// Native ambisonic decoder DSP instance (active when playing an ambisonic clip).
    ambisonic_dsp: Option<PluginInstance>,
    /// The plugin definitions (their addresses) whose `create` failed for this source: not
    /// retried until `spatialize` changes, another plugin is selected or audio restarts.
    spatializer_failed: Option<usize>,
    ambisonic_failed: Option<usize>,
    /// Cached `SetAmbisonicDecoderFloat` values (`f32::INFINITY` sentinel = never set).
    ambisonic_params: Vec<f32>,
    /// Preallocated scratch buffers for native plugin DSP callbacks (zero render-thread allocs).
    plugin_in: Vec<f32>,
    plugin_out: Vec<f32>,
    ambi_in: Vec<f32>,
    ambi_out: Vec<f32>,
    /// Distance attenuation applied before/after spatializer DSP for the current render chunk.
    spatializer_pre_attn: f32,
    spatializer_post_attn: f32,
}

impl Source {
    fn tracked_stream_tokens(&self) -> usize {
        usize::from(self.main.as_ref().is_some_and(|v| v.stream_token != 0))
            + usize::from(
                self.completed_main
                    .is_some_and(|v| !v.stream_released && v.stream_token != 0),
            )
            + self
                .one_shots
                .iter()
                .filter(|v| v.stream_token != 0)
                .count()
            + self
                .completed_shots
                .iter()
                .filter(|v| !v.stream_released && v.stream_token != 0)
                .count()
    }
    /// Sizes the scripts', plugins' and components' buffers for `config` on the control thread, so
    /// the first render after Play, Stop or a configuration change does not allocate.
    fn reserve_buffers(&mut self, config: &MixerConfig) {
        let channels = config.output_channels();
        let reserve = |buffer: &mut Vec<f32>, samples: usize| {
            buffer.reserve(samples.saturating_sub(buffer.len()));
        };
        let frames = config.buffer_size.max(1) as usize;
        reserve(
            &mut self.layout_scratch,
            config.buffer_size.max(BLOCK as u32) as usize * channels,
        );
        reserve(&mut self.filtered, frames * 2);
        reserve(&mut self.generator.current, frames * channels);
        reserve(&mut self.generator.next, frames * channels);
        self.reserve_lanes(config);
        self.reserve_plugin_buffers(config);
    }

    /// Creates the source's spatializer instance from `def` when it has none, then sizes the
    /// plugin buffers.
    fn attach_spatializer(
        &mut self,
        def: Option<std::sync::Arc<plugin::EffectDef>>,
        config: &MixerConfig,
    ) {
        if self.spatializer_dsp.is_none()
            && let Some(def) = def
        {
            let id = std::sync::Arc::as_ptr(&def) as usize;
            if self.spatializer_failed != Some(id) {
                self.spatializer_dsp = PluginInstance::new(def, InstanceKind::Spatializer, config);
                self.spatializer_failed = self.spatializer_dsp.is_none().then_some(id);
            }
        }
        if self.spatializer_dsp.is_some() {
            self.reserve_buffers(config);
        }
    }

    fn reserve_plugin_buffers(&mut self, config: &MixerConfig) {
        if self.spatializer_dsp.is_none() && self.ambisonic_dsp.is_none() {
            return;
        }
        let frames = config.buffer_size.max(1) as usize;
        let plugin_len = frames * config.output_channels().max(2);
        if self.plugin_in.len() < plugin_len {
            self.plugin_in.resize(plugin_len, 0.0);
        }
        if self.plugin_out.len() < plugin_len {
            self.plugin_out.resize(plugin_len, 0.0);
        }
        if self.ambisonic_dsp.is_some() {
            let ambi_len = frames * MAX_INPUT_CHANNELS.max(MAX_OUTPUT_CHANNELS);
            if self.ambi_in.len() < ambi_len {
                self.ambi_in.resize(ambi_len, 0.0);
            }
            if self.ambi_out.len() < ambi_len {
                self.ambi_out.resize(ambi_len, 0.0);
            }
        }
    }

    /// Sizes the extra pairs' script and bypass buffers for `config` on the control thread.
    fn reserve_lanes(&mut self, config: &MixerConfig) {
        let pairs = config.extra_pairs();
        let length = config.buffer_size.max(1) as usize * 2;
        self.filtered_extra.resize(pairs * length, 0.0);
        self.bypass_extra.resize(
            pairs * config.buffer_size.max(BLOCK as u32) as usize * 2,
            0.0,
        );
    }

    fn process_components(
        &mut self,
        samples: &mut [f32],
        extra: Option<&mut Lanes<'_>>,
        stage: Option<i32>,
        bypass: bool,
        last: bool,
    ) {
        self.chain
            .process_layout(&mut self.lanes, samples, extra, stage, bypass, last);
    }

    /// `begin`: the extra pairs' dry signal moves aside and the pairs carry silence, as
    /// [`Source::begin_bypass`] does for the front pair; otherwise it joins them again.
    fn bypass_lanes(&mut self, extra: Option<&mut Lanes<'_>>, frames: usize, begin: bool) {
        let Some(extra) = extra else {
            return;
        };
        let length = self.bypass_extra.len() / self.lanes.len().max(1);
        for pair in 0..self.lanes.len() {
            let Some(dry) = self
                .bypass_extra
                .get_mut(pair * length..pair * length + frames * 2)
            else {
                return;
            };
            let samples = extra.pair(pair, frames);
            if begin {
                dry.copy_from_slice(samples);
                samples.fill(0.0);
            } else {
                for (sample, dry) in samples.iter_mut().zip(dry.iter()) {
                    *sample += *dry;
                }
            }
        }
    }

    fn reset_chains(&mut self) {
        self.chain.reset();
        self.lanes.iter_mut().for_each(FilterChain::reset);
    }

    fn filter_only(&self) -> bool {
        self.params.clip == 0 && self.params.has(source_flags::FILTER) && self.main.is_some()
    }

    fn begin_bypass(&mut self, samples: &mut [f32]) {
        self.bypass_dry[..samples.len()].copy_from_slice(samples);
        samples.fill(0.0);
    }

    fn scale_generator(
        &mut self,
        samples: &mut [f32],
        mut extra: Option<&mut Lanes<'_>>,
        target: f32,
    ) {
        let gain = self
            .generator_gain
            .get_or_insert_with(|| ParameterRamp::new(0.0));
        for (frame, stereo) in samples.chunks_exact_mut(2).enumerate() {
            let value = gain.gain(target, VOICE_GAIN_RAMP_FRAMES);
            if value != 1.0 {
                stereo[0] *= value;
                stereo[1] *= value;
                if let Some(lanes) = extra.as_deref_mut() {
                    for channel in 0..lanes.channels {
                        let i = lanes.index(channel, frame);
                        lanes.samples[i] *= value;
                    }
                }
            }
        }
    }

    /// Active components of a bypassed source process silence; their output (tails of earlier
    /// input) joins the dry route.
    fn run_bypassed_components(
        &mut self,
        samples: &mut [f32],
        mut extra: Option<&mut Lanes<'_>>,
        stage: Option<i32>,
        last: bool,
    ) {
        if self.chain.filters.is_empty() {
            return;
        }
        let Some(silence) = self.bypass_dry.get_mut(..samples.len()) else {
            return;
        };
        silence.fill(0.0);
        self.bypass_extra.fill(0.0);
        let stride = self.bypass_extra.len() / self.lanes.len().max(1);
        let mut lanes = Lanes {
            samples: &mut self.bypass_extra,
            stride,
            offset: 0,
            channels: extra.as_ref().map_or(0, |e| e.channels),
        };
        self.chain.process_layout(
            &mut self.lanes,
            silence,
            extra.as_ref().map(|_| &mut lanes),
            stage,
            false,
            last,
        );
        for (sample, wet) in samples.iter_mut().zip(silence.iter()) {
            *sample += *wet;
        }
        if let Some(extra) = extra.as_mut() {
            for pair in 0..self.lanes.len() {
                for (sample, wet) in extra
                    .pair(pair, samples.len() / 2)
                    .iter_mut()
                    .zip(&self.bypass_extra[pair * stride..pair * stride + samples.len()])
                {
                    *sample += *wet;
                }
            }
        }
    }

    fn end_bypass(&self, samples: &mut [f32]) {
        for (sample, dry) in samples.iter_mut().zip(&self.bypass_dry) {
            *sample += *dry;
        }
    }

    fn active(&self) -> bool {
        self.main.as_ref().is_some_and(|v| !v.paused) || self.one_shots.iter().any(|v| !v.paused)
    }
}

/// Clipless filters supply PCM ahead of playback, in configured DSP buffers. The
/// first pull primes the current and next buffer; later pulls consume the prior
/// callback's samples while requesting the next one. Pausing preserves that queue.
#[derive(Debug, Default)]
struct GeneratorState {
    current: Vec<f32>,
    next: Vec<f32>,
    offset: usize,
}

impl GeneratorState {
    /// An empty queue that keeps `previous`'s buffers, so the next fill reuses them.
    fn restarted(mut previous: Self) -> Self {
        previous.current.clear();
        previous.next.clear();
        previous.offset = 0;
        previous
    }

    /// Fills stereo `out` from DSP buffers of `frames` frames generated in the output layout's
    /// `channels` (Unity 6000.0.71f1 passes the layout's channel count to a clipless source's
    /// `OnAudioFilterRead`, tests/projects/audiopitch `context_*_generator`).
    fn render(
        &mut self,
        handle: u64,
        out: &mut [f32],
        mut extra: Option<&mut Lanes<'_>>,
        frames: usize,
        channels: usize,
        callback: Option<Callback>,
    ) {
        let length = frames * channels;
        let fill = |buffer: &mut Vec<f32>| {
            buffer.resize(length, 0.0);
            buffer.fill(0.0);
            if let Some(cb) = callback {
                invoke_callback(
                    cb,
                    callback::SOURCE_FILTER,
                    handle,
                    buffer.as_mut_ptr(),
                    frames as i32,
                    channels as i32,
                    0,
                );
            }
        };
        if self.current.len() != length {
            self.current.clear();
            self.next.clear();
            self.offset = 0;
            fill(&mut self.current);
        }
        let mut written = 0;
        while written < out.len() {
            if self.offset == 0 {
                fill(&mut self.next);
            }
            let count = ((out.len() - written) / 2).min((length - self.offset) / channels);
            fold(
                &self.current[self.offset..self.offset + count * channels],
                &mut out[written..written + count * 2],
                extra
                    .as_deref_mut()
                    .map(|lanes| lanes.advanced(written / 2))
                    .as_mut(),
            );
            written += count * 2;
            self.offset += count * channels;
            if self.offset == length {
                std::mem::swap(&mut self.current, &mut self.next);
                self.offset = 0;
            }
        }
    }
}

/// A mixer group's effective level (its volume chain down to the master, mute and solo).
#[derive(Debug, Clone, Copy)]
pub struct Group {
    pub gain: f32,
    pub pitch: f32,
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

#[derive(Default)]
struct DeferredListenerReturn {
    bypass: bool,
    zone: bool,
}

fn sum_listener_return(
    mix: &mut [f32],
    extra: &mut [f32],
    front: &[f32],
    lanes: &[f32],
    n: usize,
    pairs: usize,
) {
    for (sample, value) in mix[..n * 2].iter_mut().zip(&front[..n * 2]) {
        *sample += *value;
    }
    for pair in 0..pairs {
        let range = pair * BLOCK * 2..pair * BLOCK * 2 + n * 2;
        for (sample, value) in extra[range.clone()].iter_mut().zip(&lanes[range]) {
            *sample += *value;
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

struct SavedVoiceState {
    source: u64,
    one_shot: Option<usize>,
    position: f64,
    matrix: Matrix,
    fresh: bool,
    fade_frames: u32,
    fade_delta: Matrix,
    fade_matrix: Matrix,
    rendered: bool,
    pitch: PlaybackPitch,
    target: Matrix,
    entries: usize,
    looping: bool,
    measured_resampling: bool,
    measured_matrix: bool,
}

struct SavedGroupState {
    handle: u64,
    rendered: usize,
    last_active: u64,
    energy: f64,
}

struct SavedEffectState {
    group: u64,
    lane: Option<usize>,
    index: usize,
    frames: u64,
    ramp_position: u32,
}

/// Children before their parents, and a group with a Send before the group of its target unit;
/// otherwise deeper groups first, then by handle, so independent sums stay deterministic. A
/// cycle through sends fails: the Editor refuses one and Native's order for it is unmeasured.
fn processing_order(specs: &HashMap<u64, &GroupSpec>) -> anyhow::Result<Vec<u64>> {
    let depth = |h: u64| {
        let mut d = 0;
        let mut p = h;
        while let Some(spec) = specs.get(&p) {
            d += 1;
            p = spec.parent;
            if p == 0 || d > specs.len() {
                break;
            }
        }
        d
    };
    let mut order: Vec<u64> = specs.keys().copied().collect();
    order.sort_by_key(|h| (std::cmp::Reverse(depth(*h)), *h));
    let owner: HashMap<&str, u64> = specs
        .iter()
        .flat_map(|(h, spec)| spec.effects.iter().map(move |e| (e.id.as_str(), *h)))
        .collect();
    let mut before: HashMap<u64, Vec<u64>> = HashMap::new();
    for (&h, spec) in specs {
        if specs.contains_key(&spec.parent) {
            before.entry(spec.parent).or_default().push(h);
        }
        for target in spec.effects.iter().filter_map(|e| e.send_target.as_deref()) {
            if let Some(&group) = owner.get(target) {
                before.entry(group).or_default().push(h);
            }
        }
    }
    // The depth order already satisfies the parent edges, so this keeps it unless a send
    // requires a later group first.
    let mut done = HashSet::new();
    let mut result = Vec::with_capacity(order.len());
    while result.len() < order.len() {
        let next = order.iter().copied().find(|h| {
            !done.contains(h)
                && before
                    .get(h)
                    .is_none_or(|b| b.iter().all(|d| done.contains(d)))
        });
        let Some(next) = next else {
            anyhow::bail!("cyclic AudioMixer send routing");
        };
        done.insert(next);
        result.push(next);
    }
    Ok(result)
}

fn frame_of(seconds: f64, rate: u32) -> u64 {
    (seconds.max(0.0) * rate as f64).round() as u64
}

fn source_spatial(
    p: &SourceParams,
    listener: &Listener,
    config: MixerConfig,
    speakers: Option<&SpeakerLayout>,
) -> spatial::Spatialized {
    let (sampled_listener, doppler_listener_position) = p
        .listener_snapshot
        .map_or((*listener, None), |(pose, doppler)| (pose, Some(doppler)));
    spatial::spatialize_in(
        &SourceSpatial {
            position: p.position,
            velocity: p.velocity,
            doppler_listener_position,
            pan_stereo: p.pan_stereo,
            spatial_blend: p.spatial_blend,
            spread: p.spread,
            doppler_level: p.doppler_level,
            min_distance: p.min_distance,
            max_distance: p.max_distance,
            rolloff_mode: p.rolloff_mode,
            rolloff_curve: p
                .rolloff_scalar
                .as_ref()
                .map(std::slice::from_ref)
                .or_else(|| (!p.rolloff_curve.is_empty()).then_some(&p.rolloff_curve[..])),
            spatial_blend_curve: p
                .spatial_blend_scalar
                .as_ref()
                .map(std::slice::from_ref)
                .or_else(|| {
                    (!p.spatial_blend_curve.is_empty()).then_some(&p.spatial_blend_curve[..])
                }),
            spread_curve: p
                .spread_scalar
                .as_ref()
                .map(std::slice::from_ref)
                .or_else(|| (!p.spread_curve.is_empty()).then_some(&p.spread_curve[..])),
        },
        &sampled_listener,
        config.rolloff_scale,
        config.doppler_factor,
        p.has(source_flags::SPATIAL_STEREO),
        speakers,
    )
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

    /// Immediately updates `AudioSource.spatialize` on a source so consecutive
    /// `spatialize = false; spatialize = true;` transitions release the previous spatializer DSP
    /// before attaching the currently selected spatializer plugin.
    pub fn source_set_spatialize(&mut self, handle: u64, spatialize: bool) {
        self.prepare_source(handle);
        let active_def = spatialize
            .then(|| self.plugins.active_spatializer())
            .flatten();
        let config = self.config;
        let zone_exists = self.zone.is_some();
        let source = self.sources.entry(handle).or_default();
        // Changing `spatialize` tries a plugin that failed to create again.
        source.spatializer_failed = None;
        if spatialize {
            source.params.flags |= source_flags::SPATIALIZE;
            source.attach_spatializer(active_def, &config);
            say_generator_spatializer(source);
            if zone_exists {
                say_plugin_zone_send(source);
            }
        } else {
            source.params.flags &= !source_flags::SPATIALIZE;
            source.spatializer_dsp = None;
            if !source.params.has(source_flags::FILTER) && source.ambisonic_dsp.is_none() {
                source.filtered.clear();
                source.filtered_offset = 0;
            }
        }
    }

    fn ensure_spatializer_dsp(&mut self, handle: u64) -> Option<&mut PluginInstance> {
        self.prepare_source(handle);
        let has_flag = self
            .sources
            .get(&handle)
            .is_some_and(|s| s.params.has(source_flags::SPATIALIZE));
        if !has_flag {
            return None;
        }
        let needs_create = self
            .sources
            .get(&handle)
            .is_some_and(|s| s.spatializer_dsp.is_none());
        if needs_create {
            let def = self.plugins.active_spatializer()?;
            let config = self.config;
            self.sources
                .get_mut(&handle)?
                .attach_spatializer(Some(def), &config);
        }
        self.sources
            .get_mut(&handle)
            .and_then(|s| s.spatializer_dsp.as_mut())
    }

    pub fn set_spatializer_float(&mut self, handle: u64, index: i32, value: f32) -> bool {
        let Some(dsp) = self.ensure_spatializer_dsp(handle) else {
            return false;
        };
        dsp.set_float(index, value)
    }

    pub fn get_spatializer_float(&mut self, handle: u64, index: i32) -> Option<f32> {
        let dsp = self.ensure_spatializer_dsp(handle)?;
        dsp.get_float(index)
    }

    pub fn set_ambisonic_float(&mut self, handle: u64, index: i32, value: f32) -> bool {
        let Some(def) = self.plugins.active_ambisonic() else {
            return false;
        };
        if index < 0 || (index as u32) >= def.num_parameters {
            return false;
        }
        self.prepare_source(handle);
        let source = self.sources.entry(handle).or_default();
        if source.ambisonic_params.len() < def.num_parameters as usize {
            source
                .ambisonic_params
                .resize(def.num_parameters as usize, f32::INFINITY);
        }
        source.ambisonic_params[index as usize] = value;
        if let Some(dsp) = source.ambisonic_dsp.as_mut() {
            return dsp.set_float(index, value);
        }
        true
    }

    pub fn get_ambisonic_float(&mut self, handle: u64, index: i32) -> Option<f32> {
        let def = self.plugins.active_ambisonic()?;
        if index < 0 || (index as u32) >= def.num_parameters {
            return None;
        }
        let source = self.sources.get(&handle)?;
        let cached = *source.ambisonic_params.get(index as usize)?;
        (cached < f32::INFINITY).then_some(cached)
    }

    pub fn effect_get_float_buffer(
        &mut self,
        group_handle: u64,
        effect_id: &str,
        name: &str,
        out: &mut [f32],
    ) -> bool {
        if let Some(node) = self.group_nodes.get_mut(&group_handle)
            && let Some(effect) = node.effects.iter_mut().find(|e| e.spec.id == effect_id)
        {
            return effect.get_float_buffer(name, out);
        }
        false
    }

    // ------------------------------------------------------------------ clips

    pub(crate) fn clip_store(&self) -> Arc<RwLock<ClipStore>> {
        self.clip_store.clone()
    }

    pub(crate) fn listener_output_ring(&self) -> SharedRing {
        self.listener_output.clone()
    }

    pub(crate) fn listener_output_wanted_flag(&self) -> Arc<AtomicBool> {
        self.listener_output_wanted.clone()
    }

    pub(crate) fn attach_source_output_ring(
        &mut self,
        handle: u64,
        ring: SharedRing,
        create_if_missing: bool,
    ) -> Option<SharedRing> {
        if create_if_missing {
            self.prepare_source(handle);
            let source = self.sources.entry(handle).or_default();
            if source.output.is_none() {
                source.output = Some(ring);
                return None;
            }
        } else if let Some(source) = self.sources.get_mut(&handle)
            && source.output.is_none()
        {
            source.output = Some(ring);
            return None;
        }
        Some(ring)
    }

    pub(crate) fn source_output_ring(&self, handle: u64) -> Option<SharedRing> {
        self.sources.get(&handle).and_then(|s| s.output.clone())
    }

    pub(crate) fn drain_completed_stream_tokens(&mut self, out: &mut Vec<(u64, i32)>) {
        out.extend(self.completed_stream_tokens.drain(..));
    }

    /// Snapshots every live source's state and active-voice multichannel metadata into `out`
    /// under `clip_store.read()`, releasing `clip_store` before returning so callers never nest
    /// `PublishedState` and `ClipStore`.
    pub(crate) fn snapshot_source_states(&self, out: &mut Vec<PublishedSourceSnapshot>) {
        out.clear();
        let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
        for (&handle, source) in &self.sources {
            let state = self.source_state_with_clips(source, &store.clips);
            let active_main_clip = source.main.as_ref().map_or(0, |v| v.clip);
            let active_multichannel_one_shot = source
                .one_shots
                .iter()
                .any(|v| store.clips.get(&v.clip).is_some_and(|c| c.channels > 2));
            out.push(PublishedSourceSnapshot {
                handle,
                state,
                active_main_clip,
                active_multichannel_one_shot,
                input_rejected: source.input_rejected,
            });
        }
    }

    pub(crate) fn input_mode_rejects_clip(
        params: &SourceParams,
        multichannel_voices: bool,
        speaker_mode: i32,
        has_active_ambi: bool,
        clip: Option<&Clip>,
    ) -> bool {
        if has_active_ambi && clip.is_some_and(|c| c.ambisonic) {
            false
        } else {
            InputMode::of(params, multichannel_voices, speaker_mode).rejects(clip)
        }
    }

    pub fn add_clip(&mut self, handle: u64, clip: Clip) {
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .add_clip(handle, clip);
    }

    /// Registers an unbacked clip (such as an AssetBundle clip that must stay resident even after
    /// `AssetBundle.Unload(false)` closes the archive) with pre-compacted PCM.
    pub fn add_clip_pcm(&mut self, handle: u64, clip: Clip, pcm: PreparedClipPcm) {
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .add_clip_pcm(handle, clip, pcm);
    }

    /// Registers a clip backed by an imported asset key whose PCM can be hydrated on demand and
    /// released via [`Self::unload_clip_samples`].
    pub fn add_backed_clip(&mut self, handle: u64, clip: Clip, backing: String) {
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .add_backed_clip(handle, clip, backing);
    }

    /// Gives a streamed clip a native source of data; false for a missing or unstreamed clip.
    pub fn set_clip_provider(&mut self, handle: u64, provider: StreamProvider) -> bool {
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .set_clip_provider(handle, provider)
    }

    /// The clips held and the bytes of their samples (for the memory trace).
    pub fn clip_memory(&self) -> (usize, usize) {
        self.clip_store
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .clip_memory()
    }

    pub fn release_clip(&mut self, handle: u64) {
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .release_clip(handle);
    }

    /// True while any main or one-shot voice currently references `handle`.
    pub fn is_clip_in_use(&self, handle: u64) -> bool {
        self.sources.values().any(|s| {
            s.main.as_ref().is_some_and(|v| v.clip == handle)
                || s.one_shots.iter().any(|v| v.clip == handle)
        })
    }

    /// Returns the backing asset GUID when `handle` is an asset clip whose PCM samples
    /// are currently unloaded and non-empty in metadata.
    pub fn clip_backing_if_unloaded(&self, handle: u64) -> Option<String> {
        self.clip_store
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .clip_backing_if_unloaded(handle)
    }

    /// Installs pre-compacted PCM samples for a previously unloaded clip without overwriting
    /// samples that are already resident (preserving any `AudioClip.SetData` modifications).
    /// Returns `(installed_or_resident, displaced_pcm)` so any dropped buffer can be freed
    /// outside the mixer lock.
    pub fn set_clip_pcm(
        &mut self,
        handle: u64,
        pcm: PreparedClipPcm,
    ) -> (bool, Option<PreparedClipPcm>) {
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .set_clip_pcm(handle, pcm)
    }

    /// Convenience wrapper around [`Self::set_clip_pcm`] that prepares PCM and installs it.
    pub fn set_clip_samples(&mut self, handle: u64, samples: Vec<f32>) -> bool {
        self.set_clip_pcm(handle, prepare_clip_pcm(samples)).0
    }

    /// Releases the decoded PCM buffer of a backed clip when no active voice is playing it.
    /// Returns `(unloaded, freed_pcm)` so callers can drop the freed buffer outside the mixer lock.
    pub fn unload_clip_samples(&mut self, handle: u64) -> (bool, Option<PreparedClipPcm>) {
        if self.is_clip_in_use(handle) {
            return (false, None);
        }
        self.clip_store
            .write()
            .unwrap_or_else(|e| e.into_inner())
            .unload_clip_samples_unchecked(handle)
    }

    /// `GetData`/`SetData`: `data.len()` samples from frame `offset` on, wrapping around the end
    /// of the clip. False for a missing or streamed clip.
    pub fn clip_data(&mut self, handle: u64, offset: usize, data: &mut [f32], write: bool) -> bool {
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

    // ------------------------------------------------------------------ sources

    fn prepare_source(&mut self, handle: u64) {
        self.sources.entry(handle).or_default();
        let additional = self.sources.len().saturating_sub(self.voice_priority.len());
        self.voice_priority.reserve(additional);
    }

    pub fn update_source(&mut self, handle: u64, params: SourceParams) -> i32 {
        self.update_source_replacing(handle, params).0
    }

    /// Updates a source and returns any replaced [`SourceParams`] whose heap allocations the
    /// real-time audio thread should retire off-thread instead of dropping inline.
    pub(crate) fn update_source_replacing(
        &mut self,
        handle: u64,
        mut params: SourceParams,
    ) -> (i32, Option<SourceParams>) {
        self.prepare_source(handle);
        let rate = self.config.sample_rate;
        let source = self.sources.entry(handle).or_default();
        if params.has(source_flags::FILTER) || !params.filters.is_empty() {
            source
                .bypass_dry
                .resize(self.config.buffer_size.max(BLOCK as u32) as usize * 2, 0.0);
            source.reserve_buffers(&self.config);
        }
        if params.has(source_flags::KEEP_OUTPUT) && source.output.is_none() {
            source.output = Some(SharedRing::new());
        }
        // A refused chain leaves the previous, valid one (and its state) in place; the rest of
        // the packet still applies.
        if let Some(error) = params.filters_rejected.take() {
            tracing::error!("AudioSource {handle}: filter components rejected: {error}");
            params.filters = source.params.filters.clone();
        } else if params.filters != source.params.filters {
            if let Err(error) =
                FilterChain::validate(&params.filters, rate, self.config.buffer_size)
            {
                tracing::error!("AudioSource {handle}: filter components rejected: {error:#}");
                params.filters = source.params.filters.clone();
            } else if let Err(error) = source.chain.apply(
                &params.filters,
                rate,
                self.config.buffer_size,
                params.has(source_flags::EFFECT_TRANSITIONS),
            ) {
                tracing::error!("AudioSource {handle}: filter components dropped: {error:#}");
                params.filters = Vec::new();
            } else {
                // The extra channel pairs take the same components, each keeping its state;
                // a pair that cannot rebuilds every pair from the front chain.
                let failed = source.lanes.iter_mut().any(|lane| {
                    lane.apply(
                        &params.filters,
                        rate,
                        self.config.buffer_size,
                        params.has(source_flags::EFFECT_TRANSITIONS),
                    )
                    .is_err()
                });
                if failed {
                    source.lanes.clear();
                }
            }
        }
        if let Err(error) = sync_lanes(
            &mut source.lanes,
            &source.chain,
            self.config.extra_pairs(),
            &self.config,
        ) {
            tracing::error!("AudioSource {handle}: surround components dropped: {error:#}");
            source.lanes.clear();
        }
        configure_chains(
            &mut source.chain,
            &mut source.lanes,
            &self.config,
            params.has(source_flags::SURROUND_EFFECTS),
        );
        let previous_params = std::mem::replace(&mut source.params, params);
        let retired_params = (!previous_params.filters.is_empty()
            || !previous_params.rolloff_curve.is_empty()
            || !previous_params.spatial_blend_curve.is_empty()
            || !previous_params.spread_curve.is_empty()
            || previous_params.filters_rejected.is_some())
        .then_some(previous_params);
        source.cached_spatial_epoch = 0;
        if source.params.has(source_flags::SPATIALIZE) {
            source.attach_spatializer(self.plugins.active_spatializer(), &self.config);
            say_generator_spatializer(source);
        } else {
            source.spatializer_dsp = None;
            source.spatializer_failed = None;
            if !source.params.has(source_flags::FILTER) && source.ambisonic_dsp.is_none() {
                source.filtered.clear();
                source.filtered_offset = 0;
            }
        }
        if self.zone.is_some() {
            say_plugin_zone_send(source);
        }
        let has_active_ambi = self.plugins.active_ambisonic().is_some();
        let mode = InputMode::of(
            &source.params,
            self.output_rules.multichannel_voices,
            self.config.speaker_mode,
        );
        let rejects = |clip: Option<&Clip>| {
            if has_active_ambi && clip.is_some_and(|c| c.ambisonic) {
                false
            } else {
                mode.rejects(clip)
            }
        };
        let mut rejected = std::mem::take(&mut source.input_rejected);
        if !self.defer_stream_completion_callbacks {
            self.completed_stream_tokens.clear();
        }
        {
            let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
            if source
                .main
                .as_ref()
                .is_some_and(|voice| rejects(store.clips.get(&voice.clip)))
            {
                if let Some(main) = source.main.take()
                    && main.stream_token != 0
                {
                    self.tracked_stream_tokens = self.tracked_stream_tokens.saturating_sub(1);
                    self.completed_stream_tokens
                        .push((handle, main.stream_token));
                }
                source.pending_position = 0.0;
                source.saved_seek_position = 0.0;
                if let Some(cm) = source.completed_main.take()
                    && !cm.stream_released
                    && cm.stream_token != 0
                {
                    self.tracked_stream_tokens = self.tracked_stream_tokens.saturating_sub(1);
                }
                rejected = true;
            }
            source.one_shots.retain(|voice| {
                let keep = !rejects(store.clips.get(&voice.clip));
                if !keep {
                    rejected = true;
                    if voice.stream_token != 0 {
                        self.tracked_stream_tokens = self.tracked_stream_tokens.saturating_sub(1);
                        self.completed_stream_tokens
                            .push((handle, voice.stream_token));
                    }
                }
                keep
            });
        }
        if !self.defer_stream_completion_callbacks
            && let Some(cb) = self.callback
        {
            for &(src, token) in &self.completed_stream_tokens {
                invoke_callback(
                    cb,
                    callback::STREAM_VOICE_COMPLETED,
                    src,
                    std::ptr::null_mut(),
                    0,
                    0,
                    token as i64,
                );
            }
        }
        (if rejected { INPUT_UNSUPPORTED } else { 0 }, retired_params)
    }

    /// The listener's components from the frame packet: an unchanged list keeps the chain and
    /// its state; a refused one (reported once) runs none.
    pub fn update_listener_filters(
        &mut self,
        filters: anyhow::Result<Vec<AudioFilterDescriptor>>,
        transitions: bool,
        surround: bool,
    ) {
        let _ = self.update_listener_filters_replacing(
            filters.map_err(|e| format!("{e:#}")),
            transitions,
            surround,
        );
    }

    /// Like [`Self::update_listener_filters`], returning any unused or displaced heap buffer so
    /// the real-time audio thread can retire it off-thread.
    pub(crate) fn update_listener_filters_replacing(
        &mut self,
        filters: Result<Vec<AudioFilterDescriptor>, String>,
        transitions: bool,
        surround: bool,
    ) -> Option<Result<Vec<AudioFilterDescriptor>, String>> {
        let filters = match filters {
            Ok(filters) => filters,
            Err(error) => {
                if !self.listener_rejected {
                    tracing::error!("AudioListener filter components rejected: {error}");
                }
                self.listener_rejected = true;
                self.listener_filters.clear();
                self.listener_chain = FilterChain::default();
                self.listener_lanes.clear();
                return Some(Err(error));
            }
        };
        self.listener_rejected = false;
        if filters == self.listener_filters {
            return (filters.capacity() > 0).then_some(Ok(filters));
        }
        let rate = self.config.sample_rate;
        if let Err(error) =
            FilterChain::validate(&filters, rate, self.config.buffer_size).and_then(|()| {
                self.listener_chain
                    .apply(&filters, rate, self.config.buffer_size, transitions)
            })
        {
            tracing::error!("AudioListener filter components dropped: {error:#}");
            self.listener_chain = FilterChain::default();
        }
        let failed = self.listener_lanes.iter_mut().any(|lane| {
            lane.apply(&filters, rate, self.config.buffer_size, transitions)
                .is_err()
        });
        if failed {
            self.listener_lanes.clear();
        }
        if sync_lanes(
            &mut self.listener_lanes,
            &self.listener_chain,
            self.config.extra_pairs(),
            &self.config,
        )
        .is_err()
        {
            self.listener_lanes.clear();
        }
        configure_chains(
            &mut self.listener_chain,
            &mut self.listener_lanes,
            &self.config,
            surround,
        );
        let displaced = std::mem::replace(&mut self.listener_filters, filters);
        for filter in &mut self.listener_filters {
            filter.stage &= !filter_stage::HISTORY_COMMANDS;
        }
        (displaced.capacity() > 0).then_some(Ok(displaced))
    }

    /// The reverb zones from the frame packet: none (kind 0) removes the zone reverb; the same
    /// `id` keeps its histories and retunes it when its parameters changed.
    pub fn update_zone(&mut self, d: &AudioFilterDescriptor, measured_startup: bool) {
        if d.kind != filter_kind::REVERB {
            self.zone = None;
            return;
        }
        for source in self.sources.values() {
            say_plugin_zone_send(source);
        }
        if !d.reverb.iter().all(|v| v.is_finite()) {
            if self.zone_rejected != Some(d.id) {
                tracing::error!(
                    "AudioReverbZone parameters must be finite; the reverb zones are silent"
                );
            }
            self.zone_rejected = Some(d.id);
            self.zone = None;
            return;
        }
        self.zone_rejected = None;
        let spec = sfx_spec(&d.reverb);
        let rate = self.config.sample_rate;
        if let Some(zone) = &mut self.zone
            && zone.id == d.id
            && zone.measured_startup == measured_startup
            && zone.reverb.configuration() == (rate, self.config.buffer_size.max(1))
        {
            if zone.spec != spec {
                if measured_startup {
                    zone.reverb.tune(&spec);
                } else {
                    zone.reverb.tune_immediate(&spec);
                }
                zone.spec = spec;
            }
            return;
        }
        self.zone = match SfxReverb::with_measured_response(
            rate,
            self.config.buffer_size,
            measured_startup,
        ) {
            Ok(mut reverb) => {
                if measured_startup {
                    reverb.initialize_zone_return();
                }
                reverb.tune(&spec);
                Some(ZoneReverb {
                    id: d.id,
                    measured_startup,
                    spec,
                    reverb,
                })
            }
            Err(error) => {
                tracing::error!("AudioReverbZone reverb unavailable: {error:#}");
                None
            }
        };
    }

    pub fn release_source(&mut self, handle: u64) {
        let _ = self.release_source_returning(handle);
    }

    pub(crate) fn release_source_returning(&mut self, handle: u64) -> Option<Source> {
        let source = self.sources.remove(&handle)?;
        self.tracked_stream_tokens = self
            .tracked_stream_tokens
            .saturating_sub(source.tracked_stream_tokens());
        Some(source)
    }

    pub fn source(&self, handle: u64) -> Option<&Source> {
        self.sources.get(&handle)
    }

    pub fn update_group(&mut self, handle: u64, gain: f32, pitch: f32) {
        self.groups.insert(handle, Group { gain, pitch });
    }

    /// Updates routing and parameters without discarding the filters' delay lines.
    pub fn configure_group(&mut self, spec: GroupSpec) -> anyhow::Result<()> {
        if let Some(node) = self
            .group_nodes
            .get(&spec.handle)
            .filter(|n| n.rendered > 0)
        {
            fn static_wet_effects(group: &GroupSpec) -> impl Iterator<Item = (usize, &EffectSpec)> {
                group.effects.iter().enumerate().filter(|(_, effect)| {
                    effect.mix_level.is_some()
                        && EffectKind::parse(&effect.kind).is_some_and(EffectKind::static_wet)
                })
            }
            let previous_wet_count = static_wet_effects(&node.spec).count();
            let next_wet_count = static_wet_effects(&spec).count();
            anyhow::ensure!(
                (previous_wet_count == 0 && next_wet_count == 0)
                    || (previous_wet_count == next_wet_count
                        && static_wet_effects(&node.spec)
                            .zip(static_wet_effects(&spec))
                            .all(|((i, previous), (j, next))| i == j
                                && previous.static_wet_settings_match(next))
                        && node.spec.bypass == spec.bypass),
                "AudioMixer wet mixing live parameter, placement and bypass changes are unmeasured"
            );
            for kind in EffectKind::TRANSITION_LIMITED {
                fn units(
                    group: &GroupSpec,
                    kind: EffectKind,
                ) -> impl Iterator<Item = (usize, &EffectSpec)> {
                    group.effects.iter().enumerate().filter(move |(_, e)| {
                        e.kind == kind.name()
                            && (kind.layout_limited() || e.effect_transitions_measured)
                    })
                }
                let mut previous = units(&node.spec, kind);
                let mut next = units(&spec, kind);
                let counts_match = units(&node.spec, kind).count() == units(&spec, kind).count();
                let same = previous
                    .by_ref()
                    .zip(next.by_ref())
                    .all(|((i, a), (j, b))| {
                        i == j && a.live_identity_matches(b) && a.kernel_settings_match(b)
                    });
                anyhow::ensure!(
                    counts_match
                        && same
                        && (units(&node.spec, kind).next().is_none()
                            || node.spec.bypass == spec.bypass),
                    "AudioMixer {} live parameter, placement and bypass changes are unmeasured",
                    kind.name()
                );
            }
        }
        anyhow::ensure!(
            spec.suspend_threshold.is_finite() && spec.suspend_threshold >= 0.0,
            "invalid AudioMixer suspension threshold"
        );
        for effect in &spec.effects {
            effect.validate_in_group_with_plugins(
                &self.config,
                spec.bypass,
                Some(&self.plugins),
            )?;
        }
        let mut parent = spec.parent;
        for _ in 0..=self.group_nodes.len() {
            anyhow::ensure!(parent != spec.handle, "cyclic AudioMixer group routing");
            parent = self.group_nodes.get(&parent).map_or(0, |n| n.spec.parent);
            if parent == 0 {
                break;
            }
        }
        let handle = spec.handle;
        if self
            .group_nodes
            .get(&handle)
            .is_some_and(|node| node.spec == spec)
        {
            return Ok(());
        }
        let mut specs: HashMap<u64, &GroupSpec> = self
            .group_nodes
            .iter()
            .map(|(h, n)| (*h, &n.spec))
            .collect();
        specs.insert(handle, &spec);
        let order = processing_order(&specs)?;
        let targets: Vec<String> = spec
            .effects
            .iter()
            .filter_map(|e| e.send_target.clone())
            .collect();
        let group_buf_len = self.group_buffer_frames() * 2;
        let node = self.group_nodes.entry(handle).or_insert_with(|| GroupNode {
            spec: spec.clone(),
            rendered: 0,
            input_fade: false,
            effects: Vec::new(),
            buffer: vec![0.0; group_buf_len],
            lanes: Vec::new(),
            suspended: false,
            last_active: self.frames,
            energy: 0.0,
        });
        node.update(spec, &self.config, Some(&self.plugins))?;
        self.warn_surround_reverb();
        for target in targets {
            for lane in &mut self.sidechain_lanes {
                lane.entry(target.clone())
                    .or_insert_with(|| vec![0.0; group_buf_len]);
            }
            self.sidechains
                .entry(target)
                .or_insert_with(|| vec![0.0; group_buf_len]);
        }
        self.group_order = order;
        self.root_mixers.clear();
        for (&root_handle, node) in &self.group_nodes {
            if node.spec.mixer == root_handle {
                self.root_mixers.push(root_handle);
            }
        }
        self.ensure_dsp_buffers();
        self.active_roots.reserve(
            self.group_nodes
                .len()
                .saturating_sub(self.active_roots.len()),
        );
        self.activated_mixers.reserve(
            self.group_nodes
                .len()
                .saturating_sub(self.activated_mixers.len()),
        );
        Ok(())
    }

    /// Unity 6000.0.71f1 observes suspension on audio updates, using the rendered DSP clock.
    /// Burst renders and no-render updates in tests/projects/mixersuspend constrain both clocks.
    pub fn update_suspension(&mut self) {
        // Public Play can wake a mixer immediately, but its routed voice is submitted by
        // the audio update. Burst renders without updates do not submit a new voice.
        if !self.defer_stream_completion_callbacks {
            self.completed_stream_tokens.clear();
        }
        for (&handle, source) in &mut self.sources {
            // Component completion is published on the audio update. A decoded
            // main keeps its final position until that update, while retirement
            // of the real voice and completed one-shots follows the DSP frontier.
            for shot in &mut source.completed_shots {
                if !shot.stream_released && (shot.rejected || self.frames >= shot.end) {
                    shot.stream_released = true;
                    if shot.stream_token != 0 {
                        self.tracked_stream_tokens = self.tracked_stream_tokens.saturating_sub(1);
                        self.completed_stream_tokens
                            .push((handle, shot.stream_token));
                    }
                }
            }
            source
                .completed_shots
                .retain(|shot| !shot.rejected && self.frames <= shot.end);
            if let Some(main) = &mut source.completed_main {
                if main.rejected {
                    if !main.stream_released && main.stream_token != 0 {
                        self.tracked_stream_tokens = self.tracked_stream_tokens.saturating_sub(1);
                        self.completed_stream_tokens
                            .push((handle, main.stream_token));
                    }
                    source.completed_main = None;
                } else {
                    if self.frames >= main.end {
                        if !main.stream_released {
                            main.stream_released = true;
                            source.pending_position = if self.output_rules.stream_completion {
                                source.saved_seek_position
                            } else {
                                0.0
                            };
                            if main.stream_token != 0 {
                                self.tracked_stream_tokens =
                                    self.tracked_stream_tokens.saturating_sub(1);
                                self.completed_stream_tokens
                                    .push((handle, main.stream_token));
                            }
                        } else if !self.output_rules.stream_completion {
                            source.pending_position = 0.0;
                        }
                    }
                    if self.frames > main.end {
                        source.completed_main = None;
                    }
                }
            }
            if let Some(voice) = &mut source.main {
                voice.submitted = true;
                voice.start_pending = false;
            }
            for voice in &mut source.one_shots {
                voice.submitted = true;
            }
        }
        if !self.defer_stream_completion_callbacks
            && let Some(cb) = self.callback
        {
            for &(handle, token) in &self.completed_stream_tokens {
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
        if !self.root_mixers.is_empty() {
            self.refresh_active_mixer_roots();
            for &root_handle in &self.root_mixers {
                let Some(node) = self.group_nodes.get_mut(&root_handle) else {
                    continue;
                };
                if self.active_roots.contains(&root_handle) || !node.spec.enable_suspend {
                    node.suspended = false;
                    node.last_active = self.frames;
                } else if self.frames.saturating_sub(node.last_active)
                    > self.config.sample_rate as u64
                {
                    node.suspended = true;
                }
            }
        }
    }

    fn refresh_active_mixer_roots(&mut self) {
        self.active_roots.clear();
        if self.root_mixers.is_empty() {
            return;
        }
        // A playing clipless callback is activity even when it generates silence.
        for source in self.sources.values().filter(|s| s.active()) {
            let mut handle = source.params.group;
            for _ in 0..self.group_nodes.len() {
                let Some(group) = self.group_nodes.get(&handle) else {
                    break;
                };
                // A muted route contributes no activity to its mixer, even while its source
                // remains playing and real. A silent clip on an unmuted route does. The
                // independent lifecycle probe makes this distinction audible with a sibling Echo.
                if group.spec.muted {
                    break;
                }
                if handle == group.spec.mixer && !self.active_roots.insert(handle) {
                    break;
                }
                handle = group.spec.parent;
            }
        }
    }

    /// SFX Reverb in a layout wider than stereo runs one instance per channel pair
    /// (unmeasured). Says so once.
    fn warn_surround_reverb(&mut self) {
        if self.config.extra_pairs() > 0
            && !self.warned_surround_reverb
            && self.group_nodes.values().any(|node| {
                node.effects.iter().any(|e| {
                    e.kind() == Some(EffectKind::SfxReverb) && !e.spec.surround_effects_measured
                })
            })
        {
            self.warned_surround_reverb = true;
            tracing::warn!(
                "audio: SFX Reverb in surround output reverberates each channel pair on its own \
                 (unmeasured)"
            );
        }
    }

    /// Numeric admission failure for the managed control path; no audio-thread diagnostics.
    pub fn command_error(&self, handle: u64, command: &AudioSourceCommand) -> i32 {
        let source = self.sources.get(&handle);
        let default = SourceParams::default();
        let params = source.map_or(&default, |source| &source.params);
        let mode = InputMode::of(
            params,
            self.output_rules.multichannel_voices,
            self.config.speaker_mode,
        );
        let has_active_ambi = self.plugins.active_ambisonic().is_some();
        let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
        let rejects = |handle| {
            let clip = store.clips.get(&handle);
            if has_active_ambi && clip.is_some_and(|c| c.ambisonic) {
                false
            } else {
                mode.rejects(clip)
            }
        };
        let rejected = match command.kind {
            command::PLAY => rejects(params.clip),
            command::PLAY_ONE_SHOT => rejects(command.clip),
            command::UNPAUSE => source.is_some_and(|source| {
                source
                    .main
                    .iter()
                    .chain(&source.one_shots)
                    .any(|voice| rejects(voice.clip))
            }),
            _ => false,
        };
        if rejected { INPUT_UNSUPPORTED } else { 0 }
    }

    /// Reports admission before a later render can change the source's voice counts.
    pub fn command(&mut self, handle: u64, cmd: &AudioSourceCommand) -> bool {
        if self.command_error(handle, cmd) != 0 {
            return false;
        }
        self.prepare_source(handle);
        let now = self.frames;
        let rate = self.config.sample_rate;
        let output_rules = self.output_rules;
        let callback = self.callback;
        let active_ambi_def = self.plugins.active_ambisonic();
        let active_spat_def = self.plugins.active_spatializer();
        let config = self.config;
        let zone_exists = self.zone.is_some();
        let Self {
            sources,
            clip_store,
            group_nodes,
            defer_voice_submission,
            completed_stream_tokens,
            tracked_stream_tokens,
            ..
        } = self;
        let source = sources.entry(handle).or_default();
        let deferred = *defer_voice_submission
            || group_nodes
                .get(&source.params.group)
                .is_some_and(|n| n.spec.mixer != 0);
        source.component_playback = deferred;
        let start_frame = |time: f64| -> u64 {
            if time < 0.0 {
                now + output_rules.scheduled_frame(-time, rate)
            } else {
                output_rules.scheduled_frame(time, rate).max(now)
            }
        };
        match cmd.kind {
            command::PLAY => {
                // Play on a paused source resumes it (as UnPause does).
                if let Some(main) = &mut source.main
                    && main.paused
                {
                    main.paused = false;
                    if cmd.stream_token != 0 {
                        if main.stream_token == 0 {
                            *tracked_stream_tokens += 1;
                            if completed_stream_tokens.capacity() < *tracked_stream_tokens {
                                completed_stream_tokens.reserve(
                                    *tracked_stream_tokens - completed_stream_tokens.len(),
                                );
                            }
                        }
                        main.stream_token = cmd.stream_token;
                    }
                    source.filter_paused = false;
                    source.one_shots.iter_mut().for_each(|v| v.paused = false);
                    return true;
                }
                source.played = true;
                source.components_stopped = false;
                source.filter_paused = false;
                if let Some(cm) = source.completed_main.take()
                    && !cm.stream_released
                    && cm.stream_token != 0
                {
                    *tracked_stream_tokens = tracked_stream_tokens.saturating_sub(1);
                }
                if source.one_shots.is_empty() && !source.params.has(source_flags::FILTER) {
                    source.filtered.clear();
                    source.filtered_offset = 0;
                }
                let clip_handle = source.params.clip;
                if clip_handle == 0 && source.params.has(source_flags::FILTER) {
                    if let Some(old) = source.main.take()
                        && old.stream_token != 0
                    {
                        *tracked_stream_tokens = tracked_stream_tokens.saturating_sub(1);
                    }
                    source.generator =
                        GeneratorState::restarted(std::mem::take(&mut source.generator));
                    // Native clipless generators ignore both scheduled boundaries.
                    let mut voice = Voice::new(0, 0.0, now, 1.0);
                    voice.submitted = !deferred;
                    source.main = Some(voice);
                    say_generator_spatializer(source);
                    return true;
                }
                let clip_meta = {
                    let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
                    store
                        .clips
                        .get(&clip_handle)
                        .map(|c| (c.frames, c.stream, c.ambisonic, c.disallows_negative_pitch))
                };
                let Some((clip_frames, clip_stream, clip_ambisonic, clip_disallows_negative_pitch)) =
                    clip_meta
                else {
                    if let Some(old) = source.main.take()
                        && old.stream_token != 0
                    {
                        *tracked_stream_tokens = tracked_stream_tokens.saturating_sub(1);
                    }
                    return false;
                };
                if source.params.has(source_flags::SPATIALIZE) {
                    source.attach_spatializer(active_spat_def.clone(), &config);
                }
                if clip_ambisonic {
                    if source.ambisonic_dsp.is_none()
                        && let Some(def) = active_ambi_def.clone()
                    {
                        let id = std::sync::Arc::as_ptr(&def) as usize;
                        if source.ambisonic_failed != Some(id) {
                            source.ambisonic_dsp =
                                PluginInstance::new(def, InstanceKind::Ambisonic, &config);
                            source.ambisonic_failed = source.ambisonic_dsp.is_none().then_some(id);
                        }
                    }
                    if zone_exists {
                        say_plugin_zone_send(source);
                    }
                    if let Some(dsp) = source.ambisonic_dsp.as_mut() {
                        for (idx, &val) in source.ambisonic_params.iter().enumerate() {
                            if val < f32::INFINITY {
                                let _ = dsp.set_float(idx as i32, val);
                            }
                        }
                        source.reserve_buffers(&config);
                    }
                } else {
                    source.ambisonic_dsp = None;
                }
                let mut position = if output_rules.stream_completion {
                    source.pending_position.clamp(0.0, clip_frames as f64)
                } else {
                    source.pending_position
                };
                source.pending_position = 0.0;
                let effective_pitch = if output_rules.stream_completion
                    && clip_disallows_negative_pitch
                    && source.params.pitch < 0.0
                {
                    0.0
                } else {
                    source.params.pitch
                };
                if position == 0.0 && effective_pitch < 0.0 && !clip_stream {
                    position = clip_frames as f64;
                }
                // A second Play before submission restarts the pending voice immediately.
                // Unlike replay of an already submitted voice, this includes the explicit
                // Play following playOnAwake on enable. The independent submission probe
                // distinguishes replay, Stop/Play, two Play calls and disable/enable.
                let restart_pending = source.main.as_ref().is_some_and(|v| !v.submitted);
                if let Some(old) = source.main.take()
                    && old.stream_token != 0
                {
                    *tracked_stream_tokens = tracked_stream_tokens.saturating_sub(1);
                }
                let mut voice = Voice::new(clip_handle, position, start_frame(cmd.time), 1.0);
                voice.submitted = !deferred || restart_pending;
                voice.start_pending = deferred;
                voice.stream_token = cmd.stream_token;
                if cmd.stream_token != 0 {
                    *tracked_stream_tokens += 1;
                }
                if clip_stream {
                    voice.position = 0.0;
                    voice.stream = Some(StreamState::at((position as usize).min(clip_frames)));
                    if let Some(cb) = callback {
                        invoke_callback(
                            cb,
                            callback::PCM_SET_POSITION,
                            clip_handle,
                            std::ptr::null_mut(),
                            0,
                            0,
                            position as i64,
                        );
                    }
                }
                source.main = Some(voice);
            }
            command::STOP => {
                *tracked_stream_tokens =
                    tracked_stream_tokens.saturating_sub(source.tracked_stream_tokens());
                source.main = None;
                source.one_shots.clear();
                source.completed_shots.clear();
                source.completed_main = None;
                source.pending_position = 0.0;
                source.saved_seek_position = 0.0;
                source.generator = GeneratorState::restarted(std::mem::take(&mut source.generator));
                source.filtered.clear();
                source.filtered_offset = 0;
                source.filter_started = false;
                source.filter_paused = false;
                source.played = true;
                // A generator played again ramps its source gain up from silence. Unity
                // 6000.0.71f1, tests/projects/audiodistortion script_generator_quiet_restart.
                source.generator_gain = None;
                // Explicit Stop freezes histories even across idle buffers. Natural completion
                // still cuts the tail and clears them. Unity 6000.0.71f1,
                // tests/projects/audiodistortion component_lifecycle controls.
                source.components_stopped = source.params.has(source_flags::COMPONENT_HISTORY);
                source.chain_tail = None;
            }
            command::RESET_COMPONENTS => {
                source.chain.restart();
                source.lanes.iter_mut().for_each(FilterChain::restart);
            }
            command::STOP_MAIN => {
                if let Some(cm) = source.completed_main.take()
                    && !cm.stream_released
                    && cm.stream_token != 0
                {
                    *tracked_stream_tokens = tracked_stream_tokens.saturating_sub(1);
                }
                if let Some(old) = source.main.take()
                    && old.stream_token != 0
                {
                    *tracked_stream_tokens = tracked_stream_tokens.saturating_sub(1);
                }
                source.pending_position = 0.0;
                source.saved_seek_position = 0.0;
            }
            command::PAUSE => {
                source.filter_paused = true;
                if let Some(main) = &mut source.main {
                    main.paused = true;
                }
                source.one_shots.iter_mut().for_each(|v| v.paused = true);
            }
            command::UNPAUSE => {
                source.filter_paused = false;
                if let Some(main) = &mut source.main {
                    main.paused = false;
                }
                source.one_shots.iter_mut().for_each(|v| v.paused = false);
            }
            command::PLAY_ONE_SHOT => {
                source.components_stopped = false;
                let clip_meta = {
                    let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
                    store
                        .clips
                        .get(&cmd.clip)
                        .map(|c| (c.frames, c.stream, c.disallows_negative_pitch))
                };
                let Some((clip_frames, clip_stream, clip_disallows_negative_pitch)) = clip_meta
                else {
                    return false;
                };
                let effective_pitch = if output_rules.stream_completion
                    && clip_disallows_negative_pitch
                    && source.params.pitch < 0.0
                {
                    0.0
                } else {
                    source.params.pitch
                };
                let position = if effective_pitch < 0.0 && !clip_stream {
                    clip_frames as f64
                } else {
                    0.0
                };
                source.played = true;
                source.filter_paused = false;
                let mut voice = Voice::new(cmd.clip, position, now, cmd.volume_scale);
                voice.submitted = !deferred;
                voice.stream_token = cmd.stream_token;
                if cmd.stream_token != 0 {
                    *tracked_stream_tokens += 1;
                }
                if clip_stream {
                    voice.stream = Some(StreamState::default());
                }
                source.one_shots.push(voice);
                source.completed_shots.reserve(source.one_shots.len());
            }
            command::SEEK => {
                let clip_handle = source.main.as_ref().map_or(source.params.clip, |v| v.clip);
                let frames = {
                    let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
                    store.clips.get(&clip_handle).map_or(0, |c| c.frames) as f64
                };
                let position = cmd.time.clamp(0.0, frames);
                if output_rules.stream_completion {
                    source.saved_seek_position = position;
                }
                match &mut source.main {
                    Some(main) => {
                        if let Some(stream) = &mut main.stream {
                            *stream = StreamState::at(position as usize);
                            main.position = 0.0;
                            if let Some(cb) = callback {
                                invoke_callback(
                                    cb,
                                    callback::PCM_SET_POSITION,
                                    clip_handle,
                                    std::ptr::null_mut(),
                                    0,
                                    0,
                                    position as i64,
                                );
                            }
                        } else {
                            main.position = position;
                        }
                    }
                    None => source.pending_position = position,
                }
            }
            command::SET_SCHEDULED_START => {
                if let Some(main) = &mut source.main
                    && now < main.start_at
                    && !(output_rules.scheduled_start_times && main.start_pending)
                {
                    main.start_at = start_frame(cmd.time);
                }
            }
            command::SET_SCHEDULED_END => {
                if let Some(main) = &mut source.main
                    && main.clip != 0
                {
                    main.end_at = (cmd.time.max(0.0) * rate as f64) as u64;
                }
            }
            _ => return false,
        }
        if cmd.stream_token != 0 && completed_stream_tokens.capacity() < *tracked_stream_tokens {
            completed_stream_tokens.reserve(*tracked_stream_tokens - completed_stream_tokens.len());
        }
        true
    }

    pub fn source_state(&self, handle: u64) -> AudioSourceState {
        let Some(source) = self.sources.get(&handle) else {
            return AudioSourceState::default();
        };
        let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
        self.source_state_with_clips(source, &store.clips)
    }

    fn source_state_with_clips(
        &self,
        source: &Source,
        clips: &HashMap<u64, Clip>,
    ) -> AudioSourceState {
        let completed_shots = source
            .completed_shots
            .iter()
            .filter(|s| !s.rejected)
            .count();
        let active_completed_main = source.completed_main.is_some_and(|main| !main.rejected);
        let mut state = AudioSourceState {
            main: voice_state::NONE,
            one_shots: (source.one_shots.len() + completed_shots) as i32,
            is_virtual: (source.is_virtual
                || (source.main.is_none()
                    && source.one_shots.is_empty()
                    && completed_shots == 0
                    && !active_completed_main
                    && (source.params.clip != 0 || source.played))) as i32,
            has_channel: (source.main.is_some()
                || source
                    .completed_main
                    .is_some_and(|main| !main.rejected && !main.stream_released))
                as i32,
            position: source.pending_position,
        };
        if let Some(main) = &source.main {
            state.main = if main.paused {
                voice_state::PAUSED
            } else if self.frames < main.start_at {
                voice_state::SCHEDULED
            } else {
                voice_state::PLAYING
            };
            state.position = match (&main.stream, clips.get(&main.clip)) {
                (Some(stream), Some(clip)) if clip.frames > 0 => {
                    (stream.origin as f64 + main.position) % clip.frames as f64
                }
                _ => main.position,
            };
        }
        state
    }

    /// Sources with a voice that is not paused.
    pub fn playing_sources(&self) -> usize {
        self.sources.values().filter(|s| s.active()).count()
    }

    // ------------------------------------------------------------------ output data

    pub(crate) fn output_data_from_ring(
        ring: &SharedRing,
        channel: usize,
        out: &mut [f32],
        window: i32,
    ) {
        if window < 0 {
            ring.latest(channel, out);
        } else {
            let mut signal = vec![0.0; out.len() * 2];
            ring.latest(channel, &mut signal);
            fft::spectrum(&signal, window, out);
        }
    }

    /// The latest output of a source (0: the listener's mix) for `channel`: samples, or with
    /// `window >= 0` (`FFTWindow`) the spectrum. False when the source is unknown.
    pub fn output_data(
        &mut self,
        handle: u64,
        channel: usize,
        out: &mut [f32],
        window: i32,
    ) -> bool {
        let ring = if handle == 0 {
            self.listener_output_wanted.store(true, Ordering::Release);
            &self.listener_output
        } else {
            let Some(source) = self.sources.get_mut(&handle) else {
                return false;
            };
            source.output.get_or_insert_with(SharedRing::new)
        };
        Self::output_data_from_ring(ring, channel, out, window);
        true
    }

    // ------------------------------------------------------------------ rendering

    pub fn capture(
        &mut self,
        length: usize,
        sinks: Vec<capture::SinkRequest>,
    ) -> anyhow::Result<capture::Output> {
        anyhow::ensure!(
            length <= capture::MAX_SAMPLES,
            "invalid AudioRenderer buffer length"
        );
        for request in &sinks {
            anyhow::ensure!(
                request.length == length,
                "AudioRenderer sink buffer length must match output"
            );
            anyhow::ensure!(
                self.group_nodes.contains_key(&request.handle),
                "unknown AudioRenderer mixer group"
            );
        }
        // Buffers hold the output layout's channels; the graph renders the front pair.
        let channels = self.config.output_channels();
        let buffer = self.config.buffer_size.max(1) as usize;
        let frames = length / (buffer * channels) * buffer;
        for request in sinks {
            self.capture_sinks.insert(
                request.handle,
                capture::Sink {
                    request,
                    samples: Vec::with_capacity(frames * channels),
                },
            );
        }
        let discarded = self.discard_output;
        self.discard_output = false;
        // Native AudioRenderer advances and writes whole DSP buffers; any partial suffix is left
        // untouched in the caller's NativeArray, including buffers shorter than one DSP block.
        let mut samples = vec![0.0; frames * channels];
        // Preserve the internal DSP chunks and their arithmetic. Native capture delivers the
        // listener at the configured DSP-buffer boundary, as the submission profile records.
        // This renders no extra samples and leaves partial caller buffers untouched.
        for block in samples.chunks_mut(buffer * channels) {
            self.render_capture_block(block);
        }
        self.discard_output = discarded;
        for value in &mut samples {
            *value = capture::pcm16(*value);
        }
        let mut sinks: Vec<_> = self
            .capture_sinks
            .drain()
            .map(|(handle, sink)| capture::SinkOutput {
                handle,
                samples: sink.samples,
            })
            .collect();
        sinks.sort_by_key(|s| s.handle);
        Ok(capture::Output {
            ok: true,
            samples,
            sinks,
        })
    }

    /// Prepares callback arrays and source scratch on the control thread before closing output.
    pub fn prepare_capture_block(&mut self, token: u64) -> anyhow::Result<()> {
        let frames = self.config.buffer_size.max(1) as usize;
        let samples = frames * 2;
        let prepare = |count: usize| -> anyhow::Result<()> {
            if count > 0
                && let Some(cb) = self.callback
            {
                let mut ready = 0.0;
                invoke_callback(
                    cb,
                    callback::PREPARE_RENDER_BUFFER,
                    token,
                    &mut ready,
                    count as i32,
                    1,
                    0,
                );
                anyhow::ensure!(
                    ready == 1.0,
                    "managed audio callback buffer preparation failed"
                );
            }
            Ok(())
        };
        prepare(samples)?;
        prepare(frames.min(BLOCK) * 2)?;
        prepare((frames % BLOCK) * 2)?;
        // Scripts receive the output layout's channels (see `call_in_layout`).
        let channels = self.config.output_channels();
        if channels != 2 {
            prepare(frames * channels)?;
            prepare(frames.min(BLOCK) * channels)?;
            prepare((frames % BLOCK) * channels)?;
        }
        for source in self.sources.values_mut() {
            if source.params.has(source_flags::FILTER) {
                source
                    .filtered
                    .try_reserve(samples.saturating_sub(source.filtered.len()))?;
                let layout = frames * channels;
                source
                    .layout_scratch
                    .try_reserve(layout.saturating_sub(source.layout_scratch.len()))?;
                if source.filter_only() {
                    source
                        .generator
                        .current
                        .try_reserve(layout.saturating_sub(source.generator.current.len()))?;
                    source
                        .generator
                        .next
                        .try_reserve(layout.saturating_sub(source.generator.next.len()))?;
                }
            }
            source.completed_shots.try_reserve(source.one_shots.len())?;
            let pitch = PlaybackPitch {
                source: source.params.pitch,
                group: self
                    .groups
                    .get(&source.params.group)
                    .map_or(1.0, |group| group.pitch),
                doppler: source_spatial(&source.params, &self.listener, self.config, None).pitch,
            };
            for voice in source.main.iter_mut().chain(&mut source.one_shots) {
                if let Some(stream) = &mut voice.stream {
                    let clip_info = {
                        let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
                        store
                            .clips
                            .get(&voice.clip)
                            .map(|c| (c.channels, c.frames, c.rate, c.disallows_negative_pitch))
                    };
                    if let Some((clip_channels, clip_frames, clip_rate, disallows_negative_pitch)) =
                        clip_info
                    {
                        let channels = clip_channels.max(1);
                        let voice_pitch = PlaybackPitch {
                            source: if self.output_rules.stream_completion
                                && disallows_negative_pitch
                                && pitch.source < 0.0
                            {
                                0.0
                            } else {
                                pitch.source
                            },
                            ..pitch
                        };
                        let step = voice_pitch.step(
                            clip_rate,
                            self.config.sample_rate.max(1),
                            false,
                            false,
                        );
                        // Reserve the furthest read plus one complete read-ahead chunk. Trimming
                        // can only reduce this bound; preparation performs no PCM reads.
                        let retained = (voice.position - stream.base as f64).max(0.0);
                        let needed = ((retained + frames as f64 * step.abs()).ceil()
                            + STREAM_CHUNK as f64
                            + 2.0)
                            * channels as f64;
                        anyhow::ensure!(
                            needed.is_finite() && needed <= capture::MAX_SAMPLES as f64,
                            "closing streamed output exceeds the supported allocation limit"
                        );
                        stream
                            .buffer
                            .try_reserve((needed as usize).saturating_sub(stream.buffer.len()))?;
                        prepare(STREAM_CHUNK.min(clip_frames).max(1) * channels)?;
                        prepare((clip_frames % STREAM_CHUNK) * channels)?;
                        prepare(
                            (clip_frames.saturating_sub(stream.cursor) % STREAM_CHUNK) * channels,
                        )?;
                    }
                }
            }
        }
        Ok(())
    }

    pub fn capture_buffer_scope(&self, token: u64, enter: bool) {
        if let Some(cb) = self.callback {
            invoke_callback(
                cb,
                callback::RENDER_BUFFER_SCOPE,
                token,
                std::ptr::null_mut(),
                0,
                0,
                i64::from(enter),
            );
        }
    }

    pub fn release_capture_buffers(&self, token: u64) {
        if let Some(cb) = self.callback {
            invoke_callback(
                cb,
                callback::RELEASE_RENDER_BUFFERS,
                token,
                std::ptr::null_mut(),
                0,
                0,
                0,
            );
        }
    }

    // Walk each component and script once, preserving Inspector order across DSP boundaries.
    fn listener_pipeline(&mut self, mut apply: impl FnMut(&mut Self, ListenerStep)) {
        let mut first = 0;
        let mut script = 0;
        while first < self.listener_chain.filters.len() {
            let stage = self.listener_chain.filters[first].stage;
            let before = filter_stage::preceding_scripts(stage);
            if before > script {
                apply(self, ListenerStep::Scripts(script..before));
            }
            let mut end = first + 1;
            while end < self.listener_chain.filters.len()
                && self.listener_chain.filters[end].stage == stage
            {
                end += 1;
            }
            apply(self, ListenerStep::Components(first..end));
            first = end;
            script = before;
        }
        apply(self, ListenerStep::Scripts(script..i32::MAX as usize));
    }

    fn capture_listener_pipeline(&mut self, block: &mut [f32]) {
        let channels = self.config.output_channels();
        self.listener_pipeline(|mixer, step| match step {
            ListenerStep::Scripts(range) => {
                if let Some(callback) = mixer.callback {
                    invoke_callback(
                        callback,
                        callback::LISTENER_FILTER,
                        mixer.listener_plan,
                        block.as_mut_ptr(),
                        (block.len() / channels) as i32,
                        channels as i32,
                        listener_script_range(range.start, range.end),
                    );
                }
            }
            ListenerStep::Components(range) => {
                for chunk in block.chunks_mut(BLOCK * channels) {
                    let frames = chunk.len() / channels;
                    let mut lanes = Lanes {
                        samples: &mut mixer.mix_extra,
                        stride: BLOCK * 2,
                        offset: 0,
                        channels: channels.saturating_sub(2),
                    };
                    fold(
                        chunk,
                        &mut mixer.mix[..frames * 2],
                        (channels > 2).then_some(&mut lanes),
                    );
                    mixer.listener_chain.process_range_layout(
                        &mut mixer.listener_lanes,
                        &mut mixer.mix[..frames * 2],
                        (channels > 2).then_some(&mut lanes),
                        range.clone(),
                        None,
                        false,
                    );
                    spread(
                        &mixer.mix[..frames * 2],
                        (channels > 2).then(|| lanes.view()),
                        chunk,
                        channels == 1,
                    );
                }
            }
        });
    }

    fn live_listener_pipeline(&mut self, frames: usize) {
        let channels = self.config.output_channels();
        self.listener_pipeline(|mixer, step| {
            let mut lanes = Lanes {
                samples: &mut mixer.mix_extra,
                stride: BLOCK * 2,
                offset: 0,
                channels: channels.saturating_sub(2),
            };
            match step {
                ListenerStep::Scripts(range) => {
                    if let Some(callback) = mixer.callback {
                        call_in_layout_arg(
                            callback,
                            callback::LISTENER_FILTER,
                            mixer.listener_plan,
                            &mut mixer.mix[..frames * 2],
                            (channels > 2).then_some(&mut lanes),
                            channels,
                            &mut mixer.listener_layout,
                            listener_script_range(range.start, range.end),
                        );
                    }
                }
                ListenerStep::Components(range) => mixer.listener_chain.process_range_layout(
                    &mut mixer.listener_lanes,
                    &mut mixer.mix[..frames * 2],
                    (channels > 2).then_some(&mut lanes),
                    range,
                    None,
                    false,
                ),
            }
        });
    }

    /// Processes one complete offline output block in the output layout's channels, including
    /// the listener's borrowed buffer: its scripts see, and may write, every channel.
    pub fn render_capture_block(&mut self, block: &mut [f32]) {
        let channels = self.config.output_channels();
        assert!(
            block.len() <= self.capture_listener_return.len(),
            "offline block exceeds its prepared DSP period"
        );
        self.capture_listener_return[..block.len()].fill(0.0);
        self.capture_listener_return_used = false;
        self.capture_listener_batch = true;
        self.render(block, channels);
        if self.listener_chain_measured
            && self.listener_filter
            && self.has_listener
            && !self.listener_chain.filters.is_empty()
        {
            self.capture_listener_pipeline(block);
        } else {
            if self.listener_filter
                && self.has_listener
                && let Some(cb) = self.callback
            {
                invoke_callback(
                    cb,
                    callback::LISTENER_FILTER,
                    self.listener_plan,
                    block.as_mut_ptr(),
                    (block.len() / channels) as i32,
                    channels as i32,
                    0,
                );
            }
        }
        if self.capture_listener_return_used {
            for (sample, value) in block.iter_mut().zip(&self.capture_listener_return) {
                *sample += *value;
            }
        }
        // The output ring keeps the stereo lanes; the mixing buffer is free between blocks.
        for chunk in block.chunks(BLOCK * channels) {
            let frames = chunk.len() / channels;
            fold(chunk, &mut self.mix[..frames * 2], None);
            self.listener_output.push(&self.mix[..frames * 2]);
        }
        self.capture_listener_batch = false;
    }

    /// Renders `out.len() / channels` frames of interleaved output.
    pub fn render(&mut self, out: &mut [f32], channels: usize) {
        let channels = channels.max(1);
        let frames = out.len() / channels;
        let mono = self.config.speaker_mode == speaker_mode::MONO;
        if self.has_native_mixer_plugin {
            let mut done = 0;
            while done < frames {
                if self.dsp_queue_pos >= self.dsp_queue_len {
                    self.render_whole_dsp_block();
                }
                let take = (frames - done).min(self.dsp_queue_len - self.dsp_queue_pos);
                let pos = self.dsp_queue_pos;
                let stride = self.dsp_queue_len * 2;
                let extra = (self.config.extra_pairs() > 0).then(|| Extra {
                    samples: &self.dsp_mix_extra[pos * 2..],
                    stride,
                    channels: self.config.output_channels() - 2,
                });
                spread(
                    &self.dsp_mix[pos * 2..(pos + take) * 2],
                    extra,
                    &mut out[done * channels..(done + take) * channels],
                    mono,
                );
                if self.dsp_deferred.bypass || self.dsp_deferred.zone {
                    let mut sub_done = 0;
                    while sub_done < take {
                        let sub = (take - sub_done).min(BLOCK);
                        let p = pos + sub_done;
                        self.mix[..sub * 2].fill(0.0);
                        self.mix_extra.fill(0.0);
                        let pairs = self.config.extra_pairs();
                        if self.dsp_deferred.bypass {
                            for (m, b) in self.mix[..sub * 2]
                                .iter_mut()
                                .zip(&self.dsp_listener_bypass[p * 2..(p + sub) * 2])
                            {
                                *m += *b;
                            }
                            for pair in 0..pairs {
                                let dst = &mut self.mix_extra
                                    [pair * BLOCK * 2..pair * BLOCK * 2 + sub * 2];
                                let src = &self.dsp_listener_bypass_extra
                                    [pair * stride + p * 2..pair * stride + (p + sub) * 2];
                                for (m, b) in dst.iter_mut().zip(src) {
                                    *m += *b;
                                }
                            }
                        }
                        if self.dsp_deferred.zone {
                            for (m, b) in self.mix[..sub * 2]
                                .iter_mut()
                                .zip(&self.dsp_zone_input[p * 2..(p + sub) * 2])
                            {
                                *m += *b;
                            }
                            for pair in 0..pairs {
                                let dst = &mut self.mix_extra
                                    [pair * BLOCK * 2..pair * BLOCK * 2 + sub * 2];
                                let src = &self.dsp_zone_extra
                                    [pair * stride + p * 2..pair * stride + (p + sub) * 2];
                                for (m, b) in dst.iter_mut().zip(src) {
                                    *m += *b;
                                }
                            }
                        }
                        let extra = (pairs > 0).then(|| Extra {
                            samples: &self.mix_extra,
                            stride: BLOCK * 2,
                            channels: self.config.output_channels() - 2,
                        });
                        spread(
                            &self.mix[..sub * 2],
                            extra,
                            &mut self.capture_listener_return
                                [(done + sub_done) * channels..(done + sub_done + sub) * channels],
                            mono,
                        );
                        self.capture_listener_return_used = true;
                        sub_done += sub;
                    }
                }
                self.dsp_queue_pos += take;
                self.frames += take as u64;
                done += take;
            }
            return;
        }
        self.bump_spatial_epoch();
        let mut done = 0;
        while done < frames {
            let n = (frames - done).min(BLOCK);
            let deferred = self.render_block(n);
            let extra = (self.config.extra_pairs() > 0).then(|| Extra {
                samples: &self.mix_extra,
                stride: BLOCK * 2,
                channels: self.config.output_channels() - 2,
            });
            spread(
                &self.mix[..n * 2],
                extra,
                &mut out[done * channels..(done + n) * channels],
                mono,
            );
            if deferred.bypass || deferred.zone {
                self.mix[..n * 2].fill(0.0);
                self.mix_extra.fill(0.0);
                if deferred.bypass {
                    sum_listener_return(
                        &mut self.mix,
                        &mut self.mix_extra,
                        &self.listener_bypass,
                        &self.listener_bypass_extra,
                        n,
                        self.config.extra_pairs(),
                    );
                }
                if deferred.zone {
                    sum_listener_return(
                        &mut self.mix,
                        &mut self.mix_extra,
                        &self.zone_input,
                        &self.zone_extra,
                        n,
                        self.config.extra_pairs(),
                    );
                }
                let extra = (self.config.extra_pairs() > 0).then(|| Extra {
                    samples: &self.mix_extra,
                    stride: BLOCK * 2,
                    channels: self.config.output_channels() - 2,
                });
                spread(
                    &self.mix[..n * 2],
                    extra,
                    &mut self.capture_listener_return[done * channels..(done + n) * channels],
                    mono,
                );
                self.capture_listener_return_used = true;
            }
            done += n;
        }
    }

    /// The virtual device's work for `frames` frames of real time (no output device). A device
    /// mixes on its own thread while the game's frame runs, so a long frame (a stall) costs the
    /// game nothing; here the frame's real time is mixed as the next frame starts. Beyond the
    /// last [`Mixer::catch_up_window`] frames it is caught up: every source moves, ends and
    /// starts as when mixed, sources whose samples scripts read (filters, output data) are
    /// rendered and call their filters for every dsp buffer, but nothing is mixed and the graph
    /// (groups, zone, listener components) holds still; the window is then mixed whole, so the
    /// output data read after it holds mixed audio. A listener script filter or an observed group
    /// needs every buffer of the mix: then everything is mixed.
    pub fn advance_virtual(&mut self, frames: usize) {
        let window = self.catch_up_window();
        let observed = self.listener_filter && self.callback.is_some()
            || self.group_nodes.values().any(|node| node.spec.observe);
        if frames > window && !observed {
            self.catching_up = true;
            self.advance(frames - window);
            self.catching_up = false;
            self.advance(window);
        } else {
            self.advance(frames);
        }
    }

    /// The frames a virtual advance mixes whole: half a second and at least the output-data
    /// ring, in whole dsp buffers.
    fn catch_up_window(&self) -> usize {
        let buffer = (self.config.buffer_size as usize).max(1);
        RING_FRAMES
            .max(self.config.sample_rate as usize / 2)
            .div_ceil(buffer)
            * buffer
    }

    /// True when any suspendable mixer root (`enable_suspend && suspend_threshold > 0`) either
    /// carries mid-window RMS energy or has an unmuted routed source that can emit samples
    /// (including through nested `outputAudioMixerGroup` ancestors).
    fn suspendable_roots_need_mix(&self) -> bool {
        if self.root_mixers.is_empty() {
            return false;
        }
        let mut any_suspendable = false;
        for &handle in &self.root_mixers {
            let Some(node) = self.group_nodes.get(&handle) else {
                continue;
            };
            if !node.spec.enable_suspend || node.spec.suspend_threshold <= 0.0 {
                continue;
            }
            if !node.suspended && node.energy > 0.0 {
                return true;
            }
            any_suspendable = true;
        }
        if !any_suspendable {
            return false;
        }
        let t0 = self.frames;
        for source in self.sources.values() {
            if source.params.group == 0 {
                continue;
            }
            let flags = source.params.flags;
            let filter = flags & source_flags::FILTER != 0;
            let has_audio = source.main.is_some()
                || !source.one_shots.is_empty()
                || (!filter && source.filtered_offset < source.filtered.len())
                || source.chain_tail.is_some_and(|end| t0 < end)
                || (filter && source.filter_started);
            if !has_audio {
                continue;
            }
            let mut handle = source.params.group;
            for _ in 0..self.group_nodes.len() {
                let Some(node) = self.group_nodes.get(&handle) else {
                    break;
                };
                if node.spec.muted {
                    break;
                }
                if handle == node.spec.mixer
                    && node.spec.enable_suspend
                    && node.spec.suspend_threshold > 0.0
                    && (!node.suspended || source.active())
                {
                    return true;
                }
                handle = node.spec.parent;
            }
        }
        false
    }

    /// True when mixed audio samples must be computed for the device, listener scripts/filters,
    /// listener output reads, reverb zones, stateful/observed mixer groups, or active suspendable
    /// mixer roots that evaluate RMS thresholds.
    fn needs_mix(&self) -> bool {
        !self.catching_up
            && (!self.discard_output
                || (self.listener_filter && self.callback.is_some())
                || !self.listener_chain.filters.is_empty()
                || self.listener_output_wanted.load(Ordering::Acquire)
                || self.zone.is_some()
                || self.groups_need_mix
                || self.suspendable_roots_need_mix())
    }

    /// Advances the clock by `frames` without an output device.
    pub fn advance(&mut self, frames: usize) {
        if frames == 0 {
            return;
        }
        if self.has_native_mixer_plugin {
            let mut done = 0;
            while done < frames {
                if self.dsp_queue_pos >= self.dsp_queue_len {
                    self.render_whole_dsp_block();
                }
                let take = (frames - done).min(self.dsp_queue_len - self.dsp_queue_pos);
                self.dsp_queue_pos += take;
                self.frames += take as u64;
                done += take;
            }
            return;
        }
        if !self.needs_mix() && self.try_advance_fast(frames) {
            return;
        }
        if self.try_advance_suspendable_final_window(frames) {
            return;
        }
        self.bump_spatial_epoch();
        let mut done = 0;
        while done < frames {
            let n = (frames - done).min(BLOCK);
            self.render_block(n);
            done += n;
        }
    }

    /// When output is discarded and only Attenuation-only suspendable roots require RMS tracking
    /// across multiple aligned DSP windows, analytically skips `[t0, last_w)` when all active
    /// voices and Attenuation gains are steady over `[t0, t1)`, then runs exact `render_block` on
    /// the final DSP window `[last_w, t1)`. If every active non-suspended suspendable root reaches
    /// its RMS threshold in `[last_w, t1)`, `last_active == last_w` and `energy == 0.0` are
    /// bit-exact; otherwise restores the pre-prefix snapshot and returns `false` for full rendering.
    fn try_advance_suspendable_final_window(&mut self, frames: usize) -> bool {
        if !self.discard_output
            || self.catching_up
            || self.listener_paused
            || self.groups_need_mix
            || self.zone.is_some()
            || self.listener_output_wanted.load(Ordering::Acquire)
            || (self.listener_filter && self.callback.is_some())
            || !self.listener_chain.filters.is_empty()
            || self.group_nodes.is_empty()
        {
            return false;
        }
        let dsp_frames = self.config.buffer_size.max(1) as u64;
        let t0 = self.frames;
        let t1 = t0 + frames as u64;
        if t0 % dsp_frames != 0
            || frames < 2 * dsp_frames as usize
            || frames % dsp_frames as usize != 0
        {
            return false;
        }

        // Match `render_block`'s initial activation/wake at `t0`.
        self.activate_and_wake_mixers();
        self.refresh_active_mixer_roots();

        let fade_done_at = self.input_fade_curve.len().max(dsp_frames as usize);
        for (&handle, node) in &self.group_nodes {
            let root = node.spec.mixer;
            let root_node = self.group_nodes.get(&root);
            if root_node.is_some_and(|r| r.suspended)
                || (root != 0 && !self.activated_mixers.contains(&root))
            {
                continue;
            }
            if root == handle
                && node.spec.enable_suspend
                && node.spec.suspend_threshold > 0.0
                && node.energy > 0.0
            {
                return false;
            }
            if node.input_fade {
                let fade_start = if node.spec.input_fade_from_mixer {
                    root_node.map_or(node.rendered, |r| r.rendered)
                } else {
                    node.rendered
                };
                if fade_start < fade_done_at {
                    return false;
                }
            }
            if !node.is_attenuation_steady() {
                return false;
            }
        }

        let out_rate = self.config.sample_rate.max(1);
        let listener = self.listener;
        let listener_volume = self.listener_volume;
        let has_listener = self.has_listener;
        let config = self.config;
        let speakers = self.speakers;
        let multichannel_voices = self.output_rules.multichannel_voices;
        let stream_completion = self.output_rules.stream_completion;
        let prefix = frames - dsp_frames as usize;
        let last_w = t1 - dsp_frames;

        self.saved_voices.clear();
        self.saved_frontiers.clear();

        // Pass 1: validate every active source/voice without mutating mixer state and record the
        // precomputed voice plans + rollback snapshots in pre-allocated scratch vectors.
        for (&handle, source) in &self.sources {
            let flags = source.params.flags;
            let filter = flags & source_flags::FILTER != 0;
            let has_voices = source.main.is_some() || !source.one_shots.is_empty();
            let has_queued = !filter && source.filtered_offset < source.filtered.len();
            let tail = !has_voices && source.chain_tail.is_some_and(|end| t0 < end);
            if !has_voices && !tail && !(filter && source.filter_started) && !has_queued {
                continue;
            }
            if !is_simple_unheard_source(source, filter, has_queued, tail) {
                return false;
            }
            let s = source_spatial(&source.params, &listener, config, speakers.as_ref());
            let (pitch, gains) = source_playback_params(
                source,
                &s,
                &self.groups,
                &self.group_nodes,
                listener_volume,
                has_listener,
                config,
                speakers,
                multichannel_voices,
            );
            let looping = flags & source_flags::LOOP != 0;
            let measured_resampling = source.params.has(source_flags::DECODED_RESAMPLING);
            let measured_matrix = source.params.has(source_flags::SPATIAL_STEREO);
            let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
            let mut plan_voice =
                |voice: &Voice, one_shot: Option<usize>, voice_looping: bool| -> bool {
                    let Some(clip) = store.clips.get(&voice.clip) else {
                        return false;
                    };
                    if clip.frames == 0 || !voice.position.is_finite() {
                        return false;
                    }
                    let Some((target, entries, _)) = voice_target(&gains, Some(clip)) else {
                        return false;
                    };
                    if voice.paused {
                        return true;
                    }
                    if !voice.submitted
                        || voice.start_pending
                        || voice.start_at > t0
                        || voice.end_at < t1
                    {
                        return false;
                    }
                    // On unmeasured linear ramps (`!SPATIAL_STEREO`), `render_voice` ramps across
                    // `min(frames, BLOCK)`. If `prefix < BLOCK`, snapping `voice.matrix = target`
                    // before `[last_w, t1)` would skip the ramp inside the final window.
                    if !measured_matrix && prefix < BLOCK && !voice.fresh && voice.matrix != target
                    {
                        return false;
                    }
                    let step = pitch.for_clip(clip, stream_completion).step(
                        clip.rate,
                        out_rate,
                        measured_matrix && voice.stream.is_none(),
                        measured_resampling && voice.stream.is_none(),
                    );
                    if !step.is_finite() {
                        return false;
                    }
                    if !voice_looping {
                        let clip_frames = clip.frames as f64;
                        if voice.position < 0.0 || voice.position >= clip_frames {
                            return false;
                        }
                        let end_pos = voice.position + step * frames as f64;
                        if step > 0.0 && end_pos >= clip_frames - 1.0 {
                            return false;
                        }
                        if step < 0.0 && end_pos <= 1.0 {
                            return false;
                        }
                    }
                    self.saved_voices.push(SavedVoiceState {
                        source: handle,
                        one_shot,
                        position: voice.position,
                        matrix: voice.matrix,
                        fresh: voice.fresh,
                        fade_frames: voice.fade_frames,
                        fade_delta: voice.fade_delta,
                        fade_matrix: voice.fade_matrix,
                        rendered: voice.rendered,
                        pitch,
                        target,
                        entries,
                        looping: voice_looping,
                        measured_resampling,
                        measured_matrix,
                    });
                    true
                };
            if let Some(main) = &source.main
                && !plan_voice(main, None, looping)
            {
                return false;
            }
            for (idx, shot) in source.one_shots.iter().enumerate() {
                if !plan_voice(shot, Some(idx), false) {
                    return false;
                }
            }
            self.saved_frontiers
                .push((handle, source.completion_frontier));
        }

        // Pass 2: advance `[t0, last_w)` using the validated voice plans and snapshot group state.
        #[cfg(test)]
        let saved_mixed_frames = self.mixed_frames;

        self.saved_groups.clear();
        self.saved_effects.clear();

        let Self {
            sources,
            clip_store,
            group_nodes,
            group_order,
            activated_mixers,
            saved_voices,
            saved_frontiers,
            saved_groups,
            saved_effects,
            ..
        } = self;

        {
            let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
            for saved in saved_voices.iter() {
                if let Some(source) = sources.get_mut(&saved.source) {
                    let voice = match saved.one_shot {
                        None => source.main.as_mut(),
                        Some(idx) => source.one_shots.get_mut(idx),
                    };
                    if let Some(voice) = voice {
                        let clip = store.clips.get(&voice.clip);
                        let finished = advance_unheard_voice(
                            voice,
                            clip,
                            prefix,
                            t0,
                            saved.pitch,
                            out_rate,
                            saved.target,
                            saved.entries,
                            saved.looping,
                            saved.measured_resampling,
                            saved.measured_matrix,
                            stream_completion,
                        );
                        debug_assert!(finished.is_none());
                    }
                }
            }
        }
        for &(handle, _) in saved_frontiers.iter() {
            if let Some(source) = sources.get_mut(&handle) {
                source.completion_frontier = last_w;
            }
        }

        let prev_window_start = last_w - dsp_frames;
        for &handle in group_order.iter() {
            let root = group_nodes[&handle].spec.mixer;
            if group_nodes.get(&root).is_some_and(|node| node.suspended)
                || (root != 0 && !activated_mixers.contains(&root))
            {
                continue;
            }
            let node = group_nodes.get_mut(&handle).unwrap();
            saved_groups.push(SavedGroupState {
                handle,
                rendered: node.rendered,
                last_active: node.last_active,
                energy: node.energy,
            });
            for (idx, effect) in node.effects.iter().enumerate() {
                let (frames, ramp_position) = effect.steady_state();
                saved_effects.push(SavedEffectState {
                    group: handle,
                    lane: None,
                    index: idx,
                    frames,
                    ramp_position,
                });
            }
            for (lane_idx, lane) in node.lanes.iter().enumerate() {
                for (idx, effect) in lane.effects.iter().enumerate() {
                    let (frames, ramp_position) = effect.steady_state();
                    saved_effects.push(SavedEffectState {
                        group: handle,
                        lane: Some(lane_idx),
                        index: idx,
                        frames,
                        ramp_position,
                    });
                }
            }
            node.rendered += prefix;
            node.advance_attenuation_only(prefix);
            if root == handle {
                if node.spec.suspend_threshold <= 0.0 {
                    node.last_active = prev_window_start;
                }
                node.energy = 0.0;
            }
        }
        self.frames = last_w;

        // Render the final single DSP window `[last_w, t1)` with exact `render_block`.
        self.bump_spatial_epoch();
        let mut done = 0;
        while done < dsp_frames as usize {
            let n = (dsp_frames as usize - done).min(BLOCK);
            self.render_block(n);
            done += n;
        }

        // Confirm that every active non-suspended suspendable root reached its RMS threshold in
        // `[last_w, t1)`. If so, no earlier window in `[t0, last_w)` can change `last_active`.
        let all_confirmed = self.active_roots.iter().all(|root_handle| {
            self.group_nodes.get(root_handle).is_none_or(|node| {
                node.suspended
                    || !node.spec.enable_suspend
                    || node.spec.suspend_threshold <= 0.0
                    || node.last_active == last_w
            })
        });
        if all_confirmed {
            return true;
        }

        // Roll back to `t0` so the caller runs exact `render_block` across `[t0, t1)`.
        self.frames = t0;
        #[cfg(test)]
        {
            self.mixed_frames = saved_mixed_frames;
        }
        for saved in &self.saved_voices {
            if let Some(source) = self.sources.get_mut(&saved.source) {
                let voice = match saved.one_shot {
                    None => source.main.as_mut(),
                    Some(idx) => source.one_shots.get_mut(idx),
                };
                if let Some(voice) = voice {
                    voice.position = saved.position;
                    voice.matrix = saved.matrix;
                    voice.fresh = saved.fresh;
                    voice.fade_frames = saved.fade_frames;
                    voice.fade_delta = saved.fade_delta;
                    voice.fade_matrix = saved.fade_matrix;
                    voice.rendered = saved.rendered;
                }
            }
        }
        for &(handle, frontier) in &self.saved_frontiers {
            if let Some(source) = self.sources.get_mut(&handle) {
                source.completion_frontier = frontier;
            }
        }
        for saved in &self.saved_groups {
            if let Some(node) = self.group_nodes.get_mut(&saved.handle) {
                node.rendered = saved.rendered;
                node.last_active = saved.last_active;
                node.energy = saved.energy;
            }
        }
        for saved in &self.saved_effects {
            if let Some(node) = self.group_nodes.get_mut(&saved.group) {
                let effect = match saved.lane {
                    None => node.effects.get_mut(saved.index),
                    Some(lane_idx) => node
                        .lanes
                        .get_mut(lane_idx)
                        .and_then(|l| l.effects.get_mut(saved.index)),
                };
                if let Some(effect) = effect {
                    effect.restore_steady_state(saved.frames, saved.ramp_position);
                }
            }
        }
        false
    }

    /// Advances all unheard decoded voices and Attenuation-only mixer groups across `frames` in
    /// one O(sources + groups) pass when no PCM output, filter, stream, plugin, stateful graph
    /// effect, or active suspendable mixer RMS window needs block-by-block rendering. Returns
    /// `false` without mutating state if any source requires full block rendering.
    fn try_advance_fast(&mut self, frames: usize) -> bool {
        let t0 = self.frames;
        let dsp_frames = self.config.buffer_size.max(1) as u64;
        for source in self.sources.values() {
            let flags = source.params.flags;
            let filter = flags & source_flags::FILTER != 0;
            let has_voices = source.main.is_some() || !source.one_shots.is_empty();
            let has_queued = !filter && source.filtered_offset < source.filtered.len();
            let tail = !has_voices && source.chain_tail.is_some_and(|end| t0 < end);
            if !has_voices && !tail && !(filter && source.filter_started) && !has_queued {
                continue;
            }
            if !is_simple_unheard_source(source, filter, has_queued, tail) {
                return false;
            }
        }

        if !self.group_nodes.is_empty() {
            self.activate_and_wake_mixers();
        }
        let out_rate = self.config.sample_rate.max(1);
        let listener = self.listener;
        let listener_volume = self.listener_volume;
        let listener_paused = self.listener_paused;
        let has_listener = self.has_listener;
        let config = self.config;
        let speakers = self.speakers;
        let multichannel_voices = self.output_rules.multichannel_voices;
        let stream_completion = self.output_rules.stream_completion;
        let t1 = t0 + frames as u64;

        let Self {
            sources,
            clip_store,
            groups,
            group_nodes,
            voice_priority,
            ..
        } = self;
        let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
        let clips = &store.clips;

        voice_priority.clear();
        for (&handle, source) in sources.iter_mut() {
            source.is_virtual = false;
            let flags = source.params.flags;
            let filter = flags & source_flags::FILTER != 0;
            let has_voices = source.main.is_some() || !source.one_shots.is_empty();
            let has_queued = !filter && source.filtered_offset < source.filtered.len();
            let tail = !has_voices && source.chain_tail.is_some_and(|end| t0 < end);
            if !has_voices && !tail && !(filter && source.filter_started) && !has_queued {
                source.chain_tail = None;
                if !filter {
                    source.filtered.clear();
                    source.filtered_offset = 0;
                }
                if !source.components_stopped {
                    source.reset_chains();
                }
                continue;
            }
            let s = source_spatial(&source.params, &listener, config, speakers.as_ref());
            source.spatializer_pre_attn = 1.0;
            source.spatializer_post_attn = 1.0;
            source.spatial = s;
            if has_voices && !(listener_paused && flags & source_flags::IGNORE_LISTENER_PAUSE == 0)
            {
                let (pitch, gains) = source_playback_params(
                    source,
                    &s,
                    groups,
                    group_nodes,
                    listener_volume,
                    has_listener,
                    config,
                    speakers,
                    multichannel_voices,
                );
                let looping = flags & source_flags::LOOP != 0;
                source.completion_frontier = t1.div_ceil(dsp_frames) * dsp_frames;
                advance_unheard_source_voices(
                    source,
                    clips,
                    frames,
                    t0,
                    dsp_frames,
                    pitch,
                    out_rate,
                    &gains,
                    looping,
                    stream_completion,
                );
            }
            if source.active() {
                voice_priority.push((
                    handle,
                    source.params.priority,
                    s.audibility * source.params.volume,
                ));
            }
        }
        if voice_priority.len() > config.real_voices {
            voice_priority.select_nth_unstable_by(config.real_voices, |a, b| {
                a.1.cmp(&b.1).then(b.2.total_cmp(&a.2)).then(a.0.cmp(&b.0))
            });
            for (index, &(handle, _, _)) in voice_priority.iter().enumerate() {
                sources.get_mut(&handle).unwrap().is_virtual = index >= config.real_voices;
            }
        }

        if !self.catching_up && !self.group_nodes.is_empty() {
            let window = dsp_frames;
            let crossed_window = t1 / window > t0 / window;
            let last_window_start = if crossed_window {
                (t1 / window - 1) * window
            } else {
                0
            };
            for &handle in &self.group_order {
                let root = self.group_nodes[&handle].spec.mixer;
                if self
                    .group_nodes
                    .get(&root)
                    .is_some_and(|node| node.suspended)
                    || (root != 0 && !self.activated_mixers.contains(&root))
                {
                    continue;
                }
                let node = self.group_nodes.get_mut(&handle).unwrap();
                node.rendered += frames;
                node.advance_attenuation_only(frames);
                if root == handle && crossed_window {
                    if node.spec.suspend_threshold <= 0.0 {
                        node.last_active = last_window_start;
                    }
                    node.energy = 0.0;
                }
            }
        }

        self.frames = t1;
        true
    }

    fn process_zone_return(&mut self, n: usize, pairs: usize) {
        if let Some(zone) = &mut self.zone {
            let input = &mut self.zone_input[..n * 2];
            if self.surround_effects && (pairs > 0 || self.config.output_channels() == 1) {
                let mut lanes = Lanes {
                    samples: &mut self.zone_extra,
                    stride: BLOCK * 2,
                    offset: 0,
                    channels: self.config.output_channels().saturating_sub(2),
                };
                let mut blocks = lanes.pairs(n);
                zone.reverb.process_linked(
                    input,
                    &mut blocks[..pairs],
                    self.config.output_channels(),
                );
            } else {
                zone.reverb.process(input);
            }
        }
    }

    fn add_zone_return(&mut self, n: usize, pairs: usize) {
        self.process_zone_return(n, pairs);
        sum_listener_return(
            &mut self.mix,
            &mut self.mix_extra,
            &self.zone_input,
            &self.zone_extra,
            n,
            pairs,
        );
    }

    /// Renders one complete `config.buffer_size`-frame DSP block through all sources, the full
    /// AudioMixer group graph (running native mixer DSP plugins synchronously with zero block
    /// latency), and the listener/zone pipeline, leaving the output ready to drain in `dsp_mix`.
    fn render_whole_dsp_block(&mut self) {
        let dsp = (self.config.buffer_size as usize).max(1);
        let stride = dsp * 2;
        let pairs = self.config.extra_pairs();
        let block_t0 = self.frames;
        let has_listener = self.has_listener;
        let callback = self.callback;
        self.activate_and_wake_mixers();
        let need_mix = self.needs_mix();
        let listener_components = !self.listener_chain.filters.is_empty();
        let script_active = self.listener_filter && has_listener && callback.is_some();
        let measured_script_route = self.surround_effects && script_active;
        let measured_listener_pipeline =
            self.listener_chain_measured && script_active && listener_components;
        let listener_effects = listener_components || measured_script_route;
        let zone_on = self.zone.is_some() && need_mix;

        self.dsp_mix[..dsp * 2].fill(0.0);
        if listener_effects {
            self.dsp_listener_bypass[..dsp * 2].fill(0.0);
        }
        if zone_on {
            self.dsp_zone_input[..dsp * 2].fill(0.0);
        }
        for node in self.group_nodes.values_mut() {
            node.buffer[..dsp * 2].fill(0.0);
            for lane in &mut node.lanes {
                lane.buffer[..dsp * 2].fill(0.0);
            }
        }
        for sidechain in self.sidechains.values_mut() {
            sidechain[..dsp * 2].fill(0.0);
        }
        for (pair, sidechains) in self.sidechain_lanes.iter_mut().enumerate().take(pairs) {
            sidechains.values_mut().for_each(|s| s[..dsp * 2].fill(0.0));
            let range = pair * stride..pair * stride + dsp * 2;
            self.dsp_mix_extra[range.clone()].fill(0.0);
            if listener_effects {
                self.dsp_listener_bypass_extra[range.clone()].fill(0.0);
            }
            if zone_on {
                self.dsp_zone_extra[range].fill(0.0);
            }
        }

        self.bump_spatial_epoch();
        let mut listener_bypass_used = false;
        let mut off = 0;
        while off < dsp {
            let sub = (dsp - off).min(BLOCK);
            listener_bypass_used |= self.render_sources_range(
                sub,
                block_t0 + off as u64,
                off,
                stride,
                true,
                need_mix,
                listener_effects,
                zone_on,
            );
            off += sub;
        }

        let mut deferred = DeferredListenerReturn::default();
        if !self.catching_up {
            #[cfg(test)]
            if need_mix {
                self.mixed_frames += dsp as u64;
            }
            self.render_groups_range(dsp, block_t0, true, stride);
            let mut off = 0;
            while off < dsp {
                let sub = (dsp - off).min(BLOCK);
                let src_base = off * 2;
                let src_end = src_base + sub * 2;
                self.mix[..sub * 2].copy_from_slice(&self.dsp_mix[src_base..src_end]);
                if listener_effects {
                    self.listener_bypass[..sub * 2]
                        .copy_from_slice(&self.dsp_listener_bypass[src_base..src_end]);
                }
                if zone_on {
                    self.zone_input[..sub * 2]
                        .copy_from_slice(&self.dsp_zone_input[src_base..src_end]);
                }
                for pair in 0..pairs {
                    let b_range = pair * BLOCK * 2..pair * BLOCK * 2 + sub * 2;
                    let d_range = pair * stride + src_base..pair * stride + src_end;
                    self.mix_extra[b_range.clone()]
                        .copy_from_slice(&self.dsp_mix_extra[d_range.clone()]);
                    if listener_effects {
                        self.listener_bypass_extra[b_range.clone()]
                            .copy_from_slice(&self.dsp_listener_bypass_extra[d_range.clone()]);
                    }
                    if zone_on {
                        self.zone_extra[b_range].copy_from_slice(&self.dsp_zone_extra[d_range]);
                    }
                }
                let sub_def = self.render_listener_block(
                    sub,
                    pairs,
                    has_listener,
                    listener_components,
                    script_active,
                    measured_script_route,
                    measured_listener_pipeline,
                    zone_on,
                    listener_bypass_used,
                );
                deferred.bypass |= sub_def.bypass;
                deferred.zone |= sub_def.zone;
                self.dsp_mix[src_base..src_end].copy_from_slice(&self.mix[..sub * 2]);
                if sub_def.zone {
                    self.dsp_zone_input[src_base..src_end]
                        .copy_from_slice(&self.zone_input[..sub * 2]);
                }
                for pair in 0..pairs {
                    let b_range = pair * BLOCK * 2..pair * BLOCK * 2 + sub * 2;
                    let d_range = pair * stride + src_base..pair * stride + src_end;
                    self.dsp_mix_extra[d_range.clone()]
                        .copy_from_slice(&self.mix_extra[b_range.clone()]);
                    if sub_def.zone {
                        self.dsp_zone_extra[d_range].copy_from_slice(&self.zone_extra[b_range]);
                    }
                }
                off += sub;
            }
        }
        self.dsp_queue_pos = 0;
        self.dsp_queue_len = dsp;
        self.dsp_deferred = deferred;
    }

    fn bump_spatial_epoch(&mut self) {
        self.spatial_epoch = self.spatial_epoch.wrapping_add(1);
        if self.spatial_epoch == 0 {
            self.spatial_epoch = 1;
            for source in self.sources.values_mut() {
                source.cached_spatial_epoch = 0;
            }
        }
    }

    fn activate_and_wake_mixers(&mut self) {
        if self.root_mixers.is_empty() {
            return;
        }
        let all_activated_and_awake = self.root_mixers.iter().all(|root| {
            self.activated_mixers.contains(root)
                && self
                    .group_nodes
                    .get(root)
                    .is_some_and(|node| !node.suspended)
        });
        if all_activated_and_awake {
            return;
        }
        // A graph first participates when a routed source starts, including a pending
        // voice. Merely loading it or registering a sink does not process its DSP.
        for source in self.sources.values().filter(|s| s.active()) {
            let mut handle = source.params.group;
            for _ in 0..self.group_nodes.len() {
                let Some(node) = self.group_nodes.get(&handle) else {
                    break;
                };
                if handle == node.spec.mixer {
                    self.activated_mixers.insert(handle);
                }
                handle = node.spec.parent;
            }
        }
        // New voices wake immediately, even when no main-thread update intervenes. Waking
        // preserves effect history and the input fade; parameter submissions alone do not wake.
        self.refresh_active_mixer_roots();
        for root in &self.active_roots {
            if let Some(node) = self.group_nodes.get_mut(root)
                && node.suspended
            {
                node.suspended = false;
                node.last_active = self.frames;
            }
        }
    }

    fn render_block(&mut self, n: usize) -> DeferredListenerReturn {
        let t0 = self.frames;
        let callback = self.callback;
        let has_listener = self.has_listener;
        let pairs = self.config.extra_pairs();
        self.activate_and_wake_mixers();
        let need_mix = self.needs_mix();
        self.mix[..n * 2].fill(0.0);
        for node in self.group_nodes.values_mut() {
            node.buffer[..n * 2].fill(0.0);
            for lane in &mut node.lanes {
                lane.buffer[..n * 2].fill(0.0);
            }
        }
        for sidechain in self.sidechains.values_mut() {
            sidechain[..n * 2].fill(0.0);
        }
        for (pair, sidechains) in self.sidechain_lanes.iter_mut().enumerate().take(pairs) {
            sidechains.values_mut().for_each(|s| s[..n * 2].fill(0.0));
            self.mix_extra[pair * BLOCK * 2..pair * BLOCK * 2 + n * 2].fill(0.0);
            self.listener_bypass_extra[pair * BLOCK * 2..pair * BLOCK * 2 + n * 2].fill(0.0);
        }

        let listener_components = !self.listener_chain.filters.is_empty();
        let script_active = self.listener_filter && has_listener && callback.is_some();
        let measured_script_route = self.surround_effects && script_active;
        let measured_listener_pipeline =
            self.listener_chain_measured && script_active && listener_components;
        let listener_effects = listener_components || measured_script_route;
        if listener_effects {
            self.listener_bypass[..n * 2].fill(0.0);
        }
        let zone_on = self.zone.is_some() && need_mix;
        if zone_on {
            self.zone_input[..n * 2].fill(0.0);
            self.zone_extra.fill(0.0);
        }
        let listener_bypass_used = self.render_sources_range(
            n,
            t0,
            0,
            BLOCK * 2,
            false,
            need_mix,
            listener_effects,
            zone_on,
        );
        if self.catching_up {
            // The graph holds still while sources catch up (Mixer::advance_virtual).
            self.frames += n as u64;
            return DeferredListenerReturn::default();
        }
        #[cfg(test)]
        if need_mix {
            self.mixed_frames += n as u64;
        }
        self.render_groups_range(n, t0, false, BLOCK * 2);
        let deferred = self.render_listener_block(
            n,
            pairs,
            has_listener,
            listener_components,
            script_active,
            measured_script_route,
            measured_listener_pipeline,
            zone_on,
            listener_bypass_used,
        );
        self.frames += n as u64;
        deferred
    }

    #[allow(clippy::too_many_arguments)]
    fn render_sources_range(
        &mut self,
        n: usize,
        t0: u64,
        dst_offset: usize,
        dst_stride: usize,
        into_dsp: bool,
        need_mix: bool,
        listener_effects: bool,
        zone_on: bool,
    ) -> bool {
        let out_rate = self.config.sample_rate.max(1);
        let callback = self.callback;
        let listener = self.listener;
        let listener_volume = self.listener_volume;
        let listener_paused = self.listener_paused;
        let has_listener = self.has_listener;
        let config = self.config;
        let requested_ambi_channels = MixerConfig::channels_for(self.requested_speaker_mode) as i32;
        let speakers = self.speakers;
        let pairs = config.extra_pairs();

        // Spatialize, then decide which voices are real: the most important `real_voices`.
        let spatial_epoch = self.spatial_epoch;
        let playing = &mut self.voice_priority;
        playing.clear();
        for (&handle, source) in &mut self.sources {
            source.is_virtual = false;
            let p = &source.params;
            let has_voices = source.main.is_some() || !source.one_shots.is_empty();
            let filter = p.has(source_flags::FILTER);
            let has_queued = !filter && source.filtered_offset < source.filtered.len();
            let tail = !has_voices && source.chain_tail.is_some_and(|end| t0 < end);
            if !has_voices && !tail && !(filter && source.filter_started) && !has_queued {
                continue;
            }
            let has_spat_dsp = p.has(source_flags::SPATIALIZE)
                && !source.filter_only()
                && source.spatializer_dsp.is_some();
            let has_ambi_dsp = source.ambisonic_dsp.is_some();
            let s =
                if !has_spat_dsp && !has_ambi_dsp && source.cached_spatial_epoch == spatial_epoch {
                    source.spatial
                } else {
                    let mut s = source_spatial(p, &listener, config, speakers.as_ref());
                    source.spatializer_pre_attn = 1.0;
                    source.spatializer_post_attn = 1.0;
                    // A clipless OnAudioFilterRead source plays as before, without the spatializer
                    // (unmeasured, said in update_source).
                    if has_spat_dsp && let Some(dsp) = source.spatializer_dsp.as_mut() {
                        let effective_attn =
                            dsp.eval_distance_attenuation(s.distance, s.raw_attenuation);
                        let blend = s.panning.blend;
                        let blended_attn = 1.0 + (effective_attn - 1.0) * blend;
                        s.audibility = blended_attn;
                        let applies_attn = dsp.applies_distance_attenuation();
                        let post_effects = p.has(source_flags::SPATIALIZE_POST_EFFECTS)
                            && !p.has(source_flags::BYPASS_EFFECTS);
                        source.spatializer_pre_attn = if applies_attn || post_effects {
                            1.0
                        } else {
                            blended_attn
                        };
                        source.spatializer_post_attn = if applies_attn || !post_effects {
                            1.0
                        } else {
                            blended_attn
                        };
                    } else if let Some(dsp) = source.ambisonic_dsp.as_mut() {
                        let effective_attn =
                            dsp.eval_ambisonic_distance_attenuation(s.distance, s.raw_attenuation);
                        let blend = s.panning.blend;
                        s.audibility = 1.0 + (effective_attn - 1.0) * blend;
                    } else {
                        source.cached_spatial_epoch = spatial_epoch;
                    }
                    source.spatial = s;
                    s
                };
            if source.active() {
                playing.push((handle, p.priority, s.audibility * p.volume));
            }
        }
        if playing.len() > config.real_voices {
            // Partition only: the total ordering selects the same real voices without a
            // full sort or a render-thread allocation. Source summation order is unchanged.
            playing.select_nth_unstable_by(config.real_voices, |a, b| {
                a.1.cmp(&b.1).then(b.2.total_cmp(&a.2)).then(a.0.cmp(&b.0))
            });
            for &(handle, _, _) in &playing[config.real_voices..] {
                self.sources.get_mut(&handle).unwrap().is_virtual = true;
            }
        }

        let mut listener_bypass_used = false;
        let zone_id = self.zone.as_ref().map_or(0, |zone| zone.id);
        let multichannel_voices = self.output_rules.multichannel_voices;
        let stream_completion = self.output_rules.stream_completion;
        let listener_matrix = self.listener_matrix;
        let Self {
            sources,
            clip_store,
            groups,
            group_nodes,
            mix,
            dsp_mix,
            source_buffer,
            listener_bypass,
            dsp_listener_bypass,
            zone_input,
            dsp_zone_input,
            zone_extra,
            dsp_zone_extra,
            surround_effects,
            mix_extra,
            dsp_mix_extra,
            listener_bypass_extra,
            dsp_listener_bypass_extra,
            source_extra,
            ..
        } = self;
        let mix = if into_dsp { dsp_mix } else { mix };
        let mix_extra = if into_dsp { dsp_mix_extra } else { mix_extra };
        let listener_bypass = if into_dsp {
            dsp_listener_bypass
        } else {
            listener_bypass
        };
        let listener_bypass_extra = if into_dsp {
            dsp_listener_bypass_extra
        } else {
            listener_bypass_extra
        };
        let zone_input = if into_dsp { dsp_zone_input } else { zone_input };
        let zone_extra = if into_dsp { dsp_zone_extra } else { zone_extra };
        for (&handle, source) in sources.iter_mut() {
            let flags = source.params.flags;
            let filter = flags & source_flags::FILTER != 0;
            let has_voices = source.main.is_some() || !source.one_shots.is_empty();
            let filter_only = source.filter_only();
            // Native (tests/projects/audioreverb, AudioReverbFilter): after the last voice ends,
            // the components run on to the end of the next DSP buffer, then their tail is cut
            // and the next playback starts them empty.
            let tail = !has_voices && source.chain_tail.is_some_and(|end| t0 < end);
            let voices_running = source
                .main
                .as_ref()
                .is_some_and(|v| v.submitted && !v.paused)
                || source.one_shots.iter().any(|v| v.submitted && !v.paused);
            // A spatializer's or decoder's buffer, computed a DSP buffer at a time, plays out to
            // its end even after the ambisonic/spatialized voice finishes or while an unsubmitted
            // one-shot awaits frame-end submission; a Pause() keeps the queued buffer intact.
            let has_queued = !filter && source.filtered_offset < source.filtered.len();
            let plugin_queued = has_queued && !source.filter_paused;
            if !has_voices && !tail && !(filter && source.filter_started) && !has_queued {
                source.chain_tail = None;
                if !filter {
                    source.filtered.clear();
                    source.filtered_offset = 0;
                }
                if !source.components_stopped {
                    source.reset_chains();
                }
                continue;
            }
            if listener_paused && flags & source_flags::IGNORE_LISTENER_PAUSE == 0 {
                continue;
            }
            let group = match source.params.group {
                0 => Group {
                    gain: 1.0,
                    pitch: 1.0,
                },
                g => groups.get(&g).copied().unwrap_or(Group {
                    gain: 1.0,
                    pitch: 1.0,
                }),
            };
            let s = source.spatial;
            let routed = group_nodes.contains_key(&source.params.group);
            let mut volume = source.params.volume.max(0.0) * if routed { 1.0 } else { group.gain };
            if flags & source_flags::MUTE != 0 || !has_listener {
                volume = 0.0;
            }
            if flags & source_flags::IGNORE_LISTENER_VOLUME == 0 {
                volume *= listener_volume;
            }
            let pitch = PlaybackPitch {
                source: source.params.pitch,
                group: group.pitch,
                doppler: s.pitch,
            };
            let has_spat =
                source.spatializer_dsp.is_some() && flags & source_flags::SPATIALIZE != 0;
            let has_ambi = source.ambisonic_dsp.is_some()
                && source.main.as_ref().is_some_and(|v| {
                    clip_store
                        .read()
                        .unwrap_or_else(|e| e.into_inner())
                        .clips
                        .get(&v.clip)
                        .is_some_and(|c| c.ambisonic)
                });
            let wants_samples = need_mix
                || filter
                || has_spat
                || has_ambi
                || source.output.is_some()
                || flags & source_flags::KEEP_OUTPUT != 0;
            let audible = wants_samples && !source.is_virtual;
            let looping = flags & source_flags::LOOP != 0;
            let layout = config.output_channels();
            let gains =
                source_voice_gains(source, &s, volume, config, speakers, multichannel_voices);
            let dsp_frames = config.buffer_size.max(1) as u64;
            source.completion_frontier = (t0 + n as u64).div_ceil(dsp_frames) * dsp_frames;
            if !audible && is_simple_unheard_source(source, filter, has_queued, tail) {
                let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
                advance_unheard_source_voices(
                    source,
                    &store.clips,
                    n,
                    t0,
                    dsp_frames,
                    pitch,
                    out_rate,
                    &gains,
                    looping,
                    stream_completion,
                );
                continue;
            }
            let buffer = &mut source_buffer[..n * 2];
            buffer.fill(0.0);
            // The layout's channels beyond the front pair, beside `buffer`.
            for pair in 0..pairs {
                source_extra[pair * BLOCK * 2..pair * BLOCK * 2 + n * 2].fill(0.0);
            }
            let mut lanes = (pairs > 0).then(|| Lanes {
                samples: &mut source_extra[..],
                stride: BLOCK * 2,
                offset: 0,
                channels: config.output_channels().saturating_sub(2),
            });
            let generator = filter_only;
            // `AudioSource.bypassEffects`: "Applied from filter components or global listener
            // filters". A paused or not yet submitted source does not advance its components.
            let bypass = flags & source_flags::BYPASS_EFFECTS != 0;
            let separate_return = bypass && flags & source_flags::SPATIAL_STEREO != 0;
            // Inactive components hold their state and silence every unit above them.
            // Unity 6000.0.71f1, tests/projects/audiodistortion live bypass controls.
            let inactive = separate_return && flags & source_flags::COMPONENTS_INACTIVE != 0;
            let last_active = inactive && flags & source_flags::LAST_COMPONENT_ACTIVE != 0;
            let mut decoded_start: Option<usize> = None;
            if generator {
                // The main generator receives zeros. One-shots retain their own gain
                // and are accumulated downstream of its callback/read-ahead queue.
                if source
                    .main
                    .as_ref()
                    .is_some_and(|v| v.submitted && !v.paused)
                {
                    source.generator.render(
                        handle,
                        buffer,
                        lanes.as_mut(),
                        config.buffer_size.max(1) as usize,
                        layout,
                        callback,
                    );
                    if flags & source_flags::SPATIAL_STEREO != 0 {
                        // Generated channels retain their channel positions; source volume and
                        // distance gain precede the downstream components.
                        source.scale_generator(buffer, lanes.as_mut(), volume * s.audibility);
                    }
                }
                let mut dry = if separate_return {
                    std::mem::take(&mut source.bypass_dry)
                } else {
                    Vec::new()
                };
                if separate_return {
                    dry[..n * 2].fill(0.0);
                }
                let _ = render_source_voices(
                    source,
                    clip_store,
                    if separate_return {
                        &mut dry[..n * 2]
                    } else {
                        buffer
                    },
                    n,
                    t0,
                    pitch,
                    out_rate,
                    gains,
                    looping,
                    audible,
                    stream_completion,
                    callback,
                    None,
                    // The extra pairs' voices join the generated audio on either route.
                    lanes.as_mut(),
                );
                // Components below the generating script (none may sit above it). Unbound's
                // choice (unmeasured): they also process the source's one-shots.
                if separate_return {
                    for (sample, dry) in buffer.iter_mut().zip(&dry) {
                        *sample += *dry;
                    }
                    source.bypass_dry = dry;
                    // The generated audio is on the dry route; active components run on silence.
                    if voices_running && (!inactive || last_active) {
                        source.run_bypassed_components(
                            buffer,
                            lanes.as_mut(),
                            Some(filter_stage::AFTER_SCRIPTS),
                            last_active,
                        );
                    }
                } else if voices_running {
                    source.process_components(
                        buffer,
                        lanes.as_mut(),
                        Some(filter_stage::AFTER_SCRIPTS),
                        bypass,
                        false,
                    );
                }
            } else if filter || has_spat || has_ambi || has_queued {
                if filter
                    && (source
                        .main
                        .as_ref()
                        .is_some_and(|v| v.submitted && !v.paused)
                        || source.one_shots.iter().any(|v| v.submitted && !v.paused))
                {
                    source.filter_started = true;
                }
                let run_dsp_queue = (filter && source.filter_started && !source.filter_paused)
                    || ((has_spat || has_ambi)
                        && (voices_running || (tail && !source.filter_paused)))
                    || plugin_queued;
                if run_dsp_queue {
                    let length = config.buffer_size.max(1) as usize * 2;
                    let dsp_frames_usize = length / 2;
                    let mut written = 0;
                    while written < buffer.len() {
                        if source.filtered.len() != length || source.filtered_offset == length {
                            let block_t0 = t0 + (written / 2) as u64;
                            let voices_live = source.main.is_some() || !source.one_shots.is_empty();
                            let voices_running_now = source
                                .main
                                .as_ref()
                                .is_some_and(|v| v.submitted && !v.paused)
                                || source.one_shots.iter().any(|v| v.submitted && !v.paused);
                            let live_tail =
                                !voices_live && source.chain_tail.is_some_and(|end| block_t0 < end);
                            let ambi_live = source.ambisonic_dsp.is_some()
                                && source.main.as_ref().is_some_and(|v| {
                                    clip_store
                                        .read()
                                        .unwrap_or_else(|e| e.into_inner())
                                        .clips
                                        .get(&v.clip)
                                        .is_some_and(|c| c.ambisonic)
                                });
                            if !filter && !has_spat && !ambi_live {
                                // The queued plugin buffer finished draining; hand any remaining
                                // running non-plugin voices or component tail in this chunk to the
                                // decoded path without dropping frames.
                                source.filtered.clear();
                                source.filtered_offset = 0;
                                if voices_running_now || live_tail {
                                    decoded_start = Some(written / 2);
                                }
                                break;
                            }
                            if !filter && !voices_running_now && !live_tail {
                                // The plugin's last buffer has played: the rest of this chunk
                                // is silent and the next playback starts a buffer of its own.
                                source.filtered.clear();
                                source.filtered_offset = 0;
                                break;
                            }
                            let had_voices = voices_running_now;
                            let mut input = std::mem::take(&mut source.filtered);
                            input.resize(length, 0.0);
                            input.fill(0.0);
                            // The extra channel pairs' queue: one buffer length per pair.
                            let mut queue = std::mem::take(&mut source.filtered_extra);
                            queue.resize(pairs * length, 0.0);
                            queue.fill(0.0);
                            source.completion_frontier = t0 + (written + length) as u64 / 2;
                            let dsp_state_flags = plugin::state_flags::IS_PLAYING
                                | if flags & source_flags::MUTE != 0 {
                                    plugin::state_flags::IS_MUTED
                                } else {
                                    0
                                };
                            let eff_listener_matrix = if has_listener {
                                listener_matrix
                            } else {
                                source.params.source_matrix
                            };
                            if ambi_live {
                                let ambi_ch = source
                                    .main
                                    .as_ref()
                                    .and_then(|v| {
                                        clip_store
                                            .read()
                                            .unwrap_or_else(|e| e.into_inner())
                                            .clips
                                            .get(&v.clip)
                                            .map(|c| c.channels)
                                    })
                                    .unwrap_or(0)
                                    .min(MAX_INPUT_CHANNELS);
                                let ambi_out_ch = ambi_ch;
                                let in_len = dsp_frames_usize * ambi_ch;
                                let out_len = dsp_frames_usize * ambi_out_ch;
                                if ambi_ch > 0 {
                                    if source.ambi_in.len() < in_len {
                                        source.ambi_in.resize(in_len, 0.0);
                                    }
                                    if source.ambi_out.len() < out_len {
                                        source.ambi_out.resize(out_len, 0.0);
                                    }
                                    source.ambi_in[..in_len].fill(0.0);
                                    source.ambi_out[..out_len].fill(0.0);
                                    let measured_resampling =
                                        source.params.has(source_flags::DECODED_RESAMPLING);
                                    let measured_matrix =
                                        source.params.has(source_flags::SPATIAL_STEREO);
                                    for block in 0..dsp_frames_usize.div_ceil(BLOCK) {
                                        let f_start = block * BLOCK;
                                        let f_count = BLOCK.min(dsp_frames_usize - f_start);
                                        let sub_out = &mut source.ambi_in
                                            [f_start * ambi_ch..(f_start + f_count) * ambi_ch];
                                        if let Some(main) = &mut source.main
                                            && let Some(_end) = render_ambisonic_voice_locked(
                                                main,
                                                clip_store,
                                                f_count,
                                                block_t0 + f_start as u64,
                                                pitch,
                                                stream_completion,
                                                out_rate,
                                                looping,
                                                measured_resampling,
                                                measured_matrix,
                                                audible.then_some(sub_out),
                                                callback,
                                            )
                                        {
                                            let end_position = if stream_completion {
                                                let store = clip_store
                                                    .read()
                                                    .unwrap_or_else(|e| e.into_inner());
                                                main.completion_position(
                                                    store.clips.get(&main.clip),
                                                )
                                            } else {
                                                main.position
                                            };
                                            source.pending_position = if source.component_playback {
                                                end_position
                                            } else {
                                                0.0
                                            };
                                            if source.component_playback {
                                                source.completed_main = Some(CompletedVoice {
                                                    end: source.completion_frontier,
                                                    stream_token: main.stream_token,
                                                    stream_released: false,
                                                    rejected: false,
                                                });
                                            }
                                            source.main = None;
                                        }
                                    }
                                    if audible && let Some(ambi_dsp) = source.ambisonic_dsp.as_mut()
                                    {
                                        if let Some(data) = ambi_dsp.ambisonic_data_mut() {
                                            data.listenermatrix = eff_listener_matrix;
                                            data.sourcematrix = source.params.source_matrix;
                                            data.spatialblend = s.panning.blend;
                                            data.reverbzonemix = source.params.reverb_zone_mix;
                                            data.spread = s.panning.spread;
                                            data.stereopan = source.params.pan_stereo;
                                            data.ambisonic_out_channels = requested_ambi_channels;
                                            data.volume = if flags & source_flags::MUTE != 0 {
                                                0.0
                                            } else {
                                                source.params.volume.max(0.0)
                                            };
                                        }
                                        let _ = ambi_dsp.process(
                                            &mut source.ambi_in[..in_len],
                                            &mut source.ambi_out[..out_len],
                                            dsp_frames_usize as u32,
                                            ambi_ch as i32,
                                            ambi_out_ch as i32,
                                            block_t0,
                                            dsp_state_flags,
                                        );
                                        let channel_vol = volume
                                            * if has_spat {
                                                source.spatializer_pre_attn
                                            } else if ambi_dsp.applies_distance_attenuation() {
                                                1.0
                                            } else {
                                                s.audibility
                                            };
                                        let ambi_inputs = Inputs {
                                            mode: config.speaker_mode,
                                            speakers,
                                            panning: spatial::Panning::FLAT,
                                            pan: 0.0,
                                            volume: channel_vol,
                                            zero_quad_lfe: true,
                                        };
                                        let (mat, entries) = ambi_inputs.matrix(ambi_out_ch);
                                        let out_lanes = if ambi_out_ch > 0 {
                                            entries / ambi_out_ch
                                        } else {
                                            0
                                        };
                                        for f in 0..dsp_frames_usize {
                                            let base = f * ambi_out_ch;
                                            if out_lanes >= 2 {
                                                let mut l = 0.0f32;
                                                let mut r = 0.0f32;
                                                for i in 0..ambi_out_ch {
                                                    let sample = source.ambi_out[base + i];
                                                    l += sample * mat[i];
                                                    r += sample * mat[ambi_out_ch + i];
                                                }
                                                input[f * 2] += l;
                                                input[f * 2 + 1] += r;
                                                if pairs > 0 {
                                                    for c in 2..layout.min(out_lanes) {
                                                        let mut acc = 0.0f32;
                                                        let row = c * ambi_out_ch;
                                                        for i in 0..ambi_out_ch {
                                                            acc += source.ambi_out[base + i]
                                                                * mat[row + i];
                                                        }
                                                        let pair = (c - 2) / 2;
                                                        let lane_idx =
                                                            pair * length + f * 2 + ((c - 2) % 2);
                                                        queue[lane_idx] += acc;
                                                    }
                                                }
                                            } else {
                                                input[f * 2] += source.ambi_out[base] * channel_vol;
                                                input[f * 2 + 1] += if ambi_out_ch > 1 {
                                                    source.ambi_out[base + 1]
                                                } else {
                                                    source.ambi_out[base]
                                                } * channel_vol;
                                            }
                                        }
                                    }
                                }
                                if !source.one_shots.is_empty() {
                                    for (block, chunk) in input.chunks_mut(BLOCK * 2).enumerate() {
                                        let mut chunk_lanes = (pairs > 0).then(|| Lanes {
                                            samples: &mut queue[..],
                                            stride: length,
                                            offset: block * BLOCK * 2,
                                            channels: layout - 2,
                                        });
                                        let _ = render_one_shot_voices(
                                            source,
                                            clip_store,
                                            chunk,
                                            chunk.len() / 2,
                                            block_t0 + (block * BLOCK) as u64,
                                            pitch,
                                            out_rate,
                                            gains,
                                            audible,
                                            stream_completion,
                                            callback,
                                            None,
                                            chunk_lanes.as_mut(),
                                        );
                                    }
                                }
                            } else {
                                let render_gains = if has_spat {
                                    let g = volume * source.spatializer_pre_attn;
                                    let flat = spatial::Panning::FLAT;
                                    let mut sg = if config.speaker_mode == speaker_mode::MONO {
                                        let mg = spatial::MonoGains::new(0.0, &flat, true);
                                        VoiceGains::mono_output(&mg, g)
                                    } else if let Some(ref spk) = speakers {
                                        let sur = spatial::surround(spk, 0.0, &flat, false);
                                        VoiceGains::surround(&sur, g, layout)
                                    } else {
                                        let mono = std::f32::consts::FRAC_1_SQRT_2 * g;
                                        VoiceGains::stereo(
                                            [g, 0.0, 0.0, g],
                                            Some([mono, 0.0, 0.0, mono]),
                                            None,
                                        )
                                    };
                                    sg.input_mode = gains.input_mode;
                                    sg.inputs = Inputs {
                                        mode: config.speaker_mode,
                                        speakers,
                                        panning: flat,
                                        pan: 0.0,
                                        volume: g,
                                        zero_quad_lfe: true,
                                    };
                                    sg
                                } else {
                                    gains
                                };
                                // Keep voice ramps and interpolation in their existing DSP chunks.
                                for (block, chunk) in input.chunks_mut(BLOCK * 2).enumerate() {
                                    let mut chunk_lanes = (pairs > 0).then(|| Lanes {
                                        samples: &mut queue[..],
                                        stride: length,
                                        offset: block * BLOCK * 2,
                                        channels: layout - 2,
                                    });
                                    let _ = render_source_voices(
                                        source,
                                        clip_store,
                                        chunk,
                                        chunk.len() / 2,
                                        block_t0 + (block * BLOCK) as u64,
                                        pitch,
                                        out_rate,
                                        render_gains,
                                        looping,
                                        audible,
                                        stream_completion,
                                        callback,
                                        None,
                                        chunk_lanes.as_mut(),
                                    );
                                }
                            }
                            // The components run on to the end of the DSP buffer after the one
                            // in which the last voice ended, as on the decoded path
                            // (tests/projects/audioreverb).
                            if had_voices
                                && source.main.is_none()
                                && source.one_shots.is_empty()
                                && !source.chain.filters.is_empty()
                            {
                                source.chain_tail = Some(block_t0 + 2 * dsp_frames);
                            }
                            let frames = length / 2;
                            let mut queued = (pairs > 0).then(|| Lanes {
                                samples: &mut queue[..],
                                stride: length,
                                offset: 0,
                                channels: layout - 2,
                            });
                            let spat_post = has_spat
                                && flags & source_flags::SPATIALIZE_POST_EFFECTS != 0
                                && !bypass;
                            if has_spat && !spat_post && audible {
                                run_source_spatializer(
                                    source,
                                    &mut input,
                                    queued.as_mut(),
                                    dsp_frames_usize,
                                    layout,
                                    false,
                                    eff_listener_matrix,
                                    s.panning,
                                    block_t0,
                                    dsp_state_flags,
                                );
                            }
                            // Bypass keeps the voice on its dry route and supplies silence to
                            // the separate script return. A clipless script remains a generator.
                            // Unity 6000.0.71f1, tests/projects/audiodistortion scripted controls.
                            if separate_return {
                                source.begin_bypass(&mut input);
                                source.bypass_lanes(queued.as_mut(), frames, true);
                            }
                            // The Inspector order is the processing order: components above
                            // the scripts, the scripts, then the components below them. With
                            // inactive components, scripts run (on silence) only below them.
                            // A last component that stays active runs on what reaches it: the
                            // scripts' output when it is their only follower, else silence.
                            let after = source
                                .chain
                                .filters
                                .iter()
                                .filter(|f| f.stage == filter_stage::AFTER_SCRIPTS);
                            let after_count = after.count();
                            let below_inactive =
                                inactive && after_count > 0 && !(last_active && after_count == 1);
                            if !inactive {
                                let bypass = bypass && !separate_return;
                                let stage = Some(filter_stage::BEFORE_SCRIPTS);
                                source.process_components(
                                    &mut input,
                                    queued.as_mut(),
                                    stage,
                                    bypass,
                                    false,
                                );
                            }
                            if filter && let Some(cb) = callback.filter(|_| !below_inactive) {
                                call_in_layout(
                                    cb,
                                    callback::SOURCE_FILTER,
                                    handle,
                                    &mut input,
                                    queued.as_mut(),
                                    layout,
                                    &mut source.layout_scratch,
                                );
                            }
                            let stage = Some(filter_stage::AFTER_SCRIPTS);
                            if !inactive {
                                let bypass = bypass && !separate_return;
                                source.process_components(
                                    &mut input,
                                    queued.as_mut(),
                                    stage,
                                    bypass,
                                    false,
                                );
                            } else if last_active && after_count > 0 {
                                if after_count > 1 {
                                    input.fill(0.0);
                                    if let Some(queued) = queued.as_mut() {
                                        queued.samples.fill(0.0);
                                    }
                                }
                                source.process_components(
                                    &mut input,
                                    queued.as_mut(),
                                    stage,
                                    false,
                                    true,
                                );
                            }
                            if separate_return {
                                source.end_bypass(&mut input);
                                source.bypass_lanes(queued.as_mut(), frames, false);
                            }
                            if has_spat && spat_post && audible {
                                run_source_spatializer(
                                    source,
                                    &mut input,
                                    queued.as_mut(),
                                    dsp_frames_usize,
                                    layout,
                                    true,
                                    eff_listener_matrix,
                                    s.panning,
                                    block_t0,
                                    dsp_state_flags,
                                );
                            }
                            source.filtered = input;
                            source.filtered_extra = queue;
                            source.filtered_offset = 0;
                        }
                        let count = (buffer.len() - written).min(length - source.filtered_offset);
                        buffer[written..written + count].copy_from_slice(
                            &source.filtered
                                [source.filtered_offset..source.filtered_offset + count],
                        );
                        if let Some(lanes) = lanes.as_mut() {
                            for pair in 0..pairs {
                                let from = pair * length + source.filtered_offset;
                                let to = pair * BLOCK * 2 + written;
                                lanes.samples[to..to + count]
                                    .copy_from_slice(&source.filtered_extra[from..from + count]);
                            }
                        }
                        source.filtered_offset += count;
                        written += count;
                    }
                    let ambi_live_now = source.ambisonic_dsp.is_some()
                        && source.main.as_ref().is_some_and(|v| {
                            clip_store
                                .read()
                                .unwrap_or_else(|e| e.into_inner())
                                .clips
                                .get(&v.clip)
                                .is_some_and(|c| c.ambisonic)
                        });
                    if !filter
                        && !has_spat
                        && !ambi_live_now
                        && source.filtered_offset >= source.filtered.len()
                    {
                        source.filtered.clear();
                        source.filtered_offset = 0;
                    }
                    if !filter
                        && decoded_start.is_none()
                        && flags & source_flags::COMPONENT_FILTER_TAIL != 0
                        && let Some(end) = source.chain_tail
                        && source.main.is_none()
                        && source.one_shots.is_empty()
                        && source.filtered_offset >= source.filtered.len()
                        && t0 + n as u64 >= end
                    {
                        source.reset_chains();
                        source.chain_tail = None;
                        source.filtered.clear();
                        source.filtered_offset = 0;
                    }
                } else if source.filter_paused
                    && let Some(end) = &mut source.chain_tail
                {
                    *end = end.saturating_add(n as u64);
                }
            } else {
                decoded_start = Some(0);
            }
            if let Some(start) = decoded_start {
                let rem_n = n - start;
                let rem_t0 = t0 + start as u64;
                let rem_buf = &mut buffer[start * 2..n * 2];
                let mut rem_lanes = lanes.as_mut().map(|l| l.advanced(start));
                let rem_voices_running = source
                    .main
                    .as_ref()
                    .is_some_and(|v| v.submitted && !v.paused)
                    || source.one_shots.iter().any(|v| v.submitted && !v.paused);
                let rem_tail = !(source.main.is_some() || !source.one_shots.is_empty())
                    && source.chain_tail.is_some_and(|end| rem_t0 < end);
                let mut zone_send = ZoneSend {
                    return_id: zone_id,
                    samples: &mut zone_input[(dst_offset + start) * 2..(dst_offset + n) * 2],
                    extra: (*surround_effects && pairs > 0).then(|| Lanes {
                        samples: zone_extra,
                        stride: dst_stride,
                        offset: (dst_offset + start) * 2,
                        channels: layout - 2,
                    }),
                    gain: source.params.reverb_zone_mix,
                    buffer_size: dsp_frames,
                };
                let measured_send = zone_on && flags & source_flags::ZONE_VOICE_SEND != 0;
                let finished_at = render_source_voices(
                    source,
                    clip_store,
                    rem_buf,
                    rem_n,
                    rem_t0,
                    pitch,
                    out_rate,
                    gains,
                    looping,
                    audible,
                    stream_completion,
                    callback,
                    measured_send.then_some(&mut zone_send),
                    rem_lanes.as_mut(),
                );
                if rem_voices_running
                    && source.main.is_none()
                    && source.one_shots.is_empty()
                    && !source.chain.filters.is_empty()
                {
                    let frontier = if flags & source_flags::COMPONENT_FILTER_TAIL != 0 {
                        // Device periods may straddle a DSP boundary. Round the last voice's
                        // actual ending sample, not the end of the containing render chunk.
                        finished_at.unwrap_or(rem_t0).div_ceil(dsp_frames) * dsp_frames
                    } else {
                        source.completion_frontier
                    };
                    source.chain_tail = Some(frontier + dsp_frames);
                }
                // Unbound's choice (unmeasured): components see the source's voices after its
                // volume, mute and panning, the signal OnAudioFilterRead receives here.
                if rem_voices_running || rem_tail {
                    if !separate_return {
                        source.process_components(rem_buf, rem_lanes.as_mut(), None, bypass, false);
                    } else if !inactive || last_active {
                        source.run_bypassed_components(
                            rem_buf,
                            rem_lanes.as_mut(),
                            None,
                            last_active,
                        );
                    }
                }
                if let Some(end) = source.chain_tail.filter(|_| rem_tail) {
                    let keep = (end.saturating_sub(rem_t0) as usize).min(rem_n);
                    rem_buf[keep * 2..].fill(0.0);
                    if let Some(lanes) = rem_lanes.as_mut() {
                        for pair in 0..pairs {
                            lanes.pair(pair, rem_n)[keep * 2..].fill(0.0);
                        }
                    }
                    if flags & source_flags::COMPONENT_FILTER_TAIL != 0
                        && rem_t0 + rem_n as u64 >= end
                    {
                        source.reset_chains();
                        source.chain_tail = None;
                    }
                }
            }
            if let Some(ring) = &mut source.output {
                ring.push(buffer);
            }
            // Scripted sources and unmeasured releases retain their earlier send placement.
            // Decoded voices on the measured profile have already sent before components.
            let send = source.params.reverb_zone_mix;
            let send_frames = match decoded_start {
                None => n,
                Some(_) if flags & source_flags::ZONE_VOICE_SEND == 0 => n,
                Some(start) => start,
            };
            if zone_on && send > 0.0 && send_frames > 0 {
                let send_samples = send_frames * 2;
                let dst_base = dst_offset * 2;
                for (z, b) in zone_input[dst_base..dst_base + send_samples]
                    .iter_mut()
                    .zip(buffer[..send_samples].iter())
                {
                    *z += *b * send;
                }
                if *surround_effects && let Some(lanes) = lanes.as_mut() {
                    for pair in 0..pairs {
                        let target = &mut zone_extra[pair * dst_stride + dst_base
                            ..pair * dst_stride + dst_base + send_samples];
                        for (z, b) in target.iter_mut().zip(lanes.pair(pair, send_frames).iter()) {
                            *z += *b * send;
                        }
                    }
                }
            }
            if need_mix || filter {
                // The managed packet selects the release's listener-bypass rule. Mixer
                // routing joins the final mix and cannot skip the listener's shared chain.
                let bypass_listener =
                    listener_effects && flags & source_flags::BYPASS_LISTENER_EFFECTS != 0;
                let dst_base = dst_offset * 2;
                let dst_end = dst_base + n * 2;
                let unrouted = if bypass_listener {
                    &mut listener_bypass[dst_base..dst_end]
                } else {
                    &mut mix[dst_base..dst_end]
                };
                let mut node = group_nodes.get_mut(&source.params.group);
                listener_bypass_used |= bypass_listener && node.is_none();
                if let Some(lanes) = lanes.as_mut() {
                    for pair in 0..pairs {
                        let range = pair * dst_stride + dst_base..pair * dst_stride + dst_end;
                        let to = if let Some(node) = node.as_deref_mut() {
                            &mut node.lanes[pair].buffer[dst_base..dst_end]
                        } else if bypass_listener {
                            &mut listener_bypass_extra[range]
                        } else {
                            &mut mix_extra[range]
                        };
                        for (m, b) in to.iter_mut().zip(lanes.pair(pair, n).iter()) {
                            *m += *b;
                        }
                    }
                }
                let target = node.map_or(unrouted, |node| &mut node.buffer[dst_base..dst_end]);
                for (m, b) in target.iter_mut().zip(buffer.iter()) {
                    *m += *b;
                }
            }
        }
        listener_bypass_used
    }

    fn render_groups_range(&mut self, n: usize, t0: u64, into_dsp: bool, dst_stride: usize) {
        let config = self.config;
        let callback = self.callback;
        for &handle in &self.group_order {
            let root = self.group_nodes[&handle].spec.mixer;
            if self
                .group_nodes
                .get(&root)
                .is_some_and(|node| node.suspended)
                || (root != 0 && !self.activated_mixers.contains(&root))
            {
                // A suspended graph does not write registered group sinks. The caller retains
                // its previous block, while the device stream and listener receive silence.
                continue;
            }
            // Frames since the mixer started: its root renders last, so its count is still the
            // block's start. Sidechains stay silent through the mixer's first DSP block, also for
            // groups registered later (tests/projects/mixerduck late source cases).
            let mixer_start = self
                .group_nodes
                .get(&root)
                .map_or(self.group_nodes[&handle].rendered, |r| r.rendered);
            let muted = (config.buffer_size as usize).saturating_sub(mixer_start);
            let node = self.group_nodes.get_mut(&handle).unwrap();
            // The chain's kind/placement/bypass rule is cached when it is configured.
            if node.input_fade {
                let fade_start = if node.spec.input_fade_from_mixer {
                    mixer_start
                } else {
                    node.rendered
                };
                let lanes = node.lanes.iter_mut().map(|lane| &mut lane.buffer);
                for buffer in std::iter::once(&mut node.buffer).chain(lanes) {
                    for (frame, stereo) in buffer[..n * 2].chunks_exact_mut(2).enumerate() {
                        let age = fade_start + frame;
                        let gain = if node.spec.input_fade_from_mixer {
                            self.input_fade_curve.get(age).copied().unwrap_or(1.0)
                        } else {
                            (age as f32 / config.buffer_size.max(1) as f32).min(1.0)
                        };
                        for sample in stereo {
                            *sample *= gain;
                        }
                    }
                }
            }
            node.rendered += n;
            node.process_effects(
                n,
                &mut self.sidechains,
                &mut self.sidechain_lanes,
                muted,
                self.listener_matrix,
            );
            if node.spec.muted {
                node.buffer[..n * 2].fill(0.0);
                for lane in &mut node.lanes {
                    lane.buffer[..n * 2].fill(0.0);
                }
            }
            if root == handle {
                let window = config.buffer_size.max(1) as u64;
                let mut start = 0;
                while start < n {
                    let frame = t0 + start as u64;
                    let count = (n - start).min((window - frame % window) as usize);
                    for &sample in &node.buffer[start * 2..(start + count) * 2] {
                        node.energy += sample as f64 * sample as f64;
                    }
                    // Every channel of the layout counts (unmeasured beyond stereo).
                    for lane in &node.lanes {
                        for &sample in &lane.buffer[start * 2..(start + count) * 2] {
                            node.energy += sample as f64 * sample as f64;
                        }
                    }
                    let end = frame + count as u64;
                    if end % window == 0 {
                        // The front pair's two lanes, else every layout channel.
                        let channels = if node.lanes.is_empty() {
                            2
                        } else {
                            config.output_channels() as u64
                        };
                        if node.energy / (window * channels) as f64
                            >= (node.spec.suspend_threshold as f64).powi(2)
                        {
                            node.last_active = end - window;
                        }
                        node.energy = 0.0;
                    }
                    start += count;
                }
            }
            if node.spec.observe
                && let Some(cb) = callback
            {
                invoke_callback(
                    cb,
                    callback::GROUP_OUTPUT,
                    handle,
                    node.buffer.as_mut_ptr(),
                    n as i32,
                    2,
                    0,
                );
            }
            let parent = node.spec.parent;
            if let Some(sink) = self.capture_sinks.get_mut(&handle) {
                // The sink holds the output layout's channels, as the device stream does.
                let channels = config.output_channels();
                let mono = config.speaker_mode == speaker_mode::MONO;
                for frame in 0..n {
                    let (l, r) = (node.buffer[frame * 2], node.buffer[frame * 2 + 1]);
                    if channels == 1 || mono {
                        sink.samples.push((l + r) * 0.5);
                        continue;
                    }
                    sink.samples.extend_from_slice(&[l, r]);
                    for channel in 0..channels - 2 {
                        sink.samples.push(
                            node.lanes
                                .get(channel / 2)
                                .map_or(0.0, |lane| lane.buffer[frame * 2 + channel % 2]),
                        );
                    }
                }
                if sink.request.exclude_from_mix {
                    continue;
                }
            }
            // Remove the buffer temporarily to borrow the parent without copying or allocating.
            let buffer = std::mem::take(&mut node.buffer);
            let lanes = std::mem::take(&mut node.lanes);
            let mut parent_node = self.group_nodes.get_mut(&parent);
            let mix_dst = if into_dsp {
                &mut self.dsp_mix
            } else {
                &mut self.mix
            };
            let mix_extra_dst = if into_dsp {
                &mut self.dsp_mix_extra
            } else {
                &mut self.mix_extra
            };
            for (pair, lane) in lanes.iter().enumerate() {
                let to = match parent_node.as_deref_mut() {
                    Some(parent) => &mut parent.lanes[pair].buffer[..n * 2],
                    None => &mut mix_extra_dst[pair * dst_stride..pair * dst_stride + n * 2],
                };
                for (m, b) in to.iter_mut().zip(lane.buffer.iter()) {
                    *m += *b;
                }
            }
            let target =
                parent_node.map_or(&mut mix_dst[..n * 2], |node| &mut node.buffer[..n * 2]);
            for (m, b) in target.iter_mut().zip(buffer.iter()) {
                *m += *b;
            }
            let node = self.group_nodes.get_mut(&handle).unwrap();
            node.buffer = buffer;
            node.lanes = lanes;
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn render_listener_block(
        &mut self,
        n: usize,
        pairs: usize,
        has_listener: bool,
        listener_components: bool,
        script_active: bool,
        measured_script_route: bool,
        measured_listener_pipeline: bool,
        zone_on: bool,
        listener_bypass_used: bool,
    ) -> DeferredListenerReturn {
        let config = self.config;
        let callback = self.callback;
        // The measured return joins after listener components and scripts (audiopitch listener-scripts).
        // Other profiles retain the previous placement until their graph is measured.
        let zone_after_listener = self.zone.as_ref().is_some_and(|zone| zone.measured_startup);
        if zone_on && !zone_after_listener {
            self.add_zone_return(n, pairs);
        }
        if listener_components && !measured_listener_pipeline {
            if has_listener {
                let mut lanes = Lanes {
                    samples: &mut self.mix_extra,
                    stride: BLOCK * 2,
                    offset: 0,
                    channels: self.config.output_channels().saturating_sub(2),
                };
                self.listener_chain.process_layout(
                    &mut self.listener_lanes,
                    &mut self.mix[..n * 2],
                    (pairs > 0).then_some(&mut lanes),
                    None,
                    false,
                    false,
                );
            }
        }
        if listener_components && !measured_script_route {
            sum_listener_return(
                &mut self.mix,
                &mut self.mix_extra,
                &self.listener_bypass,
                &self.listener_bypass_extra,
                n,
                pairs,
            );
        }
        if self.listener_filter
            && !self.capture_listener_batch
            && has_listener
            && let Some(cb) = callback
        {
            if measured_listener_pipeline {
                self.live_listener_pipeline(n);
            } else {
                let mut extra = (pairs > 0).then(|| Lanes {
                    samples: &mut self.mix_extra[..],
                    stride: BLOCK * 2,
                    offset: 0,
                    channels: config.output_channels() - 2,
                });
                call_in_layout(
                    cb,
                    callback::LISTENER_FILTER,
                    self.listener_plan,
                    &mut self.mix[..n * 2],
                    extra.as_mut(),
                    config.output_channels(),
                    &mut self.listener_layout,
                );
            }
        }
        let deferred = DeferredListenerReturn {
            bypass: measured_script_route && listener_bypass_used && self.capture_listener_batch,
            zone: zone_on && zone_after_listener && script_active && self.capture_listener_batch,
        };
        if measured_script_route && listener_bypass_used && !deferred.bypass {
            sum_listener_return(
                &mut self.mix,
                &mut self.mix_extra,
                &self.listener_bypass,
                &self.listener_bypass_extra,
                n,
                pairs,
            );
        }
        if zone_on && zone_after_listener {
            if deferred.zone {
                self.process_zone_return(n, pairs);
            } else {
                self.add_zone_return(n, pairs);
            }
        }
        if !self.capture_listener_batch {
            self.listener_output.push(&self.mix[..n * 2]);
        }
        deferred
    }
}

impl StreamState {
    /// Reads ahead until cumulative frame `upto` is buffered.
    fn ensure(
        &mut self,
        upto: u64,
        clip: &Clip,
        handle: u64,
        looping: bool,
        callback: Option<Callback>,
    ) {
        let channels = clip.channels.max(1);
        while self.base + (self.buffer.len() / channels) as u64 <= upto {
            if self.cursor >= clip.frames {
                if looping {
                    self.cursor = 0;
                    if let Some(cb) = callback {
                        invoke_callback(
                            cb,
                            callback::PCM_SET_POSITION,
                            handle,
                            std::ptr::null_mut(),
                            0,
                            0,
                            0,
                        );
                    }
                } else {
                    let len = self.buffer.len();
                    self.buffer.resize(len + STREAM_CHUNK * channels, 0.0);
                    continue;
                }
            }
            let chunk = STREAM_CHUNK.min(clip.frames - self.cursor).max(1);
            let len = self.buffer.len();
            self.buffer.resize(len + chunk * channels, 0.0);
            if let Some(provider) = &clip.provider {
                (provider.0)(&mut self.buffer[len..]);
            } else if let Some(cb) = callback {
                invoke_callback(
                    cb,
                    callback::PCM_READ,
                    handle,
                    self.buffer[len..].as_mut_ptr(),
                    chunk as i32,
                    channels as i32,
                    self.cursor as i64,
                );
            }
            self.cursor += chunk;
        }
    }

    /// The first `channels` (at most eight) samples of buffered frame `i`; zero outside it.
    fn frames(&self, i: u64, channels: usize) -> [f32; MAX_INPUT_CHANNELS] {
        let mut frame = [0.0; MAX_INPUT_CHANNELS];
        if let Some(rel) = i.checked_sub(self.base) {
            let at = rel as usize * channels;
            if let Some(samples) = self.buffer.get(at..at + channels) {
                frame[..channels].copy_from_slice(samples);
            }
        }
        frame
    }

    fn frame(&self, i: u64, channels: usize) -> (f32, f32) {
        let Some(rel) = i.checked_sub(self.base) else {
            return (0.0, 0.0);
        };
        let at = rel as usize * channels;
        match self.buffer.get(at..at + channels) {
            Some(s) if channels == 1 => (s[0], s[0]),
            Some(s) => (s[0], s[1]),
            None => (0.0, 0.0),
        }
    }

    fn trim(&mut self, position: f64, channels: usize) {
        let keep_from = position.floor().max(0.0) as u64;
        if keep_from > self.base + STREAM_CHUNK as u64 * 2 {
            let drop = (keep_from - self.base) as usize;
            self.buffer
                .drain(..(drop * channels).min(self.buffer.len()));
            self.base += drop as u64;
        }
    }
}

#[derive(Clone, Copy)]
struct PlaybackPitch {
    source: f32,
    group: f32,
    doppler: f32,
}

impl PlaybackPitch {
    fn for_clip(self, clip: &Clip, stream_completion: bool) -> Self {
        if stream_completion && clip.disallows_negative_pitch && self.source < 0.0 {
            Self {
                source: 0.0,
                ..self
            }
        } else {
            self
        }
    }

    fn step(self, clip_rate: u32, output_rate: u32, measured: bool, resampling: bool) -> f64 {
        if measured {
            // Decoded playback uses a single-precision frequency, limited to 1 MHz,
            // before accumulating phase in f64 (audiodistortion rate/extreme controls).
            const MAX_DECODED_FREQUENCY: f32 = 1_000_000.0;
            let frequency = clip_rate as f32 * self.source * self.doppler * self.group;
            (frequency.clamp(-MAX_DECODED_FREQUENCY, MAX_DECODED_FREQUENCY) / output_rate as f32)
                as f64
        } else {
            let pitch = self.source as f64 * self.group as f64 * self.doppler as f64;
            if resampling {
                pitch * (clip_rate as f32 / output_rate as f32) as f64
            } else {
                pitch * clip_rate as f64 / output_rate as f64
            }
        }
    }
}

#[derive(Debug, Default)]
struct ZoneSendState {
    until: u64,
    next_at: u64,
    next_position: f64,
    end_at: u64,
    looping: bool,
    step: f64,
    include: bool,
    gain: Option<ParameterRamp>,
    return_id: Option<u64>,
}

impl ZoneSendState {
    fn connection_gain(&mut self, gain: f32, return_id: u64, already_playing: bool) -> f32 {
        if self.return_id != Some(return_id) {
            self.return_id = Some(return_id);
            self.gain = Some(ParameterRamp::new(if already_playing { 0.0 } else { gain }));
        }
        self.gain
            .as_mut()
            .expect("prepared zone connection")
            .next(gain, VOICE_GAIN_RAMP_FRAMES)
    }
}

/// Reused zone input receives each decoded voice before source components.
struct ZoneSend<'a> {
    return_id: u64,
    samples: &'a mut [f32],
    extra: Option<Lanes<'a>>,
    gain: f32,
    buffer_size: u64,
}

/// A naturally completing voice omits its entire last DSP buffer from the zone send.
/// Predict with the same additions as playback, including partial device periods, so a
/// fractional cursor near an endpoint cannot select a different buffer.
fn voice_finishes_before(
    voice: &Voice,
    clip: &Clip,
    step: f64,
    start: u64,
    end: u64,
    looping: bool,
) -> bool {
    if looping && voice.end_at >= end {
        return false;
    }
    let mut position = voice.position;
    let origin = voice
        .stream
        .as_ref()
        .map_or(0.0, |stream| stream.origin as f64);
    for dsp in start..end {
        if dsp < voice.start_at {
            continue;
        }
        if dsp >= voice.end_at {
            return true;
        }
        position += if voice.stream.is_some() {
            step.abs()
        } else {
            step
        };
        if !looping && (position + origin >= clip.frames as f64 || position < 0.0) {
            return true;
        }
    }
    false
}

/// Runs a source's native spatializer DSP in-place across all `layout` channels (`front` and
/// optional `extra` lanes), updating `UnityAudioSpatializerData`. When `spat_post` is true
/// (`spatializePostEffects` active), distance attenuation (`spatializer_post_attn`) is applied
/// between source effects and the spatializer input, matching the Unity 6000.0.71f1 Editor
/// (`tests/projects/audionativedsp` `layout.*.spat_post_fx`).
#[allow(clippy::too_many_arguments)]
fn run_source_spatializer(
    source: &mut Source,
    front: &mut [f32],
    mut extra: Option<&mut Lanes<'_>>,
    frames: usize,
    layout: usize,
    spat_post: bool,
    listener_matrix: [f32; 16],
    panning: spatial::Panning,
    block_t0: u64,
    dsp_state_flags: u32,
) {
    let Some(spat_dsp) = source.spatializer_dsp.as_mut() else {
        return;
    };
    let ch = layout.max(1);
    let len = frames * ch;
    if source.plugin_in.len() < len {
        source.plugin_in.resize(len, 0.0);
    }
    if source.plugin_out.len() < len {
        source.plugin_out.resize(len, 0.0);
    }
    let pre_scale = if spat_post {
        source.spatializer_post_attn
    } else {
        1.0
    };
    if ch == 1 {
        for f in 0..frames {
            source.plugin_in[f] = (front[f * 2] + front[f * 2 + 1]) * 0.5 * pre_scale;
        }
    } else if ch == 2 {
        if pre_scale == 1.0 {
            source.plugin_in[..len].copy_from_slice(&front[..len]);
        } else {
            for (dst, &src) in source.plugin_in[..len].iter_mut().zip(&front[..len]) {
                *dst = src * pre_scale;
            }
        }
    } else {
        let extra_view = extra.as_deref().map(|l| l.view());
        for f in 0..frames {
            let base = f * ch;
            source.plugin_in[base] = front[f * 2] * pre_scale;
            source.plugin_in[base + 1] = front[f * 2 + 1] * pre_scale;
            for c in 2..ch {
                source.plugin_in[base + c] =
                    extra_view.map_or(0.0, |e| e.get(c - 2, f)) * pre_scale;
            }
        }
    }
    source.plugin_out[..len].fill(0.0);
    if let Some(data) = spat_dsp.spatializer_data_mut() {
        data.listenermatrix = listener_matrix;
        data.sourcematrix = source.params.source_matrix;
        data.spatialblend = panning.blend;
        data.reverbzonemix = source.params.reverb_zone_mix;
        data.spread = panning.spread;
        data.stereopan = source.params.pan_stereo;
        data.min_distance = source.params.min_distance;
        data.max_distance = source.params.max_distance;
    }
    // Matches Unity 6000.0.71f1 (`tests/projects/audionativedsp` `layout.*.spat_fixed2ch`):
    // `UnityAudioEffectDefinition::channels` is ignored and the plugin receives the full output
    // speaker layout channel count.
    if spat_dsp.process(
        &mut source.plugin_in[..len],
        &mut source.plugin_out[..len],
        frames as u32,
        ch as i32,
        ch as i32,
        block_t0,
        dsp_state_flags,
    ) {
        if ch == 1 {
            for f in 0..frames {
                let v = source.plugin_out[f];
                front[f * 2] = v;
                front[f * 2 + 1] = v;
            }
        } else if ch == 2 {
            front[..len].copy_from_slice(&source.plugin_out[..len]);
        } else {
            for f in 0..frames {
                let base = f * ch;
                front[f * 2] = source.plugin_out[base];
                front[f * 2 + 1] = source.plugin_out[base + 1];
                if let Some(lanes) = extra.as_deref_mut() {
                    for c in 2..ch {
                        lanes.set(c - 2, f, source.plugin_out[base + c]);
                    }
                }
            }
        }
    }
}

/// Clones stream-clip metadata (zero heap allocations) so the [`ClipStore`] read lock can be
/// dropped before any `PCM_READ` / `PCM_SET_POSITION` callback runs.
fn stream_clip_snapshot(clip: &Clip) -> Clip {
    Clip {
        channels: clip.channels,
        rate: clip.rate,
        frames: clip.frames,
        samples: Vec::new(),
        stream: clip.stream,
        ambisonic: clip.ambisonic,
        disallows_negative_pitch: clip.disallows_negative_pitch,
        provider: clip.provider.clone(),
    }
}

#[allow(clippy::too_many_arguments)]
fn render_ambisonic_voice_locked(
    voice: &mut Voice,
    clip_store: &RwLock<ClipStore>,
    n: usize,
    t0: u64,
    pitch: PlaybackPitch,
    stream_completion: bool,
    out_rate: u32,
    looping: bool,
    measured_resampling: bool,
    measured_matrix: bool,
    out: Option<&mut [f32]>,
    callback: Option<Callback>,
) -> Option<u64> {
    if voice.stream.is_some() {
        let clip = {
            let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
            store.clips.get(&voice.clip).map(stream_clip_snapshot)
        };
        let clip = clip.as_ref()?;
        return render_ambisonic_voice(
            voice,
            clip,
            None,
            n,
            t0,
            pitch.for_clip(clip, stream_completion),
            out_rate,
            looping,
            measured_resampling,
            measured_matrix,
            out,
            callback,
        );
    }
    let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
    let clip = store.clips.get(&voice.clip)?;
    render_ambisonic_voice(
        voice,
        clip,
        store.clip_pcm16.get(&voice.clip).map(Vec::as_slice),
        n,
        t0,
        pitch.for_clip(clip, stream_completion),
        out_rate,
        looping,
        measured_resampling,
        measured_matrix,
        out,
        callback,
    )
}

/// Steps an ambisonic clip voice and writes raw interleaved multi-channel samples at unity gain
/// directly into `out` (length `n * clip.channels`).
#[allow(clippy::too_many_arguments)]
fn render_ambisonic_voice(
    voice: &mut Voice,
    clip: &Clip,
    pcm16: Option<&[i16]>,
    n: usize,
    t0: u64,
    pitch: PlaybackPitch,
    out_rate: u32,
    looping: bool,
    measured_resampling: bool,
    measured_matrix: bool,
    mut out: Option<&mut [f32]>,
    callback: Option<Callback>,
) -> Option<u64> {
    if voice.paused || !voice.submitted {
        return None;
    }
    if clip.frames == 0 {
        return Some(t0);
    }
    let ch = clip.channels.min(MAX_INPUT_CHANNELS);
    let step = pitch.step(
        clip.rate,
        out_rate,
        measured_matrix && voice.stream.is_none(),
        measured_resampling && voice.stream.is_none(),
    );
    for f in 0..n {
        let dsp = t0 + f as u64;
        if dsp < voice.start_at {
            continue;
        }
        if dsp >= voice.end_at {
            return Some(dsp);
        }
        if let Some(out) = out.as_deref_mut() {
            let input = voice_frame(
                voice,
                clip,
                pcm16,
                ch,
                looping,
                measured_matrix,
                measured_resampling,
                callback,
            );
            let base = f * ch;
            for c in 0..ch {
                out[base + c] += input[c] * voice.volume_scale;
            }
        }
        voice.rendered = true;
        if advance_voice(voice, clip, step, looping) {
            return Some(dsp + 1);
        }
    }
    None
}

/// A voice's input frame at its position: `inputs` channels when wider than stereo, else the
/// stereo pair (a stream's pair as its reader folds it).
#[allow(clippy::too_many_arguments)]
fn voice_frame(
    voice: &mut Voice,
    clip: &Clip,
    pcm16: Option<&[i16]>,
    inputs: usize,
    looping: bool,
    measured_matrix: bool,
    measured_resampling: bool,
    callback: Option<Callback>,
) -> [f32; MAX_INPUT_CHANNELS] {
    if let Some(stream) = &mut voice.stream {
        let i = voice.position.floor();
        let frac = (voice.position - i) as f32;
        let i = i as u64;
        stream.ensure(i + 1, clip, voice.clip, looping, callback);
        let mut input = [0.0; MAX_INPUT_CHANNELS];
        if inputs > 2 {
            let (first, next) = (stream.frames(i, inputs), stream.frames(i + 1, inputs));
            for (value, (a, b)) in input.iter_mut().zip(first.iter().zip(&next)) {
                *value = a + (b - a) * frac;
            }
        } else {
            let (l0, r0) = stream.frame(i, clip.channels);
            let (l1, r1) = stream.frame(i + 1, clip.channels);
            input[0] = l0 + (l1 - l0) * frac;
            input[1] = r0 + (r1 - r0) * frac;
        }
        input
    } else if inputs > 2 {
        decoded_voice_frame::<MAX_INPUT_CHANNELS>(
            clip,
            pcm16,
            voice.position,
            looping,
            measured_matrix,
            measured_resampling,
        )
    } else {
        let [left, right] = decoded_voice_frame::<2>(
            clip,
            pcm16,
            voice.position,
            looping,
            measured_matrix,
            measured_resampling,
        );
        let mut input = [0.0; MAX_INPUT_CHANNELS];
        input[0] = left;
        input[1] = right;
        input
    }
}

/// Moves a voice one output frame on; true when a non-looping voice reached its clip's end.
fn advance_voice(voice: &mut Voice, clip: &Clip, step: f64, looping: bool) -> bool {
    let frames = clip.frames as f64;
    if let Some(stream) = &mut voice.stream {
        voice.position += step.abs();
        stream.trim(voice.position, clip.channels);
        // A non-looping stream ends at the end of the clip.
        !looping && voice.position + stream.origin as f64 >= frames
    } else {
        voice.position += step;
        if voice.position >= frames || voice.position < 0.0 {
            if !looping {
                return true;
            }
            voice.position = voice.position.rem_euclid(frames);
        }
        false
    }
}

/// The gain matrix, its entry count and input width a voice of `clip` mixes with, or None for
/// an input the mode refuses.
fn voice_target(gains: &VoiceGains, clip: Option<&Clip>) -> Option<(Matrix, usize, usize)> {
    if gains.input_mode.rejects(clip) {
        // Admission and live parameter updates report this on the control thread.
        // Never render an unsupported six-input voice through the two-input path.
        None
    } else if let Some(width) = clip
        .map(|clip| clip.channels)
        .filter(|width| *width > 2 && gains.input_mode == InputMode::Measured)
    {
        let (matrix, entries) = gains.inputs.matrix(width);
        Some((matrix, entries, width))
    } else {
        Some((
            gains.matrix(clip.map_or(2, |c| c.channels)),
            gains.entries,
            2,
        ))
    }
}

#[allow(clippy::too_many_arguments)]
fn render_voice_locked(
    voice: &mut Voice,
    clip_store: &RwLock<ClipStore>,
    n: usize,
    t0: u64,
    pitch: PlaybackPitch,
    out_rate: u32,
    target: Matrix,
    entries: usize,
    inputs: usize,
    looping: bool,
    measured_resampling: bool,
    measured_matrix: bool,
    stream_completion: bool,
    out: Option<&mut [f32]>,
    callback: Option<Callback>,
    zone_send: Option<&mut ZoneSend<'_>>,
    extra: Option<&mut Lanes<'_>>,
) -> Option<u64> {
    if voice.stream.is_some() {
        let clip = {
            let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
            store.clips.get(&voice.clip).map(stream_clip_snapshot)
        };
        return render_voice(
            voice,
            clip.as_ref(),
            None,
            n,
            t0,
            pitch,
            out_rate,
            target,
            entries,
            inputs,
            looping,
            measured_resampling,
            measured_matrix,
            stream_completion,
            out,
            callback,
            zone_send,
            extra,
        );
    }
    let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
    render_voice(
        voice,
        store.clips.get(&voice.clip),
        store.clip_pcm16.get(&voice.clip).map(Vec::as_slice),
        n,
        t0,
        pitch,
        out_rate,
        target,
        entries,
        inputs,
        looping,
        measured_resampling,
        measured_matrix,
        stream_completion,
        out,
        callback,
        zone_send,
        extra,
    )
}

/// Mixes and advances a source's one-shot voices; returns the latest frame one ended at.
#[allow(clippy::too_many_arguments)]
fn render_one_shot_voices(
    source: &mut Source,
    clip_store: &RwLock<ClipStore>,
    out: &mut [f32],
    n: usize,
    t0: u64,
    pitch: PlaybackPitch,
    rate: u32,
    gains: VoiceGains,
    audible: bool,
    stream_completion: bool,
    callback: Option<Callback>,
    mut zone_send: Option<&mut ZoneSend<'_>>,
    mut extra: Option<&mut Lanes<'_>>,
) -> Option<u64> {
    let mut finished_at: Option<u64> = None;
    let measured_resampling = source.params.has(source_flags::DECODED_RESAMPLING);
    let measured_matrix = source.params.has(source_flags::SPATIAL_STEREO);
    source.one_shots.retain_mut(|voice| {
        let target_info = {
            let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
            voice_target(&gains, store.clips.get(&voice.clip))
        };
        let Some((target, entries, inputs)) = target_info else {
            source.input_rejected = true;
            if voice.stream_token != 0 {
                source.completed_shots.push(CompletedVoice {
                    end: 0,
                    stream_token: voice.stream_token,
                    stream_released: false,
                    rejected: true,
                });
            }
            return false;
        };
        let finished = render_voice_locked(
            voice,
            clip_store,
            n,
            t0,
            pitch,
            rate,
            target,
            entries,
            inputs,
            false,
            measured_resampling,
            measured_matrix,
            stream_completion,
            audible.then_some(&mut *out),
            callback,
            zone_send.as_deref_mut(),
            extra.as_deref_mut().filter(|_| audible),
        );
        if let Some(end) = finished {
            finished_at = Some(finished_at.map_or(end, |previous| previous.max(end)));
            if source.component_playback {
                source.completed_shots.push(CompletedVoice {
                    end: source.completion_frontier,
                    stream_token: voice.stream_token,
                    stream_released: false,
                    rejected: false,
                });
            }
        }
        finished.is_none()
    });
    finished_at
}

/// Advance decoded voices and accumulate their PCM without invoking the source filter.
#[allow(clippy::too_many_arguments)]
fn render_source_voices(
    source: &mut Source,
    clip_store: &RwLock<ClipStore>,
    out: &mut [f32],
    n: usize,
    t0: u64,
    pitch: PlaybackPitch,
    rate: u32,
    gains: VoiceGains,
    looping: bool,
    audible: bool,
    stream_completion: bool,
    callback: Option<Callback>,
    mut zone_send: Option<&mut ZoneSend<'_>>,
    mut extra: Option<&mut Lanes<'_>>,
) -> Option<u64> {
    let mut finished_at: Option<u64> = None;
    let measured_resampling = source.params.has(source_flags::DECODED_RESAMPLING);
    let measured_matrix = source.params.has(source_flags::SPATIAL_STEREO);
    let main_target = source.main.as_ref().and_then(|voice| {
        let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
        voice_target(&gains, store.clips.get(&voice.clip))
    });
    if source.main.is_some() && main_target.is_none() {
        let rejected_token = source.main.take().map_or(0, |v| v.stream_token);
        source.pending_position = 0.0;
        source.saved_seek_position = 0.0;
        source.completed_main = (rejected_token != 0).then_some(CompletedVoice {
            end: 0,
            stream_token: rejected_token,
            stream_released: false,
            rejected: true,
        });
        source.input_rejected = true;
    }
    if let Some(main) = &mut source.main
        && main.clip != 0
        && let Some((target, entries, inputs)) = main_target
    {
        if let Some(end) = render_voice_locked(
            main,
            clip_store,
            n,
            t0,
            pitch,
            rate,
            target,
            entries,
            inputs,
            looping,
            measured_resampling,
            measured_matrix,
            stream_completion,
            audible.then_some(&mut *out),
            callback,
            zone_send.as_deref_mut(),
            extra.as_deref_mut().filter(|_| audible),
        ) {
            finished_at = Some(end);
            let end_position = if stream_completion {
                let store = clip_store.read().unwrap_or_else(|e| e.into_inner());
                main.completion_position(store.clips.get(&main.clip))
            } else {
                main.position
            };
            source.pending_position = if source.component_playback {
                end_position
            } else {
                0.0
            };
            if source.component_playback {
                source.completed_main = Some(CompletedVoice {
                    end: source.completion_frontier,
                    stream_token: main.stream_token,
                    stream_released: false,
                    rejected: false,
                });
            }
            source.main = None;
        }
    }
    let shots_end = render_one_shot_voices(
        source,
        clip_store,
        out,
        n,
        t0,
        pitch,
        rate,
        gains,
        audible,
        stream_completion,
        callback,
        zone_send,
        extra,
    );
    finished_at.max(shots_end)
}

/// Writes the stereo graph's frames into interleaved frames of `out.len() / (stereo.len() / 2)`
/// channels: the front pair, then silent channels; a mono output (or a one-channel buffer)
/// takes the average of the pair. Unity 6000.0.71f1 leaves every other channel silent for
/// stereo clips in Quad, Surround, 5.1 and 7.1 (tests/projects/audiopitch layout controls).
fn spread(stereo: &[f32], extra: Option<Extra<'_>>, out: &mut [f32], mono: bool) {
    let frames = stereo.len() / 2;
    if frames == 0 {
        return;
    }
    let channels = out.len() / frames;
    for (f, (pair, frame)) in stereo
        .chunks_exact(2)
        .zip(out.chunks_exact_mut(channels))
        .enumerate()
    {
        let (l, r) = (pair[0], pair[1]);
        if channels == 1 || mono {
            let m = (l + r) * 0.5;
            frame.fill(0.0);
            frame[0] = m;
            if channels > 1 {
                frame[1] = m;
            }
        } else {
            frame[0] = l;
            frame[1] = r;
            for (c, value) in frame.iter_mut().enumerate().skip(2) {
                *value = extra.map_or(0.0, |e| e.get(c - 2, f));
            }
        }
    }
}

/// Extra channel pairs beside a stereo block, read-only: pair `k`'s frames start at
/// `k * stride` (see [`Lanes`]).
#[derive(Clone, Copy)]
struct Extra<'a> {
    samples: &'a [f32],
    stride: usize,
    /// The layout's channels beyond the front pair: wider outputs get silence.
    channels: usize,
}

impl Extra<'_> {
    fn get(&self, channel: usize, frame: usize) -> f32 {
        if channel >= self.channels {
            return 0.0;
        }
        self.samples[(channel / 2) * self.stride + frame * 2 + channel % 2]
    }
}
/// The most channels of any output layout (`Mode7point1`).
pub(crate) const MAX_OUTPUT_CHANNELS: usize = 8;
/// Pairs of channels beyond the front pair in the widest layout.
pub(crate) const MAX_EXTRA_PAIRS: usize = (MAX_OUTPUT_CHANNELS - 1) / 2;

/// The output channels beyond the front pair, as stereo pairs in layout order: channel
/// `2 + 2k` and `3 + 2k` interleaved in pair `k`, whose frames start at `k * stride + offset`.
/// The graph carries them beside the front pair through every stage.
struct Lanes<'a> {
    samples: &'a mut [f32],
    stride: usize,
    offset: usize,
    /// The layout's channels beyond the front pair (pairs may hold one unused slot).
    channels: usize,
}

impl Lanes<'_> {
    fn pairs(&mut self, frames: usize) -> [&mut [f32]; MAX_EXTRA_PAIRS] {
        let mut pairs = self.samples.chunks_mut(self.stride);
        let offset = self.offset;
        std::array::from_fn(|_| {
            pairs
                .next()
                .map_or(&mut [][..], |pair| &mut pair[offset..offset + frames * 2])
        })
    }
    fn index(&self, channel: usize, frame: usize) -> usize {
        (channel / 2) * self.stride + self.offset + frame * 2 + channel % 2
    }
    /// Adds `value` to extra channel `channel` (layout channel `2 + channel`) at `frame`.
    fn add(&mut self, channel: usize, frame: usize, value: f32) {
        let i = self.index(channel, frame);
        self.samples[i] += value;
    }
    fn set(&mut self, channel: usize, frame: usize, value: f32) {
        let i = self.index(channel, frame);
        self.samples[i] = value;
    }
    fn view(&self) -> Extra<'_> {
        Extra {
            samples: &self.samples[self.offset..],
            stride: self.stride,
            channels: self.channels,
        }
    }
    /// The same lanes `frames` frames later.
    fn advanced(&mut self, frames: usize) -> Lanes<'_> {
        Lanes {
            samples: self.samples,
            stride: self.stride,
            offset: self.offset + frames * 2,
            channels: self.channels,
        }
    }
    /// Pair `pair`'s `frames` frames.
    fn pair(&mut self, pair: usize, frames: usize) -> &mut [f32] {
        let start = pair * self.stride + self.offset;
        &mut self.samples[start..start + frames * 2]
    }
}

/// The inverse of [`spread`]: frames of `layout.len() / (stereo.len() / 2)` channels back onto
/// the two graph lanes. A mono layout feeds both lanes; wider layouts keep the front pair (the
/// graph carries no other channel).
fn fold(layout: &[f32], stereo: &mut [f32], mut extra: Option<&mut Lanes<'_>>) {
    let frames = stereo.len() / 2;
    if frames == 0 {
        return;
    }
    let channels = layout.len() / frames;
    for (f, (frame, pair)) in layout
        .chunks_exact(channels)
        .zip(stereo.chunks_exact_mut(2))
        .enumerate()
    {
        pair[0] = frame[0];
        pair[1] = if channels == 1 { frame[0] } else { frame[1] };
        if let Some(lanes) = extra.as_deref_mut() {
            for (c, value) in frame.iter().enumerate().skip(2) {
                lanes.set(c - 2, f, *value);
            }
        }
    }
}

/// Calls an `OnAudioFilterRead` callback on stereo lanes with the output layout's `channels`,
/// as Unity 6000.0.71f1 does for source and listener scripts (tests/projects/audiopitch
/// `context_*_generator` and `context_*_listener`). `scratch` is sized once per layout.
fn call_in_layout(
    cb: Callback,
    kind: i32,
    handle: u64,
    stereo: &mut [f32],
    extra: Option<&mut Lanes<'_>>,
    channels: usize,
    scratch: &mut Vec<f32>,
) {
    call_in_layout_arg(cb, kind, handle, stereo, extra, channels, scratch, 0);
}

#[allow(clippy::too_many_arguments)]
fn call_in_layout_arg(
    cb: Callback,
    kind: i32,
    handle: u64,
    stereo: &mut [f32],
    mut extra: Option<&mut Lanes<'_>>,
    channels: usize,
    scratch: &mut Vec<f32>,
    arg: i64,
) {
    let frames = stereo.len() / 2;
    if channels == 2 {
        invoke_callback(cb, kind, handle, stereo.as_mut_ptr(), frames as i32, 2, arg);
        return;
    }
    scratch.resize(frames * channels, 0.0);
    spread(
        stereo,
        extra.as_deref().map(Lanes::view),
        scratch,
        channels == 1,
    );
    invoke_callback(
        cb,
        kind,
        handle,
        scratch.as_mut_ptr(),
        frames as i32,
        channels as i32,
        arg,
    );
    fold(scratch, stereo, extra.as_deref_mut());
}

fn listener_script_range(first: usize, end: usize) -> i64 {
    ((end as i64) << 32) | (first as i64 + 1)
}

/// Gain entries of a voice matrix: up to eight inputs for up to eight output channels.
const MATRIX_ENTRIES: usize = 8 * MAX_INPUT_CHANNELS;

/// Output-major gains, `[output * inputs + input]`: two inputs for ordinary voices, the clip's
/// width for measured multichannel voices.
type Matrix = [f32; MATRIX_ENTRIES];

/// A two-input matrix of `gains` (`[output * 2 + input]`), the other entries zero.
fn two_input_matrix(gains: &[f32]) -> Matrix {
    let mut matrix = [0.0; MATRIX_ENTRIES];
    matrix[..gains.len()].copy_from_slice(gains);
    matrix
}

/// A source's state for this block that [`input_matrix`] needs.
#[derive(Clone, Copy, Default)]
struct Inputs {
    mode: i32,
    speakers: Option<SpeakerLayout>,
    panning: spatial::Panning,
    pan: f32,
    volume: f32,
    /// Native spatializer/ambisonic 4-channel paths leave LFE silent in 5.1/7.1
    /// (`tests/projects/audionativedsp` `layout.mode5point1/mode7point1.spat_quad_pass`, `ambi`).
    zero_quad_lfe: bool,
}

impl Inputs {
    fn matrix(&self, width: usize) -> (Matrix, usize) {
        let (mut mat, entries) = input_matrix(
            width,
            self.mode,
            self.speakers.as_ref(),
            &self.panning,
            self.pan,
            self.volume,
        );
        if self.zero_quad_lfe
            && width == 4
            && matches!(
                self.mode,
                speaker_mode::MODE_5POINT1 | speaker_mode::MODE_7POINT1
            )
            && entries >= 4 * width
        {
            mat[3 * width..4 * width].fill(0.0);
        }
        (mat, entries)
    }
}

/// A source's output gains for this block, before each voice picks its clip's matrix.
#[derive(Clone, Copy)]
struct VoiceGains {
    /// Stereo clips.
    target: Matrix,
    /// Mono clips, when the release's spatial profile measured them separately.
    mono_target: Option<Matrix>,
    /// A 2D source's pan, applied with the equal-power law to mono clips without `mono_target`.
    mono_pan: Option<f32>,
    /// The matrix entries in use: the front pair's four, then two per extra output channel.
    entries: usize,
    /// Measured output can retain every decoded input of a clip wider than stereo.
    input_mode: InputMode,
    /// What [`input_matrix`] needs for such a voice.
    inputs: Inputs,
}

impl VoiceGains {
    /// Front-pair gains (stereo, Prologic).
    fn stereo(target: [f32; 4], mono_target: Option<[f32; 4]>, mono_pan: Option<f32>) -> Self {
        Self {
            target: two_input_matrix(&target),
            mono_target: mono_target.map(|matrix| two_input_matrix(&matrix)),
            mono_pan,
            entries: 4,
            input_mode: InputMode::Legacy,
            inputs: Inputs::default(),
        }
    }
    /// Every output channel of a surround layout of `channels` channels.
    fn surround(gains: &spatial::SurroundGains, volume: f32, channels: usize) -> Self {
        Self {
            target: two_input_matrix(&gains.stereo.map(|g| g * volume)),
            mono_target: Some(two_input_matrix(&gains.mono.map(|g| g * volume))),
            mono_pan: None,
            entries: channels * 2,
            input_mode: InputMode::Legacy,
            inputs: Inputs::default(),
        }
    }
    /// A mono output: every voice enters the graph already mono, on both lanes, so
    /// channel-symmetric effects (such as the Pitch Shifter) process it as Unity processes its
    /// single channel and the final `(left + right) / 2` returns it unchanged.
    fn mono_output(gains: &spatial::MonoGains, volume: f32) -> Self {
        let [left, right] = gains.stereo.map(|g| g * volume);
        let mono = gains.mono * volume;
        Self::stereo(
            [left, right, left, right],
            Some([mono, 0.0, mono, 0.0]),
            None,
        )
    }
    /// The matrix of a clip with `channels` channels (a mono clip feeds both inputs).
    fn matrix(&self, channels: usize) -> Matrix {
        let mono = channels == 1;
        let mut target = match self.mono_target {
            Some(matrix) if mono => matrix,
            _ => self.target,
        };
        if mono
            && self.mono_target.is_none()
            && let Some(pan) = self.mono_pan
        {
            let pan = pan.clamp(-1.0, 1.0);
            let linear = spatial::balance(pan);
            let angle = (pan + 1.0) * std::f32::consts::FRAC_PI_4;
            let equal_power = [angle.cos(), angle.sin()];
            for channel in 0..2 {
                let scale = if linear[channel] > 0.0 {
                    equal_power[channel] / linear[channel]
                } else {
                    0.0
                };
                target[channel * 2] *= scale;
                target[channel * 2 + 1] *= scale;
            }
        }
        target
    }
}

/// Output channel `output` of a voice frame through its matrix `m` of `inputs` inputs per output.
fn matrix_output(
    m: &Matrix,
    input: &[f32; MAX_INPUT_CHANNELS],
    inputs: usize,
    output: usize,
) -> f32 {
    let row = &m[output * inputs..(output + 1) * inputs];
    let mut value = row[0] * input[0];
    for (gain, input) in row[1..].iter().zip(&input[1..]) {
        value += gain * input;
    }
    value
}

/// Resample decoded input lanes before their channel matrix, sharing the existing
/// boundary and arithmetic rules between ordinary and six-input voices.
fn decoded_voice_frame<const CHANNELS: usize>(
    clip: &Clip,
    pcm16: Option<&[i16]>,
    position: f64,
    looping: bool,
    measured_matrix: bool,
    measured_resampling: bool,
) -> [f32; CHANNELS] {
    if clip.frames == 0 {
        return [0.0; CHANNELS];
    }
    let integer = position.floor();
    let fraction = (position - integer) as f32;
    let first = integer as i64;
    let fetch = |index: i64| {
        let index = if index >= 0 && (index as usize) < clip.frames {
            index as usize
        } else if looping || measured_matrix {
            index.rem_euclid(clip.frames as i64) as usize
        } else if measured_resampling {
            index.clamp(0, clip.frames as i64 - 1) as usize
        } else {
            return [0.0; CHANNELS];
        };
        clip.frame::<CHANNELS>(index, pcm16)
    };
    let a = fetch(first);
    let b = fetch(first + 1);
    std::array::from_fn(|channel| {
        if measured_matrix {
            a[channel] * (1.0 - fraction) + b[channel] * fraction
        } else {
            a[channel] + (b[channel] - a[channel]) * fraction
        }
    })
}

/// Mixes `n` frames of a voice into `out` (stereo) when given, and advances it either way.
/// Returns the absolute frame just after the voice ends, or None while it still runs.
#[allow(clippy::too_many_arguments)]
fn render_voice(
    voice: &mut Voice,
    clip: Option<&Clip>,
    pcm16: Option<&[i16]>,
    n: usize,
    t0: u64,
    pitch: PlaybackPitch,
    out_rate: u32,
    target: Matrix,
    entries: usize,
    inputs: usize,
    looping: bool,
    measured_resampling: bool,
    measured_matrix: bool,
    stream_completion: bool,
    mut out: Option<&mut [f32]>,
    callback: Option<Callback>,
    mut zone_send: Option<&mut ZoneSend<'_>>,
    mut extra: Option<&mut Lanes<'_>>,
) -> Option<u64> {
    let Some(clip) = clip else {
        return Some(t0);
    };
    if voice.paused || !voice.submitted {
        return None;
    }
    if clip.frames == 0 {
        return Some(t0);
    }
    if voice.fresh {
        voice.matrix = target;
        voice.fade_delta = target;
        voice.fresh = false;
    }
    if measured_matrix && voice.matrix != target {
        for i in 0..entries {
            voice.fade_delta[i] = target[i] - voice.fade_matrix[i];
        }
        voice.fade_frames = 0;
    }
    let from = voice.matrix;
    voice.matrix = target;
    let clamped_negative = stream_completion && clip.disallows_negative_pitch && pitch.source < 0.0;
    let voice_pitch = pitch.for_clip(clip, stream_completion);
    if clamped_negative {
        out = None;
        zone_send = None;
        extra = None;
    }
    let step = voice_pitch.step(
        clip.rate,
        out_rate,
        measured_matrix && voice.stream.is_none(),
        measured_resampling && voice.stream.is_none(),
    );
    if zone_send.is_some()
        && (voice.zone_send.next_at != t0
            || voice.zone_send.next_position != voice.position
            || voice.zone_send.step != step
            || voice.zone_send.end_at != voice.end_at
            || voice.zone_send.looping != looping)
    {
        voice.zone_send.until = 0;
    }
    if out.is_none() && voice.stream.is_none() && zone_send.is_none() {
        return move_unheard_voice(voice, clip, n, t0, step, looping, measured_matrix, entries);
    }
    if measured_matrix
        && n > 0
        && voice.stream.is_none()
        && zone_send.is_none()
        && extra.is_none()
        && inputs == 2
        && entries == 4
        && voice.fade_frames >= VOICE_GAIN_RAMP_FRAMES
        && t0 >= voice.start_at
        && t0.saturating_add(n as u64) <= voice.end_at
        && step > 0.0
        && (clip.channels == 1 || clip.channels == 2)
        && clip.frames >= 2
        && (clip.samples.len() >= clip.frames * clip.channels
            || pcm16.is_some_and(|s| s.len() >= clip.frames * clip.channels))
        && voice.position >= 0.0
        && voice.position + step * (n as f64) < (clip.frames - 2) as f64
        && let Some(out_buf) = out.as_deref_mut()
        && out_buf.len() >= n * 2
    {
        let m0 = voice.fade_matrix[0];
        let m1 = voice.fade_matrix[1];
        let m2 = voice.fade_matrix[2];
        let m3 = voice.fade_matrix[3];
        let v = voice.volume_scale;
        let mut pos = voice.position;
        if (m0 == 0.0 && m1 == 0.0 && m2 == 0.0 && m3 == 0.0) || v == 0.0 {
            for _ in 0..n {
                pos += step;
            }
        } else if let Some(samples) = pcm16 {
            if clip.channels == 1 {
                for f in 0..n {
                    let integer = pos.floor();
                    let fraction = (pos - integer) as f32;
                    let idx = integer as usize;
                    let a = samples[idx] as f32 * PCM16_INV_SCALE;
                    let b = samples[idx + 1] as f32 * PCM16_INV_SCALE;
                    let s = a * (1.0 - fraction) + b * fraction;
                    let left = (m0 * s + m1 * s) * v;
                    let right = (m2 * s + m3 * s) * v;
                    out_buf[f * 2] += left;
                    out_buf[f * 2 + 1] += right;
                    pos += step;
                }
            } else {
                for f in 0..n {
                    let integer = pos.floor();
                    let fraction = (pos - integer) as f32;
                    let base = (integer as usize) * 2;
                    let one_minus = 1.0 - fraction;
                    let s0 = (samples[base] as f32 * PCM16_INV_SCALE) * one_minus
                        + (samples[base + 2] as f32 * PCM16_INV_SCALE) * fraction;
                    let s1 = (samples[base + 1] as f32 * PCM16_INV_SCALE) * one_minus
                        + (samples[base + 3] as f32 * PCM16_INV_SCALE) * fraction;
                    let left = (m0 * s0 + m1 * s1) * v;
                    let right = (m2 * s0 + m3 * s1) * v;
                    out_buf[f * 2] += left;
                    out_buf[f * 2 + 1] += right;
                    pos += step;
                }
            }
        } else if clip.channels == 1 {
            let samples = &clip.samples;
            for f in 0..n {
                let integer = pos.floor();
                let fraction = (pos - integer) as f32;
                let idx = integer as usize;
                let s = samples[idx] * (1.0 - fraction) + samples[idx + 1] * fraction;
                let left = (m0 * s + m1 * s) * v;
                let right = (m2 * s + m3 * s) * v;
                out_buf[f * 2] += left;
                out_buf[f * 2 + 1] += right;
                pos += step;
            }
        } else {
            let samples = &clip.samples;
            for f in 0..n {
                let integer = pos.floor();
                let fraction = (pos - integer) as f32;
                let base = (integer as usize) * 2;
                let one_minus = 1.0 - fraction;
                let s0 = samples[base] * one_minus + samples[base + 2] * fraction;
                let s1 = samples[base + 1] * one_minus + samples[base + 3] * fraction;
                let left = (m0 * s0 + m1 * s1) * v;
                let right = (m2 * s0 + m3 * s1) * v;
                out_buf[f * 2] += left;
                out_buf[f * 2 + 1] += right;
                pos += step;
            }
        }
        voice.position = pos;
        voice.rendered = true;
        voice.zone_send.next_at = t0 + n as u64;
        voice.zone_send.next_position = voice.position;
        return None;
    }
    let inv_n = 1.0 / n as f32;
    // The ramped gains of a voice without the measured matrix ramp, frame by frame.
    let mut ramp = [0.0; MATRIX_ENTRIES];
    for f in 0..n {
        let dsp = t0 + f as u64;
        if dsp < voice.start_at {
            // The scheduled route has already started processing silence. Its
            // startup matrix ramp elapses before the decoded clip becomes audible.
            voice.advance_fade(measured_matrix, entries);
            continue;
        }
        if dsp >= voice.end_at {
            return Some(dsp);
        }
        if let Some(send) = zone_send.as_ref()
            && dsp >= voice.zone_send.until
        {
            let until = (dsp / send.buffer_size + 1) * send.buffer_size;
            voice.zone_send.include =
                !voice_finishes_before(voice, clip, step, dsp, until, looping);
            voice.zone_send.until = until;
            voice.zone_send.step = step;
            voice.zone_send.end_at = voice.end_at;
            voice.zone_send.looping = looping;
        }
        // Nothing hears a voice without an output buffer: every consumer of its frame is in the
        // output branch below (a zone send's bookkeeping runs above).
        let input = if out.is_none() && voice.stream.is_none() {
            [0.0; MAX_INPUT_CHANNELS]
        } else {
            voice_frame(
                voice,
                clip,
                pcm16,
                inputs,
                looping,
                measured_matrix,
                measured_resampling,
                callback,
            )
        };
        if let Some(out) = out.as_deref_mut() {
            let t = (f + 1) as f32 * inv_n;
            let m = if measured_matrix {
                &voice.fade_matrix
            } else {
                for i in 0..entries {
                    ramp[i] = from[i] + (target[i] - from[i]) * t;
                }
                if voice.fade_frames < VOICE_GAIN_RAMP_FRAMES {
                    for (i, gain) in ramp[..entries].iter_mut().enumerate() {
                        *gain = if *gain == voice.fade_delta[i] {
                            voice.fade_matrix[i]
                        } else if voice.fade_delta[i] != 0.0 {
                            (*gain / voice.fade_delta[i]) * voice.fade_matrix[i]
                        } else {
                            *gain * voice.fade_frames as f32 / VOICE_GAIN_RAMP_FRAMES as f32
                        };
                    }
                }
                &ramp
            };
            let v = voice.volume_scale;
            let left = matrix_output(m, &input, inputs, 0) * v;
            let right = matrix_output(m, &input, inputs, 1) * v;
            out[f * 2] += left;
            out[f * 2 + 1] += right;
            if let Some(lanes) = extra.as_deref_mut() {
                for channel in 0..entries / inputs - 2 {
                    lanes.add(
                        channel,
                        f,
                        matrix_output(m, &input, inputs, 2 + channel) * v,
                    );
                }
            }
            if let Some(send) = zone_send.as_deref_mut() {
                // Zone send changes use the same 64-frame connection ramp as voice gains.
                // Unity 6000.0.71f1, tests/projects/audioreverb live bypass controls.
                let gain =
                    voice
                        .zone_send
                        .connection_gain(send.gain, send.return_id, voice.rendered);
                if voice.zone_send.include {
                    send.samples[f * 2] += left * gain;
                    send.samples[f * 2 + 1] += right * gain;
                    if let Some(lanes) = send.extra.as_mut() {
                        for channel in 0..lanes.channels {
                            let value = matrix_output(m, &input, inputs, 2 + channel) * v;
                            lanes.add(channel, f, value * gain);
                        }
                    }
                }
            }
        }
        voice.advance_fade(measured_matrix, entries);
        voice.rendered = true;
        if advance_voice(voice, clip, step, looping) {
            return Some(dsp + 1);
        }
    }
    voice.zone_send.next_at = t0 + n as u64;
    voice.zone_send.next_position = voice.position;
    None
}

/// True when a source has no filters, plugins, output ring, component chain, or streamed voices,
/// so when unheard its decoded voices can advance analytically without touching any PCM buffer.
fn is_simple_unheard_source(source: &Source, filter: bool, has_queued: bool, tail: bool) -> bool {
    let flags = source.params.flags;
    if filter
        || has_queued
        || tail
        || !source.chain.filters.is_empty()
        || source.output.is_some()
        || flags & source_flags::KEEP_OUTPUT != 0
        || (source.spatializer_dsp.is_some() && flags & source_flags::SPATIALIZE != 0)
        || source.ambisonic_dsp.is_some()
    {
        return false;
    }
    if source.main.as_ref().is_some_and(|v| v.stream.is_some()) {
        return false;
    }
    source.one_shots.iter().all(|v| v.stream.is_none())
}

#[allow(clippy::too_many_arguments)]
fn source_playback_params(
    source: &Source,
    s: &spatial::Spatialized,
    groups: &HashMap<u64, Group>,
    group_nodes: &HashMap<u64, GroupNode>,
    listener_volume: f32,
    has_listener: bool,
    config: MixerConfig,
    speakers: Option<SpeakerLayout>,
    multichannel_voices: bool,
) -> (PlaybackPitch, VoiceGains) {
    let flags = source.params.flags;
    let group = match source.params.group {
        0 => Group {
            gain: 1.0,
            pitch: 1.0,
        },
        g => groups.get(&g).copied().unwrap_or(Group {
            gain: 1.0,
            pitch: 1.0,
        }),
    };
    let routed = group_nodes.contains_key(&source.params.group);
    let mut volume = source.params.volume.max(0.0) * if routed { 1.0 } else { group.gain };
    if flags & source_flags::MUTE != 0 || !has_listener {
        volume = 0.0;
    }
    if flags & source_flags::IGNORE_LISTENER_VOLUME == 0 {
        volume *= listener_volume;
    }
    let pitch = PlaybackPitch {
        source: source.params.pitch,
        group: group.pitch,
        doppler: s.pitch,
    };
    let gains = source_voice_gains(source, s, volume, config, speakers, multichannel_voices);
    (pitch, gains)
}

fn source_voice_gains(
    source: &Source,
    s: &spatial::Spatialized,
    volume: f32,
    config: MixerConfig,
    speakers: Option<SpeakerLayout>,
    multichannel_voices: bool,
) -> VoiceGains {
    let layout = config.output_channels();
    let mut gains = if config.speaker_mode == speaker_mode::MONO {
        VoiceGains::mono_output(&s.mono_output, volume)
    } else if let Some(surround) = &s.surround {
        VoiceGains::surround(surround, volume, layout)
    } else {
        VoiceGains::stereo(
            s.matrix.map(|g| g * volume),
            s.mono_matrix.map(|m| m.map(|g| g * volume)),
            two_d(&source.params).then_some(source.params.pan_stereo),
        )
    };
    gains.input_mode = InputMode::of(&source.params, multichannel_voices, config.speaker_mode);
    gains.inputs = Inputs {
        mode: config.speaker_mode,
        speakers,
        panning: s.panning,
        pan: source.params.pan_stereo,
        volume,
        zero_quad_lfe: false,
    };
    gains
}

/// Computes the same DSP completion frontier that `BLOCK`-sized chunking would record for a voice
/// ending on `ended_dsp` inside `[t0, t0 + n)`.
fn completion_frontier_for(t0: u64, n: usize, ended_dsp: u64, dsp_frames: u64) -> u64 {
    let block_end = (t0 + ((ended_dsp.saturating_sub(t0)) / BLOCK as u64 + 1) * BLOCK as u64)
        .min(t0 + n as u64);
    block_end.div_ceil(dsp_frames) * dsp_frames
}

/// Advances all unheard decoded voices of a simple source across `n` frames without touching any
/// PCM buffers, matching `render_source_voices` state transitions and completion frontiers.
#[allow(clippy::too_many_arguments)]
fn advance_unheard_source_voices(
    source: &mut Source,
    clips: &HashMap<u64, Clip>,
    n: usize,
    t0: u64,
    dsp_frames: u64,
    pitch: PlaybackPitch,
    out_rate: u32,
    gains: &VoiceGains,
    looping: bool,
    stream_completion: bool,
) {
    let measured_resampling = source.params.has(source_flags::DECODED_RESAMPLING);
    let measured_matrix = source.params.has(source_flags::SPATIAL_STEREO);
    let main_target = source
        .main
        .as_ref()
        .and_then(|voice| voice_target(gains, clips.get(&voice.clip)));
    if source.main.is_some() && main_target.is_none() {
        let rejected_token = source.main.take().map_or(0, |v| v.stream_token);
        source.pending_position = 0.0;
        source.saved_seek_position = 0.0;
        source.completed_main = (rejected_token != 0).then_some(CompletedVoice {
            end: 0,
            stream_token: rejected_token,
            stream_released: false,
            rejected: true,
        });
        source.input_rejected = true;
    }
    if let Some(main) = &mut source.main
        && main.clip != 0
        && let Some((target, entries, _inputs)) = main_target
    {
        let clip = clips.get(&main.clip);
        let finished = advance_unheard_voice(
            main,
            clip,
            n,
            t0,
            pitch,
            out_rate,
            target,
            entries,
            looping,
            measured_resampling,
            measured_matrix,
            stream_completion,
        );
        if let Some((_end, ended_dsp)) = finished {
            let end_position = if stream_completion {
                main.completion_position(clip)
            } else {
                main.position
            };
            source.pending_position = if source.component_playback {
                end_position
            } else {
                0.0
            };
            if source.component_playback {
                source.completed_main = Some(CompletedVoice {
                    end: completion_frontier_for(t0, n, ended_dsp, dsp_frames),
                    stream_token: main.stream_token,
                    stream_released: false,
                    rejected: false,
                });
            }
            source.main = None;
        }
    }
    source.one_shots.retain_mut(|voice| {
        let Some((target, entries, _inputs)) = voice_target(gains, clips.get(&voice.clip)) else {
            source.input_rejected = true;
            if voice.stream_token != 0 {
                source.completed_shots.push(CompletedVoice {
                    end: 0,
                    stream_token: voice.stream_token,
                    stream_released: false,
                    rejected: true,
                });
            }
            return false;
        };
        let clip = clips.get(&voice.clip);
        let finished = advance_unheard_voice(
            voice,
            clip,
            n,
            t0,
            pitch,
            out_rate,
            target,
            entries,
            false,
            measured_resampling,
            measured_matrix,
            stream_completion,
        );
        if let Some((_end, ended_dsp)) = finished {
            if source.component_playback {
                source.completed_shots.push(CompletedVoice {
                    end: completion_frontier_for(t0, n, ended_dsp, dsp_frames),
                    stream_token: voice.stream_token,
                    stream_released: false,
                    rejected: false,
                });
            }
        }
        finished.is_none()
    });
}

#[allow(clippy::too_many_arguments)]
fn advance_unheard_voice(
    voice: &mut Voice,
    clip: Option<&Clip>,
    n: usize,
    t0: u64,
    pitch: PlaybackPitch,
    out_rate: u32,
    target: Matrix,
    entries: usize,
    looping: bool,
    measured_resampling: bool,
    measured_matrix: bool,
    stream_completion: bool,
) -> Option<(u64, u64)> {
    let Some(clip) = clip else {
        return Some((t0, t0));
    };
    if voice.paused || !voice.submitted {
        return None;
    }
    if clip.frames == 0 {
        return Some((t0, t0));
    }
    if voice.fresh {
        voice.matrix = target;
        voice.fade_delta = target;
        voice.fresh = false;
    }
    if measured_matrix && voice.matrix != target {
        for i in 0..entries {
            voice.fade_delta[i] = target[i] - voice.fade_matrix[i];
        }
        voice.fade_frames = 0;
    }
    voice.matrix = target;
    let voice_pitch = pitch.for_clip(clip, stream_completion);
    let step = voice_pitch.step(
        clip.rate,
        out_rate,
        measured_matrix && voice.stream.is_none(),
        measured_resampling && voice.stream.is_none(),
    );
    // Invalidate zone send cache so a later virtual-to-real transition recomputes cleanly.
    voice.zone_send.until = 0;
    move_unheard_voice_with_dsp(voice, clip, n, t0, step, looping, measured_matrix, entries)
}

/// A decoded voice nothing hears (virtual, its samples unwanted, or caught up): advances fade,
/// scheduled start/end, and cursor position analytically in O(1) while preserving sample-accurate
/// completion, wrapping, and virtual-to-real handoff.
#[allow(clippy::too_many_arguments)]
fn move_unheard_voice(
    voice: &mut Voice,
    clip: &Clip,
    n: usize,
    t0: u64,
    step: f64,
    looping: bool,
    measured_matrix: bool,
    entries: usize,
) -> Option<u64> {
    move_unheard_voice_with_dsp(voice, clip, n, t0, step, looping, measured_matrix, entries)
        .map(|(end, _)| end)
}

/// Returns `Some((end_frame, ended_dsp))` when the voice finishes during `[t0, t0 + n)`, where
/// `ended_dsp` is the exact DSP frame in `[t0, t0 + n)` that triggered completion.
#[allow(clippy::too_many_arguments)]
fn move_unheard_voice_with_dsp(
    voice: &mut Voice,
    clip: &Clip,
    n: usize,
    t0: u64,
    step: f64,
    looping: bool,
    measured_matrix: bool,
    entries: usize,
) -> Option<(u64, u64)> {
    let t1 = t0 + n as u64;
    if n == 0 {
        voice.zone_send.next_at = t1;
        voice.zone_send.next_position = voice.position;
        return None;
    }
    let pre = voice.start_at.saturating_sub(t0).min(n as u64);
    voice.advance_fade_by(pre, measured_matrix, entries);
    if pre == n as u64 {
        voice.zone_send.next_at = t1;
        voice.zone_send.next_position = voice.position;
        return None;
    }
    let active_start = t0 + pre;
    if active_start >= voice.end_at {
        return Some((active_start, active_start));
    }
    let end_limit = t1.min(voice.end_at);
    let mut play_frames = end_limit - active_start;
    let hits_end_at = voice.end_at < t1;
    let frames = clip.frames as f64;
    voice.rendered = true;

    if !step.is_finite() {
        voice.advance_fade_by(1, measured_matrix, entries);
        voice.position += step;
        if voice.position >= frames || voice.position < 0.0 {
            if !looping {
                return Some((active_start + 1, active_start));
            }
            voice.position = voice.position.rem_euclid(frames);
        }
        voice.advance_fade_by(play_frames - 1, measured_matrix, entries);
        if hits_end_at {
            return Some((voice.end_at, voice.end_at));
        }
        voice.zone_send.next_at = t1;
        voice.zone_send.next_position = voice.position;
        return None;
    }

    if step == 0.0 {
        if voice.position >= frames || voice.position < 0.0 {
            if !looping {
                voice.advance_fade_by(1, measured_matrix, entries);
                return Some((active_start + 1, active_start));
            }
            let wrapped = voice.position.rem_euclid(frames);
            voice.position = if wrapped >= frames { 0.0 } else { wrapped };
        }
        voice.advance_fade_by(play_frames, measured_matrix, entries);
        if hits_end_at {
            return Some((voice.end_at, voice.end_at));
        }
        voice.zone_send.next_at = t1;
        voice.zone_send.next_position = voice.position;
        return None;
    }

    if looping {
        voice.advance_fade_by(play_frames, measured_matrix, entries);
        let next = voice.position + (play_frames as f64) * step;
        if next >= frames || next < 0.0 {
            let wrapped = next.rem_euclid(frames);
            voice.position = if wrapped >= frames { 0.0 } else { wrapped };
        } else {
            voice.position = next;
        }
        if hits_end_at {
            return Some((voice.end_at, voice.end_at));
        }
        voice.zone_send.next_at = t1;
        voice.zone_send.next_position = voice.position;
        return None;
    }

    // Non-looping with finite non-zero step. Handle an out-of-range starting cursor (including
    // reverse playback starting at `position == frames`) with one exact step first.
    let mut cursor_dsp = active_start;
    if voice.position < 0.0 || voice.position >= frames {
        voice.advance_fade_by(1, measured_matrix, entries);
        voice.position += step;
        if voice.position >= frames || voice.position < 0.0 {
            return Some((cursor_dsp + 1, cursor_dsp));
        }
        cursor_dsp += 1;
        play_frames -= 1;
        if play_frames == 0 {
            if hits_end_at {
                return Some((voice.end_at, voice.end_at));
            }
            voice.zone_send.next_at = t1;
            voice.zone_send.next_position = voice.position;
            return None;
        }
    }

    // Now `0.0 <= voice.position < frames` and `play_frames >= 1`.
    let remaining_distance = if step > 0.0 {
        frames - voice.position
    } else {
        voice.position
    };
    let est = (remaining_distance / step.abs()).floor();
    if est > play_frames as f64 + 1.0 {
        let next = voice.position + (play_frames as f64) * step;
        if next >= 0.0 && next < frames {
            voice.advance_fade_by(play_frames, measured_matrix, entries);
            voice.position = next;
            if hits_end_at {
                return Some((voice.end_at, voice.end_at));
            }
            voice.zone_send.next_at = t1;
            voice.zone_send.next_position = voice.position;
            return None;
        }
    }

    // Jump to within a couple frames of the boundary, then step the final frames individually so
    // floating-point rounding near `0.0` or `frames` cannot shift the completion frame.
    let jump = if est >= 2.0 {
        ((est - 2.0).min(play_frames as f64)) as u64
    } else {
        0
    };
    if jump > 0 {
        let jumped = voice.position + (jump as f64) * step;
        if jumped >= 0.0 && jumped < frames {
            voice.advance_fade_by(jump, measured_matrix, entries);
            voice.position = jumped;
            cursor_dsp += jump;
            play_frames -= jump;
        }
    }
    for i in 0..play_frames {
        voice.advance_fade_by(1, measured_matrix, entries);
        voice.position += step;
        if voice.position >= frames || voice.position < 0.0 {
            let dsp = cursor_dsp + i;
            return Some((dsp + 1, dsp));
        }
    }
    if hits_end_at {
        return Some((voice.end_at, voice.end_at));
    }
    voice.zone_send.next_at = t1;
    voice.zone_send.next_position = voice.position;
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::protocol::AudioSourceCommand;

    #[test]
    fn unmeasured_multichannel_voices_are_refused_with_a_diagnostic_code() {
        for (mode, blend, channels, stream) in [
            (speaker_mode::PROLOGIC, 0.5, 6, false),
            (speaker_mode::PROLOGIC, 1.0, 4, true),
            (speaker_mode::STEREO, 0.0, 9, false),
            (speaker_mode::QUAD, 1.0, 12, true),
            (speaker_mode::MODE_7POINT1, 0.0, 16, false),
        ] {
            for kind in [command::PLAY, command::PLAY_ONE_SHOT] {
                let mut mixer = Mixer::new(MixerConfig {
                    speaker_mode: mode,
                    ..Default::default()
                });
                mixer.output_rules.multichannel_voices = true;
                let mut frame = vec![0.0; channels];
                frame[2] = 0.25;
                let mut clip = Clip::new(channels, 48000, frame.repeat(1024));
                clip.stream = stream;
                mixer.add_clip(1, clip);
                source_with(&mut mixer, 7, 1, |params| params.spatial_blend = blend);
                let command = AudioSourceCommand {
                    kind,
                    clip: 1,
                    volume_scale: 1.0,
                    ..Default::default()
                };
                assert_eq!(
                    mixer.command_error(7, &command),
                    INPUT_UNSUPPORTED,
                    "{mode} {channels}"
                );
                assert!(!mixer.command(7, &command));
                assert_eq!(mixer.source_state(7).main, voice_state::NONE);
                assert_eq!(mixer.source_state(7).one_shots, 0);
                // Ordinary inputs remain usable in these layouts and source contexts.
                mixer.add_clip(2, Clip::new(2, 48000, [0.125, 0.25].repeat(1024)));
                source_with(&mut mixer, 7, 2, |params| params.spatial_blend = blend);
                let ordinary = AudioSourceCommand {
                    kind,
                    clip: 2,
                    volume_scale: 1.0,
                    ..Default::default()
                };
                assert_eq!(mixer.command_error(7, &ordinary), 0);
                assert!(mixer.command(7, &ordinary));
                let channels = mixer.config.output_channels();
                let mut output = vec![0.0; 97 * channels];
                mixer.render(&mut output, channels);
                assert!(output.iter().any(|value| *value != 0.0));
            }
        }
    }

    #[test]
    fn an_unmeasured_live_context_stops_only_the_six_input_voices() {
        let mut mixer = Mixer::new(MixerConfig {
            speaker_mode: speaker_mode::PROLOGIC,
            ..Default::default()
        });
        mixer.output_rules.multichannel_voices = true;
        mixer.add_clip(
            1,
            Clip::new(6, 48000, [0.0, 0.0, 0.25, 0.0, 0.0, 0.0].repeat(1024)),
        );
        mixer.add_clip(2, Clip::new(2, 48000, [0.125, 0.25].repeat(1024)));
        source_with(&mut mixer, 7, 1, |_| {});
        play(&mut mixer, 7, command::PLAY, 0.0);
        assert!(mixer.command(
            7,
            &AudioSourceCommand {
                kind: command::PLAY_ONE_SHOT,
                clip: 2,
                volume_scale: 1.0,
                ..Default::default()
            }
        ));
        assert!(mixer.command(
            7,
            &AudioSourceCommand {
                kind: command::PLAY_ONE_SHOT,
                clip: 1,
                volume_scale: 1.0,
                ..Default::default()
            }
        ));
        let params = SourceParams {
            clip: 1,
            spatial_blend: 1.0,
            ..Default::default()
        };
        assert_eq!(mixer.update_source(7, params.clone()), INPUT_UNSUPPORTED);
        assert_eq!(mixer.source_state(7).main, voice_state::NONE);
        assert_eq!(mixer.source_state(7).one_shots, 1);
        assert_eq!(mixer.update_source(7, params), 0);
        let mut output = [0.0; 97 * 2];
        mixer.render(&mut output, 2);
        assert!(output.iter().any(|value| *value != 0.0));
    }

    #[test]
    fn render_side_six_input_rejection_is_reported_on_the_next_control_update() {
        let mut mixer = Mixer::new(MixerConfig::default());
        mixer.output_rules.multichannel_voices = true;
        mixer.add_clip(
            1,
            Clip::new(6, 48000, [0.0, 0.0, 0.25, 0.0, 0.0, 0.0].repeat(1024)),
        );
        mixer.add_clip(2, Clip::new(2, 48000, [0.125, 0.25].repeat(1024)));
        source_with(&mut mixer, 7, 1, |_| {});
        play(&mut mixer, 7, command::PLAY, 0.0);
        for clip in [1, 2] {
            assert!(mixer.command(
                7,
                &AudioSourceCommand {
                    kind: command::PLAY_ONE_SHOT,
                    clip,
                    volume_scale: 1.0,
                    ..Default::default()
                }
            ));
        }
        // A clip change after admission must preserve ordinary voices and its diagnostic.
        mixer.add_clip(1, Clip::new(9, 48000, vec![0.0; 9 * 1024]));
        let mut output = [0.0; 97 * 2];
        mixer.render(&mut output, 2);
        assert_eq!(mixer.source_state(7).main, voice_state::NONE);
        assert_eq!(mixer.source_state(7).one_shots, 1);
        assert!(output.iter().any(|value| *value != 0.0));
        let params = mixer.sources[&7].params.clone();
        assert_eq!(mixer.update_source(7, params.clone()), INPUT_UNSUPPORTED);
        assert_eq!(mixer.update_source(7, params), 0);
    }

    #[test]
    fn six_input_stereo_balances_sides_and_retains_center_through_live_pan() {
        for one_shot in [false, true] {
            for measured in [false, true] {
                let mut mixer = Mixer::new(MixerConfig {
                    sample_rate: 32000,
                    buffer_size: 97,
                    ..Default::default()
                });
                mixer.output_rules.multichannel_voices = measured;
                let frame = [0.125, -0.25, 0.5, -0.125, 0.25, -0.5];
                let mut samples = frame.repeat(1000);
                // An incomplete trailing input frame is ignored, as for mono/stereo clips.
                samples.extend_from_slice(&[100.0, 100.0, 100.0]);
                mixer.add_clip(1, Clip::new(6, 32000, samples));
                source_with(&mut mixer, 7, 1, |params| {
                    params.flags = source_flags::SPATIAL_STEREO;
                });
                let kind = if one_shot {
                    command::PLAY_ONE_SHOT
                } else {
                    command::PLAY
                };
                assert!(mixer.command(
                    7,
                    &AudioSourceCommand {
                        kind,
                        clip: 1,
                        volume_scale: 1.0,
                        ..Default::default()
                    }
                ));
                let mut output = [0.0; 97 * 2];
                mixer.render(&mut output, 2);
                let expected = if measured {
                    [0.4375, -0.3125]
                } else {
                    [0.125, -0.25]
                };
                assert_eq!(&output[64 * 2..64 * 2 + 2], &expected);
                source_with(&mut mixer, 7, 1, |params| {
                    params.flags = source_flags::SPATIAL_STEREO;
                    params.pan_stereo = 1.0;
                });
                crate::tests::allocations::start();
                mixer.render(&mut output, 2);
                let allocated = crate::tests::allocations::finish();
                assert_eq!(allocated, 0);
                let expected_left = if measured { 0.1875 } else { 0.0 };
                assert_eq!(output[64 * 2], expected_left);
                for pair in output.chunks_exact(2) {
                    assert_eq!(pair[1], expected[1]);
                }
            }
        }
    }

    /// Every output layout's row for each of six inputs, after the balance of the source's pan,
    /// at the measured pans (tests/projects/audiopitch SIX_LAYOUTS.md: an impulse of 0.25 per
    /// input), with a live layout change keeping the voice.
    #[test]
    fn six_inputs_reach_each_layout_through_its_matrix_after_the_balance() {
        const A: f32 = 0.25;
        // 0.25 * (1 - 0.65), as recorded.
        const P: f32 = 0.087_500_006;
        let rows = |mode, pan: f32| -> Vec<Vec<f32>> {
            let [l, r] = [(1.0 - pan).min(1.0) * A, (1.0 + pan).min(1.0) * A];
            let quad = |g: f32| vec![g, g, 0.0, 0.0];
            let one = |channels: usize, outputs: &[usize], g: f32| {
                (0..channels)
                    .map(|c| if outputs.contains(&c) { g } else { 0.0 })
                    .collect::<Vec<f32>>()
            };
            match mode {
                speaker_mode::MONO => vec![vec![l], vec![r], vec![A], vec![A], vec![l], vec![r]],
                speaker_mode::QUAD => vec![
                    vec![l, 0.0, 0.0, 0.0],
                    vec![0.0, r, 0.0, 0.0],
                    quad(A * 0.5),
                    quad(A * 0.25),
                    quad(0.0),
                    quad(0.0),
                ],
                speaker_mode::SURROUND => vec![
                    one(5, &[0], l),
                    one(5, &[1], r),
                    one(5, &[2], A),
                    one(5, &[], A),
                    one(5, &[], l),
                    one(5, &[3], r),
                ],
                speaker_mode::MODE_5POINT1 => (0..6)
                    .map(|input| one(6, &[input], [l, r, A, A, l, r][input]))
                    .collect(),
                speaker_mode::MODE_7POINT1 => (0..6)
                    .map(|input| {
                        let outputs: &[usize] = match input {
                            4 => &[4, 6],
                            5 => &[5, 7],
                            _ => &[input],
                        };
                        one(8, outputs, [l, r, A, A, l, r][input])
                    })
                    .collect(),
                _ => vec![
                    vec![l, 0.0],
                    vec![0.0, r],
                    vec![A * 0.5, A * 0.5],
                    vec![A * 0.5, A * 0.5],
                    vec![l * 0.5, 0.0],
                    vec![0.0, r * 0.5],
                ],
            }
        };
        // The measured rows themselves, as recorded (pan -0.65 at 5.1 and Mono).
        assert_eq!(rows(speaker_mode::MODE_5POINT1, -0.65)[1][1], P);
        assert_eq!(rows(speaker_mode::MONO, 0.65)[4][0], P);
        let modes = [
            speaker_mode::MONO,
            speaker_mode::STEREO,
            speaker_mode::QUAD,
            speaker_mode::SURROUND,
            speaker_mode::MODE_5POINT1,
            speaker_mode::MODE_7POINT1,
            speaker_mode::PROLOGIC,
        ];
        for flags in [0, source_flags::SPATIAL_STEREO] {
            for mode in modes {
                for pan in [0.0, -0.65, 0.65] {
                    let mut mixer = Mixer::new(MixerConfig {
                        speaker_mode: mode,
                        ..Default::default()
                    });
                    mixer.output_rules.multichannel_voices = true;
                    let mut samples = vec![0.0; 6 * 1024];
                    for input in 0..6 {
                        samples[(128 + 128 * input) * 6 + input] = A;
                    }
                    mixer.add_clip(1, Clip::new(6, 48000, samples));
                    source_with(&mut mixer, 7, 1, |params| {
                        params.flags = flags;
                        params.pan_stereo = pan;
                    });
                    play(&mut mixer, 7, command::PLAY, 0.0);
                    let channels = mixer.config.output_channels();
                    let mut output = vec![0.0; 1024 * channels];
                    mixer.render(&mut output, channels);
                    let expected = rows(mode, pan);
                    for (input, row) in expected.iter().enumerate() {
                        let frame = 128 + 128 * input;
                        let got = &output[frame * channels..(frame + 1) * channels];
                        for (g, e) in got.iter().zip(row) {
                            assert!((g - e).abs() < 1e-6, "{mode} {pan} {input}: {got:?}");
                        }
                    }
                    let impulses: usize = output.iter().filter(|v| **v != 0.0).count();
                    let nonzero: usize = expected.iter().flatten().filter(|v| **v != 0.0).count();
                    assert_eq!(impulses, nonzero, "{mode} {pan}");
                }
            }
        }
        // A live layout change keeps the voice and maps its later inputs through the new layout.
        let mut mixer = Mixer::new(MixerConfig::default());
        mixer.output_rules.multichannel_voices = true;
        let mut samples = vec![0.0; 6 * 4096];
        samples[1500 * 6 + 5] = A;
        mixer.add_clip(1, Clip::new(6, 48000, samples));
        source_with(&mut mixer, 7, 1, |_| {});
        play(&mut mixer, 7, command::PLAY, 0.0);
        let mut output = vec![0.0; 1024 * 2];
        mixer.render(&mut output, 2);
        mixer.config.speaker_mode = speaker_mode::MODE_7POINT1;
        let mut output = vec![0.0; 1024 * 8];
        mixer.render(&mut output, 8);
        assert_eq!(mixer.source_state(7).main, voice_state::PLAYING);
        assert_eq!(
            &output[476 * 8..477 * 8],
            &[0.0, 0.0, 0.0, 0.0, 0.0, A, 0.0, A]
        );
    }

    /// Each input of a spatial six-channel voice is panned on its own direction, turned by its
    /// share of the spread, and blended with the 2D layout matrix. Rows recorded at 48000 Hz
    /// for an impulse of 0.25 per input (tests/projects/audiopitch SIX_SPATIAL.md).
    #[test]
    fn six_input_spatial_voices_pan_each_input_on_its_turned_direction() {
        const A: f32 = 0.25;
        let cases: [(i32, f32, f32, f32, [f32; 3], &[&[f32]]); 4] = [
            // `context_sixspatial_5_a30_spread90`
            (
                speaker_mode::MODE_5POINT1,
                1.0,
                0.0,
                90.0,
                [1.0, 0.0, 1.732],
                &[
                    &[0.0, 0.0262094, 0.122224, 0.125003, 0.0, 0.0],
                    &[0.0, 0.123933, 0.0, 0.125003, 0.0, 0.0163177],
                    &[0.0, 0.111013, 0.0574607, 0.125003, 0.0, 0.0],
                    &[0.0, 0.111013, 0.0574607, 0.125003, 0.0, 0.0],
                    &[0.0574607, 0.0, 0.111013, 0.125003, 0.0, 0.0],
                    &[0.0, 0.108255, 0.0, 0.125003, 0.0, 0.0625028],
                ],
            ),
            // `context_sixspatial_2_a300_half`
            (
                speaker_mode::STEREO,
                0.5,
                -0.5,
                60.0,
                [-1.732, 0.0, 1.0],
                &[
                    &[0.187449, 0.00314211],
                    &[0.090556, 0.0711405],
                    &[0.139879, 0.0586889],
                    &[0.139879, 0.0586889],
                    &[0.140626, 0.0],
                    &[0.0854476, 0.062011],
                ],
            ),
            // `context_sixspatial_1_centre_half`: at the listener the Mono speaker takes
            // sqrt(2) of every input in 3D.
            (
                speaker_mode::MONO,
                0.5,
                -0.5,
                0.0,
                [0.0, 0.0, 0.0],
                &[
                    &[0.301777],
                    &[0.239277],
                    &[0.301777],
                    &[0.301777],
                    &[0.301777],
                    &[0.239277],
                ],
            ),
            // `context_sixspatial_6_a160_spread200`
            (
                speaker_mode::MODE_7POINT1,
                1.0,
                0.0,
                200.0,
                [0.684, 0.0, -1.879],
                &[
                    &[0.0, 0.0, 0.0, 0.125023, 0.0, 0.0786398, 0.0, 0.0971939],
                    &[0.0, 0.0, 0.0, 0.125023, 0.120762, 0.0323641, 0.0, 0.0],
                    &[0.0, 0.0, 0.0, 0.125023, 0.0528319, 0.113312, 0.0, 0.0],
                    &[0.0, 0.0, 0.0, 0.125023, 0.0528319, 0.113312, 0.0, 0.0],
                    &[0.0, 0.0884132, 0.0, 0.125023, 0.0, 0.0, 0.0, 0.0883968],
                    &[0.0, 0.0, 0.0, 0.125023, 0.0362376, 0.0, 0.119657, 0.0],
                ],
            ),
        ];
        for (mode, blend, pan, spread, [x, y, z], rows) in cases {
            let mut mixer = Mixer::new(MixerConfig {
                speaker_mode: mode,
                ..Default::default()
            });
            mixer.output_rules.multichannel_voices = true;
            let mut samples = vec![0.0; 6 * 1024];
            for input in 0..6 {
                samples[(128 + 128 * input) * 6 + input] = A;
            }
            mixer.add_clip(1, Clip::new(6, 48000, samples));
            source_with(&mut mixer, 7, 1, |params| {
                params.flags = source_flags::SPATIAL_STEREO;
                params.spatial_blend = blend;
                params.pan_stereo = pan;
                params.spread = spread;
                params.position = Vector3 { x, y, z };
            });
            play(&mut mixer, 7, command::PLAY, 0.0);
            let channels = mixer.config.output_channels();
            let mut output = vec![0.0; 1024 * channels];
            mixer.render(&mut output, channels);
            for (input, row) in rows.iter().enumerate() {
                let frame = 128 + 128 * input;
                let got = &output[frame * channels..(frame + 1) * channels];
                for (g, e) in got.iter().zip(*row) {
                    assert!((g - e).abs() < 2e-6, "{mode} {input}: {got:?}");
                }
            }
        }
        // A spatial blend curve at zero for this distance keeps the 2D layout matrix, and the
        // same spatial voice is refused only once the layout becomes Prologic.
        let mut mixer = Mixer::new(MixerConfig::default());
        mixer.output_rules.multichannel_voices = true;
        mixer.add_clip(
            1,
            Clip::new(6, 48000, [0.0, 0.0, A, 0.0, 0.0, 0.0].repeat(1024)),
        );
        source_with(&mut mixer, 7, 1, |params| {
            params.flags = source_flags::SPATIAL_STEREO;
            params.spatial_blend_curve = vec![0.0, 0.0];
            params.position = Vector3 {
                x: 3.0,
                y: 0.0,
                z: 0.0,
            };
        });
        play(&mut mixer, 7, command::PLAY, 0.0);
        let mut output = vec![0.0; 256 * 2];
        mixer.render(&mut output, 2);
        assert_eq!(&output[200 * 2..201 * 2], &[A * 0.5, A * 0.5]);
        let params = SourceParams {
            spatial_blend: 1.0,
            ..mixer.sources[&7].params.clone()
        };
        assert_eq!(mixer.update_source(7, params.clone()), 0);
        mixer.config.speaker_mode = speaker_mode::PROLOGIC;
        assert_eq!(mixer.update_source(7, params), INPUT_UNSUPPORTED);
        assert_eq!(mixer.source_state(7).main, voice_state::NONE);
    }

    /// Clips of other widths, in 2D and spatially, and a streamed six-channel clip read through
    /// its PCM reader, as recorded at 48000 Hz for an impulse of 0.25 per input
    /// (tests/projects/audiopitch INPUT_CONTEXTS.md).
    #[test]
    fn multichannel_widths_and_streamed_clips_reach_each_layout_through_measured_gains() {
        const A: f32 = 0.25;
        type Rows = &'static [&'static [f32]];
        // (mode, width, pan, blend, spread, streamed, rows)
        let cases: [(i32, usize, f32, f32, f32, bool, Rows); 6] = [
            // `context_inputs_5_4_pan_right`: a gain's side, not its input, takes the balance.
            (
                speaker_mode::MODE_5POINT1,
                4,
                0.65,
                0.0,
                0.0,
                false,
                &[
                    &[0.08750001, 0.0, 0.125, 0.0, 0.0, 0.0],
                    &[0.0, 0.25, 0.125, 0.0, 0.0, 0.0],
                    &[0.0, 0.0, 0.0, 0.0, 0.08750001, 0.0],
                    &[0.0, 0.0, 0.0, 0.25, 0.0, 0.25],
                ],
            ),
            // `context_inputs_2_8_pan_left`
            (
                speaker_mode::STEREO,
                8,
                -0.65,
                0.0,
                0.0,
                false,
                &[
                    &[0.25, 0.0],
                    &[0.0, 0.08750001],
                    &[0.125, 0.125],
                    &[0.125, 0.125],
                    &[0.125, 0.0],
                    &[0.0, 0.04375],
                    &[0.1875, 0.0],
                    &[0.0, 0.065625],
                ],
            ),
            // `context_inputs_6_5_impulses`: an odd width reaches only LFE, from its fourth input.
            (
                speaker_mode::MODE_7POINT1,
                5,
                0.0,
                0.0,
                0.0,
                false,
                &[
                    &[0.0; 8],
                    &[0.0; 8],
                    &[0.0; 8],
                    &[0.0, 0.0, 0.0, 0.25, 0.0, 0.0, 0.0, 0.0],
                    &[0.0; 8],
                ],
            ),
            // `context_inputs_3_3_impulses`
            (
                speaker_mode::QUAD,
                3,
                0.0,
                0.0,
                0.0,
                false,
                &[&[0.0; 4], &[0.0; 4], &[0.0; 4]],
            ),
            // `context_inputs_6_8_spatial`
            (
                speaker_mode::MODE_7POINT1,
                8,
                -0.5,
                0.5,
                90.0,
                false,
                &[
                    &[
                        0.09375069, 0.06635804, 0.06622538, 0.09375069, 0.0, 0.0, 0.0, 0.0,
                    ],
                    &[0.0, 0.1349266, 0.0, 0.09375069, 0.0, 0.0, 0.0, 0.03218949],
                    &[0.0, 0.09375069, 0.09375069, 0.09375069, 0.0, 0.0, 0.0, 0.0],
                    &[0.0, 0.09375069, 0.0, 0.1875014, 0.0, 0.0, 0.0, 0.0],
                    &[
                        0.06628703, 0.0, 0.06629648, 0.09375069, 0.09375069, 0.0, 0.0, 0.0,
                    ],
                    &[
                        0.0, 0.03222299, 0.0, 0.09375069, 0.0, 0.04687534, 0.0, 0.08803903,
                    ],
                    &[
                        4.671783e-05,
                        0.0,
                        0.09375067,
                        0.09375069,
                        0.0,
                        0.0,
                        0.09375069,
                        0.0,
                    ],
                    &[0.0, 0.06626094, 0.0, 0.09375069, 0.0, 0.0, 0.0, 0.1131979],
                ],
            ),
            // `context_inputs_5_6_reader_spatial`
            (
                speaker_mode::MODE_5POINT1,
                6,
                -0.5,
                0.5,
                90.0,
                true,
                &[
                    &[0.09375069, 0.01965675, 0.09166682, 0.09375069, 0.0, 0.0],
                    &[0.0, 0.1398238, 0.0, 0.09375069, 0.0, 0.01223811],
                    &[0.0, 0.08325876, 0.1368456, 0.09375069, 0.0, 0.0],
                    &[0.0, 0.08325876, 0.0430949, 0.1875014, 0.0, 0.0],
                    &[0.0430949, 0.0, 0.08325875, 0.09375069, 0.09375069, 0.0],
                    &[0.0, 0.08118988, 0.0, 0.09375069, 0.0, 0.09375173],
                ],
            ),
        ];
        /// A six-channel PCM reader with one impulse per input at frame `128 * (input + 1)`.
        extern "C" fn reader(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            at: i64,
        ) {
            if kind != callback::PCM_READ {
                return;
            }
            let values =
                unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
            for (offset, frame) in values.chunks_exact_mut(channels as usize).enumerate() {
                let index = at as usize + offset;
                for (input, value) in frame.iter_mut().enumerate() {
                    *value = if index == 128 * (input + 1) { A } else { 0.0 };
                }
            }
        }
        for (mode, width, pan, blend, spread, streamed, rows) in cases {
            let mut mixer = Mixer::new(MixerConfig {
                speaker_mode: mode,
                ..Default::default()
            });
            mixer.output_rules.multichannel_voices = true;
            let mut samples = vec![0.0; width * 2048];
            for input in 0..width {
                samples[(128 + 128 * input) * width + input] = A;
            }
            let mut clip = Clip::new(width, 48000, samples);
            if streamed {
                clip.samples.clear();
                clip.stream = true;
                mixer.set_callback(Some(reader));
            }
            mixer.add_clip(1, clip);
            source_with(&mut mixer, 7, 1, |params| {
                params.flags = source_flags::SPATIAL_STEREO;
                params.pan_stereo = pan;
                params.spatial_blend = blend;
                params.spread = spread;
                params.position = Vector3 {
                    x: 1.0,
                    y: 0.0,
                    z: 1.732,
                };
            });
            play(&mut mixer, 7, command::PLAY, 0.0);
            let channels = mixer.config.output_channels();
            let mut output = vec![0.0; 2048 * channels];
            mixer.render(&mut output, channels);
            for (input, row) in rows.iter().enumerate() {
                let frame = 128 + 128 * input;
                let got = &output[frame * channels..(frame + 1) * channels];
                for (g, e) in got.iter().zip(*row) {
                    assert!((g - e).abs() < 2e-6, "{mode} {width} {input}: {got:?}");
                }
            }
            let nonzero = rows
                .iter()
                .flat_map(|row| row.iter())
                .filter(|v| **v != 0.0)
                .count();
            assert_eq!(
                output.iter().filter(|v| **v != 0.0).count(),
                nonzero,
                "{mode} {width}"
            );
        }
        // A layout the tables do not list (such as the obsolete Raw mode) takes the Stereo gains.
        let flat = spatial::Panning {
            volume: 1.0,
            ..Default::default()
        };
        assert_eq!(
            input_matrix(6, 0, None, &flat, 0.0, 1.0),
            input_matrix(6, speaker_mode::STEREO, None, &flat, 0.0, 1.0)
        );
    }

    #[test]
    fn decoded_input_lane_resampling_preserves_endpoints_and_empty_clips() {
        let clip = Clip::new(
            6,
            32000,
            vec![1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 2.0, 4.0, 6.0, 8.0, 10.0, 12.0],
        );
        assert_eq!(
            decoded_voice_frame::<6>(&clip, None, 0.5, false, true, true),
            [1.5, 3.0, 4.5, 6.0, 7.5, 9.0]
        );
        assert_eq!(
            decoded_voice_frame::<6>(&clip, None, 1.5, true, true, true),
            [1.5, 3.0, 4.5, 6.0, 7.5, 9.0]
        );
        assert_eq!(
            decoded_voice_frame::<6>(&Clip::new(6, 32000, vec![]), None, 0.5, true, true, true),
            [0.0; 6]
        );
    }

    #[test]
    fn command_receipt_tracks_play_admission_without_polling_voice_counts() {
        let mut m = mixer();
        source_with(&mut m, 1, 99, |_| {});
        let play = AudioSourceCommand {
            kind: command::PLAY,
            ..Default::default()
        };
        let shot = AudioSourceCommand {
            kind: command::PLAY_ONE_SHOT,
            clip: 99,
            ..Default::default()
        };
        assert!(!m.command(1, &play));
        assert!(!m.command(1, &shot));
        m.add_clip(99, ramp_clip(100, 1000));
        assert!(m.command(1, &play));
        assert!(m.command(1, &shot));
        m.release_clip(99);
        assert!(!m.command(1, &shot));
        assert!(!m.command(1, &play));
    }

    fn mono_gain(age: usize) -> f32 {
        if age >= 64 {
            return std::f32::consts::FRAC_1_SQRT_2;
        }
        (0..age).fold(0.0, |gain, _| gain + std::f32::consts::FRAC_1_SQRT_2 / 64.0)
    }

    fn mono_sample(value: f32, age: usize) -> f32 {
        value * mono_gain(age)
    }

    fn mixer() -> Mixer {
        Mixer::new(MixerConfig {
            sample_rate: 1000,
            ..MixerConfig::default()
        })
    }

    fn play(m: &mut Mixer, handle: u64, kind: i32, time: f64) {
        m.command(
            handle,
            &AudioSourceCommand {
                kind,
                time,
                ..Default::default()
            },
        );
    }

    fn source_with(m: &mut Mixer, handle: u64, clip: u64, f: impl FnOnce(&mut SourceParams)) {
        let mut params = SourceParams {
            clip,
            ..SourceParams::default()
        };
        f(&mut params);
        m.update_source(handle, params);
    }

    fn ramp_clip(frames: usize, rate: u32) -> Clip {
        Clip::new(
            1,
            rate,
            (0..frames).map(|i| i as f32 / frames as f32).collect(),
        )
    }

    #[test]
    fn a_voice_plays_its_clip_and_ends() {
        let mut m = mixer();
        m.add_clip(1, ramp_clip(100, 1000));
        source_with(&mut m, 7, 1, |_| {});
        play(&mut m, 7, command::PLAY, 0.0);
        assert_eq!(m.source_state(7).main, voice_state::PLAYING);
        let mut out = vec![0.0; 60 * 2];
        m.render(&mut out, 2);
        // Equal-power mono center and the independently measured startup fade.
        assert_eq!(out[10 * 2], mono_sample(0.1, 10));
        assert_eq!(out[10 * 2 + 1], mono_sample(0.1, 10));
        assert_eq!(m.source_state(7).position, 60.0);
        m.render(&mut out, 2);
        assert_eq!(m.source_state(7).main, voice_state::NONE);
        assert_eq!(m.source_state(7).position, 0.0);
        // The rest after the end is silent.
        assert_eq!(out[50 * 2], 0.0);
    }

    /// A virtual advance of 40.96 s (at 1000 Hz, 1024-frame buffers) after a source starts a 60 s
    /// clip with a script filter, a 5 s clip and one scheduled at 10 s, against the same span
    /// mixed whole.
    fn stalled(catch_up: bool, listener_script: bool) -> (Mixer, i64, i64) {
        use std::cell::Cell;
        thread_local! {
            static SOURCE: Cell<i64> = const { Cell::new(0) };
            static LISTENER: Cell<i64> = const { Cell::new(0) };
        }
        extern "C" fn script(kind: i32, _: u64, _: *mut f32, _: i32, _: i32, _: i64) {
            match kind {
                callback::SOURCE_FILTER => SOURCE.with(|c| c.set(c.get() + 1)),
                callback::LISTENER_FILTER => LISTENER.with(|c| c.set(c.get() + 1)),
                _ => {}
            }
        }
        SOURCE.with(|c| c.set(0));
        LISTENER.with(|c| c.set(0));
        let mut m = mixer();
        m.discard_output = true;
        m.set_callback(Some(script));
        m.listener_filter = listener_script;
        let mut out = [0.0; 4];
        // The listener's output data is read, so the virtual device mixes.
        m.output_data(0, 0, &mut out, -1);
        m.add_clip(1, ramp_clip(60_000, 1000));
        m.add_clip(2, ramp_clip(5_000, 1000));
        source_with(&mut m, 7, 1, |p| p.flags = source_flags::FILTER);
        source_with(&mut m, 8, 2, |_| {});
        source_with(&mut m, 9, 1, |_| {});
        play(&mut m, 7, command::PLAY, 0.0);
        play(&mut m, 8, command::PLAY, 0.0);
        play(&mut m, 9, command::PLAY, 10.0);
        let frames = 40 * 1024;
        if catch_up {
            m.advance_virtual(frames);
        } else {
            m.advance(frames);
        }
        (m, SOURCE.with(Cell::get), LISTENER.with(Cell::get))
    }

    #[test]
    fn a_stall_is_caught_up_with_every_source_and_filter_as_when_mixed() {
        let (mut whole, filtered_whole, _) = stalled(false, false);
        let (mut caught, filtered, _) = stalled(true, false);
        // Only the window (16384 frames: the output ring, in whole 1024-frame buffers) was mixed.
        assert_eq!(whole.mixed_frames, 40 * 1024);
        assert_eq!(caught.mixed_frames, 16 * 1024);
        assert_eq!(caught.frames, whole.frames);
        // The filtered source called its script for every buffer of the stall.
        assert_eq!(filtered, filtered_whole);
        assert!(filtered >= 40);
        for handle in [7, 8, 9] {
            let (a, b) = (whole.source_state(handle), caught.source_state(handle));
            assert_eq!(
                (a.main, a.position),
                (b.main, b.position),
                "source {handle}"
            );
        }
        assert_eq!(caught.source_state(8).main, voice_state::NONE);
        assert_eq!(caught.source_state(9).main, voice_state::PLAYING);
        // The window was mixed whole: the listener's output data is the same.
        let (mut a, mut b) = (vec![0.0; 4096], vec![0.0; 4096]);
        whole.output_data(0, 0, &mut a, -1);
        caught.output_data(0, 0, &mut b, -1);
        assert_eq!(a, b);
        assert!(b.iter().any(|v| *v != 0.0));
    }

    #[test]
    fn an_observed_group_is_mixed_for_every_buffer_of_a_stall() {
        use std::cell::Cell;
        thread_local! {
            static OBSERVED: Cell<i64> = const { Cell::new(0) };
        }
        extern "C" fn script(kind: i32, _: u64, _: *mut f32, _: i32, _: i32, _: i64) {
            if kind == callback::GROUP_OUTPUT {
                OBSERVED.with(|c| c.set(c.get() + 1));
            }
        }
        let run = |catch_up: bool| {
            OBSERVED.with(|c| c.set(0));
            let mut m = mixer();
            m.discard_output = true;
            m.set_callback(Some(script));
            let mut group = filter_group(3, 0, "Attenuation");
            group.mixer = 3;
            group.observe = true;
            m.configure_group(group).unwrap();
            m.add_clip(1, ramp_clip(60_000, 1000));
            source_with(&mut m, 7, 1, |p| p.group = 3);
            play(&mut m, 7, command::PLAY, 0.0);
            if catch_up {
                m.advance_virtual(40 * 1024);
            } else {
                m.advance(40 * 1024);
            }
            (m.mixed_frames, OBSERVED.with(Cell::get))
        };
        let (mixed, observed) = run(true);
        assert_eq!(mixed, 40 * 1024);
        assert_eq!((mixed, observed), run(false));
    }

    #[test]
    fn a_listener_script_filter_is_called_for_every_buffer_of_a_stall() {
        let (caught, _, heard) = stalled(true, true);
        assert_eq!(caught.mixed_frames, 40 * 1024);
        assert_eq!(heard, stalled(false, true).2);
    }

    #[test]
    fn decoded_rate_ratio_precision_is_selected_before_voice_advance() {
        for (clip_rate, output_rate) in [(48000, 44100), (22050, 32000), (44100, 48000)] {
            for measured in [false, true] {
                let mut m = Mixer::new(MixerConfig {
                    sample_rate: output_rate,
                    ..MixerConfig::default()
                });
                m.add_clip(1, Clip::new(2, clip_rate, vec![0.25; 8192]));
                source_with(&mut m, 7, 1, |p| {
                    p.pitch = 0.7;
                    if measured {
                        p.flags |= source_flags::DECODED_RESAMPLING;
                    }
                });
                play(&mut m, 7, command::PLAY, 0.0);
                m.render(&mut vec![0.0; 1024], 2);
                let ratio = if measured {
                    (clip_rate as f32 / output_rate as f32) as f64
                } else {
                    clip_rate as f64 / output_rate as f64
                };
                let step = if measured {
                    0.7_f32 as f64 * ratio
                } else {
                    0.7_f32 as f64 * clip_rate as f64 / output_rate as f64
                };
                let expected = (0..512).fold(0.0, |position, _| position + step);
                assert_eq!(m.source_state(7).position, expected);
            }
        }
    }

    #[test]
    fn decoded_endpoint_holds_until_end_while_loops_interpolate_across_wrap() {
        for channels in [1, 2] {
            for looping in [false, true] {
                for measured in [false, true] {
                    let mut m = mixer();
                    let pcm = (0..100)
                        .flat_map(|i| std::iter::repeat_n(i as f32 / 100.0, channels))
                        .collect();
                    m.add_clip(1, Clip::new(channels, 1000, pcm));
                    source_with(&mut m, 7, 1, |p| {
                        p.pitch = 0.5;
                        if looping {
                            p.flags |= source_flags::LOOP;
                        }
                        if measured {
                            p.flags |= source_flags::DECODED_RESAMPLING;
                        }
                    });
                    play(&mut m, 7, command::PLAY, 0.0);
                    let mut out = vec![0.0; 202 * 2];
                    m.render(&mut out, 2);
                    let gain = if channels == 1 { mono_gain(199) } else { 1.0 };
                    let last = if measured && !looping { 0.99 } else { 0.495 };
                    assert_eq!(out[199 * 2], last * gain);
                    assert_eq!(out[198 * 2], 0.99 * gain);
                    assert_eq!(out[200 * 2], 0.0);
                    if !looping {
                        assert_eq!(out[201 * 2], 0.0);
                    } else {
                        assert_eq!(out[201 * 2], 0.005 * gain);
                    }
                }
            }
        }
    }

    #[test]
    fn measured_gain_changes_cross_device_periods_and_pick_each_voices_layout() {
        fn setup() -> Mixer {
            let mut m = Mixer::new(MixerConfig {
                sample_rate: 48000,
                ..MixerConfig::default()
            });
            m.add_clip(1, Clip::new(1, 48000, vec![0.5; 4096]));
            m.add_clip(2, Clip::new(2, 48000, [0.25, -0.125].repeat(4096)));
            source_with(&mut m, 7, 1, |p| {
                p.flags |= source_flags::SPATIAL_STEREO | source_flags::DECODED_RESAMPLING;
                p.spatial_blend = 1.0;
                p.position.z = 5.0;
                p.min_distance = 1.0;
                p.max_distance = 20.0;
                p.rolloff_mode = spatial::LINEAR;
            });
            play(&mut m, 7, command::PLAY, 0.0);
            m.render(&mut vec![0.0; 256 * 2], 2);
            m.sources.get_mut(&7).unwrap().params.position.z = 10.0;
            m
        }
        let mut whole = setup();
        let mut expected = vec![0.0; 105 * 2];
        whole.render(&mut expected, 2);
        // Native step-distance Master floats, independent of the render partition.
        assert_eq!(expected[0], 0.2791211);
        assert_eq!(expected[2], 0.27766734);
        assert_eq!(expected[64 * 2], 0.18608074);
        let mut split = setup();
        let mut actual = Vec::new();
        for frames in [17, 31, 5, 11, 41] {
            let mut out = vec![0.0; frames * 2];
            split.render(&mut out, 2);
            actual.extend(out);
        }
        assert_eq!(actual, expected);
        whole.command(
            7,
            &AudioSourceCommand {
                kind: command::PLAY_ONE_SHOT,
                clip: 2,
                volume_scale: 0.5,
                ..Default::default()
            },
        );
        let mut mixed = vec![0.0; 256 * 2];
        whole.render(&mut mixed, 2);
        // The stereo one-shot sums two independent inputs; the main mono voice uses one.
        let target = 0.18608074 + (0.25 - 0.125) * 0.37216148 * 0.5;
        assert_eq!(mixed[200 * 2], target);
        assert_eq!(mixed[200 * 2 + 1], target);
    }

    #[test]
    fn measured_playback_composes_frequency_before_rate_conversion_and_caps_extremes() {
        let pitch = PlaybackPitch {
            source: 1.5,
            group: 1.0,
            doppler: 1.0,
        };
        assert_eq!(pitch.step(44100, 48000, true, true), 1.3781249523162842);
        // An ordinary pitch and a Doppler shift share the same frequency limit.
        for (source, doppler) in [(30.0, 1.0), (1.0, 30.0), (-30.0, 1.0)] {
            let pitch = PlaybackPitch {
                source,
                doppler,
                group: 1.0,
            };
            for rate in [44100, 48000] {
                let mut m = Mixer::new(MixerConfig {
                    sample_rate: rate,
                    ..Default::default()
                });
                let mut data = vec![0.0; 32768];
                data[1024..].fill(0.25);
                m.add_clip(1, Clip::new(1, rate, data));
                source_with(&mut m, 7, 1, |p| {
                    p.flags |= source_flags::SPATIAL_STEREO;
                    p.pitch = source;
                    p.spatial_blend = 1.0;
                    p.position.z = 2000.0;
                    p.velocity.z = -340.0 * (doppler - 1.0);
                    p.rolloff_mode = spatial::CUSTOM;
                });
                assert_eq!(
                    pitch.step(rate, rate, true, false).abs(),
                    (1_000_000.0f32 / rate as f32) as f64
                );
                if source < 0.0 {
                    continue;
                }
                play(&mut m, 7, command::PLAY, 0.0);
                let mut out = vec![0.0; 128 * 2];
                m.render(&mut out, 2);
                let first = out.chunks_exact(2).position(|x| x[0] != 0.0).unwrap();
                assert_eq!(first, if rate == 48000 { 50 } else { 46 });
            }
        }
    }

    #[test]
    fn measured_non_looping_lookahead_reads_the_first_frame_then_stops() {
        let mut m = mixer();
        m.add_clip(1, Clip::new(2, 1000, [0.25, -0.125].repeat(100)));
        m.clip_store.write().unwrap().clip_mut(1).unwrap().samples[0] = 0.75;
        source_with(&mut m, 7, 1, |p| {
            p.flags |= source_flags::SPATIAL_STEREO | source_flags::DECODED_RESAMPLING;
            p.pitch = 0.5;
        });
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; 202 * 2];
        m.render(&mut out, 2);
        assert_eq!(out[199 * 2], 0.5);
        assert_eq!(out[200 * 2], 0.0);
        assert_eq!(m.source_state(7).main, voice_state::NONE);
    }

    #[test]
    fn looping_wraps_and_pitch_scales_the_rate() {
        let mut m = mixer();
        m.add_clip(1, ramp_clip(100, 1000));
        source_with(&mut m, 7, 1, |p| {
            p.flags = source_flags::LOOP;
            p.pitch = 2.0;
        });
        play(&mut m, 7, command::PLAY, 0.0);
        m.advance(70);
        let state = m.source_state(7);
        assert_eq!(state.main, voice_state::PLAYING);
        assert_eq!(state.position, 40.0);
    }

    #[test]
    fn a_clip_at_another_rate_is_resampled() {
        let mut m = mixer();
        m.add_clip(1, ramp_clip(100, 500));
        source_with(&mut m, 7, 1, |_| {});
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; 3 * 2];
        m.render(&mut out, 2);
        // Half a source frame per output frame, interpolated.
        assert!((out[2] - 0.005 * mono_gain(1)).abs() < 1e-6);
        assert_eq!(m.source_state(7).position, 1.5);
        // 100 frames at 500 Hz last 200 output frames.
        m.advance(196);
        assert_eq!(m.source_state(7).main, voice_state::PLAYING);
        m.advance(1);
        assert_eq!(m.source_state(7).main, voice_state::NONE);
    }

    #[test]
    fn negative_pitch_plays_backwards_from_the_end() {
        let mut m = mixer();
        m.add_clip(1, ramp_clip(100, 1000));
        source_with(&mut m, 7, 1, |p| p.pitch = -1.0);
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; 10 * 2];
        m.render(&mut out, 2);
        assert_eq!(m.source_state(7).position, 90.0);
        assert!(
            (out[5 * 2] - 0.95 * mono_gain(5)).abs() < 1e-6,
            "{}",
            out[5 * 2]
        );
        m.advance(91);
        assert_eq!(m.source_state(7).main, voice_state::NONE);
    }

    #[test]
    fn scheduled_play_starts_on_its_frame() {
        let mut m = mixer();
        m.add_clip(1, Clip::new(1, 1000, vec![1.0; 50]));
        source_with(&mut m, 7, 1, |_| {});
        play(&mut m, 7, command::PLAY, 0.105);
        assert_eq!(m.source_state(7).main, voice_state::SCHEDULED);
        let mut out = vec![0.0; 110 * 2];
        m.render(&mut out, 2);
        assert_eq!(out[104 * 2], 0.0);
        // The complete Native scheduled controls start at full gain after silent lead-in.
        assert_eq!(out[105 * 2], mono_gain(105));
        assert_eq!(out[106 * 2], mono_gain(106));
        assert_eq!(m.source_state(7).main, voice_state::PLAYING);
        assert_eq!(m.source_state(7).position, 5.0);
        // A scheduled end stops it on its frame.
        play(&mut m, 7, command::SET_SCHEDULED_END, 0.120);
        m.render(&mut out[..40], 2);
        assert_eq!(out[9 * 2], mono_gain(119));
        assert_eq!(out[10 * 2], 0.0);
        assert_eq!(m.source_state(7).main, voice_state::NONE);
    }

    #[test]
    fn scheduled_start_edits_follow_audio_update_publication() {
        for measured in [false, true] {
            for restart in [false, true] {
                for edit_after_update in [false, true] {
                    let mut m = Mixer::new(MixerConfig {
                        sample_rate: 32000,
                        buffer_size: 97,
                        ..MixerConfig::default()
                    });
                    if measured {
                        m.output_rules = unbound_compat::AudioOutputRules::for_version(
                            unbound_compat::UnityVersion::new(6000, 0, 71),
                        );
                    }
                    m.defer_voice_submission = true;
                    m.add_clip(1, Clip::new(2, 32000, vec![0.25; 800]));
                    source_with(&mut m, 7, 1, |_| {});
                    play(&mut m, 7, command::PLAY, 300.75 / 32000.0);
                    if restart {
                        play(&mut m, 7, command::PLAY, 300.75 / 32000.0);
                    }
                    if edit_after_update {
                        m.update_suspension();
                    }
                    play(&mut m, 7, command::SET_SCHEDULED_START, 100.75 / 32000.0);
                    play(&mut m, 7, command::SET_SCHEDULED_END, 350.75 / 32000.0);
                    m.update_suspension();
                    let mut out = vec![0.0; 800];
                    m.render(&mut out, 2);
                    let first = out.chunks_exact(2).position(|frame| frame[0] != 0.0);
                    let expected = if !measured {
                        101
                    } else if edit_after_update {
                        100
                    } else {
                        300
                    };
                    assert_eq!(first, Some(expected));
                    assert_eq!(out[expected * 2], 0.25);
                    assert_eq!(out[349 * 2], 0.25);
                    assert_eq!(out[350 * 2], 0.0);
                    assert_eq!(m.source_state(7).main, voice_state::NONE);
                }
            }
        }
    }

    #[test]
    fn fractional_delays_count_whole_frames_from_the_current_clock() {
        for measured in [false, true] {
            let mut m = Mixer::new(MixerConfig {
                sample_rate: 32000,
                buffer_size: 97,
                ..MixerConfig::default()
            });
            if measured {
                m.output_rules = unbound_compat::AudioOutputRules::for_version(
                    unbound_compat::UnityVersion::new(6000, 0, 71),
                );
            }
            m.advance(17);
            m.add_clip(1, Clip::new(2, 32000, vec![0.25; 400]));
            source_with(&mut m, 7, 1, |_| {});
            play(&mut m, 7, command::PLAY, -100.75 / 32000.0);
            let mut out = vec![0.0; 300];
            m.render(&mut out, 2);
            let first = out.chunks_exact(2).position(|frame| frame[0] != 0.0);
            let expected = if measured { 100 } else { 101 };
            assert_eq!(first, Some(expected));
            assert_eq!(out[expected * 2], 0.25);
            assert_eq!(m.source_state(7).position, (150 - expected) as f64);
        }
    }

    #[test]
    fn delayed_play_counts_from_now() {
        let mut m = mixer();
        m.add_clip(1, Clip::new(1, 1000, vec![1.0; 50]));
        source_with(&mut m, 7, 1, |_| {});
        m.advance(30);
        play(&mut m, 7, command::PLAY, -0.02);
        m.advance(19);
        assert_eq!(m.source_state(7).main, voice_state::SCHEDULED);
        m.advance(1);
        assert_eq!(m.source_state(7).main, voice_state::PLAYING);
    }

    #[test]
    fn pause_holds_the_position_and_play_resumes() {
        let mut m = mixer();
        m.add_clip(1, ramp_clip(100, 1000));
        source_with(&mut m, 7, 1, |_| {});
        play(&mut m, 7, command::PLAY, 0.0);
        m.advance(20);
        play(&mut m, 7, command::PAUSE, 0.0);
        m.advance(20);
        assert_eq!(m.source_state(7).main, voice_state::PAUSED);
        assert_eq!(m.source_state(7).position, 20.0);
        play(&mut m, 7, command::PLAY, 0.0);
        m.advance(10);
        assert_eq!(m.source_state(7).position, 30.0);
        // Play while playing restarts.
        play(&mut m, 7, command::PLAY, 0.0);
        assert_eq!(m.source_state(7).position, 0.0);
    }

    #[test]
    fn seeking_while_stopped_sets_where_play_starts() {
        let mut m = mixer();
        m.add_clip(1, ramp_clip(100, 1000));
        source_with(&mut m, 7, 1, |_| {});
        play(&mut m, 7, command::SEEK, 40.0);
        assert_eq!(m.source_state(7).position, 40.0);
        play(&mut m, 7, command::PLAY, 0.0);
        m.advance(10);
        assert_eq!(m.source_state(7).position, 50.0);
        play(&mut m, 7, command::STOP, 0.0);
        assert_eq!(m.source_state(7).position, 0.0);
    }

    #[test]
    fn one_shots_mix_on_top_and_end_by_themselves() {
        let mut m = mixer();
        m.add_clip(1, Clip::new(1, 1000, vec![0.25; 100]));
        m.add_clip(2, Clip::new(1, 1000, vec![0.5; 10]));
        source_with(&mut m, 7, 1, |_| {});
        play(&mut m, 7, command::PLAY, 0.0);
        m.command(
            7,
            &AudioSourceCommand {
                kind: command::PLAY_ONE_SHOT,
                clip: 2,
                volume_scale: 0.5,
                ..Default::default()
            },
        );
        let mut out = vec![0.0; 20 * 2];
        m.render(&mut out, 2);
        assert_eq!(out[5 * 2], 0.5 * mono_gain(5));
        assert_eq!(out[15 * 2], 0.25 * mono_gain(15));
        assert_eq!(m.source_state(7).one_shots, 0);
    }

    #[test]
    fn volume_mute_groups_and_listener_volume_scale_the_output() {
        let mut m = mixer();
        m.add_clip(1, Clip::new(1, 1000, vec![1.0; 100]));
        source_with(&mut m, 7, 1, |p| {
            p.volume = 0.5;
            p.group = 3;
        });
        m.update_group(3, 0.5, 1.0);
        m.listener_volume = 0.5;
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; 4];
        m.render(&mut out, 2);
        assert_eq!(out[2], 0.125 * mono_gain(1));
        source_with(&mut m, 7, 1, |p| {
            p.volume = 0.5;
            p.group = 3;
            p.flags = source_flags::IGNORE_LISTENER_VOLUME;
        });
        m.render(&mut out, 2);
        assert_eq!(out[2], 0.25 * mono_gain(3));
        source_with(&mut m, 7, 1, |p| p.flags = source_flags::MUTE);
        m.render(&mut out, 2);
        assert_eq!(out[2], 0.0);
        // Muted sources keep playing.
        assert_eq!(m.source_state(7).position, 6.0);
    }

    #[test]
    fn listener_pause_holds_sources_unless_they_ignore_it() {
        let mut m = mixer();
        m.add_clip(1, ramp_clip(100, 1000));
        source_with(&mut m, 7, 1, |_| {});
        source_with(&mut m, 8, 1, |p| {
            p.flags = source_flags::IGNORE_LISTENER_PAUSE
        });
        play(&mut m, 7, command::PLAY, 0.0);
        play(&mut m, 8, command::PLAY, 0.0);
        m.listener_paused = true;
        m.advance(10);
        assert_eq!(m.source_state(7).position, 0.0);
        assert_eq!(m.source_state(8).position, 10.0);
    }

    #[test]
    fn sources_beyond_the_real_voice_count_go_virtual() {
        let mut m = Mixer::new(MixerConfig {
            sample_rate: 1000,
            real_voices: 1,
            ..MixerConfig::default()
        });
        m.add_clip(1, Clip::new(1, 1000, vec![1.0; 100]));
        source_with(&mut m, 7, 1, |p| p.priority = 200);
        source_with(&mut m, 8, 1, |p| p.priority = 0);
        play(&mut m, 7, command::PLAY, 0.0);
        play(&mut m, 8, command::PLAY, 0.0);
        let mut out = vec![0.0; 4];
        m.render(&mut out, 2);
        assert_eq!(out[2], mono_gain(1));
        assert_eq!(m.source_state(7).is_virtual, 1);
        assert_eq!(m.source_state(8).is_virtual, 0);
        // Virtual voices still advance.
        assert_eq!(m.source_state(7).position, 2.0);
    }

    #[test]
    fn clip_data_wraps_around() {
        let mut m = mixer();
        m.add_clip(1, Clip::new(2, 1000, vec![0.0, 1.0, 2.0, 3.0, 4.0, 5.0]));
        let mut data = [0.0; 4];
        assert!(m.clip_data(1, 2, &mut data, false));
        assert_eq!(data, [4.0, 5.0, 0.0, 1.0]);
        let mut data = [9.0, 9.0];
        assert!(m.clip_data(1, 1, &mut data, true));
        assert_eq!(
            m.clip_store.read().unwrap().clip(1).unwrap().samples,
            [0.0, 1.0, 9.0, 9.0, 4.0, 5.0]
        );
    }

    #[test]
    fn output_data_returns_the_latest_samples() {
        let mut m = mixer();
        m.add_clip(1, ramp_clip(100, 1000));
        source_with(&mut m, 7, 1, |p| p.flags = source_flags::KEEP_OUTPUT);
        play(&mut m, 7, command::PLAY, 0.0);
        m.advance(10);
        let mut out = [0.0; 4];
        assert!(m.output_data(7, 0, &mut out, -1));
        assert_eq!(
            out,
            [
                mono_sample(0.06, 6),
                mono_sample(0.07, 7),
                mono_sample(0.08, 8),
                mono_sample(0.09, 9)
            ]
        );
        assert!(m.output_data(0, 1, &mut out, -1));
        assert_eq!(out[3], mono_sample(0.09, 9));
    }

    #[test]
    fn gain_changes_ramp_over_a_block() {
        let mut m = mixer();
        m.add_clip(1, Clip::new(1, 1000, vec![1.0; 1000]));
        source_with(&mut m, 7, 1, |_| {});
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; 4 * 2];
        m.render(&mut out, 2);
        source_with(&mut m, 7, 1, |p| p.volume = 0.0);
        m.render(&mut out, 2);
        assert_eq!(out[0], 0.75 * mono_gain(4));
        assert_eq!(out[3 * 2], 0.0);
    }
    fn filter_group(handle: u64, parent: u64, kind: &str) -> GroupSpec {
        serde_json::from_value(serde_json::json!({
            "handle": handle, "parent": parent, "muted": false, "bypass": false,
            "effects": [{ "id": format!("effect-{handle}"), "kind": kind,
                "cutoff": 1000.0, "resonance": 1.0 }]
        }))
        .unwrap()
    }

    #[test]
    fn routed_voice_submission_waits_for_an_audio_update_without_shifting_the_clip() {
        let mut m = Mixer::new(MixerConfig::default());
        let mut group = filter_group(3, 0, "Attenuation");
        group.mixer = 3;
        group.effects[0].gain = 1.0;
        m.configure_group(group).unwrap();
        m.add_clip(1, Clip::new(2, 48000, vec![0.125; 4096 * 2]));
        source_with(&mut m, 7, 1, |p| p.group = 3);
        play(&mut m, 7, command::PLAY, 0.0);
        let mut output = vec![0.0; 2048];
        for _ in 0..10 {
            m.render(&mut output, 2);
        }
        assert!(output.iter().all(|x| *x == 0.0));
        assert_eq!(m.source_state(7).main, voice_state::PLAYING);
        assert_eq!(m.source_state(7).position, 0.0);
        m.update_suspension();
        m.render(&mut output, 2);
        assert!(output.iter().any(|x| *x > 0.1));
        assert_eq!(m.source_state(7).position, 1024.0);
    }

    #[test]
    fn captured_listener_delivery_uses_dsp_buffers_and_preserves_pcm_and_partial_suffixes() {
        use std::cell::RefCell;
        thread_local! { static SIZES: RefCell<Vec<i32>> = const { RefCell::new(Vec::new()) }; }
        extern "C" fn listener(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            if kind != callback::LISTENER_FILTER {
                return;
            }
            SIZES.with(|sizes| sizes.borrow_mut().push(frames));
            let values =
                unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
            for value in values {
                *value *= 0.5;
            }
        }
        fn prepared() -> Mixer {
            let mut m = Mixer::new(MixerConfig::default());
            m.add_clip(1, Clip::new(2, 48000, vec![0.25; 8192 * 2]));
            source_with(&mut m, 7, 1, |_| {});
            play(&mut m, 7, command::PLAY, 0.0);
            m
        }
        let mut control = prepared();
        let mut expected = vec![0.0; 4096];
        control.render(&mut expected, 2);
        for sample in &mut expected {
            *sample = capture::pcm16(*sample * 0.5);
        }
        let mut m = prepared();
        m.set_callback(Some(listener));
        m.listener_filter = true;
        let output = m.capture(4097, Vec::new()).unwrap();
        assert_eq!(output.samples, expected);
        assert_eq!(m.frames(), 2048);
        SIZES.with(|sizes| assert_eq!(*sizes.borrow(), [1024, 1024]));
        // The capture frontier does not alter the device/direct DSP callback path.
        m.render(&mut vec![0.0; 512], 2);
        SIZES.with(|sizes| assert_eq!(*sizes.borrow(), [1024, 1024, 256]));
    }

    #[test]
    fn listener_components_interleave_three_scripts_without_changing_callback_periods() {
        use std::cell::RefCell;
        thread_local! { static CALLS: RefCell<Vec<(usize, i32)>> = const { RefCell::new(Vec::new()) }; }
        extern "C" fn scripts(
            kind: i32,
            handle: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            arg: i64,
        ) {
            if kind != callback::LISTENER_FILTER {
                return;
            }
            assert_eq!(handle, 73);
            let first = if arg == 0 {
                0
            } else {
                (arg as u32 - 1) as usize
            };
            let end = if arg == 0 {
                3
            } else {
                ((arg >> 32) as usize).min(3)
            };
            let output =
                unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
            for script in first..end {
                CALLS.with(|calls| calls.borrow_mut().push((script, frames)));
                match script {
                    0 => {
                        output.fill(0.0);
                        for channel in 0..channels as usize {
                            output[10 * channels as usize + channel] =
                                if channel % 2 == 0 { 1.0 } else { 0.0 };
                        }
                    }
                    1 => output.iter_mut().for_each(|value| *value = -*value + 1.0),
                    2 => output
                        .iter_mut()
                        .for_each(|value| *value = *value * 0.25 - 0.03125),
                    _ => unreachable!(),
                }
            }
        }
        for period in [97_usize, 600] {
            for mode in [
                speaker_mode::MONO,
                speaker_mode::STEREO,
                speaker_mode::MODE_5POINT1,
            ] {
                for capture in [false, true] {
                    CALLS.with(|calls| calls.borrow_mut().clear());
                    let mut mixer = Mixer::new(MixerConfig {
                        sample_rate: 32000,
                        buffer_size: period as u32,
                        speaker_mode: mode,
                        ..Default::default()
                    });
                    mixer.surround_effects = true;
                    mixer.listener_chain_measured = true;
                    mixer.listener_plan = 73;
                    mixer.listener_filter = true;
                    mixer.set_callback(Some(scripts));
                    let descriptor = |id, before| AudioFilterDescriptor {
                        delay: 1.0,
                        decay: 0.0,
                        dry_mix: 0.0,
                        wet_mix: 1.0,
                        ..component(id, filter_kind::ECHO, filter_stage::listener(before))
                    };
                    mixer.update_listener_filters(
                        Ok(vec![descriptor(1, 1), descriptor(2, 2)]),
                        true,
                        true,
                    );
                    let channels = mixer.config.output_channels();
                    let segments: Vec<usize> = if capture {
                        vec![period]
                    } else {
                        (0..period)
                            .step_by(BLOCK)
                            .map(|first| BLOCK.min(period - first))
                            .collect()
                    };
                    let mut output = vec![0.0; period * channels];
                    for repeat in 0..2 {
                        if capture {
                            mixer.render_capture_block(&mut output);
                        } else {
                            mixer.render(&mut output, channels);
                        }
                        let mut first = 0;
                        for &frames in &segments {
                            for frame in 0..frames {
                                for channel in 0..channels {
                                    let baseline = if repeat == 0 && first + frame < 32 {
                                        -0.03125
                                    } else {
                                        0.21875
                                    };
                                    let expected = baseline
                                        - if frame == 74 && channel % 2 == 0 {
                                            0.25
                                        } else {
                                            0.0
                                        };
                                    assert!(
                                        (output[(first + frame) * channels + channel] - expected)
                                            .abs()
                                            < 1e-6,
                                        "period {period}, mode {mode}, capture {capture}, repeat {repeat}, frame {}, channel {channel}: {} != {expected}",
                                        first + frame,
                                        output[(first + frame) * channels + channel]
                                    );
                                }
                            }
                            first += frames;
                        }
                    }
                    let expected: Vec<_> = (0..2)
                        .flat_map(|_| {
                            segments.iter().flat_map(|&frames| {
                                (0..3).map(move |script| (script, frames as i32))
                            })
                        })
                        .collect();
                    CALLS.with(|calls| assert_eq!(*calls.borrow(), expected));
                }
            }
        }
    }

    /// The last output frame of a playing constant clip once the voice ramps are over.
    fn settled(config: MixerConfig, clip: Clip, f: impl FnOnce(&mut SourceParams)) -> Vec<f32> {
        let channels = config.output_channels();
        let mut m = Mixer::new(config);
        m.add_clip(1, clip);
        source_with(&mut m, 7, 1, f);
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; 2048 * channels];
        m.render(&mut out, channels);
        out[out.len() - channels..].to_vec()
    }

    #[test]
    fn mono_output_mixes_each_source_into_one_lane_before_the_graph() {
        let mono = MixerConfig {
            speaker_mode: 1,
            ..MixerConfig::default()
        };
        let stereo_clip = || Clip::new(2, 48000, [0.5, 0.25].repeat(4096));
        let mono_clip = || Clip::new(1, 48000, vec![0.5; 4096]);
        let measured = |pan: f32, volume: f32| {
            move |p: &mut SourceParams| {
                p.flags |= source_flags::SPATIAL_STEREO;
                p.pan_stereo = pan;
                p.volume = volume;
            }
        };
        // Stereo clips: 0.707 per channel of the panned pair, not the 1/2 of a final downmix.
        assert_eq!(
            settled(mono, stereo_clip(), measured(0.0, 1.0)),
            [0.707 * 0.5 + 0.707 * 0.25]
        );
        assert_eq!(
            settled(mono, stereo_clip(), measured(-0.5, 1.0)),
            [0.707 * 0.5 + 0.707 * 0.5 * 0.25]
        );
        // Mono clips keep their level whatever the 2D pan, and scale linearly with volume.
        for pan in [-1.0, -0.5, 0.0, 0.5, 1.0] {
            for volume in [1.0, 0.5] {
                let level = settled(mono, mono_clip(), measured(pan, volume))[0];
                assert!(
                    (level - 0.5 * volume).abs() <= 1e-7,
                    "{pan} {volume}: {level}"
                );
                // The unmeasured spatial path pans mono clips by equal power: the same length.
                let level = settled(mono, mono_clip(), |p| {
                    p.pan_stereo = pan;
                    p.volume = volume;
                })[0];
                assert!(
                    (level - 0.5 * volume).abs() <= 1e-6,
                    "{pan} {volume}: {level}"
                );
            }
        }
        // Stereo output is unchanged.
        assert_eq!(
            settled(MixerConfig::default(), stereo_clip(), measured(0.0, 1.0)),
            [0.5, 0.25]
        );
    }

    #[test]
    fn multichannel_outputs_carry_the_front_pair_and_silent_channels() {
        for (mode, channels) in [(3, 4), (4, 5), (5, 6), (6, 8)] {
            let config = MixerConfig {
                speaker_mode: mode,
                ..MixerConfig::default()
            };
            assert_eq!(config.output_channels(), channels);
            let frame = settled(
                config,
                Clip::new(2, 48000, [0.5, 0.25].repeat(4096)),
                |_| {},
            );
            let mut expected = vec![0.0; channels];
            expected[..2].copy_from_slice(&[0.5, 0.25]);
            assert_eq!(frame, expected, "mode {mode}");
        }
    }

    #[test]
    fn audio_renderer_buffers_and_group_sinks_use_the_output_layout() {
        for (mode, channels) in [(1, 1), (2, 2), (3, 4), (5, 6), (6, 8)] {
            let config = MixerConfig {
                speaker_mode: mode,
                ..MixerConfig::default()
            };
            let mut m = Mixer::new(config);
            let mut group = filter_group(3, 0, "Attenuation");
            group.mixer = 3;
            group.effects[0].gain = 1.0;
            m.configure_group(group).unwrap();
            m.add_clip(1, Clip::new(2, 48000, [0.5, 0.25].repeat(8192)));
            source_with(&mut m, 7, 1, |p| {
                p.group = 3;
                p.flags |= source_flags::SPATIAL_STEREO;
            });
            play(&mut m, 7, command::PLAY, 0.0);
            m.update_suspension();
            // One whole DSP buffer plus a partial one, which stays untouched.
            let length = (1024 + 100) * channels;
            let output = m
                .capture(
                    length,
                    vec![capture::SinkRequest {
                        handle: 3,
                        length,
                        exclude_from_mix: false,
                    }],
                )
                .unwrap();
            assert_eq!(output.samples.len(), 1024 * channels, "mode {mode}");
            assert_eq!(
                output.sinks[0].samples.len(),
                1024 * channels,
                "mode {mode}"
            );
            let front = if mode == 1 {
                vec![0.707 * 0.5 + 0.707 * 0.25]
            } else {
                vec![0.5, 0.25]
            };
            let last = &output.sinks[0].samples[1023 * channels..];
            assert_eq!(&last[..front.len()], &front[..], "mode {mode}");
            assert!(last[front.len()..].iter().all(|v| *v == 0.0), "mode {mode}");
            let device = &output.samples[1023 * channels..];
            let pcm: Vec<f32> = front.iter().map(|v| capture::pcm16(*v)).collect();
            assert_eq!(&device[..front.len()], &pcm[..], "mode {mode}");
        }
    }

    #[test]
    fn muted_sibling_does_not_keep_a_quiet_mixer_awake() {
        let mut m = Mixer::new(MixerConfig::default());
        let mut echo = filter_group(3, 4, "Echo");
        echo.mixer = 4;
        echo.effects[0].delay = 5000.0;
        m.configure_group(echo).unwrap();
        let mut master = filter_group(4, 0, "Attenuation");
        master.mixer = 4;
        master.enable_suspend = true;
        master.suspend_threshold = 0.0001;
        master.effects[0].gain = 1.0;
        m.configure_group(master).unwrap();
        let mut muted = filter_group(5, 4, "Attenuation");
        muted.mixer = 4;
        muted.muted = true;
        muted.effects[0].gain = 1.0;
        m.configure_group(muted).unwrap();
        let mut input = vec![0.0; 4096 * 2];
        input[2048 * 2] = 0.25;
        input[3072 * 2 + 1] = -0.125;
        m.add_clip(1, Clip::new(2, 48000, input));
        m.add_clip(2, Clip::new(2, 48000, vec![0.01; 2048]));
        source_with(&mut m, 7, 1, |p| p.group = 3);
        source_with(&mut m, 8, 2, |p| {
            p.group = 5;
            p.flags = source_flags::LOOP;
        });
        play(&mut m, 7, command::PLAY, 0.0);
        play(&mut m, 8, command::PLAY, 0.0);
        for _ in 0..70 {
            m.update_suspension();
            m.advance(1024);
        }
        assert!(m.group_nodes[&4].suspended);
        assert_eq!(m.group_nodes[&3].rendered, 50 * 1024);
        assert_eq!(m.source_state(8).main, voice_state::PLAYING);
        assert_eq!(m.source_state(8).is_virtual, 0);
        assert_eq!(m.source_state(7).is_virtual, 1);
    }

    #[test]
    fn remote_sized_packets_observe_each_dsp_rms_window() {
        fn prepared() -> Mixer {
            let mut mixer = Mixer::new(MixerConfig::default());
            let mut root = filter_group(3, 0, "Echo");
            root.mixer = 3;
            root.enable_suspend = true;
            root.suspend_threshold = 0.01;
            root.effects[0].delay = 100.0;
            root.effects[0].decay = 1.0;
            mixer.configure_group(root).unwrap();
            let mut input = vec![0.0; (1024 + 4800) * 2];
            input[1024 * 2..].fill(0.00999);
            mixer.add_clip(1, Clip::new(2, 48000, input));
            source_with(&mut mixer, 7, 1, |p| p.group = 3);
            play(&mut mixer, 7, command::PLAY, 0.0);
            mixer.update_suspension();
            mixer.render(&mut vec![0.0; 6144 * 2], 2);
            assert!(mixer.sources[&7].main.is_none());
            mixer
        }
        let mut dsp = prepared();
        let mut remote = prepared();
        for (mixer, packet) in [(&mut dsp, 1024), (&mut remote, 480)] {
            for _ in 0..(61440 / packet) {
                mixer.update_suspension();
                mixer.render(&mut vec![0.0; packet * 2], 2);
            }
            assert!(mixer.group_nodes[&3].suspended, "packet={packet}");
        }
        assert_eq!(
            dsp.group_nodes[&3].last_active,
            remote.group_nodes[&3].last_active
        );
    }

    #[test]
    fn scripts_receive_the_output_layout_channels() {
        use std::cell::Cell;
        thread_local! {
            static GENERATED: Cell<i32> = const { Cell::new(0) };
            static HEARD: Cell<i32> = const { Cell::new(0) };
        }
        // A clipless generator writes 0.25/-0.125 on its first two channels; the listener
        // writes 0.125 into channel 4 when the layout has one.
        extern "C" fn script(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            let data =
                unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
            let channels = channels as usize;
            if kind == callback::SOURCE_FILTER {
                GENERATED.with(|c| c.set(channels as i32));
                for frame in data.chunks_exact_mut(channels) {
                    frame[0] += 0.25;
                    if channels > 1 {
                        frame[1] -= 0.125;
                    }
                }
            } else if kind == callback::LISTENER_FILTER {
                HEARD.with(|c| c.set(channels as i32));
                if channels > 4 {
                    for frame in data.chunks_exact_mut(channels) {
                        frame[4] += 0.125;
                    }
                }
            }
        }
        for (mode, channels, front) in [
            (speaker_mode::MONO, 1, vec![0.25]),
            (speaker_mode::STEREO, 2, vec![0.25, -0.125]),
            (speaker_mode::MODE_5POINT1, 6, vec![0.25, -0.125]),
        ] {
            let mut m = Mixer::new(MixerConfig {
                speaker_mode: mode,
                ..MixerConfig::default()
            });
            m.set_callback(Some(script));
            m.listener_filter = true;
            source_with(&mut m, 7, 0, |p| p.flags = source_flags::FILTER);
            play(&mut m, 7, command::PLAY, 0.0);
            let output = m.capture(4096 * channels, Vec::new()).unwrap();
            assert_eq!(GENERATED.with(Cell::get), channels as i32, "mode {mode}");
            assert_eq!(HEARD.with(Cell::get), channels as i32, "mode {mode}");
            let last = &output.samples[output.samples.len() - channels..];
            let mut expected = vec![0.0; channels];
            expected[..front.len()].copy_from_slice(&front);
            if channels > 4 {
                expected[4] = 0.125;
            }
            let expected: Vec<f32> = expected.into_iter().map(capture::pcm16).collect();
            assert_eq!(last, &expected[..], "mode {mode}");
        }
    }

    #[test]
    fn extra_channels_run_through_their_groups() {
        // A mono 2D clip in 5.1 reaches LFE at unity; the group's attenuation applies to it
        // through the lane's own effect instance, and the group sink holds all six channels.
        let config = MixerConfig {
            speaker_mode: speaker_mode::MODE_5POINT1,
            ..MixerConfig::default()
        };
        let mut m = Mixer::new(config);
        let mut group = filter_group(3, 0, "Attenuation");
        group.mixer = 3;
        group.effects[0].gain = 0.5;
        m.configure_group(group).unwrap();
        assert_eq!(m.group_nodes[&3].lanes.len(), 2);
        m.add_clip(1, Clip::new(1, 48000, vec![0.5; 8192]));
        source_with(&mut m, 7, 1, |p| {
            p.group = 3;
            p.flags |= source_flags::SPATIAL_STEREO;
        });
        play(&mut m, 7, command::PLAY, 0.0);
        m.update_suspension();
        let length = 2048 * 6;
        let output = m
            .capture(
                length,
                vec![capture::SinkRequest {
                    handle: 3,
                    length,
                    exclude_from_mix: false,
                }],
            )
            .unwrap();
        let sink = &output.sinks[0].samples[length - 6..];
        let front = 0.5f32.sqrt() * 0.5 * 0.5;
        assert!(
            (sink[0] - front).abs() < 1e-6 && (sink[1] - front).abs() < 1e-6,
            "{sink:?}"
        );
        assert_eq!(sink[3], 0.25, "{sink:?}");
        assert_eq!([sink[2], sink[4], sink[5]], [0.0; 3]);
        let device = &output.samples[length - 6..];
        assert_eq!(device[3], capture::pcm16(0.25));
    }

    #[test]
    fn first_script_renders_after_play_allocate_nothing() {
        extern "C" fn script(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            if kind == callback::SOURCE_FILTER {
                let data =
                    unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
                data.iter_mut().for_each(|v| *v += 0.125);
            }
        }
        for mode in [
            speaker_mode::STEREO,
            speaker_mode::MONO,
            speaker_mode::MODE_5POINT1,
        ] {
            let mut m = Mixer::new(MixerConfig {
                speaker_mode: mode,
                ..MixerConfig::default()
            });
            m.set_callback(Some(script));
            m.add_clip(1, Clip::new(2, 48000, vec![0.25; 8192 * 2]));
            // A clipless generator and a clip source with a script.
            source_with(&mut m, 7, 0, |p| p.flags = source_flags::FILTER);
            source_with(&mut m, 8, 1, |p| p.flags = source_flags::FILTER);
            let channels = m.config.output_channels();
            let mut out = vec![0.0; 2048 * channels];
            for round in 0..2 {
                play(&mut m, 7, command::PLAY, 0.0);
                play(&mut m, 8, command::PLAY, 0.0);
                crate::tests::allocations::start();
                m.render(&mut out, channels);
                let allocations = crate::tests::allocations::finish();
                assert_eq!(allocations, 0, "mode {mode}, round {round}");
                assert!(out.iter().any(|v| *v != 0.0));
                play(&mut m, 7, command::STOP, 0.0);
                play(&mut m, 8, command::STOP, 0.0);
            }
        }
    }

    #[test]
    fn narrower_layouts_leave_the_other_device_channels_silent() {
        let mut m = Mixer::new(MixerConfig {
            speaker_mode: speaker_mode::MODE_7POINT1,
            ..MixerConfig::default()
        });
        m.add_clip(1, Clip::new(1, 48000, vec![0.5; 48000]));
        source_with(&mut m, 7, 1, |p| {
            p.flags |= source_flags::SPATIAL_STEREO | source_flags::LOOP;
            p.spatial_blend = 1.0;
            p.position = Vector3 {
                x: -2.0,
                y: 0.0,
                z: 0.0,
            };
        });
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; 1024 * 8];
        m.render(&mut out, 8);
        assert!(
            out[out.len() - 8..][6] != 0.0,
            "{:?}",
            &out[out.len() - 8..]
        );
        m.reconfigure(MixerConfig {
            speaker_mode: speaker_mode::QUAD,
            ..m.config
        })
        .unwrap();
        // An eight-channel device playing quad: channels 4..8 stay silent.
        m.render(&mut out, 8);
        assert!(
            out.chunks_exact(8)
                .all(|frame| frame[4..].iter().all(|v| *v == 0.0))
        );
    }

    #[test]
    fn linked_effects_apply_one_gain_to_every_channel() {
        // A mono 2D clip in 5.1: front pair at sqrt(1/2), LFE at unity. A compressor over
        // the group keeps that ratio because one gain serves every channel.
        let mut m = Mixer::new(MixerConfig {
            speaker_mode: speaker_mode::MODE_5POINT1,
            ..MixerConfig::default()
        });
        let mut group = filter_group(3, 0, "Compressor");
        group.mixer = 3;
        group.effects[0].compressor = Some(super::super::compressor::CompressorSpec {
            threshold: -30.0,
            attack: 1.0,
            release: 50.0,
            makeup_gain: 0.0,
        });
        m.configure_group(group).unwrap();
        m.add_clip(1, Clip::new(1, 48000, vec![0.5; 48000]));
        source_with(&mut m, 7, 1, |p| {
            p.group = 3;
            p.flags |= source_flags::SPATIAL_STEREO;
        });
        play(&mut m, 7, command::PLAY, 0.0);
        m.update_suspension();
        let mut out = vec![0.0; 4096 * 6];
        m.render(&mut out, 6);
        let frame = &out[out.len() - 6..];
        assert!(frame[3] < 0.25, "compressed: {frame:?}");
        assert!(
            (frame[0] / frame[3] - 0.5f32.sqrt()).abs() < 1e-5,
            "{frame:?}"
        );
    }

    #[test]
    fn duck_volume_detects_a_sidechain_on_any_channel() {
        // Quad: the music (a mono 2D clip) is on the front pair only; the voice (a 3D source
        // behind the listener) reaches the rear pair only and feeds the duck through a send.
        fn group(handle: u64, parent: u64, muted: bool, effects: serde_json::Value) -> GroupSpec {
            serde_json::from_value(serde_json::json!({ "handle": handle, "parent": parent,
                "mixer": 1, "muted": muted, "bypass": false, "effects": effects }))
            .unwrap()
        }
        let render = |voice: bool| {
            let mut m = Mixer::new(MixerConfig {
                speaker_mode: speaker_mode::QUAD,
                ..MixerConfig::default()
            });
            m.configure_group(group(
                1,
                0,
                false,
                serde_json::json!([
                { "id": "duck", "kind": "Duck Volume", "duck": { "threshold": -40.0,
                  "ratio": 4.0, "attackTime": 0.0, "releaseTime": 0.0, "makeupGain": 0.0,
                  "knee": 0.0, "sidechainMix": 1.0 } }]),
            ))
            .unwrap();
            m.configure_group(group(
                2,
                1,
                true,
                serde_json::json!([
                { "id": "send", "kind": "Send", "sendTarget": "duck", "sendLevel": 1.0 }]),
            ))
            .unwrap();
            m.add_clip(1, Clip::new(1, 48000, vec![0.25; 48000]));
            source_with(&mut m, 7, 1, |p| {
                p.group = 1;
                p.flags |= source_flags::SPATIAL_STEREO;
            });
            play(&mut m, 7, command::PLAY, 0.0);
            if voice {
                source_with(&mut m, 8, 1, |p| {
                    p.group = 2;
                    p.flags |= source_flags::SPATIAL_STEREO;
                    p.spatial_blend = 1.0;
                    p.position = Vector3 {
                        x: 0.0,
                        y: 0.0,
                        z: -2.0,
                    };
                });
                play(&mut m, 8, command::PLAY, 0.0);
            }
            m.update_suspension();
            let mut out = vec![0.0; 8192 * 4];
            m.render(&mut out, 4);
            out[out.len() - 4..].to_vec()
        };
        let (quiet, ducked) = (render(false), render(true));
        assert!(ducked[0] < quiet[0] * 0.5, "{quiet:?} {ducked:?}");
        assert_eq!(ducked[0], ducked[1]);
        assert_eq!(&ducked[2..], &[0.0, 0.0]);
    }

    #[test]
    fn fold_returns_layout_frames_to_the_two_lanes() {
        let mut stereo = [0.0; 4];
        fold(&[0.5, -0.25], &mut stereo, None);
        assert_eq!(stereo, [0.5, 0.5, -0.25, -0.25]);
        fold(
            &[0.5, -0.25, 1.0, 1.0, 0.125, 0.25, 1.0, 1.0],
            &mut stereo,
            None,
        );
        assert_eq!(stereo, [0.5, -0.25, 0.125, 0.25]);
    }

    #[test]
    fn clipless_generator_keeps_or_wakes_its_mixer_after_silence() {
        use std::cell::Cell;
        thread_local! { static TONE: Cell<bool> = const { Cell::new(false) }; }
        extern "C" fn generator(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            if kind != callback::SOURCE_FILTER {
                return;
            }
            let output =
                unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
            output.fill(TONE.with(|tone| if tone.get() { 0.125 } else { 0.0 }));
        }
        for attach in [0, 80] {
            TONE.with(|tone| tone.set(false));
            let mut mixer = Mixer::new(MixerConfig::default());
            let mut root = filter_group(3, 0, "Attenuation");
            root.mixer = 3;
            root.enable_suspend = true;
            root.suspend_threshold = 0.0001;
            root.effects[0].gain = 1.0;
            mixer.configure_group(root).unwrap();
            mixer.set_callback(Some(generator));
            let mut output = vec![0.0; 2048];
            for block in 0..84 {
                if block == attach {
                    if attach > 0 {
                        assert!(mixer.group_nodes[&3].suspended);
                    }
                    source_with(&mut mixer, 7, 0, |p| {
                        p.group = 3;
                        p.flags = source_flags::FILTER;
                    });
                    play(&mut mixer, 7, command::PLAY, 0.0);
                }
                if block == 82 {
                    TONE.with(|tone| tone.set(true));
                }
                mixer.update_suspension();
                mixer.render(&mut output, 2);
                if block >= attach {
                    assert!(!mixer.group_nodes[&3].suspended);
                }
                assert!(
                    output
                        .iter()
                        .all(|sample| *sample == if block < 83 { 0.0 } else { 0.125 })
                );
            }
        }
    }

    #[test]
    fn clipless_lifecycle_matches_every_native_callback_state_and_sink_sample() {
        use std::cell::RefCell;
        #[derive(Default)]
        struct Trace {
            amplitude: f32,
            calls: u32,
            listener: u32,
            length: usize,
            generated: f32,
            first: f32,
            last: f32,
        }
        thread_local! { static TRACE: RefCell<Trace> = RefCell::new(Trace::default()); }
        extern "C" fn callback(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            let values =
                unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
            TRACE.with(|trace| {
                let mut t = trace.borrow_mut();
                if kind == callback::SOURCE_FILTER {
                    t.calls += 1;
                    t.length = values.len();
                    t.generated = t.amplitude;
                    values.fill(t.amplitude);
                } else if kind == callback::LISTENER_FILTER {
                    t.listener += 1;
                    t.first = values[0];
                    t.last = values[values.len() - 1];
                }
            });
        }
        let reference = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/audiogeneratorlifecycle/Reference/unity-6000.0.71f1");
        // Keep the regression self-contained without adding a decompression dependency.
        let unpack =
            |key: &str| -> Vec<f32> {
                let result = std::process::Command::new("python3").args(["-c",
                "import gzip,sys;sys.stdout.buffer.write(gzip.open(sys.argv[1],'rb').read())"])
                .arg(reference.join(format!("{key}.f32.gz"))).output().unwrap();
                assert!(result.status.success());
                result
                    .stdout
                    .chunks_exact(4)
                    .map(|b| f32::from_le_bytes(b.try_into().unwrap()))
                    .collect()
            };
        let expected_output = unpack("output");
        let expected_sink = unpack("master");
        let expected_trace = unpack("trace");
        let mut m = Mixer::new(MixerConfig::default());
        m.defer_voice_submission = true;
        let mut group = filter_group(3, 0, "Attenuation");
        group.mixer = 3;
        group.effects[0].gain = 1.0;
        m.configure_group(group).unwrap();
        m.listener_filter = true;
        m.set_callback(Some(callback));
        source_with(&mut m, 7, 0, |p| {
            p.group = 3;
            p.flags = source_flags::FILTER;
        });
        TRACE.with(|trace| {
            *trace.borrow_mut() = Trace {
                amplitude: 0.0625,
                ..Default::default()
            }
        });
        for step in 0..23 {
            if matches!(step, 0 | 1 | 2 | 5 | 12 | 15 | 18 | 21) {
                m.update_suspension();
            }
            let command = match step {
                3 | 20 => Some(command::PLAY),
                11 => Some(command::PAUSE),
                14 => Some(command::UNPAUSE),
                17 => Some(command::STOP),
                _ => None,
            };
            if let Some(command) = command {
                play(&mut m, 7, command, 0.0);
            }
            if step == 8 {
                TRACE.with(|trace| trace.borrow_mut().amplitude = 0.125);
            }
            if step == 20 {
                TRACE.with(|trace| trace.borrow_mut().amplitude = 0.25);
            }
            let before = TRACE.with(|trace| {
                let t = trace.borrow();
                (t.calls, t.listener)
            });
            let output = m
                .capture(
                    2048,
                    vec![capture::SinkRequest {
                        handle: 3,
                        length: 2048,
                        exclude_from_mix: false,
                    }],
                )
                .unwrap();
            let state = m.source_state(7);
            let observed = TRACE.with(|trace| {
                let t = trace.borrow();
                [
                    (t.calls - before.0) as f32,
                    (t.listener - before.1) as f32,
                    (state.main == voice_state::PLAYING) as u8 as f32,
                    state.is_virtual as f32,
                    state.position as f32,
                    t.length as f32,
                    t.generated,
                    t.first,
                    t.last,
                ]
            });
            assert_eq!(
                &observed,
                &expected_trace[step * 9..(step + 1) * 9],
                "trace step={step}"
            );
            assert_eq!(
                output.samples,
                expected_output[step * 2048..(step + 1) * 2048],
                "output step={step}"
            );
            let mut sink = vec![-3.0; 2048];
            sink[..output.sinks[0].samples.len()].copy_from_slice(&output.sinks[0].samples);
            assert_eq!(
                sink,
                expected_sink[step * 2048..(step + 1) * 2048],
                "sink step={step}"
            );
        }
    }

    #[test]
    fn source_filter_routes_match_complete_native_one_shots_and_scheduled_windows() {
        use std::cell::RefCell;
        #[derive(Default)]
        struct Trace {
            input: Vec<f32>,
            emitted: Vec<f32>,
            lengths: Vec<usize>,
        }
        thread_local! { static TRACE: RefCell<Trace> = RefCell::new(Trace::default()); }
        extern "C" fn filter(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            if kind != callback::SOURCE_FILTER {
                return;
            }
            let values =
                unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
            TRACE.with(|trace| {
                let mut trace = trace.borrow_mut();
                trace.input.extend_from_slice(values);
                trace.lengths.push(values.len());
                for value in values.iter_mut() {
                    *value = *value * 0.5 + 0.0625;
                }
                trace.emitted.extend_from_slice(values);
            });
        }
        let reference = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/audiogeneratorboundaries/Reference/unity-6000.0.71f1");
        let unpack =
            |key: &str| -> Vec<f32> {
                let result = std::process::Command::new("python3").args(["-c",
                "import gzip,sys;sys.stdout.buffer.write(gzip.open(sys.argv[1],'rb').read())"])
                .arg(reference.join(format!("{key}.f32.gz"))).output().unwrap();
                assert!(result.status.success());
                result
                    .stdout
                    .chunks_exact(4)
                    .map(|b| f32::from_le_bytes(b.try_into().unwrap()))
                    .collect()
            };
        let metadata: serde_json::Value =
            serde_json::from_slice(&std::fs::read(reference.join("capture.json")).unwrap())
                .unwrap();
        for key in [
            "idle",
            "shotPlain",
            "shotFilter",
            "generator",
            "generatorShot",
            "startInside",
            "endInside",
            "windowInside",
            "startClipInside",
            "endClipInside",
            "windowClipInside",
        ] {
            TRACE.with(|trace| *trace.borrow_mut() = Trace::default());
            let mut m = Mixer::new(MixerConfig::default());
            let mut master = filter_group(3, 0, "Attenuation");
            master.mixer = 3;
            master.effects[0].gain = 1.0;
            let mut child = filter_group(4, 3, "Attenuation");
            child.mixer = 3;
            child.effects[0].gain = 1.0;
            m.configure_group(master).unwrap();
            m.configure_group(child).unwrap();
            m.set_callback(Some(filter));
            let pcm: Vec<f32> = (0..4096).flat_map(|_| [0.125, -0.25]).collect();
            m.add_clip(1, Clip::new(2, 48000, pcm));
            let backed = key.contains("Clip");
            source_with(&mut m, 7, if backed { 1 } else { 0 }, |p| {
                p.group = 4;
                if key != "shotPlain" {
                    p.flags = source_flags::FILTER;
                }
            });
            assert_eq!(
                m.source_state(7).is_virtual != 0,
                metadata[format!("{key}.events")][0]["virtual"]
                    .as_bool()
                    .unwrap(),
                "initial virtual state {key}"
            );
            if key.ends_with("Inside") {
                let (start, end) = if key.starts_with("start") {
                    (8265.25, 12288.75)
                } else if key.starts_with("end") {
                    (8192.25, 10425.75)
                } else {
                    (8265.25, 8377.75)
                };
                play(&mut m, 7, command::PLAY, start / 48000.0);
                play(&mut m, 7, command::SET_SCHEDULED_END, end / 48000.0);
            } else {
                if key.starts_with("generator") {
                    play(&mut m, 7, command::PLAY, 0.0);
                }
                if matches!(key, "shotPlain" | "shotFilter" | "generatorShot") {
                    m.command(
                        7,
                        &AudioSourceCommand {
                            kind: command::PLAY_ONE_SHOT,
                            clip: 1,
                            volume_scale: 1.0,
                            ..Default::default()
                        },
                    );
                }
            }
            let check_state = |m: &Mixer, phase: &str, block: i64| {
                let event = metadata[format!("{key}.events")]
                    .as_array()
                    .unwrap()
                    .iter()
                    .find(|e| e["phase"] == phase && e["block"] == block)
                    .unwrap();
                let state = m.source_state(7);
                assert_eq!(
                    state.main == voice_state::PLAYING
                        || state.main == voice_state::SCHEDULED
                        || state.one_shots > 0,
                    event["playing"].as_bool().unwrap(),
                    "playing {key} {phase} {block}"
                );
                assert_eq!(
                    state.is_virtual != 0,
                    event["virtual"].as_bool().unwrap(),
                    "virtual {key} {phase} {block}"
                );
                assert_eq!(
                    state.position as i64,
                    event["timeSamples"].as_i64().unwrap(),
                    "position {key} {phase} {block}"
                );
            };
            let mut pcm = Vec::new();
            let mut sinks = [Vec::new(), Vec::new()];
            for block in 0..if key.ends_with("Inside") { 88 } else { 12 } {
                m.update_suspension();
                check_state(&m, "beforeRender", block);
                let result = m
                    .capture(
                        2048,
                        [3, 4]
                            .into_iter()
                            .map(|handle| capture::SinkRequest {
                                handle,
                                length: 2048,
                                exclude_from_mix: false,
                            })
                            .collect(),
                    )
                    .unwrap();
                check_state(&m, "afterRender", block);
                pcm.extend(result.samples);
                for (dest, sink) in sinks.iter_mut().zip(result.sinks) {
                    let mut block = vec![-3.0; 2048];
                    block[..sink.samples.len()].copy_from_slice(&sink.samples);
                    dest.extend(block);
                }
            }
            let check = |actual: &[f32], suffix: &str| {
                let expected = unpack(&format!("{key}.{suffix}"));
                assert_eq!(actual.len(), expected.len(), "length {key}.{suffix}");
                for (i, (a, b)) in actual.iter().zip(expected).enumerate() {
                    assert_eq!(*a, b, "{key}.{suffix} sample {i}");
                }
            };
            check(&pcm, "output");
            for (i, suffix) in ["master", "child"].into_iter().enumerate() {
                check(&sinks[i], suffix);
            }
            TRACE.with(|trace| {
                let trace = trace.borrow();
                assert!(
                    trace.lengths.iter().all(|n| *n == 2048),
                    "callback dimensions {key}"
                );
                check(&trace.input, "input");
                check(&trace.emitted, "emitted");
            });
            if key.ends_with("Inside") {
                assert_eq!(
                    m.source_state(7).main == voice_state::PLAYING,
                    !backed,
                    "completion {key}"
                );
            }
        }
    }

    #[test]
    fn generator_accumulates_independent_one_shots_without_changing_their_gain() {
        use std::cell::Cell;
        thread_local! { static INPUT_ZERO: Cell<bool> = const { Cell::new(true) }; }
        extern "C" fn generate(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            if kind != callback::SOURCE_FILTER {
                return;
            }
            let pcm = unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
            INPUT_ZERO.with(|zero| zero.set(zero.get() && pcm.iter().all(|x| *x == 0.0)));
            for (i, value) in pcm.iter_mut().enumerate() {
                *value = (i % 17) as f32 / 128.0;
            }
        }
        let render = |generator: bool, shots: bool| {
            let mut m = Mixer::new(MixerConfig {
                buffer_size: 512,
                ..Default::default()
            });
            m.set_callback(Some(generate));
            source_with(&mut m, 7, 0, |p| {
                if generator {
                    p.flags = source_flags::FILTER;
                }
            });
            m.add_clip(
                1,
                Clip::new(
                    2,
                    48000,
                    (0..3500).map(|i| (i % 31) as f32 / 64.0).collect(),
                ),
            );
            if generator {
                play(&mut m, 7, command::PLAY, 0.0);
            }
            if shots {
                for scale in [0.375, 0.8125] {
                    m.command(
                        7,
                        &AudioSourceCommand {
                            kind: command::PLAY_ONE_SHOT,
                            clip: 1,
                            volume_scale: scale,
                            ..Default::default()
                        },
                    );
                }
            }
            let mut out = vec![0.0; 4096];
            // Cross callback boundaries using device-sized packets.
            for chunk in out.chunks_mut(480 * 2) {
                m.render(chunk, 2);
            }
            out
        };
        INPUT_ZERO.with(|zero| zero.set(true));
        let generated = render(true, false);
        let shots = render(false, true);
        let combined = render(true, true);
        for ((g, s), actual) in generated.iter().zip(shots).zip(combined) {
            assert!((actual - (g + s)).abs() < 1e-6);
        }
        INPUT_ZERO.with(|zero| assert!(zero.get()));
    }

    #[test]
    fn component_play_distinguishes_pending_restart_from_active_replay() {
        let mut m = Mixer::new(MixerConfig::default());
        m.defer_voice_submission = true;
        m.add_clip(1, Clip::new(2, 48000, vec![0.125; 4096 * 2]));
        source_with(&mut m, 7, 1, |_| {});
        let mut output = vec![0.0; 2048];
        play(&mut m, 7, command::PLAY, 0.0);
        m.render(&mut output, 2);
        assert_eq!(m.source_state(7).position, 0.0);
        play(&mut m, 7, command::PLAY, 0.0);
        m.render(&mut output, 2);
        assert_eq!(m.source_state(7).position, 1024.0);
        m.update_suspension();
        play(&mut m, 7, command::PLAY, 0.0);
        m.render(&mut output, 2);
        assert_eq!(m.source_state(7).position, 0.0);
        assert!(output.iter().all(|x| *x == 0.0));
        play(&mut m, 7, command::STOP, 0.0);
        play(&mut m, 7, command::PLAY, 0.0);
        m.render(&mut output, 2);
        assert_eq!(m.source_state(7).position, 0.0);
        m.update_suspension();
        m.render(&mut output, 2);
        assert_eq!(m.source_state(7).position, 1024.0);
    }

    #[test]
    fn suspension_uses_dsp_time_at_updates_and_preserves_delay_and_sink_storage() {
        let mut m = Mixer::new(MixerConfig::default());
        let mut group = filter_group(3, 4, "Echo");
        group.mixer = 4;
        group.effects[0].delay = 5000.0;
        m.configure_group(group).unwrap();
        m.configure_group(
            serde_json::from_value(serde_json::json!({
                "handle": 4, "parent": 0, "mixer": 4, "enableSuspend": true,
                "suspendThreshold": 0.0001, "muted": false, "bypass": false, "effects": []
            }))
            .unwrap(),
        )
        .unwrap();
        let mut input = vec![0.0; 4096 * 2];
        input[2048 * 2] = 0.25;
        input[3072 * 2 + 1] = -0.125;
        m.add_clip(1, Clip::new(2, 48000, input));
        source_with(&mut m, 7, 1, |p| p.group = 3);
        play(&mut m, 7, command::PLAY, 0.0);
        let mut block = vec![0.0; 2048];
        for _ in 0..384 {
            m.update_suspension();
            m.render(&mut block, 2);
        }
        assert!(m.group_nodes[&4].suspended);
        // The complete Native wake_hold capture freezes after 50 DSP buffers at 48 kHz.
        assert_eq!(m.group_nodes[&3].rendered, 50 * 1024);
        let captured = m
            .capture(
                2048,
                vec![capture::SinkRequest {
                    handle: 4,
                    length: 2048,
                    exclude_from_mix: false,
                }],
            )
            .unwrap();
        assert!(captured.sinks[0].samples.is_empty());
        assert!(captured.samples.iter().all(|x| *x == 0.0));
        m.add_clip(2, Clip::new(2, 48000, vec![0.01; 1024 * 2]));
        source_with(&mut m, 8, 2, |p| {
            p.group = 4;
            p.flags = source_flags::LOOP;
        });
        play(&mut m, 8, command::PLAY, 0.0);
        m.render(&mut block, 2);
        assert!(!m.group_nodes[&4].suspended);
        assert_eq!(m.group_nodes[&3].rendered, 51 * 1024);
        // Neither time without rendering nor repeated graph submissions advance the history.
        for _ in 0..160 {
            m.update_suspension();
        }
        assert_eq!(m.group_nodes[&3].rendered, 51 * 1024);
        let configuration = m.config;
        m.reconfigure(configuration).unwrap();
        assert!(!m.group_nodes[&4].suspended);
        assert_eq!(m.group_nodes[&3].rendered, 0);
    }

    #[test]
    fn group_filters_keep_tails_and_state_across_unchanged_parameter_updates() {
        fn run(update: bool) -> Vec<f32> {
            let mut m = Mixer::new(MixerConfig::default());
            m.configure_group(filter_group(3, 4, "Lowpass")).unwrap();
            m.configure_group(filter_group(4, 0, "Highpass")).unwrap();
            let mut input = vec![0.0; 65 * 2];
            input[64 * 2] = 0.25;
            m.add_clip(1, Clip::new(2, 48000, input));
            source_with(&mut m, 7, 1, |p| p.group = 3);
            play(&mut m, 7, command::PLAY, 0.0);
            let mut out = vec![0.0; 512 * 2];
            m.render(&mut out[..256], 2);
            assert_eq!(m.source_state(7).main, voice_state::NONE);
            if update {
                m.configure_group(filter_group(3, 4, "Lowpass")).unwrap();
            }
            m.render(&mut out[256..], 2);
            assert!(out[256..].iter().any(|x| x.abs() > 1e-6));
            assert!(out.chunks_exact(2).all(|f| f[1] == 0.0));
            out
        }
        assert_eq!(run(false), run(true));
    }

    #[test]
    fn routing_units_after_attenuation_fade_the_group_input_even_when_bypassed() {
        for kind in ["Send", "Receive"] {
            for after in [false, true] {
                for bypass in [false, true] {
                    let mut m = Mixer::new(MixerConfig::default());
                    let attenuation =
                        serde_json::json!({"id": "att", "kind": "Attenuation", "gain": 1.0});
                    let route = serde_json::json!({"id": "route", "kind": kind, "bypass": bypass});
                    let effects = if after {
                        vec![attenuation, route]
                    } else {
                        vec![route, attenuation]
                    };
                    let spec = serde_json::from_value(
                        serde_json::json!({"handle": 1, "parent": 0, "mixer": 1, "muted": false,
                        "bypass": bypass, "effects": effects}),
                    )
                    .unwrap();
                    m.configure_group(spec).unwrap();
                    m.add_clip(1, Clip::new(2, 48000, vec![1.0; 2048]));
                    source_with(&mut m, 2, 1, |p| p.group = 1);
                    play(&mut m, 2, command::PLAY, 0.0);
                    m.update_suspension();
                    let mut out = vec![0.0; 2048];
                    m.render(&mut out, 2);
                    assert_eq!(out[64 * 2], if after { 64.0 / 1024.0 } else { 1.0 });
                    assert_eq!(out[1023 * 2], if after { 1023.0 / 1024.0 } else { 1.0 });
                }
            }
        }
    }

    #[test]
    fn measured_group_startup_accumulates_gain_across_render_chunks() {
        for period in [97, 480, 1024] {
            for measured in [false, true] {
                let mut m = Mixer::new(MixerConfig {
                    buffer_size: period,
                    ..MixerConfig::default()
                });
                let spec = serde_json::from_value(serde_json::json!({
                    "handle": 1, "parent": 0, "mixer": 1, "muted": false,
                    "bypass": false, "inputFadeFromMixer": measured,
                    "effects": [{"id": "att", "kind": "Attenuation", "gain": 1.0},
                        {"id": "send", "kind": "Send", "sendLevel": 0.0}]
                }))
                .unwrap();
                m.configure_group(spec).unwrap();
                let frames = period as usize * 2;
                m.add_clip(1, Clip::new(2, 48000, vec![1.0; frames * 2]));
                source_with(&mut m, 2, 1, |p| p.group = 1);
                play(&mut m, 2, command::PLAY, 0.0);
                m.update_suspension();
                let mut output = vec![0.0; frames * 2];
                for chunk in output.chunks_mut(47 * 2) {
                    m.render(chunk, 2);
                }
                let mut gain = 0.0_f32;
                for frame in 0..frames {
                    let expected = if frame >= period as usize {
                        1.0
                    } else if measured {
                        gain
                    } else {
                        frame as f32 / period as f32
                    };
                    if frame >= 64 {
                        assert_eq!(output[frame * 2], expected, "{period}/{measured}/{frame}");
                        assert_eq!(output[frame * 2 + 1], expected);
                    }
                    gain += 1.0 / period as f32;
                }
                if period == 480 && measured {
                    // This startup value changes the following delay's Q14 input by one step.
                    assert_eq!((output[220 * 2] * 0.03662109375 * 16384.0) as i32, 274);
                }
            }
        }
    }

    #[test]
    fn measured_startup_age_does_not_fade_a_group_first_used_after_its_mixer() {
        let mut m = Mixer::new(MixerConfig::default());
        let root = serde_json::from_value(serde_json::json!({"handle": 1, "parent": 0, "mixer": 1,
            "muted": false, "bypass": false, "inputFadeFromMixer": true,
            "effects": [{"id": "master", "kind": "Attenuation", "gain": 1.0}]}))
        .unwrap();
        m.configure_group(root).unwrap();
        m.add_clip(1, Clip::new(2, 48000, vec![0.25; 8192]));
        source_with(&mut m, 2, 1, |p| p.group = 1);
        play(&mut m, 2, command::PLAY, 0.0);
        m.update_suspension();
        let mut out = vec![0.0; 2048];
        m.render(&mut out, 2);
        let late = serde_json::from_value(serde_json::json!({"handle": 3, "parent": 1, "mixer": 1,
            "muted": false, "bypass": false, "inputFadeFromMixer": true,
            "effects": [{"id": "att", "kind": "Attenuation", "gain": 1.0},
                {"id": "send", "kind": "Send", "sendLevel": 0.0}]}))
        .unwrap();
        m.configure_group(late).unwrap();
        m.add_clip(4, Clip::new(2, 48000, vec![0.5; 2048]));
        source_with(&mut m, 5, 4, |p| p.group = 3);
        play(&mut m, 5, command::PLAY, 0.0);
        m.update_suspension();
        m.render(&mut out, 2);
        assert_eq!(out[64 * 2], 0.75);
        assert_eq!(out[512 * 2], 0.75);
    }

    #[test]
    fn sends_reach_a_later_sibling_receive_in_the_same_block_after_the_first_dsp_block() {
        fn group(handle: u64, parent: u64, effects: serde_json::Value) -> GroupSpec {
            serde_json::from_value(serde_json::json!({ "handle": handle, "parent": parent,
                "mixer": 1, "muted": false, "bypass": false, "effects": effects }))
            .unwrap()
        }
        let mut m = Mixer::new(MixerConfig::default());
        m.configure_group(group(
            1,
            0,
            serde_json::json!([{ "id": "a1", "kind": "Attenuation", "gain": 1.0 }]),
        ))
        .unwrap();
        m.configure_group(group(
            3,
            1,
            serde_json::json!([{ "id": "recv", "kind": "Receive" },
            { "id": "a3", "kind": "Attenuation", "gain": 1.0 }]),
        ))
        .unwrap();
        // The sender has the larger handle, so only the send edge puts it first.
        m.configure_group(group(
            5,
            1,
            serde_json::json!([
            { "id": "send", "kind": "Send", "sendTarget": "recv", "sendLevel": 0.5 },
            { "id": "a5", "kind": "Attenuation", "gain": 0.0 }]),
        ))
        .unwrap();
        assert_eq!(m.group_order, vec![5, 3, 1]);
        let mut input = vec![0.0; 4096 * 2];
        input[100 * 2] = 1.0;
        input[2000 * 2] = 1.0;
        m.add_clip(1, Clip::new(2, 48000, input));
        source_with(&mut m, 7, 1, |p| p.group = 5);
        play(&mut m, 7, command::PLAY, 0.0);
        m.update_suspension(); // submits the routed voice
        let mut out = vec![0.0; 4096 * 2];
        m.render(&mut out, 2);
        // Nothing reaches a receive during the mixer's first DSP block.
        assert_eq!(out[100 * 2], 0.0);
        assert_eq!(out[2000 * 2], 0.5);
        assert_eq!(out.iter().filter(|x| **x != 0.0).count(), 1);
        // A sending group registered while the mixer runs reaches its target at once.
        m.configure_group(group(
            6,
            1,
            serde_json::json!([
            { "id": "late", "kind": "Send", "sendTarget": "recv", "sendLevel": 0.25 },
            { "id": "a6", "kind": "Attenuation", "gain": 0.0 }]),
        ))
        .unwrap();
        let mut input = vec![0.0; 1024 * 2];
        input[10 * 2] = 1.0;
        m.add_clip(2, Clip::new(2, 48000, input));
        source_with(&mut m, 8, 2, |p| p.group = 6);
        play(&mut m, 8, command::PLAY, 0.0);
        m.update_suspension();
        let mut late = vec![0.0; 1024 * 2];
        m.render(&mut late, 2);
        assert_eq!(late.iter().filter(|x| **x != 0.0).count(), 1);
        // 0.25 times the voice's 64-frame start fade at frame 10.
        assert!(late.chunks_exact(2).any(|f| (0.03..0.05).contains(&f[0])));
        // A send into its own group, or one closing a loop, is refused and keeps the graph.
        assert!(
            m.configure_group(group(
                3,
                1,
                serde_json::json!([{ "id": "recv", "kind": "Receive" },
            { "id": "loop", "kind": "Send", "sendTarget": "recv", "sendLevel": 1.0 }])
            ))
            .is_err()
        );
        assert!(
            m.configure_group(group(
                1,
                0,
                serde_json::json!([{ "id": "back", "kind": "Duck Volume",
            "duck": { "threshold": -10.0, "ratio": 2.0, "attackTime": 0.1, "releaseTime": 0.3,
                "makeupGain": 0.0, "knee": 10.0, "sidechainMix": 1.0 } }])
            ))
            .is_ok()
        );
        assert!(
            m.configure_group(group(
                5,
                1,
                serde_json::json!([
            { "id": "send", "kind": "Send", "sendTarget": "recv", "sendLevel": 0.5 }])
            ))
            .is_ok()
        );
        assert!(
            m.configure_group(group(
                3,
                1,
                serde_json::json!([{ "id": "recv", "kind": "Receive" },
            { "id": "up", "kind": "Send", "sendTarget": "back", "sendLevel": 1.0 }])
            ))
            .is_ok()
        );
        assert!(
            m.configure_group(group(
                1,
                0,
                serde_json::json!([{ "id": "back", "kind": "Duck Volume",
            "duck": { "threshold": -10.0, "ratio": 2.0, "attackTime": 0.1, "releaseTime": 0.3,
                "makeupGain": 0.0, "knee": 10.0, "sidechainMix": 1.0 } },
            { "id": "down", "kind": "Send", "sendTarget": "recv", "sendLevel": 1.0 }])
            ))
            .is_err()
        );
        assert_eq!(m.group_nodes[&1].spec.effects.len(), 1);
    }
    #[test]
    fn mixer_group_cycles_and_unsupported_effects_fail_without_replacing_valid_state() {
        let mut m = Mixer::new(MixerConfig::default());
        m.configure_group(filter_group(3, 4, "Lowpass")).unwrap();
        assert!(m.configure_group(filter_group(4, 3, "Highpass")).is_err());
        assert!(m.configure_group(filter_group(3, 0, "Normalize")).is_err());
        assert_eq!(m.group_nodes[&3].spec.parent, 4);
        assert_eq!(m.group_nodes[&3].spec.effects[0].kind, "Lowpass");
    }
    #[test]
    fn active_simple_filters_need_a_measured_cutoff_and_compressors_their_parameters() {
        let spec = |bypass: bool, group_bypass: bool, effect: serde_json::Value| -> GroupSpec {
            let mut effect = effect;
            effect["bypass"] = bypass.into();
            serde_json::from_value(serde_json::json!({ "handle": 1, "parent": 0, "mixer": 1,
                "muted": false, "bypass": group_bypass, "effects": [effect] }))
            .unwrap()
        };
        let high = serde_json::json!({ "id": "h", "kind": "Highpass Simple", "cutoff": 23000.0 });
        let mut m = Mixer::new(MixerConfig::default());
        assert!(m.configure_group(spec(false, false, high.clone())).is_err());
        m.configure_group(spec(true, false, high.clone())).unwrap();
        m.configure_group(spec(false, true, high)).unwrap();
        let compressor = serde_json::json!({ "id": "c", "kind": "Compressor" });
        let mut m = Mixer::new(MixerConfig::default());
        assert!(
            m.configure_group(spec(false, false, compressor.clone()))
                .is_err()
        );
        m.configure_group(spec(true, false, compressor)).unwrap();
    }
    #[test]
    fn measured_effect_changes_keep_the_unit_and_still_reject_placement_or_bypass() {
        for (kind, a, b) in [
            (
                "Normalize",
                serde_json::json!({"normalize": {"fade": 5000.0, "lowest": 0.1, "maximum": 20.0}}),
                serde_json::json!({"normalize": {"fade": 100.0, "lowest": 0.6, "maximum": 0.5}}),
            ),
            (
                "Pitch Shifter",
                serde_json::json!({"pitchShifter": {"pitch": 0.75}}),
                serde_json::json!({"pitchShifter": {"pitch": 1.5}}),
            ),
        ] {
            let group = |mut parameters: serde_json::Value| {
                parameters["id"] = "live".into();
                parameters["kind"] = kind.into();
                parameters["mixLevel"] = 0.25.into();
                parameters["slotWetMeasured"] = true.into();
                parameters["effectTransitionsMeasured"] = true.into();
                parameters["slotWetTransitionsMeasured"] = true.into();
                serde_json::from_value::<GroupSpec>(serde_json::json!({
                    "handle": 1, "parent": 0, "mixer": 1, "muted": false, "bypass": false, "effects": [parameters]
                }))
                .unwrap()
            };
            let mut mixer = Mixer::new(MixerConfig::default());
            mixer.configure_group(group(a)).unwrap();
            mixer.group_nodes.get_mut(&1).unwrap().rendered = 1024;
            let mut next = group(b);
            next.effects[0].mix_level = Some(0.5);
            mixer.configure_group(next.clone()).unwrap();
            for edit in 0..4 {
                let mut rejected = next.clone();
                match edit {
                    0 => rejected.effects[0].id = "new identity".into(),
                    1 => rejected.effects[0].bypass = true,
                    2 => rejected.effects[0].mix_level = None,
                    _ => rejected.effects.clear(),
                }
                assert!(mixer.configure_group(rejected).is_err());
                assert_eq!(mixer.group_nodes[&1].spec, next);
            }
        }
        // A group without these limited effects keeps its ordinary bypass support.
        let mut mixer = Mixer::new(MixerConfig::default());
        let mut group = filter_group(1, 0, "Echo");
        mixer.configure_group(group.clone()).unwrap();
        mixer.group_nodes.get_mut(&1).unwrap().rendered = 1024;
        group.bypass = true;
        mixer.configure_group(group).unwrap();
    }

    #[test]
    fn static_wet_changes_are_accepted_before_rendering_and_rejected_atomically_after_it() {
        for (kind, parameters) in [
            ("Distortion", serde_json::json!({ "distortion": 0.5 })),
            (
                "Chorus",
                serde_json::json!({ "chorus": { "dry": 0.5, "wet1": 0.5, "wet2": 0.5, "delay": 40.0, "rate": 0.8, "depth": 0.03 } }),
            ),
            (
                "Flange",
                serde_json::json!({ "flange": { "dry": 0.45, "wet": 0.55, "depth": 1.0, "rate": 0.1 } }),
            ),
            (
                "Normalize",
                serde_json::json!({ "normalize": { "fade": 5000.0, "lowest": 0.1, "maximum": 20.0 } }),
            ),
            (
                "Pitch Shifter",
                serde_json::json!({ "pitchShifter": { "pitch": 0.75 } }),
            ),
        ] {
            let mut effect = parameters;
            effect["id"] = "wet".into();
            effect["kind"] = kind.into();
            effect["mixLevel"] = 0.5.into();
            effect["slotWetMeasured"] = true.into();
            let original: GroupSpec = serde_json::from_value(serde_json::json!({
                "handle": 1, "parent": 0, "mixer": 1, "muted": false, "bypass": false, "effects": [effect]
            })).unwrap();
            let mut mixer = Mixer::new(MixerConfig::default());
            mixer.configure_group(original.clone()).unwrap();
            let mut changed = original.clone();
            changed.effects[0].mix_level = Some(0.25);
            mixer.configure_group(changed).unwrap();
            mixer.configure_group(original.clone()).unwrap();
            mixer.group_nodes.get_mut(&1).unwrap().rendered = 1;
            mixer.configure_group(original.clone()).unwrap();
            // These generic fields are unused by these kernels. Group attenuation may
            // update its gain while a slot's wet level and kernel settings remain static.
            let mut unrelated = original.clone();
            unrelated.effects[0].gain = 0.25;
            unrelated.effects[0].cutoff = 1234.0;
            mixer.configure_group(unrelated).unwrap();
            mixer.configure_group(original.clone()).unwrap();
            for edit in 0..4 {
                let mut changed = original.clone();
                match edit {
                    0 => changed.effects[0].mix_level = Some(0.25),
                    1 => changed.effects[0].mix_level = None,
                    2 => changed.effects[0].bypass = true,
                    _ => changed.bypass = true,
                }
                assert!(
                    mixer
                        .configure_group(changed)
                        .unwrap_err()
                        .to_string()
                        .contains("live parameter")
                );
                assert_eq!(mixer.group_nodes[&1].spec, original);
            }
        }
    }

    #[test]
    fn flange_needs_valid_parameters_and_rejects_unmeasured_slot_wet_mixing() {
        let mut mixer = Mixer::new(MixerConfig::default());
        let mut spec = filter_group(3, 0, "Flange");
        assert!(mixer.configure_group(spec.clone()).is_err());
        spec.effects[0].bypass = true;
        mixer.configure_group(spec.clone()).unwrap();
        spec.effects[0].bypass = false;
        spec.effects[0].flange = Some(super::super::flange::FlangeSpec {
            dry: 0.45,
            wet: 0.55,
            depth: 1.0,
            rate: 0.1,
        });
        mixer.configure_group(spec.clone()).unwrap();
        spec.effects[0].mix_level = Some(0.5);
        assert!(
            mixer
                .configure_group(spec.clone())
                .unwrap_err()
                .to_string()
                .contains("wet mixing")
        );
        spec.effects[0].mix_level = None;
        spec.effects[0].flange.as_mut().unwrap().rate = 40.0;
        assert!(mixer.configure_group(spec).is_err());
        let before = mixer.config;
        assert!(
            mixer
                .reconfigure(MixerConfig {
                    sample_rate: u32::MAX,
                    ..before
                })
                .is_err()
        );
        assert_eq!(mixer.config, before);
        assert_eq!(mixer.group_nodes[&3].effects.len(), 1);
    }
    /// An unmeasured layout for every layout-limited effect.
    const PROLOGIC: i32 = speaker_mode::PROLOGIC;
    #[test]
    fn pitch_rejects_unmeasured_contexts_and_preserves_state_on_rejection() {
        let mut mixer = Mixer::new(MixerConfig::default());
        let mut spec = filter_group(3, 0, "Pitch Shifter");
        assert!(mixer.configure_group(spec.clone()).is_err());
        spec.effects[0].pitch_shifter = Some(super::super::pitch::PitchSpec {
            pitch: 0.75,
            fft_size: 1024,
            max_channels: 0,
        });
        mixer.configure_group(spec.clone()).unwrap();
        let before = mixer.config;
        for config in [
            MixerConfig {
                buffer_size: 4096,
                ..before
            },
            MixerConfig {
                sample_rate: 22050,
                ..before
            },
            MixerConfig {
                speaker_mode: PROLOGIC,
                ..before
            },
        ] {
            assert!(mixer.reconfigure(config).is_err());
            assert_eq!(mixer.config, before);
        }
        spec.effects[0].mix_level = Some(0.5);
        assert!(
            mixer
                .configure_group(spec.clone())
                .unwrap_err()
                .to_string()
                .contains("wet mixing")
        );
        spec.effects[0].mix_level = None;
        mixer.group_nodes.get_mut(&3).unwrap().rendered = 1024;
        mixer.configure_group(spec.clone()).unwrap();
        spec.effects[0].pitch_shifter.as_mut().unwrap().pitch = 1.5;
        assert!(
            mixer
                .configure_group(spec.clone())
                .unwrap_err()
                .to_string()
                .contains("live parameter")
        );
        spec.effects[0].pitch_shifter.as_mut().unwrap().pitch = 0.75;
        spec.bypass = true;
        assert!(mixer.configure_group(spec).is_err());
        assert!(!mixer.group_nodes[&3].spec.bypass);
        assert_eq!(
            mixer.group_nodes[&3].spec.effects[0]
                .pitch_shifter
                .as_ref()
                .unwrap()
                .pitch,
            0.75
        );
    }
    #[test]
    fn layout_limited_effects_fail_on_mono_and_other_unmeasured_outputs() {
        let measured = MixerConfig::default();
        let unmeasured = [
            MixerConfig {
                speaker_mode: 1,
                ..measured
            },
            MixerConfig {
                speaker_mode: 3,
                ..measured
            },
            MixerConfig {
                speaker_mode: 4,
                ..measured
            },
            MixerConfig {
                speaker_mode: 5,
                ..measured
            },
            MixerConfig {
                speaker_mode: 6,
                ..measured
            },
            MixerConfig {
                sample_rate: 22050,
                ..measured
            },
            MixerConfig {
                buffer_size: 512,
                ..measured
            },
            MixerConfig {
                speaker_mode: PROLOGIC,
                ..measured
            },
            MixerConfig {
                buffer_size: 4096,
                ..measured
            },
        ];
        // The Pitch Shifter is also measured with these buffers and layouts.
        let pitch_measured =
            |c: &MixerConfig| c.buffer_size == 512 || (1..=6).contains(&c.speaker_mode);
        for kind in ["Normalize", "Pitch Shifter"] {
            let mut spec = filter_group(3, 0, kind);
            spec.effects[0].normalize = Some(super::super::normalize::NormalizeSpec {
                fade: 5000.0,
                lowest: 0.1,
                maximum: 20.0,
            });
            spec.effects[0].pitch_shifter = Some(super::super::pitch::PitchSpec {
                pitch: 0.75,
                fft_size: 1024,
                max_channels: 0,
            });
            for config in unmeasured
                .into_iter()
                .filter(|c| kind != "Pitch Shifter" || !pitch_measured(c))
            {
                let mut mixer = Mixer::new(config);
                let error = mixer.configure_group(spec.clone()).unwrap_err().to_string();
                assert!(
                    error.contains(&format!("{kind} is measured only at")),
                    "{error}"
                );
                assert!(mixer.group_nodes.is_empty());
                let mut bypassed = spec.clone();
                bypassed.effects[0].bypass = true;
                mixer.configure_group(bypassed).unwrap();
            }
            let mut mixer = Mixer::new(measured);
            mixer.configure_group(spec.clone()).unwrap();
            mixer
                .reconfigure(MixerConfig {
                    sample_rate: 44100,
                    ..measured
                })
                .unwrap();
            let before = mixer.config;
            for config in unmeasured
                .into_iter()
                .filter(|c| kind != "Pitch Shifter" || !pitch_measured(c))
            {
                assert!(
                    mixer
                        .reconfigure(config)
                        .unwrap_err()
                        .to_string()
                        .contains("measured only at")
                );
                assert_eq!(mixer.config, before);
            }
        }
        // A control outside these kinds: Flange keeps running on a mono output.
        let mut spec = filter_group(3, 0, "Flange");
        spec.effects[0].flange = Some(super::super::flange::FlangeSpec {
            dry: 0.45,
            wet: 0.55,
            depth: 1.0,
            rate: 0.1,
        });
        Mixer::new(unmeasured[0]).configure_group(spec).unwrap();
    }
    #[test]
    fn normalize_rejects_unmeasured_configuration_and_live_changes_without_mutating_state() {
        let mut mixer = Mixer::new(MixerConfig::default());
        let mut spec = filter_group(3, 0, "Normalize");
        assert!(mixer.configure_group(spec.clone()).is_err());
        spec.effects[0].normalize = Some(super::super::normalize::NormalizeSpec {
            fade: 5000.0,
            lowest: 0.1,
            maximum: 20.0,
        });
        mixer.configure_group(spec.clone()).unwrap();
        let before = mixer.config;
        for config in [
            MixerConfig {
                buffer_size: 512,
                ..before
            },
            MixerConfig {
                sample_rate: 22050,
                ..before
            },
        ] {
            assert!(
                mixer
                    .reconfigure(config)
                    .unwrap_err()
                    .to_string()
                    .contains("measured only")
            );
            assert_eq!(mixer.config, before);
        }
        spec.effects[0].mix_level = Some(0.5);
        assert!(
            mixer
                .configure_group(spec.clone())
                .unwrap_err()
                .to_string()
                .contains("wet mixing")
        );
        spec.effects[0].mix_level = None;
        // A repeated managed submission retains the envelope; changing its settings must fail.
        mixer.group_nodes.get_mut(&3).unwrap().rendered = 1024;
        mixer.configure_group(spec.clone()).unwrap();
        spec.effects[0].normalize.as_mut().unwrap().fade = 100.0;
        assert!(
            mixer
                .configure_group(spec.clone())
                .unwrap_err()
                .to_string()
                .contains("live parameter")
        );
        spec.effects[0].normalize.as_mut().unwrap().fade = 5000.0;
        spec.bypass = true;
        assert!(mixer.configure_group(spec).is_err());
        assert!(!mixer.group_nodes[&3].spec.bypass);
        assert_eq!(
            mixer.group_nodes[&3].spec.effects[0]
                .normalize
                .as_ref()
                .unwrap()
                .fade,
            5000.0
        );
    }
    #[test]
    fn malformed_echo_rates_fail_before_allocating_or_replacing_groups() {
        for delay in [500.0, 5000.0] {
            let mut mixer = Mixer::new(MixerConfig {
                sample_rate: i32::MAX as u32,
                ..Default::default()
            });
            let mut spec = filter_group(3, 0, "Echo");
            spec.effects[0].delay = delay;
            let error = mixer.configure_group(spec).unwrap_err();
            assert!(error.to_string().contains("8 MiB"));
            assert!(mixer.group_nodes.is_empty());

            let mut mixer = Mixer::new(MixerConfig::default());
            mixer.configure_group(filter_group(3, 0, "Echo")).unwrap();
            let before = mixer.config;
            let spec = mixer.group_nodes[&3].spec.clone();
            let error = mixer
                .reconfigure(MixerConfig {
                    sample_rate: i32::MAX as u32,
                    ..before
                })
                .unwrap_err();
            assert!(error.to_string().contains("8 MiB"));
            assert_eq!(mixer.config, before);
            assert_eq!(mixer.group_nodes[&3].spec, spec);
            assert_eq!(mixer.group_nodes[&3].effects.len(), 1);
        }
        // The resource limit still admits a five-second stereo delay at 384 kHz.
        let mut mixer = Mixer::new(MixerConfig {
            sample_rate: 384000,
            ..Default::default()
        });
        let mut spec = filter_group(3, 0, "Echo");
        spec.effects[0].delay = 5000.0;
        mixer.configure_group(spec).unwrap();
    }

    #[test]
    fn echo_matches_complete_native_stereo_impulse_and_tone_tails() {
        for rate in [48000, 44100] {
            for (key, delay, decay, bypass) in [
                ("default_stereo", 500.0, 0.0, false),
                ("delay1_01", 1.01, 0.5, false),
                ("delay10_125", 10.125, 0.5, false),
                ("delay25_3", 25.3, 0.5, false),
                ("delay5000", 5000.0, 0.0, false),
                ("tone_stereo", 25.0, 0.5, false),
                ("effect_bypass", 25.0, 0.5, true),
            ] {
                let mut m = Mixer::new(MixerConfig {
                    sample_rate: rate,
                    ..Default::default()
                });
                let mut group = filter_group(3, 0, "Echo");
                group.effects[0].delay = delay;
                group.effects[0].decay = decay;
                group.effects[0].bypass = bypass;
                m.configure_group(group.clone()).unwrap();
                let mut input = vec![0.0; 8192 * 2];
                for frame in 0..8192 {
                    for channel in 0..2 {
                        input[frame * 2 + channel] = if key == "tone_stereo" {
                            if frame < 4096 {
                                (0.125
                                    * (2.0
                                        * std::f64::consts::PI
                                        * if channel == 0 { 400.0 } else { 1700.0 }
                                        * frame as f64
                                        / rate as f64)
                                        .sin()) as f32
                            } else {
                                0.0
                            }
                        } else if channel == 0 && (frame == 0 || frame == 2048) {
                            0.25
                        } else if channel == 1 && (frame == 31 || frame == 3072) {
                            -0.125
                        } else {
                            0.0
                        };
                    }
                }
                m.add_clip(1, Clip::new(2, rate, input));
                source_with(&mut m, 7, 1, |p| p.group = 3);
                play(&mut m, 7, command::PLAY, 0.0);
                let file = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
                    .join(format!("../../tests/projects/mixerecho/Reference/unity-6000.0.71f1/rate-{rate}/{key}.master.f32"));
                let reference = std::fs::read(file).unwrap();
                let mut output = vec![0.0; reference.len() / 4];
                // Repeated graph submissions must preserve the delay after the source ends.
                for block in output.chunks_mut(2048) {
                    m.configure_group(group.clone()).unwrap();
                    m.render(block, 2);
                }
                for (i, (bytes, actual)) in reference.chunks_exact(4).zip(output).enumerate() {
                    let native = f32::from_le_bytes(bytes.try_into().unwrap());
                    assert!(
                        (native - actual).abs() <= 2e-5 + 2e-4 * native.abs(),
                        "{rate}/{key} sample {i}: native={native}, engine={actual}"
                    );
                }
            }
        }
    }

    #[test]
    fn dry_voice_matches_the_complete_native_step_capture() {
        let reference = include_bytes!(
            "../../../tests/projects/mixerfilters/Reference/unity-6000.0.71f1/rate-48000/step_dry.master.f32"
        );
        for curve in [Vec::new(), vec![0.0; 65]] {
            let mut m = Mixer::new(MixerConfig::default());
            let input = (0..12288)
                .map(|i| if i < 2048 { 0.125 } else { 0.0 })
                .collect();
            m.add_clip(1, Clip::new(1, 48000, input));
            source_with(&mut m, 7, 1, |p| p.spatial_blend_curve = curve);
            play(&mut m, 7, command::PLAY, 0.0);
            let mut out = vec![0.0; reference.len() / 4];
            m.render(&mut out, 2);
            let failures: Vec<_> = reference
                .chunks_exact(4)
                .zip(&out)
                .enumerate()
                .filter_map(|(i, (bytes, actual))| {
                    let expected = f32::from_le_bytes(bytes.try_into().unwrap());
                    ((*actual - expected).abs() > 2e-5 + 2e-4 * expected.abs())
                        .then_some((i, expected, *actual))
                })
                .collect();
            assert!(
                failures.is_empty(),
                "every failing (sample, Native, engine): {failures:?}"
            );
        }
    }
    #[test]
    fn lowpass_startup_matches_the_complete_native_step_at_both_rates() {
        let captures: [(u32, &[u8]); 2] = [
            (
                48000,
                include_bytes!(
                    "../../../tests/projects/mixerfilters/Reference/unity-6000.0.71f1/rate-48000/step_lp.master.f32"
                ),
            ),
            (
                44100,
                include_bytes!(
                    "../../../tests/projects/mixerfilters/Reference/unity-6000.0.71f1/rate-44100/step_lp.master.f32"
                ),
            ),
        ];
        for (rate, reference) in captures {
            let mut m = Mixer::new(MixerConfig {
                sample_rate: rate,
                ..Default::default()
            });
            m.configure_group(filter_group(3, 0, "Lowpass")).unwrap();
            m.add_clip(
                1,
                Clip::new(
                    1,
                    rate,
                    (0..12288)
                        .map(|n| if n < 2048 { 0.125 } else { 0.0 })
                        .collect(),
                ),
            );
            source_with(&mut m, 7, 1, |p| p.group = 3);
            play(&mut m, 7, command::PLAY, 0.0);
            let mut out = vec![0.0; reference.len() / 4];
            m.render(&mut out, 2);
            let failures: Vec<_> = reference
                .chunks_exact(4)
                .zip(out)
                .enumerate()
                .filter_map(|(i, (bytes, value))| {
                    let expected = f32::from_le_bytes(bytes.try_into().unwrap());
                    ((value - expected).abs() > 2e-5 + 2e-4 * expected.abs())
                        .then_some((i, expected, value))
                })
                .collect();
            assert!(
                failures.is_empty(),
                "{rate}Hz every failing (sample, Native, engine): {failures:?}"
            );
        }
    }

    #[test]
    fn highpass_startup_matches_the_complete_native_tone_capture() {
        let reference = include_bytes!(
            "../../../tests/projects/mixerfilters/Reference/unity-6000.0.71f1/rate-48000/tone_hp.master.f32"
        );
        let mut m = Mixer::new(MixerConfig::default());
        m.configure_group(filter_group(3, 0, "Highpass")).unwrap();
        let input = (0..12288)
            .map(|i| {
                let t = i as f64 / 48000.0;
                (0.125 * (std::f64::consts::TAU * 400.0 * t).sin()
                    + 0.0625 * (std::f64::consts::TAU * 6000.0 * t).sin()) as f32
            })
            .collect();
        m.add_clip(1, Clip::new(1, 48000, input));
        source_with(&mut m, 7, 1, |p| p.group = 3);
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; reference.len() / 4];
        m.render(&mut out, 2);
        let failures: Vec<_> = reference
            .chunks_exact(4)
            .zip(&out)
            .enumerate()
            .filter_map(|(i, (bytes, actual))| {
                let expected = f32::from_le_bytes(bytes.try_into().unwrap());
                ((*actual - expected).abs() > 2e-5 + 2e-4 * expected.abs())
                    .then_some((i, expected, *actual))
            })
            .collect();
        assert!(
            failures.is_empty(),
            "every failing (sample, Native, engine): {failures:?}"
        );
    }

    // ------------------------------------------------------------------ filter components
    // Wiring controls only: the kernels are the AudioMixer ones measured in
    // tests/projects/mixerfilters and tests/projects/mixerecho. No capture measures a filter
    // component on an AudioSource, so these tests do not establish component parity.

    fn component(id: u64, kind: i32, stage: i32) -> AudioFilterDescriptor {
        AudioFilterDescriptor {
            id,
            kind,
            stage,
            cutoff: 1000.0,
            resonance: 1.0,
            delay: 10.0,
            decay: 0.5,
            dry_mix: 1.0,
            wet_mix: 1.0,
            // The AudioReverbFilter defaults (6000.0.71f1, tests/projects/audioreverb).
            reverb: [
                0.0, 0.0, 0.0, 1.0, 0.5, -10000.0, 0.0, 0.0, 0.04, 100.0, 100.0, 5000.0, 0.0, 250.0,
            ],
        }
    }

    #[test]
    fn listener_history_commands_reset_only_the_selected_owner_and_are_not_cached() {
        let mut mixer = Mixer::new(MixerConfig {
            sample_rate: 32000,
            buffer_size: 97,
            ..MixerConfig::default()
        });
        let original = [
            component(7, filter_kind::ECHO, 0),
            component(13, filter_kind::ECHO, filter_stage::AFTER_SCRIPTS),
        ];
        mixer.update_listener_filters(Ok(original.to_vec()), true, false);
        for filter in &mut mixer.listener_chain.filters {
            let mut input = vec![0.25; 2048];
            for block in input.chunks_mut(97 * 2) {
                filter.effect.process(block, false);
            }
        }
        let mut reconnect = original;
        reconnect[0].stage |= filter_stage::RECONNECTED;
        let packet = AudioFramePacket {
            filters: reconnect.as_ptr(),
            filter_count: reconnect.len() as i32,
            ..Default::default()
        };
        // Command bits do not participate in the Inspector-position ordering check.
        let decoded = unsafe { decode_listener_filters(&packet) }.unwrap();
        mixer.update_listener_filters(Ok(decoded), true, false);
        let mut changed = [0.0; 194];
        let mut retained = [0.0; 194];
        mixer.listener_chain.filters[0]
            .effect
            .process(&mut changed, false);
        mixer.listener_chain.filters[1]
            .effect
            .process(&mut retained, false);
        assert!(changed.iter().all(|sample| *sample == 0.0));
        assert!(retained.iter().any(|sample| sample.abs() > 0.1));
        assert_eq!(mixer.listener_filters, original);

        let mut input = vec![0.25; 2048];
        mixer.listener_chain.filters[0]
            .effect
            .process(&mut input, false);
        mixer.update_listener_filters(Ok(original.to_vec()), true, false);
        mixer.listener_chain.filters[0]
            .effect
            .process(&mut changed, false);
        assert!(changed.iter().any(|sample| sample.abs() > 0.1));
    }

    #[test]
    fn listener_reconnection_preserves_lowpass_state_but_owner_recreation_clears_it() {
        let descriptor = component(7, filter_kind::LOWPASS, 0);
        let mut mixer = Mixer::new(MixerConfig {
            sample_rate: 32000,
            buffer_size: 97,
            ..MixerConfig::default()
        });
        mixer.update_listener_filters(Ok(vec![descriptor]), true, false);
        let mut input = vec![0.25; 2048];
        mixer.listener_chain.filters[0]
            .effect
            .process(&mut input, false);
        let command = |stage| AudioFilterDescriptor {
            stage,
            ..descriptor
        };
        mixer.update_listener_filters(Ok(vec![command(filter_stage::RECONNECTED)]), true, false);
        let mut tail = [0.0; 194];
        mixer.listener_chain.filters[0]
            .effect
            .process(&mut tail, false);
        assert!(tail.iter().any(|sample| sample.abs() > 0.1));

        mixer.update_listener_filters(Ok(vec![command(filter_stage::RECREATED)]), true, false);
        tail.fill(0.0);
        mixer.listener_chain.filters[0]
            .effect
            .process(&mut tail, false);
        assert!(tail.iter().all(|sample| *sample == 0.0));
    }

    #[test]
    fn retained_listener_reverb_uses_the_new_layout_after_reconfiguration() {
        let mut mixer = Mixer::new(MixerConfig {
            speaker_mode: speaker_mode::QUAD,
            ..MixerConfig::default()
        });
        mixer.surround_effects = true;
        let descriptor = component(1, filter_kind::REVERB, 0);
        mixer.update_listener_filters(Ok(vec![descriptor]), false, true);
        mixer
            .reconfigure(MixerConfig {
                speaker_mode: speaker_mode::MODE_7POINT1,
                ..MixerConfig::default()
            })
            .unwrap();
        // An identical next frame leaves the existing listener chain in place.
        mixer.update_listener_filters(Ok(vec![descriptor]), false, true);
        let frames = 16384;
        let mut front = vec![0.0; frames * 2];
        let mut extra = vec![0.0; frames * 2 * 3];
        extra[frames * 2 * 2 + 123 * 2 + 1] = 0.25;
        let mut lanes = Lanes {
            samples: &mut extra,
            stride: frames * 2,
            offset: 0,
            channels: 6,
        };
        mixer.listener_chain.process_layout(
            &mut mixer.listener_lanes,
            &mut front,
            Some(&mut lanes),
            None,
            false,
            false,
        );
        assert!(
            front.iter().any(|v| v.abs() > 1e-6),
            "the new side speaker must feed the shared network"
        );
    }

    fn components() -> Vec<AudioFilterDescriptor> {
        vec![
            component(11, filter_kind::LOWPASS, filter_stage::BEFORE_SCRIPTS),
            AudioFilterDescriptor {
                cutoff: 300.0,
                resonance: 3.0,
                ..component(12, filter_kind::HIGHPASS, filter_stage::BEFORE_SCRIPTS)
            },
            component(13, filter_kind::ECHO, filter_stage::BEFORE_SCRIPTS),
        ]
    }

    /// The components run over `input` by the mixer kernels directly, each from a fresh state.
    fn through(input: &[f32], filters: &[AudioFilterDescriptor], rate: u32) -> Vec<f32> {
        let mut out = input.to_vec();
        for d in filters {
            Effect::new(effect_spec(d), rate, 1024)
                .unwrap()
                .process(&mut out, false);
        }
        out
    }

    fn stereo_tone(frames: usize) -> Clip {
        let samples = (0..frames)
            .flat_map(|i| [0.5 * (i as f32 * 0.05).sin(), (i % 7) as f32 / 14.0 - 0.25])
            .collect();
        Clip::new(2, 48000, samples)
    }

    fn render_source(
        filters: &[AudioFilterDescriptor],
        flags: u32,
        clip: Clip,
        frames: usize,
    ) -> Vec<f32> {
        let mut m = Mixer::new(MixerConfig::default());
        m.add_clip(1, clip);
        source_with(&mut m, 7, 1, |p| {
            p.flags = flags;
            p.filters = filters.to_vec();
        });
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; frames * 2];
        m.render(&mut out, 2);
        out
    }

    fn packet(clip: u64, flags: u32, filters: &[AudioFilterDescriptor]) -> AudioSourcePacket {
        AudioSourcePacket {
            clip,
            group: 0,
            position: Vector3::default(),
            velocity: Vector3::default(),
            volume: 1.0,
            pitch: 1.0,
            pan_stereo: 0.0,
            spatial_blend: 0.0,
            spread: 0.0,
            doppler_level: 1.0,
            min_distance: 1.0,
            max_distance: 500.0,
            reverb_zone_mix: 1.0,
            rolloff_mode: 0,
            priority: 128,
            flags,
            curve_length: 0,
            _pad: 0,
            rolloff_curve: std::ptr::null(),
            spatial_blend_curve: std::ptr::null(),
            spread_curve: std::ptr::null(),
            filter_count: filters.len() as i32,
            _pad2: 0,
            filters: if filters.is_empty() {
                std::ptr::null()
            } else {
                filters.as_ptr()
            },
            listener_position: Vector3::default(),
            listener_forward: Listener::default().forward,
            listener_up: Listener::default().up,
            doppler_listener_position: Vector3::default(),
            source_matrix: plugin::IDENTITY_MATRIX,
        }
    }

    #[test]
    fn source_components_run_the_mixer_kernels_in_component_order() {
        let dry = render_source(&[], 0, stereo_tone(8192), 4096);
        assert!(dry.iter().any(|x| x.abs() > 0.1));
        let wet = render_source(&components(), 0, stereo_tone(8192), 4096);
        assert_eq!(wet, through(&dry, &components(), 48000));
        // Another order is another chain.
        let mut reversed = components();
        reversed.reverse();
        let other = render_source(&reversed, 0, stereo_tone(8192), 4096);
        assert_eq!(other, through(&dry, &reversed, 48000));
        assert_ne!(other, wet);
    }

    #[test]
    fn a_source_without_components_or_with_bypassed_effects_is_unchanged() {
        let dry = render_source(&[], 0, stereo_tone(8192), 4096);
        // bypassEffects skips the components; the samples are the dry voice's.
        let bypassed = render_source(
            &components(),
            source_flags::BYPASS_EFFECTS,
            stereo_tone(8192),
            4096,
        );
        assert_eq!(bypassed, dry);
        // A NativeApi 15 style packet (no descriptors) decodes to no components.
        let params = unsafe { SourceParams::from_packet(&packet(1, 0, &[])) };
        assert!(params.filters.is_empty());
        assert_eq!(params.filters_rejected, None);
        // Count 0 never reads the pointer.
        let mut dangling = packet(1, 0, &[]);
        dangling.filters = std::ptr::NonNull::<AudioFilterDescriptor>::dangling().as_ptr();
        let params = unsafe { SourceParams::from_packet(&dangling) };
        assert!(params.filters.is_empty() && params.filters_rejected.is_none());
        // A source with components leaves another source's samples alone.
        let mut m = Mixer::new(MixerConfig::default());
        m.add_clip(1, stereo_tone(8192));
        source_with(&mut m, 7, 1, |p| p.flags = source_flags::KEEP_OUTPUT);
        source_with(&mut m, 8, 1, |p| p.filters = components());
        play(&mut m, 7, command::PLAY, 0.0);
        play(&mut m, 8, command::PLAY, 0.0);
        let mut out = vec![0.0; 4096 * 2];
        m.render(&mut out, 2);
        let mut left = vec![0.0; 4096];
        assert!(m.output_data(7, 0, &mut left, -1));
        let alone: Vec<f32> = dry.chunks_exact(2).map(|f| f[0]).collect();
        assert_eq!(left, alone);
    }

    #[test]
    fn component_state_belongs_to_one_source_and_one_channel() {
        // A left-only impulse: the right channel stays silent through every component.
        let mut impulse = vec![0.0; 4096 * 2];
        impulse[100 * 2] = 0.5;
        let filters = components();
        let alone = render_source(&filters, 0, Clip::new(2, 48000, impulse.clone()), 2048);
        assert!(alone.chunks_exact(2).all(|f| f[1] == 0.0));
        assert!(alone[600 * 2..].chunks_exact(2).any(|f| f[0].abs() > 1e-6));
        // The same component identities on a second, silent source share nothing.
        let mut m = Mixer::new(MixerConfig::default());
        m.add_clip(1, Clip::new(2, 48000, impulse));
        m.add_clip(2, Clip::new(2, 48000, vec![0.0; 4096 * 2]));
        source_with(&mut m, 7, 1, |p| {
            p.flags = source_flags::KEEP_OUTPUT;
            p.filters = filters.clone();
        });
        source_with(&mut m, 8, 2, |p| {
            p.flags = source_flags::KEEP_OUTPUT;
            p.filters = filters.clone();
        });
        play(&mut m, 7, command::PLAY, 0.0);
        play(&mut m, 8, command::PLAY, 0.0);
        let mut out = vec![0.0; 2048 * 2];
        m.render(&mut out, 2);
        let mut silent = vec![1.0; 2048];
        assert!(m.output_data(8, 0, &mut silent, -1));
        assert!(silent.iter().all(|x| *x == 0.0));
        let mut heard = vec![0.0; 2048];
        assert!(m.output_data(7, 0, &mut heard, -1));
        let expected: Vec<f32> = alone.chunks_exact(2).map(|f| f[0]).collect();
        assert_eq!(heard, expected);
    }

    #[test]
    fn unchanged_components_keep_their_state_and_a_new_identity_starts_empty() {
        fn run(update: impl Fn(&mut Mixer, usize)) -> Vec<f32> {
            let mut m = Mixer::new(MixerConfig::default());
            m.add_clip(1, stereo_tone(8192));
            source_with(&mut m, 7, 1, |p| p.filters = components());
            play(&mut m, 7, command::PLAY, 0.0);
            let mut out = vec![0.0; 4096 * 2];
            for (block, chunk) in out.chunks_mut(512 * 2).enumerate() {
                update(&mut m, block);
                m.render(chunk, 2);
            }
            out
        }
        let steady = run(|_, _| {});
        // The engine sends the packet every frame: equal descriptors change nothing.
        assert_eq!(
            run(|m, _| source_with(m, 7, 1, |p| p.filters = components())),
            steady
        );
        // A replaced component (new instance ID) restarts its history.
        let replaced = run(|m, block| {
            let mut filters = components();
            if block >= 4 {
                filters[2].id = 99;
            }
            source_with(m, 7, 1, |p| p.filters = filters);
        });
        assert_eq!(replaced[..2048 * 2], steady[..2048 * 2]);
        assert_ne!(replaced[2048 * 2..], steady[2048 * 2..]);
    }

    #[test]
    fn stop_and_the_end_of_playback_restart_the_components_empty() {
        let first = render_source(&components(), 0, stereo_tone(1024), 2048);
        let mut m = Mixer::new(MixerConfig::default());
        m.add_clip(1, stereo_tone(1024));
        source_with(&mut m, 7, 1, |p| p.filters = components());
        // Natural end: the voice finishes inside the first 2048 frames.
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; 2048 * 2];
        m.render(&mut out, 2);
        assert_eq!(out, first);
        assert_eq!(m.source_state(7).main, voice_state::NONE);
        m.render(&mut out, 2);
        play(&mut m, 7, command::PLAY, 0.0);
        m.render(&mut out, 2);
        assert_eq!(out, first);
        // Stop inside the clip; the idle source restarts its components before it plays again.
        // (Stop and Play in one update keep them: stop_and_play_in_one_update_keep_...)
        play(&mut m, 7, command::PLAY, 0.0);
        m.render(&mut out[..512 * 2], 2);
        play(&mut m, 7, command::STOP, 0.0);
        m.render(&mut out[..64 * 2], 2);
        play(&mut m, 7, command::PLAY, 0.0);
        m.render(&mut out, 2);
        assert_eq!(out, first);
    }

    #[test]
    fn explicit_stop_freezes_component_histories_across_idle_device_periods() {
        for rate in [44100, 48000] {
            for shot in [false, true] {
                let run = |idle_period: usize| {
                    let mut m = Mixer::new(MixerConfig {
                        sample_rate: rate,
                        ..Default::default()
                    });
                    let mut clip = stereo_tone(16384);
                    clip.rate = rate;
                    m.add_clip(1, clip);
                    source_with(&mut m, 7, 1, |p| {
                        p.flags = source_flags::COMPONENT_HISTORY;
                        p.filters = components();
                    });
                    let start = |m: &mut Mixer| {
                        if shot {
                            m.command(
                                7,
                                &AudioSourceCommand {
                                    kind: command::PLAY_ONE_SHOT,
                                    clip: 1,
                                    volume_scale: 1.0,
                                    ..Default::default()
                                },
                            );
                        } else {
                            play(m, 7, command::PLAY, 0.0);
                        }
                    };
                    start(&mut m);
                    m.render(&mut vec![0.0; 4096 * 2], 2);
                    play(&mut m, 7, command::STOP, 0.0);
                    if idle_period > 0 {
                        let mut idle = vec![1.0; idle_period * 2];
                        for _ in 0..7 {
                            m.render(&mut idle, 2);
                            assert!(idle.iter().all(|v| *v == 0.0));
                        }
                    }
                    start(&mut m);
                    let mut replay = vec![0.0; 2048 * 2];
                    m.render(&mut replay, 2);
                    replay
                };
                let immediate = run(0);
                for period in [100, 257, 1024, 1300] {
                    assert_eq!(
                        run(period),
                        immediate,
                        "rate={rate} shot={shot} period={period}"
                    );
                }
                let mut fresh_clip = stereo_tone(16384);
                fresh_clip.rate = rate;
                let fresh = render_source(&components(), 0, fresh_clip, 2048);
                assert_ne!(immediate, fresh);
            }
        }
    }

    #[test]
    fn disabled_component_freezes_history_while_other_units_continue() {
        let mut descriptors = components();
        let mut paused = FilterChain::default();
        let mut expected = FilterChain::default();
        for chain in [&mut paused, &mut expected] {
            chain.apply(&descriptors, 48000, 1024, true).unwrap();
        }
        let mut a = stereo_tone(4096).samples;
        let mut b = a.clone();
        paused.process(&mut a[..2048], None, false);
        expected.process(&mut b[..2048], None, false);
        descriptors[2].stage |= filter_stage::BYPASSED;
        paused.apply(&descriptors, 48000, 1024, true).unwrap();
        paused.process(&mut a[2048..4096], None, false);
        // Only the Echo is bypassed. The two preceding filters keep processing.
        for filter in &mut expected.filters[..2] {
            filter.effect.process(&mut b[2048..4096], false);
        }
        assert_eq!(a[..4096], b[..4096]);
        descriptors[2].stage &= !filter_stage::BYPASSED;
        paused.apply(&descriptors, 48000, 1024, true).unwrap();
        paused.process(&mut a[4096..], None, false);
        expected.process(&mut b[4096..], None, false);
        assert_eq!(a, b);
    }

    fn impulse_clip(frames: usize) -> Clip {
        // After the voice's start ramp.
        let mut samples = vec![0.0; frames * 2];
        samples[2 * 200] = 0.5;
        Clip::new(2, 48000, samples)
    }

    /// Native (tests/projects/audioreverb): after the last voice ends the chain runs to the end
    /// of the next DSP buffer, then its tail is cut.
    #[test]
    fn components_run_one_dsp_buffer_past_the_last_voice() {
        // Reverb Delay 0: the late reverb rings through the whole next buffer.
        let mut reverb = component(1, filter_kind::REVERB, filter_stage::BEFORE_SCRIPTS);
        reverb.reverb[8] = 0.0;
        // The 300-frame clip ends in the first 1024-frame buffer: the tail stops at 2048.
        let mut m = Mixer::new(MixerConfig::default());
        m.add_clip(1, impulse_clip(300));
        source_with(&mut m, 7, 1, |p| p.filters = vec![reverb]);
        play(&mut m, 7, command::PLAY, 0.0);
        m.update_suspension();
        let mut out = vec![0.0; 2 * 4096];
        m.render(&mut out, 2);
        assert!(out[2 * 200] != 0.0);
        assert!(out[2 * 2040..2 * 2048].iter().any(|v| v.abs() > 1e-6));
        assert!(out[2 * 2048..].iter().all(|v| *v == 0.0));
    }

    /// Placement is measured independently of the common source path: feed
    /// the captured dry spatial PCM into the shared cores and compare every output sample.
    #[test]
    fn source_filter_cores_follow_captured_spatialization_at_both_rates() {
        use std::io::Read;
        for rate in [48000, 44100] {
            let root = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
                .join("../../tests/projects/audiodistortion/Reference/unity-6000.0.71f1")
                .join(format!("spatial-rate-{rate}"));
            let read = |case: &str| {
                let file = std::fs::File::open(root.join(format!("{case}.master.f32.gz"))).unwrap();
                let mut bytes = Vec::new();
                flate2::read::GzDecoder::new(file)
                    .read_to_end(&mut bytes)
                    .unwrap();
                bytes
                    .chunks_exact(4)
                    .map(|b| f32::from_le_bytes(b.try_into().unwrap()))
                    .collect::<Vec<_>>()
            };
            for mono in [0, 1] {
                for context in [
                    "front", "side", "spread", "blend", "pitch", "doppler", "zone",
                ] {
                    let dry = read(&format!("spatial_dry_{context}_mono{mono}"));
                    for (kind, name) in [
                        (filter_kind::DISTORTION, "dist"),
                        (filter_kind::CHORUS, "chorus"),
                    ] {
                        let case = format!("spatial_{name}_{context}_mono{mono}");
                        let expected = read(&case);
                        let descriptor = AudioFilterDescriptor {
                            cutoff: 0.5,
                            reverb: [
                                0.25, 0.75, 0.375, 0.125, 17.5, 5.0, 0.5, 0.0, 0.0, 0.0, 0.0, 0.0,
                                0.0, 0.0,
                            ],
                            ..component(1, kind, 0)
                        };
                        let mut effect = Effect::new(effect_spec(&descriptor), rate, 1024).unwrap();
                        let mut actual = dry.clone();
                        for chunk in actual.chunks_mut(BLOCK * 2) {
                            effect.process(chunk, false);
                        }
                        let failures: Vec<_> = actual
                            .iter()
                            .zip(&expected)
                            .enumerate()
                            .filter_map(|(i, (a, e))| {
                                ((a - e).abs() > 2e-5 + 2e-4 * e.abs()).then_some((i, *e, *a))
                            })
                            .collect();
                        assert!(failures.is_empty(), "{rate} {case}: {failures:?}");
                    }
                }
            }
        }
    }

    // The exact cutoff frames are captured by tests/projects/audioreverb at both rates.
    // Device callback sizes must not change those frames or the preceding waveform.
    #[test]
    fn component_tail_cutoff_is_independent_of_device_period_and_last_voice_kind() {
        for rate in [48000, 44100] {
            for frames in [11264_usize, 11265, 11519, 11521, 12287, 12289, 12500, 12801] {
                for shot in [false, true] {
                    let render = |period: usize| {
                        let mut m = Mixer::new(MixerConfig {
                            sample_rate: rate,
                            ..Default::default()
                        });
                        let mut clip = impulse_clip(frames);
                        clip.rate = rate;
                        m.add_clip(1, clip);
                        let mut reverb = component(1, filter_kind::REVERB, 0);
                        reverb.reverb[8] = 0.0;
                        source_with(&mut m, 7, 1, |p| {
                            p.flags = source_flags::COMPONENT_FILTER_TAIL;
                            p.filters = vec![reverb];
                        });
                        play(&mut m, 7, command::PLAY, 0.0);
                        if shot {
                            // A main voice ends earlier than the last one-shot.
                            m.command(
                                7,
                                &AudioSourceCommand {
                                    kind: command::SET_SCHEDULED_END,
                                    time: (frames - 100) as f64 / rate as f64,
                                    ..Default::default()
                                },
                            );
                            m.command(
                                7,
                                &AudioSourceCommand {
                                    kind: command::PLAY_ONE_SHOT,
                                    clip: 1,
                                    volume_scale: 0.5,
                                    ..Default::default()
                                },
                            );
                        }
                        let mut out = vec![0.0; 16384 * 2];
                        for chunk in out.chunks_mut(period * 2) {
                            m.render(chunk, 2);
                        }
                        out
                    };
                    let reference = render(1024);
                    let cutoff = frames.div_ceil(1024) * 1024 + 1024;
                    assert!(
                        reference[(cutoff - 16) * 2..cutoff * 2]
                            .iter()
                            .any(|v| v.abs() > 1e-8)
                    );
                    assert!(reference[cutoff * 2..].iter().all(|v| *v == 0.0));
                    for period in [100, 255, 257, 441, 1000, 1300] {
                        assert_eq!(
                            render(period),
                            reference,
                            "rate={rate}, frames={frames}, shot={shot}, period={period}"
                        );
                    }
                }
            }
        }
    }

    #[test]
    fn listener_snapshot_retains_its_sample_when_the_global_listener_changes() {
        for rate in [48000, 44100] {
            let setup = |relative: bool| {
                let mut m = Mixer::new(MixerConfig {
                    sample_rate: rate,
                    ..Default::default()
                });
                m.listener.velocity.z = 20.0;
                m.add_clip(1, ramp_clip(8192, rate));
                source_with(&mut m, 7, 1, |p| {
                    p.flags = source_flags::SPATIAL_STEREO;
                    p.spatial_blend = 1.0;
                    p.position.z = 10.0;
                    if relative {
                        p.listener_snapshot = Some((Listener::default(), Vector3::default()));
                        p.velocity.z = -20.0;
                    }
                });
                play(&mut m, 7, command::PLAY, 0.0);
                m
            };
            let mut absolute = setup(false);
            let mut relative = setup(true);
            let mut expected = vec![0.0; 2048];
            let mut actual = vec![0.0; 2048];
            absolute.render(&mut expected, 2);
            relative.render(&mut actual, 2);
            assert_eq!(actual, expected);
            relative.listener.velocity.z = 40.0;
            relative.listener.position.x = 3.0;
            relative.listener.forward = Vector3 {
                x: 1.0,
                y: 0.0,
                z: 0.0,
            };
            absolute.render(&mut expected, 2);
            relative.render(&mut actual, 2);
            assert_eq!(actual, expected);
            assert_eq!(
                relative.source_state(7).position,
                absolute.source_state(7).position
            );
            absolute.listener.velocity.z = 40.0;
            absolute.render(&mut expected, 2);
            relative.render(&mut actual, 2);
            assert_ne!(actual, expected);
        }
    }

    #[test]
    fn voice_zone_send_omits_completion_buffer_before_components_across_device_periods() {
        for rate in [48000, 44100] {
            for frames in [1024_usize, 1025, 11265, 12288] {
                for shot in [false, true] {
                    let render = |period: usize, filtered: bool, last_sample: f32| {
                        let mut m = Mixer::new(MixerConfig {
                            sample_rate: rate,
                            ..Default::default()
                        });
                        let mut clip = impulse_clip(frames);
                        clip.rate = rate;
                        // The final buffer has a nonzero sample, distinct from an earlier impulse.
                        clip.samples[2 * (frames - 1)] = last_sample;
                        m.add_clip(1, clip);
                        let mut short = impulse_clip(frames / 2);
                        short.rate = rate;
                        m.add_clip(2, short);
                        let mut zone = component(100, filter_kind::REVERB, 0);
                        zone.reverb[0] = -10000.0;
                        zone.reverb[8] = 0.0;
                        m.update_zone(&zone, true);
                        source_with(&mut m, 7, 1, |p| {
                            p.flags = source_flags::ZONE_VOICE_SEND | source_flags::SPATIAL_STEREO;
                            if filtered {
                                p.filters = vec![component(7, filter_kind::DISTORTION, 0)];
                            }
                        });
                        play(&mut m, 7, command::PLAY, 0.0);
                        if shot {
                            m.command(
                                7,
                                &AudioSourceCommand {
                                    kind: command::PLAY_ONE_SHOT,
                                    clip: 2,
                                    volume_scale: 0.5,
                                    ..Default::default()
                                },
                            );
                        }
                        let mut out = vec![0.0; 16384 * 2];
                        for chunk in out.chunks_mut(period * 2) {
                            m.render(chunk, 2);
                        }
                        // Inspect the zone's histories directly: component output cannot affect them.
                        let zone = m.zone.as_mut().unwrap();
                        let mut tail = vec![0.0; 16384 * 2];
                        zone.reverb.process(&mut tail);
                        (out, tail)
                    };
                    let reference = render(1024, false, 0.6);
                    let no_last_sample = render(1024, false, 0.0);
                    assert_eq!(
                        reference.1, no_last_sample.1,
                        "completion sample reached the zone"
                    );
                    assert_ne!(
                        reference.0, no_last_sample.0,
                        "completion sample disappeared from dry output"
                    );
                    if frames > 1024 {
                        assert!(
                            reference.1.iter().any(|v| v.abs() > 1e-8),
                            "earlier voice samples did not reach the zone"
                        );
                    }
                    assert_eq!(
                        reference.1,
                        render(1024, true, 0.6).1,
                        "source components changed the send"
                    );
                    for period in [100, 255, 257, 441, 1000, 1300] {
                        assert_eq!(
                            render(period, false, 0.6),
                            reference,
                            "{rate} {frames} {shot} {period}"
                        );
                    }
                }
            }
        }
    }

    #[test]
    fn listener_reverb_runs_on_the_mix_except_bypassing_unrouted_sources() {
        let listen = |bypass: u32| {
            let mut m = Mixer::new(MixerConfig::default());
            m.add_clip(1, impulse_clip(300));
            m.update_listener_filters(Ok(vec![component(5, filter_kind::REVERB, 0)]), false, false);
            source_with(&mut m, 7, 1, |p| {
                p.flags = bypass;
            });
            play(&mut m, 7, command::PLAY, 0.0);
            m.update_suspension();
            let mut out = vec![0.0; 2 * 4096];
            m.render(&mut out, 2);
            assert!(out[2 * 200] != 0.0);
            out
        };
        // The listener's tail outlives the source.
        assert!(listen(0)[2 * 2048..].iter().any(|v| v.abs() > 1e-6));
        assert!(
            listen(source_flags::BYPASS_LISTENER_EFFECTS)[2 * 201..]
                .iter()
                .all(|v| *v == 0.0)
        );
        assert_eq!(listen(source_flags::BYPASS_EFFECTS), listen(0));
        let mut m = Mixer::new(MixerConfig::default());
        m.update_listener_filters(Err(anyhow::anyhow!("refused")), false, false);
        assert!(m.listener_chain.filters.is_empty());
    }

    #[test]
    fn measured_zone_return_bypasses_listener_components_at_partial_periods() {
        let render = |zone: bool, listener: bool, measured: bool| {
            let mut mixer = Mixer::new(MixerConfig {
                sample_rate: 32000,
                buffer_size: 97,
                ..MixerConfig::default()
            });
            let clip = Clip::new(1, 32000, vec![0.0625; 12000]);
            mixer.add_clip(1, clip);
            if zone {
                let mut descriptor = component(1, filter_kind::REVERB, 0);
                descriptor.reverb = [
                    -10000.0, -500.0, -300.0, 0.3, 0.7, -500.0, 0.007, -500.0, 0.011, 100.0, 100.0,
                    5000.0, 0.0, 250.0,
                ];
                mixer.update_zone(&descriptor, measured);
            }
            if listener {
                let mut descriptor = component(2, filter_kind::DISTORTION, 0);
                descriptor.cutoff = 0.75;
                mixer.update_listener_filters(Ok(vec![descriptor]), false, false);
            }
            source_with(&mut mixer, 7, 1, |_| {});
            play(&mut mixer, 7, command::PLAY, 0.0);
            mixer.update_suspension();
            let mut output = vec![0.0; 8192 * 2];
            mixer.render(&mut output, 2);
            output
        };
        let dry = render(false, false, true);
        let filtered = render(false, true, true);
        let zone = render(true, false, true);
        let combined = render(true, true, true);
        assert!(zone.iter().zip(&dry).any(|(a, b)| (a - b).abs() > 0.001));
        for i in 0..combined.len() {
            assert!((combined[i] - (filtered[i] + zone[i] - dry[i])).abs() < 2e-5);
        }
        let legacy_zone = render(true, false, false);
        let legacy_combined = render(true, true, false);
        assert!(
            legacy_combined
                .iter()
                .enumerate()
                .any(
                    |(i, actual)| (actual - (filtered[i] + legacy_zone[i] - dry[i])).abs() > 0.001
                )
        );
    }

    #[test]
    fn zone_startup_compatibility_changes_the_first_audible_reflection() {
        let mut descriptor = component(1, filter_kind::REVERB, 0);
        descriptor.reverb = [
            -10000.0, 0.0, 0.0, 1.0, 0.5, 0.0, 0.0, -10000.0, 0.0, 100.0, 100.0, 5000.0, 0.0, 250.0,
        ];
        let first = |measured| {
            let mut mixer = Mixer::new(MixerConfig::default());
            mixer.update_zone(&descriptor, measured);
            let mut input = [0.25, 0.25];
            mixer.zone.as_mut().unwrap().reverb.process(&mut input);
            input
        };
        let legacy = first(false);
        let measured = first(true);
        assert!(legacy[0] > measured[0] + 0.01);
        assert!(measured.iter().all(|value| value.abs() < 1e-5));
    }

    #[test]
    fn uncapturable_periods_do_not_prepare_listener_return_storage() {
        for mode in [speaker_mode::MONO, speaker_mode::MODE_7POINT1] {
            let mut mixer = Mixer::new(MixerConfig {
                buffer_size: u32::MAX,
                speaker_mode: mode,
                ..Default::default()
            });
            assert_eq!(mixer.capture_listener_return.capacity(), 0);
            let output = mixer.capture(2048, Vec::new()).unwrap();
            assert!(output.samples.is_empty());
            assert_eq!(mixer.frames(), 0);
            mixer
                .reconfigure(MixerConfig {
                    buffer_size: 97,
                    speaker_mode: mode,
                    ..Default::default()
                })
                .unwrap();
            let output = mixer
                .capture(97 * mixer.config.output_channels(), Vec::new())
                .unwrap();
            assert_eq!(output.samples.len(), 97 * mixer.config.output_channels());
            assert_eq!(mixer.frames(), 97);
        }
    }

    #[test]
    fn listener_scripts_preserve_independent_zone_and_bypass_returns_in_both_render_paths() {
        use std::cell::Cell;
        thread_local! {
            static GAIN: Cell<f32> = const { Cell::new(1.0) };
            static CALLS: Cell<usize> = const { Cell::new(0) };
        }
        extern "C" fn script(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            if kind == callback::LISTENER_FILTER {
                CALLS.with(|v| v.set(v.get() + 1));
                let gain = GAIN.with(Cell::get);
                for value in
                    unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) }
                {
                    *value *= gain;
                }
            }
        }
        for period in [97_usize, 1024] {
            for mode in [
                speaker_mode::MONO,
                speaker_mode::STEREO,
                speaker_mode::SURROUND,
                speaker_mode::MODE_7POINT1,
            ] {
                for capture in [false, true] {
                    let render = |gain, zone_on, bypass, routed, measured| {
                        GAIN.with(|v| v.set(gain));
                        CALLS.with(|v| v.set(0));
                        let config = MixerConfig {
                            buffer_size: period as u32,
                            speaker_mode: mode,
                            ..Default::default()
                        };
                        let channels = config.output_channels();
                        let frames = 8192_usize.div_ceil(period) * period;
                        let mut m = Mixer::new(config);
                        m.surround_effects = measured;
                        m.listener_filter = true;
                        m.set_callback(Some(script));
                        if zone_on {
                            let mut zone = component(1, filter_kind::REVERB, 0);
                            zone.reverb = [
                                -10000.0, -1000.0, -99.0, 1.49, 0.83, -2601.0, 0.007, 200.0, 0.011,
                                100.0, 100.0, 5000.0, 0.0, 250.0,
                            ];
                            m.update_zone(&zone, true);
                        }
                        if routed {
                            let mut group = filter_group(3, 0, "Attenuation");
                            group.mixer = 3;
                            group.effects[0].gain = 1.0;
                            m.configure_group(group).unwrap();
                        }
                        m.add_clip(1, Clip::new(1, 48000, vec![0.125; frames + period]));
                        source_with(&mut m, 7, 1, |p| {
                            if bypass {
                                p.flags |= source_flags::BYPASS_LISTENER_EFFECTS;
                            }
                            if routed {
                                p.group = 3;
                            }
                        });
                        play(&mut m, 7, command::PLAY, 0.0);
                        m.update_suspension();
                        let mut output = vec![0.0; frames * channels];
                        for (index, block) in output.chunks_mut(period * channels).enumerate() {
                            // First activation is warm before measuring the steady audio path.
                            if index > 0 {
                                crate::tests::allocations::start();
                            }
                            if capture {
                                m.render_capture_block(block);
                            } else {
                                m.render(block, channels);
                            }
                            if index > 0 {
                                let allocations = crate::tests::allocations::finish();
                                assert_eq!(allocations, 0, "post-listener render allocated");
                            }
                        }
                        let per_block = if capture { 1 } else { period.div_ceil(BLOCK) };
                        assert_eq!(CALLS.with(Cell::get), frames / period * per_block);
                        output
                    };
                    let zero = render(0.0, true, false, false, true);
                    let one = render(1.0, true, false, false, true);
                    let two = render(2.0, true, false, false, true);
                    assert!(
                        zero.iter().any(|v| v.abs() > 1e-6),
                        "zone return was silenced by the script"
                    );
                    for ((zero, one), two) in zero.iter().zip(&one).zip(&two) {
                        assert!((zero + two - 2.0 * one).abs() < 1e-6);
                    }
                    assert!(
                        render(0.0, false, false, false, true)
                            .iter()
                            .all(|v| *v == 0.0)
                    );
                    assert!(
                        render(0.0, false, true, false, true)
                            .iter()
                            .any(|v| v.abs() > 0.01)
                    );
                    assert!(
                        render(0.0, false, true, true, true)
                            .iter()
                            .all(|v| *v == 0.0)
                    );
                    // Other compatibility contexts retain their previous component-only route.
                    assert!(
                        render(0.0, false, true, false, false)
                            .iter()
                            .all(|v| *v == 0.0)
                    );
                }
            }
        }
    }

    #[test]
    fn reverb_zones_take_each_sources_send_and_restart_empty_with_a_new_id() {
        let zone = |id: u64| AudioFilterDescriptor {
            reverb: [
                -10000.0, -1000.0, -99.0, 1.49, 0.83, -2601.0, 0.007, 200.0, 0.011, 100.0, 100.0,
                5000.0, 0.0, 250.0,
            ],
            ..component(id, filter_kind::REVERB, 0)
        };
        let listen = |send: f32| {
            let mut m = Mixer::new(MixerConfig::default());
            m.add_clip(1, impulse_clip(300));
            m.update_zone(&zone(1), true);
            source_with(&mut m, 7, 1, |p| p.reverb_zone_mix = send);
            play(&mut m, 7, command::PLAY, 0.0);
            m.update_suspension();
            let mut out = vec![0.0; 2 * 4096];
            m.render(&mut out, 2);
            assert!(out[2 * 200] != 0.0);
            (m, out)
        };
        // The tail outlives the source; no send (bypassReverbZones) leaves the dry signal alone.
        let (mut m, out) = listen(1.0);
        assert!(out[2 * 2048..].iter().any(|v| v.abs() > 1e-6));
        assert!(listen(0.0).1[2 * 201..].iter().all(|v| *v == 0.0));
        // The same id keeps the tail, a new one starts empty, kind 0 removes the reverb.
        m.update_zone(&zone(1), true);
        let mut tail = vec![0.0; 2 * 1024];
        m.render(&mut tail, 2);
        assert!(tail.iter().any(|v| v.abs() > 1e-6));
        m.update_zone(&zone(2), true);
        m.render(&mut tail, 2);
        assert!(tail.iter().all(|v| *v == 0.0));
        m.update_zone(&AudioFilterDescriptor::default(), true);
        assert!(m.zone.is_none());
    }

    #[test]
    fn components_sit_above_or_below_the_on_audio_filter_read_scripts() {
        use std::cell::RefCell;
        #[derive(Default)]
        struct Trace {
            input: Vec<f32>,
            emitted: Vec<f32>,
        }
        thread_local! { static TRACE: RefCell<Trace> = RefCell::new(Trace::default()); }
        extern "C" fn script(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            if kind != callback::SOURCE_FILTER {
                return;
            }
            let values =
                unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
            TRACE.with(|trace| {
                let mut trace = trace.borrow_mut();
                trace.input.extend_from_slice(values);
                for value in values.iter_mut() {
                    *value *= 0.5;
                }
                trace.emitted.extend_from_slice(values);
            });
        }
        let run = |stage: Option<i32>| -> (Vec<f32>, Trace) {
            TRACE.with(|trace| *trace.borrow_mut() = Trace::default());
            let mut m = Mixer::new(MixerConfig::default());
            m.set_callback(Some(script));
            m.add_clip(1, stereo_tone(8192));
            let filters: Vec<_> = stage.map_or(Vec::new(), |stage| {
                vec![AudioFilterDescriptor {
                    cutoff: 300.0,
                    ..component(12, filter_kind::HIGHPASS, stage)
                }]
            });
            source_with(&mut m, 7, 1, |p| {
                p.flags = source_flags::FILTER;
                p.filters = filters;
            });
            play(&mut m, 7, command::PLAY, 0.0);
            let mut out = vec![0.0; 2048 * 2];
            m.render(&mut out, 2);
            (
                out,
                TRACE.with(|trace| std::mem::take(&mut *trace.borrow_mut())),
            )
        };
        let highpass = [AudioFilterDescriptor {
            cutoff: 300.0,
            ..component(12, filter_kind::HIGHPASS, filter_stage::BEFORE_SCRIPTS)
        }];
        let (dry, plain) = run(None);
        assert_eq!(dry, plain.emitted[..dry.len()]);
        // Above the scripts: they receive the filtered voice.
        let (out, above) = run(Some(filter_stage::BEFORE_SCRIPTS));
        assert_eq!(above.input, through(&plain.input, &highpass, 48000));
        assert_eq!(out, above.emitted[..out.len()]);
        // Below them: they receive the voice, the component filters what they emit.
        let (out, below) = run(Some(filter_stage::AFTER_SCRIPTS));
        assert_eq!(below.input, plain.input);
        assert_eq!(out, through(&below.emitted, &highpass, 48000)[..out.len()]);
    }

    #[test]
    fn a_return_connected_to_an_existing_voice_fades_in_without_restarting_its_clock() {
        let mut state = ZoneSendState::default();
        assert_eq!(state.connection_gain(0.5, 1, false), 0.5);
        // A new return reconnects this running voice; its gain starts at silence.
        assert_eq!(state.connection_gain(0.5, 2, true), 0.0);
        let gains: Vec<_> = (0..64)
            .map(|_| state.connection_gain(0.5, 2, true))
            .collect();
        assert!(gains[0] > 0.0 && gains[31] > 0.2 && gains[31] < 0.3);
        assert_eq!(gains[63], 0.5);
        // A source's own live bypass changes the same connection instead of replacing it.
        assert_eq!(state.connection_gain(0.0, 2, true), 0.5);
    }

    #[test]
    fn a_new_return_fades_in_for_a_playing_voice_whose_gain_changes_in_the_same_block() {
        let zone = |id| {
            let mut zone = component(id, filter_kind::REVERB, 0);
            // Dry level 0 mB and no room: the return outputs exactly its send.
            zone.reverb[0] = 0.0;
            zone.reverb[1] = -10000.0;
            zone
        };
        let mut m = Mixer::new(MixerConfig::default());
        m.add_clip(1, stereo_tone(48000));
        m.update_zone(&zone(1), false);
        let source = |m: &mut Mixer, volume| {
            source_with(m, 7, 1, |p| {
                p.flags = source_flags::ZONE_VOICE_SEND | source_flags::SPATIAL_STEREO;
                p.reverb_zone_mix = 1.0;
                p.volume = volume;
            })
        };
        source(&mut m, 1.0);
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; 2 * 1024];
        m.render(&mut out, 2);
        assert!(m.zone_input.iter().any(|sample| *sample != 0.0));
        // The voice's own gain changes while a new return connects it.
        source(&mut m, 0.5);
        m.update_zone(&zone(2), false);
        let mut block = vec![0.0; 2 * BLOCK];
        m.render(&mut block, 2);
        assert_eq!(m.zone_input[..2], [0.0, 0.0]);
        assert!(m.zone_input[2 * 64..].iter().any(|sample| *sample != 0.0));
    }

    #[test]
    fn bypassed_generator_gain_is_independent_of_device_period_and_skips_components() {
        extern "C" fn generate(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            if kind == callback::SOURCE_FILTER {
                unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) }
                    .fill(0.125);
            }
        }
        let render = |period: usize| {
            let mut mixer = Mixer::new(MixerConfig::default());
            mixer.set_callback(Some(generate));
            source_with(&mut mixer, 7, 0, |p| {
                p.flags = source_flags::FILTER
                    | source_flags::SPATIAL_STEREO
                    | source_flags::BYPASS_EFFECTS;
                p.volume = 0.25;
                p.filters = vec![component(
                    1,
                    filter_kind::DISTORTION,
                    filter_stage::AFTER_SCRIPTS,
                )];
            });
            play(&mut mixer, 7, command::PLAY, 0.0);
            let mut out = vec![0.0; 2048 * 2];
            for chunk in out.chunks_mut(period * 2) {
                mixer.render(chunk, 2);
            }
            out
        };
        let expected = render(1024);
        assert_eq!(expected[0], 0.0);
        assert_eq!(expected[2], 0.125 * 0.25 / 64.0);
        assert!(expected[64 * 2..].iter().all(|sample| *sample == 0.03125));
        for period in [74, 255, 257, 1300] {
            assert_eq!(render(period), expected);
        }
    }

    #[test]
    fn a_bypassed_scripted_clip_keeps_dry_audio_and_a_separate_generated_return() {
        use std::cell::Cell;
        thread_local! { static SILENT: Cell<bool> = const { Cell::new(true) }; }
        extern "C" fn script(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            if kind != callback::SOURCE_FILTER {
                return;
            }
            let samples =
                unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
            SILENT.with(|silent| silent.set(silent.get() && samples.iter().all(|x| *x == 0.0)));
            for sample in samples {
                *sample = 0.03125;
            }
        }
        let filters = [AudioFilterDescriptor {
            cutoff: 0.4,
            ..component(1, filter_kind::DISTORTION, filter_stage::AFTER_SCRIPTS)
        }];
        let dry = render_source(&[], 0, stereo_tone(8192), 2048);
        let mut mixer = Mixer::new(MixerConfig::default());
        mixer.add_clip(1, stereo_tone(8192));
        mixer.set_callback(Some(script));
        source_with(&mut mixer, 7, 1, |p| {
            p.flags =
                source_flags::FILTER | source_flags::BYPASS_EFFECTS | source_flags::SPATIAL_STEREO;
            p.filters = filters.to_vec();
        });
        play(&mut mixer, 7, command::PLAY, 0.0);
        let mut output = vec![0.0; dry.len()];
        mixer.render(&mut output, 2);
        let generated = through(&vec![0.03125; output.len()], &filters, 48000);
        assert!(SILENT.with(Cell::get));
        for ((actual, dry), generated) in output.iter().zip(dry).zip(generated) {
            assert_eq!(*actual, dry + generated);
        }
        // A larger device buffer after reconfiguration keeps room for the bypassed dry route.
        mixer
            .reconfigure(MixerConfig {
                buffer_size: 4096,
                ..MixerConfig::default()
            })
            .unwrap();
        play(&mut mixer, 7, command::PLAY, 0.0);
        let mut larger = vec![0.0; 2 * 8192];
        mixer.render(&mut larger, 2);
        assert!(larger.iter().any(|sample| *sample != 0.0));
    }

    #[test]
    fn inactive_components_silence_units_above_them_and_a_last_active_one_runs_on_silence() {
        use std::cell::Cell;
        thread_local! { static CALLS: Cell<u32> = const { Cell::new(0) }; }
        extern "C" fn script(
            kind: i32,
            _: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            _: i64,
        ) {
            if kind != callback::SOURCE_FILTER {
                return;
            }
            CALLS.with(|calls| calls.set(calls.get() + 1));
            unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) }
                .fill(0.03125);
        }
        let filters = [AudioFilterDescriptor {
            cutoff: 0.4,
            ..component(1, filter_kind::DISTORTION, filter_stage::AFTER_SCRIPTS)
        }];
        let dry = render_source(&[], 0, stereo_tone(8192), 2048);
        let render = |extra: u32| {
            CALLS.with(|calls| calls.set(0));
            let mut mixer = Mixer::new(MixerConfig::default());
            mixer.add_clip(1, stereo_tone(8192));
            mixer.set_callback(Some(script));
            source_with(&mut mixer, 7, 1, |p| {
                p.flags = source_flags::FILTER
                    | source_flags::BYPASS_EFFECTS
                    | source_flags::SPATIAL_STEREO
                    | source_flags::COMPONENTS_INACTIVE
                    | extra;
                p.filters = filters.to_vec();
            });
            play(&mut mixer, 7, command::PLAY, 0.0);
            let mut output = vec![0.0; dry.len()];
            mixer.render(&mut output, 2);
            (output, CALLS.with(Cell::get))
        };
        // The inactive component below the script silences it: only the dry voice remains.
        let (output, calls) = render(0);
        assert_eq!(calls, 0);
        assert_eq!(output, dry);
        // A last component left active reads the script, which runs on silence.
        let (output, calls) = render(source_flags::LAST_COMPONENT_ACTIVE);
        assert!(calls > 0);
        let generated = through(&vec![0.03125; output.len()], &filters, 48000);
        for ((actual, dry), generated) in output.iter().zip(&dry).zip(generated) {
            assert_eq!(*actual, dry + generated);
        }
    }

    #[test]
    fn a_bypassed_source_without_components_renders_its_dry_voice() {
        let dry = render_source(&[], 0, stereo_tone(8192), 2048);
        for extra in [
            0,
            source_flags::COMPONENTS_INACTIVE,
            source_flags::COMPONENTS_INACTIVE | source_flags::LAST_COMPONENT_ACTIVE,
        ] {
            let mut mixer = Mixer::new(MixerConfig::default());
            mixer.add_clip(1, stereo_tone(8192));
            source_with(&mut mixer, 7, 1, |p| {
                p.flags = source_flags::BYPASS_EFFECTS | source_flags::SPATIAL_STEREO | extra;
            });
            play(&mut mixer, 7, command::PLAY, 0.0);
            let mut output = vec![0.0; dry.len()];
            mixer.render(&mut output, 2);
            assert_eq!(output, dry, "{extra}");
        }
    }

    #[test]
    fn stop_and_play_in_one_update_keep_component_histories() {
        let echo = [AudioFilterDescriptor {
            delay: 30.0,
            ..component(1, filter_kind::ECHO, filter_stage::BEFORE_SCRIPTS)
        }];
        let render = |restart: bool| {
            let mut mixer = Mixer::new(MixerConfig::default());
            mixer.add_clip(1, impulse_clip(4096));
            source_with(&mut mixer, 7, 1, |p| p.filters = echo.to_vec());
            play(&mut mixer, 7, command::PLAY, 0.0);
            let mut first = vec![0.0; 2 * 1024];
            mixer.render(&mut first, 2);
            if restart {
                play(&mut mixer, 7, command::STOP, 0.0);
                play(&mut mixer, 7, command::PLAY, 0.0);
            }
            let mut second = vec![0.0; 2 * 1024];
            mixer.render(&mut second, 2);
            (first, second)
        };
        let (first, _) = render(false);
        let (_, restarted) = render(true);
        // The restarted voice is the same impulse, now joined by the echo of the first one.
        assert!(
            restarted
                .iter()
                .zip(&first)
                .any(|(restarted, fresh)| (restarted - fresh).abs() > 1e-6)
        );
        assert_eq!(restarted[..2], first[..2]);
    }

    #[test]
    fn malformed_filter_descriptors_are_refused_and_keep_the_previous_chain() {
        let valid = components();
        let refused = |p: &AudioSourcePacket| -> String {
            let params = unsafe { SourceParams::from_packet(p) };
            assert!(params.filters.is_empty());
            params.filters_rejected.expect("refused")
        };
        let mut negative = packet(1, 0, &valid);
        negative.filter_count = -1;
        assert!(refused(&negative).contains("outside"));
        let many: Vec<_> = (0..65)
            .map(|id| component(id, filter_kind::LOWPASS, 0))
            .collect();
        assert!(refused(&packet(1, 0, &many)).contains("outside"));
        let mut null = packet(1, 0, &valid);
        null.filters = std::ptr::null();
        assert!(refused(&null).contains("null"));
        let storage = vec![0u64; 16];
        let mut misaligned = packet(1, 0, &valid[..1]);
        misaligned.filters =
            unsafe { (storage.as_ptr() as *const u8).add(4) } as *const AudioFilterDescriptor;
        assert!(refused(&misaligned).contains("misaligned"));
        for kind in [0, filter_kind::CHORUS + 1, -1] {
            assert!(refused(&packet(1, 0, &[component(1, kind, 0)])).contains("kind"));
        }
        let distortion = [component(1, filter_kind::DISTORTION, 0)];
        assert_eq!(
            unsafe { SourceParams::from_packet(&packet(1, 0, &distortion)) }
                .filters
                .len(),
            1
        );
        assert!(refused(&packet(1, 0, &[component(1, filter_kind::ECHO, 4)])).contains("stage"));
        let mut reverb = component(1, filter_kind::REVERB, 0);
        reverb.reverb[3] = f32::NAN;
        assert!(refused(&packet(1, 0, &[reverb])).contains("finite"));
        for bad in [f32::NAN, f32::INFINITY] {
            let lowpass = AudioFilterDescriptor {
                cutoff: bad,
                ..component(1, filter_kind::LOWPASS, 0)
            };
            assert!(refused(&packet(1, 0, &[lowpass])).contains("finite"));
            let echo = AudioFilterDescriptor {
                delay: bad,
                ..component(1, filter_kind::ECHO, 0)
            };
            assert!(refused(&packet(1, 0, &[echo])).contains("finite"));
        }
        let twice = [
            component(5, filter_kind::LOWPASS, 0),
            component(5, filter_kind::ECHO, 0),
        ];
        assert!(refused(&packet(1, 0, &twice)).contains("duplicate"));
        // A clipless generator plays its first script; nothing may sit above it.
        // Packet pointers borrow these arrays through both decoding calls.
        let generator_filters = [component(1, filter_kind::LOWPASS, 0)];
        let generator = packet(0, source_flags::FILTER, &generator_filters);
        assert!(refused(&generator).contains("generator"));
        let below_filters = [component(
            1,
            filter_kind::LOWPASS,
            filter_stage::AFTER_SCRIPTS,
        )];
        let below = packet(0, source_flags::FILTER, &below_filters);
        assert!(
            unsafe { SourceParams::from_packet(&below) }
                .filters_rejected
                .is_none()
        );
        // The resource bound itself is accepted.
        let most: Vec<_> = (0..64)
            .map(|id| component(id, filter_kind::LOWPASS, 0))
            .collect();
        assert_eq!(
            unsafe { SourceParams::from_packet(&packet(1, 0, &most)) }
                .filters
                .len(),
            64
        );

        // A refused packet still updates the source, and its chain stays as it was.
        let mut m = Mixer::new(MixerConfig::default());
        m.update_source(7, unsafe {
            SourceParams::from_packet(&packet(1, 0, &valid))
        });
        let mut bad = packet(1, 0, &valid);
        bad.filter_count = -1;
        bad.volume = 0.25;
        m.update_source(7, unsafe { SourceParams::from_packet(&bad) });
        let source = m.source(7).unwrap();
        assert_eq!(source.params.volume, 0.25);
        assert_eq!(source.params.filters, valid);
        assert_eq!(source.params.filters_rejected, None);
        assert_eq!(source.chain.filters.len(), 3);
    }

    #[test]
    fn echo_components_beyond_the_history_bound_fail_without_replacing_the_chain() {
        let mut m = Mixer::new(MixerConfig {
            sample_rate: i32::MAX as u32,
            ..Default::default()
        });
        let echo = [AudioFilterDescriptor {
            delay: 5000.0,
            ..component(1, filter_kind::ECHO, 0)
        }];
        source_with(&mut m, 7, 1, |p| p.filters = echo.to_vec());
        assert!(m.source(7).unwrap().params.filters.is_empty());
        assert!(m.source(7).unwrap().chain.filters.is_empty());

        let mut m = Mixer::new(MixerConfig::default());
        source_with(&mut m, 7, 1, |p| p.filters = echo.to_vec());
        let before = m.config;
        let error = m
            .reconfigure(MixerConfig {
                sample_rate: i32::MAX as u32,
                ..before
            })
            .unwrap_err();
        assert!(error.to_string().contains("8 MiB"));
        assert_eq!(m.config, before);
        assert_eq!(m.source(7).unwrap().params.filters, echo);
    }

    #[test]
    fn a_new_output_rate_restarts_the_components_at_that_rate() {
        let clip = || Clip::new(2, 44100, stereo_tone(8192).samples);
        let fresh = {
            let mut m = Mixer::new(MixerConfig {
                sample_rate: 44100,
                ..Default::default()
            });
            m.add_clip(1, clip());
            source_with(&mut m, 7, 1, |p| p.filters = components());
            play(&mut m, 7, command::PLAY, 0.0);
            let mut out = vec![0.0; 2048 * 2];
            m.render(&mut out, 2);
            out
        };
        let mut m = Mixer::new(MixerConfig::default());
        m.add_clip(1, clip());
        source_with(&mut m, 7, 1, |p| p.filters = components());
        play(&mut m, 7, command::PLAY, 0.0);
        let mut out = vec![0.0; 2048 * 2];
        m.render(&mut out, 2);
        m.reconfigure(MixerConfig {
            sample_rate: 44100,
            ..m.config
        })
        .unwrap();
        play(&mut m, 7, command::PLAY, 0.0);
        m.render(&mut out, 2);
        assert_eq!(out, fresh);
    }

    #[test]
    fn stream_completion_notifies_tokens_and_restores_seek_in_measured_family() {
        use std::cell::RefCell;
        thread_local! {
            static EVENTS: RefCell<Vec<(i32, u64, i64)>> = const { RefCell::new(Vec::new()) };
        }
        extern "C" fn record_cb(
            kind: i32,
            handle: u64,
            data: *mut f32,
            frames: i32,
            channels: i32,
            arg: i64,
        ) {
            if kind == callback::PCM_READ && !data.is_null() && frames > 0 && channels > 0 {
                let slice =
                    unsafe { std::slice::from_raw_parts_mut(data, (frames * channels) as usize) };
                slice.fill(0.25);
                return;
            }
            if kind == callback::STREAM_VOICE_COMPLETED {
                EVENTS.with(|e| e.borrow_mut().push((kind, handle, arg)));
            }
        }
        EVENTS.with(|e| e.borrow_mut().clear());

        let mut m = Mixer::new(MixerConfig::default());
        m.defer_voice_submission = true;
        m.output_rules = unbound_compat::AudioOutputRules::for_version(
            unbound_compat::UnityVersion::new(6000, 0, 71),
        );
        m.set_callback(Some(record_cb));
        m.add_clip(1, Clip::new(2, 48000, vec![0.125; 36000 * 2]));
        m.add_clip(
            2,
            Clip {
                channels: 1,
                rate: 48000,
                frames: 11265,
                samples: Vec::new(),
                stream: true,
                provider: None,
                ambisonic: false,
                disallows_negative_pitch: false,
            },
        );
        source_with(&mut m, 7, 1, |_| {});

        // Main voice seek before play -> completes at b3 (36000), next update restores seek and fires token.
        m.command(
            7,
            &AudioSourceCommand {
                kind: command::SEEK,
                time: 31904.0,
                ..Default::default()
            },
        );
        m.command(
            7,
            &AudioSourceCommand {
                kind: command::PLAY,
                stream_token: 42,
                ..Default::default()
            },
        );
        m.update_suspension();
        let mut out = vec![0.0; 1024 * 2];
        for _ in 0..3 {
            m.render(&mut out, 2);
            m.update_suspension();
        }
        assert_eq!(m.source_state(7).main, voice_state::PLAYING);
        assert_eq!(m.source_state(7).position, 34976.0);
        // Completing render (b3): reports final clip position and active channel before update.
        m.render(&mut out, 2);
        assert_eq!(m.source_state(7).main, voice_state::NONE);
        assert_eq!(m.source_state(7).has_channel, 1);
        assert_eq!(m.source_state(7).position, 36000.0);
        assert!(EVENTS.with(|e| e.borrow().is_empty()));
        // Following audio update: retires channel, restores saved seek position and emits token once.
        m.update_suspension();
        assert_eq!(m.source_state(7).has_channel, 0);
        assert_eq!(m.source_state(7).position, 31904.0);
        assert_eq!(
            EVENTS.with(|e| e.borrow().clone()),
            vec![(callback::STREAM_VOICE_COMPLETED, 7, 42)]
        );
        // A second update does not emit a duplicate completion notification.
        m.update_suspension();
        assert_eq!(EVENTS.with(|e| e.borrow().len()), 1);

        // Stop clears saved seek position.
        m.command(
            7,
            &AudioSourceCommand {
                kind: command::STOP,
                ..Default::default()
            },
        );
        assert_eq!(m.source_state(7).position, 0.0);

        // PlayOneShot keeps one_shots == 1 for one extra frontier period after token release.
        EVENTS.with(|e| e.borrow_mut().clear());
        m.command(
            7,
            &AudioSourceCommand {
                kind: command::PLAY_ONE_SHOT,
                clip: 1,
                volume_scale: 1.0,
                stream_token: 99,
                ..Default::default()
            },
        );
        m.update_suspension();
        for _ in 0..36 {
            m.render(&mut out, 2);
            if m.source_state(7).one_shots == 1 && EVENTS.with(|e| !e.borrow().is_empty()) {
                break;
            }
            m.update_suspension();
        }
        // After b35 + update (b36 pre): token released while one_shots is still 1.
        assert_eq!(
            EVENTS.with(|e| e.borrow().clone()),
            vec![(callback::STREAM_VOICE_COMPLETED, 7, 99)]
        );
        assert_eq!(m.source_state(7).one_shots, 1);
        // After b36 + update (b37 pre): one_shots retires to 0 without duplicate token.
        m.render(&mut out, 2);
        m.update_suspension();
        assert_eq!(m.source_state(7).one_shots, 0);
        assert_eq!(EVENTS.with(|e| e.borrow().len()), 1);

        // Script-created streamed clip (origin > 0) reports clip.frames at completion and restores seek.
        source_with(&mut m, 8, 2, |_| {});
        m.command(
            8,
            &AudioSourceCommand {
                kind: command::SEEK,
                time: 4096.0,
                ..Default::default()
            },
        );
        m.command(
            8,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        m.update_suspension();
        for _ in 0..7 {
            m.render(&mut out, 2);
            m.update_suspension();
        }
        assert_eq!(m.source_state(8).main, voice_state::PLAYING);
        assert_eq!(m.source_state(8).position, 11264.0);
        m.render(&mut out, 2);
        assert_eq!(m.source_state(8).main, voice_state::NONE);
        assert_eq!(m.source_state(8).position, 11265.0);
        m.update_suspension();
        assert_eq!(m.source_state(8).position, 4096.0);

        // Unmeasured family (6000.3.0) retains zero-reset and legacy script-stream completion position.
        let mut legacy = Mixer::new(MixerConfig::default());
        legacy.defer_voice_submission = true;
        legacy.output_rules = unbound_compat::AudioOutputRules::for_version(
            unbound_compat::UnityVersion::new(6000, 3, 0),
        );
        legacy.set_callback(Some(record_cb));
        legacy.add_clip(1, Clip::new(2, 48000, vec![0.125; 36000 * 2]));
        legacy.add_clip(
            2,
            Clip {
                channels: 1,
                rate: 48000,
                frames: 11265,
                samples: Vec::new(),
                stream: true,
                provider: None,
                ambisonic: false,
                disallows_negative_pitch: false,
            },
        );
        source_with(&mut legacy, 7, 1, |_| {});
        legacy.command(
            7,
            &AudioSourceCommand {
                kind: command::SEEK,
                time: 31904.0,
                ..Default::default()
            },
        );
        legacy.command(
            7,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        legacy.update_suspension();
        for _ in 0..4 {
            legacy.render(&mut out, 2);
            legacy.update_suspension();
        }
        assert_eq!(legacy.source_state(7).main, voice_state::NONE);
        assert_eq!(legacy.source_state(7).position, 0.0);

        source_with(&mut legacy, 8, 2, |_| {});
        legacy.command(
            8,
            &AudioSourceCommand {
                kind: command::SEEK,
                time: 4096.0,
                ..Default::default()
            },
        );
        legacy.command(
            8,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        legacy.update_suspension();
        for _ in 0..7 {
            legacy.render(&mut out, 2);
            legacy.update_suspension();
        }
        legacy.render(&mut out, 2);
        assert_eq!(legacy.source_state(8).main, voice_state::NONE);
        assert_eq!(legacy.source_state(8).position, 7169.0);

        // Concurrent burst of 8 short one-shots completes without render or update reallocation.
        EVENTS.with(|e| e.borrow_mut().clear());
        m.add_clip(3, Clip::new(2, 48000, vec![0.125; 512 * 2]));
        source_with(&mut m, 9, 3, |_| {});
        for token in 200..208 {
            m.command(
                9,
                &AudioSourceCommand {
                    kind: command::PLAY_ONE_SHOT,
                    clip: 3,
                    volume_scale: 1.0,
                    stream_token: token,
                    ..Default::default()
                },
            );
        }
        let shots_cap = m.sources.get(&9).unwrap().completed_shots.capacity();
        let tokens_cap = m.completed_stream_tokens.capacity();
        assert!(shots_cap >= 8);
        assert!(tokens_cap >= 8);
        m.update_suspension();
        m.render(&mut out, 2);
        assert_eq!(
            m.sources.get(&9).unwrap().completed_shots.capacity(),
            shots_cap
        );
        m.update_suspension();
        assert_eq!(m.completed_stream_tokens.capacity(), tokens_cap);
        assert_eq!(EVENTS.with(|e| e.borrow().len()), 8);
        assert_eq!(m.tracked_stream_tokens, 0);

        // Live multichannel rejection in Prologic spatial mode retires active stream tokens.
        EVENTS.with(|e| e.borrow_mut().clear());
        let mut prologic = Mixer::new(MixerConfig {
            speaker_mode: speaker_mode::PROLOGIC,
            ..Default::default()
        });
        prologic.defer_voice_submission = true;
        prologic.output_rules = unbound_compat::AudioOutputRules::for_version(
            unbound_compat::UnityVersion::new(6000, 0, 71),
        );
        prologic.set_callback(Some(record_cb));
        prologic.add_clip(10, Clip::new(4, 48000, vec![0.25; 4096 * 4]));
        source_with(&mut prologic, 11, 10, |p| p.spatial_blend = 0.0);
        assert!(prologic.command(
            11,
            &AudioSourceCommand {
                kind: command::PLAY,
                stream_token: 301,
                ..Default::default()
            }
        ));
        assert!(prologic.command(
            11,
            &AudioSourceCommand {
                kind: command::PLAY_ONE_SHOT,
                clip: 10,
                volume_scale: 1.0,
                stream_token: 302,
                ..Default::default()
            }
        ));
        // Switching to 3D rejects both 4-channel voices in Prologic and retires both tokens.
        let status = prologic.update_source(
            11,
            SourceParams {
                clip: 10,
                spatial_blend: 1.0,
                ..Default::default()
            },
        );
        assert_eq!(status, INPUT_UNSUPPORTED);
        assert_eq!(
            EVENTS.with(|e| e.borrow().clone()),
            vec![
                (callback::STREAM_VOICE_COMPLETED, 11, 301),
                (callback::STREAM_VOICE_COMPLETED, 11, 302),
            ]
        );
        assert_eq!(prologic.tracked_stream_tokens, 0);

        // Unmeasured release preserves unclamped pending seek across clip replacement.
        legacy.add_clip(20, Clip::new(1, 48000, vec![0.25; 4096]));
        legacy.add_clip(21, Clip::new(1, 48000, vec![0.25; 1000]));
        source_with(&mut legacy, 22, 20, |_| {});
        legacy.command(
            22,
            &AudioSourceCommand {
                kind: command::SEEK,
                time: 3000.0,
                ..Default::default()
            },
        );
        source_with(&mut legacy, 22, 21, |_| {});
        legacy.command(
            22,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            },
        );
        assert_eq!(legacy.source_state(22).position, 3000.0);

        // Negative pitch on a compressed clip stalls silently at 0 while PCM plays backward.
        let mut comp = Clip::new(1, 48000, vec![0.5; 4096]);
        comp.disallows_negative_pitch = true;
        m.add_clip(12, comp);
        m.add_clip(13, Clip::new(1, 48000, vec![0.5; 4096]));
        source_with(&mut m, 14, 13, |p| p.pitch = -2.0);
        m.command(
            14,
            &AudioSourceCommand {
                kind: command::PLAY_ONE_SHOT,
                clip: 12,
                volume_scale: 1.0,
                ..Default::default()
            },
        );
        m.update_suspension();
        out.fill(0.0);
        m.render(&mut out, 2);
        assert!(out.iter().all(|&s| s == 0.0));
        assert_eq!(m.source_state(14).one_shots, 1);
    }

    #[test]
    fn fast_virtual_advance_matches_full_mix_across_cursor_loops_negative_pitch_pause_end_and_handoff()
     {
        let build = |discard_output: bool| {
            let mut m = Mixer::new(MixerConfig {
                sample_rate: 48_000,
                buffer_size: 1024,
                real_voices: 4,
                virtual_voices: 32,
                ..MixerConfig::default()
            });
            m.discard_output = discard_output;
            m.defer_voice_submission = true;
            m.output_rules.stream_completion = true;

            let mut master = filter_group(100, 0, "Attenuation");
            master.mixer = 100;
            master.effects[0].gain = 0.75;
            master.effects[0].gain_immediate = true;
            m.configure_group(master).unwrap();

            let mut sfx = filter_group(101, 100, "Attenuation");
            sfx.mixer = 100;
            sfx.effects[0].gain = 0.5;
            sfx.effects[0].gain_ramp_measured = true;
            sfx.effects[0].gain_immediate = false;
            m.configure_group(sfx).unwrap();

            // Distinct non-trivial waveforms so virtual-to-real PCM handoff catches any phase drift.
            let wave = |frames: usize, rate: u32, freq: f32| {
                let pcm: Vec<f32> = (0..frames)
                    .flat_map(|i| {
                        let s = (i as f32 * freq * std::f32::consts::TAU / rate as f32).sin() * 0.5;
                        [s, -s * 0.75]
                    })
                    .collect();
                Clip::new(2, rate, pcm)
            };
            m.add_clip(1, wave(12_000, 48_000, 440.0));
            m.add_clip(2, wave(4_000, 48_000, 660.0));
            m.add_clip(3, wave(8_000, 44_100, 330.0));
            m.add_clip(4, wave(3_500, 48_000, 520.0));

            // 1: looping positive integer pitch, routed through Attenuation group
            source_with(&mut m, 1, 1, |p| {
                p.group = 101;
                p.flags = source_flags::LOOP | source_flags::SPATIAL_STEREO;
            });
            // 2: non-looping clip finishing mid-advance
            source_with(&mut m, 2, 2, |p| {
                p.group = 101;
                p.flags = source_flags::SPATIAL_STEREO;
            });
            // 3: negative pitch looping (starts at clip.frames and wraps backwards)
            source_with(&mut m, 3, 1, |p| {
                p.group = 100;
                p.pitch = -1.0;
                p.flags = source_flags::LOOP | source_flags::SPATIAL_STEREO;
            });
            // 4: negative pitch non-looping (starts at clip.frames and stops at 0)
            source_with(&mut m, 4, 4, |p| {
                p.group = 100;
                p.pitch = -1.0;
                p.flags = source_flags::SPATIAL_STEREO;
            });
            // 5: scheduled start + scheduled end (virtual voice due to priority)
            source_with(&mut m, 5, 1, |p| {
                p.group = 100;
                p.priority = 200;
                p.flags = source_flags::LOOP | source_flags::SPATIAL_STEREO;
            });
            // 6: mismatched sample rate + fractional pitch looping (virtual voice)
            source_with(&mut m, 6, 3, |p| {
                p.group = 101;
                p.priority = 210;
                p.pitch = 1.25;
                p.flags = source_flags::LOOP
                    | source_flags::SPATIAL_STEREO
                    | source_flags::DECODED_RESAMPLING;
            });
            // 7: zero pitch
            source_with(&mut m, 7, 1, |p| {
                p.group = 100;
                p.priority = 220;
                p.pitch = 0.0;
                p.flags = source_flags::SPATIAL_STEREO;
            });
            // 8: pause/unpause source with a one-shot
            source_with(&mut m, 8, 1, |p| {
                p.group = 101;
                p.priority = 10;
                p.flags = source_flags::LOOP | source_flags::SPATIAL_STEREO;
            });

            for h in [1, 2, 3, 4, 7, 8] {
                play(&mut m, h, command::PLAY, 0.0);
            }
            play(&mut m, 5, command::PLAY, 2048.0 / 48_000.0);
            m.command(
                5,
                &AudioSourceCommand {
                    kind: command::SET_SCHEDULED_END,
                    time: 5120.0 / 48_000.0,
                    ..Default::default()
                },
            );
            play(&mut m, 6, command::PLAY, 0.0);
            m.command(
                8,
                &AudioSourceCommand {
                    kind: command::PLAY_ONE_SHOT,
                    clip: 2,
                    volume_scale: 0.5,
                    ..Default::default()
                },
            );
            m.update_suspension();
            m
        };

        let mut reference = build(false);
        let mut fast = build(true);
        assert!(!fast.needs_mix());

        // Step 1: advance 3072 frames (12 BLOCKs); sources 2 and 4 are still playing, 5 just started.
        reference.advance(3072);
        fast.advance_virtual(3072);
        reference.update_suspension();
        fast.update_suspension();

        // Pause source 8 and change attenuation gain on group 101 to verify ramp parity.
        for m in [&mut reference, &mut fast] {
            m.command(
                8,
                &AudioSourceCommand {
                    kind: command::PAUSE,
                    ..Default::default()
                },
            );
            let mut sfx = filter_group(101, 100, "Attenuation");
            sfx.mixer = 100;
            sfx.effects[0].gain = 0.25;
            sfx.effects[0].gain_ramp_measured = true;
            sfx.effects[0].gain_immediate = false;
            m.configure_group(sfx).unwrap();
        }

        // Step 2: advance 6144 frames; sources 2, 4, 5, and one-shot finish, 6 wraps, 8 stays paused.
        reference.advance(6144);
        fast.advance_virtual(6144);
        reference.update_suspension();
        fast.update_suspension();

        // Unpause source 8 and advance another 2048 frames.
        for m in [&mut reference, &mut fast] {
            m.command(
                8,
                &AudioSourceCommand {
                    kind: command::UNPAUSE,
                    ..Default::default()
                },
            );
        }
        reference.advance(2048);
        fast.advance_virtual(2048);
        reference.update_suspension();
        fast.update_suspension();

        assert_eq!(fast.frames(), reference.frames());
        for handle in 1..=8 {
            let a = reference.source_state(handle);
            let b = fast.source_state(handle);
            assert_eq!(b.main, a.main, "source {handle} main state");
            assert_eq!(b.one_shots, a.one_shots, "source {handle} one_shots");
            assert_eq!(b.is_virtual, a.is_virtual, "source {handle} is_virtual");
            assert_eq!(b.has_channel, a.has_channel, "source {handle} has_channel");
            assert!(
                (b.position - a.position).abs() < 1e-9,
                "source {handle} position: fast={} ref={}",
                b.position,
                a.position
            );
        }
        assert_eq!(fast.source_state(2).main, voice_state::NONE);
        assert_eq!(fast.source_state(4).main, voice_state::NONE);
        assert_eq!(fast.source_state(5).main, voice_state::NONE);
        assert_eq!(fast.source_state(8).one_shots, 0);
        assert_eq!(fast.source_state(8).main, voice_state::PLAYING);

        // Virtual-to-real handoff: enable output on `fast` and render PCM from both mixers.
        fast.discard_output = false;
        let mut ref_pcm = vec![0.0f32; 2048 * 2];
        let mut fast_pcm = vec![0.0f32; 2048 * 2];
        reference.render(&mut ref_pcm, 2);
        fast.render(&mut fast_pcm, 2);
        assert!(fast_pcm.iter().any(|&v| v.abs() > 1e-3));
        for (i, (&r, &f)) in ref_pcm.iter().zip(&fast_pcm).enumerate() {
            assert!(
                (r - f).abs() <= 1e-5,
                "handoff sample {i} diverged: ref={r} fast={f}"
            );
        }
    }

    #[test]
    fn virtual_voice_promotion_and_non_power_of_two_completion_frontier_match_full_mix() {
        let build = |discard_output: bool| {
            let mut m = Mixer::new(MixerConfig {
                sample_rate: 48_000,
                buffer_size: 480,
                real_voices: 1,
                virtual_voices: 8,
                ..MixerConfig::default()
            });
            m.discard_output = discard_output;
            m.defer_voice_submission = true;
            m.output_rules.stream_completion = true;
            m.add_clip(1, Clip::new(1, 48_000, vec![0.25; 600]));
            m.add_clip(2, Clip::new(1, 48_000, vec![0.5; 4000]));
            source_with(&mut m, 10, 1, |p| p.priority = 1);
            source_with(&mut m, 11, 2, |p| {
                p.priority = 200;
                p.flags = source_flags::LOOP;
            });
            play(&mut m, 10, command::PLAY, 0.0);
            play(&mut m, 11, command::PLAY, 0.0);
            m.update_suspension();
            m
        };
        let mut reference = build(false);
        let mut fast = build(true);

        // Source 10 finishes at frame 600 inside [0, 960), promoting virtual source 11 to real.
        reference.advance(960);
        fast.advance_virtual(960);
        assert_eq!(fast.source_state(10).main, voice_state::NONE);
        assert_eq!(fast.source_state(11).is_virtual, 0);
        assert_eq!(
            fast.sources[&10].completed_main.map(|c| c.end),
            reference.sources[&10].completed_main.map(|c| c.end)
        );
        assert_eq!(
            fast.source_state(11).position,
            reference.source_state(11).position
        );
    }

    #[test]
    fn advance_virtual_500_voices_scale_and_zero_allocations() {
        let mut m = Mixer::new(MixerConfig {
            sample_rate: 48_000,
            buffer_size: 1024,
            real_voices: 32,
            virtual_voices: 512,
            ..MixerConfig::default()
        });
        m.discard_output = true;
        let mut master = filter_group(100, 0, "Attenuation");
        master.mixer = 100;
        master.effects[0].gain = 1.0;
        master.effects[0].gain_immediate = true;
        m.configure_group(master).unwrap();
        for g in 1..14u64 {
            let mut child = filter_group(100 + g, 100, "Attenuation");
            child.mixer = 100;
            child.effects[0].gain = 0.8;
            child.effects[0].gain_immediate = true;
            m.configure_group(child).unwrap();
        }
        m.add_clip(1, Clip::new(2, 48_000, vec![0.25; 48_000 * 2]));
        for i in 1..=500u64 {
            source_with(&mut m, i, 1, |p| {
                p.group = 100 + (i % 14);
                p.priority = (i % 256) as i32;
                p.spatial_blend = 1.0;
                p.position = Vector3 {
                    x: (i % 25) as f32 * 2.0,
                    y: 0.0,
                    z: (i / 25) as f32 * 2.0,
                };
                p.flags = source_flags::LOOP | source_flags::SPATIAL_STEREO;
            });
            play(&mut m, i, command::PLAY, 0.0);
        }
        m.update_suspension();
        // Warm one frame so any one-time scratch reserves settle.
        m.advance_virtual(3072);

        let start = std::time::Instant::now();
        crate::tests::allocations::start();
        for _ in 0..100 {
            m.advance_virtual(3072);
        }
        let allocs = crate::tests::allocations::finish();
        let elapsed = start.elapsed();

        assert_eq!(allocs, 0, "advance_virtual must not allocate");
        assert_eq!(m.frames(), 101 * 3072);
        let expected_pos = ((101 * 3072) % 48_000) as f64;
        assert_eq!(m.source_state(1).position, expected_pos);
        assert_eq!(m.source_state(500).position, expected_pos);
        let real_count = (1..=500u64)
            .filter(|&h| m.source_state(h).is_virtual == 0)
            .count();
        assert_eq!(real_count, 32);
        assert!(
            elapsed < std::time::Duration::from_millis(500),
            "100 frames of 500-voice advance_virtual(3072) took {elapsed:?}"
        );

        // Repeat with Unity's default auto-suspend mixer (enable_suspend = true, -80 dB threshold):
        // multi-window advances skip the steady prefix and mix only the final DSP window with 0 allocs.
        let mut root_spec = filter_group(100, 0, "Attenuation");
        root_spec.mixer = 100;
        root_spec.enable_suspend = true;
        root_spec.suspend_threshold = 0.0001;
        root_spec.effects[0].gain = 1.0;
        root_spec.effects[0].gain_immediate = true;
        m.configure_group(root_spec).unwrap();
        m.update_suspension();
        m.advance_virtual(3072);

        let susp_start = std::time::Instant::now();
        crate::tests::allocations::start();
        for _ in 0..100 {
            m.advance_virtual(3072);
        }
        let susp_allocs = crate::tests::allocations::finish();
        let susp_elapsed = susp_start.elapsed();
        assert_eq!(
            susp_allocs, 0,
            "suspendable advance_virtual must not allocate"
        );
        assert_eq!(m.group_nodes[&100].last_active, m.frames() - 1024);
        assert!(
            susp_elapsed < std::time::Duration::from_millis(500),
            "100 frames of 500-voice suspendable advance_virtual(3072) took {susp_elapsed:?}"
        );
    }

    #[test]
    fn fast_virtual_advance_preserves_mixer_auto_suspension_and_mid_window_energy() {
        let make = |discard_output: bool| {
            let mut m = Mixer::new(MixerConfig {
                sample_rate: 48_000,
                buffer_size: 1024,
                real_voices: 4,
                virtual_voices: 16,
                ..MixerConfig::default()
            });
            m.discard_output = discard_output;
            m.defer_voice_submission = true;
            let mut root = filter_group(100, 0, "Attenuation");
            root.mixer = 100;
            root.enable_suspend = true;
            root.suspend_threshold = 0.0001;
            root.effects[0].gain = 1.0;
            root.effects[0].gain_immediate = true;
            m.configure_group(root).unwrap();
            m.add_clip(1, Clip::new(2, 48_000, vec![0.25; 15_000 * 2]));
            m.add_clip(2, Clip::new(2, 48_000, vec![0.0; 15_000 * 2]));
            m
        };

        // 1. Loud voice plays 0..15000 inside advance_virtual(20480): last_active matches full mix.
        let mut r1 = make(false);
        let mut f1 = make(true);
        for m in [&mut r1, &mut f1] {
            source_with(m, 1, 1, |p| p.group = 100);
            play(m, 1, command::PLAY, 0.0);
            m.update_suspension();
        }
        r1.advance(20 * 1024);
        f1.advance_virtual(20 * 1024);
        assert_eq!(
            f1.group_nodes[&100].last_active,
            r1.group_nodes[&100].last_active
        );
        assert_eq!(f1.group_nodes[&100].last_active, 14 * 1024);
        for _ in 0..40 {
            r1.advance(1024);
            f1.advance_virtual(1024);
            r1.update_suspension();
            f1.update_suspension();
            assert_eq!(
                f1.group_nodes[&100].suspended,
                r1.group_nodes[&100].suspended
            );
        }

        // 2. Loud looping voice advancing >1s without update_suspension, then Stop + update_suspension.
        let mut r2 = make(false);
        let mut f2 = make(true);
        for m in [&mut r2, &mut f2] {
            source_with(m, 1, 1, |p| {
                p.group = 100;
                p.flags = source_flags::LOOP;
            });
            play(m, 1, command::PLAY, 0.0);
            m.update_suspension();
        }
        for _ in 0..55 {
            r2.advance(1024);
            f2.advance_virtual(1024);
        }
        for m in [&mut r2, &mut f2] {
            m.command(
                1,
                &AudioSourceCommand {
                    kind: command::STOP,
                    ..Default::default()
                },
            );
            m.update_suspension();
        }
        assert_eq!(
            f2.group_nodes[&100].last_active,
            r2.group_nodes[&100].last_active
        );
        assert!(!f2.group_nodes[&100].suspended);
        assert_eq!(
            f2.group_nodes[&100].suspended,
            r2.group_nodes[&100].suspended
        );

        // 3. Silent clip advancing >1s without update_suspension, then Stop + update_suspension suspends.
        let mut r3 = make(false);
        let mut f3 = make(true);
        for m in [&mut r3, &mut f3] {
            source_with(m, 1, 2, |p| {
                p.group = 100;
                p.flags = source_flags::LOOP;
            });
            play(m, 1, command::PLAY, 0.0);
            m.update_suspension();
        }
        for _ in 0..55 {
            r3.advance(1024);
            f3.advance_virtual(1024);
        }
        for m in [&mut r3, &mut f3] {
            m.command(
                1,
                &AudioSourceCommand {
                    kind: command::STOP,
                    ..Default::default()
                },
            );
            m.update_suspension();
        }
        assert_eq!(
            f3.group_nodes[&100].last_active,
            r3.group_nodes[&100].last_active
        );
        assert!(f3.group_nodes[&100].suspended);
        assert_eq!(
            f3.group_nodes[&100].suspended,
            r3.group_nodes[&100].suspended
        );

        // 4a. Mid-window partial energy from prior non-discarded render is preserved across virtual
        // advance (source stopped after 512 frames).
        let mut r4 = make(false);
        let mut f4 = make(false);
        for m in [&mut r4, &mut f4] {
            source_with(m, 1, 1, |p| p.group = 100);
            play(m, 1, command::PLAY, 0.0);
            m.update_suspension();
            m.render(&mut vec![0.0; 512 * 2], 2);
            m.command(
                1,
                &AudioSourceCommand {
                    kind: command::STOP,
                    ..Default::default()
                },
            );
        }
        f4.discard_output = true;
        r4.advance(1024);
        f4.advance_virtual(1024);
        assert_eq!(
            f4.group_nodes[&100].last_active,
            r4.group_nodes[&100].last_active
        );
        assert_eq!(f4.group_nodes[&100].energy, r4.group_nodes[&100].energy);

        // 4b. Mid-window partial render while source keeps playing across 512..1536 preserves both
        // completed-window last_active and trailing partial-window energy bit-for-bit.
        let mut r4b = make(false);
        let mut f4b = make(false);
        for m in [&mut r4b, &mut f4b] {
            source_with(m, 1, 1, |p| p.group = 100);
            play(m, 1, command::PLAY, 0.0);
            m.update_suspension();
            m.render(&mut vec![0.0; 512 * 2], 2);
        }
        f4b.discard_output = true;
        r4b.advance(1024);
        f4b.advance_virtual(1024);
        assert_eq!(
            f4b.group_nodes[&100].last_active,
            r4b.group_nodes[&100].last_active
        );
        assert_eq!(f4b.group_nodes[&100].energy, r4b.group_nodes[&100].energy);
        assert!(f4b.group_nodes[&100].energy > 0.0);

        // 5. Nested mixers (child mixer routed into suspendable parent mixer) plus an unrelated
        // filtered source and constructive two-voice summation match full mix bit-for-bit.
        let mut r5 = make(false);
        let mut f5 = make(true);
        for m in [&mut r5, &mut f5] {
            let mut child = filter_group(200, 100, "Attenuation");
            child.mixer = 200;
            child.enable_suspend = false;
            child.suspend_threshold = 0.0;
            child.effects[0].gain = 1.0;
            child.effects[0].gain_immediate = true;
            m.configure_group(child).unwrap();
            // Each sub-threshold voice has amplitude 0.00008 (< 0.0001), sum is 0.00016 (> 0.0001).
            m.add_clip(3, Clip::new(2, 48_000, vec![0.00008; 4096 * 2]));
            source_with(m, 1, 3, |p| {
                p.group = 200;
                p.flags = source_flags::LOOP;
            });
            source_with(m, 2, 3, |p| {
                p.group = 200;
                p.flags = source_flags::LOOP;
            });
            // Unrelated source with KEEP_OUTPUT forces non-fast-path block rendering.
            source_with(m, 3, 2, |p| {
                p.group = 0;
                p.flags = source_flags::LOOP | source_flags::KEEP_OUTPUT;
            });
            play(m, 1, command::PLAY, 0.0);
            play(m, 2, command::PLAY, 0.0);
            play(m, 3, command::PLAY, 0.0);
            m.update_suspension();
        }
        r5.advance(4096);
        f5.advance_virtual(4096);
        assert_eq!(
            f5.group_nodes[&100].last_active,
            r5.group_nodes[&100].last_active
        );
        assert_eq!(f5.group_nodes[&100].last_active, 3072);
        assert_eq!(f5.group_nodes[&100].energy, r5.group_nodes[&100].energy);

        // 6. Idle suspendable root (no routed active voices, energy == 0) uses try_advance_fast
        // without mixing while advancing unrouted voices in O(1).
        let mut f6 = make(true);
        source_with(&mut f6, 1, 1, |p| {
            p.group = 0;
            p.flags = source_flags::LOOP;
        });
        play(&mut f6, 1, command::PLAY, 0.0);
        f6.update_suspension();
        f6.mixed_frames = 0;
        f6.advance_virtual(4096);
        assert_eq!(f6.mixed_frames, 0);
        assert_eq!(f6.group_nodes[&100].energy, 0.0);

        // 7. Speculative final-window skip confirms in 1 DSP window when final window is loud,
        // and rolls back cleanly to exact `last_active` when only an earlier window was loud.
        let mut r7 = make(false);
        let mut f7 = make(true);
        for m in [&mut r7, &mut f7] {
            let mut pulse = vec![0.0f32; 4096 * 2];
            for s in &mut pulse[..1024 * 2] {
                *s = 0.5;
            }
            m.add_clip(4, Clip::new(2, 48_000, pulse));
            source_with(m, 1, 4, |p| {
                p.group = 100;
                p.flags = source_flags::LOOP;
            });
            play(m, 1, command::PLAY, 0.0);
            m.update_suspension();
        }
        r7.advance(4096);
        f7.advance_virtual(4096);
        assert_eq!(
            f7.group_nodes[&100].last_active,
            r7.group_nodes[&100].last_active
        );
        assert_eq!(f7.group_nodes[&100].last_active, 0);
        assert_eq!(f7.source_state(1).position, r7.source_state(1).position);

        // Loud steady looping voice across 8 DSP windows skips prefix and mixes only the final
        // 1024-frame window (with 0 heap allocations).
        let mut r8 = make(false);
        let mut f8 = make(true);
        for m in [&mut r8, &mut f8] {
            source_with(m, 1, 1, |p| {
                p.group = 100;
                p.flags = source_flags::LOOP;
            });
            play(m, 1, command::PLAY, 0.0);
            m.update_suspension();
            // Warm one multi-window advance so scratch vectors are reserved.
            m.advance_virtual(2048);
        }
        f8.mixed_frames = 0;
        crate::tests::allocations::start();
        f8.advance_virtual(8 * 1024);
        let allocs = crate::tests::allocations::finish();
        r8.advance(8 * 1024);
        assert_eq!(allocs, 0);
        assert_eq!(f8.mixed_frames, 1024);
        assert_eq!(
            f8.group_nodes[&100].last_active,
            r8.group_nodes[&100].last_active
        );
        assert_eq!(f8.group_nodes[&100].energy, r8.group_nodes[&100].energy);
        assert_eq!(f8.source_state(1).position, r8.source_state(1).position);

        // 9. Reverse-started non-looping voice (`position == clip.frames`) switched to `pitch = 0`
        // alongside a suspendable mixer (both loud-confirm and silent-rollback sibling cases)
        // must match full render's completion frontier and voice state bit-for-bit.
        for sibling_clip in [1u64, 2u64] {
            let mut rr = make(false);
            let mut ff = make(true);
            for m in [&mut rr, &mut ff] {
                source_with(m, 1, 1, |p| {
                    p.group = 100;
                    p.pitch = -1.0;
                });
                play(m, 1, command::PLAY, 0.0);
                // Switch to pitch = 0 before advancing so `position == clip.frames` with `step == 0`.
                source_with(m, 1, 1, |p| {
                    p.group = 100;
                    p.pitch = 0.0;
                });
                source_with(m, 2, sibling_clip, |p| {
                    p.group = 100;
                    p.flags = source_flags::LOOP;
                });
                play(m, 2, command::PLAY, 0.0);
                m.update_suspension();
            }
            rr.advance(4096);
            ff.advance_virtual(4096);
            assert_eq!(ff.source_state(1), rr.source_state(1));
            assert_eq!(ff.source_state(2), rr.source_state(2));
            assert_eq!(
                ff.group_nodes[&100].last_active,
                rr.group_nodes[&100].last_active
            );
            assert_eq!(ff.sources[&1].completed_main, rr.sources[&1].completed_main);
        }

        // 10. Short DSP buffer (`buffer_size = 64 < BLOCK`) with unmeasured linear gain ramp
        // (`!SPATIAL_STEREO`) changing gain on a non-fresh voice must match full render bit-for-bit.
        let make_short = |discard_output: bool| {
            let mut m = Mixer::new(MixerConfig {
                sample_rate: 48_000,
                buffer_size: 64,
                real_voices: 4,
                virtual_voices: 8,
                ..MixerConfig::default()
            });
            m.discard_output = discard_output;
            let mut root = filter_group(100, 0, "Attenuation");
            root.mixer = 100;
            root.enable_suspend = true;
            root.suspend_threshold = 0.0001;
            root.effects[0].gain = 1.0;
            root.effects[0].gain_immediate = true;
            m.configure_group(root).unwrap();
            m.add_clip(1, Clip::new(2, 48_000, vec![0.00015; 4096 * 2]));
            source_with(&mut m, 1, 1, |p| {
                p.group = 100;
                p.volume = 0.0;
                p.flags = source_flags::LOOP;
            });
            play(&mut m, 1, command::PLAY, 0.0);
            m.update_suspension();
            // Advance one window so the voice is non-fresh at gain 0.0.
            m.advance(64);
            // Raise volume so a snapped gain at `last_w` would cross threshold, whereas the
            // 128-frame linear ramp from 0.0 -> 0.8 stays below threshold across [64, 128).
            source_with(&mut m, 1, 1, |p| {
                p.group = 100;
                p.volume = 0.8;
                p.flags = source_flags::LOOP;
            });
            m
        };
        let mut r10 = make_short(false);
        let mut f10 = make_short(true);
        r10.advance(128);
        f10.advance_virtual(128);
        assert_eq!(
            f10.group_nodes[&100].last_active,
            r10.group_nodes[&100].last_active
        );
        assert_eq!(f10.group_nodes[&100].energy, r10.group_nodes[&100].energy);
        assert_eq!(f10.source_state(1), r10.source_state(1));
    }

    #[test]
    fn render_sources_virtual_fast_path_with_zone_and_promotion_matches_full_mix() {
        let build = |real_voices: usize| {
            let mut m = Mixer::new(MixerConfig {
                sample_rate: 48_000,
                buffer_size: 1024,
                real_voices,
                virtual_voices: 8,
                ..MixerConfig::default()
            });
            m.defer_voice_submission = true;
            m.update_zone(
                &AudioFilterDescriptor {
                    id: 1,
                    kind: filter_kind::REVERB,
                    reverb: [
                        0.0, -1000.0, 0.0, 1.0, 0.5, -1000.0, 0.02, 0.0, 0.04, 100.0, 100.0,
                        5000.0, 0.0, 250.0,
                    ],
                    ..Default::default()
                },
                true,
            );
            m.add_clip(1, Clip::new(2, 48_000, vec![0.3; 1024 * 2]));
            let wave: Vec<f32> = (0..4096)
                .flat_map(|i| {
                    let v = (i as f32 * 0.05).sin() * 0.4;
                    [v, v * 0.5]
                })
                .collect();
            m.add_clip(2, Clip::new(2, 48_000, wave));
            source_with(&mut m, 10, 1, |p| {
                p.priority = 1;
                p.reverb_zone_mix = 1.0;
                p.flags = source_flags::SPATIAL_STEREO | source_flags::ZONE_VOICE_SEND;
            });
            source_with(&mut m, 11, 2, |p| {
                p.priority = 200;
                p.reverb_zone_mix = 1.0;
                p.flags = source_flags::LOOP
                    | source_flags::SPATIAL_STEREO
                    | source_flags::ZONE_VOICE_SEND;
            });
            play(&mut m, 10, command::PLAY, 0.0);
            play(&mut m, 11, command::PLAY, 0.0);
            m.update_suspension();
            m
        };

        // With real_voices = 1, source 11 is virtual during frames 0..1024 while source 10 plays
        // in the active reverb zone, then promotes to real once source 10 completes.
        let mut virtualized = build(1);
        let mut out1 = vec![0.0; 1024 * 2];
        virtualized.render(&mut out1, 2);
        assert_eq!(virtualized.source_state(10).main, voice_state::NONE);
        assert_eq!(virtualized.source_state(11).position, 1024.0);
        // After promotion, source 11 must invalidate zone_send.until and feed the reverb zone cleanly.
        let mut out2 = vec![0.0; 1024 * 2];
        virtualized.render(&mut out2, 2);
        assert_eq!(virtualized.source_state(11).is_virtual, 0);
        assert_eq!(virtualized.source_state(11).position, 2048.0);
        assert!(out2.iter().any(|&s| s.abs() > 0.05));
    }

    #[test]
    fn unheard_voice_edge_cases_match_full_render() {
        let build = |discard_output: bool| {
            let mut m = Mixer::new(MixerConfig {
                sample_rate: 48_000,
                buffer_size: 1024,
                speaker_mode: speaker_mode::PROLOGIC,
                real_voices: 8,
                virtual_voices: 16,
                ..MixerConfig::default()
            });
            m.discard_output = discard_output;
            m.defer_voice_submission = true;
            m.output_rules.multichannel_voices = true;
            m.add_clip(1, Clip::new(2, 48_000, vec![0.25; 4096 * 2]));
            m.add_clip(2, Clip::new(2, 48_000, Vec::new()));
            m.add_clip(3, Clip::new(6, 48_000, vec![0.1; 1024 * 6]));

            // 1: end_at <= start_at (scheduled end before scheduled start)
            source_with(&mut m, 1, 1, |_| {});
            play(&mut m, 1, command::PLAY, 500.0 / 48_000.0);
            m.command(
                1,
                &AudioSourceCommand {
                    kind: command::SET_SCHEDULED_END,
                    time: 200.0 / 48_000.0,
                    ..Default::default()
                },
            );
            // 2: empty clip (clip.frames == 0)
            source_with(&mut m, 2, 2, |_| {});
            play(&mut m, 2, command::PLAY, 0.0);
            // 3, 4, 5: non-finite pitch (NaN, +inf, -inf)
            for (h, pitch) in [(3, f32::NAN), (4, f32::INFINITY), (5, f32::NEG_INFINITY)] {
                source_with(&mut m, h, 1, |p| p.pitch = pitch);
                play(&mut m, h, command::PLAY, 0.0);
            }
            // 6: rejected multichannel input (6ch spatial in Prologic)
            source_with(&mut m, 6, 3, |p| p.spatial_blend = 0.5);
            play(&mut m, 6, command::PLAY, 0.0);
            m.update_suspension();
            m
        };

        let mut reference = build(false);
        let mut fast = build(true);
        reference.advance(1024);
        fast.advance_virtual(1024);
        for h in 1..=6 {
            let a = reference.source_state(h);
            let b = fast.source_state(h);
            assert_eq!(b.main, a.main, "source {h} main");
            assert_eq!(b.position.is_nan(), a.position.is_nan(), "source {h} nan");
            if !a.position.is_nan() {
                assert_eq!(b.position, a.position, "source {h} position");
            }
        }
        assert_eq!(
            fast.sources[&6].input_rejected,
            reference.sources[&6].input_rejected
        );
    }

    #[test]
    fn backed_clip_lazy_hydration_and_unload_respects_active_voices() {
        let mut m = Mixer::new(MixerConfig::default());
        m.add_backed_clip(10, Clip::unloaded(2, 48_000, 1024), "guid-a".to_string());
        assert_eq!(
            m.clip_memory(),
            (1, 0),
            "unloaded clip must retain 0 PCM bytes"
        );
        assert_eq!(m.clip_backing_if_unloaded(10).as_deref(), Some("guid-a"));

        // Hydrate PCM on demand.
        let pcm: Vec<f32> = (0..2048).map(|i| (i as f32) * 0.0001).collect();
        assert!(m.set_clip_samples(10, pcm.clone()));
        assert_eq!(m.clip_memory(), (1, 2048 * std::mem::size_of::<f32>()));
        assert!(m.clip_backing_if_unloaded(10).is_none());

        // Subsequent set_clip_samples must not overwrite SetData edits.
        let mut edit = [0.75f32];
        assert!(m.clip_data(10, 0, &mut edit, true));
        assert!(m.set_clip_samples(10, vec![0.0; 2048]));
        let mut read = [0.0f32];
        assert!(m.clip_data(10, 0, &mut read, false));
        assert_eq!(read[0], 0.75);

        // Unload refuses while a voice is actively playing the clip.
        source_with(&mut m, 1, 10, |_| {});
        play(&mut m, 1, command::PLAY, 0.0);
        assert!(m.is_clip_in_use(10));
        assert!(!m.unload_clip_samples(10).0);
        assert_eq!(m.clip_memory(), (1, 2048 * std::mem::size_of::<f32>()));

        // After Stop, unload frees PCM memory back to 0 while keeping metadata & backing key.
        m.command(
            1,
            &AudioSourceCommand {
                kind: command::STOP,
                ..Default::default()
            },
        );
        assert!(!m.is_clip_in_use(10));
        assert!(m.unload_clip_samples(10).0);
        assert_eq!(m.clip_memory(), (1, 0));
        assert_eq!(m.clip_store.read().unwrap().clip(10).unwrap().frames, 1024);
        assert_eq!(m.clip_backing_if_unloaded(10).as_deref(), Some("guid-a"));

        // User-created (non-backed) clips never unload via unload_clip_samples.
        m.add_clip(11, Clip::new(1, 48_000, vec![0.25; 512]));
        assert!(!m.unload_clip_samples(11).0);
        assert_eq!(m.clip_memory(), (2, 512 * std::mem::size_of::<f32>()));

        // Unbacked AssetBundle clips added via add_clip_pcm stay resident across unload_clip_samples.
        let bundle_pcm = prepare_clip_pcm(vec![0.25; 256]);
        m.add_clip_pcm(12, Clip::unloaded(1, 48_000, 256), bundle_pcm);
        assert!(!m.unload_clip_samples(12).0);
        assert_eq!(
            m.clip_memory(),
            (
                3,
                512 * std::mem::size_of::<f32>() + 256 * std::mem::size_of::<i16>()
            )
        );

        // release_clip clears both clip and backing key.
        m.release_clip(10);
        assert!(m.clip_backing_if_unloaded(10).is_none());
    }

    #[test]
    fn prepare_clip_pcm_handles_boundary_values_without_loss() {
        // Exact i16 boundaries: i16::MIN (-1.0), 0.0, i16::MAX (32767/32768).
        let exact = vec![
            (i16::MIN as f32) / 32768.0,
            0.0f32,
            (i16::MAX as f32) / 32768.0,
        ];
        match prepare_clip_pcm(exact.clone()) {
            PreparedClipPcm::I16(v) => assert_eq!(v, vec![i16::MIN, 0, i16::MAX]),
            _ => panic!("expected exact i16 compaction"),
        }
        // Values that do not round-trip bit-identically must stay F32.
        for non_exact in [
            -0.0f32,
            1.0f32,
            f32::NAN,
            f32::INFINITY,
            f32::NEG_INFINITY,
            0.3f32,
        ] {
            assert!(
                matches!(
                    prepare_clip_pcm(vec![0.0, non_exact]),
                    PreparedClipPcm::F32(_)
                ),
                "expected F32 fallback for {non_exact:?}"
            );
        }
        assert!(matches!(
            prepare_clip_pcm(Vec::new()),
            PreparedClipPcm::Empty
        ));
    }

    #[test]
    fn lossless_pcm16_compaction_halves_ram_is_bit_exact_and_promotes_on_non_i16_write() {
        // Exact 16-bit PCM samples (e.g. from 16-bit WAV / PCM import).
        let exact_i16_floats: Vec<f32> = (-128i16..128).map(|q| (q as f32) / 32768.0).collect();
        let mut m = Mixer::new(MixerConfig::default());
        m.add_backed_clip(1, Clip::unloaded(1, 48_000, 256), "pcm16-asset".to_string());
        assert!(m.set_clip_samples(1, exact_i16_floats.clone()));
        // Stored as i16 (2 bytes/sample = 512 bytes instead of 1024 bytes).
        assert_eq!(m.clip_memory(), (1, 256 * std::mem::size_of::<i16>()));

        // Readback is bit-identical to original f32 values.
        let mut read = vec![0.0f32; 256];
        assert!(m.clip_data(1, 0, &mut read, false));
        for (a, b) in exact_i16_floats.iter().zip(read.iter()) {
            assert_eq!(a.to_bits(), b.to_bits());
        }

        // Playback output is bit-identical to an equivalent f32 clip.
        let mut ref_m = Mixer::new(MixerConfig::default());
        ref_m.add_clip(1, Clip::new(1, 48_000, exact_i16_floats.clone()));
        for mixer in [&mut m, &mut ref_m] {
            source_with(mixer, 10, 1, |_| {});
            play(mixer, 10, command::PLAY, 0.0);
        }
        let mut out_compact = vec![0.0f32; 256 * 2];
        let mut out_f32 = vec![0.0f32; 256 * 2];
        m.render(&mut out_compact, 2);
        ref_m.render(&mut out_f32, 2);
        for (a, b) in out_compact.iter().zip(out_f32.iter()) {
            assert_eq!(a.to_bits(), b.to_bits());
        }

        // Writing an exact i16 value keeps compact storage; writing a non-i16 float promotes to f32.
        let mut exact_write = [0.5f32];
        assert!(m.clip_data(1, 0, &mut exact_write, true));
        assert_eq!(m.clip_memory(), (1, 256 * std::mem::size_of::<i16>()));

        let mut non_i16 = [0.1234567f32];
        assert!(m.clip_data(1, 1, &mut non_i16, true));
        assert_eq!(m.clip_memory(), (1, 256 * std::mem::size_of::<f32>()));
        let mut verify = [0.0f32; 2];
        assert!(m.clip_data(1, 0, &mut verify, false));
        assert_eq!(verify[0], 0.5);
        assert_eq!(verify[1], 0.1234567);

        // Unloading frees both compact and promoted storage.
        m.command(
            10,
            &AudioSourceCommand {
                kind: command::STOP,
                ..Default::default()
            },
        );
        assert!(m.unload_clip_samples(1).0);
        assert_eq!(m.clip_memory(), (1, 0));
    }
}
