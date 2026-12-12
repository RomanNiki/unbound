//! Where a source is heard: Unity's distance rolloff, 2D/3D panning, spatial blend and doppler,
//! reduced to a gain matrix from the clip's (left, right) to the output's (left, right).
use crate::Vector3;

/// FMOD's (and so Unity's) speed of sound, m/s.
pub const SPEED_OF_SOUND: f32 = 340.0;

/// `AudioRolloffMode`.
pub const LOGARITHMIC: i32 = 0;
pub const LINEAR: i32 = 1;
pub const CUSTOM: i32 = 2;

/// Distance attenuation. Logarithmic is FMOD's inverse model,
/// `min / (min + rolloff_scale * (d - min))`; linear falls from 1 at `min` to 0 at `max`; custom
/// samples `curve` over [0, max] (the curve's x axis is distance / maxDistance). Beyond
/// `max` the sound keeps its level at `max`.
pub fn attenuation(
    mode: i32,
    distance: f32,
    min: f32,
    max: f32,
    rolloff_scale: f32,
    curve: Option<&[f32]>,
) -> f32 {
    let min = min.max(0.0);
    let max = max.max(min);
    match mode {
        LINEAR => {
            if distance <= min {
                1.0
            } else if distance >= max || max <= min {
                0.0
            } else {
                (max - distance) / (max - min)
            }
        }
        CUSTOM => match curve {
            Some(table) if !table.is_empty() => {
                let x = if max > 0.0 { distance / max } else { 1.0 };
                sample_table(table, x).max(0.0)
            }
            _ => 1.0,
        },
        _ => {
            let d = distance.min(max);
            if d <= min {
                1.0
            } else {
                min / (min + rolloff_scale.max(0.0) * (d - min))
            }
        }
    }
}

/// A curve sampled at `table.len()` evenly spaced points over [0, 1], read with linear
/// interpolation; `x` is clamped.
pub fn sample_table(table: &[f32], x: f32) -> f32 {
    match table.len() {
        0 => 0.0,
        1 => table[0],
        n => {
            let t = x.clamp(0.0, 1.0) * (n - 1) as f32;
            let i = (t.floor() as usize).min(n - 2);
            let f = t - i as f32;
            table[i] * (1.0 - f) + table[i + 1] * f
        }
    }
}

/// `panStereo` (2D): a balance control: the far side fades out, the near one stays at 1.
pub fn balance(pan: f32) -> [f32; 2] {
    let pan = pan.clamp(-1.0, 1.0);
    [(1.0 - pan).min(1.0), (1.0 + pan).min(1.0)]
}

/// 3D panning by `pan` (-1 left, 1 right): constant at 1 in the centre, the far side fading
/// with the square root of the balance (closer to constant power than a plain balance).
pub fn pan_3d(pan: f32) -> [f32; 2] {
    let [l, r] = balance(pan);
    [l.sqrt(), r.sqrt()]
}

pub fn sub(a: Vector3, b: Vector3) -> Vector3 {
    Vector3 {
        x: a.x - b.x,
        y: a.y - b.y,
        z: a.z - b.z,
    }
}

pub fn dot(a: Vector3, b: Vector3) -> f32 {
    a.x * b.x + a.y * b.y + a.z * b.z
}

pub fn cross(a: Vector3, b: Vector3) -> Vector3 {
    Vector3 {
        x: a.y * b.z - a.z * b.y,
        y: a.z * b.x - a.x * b.z,
        z: a.x * b.y - a.y * b.x,
    }
}

pub fn length(a: Vector3) -> f32 {
    dot(a, a).sqrt()
}

/// The listener's pose.
#[derive(Debug, Clone, Copy)]
pub struct Listener {
    pub position: Vector3,
    pub forward: Vector3,
    pub up: Vector3,
    pub velocity: Vector3,
}

impl Default for Listener {
    fn default() -> Self {
        Self {
            position: Vector3::default(),
            forward: Vector3 {
                x: 0.0,
                y: 0.0,
                z: 1.0,
            },
            up: Vector3 {
                x: 0.0,
                y: 1.0,
                z: 0.0,
            },
            velocity: Vector3::default(),
        }
    }
}

/// The doppler pitch factor of a source moving at `source_velocity` heard by a listener moving at
/// `listener_velocity`; `direction` points from the listener to the source (normalized). `scale` is
/// the source's dopplerLevel times the project's Doppler Factor.
pub fn doppler(
    direction: Vector3,
    source_velocity: Vector3,
    listener_velocity: Vector3,
    scale: f32,
) -> f32 {
    if scale <= 0.0 {
        return 1.0;
    }
    let away = (dot(source_velocity, direction) * scale)
        .clamp(-0.95 * SPEED_OF_SOUND, 10.0 * SPEED_OF_SOUND);
    let towards = (dot(listener_velocity, direction) * scale)
        .clamp(-0.95 * SPEED_OF_SOUND, 10.0 * SPEED_OF_SOUND);
    ((SPEED_OF_SOUND + towards) / (SPEED_OF_SOUND + away)).clamp(0.05, 20.0)
}

/// Relative radial speed is projected before normalization. This evaluation order preserves
/// the measured source phase over many buffers (tests/projects/audiodistortion).
fn measured_doppler(offset: Vector3, velocity: Vector3, distance: f32, scale: f32) -> f32 {
    const MINIMUM_PITCH: f32 = 1e-6;
    let radial_speed = dot(offset, velocity) / distance;
    ((SPEED_OF_SOUND - scale * radial_speed) / SPEED_OF_SOUND).max(MINIMUM_PITCH)
}

/// Inputs of [`spatialize`] (an AudioSource's 3D settings).
#[derive(Debug, Clone, Copy)]
pub struct SourceSpatial<'a> {
    pub position: Vector3,
    pub velocity: Vector3,
    /// Distance and Doppler can sample a newer listener position than panning.
    pub doppler_listener_position: Option<Vector3>,
    pub pan_stereo: f32,
    pub spatial_blend: f32,
    pub spread: f32,
    pub doppler_level: f32,
    pub min_distance: f32,
    pub max_distance: f32,
    pub rolloff_mode: i32,
    pub rolloff_curve: Option<&'a [f32]>,
    pub spatial_blend_curve: Option<&'a [f32]>,
    /// Normalized: 1 = 360 degrees.
    pub spread_curve: Option<&'a [f32]>,
}

