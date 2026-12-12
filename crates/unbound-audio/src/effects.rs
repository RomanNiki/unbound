//! Persistent DSP on summed mixer groups. Native captures establish a fourth-order Butterworth
//! response for Lowpass and a second-order response for Highpass. The independently measured
//! startup kernels also constrain parameter-dependent delay-history normalization.
use super::chorus::{Chorus, ChorusSpec};
use super::compressor::{Compressor, CompressorSpec};
use super::duck::{Duck, DuckSpec};
use super::flange::{Flange, FlangeSpec};
use super::mixer::{MAX_EXTRA_PAIRS, MixerConfig, speaker_mode};
use super::modulated_delay::MAX_HISTORY_BYTES;
use super::normalize::{Normalize, NormalizeSpec};
use super::pitch::{PitchShifter, PitchSpec};
use super::plugin::{self, InstanceKind, PluginInstance, PluginRegistry};
use super::ramp::ParameterRamp;
use super::reverb::{SfxReverb, SfxReverbSpec};
use serde::Deserialize;
use std::collections::HashMap;
use std::sync::Arc;

/// The group effect kinds the mixer runs, by the AudioMixer effect name the managed side sends.
/// Every per-kind rule of the mixer is a method here.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum EffectKind {
    Attenuation,
    Lowpass,
    Highpass,
    Echo,
    SfxReverb,
    Send,
    Receive,
    DuckVolume,
    Compressor,
    ParamEq,
    LowpassSimple,
    HighpassSimple,
    Distortion,
    Chorus,
    Flange,
    Normalize,
    PitchShifter,
    NativePlugin,
}
#[derive(Clone, Copy)]
struct SlotWet {
    maximum: f32,
    static_only: bool,
}
// Mixer gain conversion at the measured +30 dB slot limit.
const MAX_SLOT_GAIN: f32 = 31.674294;
const STATIC_SLOT_WET: Option<SlotWet> = Some(SlotWet {
    maximum: MAX_SLOT_GAIN,
    static_only: true,
});
// Static wet startup controls in the five effect probes and mixerreverb.
const SLOT_STARTUP_FRAMES: f32 = 64.0;
// Live wet/dry gain controls in tests/projects/audiodistortion, Unity 6000.0.71f1.
const SLOT_TRANSITION_FRAMES: u32 = 64;
const REVERB_SLOT_WET: Option<SlotWet> = Some(SlotWet {
    maximum: MAX_SLOT_GAIN,
    static_only: false,
});

impl EffectKind {
    const NAMES: [(Self, &'static str, Option<SlotWet>); 17] = [
        (Self::Attenuation, "Attenuation", None),
        (Self::Lowpass, "Lowpass", None),
        (Self::Highpass, "Highpass", None),
        (Self::Echo, "Echo", None),
        (Self::SfxReverb, "SFX Reverb", REVERB_SLOT_WET),
        (Self::Send, "Send", None),
        (Self::Receive, "Receive", None),
        (Self::DuckVolume, "Duck Volume", None),
        (Self::Compressor, "Compressor", None),
        (Self::ParamEq, "ParamEQ", None),
        (Self::LowpassSimple, "Lowpass Simple", None),
        (Self::HighpassSimple, "Highpass Simple", None),
        (Self::Distortion, "Distortion", STATIC_SLOT_WET),
        (Self::Chorus, "Chorus", STATIC_SLOT_WET),
        (Self::Flange, "Flange", STATIC_SLOT_WET),
        (Self::Normalize, "Normalize", STATIC_SLOT_WET),
        (Self::PitchShifter, "Pitch Shifter", STATIC_SLOT_WET),
    ];
    /// None for a kind the mixer does not run.
    pub(crate) fn parse(name: &str) -> Option<Self> {
        Self::NAMES
            .iter()
            .find(|(_, n, _)| *n == name)
            .map(|(kind, _, _)| *kind)
    }
    pub(crate) fn name(self) -> &'static str {
        Self::NAMES
            .iter()
            .find(|(kind, _, _)| *kind == self)
            .map_or("", |(_, name, _)| name)
    }
    fn wet_policy(self) -> Option<SlotWet> {
        Self::NAMES
            .iter()
            .find(|(kind, _, _)| *kind == self)
            .and_then(|(_, _, wet)| *wet)
    }
    pub(crate) fn static_wet(self) -> bool {
        self.wet_policy().is_some_and(|policy| policy.static_only)
    }
    /// Kernels with their own state that a bypass skips, leaving the state as it is.
    fn bypass_keeps_state(self) -> bool {
        use EffectKind::*;
        matches!(
            self,
            Compressor
                | ParamEq
                | Distortion
                | Chorus
                | Flange
                | Normalize
                | PitchShifter
                | LowpassSimple
                | HighpassSimple
        )
    }
    /// Kinds whose group input keeps the measured startup fade also while bypassed
    /// (tests/projects/mixerduck, tests/projects/mixercompressor). Lowpass and Highpass fade
    /// only while active; Send and Receive use the placement rule below.
    pub(crate) fn fades_in_when_bypassed(self) -> bool {
        use EffectKind::*;
        matches!(self, Echo | SfxReverb | DuckVolume) || self.bypass_keeps_state()
    }
    /// Routing units following Attenuation retain the group input fade. Before it, they
    /// do not request a fade (tests/projects/mixerduck, startup placement controls).
    pub(crate) fn fades_in_after_attenuation(self) -> bool {
        matches!(self, Self::Send | Self::Receive)
    }
    /// The fade of Lowpass and Highpass, which apply it only while active.
    pub(crate) fn fades_in_when_active(self) -> bool {
        matches!(self, Self::Lowpass | Self::Highpass)
    }
    /// The one-pole filters, whose cutoff is measured only from 10 to 22000 Hz.
    fn simple_filter(self) -> bool {
        matches!(self, Self::LowpassSimple | Self::HighpassSimple)
    }
    /// Kinds with explicit output-context checks. Normalize uses [`MEASURED_LAYOUT`];
    /// Pitch Shifter also covers other DSP buffers and output layouts (`PITCH_SPEAKER_MODES`).
    pub(crate) fn layout_limited(self) -> bool {
        Self::LAYOUT_LIMITED.contains(&self)
    }
    pub(crate) const TRANSITION_LIMITED: [Self; 5] = [
        Self::Distortion,
        Self::Chorus,
        Self::Flange,
        Self::Normalize,
        Self::PitchShifter,
    ];
    pub(crate) const LAYOUT_LIMITED: [Self; 2] = [Self::PitchShifter, Self::Normalize];
}

/// The output contexts of the Pitch Shifter captures (Unity 6000.0.71f1 Linux Editor,
/// tests/projects/audiopitch): output rates, DSP buffer lengths and `AudioSpeakerMode` values
/// Mono, Stereo, Quad, Surround, Mode5point1 and Mode7point1. Prologic fallback admission
/// is selected separately for its measured release and output settings.
const PITCH_RATES: [u32; 2] = [48000, 44100];
const PITCH_BUFFERS: [u32; 4] = [256, 512, 1024, 2048];
const PITCH_SPEAKER_MODES: [i32; 6] = [
    speaker_mode::MONO,
    speaker_mode::STEREO,
    speaker_mode::QUAD,
    speaker_mode::SURROUND,
    speaker_mode::MODE_5POINT1,
    speaker_mode::MODE_7POINT1,
];

// Output grid measured by tests/projects/audiopitch's wide-pcm profile.
const ADDITIONAL_OUTPUT_RATES: [u32; 4] = [32000, 44100, 48000, 96000];
const ADDITIONAL_OUTPUT_BUFFERS: [u32; 11] =
    [32, 64, 128, 256, 340, 480, 512, 1024, 2048, 4096, 8192];

fn measured_speaker_output(mode: i32) -> bool {
    matches!(
        mode,
        speaker_mode::STEREO
            | speaker_mode::QUAD
            | speaker_mode::SURROUND
            | speaker_mode::MODE_5POINT1
            | speaker_mode::MODE_7POINT1
    )
}

fn additional_measured_output(config: &MixerConfig, enabled: bool) -> bool {
    enabled
        && measured_speaker_output(config.speaker_mode)
        && ADDITIONAL_OUTPUT_RATES.contains(&config.sample_rate)
        && ADDITIONAL_OUTPUT_BUFFERS.contains(&config.buffer_size)
        // Independent captures disagree in these configurations; it remains diagnostic only.
        && !matches!(
            (config.sample_rate, config.buffer_size),
            (32000, 340) | (48000, 256)
        )
}

/// The output covered by Normalize and static-wet captures (Unity 6000.0.71f1 Linux Editor,
/// tests/projects/audionormalize and tests/projects/audiopitch): these rates, DSP buffers of
/// this many frames and stereo; the surround profile also covers Quad, 5.0, 5.1 and 7.1.
pub(crate) const MEASURED_LAYOUT: MeasuredLayout = MeasuredLayout {
    rates: [48000, 44100],
    buffer: 1024,
};
pub(crate) struct MeasuredLayout {
    rates: [u32; 2],
    buffer: u32,
}
impl MeasuredLayout {
    pub(crate) fn ensure(
        &self,
        effect: &str,
        config: &MixerConfig,
        surround: bool,
    ) -> anyhow::Result<()> {
        anyhow::ensure!(
            (config.speaker_mode == speaker_mode::STEREO
                || (surround
                    && (config.speaker_mode == speaker_mode::MONO
                        || measured_speaker_output(config.speaker_mode))))
                && ((self.rates.contains(&config.sample_rate)
                    && config.buffer_size == self.buffer)
                    || additional_measured_output(config, surround)),
            "AudioMixer {effect} is measured only at 48000/44100 Hz with 1024-frame stereo output or measured mono/surround output, or the additional measured output settings"
        );
        Ok(())
    }
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EffectSpec {
    pub id: String,
    pub kind: String,
    #[serde(default)]
    pub bypass: bool,
    #[serde(default)]
    pub gain: f32,
    /// The compatibility profile selects block-constant mixer parameter submission.
    #[serde(default)]
    pub gain_immediate: bool,
    /// Interior attenuation keeps an accumulated per-frame gain (tests/projects/mixerduck).
    #[serde(default)]
    pub gain_ramp_measured: bool,
    #[serde(default)]
    pub cutoff: f32,
    #[serde(default = "one")]
    pub resonance: f32,
    #[serde(default = "echo_delay")]
    pub delay: f32,
    #[serde(default)]
    pub decay: f32,
    /// Measured channel limits 0, 1, 2 and 16 all retain both stereo channels.
    #[serde(default)]
    pub max_channels: f32,
    #[serde(default = "one")]
    pub dry_mix: f32,
    #[serde(default = "one")]
    pub wet_mix: f32,
    /// SFX Reverb parameters; required for that kind.
    #[serde(default)]
    pub sfx: Option<SfxReverbSpec>,
    /// The effect slot's linear wet level when wet mixing is enabled.
    #[serde(default)]
    pub mix_level: Option<f32>,
    /// Compat selects the static slot mechanism measured by the five effect probes.
    #[serde(default)]
    pub slot_wet_measured: bool,
    /// Compat selects block-constant parameter changes using each kernel's state rules.
    #[serde(default)]
    pub effect_transitions_measured: bool,
    /// Compat selects the measured speaker-wide reverb, modulation and channel linking.
    #[serde(default)]
    pub surround_effects_measured: bool,
    /// Compat selects the shared 64-frame effect-slot gain transition.
    #[serde(default)]
    pub slot_wet_transitions_measured: bool,
    /// False when the wet level is low enough that Native drops the effect's output.
    #[serde(default = "yes")]
    pub mix_audible: bool,
    /// Duck Volume parameters; required for that kind.
    #[serde(default)]
    pub duck: Option<DuckSpec>,
    /// A Send's target: the id of a Receive or Duck Volume unit (none: the send goes nowhere).
    #[serde(default)]
    pub send_target: Option<String>,
    /// A Send's linear level (the mixer's gain approximation of its dB setting).
    #[serde(default)]
    pub send_level: f32,
    /// Compressor parameters; required for that kind unless bypassed.
    #[serde(default)]
    pub compressor: Option<CompressorSpec>,
    /// ParamEQ parameters; required for that kind unless bypassed.
    #[serde(default)]
    pub eq: Option<ParamEqSpec>,
    /// Distortion Level, clamped for DSP while the managed API keeps the exposed value.
    #[serde(default)]
    pub distortion: Option<f32>,
    #[serde(default)]
    pub chorus: Option<ChorusSpec>,
    #[serde(default)]
    pub flange: Option<FlangeSpec>,
    #[serde(default)]
    pub normalize: Option<NormalizeSpec>,
    #[serde(default)]
    pub pitch_shifter: Option<PitchSpec>,
    /// Native AudioMixer DSP plugin parameters (in definition order) and release gate.
    #[serde(default)]
    pub native_plugin: Option<NativePluginSpec>,
}

/// Parameters for a native AudioMixer DSP plugin effect (`tests/projects/audionativedsp`).
#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NativePluginSpec {
    #[serde(default)]
    pub params: Vec<f32>,
    #[serde(default)]
    pub measured: bool,
}

/// ParamEQ parameters as the mixer stores them: Hz, octaves and a linear gain.
#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParamEqSpec {
    pub center: f32,
    pub octaves: f32,
    pub gain: f32,
}
impl EffectSpec {
    /// The measured live path changes values, keeping identity, placement and bypass fixed.
    /// Generic payloads owned by other units do not constrain supported group updates.
    pub(crate) fn live_identity_matches(&self, other: &Self) -> bool {
        self.id == other.id
            && self.kind == other.kind
            && self.bypass == other.bypass
            && self.slot_wet_measured == other.slot_wet_measured
            && self.effect_transitions_measured == other.effect_transitions_measured
            && self.surround_effects_measured == other.surround_effects_measured
            && self.slot_wet_transitions_measured == other.slot_wet_transitions_measured
    }
    pub(crate) fn kernel_settings_match(&self, other: &Self) -> bool {
        (self.effect_transitions_measured && other.effect_transitions_measured)
            || (self.distortion == other.distortion
                && self.chorus == other.chorus
                && self.flange == other.flange
                && self.normalize == other.normalize
                && self.pitch_shifter == other.pitch_shifter)
    }
    pub(crate) fn static_wet_settings_match(&self, other: &Self) -> bool {
        self.live_identity_matches(other)
            && ((self.slot_wet_transitions_measured && other.slot_wet_transitions_measured)
                || (self.mix_level == other.mix_level && self.mix_audible == other.mix_audible))
            && self.kernel_settings_match(other)
    }

    /// The Echo unit's own parameters: delay, decay, dry and wet mix, and max channels.
    fn echo_parameters(&self) -> [f32; 5] {
        [
            self.delay,
            self.decay,
            self.dry_mix,
            self.wet_mix,
            self.max_channels,
        ]
    }

