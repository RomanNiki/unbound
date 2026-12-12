//! Native audio plugin ABI (`AudioPluginInterface.h`), plugin registry and live DSP instances
//! for spatializer, ambisonic decoder and AudioMixer native DSP plugins.
//!
//! Layout and semantics match the Unity 6000.0.71f1 Editor (`tests/projects/audiospatializer`,
//! `tests/projects/audionativedsp`).
use std::ffi::{CStr, CString, c_char, c_void};
use std::sync::Arc;

use super::mixer::MixerConfig;

/// `UNITY_AUDIODSP_OK`.
pub const UNITY_AUDIODSP_OK: i32 = 0;

/// Host API version reported in `UnityAudioEffectState::hostapiversion`
/// (`tests/projects/audiospatializer` `spat.play_state`: `66562` = `0x010402`).
pub const HOST_API_VERSION: u32 = 0x010402;

/// `UnityAudioEffectDefinitionFlags`.
pub mod definition_flags {
    pub const IS_SIDECHAIN_TARGET: u64 = 1 << 0;
    pub const IS_SPATIALIZER: u64 = 1 << 1;
    pub const IS_AMBISONIC_DECODER: u64 = 1 << 2;
    pub const APPLIES_DISTANCE_ATTENUATION: u64 = 1 << 3;
    pub const NEEDS_SPATIALIZER_DATA: u64 = 1 << 4;
    pub const USE_OUTPUT_CHANNEL_COUNT: u64 = 1 << 5;
}

/// `UnityAudioEffectStateFlags`.
pub mod state_flags {
    pub const IS_PLAYING: u32 = 1 << 0;
    pub const IS_PAUSED: u32 = 1 << 1;
    pub const IS_MUTED: u32 = 1 << 2;
    pub const IS_SIDECHAIN_TARGET: u32 = 1 << 3;
}

pub type CreateCallback = unsafe extern "C" fn(*mut UnityAudioEffectState) -> i32;
pub type ReleaseCallback = unsafe extern "C" fn(*mut UnityAudioEffectState) -> i32;
pub type ResetCallback = unsafe extern "C" fn(*mut UnityAudioEffectState) -> i32;
pub type ProcessCallback =
    unsafe extern "C" fn(*mut UnityAudioEffectState, *mut f32, *mut f32, u32, i32, i32) -> i32;
pub type SetPositionCallback = unsafe extern "C" fn(*mut UnityAudioEffectState, u32) -> i32;
pub type SetFloatParameterCallback =
    unsafe extern "C" fn(*mut UnityAudioEffectState, i32, f32) -> i32;
pub type GetFloatParameterCallback =
    unsafe extern "C" fn(*mut UnityAudioEffectState, i32, *mut f32, *mut c_char) -> i32;
pub type GetFloatBufferCallback =
    unsafe extern "C" fn(*mut UnityAudioEffectState, *const c_char, *mut f32, i32) -> i32;
pub type DistanceAttenuationCallback =
    unsafe extern "C" fn(*mut UnityAudioEffectState, f32, f32, *mut f32) -> i32;
pub type GetAudioEffectDefinitionsFn =
    unsafe extern "C" fn(*mut *mut *mut UnityAudioEffectDefinition) -> i32;

pub const IDENTITY_MATRIX: [f32; 16] = [
    1.0, 0.0, 0.0, 0.0, //
    0.0, 1.0, 0.0, 0.0, //
    0.0, 0.0, 1.0, 0.0, //
    0.0, 0.0, 0.0, 1.0,
];

#[repr(C)]
#[derive(Clone, Copy)]
pub struct UnityAudioSpatializerData {
    pub listenermatrix: [f32; 16],
    pub sourcematrix: [f32; 16],
    pub spatialblend: f32,
    pub reverbzonemix: f32,
    pub spread: f32,
    pub stereopan: f32,
    pub distanceattenuationcallback: Option<DistanceAttenuationCallback>,
    pub min_distance: f32,
    pub max_distance: f32,
}

