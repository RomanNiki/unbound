//! Material block baking, instanced batch packing, and per-draw uniform buffer streaming.

use super::*;

/// Writes one uniform (not an array) for a draw. In a mesh instance (`DrawValues::instance`),
/// a scalar uniform whose draw property is an array takes the instance's element of it, or the
/// material's value past the array's end; a declared instanced property's single value reaches
/// instance zero only, the others keep the material's. Outside one, a declared instanced
/// property's array keeps the material's value.
#[cfg(test)]
pub(super) fn write_uniform(
    program: &Compiled,
    plan: &[Source],
    i: usize,
    v: &DrawValues,
    out: &mut [u8],
) {
    let name = &program.uniforms[i].name;
    let tex_base = name
        .strip_suffix("_ST")
        .or_else(|| name.strip_suffix("_TexelSize"))
        .map(PropName::intern)
        .unwrap_or(PropName::EMPTY);
    let texture_names: Vec<PropName> = program
        .textures
        .iter()
        .map(|t| PropName::intern(t))
        .collect();
    write_uniform_at(
        program,
        plan,
        PropName::intern(name),
        tex_base,
        &texture_names,
        i,
        program.uniforms[i].offset as usize,
        v,
        out,
    );
}

#[allow(clippy::too_many_arguments)]
pub(super) fn write_uniform_at<W: ByteWriter + ?Sized>(
    program: &Compiled,
    plan: &[Source],
    u_name: PropName,
    tex_base: PropName,
    texture_names: &[PropName],
    i: usize,
    offset: usize,
    v: &DrawValues,
    out: &mut W,
) {
    let u = &program.uniforms[i];
    if u.count != 1 || u.stride > 0 {
        return;
    }
    let instanced = || program.instanced_properties.contains(&u.name);
    if v.instance_empty
        && (instanced()
            || matches!(
                v.override_of_prop(u_name),
                Some(PropertyValue::Array { .. })
            ))
    {
        write_value_at(u, offset, &Value::Matrix([0.0; 16]), out);
        return;
    }
    let element;
    let material_only = match (v.instance, v.override_of_prop(u_name)) {
        (Some(index), Some(PropertyValue::Array { components, data })) => {
            element = array_element(*components, data, index);
            true
        }
        (Some(index), Some(_)) => {
            element = None;
            index > 0 && instanced()
        }
        (None, Some(PropertyValue::Array { .. })) => {
            element = None;
            instanced()
        }
        _ => {
            element = None;
            false
        }
    };
    // The material's values with the selected element, made only for the uniforms that take
    // them: a copy of the draw's values per uniform would cost more than the uniform itself.
    let value = if material_only {
        let selected = DrawValues {
            overrides: &[],
            element: element.as_ref().map(|e| (u_name, e)),
            ..*v
        };
        value(u_name, tex_base, plan[i], &selected, texture_names)
    } else {
        value(u_name, tex_base, plan[i], v, texture_names)
    };
    if let Some(value) = value {
        write_value_at(u, offset, &value, out);
    }
}

/// A value's components at `offset`: a matrix's columns are 8 bytes apart with 2 rows, 16
/// otherwise; values are 4x4.
pub(super) fn write_value_at<W: ByteWriter + ?Sized>(
    u: &unbound_shaders::Uniform,
    offset: usize,
    value: &Value,
    out: &mut W,
) {
    let out_len = out.byte_len();
    if u.scalar == Scalar::Float {
        match (value, u.rows, u.columns) {
            (Value::Vector(v), 1..=4, 1) => {
                let n = u.rows as usize;
                let end = offset + n * 4;
                if end <= out_len {
                    out.write_at(offset, bytemuck::cast_slice(&v[..n]));
                    return;
                }
            }
            (Value::Matrix(m), 4, 4) => {
                let end = offset + 64;
                if end <= out_len {
                    out.write_at(offset, bytemuck::cast_slice(m));
                    return;
                }
            }
            (Value::Matrix(m), 3, 3) => {
                if offset + 44 <= out_len {
                    out.write_at(offset, bytemuck::cast_slice(&m[0..3]));
                    out.write_at(offset + 16, bytemuck::cast_slice(&m[4..7]));
                    out.write_at(offset + 32, bytemuck::cast_slice(&m[8..11]));
                    return;
                }
            }
            _ => {}
        }
    }
    let values = value.as_slice();
    let column_stride = if u.rows == 2 { 8 } else { 16 };
    for c in 0..u.columns as usize {
        for r in 0..u.rows as usize {
            let x = values.get(c * 4 + r).copied().unwrap_or(0.0);
            let at = offset + c * column_stride + r * 4;
            if at + 4 > out_len {
                continue;
            }
            let bytes = match u.scalar {
                Scalar::Float => x.to_le_bytes(),
                Scalar::Int => (x as i32).to_le_bytes(),
                Scalar::Uint => (x as u32).to_le_bytes(),
            };
            out.write_at(at, &bytes);
        }
    }
}

pub(super) struct InstancedBuiltinNames {
    pub(super) lightmap_st: PropName,
    pub(super) dynamic_lightmap_st: PropName,
    pub(super) lod_fade: PropName,
    pub(super) rendering_layer: PropName,
    pub(super) sh_ar: PropName,
    pub(super) sh_ag: PropName,
    pub(super) sh_ab: PropName,
    pub(super) sh_br: PropName,
    pub(super) sh_bg: PropName,
    pub(super) sh_bb: PropName,
    pub(super) sh_c: PropName,
    pub(super) probes_occlusion: PropName,
}

pub(super) fn instanced_builtin_names() -> &'static InstancedBuiltinNames {
    static NAMES: std::sync::OnceLock<InstancedBuiltinNames> = std::sync::OnceLock::new();
    NAMES.get_or_init(|| InstancedBuiltinNames {
        lightmap_st: PropName::intern("unity_LightmapST"),
        dynamic_lightmap_st: PropName::intern("unity_DynamicLightmapST"),
        lod_fade: PropName::intern("unity_LODFade"),
        rendering_layer: PropName::intern("unity_RenderingLayer"),
        sh_ar: PropName::intern("unity_SHAr"),
        sh_ag: PropName::intern("unity_SHAg"),
        sh_ab: PropName::intern("unity_SHAb"),
        sh_br: PropName::intern("unity_SHBr"),
        sh_bg: PropName::intern("unity_SHBg"),
        sh_bb: PropName::intern("unity_SHBb"),
        sh_c: PropName::intern("unity_SHC"),
        probes_occlusion: PropName::intern("unity_ProbesOcclusion"),
    })
}

pub(super) fn draw_vec4_or(values: &DrawValues, name: PropName, default: [f32; 4]) -> [f32; 4] {
    match values
        .get_value_prop(name)
        .or_else(|| values.globals_index.find(values.globals, name))
    {
        Some(PropertyValue::Vector(v)) => *v,
        Some(PropertyValue::Float(f)) => [*f, *f, *f, *f],
        _ => default,
    }
}

#[allow(clippy::too_many_arguments)]
#[inline]
pub(super) fn write_checked<W: ByteWriter + ?Sized>(out: &mut W, dst: usize, bytes: &[u8]) {
    if dst
        .checked_add(bytes.len())
        .is_some_and(|end| end <= out.byte_len())
    {
        out.write_at(dst, bytes);
    }
}

