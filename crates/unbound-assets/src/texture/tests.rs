use super::*;

fn settings(meta: &str, target: &str) -> TextureSettings {
    TextureSettings::read(&unbound_yaml::parse_value(meta).unwrap(), target)
}

/// A Unity 6000.0 meta (serializedVersion 13), trimmed.
const META_6000: &str = r#"fileFormatVersion: 2
guid: aa68192ef33b323e400536404a0298f3
TextureImporter:
  internalIDToNameTable: []
  serializedVersion: 13
  mipmaps:
    mipMapMode: 0
    enableMipMap: 1
    sRGBTexture: 0
    linearTexture: 0
  isReadable: 1
  maxTextureSize: 2048
  textureSettings:
    serializedVersion: 2
    filterMode: 0
    aniso: 4
    mipBias: 0.5
    wrapU: 1
    wrapV: 0
    wrapW: 2
  nPOTScale: 3
  alphaUsage: 2
  alphaIsTransparency: 1
  textureType: 0
  textureShape: 1
  platformSettings:
  - serializedVersion: 3
    buildTarget: DefaultTexturePlatform
    maxTextureSize: 4096
    resizeAlgorithm: 1
    overridden: 0
  - serializedVersion: 3
    buildTarget: Standalone
    maxTextureSize: 512
    resizeAlgorithm: 0
    overridden: 0
  - serializedVersion: 3
    buildTarget: Android
    maxTextureSize: 256
    resizeAlgorithm: 0
    overridden: 1
"#;

#[test]
fn reads_6000_settings() {
    let s = settings(META_6000, "Standalone");
    assert_eq!(s.texture_type, TextureType::Default);
    assert_eq!(s.shape, TextureShape::Texture2D);
    assert!(!s.srgb);
    assert!(s.mipmaps);
    assert!(s.is_readable);
    assert_eq!(s.alpha_source, AlphaSource::FromGrayScale);
    assert!(s.alpha_is_transparency);
    assert_eq!(s.npot_scale, NpotScale::ToSmaller);
    assert_eq!(
        (s.wrap_u, s.wrap_v, s.wrap_w),
        (WrapMode::Clamp, WrapMode::Repeat, WrapMode::Mirror)
    );
    assert_eq!(s.filter, FilterMode::Point);
    assert_eq!(s.aniso, 4);
    assert_eq!(s.mip_bias, 0.5);
    // Standalone is not overridden: the default platform entry applies (not the legacy 2048).
    assert_eq!(s.max_size, 4096);
    assert_eq!(s.resize_algorithm, ResizeAlgorithm::Bilinear);
    // Android is overridden.
    let android = settings(META_6000, "Android");
    assert_eq!(android.max_size, 256);
    assert_eq!(android.resize_algorithm, ResizeAlgorithm::Mitchell);
}

/// A Unity 5.4 meta (serializedVersion 2): `linearTexture`, `wrapMode`, `-1` defaults,
/// `buildTargetSettings`.
const META_54: &str = r#"fileFormatVersion: 2
guid: b93330fc8ea08407dbc514b5101afa14
TextureImporter:
  fileIDToRecycleName: {}
  serializedVersion: 2
  mipmaps:
    mipMapMode: 0
    enableMipMap: 0
    linearTexture: 1
    correctGamma: 0
  isReadable: 0
  grayScaleToAlpha: 1
  maxTextureSize: 1024
  textureSettings:
    filterMode: -1
    aniso: -1
    mipBias: -1
    wrapMode: -1
  nPOTScale: 1
  spriteMode: 0
  textureType: 2
  buildTargetSettings:
  - buildTarget: Standalone
    maxTextureSize: 128
    textureFormat: -1
"#;

#[test]
fn reads_legacy_settings() {
    let s = settings(META_54, "Android");
    assert_eq!(s.texture_type, TextureType::Gui);
    assert!(!s.srgb);
    assert!(!s.mipmaps);
    assert_eq!(s.alpha_source, AlphaSource::FromGrayScale);
    // GUI textures are never NPOT-scaled and clamp by default.
    assert_eq!(s.npot_scale, NpotScale::None);
    assert_eq!(s.wrap_u, WrapMode::Clamp);
    assert_eq!(s.filter, FilterMode::Bilinear);
    assert_eq!(s.aniso, 1);
    assert_eq!(s.mip_bias, 0.0);
    assert_eq!(s.max_size, 1024);
    // `buildTargetSettings` lists overridden targets only.
    assert_eq!(settings(META_54, "Standalone").max_size, 128);
}

/// A GUI texture's serializedVersion 13 .meta without wrap keys repeats (tests/projects/importermeta
/// change.GuiNoWrap), and so does a sprite's of no serialized version (tests/projects/spritemeta
/// texture/Bare); `-1` and older sections without them keep the type's default (Clamp for the UI
/// types, `reads_legacy_settings`).
#[test]
fn a_missing_wrap_key_repeats_for_every_type() {
    let gui = "TextureImporter:\n  serializedVersion: 13\n  textureSettings:\n    serializedVersion: 2\n    filterMode: 1\n  textureType: 2\n";
    let s = settings(gui, "Standalone");
    assert_eq!(s.texture_type, TextureType::Gui);
    assert_eq!(
        (s.wrap_u, s.wrap_v, s.wrap_w),
        (WrapMode::Repeat, WrapMode::Repeat, WrapMode::Repeat)
    );
    let auto = gui.replace("    filterMode: 1\n", "    filterMode: 1\n    wrapU: -1\n");
    assert_eq!(settings(&auto, "Standalone").wrap_u, WrapMode::Clamp);
    let older = gui.replace("serializedVersion: 13", "serializedVersion: 12");
    assert_eq!(settings(&older, "Standalone").wrap_u, WrapMode::Clamp);
    let sprite = "TextureImporter:\n  textureType: 8\n  spriteMode: 1\n";
    let s = settings(sprite, "Standalone");
    assert_eq!(s.texture_type, TextureType::Sprite);
    assert_eq!(
        (s.wrap_u, s.wrap_v, s.wrap_w),
        (WrapMode::Repeat, WrapMode::Repeat, WrapMode::Repeat)
    );
}

/// Texture settings without their own serialized version are of version 1: their `wrapMode` is
/// every axis's, their per-axis keys are not read, whatever the section's version or the type
/// (tests/projects/spritemeta texture/KeepWrap, KeepWrapMode, KeepDefaultWrap, CurrentWrap,
/// CurrentWrapMode); settings of version 2 read each axis (KeepWrapV2).
#[test]
fn unversioned_texture_settings_wrap_by_their_wrap_mode() {
    let wraps = |meta: &str| {
        let s = settings(meta, "Standalone");
        (s.wrap_u, s.wrap_v, s.wrap_w, s.filter)
    };
    let sprite = "TextureImporter:\n  textureType: 8\n  spriteMode: 1\n  textureSettings:\n";
    let (r, c, b, p) = (
        WrapMode::Repeat,
        WrapMode::Clamp,
        FilterMode::Bilinear,
        FilterMode::Point,
    );
    assert_eq!(wraps(&format!("{sprite}    wrapU: 1\n")), (r, r, r, b));
    assert_eq!(
        wraps(&format!("{sprite}    filterMode: 0\n    wrapMode: 1\n")),
        (c, c, c, p)
    );
    assert_eq!(
        wraps(&format!(
            "{sprite}    serializedVersion: 2\n    filterMode: 0\n    wrapU: 1\n"
        )),
        (c, r, r, p)
    );
    let current =
        "TextureImporter:\n  serializedVersion: 13\n  textureType: 0\n  textureSettings:\n";
    assert_eq!(
        wraps(&format!("{current}    filterMode: 0\n    wrapU: 1\n")),
        (r, r, r, p)
    );
    assert_eq!(wraps(&format!("{current}    wrapMode: 1\n")), (c, c, c, b));
    assert_eq!(
        wraps("TextureImporter:\n  textureType: 0\n  textureSettings:\n    wrapU: 1\n"),
        (r, r, r, b)
    );
}

#[test]
fn defaults_without_a_meta() {
    let s = TextureSettings::default();
    assert_eq!(s.texture_type, TextureType::Default);
    assert!(s.srgb && s.mipmaps && !s.is_readable);
    assert_eq!(s.npot_scale, NpotScale::ToNearest);
    assert_eq!(s.max_size, 2048);
    assert_eq!(s.wrap_u, WrapMode::Repeat);
    assert_eq!(s.sprite.mode, crate::SpriteMode::None);
}

#[test]
fn normal_maps_are_linear() {
    let s = settings(
        "TextureImporter:\n  mipmaps:\n    sRGBTexture: 1\n  textureType: 1\n",
        "Standalone",
    );
    assert_eq!(s.texture_type, TextureType::NormalMap);
    assert!(!s.srgb);
}

#[test]
fn npot_scaling() {
    use NpotScale::*;
    assert_eq!(npot_size(256, 128, ToNearest), (256, 128));
    assert_eq!(npot_size(300, 100, None), (300, 100));
    assert_eq!(npot_size(300, 100, ToNearest), (256, 128));
    assert_eq!(npot_size(384, 96, ToNearest), (512, 128)); // ties go up
    assert_eq!(npot_size(300, 100, ToLarger), (512, 128));
    assert_eq!(npot_size(300, 100, ToSmaller), (256, 64));
    assert_eq!(npot_size(1, 3, ToSmaller), (1, 2));
}

#[test]
fn max_size_fit() {
    assert_eq!(fit_max_size(1024, 512, 2048), (1024, 512));
    assert_eq!(fit_max_size(4096, 2048, 1024), (1024, 512));
    assert_eq!(fit_max_size(2688, 1242, 2048), (2048, 946));
    assert_eq!(fit_max_size(1242, 2688, 1024), (473, 1024));
    assert_eq!(fit_max_size(5000, 2, 32), (32, 1));
}

fn png(width: u32, height: u32, pixel: impl Fn(u32, u32) -> [u8; 4]) -> Vec<u8> {
    let image = image::RgbaImage::from_fn(width, height, |x, y| image::Rgba(pixel(x, y)));
    let mut out = std::io::Cursor::new(Vec::new());
    image.write_to(&mut out, image::ImageFormat::Png).unwrap();
    out.into_inner()
}

#[test]
fn imports_bottom_up_with_mips() {
    // Top row red, bottom row blue.
    let bytes = png(4, 2, |_, y| {
        if y == 0 {
            [255, 0, 0, 255]
        } else {
            [0, 0, 255, 255]
        }
    });
    let meta =
        unbound_yaml::parse_value("TextureImporter:\n  nPOTScale: 0\n  textureCompression: 0\n")
            .unwrap();
    let tex = TextureImporter::default()
        .import(Path::new("Assets/a.png"), &bytes, &meta)
        .unwrap();
    assert_eq!((tex.width, tex.height), (4, 2));
    assert_eq!(tex.name, "a");
    assert_eq!(tex.mips.len(), 3); // 4x2, 2x1, 1x1
    assert_eq!(
        tex.mips
            .iter()
            .map(|m| (m.width, m.height))
            .collect::<Vec<_>>(),
        [(4, 2), (2, 1), (1, 1)]
    );
    // Row 0 is the bottom row.
    assert_eq!(&tex.mips[0].data[..4], &[0, 0, 255, 255]);
    assert_eq!(&tex.mips[0].data[16..20], &[255, 0, 0, 255]);
    // sRGB-correct average of red and blue: linear 0.5 encodes to 188, not 128.
    assert_eq!(&tex.mips[1].data[..4], &[188, 0, 188, 255]);
    assert!(!tex.has_alpha);
    assert!(tex.sprites.is_empty());
}

#[test]
fn downscales_to_max_size_and_keeps_original_size() {
    let bytes = png(64, 32, |x, _| [x as u8 * 4, 0, 0, 255]);
    let meta = unbound_yaml::parse_value(
        "TextureImporter:\n  mipmaps:\n    enableMipMap: 0\n  maxTextureSize: 32\n  textureType: 8\n  spriteMode: 1\n",
    )
    .unwrap();
    let tex = TextureImporter::default()
        .import(Path::new("s.png"), &bytes, &meta)
        .unwrap();
    assert_eq!((tex.width, tex.height), (32, 16));
    assert_eq!((tex.original_width, tex.original_height), (64, 32));
    assert_eq!(tex.mips.len(), 1);
    let sprite = tex.sprite(crate::sprite::SINGLE_SPRITE_FILE_ID).unwrap();
    assert_eq!(sprite.rect.width, 64.0);
    assert_eq!(sprite.texture_rect.width, 32.0);
}

#[test]
fn alpha_source_none_is_opaque_and_dilation_fills_transparent_colour() {
    // A 3x1 image: opaque green, transparent black, transparent black.
    let bytes = png(3, 1, |x, _| {
        if x == 0 {
            [0, 255, 0, 255]
        } else {
            [0, 0, 0, 0]
        }
    });
    let dilated = TextureImporter::default()
        .import(
            Path::new("d.png"),
            &bytes,
            &unbound_yaml::parse_value(
                "TextureImporter:\n  mipmaps:\n    enableMipMap: 0\n  nPOTScale: 0\n  alphaIsTransparency: 1\n",
            )
            .unwrap(),
        )
        .unwrap();
    // The jump flood takes max(w, h) / 2 = 1 step here: the texel next to the visible
    // one takes its colour, the one two texels away is never reached and keeps its own.
    assert_eq!(
        dilated.mips[0].data,
        [0, 255, 0, 255, 0, 255, 0, 0, 0, 0, 0, 0]
    );
    assert!(dilated.has_alpha);

    let opaque = TextureImporter::default()
        .import(
            Path::new("d.png"),
            &bytes,
            &unbound_yaml::parse_value(
                "TextureImporter:\n  mipmaps:\n    enableMipMap: 0\n  nPOTScale: 0\n  alphaUsage: 0\n",
            )
            .unwrap(),
        )
        .unwrap();
    assert_eq!(
        opaque.mips[0].data,
        [0, 255, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255]
    );
    assert!(!opaque.has_alpha);
}

#[test]
fn decodes_color_mapped_tga() {
    // 2x2, RLE colour-mapped (type 9), 8-bit indices into a 24-bit BGR palette, bottom-up rows:
    // bottom row red, red; top row blue, green.
    let mut tga = vec![0, 1, 9, 0, 0, 3, 0, 24, 0, 0, 0, 0, 2, 0, 2, 0, 8, 0];
    tga.extend_from_slice(&[
        0, 0, 255, /* red */ 0, 255, 0, /* green */ 255, 0, 0, /* blue */
    ]);
    tga.extend_from_slice(&[0x81, 0]); // run of 2 × red
    tga.extend_from_slice(&[0x01, 2, 1]); // raw: blue, green
    let meta = unbound_yaml::parse_value(
        "TextureImporter:\n  textureCompression: 0\n  mipmaps:\n    enableMipMap: 0\n",
    )
    .unwrap();
    let tex = TextureImporter::default()
        .import(Path::new("c.tga"), &tga, &meta)
        .unwrap();
    // Unity's order is bottom-up too.
    assert_eq!(
        tex.mips[0].data,
        [
            255, 0, 0, 255, 255, 0, 0, 255, 0, 0, 255, 255, 0, 255, 0, 255
        ]
    );
}

#[test]
fn settings_hash_tracks_settings() {
    let a = settings(META_6000, "Standalone");
    let b = settings(META_6000, "Android");
    assert_eq!(a.hash(), settings(META_6000, "Standalone").hash());
    assert_ne!(a.hash(), b.hash());
}

/// A 6:1 strip imports as six faces in Unity's order (+X, -X, +Y, -Y, +Z, -Z), each with its mips.
#[test]
fn a_strip_imports_as_a_cubemap() {
    let colors: [[u8; 4]; 6] = [
        [255, 0, 0, 255],
        [0, 255, 0, 255],
        [0, 0, 255, 255],
        [255, 255, 0, 255],
        [0, 255, 255, 255],
        [255, 0, 255, 255],
    ];
    let (w, h) = (24u32, 4u32);
    let mut img = image::RgbaImage::new(w, h);
    for (x, _, p) in img.enumerate_pixels_mut() {
        *p = image::Rgba(colors[(x / 4) as usize]);
    }
    let mut png = Vec::new();
    img.write_to(&mut std::io::Cursor::new(&mut png), image::ImageFormat::Png)
        .unwrap();
    let meta = unbound_yaml::parse_value("TextureImporter:\n  textureShape: 2\n  generateCubemap: 6\n  mipmaps:\n    sRGBTexture: 0\n").unwrap();
    let tex = TextureImporter::default()
        .import(Path::new("Sky.png"), &png, &meta)
        .unwrap();
    assert_eq!((tex.width, tex.height, tex.layers), (4, 4, 6));
    assert_eq!(tex.mips.len(), 18); // 4x4, 2x2, 1x1 per face
    for (face, color) in colors.iter().enumerate() {
        assert_eq!(&tex.mips[face * 3].data[..4], color, "face {face}");
        assert_eq!(
            &tex.mips[face * 3 + 2].data[..4],
            color,
            "face {face}'s last mip"
        );
    }
}

/// A byte strip of one colour per face (faces 8 texels wide), imported as a cubemap.
fn byte_cube(convolution: i32, srgb: i32, mipmaps: i32) -> ImportedTexture {
    let colors = [
        [200u8, 30, 10, 255],
        [20, 180, 40, 255],
        [10, 20, 220, 255],
        [240, 240, 10, 255],
        [10, 230, 230, 255],
        [128, 64, 200, 255],
    ];
    let bytes = png(48, 8, |x, _| colors[(x / 8) as usize]);
    let meta = unbound_yaml::parse_value(&format!(
        "TextureImporter:\n  textureShape: 2\n  generateCubemap: 6\n  cubemapConvolution: {convolution}\n  mipmaps:\n    enableMipMap: {mipmaps}\n    sRGBTexture: {srgb}\n"
    ))
    .unwrap();
    TextureImporter::default()
        .import(Path::new("Cube.png"), &bytes, &meta)
        .unwrap()
}

/// Specular convolution of byte faces keeps bytes (and the sRGB setting), mip 0 unchanged, a
/// uniform face uniform deep inside; without mipmaps nothing is convolved.
#[test]
fn convolved_byte_cubes_stay_bytes() {
    for srgb in [0, 1] {
        let plain = byte_cube(0, srgb, 1);
        let tex = byte_cube(1, srgb, 1);
        assert_eq!(
            (tex.format, tex.srgb, tex.mips.len()),
            (TextureFormat::Rgba8, srgb == 1, 6 * 4)
        );
        for face in 0..6 {
            assert_eq!(
                tex.mips[face * 4].data,
                plain.mips[face * 4].data,
                "mip 0 of face {face}"
            );
        }
        // Convolved mips mix neighbouring faces: the corner texel of +Z's mip 1 differs from the
        // box-filtered one.
        let corner = &tex.mips[4 * 4 + 1].data;
        assert_ne!(&corner[..3], &plain.mips[4 * 4 + 1].data[..3]);
        assert!(
            tex.mips
                .iter()
                .all(|m| m.data.chunks(4).all(|p| p[3] == 255))
        );
    }
    let flat = byte_cube(1, 1, 0);
    assert_eq!(flat.mips.len(), 6);
    assert_eq!(flat.mips[0].data, byte_cube(0, 1, 0).mips[0].data);
}

/// An infinite texel spreads as infinity, never as NaN: reads of zero weight (a level or a
/// bilinear neighbour) leave it out.
#[test]
fn an_infinite_texel_never_turns_into_nan() {
    let size = 16u32;
    let mut data = Vec::new();
    for y in 0..size {
        for x in 0..size * 6 {
            let v = if x == 4 * size + 8 && y == 8 {
                f32::INFINITY
            } else {
                0.5
            };
            data.extend([v, v, v, 1.0].iter().flat_map(|c| c.to_le_bytes()));
        }
    }
    let image = Image {
        width: size * 6,
        height: size,
        format: TextureFormat::Rgba32F,
        data,
    };
    let chains = specular::convolve(&cubemap::faces(&image, cubemap::Layout::HorizontalStrip, 0));
    let values = || {
        chains.iter().flatten().flat_map(|m| {
            m.data
                .chunks(4)
                .map(|c| f32::from_le_bytes(c.try_into().unwrap()))
        })
    };
    assert!(values().all(|v| !v.is_nan()));
    assert!(values().any(f32::is_infinite));
}

/// In a gamma project an HDR cube is gamma-encoded, also a convolved one too small to convolve
/// (one-texel faces).
#[test]
fn a_gamma_projects_hdr_cube_is_encoded_whatever_its_size() {
    for size in [1u32, 4] {
        let value = 0.25f32;
        let data: Vec<u8> = (0..size * size * 6)
            .flat_map(|_| [value, value, value, 1.0])
            .flat_map(f32::to_le_bytes)
            .collect();
        let mut exr = Vec::new();
        let img = image::Rgba32FImage::from_raw(
            size * 6,
            size,
            data.chunks(4)
                .map(|c| f32::from_le_bytes(c.try_into().unwrap()))
                .collect(),
        )
        .unwrap();
        image::DynamicImage::ImageRgba32F(img)
            .write_to(
                &mut std::io::Cursor::new(&mut exr),
                image::ImageFormat::OpenExr,
            )
            .unwrap();
        let meta = unbound_yaml::parse_value("TextureImporter:\n  textureShape: 2\n  generateCubemap: 6\n  cubemapConvolution: 1\n  mipmaps:\n    sRGBTexture: 1\n").unwrap();
        let importer = TextureImporter {
            gamma: true,
            ..TextureImporter::default()
        };
        let tex = importer.import(Path::new("Cube.exr"), &exr, &meta).unwrap();
        let first = f32::from_le_bytes(tex.mips[0].data[..4].try_into().unwrap());
        assert!((first - 0.537).abs() < 0.01, "{size}: {first}");
    }
}

