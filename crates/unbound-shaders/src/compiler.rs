// Runtime shader compiler (`shaderc` / glslang + `naga`), included from `lib.rs` under `feature = "compile"`.
/// Removes `cbuffer UnityInstancing_*` blocks whose sole struct-array body has no fields (which
/// Unity's `UnityInstancing` headers emit under options like `nomatrices` or `nolightmap` and
/// which glslang compiles into SPIR-V block arrays missing `ArrayStride`), preserving newlines.
fn strip_empty_instancing_cbuffers(text: String) -> String {
    const NEEDLE: &str = "UnityInstancing_";
    if !text.contains(NEEDLE) {
        return text;
    }
    let bytes = text.as_bytes();
    let mut edits: Vec<(usize, usize)> = Vec::new();
    let mut search = 0;
    while let Some(rel) = text[search..].find(NEEDLE) {
        let name_start = search + rel;
        search = name_start + NEEDLE.len();
        // Must be preceded by `cbuffer` + whitespace.
        let mut p = name_start;
        while p > 0 && bytes[p - 1].is_ascii_whitespace() {
            p -= 1;
        }
        if p < 7 || &bytes[p - 7..p] != b"cbuffer" {
            continue;
        }
        let kw_start = p - 7;
        if kw_start > 0
            && (bytes[kw_start - 1].is_ascii_alphanumeric() || bytes[kw_start - 1] == b'_')
        {
            continue;
        }
        // Advance past the cbuffer name and optional `: register(...)` to `{`.
        let mut q = search;
        while q < bytes.len() && bytes[q] != b'{' && bytes[q] != b';' {
            q += 1;
        }
        if q >= bytes.len() || bytes[q] != b'{' {
            continue;
        }
        let cb_open = q;
        let Some(cb_close) = find_matching_brace(bytes, cb_open) else {
            continue;
        };
        let mut cb_end = cb_close + 1;
        let mut after = cb_end;
        while after < bytes.len() && bytes[after].is_ascii_whitespace() {
            after += 1;
        }
        if after < bytes.len() && bytes[after] == b';' {
            cb_end = after + 1;
        }
        if cbuffer_has_only_empty_struct(&bytes[cb_open + 1..cb_close]) {
            edits.push((kw_start, cb_end));
        }
        search = cb_end;
    }
    if edits.is_empty() {
        return text;
    }
    let mut out = text.into_bytes();
    for (s, e) in edits {
        for b in &mut out[s..e] {
            if *b != b'\n' {
                *b = b' ';
            }
        }
    }
    // SAFETY: only ASCII non-newline bytes in ASCII ranges were replaced with ASCII space.
    String::from_utf8(out).expect("ASCII replacement preserves UTF-8")
}

fn find_matching_brace(bytes: &[u8], open: usize) -> Option<usize> {
    let mut depth = 0usize;
    let mut i = open;
    while i < bytes.len() {
        match bytes[i] {
            b'/' if i + 1 < bytes.len() && bytes[i + 1] == b'/' => {
                i += 2;
                while i < bytes.len() && bytes[i] != b'\n' {
                    i += 1;
                }
                continue;
            }
            b'/' if i + 1 < bytes.len() && bytes[i + 1] == b'*' => {
                i += 2;
                while i + 1 < bytes.len() && !(bytes[i] == b'*' && bytes[i + 1] == b'/') {
                    i += 1;
                }
                i = (i + 2).min(bytes.len());
                continue;
            }
            b'#' => {
                while i < bytes.len() && bytes[i] != b'\n' {
                    i += 1;
                }
                continue;
            }
            b'"' => {
                i += 1;
                while i < bytes.len() {
                    if bytes[i] == b'\\' && i + 1 < bytes.len() {
                        i += 2;
                        continue;
                    }
                    if bytes[i] == b'"' {
                        i += 1;
                        break;
                    }
                    i += 1;
                }
                continue;
            }
            b'{' => depth += 1,
            b'}' => {
                depth = depth.checked_sub(1)?;
                if depth == 0 {
                    return Some(i);
                }
            }
            _ => {}
        }
        i += 1;
    }
    None
}

fn cbuffer_has_only_empty_struct(body: &[u8]) -> bool {
    let mut i = skip_ws_and_directives(body, 0);
    if i >= body.len() {
        return true;
    }
    if !body[i..].starts_with(b"struct") {
        return false;
    }
    i += 6;
    if i < body.len() && (body[i].is_ascii_alphanumeric() || body[i] == b'_') {
        return false;
    }
    // Optional struct tag name before `{`.
    while i < body.len() && body[i] != b'{' {
        if body[i] == b';' {
            return false;
        }
        i += 1;
    }
    if i >= body.len() {
        return false;
    }
    let Some(s_close) = find_matching_brace(body, i) else {
        return false;
    };
    // The struct body must contain only whitespace, `;`, or `#line ...` directives.
    let inner = &body[i + 1..s_close];
    let mut j = 0;
    while j < inner.len() {
        j = skip_ws_and_directives(inner, j);
        if j < inner.len() {
            if inner[j] == b';' {
                j += 1;
            } else {
                return false;
            }
        }
    }
    // After `}`, expect the array declarator (`name[N];`) and nothing else.
    let mut k = s_close + 1;
    while k < body.len() && body[k] != b';' {
        if body[k] == b'{' || body[k] == b'}' {
            return false;
        }
        k += 1;
    }
    if k < body.len() && body[k] == b';' {
        k += 1;
    }
    skip_ws_and_directives(body, k) == body.len()
}

fn skip_ws_and_directives(bytes: &[u8], mut i: usize) -> usize {
    while i < bytes.len() {
        if bytes[i].is_ascii_whitespace() {
            i += 1;
        } else if bytes[i] == b'#' {
            while i < bytes.len() && bytes[i] != b'\n' {
                i += 1;
            }
        } else if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'/' {
            while i < bytes.len() && bytes[i] != b'\n' {
                i += 1;
            }
        } else if i + 1 < bytes.len() && bytes[i] == b'/' && bytes[i + 1] == b'*' {
            i += 2;
            while i + 1 < bytes.len() && !(bytes[i] == b'*' && bytes[i + 1] == b'/') {
                i += 1;
            }
            i = (i + 2).min(bytes.len());
        } else {
            break;
        }
    }
    i
}

const MESH_INSTANCE_MACROS: &str = r#"
#define INSTANCING_ON 1
#define UNITY_INSTANCING_ENABLED
static uint unity_InstanceID;
void UnitySetupInstanceID(uint id) { unity_InstanceID = id; }
#undef UNITY_VERTEX_INPUT_INSTANCE_ID
#define UNITY_VERTEX_INPUT_INSTANCE_ID uint instanceID : SV_InstanceID;
#undef UNITY_GET_INSTANCE_ID
#define UNITY_GET_INSTANCE_ID(input) input.instanceID
#undef UNITY_SETUP_INSTANCE_ID
#define UNITY_SETUP_INSTANCE_ID(input) UnitySetupInstanceID(UNITY_GET_INSTANCE_ID(input))
#undef UNITY_TRANSFER_INSTANCE_ID
#define UNITY_TRANSFER_INSTANCE_ID(input, output) output.instanceID = UNITY_GET_INSTANCE_ID(input)
"#;

/// The render pipelines' instancing library's flag for any instancing path, which their
/// generated passes test to declare the instance ID input.
const SRP_INSTANCE_MACROS: &str =
    "#undef UNITY_ANY_INSTANCING_ENABLED\n#define UNITY_ANY_INSTANCING_ENABLED 1\n";

/// OpenGL 4.5 SPIR-V macro replacement for the DX9 `tex*` helpers in [`SAMPLERS`]: glslang's
/// `set_auto_combined_image_sampler(true)` combines `x.t` and `x.s` on direct global `sampler*_f`
/// references, whereas passing `sampler*_f` through a helper function leaves an uncombined
/// `OpTypeImage` inside `OpImageSampleExplicitLod`.
const SAMPLERS_TEX_MACROS_OPENGL: &str = "\
float _unbound_tex1dproj_u(float2 v) { return v.x / v.y; } float _unbound_tex1dproj_u(float4 v) { return v.x / v.w; }\n\
float2 _unbound_tex2dproj_uv(float3 v) { return v.xy / v.z; } float2 _unbound_tex2dproj_uv(float4 v) { return v.xy / v.w; }\n\
#define _UNBOUND_T1D_2(smp, coord) ((smp).t.Sample((smp).s, float2((coord), 0.5)))\n\
#define _UNBOUND_T1D_4(smp, coord, dx, dy) ((smp).t.SampleGrad((smp).s, float2((coord), 0.5), float2((dx), 0.0), float2((dy), 0.0)))\n\
#define _UNBOUND_T1D_PICK(_1, _2, _3, _4, M, ...) M\n\
#define tex1D(...) _UNBOUND_T1D_PICK(__VA_ARGS__, _UNBOUND_T1D_4, _, _UNBOUND_T1D_2)(__VA_ARGS__)\n\
#define tex1Dlod(smp, coord) ((smp).t.SampleLevel((smp).s, float2((coord).x, 0.5), (coord).w))\n\
#define tex1Dbias(smp, coord) ((smp).t.SampleBias((smp).s, float2((coord).x, 0.5), (coord).w))\n\
#define tex1Dgrad(smp, coord, dx, dy) ((smp).t.SampleGrad((smp).s, float2((coord), 0.5), float2((dx), 0.0), float2((dy), 0.0)))\n\
#define tex1Dproj(smp, coord) ((smp).t.Sample((smp).s, float2(_unbound_tex1dproj_u(coord), 0.5)))\n\
#define _UNBOUND_T2D_2(x, v) ((x).t.Sample((x).s, (v)))\n\
#define _UNBOUND_T2D_4(x, v, dx, dy) ((x).t.SampleGrad((x).s, (v), (dx), (dy)))\n\
#define _UNBOUND_T2D_PICK(_1, _2, _3, _4, M, ...) M\n\
#define tex2D(...) _UNBOUND_T2D_PICK(__VA_ARGS__, _UNBOUND_T2D_4, _, _UNBOUND_T2D_2)(__VA_ARGS__)\n\
#define tex2Dlod(x, v) ((x).t.SampleLevel((x).s, (v).xy, (v).w))\n\
#define tex2Dbias(x, v) ((x).t.SampleBias((x).s, (v).xy, (v).w))\n\
#define tex2Dgrad(x, v, dx, dy) ((x).t.SampleGrad((x).s, (v), (dx), (dy)))\n\
#define tex2Dproj(x, v) ((x).t.Sample((x).s, _unbound_tex2dproj_uv(v)))\n\
#define tex3D(x, v) ((x).t.Sample((x).s, (v)))\n\
#define tex3Dlod(x, v) ((x).t.SampleLevel((x).s, (v).xyz, (v).w))\n\
#define texCUBE(x, v) ((x).t.Sample((x).s, (v)))\n\
#define texCUBElod(x, v) ((x).t.SampleLevel((x).s, (v).xyz, (v).w))\n\
#define texCUBEbias(x, v) ((x).t.SampleBias((x).s, (v).xyz, (v).w))";

/// DX9-style samplers as texture-and-sampler pairs (glslang has no `sampler2D` for HLSL), the
/// way Unity's own DXC path emulates them; Unity's emulation is skipped (it names the struct
/// `sampler2D` on OpenGL, a glslang keyword). `sampler1D` wraps a 2D texture sampled at `v = 0.5`
/// (matches the Unity 6000.0.71f1 Editor, `tests/projects/shaderlab1d`).
const SAMPLERS_HEAD: &str = r#"
#define DXC_SAMPLER_COMPATIBILITY 1
struct sampler1D_f { Texture2D<float4> t; SamplerState s; };
struct sampler2D_f { Texture2D<float4> t; SamplerState s; };
struct sampler3D_f { Texture3D<float4> t; SamplerState s; };
struct samplerCUBE_f { TextureCube<float4> t; SamplerState s; };
#define sampler1D sampler1D_f
#define sampler2D sampler2D_f
#define sampler3D sampler3D_f
#define samplerCUBE samplerCUBE_f
#define sampler2D_half sampler2D_f
#define sampler2D_float sampler2D_f
#define samplerCUBE_half samplerCUBE_f
#define samplerCUBE_float samplerCUBE_f
"#;

