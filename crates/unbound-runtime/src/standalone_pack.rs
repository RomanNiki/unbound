//! Self-contained desktop standalone player pack (`unbound-desktop-standalone-v2`):
//!
//! - Binary `UBC1` boot config (`<Data>/boot.ubc`) shared between `unbound-build` (writer),
//!   `unbound-player` (reader & runtime path injector), and `Unbound.PlayerHost` (C# decoder).
//! - Asset pack index (`<Data>/pack_index.json`) mapping GUIDs, Unity paths, `Resources/` keys,
//!   scenes, sprites, and baked `.udoc` / `.umesh` / `.utex` payloads.
//! - Runtime native handlers serving packed assets directly from `<Data>/` with zero dependency on
//!   Unity Editor files (`UNBOUND_UNITY`), `~/.cache/unbound`, `.meta` files, or raw source assets.
//! - [`StandaloneGame`]: slim desktop standalone game session implementing the frame loop via
//!   `Unbound.PlayerHost.PlayerEntry`.

use crate::{
    FrameInput, native_api,
    render_protocol::{ImportedTextureInfo, RenderBackend, owned, texture_format},
    state::{self, RuntimeState},
};
use anyhow::{Context, Result, anyhow, bail};
use base64::Engine as _;
use serde::{Deserialize, Serialize};
use serde_json::json;
use std::{
    collections::{BTreeMap, HashMap},
    fs,
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
};
use unbound_assets::Importer as _;
use unbound_bundle::utex::{UtexFormat, UtexImage};
use unbound_host::ManagedRuntime;
use unbound_shaders::bundle::PrecompiledShaderIndex;