pub(super) fn write_instanced_batch_to<W: ByteWriter + ?Sized>(
    program: &Compiled,
    plan: &[Source],
    bindings: &ProgramBindings,
    layout: &GpuInstancingLayout,
    batch: &crate::commands::InstancedBatch,
    floats: &[f32],
    values: &DrawValues,
    out: &mut W,
    map: impl Fn(u32) -> Option<usize>,
) {
    use crate::commands::{
        INSTANCED_BATCH_HAS_LIGHTMAP_ST, INSTANCED_BATCH_HAS_LOD_FADE,
        INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA,
    };

    if let Some(off) = layout.base_instance_id_offset
        && let Some(dst) = map(off)
    {
        write_checked(out, dst, &0i32.to_le_bytes());
    }
    if let Some(off) = layout.instance_count_offset
        && let Some(dst) = map(off)
    {
        write_checked(out, dst, &(batch.count as i32).to_le_bytes());
    }
    let count = batch.count as usize;
    let models_end = count.saturating_mul(16);
    if floats.len() < models_end {
        return;
    }
    let has_lm = batch.flags & INSTANCED_BATCH_HAS_LIGHTMAP_ST != 0;
    let has_lod = batch.flags & INSTANCED_BATCH_HAS_LOD_FADE != 0;
    let has_tp = batch.flags & INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA != 0;
    let lm_start = models_end;
    let lod_start = lm_start + if has_lm { count * 4 } else { 0 };
    let tp_start = lod_start + if has_lod { count * 2 } else { 0 };
    let names = instanced_builtin_names();

    const MAX_STACK_INV: usize = 64;
    let cache_inv = count <= MAX_STACK_INV
        && layout
            .fields
            .iter()
            .any(|f| matches!(f.kind, GpuInstancingFieldKind::WorldToObject))
        && layout
            .fields
            .iter()
            .any(|f| matches!(f.kind, GpuInstancingFieldKind::PrevWorldToObject));
    let mut cached_inv = [[0.0f32; 16]; MAX_STACK_INV];
    if cache_inv {
        for (i, slot) in cached_inv.iter_mut().take(count).enumerate() {
            let mut m = [0.0f32; 16];
            m.copy_from_slice(&floats[i * 16..(i + 1) * 16]);
            *slot = inverse(&m);
        }
    }

    for field in &layout.fields {
        let n = count.min(field.count as usize);
        if n == 0 {
            continue;
        }
        let Some(base_dst) = map(field.offset) else {
            continue;
        };
        let stride = field.stride as usize;
        match field.kind {
            GpuInstancingFieldKind::ObjectToWorld | GpuInstancingFieldKind::PrevObjectToWorld => {
                for i in 0..n {
                    let m = &floats[i * 16..(i + 1) * 16];
                    write_checked(out, base_dst + i * stride, bytemuck::cast_slice(m));
                }
            }
            GpuInstancingFieldKind::WorldToObject | GpuInstancingFieldKind::PrevWorldToObject => {
                if cache_inv {
                    for (i, inv) in cached_inv.iter().take(n).enumerate() {
                        write_checked(out, base_dst + i * stride, bytemuck::cast_slice(inv));
                    }
                } else {
                    for i in 0..n {
                        let mut m = [0.0f32; 16];
                        m.copy_from_slice(&floats[i * 16..(i + 1) * 16]);
                        let inv = inverse(&m);
                        write_checked(out, base_dst + i * stride, bytemuck::cast_slice(&inv));
                    }
                }
            }
            GpuInstancingFieldKind::LightmapST => {
                if has_lm && floats.len() >= lm_start + n * 4 {
                    for i in 0..n {
                        let st = &floats[lm_start + i * 4..lm_start + (i + 1) * 4];
                        write_checked(out, base_dst + i * stride, bytemuck::cast_slice(st));
                    }
                } else {
                    let st = draw_vec4_or(values, names.lightmap_st, [1.0, 1.0, 0.0, 0.0]);
                    let bytes = bytemuck::cast_slice(&st);
                    for i in 0..n {
                        write_checked(out, base_dst + i * stride, bytes);
                    }
                }
            }
            GpuInstancingFieldKind::LightmapIndex => {
                let zero = [0.0f32; 4];
                let bytes = bytemuck::cast_slice(&zero);
                for i in 0..n {
                    write_checked(out, base_dst + i * stride, bytes);
                }
            }
            GpuInstancingFieldKind::DynamicLightmapST => {
                let st = draw_vec4_or(values, names.dynamic_lightmap_st, [1.0, 1.0, 0.0, 0.0]);
                let bytes = bytemuck::cast_slice(&st);
                for i in 0..n {
                    write_checked(out, base_dst + i * stride, bytes);
                }
            }
            GpuInstancingFieldKind::LodFade => {
                if has_lod && floats.len() >= lod_start + n * 2 {
                    for i in 0..n {
                        let fade = &floats[lod_start + i * 2..lod_start + (i + 1) * 2];
                        write_checked(out, base_dst + i * stride, bytemuck::cast_slice(fade));
                    }
                } else {
                    let fade = draw_vec4_or(values, names.lod_fade, [1.0, 1.0, 0.0, 0.0]);
                    let bytes = bytemuck::cast_slice(&fade[..2]);
                    for i in 0..n {
                        write_checked(out, base_dst + i * stride, bytes);
                    }
                }
            }
            GpuInstancingFieldKind::RenderingLayer => {
                let rl = match values.get_value_prop(names.rendering_layer) {
                    Some(PropertyValue::Vector(v)) => v[0],
                    Some(PropertyValue::Float(f)) => *f,
                    _ => f32::from_bits(values.default_rendering_layer),
                };
                let bytes = rl.to_le_bytes();
                for i in 0..n {
                    write_checked(out, base_dst + i * stride, &bytes);
                }
            }
            GpuInstancingFieldKind::ShAr
            | GpuInstancingFieldKind::ShAg
            | GpuInstancingFieldKind::ShAb
            | GpuInstancingFieldKind::ShBr
            | GpuInstancingFieldKind::ShBg
            | GpuInstancingFieldKind::ShBb
            | GpuInstancingFieldKind::ShC
            | GpuInstancingFieldKind::ProbesOcclusion => {
                let (prop, def) = match field.kind {
                    GpuInstancingFieldKind::ShAr => (names.sh_ar, [0.0; 4]),
                    GpuInstancingFieldKind::ShAg => (names.sh_ag, [0.0; 4]),
                    GpuInstancingFieldKind::ShAb => (names.sh_ab, [0.0; 4]),
                    GpuInstancingFieldKind::ShBr => (names.sh_br, [0.0; 4]),
                    GpuInstancingFieldKind::ShBg => (names.sh_bg, [0.0; 4]),
                    GpuInstancingFieldKind::ShBb => (names.sh_bb, [0.0; 4]),
                    GpuInstancingFieldKind::ShC => (names.sh_c, [0.0; 4]),
                    GpuInstancingFieldKind::ProbesOcclusion => (names.probes_occlusion, [1.0; 4]),
                    _ => unreachable!(),
                };
                let v = draw_vec4_or(values, prop, def);
                let bytes = bytemuck::cast_slice(&v);
                for i in 0..n {
                    write_checked(out, base_dst + i * stride, bytes);
                }
            }
            GpuInstancingFieldKind::TerrainPatchInstanceData => {
                if has_tp && floats.len() >= tp_start + n * 4 {
                    for i in 0..n {
                        let tp = &floats[tp_start + i * 4..tp_start + (i + 1) * 4];
                        write_checked(out, base_dst + i * stride, bytemuck::cast_slice(tp));
                    }
                }
            }
            GpuInstancingFieldKind::CustomProp(u_idx) => {
                let u = &program.uniforms[u_idx];
                let u_name = bindings.uniform_names[u_idx];
                let tex_base = bindings.uniform_tex_base[u_idx];
                if let Some(val) = value(
                    u_name,
                    tex_base,
                    plan[u_idx],
                    values,
                    &bindings.texture_names,
                ) {
                    for i in 0..n {
                        write_value_at(u, base_dst + i * stride, &val, out);
                    }
                }
            }
        }
    }
}

/// Byte size of one uniform binding's `DRAW_SLOT`-aligned allocation in `CompiledPrograms::data`.
#[inline]
pub(super) fn binding_alloc_size(size: u32) -> usize {
    ((size.max(16) as u64).div_ceil(DRAW_SLOT) * DRAW_SLOT) as usize
}

