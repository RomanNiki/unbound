use super::*;

#[test]
fn copy_into_shadow_checked_guards_bounds_and_overflow() {
    let mut shadow = [0u8; 16];
    assert!(copy_into_shadow_checked(&mut shadow, 4, &[1, 2, 3, 4]));
    assert_eq!(&shadow[4..8], &[1, 2, 3, 4]);

    // Out-of-bounds end leaves shadow untouched and does not panic.
    assert!(!copy_into_shadow_checked(&mut shadow, 14, &[9, 9, 9, 9]));
    assert_eq!(&shadow[14..16], &[0, 0]);

    // Offset past end and arithmetic overflow do not panic.
    assert!(!copy_into_shadow_checked(&mut shadow, 64, &[7, 7]));
    assert!(!copy_into_shadow_checked(&mut shadow, u64::MAX, &[7, 7]));
    assert!(!copy_into_shadow_checked(
        &mut shadow,
        usize::MAX as u64,
        &[7, 7]
    ));
}

/// The engine's stencil bits (a deferred G-buffer pass's) are set with no test beside the
/// kept bits of the pass's own reference, whatever its test, operation and write mask
/// (tests/projects/builtinfx `deferredStencil.*`: 0xC0 over a Standard object; 0xC2 for
/// Ref 2, 0xC1 for Ref 1 Equal Keep and Ref 1 IncrSat, 0xC8 for Ref 8 WriteMask 0, 0xC0 for
/// Ref 16 and Ref 32).
#[test]
fn engine_stencil_bits_join_the_passes_own() {
    let engine = commands::StateOverride {
        mask: commands::state_mask::ENGINE_STENCIL,
        blend: [0; 7],
        cull: 0,
        offset_units: 0,
        offset_factor: 0.0,
        conservative: false,
        zwrite: false,
        ztest: 0,
        stencil_enabled: false,
        stencil_ref: 0xC0,
        stencil_read_mask: 0x0F,
        stencil_write_mask: 0,
        stencil: [0; 8],
    };
    let mut plain = crate::materials::RenderState::default();
    assert_eq!(apply_override(&mut plain, 0, &engine), 0xC0);
    let s = plain.stencil.expect("the engine's stencil");
    assert_eq!(
        (s.comp, s.pass, s.fail, s.zfail, s.write_mask),
        (8, 2, 0, 0, 0xff)
    );
    let declared = |comp, pass, write_mask| crate::materials::RenderState {
        stencil: Some(crate::materials::StencilState {
            comp,
            pass,
            fail: 0,
            zfail: 0,
            read_mask: 0xff,
            write_mask,
            back: [comp, pass, 0, 0],
        }),
        ..Default::default()
    };
    // Equal with Keep, IncrSat, a zero write mask: the reference's kept bits all the same.
    for (state, reference, drawn) in [
        (declared(3, 0, 0xff), 1, 0xC1),
        (declared(8, 3, 0xff), 1, 0xC1),
        (declared(8, 2, 0), 8, 0xC8),
        (declared(8, 2, 0xff), 16, 0xC0),
        (declared(8, 2, 0xff), 32, 0xC0),
        // An idle block (Always, Keep: no stencil state) keeps its reference too.
        (crate::materials::RenderState::default(), 8, 0xC8),
    ] {
        let mut state = state;
        assert_eq!(apply_override(&mut state, reference, &engine), drawn);
        let s = state.stencil.expect("the engine's stencil");
        assert_eq!((s.comp, s.pass, s.write_mask, s.back[0]), (8, 2, 0xff, 8));
    }
}

/// A packed clear rounds to the channels' bits on a device whose clears round, on Vulkan at a
/// texture's first level only, on Metal at every level (each color by its own packing);
/// elsewhere it stays for the packing to truncate (tests/projects/samplerstates
/// `Packed.*.clear`, `.mip.clear`,
/// `.mrt.clear`, Vulkan and OpenGL Core Editors).
#[test]
fn packed_clears_round_at_the_levels_where_the_device_rounds() {
    use unbound_compat::GraphicsDevice;
    let vulkan = DeviceConventions::of(GraphicsDevice::Vulkan);
    let gl = DeviceConventions::of(GraphicsDevice::OpenGLCore);
    let color = [0.25, 0.5, 0.3, 0.7];
    // 0.5 of 31 rounds to 16 (132/255), of 63 to 32 (130/255); alpha 1 of 1555 rounds to 1.
    assert_eq!(
        packed_clear(vulkan, owned::PACKED_5551, 0, color),
        [66.0 / 255.0, 132.0 / 255.0, 74.0 / 255.0, 1.0]
    );
    assert_eq!(
        packed_clear(vulkan, owned::PACKED_565, 0, color)[1],
        130.0 / 255.0
    );
    assert_eq!(packed_clear(vulkan, owned::PACKED_565, 1, color), color);
    assert_eq!(packed_clear(gl, owned::PACKED_565, 0, color), color);
    assert_eq!(packed_clear(vulkan, 0, 0, color), color);
    // Metal rounds each channel to its nearest level, 4-4-4-4 included (0.7 at half
    // precision is 11 of 15), kept as that level's nearest byte (`metal.jsonl` Packed.*.clear).
    let metal = DeviceConventions::of(GraphicsDevice::Metal);
    let rounded = [68.0 / 255.0, 136.0 / 255.0, 85.0 / 255.0, 187.0 / 255.0];
    assert_eq!(packed_clear(metal, owned::PACKED_4444, 0, color), rounded);
    // A further level rounds there too (`Packed.*.mip.clear`), unlike Vulkan's: 0.25, 0.5,
    // 0.3 read 8/31, 16/31, 9/31 in a 1-5-5-5 target (66, 132, 74 as bytes).
    assert_eq!(packed_clear(metal, owned::PACKED_4444, 1, color), rounded);
    assert_eq!(
        packed_clear(metal, owned::PACKED_5551, 1, color),
        [66.0 / 255.0, 132.0 / 255.0, 74.0 / 255.0, 1.0]
    );
}

#[test]
fn a_renderers_color_of_the_vertices_multiplies_them_as_bytes() {
    let color = [0.657, -0.1, 1.25, 0.5];
    assert_eq!(
        vertex_tint(commands::DrawTint::Vertices, color),
        [168.0 / 255.0, 0.0, 1.0, 128.0 / 255.0]
    );
    // 0.7 * 255 is 178.5 in single precision: rounded up.
    assert_eq!(
        vertex_tint(commands::DrawTint::Vertices, [0.7, f32::NAN, 0.0, 1.0]),
        [179.0 / 255.0, 0.0, 0.0, 1.0]
    );
    assert_eq!(vertex_tint(commands::DrawTint::None, color), color);
    assert_eq!(vertex_tint(commands::DrawTint::Constant, color), [1.0; 4]);
}

#[test]
fn raw_copies_keep_borrowed_storage_boundaries() {
    use wgpu::TextureFormat as F;
    assert!(raw_copy_compatible(F::Bgra8Unorm, F::Bgra8Unorm, true));
    assert!(raw_copy_compatible(
        F::Bgra8UnormSrgb,
        F::Bgra8UnormSrgb,
        true
    ));
    assert!(raw_copy_compatible(F::Rgb9e5Ufloat, F::Rgb9e5Ufloat, true));
    assert!(!raw_copy_compatible(F::Bgra8Unorm, F::Rgba8Unorm, true));
    assert!(!raw_copy_compatible(F::Rgba8Unorm, F::Bgra8Unorm, true));
    assert!(!raw_copy_compatible(F::Bgra8Unorm, F::Bgra8UnormSrgb, true));
    assert!(!raw_copy_compatible(F::Bgra8UnormSrgb, F::Bgra8Unorm, true));
    assert!(!raw_copy_compatible(F::Rgb9e5Ufloat, F::Rgba32Float, true));
    assert!(raw_copy_compatible(F::Rgba8Unorm, F::Rgba8UnormSrgb, true));
    assert!(raw_copy_compatible(F::Rg16Unorm, F::Rg16Unorm, true));
    assert!(raw_copy_compatible(F::Bgra8Unorm, F::Bgra8UnormSrgb, false));
    assert!(raw_copy_compatible(F::Bgra8UnormSrgb, F::Bgra8Unorm, false));
}

/// A read of a screen no pass has started is transparent black over the part of the rect
/// inside the screen, four bytes or floats per pixel.
#[test]
fn unstarted_screen_reads_transparent_black_within_the_screen() {
    let read = UnityRenderer::unstarted_screen((64, 32), [0, 0, 64, 32], false);
    assert_eq!(read.len(), 64 * 32 * 4);
    assert!(read.iter().all(|&b| b == 0));
    assert_eq!(
        UnityRenderer::unstarted_screen((64, 32), [60, 30, 10, 10], true).len(),
        4 * 2 * 16
    );
    assert!(UnityRenderer::unstarted_screen((64, 32), [70, 0, 4, 4], false).is_empty());
}