/// How a source is heard: `matrix` maps the clip's (left, right) to the output's (left, right) as
/// `[ll, lr, rl, rr]` (out_left = ll·l + lr·r, out_right = rl·l + rr·r); `pitch` is the doppler
/// factor; `audibility` the gain at the listener (for voice priority).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Spatialized {
    pub matrix: [f32; 4],
    /// A mono clip has one input channel, including when spread creates two directions.
    pub mono_matrix: Option<[f32; 4]>,
    /// The gains into a mono output (`AudioSpeakerMode.Mono`), see [`MonoGains`].
    pub mono_output: MonoGains,
    /// The gains into a layout wider than stereo, when one was asked for (see [`surround`]).
    pub surround: Option<SurroundGains>,
    /// What [`input_levels_3d`] needs to pan each input of a multichannel clip.
    pub panning: Panning,
    pub pitch: f32,
    pub audibility: f32,
    /// Listener-to-source distance and unblended curve attenuation (for spatializer callbacks).
    pub distance: f32,
    pub raw_attenuation: f32,
}

/// The 3D state shared by every input of a source: its listener-space direction (lateral and
/// forward components of the unit offset, clamped; `None` at the listener), the spread in
/// degrees, the spatial blend and the blended distance attenuation.
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct Panning {
    pub direction: Option<(f32, f32)>,
    pub spread: f32,
    pub blend: f32,
    pub volume: f32,
}

impl Panning {
    pub(crate) const FLAT: Self = Self {
        direction: None,
        spread: 0.0,
        blend: 0.0,
        volume: 1.0,
    };
}

/// Gains into a mono output, Unity 6000.0.71f1 (tests/projects/audiopitch `context_mono_*`,
/// SIX_SPATIAL.md). The 2D part mixes the panned speaker levels down to the one speaker: a
/// stereo clip's channels at [`STEREO_TO_MONO`] times their pan gain, a mono clip at the length
/// of its two pan gains (pan-independent). The 3D part puts every direction on that speaker at
/// unity; a source at the listener reaches it at `sqrt(2)`. Spatial blend mixes the speaker
/// levels of both parts; attenuation blends apart. A spatial mono clip with spread is heard as
/// two directions and so mixes like a stereo clip's two channels averaged; without spread it
/// takes the speaker levels of every layout speaker, which at the listener are all `sqrt(2)`.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct MonoGains {
    /// A stereo clip's left and right channel.
    pub stereo: [f32; 2],
    /// A mono clip.
    pub mono: f32,
}

/// The level of each channel of a stereo signal mixed down to a mono speaker: exactly this
/// constant, not 1/sqrt(2) (Unity 6000.0.71f1, tests/projects/audiopitch `context_mono_plain`).
pub const STEREO_TO_MONO: f32 = 0.707;

/// The level a source at the listener's position gives each of a layout's speakers, times the
/// speaker count: `sqrt(2) / count` each, the single Mono speaker included (tests/projects/
/// audiopitch SIX_SPATIAL.md and `context_*_3d_*`).
const AT_LISTENER: f32 = std::f32::consts::SQRT_2;

/// A mono clip at the listener in Mono output: the summed downmix weight of the squared levels
/// of the speakers beyond the front pair (centre, surround and side), each at [`AT_LISTENER`].
/// Measured as a sum (`_centre_monoclip`, full and half blend); its split between the speakers
/// is not.
const MONO_DOWNMIX_BEYOND_FRONT: f32 = 1.5;

impl MonoGains {
    /// `pan`: `panStereo`; `panning`: the source's blend, attenuation, direction and spread;
    /// `measured`: the release's spatial profile (the listener position and spread rules).
    pub(crate) fn new(pan: f32, panning: &Panning, measured: bool) -> Self {
        let Panning { blend, volume, .. } = *panning;
        let flat = 1.0 - blend;
        let [l2, r2] = balance(pan);
        let pan = pan.clamp(-1.0, 1.0);
        let centre = measured && panning.direction.is_none_or(|(x, z)| x == 0.0 && z == 0.0);
        let three_d = if centre { AT_LISTENER } else { 1.0 };
        let mono = if measured && panning.spread > 0.0 {
            // Two spread directions, mixed like a stereo clip's channels, then averaged.
            flat * (STEREO_TO_MONO * ((l2 + r2) * 0.5)) + blend * three_d
        } else {
            // The 3D level lands on the first speaker level whatever the pan or direction, so
            // a panned mono clip mixes down asymmetrically (`context_mono_3d_half_right`). At
            // the listener every speaker but LFE takes it.
            let left = flat * ((1.0 - pan) * 0.5).sqrt() + blend * three_d;
            let right =
                flat * ((1.0 + pan) * 0.5).sqrt() + if centre { blend * three_d } else { 0.0 };
            let others = if centre {
                let level = blend * three_d;
                MONO_DOWNMIX_BEYOND_FRONT * level * level
            } else {
                0.0
            };
            (left * left + right * right + others).sqrt()
        };
        Self {
            stereo: [
                (flat * (STEREO_TO_MONO * l2) + blend * three_d) * volume,
                (flat * (STEREO_TO_MONO * r2) + blend * three_d) * volume,
            ],
            mono: mono * volume,
        }
    }
}

impl Default for Spatialized {
    fn default() -> Self {
        Self {
            matrix: [1.0, 0.0, 0.0, 1.0],
            mono_matrix: None,
            mono_output: MonoGains::new(0.0, &Panning::FLAT, false),
            surround: None,
            panning: Panning::FLAT,
            pitch: 1.0,
            audibility: 1.0,
            distance: 0.0,
            raw_attenuation: 1.0,
        }
    }
}

/// The 2D part (`panStereo`) and the 3D part (distance rolloff, direction, spread, doppler) mixed
/// by the spatial blend. In 3D a stereo clip is heard as one point (its channels averaged).
pub fn spatialize(
    s: &SourceSpatial,
    listener: &Listener,
    rolloff_scale: f32,
    doppler_factor: f32,
) -> Spatialized {
    spatialize_impl(s, listener, rolloff_scale, doppler_factor, false, None)
}

/// Stereo output matrix measured by tests/projects/audiodistortion on 6000.0.71f1.
pub fn spatialize_measured(
    s: &SourceSpatial,
    listener: &Listener,
    rolloff_scale: f32,
    doppler_factor: f32,
) -> Spatialized {
    spatialize_impl(s, listener, rolloff_scale, doppler_factor, true, None)
}

