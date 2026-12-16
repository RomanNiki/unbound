# Sampler backend patch ledger

Upstream packages are pinned to **30.0.1**, unchanged from the workspace lockfile.
The SHA-256 values below identify the published `.crate` archives and are checked by
`reproduce.py` before extraction. All original upstream licenses remain in each package.

| Package | Archive SHA-256 |
| --- | --- |
| wgpu | `527ccdf43dd5b2e8676eed9984ce00e2bbb0a1b85b70c1969dcb6cd2eb55ab9e` |
| wgpu-core | `14c018fce9b6270aa203c2fdd56f3cce996713534bd757e4ea58c8560b121f14` |
| wgpu-hal | `b6b7fb58561a792bc237628ba0792e332de418fefe145f13b5ed8201e6d52f58` |

`reproduce.py` finishes with `native-vulkan-depth-pass.patch`, then `gl-present-wait.patch`,
`native-layout-gap-rebind.patch`, `gl-context-pin.patch`, `native-metal-packed-formats.patch`,
`native-texture-swizzle.patch`, `native-metal-anisotropic-nearest-mip.patch`,
`native-geom-tess-conservative.patch`, `native-metal-pso-binary-archive.patch`, and
`native-metal-prepass-cb-coalesce.patch`, after applying
`native-lod-bias.patch`, `gl-device.patch`,
`native-mirror-clamp.patch`, `native-depth-state.patch`,
`native-external-texture.patch`, `native-gl-mirror-clamp.patch`,
`native-vulkan-attachment-usage.patch` and `native-metal-image-load.patch` in that order. Together they contain every
source change relative to those archives. `reproduce.py --output <fresh-cache-directory>`
recreates the three patched source trees.
An optional `--archive-dir` supplies previously downloaded archives. The script does not
read the Cargo registry or depend on machine-specific paths. No dependency version changes
are required; Cargo's patch entries replace only these three packages.

