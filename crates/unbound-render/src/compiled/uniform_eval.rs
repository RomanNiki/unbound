//! Camera built-in caching, matrix helpers, and per-uniform value evaluation.

use super::*;

/// Bitwise camera/target/time inputs for caching derived camera built-ins across draws.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) struct CameraInput {
    pub(super) view: [u32; 16],
    pub(super) proj: [u32; 16],
    pub(super) gpu_proj: [u32; 16],
    pub(super) camera_view: [u32; 16],
    pub(super) camera_proj: [u32; 16],
    pub(super) camera_clip_planes: Option<[u32; 2]>,
    pub(super) screen: [u32; 2],
    pub(super) time: u32,
    pub(super) flipped: bool,
    pub(super) reversed_z: bool,
}

impl CameraInput {
    pub(super) fn from_values(v: &DrawValues) -> Self {
        Self {
            view: v.view.map(f32::to_bits),
            proj: v.proj.map(f32::to_bits),
            gpu_proj: v.gpu_proj.map(f32::to_bits),
            camera_view: v.camera_view.map(f32::to_bits),
            camera_proj: v.camera_proj.map(f32::to_bits),
            camera_clip_planes: v
                .camera_clip_planes
                .map(|[n, f]| [n.to_bits(), f.to_bits()]),
            screen: v.screen.map(f32::to_bits),
            time: v.time.to_bits(),
            flipped: v.flipped,
            reversed_z: v.reversed_z,
        }
    }
}

/// Camera/time/screen derived built-ins computed once per camera state change rather than per draw.
#[derive(Clone, Copy)]
pub(super) struct CachedCamera {
    pub(super) input: CameraInput,
    /// Non-zero revision tag from the caller when camera/target/time state hasn't changed.
    pub(super) revision: u64,
    pub(super) id: u64,
    pub(super) view_inv: Mat,
    pub(super) view_inv_t: Mat,
    pub(super) matrix_vp: Mat,
    pub(super) proj_inv: Mat,
    pub(super) world_to_camera: Mat,
    pub(super) camera_to_world: Mat,
    pub(super) camera_pos: [f32; 4],
    pub(super) projection_params: [f32; 4],
    pub(super) screen_params: [f32; 4],
    pub(super) zbuffer_params: [f32; 4],
    pub(super) ortho_params: [f32; 4],
    pub(super) time_vec: [f32; 4],
    pub(super) sin_time: [f32; 4],
    pub(super) cos_time: [f32; 4],
}

/// `_Time`, `_SinTime` and `_CosTime` of the time `t`. These functions serve the cached camera and
/// the uncached builtin path alike, so both give the same bits: the four sines written out in each
/// place were compiled differently on arm64 macOS and differed in the last bit.
#[inline(never)]
pub(super) fn time_vector(t: f32) -> [f32; 4] {
    [t / 20.0, t, t * 2.0, t * 3.0]
}

#[inline(never)]
pub(super) fn sin_time_vector(t: f32) -> [f32; 4] {
    [(t / 8.0).sin(), (t / 4.0).sin(), (t / 2.0).sin(), t.sin()]
}

#[inline(never)]
pub(super) fn cos_time_vector(t: f32) -> [f32; 4] {
    [(t / 8.0).cos(), (t / 4.0).cos(), (t / 2.0).cos(), t.cos()]
}