/// [`spatialize`] or [`spatialize_measured`] with the gains into a surround `layout` as well.
pub fn spatialize_in(
    s: &SourceSpatial,
    listener: &Listener,
    rolloff_scale: f32,
    doppler_factor: f32,
    measured: bool,
    layout: Option<&SpeakerLayout>,
) -> Spatialized {
    spatialize_impl(s, listener, rolloff_scale, doppler_factor, measured, layout)
}

fn spatialize_impl(
    s: &SourceSpatial,
    listener: &Listener,
    rolloff_scale: f32,
    doppler_factor: f32,
    measured: bool,
    layout: Option<&SpeakerLayout>,
) -> Spatialized {
    let offset = sub(s.position, listener.position);
    let pan_distance = length(offset);
    let motion_offset = if measured {
        s.doppler_listener_position
            .map_or(offset, |position| sub(s.position, position))
    } else {
        offset
    };
    let distance = length(motion_offset);
    let normalized = if s.max_distance > 0.0 {
        distance / s.max_distance
    } else {
        1.0
    };
    let blend = match s.spatial_blend_curve {
        Some(table) if !table.is_empty() => sample_table(table, normalized),
        _ => s.spatial_blend,
    }
    .clamp(0.0, 1.0);
    let [l2, r2] = balance(s.pan_stereo);
    let spread = match s.spread_curve {
        Some(table) if !table.is_empty() => sample_table(table, normalized) * 360.0,
        _ => s.spread,
    };
    let gain = attenuation(
        s.rolloff_mode,
        distance,
        s.min_distance,
        if measured && s.rolloff_mode == LOGARITHMIC {
            f32::MAX
        } else {
            s.max_distance
        },
        rolloff_scale,
        s.rolloff_curve,
    );
    // On the measured release a mono clip with spread is heard as two inputs, in 2D as well.
    let doubled = measured && spread > 0.0;
    if blend <= 0.0 {
        let panning = Panning {
            spread,
            ..Panning::FLAT
        };
        let [mono_left, mono_right, _] = mono_two_d(s.pan_stereo, doubled);
        return Spatialized {
            matrix: [l2, 0.0, 0.0, r2],
            mono_output: MonoGains::new(s.pan_stereo, &panning, measured),
            surround: layout.map(|layout| surround(layout, s.pan_stereo, &panning, doubled)),
            panning,
            mono_matrix: measured.then_some([mono_left, 0.0, 0.0, mono_right]),
            pitch: 1.0,
            audibility: 1.0,
            distance,
            raw_attenuation: gain,
        };
    }
    let (pan, direction) = if pan_distance > 1e-5 {
        let direction = Vector3 {
            x: offset.x / pan_distance,
            y: offset.y / pan_distance,
            z: offset.z / pan_distance,
        };
        let right = cross(listener.up, listener.forward);
        let right_length = length(right);
        let pan = if right_length > 1e-6 {
            dot(direction, right) / right_length
        } else {
            0.0
        };
        (pan, Some(direction))
    } else {
        (0.0, None)
    };
    let flat = 1.0 - blend;
    let pitch = if measured {
        let doppler_offset = motion_offset;
        let doppler_distance = distance;
        let factor = if doppler_distance > 1e-5 {
            measured_doppler(
                doppler_offset,
                sub(s.velocity, listener.velocity),
                doppler_distance,
                s.doppler_level * doppler_factor,
            )
        } else {
            1.0
        };
        factor * blend + flat
    } else {
        match direction {
            Some(direction) => {
                let factor = doppler(
                    direction,
                    s.velocity,
                    listener.velocity,
                    s.doppler_level * doppler_factor,
                );
                1.0 + (factor - 1.0) * blend
            }
            None => 1.0,
        }
    };
    // The forward component of the unit offset in listener space.
    let forward_length = length(listener.forward);
    let forward = direction.map_or(0.0, |d| {
        if forward_length > 1e-6 {
            dot(d, listener.forward) / forward_length
        } else {
            0.0
        }
    });
    let matrix;
    let mono_matrix;
    if measured {
        // Two virtual input directions are rotated by half the spread in listener space.
        let [left, right] = STEREO_INPUT_TURNS
            .map(|turn| pan_measured(turn_by_spread((pan, forward), turn, spread).0));
        // Distance attenuation interpolates independently from channel mapping.
        let volume = flat + blend * gain;
        matrix = [
            (flat * l2 + blend * left[0]) * volume,
            blend * right[0] * volume,
            blend * left[1] * volume,
            (flat * r2 + blend * right[1]) * volume,
        ];
        let [mono_left, mono_right, _] = mono_two_d(s.pan_stereo, doubled);
        let mono = [mono_left, mono_right];
        mono_matrix = Some([
            (flat * mono[0] + blend * (left[0] + right[0]) * 0.5) * volume,
            0.0,
            0.0,
            (flat * mono[1] + blend * (left[1] + right[1]) * 0.5) * volume,
        ]);
    } else {
        let pan = pan * (spread.clamp(0.0, 360.0).to_radians() * 0.5).cos();
        let [l3, r3] = pan_3d(pan);
        let (l3, r3) = (l3 * gain * 0.5, r3 * gain * 0.5);
        matrix = [
            flat * l2 + blend * l3,
            blend * l3,
            blend * r3,
            flat * r2 + blend * r3,
        ];
        mono_matrix = None;
    }
    let volume = flat + blend * gain;
    // Listener-space direction: lateral and forward components of the unit offset, as clamped.
    let surround_direction = direction.map(|_| (pan.clamp(-1.0, 1.0), forward.clamp(-1.0, 1.0)));
    let panning = Panning {
        direction: surround_direction,
        spread,
        blend,
        volume,
    };
    Spatialized {
        matrix,
        mono_matrix,
        mono_output: MonoGains::new(s.pan_stereo, &panning, measured),
        surround: layout.map(|layout| surround(layout, s.pan_stereo, &panning, doubled)),
        panning,
        pitch,
        audibility: volume,
        distance,
        raw_attenuation: gain,
    }
}

/// Gain entries per output channel and clip channel: `[output * 2 + input]` for up to eight
/// output channels (the first four are the stereo `matrix`).
pub const MATRIX_ENTRIES: usize = 16;

/// The gains of a source into a layout wider than stereo: a stereo clip's (`stereo`) and a mono
/// clip's (`mono`, input 0) entry per output channel, both `[output * 2 + input]`.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct SurroundGains {
    pub stereo: [f32; MATRIX_ENTRIES],
    pub mono: [f32; MATRIX_ENTRIES],
}