/// Binary boot config magic (`"UBC1"`).
pub const BOOT_CONFIG_MAGIC: &[u8; 4] = b"UBC1";
/// Desktop standalone `UBC1` binary boot config format version (matches `PlayerEntry.cs`).
pub const DESKTOP_BOOT_CONFIG_VERSION: u32 = 100;

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopInputAxis {
    pub name: String,
    pub negative: String,
    pub positive: String,
    pub alt_negative: String,
    pub alt_positive: String,
    pub gravity: f32,
    pub dead: f32,
    pub sensitivity: f32,
    pub snap: bool,
    pub invert: bool,
    pub axis_type: i32,
    pub axis: i32,
    pub joy_num: i32,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopBuiltinEntry {
    pub file_id: i64,
    pub class_id: i32,
    pub name: String,
    pub path: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopRemovedBuiltinPath {
    pub path: String,
    pub replacement: String,
    pub message: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopScriptEntry {
    pub file_name: String,
    pub class_name: Option<String>,
    pub guid: String,
    pub namespace: Option<String>,
    pub execution_order: i32,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopPluginScriptEntry {
    pub file_id: i64,
    pub type_full_name: String,
    pub is_script_class: bool,
    pub is_plugin_asset: bool,
    pub is_nested: bool,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopAssemblyEntry {
    pub name: String,
    pub dll_file_name: String,
    pub plugin_guid: Option<String>,
    pub has_prebaked_identity: bool,
    pub identity_name: String,
    pub identity_version: String,
    pub is_reference_assembly: bool,
    pub scripts: Vec<DesktopScriptEntry>,
    pub has_prebaked_plugin_scripts: bool,
    pub plugin_scripts: Vec<DesktopPluginScriptEntry>,
}

/// Complete desktop standalone boot configuration stored in `<Data>/boot.ubc` (`UBC1` v100).
/// Runtime path fields (`data_dir`, `persistent_data_path`, etc.) are empty on disk so the built
/// player directory is 100% relocatable, and filled in memory by `unbound-player` before boot.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopBootConfig {
    // Runtime-injected paths & launch state (empty on disk, filled by unbound-player).
    pub data_dir: String,
    pub managed_dir: String,
    pub facade_dir: String,
    pub assemblies_dir: String,
    pub plugins_dir: String,
    pub streaming_assets_dir: String,
    pub persistent_data_path: String,
    pub player_prefs_path: String,
    pub graphics_device: String,
    pub rendering_threading_mode: String,
    pub screen_width: i32,
    pub screen_height: i32,
    pub batch_mode: bool,
    pub command_line: Vec<String>,

    // Baked build & PlayerSettings metadata.
    pub target_os: String,
    pub product_name: String,
    pub company_name: String,
    pub product_guid: String,
    pub bundle_id: String,
    pub version: String,
    pub unity_version: String,
    pub unity_revision: String,
    pub is_development_build: bool,
    pub default_screen_width: i32,
    pub default_screen_height: i32,
    pub fullscreen_mode: u8,
    pub resizable_window: bool,
    pub default_is_native_resolution: bool,
    pub run_in_background: bool,
    pub first_scene: String,
    pub build_scenes: Vec<(String, String)>,
    pub tags: Vec<String>,
    pub layers: Vec<String>,
    pub rendering_layers: Vec<String>,
    pub sorting_layers: Vec<(String, i32, bool)>,
    pub fixed_delta_time: f64,
    pub fixed_delta_time_ticks: bool,
    pub maximum_delta_time: f32,
    pub maximum_particle_delta_time: f32,
    pub time_scale: f32,
    pub active_input_handler: i32,
    pub input_axes: Vec<DesktopInputAxis>,
    pub color_space: i32,
    pub vsync_count: i32,
    pub transparency_sort_mode: i32,
    pub transparency_sort_axis: [f32; 3],
    pub tier_use_hdr: [bool; 3],
    pub shader_defines: Vec<String>,
    pub scripting_defines: Vec<String>,
    pub features: Vec<String>,
    pub disabled_modules: Vec<String>,
    pub preloaded_assets: Vec<(String, i64)>,
    pub builtins: BTreeMap<String, Vec<DesktopBuiltinEntry>>,
    pub builtin_removed_paths: Vec<DesktopRemovedBuiltinPath>,
    pub shader_guids: Vec<(String, String)>,
    pub shader_headers: Vec<(String, String)>,
    pub assemblies: Vec<DesktopAssemblyEntry>,
    pub has_runtime_initializer_manifest: bool,
    pub runtime_initializers: Vec<(String, String, String)>,
    pub native_plugins: Vec<String>,
    pub preloaded_native_plugins: Vec<String>,
    pub render_pipeline_json: String,
}

impl Default for DesktopBootConfig {
    fn default() -> Self {
        Self {
            data_dir: String::new(),
            managed_dir: String::new(),
            facade_dir: String::new(),
            assemblies_dir: String::new(),
            plugins_dir: String::new(),
            streaming_assets_dir: String::new(),
            persistent_data_path: String::new(),
            player_prefs_path: String::new(),
            graphics_device: "Vulkan".to_string(),
            rendering_threading_mode: "Direct".to_string(),
            screen_width: 1280,
            screen_height: 720,
            batch_mode: false,
            command_line: Vec::new(),
            target_os: String::new(),
            product_name: "UnboundPlayer".to_string(),
            company_name: "DefaultCompany".to_string(),
            product_guid: String::new(),
            bundle_id: "com.unbound.player".to_string(),
            version: "1.0.0".to_string(),
            unity_version: unbound_compat::DEFAULT_RELEASE.to_string(),
            unity_revision: String::new(),
            is_development_build: false,
            default_screen_width: 1024,
            default_screen_height: 768,
            fullscreen_mode: 1,
            resizable_window: false,
            default_is_native_resolution: true,
            run_in_background: true,
            first_scene: String::new(),
            build_scenes: Vec::new(),
            tags: Vec::new(),
            layers: Vec::new(),
            rendering_layers: Vec::new(),
            sorting_layers: Vec::new(),
            fixed_delta_time: 0.02,
            fixed_delta_time_ticks: false,
            maximum_delta_time: 0.33333334,
            maximum_particle_delta_time: 0.03,
            time_scale: 1.0,
            active_input_handler: 0,
            input_axes: Vec::new(),
            color_space: 0,
            vsync_count: 1,
            transparency_sort_mode: 0,
            transparency_sort_axis: [0.0, 0.0, 1.0],
            tier_use_hdr: [true, true, true],
            shader_defines: Vec::new(),
            scripting_defines: Vec::new(),
            features: Vec::new(),
            disabled_modules: Vec::new(),
            preloaded_assets: Vec::new(),
            builtins: BTreeMap::new(),
            builtin_removed_paths: Vec::new(),
            shader_guids: Vec::new(),
            shader_headers: Vec::new(),
            assemblies: Vec::new(),
            has_runtime_initializer_manifest: false,
            runtime_initializers: Vec::new(),
            native_plugins: Vec::new(),
            preloaded_native_plugins: Vec::new(),
            render_pipeline_json: String::new(),
        }
    }
}

struct BinWriter {
    buf: Vec<u8>,
}

impl BinWriter {
    fn with_capacity(cap: usize) -> Self {
        Self {
            buf: Vec::with_capacity(cap),
        }
    }
    fn u8(&mut self, v: u8) {
        self.buf.push(v);
    }
    fn bool(&mut self, v: bool) {
        self.buf.push(u8::from(v));
    }
    fn i32(&mut self, v: i32) {
        self.buf.extend_from_slice(&v.to_le_bytes());
    }
    fn u32(&mut self, v: u32) {
        self.buf.extend_from_slice(&v.to_le_bytes());
    }
    fn i64(&mut self, v: i64) {
        self.buf.extend_from_slice(&v.to_le_bytes());
    }
    fn f32(&mut self, v: f32) {
        self.buf.extend_from_slice(&v.to_le_bytes());
    }
    fn f64(&mut self, v: f64) {
        self.buf.extend_from_slice(&v.to_le_bytes());
    }
    fn len(&mut self, len: usize) {
        self.u32(u32::try_from(len).expect("UBC1 sequence exceeds u32::MAX"));
    }
    fn str(&mut self, s: &str) {
        self.len(s.len());
        self.buf.extend_from_slice(s.as_bytes());
    }
    fn opt_str(&mut self, s: Option<&str>) {
        match s {
            Some(v) => {
                self.bool(true);
                self.str(v);
            }
            None => self.bool(false),
        }
    }
    fn str_list(&mut self, list: &[String]) {
        self.len(list.len());
        for s in list {
            self.str(s);
        }
    }
}

struct BinReader<'a> {
    data: &'a [u8],
    pos: usize,
}

impl<'a> BinReader<'a> {
    fn new(data: &'a [u8]) -> Self {
        Self { data, pos: 0 }
    }
    fn take(&mut self, n: usize) -> Result<&'a [u8]> {
        let end = self
            .pos
            .checked_add(n)
            .ok_or_else(|| anyhow!("UBC1 length overflow"))?;
        if end > self.data.len() {
            bail!(
                "truncated UBC1 boot config at offset {} (need {n}, len {})",
                self.pos,
                self.data.len()
            );
        }
        let slice = &self.data[self.pos..end];
        self.pos = end;
        Ok(slice)
    }
    fn u8(&mut self) -> Result<u8> {
        Ok(self.take(1)?[0])
    }
    fn bool(&mut self) -> Result<bool> {
        Ok(self.u8()? != 0)
    }
    fn i32(&mut self) -> Result<i32> {
        Ok(i32::from_le_bytes(self.take(4)?.try_into()?))
    }
    fn u32(&mut self) -> Result<u32> {
        Ok(u32::from_le_bytes(self.take(4)?.try_into()?))
    }
    fn i64(&mut self) -> Result<i64> {
        Ok(i64::from_le_bytes(self.take(8)?.try_into()?))
    }
    fn f32(&mut self) -> Result<f32> {
        Ok(f32::from_le_bytes(self.take(4)?.try_into()?))
    }
    fn f64(&mut self) -> Result<f64> {
        Ok(f64::from_le_bytes(self.take(8)?.try_into()?))
    }
    fn len(&mut self) -> Result<usize> {
        usize::try_from(self.u32()?).context("UBC1 length overflow")
    }
    fn str(&mut self) -> Result<String> {
        let len = self.len()?;
        let bytes = self.take(len)?;
        String::from_utf8(bytes.to_vec()).context("invalid UTF-8 in UBC1 boot config")
    }
    fn opt_str(&mut self) -> Result<Option<String>> {
        if self.bool()? {
            Ok(Some(self.str()?))
        } else {
            Ok(None)
        }
    }
    fn str_list(&mut self) -> Result<Vec<String>> {
        let n = self.len()?;
        let mut out = Vec::with_capacity(n.min(4096));
        for _ in 0..n {
            out.push(self.str()?);
        }
        Ok(out)
    }
}

impl DesktopBootConfig {
    /// Encodes this boot configuration into the binary `UBC1` v100 wire format.
    pub fn encode_ubc1(&self) -> Vec<u8> {
        let mut w = BinWriter::with_capacity(16 * 1024);
        w.buf.extend_from_slice(BOOT_CONFIG_MAGIC);
        w.u32(DESKTOP_BOOT_CONFIG_VERSION);

        w.str(&self.data_dir);
        w.str(&self.managed_dir);
        w.str(&self.facade_dir);
        w.str(&self.assemblies_dir);
        w.str(&self.plugins_dir);
        w.str(&self.streaming_assets_dir);
        w.str(&self.persistent_data_path);
        w.str(&self.player_prefs_path);
        w.str(&self.graphics_device);
        w.str(&self.rendering_threading_mode);
        w.i32(self.screen_width);
        w.i32(self.screen_height);
        w.bool(self.batch_mode);
        w.str_list(&self.command_line);

        w.str(&self.target_os);
        w.str(&self.product_name);
        w.str(&self.company_name);
        w.str(&self.product_guid);
        w.str(&self.bundle_id);
        w.str(&self.version);
        w.str(&self.unity_version);
        w.str(&self.unity_revision);
        w.bool(self.is_development_build);
        w.i32(self.default_screen_width);
        w.i32(self.default_screen_height);
        w.u8(self.fullscreen_mode);
        w.bool(self.resizable_window);
        w.bool(self.default_is_native_resolution);
        w.bool(self.run_in_background);
        w.str(&self.first_scene);

        w.len(self.build_scenes.len());
        for (path, guid) in &self.build_scenes {
            w.str(path);
            w.str(guid);
        }
        w.str_list(&self.tags);
        w.str_list(&self.layers);
        w.str_list(&self.rendering_layers);
        w.len(self.sorting_layers.len());
        for (name, id, locked) in &self.sorting_layers {
            w.str(name);
            w.i32(*id);
            w.bool(*locked);
        }
        w.f64(self.fixed_delta_time);
        w.bool(self.fixed_delta_time_ticks);
        w.f32(self.maximum_delta_time);
        w.f32(self.maximum_particle_delta_time);
        w.f32(self.time_scale);
        w.i32(self.active_input_handler);

        w.len(self.input_axes.len());
        for a in &self.input_axes {
            w.str(&a.name);
            w.str(&a.negative);
            w.str(&a.positive);
            w.str(&a.alt_negative);
            w.str(&a.alt_positive);
            w.f32(a.gravity);
            w.f32(a.dead);
            w.f32(a.sensitivity);
            w.bool(a.snap);
            w.bool(a.invert);
            w.i32(a.axis_type);
            w.i32(a.axis);
            w.i32(a.joy_num);
        }

        w.i32(self.color_space);
        w.i32(self.vsync_count);
        w.i32(self.transparency_sort_mode);
        for c in self.transparency_sort_axis {
            w.f32(c);
        }
        for h in self.tier_use_hdr {
            w.bool(h);
        }
        w.str_list(&self.shader_defines);
        w.str_list(&self.scripting_defines);
        w.str_list(&self.features);
        w.str_list(&self.disabled_modules);

        w.len(self.preloaded_assets.len());
        for (guid, fid) in &self.preloaded_assets {
            w.str(guid);
            w.i64(*fid);
        }

        w.len(self.builtins.len());
        for (kind, entries) in &self.builtins {
            w.str(kind);
            w.len(entries.len());
            for e in entries {
                w.i64(e.file_id);
                w.i32(e.class_id);
                w.str(&e.name);
                w.str(&e.path);
            }
        }

        w.len(self.builtin_removed_paths.len());
        for r in &self.builtin_removed_paths {
            w.str(&r.path);
            w.str(&r.replacement);
            w.str(&r.message);
        }

        w.len(self.shader_guids.len());
        for (guid, name) in &self.shader_guids {
            w.str(guid);
            w.str(name);
        }

        w.len(self.shader_headers.len());
        for (name, hdr) in &self.shader_headers {
            w.str(name);
            w.str(hdr);
        }

        w.len(self.assemblies.len());
        for asm in &self.assemblies {
            w.str(&asm.name);
            w.str(&asm.dll_file_name);
            w.opt_str(asm.plugin_guid.as_deref());
            w.bool(asm.has_prebaked_identity);
            w.str(&asm.identity_name);
            w.str(&asm.identity_version);
            w.bool(asm.is_reference_assembly);
            w.len(asm.scripts.len());
            for sc in &asm.scripts {
                w.str(&sc.file_name);
                w.opt_str(sc.class_name.as_deref());
                w.str(&sc.guid);
                w.opt_str(sc.namespace.as_deref());
                w.i32(sc.execution_order);
            }
            w.bool(asm.has_prebaked_plugin_scripts);
            w.len(asm.plugin_scripts.len());
            for ps in &asm.plugin_scripts {
                w.i64(ps.file_id);
                w.str(&ps.type_full_name);
                let flags = u8::from(ps.is_script_class)
                    | (u8::from(ps.is_plugin_asset) << 1)
                    | (u8::from(ps.is_nested) << 2);
                w.u8(flags);
            }
        }

        w.bool(self.has_runtime_initializer_manifest);
        w.len(self.runtime_initializers.len());
        for (asm, ty, method) in &self.runtime_initializers {
            w.str(asm);
            w.str(ty);
            w.str(method);
        }

        w.str_list(&self.native_plugins);
        w.str_list(&self.preloaded_native_plugins);
        w.str(&self.render_pipeline_json);
        w.buf
    }

    /// Decodes a binary `UBC1` v100 boot configuration buffer.
    pub fn decode_ubc1(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < 8 || &bytes[..4] != BOOT_CONFIG_MAGIC {
            bail!("invalid desktop UBC1 boot config magic");
        }
        let mut r = BinReader::new(&bytes[4..]);
        let version = r.u32()?;
        if version != DESKTOP_BOOT_CONFIG_VERSION {
            bail!(
                "unsupported desktop UBC1 boot config version {version} (expected {DESKTOP_BOOT_CONFIG_VERSION})"
            );
        }

        let mut cfg = DesktopBootConfig {
            data_dir: r.str()?,
            managed_dir: r.str()?,
            facade_dir: r.str()?,
            assemblies_dir: r.str()?,
            plugins_dir: r.str()?,
            streaming_assets_dir: r.str()?,
            persistent_data_path: r.str()?,
            player_prefs_path: r.str()?,
            graphics_device: r.str()?,
            rendering_threading_mode: r.str()?,
            screen_width: r.i32()?,
            screen_height: r.i32()?,
            batch_mode: r.bool()?,
            command_line: r.str_list()?,
            target_os: r.str()?,
            product_name: r.str()?,
            company_name: r.str()?,
            product_guid: r.str()?,
            bundle_id: r.str()?,
            version: r.str()?,
            unity_version: r.str()?,
            unity_revision: r.str()?,
            is_development_build: r.bool()?,
            default_screen_width: r.i32()?,
            default_screen_height: r.i32()?,
            fullscreen_mode: r.u8()?,
            resizable_window: r.bool()?,
            default_is_native_resolution: r.bool()?,
            run_in_background: r.bool()?,
            first_scene: r.str()?,
            ..Default::default()
        };

        let scene_count = r.len()?;
        cfg.build_scenes.reserve(scene_count.min(1024));
        for _ in 0..scene_count {
            cfg.build_scenes.push((r.str()?, r.str()?));
        }
        cfg.tags = r.str_list()?;
        cfg.layers = r.str_list()?;
        cfg.rendering_layers = r.str_list()?;
        let sl_count = r.len()?;
        cfg.sorting_layers.reserve(sl_count.min(1024));
        for _ in 0..sl_count {
            cfg.sorting_layers.push((r.str()?, r.i32()?, r.bool()?));
        }
        cfg.fixed_delta_time = r.f64()?;
        cfg.fixed_delta_time_ticks = r.bool()?;
        cfg.maximum_delta_time = r.f32()?;
        cfg.maximum_particle_delta_time = r.f32()?;
        cfg.time_scale = r.f32()?;
        cfg.active_input_handler = r.i32()?;

        let axis_count = r.len()?;
        cfg.input_axes.reserve(axis_count.min(1024));
        for _ in 0..axis_count {
            cfg.input_axes.push(DesktopInputAxis {
                name: r.str()?,
                negative: r.str()?,
                positive: r.str()?,
                alt_negative: r.str()?,
                alt_positive: r.str()?,
                gravity: r.f32()?,
                dead: r.f32()?,
                sensitivity: r.f32()?,
                snap: r.bool()?,
                invert: r.bool()?,
                axis_type: r.i32()?,
                axis: r.i32()?,
                joy_num: r.i32()?,
            });
        }

        cfg.color_space = r.i32()?;
        cfg.vsync_count = r.i32()?;
        cfg.transparency_sort_mode = r.i32()?;
        cfg.transparency_sort_axis = [r.f32()?, r.f32()?, r.f32()?];
        cfg.tier_use_hdr = [r.bool()?, r.bool()?, r.bool()?];
        cfg.shader_defines = r.str_list()?;
        cfg.scripting_defines = r.str_list()?;
        cfg.features = r.str_list()?;
        cfg.disabled_modules = r.str_list()?;

        let preload_count = r.len()?;
        cfg.preloaded_assets.reserve(preload_count.min(1024));
        for _ in 0..preload_count {
            cfg.preloaded_assets.push((r.str()?, r.i64()?));
        }

        let builtin_tables = r.len()?;
        for _ in 0..builtin_tables {
            let kind = r.str()?;
            let count = r.len()?;
            let mut entries = Vec::with_capacity(count.min(4096));
            for _ in 0..count {
                entries.push(DesktopBuiltinEntry {
                    file_id: r.i64()?,
                    class_id: r.i32()?,
                    name: r.str()?,
                    path: r.str()?,
                });
            }
            cfg.builtins.insert(kind, entries);
        }

        let removed_count = r.len()?;
        cfg.builtin_removed_paths.reserve(removed_count.min(1024));
        for _ in 0..removed_count {
            cfg.builtin_removed_paths.push(DesktopRemovedBuiltinPath {
                path: r.str()?,
                replacement: r.str()?,
                message: r.str()?,
            });
        }

        let sg_count = r.len()?;
        cfg.shader_guids.reserve(sg_count.min(4096));
        for _ in 0..sg_count {
            cfg.shader_guids.push((r.str()?, r.str()?));
        }

        let sh_count = r.len()?;
        cfg.shader_headers.reserve(sh_count.min(4096));
        for _ in 0..sh_count {
            cfg.shader_headers.push((r.str()?, r.str()?));
        }

        let asm_count = r.len()?;
        cfg.assemblies.reserve(asm_count.min(1024));
        for _ in 0..asm_count {
            let mut entry = DesktopAssemblyEntry {
                name: r.str()?,
                dll_file_name: r.str()?,
                plugin_guid: r.opt_str()?,
                has_prebaked_identity: r.bool()?,
                identity_name: r.str()?,
                identity_version: r.str()?,
                is_reference_assembly: r.bool()?,
                scripts: Vec::new(),
                has_prebaked_plugin_scripts: false,
                plugin_scripts: Vec::new(),
            };
            let sc_count = r.len()?;
            entry.scripts.reserve(sc_count.min(4096));
            for _ in 0..sc_count {
                entry.scripts.push(DesktopScriptEntry {
                    file_name: r.str()?,
                    class_name: r.opt_str()?,
                    guid: r.str()?,
                    namespace: r.opt_str()?,
                    execution_order: r.i32()?,
                });
            }
            entry.has_prebaked_plugin_scripts = r.bool()?;
            let ps_count = r.len()?;
            entry.plugin_scripts.reserve(ps_count.min(4096));
            for _ in 0..ps_count {
                let file_id = r.i64()?;
                let type_full_name = r.str()?;
                let flags = r.u8()?;
                entry.plugin_scripts.push(DesktopPluginScriptEntry {
                    file_id,
                    type_full_name,
                    is_script_class: (flags & 1) != 0,
                    is_plugin_asset: (flags & 2) != 0,
                    is_nested: (flags & 4) != 0,
                });
            }
            cfg.assemblies.push(entry);
        }

        cfg.has_runtime_initializer_manifest = r.bool()?;
        let ri_count = r.len()?;
        cfg.runtime_initializers.reserve(ri_count.min(4096));
        for _ in 0..ri_count {
            cfg.runtime_initializers
                .push((r.str()?, r.str()?, r.str()?));
        }

        cfg.native_plugins = r.str_list()?;
        cfg.preloaded_native_plugins = r.str_list()?;
        cfg.render_pipeline_json = r.str()?;
        Ok(cfg)
    }
}

/// Compact sprite slice metadata stored in `<Data>/pack_index.json`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopPackedSpriteMeta {
    pub file_id: i64,
    pub name: String,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub sprite_id: String,
    pub rect: [f32; 4],
    pub pivot: [f32; 2],
    pub border: [f32; 4],
    pub pixels_per_unit: f32,
    pub mesh_type: i32,
    #[serde(default)]
    pub polygon: bool,
}

/// Compact `TextureImporter` metadata stored in `<Data>/pack_index.json`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopPackedTextureMeta {
    pub srgb: bool,
    pub filter_mode: i32,
    pub wrap_u: i32,
    pub wrap_v: i32,
    pub wrap_w: i32,
    pub aniso_level: i32,
    pub readable: bool,
    #[serde(default)]
    pub alpha_is_transparency: bool,
    #[serde(default)]
    pub is_cubemap: bool,
    #[serde(default)]
    pub usage_mode: i32,
    #[serde(default)]
    pub ignore_mipmap_limit: bool,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub sprites: Vec<DesktopPackedSpriteMeta>,
}