impl CachedCamera {
    pub(super) fn compute(id: u64, input: CameraInput, v: &DrawValues) -> Self {
        let flip_z = [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, -1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
        let view_inv = inverse(&v.view);
        let view_inv_t = transpose(&view_inv);
        let matrix_vp = mul(&v.gpu_proj, &v.view);
        let proj_inv = inverse(&v.proj);
        let world_to_camera = mul(&flip_z, &v.camera_view);
        let camera_to_world = inverse(&world_to_camera);
        let cam_inv = inverse(&v.camera_view);
        let camera_pos = [cam_inv[12], cam_inv[13], cam_inv[14], 1.0];
        let (near, far, ortho) = effective_clip_planes(&v.camera_proj, v.camera_clip_planes);
        let projection_params = [if v.flipped { -1.0 } else { 1.0 }, near, far, 1.0 / far];
        let [w, h] = v.screen;
        let screen_params = [w, h, 1.0 + 1.0 / w, 1.0 + 1.0 / h];
        let (zx, zy) = if v.reversed_z {
            (far / near - 1.0, 1.0)
        } else {
            (1.0 - far / near, far / near)
        };
        let zbuffer_params = [zx, zy, zx / far, zy / far];
        let ortho_params = [
            1.0 / v.camera_proj[0],
            1.0 / v.camera_proj[5],
            0.0,
            if ortho { 1.0 } else { 0.0 },
        ];
        let (time_vec, sin_time, cos_time) = (
            time_vector(v.time),
            sin_time_vector(v.time),
            cos_time_vector(v.time),
        );
        Self {
            input,
            revision: 0,
            id,
            view_inv,
            view_inv_t,
            matrix_vp,
            proj_inv,
            world_to_camera,
            camera_to_world,
            camera_pos,
            projection_params,
            screen_params,
            zbuffer_params,
            ortho_params,
            time_vec,
            sin_time,
            cos_time,
        }
    }
}

/// Returns a reference to the cached camera built-ins, avoiding 344-byte `CameraInput`
/// construction/comparison and 880-byte `CachedCamera` copies when `camera_revision` matches.
#[inline]
pub(super) fn update_camera_cache<'a>(
    cache: &'a mut Option<CachedCamera>,
    next_id: &mut u64,
    values: &DrawValues,
    camera_revision: u64,
) -> &'a CachedCamera {
    if camera_revision != 0
        && cache
            .as_ref()
            .is_some_and(|cam| cam.revision == camera_revision)
    {
        return cache.as_ref().unwrap();
    }
    let input = CameraInput::from_values(values);
    if let Some(cam) = cache.as_mut()
        && cam.input == input
    {
        cam.revision = camera_revision;
        return cache.as_ref().unwrap();
    }
    let id = *next_id;
    *next_id = next_id.wrapping_add(1).max(1);
    let mut cam = CachedCamera::compute(id, input, values);
    cam.revision = camera_revision;
    cache.insert(cam)
}
// ------------------------------------------------------------------ the uniform block

pub(super) type Mat = [f32; 16];

pub(super) fn mul(a: &Mat, b: &Mat) -> Mat {
    let mut c = [0.0; 16];
    for col in 0..4 {
        for row in 0..4 {
            c[col * 4 + row] = (0..4).map(|k| a[k * 4 + row] * b[col * 4 + k]).sum();
        }
    }
    c
}

pub(super) fn transpose(m: &Mat) -> Mat {
    let mut t = [0.0; 16];
    for col in 0..4 {
        for row in 0..4 {
            t[row * 4 + col] = m[col * 4 + row];
        }
    }
    t
}

pub(crate) fn inverse(m: &Mat) -> Mat {
    // Fast exact 3D affine inverse for standard transform matrices whose bottom row is [0, 0, 0, 1].
    if m[3] == 0.0 && m[7] == 0.0 && m[11] == 0.0 && m[15] == 1.0 {
        let c0 = m[5] * m[10] - m[9] * m[6];
        let c4 = m[8] * m[6] - m[4] * m[10];
        let c8 = m[4] * m[9] - m[8] * m[5];
        let det = m[0] * c0 + m[1] * c4 + m[2] * c8;
        if det.abs() < 1e-20 {
            return [
                1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
            ];
        }
        // Divided by the determinant as the general inverse does, so the 3x3 part is the same.
        let i0 = c0 / det;
        let i4 = c4 / det;
        let i8 = c8 / det;
        let i1 = (m[9] * m[2] - m[1] * m[10]) / det;
        let i5 = (m[0] * m[10] - m[8] * m[2]) / det;
        let i9 = (m[8] * m[1] - m[0] * m[9]) / det;
        let i2 = (m[1] * m[6] - m[5] * m[2]) / det;
        let i6 = (m[4] * m[2] - m[0] * m[6]) / det;
        let i10 = (m[0] * m[5] - m[4] * m[1]) / det;
        let (tx, ty, tz) = (m[12], m[13], m[14]);
        return [
            i0,
            i1,
            i2,
            0.0,
            i4,
            i5,
            i6,
            0.0,
            i8,
            i9,
            i10,
            0.0,
            -(i0 * tx + i4 * ty + i8 * tz),
            -(i1 * tx + i5 * ty + i9 * tz),
            -(i2 * tx + i6 * ty + i10 * tz),
            1.0,
        ];
    }
    inverse_general(m)
}