const SAMPLERS_TAIL: &str = r#"
// abs of a matrix, which FXC takes per component: glslang's would be invalid SPIR-V (FAbs of a
// matrix type), so it goes row by row.
float2x2 abs(float2x2 m) { return float2x2(abs(m[0]), abs(m[1])); }
float2x3 abs(float2x3 m) { return float2x3(abs(m[0]), abs(m[1])); }
float2x4 abs(float2x4 m) { return float2x4(abs(m[0]), abs(m[1])); }
float3x2 abs(float3x2 m) { return float3x2(abs(m[0]), abs(m[1]), abs(m[2])); }
float3x3 abs(float3x3 m) { return float3x3(abs(m[0]), abs(m[1]), abs(m[2])); }
float3x4 abs(float3x4 m) { return float3x4(abs(m[0]), abs(m[1]), abs(m[2])); }
float4x2 abs(float4x2 m) { return float4x2(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
float4x3 abs(float4x3 m) { return float4x3(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
float4x4 abs(float4x4 m) { return float4x4(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
"#;

const SAMPLERS: &str = r#"
#define DXC_SAMPLER_COMPATIBILITY 1
struct sampler1D_f { Texture2D<float4> t; SamplerState s; };
struct sampler2D_f { Texture2D<float4> t; SamplerState s; };
struct sampler3D_f { Texture3D<float4> t; SamplerState s; };
struct samplerCUBE_f { TextureCube<float4> t; SamplerState s; };
#define sampler1D sampler1D_f
#define sampler2D sampler2D_f
#define sampler3D sampler3D_f
#define samplerCUBE samplerCUBE_f
#define sampler2D_half sampler2D_f
#define sampler2D_float sampler2D_f
#define samplerCUBE_half samplerCUBE_f
#define samplerCUBE_float samplerCUBE_f
float4 tex1D(sampler1D_f x, float v) { return x.t.Sample(x.s, float2(v, 0.5)); }
float4 tex1D(sampler1D_f x, float v, float dx, float dy) { return x.t.SampleGrad(x.s, float2(v, 0.5), float2(dx, 0.0), float2(dy, 0.0)); }
float4 tex1Dlod(sampler1D_f x, float4 v) { return x.t.SampleLevel(x.s, float2(v.x, 0.5), v.w); }
float4 tex1Dbias(sampler1D_f x, float4 v) { return x.t.SampleBias(x.s, float2(v.x, 0.5), v.w); }
float4 tex1Dgrad(sampler1D_f x, float v, float dx, float dy) { return x.t.SampleGrad(x.s, float2(v, 0.5), float2(dx, 0.0), float2(dy, 0.0)); }
float4 tex1Dproj(sampler1D_f x, float2 v) { return x.t.Sample(x.s, float2(v.x / v.y, 0.5)); }
float4 tex1Dproj(sampler1D_f x, float4 v) { return x.t.Sample(x.s, float2(v.x / v.w, 0.5)); }
float4 tex2D(sampler2D_f x, float2 v) { return x.t.Sample(x.s, v); }
float4 tex2D(sampler2D_f x, float2 v, float2 dx, float2 dy) { return x.t.SampleGrad(x.s, v, dx, dy); }
float4 tex2Dlod(sampler2D_f x, float4 v) { return x.t.SampleLevel(x.s, v.xy, v.w); }
float4 tex2Dbias(sampler2D_f x, float4 v) { return x.t.SampleBias(x.s, v.xy, v.w); }
float4 tex2Dgrad(sampler2D_f x, float2 v, float2 dx, float2 dy) { return x.t.SampleGrad(x.s, v, dx, dy); }
float4 tex2Dproj(sampler2D_f x, float3 v) { return x.t.Sample(x.s, v.xy / v.z); }
float4 tex2Dproj(sampler2D_f x, float4 v) { return x.t.Sample(x.s, v.xy / v.w); }
float4 tex3D(sampler3D_f x, float3 v) { return x.t.Sample(x.s, v); }
float4 tex3Dlod(sampler3D_f x, float4 v) { return x.t.SampleLevel(x.s, v.xyz, v.w); }
float4 texCUBE(samplerCUBE_f x, float3 v) { return x.t.Sample(x.s, v); }
float4 texCUBElod(samplerCUBE_f x, float4 v) { return x.t.SampleLevel(x.s, v.xyz, v.w); }
float4 texCUBEbias(samplerCUBE_f x, float4 v) { return x.t.SampleBias(x.s, v.xyz, v.w); }
// abs of a matrix, which FXC takes per component: glslang's would be invalid SPIR-V (FAbs of a
// matrix type), so it goes row by row.
float2x2 abs(float2x2 m) { return float2x2(abs(m[0]), abs(m[1])); }
float2x3 abs(float2x3 m) { return float2x3(abs(m[0]), abs(m[1])); }
float2x4 abs(float2x4 m) { return float2x4(abs(m[0]), abs(m[1])); }
float3x2 abs(float3x2 m) { return float3x2(abs(m[0]), abs(m[1]), abs(m[2])); }
float3x3 abs(float3x3 m) { return float3x3(abs(m[0]), abs(m[1]), abs(m[2])); }
float3x4 abs(float3x4 m) { return float3x4(abs(m[0]), abs(m[1]), abs(m[2])); }
float4x2 abs(float4x2 m) { return float4x2(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
float4x3 abs(float4x3 m) { return float4x3(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
float4x4 abs(float4x4 m) { return float4x4(abs(m[0]), abs(m[1]), abs(m[2]), abs(m[3])); }
"#;

pub struct ShaderCompiler {
    settings: Settings,
    compiler: shaderc::Compiler,
    /// Compiled variants by program, keywords, linear space, and UAV storage texture formats.
    memory: HashMap<(Program, Vec<String>, bool, Vec<(u32, String)>), Arc<Compiled>>,
    pragmas: HashMap<(Program, bool), Pragmas>,
    pragma_lines: HashMap<Program, (Vec<preprocess::Pragma>, precache::Deps)>,
    compute_pragmas: HashMap<compute::ComputeProgram, (compute::ComputePragmas, precache::Deps)>,
    compute_keywords: HashMap<compute::ComputeProgram, (Vec<keywords::Declared>, precache::Deps)>,
    compute_workgroup_sizes:
        HashMap<(compute::ComputeProgram, String, Vec<String>), ([u32; 3], precache::Deps)>,
    compute_memory: HashMap<
        (
            compute::ComputeProgram,
            String,
            Vec<String>,
            Vec<(String, String)>,
        ),
        Arc<compute::CompiledKernel>,
    >,
    file_hashes: precache::FileHashCache,
    include_cache: precache::IncludeCache,
    /// Number of HLSL preprocessing runs performed by this compiler instance.
    preprocess_runs: std::sync::atomic::AtomicUsize,
    /// The shader files and requirement names warned of ([`ShaderCompiler::pragmas`]): each
    /// once per file, however many of its passes and variants read them.
    warned: HashSet<(PathBuf, String)>,
    /// The cache directory is claimed for this process ([`unbound_source_identity::claim`]).
    claimed: bool,
}

/// The device's framebuffer fetch define (Metal). With it every program also compiles with
/// [`FRAMEBUFFER_FETCH_ENABLED`], as in the macOS Editor (tests/projects/shadertargets
/// `fetch.Flags`); [`fetch`] takes the programs' fetch paths. (Metal's fallback,
/// `UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK`, compiles as it is: its framebuffer inputs read
/// `_UnityFBInput<i>`, the textures the render pipelines' inputs are bound to.)
const FRAMEBUFFER_FETCH_AVAILABLE: &str = "UNITY_FRAMEBUFFER_FETCH_AVAILABLE";
const FRAMEBUFFER_FETCH_ENABLED: &str = "UNITY_FRAMEBUFFER_FETCH_ENABLED";
/// The warning for a requirement name Unity does not know ([`targets::Requirements::unknown`]),
/// naming the shader file it was read from.
fn left_out_warning(file: &Path, what: &str) -> String {
    format!("{}: {what}: left out", file.display())
}

impl ShaderCompiler {
    /// A compiler; its cache entries go to the directory of this compiler's format and
    /// identity below `settings.cache_dir` ([`unbound_source_identity::keyed_dir`]).
    pub fn new(mut settings: Settings) -> Result<ShaderCompiler> {
        settings.cache_dir = settings
            .cache_dir
            .map(|dir| unbound_source_identity::keyed_dir(&dir, FORMAT_VERSION, COMPILER));
        Ok(ShaderCompiler {
            settings,
            compiler: shaderc::Compiler::new().context("starting glslang (shaderc)")?,
            memory: HashMap::new(),
            pragmas: HashMap::new(),
            pragma_lines: HashMap::new(),
            compute_pragmas: HashMap::new(),
            compute_keywords: HashMap::new(),
            compute_workgroup_sizes: HashMap::new(),
            compute_memory: HashMap::new(),
            file_hashes: precache::FileHashCache::default(),
            include_cache: precache::IncludeCache::default(),
            preprocess_runs: std::sync::atomic::AtomicUsize::new(0),
            warned: HashSet::new(),
            claimed: false,
        })
    }

    /// Number of HLSL preprocessing runs performed by this compiler instance.
    pub fn preprocess_runs(&self) -> usize {
        self.preprocess_runs
            .load(std::sync::atomic::Ordering::Relaxed)
    }

    /// The directory of this compiler's cache entries, claimed for the process on first use
    /// (marked used and held, its stale siblings pruned: [`unbound_source_identity::claim`]).
    pub(crate) fn cache_dir(&mut self) -> Option<PathBuf> {
        let dir = self.settings.cache_dir.clone()?;
        if !self.claimed {
            self.claimed = true;
            if let Err(e) = unbound_source_identity::claim(&dir) {
                tracing::debug!("claiming the shader cache {}: {e}", dir.display());
            }
        }
        Some(dir)
    }

    /// The program's pragmas (keyword sets, entry points), read once. A surface shader's are
    /// those of its generated pass.
    pub fn pragmas(&mut self, program: &Program, linear: bool) -> Result<Pragmas> {
        let key = (program.clone(), linear);
        if let Some(p) = self.pragmas.get(&key) {
            return Ok(p.clone());
        }
        let pre_path = self.cache_dir().map(|dir| {
            let pre_key = precache::pragmas_key(&self.settings, program, linear);
            dir.join(format!("p-{pre_key}.json"))
        });
        if let Some(path) = &pre_path
            && let Some(cached) = precache::read_json::<precache::CachedPragmas>(path)
            && self.file_hashes.deps_valid(&cached.deps)
        {
            self.warn_left_out(&program.file, &cached.pragmas.requirements.unknown);
            self.pragmas.insert(key, cached.pragmas.clone());
            return Ok(cached.pragmas);
        }
        let mut deps = precache::DepRecorder::default();
        let discovered = self.discover_tracked(program, linear, Some(&mut deps))?;
        let pragmas =
            self.finish_pragmas_tracked(key, program, linear, &discovered, Some(&mut deps))?;
        if let Some(path) = &pre_path {
            precache::write_json(
                path,
                &precache::CachedPragmas {
                    deps: deps.into_deps(),
                    pragmas: pragmas.clone(),
                },
            );
        }
        Ok(pragmas)
    }

    fn finish_pragmas(
        &mut self,
        key: (Program, bool),
        program: &Program,
        linear: bool,
        discovered: &[preprocess::Pragma],
    ) -> Result<Pragmas> {
        self.finish_pragmas_tracked(key, program, linear, discovered, None)
    }

    fn finish_pragmas_tracked(
        &mut self,
        key: (Program, bool),
        program: &Program,
        linear: bool,
        discovered: &[preprocess::Pragma],
        mut deps: Option<&mut precache::DepRecorder>,
    ) -> Result<Pragmas> {
        let mut pragmas = Pragmas::read(discovered);
        if let Some(words) = pragmas.surface.take() {
            let pass = surface::Surface::parse(&words)?.program(program, None);
            pragmas = Pragmas::read(&self.discover_tracked(&pass, linear, deps.as_deref_mut())?);
            pragmas.surface = Some(words);
        }
        self.warn_left_out(&program.file, &pragmas.requirements.unknown);
        self.pragmas.insert(key, pragmas.clone());
        Ok(pragmas)
    }

    /// Warns of the requirement names Unity does not know that `file` has not been warned of
    /// yet; returns how many it warned of.
    fn warn_left_out(&mut self, file: &Path, unknown: &[String]) -> usize {
        let mut warned = 0;
        for what in unknown {
            if self.warned.insert((file.to_path_buf(), what.clone())) {
                tracing::warn!("{}", left_out_warning(file, what));
                warned += 1;
            }
        }
        warned
    }

    /// A program's `#pragma` lines after preprocessing (active branches, `#include_with_pragmas`
    /// files), for its keyword declarations ([`keywords`]). Cached in memory and, when
    /// `settings.cache_dir` is set, on disk with full `#include` dependency validation; a missing
    /// include or preprocessing error is never cached.
    pub fn pragma_lines(&mut self, program: &Program) -> Result<Vec<preprocess::Pragma>> {
        self.pragma_lines_with_deps(program).map(|(p, _)| p)
    }

    /// Like [`ShaderCompiler::pragma_lines`], also returning the resolved `#include` dependency
    /// closure and absent higher-priority candidates for callers that build higher-level caches.
    pub fn pragma_lines_with_deps(
        &mut self,
        program: &Program,
    ) -> Result<(Vec<preprocess::Pragma>, precache::Deps)> {
        if let Some(hit) = self.pragma_lines.get(program) {
            return Ok(hit.clone());
        }
        let pre_path = self.cache_dir().map(|dir| {
            let pre_key = precache::pragma_lines_key(&self.settings, program);
            dir.join(format!("pl-{pre_key}.json"))
        });
        if let Some(path) = &pre_path
            && let Some(cached) = precache::read_json::<precache::CachedPragmaLines>(path)
            && self.file_hashes.deps_valid(&cached.deps)
        {
            let entry = (cached.pragmas, cached.deps);
            self.pragma_lines.insert(program.clone(), entry.clone());
            return Ok(entry);
        }
        let mut deps = precache::DepRecorder::default();
        let pragmas = self.discover_tracked(program, true, Some(&mut deps))?;
        let deps = deps.into_deps();
        if let Some(path) = &pre_path {
            precache::write_json(
                path,
                &precache::CachedPragmaLines {
                    deps: deps.clone(),
                    pragmas: pragmas.clone(),
                },
            );
        }
        let entry = (pragmas, deps);
        self.pragma_lines.insert(program.clone(), entry.clone());
        Ok(entry)
    }

    /// A program's active `#pragma` lines under its own `#pragma target`: read with the default
    /// target, then again with the target they name. An `#error` in code that tests
    /// `SHADER_TARGET` before the pragma (URP's FSR include under `#pragma target 4.5`) does
    /// not stop the reading; compiling the variant still fails on an active one.
    fn discover_tracked(
        &self,
        program: &Program,
        linear: bool,
        deps: Option<&mut precache::DepRecorder>,
    ) -> Result<Vec<preprocess::Pragma>> {
        self.discover_output_tracked(program, linear, deps)
            .map(|out| out.pragmas)
    }

    fn discover_output(&self, program: &Program, linear: bool) -> Result<preprocess::Output> {
        self.discover_output_tracked(program, linear, None)
    }

    fn discover_output_tracked(
        &self,
        program: &Program,
        linear: bool,
        mut deps: Option<&mut precache::DepRecorder>,
    ) -> Result<preprocess::Output> {
        let mut read = |requirements: &targets::Requirements| {
            let variant = requirements.variant(&[], self.settings.device);
            let defines = self.defines(program, &[], &[], &variant, linear, "SHADER_STAGE_VERTEX");
            self.preprocess_with_options_tracked(
                program,
                &defines,
                true,
                false,
                true,
                deps.as_deref_mut(),
            )
        };
        let unread = targets::Requirements::default();
        let out = read(&unread)?;
        let requirements = Pragmas::read(&out.pragmas).requirements;
        if requirements.variant(&[], self.settings.device)
            == unread.variant(&[], self.settings.device)
        {
            return Ok(out);
        }
        read(&requirements)
    }

    /// The variant of `program` a material with `keywords` enabled draws with.
    pub fn compile(
        &mut self,
        program: &Program,
        keywords: &[String],
        linear: bool,
    ) -> Result<Arc<Compiled>> {
        self.compile_with_uav_formats(program, keywords, linear, &[])
    }

    /// Like [`compile`], specializing fragment `RWTexture*` storage textures bound to UAV
    /// registers (`register(uN)`) to the actual bound texture formats.
    pub fn compile_with_uav_formats(
        &mut self,
        program: &Program,
        keywords: &[String],
        linear: bool,
        uav_texture_formats: &[(u32, String)],
    ) -> Result<Arc<Compiled>> {
        let pragmas = self.pragmas(program, linear)?;
        if let Some(what) = &pragmas.unsupported {
            bail!("{what} programs are not supported (Unbound compiles vertex/fragment programs)");
        }
        let vertex_entry = pragmas
            .vertex
            .clone()
            .ok_or_else(|| anyhow!("no #pragma vertex"))?;
        let fragment_entry = pragmas
            .fragment
            .clone()
            .ok_or_else(|| anyhow!("no #pragma fragment"))?;
        let hull_entry = pragmas.hull.clone();
        let domain_entry = pragmas.domain.clone();
        let geometry_entry = pragmas.geometry.clone();
        let has_extra_stages =
            hull_entry.is_some() || domain_entry.is_some() || geometry_entry.is_some();
        if hull_entry.is_some() != domain_entry.is_some() {
            bail!("tessellation requires both #pragma hull and #pragma domain");
        }
        if has_extra_stages && self.settings.device == unbound_graphics::GraphicsDevice::Metal {
            bail!("geometry/tessellation stages are not supported on Metal");
        }
        let mut selected = pragmas.select(keywords);
        if keywords.iter().any(|k| k == MESH_INSTANCE_REPLAY) {
            selected.push(MESH_INSTANCE_REPLAY.into());
        }
        if keywords.iter().any(|k| k == GPU_INSTANCING_BATCH)
            && selected.iter().any(|k| k == "INSTANCING_ON")
        {
            selected.push(GPU_INSTANCING_BATCH.into());
        }
        let fetch_multisampled = keywords.iter().any(|k| k == FETCH_MULTISAMPLED);
        if fetch_multisampled {
            selected.push(FETCH_MULTISAMPLED.into());
        }
        let mut uav_formats = uav_texture_formats.to_vec();
        uav_formats.sort();
        let key = (
            program.clone(),
            selected.clone(),
            linear,
            uav_formats.clone(),
        );
        if let Some(c) = self.memory.get(&key) {
            return Ok(c.clone());
        }
        let variant = pragmas
            .requirements
            .variant(&selected, self.settings.device);
        if let Some(feature) = variant.missing {
            bail!(
                "the variant requires `{feature}`: the Unity Editor draws such a variant with the error shader"
            );
        }
        let cache_dir = self.cache_dir();
        let empty_pre_path = cache_dir.as_ref().map(|dir| {
            let pre_key = precache::graphics_key(
                &self.settings,
                program,
                &selected,
                linear,
                &[],
                &pragmas,
                &variant,
            );
            dir.join(format!("g-{pre_key}.json"))
        });
        let uav_pre_path = if uav_formats.is_empty() {
            None
        } else {
            cache_dir.as_ref().map(|dir| {
                let pre_key = precache::graphics_key(
                    &self.settings,
                    program,
                    &selected,
                    linear,
                    &uav_formats,
                    &pragmas,
                    &variant,
                );
                dir.join(format!("g-{pre_key}.json"))
            })
        };
        if let Some(dir) = &cache_dir {
            let hit = empty_pre_path
                .as_deref()
                .and_then(precache::read_json::<precache::CachedGraphicsIndex>)
                .filter(|idx| {
                    (uav_formats.is_empty() || !idx.has_rw_texture)
                        && self.file_hashes.deps_valid(&idx.deps)
                })
                .or_else(|| {
                    uav_pre_path
                        .as_deref()
                        .and_then(precache::read_json::<precache::CachedGraphicsIndex>)
                        .filter(|idx| self.file_hashes.deps_valid(&idx.deps))
                });
            if let Some(index) = hit
                && let Some(compiled) = precache::read_json::<Compiled>(
                    &dir.join(format!("{}.json", index.compiled_hash)),
                )
            {
                if compiled.framebuffer_fetch != 0
                    && self
                        .warned
                        .insert((program.file.clone(), FRAMEBUFFER_FETCH_AVAILABLE.into()))
                {
                    tracing::warn!(
                        "{}: the program reads its color targets (framebuffer fetch): Unbound copies \
                         them before each of its draws, so triangles of one draw that overlap read the \
                         color from before the draw (Metal's read what the earlier ones wrote)",
                        program.file.display()
                    );
                }
                let compiled = Arc::new(compiled);
                if !index.has_rw_texture && !uav_formats.is_empty() {
                    let ek = (key.0.clone(), selected.clone(), linear, Vec::new());
                    self.memory.insert(ek, compiled.clone());
                }
                self.memory.insert(key, compiled.clone());
                return Ok(compiled);
            }
        }

        let mut deps = precache::DepRecorder::default();
        let generated;
        let program = match &pragmas.surface {
            Some(words) => {
                // The pass is generated for the variant's code, as Unity analyses each variant.
                let surface = surface::Surface::parse(words)?;
                let probe = surface.program(program, None);
                let defines = self.defines(
                    &probe,
                    &selected,
                    &pragmas.instancing_options,
                    &variant,
                    linear,
                    "SHADER_STAGE_FRAGMENT",
                );
                let text = self
                    .preprocess_tracked(&probe, &defines, Some(&mut deps))?
                    .text;
                let analysis = surface
                    .analyse(&text)
                    .with_context(|| format!("surface shader {}", program.file.display()))?;
                generated = surface.program(program, Some(&analysis));
                &generated
            }
            None => program,
        };
        let vertex_defines = self.defines(
            program,
            &selected,
            &pragmas.instancing_options,
            &variant,
            linear,
            "SHADER_STAGE_VERTEX",
        );
        let fragment_defines = self.defines(
            program,
            &selected,
            &pragmas.instancing_options,
            &variant,
            linear,
            "SHADER_STAGE_FRAGMENT",
        );
        let opengl_tex_macros = has_extra_stages && self.settings.opengl_shading_language;
        let (vertex, hull_pp, domain_pp, geometry_pp, fragment) = if !has_extra_stages {
            let (v_res, f_res) = rayon::join(
                || {
                    let mut d = precache::DepRecorder::default();
                    let r = self.preprocess_stage_tracked(
                        program,
                        &vertex_defines,
                        opengl_tex_macros,
                        Some(&mut d),
                    );
                    (r, d)
                },
                || {
                    let mut d = precache::DepRecorder::default();
                    let r = self.preprocess_stage_tracked(
                        program,
                        &fragment_defines,
                        opengl_tex_macros,
                        Some(&mut d),
                    );
                    (r, d)
                },
            );
            let vertex = v_res.0?;
            let fragment = f_res.0?;
            deps.merge(&v_res.1.into_deps());
            deps.merge(&f_res.1.into_deps());
            (vertex, None, None, None, fragment)
        } else {
            let vertex = self.preprocess_stage_tracked(
                program,
                &vertex_defines,
                opengl_tex_macros,
                Some(&mut deps),
            )?;
            let hull_pp = match hull_entry.as_deref() {
                Some(_) => {
                    let d = self.defines(
                        program,
                        &selected,
                        &pragmas.instancing_options,
                        &variant,
                        linear,
                        "SHADER_STAGE_HULL",
                    );
                    Some(self.preprocess_stage_tracked(
                        program,
                        &d,
                        opengl_tex_macros,
                        Some(&mut deps),
                    )?)
                }
                None => None,
            };
            let domain_pp = match domain_entry.as_deref() {
                Some(_) => {
                    let d = self.defines(
                        program,
                        &selected,
                        &pragmas.instancing_options,
                        &variant,
                        linear,
                        "SHADER_STAGE_DOMAIN",
                    );
                    Some(self.preprocess_stage_tracked(
                        program,
                        &d,
                        opengl_tex_macros,
                        Some(&mut deps),
                    )?)
                }
                None => None,
            };
            let geometry_pp = match geometry_entry.as_deref() {
                Some(_) => {
                    let d = self.defines(
                        program,
                        &selected,
                        &pragmas.instancing_options,
                        &variant,
                        linear,
                        "SHADER_STAGE_GEOMETRY",
                    );
                    Some(self.preprocess_stage_tracked(
                        program,
                        &d,
                        opengl_tex_macros,
                        Some(&mut deps),
                    )?)
                }
                None => None,
            };
            let fragment = self.preprocess_stage_tracked(
                program,
                &fragment_defines,
                opengl_tex_macros,
                Some(&mut deps),
            )?;
            (vertex, hull_pp, domain_pp, geometry_pp, fragment)
        };
        let mut instanced_set = vertex.instanced_properties.clone();
        for pp in [&hull_pp, &domain_pp, &geometry_pp].into_iter().flatten() {
            instanced_set.extend(pp.instanced_properties.iter().cloned());
        }
        instanced_set.extend(fragment.instanced_properties.iter().cloned());
        let mut instanced_properties: Vec<_> = instanced_set.into_iter().collect();
        instanced_properties.sort();
        let mesh_instance_stride = vertex
            .instanced_buffer_sizes
            .values()
            .chain(
                [&hull_pp, &domain_pp, &geometry_pp]
                    .into_iter()
                    .flatten()
                    .flat_map(|pp| pp.instanced_buffer_sizes.values()),
            )
            .chain(fragment.instanced_buffer_sizes.values())
            .try_fold(0u32, |max, size| {
                size.map(|size| max.max(size.div_ceil(16) * 16))
            });
        let options: Vec<_> = vertex
            .pragmas
            .iter()
            .filter(|p| p.words.first().is_some_and(|w| w == "instancing_options"))
            .flat_map(|p| p.words.iter().skip(1))
            .collect();
        let mesh_instance_uniform_scaling =
            options.iter().any(|w| w.as_str() == "assumeuniformscaling");
        let mesh_instance_max_count = options.iter().find_map(|w| {
            w.strip_prefix("forcemaxcount:")
                .and_then(|n| n.parse::<u32>().ok())
        });
        // Only a device with framebuffer fetch takes an `inout` color target.
        let fetches = self
            .settings
            .platform_defines
            .iter()
            .any(|k| k == FRAMEBUFFER_FETCH_AVAILABLE);
        let vertex_source = vertex.text;
        let (fragment_source, framebuffer_fetch) = if fetches {
            fetch::rewrite(&fragment.text, &fragment_entry, fetch_multisampled)
                .with_context(|| program.file.display().to_string())?
        } else {
            (fragment.text, 0)
        };
        if framebuffer_fetch != 0
            && self
                .warned
                .insert((program.file.clone(), FRAMEBUFFER_FETCH_AVAILABLE.into()))
        {
            tracing::warn!(
                "{}: the program reads its color targets (framebuffer fetch): Unbound copies \
                 them before each of its draws, so triangles of one draw that overlap read the \
                 color from before the draw (Metal's read what the earlier ones wrote)",
                program.file.display()
            );
        }

        let has_rw_texture = fragment_source.contains("RWTexture")
            || vertex_source.contains("RWTexture")
            || hull_pp
                .as_ref()
                .is_some_and(|p| p.text.contains("RWTexture"))
            || domain_pp
                .as_ref()
                .is_some_and(|p| p.text.contains("RWTexture"))
            || geometry_pp
                .as_ref()
                .is_some_and(|p| p.text.contains("RWTexture"));
        let effective_uav_formats: Vec<(u32, String)> = if has_rw_texture {
            uav_formats.clone()
        } else {
            Vec::new()
        };
        let effective_key = if effective_uav_formats.len() != uav_formats.len() {
            let ek = (
                key.0.clone(),
                selected.clone(),
                linear,
                effective_uav_formats.clone(),
            );
            if let Some(c) = self.memory.get(&ek) {
                let c = c.clone();
                self.memory.insert(key, c.clone());
                return Ok(c);
            }
            Some(ek)
        } else {
            None
        };

        let hash = {
            let mut h = cache_key_hasher();
            h.update(b"native-sampler-lod-bias-v1");
            // The device's clip space is fitted after compiling.
            h.update(self.settings.device.name().as_bytes());
            h.update(&[self.settings.opengl_shading_language as u8]);
            for part in [
                vertex_source.as_str(),
                hull_pp.as_ref().map_or("", |p| p.text.as_str()),
                domain_pp.as_ref().map_or("", |p| p.text.as_str()),
                geometry_pp.as_ref().map_or("", |p| p.text.as_str()),
                fragment_source.as_str(),
                vertex_entry.as_str(),
                hull_entry.as_deref().unwrap_or(""),
                domain_entry.as_deref().unwrap_or(""),
                geometry_entry.as_deref().unwrap_or(""),
                fragment_entry.as_str(),
            ] {
                h.update(&(part.len() as u64).to_le_bytes());
                h.update(part.as_bytes());
            }
            h.update(selected.join(" ").as_bytes());
            h.update(instanced_properties.join(" ").as_bytes());
            h.update(format!("{mesh_instance_stride:?}/{mesh_instance_uniform_scaling}/{mesh_instance_max_count:?}").as_bytes());
            h.update(&(effective_uav_formats.len() as u64).to_le_bytes());
            for (reg, fmt) in &effective_uav_formats {
                h.update(&reg.to_le_bytes());
                h.update(&(fmt.len() as u64).to_le_bytes());
                h.update(fmt.as_bytes());
            }
            h.finalize().to_hex().to_string()
        };
        let index_path = if has_rw_texture && !uav_formats.is_empty() {
            uav_pre_path.as_deref()
        } else {
            empty_pre_path.as_deref()
        };
        let cached = cache_dir.as_ref().map(|d| d.join(format!("{hash}.json")));
        if let Some(path) = &cached
            && let Ok(text) = std::fs::read_to_string(path)
            && let Ok(compiled) = serde_json::from_str::<Compiled>(&text)
        {
            if let Some(pre) = index_path {
                precache::write_json(
                    pre,
                    &precache::CachedGraphicsIndex {
                        deps: deps.into_deps(),
                        compiled_hash: hash,
                        has_rw_texture,
                    },
                );
            }
            let compiled = Arc::new(compiled);
            if let Some(ek) = effective_key {
                self.memory.insert(ek, compiled.clone());
            }
            self.memory.insert(key, compiled.clone());
            return Ok(compiled);
        }

        let mut compiled = if has_extra_stages {
            let opengl_spv = self.settings.opengl_shading_language;
            // Neither OpenGL Core (bottom-up RT, gl_Position.y unflipped) nor Vulkan (wgpu's
            // negative-height viewport already maps WebGPU Y-up NDC to Vulkan's Y-down framebuffer,
            // matching `fit::ClipSpace::Renderer`) should invert clip-space Y.
            let vertex_spv = self.glslang_stage(
                &vertex_source,
                shaderc::ShaderKind::Vertex,
                &vertex_entry,
                &program.file,
                opengl_spv,
            )?;
            let hull_spv = match (hull_pp.as_ref(), hull_entry.as_deref()) {
                (Some(pp), Some(entry)) => Some((
                    self.glslang_stage(
                        &pp.text,
                        shaderc::ShaderKind::TessControl,
                        entry,
                        &program.file,
                        opengl_spv,
                    )?,
                    entry,
                    pp.text.as_str(),
                )),
                _ => None,
            };
            let domain_spv = match (domain_pp.as_ref(), domain_entry.as_deref()) {
                (Some(pp), Some(entry)) => Some((
                    self.glslang_stage(
                        &pp.text,
                        shaderc::ShaderKind::TessEvaluation,
                        entry,
                        &program.file,
                        opengl_spv,
                    )?,
                    entry,
                )),
                _ => None,
            };
            let geometry_spv = match (geometry_pp.as_ref(), geometry_entry.as_deref()) {
                (Some(pp), Some(entry)) => Some((
                    self.glslang_stage(
                        &pp.text,
                        shaderc::ShaderKind::Geometry,
                        entry,
                        &program.file,
                        opengl_spv,
                    )?,
                    entry,
                )),
                _ => None,
            };
            let fragment_spv = self.glslang_stage(
                &fragment_source,
                shaderc::ShaderKind::Fragment,
                &fragment_entry,
                &program.file,
                opengl_spv,
            )?;
            let mut all_uav_regs = uav_registers(&vertex_source);
            for pp in [&hull_pp, &domain_pp, &geometry_pp].into_iter().flatten() {
                all_uav_regs.extend(uav_registers(&pp.text));
            }
            all_uav_regs.extend(uav_registers(&fragment_source));
            stages::fit_stages(
                (&vertex_spv, &vertex_entry),
                hull_spv.as_ref().map(|(w, e, s)| (w.as_slice(), *e, *s)),
                domain_spv.as_ref().map(|(w, e)| (w.as_slice(), *e)),
                geometry_spv.as_ref().map(|(w, e)| (w.as_slice(), *e)),
                (&fragment_spv, &fragment_entry),
                &all_uav_regs,
                &effective_uav_formats,
                self.settings.device.named_samplers(),
                opengl_spv,
            )?
        } else {
            let (vertex_spv, fragment_spv) = rayon::join(
                || {
                    self.glslang(
                        &vertex_source,
                        shaderc::ShaderKind::Vertex,
                        &vertex_entry,
                        &program.file,
                    )
                },
                || {
                    self.glslang(
                        &fragment_source,
                        shaderc::ShaderKind::Fragment,
                        &fragment_entry,
                        &program.file,
                    )
                },
            );
            let vertex_spv = vertex_spv?;
            let fragment_spv = fragment_spv?;
            fit::fit(
                &vertex_spv,
                &fragment_spv,
                &uav_registers(&fragment_source),
                &effective_uav_formats,
                fit::ClipSpace::of(self.settings.device.conventions()),
                self.settings.device.named_samplers(),
                self.settings.opengl_shading_language,
            )?
        };
        compiled.keywords = selected;
        compiled.framebuffer_fetch = framebuffer_fetch;
        compiled.instanced_properties = instanced_properties;
        compiled.mesh_instance_stride = mesh_instance_stride;
        compiled.mesh_instance_uniform_scaling = mesh_instance_uniform_scaling;
        compiled.mesh_instance_max_count = mesh_instance_max_count;
        if let Some(path) = &cached {
            if let Some(dir) = path.parent() {
                let _ = std::fs::create_dir_all(dir);
            }
            let temp = path.with_extension(format!("{}.tmp", std::process::id()));
            if std::fs::write(&temp, serde_json::to_vec(&compiled)?).is_ok() {
                let _ = std::fs::rename(&temp, path);
                if let Some(pre) = index_path {
                    precache::write_json(
                        pre,
                        &precache::CachedGraphicsIndex {
                            deps: deps.into_deps(),
                            compiled_hash: hash,
                            has_rw_texture,
                        },
                    );
                }
            }
        }
        let compiled = Arc::new(compiled);
        if let Some(ek) = effective_key {
            self.memory.insert(ek, compiled.clone());
        }
        self.memory.insert(key, compiled.clone());
        Ok(compiled)
    }

    fn defines(
        &self,
        program: &Program,
        keywords: &[String],
        instancing_options: &[String],
        variant: &targets::Variant,
        linear: bool,
        stage: &str,
    ) -> Vec<(String, String)> {
        let mut d: Vec<(String, String)> = [
            (self.settings.device.shader_api(), "1"),
            ("UNITY_COMPILER_HLSL", "1"),
            ("UNITY_COMPILER_HLSLCC", "1"),
            ("UNITY_ENABLE_REFLECTION_BUFFERS", "1"),
        ]
        .iter()
        .map(|(k, v)| (k.to_string(), v.to_string()))
        .collect();
        d.extend(
            self.settings
                .platform_defines
                .iter()
                .map(|k| (k.clone(), "1".to_string())),
        );
        if self
            .settings
            .platform_defines
            .iter()
            .any(|k| k == FRAMEBUFFER_FETCH_AVAILABLE)
        {
            d.push((FRAMEBUFFER_FETCH_ENABLED.into(), "1".into()));
        }
        d.extend(variant.defines());
        d.push((
            "UNITY_VERSION".into(),
            self.settings.unity_version.to_string(),
        ));
        d.push((stage.into(), "1".into()));
        if !linear {
            d.push(("UNITY_COLORSPACE_GAMMA".into(), "1".into()));
        }
        if let Some(mode) = &program.light_mode {
            let pass = match mode.to_ascii_lowercase().as_str() {
                "forwardbase" => Some("UNITY_PASS_FORWARDBASE"),
                "forwardadd" => Some("UNITY_PASS_FORWARDADD"),
                "shadowcaster" => Some("UNITY_PASS_SHADOWCASTER"),
                "deferred" => Some("UNITY_PASS_DEFERRED"),
                "meta" => Some("UNITY_PASS_META"),
                "prepassbase" => Some("UNITY_PASS_PREPASSBASE"),
                "prepassfinal" => Some("UNITY_PASS_PREPASSFINAL"),
                _ => None,
            };
            if let Some(pass) = pass {
                d.push((pass.into(), "1".into()));
            }
        }
        for k in keywords {
            d.push((k.clone(), "1".into()));
        }
        if keywords.iter().any(|k| k == GPU_INSTANCING_BATCH) {
            d.push((
                "UNITY_FORCE_MAX_INSTANCE_COUNT".into(),
                GPU_INSTANCING_MAX_COUNT.to_string(),
            ));
            // Match Unity's `UnityInstancing` headers for `#pragma instancing_options`:
            // `nomatrices` keeps `unity_ObjectToWorld` per-draw instead of indexing a matrix
            // array; `assumeuniformscaling` omits `unity_WorldToObjectArray` and enables direct
            // uniform-scale normal transforms.
            if instancing_options.iter().any(|o| o == "nomatrices") {
                d.push(("UNITY_DONT_INSTANCE_OBJECT_MATRICES".into(), "1".into()));
            }
            if instancing_options
                .iter()
                .any(|o| o == "assumeuniformscaling")
            {
                d.push(("UNITY_ASSUME_UNIFORM_SCALING".into(), "1".into()));
            }
        }
        d
    }

    fn preprocess(
        &self,
        program: &Program,
        defines: &[(String, String)],
    ) -> Result<preprocess::Output> {
        self.preprocess_tracked(program, defines, None)
    }

    pub(crate) fn preprocess_tracked(
        &self,
        program: &Program,
        defines: &[(String, String)],
        deps: Option<&mut precache::DepRecorder>,
    ) -> Result<preprocess::Output> {
        self.preprocess_with_options_tracked(program, defines, false, false, false, deps)
    }

    pub(crate) fn preprocess_pragmas_only_tracked(
        &self,
        program: &Program,
        defines: &[(String, String)],
        deps: Option<&mut precache::DepRecorder>,
    ) -> Result<preprocess::Output> {
        self.preprocess_with_options_tracked(program, defines, false, false, true, deps)
    }

    fn preprocess_stage_tracked(
        &self,
        program: &Program,
        defines: &[(String, String)],
        opengl_tex_macros: bool,
        deps: Option<&mut precache::DepRecorder>,
    ) -> Result<preprocess::Output> {
        self.preprocess_with_options_tracked(
            program,
            defines,
            false,
            opengl_tex_macros,
            false,
            deps,
        )
    }

    fn preprocess_with_options_tracked(
        &self,
        program: &Program,
        defines: &[(String, String)],
        defer_errors: bool,
        opengl_tex_macros: bool,
        pragmas_only: bool,
        deps: Option<&mut precache::DepRecorder>,
    ) -> Result<preprocess::Output> {
        self.preprocess_runs
            .fetch_add(1, std::sync::atomic::Ordering::Relaxed);
        let includes = &self.settings.includes;
        let include_cache = &self.include_cache;
        let root = program.file.parent();
        let replay = defines.iter().any(|(k, _)| k == MESH_INSTANCE_REPLAY);
        let tracked = std::cell::RefCell::new(deps);
        let resolve = |dir: Option<&Path>, name: &str| {
            let (path, parsed) = {
                let mut guard = tracked.borrow_mut();
                resolve_include_parsed(
                    includes,
                    include_cache,
                    root,
                    dir,
                    name,
                    guard.as_deref_mut(),
                )?
            };
            // The instancing library, built-in or the render pipelines', is read without
            // instancing (its instanced properties are plain per-draw uniforms), then the
            // replay's instance ID macros follow.
            let srp = name.ends_with("/UnityInstancing.hlsl");
            let parsed = if replay && (name == "UnityInstancing.cginc" || srp) {
                let any = if srp { SRP_INSTANCE_MACROS } else { "" };
                include_cache.get_replay_wrapped(&path, &parsed.hash, srp, |text| {
                    format!(
                        "#ifndef UNBOUND_REPLAY_INSTANCING_INCLUDED\n#define UNBOUND_REPLAY_INSTANCING_INCLUDED\n#undef INSTANCING_ON\n{text}\n{MESH_INSTANCE_MACROS}{any}\n#endif\n"
                    )
                })?
            } else {
                parsed
            };
            Some((path, parsed))
        };
        let mut pp = preprocess::Preprocessor::new_parsed(&resolve);
        if defer_errors {
            pp.defer_errors();
        }
        if pragmas_only {
            pp.pragmas_only();
        }
        if self.settings.device.subpass_inputs() {
            for definition in FRAMEBUFFER_INPUT_MACROS {
                pp.provide(definition)?;
            }
        }
        for (k, v) in defines {
            pp.define(k, v);
        }
        if self.settings.device.coarse_derivatives() {
            pp.define("ddx", "ddx_coarse");
            pp.define("ddy", "ddy_coarse");
            // `fwidth` is `abs(ddx(x)) + abs(ddy(x))`, which Shader Model 5 compiles from the same
            // coarse derivatives (it has no instruction of its own).
            pp.provide(COARSE_FWIDTH)?;
        }
        let mut source = if opengl_tex_macros {
            let mut s = String::with_capacity(
                SAMPLERS_HEAD.len() + SAMPLERS_TEX_MACROS_OPENGL.len() + SAMPLERS_TAIL.len(),
            );
            s.push_str(SAMPLERS_HEAD);
            s.push_str(SAMPLERS_TEX_MACROS_OPENGL);
            s.push('\n');
            s.push_str(SAMPLERS_TAIL);
            s
        } else {
            String::from(SAMPLERS)
        };
        if self.settings.device.compiler_precision_types() {
            source.push_str(PRECISION_TYPES);
        }
        // As the Editor's: `UnityObjectToClipPos` works in a CG program (or its CGINCLUDE) that
        // includes nothing, `UnityObjectToWorldNormal` (UnityCG) does not (measured, 6000.0).
        if program.cg {
            source.push_str(
                "#include \"HLSLSupport.cginc\"\n#include \"UnityShaderVariables.cginc\"\n\
                 #include \"UnityShaderUtilities.cginc\"\n",
            );
        }
        // The program's own lines start after a marker, so errors can name them.
        source.push_str(&program.source);
        let mut out = pp
            .run(&source, Some(&program.file))
            .with_context(|| format!("preprocessing {}", program.file.display()))?;
        // With fetch enabled HLSLSupport renames color semantics: every reader of the text
        // (surface analysis, the compilers) gets them by their usual names.
        if defines.iter().any(|(k, _)| k == FRAMEBUFFER_FETCH_ENABLED) {
            out.text = fetch::semantics(&out.text);
        }
        // UnityInstancing declares empty `UnityInstancing_PerDraw*` struct-array cbuffers when
        // options such as `nomatrices` or `nolightmap` disable all fields in a block; glslang
        // emits such empty block arrays without `ArrayStride`, failing SPIR-V validation.
        if defines.iter().any(|(k, _)| k == GPU_INSTANCING_BATCH) {
            out.text = strip_empty_instancing_cbuffers(out.text);
        }
        Ok(out)
    }

    fn glslang(
        &self,
        source: &str,
        kind: shaderc::ShaderKind,
        entry: &str,
        file: &Path,
    ) -> Result<Vec<u32>> {
        self.glslang_stage(source, kind, entry, file, false)
    }

    fn glslang_stage(
        &self,
        source: &str,
        kind: shaderc::ShaderKind,
        entry: &str,
        file: &Path,
        opengl_spv: bool,
    ) -> Result<Vec<u32>> {
        let mut o = shaderc::CompileOptions::new().context("glslang options")?;
        o.set_source_language(shaderc::SourceLanguage::HLSL);
        o.set_auto_bind_uniforms(true);
        o.set_auto_map_locations(true);
        o.set_hlsl_functionality1(true);
        o.set_hlsl_io_mapping(true);
        // Names survive (textures and uniforms are matched by name); drivers optimize anyway.
        o.set_optimization_level(shaderc::OptimizationLevel::Zero);
        if opengl_spv {
            o.set_target_env(
                shaderc::TargetEnv::OpenGL,
                shaderc::EnvVersion::OpenGL4_5 as u32,
            );
            o.set_auto_combined_image_sampler(true);
        } else {
            o.set_target_env(
                shaderc::TargetEnv::Vulkan,
                shaderc::EnvVersion::Vulkan1_1 as u32,
            );
        }
        o.set_suppress_warnings();
        // Before either compile: glslang folds an integer literal cast to a float matrix into
        // another constant from one compile to the next ([`matrix_casts`]).
        let source_cow = matrix_casts::matrix_literal_casts(source);
        let source = source_cow.as_ref();
        let name = file
            .file_name()
            .map_or("shader".into(), |n| n.to_string_lossy().to_string());
        // Macros expanded once: skip shaderc's C++ preprocessor when our preprocessor already
        // stripped comments, line continuations, and non-`#pragma` directives.
        let did_shaderc_preprocess = needs_shaderc_preprocess(source);
        let expanded: std::borrow::Cow<'_, str> = if did_shaderc_preprocess {
            std::borrow::Cow::Owned(
                self.compiler
                    .preprocess(source, &name, entry, Some(&o))
                    .map_err(|e| anyhow!("{}: {e}", stage_name(kind)))?
                    .as_text(),
            )
        } else {
            std::borrow::Cow::Borrowed(source)
        };
        // The rewrite with the first scope of `inout` parameters, then, for a program glslang
        // still rejects, with the second ([`inout_parameters::Scope`]): a program that compiles
        // with the first compiles as it did before the second existed. When glslang reports a
        // missing overload for a user-defined function, retry with truncating wrapper overloads
        // ([`truncating_overloads`]) before failing.
        let compile_with_truncation = |src: &str, err: &shaderc::Error| {
            let missing = truncating_overloads::missing_overload_names(&err.to_string());
            if missing.is_empty() {
                return None;
            }
            let widened = truncating_overloads::add_truncating_overloads(src, &missing);
            if widened == src {
                return None;
            }
            self.compiler
                .compile_into_spirv(&widened, kind, &name, entry, Some(&o))
                .ok()
        };
        let handle_fixed_error =
            |fixed: &str, e: shaderc::Error| -> Result<shaderc::CompilationArtifact> {
                if let Some(artifact) = compile_with_truncation(fixed, &e) {
                    return Ok(artifact);
                }
                let all = fxc_compatible_detail(&expanded, inout_parameters::Scope::All).text;
                if all.as_ref() == fixed {
                    dump_failed(fixed, &name, kind);
                    return Err(anyhow!("{}: {e}", stage_name(kind)));
                }
                self.compiler
                .compile_into_spirv(&all, kind, &name, entry, Some(&o))
                .or_else(|retried| {
                    if let Some(artifact) = compile_with_truncation(&all, &retried) {
                        return Ok(artifact);
                    }
                    dump_failed(fixed, &name, kind);
                    dump_failed(&all, &format!("{name}.inout"), kind);
                    Err(anyhow!(
                        "{}: {e}; with every scalar and vector `inout` parameter split: {retried}",
                        stage_name(kind)
                    ))
                })
            };
        let fixed_bools = fxc_compatible_detail(&expanded, inout_parameters::Scope::Bools);
        let fixed_is_same_as_source =
            !did_shaderc_preprocess && matches!(fixed_bools.text, std::borrow::Cow::Borrowed(_));
        let prefer_fixed = fixed_bools.must_rewrite || fixed_bools.has_rw_texture_member;
        let artifact = if fixed_bools.crashes {
            self.compiler
                .compile_into_spirv(&fixed_bools.text, kind, &name, entry, Some(&o))
                .or_else(|e| handle_fixed_error(&fixed_bools.text, e))?
        } else if prefer_fixed {
            match self
                .compiler
                .compile_into_spirv(&fixed_bools.text, kind, &name, entry, Some(&o))
                .or_else(|e| handle_fixed_error(&fixed_bools.text, e))
            {
                Ok(artifact) => artifact,
                Err(fixed_err) => self
                    .compiler
                    .compile_into_spirv(source, kind, &name, entry, Some(&o))
                    .map_err(|_| fixed_err)?,
            }
        } else if fixed_is_same_as_source {
            self.compiler
                .compile_into_spirv(source, kind, &name, entry, Some(&o))
                .or_else(|e| handle_fixed_error(source, e))?
        } else {
            match self
                .compiler
                .compile_into_spirv(source, kind, &name, entry, Some(&o))
            {
                Ok(artifact) => artifact,
                // Code FXC (Unity's compiler) accepts and glslang does not: compile again with
                // the macros expanded and those constructs rewritten.
                Err(_) => self
                    .compiler
                    .compile_into_spirv(&fixed_bools.text, kind, &name, entry, Some(&o))
                    .or_else(|e| handle_fixed_error(&fixed_bools.text, e))?,
            }
        };
        Ok(artifact.as_binary().to_vec())
    }

    /// Collects compiler diagnostics (unrecognized `#pragma` warnings and preprocess/HLSL compile
    /// errors) for a shader pass's default variant without running naga translation or disk caching.
    pub fn check_program(&mut self, program: &Program, linear: bool) -> Vec<Diagnostic> {
        let mut out = Vec::new();
        let discovered = match self.discover_output(program, linear) {
            Ok(pp) => pp,
            Err(e) => {
                let text = format!("{e:#}");
                let line = self.extract_preprocess_line(&text, &program.source, program.cg);
                out.push(Diagnostic {
                    message: first_line(&text),
                    details: text,
                    line,
                    is_warning: false,
                });
                return out;
            }
        };
        let preamble = self.source_preamble_lines(program.cg);
        for (raw_line, words) in &discovered.top_pragmas {
            let Some(directive) = words.first().map(String::as_str) else {
                continue;
            };
            if !is_known_unity_pragma(directive) {
                out.push(Diagnostic {
                    message: format!("Unrecognized #pragma directive: {directive}"),
                    details: String::new(),
                    line: raw_line.saturating_sub(preamble).max(1),
                    is_warning: true,
                });
            }
        }
        let key = (program.clone(), linear);
        let pragmas = if let Some(p) = self.pragmas.get(&key) {
            p.clone()
        } else {
            match self.finish_pragmas(key, program, linear, &discovered.pragmas) {
                Ok(p) => p,
                Err(e) => {
                    let text = format!("{e:#}");
                    let line = self.extract_preprocess_line(&text, &program.source, program.cg);
                    out.push(Diagnostic {
                        message: first_line(&text),
                        details: text,
                        line,
                        is_warning: false,
                    });
                    return out;
                }
            }
        };
        if pragmas.unsupported.is_some() {
            return out;
        }
        let selected = pragmas.select(&[]);
        let variant = pragmas
            .requirements
            .variant(&selected, self.settings.device);
        if variant.missing.is_some() {
            return out;
        }
        let stages = [
            (
                pragmas.vertex.as_deref(),
                shaderc::ShaderKind::Vertex,
                "SHADER_STAGE_VERTEX",
            ),
            (
                pragmas.hull.as_deref(),
                shaderc::ShaderKind::TessControl,
                "SHADER_STAGE_HULL",
            ),
            (
                pragmas.domain.as_deref(),
                shaderc::ShaderKind::TessEvaluation,
                "SHADER_STAGE_DOMAIN",
            ),
            (
                pragmas.geometry.as_deref(),
                shaderc::ShaderKind::Geometry,
                "SHADER_STAGE_GEOMETRY",
            ),
            (
                pragmas.fragment.as_deref(),
                shaderc::ShaderKind::Fragment,
                "SHADER_STAGE_FRAGMENT",
            ),
        ];
        for (entry_opt, kind, stage_define) in stages {
            let Some(entry) = entry_opt else {
                continue;
            };
            let defines = self.defines(
                program,
                &selected,
                &pragmas.instancing_options,
                &variant,
                linear,
                stage_define,
            );
            let preprocessed = match self.preprocess(program, &defines) {
                Ok(pp) => pp,
                Err(e) => {
                    let text = format!("{e:#}");
                    let line = self.extract_preprocess_line(&text, &program.source, program.cg);
                    out.push(Diagnostic {
                        message: first_line(&text),
                        details: text,
                        line,
                        is_warning: false,
                    });
                    continue;
                }
            };
            if let Err(e) = self.glslang(&preprocessed.text, kind, entry, &program.file) {
                let text = format!("{e:#}");
                let preamble_lines = self.preamble_line_count(&preprocessed.text, &program.source);
                let raw_line = extract_glslang_line(&text);
                let rel_line = raw_line
                    .map(|l| l.saturating_sub(preamble_lines).max(1))
                    .unwrap_or_else(|| extract_source_line(&text, &program.source));
                out.push(Diagnostic {
                    message: first_line(&text),
                    details: text,
                    line: rel_line,
                    is_warning: false,
                });
            }
        }
        out
    }

    /// Collects preprocess and HLSL compile diagnostics for a `.compute` asset.
    pub fn check_compute(&mut self, program: &compute::ComputeProgram) -> Vec<Diagnostic> {
        let mut out = Vec::new();
        let pragmas = match self.compute_pragmas(program) {
            Ok(p) => p,
            Err(e) => {
                let text = format!("{e:#}");
                let line = self.extract_preprocess_line(&text, &program.source, false);
                out.push(Diagnostic {
                    message: first_line(&text),
                    details: text,
                    line,
                    is_warning: false,
                });
                return out;
            }
        };
        let p = Program {
            file: program.file.clone(),
            source: program.source.clone(),
            cg: false,
            light_mode: None,
        };
        let selected = pragmas.select(&[]);
        for kernel in &pragmas.kernels {
            let mut defines = self.defines(
                &p,
                &selected,
                &[],
                &targets::Variant::COMPUTE,
                true,
                "SHADER_STAGE_COMPUTE",
            );
            defines.extend(kernel.defines.iter().cloned());
            let preprocessed = match self.preprocess(&p, &defines) {
                Ok(pp) => pp,
                Err(e) => {
                    let text = format!("{e:#}");
                    let line = self.extract_preprocess_line(&text, &program.source, false);
                    out.push(Diagnostic {
                        message: first_line(&text),
                        details: text,
                        line,
                        is_warning: false,
                    });
                    continue;
                }
            };
            if let Err(e) = self.glslang(
                &preprocessed.text,
                shaderc::ShaderKind::Compute,
                &kernel.name,
                &program.file,
            ) {
                let text = format!("{e:#}");
                let preamble_lines = self.preamble_line_count(&preprocessed.text, &program.source);
                let raw_line = extract_glslang_line(&text);
                let rel_line = raw_line
                    .map(|l| l.saturating_sub(preamble_lines).max(1))
                    .unwrap_or_else(|| extract_source_line(&text, &program.source));
                out.push(Diagnostic {
                    message: first_line(&text),
                    details: text,
                    line: rel_line,
                    is_warning: false,
                });
            }
        }
        out
    }

    fn preamble_line_count(&self, preprocessed: &str, original: &str) -> u32 {
        let total_pre = preprocessed.lines().count();
        let total_orig = original.lines().count();
        total_pre.saturating_sub(total_orig) as u32
    }

    fn source_preamble_lines(&self, cg: bool) -> u32 {
        let mut count = SAMPLERS.lines().count();
        if self.settings.device.compiler_precision_types() {
            count += PRECISION_TYPES.lines().count();
        }
        if cg {
            count += 3;
        }
        count as u32
    }

    fn extract_preprocess_line(&self, err_text: &str, source: &str, cg: bool) -> u32 {
        let preamble = self.source_preamble_lines(cg);
        if let Some(raw) = extract_glslang_line(err_text) {
            return raw.saturating_sub(preamble).max(1);
        }
        extract_source_line(err_text, source)
    }
}


fn first_line(text: &str) -> String {
    text.lines().next().unwrap_or(text).trim().to_string()
}

fn extract_glslang_line(text: &str) -> Option<u32> {
    // glslang formats errors as `<file>:<line>: error: ...`.
    for line in text.lines() {
        let mut parts = line.split(':');
        let _ = parts.next();
        for seg in parts {
            let trimmed = seg.trim();
            if !trimmed.is_empty() && trimmed.chars().all(|c| c.is_ascii_digit()) {
                if let Ok(n) = trimmed.parse::<u32>()
                    && n > 0
                {
                    return Some(n);
                }
            }
        }
    }
    None
}

fn extract_source_line(err_text: &str, source: &str) -> u32 {
    if let Some(n) = extract_glslang_line(err_text) {
        return n;
    }
    // Match missing `#include "..."` or `#error` directive directly in source.
    if let Some(start) = err_text.find('`')
        && let Some(end) = err_text[start + 1..].find('`')
    {
        let needle = &err_text[start + 1..start + 1 + end];
        if !needle.is_empty() {
            for (idx, line) in source.lines().enumerate() {
                if line.contains(needle) {
                    return (idx + 1) as u32;
                }
            }
        }
    }
    for (idx, line) in source.lines().enumerate() {
        let t = line.trim_start();
        if t.starts_with("#error") || t.starts_with("#include") {
            return (idx + 1) as u32;
        }
    }
    1
}

fn is_known_unity_pragma(directive: &str) -> bool {
    matches!(
        directive,
        "vertex"
            | "fragment"
            | "geometry"
            | "hull"
            | "domain"
            | "raytracing"
            | "surface"
            | "kernel"
            | "target"
            | "require"
            | "only_renderers"
            | "exclude_renderers"
            | "skip_variants"
            | "instancing_options"
            | "enable_cbuffer"
            | "enable_d3d11_debug_symbols"
            | "prefer_hlslcc"
            | "use_dxc"
            | "debug"
            | "editor_sync_compilation"
            | "fragmentoption"
            | "hardware_tier_variants"
            | "dynamic_branch"
            | "no_explicit_bindings"
            | "warning"
            | "disable_fastmath"
            | "disable_optimizations"
            | "argument"
            | "pack_matrix"
            | "unroll"
            | "loop"
            | "branch"
            | "flatten"
            | "call"
            | "forcecase"
            | "fastopt"
            | "once"
            | "glsl"
            | "nolightmap"
            | "nofog"
            | "noambient"
            | "novertexlights"
            | "noselfshadow"
            | "addshadow"
            | "fullforwardshadows"
            | "exclude_path"
            | "multi_compile"
            | "shader_feature"
            | "shader_feature_local"
            | "multi_compile_local"
            | "multi_compile_fog"
            | "multi_compile_instancing"
            | "multi_compile_fwdbase"
            | "multi_compile_fwdbase_fullshadows"
            | "multi_compile_fwdadd"
            | "multi_compile_fwdadd_fullshadows"
            | "multi_compile_shadowcaster"
            | "multi_compile_prepassfinal"
            | "multi_compile_particles"
            | "multi_compile_fragment"
            | "multi_compile_vertex"
            | "multi_compile_local_fragment"
            | "multi_compile_local_vertex"
            | "shader_feature_fragment"
            | "shader_feature_vertex"
            | "shader_feature_local_fragment"
            | "shader_feature_local_vertex"
            | "dynamic_branch_local"
            | "dynamic_branch_vertex"
            | "dynamic_branch_fragment"
            | "dynamic_branch_local_vertex"
            | "dynamic_branch_local_fragment"
    ) || directive.starts_with("multi_compile")
        || directive.starts_with("shader_feature")
        || directive.starts_with("dynamic_branch")
        || directive.starts_with("hlslcc_")
}

/// The UAV registers a program declares (`name : register(uN)`), by name: glslang's bindings do
/// not tell a declared register from one it assigned.
fn uav_registers(source: &str) -> HashMap<String, u32> {
    let mut found = HashMap::new();
    for (at, _) in source.match_indices("register") {
        let before = source[..at].trim_end();
        let Some(before) = before.strip_suffix(':') else {
            continue;
        };
        let before = before.trim_end();
        let start = before
            .rfind(|c: char| !(c.is_ascii_alphanumeric() || c == '_'))
            .map_or(0, |i| i + 1);
        let name = &before[start..];
        let after = source[at + "register".len()..].trim_start();
        let Some(after) = after.strip_prefix('(') else {
            continue;
        };
        let Some(digits) = after.trim_start().strip_prefix('u') else {
            continue;
        };
        let end = digits
            .find(|c: char| !c.is_ascii_digit())
            .unwrap_or(digits.len());
        if let (false, Ok(register)) = (name.is_empty(), digits[..end].parse()) {
            found.insert(name.to_string(), register);
        }
    }
    found
}

/// With `UNBOUND_SHADER_DUMP` set to a directory, writes a program glslang rejected there (the
/// error lines number it).
fn dump_failed(source: &str, name: &str, kind: shaderc::ShaderKind) {
    let Some(dir) = std::env::var_os("UNBOUND_SHADER_DUMP") else {
        return;
    };
    let dir = PathBuf::from(dir);
    let _ = std::fs::create_dir_all(&dir);
    let path = dir.join(format!(
        "{name}.{}.hlsl",
        stage_name(kind).replace(' ', "-")
    ));
    if std::fs::write(&path, source).is_ok() {
        tracing::info!("wrote the failed program to {}", path.display());
    }
}

/// The precision texture and sampler type names on devices where Unity's compiler provides
/// them (`GraphicsDevice::compiler_precision_types`): plain types, as `HLSLSupport.cginc`
/// defines them elsewhere (`UNITY_DECLARE_SHADOWMAP` declares a `Texture2D_float`).
const PRECISION_TYPES: &str = r#"
#define sampler1D_half sampler1D
#define sampler1D_float sampler1D
#define sampler3D_half sampler3D
#define sampler3D_float sampler3D
#define Texture2D_half Texture2D
#define Texture2D_float Texture2D
#define Texture2DArray_half Texture2DArray
#define Texture2DArray_float Texture2DArray
#define Texture2DMS_half Texture2DMS
#define Texture2DMS_float Texture2DMS
#define TextureCube_half TextureCube
#define TextureCube_float TextureCube
#define TextureCubeArray_half TextureCubeArray
#define TextureCubeArray_float TextureCubeArray
#define Texture3D_half Texture3D
#define Texture3D_float Texture3D
"#;

/// `fwidth` from coarse derivatives (see [`unbound_graphics::GraphicsDevice::coarse_derivatives`]).
const COARSE_FWIDTH: &str = "fwidth(x) (abs(ddx_coarse(x)) + abs(ddy_coarse(x)))";

/// Framebuffer inputs on devices where the render pipelines read them as subpass inputs
/// (`GraphicsDevice::subpass_inputs`): Unbound reads each as its input attachment's texture,
/// `_UnityFBInput<idx>` at the fragment's pixel, as the Core RP library declares them where
/// there are no subpass inputs. The render pass binds input `idx` of a subpass there
/// (`RenderPasses` on the managed side). The `_X_` macros from `TextureXR.hlsl` and URP's
/// `Core.hlsl` delegate to the same 2D definitions so Metal's fallback does not declare a
/// `Texture2DMSArray` and `LOAD_FRAMEBUFFER_INPUT_X_MS` passes its coordinate argument through.
const FRAMEBUFFER_INPUT_MACROS: &[&str] = &[
    "FRAMEBUFFER_INPUT_FLOAT(idx) TEXTURE2D_FLOAT(_UnityFBInput##idx); float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_HALF(idx) TEXTURE2D_HALF(_UnityFBInput##idx); float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_INT(idx) TEXTURE2D_INT(_UnityFBInput##idx); float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_UINT(idx) TEXTURE2D_UINT(_UnityFBInput##idx); float4 _UnityFBInput##idx##_TexelSize",
    "LOAD_FRAMEBUFFER_INPUT(idx, v2fvertexname) _UnityFBInput##idx.Load(uint3(v2fvertexname.xy, 0))",
    "FRAMEBUFFER_INPUT_FLOAT_MS(idx) Texture2DMS<float4> _UnityFBInput##idx; float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_HALF_MS(idx) Texture2DMS<float4> _UnityFBInput##idx; float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_INT_MS(idx) Texture2DMS<int4> _UnityFBInput##idx; float4 _UnityFBInput##idx##_TexelSize",
    "FRAMEBUFFER_INPUT_UINT_MS(idx) Texture2DMS<uint4> _UnityFBInput##idx; float4 _UnityFBInput##idx##_TexelSize",
    "LOAD_FRAMEBUFFER_INPUT_MS(idx, sampleIdx, v2fvertexname) _UnityFBInput##idx.Load(uint2(v2fvertexname.xy), sampleIdx)",
    "FRAMEBUFFER_INPUT_X_FLOAT(idx) FRAMEBUFFER_INPUT_FLOAT(idx)",
    "FRAMEBUFFER_INPUT_X_HALF(idx) FRAMEBUFFER_INPUT_HALF(idx)",
    "FRAMEBUFFER_INPUT_X_INT(idx) FRAMEBUFFER_INPUT_INT(idx)",
    "FRAMEBUFFER_INPUT_X_UINT(idx) FRAMEBUFFER_INPUT_UINT(idx)",
    "LOAD_FRAMEBUFFER_INPUT_X(idx, v2fvertexname) LOAD_FRAMEBUFFER_INPUT(idx, v2fvertexname)",
    "LOAD_FRAMEBUFFER_X_INPUT(idx, v2fvertexname) LOAD_FRAMEBUFFER_INPUT(idx, v2fvertexname)",
    "FRAMEBUFFER_INPUT_X_FLOAT_MS(idx) FRAMEBUFFER_INPUT_FLOAT_MS(idx)",
    "FRAMEBUFFER_INPUT_X_HALF_MS(idx) FRAMEBUFFER_INPUT_HALF_MS(idx)",
    "FRAMEBUFFER_INPUT_X_INT_MS(idx) FRAMEBUFFER_INPUT_INT_MS(idx)",
    "FRAMEBUFFER_INPUT_X_UINT_MS(idx) FRAMEBUFFER_INPUT_UINT_MS(idx)",
    "LOAD_FRAMEBUFFER_INPUT_X_MS(idx, sampleIdx, v2fvertexname) LOAD_FRAMEBUFFER_INPUT_MS(idx, sampleIdx, v2fvertexname)",
];

/// Expanded HLSL rewritten where FXC is more lenient than glslang: overloads that differ only in
/// `half`/minimum precision types (one stays), empty member declarations (`;;` in a struct or
/// cbuffer, left by macros), namespaces and member functions defined outside their struct
/// ([`scopes`]), half literals (`1.0h`, which glslang types as 16-bit floats that mix with no
/// integer; `half` is `float` on desktop), buffers held in structs ([`buffer_members`]) or passed to functions
/// with their counters ([`buffer_parameters`]), matrix
/// swizzles of several elements ([`matrix_swizzles`]), `frexp` and `ldexp` ([`exponents`]),
/// arguments converted to scalar and vector `inout` parameters ([`inout_parameters`]),
/// functions declared to return a `const` value ([`plain_returns`]), structs declared without
/// members ([`empty_structs`]).
/// Whether `source` still contains comments, line continuations, or preprocessor directives
/// other than `#pragma` (such as raw HLSL passed directly in tests) and therefore needs
/// shaderc's C++ preprocessor before FXC-compatibility rewrites.
fn needs_shaderc_preprocess(source: &str) -> bool {
    if source.contains("__LINE__")
        || source.contains("__FILE__")
        || source.contains("__VERSION__")
        || source.contains("GL_")
    {
        return true;
    }
    let bytes = source.as_bytes();
    let mut line_start = true;
    let mut i = 0usize;
    while i < bytes.len() {
        let b = bytes[i];
        if b == b'\n' {
            line_start = true;
            i += 1;
            continue;
        }
        if b == b'\\' && matches!(bytes.get(i + 1), Some(b'\n' | b'\r')) {
            return true;
        }
        if b == b'/' && matches!(bytes.get(i + 1), Some(b'/' | b'*')) {
            return true;
        }
        if line_start {
            if b.is_ascii_whitespace() {
                i += 1;
                continue;
            }
            line_start = false;
            if b == b'#' {
                let rest = source[i + 1..].trim_start_matches([' ', '\t']);
                let is_pragma = rest
                    .strip_prefix("pragma")
                    .is_some_and(|after| after.is_empty() || !is_ident_byte(after.as_bytes()[0]));
                if !is_pragma {
                    return true;
                }
            }
        }
        i += 1;
    }
    false
}

struct FxcRewrite<'a> {
    text: std::borrow::Cow<'a, str>,
    /// True when a pass modified a construct that glslang rejects or miscompiles without the
    /// rewrite, so compiling the rewritten source first avoids a wasted failing compile.
    must_rewrite: bool,
    /// True when the program calls `frexp` or splits a scalar `inout bool` parameter (glslang can
    /// crash the process on either, so raw compilation must never be attempted).
    crashes: bool,
    /// True when any top-level struct declares a storage-texture (`RWTexture*`) member.
    has_rw_texture_member: bool,
}

fn fxc_compatible_detail<'a>(source: &'a str, inout: inout_parameters::Scope) -> FxcRewrite<'a> {
    use std::borrow::Cow;
    let mut text = Cow::Borrowed(source);
    let mut toks: Option<Vec<scopes::Token>> = None;
    let mut must_rewrite = false;
    let mut crashes = false;

    if text.contains("inout") && (inout == inout_parameters::Scope::All || text.contains("bool")) {
        let t = toks.get_or_insert_with(|| scopes::tokens(&text));
        if let Some(next) = inout_parameters::inout_parameters_with_tokens(&text, t, inout) {
            text = Cow::Owned(next);
            toks = None;
            must_rewrite = true;
            if inout == inout_parameters::Scope::Bools {
                crashes = true;
            }
        }
    }
    must_rewrite |= scopes::flatten_scopes_with_tokens(&mut text, &mut toks);
    if text.contains("struct") {
        let t = toks.get_or_insert_with(|| scopes::tokens(&text));
        if let Some(next) = opaque_members::opaque_members_with_tokens(&text, t) {
            text = Cow::Owned(next);
            toks = None;
            must_rewrite = true;
        }
    }
    if text.contains("const") {
        let t = toks.get_or_insert_with(|| scopes::tokens(&text));
        if let Some(next) = plain_returns_with_tokens(&text, t) {
            text = Cow::Owned(next);
            toks = None;
        }
    }
    if text.contains("StructuredBuffer") {
        let t = toks.get_or_insert_with(|| scopes::tokens(&text));
        if let Some(next) = buffer_parameters::buffer_parameters_with_tokens(&text, t) {
            text = Cow::Owned(next);
            toks = None;
            must_rewrite = true;
        }
    }
    drop(toks);

    macro_rules! apply_cow {
        ($func:path, $required:expr) => {
            if let Cow::Owned(next) = $func(&text) {
                text = Cow::Owned(next);
                if $required {
                    must_rewrite = true;
                }
            }
        };
    }

    let (exp_out, calls_frexp) = exponents::exponent_calls_detail(&text);
    if calls_frexp {
        crashes = true;
    }
    if let Cow::Owned(next) = exp_out {
        text = Cow::Owned(next);
        must_rewrite = true;
    }
    apply_cow!(matrix_swizzles::matrix_swizzles_cow, true);
    apply_cow!(half_literals_cow, false);
    apply_cow!(drop_duplicate_overloads_cow, true);
    apply_cow!(drop_empty_declarations_cow, false);
    apply_cow!(rename_type_semantics_cow, true);
    apply_cow!(flat_bool_varyings_cow, true);
    apply_cow!(constructor_statements_cow, true);
    apply_cow!(writable_globals_cow, true);
    let (bm_out, has_rw_texture_member) = buffer_members::buffer_members_detail(&text);
    if let Cow::Owned(next) = bm_out {
        text = Cow::Owned(next);
        must_rewrite = true;
    }
    apply_cow!(empty_structs::empty_structs_cow, false);
    FxcRewrite {
        text,
        must_rewrite,
        crashes,
        has_rw_texture_member,
    }
}

#[cfg(test)]
fn fxc_compatible(source: &str, inout: inout_parameters::Scope) -> String {
    fxc_compatible_detail(source, inout).text.into_owned()
}

/// Functions declared to return a `const` value (`const StripData GetStripData(uint i) {..}`,
/// the Visual Effect Graph's strip helpers) without the qualifier. To FXC it says nothing of a
/// value returned by copy; glslang takes a call of such a function for a constant expression,
/// and rejects `const StripData data = GetStripData(i);` as a constant of another type.
fn plain_returns_with_tokens(source: &str, toks: &[scopes::Token]) -> Option<String> {
    use scopes::{Kind, edit, matching, text};
    let word = |k: usize| {
        toks.get(k)
            .filter(|t| t.kind == Kind::Word)
            .map(|t| text(source, t))
    };
    let punct = |k: usize| {
        toks.get(k)
            .filter(|t| t.kind == Kind::Punct)
            .map(|t| text(source, t))
    };
    let mut removed = Vec::new();
    for (k, t) in toks.iter().enumerate() {
        // `const Type name(parameters)` outside any braces, then a body, `;` or a semantic.
        if t.depth != 0
            || word(k) != Some("const")
            || word(k + 1).is_none()
            || word(k + 2).is_none()
        {
            continue;
        }
        if punct(k + 3) != Some("(") {
            continue;
        }
        let Some(close) = matching(source, toks, k + 3) else {
            continue;
        };
        if matches!(punct(close + 1), Some("{" | ";" | ":")) {
            removed.push(t.start..t.end);
        }
    }
    if removed.is_empty() {
        return None;
    }
    Some(edit(source, removed, Vec::new()))
}

#[cfg(test)]
fn plain_returns(source: &str) -> String {
    if !source.contains("const") {
        return source.to_string();
    }
    let toks = scopes::tokens(source);
    plain_returns_with_tokens(source, &toks).unwrap_or_else(|| source.to_string())
}

/// Float literals with the `h` suffix (`1.0h`) written as plain float literals. FXC reads them as
/// `half`, which is `float` on desktop, so `uint * 1.0h` multiplies as floats; glslang rejects a
/// `uint` times such a literal (URP's `PackMaterialFlags`, in Terrain Lit's passes).
fn half_literals_cow(source: &str) -> std::borrow::Cow<'_, str> {
    let bytes = source.as_bytes();
    let mut out = String::new();
    let mut copied = 0;
    let mut i = 0;
    while i < bytes.len() {
        let b = bytes[i];
        // A number starts with a digit, or a `.` before one, after a non-identifier byte.
        let starts = (b.is_ascii_digit()
            || (b == b'.' && bytes.get(i + 1).is_some_and(u8::is_ascii_digit)))
            && (i == 0 || !is_ident_byte(bytes[i - 1]));
        if !starts {
            i += 1;
            continue;
        }
        let start = i;
        let hex = b == b'0' && matches!(bytes.get(i + 1), Some(b'x' | b'X'));
        let mut fractional = false;
        while i < bytes.len() {
            let c = bytes[i];
            if c.is_ascii_digit() || (hex && c.is_ascii_hexdigit()) || (hex && i == start + 1) {
                i += 1;
            } else if c == b'.' && !hex {
                fractional = true;
                i += 1;
            } else if (c == b'e' || c == b'E') && !hex {
                fractional = true;
                i += 1;
                if matches!(bytes.get(i), Some(b'+' | b'-')) {
                    i += 1;
                }
            } else {
                break;
            }
        }
        let suffixed = !hex
            && matches!(bytes.get(i), Some(b'h' | b'H'))
            && !bytes.get(i + 1).is_some_and(|&c| is_ident_byte(c));
        if suffixed {
            if out.is_empty() {
                out.reserve(source.len());
            }
            out.push_str(&source[copied..i]);
            // `1h` is a float too.
            if !fractional {
                out.push_str(".0");
            }
            i += 1;
            copied = i;
        } else {
            // The rest of the token (`1.0f`, `2u`, an identifier glued to it) stays as it is.
            while i < bytes.len() && is_ident_byte(bytes[i]) {
                i += 1;
            }
        }
    }
    if out.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn half_literals(source: &str) -> String {
    half_literals_cow(source).into_owned()
}

/// The functions of a program: where each one's header starts, and its body as the byte range
/// inside its braces (top-level blocks other than `struct`/`cbuffer` bodies and initializer
/// lists).
fn function_bodies(source: &str) -> Vec<(usize, std::ops::Range<usize>)> {
    let bytes = source.as_bytes();
    let mut bodies = Vec::new();
    let (mut depth, mut header_start, mut open, mut function) = (0usize, 0usize, 0usize, false);
    for (i, &b) in bytes.iter().enumerate() {
        match b {
            b'{' => {
                if depth == 0 {
                    let mut first: Option<&str> = None;
                    let mut has_eq = false;
                    let mut has_rparen = false;
                    for line in source[header_start..i].lines() {
                        let trimmed = line.trim_start();
                        if trimmed.starts_with('#') {
                            continue;
                        }
                        if first.is_none() {
                            first = trimmed.split_whitespace().next();
                        }
                        if !has_eq && trimmed.contains('=') {
                            has_eq = true;
                        }
                        if !has_rparen && trimmed.contains(')') {
                            has_rparen = true;
                        }
                    }
                    let first = first.unwrap_or("");
                    function =
                        !matches!(first, "struct" | "cbuffer" | "tbuffer") && !has_eq && has_rparen;
                    open = i + 1;
                }
                depth += 1;
            }
            b'}' if depth > 0 => {
                depth -= 1;
                if depth == 0 {
                    if function {
                        bodies.push((header_start, open..i));
                    }
                    header_start = i + 1;
                }
            }
            b';' if depth == 0 => header_start = i + 1,
            _ => {}
        }
    }
    bodies
}

fn is_ident_byte(b: u8) -> bool {
    b.is_ascii_alphanumeric() || b == b'_'
}

/// Where `name` occurs as an identifier in `text` (not as a member after `.`).
fn identifier_uses<'a>(text: &'a str, name: &'a str) -> impl Iterator<Item = usize> + 'a {
    let bytes = text.as_bytes();
    text.match_indices(name)
        .map(|(at, _)| at)
        .filter(move |&at| {
            let end = at + name.len();
            (at == 0 || !(is_ident_byte(bytes[at - 1]) || bytes[at - 1] == b'.'))
                && (end == bytes.len() || !is_ident_byte(bytes[end]))
        })
}

/// Scans every maximal identifier token in `text` not immediately preceded by `.`, invoking `f`
/// with `(ident, start_offset, end_offset)`.
fn scan_ident_uses<'a>(text: &'a str, mut f: impl FnMut(&'a str, usize, usize)) {
    let bytes = text.as_bytes();
    let mut i = 0usize;
    while i < bytes.len() {
        if is_ident_byte(bytes[i]) {
            let start = i;
            i += 1;
            while i < bytes.len() && is_ident_byte(bytes[i]) {
                i += 1;
            }
            if start == 0 || bytes[start - 1] != b'.' {
                f(&text[start..i], start, i);
            }
        } else {
            i += 1;
        }
    }
}

/// Parses `[uniform] type name [: ... | = ...]` from a raw declaration slice, skipping `#` lines
/// without heap allocation on non-matching statements.
fn parse_global_decl(raw: &str) -> Option<(&str, &str)> {
    let mut words = [""; 2];
    let mut count = 0usize;
    'lines: for line in raw.lines() {
        let trimmed = line.trim_start();
        if trimmed.starts_with('#') {
            continue;
        }
        // Stop at the first `:` or `=` across non-preprocessor lines.
        let part = match trimmed.find([':', '=']) {
            Some(pos) => {
                let before = &trimmed[..pos];
                if before.contains(['(', '[']) {
                    return None;
                }
                for w in before.split_whitespace() {
                    if w == "uniform" {
                        continue;
                    }
                    if count == 2 {
                        return None;
                    }
                    words[count] = w;
                    count += 1;
                }
                break 'lines;
            }
            None => trimmed,
        };
        if part.contains(['(', '[']) {
            return None;
        }
        for w in part.split_whitespace() {
            if w == "uniform" {
                continue;
            }
            if count == 2 {
                return None;
            }
            words[count] = w;
            count += 1;
        }
    }
    if count == 2 && is_type_name(words[0]) && words[1].bytes().all(is_ident_byte) {
        Some((words[0], words[1]))
    } else {
        None
    }
}

/// Globals a function writes (`_Time *= x;`, `_MainTex_ST.zw -= y;`), which FXC (Unity compiles
/// with backwards compatibility) allows as a copy of the uniform each invocation writes, and
/// glslang rejects as a write to a uniform. Each becomes a `static` copy, initialized from the
/// uniform (which keeps its name, as properties bind by name), that the functions use instead.
fn writable_globals_cow(source: &str) -> std::borrow::Cow<'_, str> {
    let functions = function_bodies(source);
    if functions.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    // Declarations outside functions: `[uniform] type name [: register(..)];`, at the top level
    // or in a cbuffer; each with where its copy can be declared (after it, or after the cbuffer).
    let mut globals: Vec<(&str, &str, usize)> = Vec::new();
    let bytes = source.as_bytes();
    let (mut depth, mut start, mut cbuffer_members) = (0usize, 0usize, Vec::new());
    let mut in_cbuffer = false;
    let mut fn_idx = 0usize;
    let mut i = 0usize;
    while i < bytes.len() {
        while fn_idx < functions.len() && functions[fn_idx].1.end <= i {
            fn_idx += 1;
        }
        if fn_idx < functions.len() && i >= functions[fn_idx].1.start {
            i = functions[fn_idx].1.end;
            continue;
        }
        match bytes[i] {
            b'{' => {
                if depth == 0 {
                    let header = source[start..i].trim_start();
                    in_cbuffer = header.starts_with("cbuffer") || header.starts_with("tbuffer");
                }
                depth += 1;
                start = i + 1;
            }
            b'}' => {
                depth = depth.saturating_sub(1);
                start = i + 1;
                if depth == 0 {
                    if !cbuffer_members.is_empty() {
                        let after = source[i + 1..]
                            .find(|c: char| !c.is_whitespace())
                            .filter(|&n| bytes[i + 1 + n] == b';')
                            .map_or(i + 1, |n| i + 2 + n);
                        for (ty, name) in cbuffer_members.drain(..) {
                            globals.push((ty, name, after));
                        }
                    }
                }
            }
            b';' => {
                if (depth == 0 || (depth == 1 && in_cbuffer))
                    && let Some((ty, name)) = parse_global_decl(&source[start..i])
                {
                    if depth == 0 {
                        globals.push((ty, name, i + 1));
                    } else {
                        cbuffer_members.push((ty, name));
                    }
                }
                start = i + 1;
            }
            _ => {}
        }
        i += 1;
    }
    if globals.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    // A name declared again (FXC merges repeated declarations): its first declaration.
    let mut global_index: HashMap<&str, usize> = HashMap::with_capacity(globals.len());
    let mut deduped: Vec<(&str, &str, usize)> = Vec::with_capacity(globals.len());
    for g in globals {
        if !global_index.contains_key(g.1) {
            let idx = deduped.len();
            global_index.insert(g.1, idx);
            deduped.push(g);
        }
    }
    let globals = deduped;

    // Single linear scan over all function headers and bodies: find globals written by at least
    // one function that sees them (not shadowed by a parameter or local of the same name).
    let mut shadowed_stamp = vec![0u32; globals.len()];
    let mut is_written = vec![false; globals.len()];
    let mut fn_writes: Vec<usize> = Vec::new();
    for (fn_i, (header, body)) in functions.iter().enumerate() {
        let stamp = (fn_i as u32) + 1;
        fn_writes.clear();
        scan_ident_uses(&source[*header..body.start], |ident, _, _| {
            if let Some(&gi) = global_index.get(ident) {
                shadowed_stamp[gi] = stamp;
            }
        });
        let text = &source[body.clone()];
        let tb = text.as_bytes();
        scan_ident_uses(text, |ident, at, end| {
            let Some(&gi) = global_index.get(ident) else {
                return;
            };
            if shadowed_stamp[gi] == stamp {
                return;
            }
            let before = text[..at].trim_end();
            let prev_word = before
                .rsplit(|c: char| !(c.is_ascii_alphanumeric() || c == '_'))
                .next()
                .unwrap_or("");
            if is_type_name(prev_word) {
                shadowed_stamp[gi] = stamp;
                return;
            }
            if is_written[gi] {
                return;
            }
            let mut after_end = end;
            // A swizzle or member: `.xyzw`.
            if tb.get(after_end) == Some(&b'.') {
                after_end += 1;
                while after_end < tb.len() && is_ident_byte(tb[after_end]) {
                    after_end += 1;
                }
            }
            let after = text[after_end..].trim_start();
            let written_here = (after.starts_with('=') && !after.starts_with("=="))
                || ["+=", "-=", "*=", "/=", "%=", "++", "--"]
                    .iter()
                    .any(|op| after.starts_with(op))
                || before.ends_with("++")
                || before.ends_with("--");
            if written_here {
                fn_writes.push(gi);
            }
        });
        for &gi in &fn_writes {
            if shadowed_stamp[gi] != stamp {
                is_written[gi] = true;
            }
        }
    }

    let written: Vec<(&str, &str, usize)> = globals
        .into_iter()
        .enumerate()
        .filter_map(|(gi, g)| is_written[gi].then_some(g))
        .collect();
    if written.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }

    // The functions that see a global: not those with a parameter or local of its name.
    let sees = |header: usize, body: &std::ops::Range<usize>, name: &str| {
        identifier_uses(&source[header..body.start], name)
            .next()
            .is_none()
            && !identifier_uses(&source[body.clone()], name).any(|at| {
                let before = source[body.start..body.start + at].trim_end();
                let word = before
                    .rsplit(|c: char| !(c.is_ascii_alphanumeric() || c == '_'))
                    .next()
                    .unwrap_or("");
                is_type_name(word)
            })
    };
    let mut edits: Vec<(usize, usize, String)> = Vec::new();
    for &(ty, name, at) in &written {
        edits.push((at, at, format!("\nstatic {ty} {name}__unbound = {name};\n")));
        for (header, body) in &functions {
            if !sees(*header, body, name) {
                continue;
            }
            for at in identifier_uses(&source[body.clone()], name) {
                let at = body.start + at;
                edits.push((at, at + name.len(), format!("{name}__unbound")));
            }
        }
    }
    edits.sort_by_key(|e| e.0);
    let mut out = String::with_capacity(source.len() + 64 * edits.len());
    let mut copied = 0;
    for (start, end, text) in edits {
        out.push_str(&source[copied..start]);
        out.push_str(&text);
        copied = end;
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn writable_globals(source: &str) -> String {
    writable_globals_cow(source).into_owned()
}

/// A constructor alone as a statement (`half4(c.rgb, 1.0);`, its value unused), which FXC takes
/// as an expression and glslang as a broken declaration: it is parenthesized.
fn constructor_statements_cow(source: &str) -> std::borrow::Cow<'_, str> {
    let bytes = source.as_bytes();
    let mut edits = Vec::new();
    for (_, body) in function_bodies(source) {
        let mut i = body.start;
        while i < body.end {
            if !(bytes[i].is_ascii_alphabetic() && (i == 0 || !is_ident_byte(bytes[i - 1]))) {
                i += 1;
                continue;
            }
            let mut end = i;
            while end < body.end && is_ident_byte(bytes[end]) {
                end += 1;
            }
            if bytes.get(end) == Some(&b'(') && is_type_name(&source[i..end]) {
                let previous = source[body.start..i]
                    .trim_end()
                    .bytes()
                    .last()
                    .unwrap_or(b'{');
                if matches!(previous, b';' | b'{' | b'}') {
                    let mut parens = 0;
                    let mut close = end;
                    while close < body.end {
                        match bytes[close] {
                            b'(' => parens += 1,
                            b')' => {
                                parens -= 1;
                                if parens == 0 {
                                    break;
                                }
                            }
                            _ => {}
                        }
                        close += 1;
                    }
                    if close < body.end && source[close + 1..body.end].trim_start().starts_with(';')
                    {
                        edits.push(i);
                        edits.push(close + 1);
                    }
                }
            }
            i = end;
        }
    }
    if edits.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    let mut out = String::with_capacity(source.len() + edits.len());
    let mut copied = 0;
    for (n, at) in edits.into_iter().enumerate() {
        out.push_str(&source[copied..at]);
        out.push(if n % 2 == 0 { '(' } else { ')' });
        copied = at;
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn constructor_statements(source: &str) -> String {
    constructor_statements_cow(source).into_owned()
}

/// A struct member `boolN name : SEMANTIC;` (a varying or vertex input): FXC passes it as an
/// integer, which interpolates flat; SPIR-V allows no bool in a stage's inputs and outputs. It
/// becomes `nointerpolation uintN`, which converts to and from bool as FXC's did. System values
/// (`SV_*`, `VFACE`) keep their type.
fn flat_bool_varyings_cow(source: &str) -> std::borrow::Cow<'_, str> {
    if !source.contains("bool") {
        return std::borrow::Cow::Borrowed(source);
    }
    let bytes = source.as_bytes();
    let ident = |at: usize| -> usize {
        let mut end = at;
        while end < bytes.len() && (bytes[end].is_ascii_alphanumeric() || bytes[end] == b'_') {
            end += 1;
        }
        end
    };
    let skip_space = |mut at: usize| -> usize {
        while at < bytes.len() && bytes[at].is_ascii_whitespace() {
            at += 1;
        }
        at
    };
    let mut out = String::new();
    let mut copied = 0;
    let mut i = 0;
    while let Some(found) = source[i..].find("bool") {
        let at = i + found;
        i = at + 4;
        if at > 0 && (bytes[at - 1].is_ascii_alphanumeric() || bytes[at - 1] == b'_') {
            continue;
        }
        let type_end = ident(at);
        let dims = &source[at + 4..type_end];
        if !(dims.is_empty() || matches!(dims, "1" | "2" | "3" | "4")) {
            continue;
        }
        let name_start = skip_space(type_end);
        let name_end = ident(name_start);
        if name_end == name_start {
            continue;
        }
        let colon = skip_space(name_end);
        if bytes.get(colon) != Some(&b':') {
            continue;
        }
        let semantic_start = skip_space(colon + 1);
        let semantic_end = ident(semantic_start);
        let semantic = &source[semantic_start..semantic_end];
        if semantic.is_empty()
            || semantic.len() >= 3 && semantic[..3].eq_ignore_ascii_case("SV_")
            || semantic.eq_ignore_ascii_case("VFACE")
        {
            continue;
        }
        if bytes.get(skip_space(semantic_end)) != Some(&b';') {
            continue;
        }
        if out.is_empty() {
            out.reserve(source.len() + 64);
        }
        out.push_str(&source[copied..at]);
        out.push_str("nointerpolation uint");
        out.push_str(dims);
        copied = type_end;
    }
    if out.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn flat_bool_varyings(source: &str) -> String {
    flat_bool_varyings_cow(source).into_owned()
}

/// A member's semantic that is a type name once expanded (`fixed3 other : fixed3;`, the macro
/// becoming `half3`), which FXC takes as any semantic and glslang does not parse: it becomes the
/// user semantic `UNBOUND_<type>`.
fn rename_type_semantics_cow(source: &str) -> std::borrow::Cow<'_, str> {
    let mut out = String::new();
    let mut copied = 0usize;
    let mut pos = 0usize;
    while let Some(rel) = source[pos..].find(':') {
        let colon = pos + rel;
        let after = &source[colon + 1..];
        let trimmed = after.trim_start();
        let word_len = trimmed
            .find(|c: char| !(c.is_ascii_alphanumeric() || c == '_'))
            .unwrap_or(trimmed.len());
        let word = &trimmed[..word_len];
        if is_type_name(word) && trimmed[word_len..].trim_start().starts_with(';') {
            if out.is_empty() {
                out.reserve(source.len() + 64);
            }
            let skipped = after.len() - trimmed.len();
            let word_start = colon + 1 + skipped;
            out.push_str(&source[copied..word_start]);
            out.push_str("UNBOUND_");
            out.push_str(word);
            copied = word_start + word_len;
            pos = copied;
        } else {
            pos = colon + 1;
        }
    }
    if out.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn rename_type_semantics(source: &str) -> String {
    rename_type_semantics_cow(source).into_owned()
}

fn is_type_name(word: &str) -> bool {
    let base = word.trim_end_matches(|c: char| c.is_ascii_digit() || c == 'x');
    let dims = &word[base.len()..];
    let dims_ok = dims.is_empty()
        || dims.bytes().all(|c| c.is_ascii_digit() || c == b'x')
            && dims.as_bytes().first().is_some_and(u8::is_ascii_digit);
    dims_ok
        && matches!(
            base,
            "float"
                | "half"
                | "fixed"
                | "double"
                | "int"
                | "uint"
                | "bool"
                | "min16float"
                | "min10float"
                | "min16int"
                | "min16uint"
        )
}

/// Removes a `;` that only repeats the previous one inside braces (not in a `for (;;)`).
fn drop_empty_declarations_cow(source: &str) -> std::borrow::Cow<'_, str> {
    let bytes = source.as_bytes();
    let mut out = String::new();
    let mut copied = 0usize;
    let (mut braces, mut parens) = (0i32, 0i32);
    let mut last_significant = b' ';
    let mut i = 0usize;
    while i < bytes.len() {
        let b = bytes[i];
        match b {
            b'{' => braces += 1,
            b'}' => braces -= 1,
            b'(' => parens += 1,
            b')' => parens -= 1,
            _ => {}
        }
        if b == b';' && last_significant == b';' && braces > 0 && parens == 0 {
            if out.is_empty() {
                out.reserve(source.len());
            }
            out.push_str(&source[copied..i]);
            copied = i + 1;
            i += 1;
            continue;
        }
        if b < 0x80 {
            if !b.is_ascii_whitespace() {
                last_significant = b;
            }
            i += 1;
        } else {
            let ch = source[i..].chars().next().unwrap();
            if !ch.is_whitespace() {
                last_significant = 0xff;
            }
            i += ch.len_utf8();
        }
    }
    if out.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn drop_empty_declarations(source: &str) -> String {
    drop_empty_declarations_cow(source).into_owned()
}

/// Drops top-level function definitions whose signature repeats an earlier one once `half` and
/// minimum precision types are read as the full types glslang gives them (the first definition
/// stays; the render pipelines define the float overload first, and on desktop half is float).
fn drop_duplicate_overloads_cow(source: &str) -> std::borrow::Cow<'_, str> {
    fn push_normalized_word(word: &str, out: &mut String) {
        if let Some(rest) = word.strip_prefix("half")
            && rest.bytes().all(|c| c.is_ascii_digit() || c == b'x')
        {
            out.push_str("float");
            out.push_str(rest);
            out.push(' ');
            return;
        }
        if word.contains("min1") {
            let mut rem = word;
            while !rem.is_empty() {
                if let Some(rest) = rem.strip_prefix("min16float") {
                    out.push_str("float");
                    rem = rest;
                } else if let Some(rest) = rem.strip_prefix("min10float") {
                    out.push_str("float");
                    rem = rest;
                } else if let Some(rest) = rem.strip_prefix("min16uint") {
                    out.push_str("uint");
                    rem = rest;
                } else if let Some(rest) = rem.strip_prefix("min16int") {
                    out.push_str("int");
                    rem = rest;
                } else if let Some(rest) = rem.strip_prefix("min12int") {
                    out.push_str("int");
                    rem = rest;
                } else {
                    let ch = rem.chars().next().unwrap();
                    out.push(ch);
                    rem = &rem[ch.len_utf8()..];
                }
            }
            out.push(' ');
            return;
        }
        out.push_str(word);
        out.push(' ');
    }

    fn normalize_into(header: &str, out: &mut String) -> bool {
        if !header.contains('(') || !header.contains(')') {
            return false;
        }
        // Locate first `(` and last `)` across non-preprocessor lines, plus the leading word.
        let mut first_word: Option<&str> = None;
        let mut first_open: Option<usize> = None;
        let mut last_close: Option<usize> = None;
        let mut offset = 0usize;
        for line in header.split_inclusive('\n') {
            let line_start = offset;
            offset += line.len();
            let trimmed = line.trim_start();
            if trimmed.starts_with('#') {
                continue;
            }
            if first_word.is_none() {
                first_word = trimmed.split_whitespace().next();
            }
            if first_open.is_none()
                && let Some(pos) = line.find('(')
            {
                first_open = Some(line_start + pos);
            }
            if let Some(pos) = line.rfind(')') {
                last_close = Some(line_start + pos);
            }
        }
        let (Some(open), Some(close), Some(first)) = (first_open, last_close, first_word) else {
            return false;
        };
        if open > close {
            return false;
        }
        if matches!(
            first,
            "struct" | "cbuffer" | "tbuffer" | "class" | "interface" | "namespace"
        ) {
            return false;
        }
        out.clear();
        for line in header[..=close].split_inclusive('\n') {
            let trimmed = line.trim_start();
            if trimmed.starts_with('#') {
                continue;
            }
            let bytes = line.as_bytes();
            let mut k = 0usize;
            while k < bytes.len() {
                let b = bytes[k];
                if b < 0x80 && b.is_ascii_whitespace() {
                    k += 1;
                    continue;
                }
                if matches!(b, b'(' | b')' | b',') {
                    out.push(b as char);
                    out.push(' ');
                    k += 1;
                    continue;
                }
                let tok_start = k;
                while k < bytes.len() {
                    let c = bytes[k];
                    if (c < 0x80 && c.is_ascii_whitespace()) || matches!(c, b'(' | b')' | b',') {
                        break;
                    }
                    k += if c < 0x80 {
                        1
                    } else {
                        let ch = line[k..].chars().next().unwrap();
                        if ch.is_whitespace() {
                            break;
                        }
                        ch.len_utf8()
                    };
                }
                if k > tok_start {
                    push_normalized_word(&line[tok_start..k], out);
                } else {
                    let ch = line[k..].chars().next().unwrap();
                    k += ch.len_utf8();
                }
            }
        }
        true
    }

    let bytes = source.as_bytes();
    let mut seen: HashSet<String> = HashSet::new();
    let mut sig_buf = String::with_capacity(128);
    let mut out = String::new();
    let mut depth = 0usize;
    // The start of the current top-level declaration (after the last `;` or `}` at depth 0).
    let mut start = 0usize;
    let mut has_non_ws = false;
    let mut starts_with_hash = false;
    let mut copied = 0usize;
    let mut i = 0usize;
    while i < bytes.len() {
        let b = bytes[i];
        match b {
            b'{' => {
                if depth == 0 {
                    let header = &source[start..i];
                    if normalize_into(header, &mut sig_buf) {
                        if seen.contains(sig_buf.as_str()) {
                            // Skip this definition: from its header to its closing brace.
                            let mut d = 0usize;
                            let mut j = i;
                            while j < bytes.len() {
                                match bytes[j] {
                                    b'{' => d += 1,
                                    b'}' => {
                                        d -= 1;
                                        if d == 0 {
                                            break;
                                        }
                                    }
                                    _ => {}
                                }
                                j += 1;
                            }
                            if out.is_empty() {
                                out.reserve(source.len());
                            }
                            out.push_str(&source[copied..start]);
                            copied = (j + 1).min(bytes.len());
                            start = copied;
                            has_non_ws = false;
                            starts_with_hash = false;
                            i = copied;
                            continue;
                        }
                        seen.insert(sig_buf.clone());
                    }
                }
                depth += 1;
            }
            b'}' => {
                depth = depth.saturating_sub(1);
                if depth == 0 {
                    start = i + 1;
                    has_non_ws = false;
                    starts_with_hash = false;
                }
            }
            b';' if depth == 0 => {
                start = i + 1;
                has_non_ws = false;
                starts_with_hash = false;
            }
            b'\n' if depth == 0 => {
                if starts_with_hash {
                    start = i + 1;
                    has_non_ws = false;
                    starts_with_hash = false;
                }
            }
            _ if depth == 0 && !has_non_ws => {
                if b < 0x80 {
                    if !b.is_ascii_whitespace() {
                        has_non_ws = true;
                        starts_with_hash = b == b'#';
                    }
                } else {
                    let ch = source[i..].chars().next().unwrap();
                    if !ch.is_whitespace() {
                        has_non_ws = true;
                        starts_with_hash = false;
                    }
                    i += ch.len_utf8();
                    continue;
                }
            }
            _ => {}
        }
        i += 1;
    }
    if out.is_empty() {
        return std::borrow::Cow::Borrowed(source);
    }
    out.push_str(&source[copied..]);
    std::borrow::Cow::Owned(out)
}

#[cfg(test)]
fn drop_duplicate_overloads(source: &str) -> String {
    drop_duplicate_overloads_cow(source).into_owned()
}

fn stage_name(kind: shaderc::ShaderKind) -> &'static str {
    match kind {
        shaderc::ShaderKind::Vertex => "vertex program",
        shaderc::ShaderKind::TessControl => "hull program",
        shaderc::ShaderKind::TessEvaluation => "domain program",
        shaderc::ShaderKind::Geometry => "geometry program",
        shaderc::ShaderKind::Compute => "compute program",
        _ => "fragment program",
    }
}

/// Unity's include lookup: `Assets/...` and `Packages/<name>/...` from the project, then the
/// including file's directory, the `.shader` file's, then the release's CGIncludes.
fn resolve_include_parsed(
    includes: &Includes,
    cache: &precache::IncludeCache,
    root: Option<&Path>,
    dir: Option<&Path>,
    name: &str,
    mut deps: Option<&mut precache::DepRecorder>,
) -> Option<(PathBuf, Arc<preprocess::ParsedInclude>)> {
    let normalized;
    let name = if name.contains('\\') {
        normalized = name.replace('\\', "/");
        normalized.as_str()
    } else {
        name
    };
    let mut candidates: Vec<PathBuf> = Vec::with_capacity(4);
    if name.starts_with("Assets/") {
        candidates.push(includes.project.join(name));
    }
    if let Some(rest) = name.strip_prefix("Packages/") {
        let (package, path) = rest.split_once('/').unwrap_or((rest, ""));
        if let Some((_, root)) = includes.packages.iter().find(|(n, _)| n == package) {
            candidates.push(root.join(path));
        }
    }
    if let Some(dir) = dir {
        candidates.push(dir.join(name));
    }
    if let Some(root) = root {
        candidates.push(root.join(name));
    }
    if let Some(cg) = &includes.cg_includes {
        candidates.push(cg.join(name));
    }
    for p in candidates {
        match cache.get(&p) {
            Some(parsed) => {
                if let Some(recorder) = deps.as_deref_mut() {
                    recorder.record_resolved_hash(p.clone(), parsed.hash.clone());
                }
                return Some((p, parsed));
            }
            None => {
                if let Some(recorder) = deps.as_deref_mut() {
                    recorder.record_absent(p);
                }
            }
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_function_returning_a_const_value_returns_a_plain_one() {
        let source = "struct S { uint a; };\nconst S Get(uint i)\n{\n    S s; s.a = i; return s;\n}\nconst S Declared(uint i);\n\
            static const float k = 2.0;\nconst float3 up = float3(0, 1, 0);\nvoid F(uint i) { const S s = Get(i); const float x = sin(k); }\n";
        let plain = plain_returns(source);
        assert_eq!(
            plain,
            "struct S { uint a; };\n S Get(uint i)\n{\n    S s; s.a = i; return s;\n}\n S Declared(uint i);\n\
            static const float k = 2.0;\nconst float3 up = float3(0, 1, 0);\nvoid F(uint i) { const S s = Get(i); const float x = sin(k); }\n"
        );
        // Nothing to change: the same text.
        assert_eq!(plain_returns(&plain), plain);
    }

    #[test]
    fn forward_base_lightmap_keywords_exclude_probes_only_for_lightmapped_draws() {
        let lines = vec![preprocess::Pragma {
            words: words(&["multi_compile_fwdbase"]),
        }];
        let p = Pragmas::read(&lines);
        let select = |enabled: &[&str]| p.select(&words(enabled));
        // No lightmap: light probes.
        assert!(select(&[]).contains(&"LIGHTPROBE_SH".to_string()));
        // A realtime lightmap alone: no probes.
        let realtime = select(&["DYNAMICLIGHTMAP_ON"]);
        assert!(realtime.contains(&"DYNAMICLIGHTMAP_ON".to_string()));
        assert!(!realtime.contains(&"LIGHTPROBE_SH".to_string()));
        // Both lightmaps: both keywords.
        let both = select(&["LIGHTMAP_ON", "DYNAMICLIGHTMAP_ON"]);
        assert!(both.contains(&"LIGHTMAP_ON".to_string()));
        assert!(both.contains(&"DYNAMICLIGHTMAP_ON".to_string()));
        assert!(!both.contains(&"LIGHTPROBE_SH".to_string()));
    }

    #[test]
    fn forward_passes_select_the_shadow_mask_keywords() {
        // tests/projects/shadowmaskmix: the forward base and full-shadow add passes have the
        // shadow mask and its mixing as variants of their own.
        for pass in [
            "multi_compile_fwdbase",
            "multi_compile_fwdadd_fullshadows",
            "multi_compile_lightpass",
        ] {
            let lines = vec![preprocess::Pragma {
                words: words(&[pass]),
            }];
            let p = Pragmas::read(&lines);
            let selected = p.select(&words(&[
                "POINT",
                "LIGHTMAP_ON",
                "SHADOWS_SHADOWMASK",
                "LIGHTMAP_SHADOW_MIXING",
            ]));
            assert!(
                selected.contains(&"SHADOWS_SHADOWMASK".to_string()),
                "{pass}"
            );
            assert!(
                selected.contains(&"LIGHTMAP_SHADOW_MIXING".to_string()),
                "{pass}"
            );
            assert!(
                !p.select(&words(&["POINT"]))
                    .contains(&"SHADOWS_SHADOWMASK".to_string()),
                "{pass}"
            );
        }
        // The plain add pass has no shadows, so no mask.
        let lines = vec![preprocess::Pragma {
            words: words(&["multi_compile_fwdadd"]),
        }];
        let p = Pragmas::read(&lines);
        assert!(
            !p.select(&words(&["POINT", "SHADOWS_SHADOWMASK"]))
                .contains(&"SHADOWS_SHADOWMASK".to_string())
        );
    }

    #[test]
    fn deferred_passes_sample_light_probes_without_a_lightmap() {
        let lines = vec![preprocess::Pragma {
            words: words(&["multi_compile_prepassfinal"]),
        }];
        let p = Pragmas::read(&lines);
        let select = |enabled: &[&str]| p.select(&words(enabled));
        assert!(select(&[]).contains(&"LIGHTPROBE_SH".to_string()));
        assert!(select(&["UNITY_HDR_ON"]).contains(&"LIGHTPROBE_SH".to_string()));
        let baked = select(&["LIGHTMAP_ON"]);
        assert!(baked.contains(&"LIGHTMAP_ON".to_string()));
        assert!(!baked.contains(&"LIGHTPROBE_SH".to_string()));
        let realtime = select(&["DYNAMICLIGHTMAP_ON"]);
        assert!(realtime.contains(&"DYNAMICLIGHTMAP_ON".to_string()));
        assert!(!realtime.contains(&"LIGHTPROBE_SH".to_string()));
    }

    #[test]
    fn global_variants_use_source_groups_and_skips() {
        let lines: Vec<preprocess::Pragma> = [
            "multi_compile A B",
            "shader_feature _ C",
            "multi_compile A B",
            "skip_variants B",
        ]
        .into_iter()
        .map(|line| preprocess::Pragma {
            words: line.split_whitespace().map(String::from).collect(),
        })
        .collect();
        let p = Pragmas::read(&lines);
        let variants: std::collections::BTreeSet<_> = p.variants().collect();
        assert_eq!(variants, [words(&["A"]), words(&["A", "C"])].into());
        assert_eq!(
            p.variants().count(),
            2,
            "identical declarations do not multiply work"
        );
        assert_eq!(
            Pragmas::default().variants().collect::<Vec<_>>(),
            vec![Vec::<String>::new()]
        );
        let excluded = Pragmas {
            keyword_sets: vec![(words(&["A"]), false)],
            skipped_keywords: words(&["A"]),
            ..Default::default()
        };
        assert_eq!(excluded.variants().count(), 0);
        let optional = Pragmas {
            keyword_sets: vec![(words(&["A"]), true)],
            ..excluded
        };
        assert_eq!(
            optional.variants().collect::<Vec<_>>(),
            vec![Vec::<String>::new()]
        );
    }

    /// The desktop Editor's defines (what `unbound_project::Settings::shader_defines` gives
    /// Standalone).
    const DESKTOP_DEFINES: &[&str] = &[
        "SHADER_API_DESKTOP",
        "UNITY_PBS_USE_BRDF1",
        "UNITY_SPECCUBE_BOX_PROJECTION",
        "UNITY_SPECCUBE_BLENDING",
        "UNITY_ENABLE_DETAIL_NORMALMAP",
        "UNITY_USE_DITHER_MASK_FOR_ALPHABLENDED_SHADOWS",
        "UNITY_HARDWARE_TIER3",
        "UNITY_LIGHTMAP_FULL_HDR",
    ];

    #[test]
    fn reserved_entry_names_match_emitted_wgsl() {
        let source = r#"
#pragma vertex vert
#pragma fragment array
float4 vert(float4 position : POSITION) : SV_POSITION { return position; }
float4 array() : SV_Target { return float4(0.2, 0.4, 0.6, 1); }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        let module = naga::front::wgsl::parse_str(&compiled.fragment).unwrap();
        assert_ne!(compiled.fragment_entry, "array");
        assert_eq!(module.entry_points[0].name, compiled.fragment_entry);
    }

    /// A number passed to an `inout bool` parameter (a Shader Graph effect output's blocks given
    /// its particles' `alive`, a float) crashes glslang, the process with it: such a program
    /// compiles rewritten at once ([`inout_parameters`]), and its call converts as FXC's.
    #[test]
    fn numbers_given_to_inout_bool_parameters_compile() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
struct Attributes { float alive; float3 position; };
void SetAlive(inout bool alive, bool value) { alive = value && alive; }
float4 vert(float4 position : POSITION) : SV_POSITION
{
    Attributes attributes = (Attributes)0;
    attributes.alive = position.w;
    SetAlive(attributes.alive, position.x > 0);
    return float4(position.xyz, attributes.alive);
}
float4 frag() : SV_Target { return float4(0.2, 0.4, 0.6, 1); }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        naga::front::wgsl::parse_str(&compiled.vertex).unwrap();
    }

    /// An argument of another base type given to an `inout` parameter (a float to an
    /// `inout int`, an `int3` to an `inout float3`): glslang rejects the program as written, and
    /// the program compiles rewritten ([`inout_parameters`]), converting as FXC's call does.
    #[test]
    fn arguments_converted_to_inout_parameters_compile() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
void Step(inout int count, inout float3 offset) { count += 1; offset += count; }
float4 vert(float4 position : POSITION) : SV_POSITION
{
    float count = position.w;
    int3 offset = (int3)position.xyz;
    Step(count, offset);
    return float4(offset, count);
}
float4 frag() : SV_Target { return float4(0.2, 0.4, 0.6, 1); }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        naga::front::wgsl::parse_str(&compiled.vertex).unwrap();
    }

    /// A program the `inout bool` split alone compiles keeps that rewrite: its other `inout`
    /// calls, one with a side effect in its argument and one with a call that takes an `inout`
    /// argument inside, stay as written (split, `i++` would run twice; in the second scope's
    /// rewrite they are left or copied rewritten).
    #[test]
    fn programs_the_bool_split_compiles_keep_their_other_inout_calls() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
void SetAlive(inout bool alive, bool value) { alive = value && alive; }
uint Rand(inout uint seed) { seed = seed * 1664525u + 1013904223u; return seed; }
void Grow(inout float value) { value += 1; }
float4 vert(float4 position : POSITION) : SV_POSITION
{
    float alive = position.w;
    SetAlive(alive, position.x > 0);
    float values[4] = { 0, 1, 2, 3 };
    uint seed = (uint)position.y;
    int i = 0;
    Grow(values[Rand(seed) & 3u]);
    Grow(values[i++]);
    return float4(values[0], values[1] + i, values[2], alive);
}
float4 frag() : SV_Target { return float4(0.2, 0.4, 0.6, 1); }
"#;
        let expanded = source.replace("#pragma vertex vert\n#pragma fragment frag\n", "");
        assert_eq!(
            fxc_compatible(&expanded, inout_parameters::Scope::Bools)
                .matches("_unbound_in")
                .count(),
            2,
            "only the bool is split"
        );
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        naga::front::wgsl::parse_str(&compiled.vertex).unwrap();
    }

    /// HLSL's `ddx`/`ddy` (and `fwidth`, built from them) are coarse derivatives on Vulkan, as the
    /// Editor's Vulkan programs take them (tests/projects/urp `decal_screen_space_*` on Vulkan),
    /// and the driver's default elsewhere; `ddx_fine` stays fine everywhere.
    #[test]
    fn vulkan_programs_take_coarse_derivatives() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4 vert(float4 position : POSITION) : SV_POSITION { return position; }
float4 frag(float4 p : SV_POSITION) : SV_Target { return float4(ddx(p.x), ddy(p.y), ddx_fine(p.z), fwidth(p.w)); }
"#;
        for (device, coarse) in [
            (unbound_graphics::GraphicsDevice::Vulkan, true),
            (unbound_graphics::GraphicsDevice::OpenGLCore, false),
        ] {
            let mut compiler = ShaderCompiler::new(Settings {
                device,
                ..Settings::default()
            })
            .unwrap();
            let fragment = compiler
                .compile(&program(source, false), &[], false)
                .unwrap()
                .fragment
                .clone();
            for axis in ["dpdx", "dpdy"] {
                assert_eq!(
                    fragment.contains(&format!("{axis}Coarse(")),
                    coarse,
                    "{device:?}: {fragment}"
                );
                assert_eq!(
                    fragment.contains(&format!("{axis}(")),
                    !coarse,
                    "{device:?}: {fragment}"
                );
            }
            assert!(fragment.contains("dpdxFine("), "{device:?}: {fragment}");
            // `fwidth` takes the coarse derivatives too, on Vulkan.
            assert_eq!(
                fragment.contains("fwidth("),
                !coarse,
                "{device:?}: {fragment}"
            );
        }
    }

    /// Drawn as OpenGL shading language, a texture a graphics program samples through several
    /// samplers has a variable for each, the same in both stages, bound after the slots: each
    /// texture variable of the emitted WGSL is sampled through one sampler (OpenGL's combined
    /// texture-and-sampler units). Other backends bind the texture once.
    #[test]
    fn a_texture_sampled_through_several_samplers_has_a_binding_for_each() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
Texture2D _A;
Texture2D _B;
Texture2D _MainTex;
SamplerState sampler_A;
SamplerState sampler_B;
SamplerState sampler_MainTex;
struct V { float4 position : SV_POSITION; float4 color : COLOR; };
V vert(float4 position : POSITION) {
    V o;
    o.position = position;
    // This stage samples `_A` through `_B`'s sampler alone.
    o.color = _A.SampleLevel(sampler_B, position.xy, 0);
    return o;
}
float4 frag(V i) : SV_Target {
    return i.color + _A.Sample(sampler_A, i.position.xy) + _A.Sample(sampler_B, i.position.xy)
        + _B.Sample(sampler_B, i.position.xy)
        + _MainTex.Sample(sampler_MainTex, i.position.xy) + _MainTex.Sample(sampler_A, i.position.xy);
}
"#;
        // A device that keeps the sampler a program names (Vulkan), drawn as OpenGL shading
        // language.
        let mut compiler = ShaderCompiler::new(Settings {
            device: unbound_graphics::GraphicsDevice::Vulkan,
            opengl_shading_language: true,
            ..Settings::default()
        })
        .unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        // `_MainTex` has a further variable: it is a slot of the program's.
        assert!(!compiled.main_texture);
        assert_eq!(compiled.textures, ["_A", "_B", "_MainTex"]);
        // `_A` through `sampler_B`, `_MainTex` through `sampler_A`.
        assert_eq!(compiled.texture_aliases, [0, 2]);
        let slots = compiled.textures.len() as u32;
        // The (group, binding) of the texture and of the sampler of every sample of a stage.
        let samples = |wgsl: &str| {
            let module = naga::front::wgsl::parse_str(wgsl).unwrap();
            let mut pairs = std::collections::BTreeSet::new();
            let functions = module
                .functions
                .iter()
                .map(|(_, f)| f)
                .chain(module.entry_points.iter().map(|e| &e.function));
            for f in functions {
                let binding = |h: naga::Handle<naga::Expression>| match &f.expressions[h] {
                    naga::Expression::GlobalVariable(g) => {
                        let b = module.global_variables[*g].binding.as_ref().unwrap();
                        (b.group, b.binding)
                    }
                    other => panic!("not a variable: {other:?}"),
                };
                for (_, e) in f.expressions.iter() {
                    if let naga::Expression::ImageSample { image, sampler, .. } = e {
                        pairs.insert((binding(*image), binding(*sampler)));
                    }
                }
            }
            pairs
        };
        // `_A` (slot 0) keeps its own sampler; its further variable (after the slots) takes
        // `_B`'s, in the vertex stage too.
        let further_a = 2 * slots;
        let further_main = 2 * slots + 1;
        let slot = |texture: u32, sampler: u32| ((1, texture), (1, sampler));
        assert_eq!(
            samples(&compiled.vertex).into_iter().collect::<Vec<_>>(),
            [slot(further_a, 3)]
        );
        assert_eq!(
            samples(&compiled.fragment).into_iter().collect::<Vec<_>>(),
            [
                slot(0, 1),
                slot(2, 3),
                slot(4, 5),
                slot(further_a, 3),
                slot(further_main, 1)
            ]
        );
        // Vulkan binds textures and samplers apart: the texture is one binding, sampled through
        // each sampler the program names. Metal resolves each stage's samplers against that
        // stage's textures, so it refuses this program, whose vertex stage samples `_A` through
        // `sampler_B` and uses no `_B` (samplerstates `Vertex`, `metal.jsonl`).
        let mut metal = ShaderCompiler::new(Settings {
            device: unbound_graphics::GraphicsDevice::Metal,
            ..Settings::default()
        })
        .unwrap();
        let refused = metal
            .compile(&program(source, false), &[], false)
            .unwrap_err();
        assert!(
            format!("{refused:#}").contains("Unrecognized sampler 'sampler_b'"),
            "{refused:#}"
        );
        for device in [unbound_graphics::GraphicsDevice::Vulkan] {
            let mut apart = ShaderCompiler::new(Settings {
                device,
                ..Settings::default()
            })
            .unwrap();
            let named = apart.compile(&program(source, false), &[], false).unwrap();
            assert!(named.texture_aliases.is_empty(), "{device:?}");
            assert_eq!(named.textures, ["_A", "_B"], "{device:?}");
            assert!(named.main_texture, "{device:?}");
            assert_eq!(
                samples(&named.vertex).into_iter().collect::<Vec<_>>(),
                [slot(0, 3)],
                "{device:?}"
            );
            assert_eq!(
                samples(&named.fragment).into_iter().collect::<Vec<_>>(),
                [
                    slot(0, 1),
                    slot(0, 3),
                    slot(2, 3),
                    ((2, 0), (1, 1)),
                    ((2, 0), (2, 1))
                ],
                "{device:?}"
            );
        }
        // OpenGL Core samples every texture through its own state: no further variables, and
        // each sample through its texture's own sampler.
        let mut opengl = ShaderCompiler::new(Settings {
            device: unbound_graphics::GraphicsDevice::OpenGLCore,
            ..Settings::default()
        })
        .unwrap();
        let own = opengl.compile(&program(source, false), &[], false).unwrap();
        assert!(own.texture_aliases.is_empty());
        assert_eq!(own.textures, ["_A", "_B"]);
        assert!(own.main_texture);
        assert_eq!(
            samples(&own.vertex).into_iter().collect::<Vec<_>>(),
            [slot(0, 1)]
        );
        // The main texture is the renderer's group again.
        assert_eq!(
            samples(&own.fragment).into_iter().collect::<Vec<_>>(),
            [slot(0, 1), slot(2, 3), ((2, 0), (2, 1))]
        );
        // A program sampling each texture through one sampler has none.
        let plain = r#"
#pragma vertex vert
#pragma fragment frag
Texture2D _A;
Texture2D _B;
SamplerState sampler_A;
float4 vert(float4 position : POSITION) : SV_POSITION { return position; }
float4 frag(float4 position : SV_POSITION) : SV_Target {
    return _A.Sample(sampler_A, position.xy) + _B.Sample(sampler_A, position.xy);
}
"#;
        let compiled = compiler
            .compile(&program(plain, false), &[], false)
            .unwrap();
        assert!(compiled.texture_aliases.is_empty());
        assert_eq!(compiled.textures, ["_A", "_B"]);
    }

    /// A fragment samples a texture and a sampler of the struct a call returns, and calls its
    /// member function (Shader Graph's texture slots that no node feeds): the program compiles
    /// and binds the texture.
    #[test]
    fn a_texture_of_the_struct_a_call_returns_is_sampled() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let source = "#pragma vertex vert\n#pragma fragment frag\n\
            struct UT { Texture2D tex; SamplerState samplerstate; float4 hdr; float2 Transformed(float2 uv) { return uv * hdr.xy; } };\n\
            UT Build(Texture2D t, SamplerState s, float4 h) { UT r; r.tex = t; r.samplerstate = s; r.hdr = h; return r; }\n\
            Texture2D _T; SamplerState sampler_T;\n\
            float4 vert(float4 position : POSITION) : SV_POSITION { return position; }\n\
            float4 frag(float4 p : SV_POSITION) : SV_Target {\n\
              float4 c = Build(_T, sampler_T, 1).tex.SampleBias(Build(_T, sampler_T, 1).samplerstate, Build(_T, sampler_T, 1).Transformed(p.xy), 0);\n\
              if (Build(_T, sampler_T, 1).hdr.x > 0) c *= 2;\n\
              return c; }\n";
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        assert_eq!(compiled.textures, ["_T"]);
    }

    /// A fragment program reads its position's `w` as Direct3D gives it (the clip-space w),
    /// not as SPIR-V's `FragCoord.w` (its reciprocal): a whole position, a position in a
    /// struct and the component alone each divide one by the built-in's `w`; a program that
    /// does not read the position is left as it is.
    #[test]
    fn a_fragment_reads_its_positions_w_as_the_clip_space_w() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let plain = "float4 vert(float4 position : POSITION) : SV_POSITION { return position; }";
        let with_uv = "struct V { float2 uv : TEXCOORD0; float4 pos : SV_POSITION; };\n\
                       V vert(float4 position : POSITION) { V o; o.uv = position.xy; o.pos = position; return o; }";
        for (vertex, fragment, reads) in [
            (
                plain,
                "float4 frag(float4 p : SV_POSITION) : SV_Target { return p.w; }",
                true,
            ),
            (
                with_uv,
                "float4 frag(V i) : SV_Target { return float4(i.uv, i.pos.zw); }",
                true,
            ),
            (
                plain,
                "float4 frag(float4 p : POSITION) : SV_Target { return p.w; }",
                true,
            ),
            (plain, "float4 frag() : SV_Target { return 1; }", false),
        ] {
            let source =
                format!("#pragma vertex vert\n#pragma fragment frag\n{vertex}\n{fragment}\n");
            let compiled = compiler
                .compile(&program(&source, false), &[], false)
                .unwrap();
            assert_eq!(
                compiled.fragment.contains("1f / "),
                reads,
                "{fragment}\n{}",
                compiled.fragment
            );
        }
    }

    /// A slot binds a sampler only where the program samples through it: where a program
    /// samples through the sampler it names, textures share one (`_B` through `sampler_A`), a
    /// declared sampler nothing samples through and a texture only loaded bind none, and an
    /// inline state binds its own. Where every texture samples through its own state (OpenGL
    /// Core), each sampled texture binds its own sampler and the inline one, which nothing
    /// samples through any more, none.
    #[test]
    fn a_slot_binds_a_sampler_only_when_the_program_samples_through_it() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
