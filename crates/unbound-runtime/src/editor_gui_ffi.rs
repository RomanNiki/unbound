//! Direct binary/native FFI bridge for `Unbound.Host.EditorGuiNativeBridge`.
//!
//! Reads Scene Hierarchy, Project Asset List, Inspector Transform, Component SerializedProperties,
//! Custom Editor / PropertyDrawer IMGUI/UITK streams, Custom EditorWindows, and Runtime/Render
//! Stats directly from CoreCLR via `[UnmanagedCallersOnly]` binary buffers and `#[repr(C)]`
//! structs — zero JSON serialization and zero `EditMcpBridge` / `McpCommand` dispatch.

use anyhow::{Result, bail};
use serde_json::{Map, Number, Value};
use unbound_host::ManagedRuntime;

const BRIDGE_TYPE: &str = "Unbound.Host.EditorGuiNativeBridge, Unbound.Host";

const MAGIC_HIERARCHY: u32 = 0x3148_4255; // "UBH1"
const MAGIC_ASSETS: u32 = 0x3141_4255; // "UBA1"
const MAGIC_PROPS: u32 = 0x3150_4255; // "UBP1"
const MAGIC_GUI_STREAM: u32 = 0x3147_4255; // "UBG1"
const MAGIC_WINDOWS: u32 = 0x3157_4255; // "UBW1"
const MAGIC_EVENTS: u32 = 0x5645_4255; // "UBEV"

const MAX_HIERARCHY_DEPTH: usize = 256;
const MAX_VALUE_DEPTH: usize = 64;

const VAL_NULL: u8 = 0;
const VAL_BOOL: u8 = 1;
const VAL_I64: u8 = 2;
const VAL_F64: u8 = 3;
const VAL_STRING: u8 = 4;
const VAL_ARRAY: u8 = 5;
const VAL_OBJECT: u8 = 6;

type FreeBufferFn = unsafe extern "system" fn(*mut u8);
type ReadBuf0Fn = unsafe extern "system" fn(*mut *mut u8, *mut i32) -> i32;
type ReadBuf1I32Fn = unsafe extern "system" fn(i32, *mut *mut u8, *mut i32) -> i32;
type DispatchEventsFn =
    unsafe extern "system" fn(i32, *const u8, i32, *mut *mut u8, *mut i32) -> i32;
type ReadTransformFn = unsafe extern "system" fn(i32, *mut NativeTransformSnapshot) -> i32;
type ReadRuntimeStatsFn = unsafe extern "system" fn(*mut NativeRuntimeStats) -> i32;

/// Fixed-layout Transform snapshot matching `Unbound.Host.EditorGuiNativeBridge.NativeTransformSnapshot`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct NativeTransformSnapshot {
    pub valid: u8,
    pub _pad0: u8,
    pub _pad1: u8,
    pub _pad2: u8,
    pub local_position: [f32; 3],
    pub local_euler_angles: [f32; 3],
    pub local_scale: [f32; 3],
    pub world_position: [f32; 3],
    pub world_euler_angles: [f32; 3],
}