fn default_audio_preload() -> i32 {
    1
}

/// Compact `AudioImporter` metadata stored in `<Data>/pack_index.json` so standalone players
/// register unloaded backed audio clips without eagerly decoding every audio asset into RAM.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopPackedAudioMeta {
    pub frames: i32,
    pub channels: i32,
    pub frequency: i32,
    #[serde(default)]
    pub load_type: i32,
    #[serde(default = "default_audio_preload")]
    pub preload: i32,
    #[serde(default)]
    pub load_in_background: i32,
    #[serde(default)]
    pub ambisonic: i32,
    #[serde(default)]
    pub compression_format: i32,
    #[serde(default)]
    pub is_tracker: i32,
}

/// One indexed asset entry inside `<Data>/pack_index.json`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopPackedAsset {
    pub guid: String,
    pub unity_path: String,
    pub pack_path: String,
    pub kind: String,
    #[serde(default)]
    pub main_file_id: i64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub main_name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub shader_name: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub texture: Option<DesktopPackedTextureMeta>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub audio: Option<DesktopPackedAudioMeta>,
}

/// One packed build scene inside `<Data>/pack_index.json`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopPackedScene {
    pub build_index: usize,
    pub unity_path: String,
    pub pack_path: String,
    #[serde(default)]
    pub guid: String,
}

/// Baked audio settings serialized into `<Data>/pack_index.json`.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopAudioSettings {
    pub volume: f32,
    pub rolloff_scale: f32,
    pub doppler_factor: f32,
    pub speaker_mode: i32,
    pub sample_rate: u32,
    pub dsp_buffer_size: u32,
    pub virtual_voices: u32,
    pub real_voices: u32,
    pub disable_audio: bool,
    pub spatializer_plugin: String,
    pub ambisonic_decoder_plugin: String,
}

impl Default for DesktopAudioSettings {
    fn default() -> Self {
        let d = crate::audio::ProjectAudioSettings::default();
        Self {
            volume: d.volume,
            rolloff_scale: d.rolloff_scale,
            doppler_factor: d.doppler_factor,
            speaker_mode: d.speaker_mode,
            sample_rate: d.sample_rate,
            dsp_buffer_size: d.dsp_buffer_size,
            virtual_voices: d.virtual_voices,
            real_voices: d.real_voices,
            disable_audio: d.disable_audio,
            spatializer_plugin: d.spatializer_plugin,
            ambisonic_decoder_plugin: d.ambisonic_decoder_plugin,
        }
    }
}

impl From<&crate::audio::ProjectAudioSettings> for DesktopAudioSettings {
    fn from(s: &crate::audio::ProjectAudioSettings) -> Self {
        Self {
            volume: s.volume,
            rolloff_scale: s.rolloff_scale,
            doppler_factor: s.doppler_factor,
            speaker_mode: s.speaker_mode,
            sample_rate: s.sample_rate,
            dsp_buffer_size: s.dsp_buffer_size,
            virtual_voices: s.virtual_voices,
            real_voices: s.real_voices,
            disable_audio: s.disable_audio,
            spatializer_plugin: s.spatializer_plugin.clone(),
            ambisonic_decoder_plugin: s.ambisonic_decoder_plugin.clone(),
        }
    }
}

impl From<&DesktopAudioSettings> for crate::audio::ProjectAudioSettings {
    fn from(s: &DesktopAudioSettings) -> Self {
        Self {
            volume: s.volume,
            rolloff_scale: s.rolloff_scale,
            doppler_factor: s.doppler_factor,
            speaker_mode: s.speaker_mode,
            sample_rate: s.sample_rate,
            dsp_buffer_size: s.dsp_buffer_size,
            virtual_voices: s.virtual_voices,
            real_voices: s.real_voices,
            disable_audio: s.disable_audio,
            spatializer_plugin: s.spatializer_plugin.clone(),
            ambisonic_decoder_plugin: s.ambisonic_decoder_plugin.clone(),
        }
    }
}

/// Complete runtime asset index stored at `<Data>/pack_index.json`.
#[derive(Debug, Clone, Default, Serialize, Deserialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct DesktopPackIndex {
    pub format_version: u32,
    pub unity_version: String,
    pub scenes: Vec<DesktopPackedScene>,
    pub assets: Vec<DesktopPackedAsset>,
    #[serde(default)]
    pub project_settings_docs: BTreeMap<String, String>,
    #[serde(default)]
    pub audio_settings: DesktopAudioSettings,
    #[serde(default)]
    pub shader_headers: BTreeMap<String, String>,
}

/// Runtime standalone asset pack loaded from `<Data>/` by `unbound-player`.
pub struct StandalonePack {
    pub data_dir: PathBuf,
    pub index: DesktopPackIndex,
    pub precompiled_shaders: Option<Arc<PrecompiledShaderIndex>>,
    by_guid: HashMap<String, usize>,
    by_path: HashMap<String, usize>,
    scene_by_path: HashMap<String, usize>,
    scene_by_guid: HashMap<String, usize>,
    resources_by_key: HashMap<String, Vec<usize>>,
    shader_guid_by_name: HashMap<String, String>,
    texture_dimensions: Mutex<HashMap<String, (u32, u32)>>,
}

impl StandalonePack {
    /// Opens `<data_dir>/pack_index.json` and builds O(1) lookup tables.
    pub fn open(
        data_dir: &Path,
        precompiled_shaders: Option<Arc<PrecompiledShaderIndex>>,
    ) -> Result<Self> {
        let index_path = data_dir.join("pack_index.json");
        let text = fs::read_to_string(&index_path)
            .with_context(|| format!("reading {}", index_path.display()))?;
        let index: DesktopPackIndex = serde_json::from_str(&text)
            .with_context(|| format!("parsing {}", index_path.display()))?;

        let mut by_guid = HashMap::with_capacity(index.assets.len());
        let mut by_path = HashMap::with_capacity(index.assets.len());
        let mut resources_by_key: HashMap<String, Vec<usize>> = HashMap::new();
        let mut shader_guid_by_name = HashMap::new();

        for (i, a) in index.assets.iter().enumerate() {
            let guid_lower = a.guid.to_ascii_lowercase();
            let path_lower = a.unity_path.replace('\\', "/").to_ascii_lowercase();
            by_guid.insert(guid_lower.clone(), i);
            by_path.insert(path_lower.clone(), i);
            if let Some(ref sname) = a.shader_name
                && !sname.is_empty()
            {
                shader_guid_by_name.insert(sname.to_ascii_lowercase(), guid_lower);
            }
            if let Some(res_key) = resources_key_from_unity_path(&a.unity_path) {
                resources_by_key.entry(res_key).or_default().push(i);
            }
        }

        let mut scene_by_path = HashMap::with_capacity(index.scenes.len());
        let mut scene_by_guid = HashMap::with_capacity(index.scenes.len());
        for (i, s) in index.scenes.iter().enumerate() {
            scene_by_path.insert(s.unity_path.replace('\\', "/").to_ascii_lowercase(), i);
            if !s.guid.is_empty() {
                scene_by_guid.insert(s.guid.to_ascii_lowercase(), i);
            }
        }

        Ok(Self {
            data_dir: data_dir.to_path_buf(),
            index,
            precompiled_shaders,
            by_guid,
            by_path,
            scene_by_path,
            scene_by_guid,
            resources_by_key,
            shader_guid_by_name,
            texture_dimensions: Mutex::new(HashMap::new()),
        })
    }