Texture2D _A;
Texture2D _B;
Texture2D _C;
Texture2D _D;
SamplerState sampler_A;
SamplerState sampler_C;
SamplerState sampler_LinearClamp;
float4 vert(float4 position : POSITION) : SV_POSITION { return position; }
float4 frag(float4 position : SV_POSITION) : SV_Target {
    return _A.Sample(sampler_A, position.xy) + _B.Sample(sampler_A, position.xy)
        + _C.Sample(sampler_LinearClamp, position.xy) + _D.Load(int3(position.xy, 0));
}
"#;
        let sampled = |device| {
            let mut compiler = ShaderCompiler::new(Settings {
                device,
                ..Settings::default()
            })
            .unwrap();
            let compiled = compiler
                .compile(&program(source, false), &[], false)
                .unwrap();
            let mut out: Vec<(String, bool)> = compiled
                .textures
                .iter()
                .zip(&compiled.texture_slots)
                .map(|(name, slot)| (name.clone(), slot.sampler))
                .collect();
            out.sort();
            out
        };
        let named = |pairs: &[(&str, bool)]| -> Vec<(String, bool)> {
            pairs.iter().map(|(n, s)| (n.to_string(), *s)).collect()
        };
        // The inline state's slot is named by its state (`_LinearClamp`).
        for device in [
            unbound_graphics::GraphicsDevice::Vulkan,
            unbound_graphics::GraphicsDevice::Metal,
        ] {
            assert_eq!(
                sampled(device),
                named(&[
                    ("_A", true),
                    ("_B", false),
                    ("_C", false),
                    ("_D", false),
                    ("_LinearClamp", true)
                ]),
                "{device:?}"
            );
        }
        // OpenGL Core's samples go through the textures' own samplers: the inline one, still
        // declared, binds none.
        assert_eq!(
            sampled(unbound_graphics::GraphicsDevice::OpenGLCore),
            named(&[
                ("_A", true),
                ("_B", true),
                ("_C", true),
                ("_D", false),
                ("_LinearClamp", false)
            ])
        );
    }

    /// A cached slot written without its sampler flag (another build's entry of the same format
    /// number) does not read: the program is compiled again instead of binding no sampler.
    #[test]
    fn a_cached_slot_without_its_sampler_flag_does_not_read() {
        let slot = TextureSlot {
            sampler: true,
            ..Default::default()
        };
        let mut value = serde_json::to_value(slot).unwrap();
        assert_eq!(
            serde_json::from_value::<TextureSlot>(value.clone()).unwrap(),
            slot
        );
        value.as_object_mut().unwrap().remove("sampler");
        assert!(serde_json::from_value::<TextureSlot>(value).is_err());
    }

    /// The identity built into the crate is that of the sources its output is made by now, and
    /// a compiler's cache entries go to the directory of its format and identity.
    #[test]
    fn the_compiler_identity_is_that_of_its_sources() {
        let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../..");
        let (files, _) =
            unbound_source_identity::producing_sources(&root, "unbound-shaders").unwrap();
        let id = unbound_source_identity::identity(&root, &files).unwrap();
        assert_eq!(COMPILER, id);
        let compiler = ShaderCompiler::new(Settings {
            cache_dir: Some(PathBuf::from("cache")),
            ..Settings::default()
        })
        .unwrap();
        assert_eq!(
            compiler.settings.cache_dir,
            Some(unbound_source_identity::keyed_dir(
                Path::new("cache"),
                FORMAT_VERSION,
                COMPILER
            ))
        );
    }

    /// Every cache key starts with this build's format and compiler: another compiler's keys
    /// differ under the same format number.
    #[test]
    fn cache_keys_follow_the_format_and_the_compiler() {
        let key = |h: blake3::Hasher| h.finalize();
        assert_eq!(
            key(cache_key_hasher()),
            key(keyed_by(FORMAT_VERSION, COMPILER))
        );
        assert_ne!(
            key(keyed_by(FORMAT_VERSION, COMPILER)),
            key(keyed_by(FORMAT_VERSION, "another compiler"))
        );
        assert_ne!(
            key(keyed_by(FORMAT_VERSION, COMPILER)),
            key(keyed_by(FORMAT_VERSION + 1, COMPILER))
        );
    }

    /// The main texture is the renderer's group only where the program samples it through its
    /// own sampler: sampled only through an inline state (or only loaded) it is a slot of the
    /// program's binding no sampler, on the devices that sample through the sampler a program
    /// names.
    #[test]
    fn the_main_texture_group_is_for_its_own_sampler() {
        let compile_for = |device, body: &str| {
            let source = format!(
                "#pragma vertex vert\n#pragma fragment frag\nTexture2D _MainTex;\n\
                 SamplerState sampler_MainTex;\nSamplerState sampler_LinearClamp;\n\
                 float4 vert(float4 p : POSITION) : SV_POSITION {{ return p; }}\n\
                 float4 frag(float4 p : SV_POSITION) : SV_Target {{ return {body}; }}\n"
            );
            let mut compiler = ShaderCompiler::new(Settings {
                device,
                ..Settings::default()
            })
            .unwrap();
            compiler
                .compile(&program(&source, false), &[], false)
                .unwrap()
        };
        let compile = |body: &str| compile_for(unbound_graphics::GraphicsDevice::Metal, body);
        let own = compile("_MainTex.Sample(sampler_MainTex, p.xy)");
        assert!(own.main_texture);
        assert!(!own.textures.contains(&"_MainTex".to_string()));
        for body in [
            "_MainTex.Sample(sampler_LinearClamp, p.xy)",
            "_MainTex.Load(int3(p.xy, 0))",
        ] {
            let other = compile(body);
            assert!(!other.main_texture, "{body}");
            let k = other.textures.iter().position(|t| t == "_MainTex").unwrap();
            assert!(!other.texture_slots[k].sampler, "{body}");
        }
        // OpenGL Core samples through the texture's own sampler whatever the program names: the
        // main group for both samples; a load alone takes no sampler.
        for (body, group) in [
            ("_MainTex.Sample(sampler_MainTex, p.xy)", true),
            ("_MainTex.Sample(sampler_LinearClamp, p.xy)", true),
            ("_MainTex.Load(int3(p.xy, 0))", false),
        ] {
            let gl = compile_for(unbound_graphics::GraphicsDevice::OpenGLCore, body);
            assert_eq!(gl.main_texture, group, "{body}");
        }
    }

    /// The render pipelines' instancing library under the replay: read without instancing, so
    /// an instanced property is a per-draw uniform, and the instance ID input is declared where
    /// a generated pass tests `UNITY_ANY_INSTANCING_ENABLED`.
    #[test]
    fn mesh_replay_reads_the_render_pipelines_instancing_library_without_instancing() {
        let dir = std::env::temp_dir().join(format!("unbound-srp-replay-{}", std::process::id()));
        let library = dir.join("ShaderLibrary");
        std::fs::create_dir_all(&library).unwrap();
        // The library's shape: instanced properties are arrays only under INSTANCING_ON.
        std::fs::write(
            library.join("UnityInstancing.hlsl"),
            r#"
#if defined(INSTANCING_ON)
    #define UNITY_ANY_INSTANCING_ENABLED 1
    #define UNITY_INSTANCING_BUFFER_START(buf) cbuffer UnityInstancing_##buf { struct {
    #define UNITY_INSTANCING_BUFFER_END(arr) } arr##Array[2]; }
    #define UNITY_DEFINE_INSTANCED_PROP(type, var) type var;
    #define UNITY_ACCESS_INSTANCED_PROP(arr, var) arr##Array[unity_InstanceID].var
#else
    #define UNITY_ANY_INSTANCING_ENABLED 0
    #define UNITY_INSTANCING_BUFFER_START(buf) cbuffer buf {
    #define UNITY_INSTANCING_BUFFER_END(arr) }
    #define UNITY_DEFINE_INSTANCED_PROP(type, var) type var;
    #define UNITY_ACCESS_INSTANCED_PROP(arr, var) var
#endif
"#,
        )
        .unwrap();
        let source = r#"
#pragma vertex vert
#pragma fragment frag
#pragma multi_compile_instancing
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/UnityInstancing.hlsl"
UNITY_INSTANCING_BUFFER_START(Decal)
UNITY_DEFINE_INSTANCED_PROP(float4x4, _NormalToWorld)
UNITY_INSTANCING_BUFFER_END(Decal)
struct A { float4 p : POSITION;
#if UNITY_ANY_INSTANCING_ENABLED
    uint instanceID : SV_InstanceID;
#endif
};
float4 vert(A a) : SV_POSITION { UNITY_SETUP_INSTANCE_ID(a); return mul(UNITY_ACCESS_INSTANCED_PROP(Decal, _NormalToWorld), a.p); }
float4 frag() : SV_Target { return 1; }
"#;
        let mut compiler = ShaderCompiler::new(Settings {
            includes: Includes {
                packages: vec![("com.unity.render-pipelines.core".into(), dir.clone())],
                ..Default::default()
            },
            ..Default::default()
        })
        .unwrap();
        let compiled = compiler
            .compile(
                &program(source, false),
                &[MESH_INSTANCE_REPLAY.into()],
                false,
            )
            .unwrap();
        let _ = std::fs::remove_dir_all(&dir);
        assert!(
            compiled
                .instanced_properties
                .iter()
                .any(|p| p == "_NormalToWorld")
        );
        assert!(
            compiled.uniforms.iter().any(|u| u.name == "_NormalToWorld"),
            "a per-draw uniform"
        );
    }

    #[test]
    fn gpu_instancing_batch_expands_struct_arrays_with_fixed_max_count() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