/// A program's uniform block as a material fills it (see [`CompiledPrograms::material_block`]).
pub(super) fn material_block(
    program: &Compiled,
    plan: &[Source],
    layout: &ProgramBindings,
    material: &Material,
    lab: &ShaderLab,
    linear: bool,
) -> MaterialBlock {
    let n_bindings = layout.bindings.len();
    let mut binding_bytes: Vec<Vec<u8>> = vec![Vec::new(); n_bindings];
    let mut binding_shared_dynamic: Vec<Vec<DynamicUniform>> =
        (0..n_bindings).map(|_| Vec::new()).collect();
    let mut binding_per_draw_dynamic: Vec<Vec<DynamicUniform>> =
        (0..n_bindings).map(|_| Vec::new()).collect();
    let mut is_dynamic = vec![false; program.uniforms.len()];
    for (i, (u, source)) in program.uniforms.iter().zip(plan).enumerate() {
        if u.unread || u.count != 1 || u.stride > 0 {
            continue;
        }
        let k = layout.uniform_binding[i] as usize;
        let local = layout.uniform_local_offset[i];
        match static_value(&u.name, *source, material, lab, linear) {
            Some(value) => {
                if let Some(bytes) = binding_bytes.get_mut(k) {
                    if bytes.is_empty() {
                        // Pre-pad to `DRAW_SLOT` so draw-time packing copies with one
                        // `extend_from_slice` instead of zero-filling then overwriting.
                        bytes.resize(binding_alloc_size(layout.bindings[k].size), 0);
                    }
                    let size = layout.bindings[k].size as usize;
                    write_value_at(u, local as usize, &value, &mut bytes[..size]);
                }
            }
            None => {
                is_dynamic[i] = true;
                // Without a value of the material's (`static_value` found none), what `value`
                // goes on to.
                let shared = match *source {
                    Source::Builtin {
                        which: Builtin::GizmoColor,
                        ..
                    } => Shared::Draw,
                    Source::Builtin { which, .. } => Shared::Builtin(which),
                    Source::Named => {
                        if may_derive(&u.name) {
                            Shared::Global
                        } else {
                            Shared::GlobalOnly
                        }
                    }
                };
                let is_per_draw = match shared {
                    Shared::Draw => true,
                    Shared::Builtin(which) => which.varies_without_override(),
                    Shared::Global | Shared::GlobalOnly => {
                        u.name == SPRITE_COLOR || program.instanced_properties.contains(&u.name)
                    }
                };
                let target_list = if is_per_draw {
                    binding_per_draw_dynamic.get_mut(k)
                } else {
                    binding_shared_dynamic.get_mut(k)
                };
                if let Some(list) = target_list {
                    list.push(DynamicUniform {
                        index: i as u32,
                        local_offset: local,
                        shared,
                        global_slot: GlobalSlot::default(),
                    });
                }
            }
        }
    }
    let mut binding_material_dependent = Vec::with_capacity(n_bindings);
    let mut binding_globals_dependent = Vec::with_capacity(n_bindings);
    for (k, bp) in layout.bindings.iter().enumerate() {
        let has_static = !binding_bytes[k].is_empty();
        let has_material_array = bp.arrays.iter().any(|&i| {
            matches!(
                material.get(&program.uniforms[i as usize].name),
                Some(PropertyValue::Array { .. })
            )
        });
        let has_material_tex = bp
            .tex_derived_bases
            .iter()
            .any(|tex| lab.property(tex).is_some() || material.get(tex).is_some());
        binding_material_dependent.push(has_static || has_material_array || has_material_tex);
        let reads_globals = !bp.arrays.is_empty()
            || binding_shared_dynamic[k]
                .iter()
                .chain(binding_per_draw_dynamic[k].iter())
                .any(|d| matches!(d.shared, Shared::Global | Shared::GlobalOnly | Shared::Draw));
        binding_globals_dependent.push(reads_globals);
    }
    MaterialBlock {
        id: NEXT_MATERIAL_BLOCK_ID.fetch_add(1, std::sync::atomic::Ordering::Relaxed),
        binding_bytes,
        binding_shared_dynamic,
        binding_per_draw_dynamic,
        is_dynamic,
        binding_material_dependent,
        binding_globals_dependent,
    }
}

/// Evaluates and writes one list of [`DynamicUniform`] entries into `out` using `values`.
/// When `strip_overrides` is true and `values.overrides` is non-empty, only the rare
/// `Shared::Global` derived fallback and `Shared::Draw` paths clear `overrides` lazily, avoiding
/// copying the 560-byte `DrawValues` struct on every draw.
#[allow(clippy::too_many_arguments)]
pub(super) fn write_dynamic_list<W: ByteWriter + ?Sized>(
    program: &Compiled,
    plan: &[Source],
    layout: &ProgramBindings,
    dynamics: &[DynamicUniform],
    values: &DrawValues,
    strip_overrides: bool,
    cam: &CachedCamera,
    out: &mut W,
) {
    let needs_strip = strip_overrides && !values.overrides.is_empty();
    for entry in dynamics {
        let i = entry.index as usize;
        let u = &program.uniforms[i];
        let u_name = layout.uniform_names[i];
        let tex_base = layout.uniform_tex_base[i];
        let local = entry.local_offset as usize;
        let val = match entry.shared {
            Shared::Builtin(which) => builtin_value(
                which,
                u_name,
                tex_base,
                values,
                &layout.texture_names,
                Some(cam),
            ),
            Shared::Global => global_value(entry.global_slot.find(
                values.globals,
                values.globals_index,
                u_name,
            ))
            .or_else(|| {
                if needs_strip {
                    let shared = DrawValues {
                        overrides: &[],
                        ..*values
                    };
                    derived_value(u_name.as_str(), tex_base, &shared, &layout.texture_names)
                } else {
                    derived_value(u_name.as_str(), tex_base, values, &layout.texture_names)
                }
            }),
            Shared::GlobalOnly => global_value(entry.global_slot.find(
                values.globals,
                values.globals_index,
                u_name,
            )),
            Shared::Draw => {
                if needs_strip {
                    let shared = DrawValues {
                        overrides: &[],
                        ..*values
                    };
                    write_uniform_at(
                        program,
                        plan,
                        u_name,
                        tex_base,
                        &layout.texture_names,
                        i,
                        local,
                        &shared,
                        out,
                    );
                } else {
                    write_uniform_at(
                        program,
                        plan,
                        u_name,
                        tex_base,
                        &layout.texture_names,
                        i,
                        local,
                        values,
                        out,
                    );
                }
                continue;
            }
        };
        if let Some(val) = val {
            write_value_at(u, local, &val, out);
        }
    }
}

/// Copies any bound constant buffers belonging to binding `bp` into `out`.
pub(super) fn write_binding_blocks<W: ByteWriter + ?Sized>(
    program: &Compiled,
    block_names: &[PropName],
    bp: &BindingPlan,
    values: &DrawValues,
    out: &mut W,
) {
    let out_len = out.byte_len();
    for &bi in &bp.blocks {
        let b = &program.blocks[bi as usize];
        let Some(cb) = (values.constant_buffer)(block_names[bi as usize]) else {
            continue;
        };
        let start = b.offset.saturating_sub(bp.offset) as usize;
        let end = (start + b.size as usize).min(out_len);
        if end > start {
            let n = (end - start).min(cb.bytes.len());
            out.write_at(start, &cb.bytes[..n]);
        }
    }
}

/// Computes the [`SharedBindingKey`] (and `cbuffers_hash`) for binding `k` of `program_id`.
#[allow(clippy::too_many_arguments)]
pub(super) fn binding_cache_key(
    program_id: u32,
    block_names: &[PropName],
    k: usize,
    bp: &BindingPlan,
    block: &MaterialBlock,
    values: &DrawValues,
    cam: &CachedCamera,
    has_constant_buffers: bool,
) -> (SharedBindingKey, u64) {
    use std::hash::{Hash, Hasher};
    let mut cbuffers_hash = 0u64;
    if has_constant_buffers && !bp.blocks.is_empty() {
        let mut hasher: Option<rustc_hash::FxHasher> = None;
        for &bi in &bp.blocks {
            if let Some(cb) = (values.constant_buffer)(block_names[bi as usize]) {
                let h = hasher.get_or_insert_with(Default::default);
                bi.hash(h);
                cb.handle.hash(h);
                cb.revision.hash(h);
                cb.offset.hash(h);
                cb.bytes.len().hash(h);
            }
        }
        if let Some(h) = hasher {
            cbuffers_hash = h.finish() | 1;
        }
    }
    let key = SharedBindingKey {
        program_id,
        binding: k as u8,
        camera_id: if bp.has_camera_builtin { cam.id } else { 0 },
        globals_revision: if block.binding_globals_dependent[k] {
            values.globals_revision
        } else {
            0
        },
        textures_generation: if bp.has_texel_size {
            values.textures_generation
        } else {
            0
        },
        main_texture_handle: if bp.has_main_tex_derived {
            values.main_texture_handle
        } else {
            0
        },
        material_key: if block.binding_material_dependent[k] {
            block.id
        } else {
            0
        },
        cbuffers_hash,
    };
    (key, cbuffers_hash)
}

