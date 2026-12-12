# Unbound architecture

Unbound runs a Unity project from its sources — scenes, prefabs, `.meta` files, assets and C# —
without the Unity Editor and without building a player. It is an iteration tool: start the game,
edit code or content, see the change in the running game. Everything it writes into a project is in
Unity's own formats; everything else is its private cache.

## Goals

1. **API compatibility.** Game code and precompiled plugins compiled for Unity run unchanged.
2. **Per-release behaviour.** Where Unity releases differ (APIs, defines, serialization, behaviour),
   the selected *compatibility profile* decides; a project's `ProjectVersion.txt` selects the profile.
3. **Fast iteration.** Warm incremental compilation, in-process hot reload, and a content-addressed
   cache so a second start does almost no work.
4. **No Editor.** Unity's files (reference assemblies, class libraries, built-in resources and
   packages, the platform modules' editor assemblies) are read, never executed, and no
   installation is needed: they come from an installed Editor of the project's own release, else of
   the profile's release, when there is one, else from that release's published downloads (the Linux Editor archive, which unpacks
   anywhere, and the Android and iOS modules), streamed once into the global cache
   (`<cache>/editors/`). `winit` supplies windowing and input, `wgpu` supplies GPU rendering, and
   audio runs in Unbound's own native mixer.

## Process model

One process, `unbound run`:

```
 Rust (main thread)                                 CoreCLR (hosted via hostfxr)
 ───────────────────                                ──────────────────────────────
 unbound CLI ── project scan, packages, graph        Unbound.Compiler (own ALC, Roslyn, warm)
          ── asset import + cache                   UnityEngine.CoreModule (our implementation)
          ── file watcher                           game assemblies (game ALC, reloadable)
 winit/wgpu ── window/input/render/audio ⇄ interop ⇄ PlayerLoop, scene graph, serialization
```

* **Rust owns the platform**: the `winit` + `wgpu` app (window, input, render), native audio mixer,
  asset decoding (textures,
  meshes, audio), Unity YAML parsing, the project model (GUIDs, packages, assembly graph), the cache
  and file watching.
* **C# owns the Unity object model**: `Object`, `GameObject`, `Transform`, components, the
  PlayerLoop and its lifecycle messages, Unity serialization of `MonoBehaviour`/`ScriptableObject`
  fields, `Resources`, `SceneManager`, coroutines. Keeping these in C# makes Unity's managed
  semantics (fake null, destroy timing, message order, serialization rules) straightforward to
  reproduce exactly, with no interop on hot paths such as `transform.position`.
* **Native-backed components** (renderers, camera, light, physics bodies, audio sources, canvas
  renderers, ...) are C# objects holding their serialized state; they register a handle with the
  Rust side and push changes once per frame through batched interop buffers. Rust executes them
  directly through its own renderer, physics, and audio backends.

Unbound runs on Linux and macOS. Where the Editor of the OS decides something (the
`Application.platform`, data and cache paths, where PlayerPrefs live — an XML file on Linux, the
`unity.<company>.<product>` preferences domain on macOS — which native plugins load: `.so` on
Linux, `.bundle`/`.dylib` on macOS), Unbound answers as that OS's Editor. The installation layout
differs too: `Editor/Data` on Linux, `Unity.app/Contents` on macOS with the platform modules beside
`Unity.app`.

## Compiling game code

Modelled on what the Unity Editor itself records in `Library/Bee/*-inputdata.json`:

* **Assembly graph** (`unbound-project::assemblies`): `.asmdef`/`.asmref`, the predefined
  `Assembly-CSharp[-firstpass][-Editor]` assemblies, `Editor` folders, `defineConstraints`,
  `versionDefines`, include/exclude platforms, `autoReferenced`, `overrideReferences`,
  `noEngineReferences`, precompiled plugin DLLs and their `.meta` platform settings.
* **Defines** come from the compatibility profile (per-release tables captured from real Editor
  compiles) plus the project's scripting define symbols for the active build target.
* **References**: game code is compiled against the *real* Unity reference assemblies of the
  selected release (`Editor/Data/Managed/UnityEngine/*.dll`, `UnityReferenceAssemblies/unity-4.8-api`),
  exactly as Unity compiles it. So the code compiles under the same API surface as in Unity, and
  every API gap of Unbound shows up at runtime as a precise, logged missing member instead of a
  compile error that would block the whole project.
* **Compiler**: Roslyn as a library, in-process (`Unbound.Compiler`), kept warm. Each assembly keeps
  its parsed syntax trees and its `Compilation`; an edit re-parses the changed file and re-emits that
  assembly. Dependents are re-emitted only when the public surface changed. Independent assemblies
  compile in parallel.
* **Cache**: each emitted assembly is keyed by a hash of its sources, defines, options and the
  hashes of its references; a fresh process reuses unchanged outputs without compiling.

## Running game code

* Game code runs on CoreCLR. Assemblies built against Unity's .NET Framework 4.8 reference profile
  bind through the runtime's own `mscorlib`/`System`/`netstandard` facades.
* `UnityEngine.CoreModule` is Unbound's implementation of the engine API (one assembly). For every
  other Unity module (`UnityEngine.PhysicsModule`, ..., and the monolithic `UnityEngine.dll` that old
  plugins reference) a **facade** is generated from that release's reference assembly: a forwarder of
  each type to our implementation (`Unbound.ApiTools.FacadeGenerator`, `unbound facades`). Facades
  depend on the release alone and are cached per release in `<cache>/facades/<unity-version>/`.