#pragma multi_compile_instancing
#if defined(INSTANCING_ON)
    #ifdef UNITY_FORCE_MAX_INSTANCE_COUNT
        #define UNITY_INSTANCED_ARRAY_SIZE UNITY_FORCE_MAX_INSTANCE_COUNT
    #else
        #define UNITY_INSTANCED_ARRAY_SIZE 2
    #endif
    static uint unity_InstanceID;
    cbuffer UnityDrawCallInfo { int unity_BaseInstanceID; int unity_InstanceCount; };
    cbuffer UnityInstancing_PerDraw0 {
        struct {
            float4x4 unity_ObjectToWorldArray;
            float4x4 unity_WorldToObjectArray;
        } unity_Builtins0Array[UNITY_INSTANCED_ARRAY_SIZE];
    };
    cbuffer UnityInstancing_Props {
        struct {
            float4 _BaseColor;
        } PropsArray[UNITY_INSTANCED_ARRAY_SIZE];
    };
#else
    float4x4 unity_ObjectToWorld;
    float4 _BaseColor;
#endif
struct A {
    float4 p : POSITION;
#if defined(INSTANCING_ON)
    uint instanceID : SV_InstanceID;
#endif
};
struct V {
    float4 p : SV_POSITION;
    float4 c : TEXCOORD0;
};
V vert(A a) {
    V o;
#if defined(INSTANCING_ON)
    unity_InstanceID = a.instanceID + unity_BaseInstanceID;
    o.p = mul(unity_Builtins0Array[unity_InstanceID].unity_ObjectToWorldArray, a.p);
    o.c = PropsArray[unity_InstanceID]._BaseColor + float4(unity_Builtins0Array[unity_InstanceID].unity_WorldToObjectArray[0]);
#else
    o.p = mul(unity_ObjectToWorld, a.p);
    o.c = _BaseColor;
#endif
    return o;
}
float4 frag(V i) : SV_Target { return i.c; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(
                &program(source, false),
                &["INSTANCING_ON".into(), GPU_INSTANCING_BATCH.into()],
                false,
            )
            .unwrap();
        assert!(compiled.keywords.iter().any(|k| k == "INSTANCING_ON"));
        assert!(compiled.keywords.iter().any(|k| k == GPU_INSTANCING_BATCH));
        let o2w = compiled
            .uniforms
            .iter()
            .find(|u| u.name == "unity_ObjectToWorldArray")
            .expect("unity_ObjectToWorldArray reflected");
        assert_eq!(o2w.count, GPU_INSTANCING_MAX_COUNT);
        assert_eq!(o2w.stride, 128);
        assert!(!o2w.unread);
        let w2o = compiled
            .uniforms
            .iter()
            .find(|u| u.name == "unity_WorldToObjectArray")
            .expect("unity_WorldToObjectArray reflected");
        assert_eq!(w2o.count, GPU_INSTANCING_MAX_COUNT);
        assert_eq!(w2o.offset, o2w.offset + 64);
        assert_eq!(w2o.stride, 128);
        assert!(!w2o.unread);
        let col = compiled
            .uniforms
            .iter()
            .find(|u| u.name == "_BaseColor")
            .expect("_BaseColor reflected");
        assert_eq!(col.count, GPU_INSTANCING_MAX_COUNT);
        assert_eq!(col.stride, 16);
        assert!(!col.unread);
    }

    #[test]
    fn gpu_instancing_batch_strips_empty_instancing_cbuffers() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
#pragma multi_compile_instancing
#if defined(INSTANCING_ON)
    #ifdef UNITY_FORCE_MAX_INSTANCE_COUNT
        #define UNITY_INSTANCED_ARRAY_SIZE UNITY_FORCE_MAX_INSTANCE_COUNT
    #else
        #define UNITY_INSTANCED_ARRAY_SIZE 500
    #endif
    static uint unity_InstanceID;
    cbuffer UnityDrawCallInfo { int unity_BaseInstanceID; int unity_InstanceCount; };
    cbuffer UnityInstancing_PerDraw1 {
        // { brace inside line comment }
        /* { brace inside block comment } */
        #line 42 "/tmp/{braced}/UnityInstancing.hlsl"
        struct _type_PerDraw1 {
        } unity_Builtins1Array[UNITY_INSTANCED_ARRAY_SIZE];
    };
    cbuffer UnityInstancing_Terrain {
        struct _type_Terrain {
            float4 _TerrainPatchInstanceData;
        } TerrainArray[UNITY_INSTANCED_ARRAY_SIZE];
    };
#else
    float4 _TerrainPatchInstanceData;
#endif
float4x4 unity_ObjectToWorld;
struct A {
    float4 p : POSITION;
#if defined(INSTANCING_ON)
    uint instanceID : SV_InstanceID;
#endif
};
float4 vert(A a) : SV_POSITION {
#if defined(INSTANCING_ON)
    unity_InstanceID = a.instanceID + unity_BaseInstanceID;
    float4 tp = TerrainArray[unity_InstanceID]._TerrainPatchInstanceData;
#else
    float4 tp = _TerrainPatchInstanceData;
#endif
    return mul(unity_ObjectToWorld, a.p + tp);
}
float4 frag() : SV_Target { return float4(1, 1, 1, 1); }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(
                &program(source, false),
                &["INSTANCING_ON".into(), GPU_INSTANCING_BATCH.into()],
                false,
            )
            .unwrap();
        let tp = compiled
            .uniforms
            .iter()
            .find(|u| u.name == "_TerrainPatchInstanceData")
            .expect("_TerrainPatchInstanceData reflected");
        assert_eq!(tp.count, GPU_INSTANCING_MAX_COUNT);
        assert_eq!(tp.stride, 16);
        assert!(!tp.unread);
    }

    #[test]
    fn gpu_instancing_batch_honors_nomatrices_and_assumeuniformscaling_options() {
        let make_source = |options_pragma: &str| {
            format!(
                r#"
#pragma vertex vert
#pragma fragment frag
#pragma multi_compile_instancing
{options_pragma}
#if defined(INSTANCING_ON)
    #ifdef UNITY_FORCE_MAX_INSTANCE_COUNT
        #define UNITY_INSTANCED_ARRAY_SIZE UNITY_FORCE_MAX_INSTANCE_COUNT
    #else
        #define UNITY_INSTANCED_ARRAY_SIZE 2
    #endif
    static uint unity_InstanceID;
    cbuffer UnityDrawCallInfo {{ int unity_BaseInstanceID; int unity_InstanceCount; }};
    cbuffer UnityInstancing_PerDraw0 {{
        struct _type_PerDraw0 {{
            #ifndef UNITY_DONT_INSTANCE_OBJECT_MATRICES
                float4x4 unity_ObjectToWorldArray;
                #ifndef UNITY_ASSUME_UNIFORM_SCALING
                    float4x4 unity_WorldToObjectArray;
                #endif
            #endif
        }} unity_Builtins0Array[UNITY_INSTANCED_ARRAY_SIZE];
    }};
    cbuffer UnityInstancing_Terrain {{
        struct _type_Terrain {{
            float4 _TerrainPatchInstanceData;
        }} TerrainArray[UNITY_INSTANCED_ARRAY_SIZE];
    }};
#else
    float4 _TerrainPatchInstanceData;
#endif
cbuffer UnityPerDraw {{
    float4x4 unity_ObjectToWorld;
    float4x4 unity_WorldToObject;
}};
struct A {{
    float4 p : POSITION;
#if defined(INSTANCING_ON)
    uint instanceID : SV_InstanceID;
#endif
}};
struct V {{
    float4 p : SV_POSITION;
    float4 c : TEXCOORD0;
}};
V vert(A a) {{
    V o;
#if defined(INSTANCING_ON)
    unity_InstanceID = a.instanceID + unity_BaseInstanceID;
    float4 patch = TerrainArray[unity_InstanceID]._TerrainPatchInstanceData;
    #ifndef UNITY_DONT_INSTANCE_OBJECT_MATRICES
        #ifndef UNITY_ASSUME_UNIFORM_SCALING
            float4x4 m = unity_Builtins0Array[unity_InstanceID].unity_ObjectToWorldArray
                       + unity_Builtins0Array[unity_InstanceID].unity_WorldToObjectArray;
        #else
            float4x4 m = unity_Builtins0Array[unity_InstanceID].unity_ObjectToWorldArray;
        #endif
        o.p = mul(m, a.p + patch);
    #else
        o.p = mul(unity_ObjectToWorld, a.p + patch);
    #endif
    #ifdef UNITY_ASSUME_UNIFORM_SCALING
        o.c = float4(1, 0, 0, 1);
    #else
        o.c = float4(0, 1, 0, 1);
    #endif
#else
    o.p = mul(unity_ObjectToWorld, a.p + _TerrainPatchInstanceData);
    #ifdef UNITY_ASSUME_UNIFORM_SCALING
        o.c = float4(1, 0, 0, 1);
    #else
        o.c = float4(0, 1, 0, 1);
    #endif
#endif
    return o;
}}
float4 frag(V i) : SV_Target {{
#ifdef UNITY_ASSUME_UNIFORM_SCALING
    return i.c * float4(0.5, 1, 1, 1);
#else
    return i.c;
#endif
}}
"#
            )
        };

        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let with_options = compiler
            .compile(
                &program(
                    &make_source(
                        "#pragma instancing_options assumeuniformscaling\n#pragma instancing_options nomatrices",
                    ),
                    false,
                ),
                &["INSTANCING_ON".into(), GPU_INSTANCING_BATCH.into()],
                false,
            )
            .unwrap();
        assert!(
            !with_options
                .uniforms
                .iter()
                .any(|u| u.name == "unity_ObjectToWorldArray"
                    || u.name == "unity_WorldToObjectArray"),
            "nomatrices must keep unity_ObjectToWorld scalar rather than instancing a matrix array"
        );
        assert!(
            with_options
                .uniforms
                .iter()
                .any(|u| u.name == "unity_ObjectToWorld" && u.count == 1 && !u.unread),
            "nomatrices must still read per-draw unity_ObjectToWorld"
        );
        assert!(
            with_options
                .uniforms
                .iter()
                .any(|u| u.name == "_TerrainPatchInstanceData"
                    && u.count == GPU_INSTANCING_MAX_COUNT
                    && !u.unread)
        );
        assert!(
            with_options.vertex.contains("vec4<f32>(1f, 0f, 0f, 1f)"),
            "assumeuniformscaling must define UNITY_ASSUME_UNIFORM_SCALING in vertex stage"
        );
        assert!(
            with_options.fragment.contains("0.5"),
            "assumeuniformscaling must define UNITY_ASSUME_UNIFORM_SCALING in fragment stage"
        );

        // `assumeuniformscaling` alone: object-to-world remains instanced while world-to-object is omitted.
        let uniform_scaling_only = compiler
            .compile(
                &program(
                    &make_source("#pragma instancing_options assumeuniformscaling"),
                    false,
                ),
                &["INSTANCING_ON".into(), GPU_INSTANCING_BATCH.into()],
                false,
            )
            .unwrap();
        assert!(
            uniform_scaling_only
                .uniforms
                .iter()
                .any(|u| u.name == "unity_ObjectToWorldArray"
                    && u.count == GPU_INSTANCING_MAX_COUNT
                    && !u.unread),
            "without nomatrices, unity_ObjectToWorldArray must stay instanced"
        );
        assert!(
            !uniform_scaling_only
                .uniforms
                .iter()
                .any(|u| u.name == "unity_WorldToObjectArray"),
            "assumeuniformscaling alone must omit unity_WorldToObjectArray from PerDraw0"
        );
        assert!(
            uniform_scaling_only
                .vertex
                .contains("vec4<f32>(1f, 0f, 0f, 1f)"),
            "assumeuniformscaling alone must define UNITY_ASSUME_UNIFORM_SCALING in vertex stage"
        );
        assert!(
            uniform_scaling_only.fragment.contains("0.5"),
            "assumeuniformscaling alone must define UNITY_ASSUME_UNIFORM_SCALING in fragment stage"
        );

        // Control: without nomatrices/assumeuniformscaling, both object matrices are instanced as arrays.
        let without_options = compiler
            .compile(
                &program(&make_source(""), false),
                &["INSTANCING_ON".into(), GPU_INSTANCING_BATCH.into()],
                false,
            )
            .unwrap();
        assert!(
            without_options
                .uniforms
                .iter()
                .any(|u| u.name == "unity_ObjectToWorldArray"
                    && u.count == GPU_INSTANCING_MAX_COUNT
                    && !u.unread)
        );
        assert!(
            without_options
                .uniforms
                .iter()
                .any(|u| u.name == "unity_WorldToObjectArray"
                    && u.count == GPU_INSTANCING_MAX_COUNT
                    && !u.unread)
        );
        assert!(
            without_options.vertex.contains("vec4<f32>(0f, 1f, 0f, 1f)"),
            "without assumeuniformscaling, UNITY_ASSUME_UNIFORM_SCALING must remain undefined"
        );
        assert!(
            !without_options.fragment.contains("0.5"),
            "without assumeuniformscaling, UNITY_ASSUME_UNIFORM_SCALING must remain undefined in fragment stage"
        );

        // Control: non-instanced variant does not define UNITY_ASSUME_UNIFORM_SCALING.
        let non_instanced = compiler
            .compile(
                &program(
                    &make_source("#pragma instancing_options assumeuniformscaling nomatrices"),
                    false,
                ),
                &[],
                false,
            )
            .unwrap();
        assert!(
            non_instanced.vertex.contains("vec4<f32>(0f, 1f, 0f, 1f)"),
            "non-instanced variant must not receive GPU_INSTANCING_BATCH instancing_options defines"
        );
        assert!(
            !non_instanced.fragment.contains("0.5"),
            "non-instanced fragment stage must not receive GPU_INSTANCING_BATCH instancing_options defines"
        );

        // Precache key must distinguish pragmas with different instancing_options.
        let settings = Settings::default();
        let prog = program(&make_source(""), false);
        let variant = targets::Requirements::default().variant(&[], settings.device);
        let mut p_empty = Pragmas::default();
        let mut p_opts = Pragmas::default();
        p_opts.instancing_options.push("nomatrices".into());
        let selected = vec![
            "INSTANCING_ON".to_string(),
            GPU_INSTANCING_BATCH.to_string(),
        ];
        assert_ne!(
            precache::graphics_key(&settings, &prog, &selected, false, &[], &p_empty, &variant),
            precache::graphics_key(&settings, &prog, &selected, false, &[], &p_opts, &variant),
            "precache::graphics_key must include pragmas.instancing_options"
        );
        p_empty.instancing_options.push("nomatrices".into());
        assert_eq!(
            precache::graphics_key(&settings, &prog, &selected, false, &[], &p_empty, &variant),
            precache::graphics_key(&settings, &prog, &selected, false, &[], &p_opts, &variant)
        );
    }

    #[test]
    fn empty_member_declarations_are_dropped() {
        let out = drop_empty_declarations(
            "cbuffer C { float4 a;; float b; };\nvoid f() { for (;;) { break; } }\n",
        );
        assert!(out.contains("float4 a; float b;"), "{out}");
        assert!(out.contains("for (;;)"), "{out}");
    }

    #[test]
    fn bool_varyings_become_flat_integers() {
        // The glass shader's `bool needDiscard : COVERAGE;` varying (FXC: an integer, flat).
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
struct v2f { float4 pos : SV_POSITION; bool needDiscard : COVERAGE; bool2 pair : TEXCOORD1; };
v2f vert(float4 v : POSITION) { v2f o; o.pos = mul(unity_MatrixVP, v); o.needDiscard = v.y > 0.5; o.pair = bool2(true, v.x > 0); return o; }
float4 frag(v2f i, bool front : SV_IsFrontFace) : SV_Target { if (i.needDiscard) discard; return i.pair.y && front ? 1 : 0; }
"#;
        assert!(
            flat_bool_varyings("struct v { bool needDiscard : COVERAGE; };")
                .contains("nointerpolation uint needDiscard : COVERAGE;")
        );
        assert!(flat_bool_varyings("float4 f(bool front : SV_IsFrontFace)").contains("bool front"));
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
    }

    #[test]
    fn integer_varyings_interpolate_flat() {
        // Unity's custom render texture vertex program passes `uint primitiveID : TEXCOORD2;`.
        let source = r#"
#pragma vertex vert
#pragma fragment frag
struct v2f { float4 pos : SV_POSITION; uint id : TEXCOORD2; int2 pair : TEXCOORD3; float2 uv : TEXCOORD0; };
v2f vert(uint vertexID : SV_VertexID) { v2f o; o.pos = float4(vertexID & 1, vertexID >> 1, 0, 1); o.id = vertexID / 6; o.pair = int2(vertexID, -1); o.uv = o.pos.xy; return o; }
float4 frag(v2f i) : SV_Target { return float4(i.id, i.pair, i.uv.x); }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        assert!(
            compiled.vertex.contains("@interpolate(flat)"),
            "{}",
            compiled.vertex
        );
        assert!(
            compiled.fragment.contains("@interpolate(flat)"),
            "{}",
            compiled.fragment
        );
    }

    #[test]
    fn structured_float3_arrays_use_twelve_byte_elements() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