/// Allocates and fills one draw's uniform bindings in `caches.data`.
/// - Standalone bound constant buffers are shared across all programs by `(handle, revision, size)`.
/// - Non-per-draw bindings without draw overrides are shared by [`SharedBindingKey`] (including
///   for instanced replay draws, since neither instanced properties nor draw overrides touch them).
/// - Non-per-draw bindings with simple scalar/vector/matrix draw overrides are deduplicated
///   collision-free by `(SharedBindingKey, exact override words)` so identical property blocks
///   (e.g. shared wind parameters across foliage draws) reuse one GPU uniform slab.
/// - Per-draw and uncached bindings copy a pass-wide base template (static bytes + material/global
///   arrays + shared dynamics + bound constant buffers) in one `memcpy` and write only truly
///   per-draw uniforms and draw overrides.
#[cfg(test)]
#[allow(clippy::too_many_arguments)]
pub(super) fn push_program_uniforms(
    program_id: u32,
    program: &Compiled,
    plan: &[Source],
    layout: &ProgramBindings,
    block: Option<&MaterialBlock>,
    values: &DrawValues,
    cam: &CachedCamera,
    caches: &mut UniformCaches,
) -> DrawOffsets {
    let allow_identity = !program.keywords.iter().any(|k| k == "INSTANCING_ON");
    let dots = crate::dots::DotsLayout::of(program);
    push_program_uniforms_with_hints(
        program_id,
        program,
        plan,
        layout,
        &dots,
        block,
        values,
        cam,
        true,
        allow_identity,
        None,
        None,
        caches,
    )
    .0
}

#[inline]
pub(super) fn is_identity_matrix(m: &[f32; 16]) -> bool {
    const ID: [u32; 16] = [
        1.0f32.to_bits(),
        0,
        0,
        0,
        0,
        1.0f32.to_bits(),
        0,
        0,
        0,
        0,
        1.0f32.to_bits(),
        0,
        0,
        0,
        0,
        1.0f32.to_bits(),
    ];
    let mut i = 0;
    while i < 16 {
        if m[i].to_bits() != ID[i] {
            return false;
        }
        i += 1;
    }
    true
}

#[inline]
pub(super) fn is_white_color(c: &[f32; 4]) -> bool {
    const ONE: u32 = 1.0f32.to_bits();
    c[0].to_bits() == ONE && c[1].to_bits() == ONE && c[2].to_bits() == ONE && c[3].to_bits() == ONE
}