The final `gl-float-targets.patch` enables float color attachments and filtering on
desktop OpenGL 4.5 core even when the optional extension string is absent. The
[OpenGL 4.5 core specification](https://registry.khronos.org/OpenGL/specs/gl/glspec45.core.pdf)
requires the float formats in table 8.12. OpenGL ES and WebGL keep their extension checks.
The `desktop_float_attachment_retains_hdr_values_when_sampled` test renders and samples
RGBA32F and RGBA16F on an EGL desktop device.

## APIs and ownership

- `wgpu::Device::create_sampler_with_lod_bias(desc, bias)` returns an ordinary owned sampler.
  Ordinary zero bias delegates to existing creation. The native method additionally permits
  anisotropic nearest-mip filtering on Vulkan. Non-Core backends return `None`.
- `wgpu::Device::native_sampler_lod_bias_limit()` reports support and the physical limit.
- The Core backend adds `lod_bias` and explicit `native_mip_filter` to its internal sampler descriptor and validates finite
  values, supported backend, and the physical device's actual bias range. Trace descriptors
  preserve it and default old serialized descriptors to zero.
- Vulkan HAL adds the bias to `VkSamplerCreateInfo` through the existing creation path.
  Its existing cache already hashes/compares `mip_lod_bias`. Core's sampler owns its device
  through `Arc`; its existing `Drop` destroys the sampler through HAL and the existing cache.
  No foreign handle is imported, borrowed, cast, or destroyed separately.
- `hal::vulkan::Device::sampler_lod_bias_limit()` returns the cached physical limit, or `None`
  on portability-subset devices because this backend does not enable `samplerMipLodBias`.
  Other native backends than Vulkan and desktop OpenGL (`gl-device.patch`, below) reject nonzero
  bias or the native filter opt-in with `UnsupportedLodBias`. There is no shader approximation. The engine keeps its prior
  zero-bias filtering policy when this native extension is unavailable.

NativeApi12, render-command protocol5, texture packet layouts and PhysX shim9 are unchanged.
These are Rust dependency APIs, not additions to the managed/native packet contract.

## Vulkan depth/stencil publication commands

`native-vulkan-depth-pass.patch` adds a prepared depth/stencil pass to Core's
ordinary deferred command stream. Preparation retains two Core attachment views
and the external pass/framebuffer description. Recording clones that prepared
object into the existing command list; it creates no encoder, label, transition
vector or separate submission per pass. Encoding transitions the two textures
with stack barriers and retains both views in the command buffer's resource
tracker. Vulkan HAL records the cached pass between ordinary commands.

The native preparation API is unsafe. The caller must initialize both matching
attachments through wgpu, own a compatible load/store render pass and framebuffer,
and retain those raw objects until GPU completion. Both attachments enter and
leave DEPTH_STENCIL_ATTACHMENT_OPTIMAL. The pass may not change descriptor or
pipeline bindings. Non-Vulkan devices and tracing reject preparation. Ordinary
WebGPU methods and the prohibition on mixing as_hal_mut with Core recording are
unchanged. No dependency version or persistent cache format changes.

The renderer uses this operation for the Unity 6000.0.71f1 NVIDIA stencil
publication controls in tests/projects/nativegfx. Its GPU unit control checks
stencil transfer and retirement after submission; the probe covers divergent
samples, native image edits, color-only passes and plugin pass boundaries.

## Measured cause and controls

Shader gradient scaling changed accepted values even when the old tolerance still passed.
The replacement applies bias in the sampler's LOD operation and preserves all implicit and
explicit gradients. Explicit-level, explicit-gradient, implicit-bias and implicit sampling
are checked separately through both legacy and object-style bindings. Integer texture loads
remain independent of samplers. See the
[Vulkan sampling operations](https://docs.vulkan.org/spec/latest/chapters/textures.html#textures-lod-and-scale-factor)
and [sampler bias rules](https://docs.vulkan.org/spec/latest/chapters/samplers.html).

`tests/projects/samplerbias` publishes independent byte-agreeing Unity6000.0.71f1 Native
references for Force/Enable/Disable. Main controls include initial/live properties, point and
trilinear filters, strengths1..16, and higher mip transitions. Bilinear and reused-handle live
policy controls are separate profiles. Full scalar unions keep every value and residual;
GPU tolerance0.002/state1e-6 are unchanged. A passing float tolerance is not exact sampling.

The measured NVIDIA Vulkan anisotropic transition has the same slopes as the OpenGL Core
Editor's but another origin, which is the Vulkan Editor's too (tests/projects/samplerbias,
`Reference/unity-<version>/vulkan`): each device's backend keeps its own, and no sampler is
centred any more. Other drivers and release profiles have not been measured. Shader cache14 uses a distinct native-sampler implementation key; rejected
shader-emulation entries cannot be reused. Final validation status and rejected experiments
belong in cache handoff reports, never in this source ledger.

Bilinear Native controls demonstrate nearest-mip selection even with active anisotropy.
The native creation opt-in permits that Vulkan combination while ordinary WebGPU sampler
validation stays unchanged. It does not enable nearest magnification/minification with
anisotropy. The same measured anisotropic origin governs the nearest-mip decision. Vulkan's
[sampler valid-usage rules](https://docs.vulkan.org/refpages/latest/refpages/source/VkSamplerCreateInfo.html)
permit independent mip selection and anisotropy for normalized coordinates.

The renderer does not permanently cache every nonzero float bias. Cached bind groups own
those sampler references, and the existing HAL cache deduplicates live creation descriptors.
This allows obsolete bias states to reach the ordinary destruction path.

## OpenGL device (`gl-device.patch`)

Unity's OpenGL Core device draws with wgpu's OpenGL backend (EGL). Each change below is marked
`Unbound:` in the source. "Measured" is what a Unity 6000.0.71f1 Editor capture or a GL query on
the measured machine (NVIDIA, driver 580) showed; the rest is what the OpenGL specification
requires. `crates/unbound-app/src/render/gl_backend_tests.rs` checks each change on a real
desktop OpenGL device through EGL (skipped without one; it must then be a 4.5 context).

| File / function | Change | Why |
| --- | --- | --- |
| `wgpu-hal/src/gles/egl.rs` `Inner::create` | A 4.5 core context is requested first, then the 3.3 one as before. | The OpenGL Core Editor's device is a 4.5 context (measured: tests/projects/urp CapsProbe `graphicsDeviceVersion` "OpenGL 4.5.0 NVIDIA"); the measured driver gives a 3.3 request exactly 3.3, without compute shaders, which the renderer needs (compute shaders, indirect validation). |
| `wgpu-hal/src/gles/egl.rs` `Instance::init` | Without a display handle, the X11 platform display of `$DISPLAY` (EGL opens it) where `EGL_EXT_platform_x11` is offered; else surfaceless, as before. | The device is made before its window (Bevy passes no display handle, and the device must exist before the game boots, when Unity loads preloaded plugins, tests/projects/nativegfx `plugin.load`); X11 windows of any connection to the server are presented to (measured: the surfaceless display has no window configs). |
| `wgpu-hal/src/gles/egl.rs` `choose_config` | On Linux a config that makes window surfaces is presentable, as on Android and Windows (before: only natively renderable ones). | Measured: the NVIDIA driver's X11 configs are not natively renderable, yet present to X11 windows (tests/projects/rtdepth `target.screen.*`). |
| `wgpu-hal/src/gles/adapter.rs` `Adapter::expose` | Loads `glTextureView` (OpenGL 4.3 or `GL_ARB_texture_view`, immutable storage) and reports `VIEW_FORMATS` only then; reads `GL_MAX_TEXTURE_LOD_BIAS` on desktop OpenGL. | Unity samples and renders textures through sRGB and linear views of one storage (sRGB render textures, `RenderTextureReadWrite`), samples single layers and faces, and biases samplers (`Texture.mipMapBias`). |
| `wgpu-hal/src/gles/device.rs` `create_texture_view`, `destroy_texture_view`; `mod.rs` `TextureView` | A view of another format, dimension, level range or layer range is its own OpenGL texture (`glTextureView`, levels and layers counted from the view's first; depth/stencil views keep the texture's format, their aspect still chosen when bound); the view owns and deletes it. Views equal to the whole texture stay the texture, as before. | Without it the backend ignored a view's format (sRGB views drew linear), could not sample a layer other than 0, and shared one base/max level between views of one texture. |
| `wgpu-hal/src/gles/device.rs` `create_texture` | A texture with view formats is never a renderbuffer. | A renderbuffer has no views. |
| `wgpu-hal/src/gles/mod.rs` `Texture::get_info_from_desc`, `log_failing_target_heuristics`, `conv.rs` `is_layered_target`, `queue.rs` `get_2d_target`, `set_attachment`, `device.rs` `create_texture` | A multisampled 2D texture is a `GL_TEXTURE_2D_MULTISAMPLE` texture (without filtering state), attached and bound as one. | `glTexStorage2DMultisample` refuses `GL_TEXTURE_2D` (measured: `GL_INVALID_ENUM`, then incomplete framebuffers), and the attachment path used the OpenGL ES render-to-texture extension. Unity's multisampled render textures with a sampled depth (camera MSAA, `bindTextureMS`) need it. |
| `wgpu-hal/src/gles/queue.rs` `ResetFramebuffer` | Detaches both `GL_RENDERBUFFER` and `GL_TEXTURE_2D` bindings on `DEPTH_STENCIL_ATTACHMENT` and every `COLOR_ATTACHMENTi` when resetting `draw_fbo`. | Detaching only via `glFramebufferTexture2D(..., 0, 0)` left prior renderbuffer attachments (such as the EGL swapchain's 1-sample renderbuffer or renderbuffer depth buffers) in client FBO state on Android OpenGL ES (gfxstream), making subsequent 4x MSAA texture passes fail with `GL_FRAMEBUFFER_INCOMPLETE_MULTISAMPLE` (`0x8d56`) / `GL_INVALID_FRAMEBUFFER_OPERATION` (`0x506`). |
| `wgpu-hal/src/gles/device.rs` `create_sampler`, `Device::sampler_lod_bias_limit`; `wgpu-core/src/device/resource.rs` `native_sampler_lod_bias_limit` | The native sampler LOD bias (above) on desktop OpenGL: `GL_TEXTURE_LOD_BIAS`, bounded by `GL_MAX_TEXTURE_LOD_BIAS`. | `Texture.mipMapBias` on the OpenGL Core device (tests/projects/samplerbias). |
| `wgpu-hal/src/gles/egl.rs` `AdapterContext::lock`, `AdapterContextLock::drop` | Another EGL context the thread had current before the lock is made current again after it (before: none). EGL reports the current context of the thread's bound client API, so the thread binds desktop OpenGL (`eglBindAPI`) before making its context current. | Native plugins call OpenGL from scripts with their context current on the game thread, which also drives the renderer (tests/projects/nativegfx). |
| `wgpu-hal/src/gles/queue.rs` `CopyTextureToBuffer` | A cube's face is read by its face target and a cube array's by its layer (before: an error was logged and nothing read); a volume's slices are read from the region's first slice, one after the other in the buffer (before: from the first slice up to the count, each at its own index). | `Cubemap.GetPixels`, `Camera.RenderToCubemap` into a Cubemap, reads of a cube render texture's faces (tests/projects/builtinfx `cubemap_*`, cmdbuffers `convert.*`, assetinstantiate `cube.*`) and `AsyncGPUReadback` of a Texture3D's slices (tests/projects/gpubuffers `rb.volume.*`). |
| `wgpu-hal/src/gles/queue.rs` `CopyTextureToTexture`; `adapter.rs` `Adapter::expose`, `mod.rs` `AdapterShared::copy_image` | Where the context copies images (`glCopyImageSubData`: OpenGL 4.3 or `GL_ARB_copy_image`), a copy between textures is one image copy over every layer or slice of its region, a cube's faces being its layers; else the framebuffer copy, as before. | The framebuffer copy attached a cube by the cube's own target (an OpenGL error, and the last attachment was copied instead) and copied one layer whatever the region's depth: `Graphics.CopyTexture` and `ConvertTexture` of cube faces (tests/projects/cmdbuffers `convert.toface`, `convert.cubetocube`). |
| `wgpu-hal/src/gles/adapter.rs` `Adapter::expose`, `texture_format_capabilities`; `mod.rs` `AdapterShared::desktop_image_formats` | On desktop OpenGL with image load and store (4.2 or `GL_ARB_shader_image_load_store`), every format of its image format table that the backend has is a storage format: the 8- and 16-bit one- and two-channel formats, `Rg32*`, `Rgb10a2*` and `Rg11b10Ufloat` too (before: OpenGL ES 3.1's formats only). | Kernels write RW render textures in their own format: without storage access the renderer keeps such a texture in a wider format, and a kernel then read channels and bits the format does not have (tests/projects/textureformats `rt.R16_SInt.kernel.load`, `rt.ARGB2101010.kernel.read`). |
| `wgpu-hal/src/gles/adapter.rs` `Adapter::renders_into`, `Adapter::expose`, `texture_format_capabilities`; `mod.rs` `AdapterShared::snorm8_renderable` | On desktop OpenGL the 8- and 16-bit signed normalized formats are drawn into where the driver makes a framebuffer of one complete (asked once, of `GL_RGBA8_SNORM` and `GL_RGBA16_SNORM`); before: never the 8-bit ones, the 16-bit ones by `GL_EXT_render_snorm`, which a desktop context does not list. | URP draws view-space normals into an `R8G8B8A8_SNorm` target on the OpenGL Core Editor; kept as unsigned 8 bits the normals lost their sign and SSAO differed (tests/projects/urp `ssao*`, `paths-opengl/ssao_*`). Measured: the NVIDIA driver's framebuffers of both formats are complete. |
| `wgpu-hal/src/gles/mod.rs` `MAX_TEXTURE_SLOTS`, `MAX_SAMPLERS`; `adapter.rs` `Adapter::expose` | 32 texture slots and samplers (before: 16 each); the device's sampled textures and samplers per stage are the context's texture units (`GL_MAX_TEXTURE_IMAGE_UNITS`, `GL_MAX_VERTEX_TEXTURE_IMAGE_UNITS`, `GL_MAX_COMBINED_TEXTURE_IMAGE_UNITS` and, with compute shaders, `GL_MAX_COMPUTE_TEXTURE_IMAGE_UNITS`, the least of them) up to those 32, the most the command encoder's 32-bit dirty-texture masks hold. | URP's Lit with Adaptive Probe Volumes (`PROBE_VOLUMES_L1`) binds 21 textures in a stage, over the 16 the backend allowed (creating the pipeline failed and the renderer stopped); measured: the NVIDIA driver gives each stage 32 units and binds 192 at once (`gl_backend_tests::a_stage_binds_the_contexts_texture_units`). |
| `wgpu-hal/src/gles/egl.rs` `Instance::enumerate_adapters` | Desktop OpenGL contexts enable `GL_TEXTURE_CUBE_MAP_SEAMLESS`. | Unity's devices filter a cube map across the edges of its faces, as OpenGL ES and the other backends always do; without it reflections sampled near a face's edge differed from the Editor's (tests/projects/assetbundles `thing`, builtinfx `probe_*`). |
| `wgpu/src/api/queue.rs` `Queue::submit`, `SUBMISSION`; `wgpu/src/api/surface.rs` `Surface::configure` | A submission and a surface configuration hold one process-wide lock, so they never overlap on different threads. A callback a configuration fires must not submit. | The game thread submits the renderer's commands while Bevy's render thread configures the window's surface (when it is made, resized or found outdated): Core's configuration waits for the GPU and fails when a submission arrives meanwhile ("Failed to wait for GPU to come idle", then a panic acquiring the unconfigured surface: tests/projects/display on the OpenGL device), and Vulkan's waits for the device to idle, which no submission may overlap. |

## Vulkan mirror-clamp (`native-mirror-clamp.patch`)

The optional `VK_KHR_sampler_mirror_clamp_to_edge` extension is enabled when advertised,
including on Vulkan 1.2+ devices. `Device::native_sampler_mirror_clamp()` reports its enabled
state, or `None` for other backends. The native sampler options carry three independent
mirror-clamp axes through Core validation, trace descriptors and HAL. Core rejects an opt-in
unless the extension is enabled. Vulkan uses `VK_SAMPLER_ADDRESS_MODE_MIRROR_CLAMP_TO_EDGE`
for those axes; ordinary descriptors, LOD bias and sampler ownership remain unchanged.

Unity 6000.0.71f1 documents MirrorOnce as reflection around zero followed by edge clamping,
with support dependent on the device. `tests/projects/samplerstates` covers texture-owned
and inline samplers, all three volume axes and Clamp/Mirror controls. Device measurements
use the NVIDIA driver only. OpenGL Core keeps its previous sampler path.

References: [Unity MirrorOnce](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/TextureWrapMode.MirrorOnce.html),
[Vulkan sampler valid usage](https://docs.vulkan.org/refpages/latest/refpages/source/VkSamplerCreateInfo.html).

## Texture-owned depth comparisons (`native-depth-state.patch`)

The native creation opt-in keeps a comparison binding in Core while applying a disabled
comparison mode to the native sampler. NVIDIA OpenGL and Vulkan return stored depth through
that state in the Unity 6000.0.71f1 samplerstates controls. This is a measured driver behavior,
not a portable WebGPU contract. Core rejects the opt-in for other vendors or backends and
when the descriptor does not declare a comparison. Ordinary sampler creation is unchanged.

`wgpu/src/api/device.rs` exposes the opt-in; `wgpu/src/backend/wgpu_core.rs` passes it to
Core's sampler descriptor. `wgpu-core/src/device/resource.rs` validates the context and
selects the native mode. Core retains the declared binding type and the sampler's normal
ownership. Descriptor traces preserve the option. The renderer caches each sampler mode
and carries render-texture state through the release compatibility profile.

References: tests/projects/samplerstates `DepthState.*` and existing `Cmp*`/`Compute.*`
controls, captured twice on each device, NVIDIA only. OpenGL compute histories remain
unresolved and do not use this opt-in.

## Native external texture targets

`native-external-texture.patch` adds `wgpu-hal` GLES
`Device::texture_from_raw_with_target`, which accepts a checked native OpenGL target
separately from the texture shape. A plugin cube texture has target CUBE_MAP, while an
ordinary six-layer allocation can use ARRAY. The existing raw import delegates with its
usual inferred target. Both paths retain the same optional drop callback and ownership
rules. Unbound uses a callback that leaves plugin-owned storage alive.

References: tests/projects/nativegfx `externalOwnedGL.*`, recorded twice with the Unity
6000.0.71f1 GPU Editor on NVIDIA. Cube and volume sampling, copies and wrapper destruction
are covered alongside renderer-owned aliases and existing 2D imports.

## OpenGL mirror-once wrapping (`native-gl-mirror-clamp.patch`)

The GLES adapter caches support for OpenGL 4.4 mirror-clamp or the ARB/EXT extension.
Core's existing mirror-clamp query exposes that capability on GLES as well as Vulkan.
The existing per-axis opt-in then sets GL_MIRROR_CLAMP_TO_EDGE on native sampler objects;
ordinary address modes use the existing mapping. Core rejects unsupported opt-ins and the
renderer retains its existing Mirror approximation there. No shader or coordinate rewrite is needed.

Reference: Unity 6000.0.71f1 tests/projects/samplerstates `MirrorWrap.own.MirrorOnce.*`,
recorded twice on NVIDIA. Each volume axis samples beyond both edges, with distinct Clamp
and Mirror controls. The existing Vulkan mirror-clamp path is unchanged.


## Vulkan attachment capabilities (`native-vulkan-attachment-usage.patch`)

Owned, optimal 2D color and depth attachments request input-attachment and both
transfer usages when a Vulkan image-format query supports the full combination,
sample count, mip count, layer count and extent. Unsupported combinations keep
their original usages. Transient, foreign, linear, DRM-modifier and volume image
contracts are unchanged; swapchains keep exactly their configured usages.

`Texture::raw_usage()` reports the allocation's actual flags for owned images and
the declared minimum for imported images. The native plugin interface reads those
flags instead of reconstructing them from the narrower public texture usages.
Importing an existing image adds no capabilities.

Reference: Unity 6000.0.71f1 NVIDIA Vulkan, tests/projects/nativegfx
`plugin.device.*`, render-buffer, resolve and sRGB metadata controls. The
[Vulkan image creation rules](https://docs.vulkan.org/refpages/latest/refpages/source/VkImageCreateInfo.html)
require the usage combination and image dimensions/sample count to be supported.
These are backend allocation capabilities, not a promise of identical flags on
other drivers or releases.

## Metal texel loads outside the image (`native-metal-image-load.patch`)

With bounds checks on, the Metal backend now translates texel loads (`textureLoad`, HLSL
`Load`) with naga's `ReadZeroSkipWrite` policy instead of `Restrict`: a load outside the image
or its levels reads zero instead of the nearest edge texel. Buffer and index accesses keep
`Restrict`; unchecked modules stay unchecked. Loads past the levels, layers or samples read
zero too, by HLSL's contract; those cases are unmeasured on the macOS Editor.

Measured: Unity 6000.0.71f1 on the macOS Editor's Metal device (two identical batch-mode
captures, Apple M2 Pro) loads zero outside a 2x2 texture, tests/projects/nativegfx
`metal.jsonl` `loadoutside.pixels`; the OpenGL Core and Vulkan Editors (NVIDIA) load zero
outside a 1x1 texture in tests/projects/rtdepth `fmt.noDepth.depth.load`. The HLSL
[`Load`](https://learn.microsoft.com/en-us/windows/win32/direct3dhlsl/dx-graphics-hlsl-to-load)
contract is that out-of-range coordinates return zero.

## OpenGL window present waits for its copy (`gl-present-wait.patch`)

`wgpu-hal/src/gles/egl.rs` `Surface::present`: after copying the swap chain's image into the
window and before swapping and releasing the context, the presenting thread waits for the GPU
(`glFinish`). The renderer shares one context between Bevy's render thread, which presents,
and the game thread, which draws Unity's cameras and reads render textures back
(`Camera.Render`, `Texture2D.ReadPixels`), each making it current in turn.

Measured on the NVIDIA 580 driver only (OpenGL 4.5 through EGL, X11 window): without the wait,
tests/projects/lod read one to three of its 15,600 9x9 render-texture samples wrong in most
runs on a loaded machine (a quadrant with a corner at the target's centre held transparent
zeros or another image; not seen in 4 runs on the Vulkan device). The wrong samples came at a frame
boundary, while the render thread presented. In experiment builds, waiting for the game thread's
own submissions, resetting the context's state before each submission, and delaying object
deletion did not remove the wrong samples. Keeping the render thread's present apart from the
game thread's rendering removed them. So did waiting only here. Which driver operation
overlaps is not known (inferred, not measured). Other drivers are unmeasured.
Cost: the present's thread waits for the GPU once per presented frame, holding the context
while it waits, so the game thread's rendering does not overlap that wait. Wall times of
instrumented probe runs were 509 to 546 s with the wait (5 runs) and 434 to 545 s without it
(5 runs), at a load average of 40 to 50: the ranges overlap and no clear difference could be
measured under that load (the medians, 529 and 490 s, lean toward the wait being slower). The
cost on an idle machine is unmeasured.

## Groups after a layout's gap (`native-layout-gap-rebind.patch`)

A pipeline layout may leave a bind group out (`None`). When the pass switches from a pipeline
whose layout has a group at an index to one whose layout leaves it out, Core's binder now sets
the groups bound after that index again at the next draw, as it already did when a group's
layout changed or a left-out group came back. Before, it kept them, and redundant
`set_bind_group` calls are dropped while recording, so nothing set them again; but Vulkan keeps
descriptor sets bound only up to the first set whose layout differs, so the next draw read
undefined sets. Groups after the gap that are not bound stay unset, as before.

Measured: `crates/unbound-app/src/render/layout_gpu_tests.rs` draws a program whose layout has
group 2 and then, in the same pass with the same groups bound, one that leaves group 2 out. On
Linux (NVIDIA) the second draw read group 3 as zero on Vulkan without the patch and reads its
storage buffer with it; OpenGL read it either way, and Metal on the Mac (Apple M2 Pro) reads it
with the patch. The [Vulkan pipeline layout compatibility
rules](https://docs.vulkan.org/spec/latest/chapters/descriptorsets.html#descriptorsets-compatibility)
leave sets after the first incompatible one disturbed.

## Scoped OpenGL EGL context pinning (`gl-context-pin.patch`)

`wgpu-hal/src/gles/egl.rs` makes `AdapterContext.glow` a `parking_lot::ReentrantMutex` with a
nesting counter (`pin_depth`), adds `AdapterContext::pin() -> AdapterContextPin`, and exposes
`OwnedAdapterContext` via `wgpu_hal::gles::Device::owned_context()`. While pinned on the owning
thread, inner `AdapterContext::lock()` calls skip redundant `eglGetCurrentContext` and
`eglMakeCurrent` bind/unbind pairs; dropping the outermost pin restores any foreign EGL context
that was current before pinning (or unbinds to none) before releasing the mutex, including on
panic unwind.

`wgpu/src/api/queue.rs` makes `SUBMISSION` reentrant (`parking_lot::ReentrantMutex` when the
`parking_lot` feature is enabled, or `SubmissionLock` backed by `std::sync::{Mutex, Condvar}`
under `cfg(std)`), `wgpu-core/src/lock/{mod.rs,vanilla.rs}` adds `GL_PIN_GATE` (a `RawRwLock`
with per-thread reader/writer depth tracking and `Send`-safe `SnatchGuard::forget`/`force_unlock_read`
detach/release, enabled only when a `Backend::Gl` device is created in `Device::new` so Vulkan
and Metal pay only one relaxed atomic load), and `wgpu/src/api/device.rs` adds
`wgpu::Device::with_gles_context_pinned`. That helper acquires `SUBMISSION` -> `GL_PIN_GATE`
(exclusive) -> `OwnedAdapterContext::pin()` and releases in exact reverse order, keeping the lock
graph strictly acyclic (`SUBMISSION -> GL_PIN_GATE -> wgpu-core locks -> AdapterContext.glow`) so
concurrent resource creation, `write_buffer`/`write_texture`, `Surface::configure`, and
`Surface::present` on other threads cannot AB-BA deadlock. One exception: a guard detached by
`texture_as_hal`/`buffer_as_hal` keeps its shared hold on the gate while the thread's depth count
no longer shows it, so a thread holding one must not take another wgpu-core lock (or pin) while
another thread waits to pin; no Unbound path holds such a guard across another wgpu call. On
non-EGL backends it is a direct call with no overhead.

`crates/unbound-app/src/render/gl_backend_tests.rs`
(`gles_context_pinning_handles_nesting_foreign_context_unwind_and_concurrency`) verifies nested
pinning, readback parity, panic-unwind release, concurrent cross-thread submission, and foreign
EGL context restoration on a real desktop OpenGL device.

## Native 16-bit packed Metal render targets (`native-metal-packed-formats.patch`)

Apple Silicon Metal natively renders, blends, clears, filters, and mip-generates 16-bit packed
normalized targets (`MTLPixelFormatB5G6R5Unorm`, `MTLPixelFormatA1BGR5Unorm`, and
`MTLPixelFormatABGR4Unorm`), while WebGPU's `wgpu::TextureFormat` has no packed 16-bit variants.

`wgpu-hal` adds `MetalPackedFormat` (`None`, `B5g6r5Unorm`, `A1bgr5Unorm`, `Abgr4Unorm`),
stores an optional `packed_format: Option<MTLPixelFormat>` on `hal::metal::Texture` (preserved by
`create_texture_view` when the view keeps the texture's logical format), exposes
`PrivateTextureFormatCapabilities.format_b5` via `hal::metal::Device::supports_packed_16bit_formats`,
and adds `hal::metal::Device::create_packed_texture` and `create_packed_render_pipeline`.
`wgpu-core` and `wgpu` expose opt-in `Device::supports_metal_packed_formats`,
`Device::create_texture_metal_packed` (requiring logical format `TextureFormat::Rg8Unorm`, whose
2-byte block copy size matches 16-bit packed texels), and
`Device::create_render_pipeline_metal_packed`, and carry `metal_packed` through `Texture`,
`RenderPassContext`, MSAA resolve validation, and `copy_texture_to_texture` validation so ordinary
`Rg8Unorm` and packed targets/pipelines cannot be mismatched. Ordinary textures, views, pipelines,
and all non-Metal backends remain unchanged.

Measured on macOS arm64 Metal against Unity 6000.0.71f1 (`tests/projects/samplerstates` `Packed.*`
and `tests/projects/textureformats` Metal profiles).

## Native sampled texture view channel swizzle (`native-texture-swizzle.patch`)

Unity `TextureFormat.Alpha8` textures store one 8-bit channel per texel on the GPU (`GL_R8`,
`VK_FORMAT_R8_UNORM`, `MTLPixelFormatR8Unorm`) and sample as `(0, 0, 0, a)` via hardware view
swizzle rather than expanding to 4-byte `RGBA8`.

`wgpu-hal` adds `TextureViewSwizzle` (`Identity`, `AlphaFromRed`) to `hal::TextureViewDescriptor`:
- Vulkan sets `VkImageViewCreateInfo.components = { ZERO, ZERO, ZERO, R }`.
- OpenGL 4.3+ (`gles` with `glTextureView`) creates a distinct `glTextureView` and sets
  `GL_TEXTURE_SWIZZLE_R/G/B/A` to `(ZERO, ZERO, ZERO, RED)` (rejecting non-identity swizzles when
  `glTextureView` is unavailable).
- Metal enables `MTLTextureUsage::PixelFormatView` on sampled non-attachment/non-storage `R8Unorm`
  textures and creates the view with `newTextureViewWithPixelFormat:textureType:levels:slices:swizzle:`
  using `{ Zero, Zero, Zero, Red }`.
- DX12 applies `(0, 0, 0, R)` to `D3D12_SHADER_RESOURCE_VIEW_DESC.Shader4ComponentMapping`.

`wgpu-core` and `wgpu` expose opt-in `Device::supports_texture_view_swizzle` and
`Texture::create_view_swizzled`, validating that non-identity swizzles only target sampled-only
`R8Unorm` textures and views (without `RENDER_ATTACHMENT` or `STORAGE_BINDING`) on supported backends. Ordinary
`Texture::create_view` calls remain unchanged.

Measured on Linux OpenGL Core and Vulkan against Unity 6000.0.71f1 (`tests/projects/alpha8storage`).

## Native Metal anisotropic nearest-mip filtering (`native-metal-anisotropic-nearest-mip.patch`)

Metal's `MTLSamplerDescriptor` natively combines `MTLSamplerMipFilter::Nearest` with
`maxAnisotropy > 1` (already mapped in `wgpu-hal/src/metal/device.rs`), even though Metal has no
sampler LOD bias (`native_sampler_lod_bias_limit()` remains `None`).

`wgpu-core` and `wgpu` expose `Device::native_sampler_anisotropic_nearest_mip()` (true on devices
reporting `native_sampler_lod_bias_limit()` and on Metal) and permit `native_mip_filter` when it is
true while keeping nonzero `lod_bias` validation bound to `native_sampler_lod_bias_limit()` and
leaving ordinary WebGPU `Device::create_sampler` validation unchanged. Measured on macOS arm64
Metal against Unity 6000.0.71f1 (`tests/projects/terraininstanced` under forced anisotropy).

## Native geometry/tessellation pipelines and OpenGL conservative rasterization (`native-geom-tess-conservative.patch`)

WebGPU has no geometry or tessellation shader stages and wgpu's OpenGL backend does not expose
`Features::CONSERVATIVE_RASTERIZATION`.

- `wgpu-hal` adds `NativeSpirvStage` and `NativeGraphicsStages` (VS + optional HS/DS/GS + optional
  FS, `patch_control_points`, and OpenGL combined texture/sampler slot pairs).
- `wgpu-hal::gles`:
  - `Adapter::expose` queries `GL_NV_conservative_raster` / `GL_INTEL_conservative_rasterization`
    to expose `Features::CONSERVATIVE_RASTERIZATION`, and resolves `glShaderBinary`,
    `glSpecializeShader` (`GL_ARB_gl_spirv`), and `glPatchParameteri` on desktop OpenGL 4.5 core.
  - `CommandEncoder` / `Queue` track `GL_CONSERVATIVE_RASTERIZATION_NV` /
    `GL_CONSERVATIVE_RASTERIZATION_INTEL` per pipeline (`Command::SetPrimitive`) and emit
    `Command::SetPatchVertices` (`glPatchParameteri(GL_PATCH_VERTICES, n)`) + `GL_PATCHES` draw
    mode for tessellation pipelines.
  - `Device::supports_geometry_shaders`, `supports_tessellation_shaders`, and
    `create_native_stages_render_pipeline` load pre-compiled OpenGL 4.5 SPIR-V stages with flat
    OpenGL binding slot remapping and clean program teardown (`PipelineInner::cached = false`).
- `wgpu-hal::vulkan`:
  - `Adapter` requests `geometry_shader` and `tessellation_shader` core physical-device features
    when supported and records them in `PrivateCapabilities`.
  - `Device::create_bind_group_layout` includes `GEOMETRY | TESSELLATION_CONTROL |
    TESSELLATION_EVALUATION` stage visibility on graphics descriptor bindings when enabled.
  - `Device::supports_geometry_shaders`, `supports_tessellation_shaders`, and
    `create_native_stages_render_pipeline` create Vulkan graphics pipelines directly from
    pre-compiled Vulkan SPIR-V stages with `layout.binding_map` descriptor remapping,
    `VkPipelineTessellationStateCreateInfo` / `VK_PRIMITIVE_TOPOLOGY_PATCH_LIST`, and
    `VK_EXT_conservative_rasterization`.
- `wgpu-core` and `wgpu` expose `Device::supports_native_geometry_shaders`,
  `Device::supports_native_tessellation_shaders`, and
  `Device::create_render_pipeline_native_stages` (returning `None` on backends that do not
  implement it, such as Metal). Ordinary WebGPU pipelines and non-desktop backends are unchanged.

Verified on Linux NVIDIA OpenGL Core and Vulkan (`tests/projects/geomtess`,
`crates/unbound-app/src/render/gl_backend_tests.rs`, and
`crates/unbound-app/src/render/layout_gpu_tests.rs`).

## Native Metal PSO binary archive and shader library cache (`native-metal-pso-binary-archive.patch`)

On macOS Metal, `wgpu-hal` previously recompiled identical MSL source strings on every pipeline
state variation and created every `MTLRenderPipelineState` and `MTLComputePipelineState` without
a persistent `MTLBinaryArchive`.

- `wgpu-hal/Cargo.toml`: enables `MTLBinaryArchive` on `objc2-metal` and `NSArray`/`NSURL` on
  `objc2-foundation` under `target_vendor = "apple"` only (no lockfile or non-Apple changes).
- `wgpu-hal/src/metal/pipeline_cache.rs` + `mod.rs` / `adapter.rs` / `device.rs`:
  - Adds a bounded in-memory `MTLLibrary` deduplication cache keyed by `(msl_version,
    preserve_invariance, source)` in `Device::load_shader`, avoiding redundant
    `newLibraryWithSource:options:error:` calls when multiple pipeline states share one MSL stage.
  - Adds a persistent sharded `MTLBinaryArchive` store (`configure_binary_archive`,
    `flush_binary_archive`, `pipeline_cache_stats`, `msl_language_version_raw`,
    `os_version_string`) on `wgpu_hal::metal::Device`.
  - Existing `.binarchive` shards load as immutable read-only `MTLBinaryArchive` handles (corrupt
    or incompatible shards are logged and removed cleanly); lookups check read-only shards lock-free
    with `MTLPipelineOption::FailOnBinaryArchiveMiss` before falling back to compilation.
  - Misses record into a fresh session write archive (`url = None`), which is swapped out under a
    brief lock and serialized atomically (sibling `.tmp` + `rename`) to a new shard file outside
    any pipeline lock on a debounced background thread and on clean shutdown (`Presenter::drop` /
    `MetalPipelineCache::drop`), avoiding frame stalls and `MTLBinaryArchive` re-serialization loss.

Verified on macOS arm64 Metal (`crates/unbound-app/src/render/metal_pso_cache.rs` unit tests and
macOS Metal rendering probes).

## Pre-pass elision, Metal CB/compute coalescing, and bind-group/init tracking (`native-metal-prepass-cb-coalesce.patch`)

Reduces command-buffer and per-draw encoding overhead in `wgpu-core` and `wgpu-hal::metal` without
altering public WebGPU APIs or cross-backend barrier/zero-init semantics.

- **Empty pre-pass and transition CB elision (`wgpu-core/src/command/{compute.rs,render.rs,memory_init.rs,query.rs}`, `indirect_validation/draw.rs`, `device/queue.rs`):**
  - Skips opening `(wgpu internal) Pre Pass`, `(wgpu internal) Transit`, and `(wgpu internal) Present`
    HAL command buffers when there are no discard fixups, no query resets, no indirect-validation
    batches, and no buffer/texture barriers (and on Metal where HAL barriers and query resets are
    no-ops).
  - Still validates query-set liveness (`QueryResetMap::validate_not_destroyed`) and updates
    tracker states identically.
- **Metal command-buffer coalescing (`wgpu-core/src/command/{mod.rs,compute.rs,render.rs}`):**
  - On `wgt::Backend::Metal`, keeps a single HAL `CommandEncoder` (`MTLCommandBuffer`) open across
    sequential compute passes, render passes, and copies whenever `*debug_scope_depth == 0`, no
    attachment or bound texture overlaps `texture_memory_actions.discards` (including multi-slice
    3D attachments with `StoreOp::Discard`), and (for render passes) no
    `DrawIndirect`/`MultiDrawIndirectCount`/`ExecuteBundle` is present when
    `device.indirect_validation.is_some()`.
  - Reuses one `intermediate_trackers` across compute passes in `CommandEncoder::encode_commands`
    with sparse `clear_preserving_size` (`track/{metadata.rs,buffer.rs,texture.rs,mod.rs,stateless.rs}`)
    and avoids barrier `Vec` allocations on Metal (`clear_pending_transitions`).
- **Metal serial compute-encoder coalescing and split-borrow bind-group updates (`wgpu-hal/src/metal/{mod.rs,command.rs}`):**
  - Lazily keeps an open `MTLDispatchTypeSerial` `MTLComputeCommandEncoder` across consecutive
    timestamp-free buffer-only compute passes; emits `memoryBarrierWithScope(MTLBarrierScope::Buffers)`
    when a reused compute encoder binds indirect `resources_to_use`, immediately ends the compute
    encoder on pass exit whenever textures (`group.counters.cs.textures > 0`), bindless
    `resources_to_use`, or timestamps were touched, and skips allocating `MTLComputePassDescriptor`
    when no timestamps are requested.
  - Uses split borrows (`update_bind_group_state_split`) to avoid cloning retained encoder handles
    and skips stages with zero bindings in the group.
- **Per-group bind-group dirty mask (`wgpu-core/src/command/{bind.rs,pass.rs,bundle.rs}`):**
  - Replaces `BoundBindGroupLayouts::rebind_start` with a per-slot `dirty_mask: u32`. Assigning a
    bind group marks only its slot dirty (and skips identical `(bind_group, dynamic_offsets)`
    rebinds), while layout expectation changes (including gaps from `native-layout-gap-rebind.patch`)
    and `immediate_size` changes still call `mark_dirty_from(idx)` so Vulkan descriptor-set
    compatibility rules are preserved.
- **Lock-free memory-initialization fast path (`wgpu-core/src/resource.rs`, `init_tracker/{mod.rs,texture.rs}`, `command/memory_init.rs`, `device/{mod.rs,queue.rs,resource.rs}`):**
  - Mirrors `initialization_status` completeness in an `AtomicBool` (`fully_initialized`) on `Buffer`
    and `Texture`, updated strictly while holding `initialization_status.write()` (and cleared to
    `false` before `Texture::mark_uninitialized()` discards surfaces).
  - `CommandBufferTextureMemoryActions::register_init_action_into` short-circuits `RwLock::read()`
    and mip iteration when `is_fully_initialized()` and skips `discards.retain` when `discards` is
    empty.

Verified by `wgpu-core` unit tests, `crates/unbound-app/src/render/metal_cb_tests.rs`,
`crates/unbound-app/src/render/layout_gpu_tests.rs`, and macOS Metal parity probes.

## Metal unsynchronized present pacing and per-thread signal isolation (`native-metal-present-pacing.patch`)

Prevents unsynchronized (`PresentMode::Immediate` / `QualitySettings.vSyncCount = 0`) macOS Metal
presentation from blocking the main thread in `CAMetalLayer.nextDrawable` when the compositor
recycles drawables at the display refresh rate, without altering synchronized (`Fifo`) presentation.

- **Compositor presentation completion tracking (`wgpu-hal/src/metal/{mod.rs,surface.rs}`):**
  - Adds a per-configuration monotonic sequence pair (`presented`, `completed` `AtomicU64`) on
    `metal::Surface`, exposed via `Surface::unpresented_drawables(&self) -> u32` and reset on
    `configure` / `unconfigure` so stale callbacks from a previous configuration never affect the
    new one.
  - Registers `MTLDrawable::addPresentedHandler` (macOS 10.15.4+) in `Queue::present` before
    presenting each drawable, allocating sequence `seq` on submit and advancing
    `completed.fetch_max(seq)` once CoreAnimation presents or drops the drawable so any lost
    callback self-heals on the next completed present and late arrivals are harmless no-ops.
- **`allowsNextDrawableTimeout` for `PresentMode::Immediate` (`wgpu-hal/src/metal/surface.rs`):**
  - Sets `render_layer.setAllowsNextDrawableTimeout(!display_sync)` so `Fifo` preserves upstream
    `false` while `Immediate` cannot hang indefinitely if WindowServer stops recycling drawables.
- **Per-thread staged signal event isolation (`wgpu-hal/src/metal/mod.rs`):**
  - Tags `QueueShared::pending_signals` entries with `std::thread::ThreadId` and drains only the
    calling thread's staged signals during `Queue::submit`, so main-thread surface presentation blits
    cannot steal a render thread's staged completion signal.

Verified by `crates/unbound-app/src/render/mod.rs` unit and Metal `CAMetalLayer` GPU tests and
macOS Metal parity probes.

## Metal HAL state caching, concurrent compute encoders, and dynamic-offset fast path (`native-metal-perf.patch`)

Reduces Metal render-thread encoding overhead and enables concurrent execution of independent small
compute dispatches on Apple Silicon GPUs without changing observable WebGPU or Unity semantics.

- **Metal HAL render & compute encoder state caching (`wgpu-hal/src/metal/{mod.rs,command.rs}`):**
  - Caches active per-stage Metal buffer `(ptr, offset)`, texture, sampler, and `_buffer_sizes`
    bindings as well as render/compute pipeline state (`MTLRenderPipelineState`, winding, cull,
    fill, depth-clip, depth-stencil, depth-bias, vertex buffer sizes) on `CommandState` (reset on
    encoder begin/discard/leave).
  - Uses `setVertexBufferOffset_atIndex`, `setFragmentBufferOffset_atIndex`, and
    `setBufferOffset_atIndex` when only the offset of an already-bound `MTLBuffer` changes, skips
    identical state/resource binds, skips empty Task/Mesh stage loops in `set_bind_group`, and
    avoids mutating `storage_buffer_length_map` or re-uploading `_buffer_sizes` when sizes are
    unchanged.
- **Concurrent Metal compute encoders with per-resource buffer barriers (`wgpu-hal/src/metal/{mod.rs,device.rs,command.rs}`):**
  - Tracks per-binding `writable` storage flags in `BufferLikeResource::Buffer` and opens
    timestamp-free Metal compute encoders with `MTLDispatchType::Concurrent`.
  - Tracks buffers read and written by dispatches since their last barrier in the open concurrent
    encoder and emits `memoryBarrierWithResources_count` only for buffers with RAW, WAW, or WAR
    hazards (and `memoryBarrierWithScope(MTLBarrierScope::Buffers)` before an indirect dispatch
    reading a written indirect buffer, or `Buffers | Textures` before texture/indirect-resource
    compute passes).
- **Same-group dynamic-offset fast path (`wgpu-core/src/command/{bind.rs,pass.rs}`):**
  - When `PassState::set_bind_group` rebinds the identical `BindGroup` already assigned to a slot
    with updated dynamic offsets, skips redundant tracker insertion, device check, `UsageScope`
    merging, and per-resource memory-init action re-scanning (`Binder::init_checked_mask`), while
    still validating and updating dynamic offsets.
- **Native Metal hardware `[[stage_in]]` vertex fetch (`wgpu-hal/src/metal/{device.rs,command.rs}`):**
  - Disables Naga's software byte-level `vertex_pulling_transform` whenever all pipeline vertex
    buffer layouts satisfy Metal's 4-byte stride/offset alignment rules, letting Apple Silicon's
    hardware vertex fetch unit consume the already-populated `MTLVertexDescriptor` directly and
    skipping per-draw vertex-buffer `_buffer_sizes` uploads in `set_vertex_buffer`. Unaligned
    layouts fall back automatically to software vertex pulling.

Verified by `crates/unbound-app/src/render/metal_cb_tests.rs` (including concurrent RAW/WAW/WAR,
indirect dispatch, dynamic-offset render, and `stage_in`/unaligned vertex fetch tests), `wgpu-core`
tests, and macOS Metal parity probes.

## Vulkan single-CB coalescing and wgpu-core draw-pass fast path (`native-vulkan-cb-coalesce.patch`)

Eliminates per-pass Vulkan command-buffer splitting and redundant per-draw validation work in
`wgpu-core` without altering WebGPU validation or cross-backend barrier semantics.

- **Vulkan render-pass pre-scan and single-CB coalescing (`wgpu-core/src/command/render.rs`):**
  - On `wgt::Backend::Vulkan`, when `*debug_scope_depth == 0`, `occlusion_query_set` is `None`,
    and no attachment/bound texture overlaps `texture_memory_actions.discards`, pre-scans
    `base.commands` (`try_prescan_vulkan_render_pass`) to populate the pass `UsageScope` before
    opening the render pass. Any indirect-validation, bundle, in-pass query, or precondition
    failure falls back cleanly to the uncoalesced path so all error reporting remains identical.
  - Merges attachment usages, resets `timestamp_writes` queries, and emits pipeline barriers
    directly into the already-open `VkCommandBuffer` inside `RenderPassInfo::start`, skips
    redundant scope merges during the pass command loop and `RenderPassInfo::finish`, and keeps
    the command buffer open across passes.
- **Vulkan compute-pass direct-tracker single-CB coalescing (`wgpu-core/src/command/compute.rs`):**
  - On `wgt::Backend::Vulkan` when `*debug_scope_depth == 0` and no discard overlaps exist,
    encodes compute passes into the already-open `VkCommandBuffer` and transitions resources
    directly against `parent_state.tracker` in `flush_bindings`, `transition_resources`, and
    `dispatch_workgroups_indirect` instead of closing and inserting a `(wgpu internal) Pre Pass`
    command buffer per dispatch pass.
- **Per-draw `wgpu-core` hot-path cleanup (`wgpu-core/src/binding_model.rs`, `command/{mod.rs,pass.rs,render.rs}`):**
  - Removes `temp_offsets` vector copy in `pass::set_bind_group`, reading `&dynamic_offsets[..]`
    directly.
  - Adds `BindGroup::raw_unchecked` for bind groups already validated via `try_raw` under the same
    `SnatchGuard` (`init_checked_mask`).
  - Tracks dirty vertex slots via `VertexState::dirty_mask` and computes `VertexLimits` lazily
    before draws (`limits_dirty`).
  - Caches validated draw-family readiness (`State::ready_mask`), invalidated on pipeline,
    non-same-group bind-group, vertex, index, blend-constant, immediate, or bundle changes while
    remaining valid across same-group dynamic-offset updates.
  - Skips empty `transition_buffers` / `transition_textures` HAL calls in `drain_barriers`.

Verified by `wgpu-core` unit tests and Linux Vulkan/OpenGL rendering probes.

## Persistent Vulkan framebuffer cache and per-draw validation fast paths (`native-vulkan-fb-and-validation-opt.patch`)

- **Persistent `VkFramebuffer` cache (`wgpu-hal/src/vulkan/{mod.rs,adapter.rs,command.rs,device.rs}`):**
  - Moves non-3D-slice framebuffer caching from `CommandEncoder` (which destroyed all framebuffers
    on every encoder retirement) to `DeviceShared::framebuffers`, paired with a reverse index keyed
    by `ResourceIdentity<vk::ImageView>` so `destroy_texture_view` evicts and destroys every
    framebuffer referencing a destroyed view and `DeviceShared::drop` destroys remaining entries.
  - 3D-slice temporary views continue using the encoder-local `framebuffers` cache.
- **O(touched) `ResourceMetadata` and `trailing_zeros` bitvec iteration (`wgpu-core/src/track/metadata.rs`):**
  - Tracks inserted indices in `ResourceMetadata::touched` for O(touched) clearing and iteration
    when no elements were removed, and falls back to `trailing_zeros()` + `word &= word - 1`
    word-level bit scanning when `remove()` was used.
- **Per-draw validation fast paths (`wgpu-core/src/{binding_model.rs,command/render.rs}`):**
  - Uses a power-of-two bitmask check in `BindGroup::validate_dynamic_bindings` instead of integer
    division.
  - Splits `VertexState` limit dirtiness into vertex vs instance limits so `draw_indexed` skips
    per-vertex-stream division calculations when no `VertexStepMode::Instance` streams are used.
  - Tracks `VertexState::occupied_mask` and preserves `State::ready_mask` across vertex/index
    buffer switches whose occupied slot mask and index format are unchanged.
- **Per-encoder `UsageScope` & `Binder` reuse and inline dynamic offsets (`wgpu-core/src/{track/mod.rs,command/{bind.rs,mod.rs,render.rs,compute.rs}}`):**
  - Reuses one pooled `UsageScope` (via `clear_and_sync_size`) and one `Binder` across all render
    and compute passes in `CommandEncoder::encode_commands`, eliminating per-pass pool lock churn
    and `Binder` allocations.
  - Stores up to 8 dynamic offsets inline in `EntryPayload::dynamic_offsets` (`SmallDynamicOffsets`)
    with `Vec` overflow for larger counts, avoiding heap allocations on bind-group updates.
  - Skips vertex/instance limit computation in `multi_draw_indirect` when indirect validation is
    inactive, caches `last_indirect` in `try_prescan_vulkan_render_pass`, avoids redundant
    `same_device`/`check_usage`/`merge_single` checks on prescanned Vulkan indirect/vertex/index
    commands, and uses the atomic `Buffer::create_init_action` fast path for indirect buffers.

## Disk-persisted Metal shader library cache (`native-metal-lib-disk-cache.patch`)

On macOS Metal, `MTLBinaryArchive` caches compiled PSOs across launches, but `Device::load_shader`
previously kept compiled `MTLLibrary` objects only in memory, forcing synchronous MSL-to-AIR
recompilation on every warm process launch before PSO lookups could even run.

- `wgpu-hal/src/metal/pipeline_cache.rs`:
  - Adds a versioned, content-hashed disk store (`msl-lib-v1/*.mlib`) nested inside the device's
    existing isolated `MTLBinaryArchive` cache directory, keyed by `(format_version,
    compiler_version, msl_version, preserve_invariance, source)` with an authenticated 48-byte
    header (magic, version, MSL version, invariance flag, 128-bit digest, payload length, and
    FNV-1a checksum).
  - On macOS when the offline `metal` toolchain is available (and `UNBOUND_METAL_LIB_CACHE` is not
    disabled), cold misses compile MSL via `metal` to AIR `.metallib`, load via
    `newLibraryWithData` (`new_library_from_metallib_bytes`) so the AIR identity matches warm
    reloads for `MTLBinaryArchive` PSO hits, and persist atomically (`.tmp` + `rename`) with bounded
    file/byte pruning and clean fallback to `newLibraryWithSource:options:error:` on any compiler
    absence, I/O error, version mismatch, or corruption.
  - Exposes `library_disk_hits` on `MetalPipelineCacheStats` and adds unit tests covering key
    isolation, container corruption/version rejection, and macOS round-trip disk hits.

## Opt-in offline Metal library cache and bounded dirty-flush age (`native-metal-pso-flush-and-lib-optin.patch`)

Spawning the offline `metal` + `air-lld` CLI synchronously on every cold shader stage adds
~100-400 ms per stage (~35-45 s on large scenes) compared to ~1.3 ms per stage via macOS's
in-process `MTLDevice::newLibraryWithSource:options:error:` (~0.5 ms warm) paired with
`MTLBinaryArchive` PSO hits. In addition, the background `MTLBinaryArchive` flusher only flushed
after 5 s of total quiet, starving during continuous shader compilation bursts.

- `wgpu-hal/src/metal/pipeline_cache.rs` + `device.rs`:
  - Makes the offline `metal` CLI `.mlib` disk cache opt-in (`UNBOUND_METAL_LIB_CACHE=1`/`true`,
    default `false`) and exposes `Device::is_disk_library_cache_enabled()` so callers isolate
    cache directories between in-process and offline-compiled AIR identities.
  - Adds `MAX_FLUSH_AGE` (20 s) and `first_dirty` tracking to `FlushSignal` (`next_flush_wait`)
    so continuous shader compilation bursts persist incremental `.binarchive` shards instead of
    deferring indefinitely.
  - Updates `disk_library_cache_roundtrip_and_corrupt_fallback` to pass explicit opt-in and adds
    unit tests for env parsing and max-dirty-age flush scheduling.

## GLES multisample texture FBO completeness probe (`gles-msaa-texture-fbo-probe.patch`)

Some OpenGL ES 3.0+ drivers (including virtualized/translated GLES drivers) advertise
`GL_MAX_COLOR_TEXTURE_SAMPLES` / `GL_MAX_DEPTH_TEXTURE_SAMPLES` >= 4 while failing
`glCheckFramebufferStatus` or returning `GL_INVALID_FRAMEBUFFER_OPERATION` (`0x506`) /
`GL_FRAMEBUFFER_INCOMPLETE_MULTISAMPLE` (`0x8D56`) when attaching `GL_TEXTURE_2D_MULTISAMPLE`
color and depth/stencil textures (or mixed RBO/texture attachments) and issuing a draw call.

- `wgpu-hal/src/gles/mod.rs`, `wgpu-hal/src/gles/adapter.rs`:
  - Probes real `GL_TEXTURE_2D_MULTISAMPLE` FBO completeness (including color-only, paired
    `DEPTH24_STENCIL8` / `DEPTH32F_STENCIL8` / `DEPTH_COMPONENT32F`, `SRGB8_ALPHA8`, mixed
    renderbuffer+texture, and a 0-vertex `glDrawArrays` error check) for sample counts 2, 4, 8, 16
    and stores the verified bitmask in `AdapterShared::multisample_texture_mask`.
  - Intersects `texture_format_capabilities` `MULTISAMPLE_X*` flags with
    `multisample_texture_mask` so `wgpu` and `SystemInfo.GetRenderTextureSupportedMSAASampleCount`
    only report MSAA sample counts the active GLES driver can actually render into.