pub(super) fn inverse_general(m: &Mat) -> Mat {
    let mut inv = [0.0f32; 16];
    inv[0] = m[5] * m[10] * m[15] - m[5] * m[11] * m[14] - m[9] * m[6] * m[15]
        + m[9] * m[7] * m[14]
        + m[13] * m[6] * m[11]
        - m[13] * m[7] * m[10];
    inv[4] = -m[4] * m[10] * m[15] + m[4] * m[11] * m[14] + m[8] * m[6] * m[15]
        - m[8] * m[7] * m[14]
        - m[12] * m[6] * m[11]
        + m[12] * m[7] * m[10];
    inv[8] = m[4] * m[9] * m[15] - m[4] * m[11] * m[13] - m[8] * m[5] * m[15]
        + m[8] * m[7] * m[13]
        + m[12] * m[5] * m[11]
        - m[12] * m[7] * m[9];
    inv[12] = -m[4] * m[9] * m[14] + m[4] * m[10] * m[13] + m[8] * m[5] * m[14]
        - m[8] * m[6] * m[13]
        - m[12] * m[5] * m[10]
        + m[12] * m[6] * m[9];
    inv[1] = -m[1] * m[10] * m[15] + m[1] * m[11] * m[14] + m[9] * m[2] * m[15]
        - m[9] * m[3] * m[14]
        - m[13] * m[2] * m[11]
        + m[13] * m[3] * m[10];
    inv[5] = m[0] * m[10] * m[15] - m[0] * m[11] * m[14] - m[8] * m[2] * m[15]
        + m[8] * m[3] * m[14]
        + m[12] * m[2] * m[11]
        - m[12] * m[3] * m[10];
    inv[9] = -m[0] * m[9] * m[15] + m[0] * m[11] * m[13] + m[8] * m[1] * m[15]
        - m[8] * m[3] * m[13]
        - m[12] * m[1] * m[11]
        + m[12] * m[3] * m[9];
    inv[13] = m[0] * m[9] * m[14] - m[0] * m[10] * m[13] - m[8] * m[1] * m[14]
        + m[8] * m[2] * m[13]
        + m[12] * m[1] * m[10]
        - m[12] * m[2] * m[9];
    inv[2] = m[1] * m[6] * m[15] - m[1] * m[7] * m[14] - m[5] * m[2] * m[15]
        + m[5] * m[3] * m[14]
        + m[13] * m[2] * m[7]
        - m[13] * m[3] * m[6];
    inv[6] = -m[0] * m[6] * m[15] + m[0] * m[7] * m[14] + m[4] * m[2] * m[15]
        - m[4] * m[3] * m[14]
        - m[12] * m[2] * m[7]
        + m[12] * m[3] * m[6];
    inv[10] = m[0] * m[5] * m[15] - m[0] * m[7] * m[13] - m[4] * m[1] * m[15]
        + m[4] * m[3] * m[13]
        + m[12] * m[1] * m[7]
        - m[12] * m[3] * m[5];
    inv[14] = -m[0] * m[5] * m[14] + m[0] * m[6] * m[13] + m[4] * m[1] * m[14]
        - m[4] * m[2] * m[13]
        - m[12] * m[1] * m[6]
        + m[12] * m[2] * m[5];
    inv[3] = -m[1] * m[6] * m[11] + m[1] * m[7] * m[10] + m[5] * m[2] * m[11]
        - m[5] * m[3] * m[10]
        - m[9] * m[2] * m[7]
        + m[9] * m[3] * m[6];
    inv[7] = m[0] * m[6] * m[11] - m[0] * m[7] * m[10] - m[4] * m[2] * m[11]
        + m[4] * m[3] * m[10]
        + m[8] * m[2] * m[7]
        - m[8] * m[3] * m[6];
    inv[11] = -m[0] * m[5] * m[11] + m[0] * m[7] * m[9] + m[4] * m[1] * m[11]
        - m[4] * m[3] * m[9]
        - m[8] * m[1] * m[7]
        + m[8] * m[3] * m[5];
    inv[15] = m[0] * m[5] * m[10] - m[0] * m[6] * m[9] - m[4] * m[1] * m[10]
        + m[4] * m[2] * m[9]
        + m[8] * m[1] * m[6]
        - m[8] * m[2] * m[5];
    let det = m[0] * inv[0] + m[1] * inv[4] + m[2] * inv[8] + m[3] * inv[12];
    if det.abs() < 1e-20 {
        return [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
        ];
    }
    inv.map(|v| v / det)
}