/// Fixed-layout runtime & render stats matching `Unbound.Host.EditorGuiNativeBridge.NativeRuntimeStats`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct NativeRuntimeStats {
    pub draw_calls: u32,
    pub batches: u32,
    pub set_pass_calls: u32,
    pub frame_count: u32,
    pub triangles: u64,
    pub vertices: u64,
    pub managed_heap_mb: f64,
    pub fps: f32,
    pub frame_time_ms: f32,
    pub delta_time_ms: f32,
    pub gc_gen0: u32,
    pub gc_gen1: u32,
    pub gc_gen2: u32,
    pub game_object_count: u32,
    pub active_camera_count: u32,
    pub active_audio_source_count: u32,
    pub playing_audio_source_count: u32,
    pub rigidbody_count: u32,
    pub rigidbody2d_count: u32,
    pub screen_width: u32,
    pub screen_height: u32,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeComponentSummary {
    pub id: String,
    pub instance_id: i32,
    pub type_name: String,
    pub short_name: String,
    pub enabled: Option<bool>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeGameObjectNode {
    pub id: String,
    pub instance_id: i64,
    pub name: String,
    pub path: String,
    pub active_self: bool,
    pub active_in_hierarchy: bool,
    pub tag: String,
    pub layer: i32,
    pub is_static: bool,
    pub is_prefab_instance: bool,
    pub prefab_asset_path: Option<String>,
    pub has_prefab_overrides: bool,
    pub components: Vec<NativeComponentSummary>,
    pub children: Vec<NativeGameObjectNode>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeSceneTree {
    pub name: String,
    pub path: String,
    pub is_loaded: bool,
    pub is_dirty: bool,
    pub is_active: bool,
    pub roots: Vec<NativeGameObjectNode>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeAssetEntry {
    pub path: String,
    pub name: String,
    pub guid: String,
    pub asset_type: String,
    pub short_type: String,
    pub is_folder: bool,
    pub parent_folder: String,
    pub labels: Vec<String>,
}

#[derive(Clone, Debug, PartialEq)]
pub struct NativeSerializedProp {
    pub property_path: String,
    pub name: String,
    pub property_type: String,
    pub type_name: String,
    pub is_array: bool,
    pub value: Value,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeGuiCmd {
    pub id: String,
    pub kind: String,
    pub label: String,
    pub text: String,
    pub tooltip: String,
    pub value: Value,
    pub min: Option<f64>,
    pub max: Option<f64>,
    pub options: Vec<String>,
    pub message_type: Option<String>,
    pub enabled: bool,
    pub bold: bool,
    pub indent: i32,
    pub object_type: String,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeGuiEvent {
    pub control_id: String,
    pub kind: String,
    pub value: Value,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeGuiStreamSnapshot {
    pub has_custom_editor: bool,
    pub editor_type: Option<String>,
    pub title: String,
    pub commands: Vec<NativeGuiCmd>,
    pub error: Option<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeCustomWindowMeta {
    pub window_id: String,
    pub instance_id: i32,
    pub type_name: String,
    pub title: String,
}

/// Bound native function pointers into `Unbound.Host.EditorGuiNativeBridge`.
pub struct EditorGuiFfi {
    free_buffer: FreeBufferFn,
    read_hierarchy: ReadBuf0Fn,
    read_asset_list: ReadBuf1I32Fn,
    read_transform: ReadTransformFn,
    read_component_properties: ReadBuf1I32Fn,
    read_inspector_custom_gui: ReadBuf1I32Fn,
    dispatch_inspector_custom_gui_events: DispatchEventsFn,
    read_custom_windows: ReadBuf0Fn,
    read_custom_window_render: ReadBuf1I32Fn,
    dispatch_custom_window_events: DispatchEventsFn,
    read_runtime_stats: ReadRuntimeStatsFn,
}

impl EditorGuiFfi {
    pub fn bind(runtime: &ManagedRuntime) -> Result<Self> {
        unsafe {
            Ok(Self {
                free_buffer: runtime.function(BRIDGE_TYPE, "FreeBuffer")?,
                read_hierarchy: runtime.function(BRIDGE_TYPE, "ReadHierarchy")?,
                read_asset_list: runtime.function(BRIDGE_TYPE, "ReadAssetList")?,
                read_transform: runtime.function(BRIDGE_TYPE, "ReadTransform")?,
                read_component_properties: runtime
                    .function(BRIDGE_TYPE, "ReadComponentProperties")?,
                read_inspector_custom_gui: runtime
                    .function(BRIDGE_TYPE, "ReadInspectorCustomGui")?,
                dispatch_inspector_custom_gui_events: runtime
                    .function(BRIDGE_TYPE, "DispatchInspectorCustomGuiEvents")?,
                read_custom_windows: runtime.function(BRIDGE_TYPE, "ReadCustomWindows")?,
                read_custom_window_render: runtime
                    .function(BRIDGE_TYPE, "ReadCustomWindowRender")?,
                dispatch_custom_window_events: runtime
                    .function(BRIDGE_TYPE, "DispatchCustomWindowEvents")?,
                read_runtime_stats: runtime.function(BRIDGE_TYPE, "ReadRuntimeStats")?,
            })
        }
    }

    fn take_buffer<T>(
        &self,
        ptr: *mut u8,
        len: i32,
        decode: impl FnOnce(&[u8]) -> Result<T>,
    ) -> Result<T> {
        let slice = if ptr.is_null() || len <= 0 {
            &[][..]
        } else {
            unsafe { std::slice::from_raw_parts(ptr, len as usize) }
        };
        let res = decode(slice);
        if !ptr.is_null() {
            unsafe { (self.free_buffer)(ptr) };
        }
        res
    }

    pub fn read_hierarchy(&self) -> Result<Vec<NativeSceneTree>> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_hierarchy)(&mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadHierarchy returned {rc}");
        }
        self.take_buffer(ptr, len, decode_hierarchy)
    }

    pub fn read_asset_list(&self, limit: i32) -> Result<Vec<NativeAssetEntry>> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_asset_list)(limit, &mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadAssetList returned {rc}");
        }
        self.take_buffer(ptr, len, decode_asset_list)
    }

    pub fn read_transform(&self, instance_id: i32) -> Result<Option<NativeTransformSnapshot>> {
        let mut snap = NativeTransformSnapshot::default();
        let rc = unsafe { (self.read_transform)(instance_id, &mut snap) };
        if rc != 0 {
            bail!("EditorGuiNativeBridge.ReadTransform returned {rc}");
        }
        Ok((snap.valid != 0).then_some(snap))
    }

    pub fn read_component_properties(&self, instance_id: i32) -> Result<Vec<NativeSerializedProp>> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_component_properties)(instance_id, &mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadComponentProperties returned {rc}");
        }
        self.take_buffer(ptr, len, decode_component_properties)
    }

    pub fn read_inspector_custom_gui(&self, instance_id: i32) -> Result<NativeGuiStreamSnapshot> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_inspector_custom_gui)(instance_id, &mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadInspectorCustomGui returned {rc}");
        }
        self.take_buffer(ptr, len, decode_gui_stream)
    }

    pub fn dispatch_inspector_custom_gui_events(
        &self,
        instance_id: i32,
        events: &[NativeGuiEvent],
    ) -> Result<NativeGuiStreamSnapshot> {
        let encoded = encode_gui_events(events);
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe {
            (self.dispatch_inspector_custom_gui_events)(
                instance_id,
                encoded.as_ptr(),
                encoded.len() as i32,
                &mut ptr,
                &mut len,
            )
        };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.DispatchInspectorCustomGuiEvents returned {rc}");
        }
        self.take_buffer(ptr, len, decode_gui_stream)
    }

    pub fn read_custom_windows(&self) -> Result<Vec<NativeCustomWindowMeta>> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_custom_windows)(&mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadCustomWindows returned {rc}");
        }
        self.take_buffer(ptr, len, decode_custom_windows)
    }

    pub fn read_custom_window_render(&self, instance_id: i32) -> Result<NativeGuiStreamSnapshot> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_custom_window_render)(instance_id, &mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadCustomWindowRender returned {rc}");
        }
        self.take_buffer(ptr, len, decode_gui_stream)
    }

    pub fn dispatch_custom_window_events(
        &self,
        instance_id: i32,
        events: &[NativeGuiEvent],
    ) -> Result<NativeGuiStreamSnapshot> {
        let encoded = encode_gui_events(events);
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe {
            (self.dispatch_custom_window_events)(
                instance_id,
                encoded.as_ptr(),
                encoded.len() as i32,
                &mut ptr,
                &mut len,
            )
        };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.DispatchCustomWindowEvents returned {rc}");
        }
        self.take_buffer(ptr, len, decode_gui_stream)
    }

    pub fn read_runtime_stats(&self) -> Result<NativeRuntimeStats> {
        let mut stats = NativeRuntimeStats::default();
        let rc = unsafe { (self.read_runtime_stats)(&mut stats) };
        if rc != 0 {
            bail!("EditorGuiNativeBridge.ReadRuntimeStats returned {rc}");
        }
        Ok(stats)
    }
}