    pub fn unity_version(&self) -> unbound_compat::UnityVersion {
        self.index
            .unity_version
            .parse()
            .unwrap_or_else(|_| unbound_compat::DEFAULT_RELEASE.parse().unwrap())
    }

    pub fn audio_settings(&self) -> crate::audio::ProjectAudioSettings {
        crate::audio::ProjectAudioSettings::from(&self.index.audio_settings)
    }

    pub fn asset_by_guid(&self, guid: &str) -> Option<&DesktopPackedAsset> {
        let idx = *self.by_guid.get(&guid.to_ascii_lowercase())?;
        self.index.assets.get(idx)
    }

    pub fn asset_by_path(&self, path: &str) -> Option<&DesktopPackedAsset> {
        let mut norm = path.replace('\\', "/");
        const SCHEME: &str = "project://database/";
        if norm
            .get(..SCHEME.len())
            .is_some_and(|prefix| prefix.eq_ignore_ascii_case(SCHEME))
        {
            norm = norm[SCHEME.len()..].to_string();
        }
        if let Some(idx) = norm.find('?') {
            norm.truncate(idx);
        }
        if let Some(idx) = norm.find('#') {
            norm.truncate(idx);
        }
        let trimmed = norm.trim_start_matches('/');
        let key = trimmed.to_ascii_lowercase();
        if let Some(&idx) = self.by_path.get(&key) {
            return self.index.assets.get(idx);
        }
        if key.contains('%') {
            let decoded = percent_decode_path(trimmed).to_ascii_lowercase();
            if let Some(&idx) = self.by_path.get(&decoded) {
                return self.index.assets.get(idx);
            }
        }
        None
    }

    /// Synthesizes an [`unbound_project::AssetDb`] backed by the packed files in `<Data>/`
    /// so shared helpers (`lighting-data`, `fonts`, etc.) resolve GUIDs without scanning disk.
    pub fn build_asset_db(&self) -> unbound_project::AssetDb {
        let mut db = unbound_project::AssetDb::default();
        for a in &self.index.assets {
            let Some(guid) = unbound_yaml::Guid::parse(&a.guid) else {
                continue;
            };
            db.insert(unbound_project::assetdb::Asset {
                guid,
                path: a.unity_path.clone(),
                is_folder: false,
                file: self.data_dir.join(&a.pack_path),
                labels: Vec::new(),
                importer: None,
                bundle: Default::default(),
                execution_order: 0,
                info: Default::default(),
            });
        }
        db
    }

    fn read_packed_docs(&self, pack_path: &str) -> Result<Vec<u8>> {
        let file = self.data_dir.join(pack_path);
        if pack_path.ends_with(".udoc") {
            let bytes = fs::read(&file).with_context(|| format!("reading {}", file.display()))?;
            return unbound_bundle::udoc::decode(&bytes);
        }
        if pack_path.ends_with(".umesh") {
            return unbound_bundle::umesh::read_docs_blob_from_file(&file);
        }
        let bytes = fs::read(&file).with_context(|| format!("reading {}", file.display()))?;
        if unbound_bundle::udoc::is_udoc(&bytes) {
            return unbound_bundle::udoc::decode(&bytes);
        }
        if unbound_bundle::umesh::is_umesh(&bytes) {
            return unbound_bundle::umesh::read_docs_blob(&bytes);
        }
        if unbound_assets::serialized::is_binary(&bytes) {
            let docs = unbound_assets::serialized::documents(&bytes)?;
            return Ok(unbound_scene::encode_documents(&docs));
        }
        let docs = unbound_scene::read_documents(&file)?;
        Ok(unbound_scene::encode_documents(&docs))
    }

    /// Resolves `NativeApi::load_documents` directly from packed `.udoc`, `.umesh`, or settings docs.
    pub fn load_documents(&self, key: &str) -> Result<Vec<u8>> {
        if let Some(bundle) = key.strip_prefix("bundle:") {
            return crate::bundles::documents(bundle);
        }
        if let Some(inner) = key.strip_prefix("offmain:") {
            return self.load_documents(inner);
        }
        if let Some((file_id, target)) = unbound_scene::parse_subdoc_key(key) {
            let blob = self.load_documents(target)?;
            let docs = unbound_scene::decode_documents(&blob)?;
            let target_guid = unbound_yaml::Guid::parse(target).map(|g| g.to_string());
            if let Some(doc) = docs.iter().find(|d| {
                d.file_id == file_id
                    && unbound_scene::is_standalone_model_subasset_doc(d, target_guid.as_deref())
            }) {
                return Ok(unbound_scene::encode_documents(std::slice::from_ref(doc)));
            }
            return Ok(unbound_scene::empty_uyb2());
        }
        if key.starts_with("meta:") {
            return Ok(unbound_scene::empty_uyb2());
        }
        let clean_key = key.strip_prefix("raw:").unwrap_or(key);
        let norm = clean_key.replace('\\', "/");
        let lower = norm.to_ascii_lowercase();

        // 1. Direct GUID lookup in packed assets or scenes.
        if let Some(&idx) = self.by_guid.get(&lower) {
            return self.read_packed_docs(&self.index.assets[idx].pack_path);
        }
        if let Some(&idx) = self.scene_by_guid.get(&lower) {
            return self.read_packed_docs(&self.index.scenes[idx].pack_path);
        }

        // 2. Direct Unity path lookup in packed scenes or assets.
        if let Some(&idx) = self.scene_by_path.get(&lower) {
            return self.read_packed_docs(&self.index.scenes[idx].pack_path);
        }
        if let Some(&idx) = self.by_path.get(&lower) {
            return self.read_packed_docs(&self.index.assets[idx].pack_path);
        }

        // 3. ProjectSettings/*.asset lookup (both absolute `<Data>/ProjectSettings/X.asset` and relative).
        let ps_file_name = norm
            .rsplit('/')
            .next()
            .filter(|_| lower.contains("projectsettings/"));
        if let Some(fname) = ps_file_name {
            for (k, pack_path) in &self.index.project_settings_docs {
                if k.eq_ignore_ascii_case(fname) {
                    return self.read_packed_docs(pack_path);
                }
            }
        }

        // 4. Direct packed file on disk under `<Data>/`.
        let candidate = Path::new(clean_key);
        if candidate.is_file() {
            let rel_or_abs = candidate.to_string_lossy();
            if rel_or_abs.ends_with(".udoc") {
                let bytes = fs::read(candidate)?;
                return unbound_bundle::udoc::decode(&bytes);
            }
            if rel_or_abs.ends_with(".umesh") {
                return unbound_bundle::umesh::read_docs_blob_from_file(candidate);
            }
            let docs = unbound_scene::read_documents(candidate)?;
            return Ok(unbound_scene::encode_documents(&docs));
        }
        let with_udoc = PathBuf::from(format!("{clean_key}.udoc"));
        if with_udoc.is_file() {
            let bytes = fs::read(&with_udoc)?;
            return unbound_bundle::udoc::decode(&bytes);
        }

        bail!("standalone pack: no document for '{key}'")
    }

    /// Imports a packed `.utex` (or fallback image) into the GPU backend with zero source decoding.
    pub fn import_texture(
        &self,
        handle: u64,
        guid: &str,
        backend: &dyn RenderBackend,
    ) -> Result<ImportedTextureInfo> {
        let lower = guid.to_ascii_lowercase();
        let asset = self
            .asset_by_guid(&lower)
            .with_context(|| format!("standalone pack: no texture asset {guid}"))?;
        let file = self.data_dir.join(&asset.pack_path);
        let bytes = fs::read(&file).with_context(|| format!("reading {}", file.display()))?;
        let meta = asset.texture.as_ref();

        if unbound_bundle::utex::is_utex(&bytes) {
            let utex = unbound_bundle::utex::decode(&bytes)
                .with_context(|| format!("decoding .utex {}", file.display()))?;
            let (width, height, info, owned_tex) = build_owned_texture_from_utex(&utex, meta);
            if let Ok(mut dims) = self.texture_dimensions.lock() {
                dims.insert(lower, (width, height));
            }
            backend.upload_texture(handle, owned_tex);
            return Ok(info);
        }

        // Fallback for any uncompressed raw image file that bypassed .utex baking.
        let mut decoded = unbound_assets::image_io::decode_for_path(&file, &bytes)
            .with_context(|| format!("decoding texture {}", file.display()))?;
        let width = decoded.width.max(1);
        let height = decoded.height.max(1);
        flip_rows_rgba8(&mut decoded.rgba, width as usize, height as usize);
        let srgb = meta.map_or(true, |m| m.srgb);
        let filter = meta.map_or(1, |m| m.filter_mode);
        let wrap_u = meta.map_or(0, |m| m.wrap_u);
        let wrap_v = meta.map_or(0, |m| m.wrap_v);
        let wrap_w = meta.map_or(0, |m| m.wrap_w);
        let aniso = meta.map_or(1, |m| m.aniso_level);
        let readable = meta.is_some_and(|m| m.readable);
        let sprite_count = meta.map_or(0, |m| m.sprites.len() as i32);
        let usage_mode = meta.map_or(0, |m| m.usage_mode);
        let ignore_mip = meta.is_some_and(|m| m.ignore_mipmap_limit);
        if let Ok(mut dims) = self.texture_dimensions.lock() {
            dims.insert(lower, (width, height));
        }
        let proto_format = if srgb {
            texture_format::SRGB_RGBA8
        } else {
            texture_format::LINEAR_RGBA8
        };
        let owned_tex = owned::Texture {
            width: width as i32,
            height: height as i32,
            format: proto_format,
            mip_count: 1,
            data: decoded.rgba,
            filter_mode: filter,
            wrap_u,
            wrap_v,
            wrap_w,
            aniso_level: aniso,
            render_target: false,
            random_write: false,
            auto_generate_mips: false,
            defer_mips: false,
            retain_resolve: false,
            bind_ms: false,
            depth_compare: None,
            samples: 1,
            depth_bits: 0,
            layers: 1,
            dimension: 2,
            logical: None,
            screen_order: false,
            blue_first: false,
            packed: 0,
        };
        backend.upload_texture(handle, owned_tex);
        Ok(ImportedTextureInfo {
            width: width as i32,
            height: height as i32,
            mip_count: 1,
            srgb: i32::from(srgb),
            filter_mode: filter,
            wrap_u,
            wrap_v,
            aniso_level: aniso,
            readable: i32::from(readable),
            sprite_count,
            format: proto_format,
            dimension: 2,
            wrap_w,
            texture_format: 4, // TextureFormat.RGBA32
            usage_mode,
            ignore_mipmap_limit: i32::from(ignore_mip),
        })
    }