impl Default for UnityAudioSpatializerData {
    fn default() -> Self {
        Self {
            listenermatrix: IDENTITY_MATRIX,
            sourcematrix: IDENTITY_MATRIX,
            spatialblend: 0.0,
            reverbzonemix: 1.0,
            spread: 0.0,
            stereopan: 0.0,
            distanceattenuationcallback: None,
            min_distance: 1.0,
            max_distance: 500.0,
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct UnityAudioAmbisonicData {
    pub listenermatrix: [f32; 16],
    pub sourcematrix: [f32; 16],
    pub spatialblend: f32,
    pub reverbzonemix: f32,
    pub spread: f32,
    pub stereopan: f32,
    pub distanceattenuationcallback: Option<DistanceAttenuationCallback>,
    pub ambisonic_out_channels: i32,
    pub volume: f32,
}

impl Default for UnityAudioAmbisonicData {
    fn default() -> Self {
        Self {
            listenermatrix: IDENTITY_MATRIX,
            sourcematrix: IDENTITY_MATRIX,
            spatialblend: 0.0,
            reverbzonemix: 1.0,
            spread: 0.0,
            stereopan: 0.0,
            distanceattenuationcallback: None,
            ambisonic_out_channels: 2,
            volume: 1.0,
        }
    }
}

#[repr(C)]
pub struct UnityAudioEffectState {
    pub structsize: u32,
    pub samplerate: u32,
    pub currdsptick: u64,
    pub prevdsptick: u64,
    pub sidechainbuffer: *mut f32,
    pub effectdata: *mut c_void,
    pub flags: u32,
    pub _pad0: u32,
    pub internal: *mut c_void,
    pub spatializerdata: *mut UnityAudioSpatializerData,
    pub dspbuffersize: u32,
    pub hostapiversion: u32,
    pub ambisonicdata: *mut UnityAudioAmbisonicData,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct UnityAudioParameterDefinition {
    pub name: [c_char; 16],
    pub unit: [c_char; 16],
    pub description: *const c_char,
    pub min: f32,
    pub max: f32,
    pub defaultval: f32,
    pub displayscale: f32,
    pub displayexponent: f32,
}

#[repr(C)]
pub struct UnityAudioEffectDefinition {
    pub structsize: u32,
    pub paramstructsize: u32,
    pub apiversion: u32,
    pub pluginversion: u32,
    pub channels: u32,
    pub numparameters: u32,
    pub flags: u64,
    pub name: [c_char; 32],
    pub create: Option<CreateCallback>,
    pub release: Option<ReleaseCallback>,
    pub reset: Option<ResetCallback>,
    pub process: Option<ProcessCallback>,
    pub setposition: Option<SetPositionCallback>,
    pub paramdefs: *const UnityAudioParameterDefinition,
    pub setfloatparameter: Option<SetFloatParameterCallback>,
    pub getfloatparameter: Option<GetFloatParameterCallback>,
    pub getfloatbuffer: Option<GetFloatBufferCallback>,
}

/// Copied parameter metadata from a plugin's `UnityAudioParameterDefinition`.
#[derive(Debug, Clone, PartialEq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ParamDef {
    pub name: String,
    pub description: String,
    pub units: String,
    pub display_scale: f32,
    pub display_exponent: f32,
    pub min_range: f32,
    pub max_range: f32,
    pub default_value: f32,
}

/// One registered native audio effect definition.
pub struct EffectDef {
    pub name: String,
    pub flags: u64,
    pub channels: u32,
    pub num_parameters: u32,
    pub params: Vec<ParamDef>,
    pub create: Option<CreateCallback>,
    pub release: Option<ReleaseCallback>,
    pub reset: Option<ResetCallback>,
    pub process: Option<ProcessCallback>,
    pub set_float: Option<SetFloatParameterCallback>,
    pub get_float: Option<GetFloatParameterCallback>,
    pub get_float_buffer: Option<GetFloatBufferCallback>,
}

impl std::fmt::Debug for EffectDef {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("EffectDef")
            .field("name", &self.name)
            .field("flags", &self.flags)
            .field("channels", &self.channels)
            .field("num_parameters", &self.num_parameters)
            .finish()
    }
}

// Function pointers in loaded native libraries stay valid for the process lifetime
// (Unbound never unloads native plugins).
unsafe impl Send for EffectDef {}
unsafe impl Sync for EffectDef {}

impl EffectDef {
    pub fn is_spatializer(&self) -> bool {
        self.flags & definition_flags::IS_SPATIALIZER != 0
    }

    pub fn is_ambisonic_decoder(&self) -> bool {
        self.flags & definition_flags::IS_AMBISONIC_DECODER != 0
    }

    pub fn is_mixer_effect(&self) -> bool {
        !self.is_spatializer() && !self.is_ambisonic_decoder()
    }

    pub fn is_sidechain_target(&self) -> bool {
        self.flags & definition_flags::IS_SIDECHAIN_TARGET != 0
    }

    pub fn needs_spatializer_data(&self) -> bool {
        self.flags & definition_flags::NEEDS_SPATIALIZER_DATA != 0
    }

    pub fn applies_distance_attenuation(&self) -> bool {
        self.flags & definition_flags::APPLIES_DISTANCE_ATTENUATION != 0
    }

    pub fn clamp_parameter(&self, index: usize, value: f32) -> f32 {
        if let Some(p) = self.params.get(index)
            && p.min_range.is_finite()
            && p.max_range.is_finite()
            && p.min_range <= p.max_range
        {
            return value.clamp(p.min_range, p.max_range);
        }
        value
    }
}

/// Loaded native audio effect definitions and the currently selected spatializer & ambisonic
/// decoder names (from `ProjectSettings/AudioManager.asset` and `AudioSettings.SetSpatializerPluginName`).
#[derive(Debug, Default)]
pub struct PluginRegistry {
    definitions: Vec<Arc<EffectDef>>,
    selected_spatializer: String,
    selected_ambisonic: String,
}

impl PluginRegistry {
    pub fn new(spatializer: String, ambisonic: String) -> Self {
        Self {
            definitions: Vec::new(),
            selected_spatializer: spatializer,
            selected_ambisonic: ambisonic,
        }
    }

    /// Invokes a native library's `UnityGetAudioEffectDefinitions` export and registers any new
    /// definitions. Returns the number of newly registered definitions.
    ///
    /// # Safety
    /// `get_defs_ptr` must be a valid `UnityGetAudioEffectDefinitions` function pointer exported
    /// by a loaded native library that stays mapped for the lifetime of the process.
    pub unsafe fn register_from_export(&mut self, get_defs_ptr: *const c_void) -> usize {
        if get_defs_ptr.is_null() {
            return 0;
        }
        let get_defs: GetAudioEffectDefinitionsFn = unsafe { std::mem::transmute(get_defs_ptr) };
        let mut list_ptr: *mut *mut UnityAudioEffectDefinition = std::ptr::null_mut();
        let count = unsafe { get_defs(&mut list_ptr) };
        if count <= 0 || list_ptr.is_null() {
            return 0;
        }
        let mut added = 0;
        let min_struct_size = std::mem::size_of::<UnityAudioEffectDefinition>() as u32;
        let min_param_size = std::mem::size_of::<UnityAudioParameterDefinition>() as u32;
        for i in 0..(count as usize) {
            let def_ptr = unsafe { *list_ptr.add(i) };
            if def_ptr.is_null() {
                continue;
            }
            let def = unsafe { &*def_ptr };
            if def.structsize < min_struct_size {
                tracing::warn!(
                    "Unbound: skipping native audio plugin definition with structsize {} (< {})",
                    def.structsize,
                    min_struct_size
                );
                continue;
            }
            let name = c_name(&def.name);
            if name.is_empty() || self.definitions.iter().any(|d| d.name == name) {
                continue;
            }
            let mut params = Vec::new();
            if def.numparameters > 0
                && !def.paramdefs.is_null()
                && def.paramstructsize >= min_param_size
            {
                let param_stride = def.paramstructsize as usize;
                let base = def.paramdefs as *const u8;
                params.reserve(def.numparameters as usize);
                for p in 0..(def.numparameters as usize) {
                    // SAFETY: `paramdefs` holds `numparameters` elements spaced by `paramstructsize`.
                    let pd = unsafe {
                        &*(base.add(p * param_stride) as *const UnityAudioParameterDefinition)
                    };
                    params.push(ParamDef {
                        name: c_fixed_str(&pd.name),
                        description: c_ptr_str(pd.description),
                        units: c_fixed_str(&pd.unit),
                        display_scale: pd.displayscale,
                        display_exponent: pd.displayexponent,
                        min_range: pd.min,
                        max_range: pd.max,
                        default_value: pd.defaultval,
                    });
                }
            }
            self.definitions.push(Arc::new(EffectDef {
                name,
                flags: def.flags,
                channels: def.channels,
                num_parameters: def.numparameters,
                params,
                create: def.create,
                release: def.release,
                reset: def.reset,
                process: def.process,
                set_float: def.setfloatparameter,
                get_float: def.getfloatparameter,
                get_float_buffer: def.getfloatbuffer,
            }));
            added += 1;
        }
        added
    }

    pub fn mixer_effect_names(&self) -> Vec<String> {
        self.definitions
            .iter()
            .filter(|d| d.is_mixer_effect())
            .map(|d| d.name.clone())
            .collect()
    }

    pub fn find_mixer_effect(&self, name: &str) -> Option<Arc<EffectDef>> {
        self.definitions
            .iter()
            .find(|d| d.is_mixer_effect() && d.name == name)
            .cloned()
    }

    pub fn effect_param_defs(&self, name: &str) -> Option<&[ParamDef]> {
        self.definitions
            .iter()
            .find(|d| d.is_mixer_effect() && d.name == name)
            .map(|d| d.params.as_slice())
    }

    pub(crate) fn is_builtin_sidechain_target(name: &str) -> bool {
        matches!(name, "Receive" | "Duck Volume")
    }

    pub fn effect_can_be_sidechain_target(&self, name: &str) -> bool {
        Self::is_builtin_sidechain_target(name)
            || self
                .definitions
                .iter()
                .any(|d| d.is_mixer_effect() && d.name == name && d.is_sidechain_target())
    }

    pub fn spatializer_names(&self) -> Vec<String> {
        self.definitions
            .iter()
            .filter(|d| d.is_spatializer())
            .map(|d| d.name.clone())
            .collect()
    }

    pub fn spatializer_name(&self) -> String {
        if self.selected_spatializer.is_empty() {
            return String::new();
        }
        self.definitions
            .iter()
            .find(|d| d.is_spatializer() && d.name == self.selected_spatializer)
            .map(|d| d.name.clone())
            .unwrap_or_default()
    }

    pub fn set_spatializer_name(&mut self, name: &str) -> bool {
        if name.is_empty() {
            self.selected_spatializer.clear();
            return true;
        }
        if self
            .definitions
            .iter()
            .any(|d| d.is_spatializer() && d.name == name)
        {
            self.selected_spatializer = name.to_string();
            true
        } else {
            false
        }
    }

    pub fn active_spatializer(&self) -> Option<Arc<EffectDef>> {
        if self.selected_spatializer.is_empty() {
            return None;
        }
        self.definitions
            .iter()
            .find(|d| d.is_spatializer() && d.name == self.selected_spatializer)
            .cloned()
    }

    pub fn active_ambisonic(&self) -> Option<Arc<EffectDef>> {
        if self.selected_ambisonic.is_empty() {
            return None;
        }
        self.definitions
            .iter()
            .find(|d| d.is_ambisonic_decoder() && d.name == self.selected_ambisonic)
            .cloned()
    }
}

fn c_name(buf: &[c_char; 32]) -> String {
    c_fixed_str(buf)
}

fn c_fixed_str(buf: &[c_char]) -> String {
    let bytes: Vec<u8> = buf
        .iter()
        .take_while(|&&c| c != 0)
        .map(|&c| c as u8)
        .collect();
    if bytes.is_empty() {
        return String::new();
    }
    String::from_utf8_lossy(&bytes).into_owned()
}

fn c_ptr_str(ptr: *const c_char) -> String {
    if ptr.is_null() {
        return String::new();
    }
    // SAFETY: parameter definition strings live for the lifetime of the loaded native plugin.
    unsafe { CStr::from_ptr(ptr) }
        .to_string_lossy()
        .into_owned()
}

/// Whether a [`PluginInstance`] serves as a spatializer, an ambisonic decoder, or a plain
/// AudioMixer DSP effect.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum InstanceKind {
    Spatializer,
    Ambisonic,
    MixerEffect,
}

/// Live DSP instance owned by an `AudioSource` or an AudioMixer group effect.
///
/// The `state`, `spatializer_data`, `ambisonic_data` boxes and pinned `sidechain_buffer` keep
/// stable heap addresses across moves so pointers cached inside `UnityAudioEffectState` remain
/// valid until `Drop`.
pub struct PluginInstance {
    def: Arc<EffectDef>,
    state: Box<UnityAudioEffectState>,
    spatializer_data: Option<Box<UnityAudioSpatializerData>>,
    ambisonic_data: Option<Box<UnityAudioAmbisonicData>>,
    sidechain_buffer: Vec<f32>,
    kind: InstanceKind,
}

// Owned exclusively inside the mixer's Mutex; the underlying C plugin instance is only ever
// accessed while holding that lock.
unsafe impl Send for PluginInstance {}

impl std::fmt::Debug for PluginInstance {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("PluginInstance")
            .field("name", &self.def.name)
            .field("kind", &self.kind)
            .finish()
    }
}