/// Copies between R8 storages repack their texels; others (RG8 with RGBA8) do not. The
/// screen's blue-first storage and RGBA8 swap channels only where one end is that screen.
#[test]
fn channel_copies_join_r8_and_rgba8_storages() {
    use wgpu::TextureFormat as F;
    for screen in [false, true] {
        assert_eq!(
            channel_copy_kind(F::Rgba8Unorm, F::R8Unorm, screen),
            Some(CopyKind::ToR8)
        );
        assert_eq!(
            channel_copy_kind(F::R8Unorm, F::Rgba8Unorm, screen),
            Some(CopyKind::ToRgba8)
        );
        assert_eq!(
            channel_copy_kind(F::Rgba8UnormSrgb, F::R8Unorm, screen),
            None
        );
        assert_eq!(
            channel_copy_kind(F::R8Unorm, F::Rgba8UnormSrgb, screen),
            None
        );
        assert_eq!(channel_copy_kind(F::Rg8Unorm, F::Rgba8Unorm, screen), None);
        assert_eq!(channel_copy_kind(F::Rgba8Unorm, F::Rg8Unorm, screen), None);
        assert_eq!(channel_copy_kind(F::R8Unorm, F::Rg8Unorm, screen), None);
        assert_eq!(channel_copy_kind(F::Rgba16Float, F::R8Unorm, screen), None);
        assert_eq!(
            channel_copy_kind(F::Bgra8Unorm, F::R8Unorm, screen),
            screen.then_some(CopyKind::ToR8)
        );
        assert_eq!(
            channel_copy_kind(F::Bgra8UnormSrgb, F::Rgba8Unorm, screen),
            None
        );
    }
    assert_eq!(
        channel_copy_kind(F::Bgra8Unorm, F::Rgba8Unorm, true),
        Some(CopyKind::ToRgba8)
    );
    assert_eq!(
        channel_copy_kind(F::Rgba8Unorm, F::Bgra8Unorm, true),
        Some(CopyKind::ToBgra8)
    );
    assert_eq!(channel_copy_kind(F::Bgra8Unorm, F::Rgba8Unorm, false), None);
    assert_eq!(channel_copy_kind(F::Rgba8Unorm, F::Bgra8Unorm, false), None);
}

#[test]
fn alpha_channel_copies_extract_alpha_into_r8_or_fallback_rgba8() {
    use wgpu::TextureFormat as F;
    assert_eq!(
        alpha_channel_copy_kind(F::Rgba8Unorm, F::R8Unorm),
        Some(CopyKind::AlphaToR8)
    );
    assert_eq!(
        alpha_channel_copy_kind(F::Rgba8UnormSrgb, F::R8Unorm),
        Some(CopyKind::AlphaToR8)
    );
    assert_eq!(
        alpha_channel_copy_kind(F::Rgba8Unorm, F::Rgba8Unorm),
        Some(CopyKind::AlphaToRgba8)
    );
    assert_eq!(alpha_channel_copy_kind(F::R8Unorm, F::R8Unorm), None);
    assert_eq!(alpha_channel_copy_kind(F::Rgba8Unorm, F::Rg8Unorm), None);
}

#[test]
fn packed_copies_preserve_same_format_and_reinterpret_cross_packed_bits() {
    use wgpu::MetalPackedFormat as P;
    use wgpu::TextureFormat as F;
    // Matching declared format between expanded Texture2D and native Metal packed target.
    assert_eq!(
        packed_copy_plan(
            true,
            owned::PACKED_565,
            P::None,
            F::Rgba8Unorm,
            owned::PACKED_565,
            P::B5g6r5Unorm,
            F::Rg8Unorm,
        ),
        Some(PackedCopyPlan::Storage(CopyKind::ToMetalB5g6r5))
    );
    assert_eq!(
        packed_copy_plan(
            true,
            owned::PACKED_565,
            P::B5g6r5Unorm,
            F::Rg8Unorm,
            owned::PACKED_565,
            P::None,
            F::Rgba8Unorm,
        ),
        Some(PackedCopyPlan::Storage(CopyKind::ToRgba8))
    );
    assert_eq!(
        packed_copy_plan(
            true,
            owned::PACKED_4444,
            P::None,
            F::Rgba8Unorm,
            owned::PACKED_4444,
            P::Abgr4Unorm,
            F::Rg8Unorm,
        ),
        Some(PackedCopyPlan::Storage(CopyKind::ToMetalAbgr4))
    );
    assert_eq!(
        packed_copy_plan(
            true,
            owned::PACKED_5551,
            P::None,
            F::Rgba8Unorm,
            owned::PACKED_5551,
            P::A1bgr5Unorm,
            F::Rg8Unorm,
        ),
        Some(PackedCopyPlan::Storage(CopyKind::ToMetalA1bgr5))
    );
    // Differing 16-bit packed formats on Metal copy raw 16-bit packed words without color
    // conversion (e.g. RGBA4444 -> RGB565, ARGB4444 RT -> RGB565 RT, Texture2D -> Texture2D).
    assert_eq!(
        packed_copy_plan(
            true,
            owned::PACKED_4444,
            P::None,
            F::Rgba8Unorm,
            owned::PACKED_565,
            P::B5g6r5Unorm,
            F::Rg8Unorm,
        ),
        Some(PackedCopyPlan::Bits {
            source: owned::PACKED_4444,
            destination: owned::PACKED_565,
            destination_format: F::Rg8Unorm,
            destination_packed: P::B5g6r5Unorm,
        })
    );
    assert_eq!(
        packed_copy_plan(
            true,
            owned::PACKED_4444,
            P::Abgr4Unorm,
            F::Rg8Unorm,
            owned::PACKED_565,
            P::B5g6r5Unorm,
            F::Rg8Unorm,
        ),
        Some(PackedCopyPlan::Bits {
            source: owned::PACKED_4444,
            destination: owned::PACKED_565,
            destination_format: F::Rg8Unorm,
            destination_packed: P::B5g6r5Unorm,
        })
    );
    assert_eq!(
        packed_copy_plan(
            true,
            owned::PACKED_565,
            P::B5g6r5Unorm,
            F::Rg8Unorm,
            owned::PACKED_4444,
            P::None,
            F::Rgba8Unorm,
        ),
        Some(PackedCopyPlan::Bits {
            source: owned::PACKED_565,
            destination: owned::PACKED_4444,
            destination_format: F::Rgba8Unorm,
            destination_packed: P::None,
        })
    );
    // Non-packed 8-bit formats (RGBA32 -> RGB565, RGB565 -> RGBA32) are not silently
    // color-converted.
    assert_eq!(
        packed_copy_plan(
            true,
            0,
            P::None,
            F::Rgba8Unorm,
            owned::PACKED_565,
            P::B5g6r5Unorm,
            F::Rg8Unorm,
        ),
        None
    );
    assert_eq!(
        packed_copy_plan(
            true,
            owned::PACKED_565,
            P::B5g6r5Unorm,
            F::Rg8Unorm,
            0,
            P::None,
            F::Rgba8Unorm,
        ),
        None
    );
    // Non-Metal devices do not run Metal raw-word packed reinterpretation.
    assert_eq!(
        packed_copy_plan(
            false,
            owned::PACKED_4444,
            P::None,
            F::Rgba8Unorm,
            owned::PACKED_565,
            P::None,
            F::Rgba8Unorm,
        ),
        None
    );

    // Every cross-packed pair generates valid WGSL with all placeholders substituted.
    for src in [owned::PACKED_565, owned::PACKED_5551, owned::PACKED_4444] {
        for dst in [owned::PACKED_565, owned::PACKED_5551, owned::PACKED_4444] {
            if src == dst {
                continue;
            }
            let wgsl = UnityRenderer::packed_bits_shader_source(src, dst);
            assert!(
                !wgsl.contains("PACK_EXPR"),
                "unsubstituted placeholder in {wgsl}"
            );
            assert!(wgsl.contains("let word: u32 = "));
            assert!(wgsl.contains("return vec4<f32>("));
        }
    }
}

/// A copy between a B8G8R8A8 texture and a red-first one, where the device stores the first
/// blue first (Metal), trades red and blue between RGBA8 storages, sRGB or not
/// (tests/projects/cmdbuffers metal.jsonl `metal.copy.*`, `tarray.slices`); other storages
/// keep their own rule.
#[test]
fn blue_first_copies_trade_red_and_blue_between_rgba8_storages() {
    use wgpu::TextureFormat as F;
    for (a, b) in [
        (F::Rgba8Unorm, F::Rgba8Unorm),
        (F::Rgba8UnormSrgb, F::Rgba8Unorm),
        (F::Rgba8Unorm, F::Rgba8UnormSrgb),
    ] {
        assert_eq!(swapped_copy_kind(a, b), Some(CopyKind::SwapRedBlue));
    }
    assert_eq!(swapped_copy_kind(F::Rgba8Unorm, F::R8Unorm), None);
    assert_eq!(swapped_copy_kind(F::Rgba16Float, F::Rgba8Unorm), None);
    assert_eq!(swapped_copy_kind(F::Bgra8Unorm, F::Rgba8Unorm), None);
}

/// Where `SV_VertexID` reads the index without the base vertex (Metal, tests/projects/
/// cmdbuffers metal.jsonl `metal.vertexid.*`): a program without vertex inputs drops the
/// base vertex; one with them binds its buffers from it, the same vertices; a negative base
/// vertex or one past the buffers stays.
#[test]
fn direct_draws_bind_from_the_base_vertex_where_ids_leave_it_out() {
    assert_eq!(first_vertex_binding(0, true, 90), (0, 0));
    assert_eq!(first_vertex_binding(9, false, 90), (0, 0));
    assert_eq!(first_vertex_binding(-2, false, 90), (0, 0));
    assert_eq!(first_vertex_binding(9, true, 90), (0, 9));
    assert_eq!(first_vertex_binding(89, true, 90), (0, 89));
    assert_eq!(first_vertex_binding(90, true, 90), (90, 0));
    assert_eq!(first_vertex_binding(-2, true, 90), (-2, 0));
}

