//! `baked-gi-bake`: Unbound's bake of a scene's baked lightmaps for the renderers, meshes and
//! lights the managed side sends: the layout of the lightmaps (unbound_gi::baked::atlas) and,
//! of each lightmap, its texels (unbound_gi::baked::gbuffer), their direct light
//! (unbound_gi::baked::direct) and, with the renderers' materials, their indirect light
//! (unbound_gi::baked::indirect). The lightmaps themselves are not made yet; the texels and their
//! light are written out only where `UNBOUND_BAKED_GI_BUFFERS` names a folder
//! (tests/projects/bakedbuffers).
use anyhow::{Context, Result, ensure};
use base64::Engine;
use serde_json::{Value as Json, json};
use std::borrow::Cow;
use std::path::Path;
use unbound_gi::baked::composite;
use unbound_gi::baked::direct::{self, MixedMode, Receiver};
use unbound_gi::baked::directional;
use unbound_gi::baked::grid::{Bounds, Grid};
use unbound_gi::baked::images;
use unbound_gi::baked::indirect::{self, Material, Surface, Texture, World};
use unbound_gi::baked::light::{Cookie, Kind, Light, Mode};
use unbound_gi::baked::light_probes;
use unbound_gi::baked::probes;
use unbound_gi::baked::sampling::{self, Samples};
use unbound_gi::baked::seams::{self, EdgePair};
use unbound_gi::baked::shadowmask;
use unbound_gi::baked::sky::{IMPORTANCE_DIRECTIONS, Importance, Sky};
use unbound_gi::baked::trace::{Lod, Scene, Viewer};
use unbound_gi::baked::{atlas, gbuffer, levels};

/// The folder the texel buffers of each bake go to, when set: `<folder>/<scene GUID>/`.
pub const BUFFERS_VARIABLE: &str = "UNBOUND_BAKED_GI_BUFFERS";

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BakeRequest {
    max_size: i32,
    padding: i32,
    resolution: f32,
    fixed_size: bool,
    /// The scene's GUID as text.
    scene: String,
    meshes: Vec<MeshData>,
    renderers: Vec<Renderer>,
    /// The scene's lights that take part in the bake (mixed and baked ones).
    #[serde(default)]
    lights: Vec<LightData>,
    /// The Lighting Mode of mixed lights: 0 Baked Indirect, 1 Subtractive, 2 Shadowmask.
    #[serde(default)]
    mixed_mode: u8,
    /// Only the layout is asked for (the sizes of the renderers' material images come with it).
    #[serde(default)]
    layout_only: bool,
    /// The bake's lightmaps are asked for, as the files the Editor writes beside the scene
    /// (Lightmap-N_comp_light.exr), in the reply's `images`.
    #[serde(default)]
    lightmap_images: bool,
    /// The project stitches the shadowmask's seams (EditorSettings.shadowmaskStitching).
    #[serde(default)]
    shadowmask_stitching: bool,
    /// The Lighting Settings' Directional Mode is Directional: the bake keeps where its light
    /// comes from.
    #[serde(default)]
    directional: bool,
    /// The Lighting Settings' Direct Samples (what a texel's direction of direct light is
    /// weighed over).
    #[serde(default = "default_direct_samples")]
    direct_samples: u32,
    /// The Lighting Settings' Light Probe Sample Multiplier: a light probe's samples per
    /// texel's sample.
    #[serde(default = "default_probe_sample_multiplier")]
    probe_sample_multiplier: f32,
    /// What the indirect light is baked with; without it only the direct light is.
    #[serde(default)]
    indirect: Option<IndirectData>,
    /// The scene's light probe groups.
    #[serde(default)]
    probes: Vec<ProbeGroupData>,
    /// What becomes of the lightmaps' light under the Lighting Settings' filtering (the
    /// managed side asks only for what is measured); without it they are unfiltered.
    #[serde(default)]
    filtering: Option<FilteringData>,
    /// The Lighting Settings' Indirect Intensity (the lightmaps' and the light probes' indirect
    /// light multiplied by it).
    #[serde(default = "default_indirect_scale")]
    indirect_scale: f32,
    /// The Lighting Settings' ambient occlusion, where it is on.
    #[serde(default)]
    ambient_occlusion: Option<AmbientOcclusionData>,
}

/// The Indirect Intensity of a new Lighting Settings asset.
fn default_indirect_scale() -> f32 {
    1.0
}

/// The ambient occlusion: the indirect and the direct light's exponents, whether to extract
/// ambient occlusion into its own texture (`Lightmap-N_ao.exr`), and how the ambient occlusion
/// target is denoised and filtered (read where the lightmaps are filtered).
#[derive(serde::Deserialize, Clone, Copy)]
#[serde(rename_all = "camelCase")]
struct AmbientOcclusionData {
    indirect_exponent: f32,
    direct_exponent: f32,
    #[serde(default)]
    extract: bool,
    #[serde(default)]
    filtering: Option<PartFilteringData>,
}

/// What becomes of the direct light and of the indirect and sky's light.
#[derive(serde::Deserialize, Clone, Copy, Default)]
#[serde(rename_all = "camelCase")]
struct FilteringData {
    #[serde(default)]
    direct: PartFilteringData,
    #[serde(default)]
    indirect: PartFilteringData,
}

/// One part's: `{"denoise": true, "filter": {"gaussian": 1}}`; each left out: not done.
#[derive(serde::Deserialize, Clone, Copy, Default)]
#[serde(rename_all = "camelCase")]
struct PartFilteringData {
    /// Denoised by Open Image Denoise.
    #[serde(default)]
    denoise: bool,
    #[serde(default)]
    filter: Option<PartFilterData>,
}

/// A filter: `{"gaussian": radius}` or `{"aTrous": position sigma}`, in texels.
#[derive(serde::Deserialize, Clone, Copy)]
#[serde(rename_all = "camelCase")]
enum PartFilterData {
    Gaussian(f32),
    ATrous(f32),
}

impl PartFilteringData {
    fn part(self) -> composite::PartFiltering {
        composite::PartFiltering {
            denoise: self.denoise,
            filter: self.filter.map(|filter| match filter {
                PartFilterData::Gaussian(radius) => composite::PartFilter::Gaussian(radius),
                PartFilterData::ATrous(spread) => composite::PartFilter::ATrous(spread),
            }),
        }
    }
}

/// A light probe group: its file ID in the scene and its probes' points in world space, three
/// numbers each.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProbeGroupData {
    file_id: i64,
    points: Vec<f32>,
    /// Its Remove Ringing (on by default, as a new group has it).
    #[serde(default = "removes_ringing")]
    dering: bool,
}

/// The light probes' points as the bake has them, group by group: the groups with probes in
/// their objects' order in the scene file (their file IDs'), each group's points in its order,
/// where the bake puts them (tests/projects/bakedbuffers `Probes*`).
fn probe_points(groups: &[ProbeGroupData]) -> Vec<Vec<[f32; 3]>> {
    probe_groups(groups)
        .iter()
        .map(|g| {
            g.points
                .chunks_exact(3)
                .map(|c| probes::snap([c[0], c[1], c[2]]))
                .collect()
        })
        .collect()
}

fn removes_ringing() -> bool {
    true
}

/// The light probe groups with probes, in their objects' order in the scene file.
fn probe_groups(groups: &[ProbeGroupData]) -> Vec<&ProbeGroupData> {
    let mut groups: Vec<&ProbeGroupData> = groups.iter().filter(|g| g.points.len() >= 3).collect();
    groups.sort_by_key(|g| g.file_id);
    groups
}

/// How far a light probe's paths start off the surfaces they meet (what the bake asks of its
/// probes; tests/projects/bakedbuffers `Probes*`).
const PROBE_PUSHOFF: f32 = 0.0001;

/// A light probe's samples for a texel's count asked for: the Light Probe Sample Multiplier
/// times the count a texel takes before its supersampling (tests/projects/bakedbuffers
/// `Probes*` with 4, `SoftProbesMore` with 8: the bake inputs' counts; a multiplier that is not
/// a whole number is said by the managed side, its rounding not measured).
fn probe_samples(asked: u32, multiplier: f32) -> u32 {
    ((multiplier * sampling::sample_count(asked, 1) as f32).round() as u32).max(1)
}

/// The settings and materials of the bake's indirect light.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct IndirectData {
    /// Indirect Samples, Max Bounces and Min Bounces of the Lighting Settings.
    samples: u32,
    max_bounces: u32,
    min_bounces: u32,
    /// The blue noise data of the Unity installation (`Resources/GI/SamplingData/bluenoisedata`).
    blue_noise: String,
    /// Each renderer's material images, in the renderers' order.
    materials: Vec<MaterialData>,
    /// The sky, if the bake takes light from it.
    #[serde(default)]
    environment: Option<EnvironmentData>,
    /// The Lighting Settings' ambient occlusion Max Distance (its buffer is made whether the
    /// ambient occlusion is on or not).
    #[serde(default = "default_ao_max_distance")]
    ao_max_distance: f32,
}

/// The ambient occlusion's Max Distance of a new Lighting Settings asset.
fn default_ao_max_distance() -> f32 {
    1.0
}

/// Binary data field in a bake or light-transport request: either a byte range into the sidecar
/// binary blob passed over FFI (`{ "offset": ..., "len": ... }`) or a legacy Base64 string.
#[derive(serde::Deserialize)]
#[serde(untagged)]
pub(crate) enum BlobField {
    Slice { offset: usize, len: usize },
    Base64(String),
}

impl BlobField {
    pub(crate) fn resolve<'a>(&self, blob: &'a [u8], what: &str) -> Result<Cow<'a, [u8]>> {
        match self {
            Self::Slice { offset, len } => {
                let end = offset
                    .checked_add(*len)
                    .with_context(|| format!("{what}: blob slice overflow ({offset} + {len})"))?;
                let slice = blob.get(*offset..end).with_context(|| {
                    format!(
                        "{what}: blob slice {offset}..{end} out of range (blob len {})",
                        blob.len()
                    )
                })?;
                Ok(Cow::Borrowed(slice))
            }
            Self::Base64(text) => {
                let bytes = base64::engine::general_purpose::STANDARD
                    .decode(text)
                    .with_context(|| what.to_string())?;
                Ok(Cow::Owned(bytes))
            }
        }
    }
}

/// The sky of the bake: Environment Samples, whether directions are picked where it is bright
/// (the Lighting Settings' environment importance sampling), and its six faces (+x, -x, +y,
/// -y, +z, -z) of `side` texels a side, three 32-bit floats a texel, rows from the top of a
/// face as a cube map has it (binary blob slice or legacy base64).
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct EnvironmentData {
    pub(crate) samples: u32,
    pub(crate) importance_sampling: bool,
    pub(crate) side: usize,
    pub(crate) faces: BlobField,
}

impl EnvironmentData {
    #[allow(dead_code)]
    pub(crate) fn sky(&self) -> Result<Sky> {
        self.sky_with_blob(&[])
    }

    pub(crate) fn sky_with_blob(&self, blob: &[u8]) -> Result<Sky> {
        let bytes = self.faces.resolve(blob, "the sky's faces")?;
        let texels = self.side.checked_mul(self.side).context("the sky's side")?;
        ensure!(
            self.side > 0 && Some(bytes.len()) == texels.checked_mul(6 * 12),
            "a sky of 6 faces of {} texels a side has {} bytes",
            self.side,
            bytes.len()
        );
        let mut values = bytes
            .chunks_exact(4)
            .map(|b| f32::from_le_bytes([b[0], b[1], b[2], b[3]]));
        let faces: [Texture; 6] = std::array::from_fn(|_| Texture {
            width: self.side,
            height: self.side,
            texels: (0..texels)
                .map(|_| {
                    let mut next = || values.next().unwrap_or(0.0);
                    [next(), next(), next(), 1.0]
                })
                .collect(),
        });
        let importance = self
            .importance_sampling
            .then(|| Importance::of(&faces, IMPORTANCE_DIRECTIONS));
        Ok(Sky { faces, importance })
    }
}

/// A renderer's albedo and emission over its lightmap UVs' bounds, drawn by its materials' meta
/// passes at the size the layout gave, and each submesh's Double Sided Global Illumination.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct MaterialData {
    pub(crate) albedo: ImageData,
    pub(crate) emissive: ImageData,
    #[serde(default)]
    pub(crate) double_sided: Vec<bool>,
}

/// An image: rows from the bottom (the first row is the lowest lightmap coordinate), binary blob
/// slice or legacy base64. Albedo is four bytes a texel (sRGB levels and coverage), emission four
/// 32-bit floats.
#[derive(serde::Deserialize)]
pub(crate) struct ImageData {
    pub(crate) width: usize,
    pub(crate) height: usize,
    pub(crate) data: BlobField,
}

impl ImageData {
    fn bytes<'a>(
        &self,
        what: &str,
        renderer: &str,
        texel: usize,
        blob: &'a [u8],
    ) -> Result<Cow<'a, [u8]>> {
        let bytes = self
            .data
            .resolve(blob, &format!("'{renderer}': its {what} image"))?;
        ensure!(
            self.width > 0 && self.height > 0 && bytes.len() == self.width * self.height * texel,
            "'{renderer}': its {what} image of {} x {} has {} bytes",
            self.width,
            self.height,
            bytes.len()
        );
        Ok(bytes)
    }

    /// The image as the bake reads it; one texel where all its texels are the same.
    fn texture(&self, texels: Vec<[f32; 4]>) -> Texture {
        if texels
            .iter()
            .all(|t| t.map(f32::to_bits) == texels[0].map(f32::to_bits))
        {
            Texture::uniform(texels[0])
        } else {
            Texture {
                width: self.width,
                height: self.height,
                texels,
            }
        }
    }

    /// An albedo image: each level's linear value ([`levels::albedo`]), and 1 or 0 for a texel
    /// that is drawn or not.
    #[allow(dead_code)]
    pub(crate) fn albedo(&self, renderer: &str) -> Result<Texture> {
        self.albedo_with_blob(renderer, &[])
    }

    pub(crate) fn albedo_with_blob(&self, renderer: &str, blob: &[u8]) -> Result<Texture> {
        let bytes = self.bytes("albedo", renderer, 4, blob)?;
        Ok(self.texture(
            bytes
                .chunks_exact(4)
                .map(|t| {
                    [
                        levels::albedo(t[0]),
                        levels::albedo(t[1]),
                        levels::albedo(t[2]),
                        t[3] as f32 / 255.0,
                    ]
                })
                .collect(),
        ))
    }

    #[allow(dead_code)]
    pub(crate) fn emissive(&self, renderer: &str) -> Result<Texture> {
        self.emissive_with_blob(renderer, &[])
    }

    pub(crate) fn emissive_with_blob(&self, renderer: &str, blob: &[u8]) -> Result<Texture> {
        let bytes = self.bytes("emission", renderer, 16, blob)?;
        Ok(self.texture(
            bytes
                .chunks_exact(16)
                .map(|t| {
                    std::array::from_fn(|k| {
                        f32::from_le_bytes([t[4 * k], t[4 * k + 1], t[4 * k + 2], t[4 * k + 3]])
                    })
                })
                .collect(),
        ))
    }
}

/// A light of the bake.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct LightData {
    /// Its name, for the written description.
    pub(crate) name: String,
    /// Its file ID in the scene.
    pub(crate) file_id: i64,
    /// 0 directional, 1 point, 2 spot.
    pub(crate) kind: u8,
    /// 1 mixed, 2 baked.
    pub(crate) mode: u8,
    /// Its colour times its intensity, linear, and the same times its Indirect Multiplier.
    pub(crate) color: [f32; 3],
    pub(crate) indirect_color: [f32; 3],
    pub(crate) position: [f32; 3],
    /// Its rotation (x, y, z, w).
    pub(crate) rotation: [f32; 4],
    pub(crate) range: f32,
    /// Spot Angle, in degrees.
    pub(crate) spot_angle: f32,
    /// Inner Spot Angle, in degrees (for AnalyticAndInnerAngle).
    #[serde(default)]
    pub(crate) inner_spot_angle: f32,
    /// Distance falloff: 0 legacy LUT, 1 URP InverseSquared.
    #[serde(default)]
    pub(crate) falloff: u8,
    /// Spot angular falloff: 0 legacy LUT, 1 AnalyticAndInnerAngle.
    #[serde(default)]
    pub(crate) angular_falloff: u8,
    pub(crate) casts_shadows: bool,
    /// Its Baked Shadow Radius (point, spot) or Angle in radians (directional) where its
    /// shadows are soft, else 0.
    #[serde(default)]
    pub(crate) shadow_size: f32,
    /// An area light's width and height (a disc's radius first).
    #[serde(default)]
    pub(crate) size: [f32; 2],
    /// Its cookie, where the bake applies one.
    #[serde(default)]
    pub(crate) cookie: Option<CookieData>,
}

/// A light's cookie: its alpha, one byte a texel, rows from the bottom, slice after slice (a
/// cube cookie's six faces), binary blob slice or legacy base64.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct CookieData {
    width: usize,
    height: usize,
    slices: usize,
    repeat: bool,
    alpha: BlobField,
    /// A directional light's Cookie Size.
    #[serde(default)]
    size: f32,
}

impl LightData {
    pub(crate) fn light(&self) -> Result<Light> {
        self.light_with_blob(&[])
    }

