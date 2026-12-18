//! Sprites defined by a texture's `TextureImporter` settings.
//!
//! A texture of type Sprite creates Sprite sub-assets next to its Texture2D (fileID 2800000):
//!
//! * **Single** / **Polygon** mode: one sprite covering the texture, fileID 21300000, named after the
//!   texture; pivot, border and outline from the importer's top-level fields and `spriteSheet`.
//! * **Multiple** mode: one sprite per `spriteSheet.sprites` entry. Its fileID is the entry's
//!   `internalID` (2019.3+), else the ID `spriteSheet.nameFileIdTable` gives its name (2022+), else
//!   the ID of its name in `internalIDToNameTable`/`fileIDToRecycleName` (older metas:
//!   21300000, 21300002, ...).
//!
//! Rects are in pixels of the *source* image with Unity's bottom-left origin, as authored.
//! [`SpriteDef::texture_rect`] is the same rect in the imported (possibly downscaled) texture.
//!
//! Tight meshes, the default physics shape and the texture rect are made at import from the
//! imported texture's alpha (or the custom outline) as Unity's sprite import makes them
//! ([`build_geometry`], [`crate::sprite_mesh`]); Full Rect quads are built by the runtime.
use crate::meta::{
    self, FileIdAllocator, FileIdSource, FileIdTable, boolean, class, float, int, polygons,
};
use crate::sprite_mesh::{self, SpriteMesh};
use serde::{Deserialize, Serialize};
use unbound_yaml::Value;

/// The fileID of the sprite of a Single or Polygon mode texture.
pub const SINGLE_SPRITE_FILE_ID: i64 = 21_300_000;

/// `spriteMode`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum SpriteMode {
    /// No sprites: `spriteMode: 0`, or a texture type other than Sprite.
    None,
    Single,
    Multiple,
    Polygon,
}

/// `spriteMeshType`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum SpriteMeshType {
    FullRect,
    Tight,
}

/// A rect in pixels, origin bottom-left.
#[derive(Debug, Clone, Copy, PartialEq, Default, Serialize, Deserialize)]
pub struct Rect {
    pub x: f32,
    pub y: f32,
    pub width: f32,
    pub height: f32,
}

/// The texture-wide sprite settings.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SpriteSettings {
    pub mode: SpriteMode,
    /// `spritePixelsToUnits`.
    pub pixels_per_unit: f32,
    /// `alignment` of a single sprite (see [`alignment_pivot`]).
    pub alignment: i32,
    /// `spritePivot`, used when `alignment` is 9 (custom).
    pub pivot: [f32; 2],
    /// `spriteBorder`: left, bottom, right, top in pixels.
    pub border: [f32; 4],
    pub mesh_type: SpriteMeshType,
    pub extrude: u32,
    /// `spriteGenerateFallbackPhysicsShape`.
    pub generate_physics_shape: bool,
    /// `spriteTessellationDetail` (-1: chosen from the outline's size).
    pub tessellation_detail: f32,
}

impl SpriteSettings {
    /// Reads the settings of a `TextureImporter` section; `is_sprite` is whether the texture type
    /// is Sprite (other types keep a `spriteMode` that Unity ignores).
    pub fn read(imp: &Value, is_sprite: bool) -> Self {
        let mode = match (is_sprite, int(imp, "spriteMode").unwrap_or(1)) {
            (false, _) | (true, 0) => SpriteMode::None,
            (true, 2) => SpriteMode::Multiple,
            (true, 3) => SpriteMode::Polygon,
            (true, _) => SpriteMode::Single,
        };
        Self {
            mode,
            pixels_per_unit: float(imp, "spritePixelsToUnits")
                .filter(|&p| p > 0.0)
                .unwrap_or(100.0),
            alignment: int(imp, "alignment").unwrap_or(0) as i32,
            pivot: meta::vec2(imp.get("spritePivot")).unwrap_or([0.5, 0.5]),
            border: meta::vec4(imp.get("spriteBorder")).unwrap_or_default(),
            mesh_type: match int(imp, "spriteMeshType").unwrap_or(1) {
                0 => SpriteMeshType::FullRect,
                _ => SpriteMeshType::Tight,
            },
            extrude: int(imp, "spriteExtrude").unwrap_or(1).clamp(0, 32) as u32,
            generate_physics_shape: boolean(imp, "spriteGenerateFallbackPhysicsShape")
                .unwrap_or(true),
            tessellation_detail: float(imp, "spriteTessellationDetail").unwrap_or(-1.0),
        }
    }
}