* Members our implementation lacks: compatibility stubs are generated automatically at build time per
  release from the reference assemblies (the full API surface), logging their first use; real
  implementations replace them over time. Building `managed/UnityEngine` runs `Unbound.StubGen`
  (also invoked by `unbound gen-stubs -p <project>`), which fingerprints the Unity reference
  assemblies, `Unbound.ApiTools`, and hand-written `managed/UnityEngine` sources. On a cache miss, it
  builds `managed/UnityEngine` without stubs (`-p:UnboundNoStubs=true`), compares it with the
  release's modules (`Unbound.ApiTools.StubGenerator`), and writes
  `target/managed-build/generated-stubs/<family>/<Module>.g.cs`: new types in full, `partial`
  parts adding the missing members to hand-written types (which must therefore be `partial`).
  Generated code is marked `[Unbound.Stub]`; bodies call `Unbound.Runtime.Stubs.NotImplemented`
  and return defaults. Implementing a member by hand invalidates the stamp and drops its stub on the
  next build.
  `unbound gen-stubs`, `unbound api-check`, `unbound api-defaults`, and release builds read the
  release's **API reference**, the same files on every machine: the release's Linux Editor with the
  Android and iOS modules (`PlaybackEngines/AndroidPlayer`, `LinuxStandaloneSupport`, `iOSSupport`;
  other installed players are left out). On Linux that is the Hub installation when it has those
  modules; otherwise (macOS, CI, or a missing module) the files are downloaded once into
  `<cache>/editors/` (for CI or fresh machines without Unity Hub, `fetch-unity-reference` populates
  this cache when `UNBOUND_ACCEPT_UNITY_DOWNLOAD=1` is set). Local builds fall back to any matching
  Hub installation (such as macOS `Unity.app`) or `UNBOUND_UNITY` when `UNBOUND_REQUIRE_API_REFERENCE`
  is not set. `Unbound.Assembly.g.cs` lists every Unity assembly read with its module version id, so
  output generated from other files shows as a change of that list.
  `unbound api-check -p <project>` fails on unaccepted differences in hand-written declarations:
  signatures, type placement, enum values, accessibility, layout, base types/interfaces, generic
  constraints, modifiers, accessors/events, custom attributes at every metadata target, constants
  and optional/ref/in/out/params parameters. The shared attribute exclusion policy and exact,
  reasoned release exceptions are documented in [API_DECLARATIONS.md](API_DECLARATIONS.md).
  The same check validates explicit attribute inheritance lookups against the release metadata;
  measured Editor discovery policies have separate exact exceptions. Raw category counts remain
  visible even when exceptions are accepted. New API declarations come from the release through
  the stub generator, and their default state comes from the release's Editor.
  The managed landing step runs this check after `gen-stubs`, reusing the no-stubs build, and runs
  the API tooling tests. A cold command can exceed 30 seconds; the incremental check takes roughly
  20 seconds on the validation machine.
  `unbound api-defaults -p <project>` inventories matching hand-written types and compares simple
  managed constructor literal stores without executing reference assemblies. The
  [defaultstate probe](../tests/projects/defaultstate/README.md) records creation-time public
  fields/properties in two independent GPU Editor runs and replays the same inventory in Unbound.
  Its suite recipe rejects new differences and stale migration entries while printing every
  queued discrepancy, missing/extra row and undecided coverage count. Variable and context-limited
  observations remain explicit gaps; a clean migration gate does not assert universal parity.
  `unbound api-gaps` lists the types and members a project's assemblies (and the plugins they
  reference) use that the implementation lacks or only stubs, by call sites, with a coverage line.