    /// Registers an audio clip's metadata directly from `<Data>/` as an unloaded backed clip
    /// (matching non-standalone `state::import_audio`) so decoded PCM is hydrated on demand when
    /// played or read via `LoadAudioData()` / `GetData()`, instead of keeping every clip's full
    /// decoded PCM resident in RAM on scene load.
    pub fn import_audio(
        &self,
        handle: u64,
        guid: &str,
        audio: &crate::audio::Engine,
        importer: &unbound_assets::audio::AudioImporter,
    ) -> Result<crate::audio::protocol::AudioClipInfo> {
        let lower = guid.to_ascii_lowercase();
        let asset = self
            .asset_by_guid(&lower)
            .with_context(|| format!("standalone pack: no audio asset {guid}"))?;
        let info = if let Some(ref meta) = asset.audio {
            crate::audio::protocol::AudioClipInfo {
                frames: meta.frames,
                channels: meta.channels,
                frequency: meta.frequency,
                load_type: meta.load_type,
                preload: meta.preload,
                load_in_background: meta.load_in_background,
                ambisonic: meta.ambisonic,
                compression_format: meta.compression_format,
                is_tracker: meta.is_tracker,
            }
        } else {
            // Backward-compatible fallback for packs without prebaked `audio` metadata: probe
            // metadata once and discard decoded samples immediately so unplayed clips hold 0 PCM.
            let file = self.data_dir.join(&asset.pack_path);
            let bytes = fs::read(&file).with_context(|| format!("reading {}", file.display()))?;
            let imported = importer
                .import(&file, &bytes, &unbound_yaml::Value::Null)
                .with_context(|| format!("decoding packed audio {}", asset.unity_path))?;
            let info = crate::audio::protocol::AudioClipInfo {
                frames: imported.frames() as i32,
                channels: imported.channels as i32,
                frequency: imported.sample_rate as i32,
                load_type: 0,
                preload: 1,
                load_in_background: 0,
                ambisonic: 0,
                compression_format: 0,
                is_tracker: i32::from(imported.is_tracker),
            };
            drop(imported);
            info
        };
        let mut clip = crate::audio::Clip::unloaded(
            info.channels.max(1) as usize,
            info.frequency.max(1) as u32,
            info.frames.max(0) as usize,
        );
        clip.ambisonic = info.ambisonic != 0;
        clip.disallows_negative_pitch = info.load_type != 0 && info.compression_format != 0;
        audio.add_backed_clip(handle, clip, lower);
        Ok(info)
    }

    /// Hydrates an unloaded backed audio clip directly from `<Data>/` on demand, preserving its
    /// backing GUID so subsequent `UnloadAudioData()` + re-hydration cycles continue to work.
    pub fn load_audio_clip_data(
        &self,
        handle: u64,
        guid: &str,
        audio: &crate::audio::Engine,
        importer: &unbound_assets::audio::AudioImporter,
    ) -> Result<bool> {
        let lower = guid.to_ascii_lowercase();
        let asset = self
            .asset_by_guid(&lower)
            .with_context(|| format!("standalone pack: no audio asset {guid}"))?;
        let file = self.data_dir.join(&asset.pack_path);
        let bytes = fs::read(&file).with_context(|| format!("reading {}", file.display()))?;
        let imported = importer
            .import(&file, &bytes, &unbound_yaml::Value::Null)
            .with_context(|| format!("decoding packed audio {}", asset.unity_path))?;
        let pcm = crate::audio::mixer::prepare_clip_pcm(imported.samples);
        let (installed, displaced) = audio.set_clip_pcm(handle, pcm);
        drop(displaced);
        Ok(installed)
    }

    /// Hydrates `handle` only if `audio` currently tracks it as an unloaded backed clip; already
    /// loaded or unbacked (e.g. AssetBundle/procedural) clips return `Ok(true)` with zero disk I/O.
    pub fn load_audio_clip_data_if_needed(
        &self,
        handle: u64,
        audio: &crate::audio::Engine,
        importer: &unbound_assets::audio::AudioImporter,
    ) -> Result<bool> {
        let Some(backing) = audio.clip_backing_if_unloaded(handle) else {
            return Ok(true);
        };
        self.load_audio_clip_data(handle, &backing, audio, importer)
    }