StructuredBuffer<float3> positions;
float4 vert(uint id : SV_VertexID) : SV_POSITION { return float4(positions[id], 1); }
float4 frag() : SV_Target { return 1; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        let module = naga::front::wgsl::parse_str(&compiled.vertex).unwrap();
        let mut strides = Vec::new();
        for (_, ty) in module.types.iter() {
            if let naga::TypeInner::Array {
                size: naga::ArraySize::Dynamic,
                stride,
                ..
            } = ty.inner
            {
                strides.push(stride);
            }
        }
        assert_eq!(strides, vec![12]);
    }

    #[test]
    fn mesh_replay_transfers_logical_ids_and_preserves_layout_options() {
        let source = format!(
            r#"
#pragma vertex vert
#pragma fragment frag
#pragma multi_compile_instancing
#pragma instancing_options assumeuniformscaling forcemaxcount:4
{MESH_INSTANCE_MACROS}
#define UNITY_INSTANCING_BUFFER_START(N)
#define UNITY_INSTANCING_BUFFER_END(N)
#define UNITY_DEFINE_INSTANCED_PROP(T,N) T N;
UNITY_INSTANCING_BUFFER_START(Props)
UNITY_DEFINE_INSTANCED_PROP(float4, _Tint)
UNITY_DEFINE_INSTANCED_PROP(float, _Weight)
UNITY_DEFINE_INSTANCED_PROP(float4x4, _Warp)
UNITY_INSTANCING_BUFFER_END(Props)
struct V {{ float4 pos : SV_POSITION; UNITY_VERTEX_INPUT_INSTANCE_ID }};
V vert(float4 p : POSITION, uint instanceID : SV_InstanceID) {{
    V o; o.pos = mul(_Warp, p); o.instanceID = instanceID; return o;
}}
float4 frag(V i) : SV_Target {{ UNITY_SETUP_INSTANCE_ID(i); return _Tint * _Weight + unity_InstanceID; }}
"#
        );
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(
                &program(&source, false),
                &[MESH_INSTANCE_REPLAY.into()],
                false,
            )
            .unwrap();
        assert_eq!(compiled.mesh_instance_stride, Some(96));
        assert!(compiled.mesh_instance_uniform_scaling);
        assert_eq!(compiled.mesh_instance_max_count, Some(4));
        assert!(compiled.vertex.contains("instance_index"));
        assert!(compiled.keywords.iter().any(|k| k == MESH_INSTANCE_REPLAY));
    }

    /// Shader cache 18: a program built from its vertex and instance ids reads no vertex inputs
    /// (it draws without vertex buffers); one with an attribute does.
    #[test]
    fn procedural_programs_read_no_vertex_inputs() {
        let procedural = r#"
#pragma vertex vert
#pragma fragment frag
float4 vert(uint id : SV_VertexID, uint inst : SV_InstanceID) : SV_POSITION { return float4(id, inst, 0, 1); }
float4 frag() : SV_Target { return 1; }
"#;
        let attribute = r#"
#pragma vertex vert
#pragma fragment frag
float4 vert(float4 v : POSITION, uint id : SV_VertexID) : SV_POSITION { return v + id; }
float4 frag() : SV_Target { return 1; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let reads = |compiler: &mut ShaderCompiler, source| {
            compiler
                .compile(&program(source, false), &[], false)
                .unwrap()
                .vertex_inputs
        };
        assert!(!reads(&mut compiler, procedural));
        assert!(reads(&mut compiler, attribute));
    }

    /// `Texture2DArray.Load` with a coordinate built from scalars (the layer from a material
    /// float) compiles: the integer coordinate types the SPIR-V reader needs to split the layer
    /// off are declared (it panicked before). The probe's `rt.arrayLoad.*` rows check the values
    /// read (tests/projects/textureformats).
    #[test]
    fn array_loads_with_coordinates_built_from_scalars_compile() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
Texture2DArray<float4> _ArrayTex;
Texture2DArray<uint4> _UIntArray;
float _Layer;
uint _Mip;
struct v2f { float4 pos : SV_POSITION; };
v2f vert(float4 v : POSITION) { v2f o; o.pos = v; return o; }
float4 frag(v2f i) : SV_Target
{
    uint4 u = _UIntArray.Load(uint4((uint)i.pos.x, 0u, 3u, _Mip));
    return _ArrayTex.Load(int4((int)i.pos.x, 0, (int)_Layer, 0)) + float4(u);
}
"#;
        for device in [
            unbound_graphics::GraphicsDevice::OpenGLCore,
            unbound_graphics::GraphicsDevice::Vulkan,
        ] {
            let mut compiler = ShaderCompiler::new(Settings {
                device,
                ..Settings::default()
            })
            .unwrap();
            let compiled = compiler
                .compile(&program(source, false), &[], false)
                .unwrap();
            let loads: Vec<&str> = compiled
                .fragment
                .lines()
                .filter(|l| l.contains("textureLoad("))
                .collect();
            assert_eq!(loads.len(), 2, "{}", compiled.fragment);
            assert!(
                loads.iter().any(|l| l.contains("_ArrayTex"))
                    && loads.iter().any(|l| l.contains("_UIntArray")),
                "{}",
                compiled.fragment
            );
        }
    }

    /// URP's debug display (`DEBUG_DISPLAY`): `||` of bool vectors (Debugging3D.hlsl's tile
    /// borders) and a switch whose grouped cases end in an `if` that returns on both branches
    /// (DebuggingFullscreen.hlsl's full-screen views, inlined) compile, and keep their values.
    #[test]
    fn debug_display_constructs_compile() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
uint _Mode;
float4 _Tile;
struct v2f { float4 pos : SV_POSITION; };
v2f vert(float4 v : POSITION) { v2f o; o.pos = v; return o; }
bool View(float2 uv, inout float4 c)
{
    switch (_Mode)
    {
        case 1:
        case 2:
        {
            if (uv.x > 0.5) { c = 1; return true; }
            else { return false; }
        }
        case 3:
            c = 0.25;
            return true;
        default:
        {
            return false;
        }
    }
}
float4 frag(v2f i) : SV_Target
{
    uint2 o = uint2(i.pos.xy) % 8u;
    bool border = any(o == 0 || o == (uint)_Tile.x - 1);
    bool inside = all(o > 1 && o < 6);
    float4 c = 0;
    if (View(i.pos.xy, c)) return c;
    return float4(border, inside, 0, 1);
}
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        let wgsl = &compiled.fragment;
        // Component-wise, as HLSL evaluates vector operators.
        assert!(wgsl.contains(") | (") && wgsl.contains(") & ("), "{wgsl}");
        // The grouped labels still share their case.
        assert!(wgsl.contains("case 2, 1: {"), "{wgsl}");
    }

    #[test]
    fn texture_slots_record_their_texel_type() {
        // Shader cache 15: float, integer and depth declarations give the slot its texel type;
        // integer slots cannot be filtered.
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
sampler2D _Filtered;
Texture2D<uint2> _Unsigned;
Texture2D<int4> _Signed;
Texture2D _Shadow;
SamplerComparisonState sampler_Shadow;
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, v); }
float4 frag(float4 p : SV_POSITION) : SV_Target
{
    uint2 u = _Unsigned.Load(int3(p.xy, 0));
    int4 s = _Signed.Load(int3(p.xy, 0));
    float c = _Shadow.SampleCmpLevelZero(sampler_Shadow, p.xy, 0.5);
    return tex2D(_Filtered, p.xy) + float4(u, s.x, c);
}
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        let slot = |name: &str| {
            let k = compiled.textures.iter().position(|t| t == name).unwrap();
            compiled.texture_slots[k]
        };
        assert_eq!(slot("_Filtered").sample, SampleKind::Float);
        assert_eq!(slot("_Unsigned").sample, SampleKind::Uint);
        assert_eq!(slot("_Signed").sample, SampleKind::Sint);
        assert_eq!(slot("_Shadow").sample, SampleKind::Depth);
        assert!(slot("_Unsigned").integer() && slot("_Signed").integer());
        assert!(!slot("_Filtered").integer() && !slot("_Shadow").integer());
        assert!(slot("_Shadow").depth() && slot("_Shadow").comparison);
    }

    /// Where a program samples through the sampler it names (the Vulkan device; the Manual
    /// excludes only OpenGL from inline samplers, and the Vulkan Editor applies them:
    /// tests/projects/samplerstates `Inline`, `--device vulkan`), an inline sampler is a slot
    /// with its state and the samples go through it; on OpenGL Core they go through the
    /// texture's own sampler.
    #[test]
    fn inline_samplers_keep_their_state_where_programs_name_their_samplers() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
Texture2D _A;
SamplerState sampler_A;
Texture2D _Shadow;
SamplerState sampler_LinearRepeat;
SamplerComparisonState sampler_PointClampCompare;
float4 vert(float4 position : POSITION) : SV_POSITION { return position; }
float4 frag(float4 position : SV_POSITION) : SV_Target {
    return _A.Sample(sampler_LinearRepeat, position.xy) + _A.Sample(sampler_A, position.xy)
        + _Shadow.SampleCmpLevelZero(sampler_PointClampCompare, position.xy, 0.5);
}
"#;
        // For every sample: the slot of its texture and of its sampler (by `textures` index;
        // further variables of a texture count as the texture).
        fn sampled(compiled: &Compiled) -> Vec<(String, String)> {
            let module = naga::front::wgsl::parse_str(&compiled.fragment).unwrap();
            let slots = compiled.textures.len() as u32;
            let mut found = std::collections::BTreeSet::new();
            let functions = module
                .functions
                .iter()
                .map(|(_, f)| f)
                .chain(module.entry_points.iter().map(|e| &e.function));
            for f in functions {
                let slot = |h: naga::Handle<naga::Expression>| match &f.expressions[h] {
                    naga::Expression::GlobalVariable(g) => {
                        let b = module.global_variables[*g].binding.as_ref().unwrap();
                        assert_eq!(b.group, 1);
                        match b.binding < 2 * slots {
                            true => b.binding / 2,
                            false => compiled.texture_aliases[(b.binding - 2 * slots) as usize],
                        }
                    }
                    other => panic!("not a variable: {other:?}"),
                };
                for (_, e) in f.expressions.iter() {
                    if let naga::Expression::ImageSample { image, sampler, .. } = e {
                        let name = |k: u32| compiled.textures[k as usize].clone();
                        found.insert((name(slot(*image)), name(slot(*sampler))));
                    }
                }
            }
            found.into_iter().collect()
        }
        let pairs = |list: &[(&str, &str)]| -> Vec<(String, String)> {
            list.iter()
                .map(|(t, s)| (t.to_string(), s.to_string()))
                .collect()
        };
        let compile = |device| {
            let mut compiler = ShaderCompiler::new(Settings {
                device,
                ..Settings::default()
            })
            .unwrap();
            compiler
                .compile(&program(source, false), &[], false)
                .unwrap()
        };
        let named = compile(unbound_graphics::GraphicsDevice::Vulkan);
        assert_eq!(
            sampled(&named),
            pairs(&[
                ("_A", "_A"),
                ("_A", "_LinearRepeat"),
                ("_Shadow", "_PointClampCompare")
            ])
        );
        let slot = |compiled: &Compiled, name: &str| {
            let k = compiled.textures.iter().position(|t| t == name).unwrap();
            compiled.texture_slots[k]
        };
        assert_eq!(
            slot(&named, "_LinearRepeat").inline,
            Some(InlineSampler {
                filter: 1,
                wrap: [0; 3],
                aniso: 1
            })
        );
        assert!(slot(&named, "_PointClampCompare").comparison);
        assert_eq!(
            slot(&named, "_PointClampCompare").inline,
            Some(InlineSampler {
                filter: 0,
                wrap: [1; 3],
                aniso: 1
            })
        );
        let own = compile(unbound_graphics::GraphicsDevice::OpenGLCore);
        assert_eq!(
            sampled(&own),
            pairs(&[("_A", "_A"), ("_Shadow", "_Shadow")])
        );
    }

    /// The state an inline sampler's name spells, word by word.
    #[test]
    fn inline_sampler_names_spell_filter_wraps_and_anisotropy() {
        let state = |name: &str| InlineSampler::parse(name).unwrap().unwrap();
        let spelt = |filter, wrap, aniso| InlineSampler {
            filter,
            wrap,
            aniso,
        };
        assert_eq!(state("sampler_PointClamp"), spelt(0, [1; 3], 1));
        assert_eq!(state("sampler_LinearRepeat"), spelt(1, [0; 3], 1));
        assert_eq!(state("my_trilinear_mirror_sampler"), spelt(2, [2; 3], 1));
        assert_eq!(state("sampler_LinearMirrorOnce"), spelt(1, [3; 3], 1));
        // A word with an axis letter is that axis's; the axes nothing names repeat.
        assert_eq!(
            state("sampler_LinearClampU_RepeatV"),
            spelt(1, [1, 0, 0], 1)
        );
        assert_eq!(
            state("sampler_PointClampU_ClampV_MirrorW"),
            spelt(0, [1, 1, 2], 1)
        );
        // `ClampUV` names U alone.
        assert_eq!(state("sampler_PointClampUV"), spelt(0, [1, 0, 0], 1));
        // A whole-sampler word with another word's axes over it.
        assert_eq!(state("sampler_LinearRepeat_ClampW"), spelt(1, [0, 0, 1], 1));
        assert_eq!(state("sampler_LinearClamp_MirrorU"), spelt(1, [2, 1, 1], 1));
        // `mirroronce` spells `mirror` too: the axes it leaves out mirror.
        assert_eq!(state("sampler_LinearMirrorOnceU"), spelt(1, [3, 2, 2], 1));
        assert_eq!(state("sampler_Linear_Clamp_Aniso8"), spelt(1, [1; 3], 8));
        assert_eq!(
            state("sampler_TrilinearRepeatAniso16"),
            spelt(2, [0; 3], 16)
        );
        assert_eq!(
            state("sampler_TrilinearRepeatAniso16x"),
            spelt(2, [0; 3], 16)
        );
        assert_eq!(state("my_linear_clamp_aniso4_sampler"), spelt(1, [1; 3], 4));
        assert_eq!(state("sampler_LinearClampCompare"), spelt(1, [1; 3], 1));
        // No filter or no wrap word: not an inline state.
        for name in [
            "sampler_MainTex",
            "sampler_Linear",
            "sampler_Clamp",
            "samplerunity_Lightmap",
        ] {
            assert_eq!(InlineSampler::parse(name), Ok(None), "{name}");
        }
        // Wrongly spelt states are the Editor's errors.
        for (name, error) in [
            ("sampler_PointLinearClamp", "only 1 filter mode"),
            (
                "sampler_LinearClampRepeat",
                "can't have both 'clamp' and 'repeat'",
            ),
            (
                "sampler_LinearClampMirror",
                "can't have both 'clamp' and 'mirror'",
            ),
            (
                "sampler_LinearClamp_MirrorOnceU",
                "can't have both 'clamp' and 'mirror'",
            ),
            (
                "sampler_LinearClampAniso3",
                "invalid anisotropic filter value",
            ),
            (
                "sampler_LinearClampAniso",
                "invalid anisotropic filter value",
            ),
            (
                "sampler_LinearClampAniso160",
                "invalid anisotropic filter value",
            ),
            (
                "sampler_TrilinearClamp_Aniso8_2",
                "invalid anisotropic filter value",
            ),
            (
                "my_linear_clamp_aniso3_sampler",
                "invalid anisotropic filter value",
            ),
        ] {
            let wrong = InlineSampler::parse(name).unwrap_err();
            assert!(wrong.contains(error), "{name}: {wrong}");
            assert!(wrong.contains(&name.to_ascii_lowercase()), "{wrong}");
            assert_eq!(InlineSampler::from_name(name), None);
        }
    }

    /// A wrongly spelt inline sampler is the Vulkan Editor's error, whether its name starts with
    /// `sampler` or not; OpenGL Core, which does not read the name, compiles the program and
    /// samples the texture's own state, and so does the macOS Editor's Metal compiler, which
    /// reads names but refuses no wrongly spelt one (tests/projects/samplerstates `Bad*`).
    #[test]
    fn a_wrongly_spelt_inline_sampler_is_refused_where_programs_name_their_samplers() {
        for (sampler, error) in [
            (
                "my_linear_clamp_aniso3_sampler",
                "invalid anisotropic filter value",
            ),
            ("sampler_PointLinearClamp", "only 1 filter mode"),
        ] {
            let source = format!(
                "#pragma vertex vert\n#pragma fragment frag\nTexture2D _B; SamplerState {sampler};\n\
                 float4 vert(float4 position : POSITION) : SV_POSITION {{ return position; }}\n\
                 float4 frag(float4 position : SV_POSITION) : SV_Target {{ return _B.Sample({sampler}, position.xy); }}\n"
            );
            let compile = |device| {
                let mut compiler = ShaderCompiler::new(Settings {
                    device,
                    ..Settings::default()
                })
                .unwrap();
                compiler.compile(&program(&source, false), &[], false)
            };
            let refused = compile(unbound_graphics::GraphicsDevice::Vulkan).unwrap_err();
            let refused = format!("{refused:#}");
            assert!(
                refused.contains("Unrecognized inline sampler name 'sampler")
                    && refused.contains(error),
                "{refused}"
            );
            let own = compile(unbound_graphics::GraphicsDevice::OpenGLCore).unwrap();
            assert!(own.textures.contains(&"_B".to_string()));
            let metal = compile(unbound_graphics::GraphicsDevice::Metal).unwrap();
            assert!(metal.textures.contains(&"_B".to_string()));
        }
    }

    /// The macOS Editor's Metal compiler reads a wrongly spelt inline name as the words it spells
    /// with the strict reading's precedence and nothing refused: a filter word over `Point`,
    /// `Clamp` over another wrap word (both measured with textures whose own states these differ
    /// from; see [`InlineSampler::read_leniently`]), an invalid anisotropic level taken as none
    /// (unmeasured). A Metal program's slot takes that state; Vulkan
    /// refuses the program; a correctly spelt name reads alike both ways.
    #[test]
    fn metal_reads_a_wrongly_spelt_inline_sampler_leniently() {
        let state = |filter, wrap| {
            Some(InlineSampler {
                filter,
                wrap: [wrap; 3],
                aniso: 1,
            })
        };
        for (name, expected) in [
            ("sampler_PointLinearClamp", state(1, 1)),
            ("sampler_LinearPointClamp", state(1, 1)),
            ("sampler_PointClampRepeat", state(0, 1)),
            ("sampler_PointClampMirror", state(0, 1)),
            ("sampler_PointMirrorClamp", state(0, 1)),
            // Filtered, as measured; trilinear rather than linear follows the strict reading's
            // precedence (without mips the capture does not tell them apart).
            ("sampler_TrilinearPointClamp", state(2, 1)),
            ("sampler_PointClampAniso3", state(0, 1)),
            ("my_point_clamp_aniso3_sampler", state(0, 1)),
        ] {
            assert!(InlineSampler::parse(name).is_err(), "{name}");
            assert_eq!(InlineSampler::read_leniently(name), expected, "{name}");
        }
        for name in [
            "sampler_PointClamp",
            "sampler_LinearRepeat_Aniso8",
            "sampler_B",
        ] {
            assert_eq!(
                InlineSampler::read_leniently(name),
                InlineSampler::from_name(name),
                "{name}"
            );
        }
        let source = "#pragma vertex vert\n#pragma fragment frag\nTexture2D _B; SamplerState sampler_PointLinearClamp;\n\
             float4 vert(float4 position : POSITION) : SV_POSITION { return position; }\n\
             float4 frag(float4 position : SV_POSITION) : SV_Target { return _B.Sample(sampler_PointLinearClamp, position.xy); }\n";
        let compile = |device| {
            let mut compiler = ShaderCompiler::new(Settings {
                device,
                ..Settings::default()
            })
            .unwrap();
            compiler.compile(&program(source, false), &[], false)
        };
        let metal = compile(unbound_graphics::GraphicsDevice::Metal).unwrap();
        let slot = metal
            .textures
            .iter()
            .position(|t| t == "_PointLinearClamp")
            .map(|k| metal.texture_slots[k].inline);
        assert_eq!(slot, Some(state(1, 1)), "{:?}", metal.textures);
        assert!(compile(unbound_graphics::GraphicsDevice::Vulkan).is_err());
    }

    /// The macOS Editor's Metal compiler resolves each stage's samplers against that stage's
    /// textures: a sampler named for a texture only the other stage uses is refused there, while
    /// Vulkan (both stages together) and OpenGL Core (the textures' own states) draw it
    /// (tests/projects/samplerstates `Vertex`, `UsedVertex`, `metal.jsonl`). A control: the same
    /// sampler with its texture in its own stage compiles on Metal.
    #[test]
    fn metal_resolves_each_stage_samplers_against_its_own_textures() {
        let source = |vertex: &str, fragment: &str| {
            format!(
                "#pragma vertex vert\n#pragma fragment frag\n\
                 Texture2D _A; SamplerState sampler_A; Texture2D _B; SamplerState sampler_B;\n\
                 struct V {{ float4 pos : SV_POSITION; float4 c : COLOR; }};\n\
                 V vert(float4 position : POSITION) {{ V o; o.pos = position; o.c = {vertex}; return o; }}\n\
                 float4 frag(V i) : SV_Target {{ return i.c + {fragment}; }}\n"
            )
        };
        let compile = |device, vertex: &str, fragment: &str| {
            let mut compiler = ShaderCompiler::new(Settings {
                device,
                ..Settings::default()
            })
            .unwrap();
            compiler.compile(&program(&source(vertex, fragment), false), &[], false)
        };
        // `sampler_B` samples `_A` in the vertex stage; `_B` is sampled in the fragment stage only.
        let (vertex, fragment) = (
            "_A.SampleLevel(sampler_B, position.xy, 0)",
            "_B.Sample(sampler_B, i.pos.xy)",
        );
        let refused =
            compile(unbound_graphics::GraphicsDevice::Metal, vertex, fragment).unwrap_err();
        assert!(
            format!("{refused:#}").contains("Unrecognized sampler 'sampler_b'"),
            "{refused:#}"
        );
        compile(unbound_graphics::GraphicsDevice::Vulkan, vertex, fragment).unwrap();
        compile(
            unbound_graphics::GraphicsDevice::OpenGLCore,
            vertex,
            fragment,
        )
        .unwrap();
        compile(
            unbound_graphics::GraphicsDevice::Metal,
            "_B.SampleLevel(sampler_B, position.xy, 0)",
            fragment,
        )
        .unwrap();
    }

    /// Where a program samples through the sampler it names, a sampler that is neither a
    /// texture's the program uses nor an inline state is an error, as in the Vulkan Editor
    /// ("Unrecognized sampler ... does not match any texture and is not a recognized inline
    /// name": tests/projects/samplerstates `Shapes`, `--device vulkan`); OpenGL Core, where
    /// the state is the texture's, draws it.
    #[test]
    fn a_sampler_of_no_texture_of_the_program_is_refused_where_programs_name_their_samplers() {
        let source = |fragment: &str| {
            format!(
                "#pragma vertex vert\n#pragma fragment frag\n\
                 TextureCube _Cube; SamplerState sampler_Cube; Texture2D _B; SamplerState sampler_B;\n\
                 float4 vert(float4 position : POSITION) : SV_POSITION {{ return position; }}\n\
                 float4 frag(float4 position : SV_POSITION) : SV_Target {{ return {fragment}; }}\n"
            )
        };
        let compile = |device, fragment: &str| {
            let mut compiler = ShaderCompiler::new(Settings {
                device,
                ..Settings::default()
            })
            .unwrap();
            compiler.compile(&program(&source(fragment), false), &[], false)
        };
        let vulkan = unbound_graphics::GraphicsDevice::Vulkan;
        // `_B` is declared, but the program does not use it.
        let unused =
            "_Cube.Sample(sampler_Cube, position.xyz) + _Cube.Sample(sampler_B, position.xyz)";
        let refused = compile(vulkan, unused).unwrap_err();
        assert!(
            format!("{refused:#}").contains("Unrecognized sampler 'sampler_b'"),
            "{refused:#}"
        );
        compile(unbound_graphics::GraphicsDevice::OpenGLCore, unused).unwrap();
        // Used, by a sample or a load, its sampler samples the cube (samplerstates
        // `UsedLoad`).
        for used in [
            "_Cube.Sample(sampler_B, position.xyz) + _B.Sample(sampler_B, position.xy)",
            "_Cube.Sample(sampler_B, position.xyz) + _B.Load(int3(0, 0, 0))",
        ] {
            compile(vulkan, used).unwrap();
        }
    }

    /// A texture sampled with and without comparisons is a slot of each kind of its property
    /// (the Unity 6000.0.71f1 Editor draws such programs: tests/projects/samplerstates CmpOwn,
    /// CmpInline, CmpOther): the depth texture with a comparison sampler, and the texture as
    /// its other samples read it.
    #[test]
    fn a_texture_sampled_with_and_without_comparisons_is_a_slot_of_each_kind() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
Texture2D _Shadow;
SamplerComparisonState sampler_Shadow;
Texture2D _B;
SamplerState sampler_B;
float4 vert(float4 position : POSITION) : SV_POSITION { return position; }
float4 frag(float4 position : SV_POSITION) : SV_Target {
    return float4(_Shadow.SampleCmpLevelZero(sampler_Shadow, position.xy, 0.5),
        _Shadow.Sample(sampler_B, position.xy).r, _B.Sample(sampler_B, position.xy).r, 1);
}
"#;
        // The (group, binding) of the texture and of the sampler of every sample, with
        // whether the sample compares.
        let samples = |wgsl: &str| {
            let module = naga::front::wgsl::parse_str(wgsl).unwrap();
            let mut found = std::collections::BTreeSet::new();
            let functions = module
                .functions
                .iter()
                .map(|(_, f)| f)
                .chain(module.entry_points.iter().map(|e| &e.function));
            for f in functions {
                let binding = |h: naga::Handle<naga::Expression>| match &f.expressions[h] {
                    naga::Expression::GlobalVariable(g) => {
                        let b = module.global_variables[*g].binding.as_ref().unwrap();
                        (b.group, b.binding)
                    }
                    other => panic!("not a variable: {other:?}"),
                };
                for (_, e) in f.expressions.iter() {
                    if let naga::Expression::ImageSample {
                        image,
                        sampler,
                        depth_ref,
                        ..
                    } = e
                    {
                        found.insert((binding(*image), binding(*sampler), depth_ref.is_some()));
                    }
                }
            }
            found.into_iter().collect::<Vec<_>>()
        };
        let compile = |device, source: &str| {
            let mut compiler = ShaderCompiler::new(Settings {
                device,
                ..Settings::default()
            })
            .unwrap();
            compiler
                .compile(&program(source, false), &[], false)
                .unwrap()
        };
        for device in [
            unbound_graphics::GraphicsDevice::OpenGLCore,
            unbound_graphics::GraphicsDevice::Vulkan,
        ] {
            let compiled = compile(device, source);
            assert_eq!(compiled.textures, ["_B", "_Shadow", "_Shadow"]);
            let kinds: Vec<_> = compiled
                .texture_slots
                .iter()
                .map(|slot| (slot.sample, slot.comparison))
                .collect();
            assert_eq!(
                kinds,
                [
                    (SampleKind::Float, false),
                    (SampleKind::Float, false),
                    (SampleKind::Depth, true)
                ]
            );
            assert!(compiled.texture_aliases.is_empty());
            // The comparison through the comparing slot; the other sample of `_Shadow`
            // through the texture's own sampler where the state is the texture's (OpenGL
            // Core), else through the sampler it names (`_B`'s).
            let plain_sampler = match device.samples_through_texture_state() {
                true => 3,
                false => 1,
            };
            assert_eq!(
                samples(&compiled.fragment),
                [
                    ((1, 0), (1, 1), false),
                    ((1, 2), (1, plain_sampler), false),
                    ((1, 4), (1, 5), true),
                ],
                "{device:?}"
            );
        }
        // The stages need not sample it alike: one compares, the other reads.
        let stages = r#"
#pragma vertex vert
#pragma fragment frag
Texture2D _Shadow;
SamplerComparisonState sampler_Shadow;
SamplerState sampler_PointClamp;
struct V { float4 position : SV_POSITION; float depth : TEXCOORD0; };
V vert(float4 position : POSITION) {
    V o;
    o.position = position;
    o.depth = _Shadow.SampleLevel(sampler_PointClamp, position.xy, 0).r;
    return o;
}
float4 frag(V i) : SV_Target {
    return i.depth + _Shadow.SampleCmpLevelZero(sampler_Shadow, i.position.xy, 0.5);
}
"#;
        let compiled = compile(unbound_graphics::GraphicsDevice::OpenGLCore, stages);
        let shadow: Vec<_> = compiled
            .textures
            .iter()
            .zip(&compiled.texture_slots)
            .filter(|(name, _)| *name == "_Shadow")
            .map(|(_, slot)| (slot.sample, slot.comparison))
            .collect();
        assert_eq!(
            shadow,
            [(SampleKind::Float, false), (SampleKind::Depth, true)]
        );
        // A texture that is only compared, or only read, stays one slot.
        let only = r#"
#pragma vertex vert
#pragma fragment frag
Texture2D _Shadow;
SamplerComparisonState sampler_Shadow;
float4 vert(float4 position : POSITION) : SV_POSITION { return position; }
float4 frag(float4 position : SV_POSITION) : SV_Target {
    return _Shadow.SampleCmpLevelZero(sampler_Shadow, position.xy, 0.5);
}
"#;
        let compiled = compile(unbound_graphics::GraphicsDevice::OpenGLCore, only);
        assert_eq!(compiled.textures, ["_Shadow"]);
        assert!(compiled.texture_slots[0].depth() && compiled.texture_slots[0].comparison);
    }

    /// A program that writes the depth has a variant without that output, for targets without
    /// a depth buffer: its colors stay where they were; a program that writes only the depth
    /// writes nothing then, and one that writes no depth has no variant.
    #[test]
    fn a_depth_output_can_be_left_out() {
        let compile = |frag: &str| {
            let source = format!(
                "#pragma vertex vert\n#pragma fragment frag\n\
                 float4 vert(float4 position : POSITION) : SV_POSITION {{ return position; }}\n{frag}\n"
            );
            let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
            compiler
                .compile(&program(&source, false), &[], false)
                .unwrap()
        };
        // The fragment entry's outputs: a color's location, None for the depth.
        let outputs = |wgsl: &str, entry: &str| -> Vec<Option<u32>> {
            let module = naga::front::wgsl::parse_str(wgsl).unwrap();
            let function = &module
                .entry_points
                .iter()
                .find(|e| e.name == entry)
                .unwrap()
                .function;
            let Some(result) = &function.result else {
                return Vec::new();
            };
            let output = |binding: &Option<naga::Binding>| match binding {
                Some(naga::Binding::Location { location, .. }) => Some(*location),
                Some(naga::Binding::BuiltIn(naga::BuiltIn::FragDepth)) => None,
                other => panic!("an output bound to {other:?}"),
            };
            match &module.types[result.ty].inner {
                naga::TypeInner::Struct { members, .. } => {
                    members.iter().map(|m| output(&m.binding)).collect()
                }
                _ => vec![output(&result.binding)],
            }
        };
        let both = compile(
            "void frag(out float4 a : SV_Target0, out float d : SV_Depth, out float4 b : SV_Target1) { a = 1; d = 0.5; b = 2; }",
        );
        assert_eq!(
            outputs(&both.fragment, &both.fragment_entry),
            [Some(0), None, Some(1)]
        );
        let (wgsl, entry) = without_depth_output(&both.fragment).unwrap().unwrap();
        assert_eq!(outputs(&wgsl, &entry), [Some(0), Some(1)]);
        let only = compile("float frag() : SV_Depth { return 0.5; }");
        assert_eq!(outputs(&only.fragment, &only.fragment_entry), [None]);
        let (wgsl, entry) = without_depth_output(&only.fragment).unwrap().unwrap();
        assert!(outputs(&wgsl, &entry).is_empty());
        let color = compile("float4 frag() : SV_Target { return 1; }");
        assert_eq!(without_depth_output(&color.fragment).unwrap(), None);
    }

    /// OpenGL's shading language cannot read a depth texture with `Load`: a program that
    /// compares a texture and reads it with `Load` is refused where the device is drawn
    /// through OpenGL, and compiles elsewhere, for the same device drawn by another backend
    /// too.
    #[test]
    fn a_compared_texture_read_with_load_is_refused_in_opengl_shading_language() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