    pub(crate) fn light_with_blob(&self, blob: &[u8]) -> Result<Light> {
        let [x, y, z, w] = self.rotation;
        Ok(Light {
            kind: match self.kind {
                0 => Kind::Directional,
                1 => Kind::Point,
                2 => Kind::Spot,
                3 => Kind::Rectangle,
                4 => Kind::Disc,
                other => anyhow::bail!("'{}': a light of kind {other}", self.name),
            },
            mode: match self.mode {
                1 => Mode::Mixed,
                2 => Mode::Baked,
                other => anyhow::bail!("'{}': a light of mode {other}", self.name),
            },
            color: self.color,
            indirect_color: self.indirect_color,
            position: self.position,
            // Its rotation's forward axis.
            forward: [
                2.0 * (x * z + w * y),
                2.0 * (y * z - w * x),
                1.0 - 2.0 * (x * x + y * y),
            ],
            // And its right axis.
            right: [
                1.0 - 2.0 * (y * y + z * z),
                2.0 * (x * y + w * z),
                2.0 * (x * z - w * y),
            ],
            range: self.range,
            cone_angle: self.spot_angle.to_radians(),
            inner_cone_angle: self.inner_spot_angle.to_radians(),
            falloff: match self.falloff {
                0 => unbound_gi::baked::light::Falloff::Legacy,
                1 => unbound_gi::baked::light::Falloff::InverseSquared,
                other => anyhow::bail!("'{}': a light of falloff {other}", self.name),
            },
            angular_falloff: match self.angular_falloff {
                0 => unbound_gi::baked::light::AngularFalloff::Lut,
                1 => unbound_gi::baked::light::AngularFalloff::AnalyticAndInnerAngle,
                other => anyhow::bail!("'{}': a light of angular falloff {other}", self.name),
            },
            casts_shadows: self.casts_shadows,
            shadow_size: self.shadow_size,
            // And its up axis.
            up: [
                2.0 * (x * y - w * z),
                1.0 - 2.0 * (x * x + z * z),
                2.0 * (y * z + w * x),
            ],
            size: self.size,
            cookie: self
                .cookie
                .as_ref()
                .map(|c| -> Result<std::sync::Arc<Cookie>> {
                    let alpha = c
                        .alpha
                        .resolve(blob, &format!("'{}': its cookie", self.name))?
                        .into_owned();
                    anyhow::ensure!(
                        c.width > 0
                            && c.height > 0
                            && alpha.len() == c.width * c.height * c.slices.max(1),
                        "'{}': a cookie of {}x{}x{} with {} texels",
                        self.name,
                        c.width,
                        c.height,
                        c.slices,
                        alpha.len()
                    );
                    anyhow::ensure!(
                        (self.kind == 1) == (c.slices == 6) && (self.kind == 1 || c.slices == 1),
                        "'{}': a light of kind {} with a cookie of {} slices",
                        self.name,
                        self.kind,
                        c.slices
                    );
                    Ok(std::sync::Arc::new(Cookie {
                        width: c.width,
                        height: c.height,
                        slices: c.slices,
                        repeat: c.repeat,
                        alpha,
                        size: c.size,
                    }))
                })
                .transpose()?,
        })
    }
}

/// A mesh of the bake. Its arrays are little-endian values (binary blob slices or legacy base64),
/// so that every float arrives as it is (also one that is not a number).
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct MeshData {
    /// Local positions, three floats each.
    pub(crate) positions: BlobField,
    /// Three floats each; empty for a mesh without normals.
    pub(crate) normals: BlobField,
    /// Two floats each; empty for a mesh without that channel.
    pub(crate) uv: BlobField,
    pub(crate) uv2: BlobField,
    /// The triangles of each submesh, three 32-bit indices each.
    pub(crate) submeshes: Vec<BlobField>,
}

/// A renderer of the bake: its mesh, where it is and its lightmapping settings.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct Renderer {
    /// Its name, for messages.
    name: String,
    /// Its file ID in the scene.
    file_id: i64,
    /// Which of the request's meshes.
    mesh: usize,
    /// Column-major.
    local_to_world: [f32; 16],
    /// Per submesh whether the renderer has a material for it (a submesh past the list has
    /// none). Without the list every submesh has one.
    #[serde(default)]
    has_material: Option<Vec<bool>>,
    scale_in_lightmap: f32,
    /// The most detailed LOD level it is in, if it is in an active, enabled LOD Group.
    lod_level: Option<u32>,
    /// The active, enabled LOD Group it belongs to (an identifier shared by the renderers of
    /// that group) and the 8-bit mask of LOD levels (bits 0..8) that list it.
    #[serde(default)]
    lod_group: Option<u32>,
    #[serde(default)]
    lod_mask: u8,
    /// It contributes to global illumination but is lit by light probes.
    #[serde(default)]
    probe_lit: bool,
    /// Cast Shadows is not Off, and Receive Shadows.
    #[serde(default = "yes")]
    casts_shadows: bool,
    #[serde(default = "yes")]
    receives_shadows: bool,
    /// Stitch Seams (MeshRenderer.stitchLightmapSeams).
    #[serde(default)]
    stitch_seams: bool,
    parameters: Parameters,
}

impl Renderer {
    /// Whether rays meet the submesh: one without a material is not there for them, for a
    /// shadow, a bounce or the sky (matches the Unity 6000.0.71f1 Editor,
    /// tests/projects/bakedbuffers `Spare`).
    fn stops_rays(&self, submesh: usize) -> bool {
        match &self.has_material {
            Some(has) => has.get(submesh).copied().unwrap_or(false),
            None => true,
        }
    }

    fn lod(&self) -> Lod {
        match self.lod_group {
            Some(group) if group < u32::MAX => {
                let mask = if self.lod_mask != 0 {
                    self.lod_mask
                } else {
                    self.lod_level
                        .filter(|&level| level < 8)
                        .map_or(0, |level| 1u8 << level)
                };
                if mask != 0 {
                    Lod { group, mask }
                } else {
                    Lod::NONE
                }
            }
            _ => Lod::NONE,
        }
    }

    fn effective_lod_level(&self) -> Option<u32> {
        self.lod_level
            .or_else(|| (self.lod_mask != 0).then(|| self.lod_mask.trailing_zeros()))
    }
}

fn yes() -> bool {
    true
}

/// Direct Samples of a new Lighting Settings asset.
fn default_direct_samples() -> u32 {
    32
}

/// Light Probe Sample Multiplier of a new Lighting Settings asset.
fn default_probe_sample_multiplier() -> f32 {
    4.0
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct Parameters {
    back_face_tolerance: f32,
    anti_aliasing_samples: i32,
    pushoff: f32,
    baked_lightmap_tag: i32,
    max_lightmap_count: i32,
}

/// A GUID's text as Unity keeps it: four 32-bit words of eight hex digits each, the lowest
/// digit first.
fn guid_words(text: &str) -> Result<[u32; 4]> {
    ensure!(
        text.len() == 32,
        "a scene GUID of {} characters",
        text.len()
    );
    let mut words = [0u32; 4];
    for (k, c) in text.chars().enumerate() {
        let digit = c
            .to_digit(16)
            .with_context(|| format!("a scene GUID '{text}'"))?;
        words[k / 8] |= digit << (4 * (k % 8));
    }
    Ok(words)
}

/// Values of `N` four-byte numbers each from raw little-endian bytes.
pub(crate) fn values_from_bytes<T: Copy, const N: usize>(
    bytes: &[u8],
    what: &str,
    read: fn([u8; 4]) -> T,
) -> Result<Vec<[T; N]>> {
    ensure!(
        bytes.len() % (4 * N) == 0,
        "a mesh's {what} of {} bytes",
        bytes.len()
    );
    Ok(bytes
        .chunks_exact(4 * N)
        .map(|c| {
            std::array::from_fn(|k| read([c[4 * k], c[4 * k + 1], c[4 * k + 2], c[4 * k + 3]]))
        })
        .collect())
}

/// Values of `N` four-byte numbers each from a [`BlobField`].
pub(crate) fn values_from_blob<T: Copy, const N: usize>(
    field: &BlobField,
    blob: &[u8],
    what: &str,
    read: fn([u8; 4]) -> T,
) -> Result<Vec<[T; N]>> {
    let bytes = field.resolve(blob, &format!("a mesh's {what}"))?;
    values_from_bytes(&bytes, what, read)
}

/// Values of `N` four-byte numbers each from base64.
#[cfg(test)]
pub(crate) fn values<T: Copy, const N: usize>(
    text: &str,
    what: &str,
    read: fn([u8; 4]) -> T,
) -> Result<Vec<[T; N]>> {
    let bytes = base64::engine::general_purpose::STANDARD
        .decode(text)
        .with_context(|| format!("a mesh's {what}"))?;
    values_from_bytes(&bytes, what, read)
}

/// A mesh as sent.
pub(crate) struct SourceMesh {
    pub(crate) positions: Vec<[f32; 3]>,
    pub(crate) normals: Vec<[f32; 3]>,
    pub(crate) uv: Vec<[f32; 2]>,
    pub(crate) uv2: Vec<[f32; 2]>,
    pub(crate) submeshes: Vec<Vec<[u32; 3]>>,
}

impl SourceMesh {
    #[allow(dead_code)]
    pub(crate) fn read(data: &MeshData) -> Result<SourceMesh> {
        Self::read_with_blob(data, &[])
    }

    pub(crate) fn read_with_blob(data: &MeshData, blob: &[u8]) -> Result<SourceMesh> {
        Ok(SourceMesh {
            positions: values_from_blob(&data.positions, blob, "positions", f32::from_le_bytes)?,
            normals: values_from_blob(&data.normals, blob, "normals", f32::from_le_bytes)?,
            uv: values_from_blob(&data.uv, blob, "UVs", f32::from_le_bytes)?,
            uv2: values_from_blob(&data.uv2, blob, "lightmap UVs", f32::from_le_bytes)?,
            submeshes: data
                .submeshes
                .iter()
                .map(|s| values_from_blob(s, blob, "triangles", u32::from_le_bytes))
                .collect::<Result<_>>()?,
        })
    }

    /// The UVs its lightmap takes: its lightmap UVs where it has them, else its UVs.
    pub(crate) fn lightmap_uvs(&self) -> &[[f32; 2]] {
        if self.uv2.len() == self.positions.len() {
            &self.uv2
        } else {
            &self.uv
        }
    }

    /// The Editor leaves a mesh without normals out of the bake (tests/projects/bakedbuffers
    /// `Bare`).
    pub(crate) fn has_normals(&self) -> bool {
        self.normals.len() == self.positions.len()
    }
}

/// The files of a bake's texel buffers in `folder`: `buffers.json` (each lightmap's size,
/// samples per texel side and renderers, by their number in the bake), and per lightmap
/// `occupancy<N>.u8` (how many of each texel's samples have a surface: none or all of them),
/// `chartIndex<N>.i32` (each texel's chart), `normal<N>.f32` (per sample the world normal and
/// the sample's number, or [`gbuffer::EMPTY`] without a surface), `irradianceDirect<N>.f32`
/// (per texel the direct light's red, green and blue and 1, zeros for an unused texel) and,
/// where the indirect light is baked, `irradianceIndirect<N>.f32` (the same of the indirect
/// light), `irradianceEnvironment<N>.f32` (the same of the sky's light straight on the texel)
/// and `validity<N>.f32` (per texel the part of its rays that met a back face); `lightmap<N>.f32`
/// (the lightmap the bake makes of them, [`composite::composite`]: per texel red, green, blue
/// and 1 where it holds light); and of a bake
/// with a sky `sky.f32` and, where directions are picked by its brightness, `skyDirections.f32`.
struct BakeImages {
    images: Vec<Vec<u8>>,
    directions: Vec<Vec<u8>>,
    shadowmasks: Vec<Vec<u8>>,
    ao_textures: Vec<Vec<u8>>,
}

struct Buffers<'a> {
    /// Where the texel buffers go; none when only the lightmaps' images are asked for.
    folder: Option<&'a Path>,
    lightmaps: Vec<Json>,
    /// The lightmaps' images (raw EXR bytes), when asked for, and their directions' and
    /// shadowmasks' (raw PNG bytes) and extracted ambient occlusion (raw EXR bytes) where the bake
    /// makes them.
    images: Option<Vec<Vec<u8>>>,
    directions: Vec<Vec<u8>>,
    shadowmasks: Vec<Vec<u8>>,
    ao_textures: Vec<Vec<u8>>,
}

impl<'a> Buffers<'a> {
    const DESCRIPTION: &'static str = "buffers.json";
    /// The sky's faces (+x, -x, +y, -y, +z, -z; three floats a texel, rows from a face's top).
    const SKY: &'static str = "sky.f32";
    /// The directions picked by the sky's brightness: three floats each, then their light.
    const SKY_DIRECTIONS: &'static str = "skyDirections.f32";
    /// The light probes' direct and indirect light (per probe nine coefficients of three
    /// floats) and per probe the part of its paths that met a back face first.
    const PROBES: [&'static str; 3] = [
        "probesDirect.f32",
        "probesIndirect.f32",
        "probesValidity.f32",
    ];
    const PER_LIGHTMAP: [(&'static str, &'static str); 12] = [
        ("occupancy", ".u8"),
        ("chartIndex", ".i32"),
        ("normal", ".f32"),
        ("irradianceDirect", ".f32"),
        ("irradianceIndirect", ".f32"),
        ("irradianceEnvironment", ".f32"),
        ("validity", ".f32"),
        ("ambientOcclusion", ".f32"),
        ("directionalityDirect", ".f32"),
        ("directionalityIndirect", ".f32"),
        ("shadowmask", ".f32"),
        ("lightmap", ".f32"),
    ];