/// A speaker of a surround layout: its output channel and its direction in listener space
/// (`x` right, `z` forward), normalized, with its position around the listener (see
/// [`pseudo_angle`]).
#[derive(Debug, Clone, Copy)]
struct Speaker {
    channel: usize,
    x: f32,
    z: f32,
    angle: f64,
}

/// The speakers of quad, 5.0, 5.1 and 7.1 output in Unity 6000.0.71f1 (tests/projects/audiopitch
/// `context_*_3d_*`), sorted around the listener; the LFE channel takes no direction.
#[derive(Debug, Clone, Copy)]
pub struct SpeakerLayout {
    speakers: [Speaker; 7],
    count: usize,
    lfe: Option<usize>,
}

impl SpeakerLayout {
    pub fn lfe_channel(&self) -> Option<usize> {
        self.lfe
    }

    /// The layout of `channels` output channels (4: quad, 5: 5.0, 6: 5.1, 8: 7.1).
    pub fn of(channels: usize) -> Option<Self> {
        // (output channel, x, z) as placed for each layout.
        const QUAD: [(usize, f32, f32); 4] = [
            (0, -1.0, 1.0),
            (1, 1.0, 1.0),
            (2, -1.0, -1.0),
            (3, 1.0, -1.0),
        ];
        const SURROUND: [(usize, f32, f32); 5] = [
            (0, -1.0, 1.0),
            (1, 1.0, 1.0),
            (2, 0.0, 1.0),
            (3, -1.0, -1.0),
            (4, 1.0, -1.0),
        ];
        const FIVE_ONE: [(usize, f32, f32); 5] = [
            (0, -1.0, 1.0),
            (1, 1.0, 1.0),
            (2, 0.0, 1.0),
            (4, -1.0, -1.0),
            (5, 1.0, -1.0),
        ];
        const SEVEN_ONE: [(usize, f32, f32); 7] = [
            (0, -0.5, 0.866),
            (1, 0.5, 0.866),
            (2, 0.0, 1.0),
            (4, -0.707, -0.707),
            (5, 0.707, -0.707),
            (6, -1.0, 0.0),
            (7, 1.0, 0.0),
        ];
        let (placed, lfe): (&[(usize, f32, f32)], _) = match channels {
            4 => (&QUAD, None),
            5 => (&SURROUND, None),
            6 => (&FIVE_ONE, Some(3)),
            8 => (&SEVEN_ONE, Some(3)),
            _ => return None,
        };
        let mut speakers = [Speaker {
            channel: 0,
            x: 0.0,
            z: 0.0,
            angle: 0.0,
        }; 7];
        for (speaker, &(channel, x, z)) in speakers.iter_mut().zip(placed) {
            let length = (x * x + z * z).sqrt();
            let (x, z) = (x / length, z / length);
            *speaker = Speaker {
                channel,
                x,
                z,
                angle: pseudo_angle(x, z) as f64,
            };
        }
        speakers[..placed.len()].sort_by(|a, b| a.angle.total_cmp(&b.angle));
        Some(Self {
            speakers,
            count: placed.len(),
            lfe,
        })
    }

    /// Unit levels of one direction: between the two speakers whose positions enclose it,
    /// power-normalized vector-base gains. A direction at the listener reaches every speaker at
    /// `sqrt(2) / count`.
    fn pan(&self, x: f32, z: f32, levels: &mut [f32; 8]) {
        let speakers = &self.speakers[..self.count];
        if x == 0.0 && z == 0.0 {
            let level = AT_LISTENER / self.count as f32;
            for speaker in speakers {
                levels[speaker.channel] += level;
            }
            return;
        }
        let angle = pseudo_angle(x, z) as f64;
        for (index, a) in speakers.iter().enumerate() {
            let b = &speakers[(index + 1) % speakers.len()];
            let end = if b.angle <= a.angle {
                b.angle + PSEUDO_TURN
            } else {
                b.angle
            };
            let at = if angle < a.angle {
                angle + PSEUDO_TURN
            } else {
                angle
            };
            if a.angle <= at && at < end {
                let to_a = b.z * x - b.x * z;
                let to_b = z * a.x - x * a.z;
                let sign = if a.x * b.z - b.x * a.z > 0.0 {
                    1.0
                } else {
                    -1.0
                };
                let scale = sign / (to_b * to_b + to_a * to_a).sqrt();
                levels[a.channel] += to_a * scale;
                levels[b.channel] += to_b * scale;
                return;
            }
        }
    }
}

/// One full turn of [`pseudo_angle`].
const PSEUDO_TURN: f64 = 8.0;

/// A position around the listener in `[0, 8)` from the direction `(x, z)`: 0 at front-left
/// (-1, 1), 2 at front-right, 4 at back-right, 6 at back-left, linear in the ratio of the
/// components along each side of that square.
fn pseudo_angle(x: f32, z: f32) -> f32 {
    if x == 0.0 && z == 0.0 {
        return 0.0;
    }
    if x.abs() <= z.abs() {
        let along = x / z.abs() + 1.0;
        if z < 0.0 { 6.0 - along } else { along }
    } else {
        let along = 3.0 - z / x.abs();
        if x < 0.0 { 10.0 - along } else { along }
    }
}