Texture2D _Shadow;
SamplerComparisonState sampler_Shadow;
float4 vert(float4 position : POSITION) : SV_POSITION { return position; }
float4 frag(float4 position : SV_POSITION) : SV_Target {
    return _Shadow.SampleCmpLevelZero(sampler_Shadow, position.xy, 0.5) + _Shadow.Load(int3(0, 0, 0));
}
"#;
        let compile = |device, opengl_shading_language| {
            let mut compiler = ShaderCompiler::new(Settings {
                device,
                opengl_shading_language,
                ..Settings::default()
            })
            .unwrap();
            compiler.compile(&program(source, false), &[], false)
        };
        let opengl = unbound_graphics::GraphicsDevice::OpenGLCore;
        let refused = compile(opengl, true).unwrap_err();
        assert!(
            format!("{refused:#}").contains("compared and read with Load"),
            "{refused:#}"
        );
        compile(opengl, false).unwrap();
        compile(unbound_graphics::GraphicsDevice::Vulkan, false).unwrap();
    }

    /// A fragment program's outputs go where their semantics say, by the DX9 names too, which
    /// Unity's HLSLSupport.cginc spells `SV_Target<n>` and `SV_Depth` as: a color into the
    /// target of its index whatever order the outputs are declared in, the depth as the
    /// depth (the Unity 6000.0.71f1 Editor stores it: tests/projects/samplerstates `*.split`).
    #[test]
    fn fragment_outputs_go_where_their_semantics_say() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4 vert(float4 position : POSITION) : SV_POSITION { return position; }
void frag(out uint4 second : COLOR1, out float depth : DEPTH, out float4 first : COLOR0,
    out int4 fourth : SV_Target3)
{
    first = 1; second = 2; fourth = 4; depth = 0.5;
}
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        let module = naga::front::wgsl::parse_str(&compiled.fragment).unwrap();
        let result = module.entry_points[0].function.result.as_ref().unwrap();
        let naga::TypeInner::Struct { members, .. } = &module.types[result.ty].inner else {
            panic!("the outputs are not a struct");
        };
        let mut outputs: Vec<_> = members
            .iter()
            .map(|member| {
                let kind = module.types[member.ty].inner.scalar_kind().unwrap();
                match member.binding.as_ref().unwrap() {
                    naga::Binding::Location { location, .. } => (Some(*location), kind),
                    naga::Binding::BuiltIn(naga::BuiltIn::FragDepth) => (None, kind),
                    other => panic!("an output bound to {other:?}"),
                }
            })
            .collect();
        outputs.sort_by_key(|(location, _)| *location);
        assert_eq!(
            outputs,
            [
                (None, naga::ScalarKind::Float),
                (Some(0), naga::ScalarKind::Float),
                (Some(1), naga::ScalarKind::Uint),
                (Some(3), naga::ScalarKind::Sint),
            ]
        );
    }

    #[test]
    fn only_filtered_float_main_textures_use_the_legacy_layout() {
        for (declaration, expression, sample, legacy) in [
            (
                "sampler2D _MainTex;",
                "tex2D(_MainTex, p.xy)",
                SampleKind::Float,
                true,
            ),
            (
                "Texture2D<uint4> _MainTex;",
                "asfloat(_MainTex.Load(int3(p.xy, 0)))",
                SampleKind::Uint,
                false,
            ),
            (
                "Texture2D<int4> _MainTex;",
                "float4(_MainTex.Load(int3(p.xy, 0)))",
                SampleKind::Sint,
                false,
            ),
            (
                "Texture2D _MainTex; SamplerComparisonState sampler_MainTex;",
                "_MainTex.SampleCmpLevelZero(sampler_MainTex, p.xy, 0.5)",
                SampleKind::Depth,
                false,
            ),
        ] {
            let source = format!(
                r#"
#pragma vertex vert
#pragma fragment frag
{declaration}
float4 vert(float4 p : POSITION) : SV_POSITION {{ return p; }}
float4 frag(float4 p : SV_POSITION) : SV_Target {{ return {expression}; }}
"#
            );
            let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
            let compiled = compiler
                .compile(&program(&source, false), &[], false)
                .unwrap();
            assert_eq!(compiled.main_texture, legacy, "{declaration}");
            if legacy {
                assert!(compiled.textures.is_empty());
            } else {
                assert_eq!(compiled.textures, ["_MainTex"]);
                assert_eq!(compiled.texture_slots[0].sample, sample);
            }
        }
    }

    #[test]
    fn functions_write_copies_of_the_globals_they_assign() {
        // Writes FXC allows: a uniform changed for the rest of the invocation.
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
cbuffer UnityPerCamera { float4 _Time; float4 _SinTime; };
float4 _MainTex_ST;
float4 _Tiling;
float4 vert(float4 v : POSITION, float4 c : COLOR) : SV_POSITION
{
    _MainTex_ST.xyzw = _Tiling.xyzw;
    _MainTex_ST.zw -= _MainTex_ST.xy / 4;
    _Time *= c.g;
    return mul(unity_MatrixVP, v) + _MainTex_ST * _Time.y + _SinTime;
}
float4 frag() : SV_Target { return _MainTex_ST; }
"#;
        let out = writable_globals(source);
        assert!(
            out.contains("static float4 _Time__unbound = _Time;"),
            "{out}"
        );
        assert!(out.contains("static float4 _MainTex_ST__unbound = _MainTex_ST;"));
        assert!(out.contains("_MainTex_ST__unbound.zw -= _MainTex_ST__unbound.xy / 4;"));
        assert!(out.contains("float4 _Tiling;\nfloat4 vert"), "{out}");
        assert!(!out.contains("_SinTime__unbound"));
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        assert!(compiled.uniforms.iter().any(|u| u.name == "_MainTex_ST"));
    }

    /// A global with an initializer is a uniform too (URP's FXAA keeps a paper-white value in
    /// one); a `static` one or a constant stays as it is.
    #[test]
    fn initialized_globals_a_function_writes_get_copies() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
float2 g_PaperWhite = 0.0.xx;
static float g_Scale = 2.0;
float Luma(float4 c) { return c.y * g_PaperWhite.y * g_Scale; }
float4 vert(float4 v : POSITION, float4 c : COLOR) : SV_POSITION
{
    g_PaperWhite = c.xy;
    g_Scale = 3.0;
    return mul(unity_MatrixVP, v) * Luma(c);
}
float4 frag() : SV_Target { return 1; }
"#;
        let out = writable_globals(source);
        assert!(
            out.contains("static float2 g_PaperWhite__unbound = g_PaperWhite;"),
            "{out}"
        );
        assert!(out.contains("c.y * g_PaperWhite__unbound.y"), "{out}");
        assert!(!out.contains("g_Scale__unbound"), "{out}");
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
    }

    /// An include that requires a target (`#error` below 4.5) before the pass's `#pragma
    /// target 4.5` (URP's FSR passes): the pragmas are read under that target and the variant
    /// compiles; without the pragma it fails on the `#error`.
    #[test]
    fn a_target_check_before_the_target_pragma_compiles() {
        let body = r#"
#if SHADER_TARGET < 45
#error needs 4.5
#endif
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, v); }
float4 frag() : SV_Target { return 1; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let targeted = program(&format!("{body}#pragma target 4.5\n"), false);
        assert_eq!(
            compiler
                .pragmas(&targeted, false)
                .unwrap()
                .requirements
                .plain_target(),
            45
        );
        compiler.compile(&targeted, &[], false).unwrap();
        let untargeted = program(body, false);
        assert_eq!(
            compiler
                .pragmas(&untargeted, false)
                .unwrap()
                .requirements
                .plain_target(),
            25
        );
        let error = compiler.compile(&untargeted, &[], false).unwrap_err();
        assert!(format!("{error:#}").contains("needs 4.5"), "{error:#}");
    }

    /// A target or feature name Unity does not know is warned of once per shader file, naming
    /// the file, however many passes, variants and repeated lines read it; it is left out.
    #[test]
    fn unknown_requirement_names_are_warned_of_once_per_shader_file() {
        let body = "#pragma vertex vert\n#pragma fragment frag\n#pragma target 9.9\n#pragma target 9.9\n\
                    #pragma require mrt4 nonsense\n#pragma require nonsense\n\
                    float4 vert(float4 v : POSITION) : SV_POSITION { return v; }\n\
                    float4 frag() : SV_Target { return 1; }\n";
        let pass = |file: &str, n: u32| Program {
            file: PathBuf::from(file),
            source: format!("// pass {n}\n{body}"),
            cg: false,
            light_mode: None,
        };
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let first = compiler
            .pragmas(&pass("Assets/A.shader", 0), false)
            .unwrap();
        assert_eq!(
            first.requirements.unknown,
            [
                "`#pragma target 9.9` names no shader target",
                "`#pragma require nonsense` names no GPU feature"
            ]
        );
        // Left out: the plain target is mrt4's alone.
        assert_eq!(first.requirements.plain_target(), 30);
        for p in [pass("Assets/A.shader", 1), pass("Assets/B.shader", 0)] {
            compiler.pragmas(&p, false).unwrap();
            compiler.pragmas(&p, true).unwrap();
            compiler.compile(&p, &[], false).unwrap();
        }
        let mut warned: Vec<String> = compiler
            .warned
            .iter()
            .map(|(file, what)| left_out_warning(file, what))
            .collect();
        warned.sort();
        // Each pass, reading and variant above went through the guard: none warns again.
        let a = Path::new("Assets/A.shader");
        assert_eq!(compiler.warn_left_out(a, &first.requirements.unknown), 0);
        let c = Path::new("Assets/C.shader");
        assert_eq!(compiler.warn_left_out(c, &first.requirements.unknown), 2);
        assert_eq!(
            warned,
            [
                "Assets/A.shader: `#pragma require nonsense` names no GPU feature: left out",
                "Assets/A.shader: `#pragma target 9.9` names no shader target: left out",
                "Assets/B.shader: `#pragma require nonsense` names no GPU feature: left out",
                "Assets/B.shader: `#pragma target 9.9` names no shader target: left out",
            ]
        );
    }

    /// A variant's target and GPU features come from the lines that apply to it (the measured
    /// rules are tested in `targets`): RW textures on OpenGL Core from 4.5, a keyword's target
    /// for its variants only.
    #[test]
    fn a_variant_defines_its_target_and_gpu_features() {
        let compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let p = program("#pragma vertex v\n", false);
        let defines = |lines: &[&str], keywords: &[&str]| {
            let mut requirements = targets::Requirements::default();
            for line in lines {
                let words: Vec<String> = line.split_whitespace().map(String::from).collect();
                requirements.target(&words);
            }
            let keywords: Vec<String> = keywords.iter().map(|k| k.to_string()).collect();
            let variant = requirements.variant(&keywords, compiler.settings.device);
            compiler.defines(&p, &keywords, &[], &variant, true, "SHADER_STAGE_VERTEX")
        };
        let has = |d: &[(String, String)], name: &str, value: &str| {
            d.iter().any(|(k, v)| k == name && v == value)
        };
        let d = defines(&["4.5"], &[]);
        assert!(has(&d, "SHADER_TARGET", "45"));
        assert!(has(&d, "SHADER_AVAILABLE_RANDOMWRITE", "1"));
        let d = defines(&["3.5"], &[]);
        assert!(has(&d, "SHADER_TARGET", "35"));
        assert!(!d.iter().any(|(k, _)| k == "SHADER_AVAILABLE_RANDOMWRITE"));
        let keyed = ["2.0", "4.5 DOTS_INSTANCING_ON"];
        assert!(has(&defines(&keyed, &[]), "SHADER_TARGET", "20"));
        let d = defines(&keyed, &["DOTS_INSTANCING_ON"]);
        assert!(has(&d, "SHADER_TARGET", "45"));
        assert!(has(&d, "SHADER_AVAILABLE_COMPUTE", "1"));
    }

    #[test]
    fn deeply_nested_expressions_read_back() {
        // An unrolled loop folds into one expression 256 calls deep (the post-processing
        // histogram), deeper than WGSL parsers recurse.
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
float _Values[256];
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, v); }
float4 frag() : SV_Target
{
    float m = 0;
    [unroll] for (uint i = 0; i < 256; i++) m = max(m, _Values[i]);
    return m;
}
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
    }

    #[test]
    fn half_literals_become_float_literals() {
        assert_eq!(
            half_literals(
                "x * (1.0h / 255.0h) + 2h - .5H + 1e3h + 0x1Fu + f1h + h2 + 1.0hx + 3.0f"
            ),
            "x * (1.0 / 255.0) + 2.0 - .5 + 1e3 + 0x1Fu + f1h + h2 + 1.0hx + 3.0f"
        );
        // A uint times half literals, as URP's PackMaterialFlags does, compiles.
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
uint _Flags;
float Pack(uint materialFlags) { return materialFlags * (1.0h / 255.0h); }
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, v); }
float4 frag() : SV_Target { return Pack(_Flags); }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
    }

    #[test]
    fn constructor_statements_are_expressions() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, v); }
float4 frag(float4 c : COLOR) : SV_Target
{
    half4(c.rgb, 1.0);
    float x = 1; float4 y = float4(x, 0, 0, 1);
    return y + c;
}
"#;
        let out = constructor_statements(source);
        assert!(out.contains("(half4(c.rgb, 1.0));"), "{out}");
        assert!(out.contains("float4 y = float4(x, 0, 0, 1);"));
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
    }

    #[test]
    fn type_named_semantics_are_renamed() {
        let source = "struct v2f { float4 v : SV_POSITION; half3 other : half3; float x : TEXCOORD0; };\nfloat f(bool c) { return c ? 1 : float2(0, 0).x; }";
        let out = rename_type_semantics(source);
        assert!(out.contains("half3 other : UNBOUND_half3;"), "{out}");
        assert!(out.contains("float x : TEXCOORD0;"));
        assert!(out.contains("1 : float2(0, 0)"));
    }

    #[test]
    fn duplicate_min_precision_overloads_are_dropped() {
        let source = "#line 1 \"a\"\nmin16float F(min16float x) { return x; } float F(float x) { return x; }\nfloat2 F(float2 x) { return x; }\nstruct S { float a; };\nfloat G(float x) { if (x > 0) { return 1; } return 0; }\nfloat G(min16float x) { return 2; }\n";
        let out = drop_duplicate_overloads(source);
        assert_eq!(
            out.matches(" F(").count() + out.matches("\nF(").count(),
            2,
            "{out}"
        );
        assert!(out.contains("float2 F(float2 x)"));
        assert!(out.contains("struct S"));
        assert!(out.contains("return 1;"));
        assert!(!out.contains("return 2;"));
    }

    const PROGRAM: &str = r#"
#pragma vertex vert
#pragma fragment frag
#pragma multi_compile __ FANCY
#pragma shader_feature _EMISSION
float4x4 unity_ObjectToWorld;
float4x4 unity_MatrixVP;
float4 _Color;
float _Cutoff;
sampler2D _MainTex;
sampler2D _Mask;
struct appdata { float4 vertex : POSITION; float4 color : COLOR; float2 uv : TEXCOORD0; };
struct v2f { float4 pos : SV_POSITION; float4 color : COLOR; float2 uv : TEXCOORD0; };
v2f vert(appdata v)
{
    v2f o;
    o.pos = mul(unity_MatrixVP, mul(unity_ObjectToWorld, v.vertex));
    o.color = v.color * _Color;
    o.uv = v.uv;
    return o;
}
float4 frag(v2f i) : SV_Target
{
    float4 c = tex2D(_MainTex, i.uv) * tex2D(_Mask, i.uv).a * i.color;
#ifdef FANCY
    c.rgb *= 2;
#endif
    clip(c.a - _Cutoff);
    return c;
}
"#;

    fn program(source: &str, cg: bool) -> Program {
        Program {
            file: PathBuf::from("Test.shader"),
            source: source.to_string(),
            cg,
            light_mode: None,
        }
    }

    /// Metal's framebuffer fetch path is compiled: an `inout` color target reads the copy of
    /// the target the renderer makes before the draw (tests/projects/shadertargets `fetch.*`).
    #[test]
    fn framebuffer_fetch_paths_read_the_copy_of_the_target() {
        let mut defines: Vec<String> = DESKTOP_DEFINES.iter().map(|d| d.to_string()).collect();
        defines.push(FRAMEBUFFER_FETCH_AVAILABLE.into());
        let mut compiler = ShaderCompiler::new(Settings {
            unity_version: 6000071,
            platform_defines: defines,
            device: unbound_graphics::GraphicsDevice::Metal,
            ..Default::default()
        })
        .unwrap();
        let fetching = PROGRAM.replace(
            "float4 frag(v2f i) : SV_Target\n{",
            "#if !defined(UNITY_FRAMEBUFFER_FETCH_AVAILABLE) || !defined(UNITY_FRAMEBUFFER_FETCH_ENABLED)\n\
             #error the fetch path is not compiled\n\
             #endif\n\
             void frag(v2f i, inout float4 target : SV_Target)\n{\n\
             target = target * 0.5 + 0.25;\n\
             }\n\
             float4 unused(v2f i)\n{",
        );
        assert_ne!(fetching, PROGRAM);
        let compiled = compiler
            .compile(&program(&fetching, false), &[], false)
            .unwrap();
        assert_eq!(compiled.framebuffer_fetch, 1);
        assert!(compiled.textures.iter().any(|t| *t == fetch::texture(0)));
        // Its variant for a multisampled target reads the fragment's own sample of a
        // multisampled copy.
        let samples = compiler
            .compile(
                &program(&fetching, false),
                &[FETCH_MULTISAMPLED.into()],
                false,
            )
            .unwrap();
        assert_eq!(samples.framebuffer_fetch, 1);
        assert!(
            samples.fragment.contains("texture_multisampled_2d"),
            "{}",
            samples.fragment
        );
        assert!(
            samples.fragment.contains("sample_index"),
            "{}",
            samples.fragment
        );
        assert!(!compiled.fragment.contains("texture_multisampled_2d"));
        // Without framebuffer fetch (another device) an inout color target is not read.
        let mut other = ShaderCompiler::new(Settings {
            unity_version: 6000071,
            platform_defines: DESKTOP_DEFINES.iter().map(|d| d.to_string()).collect(),
            ..Default::default()
        })
        .unwrap();
        let unread = PROGRAM.replace(
            "float4 frag(v2f i) : SV_Target\n{",
            "void frag(v2f i, inout float4 target : SV_Target)\n{\ntarget = 1;\n}\nfloat4 unused(v2f i)\n{",
        );
        // An inout color target is not read there: this program's fails to compile, its input
        // clashing with the varying at its location (HLSLSupport.cginc describes such a
        // parameter as a compiler error without fetch).
        let error = other
            .compile(&program(&unread, false), &[], false)
            .unwrap_err();
        assert!(format!("{error:#}").contains("location"), "{error:#}");
        // A program without one reads nothing.
        let plain = compiler
            .compile(&program(PROGRAM, false), &[], false)
            .unwrap();
        assert_eq!(plain.framebuffer_fetch, 0);
        assert!(!plain.textures.iter().any(|t| *t == fetch::texture(0)));
    }

    #[test]
    fn a_program_is_fitted_to_the_renderer() {
        let mut compiler = ShaderCompiler::new(Settings {
            unity_version: 6000071,
            platform_defines: DESKTOP_DEFINES.iter().map(|d| d.to_string()).collect(),
            ..Default::default()
        })
        .unwrap();
        let p = program(PROGRAM, false);
        let pragmas = compiler.pragmas(&p, false).unwrap();
        assert_eq!(pragmas.vertex.as_deref(), Some("vert"));
        // multi_compile with "__" and shader_feature are optional; a material picks from them.
        assert!(pragmas.select(&[]).is_empty());
        assert_eq!(
            pragmas.select(&["FANCY".into(), "OTHER".into()]),
            vec!["FANCY".to_string()]
        );

        let c = compiler.compile(&p, &["FANCY".into()], false).unwrap();
        assert_eq!(c.keywords, vec!["FANCY".to_string()]);
        assert_eq!(c.textures, vec!["_Mask".to_string()]);
        assert!(c.main_texture);
        let u = |n: &str| {
            c.uniforms
                .iter()
                .find(|u| u.name == n)
                .unwrap_or_else(|| panic!("{n}: {:?}", c.uniforms))
        };
        assert_eq!(
            (u("unity_MatrixVP").rows, u("unity_MatrixVP").columns),
            (4, 4)
        );
        assert_eq!(u("_Color").rows, 4);
        assert_eq!((u("_Cutoff").rows, u("_Cutoff").scalar), (1, Scalar::Float));
        assert!(c.uniform_size >= u("_Cutoff").offset + 4);
        // Inputs at the renderer's locations: position 0, color 3, uv0 4.
        for location in ["@location(0)", "@location(3)", "@location(4)"] {
            assert!(c.vertex.contains(location), "{location}:\n{}", c.vertex);
        }
        // The per-draw color and the depth remap.
        assert!(c.vertex.contains("unbound_draw"), "{}", c.vertex);
        assert!(c.vertex.contains("0.5f"), "{}", c.vertex);
        assert!(
            c.fragment.contains("@group(2) @binding(0)"),
            "{}",
            c.fragment
        );
        assert!(
            c.fragment.contains("@group(1) @binding(1)"),
            "{}",
            c.fragment
        );
        assert!(
            c.fragment.contains("@group(0) @binding(0)"),
            "{}",
            c.fragment
        );
        // A variant is compiled once.
        let again = compiler.compile(&p, &["FANCY".into()], false).unwrap();
        assert!(Arc::ptr_eq(&c, &again));
    }

    #[test]
    fn multisampled_loads_preserve_their_sample_count_and_main_texture_slot() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
Texture2DMS<float4> _MainTex;
Texture2D<float4> _Ordinary;
float4 vert(float4 v : POSITION) : SV_POSITION { return v; }
float4 frag() : SV_Target {
    uint w, h, samples; _MainTex.GetDimensions(w, h, samples);
    return _MainTex.Load(int2(0, 0), samples - 1) + _Ordinary.Load(int3(0, 0, 0));
}
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        assert!(!compiled.main_texture);
        let slot = |name| {
            compiled.texture_slots[compiled.textures.iter().position(|n| n == name).unwrap()]
        };
        assert!(slot("_MainTex").multisampled);
        assert!(!slot("_Ordinary").multisampled);
        assert!(compiled.fragment.contains("texture_multisampled_2d<f32>"));
        assert!(compiled.fragment.contains("textureNumSamples"));
    }

    #[test]
    fn the_dx9_position_semantic_is_the_position() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
struct v2f { float4 vertex : POSITION; float2 uv : TEXCOORD0; };
v2f vert(float4 v : POSITION, float2 uv : TEXCOORD0) { v2f o; o.vertex = mul(unity_MatrixVP, v); o.uv = uv; return o; }
float4 frag(v2f i) : COLOR { return float4(i.uv, 0, 1); }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let c = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        assert!(c.vertex.contains("@builtin(position)"), "{}", c.vertex);
        // The position is no interpolated value: the uv keeps its location in both stages.
        assert!(c.vertex.contains("@location(1)"), "{}", c.vertex);
        assert!(
            c.fragment.contains("fn frag(@location(1)"),
            "{}",
            c.fragment
        );
    }

    #[test]
    fn cbuffer_arrays_and_vectors_after_scalars_are_aligned_for_wgsl() {
        // A cbuffer array starts on a 16-byte register (glslang: 80, after a float ending at 68);
        // the WGSL is written without offsets, so the gap must stay. A float3 glslang packs after
        // a float moves to WGSL's 16-byte alignment.
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
float _A;
float _R[3];
float _S[3];
float _B;
float _T[3];
float _C;
float3 _V;
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, v) * (_R[1] + _S[1] + _T[1] + _A + _B + _C + _V.y); }
float4 frag() : SV_Target { return 1; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let c = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        let at = |name: &str| c.uniforms.iter().find(|u| u.name == name).unwrap().offset;
        assert_eq!(
            [
                at("_A"),
                at("_R"),
                at("_S"),
                at("_B"),
                at("_T"),
                at("_C"),
                at("_V")
            ],
            [64, 80, 128, 176, 192, 240, 256]
        );
        assert!(!c.uniforms.iter().any(|u| u.name.starts_with("unbound_pad")));
    }

    #[test]
    fn abs_of_a_matrix_is_per_component() {
        // SoftMask's editor variant compares matrices with abs(a - b).
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
float4x4 _GameVP;
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, v); }
float4 frag() : SV_Target { float4x4 d = abs(unity_MatrixVP - _GameVP); return d._m00 + d[1]; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
    }

    #[test]
    fn half_floats_kept_in_floats_unpack_in_any_stage() {
        // The Visual Effect Graph's curve sampling unpacks a curve's scale and start so, also
        // in the vertex program of an output that samples a curve.
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
float4 _Curve;
float4 vert(float4 v : POSITION) : SV_POSITION
{
    float scale = f16tof32(asuint(_Curve.x));
    float start = f16tof32(asuint(_Curve.x) >> 16);
    return mul(unity_MatrixVP, v * scale + start);
}
float4 frag() : SV_Target { return f32tof16(_Curve.y) / 65535.0; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        assert!(compiled.vertex.contains("unpack2x16float"));
        // The fragment program packs and does not unpack.
        assert!(!compiled.fragment.contains("unpack2x16float"));
        assert!(compiled.fragment.contains("pack2x16float("));
    }

    #[test]
    fn scalar_arrays_keep_their_stride() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
float _Widths[4];
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, v) * _Widths[1]; }
float4 frag() : SV_Target { return _Widths[2]; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let c = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        // 16 bytes per element, as the uniform block is filled.
        let widths = c.uniforms.iter().find(|u| u.name == "_Widths").unwrap();
        assert_eq!((widths.count, widths.stride), (4, 16));
    }

    #[test]
    fn short_fragment_outputs_become_vec4() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
float _Depth;
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, v); }
float frag() : SV_Target { return _Depth; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let c = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        assert!(c.fragment.contains("vec4<f32>"), "{}", c.fragment);
        let two = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
struct Out { float2 a : SV_Target0; float4 b : SV_Target1; };
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, v); }
Out frag() { Out o; o.a = 1; o.b = 2; return o; }
"#;
        let c = compiler.compile(&program(two, false), &[], false).unwrap();
        assert!(
            c.fragment.contains("UnboundFragmentOutput"),
            "{}",
            c.fragment
        );
    }

    #[test]
    fn structured_buffers_bind_in_group_3() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
float4x4 unity_MatrixVP;
StructuredBuffer<float4> _Positions;
ByteAddressBuffer _Colors;
RWStructuredBuffer<uint> _Hits;
struct V { float4 pos : SV_POSITION; float4 color : COLOR; };
V vert(uint id : SV_VertexID) { V o; o.pos = mul(unity_MatrixVP, _Positions[id]); o.color = asfloat(_Colors.Load4(id * 16)); return o; }
float4 frag(V i) : SV_Target { _Hits[0] = 1; return i.color + _Positions[0]; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let c = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        let names: Vec<(&str, bool)> = c
            .buffers
            .iter()
            .map(|b| (b.name.as_str(), b.read_only))
            .collect();
        assert_eq!(
            names,
            [("_Positions", true), ("_Colors", true), ("_Hits", false)],
            "{}",
            c.fragment
        );
        assert!(c.vertex.contains("@group(3) @binding(0)"), "{}", c.vertex);
        assert!(
            c.fragment.contains("@group(3) @binding(2)"),
            "{}",
            c.fragment
        );
    }

    #[test]
    fn written_buffers_keep_their_uav_register() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let registers = |decl: &str, compiler: &mut ShaderCompiler| {
            let source = format!(
                "#pragma vertex vert\n#pragma fragment frag\nStructuredBuffer<float4> _In;\n{decl}\n\
                 float4 vert(uint id : SV_VertexID) : SV_POSITION {{ return _In[id]; }}\n\
                 float4 frag(float4 p : SV_POSITION) : SV_Target {{ _Out[(uint)p.x] = 1; return 1; }}\n"
            );
            let c = compiler
                .compile(&program(&source, false), &[], false)
                .unwrap();
            c.buffers
                .iter()
                .map(|b| (b.name.clone(), b.register))
                .collect::<Vec<_>>()
        };
        assert_eq!(
            registers(
                "RWStructuredBuffer<uint> _Out : register(u3);",
                &mut compiler
            ),
            [("_In".to_string(), None), ("_Out".to_string(), Some(3))]
        );
        // Without a register, FXC places it after the render target: u1.
        assert_eq!(
            registers("RWStructuredBuffer<uint> _Out;", &mut compiler),
            [("_In".to_string(), None), ("_Out".to_string(), Some(1))]
        );
        // A hidden counter is part of its buffer's UAV: it takes no register.
        let source = "#pragma vertex vert\n#pragma fragment frag\n\
            AppendStructuredBuffer<uint> _App;\nRWStructuredBuffer<uint> _B;\n\
            float4 vert(float4 v : POSITION) : SV_POSITION { return v; }\n\
            float4 frag(float4 p : SV_POSITION) : SV_Target { _App.Append(1); _B[0] = 2; return 1; }\n";
        let c = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        let slots: Vec<_> = c
            .buffers
            .iter()
            .map(|b| (b.name.as_str(), b.register))
            .collect();
        assert_eq!(
            slots,
            [("_App", Some(1)), ("_App@count", None), ("_B", Some(2))]
        );
        assert_eq!(
            uav_registers(
                "RWStructuredBuffer<uint> _A : register( u2 );\nTexture2D _T : register(t1);\nRWByteAddressBuffer _B:register(u5, space0);"
            ),
            HashMap::from([("_A".to_string(), 2), ("_B".to_string(), 5)])
        );
    }

    #[test]
    fn cbuffers_merge_into_one_block() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
cbuffer UnityPerDraw { float4x4 unity_ObjectToWorld; float4 unity_LODFade; };
cbuffer UnityPerMaterial { float4 _BaseColor; float _Cutoff; };
float4x4 unity_MatrixVP;
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, mul(unity_ObjectToWorld, v)) * unity_LODFade.x; }
float4 frag() : SV_Target { return _BaseColor * _Cutoff; }
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let c = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        let u = |n: &str| {
            c.uniforms
                .iter()
                .find(|u| u.name == n)
                .unwrap_or_else(|| panic!("{n}: {:?}", c.uniforms))
        };
        let mut offsets = vec![
            u("unity_ObjectToWorld").offset,
            u("_BaseColor").offset,
            u("unity_MatrixVP").offset,
        ];
        offsets.sort();
        offsets.dedup();
        assert_eq!(offsets.len(), 3, "{:?}", c.uniforms);
        assert!(c.uniform_size >= u("_Cutoff").offset + 4);
        // They fit one uniform binding: the whole uniform data, at binding 0 alone.
        assert_eq!(
            c.uniform_bindings,
            vec![UniformBinding {
                offset: 0,
                size: c.uniform_size
            }]
        );
        assert!(!c.vertex.contains("@group(0) @binding(2)"), "{}", c.vertex);
    }

    /// cbuffers that together take more than a uniform binding holds (URP's Forward+ tile buffer
    /// is 64 KB alone) are packed into further bindings, each within the size, each cbuffer
    /// whole in one; the uniforms keep their offsets in the draw's uniform data.
    #[test]
    fn cbuffers_over_one_uniform_binding_take_further_bindings() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