    /// Parameter and resource checks that hold wherever the effect runs (group or source).
    pub(crate) fn validate(&self, rate: u32, buffer: u32) -> anyhow::Result<()> {
        if self.kind == "Echo" {
            Echo::frames(self.delay, rate)?;
        }
        if self.chorus.is_some() {
            Chorus::frames(rate, buffer)?;
        }
        if self.flange.is_some() {
            Flange::frames(rate, buffer)?;
        }
        anyhow::ensure!(
            self.kind != "SFX Reverb" || self.sfx.is_some(),
            "AudioMixer SFX Reverb '{}' has no parameters",
            self.id
        );
        if let Some(sfx) = &self.sfx {
            let values = [
                sfx.dry_level,
                sfx.room,
                sfx.room_hf,
                sfx.decay_time,
                sfx.decay_hf_ratio,
                sfx.reflections,
                sfx.reflect_delay,
                sfx.reverb,
                sfx.reverb_delay,
                sfx.diffusion,
                sfx.density,
                sfx.hf_reference,
                sfx.room_lf,
                sfx.lf_reference,
            ];
            anyhow::ensure!(
                values.iter().all(|v| v.is_finite()),
                "AudioMixer SFX Reverb '{}' has a non-finite parameter",
                self.id
            );
        }
        anyhow::ensure!(
            self.kind != "Duck Volume" || self.duck.is_some(),
            "AudioMixer Duck Volume '{}' has no parameters",
            self.id
        );
        if let Some(duck) = &self.duck {
            duck.validate(&self.id)?;
        }
        if let Some(compressor) = &self.compressor {
            compressor.validate(&self.id)?;
        }
        if let Some(chorus) = &self.chorus {
            chorus.validate()?;
        }
        if let Some(flange) = &self.flange {
            flange.validate()?;
        }
        if let Some(pitch) = &self.pitch_shifter {
            pitch.validate()?;
        }
        if let Some(normalize) = &self.normalize {
            normalize.validate()?;
        }
        if let Some(level) = self.distortion {
            anyhow::ensure!(
                level.is_finite() && (0.0..=1.0).contains(&level),
                "AudioMixer Distortion has an invalid Level {level}"
            );
        }
        if let Some(eq) = &self.eq {
            // The Editor's ranges; outside them the response is unmeasured.
            anyhow::ensure!(
                eq.center.is_finite()
                    && eq.center > 0.0
                    && eq.octaves > 0.0
                    && eq.octaves.is_finite()
                    && eq.gain > 0.0
                    && eq.gain.is_finite(),
                "AudioMixer ParamEQ '{}' has unsupported parameters",
                self.id
            );
        }
        if let Some(np) = &self.native_plugin {
            anyhow::ensure!(
                np.measured,
                "AudioMixer native DSP plugin '{}' is measured only for the Unity 6000.0 release family (measured on 6000.0.71f1)",
                self.kind
            );
            anyhow::ensure!(
                np.params.iter().all(|v| v.is_finite()),
                "AudioMixer native DSP plugin '{}' has a non-finite parameter",
                self.kind
            );
        }
        anyhow::ensure!(
            self.send_level.is_finite() && self.send_level >= 0.0,
            "invalid AudioMixer send level {}",
            self.send_level
        );
        if let Some(level) = self.mix_level {
            let policy = if self.native_plugin.is_some() {
                Some(SlotWet {
                    maximum: MAX_SLOT_GAIN,
                    static_only: false,
                })
            } else {
                EffectKind::parse(&self.kind).and_then(EffectKind::wet_policy)
            };
            anyhow::ensure!(
                policy.is_some(),
                "AudioMixer wet mixing is unsupported for effect '{}'",
                self.kind
            );
            let policy = policy.unwrap();
            anyhow::ensure!(
                self.kind != EffectKind::SfxReverb.name()
                    || level <= 1.0
                    || self.surround_effects_measured,
                "AudioMixer SFX Reverb slot boost is unmeasured for this profile"
            );
            anyhow::ensure!(
                !policy.static_only || self.slot_wet_measured,
                "AudioMixer static wet mixing is measured only for the Unity 6000.0 release family (measured on 6000.0.71f1)"
            );
            anyhow::ensure!(
                level.is_finite() && (0.0..=policy.maximum).contains(&level),
                "invalid AudioMixer wet level {level}"
            );
        }
        Ok(())
    }

    /// Everything a group effect needs on this output, checked before the mixer changes any
    /// state: the checks of [`EffectSpec::validate`], and for an active effect (neither it nor
    /// its group bypassed) a supported kind, its parameters and its measured context.
    #[cfg(test)]
    pub(crate) fn validate_in_group(
        &self,
        config: &MixerConfig,
        group_bypass: bool,
    ) -> anyhow::Result<()> {
        self.validate_in_group_with_plugins(config, group_bypass, None)
    }

    pub(crate) fn validate_in_group_with_plugins(
        &self,
        config: &MixerConfig,
        group_bypass: bool,
        plugins: Option<&PluginRegistry>,
    ) -> anyhow::Result<()> {
        self.validate(config.sample_rate, config.buffer_size)?;
        // tests/projects/audiopitch Prologic controls observe the stereo fallback at this pair.
        // This affects admission only; the requested mode and two-channel routing are retained.
        let measured_config = MixerConfig {
            speaker_mode: if self.surround_effects_measured
                && config.speaker_mode == speaker_mode::PROLOGIC
                && matches!(config.sample_rate, 48000 | 44100)
                && config.buffer_size == 1024
            {
                speaker_mode::STEREO
            } else {
                config.speaker_mode
            },
            ..*config
        };
        let config = &measured_config;
        if self.bypass || group_bypass {
            return Ok(());
        }
        let kind = match EffectKind::parse(&self.kind) {
            Some(kind) => kind,
            None => {
                if self.native_plugin.is_some()
                    && plugins.is_some_and(|p| p.find_mixer_effect(&self.kind).is_some())
                {
                    EffectKind::NativePlugin
                } else {
                    anyhow::bail!("unsupported AudioMixer effect '{}'", self.kind);
                }
            }
        };
        let parameters = match kind {
            EffectKind::Compressor => self.compressor.is_some(),
            EffectKind::ParamEq => self.eq.is_some(),
            EffectKind::Distortion => self.distortion.is_some(),
            EffectKind::Chorus => self.chorus.is_some(),
            EffectKind::Flange => self.flange.is_some(),
            EffectKind::Normalize => self.normalize.is_some(),
            EffectKind::PitchShifter => self.pitch_shifter.is_some(),
            _ => true,
        };
        anyhow::ensure!(
            parameters,
            "AudioMixer {} '{}' has no parameters",
            self.kind,
            self.id
        );
        anyhow::ensure!(
            !kind.simple_filter() || (10.0..=22000.0).contains(&self.cutoff),
            "AudioMixer {} '{}' cutoff {} is outside the measured 10 to 22000 Hz",
            self.kind,
            self.id,
            self.cutoff
        );
        if kind == EffectKind::PitchShifter {
            anyhow::ensure!(
                (PITCH_RATES.contains(&config.sample_rate)
                    && PITCH_BUFFERS.contains(&config.buffer_size)
                    && PITCH_SPEAKER_MODES.contains(&config.speaker_mode))
                    || additional_measured_output(config, self.surround_effects_measured),
                "AudioMixer Pitch Shifter is measured only at 48000/44100 Hz with 256/512/1024/2048-frame mono, stereo, quad, 5.0, 5.1 or 7.1 output, or the additional measured output settings"
            );
        }
        if (kind.layout_limited() && kind != EffectKind::PitchShifter)
            || (self.mix_level.is_some() && kind.wet_policy().is_some_and(|p| p.static_only))
            || (kind == EffectKind::SfxReverb && self.mix_level.is_some_and(|level| level > 1.0))
        {
            MEASURED_LAYOUT.ensure(&self.kind, config, self.surround_effects_measured)?;
        }
        Ok(())
    }
}
fn yes() -> bool {
    true
}
fn echo_delay() -> f32 {
    500.0
}
fn one() -> f32 {
    1.0
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct GroupSpec {
    pub handle: u64,
    pub parent: u64,
    pub muted: bool,
    pub bypass: bool,
    pub effects: Vec<EffectSpec>,
    #[serde(default)]
    pub observe: bool,
    #[serde(default)]
    pub mixer: u64,
    /// The measured mixer graph startup profile; false keeps the unmeasured legacy group age.
    #[serde(default)]
    pub input_fade_from_mixer: bool,
    #[serde(default)]
    pub enable_suspend: bool,
    /// Linear RMS boundary, converted from the asset's dB setting by the managed mixer.
    #[serde(default)]
    pub suspend_threshold: f32,
}

#[derive(Default)]
struct Biquad {
    b: [f32; 3],
    a: [f32; 2],
    z: [[f32; 2]; 2],
    history: [[f32; 4]; 2],
}

#[derive(Default)]
struct Lowpass {
    a: [[f32; 2]; 2],
    gain: [f32; 2],
    delay: [[f32; 4]; 2],
}
impl Lowpass {
    fn tune(&mut self, cutoff: f32, resonance: f32, rate: u32) {
        let rate = rate as f32;
        let cutoff = cutoff.min(rate * 0.5 - 1.0);
        let warped = (cutoff * std::f32::consts::PI / rate).tan() * (rate + rate);
        let squared = warped * warped;
        // Rounded analog Butterworth prototype damping, confirmed by the complete Native kernels.
        for (stage, damping) in [0.765367_f32, 1.847759_f32].into_iter().enumerate() {
            let inverse_square = 1.0 / squared;
            let linear = (damping / resonance) / warped;
            let quadratic = ((inverse_square * 4.0) * rate) * rate;
            let linear = (linear + linear) * rate;
            let denominator = (linear + quadratic) + 1.0;
            let gain = 1.0 / denominator;
            self.a[stage] = [
                (2.0 - ((inverse_square * 8.0) * rate) * rate) / denominator,
                ((quadratic - linear) + 1.0) / denominator,
            ];
            if self.gain[stage] != 0.0 {
                let ratio = gain / self.gain[stage];
                // Each stage's normalization rescales one of the first section's two histories.
                // Rescaling both histories identically loses the measured first-buffer response.
                for channel in &mut self.delay {
                    channel[stage] *= ratio;
                }
            }
            self.gain[stage] = gain;
        }
    }
    fn sample(&mut self, input: f32, channel: usize) -> f32 {
        let d = &mut self.delay[channel];
        let first =
            input * (self.gain[0] * self.gain[1]) - self.a[0][0] * d[0] - self.a[0][1] * d[1];
        let second = ((2.0 * d[0] + d[1]) - self.a[1][0] * d[2] - self.a[1][1] * d[3]) + first;
        let output = second + (2.0 * d[2] + d[3]);
        *d = [first, d[0], second, d[2]];
        output
    }
}
impl Biquad {
    fn tune(&mut self, high: bool, cutoff: f32, q: f32, rate: u32) {
        let w = 2.0 * std::f32::consts::PI * cutoff.min(rate as f32 * 0.5) / rate as f32;
        let c = w.cos();
        let alpha = w.sin() / (2.0 * q);
        let inv = 1.0 / (1.0 + alpha);
        let b0 = if high {
            (1.0 + c) * 0.5
        } else {
            (1.0 - c) * 0.5
        } * inv;
        self.b = [b0, if high { -2.0 * b0 } else { 2.0 * b0 }, b0];
        self.a = [-2.0 * c * inv, (1.0 - alpha) * inv];
    }
    fn sample(&mut self, input: f32, channel: usize, direct: bool) -> f32 {
        let z = &mut self.z[channel];
        if direct {
            let iir = input - self.a[0] * z[0] - self.a[1] * z[1];
            let output = self.b[0] * iir + self.b[1] * z[0] + self.b[2] * z[1];
            z[1] = z[0];
            z[0] = iir;
            output
        } else {
            let h = &mut self.history[channel];
            let output = self.b[0] * input + self.b[1] * h[0] + self.b[2] * h[1]
                - self.a[0] * h[2]
                - self.a[1] * h[3];
            *h = [input, h[0], output, h[2]];
            output
        }
    }
}

/// Lowpass Simple and Highpass Simple (tests/projects/mixercompressor): the low pass is two
/// identical one-pole stages, the high pass the input minus one such stage. The coefficient is
/// `w / (w + rate)` with `w = 2 pi cutoff` up to `rate / pi` (where it is 2/3), then rises
/// linearly to 1 at the 22000 Hz maximum (pass-through, and silence for the high pass).
#[derive(Default)]
struct SimpleFilter {
    z: [[f64; 2]; 2],
}
impl SimpleFilter {
    fn coefficient(cutoff: f32, rate: u32) -> f64 {
        let (cutoff, rate) = (cutoff as f64, rate as f64);
        let knee = rate / std::f64::consts::PI;
        if cutoff <= knee {
            let w = 2.0 * std::f64::consts::PI * cutoff;
            w / (w + rate)
        } else {
            (2.0 + (cutoff - knee) / (22000.0 - knee)).min(3.0) / 3.0
        }
    }
    fn process(&mut self, samples: &mut [f32], high: bool, cutoff: f32, rate: u32) {
        let a = Self::coefficient(cutoff, rate);
        for stereo in samples.chunks_exact_mut(2) {
            for (x, z) in stereo.iter_mut().zip(&mut self.z) {
                let input = *x as f64;
                z[0] += a * (input - z[0]);
                *x = if high {
                    input - z[0]
                } else {
                    z[1] += a * (z[0] - z[1]);
                    z[1]
                } as f32;
            }
        }
    }
}

/// ParamEQ (tests/projects/mixercompressor): a peaking biquad with `A = gain` (so the center
/// gain is `gain^2`), `alpha = sin(w0) * octaves / 2` and the center limited to
/// `rate / 2 - 100` Hz. Native's single-precision arithmetic is not reproduced.
#[derive(Default)]
struct ParamEq {
    b: [f64; 3],
    a: [f64; 2],
    h: [[f64; 4]; 2],
}
impl ParamEq {
    fn tune(&mut self, spec: &ParamEqSpec, rate: u32) {
        let center = (spec.center as f64).min(rate as f64 / 2.0 - 100.0);
        let w0 = 2.0 * std::f64::consts::PI * center / rate as f64;
        let alpha = w0.sin() * spec.octaves as f64 / 2.0;
        let (gain, c) = (spec.gain as f64, w0.cos());
        let a0 = 1.0 + alpha / gain;
        self.b = [
            (1.0 + alpha * gain) / a0,
            -2.0 * c / a0,
            (1.0 - alpha * gain) / a0,
        ];
        self.a = [-2.0 * c / a0, (1.0 - alpha / gain) / a0];
    }
    fn process(&mut self, samples: &mut [f32]) {
        let (b, a) = (self.b, self.a);
        for stereo in samples.chunks_exact_mut(2) {
            for (x, h) in stereo.iter_mut().zip(&mut self.h) {
                let input = *x as f64;
                let y = b[0] * input + b[1] * h[0] + b[2] * h[1] - a[0] * h[2] - a[1] * h[3];
                *h = [input, h[0], y, h[2]];
                *x = y as f32;
            }
        }
    }
}

/// Echo history samples are signed 16-bit values scaled by this factor.
const ECHO_SAMPLE_SCALE: f32 = 1.0 / 32767.0;
/// Frames over which a measured delay change crossfades from the previous tap to the new one.
const ECHO_CROSSFADE_FRAMES: u32 = 2048;
/// A history ring keeps at least this many frames beyond the delay; growing past that bound
/// reallocates it and fades the oldest retained frames in over the same length.
const ECHO_HEADROOM_FRAMES: usize = 128;

/// Unity 6000.0.71f1 Echo kernels, independently captured at both output rates. The history
/// is a ring larger than the delay, read `frames` behind the write position.
/// tests/projects/audiodistortion live `echo_delays` measures runtime delay changes.
#[derive(Default)]
struct Echo {
    history: Vec<[i16; 2]>,
    write: usize,
    read: usize,
    /// The previous delay's read position while `crossfade` frames remain.
    previous: usize,
    crossfade: u32,
    /// The delay (ms) and its length in frames that the read position currently follows.
    delay: f32,
    frames: usize,
    rate: u32,
}
impl Echo {
    fn frames(delay: f32, rate: u32) -> anyhow::Result<usize> {
        // MAX_HISTORY_BYTES is a backend resource limit, not a restriction of Unity's range.
        anyhow::ensure!(delay.is_finite(), "AudioMixer Echo delay must be finite");
        // Round to whole frames, then up to the measured eight-frame boundary.
        let exact = delay.clamp(1.0, 5000.0) / 1000.0 * rate as f32 + 0.5;
        let frames = (exact as usize).checked_add(7).map(|n| (n & !7).max(8));
        // The bound applies to the delay; its ring adds at most half a second.
        let frames = frames.filter(|n| *n <= MAX_HISTORY_BYTES / std::mem::size_of::<[i16; 2]>());
        frames.ok_or_else(|| {
            anyhow::anyhow!(
                "AudioMixer Echo delay buffer exceeds the supported 8 MiB limit at {rate} Hz"
            )
        })
    }
    /// The ring length for `frames` of delay: the next whole multiple of half a second that
    /// leaves at least [`ECHO_HEADROOM_FRAMES`], rounded up to eight frames.
    fn capacity(frames: usize, rate: u32) -> usize {
        let half = (rate / 2).max(1) as usize;
        let span = frames + ECHO_HEADROOM_FRAMES - 1;
        (half * (span / half + 1) + 7) & !7
    }
    /// The 16-bit history value, saturating outside [-1, 1].
    fn quantize(value: f32) -> i16 {
        if value > 1.0 {
            i16::MAX
        } else if value < -1.0 {
            i16::MIN
        } else {
            (value * 32767.0) as i16
        }
    }
    /// A new empty history at `delay`.
    fn allocate(&mut self, delay: f32, rate: u32) -> anyhow::Result<()> {
        let frames = Self::frames(delay, rate)?;
        let capacity = Self::capacity(frames, rate);
        let mut history = Vec::new();
        history.try_reserve_exact(capacity)?;
        history.resize(capacity, [0; 2]);
        *self = Self {
            history,
            delay,
            frames,
            rate,
            ..Self::default()
        };
        self.reset();
        Ok(())
    }
    /// Takes a submitted delay. A changed delay at the same rate keeps the history when the
    /// change is `measured`: the read position moves and the previous tap crossfades into the
    /// new one. A delay submitted during that crossfade is not applied (a later submission
    /// re-evaluates it). Unmeasured releases restart the history empty instead.
    fn tune(&mut self, delay: f32, rate: u32, measured: bool) -> anyhow::Result<()> {
        if self.history.is_empty() || self.rate != rate {
            return self.allocate(delay, rate);
        }
        if delay == self.delay {
            return Ok(());
        }
        if measured && self.crossfade != 0 {
            return self.reserve(delay);
        }
        let frames = Self::frames(delay, rate)?;
        if !measured {
            return if frames == self.frames {
                self.delay = delay;
                Ok(())
            } else {
                self.allocate(delay, rate)
            };
        }
        let capacity = self.history.len();
        let previous = if capacity >= frames + ECHO_HEADROOM_FRAMES {
            let previous = self.read;
            self.read = (self.write + capacity - frames) % capacity;
            previous
        } else {
            self.grow(frames, rate)?
        };
        self.previous = previous;
        self.crossfade = if previous != self.read {
            ECHO_CROSSFADE_FRAMES
        } else {
            0
        };
        self.delay = delay;
        self.frames = frames;
        Ok(())
    }
    /// Reallocates the ring for a delay beyond its headroom. The whole previous ring moves,
    /// oldest frame first, to end just before the new write position; its oldest frames fade
    /// in and the remaining new frames start silent. Returns the previous tap's position.
    fn grow(&mut self, frames: usize, rate: u32) -> anyhow::Result<usize> {
        let (old, old_capacity) = (&self.history, self.history.len());
        let delay = (self.write + old_capacity - self.read) % old_capacity;
        let capacity = Self::capacity(frames, rate);
        let mut history = Vec::new();
        history.try_reserve_exact(capacity)?;
        history.resize(capacity, [0; 2]);
        let start = (frames + capacity - old_capacity % capacity) % capacity;
        for offset in 0..old_capacity {
            history[(start + offset) % capacity] = old[(self.write + offset) % old_capacity];
        }
        let step = 1.0 / (ECHO_HEADROOM_FRAMES + 1) as f32;
        let mut gain = step;
        for offset in 0..ECHO_HEADROOM_FRAMES {
            let scale = gain * ECHO_SAMPLE_SCALE;
            for sample in &mut history[(start + offset) % capacity] {
                *sample = Self::quantize(*sample as f32 * scale);
            }
            gain += step;
        }
        self.history = history;
        self.read = 0;
        self.write = frames;
        // The headroom keeps the read position behind the write position.
        debug_assert!(delay > 0 && delay < frames);
        Ok(frames - delay)
    }
    /// Keeps room for the ring of a delay that waits, so a reset can take it without allocating.
    fn reserve(&mut self, delay: f32) -> anyhow::Result<()> {
        let capacity = Self::capacity(Self::frames(delay, self.rate)?, self.rate);
        if capacity > self.history.capacity() {
            self.history
                .try_reserve_exact(capacity - self.history.len())?;
        }
        Ok(())
    }
    /// Empties the history as a new unit at `delay` has it: a delay still waiting, or a ring
    /// grown for a longer delay, is replaced within the ring's reserved memory (see
    /// [`Echo::tune`]), so this never allocates.
    fn renew(&mut self, delay: f32) {
        if let Ok(frames) = Self::frames(delay, self.rate) {
            let capacity = Self::capacity(frames, self.rate);
            if !self.history.is_empty() && capacity <= self.history.capacity() {
                self.history.clear();
                self.history.resize(capacity, [0; 2]);
                self.delay = delay;
                self.frames = frames;
            }
        }
        self.reset();
    }
    /// Empties the history; the delay and its ring stay.
    fn reset(&mut self) {
        self.history.fill([0; 2]);
        self.read = 0;
        self.write = self.frames;
        self.previous = 0;
        self.crossfade = 0;
    }
    fn process(&mut self, samples: &mut [f32], spec: &EffectSpec) {
        let decay = spec.decay.clamp(0.0, 1.0);
        let dry = spec.dry_mix.clamp(0.0, 1.0);
        let wet = spec.wet_mix.clamp(0.0, 1.0);
        let capacity = self.history.len();
        for stereo in samples.chunks_exact_mut(2) {
            let tap = self.history[self.read];
            let weights = (self.crossfade != 0).then(|| {
                let previous = self.crossfade as f32 * (1.0 / ECHO_CROSSFADE_FRAMES as f32);
                (self.history[self.previous], previous, 1.0 - previous)
            });
            let mut written = [0; 2];
            for (channel, input) in stereo.iter_mut().enumerate() {
                // The reciprocal multiply is observable in the tone feedback tail.
                let delayed = match weights {
                    Some((old, previous, next)) => {
                        (old[channel] as f32 * previous + tap[channel] as f32 * next)
                            * ECHO_SAMPLE_SCALE
                    }
                    None => tap[channel] as f32 * ECHO_SAMPLE_SCALE,
                };
                written[channel] = Self::quantize(*input + delayed * decay);
                *input = *input * dry + delayed * wet;
            }
            self.history[self.write] = written;
            self.read = (self.read + 1) % capacity;
            self.write = (self.write + 1) % capacity;
            if self.crossfade != 0 {
                self.previous = (self.previous + 1) % capacity;
                self.crossfade -= 1;
            }
        }
    }
}

/// Unity 6000.0.71f1 static waveshaper (tests/projects/audiodistortion). The endpoint
/// stops at 0.9999 to keep the rational curve finite; channels and rates are independent.
fn distortion(samples: &mut [f32], level: f32) {
    let level = level.min(0.9999);
    let k = 2.0 * level / (1.0 - level);
    for x in samples {
        *x = ((1.0 + k) * *x) / (1.0 + k * x.abs());
    }
}

/// The shared effect-slot dry/wet mix and startup gain, for every speaker channel.
fn slot_blend(output: &mut [f32], input: &[f32], wet: f32, dry: f32, frame: usize) {
    let ramp = (frame as f32 / SLOT_STARTUP_FRAMES).min(1.0);
    for (out, input) in output.iter_mut().zip(input) {
        *out = (wet * *out + dry * input) * ramp;
    }
}

/// Shared connection gains for a mixer slot, advanced once per frame across every speaker.
struct SlotMix<'a> {
    level: Option<f32>,
    measured: bool,
    live: bool,
    audible: bool,
    age: usize,
    channels: Option<usize>,
    period: u32,
    wet: &'a mut ParameterRamp,
    dry: &'a mut ParameterRamp,
}
impl SlotMix<'_> {
    fn finish(&mut self, output: &mut [f32], input: &[f32], frame: usize) {
        let Some(level) = self.level else { return };
        if level == 0.0
            && self.measured
            && (!self.live || (self.wet.value == 0.0 && self.dry.value == 1.0))
        {
            output.copy_from_slice(input);
            return;
        }
        let audible = self.audible
            && (self.channels != Some(1)
                || ParameterRamp::gain_change_audible(0.0, level, SLOT_TRANSITION_FRAMES, 1));
        let wet = if audible { level } else { 0.0 };
        let dry = (1.0 - level).max(-1.0);
        let (wet, dry) = if self.live {
            match self.channels {
                Some(channels) => (
                    self.wet.gain_period(
                        level,
                        SLOT_TRANSITION_FRAMES,
                        channels,
                        (self.age + frame) % self.period as usize == 0,
                    ),
                    self.dry.gain_period(
                        dry,
                        SLOT_TRANSITION_FRAMES,
                        channels,
                        (self.age + frame) % self.period as usize == 0,
                    ),
                ),
                None => (
                    self.wet.gain(level, SLOT_TRANSITION_FRAMES),
                    self.dry.gain(dry, SLOT_TRANSITION_FRAMES),
                ),
            }
        } else {
            (wet, dry)
        };
        if self.channels.is_some() && self.live {
            for (out, input) in output.iter_mut().zip(input) {
                *out = wet * *out + dry * input;
            }
        } else if self.channels.is_some() && (wet == 1.0 || dry == 1.0) {
            let startup = ((self.age + frame) as f32 / SLOT_STARTUP_FRAMES).min(1.0);
            let wet = if wet == 1.0 { wet } else { wet * startup };
            let dry = if dry == 1.0 { dry } else { dry * startup };
            for (out, input) in output.iter_mut().zip(input) {
                *out = wet * *out + dry * input;
            }
        } else {
            slot_blend(output, input, wet, dry, self.age + frame);
        }
    }
}