/// A Sprite sub-asset.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SpriteDef {
    pub file_id: i64,
    pub file_id_source: FileIdSource,
    pub name: String,
    /// In source-image pixels, origin bottom-left (as in the `.meta`).
    pub rect: Rect,
    /// `rect` in the imported texture's pixels (differs when the max-size clamp downscaled it).
    pub texture_rect: Rect,
    /// `alignment`: 0 center, 1 top-left, 2 top, 3 top-right, 4 left, 5 right, 6 bottom-left,
    /// 7 bottom, 8 bottom-right, 9 custom.
    pub alignment: i32,
    /// Normalized within `rect`, (0, 0) bottom-left.
    pub pivot: [f32; 2],
    /// Left, bottom, right, top, in source pixels.
    pub border: [f32; 4],
    /// Authored pixels per unit (source pixels).
    pub pixels_per_unit: f32,
    /// `Sprite.pixelsPerUnit` as Unity reports it: scaled with the texture so the sprite keeps its
    /// size in world units.
    pub texture_pixels_per_unit: f32,
    pub mesh_type: SpriteMeshType,
    pub extrude: u32,
    pub generate_physics_shape: bool,
    /// `tessellationDetail` of the entry (Multiple mode), else `spriteTessellationDetail`.
    #[serde(default)]
    pub tessellation_detail: f32,
    /// Custom outline polygons (Tight mesh), in pixels relative to the rect centre.
    pub outline: Vec<Vec<[f32; 2]>>,
    /// Custom physics shape polygons, in pixels relative to the rect centre.
    pub physics_shape: Vec<Vec<[f32; 2]>>,
    /// `spriteID` (a GUID string), when the meta has one.
    pub sprite_id: String,
    /// The authored mesh (Sprite Editor / Skinning Editor geometry), in imported-texture pixels from
    /// the rect's bottom-left; empty when the importer makes the mesh.
    #[serde(default)]
    pub vertices: Vec<[f32; 2]>,
    /// Triangles of `vertices`.
    #[serde(default)]
    pub indices: Vec<u32>,
    /// Per vertex of `vertices`, its skin weights (empty when the sprite is not skinned).
    #[serde(default)]
    pub weights: Vec<BoneWeightDef>,
    /// The sprite's bones (2D Animation), in imported-texture pixels.
    #[serde(default)]
    pub bones: Vec<SpriteBoneDef>,
    /// The sprite sheet's secondary textures (`spriteSheet.secondaryTextures`), shared by its sprites.
    #[serde(default)]
    pub secondary_textures: Vec<SecondaryTextureDef>,
    /// The Tight mesh made at import ([`build_geometry`]); `None`: a Full Rect quad.
    #[serde(default)]
    pub mesh: Option<SpriteMesh>,
    /// `Sprite.textureRect` (x, y, width, height) in imported-texture pixels.
    #[serde(default)]
    pub texture_rect_bounds: Option<[f32; 4]>,
    /// `Sprite.GetPhysicsShape`: the custom or generated physics shape in units from the pivot.
    #[serde(default)]
    pub physics: Vec<Vec<[f32; 2]>>,
}

/// A secondary texture of a sprite (`_NormalMap`, `_MaskTex`, ...): the shader property it binds and
/// the texture asset's GUID.
#[derive(Debug, Clone, PartialEq, Default, Serialize, Deserialize)]
pub struct SecondaryTextureDef {
    pub name: String,
    pub guid: String,
}

fn secondary_textures(v: Option<&Value>) -> Vec<SecondaryTextureDef> {
    let Some(seq) = v.and_then(Value::as_seq) else {
        return Vec::new();
    };
    seq.iter()
        .filter_map(|t| {
            let guid = t.get("texture")?.get("guid")?.as_str()?.to_string();
            let name = t
                .get("name")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string();
            (!name.is_empty() && !guid.is_empty()).then_some(SecondaryTextureDef { name, guid })
        })
        .collect()
}

/// A vertex's four bone influences (`weights` entries of a sprite's `.meta`).
#[derive(Debug, Clone, Copy, PartialEq, Default, Serialize, Deserialize)]
pub struct BoneWeightDef {
    pub weights: [f32; 4],
    pub bones: [i32; 4],
}