/// A grab of the blue-first screen, an RGBA8 target, and each native 16-bit packed target of
/// the same size do not share a texture (copies between differing storages are invalid);
/// alternating between them keeps each. A multisampled target's fetch copy has its own as well.
#[test]
fn grabs_keep_their_source_storage() {
    use wgpu::MetalPackedFormat as P;
    use wgpu::TextureFormat as F;
    let mut slots = GrabSlots::default();
    assert!(!slots.contains(handle::PLAIN_MAX));
    let rgba = slots.handle("_GrabTexture", F::Rgba8Unorm, P::None, 1);
    let bgra = slots.handle("_GrabTexture", F::Bgra8Unorm, P::None, 1);
    let samples = slots.handle("_GrabTexture", F::Rgba8Unorm, P::None, 4);
    let p565 = slots.handle("_GrabTexture", F::Rg8Unorm, P::B5g6r5Unorm, 1);
    let p5551 = slots.handle("_GrabTexture", F::Rg8Unorm, P::A1bgr5Unorm, 1);
    let p4444 = slots.handle("_GrabTexture", F::Rg8Unorm, P::Abgr4Unorm, 1);
    let p565_ms = slots.handle("_GrabTexture", F::Rg8Unorm, P::B5g6r5Unorm, 4);
    let p5551_ms = slots.handle("_GrabTexture", F::Rg8Unorm, P::A1bgr5Unorm, 4);
    let p4444_ms = slots.handle("_GrabTexture", F::Rg8Unorm, P::Abgr4Unorm, 4);
    let all = [
        rgba, bgra, samples, p565, p5551, p4444, p565_ms, p5551_ms, p4444_ms,
    ];
    assert_eq!(
        all.iter()
            .copied()
            .collect::<std::collections::HashSet<_>>()
            .len(),
        all.len()
    );
    for _ in 0..3 {
        assert_eq!(
            slots.handle("_GrabTexture", F::Rgba8UnormSrgb, P::None, 1),
            rgba
        );
        assert_eq!(
            slots.handle("_GrabTexture", F::Bgra8UnormSrgb, P::None, 1),
            bgra
        );
        assert_eq!(
            slots.handle("_GrabTexture", F::Rgba8UnormSrgb, P::None, 4),
            samples
        );
        assert_eq!(
            slots.handle("_GrabTexture", F::Rg8Unorm, P::B5g6r5Unorm, 1),
            p565
        );
        assert_eq!(
            slots.handle("_GrabTexture", F::Rg8Unorm, P::A1bgr5Unorm, 1),
            p5551
        );
        assert_eq!(
            slots.handle("_GrabTexture", F::Rg8Unorm, P::Abgr4Unorm, 1),
            p4444
        );
        assert_eq!(
            slots.handle("_GrabTexture", F::Rg8Unorm, P::B5g6r5Unorm, 4),
            p565_ms
        );
    }
    // Other storages share the red-first slot (`grab` remakes its texture: `same_storage`).
    assert_eq!(
        slots.handle("_GrabTexture", F::Rgba16Float, P::None, 1),
        rgba
    );
    assert_eq!(
        slots.handle("_GrabTexture", F::Rgba16Float, P::None, 2),
        samples
    );
    let named = slots.handle("_Named", F::Rgba8Unorm, P::None, 1);
    assert!(!all.contains(&named));
    assert!(
        slots.contains(rgba)
            && slots.contains(bgra)
            && slots.contains(p4444)
            && slots.contains(named)
    );
    assert!(!slots.contains(named - 1) && !slots.contains(0));
    assert!(same_storage(F::Bgra8Unorm, F::Bgra8UnormSrgb));
    assert!(same_storage(F::Rgba8UnormSrgb, F::Rgba8Unorm));
    assert!(!same_storage(F::Bgra8Unorm, F::Rgba8Unorm));
    assert!(!same_storage(F::Rgba8Unorm, F::Bgra8UnormSrgb));
    assert!(!same_storage(F::Rgba16Float, F::Rgba8Unorm));
}

#[test]
fn forced_anisotropy_spares_level_zero() {
    // Forced on with the default limits (9..16): 1..9 become 9, above 9 stay, 0 opts out.
    let forced = [2, 9, 16];
    assert_eq!(effective_aniso(forced, 0), 1);
    assert_eq!(effective_aniso(forced, 1), 9);
    assert_eq!(effective_aniso(forced, 12), 12);
    assert_eq!(effective_aniso([2, 9, 10], 16), 10);
    // Per texture: as set, up to the maximum; off: none.
    assert_eq!(effective_aniso([1, 9, 16], 4), 4);
    assert_eq!(effective_aniso([1, 9, 2], 4), 2);
    assert_eq!(effective_aniso([0, 9, 16], 16), 1);
}

fn stand_in(extra: bool) -> DrawInputs {
    DrawInputs {
        vertex_inputs: true,
        indirect: false,
        vertex_bytes: INDEXED_VERTICES * size_of::<resources::Vertex>() as u64,
        extra_bytes: extra.then(|| INDEXED_VERTICES * size_of::<resources::ExtraVertex>() as u64),
    }
}

/// A direct list draw of the 65536-vertex stand-in reads a buffer's 16-bit indices: every
/// index value has its vertex, in both vertex buffers.
#[test]
fn the_stand_in_covers_every_16_bit_index() {
    let index = Some((12, true));
    assert_eq!(INDEXED_VERTICES, u64::from(u16::MAX) + 1);
    assert_eq!(
        external_index_refusal(index, (2, 0, 6), 0, &[stand_in(false)]),
        None
    );
    assert_eq!(
        external_index_refusal(index, (2, 3, 3), 0, &[stand_in(true)]),
        None
    );
    assert_eq!(
        external_index_refusal(index, (2, 0, 6), 0, &[stand_in(false), stand_in(true)]),
        None
    );
}

/// Anything else is refused: a vertex short in either buffer, an indirect draw, a missing
/// buffer or one without index usage, a range past its end.
#[test]
fn uncovered_or_unsafe_index_draws_are_refused() {
    let index = Some((12, true));
    let mut short = stand_in(false);
    short.vertex_bytes -= size_of::<resources::Vertex>() as u64;
    let mut short_extra = stand_in(true);
    short_extra.extra_bytes = short_extra
        .extra_bytes
        .map(|e| e - size_of::<resources::ExtraVertex>() as u64);
    let mut indirect = stand_in(false);
    indirect.indirect = true;
    for draws in [
        vec![short],
        vec![short_extra],
        vec![stand_in(false), indirect],
    ] {
        assert!(external_index_refusal(index, (2, 0, 6), 0, &draws).is_some());
    }
    let covered = [stand_in(false)];
    assert!(external_index_refusal(None, (2, 0, 6), 0, &covered).is_some());
    assert!(external_index_refusal(Some((12, false)), (2, 0, 6), 0, &covered).is_some());
    assert!(external_index_refusal(index, (2, 4, 3), 0, &covered).is_some());
    assert!(external_index_refusal(index, (2, 0, 7), 0, &covered).is_some());
    // A base vertex can move a 16-bit index past the stand-in's vertices.
    assert!(external_index_refusal(index, (2, 0, 6), 1, &covered).is_some());
}

/// A strip's pipeline names the index format of what it reads: a buffer's 16-bit indices, or
/// 32-bit ones (a mesh's, or a buffer's); lists name none.
#[test]
fn strip_pipelines_name_the_index_format_they_read() {
    use resources::Topology;
    assert_eq!(
        strip_index(Topology::LineStrip, true),
        Some(wgpu::IndexFormat::Uint16)
    );
    assert_eq!(
        strip_index(Topology::LineStrip, false),
        Some(wgpu::IndexFormat::Uint32)
    );
    for list in [Topology::Triangles, Topology::Lines, Topology::Points] {
        assert_eq!(strip_index(list, true), None);
        assert_eq!(strip_index(list, false), None);
    }
}

/// A draw whose program reads no vertex inputs binds no vertex buffer: it reads 32-bit
/// indices, indirect counts and base vertices whatever its stand-in holds. 32-bit indices
/// still need the buffer to hold them, and a program reading inputs refuses them.
#[test]
fn draws_without_vertex_inputs_read_any_indices() {
    let index = Some((24, true));
    let mut procedural = stand_in(false);
    procedural.vertex_inputs = false;
    procedural.vertex_bytes = 4;
    let mut indirect = DrawInputs { ..procedural };
    indirect.indirect = true;
    for draws in [vec![procedural], vec![indirect]] {
        for size in [2, 4] {
            for base_vertex in [0, 4, -2] {
                assert_eq!(
                    external_index_refusal(index, (size, 0, 6), base_vertex, &draws),
                    None
                );
            }
        }
    }
    let mut procedural = stand_in(false);
    procedural.vertex_inputs = false;
    assert!(external_index_refusal(index, (4, 1, 6), 0, &[procedural]).is_some());
    assert!(external_index_refusal(index, (4, 0, 6), 0, &[stand_in(false)]).is_some());
}