    /// Dispatches standalone-pack-backed `Native.Call` RPCs. Returns `None` to fall through to
    /// standard `state::dispatch` handlers (`cursor`, `vsync`, `screen-resolution`, `display-info`,
    /// `gamepads-poll`, `ime-*`, `clipboard-*`, `audio-*`, `bundle-*`, `video-*`, etc.).
    pub fn dispatch(
        &self,
        _state: &RuntimeState,
        method: &str,
        request: &str,
    ) -> Option<Result<String>> {
        match method {
            "asset-info" => Some(self.rpc_asset_info(request)),
            "resources-find" => Some(self.rpc_resources_find(request)),
            "shader-find" => Some(self.rpc_shader_find(request)),
            "shader-list" => Some(self.rpc_shader_list()),
            "shader-declarations" | "compute-declarations" | "compute-kernel-threads" => {
                unbound_render::ffi::handle_precompiled_declarations_call(
                    self.precompiled_shaders.as_deref(),
                    method,
                    request,
                )
                .or_else(|| Some(Ok("{\"found\":false}".to_string())))
            }
            "shader-passes" => Some(self.rpc_shader_passes(request)),
            "builtin-shader-source" => Some(self.rpc_builtin_shader_source(request)),
            "model-mesh" => Some(self.rpc_model_mesh(request)),
            "upload-model-mesh" => Some(self.rpc_upload_model_mesh(request)),
            "texture-sprites" => Some(self.rpc_texture_sprites(request)),
            "texture-pixels" => Some(self.rpc_texture_pixels(request)),
            "texture-raw" => Some(self.rpc_texture_raw(request)),
            "texture-source" => Some(self.rpc_texture_source(request)),
            "texture-layers" => Some(self.rpc_texture_layers(request)),
            "lighting-data" => Some(self.rpc_lighting_data(request)),
            "realtime-gi-load" => Some(Ok("null".to_string())),
            "model-messages" => Some(Ok(r#"{"errors":[],"warnings":[]}"#.to_string())),
            "sprite-atlases-index" => Some(Ok(r#"{"atlases":[]}"#.to_string())),
            "asset-refresh" => Some(Ok(r#"{"assets":[]}"#.to_string())),
            "startup-new-metas" => Some(Ok("[]".to_string())),
            _ => None,
        }
    }

    fn rpc_asset_info(&self, request: &str) -> Result<String> {
        let req: serde_json::Value = serde_json::from_str(request)?;
        let guid = req.get("guid").and_then(|v| v.as_str());
        let path = req.get("path").and_then(|v| v.as_str());
        let found = if let Some(g) = guid {
            self.asset_by_guid(g)
        } else if let Some(p) = path {
            self.asset_by_path(p)
        } else {
            None
        };
        if let Some(a) = found {
            let local_file = self.data_dir.join(&a.pack_path);
            return Ok(json!({
                "guid": a.guid,
                "path": a.unity_path,
                "file": local_file.to_string_lossy(),
                "kind": a.kind,
                "mainFileId": a.main_file_id,
                "mainName": a.main_name,
                "importer": serde_json::Value::Null,
                "importerFileId": 0,
                "listedKind": a.kind,
                "importerOverride": false,
                "managed": false,
            })
            .to_string());
        }
        // Also resolve build scenes queried by GUID or path.
        let scene_idx = guid
            .and_then(|g| self.scene_by_guid.get(&g.to_ascii_lowercase()).copied())
            .or_else(|| {
                path.and_then(|p| {
                    self.scene_by_path
                        .get(&p.replace('\\', "/").to_ascii_lowercase())
                        .copied()
                })
            });
        if let Some(idx) = scene_idx {
            let sc = &self.index.scenes[idx];
            return Ok(json!({
                "guid": sc.guid,
                "path": sc.unity_path,
                "file": self.data_dir.join(&sc.pack_path).to_string_lossy(),
                "kind": "scene",
                "mainFileId": 0,
                "mainName": serde_json::Value::Null,
                "importer": serde_json::Value::Null,
                "importerFileId": 0,
                "listedKind": "scene",
                "importerOverride": false,
                "managed": false,
            })
            .to_string());
        }
        bail!("no asset {}", guid.or(path).unwrap_or(""))
    }

    fn rpc_resources_find(&self, request: &str) -> Result<String> {
        let req: serde_json::Value = serde_json::from_str(request)?;
        let key = req
            .get("path")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .replace('\\', "/")
            .trim_matches('/')
            .to_ascii_lowercase();
        let folder = req.get("folder").and_then(|v| v.as_bool()).unwrap_or(false);
        let mut list = Vec::new();
        if folder {
            let prefix = if key.is_empty() {
                String::new()
            } else {
                format!("{key}/")
            };
            for (k, indices) in &self.resources_by_key {
                if k.starts_with(&prefix) || *k == key {
                    for &idx in indices {
                        let e = &self.index.assets[idx];
                        list.push(json!({ "guid": e.guid, "path": e.unity_path }));
                    }
                }
            }
        } else if let Some(indices) = self.resources_by_key.get(&key) {
            for &idx in indices {
                let e = &self.index.assets[idx];
                list.push(json!({ "guid": e.guid, "path": e.unity_path }));
            }
        }
        Ok(serde_json::Value::Array(list).to_string())
    }

    fn rpc_shader_find(&self, request: &str) -> Result<String> {
        let req: serde_json::Value = serde_json::from_str(request)?;
        let name = req.get("name").and_then(|v| v.as_str()).unwrap_or("");
        let guid = self
            .shader_guid_by_name
            .get(&name.to_ascii_lowercase())
            .cloned()
            .or_else(|| {
                self.precompiled_shaders
                    .as_deref()
                    .and_then(|idx| idx.shader_guid(name))
                    .map(str::to_string)
            })
            .unwrap_or_default();
        Ok(json!(guid).to_string())
    }

    fn rpc_shader_list(&self) -> Result<String> {
        let mut names: Vec<String> = self.index.shader_headers.keys().cloned().collect();
        names.sort();
        names.dedup();
        Ok(json!(names).to_string())
    }

    fn rpc_shader_passes(&self, request: &str) -> Result<String> {
        #[derive(Deserialize)]
        struct Req {
            name: String,
        }
        let r: Req = serde_json::from_str(request)?;
        let passes = state::backend().shader_passes(&r.name);
        Ok(json!(passes).to_string())
    }

    fn rpc_builtin_shader_source(&self, request: &str) -> Result<String> {
        let req: serde_json::Value = serde_json::from_str(request)?;
        let name = req.get("name").and_then(|v| v.as_str()).unwrap_or("");
        let src = self
            .index
            .shader_headers
            .get(name)
            .cloned()
            .unwrap_or_default();
        Ok(json!(src).to_string())
    }

    fn rpc_model_mesh(&self, request: &str) -> Result<String> {
        #[derive(Deserialize)]
        struct Req {
            guid: String,
            #[serde(default)]
            index: usize,
        }
        let r: Req = serde_json::from_str(request)?;
        let asset = self
            .asset_by_guid(&r.guid)
            .with_context(|| format!("model-mesh: no asset {}", r.guid))?;
        let file = self.data_dir.join(&asset.pack_path);
        let json_bytes = unbound_bundle::umesh::read_mesh_json_from_file(&file, r.index)?;
        String::from_utf8(json_bytes).context("model-mesh UTF-8")
    }

    fn rpc_upload_model_mesh(&self, request: &str) -> Result<String> {
        #[derive(Deserialize)]
        struct Req {
            handle: u64,
            guid: String,
            #[serde(default)]
            index: usize,
        }
        let r: Req = serde_json::from_str(request)?;
        let asset = self
            .asset_by_guid(&r.guid)
            .with_context(|| format!("upload-model-mesh: no asset {}", r.guid))?;
        let file = self.data_dir.join(&asset.pack_path);
        let payload = unbound_bundle::umesh::read_mesh_payload_from_file(&file, r.index)?;
        let owned = unbound_render::ffi::parse_umesh_payload_to_owned_mesh(&payload, |s| {
            base64::engine::general_purpose::STANDARD
                .decode(s)
                .map_err(|e| anyhow!("{e}"))
        })?;
        if let Ok(mut sprite_cache) = unbound_world::sprite_batch::global_cache().write() {
            sprite_cache.remove_mesh(r.handle);
        }
        state::backend().upload_mesh(r.handle, owned);
        Ok("{}".to_string())
    }

    fn rpc_texture_sprites(&self, request: &str) -> Result<String> {
        let req: serde_json::Value = serde_json::from_str(request)?;
        let guid = req
            .get("guid")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_ascii_lowercase();
        let asset = self.asset_by_guid(&guid);
        let dims = self
            .texture_dimensions
            .lock()
            .ok()
            .and_then(|m| m.get(&guid).copied())
            .map(|(w, h)| (w as f32, h as f32));
        let name = asset
            .and_then(|a| {
                Path::new(&a.unity_path)
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .map(str::to_string)
            })
            .unwrap_or_default();
        let sprites = asset
            .and_then(|a| a.texture.as_ref())
            .map(|m| m.sprites.as_slice())
            .unwrap_or(&[]);
        let json_sprites: Vec<serde_json::Value> = sprites
            .iter()
            .map(|s| {
                let mut rect = s.rect;
                if let Some((dw, dh)) = dims
                    && sprites.len() == 1
                    && rect[2] <= 1.0
                    && rect[3] <= 1.0
                    && dw > 1.0
                {
                    rect = [0.0, 0.0, dw, dh];
                }
                json!({
                    "fileId": s.file_id,
                    "name": s.name,
                    "spriteId": s.sprite_id,
                    "rect": rect,
                    "pivot": s.pivot,
                    "border": s.border,
                    "pixelsPerUnit": s.pixels_per_unit,
                    "meshType": s.mesh_type,
                    "polygon": s.polygon,
                })
            })
            .collect();
        Ok(json!({ "name": name, "sprites": json_sprites }).to_string())
    }

    fn rpc_texture_pixels(&self, request: &str) -> Result<String> {
        let req: serde_json::Value = serde_json::from_str(request)?;
        let guid = req.get("guid").and_then(|v| v.as_str()).unwrap_or("");
        let mip = req.get("mip").and_then(|v| v.as_u64()).unwrap_or(0) as u16;
        let layer = req.get("layer").and_then(|v| v.as_u64()).unwrap_or(0) as u32;
        let asset = self
            .asset_by_guid(guid)
            .with_context(|| format!("texture-pixels: no asset {guid}"))?;
        let file = self.data_dir.join(&asset.pack_path);
        let bytes = fs::read(&file)?;
        if unbound_bundle::utex::is_utex(&bytes) {
            let utex = unbound_bundle::utex::decode(&bytes)?;
            let sub = utex
                .subresource(layer, mip)
                .context("texture-pixels: subresource out of range")?;
            let (fmt, data) = if utex.format.is_hdr() {
                (
                    2,
                    unbound_bundle::utex::decode_to_rgba32f(
                        utex.format,
                        sub.width,
                        sub.height,
                        &sub.data,
                    )?,
                )
            } else {
                (
                    0,
                    unbound_bundle::utex::decode_to_rgba8(
                        utex.format,
                        sub.width,
                        sub.height,
                        &sub.data,
                    )?,
                )
            };
            return Ok(json!({
                "width": sub.width,
                "height": sub.height,
                "format": fmt,
                "rgba": base64::engine::general_purpose::STANDARD.encode(&data),
            })
            .to_string());
        }
        let mut decoded = unbound_assets::image_io::decode_for_path(&file, &bytes)?;
        flip_rows_rgba8(
            &mut decoded.rgba,
            decoded.width as usize,
            decoded.height as usize,
        );
        Ok(json!({
            "width": decoded.width,
            "height": decoded.height,
            "format": 0,
            "rgba": base64::engine::general_purpose::STANDARD.encode(&decoded.rgba),
        })
        .to_string())
    }

    fn rpc_texture_raw(&self, request: &str) -> Result<String> {
        let req: serde_json::Value = serde_json::from_str(request)?;
        let guid = req.get("guid").and_then(|v| v.as_str()).unwrap_or("");
        let asset = self
            .asset_by_guid(guid)
            .with_context(|| format!("texture-raw: no asset {guid}"))?;
        let file = self.data_dir.join(&asset.pack_path);
        let bytes = fs::read(&file)?;
        if unbound_bundle::utex::is_utex(&bytes) {
            let utex = unbound_bundle::utex::decode(&bytes)?;
            let total: usize = utex.mips.iter().map(|m| m.data.len()).sum();
            let mut raw = Vec::with_capacity(total);
            for m in &utex.mips {
                raw.extend_from_slice(&m.data);
            }
            return Ok(json!({
                "format": utex.format.unity_texture_format(),
                "width": utex.width,
                "height": utex.height,
                "mipCount": utex.mip_count,
                "data": base64::engine::general_purpose::STANDARD.encode(&raw),
            })
            .to_string());
        }
        let mut decoded = unbound_assets::image_io::decode_for_path(&file, &bytes)?;
        flip_rows_rgba8(
            &mut decoded.rgba,
            decoded.width as usize,
            decoded.height as usize,
        );
        Ok(json!({
            "format": 4,
            "width": decoded.width,
            "height": decoded.height,
            "mipCount": 1,
            "data": base64::engine::general_purpose::STANDARD.encode(&decoded.rgba),
        })
        .to_string())
    }

    fn rpc_texture_source(&self, request: &str) -> Result<String> {
        let req: serde_json::Value = serde_json::from_str(request)?;
        let guid = req.get("guid").and_then(|v| v.as_str()).unwrap_or("");
        let asset = self
            .asset_by_guid(guid)
            .with_context(|| format!("texture-source: no asset {guid}"))?;
        let file = self.data_dir.join(&asset.pack_path);
        let bytes = fs::read(&file)?;
        let (w, h, fmt, mips, srgb) = if unbound_bundle::utex::is_utex(&bytes) {
            let u = unbound_bundle::utex::decode(&bytes)?;
            (
                u.width,
                u.height,
                u.format.unity_texture_format(),
                u.mip_count as i32,
                u.srgb,
            )
        } else {
            let d = unbound_assets::image_io::decode_for_path(&file, &bytes)?;
            (
                d.width,
                d.height,
                4,
                1,
                asset.texture.as_ref().map_or(true, |m| m.srgb),
            )
        };
        Ok(json!({
            "sourceWidth": w,
            "sourceHeight": h,
            "width": w,
            "height": h,
            "format": fmt,
            "mipCount": mips,
            "srgb": srgb,
        })
        .to_string())
    }

    fn rpc_texture_layers(&self, request: &str) -> Result<String> {
        let req: serde_json::Value = serde_json::from_str(request)?;
        let guid = req.get("guid").and_then(|v| v.as_str()).unwrap_or("");
        let asset = self
            .asset_by_guid(guid)
            .with_context(|| format!("texture-layers: no asset {guid}"))?;
        let file = self.data_dir.join(&asset.pack_path);
        let bytes = fs::read(&file)?;
        if unbound_bundle::utex::is_utex(&bytes) {
            let u = unbound_bundle::utex::decode(&bytes)?;
            return Ok(json!({
                "dimension": u.dimension.unity_dimension(),
                "layers": u.layer_count.max(1),
            })
            .to_string());
        }
        Ok(json!({ "dimension": 2, "layers": 1 }).to_string())
    }

    fn rpc_lighting_data(&self, request: &str) -> Result<String> {
        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct Req {
            #[serde(default)]
            guid: Option<String>,
            file_id: i64,
        }
        let r: Req = serde_json::from_str(request)?;
        let Some(guid) = r.guid.as_deref().filter(|g| !g.is_empty()) else {
            return Ok("null".to_string());
        };
        let Some(asset) = self.asset_by_guid(guid) else {
            return Ok("null".to_string());
        };
        if asset.pack_path.is_empty() {
            return Ok("null".to_string());
        }
        let path = self.data_dir.join(&asset.pack_path);
        let bytes = fs::read(&path)
            .with_context(|| format!("reading packed lighting data {}", path.display()))?;
        let Some(data) = unbound_bundle::lighting::try_read_lighting_data_bytes(&bytes, r.file_id)
            .with_context(|| {
                format!("decoding lighting data {} of {}", r.file_id, path.display())
            })?
        else {
            return Ok("null".to_string());
        };
        let external_probes =
            unbound_bundle::lighting::resolve_external_probes(&data, |ext_guid| {
                let Some(ext_asset) = self.asset_by_guid(ext_guid) else {
                    return Ok(None);
                };
                if ext_asset.pack_path.is_empty() {
                    return Ok(None);
                }
                let ext_path = self.data_dir.join(&ext_asset.pack_path);
                fs::read(&ext_path).map(Some).with_context(|| {
                    format!("reading external LightProbes of {}", ext_path.display())
                })
            })?;
        Ok(
            unbound_bundle::lighting::lighting_data_to_json(&data, guid, external_probes.as_ref())
                .to_string(),
        )
    }
}

fn resources_key_from_unity_path(unity_path: &str) -> Option<String> {
    let norm = unity_path.replace('\\', "/");
    let lower = norm.to_ascii_lowercase();
    let idx = lower.rfind("/resources/")?;
    let after = &lower[idx + "/resources/".len()..];
    let without_ext = match after.rfind('.') {
        Some(dot) if after[dot..].find('/').is_none() => &after[..dot],
        _ => after,
    };
    (!without_ext.is_empty()).then(|| without_ext.to_string())
}

fn flip_rows_rgba8(data: &mut [u8], width: usize, height: usize) {
    let row_bytes = width * 4;
    if row_bytes == 0 || height < 2 || data.len() < row_bytes * height {
        return;
    }
    for y in 0..(height / 2) {
        let top = y * row_bytes;
        let bot = (height - 1 - y) * row_bytes;
        let (left, right) = data.split_at_mut(bot);
        left[top..top + row_bytes].swap_with_slice(&mut right[..row_bytes]);
    }
}

fn build_owned_texture_from_utex(
    utex: &UtexImage,
    meta: Option<&DesktopPackedTextureMeta>,
) -> (u32, u32, ImportedTextureInfo, owned::Texture) {
    let width = utex.width.max(1);
    let height = utex.height.max(1);
    let dimension = utex.dimension.unity_dimension();
    let layers = utex.layer_count.max(1) as i32;
    let mip_count = i32::from(utex.mip_count.max(1));
    let srgb = utex.srgb;
    let filter = meta.map_or(utex.filter_mode as i32, |m| m.filter_mode);
    let wrap_u = meta.map_or(utex.wrap_mode as i32, |m| m.wrap_u);
    let wrap_v = meta.map_or(utex.wrap_v as i32, |m| m.wrap_v);
    let wrap_w = meta.map_or(utex.wrap_w as i32, |m| m.wrap_w);
    let aniso = meta.map_or(1, |m| m.aniso_level);
    let readable = meta.is_some_and(|m| m.readable);
    let sprite_count = meta.map_or(0, |m| m.sprites.len() as i32);
    let usage_mode = meta.map_or(0, |m| m.usage_mode);
    let ignore_mip = meta.is_some_and(|m| m.ignore_mipmap_limit);

    let total_bytes: usize = match utex.format {
        UtexFormat::Rgba16F => utex
            .mips
            .iter()
            .map(|m| m.data.len().saturating_mul(2))
            .sum(),
        UtexFormat::R11G11B10F => utex
            .mips
            .iter()
            .map(|m| m.data.len().saturating_mul(4))
            .sum(),
        _ => utex.mips.iter().map(|m| m.data.len()).sum(),
    };
    let mut data = Vec::with_capacity(total_bytes);
    let flip_uncompressed_cube = dimension == 4 && !utex.format.is_compressed();
    for mip in &utex.mips {
        let start = data.len();
        match utex.format {
            UtexFormat::Rgba16F => {
                unbound_bundle::utex::extend_rgba16f_as_rgba32f(&mip.data, &mut data)
            }
            UtexFormat::R11G11B10F => {
                unbound_bundle::utex::extend_r11g11b10f_as_rgba32f(&mip.data, &mut data)
            }
            _ => data.extend_from_slice(&mip.data),
        }
        if flip_uncompressed_cube && mip.height > 1 {
            let slice = &mut data[start..];
            let row = slice.len() / mip.height as usize;
            unbound_assets::texture::flip_rows(slice, row);
        }
    }

    let proto_format = utex.format.to_gpu_packet_format(srgb);
    let owned_tex = owned::Texture {
        width: width as i32,
        height: height as i32,
        format: proto_format,
        mip_count,
        data,
        filter_mode: filter,
        wrap_u,
        wrap_v,
        wrap_w,
        aniso_level: aniso,
        render_target: false,
        random_write: false,
        auto_generate_mips: false,
        defer_mips: false,
        retain_resolve: false,
        bind_ms: false,
        depth_compare: None,
        samples: 1,
        depth_bits: 0,
        layers,
        dimension,
        logical: None,
        screen_order: false,
        blue_first: false,
        packed: 0,
    };
    let info = ImportedTextureInfo {
        width: width as i32,
        height: height as i32,
        mip_count,
        srgb: i32::from(srgb),
        filter_mode: filter,
        wrap_u,
        wrap_v,
        aniso_level: aniso,
        readable: i32::from(readable),
        sprite_count,
        format: proto_format,
        dimension,
        wrap_w,
        texture_format: utex.format.unity_texture_format(),
        usage_mode,
        ignore_mipmap_limit: i32::from(ignore_mip),
    };
    (width, height, info, owned_tex)
}

type StartFn = unsafe extern "system" fn(*const native_api::NativeApi, *const u8, i32) -> i32;
type FrameFn = unsafe extern "system" fn(*mut FrameInput) -> i32;
type ShutdownFn = unsafe extern "system" fn();

/// A running self-contained desktop standalone player session (`unbound-player`).
pub struct StandaloneGame {
    _runtime: ManagedRuntime,
    frame: FrameFn,
    shutdown: ShutdownFn,
    _api: Box<native_api::NativeApi>,
    stopped: bool,
    fixed_delta: Option<f64>,
    frames: u64,
    exit_code: Option<i32>,
}

impl StandaloneGame {
    /// Starts CoreCLR (`Unbound.PlayerHost.dll`) against `pack` and boots the first scene from
    /// the binary `UBC1` boot configuration.
    pub fn start(
        pack: Arc<StandalonePack>,
        boot_config: &DesktopBootConfig,
        backend: Arc<dyn RenderBackend>,
        fixed_fps: Option<f64>,
    ) -> Result<Self> {
        let bundled_dotnet = pack.data_dir.join("dotnet");
        let managed_dir = pack.data_dir.join("managed");
        let runtime = ManagedRuntime::start_standalone(
            bundled_dotnet.is_dir().then_some(bundled_dotnet.as_path()),
            &managed_dir,
            "Unbound.PlayerHost",
        )?;

        state::initialize_standalone(pack, backend)?;

        let (start, frame, shutdown) = unsafe {
            (
                runtime.function::<StartFn>(
                    "Unbound.PlayerHost.PlayerEntry, Unbound.PlayerHost",
                    "Start",
                )?,
                runtime.function::<FrameFn>(
                    "Unbound.PlayerHost.PlayerEntry, Unbound.PlayerHost",
                    "Frame",
                )?,
                runtime.function::<ShutdownFn>(
                    "Unbound.PlayerHost.PlayerEntry, Unbound.PlayerHost",
                    "Shutdown",
                )?,
            )
        };
        let api = Box::new(native_api::api());
        let ubc1 = boot_config.encode_ubc1();
        let status = unsafe { start(&*api, ubc1.as_ptr(), ubc1.len() as i32) };
        if status != 0 {
            bail!("standalone player failed to start (see the log above)");
        }
        Ok(Self {
            _runtime: runtime,
            frame,
            shutdown,
            _api: api,
            stopped: false,
            fixed_delta: fixed_fps.filter(|&fps| fps > 0.0).map(|fps| 1.0 / fps),
            frames: 0,
            exit_code: None,
        })
    }

    pub fn frame(&mut self, input: &FrameInput) -> bool {
        let frame = self.frames;
        self.frames += 1;
        let mut adjusted = *input;
        if let Some(delta) = self.fixed_delta {
            if frame > 0 {
                adjusted.real_delta_time = delta;
            }
            adjusted.paced = 0;
            adjusted.fixed_step = delta;
        }
        let status = unsafe { (self.frame)(&mut adjusted) };
        let (quit, exit_code, _) = crate::game::decode_frame_status(status);
        if quit {
            self.exit_code = Some(exit_code);
            return false;
        }
        true
    }

    pub fn shutdown(&mut self) {
        if !self.stopped {
            self.stopped = true;
            unsafe { (self.shutdown)() };
        }
    }

    pub fn exit_code(&self) -> Option<i32> {
        self.exit_code
    }

    /// Whether this session uses a scripted fixed frame step (`--fixed-fps`) instead of wall-clock
    /// pacing.
    pub fn has_fixed_delta(&self) -> bool {
        self.fixed_delta.is_some()
    }
}

impl Drop for StandaloneGame {
    fn drop(&mut self) {
        self.shutdown();
    }
}

/// Percent-decodes UTF-8 `%XX` escapes in a Unity/USS asset path (`Curse%20Casual.ttf` -> `Curse Casual.ttf`).
pub fn percent_decode_path(input: &str) -> String {
    let bytes = input.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%'
            && i + 2 < bytes.len()
            && let (Some(hi), Some(lo)) = (hex_nibble(bytes[i + 1]), hex_nibble(bytes[i + 2]))
        {
            out.push((hi << 4) | lo);
            i += 3;
            continue;
        }
        out.push(bytes[i]);
        i += 1;
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn hex_nibble(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ubc1_round_trips_all_desktop_boot_fields() {
        let mut builtins = BTreeMap::new();
        builtins.insert(
            "extra".to_string(),
            vec![DesktopBuiltinEntry {
                file_id: 10754,
                class_id: 21,
                name: "Sprites-Default".to_string(),
                path: "Sprites-Default.mat".to_string(),
            }],
        );
        let cfg = DesktopBootConfig {
            data_dir: "/opt/Game/Game_Data".into(),
            managed_dir: "/opt/Game/Game_Data/managed".into(),
            facade_dir: "/opt/Game/Game_Data/facades".into(),
            assemblies_dir: "/opt/Game/Game_Data/Assemblies".into(),
            plugins_dir: "/opt/Game/Game_Data/Plugins".into(),
            streaming_assets_dir: "/opt/Game/Game_Data/StreamingAssets".into(),
            persistent_data_path: "/home/u/.config/unity3d/Acme/Game".into(),
            player_prefs_path: "/home/u/.config/unity3d/Acme/Game/prefs".into(),
            graphics_device: "Vulkan".into(),
            rendering_threading_mode: "Direct".into(),
            screen_width: 1280,
            screen_height: 720,
            batch_mode: false,
            command_line: vec!["./Game".into(), "-screen-width".into(), "1280".into()],
            target_os: "linux".into(),
            product_name: "SampleGame".into(),
            company_name: "Unbound".into(),
            product_guid: "0123456789abcdef".into(),
            bundle_id: "com.unbound.samplegame".into(),
            version: "1.2.3".into(),
            unity_version: "6000.0.71f1".into(),
            unity_revision: "abc123".into(),
            is_development_build: true,
            default_screen_width: 1280,
            default_screen_height: 720,
            fullscreen_mode: 3,
            resizable_window: true,
            default_is_native_resolution: false,
            run_in_background: true,
            first_scene: "Assets/Scenes/Main.unity".into(),
            build_scenes: vec![("Assets/Scenes/Main.unity".into(), "11".repeat(16))],
            tags: vec!["Player".into()],
            layers: vec!["Default".into()],
            rendering_layers: vec!["Default".into()],
            sorting_layers: vec![("Default".into(), 0, false)],
            fixed_delta_time: 0.02,
            fixed_delta_time_ticks: false,
            maximum_delta_time: 0.33333334,
            maximum_particle_delta_time: 0.03,
            time_scale: 1.0,
            active_input_handler: 2,
            input_axes: vec![DesktopInputAxis {
                name: "Horizontal".into(),
                negative: "left".into(),
                positive: "right".into(),
                alt_negative: "a".into(),
                alt_positive: "d".into(),
                gravity: 3.0,
                dead: 0.001,
                sensitivity: 3.0,
                snap: true,
                invert: false,
                axis_type: 0,
                axis: 0,
                joy_num: 0,
            }],
            color_space: 1,
            vsync_count: 0,
            transparency_sort_mode: 0,
            transparency_sort_axis: [0.0, 0.0, 1.0],
            tier_use_hdr: [true, true, true],
            shader_defines: vec!["SHADER_API_VULKAN".into()],
            scripting_defines: vec!["UNITY_STANDALONE".into(), "UNITY_STANDALONE_LINUX".into()],
            features: vec!["ImplicitUguiReferences".into()],
            disabled_modules: vec![],
            preloaded_assets: vec![("aa".repeat(16), 11400000)],
            builtins,
            builtin_removed_paths: vec![DesktopRemovedBuiltinPath {
                path: "Arial.ttf".into(),
                replacement: "LegacyRuntime.ttf".into(),
                message: "use LegacyRuntime.ttf".into(),
            }],
            shader_guids: vec![("bb".repeat(16), "Custom/Demo".into())],
            shader_headers: vec![("Custom/Demo".into(), "Shader \"Custom/Demo\" {}".into())],
            assemblies: vec![DesktopAssemblyEntry {
                name: "Assembly-CSharp".into(),
                dll_file_name: "Assembly-CSharp.dll".into(),
                plugin_guid: None,
                has_prebaked_identity: true,
                identity_name: "Assembly-CSharp".into(),
                identity_version: "0.0.0.0".into(),
                is_reference_assembly: false,
                scripts: vec![DesktopScriptEntry {
                    file_name: "Boot".into(),
                    class_name: Some("Boot".into()),
                    guid: "cc".repeat(16),
                    namespace: Some("Demo".into()),
                    execution_order: -10,
                }],
                has_prebaked_plugin_scripts: false,
                plugin_scripts: vec![],
            }],
            has_runtime_initializer_manifest: true,
            runtime_initializers: vec![(
                "Assembly-CSharp".into(),
                "Demo.Boot".into(),
                "Init".into(),
            )],
            native_plugins: vec!["libdemo.so".into()],
            preloaded_native_plugins: vec![],
            render_pipeline_json: r#"{"currentQuality":0}"#.into(),
        };

        let bytes = cfg.encode_ubc1();
        assert_eq!(&bytes[..4], BOOT_CONFIG_MAGIC);
        let decoded = DesktopBootConfig::decode_ubc1(&bytes).expect("decode UBC1");
        assert_eq!(decoded, cfg);
    }

    #[test]
    fn ubc1_rejects_bad_magic_and_truncated_input() {
        assert!(DesktopBootConfig::decode_ubc1(b"XXXX\x64\x00\x00\x00").is_err());
        assert!(DesktopBootConfig::decode_ubc1(b"UBC1\x01\x00\x00\x00").is_err());
        assert!(DesktopBootConfig::decode_ubc1(b"UBC1").is_err());
    }

    #[test]
    fn percent_decode_path_handles_spaces_and_invalid_escapes() {
        assert_eq!(
            percent_decode_path("Assets/Fonts/Curse%20Casual.ttf"),
            "Assets/Fonts/Curse Casual.ttf"
        );
        assert_eq!(
            percent_decode_path("Assets/100%ZZ.png"),
            "Assets/100%ZZ.png"
        );
    }

    #[test]
    fn asset_by_path_strips_mixed_case_project_database_scheme_query_fragment_and_percent() {
        let dir = std::env::temp_dir().join(format!("unbound-sp-path-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let idx = DesktopPackIndex {
            format_version: 2,
            unity_version: "6000.0.71f1".into(),
            scenes: Vec::new(),
            assets: vec![DesktopPackedAsset {
                guid: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa".into(),
                unity_path: "Assets/Game/Fonts/Curse Casual.ttf".into(),
                pack_path: "assets/Assets/Game/Fonts/Curse Casual.ttf".into(),
                kind: "font".into(),
                main_file_id: 12800000,
                main_name: None,
                shader_name: None,
                texture: None,
                audio: None,
            }],
            project_settings_docs: BTreeMap::new(),
            audio_settings: DesktopAudioSettings::default(),
            shader_headers: BTreeMap::new(),
        };
        fs::write(
            dir.join("pack_index.json"),
            serde_json::to_vec(&idx).unwrap(),
        )
        .unwrap();
        let pack = StandalonePack::open(&dir, None).unwrap();

        let hit = pack.asset_by_path(
            "project://Database/Assets/Game/Fonts/Curse%20Casual.ttf?fileID=12800000&guid=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa#Curse%20Casual",
        );
        assert_eq!(
            hit.map(|a| a.guid.as_str()),
            Some("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
        );
        assert!(
            pack.asset_by_path("project://DATABASE/Assets/Missing.ttf")
                .is_none()
        );
        let _ = fs::remove_dir_all(&dir);
    }

    fn minimal_pcm16_wav(channels: u16, sample_rate: u32, samples: &[i16]) -> Vec<u8> {
        let data_bytes = (samples.len() * 2) as u32;
        let byte_rate = sample_rate * u32::from(channels) * 2;
        let block_align = channels * 2;
        let mut out = Vec::with_capacity(44 + data_bytes as usize);
        out.extend_from_slice(b"RIFF");
        out.extend_from_slice(&(36 + data_bytes).to_le_bytes());
        out.extend_from_slice(b"WAVE");
        out.extend_from_slice(b"fmt ");
        out.extend_from_slice(&16u32.to_le_bytes());
        out.extend_from_slice(&1u16.to_le_bytes()); // PCM
        out.extend_from_slice(&channels.to_le_bytes());
        out.extend_from_slice(&sample_rate.to_le_bytes());
        out.extend_from_slice(&byte_rate.to_le_bytes());
        out.extend_from_slice(&block_align.to_le_bytes());
        out.extend_from_slice(&16u16.to_le_bytes());
        out.extend_from_slice(b"data");
        out.extend_from_slice(&data_bytes.to_le_bytes());
        for &s in samples {
            out.extend_from_slice(&s.to_le_bytes());
        }
        out
    }

    #[test]
    fn import_audio_registers_unloaded_backed_clip_and_hydrates_on_demand() {
        let dir =
            std::env::temp_dir().join(format!("unbound-sp-audio-lazy-test-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(dir.join("assets/Assets/Audio")).unwrap();

        let pcm_samples: Vec<i16> = (0..512)
            .map(|i| ((i * 97) % 30000 - 15000) as i16)
            .collect();
        let wav = minimal_pcm16_wav(2, 44_100, &pcm_samples);
        fs::write(dir.join("assets/Assets/Audio/theme.wav"), &wav).unwrap();
        fs::write(dir.join("assets/Assets/Audio/sfx.wav"), &wav).unwrap();

        let guid_baked = "11111111111111111111111111111111";
        let guid_fallback = "22222222222222222222222222222222";
        let idx = DesktopPackIndex {
            format_version: 1,
            unity_version: "6000.0.71f1".into(),
            scenes: Vec::new(),
            assets: vec![
                DesktopPackedAsset {
                    guid: guid_baked.into(),
                    unity_path: "Assets/Audio/theme.wav".into(),
                    pack_path: "assets/Assets/Audio/theme.wav".into(),
                    kind: "audio".into(),
                    main_file_id: 8300000,
                    main_name: None,
                    shader_name: None,
                    texture: None,
                    audio: Some(DesktopPackedAudioMeta {
                        frames: 256,
                        channels: 2,
                        frequency: 44_100,
                        load_type: 1,
                        preload: 0,
                        load_in_background: 1,
                        ambisonic: 0,
                        compression_format: 1,
                        is_tracker: 0,
                    }),
                },
                // Control: legacy pack entry without prebaked `audio` metadata also stays unloaded.
                DesktopPackedAsset {
                    guid: guid_fallback.into(),
                    unity_path: "Assets/Audio/sfx.wav".into(),
                    pack_path: "assets/Assets/Audio/sfx.wav".into(),
                    kind: "audio".into(),
                    main_file_id: 8300000,
                    main_name: None,
                    shader_name: None,
                    texture: None,
                    audio: None,
                },
            ],
            project_settings_docs: BTreeMap::new(),
            audio_settings: DesktopAudioSettings::default(),
            shader_headers: BTreeMap::new(),
        };
        fs::write(
            dir.join("pack_index.json"),
            serde_json::to_vec(&idx).unwrap(),
        )
        .unwrap();

        let pack = StandalonePack::open(&dir, None).unwrap();
        let audio = crate::audio::Engine::new(crate::audio::ProjectAudioSettings::default(), false);
        let importer = unbound_assets::audio::AudioImporter::default();

        // 1. Baked metadata path: 0 bytes of PCM resident on import, metadata preserved verbatim.
        let info = pack
            .import_audio(10, guid_baked, &audio, &importer)
            .unwrap();
        assert_eq!(info.frames, 256);
        assert_eq!(info.channels, 2);
        assert_eq!(info.frequency, 44_100);
        assert_eq!(info.load_type, 1);
        assert_eq!(info.preload, 0);
        assert_eq!(info.load_in_background, 1);
        assert_eq!(audio.clip_memory(), (1, 0));
        assert_eq!(
            audio.clip_backing_if_unloaded(10).as_deref(),
            Some(guid_baked)
        );

        // 2. Fallback metadata path (no prebaked `audio` field): also 0 bytes of PCM resident.
        let fb_info = pack
            .import_audio(20, guid_fallback, &audio, &importer)
            .unwrap();
        assert_eq!(fb_info.frames, 256);
        assert_eq!(fb_info.channels, 2);
        assert_eq!(fb_info.frequency, 44_100);
        assert_eq!(audio.clip_memory(), (2, 0));

        // 3. On-demand hydration compacts bit-exact PCM16 into clip_pcm16.
        assert!(
            pack.load_audio_clip_data(10, guid_baked, &audio, &importer)
                .unwrap()
        );
        assert_eq!(audio.clip_memory(), (2, pcm_samples.len() * 2));
        assert!(audio.clip_backing_if_unloaded(10).is_none());

        // 4. UnloadAudioData frees PCM back to 0 bytes while preserving backing for re-hydration.
        let (unloaded, freed) = audio.unload_clip_samples(10);
        assert!(unloaded);
        assert!(freed.is_some());
        drop(freed);
        assert_eq!(audio.clip_memory(), (2, 0));
        assert_eq!(
            audio.clip_backing_if_unloaded(10).as_deref(),
            Some(guid_baked)
        );
        assert!(
            pack.load_audio_clip_data(10, guid_baked, &audio, &importer)
                .unwrap()
        );
        assert_eq!(audio.clip_memory(), (2, pcm_samples.len() * 2));

        // 5. Control: `audio-load-clip` must NOT be shadowed by `StandalonePack::dispatch`, so
        // `state::load_audio_clip_data` handles both backed standalone clips (skipping disk I/O
        // once loaded) and unbacked/AssetBundle clips (`add_clip_pcm`) identically.
        let unbacked_pcm = crate::audio::mixer::prepare_clip_pcm(vec![0.25f32; 64]);
        audio.add_clip_pcm(
            30,
            crate::audio::Clip::unloaded(1, 44_100, 64),
            unbacked_pcm,
        );
        assert!(
            audio.clip_backing_if_unloaded(30).is_none(),
            "already-loaded unbacked/bundle clip must bypass standalone pack disk lookup"
        );
        assert!(
            pack.load_audio_clip_data_if_needed(30, &audio, &importer)
                .unwrap(),
            "already-loaded unbacked clip should succeed without disk hydration"
        );
        assert!(
            pack.load_audio_clip_data_if_needed(10, &audio, &importer)
                .unwrap(),
            "already-hydrated backed clip should be a no-op"
        );
        // Deleting the backing WAV on disk proves an already-hydrated clip does not re-read disk.
        fs::remove_file(dir.join("assets/Assets/Audio/theme.wav")).unwrap();
        assert!(
            pack.load_audio_clip_data_if_needed(10, &audio, &importer)
                .unwrap(),
            "already-hydrated clip must not re-read disk"
        );
        // Meanwhile, the still-unloaded fallback clip (20) DOES hydrate cleanly through the shared path.
        assert!(
            pack.load_audio_clip_data_if_needed(20, &audio, &importer)
                .unwrap(),
            "unloaded standalone clip hydrates on demand"
        );
        assert!(audio.clip_backing_if_unloaded(20).is_none());

        let _ = fs::remove_dir_all(&dir);
    }
}