/// A sprite bone (`bones` entries): the root's position is in pixels from the rect's bottom-left,
/// a child's in its parent's space.
#[derive(Debug, Clone, PartialEq, Default, Serialize, Deserialize)]
pub struct SpriteBoneDef {
    pub name: String,
    pub guid: String,
    pub position: [f32; 3],
    pub rotation: [f32; 4],
    pub length: f32,
    pub parent_id: i32,
    /// RGBA packed as Unity writes it (`rgba`: red in the low byte).
    pub color: u32,
}

/// `indices`: 32-bit little-endian integers written as hex.
fn hex_indices(v: Option<&Value>) -> Vec<u32> {
    let Some(text) = v.and_then(Value::as_str) else {
        return Vec::new();
    };
    let bytes = text.trim().as_bytes();
    bytes
        .chunks_exact(8)
        .filter_map(|c| {
            let s = std::str::from_utf8(c).ok()?;
            let raw = u32::from_str_radix(s, 16).ok()?;
            Some(raw.swap_bytes())
        })
        .collect()
}

fn bone_weights(v: Option<&Value>) -> Vec<BoneWeightDef> {
    let Some(seq) = v.and_then(Value::as_seq) else {
        return Vec::new();
    };
    seq.iter()
        .map(|w| {
            let mut def = BoneWeightDef::default();
            for i in 0..4 {
                def.weights[i] = w
                    .get(&format!("weight[{i}]"))
                    .and_then(Value::as_f64)
                    .unwrap_or(0.0) as f32;
                def.bones[i] = w
                    .get(&format!("boneIndex[{i}]"))
                    .and_then(Value::as_i64)
                    .unwrap_or(0) as i32;
            }
            def
        })
        .collect()
}

fn sprite_bones(v: Option<&Value>, scale: [f32; 2]) -> Vec<SpriteBoneDef> {
    let Some(seq) = v.and_then(Value::as_seq) else {
        return Vec::new();
    };
    seq.iter()
        .map(|b| {
            let p = b.get("position");
            let r = b.get("rotation");
            SpriteBoneDef {
                name: b
                    .get("name")
                    .and_then(Value::as_str)
                    .unwrap_or_default()
                    .to_string(),
                guid: b
                    .get("guid")
                    .and_then(Value::as_str)
                    .unwrap_or_default()
                    .to_string(),
                position: [
                    p.and_then(|p| float(p, "x")).unwrap_or(0.0) * scale[0],
                    p.and_then(|p| float(p, "y")).unwrap_or(0.0) * scale[1],
                    p.and_then(|p| float(p, "z")).unwrap_or(0.0),
                ],
                rotation: meta::vec4(r).unwrap_or([0.0, 0.0, 0.0, 1.0]),
                length: float(b, "length").unwrap_or(0.0) * scale[0],
                parent_id: int(b, "parentId").unwrap_or(-1) as i32,
                color: int(b, "color.rgba").unwrap_or(0) as u32,
            }
        })
        .collect()
}

/// The pivot an `alignment` value stands for; `custom` for 9 (and unknown values).
pub fn alignment_pivot(alignment: i32, custom: [f32; 2]) -> [f32; 2] {
    match alignment {
        0 => [0.5, 0.5],
        1 => [0.0, 1.0],
        2 => [0.5, 1.0],
        3 => [1.0, 1.0],
        4 => [0.0, 0.5],
        5 => [1.0, 0.5],
        6 => [0.0, 0.0],
        7 => [0.5, 0.0],
        8 => [1.0, 0.0],
        _ => custom,
    }
}

fn rect(v: Option<&Value>) -> Option<Rect> {
    let v = v?;
    Some(Rect {
        x: float(v, "x")?,
        y: float(v, "y")?,
        width: float(v, "width")?,
        height: float(v, "height")?,
    })
}