/// A cubemap's faces are stored as the target stores a 2D texture of the face size (Standalone:
/// DXT1 for opaque bytes, BC6H for floats), each face's blocks compressed with its rows
/// top-down, as the GPU addresses a face, its decoded pixels bottom-up again
/// (tests/projects/cubecompression).
#[test]
fn cubemap_faces_are_compressed_top_down() {
    let measured = unbound_compat::TextureCompressionRules::for_version(
        unbound_compat::UnityVersion::new(6000, 0, 71),
    );
    let importer = TextureImporter {
        compress: false,
        project: ProjectCompression {
            encoders: measured,
            ..ProjectCompression::default()
        },
        ..TextureImporter::default()
    };
    // Faces 8 texels square, the top half (first rows of the file) red, the bottom half blue.
    let (top, bottom) = ([250u8, 0, 0, 255], [0u8, 0, 250, 255]);
    let bytes = png(48, 8, |_, y| if y < 4 { top } else { bottom });
    let meta = unbound_yaml::parse_value("TextureImporter:\n  textureShape: 2\n  generateCubemap: 6\n  mipmaps:\n    enableMipMap: 0\n    sRGBTexture: 0\n  textureCompression: 1\n").unwrap();
    let tex = importer
        .import(Path::new("Cube.png"), &bytes, &meta)
        .unwrap();
    assert_eq!(tex.reported_format(), Some(BlockFormat::Bc1.unity_format()));
    let blocks = tex.blocks.as_ref().unwrap();
    assert_eq!(blocks.mips.len(), 6);
    let near = |texel: &[u8], expected: [u8; 4]| {
        texel.iter().zip(expected).all(|(&a, b)| a.abs_diff(b) <= 8)
    };
    for face in 0..6 {
        let decoded = bcn::decode_level(BlockFormat::Bc1, &blocks.mips[face], 8, 8);
        // The blocks' first row is the face's top; the pixels' first row its bottom.
        assert!(
            near(&decoded[..4], top),
            "face {face} blocks: {:?}",
            &decoded[..4]
        );
        assert!(
            near(&tex.mips[face].data[..4], bottom),
            "face {face} pixels"
        );
        assert!(
            near(&tex.mips[face].data[7 * 8 * 4..7 * 8 * 4 + 4], top),
            "face {face} pixels"
        );
    }
    // A 2D texture of the same strip keeps its rows bottom-up in its blocks.
    let flat = unbound_yaml::parse_value("TextureImporter:\n  mipmaps:\n    enableMipMap: 0\n    sRGBTexture: 0\n  textureCompression: 1\n  nPOTScale: 0\n").unwrap();
    let tex = importer
        .import(Path::new("Strip.png"), &bytes, &flat)
        .unwrap();
    let decoded = bcn::decode_level(
        BlockFormat::Bc1,
        &tex.blocks.as_ref().unwrap().mips[0],
        48,
        8,
    );
    assert!(near(&decoded[..4], bottom));

    // Crunch-compressed cubemaps are unmeasured: their pixels stay uncompressed, with a warning.
    let crunched = unbound_yaml::parse_value("TextureImporter:\n  textureShape: 2\n  generateCubemap: 6\n  mipmaps:\n    enableMipMap: 0\n    sRGBTexture: 0\n  textureCompression: 1\n  crunchedCompression: 1\n").unwrap();
    let tex = importer
        .import(Path::new("Crunched.png"), &bytes, &crunched)
        .unwrap();
    assert!(tex.blocks.is_none() && tex.crunched.is_none());
    assert!(
        tex.approximation
            .as_deref()
            .unwrap()
            .contains("Crunch-compressed cubemaps")
    );
    assert!(near(&tex.mips[0].data[..4], bottom));

    // Faces that are not a multiple of 4 texels are unmeasured: uncompressed, with the warning
    // (faces are powers of two, tests/projects/cubemapimport: 2 texels here).
    let odd = png(12, 2, |_, y| if y < 1 { top } else { bottom });
    let unscaled = unbound_yaml::parse_value("TextureImporter:\n  textureShape: 2\n  generateCubemap: 6\n  nPOTScale: 0\n  mipmaps:\n    enableMipMap: 0\n    sRGBTexture: 0\n  textureCompression: 1\n").unwrap();
    let tex = importer
        .import(Path::new("Odd.png"), &odd, &unscaled)
        .unwrap();
    assert_eq!(tex.width, 2);
    assert!(tex.blocks.is_none());
    assert!(
        tex.approximation
            .as_deref()
            .unwrap()
            .contains("not a multiple of 4")
    );

    // Floats: BC6H, the pixels kept as they were.
    let data: Vec<f32> = (0..48 * 8)
        .flat_map(|i| [(i % 7) as f32 * 0.75, 1.5, 0.25, 1.0])
        .collect();
    let mut exr = Vec::new();
    image::DynamicImage::ImageRgba32F(image::Rgba32FImage::from_raw(48, 8, data).unwrap())
        .write_to(
            &mut std::io::Cursor::new(&mut exr),
            image::ImageFormat::OpenExr,
        )
        .unwrap();
    let meta = unbound_yaml::parse_value("TextureImporter:\n  textureShape: 2\n  generateCubemap: 6\n  mipmaps:\n    enableMipMap: 1\n  textureCompression: 1\n").unwrap();
    let tex = importer.import(Path::new("Cube.exr"), &exr, &meta).unwrap();
    assert_eq!(
        tex.reported_format(),
        Some(BlockFormat::Bc6h.unity_format())
    );
    assert_eq!(tex.blocks.as_ref().unwrap().mips.len(), 6 * 4);
}

/// The baked reflection of tests/projects/baked (a 384x64 EXR, glossy convolution) imports as a
/// 64 cubemap of floats, every mip finite. BakedSetup sets the probe resolution to 64.
#[test]
fn a_baked_reflection_imports_as_a_convolved_cubemap() {
    let file = Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("../../tests/projects/baked/Assets/Scenes/Baked/ReflectionProbe-0.exr");
    let bytes = std::fs::read(&file).unwrap();
    let meta = unbound_yaml::parse_value(
        &std::fs::read_to_string(file.with_extension("exr.meta")).unwrap(),
    )
    .unwrap();
    let started = std::time::Instant::now();
    let tex = TextureImporter::default()
        .import(&file, &bytes, &meta)
        .unwrap();
    eprintln!("imported in {:?}", started.elapsed());
    assert_eq!(
        (tex.width, tex.layers, tex.format),
        (64, 6, TextureFormat::Rgba32F)
    );
    assert_eq!(tex.mips.len(), 6 * 7);
    for mip in &tex.mips {
        assert!(
            mip.data
                .as_chunks::<4>()
                .0
                .iter()
                .all(|c| f32::from_le_bytes(*c).is_finite())
        );
    }
}

/// Float lightmaps and HDR cubemaps take the build target's encoding (tests/projects/
/// lightmapencoding): Android's default stores the lightmap as double LDR bytes, RGB24, in
/// either project colour space; a Normal-quality cubemap stores every convolved level as RGBM
/// bytes; Standalone's default keeps floats.
#[test]
fn lightmaps_and_hdr_cubemaps_take_the_targets_encoding() {
    use unbound_compat::{LightingEncodings, UnityVersion};
    let read = |path: &str| {
        let file = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects")
            .join(path);
        let meta = unbound_yaml::parse_value(
            &std::fs::read_to_string(format!("{}.meta", file.display())).unwrap(),
        )
        .unwrap();
        (std::fs::read(&file).unwrap(), meta, file)
    };
    let measured = UnityVersion::new(6000, 0, 71);
    let importer = |target: &str, lightmap, cubemap, gamma| TextureImporter {
        build_target: target.into(),
        gamma,
        lighting: LightingEncodings::resolve(measured, target, lightmap, cubemap),
        ..TextureImporter::default()
    };
    let (bytes, meta, file) = read("lightmapencoding/Assets/Resources/Lightmap.exr");
    for gamma in [false, true] {
        let tex = importer("Android", None, None, gamma)
            .import(&file, &bytes, &meta)
            .unwrap();
        assert_eq!(tex.format, TextureFormat::Rgba8);
        assert_eq!(tex.usage_mode, usage_mode::LIGHTMAP_DOUBLE_LDR);
        assert_eq!(tex.reported_format(), Some(unity_format::RGB24));
        assert!(tex.srgb && !tex.has_alpha);
        // Row 0: 0, 0.002, ... 2 at x = 12 (byte 175, as the Editor stores it), 9 clamped.
        let row = &tex.mips[0].data[..16 * 4];
        assert_eq!(
            [row[0], row[4], row[12 * 4], row[15 * 4], row[15 * 4 + 3]],
            [0, 3, 175, 255, 255]
        );
    }
    let tex = importer("Standalone", None, None, false)
        .import(&file, &bytes, &meta)
        .unwrap();
    assert_eq!((tex.format, tex.usage_mode), (TextureFormat::Rgba32F, 0));
    // Standalone Low lightmaps are RGBM (no double LDR lightmaps on the target).
    let tex = importer("Standalone", Some(0), None, false)
        .import(&file, &bytes, &meta)
        .unwrap();
    assert_eq!(tex.usage_mode, usage_mode::LIGHTMAP_RGBM);
    assert_eq!(tex.reported_format(), Some(unity_format::RGBA32));

    let (bytes, meta, file) = read("baked/Assets/Scenes/Baked/ReflectionProbe-0.exr");
    let tex = importer("Android", None, Some(1), false)
        .import(&file, &bytes, &meta)
        .unwrap();
    assert_eq!(
        (tex.format, tex.usage_mode),
        (TextureFormat::Rgba8, usage_mode::RGBM)
    );
    assert_eq!(tex.mips.len(), 6 * 7);
    assert!(tex.has_alpha);
    let tex = importer("Android", None, Some(2), false)
        .import(&file, &bytes, &meta)
        .unwrap();
    assert_eq!((tex.format, tex.usage_mode), (TextureFormat::Rgba32F, 0));
}

/// An unmeasured ASTC profile keeps the pixels and gives the GPU
/// BC7 blocks.
#[test]
fn compressed_mips_decode_close_to_the_pixels() {
    // A gradient with alpha, 8x8: mips 8, 4, 2 (padded), 1 (padded).
    let bytes = png(8, 8, |x, y| {
        [(x * 8) as u8, (y * 8) as u8, 128, (255 - x * 4) as u8]
    });
    let meta = unbound_yaml::parse_value(
        "TextureImporter:\n  nPOTScale: 0\n  platformSettings:\n  - buildTarget: Android\n    overridden: 1\n    textureFormat: 50\n",
    )
    .unwrap();
    let importer = TextureImporter {
        build_target: "Android".into(),
        compress: true,
        ..TextureImporter::default()
    };
    let tex = importer
        .import(Path::new("Assets/g.png"), &bytes, &meta)
        .unwrap();
    assert!(tex.blocks.is_none());
    let bc7 = tex.bc7.as_ref().expect("an 8x8 RGBA8 texture compresses");
    assert_eq!(bc7.len(), tex.mips.len());
    assert_eq!(bc7[0].len(), 4 * 16);
    assert!(bc7[2..].iter().all(|b| b.len() == 16));
    let mut block = [0u32; 16];
    texture2ddecoder::decode_bc7_block(&bc7[0][..16], &mut block);
    for (i, texel) in block.iter().enumerate() {
        let (x, y) = (i % 4, i / 4);
        let p = &tex.mips[0].data[(y * 8 + x) * 4..][..4];
        // The decoder gives BGRA in a u32.
        let [b, g, r, a] = texel.to_le_bytes();
        for (got, want) in [r, g, b, a].iter().zip(p) {
            assert!(
                (*got as i32 - *want as i32).abs() <= 8,
                "texel {i}: {:?} vs {:?}",
                [r, g, b, a],
                p
            );
        }
    }
    // Not divisible by 4: left uncompressed.
    let odd = png(6, 6, |_, _| [1, 2, 3, 255]);
    assert!(
        importer
            .import(Path::new("Assets/o.png"), &odd, &meta)
            .unwrap()
            .bc7
            .is_none()
    );
}

#[test]
fn hdr_colour_is_gamma_encoded_in_a_gamma_project() {
    // Measured on the 6000.0 Editor (gamma, Android): an EXR's linear 0.18 imports as about 0.46,
    // 1.19 as 1.08; linear projects keep the values.
    let mut exr = Vec::new();
    let image = image::Rgba32FImage::from_fn(4, 4, |x, _| {
        image::Rgba(if x < 2 {
            [0.18, 0.18, 0.18, 1.0]
        } else {
            [1.19, 1.19, 1.19, 0.5]
        })
    });
    image::DynamicImage::ImageRgba32F(image)
        .write_to(
            &mut std::io::Cursor::new(&mut exr),
            image::ImageFormat::OpenExr,
        )
        .unwrap();
    // Uncompressed (RGBAHalf): BC6H would read alpha 1.
    let meta = unbound_yaml::parse_value(
        "TextureImporter:\n  mipmaps:\n    sRGBTexture: 1\n  nPOTScale: 0\n  textureCompression: 0\n",
    )
    .unwrap();
    let texel = |gamma: bool, x: usize| {
        let importer = TextureImporter {
            gamma,
            ..TextureImporter::default()
        };
        let tex = importer
            .import(Path::new("Assets/sky.exr"), &exr, &meta)
            .unwrap();
        let d = &tex.mips[0].data[x * 16..x * 16 + 16];
        [0, 12].map(|at| f32::from_le_bytes(d[at..at + 4].try_into().unwrap()))
    };
    let [dark, _] = texel(true, 0);
    let [bright, alpha] = texel(true, 3);
    assert!((dark - 0.4613).abs() < 2e-3, "{dark}");
    assert!((bright - 1.0823).abs() < 2e-3, "{bright}");
    assert_eq!(alpha, 0.5);
    assert!((texel(false, 0)[0] - 0.18).abs() < 1e-6);
}

#[test]
fn a_target_that_keeps_the_pixels_is_not_block_compressed() {
    let meta = |android: &str| {
        format!(
            "TextureImporter:\n  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    textureFormat: -1\n    textureCompression: 1\n    overridden: 0\n  - buildTarget: Android\n{android}"
        )
    };
    // RGBA32 for Android (a UI mask whose transparent texels must stay at alpha 0).
    let rgba32 = meta("    textureFormat: 4\n    overridden: 1\n");
    assert!(settings(&rgba32, "Android").uncompressed);
    assert!(!settings(&rgba32, "Standalone").uncompressed);
    assert!(
        !settings(
            &meta("    textureFormat: 47\n    overridden: 1\n"),
            "Android"
        )
        .uncompressed
    );
    assert!(
        settings(
            &meta("    textureFormat: -1\n    textureCompression: 0\n    overridden: 1\n"),
            "Android"
        )
        .uncompressed
    );
    // Not overridden: the default platform's (compressed).
    assert!(
        !settings(
            &meta("    textureFormat: 4\n    overridden: 0\n"),
            "Android"
        )
        .uncompressed
    );

    let png = png(8, 8, |x, y| if x + y == 0 { [255; 4] } else { [0; 4] });
    let importer = TextureImporter {
        build_target: "Android".into(),
        compress: true,
        gamma: false,
        normal_maps_xyz: true,
        project: ProjectCompression::default(),
        ..TextureImporter::default()
    };
    let rgba32 = unbound_yaml::parse_value(&rgba32).unwrap();
    let texture = importer
        .import(Path::new("Mask.png"), &png, &rgba32)
        .unwrap();
    assert!(texture.bc7.is_none());
}

#[test]
fn single_cell_arrays_and_volumes_are_not_block_compressed() {
    // A 1x1 flipbook is one slice, which passed the single-layer check; the renderer binds
    // arrays and volumes through RGBA8 views, which a BC7 texture cannot provide.
    let png = png(8, 8, |x, y| [x as u8 * 30, y as u8 * 30, 7, 255]);
    let importer = TextureImporter {
        build_target: "Standalone".into(),
        compress: true,
        gamma: false,
        normal_maps_xyz: false,
        project: ProjectCompression::default(),
        ..TextureImporter::default()
    };
    for shape in [4, 8] {
        let meta = unbound_yaml::parse_value(&format!(
            "TextureImporter:\n  textureShape: {shape}\n  flipbookColumns: 1\n  flipbookRows: 1\n  sRGBTexture: 1\n  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    textureFormat: -1\n    textureCompression: 1\n"
        ))
        .unwrap();
        let texture = importer.import(Path::new("Cell.png"), &png, &meta).unwrap();
        assert_eq!(texture.layers, 1);
        assert!(texture.bc7.is_none(), "shape {shape}");
    }
    // The same image as a 2D texture is stored as the Standalone target's DXT1.
    let meta = unbound_yaml::parse_value(
        "TextureImporter:\n  textureShape: 1\n  sRGBTexture: 1\n  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    textureFormat: -1\n    textureCompression: 1\n",
    )
    .unwrap();
    let texture = importer.import(Path::new("Cell.png"), &png, &meta).unwrap();
    assert_eq!(texture.blocks.map(|b| b.format), Some(BlockFormat::Bc1));
    assert!(texture.bc7.is_none());
}

/// Imports through the pixel pipeline: uncompressed unless `meta` sets a compression.
fn import_with(meta: &str, bytes: &[u8], xyz: bool) -> ImportedTexture {
    let meta = if meta.contains("textureCompression") {
        meta.to_string()
    } else {
        meta.replacen(
            "TextureImporter:\n",
            "TextureImporter:\n  textureCompression: 0\n",
            1,
        )
    };
    let meta = meta.as_str();
    TextureImporter {
        normal_maps_xyz: xyz,
        ..TextureImporter::default()
    }
    .import(
        Path::new("t.png"),
        bytes,
        &unbound_yaml::parse_value(meta).unwrap(),
    )
    .unwrap()
}

fn texel(mip: &MipLevel, x: u32, y: u32) -> [u8; 4] {
    let at = ((y * mip.width + x) * 4) as usize;
    mip.data[at..at + 4].try_into().unwrap()
}

// The expected values below were recorded from the 6000.0 Editor (tests/projects/textureimport).

#[test]
fn kaiser_mips_keep_the_negative_lobes() {
    // Mid-gray with one white texel at (12, 12) from the top: row 51 bottom-up.
    let bytes = png(64, 64, |x, y| {
        if (x, y) == (12, 12) {
            [255; 4]
        } else {
            [128, 128, 128, 255]
        }
    });
    let tex = import_with(
        "TextureImporter:\n  mipmaps:\n    mipMapMode: 1\n    sRGBTexture: 0\n",
        &bytes,
        false,
    );
    let row: Vec<u8> = (4..8).map(|x| texel(&tex.mips[1], x, 25)[0]).collect();
    assert_eq!(row, [127, 135, 152, 126]);
}

#[test]
fn box_mips_of_odd_sizes_sample_bilinearly() {
    // 3x1 -> 1x1 samples the middle texel's centre: the middle texel alone.
    let bytes = png(3, 1, |x, _| [[0, 200, 40][x as usize], 0, 0, 255]);
    let tex = import_with(
        "TextureImporter:\n  mipmaps:\n    sRGBTexture: 0\n  nPOTScale: 0\n",
        &bytes,
        false,
    );
    assert_eq!(texel(&tex.mips[1], 0, 0), [200, 0, 0, 255]);
}

#[test]
fn fade_out_blends_encoded_colour_to_gray() {
    let bytes = png(4, 4, |_, _| [200, 100, 0, 200]);
    let meta = "TextureImporter:\n  mipmaps:\n    fadeOut: 1\n    mipMapFadeDistanceStart: 0\n    mipMapFadeDistanceEnd: 2\n";
    let tex = import_with(meta, &bytes, false);
    // Halfway at level 1, gray at level 2; alpha untouched.
    assert_eq!(texel(&tex.mips[0], 0, 0), [200, 100, 0, 200]);
    assert_eq!(texel(&tex.mips[1], 0, 0), [164, 114, 64, 200]);
    assert_eq!(texel(&tex.mips[2], 0, 0), [128, 128, 128, 200]);
}

#[test]
fn border_mips_filter_the_edge_only() {
    // A bright interior with a dark frame: the frame stays dark down the chain.
    let bytes = png(8, 8, |x, y| {
        if x == 0 || y == 0 || x == 7 || y == 7 {
            [0, 0, 0, 255]
        } else {
            [255; 4]
        }
    });
    let tex = import_with(
        "TextureImporter:\n  mipmaps:\n    borderMipMap: 1\n    sRGBTexture: 0\n",
        &bytes,
        false,
    );
    assert_eq!(texel(&tex.mips[1], 0, 1), [0, 0, 0, 255]);
    assert_eq!(texel(&tex.mips[1], 1, 1), [255; 4]);
    assert_eq!(texel(&tex.mips[3], 0, 0), [0, 0, 0, 255]);
}

#[test]
fn normal_maps_are_dxt5nm_or_xyz_by_target() {
    let bytes = png(2, 2, |_, _| [128, 234, 198, 255]);
    let meta = "TextureImporter:\n  textureType: 1\n  nPOTScale: 0\n";
    assert_eq!(
        texel(&import_with(meta, &bytes, false).mips[0], 0, 0),
        [255, 234, 234, 128]
    );
    assert_eq!(
        texel(&import_with(meta, &bytes, true).mips[0], 0, 0),
        [128, 234, 198, 255]
    );
    // Their usage modes say so (Editor previews pick their material by it); other textures have none.
    assert_eq!(
        import_with(meta, &bytes, false).usage_mode,
        usage_mode::NORMALMAP_DXT5NM
    );
    assert_eq!(
        import_with(meta, &bytes, true).usage_mode,
        usage_mode::NORMALMAP_PLAIN
    );
    let plain = "TextureImporter:\n  textureType: 0\n  nPOTScale: 0\n";
    assert_eq!(import_with(plain, &bytes, false).usage_mode, 0);
}