    /// Starts a bake's buffers in the folder, without those an earlier bake left there.
    fn start(folder: Option<&'a Path>, images: bool) -> Result<Buffers<'a>> {
        let images = images.then(Vec::new);
        let Some(folder) = folder else {
            return Ok(Buffers {
                folder: None,
                lightmaps: Vec::new(),
                images,
                directions: Vec::new(),
                shadowmasks: Vec::new(),
                ao_textures: Vec::new(),
            });
        };
        std::fs::create_dir_all(folder)
            .with_context(|| format!("creating {}", folder.display()))?;
        for entry in
            std::fs::read_dir(folder).with_context(|| format!("reading {}", folder.display()))?
        {
            let entry = entry?;
            let name = entry.file_name();
            let name = name.to_string_lossy();
            let ours = name == Self::DESCRIPTION
                || name == Self::SKY
                || name == Self::SKY_DIRECTIONS
                || Self::PROBES.contains(&name.as_ref())
                || Self::PER_LIGHTMAP.iter().any(|(prefix, suffix)| {
                    name.strip_prefix(prefix)
                        .and_then(|rest| rest.strip_suffix(suffix))
                        .is_some_and(|number| {
                            !number.is_empty() && number.bytes().all(|b| b.is_ascii_digit())
                        })
                });
            if ours {
                std::fs::remove_file(entry.path())
                    .with_context(|| format!("removing {}", entry.path().display()))?;
            }
        }
        Ok(Buffers {
            folder: Some(folder),
            lightmaps: Vec::new(),
            images,
            directions: Vec::new(),
            shadowmasks: Vec::new(),
            ao_textures: Vec::new(),
        })
    }

    fn write(&self, name: String, bytes: Vec<u8>) -> Result<()> {
        let Some(folder) = self.folder else {
            return Ok(());
        };
        let path = folder.join(name);
        std::fs::write(&path, bytes).with_context(|| format!("writing {}", path.display()))
    }

    /// The next lightmap: its texels, its renderers by their number in the bake, its texels'
    /// direct light and, where it is baked, their indirect light.
    fn lightmap(
        &mut self,
        g: &gbuffer::GBuffer,
        members: &[usize],
        renderers: &[&Renderer],
        lit: &direct::Direct,
        bounced: Option<&indirect::Indirect>,
        directional: bool,
        backface_tolerance: f32,
        padding: u32,
        stitched: &[(&[EdgePair], [f32; 4])],
        shadowmask: Option<bool>,
        filtering: Option<FilteringData>,
        indirect_scale: f32,
        ambient_occlusion: Option<AmbientOcclusionData>,
    ) -> Result<()> {
        self.lightmap_with_denoiser(
            g,
            members,
            renderers,
            lit,
            bounced,
            directional,
            backface_tolerance,
            padding,
            stitched,
            shadowmask,
            filtering,
            indirect_scale,
            ambient_occlusion,
            unbound_project::denoiser::library,
        )
    }

    fn lightmap_with_denoiser(
        &mut self,
        g: &gbuffer::GBuffer,
        members: &[usize],
        renderers: &[&Renderer],
        lit: &direct::Direct,
        bounced: Option<&indirect::Indirect>,
        directional: bool,
        backface_tolerance: f32,
        padding: u32,
        stitched: &[(&[EdgePair], [f32; 4])],
        shadowmask: Option<bool>,
        filtering: Option<FilteringData>,
        indirect_scale: f32,
        ambient_occlusion: Option<AmbientOcclusionData>,
        load_denoiser: impl FnOnce() -> Result<std::path::PathBuf>,
    ) -> Result<()> {
        let index = self.lightmaps.len();
        self.write(format!("occupancy{index}.u8"), g.occupancy.clone())?;
        self.write(
            format!("chartIndex{index}.i32"),
            g.charts.iter().flat_map(|c| c.to_le_bytes()).collect(),
        )?;
        let matrices: Vec<[[f32; 3]; 3]> = members
            .iter()
            .map(|&k| direct::normal_matrix(&renderers[k].local_to_world))
            .collect();
        let normals: Vec<[f32; 4]> = g
            .normals
            .iter()
            .zip(&g.positions)
            .map(|(n, p)| {
                let local = [n[0], n[1], n[2]];
                let world = if p[3] < 0.0 {
                    local
                } else {
                    direct::world_normal(&matrices[p[3] as usize], local)
                };
                [world[0], world[1], world[2], n[3]]
            })
            .collect();
        self.write(
            format!("normal{index}.f32"),
            normals
                .iter()
                .flatten()
                .flat_map(|v| v.to_le_bytes())
                .collect(),
        )?;
        self.write(
            format!("irradianceDirect{index}.f32"),
            lit.irradiance
                .iter()
                .flatten()
                .flat_map(|v| v.to_le_bytes())
                .collect(),
        )?;
        // Where the light comes from, in a directional bake; elsewhere the value of no light.
        let texels = g.width * g.height;
        let toward = |values: Option<&[[f32; 4]]>| -> Vec<u8> {
            match values.filter(|_| directional) {
                Some(values) => values
                    .iter()
                    .flatten()
                    .flat_map(|v| v.to_le_bytes())
                    .collect(),
                None => std::iter::repeat_n(directional::NONE, texels)
                    .flatten()
                    .flat_map(|v| v.to_le_bytes())
                    .collect(),
            }
        };
        self.write(
            format!("shadowmask{index}.f32"),
            lit.shadowmask
                .iter()
                .flatten()
                .flat_map(|v| v.to_le_bytes())
                .collect(),
        )?;
        self.write(
            format!("directionalityDirect{index}.f32"),
            toward(Some(&lit.directionality)),
        )?;
        self.write(
            format!("directionalityIndirect{index}.f32"),
            toward(bounced.map(|b| b.directionality.as_slice())),
        )?;
        if let Some(bounced) = bounced {
            self.write(
                format!("irradianceIndirect{index}.f32"),
                bounced
                    .irradiance
                    .iter()
                    .flatten()
                    .flat_map(|v| v.to_le_bytes())
                    .collect(),
            )?;
            self.write(
                format!("irradianceEnvironment{index}.f32"),
                bounced
                    .environment
                    .iter()
                    .flatten()
                    .flat_map(|v| v.to_le_bytes())
                    .collect(),
            )?;
            self.write(
                format!("validity{index}.f32"),
                bounced
                    .validity
                    .iter()
                    .flat_map(|v| v.to_le_bytes())
                    .collect(),
            )?;
            self.write(
                format!("ambientOcclusion{index}.f32"),
                bounced
                    .ambient_occlusion
                    .iter()
                    .flat_map(|v| v.to_le_bytes())
                    .collect(),
            )?;
        }
        // The lightmap the bake makes of them.
        let used: Vec<bool> = g.occupancy.iter().map(|&o| o > 0).collect();
        let filtering = filtering.map(|f| composite::Filtering {
            direct: f.direct.part(),
            indirect: f.indirect.part(),
        });
        // (Ambient occlusion only where the indirect light, which holds its buffer, is baked.)
        let extract_ao = ambient_occlusion.is_some_and(|ao| ao.extract && bounced.is_some());
        let ambient_occlusion =
            ambient_occlusion
                .filter(|_| bounced.is_some())
                .map(|ao| composite::AmbientOcclusion {
                    indirect_exponent: ao.indirect_exponent,
                    direct_exponent: ao.direct_exponent,
                    with: filtering
                        .and(ao.filtering)
                        .map_or(Default::default(), PartFilteringData::part),
                });
        let denoises = filtering.is_some_and(|f| f.denoises())
            || ambient_occlusion.is_some_and(|ao| {
                ao.with.denoise
                    && (extract_ao
                        || ao.indirect_exponent > f32::EPSILON
                        || ao.direct_exponent > f32::EPSILON)
            });
        let denoiser =
            match denoises.then_some(()) {
                Some(_) => Some(load_denoiser().context(
                    "the Lighting Settings denoise the lightmaps with Open Image Denoise",
                )?),
                None => None,
            };
        let composite::Composed {
            mut lightmap,
            parts,
            occlusion,
        } = composite::composite(
            &composite::Buffers {
                width: g.width,
                height: g.height,
                used: &used,
                direct: &lit.irradiance,
                indirect: bounced.map(|b| b.irradiance.as_slice()),
                environment: bounced.map(|b| b.environment.as_slice()),
                validity: bounced.map(|b| b.validity.as_slice()),
                charts: &g.charts,
                normals: Some((&normals, g.supersampling)),
                indirect_scale,
                ambient_occlusion: bounced.map(|b| b.ambient_occlusion.as_slice()),
            },
            backface_tolerance,
            padding,
            filtering,
            ambient_occlusion,
            denoiser.as_deref(),
        )?;
        // Then the seams of the renderers that stitch them: red, green and blue, as high as
        // they go.
        for (pairs, scale_offset) in stitched {
            seams::stitch(
                &mut lightmap,
                g.width,
                g.height,
                pairs,
                *scale_offset,
                3,
                f32::MAX,
            );
        }
        if let Some(files) = &mut self.images {
            files.push(lightmap_image(g.width, g.height, &lightmap));
            let made = images::Buffers {
                width: g.width,
                height: g.height,
                used: &used,
                validity: bounced.map(|b| b.validity.as_slice()),
                direct: &lit.irradiance,
                indirect: bounced.map(|b| b.irradiance.as_slice()),
                environment: bounced.map(|b| b.environment.as_slice()),
            };
            let png = |image: &[[f32; 4]]| {
                unbound_assets::png_writer::write(
                    g.width,
                    g.height,
                    &images::to_rgba8(image, g.width, g.height),
                )
            };
            // The directions (stitched with all four values within [0, 1]) and the shadowmask
            // (red, green and blue, as high as they go, where the project stitches it).
            // Where the lightmap is filtered, so are the images, by the same processing.
            let post = composite::Post {
                width: g.width,
                height: g.height,
                charts: &g.charts,
                normals: Some((&normals, g.supersampling)),
                denoiser: denoiser.as_deref(),
            };
            if directional {
                let mut image = images::directional(
                    &made,
                    &lit.directionality,
                    bounced.map(|b| b.directionality.as_slice()),
                    backface_tolerance,
                    padding,
                    indirect_scale,
                    parts.as_ref().map(|parts| (parts, &post)),
                    occlusion.as_ref(),
                )?;
                for (pairs, scale_offset) in stitched {
                    seams::stitch(&mut image, g.width, g.height, pairs, *scale_offset, 4, 1.0);
                }
                self.directions.push(png(&image));
            }
            if let Some(stitching) = shadowmask {
                let mut image = images::shadowmask(
                    &made,
                    &lit.shadowmask,
                    backface_tolerance,
                    padding,
                    filtering.map(|f| (f.direct, &post)),
                )?;
                if stitching {
                    for (pairs, scale_offset) in stitched {
                        seams::stitch(
                            &mut image,
                            g.width,
                            g.height,
                            pairs,
                            *scale_offset,
                            3,
                            f32::MAX,
                        );
                    }
                }
                self.shadowmasks.push(png(&image));
            }
            if extract_ao && let (Some(ao_cfg), Some(bounced)) = (ambient_occlusion, bounced) {
                let mut image = images::extracted_ao_dilated(
                    &made,
                    &bounced.ambient_occlusion,
                    backface_tolerance,
                    padding,
                    filtering.map(|_| (ao_cfg.with, &post)),
                )?;
                for (pairs, scale_offset) in stitched {
                    seams::stitch(&mut image, g.width, g.height, pairs, *scale_offset, 3, 1.0);
                }
                images::finish_extracted_ao(&mut image, g.width, g.height);
                self.ao_textures
                    .push(lightmap_image(g.width, g.height, &image));
            }
        }
        self.write(
            format!("lightmap{index}.f32"),
            lightmap
                .iter()
                .flatten()
                .flat_map(|v| v.to_le_bytes())
                .collect(),
        )?;
        self.lightmaps.push(json!({
            "width": g.width, "height": g.height, "supersampling": g.supersampling, "instances": members,
        }));
        Ok(())
    }

    /// Ends the bake's buffers with their description: the lightmaps, the Lighting Mode of
    /// mixed lights, the bake's lights in its order and, where the indirect light is baked, its
    /// settings and each renderer's material images as the bake read them (where they are
    /// written); and gives the lightmaps' images.
    fn finish(
        self,
        mixed_mode: u8,
        lights: Json,
        indirect: Json,
        probes: Json,
    ) -> Result<Option<BakeImages>> {
        self.write(
            Self::DESCRIPTION.into(),
            serde_json::to_vec_pretty(&json!({
                "lightmaps": self.lightmaps, "mixedMode": mixed_mode, "lights": lights, "indirect": indirect,
                "probes": probes,
            }))?,
        )?;
        Ok(self.images.map(|images| BakeImages {
            images,
            directions: self.directions,
            shadowmasks: self.shadowmasks,
            ao_textures: self.ao_textures,
        }))
    }
}

/// What the indirect light of a bake is made with.
struct Bounce {
    samples: Samples,
    surfaces: Vec<Surface>,
    materials: Vec<Material>,
    scene: Scene,
    /// Indirect Samples, Max Bounces, Min Bounces.
    settings: (u32, u32, u32),
    /// The sky and Environment Samples.
    sky: Option<(Sky, u32)>,
    /// The ambient occlusion's Max Distance.
    ao_max_distance: f32,
}

/// An image for the buffers' description: its size and its texels' four numbers, rows from the
/// first.
fn described_image(image: &Texture) -> Json {
    json!({ "width": image.width, "height": image.height, "texels": image.texels })
}

/// The size of a renderer's material images: the whole texels of its rectangle in its
/// lightmap, at least one each way (tests/projects/bakedbuffers materials). A renderer
/// without a lightmap takes its rectangle as the layout sized it (not measured where the layout
/// shrinks rectangles to fit).
fn image_size(
    instance: &atlas::Instance,
    placement: &atlas::Placement,
    layout: &atlas::Layout,
) -> [usize; 2] {
    let rectangle = match layout.lightmaps.get(placement.lightmap as usize) {
        Some(size) if placement.lightmap != atlas::NO_LIGHTMAP => [
            instance.uv_bounds[2] * placement.scale_offset[0] * size[0] as f32,
            instance.uv_bounds[3] * placement.scale_offset[1] * size[1] as f32,
        ],
        _ => instance.rect,
    };
    // A side that is a whole number of texels but for rounding keeps them all.
    rectangle.map(|side| ((side + IMAGE_SIDE_SLACK).floor().max(1.0)) as usize)
}

/// How far below a whole number of texels a rectangle's side may be computed and still count
/// as that many (a side of 12 texels comes out of its scale and the lightmap's size as
/// 11.99999: tests/projects/bakedbuffers `Textured`, the cube).
const IMAGE_SIDE_SLACK: f32 = 1e-3;

/// The bake: each lightmap's size, each renderer's lightmap and scale and offset in the order
/// sent, with the size of its material images and what brings its lightmap UVs to their 0..1
/// (`null` for a renderer the bake leaves out, with `invalidNormals` set: one whose mesh
/// has no normals), and `order`, the bake's renderers by their place in the request in the
/// order the Editor numbers them ([`atlas::object_key`]; renderers of prefab instances are not
/// measured and take their own file ID).
pub fn bake_request(request: BakeRequest) -> Result<Json> {
    bake(
        request,
        std::env::var_os(BUFFERS_VARIABLE).as_deref().map(Path::new),
    )
}

pub fn bake_request_binary(request: BakeRequest, blob: &[u8]) -> Result<(Json, Vec<u8>)> {
    bake_with_blob(
        request,
        std::env::var_os(BUFFERS_VARIABLE).as_deref().map(Path::new),
        blob,
        true,
    )
}

fn bake(request: BakeRequest, buffers: Option<&Path>) -> Result<Json> {
    let (json, _) = bake_with_blob(request, buffers, &[], false)?;
    Ok(json)
}

fn bake_with_blob(
    request: BakeRequest,
    buffers: Option<&Path>,
    blob: &[u8],
    binary_out: bool,
) -> Result<(Json, Vec<u8>)> {
    let settings = atlas::Settings {
        max_size: request.max_size,
        padding: request.padding,
        resolution: request.resolution,
        fixed_size: request.fixed_size,
    };
    let scene = guid_words(&request.scene)?;
    let meshes = request
        .meshes
        .iter()
        .map(|m| SourceMesh::read_with_blob(m, blob))
        .collect::<Result<Vec<_>>>()?;
    for r in &request.renderers {
        ensure!(
            r.mesh < meshes.len(),
            "'{}': mesh {} of {}",
            r.name,
            r.mesh,
            meshes.len()
        );
    }
    // The renderers of the bake, by their place in the request, in the bake's order.
    let mut taken: Vec<usize> = (0..request.renderers.len())
        .filter(|&i| meshes[request.renderers[i].mesh].has_normals())
        .collect();
    taken.sort_by_key(|&i| atlas::object_key(request.renderers[i].file_id, 0));
    let parameters = |r: &Renderer| atlas::Parameters {
        back_face_tolerance: r.parameters.back_face_tolerance,
        supersampling: atlas::Parameters::supersampling_of(r.parameters.anti_aliasing_samples),
        pushoff: r.parameters.pushoff,
        baked_lightmap_tag: r.parameters.baked_lightmap_tag,
        max_lightmap_count: r.parameters.max_lightmap_count,
    };
    let instances = taken
        .iter()
        .map(|&i| -> Result<atlas::Instance> {
            let r = &request.renderers[i];
            let mesh = &meshes[r.mesh];
            let triangles: Vec<[u32; 3]> = mesh.submeshes.iter().flatten().copied().collect();
            let area = atlas::surface_area(&mesh.positions, &triangles, &r.local_to_world);
            // What the Editor makes of such a mesh is not measured.
            ensure!(
                mesh.lightmap_uvs().iter().flatten().all(|v| v.is_finite()),
                "'{}': a lightmap UV of its mesh is infinite or not a number, which the bake does not support",
                r.name
            );
            let uv_bounds = atlas::uv_bounds(mesh.lightmap_uvs());
            ensure!(
                uv_bounds[2] > 0.0 && uv_bounds[3] > 0.0,
                "'{}': its lightmap UVs span no area (a mesh without UVs, or all of one value), which the layout does not support",
                r.name
            );
            let m = &r.local_to_world;
            Ok(atlas::Instance {
                probe_lit: r.probe_lit,
                scene,
                parameters: parameters(r),
                rect: atlas::rectangle(
                    r.scale_in_lightmap,
                    settings.resolution,
                    r.effective_lod_level(),
                    area,
                    uv_bounds,
                    settings.max_size,
                ),
                uv_bounds,
                morton: atlas::morton([m[12], m[13], m[14]]),
            })
        })
        .collect::<Result<Vec<_>>>()?;
    let layout = atlas::layout(&settings, &instances)?;
    if let Some(data) = &request.indirect {
        ensure!(
            data.materials.len() == request.renderers.len(),
            "{} material images for {} renderers",
            data.materials.len(),
            request.renderers.len()
        );
    }

    let mut images = None;
    let mut light_outputs = Json::Null;
    // The light probes as the lighting data keeps them (where the indirect light is baked).
    let mut light_probes = Json::Null;
    if !request.layout_only && (buffers.is_some() || request.lightmap_images) {
        // Each lightmap's renderers in the bake's order, their meshes made ready once. The
        // indirect light's rays meet every renderer of the bake, with or without a lightmap.
        let mut ready: Vec<Option<gbuffer::Mesh>> = meshes.iter().map(|_| None).collect();
        for (&i, placement) in taken.iter().zip(&layout.placements) {
            let r = &request.renderers[i];
            let wanted = placement.lightmap != atlas::NO_LIGHTMAP || request.indirect.is_some();
            if wanted && ready[r.mesh].is_none() {
                let mesh = &meshes[r.mesh];
                let made = gbuffer::Mesh::new(
                    mesh.positions.clone(),
                    &mesh.normals,
                    &mesh.uv,
                    &mesh.uv2,
                    mesh.submeshes.clone(),
                )
                .map_err(|e| anyhow::anyhow!("'{}': its mesh cannot be baked: {e}", r.name))?;
                ready[r.mesh] = Some(made);
            }
        }
        // The bake's lights in its order (as its renderers: by their file IDs' hashes), and
        // what stops their light: every renderer of the bake that casts shadows.
        let mut lights: Vec<&LightData> = request.lights.iter().collect();
        lights.sort_by_key(|l| atlas::object_key(l.file_id, 0));
        let mut baked_lights = lights
            .iter()
            .map(|l| l.light_with_blob(blob))
            .collect::<Result<Vec<Light>>>()?;
        let mixed = match request.mixed_mode {
            0 => MixedMode::IndirectOnly,
            1 => MixedMode::Subtractive,
            2 => MixedMode::Shadowmask,
            other => anyhow::bail!("a Lighting Mode of {other}"),
        };
        // The mixed lights' shadowmask channels; in the Shadowmask Lighting Mode a mixed light
        // left without one is baked instead.
        let channels = shadowmask::assign(&mut baked_lights, mixed == MixedMode::Shadowmask);
        // What the bake did with each light, as its lighting data keeps it (Light.bakingOutput),
        // by the lights' file IDs (tests/projects/bakedbuffers lightingData.json): mixed or
        // baked as baked, its shadowmask channel, its place in the bake's order, and the
        // Lighting Mode (a mixed light without shadows: Baked Indirect, seen in Shadowmask).
        let mut outputs: Vec<(i64, Json)> = lights
            .iter()
            .zip(&baked_lights)
            .zip(&channels)
            .enumerate()
            .map(|(index, ((data, light), channel))| {
                let mixed = light.mode == Mode::Mixed;
                let unshadowed = mixed && !light.casts_shadows;
                let mode = if unshadowed { 0 } else { request.mixed_mode };
                // (Seen in the Shadowmask and Baked Indirect Lighting Modes: bakedbuffers Masks,
                // MasksIndirect, MasksBright; not in Subtractive.)
                let measured = !unshadowed || request.mixed_mode != 1;
                (data.file_id, json!({
                    "fileId": data.file_id, "bakeType": if mixed { 1 } else { 2 }, "mixedMode": mode,
                    "channel": channel.map_or(-1, |c| c as i32), "probeIndex": index,
                    "measured": measured,
                }))
            })
            .collect();
        outputs.sort_by_key(|(id, _)| *id);
        light_outputs = Json::Array(outputs.into_iter().map(|(_, o)| o).collect());
        let baked: Vec<&Renderer> = taken.iter().map(|&i| &request.renderers[i]).collect();
        // The seams of each mesh a renderer stitches, found once per mesh in its own space.
        let mut seams_of: std::collections::HashMap<usize, Vec<EdgePair>> = Default::default();
        let stitches = |r: &Renderer| r.stitch_seams && r.scale_in_lightmap > 0.0 && !r.probe_lit;
        for r in baked.iter().filter(|r| stitches(r)) {
            seams_of.entry(r.mesh).or_insert_with(|| {
                let mesh = &meshes[r.mesh];
                seams::edge_pairs(
                    &mesh.positions,
                    &mesh.normals,
                    mesh.lightmap_uvs(),
                    mesh.submeshes.iter().flatten().copied(),
                )
            });
        }
        let groups = probe_points(&request.probes);
        let points = groups.concat();
        // Which lights a surface of the scene or a probe takes at a bounce: the light grid over
        // the box around the bake's renderers and probes.
        let around = Bounds::around(
            baked
                .iter()
                .flat_map(|r| {
                    let (mesh, m) = (&meshes[r.mesh], r.local_to_world);
                    mesh.positions.iter().map(move |&p| direct::point(&m, p))
                })
                .chain(points.iter().copied()),
        )
        .unwrap_or(Bounds {
            min: [0.0; 3],
            max: [0.0; 3],
        });
        let grid = Grid::new(&baked_lights, around);
        let viewer_of = |r: &Renderer| Viewer::from_lod(r.lod());
        let scene = Scene::with_lods(baked.iter().filter(|r| r.casts_shadows).flat_map(|r| {
            let (mesh, m) = (&meshes[r.mesh], r.local_to_world);
            let lod = r.lod();
            let world = move |v: u32| direct::point(&m, mesh.positions[v as usize]);
            let count = mesh.positions.len() as u32;
            mesh.submeshes
                .iter()
                .enumerate()
                .filter(|(submesh, _)| r.stops_rays(*submesh))
                .flat_map(|(_, triangles)| triangles)
                .filter(move |t| t.iter().all(|&v| v < count))
                .map(move |t| (t.map(world), lod))
        }));
        // What the indirect light's paths run through: every triangle of the bake's renderers,
        // with its renderer's material images and LOD Group membership.
        let bounce = request
            .indirect
            .as_ref()
            .map(|data| -> Result<Bounce> {
                let blue_noise = std::fs::read(&data.blue_noise).with_context(|| {
                    format!(
                        "reading the blue noise data {} of the Unity installation",
                        data.blue_noise
                    )
                })?;
                let samples = Samples::new(&blue_noise).map_err(|size| {
                    anyhow::anyhow!(
                        "the blue noise data {} has {} bytes",
                        data.blue_noise,
                        size.0
                    )
                })?;
                let mut surfaces = Vec::new();
                let mut surface_lods = Vec::new();
                let mut materials = Vec::new();
                for (&i, r) in taken.iter().zip(&baked) {
                    let mesh = ready[r.mesh].as_ref().expect("made above");
                    let images = &data.materials[i];
                    let m = &r.local_to_world;
                    let lod = r.lod();
                    let rows = direct::normal_matrix(m);
                    let determinant = m[0] * (m[5] * m[10] - m[6] * m[9])
                        - m[4] * (m[1] * m[10] - m[2] * m[9])
                        + m[8] * (m[1] * m[6] - m[2] * m[5]);
                    for (submesh, triangles) in mesh.submeshes.iter().enumerate() {
                        if !r.stops_rays(submesh) {
                            continue;
                        }
                        let double_sided =
                            images.double_sided.get(submesh).copied().unwrap_or(false);
                        surfaces.extend(triangles.iter().map(|t| Surface {
                            material: materials.len() as u32,
                            mirrored: determinant < 0.0,
                            double_sided,
                            corners: t.map(|v| direct::point(m, mesh.positions[v as usize])),
                            normals:
                                t.map(|v| direct::world_normal(&rows, mesh.normals[v as usize])),
                            uvs: t.map(|v| mesh.uvs[v as usize]),
                        }));
                        surface_lods.extend(std::iter::repeat_n(lod, triangles.len()));
                    }
                    materials.push(Material {
                        albedo: images.albedo.albedo_with_blob(&r.name, blob)?,
                        emissive: images.emissive.emissive_with_blob(&r.name, blob)?,
                    });
                }
                let scene = Scene::with_lods(
                    surfaces
                        .iter()
                        .zip(&surface_lods)
                        .map(|(s, &lod)| (s.corners, lod)),
                );
                Ok(Bounce {
                    samples,
                    surfaces,
                    materials,
                    scene,
                    settings: (data.samples, data.max_bounces, data.min_bounces),
                    sky: data
                        .environment
                        .as_ref()
                        .map(|e| e.sky_with_blob(blob).map(|sky| (sky, e.samples)))
                        .transpose()?,
                    ao_max_distance: data.ao_max_distance,
                })
            })
            .transpose()?;
        // Soft shadows and area lights, of lightmaps and light probes, are sampled with the
        // sequences the indirect light brings.
        anyhow::ensure!(
            bounce.is_some()
                || (layout.lightmaps.is_empty() && points.is_empty())
                || !baked_lights.iter().any(probes::is_sampled),
            "soft baked shadows and area lights are sampled with the bake's blue noise, which comes with the request for its indirect light (none here)"
        );
        // One lightmap at a time: its texels are written and let go before the next.
        let folder = buffers.map(|f| f.join(&request.scene));
        let mut written = Buffers::start(folder.as_deref(), request.lightmap_images)?;
        for (index, size) in layout.lightmaps.iter().enumerate() {
            let members: Vec<usize> = (0..taken.len())
                .filter(|&k| layout.placements[k].lightmap == index as u32)
                .collect();
            let placed: Vec<gbuffer::Instance> = members
                .iter()
                .enumerate()
                .map(|(place, &k)| gbuffer::Instance {
                    mesh: ready[baked[k].mesh].as_ref().expect("made above"),
                    scale_offset: layout.placements[k].scale_offset,
                    index: place as i32,
                })
                .collect();
            let receivers: Vec<Receiver> = members
                .iter()
                .map(|&k| Receiver {
                    local_to_world: baked[k].local_to_world,
                    receives_shadows: baked[k].receives_shadows,
                    viewer: viewer_of(baked[k]),
                })
                .collect();
            // The renderers of a lightmap share their Lightmap Parameters.
            let parameters = members
                .first()
                .map_or(atlas::Parameters::DEFAULT, |&k| instances[k].parameters);
            let g = gbuffer::gbuffer(
                size[0] as usize,
                size[1] as usize,
                parameters.supersampling as usize,
                &placed,
            );
            let lit = direct::direct(
                &g,
                &receivers,
                &baked_lights,
                &channels,
                mixed,
                &scene,
                parameters.pushoff,
                request.direct_samples,
                bounce.as_ref().map(|b| &b.samples),
            );
            let bounced = bounce.as_ref().map(|b| {
                indirect::indirect(
                    &g,
                    &receivers,
                    &World {
                        scene: &b.scene,
                        casters: &scene,
                        surfaces: &b.surfaces,
                        materials: &b.materials,
                        lights: &baked_lights,
                        grid: &grid,
                        sky: b.sky.as_ref().map(|s| &s.0),
                    },
                    &b.samples,
                    indirect::Settings {
                        samples: b.settings.0,
                        max_bounces: b.settings.1,
                        min_bounces: b.settings.2,
                        pushoff: parameters.pushoff,
                        environment_samples: b.sky.as_ref().map_or(0, |s| s.1),
                        // (Made where the lightmaps take it or its buffer is written.)
                        ao_max_distance: (request.ambient_occlusion.is_some() || buffers.is_some())
                            .then_some(b.ao_max_distance),
                        ambient_occlusion: request.ambient_occlusion.is_some(),
                    },
                )
            });
            // The renderers whose seams are stitched in this lightmap, in the bake's order (the
            // Editor stitches them in parallel; where two read the same texels the result is
            // not measured).
            let stitched: Vec<(&[EdgePair], [f32; 4])> = members
                .iter()
                .filter(|&&k| stitches(baked[k]))
                .map(|&k| {
                    (
                        seams_of[&baked[k].mesh].as_slice(),
                        layout.placements[k].scale_offset,
                    )
                })
                .collect();
            written.lightmap(
                &g,
                &members,
                &baked,
                &lit,
                bounced.as_ref(),
                request.directional,
                parameters.back_face_tolerance,
                request.padding.max(0) as u32,
                &stitched,
                // (The Shadowmask Lighting Mode with a light on a shadowmask channel.)
                (mixed == MixedMode::Shadowmask && channels.iter().any(|c| c.is_some()))
                    .then_some(request.shadowmask_stitching),
                request.filtering,
                request.indirect_scale,
                request.ambient_occlusion,
            )?;
        }
        let described = bounce.as_ref().map_or(Json::Null, |b| {
            json!({
                "samples": b.settings.0, "maxBounces": b.settings.1, "minBounces": b.settings.2,
                // Each renderer's images in the bake's order, as the bake reads them.
                "materials": b.materials.iter().map(|m| json!({
                    "albedo": described_image(&m.albedo), "emissive": described_image(&m.emissive),
                })).collect::<Vec<_>>(),
                // The sky: its faces are in `sky.f32`, the directions picked by its brightness
                // and their light in `skyDirections.f32`.
                "sky": b.sky.as_ref().map(|(sky, samples)| json!({
                    "samples": samples, "side": sky.faces[0].width,
                    "directions": sky.importance.as_ref().map_or(0, |i| i.directions.len()),
                    "brightness": sky.importance.as_ref().map_or(0.0, |i| i.integral),
                })),
            })
        });
        if let Some((sky, _)) = bounce.as_ref().and_then(|b| b.sky.as_ref()) {
            written.write(
                Buffers::SKY.into(),
                sky.faces
                    .iter()
                    .flat_map(|face| face.texels.iter())
                    .flat_map(|t| [t[0], t[1], t[2]])
                    .flat_map(f32::to_le_bytes)
                    .collect(),
            )?;
            if let Some(importance) = &sky.importance {
                written.write(
                    Buffers::SKY_DIRECTIONS.into(),
                    importance
                        .directions
                        .iter()
                        .zip(&importance.weighted)
                        .flat_map(|(d, w)| [d[0], d[1], d[2], w[0], w[1], w[2]])
                        .flat_map(f32::to_le_bytes)
                        .collect(),
                )?;
            }
        }
        // The light probes: their direct light and, where the indirect light is
        // baked, the light from other surfaces and the sky.
        let mut described_probes = Json::Null;
        if !points.is_empty() {
            let flat = |coefficients: &[probes::Coefficients]| -> Vec<u8> {
                coefficients
                    .iter()
                    .flatten()
                    .flatten()
                    .flat_map(|v| v.to_le_bytes())
                    .collect()
            };
            // (Soft shadows and area lights: sampled over the probes' Direct Samples, each probe
            // by its place in its group.)
            let probe_sampling = bounce.as_ref().map(|b| {
                probes::Sampling::new(
                    &b.samples,
                    probe_samples(request.direct_samples, request.probe_sample_multiplier),
                    groups.iter().map(|g| g.len()),
                )
            });
            let lit = probes::direct(
                &points,
                &baked_lights,
                &grid,
                &scene,
                probe_sampling.as_ref(),
            );
            written.write(Buffers::PROBES[0].into(), flat(&lit))?;
            let mut counts = Json::Null;
            if let Some(b) = &bounce {
                let settings = indirect::Settings {
                    samples: probe_samples(b.settings.0, request.probe_sample_multiplier),
                    max_bounces: b.settings.1,
                    min_bounces: b.settings.2,
                    pushoff: PROBE_PUSHOFF,
                    environment_samples: probe_samples(
                        b.sky.as_ref().map_or(0, |s| s.1),
                        request.probe_sample_multiplier,
                    ),
                    ao_max_distance: None,
                    ambient_occlusion: false,
                };
                let world = World {
                    scene: &b.scene,
                    casters: &scene,
                    surfaces: &b.surfaces,
                    materials: &b.materials,
                    lights: &baked_lights,
                    grid: &grid,
                    sky: b.sky.as_ref().map(|s| &s.0),
                };
                let probed = indirect::probes(
                    groups.iter().map(Vec::as_slice),
                    &world,
                    &b.samples,
                    settings,
                );
                written.write(Buffers::PROBES[1].into(), flat(&probed.radiance))?;
                written.write(
                    Buffers::PROBES[2].into(),
                    probed
                        .validity
                        .iter()
                        .flat_map(|v| v.to_le_bytes())
                        .collect(),
                )?;
                counts = json!({ "indirect": settings.samples, "environment": settings.environment_samples });
                let occluding = light_probes::occluding_lights(&baked_lights, &channels);
                let mut seen_channels = [false; 4];
                let shared_channel = occluding.iter().any(|&(_, ch)| {
                    let i = ch as usize;
                    if i >= 4 {
                        return true;
                    }
                    let was = seen_channels[i];
                    seen_channels[i] = true;
                    was
                });
                light_probes = light_probes_data(
                    &groups,
                    &probe_groups(&request.probes),
                    &lit,
                    &probed.radiance,
                    (mixed != MixedMode::IndirectOnly).then(|| {
                        light_probes::occlusion(
                            &points,
                            &baked_lights,
                            &channels,
                            &scene,
                            probe_sampling.as_ref(),
                        )
                    }),
                    occluding.len(),
                    shared_channel,
                    request.indirect_scale,
                );
            }
            described_probes =
                json!({ "count": points.len(), "points": points, "samples": counts });
        }
        images =
            written.finish(
                request.mixed_mode,
                json!(lights
                .iter()
                .zip(&baked_lights)
                .zip(&channels)
                .map(|((data, light), channel)| json!({
                    "name": data.name,
                    "type": data.kind,
                    // As baked: a mixed light without a shadowmask channel is baked in the
                    // Shadowmask Lighting Mode.
                    "mode": match light.mode { Mode::Mixed => 1, Mode::Baked => 2 },
                    "shadowMaskChannel": channel.map_or(-1, |c| c as i32),
                    "color": light.color,
                    "indirectColor": light.indirect_color,
                    "position": light.position,
                    "orientation": data.rotation,
                    // As a bake input's lights are described (the probe's lights.json): no range
                    // and a cone of 1 for a directional light (its Cookie Size where it has a
                    // cookie: `CookieSun`), no cone for a point light.
                    "range": if light.kind == Kind::Directional { 0.0 } else { light.range },
                    "coneAngle": match light.kind {
                        Kind::Directional => light.cookie.as_ref().map_or(1.0, |c| c.size),
                        Kind::Point | Kind::Rectangle | Kind::Disc => 0.0,
                        Kind::Spot => light.cone_angle,
                    },
                    "castsShadows": light.casts_shadows,
                }))
                .collect::<Vec<_>>()),
                described,
                described_probes,
            )?;
    }

    let mut placements = vec![Json::Null; request.renderers.len()];
    for ((&i, p), instance) in taken.iter().zip(&layout.placements).zip(&instances) {
        // One with Scale In Lightmap 0 is packed like any other, without a lightmap of its own.
        let lightmap = if request.renderers[i].scale_in_lightmap > 0.0 {
            p.lightmap
        } else {
            atlas::NO_LIGHTMAP
        };
        placements[i] = json!({
            "lightmap": lightmap, "scaleOffset": p.scale_offset,
            "image": image_size(instance, p, &layout),
            "imageScaleOffset": gbuffer::uv_scale_offset(instance.uv_bounds),
        });
    }
    let mut out_blob = Vec::new();
    let (out_images, out_dirs, out_masks, out_ao) = if let Some(baked_images) = images {
        let mut pack = |items: Vec<Vec<u8>>| -> Json {
            if binary_out {
                Json::Array(
                    items
                        .into_iter()
                        .map(|bytes| {
                            let offset = out_blob.len();
                            let len = bytes.len();
                            out_blob.extend_from_slice(&bytes);
                            json!({ "offset": offset, "len": len })
                        })
                        .collect(),
                )
            } else {
                Json::Array(
                    items
                        .into_iter()
                        .map(|bytes| {
                            Json::String(base64::engine::general_purpose::STANDARD.encode(bytes))
                        })
                        .collect(),
                )
            }
        };
        (
            pack(baked_images.images),
            pack(baked_images.directions),
            pack(baked_images.shadowmasks),
            pack(baked_images.ao_textures),
        )
    } else {
        (Json::Null, Json::Null, Json::Null, Json::Null)
    };
    Ok((
        json!({
            "lightmaps": layout.lightmaps,
            "placements": placements,
            "order": taken,
            "invalidNormals": taken.len() != request.renderers.len(),
            "images": out_images,
            "directionImages": out_dirs,
            "shadowmaskImages": out_masks,
            "aoImages": out_ao,
            "lights": light_outputs,
            "lightProbes": light_probes,
        }),
        out_blob,
    ))
}

/// The light probes of a bake as its lighting data keeps them (the LightProbes object): their
/// points, each group's set (its place among them, its size and its hash), each probe's
/// coefficients (of its direct light `lit` and its indirect light `bounced`; each group's
/// Remove Ringing), the probes' occlusion entries where the Lighting Mode has them; and what
/// of it is not measured: probes within 5 cm of each other, a group without Remove Ringing,
/// more than four mixed lights or shared shadowmask channels in the occlusion.
fn light_probes_data(
    points: &[Vec<[f32; 3]>],
    groups: &[&ProbeGroupData],
    lit: &[probes::Coefficients],
    bounced: &[probes::Coefficients],
    occlusion: Option<Vec<light_probes::Occlusion>>,
    occluding: usize,
    shared_channel: bool,
    indirect_scale: f32,
) -> Json {
    let mut sets = Vec::new();
    let mut coefficients = Vec::new();
    let mut offset = 0;
    for (set, group) in points.iter().zip(groups) {
        sets.push(json!({
            "offset": offset, "size": set.len(),
            "hash": light_probes::set_hash(set),
        }));
        for p in offset..offset + set.len() {
            coefficients.extend(light_probes::coefficients(
                &lit[p],
                &bounced[p],
                indirect_scale,
                group.dering,
            ));
        }
        offset += set.len();
    }
    let all = points.concat();
    let unmeasured = if light_probes::has_duplicates(&all) {
        Some("light probes within 5 cm of each other")
    } else if groups.iter().any(|g| !g.dering) {
        Some("a Light Probe Group without Remove Ringing")
    } else if occlusion.is_some() && occluding > 4 {
        Some("the probes' occlusion of more than four mixed lights")
    } else if occlusion.is_some() && shared_channel {
        Some("the probes' occlusion of mixed lights sharing a shadowmask channel")
    } else {
        None
    };
    json!({
        "positions": all,
        "sets": sets,
        "coefficients": coefficients,
        "occlusion": occlusion.unwrap_or_default().iter().map(|o| json!({
            "lights": o.lights, "channels": o.channels, "occlusion": o.occlusion,
        })).collect::<Vec<_>>(),
        "unmeasured": unmeasured,
    })
}

/// A lightmap's image as the Editor writes it (Lightmap-N_comp_light.exr): red, green, blue and
/// alpha as 32-bit floats, ZIP-compressed, rows from the top (the lightmap's last row first).
fn lightmap_image(width: usize, height: usize, lightmap: &[[f32; 4]]) -> Vec<u8> {
    use unbound_assets::exr_writer::{Compression, Image, Samples, write};
    let plane = |c: usize| -> Vec<f32> {
        (0..height)
            .rev()
            .flat_map(|y| (0..width).map(move |x| (y, x)))
            .map(|(y, x)| lightmap[y * width + x][c])
            .collect()
    };
    let (r, g, b, a) = (plane(0), plane(1), plane(2), plane(3));
    write(
        &Image {
            width,
            height,
            channels: &[
                ("A", Samples::Float(&a)),
                ("B", Samples::Float(&b)),
                ("G", Samples::Float(&g)),
                ("R", Samples::Float(&r)),
            ],
            screen_window_width: width as f32,
        },
        Compression::Zip,
    )
}

fn build_reflection_image(request: &DefaultReflectionRequest, blob: &[u8]) -> Result<Vec<u8>> {
    let size = request.size as usize;
    let floats = faces_of_with_blob(request, blob)?;
    let mut planes = [
        vec![0u16; 6 * size * size],
        vec![0u16; 6 * size * size],
        vec![0u16; 6 * size * size],
    ];
    for face in 0..6 {
        for y in 0..size {
            for x in 0..size {
                let from = 3 * (face * size * size + y * size + x);
                let to = y * 6 * size + face * size + x;
                // (OpenEXR stores the channels by name: blue, green, red.)
                for (plane, c) in planes.iter_mut().zip([2, 1, 0]) {
                    plane[to] = half::f16::from_f32(floats[from + c]).to_bits();
                }
            }
        }
    }
    use unbound_assets::exr_writer::Samples;
    Ok(unbound_assets::exr_writer::write(
        &unbound_assets::exr_writer::Image {
            width: 6 * size,
            height: size,
            channels: &[
                ("B", Samples::Half(&planes[0])),
                ("G", Samples::Half(&planes[1])),
                ("R", Samples::Half(&planes[2])),
            ],
            screen_window_width: 1.0,
        },
        unbound_assets::exr_writer::Compression::Piz,
    ))
}

/// The image of a bake's default reflection, as the Editor writes it beside the scene
/// (ReflectionProbe-0.exr): the skybox's faces (as [`DefaultReflectionRequest`] gives them) side
/// by side, +x to -z, red, green and blue as half floats.
pub fn reflection_image(request: DefaultReflectionRequest) -> Result<Json> {
    let image = build_reflection_image(&request, &[])?;
    Ok(json!({ "image": base64::engine::general_purpose::STANDARD.encode(image) }))
}

pub fn reflection_image_binary(
    request: DefaultReflectionRequest,
    blob: &[u8],
) -> Result<(Json, Vec<u8>)> {
    let image = build_reflection_image(&request, blob)?;
    let len = image.len();
    Ok((json!({ "image": { "offset": 0, "len": len } }), image))
}

/// The lighting data of a bake of the environment alone, as the Editor writes it beside the
/// scene (LightingData.asset; [`unbound_assets::lighting_data`]).
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LightingDataRequest {
    unity_version: String,
    scene_guid: String,
    lightmaps_mode: i32,
    ambient_probe: Vec<f32>,
    reflection_guid: Option<String>,
    /// A bake with baked GI: its lightmaps' images (their GUIDs), its extracted ambient
    /// occlusion textures (where Extract Ambient Occlusion is on), its lightmapped renderers
    /// and its lights (as the bake's reply gives them).
    #[serde(default)]
    lightmaps: Vec<LightmapImagesData>,
    #[serde(default)]
    ao_textures: Vec<String>,
    #[serde(default)]
    renderers: Vec<LightmappedRendererData>,
    #[serde(default)]
    lights: Vec<LightOutputData>,
    /// Its light probes: as the bake's reply gives them, with their cells.
    #[serde(default)]
    light_probes: Option<LightProbesData>,
    /// Live baked realtime GI scene handle whose precomputed data is embedded into
    /// `m_EnlightenSceneMapping` and `m_EnlightenData`.
    #[serde(default)]
    realtime_handle: Option<u64>,
}

/// A bake's light probes as the bake's reply gives them (`lightProbes`), with the cells their
/// points make (inner, then outer) and their hull rays.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct LightProbesData {
    positions: Vec<[f32; 3]>,
    sets: Vec<ProbeSetData>,
    /// 27 per probe.
    coefficients: Vec<f32>,
    #[serde(default)]
    occlusion: Vec<ProbeOcclusionData>,
    tetrahedra: Vec<TetrahedronData>,
    hull_rays: Vec<[f32; 3]>,
}