/// The sprites of a `TextureImporter` section. `original` is the source image size, `imported`
/// the size of the imported texture.
pub fn read_sprites(
    imp: &Value,
    settings: &SpriteSettings,
    texture_name: &str,
    original: (u32, u32),
    imported: (u32, u32),
) -> Vec<SpriteDef> {
    let scale_f64 = [
        f64::from(imported.0) / f64::from(original.0.max(1)),
        f64::from(imported.1) / f64::from(original.1.max(1)),
    ];
    let scale = [scale_f64[0] as f32, scale_f64[1] as f32];
    let max_w = imported.0 as f32;
    let max_h = imported.1 as f32;
    let sheet = imp.get("spriteSheet");
    let sheet_field = |key: &str| sheet.and_then(|s| s.get(key));
    let make = |file_id,
                file_id_source,
                name: &str,
                rect: Rect,
                alignment,
                pivot,
                border,
                entry: Option<&Value>| {
        let field = |key: &str| entry.or(sheet).and_then(|e| e.get(key));
        // Compute downscaled texture_rect in f64 and clamp to imported bounds so IEEE-754
        // float32 rounding (e.g. 990 * (512f / 990f) = 512.00003) never overshoots texture size.
        let tx = ((f64::from(rect.x) * scale_f64[0]) as f32).clamp(0.0, max_w);
        let ty = ((f64::from(rect.y) * scale_f64[1]) as f32).clamp(0.0, max_h);
        let tw = ((f64::from(rect.width) * scale_f64[0]) as f32).clamp(0.0, (max_w - tx).max(0.0));
        let th = ((f64::from(rect.height) * scale_f64[1]) as f32).clamp(0.0, (max_h - ty).max(0.0));
        SpriteDef {
            file_id,
            file_id_source,
            name: name.to_string(),
            rect,
            texture_rect: Rect {
                x: tx,
                y: ty,
                width: tw,
                height: th,
            },
            alignment,
            pivot: alignment_pivot(alignment, pivot),
            border,
            pixels_per_unit: settings.pixels_per_unit,
            // Unity scales a downscaled sprite's pixelsPerUnit by the smaller axis ratio
            // `min(imported_w / original_w, imported_h / original_h)` so rounding the narrower side
            // (e.g. 33x1024 -> 17x512 at maxTextureSize 512) does not distort the sprite's PPU.
            texture_pixels_per_unit: settings.pixels_per_unit * scale[0].min(scale[1]),
            mesh_type: settings.mesh_type,
            extrude: settings.extrude,
            generate_physics_shape: settings.generate_physics_shape,
            tessellation_detail: entry
                .and_then(|e| float(e, "tessellationDetail"))
                .unwrap_or(settings.tessellation_detail),
            outline: polygons(field("outline")),
            physics_shape: polygons(field("physicsShape")),
            sprite_id: field("spriteID")
                .and_then(Value::as_str)
                .unwrap_or_default()
                .to_string(),
            vertices: field("vertices")
                .and_then(Value::as_seq)
                .unwrap_or_default()
                .iter()
                .filter_map(|p| meta::vec2(Some(p)))
                .map(|[x, y]| [x * scale[0], y * scale[1]])
                .collect(),
            indices: hex_indices(field("indices")),
            weights: bone_weights(field("weights")),
            bones: sprite_bones(field("bones"), scale),
            secondary_textures: secondary_textures(sheet_field("secondaryTextures")),
            mesh: None,
            texture_rect_bounds: None,
            physics: Vec::new(),
        }
    };

    match settings.mode {
        SpriteMode::None => Vec::new(),
        SpriteMode::Single | SpriteMode::Polygon => {
            let full = Rect {
                x: 0.0,
                y: 0.0,
                width: original.0 as f32,
                height: original.1 as f32,
            };
            vec![make(
                SINGLE_SPRITE_FILE_ID,
                FileIdSource::Fixed,
                texture_name,
                full,
                settings.alignment,
                settings.pivot,
                settings.border,
                None,
            )]
        }
        SpriteMode::Multiple => {
            let table = FileIdTable::read(imp);
            let name_table = sheet_field("nameFileIdTable").and_then(Value::as_map);
            let entries = sheet_field("sprites")
                .and_then(Value::as_seq)
                .unwrap_or_default();
            let mut ids = FileIdAllocator::new(&table);
            // IDs carried by the entries themselves are taken first, so a derived ID never
            // collides with one of them.
            let own: Vec<Option<i64>> = entries
                .iter()
                .map(|e| {
                    let name = e.get("name").and_then(Value::as_str).unwrap_or("");
                    int(e, "internalID")
                        .filter(|&id| id != 0)
                        .or_else(|| name_table.and_then(|t| t.get(name)).and_then(Value::as_i64))
                })
                .collect();
            own.iter().flatten().for_each(|&id| ids.reserve(id));
            let mut out = Vec::with_capacity(entries.len());
            for (entry, own) in entries.iter().zip(own) {
                let name = entry.get("name").and_then(Value::as_str).unwrap_or("");
                let (file_id, source) = match own {
                    Some(id) => (id, FileIdSource::Meta),
                    None => ids.id(class::SPRITE, name, None),
                };
                let Some(rect) = rect(entry.get("rect")) else {
                    continue;
                };
                out.push(make(
                    file_id,
                    source,
                    name,
                    rect,
                    int(entry, "alignment").unwrap_or(0) as i32,
                    meta::vec2(entry.get("pivot")).unwrap_or([0.5, 0.5]),
                    meta::vec4(entry.get("border")).unwrap_or_default(),
                    Some(entry),
                ));
            }
            out
        }
    }
}