/// Assigned material/override values already use working space. Only shader defaults
/// need conversion here. Unity clamps their negative RGB before making the default linear.
pub(super) fn property_of(
    found: Option<&PropertyValue>,
    lab: &ShaderLab,
    name: &str,
    linear: bool,
) -> Option<[f32; 4]> {
    let value = match found {
        Some(PropertyValue::Float(v)) => Some([*v, *v, *v, *v]),
        Some(PropertyValue::Int(v)) => Some([*v as f32; 4]),
        Some(PropertyValue::Vector(v)) => Some(*v),
        Some(
            PropertyValue::Texture { .. }
            | PropertyValue::Matrix(_)
            | PropertyValue::Buffer(_)
            | PropertyValue::Array { .. }
            | PropertyValue::Image { .. },
        ) => None,
        None => match lab.property(name) {
            Some(PropertyDefault::Float(v)) => Some([*v; 4]),
            Some(PropertyDefault::Vector(v)) => Some(*v),
            _ => None,
        },
    }?;
    if found.is_none() && linear && lab.colors.contains(name) {
        return Some([
            gamma_to_linear(value[0].max(0.0)),
            gamma_to_linear(value[1].max(0.0)),
            gamma_to_linear(value[2].max(0.0)),
            value[3],
        ]);
    }
    Some(value)
}

/// A texture property's scale and offset (`_X_ST`).
pub(super) fn texture_st(v: &DrawValues, name: PropName) -> [f32; 4] {
    match v.get_texture_prop(name) {
        Some(PropertyValue::Texture { st, .. }) if *st != [0.0; 4] => *st,
        _ => [1.0, 1.0, 0.0, 0.0],
    }
}

/// The near and far planes of an OpenGL projection, and whether it is orthographic.
pub(super) fn clip_planes(p: &Mat) -> (f32, f32, bool) {
    let (m22, m23) = (p[10], p[14]);
    if p[15] == 1.0 {
        // Orthographic: m22 = -2/(f-n), m23 = -(f+n)/(f-n).
        ((m23 + 1.0) / m22, (m23 - 1.0) / m22, true)
    } else {
        (m23 / (m22 - 1.0), m23 / (m22 + 1.0), false)
    }
}

/// Exact camera `[near, far]` clip planes when supplied, else derived from `p`, plus whether `p`
/// is orthographic.
pub(super) fn effective_clip_planes(p: &Mat, explicit: Option<[f32; 2]>) -> (f32, f32, bool) {
    let ortho = p[15] == 1.0;
    match explicit {
        Some([near, far]) => (near, far, ortho),
        None => clip_planes(p),
    }
}

/// The value of a built-in variable or a material property, as floats (matrices column by column).
/// Where a uniform's value comes from: one of Unity's built-in variables (which a draw's or
/// material's property of the name overrides for the `unity_` ones), or properties by name.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Source {
    Builtin {
        which: Builtin,
        properties_first: bool,
    },
    Named,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(super) enum Builtin {
    GizmoColor,
    ObjectToWorld,
    WorldToObject,
    MatrixV,
    MatrixInvV,
    MatrixVP,
    Projection,
    CameraProjection,
    InvProjection,
    WorldToCamera,
    CameraToWorld,
    TransposeModelView,
    InvTransModelView,
    ModelView,
    Time,
    SinTime,
    CosTime,
    DeltaTime,
    CameraPos,
    ProjectionParams,
    ScreenParams,
    ZBufferParams,
    OrthoParams,
    WorldTransformParams,
    LodFade,
    LightData,
    ProbesOcclusion,
    RenderingLayer,
}

impl Builtin {
    /// Whether this built-in varies per draw (object matrix, gizmo color, per-renderer flags)
    /// rather than per camera/target/frame.
    pub(super) fn is_per_draw(self) -> bool {
        use Builtin::*;
        matches!(
            self,
            GizmoColor
                | ObjectToWorld
                | WorldToObject
                | TransposeModelView
                | InvTransModelView
                | ModelView
                | WorldTransformParams
                | LodFade
                | LightData
                | ProbesOcclusion
                | RenderingLayer
        )
    }

    /// Whether this built-in's un-overridden value varies across draws within the same pass
    /// (excluding built-ins whose un-overridden default is a constant vector).
    pub(super) fn varies_without_override(self) -> bool {
        use Builtin::*;
        matches!(
            self,
            GizmoColor
                | ObjectToWorld
                | WorldToObject
                | TransposeModelView
                | InvTransModelView
                | ModelView
                | RenderingLayer
        )
    }
}

