//! Zero-JSON binary `UBI1` codec and strongly typed structs for Asset Importer Inspectors
//! (`TextureImporter`, `ModelImporter`, `AudioImporter`, `Material`, `.asmdef`, `.cs`/text,
//! `.prefab`, `.unity` scene) shared across `unbound-runtime`, `unbound`, and `unbound-editor-ui`.

use anyhow::{Result, bail};

pub const MAGIC_IMPORTER: u32 = 0x3149_4255; // "UBI1"

pub const IMPORTER_KIND_GENERIC: u8 = 0;
pub const IMPORTER_KIND_TEXTURE: u8 = 1;
pub const IMPORTER_KIND_MODEL: u8 = 2;
pub const IMPORTER_KIND_AUDIO: u8 = 3;
pub const IMPORTER_KIND_MATERIAL: u8 = 4;
pub const IMPORTER_KIND_ASMDEF: u8 = 5;
pub const IMPORTER_KIND_SCRIPT_TEXT: u8 = 6;
pub const IMPORTER_KIND_PREFAB_ASSET: u8 = 7;
pub const IMPORTER_KIND_SCENE_ASSET: u8 = 8;

#[repr(u8)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum ImporterApplyAction {
    #[default]
    Apply = 0,
    ExtractMaterials = 1,
    ExtractTextures = 2,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct TexturePlatformOverride {
    pub platform_name: String,
    pub overridden: bool,
    pub max_texture_size: i32,
    pub resize_algorithm: i32,
    pub format: i32,
    pub texture_compression: i32,
    pub compression_quality: i32,
    pub crunched_compression: bool,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct TextureImporterData {
    pub texture_type: i32,
    pub texture_shape: i32,
    pub srgb_texture: bool,
    pub alpha_is_transparency: bool,
    pub is_readable: bool,
    pub mipmap_enabled: bool,
    pub streaming_mipmaps: bool,
    pub convert_to_normalmap: bool,
    pub flip_green_channel: bool,
    pub sprite_generate_fallback_physics_shape: bool,
    pub alpha_source: i32,
    pub npot_scale: i32,
    pub wrap_mode_u: i32,
    pub wrap_mode_v: i32,
    pub wrap_mode_w: i32,
    pub filter_mode: i32,
    pub aniso_level: i32,
    pub mip_map_bias: f32,
    pub heightmap_scale: f32,
    pub sprite_import_mode: i32,
    pub sprite_pixels_per_unit: f32,
    pub sprite_mesh_type: i32,
    pub sprite_extrude: u32,
    pub sprite_pivot: [f32; 2],
    pub sprite_border: [f32; 4],
    pub source_width: u32,
    pub source_height: u32,
    pub platforms: Vec<TexturePlatformOverride>,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct ModelClipSummary {
    pub name: String,
    pub first_frame: f32,
    pub last_frame: f32,
    pub loop_time: bool,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct ModelImporterData {
    // Model tab
    pub global_scale: f32,
    pub use_file_scale: bool,
    pub use_file_units: bool,
    pub bake_axis_conversion: bool,
    pub import_blend_shapes: bool,
    pub import_visibility: bool,
    pub import_cameras: bool,
    pub import_lights: bool,
    pub is_readable: bool,
    pub add_collider: bool,
    pub weld_vertices: bool,
    pub keep_quads: bool,
    pub swap_uv_channels: bool,
    pub generate_secondary_uv: bool,
    pub mesh_compression: i32,
    pub index_format: i32,
    pub import_normals: i32,
    pub import_tangents: i32,
    pub normal_smoothing_angle: f32,
    // Rig tab
    pub animation_type: i32,
    pub avatar_setup: i32,
    pub skin_weights: i32,
    pub max_bones_per_vertex: i32,
    pub optimize_game_objects: bool,
    // Animation tab
    pub import_animation: bool,
    pub import_constraints: bool,
    pub resample_curves: bool,
    pub animation_compression: i32,
    pub clips: Vec<ModelClipSummary>,
    // Materials tab
    pub material_import_mode: i32,
    pub material_location: i32,
    pub material_name: i32,
    pub material_search: i32,
    pub embedded_materials: Vec<String>,
    pub extract_folder: String,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct AudioPlatformOverride {
    pub platform_name: String,
    pub overridden: bool,
    pub load_type: i32,
    pub preload_audio_data: bool,
    pub compression_format: i32,
    pub quality: f32,
    pub sample_rate_setting: i32,
    pub sample_rate_override: u32,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct AudioImporterData {
    pub force_to_mono: bool,
    pub normalize: bool,
    pub load_in_background: bool,
    pub ambisonic: bool,
    pub duration_secs: f32,
    pub channels: i32,
    pub frequency: i32,
    pub total_samples: i32,
    pub platforms: Vec<AudioPlatformOverride>,
}

#[derive(Clone, Debug, PartialEq)]
pub enum MaterialShaderPropValue {
    Color([f32; 4]),
    Vector([f32; 4]),
    Float(f32),
    Range(f32),
    Int(i32),
    Texture {
        asset_path: String,
        name: String,
        instance_id: i32,
        scale: [f32; 2],
        offset: [f32; 2],
    },
}

impl Default for MaterialShaderPropValue {
    fn default() -> Self {
        Self::Float(0.0)
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct MaterialShaderProp {
    pub name: String,
    pub display_name: String,
    pub prop_type: u8, // 0=Color, 1=Vector, 2=Float, 3=Range, 4=Texture, 5=Int
    pub flags: u32,
    pub range_min: f32,
    pub range_max: f32,
    pub attributes: Vec<String>,
    pub value: MaterialShaderPropValue,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct MaterialAssetData {
    pub shader_name: String,
    pub custom_shader_gui: String,
    pub render_queue: i32,
    pub raw_render_queue: i32,
    pub shader_render_queue: i32,
    pub enable_instancing: bool,
    pub double_sided_gi: bool,
    pub has_custom_shader_gui: bool,
    pub global_illumination_flags: i32,
    pub keywords: Vec<String>,
    pub properties: Vec<MaterialShaderProp>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct AsmdefData {
    pub name: String,
    pub root_namespace: String,
    pub references: Vec<String>,
    pub include_platforms: Vec<String>,
    pub exclude_platforms: Vec<String>,
    pub allow_unsafe_code: bool,
    pub override_references: bool,
    pub auto_referenced: bool,
    pub no_engine_references: bool,
    pub define_constraints: Vec<String>,
    pub precompiled_references: Vec<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ScriptTextData {
    pub extension: String,
    pub text_preview: String,
    pub total_lines: u32,
    pub file_size_bytes: u64,
    pub truncated: bool,
    pub is_script: bool,
    pub class_name: String,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct PrefabAssetData {
    pub root_name: String,
    pub child_count: u32,
    pub is_variant: bool,
    pub base_prefab_path: String,
    pub root_components: Vec<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct SceneAssetData {
    pub in_build_settings: bool,
    pub build_index: i32,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub enum NativeImporterPayload {
    #[default]
    Generic,
    Texture(TextureImporterData),
    Model(ModelImporterData),
    Audio(AudioImporterData),
    Material(MaterialAssetData),
    Asmdef(AsmdefData),
    ScriptText(ScriptTextData),
    PrefabAsset(PrefabAssetData),
    SceneAsset(SceneAssetData),
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeImporterData {
    pub asset_path: String,
    pub importer_type: String,
    pub guid: String,
    pub main_asset_instance_id: i32,
    pub payload: NativeImporterPayload,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeShaderInfo {
    pub name: String,
    pub supported: bool,
    pub hidden: bool,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeAssetPreviewInfo {
    pub kind: String, // "none" | "texture" | "material" | "model" | "prefab" | "audio"
    pub texture_handle: u64,
    pub width: u32,
    pub height: u32,
    pub mip_count: u32,
    pub format_name: String,
    pub memory_bytes: u64,
    pub vertex_count: u32,
    pub triangle_count: u32,
    pub submesh_count: u32,
    pub bounds_size: [f32; 3],
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeAudioWaveform {
    pub path: String,
    pub duration: f32,
    pub channels: i32,
    pub frequency: i32,
    pub samples: i32,
    pub load_type: String,
    pub file_size_bytes: u64,
    pub mins: Vec<f32>,
    pub maxs: Vec<f32>,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeAudioPlaybackState {
    pub path: String,
    pub is_playing: bool,
    pub is_paused: bool,
    pub looping: bool,
    pub time: f32,
    pub duration: f32,
}

// ── Binary UBI1 Encoder ────────────────────────────────────────────────────────────────────────

fn push_str(buf: &mut Vec<u8>, s: &str) {
    buf.extend_from_slice(&(s.len() as u32).to_le_bytes());
    buf.extend_from_slice(s.as_bytes());
}

fn push_str_list(buf: &mut Vec<u8>, items: &[String]) {
    buf.extend_from_slice(&(items.len() as u32).to_le_bytes());
    for s in items {
        push_str(buf, s);
    }
}

pub fn encode_ubi1(data: &NativeImporterData, action: ImporterApplyAction) -> Vec<u8> {
    let mut buf = Vec::with_capacity(512);
    buf.extend_from_slice(&MAGIC_IMPORTER.to_le_bytes());
    buf.push(action as u8);
    push_str(&mut buf, &data.asset_path);
    push_str(&mut buf, &data.importer_type);
    push_str(&mut buf, &data.guid);
    buf.extend_from_slice(&data.main_asset_instance_id.to_le_bytes());

    match &data.payload {
        NativeImporterPayload::Generic => {
            buf.push(IMPORTER_KIND_GENERIC);
        }
        NativeImporterPayload::Texture(t) => {
            buf.push(IMPORTER_KIND_TEXTURE);
            buf.extend_from_slice(&t.texture_type.to_le_bytes());
            buf.extend_from_slice(&t.texture_shape.to_le_bytes());
            let mut flags = 0u8;
            if t.srgb_texture {
                flags |= 1 << 0;
            }
            if t.alpha_is_transparency {
                flags |= 1 << 1;
            }
            if t.is_readable {
                flags |= 1 << 2;
            }
            if t.mipmap_enabled {
                flags |= 1 << 3;
            }
            if t.streaming_mipmaps {
                flags |= 1 << 4;
            }
            if t.convert_to_normalmap {
                flags |= 1 << 5;
            }
            if t.flip_green_channel {
                flags |= 1 << 6;
            }
            if t.sprite_generate_fallback_physics_shape {
                flags |= 1 << 7;
            }
            buf.push(flags);
            buf.extend_from_slice(&t.alpha_source.to_le_bytes());
            buf.extend_from_slice(&t.npot_scale.to_le_bytes());
            buf.extend_from_slice(&t.wrap_mode_u.to_le_bytes());
            buf.extend_from_slice(&t.wrap_mode_v.to_le_bytes());
            buf.extend_from_slice(&t.wrap_mode_w.to_le_bytes());
            buf.extend_from_slice(&t.filter_mode.to_le_bytes());
            buf.extend_from_slice(&t.aniso_level.to_le_bytes());
            buf.extend_from_slice(&t.mip_map_bias.to_le_bytes());
            buf.extend_from_slice(&t.heightmap_scale.to_le_bytes());
            buf.extend_from_slice(&t.sprite_import_mode.to_le_bytes());
            buf.extend_from_slice(&t.sprite_pixels_per_unit.to_le_bytes());
            buf.extend_from_slice(&t.sprite_mesh_type.to_le_bytes());
            buf.extend_from_slice(&t.sprite_extrude.to_le_bytes());
            for v in t.sprite_pivot {
                buf.extend_from_slice(&v.to_le_bytes());
            }
            for v in t.sprite_border {
                buf.extend_from_slice(&v.to_le_bytes());
            }
            buf.extend_from_slice(&t.source_width.to_le_bytes());
            buf.extend_from_slice(&t.source_height.to_le_bytes());
            buf.extend_from_slice(&(t.platforms.len() as u32).to_le_bytes());
            for p in &t.platforms {
                push_str(&mut buf, &p.platform_name);
                buf.push(u8::from(p.overridden));
                buf.extend_from_slice(&p.max_texture_size.to_le_bytes());
                buf.extend_from_slice(&p.resize_algorithm.to_le_bytes());
                buf.extend_from_slice(&p.format.to_le_bytes());
                buf.extend_from_slice(&p.texture_compression.to_le_bytes());
                buf.extend_from_slice(&p.compression_quality.to_le_bytes());
                buf.push(u8::from(p.crunched_compression));
            }
        }
        NativeImporterPayload::Model(m) => {
            buf.push(IMPORTER_KIND_MODEL);
            buf.extend_from_slice(&m.global_scale.to_le_bytes());
            let mut flags = 0u32;
            if m.use_file_scale {
                flags |= 1 << 0;
            }
            if m.use_file_units {
                flags |= 1 << 1;
            }
            if m.bake_axis_conversion {
                flags |= 1 << 2;
            }
            if m.import_blend_shapes {
                flags |= 1 << 3;
            }
            if m.import_visibility {
                flags |= 1 << 4;
            }
            if m.import_cameras {
                flags |= 1 << 5;
            }
            if m.import_lights {
                flags |= 1 << 6;
            }
            if m.is_readable {
                flags |= 1 << 7;
            }
            if m.add_collider {
                flags |= 1 << 8;
            }
            if m.weld_vertices {
                flags |= 1 << 9;
            }
            if m.keep_quads {
                flags |= 1 << 10;
            }
            if m.swap_uv_channels {
                flags |= 1 << 11;
            }
            if m.generate_secondary_uv {
                flags |= 1 << 12;
            }
            if m.import_animation {
                flags |= 1 << 13;
            }
            if m.import_constraints {
                flags |= 1 << 14;
            }
            if m.resample_curves {
                flags |= 1 << 15;
            }
            if m.optimize_game_objects {
                flags |= 1 << 16;
            }
            buf.extend_from_slice(&flags.to_le_bytes());
            buf.extend_from_slice(&m.mesh_compression.to_le_bytes());
            buf.extend_from_slice(&m.index_format.to_le_bytes());
            buf.extend_from_slice(&m.import_normals.to_le_bytes());
            buf.extend_from_slice(&m.import_tangents.to_le_bytes());
            buf.extend_from_slice(&m.normal_smoothing_angle.to_le_bytes());
            buf.extend_from_slice(&m.animation_type.to_le_bytes());
            buf.extend_from_slice(&m.avatar_setup.to_le_bytes());
            buf.extend_from_slice(&m.skin_weights.to_le_bytes());
            buf.extend_from_slice(&m.max_bones_per_vertex.to_le_bytes());
            buf.extend_from_slice(&m.animation_compression.to_le_bytes());
            buf.extend_from_slice(&(m.clips.len() as u32).to_le_bytes());
            for c in &m.clips {
                push_str(&mut buf, &c.name);
                buf.extend_from_slice(&c.first_frame.to_le_bytes());
                buf.extend_from_slice(&c.last_frame.to_le_bytes());
                buf.push(u8::from(c.loop_time));
            }
            buf.extend_from_slice(&m.material_import_mode.to_le_bytes());
            buf.extend_from_slice(&m.material_location.to_le_bytes());
            buf.extend_from_slice(&m.material_name.to_le_bytes());
            buf.extend_from_slice(&m.material_search.to_le_bytes());
            push_str_list(&mut buf, &m.embedded_materials);
            push_str(&mut buf, &m.extract_folder);
        }
        NativeImporterPayload::Audio(a) => {
            buf.push(IMPORTER_KIND_AUDIO);
            let mut flags = 0u8;
            if a.force_to_mono {
                flags |= 1 << 0;
            }
            if a.normalize {
                flags |= 1 << 1;
            }
            if a.load_in_background {
                flags |= 1 << 2;
            }
            if a.ambisonic {
                flags |= 1 << 3;
            }
            buf.push(flags);
            buf.extend_from_slice(&a.duration_secs.to_le_bytes());
            buf.extend_from_slice(&a.channels.to_le_bytes());
            buf.extend_from_slice(&a.frequency.to_le_bytes());
            buf.extend_from_slice(&a.total_samples.to_le_bytes());
            buf.extend_from_slice(&(a.platforms.len() as u32).to_le_bytes());
            for p in &a.platforms {
                push_str(&mut buf, &p.platform_name);
                buf.push(u8::from(p.overridden));
                buf.extend_from_slice(&p.load_type.to_le_bytes());
                buf.push(u8::from(p.preload_audio_data));
                buf.extend_from_slice(&p.compression_format.to_le_bytes());
                buf.extend_from_slice(&p.quality.to_le_bytes());
                buf.extend_from_slice(&p.sample_rate_setting.to_le_bytes());
                buf.extend_from_slice(&p.sample_rate_override.to_le_bytes());
            }
        }
        NativeImporterPayload::Material(m) => {
            buf.push(IMPORTER_KIND_MATERIAL);
            push_str(&mut buf, &m.shader_name);
            push_str(&mut buf, &m.custom_shader_gui);
            buf.extend_from_slice(&m.render_queue.to_le_bytes());
            buf.extend_from_slice(&m.raw_render_queue.to_le_bytes());
            buf.extend_from_slice(&m.shader_render_queue.to_le_bytes());
            let mut flags = 0u8;
            if m.enable_instancing {
                flags |= 1 << 0;
            }
            if m.double_sided_gi {
                flags |= 1 << 1;
            }
            if m.has_custom_shader_gui {
                flags |= 1 << 2;
            }
            buf.push(flags);
            buf.extend_from_slice(&m.global_illumination_flags.to_le_bytes());
            push_str_list(&mut buf, &m.keywords);
            buf.extend_from_slice(&(m.properties.len() as u32).to_le_bytes());
            for prop in &m.properties {
                push_str(&mut buf, &prop.name);
                push_str(&mut buf, &prop.display_name);
                let wire_prop_type: u8 = match &prop.value {
                    MaterialShaderPropValue::Color(_) => 0,
                    MaterialShaderPropValue::Vector(_) => 1,
                    MaterialShaderPropValue::Float(_) => 2,
                    MaterialShaderPropValue::Range(_) => 3,
                    MaterialShaderPropValue::Texture { .. } => 4,
                    MaterialShaderPropValue::Int(_) => 5,
                };
                buf.push(wire_prop_type);
                buf.extend_from_slice(&prop.flags.to_le_bytes());
                buf.extend_from_slice(&prop.range_min.to_le_bytes());
                buf.extend_from_slice(&prop.range_max.to_le_bytes());
                push_str_list(&mut buf, &prop.attributes);
                match &prop.value {
                    MaterialShaderPropValue::Color(c) | MaterialShaderPropValue::Vector(c) => {
                        for v in c {
                            buf.extend_from_slice(&v.to_le_bytes());
                        }
                    }
                    MaterialShaderPropValue::Float(v) | MaterialShaderPropValue::Range(v) => {
                        buf.extend_from_slice(&v.to_le_bytes());
                    }
                    MaterialShaderPropValue::Int(v) => {
                        buf.extend_from_slice(&v.to_le_bytes());
                    }
                    MaterialShaderPropValue::Texture {
                        asset_path,
                        name,
                        instance_id,
                        scale,
                        offset,
                    } => {
                        push_str(&mut buf, asset_path);
                        push_str(&mut buf, name);
                        buf.extend_from_slice(&instance_id.to_le_bytes());
                        buf.extend_from_slice(&scale[0].to_le_bytes());
                        buf.extend_from_slice(&scale[1].to_le_bytes());
                        buf.extend_from_slice(&offset[0].to_le_bytes());
                        buf.extend_from_slice(&offset[1].to_le_bytes());
                    }
                }
            }
        }
        NativeImporterPayload::Asmdef(a) => {
            buf.push(IMPORTER_KIND_ASMDEF);
            push_str(&mut buf, &a.name);
            push_str(&mut buf, &a.root_namespace);
            push_str_list(&mut buf, &a.references);
            push_str_list(&mut buf, &a.include_platforms);
            push_str_list(&mut buf, &a.exclude_platforms);
            let mut flags = 0u8;
            if a.allow_unsafe_code {
                flags |= 1 << 0;
            }
            if a.override_references {
                flags |= 1 << 1;
            }
            if a.auto_referenced {
                flags |= 1 << 2;
            }
            if a.no_engine_references {
                flags |= 1 << 3;
            }
            buf.push(flags);
            push_str_list(&mut buf, &a.define_constraints);
            push_str_list(&mut buf, &a.precompiled_references);
        }
        NativeImporterPayload::ScriptText(s) => {
            buf.push(IMPORTER_KIND_SCRIPT_TEXT);
            push_str(&mut buf, &s.extension);
            push_str(&mut buf, &s.text_preview);
            buf.extend_from_slice(&s.total_lines.to_le_bytes());
            buf.extend_from_slice(&s.file_size_bytes.to_le_bytes());
            buf.push(u8::from(s.truncated));
            buf.push(u8::from(s.is_script));
            push_str(&mut buf, &s.class_name);
        }
        NativeImporterPayload::PrefabAsset(p) => {
            buf.push(IMPORTER_KIND_PREFAB_ASSET);
            push_str(&mut buf, &p.root_name);
            buf.extend_from_slice(&p.child_count.to_le_bytes());
            buf.push(u8::from(p.is_variant));
            push_str(&mut buf, &p.base_prefab_path);
            push_str_list(&mut buf, &p.root_components);
        }
        NativeImporterPayload::SceneAsset(s) => {
            buf.push(IMPORTER_KIND_SCENE_ASSET);
            buf.push(u8::from(s.in_build_settings));
            buf.extend_from_slice(&s.build_index.to_le_bytes());
        }
    }
    buf
}

// ── Binary UBI1 Decoder ────────────────────────────────────────────────────────────────────────

struct Reader<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> Reader<'a> {
    fn new(bytes: &'a [u8]) -> Self {
        Self { bytes, pos: 0 }
    }

    fn take(&mut self, n: usize) -> Result<&'a [u8]> {
        let end = self
            .pos
            .checked_add(n)
            .ok_or_else(|| anyhow::anyhow!("UBI1 stream overflow"))?;
        if end > self.bytes.len() {
            bail!(
                "UBI1 unexpected EOF (need {n} at {}, len {})",
                self.pos,
                self.bytes.len()
            );
        }
        let s = &self.bytes[self.pos..end];
        self.pos = end;
        Ok(s)
    }

    fn u8(&mut self) -> Result<u8> {
        Ok(self.take(1)?[0])
    }

    fn i32(&mut self) -> Result<i32> {
        Ok(i32::from_le_bytes(self.take(4)?.try_into().unwrap()))
    }

    fn u32(&mut self) -> Result<u32> {
        Ok(u32::from_le_bytes(self.take(4)?.try_into().unwrap()))
    }

    fn u64(&mut self) -> Result<u64> {
        Ok(u64::from_le_bytes(self.take(8)?.try_into().unwrap()))
    }

    fn f32(&mut self) -> Result<f32> {
        Ok(f32::from_le_bytes(self.take(4)?.try_into().unwrap()))
    }

    fn str(&mut self) -> Result<String> {
        let len = self.u32()? as usize;
        let bytes = self.take(len)?;
        Ok(std::str::from_utf8(bytes)?.to_string())
    }

    fn str_list(&mut self) -> Result<Vec<String>> {
        let count = self.u32()? as usize;
        if count > 4096 {
            bail!("UBI1 string list count {count} exceeds bound");
        }
        let mut out = Vec::with_capacity(count.min(64));
        for _ in 0..count {
            out.push(self.str()?);
        }
        Ok(out)
    }
}

pub fn decode_ubi1(bytes: &[u8]) -> Result<NativeImporterData> {
    let mut r = Reader::new(bytes);
    let magic = r.u32()?;
    if magic != MAGIC_IMPORTER {
        bail!("invalid UBI1 magic: 0x{magic:08x}");
    }
    let _action = r.u8()?;
    let asset_path = r.str()?;
    let importer_type = r.str()?;
    let guid = r.str()?;
    let main_asset_instance_id = r.i32()?;
    let kind = r.u8()?;

    let payload = match kind {
        IMPORTER_KIND_GENERIC => NativeImporterPayload::Generic,
        IMPORTER_KIND_TEXTURE => {
            let texture_type = r.i32()?;
            let texture_shape = r.i32()?;
            let flags = r.u8()?;
            let alpha_source = r.i32()?;
            let npot_scale = r.i32()?;
            let wrap_mode_u = r.i32()?;
            let wrap_mode_v = r.i32()?;
            let wrap_mode_w = r.i32()?;
            let filter_mode = r.i32()?;
            let aniso_level = r.i32()?;
            let mip_map_bias = r.f32()?;
            let heightmap_scale = r.f32()?;
            let sprite_import_mode = r.i32()?;
            let sprite_pixels_per_unit = r.f32()?;
            let sprite_mesh_type = r.i32()?;
            let sprite_extrude = r.u32()?;
            let sprite_pivot = [r.f32()?, r.f32()?];
            let sprite_border = [r.f32()?, r.f32()?, r.f32()?, r.f32()?];
            let source_width = r.u32()?;
            let source_height = r.u32()?;
            let plat_count = r.u32()? as usize;
            if plat_count > 64 {
                bail!("UBI1 texture platform count {plat_count} exceeds bound");
            }
            let mut platforms = Vec::with_capacity(plat_count);
            for _ in 0..plat_count {
                platforms.push(TexturePlatformOverride {
                    platform_name: r.str()?,
                    overridden: r.u8()? != 0,
                    max_texture_size: r.i32()?,
                    resize_algorithm: r.i32()?,
                    format: r.i32()?,
                    texture_compression: r.i32()?,
                    compression_quality: r.i32()?,
                    crunched_compression: r.u8()? != 0,
                });
            }
            NativeImporterPayload::Texture(TextureImporterData {
                texture_type,
                texture_shape,
                srgb_texture: (flags & (1 << 0)) != 0,
                alpha_is_transparency: (flags & (1 << 1)) != 0,
                is_readable: (flags & (1 << 2)) != 0,
                mipmap_enabled: (flags & (1 << 3)) != 0,
                streaming_mipmaps: (flags & (1 << 4)) != 0,
                convert_to_normalmap: (flags & (1 << 5)) != 0,
                flip_green_channel: (flags & (1 << 6)) != 0,
                sprite_generate_fallback_physics_shape: (flags & (1 << 7)) != 0,
                alpha_source,
                npot_scale,
                wrap_mode_u,
                wrap_mode_v,
                wrap_mode_w,
                filter_mode,
                aniso_level,
                mip_map_bias,
                heightmap_scale,
                sprite_import_mode,
                sprite_pixels_per_unit,
                sprite_mesh_type,
                sprite_extrude,
                sprite_pivot,
                sprite_border,
                source_width,
                source_height,
                platforms,
            })
        }
        IMPORTER_KIND_MODEL => {
            let global_scale = r.f32()?;
            let flags = r.u32()?;
            let mesh_compression = r.i32()?;
            let index_format = r.i32()?;
            let import_normals = r.i32()?;
            let import_tangents = r.i32()?;
            let normal_smoothing_angle = r.f32()?;
            let animation_type = r.i32()?;
            let avatar_setup = r.i32()?;
            let skin_weights = r.i32()?;
            let max_bones_per_vertex = r.i32()?;
            let animation_compression = r.i32()?;
            let clip_count = r.u32()? as usize;
            if clip_count > 1024 {
                bail!("UBI1 model clip count {clip_count} exceeds bound");
            }
            let mut clips = Vec::with_capacity(clip_count.min(32));
            for _ in 0..clip_count {
                clips.push(ModelClipSummary {
                    name: r.str()?,
                    first_frame: r.f32()?,
                    last_frame: r.f32()?,
                    loop_time: r.u8()? != 0,
                });
            }
            let material_import_mode = r.i32()?;
            let material_location = r.i32()?;
            let material_name = r.i32()?;
            let material_search = r.i32()?;
            let embedded_materials = r.str_list()?;
            let extract_folder = r.str()?;
            NativeImporterPayload::Model(ModelImporterData {
                global_scale,
                use_file_scale: (flags & (1 << 0)) != 0,
                use_file_units: (flags & (1 << 1)) != 0,
                bake_axis_conversion: (flags & (1 << 2)) != 0,
                import_blend_shapes: (flags & (1 << 3)) != 0,
                import_visibility: (flags & (1 << 4)) != 0,
                import_cameras: (flags & (1 << 5)) != 0,
                import_lights: (flags & (1 << 6)) != 0,
                is_readable: (flags & (1 << 7)) != 0,
                add_collider: (flags & (1 << 8)) != 0,
                weld_vertices: (flags & (1 << 9)) != 0,
                keep_quads: (flags & (1 << 10)) != 0,
                swap_uv_channels: (flags & (1 << 11)) != 0,
                generate_secondary_uv: (flags & (1 << 12)) != 0,
                import_animation: (flags & (1 << 13)) != 0,
                import_constraints: (flags & (1 << 14)) != 0,
                resample_curves: (flags & (1 << 15)) != 0,
                optimize_game_objects: (flags & (1 << 16)) != 0,
                mesh_compression,
                index_format,
                import_normals,
                import_tangents,
                normal_smoothing_angle,
                animation_type,
                avatar_setup,
                skin_weights,
                max_bones_per_vertex,
                animation_compression,
                clips,
                material_import_mode,
                material_location,
                material_name,
                material_search,
                embedded_materials,
                extract_folder,
            })
        }
        IMPORTER_KIND_AUDIO => {
            let flags = r.u8()?;
            let duration_secs = r.f32()?;
            let channels = r.i32()?;
            let frequency = r.i32()?;
            let total_samples = r.i32()?;
            let plat_count = r.u32()? as usize;
            if plat_count > 64 {
                bail!("UBI1 audio platform count {plat_count} exceeds bound");
            }
            let mut platforms = Vec::with_capacity(plat_count);
            for _ in 0..plat_count {
                platforms.push(AudioPlatformOverride {
                    platform_name: r.str()?,
                    overridden: r.u8()? != 0,
                    load_type: r.i32()?,
                    preload_audio_data: r.u8()? != 0,
                    compression_format: r.i32()?,
                    quality: r.f32()?,
                    sample_rate_setting: r.i32()?,
                    sample_rate_override: r.u32()?,
                });
            }
            NativeImporterPayload::Audio(AudioImporterData {
                force_to_mono: (flags & (1 << 0)) != 0,
                normalize: (flags & (1 << 1)) != 0,
                load_in_background: (flags & (1 << 2)) != 0,
                ambisonic: (flags & (1 << 3)) != 0,
                duration_secs,
                channels,
                frequency,
                total_samples,
                platforms,
            })
        }
        IMPORTER_KIND_MATERIAL => {
            let shader_name = r.str()?;
            let custom_shader_gui = r.str()?;
            let render_queue = r.i32()?;
            let raw_render_queue = r.i32()?;
            let shader_render_queue = r.i32()?;
            let flags = r.u8()?;
            let global_illumination_flags = r.i32()?;
            let keywords = r.str_list()?;
            let prop_count = r.u32()? as usize;
            if prop_count > 2048 {
                bail!("UBI1 material property count {prop_count} exceeds bound");
            }
            let mut properties = Vec::with_capacity(prop_count.min(64));
            for _ in 0..prop_count {
                let name = r.str()?;
                let display_name = r.str()?;
                let prop_type = r.u8()?;
                let pflags = r.u32()?;
                let range_min = r.f32()?;
                let range_max = r.f32()?;
                let attributes = r.str_list()?;
                let value = match prop_type {
                    0 => MaterialShaderPropValue::Color([r.f32()?, r.f32()?, r.f32()?, r.f32()?]),
                    1 => MaterialShaderPropValue::Vector([r.f32()?, r.f32()?, r.f32()?, r.f32()?]),
                    2 => MaterialShaderPropValue::Float(r.f32()?),
                    3 => MaterialShaderPropValue::Range(r.f32()?),
                    4 => MaterialShaderPropValue::Texture {
                        asset_path: r.str()?,
                        name: r.str()?,
                        instance_id: r.i32()?,
                        scale: [r.f32()?, r.f32()?],
                        offset: [r.f32()?, r.f32()?],
                    },
                    5 => MaterialShaderPropValue::Int(r.i32()?),
                    other => bail!("unknown UBI1 material property type {other}"),
                };
                properties.push(MaterialShaderProp {
                    name,
                    display_name,
                    prop_type,
                    flags: pflags,
                    range_min,
                    range_max,
                    attributes,
                    value,
                });
            }
            NativeImporterPayload::Material(MaterialAssetData {
                shader_name,
                custom_shader_gui,
                render_queue,
                raw_render_queue,
                shader_render_queue,
                enable_instancing: (flags & (1 << 0)) != 0,
                double_sided_gi: (flags & (1 << 1)) != 0,
                has_custom_shader_gui: (flags & (1 << 2)) != 0,
                global_illumination_flags,
                keywords,
                properties,
            })
        }
        IMPORTER_KIND_ASMDEF => {
            let name = r.str()?;
            let root_namespace = r.str()?;
            let references = r.str_list()?;
            let include_platforms = r.str_list()?;
            let exclude_platforms = r.str_list()?;
            let flags = r.u8()?;
            let define_constraints = r.str_list()?;
            let precompiled_references = r.str_list()?;
            NativeImporterPayload::Asmdef(AsmdefData {
                name,
                root_namespace,
                references,
                include_platforms,
                exclude_platforms,
                allow_unsafe_code: (flags & (1 << 0)) != 0,
                override_references: (flags & (1 << 1)) != 0,
                auto_referenced: (flags & (1 << 2)) != 0,
                no_engine_references: (flags & (1 << 3)) != 0,
                define_constraints,
                precompiled_references,
            })
        }
        IMPORTER_KIND_SCRIPT_TEXT => {
            let extension = r.str()?;
            let text_preview = r.str()?;
            let total_lines = r.u32()?;
            let file_size_bytes = r.u64()?;
            let truncated = r.u8()? != 0;
            let is_script = r.u8()? != 0;
            let class_name = r.str()?;
            NativeImporterPayload::ScriptText(ScriptTextData {
                extension,
                text_preview,
                total_lines,
                file_size_bytes,
                truncated,
                is_script,
                class_name,
            })
        }
        IMPORTER_KIND_PREFAB_ASSET => {
            let root_name = r.str()?;
            let child_count = r.u32()?;
            let is_variant = r.u8()? != 0;
            let base_prefab_path = r.str()?;
            let root_components = r.str_list()?;
            NativeImporterPayload::PrefabAsset(PrefabAssetData {
                root_name,
                child_count,
                is_variant,
                base_prefab_path,
                root_components,
            })
        }
        IMPORTER_KIND_SCENE_ASSET => {
            let in_build_settings = r.u8()? != 0;
            let build_index = r.i32()?;
            NativeImporterPayload::SceneAsset(SceneAssetData {
                in_build_settings,
                build_index,
            })
        }
        other => bail!("unknown UBI1 importer kind {other}"),
    };

    Ok(NativeImporterData {
        asset_path,
        importer_type,
        guid,
        main_asset_instance_id,
        payload,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ubi1_round_trip_all_importer_kinds_and_platform_overrides() {
        let samples = vec![
            NativeImporterData {
                asset_path: "Assets/Tex/Hero.png".into(),
                importer_type: "UnityEditor.TextureImporter".into(),
                guid: "aaa111".into(),
                main_asset_instance_id: 101,
                payload: NativeImporterPayload::Texture(TextureImporterData {
                    texture_type: 8, // Sprite
                    texture_shape: 1,
                    srgb_texture: true,
                    alpha_is_transparency: true,
                    is_readable: true,
                    mipmap_enabled: false,
                    streaming_mipmaps: false,
                    convert_to_normalmap: false,
                    flip_green_channel: true,
                    sprite_generate_fallback_physics_shape: true,
                    alpha_source: 1,
                    npot_scale: 0,
                    wrap_mode_u: 1,
                    wrap_mode_v: 1,
                    wrap_mode_w: 1,
                    filter_mode: 1,
                    aniso_level: 4,
                    mip_map_bias: -0.5,
                    heightmap_scale: 0.25,
                    sprite_import_mode: 1,
                    sprite_pixels_per_unit: 64.0,
                    sprite_mesh_type: 1,
                    sprite_extrude: 2,
                    sprite_pivot: [0.5, 0.25],
                    sprite_border: [4.0, 4.0, 8.0, 8.0],
                    source_width: 512,
                    source_height: 256,
                    platforms: vec![
                        TexturePlatformOverride {
                            platform_name: "DefaultTexturePlatform".into(),
                            overridden: false,
                            max_texture_size: 2048,
                            resize_algorithm: 0,
                            format: -1,
                            texture_compression: 1,
                            compression_quality: 50,
                            crunched_compression: false,
                        },
                        TexturePlatformOverride {
                            platform_name: "Android".into(),
                            overridden: true,
                            max_texture_size: 1024,
                            resize_algorithm: 1,
                            format: 48,
                            texture_compression: 2,
                            compression_quality: 80,
                            crunched_compression: true,
                        },
                    ],
                }),
            },
            NativeImporterData {
                asset_path: "Assets/Models/Tree.fbx".into(),
                importer_type: "UnityEditor.ModelImporter".into(),
                guid: "bbb222".into(),
                main_asset_instance_id: 102,
                payload: NativeImporterPayload::Model(ModelImporterData {
                    global_scale: 1.5,
                    use_file_scale: true,
                    use_file_units: false,
                    bake_axis_conversion: true,
                    import_blend_shapes: true,
                    import_visibility: true,
                    import_cameras: false,
                    import_lights: false,
                    is_readable: true,
                    add_collider: true,
                    weld_vertices: true,
                    keep_quads: false,
                    swap_uv_channels: false,
                    generate_secondary_uv: true,
                    mesh_compression: 2,
                    index_format: 1,
                    import_normals: 1,
                    import_tangents: 3,
                    normal_smoothing_angle: 45.0,
                    animation_type: 2,
                    avatar_setup: 1,
                    skin_weights: 1,
                    max_bones_per_vertex: 4,
                    optimize_game_objects: true,
                    import_animation: true,
                    import_constraints: false,
                    resample_curves: true,
                    animation_compression: 3,
                    clips: vec![ModelClipSummary {
                        name: "Idle".into(),
                        first_frame: 0.0,
                        last_frame: 60.0,
                        loop_time: true,
                    }],
                    material_import_mode: 2,
                    material_location: 1,
                    material_name: 1,
                    material_search: 1,
                    embedded_materials: vec!["Bark".into(), "Leaves".into()],
                    extract_folder: "Assets/Models/Materials".into(),
                }),
            },
            NativeImporterData {
                asset_path: "Assets/Audio/Theme.ogg".into(),
                importer_type: "UnityEditor.AudioImporter".into(),
                guid: "ccc333".into(),
                main_asset_instance_id: 103,
                payload: NativeImporterPayload::Audio(AudioImporterData {
                    force_to_mono: true,
                    normalize: false,
                    load_in_background: true,
                    ambisonic: false,
                    duration_secs: 4.25,
                    channels: 2,
                    frequency: 44100,
                    total_samples: 187425,
                    platforms: vec![
                        AudioPlatformOverride {
                            platform_name: "Default".into(),
                            overridden: false,
                            load_type: 1,
                            preload_audio_data: true,
                            compression_format: 1,
                            quality: 0.75,
                            sample_rate_setting: 0,
                            sample_rate_override: 44100,
                        },
                        AudioPlatformOverride {
                            platform_name: "iOS".into(),
                            overridden: true,
                            load_type: 2,
                            preload_audio_data: false,
                            compression_format: 2,
                            quality: 0.5,
                            sample_rate_setting: 2,
                            sample_rate_override: 22050,
                        },
                    ],
                }),
            },
            NativeImporterData {
                asset_path: "Assets/Mats/Metal.mat".into(),
                importer_type: "UnityEditor.NativeFormatImporter".into(),
                guid: "ddd444".into(),
                main_asset_instance_id: 104,
                payload: NativeImporterPayload::Material(MaterialAssetData {
                    shader_name: "Standard".into(),
                    custom_shader_gui: "StandardShaderGUI".into(),
                    render_queue: 2000,
                    raw_render_queue: -1,
                    shader_render_queue: 2000,
                    enable_instancing: true,
                    double_sided_gi: true,
                    has_custom_shader_gui: true,
                    global_illumination_flags: 4,
                    keywords: vec!["_EMISSION".into(), "_NORMALMAP".into()],
                    properties: vec![
                        MaterialShaderProp {
                            name: "_Color".into(),
                            display_name: "Albedo".into(),
                            prop_type: 0,
                            flags: 0,
                            range_min: 0.0,
                            range_max: 0.0,
                            attributes: vec![],
                            value: MaterialShaderPropValue::Color([1.0, 0.5, 0.25, 1.0]),
                        },
                        MaterialShaderProp {
                            name: "_Glossiness".into(),
                            display_name: "Smoothness".into(),
                            prop_type: 3,
                            flags: 0,
                            range_min: 0.0,
                            range_max: 1.0,
                            attributes: vec![],
                            value: MaterialShaderPropValue::Range(0.7),
                        },
                        MaterialShaderProp {
                            name: "_MainTex".into(),
                            display_name: "Main Texture".into(),
                            prop_type: 4,
                            flags: 0,
                            range_min: 0.0,
                            range_max: 0.0,
                            attributes: vec![],
                            value: MaterialShaderPropValue::Texture {
                                asset_path: "Assets/Tex/Hero.png".into(),
                                name: "Hero".into(),
                                instance_id: 101,
                                scale: [2.0, 2.0],
                                offset: [0.1, -0.2],
                            },
                        },
                    ],
                }),
            },
            NativeImporterData {
                asset_path: "Assets/Scripts/Game.asmdef".into(),
                importer_type: "UnityEditorInternal.AssemblyDefinitionImporter".into(),
                guid: "eee555".into(),
                main_asset_instance_id: 105,
                payload: NativeImporterPayload::Asmdef(AsmdefData {
                    name: "Game.Runtime".into(),
                    root_namespace: "MyGame".into(),
                    references: vec!["Unity.TextMeshPro".into()],
                    include_platforms: vec!["Editor".into()],
                    exclude_platforms: vec![],
                    allow_unsafe_code: true,
                    override_references: false,
                    auto_referenced: true,
                    no_engine_references: false,
                    define_constraints: vec!["UNITY_6000_0_OR_NEWER".into()],
                    precompiled_references: vec![],
                }),
            },
            NativeImporterData {
                asset_path: "Assets/Scripts/Player.cs".into(),
                importer_type: "UnityEditor.MonoImporter".into(),
                guid: "fff666".into(),
                main_asset_instance_id: 106,
                payload: NativeImporterPayload::ScriptText(ScriptTextData {
                    extension: ".cs".into(),
                    text_preview: "public class Player {}".into(),
                    total_lines: 1,
                    file_size_bytes: 22,
                    truncated: false,
                    is_script: true,
                    class_name: "Player".into(),
                }),
            },
            NativeImporterData {
                asset_path: "Assets/Prefabs/Hero.prefab".into(),
                importer_type: "UnityEditor.PrefabImporter".into(),
                guid: "111777".into(),
                main_asset_instance_id: 107,
                payload: NativeImporterPayload::PrefabAsset(PrefabAssetData {
                    root_name: "Hero".into(),
                    child_count: 3,
                    is_variant: true,
                    base_prefab_path: "Assets/Prefabs/BaseHero.prefab".into(),
                    root_components: vec!["Transform".into(), "MeshRenderer".into()],
                }),
            },
            NativeImporterData {
                asset_path: "Assets/Scenes/Main.unity".into(),
                importer_type: "UnityEditor.DefaultImporter".into(),
                guid: "222888".into(),
                main_asset_instance_id: 108,
                payload: NativeImporterPayload::SceneAsset(SceneAssetData {
                    in_build_settings: true,
                    build_index: 0,
                }),
            },
        ];

        for sample in samples {
            let bytes = encode_ubi1(&sample, ImporterApplyAction::Apply);
            let decoded = decode_ubi1(&bytes).expect("decode_ubi1 round-trip");
            assert_eq!(decoded, sample);
        }

        // Corrupt magic and truncated payload rejected cleanly.
        assert!(decode_ubi1(&[0, 1, 2, 3]).is_err());
        assert!(decode_ubi1(&MAGIC_IMPORTER.to_le_bytes()).is_err());
    }
}