#[test]
fn normal_maps_from_height() {
    // A white texel on black at (16, 16) from the top: row 15 bottom-up; heightScale 0.25.
    let bytes = png(32, 32, |x, y| {
        if (x, y) == (16, 16) {
            [255; 4]
        } else {
            [0, 0, 0, 255]
        }
    });
    let meta = "TextureImporter:\n  textureType: 1\n  bumpmap:\n    convertToNormalMap: 1\n    heightScale: 0.25\n";
    let tex = import_with(meta, &bytes, false);
    assert_eq!(texel(&tex.mips[0], 15, 15), [255, 128, 128, 14]);
    assert_eq!(texel(&tex.mips[0], 17, 15), [255, 128, 128, 241]);
    assert_eq!(texel(&tex.mips[0], 16, 16), [255, 241, 241, 128]);
    let sobel = import_with(&format!("{meta}    normalMapFilter: 1\n"), &bytes, false);
    assert_eq!(texel(&sobel.mips[0], 15, 15), [255, 128, 128, 38]);
    assert_eq!(texel(&sobel.mips[0], 15, 16), [255, 179, 179, 76]);
}

#[test]
fn alpha_source_none_keeps_alpha_in_an_explicit_alpha_format() {
    let bytes = png(1, 1, |_, _| [10, 20, 30, 40]);
    let meta = |format: i32| {
        format!(
            "TextureImporter:\n  alphaUsage: 0\n  platformSettings:\n  - buildTarget: Standalone\n    textureFormat: {format}\n    overridden: 1\n"
        )
    };
    assert_eq!(
        import_with(&meta(4), &bytes, false).mips[0].data,
        [10, 20, 30, 40]
    );
    assert_eq!(
        import_with(&meta(3), &bytes, false).mips[0].data,
        [10, 20, 30, 255]
    );
    assert_eq!(
        import_with(&meta(-1), &bytes, false).mips[0].data,
        [10, 20, 30, 255]
    );
}

#[test]
fn alpha_from_gray_is_the_mean_rounded_down() {
    let bytes = png(1, 1, |_, _| [113, 35, 178, 255]);
    let tex = import_with("TextureImporter:\n  alphaUsage: 2\n", &bytes, false);
    assert_eq!(tex.mips[0].data, [113, 35, 178, 108]);
}

#[test]
fn hdr_max_size_resize_matches_the_editor() {
    // tests/projects/textureimport's float case, whose probe value Unbound's runtime reports as
    // RGBAHalf: the imported floats must equal the Editor's (modified Mitchell, gamma after the
    // resize in a gamma project), bit for bit.
    let probe = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/textureimport");
    let source = probe.join("Assets/Textures/MaxSizeSoftHdr.exr");
    let bytes = std::fs::read(&source).unwrap();
    let meta = unbound_yaml::parse_value(
        &std::fs::read_to_string(source.with_extension("exr.meta")).unwrap(),
    )
    .unwrap();
    fn base64(text: &str) -> Vec<u8> {
        let value = |c: u8| match c {
            b'A'..=b'Z' => c - b'A',
            b'a'..=b'z' => c - b'a' + 26,
            b'0'..=b'9' => c - b'0' + 52,
            b'+' => 62,
            _ => 63,
        };
        let digits: Vec<u8> = text.bytes().filter(|&c| c != b'=').map(value).collect();
        digits
            .chunks(4)
            .flat_map(|q| {
                let n = q
                    .iter()
                    .enumerate()
                    .fold(0u32, |n, (i, &d)| n | (d as u32) << (18 - 6 * i));
                n.to_be_bytes()[1..q.len()].to_vec()
            })
            .collect()
    }
    for (profile, gamma, target) in [
        ("Linear", false, "Standalone"),
        ("Gamma", true, "Standalone"),
        ("Android", true, "Android"),
    ] {
        let reference = std::fs::read_to_string(
            probe.join(format!("Reference/unity-6000.0.71f1/{profile}.jsonl")),
        )
        .unwrap();
        let level = reference
            .lines()
            .map(|l| serde_json::from_str::<serde_json::Value>(l).unwrap())
            .find(|v| v["k"] == "MaxSizeSoftHdr.mip0")
            .unwrap();
        let (size, data) = level["v"].as_str().unwrap().split_once(':').unwrap();
        assert_eq!(size, "128x128");
        let tex = TextureImporter {
            gamma,
            build_target: target.into(),
            ..TextureImporter::default()
        }
        .import(Path::new("MaxSizeSoftHdr.exr"), &bytes, &meta)
        .unwrap();
        assert_eq!(
            (tex.width, tex.height, tex.format),
            (128, 128, TextureFormat::Rgba32F)
        );
        let expected = base64(data);
        let float = |b: &[u8]| f32::from_le_bytes([b[0], b[1], b[2], b[3]]);
        // The Linux Editor's floats bit for bit on x86_64; another processor's arithmetic may move
        // their last bits (the macOS arm64 Editor's own differ from them in 322 of the Gamma and
        // Android floats), so elsewhere they are compared within a few float steps.
        let differing = expected
            .chunks(4)
            .zip(tex.mips[0].data.chunks(4))
            .filter(|(a, b)| {
                if cfg!(target_arch = "x86_64") {
                    a != b
                } else {
                    let (a, b) = (float(a), float(b));
                    a.is_nan()
                        || b.is_nan()
                        || (a - b).abs() > 4.0 * f32::EPSILON * a.abs().max(f32::MIN_POSITIVE)
                }
            })
            .count();
        assert_eq!(
            (tex.mips[0].data.len(), differing),
            (expected.len(), 0),
            "{profile}"
        );
    }
}

/// Standard base64 (with padding) to bytes.
fn decode_base64(text: &str) -> Vec<u8> {
    let value = |c: u8| match c {
        b'A'..=b'Z' => c - b'A',
        b'a'..=b'z' => c - b'a' + 26,
        b'0'..=b'9' => c - b'0' + 52,
        b'+' => 62,
        _ => 63,
    };
    let digits: Vec<u8> = text.bytes().filter(|&c| c != b'=').map(value).collect();
    digits
        .chunks(4)
        .flat_map(|q| {
            let n = q
                .iter()
                .enumerate()
                .fold(0u32, |n, (i, &d)| n | (d as u32) << (18 - 6 * i));
            n.to_be_bytes()[1..q.len()].to_vec()
        })
        .collect()
}

#[test]
fn flipbook_arrays_and_volumes_match_the_editor() {
    // tests/projects/texturearrays: every readable imported Texture2DArray and Texture3D case,
    // every slice and mip level byte for byte (GetPixels32 of the Editor's capture).
    let probe = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/texturearrays");
    for (profile, target) in [("Gamma", "Standalone"), ("Android", "Android")] {
        let reference: std::collections::HashMap<String, String> = std::fs::read_to_string(
            probe.join(format!("Reference/unity-6000.0.71f1/{profile}.jsonl")),
        )
        .unwrap()
        .lines()
        .map(|l| serde_json::from_str::<serde_json::Value>(l).unwrap())
        .map(|v| {
            (
                v["k"].as_str().unwrap().into(),
                v["v"].as_str().unwrap().into(),
            )
        })
        .collect();
        let importer = TextureImporter {
            gamma: true,
            build_target: target.into(),
            normal_maps_xyz: target == "Android",
            ..TextureImporter::default()
        };
        let mut checked = 0;
        for entry in std::fs::read_dir(probe.join("Assets/Textures")).unwrap() {
            let path = entry.unwrap().path();
            if path.extension().is_none_or(|e| e != "png") {
                continue;
            }
            let name = path.file_stem().unwrap().to_str().unwrap().to_string();
            let info = &reference[&format!("{name}.info")];
            let volume = info.starts_with("Texture3D ");
            if !(volume || info.starts_with("Texture2DArray ")) || info.contains("readable False") {
                continue;
            }
            let meta = unbound_yaml::parse_value(
                &std::fs::read_to_string(path.with_extension("png.meta")).unwrap(),
            )
            .unwrap();
            let tex = importer
                .import(&path, &std::fs::read(&path).unwrap(), &meta)
                .unwrap();
            let size = format!(
                "{}x{}x{} mips {}",
                tex.width,
                tex.height,
                tex.layers,
                tex.mip_count()
            );
            assert!(info.contains(&size), "{name}: {size} vs {info}");
            for layer in 0..if volume { 1 } else { tex.layers as usize } {
                for mip in 0..tex.mip_count() {
                    let key = if volume {
                        format!("{name}.mip{mip}.px32")
                    } else {
                        format!("{name}.e{layer}.mip{mip}.px32")
                    };
                    let data = decode_base64(reference[&key].split_once(':').unwrap().1);
                    assert!(
                        tex.level(layer, mip).unwrap().data == data,
                        "{profile} {key}"
                    );
                    checked += 1;
                }
            }
        }
        assert!(checked > 200, "{checked} levels");
    }
}

#[test]
fn a_cookie_keeps_its_alpha_in_every_channel() {
    // An opaque image imported as a Cookie with the alpha taken from the input: white.
    let bytes = png(2, 1, |x, _| {
        if x == 0 {
            [200, 40, 10, 255]
        } else {
            [0, 0, 0, 255]
        }
    });
    let tex = import_with(
        "TextureImporter:\n  textureType: 4\n  alphaUsage: 1\n",
        &bytes,
        false,
    );
    assert_eq!(tex.mips[0].data, [255; 8]);
    assert!(!tex.srgb);
    // From the gray scale: the mean, in every channel.
    let tex = import_with(
        "TextureImporter:\n  textureType: 4\n  alphaUsage: 2\n",
        &bytes,
        false,
    );
    assert_eq!(tex.mips[0].data, [83, 83, 83, 83, 0, 0, 0, 0]);
    // Control: a Default texture keeps its colour.
    let tex = import_with(
        "TextureImporter:\n  textureType: 0\n  alphaUsage: 2\n",
        &bytes,
        false,
    );
    assert_eq!(tex.mips[0].data, [200, 40, 10, 83, 0, 0, 0, 0]);
}

/// The format the Editor reports for automatic uncompressed formats (tests/projects/urp
/// texture-formats.jsonl): Cookie and Single Channel textures keep their channel, others RGB24
/// or RGBA32 by their alpha; compression, explicit formats and normal maps keep Unbound's
/// RGBA32 answer.
#[test]
fn automatic_uncompressed_formats_are_reported() {
    let opaque = png(4, 4, |x, _| [x as u8 * 60, 10, 20, 255]);
    let clear = png(4, 4, |x, _| {
        [x as u8 * 60, 10, 20, if x == 0 { 0 } else { 255 }]
    });
    let report = |bytes: &[u8], meta: &str| {
        let meta = unbound_yaml::parse_value(&format!("TextureImporter:\n  nPOTScale: 0\n{meta}"))
            .unwrap();
        TextureImporter::default()
            .import(Path::new("Assets/a.png"), bytes, &meta)
            .unwrap()
            .reported_format()
    };
    let uncompressed = "  textureCompression: 0\n";
    assert_eq!(report(&opaque, uncompressed), Some(unity_format::RGB24));
    assert_eq!(report(&clear, uncompressed), Some(unity_format::RGBA32));
    assert_eq!(
        report(&clear, &format!("{uncompressed}  alphaUsage: 0\n")),
        Some(unity_format::RGB24)
    );
    assert_eq!(
        report(&opaque, &format!("{uncompressed}  textureType: 4\n")),
        Some(unity_format::ALPHA8)
    );
    assert_eq!(
        report(
            &opaque,
            &format!("{uncompressed}  textureType: 10\n  singleChannelComponent: 0\n")
        ),
        Some(unity_format::ALPHA8)
    );
    assert_eq!(
        report(
            &opaque,
            &format!("{uncompressed}  textureType: 10\n  singleChannelComponent: 1\n")
        ),
        Some(unity_format::R8)
    );
    assert_eq!(
        report(&opaque, &format!("{uncompressed}  textureType: 1\n")),
        None
    );
    // Compressed (the default): the block format; a Single Channel Alpha texture stays Alpha8;
    // explicit uncompressed formats and unmeasured compressed cases keep Unbound's answer.
    assert_eq!(report(&opaque, ""), Some(10));
    assert_eq!(report(&clear, ""), Some(12));
    assert_eq!(report(&opaque, "  textureCompression: 2\n"), Some(25));
    assert_eq!(
        report(&opaque, "  textureType: 10\n  singleChannelComponent: 0\n"),
        Some(unity_format::ALPHA8)
    );
    assert_eq!(
        report(&opaque, "  textureType: 10\n  singleChannelComponent: 1\n"),
        Some(26)
    );
    assert_eq!(report(&opaque, "  textureType: 4\n"), None);
    // Explicit byte formats report themselves (tests/projects/texturecompression HeightR8,
    // NormalsRG16, SmoothRGB24, NoiseRGBA32); others keep Unbound's answer.
    assert_eq!(
        report(&opaque, "  textureFormat: 4\n"),
        Some(unity_format::RGBA32)
    );
    assert_eq!(
        report(&clear, "  textureFormat: 3\n"),
        Some(unity_format::RGB24)
    );
    assert_eq!(
        report(&opaque, "  textureFormat: 63\n"),
        Some(unity_format::R8)
    );
    assert_eq!(
        report(&opaque, "  textureFormat: 62\n"),
        Some(unity_format::RG16)
    );
    assert_eq!(report(&opaque, "  textureFormat: 5\n"), None);
}

/// The channel the GPU samples of a one-channel import (tests/projects/urp
/// texture-samples.jsonl): a Single Channel texture keeps its channel compressed or not (Alpha8,
/// or R8 / BC4), stays linear when marked sRGB and is not BC7-compressed; an uncompressed Cookie
/// keeps its alpha. Controls: a compressed Cookie (unmeasured) and a Default texture keep their
/// RGBA and BC7.
#[test]
fn one_channel_imports_keep_their_channel_on_the_gpu() {
    let bytes = png(8, 8, |x, y| [x as u8 * 30, y as u8 * 30, 7, 200]);
    let import = |meta: &str| {
        let meta = unbound_yaml::parse_value(&format!(
            "TextureImporter:\n  nPOTScale: 0\n  sRGBTexture: 1\n{meta}"
        ))
        .unwrap();
        TextureImporter {
            compress: true,
            ..TextureImporter::default()
        }
        .import(Path::new("Assets/a.png"), &bytes, &meta)
        .unwrap()
    };
    let uncompressed = "  textureCompression: 0\n";
    for compression in ["", uncompressed] {
        let alpha = import(&format!(
            "{compression}  textureType: 10\n  singleChannelComponent: 0\n"
        ));
        assert_eq!(
            alpha.gpu_channel(),
            Some(GpuChannel::Alpha),
            "{compression:?}"
        );
        assert!(alpha.bc7.is_none());
        let red = import(&format!(
            "{compression}  textureType: 10\n  singleChannelComponent: 1\n"
        ));
        assert_eq!(red.gpu_channel(), Some(GpuChannel::Red), "{compression:?}");
        assert!(red.bc7.is_none());
        // Compressed: BC4, one channel on the GPU too.
        assert_eq!(
            red.blocks.as_ref().map(|b| b.format),
            (compression.is_empty()).then_some(BlockFormat::Bc4)
        );
        assert!(
            !red.srgb,
            "a Single Channel texture marked sRGB stays linear"
        );
    }
    let cookie = import(&format!("{uncompressed}  textureType: 4\n"));
    assert_eq!(cookie.gpu_channel(), Some(GpuChannel::Alpha));
    let compressed_cookie = import("  textureType: 4\n");
    assert_eq!(compressed_cookie.gpu_channel(), None);
    assert!(compressed_cookie.bc7.is_some());
    let default = import("  textureType: 0\n");
    assert_eq!(default.gpu_channel(), None);
    assert_eq!(
        default.blocks.as_ref().map(|b| b.format),
        Some(BlockFormat::Bc3)
    );
    assert!(default.bc7.is_none());
    assert!(default.srgb);
    // An explicit format keeps the texture's RGBA and its sRGB setting (unmeasured).
    let explicit = import("  textureType: 10\n  singleChannelComponent: 1\n  textureFormat: 4\n");
    assert_eq!(explicit.gpu_channel(), None);
    assert!(explicit.srgb);
}

/// A Shadowmask or Lightmap keeps its input alpha (an unused channel or texel 0) under "Alpha
/// Source: None"; other textures are made opaque.
#[test]
fn baked_lightmaps_keep_their_alpha() {
    let mask = png(4, 4, |x, _| [255 * (x % 2) as u8, 0, 0, 0]);
    let alpha = |texture_type: i32| {
        let meta = unbound_yaml::parse_value(&format!(
            "TextureImporter:\n  nPOTScale: 0\n  alphaUsage: 0\n  textureType: {texture_type}\n"
        ))
        .unwrap();
        TextureImporter::default()
            .import(Path::new("Assets/a.png"), &mask, &meta)
            .unwrap()
            .mips[0]
            .data[3]
    };
    assert_eq!(alpha(11), 0);
    assert_eq!(alpha(6), 0);
    assert_eq!(alpha(0), 255);
}

/// Android imports take the project's default compression format (ETC: ETC_RGB4, or ETC2_RGBA8
/// with transparency; ETC2: ETC2_RGB), normal maps are opaque, explicit ETC formats are kept, and
/// what the blocks decode to is what scripts read (Unity 6000.0.71f1,
/// tests/projects/texturecompression Android profiles).
#[test]
fn android_imports_are_etc_compressed() {
    let opaque = png(8, 8, |x, y| [(x * 8) as u8, (y * 8) as u8, 90, 255]);
    let transparent = png(8, 8, |x, y| {
        [(x * 8) as u8, (y * 8) as u8, 90, (x * 20) as u8]
    });
    let import_in = |bytes: &[u8], meta: &str, project: ProjectCompression, gamma: bool| {
        let importer = TextureImporter {
            build_target: "Android".into(),
            compress: true,
            normal_maps_xyz: true,
            gamma,
            project,
            ..TextureImporter::default()
        };
        importer
            .import(
                Path::new("Assets/t.png"),
                bytes,
                &unbound_yaml::parse_value(meta).unwrap(),
            )
            .unwrap()
    };
    let import = |bytes: &[u8], meta: &str, project| import_in(bytes, meta, project, true);
    let plain = "TextureImporter:\n  nPOTScale: 0\n";
    let etc2 = ProjectCompression {
        default_formats: vec![("Android".into(), 2)],
        ..ProjectCompression::default()
    };
    let cases = [
        (
            &opaque,
            plain.to_string(),
            ProjectCompression::default(),
            BlockFormat::Etc1,
        ),
        (
            &transparent,
            plain.to_string(),
            ProjectCompression::default(),
            BlockFormat::Etc2Rgba8,
        ),
        (
            &opaque,
            plain.to_string(),
            etc2.clone(),
            BlockFormat::Etc2Rgb,
        ),
        (
            &transparent,
            plain.to_string(),
            etc2,
            BlockFormat::Etc2Rgba8,
        ),
        // A normal map with alpha is opaque.
        (
            &transparent,
            format!("{plain}  textureType: 1\n"),
            ProjectCompression::default(),
            BlockFormat::Etc1,
        ),
        // An explicit ETC2_RGB of a transparent image.
        (
            &transparent,
            format!(
                "{plain}  platformSettings:\n  - buildTarget: Android\n    overridden: 1\n    textureFormat: 45\n"
            ),
            ProjectCompression::default(),
            BlockFormat::Etc2Rgb,
        ),
    ];
    for (bytes, meta, project, want) in cases {
        let tex = import(bytes, &meta, project);
        let blocks = tex
            .blocks
            .as_ref()
            .unwrap_or_else(|| panic!("{meta}: not compressed"));
        assert_eq!(blocks.format, want, "{meta}");
        assert_eq!(tex.reported_format(), Some(want.unity_format()));
        // Unbound's own encoder: the Editor's format and sizes, slightly different texels.
        assert!(tex.approximation.is_some());
        // The GPU gets BC7 blocks of the decoded texels.
        assert_eq!(tex.bc7.as_ref().map(Vec::len), Some(tex.mips.len()));
        for (mip, level) in tex.mips.iter().zip(&blocks.mips) {
            assert_eq!(level.len(), want.level_size(mip.width, mip.height));
            assert_eq!(mip.data, decode_blocks(want, level, mip.width, mip.height));
        }
        // The decoded texels stay close to the source.
        let src = image::load_from_memory(bytes).unwrap().flipv().to_rgba8();
        for (got, want_px) in tex.mips[0].data.chunks(4).zip(src.as_raw().chunks(4)) {
            for c in 0..3 {
                assert!(
                    (i32::from(got[c]) - i32::from(want_px[c])).abs() <= 24,
                    "{got:?} vs {want_px:?}"
                );
            }
        }
    }
    // Single Channel red compresses to EAC_R on Android; explicit EAC_R/EAC_RG/ETC2_RGBA1
    // produce their target block formats with the approximate-encoder notice; a sprite with a
    // non-multiple-of-4 mipped size stays uncompressed.
    let red = import(
        &opaque,
        &format!("{plain}  textureType: 10\n  singleChannelComponent: 1\n"),
        ProjectCompression::default(),
    );
    assert_eq!(
        red.blocks.as_ref().map(|b| b.format),
        Some(BlockFormat::EacR)
    );
    assert_eq!(red.reported_format(), Some(41));
    assert_eq!(red.gpu_channel(), None);
    assert!(red.approximation.is_some());
    for (fmt_num, want) in [
        (41, BlockFormat::EacR),
        (43, BlockFormat::EacRg),
        (46, BlockFormat::Etc2Rgba1),
    ] {
        let meta = format!(
            "{plain}  platformSettings:\n  - buildTarget: Android\n    overridden: 1\n    textureFormat: {fmt_num}\n"
        );
        let tex = import(&transparent, &meta, ProjectCompression::default());
        assert_eq!(tex.blocks.as_ref().map(|b| b.format), Some(want));
        assert_eq!(tex.reported_format(), Some(fmt_num));
        assert!(tex.approximation.is_some());
    }
    let odd = png(6, 6, |_, _| [1, 2, 3, 255]);
    let odd = import(&odd, plain, ProjectCompression::default());
    assert!(odd.blocks.is_none() && odd.uncompressed);
    // An explicit ETC_RGB4 needs power-of-two sides even without mips (20x12: uncompressed,
    // RGB24 with its alpha dropped), ETC2 does not; an automatic one there is unmeasured.
    let npot = png(20, 12, |x, y| {
        [x as u8 * 9, y as u8 * 9, 40, (x * 10) as u8]
    });
    let no_mips = format!("{plain}  mipmaps:\n    enableMipMap: 0\n");
    let etc1 =
        "  platformSettings:\n  - buildTarget: Android\n    overridden: 1\n    textureFormat: 34\n";
    let explicit = import(
        &npot,
        &format!("{no_mips}{etc1}"),
        ProjectCompression::default(),
    );
    assert!(explicit.blocks.is_none() && explicit.uncompressed);
    assert_eq!(explicit.reported_format(), Some(unity_format::RGB24));
    assert!(explicit.mips[0].data.chunks(4).all(|t| t[3] == 255));
    let opaque_npot = png(20, 12, |x, y| [x as u8 * 9, y as u8 * 9, 40, 255]);
    let automatic = import(&opaque_npot, &no_mips, ProjectCompression::default());
    assert!(automatic.blocks.is_none() && automatic.approximation.is_some());
    // Split Alpha Channel splits nothing in the Editor: ETC_RGB4 drops the alpha; promoted to
    // ETC2 in a linear project (sRGB flag on), the texture keeps it as ETC2_RGBA8, and an
    // opaque one stays ETC2_RGB.
    let split_meta = format!("{plain}{etc1}    allowsAlphaSplitting: 1\n");
    let split = import(&transparent, &split_meta, ProjectCompression::default());
    assert_eq!(
        split.blocks.as_ref().map(|b| b.format),
        Some(BlockFormat::Etc1)
    );
    let promoted = import_in(
        &transparent,
        &split_meta,
        ProjectCompression::default(),
        false,
    );
    assert_eq!(
        promoted.blocks.map(|b| b.format),
        Some(BlockFormat::Etc2Rgba8)
    );
    let opaque_split = import_in(&opaque, &split_meta, ProjectCompression::default(), false);
    assert_eq!(
        opaque_split.blocks.map(|b| b.format),
        Some(BlockFormat::Etc2Rgb)
    );
    // A linear project stores sRGB-flagged ETC1 as ETC2_RGB (normal maps too, whose flag stays
    // on), linear-flagged textures stay ETC1.
    let linear = |meta: &str, bytes: &[u8]| {
        import_in(bytes, meta, ProjectCompression::default(), false)
            .blocks
            .map(|b| b.format)
    };
    assert_eq!(linear(&no_mips, &opaque_npot), Some(BlockFormat::Etc2Rgb));
    assert_eq!(linear(plain, &opaque), Some(BlockFormat::Etc2Rgb));
    assert_eq!(
        linear(&format!("{plain}  textureType: 1\n"), &opaque),
        Some(BlockFormat::Etc2Rgb)
    );
    assert_eq!(
        linear(&format!("{plain}  mipmaps:\n    sRGBTexture: 0\n"), &opaque),
        Some(BlockFormat::Etc1)
    );
}