/// Gains into a surround layout (Unity 6000.0.71f1, tests/projects/audiopitch `context_*_3d_*`).
/// The 2D part puts a stereo clip's channels on the front pair at their balance gains and a mono
/// clip as [`mono_two_d`] gives. The 3D part pans each clip channel's direction (rotated by half
/// the spread either way) across the speakers and puts it on LFE at unity; a mono clip averages
/// its two spread directions. Spatial blend mixes the speaker levels of both parts; attenuation
/// blends apart. `doubled`: see [`mono_two_d`].
pub fn surround(
    layout: &SpeakerLayout,
    pan_stereo: f32,
    panning: &Panning,
    doubled: bool,
) -> SurroundGains {
    let Panning { blend, volume, .. } = *panning;
    let flat = 1.0 - blend;
    let [l2, r2] = balance(pan_stereo);
    let [mono_left, mono_right, mono_lfe] = mono_two_d(pan_stereo, doubled);
    // Unit 3D levels of the two clip channels' directions.
    let mut levels = [[0.0f32; 8]; 2];
    if blend > 0.0 {
        let direction = panning.direction.unwrap_or((0.0, 0.0));
        for (channel, turn) in STEREO_INPUT_TURNS.into_iter().enumerate() {
            let (x, z) = turn_by_spread(direction, turn, panning.spread);
            layout.pan(x, z, &mut levels[channel]);
        }
    }
    let mut gains = SurroundGains {
        stereo: [0.0; MATRIX_ENTRIES],
        mono: [0.0; MATRIX_ENTRIES],
    };
    for output in 0..8 {
        let lfe = layout.lfe == Some(output);
        let three_d = |channel: usize| if lfe { 1.0 } else { levels[channel][output] };
        let front = |values: [f32; 2]| match output {
            0 => values[0],
            1 => values[1],
            _ => 0.0,
        };
        // Stereo clips: channel `input` reaches only its own front speaker in 2D.
        for input in 0..2 {
            let two_d = if output == input {
                [l2, r2][input]
            } else {
                0.0
            };
            gains.stereo[output * 2 + input] = (flat * two_d + blend * three_d(input)) * volume;
        }
        let two_d = if lfe {
            mono_lfe
        } else {
            front([mono_left, mono_right])
        };
        let spread_average = if lfe {
            1.0
        } else {
            (levels[0][output] + levels[1][output]) * 0.5
        };
        gains.mono[output * 2] = (flat * two_d + blend * spread_average) * volume;
    }
    gains
}

/// A mono clip's 2D gains on the front pair and on LFE (in layouts that have it): the pan's
/// `sqrt((1 -/+ pan) / 2)` and unity LFE. `doubled`, a mono clip with spread on the measured
/// release, is heard as two inputs like a stereo clip's, averaged: half the balance gains, no
/// LFE (Unity 6000.0.71f1, tests/projects/audiopitch SIX_SPATIAL.md `*_monoclip_spread*`).
fn mono_two_d(pan_stereo: f32, doubled: bool) -> [f32; 3] {
    if doubled {
        let [left, right] = balance(pan_stereo);
        [left * 0.5, right * 0.5, 0.0]
    } else {
        let pan = pan_stereo.clamp(-1.0, 1.0);
        [((1.0 - pan) * 0.5).sqrt(), ((1.0 + pan) * 0.5).sqrt(), 1.0]
    }
}

/// The share of half the spread by which each input of a clip turns away from the source's
/// direction, positive towards the listener's left: the two inputs of a stereo clip turn by
/// half the spread either way (tests/projects/audiopitch `context_*_3d_stereo`, `_spread`).
pub const STEREO_INPUT_TURNS: [f32; 2] = [1.0, -1.0];

/// The same for a six-channel clip: the front pair turns by a quarter of the spread either
/// way, centre and LFE keep the source's direction and the rear pair turns by half the spread
/// (Unity 6000.0.71f1, tests/projects/audiopitch SIX_SPATIAL.md).
pub const SIX_INPUT_TURNS: [f32; 6] = [0.5, -0.5, 0.0, 0.0, 1.0, -1.0];

/// The turns of each input of a clip of `width` channels (see [`SIX_INPUT_TURNS`]): measured
/// shares for four, six and eight inputs, otherwise evenly from +1 (first input) to -1 (last).
/// Unity 6000.0.71f1, tests/projects/audiopitch SIX_SPATIAL.md and INPUT_CONTEXTS.md.
pub fn input_turns(width: usize) -> [f32; 8] {
    let mut turns = [0.0; 8];
    match width {
        4 => turns[..4].copy_from_slice(&FOUR_INPUT_TURNS),
        6 => turns[..6].copy_from_slice(&SIX_INPUT_TURNS),
        8 => turns.copy_from_slice(&EIGHT_INPUT_TURNS),
        2..=8 => {
            let last = (width - 1) as f32;
            for (input, turn) in turns[..width].iter_mut().enumerate() {
                *turn = 1.0 - (2 * input) as f32 / last;
            }
        }
        _ => {}
    }
    turns
}

/// Four inputs: the front pair turns by half the spread either way, the rear pair not at all.
const FOUR_INPUT_TURNS: [f32; 4] = [1.0, -1.0, 0.0, 0.0];

/// Eight inputs: the front pair turns by a third (0.333) of half the spread, centre and LFE
/// not at all, the rear pair by all of it and the side pair by two thirds (0.667).
const EIGHT_INPUT_TURNS: [f32; 8] = [0.333, -0.333, 0.0, 0.0, 1.0, -1.0, 0.667, -0.667];

/// `direction` (lateral, forward) turned by `turn` times half of `spread` degrees.
fn turn_by_spread((x, z): (f32, f32), turn: f32, spread: f32) -> (f32, f32) {
    let angle = spread.clamp(0.0, 360.0).to_radians() * 0.5 * turn;
    let (sin, cos) = angle.sin_cos();
    (x * cos - z * sin, x * sin + z * cos)
}

/// The output speakers 3D panning distributes an input over.
#[derive(Debug, Clone, Copy)]
pub enum Speakers<'a> {
    Mono,
    Stereo,
    Surround(&'a SpeakerLayout),
}

/// The unit 3D speaker levels (`[output]`) of one clip input that turns by `turn` (see
/// [`SIX_INPUT_TURNS`]) from the direction of `panning`. A direction at the listener reaches
/// each of `count` speakers at `sqrt(2) / count`, the single Mono speaker included; any other
/// direction reaches the Mono speaker at unity. Stereo pans the turned lateral component at
/// constant power; wider layouts pan between the enclosing speakers and put every input on LFE
/// at unity. Unity 6000.0.71f1, tests/projects/audiopitch SIX_SPATIAL.md.
pub fn input_levels_3d(speakers: Speakers<'_>, panning: &Panning, turn: f32, out: &mut [f32; 8]) {
    *out = [0.0; 8];
    let (x, z) = turn_by_spread(
        panning.direction.unwrap_or((0.0, 0.0)),
        turn,
        panning.spread,
    );
    match speakers {
        Speakers::Mono => {
            out[0] = if x == 0.0 && z == 0.0 {
                AT_LISTENER
            } else {
                1.0
            };
        }
        Speakers::Stereo => {
            let [left, right] = pan_measured(x);
            out[0] = left;
            out[1] = right;
        }
        Speakers::Surround(layout) => {
            layout.pan(x, z, out);
            if let Some(lfe) = layout.lfe {
                out[lfe] = 1.0;
            }
        }
    }
}