/// Live DSP runtime for one native AudioMixer plugin effect instance.
///
/// All buffers (`in_buf`, `out_buf`, and the plugin instance's pinned `sidechain_buffer`) are
/// pre-allocated on the control thread for `config.buffer_size * config.output_channels()` so
/// audio-thread processing performs zero allocations and always invokes `process` with whole
/// DSP buffers of `config.buffer_size` frames.
struct NativePluginRuntime {
    instance: PluginInstance,
    applied_params: Vec<f32>,
    in_buf: Vec<f32>,
    out_buf: Vec<f32>,
    dsp_tick: u64,
    dsp_frames: usize,
    channels: usize,
    sample_rate: u32,
}

impl NativePluginRuntime {
    fn new(def: Arc<plugin::EffectDef>, config: &MixerConfig, params: &[f32]) -> Option<Self> {
        let mut instance = PluginInstance::new(def.clone(), InstanceKind::MixerEffect, config)?;
        let dsp_frames = config.buffer_size.max(1) as usize;
        let channels = config.output_channels().max(1);
        let num_params = def.num_parameters as usize;
        let mut applied_params = Vec::with_capacity(num_params);
        for i in 0..num_params {
            let raw = params
                .get(i)
                .copied()
                .unwrap_or_else(|| def.params.get(i).map_or(0.0, |p| p.default_value));
            let clamped = def.clamp_parameter(i, raw);
            let _ = instance.set_float(i as i32, clamped);
            applied_params.push(clamped);
        }
        Some(Self {
            instance,
            applied_params,
            in_buf: vec![0.0; dsp_frames * channels],
            out_buf: vec![0.0; dsp_frames * channels],
            dsp_tick: 0,
            dsp_frames,
            channels,
            sample_rate: config.sample_rate,
        })
    }

    fn matches_config(&self, name: &str, config: &MixerConfig) -> bool {
        self.instance.def().name == name
            && self.sample_rate == config.sample_rate
            && self.dsp_frames == config.buffer_size.max(1) as usize
            && self.channels == config.output_channels().max(1)
    }

    fn update_params(&mut self, params: &[f32]) {
        let num_params = self.instance.def().num_parameters as usize;
        for i in 0..num_params {
            let raw = params.get(i).copied().unwrap_or_else(|| {
                self.instance
                    .def()
                    .params
                    .get(i)
                    .map_or(0.0, |p| p.default_value)
            });
            let clamped = self.instance.def().clamp_parameter(i, raw);
            if self.applied_params.get(i).copied() != Some(clamped) {
                let _ = self.instance.set_float(i as i32, clamped);
                if i < self.applied_params.len() {
                    self.applied_params[i] = clamped;
                }
            }
        }
    }

    fn reset(&mut self) {
        self.instance.reset();
        self.instance.clear_sidechain();
        self.in_buf.fill(0.0);
        self.out_buf.fill(0.0);
        self.dsp_tick = 0;
    }
}

pub struct Effect {
    pub spec: EffectSpec,
    /// `spec.kind`, parsed once; None for a kind the mixer does not run (bypassed only).
    kind: Option<EffectKind>,
    stages: [Biquad; 2],
    lowpass: Lowpass,
    echo: Echo,
    reverb: Option<Box<SfxReverb>>,
    duck: Duck,
    compressor: Compressor,
    chorus: Option<Chorus>,
    flange: Option<Flange>,
    normalize: Normalize,
    pitch: Option<PitchShifter>,
    simple: SimpleFilter,
    eq: ParamEq,
    native: Option<NativePluginRuntime>,
    /// Frames since the effect started, for the slot's startup ramp.
    frames: u64,
    scratch: Vec<f32>,
    cutoff: f32,
    resonance: f32,
    rate: u32,
    gain: f32,
    gain_ramp: ParameterRamp,
    wet_ramp: ParameterRamp,
    dry_ramp: ParameterRamp,
    send_from: f32,
    send_ramp: ParameterRamp,
    send_frames: u32,
    buffer: u32,
    /// Channels of the output layout the group carries (see [`Effect::set_layout`]).
    layout: usize,
    channel_offset: usize,
}
impl Effect {
    fn initial_connection(spec: &EffectSpec, value: f32) -> ParameterRamp {
        let measured = spec.surround_effects_measured
            && spec.slot_wet_transitions_measured
            && (spec.native_plugin.is_some()
                || EffectKind::parse(&spec.kind)
                    .is_some_and(|kind| kind.static_wet() || kind == EffectKind::SfxReverb));
        ParameterRamp::new(if measured { 0.0 } else { value })
    }

    pub fn new(spec: EffectSpec, rate: u32, buffer: u32) -> anyhow::Result<Self> {
        let config = MixerConfig {
            sample_rate: rate,
            buffer_size: buffer,
            ..Default::default()
        };
        Self::new_with_plugin(spec, &config, None)
    }

    pub(crate) fn new_with_plugin(
        spec: EffectSpec,
        config: &MixerConfig,
        plugins: Option<&PluginRegistry>,
    ) -> anyhow::Result<Self> {
        let (rate, buffer) = (config.sample_rate, config.buffer_size);
        let mut effect = Self {
            spec: spec.clone(),
            kind: None,
            stages: Default::default(),
            lowpass: Default::default(),
            echo: Default::default(),
            reverb: None,
            duck: Duck::default(),
            compressor: Compressor::default(),
            chorus: None,
            flange: None,
            normalize: Normalize::default(),
            pitch: None,
            simple: SimpleFilter::default(),
            eq: ParamEq::default(),
            native: None,
            frames: 0,
            scratch: Vec::new(),
            cutoff: 5000.0,
            resonance: 1.0,
            rate,
            send_from: spec.send_level,
            send_ramp: ParameterRamp::new(0.0),
            send_frames: 0,
            gain_ramp: ParameterRamp::new(spec.gain),
            wet_ramp: Self::initial_connection(
                &spec,
                if spec.mix_audible {
                    spec.mix_level.unwrap_or(1.0)
                } else {
                    0.0
                },
            ),
            dry_ramp: Self::initial_connection(
                &spec,
                (1.0 - spec.mix_level.unwrap_or(1.0)).max(-1.0),
            ),
            buffer: buffer.max(1),
            layout: config.output_channels(),
            channel_offset: 0,
            gain: if spec.kind == EffectKind::Send.name() {
                spec.send_level
            } else {
                spec.gain
            },
        };
        effect.update_with_plugin(spec, config, plugins)?;
        Ok(effect)
    }

    pub fn update(&mut self, spec: EffectSpec, rate: u32, buffer: u32) -> anyhow::Result<()> {
        let config = MixerConfig {
            sample_rate: rate,
            buffer_size: buffer,
            ..Default::default()
        };
        self.update_with_plugin(spec, &config, None)
    }