impl Source {
    pub(super) fn of(name: &str) -> Source {
        use Builtin::*;
        let which = match name {
            "_GizmoBatchColor" => GizmoColor,
            "unity_ObjectToWorld" => ObjectToWorld,
            "unity_WorldToObject" => WorldToObject,
            "unity_MatrixV" => MatrixV,
            "unity_MatrixInvV" => MatrixInvV,
            "unity_MatrixVP" => MatrixVP,
            "glstate_matrix_projection" => Projection,
            "unity_CameraProjection" => CameraProjection,
            "unity_CameraInvProjection" => InvProjection,
            "unity_WorldToCamera" => WorldToCamera,
            "unity_CameraToWorld" => CameraToWorld,
            // The legacy tree shaders' camera-to-world (UnityBuiltin2xTreeLibrary.cginc).
            "_CameraToWorld" => CameraToWorld,
            "glstate_matrix_transpose_modelview0" => TransposeModelView,
            "glstate_matrix_invtrans_modelview0" => InvTransModelView,
            "glstate_matrix_modelview0" => ModelView,
            "_Time" => Time,
            "_SinTime" => SinTime,
            "_CosTime" => CosTime,
            "unity_DeltaTime" => DeltaTime,
            "_WorldSpaceCameraPos" => CameraPos,
            "_ProjectionParams" => ProjectionParams,
            "_ScreenParams" => ScreenParams,
            "_ZBufferParams" => ZBufferParams,
            "unity_OrthoParams" => OrthoParams,
            "unity_WorldTransformParams" => WorldTransformParams,
            "unity_LODFade" => LodFade,
            "unity_LightData" => LightData,
            "unity_ProbesOcclusion" => ProbesOcclusion,
            "unity_RenderingLayer" => RenderingLayer,
            _ => return Source::Named,
        };
        Source::Builtin {
            which,
            // A value set under the legacy trees' name wins over the camera's, as unity_ ones do.
            properties_first: name.starts_with("unity_") || name == "_CameraToWorld",
        }
    }
}

/// A uniform's value: a vector or a 4x4 matrix (column-major).
#[derive(Debug, Clone, Copy)]
pub(super) enum Value {
    Vector([f32; 4]),
    Matrix([f32; 16]),
}

impl Value {
    pub(super) fn as_slice(&self) -> &[f32] {
        match self {
            Value::Vector(v) => v,
            Value::Matrix(m) => m,
        }
    }
}

pub(super) fn value(
    name: PropName,
    tex_base: PropName,
    source: Source,
    v: &DrawValues,
    textures: &[PropName],
) -> Option<Value> {
    let vec = |a: [f32; 4]| Some(Value::Vector(a));
    let mat = |m: Mat| Some(Value::Matrix(m));
    let which = match source {
        Source::Named => return named_value(name, tex_base, v, textures),
        Source::Builtin {
            which,
            properties_first,
        } => {
            // Per-renderer values the engine computed for this draw (lights, probes) come with
            // the draw's own properties and win over the defaults below.
            if properties_first {
                match v.get_value_prop(name) {
                    Some(PropertyValue::Vector(x)) => return vec(*x),
                    Some(PropertyValue::Float(f)) => return vec([*f; 4]),
                    Some(PropertyValue::Matrix(m)) => return mat(*m),
                    _ => {}
                }
            }
            which
        }
    };
    builtin_value(which, name, tex_base, v, textures, None)
}