#[test]
fn texture_and_buffer_group_lookups_match_owned_keys_and_disambiguate_defaults() {
    let mut tex_map: hashbrown::HashMap<TextureGroupKey, u32> = Default::default();
    let slots_white = vec![
        TextureSlotKey {
            raw: 42,
            generation: 7,
            default_tag: default_texture_tag("white"),
        },
        TextureSlotKey {
            raw: 0,
            generation: 0,
            default_tag: default_texture_tag("white"),
        },
    ];
    let slots_bump = vec![
        TextureSlotKey {
            raw: 42,
            generation: 7,
            default_tag: default_texture_tag("white"),
        },
        TextureSlotKey {
            raw: 0,
            generation: 0,
            default_tag: default_texture_tag("bump"),
        },
    ];
    tex_map.insert(
        TextureGroupKey {
            program: 3,
            space: 1,
            slots: slots_white.clone(),
        },
        100,
    );
    tex_map.insert(
        TextureGroupKey {
            program: 3,
            space: 1,
            slots: slots_bump.clone(),
        },
        200,
    );
    assert_eq!(
        tex_map.get(&TextureGroupLookup {
            program: 3,
            space: 1,
            slots: &slots_white,
        }),
        Some(&100)
    );
    assert_eq!(
        tex_map.get(&TextureGroupLookup {
            program: 3,
            space: 1,
            slots: &slots_bump,
        }),
        Some(&200)
    );
    assert_eq!(
        tex_map.get(&TextureGroupLookup {
            program: 3,
            space: 0,
            slots: &slots_white,
        }),
        None
    );
    // Different generation invalidates lookup even for the same raw handle.
    let mut stale = slots_white.clone();
    stale[0].generation = 8;
    assert_eq!(
        tex_map.get(&TextureGroupLookup {
            program: 3,
            space: 1,
            slots: &stale,
        }),
        None
    );

    let mut buf_map: hashbrown::HashMap<BufferGroupKey, u32> = Default::default();
    let buf_slots = vec![
        BufferSlotKey {
            handle: 11,
            counter: false,
            texture: false,
        },
        BufferSlotKey {
            handle: 11,
            counter: true,
            texture: false,
        },
    ];
    buf_map.insert(
        BufferGroupKey {
            program: 9,
            slots: buf_slots.clone(),
        },
        300,
    );
    assert_eq!(
        buf_map.get(&BufferGroupLookup {
            program: 9,
            slots: &buf_slots,
        }),
        Some(&300)
    );
    let mut non_counter = buf_slots.clone();
    non_counter[1].counter = false;
    assert_eq!(
        buf_map.get(&BufferGroupLookup {
            program: 9,
            slots: &non_counter,
        }),
        None
    );

    // Every built-in default texture name maps to a distinct non-zero tag (gray/grey share).
    let distinct = [
        "white",
        "black",
        "unbound-unassigned",
        "gray",
        "linearGray",
        "bump",
        "red",
        "unity_NHxRoughness",
    ];
    let mut tags = std::collections::HashSet::new();
    for name in distinct {
        let tag = default_texture_tag(name);
        assert_ne!(tag, 0);
        assert!(tags.insert(tag), "duplicate tag for {name}");
    }
    assert_eq!(default_texture_tag("gray"), default_texture_tag("grey"));
    assert_eq!(
        default_texture_tag("linearGray"),
        default_texture_tag("linearGrey")
    );
}

#[test]
fn global_tex_slot_tracks_additions_and_in_place_updates() {
    let slot = GlobalTexSlot::default();
    let cam_depth = PropName::intern("_CameraDepthTexture");
    let mut globals: Vec<(PropName, owned::PropertyValue)> = Vec::new();
    let mut index = owned::NameIndex::default();
    index.refresh(&globals);
    assert_eq!(slot.find_handle(&globals, &index, cam_depth), 0);

    globals.push((
        "_Other".into(),
        owned::PropertyValue::Texture {
            handle: 11,
            st: [1.0, 1.0, 0.0, 0.0],
        },
    ));
    index.refresh(&globals);
    assert_eq!(slot.find_handle(&globals, &index, cam_depth), 0);

    globals.push((
        cam_depth,
        owned::PropertyValue::Texture {
            handle: 42,
            st: [1.0, 1.0, 0.0, 0.0],
        },
    ));
    index.refresh(&globals);
    assert_eq!(slot.find_handle(&globals, &index, cam_depth), 42);

    // In-place update is observed immediately via the cached position.
    globals[1].1 = owned::PropertyValue::Texture {
        handle: 99,
        st: [1.0, 1.0, 0.0, 0.0],
    };
    assert_eq!(slot.find_handle(&globals, &index, cam_depth), 99);

    // Overwriting with a non-texture returns 0.
    globals[1].1 = owned::PropertyValue::Float(1.0);
    assert_eq!(slot.find_handle(&globals, &index, cam_depth), 0);
}

#[test]
fn a_draw_property_of_a_texture_name_hides_the_material_texture_whatever_its_type() {
    let detail = PropName::intern("_DetailTex");
    let other = PropName::intern("_OtherTex");
    let texture = |handle| owned::PropertyValue::Texture {
        handle,
        st: [1.0, 1.0, 0.0, 0.0],
    };
    let material = owned::Material {
        properties: vec![("_DetailTex".into(), texture(5))],
        ..Default::default()
    };
    assert_eq!(layered_texture(&[], &material, detail), 5);
    let float = [(detail, owned::PropertyValue::Float(1.0))];
    assert_eq!(layered_texture(&float, &material, detail), 0);
    let last = [(detail, texture(7)), (detail, texture(9))];
    assert_eq!(layered_texture(&last, &material, detail), 9);
    assert_eq!(layered_texture(&float, &material, other), 0);

    // A stale vector property of the same name on the material itself must not shadow the
    // material's texture, while a draw-level float override still hides it.
    let color = PropName::intern("_Color");
    let mat_with_dup = owned::Material {
        properties: vec![
            (color, owned::PropertyValue::Vector([1.0, 1.0, 1.0, 1.0])),
            (color, texture(42)),
        ],
        ..Default::default()
    };
    assert_eq!(layered_texture(&[], &mat_with_dup, color), 42);
    let draw_float = [(color, owned::PropertyValue::Float(1.0))];
    assert_eq!(layered_texture(&draw_float, &mat_with_dup, color), 0);
}

#[test]
fn scan_draw_properties_summarizes_last_wins_main_tex_and_flags() {
    let empty = scan_draw_properties(&[]);
    assert_eq!(empty.main_tex_override, None);
    assert!(!empty.has_texture_override);
    assert!(!empty.has_buffer_override);
    assert!(!empty.has_mesh_batch_limits);
    assert_eq!(empty.mesh_batch_limits, None);

    let props: Vec<(PropName, owned::PropertyValue)> = vec![
        (
            "_MainTex".into(),
            owned::PropertyValue::Texture {
                handle: 10,
                st: [1.0, 1.0, 0.0, 0.0],
            },
        ),
        (
            "_MainTex".into(),
            owned::PropertyValue::Texture {
                handle: 20,
                st: [1.0, 1.0, 0.0, 0.0],
            },
        ),
        (
            "unity_DOTSInstanceData".into(),
            owned::PropertyValue::Buffer(7),
        ),
        (
            "<MeshInstanceBatchLimits>".into(),
            owned::PropertyValue::Vector([511.0, 1023.0, 16384.0, 0.0]),
        ),
    ];
    let s = scan_draw_properties(&props);
    assert_eq!(s.main_tex_override, Some(20));
    assert!(s.has_texture_override);
    assert!(s.has_buffer_override);
    assert!(!s.has_other_buffer_override);
    assert_eq!(s.dots_data_buffer, 7);
    assert_eq!(s.dots_indirect_vis_buffer, 0);
    assert!(s.has_mesh_batch_limits);
    assert_eq!(s.mesh_batch_limits, Some([511.0, 1023.0, 16384.0, 0.0]));

    // DOTS indirect visibility buffer is recognized alongside `unity_DOTSInstanceData`, while
    // any non-DOTS buffer override or non-buffer shadowing sets `has_other_buffer_override`.
    let dots_both: Vec<(PropName, owned::PropertyValue)> = vec![
        (
            "unity_DOTSInstanceData".into(),
            owned::PropertyValue::Buffer(7),
        ),
        (
            crate::dots::INDIRECT_VISIBILITY_BUFFER.into(),
            owned::PropertyValue::Buffer(9),
        ),
    ];
    let sd = scan_draw_properties(&dots_both);
    assert!(sd.has_buffer_override);
    assert!(!sd.has_other_buffer_override);
    assert_eq!(sd.dots_data_buffer, 7);
    assert_eq!(sd.dots_indirect_vis_buffer, 9);

    let extra_buf: Vec<(PropName, owned::PropertyValue)> = vec![
        (
            "unity_DOTSInstanceData".into(),
            owned::PropertyValue::Buffer(7),
        ),
        ("_CustomBuf".into(), owned::PropertyValue::Buffer(11)),
    ];
    assert!(scan_draw_properties(&extra_buf).has_other_buffer_override);

    let shadowed_dots: Vec<(PropName, owned::PropertyValue)> = vec![
        (
            "unity_DOTSInstanceData".into(),
            owned::PropertyValue::Buffer(7),
        ),
        (
            "unity_DOTSInstanceData".into(),
            owned::PropertyValue::Float(1.0),
        ),
    ];
    let ss = scan_draw_properties(&shadowed_dots);
    assert!(ss.has_other_buffer_override);
    assert_eq!(ss.dots_data_buffer, 0);

    // Trailing non-texture `_MainTex` masks an earlier texture override.
    let masked: Vec<(PropName, owned::PropertyValue)> = vec![
        (
            "_MainTex".into(),
            owned::PropertyValue::Texture {
                handle: 10,
                st: [1.0, 1.0, 0.0, 0.0],
            },
        ),
        ("_MainTex".into(), owned::PropertyValue::Float(1.0)),
    ];
    let sm = scan_draw_properties(&masked);
    assert_eq!(sm.main_tex_override, Some(0));
    assert!(sm.has_texture_override);
}