    pub(crate) fn update_with_plugin(
        &mut self,
        spec: EffectSpec,
        config: &MixerConfig,
        plugins: Option<&PluginRegistry>,
    ) -> anyhow::Result<()> {
        let (rate, buffer) = (config.sample_rate, config.buffer_size);
        if spec.chorus.is_some()
            && self
                .chorus
                .as_ref()
                .is_none_or(|c| c.configuration() != (rate, buffer.max(1)))
        {
            self.chorus = Some(Chorus::new(rate, buffer)?);
        }
        if spec.flange.is_some()
            && self
                .flange
                .as_ref()
                .is_none_or(|c| c.configuration() != (rate, buffer.max(1)))
        {
            self.flange = Some(Flange::new(rate, buffer)?);
        }
        if let Some(parameters) = &spec.pitch_shifter {
            if self
                .pitch
                .as_ref()
                .is_none_or(|p| p.fft_size() != parameters.fft_size)
            {
                self.pitch = Some(PitchShifter::new(parameters.fft_size, 2));
            }
        }
        if let (Some(pitch), Some(parameters)) = (&mut self.pitch, &spec.pitch_shifter) {
            // Parameter side effects apply even when a zero-wet slot pauses audio processing.
            pitch.set_channel_limit(self.layout, parameters.max_channels);
            pitch.set_pitch(parameters.pitch);
        }
        if self.buffer != buffer.max(1)
            || self.spec.gain_ramp_measured != spec.gain_ramp_measured
            || self.spec.gain_immediate != spec.gain_immediate
        {
            self.gain_ramp = ParameterRamp::new(self.gain);
        }
        let kind = EffectKind::parse(&spec.kind).or_else(|| {
            spec.native_plugin
                .as_ref()
                .filter(|np| np.measured)
                .map(|_| EffectKind::NativePlugin)
        });
        if kind == Some(EffectKind::NativePlugin) {
            if let Some(np) = &spec.native_plugin {
                if let Some(rt) = &mut self.native
                    && rt.matches_config(&spec.kind, config)
                {
                    rt.update_params(&np.params);
                } else if let Some(def) = plugins.and_then(|p| p.find_mixer_effect(&spec.kind)) {
                    self.native = NativePluginRuntime::new(def, config, &np.params);
                } else {
                    self.native = None;
                }
            } else {
                self.native = None;
            }
        } else {
            self.native = None;
        }
        // The Echo takes its delay when one of its own parameters is submitted; an update for
        // another unit, the slot's wet level or the group is no submission for it.
        if kind == Some(EffectKind::Echo)
            && (spec.echo_parameters() != self.spec.echo_parameters()
                || rate != self.rate
                || self.echo.history.is_empty())
        {
            self.echo
                .tune(spec.delay, rate, spec.effect_transitions_measured)?;
        }
        if let Some(sfx) = &spec.sfx {
            let reverb = match &mut self.reverb {
                Some(reverb)
                    if reverb.configuration() == (rate, buffer.max(1))
                        && reverb.measured_response() == spec.effect_transitions_measured =>
                {
                    reverb
                }
                slot => {
                    let mut reverb = SfxReverb::with_measured_response(
                        rate,
                        buffer,
                        spec.effect_transitions_measured,
                    )?;
                    if spec.effect_transitions_measured {
                        reverb.enable_startup();
                    }
                    slot.insert(Box::new(reverb))
                }
            };
            // Measured parameter changes crossfade through one DSP buffer, as on zones
            // (tests/projects/audiodistortion live sfxreverb/reverbfilter controls).
            if spec.effect_transitions_measured {
                reverb.tune(sfx);
            } else {
                reverb.tune_immediate(sfx);
            }
        }
        if kind == Some(EffectKind::Send) && spec.send_level != self.spec.send_level {
            self.send_from = self.gain;
            self.send_frames = 0;
        }
        if spec.mix_level.is_some() {
            // Group processing splits at BLOCK; reserve also for direct DSP-buffer callers.
            self.scratch
                .resize(buffer.max(super::mixer::BLOCK as u32) as usize * 2, 0.0);
        }
        self.buffer = buffer.max(1);
        self.kind = kind;
        self.rate = rate;
        self.spec = spec;
        self.tune();
        Ok(())
    }
    /// Sets the output layout's channel count. Group effects learn it when they are created;
    /// a layout change (`AudioSettings.Reset`) recreates every group effect.
    pub(crate) fn set_layout(&mut self, channels: usize) {
        self.layout = channels;
        if self.measured_mono()
            && self.frames == 0
            && self.spec.mix_level.is_some_and(|level| {
                !ParameterRamp::gain_change_audible(0.0, level, SLOT_TRANSITION_FRAMES, 1)
            })
        {
            self.wet_ramp = ParameterRamp::new(0.0);
        }
        if let (Some(pitch), Some(parameters)) = (&mut self.pitch, &self.spec.pitch_shifter) {
            pitch.set_channel_limit(channels, parameters.max_channels);
        }
    }

    fn measured_mono(&self) -> bool {
        self.layout == 1 && self.spec.surround_effects_measured
    }

    pub(crate) fn set_channel_offset(&mut self, offset: usize) {
        self.channel_offset = offset;
    }

    /// A new empty unit for another channel pair of the same chain: it follows the delay this
    /// one applies, so a delay still waiting here reaches both on the same submission.
    pub(crate) fn mirror(&self, rate: u32, buffer: u32) -> anyhow::Result<Self> {
        let mut spec = self.spec.clone();
        if self.kind == Some(EffectKind::Echo) && !self.echo.history.is_empty() {
            spec.delay = self.echo.delay;
        }
        let mut effect = Self::new(spec, rate, buffer)?;
        effect.spec.delay = self.spec.delay;
        if effect.kind == Some(EffectKind::Echo) && effect.echo.delay != effect.spec.delay {
            effect.echo.reserve(effect.spec.delay)?;
        }
        // A crossfade still running here keeps delays waiting on the new pair too.
        effect.echo.crossfade = self.echo.crossfade;
        effect.echo.previous = effect.echo.read;
        Ok(effect)
    }

    /// A reconnected source component restarts empty like [`Effect::reset`], except that the
    /// Chorus sweep span continues and the resonant lowpass keeps its state: that unit has no
    /// restart of its own. Unity 6000.0.71f1, tests/projects/audiodistortion live bypass
    /// controls.
    pub fn restart(&mut self) {
        self.clear_state(true);
    }

    /// Forgets the histories and the parameter ramp, leaving the effect as [`Effect::new`] makes
    /// it at the current rate; the Echo takes the submitted delay even if it was still waiting.
    pub fn reset(&mut self) {
        self.clear_state(false);
    }

    fn clear_state(&mut self, restart: bool) {
        self.stages = Default::default();
        if !restart {
            self.lowpass = Default::default();
        }
        if restart {
            // A reconnected unit keeps its ring and the delay it applied, as the measured reset.
            self.echo.reset();
        } else {
            self.echo.renew(self.spec.delay);
        }
        if let Some(reverb) = &mut self.reverb {
            reverb.clear();
        }
        self.duck = Duck::default();
        self.compressor = Compressor::default();
        if let Some(chorus) = &mut self.chorus {
            if restart {
                chorus.restart();
            } else {
                chorus.clear();
            }
        }
        if let Some(flange) = &mut self.flange {
            flange.clear();
        }
        self.normalize = Normalize::default();
        if let Some(pitch) = &mut self.pitch {
            pitch.clear();
        }
        self.simple = SimpleFilter::default();
        self.eq.h = Default::default();
        if let Some(native) = &mut self.native {
            native.reset();
        }
        self.frames = 0;
        self.send_from = self.spec.send_level;
        self.send_ramp = ParameterRamp::new(0.0);
        self.send_frames = 0;
        self.gain_ramp = ParameterRamp::new(self.spec.gain);
        let level = self.spec.mix_level.unwrap_or(1.0);
        self.wet_ramp = Self::initial_connection(
            &self.spec,
            if self.spec.mix_audible
                && (!self.measured_mono()
                    || ParameterRamp::gain_change_audible(0.0, level, SLOT_TRANSITION_FRAMES, 1))
            {
                level
            } else {
                0.0
            },
        );
        self.dry_ramp = Self::initial_connection(
            &self.spec,
            (1.0 - self.spec.mix_level.unwrap_or(1.0)).max(-1.0),
        );
        if !restart {
            self.cutoff = 5000.0;
            self.resonance = 1.0;
        }
        self.gain = if self.kind == Some(EffectKind::Send) {
            self.spec.send_level
        } else {
            self.spec.gain
        };
        self.tune();
    }
    fn tune(&mut self) {
        match self.kind {
            Some(EffectKind::Lowpass) => self.lowpass.tune(self.cutoff, self.resonance, self.rate),
            Some(EffectKind::Highpass) => {
                self.stages[0].tune(true, self.cutoff, self.resonance, self.rate)
            }
            Some(EffectKind::ParamEq) => {
                if let Some(eq) = &self.spec.eq {
                    self.eq.tune(eq, self.rate);
                }
            }
            _ => {}
        }
    }
    pub(crate) fn kind(&self) -> Option<EffectKind> {
        self.kind
    }
    // Measured sample-by-sample slew: clamp the step to one percent of the endpoint sum.
    fn slew(current: f32, target: f32) -> f32 {
        let limit = (current.abs() + target.abs()) * 0.01;
        current + (target - current).clamp(-limit, limit)
    }
    // Unity 6000.0.71f1, audiodistortion filter_slews: cutoff changes by its
    // current value / 100 plus 10 Hz per sample; resonance changes by one per sample.
    fn filter_step(current: f32, target: f32, step: f32) -> f32 {
        if current < target {
            (current + step).min(target)
        } else if current > target {
            (current - step).max(target)
        } else {
            current
        }
    }
    /// Units that exchange signal between groups, in chain order: a Send adds a copy at its
    /// level to its target's sidechain, a Receive mixes its sidechain in and a Duck Volume
    /// ducks by it. Native ignores bypass on them (the Editor disallows it), and nothing reaches
    /// a sidechain during the mixer's first DSP block: `muted` leading frames of this chunk still
    /// belong to it. False for any other kind.
    pub fn process_routed(
        &mut self,
        samples: &mut [f32],
        sidechains: &mut HashMap<String, Vec<f32>>,
        muted: usize,
    ) -> bool {
        match self.kind {
            Some(EffectKind::Send) => {
                let target = self
                    .spec
                    .send_target
                    .as_ref()
                    .and_then(|t| sidechains.get_mut(t));
                if let Some(sidechain) = target {
                    let frames = samples.len() / 2;
                    let skip = muted.min(frames);
                    // tests/projects/mixerduck: a live level change interpolates linear gain
                    // across interleaved samples of one DSP block, starting at the preceding level.
                    for frame in skip..frames {
                        let position = self.send_frames.saturating_add(frame as u32);
                        for channel in 0..2 {
                            let gain = self.send_gain_at(position, channel);
                            let i = frame * 2 + channel;
                            sidechain[i] += samples[i] * gain;
                        }
                    }
                }
                self.send_frames = self
                    .send_frames
                    .saturating_add((samples.len() / 2) as u32)
                    .min(self.buffer);
                self.gain = self.send_gain_at(self.send_frames, 0);
            }
            Some(EffectKind::Receive) => {
                if let Some(sidechain) = sidechains.get(&self.spec.id) {
                    for (x, s) in samples.iter_mut().zip(sidechain) {
                        *x += s;
                    }
                }
            }
            Some(EffectKind::DuckVolume) => {
                // validate() requires the parameters for this kind.
                if let Some(duck) = &self.spec.duck {
                    let sidechain = sidechains.get(&self.spec.id).map(|s| &s[..samples.len()]);
                    self.duck.process(samples, sidechain, duck, self.rate);
                }
            }
            _ => return false,
        }
        self.frames = self.frames.saturating_add((samples.len() / 2) as u64);
        true
    }
    pub(crate) fn get_float_buffer(&mut self, name: &str, out: &mut [f32]) -> bool {
        if let Some(native) = &mut self.native {
            return native.instance.get_float_buffer(name, out);
        }
        false
    }

    /// Effects whose histories or detector are shared by all speakers.
    pub fn links_channels(&self) -> bool {
        matches!(
            self.kind,
            Some(EffectKind::Compressor | EffectKind::DuckVolume | EffectKind::NativePlugin)
        ) || (self.spec.surround_effects_measured
            && matches!(
                self.kind,
                Some(EffectKind::SfxReverb | EffectKind::Normalize | EffectKind::Send)
            ))
    }