* **Hot reload**: game assemblies are loaded with modifiable-assembly support and edits are applied
  as metadata/IL deltas (`MetadataUpdater.ApplyUpdate`, the runtime's Edit-and-Continue), produced by
  Roslyn's `EmitDifference`. Edits the runtime cannot apply fall back to a *domain reload* in the
  style of Unity's "Recompile and continue playing": serializable state is captured, assemblies are
  loaded into a fresh load context, and the scene state is restored.
* **Editor Play mode**: the editor assemblies are compiled (with Unity's source generators and the
  Editor's exact class-library reference set) and loaded, as in the Editor. Assets whose `.meta`
  names a `ScriptedImporter` are imported by running it, its objects under Unity's file ids
  (xxHash64 of `"Type:<class>->" + identifier + "0"`). Mono-specific behaviour game code relies on
  is emulated: assemblies that request `SkipVerification` get `IgnoresAccessChecksTo` for their
  references (Mono lets them use engine internals); .NET Framework assemblies .NET only has as thin
  facades (`System.Web`) come from the release's Mono; and the game runs in
  `Library/Unbound/ProjectView`, a directory of links where `Packages/<name>/...` resolves for plain
  file IO, as Mono's path remapping makes it in the Editor. Its `Library/` is
  `Library/Unbound/Library`, kept between runs, where Editor code finds the `Library/` the Editor
  always has (Unity's own `Library/` is no part of the view).
  `Library/Unbound` is Unbound's own directory in the project (isolated under `Library/` so Unity
  projects' `.gitignore` rules ignore it while Unity's own files in `Library/` stay untouched). `--project-data <dir>` / `UNBOUND_PROJECT_DATA` name another place,
  relative to the project or absolute; the host resolves it once (`unbound_project::unbound_dir`)
  and hands the managed side the resolved path (`ProjectInfo.UnboundDirectory`), so both agree.
  The import, shader, GI and adapted-assembly caches are keyed by content, wherever the directory
  is (compiled script assemblies are keyed by their references' paths and stamps, like the
  project's own path: a directory moved with its contents compiles them once more). Compiled
  script assemblies load from that directory, so `Assembly.Location` is not under the project
  path the game sees (in the Editor it is `Library/ScriptAssemblies`). The view links every entry of the project's
  folder but that directory.
* **Number formatting**: Mono formats floating point by .NET Framework rules, which .NET Core 3.0
  changed (default and "G" print 7/15 significant digits, not the shortest round-trip string, so
  `1849.9999f` shows "1850"; 9/17 digits when the format asks for more; exact ties round away from
  zero; other formats round those digits again; zero prints no sign). Game and
  plugin assemblies have their `float`/`double` `ToString`, `string.Format`/`Concat`,
  `StringBuilder.Append*`, `Convert.ToString` and virtual `ToString` calls redirected to
  `Unbound.MonoNumberFormat` when they load (Cecil, keeping every IL offset so their PDBs still
  match), and the IL of each hot-reload delta is redirected the same way; the engine's own
  `Debug.Log` and math types' `ToString` use it directly. Adapted images are cached in
  `Library/Unbound/AdaptedAssemblies`, keyed by the input's hash and the adapters' build.
* **Tracing** (`UNBOUND_TRACE=<channels>` or `all`), to find where a game stalls or misbehaves:
  `lifecycle` (Awake/Start), `scenes` (loads and unloads), `render` / `render-detail` (cameras,
  canvases and draws per frame, and what the renderer skips), `exceptions` (every exception as it
  is thrown, also the ones plugins swallow), `perf` (time per script callback and native call,
  reported at quit), `memory` (every 600 frames: the GC heap, engine objects by type, textures holding CPU pixels, an estimate of texture VRAM, the native side's audio and sprite tables), `input` (each press and what the EventSystem's raycasters hit), `hierarchy`
  (the live scene graph at quit, in `Library/Unbound/hierarchy.txt`), `stubs` (where each unimplemented member is first called from, and at the end of a session every
  one used and how often, in `Library/Unbound/stub-hits.tsv` and the log, added to those of the
  sessions it continues after a relaunch for a script reload).
* **Scripted input**: `unbound run --tap FRAME:X,Y` taps at a frame (window pixels from the top
  left), `--type FRAME:TEXT` types (`\n` Return, `\b` Backspace), `--move FRAME:X,Y` moves the
  pointer, `--press`/`--release FRAME:KEY` hold and release a key or button (Unity `KeyCode` names,
  `Mouse0` the left button) and `--scroll FRAME:DY` turns the wheel, headless or in a window with
  `--screenshot` (the last frame) and `--snapshot FRAME:PATH` (any frame, the run goes on);
  playthroughs can be checked without a person. `--fixed-fps N` advances game time by exactly 1/N
  per frame, so a frame number means the same game moment on every run (otherwise the wall clock
  drives time and scripted taps drift). Every engine clock follows those frames: `time` and
  `unscaledTime`, the audio clock, and real time (`realtimeSinceStartup`,
  `EditorApplication.timeSinceStartup`, `WaitForSecondsRealtime`), which starts each frame where
  `unscaledTime` does (plus a step per paused or Edit mode frame after Play mode started; before
  it, Edit mode keeps wall time) and within the frame follows
  the wall clock up to just short of the next frame's start, so a slow frame cannot make a tap
  read as a long press. A script waiting longer in one frame sees it move by a microsecond per
  reading (a loop spending a time budget past that point runs a reading per microsecond of its
  budget); the frames after it hold real time, still a microsecond per reading, until
  `unscaledTime` (plus the paused time) catches up, which a game reading it more than once per
  microsecond of frame step (about 16,667 readings per frame at 60 fps) would keep from
  happening. The .NET clocks (`Stopwatch`, `DateTime`,
  `Environment.TickCount`) keep wall time: games time their work and date things with them, and
  the engine's own work budgets (`InstantiateAsync`'s integration time) use them too.
  `UNBOUND_RANDOM_SEED=N` seeds `UnityEngine.Random` with N instead of the clock, so random
  choices repeat too.
* **Compute shaders**: a `.compute` asset is a `ComputeShader` whose kernels (`#pragma kernel`, with
  their defines and `multi_compile` sets) compile through the same pipeline as draw programs to WGSL
  compute programs; every uniform block, buffer, texture and sampler keeps its name in group 0, so
  a dispatch binds `SetBuffer`/`SetTexture`/`SetFloat` values (then global ones) by name. RW
  textures compile in the formats of the render textures bound to them (`enableRandomWrite`).
  `ComputeBuffer`/`GraphicsBuffer` live on the GPU; `GetData` reads them back after everything
  submitted. Append and Counter buffers carry a hidden counter bound to the kernel's
  `<name>@count` block; copies, counter copies and indirect dispatches run in order with the
  rendering commands. `AsyncGPUReadback` reads the source when requested and completes the
  request at the next frame's `UpdateAsyncReadbackManager`, as the Editor does at the earliest
  (tests/projects/gpubuffers).
* **Visual Effect Graph**: a graph file (`.vfx`, and the subgraphs `.vfxoperator`/`.vfxblock`)
  is imported by the graph package's own compiler, unmodified, as the Editor's importer drives it
  (`Editor/VFX/VisualEffectImporter.cs`): the file's resource and graph models load, the package
  compiles the graph into the resource (expressions and their constants, exposed properties,
  systems with their tasks, events, buffer layouts, generated shader sources), each source becomes
  a `Shader` or `ComputeShader` compiled from `Library/Unbound/GeneratedShaders`, and the asset
  takes the systems with a material per output shader. A graph loaded from disk compiles on a
  second, forced import the package asks for after sanitizing it; for that Unbound tells the
  package's postprocessors of the import (it has no post-import pass otherwise). An effect keeps
  one value per expression of its asset (`VisualEffectValues`) and a property sheet over the
  exposed ones; overrides are kept by name and type across asset changes
  (tests/projects/vfx). Enabled effects update at PostLateUpdate.VFXUpdate
  (`VFX/VFXManager.Update.cs`): each runs the steps its asset's update mode asks
  for (`VFX/VisualEffect.Runtime.cs`), a step evaluating the graph's CPU expressions
  (`VFXExpressionEvaluator`), taking the queued events, running the spawn systems
  (`VFXSpawnerSystem`: loop state and blocks, in managed code like the particle system
  module) and then the particle systems (`VFXParticleSystem`), which upload what the generated
  kernels read (graph values, spawn events and their attributes), bind the textures and
  buffers each kernel's task names and dispatch the initialize and update kernels. The curves
  and gradients a graph's programs sample are baked into one texture per effect
  (`VFX/VFXBakedTexture.cs`), at places the compiled data assigns. An effect is a batch of one instance of its asset. Its renderer's
  draws are its systems' outputs (`VFX/VFXOutput.cs`): each quad output that draws itself is one
  indexed draw of stand-in vertices with the material of the shader the graph compiled to, whose
  vertex program finds each particle in the system's buffers by its vertex id; outputs of other
  kinds say once that they are not drawn.
* **Graphics devices**: like Unity, Unbound has several graphics devices, and the device a game
  sees is the one it gets: OpenGL Core and Vulkan on Linux, Metal on macOS. The run's device is
  chosen once at startup (`unbound_compat::graphics`), as the Editor of the OS chooses it (Unity
  6000.0.71f1, measured on both): on Linux `--force-vulkan` / `--force-glcore` (the Editor's
  `-force-vulkan`, `-force-glcore[XY]`), else the project's graphics API list for the OS's
  standalone platform (Player Settings `m_BuildTargetGraphicsAPIs`, unless automatic) followed by
  the platform's first default, else the defaults (OpenGL Core, then Vulkan); the first device
  that starts wins, OpenGL Core last. Without settings the Linux Editor runs OpenGL Core, so does
  Unbound. The macOS Editor runs Metal whatever is forced or listed, so does Unbound (a
  `--force-*` option is ignored with a warning). Everything device-dependent reads that one choice, resolved
  before the game starts, never per frame: SystemInfo's answers and format tables measured on
  each device (`Unbound.Runtime.GraphicsDeviceProfile`; tests/projects/urp CapsProbe), the
  shader compilation target (`SHADER_API_GLCORE`/`SHADER_API_VULKAN`/`SHADER_API_METAL`, compiled
  programs keyed by it), `GL.GetGPUProjectionMatrix`, `IUnityGraphics::GetRenderer` and the
  device's plugin interface, and the renderer's conventions (`render::device`; Metal's are
  Vulkan's). OpenGL Core: clip depth from -w to w, every target stored bottom-up.
  Vulkan (`UNITY_UV_STARTS_AT_TOP`, `UNITY_REVERSED_Z`): the GPU projection maps depth to 1 (near)
  .. 0 (far), depth tests, clears, biases and comparison samplers are mirrored, render textures
  are drawn with the projection's y flipped (`_ProjectionParams.x` -1; their rows stay bottom-up,
  as Unity's texture data is) and the screen with it unflipped (its rows top-down; the window,
  screenshots and `ReadPixels` turn them back), as is a screen camera's stand-in (`ScreenStandIn`), and the render pipelines' framebuffer inputs are
  read as their input attachments' textures (`_UnityFBInput<i>`). On Linux each device is drawn by
  its own wgpu backend: OpenGL Core by the OpenGL backend (EGL, a 4.5 core context; the vendored
  changes it needs, from texture views in another format to sampler LOD bias, are in
  `vendor/wgpu-sampler/PATCHES.md`), Vulkan by the Vulkan backend; macOS's Metal by the Metal
  backend, whose device, queue and textures plugins get (`IUnityGraphicsMetal`). The
  GPU device is made when the device is chosen, before the game boots (`render::device::start`):
  the first device whose backend starts wins, and the window's renderer takes it. The OpenGL
  device's EGL display is X11's: it draws into an X11 window (the Linux Editor is an X11
  application), under Wayland through Xwayland; without an X11 display it does not start, and the
  next device of the list is tried. The suite selects the device of each reference
  set explicitly (`--force-glcore`, `--force-vulkan`).
* **Native rendering plugins on Vulkan**: on the Vulkan device plugins get `IUnityGraphicsVulkan`
  and `V2` (`render/executor/plugins_vulkan.rs`, tests/projects/nativegfx `vulkan.jsonl`): the
  renderer's instance, physical device, device, queue and its family, a pipeline cache; native
  texture pointers point at the texture's `VkImage`. A rendering callback runs where it is in the
  stream: the work before it is submitted, the plugin records into secondary command buffers
  that a command buffer of the renderer's executes, submitted before the work after it, with full
  memory barriers around them. The textures a plugin can reach are first put in a resting layout
  by wgpu; `AccessTexture` (and its render buffer, resolve texture and texture ID forms) records
  the barrier from the layout each subresource is in to the one asked for, and the renderer
  records the ones back after the callback, so wgpu's tracking stays right.
  `kUnityVulkanRenderPass_EnsureInside` (and a DontCare event while the current target draws, as
  a camera's events) runs inside a render pass over the current render texture target, loaded,
  stored and resolved where it is multisampled; render passes and framebuffers are cached, so a
  plugin sees the same pass frame after frame (its pipelines stay valid). `EnsureOutsideRenderPass`
  /`EnsureInsideRenderPass` end and begin it again, and a barrier for an access inside it is
  recorded between two passes (the callback stays inside, as the Editor answers); each change
  starts a new command buffer, as the interface's recording state is invalidated then. After an
  EnsureOutside event the next DontCare event runs outside, as in the Editor. Only the textures a
  callback accesses (and the pass's attachments) are put in resting layouts. `safeFrameNumber` is
  the last frame the GPU finished; command buffers and the buffers accessed are kept until then. Not
  supported (logged): intercepting Vulkan functions, queue access (such events are skipped),
  swapchain configuration, `Recreate` access, a render pass over the screen or several colors
  (EnsureInside events are skipped there); initialization is intercepted too late for every
  plugin, preloaded ones too (the device is made before any plugin loads).
* **Native rendering plugins**: on the OpenGL Core device (`SystemInfo.graphicsDeviceType`,
  `IUnityGraphics::GetRenderer`), the Linux Editor's default, plugins call OpenGL on the main
  thread with a context current and use OpenGL texture names. Their context is an OpenGL 4.5 core
  EGL context in the renderer's share group (`render/gl_interop.rs`): a texture's native pointer
  is the renderer's own OpenGL texture (where Unity's device has the texture with another target
  or in another format, as sRGB color textures of a Linear project or a square array of six
  layers, a view of it with them; a multisampled render texture's resolved image), current on the game
  thread: in `UnityPluginLoad` and in every rendering callback, as in the Editor, whose callbacks
  run on its main thread (tests/projects/nativegfx). The game thread drives the renderer too, whose
  backend gives the thread the plugins' context back after its own work. A callback runs when the
  renderer's work before it is done (`Plugin` commands, render protocol 15); OpenGL finishes the
  plugin's before the renderer goes on. The current target is bound for the callback (its color
  level, its depth texture, the viewport; a multisampled target's samples, resolved again after
  the callback); the screen is not shared (on Metal it is: `plugins_metal.rs`). A texture made with
  `CreateExternalTexture` from another texture's pointer is that texture; from a plugin's own
  2D texture it samples that texture, as OpenGL samples it in its own format, through as many of
  its mip levels as the external texture has. A headless run has
  no renderer: the plugins' context shares nothing there. macOS has no plugin OpenGL context: its
  device is Metal, whose plugins get `IUnityGraphicsMetal` (`render/executor/plugins_metal.rs`:
  the renderer's device and queue, a command buffer and an encoder over the current target or the
  screen), and native pointers are `MTLTexture`s.
* **Shaders**: every shader draws with its own code; there are no hand-written ports. A material's
  shader is the project's `.shader` (Assets, packages), else Unity's built-in one, compiled from
  the release's `builtin_shaders` sources (MIT; downloaded once into the global cache,
  `unbound-project/src/builtin_shaders.rs`). The SubShader the built-in pipeline runs is the first
  without a `RenderPipeline` tag within the shader's maximum LOD (else `Fallback`; the managed side
  names a LOD or replacement-tag selection as `Name|lod=N` / `Name|tag=K=V`); its forward passes
  draw in order (`Always` and
  `ForwardBase`, `Vertex` ones without forward passes), each with its ShaderLab render states under
  the material's properties. Missing shaders and passes that do not compile draw with Unity's error
  shader. Programs compile in `unbound-shaders`: Unity-style preprocessing against the release's
  `CGIncludes` for the run's graphics device (`SHADER_API_GLCORE` or `SHADER_API_VULKAN`),
  glslang (shaderc) to SPIR-V, naga to its IR, where the program is
  fitted to the renderer (vertex inputs by HLSL semantic, resources by name, the draw's color on
  the vertex color, the device's clip space turned into the renderer's, array elements padded to their HLSL
  stride), and WGSL out. Variants follow the material's and the global keywords, each compiled with
  the `SHADER_TARGET` and `SHADER_AVAILABLE_*` defines its applying `#pragma target`/`#pragma require`
  lines and keywords and the device's own features give (`targets.rs`); compiled
  programs are cached in the global cache by a hash of their preprocessed sources. A program's
  cbuffers are packed in declaration order into uniform bindings of at most 64 KB each (one for
  most programs; URP's Forward+ buffers take several), ranges of one uniform data block per draw,
  which is filled by name: Unity's built-in variables, then material properties (colors
  linearized in linear space, texture `_ST`/`_TexelSize`), then global shader properties
  (`Shader.SetGlobal*`, sent with each frame). Fixed-function passes (`SetTexture` combiners,
  `Lighting`/`Material`, `AlphaTest`) compile as the program their commands stand for. Surface
  shaders compile as the forward base pass Unity's surface compiler generates
  (`v2f_surf`/`vert_surf`/`frag_surf`, built per variant from an analysis of the preprocessed
  code: input and output structs, vertex modifier, lighting function form), lit by the main
  directional light, unshadowed, with spherical-harmonics ambient and vertex-lit point lights; no
  lightmaps or forward-add passes; the Standard models reflect the renderer's reflection probes or
  the default reflection, as Unity's generated pass does. The lighting variables come from the
  scene: the main directional light (the RenderSettings sun, else the brightest enabled one), the
  RenderSettings ambient (flat/trilight as spherical harmonics; skybox ambient approximated by the
  sky color) and fog (`FOG_*` keyword), sent with each frame as global properties. A renderer's
  `MaterialPropertyBlock` draws with a copy of its material carrying the block. `unbound shaders
  [--builtin]` compiles every pass of every shader.
* **Remote play** (`unbound run --remote [ADDRESS:PORT]`, `unbound-remote`): the window's presented
  frames are encoded as H.264 on the GPU (NVENC) and the game's audio mix as Opus (libopus; the
  session is then the audio output device), served to browsers at a secret URL on the local
  network over WebRTC (or the page's WebSocket with `--remote-transport websocket`, which needs
  localhost or HTTPS); the viewers' mouse, touch, wheel and keys join the window's input (a press
  released within one frame is still seen for a frame). Adapted from Unity Micro Editor's remote
  session.