/// EAC alpha blocks: a flat block is exact, a gradient stays close, and the blocks decode as
/// ETC2 RGBA8 alpha.
#[test]
fn eac_alpha_blocks_decode_close_to_the_alpha() {
    use super::etc::encode_alpha;
    for alpha in [
        [7u8; 16],
        [
            0, 0, 0, 0, 255, 255, 255, 255, 0, 0, 0, 0, 255, 255, 255, 255,
        ],
        std::array::from_fn(|i| (i * 16) as u8),
        std::array::from_fn(|i| 100 + (i % 4) as u8 * 3),
    ] {
        let mut block = [0u8; 16];
        block[..8].copy_from_slice(&encode_alpha(&alpha));
        let mut texels = [0u32; 16];
        texture2ddecoder::decode_etc2_rgba8_block(&block, &mut texels);
        let worst = texels
            .iter()
            .zip(alpha)
            .map(|(t, a)| (i32::from(t.to_le_bytes()[3]) - i32::from(a)).abs())
            .max()
            .unwrap();
        let flat = alpha.iter().all(|&a| a == alpha[0]);
        // Eight levels over the block's range: at most about half a step off.
        assert!(worst <= if flat { 0 } else { 18 }, "{alpha:?}: {worst}");
    }
}

/// The default compression format of each build target: the first little-endian value of
/// `m_Formats`, an older project's `m_Format`, Android's ETC when the project names none.
#[test]
fn project_compression_reads_each_targets_default() {
    let dir = std::env::temp_dir().join(format!("unbound-compression-{}", std::process::id()));
    std::fs::create_dir_all(dir.join("ProjectSettings")).unwrap();
    std::fs::write(
        dir.join("ProjectSettings/ProjectSettings.asset"),
        "%YAML 1.1\n--- !u!129 &1\nPlayerSettings:\n  m_BuildTargetDefaultTextureCompressionFormat:\n  - serializedVersion: 3\n    m_BuildTarget: Android\n    m_Formats: 030000000200000001000000\n  - serializedVersion: 2\n    m_BuildTarget: iOS\n    m_Format: 2\n",
    )
    .unwrap();
    let project = ProjectCompression::read(&dir);
    assert_eq!(
        project.default_formats,
        [("Android".to_string(), 3), ("iOS".to_string(), 2)]
    );
    assert_eq!(project.default_format("Android"), Some(3));
    let missing = ProjectCompression::read(&dir.join("none"));
    assert_eq!(missing.default_format("Android"), Some(1));
    assert_eq!(missing.default_format("Standalone"), None);
    std::fs::remove_dir_all(&dir).unwrap();
}

/// ETC blocks decode as the ETC2 specification says: an ETC2 RGBA8 block whose EAC alpha is 200
/// (table 13, multiplier 1, index 4: modifier 0) and whose ETC1 colour is (136, 68, 34) with
/// table 0 and index 0 (+2) reads (138, 70, 36, 200); its colour half alone as ETC_RGB4 reads
/// the same colour, opaque.
#[test]
fn etc_blocks_decode_as_the_specification() {
    let block = [
        0xc8, 0x1d, 0x92, 0x49, 0x24, 0x92, 0x49, 0x24, 0x88, 0x44, 0x22, 0, 0, 0, 0, 0,
    ];
    let rgba = decode_blocks(BlockFormat::Etc2Rgba8, &block, 4, 4);
    assert!(rgba.chunks(4).all(|t| t == [138, 70, 36, 200]), "{rgba:?}");
    let rgb = decode_blocks(BlockFormat::Etc1, &block[8..], 4, 4);
    assert!(rgb.chunks(4).all(|t| t == [138, 70, 36, 255]), "{rgb:?}");
}

#[test]
fn compressor_quality_follows_the_active_platform_override() {
    let meta = unbound_yaml::parse_value("TextureImporter:\n  compressionQuality: 11\n  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    compressionQuality: 49\n  - buildTarget: Standalone\n    overridden: 1\n    compressionQuality: 100\n  - buildTarget: Android\n    overridden: 0\n    compressionQuality: 0\n").unwrap();
    assert_eq!(
        TextureSettings::read(&meta, "Standalone").compression_quality,
        100
    );
    assert_eq!(
        TextureSettings::read(&meta, "Android").compression_quality,
        49
    );
    assert_eq!(
        TextureSettings::read(&meta, "iPhone").compression_quality,
        49
    );
}

#[test]
fn compression_cache_key_includes_encoder_selection() {
    let project = ProjectCompression::read(
        Path::new(env!("CARGO_MANIFEST_DIR"))
            .join("../../tests/projects/texturecompression")
            .as_path(),
    );
    assert!(project.encoders.measured_import_encoders);
    let mut alternative = project.clone();
    alternative.bc7_compressor = 1;
    assert_ne!(project.key("Standalone"), alternative.key("Standalone"));
    alternative = project.clone();
    alternative.encoders = unbound_compat::TextureCompressionRules::default();
    assert_ne!(project.key("Standalone"), alternative.key("Standalone"));
}

#[test]
fn astc_profiles_and_normal_override_are_scoped() {
    let bytes = png(8, 8, |x, y| [(x * 18) as u8, (y * 19) as u8, 190, 255]);
    let measured = unbound_compat::TextureCompressionRules::for_version(
        unbound_compat::UnityVersion::new(6000, 0, 71),
    );
    let import = |target: &str, kind: i32, format: i32, quality: i32, encoders| {
        TextureImporter {
            build_target: target.into(),
            compress: true,
            normal_maps_xyz: target == "Android",
            project: ProjectCompression { encoders, ..ProjectCompression::default() },
            ..TextureImporter::default()
        }.import(Path::new("Assets/t.png"), &bytes, &unbound_yaml::parse_value(&format!(
            "TextureImporter:\n  textureType: {kind}\n  platformSettings:\n  - buildTarget: {target}\n    overridden: 1\n    textureFormat: {format}\n    compressionQuality: {quality}\n"
        )).unwrap()).unwrap()
    };
    let astc = import("Android", 0, 50, 0, measured);
    assert_eq!(
        astc.blocks.as_ref().map(|b| b.format),
        Some(BlockFormat::Astc6x6)
    );
    assert_eq!(astc.blocks.as_ref().unwrap().mips[0].len(), 64);
    let mut tagged = astc.clone();
    tagged.settings.texture_type = TextureType::SingleChannel;
    tagged.settings.format_alpha = None;
    assert_eq!(
        tagged.gpu_channel(),
        None,
        "ASTC colour blocks are not remapped as R8"
    );
    assert!(
        astc.bc7.is_none(),
        "ASTC upload keeps decoded pixels without recompression"
    );
    let normal = import("Standalone", 1, 3, 0, measured);
    assert_eq!(
        normal.blocks.as_ref().map(|b| b.format),
        Some(BlockFormat::Bc3)
    );
    let rgb = import("Standalone", 0, 3, 0, measured);
    assert!(rgb.blocks.is_none());
    assert_eq!(rgb.reported_format(), Some(unity_format::RGB24));
    let slow = import("Android", 0, 50, 50, measured);
    assert_eq!(
        slow.blocks.as_ref().map(|b| b.format),
        Some(BlockFormat::Astc6x6)
    );
    assert_eq!(slow.blocks.as_ref().unwrap().mips[0].len(), 64);
    let unmeasured = import("Android", 0, 50, 0, Default::default());
    assert!(unmeasured.blocks.is_none());
}

#[test]
fn automatic_single_red_filters_mips_before_selecting_linear_storage() {
    let bytes = png(4, 4, |x, _| {
        let c = if x % 2 == 0 { 0 } else { 255 };
        [c, c, c, 255]
    });
    let measured = unbound_compat::TextureCompressionRules::for_version(
        unbound_compat::UnityVersion::new(6000, 0, 71),
    );
    let import = |srgb: i32, compression: i32, encoders| {
        let meta = unbound_yaml::parse_value(&format!(
            "TextureImporter:\n  textureType: 10\n  singleChannelComponent: 1\n  mipmaps:\n    enableMipMap: 1\n    sRGBTexture: {srgb}\n  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    textureCompression: {compression}\n"
        )).unwrap();
        TextureImporter {
            compress: false,
            project: ProjectCompression {
                encoders,
                ..ProjectCompression::default()
            },
            ..TextureImporter::default()
        }
        .import(Path::new("Assets/channels.png"), &bytes, &meta)
        .unwrap()
    };
    let authored_srgb = import(1, 1, measured);
    let authored_linear = import(0, 1, measured);
    assert!(!authored_srgb.srgb && !authored_linear.srgb);
    assert_eq!(authored_srgb.gpu_channel(), Some(GpuChannel::Red));
    assert_eq!(
        authored_srgb.reported_format(),
        Some(BlockFormat::Bc4.unity_format())
    );
    assert_eq!(authored_srgb.mips[1].data[0], 188);
    assert_eq!(authored_linear.mips[1].data[0], 128);
    let uncompressed = import(1, 0, measured);
    assert_eq!(uncompressed.reported_format(), Some(unity_format::R8));
    assert_eq!(uncompressed.mips[1].data[0], 128);
    assert_eq!(import(1, 1, Default::default()).mips[1].data[0], 128);
}

#[test]
fn single_channel_explicit_rgba_keeps_authored_colour_flag_and_all_channels() {
    let bytes = png(4, 4, |x, _| {
        [if x % 2 == 0 { 0 } else { 255 }, 73, 141, 185]
    });
    let meta = unbound_yaml::parse_value("TextureImporter:\n  textureType: 10\n  singleChannelComponent: 1\n  mipmaps:\n    enableMipMap: 1\n    sRGBTexture: 1\n  platformSettings:\n  - buildTarget: Standalone\n    overridden: 1\n    textureFormat: 4\n").unwrap();
    let tex = TextureImporter {
        compress: false,
        project: ProjectCompression {
            encoders: unbound_compat::TextureCompressionRules::for_version(
                unbound_compat::UnityVersion::new(6000, 0, 71),
            ),
            ..ProjectCompression::default()
        },
        ..TextureImporter::default()
    }
    .import(Path::new("Assets/colour.png"), &bytes, &meta)
    .unwrap();
    assert!(tex.srgb);
    assert_eq!(tex.gpu_channel(), None);
    assert_eq!(tex.reported_format(), Some(unity_format::RGBA32));
    assert_eq!(&tex.mips[0].data[..4], &[0, 73, 141, 185]);
    assert_eq!(tex.mips[1].data[0], 188);
}

#[test]
fn astc_mip_fallback_keeps_four_channels_for_opaque_non_power_of_two_sources() {
    let bytes = png(20, 12, |x, y| [x as u8 * 7, y as u8 * 11, 123, 255]);
    let measured = unbound_compat::TextureCompressionRules::for_version(
        unbound_compat::UnityVersion::new(6000, 0, 71),
    );
    for quality in [0, 50, 100] {
        let settings = unbound_yaml::parse_value(&format!("TextureImporter:\n  mipmaps:\n    enableMipMap: 1\n  nPOTScale: 0\n  textureCompression: 1\n  compressionQuality: {quality}\n")).unwrap();
        let importer = TextureImporter {
            build_target: "Android".into(),
            compress: false,
            project: ProjectCompression {
                default_formats: vec![("Android".into(), COMPRESSION_ASTC)],
                encoders: measured,
                ..ProjectCompression::default()
            },
            ..TextureImporter::default()
        };
        let astc = importer
            .import(Path::new("Assets/opaque.png"), &bytes, &settings)
            .unwrap();
        assert!(astc.blocks.is_none());
        assert!(astc.uncompressed);
        assert!(astc.approximation.is_none());
        assert_eq!(astc.reported_format(), None); // Default RGBA32, never RGB24.
        assert_eq!(astc.gpu_channel(), None);
        assert_eq!(astc.settings.format_alpha, Some(true));
        assert_eq!(astc.mips[0].data.len(), 20 * 12 * 4);
        let bc = TextureImporter {
            build_target: "Standalone".into(),
            ..importer
        }
        .import(Path::new("Assets/opaque.png"), &bytes, &settings)
        .unwrap();
        assert_eq!(bc.reported_format(), Some(unity_format::RGB24));
    }
}

#[test]
fn non_power_of_two_astc_hdr_fallback_filters_radiance_before_clamping() {
    let probe =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/texturecompression");
    let source = probe.join("Assets/Textures/HdrNpotASTC6.exr");
    let bytes = std::fs::read(&source).unwrap();
    let meta = unbound_yaml::parse_value(
        &std::fs::read_to_string(source.with_extension("exr.meta")).unwrap(),
    )
    .unwrap();
    for (profile, gamma) in [("AndroidGamma", true), ("AndroidLinear", false)] {
        let tex = TextureImporter {
            build_target: "Android".into(),
            gamma,
            compress: false,
            project: ProjectCompression {
                encoders: unbound_compat::TextureCompressionRules::for_version(
                    unbound_compat::UnityVersion::new(6000, 0, 71),
                ),
                ..ProjectCompression::default()
            },
            ..TextureImporter::default()
        }
        .import(&source, &bytes, &meta)
        .unwrap();
        assert_eq!(tex.format, TextureFormat::Rgba8);
        assert!(tex.blocks.is_none());
        assert!(tex.approximation.is_none());
        let reference = std::fs::read_to_string(
            probe.join(format!("Reference/unity-6000.0.71f1/{profile}.jsonl")),
        )
        .unwrap();
        let row = reference
            .lines()
            .map(|l| serde_json::from_str::<serde_json::Value>(l).unwrap())
            .find(|v| v["k"] == "tex.HdrNpotASTC6.raw")
            .unwrap();
        let actual: Vec<u8> = tex
            .mips
            .iter()
            .flat_map(|m| m.data.iter().copied())
            .collect();
        assert_eq!(
            actual,
            decode_base64(row["v"].as_str().unwrap()),
            "{profile}"
        );
    }
}

#[test]
fn crunch_imports_retain_archives_and_decoded_block_layouts() {
    let bytes = png(16, 8, |x, y| [(x * 15) as u8, (y * 29) as u8, 91, 127]);
    let measured = unbound_compat::TextureCompressionRules::for_version(
        unbound_compat::UnityVersion::new(6000, 0, 71),
    );
    for (target, number) in [
        ("Standalone", 28),
        ("Standalone", 29),
        ("Android", 64),
        ("Android", 65),
    ] {
        let importer = TextureImporter {
            build_target: target.into(),
            compress: true,
            project: ProjectCompression {
                encoders: measured,
                ..ProjectCompression::default()
            },
            ..TextureImporter::default()
        };
        let meta = unbound_yaml::parse_value(&format!("TextureImporter:\n  mipmaps:\n    sRGBTexture: 0\n    enableMipMap: 1\n  platformSettings:\n  - buildTarget: {target}\n    overridden: 1\n    textureFormat: {number}\n    compressionQuality: 50\n")).unwrap();
        let texture = importer
            .import(Path::new("Assets/t.png"), &bytes, &meta)
            .unwrap();
        assert_eq!(texture.reported_format(), Some(number));
        let archive = texture.crunched.as_ref().unwrap();
        let decoded = crunch::transcode(&archive.data).unwrap();
        assert_eq!((decoded.width, decoded.height), (16, 8));
        let blocks = texture.blocks.as_ref().unwrap();
        assert_eq!(decoded.blocks.mips, blocks.mips);
        assert_eq!(blocks.mips.len(), texture.mips.len());
        assert!(
            texture.bc7.is_none(),
            "Crunch does not add another lossy encoding"
        );
        for (pixels, compressed) in texture.mips.iter().zip(&blocks.mips) {
            assert_eq!(
                pixels.data,
                decode_blocks(blocks.format, compressed, pixels.width, pixels.height)
            );
        }
    }
}

#[test]
fn crunch_colour_fitting_is_independent_of_the_authored_srgb_flag() {
    let bytes = png(16, 8, |x, y| {
        [
            (x * 15) as u8,
            (y * 29) as u8,
            ((x * 21 + y * 7) % 256) as u8,
            127,
        ]
    });
    let measured = unbound_compat::TextureCompressionRules::for_version(
        unbound_compat::UnityVersion::new(6000, 0, 71),
    );
    let importer = TextureImporter {
        build_target: "Standalone".into(),
        compress: true,
        project: ProjectCompression {
            encoders: measured,
            ..ProjectCompression::default()
        },
        ..TextureImporter::default()
    };
    let archives: Vec<_> = [0, 1].into_iter().map(|srgb| {
        let meta = unbound_yaml::parse_value(&format!("TextureImporter:\n  mipmaps:\n    sRGBTexture: {srgb}\n    enableMipMap: 0\n  platformSettings:\n  - buildTarget: Standalone\n    overridden: 1\n    textureFormat: 29\n    compressionQuality: 50\n")).unwrap();
        importer.import(Path::new("Assets/t.png"), &bytes, &meta).unwrap().crunched.unwrap().data
    }).collect();
    assert_eq!(
        archives[0], archives[1],
        "texturecompression NoiseCrunchLinearNoMips/SrgbNoMips"
    );
}

#[test]
fn automatic_crunch_selection_is_scoped_even_when_high_quality_ignores_the_flag() {
    let bytes = png(8, 8, |x, y| [(x * 31) as u8, (y * 29) as u8, 190, 255]);
    let meta = unbound_yaml::parse_value("TextureImporter:\n  platformSettings:\n  - buildTarget: Standalone\n    overridden: 1\n    textureFormat: -1\n    textureCompression: 2\n    crunchedCompression: 1\n").unwrap();
    let mut importer = TextureImporter {
        build_target: "Standalone".into(),
        compress: true,
        ..TextureImporter::default()
    };
    let unmeasured = importer
        .import(Path::new("Assets/t.png"), &bytes, &meta)
        .unwrap();
    assert!(unmeasured.blocks.is_none());
    assert!(
        unmeasured
            .approximation
            .as_ref()
            .unwrap()
            .contains("this release")
    );
    importer.project.encoders = unbound_compat::TextureCompressionRules::for_version(
        unbound_compat::UnityVersion::new(6000, 0, 71),
    );
    let measured = importer
        .import(Path::new("Assets/t.png"), &bytes, &meta)
        .unwrap();
    assert_eq!(measured.blocks.unwrap().format, BlockFormat::Bc7);
    assert!(measured.crunched.is_none());
}