/// A built-in variable's value (past the draw's and material's properties of its name).
pub(super) fn builtin_value(
    which: Builtin,
    name: PropName,
    tex_base: PropName,
    v: &DrawValues,
    textures: &[PropName],
    cam: Option<&CachedCamera>,
) -> Option<Value> {
    let vec = |a: [f32; 4]| Some(Value::Vector(a));
    let mat = |m: Mat| Some(Value::Matrix(m));
    let t = v.time;
    let view_inverse = || cam.map_or_else(|| inverse(&v.view), |c| c.view_inv);
    let camera_view_inverse = || inverse(&v.camera_view);
    // Unity's camera matrices: worldToCameraMatrix has OpenGL's negated z; the transform's
    // world-to-local does not.
    let flip_z = [
        1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, -1.0, 0.0, 0.0, 0.0, 0.0, 1.0,
    ];
    use Builtin::*;
    match which {
        GizmoColor => {
            if v.gizmo_draw {
                vec(v.color)
            } else {
                named_value(name, tex_base, v, textures)
            }
        }
        ObjectToWorld => mat(v.model),
        WorldToObject => mat(if v.instance_empty {
            [0.0; 16]
        } else if v.gizmo_draw {
            // Gizmos transform normals as directions. Unity's shader sources factor their
            // normal matrix through this uniform and the inverse view matrix.
            transpose(&v.model)
        } else {
            inverse(&v.model)
        }),
        MatrixV => mat(v.view),
        MatrixInvV => mat(view_inverse()),
        MatrixVP => mat(cam.map_or_else(|| mul(&v.gpu_proj, &v.view), |c| c.matrix_vp)),
        Projection => mat(v.gpu_proj),
        // The camera's own projection and its inverse stay in the API's convention.
        CameraProjection => mat(v.proj),
        InvProjection => mat(cam.map_or_else(|| inverse(&v.proj), |c| c.proj_inv)),
        WorldToCamera => {
            mat(cam.map_or_else(|| mul(&flip_z, &v.camera_view), |c| c.world_to_camera))
        }
        CameraToWorld => mat(cam.map_or_else(
            || inverse(&mul(&flip_z, &v.camera_view)),
            |c| c.camera_to_world,
        )),
        TransposeModelView => mat(transpose(&mul(&v.view, &v.model))),
        InvTransModelView => mat(if v.gizmo_draw {
            let vit = cam.map_or_else(|| transpose(&inverse(&v.view)), |c| c.view_inv_t);
            mul(&vit, &v.model)
        } else {
            transpose(&inverse(&mul(&v.view, &v.model)))
        }),
        ModelView => mat(mul(&v.view, &v.model)),
        Time => vec(cam.map_or_else(|| time_vector(t), |c| c.time_vec)),
        SinTime => vec(cam.map_or_else(|| sin_time_vector(t), |c| c.sin_time)),
        CosTime => vec(cam.map_or_else(|| cos_time_vector(t), |c| c.cos_time)),
        DeltaTime => vec([1.0 / 60.0, 60.0, 1.0 / 60.0, 60.0]),
        CameraPos => vec(cam.map_or_else(
            || {
                let i = camera_view_inverse();
                [i[12], i[13], i[14], 1.0]
            },
            |c| c.camera_pos,
        )),
        ProjectionParams => vec(cam.map_or_else(
            || {
                let (near, far, _) = effective_clip_planes(&v.camera_proj, v.camera_clip_planes);
                [if v.flipped { -1.0 } else { 1.0 }, near, far, 1.0 / far]
            },
            |c| c.projection_params,
        )),
        ScreenParams => vec(cam.map_or_else(
            || {
                let [w, h] = v.screen;
                [w, h, 1.0 + 1.0 / w, 1.0 + 1.0 / h]
            },
            |c| c.screen_params,
        )),
        ZBufferParams => vec(cam.map_or_else(
            || {
                let (near, far, _) = effective_clip_planes(&v.camera_proj, v.camera_clip_planes);
                // Reversed depth: x = -1 + far/near, y = 1 (Unity's built-in shader variables).
                let (x, y) = if v.reversed_z {
                    (far / near - 1.0, 1.0)
                } else {
                    (1.0 - far / near, far / near)
                };
                [x, y, x / far, y / far]
            },
            |c| c.zbuffer_params,
        )),
        OrthoParams => vec(cam.map_or_else(
            || {
                let (_, _, ortho) = clip_planes(&v.camera_proj);
                [
                    1.0 / v.camera_proj[0],
                    1.0 / v.camera_proj[5],
                    0.0,
                    if ortho { 1.0 } else { 0.0 },
                ]
            },
            |c| c.ortho_params,
        )),
        WorldTransformParams => vec([0.0, 0.0, 0.0, 1.0]),
        LodFade => vec([1.0, 1.0, 0.0, 0.0]),
        // Per renderer, as Unity fills it for scriptable pipelines: no per-object additional
        // lights listed, the main light applies (z), no baked occlusion, rendering layer 1.
        LightData => vec([0.0, 0.0, 1.0, 0.0]),
        ProbesOcclusion => vec([1.0, 1.0, 1.0, 1.0]),
        RenderingLayer => vec([f32::from_bits(v.default_rendering_layer), 0.0, 0.0, 0.0]),
    }
}