/// Constant-power stereo gains with the difference between gains equal to lateral direction.
fn pan_measured(pan: f32) -> [f32; 2] {
    let pan = pan.clamp(-1.0, 1.0);
    let sum = (2.0 - pan * pan).sqrt();
    [(sum - pan) * 0.5, (sum + pan) * 0.5]
}

#[cfg(test)]
mod tests {
    use super::*;

    fn v(x: f32, y: f32, z: f32) -> Vector3 {
        Vector3 { x, y, z }
    }

    fn close(a: f32, b: f32) -> bool {
        (a - b).abs() < 1e-4
    }

    #[test]
    fn logarithmic_rolloff_is_inverse_distance_clamped_at_max() {
        assert_eq!(attenuation(LOGARITHMIC, 0.5, 1.0, 500.0, 1.0, None), 1.0);
        assert!(close(
            attenuation(LOGARITHMIC, 2.0, 1.0, 500.0, 1.0, None),
            0.5
        ));
        assert!(close(
            attenuation(LOGARITHMIC, 11.0, 1.0, 500.0, 1.0, None),
            1.0 / 11.0
        ));
        // Rolloff scale 2 halves faster.
        assert!(close(
            attenuation(LOGARITHMIC, 2.0, 1.0, 500.0, 2.0, None),
            1.0 / 3.0
        ));
        // Past max distance the level stays.
        let at_max = attenuation(LOGARITHMIC, 10.0, 1.0, 10.0, 1.0, None);
        assert!(close(
            attenuation(LOGARITHMIC, 50.0, 1.0, 10.0, 1.0, None),
            at_max
        ));
    }

    #[test]
    fn linear_rolloff_reaches_zero_at_max() {
        assert_eq!(attenuation(LINEAR, 1.0, 1.0, 11.0, 1.0, None), 1.0);
        assert!(close(attenuation(LINEAR, 6.0, 1.0, 11.0, 1.0, None), 0.5));
        assert_eq!(attenuation(LINEAR, 11.0, 1.0, 11.0, 1.0, None), 0.0);
        assert_eq!(attenuation(LINEAR, 20.0, 1.0, 11.0, 1.0, None), 0.0);
    }

    #[test]
    fn custom_rolloff_samples_the_curve_over_max_distance() {
        let curve = [1.0, 0.5, 0.0];
        assert!(close(
            attenuation(CUSTOM, 0.0, 1.0, 10.0, 1.0, Some(&curve)),
            1.0
        ));
        assert!(close(
            attenuation(CUSTOM, 5.0, 1.0, 10.0, 1.0, Some(&curve)),
            0.5
        ));
        assert!(close(
            attenuation(CUSTOM, 7.5, 1.0, 10.0, 1.0, Some(&curve)),
            0.25
        ));
        assert!(close(
            attenuation(CUSTOM, 30.0, 1.0, 10.0, 1.0, Some(&curve)),
            0.0
        ));
    }

