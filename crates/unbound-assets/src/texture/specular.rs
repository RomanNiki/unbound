//! Thin `Image` adapter delegating glossy cubemap specular convolution to the shared
//! `unbound_bundle::specular` implementation used across desktop and mobile runtimes.
use super::{Image, TextureFormat, read_f32};

/// Each face's mip chain, glossy-convolved. `faces`: six square faces of linear RGBA floats
/// (Unity's order and orientation, top-down). Every level down to 1x1 is returned.
pub(super) fn convolve(faces: &[Image]) -> Vec<Vec<Image>> {
    let size = faces[0].width;
    let texels: [Vec<[f32; 4]>; 6] = std::array::from_fn(|f| {
        faces[f]
            .data
            .as_chunks::<16>()
            .0
            .iter()
            .map(|p| std::array::from_fn(|c| read_f32(&p[c * 4..c * 4 + 4])))
            .collect()
    });
    unbound_bundle::specular::convolve_faces(size, texels)
        .into_iter()
        .map(|levels| {
            levels
                .into_iter()
                .map(|texels| {
                    let s = (texels.len() as f64).sqrt() as u32;
                    let mut data = Vec::with_capacity(texels.len() * 16);
                    for px in &texels {
                        for &c in px {
                            data.extend_from_slice(&c.to_le_bytes());
                        }
                    }
                    Image {
                        width: s,
                        height: s,
                        format: TextureFormat::Rgba32F,
                        data,
                    }
                })
                .collect()
        })
        .collect()
}