    /// Runs a native AudioMixer DSP plugin synchronously over every channel of the output layout
    /// with zero extra block latency and zero audio-thread allocations.
    ///
    /// Matches Unity 6000.0.71f1 (`tests/projects/audionativedsp` `layout.*.mixer_fixed2ch`):
    /// `UnityAudioEffectDefinition::channels` is ignored and both `inchannels` and `outchannels`
    /// receive the output layout's channel count.
    #[allow(clippy::too_many_arguments)]
    pub(crate) fn process_native_plugin(
        &mut self,
        front: &mut [f32],
        extra: &mut [&mut [f32]],
        sidechains: &HashMap<String, Vec<f32>>,
        sidechain_lanes: &[HashMap<String, Vec<f32>>],
        bypass: bool,
        listener_matrix: [f32; 16],
    ) {
        let live = self.live_slot();
        let wet = self.spec.mix_level.filter(|_| !bypass && !self.spec.bypass);
        let Some(rt) = &mut self.native else {
            return;
        };
        if bypass || self.spec.bypass {
            rt.instance.clear_sidechain();
            return;
        }
        let n = front.len() / 2;
        let ch = rt.channels.max(1);
        let front_sc = sidechains.get(&self.spec.id).map(Vec::as_slice);
        let mut extra_sc: [Option<&[f32]>; MAX_EXTRA_PAIRS] = [None; MAX_EXTRA_PAIRS];
        for (pair, slot) in extra_sc.iter_mut().enumerate().take(extra.len()) {
            *slot = sidechain_lanes
                .get(pair)
                .and_then(|m| m.get(&self.spec.id))
                .map(Vec::as_slice);
        }
        let mut done = 0;
        while done < n {
            let take = (n - done).min(rt.dsp_frames);
            let samples = take * ch;
            for f in 0..take {
                let src_f = done + f;
                let base = f * ch;
                if ch == 1 {
                    rt.in_buf[base] = (front[src_f * 2] + front[src_f * 2 + 1]) * 0.5;
                } else {
                    rt.in_buf[base] = front[src_f * 2];
                    rt.in_buf[base + 1] = front[src_f * 2 + 1];
                    for c in 2..ch {
                        let pair = (c - 2) / 2;
                        let lane_pos = src_f * 2 + (c - 2) % 2;
                        rt.in_buf[base + c] = extra.get(pair).map_or(0.0, |lane| lane[lane_pos]);
                    }
                }
            }
            if let Some(sc_buf) = rt.instance.sidechain_buffer_mut() {
                for f in 0..take {
                    let src_f = done + f;
                    let base = f * ch;
                    if ch == 1 {
                        sc_buf[base] =
                            front_sc.map_or(0.0, |s| (s[src_f * 2] + s[src_f * 2 + 1]) * 0.5);
                    } else {
                        if let Some(s) = front_sc {
                            sc_buf[base] = s[src_f * 2];
                            sc_buf[base + 1] = s[src_f * 2 + 1];
                        } else {
                            sc_buf[base] = 0.0;
                            sc_buf[base + 1] = 0.0;
                        }
                        for c in 2..ch {
                            let pair = (c - 2) / 2;
                            let lane_pos = src_f * 2 + (c - 2) % 2;
                            sc_buf[base + c] = extra_sc[pair].map_or(0.0, |s| s[lane_pos]);
                        }
                    }
                }
            }
            if let Some(sd) = rt.instance.spatializer_data_mut() {
                sd.listenermatrix = listener_matrix;
            }
            let skip = live && wet == Some(0.0);
            if skip {
                rt.out_buf[..samples].copy_from_slice(&rt.in_buf[..samples]);
                rt.instance.clear_sidechain();
            } else {
                rt.out_buf[..samples].fill(0.0);
                let ok = rt.instance.process(
                    &mut rt.in_buf[..samples],
                    &mut rt.out_buf[..samples],
                    take as u32,
                    ch as i32,
                    ch as i32,
                    rt.dsp_tick,
                    plugin::state_flags::IS_PLAYING,
                );
                if !ok {
                    rt.out_buf[..samples].copy_from_slice(&rt.in_buf[..samples]);
                }
                rt.dsp_tick = rt.dsp_tick.saturating_add(take as u64);
            }
            if wet.is_some() {
                let mut mix = SlotMix {
                    level: wet,
                    measured: self.spec.slot_wet_measured,
                    live,
                    audible: self.spec.mix_audible,
                    age: self.frames as usize,
                    period: self.buffer,
                    channels: Some(ch),
                    wet: &mut self.wet_ramp,
                    dry: &mut self.dry_ramp,
                };
                for frame in 0..take {
                    let range = frame * ch..(frame + 1) * ch;
                    mix.finish(&mut rt.out_buf[range.clone()], &rt.in_buf[range], frame);
                }
            }
            for f in 0..take {
                let dst_f = done + f;
                let base = f * ch;
                if ch == 1 {
                    let out = rt.out_buf[base];
                    front[dst_f * 2] = out;
                    front[dst_f * 2 + 1] = out;
                } else {
                    front[dst_f * 2] = rt.out_buf[base];
                    front[dst_f * 2 + 1] = rt.out_buf[base + 1];
                    for c in 2..ch {
                        let pair = (c - 2) / 2;
                        let lane_pos = dst_f * 2 + (c - 2) % 2;
                        if let Some(lane) = extra.get_mut(pair) {
                            lane[lane_pos] = rt.out_buf[base + c];
                        }
                    }
                }
            }
            self.frames = self.frames.saturating_add(take as u64);
            done += take;
        }
    }
    /// A linked effect ([`Effect::links_channels`]) on every channel of a layout wider than
    /// stereo: `front` and the `extra` pairs, with each pair's sidechain blocks. A compressor
    /// shares its detector and gain; measured surround reverb shares its feedback network.
    pub fn process_linked(
        &mut self,
        front: &mut [f32],
        extra: &mut [&mut [f32]],
        sidechains: &mut HashMap<String, Vec<f32>>,
        sidechain_lanes: &mut [HashMap<String, Vec<f32>>],
        bypass: bool,
        muted: usize,
    ) {
        let frames = front.len() / 2;
        match self.kind {
            Some(EffectKind::Send) => {
                if let Some(target) = &self.spec.send_target {
                    let mut front_side = sidechains.get_mut(target);
                    let mut sides = sidechain_lanes.iter_mut();
                    let mut extra_sides: [Option<&mut Vec<f32>>; MAX_EXTRA_PAIRS] =
                        std::array::from_fn(|_| sides.next().and_then(|map| map.get_mut(target)));
                    for frame in 0..frames {
                        for channel in 0..self.layout {
                            let gain = self.send_ramp.next_retained(
                                self.spec.send_level,
                                self.buffer * self.layout as u32,
                            );
                            if frame < muted {
                                continue;
                            }
                            let (input, side) = if channel < 2 {
                                (front[frame * 2 + channel], &mut front_side)
                            } else {
                                (
                                    extra[(channel - 2) / 2][frame * 2 + channel % 2],
                                    &mut extra_sides[(channel - 2) / 2],
                                )
                            };
                            if let Some(side) = side {
                                side[frame * 2 + channel % 2] += input * gain;
                            }
                        }
                        if self.layout == 1
                            && let Some(side) = &mut front_side
                        {
                            side[frame * 2 + 1] = side[frame * 2];
                        }
                    }
                    self.gain = self.send_ramp.value;
                }
            }
            Some(EffectKind::Compressor) => {
                if bypass || self.spec.bypass {
                    return;
                }
                if let Some(spec) = &self.spec.compressor {
                    self.compressor.process_linked(
                        front,
                        extra,
                        spec,
                        self.rate,
                        self.spec.effect_transitions_measured,
                    );
                }
            }
            Some(EffectKind::DuckVolume) => {
                if let Some(duck) = &self.spec.duck {
                    let length = front.len();
                    let side = sidechains.get(&self.spec.id).map(|s| &s[..length]);
                    let sides: [&[f32]; MAX_EXTRA_PAIRS] = std::array::from_fn(|pair| {
                        sidechain_lanes
                            .get(pair)
                            .and_then(|lane| lane.get(&self.spec.id))
                            .map_or(&[][..], |s| &s[..length])
                    });
                    let count = extra.len().min(MAX_EXTRA_PAIRS);
                    self.duck.process_linked_channels(
                        front,
                        extra,
                        side,
                        &sides[..count],
                        duck,
                        self.rate,
                        if self.spec.surround_effects_measured {
                            self.layout
                        } else {
                            2
                        },
                    );
                }
            }
            Some(EffectKind::Normalize) => {
                if bypass || self.spec.bypass {
                    return;
                }
                let live = self.live_slot();
                let skip = live && self.spec.mix_level == Some(0.0);
                let mut mix = SlotMix {
                    level: self.spec.mix_level,
                    measured: self.spec.slot_wet_measured,
                    live,
                    audible: self.spec.mix_audible,
                    age: self.frames as usize,
                    period: self.buffer,
                    channels: self
                        .spec
                        .surround_effects_measured
                        .then_some(self.layout.max(1)),
                    wet: &mut self.wet_ramp,
                    dry: &mut self.dry_ramp,
                };
                if skip {
                    super::channels::process_frames(front, extra, self.layout, |output, frame| {
                        let mut input = [0.0; 8];
                        input[..output.len()].copy_from_slice(output);
                        mix.finish(output, &input[..output.len()], frame);
                    });
                } else if let Some(spec) = &self.spec.normalize {
                    self.normalize.process_linked_with(
                        front,
                        extra,
                        self.layout,
                        spec,
                        self.rate,
                        |output, input, frame| mix.finish(output, input, frame),
                    );
                }
            }
            Some(EffectKind::SfxReverb) => {
                self.process_shared_reverb(front, extra, bypass);
                return;
            }
            _ => return,
        }
        self.frames = self.frames.saturating_add(frames as u64);
    }
    /// One reverb network and one effect-slot wrapper across the complete speaker layout.
    pub(crate) fn process_shared_reverb(
        &mut self,
        front: &mut [f32],
        extra: &mut [&mut [f32]],
        bypass: bool,
    ) {
        if bypass || self.spec.bypass {
            return;
        }
        let live = self.live_slot();
        let skip = live && self.spec.mix_level == Some(0.0);
        if let Some(reverb) = &mut self.reverb {
            let mut mix = SlotMix {
                level: self.spec.mix_level,
                measured: self.spec.slot_wet_measured,
                live,
                audible: self.spec.mix_audible,
                age: self.frames as usize,
                period: self.buffer,
                channels: self
                    .spec
                    .surround_effects_measured
                    .then_some(self.layout.max(1)),
                wet: &mut self.wet_ramp,
                dry: &mut self.dry_ramp,
            };
            super::channels::process_frames(front, extra, self.layout, |output, frame| {
                let mut input = [0.0; 8];
                input[..output.len()].copy_from_slice(output);
                if !skip {
                    reverb.process_frame(output);
                }
                mix.finish(output, &input[..output.len()], frame);
            });
        }
        self.frames = self.frames.saturating_add((front.len() / 2) as u64);
    }

    fn send_gain_at(&self, position: u32, channel: usize) -> f32 {
        if position >= self.buffer {
            self.spec.send_level
        } else {
            self.send_from
                + (self.spec.send_level - self.send_from)
                    * ((position as f32 + channel as f32 * 0.5) / self.buffer as f32)
        }
    }
    fn live_slot(&self) -> bool {
        self.spec.slot_wet_transitions_measured
            && self.kind.is_some_and(|kind| {
                kind.static_wet()
                    || (kind == EffectKind::SfxReverb && self.spec.surround_effects_measured)
                    || kind == EffectKind::NativePlugin
            })
    }
    pub fn process(&mut self, samples: &mut [f32], bypass: bool) {
        let mono = self.measured_mono();
        if mono && self.kind == Some(EffectKind::SfxReverb) {
            self.process_shared_reverb(samples, &mut [], bypass);
            return;
        }
        let wet = self.spec.mix_level.filter(|_| !bypass && !self.spec.bypass);
        if wet.is_some() {
            self.scratch[..samples.len()].copy_from_slice(samples);
        }
        let live = self.live_slot();
        // A fully dry live slot skips the kernel while its gains can still be finishing.
        if !(live && wet == Some(0.0)) {
            self.process_effect(samples, bypass);
        }
        if mono && self.kind == Some(EffectKind::Chorus) {
            super::channels::retain_mono(samples);
        }
        if wet.is_some() {
            let mut mix = SlotMix {
                level: wet,
                measured: self.spec.slot_wet_measured,
                live,
                audible: self.spec.mix_audible,
                age: self.frames as usize,
                period: self.buffer,
                channels: self
                    .spec
                    .surround_effects_measured
                    .then_some(self.layout.max(1)),
                wet: &mut self.wet_ramp,
                dry: &mut self.dry_ramp,
            };
            for (frame, (output, input)) in samples
                .chunks_exact_mut(2)
                .zip(self.scratch.chunks_exact(2))
                .enumerate()
            {
                mix.finish(output, input, frame);
            }
        }
        if !bypass && !self.spec.bypass {
            self.frames = self.frames.saturating_add((samples.len() / 2) as u64);
        }
    }

    pub fn is_attenuation_steady(&self) -> bool {
        if self.kind != Some(EffectKind::Attenuation) {
            return false;
        }
        let measured_ramp = self.spec.gain_ramp_measured && !self.spec.gain_immediate;
        self.gain == self.spec.gain && (!measured_ramp || self.gain_ramp.is_steady(self.spec.gain))
    }

    pub fn steady_state(&self) -> (u64, u32) {
        (self.frames, self.gain_ramp.position())
    }

    pub fn restore_steady_state(&mut self, frames: u64, ramp_position: u32) {
        self.frames = frames;
        self.gain_ramp.set_position(ramp_position);
    }

    fn advance_attenuation_only(&mut self, frames: usize, bypass: bool) {
        if self.kind != Some(EffectKind::Attenuation) {
            return;
        }
        let measured_ramp = self.spec.gain_ramp_measured && !self.spec.gain_immediate;
        if measured_ramp {
            self.gain_ramp
                .advance_by(self.spec.gain, self.buffer, frames);
            self.gain = self.gain_ramp.value;
        } else {
            self.gain = self.spec.gain;
        }
        if !bypass && !self.spec.bypass {
            self.frames = self.frames.saturating_add(frames as u64);
        }
    }
    fn process_effect(&mut self, samples: &mut [f32], bypass: bool) {
        let Some(kind) = self.kind else { return };
        if kind == EffectKind::Attenuation {
            let from = self.gain;
            let frames = samples.len() / 2;
            let measured_ramp = self.spec.gain_ramp_measured && !self.spec.gain_immediate;
            for (frame, stereo) in samples.chunks_exact_mut(2).enumerate() {
                let gain = if self.spec.gain_immediate {
                    self.spec.gain
                } else if measured_ramp {
                    self.gain_ramp.next(self.spec.gain, self.buffer)
                } else {
                    from + (self.spec.gain - from) * (frame + 1) as f32 / frames as f32
                };
                for x in stereo {
                    *x *= gain;
                }
            }
            self.gain = if measured_ramp {
                self.gain_ramp.value
            } else {
                self.spec.gain
            };
        } else if kind == EffectKind::Echo {
            if !bypass && !self.spec.bypass {
                self.echo.process(samples, &self.spec);
            }
        } else if kind.bypass_keeps_state() {
            // A bypassed unit keeps its state; resuming after bypass is unmeasured.
            if bypass || self.spec.bypass {
                return;
            }
            // An active unit has its parameters (validate_in_group), and its kernel exists.
            let rate = self.rate;
            match kind {
                EffectKind::Compressor => {
                    if let Some(spec) = &self.spec.compressor {
                        self.compressor.process_linked(
                            samples,
                            &mut [],
                            spec,
                            rate,
                            self.spec.effect_transitions_measured,
                        );
                    }
                }
                EffectKind::ParamEq => self.eq.process(samples),
                EffectKind::Distortion => {
                    if let Some(level) = self.spec.distortion {
                        distortion(samples, level);
                    }
                }
                EffectKind::PitchShifter => {
                    if let (Some(pitch), Some(spec)) = (&mut self.pitch, &self.spec.pitch_shifter) {
                        pitch.process(samples, spec, rate, self.layout);
                    }
                }
                EffectKind::Normalize => {
                    if let Some(spec) = &self.spec.normalize {
                        self.normalize.process(samples, spec, rate);
                    }
                }
                EffectKind::Flange => {
                    if let (Some(flange), Some(spec)) = (&mut self.flange, &self.spec.flange) {
                        flange.process(samples, spec);
                    }
                }
                EffectKind::Chorus => {
                    if let (Some(chorus), Some(spec)) = (&mut self.chorus, &self.spec.chorus) {
                        chorus.process_pair(
                            samples,
                            spec,
                            if self.spec.surround_effects_measured {
                                self.channel_offset
                            } else {
                                0
                            },
                        );
                    }
                }
                _ => self.simple.process(
                    samples,
                    kind == EffectKind::HighpassSimple,
                    self.spec.cutoff,
                    rate,
                ),
            }
        } else if let Some(reverb) = &mut self.reverb {
            if !bypass && !self.spec.bypass {
                reverb.process(samples);
            }
        } else if kind.fades_in_when_active() && !bypass && !self.spec.bypass {
            for stereo in samples.chunks_exact_mut(2) {
                let cutoff_target = self.spec.cutoff.clamp(10.0, 22000.0);
                let resonance_target = self.spec.resonance.clamp(1.0, 10.0);
                let (cutoff, resonance) = if self.spec.effect_transitions_measured {
                    const CUTOFF_DIVISOR: f32 = 100.0;
                    const CUTOFF_OFFSET_HZ: f32 = 10.0;
                    const RESONANCE_STEP: f32 = 1.0;
                    (
                        Self::filter_step(
                            self.cutoff,
                            cutoff_target,
                            self.cutoff / CUTOFF_DIVISOR + CUTOFF_OFFSET_HZ,
                        ),
                        Self::filter_step(self.resonance, resonance_target, RESONANCE_STEP),
                    )
                } else {
                    (
                        Self::slew(self.cutoff, cutoff_target),
                        Self::slew(self.resonance, resonance_target),
                    )
                };
                if cutoff != self.cutoff || resonance != self.resonance {
                    self.cutoff = cutoff;
                    self.resonance = resonance;
                    self.tune();
                }
                for (channel, x) in stereo.iter_mut().enumerate() {
                    *x = if kind == EffectKind::Lowpass {
                        self.lowpass.sample(*x, channel)
                    } else {
                        self.stages[0].sample(*x, channel, true)
                    };
                }
            }
        }
    }
}

/// An extra channel pair of a group in a layout wider than stereo: its block and its own
/// instances of the group's effects, with the same parameters.
pub struct GroupLane {
    pub buffer: Vec<f32>,
    pub effects: Vec<Effect>,
}

pub struct GroupNode {
    pub spec: GroupSpec,
    pub effects: Vec<Effect>,
    pub buffer: Vec<f32>,
    /// One per extra channel pair of the output layout (see `MixerConfig::extra_pairs`).
    pub lanes: Vec<GroupLane>,
    pub rendered: usize,
    pub input_fade: bool,
    pub suspended: bool,
    pub last_active: u64,
    pub energy: f64,
}
impl GroupNode {
    pub fn update(
        &mut self,
        spec: GroupSpec,
        config: &MixerConfig,
        plugins: Option<&PluginRegistry>,
    ) -> anyhow::Result<()> {
        let (rate, buffer) = (config.sample_rate, config.buffer_size);
        for effect in &spec.effects {
            effect.validate(rate, buffer)?;
        }
        self.effects = sync_effects(
            std::mem::take(&mut self.effects),
            &spec.effects,
            config,
            plugins,
        )?;
        let block = self.buffer.len();
        self.lanes.truncate(config.extra_pairs());
        while self.lanes.len() < config.extra_pairs() {
            self.lanes.push(GroupLane {
                buffer: vec![0.0; block],
                effects: Vec::new(),
            });
        }
        for (pair, lane) in self.lanes.iter_mut().enumerate() {
            // Extra channel pairs never create duplicate native plugin instances: native plugins
            // run once across all layout channels on `self.effects`.
            lane.effects = sync_effects(
                std::mem::take(&mut lane.effects),
                &spec.effects,
                config,
                None,
            )?;
            for effect in &mut lane.effects {
                effect.set_channel_offset((pair + 1) * 2);
            }
        }
        let mut after_attenuation = false;
        self.input_fade = self.effects.iter().any(|effect| {
            let Some(kind) = effect.kind() else {
                return false;
            };
            after_attenuation |= kind == EffectKind::Attenuation;
            // The static wet wrapper before Attenuation supplies the startup fade itself.
            // Moving it after Attenuation retains the group's input fade as well.
            let wet_before_attenuation = effect.spec.slot_wet_measured
                && effect.spec.mix_level.is_some()
                && !after_attenuation;
            !wet_before_attenuation
                && (kind.fades_in_when_bypassed()
                    || (after_attenuation && kind.fades_in_after_attenuation())
                    || (!spec.bypass && !effect.spec.bypass && kind.fades_in_when_active()))
        });
        self.spec = spec;
        Ok(())
    }
}