* **Input System**: the package runs on `UnityEngineInternal.Input.NativeInputSystem`, whose
  native side (`managed/UnityEngine/Input/NativeInput.cs`) does what the Linux Editor's does: it
  reports the window's mouse and keyboard as `Gtk` devices, turns each frame's `FrameInput` into
  the events the Editor queues (a keyboard state event per key change, a text event per typed
  character, a mouse state event per move, button change and wheel notch, stamped with the frame's
  start), keeps the event queue, answers device commands, and runs the updates where Unity does
  (dynamic in `PreUpdate.NewInputUpdate`, fixed per step, before render, the Editor's own after
  each frame). Player Settings' `activeInputHandler` selects the input defines and whether the
  legacy `Input` class answers. InputForUI is Unity's managed module. `tests/projects/input`
  records the Editor's behaviour with real X11 input and compares.
* **Canvas order**: overlay canvases draw by sorting layer and order, nested override canvases
  after their root, then the farther canvas first (games stack screens by z; root overlay
  canvases keep their z when the canvas drives their rect), then registration order.
  `Canvas.renderOrder`, which the event system's raycast sorting uses, is the place in that order.
* **UnityGUI (IMGUI)**: OnGUI runs after the scene renders, Repaint first (highest `GUI.depth`
  first) then the frame's input events (lowest depth first), each preceded by Layout for
  behaviours using GUILayout. Events come from the native input in order (`FrameInput` carries the
  key events); controls draw into one mesh of quads per frame, batched by texture and clip rect,
  over the overlay canvases with the UI shader. The built-in skin has Unity's game-skin metrics
  with backgrounds drawn by Unbound (Unity's skin textures ship inside the Editor).
  The window opens as the build target's screen in the project's orientation (a landscape phone
  game at 960x540), unless `--size` says otherwise.
* **Physics**: 2D on a managed port of Box2D v2.4 (`managed/UnityEngine/Physics2D/Box2D`), 3D on
  PhysX 4.1.2, the release Unity runs (`native/physx`, compiled by `unbound-host`'s build script
  into a static archive linked with the flat C shim `native/unbound_physx.cpp` into the
  `unbound_physx` library next to the managed engine; the scene set up as Unity sets up its own). `Physics2DWorld` and `PhysicsWorld` mirror the components into their worlds
  the way Unity mirrors them into Box2D and PhysX: a body per rigidbody, shapes per collider in the
  body's frame, layers as collision filters, transforms synced before steps and queries, poses
  written back after, and Unity's message rules. Joints, wheels and character controllers are
  PhysX's own (D6 and distance joints, PxVehicleNoDrive, PxCapsuleController) set up as Unity's.
  Cloth runs on NvCloth (`native/nvcloth`, through `native/unbound_cloth.cpp` in the same library):
  `ClothWorld` steps one solver after the frame's scripts, once per physics step of the frame.
* **Playables** (`managed/UnityEngine/Playables`): a managed model of Unity's native playable
  graph behind the handle structs (`PlayableEngine.cs`), with the rules `tests/projects/playables`
  recorded from the Editor: the prepare pass walks each output's tree parent first, once per
  playable and frame, advancing playing playables by the delta times the speeds above them
  (seeks hold), and calls OnGraphStart/OnBehaviourPlay/OnBehaviourPause/PrepareFrame; script
  outputs then process inputs first with their user data; passthrough playables lead output port
  i to input i; Play/Stop apply in the next `Update.DirectorUpdate`, Destroy at the next Director
  system; notifications of played graphs arrive in `DirectorDeferredEvaluate`. Animation outputs
  are evaluated with their Animator in `DirectorUpdateAnimationBegin` (after its controller) into
  animation streams over the Animator's bindings (`Animation/Playables`): clips, mixers (missing
  weight filled with default values), layer mixers (masks, additive from the first frame),
  controller playables (the Animator's player), offset/root-motion playables, and animation jobs
  (`IAnimationJob` run synchronously in the evaluation, with stream and scene handles); outputs
  blend by sorting order and weight. Audio clip playables play through mixer voices of their
  output's AudioSource while their graph plays. `PlayableDirector` builds its asset's graph, binds
  outputs to its generic bindings (receivers of the bound GameObject join script outputs),
  resolves exposed references and keeps the root's time by its wrap mode; Timeline, Cinemachine's
  track and Animation Rigging run on it unmodified.
* **Editor Play mode emulation** also covers: the Editor's enter-Play-mode sequence
  (`[InitializeOnLoad]`, `[InitializeOnEnterPlayMode]`, `[InitializeOnLoadMethod]`,
  `playModeStateChanged`, `[DidReloadScripts]`), the scene processors (`IProcessSceneWithReport`,
  `[PostProcessScene]`) run on each scene Play mode loads, prefab queries answered from the links
  prefab assets keep (`m_CorrespondingSourceObject`/`m_PrefabInstance` of the flattened
  documents; scenes loaded in Play mode keep none, as in the Editor), finalizer exceptions logged instead of ending the process,
  delegates passed to native code kept alive, .NET Framework-only reflection-emit calls redirected
  to shims, and game assemblies loaded from files so `Assembly.Location` names one.
* **Project files**: Unbound writes a project's files as the Editor writes them
  (tests/projects/projectwrites). `unbound run` and `unbound test` open a project as the Editor
  does: each file and folder without a `.meta` in the project's editable roots (`Assets/`, embedded
  and local packages) gets the one its importer's defaults make (`unbound_assets::new_meta`: a new
  random GUID; an extension whose importer is not measured is reported and gets none), a missing
  `packages-lock.json` is written (`unbound_project::packages::lock_text`) and `ProjectVersion.txt`
  gets its release's build revision. The runtime's asset database follows what editor APIs do on
  disk (`asset-import`, `asset-refresh`): AssetDatabase creates, copies, moves, renames, deletes and
  labels assets (`AssetDatabaseFiles.cs`, `AssetDatabaseCreate.cs`), importers save their settings
  into the `.meta` text in place (`ImporterMetaFiles.cs`), and settings APIs edit the
  `ProjectSettings/*.asset` text, written by SaveAssets and at quit in Edit mode
  (`SettingsAssets.Edit`).