// ── Binary Decoders ─────────────────────────────────────────────────────────────────────────────

struct BinReader<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> BinReader<'a> {
    fn new(bytes: &'a [u8]) -> Self {
        Self { bytes, pos: 0 }
    }

    fn read_bytes(&mut self, n: usize) -> Result<&'a [u8]> {
        let end = self
            .pos
            .checked_add(n)
            .ok_or_else(|| anyhow::anyhow!("binary stream overflow"))?;
        if end > self.bytes.len() {
            bail!(
                "unexpected EOF in EditorGuiNativeBridge binary stream (need {n} at {}, len {})",
                self.pos,
                self.bytes.len()
            );
        }
        let slice = &self.bytes[self.pos..end];
        self.pos = end;
        Ok(slice)
    }

    fn read_u8(&mut self) -> Result<u8> {
        Ok(self.read_bytes(1)?[0])
    }

    fn read_i32(&mut self) -> Result<i32> {
        let b = self.read_bytes(4)?;
        Ok(i32::from_le_bytes([b[0], b[1], b[2], b[3]]))
    }

    fn read_u32(&mut self) -> Result<u32> {
        let b = self.read_bytes(4)?;
        Ok(u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
    }

    fn read_i64(&mut self) -> Result<i64> {
        let b = self.read_bytes(8)?;
        Ok(i64::from_le_bytes([
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
        ]))
    }

    fn read_u64(&mut self) -> Result<u64> {
        let b = self.read_bytes(8)?;
        Ok(u64::from_le_bytes([
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
        ]))
    }

    fn read_f64(&mut self) -> Result<f64> {
        let b = self.read_bytes(8)?;
        Ok(f64::from_le_bytes([
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
        ]))
    }

    fn read_str(&mut self) -> Result<String> {
        let len = self.read_u32()? as usize;
        if len == 0 {
            return Ok(String::new());
        }
        let b = self.read_bytes(len)?;
        Ok(String::from_utf8_lossy(b).into_owned())
    }

    fn read_string_table(&mut self) -> Result<Vec<String>> {
        let count = self.read_u32()? as usize;
        let mut out = Vec::with_capacity(count.min(4096));
        for _ in 0..count {
            out.push(self.read_str()?);
        }
        Ok(out)
    }

    fn read_value(&mut self, depth: usize) -> Result<Value> {
        if depth > MAX_VALUE_DEPTH {
            bail!("binary value nesting depth exceeded");
        }
        match self.read_u8()? {
            VAL_NULL => Ok(Value::Null),
            VAL_BOOL => Ok(Value::Bool(self.read_u8()? != 0)),
            VAL_I64 => Ok(Value::Number(Number::from(self.read_i64()?))),
            VAL_F64 => {
                let v = self.read_f64()?;
                Ok(Number::from_f64(v)
                    .map(Value::Number)
                    .unwrap_or(Value::Null))
            }
            VAL_STRING => Ok(Value::String(self.read_str()?)),
            VAL_ARRAY => {
                let count = self.read_u32()? as usize;
                let mut arr = Vec::with_capacity(count.min(1024));
                for _ in 0..count {
                    arr.push(self.read_value(depth + 1)?);
                }
                Ok(Value::Array(arr))
            }
            VAL_OBJECT => {
                let count = self.read_u32()? as usize;
                let mut map = Map::with_capacity(count.min(64));
                for _ in 0..count {
                    let k = self.read_str()?;
                    let v = self.read_value(depth + 1)?;
                    map.insert(k, v);
                }
                Ok(Value::Object(map))
            }
            other => bail!("unknown binary value tag {other}"),
        }
    }
}