#[test]
fn effective_direct_instances_keeps_zero_marker_unmultiplied() {
    for mult in [1u32, 2, 3, 5] {
        assert_eq!(effective_direct_instances(0, mult), 1);
        assert_eq!(effective_direct_instances(1, mult), mult);
        assert_eq!(effective_direct_instances(2, mult), 2 * mult);
    }
}

#[test]
fn depth_texture_usage_enables_copies_for_single_sample_only() {
    let single = resources::depth_texture_usage(1);
    assert!(single.contains(wgpu::TextureUsages::COPY_SRC));
    assert!(single.contains(wgpu::TextureUsages::COPY_DST));
    assert!(single.contains(wgpu::TextureUsages::RENDER_ATTACHMENT));
    assert!(single.contains(wgpu::TextureUsages::TEXTURE_BINDING));

    let msaa = resources::depth_texture_usage(4);
    assert!(!msaa.contains(wgpu::TextureUsages::COPY_SRC));
    assert!(!msaa.contains(wgpu::TextureUsages::COPY_DST));
    assert!(msaa.contains(wgpu::TextureUsages::RENDER_ATTACHMENT));
}

pub(super) fn test_renderer() -> Option<(UnityRenderer, std::sync::MutexGuard<'static, ()>)> {
    let guard = crate::gpu_test_lock();
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
        backends: wgpu::Backends::PRIMARY,
        ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
    });
    let adapter = crate::device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
        power_preference: wgpu::PowerPreference::HighPerformance,
        ..Default::default()
    }))
    .ok()?;
    let (device, queue) =
        crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default())).ok()?;
    let resolver = Resolver::new(crate::shaderlab::ShaderIndex::scan(&[]));
    let compiled = compiled::CompiledPrograms::new(None);
    let presented = Arc::new(Mutex::new(None));
    let conventions = DeviceConventions::of(unbound_compat::GraphicsDevice::Vulkan);
    Some((
        UnityRenderer::new(
            adapter,
            device,
            queue,
            resolver,
            compiled,
            presented,
            conventions,
            true,
            None,
        ),
        guard,
    ))
}

#[test]
fn batched_mid_frame_executes_and_buffer_writes_submit_once_per_frame() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let initial_submits = renderer.submit_count();

    // Interleave multiple execute() batches, CPU material/sampler updates, buffer creates,
    // repeated WAR/WAW BufferData writes, CopyBuffer, and ReleaseBuffer within one frame.
    let mut b1 = CommandBatch::new();
    b1.push(Command::BeginFrame {
        screen_width: 32,
        screen_height: 32,
        color_space: 1,
        fixed_game_view: false,
    });
    b1.push(Command::CreateBuffer {
        handle: 1,
        size: 16,
        usage: 0,
    });
    b1.push(Command::CreateBuffer {
        handle: 2,
        size: 16,
        usage: 0,
    });
    b1.push(Command::CreateBuffer {
        handle: 3,
        size: 16,
        usage: 0,
    });
    let data1 = b1.push_bytes(&[1, 2, 3, 4, 5, 6, 7, 8]);
    b1.push(Command::BufferData {
        handle: 1,
        offset: 0,
        data: data1,
    });
    b1.push(Command::CopyBuffer {
        source: 1,
        source_offset: 0,
        destination: 2,
        destination_offset: 0,
        size: 8,
    });
    renderer.execute(b1);
    // Mid-frame material and sampler mutations must not trigger a GPU submission.
    renderer.apply(Upload::UpdateMaterial(10, owned::Material::default()));
    renderer.apply(Upload::TextureSampler(99, [1, 0, 0, 0, 1]));
    assert_eq!(
        renderer.submit_count(),
        initial_submits,
        "mid-frame batches and CPU-only uploads should stay deferred until EndFrame"
    );

    // Overwrite buffer 1 AFTER CopyBuffer(1 -> 2), then copy updated buffer 1 into buffer 3.
    let mut b2 = CommandBatch::new();
    let data2 = b2.push_bytes(&[10, 20, 30, 40, 50, 60, 70, 80]);
    b2.push(Command::BufferData {
        handle: 1,
        offset: 0,
        data: data2,
    });
    b2.push(Command::CopyBuffer {
        source: 1,
        source_offset: 0,
        destination: 3,
        destination_offset: 0,
        size: 8,
    });
    b2.push(Command::ReleaseBuffer(1));
    b2.push(Command::EndFrame);
    renderer.execute(b2);

    assert_eq!(
        renderer.submit_count(),
        initial_submits + 1,
        "entire frame with interleaved executes and WAR/WAW BufferData must submit once"
    );

    // Verify strict GPU command ordering: buffer 2 got first write, buffer 3 got second write.
    assert_eq!(
        renderer.read_buffer(2, 0, 8).as_deref(),
        Some(&[1u8, 2, 3, 4, 5, 6, 7, 8][..])
    );
    assert_eq!(
        renderer.read_buffer(3, 0, 8).as_deref(),
        Some(&[10u8, 20, 30, 40, 50, 60, 70, 80][..])
    );
}

#[test]
fn read_buffer_and_signal_fence_flush_deferred_work_automatically() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };

    // Direct non-hazard buffer write with no EndFrame requires zero extra submissions and
    // is visible to synchronous read_buffer.
    let before_write = renderer.submit_count();
    let mut b1 = CommandBatch::new();
    b1.push(Command::CreateBuffer {
        handle: 11,
        size: 16,
        usage: 0,
    });
    b1.push(Command::CreateBuffer {
        handle: 12,
        size: 16,
        usage: 0,
    });
    let data1 = b1.push_bytes(&[0xAA, 0xBB, 0xCC, 0xDD]);
    b1.push(Command::BufferData {
        handle: 11,
        offset: 0,
        data: data1,
    });
    renderer.execute(b1);
    assert_eq!(
        renderer.submit_count(),
        before_write,
        "non-hazard BufferData must go straight through queue.write_buffer without submitting"
    );
    assert_eq!(
        renderer.read_buffer(11, 0, 4).as_deref(),
        Some(&[0xAAu8, 0xBB, 0xCC, 0xDD][..])
    );

    // SignalFence must flush queued ops and in-batch StageCopy hazards ahead of the fence.
    let before_fence = renderer.submit_count();
    let mut b2 = CommandBatch::new();
    b2.push(Command::CopyBuffer {
        source: 11,
        source_offset: 0,
        destination: 12,
        destination_offset: 0,
        size: 4,
    });
    let data2 = b2.push_bytes(&[9, 8, 7, 6]);
    b2.push(Command::BufferData {
        handle: 11,
        offset: 0,
        data: data2,
    });
    b2.push(Command::SignalFence(1));
    renderer.execute(b2);
    assert_eq!(
        renderer.submit_count(),
        before_fence + 1,
        "SignalFence must flush pending ops and in-batch StageCopy ahead of the fence marker"
    );
    assert_eq!(
        renderer.read_buffer(12, 0, 4).as_deref(),
        Some(&[0xAAu8, 0xBB, 0xCC, 0xDD][..]),
        "CopyBuffer must observe pre-hazard buffer contents"
    );
    assert_eq!(
        renderer.read_buffer(11, 0, 4).as_deref(),
        Some(&[9u8, 8, 7, 6][..]),
        "in-batch StageCopy hazard must apply after CopyBuffer"
    );
}

#[test]
fn mesh_upload_hazard_flushes_only_when_referenced() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    use crate::protocol::{SubMeshPacket, Vector3};
    let quad = owned::Mesh {
        positions: vec![
            Vector3 {
                x: 0.0,
                y: 0.0,
                z: 0.0,
            },
            Vector3 {
                x: 1.0,
                y: 0.0,
                z: 0.0,
            },
            Vector3 {
                x: 0.0,
                y: 1.0,
                z: 0.0,
            },
        ],
        normals: vec![],
        tangents: vec![],
        colors: vec![],
        uv: Default::default(),
        indices: vec![0, 1, 2],
        submeshes: vec![SubMeshPacket {
            index_start: 0,
            index_count: 3,
            base_vertex: 0,
            topology: 0,
        }],
    };
    renderer.apply(Upload::UploadMesh(1, quad.clone()));
    renderer.apply(Upload::UploadMesh(2, quad.clone()));
    renderer.apply(Upload::UpdateMaterial(1, owned::Material::default()));
    renderer.flush_deferred();

    let before = renderer.submit_count();
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 1,
                fixed_game_view: false,
            },
            Command::SetTarget {
                color: 0,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Draw(commands::Draw {
                mesh: 1,
                submesh: 0,
                material: 1,
                pass: 0,
                model: IDENTITY,
                color: [1.0; 4],
                main_texture: 0,
                clip: None,
                raw_winding: false,
                flip_winding: false,
                tint: commands::DrawTint::None,
                properties: commands::ArenaRange::EMPTY,
            }),
        ]
        .into(),
    );
    assert_eq!(renderer.submit_count(), before);

    // Uploading unreferenced mesh 2 must NOT flush the deferred draw of mesh 1.
    renderer.apply(Upload::UploadMesh(2, quad.clone()));
    assert_eq!(renderer.submit_count(), before);

    // Re-uploading referenced mesh 1 without compute/GraphicsBuffer bindings detaches into a
    // fresh/pooled GPU buffer instead of forcing a mid-frame flush; the old buffer is retired
    // until submission completes.
    let old_vertex = renderer.resources.meshes[&1].vertex.clone();
    renderer.apply(Upload::UploadMesh(1, quad.clone()));
    assert_eq!(renderer.submit_count(), before);
    assert_ne!(renderer.resources.meshes[&1].vertex, old_vertex);
    assert!(!renderer.batch.retired_mesh_buffers.is_empty());

    // Control: when a referenced mesh has active compute/GraphicsBuffer bindings, re-uploading
    // MUST still flush before overwriting to preserve compute/draw ordering.
    renderer.resources.mesh_buffer_meshes.insert(1);
    renderer.batch.pending_mesh_handles.insert(1);
    renderer.apply(Upload::UploadMesh(1, quad));
    assert_eq!(renderer.submit_count(), before + 1);
    renderer.resources.mesh_buffer_meshes.clear();
}