impl PluginInstance {
    /// Creates the plugin's instance on `config` (its `create` callback), or None when `create`
    /// fails.
    pub fn new(def: Arc<EffectDef>, kind: InstanceKind, config: &MixerConfig) -> Option<Self> {
        let (sample_rate, buffer_size) = (config.sample_rate, config.buffer_size);
        let channels = config.output_channels();
        let needs_spat = kind == InstanceKind::Spatializer
            || (kind == InstanceKind::MixerEffect && def.needs_spatializer_data());
        let mut spatializer_data =
            needs_spat.then(|| Box::new(UnityAudioSpatializerData::default()));
        let mut ambisonic_data =
            (kind == InstanceKind::Ambisonic).then(|| Box::new(UnityAudioAmbisonicData::default()));
        let mut sidechain_buffer = if def.is_sidechain_target() {
            vec![0.0f32; buffer_size.max(1) as usize * channels]
        } else {
            Vec::new()
        };
        let spat_ptr = spatializer_data
            .as_deref_mut()
            .map_or(std::ptr::null_mut(), |d| {
                d as *mut UnityAudioSpatializerData
            });
        let ambi_ptr = ambisonic_data
            .as_deref_mut()
            .map_or(std::ptr::null_mut(), |d| d as *mut UnityAudioAmbisonicData);
        let sidechain_ptr = if sidechain_buffer.is_empty() {
            std::ptr::null_mut()
        } else {
            sidechain_buffer.as_mut_ptr()
        };
        let initial_flags = if def.is_sidechain_target() {
            state_flags::IS_SIDECHAIN_TARGET
        } else {
            0
        };
        let mut state = Box::new(UnityAudioEffectState {
            structsize: std::mem::size_of::<UnityAudioEffectState>() as u32,
            samplerate: sample_rate,
            currdsptick: 0,
            prevdsptick: 0,
            sidechainbuffer: sidechain_ptr,
            effectdata: std::ptr::null_mut(),
            flags: initial_flags,
            _pad0: 0,
            internal: std::ptr::null_mut(),
            spatializerdata: spat_ptr,
            dspbuffersize: buffer_size,
            hostapiversion: HOST_API_VERSION,
            ambisonicdata: ambi_ptr,
        });
        if let Some(create) = def.create {
            // SAFETY: `state` and its sub-structs are initialized and heap-pinned for the call.
            let res = unsafe { create(state.as_mut() as *mut UnityAudioEffectState) };
            if res != UNITY_AUDIODSP_OK {
                tracing::warn!(
                    "Unbound: native audio plugin '{}' failed to create an instance (result {res}); \
                     processing continues without it",
                    def.name
                );
                return None;
            }
        }
        Some(Self {
            def,
            state,
            spatializer_data,
            ambisonic_data,
            sidechain_buffer,
            kind,
        })
    }

