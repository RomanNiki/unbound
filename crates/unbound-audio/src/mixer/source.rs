use super::*;

/// Said once: a clipless generator source keeps playing without its spatializer.
static GENERATOR_SPATIALIZER_SAID: AtomicBool = AtomicBool::new(false);
/// Said once: where a plugin source sends to the reverb zones is not measured.
static PLUGIN_ZONE_SEND_SAID: AtomicBool = AtomicBool::new(false);

/// Says once that a spatialized clipless generator keeps playing without its spatializer.
pub(super) fn say_generator_spatializer(source: &Source) {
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
pub(super) fn say_plugin_zone_send(source: &Source) {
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

/// Source gain changes accumulate for 64 samples, then reach the exact target.
/// Measured by tests/projects/audiodistortion at both output rates.
pub(super) const VOICE_GAIN_RAMP_FRAMES: u32 = 64;
/// The widest clip whose decoded inputs reach the output through a per-voice matrix.
pub(super) const MAX_INPUT_CHANNELS: usize = 8;
/// Playback was refused because multichannel rendering is outside its measured context.
pub const INPUT_UNSUPPORTED: i32 = -1;

/// How a clip of more than two channels plays.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum InputMode {
    /// Other releases: the first two inputs, unmeasured.
    Legacy,
    /// Every decoded input reaches the layout through [`input_matrix`].
    Measured,
    Unsupported,
}

impl InputMode {
    /// `speaker_mode`: the active output layout. Spatial voices in Prologic output are
    /// unmeasured.
    pub(super) fn of(params: &SourceParams, measured: bool, speaker_mode: i32) -> Self {
        if !measured {
            Self::Legacy
        } else if speaker_mode != speaker_mode::PROLOGIC || two_d(params) {
            Self::Measured
        } else {
            Self::Unsupported
        }
    }

    pub(super) fn rejects(self, clip: Option<&Clip>) -> bool {
        clip.is_some_and(|clip| {
            clip.channels > 2
                && self != Self::Legacy
                && (self != Self::Measured || clip.channels > MAX_INPUT_CHANNELS)
        })
    }
}

/// No spatial blend at any distance.
pub(super) fn two_d(params: &SourceParams) -> bool {
    params.spatial_blend <= 0.0
        && params.spatial_blend_scalar.is_none_or(|v| v <= 0.0)
        && params.spatial_blend_curve.iter().all(|value| *value <= 0.0)
}

/// The pan balance side that scales a 2D gain: `panStereo`'s left or right gain, or none.
#[derive(Clone, Copy, PartialEq, Debug)]
pub(super) enum Side {
    L,
    R,
    C,
}

/// One decoded input's 2D gain into one output channel.
#[derive(Clone, Copy, PartialEq, Debug)]
pub(super) struct InputGain {
    pub(super) gain: f32,
    pub(super) side: Side,
}

pub(super) type InputRow = [InputGain; MAX_INPUT_CHANNELS];

/// The 2D gains of a clip of `width` channels (3 to 8) into each output channel of `mode`, as
/// `[output][input]`, each scaled by its side's balance. A clip of an odd width other than
/// one reaches only LFE, from its fourth input; Prologic uses the Stereo gains. Unity
/// 6000.0.71f1, tests/projects/audiopitch SIX_LAYOUTS.md, ENCODING.md and INPUT_CONTEXTS.md.
/// The Mono output has one row; its graph carries it on both lanes.
pub(super) fn input_layout(width: usize, mode: i32) -> &'static [InputRow] {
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
pub(super) fn input_matrix(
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

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) struct CompletedVoice {
    pub(super) end: u64,
    pub(super) stream_token: i32,
    pub(super) stream_released: bool,
    pub(super) rejected: bool,
}

#[derive(Debug)]
pub(super) struct Voice {
    pub(super) clip: u64,
    /// In clip frames; for a streamed clip, frames played since it started.
    pub(super) position: f64,
    pub(super) start_at: u64,
    pub(super) end_at: u64,
    pub(super) paused: bool,
    pub(super) submitted: bool,
    /// The audio update has not yet published the initial scheduled start.
    pub(super) start_pending: bool,
    pub(super) volume_scale: f32,
    /// Non-zero monotonic token tracking a streamed clip's buffer ownership.
    pub(super) stream_token: i32,
    /// The previous gain matrix, indexed by output and the voice's input width.
    pub(super) matrix: Matrix,
    pub(super) fresh: bool,
    /// Startup and measured parameter changes use the same 64-sample gain ramp.
    pub(super) fade_frames: u32,
    /// Target minus the gain at the start of the current ramp.
    pub(super) fade_delta: Matrix,
    /// Accumulated gain for the next sample.
    pub(super) fade_matrix: Matrix,
    pub(super) stream: Option<StreamState>,
    pub(super) zone_send: ZoneSendState,
    /// Set after the first rendered frame; gain changes do not make a voice new again.
    pub(super) rendered: bool,
}

impl Voice {
    pub(super) fn new(clip: u64, position: f64, start_at: u64, volume_scale: f32) -> Self {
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
    pub(super) fn completion_position(&self, clip: Option<&Clip>) -> f64 {
        match (&self.stream, clip) {
            (Some(stream), Some(clip)) if clip.frames > 0 => {
                (stream.origin as f64 + self.position).min(clip.frames as f64)
            }
            (Some(stream), _) => stream.origin as f64 + self.position,
            _ => self.position,
        }
    }

    /// Advances the gain ramp of the first `entries` matrix entries.
    pub(super) fn advance_fade(&mut self, measured: bool, entries: usize) {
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
    pub(super) fn advance_fade_by(&mut self, count: u64, measured: bool, entries: usize) {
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

#[derive(Debug, Default)]
pub struct Source {
    pub params: SourceParams,
    /// Computed once per render chunk and reused while mixing this source's voices.
    pub(super) spatial: spatial::Spatialized,
    /// Mixer spatial epoch for which `spatial` is valid (0 = dirty).
    pub(super) cached_spatial_epoch: u64,
    pub(super) main: Option<Voice>,
    pub(super) one_shots: Vec<Voice>,
    /// Where the next `Play` starts (`time` set while stopped).
    pub(super) pending_position: f64,
    /// Last explicit seek position, restored on natural/scheduled completion (6000.0).
    pub(super) saved_seek_position: f64,
    pub(super) is_virtual: bool,
    pub(super) output: Option<SharedRing>,
    pub(super) generator: GeneratorState,
    pub(super) generator_gain: Option<ParameterRamp>,
    pub(super) played: bool,
    // Processing survives natural voice completion; explicit Stop tears it down.
    pub(super) filter_started: bool,
    pub(super) filter_paused: bool,
    pub(super) filtered: Vec<f32>,
    /// The scripts' buffer in the output layout's channel count (see [`call_in_layout`]).
    pub(super) layout_scratch: Vec<f32>,
    pub(super) bypass_dry: Vec<f32>,
    pub(super) filtered_offset: usize,
    pub(super) component_playback: bool,
    pub(super) completed_shots: Vec<CompletedVoice>,
    pub(super) completed_main: Option<CompletedVoice>,
    /// A render-side admission failure awaiting a control-thread diagnostic.
    pub(super) input_rejected: bool,
    pub(super) completion_frontier: u64,
    /// Its filter components (`params.filters`), with this source's own state.
    pub(super) chain: FilterChain,
    /// The same components on each extra channel pair of the output layout.
    pub(super) lanes: Vec<FilterChain>,
    /// The extra channel pairs of `filtered` and `bypass_dry`, one buffer length per pair.
    pub(super) filtered_extra: Vec<f32>,
    pub(super) bypass_extra: Vec<f32>,
    /// The mixer frame up to which the components still run after the last voice ended.
    pub(super) chain_tail: Option<u64>,
    /// Explicit Stop freezes component histories until playback resumes.
    pub(super) components_stopped: bool,
    /// Native audio spatializer DSP instance (owned per source while `spatialize` is enabled).
    pub(super) spatializer_dsp: Option<PluginInstance>,
    /// Native ambisonic decoder DSP instance (active when playing an ambisonic clip).
    pub(super) ambisonic_dsp: Option<PluginInstance>,
    /// The plugin definitions (their addresses) whose `create` failed for this source: not
    /// retried until `spatialize` changes, another plugin is selected or audio restarts.
    pub(super) spatializer_failed: Option<usize>,
    pub(super) ambisonic_failed: Option<usize>,
    /// Cached `SetAmbisonicDecoderFloat` values (`f32::INFINITY` sentinel = never set).
    pub(super) ambisonic_params: Vec<f32>,
    /// Preallocated scratch buffers for native plugin DSP callbacks (zero render-thread allocs).
    pub(super) plugin_in: Vec<f32>,
    pub(super) plugin_out: Vec<f32>,
    pub(super) ambi_in: Vec<f32>,
    pub(super) ambi_out: Vec<f32>,
    /// Distance attenuation applied before/after spatializer DSP for the current render chunk.
    pub(super) spatializer_pre_attn: f32,
    pub(super) spatializer_post_attn: f32,
    /// Last snapshot exported to `PublishedState`; unchanged idle sources skip republishing.
    pub(super) last_published: Option<PublishedSourceSnapshot>,
    /// Set whenever a control mutation or virtualization transition may alter published state.
    pub(super) state_may_have_changed: bool,
}

impl Source {
    #[inline]
    pub(crate) fn force_republish(&mut self) {
        self.last_published = None;
        self.state_may_have_changed = true;
    }

    #[inline]
    pub(super) fn needs_publish_check(&self) -> bool {
        self.state_may_have_changed
            || self.main.is_some()
            || !self.one_shots.is_empty()
            || self.completed_main.is_some()
            || !self.completed_shots.is_empty()
            || self.input_rejected
            || self.is_virtual
            || self.last_published.as_ref().is_none_or(|prev| {
                prev.state.main != voice_state::NONE
                    || prev.state.one_shots > 0
                    || prev.state.has_channel != 0
                    || prev.state.is_virtual != i32::from(self.params.clip != 0 || self.played)
                    || prev.state.position.to_bits() != self.pending_position.to_bits()
                    || prev.active_main_clip != 0
                    || prev.active_multichannel_one_shot
                    || prev.input_rejected
            })
    }
}

impl Source {
    pub(super) fn tracked_stream_tokens(&self) -> usize {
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
    pub(super) fn reserve_buffers(&mut self, config: &MixerConfig) {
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
    pub(super) fn attach_spatializer(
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

    pub(super) fn reserve_plugin_buffers(&mut self, config: &MixerConfig) {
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
    pub(super) fn reserve_lanes(&mut self, config: &MixerConfig) {
        let pairs = config.extra_pairs();
        let length = config.buffer_size.max(1) as usize * 2;
        self.filtered_extra.resize(pairs * length, 0.0);
        self.bypass_extra.resize(
            pairs * config.buffer_size.max(BLOCK as u32) as usize * 2,
            0.0,
        );
    }

    pub(super) fn process_components(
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
    pub(super) fn bypass_lanes(
        &mut self,
        extra: Option<&mut Lanes<'_>>,
        frames: usize,
        begin: bool,
    ) {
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

    pub(super) fn reset_chains(&mut self) {
        self.chain.reset();
        self.lanes.iter_mut().for_each(FilterChain::reset);
    }

    pub(super) fn filter_only(&self) -> bool {
        self.params.clip == 0 && self.params.has(source_flags::FILTER) && self.main.is_some()
    }

    pub(super) fn begin_bypass(&mut self, samples: &mut [f32]) {
        self.bypass_dry[..samples.len()].copy_from_slice(samples);
        samples.fill(0.0);
    }

    pub(super) fn scale_generator(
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
    pub(super) fn run_bypassed_components(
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

    pub(super) fn end_bypass(&self, samples: &mut [f32]) {
        for (sample, dry) in samples.iter_mut().zip(&self.bypass_dry) {
            *sample += *dry;
        }
    }

    pub(super) fn active(&self) -> bool {
        self.main.as_ref().is_some_and(|v| !v.paused) || self.one_shots.iter().any(|v| !v.paused)
    }
}

/// Clipless filters supply PCM ahead of playback, in configured DSP buffers. The
/// first pull primes the current and next buffer; later pulls consume the prior
/// callback's samples while requesting the next one. Pausing preserves that queue.
#[derive(Debug, Default)]
pub(super) struct GeneratorState {
    pub(super) current: Vec<f32>,
    pub(super) next: Vec<f32>,
    pub(super) offset: usize,
}

impl GeneratorState {
    /// An empty queue that keeps `previous`'s buffers, so the next fill reuses them.
    pub(super) fn restarted(mut previous: Self) -> Self {
        previous.current.clear();
        previous.next.clear();
        previous.offset = 0;
        previous
    }

    /// Fills stereo `out` from DSP buffers of `frames` frames generated in the output layout's
    /// `channels` (Unity 6000.0.71f1 passes the layout's channel count to a clipless source's
    /// `OnAudioFilterRead`, tests/projects/audiopitch `context_*_generator`).
    pub(super) fn render(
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

pub(super) fn frame_of(seconds: f64, rate: u32) -> u64 {
    (seconds.max(0.0) * rate as f64).round() as u64
}

pub(super) fn source_spatial(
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

#[derive(Clone, Copy)]
pub(super) struct PlaybackPitch {
    pub(super) source: f32,
    pub(super) group: f32,
    pub(super) doppler: f32,
}

impl PlaybackPitch {
    pub(super) fn for_clip(self, clip: &Clip, stream_completion: bool) -> Self {
        if stream_completion && clip.disallows_negative_pitch && self.source < 0.0 {
            Self {
                source: 0.0,
                ..self
            }
        } else {
            self
        }
    }

    pub(super) fn step(
        self,
        clip_rate: u32,
        output_rate: u32,
        measured: bool,
        resampling: bool,
    ) -> f64 {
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
pub(super) struct ZoneSendState {
    pub(super) until: u64,
    pub(super) next_at: u64,
    pub(super) next_position: f64,
    pub(super) end_at: u64,
    pub(super) looping: bool,
    pub(super) step: f64,
    pub(super) include: bool,
    pub(super) gain: Option<ParameterRamp>,
    pub(super) return_id: Option<u64>,
}

impl ZoneSendState {
    pub(super) fn connection_gain(
        &mut self,
        gain: f32,
        return_id: u64,
        already_playing: bool,
    ) -> f32 {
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
pub(super) struct ZoneSend<'a> {
    pub(super) return_id: u64,
    pub(super) samples: &'a mut [f32],
    pub(super) extra: Option<Lanes<'a>>,
    pub(super) gain: f32,
    pub(super) buffer_size: u64,
}

/// A naturally completing voice omits its entire last DSP buffer from the zone send.
/// Predict with the same additions as playback, including partial device periods, so a
/// fractional cursor near an endpoint cannot select a different buffer.
pub(super) fn voice_finishes_before(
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

#[allow(clippy::too_many_arguments)]
pub(super) fn render_ambisonic_voice_locked(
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
pub(super) fn render_ambisonic_voice(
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
pub(super) fn voice_frame(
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
pub(super) fn advance_voice(voice: &mut Voice, clip: &Clip, step: f64, looping: bool) -> bool {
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
pub(super) fn voice_target(
    gains: &VoiceGains,
    clip: Option<&Clip>,
) -> Option<(Matrix, usize, usize)> {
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
pub(super) fn render_voice_locked(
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
pub(super) fn render_one_shot_voices(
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
pub(super) fn render_source_voices(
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

/// Gain entries of a voice matrix: up to eight inputs for up to eight output channels.
pub(super) const MATRIX_ENTRIES: usize = 8 * MAX_INPUT_CHANNELS;

/// Output-major gains, `[output * inputs + input]`: two inputs for ordinary voices, the clip's
/// width for measured multichannel voices.
pub(super) type Matrix = [f32; MATRIX_ENTRIES];

/// A two-input matrix of `gains` (`[output * 2 + input]`), the other entries zero.
pub(super) fn two_input_matrix(gains: &[f32]) -> Matrix {
    let mut matrix = [0.0; MATRIX_ENTRIES];
    matrix[..gains.len()].copy_from_slice(gains);
    matrix
}

/// A source's state for this block that [`input_matrix`] needs.
#[derive(Clone, Copy, Default)]
pub(super) struct Inputs {
    pub(super) mode: i32,
    pub(super) speakers: Option<SpeakerLayout>,
    pub(super) panning: spatial::Panning,
    pub(super) pan: f32,
    pub(super) volume: f32,
    /// Native spatializer/ambisonic 4-channel paths leave LFE silent in 5.1/7.1
    /// (`tests/projects/audionativedsp` `layout.mode5point1/mode7point1.spat_quad_pass`, `ambi`).
    pub(super) zero_quad_lfe: bool,
}

impl Inputs {
    pub(super) fn matrix(&self, width: usize) -> (Matrix, usize) {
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
pub(super) struct VoiceGains {
    /// Stereo clips.
    pub(super) target: Matrix,
    /// Mono clips, when the release's spatial profile measured them separately.
    pub(super) mono_target: Option<Matrix>,
    /// A 2D source's pan, applied with the equal-power law to mono clips without `mono_target`.
    pub(super) mono_pan: Option<f32>,
    /// The matrix entries in use: the front pair's four, then two per extra output channel.
    pub(super) entries: usize,
    /// Measured output can retain every decoded input of a clip wider than stereo.
    pub(super) input_mode: InputMode,
    /// What [`input_matrix`] needs for such a voice.
    pub(super) inputs: Inputs,
}

impl VoiceGains {
    /// Front-pair gains (stereo, Prologic).
    pub(super) fn stereo(
        target: [f32; 4],
        mono_target: Option<[f32; 4]>,
        mono_pan: Option<f32>,
    ) -> Self {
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
    pub(super) fn surround(gains: &spatial::SurroundGains, volume: f32, channels: usize) -> Self {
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
    pub(super) fn mono_output(gains: &spatial::MonoGains, volume: f32) -> Self {
        let [left, right] = gains.stereo.map(|g| g * volume);
        let mono = gains.mono * volume;
        Self::stereo(
            [left, right, left, right],
            Some([mono, 0.0, mono, 0.0]),
            None,
        )
    }
    /// The matrix of a clip with `channels` channels (a mono clip feeds both inputs).
    pub(super) fn matrix(&self, channels: usize) -> Matrix {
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
pub(super) fn matrix_output(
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
pub(super) fn decoded_voice_frame<const CHANNELS: usize>(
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
pub(super) fn render_voice(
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
pub(super) fn is_simple_unheard_source(
    source: &Source,
    filter: bool,
    has_queued: bool,
    tail: bool,
) -> bool {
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
pub(super) fn source_playback_params(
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

pub(super) fn source_voice_gains(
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
pub(super) fn completion_frontier_for(t0: u64, n: usize, ended_dsp: u64, dsp_frames: u64) -> u64 {
    let block_end = (t0 + ((ended_dsp.saturating_sub(t0)) / BLOCK as u64 + 1) * BLOCK as u64)
        .min(t0 + n as u64);
    block_end.div_ceil(dsp_frames) * dsp_frames
}

/// Advances all unheard decoded voices of a simple source across `n` frames without touching any
/// PCM buffers, matching `render_source_voices` state transitions and completion frontiers.
#[allow(clippy::too_many_arguments)]
pub(super) fn advance_unheard_source_voices(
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
pub(super) fn advance_unheard_voice(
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
pub(super) fn move_unheard_voice(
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
pub(super) fn move_unheard_voice_with_dsp(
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

impl Mixer {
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

    pub(super) fn ensure_spatializer_dsp(&mut self, handle: u64) -> Option<&mut PluginInstance> {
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

    pub(crate) fn source_mut(&mut self, handle: u64) -> Option<&mut Source> {
        self.sources.get_mut(&handle)
    }

    pub(crate) fn has_completed_stream_tokens(&self) -> bool {
        !self.completed_stream_tokens.is_empty()
    }

    pub(crate) fn drain_completed_stream_tokens(&mut self, out: &mut Vec<(u64, i32)>) {
        out.extend(self.completed_stream_tokens.drain(..));
    }

    #[inline]
    fn build_source_snapshot(
        frames: u64,
        handle: u64,
        source: &Source,
        clips: &HashMap<u64, Clip>,
    ) -> PublishedSourceSnapshot {
        let state = Self::source_state_from_parts(frames, source, clips);
        let active_main_clip = source.main.as_ref().map_or(0, |v| v.clip);
        let active_multichannel_one_shot = source
            .one_shots
            .iter()
            .any(|v| clips.get(&v.clip).is_some_and(|c| c.channels > 2));
        PublishedSourceSnapshot {
            handle,
            state,
            active_main_clip,
            active_multichannel_one_shot,
            input_rejected: source.input_rejected,
        }
    }

    /// Snapshots only sources whose published state may have changed since the last publish into
    /// `out` under a lazy `clip_store.read()`, releasing `clip_store` before returning so callers
    /// never nest `PublishedState` and `ClipStore`.
    pub(crate) fn snapshot_source_states_changed(
        &mut self,
        out: &mut Vec<PublishedSourceSnapshot>,
    ) {
        out.clear();
        let frames = self.frames;
        let mut store_guard = None;
        for (&handle, source) in &mut self.sources {
            if !source.needs_publish_check() {
                continue;
            }
            let store = store_guard
                .get_or_insert_with(|| self.clip_store.read().unwrap_or_else(|e| e.into_inner()));
            let snap = Self::build_source_snapshot(frames, handle, source, &store.clips);
            source.state_may_have_changed = false;
            if source
                .last_published
                .as_ref()
                .is_none_or(|prev| !prev.same_as(&snap))
            {
                source.last_published = Some(snap);
                out.push(snap);
            }
        }
    }

    /// Snapshots only the listed `handles` into `out` under `clip_store.read()`. When `force_emit`
    /// is true (e.g. after draining commands whose optimistic state was written on the control
    /// thread), every live listed handle is emitted even if its state matches `last_published`.
    pub(crate) fn snapshot_source_states_for_handles(
        &mut self,
        handles: &[u64],
        force_emit: bool,
        out: &mut Vec<PublishedSourceSnapshot>,
    ) {
        out.clear();
        if handles.is_empty() {
            return;
        }
        let frames = self.frames;
        let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
        for &handle in handles {
            let Some(source) = self.sources.get_mut(&handle) else {
                continue;
            };
            let snap = Self::build_source_snapshot(frames, handle, source, &store.clips);
            source.state_may_have_changed = false;
            let changed = source
                .last_published
                .as_ref()
                .is_none_or(|prev| !prev.same_as(&snap));
            if force_emit || changed {
                source.last_published = Some(snap);
                out.push(snap);
            }
        }
    }

    /// Snapshots one live source handle under `clip_store.read()` and updates its cached
    /// `last_published` state.
    pub(crate) fn snapshot_single_source(
        &mut self,
        handle: u64,
    ) -> Option<PublishedSourceSnapshot> {
        let frames = self.frames;
        let source = self.sources.get_mut(&handle)?;
        let store = self.clip_store.read().unwrap_or_else(|e| e.into_inner());
        let snap = Self::build_source_snapshot(frames, handle, source, &store.clips);
        source.state_may_have_changed = false;
        source.last_published = Some(snap);
        Some(snap)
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

    pub(super) fn prepare_source(&mut self, handle: u64) {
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
        source.state_may_have_changed = true;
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
        source.state_may_have_changed = true;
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

    pub(super) fn source_state_with_clips(
        &self,
        source: &Source,
        clips: &HashMap<u64, Clip>,
    ) -> AudioSourceState {
        Self::source_state_from_parts(self.frames, source, clips)
    }

    pub(super) fn source_state_from_parts(
        frames: u64,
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
            } else if frames < main.start_at {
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
}