impl GroupNode {
    pub fn has_native_plugin(&self) -> bool {
        self.effects
            .iter()
            .any(|e| e.kind() == Some(EffectKind::NativePlugin))
    }

    /// True when this group's output is observed or holds any effect with audio history/routing
    /// beyond memoryless Attenuation.
    pub fn needs_mix(&self) -> bool {
        self.spec.observe
            || self
                .effects
                .iter()
                .any(|e| e.kind() != Some(EffectKind::Attenuation) || e.spec.mix_level.is_some())
    }

    /// True when every effect in this group and its extra surround lanes is a settled Attenuation.
    pub fn is_attenuation_steady(&self) -> bool {
        self.effects.iter().all(Effect::is_attenuation_steady)
            && self
                .lanes
                .iter()
                .all(|lane| lane.effects.iter().all(Effect::is_attenuation_steady))
    }

    /// Advances an Attenuation-only group's gain ramps and frame counters by `frames` without
    /// touching PCM buffers.
    pub fn advance_attenuation_only(&mut self, frames: usize) {
        let bypass = self.spec.bypass;
        for effect in &mut self.effects {
            effect.advance_attenuation_only(frames, bypass);
        }
        for lane in &mut self.lanes {
            for effect in &mut lane.effects {
                effect.advance_attenuation_only(frames, bypass);
            }
        }
    }

    pub fn ensure_buffer_frames(&mut self, frames: usize) {
        let len = frames * 2;
        if self.buffer.len() < len {
            self.buffer.resize(len, 0.0);
        }
        for lane in &mut self.lanes {
            if lane.buffer.len() < len {
                lane.buffer.resize(len, 0.0);
            }
        }
    }

    /// The group's effects on its front pair and its extra pairs for `n` frames. Linked
    /// effects run once over every channel; every other effect runs on each pair with that
    /// pair's own instance. `sidechain_lanes` are the extra pairs' sidechain blocks.
    pub fn process_effects(
        &mut self,
        n: usize,
        sidechains: &mut HashMap<String, Vec<f32>>,
        sidechain_lanes: &mut [HashMap<String, Vec<f32>>],
        muted: usize,
        listener_matrix: [f32; 16],
    ) {
        let Self {
            spec,
            effects,
            buffer,
            lanes,
            ..
        } = self;
        let bypass = spec.bypass;
        let pairs = lanes.len().min(MAX_EXTRA_PAIRS);
        for (index, effect) in effects.iter_mut().enumerate() {
            let front = &mut buffer[..n * 2];
            if effect.kind() == Some(EffectKind::NativePlugin) {
                let mut lane_buffers = lanes.iter_mut();
                let mut extra: [&mut [f32]; MAX_EXTRA_PAIRS] = std::array::from_fn(|_| {
                    lane_buffers
                        .next()
                        .map_or(&mut [][..], |lane| &mut lane.buffer[..n * 2])
                });
                effect.process_native_plugin(
                    front,
                    &mut extra[..pairs],
                    sidechains,
                    sidechain_lanes,
                    bypass,
                    listener_matrix,
                );
                continue;
            }
            if (effect.layout >= 2 || effect.measured_mono()) && effect.links_channels() {
                let mut lane_buffers = lanes.iter_mut();
                let mut extra: [&mut [f32]; MAX_EXTRA_PAIRS] = std::array::from_fn(|_| {
                    lane_buffers
                        .next()
                        .map_or(&mut [][..], |lane| &mut lane.buffer[..n * 2])
                });
                effect.process_linked(
                    front,
                    &mut extra[..pairs],
                    sidechains,
                    sidechain_lanes,
                    bypass,
                    muted,
                );
                continue;
            }
            if !effect.process_routed(front, sidechains, muted) {
                effect.process(front, bypass);
            }
            for (lane, sidechains) in lanes.iter_mut().zip(sidechain_lanes.iter_mut()) {
                let samples = &mut lane.buffer[..n * 2];
                let effect = &mut lane.effects[index];
                if !effect.process_routed(samples, sidechains, muted) {
                    effect.process(samples, bypass);
                }
            }
        }
    }
}