    pub fn def(&self) -> &EffectDef {
        &self.def
    }

    pub fn applies_distance_attenuation(&self) -> bool {
        self.def.applies_distance_attenuation()
    }

    pub fn set_float(&mut self, index: i32, value: f32) -> bool {
        if index < 0 || (index as u32) >= self.def.num_parameters {
            return false;
        }
        let Some(set_fn) = self.def.set_float else {
            return false;
        };
        let clamped = self.def.clamp_parameter(index as usize, value);
        // SAFETY: `self.state` is a valid live instance created by `self.def.create`.
        let res = unsafe {
            set_fn(
                self.state.as_mut() as *mut UnityAudioEffectState,
                index,
                clamped,
            )
        };
        res == UNITY_AUDIODSP_OK
    }

    pub fn get_float(&mut self, index: i32) -> Option<f32> {
        if index < 0 || (index as u32) >= self.def.num_parameters {
            return None;
        }
        let get_fn = self.def.get_float?;
        let mut out = 0.0f32;
        // SAFETY: `self.state` is live; `valuestr` is allowed to be null per AudioPluginInterface.h.
        let res = unsafe {
            get_fn(
                self.state.as_mut() as *mut UnityAudioEffectState,
                index,
                &mut out,
                std::ptr::null_mut(),
            )
        };
        (res == UNITY_AUDIODSP_OK).then_some(out)
    }