* **Editor API**: the UnityEditor API packages call is implemented without UI, answering as an
  interactive Editor with no windows open (no scene views, no selection, no players connected).
  State the Editor keeps in files goes to the per-project cache (`Library/Unbound/EditorFiles`,
  preferences under the global cache) and is never written to the project or Unity's own folders.
  `PlayerLoopDriver` also runs an Edit mode (`unbound test`): the editor domain loads, edit-mode
  frames run `[ExecuteAlways]` scripts and `EditorApplication.update`, and
  `EditorApplication.isPlaying` switches to the Play mode sequence and back. `unbound test` passes
  the test framework's command line (`-runTests`, `-testPlatform`, `-testResults`, filters) as the
  Editor's own (`Environment.GetCommandLineArgs` is redirected) and exits with its exit code.
* **Tests**: `UNBOUND_INTEGRATION=1 cargo test -p unbound --test fixture` runs the fixture project
  `tests/projects/hello` end to end (a run, and a code edit patched into the running game).

## Content

* **Unity YAML** (`unbound-yaml`): a fast reader of Unity's text serialization (documents keyed by
  `fileID`, `!u!<classID>` tags, `stripped` prefab instances).
* **Asset database** (`unbound-project::assetdb`): every `.meta` in `Assets/` and the resolved
  packages, `guid → path` and importer settings. Scenes and prefabs reference by `{fileID, guid}`.