#[allow(clippy::too_many_arguments)]
pub(super) fn push_program_uniforms_with_hints(
    program_id: u32,
    program: &Compiled,
    plan: &[Source],
    layout: &ProgramBindings,
    dots: &crate::dots::DotsLayout,
    block: Option<&MaterialBlock>,
    values: &DrawValues,
    cam: &CachedCamera,
    has_constant_buffers: bool,
    allow_identity_cache: bool,
    dots_hint: Option<DotsPushHint>,
    props_range: Option<(u32, u32)>,
    caches: &mut UniformCaches,
) -> (DrawOffsets, bool) {
    use std::hash::{Hash, Hasher};

    let mut offsets = [0u32; MAX_UNIFORM_BINDINGS];
    let mut sink = UniformSink::new(
        caches.mapped_active.as_mut(),
        &mut caches.draw_scratch,
        &mut caches.data,
        caches.fallback_dst_offset,
    );
    if layout.bindings.is_empty() {
        let slot = *caches
            .empty_slot
            .get_or_insert_with(|| sink.append_zeroes(DRAW_SLOT as usize));
        offsets[0] = slot;
        return (DrawOffsets { offsets, count: 0 }, false);
    }

    let effective_props_range = props_range.or_else(|| dots_hint.and_then(|h| h.props_range));

    // Resolve all taken draw overrides against `layout.override_targets` in one pass using integer
    // `PropName` IDs so later stages avoid re-hashing every override name. When consecutive draws
    // alias the same immutable submission `draw.properties` slice (e.g. `DRAW_FLAG_REUSE_PROPERTIES`
    // or DOTS batches), reuse the previous scan and `override_scratch` in O(1).
    let mut override_mask = 0u8;
    let mut array_override_mask = 0u8;
    let plain_instance =
        values.instance.is_none() && !values.instance_empty && values.element.is_none();
    let mut simple_overrides = plain_instance;
    let mut any_non_tex_derived = false;
    if block.is_some() && !values.overrides.is_empty() {
        let scan_key = if values.hidden.is_none() && plain_instance {
            effective_props_range.map(|(p_start, p_len)| (program_id, p_start, p_len))
        } else {
            None
        };
        if let Some((sk_prog, sk_start, sk_len)) = scan_key
            && let Some((lp, ls, ll, om, aom, so, ntd)) = caches.last_override_scan
            && lp == sk_prog
            && ls == sk_start
            && ll == sk_len
        {
            override_mask = om;
            array_override_mask = aom;
            simple_overrides = so;
            any_non_tex_derived = ntd;
        } else {
            caches.override_scratch.clear();
            caches.last_override_scan = None;
            let hidden = values.hidden;
            for (idx, (property, value)) in values.overrides.iter().enumerate() {
                if hidden == Some(*property) {
                    continue;
                }
                let bidx = (property.id() as usize) & 511;
                if (layout.override_bits[bidx >> 6] >> (bidx & 63)) & 1 == 0 {
                    continue;
                }
                if let Some(target) = layout.find_override(*property) {
                    override_mask |= target.binding_mask;
                    array_override_mask |= target.array_binding_mask;
                    if !matches!(
                        value,
                        PropertyValue::Float(_)
                            | PropertyValue::Int(_)
                            | PropertyValue::Vector(_)
                            | PropertyValue::Matrix(_)
                    ) {
                        simple_overrides = false;
                    }
                    if target.is_tex_derived_base()
                        && !matches!(value, PropertyValue::Texture { .. })
                    {
                        any_non_tex_derived = true;
                    }
                    caches.override_scratch.push((idx as u32, target));
                }
            }
            if let Some((sk_prog, sk_start, sk_len)) = scan_key {
                caches.last_override_scan = Some((
                    sk_prog,
                    sk_start,
                    sk_len,
                    override_mask,
                    array_override_mask,
                    simple_overrides,
                    any_non_tex_derived,
                ));
            }
        }
    } else if !caches.override_scratch.is_empty() || caches.last_override_scan.is_some() {
        caches.override_scratch.clear();
        caches.last_override_scan = None;
    }

    let can_cache_draw = block.is_some() && values.element.is_none();
    let is_identity_plain = allow_identity_cache
        && can_cache_draw
        && values.instance.is_none()
        && !values.instance_empty
        && !values.gizmo_draw
        && values.hidden.is_none()
        && values.default_rendering_layer == 1
        && is_identity_matrix(&values.model)
        && is_white_color(&values.color)
        && is_white_color(&values.sprite_color);

    let can_cache_all_dots_metadata = layout.all_dots_metadata_cacheable
        && dots_hint.and_then(|h| h.props_range).is_some()
        && (layout.all_dots_metadata_standalone
            || (is_identity_plain && (override_mask & layout.dots_metadata_mask) == 0));

    let mut shared_mask = 0u8;
    let mut templated_mask = 0u8;
    let mut cb_present_mask = 0u8;
    let mut dots_metadata_handled_mask = 0u8;
    let mut pending_cache: [std::mem::MaybeUninit<(SharedBindingKey, u32)>; MAX_UNIFORM_BINDINGS] =
        [const { std::mem::MaybeUninit::uninit() }; MAX_UNIFORM_BINDINGS];
    let mut pending_count = 0usize;
    let mut pending_identity_cache: [std::mem::MaybeUninit<(SharedBindingKey, u32)>;
        MAX_UNIFORM_BINDINGS] = [const { std::mem::MaybeUninit::uninit() }; MAX_UNIFORM_BINDINGS];
    let mut pending_identity_count = 0usize;
    let mut pending_dots_identity_cache: [std::mem::MaybeUninit<(SharedBindingKey, u32, u32, u32)>;
        MAX_UNIFORM_BINDINGS] = [const { std::mem::MaybeUninit::uninit() }; MAX_UNIFORM_BINDINGS];
    let mut pending_dots_identity_count = 0usize;
    let mut pending_override_cache: [std::mem::MaybeUninit<(
        u64,
        SharedBindingKey,
        u32,
        u32,
        u32,
        Option<(u32, u32)>,
    )>; MAX_UNIFORM_BINDINGS] = [const { std::mem::MaybeUninit::uninit() }; MAX_UNIFORM_BINDINGS];
    let mut pending_override_count = 0usize;

    for (k, bp) in layout.bindings.iter().enumerate() {
        let bit = if k < MAX_UNIFORM_BINDINGS {
            1u8 << k
        } else {
            0
        };
        let alloc = binding_alloc_size(bp.size);

        // Fast path 0a: standalone DOTS visibility array — allocate only the active prefix
        // (`max(4, visible.len()) * 16` rounded to `DRAW_SLOT`) instead of zero-copying all 16 KB.
        // The GPU uniform buffer reserves `max_tail_pad` bytes at the end so every binding's
        // `dynamic_offset + bp.size <= buffer.size()` remains valid.
        if bp.is_standalone_dots_visibility
            && let Some(hint) = dots_hint
        {
            let used_bytes = hint.vis_elements.saturating_mul(16).min(bp.size as usize);
            let compact_alloc = binding_alloc_size(used_bytes as u32).min(alloc);
            offsets[k] = sink.append_zeroes(compact_alloc);
            shared_mask |= bit;
            caches.max_tail_pad = caches.max_tail_pad.max((alloc - compact_alloc) as u64);
            continue;
        }

        // Fast path 0b: standalone DOTS metadata cbuffer — deduplicate per `(program, binding,
        // draw.properties range)` across draws sharing immutable batch properties.
        if bp.is_standalone_dots_metadata
            && can_cache_all_dots_metadata
            && let Some(hint) = dots_hint
            && let Some((p_start, p_len)) = hint.props_range
        {
            let mkey = (program_id, k as u8, p_start, p_len);
            if let Some((last_k, cached_at)) = caches.last_dots_metadata
                && last_k == mkey
            {
                offsets[k] = cached_at;
                shared_mask |= bit;
                dots_metadata_handled_mask |= bit;
                continue;
            }
            if let Some(&cached_at) = caches.shared_dots_metadata.get(&mkey) {
                caches.last_dots_metadata = Some((mkey, cached_at));
                offsets[k] = cached_at;
                shared_mask |= bit;
                dots_metadata_handled_mask |= bit;
                continue;
            }
            let at = sink.append_zeroes(alloc);
            {
                let out = sink.binding_mut(at, bp.size as usize);
                dots.write_metadata_in_binding(bp.offset, bp.size, values.overrides, out);
            }
            caches.shared_dots_metadata.insert(mkey, at);
            caches.last_dots_metadata = Some((mkey, at));
            offsets[k] = at;
            shared_mask |= bit;
            dots_metadata_handled_mask |= bit;
            continue;
        }

        // Fast path 1: standalone bound constant buffer (shared across programs by buffer revision).
        if has_constant_buffers
            && (override_mask & bit) == 0
            && let Some(block_name) = bp.standalone_block
            && let Some(cb) = (values.constant_buffer)(block_name)
            && cb.bytes.len() >= bp.size as usize
        {
            shared_mask |= bit;
            let key = (cb.handle, cb.revision, cb.offset, bp.size);
            offsets[k] = *caches.shared_constants.entry(key).or_insert_with(|| {
                let n = bp.size as usize;
                sink.append_slice_padded(&cb.bytes[..n], alloc)
            });
            continue;
        }

        if let Some(block) = block
            && can_cache_draw
        {
            let (key, cbuffers_hash) = binding_cache_key(
                program_id,
                &layout.block_names,
                k,
                bp,
                block,
                values,
                cam,
                has_constant_buffers,
            );
            if cbuffers_hash != 0 {
                cb_present_mask |= bit;
            }

            // Fast path 2: general non-per-draw binding cache (pass-wide globals, light/probe
            // arrays). Also applies to instanced replay draws since `!bp.has_per_draw_builtin`
            // and `(override_mask & bit) == 0` guarantee no instanced/override uniform lies here.
            if !bp.has_per_draw_builtin && (override_mask & bit) == 0 {
                if k < MAX_UNIFORM_BINDINGS
                    && let Some((last_key, cached_at)) = caches.last_shared_binding[k]
                    && last_key == key
                {
                    offsets[k] = cached_at;
                    shared_mask |= bit;
                    continue;
                }
                if let Some(&cached_at) = caches.shared_bindings.get(&key) {
                    if k < MAX_UNIFORM_BINDINGS {
                        caches.last_shared_binding[k] = Some((key, cached_at));
                    }
                    offsets[k] = cached_at;
                    shared_mask |= bit;
                    continue;
                }
                let at = if let Some(src) = block.binding_bytes.get(k)
                    && !src.is_empty()
                {
                    debug_assert_eq!(src.len(), alloc);
                    sink.append_slice(src)
                } else {
                    sink.append_zeroes(alloc)
                };
                offsets[k] = at;
                if pending_count < MAX_UNIFORM_BINDINGS {
                    pending_cache[pending_count].write((key, at));
                    pending_count += 1;
                }
                continue;
            }

            // Fast path 2b: identity-model per-draw binding dedup (rootless static batches and
            // DOTS draws sharing identical camera, globals, material, and DOTS metadata range).
            let mut identity_cache_key: Option<SharedBindingKey> = None;
            let mut dots_identity_cache_key: Option<(SharedBindingKey, u32, u32)> = None;
            if bp.has_per_draw_builtin
                && !bp.has_per_draw_dots
                && (override_mask & bit) == 0
                && is_identity_plain
            {
                let id_key = SharedBindingKey {
                    camera_id: cam.id,
                    ..key
                };
                if !bp.has_dots_metadata {
                    if k < MAX_UNIFORM_BINDINGS
                        && let Some((last_key, cached_at)) = caches.last_identity_binding[k]
                        && last_key == id_key
                    {
                        offsets[k] = cached_at;
                        shared_mask |= bit;
                        continue;
                    }
                    if let Some(&cached_at) = caches.shared_identity_bindings.get(&id_key) {
                        if k < MAX_UNIFORM_BINDINGS {
                            caches.last_identity_binding[k] = Some((id_key, cached_at));
                        }
                        offsets[k] = cached_at;
                        shared_mask |= bit;
                        continue;
                    }
                    identity_cache_key = Some(id_key);
                } else if can_cache_all_dots_metadata
                    && let Some((p_start, p_len)) = dots_hint.and_then(|h| h.props_range)
                {
                    let dkey = (id_key, p_start, p_len);
                    if k < MAX_UNIFORM_BINDINGS
                        && let Some((last_key, cached_at)) = caches.last_dots_identity_binding[k]
                        && last_key == dkey
                    {
                        offsets[k] = cached_at;
                        shared_mask |= bit;
                        dots_metadata_handled_mask |= bit;
                        continue;
                    }
                    if let Some(&cached_at) = caches.shared_dots_identity_bindings.get(&dkey) {
                        if k < MAX_UNIFORM_BINDINGS {
                            caches.last_dots_identity_binding[k] = Some((dkey, cached_at));
                        }
                        offsets[k] = cached_at;
                        shared_mask |= bit;
                        dots_metadata_handled_mask |= bit;
                        continue;
                    }
                    dots_identity_cache_key = Some(dkey);
                }
            }

            // Fast path 3: collision-free override-keyed dedup for non-per-draw bindings with
            // simple scalar/vector/matrix draw overrides (e.g. shared wind parameters).
            let mut override_cache_entry: Option<(u64, u32, u32, Option<(u32, u32)>)> = None;
            if !bp.has_per_draw_builtin
                && (override_mask & bit) != 0
                && simple_overrides
                && !any_non_tex_derived
            {
                let ov_props = if values.hidden.is_none() {
                    effective_props_range
                } else {
                    None
                };
                if k < MAX_UNIFORM_BINDINGS
                    && let Some((p_start, p_len)) = ov_props
                    && let Some((lk, ls, ll, cached_at)) = caches.last_override_props[k]
                    && lk == key
                    && ls == p_start
                    && ll == p_len
                {
                    offsets[k] = cached_at;
                    shared_mask |= bit;
                    continue;
                }
                caches.override_sig_scratch.clear();
                let mut valid = true;
                for &(idx, target) in caches.override_scratch.iter() {
                    if (target.binding_mask & bit) == 0 {
                        continue;
                    }
                    if target.direct_uniform == u32::MAX {
                        valid = false;
                        break;
                    }
                    caches.override_sig_scratch.push(target.direct_uniform);
                    match &values.overrides[idx as usize].1 {
                        PropertyValue::Float(f) => {
                            caches.override_sig_scratch.push(1);
                            caches.override_sig_scratch.push(f.to_bits());
                        }
                        PropertyValue::Int(v) => {
                            caches.override_sig_scratch.push(2);
                            caches.override_sig_scratch.push(*v as u32);
                        }
                        PropertyValue::Vector(v) => {
                            caches.override_sig_scratch.push(3);
                            for x in v {
                                caches.override_sig_scratch.push(x.to_bits());
                            }
                        }
                        PropertyValue::Matrix(m) => {
                            caches.override_sig_scratch.push(4);
                            for x in m {
                                caches.override_sig_scratch.push(x.to_bits());
                            }
                        }
                        _ => {
                            valid = false;
                            break;
                        }
                    }
                }
                if valid && !caches.override_sig_scratch.is_empty() {
                    let mut hasher = rustc_hash::FxHasher::default();
                    key.hash(&mut hasher);
                    caches.override_sig_scratch.as_slice().hash(&mut hasher);
                    let sig_hash = hasher.finish();
                    if let Some(&(_, _, _, cached_at)) =
                        caches
                            .shared_override_bindings
                            .find(sig_hash, |&(k2, start, len, _)| {
                                k2 == key
                                    && caches.override_key_arena
                                        [start as usize..(start + len) as usize]
                                        == *caches.override_sig_scratch.as_slice()
                            })
                    {
                        if k < MAX_UNIFORM_BINDINGS
                            && let Some((p_start, p_len)) = ov_props
                        {
                            caches.last_override_props[k] = Some((key, p_start, p_len, cached_at));
                        }
                        offsets[k] = cached_at;
                        shared_mask |= bit;
                        continue;
                    }
                    let arena_start = caches.override_key_arena.len() as u32;
                    let arena_len = caches.override_sig_scratch.len() as u32;
                    caches
                        .override_key_arena
                        .extend_from_slice(&caches.override_sig_scratch);
                    override_cache_entry = Some((sig_hash, arena_start, arena_len, ov_props));
                }
            }

            // Fast path 4: pass-wide base template for per-draw or override-miss bindings.
            // Material bytes + material/global arrays + shared dynamic uniforms + bound constant
            // buffers are packed once per pass into `template_data`, then copied in one `memcpy`.
            // Skip templating when a draw overrides an array uniform in this binding so shorter
            // array overrides or non-Array overrides never inherit stale tail elements from the
            // baked material/global array template.
            let has_array_override = (array_override_mask & bit) != 0;
            if !has_array_override {
                let (tpl_start, tpl_len) = if k < MAX_UNIFORM_BINDINGS
                    && let Some((last_key, s, l)) = caches.last_binding_template[k]
                    && last_key == key
                {
                    (s, l)
                } else {
                    let entry = *caches.binding_templates.entry(key).or_insert_with(|| {
                        let start = caches.template_data.len();
                        if let Some(src) = block.binding_bytes.get(k)
                            && !src.is_empty()
                        {
                            debug_assert_eq!(src.len(), alloc);
                            caches.template_data.extend_from_slice(src);
                        } else {
                            caches.template_data.resize(start + alloc, 0);
                        }
                        let out = &mut caches.template_data[start..start + bp.size as usize];
                        for &i in &bp.arrays {
                            let u = &program.uniforms[i as usize];
                            let u_name = layout.uniform_names[i as usize];
                            let val = match values.material.get_array_prop(u_name) {
                                Some(v @ PropertyValue::Array { .. }) => Some(v),
                                _ => values
                                    .globals_index
                                    .find(values.globals, u_name)
                                    .filter(|v| matches!(v, PropertyValue::Array { .. })),
                            };
                            if let Some(PropertyValue::Array { components, data }) = val {
                                write_array_at(
                                    u,
                                    layout.uniform_local_offset[i as usize] as usize,
                                    *components,
                                    data,
                                    out,
                                );
                            }
                        }
                        if let Some(dynamics) = block.binding_shared_dynamic.get(k)
                            && !dynamics.is_empty()
                        {
                            write_dynamic_list(
                                program, plan, layout, dynamics, values, true, cam, out,
                            );
                        }
                        if cbuffers_hash != 0 {
                            write_binding_blocks(program, &layout.block_names, bp, values, out);
                        }
                        (start as u32, alloc as u32)
                    });
                    if k < MAX_UNIFORM_BINDINGS {
                        caches.last_binding_template[k] = Some((key, entry.0, entry.1));
                    }
                    entry
                };
                let at = sink.append_slice(
                    &caches.template_data[tpl_start as usize..(tpl_start + tpl_len) as usize],
                );
                offsets[k] = at;
                templated_mask |= bit;
                if let Some(id_key) = identity_cache_key
                    && pending_identity_count < MAX_UNIFORM_BINDINGS
                {
                    pending_identity_cache[pending_identity_count].write((id_key, at));
                    pending_identity_count += 1;
                }
                if let Some((id_key, p_start, p_len)) = dots_identity_cache_key
                    && pending_dots_identity_count < MAX_UNIFORM_BINDINGS
                {
                    pending_dots_identity_cache[pending_dots_identity_count]
                        .write((id_key, p_start, p_len, at));
                    pending_dots_identity_count += 1;
                }
                if let Some((sig_hash, arena_start, arena_len, ov_props)) = override_cache_entry
                    && pending_override_count < MAX_UNIFORM_BINDINGS
                {
                    pending_override_cache[pending_override_count].write((
                        sig_hash,
                        key,
                        arena_start,
                        arena_len,
                        at,
                        ov_props,
                    ));
                    pending_override_count += 1;
                }
                continue;
            }
        }

        let at = if let Some(block) = block
            && let Some(src) = block.binding_bytes.get(k)
            && !src.is_empty()
        {
            debug_assert_eq!(src.len(), alloc);
            sink.append_slice(src)
        } else {
            sink.append_zeroes(alloc)
        };
        offsets[k] = at;
    }

    // Arrays in non-shared, non-templated bindings (templated bindings have no draw array
    // overrides and already contain material/global arrays).
    for (k, bp) in layout.bindings.iter().enumerate() {
        let bit = if k < MAX_UNIFORM_BINDINGS {
            1u8 << k
        } else {
            0
        };
        if (shared_mask | templated_mask) & bit != 0 || bp.arrays.is_empty() {
            continue;
        }
        let out = sink.binding_mut(offsets[k], bp.size as usize);
        for &i in &bp.arrays {
            let u = &program.uniforms[i as usize];
            let u_name = layout.uniform_names[i as usize];
            let value = match values.get_array_prop(u_name) {
                Some(value @ PropertyValue::Array { .. }) => Some(value),
                _ => values
                    .globals_index
                    .find(values.globals, u_name)
                    .filter(|value| matches!(value, PropertyValue::Array { .. })),
            };
            if let Some(PropertyValue::Array { components, data }) = value {
                write_array_at(
                    u,
                    layout.uniform_local_offset[i as usize] as usize,
                    *components,
                    data,
                    out,
                );
            }
        }
    }

    match block {
        Some(block) => {
            // Dynamic uniforms for non-shared bindings: templated bindings already hold
            // `binding_shared_dynamic`, so only `binding_per_draw_dynamic` runs per draw.
            let mut templated_cb_dirty = 0u8;
            for k in 0..layout.bindings.len() {
                let bit = if k < MAX_UNIFORM_BINDINGS {
                    1u8 << k
                } else {
                    0
                };
                if shared_mask & bit != 0 {
                    continue;
                }
                let out = sink.binding_mut(offsets[k], layout.bindings[k].size as usize);
                if templated_mask & bit == 0 {
                    let shared_dyn = &block.binding_shared_dynamic[k];
                    if !shared_dyn.is_empty() {
                        write_dynamic_list(
                            program, plan, layout, shared_dyn, values, true, cam, out,
                        );
                    }
                }
                let per_draw_dyn = &block.binding_per_draw_dynamic[k];
                if !per_draw_dyn.is_empty() {
                    write_dynamic_list(program, plan, layout, per_draw_dyn, values, true, cam, out);
                    if templated_mask & bit != 0 && cb_present_mask & bit != 0 {
                        templated_cb_dirty |= bit;
                    }
                }
            }
            // The draw's own properties over the material's, written when a full fill writes them:
            // the `_ST` / `_TexelSize` the draw fills of an override that is no texture (they
            // derive from the texture property's name) before the bound constant buffers; each
            // uniform of an override's name, and the `_ST` / `_TexelSize` of a texture override,
            // after them.
            let redo_derived = |sink: &mut UniformSink<'_>, i: u32, texture: bool| -> u8 {
                if i != u32::MAX && (texture || block.is_dynamic[i as usize]) {
                    let k = layout.uniform_binding[i as usize] as usize;
                    let bit = if k < MAX_UNIFORM_BINDINGS {
                        1u8 << k
                    } else {
                        0
                    };
                    if shared_mask & bit == 0 {
                        let local = layout.uniform_local_offset[i as usize] as usize;
                        let out = sink.binding_mut(offsets[k], layout.bindings[k].size as usize);
                        write_uniform_at(
                            program,
                            plan,
                            layout.uniform_names[i as usize],
                            layout.uniform_tex_base[i as usize],
                            &layout.texture_names,
                            i as usize,
                            local,
                            values,
                            out,
                        );
                        return bit;
                    }
                }
                0
            };
            if any_non_tex_derived {
                for &(idx, target) in caches.override_scratch.iter() {
                    if target.is_tex_derived_base()
                        && !matches!(
                            values.overrides[idx as usize].1,
                            PropertyValue::Texture { .. }
                        )
                    {
                        templated_cb_dirty |= redo_derived(&mut sink, target.tex_st_uniform, false);
                        templated_cb_dirty |=
                            redo_derived(&mut sink, target.tex_size_uniform, false);
                    }
                }
            }
            if has_constant_buffers {
                for (k, bp) in layout.bindings.iter().enumerate() {
                    let bit = if k < MAX_UNIFORM_BINDINGS {
                        1u8 << k
                    } else {
                        0
                    };
                    if shared_mask & bit != 0 {
                        continue;
                    }
                    // Templated bindings already copied their bound constant buffers unless a
                    // per-draw dynamic uniform, array override, or non-tex derived suffix ran after.
                    if templated_mask & bit != 0
                        && (cb_present_mask & bit == 0 || templated_cb_dirty & bit == 0)
                    {
                        continue;
                    }
                    let out = sink.binding_mut(offsets[k], bp.size as usize);
                    write_binding_blocks(program, &layout.block_names, bp, values, out);
                }
            }
            if !caches.override_scratch.is_empty() {
                if simple_overrides {
                    // Every matching taken override is a plain scalar/vector/matrix and this draw
                    // is not instanced: forward writes overwrite earlier duplicates identically to
                    // `override_of` without O(N^2) reverse scans or duplicate hash lookups.
                    for &(idx, target) in caches.override_scratch.iter() {
                        if target.direct_uniform == u32::MAX {
                            continue;
                        }
                        let i = target.direct_uniform as usize;
                        let k = layout.uniform_binding[i] as usize;
                        if shared_mask & (1 << k) != 0 {
                            continue;
                        }
                        let u = &program.uniforms[i];
                        let local = layout.uniform_local_offset[i] as usize;
                        let out = sink.binding_mut(offsets[k], layout.bindings[k].size as usize);
                        let value = &values.overrides[idx as usize].1;
                        let direct = match (plan[i], value) {
                            (Source::Named, PropertyValue::Float(f)) => {
                                Some(Value::Vector([*f; 4]))
                            }
                            (Source::Named, PropertyValue::Int(v)) => {
                                Some(Value::Vector([*v as f32; 4]))
                            }
                            (Source::Named, PropertyValue::Vector(v)) => Some(Value::Vector(*v)),
                            (Source::Named, PropertyValue::Matrix(m)) => Some(Value::Matrix(*m)),
                            (
                                Source::Builtin {
                                    properties_first: true,
                                    ..
                                },
                                PropertyValue::Float(f),
                            ) => Some(Value::Vector([*f; 4])),
                            (
                                Source::Builtin {
                                    properties_first: true,
                                    ..
                                },
                                PropertyValue::Vector(v),
                            ) => Some(Value::Vector(*v)),
                            (
                                Source::Builtin {
                                    properties_first: true,
                                    ..
                                },
                                PropertyValue::Matrix(m),
                            ) => Some(Value::Matrix(*m)),
                            _ => None,
                        };
                        if let Some(val) = direct {
                            write_value_at(u, local, &val, out);
                        } else {
                            write_uniform_at(
                                program,
                                plan,
                                layout.uniform_names[i],
                                layout.uniform_tex_base[i],
                                &layout.texture_names,
                                i,
                                local,
                                values,
                                out,
                            );
                        }
                    }
                } else {
                    for &(idx, target) in caches.override_scratch.iter() {
                        if target.direct_uniform != u32::MAX {
                            let i = target.direct_uniform as usize;
                            let k = layout.uniform_binding[i] as usize;
                            if shared_mask & (1 << k) == 0 {
                                let local = layout.uniform_local_offset[i] as usize;
                                let out =
                                    sink.binding_mut(offsets[k], layout.bindings[k].size as usize);
                                write_uniform_at(
                                    program,
                                    plan,
                                    layout.uniform_names[i],
                                    layout.uniform_tex_base[i],
                                    &layout.texture_names,
                                    i,
                                    local,
                                    values,
                                    out,
                                );
                            }
                        }
                        if target.is_tex_derived_base()
                            && matches!(
                                values.overrides[idx as usize].1,
                                PropertyValue::Texture { .. }
                            )
                        {
                            redo_derived(&mut sink, target.tex_st_uniform, true);
                            redo_derived(&mut sink, target.tex_size_uniform, true);
                        }
                    }
                }
            }
        }
        None => {
            for i in 0..program.uniforms.len() {
                let k = layout.uniform_binding[i] as usize;
                if shared_mask & (1 << k) != 0 {
                    continue;
                }
                let local = layout.uniform_local_offset[i] as usize;
                let out = sink.binding_mut(offsets[k], layout.bindings[k].size as usize);
                write_uniform_at(
                    program,
                    plan,
                    layout.uniform_names[i],
                    layout.uniform_tex_base[i],
                    &layout.texture_names,
                    i,
                    local,
                    values,
                    out,
                );
            }
            if has_constant_buffers {
                for (k, bp) in layout.bindings.iter().enumerate() {
                    if shared_mask & (1 << k) != 0 {
                        continue;
                    }
                    let out = sink.binding_mut(offsets[k], bp.size as usize);
                    write_binding_blocks(program, &layout.block_names, bp, values, out);
                }
            }
        }
    }

    for item in &pending_cache[..pending_count] {
        // SAFETY: slots `0..pending_count` were initialized above.
        let (key, at) = unsafe { item.assume_init() };
        caches.shared_bindings.insert(key, at);
        let bk = key.binding as usize;
        if bk < MAX_UNIFORM_BINDINGS {
            caches.last_shared_binding[bk] = Some((key, at));
        }
    }
    for item in &pending_identity_cache[..pending_identity_count] {
        // SAFETY: slots `0..pending_identity_count` were initialized above.
        let (key, at) = unsafe { item.assume_init() };
        caches.shared_identity_bindings.insert(key, at);
        let bk = key.binding as usize;
        if bk < MAX_UNIFORM_BINDINGS {
            caches.last_identity_binding[bk] = Some((key, at));
        }
    }
    for item in &pending_dots_identity_cache[..pending_dots_identity_count] {
        // SAFETY: slots `0..pending_dots_identity_count` were initialized above.
        let (key, p_start, p_len, at) = unsafe { item.assume_init() };
        let bk = key.binding as usize;
        let bp = &layout.bindings[bk];
        {
            let out = sink.binding_mut(at, bp.size as usize);
            dots.write_metadata_in_binding(bp.offset, bp.size, values.overrides, out);
        }
        let dkey = (key, p_start, p_len);
        caches.shared_dots_identity_bindings.insert(dkey, at);
        if bk < MAX_UNIFORM_BINDINGS {
            caches.last_dots_identity_binding[bk] = Some((dkey, at));
            dots_metadata_handled_mask |= 1u8 << bk;
        }
    }
    for item in &pending_override_cache[..pending_override_count] {
        // SAFETY: slots `0..pending_override_count` were initialized above.
        let (sig_hash, key, arena_start, arena_len, at, ov_props) = unsafe { item.assume_init() };
        let arena = &caches.override_key_arena;
        caches.shared_override_bindings.insert_unique(
            sig_hash,
            (key, arena_start, arena_len, at),
            |&(k2, s2, l2, _)| {
                let mut h = rustc_hash::FxHasher::default();
                k2.hash(&mut h);
                arena[s2 as usize..(s2 + l2) as usize].hash(&mut h);
                h.finish()
            },
        );
        let bk = key.binding as usize;
        if bk < MAX_UNIFORM_BINDINGS
            && let Some((p_start, p_len)) = ov_props
        {
            caches.last_override_props[bk] = Some((key, p_start, p_len, at));
        }
    }

    let metadata_prewritten = layout.all_dots_metadata_cacheable
        && (dots_metadata_handled_mask & layout.dots_metadata_mask) == layout.dots_metadata_mask;
    (
        DrawOffsets {
            offsets,
            count: layout.bindings.len() as u8,
        },
        metadata_prewritten,
    )
}