    pub fn spatializer_data_mut(&mut self) -> Option<&mut UnityAudioSpatializerData> {
        self.spatializer_data.as_deref_mut()
    }

    pub fn ambisonic_data_mut(&mut self) -> Option<&mut UnityAudioAmbisonicData> {
        self.ambisonic_data.as_deref_mut()
    }

    pub fn eval_distance_attenuation(&mut self, distance: f32, attenuation_in: f32) -> f32 {
        let cb = self
            .spatializer_data
            .as_deref()
            .and_then(|d| d.distanceattenuationcallback);
        self.run_distance_attenuation(cb, distance, attenuation_in)
    }

    pub fn eval_ambisonic_distance_attenuation(
        &mut self,
        distance: f32,
        attenuation_in: f32,
    ) -> f32 {
        let cb = self
            .ambisonic_data
            .as_deref()
            .and_then(|d| d.distanceattenuationcallback);
        self.run_distance_attenuation(cb, distance, attenuation_in)
    }

    fn run_distance_attenuation(
        &mut self,
        cb: Option<DistanceAttenuationCallback>,
        distance: f32,
        attenuation_in: f32,
    ) -> f32 {
        if let Some(cb) = cb {
            let mut out = attenuation_in;
            // SAFETY: `self.state` is live and `cb` was installed by the plugin.
            let res = unsafe {
                cb(
                    self.state.as_mut() as *mut UnityAudioEffectState,
                    distance,
                    attenuation_in,
                    &mut out,
                )
            };
            if res == UNITY_AUDIODSP_OK && out.is_finite() {
                return out;
            }
        }
        attenuation_in
    }

