// Presents the frame's intermediate target (bottom-up, or top-down on devices whose UV starts at
// the top) on the window's (top-down) output texture, converting from the project's color space
// to what the output expects.

struct Params {
    // x: 1 when the intermediate holds gamma values (gamma projects),
    // y: 1 when the output is an sRGB format (the hardware encodes on write),
    // z: 1 when the intermediate's rows are stored top-down,
    // w: 0 normal present blit, 1 preview RGBA (over checker), 2 preview RGB,
    //    3 preview R, 4 preview G, 5 preview B, 6 preview A,
    //    7 straight-to-premultiplied RGBA (preserves alpha for egui compositing).
    //    Adding 16 marks an Alpha8 source stored in single-channel R8Unorm (alpha lives in .r).
    mode: vec4<f32>,
}

@group(0) @binding(0) var source: texture_2d<f32>;
@group(0) @binding(1) var source_sampler: sampler;
@group(0) @binding(2) var<uniform> params: Params;

struct Out {
    @builtin(position) clip: vec4<f32>,
    @location(0) uv: vec2<f32>,
}

@vertex
fn vs_blit(@builtin(vertex_index) i: u32) -> Out {
    var o: Out;
    let uv = vec2<f32>(f32((i << 1u) & 2u), f32(i & 2u));
    o.clip = vec4<f32>(uv * 2.0 - 1.0, 0.0, 1.0);
    // Output row 0 is the top; a bottom-up source's top is its last row.
    o.uv = vec2<f32>(uv.x, select(uv.y, 1.0 - uv.y, params.mode.z > 0.5));
    return o;
}

fn gamma_to_linear(c: vec3<f32>) -> vec3<f32> {
    let lo = c / 12.92;
    let hi = pow((c + 0.055) / 1.055, vec3<f32>(2.4));
    return select(hi, lo, c <= vec3<f32>(0.04045));
}

fn linear_to_gamma(c: vec3<f32>) -> vec3<f32> {
    let cc = max(c, vec3<f32>(0.0));
    let lo = cc * 12.92;
    let hi = 1.055 * pow(cc, vec3<f32>(1.0 / 2.4)) - 0.055;
    return select(hi, lo, cc <= vec3<f32>(0.0031308));
}

@fragment
fn fs_blit(in: Out) -> @location(0) vec4<f32> {
    let c = textureSample(source, source_sampler, in.uv);
    let raw_ch = i32(round(params.mode.w));
    let alpha_only_r8 = raw_ch >= 16;
    let ch = select(raw_ch, raw_ch - 16, alpha_only_r8);
    let a = clamp(select(c.a, c.r, alpha_only_r8), 0.0, 1.0);
    let gamma_source = params.mode.x > 0.5;
    let srgb_output = params.mode.y > 0.5;
    var rgb = select(clamp(c.rgb, vec3<f32>(0.0), vec3<f32>(1.0)), vec3<f32>(0.0), alpha_only_r8);
    if !alpha_only_r8 {
        if gamma_source && srgb_output {
            rgb = gamma_to_linear(rgb);
        } else if !gamma_source && !srgb_output {
            rgb = linear_to_gamma(rgb);
        }
    }
    if ch == 1 {
        let cell = vec2<i32>(floor(in.clip.xy / 8.0));
        let checker_hi = ((cell.x + cell.y) & 1) == 0;
        let bg = select(vec3<f32>(0.18), vec3<f32>(0.26), checker_hi);
        let fg = select(rgb, vec3<f32>(1.0), alpha_only_r8);
        return vec4<f32>(mix(bg, fg, a), 1.0);
    } else if ch == 3 {
        return vec4<f32>(vec3<f32>(rgb.r), 1.0);
    } else if ch == 4 {
        return vec4<f32>(vec3<f32>(rgb.g), 1.0);
    } else if ch == 5 {
        return vec4<f32>(vec3<f32>(rgb.b), 1.0);
    } else if ch == 6 {
        return vec4<f32>(vec3<f32>(a), 1.0);
    } else if ch == 7 {
        let fg = select(rgb, vec3<f32>(1.0), alpha_only_r8);
        return vec4<f32>(fg * a, a);
    }
    return vec4<f32>(rgb, 1.0);
}