#[test]
fn release_texture_flushes_pending_mips_without_panicking() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let rt_mip = |defer_mips| owned::Texture {
        width: 8,
        height: 8,
        layers: 1,
        mip_count: 4,
        render_target: true,
        auto_generate_mips: true,
        defer_mips,
        samples: 1,
        ..Default::default()
    };
    renderer.apply(Upload::UploadTexture(10, rt_mip(false)));
    renderer.apply(Upload::UploadTexture(11, rt_mip(false)));

    // Draw/clear into mipmapped target 10, switch away to 11, then release 10 mid-frame.
    // ReleaseTexture must flush before tearing down `self.mipmaps` levels for target 10.
    let before = renderer.submit_count();
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 1,
                fixed_game_view: false,
            },
            Command::SetTarget {
                color: 10,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: commands::clear::COLOR,
                color: [1.0, 0.0, 0.0, 1.0],
                depth: 1.0,
                stencil: 0,
            },
            Command::GenerateMips { texture: 10 },
            Command::SetTarget {
                color: 11,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
        ]
        .into(),
    );
    assert_eq!(renderer.submit_count(), before);

    renderer.apply(Upload::ReleaseTexture(10));
    assert_eq!(
        renderer.submit_count(),
        before + 1,
        "ReleaseTexture must flush pending Op::Mips / auto_mips referencing handle 10"
    );
    renderer.execute(vec![Command::EndFrame].into());
}

#[test]
fn cross_batch_deferred_mips_flushes_on_upload_or_release() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let rt_deferred = owned::Texture {
        width: 8,
        height: 8,
        layers: 1,
        mip_count: 4,
        render_target: true,
        auto_generate_mips: true,
        defer_mips: true,
        samples: 1,
        ..Default::default()
    };
    renderer.apply(Upload::UploadTexture(20, rt_deferred.clone()));
    renderer.apply(Upload::UploadTexture(21, rt_deferred.clone()));

    // Batch 1 renders into deferred-mip target 20 and flushes via SignalFence, clearing
    // `pending_texture_handles` while `pending_mips` still retains target 20's storage.
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 1,
                fixed_game_view: false,
            },
            Command::SetTarget {
                color: 20,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: commands::clear::COLOR,
                color: [0.0, 1.0, 0.0, 1.0],
                depth: 1.0,
                stencil: 0,
            },
            Command::SignalFence(1),
        ]
        .into(),
    );

    // Batch 2 switches to 21 and clears it, draining 20's `Op::Mips` into `deferred_passes`.
    let before = renderer.submit_count();
    renderer.execute(
        vec![
            Command::SetTarget {
                color: 21,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: commands::clear::COLOR,
                color: [0.0, 0.0, 1.0, 1.0],
                depth: 1.0,
                stencil: 0,
            },
        ]
        .into(),
    );
    assert_eq!(renderer.submit_count(), before);

    // Releasing 20 must see its storage in `pending_texture_storage` and flush first.
    renderer.apply(Upload::ReleaseTexture(20));
    assert_eq!(
        renderer.submit_count(),
        before + 1,
        "ReleaseTexture must flush cross-batch Op::Mips drained from pending_mips"
    );
    renderer.execute(vec![Command::EndFrame].into());
}

#[test]
fn begin_frame_coalesces_deferred_offscreen_work_and_preserves_depth_copy() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let depth_rt = owned::Texture {
        width: 8,
        height: 8,
        layers: 1,
        mip_count: 1,
        format: 5,
        render_target: true,
        depth_bits: 24,
        samples: 1,
        ..Default::default()
    };
    renderer.apply(Upload::UploadTexture(30, depth_rt));
    assert!(renderer.fill_depth_copy(30));

    let before = renderer.submit_count();
    // Offscreen batch without EndFrame writes into depth-only target 30.
    renderer.execute(
        vec![
            Command::SetTarget {
                color: 30,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: commands::clear::DEPTH,
                color: [0.0; 4],
                depth: 0.5,
                stencil: 0,
            },
        ]
        .into(),
    );
    assert_eq!(renderer.submit_count(), before);

    // Next frame's BeginFrame coalesces the prior offscreen batch and its depth copy into the
    // new frame's single CommandEncoder/submission instead of splitting the queue.
    renderer.execute(
        vec![Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 1,
            fixed_game_view: false,
        }]
        .into(),
    );
    assert_eq!(
        renderer.submit_count(),
        before,
        "BeginFrame must keep prior offscreen work deferred for the new frame's submission"
    );
    assert!(renderer.targets.depth_target.is_none());
    assert!(
        renderer
            .resources
            .textures
            .get(&30)
            .is_some_and(|t| t.depth_copy_dirty),
        "BeginFrame must preserve depth_copy_dirty across frames until a reader samples texture 30"
    );
    assert!(
        !renderer
            .batch
            .deferred_passes
            .iter()
            .any(|op| matches!(op, Op::DepthCopy(_))),
        "BeginFrame must not eagerly enqueue an unused DepthCopy when nothing has read texture 30"
    );

    renderer.execute(vec![Command::EndFrame].into());
    assert_eq!(
        renderer.submit_count(),
        before + 1,
        "EndFrame must submit the coalesced offscreen work and new frame in one submission"
    );

    // Control: when an unended prior frame already touched the screen, BeginFrame MUST flush
    // it so two screen frames are never merged into one submission.
    let before_screen_flush = renderer.submit_count();
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 1,
                fixed_game_view: false,
            },
            Command::SetTarget {
                color: 0,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: commands::clear::COLOR,
                color: [1.0, 0.0, 0.0, 1.0],
                depth: 1.0,
                stencil: 0,
            },
        ]
        .into(),
    );
    assert_eq!(renderer.submit_count(), before_screen_flush);
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 1,
                fixed_game_view: false,
            },
            Command::EndFrame,
        ]
        .into(),
    );
    assert_eq!(
        renderer.submit_count(),
        before_screen_flush + 2,
        "an unended screen frame must still flush on the next BeginFrame"
    );
}

#[test]
fn async_buffer_readback_preserves_order_wait_and_buffer_reuse() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let hub = renderer.readback_hub();
    let before = renderer.submit_count();
    let mut b1 = CommandBatch::new();
    b1.push(Command::CreateBuffer {
        handle: 101,
        size: 16,
        usage: 0,
    });
    let init_data: Vec<u8> = (1u8..=16).collect();
    let data1 = b1.push_bytes(&init_data);
    b1.push(Command::BufferData {
        handle: 101,
        offset: 0,
        data: data1,
    });
    renderer.execute(b1);

    // Enqueue readback 1 before overwriting and releasing buffer 101.
    let id1 = hub.allocate_queued();
    renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
        id: id1,
        handle: 101,
        offset: 4,
        size: 8,
    });
    assert_eq!(
        renderer.submit_count(),
        before,
        "async buffer readback must batch into deferred_passes without forcing a submit"
    );
    assert!(matches!(
        hub.try_take(id1),
        crate::protocol::AsyncReadbackPoll::Pending
    ));

    // Overwrite buffer 101 (must stage-copy AFTER readback 1), enqueue readback 2, then release.
    let mut b2 = CommandBatch::new();
    let overwrite_data: Vec<u8> = (100u8..=115).collect();
    let data2 = b2.push_bytes(&overwrite_data);
    b2.push(Command::BufferData {
        handle: 101,
        offset: 0,
        data: data2,
    });
    renderer.execute(b2);
    let id2 = hub.allocate_queued();
    renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
        id: id2,
        handle: 101,
        offset: 0,
        size: 4,
    });
    renderer.execute(vec![Command::ReleaseBuffer(101), Command::EndFrame].into());
    assert_eq!(
        renderer.submit_count(),
        before + 1,
        "both async readbacks and the intervening overwrite must submit in one frame encoder"
    );

    let data1 = hub.wait(id1, || renderer.flush_deferred());
    let data2 = hub.wait(id2, || renderer.flush_deferred());
    assert_eq!(data1.as_deref(), Some(&[5u8, 6, 7, 8, 9, 10, 11, 12][..]));
    assert_eq!(data2.as_deref(), Some(&[100u8, 101, 102, 103][..]));
    let pooled_after_first_wave = hub.pooled_count();
    assert!(
        pooled_after_first_wave >= 1,
        "completed async readback staging buffers must be recycled into the pool"
    );

    // Reuse a pooled staging buffer via non-blocking poll + try_take.
    let mut b3 = CommandBatch::new();
    b3.push(Command::CreateBuffer {
        handle: 102,
        size: 16,
        usage: 0,
    });
    let data3 = b3.push_bytes(&[0xDE, 0xAD, 0xBE, 0xEF]);
    b3.push(Command::BufferData {
        handle: 102,
        offset: 0,
        data: data3,
    });
    renderer.execute(b3);
    let id3 = hub.allocate_queued();
    renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
        id: id3,
        handle: 102,
        offset: 0,
        size: 4,
    });
    renderer.execute(vec![Command::EndFrame].into());
    let mut polled = None;
    for _ in 0..2000 {
        hub.poll_nonblocking();
        match hub.try_take(id3) {
            crate::protocol::AsyncReadbackPoll::Ready(bytes) => {
                polled = Some(bytes);
                break;
            }
            crate::protocol::AsyncReadbackPoll::Pending => {
                std::thread::sleep(std::time::Duration::from_millis(1));
            }
            crate::protocol::AsyncReadbackPoll::Error => {
                panic!("unexpected async readback error");
            }
        }
    }
    assert_eq!(polled.as_deref(), Some(&[0xDEu8, 0xAD, 0xBE, 0xEF][..]));
    assert_eq!(
        hub.pooled_count(),
        pooled_after_first_wave,
        "third readback must reuse a pooled staging buffer without growing the pool"
    );
    assert_eq!(hub.in_flight_count(), 0);
}