    pub fn sidechain_buffer_mut(&mut self) -> Option<&mut [f32]> {
        (!self.sidechain_buffer.is_empty()).then_some(&mut self.sidechain_buffer[..])
    }

    pub fn clear_sidechain(&mut self) {
        self.sidechain_buffer.fill(0.0);
    }

    /// Invokes the plugin's `getfloatbuffer` callback.
    ///
    /// Matches the Unity 6000.0.71f1 Editor (`tests/projects/audionativedsp` `getfloatbuf.*`):
    /// returns `false` when the plugin has no `getfloatbuffer` callback, and otherwise returns
    /// `res != UNITY_AUDIODSP_OK` (so `UNITY_AUDIODSP_OK` yields `false` while non-zero returns
    /// yield `true`).
    pub fn get_float_buffer(&mut self, name: &str, out: &mut [f32]) -> bool {
        let Some(get_buf) = self.def.get_float_buffer else {
            return false;
        };
        let Ok(c_name) = CString::new(name) else {
            return false;
        };
        let len = i32::try_from(out.len()).unwrap_or(i32::MAX);
        // SAFETY: `self.state` is live, `c_name` is NUL-terminated, and `out` has `len` floats.
        let res = unsafe {
            get_buf(
                self.state.as_mut() as *mut UnityAudioEffectState,
                c_name.as_ptr(),
                out.as_mut_ptr(),
                len,
            )
        };
        res != UNITY_AUDIODSP_OK
    }