* **Importers** (`unbound-assets`): textures (with sprite import settings), meshes (FBX via ufbx, OBJ),
  audio, fonts. Outputs are cached by hash of the source file, its `.meta` and the importer version.
* **Text**: fonts are rasterized natively (`unbound-assets::font`, FreeType's unhinted metrics) and
  laid out in C# (`Font`, `TextGenerator`: Unity's legacy generator for UI Text and TextMesh), with
  each dynamic font's glyphs packed into its own Alpha8 texture. The built-in `LegacyRuntime.ttf`
  lives in an installed player's `unity default resources` (the Editor's copy has no font data);
  it is extracted into the global cache on first use. TextCore's `FontEngine` (TextMeshPro's
  dynamic font assets) loads faces through the same native side and packs glyphs with MaxRects
  into the font asset's own free/used rect lists; SDF modes get an exact distance field computed
  from the glyph outline (`render_glyph_sdf`, `0.5 + d / (2 (padding + 1))` as Unity encodes it).
  Composite glyphs scale their components separately, as FreeType does.
  Colour glyphs that FreeType renders as colour bitmaps (embedded colour strikes, measured; COLR
  layers, unmeasured) go into COLOR atlases as premultiplied RGBA.
  Not yet read: GSUB ligatures, mark positioning, `cmap` variation sequences.