cbuffer UnityPerDraw { float4x4 unity_ObjectToWorld; float4 unity_LODFade; };
cbuffer urp_TileBuffer { float4 urp_Tiles[4096]; };
cbuffer urp_ZBinBuffer { float4 urp_ZBins[1024]; };
cbuffer UnityPerMaterial { float4 _BaseColor; };
float4x4 unity_MatrixVP;
float4 vert(float4 v : POSITION) : SV_POSITION { return mul(unity_MatrixVP, mul(unity_ObjectToWorld, v)) * unity_LODFade.x; }
float4 frag(float4 p : SV_POSITION) : SV_Target
{
    uint i = (uint)p.x;
    return _BaseColor * urp_Tiles[i & 4095] + urp_ZBins[i & 1023];
}
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let c = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        let u = |n: &str| {
            c.uniforms
                .iter()
                .find(|u| u.name == n)
                .unwrap_or_else(|| panic!("{n}: {:?}", c.uniforms))
        };
        let bindings = &c.uniform_bindings;
        assert!(bindings.len() >= 2, "{bindings:?}");
        assert_eq!(bindings[0].offset, 0);
        for pair in bindings.windows(2) {
            assert!(
                pair[0].offset + pair[0].size <= pair[1].offset,
                "{bindings:?}"
            );
        }
        for b in bindings {
            assert!(b.size <= UNIFORM_BINDING_BYTES, "{bindings:?}");
            assert_eq!(b.offset % UNIFORM_BINDING_ALIGN, 0, "{bindings:?}");
        }
        assert!(c.uniform_size >= bindings.last().map_or(0, |b| b.offset + b.size));
        // Every uniform and cbuffer lies whole in one binding.
        let within = |offset: u32, size: u32| {
            bindings
                .iter()
                .filter(|b| offset >= b.offset && offset + size <= b.offset + b.size)
                .count()
        };
        for x in &c.uniforms {
            let size = if x.count > 1 {
                x.stride * x.count
            } else {
                4 * x.rows * x.columns
            };
            assert_eq!(within(x.offset, size), 1, "{x:?} in {bindings:?}");
        }
        for block in &c.blocks {
            assert_eq!(
                within(block.offset, block.size),
                1,
                "{block:?} in {bindings:?}"
            );
        }
        // The tile buffer takes a binding of its own, 64 KB.
        let tiles = c
            .blocks
            .iter()
            .find(|b| b.name == "urp_TileBuffer")
            .unwrap();
        assert_eq!(tiles.offset, u("urp_Tiles").offset);
        assert!(
            bindings
                .iter()
                .any(|b| b.offset == tiles.offset && b.size == UNIFORM_BINDING_BYTES),
            "{bindings:?}"
        );
        // The fragment program reads the further bindings at bindings 2.., after the per-draw one.
        assert!(
            c.fragment.contains("@group(0) @binding(2)"),
            "{}",
            c.fragment
        );
        assert!(
            !c.fragment.contains("@group(0) @binding(1)"),
            "{}",
            c.fragment
        );
        assert!(c.vertex.contains("@group(0) @binding(1)"), "{}", c.vertex);
    }

    #[test]
    fn unsupported_programs_fail_with_their_reason() {
        let mut metal = ShaderCompiler::new(Settings {
            device: unbound_graphics::GraphicsDevice::Metal,
            ..Settings::default()
        })
        .unwrap();
        let geometry = program(
            "#pragma vertex vert\n#pragma geometry geom\n#pragma fragment frag\n\
             struct V { float4 pos : SV_POSITION; };\n\
             V vert(float4 p : POSITION) { V o; o.pos = p; return o; }\n\
             [maxvertexcount(3)]\n\
             void geom(triangle V input[3], inout TriangleStream<V> s) { s.Append(input[0]); s.Append(input[1]); s.Append(input[2]); }\n\
             float4 frag(V i) : SV_Target { return 1; }",
            false,
        );
        let error = metal
            .compile(&geometry, &[], false)
            .unwrap_err()
            .to_string();
        assert!(
            error.contains("geometry") && error.contains("Metal"),
            "{error}"
        );

        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled_geom = compiler.compile(&geometry, &[], false).unwrap();
        assert!(compiled_geom.native_stages.is_some());
        let broken = program(
            "#pragma vertex vert\n#pragma fragment frag\nfloat4 vert() : SV_POSITION { return nope; }\nfloat4 frag() : SV_Target { return 1; }",
            false,
        );
        let error = format!("{:#}", compiler.compile(&broken, &[], false).unwrap_err());
        assert!(error.contains("nope"), "{error}");
    }

    /// The CGIncludes of the earliest Unity release installed.
    fn unity_includes() -> Option<PathBuf> {
        let hubs = [
            PathBuf::from(std::env::var_os("HOME")?).join("Unity/Hub/Editor"),
            PathBuf::from("/Applications/Unity/Hub/Editor"),
        ];
        let mut found: Vec<PathBuf> = hubs
            .iter()
            .flat_map(|hub| std::fs::read_dir(hub).into_iter().flatten().flatten())
            .flat_map(|e| {
                ["Editor/Data/CGIncludes", "Unity.app/Contents/CGIncludes"]
                    .map(|sub| e.path().join(sub))
            })
            .filter(|p| p.join("UnityCG.cginc").is_file())
            .collect();
        found.sort();
        found.into_iter().next()
    }

    /// Metal's framebuffer fetch fallback is compiled: HLSLSupport's framebuffer inputs read
    /// `_UnityFBInput<i>` (on the installed Unity release's includes; skipped without one).
    #[test]
    fn metal_framebuffer_inputs_read_their_fallback_textures() {
        let Some(cg) = unity_includes() else {
            eprintln!("no Unity release installed: skipped");
            return;
        };
        let source = r#"
#pragma vertex vert
#pragma fragment frag
#include "UnityCG.cginc"
UNITY_DECLARE_FRAMEBUFFER_INPUT_HALF(0);
struct v2f { float4 pos : SV_POSITION; };
v2f vert(float4 vertex : POSITION) { v2f o; o.pos = UnityObjectToClipPos(vertex); return o; }
half4 frag(v2f i) : SV_Target { return UNITY_READ_FRAMEBUFFER_INPUT(0, i.pos) * 0.5; }
"#;
        let mut defines: Vec<String> = DESKTOP_DEFINES.iter().map(|d| d.to_string()).collect();
        defines.extend(
            [
                "UNITY_FRAMEBUFFER_FETCH_AVAILABLE",
                "UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK",
            ]
            .map(String::from),
        );
        let mut compiler = ShaderCompiler::new(Settings {
            includes: Includes {
                cg_includes: Some(cg),
                ..Default::default()
            },
            unity_version: 6000071,
            platform_defines: defines,
            device: unbound_graphics::GraphicsDevice::Metal,
            ..Default::default()
        })
        .unwrap();
        let c = compiler
            .compile(&program(source, true), &[], false)
            .unwrap();
        assert!(
            c.textures.iter().any(|t| t == "_UnityFBInput0"),
            "{:?}",
            c.textures
        );
    }

    /// `FRAMEBUFFER_INPUT_X_*_MS` and `LOAD_FRAMEBUFFER_INPUT_X_MS` (CoreCopy pass 1) compile on
    /// Metal (with and without `UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK`) and Vulkan, binding a
    /// 2D multisampled `_UnityFBInput0` instead of `Texture2DMSArray` or leaking an undeclared
    /// `v2fname` identifier; macro-defined indices like `GBUFFER0` still expand before pasting.
    #[test]
    fn framebuffer_input_x_msaa_and_macro_index_compile() {
        let source_ms = r#"
#pragma vertex Vert
#pragma fragment CopyFragMS
#pragma target 4.5
#pragma require msaatex
#define TEXTURE2D_FLOAT(name) Texture2D<float4> name
#define TEXTURE2D_HALF(name) Texture2D<half4> name
#if defined(SHADER_API_METAL) && defined(UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK)
#define FRAMEBUFFER_INPUT_X_FLOAT_MS(idx) Texture2DMSArray<float4> _UnityFBInput##idx;
#define LOAD_FRAMEBUFFER_INPUT_X_MS(idx, sampleIdx, v2fname) _UnityFBInput##idx.Load(uint3(uint2(v2fname.xy), 0), sampleIdx)
#else
#define FRAMEBUFFER_INPUT_X_FLOAT_MS(idx) FRAMEBUFFER_INPUT_FLOAT_MS(idx)
#define LOAD_FRAMEBUFFER_INPUT_X_MS(idx, sampleIdx, v2fvertexname) LOAD_FRAMEBUFFER_INPUT_MS(idx, sampleIdx, v2fname)
#endif
FRAMEBUFFER_INPUT_X_FLOAT_MS(0);
struct Varyings { float4 positionCS : SV_POSITION; };
Varyings Vert(uint vertexID : SV_VertexID) {
    Varyings o;
    o.positionCS = float4(float(vertexID & 1), float(vertexID >> 1), 0, 1);
    return o;
}
float4 CopyFragMS(Varyings input, uint sampleID : SV_SampleIndex) : SV_Target0 {
    return LOAD_FRAMEBUFFER_INPUT_X_MS(0, sampleID, input.positionCS.xy);
}
"#;
        for (device, fallback) in [
            (unbound_graphics::GraphicsDevice::Metal, true),
            (unbound_graphics::GraphicsDevice::Metal, false),
            (unbound_graphics::GraphicsDevice::Vulkan, false),
        ] {
            let mut defines: Vec<String> = DESKTOP_DEFINES.iter().map(|d| d.to_string()).collect();
            if fallback {
                defines.push("UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK".into());
            }
            let mut compiler = ShaderCompiler::new(Settings {
                unity_version: 6000071,
                platform_defines: defines,
                device,
                ..Default::default()
            })
            .unwrap();
            let compiled = compiler
                .compile(&program(source_ms, false), &[], false)
                .unwrap_or_else(|e| panic!("device={device:?} fallback={fallback}: {e:#}"));
            let idx = compiled
                .textures
                .iter()
                .position(|n| n == "_UnityFBInput0")
                .expect("binds _UnityFBInput0");
            assert!(compiled.texture_slots[idx].multisampled);
            assert_eq!(compiled.texture_dims[idx], TextureDim::D2);
            assert!(compiled.fragment.contains("texture_multisampled_2d<f32>"));
        }

        // Macro-defined slot index (like URP's `#define GBUFFER0 0`) expands before `##` pasting.
        let source_gbuffer = r#"
#pragma vertex Vert
#pragma fragment Frag
#define TEXTURE2D_HALF(name) Texture2D<half4> name
#define GBUFFER0 0
#undef FRAMEBUFFER_INPUT_X_HALF
#define FRAMEBUFFER_INPUT_X_HALF(idx) Texture2DArray<half4> _UnityFBInput##idx;
#define LOAD_FRAMEBUFFER_X_INPUT(idx, v2fname) _UnityFBInput##idx.Load(uint4(v2fname.xy, 0, 0))
FRAMEBUFFER_INPUT_X_HALF(GBUFFER0);
struct Varyings { float4 positionCS : SV_POSITION; };
Varyings Vert(uint vertexID : SV_VertexID) {
    Varyings o;
    o.positionCS = float4(0, 0, 0, 1);
    return o;
}
half4 Frag(Varyings input) : SV_Target0 {
    return LOAD_FRAMEBUFFER_X_INPUT(GBUFFER0, input.positionCS.xy);
}
"#;
        let mut compiler = ShaderCompiler::new(Settings {
            unity_version: 6000071,
            platform_defines: DESKTOP_DEFINES.iter().map(|d| d.to_string()).collect(),
            device: unbound_graphics::GraphicsDevice::Metal,
            ..Default::default()
        })
        .unwrap();
        let compiled = compiler
            .compile(&program(source_gbuffer, false), &[], false)
            .unwrap();
        let idx = compiled
            .textures
            .iter()
            .position(|n| n == "_UnityFBInput0")
            .expect("expands GBUFFER0 to _UnityFBInput0");
        assert!(!compiled.texture_slots[idx].multisampled);
        assert_eq!(compiled.texture_dims[idx], TextureDim::D2);
    }

    /// HLSL implicitly truncates wider vectors passed to narrower scalar/vector function
    /// parameters (e.g. `float2` passed to `float2 UnpackUV(float uv)` in TextMeshPro Bitmap).
    #[test]
    fn implicit_vector_truncation_overload_compiles_end_to_end() {
        let source = r#"
#pragma vertex vert
#pragma fragment frag
struct appdata_t {
    float4 vertex : POSITION;
    float2 texcoord1 : TEXCOORD1;
};
struct v2f {
    float4 vertex : SV_POSITION;
    float2 texcoord1 : TEXCOORD1;
};
Texture2D _FaceTex;
SamplerState sampler_FaceTex;
float4 _FaceTex_ST;
float2 UnpackUV(float uv)
{
    float2 output;
    output.x = floor(uv / 4096.0);
    output.y = uv - 4096.0 * output.x;
    return output * 0.001953125;
}
v2f vert(appdata_t v)
{
    v2f o;
    o.vertex = v.vertex;
    o.texcoord1 = UnpackUV(v.texcoord1) * _FaceTex_ST.xy + _FaceTex_ST.zw;
    return o;
}
float4 frag(v2f i) : SV_Target
{
    return _FaceTex.Sample(sampler_FaceTex, i.texcoord1);
}
"#;
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let compiled = compiler
            .compile(&program(source, false), &[], false)
            .unwrap();
        assert!(compiled.textures.iter().any(|t| t == "_FaceTex"));
    }

    /// On Metal with Unity's includes every program names its color targets `CoLoR`
    /// (HLSLSupport with fetch enabled): the documented fetch path reads the copy of the target,
    /// a program without it draws as it is (on the installed Unity release's includes; skipped
    /// without one).
    #[test]
    fn metal_fetch_paths_compile_with_unity_includes() {
        let Some(cg) = unity_includes() else {
            eprintln!("no Unity release installed: skipped");
            return;
        };
        let fetching = r#"
#pragma vertex vert
#pragma fragment frag
struct v2f { float4 pos : SV_POSITION; };
v2f vert(float4 vertex : POSITION) { v2f o; o.pos = UnityObjectToClipPos(vertex); return o; }
#ifdef UNITY_FRAMEBUFFER_FETCH_AVAILABLE
void frag(v2f i, inout half4 ocol : SV_Target) { ocol = ocol * 0.5 + 0.125; }
#else
half4 frag(v2f i) : SV_Target { return half4(1, 0, 1, 1); }
#endif
"#;
        let plain = r#"
#pragma vertex vert
#pragma fragment frag
struct v2f { float4 pos : SV_POSITION; };
struct targets { half4 a : SV_Target0; half4 b : SV_Target1; };
v2f vert(float4 vertex : POSITION) { v2f o; o.pos = UnityObjectToClipPos(vertex); return o; }
targets frag(v2f i) { targets t; t.a = 1; t.b = 0.5; return t; }
"#;
        // Vertex colors (`COLOR`, which HLSLSupport names `VCOLOR` with fetch enabled) in, through
        // and out, as UI, sprite and particle programs have them.
        let colored = r#"
#pragma vertex vert
#pragma fragment frag
struct appdata { float4 vertex : POSITION; fixed4 color : COLOR; };
struct v2f { float4 pos : SV_POSITION; fixed4 color : COLOR; };
v2f vert(appdata v) { v2f o; o.pos = UnityObjectToClipPos(v.vertex); o.color = v.color; return o; }
fixed4 frag(v2f i) : COLOR { return i.color; }
"#;
        let mut defines: Vec<String> = DESKTOP_DEFINES.iter().map(|d| d.to_string()).collect();
        defines.extend(
            [
                FRAMEBUFFER_FETCH_AVAILABLE,
                "UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK",
            ]
            .map(String::from),
        );
        let mut compiler = ShaderCompiler::new(Settings {
            includes: Includes {
                cg_includes: Some(cg),
                ..Default::default()
            },
            unity_version: 6000071,
            platform_defines: defines,
            device: unbound_graphics::GraphicsDevice::Metal,
            ..Default::default()
        })
        .unwrap();
        let c = compiler
            .compile(&program(fetching, true), &[], false)
            .unwrap();
        assert_eq!(c.framebuffer_fetch, 1);
        assert!(
            c.textures.iter().any(|t| *t == fetch::texture(0)),
            "{:?}",
            c.textures
        );
        let c = compiler.compile(&program(plain, true), &[], false).unwrap();
        assert_eq!(c.framebuffer_fetch, 0);
        assert!(c.fragment.contains("location(1)"), "{}", c.fragment);
        let c = compiler
            .compile(&program(colored, true), &[], false)
            .unwrap();
        assert_eq!(c.framebuffer_fetch, 0);
        // A surface shader's vertex color reaches its Input (the analysis reads COLOR too).
        let surface = r#"
#pragma surface surf Lambert
sampler2D _MainTex;
struct Input { float2 uv_MainTex; float4 color : COLOR; };
void surf(Input IN, inout SurfaceOutput o) { o.Albedo = tex2D(_MainTex, IN.uv_MainTex).rgb * IN.color.rgb; }
"#;
        let mut surface = program(surface, true);
        surface.light_mode = Some("ForwardBase".into());
        let c = compiler.compile(&surface, &[], false).unwrap();
        // The same shader without the vertex color in its Input neither reads nor passes it.
        let mut uncolored = program(
            &surface
                .source
                .replace(" float4 color : COLOR;", "")
                .replace(" * IN.color.rgb", ""),
            true,
        );
        uncolored.light_mode = Some("ForwardBase".into());
        let u = compiler.compile(&uncolored, &[], false).unwrap();
        let locations = |v: &str| v.matches("@location(").count();
        assert!(locations(&c.vertex) > locations(&u.vertex), "{}", c.vertex);
        let text = compiler
            .preprocess(
                &surface,
                &compiler.defines(
                    &surface,
                    &[],
                    &[],
                    &targets::Requirements::default()
                        .variant(&[], unbound_graphics::GraphicsDevice::Metal),
                    false,
                    "SHADER_STAGE_VERTEX",
                ),
            )
            .unwrap()
            .text;
        assert!(text.contains(": COLOR") && !text.contains("VCOLOR"));
    }

    /// A UI program on the installed Unity release's includes (skipped without one).
    #[test]
    fn a_ui_program_compiles_with_unity_includes() {
        let Some(cg) = unity_includes() else {
            eprintln!("no Unity release installed: skipped");
            return;
        };
        let source = r#"
#pragma vertex vert
#pragma fragment frag
#pragma target 2.0
#pragma multi_compile_local _ UNITY_UI_CLIP_RECT
#include "UnityCG.cginc"
#include "UnityUI.cginc"
struct appdata_t { float4 vertex : POSITION; float4 color : COLOR; float2 texcoord : TEXCOORD0; };
struct v2f { float4 vertex : SV_POSITION; fixed4 color : COLOR; float2 texcoord : TEXCOORD0; float4 worldPosition : TEXCOORD1; };
sampler2D _MainTex;
fixed4 _Color;
fixed4 _TextureSampleAdd;
float4 _ClipRect;
float4 _MainTex_ST;
v2f vert(appdata_t v)
{
    v2f o;
    o.worldPosition = v.vertex;
    o.vertex = UnityObjectToClipPos(o.worldPosition);
    o.texcoord = TRANSFORM_TEX(v.texcoord, _MainTex);
    o.color = v.color * _Color;
    return o;
}
fixed4 frag(v2f IN) : SV_Target
{
    half4 color = (tex2D(_MainTex, IN.texcoord) + _TextureSampleAdd) * IN.color;
    #ifdef UNITY_UI_CLIP_RECT
    color.a *= UnityGet2DClipping(IN.worldPosition.xy, _ClipRect);
    #endif
    return color;
}
"#;
        let mut compiler = ShaderCompiler::new(Settings {
            includes: Includes {
                cg_includes: Some(cg),
                ..Default::default()
            },
            unity_version: 6000071,
            platform_defines: DESKTOP_DEFINES.iter().map(|d| d.to_string()).collect(),
            cache_dir: None,
            device: Default::default(),
            opengl_shading_language: false,
        })
        .unwrap();
        let c = compiler
            .compile(
                &program(source, true),
                &["UNITY_UI_CLIP_RECT".into()],
                false,
            )
            .unwrap();
        for name in [
            "unity_ObjectToWorld",
            "unity_MatrixVP",
            "_Color",
            "_ClipRect",
            "_MainTex_ST",
            "_Time",
        ] {
            assert!(c.uniforms.iter().any(|u| u.name == name), "{name}");
        }
        assert!(c.main_texture && c.textures.is_empty());
    }

    /// A shadow receiver (`UNITY_DECLARE_SHADOWMAP`, a `Texture2D_float`) compiles on both
    /// devices, with each device's clip-space macros (skipped without a Unity release).
    #[test]
    fn shadow_receivers_compile_on_every_device() {
        let Some(cg) = unity_includes() else {
            eprintln!("no Unity release installed: skipped");
            return;
        };
        let source = r#"
#pragma vertex vert
#pragma fragment frag
#include "UnityCG.cginc"
UNITY_DECLARE_SHADOWMAP(_ShadowMapTexture);
float4 _Coord;
float4 vert(float4 v : POSITION) : SV_POSITION { return UnityObjectToClipPos(v); }
float4 frag() : SV_Target
{
    float near = UNITY_NEAR_CLIP_VALUE;
    return UNITY_SAMPLE_SHADOW(_ShadowMapTexture, _Coord.xyz) * near;
}
"#;
        for device in [
            unbound_graphics::GraphicsDevice::OpenGLCore,
            unbound_graphics::GraphicsDevice::Vulkan,
        ] {
            let mut compiler = ShaderCompiler::new(Settings {
                includes: Includes {
                    cg_includes: Some(cg.clone()),
                    ..Default::default()
                },
                unity_version: 6000071,
                platform_defines: DESKTOP_DEFINES.iter().map(|d| d.to_string()).collect(),
                cache_dir: None,
                device,
                opengl_shading_language: false,
            })
            .unwrap();
            let c = compiler
                .compile(&program(source, true), &[], false)
                .unwrap_or_else(|e| panic!("{device}: {e:#}"));
            assert!(
                c.textures.iter().any(|t| t == "_ShadowMapTexture"),
                "{device}"
            );
        }
    }

    /// A `.shader` file's surface program as the ShaderLab parser hands it over: the
    /// `CGINCLUDE` blocks, then the first `CGPROGRAM` with `#pragma surface`.
    fn surface_program(path: &Path) -> Option<Program> {
        let text = std::fs::read_to_string(path).ok()?;
        let blocks = |start: &str| -> Vec<String> {
            text.split(start)
                .skip(1)
                .filter_map(|b| b.split_once("ENDCG").map(|(b, _)| b.to_string()))
                .collect()
        };
        let program = blocks("CGPROGRAM")
            .into_iter()
            .find(|b| b.contains("#pragma surface"))?;
        let mut source = blocks("CGINCLUDE").concat();
        source.push_str(&program);
        Some(Program {
            file: path.to_path_buf(),
            source,
            cg: true,
            light_mode: Some("ForwardBase".into()),
        })
    }

    /// Whether the program reads a uniform (the block declares every global, used or not; the
    /// WGSL writer may append `_` to a name).
    fn uses(c: &Compiled, uniform: &str) -> bool {
        let access = format!(".{uniform}");
        c.uniforms.iter().any(|u| u.name == uniform)
            && (c.vertex.contains(&access) || c.fragment.contains(&access))
    }

    /// Unity's built-in surface shaders (unpacked at /tmp/bis) and the test project's, on the
    /// installed release's includes (each skipped when absent).
    #[test]
    fn surface_shaders_compile_with_unity_includes() {
        let Some(cg) = unity_includes() else {
            eprintln!("no Unity release installed: skipped");
            return;
        };
        let builtin = PathBuf::from("/tmp/bis/src/DefaultResourcesExtra");
        let project = PathBuf::from(std::env::var_os("HOME").unwrap_or_default())
            .join("unity-projects/game/Assets");
        let tmp = project.join("TextMesh Pro/Shaders");
        // The shader, a variant's keywords, and uniforms beyond the lighting's.
        let cases: Vec<(PathBuf, &[&str], &[&str])> = vec![
            (
                builtin.join("Normal-Diffuse.shader"),
                &[],
                &["_Color", "_MainTex_ST"],
            ),
            (
                builtin.join("Normal-Bumped.shader"),
                &[],
                &["_BumpMap_ST", "unity_WorldTransformParams"],
            ),
            (
                builtin.join("Normal-Glossy.shader"),
                &[],
                &["_SpecColor", "_Shininess", "_WorldSpaceCameraPos"],
            ),
            (
                builtin.join("Normal-Parallax.shader"),
                &[],
                &["_Parallax", "_BumpMap_ST"],
            ),
            (
                builtin.join("Normal-DiffuseDetail.shader"),
                &[],
                &["_Detail_ST"],
            ),
            (builtin.join("Alpha-Diffuse.shader"), &[], &["_Color"]),
            (builtin.join("AlphaTest-Diffuse.shader"), &[], &["_Cutoff"]),
            (builtin.join("Illumin-Diffuse.shader"), &[], &["_Illum_ST"]),
            (builtin.join("Decal.shader"), &[], &["_DecalTex_ST"]),
            (builtin.join("Lightmap-Diffuse.shader"), &[], &["_Color"]),
            (
                builtin.join("Mobile/Mobile-Diffuse.shader"),
                &[],
                &["_MainTex_ST"],
            ),
            (
                builtin.join("Mobile/Mobile-BumpSpec.shader"),
                &[],
                &["_Shininess"],
            ),
            (
                builtin.join("Sprites-Diffuse.shader"),
                &["PIXELSNAP_ON"],
                &["_Color", "_RendererColor", "_Flip"],
            ),
            (
                builtin.join("Particle Standard Surface.shader"),
                &[],
                &["_Color", "unity_SpecCube0_HDR"],
            ),
            (
                builtin.join("Particle Standard Surface.shader"),
                &["_NORMALMAP", "_EMISSION", "_ALPHABLEND_ON", "_FADING_ON"],
                &["_BumpScale", "_EmissionColor", "_CameraFadeParams"],
            ),
            (
                project.join("Gadsme/Resources/Shaders/GadsmePlacementShader.shader"),
                &[],
                &["_Glossiness", "_Metallic", "_Color"],
            ),
            (
                tmp.join("TMP_SDF-Surface-Mobile.shader"),
                &[],
                &["_FaceColor", "_OutlineTex_ST", "_FaceTex_ST"],
            ),
            (
                tmp.join("TMP_SDF-Surface-Mobile.shader"),
                &["GLOW_ON"],
                &["_GlowColor"],
            ),
        ];
        let mut compiler = ShaderCompiler::new(Settings {
            includes: Includes {
                cg_includes: Some(cg),
                ..Default::default()
            },
            unity_version: 6000071,
            platform_defines: DESKTOP_DEFINES.iter().map(|d| d.to_string()).collect(),
            cache_dir: None,
            device: Default::default(),
            opengl_shading_language: false,
        })
        .unwrap();
        let mut failures = Vec::new();
        for (path, keywords, uniforms) in cases {
            let Some(program) = surface_program(&path) else {
                eprintln!("{}: absent, skipped", path.display());
                continue;
            };
            let name = path.file_name().unwrap().to_string_lossy();
            let pragmas = compiler.pragmas(&program, false).unwrap();
            assert_eq!(pragmas.vertex.as_deref(), Some("vert_surf"), "{name}");
            assert!(pragmas.surface.is_some(), "{name}");
            let keywords: Vec<String> = keywords.iter().map(|k| k.to_string()).collect();
            let c = match compiler.compile(&program, &keywords, true) {
                Ok(c) => c,
                Err(e) => {
                    failures.push(format!("{name} {keywords:?}: {e:#}"));
                    continue;
                }
            };
            for k in ["DIRECTIONAL", "LIGHTPROBE_SH"] {
                assert!(
                    c.keywords.iter().any(|w| w == k),
                    "{name}: {:?}",
                    c.keywords
                );
            }
            // Lit by the main light and the ambient probe.
            let lighting = ["_LightColor0", "_WorldSpaceLightPos0", "unity_SHAr"];
            for u in lighting.iter().chain(uniforms) {
                assert!(uses(&c, u), "{name} {keywords:?}: {u} unused");
            }
            assert!(c.main_texture, "{name}");
            // No lightmaps in these variants; the Standard models sample the reflection cubes.
            assert!(
                !c.textures
                    .iter()
                    .any(|t| t.starts_with("unity_") && !t.starts_with("unity_SpecCube")),
                "{name}: {:?}",
                c.textures
            );
        }
        assert!(failures.is_empty(), "{}", failures.join("\n\n"));

        // Options the built-in shaders leave out: a custom output struct and GI-style lighting,
        // world-space inputs, a vertex modifier without data, a final color, no ambient light.
        let toon = r#"
#pragma surface surf Toon finalcolor:tint vertex:grow noambient novertexlights alpha:premul
#pragma target 3.0
sampler2D _MainTex;
fixed4 _Tint;
float _Grow;
struct SurfaceOutputToon { fixed3 Albedo; fixed3 Normal; fixed3 Emission; fixed Alpha; half Rim; };
struct Input { float2 uv_MainTex; float3 viewDir; float3 worldPos; float4 screenPos; float3 worldNormal; };
void grow (inout appdata_full v) { v.vertex.xyz += v.normal * _Grow; }
void surf (Input IN, inout SurfaceOutputToon o)
{
    o.Albedo = tex2D(_MainTex, IN.uv_MainTex).rgb;
    o.Rim = 1 - saturate(dot(normalize(IN.viewDir), IN.worldNormal));
    o.Alpha = IN.screenPos.w > 0 ? 1 : frac(IN.worldPos.x);
}
half4 LightingToon (SurfaceOutputToon s, half3 viewDir, UnityGI gi)
{
    half d = step(0.5, dot(s.Normal, gi.light.dir));
    return half4(s.Albedo * (gi.light.color * d + gi.indirect.diffuse) + s.Rim, s.Alpha);
}
void LightingToon_GI (SurfaceOutputToon s, UnityGIInput data, inout UnityGI gi)
{
    gi = UnityGlobalIllumination(data, 1.0, s.Normal);
}
void tint (Input IN, SurfaceOutputToon o, inout fixed4 color) { color *= _Tint; }
"#;
        let mut toon = program(toon, true);
        toon.light_mode = Some("ForwardBase".into());
        let pragmas = compiler.pragmas(&toon, false).unwrap();
        assert!(
            pragmas
                .keyword_sets
                .iter()
                .all(|(set, _)| !set.iter().any(|k| k == "VERTEXLIGHT_ON"))
        );
        let c = compiler.compile(&toon, &[], false).unwrap();
        for u in [
            "_Tint",
            "_Grow",
            "_MainTex_ST",
            "_LightColor0",
            "_ProjectionParams",
        ] {
            assert!(uses(&c, u), "{u}");
        }
        assert!(!uses(&c, "unity_SHAr"), "no ambient");

        // Old-style lighting without a view direction; fog and vertex lights on.
        let wrap = r#"
#pragma surface surf Wrap decal:add
sampler2D _MainTex;
struct Input { float2 uv_MainTex; };
half4 LightingWrap (SurfaceOutput s, half3 lightDir, half atten)
{
    half diff = dot(s.Normal, lightDir) * 0.5 + 0.5;
    return half4(s.Albedo * _LightColor0.rgb * diff * atten, s.Alpha);
}
void surf (Input IN, inout SurfaceOutput o) { o.Albedo = tex2D(_MainTex, IN.uv_MainTex).rgb; }
"#;
        let mut wrap = program(wrap, true);
        wrap.light_mode = Some("ForwardBase".into());
        let keywords = ["VERTEXLIGHT_ON".to_string(), "FOG_LINEAR".to_string()];
        let c = compiler.compile(&wrap, &keywords, false).unwrap();
        for u in [
            "unity_4LightPosX0",
            "unity_FogParams",
            "unity_FogColor",
            "unity_SHAr",
        ] {
            assert!(uses(&c, u), "{u}");
        }

        // The Standard lighting model reflects the reflection cube (a probe's, else the default
        // reflection), as Unity's generated pass does, not the sky's average color.
        let metal = r#"
#pragma surface surf Standard
struct Input { float3 worldPos; };
void surf (Input IN, inout SurfaceOutputStandard o) { o.Albedo = 0.9; o.Metallic = 1; o.Smoothness = 0.95; }
"#;
        let mut metal = program(metal, true);
        metal.light_mode = Some("ForwardBase".into());
        let c = compiler.compile(&metal, &[], false).unwrap();
        assert!(
            c.textures.iter().any(|t| t == "unity_SpecCube0"),
            "{:?}",
            c.textures
        );
        assert!(uses(&c, "unity_SpecCube0_HDR"));
        assert!(!uses(&c, "unity_IndirectSpecColor"));

        // A VFACE input: the fragment's facing.
        let two_sided = r#"
#pragma surface surf Lambert
sampler2D _MainTex;
struct Input { float2 uv_MainTex; float facing : VFACE; };
void surf (Input IN, inout SurfaceOutput o) { o.Albedo = tex2D(_MainTex, IN.uv_MainTex).rgb * (IN.facing > 0 ? 1 : 0.5); }
"#;
        let mut two_sided = program(two_sided, true);
        two_sided.light_mode = Some("ForwardBase".into());
        let c = compiler.compile(&two_sided, &[], false).unwrap();
        assert!(c.fragment.contains("front_facing"), "{}", c.fragment);

        // Cube maps bind as cube textures.
        for path in [
            builtin.join("Reflect-Diffuse.shader"),
            tmp.join("TMP_SDF-Surface.shader"),
        ] {
            let Some(program) = surface_program(&path) else {
                continue;
            };
            let c = compiler.compile(&program, &[], false).unwrap();
            let cube = c.textures.iter().position(|t| t == "_Cube").unwrap();
            assert_eq!(c.texture_dims[cube], TextureDim::Cube);
        }
    }

    /// A quotient of constants over zero, which glslang keeps as written and WGSL refuses to
    /// evaluate (a Visual Effect Graph kernel's volume factor over a thickness of zero), reads
    /// back: its zero is made when the program runs. Another zero and another divisor stay
    /// constants.
    #[test]
    fn a_constant_divided_by_zero_is_divided_at_run_time() {
        fn wgsl(source: &str) -> String {
            let compiler = shaderc::Compiler::new().unwrap();
            let mut o = shaderc::CompileOptions::new().unwrap();
            o.set_source_language(shaderc::SourceLanguage::HLSL);
            o.set_auto_bind_uniforms(true);
            o.set_auto_map_locations(true);
            o.set_target_env(
                shaderc::TargetEnv::Vulkan,
                shaderc::EnvVersion::Vulkan1_1 as u32,
            );
            let spv = compiler
                .compile_into_spirv(source, shaderc::ShaderKind::Vertex, "t", "main", Some(&o))
                .unwrap();
            let module = fit::parse(spv.as_binary(), fit::ClipSpace::OpenGl).unwrap();
            let info = naga::valid::Validator::new(
                naga::valid::ValidationFlags::all(),
                naga::valid::Capabilities::all(),
            )
            .validate(&module)
            .unwrap();
            let wgsl = naga::back::wgsl::write_string(
                &module,
                &info,
                naga::back::wgsl::WriterFlags::empty(),
            )
            .unwrap();
            naga::front::wgsl::parse_str(&wgsl)
                .unwrap_or_else(|e| panic!("{}", e.emit_to_string(&wgsl)));
            wgsl
        }
        let divided = wgsl(
            "float4 main(float4 p : POSITION) : SV_Position {\n\
             float factor = (pow(abs(1.0), 0.5) - 1.0) / 0.0;\n\
             return p.x > 0.0 ? p : p * factor + 0.0; }",
        );
        assert_eq!(divided.matches("bitcast<f32>").count(), 1, "{divided}");
        // A zero that does not divide, and a divisor that is not zero, are not touched.
        let plain = wgsl(
            "float4 main(float4 p : POSITION) : SV_Position {\n\
             float factor = (pow(abs(1.0), 0.5) - 1.0) / 2.0;\n\
             return p.x > 0.0 ? p : p * factor + 0.0; }",
        );
        assert!(!plain.contains("bitcast<f32>"), "{plain}");
    }

    /// A constant that is not a number (WGSL has none) is made when the program runs: a vertex
    /// program that puts one in the position of what it does not draw (the Visual Effect
    /// Graph's `asfloat(~0u)`) validates, and still casts the same bits.
    #[test]
    fn constants_that_are_not_numbers_are_cast_at_run_time() {
        fn read(source: &str) -> naga::Module {
            let compiler = shaderc::Compiler::new().unwrap();
            let mut o = shaderc::CompileOptions::new().unwrap();
            o.set_source_language(shaderc::SourceLanguage::HLSL);
            o.set_auto_bind_uniforms(true);
            o.set_auto_map_locations(true);
            o.set_target_env(
                shaderc::TargetEnv::Vulkan,
                shaderc::EnvVersion::Vulkan1_1 as u32,
            );
            let spv = compiler
                .compile_into_spirv(source, shaderc::ShaderKind::Vertex, "t", "main", Some(&o))
                .unwrap();
            fit::parse(spv.as_binary(), fit::ClipSpace::OpenGl).unwrap()
        }
        fn is_nan(e: &naga::Expression) -> bool {
            matches!(e, naga::Expression::Literal(naga::Literal::F32(v)) if v.is_nan())
        }
        /// The casts of a module that validates and reads back as the renderer gets it.
        fn casts(module: &naga::Module) -> usize {
            assert!(module.global_expressions.iter().all(|(_, e)| !is_nan(e)));
            let functions = module
                .functions
                .iter()
                .map(|(_, f)| f)
                .chain(module.entry_points.iter().map(|e| &e.function));
            let mut casts = 0;
            for f in functions {
                for (_, e) in f.expressions.iter() {
                    assert!(!is_nan(e));
                    if let naga::Expression::As {
                        convert: None,
                        kind: naga::ScalarKind::Float,
                        ..
                    } = e
                    {
                        casts += 1;
                    }
                }
            }
            let info = naga::valid::Validator::new(
                naga::valid::ValidationFlags::all(),
                naga::valid::Capabilities::all(),
            )
            .validate(module)
            .unwrap();
            let wgsl = naga::back::wgsl::write_string(
                module,
                &info,
                naga::back::wgsl::WriterFlags::empty(),
            )
            .unwrap();
            assert!(wgsl.contains("bitcast<f32>"), "{wgsl}");
            naga::front::wgsl::parse_str(&wgsl).unwrap();
            casts
        }

        // Stored, returned, and an operand; two different constants.
        let module = read(
            "float helper(float x) { return x > 0 ? x : asfloat(~0u); }\n\
            float4 main(float4 p : POSITION, uint id : SV_VertexID) : SV_Position \
            { if (id > 3u) { p.x = asfloat(~0u); return p; } p.y = helper(p.y) + min(p.z, asfloat(0x7fc00001u)); return p; }",
        );
        assert!(casts(&module) >= 2);
        // The bits are kept as they were written, where the variables take them from.
        let bits: Vec<u32> = module
            .global_expressions
            .iter()
            .filter_map(|(_, e)| match e {
                naga::Expression::Literal(naga::Literal::U32(v)) if f32::from_bits(*v).is_nan() => {
                    Some(*v)
                }
                _ => None,
            })
            .collect();
        assert!(
            bits.contains(&u32::MAX) && bits.contains(&0x7fc00001),
            "{bits:x?}"
        );

        // Assigned in one branch only: the constant reaches the merge of the branches, and
        // one left by a loop.
        let module = read(
            "float4 main(float4 p : POSITION, uint id : SV_VertexID) : SV_Position \
            { float r = p.y; if (id > 3u) r = asfloat(~0u); p.x = r; \
            float w = p.z; for (uint i = 0u; i < id; i++) { if (i == 2u) { w = asfloat(~0u); break; } w += 1; } p.z = w; return p; }",
        );
        assert!(casts(&module) >= 1);

        // Among many whole-number literals, some equal to the ids of the module's values: the
        // constant is told from them.
        let mut source = String::from(
            "float4 main(float4 p : POSITION, uint id : SV_VertexID) : SV_Position { int s = 0;\n",
        );
        for literal in (100..=6000).step_by(100) {
            source.push_str(&format!("s += (int)id * {literal};\n"));
        }
        source.push_str("if (s > 7) { p.x = asfloat(~0u); return p; } p.y = (float)s; return p; }");
        assert!(casts(&read(&source)) >= 1);

        // A program without such a constant is read as it was.
        let plain =
            read("float4 main(float4 p : POSITION) : SV_Position { p.x = p.y * 2; return p; }");
        assert!(plain.entry_points[0].function.local_variables.is_empty());
    }

    /// Infinite constants (WGSL has none) read as the largest finite floats: a kernel testing
    /// signs by saturating a product with them (STP's) validates and keeps its results.
    #[test]
    fn infinite_constants_become_the_largest_floats() {
        let source = "RWStructuredBuffer<float> o;\n\
            [numthreads(4, 1, 1)] void main(uint i : SV_DispatchThreadID) \
            { float x = o[i]; o[i] = saturate(x * asfloat(0x7f800000u)) - saturate(x * asfloat(0xff800000u)); }";
        let compiler = shaderc::Compiler::new().unwrap();
        let mut o = shaderc::CompileOptions::new().unwrap();
        o.set_source_language(shaderc::SourceLanguage::HLSL);
        o.set_auto_bind_uniforms(true);
        o.set_target_env(
            shaderc::TargetEnv::Vulkan,
            shaderc::EnvVersion::Vulkan1_1 as u32,
        );
        let spv = compiler
            .compile_into_spirv(source, shaderc::ShaderKind::Compute, "t", "main", Some(&o))
            .unwrap();
        let module = fit::parse(spv.as_binary(), fit::ClipSpace::OpenGl).unwrap();
        let literals = module
            .global_expressions
            .iter()
            .map(|(_, e)| e)
            .chain(
                module.entry_points[0]
                    .function
                    .expressions
                    .iter()
                    .map(|(_, e)| e),
            )
            .filter_map(|e| match e {
                naga::Expression::Literal(naga::Literal::F32(v)) => Some(*v),
                _ => None,
            })
            .collect::<Vec<_>>();
        assert!(literals.contains(&f32::MAX), "{literals:?}");
        assert!(literals.contains(&-f32::MAX), "{literals:?}");
        assert!(literals.iter().all(|v| v.is_finite()));
        naga::valid::Validator::new(
            naga::valid::ValidationFlags::all(),
            naga::valid::Capabilities::all(),
        )
        .validate(&module)
        .unwrap();
    }

    /// Fragment and compute programs writing 1/2/3-channel `RWTexture*` into a 4-channel storage
    /// format replicate channel `x` into the missing channels (`v.xxxx`, `v.xyxx`, `v.xyzx`),
    /// matching Unity 6000.0.71f1 (`tests/projects/uavtextures`).
    #[test]
    fn fragment_rw_texture_specializes_format_and_widens_channels() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let program = Program {
            file: PathBuf::from("VoxelizeTest.shader"),
            source: r#"
#pragma vertex vert
#pragma fragment frag
RWTexture3D<float> _Out1 : register(u4);
RWTexture2D<float2> _Out2 : register(u5);
RWTexture2D<float3> _Out3 : register(u6);
float4 _Val;
float4 vert(float4 p : POSITION) : SV_Position { return p; }
float4 frag(float4 p : SV_Position) : SV_Target {
    _Out1[uint3(1, 2, 3)] = _Val.x;
    _Out2[uint2(0, 0)] = _Val.xy;
    _Out3[uint2(0, 0)] = _Val.xyz;
    return float4(0, 0, 0, 1);
}
"#
            .into(),
            cg: false,
            light_mode: None,
        };
        let compiled = compiler
            .compile_with_uav_formats(
                &program,
                &[],
                true,
                &[
                    (4, "Rgba16Float".into()),
                    (5, "Rgba16Float".into()),
                    (6, "Rgba16Float".into()),
                ],
            )
            .unwrap();
        assert_eq!(compiled.storage_textures.len(), 3);
        let slot = compiled
            .storage_textures
            .iter()
            .find(|s| s.name == "_Out1")
            .unwrap();
        assert_eq!(slot.dim, TextureDim::D3);
        assert_eq!(slot.format, "Rgba16Float");
        assert!(slot.write_only);
        assert_eq!(slot.register, 4);
        assert!(
            compiled
                .fragment
                .contains("texture_storage_3d<rgba16float,write>"),
            "{}",
            compiled.fragment
        );
        // 2- and 3-channel stores replicate .x (xyxx / xyzx), NOT naga's xyyy / xyzz.
        assert!(
            compiled.fragment.contains(".xyxx") && compiled.fragment.contains(".xyzx"),
            "expected .xyxx and .xyzx channel widening:\n{}",
            compiled.fragment
        );
        assert!(
            !compiled.fragment.contains(".xyyy") && !compiled.fragment.contains(".xyzz"),
            "unexpected naga last-component widening:\n{}",
            compiled.fragment
        );

        let compute_src = r#"
#pragma kernel CSMain
RWTexture2D<float2> _C2;
RWTexture2D<float3> _C3;
float4 _Val;
[numthreads(1, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID) {
    _C2[id.xy] = _Val.xy;
    _C3[id.xy] = _Val.xyz;
}
"#;
        let cp = crate::compute::ComputeProgram {
            file: PathBuf::from("WidenCompute.compute"),
            source: compute_src.into(),
        };
        let kernel = compiler
            .compile_kernel(
                &cp,
                "CSMain",
                &[],
                &[
                    ("_C2".into(), "Rgba16Float".into()),
                    ("_C3".into(), "Rgba16Float".into()),
                ],
            )
            .unwrap();
        assert!(
            kernel.wgsl.contains(".xyxx") && kernel.wgsl.contains(".xyzx"),
            "expected .xyxx and .xyzx in compute WGSL:\n{}",
            kernel.wgsl
        );
    }

    #[test]
    fn pack_storage_vectors_handles_trailing_padding_mixed_vec4_and_nested_structs() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        // 1) struct { float4; float; } -> tight stride 20 must lower vec4 to scalar struct (align 4)
        //    so WGSL ArrayStride 20 does not fail Disalignment::ArrayStride.
        // 2) struct { float3; float4 a; float; float4 b; } -> both a and b are packed consistently.
        // 3) nested struct Inner { float4; float; } inside Outer { Inner; float; }, plus a
        //    non-rewritten StructuredBuffer<Aligned> sharing vec4 in the same module.
        let src = r#"
#pragma kernel CSMain
struct TrailingPad { float4 a; float b; };
struct MixedVec4 { float3 p; float4 a; float s; float4 b; };
struct Inner { float4 v; float k; };
struct Outer { Inner inner; float tail; };
struct Aligned { float4 x; };
StructuredBuffer<TrailingPad> _Trailing;
StructuredBuffer<MixedVec4> _Mixed;
StructuredBuffer<Outer> _Nested;
StructuredBuffer<Aligned> _Aligned;
RWStructuredBuffer<float> _Out;
[numthreads(1, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID) {
    TrailingPad t = _Trailing[id.x];
    MixedVec4 m = _Mixed[id.x];
    Outer o = _Nested[id.x];
    Aligned a = _Aligned[id.x];
    _Out[id.x] = t.a.w + t.b + m.p.z + m.a.y + m.s + m.b.w
               + o.inner.v.z + o.inner.k + o.tail + a.x.x;
}
"#;
        let program = crate::compute::ComputeProgram {
            file: PathBuf::from("PackedStructs.compute"),
            source: src.into(),
        };
        let kernel = compiler
            .compile_kernel(&program, "CSMain", &[], &[])
            .unwrap();
        assert!(!kernel.wgsl.is_empty());
    }

    #[test]
    fn std430_aligned_float3_struct_stays_unpacked_for_dynamic_component_indexing() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        // Particle has float3 pos (off 0), float life (off 12), float4 color (off 16), size 32:
        // already std430-aligned, so pack_storage_vectors must leave it unpacked and keep
        // dynamic component indexing working.
        let src = r#"