/// A uniform no built-in variable fills: the draw's or material's property, the shader's default,
/// a global property, or what Unity derives from a texture's name.
pub(super) fn named_value(
    name: PropName,
    tex_base: PropName,
    v: &DrawValues,
    textures: &[PropName],
) -> Option<Value> {
    let vec = |a: [f32; 4]| Some(Value::Vector(a));
    let mat = |m: Mat| Some(Value::Matrix(m));
    let found = v.get_value_prop(name);
    if let Some(PropertyValue::Matrix(m)) = found {
        return mat(*m);
    }
    if let Some(value) = property_of(found, v.lab, name.as_str(), v.linear) {
        return vec(value);
    }
    global_value(v.globals_index.find(v.globals, name))
        .or_else(|| derived_value(name.as_str(), tex_base, v, textures))
}

/// A global property's value as a uniform's: a number, vector or matrix.
pub(super) fn global_value(found: Option<&PropertyValue>) -> Option<Value> {
    match found? {
        PropertyValue::Float(f) => Some(Value::Vector([*f; 4])),
        PropertyValue::Int(i) => Some(Value::Vector([*i as f32; 4])),
        PropertyValue::Vector(x) => Some(Value::Vector(*x)),
        PropertyValue::Matrix(m) => Some(Value::Matrix(*m)),
        PropertyValue::Texture { .. }
        | PropertyValue::Buffer(_)
        | PropertyValue::Array { .. }
        | PropertyValue::Image { .. } => None,
    }
}

/// What a uniform no property gives takes from its name: a texture's scale and offset or size,
/// or Unity's neutral values.
pub(super) fn derived_value(
    name: &str,
    tex_base: PropName,
    v: &DrawValues,
    textures: &[PropName],
) -> Option<Value> {
    let vec = |a: [f32; 4]| Some(Value::Vector(a));
    if name.ends_with("_ST") {
        return vec(texture_st(v, tex_base));
    }
    if name.ends_with("_TexelSize") {
        // A texture nothing binds and the program doesn't sample has no size: Unity
        // leaves the vector zero (URP's UberPost reads `_BloomTexture_TexelSize`, which
        // nothing sets, to clamp nothing).
        let size = (v.texture_size)(tex_base).or_else(|| {
            (textures.contains(&tex_base)
                || matches!(
                    v.get_texture_prop(tex_base),
                    Some(PropertyValue::Texture { .. })
                ))
            .then_some((4, 4))
        })?;
        let (w, h) = size;
        let (w, h) = (w.max(1) as f32, h.max(1) as f32);
        return vec([1.0 / w, 1.0 / h, w, h]);
    }
    if name.ends_with("_HDR") {
        return vec([1.0, 1.0, 0.0, 0.0]);
    }
    match name {
        // No RectMask2D clip: everything inside (clipping is the draw's scissor). Unity's
        // rect is unbounded (its UI shaders clamp it to ±2e10): shaders that clip
        // unconditionally (Spine's SkeletonGraphic) test object-space positions, which
        // can lie far past ±32767.
        "_ClipRect" => vec([-2e10, -2e10, 2e10, 2e10]),
        // A sprite's renderer color, which URP's sprite shaders apply in the vertex program
        // (the draw's own renderer color, white for other draws).
        SPRITE_COLOR => vec(v.sprite_color),
        // A sprite's flips, which URP's sprite shaders apply in the vertex program (positions
        // scaled by them): Unbound's sprite meshes carry them already, so they are neutral (no
        // skinning offset: z -1).
        "unity_SpriteProps" => vec([1.0, 1.0, -1.0, 0.0]),
        _ => None,
    }
}

pub(super) static NEXT_MATERIAL_BLOCK_ID: std::sync::atomic::AtomicU64 =
    std::sync::atomic::AtomicU64::new(1);

/// One dynamic uniform entry within a binding of a [`MaterialBlock`].
pub(super) struct DynamicUniform {
    pub(super) index: u32,
    pub(super) local_offset: u32,
    pub(super) shared: Shared,
    pub(super) global_slot: GlobalSlot,
}