/// The uniforms a texture property's name gives: its scale and offset, and its size.
#[cfg(test)]
pub(super) const TEXTURE_SUFFIXES: [&str; 2] = ["_ST", "_TexelSize"];

/// Writes a program's uniform block for a draw into one contiguous buffer (tests).
#[cfg(test)]
pub(super) fn fill(program: &Compiled, plan: &[Source], v: &DrawValues, out: &mut [u8]) {
    fill_arrays(program, v, out);
    for i in 0..program.uniforms.len() {
        write_uniform(program, plan, i, v, out);
    }
    fill_constant_buffers(program, v, out);
}

/// Arrays: the draw's or material's array property, else the global one.
#[cfg(test)]
pub(super) fn fill_arrays(program: &Compiled, v: &DrawValues, out: &mut [u8]) {
    for u in program.uniforms.iter().filter(|u| u.stride > 0) {
        let u_name = PropName::intern(&u.name);
        let value = match v.get_array_prop(u_name) {
            Some(value @ PropertyValue::Array { .. }) => Some(value),
            _ => v
                .globals_index
                .find(v.globals, u_name)
                .filter(|value| matches!(value, PropertyValue::Array { .. })),
        };
        if let Some(PropertyValue::Array { components, data }) = value {
            write_array_at(u, u.offset as usize, *components, data, out);
        }
    }
}