* **TextCore text engine** (`managed/UnityEngine/Text/TextCoreText`, UI Toolkit's text): font
  assets with dynamic atlases (kerning of new glyphs read by `FontAsset.UpdateFontAssetsInUpdateQueue`,
  as in Unity), text settings and the generator (rich text, wrapping, alignment, overflow, spacing,
  synthesized bold and italic, preferred sizes, the mesh UI Toolkit draws). Unity's Mono evaluates
  float expressions in double precision and rounds them where they are stored; the generator does
  the same (explicit `double` arithmetic), so its floats match the Editor's to the bit
  (`tests/projects/textcore`). Not supported: sprites, `<style>` sheets, `<font>`/`<material>`
  presets, Unity's advanced (native ICU/HarfBuzz) text generator.
* **Prefabs** are instantiated with Unity's semantics: nested prefabs, variants, property
  modifications, added/removed components and game objects.

## Compatibility profiles

`unbound-compat` (Rust) and `Unbound.Compat` (C#) expose one `Profile` per supported release family
(`major.minor`: `6000.0`, `6000.3`, ...): version, define tables, serialization versions, and named
*behaviour switches* (for example `Rigidbody` velocity naming, `FindObjectsByType` availability,
default `Physics` settings). Code asks the profile (`profile.has(Feature::X)`) instead of comparing
versions. A family is one version for compatibility purposes: its tables are captured from one
Editor release of it (`release` in `data/profiles/unity-<family>.json`), its measured behaviour
(`MeasuredFamily` in Rust, `Compat.Family` in C#) is measured on that release, and every release of
the family gets both; behaviour gates and tables are per family, never per patch. Another family
(`6000.3`) is another version with its own answers once measured; until then each gate keeps its
unmeasured behaviour. A
family without tables uses the nearest one (the newest older family, else the oldest newer one)
with a warning. Version defines (`UNITY_6000_0_23`) and behaviour switches still follow the
project's own release, and defines that exist only with an engine module
(`ENABLE_UNITY_CONSENT`, the profile's `module_defines`) follow the modules of the installation the
project compiles against.

Packages resolve from the user's package directories (`--packages`, `UNBOUND_PACKAGES`) first,
then the project's `Library/PackageCache` (where the Editor also copies built-in packages), the
Unbound package store, and finally the release's own built-in packages and bundled tarballs.

## Editor, Shared Typed Edit Core, and Compact MCP Facade

Authoring features serve two distinct clients — the interactive **GUI Editor** (`unbound-editor-ui`)
and external **AI/automation MCP clients** (`unbound-mcp`) — without duplicating mutation logic or
ever introducing JSON serialization inside the engine or Editor GUI:

```text
+-------------------------------+      +-----------------------------------+
|     GUI Editor (Rust/egui)    |      |    MCP Server (AI / automation)   |
| - 60 FPS viewports & gizmos   |      | - JSON-RPC wire boundary ONLY     |
| - Direct typed / binary FFI   |      | - ~15 eager core tools +          |
|   panel reads, polls & edits  |      |   tool_search + tool_call         |
+---------------+---------------+      +-----------------+-----------------+
                | Direct typed / binary path             | Typed EditCommand
                | (ZERO JSON inside engine/GUI)          | (JSON parsed at boundary)
                v                                        v
+--------------------------------------------------------------------------+
|          Shared Typed Edit Command Core (EditSession / EditEngine)       |
| - Single Undo / Redo stack and scene/asset dirty tracking                |
| - Unified Scene, Prefab, Asset, and ProjectSettings mutations            |
| - Direct binary/native FFI to CoreCLR; round-trip-safe Unity YAML saves  |
+--------------------------------------------------------------------------+
```

1. **JSON Exists Only at the External MCP Wire Boundary (`unbound-mcp`):** External MCP clients
   speak JSON-RPC over stdio/HTTP. `unbound-mcp` parses incoming JSON into typed Rust commands
   (`EditCommand`) at the wire boundary, executes them through `EditSession` / `EditEngine`, and
   serializes typed results back to JSON only on egress to the external MCP client.
2. **Zero JSON Inside the Engine and Editor GUI (`unbound-editor-ui` -> `EditSession` / `EditEngine`
   -> CoreCLR FFI):** Neither panel reads/live polling (Scene Hierarchy, Project Browser asset list,
   Inspector transforms/properties/custom GUI, custom EditorWindows, runtime/render stats, console)
   nor GUI mutations, Undo/Redo, or interactive tools may route through JSON strings, `McpCommand`,
   or `EditMcpBridge.cs`. The GUI communicates strictly through typed Rust structures, shared native
   state, dirty-revision counters/incremental diffs, and direct binary/native FFI calls. Interactive
   drags update live transforms directly and commit a single grouped Undo entry to the shared typed
   core on mouse release.
3. **Shared Typed Edit Command Core (`EditSession` / `EditEngine`):** What the GUI and MCP share is
   the typed command core, single Undo/Redo stack, dirty tracking, and round-trip-safe Unity YAML
   serialization — never a JSON string transport.
4. **Compact MCP Facade (Progressive Discovery + Domain Consolidation):**
   - *Progressive Discovery (default `compact` mode):* `tools/list` exposes only ~15 high-frequency
     core tools (`session_status`, `scene_hierarchy`, `scene_open`, `scene_save`,
     `gameobject_create`/`modify`, `property_get`/`set`, `screenshot`, `play_enter`/`stop`,
     `console_read`, `scripts_compile`, `undo_redo`, `batch_execute`) plus `tool_search(query,
     category?)` and `tool_call(name, arguments)`. All specialized commands remain discoverable on
     demand without bloating every LLM turn with 150+ tool schemas (~2.5k tokens instead of ~30k).
     An opt-in `--mcp-tools=full` flag preserves full eager listing for legacy clients.
   - *Domain Consolidation:* Group related sub-operations into action-based domain tools (for
     example `settings(domain, action, ...)`, `prefab(action, ...)`, `navmesh(action, ...)`,
     `terrain(action, ...)`) instead of registering 5–15 narrow single-action tools per subsystem.
     Internal `EditSession` capabilities can grow freely to power the GUI Editor without inflating
     the external MCP schema budget.

## Layout

```
crates/
  unbound-compat     Unity versions, compatibility profiles, define tables
  unbound-graphics   the graphics device a run has (re-exported by unbound-compat)
  unbound-yaml       Unity YAML reader
  unbound-project    project model: settings, asset database, packages, assembly graph
  unbound-assets     importers (textures, meshes, audio)
  unbound-host       CoreCLR hosting and the native interop table
  unbound-jobs       the job system: Unity job semantics on the Job.Worker rayon pool
  unbound-runtime    the running game: native API, frame loop, render protocol
  unbound-app        the windowed player: winit/wgpu host, input, renderer of the render protocol
  unbound-shaders    Unity shader programs (CG/HLSL) compiled to WGSL for the renderer
  unbound-source-identity  identities of the code that makes cache entries (cache keys)
  unbound            the CLI
native/
  physx             PhysX 4.1.2, vendored; patch inventory in UNBOUND_PATCHES.md there
  nvcloth           NvCloth 1.1.6, vendored unmodified (see UNBOUND.md there)
  unbound_physx.cpp  the flat C API the managed 3D physics calls
  unbound_cloth.cpp  the flat C API the managed Cloth calls (same library)
  vorbis            libvorbis 1.3.7 and libogg 1.3.6, vendored unmodified (see UNBOUND.md there)
  unbound_vorbis.c   the flat C API unbound-assets' FSB5 decoder calls (compiled into that crate)
managed/
  UnityEngine       UnityEngine.CoreModule: the engine API implementation and player loop
  Unbound.Compiler   Roslyn compiler service
  Unbound.ApiTools   Unity API metadata tools: module facades, the API gap report
data/
  profiles/         per-release tables (defines, module lists)
```