/// A program's uniform block as a material fills it (see [`CompiledPrograms::material_block`]).
pub struct MaterialBlock {
    /// Monotonic unique identifier for cache keying material-dependent bindings without ABA reuse.
    pub(super) id: u64,
    /// Static material/default bytes per uniform binding; empty when that binding has no static
    /// values (avoids keeping large zeroed copies of Forward+ constant-buffer bindings per
    /// material).
    pub(super) binding_bytes: Vec<Vec<u8>>,
    /// Per-binding list of pass-wide dynamic uniforms (camera built-ins, global properties,
    /// derived values, constant per-renderer defaults) baked once into pass-wide base templates.
    pub(super) binding_shared_dynamic: Vec<Vec<DynamicUniform>>,
    /// Per-binding list of truly per-draw dynamic uniforms (object transforms, gizmo/sprite
    /// color, instanced properties) written on every draw after copying the base template.
    pub(super) binding_per_draw_dynamic: Vec<Vec<DynamicUniform>>,
    /// By uniform index: whether it is dynamic (filled at draw time).
    pub(super) is_dynamic: Vec<bool>,
    /// Per binding: true if this material contributes static values, material arrays, or declared
    /// material texture `_ST`/`_TexelSize` properties to the binding (requires keying by `id`).
    pub(super) binding_material_dependent: Vec<bool>,
    /// Per binding: true if any dynamic uniform or array in this binding can read global shader
    /// properties (false for pure `UnityPerMaterial` or pure camera-builtin bindings).
    pub(super) binding_globals_dependent: Vec<bool>,
}

/// Where a uniform the draw fills takes its value from, its own properties left out.
#[derive(Clone, Copy, Debug)]
pub(super) enum Shared {
    /// A built-in variable (the material has no number, vector or matrix of its name).
    Builtin(Builtin),
    /// The global property of its name, else what the name derives (the material and the
    /// shader give it nothing).
    Global,
    /// The global property of its name only (name cannot match [`derived_value`]).
    GlobalOnly,
    /// Decided per draw (`_GizmoBatchColor`: the gizmo's colour or a property).
    Draw,
}

/// Whether [`derived_value`] can ever produce a value for `name`.
pub(super) fn may_derive(name: &str) -> bool {
    name.ends_with("_ST")
        || name.ends_with("_TexelSize")
        || name.ends_with("_HDR")
        || matches!(name, "_ClipRect" | SPRITE_COLOR | "unity_SpriteProps")
}

/// Where a global property is among the globals, learnt once per uniform: global properties are
/// only ever added or set in place, so a found position keeps the property (checked by name);
/// an absence holds while the list keeps its length. Packed as the list's length at the last
/// lookup (high half) and the position plus one, or zero when absent (low half).
#[derive(Default)]
pub(super) struct GlobalSlot(pub(super) std::sync::atomic::AtomicU64);

impl GlobalSlot {
    pub(super) fn find<'g>(
        &self,
        globals: &'g [(PropName, PropertyValue)],
        index: &crate::protocol::owned::NameIndex,
        name: PropName,
    ) -> Option<&'g PropertyValue> {
        use std::sync::atomic::Ordering::Relaxed;
        let packed = self.0.load(Relaxed);
        let (length, at) = ((packed >> 32) as usize, (packed & 0xffff_ffff) as usize);
        if at > 0 {
            if let Some((n, value)) = globals.get(at - 1)
                && *n == name
            {
                return Some(value);
            }
        } else if length == globals.len() {
            return None;
        }
        let found = index.find_position(globals, name);
        let at = found.map_or(0, |i| i as u64 + 1);
        self.0
            .store(((globals.len() as u64) << 32) | (at & 0xffff_ffff), Relaxed);
        found.map(|i| &globals[i].1)
    }
}

/// A uniform's value when the material alone decides it (the same answer `value` gives for a draw
/// without properties of its own); `None` when the draw does.
pub(super) fn static_value(
    name: &str,
    source: Source,
    material: &Material,
    lab: &ShaderLab,
    linear: bool,
) -> Option<Value> {
    let found = material.get(name);
    match source {
        Source::Builtin {
            properties_first: true,
            ..
        } => match found {
            Some(PropertyValue::Vector(x)) => Some(Value::Vector(*x)),
            Some(PropertyValue::Float(f)) => Some(Value::Vector([*f; 4])),
            Some(PropertyValue::Matrix(m)) => Some(Value::Matrix(*m)),
            _ => None,
        },
        Source::Builtin { .. } => None,
        Source::Named => match found {
            Some(PropertyValue::Matrix(m)) => Some(Value::Matrix(*m)),
            Some(PropertyValue::Float(_) | PropertyValue::Int(_) | PropertyValue::Vector(_))
            | None => property_of(found, lab, name, linear).map(Value::Vector),
            Some(_) => None,
        },
    }
}