#[test]
fn individual_block_reads_match_bulk_decoding_without_a_pixel_buffer() {
    let payload = [0xcdu8; 16];
    for number in [
        10, 12, 24, 25, 26, 27, 34, 41, 43, 45, 46, 47, 48, 49, 50, 51, 52, 53,
    ] {
        let format = BlockFormat::from_unity_format(number).unwrap();
        let side = format.footprint();
        let block = &payload[..format.block_bytes()];
        let rgba = decode_blocks(format, block, side, side);
        for i in 0..(side * side) as usize {
            let texel = decode_block_texel(format, block, i).unwrap();
            if format == BlockFormat::Bc6h {
                // Floats, unclamped; the bulk bytes are them clamped to 0..1.
                for c in 0..3 {
                    let byte = texel[c].clamp(0.0, 1.0) * 255.0;
                    assert!(
                        (byte - f32::from(rgba[i * 4 + c])).abs() <= 1.0,
                        "texel {i}"
                    );
                }
                assert_eq!(texel[3], 1.0);
                continue;
            }
            assert_eq!(
                texel,
                std::array::from_fn(|c| f32::from(rgba[i * 4 + c]) / 255.0),
                "format {number}, texel {i}"
            );
        }
        assert!(decode_block_texel(format, block, (side * side) as usize).is_none());
        assert!(decode_block_texel(format, &block[..block.len() - 1], 0).is_none());
    }
}

#[test]
fn hdr_crunch_uses_rgbm_in_both_project_colour_spaces() {
    let probe =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/texturecompression");
    for case in [
        "HdrCrunchAuto",
        "HdrCrunchQ0",
        "HdrCrunchQ100",
        "HdrCrunchLinear",
        "HdrCrunchNoMips",
        "HdrCrunchOpaque",
        "HdrSpecialCrunch",
    ] {
        let source = probe.join(format!("Assets/Textures/{case}.exr"));
        let bytes = std::fs::read(&source).unwrap();
        let meta = unbound_yaml::parse_value(
            &std::fs::read_to_string(source.with_extension("exr.meta")).unwrap(),
        )
        .unwrap();
        let reference =
            std::fs::read_to_string(probe.join("Reference/unity-6000.0.71f1/AndroidGamma.jsonl"))
                .unwrap();
        let expected = reference
            .lines()
            .map(|l| serde_json::from_str::<serde_json::Value>(l).unwrap())
            .find(|v| v["k"] == format!("tex.{case}.raw"))
            .unwrap();
        let expected = decode_base64(expected["v"].as_str().unwrap());
        for gamma in [false, true] {
            let mut importer = TextureImporter {
                build_target: "Android".into(),
                gamma,
                project: ProjectCompression {
                    encoders: unbound_compat::TextureCompressionRules::for_version(
                        unbound_compat::UnityVersion::new(6000, 0, 71),
                    ),
                    ..ProjectCompression::default()
                },
                ..TextureImporter::default()
            };
            let texture = importer.import(&source, &bytes, &meta).unwrap();
            assert_eq!(texture.format, TextureFormat::Rgba8);
            assert_eq!(
                texture.crunched.as_ref().unwrap().data.as_ref(),
                expected.as_slice(),
                "{case} gamma={gamma}"
            );
            assert_eq!(
                texture.blocks.as_ref().unwrap().format,
                BlockFormat::Etc2Rgba8
            );
            importer.project.encoders = Default::default();
            let other = importer.import(&source, &bytes, &meta).unwrap();
            assert!(other.crunched.is_none());
            assert_eq!(other.format, TextureFormat::Rgba32F);
            assert!(other.approximation.is_some());
        }
    }
}

#[test]
fn android_uncompressed_automatic_hdr_uses_rgbm_and_eac_checks_default_format() {
    let probe =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/texturecompression");
    for case in ["HdrBC6HQ100", "HdrBC6HQ49"] {
        let source = probe.join(format!("Assets/Textures/{case}.exr"));
        let bytes = std::fs::read(&source).unwrap();
        let meta = unbound_yaml::parse_value(
            &std::fs::read_to_string(source.with_extension("exr.meta")).unwrap(),
        )
        .unwrap();
        let mut importer = TextureImporter {
            build_target: "Android".into(),
            gamma: true,
            project: ProjectCompression {
                encoders: unbound_compat::TextureCompressionRules::for_version(
                    unbound_compat::UnityVersion::new(6000, 0, 71),
                ),
                ..ProjectCompression::default()
            },
            ..TextureImporter::default()
        };
        let texture = importer.import(&source, &bytes, &meta).unwrap();
        assert_eq!(texture.format, TextureFormat::Rgba8);
        assert_eq!(texture.reported_format(), Some(unity_format::RGBA32));
        assert!(texture.blocks.is_none());
        // Unmeasured release keeps float radiance without RGBM conversion.
        importer.project.encoders = Default::default();
        let unmeasured = importer.import(&source, &bytes, &meta).unwrap();
        assert_eq!(unmeasured.format, TextureFormat::Rgba32F);
        // OnPostprocessTexture pre-compression reads preserve float radiance instead of RGBM bytes.
        importer.project.encoders = unbound_compat::TextureCompressionRules::for_version(
            unbound_compat::UnityVersion::new(6000, 0, 71),
        );
        importer.before_compression = true;
        let before = importer.import(&source, &bytes, &meta).unwrap();
        assert_eq!(before.format, TextureFormat::Rgba32F);
    }
    // Explicit RGBAFloat HDR stays float even with before_compression: true on Android.
    let explicit_hdr = probe.join("Assets/Textures/HdrRGBAFloat.exr");
    let explicit_bytes = std::fs::read(&explicit_hdr).unwrap();
    let explicit_meta = unbound_yaml::parse_value(
        &std::fs::read_to_string(explicit_hdr.with_extension("exr.meta")).unwrap(),
    )
    .unwrap();
    let before_explicit = TextureImporter {
        build_target: "Android".into(),
        gamma: true,
        before_compression: true,
        project: ProjectCompression {
            encoders: unbound_compat::TextureCompressionRules::for_version(
                unbound_compat::UnityVersion::new(6000, 0, 71),
            ),
            ..ProjectCompression::default()
        },
        ..TextureImporter::default()
    }
    .import(&explicit_hdr, &explicit_bytes, &explicit_meta)
    .unwrap();
    assert_eq!(before_explicit.format, TextureFormat::Rgba32F);

    // Unknown Android default compression format stays loudly unsupported for SingleChannel red.
    let img = png(8, 8, |x, y| [(x * 20) as u8, (y * 20) as u8, 0, 255]);
    let meta = unbound_yaml::parse_value(
        "TextureImporter:\n  textureType: 10\n  singleChannelComponent: 1\n  nPOTScale: 0\n",
    )
    .unwrap();
    let mut project = ProjectCompression::default();
    project.default_formats = vec![("Android".into(), 99)];
    let importer = TextureImporter {
        build_target: "Android".into(),
        project,
        ..TextureImporter::default()
    };
    let tex = importer
        .import(Path::new("Assets/h.png"), &img, &meta)
        .unwrap();
    assert!(tex.blocks.is_none() && tex.approximation.is_some());

    // Mipless multiple-of-4 NPOT compresses for explicit EAC_R, EAC_RG and ETC2_RGBA1; mipmapped
    // stays loudly unsupported (unmeasured fallback) rather than silently reporting RGB24.
    let npot = png(20, 12, |x, y| {
        [
            (x * 11) as u8,
            (y * 17) as u8,
            40,
            if x < 10 { 0 } else { 255 },
        ]
    });
    for (fmt_num, want) in [
        (41, BlockFormat::EacR),
        (43, BlockFormat::EacRg),
        (46, BlockFormat::Etc2Rgba1),
    ] {
        for enable_mips in [0, 1] {
            let meta = unbound_yaml::parse_value(&format!(
                "TextureImporter:\n  nPOTScale: 0\n  mipmaps:\n    enableMipMap: {enable_mips}\n  platformSettings:\n  - buildTarget: Android\n    overridden: 1\n    textureFormat: {fmt_num}\n"
            ))
            .unwrap();
            let importer = TextureImporter {
                build_target: "Android".into(),
                ..TextureImporter::default()
            };
            let tex = importer
                .import(Path::new("Assets/npot.png"), &npot, &meta)
                .unwrap();
            if enable_mips == 0 {
                assert_eq!(tex.blocks.as_ref().map(|b| b.format), Some(want));
            } else {
                assert!(
                    tex.blocks.is_none()
                        && !tex.uncompressed
                        && tex.approximation.is_some()
                        && tex.reported_format().is_none(),
                    "format {fmt_num} mipmapped NPOT: uncompressed={} reported={:?}",
                    tex.uncompressed,
                    tex.reported_format()
                );
            }
        }
    }
    // Automatic SingleChannel red at mipmapped NPOT stays loudly unsupported (unmeasured fallback).
    let auto_sc = TextureImporter {
        build_target: "Android".into(),
        ..TextureImporter::default()
    }
    .import(Path::new("Assets/npot_sc.png"), &npot, &meta)
    .unwrap();
    assert!(auto_sc.blocks.is_none() && !auto_sc.uncompressed && auto_sc.approximation.is_some());
}

#[test]
fn hdr_size_fallbacks_filter_before_encoding_rgb_or_rgbm_bytes() {
    let probe =
        Path::new(env!("CARGO_MANIFEST_DIR")).join("../../tests/projects/texturecompression");
    for (case, srgb_flag) in [
        ("HdrNpotCrunch", true),
        ("HdrNpotNormal", true),
        ("HdrMultiplier", false),
    ] {
        let source = probe.join(format!("Assets/Textures/{case}.exr"));
        let bytes = std::fs::read(&source).unwrap();
        let meta = unbound_yaml::parse_value(
            &std::fs::read_to_string(source.with_extension("exr.meta")).unwrap(),
        )
        .unwrap();
        for (profile, target, gamma, channels) in [
            ("Gamma", "Standalone", true, 3),
            ("Linear", "Standalone", false, 3),
            ("AndroidGamma", "Android", true, 4),
            ("AndroidLinear", "Android", false, 4),
        ] {
            let importer = TextureImporter {
                build_target: target.into(),
                gamma,
                project: ProjectCompression {
                    encoders: unbound_compat::TextureCompressionRules::for_version(
                        unbound_compat::UnityVersion::new(6000, 0, 71),
                    ),
                    ..ProjectCompression::default()
                },
                ..TextureImporter::default()
            };
            let texture = importer.import(&source, &bytes, &meta).unwrap();
            assert_eq!(texture.format, TextureFormat::Rgba8);
            assert_eq!(
                texture.srgb,
                target == "Android" && srgb_flag,
                "{profile} {case}"
            );
            assert!(texture.blocks.is_none() && texture.crunched.is_none());
            if channels == 3 {
                assert!(!texture.has_alpha);
                assert!(
                    texture
                        .mips
                        .iter()
                        .all(|m| m.data.chunks_exact(4).all(|p| p[3] == 255))
                );
            }
            assert_eq!(
                texture.reported_format(),
                Some(if channels == 3 {
                    unity_format::RGB24
                } else {
                    unity_format::RGBA32
                })
            );
            let reference = std::fs::read_to_string(
                probe.join(format!("Reference/unity-6000.0.71f1/{profile}.jsonl")),
            )
            .unwrap();
            let expected = reference
                .lines()
                .map(|l| serde_json::from_str::<serde_json::Value>(l).unwrap())
                .find(|v| v["k"] == format!("tex.{case}.raw"))
                .unwrap();
            let actual: Vec<u8> = texture
                .mips
                .iter()
                .flat_map(|m| {
                    m.data
                        .chunks_exact(4)
                        .flat_map(|p| p[..channels].iter().copied())
                })
                .collect();
            assert_eq!(
                actual,
                decode_base64(expected["v"].as_str().unwrap()),
                "{profile}"
            );
        }
    }
}

/// BC6H texels read one by one keep HDR values above 1 (a script's GetPixel of blocks it wrote).
#[test]
fn bc6h_texels_decode_to_unclamped_floats() {
    let colour = [2.5f32, 0.5, 0.125, 1.0];
    let level: Vec<u8> = colour
        .iter()
        .flat_map(|v| v.to_le_bytes())
        .collect::<Vec<_>>()
        .repeat(16);
    let block = bcn::compress_level_f32(&level, 4, 4);
    let decoded = bcn::decode_bc6h_f32(&block, 4, 4);
    for i in 0..16 {
        let texel = decode_block_texel(BlockFormat::Bc6h, &block, i).unwrap();
        for c in 0..3 {
            assert!(
                (texel[c] - colour[c]).abs() <= colour[c] * 0.01,
                "{texel:?}"
            );
        }
        assert_eq!(texel[3], 1.0);
        // A whole level reads the same floats as single texels.
        assert_eq!(decoded[i * 4..i * 4 + 4], texel);
    }
    // A 2x2 level reads its block's top-left texels.
    assert_eq!(bcn::decode_bc6h_f32(&block, 2, 2)[..4], decoded[..4]);
}

/// A BC6H import's pixels are what its blocks decode to, as for every other block format: an
/// HDR value above 1 stays above 1, alpha reads 1.
#[test]
fn a_bc6h_imports_pixels_are_its_decoded_blocks() {
    let mut exr = Vec::new();
    let image = image::Rgba32FImage::from_fn(8, 8, |x, _| {
        image::Rgba([1.0 + x as f32 * 0.5, 0.25, 0.125, 0.5])
    });
    image::DynamicImage::ImageRgba32F(image)
        .write_to(
            &mut std::io::Cursor::new(&mut exr),
            image::ImageFormat::OpenExr,
        )
        .unwrap();
    let importer = TextureImporter {
        build_target: "Standalone".into(),
        compress: true,
        gamma: false,
        ..TextureImporter::default()
    };
    let meta = unbound_yaml::parse_value(
        "TextureImporter:\n  mipmaps:\n    sRGBTexture: 0\n  platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    textureFormat: -1\n    textureCompression: 1\n",
    )
    .unwrap();
    let tex = importer
        .import(Path::new("Assets/sky.exr"), &exr, &meta)
        .unwrap();
    let blocks = tex.blocks.as_ref().expect("an HDR import is BC6H");
    assert_eq!(blocks.format, BlockFormat::Bc6h);
    for (mip, level) in tex.mips.iter().zip(&blocks.mips) {
        let decoded: Vec<u8> = bcn::decode_bc6h_f32(level, mip.width, mip.height)
            .into_iter()
            .flat_map(f32::to_le_bytes)
            .collect();
        assert_eq!(mip.data, decoded);
    }
    let red =
        |x: usize| f32::from_le_bytes(tex.mips[0].data[x * 16..x * 16 + 4].try_into().unwrap());
    assert!(red(7) > 4.0, "{}", red(7));
    assert_eq!(&tex.mips[0].data[12..16], &1.0f32.to_le_bytes());
}