/// A constant buffer bound to a cbuffer's name fills the cbuffer's range.
#[cfg(test)]
pub(super) fn fill_constant_buffers(program: &Compiled, v: &DrawValues, out: &mut [u8]) {
    for block in &program.blocks {
        let Some(cb) = (v.constant_buffer)(PropName::intern(&block.name)) else {
            continue;
        };
        let start = block.offset as usize;
        let end = (start + block.size as usize).min(out.len());
        if end > start {
            let n = (end - start).min(cb.bytes.len());
            out[start..start + n].copy_from_slice(&cb.bytes[..n]);
        }
    }
}

/// An array uniform's elements: `components` floats each (0: consecutive values from `offset`),
/// as many as the array holds.
pub(super) fn write_array_at<W: ByteWriter + ?Sized>(
    u: &unbound_shaders::Uniform,
    offset: usize,
    components: u32,
    data: &[f32],
    out: &mut W,
) {
    let out_len = out.byte_len();
    if offset >= out_len {
        return;
    }
    if cfg!(target_endian = "little") && u.scalar == Scalar::Float {
        if components == 0 {
            let take = data.len().min((out_len - offset) / 4);
            if take > 0 {
                out.write_at(offset, bytemuck::cast_slice(&data[..take]));
            }
            return;
        }
        let n = components as usize;
        let (rows, columns) = (u.rows.max(1) as usize, u.columns.max(1) as usize);
        let count = (u.count as usize).min(data.len() / n);
        let stride = u.stride as usize;
        // Contiguous std140 array layouts match `data: &[f32]` bit-for-bit on little-endian.
        let packed_elems = match (n, rows, columns, stride) {
            (4, 4, 1, 16) => Some(4),
            (16, 4, 4, 64) => Some(16),
            (1, 1, 1, 4) => Some(1),
            _ => None,
        };
        if let Some(pe) = packed_elems {
            let full = count.min((out_len - offset) / (pe * 4));
            if full > 0 {
                out.write_at(offset, bytemuck::cast_slice(&data[..full * pe]));
            }
            if full < count {
                let base = offset + full * stride;
                let element = &data[full * n..(full + 1) * n];
                for c in 0..columns {
                    for r in 0..rows {
                        let at = base + c * 16 + r * 4;
                        if at + 4 <= out_len
                            && let Some(x) = element.get(c * 4 + r)
                        {
                            out.write_at(at, &x.to_le_bytes());
                        }
                    }
                }
            }
            return;
        }
        if rows <= 4 {
            for i in 0..count {
                let base = offset + i * stride;
                if base >= out_len {
                    break;
                }
                let element = &data[i * n..(i + 1) * n];
                for c in 0..columns {
                    let col_start = c * 4;
                    let avail = element.len().saturating_sub(col_start).min(rows);
                    let col_at = base + c * 16;
                    let fit = (out_len.saturating_sub(col_at) / 4).min(avail);
                    if fit > 0 {
                        out.write_at(
                            col_at,
                            bytemuck::cast_slice(&element[col_start..col_start + fit]),
                        );
                    }
                }
            }
            return;
        }
    }
    let mut put = |at: usize, x: f32| {
        if at + 4 > out_len {
            return;
        }
        let bytes = match u.scalar {
            Scalar::Float => x.to_le_bytes(),
            Scalar::Int => (x as i32).to_le_bytes(),
            Scalar::Uint => (x as u32).to_le_bytes(),
        };
        out.write_at(at, &bytes);
    };
    if components == 0 {
        for (i, x) in data.iter().enumerate() {
            put(offset + i * 4, *x);
        }
        return;
    }
    let n = components as usize;
    let (rows, columns) = (u.rows.max(1) as usize, u.columns.max(1) as usize);
    let count = (u.count as usize).min(data.len() / n);
    for i in 0..count {
        let element = &data[i * n..(i + 1) * n];
        let base = offset + i * u.stride as usize;
        for c in 0..columns {
            for r in 0..rows {
                if let Some(x) = element.get(c * 4 + r) {
                    put(base + c * 16 + r * 4, *x);
                }
            }
        }
    }
}