/// The effects of `specs` in order: one matching an `old` effect by identity and kind keeps
/// its state and takes the new parameters; a new one starts empty in the output layout.
fn sync_effects(
    mut old: Vec<Effect>,
    specs: &[EffectSpec],
    config: &MixerConfig,
    plugins: Option<&PluginRegistry>,
) -> anyhow::Result<Vec<Effect>> {
    specs
        .iter()
        .map(|s| {
            if let Some(index) = old
                .iter()
                .position(|e| e.spec.id == s.id && e.spec.kind == s.kind)
            {
                let mut effect = old.remove(index);
                effect.update_with_plugin(s.clone(), config, plugins)?;
                Ok(effect)
            } else {
                let mut effect = Effect::new_with_plugin(s.clone(), config, plugins)?;
                effect.set_layout(config.output_channels());
                Ok(effect)
            }
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A committed reference capture's raw f32 samples, by path under tests/projects.
    fn reference_f32(path: &str) -> Vec<f32> {
        use std::io::Read;
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects")
            .join(path);
        let mut bytes = Vec::new();
        flate2::read::GzDecoder::new(std::fs::File::open(path).unwrap())
            .read_to_end(&mut bytes)
            .unwrap();
        bytes
            .chunks_exact(4)
            .map(|b| f32::from_le_bytes(b.try_into().unwrap()))
            .collect()
    }

    /// The audiodistortion live probe's noise: one value per interleaved sample.
    fn live_noise_values() -> impl Iterator<Item = f32> {
        let mut seed = 12345_u32;
        std::iter::repeat_with(move || {
            seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
            ((seed >> 18) as i32 - 8192) as f32 / 32768.0
        })
    }

    #[test]
    fn mono_chorus_matches_the_recorded_first_tap_across_partial_blocks() {
        for rate in [48000, 44100] {
            let read = |name: &str| -> Vec<f32> {
                reference_f32(&format!(
                    "audiopitch/Reference/unity-6000.0.71f1/mono/rate-{rate}/context_monofx_1_{name}.master.f32.gz"
                ))
            };
            let input = read("dry_mono_clip");
            let reference = read("chorus_full");
            let spec: EffectSpec = serde_json::from_value(serde_json::json!({
                "id": "mono", "kind": "Chorus", "surroundEffectsMeasured": true,
                "slotWetMeasured": true, "slotWetTransitionsMeasured": true,
                "effectTransitionsMeasured": true, "mixLevel": 1.0,
                "chorus": { "dry": 0.2, "wet1": 0.2, "wet2": 0.5, "wet3": 0.9, "delay": 11.0, "rate": 3.0, "depth": 0.7 }
            })).unwrap();
            let mut effect = Effect::new(spec.clone(), rate, 1024).unwrap();
            effect.set_layout(1);
            let scratch = effect.scratch.as_ptr();
            for (block, samples) in input.chunks(97).enumerate() {
                let mut pair: Vec<f32> = samples.iter().flat_map(|&x| [x, x]).collect();
                effect.process(&mut pair, false);
                for (frame, values) in pair.chunks_exact(2).enumerate() {
                    let expected = reference[block * 97 + frame];
                    assert_eq!(values[0], values[1]);
                    assert!(
                        (values[0] - expected).abs() <= 0.00002 + expected.abs() * 0.0002,
                        "{rate}/{}: {} != {expected}",
                        block * 97 + frame,
                        values[0]
                    );
                }
                assert_eq!(scratch, effect.scratch.as_ptr());
            }
            // Other releases retain their existing two-lane processing until measured.
            let mut legacy = spec;
            legacy.surround_effects_measured = false;
            let mut legacy = Effect::new(legacy, rate, 1024).unwrap();
            legacy.set_layout(1);
            let mut pair: Vec<f32> = input.iter().take(4096).flat_map(|&x| [x, x]).collect();
            for block in pair.chunks_mut(1024 * 2) {
                legacy.process(block, false);
            }
            assert!(pair.chunks_exact(2).any(|v| v[0] != v[1]));
        }
    }

    #[test]
    fn mono_static_wet_admission_is_limited_to_the_measured_profile() {
        for kind in [
            "Normalize",
            "Pitch Shifter",
            "Distortion",
            "Chorus",
            "Flange",
        ] {
            let mut spec: EffectSpec = serde_json::from_value(serde_json::json!({
                "id": "mono", "kind": kind, "surroundEffectsMeasured": true,
                "slotWetMeasured": true, "mixLevel": 0.5, "distortion": 0.7,
                "normalize": { "fade": 50.0, "lowest": 0.01, "maximum": 10.0 },
                "pitchShifter": { "pitch": 0.75 },
                "chorus": { "dry": 0.2, "wet1": 0.2, "wet2": 0.5, "wet3": 0.9, "delay": 11.0, "rate": 3.0, "depth": 0.7 },
                "flange": { "dry": 0.45, "wet": 0.55, "depth": 1.0, "rate": 0.1 }
            })).unwrap();
            for rate in [48000, 44100] {
                let config = MixerConfig {
                    sample_rate: rate,
                    speaker_mode: speaker_mode::MONO,
                    ..Default::default()
                };
                spec.validate_in_group(&config, false).unwrap();
                spec.surround_effects_measured = false;
                assert!(spec.validate_in_group(&config, false).is_err());
                spec.surround_effects_measured = true;
                assert!(
                    spec.validate_in_group(
                        &MixerConfig {
                            buffer_size: 512,
                            ..config
                        },
                        false
                    )
                    .is_err()
                );
            }
        }
    }

    #[test]
    fn prologic_fallback_admission_is_limited_to_the_measured_profile() {
        for kind in ["Normalize", "Pitch Shifter", "Distortion"] {
            let mut spec: EffectSpec = serde_json::from_value(serde_json::json!({
                "id": "fallback", "kind": kind, "surroundEffectsMeasured": true,
                "slotWetMeasured": true, "mixLevel": 0.5, "distortion": 0.7,
                "normalize": { "fade": 50.0, "lowest": 0.01, "maximum": 10.0 },
                "pitchShifter": { "pitch": 0.75 }
            }))
            .unwrap();
            for rate in [48000, 44100] {
                let config = MixerConfig {
                    sample_rate: rate,
                    speaker_mode: speaker_mode::PROLOGIC,
                    ..Default::default()
                };
                spec.validate_in_group(&config, false).unwrap();
                spec.surround_effects_measured = false;
                assert!(spec.validate_in_group(&config, false).is_err());
                spec.surround_effects_measured = true;
            }
            for (rate, buffer) in [(32000, 256), (48000, 512), (96000, 2048)] {
                let config = MixerConfig {
                    sample_rate: rate,
                    buffer_size: buffer,
                    speaker_mode: speaker_mode::PROLOGIC,
                    ..Default::default()
                };
                assert!(spec.validate_in_group(&config, false).is_err());
            }
        }
    }

    #[test]
    fn wide_output_admission_is_limited_to_the_measured_grid() {
        for kind in ["Normalize", "Pitch Shifter"] {
            let mut spec: EffectSpec = serde_json::from_value(serde_json::json!({
                "id": "output", "kind": kind, "surroundEffectsMeasured": true,
                "slotWetMeasured": true, "mixLevel": 0.5,
                "normalize": { "fade": 50.0, "lowest": 0.01, "maximum": 10.0 },
                "pitchShifter": { "pitch": 0.75 }
            }))
            .unwrap();
            for mode in [
                speaker_mode::STEREO,
                speaker_mode::QUAD,
                speaker_mode::SURROUND,
                speaker_mode::MODE_5POINT1,
                speaker_mode::MODE_7POINT1,
            ] {
                for rate in ADDITIONAL_OUTPUT_RATES {
                    for buffer in ADDITIONAL_OUTPUT_BUFFERS {
                        let config = MixerConfig {
                            sample_rate: rate,
                            buffer_size: buffer,
                            speaker_mode: mode,
                            ..Default::default()
                        };
                        if matches!((rate, buffer), (32000, 340) | (48000, 256)) {
                            assert!(spec.validate_in_group(&config, false).is_err());
                            continue;
                        }
                        spec.validate_in_group(&config, false).unwrap();
                        spec.surround_effects_measured = false;
                        let legacy_stereo = matches!(rate, 48000 | 44100)
                            && buffer == 1024
                            && mode == speaker_mode::STEREO;
                        assert_eq!(
                            spec.validate_in_group(&config, false).is_ok(),
                            legacy_stereo
                        );
                        spec.surround_effects_measured = true;
                    }
                }
            }
            for (rate, buffer, mode) in [
                (22050, 512, speaker_mode::STEREO),
                (88200, 256, speaker_mode::QUAD),
                (48000, 384, speaker_mode::STEREO),
                (32000, 256, speaker_mode::MONO),
                (96000, 2048, speaker_mode::PROLOGIC),
            ] {
                let config = MixerConfig {
                    sample_rate: rate,
                    buffer_size: buffer,
                    speaker_mode: mode,
                    ..Default::default()
                };
                assert!(
                    spec.validate_in_group(&config, false).is_err(),
                    "{kind}: {rate}/{buffer}/{mode}"
                );
            }
        }
    }

    #[test]
    fn send_slope_visits_active_speakers_in_order_across_partial_blocks() {
        for channels in [1, 2, 5, 8] {
            let spec: EffectSpec = serde_json::from_value(serde_json::json!({
                "id": "send", "kind": "Send", "sendTarget": "return", "sendLevel": 1.0,
                "surroundEffectsMeasured": true,
            }))
            .unwrap();
            let mut effect = Effect::new(spec.clone(), 32000, 97).unwrap();
            effect.set_layout(channels);
            let mut silent = [0.0; 97 * 2];
            let mut rear = [[0.0; 97 * 2]; MAX_EXTRA_PAIRS];
            let mut extra: Vec<&mut [f32]> = rear[..(channels - 1) / 2]
                .iter_mut()
                .map(|pair| &mut pair[..])
                .collect();
            effect.process_linked(
                &mut silent,
                &mut extra,
                &mut HashMap::new(),
                &mut [],
                false,
                97,
            );
            let mut initial = 0.0;
            for _ in 0..97 * channels {
                initial += 1.0 / (97 * channels) as f32;
            }
            let mut changed = spec;
            changed.send_level = 0.25;
            effect.update(changed, 32000, 97).unwrap();
            let mut expected = initial;
            let step = (0.25 - expected) / (97 * channels) as f32;
            for frames in [17, 31, 49] {
                let mut front = vec![1.0; frames * 2];
                let mut buffers: Vec<Vec<f32>> = (0..(channels - 1) / 2)
                    .map(|_| vec![1.0; frames * 2])
                    .collect();
                let mut extra: Vec<&mut [f32]> =
                    buffers.iter_mut().map(Vec::as_mut_slice).collect();
                let mut side = HashMap::from([("return".into(), vec![0.0; frames * 2])]);
                let mut lanes: Vec<_> = (0..extra.len()).map(|_| side.clone()).collect();
                effect.process_linked(&mut front, &mut extra, &mut side, &mut lanes, false, 0);
                for frame in 0..frames {
                    for channel in 0..channels {
                        let values = if channel < 2 {
                            &side["return"]
                        } else {
                            &lanes[(channel - 2) / 2]["return"]
                        };
                        assert_eq!(values[frame * 2 + channel % 2], expected);
                        expected += step;
                    }
                    if channels == 1 {
                        assert_eq!(side["return"][frame * 2], side["return"][frame * 2 + 1]);
                    }
                    if channels > 2 && channels % 2 != 0 {
                        assert_eq!(lanes.last().unwrap()["return"][frame * 2 + 1], 0.0);
                    }
                }
            }
            // The following period starts from its accumulated endpoint, then corrects the error.
            let mut front = [1.0; 2];
            let mut rear = [[1.0; 2]; MAX_EXTRA_PAIRS];
            let mut extra: Vec<&mut [f32]> = rear[..(channels - 1) / 2]
                .iter_mut()
                .map(|pair| &mut pair[..])
                .collect();
            let mut side = HashMap::from([("return".into(), vec![0.0; 2])]);
            let mut lanes = vec![side.clone(); extra.len()];
            effect.process_linked(&mut front, &mut extra, &mut side, &mut lanes, false, 0);
            assert_eq!(side["return"][0], expected);
            assert!((side["return"][1] - 0.25).abs() < 0.0001);
        }
    }

    #[test]
    fn a_newly_enabled_lowpass_matches_the_recorded_first_audible_buffer() {
        let signal: Vec<f32> = live_noise_values().take(7 * 1024 * 2).collect();
        for rate in [48000, 44100] {
            let reference = reference_f32(&format!(
                "audiodistortion/Reference/unity-6000.0.71f1/live-rate-{rate}/life_swap_source.master.f32.gz"
            ));
            let spec: EffectSpec = serde_json::from_str(
                r#"{
                "id":"lowpass", "kind":"Lowpass", "cutoff":1700.0, "resonance":1.0,
                "effectTransitionsMeasured":true
            }"#,
            )
            .unwrap();
            for period in [97, 1024] {
                let mut effect = Effect::new(spec.clone(), rate, 1024).unwrap();
                let mut actual = signal[6 * 1024 * 2..].to_vec();
                for chunk in actual.chunks_mut(period * 2) {
                    effect.process(chunk, false);
                }
                for (i, value) in actual.iter().enumerate() {
                    let expected = reference[6 * 1024 * 2 + i];
                    assert!(
                        (value - expected).abs() <= 2e-5 + 2e-4 * expected.abs(),
                        "rate={rate} period={period} sample={i} {value} != {expected}"
                    );
                }
            }
        }
    }

    #[test]
    fn wet_transitions_survive_partial_chunks_and_repeated_descriptors() {
        for surround in [false, true] {
            for buffer in [32, 97, 1024] {
                let spec = |wet| {
                    serde_json::from_value::<EffectSpec>(serde_json::json!({
                "id": "live", "kind": "Distortion", "distortion": 0.5,
                "mixLevel": wet, "slotWetMeasured": true, "slotWetTransitionsMeasured": true,
                "effectTransitionsMeasured": true, "surroundEffectsMeasured": surround
            }))
            .unwrap()
                };
                let mut whole = Effect::new(spec(0.25), 44100, buffer).unwrap();
                let mut chunks = Effect::new(spec(0.25), 44100, buffer).unwrap();
                for target in [0.25, 0.5, 1.0, 0.0, 0.25] {
                    whole.update(spec(target), 44100, buffer).unwrap();
                    let mut a: Vec<f32> =
                        (0..2048).map(|i| (i % 31) as f32 / 128.0 - 0.125).collect();
                    let mut b = a.clone();
                    for part in a.chunks_mut(buffer as usize * 2) {
                        whole.process(part, false);
                    }
                    for part in b.chunks_mut(14) {
                        chunks.update(spec(target), 44100, buffer).unwrap();
                        chunks.process(part, false);
                    }
                    assert_eq!(a, b, "wet {target}");
                }
            }
        }
    }

    #[test]
    fn connection_period_phase_survives_long_running_effects() {
        for period in [32, 97] {
            let spec = |wet| {
                serde_json::from_value::<EffectSpec>(serde_json::json!({
                    "id": "long", "kind": "Distortion", "distortion": 0.5,
                    "mixLevel": wet, "slotWetMeasured": true,
                    "slotWetTransitionsMeasured": true, "surroundEffectsMeasured": true
                }))
                .unwrap()
            };
            let mut young = Effect::new(spec(0.25), 48000, period).unwrap();
            let mut old = Effect::new(spec(0.25), 48000, period).unwrap();
            young.process(&mut [0.125; 256], false);
            old.process(&mut [0.125; 256], false);
            old.frames += u64::from(period) * (u64::from(u32::MAX) + 1);
            young.update(spec(0.5), 48000, period).unwrap();
            old.update(spec(0.5), 48000, period).unwrap();
            let mut a = [0.125; 256];
            let mut b = a;
            young.process(&mut a, false);
            old.process(&mut b, false);
            assert_eq!(a, b);
            assert!(a.iter().any(|sample| *sample > 0.0));
        }
    }

    #[test]
    fn sfx_reverb_live_changes_wait_for_the_next_dsp_buffer_where_measured() {
        let spec = |dry: f32, measured: bool| {
            serde_json::from_value::<EffectSpec>(serde_json::json!({
                "id": "reverb", "kind": "SFX Reverb", "effectTransitionsMeasured": measured,
                "sfx": {
                    "dryLevel": dry, "room": -10000.0, "roomHf": 0.0, "decayTime": 1.0,
                    "decayHfRatio": 0.5, "reflections": -10000.0, "reflectDelay": 0.02,
                    "reverb": 0.0, "reverbDelay": 0.04, "diffusion": 100.0, "density": 100.0,
                    "hfReference": 5000.0, "roomLf": 0.0, "lfReference": 250.0
                }
            }))
            .unwrap()
        };
        let quieter = 10f32.powf(-600.0 / 2000.0);
        for measured in [false, true] {
            let mut effect = Effect::new(spec(0.0, measured), 48000, 1024).unwrap();
            let mut before = vec![0.25; 2 * 100];
            effect.process(&mut before, false);
            effect.update(spec(-600.0, measured), 48000, 1024).unwrap();
            // The rest of this DSP buffer, then the transition buffer.
            let mut rest = vec![0.25; 2 * (924 + 1024)];
            effect.process(&mut rest, false);
            let ratio = |frame: usize| rest[2 * frame] / before[0];
            if measured {
                // Changes wait for the next DSP buffer, where they transition (Unity
                // 6000.0.71f1, tests/projects/audiodistortion live sfxreverb_*_set).
                assert!((0..924).all(|frame| ratio(frame) == 1.0));
                assert!((ratio(924 + 1023) - quieter).abs() < 1e-6);
            } else {
                // Unmeasured profiles keep immediate application.
                assert!((ratio(0) - quieter).abs() < 1e-6);
            }
        }
    }

    #[test]
    fn attenuation_parameter_submission_applies_across_the_whole_packet() {
        for packet in [64, 256, 480, 1024] {
            for immediate in [false, true] {
                let spec = |gain| {
                    serde_json::from_value::<EffectSpec>(serde_json::json!({
                        "id": "level", "kind": "Attenuation", "gain": gain,
                        "gainImmediate": immediate
                    }))
                    .unwrap()
                };
                let mut effect = Effect::new(spec(1.0), 48000, 1024).unwrap();
                let mut samples = vec![1.0; packet * 2];
                effect.process(&mut samples, false);
                for gain in [0.5, 0.25, 0.0] {
                    effect.update(spec(gain), 48000, 1024).unwrap();
                    samples.fill(1.0);
                    effect.process(&mut samples, false);
                    if immediate {
                        assert!(samples.iter().all(|v| *v == gain));
                    } else {
                        assert!(samples[0] > gain);
                        assert_eq!(samples[packet * 2 - 1], gain);
                    }
                }
            }
        }
    }

    #[test]
    fn interior_attenuation_carries_its_accumulated_gain_between_buffers() {
        // mixerduck/control_volume_nosend, first changing block at 48000 Hz.
        let spec = |gain| {
            serde_json::from_value::<EffectSpec>(serde_json::json!({
                "id": "level", "kind": "Attenuation", "gain": gain,
                "gainRampMeasured": true
            }))
            .unwrap()
        };
        let mut effect = Effect::new(spec(1.0), 48000, 1024).unwrap();
        effect.update(spec(0.644_302_37), 48000, 1024).unwrap();
        let mut samples = vec![1.0; 2048];
        for right in samples.iter_mut().skip(1).step_by(2) {
            *right = -0.5;
        }
        effect.process(&mut samples, false);
        assert_eq!(&samples[..4], &[1.0, -0.5, 0.999_652_6, -0.499_826_3]);
        assert_eq!(samples[2046], 0.644_634_5);
        assert_eq!(samples[2047], -0.322_317_24);
        // A different target starts from the preceding accumulated gain, including rounding.
        effect.update(spec(0.415_118_93), 48000, 1024).unwrap();
        samples.fill(1.0);
        effect.process(&mut samples, false);
        assert_eq!(samples[0], 0.644_287_1);
        assert_eq!(samples[2046], 0.415_335_2);
        // An unchanged request is held exactly on the next DSP buffer.
        samples.fill(1.0);
        effect.process(&mut samples, false);
        assert!(samples.iter().all(|gain| *gain == 0.415_118_93));
        // A different packet size and increasing gain retain the same first-frame rule.
        effect.update(spec(1.0), 44100, 256).unwrap();
        let mut shorter = vec![1.0; 512];
        effect.process(&mut shorter, false);
        assert_eq!(shorter[0], 0.415_118_93);
        assert!(shorter[510] > shorter[0] && shorter[510] < 1.0);
    }

    #[test]
    fn measured_attenuation_ramp_is_independent_of_render_chunk_boundaries() {
        let spec = |gain| {
            serde_json::from_value::<EffectSpec>(serde_json::json!({
                "id": "level", "kind": "Attenuation", "gain": gain,
                "gainRampMeasured": true
            }))
            .unwrap()
        };
        for bypass in [false, true] {
            let render = |chunks: &[usize]| {
                let mut effect = Effect::new(spec(1.0), 48000, 1024).unwrap();
                effect.update(spec(0.644_302_37), 48000, 1024).unwrap();
                let mut output = vec![1.0; 4096];
                let mut offset = 0;
                for &frames in chunks {
                    effect.process(&mut output[offset..offset + frames * 2], bypass);
                    offset += frames * 2;
                }
                assert_eq!(offset, output.len());
                output
            };
            let whole = render(&[1024, 1024]);
            assert_eq!(render(&[256; 8]), whole);
            assert_eq!(render(&[63, 1, 192, 256, 512, 480, 480, 64]), whole);
            assert_eq!(whole[2048], 0.644_302_37);
        }
    }

    #[test]
    fn live_send_gain_changes_ramp_without_resetting_or_muting_the_dry_signal() {
        for rate in [48000, 44100] {
            let spec = |level| {
                serde_json::from_value::<EffectSpec>(serde_json::json!({
                    "id": "send", "kind": "Send", "sendTarget": "receive", "sendLevel": level
                }))
                .unwrap()
            };
            let mut effect = Effect::new(spec(0.25), rate, 32).unwrap();
            let mut sidechains = HashMap::from([("receive".to_string(), vec![0.0; 32])]);
            let mut dry = vec![1.0; 32];
            effect.process_routed(&mut dry, &mut sidechains, 0);
            assert_eq!(sidechains["receive"], vec![0.25; 32]);
            for (from, to) in [(0.25, 0.75), (0.75, 0.125)] {
                for chunk in 0..3 {
                    // Equal descriptors are submitted repeatedly, including midway through a ramp.
                    effect.update(spec(to), rate, 32).unwrap();
                    sidechains.get_mut("receive").unwrap().fill(0.0);
                    effect.process_routed(&mut dry, &mut sidechains, 0);
                    for frame in 0..16 {
                        for channel in 0..2 {
                            let position = ((chunk * 16 + frame) * 2 + channel).min(64);
                            let expected = from + (to - from) * position as f32 / 64.0;
                            assert_eq!(sidechains["receive"][frame * 2 + channel], expected);
                        }
                    }
                    assert_eq!(dry, vec![1.0; 32]);
                }
            }
            effect.reset();
            sidechains.get_mut("receive").unwrap().fill(0.0);
            effect.process_routed(&mut dry, &mut sidechains, 0);
            assert_eq!(sidechains["receive"], vec![0.125; 32]);
        }
    }

    #[test]
    fn the_kind_table_round_trips_and_keeps_the_former_kind_lists() {
        for (kind, name, _) in EffectKind::NAMES {
            assert_eq!(EffectKind::parse(name), Some(kind));
            assert_eq!(kind.name(), name);
        }
        assert_eq!(EffectKind::parse("Unmeasured Effect"), None);
        let names = |rule: fn(EffectKind) -> bool| -> Vec<&str> {
            EffectKind::NAMES
                .iter()
                .filter(|(kind, _, _)| rule(*kind))
                .map(|(_, name, _)| *name)
                .collect()
        };
        assert_eq!(
            names(EffectKind::bypass_keeps_state),
            [
                "Compressor",
                "ParamEQ",
                "Lowpass Simple",
                "Highpass Simple",
                "Distortion",
                "Chorus",
                "Flange",
                "Normalize",
                "Pitch Shifter"
            ]
        );
        assert_eq!(
            names(EffectKind::fades_in_when_bypassed),
            [
                "Echo",
                "SFX Reverb",
                "Duck Volume",
                "Compressor",
                "ParamEQ",
                "Lowpass Simple",
                "Highpass Simple",
                "Distortion",
                "Chorus",
                "Flange",
                "Normalize",
                "Pitch Shifter"
            ]
        );
        assert_eq!(
            names(EffectKind::fades_in_when_active),
            ["Lowpass", "Highpass"]
        );
        assert_eq!(
            names(EffectKind::layout_limited),
            ["Normalize", "Pitch Shifter"]
        );
    }

    #[test]
    fn kernels_without_parameters_leave_the_samples_instead_of_panicking() {
        // validate_in_group rejects these when active; the audio thread must not panic anyway.
        for kind in [
            "Distortion",
            "Chorus",
            "Flange",
            "Normalize",
            "Pitch Shifter",
            "Compressor",
            "Duck Volume",
        ] {
            let spec: EffectSpec =
                serde_json::from_value(serde_json::json!({ "id": "e", "kind": kind })).unwrap();
            let mut effect = Effect::new(spec, 48000, 1024).unwrap();
            let mut samples = [0.25_f32, -0.5, 0.125, 0.0];
            effect.process(&mut samples, false);
            effect.process_routed(&mut samples, &mut HashMap::new(), 0);
            assert_eq!(samples, [0.25, -0.5, 0.125, 0.0], "{kind}");
        }
    }

    #[test]
    fn slot_wet_blends_independent_dry_and_processed_signals_without_growing_scratch() {
        for rate in [48000, 44100] {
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
                for level in [0.0, 0.25, 0.5, 1.0, 2.5, 31.674294] {
                    let mut json = parameters.clone();
                    json["id"] = "wet".into();
                    json["kind"] = kind.into();
                    let dry_spec: EffectSpec = serde_json::from_value(json).unwrap();
                    let mut wet_spec = dry_spec.clone();
                    wet_spec.mix_level = Some(level);
                    wet_spec.slot_wet_measured = true;
                    wet_spec
                        .validate_in_group(&MixerConfig::default(), false)
                        .unwrap();
                    let mut processed = Effect::new(dry_spec, rate, 1024).unwrap();
                    let mut wet = Effect::new(wet_spec, rate, 1024).unwrap();
                    let allocation = wet.scratch.as_ptr();
                    let capacity = wet.scratch.capacity();
                    let mut frame = 0;
                    // Irregular chunks verify the fade is a continuous frame clock.
                    for frames in [17, 31, 256, 1024, 1024] {
                        let input: Vec<f32> = (0..frames * 2)
                            .map(|i| ((i * 17 % 127) as f32 - 63.0) / 128.0)
                            .collect();
                        let mut expected = input.clone();
                        let mut actual = input.clone();
                        processed.process(&mut expected, false);
                        wet.process(&mut actual, false);
                        for i in 0..actual.len() {
                            let ramp = ((frame + i / 2) as f32 / 64.0).min(1.0);
                            assert_eq!(
                                actual[i],
                                if level == 0.0 {
                                    input[i]
                                } else {
                                    (level * expected[i] + (1.0 - level).max(-1.0) * input[i])
                                        * ramp
                                },
                                "{kind}, {level}, {frame}, {i}"
                            );
                        }
                        assert_eq!(allocation, wet.scratch.as_ptr());
                        assert_eq!(capacity, wet.scratch.capacity());
                        frame += frames;
                    }
                    let mut bypass = [0.25, -0.5];
                    wet.process(&mut bypass, true);
                    assert_eq!(bypass, [0.25, -0.5]);
                }
            }
        }
    }

    #[test]
    fn distortion_matches_native_dc_and_large_bipolar_samples() {
        let mut x = [0.0, 0.00001, -0.000005, 0.5, -0.25, 4.0, -2.0];
        distortion(&mut x, 0.5);
        let native = [
            0.0,
            0.000029999399,
            -0.0000149998496,
            0.75,
            -0.5,
            1.3333334,
            -1.2,
        ];
        for (actual, expected) in x.into_iter().zip(native) {
            assert!((actual - expected).abs() < 1e-7);
        }
        let mut endpoint = [0.06451613, -0.032258064];
        distortion(&mut endpoint, 1.0);
        assert!((endpoint[0] - 0.9992754).abs() < 1e-7);
        assert!((endpoint[1] + 0.99850196).abs() < 1e-7);
        let mut dry = [0.5, -2.0];
        distortion(&mut dry, 0.0);
        assert_eq!(dry, [0.5, -2.0]);
    }

    #[test]
    fn simple_filter_coefficients_follow_the_measured_two_segment_curve() {
        // Native impulse responses (tests/projects/mixercompressor): first sample a^2.
        for (cutoff, rate, expected) in [
            (5000.0, 48000, 0.3955872),
            (14000.0, 44100, 0.6660725),
            (17000.0, 48000, 0.7520257),
            (21999.0, 44100, 0.9999582),
        ] {
            assert!(
                (SimpleFilter::coefficient(cutoff, rate) - expected).abs() < 2e-7,
                "{cutoff} {rate}"
            );
        }
        assert_eq!(SimpleFilter::coefficient(22000.0, 48000), 1.0);
        let mut high = SimpleFilter::default();
        let mut x = [0.5_f32, -0.5, 0.0, 0.0];
        high.process(&mut x, true, 22000.0, 44100);
        assert_eq!(x, [0.0; 4]);
    }

    #[test]
    fn param_eq_boosts_its_center_by_the_squared_gain_and_passes_dc() {
        let mut eq = ParamEq::default();
        eq.tune(
            &ParamEqSpec {
                center: 1000.0,
                octaves: 1.0,
                gain: 3.0,
            },
            48000,
        );
        // Native's first impulse sample for this setting (eq_boost).
        assert!((eq.b[0] - 1.1703296).abs() < 1e-6);
        let dc: f64 = eq.b.iter().sum::<f64>() / (1.0 + eq.a[0] + eq.a[1]);
        assert!((dc - 1.0).abs() < 1e-12);
        // |H(e^jw0)| = gain^2 at the center.
        let w = 2.0 * std::f64::consts::PI * 1000.0 / 48000.0;
        let response = |c: [f64; 3]| {
            let re: f64 = (0..3).map(|i| c[i] * (i as f64 * w).cos()).sum();
            let im: f64 = (0..3).map(|i| -c[i] * (i as f64 * w).sin()).sum();
            re.hypot(im)
        };
        let gain = response(eq.b) / response([1.0, eq.a[0], eq.a[1]]);
        assert!((gain - 9.0).abs() < 1e-9);
    }

    fn echo_spec(delay: f32, dry: f32, wet: f32, decay: f32, measured: bool) -> EffectSpec {
        serde_json::from_value(serde_json::json!({
            "id": "echo", "kind": "Echo", "delay": delay, "decay": decay,
            "dryMix": dry, "wetMix": wet, "effectTransitionsMeasured": measured,
        }))
        .unwrap()
    }

    /// The live probe's input: one silent buffer, then the noise, per channel.
    fn live_noise(channels: usize, blocks: usize) -> Vec<f32> {
        live_noise_values()
            .take(blocks * 1024 * channels)
            .enumerate()
            .map(|(i, value)| if i < 1024 * channels { 0.0 } else { value })
            .collect()
    }

    fn live_master(case: &str, rate: u32) -> Vec<f32> {
        reference_f32(&format!(
            "audiodistortion/Reference/unity-6000.0.71f1/live-rate-{rate}/{case}.master.f32.gz"
        ))
    }

    #[test]
    fn echo_delay_changes_match_the_recorded_master_bit_for_bit() {
        // (case, initial, changed, dry, wet, decay, schedule of (buffer, delay or None for
        // a wet-mix submission)). Component delays arrive truncated to whole milliseconds.
        type Step = (usize, Option<f32>);
        let main = |changed: f32| -> Vec<Step> {
            vec![
                (6, Some(changed)),
                (12, Some(37.0)),
                (13, Some(changed)),
                (18, Some(37.0)),
            ]
        };
        let cases: [(&str, f32, f32, f32, f32, Vec<Step>); 9] = [
            ("life_echo_delay_down", 0.4, 0.7, 0.6, 11.0, main(11.0)),
            ("life_echo_delay_up", 0.4, 0.7, 0.6, 300.0, main(300.0)),
            ("life_echo_delay_edge", 0.4, 0.7, 0.6, 498.0, main(498.0)),
            ("life_echo_delay_beyond", 0.4, 0.7, 0.6, 800.0, main(800.0)),
            ("life_echo_delay_round", 0.4, 0.7, 0.6, 20.0, main(20.0)),
            ("echo_delay_set", 1.0, 1.0, 0.0, 11.0, main(11.0)),
            ("echo_delay_set_beyond", 1.0, 1.0, 0.0, 800.0, main(800.0)),
            ("echo_delay_round", 1.0, 1.0, 0.0, 20.52, main(20.52)),
            (
                "life_echo_delay_pending",
                0.4,
                0.7,
                0.6,
                11.0,
                vec![(6, Some(11.0)), (7, Some(37.0)), (12, None)],
            ),
        ];
        let input = live_noise(2, 24);
        for rate in [48000, 44100] {
            for (case, dry, wet, decay, _, schedule) in &cases {
                let mut spec = echo_spec(37.0, *dry, *wet, *decay, true);
                let mut effect = Effect::new(spec.clone(), rate, 1024).unwrap();
                let mut output = input.clone();
                for (block, samples) in output.chunks_mut(2048).enumerate() {
                    for (_, step) in schedule.iter().filter(|(at, _)| *at == block) {
                        match step {
                            Some(delay) => spec.delay = *delay,
                            None => spec.wet_mix = 0.5,
                        }
                        effect.update(spec.clone(), rate, 1024).unwrap();
                    }
                    effect.process(samples, false);
                }
                let reference = live_master(case, rate);
                let first = output
                    .iter()
                    .zip(&reference)
                    .position(|(a, b)| a.to_bits() != b.to_bits());
                assert_eq!(first, None, "{case} at {rate} Hz");
            }
        }
    }

    #[test]
    fn echo_delay_frames_round_and_rings_keep_headroom() {
        assert_eq!(Echo::frames(20.52, 48000).unwrap(), 992);
        assert_eq!(Echo::frames(20.52, 44100).unwrap(), 912);
        assert_eq!(Echo::frames(37.0, 44100).unwrap(), 1632);
        // Half-second multiples at least 128 frames beyond the delay, in whole eight frames.
        assert_eq!(Echo::capacity(1776, 48000), 24000);
        assert_eq!(Echo::capacity(23872, 48000), 24000);
        assert_eq!(Echo::capacity(23880, 48000), 48000);
        assert_eq!(Echo::capacity(1632, 44100), 22056);
        assert_eq!(Echo::capacity(21968, 44100), 44104);
        for delay in [1.0, 11.0, 498.0, 5000.0] {
            for rate in [8000, 44100, 48000, 96000] {
                let frames = Echo::frames(delay, rate).unwrap();
                assert!(Echo::capacity(frames, rate) >= frames + ECHO_HEADROOM_FRAMES);
            }
        }
        assert_eq!(Echo::quantize(-1.000_01), i16::MIN);
        assert_eq!(Echo::quantize(-1.0), -32767);
        assert_eq!(Echo::quantize(1.5), i16::MAX);
        assert_eq!(Echo::quantize(f32::NAN), 0);
    }

    #[test]
    fn a_delay_submitted_during_the_crossfade_waits_for_the_next_submission() {
        let mut echo = Echo::default();
        echo.tune(37.0, 48000, true).unwrap();
        echo.tune(11.0, 48000, true).unwrap();
        assert_eq!(echo.crossfade, ECHO_CROSSFADE_FRAMES);
        echo.tune(300.0, 48000, true).unwrap();
        assert_eq!((echo.delay, echo.frames), (11.0, 528));
        // A waiting delay beyond the ring reserves its memory without growing the ring yet.
        echo.tune(800.0, 48000, true).unwrap();
        assert_eq!((echo.delay, echo.history.len()), (11.0, 24000));
        assert!(echo.history.capacity() >= 48000);
        let spec = echo_spec(300.0, 1.0, 1.0, 0.0, true);
        echo.process(&mut [0.0; 2 * 2048], &spec);
        assert_eq!(echo.crossfade, 0);
        // Processing alone does not apply it; the next submission does.
        assert_eq!(echo.delay, 11.0);
        echo.tune(300.0, 48000, true).unwrap();
        assert_eq!((echo.delay, echo.frames), (300.0, 14400));
        assert_eq!(echo.crossfade, ECHO_CROSSFADE_FRAMES);
        // An equal frame count moves no tap and needs no crossfade.
        let mut echo = Echo::default();
        echo.tune(37.0, 48000, true).unwrap();
        echo.tune(37.01, 48000, true).unwrap();
        assert_eq!(echo.crossfade, 0);
    }

    #[test]
    fn only_an_echo_parameter_submission_applies_a_waiting_delay() {
        let mut spec = echo_spec(37.0, 0.4, 0.7, 0.6, true);
        let mut effect = Effect::new(spec.clone(), 48000, 1024).unwrap();
        spec.delay = 11.0;
        effect.update(spec.clone(), 48000, 1024).unwrap();
        spec.delay = 300.0;
        effect.update(spec.clone(), 48000, 1024).unwrap();
        effect.process(&mut [0.0; 2 * 2048], false);
        assert_eq!(effect.echo.crossfade, 0);
        // A resubmitted group with a new slot wet level is no Echo submission.
        spec.mix_level = Some(0.5);
        effect.update(spec.clone(), 48000, 1024).unwrap();
        assert_eq!(effect.echo.delay, 11.0);
        spec.wet_mix = 0.5;
        effect.update(spec.clone(), 48000, 1024).unwrap();
        assert_eq!((effect.echo.delay, effect.echo.frames), (300.0, 14400));
    }

    #[test]
    fn fresh_units_take_the_submitted_delay_and_lanes_follow_the_applied_one() {
        let mut spec = echo_spec(37.0, 0.4, 0.7, 0.6, true);
        let mut effect = Effect::new(spec.clone(), 48000, 1024).unwrap();
        spec.delay = 800.0;
        effect.update(spec.clone(), 48000, 1024).unwrap();
        spec.delay = 11.0;
        effect.update(spec.clone(), 48000, 1024).unwrap();
        assert_eq!(
            (effect.echo.delay, effect.echo.history.len()),
            (800.0, 48000)
        );
        // A lane made now applies the same delay and takes the waiting one with the front.
        let mut lane = effect.mirror(48000, 1024).unwrap();
        assert_eq!((lane.echo.delay, lane.spec.delay), (800.0, 11.0));
        effect.process(&mut [0.0; 2 * 2048], false);
        lane.process(&mut [0.0; 2 * 2048], false);
        spec.wet_mix = 0.5;
        for unit in [&mut effect, &mut lane] {
            unit.update(spec.clone(), 48000, 1024).unwrap();
            assert_eq!(unit.echo.delay, 11.0);
        }
        // Reconnection keeps the ring; a fresh unit has the ring Effect::new makes, in the
        // same memory.
        effect.restart();
        assert_eq!(effect.echo.history.len(), 48000);
        let memory = effect.echo.history.as_ptr();
        effect.reset();
        assert_eq!(effect.echo.history.as_ptr(), memory);
        let new = Effect::new(spec.clone(), 48000, 1024).unwrap();
        assert_eq!(
            (
                effect.echo.delay,
                effect.echo.frames,
                effect.echo.history.len()
            ),
            (new.echo.delay, new.echo.frames, new.echo.history.len())
        );
        assert_eq!(
            (effect.echo.read, effect.echo.write),
            (new.echo.read, new.echo.write)
        );
        // A delay still waiting at a reset is the one the fresh unit uses; its larger ring was
        // reserved when it was submitted.
        spec.delay = 37.0;
        effect.update(spec.clone(), 48000, 1024).unwrap();
        spec.delay = 800.0;
        effect.update(spec.clone(), 48000, 1024).unwrap();
        assert_eq!(
            (effect.echo.delay, effect.echo.history.len()),
            (37.0, 24000)
        );
        let memory = effect.echo.history.as_ptr();
        effect.reset();
        assert_eq!(effect.echo.history.as_ptr(), memory);
        assert_eq!((effect.echo.delay, effect.echo.crossfade), (800.0, 0));
        assert_eq!(effect.echo.history.len(), 48000);
        // A lane made during a crossfade lets a delay wait there too.
        spec.delay = 37.0;
        effect.update(spec.clone(), 48000, 1024).unwrap();
        let lane = effect.mirror(48000, 1024).unwrap();
        assert_eq!(lane.echo.crossfade, effect.echo.crossfade);
        // A delay still waiting when the lane is made is reserved there too, so a reset takes
        // it on every pair without allocating.
        spec.delay = 800.0;
        effect.update(spec.clone(), 48000, 1024).unwrap();
        let mut lane = effect.mirror(48000, 1024).unwrap();
        assert_eq!((lane.echo.delay, lane.spec.delay), (37.0, 800.0));
        let memory = lane.echo.history.as_ptr();
        assert!(lane.echo.history.capacity() >= 48000);
        lane.reset();
        effect.reset();
        assert_eq!(lane.echo.history.as_ptr(), memory);
        assert_eq!((lane.echo.delay, effect.echo.delay), (800.0, 800.0));
    }

    #[test]
    fn unmeasured_releases_restart_the_echo_history_on_a_delay_change() {
        let spec = echo_spec(37.0, 0.0, 1.0, 0.0, false);
        let mut echo = Echo::default();
        echo.tune(37.0, 48000, false).unwrap();
        let mut impulse = vec![0.0; 2 * 1024];
        impulse[0] = 0.5;
        echo.process(&mut impulse, &spec);
        echo.tune(11.0, 48000, false).unwrap();
        assert_eq!(echo.crossfade, 0);
        let mut tail = vec![0.0; 2 * 4096];
        echo.process(&mut tail, &spec);
        assert!(tail.iter().all(|x| *x == 0.0));
        // The measured rule keeps the impulse, now heard through the crossfade.
        let mut echo = Echo::default();
        echo.tune(37.0, 48000, true).unwrap();
        let mut impulse = vec![0.0; 2 * 1024];
        impulse[0] = 0.5;
        echo.process(&mut impulse, &spec);
        echo.tune(11.0, 48000, true).unwrap();
        let mut tail = vec![0.0; 2 * 4096];
        echo.process(&mut tail, &spec);
        assert!(tail.iter().any(|x| *x != 0.0));
    }

    #[test]
    fn a_reset_echo_keeps_its_delay_and_ring() {
        let mut echo = Echo::default();
        echo.tune(37.0, 44100, true).unwrap();
        echo.tune(11.0, 44100, true).unwrap();
        let spec = echo_spec(11.0, 1.0, 1.0, 0.5, true);
        echo.process(&mut [0.25; 2 * 512], &spec);
        echo.reset();
        assert_eq!((echo.read, echo.write, echo.crossfade), (0, echo.frames, 0));
        assert_eq!((echo.history.len(), echo.frames), (22056, 488));
        assert!(echo.history.iter().all(|h| *h == [0; 2]));
    }
}