#[test]
fn async_readback_handles_invalid_handles_same_frame_wait_and_cancel() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let hub = renderer.readback_hub();

    // Invalid buffer & texture handles resolve to Error cleanly without hanging.
    let bad_buf = hub.allocate_queued();
    renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
        id: bad_buf,
        handle: 9999,
        offset: 0,
        size: 4,
    });
    assert!(matches!(
        hub.try_take(bad_buf),
        crate::protocol::AsyncReadbackPoll::Error
    ));

    let bad_tex = hub.allocate_queued();
    renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Texture {
        id: bad_tex,
        texture: 9999,
        mip: 0,
        layer: 0,
        rect: [0, 0, 2, 2],
        options: TextureReadOptions::default(),
    });
    assert!(matches!(
        hub.try_take(bad_tex),
        crate::protocol::AsyncReadbackPoll::Error
    ));

    // Same-frame WaitForCompletion (before EndFrame) must flush deferred_passes and return data.
    let mut b = CommandBatch::new();
    b.push(Command::CreateBuffer {
        handle: 103,
        size: 8,
        usage: 0,
    });
    let data = b.push_bytes(&[7, 8, 9, 10]);
    b.push(Command::BufferData {
        handle: 103,
        offset: 0,
        data,
    });
    renderer.execute(b);
    let same_frame = hub.allocate_queued();
    renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
        id: same_frame,
        handle: 103,
        offset: 0,
        size: 4,
    });
    assert_eq!(
        hub.wait(same_frame, || renderer.flush_deferred())
            .as_deref(),
        Some(&[7u8, 8, 9, 10][..])
    );

    // Cancelling while Queued and while Mapped leaves zero leaked entries.
    let cancel_queued = hub.allocate_queued();
    renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
        id: cancel_queued,
        handle: 103,
        offset: 0,
        size: 4,
    });
    hub.cancel(cancel_queued);
    renderer.execute(vec![Command::EndFrame].into());
    assert!(matches!(
        hub.try_take(cancel_queued),
        crate::protocol::AsyncReadbackPoll::Error
    ));

    let cancel_mapped = hub.allocate_queued();
    renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
        id: cancel_mapped,
        handle: 103,
        offset: 0,
        size: 4,
    });
    renderer.execute(vec![Command::EndFrame].into());
    hub.cancel(cancel_mapped);
    assert_eq!(hub.in_flight_count(), 0);
}

#[test]
fn async_texture_readback_matches_synchronous_decode_across_release() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let hub = renderer.readback_hub();
    let tex = owned::Texture {
        width: 2,
        height: 2,
        layers: 1,
        mip_count: 1,
        format: 0,
        data: vec![
            10, 20, 30, 255, 40, 50, 60, 255, 70, 80, 90, 255, 100, 110, 120, 255,
        ],
        ..Default::default()
    };
    renderer.apply(Upload::UploadTexture(201, tex));
    let expected = renderer
        .read_texture(201, 0, 0, [0, 0, 2, 2], TextureReadOptions::default())
        .expect("sync texture readback");

    let id = hub.allocate_queued();
    renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Texture {
        id,
        texture: 201,
        mip: 0,
        layer: 0,
        rect: [0, 0, 2, 2],
        options: TextureReadOptions::default(),
    });
    // Release the texture immediately after enqueueing; the queued copy must still succeed.
    renderer.apply(Upload::ReleaseTexture(201));
    renderer.execute(vec![Command::EndFrame].into());
    let actual = hub
        .wait(id, || renderer.flush_deferred())
        .expect("async texture readback");
    assert_eq!(actual, expected);
    assert_eq!(hub.in_flight_count(), 0);
}

#[test]
fn gpu_backend_async_readback_orders_with_commands_and_waits_without_deadlock() {
    use crate::protocol::{AsyncReadbackPoll, RenderBackend};
    let Some((renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let backend = crate::backend::GpuBackend::new();
    backend.install(renderer);
    let mut b1 = CommandBatch::new();
    b1.push(Command::CreateBuffer {
        handle: 301,
        size: 16,
        usage: 0,
    });
    let data1 = b1.push_bytes(&[11, 22, 33, 44, 55, 66, 77, 88]);
    b1.push(Command::BufferData {
        handle: 301,
        offset: 0,
        data: data1,
    });
    backend.submit_commands(b1);
    let id1 = backend.read_buffer_async(301, 0, 4);
    assert_ne!(id1, 0);
    // Overwrite buffer immediately on game thread before waiting on id1.
    let mut b2 = CommandBatch::new();
    let data2 = b2.push_bytes(&[99, 98, 97, 96]);
    b2.push(Command::BufferData {
        handle: 301,
        offset: 0,
        data: data2,
    });
    backend.submit_commands(b2);
    let id2 = backend.read_buffer_async(301, 0, 4);
    assert_ne!(id2, 0);
    // Waiting on id1 before any EndFrame must flush in FIFO order without deadlocking.
    assert_eq!(
        backend.wait_async_readback(id1).as_deref(),
        Some(&[11u8, 22, 33, 44][..])
    );
    // Poll non-blockingly for id2 until ready.
    let mut got2 = None;
    for _ in 0..2000 {
        backend.poll_async_readbacks();
        match backend.try_take_async_readback(id2) {
            AsyncReadbackPoll::Ready(bytes) => {
                got2 = Some(bytes);
                break;
            }
            AsyncReadbackPoll::Pending => {
                std::thread::sleep(std::time::Duration::from_millis(1));
            }
            AsyncReadbackPoll::Error => panic!("unexpected async readback error for id2"),
        }
    }
    assert_eq!(got2.as_deref(), Some(&[99u8, 98, 97, 96][..]));
}

#[test]
fn gpu_backend_deterministic_readback_poll_completes_on_first_poll() {
    use crate::protocol::{AsyncReadbackPoll, RenderBackend};
    let Some((renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let backend = crate::backend::GpuBackend::new();
    backend.set_deterministic_readback_poll(true);
    backend.install(renderer);

    let mut batch = CommandBatch::new();
    batch.push(Command::CreateBuffer {
        handle: 311,
        size: 16,
        usage: 0,
    });
    let payload = batch.push_bytes(&[7, 0, 0, 0, 12, 0, 0, 0]);
    batch.push(Command::BufferData {
        handle: 311,
        offset: 0,
        data: payload,
    });
    backend.submit_commands(batch);
    let id = backend.read_buffer_async(311, 0, 8);
    assert_ne!(id, 0);

    // In deterministic (headless) mode, a single poll flushes queued copies and waits for
    // mapped staging buffers without needing retries or swapchain pacing.
    backend.poll_async_readbacks();
    match backend.try_take_async_readback(id) {
        AsyncReadbackPoll::Ready(bytes) => {
            assert_eq!(bytes, vec![7, 0, 0, 0, 12, 0, 0, 0]);
        }
        AsyncReadbackPoll::Pending => {
            panic!("expected immediate Ready in deterministic poll mode, got Pending")
        }
        AsyncReadbackPoll::Error => {
            panic!("expected immediate Ready in deterministic poll mode, got Error")
        }
    }
}

#[test]
fn set_target_fast_path_re_resolves_when_srgb_write_flags_change() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let set_screen = Command::SetTarget {
        color: 0,
        depth: 0,
        mip: 0,
        slice: 0,
        extra: commands::ArenaRange::EMPTY,
    };
    let camera_with_flags = |flags: u32| Command::Camera {
        view: IDENTITY,
        projection: IDENTITY,
        clip_planes: Some([0.1, 100.0]),
        flags,
    };

    // Linear project: screen target starts sRGB; NO_SRGB_WRITE + RebindTarget must switch
    // to non-sRGB even though the target handle (0) did not change.
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 1,
                fixed_game_view: false,
            },
            camera_with_flags(0),
            set_screen.clone(),
        ]
        .into(),
    );
    let srgb_fmt = renderer
        .state
        .target
        .as_ref()
        .and_then(|t| t.format)
        .expect("linear screen target format");
    assert!(
        srgb_fmt.is_srgb(),
        "expected sRGB screen format in linear mode, got {srgb_fmt:?}"
    );

    renderer.execute(
        vec![
            camera_with_flags(commands::camera::NO_SRGB_WRITE),
            set_screen.clone(),
        ]
        .into(),
    );
    let non_srgb_fmt = renderer
        .state
        .target
        .as_ref()
        .and_then(|t| t.format)
        .expect("no_srgb_write target format");
    assert!(
        !non_srgb_fmt.is_srgb(),
        "expected non-sRGB screen format after NO_SRGB_WRITE + SetTarget, got {non_srgb_fmt:?}"
    );

    // Control: Gamma project with GAMMA_FRAMEBUFFER_SRGB toggled on must re-resolve to sRGB.
    renderer.execute(
        vec![
            Command::EndFrame,
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 0,
                fixed_game_view: false,
            },
            camera_with_flags(0),
            set_screen.clone(),
        ]
        .into(),
    );
    let gamma_fmt = renderer
        .state
        .target
        .as_ref()
        .and_then(|t| t.format)
        .expect("gamma screen target format");
    assert!(
        !gamma_fmt.is_srgb(),
        "expected non-sRGB screen format in gamma mode, got {gamma_fmt:?}"
    );

    renderer.execute(
        vec![
            camera_with_flags(commands::camera::GAMMA_FRAMEBUFFER_SRGB),
            set_screen,
        ]
        .into(),
    );
    let gamma_srgb_fmt = renderer
        .state
        .target
        .as_ref()
        .and_then(|t| t.format)
        .expect("gamma_framebuffer_srgb target format");
    assert!(
        gamma_srgb_fmt.is_srgb(),
        "expected sRGB screen format after GAMMA_FRAMEBUFFER_SRGB + SetTarget, got {gamma_srgb_fmt:?}"
    );
}

