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

    pub fn effect_can_be_sidechain_target(&self, name: &str) -> bool {
        matches!(name, "Receive" | "Duck Volume")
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
mod tests {
    use super::*;
    use std::mem::{offset_of, size_of};

    #[test]
    fn abi_layouts_match_audio_plugin_interface_header() {
        assert_eq!(size_of::<UnityAudioEffectState>(), 80);
        assert_eq!(offset_of!(UnityAudioEffectState, structsize), 0);
        assert_eq!(offset_of!(UnityAudioEffectState, samplerate), 4);
        assert_eq!(offset_of!(UnityAudioEffectState, currdsptick), 8);
        assert_eq!(offset_of!(UnityAudioEffectState, prevdsptick), 16);
        assert_eq!(offset_of!(UnityAudioEffectState, sidechainbuffer), 24);
        assert_eq!(offset_of!(UnityAudioEffectState, effectdata), 32);
        assert_eq!(offset_of!(UnityAudioEffectState, flags), 40);
        assert_eq!(offset_of!(UnityAudioEffectState, internal), 48);
        assert_eq!(offset_of!(UnityAudioEffectState, spatializerdata), 56);
        assert_eq!(offset_of!(UnityAudioEffectState, dspbuffersize), 64);
        assert_eq!(offset_of!(UnityAudioEffectState, hostapiversion), 68);
        assert_eq!(offset_of!(UnityAudioEffectState, ambisonicdata), 72);

        assert_eq!(size_of::<UnityAudioSpatializerData>(), 160);
        assert_eq!(offset_of!(UnityAudioSpatializerData, sourcematrix), 64);
        assert_eq!(offset_of!(UnityAudioSpatializerData, spatialblend), 128);
        assert_eq!(
            offset_of!(UnityAudioSpatializerData, distanceattenuationcallback),
            144
        );
        assert_eq!(offset_of!(UnityAudioSpatializerData, min_distance), 152);
        assert_eq!(offset_of!(UnityAudioSpatializerData, max_distance), 156);

        assert_eq!(size_of::<UnityAudioAmbisonicData>(), 160);
        assert_eq!(
            offset_of!(UnityAudioAmbisonicData, ambisonic_out_channels),
            152
        );
        assert_eq!(offset_of!(UnityAudioAmbisonicData, volume), 156);
    }

    #[test]
    fn registry_filters_spatializers_and_validates_selection() {
        static mut PARAMS: [UnityAudioParameterDefinition; 1] = [UnityAudioParameterDefinition {
            name: [0; 16],
            unit: [0; 16],
            description: std::ptr::null(),
            min: 0.0,
            max: 4.0,
            defaultval: 0.5,
            displayscale: 1.0,
            displayexponent: 1.0,
        }];
        static mut DEFS: [UnityAudioEffectDefinition; 3] = unsafe { std::mem::zeroed() };
        static mut PTRS: [*mut UnityAudioEffectDefinition; 3] = [std::ptr::null_mut(); 3];

        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                let names = [b"TestSpat\0".as_slice(), b"TestAmbi\0", b"TestPlain\0"];
                let flags = [
                    definition_flags::IS_SPATIALIZER,
                    definition_flags::IS_AMBISONIC_DECODER,
                    0,
                ];
                for i in 0..3 {
                    DEFS[i].structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                    DEFS[i].paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                    DEFS[i].numparameters = 1;
                    DEFS[i].flags = flags[i];
                    DEFS[i].paramdefs = (&raw const PARAMS).cast();
                    for (j, &b) in names[i].iter().enumerate() {
                        DEFS[i].name[j] = b as c_char;
                    }
                    PTRS[i] = &raw mut DEFS[i];
                }
                *out = (&raw mut PTRS).cast();
            }
            3
        }

        let mut reg = PluginRegistry::new("TestSpat".into(), "TestAmbi".into());
        assert_eq!(reg.spatializer_name(), "");
        let added = unsafe { reg.register_from_export(get_defs as *const c_void) };
        assert_eq!(added, 3);
        assert_eq!(reg.spatializer_names(), vec!["TestSpat"]);
        assert_eq!(reg.spatializer_name(), "TestSpat");
        assert!(!reg.set_spatializer_name("TestAmbi"));
        assert!(!reg.set_spatializer_name("TestPlain"));
        assert!(!reg.set_spatializer_name("Missing"));
        assert_eq!(reg.spatializer_name(), "TestSpat");
        assert!(reg.set_spatializer_name(""));
        assert_eq!(reg.spatializer_name(), "");
        assert!(reg.set_spatializer_name("TestSpat"));
        assert_eq!(reg.spatializer_name(), "TestSpat");
        assert!(reg.active_ambisonic().is_some());
    }

    #[test]
    fn mixer_runs_spatializer_pre_post_attenuation_and_ambisonic_plugins() {
        use super::super::{
            Clip, Mixer, MixerConfig, SourceParams,
            protocol::{AudioSourceCommand, command, source_flags},
            spatial::Listener,
        };
        use crate::Vector3;
        use std::sync::atomic::{AtomicI32, Ordering};

        static RELEASES: AtomicI32 = AtomicI32::new(0);
        static ATTN_CALLS: AtomicI32 = AtomicI32::new(0);

        struct Inst {
            p0: f32,
            p1: f32,
            kind: i32,
        }

        unsafe extern "C" fn create_kind(
            state: *mut UnityAudioEffectState,
            kind: i32,
            p0: f32,
            p1: f32,
        ) -> i32 {
            let inst = Box::new(Inst { p0, p1, kind });
            unsafe {
                (*state).effectdata = Box::into_raw(inst) as *mut c_void;
                if kind == 1 && !(*state).spatializerdata.is_null() {
                    (*(*state).spatializerdata).distanceattenuationcallback = Some(attn_cb);
                }
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn create_spat(s: *mut UnityAudioEffectState) -> i32 {
            unsafe { create_kind(s, 0, 0.5, 0.25) }
        }
        unsafe extern "C" fn create_attn(s: *mut UnityAudioEffectState) -> i32 {
            unsafe { create_kind(s, 1, 0.4, 0.8) }
        }
        unsafe extern "C" fn create_ambi(s: *mut UnityAudioEffectState) -> i32 {
            unsafe { create_kind(s, 2, 1.5, 0.5) }
        }
        unsafe extern "C" fn release_inst(state: *mut UnityAudioEffectState) -> i32 {
            unsafe {
                if !(*state).effectdata.is_null() {
                    drop(Box::from_raw((*state).effectdata as *mut Inst));
                    (*state).effectdata = std::ptr::null_mut();
                    RELEASES.fetch_add(1, Ordering::Relaxed);
                }
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn set_p(state: *mut UnityAudioEffectState, idx: i32, val: f32) -> i32 {
            let inst = unsafe { &mut *((*state).effectdata as *mut Inst) };
            match idx {
                0 => inst.p0 = val,
                1 => inst.p1 = val,
                _ => return 1,
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn get_p(
            state: *mut UnityAudioEffectState,
            idx: i32,
            val: *mut f32,
            _: *mut c_char,
        ) -> i32 {
            let inst = unsafe { &*((*state).effectdata as *const Inst) };
            unsafe {
                *val = match idx {
                    0 => inst.p0,
                    1 => inst.p1,
                    _ => return 1,
                };
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn attn_cb(
            _: *mut UnityAudioEffectState,
            dist: f32,
            attn_in: f32,
            attn_out: *mut f32,
        ) -> i32 {
            assert!((dist - 5.0).abs() < 1e-4);
            assert!((attn_in - 0.7).abs() < 1e-4);
            ATTN_CALLS.fetch_add(1, Ordering::Relaxed);
            unsafe {
                *attn_out = 0.28;
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_spat(
            state: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let inst = unsafe { &*((*state).effectdata as *const Inst) };
            assert_eq!(inch, 2);
            assert_eq!(outch, 2);
            for i in 0..(len as usize) {
                unsafe {
                    let l = *inbuf.add(i * 2);
                    let r = *inbuf.add(i * 2 + 1);
                    if inst.kind == 1 {
                        *outbuf.add(i * 2) = l * inst.p1;
                        *outbuf.add(i * 2 + 1) = r * inst.p1;
                    } else {
                        *outbuf.add(i * 2) = l * inst.p0;
                        *outbuf.add(i * 2 + 1) = r * (inst.p0 + inst.p1);
                    }
                }
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_ambi(
            state: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let inst = unsafe { &*((*state).effectdata as *const Inst) };
            assert_eq!(inch, 4);
            assert_eq!(outch, 4);
            let data = unsafe { &*(*state).ambisonicdata };
            assert_eq!(data.ambisonic_out_channels, 2);
            for i in 0..(len as usize) {
                unsafe {
                    let w = *inbuf.add(i * 4);
                    let y = *inbuf.add(i * 4 + 1);
                    let x = *inbuf.add(i * 4 + 3);
                    *outbuf.add(i * 4) = (w + inst.p1 * y) * inst.p0;
                    *outbuf.add(i * 4 + 1) = (w - inst.p1 * y + 0.1 * x) * inst.p0;
                    *outbuf.add(i * 4 + 2) = 0.0;
                    *outbuf.add(i * 4 + 3) = 0.0;
                }
            }
            UNITY_AUDIODSP_OK
        }

        static mut PARAMS: [UnityAudioParameterDefinition; 2] = [
            UnityAudioParameterDefinition {
                name: [0; 16],
                unit: [0; 16],
                description: std::ptr::null(),
                min: 0.0,
                max: 4.0,
                defaultval: 0.5,
                displayscale: 1.0,
                displayexponent: 1.0,
            },
            UnityAudioParameterDefinition {
                name: [0; 16],
                unit: [0; 16],
                description: std::ptr::null(),
                min: -2.0,
                max: 2.0,
                defaultval: 0.25,
                displayscale: 1.0,
                displayexponent: 1.0,
            },
        ];
        static mut DEFS: [UnityAudioEffectDefinition; 3] = unsafe { std::mem::zeroed() };
        static mut PTRS: [*mut UnityAudioEffectDefinition; 3] = [std::ptr::null_mut(); 3];

        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                let specs: [(&[u8], u64, CreateCallback, ProcessCallback); 3] = [
                    (
                        b"MixSpat\0",
                        definition_flags::IS_SPATIALIZER,
                        create_spat,
                        proc_spat,
                    ),
                    (
                        b"MixSpatAttn\0",
                        definition_flags::IS_SPATIALIZER
                            | definition_flags::APPLIES_DISTANCE_ATTENUATION,
                        create_attn,
                        proc_spat,
                    ),
                    (
                        b"MixAmbi\0",
                        definition_flags::IS_AMBISONIC_DECODER
                            | definition_flags::USE_OUTPUT_CHANNEL_COUNT,
                        create_ambi,
                        proc_ambi,
                    ),
                ];
                for (i, (name, flags, create_fn, proc_fn)) in specs.into_iter().enumerate() {
                    DEFS[i].structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                    DEFS[i].paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                    DEFS[i].numparameters = 2;
                    DEFS[i].flags = flags;
                    DEFS[i].create = Some(create_fn);
                    DEFS[i].release = Some(release_inst);
                    DEFS[i].process = Some(proc_fn);
                    DEFS[i].setfloatparameter = Some(set_p);
                    DEFS[i].getfloatparameter = Some(get_p);
                    DEFS[i].paramdefs = (&raw const PARAMS).cast();
                    for (j, &b) in name.iter().enumerate() {
                        DEFS[i].name[j] = b as c_char;
                    }
                    PTRS[i] = &raw mut DEFS[i];
                }
                *out = (&raw mut PTRS).cast();
            }
            3
        }

        RELEASES.store(0, Ordering::Relaxed);
        ATTN_CALLS.store(0, Ordering::Relaxed);
        let mut mixer = Mixer::new(MixerConfig::default());
        mixer.plugins = PluginRegistry::new("MixSpat".into(), "MixAmbi".into());
        assert_eq!(
            unsafe { mixer.register_audio_plugin(get_defs as *const c_void) },
            3
        );
        mixer.listener = Listener {
            position: Vector3 {
                x: 1.0,
                y: 2.0,
                z: 3.0,
            },
            ..Listener::default()
        };
        mixer.add_clip(1, Clip::new(1, 48000, vec![0.5; 48000]));
        let mut ambi_clip = Clip::new(
            4,
            48000,
            (0..48000).flat_map(|_| [0.4, 0.2, 0.1, 0.3]).collect(),
        );
        ambi_clip.ambisonic = true;
        mixer.add_clip(2, ambi_clip);

        // 1. Spatializer with linear rolloff attenuation (dist 5, min 2, max 12 => 0.7).
        mixer.update_source(
            10,
            SourceParams {
                clip: 1,
                position: Vector3 {
                    x: 6.0,
                    y: 2.0,
                    z: 3.0,
                },
                volume: 1.0,
                spatial_blend: 1.0,
                min_distance: 2.0,
                max_distance: 12.0,
                rolloff_mode: super::super::spatial::LINEAR,
                flags: source_flags::SPATIALIZE | source_flags::LOOP | source_flags::SPATIAL_STEREO,
                ..Default::default()
            },
        );
        assert!(mixer.set_spatializer_float(10, 0, 1.0));
        assert!(mixer.set_spatializer_float(10, 1, 0.0));
        assert!(mixer.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        let mut out = vec![0.0; 2048 * 2];
        mixer.render(&mut out, 2);
        let expected_no_attn = 0.5 * std::f32::consts::FRAC_1_SQRT_2 * 0.7;
        assert!(
            (out[out.len() - 2] - expected_no_attn).abs() < 1e-3,
            "got {}, expected {expected_no_attn}",
            out[out.len() - 2]
        );

        // 2. Switch to MixSpatAttn (AppliesDistanceAttenuation + callback); toggle spatialize.
        assert!(mixer.plugins.set_spatializer_name("MixSpatAttn"));
        mixer.source_set_spatialize(10, false);
        mixer.source_set_spatialize(10, true);
        mixer.render(&mut out, 2);
        assert!(ATTN_CALLS.load(Ordering::Relaxed) > 0);
        let expected_attn = 0.5 * std::f32::consts::FRAC_1_SQRT_2 * 0.8;
        assert!(
            (out[out.len() - 2] - expected_attn).abs() < 1e-3,
            "got {}, expected {expected_attn}",
            out[out.len() - 2]
        );
        mixer.release_source(10);

        // 3. Ambisonic clip decoded by MixAmbi + volume 0.6.
        assert_eq!(mixer.get_ambisonic_float(20, 0), None);
        assert!(mixer.set_ambisonic_float(20, 0, 1.5));
        assert!(mixer.set_ambisonic_float(20, 1, 0.5));
        assert_eq!(mixer.get_ambisonic_float(20, 0), Some(1.5));
        mixer.update_source(
            20,
            SourceParams {
                clip: 2,
                volume: 0.6,
                min_distance: 100.0,
                max_distance: 200.0,
                flags: source_flags::LOOP | source_flags::SPATIAL_STEREO,
                ..Default::default()
            },
        );
        assert!(mixer.command(
            20,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        mixer.render(&mut out, 2);
        assert!((out[out.len() - 2] - 0.45).abs() < 1e-3);
        assert!((out[out.len() - 1] - 0.297).abs() < 1e-3);

        // 4. Ambisonic cached value keeps unclamped value while DSP receives clamped value, and
        //    +Infinity acts as unset sentinel.
        assert!(mixer.set_ambisonic_float(20, 0, 99.0));
        assert_eq!(mixer.get_ambisonic_float(20, 0), Some(99.0));
        assert!(mixer.set_ambisonic_float(20, 0, f32::INFINITY));
        assert_eq!(mixer.get_ambisonic_float(20, 0), None);
        assert!(mixer.set_ambisonic_float(20, 0, 1.5));

        // 5. AudioSettings.Reset (reconfigure) clears DSPs; subsequent Play recreates spatializer.
        assert!(mixer.plugins.set_spatializer_name("MixSpat"));
        mixer.reconfigure(MixerConfig::default()).unwrap();
        mixer.update_source(
            30,
            SourceParams {
                clip: 1,
                position: Vector3 {
                    x: 1.0,
                    y: 2.0,
                    z: 3.0,
                },
                volume: 1.0,
                spatial_blend: 1.0,
                min_distance: 100.0,
                max_distance: 200.0,
                flags: source_flags::SPATIALIZE | source_flags::LOOP | source_flags::SPATIAL_STEREO,
                ..Default::default()
            },
        );
        mixer.reconfigure(MixerConfig::default()).unwrap();
        assert!(mixer.command(
            30,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        mixer.render(&mut out, 2);
        // Default MixSpat p0=0.5, p1=0.25 => L = 0.5*FRAC_1_SQRT_2*0.5, R = 0.5*FRAC_1_SQRT_2*0.75
        let base_in = 0.5 * std::f32::consts::FRAC_1_SQRT_2;
        assert!((out[out.len() - 2] - base_in * 0.5).abs() < 1e-3);
        assert!((out[out.len() - 1] - base_in * 0.75).abs() < 1e-3);

        drop(mixer);
        assert!(RELEASES.load(Ordering::Relaxed) >= 4);
    }

    #[test]
    fn spatialized_source_sends_to_reverb_zone_without_script_filter() {
        use super::super::{
            Clip, Mixer, MixerConfig, SourceParams,
            protocol::{
                AudioFilterDescriptor, AudioSourceCommand, command, filter_kind, source_flags,
            },
        };

        unsafe extern "C" fn create_pass(s: *mut UnityAudioEffectState) -> i32 {
            unsafe {
                (*s).effectdata = std::ptr::null_mut();
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_pass(
            _: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let n = (len as usize) * (inch.min(outch).max(0) as usize);
            unsafe {
                std::ptr::copy_nonoverlapping(inbuf, outbuf, n);
            }
            UNITY_AUDIODSP_OK
        }

        static mut DEF: UnityAudioEffectDefinition = unsafe { std::mem::zeroed() };
        static mut PTR: *mut UnityAudioEffectDefinition = std::ptr::null_mut();

        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                DEF.structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                DEF.paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                DEF.flags = definition_flags::IS_SPATIALIZER;
                DEF.create = Some(create_pass);
                DEF.process = Some(proc_pass);
                for (j, &b) in b"PassSpat\0".iter().enumerate() {
                    DEF.name[j] = b as c_char;
                }
                PTR = &raw mut DEF;
                *out = &raw mut PTR;
            }
            1
        }

        let render = |send: f32| {
            let mut m = Mixer::new(MixerConfig::default());
            m.plugins = PluginRegistry::new("PassSpat".into(), String::new());
            assert_eq!(
                unsafe { m.register_audio_plugin(get_defs as *const c_void) },
                1
            );
            let mut impulse = vec![0.0; 2048];
            impulse[100] = 1.0;
            m.add_clip(1, Clip::new(1, 48000, impulse));
            m.update_zone(
                &AudioFilterDescriptor {
                    id: 1,
                    kind: filter_kind::REVERB,
                    reverb: [
                        -10000.0, -1000.0, -99.0, 1.49, 0.83, -2601.0, 0.007, 200.0, 0.011, 100.0,
                        100.0, 5000.0, 0.0, 250.0,
                    ],
                    ..Default::default()
                },
                true,
            );
            m.update_source(
                10,
                SourceParams {
                    clip: 1,
                    volume: 1.0,
                    spatial_blend: 1.0,
                    reverb_zone_mix: send,
                    flags: source_flags::SPATIALIZE
                        | source_flags::SPATIAL_STEREO
                        | source_flags::ZONE_VOICE_SEND,
                    ..Default::default()
                },
            );
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                }
            ));
            let mut out = vec![0.0; 2 * 4096];
            m.render(&mut out, 2);
            out
        };

        let with_send = render(1.0);
        let without_send = render(0.0);
        // After the 2048-frame clip ends, the reverb tail must be present when send == 1.0
        // and absent when send == 0.0.
        assert!(with_send[2 * 2500..].iter().any(|v| v.abs() > 1e-6));
        assert!(without_send[2 * 2500..].iter().all(|v| *v == 0.0));
    }

    /// A non-looping clip on a spatialized source sounds as long as on a plain source: the
    /// spatializer's last buffer plays out after the voice ends, and a later one-shot starts
    /// clean (tests/projects/audiospatializer spat.play_once, spat.one_shot, plain.*).
    #[test]
    fn spatialized_non_looping_clip_plays_out_like_a_plain_one() {
        use super::super::{
            Clip, Mixer, MixerConfig, SourceParams,
            protocol::{AudioSourceCommand, command, source_flags},
        };

        unsafe extern "C" fn create_pass(s: *mut UnityAudioEffectState) -> i32 {
            unsafe {
                (*s).effectdata = std::ptr::null_mut();
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_pass(
            _: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let n = (len as usize) * (inch.min(outch).max(0) as usize);
            unsafe {
                std::ptr::copy_nonoverlapping(inbuf, outbuf, n);
            }
            UNITY_AUDIODSP_OK
        }

        static mut DEF: UnityAudioEffectDefinition = unsafe { std::mem::zeroed() };
        static mut PTR: *mut UnityAudioEffectDefinition = std::ptr::null_mut();

        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                DEF.structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                DEF.paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                DEF.flags = definition_flags::IS_SPATIALIZER;
                DEF.create = Some(create_pass);
                DEF.process = Some(proc_pass);
                for (j, &b) in b"PassSpat\0".iter().enumerate() {
                    DEF.name[j] = b as c_char;
                }
                PTR = &raw mut DEF;
                *out = &raw mut PTR;
            }
            1
        }

        const CLIP_FRAMES: usize = 3000;
        const CHUNK: usize = 256;
        // (frames with sound, first, last) of each playback, rendered in device-sized chunks.
        let spans = |spatialize: bool| {
            let mut m = Mixer::new(MixerConfig::default());
            m.plugins = PluginRegistry::new("PassSpat".into(), String::new());
            assert_eq!(
                unsafe { m.register_audio_plugin(get_defs as *const c_void) },
                1
            );
            m.add_clip(1, Clip::new(1, 48000, vec![0.5; CLIP_FRAMES]));
            let mut flags = source_flags::SPATIAL_STEREO;
            if spatialize {
                flags |= source_flags::SPATIALIZE;
            }
            m.update_source(
                10,
                SourceParams {
                    clip: 1,
                    volume: 1.0,
                    spatial_blend: 1.0,
                    flags,
                    ..Default::default()
                },
            );
            let mut result = Vec::new();
            for kind in [
                command::PLAY,
                command::PLAY_ONE_SHOT,
                command::PLAY_ONE_SHOT,
            ] {
                assert!(m.command(
                    10,
                    &AudioSourceCommand {
                        kind,
                        clip: 1,
                        volume_scale: 1.0,
                        ..Default::default()
                    }
                ));
                let (mut count, mut first, mut last) = (0usize, None, 0usize);
                let mut out = vec![0.0; CHUNK * 2];
                for chunk in 0..(2 * CLIP_FRAMES / CHUNK) {
                    m.render(&mut out, 2);
                    for (i, frame) in out.chunks(2).enumerate() {
                        if frame[0].abs() > 1e-4 || frame[1].abs() > 1e-4 {
                            let at = chunk * CHUNK + i;
                            count += 1;
                            first.get_or_insert(at);
                            last = at;
                        }
                    }
                }
                result.push((count, first, last));
            }
            result
        };

        let spatial = spans(true);
        let plain = spans(false);
        assert!(plain.iter().all(|&(count, ..)| count + 1 >= CLIP_FRAMES));
        // Every playback lasts as long as the plain one, and the later ones start as the first.
        for (s, p) in spatial.iter().zip(&plain) {
            assert_eq!(s.0, p.0, "spatialized {spatial:?} vs plain {plain:?}");
        }
        assert_eq!(spatial[1].1, spatial[2].1, "{spatial:?}");
    }

    /// Calling Play() on a spatialized source while a previous playback's DSP buffer is still
    /// draining discards the stale tail so the new clip starts in the next device chunk.
    #[test]
    fn spatialized_play_mid_drain_starts_clean_without_stale_tail() {
        use super::super::{
            Clip, Mixer, MixerConfig, SourceParams,
            protocol::{AudioSourceCommand, command, source_flags},
        };

        unsafe extern "C" fn create_ok(s: *mut UnityAudioEffectState) -> i32 {
            unsafe {
                (*s).effectdata = std::ptr::null_mut();
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_copy(
            _: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let n = (len as usize) * (inch.min(outch).max(0) as usize);
            unsafe {
                std::ptr::copy_nonoverlapping(inbuf, outbuf, n);
            }
            UNITY_AUDIODSP_OK
        }

        static mut DEF: UnityAudioEffectDefinition = unsafe { std::mem::zeroed() };
        static mut PTR: *mut UnityAudioEffectDefinition = std::ptr::null_mut();
        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                DEF.structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                DEF.paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                DEF.flags = definition_flags::IS_SPATIALIZER;
                DEF.create = Some(create_ok);
                DEF.process = Some(proc_copy);
                for (j, &b) in b"MidDrainSpat\0".iter().enumerate() {
                    DEF.name[j] = b as c_char;
                }
                PTR = &raw mut DEF;
                *out = &raw mut PTR;
            }
            1
        }

        let mut m = Mixer::new(MixerConfig::default());
        m.plugins = PluginRegistry::new("MidDrainSpat".into(), String::new());
        assert_eq!(
            unsafe { m.register_audio_plugin(get_defs as *const c_void) },
            1
        );
        m.add_clip(1, Clip::new(1, 48000, vec![0.5; 500]));
        m.add_clip(2, Clip::new(1, 48000, vec![-0.5; 2000]));
        let mut params = SourceParams {
            clip: 1,
            volume: 1.0,
            spatial_blend: 1.0,
            flags: source_flags::SPATIAL_STEREO | source_flags::SPATIALIZE,
            ..Default::default()
        };
        m.update_source(10, params.clone());
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));

        // Render one 256-frame chunk: buffer 0 (1024 frames) is computed and clip 1 finishes
        // inside it, leaving 768 unread frames (positive tail + silence) in the queue.
        let mut out = vec![0.0; 256 * 2];
        m.render(&mut out, 2);
        assert!(out.iter().any(|&v| v > 0.1), "first clip should be audible");

        // Immediately start clip 2 (negative) with Play() and no Stop().
        params.clip = 2;
        m.update_source(10, params);
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        m.render(&mut out, 2);
        assert!(
            out.iter().any(|&v| v < -0.1) && out.iter().all(|&v| v <= 1e-4),
            "new Play() should start immediately without replaying the previous clip's positive tail"
        );
    }

    /// A spatialized source with a filter component keeps the measured one-DSP-buffer tail after
    /// the last voice ends and cuts it after that buffer (tests/projects/audioreverb).
    #[test]
    fn spatialized_source_keeps_component_filter_tail() {
        use super::super::{
            Clip, Mixer, MixerConfig, SourceParams,
            protocol::{
                AudioFilterDescriptor, AudioSourceCommand, command, filter_kind, source_flags,
            },
        };

        unsafe extern "C" fn create_ok(s: *mut UnityAudioEffectState) -> i32 {
            unsafe {
                (*s).effectdata = std::ptr::null_mut();
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_copy(
            _: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let n = (len as usize) * (inch.min(outch).max(0) as usize);
            unsafe {
                std::ptr::copy_nonoverlapping(inbuf, outbuf, n);
            }
            UNITY_AUDIODSP_OK
        }

        static mut DEF: UnityAudioEffectDefinition = unsafe { std::mem::zeroed() };
        static mut PTR: *mut UnityAudioEffectDefinition = std::ptr::null_mut();
        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                DEF.structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                DEF.paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                DEF.flags = definition_flags::IS_SPATIALIZER;
                DEF.create = Some(create_ok);
                DEF.process = Some(proc_copy);
                for (j, &b) in b"TailSpat\0".iter().enumerate() {
                    DEF.name[j] = b as c_char;
                }
                PTR = &raw mut DEF;
                *out = &raw mut PTR;
            }
            1
        }

        let mut m = Mixer::new(MixerConfig::default());
        m.plugins = PluginRegistry::new("TailSpat".into(), String::new());
        assert_eq!(
            unsafe { m.register_audio_plugin(get_defs as *const c_void) },
            1
        );
        m.add_clip(1, Clip::new(1, 48000, vec![0.5; 1000]));
        let echo = AudioFilterDescriptor {
            id: 1,
            kind: filter_kind::ECHO,
            stage: 0,
            cutoff: 1000.0,
            resonance: 1.0,
            delay: 10.0, // 480 samples at 48 kHz -> echoes into buffer 1 (1024..2048)
            decay: 0.6,
            dry_mix: 0.0,
            wet_mix: 1.0,
            reverb: [0.0; 14],
        };
        m.update_source(
            10,
            SourceParams {
                clip: 1,
                volume: 1.0,
                spatial_blend: 1.0,
                flags: source_flags::SPATIAL_STEREO
                    | source_flags::SPATIALIZE
                    | source_flags::COMPONENT_FILTER_TAIL,
                filters: vec![echo],
                ..Default::default()
            },
        );
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));

        let mut rendered = vec![0.0; 2048 * 2];
        for chunk in rendered.chunks_mut(256 * 2) {
            m.render(chunk, 2);
        }
        let buf1_peak = rendered[1024 * 2..2048 * 2]
            .iter()
            .fold(0.0f32, |a, &b| a.max(b.abs()));
        assert!(
            buf1_peak > 0.05,
            "echo tail must continue through the extra DSP buffer (peak={buf1_peak})"
        );
        // Re-playing immediately at `end` (t0 = 2048) must start with empty filter histories:
        // with dry_mix = 0 and delay = 480 samples, the first 480 frames of a fresh playback are
        // silent unless stale echo history leaked from the previous playback.
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        let mut restart = vec![0.0; 256 * 2];
        m.render(&mut restart, 2);
        let restart_peak = restart.iter().fold(0.0f32, |a, &b| a.max(b.abs()));
        assert!(
            restart_peak < 1e-6,
            "re-playing immediately at chain_tail end must start with empty filter history (peak={restart_peak})"
        );
        // Drain the rest of the second playback (plus its tail) with a non-aligned 100-frame
        // period stopping right after the straddling chunk (t0 = 2304 + 1800 = 4104 > end 4096)
        // so idle cleanup has not yet run, then confirm both tail cutoff and clean immediate restart.
        let mut tail_check = vec![0.0; 1800 * 2];
        for chunk in tail_check.chunks_mut(100 * 2) {
            m.render(chunk, 2);
        }
        let past_tail_peak = tail_check[1792 * 2..]
            .iter()
            .fold(0.0f32, |a, &b| a.max(b.abs()));
        assert!(
            past_tail_peak < 1e-6,
            "component tail must be cut after the extra DSP buffer (peak={past_tail_peak})"
        );
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        let mut restart_unaligned = vec![0.0; 256 * 2];
        m.render(&mut restart_unaligned, 2);
        let restart_unaligned_peak = restart_unaligned
            .iter()
            .fold(0.0f32, |a, &b| a.max(b.abs()));
        assert!(
            restart_unaligned_peak < 1e-6,
            "re-playing after an unaligned period straddling chain_tail end must start clean (peak={restart_unaligned_peak})"
        );
    }

    /// An ambisonic clip paired with PlayOneShot (either started together or triggered mid-drain)
    /// must drain its queued DSP buffer completely, play the entire one-shot continuously without
    /// skipping frames, and never replay stale samples after the one-shot finishes.
    #[test]
    fn ambisonic_main_with_one_shot_drains_without_drop_or_stale_replay() {
        use super::super::{
            Clip, Mixer, MixerConfig, SourceParams,
            protocol::{AudioSourceCommand, command, source_flags},
        };

        unsafe extern "C" fn create_ok(s: *mut UnityAudioEffectState) -> i32 {
            unsafe {
                (*s).effectdata = std::ptr::null_mut();
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_ambi_w(
            _: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let frames = len as usize;
            let ic = inch.max(1) as usize;
            let oc = outch.max(1) as usize;
            for f in 0..frames {
                let w = unsafe { *inbuf.add(f * ic) };
                for c in 0..oc {
                    unsafe {
                        *outbuf.add(f * oc + c) = if c < 2 { w } else { 0.0 };
                    }
                }
            }
            UNITY_AUDIODSP_OK
        }

        static mut DEF: UnityAudioEffectDefinition = unsafe { std::mem::zeroed() };
        static mut PTR: *mut UnityAudioEffectDefinition = std::ptr::null_mut();
        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                DEF.structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                DEF.paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                DEF.flags = definition_flags::IS_AMBISONIC_DECODER;
                DEF.create = Some(create_ok);
                DEF.process = Some(proc_ambi_w);
                for (j, &b) in b"OneShotAmbi\0".iter().enumerate() {
                    DEF.name[j] = b as c_char;
                }
                PTR = &raw mut DEF;
                *out = &raw mut PTR;
            }
            1
        }

        // Case 1 & 2: Play(500-frame ambisonic) + PlayOneShot(3000-frame mono) at t0 = 0, tested
        // with both aligned 256-frame and straddling 100-frame device periods.
        for period in [256usize, 100usize] {
            let mut m = Mixer::new(MixerConfig::default());
            m.plugins = PluginRegistry::new(String::new(), "OneShotAmbi".into());
            assert_eq!(
                unsafe { m.register_audio_plugin(get_defs as *const c_void) },
                1
            );
            let mut ambi_samples = vec![0.0f32; 500 * 4];
            for f in 0..500 {
                ambi_samples[f * 4] = 0.5;
            }
            let mut ambi = Clip::new(4, 48000, ambi_samples);
            ambi.ambisonic = true;
            m.add_clip(1, ambi);
            m.add_clip(2, Clip::new(1, 48000, vec![0.25; 3000]));
            m.update_source(
                10,
                SourceParams {
                    clip: 1,
                    volume: 1.0,
                    flags: source_flags::SPATIAL_STEREO,
                    ..Default::default()
                },
            );
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                }
            ));
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::PLAY_ONE_SHOT,
                    clip: 2,
                    volume_scale: 1.0,
                    ..Default::default()
                }
            ));

            let total_frames = 4400;
            let mut out = vec![0.0; total_frames * 2];
            for chunk in out.chunks_mut(period * 2) {
                m.render(chunk, 2);
            }
            // Frames 0..500 carry both ambisonic (0.5) and mono one-shot (~0.177); frames
            // 500..3000 carry the one-shot alone; frames 3000..4400 must be completely silent
            // (no dropped frames during 256..1024 and no stale replay after frame 3000).
            assert!(
                out[400 * 2] > 0.55,
                "period={period}: ambisonic clip must not be cut off at frame 256 (sample={})",
                out[400 * 2]
            );
            let min_oneshot = (500..2990)
                .map(|f| out[f * 2])
                .fold(f32::INFINITY, f32::min);
            assert!(
                min_oneshot > 0.1,
                "period={period}: one-shot must play continuously through 500..2990 (min={min_oneshot})"
            );
            let post_peak = out[3010 * 2..].iter().fold(0.0f32, |a, &b| a.max(b.abs()));
            assert!(
                post_peak < 1e-6,
                "period={period}: stale ambisonic buffer must not replay after one-shot ends (peak={post_peak})"
            );
        }

        // Case 3: PlayOneShot triggered at t0 = 256 while the ambisonic clip's final DSP buffer
        // is still draining.
        let mut m = Mixer::new(MixerConfig::default());
        m.plugins = PluginRegistry::new(String::new(), "OneShotAmbi".into());
        assert_eq!(
            unsafe { m.register_audio_plugin(get_defs as *const c_void) },
            1
        );
        let mut ambi_samples = vec![0.0f32; 500 * 4];
        for f in 0..500 {
            ambi_samples[f * 4] = 0.5;
        }
        let mut ambi = Clip::new(4, 48000, ambi_samples);
        ambi.ambisonic = true;
        m.add_clip(1, ambi);
        m.add_clip(2, Clip::new(1, 48000, vec![0.25; 3000]));
        m.update_source(
            10,
            SourceParams {
                clip: 1,
                volume: 1.0,
                flags: source_flags::SPATIAL_STEREO,
                ..Default::default()
            },
        );
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        let mut out = vec![0.0; 5120 * 2];
        m.render(&mut out[..256 * 2], 2);
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY_ONE_SHOT,
                clip: 2,
                volume_scale: 1.0,
                ..Default::default()
            }
        ));
        for chunk in out[256 * 2..].chunks_mut(256 * 2) {
            m.render(chunk, 2);
        }
        assert!(
            out[400 * 2] > 0.45,
            "mid-drain PlayOneShot must not drop remaining ambisonic frames (sample={})",
            out[400 * 2]
        );
        // The one-shot starts at the next DSP buffer boundary (1024) with its measured fade-in
        // ramp and plays through frame 4023; silence follows with no stale replay.
        let min_oneshot = (1090..4010)
            .map(|f| out[f * 2])
            .fold(f32::INFINITY, f32::min);
        assert!(
            min_oneshot > 0.1,
            "mid-drain PlayOneShot must play all 3000 frames after drain (min={min_oneshot})"
        );
        let post_peak = out[4030 * 2..].iter().fold(0.0f32, |a, &b| a.max(b.abs()));
        assert!(
            post_peak < 1e-6,
            "no stale ambisonic buffer may replay after mid-drain one-shot finishes (peak={post_peak})"
        );

        // Case 4: Real-engine deferred submission (`defer_voice_submission = true`) with a
        // straddling render period (`100` frames, crossing `dsp_frames = 1024` inside chunk
        // `1000..1100`): PlayOneShot queued mid-drain before `update_suspension()` must not
        // silence the remaining ambisonic buffer, must hit the buffer-boundary handoff guard
        // (`!voices_running_now`) without entering the decoded path while unsubmitted, and must
        // play once submitted.
        let mut m = Mixer::new(MixerConfig::default());
        m.defer_voice_submission = true;
        m.plugins = PluginRegistry::new(String::new(), "OneShotAmbi".into());
        assert_eq!(
            unsafe { m.register_audio_plugin(get_defs as *const c_void) },
            1
        );
        let mut ambi_samples = vec![0.0f32; 900 * 4];
        for f in 0..900 {
            ambi_samples[f * 4] = 0.5;
        }
        let mut ambi = Clip::new(4, 48000, ambi_samples);
        ambi.ambisonic = true;
        m.add_clip(1, ambi);
        m.add_clip(2, Clip::new(1, 48000, vec![0.25; 1024]));
        m.update_source(
            10,
            SourceParams {
                clip: 1,
                volume: 1.0,
                flags: source_flags::SPATIAL_STEREO,
                ..Default::default()
            },
        );
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        m.update_suspension();
        let mut chunk = vec![0.0; 100 * 2];
        m.render(&mut chunk, 2); // 0..100: computes buffer 0 (0..1024), finishes main at 900
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY_ONE_SHOT,
                clip: 2,
                volume_scale: 1.0,
                ..Default::default()
            }
        ));
        // Chunks 1..8 (100..900) keep draining queued ambisonic frames; chunk 9 (900..1000) is the
        // trailing silence of buffer 0.
        for step in 1..9 {
            let mut drain = vec![0.0; 100 * 2];
            m.render(&mut drain, 2);
            assert!(
                drain[50 * 2] > 0.45,
                "unsubmitted mid-drain PlayOneShot must not silence queued ambisonic frames (step={step}, sample={})",
                drain[50 * 2]
            );
        }
        let mut tail9 = vec![0.0; 100 * 2];
        m.render(&mut tail9, 2); // 900..1000
        assert!(tail9.iter().fold(0.0f32, |a, &b| a.max(b.abs())) < 1e-6);
        // Straddling chunk 10 (1000..1100): drains 1000..1024 (written=48) and hits iteration 2 at
        // the buffer-0 boundary while the deferred one-shot is still unsubmitted. Must stay silent
        // without handing off to the decoded path (`voices_running_now == false`).
        let mut straddle = vec![0.0; 100 * 2];
        m.render(&mut straddle, 2);
        assert!(
            straddle.iter().fold(0.0f32, |a, &b| a.max(b.abs())) < 1e-6,
            "unsubmitted PlayOneShot must stay silent across straddling buffer 0 boundary"
        );
        m.update_suspension();
        let mut after_submit = vec![0.0; 100 * 2];
        m.render(&mut after_submit, 2); // 1100..1200
        let oneshot_peak = after_submit.iter().fold(0.0f32, |a, &b| a.max(b.abs()));
        assert!(
            oneshot_peak > 0.1,
            "deferred PlayOneShot must play once submitted (peak={oneshot_peak})"
        );

        // Case 5: Mid-drain Pause()/UnPause() with `!has_voices` AND an attached component filter
        // (`chain_tail` active) on:
        // (a) ambisonic-only (`has_spat = false`) and spatialized (`has_spat = true`) sources
        //     paused for 10 chunks (> 2 * dsp_frames) — must stay silent while paused, shift
        //     `chain_tail` so resuming does not truncate remaining buffer 0 frames, and drain all
        //     remaining frames (256..1024) on UnPause();
        // (b) spatialized source paused right at the buffer 0 boundary (`t0 = 1024`,
        //     `has_queued == false, tail == true`) — must stay silent while paused and resume tail;
        // (c) spatialized source with BOTH `OnAudioFilterRead` (`filter == true`) and
        //     `AudioEchoFilter` — must stay silent and fire zero script filter callbacks while paused.
        unsafe extern "C" fn get_spat_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            static mut DEF: UnityAudioEffectDefinition =
                unsafe { std::mem::zeroed::<UnityAudioEffectDefinition>() };
            static mut PTR: *mut UnityAudioEffectDefinition = std::ptr::null_mut();
            unsafe {
                DEF.structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                DEF.paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                DEF.flags = definition_flags::IS_SPATIALIZER;
                DEF.create = Some(create_ok);
                DEF.process = Some(proc_ambi_w);
                for (j, &b) in b"OneShotSpat\0".iter().enumerate() {
                    DEF.name[j] = b as c_char;
                }
                PTR = &raw mut DEF;
                *out = &raw mut PTR;
            }
            1
        }
        let make_echo = || crate::protocol::AudioFilterDescriptor {
            id: 1,
            kind: crate::protocol::filter_kind::ECHO,
            stage: 0,
            cutoff: 1000.0,
            resonance: 1.0,
            delay: 10.0, // 480 frames delay at 48 kHz
            decay: 0.6,
            dry_mix: 0.0,
            wet_mix: 1.0,
            reverb: [0.0; 14],
        };
        for spatialized in [false, true] {
            let mut m = Mixer::new(MixerConfig::default());
            m.defer_voice_submission = true;
            m.plugins = if spatialized {
                PluginRegistry::new("OneShotSpat".into(), String::new())
            } else {
                PluginRegistry::new(String::new(), "OneShotAmbi".into())
            };
            let defs_fn: unsafe extern "C" fn(*mut *mut *mut UnityAudioEffectDefinition) -> i32 =
                if spatialized { get_spat_defs } else { get_defs };
            assert_eq!(
                unsafe { m.register_audio_plugin(defs_fn as *const c_void) },
                1
            );
            let clip = if spatialized {
                Clip::new(1, 48000, vec![0.5; 900])
            } else {
                let mut samples = vec![0.0f32; 900 * 4];
                for f in 0..900 {
                    samples[f * 4] = 0.5;
                }
                let mut c = Clip::new(4, 48000, samples);
                c.ambisonic = true;
                c
            };
            m.add_clip(1, clip);
            m.add_clip(2, Clip::new(1, 48000, vec![0.25; 1024]));
            m.update_source(
                10,
                SourceParams {
                    clip: 1,
                    volume: 1.0,
                    spatial_blend: if spatialized { 1.0 } else { 0.0 },
                    flags: source_flags::SPATIAL_STEREO
                        | source_flags::COMPONENT_FILTER_TAIL
                        | if spatialized {
                            source_flags::SPATIALIZE
                        } else {
                            0
                        },
                    filters: vec![make_echo()],
                    ..Default::default()
                },
            );
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                }
            ));
            m.update_suspension();
            let mut c0 = vec![0.0; 256 * 2];
            m.render(&mut c0, 2); // finishes main at 900, sets chain_tail, leaves 256..1024 queued
            // Pause for 10 chunks (2560 frames > 2 * dsp_frames = 2048): must stay silent and must
            // advance chain_tail so UnPause() does not wipe the remaining queued buffer.
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::PAUSE,
                    ..Default::default()
                }
            ));
            for step in 0..10 {
                let mut paused = vec![0.0; 256 * 2];
                m.render(&mut paused, 2);
                let peak = paused.iter().fold(0.0f32, |a, &b| a.max(b.abs()));
                assert!(
                    peak < 1e-6,
                    "Pause() mid-drain with component filter must silence output (spatialized={spatialized}, step={step}, peak={peak})"
                );
            }
            // UnPause() must drain all three remaining chunks of buffer 0 (256..512, 512..768,
            // 768..1024) without truncating frames 512..900.
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::UNPAUSE,
                    ..Default::default()
                }
            ));
            for step in 0..3 {
                let mut resumed = vec![0.0; 256 * 2];
                m.render(&mut resumed, 2);
                let resumed_peak = resumed.iter().fold(0.0f32, |a, &b| a.max(b.abs()));
                assert!(
                    resumed_peak > 0.1,
                    "UnPause() after long pause must not truncate queued buffer (spatialized={spatialized}, step={step}, peak={resumed_peak})"
                );
            }
        }

        // Case 5b: Spatialized source paused at exact buffer 0 boundary (t0 = 1024,
        // has_queued == false, tail == true): must stay silent while paused and resume tail.
        {
            let mut m = Mixer::new(MixerConfig::default());
            m.defer_voice_submission = true;
            m.plugins = PluginRegistry::new("OneShotSpat".into(), String::new());
            assert_eq!(
                unsafe { m.register_audio_plugin(get_spat_defs as *const c_void) },
                1
            );
            m.add_clip(1, Clip::new(1, 48000, vec![0.5; 900]));
            m.update_source(
                10,
                SourceParams {
                    clip: 1,
                    volume: 1.0,
                    spatial_blend: 1.0,
                    flags: source_flags::SPATIAL_STEREO
                        | source_flags::SPATIALIZE
                        | source_flags::COMPONENT_FILTER_TAIL,
                    filters: vec![make_echo()],
                    ..Default::default()
                },
            );
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                }
            ));
            m.update_suspension();
            for _ in 0..4 {
                let mut b = vec![0.0; 256 * 2];
                m.render(&mut b, 2); // 0..1024: drains buffer 0 completely (has_queued == false, tail == true)
            }
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::PAUSE,
                    ..Default::default()
                }
            ));
            for step in 0..4 {
                let mut paused = vec![0.0; 256 * 2];
                m.render(&mut paused, 2);
                let peak = paused.iter().fold(0.0f32, |a, &b| a.max(b.abs()));
                assert!(
                    peak < 1e-6,
                    "Pause() at buffer boundary during tail must silence output (step={step}, peak={peak})"
                );
            }
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::UNPAUSE,
                    ..Default::default()
                }
            ));
            let mut resumed_tail = vec![0.0; 256 * 2];
            m.render(&mut resumed_tail, 2);
            let tail_peak = resumed_tail.iter().fold(0.0f32, |a, &b| a.max(b.abs()));
            assert!(
                tail_peak > 0.05,
                "UnPause() after boundary pause must resume echo tail (peak={tail_peak})"
            );
        }

        // Case 5c: Spatialized source with BOTH OnAudioFilterRead (`filter == true`) and
        // AudioEchoFilter (`tail == true`) paused at t0 = 256: must stay silent and invoke zero
        // script filter callbacks while paused.
        {
            use std::cell::Cell;
            thread_local! {
                static SPAT_FILTER_CALLS: Cell<usize> = const { Cell::new(0) };
            }
            extern "C" fn count_filter(kind: i32, _: u64, _: *mut f32, _: i32, _: i32, _: i64) {
                if kind == crate::protocol::callback::SOURCE_FILTER {
                    SPAT_FILTER_CALLS.with(|c| c.set(c.get() + 1));
                }
            }
            SPAT_FILTER_CALLS.with(|c| c.set(0));
            let mut m = Mixer::new(MixerConfig::default());
            m.defer_voice_submission = true;
            m.set_callback(Some(count_filter));
            m.plugins = PluginRegistry::new("OneShotSpat".into(), String::new());
            assert_eq!(
                unsafe { m.register_audio_plugin(get_spat_defs as *const c_void) },
                1
            );
            m.add_clip(1, Clip::new(1, 48000, vec![0.5; 900]));
            m.update_source(
                10,
                SourceParams {
                    clip: 1,
                    volume: 1.0,
                    spatial_blend: 1.0,
                    flags: source_flags::SPATIAL_STEREO
                        | source_flags::SPATIALIZE
                        | source_flags::FILTER
                        | source_flags::COMPONENT_FILTER_TAIL,
                    filters: vec![make_echo()],
                    ..Default::default()
                },
            );
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                }
            ));
            m.update_suspension();
            let mut c0 = vec![0.0; 256 * 2];
            m.render(&mut c0, 2); // computes buffer 0 (1 callback), finishes main at 900
            assert_eq!(SPAT_FILTER_CALLS.with(Cell::get), 1);
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::PAUSE,
                    ..Default::default()
                }
            ));
            for step in 0..4 {
                let mut paused = vec![0.0; 256 * 2];
                m.render(&mut paused, 2);
                let peak = paused.iter().fold(0.0f32, |a, &b| a.max(b.abs()));
                assert!(
                    peak < 1e-6,
                    "Pause() on spatialized+script-filter source must silence output (step={step}, peak={peak})"
                );
            }
            assert_eq!(
                SPAT_FILTER_CALLS.with(Cell::get),
                1,
                "Pause() on spatialized+script-filter source must not invoke OnAudioFilterRead while paused"
            );
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::UNPAUSE,
                    ..Default::default()
                }
            ));
            let mut resumed = vec![0.0; 256 * 2];
            m.render(&mut resumed, 2);
            assert!(
                resumed.iter().fold(0.0f32, |a, &b| a.max(b.abs())) > 0.1,
                "UnPause() on spatialized+script-filter source must resume queued audio"
            );
        }

        // Case 6: Spatialized source (`has_spat = true`, no component filter) with deferred
        // `PlayOneShot` rendered at a straddling period (`100` frames, crossing `1024` inside
        // chunk `1000..1100`): iteration 2 at `filtered_offset == 2048` directly executes the
        // `!voices_running_now` guard, clearing the finished buffer without refilling a silent
        // 1024-frame spatializer buffer so the one-shot plays immediately after submission.
        let mut m = Mixer::new(MixerConfig::default());
        m.defer_voice_submission = true;
        m.plugins = PluginRegistry::new("OneShotSpat".into(), String::new());
        assert_eq!(
            unsafe { m.register_audio_plugin(get_spat_defs as *const c_void) },
            1
        );
        m.add_clip(1, Clip::new(1, 48000, vec![0.5; 900]));
        m.add_clip(2, Clip::new(1, 48000, vec![0.25; 1024]));
        m.update_source(
            10,
            SourceParams {
                clip: 1,
                volume: 1.0,
                spatial_blend: 1.0,
                flags: source_flags::SPATIAL_STEREO | source_flags::SPATIALIZE,
                ..Default::default()
            },
        );
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        m.update_suspension();
        let mut b0 = vec![0.0; 100 * 2];
        m.render(&mut b0, 2); // 0..100, finishes main at 900
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY_ONE_SHOT,
                clip: 2,
                volume_scale: 1.0,
                ..Default::default()
            }
        ));
        for _ in 0..9 {
            let mut drain = vec![0.0; 100 * 2];
            m.render(&mut drain, 2); // 100..1000
        }
        // Straddling chunk 10 (1000..1100): drains 1000..1024 (written=48) and hits iteration 2 at
        // filtered_offset == 2048 with voices_live == true && voices_running_now == false.
        let mut straddle = vec![0.0; 100 * 2];
        m.render(&mut straddle, 2);
        assert!(
            straddle.iter().fold(0.0f32, |a, &b| a.max(b.abs())) < 1e-6,
            "unsubmitted spatialized PlayOneShot must stay silent across straddling buffer 0 boundary"
        );
        m.update_suspension();
        let mut after = vec![0.0; 100 * 2];
        m.render(&mut after, 2); // 1100..1200: would be 0.0 if iteration 2 had refilled a silent buffer
        assert!(
            after.iter().fold(0.0f32, |a, &b| a.max(b.abs())) > 0.1,
            "deferred spatialized PlayOneShot must play immediately once submitted"
        );
    }

    /// A non-looping ambisonic clip rendered in device chunks plays out all frames of its final
    /// DSP buffer instead of dropping the unread remainder when the voice completes.
    #[test]
    fn ambisonic_non_looping_clip_plays_out_complete() {
        use super::super::{
            Clip, Mixer, MixerConfig, SourceParams,
            protocol::{AudioSourceCommand, command, source_flags},
        };

        unsafe extern "C" fn create_ok(s: *mut UnityAudioEffectState) -> i32 {
            unsafe {
                (*s).effectdata = std::ptr::null_mut();
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_ambi(
            _: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let ic = inch.max(1) as usize;
            let oc = outch.max(1) as usize;
            unsafe {
                let inp = std::slice::from_raw_parts(inbuf, len as usize * ic);
                let out = std::slice::from_raw_parts_mut(outbuf, len as usize * oc);
                out.fill(0.0);
                for f in 0..len as usize {
                    out[f * oc] = inp[f * ic];
                    if oc > 1 && ic > 1 {
                        out[f * oc + 1] = inp[f * ic + 1];
                    }
                }
            }
            UNITY_AUDIODSP_OK
        }

        static mut DEF: UnityAudioEffectDefinition = unsafe { std::mem::zeroed() };
        static mut PTR: *mut UnityAudioEffectDefinition = std::ptr::null_mut();
        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                DEF.structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                DEF.paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                DEF.flags = definition_flags::IS_AMBISONIC_DECODER
                    | definition_flags::USE_OUTPUT_CHANNEL_COUNT;
                DEF.create = Some(create_ok);
                DEF.process = Some(proc_ambi);
                for (j, &b) in b"PassAmbi\0".iter().enumerate() {
                    DEF.name[j] = b as c_char;
                }
                PTR = &raw mut DEF;
                *out = &raw mut PTR;
            }
            1
        }

        const CLIP_FRAMES: usize = 3000;
        let mut m = Mixer::new(MixerConfig::default());
        m.plugins = PluginRegistry::new(String::new(), "PassAmbi".into());
        assert_eq!(
            unsafe { m.register_audio_plugin(get_defs as *const c_void) },
            1
        );
        let mut clip = Clip::new(4, 48000, vec![0.5; CLIP_FRAMES * 4]);
        clip.ambisonic = true;
        m.add_clip(1, clip);
        m.update_source(
            10,
            SourceParams {
                clip: 1,
                volume: 1.0,
                flags: source_flags::SPATIAL_STEREO,
                ..Default::default()
            },
        );
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));

        let mut audible = 0usize;
        let mut out = vec![0.0; 256 * 2];
        for _ in 0..20 {
            m.render(&mut out, 2);
            for frame in out.chunks(2) {
                if frame[0].abs() > 1e-4 || frame[1].abs() > 1e-4 {
                    audible += 1;
                }
            }
        }
        assert_eq!(audible, CLIP_FRAMES);
    }

    /// A plugin whose `create` fails is not retried on every per-frame `update_source` or `Play`;
    /// it retries only after toggling `spatialize`, changing the selected plugin, or resetting
    /// audio.
    #[test]
    fn failing_plugin_create_is_not_retried_until_toggle_switch_or_reset() {
        use super::super::{
            Clip, Mixer, MixerConfig, SourceParams,
            protocol::{AudioSourceCommand, command, source_flags},
        };
        use std::sync::atomic::{AtomicUsize, Ordering};

        static SPAT_CREATES: AtomicUsize = AtomicUsize::new(0);
        static AMBI_CREATES: AtomicUsize = AtomicUsize::new(0);

        unsafe extern "C" fn fail_spat(_: *mut UnityAudioEffectState) -> i32 {
            SPAT_CREATES.fetch_add(1, Ordering::Relaxed);
            1 // UNITY_AUDIODSP_ERR_UNSUPPORTED
        }
        unsafe extern "C" fn fail_ambi(_: *mut UnityAudioEffectState) -> i32 {
            AMBI_CREATES.fetch_add(1, Ordering::Relaxed);
            1 // UNITY_AUDIODSP_ERR_UNSUPPORTED
        }

        static mut DEFS: [UnityAudioEffectDefinition; 2] = unsafe { std::mem::zeroed() };
        static mut PTRS: [*mut UnityAudioEffectDefinition; 2] = [std::ptr::null_mut(); 2];
        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                DEFS[0].structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                DEFS[0].paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                DEFS[0].flags = definition_flags::IS_SPATIALIZER;
                DEFS[0].create = Some(fail_spat);
                for (j, &b) in b"FailSpat\0".iter().enumerate() {
                    DEFS[0].name[j] = b as c_char;
                }
                DEFS[1].structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                DEFS[1].paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                DEFS[1].flags = definition_flags::IS_AMBISONIC_DECODER;
                DEFS[1].create = Some(fail_ambi);
                for (j, &b) in b"FailAmbi\0".iter().enumerate() {
                    DEFS[1].name[j] = b as c_char;
                }
                PTRS[0] = &raw mut DEFS[0];
                PTRS[1] = &raw mut DEFS[1];
                *out = &raw mut PTRS[0];
            }
            2
        }

        SPAT_CREATES.store(0, Ordering::Relaxed);
        AMBI_CREATES.store(0, Ordering::Relaxed);

        let mut m = Mixer::new(MixerConfig::default());
        m.plugins = PluginRegistry::new("FailSpat".into(), "FailAmbi".into());
        assert_eq!(
            unsafe { m.register_audio_plugin(get_defs as *const c_void) },
            2
        );
        let mut clip = Clip::new(4, 48000, vec![0.25; 1024 * 4]);
        clip.ambisonic = true;
        m.add_clip(1, clip);
        let params = SourceParams {
            clip: 1,
            volume: 1.0,
            flags: source_flags::SPATIAL_STEREO | source_flags::SPATIALIZE,
            ..Default::default()
        };
        for _ in 0..5 {
            m.update_source(10, params.clone());
        }
        assert_eq!(SPAT_CREATES.load(Ordering::Relaxed), 1);

        // Toggling spatialize retries once.
        m.source_set_spatialize(10, false);
        m.source_set_spatialize(10, true);
        for _ in 0..5 {
            m.update_source(10, params.clone());
        }
        assert_eq!(SPAT_CREATES.load(Ordering::Relaxed), 2);

        // Changing plugin selection retries once.
        assert!(m.set_spatializer_plugin_name(""));
        assert!(m.set_spatializer_plugin_name("FailSpat"));
        for _ in 0..5 {
            m.update_source(10, params.clone());
        }
        assert_eq!(SPAT_CREATES.load(Ordering::Relaxed), 3);

        // Ambisonic create is not retried across repeated Play() calls.
        for _ in 0..5 {
            assert!(m.command(
                10,
                &AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                }
            ));
        }
        assert_eq!(AMBI_CREATES.load(Ordering::Relaxed), 1);

        // Audio reset retries both.
        m.reconfigure(MixerConfig::default()).unwrap();
        m.update_source(10, params);
        assert_eq!(SPAT_CREATES.load(Ordering::Relaxed), 4);
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        assert_eq!(AMBI_CREATES.load(Ordering::Relaxed), 2);
    }

    /// A clipless OnAudioFilterRead generator with `spatialize = true` keeps its plain distance
    /// attenuation instead of adopting the spatializer plugin's distanceattenuationcallback.
    #[test]
    fn clipless_generator_with_spatialize_keeps_plain_attenuation() {
        use super::super::{
            Mixer, MixerConfig, SourceParams,
            protocol::{AudioSourceCommand, callback, command, source_flags},
            spatial::Listener,
        };
        use crate::Vector3;

        unsafe extern "C" fn create_attn(s: *mut UnityAudioEffectState) -> i32 {
            unsafe {
                let sd = (*s).spatializerdata;
                if !sd.is_null() {
                    (*sd).distanceattenuationcallback = Some(tiny_attn);
                }
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn tiny_attn(
            _: *mut UnityAudioEffectState,
            _: f32,
            _: f32,
            attenuation_out: *mut f32,
        ) -> i32 {
            unsafe {
                *attenuation_out = 0.05;
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_noop(
            _: *mut UnityAudioEffectState,
            _: *mut f32,
            outbuf: *mut f32,
            len: u32,
            _: i32,
            outch: i32,
        ) -> i32 {
            unsafe {
                std::ptr::write_bytes(outbuf, 0, len as usize * outch.max(0) as usize);
            }
            UNITY_AUDIODSP_OK
        }

        static mut DEF: UnityAudioEffectDefinition = unsafe { std::mem::zeroed() };
        static mut PTR: *mut UnityAudioEffectDefinition = std::ptr::null_mut();
        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                DEF.structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                DEF.paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                DEF.flags = definition_flags::IS_SPATIALIZER;
                DEF.create = Some(create_attn);
                DEF.process = Some(proc_noop);
                for (j, &b) in b"GenTinyAttn\0".iter().enumerate() {
                    DEF.name[j] = b as c_char;
                }
                PTR = &raw mut DEF;
                *out = &raw mut PTR;
            }
            1
        }

        extern "C" fn gen_dc(
            kind: i32,
            _handle: u64,
            data: *mut f32,
            length: i32,
            _channels: i32,
            _extra: i64,
        ) {
            if kind == callback::SOURCE_FILTER && !data.is_null() && length > 0 {
                let slice = unsafe { std::slice::from_raw_parts_mut(data, length as usize) };
                slice.fill(1.0);
            }
        }

        let mut m = Mixer::new(MixerConfig::default());
        m.plugins = PluginRegistry::new("GenTinyAttn".into(), String::new());
        assert_eq!(
            unsafe { m.register_audio_plugin(get_defs as *const c_void) },
            1
        );
        m.set_callback(Some(gen_dc));
        m.listener = Listener {
            position: Vector3 {
                x: 1.0,
                y: 2.0,
                z: 3.0,
            },
            ..Listener::default()
        };
        // Distance 5 with Linear 2..12 -> plain attenuation 0.7 (vs plugin callback 0.05).
        m.update_source(
            10,
            SourceParams {
                clip: 0,
                volume: 1.0,
                spatial_blend: 1.0,
                rolloff_mode: super::super::spatial::LINEAR,
                min_distance: 2.0,
                max_distance: 12.0,
                position: Vector3 {
                    x: 6.0,
                    y: 2.0,
                    z: 3.0,
                },
                flags: source_flags::SPATIAL_STEREO
                    | source_flags::SPATIALIZE
                    | source_flags::FILTER,
                ..Default::default()
            },
        );
        assert!(m.command(
            10,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        let mut out = vec![0.0; 1024 * 2];
        for chunk in out.chunks_mut(256 * 2) {
            m.render(chunk, 2);
        }
        let peak = out.iter().fold(0.0f32, |a, &b| a.max(b.abs()));
        assert!(
            (peak - 0.7).abs() < 0.02,
            "generator should keep plain Linear attenuation ~0.7, not plugin's 0.05 (peak={peak})"
        );
    }

    #[test]
    fn get_float_buffer_callback_matches_unity_6000_0() {
        use std::ffi::CStr;

        unsafe extern "C" fn get_buf(
            _state: *mut UnityAudioEffectState,
            name: *const c_char,
            buffer: *mut f32,
            numsamples: i32,
        ) -> i32 {
            let n = numsamples.max(0) as usize;
            let key = if name.is_null() {
                ""
            } else {
                unsafe { CStr::from_ptr(name) }.to_str().unwrap_or("")
            };
            if key == "Peak" {
                for i in 0..n {
                    unsafe { *buffer.add(i) = (i + 1) as f32 * 0.25 };
                }
                return UNITY_AUDIODSP_OK;
            }
            if key == "ErrorNonZero" {
                for i in 0..n {
                    unsafe { *buffer.add(i) = (i + 1) as f32 * 1.25 };
                }
                return 1;
            }
            if key == "NonFinite" {
                let vals = [f32::NAN, f32::NEG_INFINITY, f32::INFINITY, 0.25f32];
                for i in 0..n.min(vals.len()) {
                    unsafe { *buffer.add(i) = vals[i] };
                }
                return UNITY_AUDIODSP_OK;
            }
            1
        }

        static mut DEFS: [UnityAudioEffectDefinition; 2] = unsafe { std::mem::zeroed() };
        static mut PTRS: [*mut UnityAudioEffectDefinition; 2] = [std::ptr::null_mut(); 2];
        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                let names = [b"TestCbGain\0".as_slice(), b"TestNoBuf\0"];
                for i in 0..2 {
                    DEFS[i].structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                    DEFS[i].paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                    DEFS[i].flags = 0;
                    DEFS[i].getfloatbuffer = if i == 0 { Some(get_buf) } else { None };
                    for (j, &b) in names[i].iter().enumerate() {
                        DEFS[i].name[j] = b as c_char;
                    }
                    PTRS[i] = &raw mut DEFS[i];
                }
                *out = (&raw mut PTRS).cast();
            }
            2
        }

        let mut reg = PluginRegistry::default();
        assert_eq!(
            unsafe { reg.register_from_export(get_defs as *const c_void) },
            2
        );
        let cfg = MixerConfig::default();

        let mut with_cb = PluginInstance::new(
            reg.find_mixer_effect("TestCbGain").unwrap(),
            InstanceKind::MixerEffect,
            &cfg,
        )
        .unwrap();

        // Unity 6000.0.71f1 GetFloatBuffer returns res != 0 (false on UNITY_AUDIODSP_OK, true on non-zero).
        let mut out = [0.0f32; 4];
        assert!(!with_cb.get_float_buffer("Peak", &mut out));
        assert_eq!(out, [0.25, 0.5, 0.75, 1.0]);

        let mut out_nz = [0.0f32; 4];
        assert!(with_cb.get_float_buffer("ErrorNonZero", &mut out_nz));
        assert_eq!(out_nz, [1.25, 2.5, 3.75, 5.0]);

        let mut out_nf = [0.0f32; 4];
        assert!(!with_cb.get_float_buffer("NonFinite", &mut out_nf));
        assert!(out_nf[0].is_nan());
        assert!(out_nf[1].is_infinite() && out_nf[1].is_sign_negative());
        assert!(out_nf[2].is_infinite() && out_nf[2].is_sign_positive());
        assert_eq!(out_nf[3], 0.25);

        let mut out_unk = [0.0f32; 4];
        assert!(with_cb.get_float_buffer("Unknown", &mut out_unk));
        assert_eq!(out_unk, [0.0; 4]);

        let mut no_cb = PluginInstance::new(
            reg.find_mixer_effect("TestNoBuf").unwrap(),
            InstanceKind::MixerEffect,
            &cfg,
        )
        .unwrap();
        assert!(!no_cb.get_float_buffer("Peak", &mut out_unk));
        assert_eq!(out_unk, [0.0; 4]);
    }

    #[test]
    fn mixer_runs_native_plain_sidechain_spatialdata_and_non_stereo_spatializer() {
        use super::super::{
            Clip, Mixer, MixerConfig, SourceParams,
            effects::GroupSpec,
            mixer::speaker_mode,
            protocol::{AudioSourceCommand, command, source_flags},
        };
        use std::sync::atomic::{AtomicI32, AtomicU32, Ordering};

        static GAIN_CREATES: AtomicI32 = AtomicI32::new(0);
        static GAIN_RELEASES: AtomicI32 = AtomicI32::new(0);
        static GAIN_LAST_LEN: AtomicU32 = AtomicU32::new(0);
        static SC_FLAGS: AtomicU32 = AtomicU32::new(0);
        static SPAT_LAST_CH: AtomicI32 = AtomicI32::new(0);
        static SD_TX: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);

        struct GainInst {
            gain: f32,
        }
        unsafe extern "C" fn create_gain(s: *mut UnityAudioEffectState) -> i32 {
            GAIN_CREATES.fetch_add(1, Ordering::Relaxed);
            unsafe {
                (*s).effectdata = Box::into_raw(Box::new(GainInst { gain: 0.5 })) as *mut c_void
            };
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn release_gain(s: *mut UnityAudioEffectState) -> i32 {
            unsafe {
                if !(*s).effectdata.is_null() {
                    drop(Box::from_raw((*s).effectdata as *mut GainInst));
                    (*s).effectdata = std::ptr::null_mut();
                    GAIN_RELEASES.fetch_add(1, Ordering::Relaxed);
                }
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn set_gain(s: *mut UnityAudioEffectState, idx: i32, val: f32) -> i32 {
            if idx == 0 {
                unsafe { (*((*s).effectdata as *mut GainInst)).gain = val };
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_gain(
            s: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            GAIN_LAST_LEN.store(len, Ordering::Relaxed);
            let gain = unsafe { (*((*s).effectdata as *mut GainInst)).gain };
            let n = len as usize * inch.min(outch).max(0) as usize;
            for i in 0..n {
                unsafe { *outbuf.add(i) = *inbuf.add(i) * gain };
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_sc(
            s: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let st = unsafe { &*s };
            SC_FLAGS.store(st.flags, Ordering::Relaxed);
            let n = len as usize * inch.min(outch).max(0) as usize;
            for i in 0..n {
                let sc = if st.sidechainbuffer.is_null() {
                    0.0
                } else {
                    unsafe { *st.sidechainbuffer.add(i) }
                };
                unsafe { *outbuf.add(i) = *inbuf.add(i) + sc };
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_sd(
            s: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let st = unsafe { &*s };
            if !st.spatializerdata.is_null() {
                let tx = unsafe { (*st.spatializerdata).listenermatrix[12] };
                SD_TX.store(tx.to_bits(), Ordering::Relaxed);
            }
            let n = len as usize * inch.min(outch).max(0) as usize;
            unsafe { std::ptr::copy_nonoverlapping(inbuf, outbuf, n) };
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn proc_spat(
            _s: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            len: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            SPAT_LAST_CH.store(outch, Ordering::Relaxed);
            let ch = inch.min(outch).max(1) as usize;
            for f in 0..len as usize {
                let mut sum = 0.0f32;
                for c in 0..ch {
                    sum += unsafe { *inbuf.add(f * ch + c) };
                }
                for c in 0..ch {
                    unsafe { *outbuf.add(f * ch + c) = sum * 0.1 * (c + 1) as f32 };
                }
            }
            UNITY_AUDIODSP_OK
        }

        static mut P_GAIN: [UnityAudioParameterDefinition; 1] = [UnityAudioParameterDefinition {
            name: [0; 16],
            unit: [0; 16],
            description: std::ptr::null(),
            min: 0.0,
            max: 4.0,
            defaultval: 0.5,
            displayscale: 1.0,
            displayexponent: 1.0,
        }];
        static mut DEFS: [UnityAudioEffectDefinition; 4] = unsafe { std::mem::zeroed() };
        static mut PTRS: [*mut UnityAudioEffectDefinition; 4] = [std::ptr::null_mut(); 4];
        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                for (j, &b) in b"Gain\0".iter().enumerate() {
                    P_GAIN[0].name[j] = b as c_char;
                }
                let names = [
                    b"UnitGain\0".as_slice(),
                    b"UnitSC\0",
                    b"UnitSD\0",
                    b"UnitMultiSpat\0",
                ];
                let flags = [
                    0,
                    definition_flags::IS_SIDECHAIN_TARGET,
                    definition_flags::NEEDS_SPATIALIZER_DATA,
                    definition_flags::IS_SPATIALIZER,
                ];
                for i in 0..4 {
                    DEFS[i].structsize = size_of::<UnityAudioEffectDefinition>() as u32;
                    DEFS[i].paramstructsize = size_of::<UnityAudioParameterDefinition>() as u32;
                    DEFS[i].flags = flags[i];
                    for (j, &b) in names[i].iter().enumerate() {
                        DEFS[i].name[j] = b as c_char;
                    }
                    PTRS[i] = &raw mut DEFS[i];
                }
                DEFS[0].numparameters = 1;
                DEFS[0].paramdefs = (&raw const P_GAIN).cast();
                DEFS[0].create = Some(create_gain);
                DEFS[0].release = Some(release_gain);
                DEFS[0].setfloatparameter = Some(set_gain);
                DEFS[0].process = Some(proc_gain);
                DEFS[1].process = Some(proc_sc);
                DEFS[2].process = Some(proc_sd);
                DEFS[3].process = Some(proc_spat);
                *out = (&raw mut PTRS).cast();
            }
            4
        }

        let mut m = Mixer::new(MixerConfig::default());
        m.plugins = PluginRegistry::new("UnitMultiSpat".into(), String::new());
        assert_eq!(
            unsafe { m.register_audio_plugin(get_defs as *const c_void) },
            4
        );
        assert_eq!(
            m.plugins.mixer_effect_names(),
            vec!["UnitGain", "UnitSC", "UnitSD"]
        );
        assert!(m.plugins.effect_can_be_sidechain_target("UnitSC"));
        assert!(!m.plugins.effect_can_be_sidechain_target("UnitGain"));

        // Configure Master (with UnitGain + UnitSC + UnitSD) and Send group targeting UnitSC.
        let master: GroupSpec = serde_json::from_value(serde_json::json!({
            "handle": 1, "parent": 0, "mixer": 1, "muted": false, "bypass": false,
            "effects": [
                { "id": "fx-gain", "kind": "UnitGain", "nativePlugin": { "params": [10.0], "measured": true } },
                { "id": "fx-sc", "kind": "UnitSC", "nativePlugin": { "params": [], "measured": true } },
                { "id": "fx-sd", "kind": "UnitSD", "nativePlugin": { "params": [], "measured": true } }
            ]
        }))
        .unwrap();
        let sender: GroupSpec = serde_json::from_value(serde_json::json!({
            "handle": 2, "parent": 0, "mixer": 1, "muted": false, "bypass": false,
            "effects": [
                { "id": "fx-send", "kind": "Send", "sendTarget": "fx-sc", "sendLevel": 1.0 }
            ]
        }))
        .unwrap();
        m.configure_group(master).unwrap();
        m.configure_group(sender).unwrap();
        assert_eq!(GAIN_CREATES.load(Ordering::Relaxed), 1);

        // Set custom listener matrix translation x = 7.5 to verify NEEDS_SPATIALIZER_DATA.
        m.listener_matrix[12] = 7.5;
        m.add_clip(1, Clip::new(2, 48000, vec![0.1; 48000 * 2]));
        m.add_clip(2, Clip::new(2, 48000, vec![0.2; 48000 * 2]));
        m.update_source(
            1,
            SourceParams {
                clip: 1,
                group: 1,
                volume: 1.0,
                flags: source_flags::LOOP,
                ..Default::default()
            },
        );
        m.update_source(
            2,
            SourceParams {
                clip: 2,
                group: 2,
                volume: 1.0,
                flags: source_flags::LOOP,
                ..Default::default()
            },
        );
        assert!(m.command(
            1,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        assert!(m.command(
            2,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        m.update_suspension();

        // Block 0 (drained in 256-frame chunks) must already produce zero-latency output through
        // all 3 native plugins in series (UnitGain -> UnitSC -> UnitSD): after the 64-frame voice
        // startup fade, frame 128 of block 0 is already 0.1 * 4.0 + 0.2 (SendGrp) = 0.6
        // (sidechain is muted on block 0 per Unity's 1-block startup mute).
        let mut block0 = vec![0.0f32; 1024 * 2];
        for chunk in block0.chunks_mut(256 * 2) {
            m.render(chunk, 2);
        }
        assert_eq!(GAIN_LAST_LEN.load(Ordering::Relaxed), 1024);
        assert!(
            (block0[128 * 2] - 0.6).abs() < 0.02,
            "expected zero-latency block 0 frame 128 output ~0.6 through 3 chained native plugins, got {}",
            block0[128 * 2]
        );

        // Block 1 adds the 0.2 sidechain from SendGrp synchronously with zero extra latency -> 0.8.
        let mut out = vec![0.0f32; 1024 * 2];
        m.render(&mut out, 2);
        assert_eq!(
            SC_FLAGS.load(Ordering::Relaxed),
            state_flags::IS_PLAYING | state_flags::IS_SIDECHAIN_TARGET
        );
        assert_eq!(f32::from_bits(SD_TX.load(Ordering::Relaxed)), 7.5);
        assert!(
            (out[0] - 0.8).abs() < 0.02,
            "expected block 1 output ~0.8 with sidechain, got {}",
            out[0]
        );

        // Reconfigure to 5.1 (6ch) releases and recreates the mixer plugin, and runs non-stereo spatializer.
        let cfg51 = MixerConfig {
            speaker_mode: speaker_mode::MODE_5POINT1,
            ..Default::default()
        };
        m.reconfigure(cfg51).unwrap();
        assert_eq!(GAIN_RELEASES.load(Ordering::Relaxed), 1);
        assert_eq!(GAIN_CREATES.load(Ordering::Relaxed), 2);

        m.add_clip(3, Clip::new(1, 48000, vec![0.5; 48000]));
        m.update_source(
            3,
            SourceParams {
                clip: 3,
                volume: 1.0,
                spatial_blend: 1.0,
                flags: source_flags::LOOP | source_flags::SPATIALIZE | source_flags::SPATIAL_STEREO,
                ..Default::default()
            },
        );
        assert!(m.command(
            3,
            &AudioSourceCommand {
                kind: command::PLAY,
                ..Default::default()
            }
        ));
        let mut out51 = vec![0.0f32; 1024 * 6];
        for _ in 0..3 {
            m.render(&mut out51, 6);
        }
        assert_eq!(SPAT_LAST_CH.load(Ordering::Relaxed), 6);
        // Every channel 0..6 is tagged strictly increasing by UnitMultiSpat.
        for c in 1..6 {
            assert!(
                out51[c] > out51[c - 1] && out51[c] > 0.01,
                "expected channel {c} ({}) > channel {} ({})",
                out51[c],
                c - 1,
                out51[c - 1]
            );
        }
    }

    #[test]
    fn ambisonic_out_channels_follows_requested_speaker_mode_on_stereo_device() {
        use std::sync::atomic::{AtomicI32, Ordering};

        use crate::SourceParams;
        use crate::mixer::{Clip, Mixer, MixerConfig, speaker_mode};
        use crate::protocol::{AudioSourceCommand, command, source_flags};

        static LAST_AMBI_OUT_CH: AtomicI32 = AtomicI32::new(0);
        static mut AMBI_DEF: UnityAudioEffectDefinition = UnityAudioEffectDefinition {
            structsize: 0,
            paramstructsize: 0,
            apiversion: 0x010403,
            pluginversion: 0x010000,
            channels: 0,
            numparameters: 0,
            flags: definition_flags::IS_AMBISONIC_DECODER
                | definition_flags::USE_OUTPUT_CHANNEL_COUNT,
            name: [0; 32],
            create: Some(noop_cb),
            release: Some(noop_cb),
            reset: None,
            process: Some(ambi_proc),
            setposition: None,
            paramdefs: std::ptr::null(),
            setfloatparameter: None,
            getfloatparameter: None,
            getfloatbuffer: None,
        };
        static mut AMBI_DEF_PTRS: [*mut UnityAudioEffectDefinition; 1] = [std::ptr::null_mut()];

        unsafe extern "C" fn noop_cb(_: *mut UnityAudioEffectState) -> i32 {
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn ambi_proc(
            state: *mut UnityAudioEffectState,
            inbuf: *mut f32,
            outbuf: *mut f32,
            length: u32,
            inch: i32,
            outch: i32,
        ) -> i32 {
            let ambi_out = unsafe {
                let s = &*state;
                if s.ambisonicdata.is_null() {
                    0
                } else {
                    (*s.ambisonicdata).ambisonic_out_channels
                }
            };
            LAST_AMBI_OUT_CH.store(ambi_out, Ordering::Relaxed);
            let target_ch = outch.min(ambi_out.max(0));
            for f in 0..(length as usize) {
                for c in 0..(outch as usize) {
                    let v = if (c as i32) < target_ch && inch > 0 {
                        unsafe { *inbuf.add(f * (inch as usize) + (c % (inch as usize))) }
                    } else {
                        0.0
                    };
                    unsafe { *outbuf.add(f * (outch as usize) + c) = v };
                }
            }
            UNITY_AUDIODSP_OK
        }
        unsafe extern "C" fn get_defs(out: *mut *mut *mut UnityAudioEffectDefinition) -> i32 {
            unsafe {
                AMBI_DEF.structsize = std::mem::size_of::<UnityAudioEffectDefinition>() as u32;
                AMBI_DEF.paramstructsize =
                    std::mem::size_of::<UnityAudioParameterDefinition>() as u32;
                let name = b"UnitReqAmbi";
                for (i, &b) in name.iter().enumerate() {
                    AMBI_DEF.name[i] = b as c_char;
                }
                AMBI_DEF_PTRS[0] = &raw mut AMBI_DEF;
                *out = (&raw mut AMBI_DEF_PTRS).cast();
                1
            }
        }

        let mut m = Mixer::new(MixerConfig::default());
        m.plugins = PluginRegistry::new(String::new(), "UnitReqAmbi".into());
        unsafe {
            assert_eq!(m.plugins.register_from_export(get_defs as *const c_void), 1);
        }
        let mut samples = Vec::with_capacity(4096 * 4);
        for _ in 0..4096 {
            samples.extend_from_slice(&[0.4, 0.2, 0.1, 0.3]);
        }
        let mut clip = Clip::new(4, 48000, samples);
        clip.ambisonic = true;
        m.add_clip(1, clip);

        // Active layout stays Stereo (2ch device) while requested mode varies.
        for (requested, expected_ambi_out) in [
            (speaker_mode::MONO, 1),
            (speaker_mode::STEREO, 2),
            (speaker_mode::QUAD, 4),
            (speaker_mode::SURROUND, 5),
            (speaker_mode::MODE_5POINT1, 6),
            (speaker_mode::MODE_7POINT1, 8),
            (speaker_mode::PROLOGIC, 2),
        ] {
            let active = if requested == speaker_mode::MONO {
                speaker_mode::MONO
            } else if requested == speaker_mode::PROLOGIC {
                speaker_mode::PROLOGIC
            } else {
                speaker_mode::STEREO
            };
            m.reconfigure(MixerConfig {
                speaker_mode: active,
                ..Default::default()
            })
            .unwrap();
            m.requested_speaker_mode = requested;
            m.update_source(
                1,
                SourceParams {
                    clip: 1,
                    volume: 1.0,
                    spatial_blend: 0.0,
                    flags: source_flags::LOOP | source_flags::SPATIAL_STEREO,
                    ..Default::default()
                },
            );
            assert!(m.command(
                1,
                &AudioSourceCommand {
                    kind: command::PLAY,
                    ..Default::default()
                }
            ));
            let ch = MixerConfig::channels_for(active);
            let mut buf = vec![0.0f32; 1024 * ch];
            for _ in 0..3 {
                m.render(&mut buf, ch);
            }
            assert_eq!(
                LAST_AMBI_OUT_CH.load(Ordering::Relaxed),
                expected_ambi_out,
                "requested speaker_mode={requested}"
            );
            if requested == speaker_mode::MODE_5POINT1 {
                // 4ch [0.4, 0.2, 0.1, 0.3] downmixed to Stereo: L = 0.4 + 0.5*0.1 = 0.45, R = 0.2 + 0.5*0.3 = 0.35
                assert!((buf[0] - 0.45).abs() < 0.01, "L={}", buf[0]);
                assert!((buf[1] - 0.35).abs() < 0.01, "R={}", buf[1]);
            }
        }
    }
}