    pub fn reset(&mut self) {
        if let Some(reset_fn) = self.def.reset {
            // SAFETY: `self.state` is a live instance created by `self.def.create`.
            unsafe {
                let _ = reset_fn(self.state.as_mut() as *mut UnityAudioEffectState);
            }
        }
    }

    /// Runs the plugin's `process` callback on `in_buf` -> `out_buf`.
    /// Returns `true` if `process` ran and returned `UNITY_AUDIODSP_OK`.
    #[allow(clippy::too_many_arguments)]
    pub fn process(
        &mut self,
        in_buf: &mut [f32],
        out_buf: &mut [f32],
        frames: u32,
        in_channels: i32,
        out_channels: i32,
        dsp_tick: u64,
        flags: u32,
    ) -> bool {
        let Some(process_fn) = self.def.process else {
            return false;
        };
        debug_assert!(in_buf.len() >= frames as usize * in_channels.max(0) as usize);
        debug_assert!(out_buf.len() >= frames as usize * out_channels.max(0) as usize);
        self.state.prevdsptick = self.state.currdsptick;
        self.state.currdsptick = dsp_tick;
        let sidechain_flag = if self.def.is_sidechain_target() {
            state_flags::IS_SIDECHAIN_TARGET
        } else {
            0
        };
        self.state.flags = flags | sidechain_flag;
        // SAFETY: buffers are sized for `frames * in_channels` and `frames * out_channels`.
        let res = unsafe {
            process_fn(
                self.state.as_mut() as *mut UnityAudioEffectState,
                in_buf.as_mut_ptr(),
                out_buf.as_mut_ptr(),
                frames,
                in_channels,
                out_channels,
            )
        };
        if !self.sidechain_buffer.is_empty() {
            self.sidechain_buffer.fill(0.0);
        }
        res == UNITY_AUDIODSP_OK
    }
}

impl Drop for PluginInstance {
    fn drop(&mut self) {
        if let Some(release_fn) = self.def.release {
            // SAFETY: `self.state` is live and dropped at most once.
            unsafe {
                let _ = release_fn(self.state.as_mut() as *mut UnityAudioEffectState);
            }
        }
    }
}

#[cfg(test)]
#[path = "plugin_tests.rs"]
mod tests;