    fn source(position: Vector3, blend: f32) -> SourceSpatial<'static> {
        SourceSpatial {
            position,
            velocity: Vector3::default(),
            doppler_listener_position: None,
            pan_stereo: 0.0,
            spatial_blend: blend,
            spread: 0.0,
            doppler_level: 1.0,
            min_distance: 1.0,
            max_distance: 500.0,
            rolloff_mode: LOGARITHMIC,
            rolloff_curve: None,
            spatial_blend_curve: None,
            spread_curve: None,
        }
    }

    #[test]
    fn measured_doppler_pose_is_independent_of_panning_and_handles_coincidence() {
        let mut s = source(v(6.0, 0.0, 8.0), 1.0);
        s.velocity = v(0.0, 0.0, -20.0);
        let listener = Listener::default();
        let before = spatialize_measured(&s, &listener, 1.0, 1.0);
        s.doppler_listener_position = Some(v(0.0, 0.0, 1.0));
        let after = spatialize_measured(&s, &listener, 1.0, 1.0);
        assert!(close(
            after.matrix[0] / after.matrix[3],
            before.matrix[0] / before.matrix[3]
        ));
        assert!(close(after.audibility, 1.0 / 85.0_f32.sqrt()));
        assert_ne!(after.audibility, before.audibility);
        assert_ne!(after.pitch, before.pitch);
        s.doppler_listener_position = Some(s.position);
        assert_eq!(spatialize_measured(&s, &listener, 1.0, 1.0).pitch, 1.0);
    }

    #[test]
    fn two_d_ignores_distance_and_pans_by_balance() {
        let mut s = source(v(100.0, 0.0, 0.0), 0.0);
        let out = spatialize(&s, &Listener::default(), 1.0, 1.0);
        assert_eq!(out.matrix, [1.0, 0.0, 0.0, 1.0]);
        s.pan_stereo = 0.5;
        let out = spatialize(&s, &Listener::default(), 1.0, 1.0);
        assert_eq!(out.matrix, [0.5, 0.0, 0.0, 1.0]);
    }

    #[test]
    fn three_d_pans_to_the_side_the_source_is_on() {
        // Unity is left-handed: +x is to the right of a listener looking down +z.
        let right = spatialize(
            &source(v(2.0, 0.0, 0.0), 1.0),
            &Listener::default(),
            1.0,
            1.0,
        );
        let left_gain = right.matrix[0] + right.matrix[1];
        let right_gain = right.matrix[2] + right.matrix[3];
        assert!(close(right_gain, 0.5), "{right:?}");
        assert!(close(left_gain, 0.0));
        let ahead = spatialize(
            &source(v(0.0, 0.0, 2.0), 1.0),
            &Listener::default(),
            1.0,
            1.0,
        );
        assert!(close(ahead.matrix[0] + ahead.matrix[1], 0.5));
        assert!(close(ahead.matrix[2] + ahead.matrix[3], 0.5));
        // Spread 180: no direction any more.
        let mut wide = source(v(2.0, 0.0, 0.0), 1.0);
        wide.spread = 180.0;
        let wide = spatialize(&wide, &Listener::default(), 1.0, 1.0);
        assert!(close(wide.matrix[0] + wide.matrix[1], 0.5));
    }

    #[test]
    fn spatial_blend_mixes_2d_and_3d() {
        let out = spatialize(
            &source(v(0.0, 0.0, 3.0), 0.5),
            &Listener::default(),
            1.0,
            1.0,
        );
        // 0.5 * 1 (2D) + 0.5 * (1/3) (3D at 3 m).
        assert!(
            close(out.matrix[0] + out.matrix[1], 0.5 + 0.5 / 3.0),
            "{out:?}"
        );
    }

    #[test]
    fn doppler_raises_the_pitch_of_an_approaching_source() {
        let mut s = source(v(0.0, 0.0, 10.0), 1.0);
        s.velocity = v(0.0, 0.0, -34.0);
        let out = spatialize(&s, &Listener::default(), 1.0, 1.0);
        assert!(close(out.pitch, 340.0 / 306.0), "{}", out.pitch);
        s.doppler_level = 0.0;
        assert_eq!(spatialize(&s, &Listener::default(), 1.0, 1.0).pitch, 1.0);
        // A listener moving towards the source.
        let listener = Listener {
            velocity: v(0.0, 0.0, 34.0),
            ..Listener::default()
        };
        let still = source(v(0.0, 0.0, 10.0), 1.0);
        assert!(close(
            spatialize(&still, &listener, 1.0, 1.0).pitch,
            374.0 / 340.0
        ));
    }

    #[test]
    fn measured_stereo_matrix_preserves_channel_energy_and_mono_level() {
        let mut s = source(v(3.0, 0.0, 4.0), 1.0);
        s.rolloff_mode = LINEAR;
        s.max_distance = 20.0;
        let listener = Listener::default();
        let output = spatialize_measured(&s, &listener, 1.0, 1.0);
        assert_eq!(
            output.matrix,
            [0.2686677, 0.2686677, 0.74235195, 0.74235195]
        );
        assert_eq!(
            output.mono_matrix.unwrap(),
            [0.2686677, 0.0, 0.0, 0.74235195]
        );
        s.spread = 180.0;
        let output = spatialize_measured(&s, &listener, 1.0, 1.0);
        assert_eq!(
            output.matrix,
            [0.7761278, 0.14454883, 0.14454883, 0.7761278]
        );
        assert_eq!(
            output.mono_matrix.unwrap(),
            [0.46033832, 0.0, 0.0, 0.46033832]
        );
        // The same relative pose with a translated and rotated listener.
        let turned = Listener {
            position: v(7.0, 8.0, 9.0),
            forward: v(1.0, 0.0, 0.0),
            ..listener
        };
        s.position = v(11.0, 8.0, 6.0);
        assert_eq!(spatialize_measured(&s, &turned, 1.0, 1.0), output);
    }

    #[test]
    fn measured_logarithmic_gain_continues_past_max_distance() {
        let mut s = source(v(0.0, 0.0, 100.0), 1.0);
        s.max_distance = 20.0;
        let output = spatialize_measured(&s, &Listener::default(), 1.0, 1.0);
        assert_eq!(output.mono_matrix.unwrap()[0], 0.0070710676);
        assert!(output.audibility < spatialize(&s, &Listener::default(), 1.0, 1.0).audibility);
        s.spatial_blend = 0.5;
        s.position = v(3.0, 0.0, 4.0);
        s.rolloff_mode = LINEAR;
        let output = spatialize_measured(&s, &Listener::default(), 1.0, 1.0);
        assert_eq!(
            output.matrix,
            [0.5996135, 0.15224504, 0.42066613, 0.86803454]
        );
        assert_eq!(
            output.mono_matrix.unwrap(),
            [0.4685823, 0.0, 0.0, 0.7370034]
        );
    }

    #[test]
    fn measured_doppler_uses_relative_radial_velocity_and_both_scale_factors() {
        let mut s = source(v(0.0, 0.0, 20.0), 1.0);
        s.velocity.z = -20.0;
        let mut listener = Listener::default();
        assert_eq!(
            spatialize_measured(&s, &listener, 1.0, 1.0).pitch,
            1.0 + 20.0 / 340.0
        );
        listener.velocity.z = 20.0;
        assert_eq!(
            spatialize_measured(&s, &listener, 1.0, 1.0).pitch,
            1.0 + 40.0 / 340.0
        );
        s.doppler_level = 2.0;
        assert_eq!(spatialize_measured(&s, &listener, 1.0, 0.0).pitch, 1.0);
        assert_eq!(
            spatialize_measured(&s, &listener, 1.0, 2.0).pitch,
            1.0 + 160.0 / 340.0
        );
        s.velocity = v(20.0, 0.0, 0.0);
        listener.velocity = Vector3::default();
        assert_eq!(spatialize_measured(&s, &listener, 1.0, 1.0).pitch, 1.0);
    }

    #[test]
    fn tables_interpolate() {
        assert_eq!(sample_table(&[0.0, 1.0], 0.25), 0.25);
        assert_eq!(sample_table(&[0.0, 1.0], 2.0), 1.0);
        assert_eq!(sample_table(&[3.0], 0.7), 3.0);
    }

    /// A source off the listener's position, without spread.
    fn towards(blend: f32, volume: f32) -> Panning {
        Panning {
            direction: Some((0.6, 0.8)),
            spread: 0.0,
            blend,
            volume,
        }
    }

    #[test]
    fn mono_output_gains_blend_speaker_levels_before_the_downmix() {
        // 2D: stereo clips at 0.707 times their pan gains, mono clips at full level.
        let flat = MonoGains::new(-0.5, &Panning::FLAT, true);
        assert_eq!(flat.stereo, [STEREO_TO_MONO, STEREO_TO_MONO * 0.5]);
        assert_eq!(flat.mono, 1.0);
        // Full 3D: unity per channel, so only the attenuation remains.
        let full = MonoGains::new(0.5, &towards(1.0, 0.25), true);
        assert_eq!(full.stereo, [0.25, 0.25]);
        assert_eq!(full.mono, 0.25);
        // Half blend, pan -0.5 (tests/projects/audiopitch `context_mono_3d_half`): the levels
        // (0.933, 0.25) mix down to 0.9659, times the blended attenuation.
        let gain = 1.0 / 5f32.sqrt();
        let volume = 0.5 + 0.5 * gain;
        let half = MonoGains::new(-0.5, &towards(0.5, volume), true);
        assert!(
            (half.mono - 0.965_925_8 * volume).abs() < 1e-6,
            "{}",
            half.mono
        );
        // Pan +0.5 is not the mirror image (`context_mono_3d_half_right`): (0.75, 0.433).
        let right = MonoGains::new(0.5, &towards(0.5, volume), true);
        assert!(
            (right.mono - 0.866_025_4 * volume).abs() < 1e-6,
            "{}",
            right.mono
        );
        // A stereo clip blends its 2D channel levels with unity (`context_mono_3d_stereo_half`).
        let [l, r] = half.stereo;
        assert!((l - 0.8535 * volume).abs() < 1e-6 && (r - 0.676_75 * volume).abs() < 1e-6);
    }

    /// Tests/projects/audiopitch SIX_SPATIAL.md: Mono output at the listener's position, and
    /// mono clips with spread heard as two inputs, on the measured release only.
    #[test]
    fn measured_mono_clips_double_with_spread_and_the_listener_position_reaches_every_speaker() {
        let at_listener = |blend, spread| Panning {
            direction: None,
            spread,
            blend,
            volume: 1.0,
        };
        // Full 3D at the listener: sqrt(2) per stereo channel; a mono clip without spread takes
        // every speaker's sqrt(2) through the downmix, sqrt(7); with spread, sqrt(2).
        let full = MonoGains::new(0.0, &at_listener(1.0, 0.0), true);
        assert_eq!(full.stereo, [std::f32::consts::SQRT_2; 2]);
        assert!((full.mono - 7f32.sqrt()).abs() < 1e-6);
        let spread = MonoGains::new(0.0, &at_listener(1.0, 90.0), true);
        assert_eq!(spread.mono, std::f32::consts::SQRT_2);
        // Half blend, pan -0.5 (`_centre_monoclip_half`, `_centre_monoclip_spread_half`,
        // `_centre_stereoclip_half`).
        let half = MonoGains::new(-0.5, &at_listener(0.5, 0.0), true);
        assert!((half.mono - 1.722_188).abs() < 1e-5, "{half:?}");
        assert!(
            (half.stereo[0] - 1.060_607).abs() < 1e-5 && (half.stereo[1] - 0.883_857).abs() < 1e-5
        );
        let half_spread = MonoGains::new(-0.5, &at_listener(0.5, 90.0), true);
        assert!(
            (half_spread.mono - 0.972_232).abs() < 1e-5,
            "{half_spread:?}"
        );
        // 2D with spread (`_flat_monoclip_spread`): half of each balance gain, averaged into
        // Mono, on the front pair of Stereo and 5.1 without LFE.
        let mut s = source(v(2.0, 0.0, 1.0), 0.0);
        s.pan_stereo = -0.5;
        s.spread = 90.0;
        let flat = spatialize_measured(&s, &Listener::default(), 1.0, 1.0);
        assert!((flat.mono_output.mono - 0.530_25).abs() < 1e-6);
        assert_eq!(flat.mono_matrix.unwrap(), [0.5, 0.0, 0.0, 0.25]);
        let five_one = SpeakerLayout::of(6).unwrap();
        let surround = spatialize_in(&s, &Listener::default(), 1.0, 1.0, true, Some(&five_one))
            .surround
            .unwrap();
        let mono: Vec<f32> = (0..6).map(|c| surround.mono[c * 2]).collect();
        assert_eq!(mono, [0.5, 0.25, 0.0, 0.0, 0.0, 0.0]);
        // Other releases keep the unmeasured mono clip and listener-position gains.
        let other = spatialize(&s, &Listener::default(), 1.0, 1.0);
        assert_eq!(other.mono_output.mono, 1.0);
        assert_eq!(MonoGains::new(0.0, &at_listener(1.0, 0.0), false).mono, 1.0);
    }

    #[test]
    fn surround_gains_pan_between_neighbouring_speakers() {
        // Recorded per-channel gains at attenuation 0.5 (tests/projects/audiopitch).
        let direction = |x: f32, z: f32| {
            let length = (x * x + z * z).sqrt();
            Some((x / length, z / length))
        };
        let quad = SpeakerLayout::of(4).unwrap();
        let gains = surround(
            &quad,
            0.0,
            &Panning {
                direction: direction(1.97, -0.347),
                spread: 0.0,
                blend: 1.0,
                volume: 0.5,
            },
            false,
        );
        let mono: Vec<f32> = (0..4).map(|c| gains.mono[c * 2]).collect();
        for (got, want) in mono.iter().zip([0.0, 0.28681, 0.0, 0.40946]) {
            assert!((got - want).abs() < 2e-4, "{mono:?}");
        }
        let five_one = SpeakerLayout::of(6).unwrap();
        let gains = surround(
            &five_one,
            0.0,
            &Panning {
                direction: direction(1.0, 1.732),
                spread: 0.0,
                blend: 1.0,
                volume: 0.5,
            },
            false,
        );
        let mono: Vec<f32> = (0..6).map(|c| gains.mono[c * 2]).collect();
        for (got, want) in mono.iter().zip([0.0, 0.44405, 0.22984, 0.5, 0.0, 0.0]) {
            assert!((got - want).abs() < 2e-4, "{mono:?}");
        }
        // 2D: a mono clip on the front pair and on LFE at unity; a stereo clip on its own
        // front speaker only.
        let flat = surround(
            &five_one,
            0.0,
            &Panning {
                direction: None,
                spread: 0.0,
                blend: 0.0,
                volume: 1.0,
            },
            false,
        );
        assert_eq!(flat.mono[0], 0.5f32.sqrt());
        assert_eq!(flat.mono[3 * 2], 1.0);
        assert_eq!(&flat.stereo[..4], &[1.0, 0.0, 0.0, 1.0]);
        assert!(flat.stereo[4..].iter().all(|g| *g == 0.0));
        // At the listener every speaker gets sqrt(2) / count.
        let centre = surround(
            &quad,
            0.0,
            &Panning {
                direction: None,
                spread: 0.0,
                blend: 1.0,
                volume: 1.0,
            },
            false,
        );
        assert_eq!(centre.mono[0], std::f32::consts::SQRT_2 / 4.0);
        // Spread averages the two directions of a mono clip; LFE stays at unity.
        let spread = surround(
            &five_one,
            0.0,
            &Panning {
                direction: direction(1.97, -0.347),
                spread: 90.0,
                blend: 1.0,
                volume: 0.5,
            },
            false,
        );
        let mono: Vec<f32> = (0..6).map(|c| spread.mono[c * 2]).collect();
        for (got, want) in mono.iter().zip([0.0, 0.24617, 0.0, 0.5, 0.04336, 0.28953]) {
            assert!((got - want).abs() < 2e-4, "{mono:?}");
        }
    }
}