#pragma kernel CSMain
struct Particle { float3 pos; float life; float4 color; };
RWStructuredBuffer<Particle> _P;
[numthreads(1, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID) {
    _P[id.x].color[id.y] = 1.0;
    _P[id.x].pos[id.z] = 2.0;
}
"#;
        let program = crate::compute::ComputeProgram {
            file: PathBuf::from("Std430Particle.compute"),
            source: src.into(),
        };
        let kernel = compiler
            .compile_kernel(&program, "CSMain", &[], &[])
            .unwrap();
        assert!(!kernel.wgsl.is_empty());
    }

    #[test]
    fn pack_storage_vectors_write_path_emits_packed_stores() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let src = r#"
#pragma kernel CSMain
struct Inner { float4 v; float k; };
struct Outer { Inner inner; float tail; };
RWStructuredBuffer<Outer> _Out;
[numthreads(1, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID) {
    Outer o;
    o.inner.v = float4(1, 2, 3, 4);
    o.inner.k = 5;
    o.tail = 6;
    _Out[id.x] = o;
}
"#;
        let program = crate::compute::ComputeProgram {
            file: PathBuf::from("PackedWrite.compute"),
            source: src.into(),
        };
        let kernel = compiler
            .compile_kernel(&program, "CSMain", &[], &[])
            .unwrap();
        // Packed Outer struct has size 24 (16-byte packed vec4 + 4 + 4), storing scalar components.
        assert!(
            kernel.wgsl.contains("1f")
                && kernel.wgsl.contains("2f")
                && kernel.wgsl.contains("3f")
                && kernel.wgsl.contains("4f")
                && kernel.wgsl.contains("5f")
                && kernel.wgsl.contains("6f"),
            "expected all 6 scalar fields in packed store WGSL:\n{}",
            kernel.wgsl
        );
    }

    #[test]
    fn switch_default_falling_into_case_zero_preserves_top_branch() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let program = Program {
            file: PathBuf::from("SwitchDefaultCase0.shader"),
            source: r#"
#pragma vertex vert
#pragma fragment frag
uint _AxisSwizzle;
struct VOut { float4 pos : SV_Position; float3 val : TEXCOORD0; };
VOut vert(float4 p : POSITION) {
    VOut o;
    float3 v = p.xyz;
    switch (_AxisSwizzle) {
        default:
        case 0:
            v = v.zxy;
            break;
        case 1:
            v = v.yzx;
            break;
        case 2:
            v = v.xyz;
            break;
    }
    o.pos = float4(v, 1);
    o.val = v;
    return o;
}
float4 frag(VOut i) : SV_Target { return float4(i.val, 1); }
"#
            .into(),
            cg: false,
            light_mode: None,
        };
        let compiled = compiler.compile(&program, &[], true).unwrap();
        // `case 0` must NOT be merged into `case 1` (Naga 30.0.1 OpSwitch bug).
        assert!(
            !compiled.vertex.contains("case 0, 1"),
            "case 0 fell through into case 1:\n{}",
            compiled.vertex
        );
        assert!(
            compiled.vertex.contains("case 1:") && compiled.vertex.contains("default:"),
            "expected case 1 and default branches:\n{}",
            compiled.vertex
        );
    }

    #[test]
    fn fragment_rw_texture_register_reserves_slot_before_unnumbered_buffer() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let program = Program {
            file: PathBuf::from("UavReserveTest.shader"),
            source: r#"
#pragma vertex vert
#pragma fragment frag
RWTexture2D<float4> _Tex : register(u1);
RWStructuredBuffer<uint> _Buf;
float4 vert(float4 p : POSITION) : SV_Position { return p; }
float4 frag(float4 p : SV_Position) : SV_Target {
    _Tex[uint2(0, 0)] = float4(1, 0, 0, 1);
    _Buf[0] = 42u;
    return float4(0, 0, 0, 1);
}
"#
            .into(),
            cg: false,
            light_mode: None,
        };
        let compiled = compiler.compile(&program, &[], true).unwrap();
        assert_eq!(compiled.storage_textures.len(), 1);
        assert_eq!(compiled.storage_textures[0].register, 1);
        let buf = compiled
            .buffers
            .iter()
            .find(|b| b.name == "_Buf")
            .expect("_Buf slot");
        assert_eq!(
            buf.register,
            Some(2),
            "unnumbered _Buf must not collide with explicit _Tex at u1"
        );
    }

    #[test]
    fn fragment_rw_texture_passed_to_function_fails_loudly() {
        let mut module = naga::Module::default();
        let tex_ty = module.types.insert(
            naga::Type {
                name: None,
                inner: naga::TypeInner::Image {
                    dim: naga::ImageDimension::D2,
                    arrayed: false,
                    class: naga::ImageClass::Storage {
                        format: naga::StorageFormat::Rgba16Float,
                        access: naga::StorageAccess::STORE,
                    },
                },
            },
            naga::Span::UNDEFINED,
        );
        let mut func = naga::Function::default();
        func.arguments.push(naga::FunctionArgument {
            name: Some("t".into()),
            ty: tex_ty,
            binding: None,
        });
        module.functions.append(func, naga::Span::UNDEFINED);
        let err = crate::compute::reject_storage_texture_params(&module).unwrap_err();
        assert!(
            format!("{err:#}").contains("RW textures passed to functions are not supported"),
            "unexpected error: {err:#}"
        );
    }

    #[test]
    fn check_program_and_compute_report_warnings_and_errors() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let warn_prog = Program {
            file: PathBuf::from("Warning.shader"),
            source: "#pragma vertex vert\n#pragma fragment frag\n#pragma unknown_probe_directive\n\
                     float4 vert(float4 v : POSITION) : SV_POSITION { return v; }\n\
                     float4 frag() : SV_Target { return float4(1,1,1,1); }\n"
                .into(),
            cg: false,
            light_mode: None,
        };
        let diags = compiler.check_program(&warn_prog, true);
        assert_eq!(diags.len(), 1, "expected single pragma warning: {diags:?}");
        assert!(diags[0].is_warning);
        assert_eq!(diags[0].line, 3);

        let clean_comments_and_inactive = Program {
            file: PathBuf::from("CleanBranches.shader"),
            source: "#pragma vertex vert\n#pragma fragment frag\n\
                     /* #pragma bogus_in_block_comment */\n\
                     // #pragma bogus_in_line_comment\n\
                     #if 0\n\
                     #pragma bogus_in_inactive_if\n\
                     #endif\n\
                     #ifdef UNDEFINED_PROBE_MACRO\n\
                     #pragma bogus_in_inactive_ifdef\n\
                     #endif\n\
                     float4 vert(float4 v : POSITION) : SV_POSITION { return v; }\n\
                     float4 frag() : SV_Target { return float4(1,1,1,1); }\n"
                .into(),
            cg: false,
            light_mode: None,
        };
        let clean_diags = compiler.check_program(&clean_comments_and_inactive, true);
        assert!(
            clean_diags.is_empty(),
            "commented or inactive pragmas must not warn: {clean_diags:?}"
        );

        let err_prog = Program {
            file: PathBuf::from("Err.shader"),
            source: "#pragma vertex vert\n#pragma fragment frag\n\
                     float4 vert(float4 v : POSITION) : SV_POSITION { return v; }\n\
                     float4 frag() : SV_Target { return undeclared_ident_xyz; }\n"
                .into(),
            cg: false,
            light_mode: None,
        };
        let err_diags = compiler.check_program(&err_prog, true);
        assert!(
            err_diags.iter().any(|d| !d.is_warning && d.line > 0),
            "expected HLSL compile error with positive line: {err_diags:?}"
        );

        let comp_err = compute::ComputeProgram {
            file: PathBuf::from("Err.compute"),
            source: "#pragma kernel CSMain\n#include \"MissingFileXYZ.hlsl\"\n[numthreads(1,1,1)] void CSMain() {}\n".into(),
        };
        let comp_diags = compiler.check_compute(&comp_err);
        assert_eq!(comp_diags.len(), 1);
        assert!(!comp_diags[0].is_warning);
        assert_eq!(comp_diags[0].line, 2);
    }

    #[test]
    fn pre_preprocess_cache_hit_skips_preprocessing_and_invalidates_soundly() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-precache-gfx-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let shaders_dir = dir.join("project/Assets/Shaders");
        let cg_dir = dir.join("cg_includes");
        let cache_dir = dir.join("cache");
        std::fs::create_dir_all(&shaders_dir).unwrap();
        std::fs::create_dir_all(&cg_dir).unwrap();
        std::fs::create_dir_all(&cache_dir).unwrap();

        let leaf_path = shaders_dir.join("Leaf.hlsl");
        let mid_path = shaders_dir.join("Mid.hlsl");
        let cg_fallback = cg_dir.join("Fallback.hlsl");
        std::fs::write(&leaf_path, "float4 _LeafA;\n#define LEAF_VAL _LeafA\n").unwrap();
        std::fs::write(&mid_path, "#include \"Leaf.hlsl\"\n").unwrap();
        std::fs::write(&cg_fallback, "float4 _FromCg;\n#define EXTRA_VAL _FromCg\n").unwrap();

        let make_settings = |platform_defines: Vec<String>| Settings {
            includes: Includes {
                project: dir.join("project"),
                packages: Vec::new(),
                cg_includes: Some(cg_dir.clone()),
            },
            unity_version: 6000071,
            cache_dir: Some(cache_dir.clone()),
            platform_defines,
            ..Settings::default()
        };

        let base_source = r#"
#pragma vertex vert
#pragma fragment frag
#pragma multi_compile _ ALT_ON
#include "Mid.hlsl"
#include "Fallback.hlsl"
#ifdef ALT_ON
float4 _AltTint;
#endif
#ifdef EXTRA_DEF
float4 _ExtraDefTint;
#endif
float4 vert(float4 p : POSITION) : SV_Position { return p; }
float4 frag() : SV_Target {
    float4 c = LEAF_VAL + EXTRA_VAL;
#ifdef ALT_ON
    c += _AltTint;
#endif
#ifdef EXTRA_DEF
    c += _ExtraDefTint;
#endif
    return c;
}
"#;
        let prog = Program {
            file: shaders_dir.join("Test.shader"),
            source: base_source.into(),
            cg: false,
            light_mode: None,
        };

        // 1. Cold compile populates both post-preprocess and pre-preprocess caches.
        let mut c1 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let compiled1 = c1.compile(&prog, &[], true).unwrap();
        assert!(c1.preprocess_runs() > 0, "cold compile must preprocess");
        assert!(compiled1.uniforms.iter().any(|u| u.name == "_LeafA"));
        assert!(compiled1.uniforms.iter().any(|u| u.name == "_FromCg"));

        // 2. Warm compile on a fresh ShaderCompiler must hit pre-preprocess cache with 0 preprocess runs.
        let mut c2 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let compiled2 = c2.compile(&prog, &[], true).unwrap();
        assert_eq!(
            c2.preprocess_runs(),
            0,
            "warm pre-preprocess hit must skip HLSL preprocessing"
        );
        assert_eq!(*compiled1, *compiled2);

        // 2b. Non-RWTexture shaders reuse the pre-preprocess index across different UAV formats.
        let mut c2_uav = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let compiled2_uav = c2_uav
            .compile_with_uav_formats(&prog, &[], true, &[(0, "Rgba16Float".into())])
            .unwrap();
        assert_eq!(
            c2_uav.preprocess_runs(),
            0,
            "non-RWTexture shader should hit pre-preprocess cache across UAV formats"
        );
        assert_eq!(*compiled1, *compiled2_uav);

        // 3. Modifying a transitive #include (Leaf.hlsl) must invalidate cleanly.
        std::fs::write(&leaf_path, "float4 _LeafB;\n#define LEAF_VAL _LeafB\n").unwrap();
        let mut c3 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let compiled3 = c3.compile(&prog, &[], true).unwrap();
        assert!(
            c3.preprocess_runs() > 0,
            "transitive include edit must miss pre-preprocess cache"
        );
        assert!(compiled3.uniforms.iter().any(|u| u.name == "_LeafB"));
        assert!(!compiled3.uniforms.iter().any(|u| u.name == "_LeafA"));

        // Warm hit after transitive edit succeeds with 0 preprocess runs.
        let mut c3_warm = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let compiled3_warm = c3_warm.compile(&prog, &[], true).unwrap();
        assert_eq!(c3_warm.preprocess_runs(), 0);
        assert_eq!(*compiled3, *compiled3_warm);

        // 4. Adding a higher-priority shadowing #include file must invalidate cleanly.
        let shadow_path = shaders_dir.join("Fallback.hlsl");
        std::fs::write(
            &shadow_path,
            "float4 _FromShadow;\n#define EXTRA_VAL _FromShadow\n",
        )
        .unwrap();
        let mut c4 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let compiled4 = c4.compile(&prog, &[], true).unwrap();
        assert!(
            c4.preprocess_runs() > 0,
            "higher-priority shadowing include must miss pre-preprocess cache"
        );
        assert!(compiled4.uniforms.iter().any(|u| u.name == "_FromShadow"));
        assert!(!compiled4.uniforms.iter().any(|u| u.name == "_FromCg"));

        // 5. Changing a keyword or platform define must miss cleanly.
        let mut c5 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let compiled_kw = c5.compile(&prog, &["ALT_ON".into()], true).unwrap();
        assert!(c5.preprocess_runs() > 0);
        assert!(compiled_kw.uniforms.iter().any(|u| u.name == "_AltTint"));

        let mut c6 = ShaderCompiler::new(make_settings(vec!["EXTRA_DEF".into()])).unwrap();
        let compiled_def = c6.compile(&prog, &[], true).unwrap();
        assert!(c6.preprocess_runs() > 0);
        assert!(
            compiled_def
                .uniforms
                .iter()
                .any(|u| u.name == "_ExtraDefTint")
        );

        // 6. Changing the main source must miss cleanly.
        let mut edited_prog = prog.clone();
        edited_prog.source = format!("{base_source}\n// main-source-edited\n");
        let mut c7 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let _ = c7.compile(&edited_prog, &[], true).unwrap();
        assert!(c7.preprocess_runs() > 0);

        // 7. FORMAT_VERSION / COMPILER isolation: a different format version or compiler uses a
        // separate keyed directory and cache key prefix.
        assert_ne!(
            unbound_source_identity::keyed_dir(&cache_dir, FORMAT_VERSION, COMPILER),
            unbound_source_identity::keyed_dir(&cache_dir, FORMAT_VERSION + 1, COMPILER)
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn pre_preprocess_compute_cache_hit_skips_preprocessing_and_invalidates() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-precache-comp-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let shaders_dir = dir.join("project/Assets/Shaders");
        let cache_dir = dir.join("cache");
        std::fs::create_dir_all(&shaders_dir).unwrap();
        std::fs::create_dir_all(&cache_dir).unwrap();

        let leaf_path = shaders_dir.join("CompLeaf.hlsl");
        let mid_path = shaders_dir.join("CompMid.hlsl");
        std::fs::write(&leaf_path, "float _ScaleA;\n#define COMP_SCALE _ScaleA\n").unwrap();
        std::fs::write(&mid_path, "#include \"CompLeaf.hlsl\"\n").unwrap();

        let make_settings = || Settings {
            includes: Includes {
                project: dir.join("project"),
                packages: Vec::new(),
                cg_includes: None,
            },
            unity_version: 6000071,
            cache_dir: Some(cache_dir.clone()),
            ..Settings::default()
        };

        let prog = compute::ComputeProgram {
            file: shaders_dir.join("Test.compute"),
            source: r#"
#pragma kernel CSMain
#pragma multi_compile _ DOUBLE_ON
#include "CompMid.hlsl"
RWStructuredBuffer<float> _Out;
[numthreads(8, 1, 1)]
void CSMain(uint3 id : SV_DispatchThreadID) {
    float v = COMP_SCALE;
#ifdef DOUBLE_ON
    v *= 2.0;
#endif
    _Out[id.x] = v;
}
"#
            .into(),
        };

        // 1. Cold compute compile populates pre-preprocess caches.
        let mut c1 = ShaderCompiler::new(make_settings()).unwrap();
        let k1 = c1.compile_kernel(&prog, "CSMain", &[], &[]).unwrap();
        assert!(c1.preprocess_runs() > 0);
        assert!(
            k1.blocks
                .iter()
                .flat_map(|b| &b.uniforms)
                .any(|u| u.name == "_ScaleA")
        );

        // 2. Warm compute compile on fresh compiler hits pre-preprocess cache with 0 preprocess runs.
        let mut c2 = ShaderCompiler::new(make_settings()).unwrap();
        let k2 = c2.compile_kernel(&prog, "CSMain", &[], &[]).unwrap();
        assert_eq!(
            c2.preprocess_runs(),
            0,
            "warm compute pre-preprocess hit must skip HLSL preprocessing"
        );
        assert_eq!(*k1, *k2);

        // 3. Modifying transitive include invalidates cleanly.
        std::fs::write(&leaf_path, "float _ScaleB;\n#define COMP_SCALE _ScaleB\n").unwrap();
        let mut c3 = ShaderCompiler::new(make_settings()).unwrap();
        let k3 = c3.compile_kernel(&prog, "CSMain", &[], &[]).unwrap();
        assert!(c3.preprocess_runs() > 0);
        assert!(
            k3.blocks
                .iter()
                .flat_map(|b| &b.uniforms)
                .any(|u| u.name == "_ScaleB")
        );

        // 4. Keyword change misses cleanly.
        let mut c4 = ShaderCompiler::new(make_settings()).unwrap();
        let k4 = c4
            .compile_kernel(&prog, "CSMain", &["DOUBLE_ON".into()], &[])
            .unwrap();
        assert!(c4.preprocess_runs() > 0);
        assert_eq!(k4.keywords, vec!["DOUBLE_ON"]);

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn pragma_lines_compute_keywords_and_workgroup_size_cache_hit_and_invalidate() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-precache-decl-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let shaders_dir = dir.join("project/Assets/Shaders");
        let cg_dir = dir.join("cg");
        let cache_dir = dir.join("cache");
        std::fs::create_dir_all(&shaders_dir).unwrap();
        std::fs::create_dir_all(&cg_dir).unwrap();
        std::fs::create_dir_all(&cache_dir).unwrap();

        let leaf_path = shaders_dir.join("DeclLeaf.hlsl");
        let mid_path = shaders_dir.join("DeclMid.hlsl");
        let cg_fallback = cg_dir.join("DeclFallback.hlsl");
        std::fs::write(&leaf_path, "#pragma multi_compile _ LEAF_A\n").unwrap();
        std::fs::write(
            &mid_path,
            "#include_with_pragmas \"DeclLeaf.hlsl\"\n#include_with_pragmas \"DeclFallback.hlsl\"\n",
        )
        .unwrap();
        std::fs::write(&cg_fallback, "#pragma multi_compile _ FROM_CG\n").unwrap();

        let make_settings = |defines: Vec<String>| Settings {
            includes: Includes {
                project: dir.join("project"),
                packages: Vec::new(),
                cg_includes: Some(cg_dir.clone()),
            },
            unity_version: 6000071,
            cache_dir: Some(cache_dir.clone()),
            platform_defines: defines,
            ..Settings::default()
        };

        let prog = Program {
            file: shaders_dir.join("Decl.shader"),
            source: r#"
#pragma vertex vert
#pragma fragment frag
#include_with_pragmas "DeclMid.hlsl"
#ifdef EXTRA_DEF
#pragma multi_compile _ EXTRA_KW
#endif
"#
            .into(),
            cg: false,
            light_mode: None,
        };

        // 1. Cold pragma_lines populates pl-*.json.
        let mut c1 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let p1 = c1.pragma_lines(&prog).unwrap();
        assert!(c1.preprocess_runs() > 0);
        assert!(p1.iter().any(|p| p.words.contains(&"LEAF_A".to_string())));
        assert!(p1.iter().any(|p| p.words.contains(&"FROM_CG".to_string())));

        // 2. Warm pragma_lines on fresh compiler hits disk with 0 preprocess runs.
        let mut c2 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let p2 = c2.pragma_lines(&prog).unwrap();
        assert_eq!(c2.preprocess_runs(), 0);
        assert_eq!(p1, p2);

        // 3. Transitive include edit invalidates cleanly.
        std::fs::write(&leaf_path, "#pragma multi_compile _ LEAF_B\n").unwrap();
        let mut c3 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let p3 = c3.pragma_lines(&prog).unwrap();
        assert!(c3.preprocess_runs() > 0);
        assert!(p3.iter().any(|p| p.words.contains(&"LEAF_B".to_string())));
        assert!(!p3.iter().any(|p| p.words.contains(&"LEAF_A".to_string())));

        // 4. Higher-priority shadowing include creation and deletion invalidate cleanly.
        let shadow_path = shaders_dir.join("DeclFallback.hlsl");
        std::fs::write(&shadow_path, "#pragma multi_compile _ FROM_SHADOW\n").unwrap();
        let mut c4 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let p4 = c4.pragma_lines(&prog).unwrap();
        assert!(c4.preprocess_runs() > 0);
        assert!(
            p4.iter()
                .any(|p| p.words.contains(&"FROM_SHADOW".to_string()))
        );
        assert!(!p4.iter().any(|p| p.words.contains(&"FROM_CG".to_string())));

        std::fs::remove_file(&shadow_path).unwrap();
        let mut c5 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let p5 = c5.pragma_lines(&prog).unwrap();
        assert!(c5.preprocess_runs() > 0);
        assert!(p5.iter().any(|p| p.words.contains(&"FROM_CG".to_string())));

        // 5. Define change misses cleanly.
        let mut c6 = ShaderCompiler::new(make_settings(vec!["EXTRA_DEF".into()])).unwrap();
        let p6 = c6.pragma_lines(&prog).unwrap();
        assert!(c6.preprocess_runs() > 0);
        assert!(p6.iter().any(|p| p.words.contains(&"EXTRA_KW".to_string())));

        // 6. Corrupt cache file recovers cleanly.
        let keyed = unbound_source_identity::keyed_dir(&cache_dir, FORMAT_VERSION, COMPILER);
        for entry in std::fs::read_dir(&keyed).unwrap().flatten() {
            let name = entry.file_name().to_string_lossy().into_owned();
            if name.starts_with("pl-") {
                std::fs::write(entry.path(), "{corrupt").unwrap();
            }
        }
        let mut c7 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let p7 = c7.pragma_lines(&prog).unwrap();
        assert!(c7.preprocess_runs() > 0);
        assert_eq!(p7, p5);

        // 7. compute_keywords and kernel_workgroup_size warm disk hit (0 preprocess) + invalidation.
        let threads_inc = shaders_dir.join("Threads.hlsl");
        std::fs::write(&threads_inc, "#define WG_X 8\n").unwrap();
        let comp = compute::ComputeProgram {
            file: shaders_dir.join("Work.compute"),
            source: r#"
#pragma kernel CSMain
#pragma multi_compile _ WIDE_WG
#include "Threads.hlsl"
#include_with_pragmas "DeclMid.hlsl"
RWStructuredBuffer<float> _Out;
#ifdef WIDE_WG
[numthreads(16, 2, 1)]
#else
[numthreads(WG_X, 2, 1)]
#endif
void CSMain(uint3 id : SV_DispatchThreadID) {
    _Out[id.x] = 1.0;
}
"#
            .into(),
        };

        let mut k1 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let kw1 = k1.compute_keywords(&comp).unwrap();
        let wg1 = k1.kernel_workgroup_size(&comp, "CSMain", &[]).unwrap();
        assert!(k1.preprocess_runs() > 0);
        assert_eq!(wg1, [8, 2, 1]);
        assert!(kw1.iter().any(|k| k.name == "LEAF_B"));

        let mut k2 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let kw2 = k2.compute_keywords(&comp).unwrap();
        let wg2 = k2.kernel_workgroup_size(&comp, "CSMain", &[]).unwrap();
        assert_eq!(
            k2.preprocess_runs(),
            0,
            "warm compute_keywords and kernel_workgroup_size must skip preprocessing"
        );
        assert_eq!(kw1, kw2);
        assert_eq!(wg1, wg2);

        // Editing Threads.hlsl invalidates kernel_workgroup_size.
        std::fs::write(&threads_inc, "#define WG_X 32\n").unwrap();
        let mut k3 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let wg3 = k3.kernel_workgroup_size(&comp, "CSMain", &[]).unwrap();
        assert!(k3.preprocess_runs() > 0);
        assert_eq!(wg3, [32, 2, 1]);

        // Keyword change selects the alternate workgroup size.
        let mut k4 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        let wg4 = k4
            .kernel_workgroup_size(&comp, "CSMain", &["WIDE_WG".into()])
            .unwrap();
        assert!(k4.preprocess_runs() > 0);
        assert_eq!(wg4, [16, 2, 1]);

        // Compile failure still returns Err and does not poison the cache.
        let bad_comp = compute::ComputeProgram {
            file: shaders_dir.join("Bad.compute"),
            source: "#pragma kernel CSMain\nvoid CSMain() { unknown_fn(); }\n".into(),
        };
        let mut k5 = ShaderCompiler::new(make_settings(vec![])).unwrap();
        assert!(k5.kernel_workgroup_size(&bad_comp, "CSMain", &[]).is_err());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn include_cache_invalidates_isolates_variants_and_handles_degenerate_includes() {
        let dir = std::env::temp_dir().join(format!(
            "unbound_include_cache_test_{}_{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let shaders_dir = dir.join("Assets/Shaders");
        let cg_dir = dir.join("CGIncludes");
        std::fs::create_dir_all(&shaders_dir).unwrap();
        std::fs::create_dir_all(&cg_dir).unwrap();

        let shared_inc = shaders_dir.join("SharedColor.hlsl");
        let fallback_inc = cg_dir.join("FallbackScale.hlsl");
        std::fs::write(&fallback_inc, "#define SCALE_VAL 1.0\n").unwrap();
        std::fs::write(
            &shared_inc,
            "\u{feff}#pragma once\r\n\
             #include \"FallbackScale.hlsl\"\r\n\
             #ifdef USE_BLUE\r\n\
             #define COLOR_VEC float4(0.0, 0.0, SCALE_VAL, 1.0)\r\n\
             #else\r\n\
             #define COLOR_VEC float4(SCALE_VAL, 0.0, 0.0, 1.0)\r\n\
             #endif\r\n",
        )
        .unwrap();

        let make_settings = || Settings {
            includes: Includes {
                project: dir.clone(),
                packages: Vec::new(),
                cg_includes: Some(cg_dir.clone()),
            },
            unity_version: 6000071,
            cache_dir: None,
            ..Default::default()
        };
        let make_program = |name: &str, extra: &str| Program {
            file: shaders_dir.join(name),
            source: format!(
                "#pragma vertex V\n\
                 #pragma fragment F\n\
                 #pragma multi_compile _ USE_BLUE\n\
                 #include \"SharedColor.hlsl\"\n\
                 {extra}\n\
                 float4 V(float4 p : POSITION) : SV_POSITION {{ return p; }}\n\
                 float4 F() : SV_Target {{ return COLOR_VEC; }}\n"
            ),
            cg: false,
            light_mode: None,
        };

        let mut compiler = ShaderCompiler::new(make_settings()).unwrap();
        let prog_a = make_program("A.shader", "");
        let red_a = compiler.compile(&prog_a, &[], true).unwrap();
        let blue_a = compiler
            .compile(&prog_a, &["USE_BLUE".into()], true)
            .unwrap();
        // Variant isolation: sharing the cached parsed include across variants must preserve
        // distinct macro expansions.
        assert_ne!(red_a.fragment, blue_a.fragment);

        // Bit-equivalence: compiling on a warm include cache vs a fresh compiler produces
        // identical compiled output.
        let prog_b = make_program("B.shader", "// shares SharedColor.hlsl");
        let warm_b = compiler
            .compile(&prog_b, &["USE_BLUE".into()], true)
            .unwrap();
        let mut fresh = ShaderCompiler::new(make_settings()).unwrap();
        let cold_b = fresh.compile(&prog_b, &["USE_BLUE".into()], true).unwrap();
        assert_eq!(warm_b, cold_b);

        // Include cache invalidation on same-session file edit (same byte length to catch
        // coarse-mtime / same-size updates too).
        std::fs::write(&fallback_inc, "#define SCALE_VAL 2.0\n").unwrap();
        let prog_c = make_program("C.shader", "// after FallbackScale edit");
        let edited = compiler.compile(&prog_c, &[], true).unwrap();
        assert_ne!(edited.fragment, red_a.fragment);
        assert!(edited.fragment.contains("2.0") || edited.fragment.contains("2f"));

        // Higher-priority shadowing file appearing in shader directory supersedes CGIncludes.
        let shadow_inc = shaders_dir.join("FallbackScale.hlsl");
        std::fs::write(&shadow_inc, "#define SCALE_VAL 3.0\n").unwrap();
        let prog_d = make_program("D.shader", "// after shadow create");
        let shadowed = compiler.compile(&prog_d, &[], true).unwrap();
        assert_ne!(shadowed.fragment, edited.fragment);
        assert!(shadowed.fragment.contains("3.0") || shadowed.fragment.contains("3f"));

        // Deleting the shadowing file falls back cleanly to CGIncludes.
        std::fs::remove_file(&shadow_inc).unwrap();
        let prog_e = make_program("E.shader", "// after shadow delete");
        let unshadowed = compiler.compile(&prog_e, &[], true).unwrap();
        assert_eq!(unshadowed.fragment, edited.fragment);

        // Degenerate/malformed includes fail cleanly without poisoning the cache.
        let bad_inc = shaders_dir.join("Bad.hlsl");
        std::fs::write(&bad_inc, "#if 1\nfloat x;\n").unwrap();
        let prog_bad = Program {
            file: shaders_dir.join("Bad.shader"),
            source: "#pragma vertex V\n#pragma fragment F\n#include \"Bad.hlsl\"\n\
                     float4 V(float4 p : POSITION) : SV_POSITION { return p; }\n\
                     float4 F() : SV_Target { return 1; }\n"
                .into(),
            cg: false,
            light_mode: None,
        };
        assert!(compiler.compile(&prog_bad, &[], true).is_err());

        // Fixing the malformed include on disk recovers cleanly in the same compiler instance.
        std::fs::write(&bad_inc, "#if 1\nfloat x;\n#endif\n").unwrap();
        let prog_fixed = Program {
            file: shaders_dir.join("Fixed.shader"),
            source: prog_bad.source.clone(),
            cg: false,
            light_mode: None,
        };
        assert!(compiler.compile(&prog_fixed, &[], true).is_ok());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn writable_globals_and_duplicate_overloads_preserve_edge_cases() {
        // Local shadowing after an earlier write expression, parameter shadowing, cbuffer
        // member write, and non-written globals.
        let src = "\
            cbuffer UnityPerMaterial {\n\
                float4 _Tint;\n\
                float _Unused;\n\
            };\n\
            float _Scale;\n\
            void ParamShadow(float _Scale) { _Scale *= 2.0; }\n\
            void LocalShadow() { _Unused += 1.0; float _Unused = 0.0; }\n\
            void RealWrite() { _Tint.rgb *= _Scale; }\n";
        let rewritten = writable_globals(src);
        assert!(rewritten.contains("static float4 _Tint__unbound = _Tint;"));
        assert!(!rewritten.contains("_Scale__unbound"));
        assert!(!rewritten.contains("_Unused__unbound"));
        assert!(rewritten.contains("_Tint__unbound.rgb *= _Scale;"));

        // Duplicate overloads with many blank lines and `#line` directives before definitions.
        let blanks = "\n".repeat(500);
        let dup_src = format!(
            "{blanks}#line 10 \"a.hlsl\"\nfloat Foo(float x) {{ return x; }}\n\
             {blanks}#line 20 \"b.hlsl\"\nhalf Foo(half x) {{ return x; }}\n\
             float Bar(float x) {{ return x; }}\n"
        );
        let deduped = drop_duplicate_overloads(&dup_src);
        assert!(deduped.contains("float Foo(float x)"));
        assert!(!deduped.contains("half Foo(half x)"));
        assert!(deduped.contains("float Bar(float x)"));

        // `needs_shaderc_preprocess` skips clean preprocessed HLSL (even with `#pragma pack_matrix`),
        // but triggers for comments, line continuations, or non-`#pragma` directives.
        assert!(!needs_shaderc_preprocess(
            "#pragma pack_matrix(row_major)\nfloat4 V(float4 p : POSITION) : SV_POSITION { return p; }\n"
        ));
        assert!(needs_shaderc_preprocess("// comment\nfloat x;\n"));
        assert!(needs_shaderc_preprocess("/* block */\nfloat x;\n"));
        assert!(needs_shaderc_preprocess("#define X 1\nfloat x = X;\n"));
        assert!(needs_shaderc_preprocess("#line 5\nfloat x;\n"));
        assert!(needs_shaderc_preprocess("int v = __VERSION__;\n"));
        assert!(needs_shaderc_preprocess("float x = 1 + \\\n2;\n"));
    }

    #[test]
    fn sampler1d_compiles_as_2d_at_v_half_and_explicit_texture1d_fails_loudly() {
        let mut compiler = ShaderCompiler::new(Settings::default()).unwrap();
        let prog = Program {
            file: PathBuf::from("Sampler1D.shader"),
            source: r#"
                #pragma vertex vert
                #pragma fragment frag
                sampler1D _DiffuseRampTex;
                float _U;
                int _Mode;
                struct v2f {
                    float4 pos : SV_POSITION;
                    float4 vSample : TEXCOORD0;
                };
                v2f vert(float4 p : POSITION) {
                    v2f o;
                    o.pos = p;
                    o.vSample = tex1Dlod(_DiffuseRampTex, float4(_U, 0.0, 0.0, 0.0));
                    return o;
                }
                float4 frag(v2f i) : SV_Target {
                    if (_Mode == 0) return tex1D(_DiffuseRampTex, _U);
                    if (_Mode == 1) return tex1Dlod(_DiffuseRampTex, float4(_U, 0.0, 0.0, 0.0));
                    if (_Mode == 2) return tex1Dbias(_DiffuseRampTex, float4(_U, 0.0, 0.0, 0.0));
                    if (_Mode == 3) return tex1Dgrad(_DiffuseRampTex, _U, 0.0, 0.0);
                    if (_Mode == 4) return tex1D(_DiffuseRampTex, _U, 0.0, 0.0);
                    if (_Mode == 5) return tex1Dproj(_DiffuseRampTex, float2(_U * 2.0, 2.0));
                    if (_Mode == 6) return tex1Dproj(_DiffuseRampTex, float4(_U * 2.0, 0.0, 0.0, 2.0));
                    return i.vSample;
                }
            "#
            .into(),
            cg: false,
            light_mode: None,
        };
        let compiled = compiler
            .compile(&prog, &[], true)
            .expect("sampler1D shader must compile");
        let idx = compiled
            .textures
            .iter()
            .position(|t| t == "_DiffuseRampTex")
            .expect("_DiffuseRampTex must be reflected");
        assert_eq!(compiled.texture_dims[idx], TextureDim::D2);
        assert!(
            compiled.fragment.contains("texture_2d<f32>")
                && compiled.vertex.contains("texture_2d<f32>"),
            "expected 2D texture in vertex and fragment WGSL:\n{}\n---\n{}",
            compiled.vertex,
            compiled.fragment
        );
        assert!(
            compiled.fragment.contains("0.5") && compiled.vertex.contains("0.5"),
            "expected v = 0.5 sample coordinate in vertex and fragment WGSL:\n{}\n---\n{}",
            compiled.vertex,
            compiled.fragment
        );

        // Explicit HLSL `Texture1D` (not legacy `sampler1D`) still fails loudly because Unity
        // has no 1D texture asset type and `ImageDimension::D1` is unsupported.
        let explicit_t1d = Program {
            file: PathBuf::from("ExplicitTexture1D.shader"),
            source: r#"
                #pragma vertex vert
                #pragma fragment frag
                Texture1D<float4> _Ramp;
                SamplerState sampler_Ramp;
                float4 vert(float4 p : POSITION) : SV_POSITION { return p; }
                float4 frag() : SV_Target { return _Ramp.Sample(sampler_Ramp, 0.5); }
            "#
            .into(),
            cg: false,
            light_mode: None,
        };
        let err = compiler
            .compile(&explicit_t1d, &[], true)
            .expect_err("explicit Texture1D must fail loudly");
        assert!(
            err.to_string().contains("D1") && err.to_string().contains("not supported"),
            "unexpected error for explicit Texture1D: {err}"
        );

        // OpenGL multi-stage path (`SAMPLERS_TEX_MACROS_OPENGL`) exercises every `tex1D*` macro.
        let mut gl_compiler = ShaderCompiler::new(Settings {
            opengl_shading_language: true,
            ..Settings::default()
        })
        .unwrap();
        let geom_prog = Program {
            file: PathBuf::from("Sampler1DGeom.shader"),
            source: r#"
                #pragma vertex vert
                #pragma geometry geom
                #pragma fragment frag
                sampler1D _DiffuseRampTex;
                float _U;
                int _Mode;
                struct v2g { float4 pos : SV_POSITION; };
                struct g2f { float4 pos : SV_POSITION; float4 vSample : TEXCOORD0; };
                v2g vert(float4 p : POSITION) { v2g o; o.pos = p; return o; }
                [maxvertexcount(1)]
                void geom(point v2g input[1], inout PointStream<g2f> stream) {
                    g2f o;
                    o.pos = input[0].pos;
                    o.vSample = tex1Dlod(_DiffuseRampTex, float4(_U, 0.0, 0.0, 0.0));
                    stream.Append(o);
                }
                float4 frag(g2f i) : SV_Target {
                    if (_Mode == 0) return tex1D(_DiffuseRampTex, _U);
                    if (_Mode == 1) return tex1Dlod(_DiffuseRampTex, float4(_U, 0.0, 0.0, 0.0));
                    if (_Mode == 2) return tex1Dbias(_DiffuseRampTex, float4(_U, 0.0, 0.0, 0.0));
                    if (_Mode == 3) return tex1Dgrad(_DiffuseRampTex, _U, 0.0, 0.0);
                    if (_Mode == 4) return tex1D(_DiffuseRampTex, _U, 0.0, 0.0);
                    if (_Mode == 5) return tex1Dproj(_DiffuseRampTex, float2(_U * 2.0, 2.0));
                    if (_Mode == 6) return tex1Dproj(_DiffuseRampTex, float4(_U * 2.0, 0.0, 0.0, 2.0));
                    return i.vSample;
                }
            "#
            .into(),
            cg: false,
            light_mode: None,
        };
        let gl_compiled = gl_compiler
            .compile(&geom_prog, &[], true)
            .expect("multi-stage OpenGL sampler1D macros must compile");
        let gl_idx = gl_compiled
            .textures
            .iter()
            .position(|t| t == "_DiffuseRampTex")
            .expect("_DiffuseRampTex must be reflected in multi-stage OpenGL shader");
        assert_eq!(gl_compiled.texture_dims[gl_idx], TextureDim::D2);
    }
}