#[test]
fn multi_layer_async_texture_readback_emits_no_redundant_depth_copies() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let hub = renderer.readback_hub();
    let depth_rt = owned::Texture {
        width: 8,
        height: 8,
        layers: 1,
        mip_count: 1,
        format: 5,
        render_target: true,
        depth_bits: 24,
        samples: 1,
        ..Default::default()
    };
    let array_tex = owned::Texture {
        width: 2,
        height: 2,
        layers: 3,
        mip_count: 1,
        format: 0,
        dimension: 5,
        data: vec![0x80; 2 * 2 * 4 * 3],
        ..Default::default()
    };
    renderer.apply(Upload::UploadTexture(401, depth_rt));
    renderer.apply(Upload::UploadTexture(402, array_tex));
    // Materialize `depth_copy` so `SetTarget(401)` tracks it as `depth_target`.
    assert!(renderer.fill_depth_copy(401));

    // Draw into depth-only target 401 so `depth_target` is active and dirty.
    renderer.execute(
        vec![
            Command::SetTarget {
                color: 401,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: commands::clear::DEPTH,
                color: [0.0; 4],
                depth: 0.5,
                stencil: 0,
            },
        ]
        .into(),
    );
    assert_eq!(renderer.targets.depth_target, Some(401));

    let ids: Vec<u64> = (0..3)
        .map(|layer| {
            let id = hub.allocate_queued();
            renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Texture {
                id,
                texture: 402,
                mip: 0,
                layer,
                rect: [0, 0, 2, 2],
                options: TextureReadOptions::default(),
            });
            id
        })
        .collect();
    let depth_copies = renderer
        .batch
        .deferred_passes
        .iter()
        .filter(|op| matches!(op, Op::DepthCopy(_)))
        .count();
    assert_eq!(
        depth_copies, 0,
        "multi-layer async readback of unrelated texture 402 must not emit a DepthCopy for depth target 401"
    );
    assert!(
        renderer
            .resources
            .textures
            .get(&401)
            .is_some_and(|t| t.depth_copy_dirty),
        "depth target 401 remains dirty until a float reader actually samples its depth copy"
    );
    renderer.execute(vec![Command::EndFrame].into());
    for id in ids {
        assert!(hub.wait(id, || renderer.flush_deferred()).is_some());
    }
}

#[test]
fn staging_ring_reuses_chunks_and_preserves_data_across_frames() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    const BYTES: usize = 16 * 1024;
    renderer.execute(
        vec![
            Command::CreateBuffer {
                handle: 501,
                size: BYTES as u64,
                usage: 0,
            },
            Command::CreateBuffer {
                handle: 502,
                size: BYTES as u64,
                usage: 0,
            },
        ]
        .into(),
    );

    for frame in 1u32..=12 {
        let payload: Vec<u8> = (0..BYTES / 4)
            .flat_map(|i| (frame * 10_000 + i as u32).to_le_bytes())
            .collect();
        let mut b = CommandBatch::new();
        b.push(Command::BeginFrame {
            screen_width: 16,
            screen_height: 16,
            color_space: 0,
            fixed_game_view: false,
        });
        let data = b.push_bytes(&payload);
        b.push(Command::BufferData {
            handle: 501,
            offset: 0,
            data,
        });
        b.push(Command::CopyBuffer {
            source: 501,
            source_offset: 0,
            destination: 502,
            destination_offset: 0,
            size: BYTES as u64,
        });
        b.push(Command::EndFrame);
        renderer.execute(b);
        let readback = renderer
            .read_buffer(502, 0, BYTES as u64)
            .expect("readback destination buffer");
        assert_eq!(
            readback, payload,
            "staging ring corruption on frame {frame}"
        );
    }
    assert!(
        renderer.batch.staging_ring.allocations() <= 4,
        "StagingRing should reuse chunks across frames, got {} allocations for 12 frames",
        renderer.batch.staging_ring.allocations()
    );
}

#[test]
fn post_end_frame_offscreen_work_coalesces_across_begin_frame_with_readback_order() {
    let Some((mut renderer, _gpu_lock)) = test_renderer() else {
        return;
    };
    let hub = renderer.readback_hub();
    renderer.execute(
        vec![
            Command::CreateBuffer {
                handle: 601,
                size: 16,
                usage: 0,
            },
            Command::CreateBuffer {
                handle: 602,
                size: 16,
                usage: 0,
            },
            Command::CreateBuffer {
                handle: 603,
                size: 16,
                usage: 0,
            },
        ]
        .into(),
    );

    // Complete frame 1 touching the screen so `screen_touched == true`, while
    // `screen_in_pending_batch` resets to `false` on flush.
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 0,
                fixed_game_view: false,
            },
            Command::SetTarget {
                color: 0,
                depth: 0,
                mip: 0,
                slice: 0,
                extra: commands::ArenaRange::EMPTY,
            },
            Command::Clear {
                flags: commands::clear::COLOR,
                color: [0.25, 0.5, 0.75, 1.0],
                depth: 1.0,
                stencil: 0,
            },
            Command::EndFrame,
        ]
        .into(),
    );
    assert!(renderer.targets.screen_touched);
    assert!(!renderer.targets.screen_in_pending_batch);
    let submits_after_f1 = renderer.submit_count();

    // Offscreen work queued after Frame 1's EndFrame and before Frame 2's BeginFrame.
    let pattern: Vec<u8> = [111u32, 222, 333, 444]
        .into_iter()
        .flat_map(u32::to_le_bytes)
        .collect();
    let mut b_off = CommandBatch::new();
    let data = b_off.push_bytes(&pattern);
    b_off.push(Command::BufferData {
        handle: 601,
        offset: 0,
        data,
    });
    b_off.push(Command::CopyBuffer {
        source: 601,
        source_offset: 0,
        destination: 602,
        destination_offset: 0,
        size: 16,
    });
    renderer.execute(b_off);
    assert_eq!(renderer.submit_count(), submits_after_f1);

    // Frame 2 begins, chains a copy from 602 -> 603, enqueues async readback, and ends.
    renderer.execute(
        vec![
            Command::BeginFrame {
                screen_width: 16,
                screen_height: 16,
                color_space: 0,
                fixed_game_view: false,
            },
            Command::CopyBuffer {
                source: 602,
                source_offset: 0,
                destination: 603,
                destination_offset: 0,
                size: 16,
            },
        ]
        .into(),
    );
    assert_eq!(
        renderer.submit_count(),
        submits_after_f1,
        "post-EndFrame offscreen work must coalesce into Frame 2 instead of flushing at BeginFrame"
    );
    let rb_id = hub.allocate_queued();
    renderer.enqueue_async_readback(readback::AsyncReadbackRequest::Buffer {
        id: rb_id,
        handle: 603,
        offset: 0,
        size: 16,
    });
    renderer.execute(vec![Command::EndFrame].into());
    assert_eq!(
        renderer.submit_count(),
        submits_after_f1 + 1,
        "coalesced pre-BeginFrame work + Frame 2 + async readback must submit in one batch"
    );
    let got = hub
        .wait(rb_id, || renderer.flush_deferred())
        .expect("async readback must complete");
    assert_eq!(got, pattern);
}

#[test]
fn write_mesh_buffer_uses_exact_size_initially_and_pow2_on_growth() {
    let Some((mut renderer, _guard)) = test_renderer() else {
        return;
    };
    let initial = vec![1u8; 3000];
    let buf = renderer.write_mesh_buffer(None, &initial, wgpu::BufferUsages::VERTEX, "test mesh");
    assert_eq!(
        buf.size(),
        3000,
        "initial static mesh upload must not round up to next_power_of_two"
    );

    // Growing an existing dynamic mesh buffer rounds up to next_power_of_two.
    let grown_data = vec![2u8; 5000];
    let grown = renderer.write_mesh_buffer(
        Some(buf),
        &grown_data,
        wgpu::BufferUsages::VERTEX,
        "test mesh",
    );
    assert_eq!(
        grown.size(),
        8192,
        "growing an existing mesh buffer must amortize reallocations via next_power_of_two"
    );
}