/// The trees using a texture are inputs of its cache entry: a texture a tree uses as its extra
/// map imports without sRGB, served from the cache until the tree changes; once the tree no
/// longer uses it, it imports with its own settings again. A texture no tree uses has no such
/// inputs.
#[test]
fn tree_maps_join_the_texture_cache_key() {
    use crate::speedtree9_textures::{TreeTextures, test_tree};
    use std::sync::Arc;
    let dir = std::env::temp_dir().join(format!("unbound-tree-maps-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();
    let (extra, other, tree) = (
        dir.join("Extra.png"),
        dir.join("Other.png"),
        dir.join("Tree.st9"),
    );
    let pixels = png(4, 4, |x, y| [x as u8 * 60, y as u8 * 60, 128, 255]);
    std::fs::write(&extra, &pixels).unwrap();
    std::fs::write(&other, &pixels).unwrap();
    let meta = dir.join("Extra.png.meta");
    std::fs::write(&meta, "TextureImporter:\n  mipmaps:\n    sRGBTexture: 1\n").unwrap();
    let importer_for = |tree: &Path| TextureImporter {
        tree_textures: Arc::new(TreeTextures::read([("Assets/Tree.st9", tree)])),
        ..TextureImporter::default()
    };
    std::fs::write(
        &tree,
        test_tree(&[vec![
            (true, "Color.png"),
            (true, "Normal.png"),
            (true, "Extra.png"),
        ]]),
    )
    .unwrap();
    let cache = crate::AssetCache::new(dir.join("cache"));
    let importer = importer_for(&tree);
    assert_eq!(importer.dependencies(&extra).unwrap(), vec![tree.clone()]);
    assert!(importer.dependencies(&other).unwrap().is_empty());
    let (texture, outcome) = cache
        .get_or_import_traced(&importer, &extra, &meta)
        .unwrap();
    assert_eq!(outcome, crate::Outcome::Imported);
    assert!(!texture.settings.srgb);
    let (_, outcome) = cache
        .get_or_import_traced(&importer, &extra, &meta)
        .unwrap();
    assert_eq!(outcome, crate::Outcome::Hit);
    // The tree changes but still uses the texture: imported again, still without sRGB.
    std::fs::write(
        &tree,
        test_tree(&[vec![
            (true, "Leaf.png"),
            (true, "Normal.png"),
            (true, "Extra.png"),
        ]]),
    )
    .unwrap();
    let importer = importer_for(&tree);
    let (texture, outcome) = cache
        .get_or_import_traced(&importer, &extra, &meta)
        .unwrap();
    assert_eq!(outcome, crate::Outcome::Imported);
    assert!(!texture.settings.srgb);
    // The tree no longer uses it: its own settings.
    std::fs::write(
        &tree,
        test_tree(&[vec![
            (true, "Leaf.png"),
            (true, "Normal.png"),
            (true, "Mask.png"),
        ]]),
    )
    .unwrap();
    let importer = importer_for(&tree);
    assert!(importer.dependencies(&extra).unwrap().is_empty());
    let (texture, outcome) = cache
        .get_or_import_traced(&importer, &extra, &meta)
        .unwrap();
    assert_eq!(outcome, crate::Outcome::Imported);
    assert!(texture.settings.srgb);
    let _ = std::fs::remove_dir_all(&dir);
}

/// 4x4 linear colours whose 2x2 means fall between byte steps once gamma-encoded.
fn float_colors(alpha: f32) -> Vec<[f32; 4]> {
    (0..16)
        .map(|i| {
            let v = 0.011 + i as f32 * 0.0173;
            [v, 1.0 - v, v * 0.5, alpha]
        })
        .collect()
}

/// Level 1 of a 4x4 image: the box mean of each 2x2 block, `encode`d to bytes.
fn box_level1(colors: &[[f32; 4]], encode: impl Fn([f32; 4]) -> [f32; 4]) -> Vec<u8> {
    let mut out = Vec::new();
    for y in 0..2 {
        for x in 0..2 {
            let at = |dx: usize, dy: usize| colors[(2 * y + dy) * 4 + 2 * x + dx];
            let (a, b, c, d) = (at(0, 0), at(1, 0), at(0, 1), at(1, 1));
            let mean: [f32; 4] = std::array::from_fn(|i| (((a[i] + b[i]) + c[i]) + d[i]) * 0.25);
            out.extend(encode(mean).map(|v| mipmaps::quantize((v * 255.0) as f64)));
        }
    }
    out
}

fn generated(colors: Vec<[f32; 4]>, settings: TextureSettings) -> ImportedTexture {
    import_generated(
        "Generated",
        4,
        4,
        GeneratedTexels::LinearColor(colors),
        &Value::Null,
        settings,
    )
    .unwrap()
}

#[test]
fn generated_linear_colors_filter_their_mips_from_the_floats() {
    let colors = float_colors(1.0);
    // An sRGB texture filters the linear colour and encodes each level.
    let srgb = generated(colors.clone(), TextureSettings::default());
    assert_eq!(srgb.mips[1].data, box_level1(&colors, gamma_color));
    // A linear texture filters the gamma-encoded colour.
    let linear = generated(
        colors.clone(),
        TextureSettings {
            srgb: false,
            ..TextureSettings::default()
        },
    );
    let gamma: Vec<[f32; 4]> = colors.iter().map(|&c| gamma_color(c)).collect();
    assert_eq!(linear.mips[1].data, box_level1(&gamma, |c| c));
    // The top level is the gamma encoding in bytes either way, and differs from the bytes' own
    // filtering below it (the case the floats decide).
    assert_eq!(srgb.mips[0].data, linear.mips[0].data);
    let bytes = import_generated(
        "Generated",
        4,
        4,
        GeneratedTexels::Rgba8(srgb.mips[0].data.clone()),
        &Value::Null,
        TextureSettings {
            srgb: false,
            ..TextureSettings::default()
        },
    )
    .unwrap();
    assert_ne!(bytes.mips[1].data, linear.mips[1].data);
}

#[test]
fn generated_linear_colors_whose_import_changes_them_filter_bytes() {
    // Alpha source None makes the half-transparent colour opaque: the floats no longer describe
    // the top level, which is filtered as bytes are.
    let settings = TextureSettings {
        alpha_source: AlphaSource::None,
        srgb: false,
        ..TextureSettings::default()
    };
    let texture = generated(float_colors(0.5), settings.clone());
    assert!(texture.mips[0].data.chunks(4).all(|p| p[3] == 255));
    let bytes = import_generated(
        "Generated",
        4,
        4,
        GeneratedTexels::Rgba8(texture.mips[0].data.clone()),
        &Value::Null,
        settings,
    )
    .unwrap();
    assert_eq!(texture.mips[1].data, bytes.mips[1].data);
}

/// A cube's faces given as floats are convolved as the importer convolves a reflection cube read
/// from an image: every level down to one texel, the same texels.
#[test]
fn a_cube_of_faces_is_convolved_as_an_imported_one() {
    let size = 8u32;
    let faces: [Vec<f32>; 6] = std::array::from_fn(|face| {
        (0..size * size)
            .flat_map(|i| [face as f32 * 0.1 + (i % 3) as f32 * 0.05, 0.25, 0.5, 1.0])
            .collect()
    });
    let levels = convolve_cube(size, &faces);
    assert_eq!(levels.len(), 4);
    for (level, faces) in levels.iter().enumerate() {
        let side = (size >> level) as usize;
        assert!(faces.iter().all(|f| f.len() == side * side * 4));
    }
    // The same faces as a 6:1 strip through the importer's path.
    let mut data = Vec::new();
    for y in 0..size as usize {
        for face in &faces {
            for x in 0..size as usize {
                let at = 4 * (y * size as usize + x);
                data.extend(face[at..at + 4].iter().flat_map(|v| v.to_le_bytes()));
            }
        }
    }
    let image = Image {
        width: size * 6,
        height: size,
        format: TextureFormat::Rgba32F,
        data,
    };
    let chains = specular::convolve(&cubemap::faces(&image, cubemap::Layout::HorizontalStrip, 0));
    for (level, faces) in levels.iter().enumerate() {
        for (face, texels) in faces.iter().enumerate() {
            let imported: Vec<f32> = chains[face][level]
                .data
                .chunks(4)
                .map(|c| f32::from_le_bytes(c.try_into().unwrap()))
                .collect();
            assert_eq!(texels, &imported, "level {level} face {face}");
        }
    }
}

/// A PNG of `samples` (one row of RGBA, 8 or 16 bits a sample) with optional sRGB and gAMA chunks.
fn png_with_chunks(samples: &[u16], deep: bool, srgb: bool, gama: Option<u32>) -> Vec<u8> {
    fn chunk(out: &mut Vec<u8>, kind: &[u8; 4], data: &[u8]) {
        out.extend((data.len() as u32).to_be_bytes());
        let start = out.len();
        out.extend(kind);
        out.extend(data);
        let crc = crc32fast::hash(&out[start..]);
        out.extend(crc.to_be_bytes());
    }
    let width = (samples.len() / 4) as u32;
    let mut header = width.to_be_bytes().to_vec();
    header.extend(1u32.to_be_bytes());
    header.extend([if deep { 16 } else { 8 }, 6, 0, 0, 0]);
    let mut raw = vec![0u8];
    for &s in samples {
        if deep {
            raw.extend(s.to_be_bytes());
        } else {
            raw.push(s as u8);
        }
    }
    let mut z = flate2::write::ZlibEncoder::new(Vec::new(), flate2::Compression::default());
    std::io::Write::write_all(&mut z, &raw).unwrap();
    let mut out = b"\x89PNG\r\n\x1a\n".to_vec();
    chunk(&mut out, b"IHDR", &header);
    if srgb {
        chunk(&mut out, b"sRGB", &[0]);
    }
    if let Some(g) = gama {
        chunk(&mut out, b"gAMA", &g.to_be_bytes());
    }
    chunk(&mut out, b"IDAT", &z.finish().unwrap());
    chunk(&mut out, b"IEND", &[]);
    out
}

fn decoded(bytes: &[u8], png_gamma: bool) -> Vec<u8> {
    decode(Path::new("Gamma.png"), bytes, false, png_gamma)
        .unwrap()
        .data
}

/// A PNG's gamma corrects its colour for a 2.2 screen, not its alpha, unless ignorePngGamma
/// (tests/projects/textureplatforms gamma.Gamma100000 and gamma.Gamma100000Ignored: 240 reads 248,
/// 15 reads 70 at gamma 1.0).
#[test]
fn a_png_gamma_corrects_its_colour() {
    let samples = [240, 15, 0, 208, 255, 128, 1, 3];
    let png = png_with_chunks(&samples, false, false, Some(100_000));
    assert_eq!(decoded(&png, true)[..4], [248, 70, 0, 208]);
    assert_eq!(decoded(&png, true)[4..7], [255, 186, 21]);
    assert_eq!(decoded(&png, false), samples.map(|s| s as u8));
    // An sRGB chunk stands for the screen's own gamma: no correction (gamma.Gamma100000Srgb).
    let srgb = png_with_chunks(&samples, false, true, Some(100_000));
    assert_eq!(decoded(&srgb, true), samples.map(|s| s as u8));
}

/// The correction applies outside 5% of none (gamma.Gamma43000 changes, gamma.Gamma47000 and
/// gamma.Gamma45455 do not), never for a zero gamma (gamma.Gamma0).
#[test]
fn a_png_gamma_within_five_percent_of_the_screens_is_left_out() {
    assert_eq!(png_gamma_exponent(100_000), Some(0.45455));
    assert_eq!(png_gamma_exponent(220_000), Some(0.20661));
    assert_eq!(png_gamma_exponent(43_000), Some(1.05708));
    // Nor for one libpng rejects (gamma.Gamma10).
    for none in [47_000, 45_455, 0, 10] {
        assert_eq!(png_gamma_exponent(none), None, "{none}");
    }
    // gamma.Gamma43000's first texel: 240, 15, 144 read 239, 13, 139.
    let png = png_with_chunks(&[240, 15, 144, 208], false, false, Some(43_000));
    assert_eq!(decoded(&png, true), [239, 13, 139, 208]);
}

/// A gAMA chunk after the palette is out of place and ignored (gamma.Gamma100000Late); before it,
/// it applies (240, 15, 144 read 248, 70, 197 at gamma 1.0, gamma.Gamma100000Palette).
#[test]
fn a_png_gamma_after_the_palette_is_ignored() {
    fn chunk(kind: &[u8; 4], data: &[u8]) -> Vec<u8> {
        let mut out = (data.len() as u32).to_be_bytes().to_vec();
        out.extend(kind);
        out.extend(data);
        out.extend(crc32fast::hash(&out[4..]).to_be_bytes());
        out
    }
    let gama = chunk(b"gAMA", &100_000u32.to_be_bytes());
    let plte = chunk(b"PLTE", &[240, 15, 144]);
    let mut z = flate2::write::ZlibEncoder::new(Vec::new(), flate2::Compression::default());
    std::io::Write::write_all(&mut z, &[0, 0]).unwrap();
    let data = chunk(b"IDAT", &z.finish().unwrap());
    let header = chunk(b"IHDR", &[0, 0, 0, 1, 0, 0, 0, 1, 8, 3, 0, 0, 0]);
    let file = |chunks: &[&[u8]]| {
        let mut out = b"\x89PNG\r\n\x1a\n".to_vec();
        out.extend(&header);
        for c in chunks {
            out.extend(*c);
        }
        out.extend(&data);
        out.extend(chunk(b"IEND", &[]));
        out
    };
    assert_eq!(decoded(&file(&[&plte, &gama]), true), [240, 15, 144, 255]);
    assert_eq!(decoded(&file(&[&gama, &plte]), true), [248, 70, 197, 255]);
}

/// A 16-bit PNG is corrected at 16 bits, then narrowed (gamma.Gamma100000Deep's first texel:
/// 61455, 4080, 61680 read 248, 72, 248; its alpha 64815 reads 252).
#[test]
fn a_deep_png_gamma_corrects_before_narrowing() {
    let png = png_with_chunks(&[61455, 4080, 61680, 64815], true, false, Some(100_000));
    assert_eq!(decoded(&png, true), [248, 72, 248, 252]);
    assert_eq!(decoded(&png, false), [239, 16, 240, 252]);
}

/// A texture whose .meta holds its GUID alone imports as a cube map (tests/projects/guidonlymetas
/// texture.Square); one of an aspect whose AutoCubemap layout is not measured (1.53) imports as a
/// 2D texture, as before, rather than failing.
#[test]
fn a_guid_only_texture_imports_as_a_cube_map_where_its_layout_is_measured() {
    use crate::Importer;
    let png = |width, height| {
        let image = image::RgbaImage::from_pixel(width, height, image::Rgba([10, 20, 30, 255]));
        let mut bytes = Vec::new();
        image
            .write_to(
                &mut std::io::Cursor::new(&mut bytes),
                image::ImageFormat::Png,
            )
            .unwrap();
        bytes
    };
    let meta =
        unbound_yaml::parse_value("fileFormatVersion: 2\nguid: 0123456789abcdef0123456789abcdef\n")
            .unwrap();
    let importer = TextureImporter {
        oldest_settings_measured: true,
        ..TextureImporter::default()
    };
    let cube = importer
        .import(Path::new("Square.png"), &png(16, 16), &meta)
        .unwrap();
    assert_eq!((cube.settings.shape, cube.width), (TextureShape::Cube, 8));
    let flat = importer
        .import(Path::new("Between.png"), &png(153, 100), &meta)
        .unwrap();
    assert_eq!(flat.settings.shape, TextureShape::Texture2D);
    // The one rule the importer's settings and the written sections take too, from the header.
    assert!(guid_only_cube_measured(
        Path::new("Square.png"),
        &png(16, 16)
    ));
    assert!(guid_only_cube_measured(
        Path::new("Long.png"),
        &png(256, 16)
    ));
    assert!(!guid_only_cube_measured(
        Path::new("Between.png"),
        &png(153, 100)
    ));
    assert!(!guid_only_cube_measured(
        Path::new("Broken.png"),
        b"not an image"
    ));
    let mut psd = b"8BPS\0\x01\0\0\0\0\0\0\0\x03".to_vec();
    psd.extend(100u32.to_be_bytes());
    psd.extend(153u32.to_be_bytes());
    assert!(!guid_only_cube_measured(Path::new("Between.psd"), &psd));
    psd[18..22].copy_from_slice(&100u32.to_be_bytes());
    assert!(guid_only_cube_measured(Path::new("Square.psd"), &psd));
    // A format its content does not name (TGA) is read by its extension, as the import reads it.
    let mut tga = Vec::new();
    image::RgbaImage::from_pixel(16, 16, image::Rgba([1, 2, 3, 255]))
        .write_to(&mut std::io::Cursor::new(&mut tga), image::ImageFormat::Tga)
        .unwrap();
    assert_eq!(
        guid_only_image_size(Path::new("Sky.tga"), &tga),
        Some((16, 16))
    );
    // An RGB EXR whose data window (64x56) is not its display window (64x64): the display
    // window, which the decoder (the image crate's) reads it as.
    use exr::prelude::*;
    let layer = Layer::new(
        (64, 56),
        LayerAttributes::default(),
        Encoding::UNCOMPRESSED,
        SpecificChannels::rgb(|_: Vec2<usize>| (0.5f32, 0.5f32, 0.5f32)),
    );
    let mut cropped = Image::from_layer(layer);
    cropped.attributes.display_window = exr::meta::attribute::IntegerBounds::new((0, 0), (64, 64));
    let mut exr_bytes = std::io::Cursor::new(Vec::new());
    cropped.write().to_buffered(&mut exr_bytes).unwrap();
    let exr_bytes = exr_bytes.into_inner();
    assert_eq!(
        image::load_from_memory_with_format(&exr_bytes, image::ImageFormat::OpenExr)
            .map(|i| (i.width(), i.height()))
            .ok(),
        Some((64, 64))
    );
    assert_eq!(
        guid_only_image_size(Path::new("Sky.exr"), &exr_bytes),
        Some((64, 64))
    );
}

/// The importer's ignoreMipmapLimit, and its former name in a .meta written before the rename;
/// absent, the limit applies.
#[test]
fn the_mipmap_limit_flag_reads_its_former_name_too() {
    let flag = |extra: &str| {
        settings(
            &format!("TextureImporter:\n  serializedVersion: 13\n{extra}"),
            "Standalone",
        )
        .ignore_mipmap_limit
    };
    assert!(flag("  ignoreMipmapLimit: 1\n"));
    assert!(flag("  ignoreMasterTextureLimit: 1\n"));
    assert!(!flag(
        "  ignoreMipmapLimit: 0\n  ignoreMasterTextureLimit: 1\n"
    ));
    assert!(!flag(""));
}

/// A section of no serialized version whose platform list has no default entry reads the
/// uncompressed one its importer adds in the measured families (tests/projects/spritemeta
/// texture/SaveKeep, KeepWrap*: RGB24; platform/BareDefault: uncompressed); one with a default
/// entry reads it (SaveClear: DXT1); other sections, and other families, keep the platform
/// settings' default, compressed.
#[test]
fn an_oldest_section_without_a_default_entry_is_uncompressed() {
    let measured = |meta: &str| {
        TextureSettings::read_measured(
            &unbound_yaml::parse_value(meta).unwrap(),
            "Standalone",
            true,
        )
    };
    let sprite = "TextureImporter:\n  textureType: 8\n  spriteMode: 1\n";
    let s = measured(sprite);
    assert!(s.uncompressed);
    assert_eq!(s.compression, 0);
    assert!(!settings(sprite, "Standalone").uncompressed);
    assert!(measured("TextureImporter:\n  textureType: 0\n").uncompressed);
    let entry = format!(
        "{sprite}  platformSettings:\n  - serializedVersion: 4\n    buildTarget: DefaultTexturePlatform\n    textureCompression: 1\n"
    );
    assert!(!measured(&entry).uncompressed);
    let current = sprite.replace(
        "TextureImporter:\n",
        "TextureImporter:\n  serializedVersion: 13\n",
    );
    assert!(!measured(&current).uncompressed);
    // Settings without a texture section (no section to read) keep the platform settings' default.
    assert!(!measured("fileFormatVersion: 2\n").uncompressed);
}

#[test]
fn decodes_24bit_tga_with_nonzero_attribute_bits() {
    // 2x2 uncompressed 24-bit BGR TGA with image descriptor byte 0x08 (8 attribute bits, as
    // SpeedTree Modeler writes on opaque 24-bit bark textures).
    let mut tga = vec![0u8; 18 + 2 * 2 * 3];
    tga[2] = 2; // uncompressed truecolor
    tga[12..14].copy_from_slice(&2u16.to_le_bytes());
    tga[14..16].copy_from_slice(&2u16.to_le_bytes());
    tga[16] = 24;
    tga[17] = 0x08;
    for px in tga[18..].chunks_exact_mut(3) {
        px.copy_from_slice(&[0x30, 0x20, 0x10]); // BGR -> RGB(0x10, 0x20, 0x30)
    }
    let decoded = decode(Path::new("Bark.tga"), &tga, false, false).unwrap();
    assert_eq!((decoded.width, decoded.height), (2, 2));
    assert_eq!(&decoded.data[0..4], &[0x10, 0x20, 0x30, 255]);
    assert!(!decoded.has_alpha());
    assert_eq!(
        guid_only_image_size(Path::new("Bark.tga"), &tga),
        Some((2, 2))
    );

    // 6:1 strip 24-bit TGA with nonzero attribute bits is recognized as a measured cubemap layout.
    let mut strip = vec![0u8; 18 + 12 * 2 * 3];
    strip[2] = 2;
    strip[12..14].copy_from_slice(&12u16.to_le_bytes());
    strip[14..16].copy_from_slice(&2u16.to_le_bytes());
    strip[16] = 24;
    strip[17] = 0x08;
    assert_eq!(
        guid_only_image_size(Path::new("Sky.tga"), &strip),
        Some((12, 2))
    );
    assert!(guid_only_cube_measured(Path::new("Sky.tga"), &strip));
}

#[test]
fn valid_image_header_sniffs_magic_across_extensions_and_rejects_corrupt() {
    let dir = std::env::temp_dir().join(format!("unbound-tex-hdr-{}", std::process::id()));
    std::fs::create_dir_all(&dir).unwrap();

    // Valid JPEG bytes saved with a .png extension must still be accepted.
    let jpg_as_png = dir.join("Photo.png");
    std::fs::write(&jpg_as_png, [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10]).unwrap();
    assert!(has_valid_image_header(&jpg_as_png));

    // Valid PNG bytes saved with a .jpg extension.
    let png_as_jpg = dir.join("Sprite.jpg");
    std::fs::write(&png_as_jpg, b"\x89PNG\r\n\x1a\n\x00\x00").unwrap();
    assert!(has_valid_image_header(&png_as_jpg));

    // Valid EXR magic.
    let exr = dir.join("Sky.exr");
    std::fs::write(&exr, [0x76, 0x2F, 0x31, 0x01, 0x02, 0x00, 0x00, 0x00]).unwrap();
    assert!(has_valid_image_header(&exr));

    // TGA requires at least an 18-byte header when no container magic is present.
    let short_tga = dir.join("Short.tga");
    std::fs::write(&short_tga, [0u8; 17]).unwrap();
    assert!(!has_valid_image_header(&short_tga));
    let full_tga = dir.join("Full.tga");
    std::fs::write(&full_tga, [0u8; 18]).unwrap();
    assert!(has_valid_image_header(&full_tga));

    // Corrupt and empty PNG files fail header validation.
    let corrupt_png = dir.join("Corrupt.png");
    std::fs::write(&corrupt_png, b"NOTAPNG!").unwrap();
    assert!(!has_valid_image_header(&corrupt_png));
    let empty_png = dir.join("Empty.png");
    std::fs::write(&empty_png, b"").unwrap();
    assert!(!has_valid_image_header(&empty_png));

    std::fs::remove_dir_all(&dir).unwrap();
}

/// Matches the Unity 6000.0.71f1 Editor: `alphaIsTransparency` dilation runs on the source image
/// before `maxTextureSize` Mitchell downscaling so transparent background RGB does not bleed into
/// semi-transparent edges.
#[test]
fn alpha_dilation_runs_before_max_size_downscale() {
    let bytes = png(64, 64, |x, y| {
        if (24..40).contains(&x) && (24..40).contains(&y) {
            [255, 0, 0, 255]
        } else {
            [0, 0, 255, 0]
        }
    });
    let run = |max_size: u32, dilate: bool| {
        let meta = unbound_yaml::parse_value(&format!(
            "TextureImporter:\n  mipmaps:\n    enableMipMap: 0\n  nPOTScale: 0\n  \
             alphaUsage: 1\n  alphaIsTransparency: {}\n  textureCompression: 0\n  \
             platformSettings:\n  - buildTarget: DefaultTexturePlatform\n    \
             maxTextureSize: {max_size}\n    resizeAlgorithm: 0\n    textureFormat: 4\n",
            u8::from(dilate)
        ))
        .unwrap();
        TextureImporter::default()
            .import(Path::new("DilateOrder.png"), &bytes, &meta)
            .unwrap()
    };

    let dilated_down = run(32, true);
    assert_eq!((dilated_down.width, dilated_down.height), (32, 32));
    let mid_row = |tex: &ImportedTexture, x: usize| {
        let mid_y = tex.height as usize / 2;
        let i = (mid_y * tex.width as usize + x) * 4;
        [
            tex.mips[0].data[i],
            tex.mips[0].data[i + 1],
            tex.mips[0].data[i + 2],
            tex.mips[0].data[i + 3],
        ]
    };
    // Dilation turned transparent blue into transparent red before Mitchell downscaling.
    assert_eq!(mid_row(&dilated_down, 0), [255, 0, 0, 0]);
    assert_eq!(mid_row(&dilated_down, 11), [255, 0, 0, 28]);
    assert_eq!(mid_row(&dilated_down, 12), [255, 0, 0, 227]);
    assert_eq!(mid_row(&dilated_down, 15), [255, 0, 0, 255]);

    // Control without dilation: transparent blue bleeds into the downscaled edge texels.
    let undilated_down = run(32, false);
    assert_eq!(mid_row(&undilated_down, 0), [0, 0, 255, 0]);
    assert_eq!(mid_row(&undilated_down, 11), [28, 0, 227, 28]);
    assert_eq!(mid_row(&undilated_down, 12), [227, 0, 28, 227]);
    assert_eq!(mid_row(&undilated_down, 15), [255, 0, 0, 255]);

    // Without downscaling (`maxTextureSize >= src`), all transparent texels within Manhattan
    // distance 31 reach red; a corner at distance 32 (`(0, 16)` to `(24, 24)`) keeps blue.
    let dilated_full = run(64, true);
    assert_eq!((dilated_full.width, dilated_full.height), (64, 64));
    assert_eq!(mid_row(&dilated_full, 0), [255, 0, 0, 0]);
    assert_eq!(mid_row(&dilated_full, 24), [255, 0, 0, 255]);
    let far = (16 * 64) * 4;
    assert_eq!(&dilated_full.mips[0].data[far..far + 4], &[0, 0, 255, 0]);
}

#[test]
fn dilate_transparent_handles_edge_shapes_and_tile_seams() {
    // 1x1 transparent and 1x1 opaque.
    for px in [[10, 20, 30, 0], [10, 20, 30, 255]] {
        let mut img = Image {
            width: 1,
            height: 1,
            format: TextureFormat::Rgba8,
            data: px.to_vec(),
        };
        img.dilate_transparent();
        assert_eq!(img.data, px);
    }

    // All-opaque and all-transparent non-square images straddling tile boundaries (256).
    for alpha in [255u8, 0u8] {
        let original: Vec<u8> = (0..530 * 19)
            .flat_map(|i| [(i % 251) as u8, ((i * 3) % 251) as u8, 77, alpha])
            .collect();
        let mut img = Image {
            width: 530,
            height: 19,
            format: TextureFormat::Rgba8,
            data: original.clone(),
        };
        img.dilate_transparent();
        assert_eq!(img.data, original);
    }

    // Thin 1px vertical island at x = 256 (tile seam) on a 520x300 transparent canvas.
    let (w, h) = (520usize, 300usize);
    let mut data = vec![0u8; w * h * 4];
    for y in 240..272 {
        let i = (y * w + 256) * 4;
        data[i..i + 4].copy_from_slice(&[12, 200, 99, 255]);
    }
    let mut img = Image {
        width: w as u32,
        height: h as u32,
        format: TextureFormat::Rgba8,
        data,
    };
    img.dilate_transparent();
    // 31 px left and right of x = 256 take the island's colour with alpha 0; 32 px away stays 0.
    let at = |x: usize, y: usize| -> [u8; 4] {
        let i = (y * w + x) * 4;
        img.data[i..i + 4].try_into().unwrap()
    };
    assert_eq!(at(256 - 31, 256), [12, 200, 99, 0]);
    assert_eq!(at(256 + 31, 256), [12, 200, 99, 0]);
    assert_eq!(at(256 - 32, 256), [0, 0, 0, 0]);
    assert_eq!(at(256 + 32, 256), [0, 0, 0, 0]);
    assert_eq!(at(256, 256), [12, 200, 99, 255]);
}

#[test]
fn streaming_mitchell_and_bilinear_resize_preserve_large_dilated_image() {
    // 1024x1024 image with an opaque band spanning tile boundaries, dilated then downscaled to 256x256
    // via both Mitchell and Bilinear, and also upscaled (non-square).
    let (w, h) = (1024usize, 1024usize);
    let mut base = vec![0u8; w * h * 4];
    for y in 0..h {
        for x in 0..w {
            let i = (y * w + x) * 4;
            if (250..774).contains(&x) && (250..774).contains(&y) {
                base[i..i + 4].copy_from_slice(&[200, 80, 40, 255]);
            } else {
                base[i..i + 4].copy_from_slice(&[0, 0, 255, 0]);
            }
        }
    }
    let mut img = Image {
        width: w as u32,
        height: h as u32,
        format: TextureFormat::Rgba8,
        data: base,
    };
    img.dilate_transparent();
    let m = resize::mitchell(&img, 256, 256);
    assert_eq!((m.width, m.height), (256, 256));
    // Edge texels near the band boundary have dilated RGB (no blue bleed).
    let edge = (128 * 256 + 62) * 4;
    assert_eq!(m.data[edge], 200);
    assert_eq!(m.data[edge + 2], 40);
    assert!(m.data[edge + 3] > 0 && m.data[edge + 3] < 255);

    let b = img.resample_bilinear(256, 256);
    assert_eq!((b.width, b.height), (256, 256));
    assert_eq!(b.data[edge], 200);
    assert_eq!(b.data[edge + 2], 40);

    // Upsampling non-square RGBA8 through both Mitchell and Bilinear.
    let small = Image {
        width: 13,
        height: 7,
        format: TextureFormat::Rgba8,
        data: (0..13 * 7)
            .flat_map(|i| [(i * 7 % 256) as u8, (i * 13 % 256) as u8, 128, 255])
            .collect(),
    };
    let up_m = resize::mitchell(&small, 41, 35);
    let up_b = small.resample_bilinear(41, 35);
    assert_eq!(up_m.data.len(), 41 * 35 * 4);
    assert_eq!(up_b.data.len(), 41 * 35 * 4);
}

#[test]
fn texture_cache_header_and_lazy_mips_blob_roundtrip() {
    let dir = std::env::temp_dir().join(format!(
        "unbound-texture-header-lazy-{}",
        std::process::id()
    ));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();

    let source = dir.join("brick.png");
    let meta = dir.join("brick.png.meta");
    let png_bytes = png(16, 16, |x, y| {
        let i = y * 16 + x;
        [(i % 256) as u8, ((i * 3) % 256) as u8, 90, 255]
    });
    std::fs::write(&source, &png_bytes).unwrap();
    std::fs::write(
        &meta,
        "fileFormatVersion: 2\nguid: 1234567890abcdef1234567890abcdef\nTextureImporter:\n  textureType: 0\n  textureCompression: 1\n  mipmaps:\n    enableMipMap: 1\n",
    )
    .unwrap();

    let cache = crate::AssetCache::new(dir.join("cache"));
    let importer = TextureImporter::default();

    // Cold shallow import of a block-compressed texture skips eager CPU decode and redundant
    // `texture-mips` disk blobs, reconstructing CPU mips from `blocks` on demand while writing
    // the fast header.
    let (shallow, outcome) = cache
        .get_or_import_shallow_traced(&importer, &source, &meta)
        .unwrap();
    assert_eq!(outcome, crate::Outcome::Imported);
    assert!(shallow.blocks.is_some());
    assert!(shallow.mips_blob.is_none());
    assert!(!dir.join("cache").join(TEXTURE_MIPS_BLOB_KIND).exists());
    assert!(shallow.mips.is_empty());
    assert_eq!(shallow.mip_count(), 5);
    assert!(shallow.level(0, 0).is_none());
    let mut shallow_3d = (*shallow).clone();
    shallow_3d.settings.shape = TextureShape::Texture3D;
    assert!(shallow_3d.level(0, 0).is_none());

    // Header fast path matches the full texture metadata without decoding blocks or mips.
    let (_, header) = cache
        .get_header::<_, TextureSourceHeader>(&importer, &source, &meta)
        .unwrap();
    let header = header.expect("cached texture header");
    assert_eq!(header, TextureSourceHeader::from_texture(&shallow));
    assert_eq!((header.original_width, header.original_height), (16, 16));
    assert_eq!((header.width, header.height), (16, 16));
    assert!(!header.has_alpha);
    assert!(header.compressed_format.is_some());

    // Hydrated read restores all CPU mips identically to direct import and matches explicit ensure_mips.
    let (full, outcome) = cache
        .get_or_import_traced(&importer, &source, &meta)
        .unwrap();
    assert_eq!(outcome, crate::Outcome::Hit);
    assert_eq!(full.mips.len(), 5);
    let direct = importer
        .import(
            &source,
            &png_bytes,
            &unbound_yaml::parse_value(&std::fs::read_to_string(&meta).unwrap()).unwrap(),
        )
        .unwrap();
    assert_eq!(full.mips, direct.mips);
    let mut hydrated = (*shallow).clone();
    hydrated.ensure_mips(&cache).unwrap();
    assert_eq!(hydrated.mips, full.mips);

    // Persisting index.bin lets a fresh cache instance serve the header via stat() alone.
    cache.save().unwrap();
    assert!(dir.join("cache/index.bin").is_file());
    let fresh = crate::AssetCache::new(dir.join("cache"));
    let (_, fresh_header) = fresh
        .get_header::<_, TextureSourceHeader>(&importer, &source, &meta)
        .unwrap();
    assert_eq!(fresh_header, Some(header));

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn cubemap_lazy_block_mips_match_direct_import() {
    let dir =
        std::env::temp_dir().join(format!("unbound-texture-cube-lazy-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();

    let source = dir.join("sky.png");
    let meta = dir.join("sky.png.meta");
    // 32x16 equirectangular panorama imports as 6-face 8x8 cubemap with BC1 blocks.
    let png_bytes = png(32, 16, |x, y| {
        [((x * 7) % 256) as u8, ((y * 15) % 256) as u8, 128, 255]
    });
    std::fs::write(&source, &png_bytes).unwrap();
    std::fs::write(
        &meta,
        "fileFormatVersion: 2\nguid: abcdef1234567890abcdef1234567890\nTextureImporter:\n  textureType: 0\n  textureShape: 2\n  textureCompression: 1\n  mipmaps:\n    enableMipMap: 1\n",
    )
    .unwrap();

    let cache = crate::AssetCache::new(dir.join("cache"));
    let importer = TextureImporter::default();

    let (shallow, _) = cache
        .get_or_import_shallow_traced(&importer, &source, &meta)
        .unwrap();
    assert!(shallow.blocks.is_some());
    assert!(shallow.blocks_top_down);
    assert!(shallow.mips_blob.is_none());
    assert!(shallow.mips.is_empty());

    let (full, outcome) = cache
        .get_or_import_traced(&importer, &source, &meta)
        .unwrap();
    assert_eq!(outcome, crate::Outcome::Hit);
    let direct = importer
        .import(
            &source,
            &png_bytes,
            &unbound_yaml::parse_value(&std::fs::read_to_string(&meta).unwrap()).unwrap(),
        )
        .unwrap();
    assert_eq!(full.mips, direct.mips);

    let _ = std::fs::remove_dir_all(&dir);
}

/// In `TextureImporter` `serializedVersion >= 4`, `platformSettings` is authoritative: when
/// `platformSettings` is empty or lacks `DefaultTexturePlatform` (and the active build target is
/// not overridden), Unity synthesizes default platform settings (`Automatic`, `Compressed`,
/// `maxTextureSize = 2048`, `compressionQuality = 50`) and ignores the legacy top-level
/// `textureFormat` / `maxTextureSize` / `compressionQuality` unless their `*Set` flag is nonzero.
#[test]
fn modern_meta_without_default_platform_ignores_legacy_top_level_fields() {
    let opaque = png(16, 16, |x, y| [(x * 16) as u8, (y * 16) as u8, 80, 255]);
    let import = |meta: &str| {
        let parsed = unbound_yaml::parse_value(meta).unwrap();
        TextureImporter {
            compress: true,
            ..TextureImporter::default()
        }
        .import(Path::new("Assets/tile.png"), &opaque, &parsed)
        .unwrap()
    };

    // serializedVersion: 13 with empty platformSettings and legacy textureFormat: 1 (Alpha8),
    // maxTextureSize: 8, compressionQuality: 90, all *Set flags 0.
    let empty_v13 = import(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 mipmaps:\n\
         \x20   sRGBTexture: 1\n\
         \x20 textureFormat: 1\n\
         \x20 maxTextureSize: 8\n\
         \x20 compressionQuality: 90\n\
         \x20 maxTextureSizeSet: 0\n\
         \x20 compressionQualitySet: 0\n\
         \x20 textureFormatSet: 0\n\
         \x20 platformSettings: []\n",
    );
    assert_eq!(empty_v13.settings.explicit_format, None);
    assert_eq!(empty_v13.settings.max_size, 2048);
    assert_eq!(empty_v13.settings.compression, 1);
    assert_eq!(empty_v13.settings.compression_quality, 50);
    assert_eq!(empty_v13.width, 16);
    assert_eq!(empty_v13.height, 16);
    assert_eq!(empty_v13.reported_format(), Some(10)); // DXT1, not Alpha8!
    assert_eq!(empty_v13.gpu_channel(), None);

    // serializedVersion: 7 with empty platformSettings and legacy textureFormat: 1.
    let empty_v7 = import(
        "TextureImporter:\n\
         \x20 serializedVersion: 7\n\
         \x20 textureFormat: 1\n\
         \x20 textureFormatSet: 0\n\
         \x20 platformSettings: []\n",
    );
    assert_eq!(empty_v7.settings.explicit_format, None);
    assert_eq!(empty_v7.reported_format(), Some(10));

    // Missing DefaultTexturePlatform with a non-overridden Standalone entry ignores both the
    // non-overridden entry and the legacy top-level textureFormat: 1.
    let no_default = import(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 textureFormat: 1\n\
         \x20 textureFormatSet: 0\n\
         \x20 platformSettings:\n\
         \x20 - serializedVersion: 4\n\
         \x20   buildTarget: Standalone\n\
         \x20   maxTextureSize: 8\n\
         \x20   textureFormat: 1\n\
         \x20   overridden: 0\n",
    );
    assert_eq!(no_default.settings.explicit_format, None);
    assert_eq!(no_default.settings.max_size, 2048);
    assert_eq!(no_default.reported_format(), Some(10));

    // Control: when Standalone IS overridden to textureFormat: 1 (Alpha8), it imports as Alpha8.
    let overridden_alpha8 = import(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 textureFormat: 1\n\
         \x20 textureFormatSet: 0\n\
         \x20 platformSettings:\n\
         \x20 - serializedVersion: 4\n\
         \x20   buildTarget: Standalone\n\
         \x20   maxTextureSize: 8\n\
         \x20   textureFormat: 1\n\
         \x20   overridden: 1\n",
    );
    assert_eq!(overridden_alpha8.settings.explicit_format, Some(1));
    assert_eq!(overridden_alpha8.settings.max_size, 8);
    assert_eq!(overridden_alpha8.width, 8);
    assert_eq!(
        overridden_alpha8.reported_format(),
        Some(unity_format::ALPHA8)
    );
    assert_eq!(overridden_alpha8.gpu_channel(), Some(GpuChannel::Alpha));

    // Control: legacy *Set flags apply to the default platform when nonzero; textureFormatSet: 1
    // with an uncompressed legacy format (1 = Alpha8) sets compression to Uncompressed (0) while
    // keeping format Automatic (not Alpha8).
    let legacy_set_flags = import(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 textureFormat: 1\n\
         \x20 maxTextureSize: 8\n\
         \x20 compressionQuality: 85\n\
         \x20 maxTextureSizeSet: 1\n\
         \x20 compressionQualitySet: 1\n\
         \x20 textureFormatSet: 1\n\
         \x20 platformSettings: []\n",
    );
    assert_eq!(legacy_set_flags.settings.explicit_format, None);
    assert_eq!(legacy_set_flags.settings.max_size, 8);
    assert_eq!(legacy_set_flags.settings.compression, 0);
    assert_eq!(legacy_set_flags.settings.compression_quality, 85);
    assert_eq!(legacy_set_flags.width, 8);
    assert_eq!(
        legacy_set_flags.reported_format(),
        Some(unity_format::RGB24)
    );

    // Control: textureFormatSet: 1 with BC7 (25) selects CompressedHQ (2), and with AutomaticCrunched (-5)
    // enables crunchedCompression.
    let bc7_set = import(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 textureFormat: 25\n\
         \x20 textureFormatSet: 1\n\
         \x20 platformSettings: []\n",
    );
    assert_eq!(bc7_set.settings.explicit_format, None);
    assert_eq!(bc7_set.settings.compression, 2);
    assert_eq!(bc7_set.reported_format(), Some(25));

    let crunched_set = import(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 textureFormat: -5\n\
         \x20 textureFormatSet: 1\n\
         \x20 platformSettings: []\n",
    );
    assert_eq!(crunched_set.settings.explicit_format, None);
    assert_eq!(crunched_set.settings.compression, 1);
    assert!(crunched_set.settings.crunched);

    // Control: textureFormatSet: 1 clears explicit_format and crunchedCompression from an
    // existing DefaultTexturePlatform entry when selecting an uncompressed legacy format.
    let clears_default = import(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 textureFormat: 1\n\
         \x20 textureFormatSet: 1\n\
         \x20 platformSettings:\n\
         \x20 - serializedVersion: 4\n\
         \x20   buildTarget: DefaultTexturePlatform\n\
         \x20   textureFormat: 12\n\
         \x20   textureCompression: 1\n\
         \x20   crunchedCompression: 1\n\
         \x20   overridden: 0\n",
    );
    assert_eq!(clears_default.settings.explicit_format, None);
    assert_eq!(clears_default.settings.compression, 0);
    assert!(clears_default.settings.uncompressed);
    assert!(!clears_default.settings.crunched);
    assert_eq!(clears_default.reported_format(), Some(unity_format::RGB24));

    // Boundary: serializedVersion 4 uses platformSettings defaults (ignoring unset legacy
    // textureFormat: 1), whereas serializedVersion 3 falls back to top-level textureFormat: 1.
    let v4 = import(
        "TextureImporter:\n\
         \x20 serializedVersion: 4\n\
         \x20 textureFormat: 1\n\
         \x20 textureFormatSet: 0\n\
         \x20 platformSettings: []\n",
    );
    assert_eq!(v4.settings.explicit_format, None);
    assert_eq!(v4.reported_format(), Some(10));

    let v3 = import(
        "TextureImporter:\n\
         \x20 serializedVersion: 3\n\
         \x20 textureFormat: 1\n\
         \x20 textureFormatSet: 0\n\
         \x20 platformSettings: []\n",
    );
    assert_eq!(v3.settings.explicit_format, Some(1));
    assert_eq!(v3.reported_format(), Some(unity_format::ALPHA8));
}

#[test]
fn desktop_mobile_compression_bypass_skips_bc7_on_unsupported_mobile_fallback() {
    let measured = unbound_compat::TextureCompressionRules::for_version(
        unbound_compat::UnityVersion::new(6000, 0, 71),
    );
    // 20x12 is multiple-of-4 and non-power-of-two: mipless automatic ETC_RGB4 hits
    // Storage::Unsupported("automatic ETC_RGB4 textures whose sides are not powers of two").
    let rgb = png(20, 12, |x, y| [(x * 11) as u8, (y * 19) as u8, 80, 255]);
    let meta = unbound_yaml::parse_value(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 nPOTScale: 0\n\
         \x20 alphaUsage: 0\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 0\n\
         \x20   sRGBTexture: 1\n\
         \x20 isReadable: 0\n\
         \x20 platformSettings:\n\
         \x20 - buildTarget: DefaultTexturePlatform\n\
         \x20   maxTextureSize: 2048\n\
         \x20   textureFormat: -1\n\
         \x20   textureCompression: 1\n",
    )
    .unwrap();
    let make = |bypass: MobileCompressionBypass| TextureImporter {
        build_target: "Android".into(),
        compress: true,
        gamma: true,
        project: ProjectCompression {
            default_formats: vec![("Android".into(), COMPRESSION_ETC)],
            encoders: measured,
            ..ProjectCompression::default()
        },
        mobile_compression_bypass: Some(bypass),
        ..TextureImporter::default()
    };

    let bypassed = make(MobileCompressionBypass::ALL)
        .import(Path::new("Assets/ui_banner.png"), &rgb, &meta)
        .unwrap();
    assert!(bypassed.approximation.is_some());
    assert!(bypassed.bc7.is_none());
    assert_eq!(bypassed.width, 20);
    assert_eq!(bypassed.height, 12);

    // Control: exact mode (no bypass) still builds BC7 fallback blocks for GPU upload.
    let exact = make(MobileCompressionBypass::NONE)
        .import(Path::new("Assets/ui_banner.png"), &rgb, &meta)
        .unwrap();
    assert_eq!(exact.approximation, bypassed.approximation);
    assert!(exact.bc7.is_some());
}

#[test]
fn desktop_mobile_compression_bypass_preserves_format_and_channel_semantics() {
    let measured = unbound_compat::TextureCompressionRules::for_version(
        unbound_compat::UnityVersion::new(6000, 0, 71),
    );
    let rgba = png(32, 32, |x, y| {
        [
            (x * 7) as u8,
            (y * 7) as u8,
            ((x + y) * 3) as u8,
            if x < 16 { 96 } else { 255 },
        ]
    });
    let make_importer =
        |target: &str, default_fmt: i32, bypass: Option<MobileCompressionBypass>| TextureImporter {
            build_target: target.into(),
            compress: true,
            project: ProjectCompression {
                default_formats: vec![("Android".into(), default_fmt)],
                encoders: measured,
                ..ProjectCompression::default()
            },
            mobile_compression_bypass: bypass,
            ..TextureImporter::default()
        };

    // 1. Android ASTC 6x6: bypass skips CPU ASTC blocks, keeps RGBA8 mips, preserves format 50.
    let meta_default = unbound_yaml::parse_value(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 1\n\
         \x20   sRGBTexture: 1\n\
         \x20 isReadable: 1\n\
         \x20 platformSettings:\n\
         \x20 - buildTarget: DefaultTexturePlatform\n\
         \x20   maxTextureSize: 2048\n\
         \x20   textureFormat: -1\n\
         \x20   textureCompression: 1\n",
    )
    .unwrap();
    let exact_astc = make_importer(
        "Android",
        COMPRESSION_ASTC,
        Some(MobileCompressionBypass::NONE),
    )
    .import(Path::new("Assets/hero.png"), &rgba, &meta_default)
    .unwrap();
    let bypassed_astc = make_importer(
        "Android",
        COMPRESSION_ASTC,
        Some(MobileCompressionBypass::ALL),
    )
    .import(Path::new("Assets/hero.png"), &rgba, &meta_default)
    .unwrap();
    assert!(exact_astc.blocks.is_some());
    assert!(bypassed_astc.blocks.is_none());
    assert!(bypassed_astc.bc7.is_none());
    assert!(bypassed_astc.is_compressed());
    assert_eq!(
        bypassed_astc.deferred_block_format,
        Some(BlockFormat::Astc6x6)
    );
    assert_eq!(
        bypassed_astc.reported_format(),
        exact_astc.reported_format()
    );
    assert_eq!(bypassed_astc.reported_format(), Some(50));
    assert_eq!(
        TextureSourceHeader::from_texture(&bypassed_astc).compressed_format,
        Some(50)
    );
    assert_eq!(bypassed_astc.mip_count(), exact_astc.mip_count());
    assert_eq!(bypassed_astc.mips.len(), bypassed_astc.mip_count());
    assert!(bypassed_astc.srgb);
    assert!(bypassed_astc.is_readable);
    assert!(bypassed_astc.has_alpha);

    // 2. Android ETC2_RGB opaque override: bypass sets mip alpha to 255, keeps format 45,
    //    and preserves source has_alpha parity with exact import (DoesSourceTextureHaveAlpha).
    let meta_etc2_rgb = unbound_yaml::parse_value(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 1\n\
         \x20   sRGBTexture: 1\n\
         \x20 platformSettings:\n\
         \x20 - buildTarget: Android\n\
         \x20   overridden: 1\n\
         \x20   textureFormat: 45\n\
         \x20   textureCompression: 1\n",
    )
    .unwrap();
    let exact_etc2 = make_importer(
        "Android",
        COMPRESSION_ETC2,
        Some(MobileCompressionBypass::NONE),
    )
    .import(Path::new("Assets/opaque.png"), &rgba, &meta_etc2_rgb)
    .unwrap();
    let bypassed_etc2 = make_importer(
        "Android",
        COMPRESSION_ETC2,
        Some(MobileCompressionBypass::ALL),
    )
    .import(Path::new("Assets/opaque.png"), &rgba, &meta_etc2_rgb)
    .unwrap();
    assert!(bypassed_etc2.blocks.is_none());
    assert!(bypassed_etc2.bc7.is_none());
    assert_eq!(bypassed_etc2.reported_format(), Some(45));
    assert_eq!(bypassed_etc2.has_alpha, exact_etc2.has_alpha);
    assert_eq!(
        TextureSourceHeader::from_texture(&bypassed_etc2).has_alpha,
        TextureSourceHeader::from_texture(&exact_etc2).has_alpha
    );
    assert!(
        bypassed_etc2.mips[0]
            .data
            .chunks_exact(4)
            .all(|p| p[3] == 255)
    );

    // 2b. Android ETC2_RGBA1 punchthrough alpha: alpha < 128 -> [0,0,0,0], >= 128 -> a=255.
    let meta_etc2_rgba1 = unbound_yaml::parse_value(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 0\n\
         \x20   sRGBTexture: 1\n\
         \x20 platformSettings:\n\
         \x20 - buildTarget: Android\n\
         \x20   overridden: 1\n\
         \x20   textureFormat: 46\n\
         \x20   textureCompression: 1\n",
    )
    .unwrap();
    let bypassed_rgba1 = make_importer(
        "Android",
        COMPRESSION_ETC2,
        Some(MobileCompressionBypass::ALL),
    )
    .import(Path::new("Assets/punch.png"), &rgba, &meta_etc2_rgba1)
    .unwrap();
    assert_eq!(bypassed_rgba1.reported_format(), Some(46));
    assert_eq!(bypassed_rgba1.gpu_channel(), None);
    let punch_px = &bypassed_rgba1.mips[0].data;
    assert_eq!(&punch_px[0..4], &[0, 0, 0, 0]);
    assert_eq!(punch_px[16 * 4 + 3], 255);

    // 3. Android SingleChannel Red & Alpha under ASTC vs EAC_R: swizzles, has_alpha, and
    //    gpu_channel match exact imports.
    let meta_single_red = unbound_yaml::parse_value(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 textureType: 10\n\
         \x20 singleChannelComponent: 1\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 0\n\
         \x20   sRGBTexture: 0\n\
         \x20 platformSettings:\n\
         \x20 - buildTarget: DefaultTexturePlatform\n\
         \x20   textureFormat: -1\n\
         \x20   textureCompression: 1\n",
    )
    .unwrap();
    let astc_sc = make_importer(
        "Android",
        COMPRESSION_ASTC,
        Some(MobileCompressionBypass::ALL),
    )
    .import(Path::new("Assets/mask.png"), &rgba, &meta_single_red)
    .unwrap();
    assert_eq!(astc_sc.reported_format(), Some(50));
    assert_eq!(astc_sc.gpu_channel(), None);
    assert!(
        astc_sc.mips[0]
            .data
            .chunks_exact(4)
            .all(|p| p[0] == p[1] && p[1] == p[2] && p[3] == 255)
    );
    let meta_single_alpha = unbound_yaml::parse_value(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 textureType: 10\n\
         \x20 singleChannelComponent: 0\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 0\n\
         \x20   sRGBTexture: 0\n\
         \x20 platformSettings:\n\
         \x20 - buildTarget: DefaultTexturePlatform\n\
         \x20   textureFormat: -1\n\
         \x20   textureCompression: 1\n",
    )
    .unwrap();
    let astc_alpha = make_importer(
        "Android",
        COMPRESSION_ASTC,
        Some(MobileCompressionBypass::ALL),
    )
    .import(
        Path::new("Assets/alpha_mask.png"),
        &rgba,
        &meta_single_alpha,
    )
    .unwrap();
    assert_eq!(astc_alpha.reported_format(), Some(50));
    assert_eq!(astc_alpha.gpu_channel(), None);
    assert!(
        astc_alpha.mips[0]
            .data
            .chunks_exact(4)
            .all(|p| p[0] == 0 && p[1] == 0 && p[2] == 0)
    );
    assert_eq!(astc_alpha.mips[0].data[3], 96);
    assert_eq!(astc_alpha.mips[0].data[16 * 4 + 3], 255);

    let exact_eac_sc = make_importer(
        "Android",
        COMPRESSION_ETC2,
        Some(MobileCompressionBypass::NONE),
    )
    .import(Path::new("Assets/mask.png"), &rgba, &meta_single_red)
    .unwrap();
    let eac_sc = make_importer(
        "Android",
        COMPRESSION_ETC2,
        Some(MobileCompressionBypass::ALL),
    )
    .import(Path::new("Assets/mask.png"), &rgba, &meta_single_red)
    .unwrap();
    assert_eq!(eac_sc.reported_format(), Some(41)); // EAC_R
    assert_eq!(eac_sc.gpu_channel(), exact_eac_sc.gpu_channel());
    assert_eq!(eac_sc.gpu_channel(), None);
    assert_eq!(eac_sc.has_alpha, exact_eac_sc.has_alpha);
    assert_eq!(
        TextureSourceHeader::from_texture(&eac_sc).has_alpha,
        TextureSourceHeader::from_texture(&exact_eac_sc).has_alpha
    );
    assert!(
        eac_sc.mips[0]
            .data
            .chunks_exact(4)
            .all(|p| p[1] == 0 && p[2] == 0 && p[3] == 255)
    );

    // 4. Android ETC2_RGBA8 Crunch: bypass skips Crunch encode/transcode and keeps format 65.
    let meta_crunch = unbound_yaml::parse_value(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 0\n\
         \x20   sRGBTexture: 1\n\
         \x20 platformSettings:\n\
         \x20 - buildTarget: Android\n\
         \x20   overridden: 1\n\
         \x20   textureFormat: 65\n\
         \x20   crunchedCompression: 1\n\
         \x20   compressionQuality: 50\n",
    )
    .unwrap();
    let bypassed_crunch = make_importer(
        "Android",
        COMPRESSION_ETC2,
        Some(MobileCompressionBypass::ALL),
    )
    .import(Path::new("Assets/crunch.png"), &rgba, &meta_crunch)
    .unwrap();
    assert!(bypassed_crunch.blocks.is_none());
    assert!(bypassed_crunch.crunched.is_none());
    assert!(bypassed_crunch.is_compressed());
    assert_eq!(bypassed_crunch.reported_format(), Some(65));
    assert_eq!(
        TextureSourceHeader::from_texture(&bypassed_crunch).compressed_format,
        Some(47)
    );

    // 5. Control: Standalone BC compression is NEVER bypassed even with MobileCompressionBypass::ALL.
    let standalone_bc = make_importer(
        "Standalone",
        COMPRESSION_ASTC,
        Some(MobileCompressionBypass::ALL),
    )
    .import(Path::new("Assets/hero.png"), &rgba, &meta_default)
    .unwrap();
    assert!(standalone_bc.blocks.is_some());
    assert_eq!(standalone_bc.deferred_block_format, None);
    assert_eq!(standalone_bc.reported_format(), Some(12)); // DXT5

    // 6. Cache isolation & ForceExactMobileCompressionGuard lazy fallback:
    //    bypassed and exact entries get distinct cache keys and never collide.
    let dir = std::env::temp_dir().join(format!("unbound-tex-bypass-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(dir.join("Assets")).unwrap();
    let src = dir.join("Assets/hero.png");
    let meta_path = dir.join("Assets/hero.png.meta");
    std::fs::write(&src, &rgba).unwrap();
    std::fs::write(
        &meta_path,
        "fileFormatVersion: 2\n\
         guid: 1234567890abcdef1234567890abcdef\n\
         TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 1\n\
         \x20   sRGBTexture: 1\n\
         \x20 platformSettings:\n\
         \x20 - buildTarget: DefaultTexturePlatform\n\
         \x20   maxTextureSize: 2048\n\
         \x20   textureFormat: -1\n\
         \x20   textureCompression: 1\n",
    )
    .unwrap();
    let cache = crate::AssetCache::for_project(&dir);
    let imp_bypass = make_importer(
        "Android",
        COMPRESSION_ASTC,
        Some(MobileCompressionBypass::ALL),
    );
    let imp_exact = make_importer(
        "Android",
        COMPRESSION_ASTC,
        Some(MobileCompressionBypass::NONE),
    );
    assert_ne!(imp_bypass.options_key(), imp_exact.options_key());
    let cached_bypass = cache
        .get_or_import_shallow(&imp_bypass, &src, &meta_path)
        .unwrap();
    assert!(cached_bypass.blocks.is_none());
    assert_eq!(cached_bypass.reported_format(), Some(50));
    let cached_exact = cache
        .get_or_import_shallow(&imp_exact, &src, &meta_path)
        .unwrap();
    assert!(cached_exact.blocks.is_some());
    assert_eq!(cached_exact.reported_format(), Some(50));

    // Verify ForceExactMobileCompressionGuard overrides a process-wide bypass policy on the
    // current thread (without mutating global state across parallel test threads).
    let imp_inherit = make_importer("Android", COMPRESSION_ASTC, None);
    assert_eq!(
        imp_inherit.effective_mobile_bypass_with(MobileCompressionBypass::ALL),
        MobileCompressionBypass::ALL
    );
    {
        let _guard = ForceExactMobileCompressionGuard::enter();
        assert_eq!(
            imp_inherit.effective_mobile_bypass_with(MobileCompressionBypass::ALL),
            MobileCompressionBypass::NONE
        );
        {
            let _nested = ForceExactMobileCompressionGuard::enter();
            assert_eq!(
                imp_inherit.effective_mobile_bypass_with(MobileCompressionBypass::ALL),
                MobileCompressionBypass::NONE
            );
        }
        assert_eq!(
            imp_inherit.effective_mobile_bypass_with(MobileCompressionBypass::ALL),
            MobileCompressionBypass::NONE
        );
    }
    assert_eq!(
        imp_inherit.effective_mobile_bypass_with(MobileCompressionBypass::ALL),
        MobileCompressionBypass::ALL
    );
    let mut imp_before = make_importer(
        "Android",
        COMPRESSION_ASTC,
        Some(MobileCompressionBypass::ALL),
    );
    imp_before.before_compression = true;
    assert_eq!(
        imp_before.effective_mobile_bypass(),
        MobileCompressionBypass::NONE
    );

    // 7. Lazy materialization of deferred mobile blocks (ASTC and ETC2 Crunch) produces real
    //    block/Crunch payloads matching the target format.
    let project_cfg = ProjectCompression {
        default_formats: vec![("Android".into(), COMPRESSION_ASTC)],
        encoders: measured,
        ..ProjectCompression::default()
    };
    let mut materialized_astc = bypassed_astc.clone();
    materialized_astc
        .materialize_deferred_blocks(&project_cfg)
        .unwrap();
    assert_eq!(
        materialized_astc.blocks.as_ref().map(|b| b.format),
        Some(BlockFormat::Astc6x6)
    );
    assert_eq!(materialized_astc.deferred_block_format, None);
    assert_eq!(
        materialized_astc.blocks.as_ref().unwrap().mips.len(),
        exact_astc.blocks.as_ref().unwrap().mips.len()
    );
    let mut materialized_crunch = bypassed_crunch.clone();
    materialized_crunch
        .materialize_deferred_blocks(&project_cfg)
        .unwrap();
    assert_eq!(
        materialized_crunch.crunched.as_ref().map(|c| c.format),
        Some(crunch::CrunchFormat::Etc2Rgba8)
    );
    assert_eq!(
        materialized_crunch.blocks.as_ref().map(|b| b.format),
        Some(BlockFormat::Etc2Rgba8)
    );
    assert_eq!(materialized_crunch.deferred_crunch_format, None);
    assert_eq!(materialized_crunch.deferred_block_format, None);

    // 8. Android ASTC HDR (Rgba32F): bypass skips ASTC HDR encode while keeping float32 mips,
    //    and materialize_deferred_blocks produces real ASTC HDR blocks on demand.
    let mut exr = Vec::new();
    let hdr_image = image::Rgba32FImage::from_fn(16, 16, |x, y| {
        image::Rgba([(x as f32) * 0.25, (y as f32) * 0.25, 1.5, 1.0])
    });
    image::DynamicImage::ImageRgba32F(hdr_image)
        .write_to(
            &mut std::io::Cursor::new(&mut exr),
            image::ImageFormat::OpenExr,
        )
        .unwrap();
    let meta_astc_hdr = unbound_yaml::parse_value(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 0\n\
         \x20   sRGBTexture: 0\n\
         \x20 platformSettings:\n\
         \x20 - buildTarget: Android\n\
         \x20   overridden: 1\n\
         \x20   textureFormat: 68\n\
         \x20   textureCompression: 1\n",
    )
    .unwrap();
    let bypassed_hdr = make_importer(
        "Android",
        COMPRESSION_ASTC,
        Some(MobileCompressionBypass::ALL),
    )
    .import(Path::new("Assets/sky.exr"), &exr, &meta_astc_hdr)
    .unwrap();
    assert_eq!(bypassed_hdr.format, TextureFormat::Rgba32F);
    assert!(bypassed_hdr.blocks.is_none());
    assert_eq!(
        bypassed_hdr.deferred_block_format,
        Some(BlockFormat::AstcHdr6x6)
    );
    assert_eq!(bypassed_hdr.reported_format(), Some(68));
    let mut materialized_hdr = bypassed_hdr.clone();
    materialized_hdr
        .materialize_deferred_blocks(&project_cfg)
        .unwrap();
    assert_eq!(
        materialized_hdr.blocks.as_ref().map(|b| b.format),
        Some(BlockFormat::AstcHdr6x6)
    );
    assert_eq!(materialized_hdr.deferred_block_format, None);

    let _ = std::fs::remove_dir_all(&dir);
}

#[test]
fn downscaled_hdr_panorama_cubemap_preserves_subtexel_peak_energy() {
    // 512x256 LatLong panorama (natural face size = 256) with a dim sky (0.2) and a small 4x4 HDR
    // sun (1000.0) placed between direct 32x32 sample points. Downscaling to maxTextureSize 32
    // must project at natural face resolution and filter down so the sun's energy is preserved.
    let (w, h) = (512u32, 256u32);
    let mut raw = vec![0.2f32; (w * h * 4) as usize];
    for p in raw.chunks_exact_mut(4) {
        p[3] = 1.0;
    }
    // Place the 4x4 sun disk near +Z/+Y (u ~ 0.506 -> x in 258..262, y in 66..70), which falls
    // strictly between the sparse 32x32 direct bilinear sample coordinates.
    for y in 66..70u32 {
        for x in 258..262u32 {
            let off = ((y * w + x) * 4) as usize;
            raw[off] = 1000.0;
            raw[off + 1] = 900.0;
            raw[off + 2] = 800.0;
        }
    }
    let mut exr = Vec::new();
    image::DynamicImage::ImageRgba32F(image::Rgba32FImage::from_raw(w, h, raw).unwrap())
        .write_to(
            &mut std::io::Cursor::new(&mut exr),
            image::ImageFormat::OpenExr,
        )
        .unwrap();

    let meta_32 = unbound_yaml::parse_value(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 textureShape: 2\n\
         \x20 generateCubemap: 6\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 0\n\
         \x20 platformSettings:\n\
         \x20 - serializedVersion: 4\n\
         \x20   buildTarget: DefaultTexturePlatform\n\
         \x20   maxTextureSize: 32\n\
         \x20   resizeAlgorithm: 0\n\
         \x20   textureFormat: -1\n\
         \x20   textureCompression: 0\n",
    )
    .unwrap();
    let importer = TextureImporter {
        compress: false,
        ..TextureImporter::default()
    };
    let tex32 = importer
        .import(Path::new("SunSky.exr"), &exr, &meta_32)
        .unwrap();
    assert_eq!(tex32.width, 32);
    assert_eq!(tex32.height, 32);
    let max_r_32 = tex32
        .mips
        .iter()
        .flat_map(|m| m.data.chunks_exact(16))
        .map(|px| f32::from_le_bytes(px[..4].try_into().unwrap()))
        .fold(0.0f32, f32::max);
    assert!(
        max_r_32 > 5.0,
        "downscaled 32x32 panorama cubemap lost sub-texel HDR sun peak (max_r={max_r_32})"
    );

    // Control: when maxTextureSize >= natural face size (256), direct projection is used and
    // preserves full peak radiance.
    let meta_256 = unbound_yaml::parse_value(
        "TextureImporter:\n\
         \x20 serializedVersion: 13\n\
         \x20 textureShape: 2\n\
         \x20 generateCubemap: 6\n\
         \x20 mipmaps:\n\
         \x20   enableMipMap: 0\n\
         \x20 platformSettings:\n\
         \x20 - serializedVersion: 4\n\
         \x20   buildTarget: DefaultTexturePlatform\n\
         \x20   maxTextureSize: 256\n\
         \x20   resizeAlgorithm: 0\n\
         \x20   textureFormat: -1\n\
         \x20   textureCompression: 0\n",
    )
    .unwrap();
    let tex256 = importer
        .import(Path::new("SunSky.exr"), &exr, &meta_256)
        .unwrap();
    assert_eq!(tex256.width, 256);
    let max_r_256 = tex256
        .mips
        .iter()
        .flat_map(|m| m.data.chunks_exact(16))
        .map(|px| f32::from_le_bytes(px[..4].try_into().unwrap()))
        .fold(0.0f32, f32::max);
    assert!(
        max_r_256 > 500.0,
        "full-size 256x256 panorama cubemap should retain HDR sun peak (max_r={max_r_256})"
    );
}

#[test]
fn git_lfs_pointer_detection_classifies_headers_and_returns_typed_error() {
    let dir = std::env::temp_dir().join(format!("unbound-tex-lfs-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    std::fs::create_dir_all(&dir).unwrap();

    let lfs_lf = b"version https://git-lfs.github.com/spec/v1\n\
                   oid sha256:4d7a214614ab2935c943f9e0ff69d22eadbb8f32b1258daaa5e2ca24d17e2393\n\
                   size 12345\n";
    let lfs_crlf = b"version https://git-lfs.github.com/spec/v1\r\n\
                     oid sha256:4d7a214614ab2935c943f9e0ff69d22eadbb8f32b1258daaa5e2ca24d17e2393\r\n\
                     size 12345\r\n";
    assert!(is_git_lfs_pointer(lfs_lf));
    assert!(is_git_lfs_pointer(lfs_crlf));

    // Exact 1024-byte boundary is accepted as a Git LFS v1 pointer; 1025 bytes is rejected.
    let mut exact_max = lfs_lf.to_vec();
    exact_max.resize(1024, b' ');
    assert!(is_git_lfs_pointer(&exact_max));
    let mut oversized = lfs_lf.to_vec();
    oversized.resize(1025, b' ');
    assert!(!is_git_lfs_pointer(&oversized));

    // LF Git LFS pointer with .png extension.
    let lfs_png = dir.join("Sprite.png");
    std::fs::write(&lfs_png, lfs_lf).unwrap();
    assert_eq!(
        inspect_image_header(&lfs_png),
        ImageHeaderKind::GitLfsPointer
    );
    assert!(!has_valid_image_header(&lfs_png));

    // CRLF Git LFS pointer with .tga and .iff extensions must NOT pass header fallbacks.
    let lfs_tga = dir.join("Icon.tga");
    std::fs::write(&lfs_tga, lfs_crlf).unwrap();
    assert_eq!(
        inspect_image_header(&lfs_tga),
        ImageHeaderKind::GitLfsPointer
    );
    assert!(!has_valid_image_header(&lfs_tga));
    let lfs_iff = dir.join("Legacy.iff");
    std::fs::write(&lfs_iff, lfs_lf).unwrap();
    assert_eq!(
        inspect_image_header(&lfs_iff),
        ImageHeaderKind::GitLfsPointer
    );
    assert!(!has_valid_image_header(&lfs_iff));

    // IHV texture (.dds) with an unpulled Git LFS pointer also returns GitLfsPointerError.
    let lfs_dds = dir.join("Packed.dds");
    std::fs::write(&lfs_dds, lfs_lf).unwrap();
    let dds_err = TextureImporter::default()
        .import(&lfs_dds, lfs_lf, &unbound_yaml::Value::Null)
        .unwrap_err();
    assert!(
        is_git_lfs_pointer_error(&dds_err),
        "expected GitLfsPointerError for IHV .dds LFS pointer, got: {dds_err:#}"
    );

    // Control: corrupt non-LFS PNG classifies as Invalid, not GitLfsPointer.
    let corrupt_png = dir.join("Corrupt.png");
    std::fs::write(&corrupt_png, b"NOTAPNG!").unwrap();
    assert_eq!(inspect_image_header(&corrupt_png), ImageHeaderKind::Invalid);

    // Control: real PNG classifies as Valid and imports cleanly.
    let valid_bytes = png(4, 4, |_, _| [255, 128, 64, 255]);
    let valid_png = dir.join("Valid.png");
    std::fs::write(&valid_png, &valid_bytes).unwrap();
    assert_eq!(inspect_image_header(&valid_png), ImageHeaderKind::Valid);
    assert!(has_valid_image_header(&valid_png));

    let importer = TextureImporter::default();
    let meta = unbound_yaml::Value::Null;

    let lfs_err = importer.import(&lfs_png, lfs_lf, &meta).unwrap_err();
    assert!(
        is_git_lfs_pointer_error(&lfs_err),
        "expected GitLfsPointerError in chain, got: {lfs_err:#}"
    );
    assert!(
        format!("{lfs_err:#}").contains("git lfs pull"),
        "expected actionable LFS message, got: {lfs_err:#}"
    );

    // Control: non-LFS corrupt bytes fail with a normal decode error, not GitLfsPointerError.
    let corrupt_err = importer
        .import(&corrupt_png, b"NOTAPNG!", &meta)
        .unwrap_err();
    assert!(!is_git_lfs_pointer_error(&corrupt_err));

    // Control: real PNG succeeds.
    let ok = importer.import(&valid_png, &valid_bytes, &meta).unwrap();
    assert_eq!((ok.width, ok.height), (4, 4));

    let _ = std::fs::remove_dir_all(&dir);
}