#[derive(serde::Deserialize)]
struct ProbeSetData {
    offset: i32,
    size: i32,
    hash: [u8; 16],
}

#[derive(serde::Deserialize)]
struct ProbeOcclusionData {
    lights: [i32; 4],
    channels: [u8; 4],
    occlusion: [f32; 4],
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct TetrahedronData {
    indices: [i32; 4],
    neighbors: [i32; 4],
    /// Three rows of four.
    matrix: [f32; 12],
    is_valid: bool,
}

/// A lightmap's images by their GUIDs: its light, and its directions or shadowmask if made.
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct LightmapImagesData {
    light: String,
    #[serde(default)]
    directions: Option<String>,
    #[serde(default)]
    shadowmask: Option<String>,
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct LightmappedRendererData {
    file_id: i64,
    lightmap_index: i32,
    scale_offset: [f32; 4],
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct LightOutputData {
    file_id: i64,
    bake_type: i32,
    mixed_mode: i32,
    channel: i32,
    probe_index: i32,
}

fn build_lighting_data(request: LightingDataRequest) -> Result<Vec<u8>> {
    use unbound_assets::lighting_data;
    let ambient_probe: [f32; 27] = request
        .ambient_probe
        .as_slice()
        .try_into()
        .context("an ambient probe of 27 coefficients")?;
    let baked = lighting_data::Baked {
        lightmaps: request
            .lightmaps
            .iter()
            .map(|images| -> Result<lighting_data::LightmapImages> {
                let guid =
                    |g: &Option<String>| g.as_deref().map(lighting_data::guid_bytes).transpose();
                Ok(lighting_data::LightmapImages {
                    light: lighting_data::guid_bytes(&images.light)?,
                    directions: guid(&images.directions)?,
                    shadowmask: guid(&images.shadowmask)?,
                })
            })
            .collect::<Result<_>>()?,
        ao_textures: request
            .ao_textures
            .iter()
            .map(|g| lighting_data::guid_bytes(g))
            .collect::<Result<_>>()?,
        renderers: request
            .renderers
            .iter()
            .map(|r| lighting_data::LightmappedRenderer {
                file_id: r.file_id,
                lightmap_index: r.lightmap_index,
                scale_offset: r.scale_offset,
            })
            .collect(),
        lights: request
            .lights
            .iter()
            .map(|l| lighting_data::BakedLight {
                file_id: l.file_id,
                bake_type: l.bake_type,
                mixed_mode: l.mixed_mode,
                occlusion_mask_channel: l.channel,
                probe_occlusion_light_index: l.probe_index,
            })
            .collect(),
        light_probes: request
            .light_probes
            .map(|p| -> Result<lighting_data::LightProbes> {
                let realtime_only = request.realtime_handle.is_some() && p.coefficients.is_empty();
                ensure!(
                    realtime_only || p.coefficients.len() == 27 * p.positions.len(),
                    "{} coefficients for {} light probes",
                    p.coefficients.len(),
                    p.positions.len()
                );
                Ok(lighting_data::LightProbes {
                    coefficients: p
                        .coefficients
                        .chunks_exact(27)
                        .map(|c| c.try_into().unwrap())
                        .collect(),
                    positions: p.positions,
                    sets: p
                        .sets
                        .iter()
                        .map(|s| lighting_data::ProbeSet {
                            offset: s.offset,
                            size: s.size,
                            hash: s.hash,
                        })
                        .collect(),
                    occlusion: p
                        .occlusion
                        .iter()
                        .map(|o| lighting_data::ProbeOcclusion {
                            lights: o.lights,
                            channels: o.channels,
                            occlusion: o.occlusion,
                        })
                        .collect(),
                    tetrahedra: p
                        .tetrahedra
                        .iter()
                        .map(|t| lighting_data::Tetrahedron {
                            indices: t.indices,
                            neighbors: t.neighbors,
                            matrix: std::array::from_fn(|r| {
                                std::array::from_fn(|c| t.matrix[4 * r + c])
                            }),
                            valid: t.is_valid,
                        })
                        .collect(),
                    hull_rays: p.hull_rays,
                })
            })
            .transpose()?,
        realtime: request
            .realtime_handle
            .map(|h| crate::realtime_gi::realtime_lighting_data(h, &request.unity_version))
            .transpose()?,
    };
    lighting_data::baked(
        &lighting_data::Environment {
            unity_version: request.unity_version,
            scene_guid: lighting_data::guid_bytes(&request.scene_guid)?,
            lightmaps_mode: request.lightmaps_mode,
            ambient_probe,
            reflection_guid: request
                .reflection_guid
                .as_deref()
                .map(lighting_data::guid_bytes)
                .transpose()?,
        },
        &baked,
    )
}

pub fn lighting_data_file(request: LightingDataRequest) -> Result<Json> {
    let bytes = build_lighting_data(request)?;
    Ok(json!({ "data": base64::engine::general_purpose::STANDARD.encode(bytes) }))
}

pub fn lighting_data_file_binary(request: LightingDataRequest) -> Result<(Json, Vec<u8>)> {
    let bytes = build_lighting_data(request)?;
    let len = bytes.len();
    Ok((json!({ "data": { "offset": 0, "len": len } }), bytes))
}

/// The faces of a default reflection request as floats (checked against its size).
fn faces_of_with_blob(request: &DefaultReflectionRequest, blob: &[u8]) -> Result<Vec<f32>> {
    let size = request.size;
    ensure!(
        size.is_power_of_two(),
        "a default reflection of {size} texels a side: its levels halve down to one texel, so its size is a power of two"
    );
    let raw = request
        .faces
        .resolve(blob, "the default reflection's faces")?;
    ensure!(
        raw.len() % 4 == 0,
        "the default reflection's faces have {} bytes",
        raw.len()
    );
    let floats: Vec<f32> = raw
        .chunks_exact(4)
        .map(|b| f32::from_le_bytes([b[0], b[1], b[2], b[3]]))
        .collect();
    let texels = (size * size) as usize;
    ensure!(
        floats.len() == 6 * texels * 3,
        "the default reflection's faces have {} values for 6 faces of {size} texels a side",
        floats.len()
    );
    Ok(floats)
}

/// What the bake makes of the sky for the default reflection: the skybox drawn into six faces
/// of `size` texels a side (linear RGB floats, Unity's face order, rows from the top, binary blob
/// slice or legacy base64).
#[derive(serde::Deserialize)]
pub struct DefaultReflectionRequest {
    size: u32,
    faces: BlobField,
    #[serde(default)]
    gamma: bool,
}

fn build_default_reflection(
    request: &DefaultReflectionRequest,
    blob: &[u8],
) -> Result<(u32, usize, Vec<u8>)> {
    let size = request.size;
    let floats = faces_of_with_blob(request, blob)?;
    let (levels, bytes) =
        unbound_assets::texture::convolve_default_reflection_rgba16f(size, &floats, request.gamma)?;
    Ok((size, levels, bytes))
}

/// The default reflection a bake makes of the sky's faces (matches the Unity 6000.0.71f1
/// Editor, tests/projects/bakeenvironment): the faces as the bake stores them (half floats of
/// red, green and blue, alpha 1), glossy-convolved as the texture importer convolves a
/// reflection cube. `{ size, levels, texels }`: `texels` base64 half floats of RGBA, level by
/// level and face by face within each level, rows from the top.
pub fn default_reflection(request: DefaultReflectionRequest) -> Result<Json> {
    let (size, levels, bytes) = build_default_reflection(&request, &[])?;
    Ok(json!({
        "size": size,
        "levels": levels,
        "texels": base64::engine::general_purpose::STANDARD.encode(bytes),
    }))
}

pub fn default_reflection_binary(
    request: DefaultReflectionRequest,
    blob: &[u8],
) -> Result<(Json, Vec<u8>)> {
    let (size, levels, bytes) = build_default_reflection(&request, blob)?;
    let len = bytes.len();
    Ok((
        json!({
            "size": size,
            "levels": levels,
            "texels": { "offset": 0, "len": len },
        }),
        bytes,
    ))
}

#[cfg(test)]
mod tests {
    #[test]
    fn a_lightmaps_image_holds_its_texels_from_the_top_row() {
        // Two by two texels: row 0 (the lightmap's first) dark, row 1 bright.
        let lightmap = [
            [0.1, 0.2, 0.3, 1.0],
            [0.1, 0.2, 0.3, 1.0],
            [5.0, 6.0, 7.0, 0.0],
            [5.0, 6.0, 7.0, 0.0],
        ];
        let image = super::lightmap_image(2, 2, &lightmap);
        // One ZIP chunk after the header and its offset: the lines, each channel (A, B, G, R)
        // as two 32-bit floats; its bytes split and differenced (OpenEXR's predictor).
        let mut at = 8;
        while image[at] != 0 {
            at = image[at..].iter().position(|&b| b == 0).unwrap() + at + 1;
            at = image[at..].iter().position(|&b| b == 0).unwrap() + at + 1;
            let size = i32::from_le_bytes(image[at..at + 4].try_into().unwrap()) as usize;
            at += 4 + size;
        }
        let chunk = u64::from_le_bytes(image[at + 1..at + 9].try_into().unwrap()) as usize;
        let size = i32::from_le_bytes(image[chunk + 4..chunk + 8].try_into().unwrap()) as usize;
        let mut split = Vec::new();
        std::io::Read::read_to_end(
            &mut flate2::read::ZlibDecoder::new(&image[chunk + 8..chunk + 8 + size]),
            &mut split,
        )
        .unwrap();
        for k in 1..split.len() {
            split[k] = split[k].wrapping_add(split[k - 1]).wrapping_sub(128);
        }
        let half = split.len().div_ceil(2);
        let bytes: Vec<u8> = (0..split.len())
            .map(|k| {
                if k % 2 == 0 {
                    split[k / 2]
                } else {
                    split[half + k / 2]
                }
            })
            .collect();
        let floats: Vec<f32> = bytes
            .chunks_exact(4)
            .map(|b| f32::from_le_bytes(b.try_into().unwrap()))
            .collect();
        // The file's first line is the lightmap's last row: A 0 0, B 7 7, G 6 6, R 5 5.
        assert_eq!(&floats[..8], &[0.0, 0.0, 7.0, 7.0, 6.0, 6.0, 5.0, 5.0]);
        assert_eq!(&floats[8..], &[1.0, 1.0, 0.3, 0.3, 0.2, 0.2, 0.1, 0.1]);
    }

    use super::*;

    fn encoded<T: Copy, const N: usize>(values: &[T], bytes: fn(T) -> [u8; N]) -> String {
        base64::engine::general_purpose::STANDARD
            .encode(values.iter().flat_map(|&v| bytes(v)).collect::<Vec<u8>>())
    }

    fn floats(values: &[f32]) -> String {
        encoded(values, f32::to_le_bytes)
    }

    /// A unit quad facing -z with the given lightmap UVs and normals.
    fn quad_mesh(uv2: &[f32], normals: &[f32]) -> Json {
        json!({
            "positions": floats(&[0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 1.0, 1.0, 0.0, 0.0, 1.0, 0.0]),
            "normals": floats(normals),
            "uv": floats(&[]),
            "uv2": floats(uv2),
            "submeshes": [encoded(&[0u32, 2, 1, 0, 3, 2], u32::to_le_bytes)],
        })
    }

    const UNIT: [f32; 8] = [0.0, 0.0, 1.0, 0.0, 1.0, 1.0, 0.0, 1.0];
    const BACK: [f32; 12] = [
        0.0, 0.0, -1.0, 0.0, 0.0, -1.0, 0.0, 0.0, -1.0, 0.0, 0.0, -1.0,
    ];

    fn renderer(name: &str, file_id: i64, mesh: usize, scale: f32, x: f32) -> Json {
        json!({
            "name": name,
            "fileId": file_id,
            "mesh": mesh,
            "localToWorld": [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, 0, 0, 1],
            "scaleInLightmap": scale,
            "lodLevel": null,
            "parameters": {
                "backFaceTolerance": 0.9, "antiAliasingSamples": 2, "pushoff": 0.0001,
                "bakedLightmapTag": -1, "maxLightmapCount": 0,
            },
        })
    }

    fn request(meshes: Vec<Json>, renderers: Vec<Json>) -> BakeRequest {
        serde_json::from_value(json!({
            "maxSize": 64, "padding": 2, "resolution": 10.0, "fixedSize": true,
            "scene": "10000000200000003000000040000000", "meshes": meshes, "renderers": renderers,
        }))
        .unwrap()
    }

    #[test]
    fn the_default_reflection_stores_the_sky_as_half_floats_and_convolves_every_level() {
        let size = 4u32;
        let texels = (size * size) as usize;
        // A face of 0.1 (not a half float) and the others of 2.
        let faces: Vec<f32> = (0..6 * texels * 3)
            .map(|i| if i < texels * 3 { 0.1 } else { 2.0 })
            .collect();
        let bytes: Vec<u8> = faces.iter().flat_map(|v| v.to_le_bytes()).collect();
        let encode =
            |b: &[u8]| BlobField::Base64(base64::engine::general_purpose::STANDARD.encode(b));
        let out = default_reflection(DefaultReflectionRequest {
            size,
            faces: encode(&bytes),
            gamma: false,
        })
        .unwrap();
        assert_eq!(
            (out["size"].as_u64(), out["levels"].as_u64()),
            (Some(4), Some(3))
        );
        let halves: Vec<f32> = base64::engine::general_purpose::STANDARD
            .decode(out["texels"].as_str().unwrap())
            .unwrap()
            .chunks_exact(2)
            .map(|b| half::f16::from_le_bytes([b[0], b[1]]).to_f32())
            .collect();
        // Levels of 4, 2 and 1 texels a side, six faces of four channels.
        assert_eq!(halves.len(), 6 * 4 * (16 + 4 + 1));
        // The first level is the faces as stored: red, green and blue as half floats, alpha 1.
        assert_eq!(
            &halves[..4],
            &[
                half::f16::from_f32(0.1).to_f32(),
                half::f16::from_f32(0.1).to_f32(),
                half::f16::from_f32(0.1).to_f32(),
                1.0
            ]
        );
        assert_eq!(&halves[texels * 4..texels * 4 + 4], &[2.0, 2.0, 2.0, 1.0]);
        // Faces of another size, and sizes that do not halve down to one texel, are refused.
        let short = default_reflection(DefaultReflectionRequest {
            size: 8,
            faces: encode(&bytes),
            gamma: false,
        });
        assert!(short.is_err());
        let odd = default_reflection(DefaultReflectionRequest {
            size: 3,
            faces: encode(&vec![0u8; 6 * 9 * 3 * 4]),
            gamma: false,
        });
        assert!(odd.is_err());
        // Gamma-space default reflection encodes every convolved mip level in gamma space.
        let gamma_out = default_reflection(DefaultReflectionRequest {
            size,
            faces: encode(&bytes),
            gamma: true,
        })
        .unwrap();
        let gamma_halves: Vec<f32> = base64::engine::general_purpose::STANDARD
            .decode(gamma_out["texels"].as_str().unwrap())
            .unwrap()
            .chunks_exact(2)
            .map(|b| half::f16::from_le_bytes([b[0], b[1]]).to_f32())
            .collect();
        assert_eq!(gamma_halves.len(), halves.len());
        assert!(gamma_halves[0] > halves[0] && (gamma_halves[3] - 1.0).abs() < 1e-3);
    }

    #[test]
    fn the_light_probes_reply_holds_each_sets_place_and_hash_and_says_what_is_not_measured() {
        let group = |file_id, dering| ProbeGroupData {
            file_id,
            points: Vec::new(),
            dering,
        };
        let (a, b) = (group(1, true), group(2, true));
        let points = vec![vec![[0.0f32; 3], [1.0, 0.0, 0.0]], vec![[0.0, 1.0, 0.0]]];
        let light = vec![probes::Coefficients::default(); 3];
        let reply = light_probes_data(&points, &[&a, &b], &light, &light, None, 0, false, 1.0);
        assert_eq!(reply["sets"][1]["offset"], 2);
        assert_eq!(reply["sets"][1]["size"], 1);
        assert_eq!(
            reply["sets"][0]["hash"],
            json!(light_probes::set_hash(&points[0]))
        );
        assert_eq!(reply["coefficients"].as_array().unwrap().len(), 27 * 3);
        assert_eq!(reply["occlusion"], json!([]));
        assert!(reply["unmeasured"].is_null());
        // Probes within 5 cm, a group without Remove Ringing, >4 mixed lights or shared channels.
        let close = vec![vec![[0.0f32; 3], [0.01, 0.0, 0.0]], vec![[0.0, 1.0, 0.0]]];
        let reply = light_probes_data(&close, &[&a, &b], &light, &light, None, 0, false, 1.0);
        assert_eq!(
            reply["unmeasured"],
            "light probes within 5 cm of each other"
        );
        let plain = group(2, false);
        let reply = light_probes_data(&points, &[&a, &plain], &light, &light, None, 0, false, 1.0);
        assert_eq!(
            reply["unmeasured"],
            "a Light Probe Group without Remove Ringing"
        );
        let reply = light_probes_data(
            &points,
            &[&a, &b],
            &light,
            &light,
            Some(Vec::new()),
            5,
            false,
            1.0,
        );
        assert_eq!(
            reply["unmeasured"],
            "the probes' occlusion of more than four mixed lights"
        );
        let reply = light_probes_data(
            &points,
            &[&a, &b],
            &light,
            &light,
            Some(Vec::new()),
            2,
            true,
            1.0,
        );
        assert_eq!(
            reply["unmeasured"],
            "the probes' occlusion of mixed lights sharing a shadowmask channel"
        );
        // Up to four distinct-channel mixed lights' occlusion is measured.
        let reply = light_probes_data(
            &points,
            &[&a, &b],
            &light,
            &light,
            Some(Vec::new()),
            4,
            false,
            1.0,
        );
        assert!(reply["unmeasured"].is_null());
    }

    #[test]
    fn probe_groups_are_baked_in_their_scene_file_order_at_their_cut_points() {
        // tests/projects/bakedbuffers ProbesGrid: the groups by file ID, whatever the order they
        // come in (their order in the hierarchy) or their file IDs' hashes give.
        let group = |file_id, points: &[f32]| ProbeGroupData {
            file_id,
            points: points.to_vec(),
            dering: true,
        };
        let groups = [
            group(862829824, &[0.5, 9.0, 0.2]),
            group(283887366, &[-0.235, 0.4507, 1.0179, 0.0239, 0.294, 0.0079]),
            group(498991141, &[-1.84, 0.929, -0.2449]),
            // A group without probes is no group of the bake.
            group(100, &[]),
        ];
        let points = probe_points(&groups);
        assert_eq!(points.iter().map(Vec::len).collect::<Vec<_>>(), [2, 1, 1]);
        let hundredths: Vec<[f32; 3]> = points
            .iter()
            .flatten()
            .map(|p| p.map(|v| (v * 100.0).round()))
            .collect();
        assert_eq!(
            hundredths,
            [
                [-23.0, 45.0, 101.0],
                [2.0, 29.0, 0.0],
                [-184.0, 92.0, -24.0],
                [50.0, 900.0, 20.0]
            ]
        );
    }

    #[test]
    fn scale_in_lightmap_0_is_packed_without_a_lightmap() {
        // The scale-0 quad sorts first (its Morton code) and takes a one-texel slot at the
        // origin, which moves the other above it (a 3-texel strip with the padding).
        let out = bake(
            request(
                vec![quad_mesh(&UNIT, &BACK)],
                vec![
                    renderer("lit", 244122856, 0, 1.0, 0.2),
                    renderer("zero", 879057353, 0, 0.0, 0.0),
                ],
            ),
            None,
        )
        .unwrap();
        let placements = out["placements"].as_array().unwrap();
        assert_eq!(placements[1]["lightmap"], json!(atlas::NO_LIGHTMAP));
        assert_eq!(placements[0]["lightmap"], json!(0));
        assert_eq!(placements[0]["scaleOffset"][3], json!(3.0 / 64.0));
        assert_eq!(out["invalidNormals"], json!(false));
        // The bake numbers them by the hashes of their file IDs: the second before the first
        // here (two of tests/projects/bakedbuffers Shapes).
        assert!(atlas::object_key(879057353, 0) < atlas::object_key(244122856, 0));
        assert_eq!(out["order"], json!([1, 0]));
    }

    #[test]
    fn lightmap_uvs_without_area_are_refused_by_name() {
        let error = bake(
            request(
                vec![quad_mesh(&[], &BACK)],
                vec![renderer("bare", 1, 0, 1.0, 0.0)],
            ),
            None,
        )
        .err()
        .unwrap();
        assert!(error.to_string().contains("'bare'"), "{error}");
        assert!(
            bake(
                request(
                    vec![quad_mesh(&[0.5; 8], &BACK)],
                    vec![renderer("flat", 1, 0, 1.0, 0.0)]
                ),
                None
            )
            .is_err()
        );
        // Not a number and infinite arrive as they are and are refused, wherever they are in
        // the mesh (a later number would hide one from the UVs' bounds) and whether or not the
        // texels are written.
        for (vertex, value) in [
            (3, f32::NAN),
            (1, f32::NAN),
            (1, f32::INFINITY),
            (0, f32::NEG_INFINITY),
        ] {
            let mut uvs = UNIT;
            uvs[2 * vertex] = value;
            let error = bake(
                request(
                    vec![quad_mesh(&uvs, &BACK)],
                    vec![renderer("odd", 1, 0, 1.0, 0.0)],
                ),
                None,
            )
            .err()
            .unwrap();
            assert!(
                error.to_string().contains("'odd'") && error.to_string().contains("not a number"),
                "{vertex} {value}: {error}"
            );
        }
    }

    #[test]
    fn a_mesh_without_normals_is_left_out_of_the_bake() {
        // tests/projects/bakedbuffers Bare: the others are laid out as if it were not there.
        let meshes = vec![quad_mesh(&UNIT, &BACK), quad_mesh(&UNIT, &[])];
        let with = bake(
            request(
                meshes.clone(),
                vec![
                    renderer("bare", 1, 1, 1.0, 0.0),
                    renderer("lit", 2, 0, 1.0, 0.2),
                ],
            ),
            None,
        )
        .unwrap();
        let alone = bake(request(meshes, vec![renderer("lit", 2, 0, 1.0, 0.2)]), None).unwrap();
        assert_eq!(with["invalidNormals"], json!(true));
        assert_eq!(with["placements"][0], Json::Null);
        assert_eq!(with["order"], json!([1]));
        assert_eq!(with["placements"][1], alone["placements"][0]);
        assert_eq!(with["lightmaps"], alone["lightmaps"]);
        assert_eq!(alone["invalidNormals"], json!(false));
    }

    #[test]
    fn a_mixed_light_without_shadows_is_not_measured_in_the_subtractive_mode() {
        for (mode, measured) in [(0u8, true), (1, false), (2, true)] {
            let mut r = request(
                vec![quad_mesh(&UNIT, &BACK)],
                vec![renderer("quad", 1, 0, 1.0, 0.0)],
            );
            r.lightmap_images = true;
            r.mixed_mode = mode;
            r.lights = vec![
                serde_json::from_value(json!({
                    "name": "Sun", "fileId": 5, "kind": 0, "mode": 1, "color": [1, 1, 1],
                    "indirectColor": [1, 1, 1],
                    "position": [0, 0, 0], "rotation": [0, 0, 0, 1], "range": 10.0,
                    "spotAngle": 30.0, "castsShadows": false,
                }))
                .unwrap(),
            ];
            let reply = bake(r, None).unwrap();
            let light = &reply["lights"][0];
            assert_eq!(light["measured"], json!(measured), "mode {mode}");
            assert_eq!(light["mixedMode"], json!(0), "mode {mode}");
            assert_eq!(light["bakeType"], json!(1));
        }
    }

    #[test]
    fn a_light_probes_samples_are_the_multiplier_times_a_texels() {
        // The bake inputs' counts (tests/projects/bakedbuffers): Direct, Indirect and
        // Environment Samples of 16, 1 and 8 take 128, 8 and 64 at a probe with a Light Probe
        // Sample Multiplier of 8 (SoftProbesMore), 64, 4 and 32 with the default 4.
        assert_eq!([16, 1, 8].map(|n| probe_samples(n, 8.0)), [128, 8, 64]);
        assert_eq!(
            [16, 1, 8].map(|n| probe_samples(n, default_probe_sample_multiplier())),
            [64, 4, 32]
        );
        // Direct Samples of 20 are taken as 16 (the Editor keeps a power of two).
        assert_eq!(probe_samples(20, 8.0), 128);
    }

    #[test]
    fn soft_and_area_lights_without_the_indirect_lights_samples_are_refused_also_for_probes() {
        let light = |kind: u8, shadow_size: f32| -> LightData {
            serde_json::from_value(json!({
                "name": "Lamp", "fileId": 5, "kind": kind, "mode": 2, "color": [1, 1, 1],
                "indirectColor": [1, 1, 1], "position": [0, 2, 0], "rotation": [0, 0, 0, 1],
                "range": 10.0, "spotAngle": 30.0, "castsShadows": true,
                "shadowSize": shadow_size, "size": [1.0, 1.0],
            }))
            .unwrap()
        };
        let probes = || {
            vec![ProbeGroupData {
                file_id: 1,
                points: vec![0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0],
                dering: true,
            }]
        };
        // A soft point light and a rectangle light refuse a bake of light probes alone (no
        // lightmap, its probes' direct light still written among the buffers) as one of
        // lightmaps; a hard point light is baked, and so is a rectangle light that nothing
        // samples.
        for (kind, shadow_size, with_probes, refused) in [
            (1u8, 0.25, true, true),
            (3, 0.0, true, true),
            (1, 0.0, true, false),
            // Nothing to sample it: neither a lightmap nor a probe.
            (3, 0.0, false, false),
        ] {
            let mut r = request(Vec::new(), Vec::new());
            r.lightmap_images = true;
            r.lights = vec![light(kind, shadow_size)];
            if with_probes {
                r.probes = probes();
            }
            let reply = bake(r, None);
            match reply {
                Err(e) if refused => {
                    assert!(e.to_string().contains("blue noise"), "{e}")
                }
                Ok(reply) if !refused => assert_eq!(reply["lights"][0]["measured"], true),
                other => panic!("kind {kind}, shadow size {shadow_size}: {other:?}"),
            }
        }
    }

    #[test]
    fn a_bake_asked_for_its_lightmaps_images_answers_one_per_lightmap() {
        let mut r = request(
            vec![quad_mesh(&UNIT, &BACK)],
            vec![renderer("quad", 1, 0, 1.0, 0.0)],
        );
        // Without a buffers folder: the images alone.
        r.lightmap_images = true;
        let reply = bake(r, None).unwrap();
        let images = reply["images"].as_array().unwrap();
        assert_eq!(images.len(), reply["lightmaps"].as_array().unwrap().len());
        let image = base64::engine::general_purpose::STANDARD
            .decode(images[0].as_str().unwrap())
            .unwrap();
        assert_eq!(&image[..4], &[0x76, 0x2f, 0x31, 0x01]);
        // Not asked: none.
        let reply = bake(
            request(
                vec![quad_mesh(&UNIT, &BACK)],
                vec![renderer("quad", 1, 0, 1.0, 0.0)],
            ),
            None,
        )
        .unwrap();
        assert!(reply["images"].is_null());
    }

    #[test]
    fn the_buffers_of_each_lightmap_are_written_where_asked() {
        let folder = std::env::temp_dir().join(format!("unbound-baked-gi-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        // Turned a quarter about y: the quad's normal -z goes to -x in the world.
        let mut turned = renderer("turned", 1, 0, 1.0, 0.0);
        turned["localToWorld"] = json!([0, 0, -1, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1]);
        bake(
            request(vec![quad_mesh(&UNIT, &BACK)], vec![turned]),
            Some(&folder),
        )
        .unwrap();
        let scene = folder.join("10000000200000003000000040000000");
        let description: Json =
            serde_json::from_slice(&std::fs::read(scene.join("buffers.json")).unwrap()).unwrap();
        let lightmap = &description["lightmaps"][0];
        assert_eq!(
            (
                lightmap["width"].as_u64(),
                lightmap["supersampling"].as_u64()
            ),
            (Some(64), Some(2))
        );
        assert_eq!(lightmap["instances"], json!([0]));
        // A 10-texel square at the origin of the 64-texel lightmap.
        let occupancy = std::fs::read(scene.join("occupancy0.u8")).unwrap();
        assert_eq!(occupancy.len(), 64 * 64);
        assert_eq!(occupancy.iter().filter(|&&v| v > 0).count(), 100);
        assert_eq!(
            (
                occupancy[0],
                occupancy[9],
                occupancy[10],
                occupancy[64 * 9],
                occupancy[64 * 10]
            ),
            (4, 4, 0, 4, 0)
        );
        let normals = std::fs::read(scene.join("normal0.f32")).unwrap();
        let first: Vec<f32> = normals[..16]
            .chunks_exact(4)
            .map(|c| f32::from_le_bytes(c.try_into().unwrap()))
            .collect();
        assert_eq!(&first[..3], &[-1.0, 0.0, 0.0]);
        let empty = &normals[16 * (128 * 127 + 127)..][..16];
        assert_eq!(
            f32::from_le_bytes(empty[12..].try_into().unwrap()),
            gbuffer::EMPTY
        );
        let charts = std::fs::read(scene.join("chartIndex0.i32")).unwrap();
        assert_eq!(i32::from_le_bytes(charts[..4].try_into().unwrap()), 0);
        assert_eq!(
            i32::from_le_bytes(charts[4 * 10..][..4].try_into().unwrap()),
            -1
        );
        // A bake of fewer lightmaps leaves none of the earlier one's files, and no other file
        // of the folder is touched.
        std::fs::write(scene.join("occupancy7.u8"), [1]).unwrap();
        std::fs::write(scene.join("normal12.f32"), [1]).unwrap();
        std::fs::write(scene.join("occupancy.u8.txt"), [1]).unwrap();
        let mut turned = renderer("turned", 1, 0, 1.0, 0.0);
        turned["probeLit"] = json!(true);
        bake(
            request(vec![quad_mesh(&UNIT, &BACK)], vec![turned]),
            Some(&folder),
        )
        .unwrap();
        let mut left: Vec<String> = std::fs::read_dir(&scene)
            .unwrap()
            .map(|e| e.unwrap().file_name().into_string().unwrap())
            .collect();
        left.sort();
        assert_eq!(left, ["buffers.json", "occupancy.u8.txt"]);
        let description: Json =
            serde_json::from_slice(&std::fs::read(scene.join("buffers.json")).unwrap()).unwrap();
        assert_eq!(description["lightmaps"], json!([]));
        let _ = std::fs::remove_dir_all(&folder);
    }

    fn light(name: &str, file_id: i64, kind: u8, mode: u8) -> Json {
        json!({
            "name": name, "fileId": file_id, "kind": kind, "mode": mode,
            "color": [2.0, 1.0, 0.5], "indirectColor": [4.0, 2.0, 1.0],
            // Unturned: it shines along +z, onto the quad that faces -z.
            "position": [0.5, 0.5, -3.0], "rotation": [0, 0, 0, 1],
            "range": 10.0, "spotAngle": 60.0, "castsShadows": true,
        })
    }

    #[test]
    fn the_bakes_lights_and_each_lightmaps_direct_light_are_written() {
        let folder =
            std::env::temp_dir().join(format!("unbound-baked-gi-lights-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        let scene = folder.join("10000000200000003000000040000000");
        let bake_with = |lights: Vec<Json>, mixed: u8| {
            let mut r = serde_json::to_value(json!({
                "maxSize": 64, "padding": 2, "resolution": 10.0, "fixedSize": true,
                "scene": "10000000200000003000000040000000", "meshes": [quad_mesh(&UNIT, &BACK)],
                "renderers": [renderer("lit", 1, 0, 1.0, 0.0)], "lights": lights, "mixedMode": mixed,
            }))
            .unwrap();
            r["renderers"][0]["receivesShadows"] = json!(false);
            bake(serde_json::from_value(r).unwrap(), Some(&folder)).map(|_| {
                let direct = std::fs::read(scene.join("irradianceDirect0.f32")).unwrap();
                let texel: Vec<f32> = direct[..16]
                    .chunks_exact(4)
                    .map(|c| f32::from_le_bytes(c.try_into().unwrap()))
                    .collect();
                let description: Json =
                    serde_json::from_slice(&std::fs::read(scene.join("buffers.json")).unwrap())
                        .unwrap();
                (texel, direct.len(), description["lights"].clone())
            })
        };
        // A baked sun and a mixed one (Baked Indirect: its direct light is not baked), in the
        // bake's order: by the hashes of their file IDs (two of tests/projects/bakedbuffers).
        let (texel, length, lights) = bake_with(
            vec![
                light("mixed", 244122856, 0, 1),
                light("baked", 879057353, 0, 2),
            ],
            0,
        )
        .unwrap();
        assert_eq!((texel, length), (vec![2.0, 1.0, 0.5, 1.0], 64 * 64 * 16));
        assert_eq!(lights[0]["name"], json!("baked"));
        assert_eq!(
            (
                &lights[1]["name"],
                &lights[1]["mode"],
                &lights[1]["indirectColor"]
            ),
            (&json!("mixed"), &json!(1), &json!([4.0, 2.0, 1.0]))
        );
        // A directional light is described without a range and with a cone of 1.
        assert_eq!(
            (
                &lights[0]["range"],
                &lights[0]["coneAngle"],
                &lights[0]["type"]
            ),
            (&json!(0.0), &json!(1.0), &json!(0))
        );
        // Subtractive: both suns' direct light.
        assert_eq!(
            bake_with(vec![light("mixed", 1, 0, 1), light("baked", 2, 0, 2)], 1)
                .unwrap()
                .0,
            [4.0, 2.0, 1.0, 1.0]
        );
        // A point light is described with its range and no cone, a spot light with its cone
        // in radians.
        let lights = bake_with(vec![light("spot", 1, 2, 2)], 2).unwrap().2;
        assert_eq!(lights[0]["range"], json!(10.0));
        assert!(
            (lights[0]["coneAngle"].as_f64().unwrap() - std::f64::consts::FRAC_PI_3).abs() < 1e-6
        );
        assert_eq!(
            bake_with(vec![light("bulb", 1, 1, 2)], 2).unwrap().2[0]["coneAngle"],
            json!(0.0)
        );
        // No lights: no light. Kinds, modes and Lighting Modes that are none of the bake's
        // are refused.
        assert_eq!(bake_with(vec![], 0).unwrap().0, [0.0, 0.0, 0.0, 1.0]);
        assert!(bake_with(vec![light("box", 1, 5, 2)], 0).is_err());
        assert!(bake_with(vec![light("realtime", 1, 0, 0)], 0).is_err());
        assert!(bake_with(vec![], 3).is_err());
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_mirroring_matrix_turns_the_normal_with_it() {
        // x mirrored: a normal along +x points along -x, one along +y stays.
        let m = [
            -1.0, 0.0, 0.0, 0.0, 0.0, 2.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let rows = direct::normal_matrix(&m);
        let world_normal = |_: &[f32; 16], n: [f32; 3]| direct::world_normal(&rows, n);
        assert_eq!(world_normal(&m, [1.0, 0.0, 0.0]), [-1.0, 0.0, 0.0]);
        assert_eq!(world_normal(&m, [0.0, 1.0, 0.0]), [0.0, 1.0, 0.0]);
        // Unequal scale: the normal leans away from the stretched axis.
        let n = world_normal(&m, [0.0, 0.6, 0.8]);
        assert!(
            (n[1] - 0.351_123_4).abs() < 1e-6 && (n[2] - 0.936_329_2).abs() < 1e-6,
            "{n:?}"
        );
    }

    fn image(width: usize, height: usize, bytes: &[u8]) -> ImageData {
        ImageData {
            width,
            height,
            data: BlobField::Base64(base64::engine::general_purpose::STANDARD.encode(bytes)),
        }
    }

    #[test]
    fn material_images_are_read_by_level_and_one_value_is_one_texel() {
        // Albedo: each level's measured value, and whether the texel is drawn.
        let two = image(2, 1, &[0, 127, 252, 255, 255, 15, 0, 0])
            .albedo("r")
            .unwrap();
        assert_eq!((two.width, two.height), (2, 1));
        assert_eq!(
            two.texels[0],
            [
                levels::albedo(0),
                levels::albedo(127),
                levels::albedo(252),
                1.0
            ]
        );
        // No level above 252 occurs; one takes the last value.
        assert_eq!(
            two.texels[1],
            [
                levels::albedo(252),
                levels::albedo(15),
                levels::albedo(0),
                0.0
            ]
        );
        assert!((levels::albedo(127) - 0.213_277_2).abs() < 1e-7 && levels::albedo(0) > 0.0);
        // Every texel the same: one texel.
        let same = image(2, 2, &[9, 9, 9, 255].repeat(4)).albedo("r").unwrap();
        assert_eq!((same.width, same.height, same.texels.len()), (1, 1, 1));
        // Emission: floats as they are.
        let floats: Vec<u8> = [1.5f32, 0.25, 0.0, 1.0, 3.0, 0.0, 0.0, 1.0]
            .iter()
            .flat_map(|v| v.to_le_bytes())
            .collect();
        let glow = image(1, 2, &floats).emissive("r").unwrap();
        assert_eq!(
            glow.texels,
            vec![[1.5, 0.25, 0.0, 1.0], [3.0, 0.0, 0.0, 1.0]]
        );
        // A size the data does not have, and no size, are refused with the renderer's name.
        let error = image(2, 2, &[0; 8]).albedo("Wall").unwrap_err().to_string();
        assert!(
            error.contains("'Wall'") && error.contains("2 x 2"),
            "{error}"
        );
        assert!(image(0, 1, &[]).emissive("r").is_err());
        assert!(
            ImageData {
                width: 1,
                height: 1,
                data: BlobField::Base64("?".into())
            }
            .albedo("r")
            .is_err()
        );
    }

    #[test]
    fn the_layout_gives_each_renderer_its_material_images_size() {
        let out = bake(
            request(
                vec![quad_mesh(
                    &[0.0, 0.0, 0.5, 0.0, 0.5, 0.25, 0.0, 0.25],
                    &BACK,
                )],
                vec![
                    renderer("lit", 244122856, 0, 1.0, 0.2),
                    renderer("zero", 879057353, 0, 0.0, 0.0),
                ],
            ),
            None,
        )
        .unwrap();
        // A unit quad at 10 texels a unit is 100 texels, laid out as its lightmap UVs' bounds
        // are shaped, twice as wide as high: 14 by 7 whole texels. The bounds are brought to
        // 0..1.
        assert_eq!(out["placements"][0]["image"], json!([14, 7]));
        let st: Vec<f64> = out["placements"][0]["imageScaleOffset"]
            .as_array()
            .unwrap()
            .iter()
            .map(|v| v.as_f64().unwrap())
            .collect();
        assert_eq!(st, [2.0, 4.0, 0.0, 0.0]);
        // Scale In Lightmap 0: one texel.
        assert_eq!(out["placements"][1]["image"], json!([1, 1]));
    }

    #[test]
    fn the_indirect_light_is_baked_from_the_material_images() {
        let folder =
            std::env::temp_dir().join(format!("unbound-baked-gi-indirect-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).unwrap();
        let blue_noise = folder.join("bluenoisedata");
        std::fs::write(
            &blue_noise,
            vec![0u8; unbound_gi::baked::sampling::BLUE_NOISE_BYTES],
        )
        .unwrap();
        // A floor facing up (z) and a ceiling over it facing down that glows.
        let floor = json!({
            "positions": floats(&[0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 1.0, 1.0, 0.0, 0.0, 1.0, 0.0]),
            "normals": floats(&[0.0, 0.0, 1.0].repeat(4)),
            "uv": floats(&[]),
            "uv2": floats(&UNIT),
            "submeshes": [encoded(&[0u32, 1, 2, 0, 2, 3], u32::to_le_bytes)],
        });
        let ceiling = json!({
            "positions": floats(&[-50.0, -50.0, 2.0, -50.0, 50.0, 2.0, 50.0, 50.0, 2.0, 50.0, -50.0, 2.0]),
            "normals": floats(&[0.0, 0.0, -1.0].repeat(4)),
            "uv": floats(&[]),
            "uv2": floats(&UNIT),
            "submeshes": [encoded(&[0u32, 1, 2, 0, 2, 3], u32::to_le_bytes)],
        });
        let black =
            json!({ "width": 1, "height": 1, "data": encoded(&[0u8, 0, 0, 255], u8::to_le_bytes) });
        let dark = json!({ "width": 1, "height": 1, "data": floats(&[0.0, 0.0, 0.0, 1.0]) });
        let glow = json!({ "width": 1, "height": 1, "data": floats(&[3.0, 2.0, 1.0, 1.0]) });
        let run = |materials: Json, blue: &Path, layout_only: bool| -> Result<Json> {
            let mut value = json!({
                "maxSize": 64, "padding": 2, "resolution": 4.0, "fixedSize": false,
                "scene": "10000000200000003000000040000000",
                "meshes": [floor, ceiling],
                "renderers": [renderer("floor", 11, 0, 1.0, 0.0), renderer("ceiling", 22, 1, 0.0, 0.0)],
                "layoutOnly": layout_only,
            });
            if !materials.is_null() {
                value["indirect"] = json!({
                    "samples": 16, "maxBounces": 1, "minBounces": 1,
                    "blueNoise": blue.to_string_lossy(), "materials": materials,
                });
            }
            bake(serde_json::from_value(value).unwrap(), Some(&folder))
        };
        let both = json!([
            { "albedo": black, "emissive": dark, "doubleSided": [false] },
            { "albedo": black, "emissive": glow, "doubleSided": [false] },
        ]);
        let out = run(both.clone(), &blue_noise, false).unwrap();
        let dump = folder.join("10000000200000003000000040000000");
        let description: Json =
            serde_json::from_slice(&std::fs::read(dump.join("buffers.json")).unwrap()).unwrap();
        assert_eq!(description["indirect"]["samples"], json!(16));
        assert_eq!(
            description["indirect"]["materials"]
                .as_array()
                .unwrap()
                .len(),
            2
        );
        // The floor's lightmap: every used texel has the ceiling's glow, and no ray met a back.
        let order: Vec<u64> = out["order"]
            .as_array()
            .unwrap()
            .iter()
            .map(|v| v.as_u64().unwrap())
            .collect();
        let lightmap = out["placements"][0]["lightmap"].as_u64().unwrap();
        let light = read_floats(&dump.join(format!("irradianceIndirect{lightmap}.f32")));
        let used: Vec<&[f32]> = light.chunks_exact(4).filter(|t| t[3] == 1.0).collect();
        assert!(!used.is_empty() && order.len() == 2);
        // (The ceiling, with Scale In Lightmap 0, keeps one texel of the lightmap: its rays
        // go down to the black floor.)
        let glowing = |t: &&[f32]| {
            (t[0] - 3.0).abs() < 1e-4 && (t[1] - 2.0).abs() < 1e-4 && (t[2] - 1.0).abs() < 1e-4
        };
        let others: Vec<&[f32]> = used.iter().copied().filter(|t| !glowing(t)).collect();
        assert!(used.len() > 4 && others.len() <= 1, "{others:?}");
        assert!(
            others.iter().all(|t| t[..3] == [0.0, 0.0, 0.0]),
            "{others:?}"
        );
        assert!(
            read_floats(&dump.join(format!("validity{lightmap}.f32")))
                .iter()
                .all(|&v| v == 0.0)
        );
        // Only the layout: nothing is written. Without materials: the direct light alone,
        // and an earlier bake's indirect light is gone.
        std::fs::remove_dir_all(&dump).unwrap();
        run(both.clone(), &blue_noise, true).unwrap();
        assert!(!dump.exists());
        run(Json::Null, &blue_noise, false).unwrap();
        assert!(
            dump.join(format!("irradianceDirect{lightmap}.f32"))
                .is_file()
        );
        assert!(
            !dump
                .join(format!("irradianceIndirect{lightmap}.f32"))
                .exists()
        );
        // Images for another number of renderers, and blue noise data that is not there or
        // of another size, are refused, named.
        let error = run(json!([both[0]]), &blue_noise, false)
            .unwrap_err()
            .to_string();
        assert!(
            error.contains("1 material images for 2 renderers"),
            "{error}"
        );
        let error = format!(
            "{:#}",
            run(both.clone(), &folder.join("none"), false).unwrap_err()
        );
        assert!(error.contains("blue noise data"), "{error}");
        std::fs::write(&blue_noise, [0u8; 10]).unwrap();
        let error = run(both, &blue_noise, false).unwrap_err().to_string();
        assert!(error.contains("10 bytes"), "{error}");
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn the_skys_light_is_baked_and_a_submesh_without_a_material_lets_it_through() {
        let folder =
            std::env::temp_dir().join(format!("unbound-baked-gi-sky-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).unwrap();
        let blue_noise = folder.join("bluenoisedata");
        std::fs::write(
            &blue_noise,
            vec![0u8; unbound_gi::baked::sampling::BLUE_NOISE_BYTES],
        )
        .unwrap();
        // A floor facing up (z) under a wide ceiling, and a sky of one colour.
        let floor = json!({
            "positions": floats(&[0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 1.0, 1.0, 0.0, 0.0, 1.0, 0.0]),
            "normals": floats(&[0.0, 0.0, 1.0].repeat(4)),
            "uv": floats(&[]),
            "uv2": floats(&UNIT),
            "submeshes": [encoded(&[0u32, 1, 2, 0, 2, 3], u32::to_le_bytes)],
        });
        let ceiling = json!({
            "positions": floats(&[-50.0, -50.0, 2.0, -50.0, 50.0, 2.0, 50.0, 50.0, 2.0, 50.0, -50.0, 2.0]),
            "normals": floats(&[0.0, 0.0, -1.0].repeat(4)),
            "uv": floats(&[]),
            "uv2": floats(&UNIT),
            "submeshes": [encoded(&[0u32, 1, 2, 0, 2, 3], u32::to_le_bytes)],
        });
        let black =
            json!({ "width": 1, "height": 1, "data": encoded(&[0u8, 0, 0, 255], u8::to_le_bytes) });
        let dark = json!({ "width": 1, "height": 1, "data": floats(&[0.0, 0.0, 0.0, 1.0]) });
        let run = |has_material: Json, faces: &[f32]| -> Result<Json> {
            let mut covering = renderer("ceiling", 22, 1, 0.0, 0.0);
            if !has_material.is_null() {
                covering["hasMaterial"] = has_material;
            }
            let image = json!({ "albedo": black, "emissive": dark, "doubleSided": [false] });
            let value = json!({
                "maxSize": 64, "padding": 2, "resolution": 4.0, "fixedSize": false,
                "scene": "10000000200000003000000040000000",
                "meshes": [floor, ceiling],
                "renderers": [renderer("floor", 11, 0, 1.0, 0.0), covering],
                "indirect": {
                    "samples": 16, "maxBounces": 1, "minBounces": 1,
                    "blueNoise": blue_noise.to_string_lossy(), "materials": [image, image],
                    "environment": { "samples": 16, "importanceSampling": false, "side": 1, "faces": floats(faces) },
                },
            });
            bake(serde_json::from_value(value).unwrap(), Some(&folder))
        };
        let dump = folder.join("10000000200000003000000040000000");
        let even = [1.0f32, 2.0, 3.0].repeat(6);
        // The lightmap's used texels and those with the sky's colour (the ceiling keeps one
        // texel, which faces down and sees the sky past the small floor).
        let lit = |out: &Json| -> (usize, usize) {
            let lightmap = out["placements"][0]["lightmap"].as_u64().unwrap();
            let light = read_floats(&dump.join(format!("irradianceEnvironment{lightmap}.f32")));
            let used = light.chunks_exact(4).filter(|t| t[3] == 1.0);
            let under = |t: &&[f32]| {
                (t[0] - 1.0).abs() < 1e-5 && (t[1] - 2.0).abs() < 1e-5 && (t[2] - 3.0).abs() < 1e-5
            };
            (used.clone().count(), used.filter(under).count())
        };
        // The ceiling stops the sky, with a material named or with no word of materials.
        for has_material in [json!([true]), Json::Null] {
            let (used, under) = lit(&run(has_material, &even).unwrap());
            assert!(used > 4 && under <= 1, "{used} {under}");
        }
        let description: Json =
            serde_json::from_slice(&std::fs::read(dump.join("buffers.json")).unwrap()).unwrap();
        assert_eq!(description["indirect"]["sky"]["samples"], json!(16));
        assert_eq!(description["indirect"]["sky"]["side"], json!(1));
        assert_eq!(description["indirect"]["sky"]["directions"], json!(0));
        assert_eq!(read_floats(&dump.join("sky.f32")), even);
        // Without a material for its submesh (none in the list, or the list short of it) it
        // lets the sky through.
        for has_material in [json!([false]), json!([])] {
            let (used, under) = lit(&run(has_material, &even).unwrap());
            assert!(used > 4 && under == used, "{used} {under}");
        }
        // Faces of another size than said are refused.
        let error = format!("{:#}", run(Json::Null, &even[..15]).unwrap_err());
        assert!(
            error.contains("a sky of 6 faces of 1 texels a side"),
            "{error}"
        );
        let _ = std::fs::remove_dir_all(&folder);
    }

    fn read_floats(path: &Path) -> Vec<f32> {
        std::fs::read(path)
            .unwrap()
            .chunks_exact(4)
            .map(|b| f32::from_le_bytes([b[0], b[1], b[2], b[3]]))
            .collect()
    }

    #[test]
    fn lod_groups_keep_lower_levels_out_of_other_renderers_rays_and_hide_own_lod0() {
        let folder = std::env::temp_dir().join(format!("unbound-baked-lod-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&folder);
        std::fs::create_dir_all(&folder).unwrap();
        let blue_noise = folder.join("bluenoisedata");
        std::fs::write(
            &blue_noise,
            vec![0u8; unbound_gi::baked::sampling::BLUE_NOISE_BYTES],
        )
        .unwrap();
        let floor = json!({
            "positions": floats(&[0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 1.0, 1.0, 0.0, 0.0, 1.0, 0.0]),
            "normals": floats(&[0.0, 0.0, 1.0].repeat(4)),
            "uv": floats(&[]),
            "uv2": floats(&UNIT),
            "submeshes": [encoded(&[0u32, 1, 2, 0, 2, 3], u32::to_le_bytes)],
        });
        let ceiling = json!({
            "positions": floats(&[-50.0, -50.0, 2.0, -50.0, 50.0, 2.0, 50.0, 50.0, 2.0, 50.0, -50.0, 2.0]),
            "normals": floats(&[0.0, 0.0, -1.0].repeat(4)),
            "uv": floats(&[]),
            "uv2": floats(&UNIT),
            "submeshes": [encoded(&[0u32, 1, 2, 0, 2, 3], u32::to_le_bytes)],
        });
        let black =
            json!({ "width": 1, "height": 1, "data": encoded(&[0u8, 0, 0, 255], u8::to_le_bytes) });
        let dark = json!({ "width": 1, "height": 1, "data": floats(&[0.0, 0.0, 0.0, 1.0]) });
        let even = [1.0f32, 2.0, 3.0].repeat(6);
        let dump = folder.join("10000000200000003000000040000000");

        let sky_of_floor = |floor_lod: Option<(u32, u8)>,
                            ceiling_lod: Option<(u32, u8)>|
         -> usize {
            let mut f = renderer("floor", 11, 0, 1.0, 0.0);
            let mut c = renderer("ceiling", 22, 1, 0.0, 0.0);
            c["probeLit"] = json!(true);
            if let Some((g, m)) = floor_lod {
                f["lodGroup"] = json!(g);
                f["lodMask"] = json!(m);
                f["lodLevel"] = json!(m.trailing_zeros());
            }
            if let Some((g, m)) = ceiling_lod {
                c["lodGroup"] = json!(g);
                c["lodMask"] = json!(m);
                c["lodLevel"] = json!(m.trailing_zeros());
            }
            let image = json!({ "albedo": black, "emissive": dark, "doubleSided": [false] });
            let value = json!({
                "maxSize": 64, "padding": 2, "resolution": 4.0, "fixedSize": false,
                "scene": "10000000200000003000000040000000",
                "meshes": [floor, ceiling],
                "renderers": [f, c],
                "indirect": {
                    "samples": 16, "maxBounces": 1, "minBounces": 1,
                    "blueNoise": blue_noise.to_string_lossy(), "materials": [image, image],
                    "environment": { "samples": 16, "importanceSampling": false, "side": 1, "faces": floats(&even) },
                },
            });
            let out = bake(serde_json::from_value(value).unwrap(), Some(&folder)).unwrap();
            let lightmap = out["placements"][0]["lightmap"].as_u64().unwrap();
            let light = read_floats(&dump.join(format!("irradianceEnvironment{lightmap}.f32")));
            light
                .chunks_exact(4)
                .filter(|t| t[3] == 1.0 && (t[0] - 1.0).abs() < 1e-5)
                .count()
        };

        // Non-LOD floor sees right through a LOD 1 ceiling.
        assert!(sky_of_floor(None, Some((0, 0b10))) >= 4);
        // LOD 1 floor skips its own group's LOD 0 ceiling.
        assert!(sky_of_floor(Some((0, 0b10)), Some((0, 0b01))) >= 4);
        // LOD 1 floor IS blocked by a same-group LOD 1 ceiling.
        assert_eq!(sky_of_floor(Some((0, 0b10)), Some((0, 0b10))), 0);
        // LOD 1 floor IS blocked by a different group's LOD 0 ceiling.
        assert_eq!(sky_of_floor(Some((0, 0b10)), Some((1, 0b01))), 0);
        // LOD 1 floor sees through a different group's LOD 1 ceiling.
        assert!(sky_of_floor(Some((0, 0b10)), Some((1, 0b10))) >= 4);
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn ao_zero_exponents_do_not_require_denoiser() {
        let g = gbuffer::GBuffer {
            width: 2,
            height: 2,
            supersampling: 1,
            occupancy: vec![1; 4],
            charts: vec![0; 4],
            positions: vec![[0.0, 0.0, 0.0, -1.0]; 4],
            normals: vec![[0.0, 1.0, 0.0, 0.0]; 4],
            plane_normals: vec![[0.0, 1.0, 0.0, 0.0]; 4],
        };
        let lit = direct::Direct {
            irradiance: vec![[1.0, 1.0, 1.0, 1.0]; 4],
            directionality: vec![directional::NONE; 4],
            shadowmask: vec![[0.0; 4]; 4],
        };
        let bounced = indirect::Indirect {
            irradiance: vec![[0.5, 0.5, 0.5, 1.0]; 4],
            environment: vec![[0.0; 4]; 4],
            validity: vec![0.0; 4],
            directionality: vec![directional::NONE; 4],
            ambient_occlusion: vec![0.5; 4],
        };
        let filtering = Some(FilteringData {
            direct: PartFilteringData {
                denoise: false,
                filter: None,
            },
            indirect: PartFilteringData {
                denoise: false,
                filter: None,
            },
        });
        let ao_with = |indirect_exponent, direct_exponent, extract| {
            Some(AmbientOcclusionData {
                indirect_exponent,
                direct_exponent,
                extract,
                filtering: Some(PartFilteringData {
                    denoise: true,
                    filter: None,
                }),
            })
        };
        let run = |ao| {
            let mut buffers = Buffers::start(None, true).unwrap();
            buffers.lightmap_with_denoiser(
                &g,
                &[],
                &[],
                &lit,
                Some(&bounced),
                false,
                0.9,
                0,
                &[],
                None,
                filtering,
                1.0,
                ao,
                || anyhow::bail!("denoiser unavailable"),
            )
        };
        assert!(run(ao_with(0.0, 0.0, false)).is_ok());
        assert!(run(ao_with(0.0, 0.0, true)).is_err());
        assert!(run(ao_with(0.0, 0.5, false)).is_err());
        assert!(run(ao_with(0.5, 0.0, false)).is_err());
    }

    #[test]
    fn guid_text_is_low_digit_first() {
        assert_eq!(
            guid_words("10000000200000003000000040000000").unwrap(),
            [1, 2, 3, 4]
        );
        assert_eq!(
            guid_words("f0000000000000000000000000000001").unwrap()[3],
            0x1000_0000
        );
        assert!(guid_words("xyz").is_err());
    }

    #[test]
    fn binary_blob_reflection_and_bake_match_base64_byte_for_byte() {
        // 1. Default reflection & reflection image binary vs Base64 parity.
        let face_floats: Vec<f32> = (0..(6 * 2 * 2 * 3))
            .map(|i| (i as f32) * 0.05 + 0.1)
            .collect();
        let face_bytes: Vec<u8> = face_floats.iter().flat_map(|v| v.to_le_bytes()).collect();
        let legacy_refl = default_reflection(
            serde_json::from_value(json!({
                "size": 2,
                "faces": base64::engine::general_purpose::STANDARD.encode(&face_bytes),
            }))
            .unwrap(),
        )
        .unwrap();
        let (bin_refl_json, bin_refl_blob) = default_reflection_binary(
            serde_json::from_value(json!({
                "size": 2,
                "faces": { "offset": 0, "len": face_bytes.len() },
            }))
            .unwrap(),
            &face_bytes,
        )
        .unwrap();
        assert_eq!(bin_refl_json["size"], legacy_refl["size"]);
        assert_eq!(bin_refl_json["levels"], legacy_refl["levels"]);
        let legacy_texels = base64::engine::general_purpose::STANDARD
            .decode(legacy_refl["texels"].as_str().unwrap())
            .unwrap();
        assert_eq!(bin_refl_blob, legacy_texels);
        assert_eq!(bin_refl_json["texels"]["offset"], 0);
        assert_eq!(bin_refl_json["texels"]["len"], bin_refl_blob.len());

        let legacy_img = reflection_image(
            serde_json::from_value(json!({
                "size": 2,
                "faces": base64::engine::general_purpose::STANDARD.encode(&face_bytes),
            }))
            .unwrap(),
        )
        .unwrap();
        let (bin_img_json, bin_img_blob) = reflection_image_binary(
            serde_json::from_value(json!({
                "size": 2,
                "faces": { "offset": 0, "len": face_bytes.len() },
            }))
            .unwrap(),
            &face_bytes,
        )
        .unwrap();
        let legacy_exr = base64::engine::general_purpose::STANDARD
            .decode(legacy_img["image"].as_str().unwrap())
            .unwrap();
        assert_eq!(bin_img_blob, legacy_exr);
        assert_eq!(bin_img_json["image"]["len"], bin_img_blob.len());

        // 2. Bake mesh/image binary slices vs Base64 parity.
        let mut blob = Vec::new();
        let mut push_slice = |bytes: &[u8]| -> Json {
            let offset = blob.len();
            blob.extend_from_slice(bytes);
            json!({ "offset": offset, "len": bytes.len() })
        };
        let pos_bytes: Vec<u8> = [
            0.0f32, 0.0, 0.0, 1.0, 0.0, 0.0, 1.0, 1.0, 0.0, 0.0, 1.0, 0.0,
        ]
        .into_iter()
        .flat_map(f32::to_le_bytes)
        .collect();
        let norm_bytes: Vec<u8> = BACK.into_iter().flat_map(f32::to_le_bytes).collect();
        let uv2_bytes: Vec<u8> = UNIT.into_iter().flat_map(f32::to_le_bytes).collect();
        let tri_bytes: Vec<u8> = [0u32, 2, 1, 0, 3, 2]
            .into_iter()
            .flat_map(u32::to_le_bytes)
            .collect();
        let mesh_bin = json!({
            "positions": push_slice(&pos_bytes),
            "normals": push_slice(&norm_bytes),
            "uv": push_slice(&[]),
            "uv2": push_slice(&uv2_bytes),
            "submeshes": [push_slice(&tri_bytes)],
        });
        let legacy_req = serde_json::from_value(json!({
            "maxSize": 32, "padding": 2, "resolution": 8.0, "fixedSize": false,
            "scene": "10000000200000003000000040000000",
            "meshes": [quad_mesh(&UNIT, &BACK)],
            "renderers": [renderer("Quad", 1, 0, 1.0, 0.0)],
            "lightmapImages": true,
        }))
        .unwrap();
        let bin_req = serde_json::from_value(json!({
            "maxSize": 32, "padding": 2, "resolution": 8.0, "fixedSize": false,
            "scene": "10000000200000003000000040000000",
            "meshes": [mesh_bin],
            "renderers": [renderer("Quad", 1, 0, 1.0, 0.0)],
            "lightmapImages": true,
        }))
        .unwrap();
        let legacy_bake = bake(legacy_req, None).unwrap();
        let (bin_bake, bin_out) = bake_with_blob(bin_req, None, &blob, true).unwrap();
        assert_eq!(bin_bake["lightmaps"], legacy_bake["lightmaps"]);
        assert_eq!(bin_bake["placements"], legacy_bake["placements"]);
        let legacy_lm = base64::engine::general_purpose::STANDARD
            .decode(legacy_bake["images"][0].as_str().unwrap())
            .unwrap();
        let off = bin_bake["images"][0]["offset"].as_u64().unwrap() as usize;
        let len = bin_bake["images"][0]["len"].as_u64().unwrap() as usize;
        assert_eq!(&bin_out[off..off + len], legacy_lm.as_slice());

        // Out-of-bounds blob slice must fail loudly.
        let bad = BlobField::Slice {
            offset: blob.len(),
            len: 4,
        };
        assert!(bad.resolve(&blob, "oob").is_err());
    }
}