pub fn decode_hierarchy(bytes: &[u8]) -> Result<Vec<NativeSceneTree>> {
    if bytes.is_empty() {
        return Ok(Vec::new());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic != MAGIC_HIERARCHY {
        bail!("invalid hierarchy binary magic: 0x{magic:08x}");
    }
    let session_gen = r.read_u64()?;
    let strings = r.read_string_table()?;
    let scene_count = r.read_u32()? as usize;
    let mut scenes = Vec::with_capacity(scene_count.min(64));
    for _ in 0..scene_count {
        let name = r.read_str()?;
        let path = r.read_str()?;
        let s_flags = r.read_u8()?;
        let root_count = r.read_u32()? as usize;
        let mut roots = Vec::with_capacity(root_count.min(4096));
        for _ in 0..root_count {
            roots.push(decode_go_node(&mut r, session_gen, &strings, "", 0)?);
        }
        scenes.push(NativeSceneTree {
            name,
            path,
            is_loaded: (s_flags & 1) != 0,
            is_dirty: (s_flags & 2) != 0,
            is_active: (s_flags & 4) != 0,
            roots,
        });
    }
    Ok(scenes)
}

fn decode_go_node(
    r: &mut BinReader<'_>,
    session_gen: u64,
    strings: &[String],
    parent_path: &str,
    depth: usize,
) -> Result<NativeGameObjectNode> {
    if depth > MAX_HIERARCHY_DEPTH {
        bail!("hierarchy binary nesting depth exceeded ({MAX_HIERARCHY_DEPTH})");
    }
    let instance_id = r.read_i32()?;
    let name = r.read_str()?;
    let tag_idx = r.read_u32()? as usize;
    let tag = strings
        .get(tag_idx)
        .cloned()
        .unwrap_or_else(|| "Untagged".into());
    let layer = r.read_i32()?;
    let flags = r.read_u8()?;
    let prefab_idx = r.read_u32()?;
    let prefab_asset_path = if prefab_idx == u32::MAX {
        None
    } else {
        strings.get(prefab_idx as usize).cloned()
    };

    let path = if parent_path.is_empty() {
        name.clone()
    } else {
        let mut p = String::with_capacity(parent_path.len() + 1 + name.len());
        p.push_str(parent_path);
        p.push('/');
        p.push_str(&name);
        p
    };

    let comp_count = r.read_u32()? as usize;
    let mut components = Vec::with_capacity(comp_count.min(64));
    for _ in 0..comp_count {
        let cid = r.read_i32()?;
        let type_idx = r.read_u32()? as usize;
        let type_name = strings
            .get(type_idx)
            .cloned()
            .unwrap_or_else(|| "Component".into());
        let short_name = type_name
            .rsplit('.')
            .next()
            .unwrap_or(&type_name)
            .to_string();
        let enabled = match r.read_u8()? {
            1 => Some(false),
            2 => Some(true),
            _ => None,
        };
        components.push(NativeComponentSummary {
            id: format!("obj:{session_gen}:{cid}"),
            instance_id: cid,
            type_name,
            short_name,
            enabled,
        });
    }

    let child_count = r.read_u32()? as usize;
    let mut children = Vec::with_capacity(child_count.min(256));
    for _ in 0..child_count {
        children.push(decode_go_node(r, session_gen, strings, &path, depth + 1)?);
    }

    Ok(NativeGameObjectNode {
        id: format!("obj:{session_gen}:{instance_id}"),
        instance_id: i64::from(instance_id),
        name,
        path,
        active_self: (flags & 1) != 0,
        active_in_hierarchy: (flags & 2) != 0,
        tag,
        layer,
        is_static: (flags & 4) != 0,
        is_prefab_instance: (flags & 8) != 0 || prefab_asset_path.is_some(),
        prefab_asset_path,
        has_prefab_overrides: (flags & 16) != 0,
        components,
        children,
    })
}

pub fn decode_asset_list(bytes: &[u8]) -> Result<Vec<NativeAssetEntry>> {
    if bytes.is_empty() {
        return Ok(Vec::new());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic != MAGIC_ASSETS {
        bail!("invalid asset list binary magic: 0x{magic:08x}");
    }
    let strings = r.read_string_table()?;
    let count = r.read_u32()? as usize;
    let mut assets = Vec::with_capacity(count.min(8192));
    for _ in 0..count {
        let path = r.read_str()?;
        let guid = r.read_str()?;
        let type_idx = r.read_u32()? as usize;
        let is_folder = r.read_u8()? != 0;
        let asset_type = strings
            .get(type_idx)
            .cloned()
            .unwrap_or_else(|| "Object".into());
        let short_type = asset_type
            .rsplit('.')
            .next()
            .unwrap_or(&asset_type)
            .to_string();
        let name = path.rsplit('/').next().unwrap_or(&path).to_string();
        let parent_folder = path
            .rsplit_once('/')
            .map(|(p, _)| p.to_string())
            .unwrap_or_default();
        assets.push(NativeAssetEntry {
            path,
            name,
            guid,
            asset_type,
            short_type,
            is_folder,
            parent_folder,
            labels: Vec::new(),
        });
    }
    Ok(assets)
}

pub fn decode_component_properties(bytes: &[u8]) -> Result<Vec<NativeSerializedProp>> {
    if bytes.is_empty() {
        return Ok(Vec::new());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic != MAGIC_PROPS {
        bail!("invalid component properties binary magic: 0x{magic:08x}");
    }
    let count = r.read_u32()? as usize;
    let mut props = Vec::with_capacity(count.min(512));
    for _ in 0..count {
        let property_path = r.read_str()?;
        let name = r.read_str()?;
        let property_type = r.read_str()?;
        let type_name = r.read_str()?;
        let is_array = r.read_u8()? != 0;
        let value = r.read_value(0)?;
        props.push(NativeSerializedProp {
            property_path,
            name,
            property_type,
            type_name,
            is_array,
            value,
        });
    }
    Ok(props)
}

pub fn decode_gui_stream(bytes: &[u8]) -> Result<NativeGuiStreamSnapshot> {
    if bytes.is_empty() {
        return Ok(NativeGuiStreamSnapshot::default());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic != MAGIC_GUI_STREAM {
        bail!("invalid GUI stream binary magic: 0x{magic:08x}");
    }
    let has_custom_editor = r.read_u8()? != 0;
    let editor_type = r.read_str()?;
    let title = r.read_str()?;
    let error = r.read_str()?;
    let count = r.read_u32()? as usize;
    let mut commands = Vec::with_capacity(count.min(512));
    for _ in 0..count {
        let id = r.read_str()?;
        let kind = r.read_str()?;
        let label = r.read_str()?;
        let text = r.read_str()?;
        let tooltip = r.read_str()?;
        let value = r.read_value(0)?;
        let opt_flags = r.read_u8()?;
        let min = if (opt_flags & 1) != 0 {
            Some(r.read_f64()?)
        } else {
            None
        };
        let max = if (opt_flags & 2) != 0 {
            Some(r.read_f64()?)
        } else {
            None
        };
        let enabled = (opt_flags & 4) != 0;
        let bold = (opt_flags & 8) != 0;
        let indent = r.read_i32()?;
        let message_type = r.read_str()?;
        let object_type = r.read_str()?;
        let opt_count = r.read_u32()? as usize;
        let mut options = Vec::with_capacity(opt_count.min(128));
        for _ in 0..opt_count {
            options.push(r.read_str()?);
        }
        commands.push(NativeGuiCmd {
            id,
            kind,
            label,
            text,
            tooltip,
            value,
            min,
            max,
            options,
            message_type: (!message_type.is_empty()).then_some(message_type),
            enabled,
            bold,
            indent,
            object_type,
        });
    }
    Ok(NativeGuiStreamSnapshot {
        has_custom_editor,
        editor_type: (!editor_type.is_empty()).then_some(editor_type),
        title,
        commands,
        error: (!error.is_empty()).then_some(error),
    })
}

pub fn decode_custom_windows(bytes: &[u8]) -> Result<Vec<NativeCustomWindowMeta>> {
    if bytes.is_empty() {
        return Ok(Vec::new());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic != MAGIC_WINDOWS {
        bail!("invalid custom windows binary magic: 0x{magic:08x}");
    }
    let session_gen = r.read_u64()?;
    let count = r.read_u32()? as usize;
    let mut windows = Vec::with_capacity(count.min(64));
    for _ in 0..count {
        let instance_id = r.read_i32()?;
        let type_name = r.read_str()?;
        let title = r.read_str()?;
        windows.push(NativeCustomWindowMeta {
            window_id: format!("win:{session_gen}:{instance_id}"),
            instance_id,
            type_name,
            title,
        });
    }
    Ok(windows)
}

pub fn encode_gui_events(events: &[NativeGuiEvent]) -> Vec<u8> {
    let mut buf = Vec::with_capacity(16 + events.len() * 32);
    buf.extend_from_slice(&MAGIC_EVENTS.to_le_bytes());
    buf.extend_from_slice(&(events.len() as u32).to_le_bytes());
    for ev in events {
        write_bin_str(&mut buf, &ev.control_id);
        write_bin_str(&mut buf, &ev.kind);
        write_bin_value(&mut buf, &ev.value, 0);
    }
    buf
}

fn write_bin_str(buf: &mut Vec<u8>, s: &str) {
    buf.extend_from_slice(&(s.len() as u32).to_le_bytes());
    buf.extend_from_slice(s.as_bytes());
}

fn write_bin_value(buf: &mut Vec<u8>, v: &Value, depth: usize) {
    if depth >= MAX_VALUE_DEPTH {
        buf.push(VAL_NULL);
        return;
    }
    match v {
        Value::Null => buf.push(VAL_NULL),
        Value::Bool(b) => {
            buf.push(VAL_BOOL);
            buf.push(u8::from(*b));
        }
        Value::Number(n) => {
            if let Some(i) = n.as_i64() {
                buf.push(VAL_I64);
                buf.extend_from_slice(&i.to_le_bytes());
            } else {
                buf.push(VAL_F64);
                buf.extend_from_slice(&n.as_f64().unwrap_or(0.0).to_le_bytes());
            }
        }
        Value::String(s) => {
            buf.push(VAL_STRING);
            write_bin_str(buf, s);
        }
        Value::Array(arr) => {
            buf.push(VAL_ARRAY);
            buf.extend_from_slice(&(arr.len() as u32).to_le_bytes());
            for item in arr {
                write_bin_value(buf, item, depth + 1);
            }
        }
        Value::Object(map) => {
            buf.push(VAL_OBJECT);
            buf.extend_from_slice(&(map.len() as u32).to_le_bytes());
            for (k, val) in map {
                write_bin_str(buf, k);
                write_bin_value(buf, val, depth + 1);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn push_str(buf: &mut Vec<u8>, s: &str) {
        buf.extend_from_slice(&(s.len() as u32).to_le_bytes());
        buf.extend_from_slice(s.as_bytes());
    }

    #[test]
    fn decode_hierarchy_reconstructs_nested_paths_components_and_prefabs() {
        let mut buf = Vec::new();
        buf.extend_from_slice(&MAGIC_HIERARCHY.to_le_bytes());
        buf.extend_from_slice(&7u64.to_le_bytes());
        // String table: 0="Player", 1="UnityEngine.Transform", 2="UnityEngine.Light", 3="Assets/Hero.prefab"
        buf.extend_from_slice(&4u32.to_le_bytes());
        for s in [
            "Player",
            "UnityEngine.Transform",
            "UnityEngine.Light",
            "Assets/Hero.prefab",
        ] {
            push_str(&mut buf, s);
        }
        // 1 scene
        buf.extend_from_slice(&1u32.to_le_bytes());
        push_str(&mut buf, "Main");
        push_str(&mut buf, "Assets/Main.unity");
        buf.push(1 | 4); // loaded | active
        // 1 root
        buf.extend_from_slice(&1u32.to_le_bytes());
        // Root GO: Hero
        buf.extend_from_slice(&(-100i32).to_le_bytes());
        push_str(&mut buf, "Hero");
        buf.extend_from_slice(&0u32.to_le_bytes()); // tag="Player"
        buf.extend_from_slice(&3i32.to_le_bytes()); // layer=3
        buf.push(1 | 2 | 8); // activeSelf | activeInHierarchy | isPrefabInstance
        buf.extend_from_slice(&3u32.to_le_bytes()); // prefab path
        // 1 component: Transform
        buf.extend_from_slice(&1u32.to_le_bytes());
        buf.extend_from_slice(&(-102i32).to_le_bytes());
        buf.extend_from_slice(&1u32.to_le_bytes());
        buf.push(0); // enabled=None
        // 1 child: Lamp
        buf.extend_from_slice(&1u32.to_le_bytes());
        buf.extend_from_slice(&(-104i32).to_le_bytes());
        push_str(&mut buf, "Lamp");
        buf.extend_from_slice(&0u32.to_le_bytes());
        buf.extend_from_slice(&0i32.to_le_bytes());
        buf.push(1 | 2);
        buf.extend_from_slice(&u32::MAX.to_le_bytes());
        // 1 component: Light (enabled=false)
        buf.extend_from_slice(&1u32.to_le_bytes());
        buf.extend_from_slice(&(-106i32).to_le_bytes());
        buf.extend_from_slice(&2u32.to_le_bytes());
        buf.push(1); // enabled=Some(false)
        buf.extend_from_slice(&0u32.to_le_bytes()); // 0 children

        let scenes = decode_hierarchy(&buf).expect("decode hierarchy");
        assert_eq!(scenes.len(), 1);
        assert_eq!(scenes[0].name, "Main");
        assert!(scenes[0].is_active && scenes[0].is_loaded && !scenes[0].is_dirty);
        let hero = &scenes[0].roots[0];
        assert_eq!(hero.id, "obj:7:-100");
        assert_eq!(hero.path, "Hero");
        assert!(hero.is_prefab_instance);
        assert_eq!(
            hero.prefab_asset_path.as_deref(),
            Some("Assets/Hero.prefab")
        );
        assert_eq!(hero.components[0].short_name, "Transform");
        assert_eq!(hero.components[0].enabled, None);
        let lamp = &hero.children[0];
        assert_eq!(lamp.id, "obj:7:-104");
        assert_eq!(lamp.path, "Hero/Lamp");
        assert_eq!(lamp.components[0].short_name, "Light");
        assert_eq!(lamp.components[0].enabled, Some(false));
    }

    #[test]
    fn decode_asset_list_and_properties_and_gui_stream_round_trip() {
        let mut abuf = Vec::new();
        abuf.extend_from_slice(&MAGIC_ASSETS.to_le_bytes());
        abuf.extend_from_slice(&1u32.to_le_bytes());
        push_str(&mut abuf, "UnityEngine.Material");
        abuf.extend_from_slice(&1u32.to_le_bytes());
        push_str(&mut abuf, "Assets/Mats/Wood.mat");
        push_str(&mut abuf, "abcd1234");
        abuf.extend_from_slice(&0u32.to_le_bytes());
        abuf.push(0);
        let assets = decode_asset_list(&abuf).expect("decode assets");
        assert_eq!(assets.len(), 1);
        assert_eq!(assets[0].name, "Wood.mat");
        assert_eq!(assets[0].parent_folder, "Assets/Mats");
        assert_eq!(assets[0].short_type, "Material");

        let mut pbuf = Vec::new();
        pbuf.extend_from_slice(&MAGIC_PROPS.to_le_bytes());
        pbuf.extend_from_slice(&1u32.to_le_bytes());
        push_str(&mut pbuf, "m_Speed");
        push_str(&mut pbuf, "m_Speed");
        push_str(&mut pbuf, "Float");
        push_str(&mut pbuf, "float");
        pbuf.push(0);
        pbuf.push(VAL_F64);
        pbuf.extend_from_slice(&4.5f64.to_le_bytes());
        let props = decode_component_properties(&pbuf).expect("decode props");
        assert_eq!(props.len(), 1);
        assert_eq!(props[0].value.as_f64(), Some(4.5));

        let mut wbuf = Vec::new();
        wbuf.extend_from_slice(&MAGIC_WINDOWS.to_le_bytes());
        wbuf.extend_from_slice(&3u64.to_le_bytes());
        wbuf.extend_from_slice(&1u32.to_le_bytes());
        wbuf.extend_from_slice(&(-50i32).to_le_bytes());
        push_str(&mut wbuf, "MyToolWindow");
        push_str(&mut wbuf, "My Tool");
        let wins = decode_custom_windows(&wbuf).expect("decode windows");
        assert_eq!(wins.len(), 1);
        assert_eq!(wins[0].window_id, "win:3:-50");
        assert_eq!(wins[0].title, "My Tool");

        // Corrupt magic rejected loudly
        assert!(decode_hierarchy(&[0, 1, 2, 3]).is_err());
        assert!(decode_asset_list(&[0, 1, 2, 3]).is_err());
        assert!(decode_component_properties(&[0, 1, 2, 3]).is_err());
        assert!(decode_gui_stream(&[0, 1, 2, 3]).is_err());
        assert!(decode_custom_windows(&[0, 1, 2, 3]).is_err());
    }

    #[test]
    fn encode_gui_events_and_hierarchy_depth_cap() {
        let encoded = encode_gui_events(&[NativeGuiEvent {
            control_id: "btn_1".into(),
            kind: "change".into(),
            value: serde_json::json!({"assetPath": "Assets/Mat.mat", "flag": true, "n": 42}),
        }]);
        let mut r = BinReader::new(&encoded);
        assert_eq!(r.read_u32().unwrap(), MAGIC_EVENTS);
        assert_eq!(r.read_u32().unwrap(), 1);
        assert_eq!(r.read_str().unwrap(), "btn_1");
        assert_eq!(r.read_str().unwrap(), "change");
        let val = r.read_value(0).unwrap();
        assert_eq!(val["assetPath"], "Assets/Mat.mat");
        assert_eq!(val["flag"], true);
        assert_eq!(val["n"], 42);

        // Excessively nested hierarchy (> MAX_HIERARCHY_DEPTH) returns an error instead of stack overflow.
        let mut deep = Vec::new();
        deep.extend_from_slice(&MAGIC_HIERARCHY.to_le_bytes());
        deep.extend_from_slice(&1u64.to_le_bytes());
        deep.extend_from_slice(&0u32.to_le_bytes()); // empty string table
        deep.extend_from_slice(&1u32.to_le_bytes()); // 1 scene
        push_str(&mut deep, "Deep");
        push_str(&mut deep, "");
        deep.push(1);
        deep.extend_from_slice(&1u32.to_le_bytes()); // 1 root
        for depth in 0..=(MAX_HIERARCHY_DEPTH + 1) {
            deep.extend_from_slice(&(depth as i32).to_le_bytes());
            push_str(&mut deep, "N");
            deep.extend_from_slice(&0u32.to_le_bytes());
            deep.extend_from_slice(&0i32.to_le_bytes());
            deep.push(3);
            deep.extend_from_slice(&u32::MAX.to_le_bytes());
            deep.extend_from_slice(&0u32.to_le_bytes()); // 0 comps
            let children = if depth <= MAX_HIERARCHY_DEPTH {
                1u32
            } else {
                0u32
            };
            deep.extend_from_slice(&children.to_le_bytes());
        }
        assert!(decode_hierarchy(&deep).is_err());
    }
}