/// Makes what Unity's sprite import makes from the imported texture: the Tight mesh, the texture
/// rect and the physics shape. `rgba` is the imported mip 0 (RGBA8, rows bottom-up; `None`: a
/// floating-point texture, whose alpha is not traced); `polygon`: Polygon sprite mode.
pub fn build_geometry(
    sprite: &mut SpriteDef,
    width: u32,
    height: u32,
    rgba: Option<&[u8]>,
    polygon: bool,
) {
    let r = sprite.texture_rect;
    let texture = sprite_mesh::Texture::whole(width as i32, height as i32, rgba);
    let geometry = sprite_mesh::sprite_geometry(
        &texture,
        &sprite_mesh::SpriteSource {
            rect: [r.x, r.y, r.width, r.height],
            pivot: sprite.pivot,
            pixels_per_unit: sprite.texture_pixels_per_unit,
            extrude: sprite.extrude,
            tight: sprite.mesh_type == SpriteMeshType::Tight,
            detail: sprite.tessellation_detail,
            outline: &sprite.outline,
            physics_shape: &sprite.physics_shape,
            generate_physics_shape: sprite.generate_physics_shape,
        },
        polygon,
    );
    sprite.mesh = geometry.mesh;
    sprite.texture_rect_bounds = Some(geometry.texture_rect);
    sprite.physics = geometry.physics;
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::texture::TextureSettings;

    fn sprites_of(meta: &str, original: (u32, u32), imported: (u32, u32)) -> Vec<SpriteDef> {
        let meta = unbound_yaml::parse_value(meta).unwrap();
        let settings = TextureSettings::read(&meta, "Standalone");
        read_sprites(
            meta::importer(&meta, "TextureImporter"),
            &settings.sprite,
            "Atlas",
            original,
            imported,
        )
    }

    const MULTIPLE_6000: &str = r#"fileFormatVersion: 2
guid: aa68192ef33b323e400536404a0298f3
TextureImporter:
  internalIDToNameTable:
  - first:
      213: -2413806693520163455
    second: Circle
  serializedVersion: 13
  spriteMode: 2
  spriteMeshType: 1
  alignment: 0
  spritePivot: {x: 0.5, y: 0.5}
  spritePixelsToUnits: 256
  spriteBorder: {x: 0, y: 0, z: 0, w: 0}
  textureType: 8
  spriteSheet:
    serializedVersion: 2
    sprites:
    - serializedVersion: 2
      name: Circle
      rect:
        serializedVersion: 2
        x: 0
        y: 0
        width: 256
        height: 256
      alignment: 7
      pivot: {x: 0.5, y: 0.5}
      border: {x: 1, y: 2, z: 3, w: 4}
      outline:
      - - {x: 33, y: 128}
        - {x: -33, y: 128}
        - {x: -95, y: 95}
      physicsShape: []
      spriteID: 18d3544e99f608ed0800000000000000
      internalID: -2413806693520163455
    - serializedVersion: 2
      name: Square
      rect:
        serializedVersion: 2
        x: 256
        y: 0
        width: 128
        height: 64
      alignment: 9
      pivot: {x: 0.25, y: 0.75}
      border: {x: 0, y: 0, z: 0, w: 0}
      spriteID: 28d3544e99f608ed0800000000000000
      internalID: 0
    nameFileIdTable:
      Circle: -2413806693520163455
      Square: 5555
"#;

    #[test]
    fn multiple_mode_uses_internal_ids() {
        let sprites = sprites_of(MULTIPLE_6000, (512, 256), (512, 256));
        assert_eq!(sprites.len(), 2);
        let circle = &sprites[0];
        assert_eq!(circle.file_id, -2413806693520163455);
        assert_eq!(circle.name, "Circle");
        assert_eq!(circle.rect.width, 256.0);
        assert_eq!(circle.pivot, [0.5, 0.0]); // alignment 7: bottom
        assert_eq!(circle.border, [1.0, 2.0, 3.0, 4.0]);
        assert_eq!(circle.pixels_per_unit, 256.0);
        assert_eq!(circle.mesh_type, SpriteMeshType::Tight);
        assert_eq!(
            circle.outline,
            vec![vec![[33.0, 128.0], [-33.0, 128.0], [-95.0, 95.0]]]
        );
        let square = &sprites[1];
        assert_eq!(square.file_id, 5555); // internalID 0: nameFileIdTable
        assert_eq!(square.pivot, [0.25, 0.75]);
        assert_eq!(square.rect.x, 256.0);
    }

    #[test]
    fn multiple_mode_reads_legacy_recycle_names() {
        let meta = r#"fileFormatVersion: 2
TextureImporter:
  fileIDToRecycleName:
    21300000: EmojiOne_0
    21300002: EmojiOne_1
  serializedVersion: 5
  spriteMode: 2
  spritePixelsToUnits: 100
  textureType: 8
  spriteSheet:
    serializedVersion: 2
    sprites:
    - serializedVersion: 2
      name: EmojiOne_1
      rect:
        serializedVersion: 2
        x: 0
        y: 0
        width: 128
        height: 128
      alignment: 0
      pivot: {x: 0.5, y: 0.5}
      border: {x: 0, y: 0, z: 0, w: 0}
    - serializedVersion: 2
      name: EmojiOne_0
      rect:
        serializedVersion: 2
        x: 128
        y: 0
        width: 128
        height: 128
      alignment: 0
      pivot: {x: 0.5, y: 0.5}
      border: {x: 0, y: 0, z: 0, w: 0}
    - serializedVersion: 2
      name: EmojiOne_New
      rect:
        serializedVersion: 2
        x: 256
        y: 0
        width: 128
        height: 128
      alignment: 0
      pivot: {x: 0.5, y: 0.5}
      border: {x: 0, y: 0, z: 0, w: 0}
"#;
        let sprites = sprites_of(meta, (512, 512), (256, 256));
        let ids: Vec<_> = sprites
            .iter()
            .map(|s| (s.name.as_str(), s.file_id))
            .collect();
        assert_eq!(
            ids,
            [
                ("EmojiOne_1", 21300002),
                ("EmojiOne_0", 21300000),
                ("EmojiOne_New", 21300004),
            ]
        );
        assert_eq!(sprites[2].file_id_source, FileIdSource::Derived);
        // Downscaled to half: texture rects and pixels per unit follow.
        assert_eq!(sprites[1].texture_rect.x, 64.0);
        assert_eq!(sprites[1].texture_rect.width, 64.0);
        assert_eq!(sprites[1].texture_pixels_per_unit, 50.0);
    }

    #[test]
    fn skinned_mesh_and_bones_are_read() {
        // As the 2D probe's limb.png.meta has them (two bones, a custom mesh, weights), the
        // texture imported at half size.
        let meta = "TextureImporter:\n  spriteMode: 1\n  spritePixelsToUnits: 32\n  textureType: 8\n  spriteSheet:\n    bones:\n    - name: upper\n      guid: 5c7d\n      position: {x: 16, y: 8, z: 0}\n      rotation: {x: 0, y: 0, z: 0.70710677, w: 0.70710677}\n      length: 56\n      parentId: -1\n      color:\n        serializedVersion: 2\n        rgba: 4278190335\n    vertices:\n    - {x: 0, y: 0}\n    - {x: 32, y: 64}\n    indices: 000000000100000003000000\n    weights:\n    - 'weight[0]': 0.5\n      'weight[1]': 0.5\n      'weight[2]': 0\n      'weight[3]': 0\n      'boneIndex[0]': 0\n      'boneIndex[1]': 1\n      'boneIndex[2]': 0\n      'boneIndex[3]': 0\n";
        let sprites = sprites_of(meta, (32, 128), (16, 64));
        let s = &sprites[0];
        assert_eq!(s.vertices, vec![[0.0, 0.0], [16.0, 32.0]]);
        assert_eq!(s.indices, vec![0, 1, 3]);
        assert_eq!(
            s.weights,
            vec![BoneWeightDef {
                weights: [0.5, 0.5, 0.0, 0.0],
                bones: [0, 1, 0, 0]
            }]
        );
        assert_eq!(s.bones.len(), 1);
        let b = &s.bones[0];
        assert_eq!((b.name.as_str(), b.guid.as_str()), ("upper", "5c7d"));
        assert_eq!(b.position, [8.0, 4.0, 0.0]);
        assert_eq!(b.rotation, [0.0, 0.0, 0.70710677, 0.70710677]);
        assert_eq!((b.length, b.parent_id, b.color), (28.0, -1, 4278190335));
    }

    #[test]
    fn single_mode_covers_the_texture() {
        let meta = "TextureImporter:\n  spriteMode: 1\n  alignment: 9\n  spritePivot:\n    x: 0.1\n    y: 0.2\n  spriteBorder:\n    x: 5\n    y: 6\n    z: 7\n    w: 8\n  spritePixelsToUnits: 32\n  spriteMeshType: 0\n  textureType: 8\n";
        let sprites = sprites_of(meta, (300, 200), (300, 200));
        assert_eq!(sprites.len(), 1);
        let s = &sprites[0];
        assert_eq!(s.file_id, SINGLE_SPRITE_FILE_ID);
        assert_eq!(s.name, "Atlas");
        assert_eq!(
            s.rect,
            Rect {
                x: 0.0,
                y: 0.0,
                width: 300.0,
                height: 200.0
            }
        );
        assert_eq!(s.pivot, [0.1, 0.2]);
        assert_eq!(s.border, [5.0, 6.0, 7.0, 8.0]);
        assert_eq!(s.pixels_per_unit, 32.0);
        assert_eq!(s.mesh_type, SpriteMeshType::FullRect);
    }

    #[test]
    fn non_sprite_types_have_no_sprites() {
        let meta = "TextureImporter:\n  spriteMode: 1\n  textureType: 0\n";
        assert!(sprites_of(meta, (64, 64), (64, 64)).is_empty());
    }

    #[test]
    fn downscaled_sprite_texture_rect_never_exceeds_imported_bounds() {
        // 990 * (512.0f32 / 990.0f32) == 512.00003f32 in float32; texture_rect must stay <= 512.
        let meta = "TextureImporter:\n  spriteMode: 1\n  textureType: 8\n";
        let sprites = sprites_of(meta, (990, 804), (512, 416));
        assert_eq!(sprites.len(), 1);
        let tr = sprites[0].texture_rect;
        assert!(tr.x >= 0.0 && tr.y >= 0.0);
        assert!(
            tr.x + tr.width <= 512.0,
            "xMax {} exceeded imported width 512",
            tr.x + tr.width
        );
        assert!(
            tr.y + tr.height <= 416.0,
            "yMax {} exceeded imported height 416",
            tr.y + tr.height
        );
        assert_eq!(tr.width, 512.0);
        assert_eq!(tr.height, 416.0);
    }

    #[test]
    fn downscaled_narrow_odd_sprite_uses_min_axis_scale_for_pixels_per_unit() {
        let meta =
            "TextureImporter:\n  spriteMode: 1\n  spritePixelsToUnits: 100\n  textureType: 8\n";
        // Narrow odd width downscaled to maxTextureSize 512: 33x1024 -> 17x512.
        // scale_x = 17/33 (~0.51515), scale_y = 512/1024 (0.5) -> PPU uses min(scale_x, scale_y) = 50.
        let tall = sprites_of(meta, (33, 1024), (17, 512));
        assert_eq!(tall.len(), 1);
        assert_eq!(tall[0].texture_pixels_per_unit, 50.0);

        // Transposed orientation: 1024x33 -> 512x17 -> still min(0.5, 17/33) = 0.5 -> PPU 50.
        let wide = sprites_of(meta, (1024, 33), (512, 17));
        assert_eq!(wide.len(), 1);
        assert_eq!(wide[0].texture_pixels_per_unit, 50.0);

        // Control: unscaled texture keeps authored PPU.
        let unscaled = sprites_of(meta, (33, 1024), (33, 1024));
        assert_eq!(unscaled[0].texture_pixels_per_unit, 100.0);
    }
}
